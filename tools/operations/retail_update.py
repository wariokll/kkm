"""Offline server deployment. Python 3.10+ and the prerequisites for retail_ops."""
import argparse
from contextlib import contextmanager
import hashlib
import json
import os
from pathlib import Path, PurePosixPath
import platform
import re
import shutil
import stat
import subprocess as sp
import sys
import uuid
import zipfile

import retail_ops

GENERATION = re.compile(r"[0-9a-f]{32}")
DBNAME = re.compile(r"[A-Za-z_][A-Za-z0-9_]{0,62}")
DIGEST = re.compile(r"[0-9a-f]{64}")
VERSION = re.compile(r"[0-9]+\.[0-9]+\.[0-9]+")
LIMIT = 1024 ** 3
PART = re.compile(r"(?i)(?!CON(?:\.|$)|PRN(?:\.|$)|AUX(?:\.|$)|NUL(?:\.|$)|COM[1-9](?:\.|$)|LPT[1-9](?:\.|$))[a-z0-9._+-]+")


def integer(value, low=1):
    return type(value) is int and low <= value <= 2**31 - 1


def rid():
    os_name = {"Windows": "win", "Linux": "linux"}.get(platform.system())
    arch = {"amd64": "x64", "x86_64": "x64", "arm64": "arm64", "aarch64": "arm64"}.get(platform.machine().lower())
    if not os_name or not arch:
        raise ValueError("Unsupported operating system/architecture")
    return f"{os_name}-{arch}"


def version(value):
    if not isinstance(value, str) or not VERSION.fullmatch(value):
        raise ValueError("Use a three-part release version")
    return tuple(map(int, value.split(".")))


def manifest(value, runtime):
    keys = {"version", "rid", "schema", "previous_version", "previous_schema"}
    if not isinstance(value, dict) or set(value) != keys:
        raise ValueError("Unexpected manifest fields")
    if version(value["version"]) <= version(value["previous_version"]):
        raise ValueError("Target version must exceed the preceding release")
    if value["rid"] != runtime:
        raise ValueError("Package OS/architecture differs")
    if not integer(value["schema"]) or not integer(value["previous_schema"]) or value["schema"] < value["previous_schema"]:
        raise ValueError("Invalid target/source schema")
    return value


def generation(root, pointer):
    if not isinstance(pointer, dict) or set(pointer) != {"generation", "version", "schema", "database"}:
        raise ValueError("Invalid release pointer")
    if not GENERATION.fullmatch(pointer["generation"]) or not DBNAME.fullmatch(pointer["database"]) or not integer(pointer["schema"]):
        raise ValueError("Invalid release generation, schema or database")
    version(pointer["version"])
    return root / "releases" / pointer["generation"]


def archive_path(name):
    bits = name.split("/")
    if any(not PART.fullmatch(part) or part in {".", ".."} or part.endswith(".") for part in bits):
        raise ValueError("Unsafe path in package")
    return PurePosixPath(*bits)


def stage(package, digest, target, runtime):
    # Verify and extract from the same file descriptor. Deployment files are
    # trusted only with a digest received outside the package's distribution.
    if not DIGEST.fullmatch(digest):
        raise ValueError("Expected lowercase SHA-256 from the release operator")
    with package.open("rb") as source:
        if retail_ops.sha256(source) != digest:
            raise ValueError("Package checksum mismatch")
        with zipfile.ZipFile(source) as bundle:
            entries = bundle.infolist()
            if len(entries) > 4000 or sum(i.file_size for i in entries) > LIMIT:
                raise ValueError("Package exceeds extraction limits")
            seen = set()
            for item in entries:
                rel = archive_path(item.filename)
                mode = (item.external_attr >> 16) & 0xFFFF
                if (str(rel).casefold() in seen or stat.S_IFMT(mode) not in {0, stat.S_IFREG} or
                    (str(rel) != "release.json" and (len(rel.parts) < 2 or rel.parts[0] != "server"))):
                    raise ValueError("Duplicate, unexpected or non-regular package entry")
                seen.add(str(rel).casefold())
                if forbidden(rel):
                    raise ValueError("Do not distribute site configuration, keys or databases")
            identity = bundle.getinfo("release.json")
            if identity.file_size > 8192:
                raise ValueError("Manifest is too large")
            data = manifest(json.loads(bundle.read(identity)), runtime)
            exe = executable(target, runtime)
            if exe.relative_to(target).as_posix().casefold() not in seen:
                raise ValueError("Package is missing the server executable")
            for item in entries:
                path = target / archive_path(item.filename)
                path.parent.mkdir(parents=True, mode=0o700, exist_ok=True)
                with bundle.open(item) as incoming, path.open("xb") as out:
                    shutil.copyfileobj(incoming, out)
                    out.flush()
                    os.fsync(out.fileno())
                path.chmod(0o700 if path == exe else 0o600)
            if not exe.is_file():
                raise ValueError("Package executable cannot be found with exact case")
    return data


def build_package(installed, output, release_version, schema, previous_version, previous_schema):
    data = manifest(dict(version=release_version, schema=schema, previous_version=previous_version,
                         previous_schema=previous_schema, rid=rid()), rid())
    if not executable(installed.parent, data["rid"]).is_file() or installed.name != "server":
        raise ValueError("Expected locally published directory named server")
    files = []
    for path in installed.rglob("*"):
        rel = archive_path(path.relative_to(installed).as_posix())
        if path.is_symlink() or forbidden(rel):
            raise ValueError("Unexpected configuration, key, database or symlink in release directory")
        if path.is_file():
            files.append((path, rel))
        elif not path.is_dir():
            raise ValueError("Non-regular file in release directory")
    if len(files) > 3999 or sum(path.stat().st_size for path, _ in files) > LIMIT - 8192:
        raise ValueError("Publish directory exceeds package limits")
    with output.open("xb") as target:
        try:
            with zipfile.ZipFile(target, "w", compression=zipfile.ZIP_DEFLATED) as bundle:
                bundle.writestr("release.json", json.dumps(data, sort_keys=True))
                for path, rel in sorted(files):
                    bundle.write(path, "server/" + str(rel))
            target.flush()
            os.fsync(target.fileno())
        except BaseException:
            target.close()
            output.unlink()
            raise
    with output.open("rb") as package:
        return {"sha256": retail_ops.sha256(package), "manifest": data}


def forbidden(rel):
    name = rel.name.casefold()
    sqlite_names = (".db", ".db3", ".sqlite", ".sqlite3")
    sqlite_sidecars = ("-wal", "-shm", "-journal")
    return (name.startswith(("appsettings", ".env."))
            or name in {".retail-managed", ".retail-release.lock"}
            or name.endswith((".env", ".pem", ".pfx", ".p12", ".pkcs12", ".key", ".pk8"))
            or name.endswith(sqlite_names)
            # Even without the database itself, a WAL or rollback journal can contain full records.
            or any(name.endswith(extension + tail) for extension in sqlite_names for tail in sqlite_sidecars))



def executable(folder, runtime):
    return folder / "server" / ("Retail.Server.exe" if runtime.startswith("win-") else "Retail.Server")


def read(path):
    if path.stat().st_size > 65536:
        raise ValueError("Oversized deployment metadata")
    return json.loads(path.read_text(encoding="utf-8"))


def write(path, value):
    tmp = path.with_name("." + uuid.uuid4().hex)
    try:
        with tmp.open("x", encoding="utf-8") as file:
            tmp.chmod(0o600)
            json.dump(value, file, sort_keys=True)
            file.write("\n")
            file.flush()
            os.fsync(file.fileno())
        tmp.replace(path)
        # Replacing a file is atomic; fsync the parent on platforms that support it.
        if os.name == "posix":
            fd = os.open(path.parent, os.O_RDONLY)
            try:
                os.fsync(fd)
            finally:
                os.close(fd)
    finally:
        if tmp.exists():
            tmp.unlink()


@contextmanager
def locked(root):
    lock = root / ".update-lock"
    try:
        fd = os.open(lock, os.O_CREAT | os.O_EXCL | os.O_WRONLY, 0o600)
    except FileExistsError as error:
        raise ValueError("Another maintenance operation holds the lock") from error
    try:
        os.write(fd, str(os.getpid()).encode())
        yield
    finally:
        os.close(fd)
        lock.unlink()


def capabilities(exe):
    result = sp.check_output([str(exe), "--deployment-capabilities"], cwd=exe.parent,
                             stderr=sp.DEVNULL, timeout=30)
    if result.strip() != b"retail-deployment:1":
        raise ValueError("This server build has no supported deployment contract")


def migrations(exe, database):
    env = dict(os.environ, RetailDeployment__Database=database)
    # Neither a database password nor migration output is printed by updater.
    result = sp.run([str(exe), "--migrate-only"], env=env, cwd=exe.parent, check=True,
                    stdout=sp.PIPE, stderr=sp.DEVNULL, timeout=300, text=True)
    matches = re.findall(r"^retail-schema:([0-9]+)$", result.stdout, flags=re.MULTILINE)
    if len(matches) != 1:
        raise ValueError("Server did not confirm offline migration capability")
    return int(matches[0])


def fingerprint(database):
    """Conservative digest of rows + sequence state, never retaining cleartext."""
    if not DBNAME.fullmatch(database):
        raise ValueError("Invalid database name")
    with sp.Popen(["pg_dump", "-w", "--data-only", "--no-owner", "--no-privileges",
                   "-d", database], stdout=sp.PIPE, stderr=sp.DEVNULL) as command:
        h = hashlib.sha256()
        try:
            for line in command.stdout:
                if not line.startswith((b"\\restrict ", b"\\unrestrict ")):
                    h.update(line)
            if command.wait(timeout=60):
                raise ValueError("Could not verify database snapshot")
            return h.hexdigest()
        finally:
            if command.poll() is None:
                command.kill()


def database_is_quiet(database):
    # Only the one verification connection may be present; no schedules,
    # client sessions, or competing deployment processes can be left running.
    assert DBNAME.fullmatch(database)
    sql = "SELECT count(*) FROM pg_stat_activity WHERE datname=current_database() AND pid<>pg_backend_pid();"
    result = sp.check_output(["psql", "-XAtw", "-v", "ON_ERROR_STOP=1", "-d", database, "-c", sql],
                             stderr=sp.DEVNULL, timeout=30)
    if result.strip() != b"0":
        raise ValueError("Stop the server and all writers before changing deployments")


def register(root, installed, release_version, database):
    if (root / "active.json").exists():
        raise ValueError("Active deployment exists; do not overwrite")
    if not DBNAME.fullmatch(database):
        raise ValueError("Invalid database name")
    version(release_version)
    current = retail_ops.summary(database)
    pointer = dict(generation=uuid.uuid4().hex, version=release_version, schema=current["schema"], database=database)
    dest = generation(root, pointer) / "server"
    if not executable(installed.parent, rid()).is_file() or installed.name != "server":
        raise ValueError("Provide the published directory named server")
    if installed.resolve().is_relative_to(root) or root.is_relative_to(installed.resolve()):
        raise ValueError("Keep the installation source and deployment root separate")
    # Initial registration is from an already approved, locally published
    # directory, never a site installation with appsettings or user data.
    for entry in installed.rglob("*"):
        rel = archive_path(entry.relative_to(installed).as_posix())
        if entry.is_symlink() or forbidden(rel) or (not entry.is_file() and not entry.is_dir()):
            raise ValueError("Unsafe file or configuration in installed publish directory")
    capabilities(executable(installed.parent, rid()))
    shutil.copytree(installed, dest)
    write(root / "active.json", pointer)
    return pointer


def prepare(root, package, digest, recipient, identity):
    active = read(root / "active.json")
    generation(root, active)
    database = active["database"]
    database_is_quiet(database)
    before = retail_ops.summary(database)
    if before["schema"] != active["schema"] or before["pending"] or before["review"]:
        raise ValueError("Active schema differs or pending/review integrations need reconciliation")
    if (retail_ops.open_return_approvals(database, before["schema"])
            or retail_ops.open_cash_returns(database, before["schema"])):
        raise ValueError("Outstanding register return approvals or cash refunds need reconciliation before updating")
    future = uuid.uuid4().hex
    target = root / "releases" / future
    target.mkdir(mode=0o700)
    try:
        release = stage(package, digest, target, rid())
        if release["previous_version"] != active["version"] or release["previous_schema"] != active["schema"]:
            raise ValueError("Package does not support this exact predecessor version/schema")
        capabilities(executable(target, rid()))
        source_stamp = fingerprint(database)
        archive = retail_ops.backup(database, recipient, root / "backups")
        clone = retail_ops.restore(root / "backups" / archive["archive"], archive["sha256"],
                                   keep=True, identity=identity)
        clone_db = clone.pop("restored_database")
        if clone != before or fingerprint(database) != source_stamp:
            raise ValueError(f"Database changed during snapshot; isolated database {clone_db} must not be used")
        try:
            schema = migrations(executable(target, rid()), clone_db)
        except (RuntimeError, ValueError, OSError, sp.SubprocessError) as error:
            raise ValueError(f"Candidate migration failed; protected archive retained; isolated DB {clone_db}") from error
        if schema != release["schema"]:
            raise ValueError(f"New server schema differs from manifest; discard isolated DB {clone_db} after review")
        expected = retail_ops.summary(clone_db)
        if expected["schema"] != release["schema"] or any(expected[k] != before[k]
                                                         for k in ("events", "movements", "stock_milli")):
            raise ValueError(f"Inventory invariants differ; isolated database {clone_db} declined")
        new = dict(generation=future, version=release["version"], schema=release["schema"], database=clone_db)
        state = dict(old=active, new=new, source_stamp=source_stamp, staged_stamp=fingerprint(clone_db),
                     backup=archive, package_sha256=digest)
        write(target / "prepared.json", state)
        return state
    except BaseException:
        # Keep the archive and any restored database for deliberate review.
        # The unique candidate directory contains only unpacked package files.
        shutil.rmtree(target)
        raise


def change(root, future, rollback):
    if not GENERATION.fullmatch(future):
        raise ValueError("Invalid prepared generation")
    state = read(root / "releases" / future / "prepared.json")
    old, new = state["old"], state["new"]
    old_path, new_path = generation(root, old), generation(root, new)
    current = read(root / "active.json")
    if new["generation"] != future or current != (new if rollback else old):
        raise ValueError("Active release changed; do not activate or roll back")
    for item, path in [(old, old_path), (new, new_path)]:
        database_is_quiet(item["database"])
        if (retail_ops.open_return_approvals(item["database"], item["schema"])
                or retail_ops.open_cash_returns(item["database"], item["schema"])):
            raise ValueError("Outstanding register return approvals or cash refunds need reconciliation before switching deployments")
        if not executable(path, rid()).is_file():
            raise ValueError("Server executable missing in controlled deployment directory")
    if fingerprint(old["database"]) != state["source_stamp"] or fingerprint(new["database"]) != state["staged_stamp"]:
        raise ValueError("Database changed; reconcile and recover manually. Active pointer was preserved")
    database_is_quiet(old["database"])
    database_is_quiet(new["database"])
    write(root / "active.json", old if rollback else new)
    return old if rollback else new


def launch(root):
    pointer = read(root / "active.json")
    exe = executable(generation(root, pointer), rid())
    # Deployment directory is managed/secured by operators. The service uses
    # the same approved Npgsql credentials and root-specific configuration.
    env = dict(os.environ, RetailDeployment__Database=pointer["database"])
    if os.name == "posix":
        os.chdir(exe.parent)
        os.execve(str(exe), [str(exe)], env)
    return sp.run([str(exe)], env=env, cwd=exe.parent, check=False).returncode


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--root", type=Path, required=True)
    sub = parser.add_subparsers(dest="action", required=True)
    first = sub.add_parser("register")
    first.add_argument("installed", type=Path)
    first.add_argument("version")
    first.add_argument("database")
    prep = sub.add_parser("prepare")
    prep.add_argument("package", type=Path)
    prep.add_argument("digest")
    prep.add_argument("age_recipient")
    prep.add_argument("--identity", type=Path, required=True)
    for name in ("activate", "rollback"):
        sub.add_parser(name).add_argument("generation")
    pack = sub.add_parser("pack")
    pack.add_argument("installed", type=Path)
    pack.add_argument("output", type=Path)
    pack.add_argument("version")
    pack.add_argument("schema", type=int)
    pack.add_argument("previous_version")
    pack.add_argument("previous_schema", type=int)
    sub.add_parser("launch")
    args = parser.parse_args()
    root = args.root.resolve()
    os.environ.setdefault("PGCONNECT_TIMEOUT", "10")
    if not root.is_dir():
        raise ValueError("Create an administrator-controlled deployment root first")
    if args.action == "pack":
        print(json.dumps(build_package(args.installed.resolve(), args.output, args.version,
                                      args.schema, args.previous_version, args.previous_schema), sort_keys=True))
        return 0
    if args.action == "launch":
        return launch(root)
    with locked(root):
        (root / "releases").mkdir(mode=0o700, exist_ok=True)
        (root / "backups").mkdir(mode=0o700, exist_ok=True)
        if args.action == "register":
            result = register(root, args.installed.resolve(), args.version, args.database)
        elif args.action == "prepare":
            result = prepare(root, args.package, args.digest, args.age_recipient, args.identity)
        else:
            result = change(root, args.generation, args.action == "rollback")
    print(json.dumps(result, sort_keys=True))
    return 0


if __name__ == "__main__":
    try:
        sys.exit(main())
    except (ValueError, KeyError, TypeError, RuntimeError) as error:
        print(json.dumps({"error": str(error)}), file=sys.stderr)
        sys.exit(1)
    except (OSError, sp.SubprocessError, zipfile.BadZipFile) as error:
        print(json.dumps({"error": type(error).__name__}), file=sys.stderr)
        sys.exit(1)
