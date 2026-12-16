#!/usr/bin/env python3
"""Verify and copy an offline KKM SQLite database into a new SQLCipher 4 file."""

import argparse
import getpass
import hashlib
import hmac
import json
import os
from pathlib import Path
import re
import secrets
import shutil
import stat
import subprocess
import sys
import tempfile

SQLITE_MAGIC = b"SQLite format 3\0"
START = "kkm-migration-result"
SCHEMAS = {
    "stock-cache": {"cash_register", "cash_sale", "cash_sale_fiscal", "cached_stock", "stock_cursor"},
    "fiscal-emulator": {"fiscal_emulator_device", "fiscal_emulator_sale"},
    "poscenter": {"poscenter_device", "poscenter_operation"},
    "card-terminal": {"terminal_payment"},
}
SIDECARS = ("-wal", "-shm", "-journal")
METADATA = """
SELECT json_object(
    'tables', json((SELECT json_group_array(name) FROM
        (SELECT name FROM sqlite_schema WHERE type = 'table' ORDER BY name))),
    'user_version', (SELECT user_version FROM pragma_user_version),
    'application_id', (SELECT application_id FROM pragma_application_id),
    'encoding', (SELECT encoding FROM pragma_encoding),
    'auto_vacuum', (SELECT auto_vacuum FROM pragma_auto_vacuum)
);
"""
VALID_KEY = re.compile(rb"[0-9a-f]{64}(?:\r?\n)?\Z")
VALID_DIGEST = re.compile(r"[0-9a-f]{64}\Z")
VALID_ENCODINGS = {"UTF-8", "UTF-16le", "UTF-16be"}


class MigrationError(Exception):
    """Report only controlled diagnostics; raw SQLCipher errors can expose SQL or values."""


def literal(value):
    return "'" + value.replace("'", "''") + "'"


def ensure_no_sidecars(path, label):
    if any(os.path.lexists(str(path) + suffix) for suffix in SIDECARS):
        raise MigrationError(f"{label}: found a WAL, SHM or journal file; stop the application and checkpoint the source first.")


def key_material(key_file):
    if key_file:
        if os.name == "posix" and not hasattr(os, "O_NOFOLLOW"):
            raise MigrationError("This platform cannot safely open a key file; use interactive input.")
        descriptor = os.open(key_file, os.O_RDONLY | getattr(os, "O_NOFOLLOW", 0) | getattr(os, "O_NONBLOCK", 0))
        with os.fdopen(descriptor, "rb") as stream:
            info = os.fstat(stream.fileno())
            if not stat.S_ISREG(info.st_mode):
                raise MigrationError("The key file must be a regular file.")
            if os.name == "posix" and (info.st_uid != os.geteuid() or info.st_mode & 0o077):
                raise MigrationError("The key file must belong to this user and be readable only by its owner (e.g. mode 0600).")
            contents = stream.read(67)
    else:
        if not sys.stdin.isatty():
            raise MigrationError("Use a terminal for hidden entry or supply --key-file.")
        first = getpass.getpass("SQLCipher key (64 lowercase hex characters): ")
        second = getpass.getpass("Repeat key: ")
        contents = first.encode("utf-8")
        if not hmac.compare_digest(contents, second.encode("utf-8")):
            raise MigrationError("The two keys do not match.")
    if not VALID_KEY.fullmatch(contents):
        raise MigrationError("The SQLCipher key must be exactly 64 lowercase ASCII hexadecimal characters.")
    return contents.rstrip(b"\r\n").decode("ascii")


class Cipher:
    def __init__(self, binary, timeout):
        executable = shutil.which(os.fspath(binary))
        if not executable:
            raise MigrationError("SQLCipher CLI was not found; supply --sqlcipher with its executable path.")
        self.binary = str(Path(executable).resolve())
        self.timeout = timeout
        versions = self.run(":memory:", "PRAGMA cipher_version;", "SQLCipher version", readonly=False)
        if len(versions) != 1:
            raise MigrationError("Use a trusted SQLCipher CLI, not an ordinary SQLite shell.")
        version = versions[0]
        match = re.fullmatch(r"4\.(\d+)\.\d+(?:\s+community)?", version, flags=re.IGNORECASE)
        if not match or int(match.group(1)) < 22:
            raise MigrationError("Use a trusted SQLCipher Community 4.22.0 or later 4.x CLI (not ordinary SQLite or SQLCipher 5).")
        self.version = version

    def execute(self, path, sql, phase, readonly, key=None):
        commands = [self.binary, "-batch", "-bail", "-init", os.devnull]
        if readonly:
            commands.append("-readonly")
        commands.append(os.fspath(path))
        preface = ""
        if key is not None:
            if not re.fullmatch(r"[0-9a-f]{64}", key):
                raise MigrationError("Invalid raw SQLCipher key.")
            # Official SQLCipher raw-key syntax (32 random bytes, with a new per-file salt).
            preface += (
                f"""PRAGMA key = "x'{key}'";\n"""
                "PRAGMA cipher_compatibility = 4;\n"
                "PRAGMA cipher_plaintext_header_size = 0;\n"
            )
        preface += (
            "PRAGMA trusted_schema = OFF;\n"
            "PRAGMA temp_store = MEMORY;\n"
            f".print {START}\n"
        )
        try:
            return subprocess.run(commands, input=preface + sql + "\n", capture_output=True,
                                  text=True, encoding="utf-8", errors="replace", timeout=self.timeout,
                                  env={**os.environ, "LC_ALL": "C"}, check=False)
        except subprocess.TimeoutExpired:
            raise MigrationError(f"{phase}: verification timed out.") from None

    def run(self, path, sql, phase, readonly=True, key=None, min_lines=0):
        result = self.execute(path, sql, phase, readonly, key)
        lines = result.stdout.splitlines()
        if result.returncode or START not in lines:
            raise MigrationError(f"{phase}: SQLCipher returned an error; no output database was published.")
        data = lines[lines.index(START) + 1:]
        data = [line for line in data if line.strip()]
        if len(data) < min_lines:
            raise MigrationError(f"{phase}: SQLCipher did not return verification data.")
        return data

    def assert_rejects(self, path, key):
        result = self.execute(path, "SELECT count(*) FROM sqlite_schema;", "negative key check", True, key)
        if result.returncode == 0 or "file is not a database" not in result.stderr.lower():
            raise MigrationError("The output did not reliably reject the missing or incorrect key.")

    def inspect(self, path, key=None):
        if self.run(path, "PRAGMA integrity_check;", "SQLite integrity check", key=key) != ["ok"]:
            raise MigrationError("SQLite integrity check did not return ok.")
        if self.run(path, "PRAGMA foreign_key_check;", "SQLite foreign-key check", key=key):
            raise MigrationError("The database contains inconsistent foreign keys.")
        lines = self.run(path, METADATA + "\n.sha3sum --sha3-256 --schema", "database fingerprint", key=key, min_lines=2)
        if len(lines) != 2 or not VALID_DIGEST.fullmatch(lines[1]):
            raise MigrationError("Could not verify the SQLCipher shell's schema-and-content fingerprint.")
        try:
            metadata = json.loads(lines[0])
            if not isinstance(metadata["tables"], list) or not all(isinstance(t, str) for t in metadata["tables"]):
                raise ValueError()
            if metadata["encoding"] not in VALID_ENCODINGS or metadata["auto_vacuum"] not in (0, 1, 2):
                raise ValueError()
            if type(metadata["user_version"]) is not int or type(metadata["application_id"]) is not int:
                raise ValueError()
        except (IndexError, KeyError, TypeError, ValueError):
            raise MigrationError("Invalid SQLite schema metadata.") from None
        return metadata, lines[1]


def digest_file(path, require_plain):
    with path.open("rb") as source:
        if require_plain and source.read(len(SQLITE_MAGIC)) != SQLITE_MAGIC:
            raise MigrationError("The source must be a plaintext SQLite database with its original header.")
        source.seek(0)
        return hashlib.file_digest(source, "sha256").digest()


def migrate(source, destination, cipher, key):
    if source.is_symlink() or not source.is_file():
        raise MigrationError("The source must be an existing regular file, not a symlink.")
    source = source.resolve(strict=True)
    destination = destination.parent.resolve(strict=True) / destination.name
    if source == destination or os.path.lexists(destination):
        raise MigrationError("The output must be a new file, separate from the existing source.")
    ensure_no_sidecars(source, "Source")
    ensure_no_sidecars(destination, "Output")
    original = digest_file(source, require_plain=True)
    # Require a closed, checkpointed database first; immutable read-only then guarantees
    # SQLite cannot create even temporary WAL/SHM sidecars beside a clean WAL-mode source.
    offline_uri = source.as_uri() + "?mode=ro&immutable=1"
    metadata, fingerprint = cipher.inspect(offline_uri)
    matches = [name for name, tables in SCHEMAS.items() if tables <= set(metadata["tables"])]
    if len(matches) != 1:
        raise MigrationError("Source tables do not identify one supported KKM database (stock-cache, fiscal-emulator, POScenter or card-terminal).")
    # Open a private writable encrypted main, attach the original SQLite file as read-only.
    # No plaintext copies or key-containing SQL scripts are written to disk.
    with tempfile.TemporaryDirectory(prefix=".kkm-sqlcipher-", dir=destination.parent, ignore_cleanup_errors=True) as temp:
        stage = Path(temp) / "database.db"
        stage.touch(mode=0o600, exist_ok=False)
        source_uri = literal(offline_uri)
        cipher.run(stage, f"""
PRAGMA encoding = {literal(metadata["encoding"])};
PRAGMA auto_vacuum = {metadata["auto_vacuum"]};
PRAGMA journal_mode = DELETE;
PRAGMA synchronous = FULL;
ATTACH DATABASE {source_uri} AS plaintext KEY '';
SELECT sqlcipher_export('main', 'plaintext');
DETACH DATABASE plaintext;
PRAGMA user_version = {metadata["user_version"]};
PRAGMA application_id = {metadata["application_id"]};
""", "encrypted SQLite export", readonly=False, key=key)
        actual_metadata, actual_fingerprint = cipher.inspect(stage, key=key)
        if (metadata, fingerprint) != (actual_metadata, actual_fingerprint):
            raise MigrationError("The encrypted copy differs in schema, data or SQLite metadata.")
        # With SQLCipher 4 and HMAC enabled, a valid cipher_integrity_check emits zero rows.
        if cipher.run(stage, "PRAGMA cipher_plaintext_header_size;\nPRAGMA cipher_use_hmac;", "SQLCipher settings", key=key) != ["0", "1"]:
            raise MigrationError("The output must use encrypted headers and page authentication.")
        if cipher.run(stage, "PRAGMA cipher_integrity_check;", "SQLCipher page integrity", key=key):
            raise MigrationError("SQLCipher reported an invalid encrypted page or page authentication code.")
        with stage.open("rb") as encrypted:
            if stage.stat().st_size == 0 or encrypted.read(len(SQLITE_MAGIC)) == SQLITE_MAGIC:
                raise MigrationError("The output is empty or exposes a plaintext SQLite header.")
        cipher.assert_rejects(stage, None)
        wrong = secrets.token_hex(32)
        while hmac.compare_digest(wrong, key):
            wrong = secrets.token_hex(32)
        cipher.assert_rejects(stage, wrong)
        ensure_no_sidecars(stage, "Verified copy")
        ensure_no_sidecars(source, "Source")
        if not hmac.compare_digest(original, digest_file(source, require_plain=True)):
            raise MigrationError("The source changed during migration. Stop the register and repeat.")
        ensure_no_sidecars(source, "Source")
        ensure_no_sidecars(destination, "Output")
        with stage.open("r+b") as output:
            os.fsync(output.fileno())
        # Same-directory hard link publishes the already verified file atomically and never
        # overwrites an existing name (even if another process created it after validation).
        try:
            os.link(stage, destination)
        except FileExistsError:
            raise MigrationError("The destination appeared during migration; it was not overwritten.") from None
    return matches[0], len(metadata["tables"]), metadata["user_version"]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("source", type=Path, help="offline plaintext register SQLite file")
    parser.add_argument("destination", type=Path, help="new encrypted file; refuses existing paths")
    parser.add_argument("--sqlcipher", default="sqlcipher", help="trusted SQLCipher 4.x executable (could be named sqlite3)")
    parser.add_argument("--key-file", type=Path, help="owner-readable raw key file; otherwise prompted without echo")
    parser.add_argument("--timeout", type=int, default=300, help="maximum seconds for each SQLCipher command")
    options = parser.parse_args()
    if options.timeout < 1:
        parser.error("--timeout must be positive")
    try:
        cipher = Cipher(options.sqlcipher, options.timeout)
        kind, tables, version = migrate(options.source, options.destination, cipher, key_material(options.key_file))
    except MigrationError as error:
        print(f"Migration refused: {error}", file=sys.stderr)
        return 1
    except (OSError, EOFError) as error:
        # Never pass subprocess output or the key through diagnostics.
        reason = (error.strerror or type(error).__name__) if isinstance(error, OSError) else "input closed"
        print(f"Migration refused: filesystem or input error ({reason}).", file=sys.stderr)
        return 1
    print(f"Verified new {kind} database: {tables} tables, SQLite user_version {version}, SQLCipher {cipher.version}.")
    print("Source left unchanged. This command does not switch the cashier runtime to the new database.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
