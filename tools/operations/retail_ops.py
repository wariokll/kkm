"""Retail maintenance CLI. Python 3.10+, PostgreSQL client tools, age."""
import argparse
import datetime as dt
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import socket
import subprocess as sp
import sys
import tempfile
import uuid

# Static SQL only. Never return logins, database names, messages, or payloads.
SUMMARY = """
SELECT json_build_object(
 'schema', (SELECT max(version) FROM public.inventory_schema),
 'events', (SELECT count(*) FROM public.prototype_events),
 'movements', (SELECT count(*) FROM public.inventory_movement),
 'stock_milli', (SELECT coalesce(sum(quantity_milli),0) FROM public.inventory_movement),
 'audit_head_ok', COALESCE((SELECT position=(SELECT count(*) FROM public.audit_entry)
     AND hash=COALESCE((SELECT hash FROM public.audit_entry ORDER BY position DESC LIMIT 1),
                       decode(repeat('00',32),'hex'))
     FROM public.audit_head WHERE singleton), false),
 'pending', count(*) FILTER (WHERE status IN (1,2)),
 'failed', count(*) FILTER (WHERE status IN (4,5)),
 'review', count(*) FILTER (WHERE status=5 OR reconcile_required)
) FROM public.integration_exchange
"""


def summary(db):
    result = sp.run(["psql", "-XAtw", "-v", "ON_ERROR_STOP=1", "-d", db, "-c", SUMMARY],
                    check=True, stdout=sp.PIPE, stderr=sp.DEVNULL, timeout=60)
    data = json.loads(result.stdout)
    if not data["schema"] or not data["audit_head_ok"]:
        raise ValueError("Invalid schema or audit head")
    return data


def refund_count(db, sql):
    result = sp.run(["psql", "-XAtw", "-v", "ON_ERROR_STOP=1", "-d", db, "-c", sql],
                    check=True, stdout=sp.PIPE, stderr=sp.DEVNULL, timeout=30)
    value = result.stdout.strip()
    if not value.isdigit():
        raise ValueError("Could not verify outstanding register returns")
    return int(value)


def open_return_approvals(db, schema):
    """Include approvals created before the explicit cash allocation ledger."""
    if type(schema) is not int or schema < 1:
        raise ValueError("Invalid inventory schema for refund reconciliation")
    if schema < 13:
        return 0
    return refund_count(db, """
        SELECT count(*) FROM public.inventory_register_return_approval AS approval
        WHERE NOT EXISTS (SELECT 1 FROM public.inventory_register_return AS posted
                          WHERE posted.receipt_id = approval.receipt_id);
    """)


def open_cash_returns(db, schema):
    """Count return approvals still awaiting reconciliation, not historical rows."""
    if type(schema) is not int or schema < 1:
        raise ValueError("Invalid inventory schema for refund reconciliation")
    if schema < 37:
        return 0
    return refund_count(db, """
        SELECT count(DISTINCT receipt_id) FROM public.inventory_register_cash_return_part WHERE NOT posted;
    """)


def sha256(file):
    digest = hashlib.sha256()
    for chunk in iter(lambda: file.read(1024 * 1024), b""):
        digest.update(chunk)
    file.seek(0)
    return digest.hexdigest()


def pipeline(left, right, source, target):
    # Both processes must succeed; a successful consumer alone is not evidence.
    with sp.Popen(left, stdin=source, stdout=sp.PIPE, stderr=sp.DEVNULL) as producer:
        try:
            with sp.Popen(right, stdin=producer.stdout, stdout=target, stderr=sp.DEVNULL) as sink:
                producer.stdout.close()
                try:
                    sink_status = sink.wait(timeout=7200)
                finally:
                    if sink.poll() is None:
                        sink.kill()
            producer_status = producer.wait(timeout=30)
        finally:
            if producer.poll() is None:
                producer.kill()
        if producer_status or sink_status:
            raise RuntimeError(f"{left[0]}={producer_status}, {right[0]}={sink_status}")


def backup(database, recipient, directory):
    if not re.fullmatch(r"[a-zA-Z_][a-zA-Z0-9_]{0,62}", database):
        raise ValueError("Use a plain database name")
    if not re.fullmatch(r"age1[a-z0-9]{58}", recipient):
        raise ValueError("Use the full age public key")
    summary(database)
    stamp = dt.datetime.now(dt.timezone.utc).strftime("%Y%m%dT%H%M%SZ")
    destination = directory / f"retail-{stamp}-{uuid.uuid4().hex}.dump.age"
    with tempfile.TemporaryDirectory(dir=directory) as tmp:
        encrypted = Path(tmp) / "backup"
        with encrypted.open("x+b") as output:
            pipeline(["pg_dump", "-w", "-Fc", "--no-owner", "--no-privileges", "-d", database],
                     ["age", "--encrypt", "--recipient", recipient],
                     sp.DEVNULL, output)
            output.flush()
            os.fsync(output.fileno())
            if not output.tell():
                raise RuntimeError("Empty backup")
            output.seek(0)
            digest = sha256(output)
        encrypted.replace(destination)
    return {"archive": destination.name, "sha256": digest}


def restore(archive, digest, keep, identity):
    # Never accept a destination from the caller or replace an existing database.
    name = "retail_drill_" + uuid.uuid4().hex
    with archive.open("rb") as source:
        if sha256(source) != digest.lower():
            raise ValueError("Backup checksum mismatch")
        sp.run(["createdb", "-w", "-T", "template0", name], check=True, stderr=sp.DEVNULL)
        try:
            pipeline(["age", "--decrypt", "--identity", str(identity.resolve())],
                     ["pg_restore", "-w", "--single-transaction", "--no-owner", "--no-privileges",
                      "--exit-on-error", "-d", name], source, sp.DEVNULL)
            data = summary(name)
            if keep:
                data["restored_database"] = name
            return data
        except BaseException:
            keep = False
            raise
        finally:
            if not keep:
                try:
                    sp.run(["dropdb", "-w", name], check=True, stderr=sp.DEVNULL)
                except (OSError, sp.CalledProcessError) as error:
                    raise RuntimeError(f"Clean up temporary database {name} manually") from error


def health(database, port, volume, min_free_mib, max_queue):
    if not re.fullmatch(r"[a-zA-Z_][a-zA-Z0-9_]{0,62}", database):
        raise ValueError("Use a plain database name")
    if min_free_mib < 0 or max_queue < 0 or not 1 <= port <= 65535:
        raise ValueError("Invalid thresholds or port")
    data = summary(database)
    data["free_mib"] = shutil.disk_usage(volume).free // (1024 * 1024)
    data["tcp"] = False
    try:
        with socket.create_connection(("127.0.0.1", port), timeout=3):
            data["tcp"] = True
    except OSError:
        pass
    data["alerts"] = [label for label, bad in (
        ("server_port", not data["tcp"]), ("disk", data["free_mib"] < min_free_mib),
        ("queue", data["pending"] > max_queue), ("gis_review", data["review"] > 0)) if bad]
    return data


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    sub = parser.add_subparsers(dest="action", required=True)
    save = sub.add_parser("backup")
    save.add_argument("database")
    save.add_argument("recipient", help="trusted age public key")
    save.add_argument("directory", type=Path)
    drill = sub.add_parser("restore")
    drill.add_argument("archive", type=Path)
    drill.add_argument("sha256", help="from a trusted, independently stored backup receipt")
    drill.add_argument("--identity", type=Path, required=True)
    drill.add_argument("--keep", action="store_true", help="keep a NEW database after a successful drill")
    probe = sub.add_parser("health")
    probe.add_argument("database")
    probe.add_argument("volume", type=Path)
    probe.add_argument("--port", type=int, default=5080)
    probe.add_argument("--min-free-mib", type=int, default=2048)
    probe.add_argument("--max-queue", type=int, default=100)
    args = parser.parse_args()
    os.environ.setdefault("PGCONNECT_TIMEOUT", "10")
    if args.action == "health":
        data = health(args.database, args.port, args.volume, args.min_free_mib, args.max_queue)
    elif args.action == "backup":
        data = backup(args.database, args.recipient, args.directory)
    else:
        data = restore(args.archive, args.sha256, args.keep, args.identity)
    data["utc"] = dt.datetime.now(dt.timezone.utc).isoformat()
    print(json.dumps(data, sort_keys=True))
    return 2 if data.get("alerts") else 0


if __name__ == "__main__":
    try:
        sys.exit(main())
    except (ValueError, RuntimeError) as error:
        print(json.dumps({"error": str(error)}), file=sys.stderr)
        sys.exit(1)
    except (OSError, sp.SubprocessError) as error:
        print(json.dumps({"error": type(error).__name__}), file=sys.stderr)
        sys.exit(1)
