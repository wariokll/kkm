#!/usr/bin/env python3
"""Read only pre-staged closed fiscal-emulator SQLite copies, never a live register."""
import argparse
from contextlib import closing, contextmanager
import csv
from datetime import datetime
from decimal import Decimal
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import sqlite3
import stat
import sys
import tempfile
import uuid
from zoneinfo import ZoneInfo

SCHEMA = 6
SHA = re.compile(r"[0-9a-f]{64}\Z")
KEY = re.compile(r"[A-Za-z0-9][A-Za-z0-9_.-]{0,63}\Z")
DBNAME = re.compile(r"snapshot-[A-Za-z0-9][A-Za-z0-9_-]{0,30}\.sqlite\Z")
ZONE = re.compile(r"(?:UTC|[A-Za-z0-9+_-]+(?:/[A-Za-z0-9+_-]+)+)\Z")
UTC = re.compile(r"([0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2})(?:\.([0-9]{1,7}))?(?:\+00:00|Z)\Z")
TABLES = {
    "fiscal_emulator_device": ("singleton", "id"),
    "fiscal_emulator_shift": ("number", "id", "opened_at", "opened_by", "opener_login", "z_report", "opening_cash_kopecks"),
    "fiscal_emulator_sale": ("document_number", "receipt_id", "payload", "confirmed_at", "shift_id", "total_kopecks",
                             "vat_kopecks", "return_of", "bonus_payment_kopecks", "card_payment_kopecks"),
    "fiscal_emulator_marked_sale": ("document_number", "positions"),
    "fiscal_emulator_marked_cancelled": ("receipt_id", "shift_id"),
    "fiscal_emulator_cash_movement": ("sequence", "operation_id", "shift_id", "kind", "amount_kopecks", "actor_id",
                                       "actor_login", "recorded_at", "balance_kopecks"),
    "fiscal_emulator_storage": ("singleton", "expires_at", "document_capacity"),
}
FIELDS = ("store", "register", "device_uuid", "shift_uuid", "fiscal_shift_number", "status", "time_zone",
          "opened_utc", "closed_utc", "opened_local_day", "closed_local_day", "overnight",
          "fiscalized_sales", "fiscalized_returns", "sales_kopecks", "returns_kopecks", "sales_vat_kopecks",
          "returns_vat_kopecks", "sales_card_book_kopecks", "returns_card_book_kopecks",
          "sales_bonus_kopecks", "returns_bonus_kopecks", "sales_cash_kopecks", "returns_cash_kopecks")
PILOT_NOT_DERIVED = ("day", "sales", "failed", "p95_ms", "support", "gis_manual", "recovery_s", "critical")
META_LIMIT = 65536
DB_LIMIT = 512 * 1024 * 1024
SHIFT_LIMIT = 10000


class Refused(ValueError):
    """Fixed diagnostic not containing any path or input data."""


def fail(reason):
    raise Refused(reason)


def no_duplicates(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            fail("duplicate_json_key")
        result[key] = value
    return result


def decode(raw):
    return json.loads(raw, object_pairs_hook=no_duplicates, parse_float=Decimal,
                      parse_constant=lambda _: fail("non_finite_json_number"))


@contextmanager
def fixed_file(path, allowed):
    flags = os.O_RDONLY | os.O_NONBLOCK | os.O_NOFOLLOW
    descriptor = os.open(path, flags)
    try:
        info = os.fstat(descriptor)
        if not stat.S_ISREG(info.st_mode) or info.st_uid != os.geteuid() or info.st_nlink != 1 \
                or info.st_mode & 0o077 or not 1 <= info.st_size <= allowed:
            fail("unsafe_or_oversized_input_file")
        with os.fdopen(descriptor, "rb", closefd=False) as file:
            yield file, info
            if stamp(info) != stamp(os.fstat(descriptor)) or stamp(info) != stamp(path.lstat()):
                fail("input_file_changed")
    finally:
        os.close(descriptor)



def stamp(info):
    return info.st_dev, info.st_ino, info.st_size, info.st_mtime_ns, info.st_ctime_ns


def no_sidecars(path):
    if any(os.path.lexists(str(path) + suffix) for suffix in ("-wal", "-shm", "-journal")):
        fail("sqlite_sidecar_present")


def private_directory(path):
    if path.resolve(strict=True) != path:
        fail("use_canonical_bundle_without_links")
    info = path.lstat()
    if not stat.S_ISDIR(info.st_mode) or info.st_uid != os.geteuid() or info.st_mode & 0o077:
        fail("use_a_private_bundle_owned_by_the_operator")
    return info.st_dev, info.st_ino


def parse_uuid(value):
    if not isinstance(value, str) or str(uuid.UUID(value)) != value or uuid.UUID(value).int == 0:
        fail("invalid_device_or_shift_identity")
    return value


def matches(pattern, value):
    return isinstance(value, str) and pattern.fullmatch(value) is not None


def load_manifest(bundle, expected):
    if not matches(SHA, expected):
        fail("expected_manifest_sha256_required")
    with fixed_file(bundle / "manifest.json", META_LIMIT) as (source, _):
        raw = source.read(META_LIMIT + 1)
    if len(raw) > META_LIMIT or hashlib.sha256(raw).hexdigest() != expected:
        fail("manifest_checksum_mismatch")
    doc = decode(raw)
    if not isinstance(doc, dict) or set(doc) != {"format", "copies"} or type(doc["format"]) is not int \
            or doc["format"] != 1 or not isinstance(doc["copies"], list) or not 1 <= len(doc["copies"]) <= 16:
        fail("invalid_copy_manifest")
    devices, registers, files = set(), set(), set()
    for entry in doc["copies"]:
        if not isinstance(entry, dict) or set(entry) != {"file", "sha256", "device_uuid", "store", "register", "time_zone"} \
                or not matches(DBNAME, entry["file"]) or not matches(SHA, entry["sha256"]) \
                or not matches(KEY, entry["store"]) or not matches(KEY, entry["register"]) \
                or not matches(ZONE, entry["time_zone"]):
            fail("invalid_copy_mapping")
        device = parse_uuid(entry["device_uuid"])
        pair = (entry["store"].casefold(), entry["register"].casefold())
        if device in devices or pair in registers or entry["file"].casefold() in files:
            fail("duplicate_device_register_or_copy")
        devices.add(device)
        registers.add(pair)
        files.add(entry["file"].casefold())
        ZoneInfo(entry["time_zone"])
    return doc["copies"]


@contextmanager
def verified_copy(path, expected):
    no_sidecars(path)
    with tempfile.TemporaryDirectory(prefix="retail-shift-evidence-", dir="/tmp") as work:
        copy = Path(work) / "prepared.sqlite"
        result = hashlib.sha256()
        with fixed_file(path, DB_LIMIT) as (source, initial), copy.open("xb") as writer:
            header = source.read(16)
            if header != b"SQLite format 3\x00":
                fail("only_plain_sqlite_emulator_copies_supported")
            size = len(header)
            result.update(header)
            writer.write(header)
            for block in iter(lambda: source.read(1024 * 1024), b""):
                size += len(block)
                if size > DB_LIMIT:
                    fail("unsafe_or_oversized_input_file")
                result.update(block)
                writer.write(block)
        no_sidecars(path)
        if result.hexdigest() != expected:
            fail("copy_checksum_mismatch")
        copy.chmod(0o400)
        yield copy
        no_sidecars(copy)
        no_sidecars(path)
        if stamp(initial) != stamp(path.lstat()):
            fail("input_file_changed")


def monetary(value):
    if type(value) not in (int, Decimal) or not 0 <= value <= 999_999_999_999_999_999 or value != int(value):
        fail("invalid_fiscal_quantity_or_amount")
    return int(value)


def exact_utc(value):
    if not matches(UTC, value):
        fail("missing_or_invalid_utc_time")
    match = UTC.fullmatch(value)
    normalized = match[1] + "." + (match[2] or "").ljust(7, "0")
    parsed = datetime.fromisoformat(normalized + "+00:00")
    return normalized + "Z", parsed


def read_schema(db):
    db.execute("PRAGMA query_only=ON")
    db.execute("PRAGMA trusted_schema=OFF")
    if db.execute("PRAGMA user_version").fetchone() != (SCHEMA,) or db.execute("PRAGMA quick_check(1)").fetchone() != ("ok",):
        fail("unsupported_or_corrupt_fiscal_schema")
    objects = db.execute("SELECT type, name FROM sqlite_schema WHERE type IN ('table','view','trigger')").fetchall()
    if set(objects) != {("table", name) for name in TABLES} or len(objects) != len(TABLES):
        fail("unsupported_or_corrupt_fiscal_schema")
    for table, columns in TABLES.items():
        fields = db.execute(f"PRAGMA table_xinfo({table})").fetchall()
        if tuple(row[1] for row in fields) != columns or any(row[6] != 0 for row in fields):
            fail("unsupported_or_corrupt_fiscal_schema")
    if db.execute("PRAGMA foreign_key_check").fetchone() is not None:
        fail("fiscal_foreign_key_mismatch")
    if db.execute("""
        SELECT 1 FROM fiscal_emulator_sale AS r
        LEFT JOIN fiscal_emulator_shift AS s ON r.shift_id = s.id
        LEFT JOIN fiscal_emulator_sale AS original ON r.return_of = original.receipt_id
        WHERE s.id IS NULL OR (r.return_of IS NOT NULL AND
            (original.receipt_id IS NULL OR original.return_of IS NOT NULL OR original.document_number >= r.document_number))
        LIMIT 1
        """).fetchone():
        fail("unproven_sale_or_return_in_journal")


def verify_rows(db, shift, opened, closed):
    # Recalculate strictly from allowed columns. Never select receipt payloads or marks.
    totals = [[0] * 5, [0] * 5]
    for confirmed, is_return, gross, vat, card, bonus in db.execute("""
        SELECT confirmed_at, return_of IS NOT NULL, total_kopecks, vat_kopecks, card_payment_kopecks, bonus_payment_kopecks
        FROM fiscal_emulator_sale WHERE shift_id = ?
        """, (shift,)):
        utc, _ = exact_utc(confirmed)
        values = [monetary(value) for value in (gross, vat, card, bonus)]
        if not opened <= utc <= closed or values[1] > values[0] or values[2] + values[3] > values[0]:
            fail("invalid_fiscal_document_in_shift")
        row = totals[is_return]
        row[0] += 1
        for index, value in enumerate(values, 1):
            row[index] = monetary(row[index] + value)
    return totals


def verified_shift(db, row, device, entry, zone, previous_end):
    number, shift, opened, opener, size, report_bytes = row
    if report_bytes is None:
        fail("open_shift_in_copy")
    if type(number) is not int or number < 1 or type(size) is not int or not 1 <= size <= META_LIMIT \
            or not isinstance(report_bytes, bytes):
        fail("invalid_saved_z_report")
    parse_uuid(shift)
    opened_utc, opened_time = exact_utc(opened)
    report = decode(report_bytes)
    identity = report["Shift"]
    closed_utc, closed_time = exact_utc(report["GeneratedAt"])
    if report.get("IsClosing") is not True or identity["Id"] != shift or identity["DeviceId"] != device \
            or type(identity["Number"]) is not int or identity["Number"] != number \
            or exact_utc(identity["OpenedAt"])[0] != opened_utc or identity["OpenedBy"]["Id"] != parse_uuid(opener) \
            or closed_utc < opened_utc or previous_end is not None and opened_utc < previous_end:
        fail("z_report_shift_identity_or_boundary_mismatch")

    sales, returns = verify_rows(db, shift, opened_utc, closed_utc)
    refund = report["Returns"]
    if sales != list(map(monetary, (report["SaleCount"], report["TotalKopecks"], report["VatKopecks"],
                                    report.get("CardPaidKopecks", 0), report.get("BonusPaidKopecks", 0)))) \
            or returns != list(map(monetary, (refund["Count"], refund["TotalKopecks"], refund["VatKopecks"],
                                              report.get("CardReturnedKopecks", 0), report.get("BonusReturnedKopecks", 0)))):
        fail("z_report_totals_do_not_match_documents")
    open_day = opened_time.astimezone(zone).date().isoformat()
    close_day = closed_time.astimezone(zone).date().isoformat()
    return (entry["store"], entry["register"], device, shift, number, "closed", entry["time_zone"],
            opened_utc, closed_utc, open_day, close_day, "yes" if open_day != close_day else "no",
            sales[0], returns[0], sales[1], returns[1], sales[2], returns[2], sales[3], returns[3],
            sales[4], returns[4], sales[1] - sales[3] - sales[4], returns[1] - returns[3] - returns[4])


def read_copy(bundle, entry, remaining):
    with verified_copy(bundle / entry["file"], entry["sha256"]) as copy, \
            closing(sqlite3.connect(copy.as_uri() + "?mode=ro&immutable=1", uri=True)) as db:
        read_schema(db)
        devices = db.execute("SELECT singleton, id FROM fiscal_emulator_device LIMIT 2").fetchall()
        if devices != [(1, entry["device_uuid"])]:
            fail("manifest_device_does_not_match_copy")
        if db.execute("SELECT 1 FROM fiscal_emulator_shift WHERE z_report IS NULL LIMIT 1").fetchone():
            fail("open_shift_in_copy")
        zone = ZoneInfo(entry["time_zone"])
        prior = None
        rows = []
        for record in db.execute("""
            SELECT number, id, opened_at, opened_by, length(z_report),
                   CASE WHEN length(z_report) BETWEEN 1 AND ? THEN z_report END
            FROM fiscal_emulator_shift ORDER BY number LIMIT ?
            """, (META_LIMIT, remaining + 1)):
            if len(rows) == remaining:
                fail("too_many_closed_shifts")
            verified = verified_shift(db, record, entry["device_uuid"], entry, zone, prior)
            prior = verified[8]
            rows.append(verified)
        if not rows:
            fail("copy_contains_no_proven_closed_shift")
        return rows


def write_output(output, rows, entries, manifest_sha):
    output.mkdir(mode=0o700)
    try:
        actual = output / "shift-evidence.csv"
        with actual.open("x", encoding="utf-8", newline="") as file:
            writer = csv.writer(file, lineterminator="\n")
            writer.writerow(FIELDS)
            writer.writerows(rows)
        checksum = hashlib.sha256(actual.read_bytes()).hexdigest()
        with (output / "evidence-manifest.json").open("x", encoding="utf-8") as file:
            json.dump({
                "format": 1, "source": "closed_plain_sqlite_emulator_copy", "schema_user_version": SCHEMA,
                "copy_manifest_sha256": manifest_sha, "evidence_sha256": checksum, "closed_shift_count": len(rows),
                "overnight_shift_count": sum(row[11] == "yes" for row in rows), "valid_pilot_shift_input": False,
                "pilot_fields_not_inferred": PILOT_NOT_DERIVED,
                "sources": [{key: entry[key] for key in ("store", "register", "device_uuid", "time_zone", "sha256")}
                            for entry in entries],
            }, file, ensure_ascii=False, indent=2)
            file.write("\n")
    except BaseException:
        shutil.rmtree(output)
        raise


def export(bundle, manifest_sha, output):
    if not sys.platform.startswith("linux") or os.geteuid() == 0:
        fail("run_as_unprivileged_linux_operator")
    bundle = bundle.absolute()
    output = output.absolute()
    if output.parent.resolve(strict=True) != output.parent or output == bundle or output.is_relative_to(bundle) \
            or os.path.lexists(output):
        fail("use_a_new_output_directory_outside_the_private_bundle")
    root_id = private_directory(bundle)
    entries = load_manifest(bundle, manifest_sha)
    # A fixture bundle contains only declared immutable copies and its manifest.
    if {entry.name for entry in bundle.iterdir()} != {"manifest.json", *(entry["file"] for entry in entries)}:
        # Keep the more precise refusal for journal sidecars.
        for entry in entries:
            no_sidecars(bundle / entry["file"])
        fail("bundle_must_contain_only_verified_copies_and_manifest")
    rows = []
    for entry in entries:
        rows.extend(read_copy(bundle, entry, SHIFT_LIMIT - len(rows)))
    if root_id != private_directory(bundle) or len({row[3] for row in rows}) != len(rows):
        fail("bundle_changed_or_duplicate_shift_uuid")
    for entry in entries:
        no_sidecars(bundle / entry["file"])
    rows.sort(key=lambda row: (row[0], row[1], row[7], row[4]))
    write_output(output, rows, entries, manifest_sha)
    return len(rows)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("bundle", type=Path, help="private directory with pre-staged copies and manifest.json")
    parser.add_argument("--manifest-sha256", required=True, help="expected manifest digest from approval receipt")
    parser.add_argument("output", type=Path, help="new directory outside the bundle")
    args = parser.parse_args()
    try:
        count = export(args.bundle, args.manifest_sha256, args.output)
    except Refused as problem:
        print(json.dumps({"error": str(problem)}))
        return 2
    except (OSError, sqlite3.Error, ValueError, TypeError, KeyError, AttributeError):
        print(json.dumps({"error": "invalid_or_unavailable_shift_evidence"}))
        return 2
    print(json.dumps({"source": "closed_emulator_copy", "closed_shifts": count, "wrote_shifts_csv": False}))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
