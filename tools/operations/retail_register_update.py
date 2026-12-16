"""One controlled emulator register: approved local release, closed shift, no pending queues."""
import argparse
from contextlib import closing, contextmanager
import datetime as dt
import json
import os
from pathlib import Path
import shutil
import sqlite3
import stat
import subprocess as sp
import sys
import uuid
import zipfile

import retail_ops
import retail_update as common

CAPABILITY = b"retail-register-maintenance:1:stock=13:fiscal=6:terminal=1"
SCHEMA = {"stock": 13, "fiscal": 6, "terminal": 1}
MARKER = ".retail-managed"
LEASE = ".retail-release.lock"
PENDING = (
    "pending_card_sale", "pending_egais_sale", "pending_egais_return",
    "pending_marking_cash_sale", "pending_bonus_payment", "pending_catalog",
)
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
    if not enroll and marker.read_text(encoding="ascii").strip() != "retail-managed-emulator:1":
        raise ValueError("Unknown register enrollment")
    driver = os.environ.get("RETAIL_KKT_DRIVER", "")
    if driver != "emulator":
        raise ValueError("Set RETAIL_KKT_DRIVER=emulator explicitly")


def connect(path, schema):
    if not path.is_file() or path.is_symlink():
        raise ValueError("Missing or unexpected local database")
    if any(path.with_name(path.name + suffix).exists() for suffix in ("-wal", "-shm", "-journal")):
        raise ValueError("Database sidecar is present; close/recover the old register before updating")
    db = sqlite3.connect(path.resolve().as_uri() + "?mode=ro", uri=True, timeout=1.0)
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
        if seen != set(PENDING):
            raise ValueError("Register queue schema is unknown")
        for table in PENDING:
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


def capabilities(exe):
    result = sp.check_output([str(exe), "--managed-register-capabilities"], cwd=exe.parent,
                             stderr=sp.DEVNULL, timeout=20)
    if result.strip() != CAPABILITY:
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


def package_files(root):
    for path in root.rglob("*"):
        rel = common.archive_path(path.relative_to(root).as_posix())
        if path.is_symlink() or common.forbidden(rel) or (not path.is_dir() and not path.is_file()):
            raise ValueError("Do not put credentials, site state or links in release files")
        if path.is_file():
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


def extract(package, digest, scratch):
    if not common.DIGEST.fullmatch(digest):
        raise ValueError("Use a lowercase SHA-256 from an independent release receipt")
    with package.open("rb") as file:
        if retail_ops.sha256(file) != digest:
            raise ValueError("Package checksum mismatch")
        with zipfile.ZipFile(file) as archive:
            items = archive.infolist()
            if len(items) > 4001 or sum(entry.file_size for entry in items) > LIMIT:
                raise ValueError("Package exceeds supported size")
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
    with lease(data):
        check_directory(data, enroll=True)
        if active.exists():
            raise ValueError("Do not replace an enrolled register")
        verify_quiet(data)
        capabilities(binary(publish, common.rid()))
        list(package_files(publish))
        item = {"id": uuid.uuid4().hex, "version": version}
        shutil.copytree(publish, release(root, item))
        fd = os.open(data / MARKER, os.O_CREAT | os.O_EXCL | os.O_WRONLY, 0o600)
        with os.fdopen(fd, "w") as marker:
            marker.write("retail-managed-emulator:1\n")
        # If interrupted before this step, direct launch stays blocked.
        common.write(active, {"current": item, "previous": None})
    return item


def switch(root, data, start, through, package=None, digest=None):
    check_directory(data)
    window(start, through)
    with lease(data):
        current = common.read(root / "active.json")
        verify_quiet(data)
        if package is None:
            if current.get("previous") is None:
                raise ValueError("No previous register release")
            target = current["previous"]
            capabilities(binary(release(root, target), common.rid()))
            window(start, through)
            common.write(root / "active.json", {"current": target, "previous": current["current"]})
            return target
        target_id = uuid.uuid4().hex
        scratch = root / "releases" / target_id
        scratch.mkdir(mode=0o700)
        try:
            item = extract(package, digest, scratch)
            if item["previous"] != current["current"]["version"]:
                raise ValueError("Package requires a different predecessor")
            target = {"id": target_id, "version": item["version"]}
            capabilities(binary(release(root, target), common.rid()))
            verify_quiet(data)
            window(start, through)
            # Do not delete the staged files on a post-replace fsync error.
        except BaseException:
            shutil.rmtree(scratch)
            raise
        common.write(root / "active.json", {"current": target, "previous": current["current"]})
        return target


def launch(root, data):
    check_directory(data)
    with lease(data) as lock:
        current = common.read(root / "active.json")["current"]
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
    update.add_argument("package", type=Path)
    update.add_argument("digest")
    rollback = sub.add_parser("rollback")
    for action in (update, rollback):
        action.add_argument("--start", type=dt.datetime.fromisoformat, required=True)
        action.add_argument("--through", type=dt.datetime.fromisoformat, required=True)
    sub.add_parser("launch")
    sub.add_parser("status")
    args = parser.parse_args()
    root, data = args.root.resolve(), args.data.resolve()
    if args.action == "pack":
        result = pack(args.published.resolve(), args.output, args.version, args.previous)
    else:
        if not root.is_dir() or data.is_relative_to(root) or root.is_relative_to(data):
            raise ValueError("Provide separate and private register data and deployment directories")
        if args.action == "launch":
            return launch(root, data)
        if args.action == "status":
            check_directory(data)
            with lease(data):
                verify_quiet(data)
            print(json.dumps({"shift_open": False, "pending": 0, "schemas": SCHEMA}))
            return 0
        if args.action == "enroll":
            result = enroll(root, data, args.published.resolve(), args.version)
        elif args.action == "update":
            result = switch(root, data, args.start, args.through, args.package, args.digest)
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
