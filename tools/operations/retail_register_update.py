"""One controlled emulator register: approved local release, closed shift, no pending queues."""
import argparse
from contextlib import closing, contextmanager
import datetime as dt
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import sqlite3
import stat
import subprocess as sp
import sys
import tempfile
import uuid
import zipfile

import retail_ops
import retail_update as common

# Only one exact local schema tuple is supported; switching a release never migrates databases.
SCHEMA = {"stock": 14, "fiscal": 6, "terminal": 1}
SCHEMA_SUFFIX = ":".join(f"{name}={version}" for name, version in SCHEMA.items()).encode("ascii")
CAPABILITY = b"retail-register-maintenance:1:" + SCHEMA_SUFFIX
MARKER = ".retail-managed"
LEASE = ".retail-release.lock"
BINDING = "retail-managed-emulator:2:"
CIPHER_ENV = ("RETAIL_SQLITE_KEY_FILE", "RETAIL_SQLCIPHER_LIBRARY", "RETAIL_SQLCIPHER_SHA256")
CIPHER_READY = b"retail-register-ready:sqlcipher:1:" + SCHEMA_SUFFIX
CIPHER_CONTRACT = b"retail-register-cipher-probe:1"
CIPHER_ERRORS = {3: "Fiscal shift is open", 4: "Register has pending work",
                 5: "Encrypted register state, key or schema could not be verified",
                 6: "SQLCipher credentials or provider are missing or invalid",
                 7: "The encrypted probe did not own the emulator maintenance lock"}
PENDING = (
    "pending_card_sale", "pending_egais_sale", "pending_egais_return",
    "pending_marking_cash_sale", "pending_bonus_payment", "pending_catalog",
)
OPTIONAL_CASH_INTENT = "pending_cash_return_approval"  # additive to stock schema 14
STOCK = "stock-cache.db"
FISCAL = "fiscal-emulator.db"
TERMINAL = "card-terminal-emulator.db"
LIMIT = 1024 ** 3


def check_directory(path, enroll=False):
    if not path.is_dir() or (path / "stock-poscenter.db").exists() or (path / "poscenter-fiscal.db").exists():
        raise ValueError("This updater supports only a dedicated emulator directory")
    marker = path / MARKER
    if marker.is_symlink() or marker.exists() == enroll:
        raise ValueError("Unexpected register enrollment status")
    driver = os.environ.get("RETAIL_KKT_DRIVER", "")
    if driver != "emulator":
        raise ValueError("Set RETAIL_KKT_DRIVER=emulator explicitly")


def storage_mode():
    present = [variable in os.environ for variable in CIPHER_ENV]
    if not any(present):
        return "plain"
    if not all(present) or any(not os.environ[name] for name in CIPHER_ENV):
        raise ValueError("All three SQLCipher environment settings are required")
    return "sqlcipher"


def read_enrolled(root, data):
    """Read, but never adopt or modify, an existing local root/data binding."""
    state = common.read(root / "active.json")
    if (not isinstance(state, dict) or set(state) != {"format", "binding", "data_directory", "storage", "current", "previous"}
        or state["format"] != 2 or not isinstance(state["binding"], str)
        or not common.GENERATION.fullmatch(state["binding"]) or state["storage"] not in {"plain", "sqlcipher"}
        or state["data_directory"] != str(data.resolve())):
        raise ValueError("The release root is not securely paired with this register directory")
    marker = data / MARKER
    if marker.is_symlink() or marker.read_text(encoding="ascii").strip() != BINDING + state["binding"]:
        raise ValueError("The register data binding does not match the release root")
    release(root, state["current"])
    if state["previous"] is not None:
        release(root, state["previous"])
    return state


def verify_mode(state):
    if state["storage"] != storage_mode():
        raise ValueError("Register SQLite mode does not match its enrolled mode")


def database_signature(data):
    signature = []
    for name in (STOCK, FISCAL, TERMINAL):
        path = data / name
        for suffix in ("-wal", "-shm", "-journal"):
            sidecar = path.with_name(path.name + suffix)
            if sidecar.exists() or sidecar.is_symlink():
                raise ValueError("Database sidecar is present; close/recover the old register before updating")
        try:
            value = path.lstat()
        except FileNotFoundError:
            if name != TERMINAL:
                raise ValueError("Missing or unexpected local database") from None
            signature.append(None)
            continue
        if not stat.S_ISREG(value.st_mode):
            raise ValueError("Missing or unexpected local database")
        signature.append((value.st_dev, value.st_ino, value.st_size, value.st_mtime_ns, value.st_ctime_ns))
    return signature


def verify_release_data(data, exe, lock, storage, probe_parent=None):
    before = database_signature(data)
    if storage == "plain":
        verify_quiet(data)
    else:
        verify_cipher(data, exe, lock, probe_parent)
    if database_signature(data) != before:
        raise ValueError("Register data changed during readiness inspection")
    return before


def verify_cipher(data, exe, lock, probe_parent=None):
    # Do not let an older binary interpret an unknown readiness flag as a
    # GUI launch on real data. The version handshake gets no data/lease/key.
    if probe_capability(exe, "--managed-register-cipher-contract", probe_parent) != CIPHER_CONTRACT:
        raise ValueError("This release has no verified SQLCipher maintenance probe")
    keep = {"PATH", "HOME", "USERPROFILE", "SystemRoot", "SYSTEMROOT", "WINDIR", "TMP", "TEMP", "TMPDIR",
            "DOTNET_ROOT", "DOTNET_ROOT_X64", "DOTNET_ROOT_ARM64", "DOTNET_EnableDiagnostics", *CIPHER_ENV}
    environment = {name: value for name, value in os.environ.items() if name in keep}
    environment.update(RETAIL_KKT_DRIVER="emulator", RETAIL_REGISTER_UPDATE_LEASE=lock["token"],
                       RETAIL_REGISTER_DATA=str(data))
    # No key, key path, machine path, or contents appear in argv/result.
    result = sp.run([str(exe), "--managed-register-cipher-readiness"], cwd=exe.parent, env=environment,
                    stderr=sp.DEVNULL, stdout=sp.PIPE, timeout=60, check=False)
    if result.returncode or result.stdout.strip() != CIPHER_READY:
        raise ValueError(CIPHER_ERRORS.get(result.returncode, "This release has no verified SQLCipher maintenance probe"))


def connect(path, schema):
    if not path.is_file() or path.is_symlink():
        raise ValueError("Missing or unexpected local database")
    if any(path.with_name(path.name + suffix).exists() for suffix in ("-wal", "-shm", "-journal")):
        raise ValueError("Database sidecar is present; close/recover the old register before updating")
    db = sqlite3.connect(path.resolve().as_uri() + "?mode=ro&immutable=1", uri=True, timeout=1.0)
    try:
        db.execute("PRAGMA query_only=ON")
        db.execute("PRAGMA trusted_schema=OFF")
        if db.execute("PRAGMA user_version").fetchone()[0] != schema:
            raise ValueError("Unknown local database schema")
        if db.execute("PRAGMA quick_check(1)").fetchone()[0] != "ok":
            raise ValueError("Local database integrity could not be established")
    except BaseException:
        db.close()
        raise
    return db


def any_row(db, sql):
    return db.execute(sql).fetchone() is not None


def verify_quiet(data):
    with (closing(connect(data / STOCK, SCHEMA["stock"])) as stock,
          closing(connect(data / FISCAL, SCHEMA["fiscal"])) as fiscal):
        if not any_row(fiscal, "SELECT 1 FROM fiscal_emulator_device WHERE singleton=1"):
            raise ValueError("Fiscal emulator state is unknown")
        if any_row(fiscal, "SELECT 1 FROM fiscal_emulator_shift WHERE z_report IS NULL"):
            raise ValueError("Fiscal shift is open")
        seen = {
            row[0] for row in stock.execute("SELECT name FROM sqlite_schema WHERE type='table'")
            if row[0].startswith("pending_")
        }
        if seen - {OPTIONAL_CASH_INTENT} != set(PENDING):
            raise ValueError("Register queue schema is unknown")
        for table in (*PENDING, OPTIONAL_CASH_INTENT):
            if table not in seen:
                continue
            # Closed constant allowlist only.
            if any_row(stock, f"SELECT 1 FROM {table} LIMIT 1"):
                raise ValueError("Register has pending work")
        for query in (
            "SELECT 1 FROM cash_egais_cancellation WHERE completed<>1",
            "SELECT 1 FROM cash_marked_cancellation WHERE completed<>1",
            "SELECT 1 FROM cash_egais_card_refund WHERE status IS NULL OR status NOT IN (1,2,3)",
            "SELECT 1 FROM held_basket WHERE status='held'",
            """
            SELECT 1 FROM cash_sale AS sale
            LEFT JOIN cash_sale_fiscal f ON f.receipt_id=sale.receipt_id
            WHERE (sale.journal_sequence IS NULL OR
                   (f.receipt_id IS NOT NULL AND f.confirmation IS NULL))
              AND NOT EXISTS (SELECT 1 FROM cash_egais_cancellation e
                              WHERE e.receipt_id=sale.receipt_id AND completed=1)
              AND NOT EXISTS (SELECT 1 FROM cash_marked_cancellation m
                              WHERE m.receipt_id=sale.receipt_id AND completed=1)
            """,
        ):
            if any_row(stock, query):
                raise ValueError("Register has pending work")
        # No issued fiscal receipt or approved capture can be orphaned.
        for receipt, in fiscal.execute("SELECT receipt_id FROM fiscal_emulator_sale"):
            if not stock.execute("SELECT 1 FROM cash_sale WHERE receipt_id=?", (receipt,)).fetchone():
                raise ValueError("A fiscal document has no local receipt")
        terminal = data / TERMINAL
        if not terminal.exists():
            if any_row(stock, "SELECT 1 FROM cash_sale WHERE json_extract(CAST(receipt AS TEXT),'$.TerminalOperationId') IS NOT NULL"):
                raise ValueError("Terminal journal is missing for card receipts")
        else:
            with closing(connect(terminal, SCHEMA["terminal"])) as card:
                if any_row(card, "SELECT 1 FROM terminal_payment WHERE status NOT IN (1,2,3)"):
                    raise ValueError("Unknown terminal payment outcome")
                for receipt, in card.execute("SELECT DISTINCT receipt FROM terminal_payment WHERE status=1"):
                    if not stock.execute("SELECT 1 FROM cash_sale WHERE receipt_id=?", (receipt,)).fetchone():
                        raise ValueError("An approved terminal operation has no local receipt")


def window(start, through, now=None):
    if start.tzinfo is None or through.tzinfo is None:
        raise ValueError("Specify timezone offset on both maintenance bounds")
    if not dt.timedelta(0) < through - start <= dt.timedelta(hours=12):
        raise ValueError("Use a positive maintenance window no longer than 12 hours")
    now = now or dt.datetime.now(dt.timezone.utc)
    if not start <= now < through:
        raise ValueError("Outside maintenance window")


def binary(path, rid):
    return path / ("Retail.Register.Desktop.exe" if rid.startswith("win-") else "Retail.Register.Desktop")


def probe_capability(exe, option, parent=None):
    keep = {"PATH", "SystemRoot", "SYSTEMROOT", "WINDIR", "DOTNET_ROOT", "DOTNET_ROOT_X64",
            "DOTNET_ROOT_ARM64", "DOTNET_EnableDiagnostics"}
    environment = {k: v for k, v in os.environ.items() if k in keep}
    with tempfile.TemporaryDirectory(prefix="retail-capabilities-", dir=parent) as work:
        environment.update(RETAIL_KKT_DRIVER="emulator", RETAIL_REGISTER_DATA=work, HOME=work,
                           USERPROFILE=work, TMPDIR=work, TMP=work, TEMP=work)
        result = sp.run([str(exe), option], cwd=work, env=environment, stderr=sp.DEVNULL,
                        stdout=sp.PIPE, timeout=20, check=False)
    return result.stdout.strip() if result.returncode == 0 else None


def capabilities(exe, parent=None):
    if probe_capability(exe, "--managed-register-capabilities", parent) != CAPABILITY:
        raise ValueError("Register binary has no compatible controlled-emulator contract")


def manifest(item):
    if not isinstance(item, dict) or set(item) != {"product", "rid", "schemas", "version", "previous"}:
        raise ValueError("Unknown register release manifest")
    if item["product"] != "retail-register-emulator" or item["rid"] != common.rid():
        raise ValueError("Wrong register product or target platform")
    if (item["schemas"] != SCHEMA or any(type(value) is not int for value in item["schemas"].values()) or
        common.version(item["version"]) <= common.version(item["previous"])):
        raise ValueError("Unsupported register version or local schema")
    return item


def raw_key(file, size):
    return size in {64, 65, 66} and re.fullmatch(rb"[0-9a-f]{64}(?:\r?\n)?", file.read(67))


def package_files(root):
    for path in root.rglob("*"):
        rel = common.archive_path(path.relative_to(root).as_posix())
        if path.is_symlink() or common.forbidden(rel) or (not path.is_dir() and not path.is_file()):
            raise ValueError("Do not put credentials, site state or links in release files")
        if path.is_file():
            configured = os.environ.get("RETAIL_SQLITE_KEY_FILE")
            if configured and Path(configured).is_file() and os.path.samefile(configured, path):
                raise ValueError("Do not include the cashier key file in release files")
            if path.stat().st_size in {64, 65, 66}:
                with path.open("rb") as file:
                    if raw_key(file, path.stat().st_size):
                        raise ValueError("Do not include raw key material in release files")
            yield path, rel


def pack(publish, output, version, previous):
    item = manifest({"product": "retail-register-emulator", "rid": common.rid(),
                     "schemas": SCHEMA, "version": version, "previous": previous})
    capabilities(binary(publish, item["rid"]))
    files = list(package_files(publish))
    if len(files) > 4000 or sum(path.stat().st_size for path, _ in files) > LIMIT - 8192:
        raise ValueError("Package exceeds supported size")
    with output.open("xb") as file:
        try:
            with zipfile.ZipFile(file, "w", compression=zipfile.ZIP_DEFLATED) as archive:
                archive.writestr("release.json", json.dumps(item))
                for path, rel in sorted(files):
                    archive.write(path, "register/" + str(rel))
        except BaseException:
            file.close()
            output.unlink()
            raise
    with output.open("rb") as file:
        return {"sha256": retail_ops.sha256(file), "manifest": item}


@contextmanager
def verified_package(package, digest, scratch):
    if not common.DIGEST.fullmatch(digest):
        raise ValueError("Use a lowercase SHA-256 from an independent release receipt")
    if not stat.S_ISREG(package.lstat().st_mode):
        raise ValueError("Package must be a readable regular file")
    flags = os.O_RDONLY | getattr(os, "O_NONBLOCK", 0) | getattr(os, "O_NOFOLLOW", 0) | getattr(os, "O_BINARY", 0)
    fd = os.open(package, flags)
    with os.fdopen(fd, "rb") as source, tempfile.TemporaryFile(dir=scratch) as staged:
        info = os.fstat(source.fileno())
        if not stat.S_ISREG(info.st_mode):
            raise ValueError("Package must be a readable regular file")
        if info.st_size > LIMIT:
            raise ValueError("Package exceeds supported size")
        checksum, size = hashlib.sha256(), 0
        for chunk in iter(lambda: source.read(1024 * 1024), b""):
            size += len(chunk)
            if size > LIMIT:
                raise ValueError("Package exceeds supported size")
            checksum.update(chunk)
            staged.write(chunk)
        if checksum.hexdigest() != digest:
            raise ValueError("Package checksum mismatch")
        # Parse only the protected bytes just hashed, not a mutable source file.
        staged.flush()
        staged.seek(0)
        yield staged


def extract(package, digest, scratch):
    with verified_package(package, digest, scratch) as file:
        with zipfile.ZipFile(file) as archive:
            items = archive.infolist()
            if len(items) > 4001 or sum(entry.file_size for entry in items) > LIMIT:
                raise ValueError("Package exceeds supported size")
            if any(entry.flag_bits & 1 or entry.compress_type not in (zipfile.ZIP_STORED, zipfile.ZIP_DEFLATED)
                   for entry in items):
                raise ValueError("Package uses encrypted entries or an unsupported compression method")
            info = archive.getinfo("release.json")
            if info.file_size > 8192:
                raise ValueError("Oversized register manifest")
            item = manifest(json.loads(archive.read(info)))
            seen = set()
            for entry in items:
                path = common.archive_path(entry.filename)
                mode = (entry.external_attr >> 16) & 0xFFFF
                if (str(path).casefold() in seen or stat.S_IFMT(mode) not in {0, stat.S_IFREG} or
                    (str(path) != "release.json" and (len(path.parts) < 2 or path.parts[0] != "register")) or
                    common.forbidden(path)):
                    raise ValueError("Unexpected, unsafe or duplicate release entry")
                seen.add(str(path).casefold())
                if entry.file_size in {64, 65, 66}:
                    with archive.open(entry) as source:
                        if raw_key(source, entry.file_size):
                            raise ValueError("Release contains raw key material")
            exe = binary(scratch / "register", item["rid"])
            for entry in items:
                path = scratch / common.archive_path(entry.filename)
                path.parent.mkdir(parents=True, mode=0o700, exist_ok=True)
                with archive.open(entry) as source, path.open("xb") as out:
                    shutil.copyfileobj(source, out)
                    out.flush()
                    os.fsync(out.fileno())
                path.chmod(0o700 if path == exe else 0o600)
    if not exe.is_file():
        raise ValueError("Release executable missing or the file name uses the wrong case")
    return item


@contextmanager
def lease(data):
    path = data / LEASE
    try:
        fd = os.open(path, os.O_CREAT | os.O_EXCL | os.O_WRONLY, 0o600)
    except FileExistsError as error:
        raise ValueError("Register is open or a maintenance lock needs manual reconciliation") from error
    session = {"token": uuid.uuid4().hex, "preserve": False}
    try:
        os.write(fd, (session["token"] + "\n").encode("ascii"))
        yield session
    finally:
        os.close(fd)
        if not session["preserve"]:
            path.unlink()


def release(root, item):
    if set(item) != {"id", "version"} or not common.GENERATION.fullmatch(item["id"]):
        raise ValueError("Invalid register release pointer")
    common.version(item["version"])
    return root / "releases" / item["id"] / "register"


def enroll(root, data, publish, version):
    active = root / "active.json"
    if active.exists():
        raise ValueError("Do not replace an enrolled register")
    common.version(version)
    if publish.is_relative_to(root) or root.is_relative_to(publish):
        raise ValueError("Keep the publishing and managed directories separate")
    check_directory(data, enroll=True)
    with lease(data) as lock:
        check_directory(data, enroll=True)
        if active.exists():
            raise ValueError("Do not replace an enrolled register")
        mode = storage_mode()
        exe = binary(publish, common.rid())
        capabilities(exe)
        verify_release_data(data, exe, lock, mode)
        list(package_files(publish))
        item = {"id": uuid.uuid4().hex, "version": version}
        shutil.copytree(publish, release(root, item))
        binding = uuid.uuid4().hex
        fd = os.open(data / MARKER, os.O_CREAT | os.O_EXCL | os.O_WRONLY, 0o600)
        with os.fdopen(fd, "w") as marker:
            marker.write(BINDING + binding + "\n")
        # If interrupted before this step, direct launch stays blocked.
        common.write(active, {"format": 2, "binding": binding, "data_directory": str(data.resolve()),
                              "storage": mode, "current": item, "previous": None})
    return item


def verify_current(root, data, lock, probe_parent=None):
    state = read_enrolled(root, data)
    verify_mode(state)
    exe = binary(release(root, state["current"]), common.rid())
    before = verify_release_data(data, exe, lock, state["storage"], probe_parent)
    return state, before


def verify_candidate(data, lock, current, before, package, digest, scratch, probe_parent=None):
    """The same manifest, binary and register-data checks for plan and update."""
    item = extract(package, digest, scratch)
    if item["previous"] != current["current"]["version"]:
        raise ValueError("Package requires a different predecessor")
    candidate = binary(scratch / "register", common.rid())
    capabilities(candidate, probe_parent)
    if verify_release_data(data, candidate, lock, current["storage"], probe_parent) != before:
        raise ValueError("Register data changed between release inspections")
    return item


def readiness(state):
    return {"shift_open": False, "pending": 0, "schemas": SCHEMA, "storage": state["storage"],
            "version": state["current"]["version"], "generation": state["current"]["id"]}


def plan_scratch_parent(root, data):
    # gettempdir() probes candidate folders by writing files, and can fall
    # back to cwd. A plan must not even probe inside enrollment/data.
    configured = [Path(os.environ[name]).resolve() for name in ("TMPDIR", "TEMP", "TMP")
                  if os.environ.get(name)]
    parent = configured[0] if configured else (
        (Path(os.environ.get("SystemRoot", "C:/Windows")) / "Temp").resolve()
        if os.name == "nt" else Path("/tmp").resolve()
    )
    if any(path.is_relative_to(directory.resolve()) for path in [*configured, parent]
           for directory in (root, data)):
        raise ValueError("Plan scratch must be outside the enrolled release and data directories")
    return parent


def plan(root, data, package, digest):
    """Inspect an approved candidate without creating an enrolled release."""
    check_directory(data)
    read_enrolled(root, data)
    temporary_parent = plan_scratch_parent(root, data)
    with lease(data) as lock:
        with tempfile.TemporaryDirectory(prefix="retail-register-plan-", dir=temporary_parent) as work:
            scratch = Path(work)
            current, before = verify_current(root, data, lock, probe_parent=scratch)
            item = verify_candidate(data, lock, current, before, package, digest, scratch, probe_parent=scratch)
        return {**readiness(current), "candidate_version": item["version"],
                "sha256": digest, "authorizes_update": False}


def switch(root, data, start, through, package=None, digest=None):
    check_directory(data)
    window(start, through)
    read_enrolled(root, data)
    with lease(data) as lock:
        current, before = verify_current(root, data, lock)
        if package is None:
            if current.get("previous") is None:
                raise ValueError("No previous register release")
            target = current["previous"]
            previous_exe = binary(release(root, target), common.rid())
            capabilities(previous_exe)
            if verify_release_data(data, previous_exe, lock, current["storage"]) != before:
                raise ValueError("Register data changed between release inspections")
            window(start, through)
            common.write(root / "active.json", {**current, "current": target, "previous": current["current"]})
            return target
        target_id = uuid.uuid4().hex
        scratch = root / "releases" / target_id
        scratch.mkdir(mode=0o700)
        try:
            item = verify_candidate(data, lock, current, before, package, digest, scratch)
            target = {"id": target_id, "version": item["version"]}
            window(start, through)
            # Do not delete the staged files on a post-replace fsync error.
        except BaseException:
            shutil.rmtree(scratch)
            raise
        common.write(root / "active.json", {**current, "current": target, "previous": current["current"]})
        return target


def check(root, data):
    check_directory(data)
    read_enrolled(root, data)
    with lease(data) as lock:
        state, _ = verify_current(root, data, lock)
        return readiness(state)


def launch(root, data):
    check_directory(data)
    read_enrolled(root, data)
    with lease(data) as lock:
        state = read_enrolled(root, data)
        verify_mode(state)
        current = state["current"]
        exe = binary(release(root, current), common.rid())
        env = dict(os.environ, RETAIL_REGISTER_UPDATE_LEASE=lock["token"], RETAIL_REGISTER_DATA=str(data))
        child = sp.Popen([str(exe)], cwd=exe.parent, env=env)
        try:
            return child.wait()
        finally:
            # If Python is interrupted while the cashier process is still open,
            # keep the gate closed. Never kill a sales process to free the lock.
            lock["preserve"] = child.poll() is None


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--root", type=Path, required=True)
    parser.add_argument("--data", type=Path, required=True)
    sub = parser.add_subparsers(dest="action", required=True)
    initial = sub.add_parser("enroll")
    initial.add_argument("published", type=Path)
    initial.add_argument("version")
    package = sub.add_parser("pack")
    package.add_argument("published", type=Path)
    package.add_argument("output", type=Path)
    package.add_argument("version")
    package.add_argument("previous")
    update = sub.add_parser("update")
    preview = sub.add_parser("plan", help="inspect a trusted candidate without activating it")
    for action in (update, preview):
        action.add_argument("package", type=Path)
        action.add_argument("digest")
    rollback = sub.add_parser("rollback")
    for action in (update, rollback):
        action.add_argument("--start", type=dt.datetime.fromisoformat, required=True)
        action.add_argument("--through", type=dt.datetime.fromisoformat, required=True)
    sub.add_parser("launch")
    sub.add_parser("status", aliases=["check"])
    args = parser.parse_args()
    root, data = args.root.resolve(), args.data.resolve()
    if args.action == "pack":
        result = pack(args.published.resolve(), args.output, args.version, args.previous)
    else:
        if not root.is_dir() or data.is_relative_to(root) or root.is_relative_to(data):
            raise ValueError("Provide separate and private register data and deployment directories")
        if args.action == "launch":
            return launch(root, data)
        if args.action in {"status", "check"}:
            print(json.dumps(check(root, data), sort_keys=True))
            return 0
        if args.action == "enroll":
            result = enroll(root, data, args.published.resolve(), args.version)
        elif args.action == "update":
            result = switch(root, data, args.start, args.through, args.package, args.digest)
        elif args.action == "plan":
            result = plan(root, data, args.package, args.digest)
        else:
            result = switch(root, data, args.start, args.through)
    print(json.dumps(result, sort_keys=True))
    return 0


if __name__ == "__main__":
    try:
        sys.exit(main())
    except (ValueError, KeyError, TypeError) as error:
        print(json.dumps({"error": str(error)}), file=sys.stderr)
        sys.exit(1)
    except (sqlite3.Error, OSError, sp.SubprocessError, zipfile.BadZipFile) as error:
        print(json.dumps({"error": type(error).__name__}), file=sys.stderr)
        sys.exit(1)
