"""One-command sanitized diagnostics and metrics for a Retail installation."""
import argparse
import datetime as dt
import json
import os
from pathlib import Path
import subprocess as sp
import sys
import zipfile

import retail_ops

RECENT = """
SELECT json_build_object(
 'eligible_queue_age_s', (SELECT COALESCE(floor(GREATEST(0,extract(epoch FROM
        (now()-min(available_at))))),0)::bigint FROM public.integration_exchange
        WHERE status IN (1,2) AND available_at<=now()),
 'integration_failures_15m', (SELECT count(*) FROM public.integration_exchange_history
        WHERE status IN (4,5) AND occurred_at>=now()-interval '15 minutes')
)
"""


def recent(db):
    result = sp.run(["psql", "-XAtw", "-v", "ON_ERROR_STOP=1", "-d", db, "-c", RECENT],
                    check=True, stdout=sp.PIPE, stderr=sp.DEVNULL, timeout=60)
    return json.loads(result.stdout)


def fiscal(path, now, max_age):
    """Retain numeric states only, never raw IDs, operator or driver messages."""
    with path.open("rb") as file:
        age = (now.timestamp() - os.fstat(file.fileno()).st_mtime)
        if age < -30 or age > max_age:
            return {"fiscal_snapshot_stale": 1}
        raw = file.read(32769)
    if len(raw) > 32768:
        raise ValueError("Oversized fiscal status")
    status = json.loads(raw)
    storage, shift = status["Storage"], status["OpenShift"]
    hardware_open = status.get("HardwareShiftOpen", False)
    if type(hardware_open) is not bool:
        raise ValueError("Invalid hardware shift state")
    data = {"fiscal_snapshot_stale": 0, "fiscal_attention": int(bool(status["Attention"])),
            "shift_open": int(shift is not None or hardware_open)}
    for property_name, metric in (("Validity", "fiscal_storage_limit"), ("Capacity", "fiscal_capacity_limit")):
        val = storage[property_name]
        if type(val) is not int or val not in {0, 1, 2}:
            raise ValueError("Invalid fiscal status")
        data[metric] = val
    # Some drivers return an unknown validity; expose that separately.
    data["fiscal_expiration_known"] = int(storage["HasExpiration"] is True)
    data["fiscal_documents_known"] = int(storage["HasDocumentsRemaining"] is True)
    if shift is not None:
        deadline = dt.datetime.fromisoformat(shift["ClosesBy"])
        if deadline.tzinfo is None:
            raise ValueError("Expected fiscal deadline with timezone")
        remain = int((deadline - now).total_seconds())
        data["shift_seconds_remaining"] = remain
        data["shift_limit"] = 2 if remain <= 0 else (1 if remain <= 3600 else 0)
    return data


def collect(database, volume, port, free_mib, queue, queue_age, max_recent_failures,
            fiscal_path=None, fiscal_max_age=90):
    if (queue_age < 0 or max_recent_failures < 0 or not 1 <= fiscal_max_age <= 3600):
        raise ValueError("Invalid diagnostic thresholds")
    now = dt.datetime.now(dt.timezone.utc)
    info = retail_ops.health(database, port, volume, free_mib, queue)
    data = {
        "schema_version": info["schema"], "server_tcp_up": int(info["tcp"]), "disk_free_mib": info["free_mib"],
        "integration_pending": info["pending"], "integration_review": info["review"],
        "audit_head_ok": int(info["audit_head_ok"]), **recent(database)
    }
    alerts = list(info["alerts"])
    if info["schema"] >= 13:
        data["return_approvals_awaiting_reconciliation"] = retail_ops.open_return_approvals(database, info["schema"])
        if data["return_approvals_awaiting_reconciliation"]:
            alerts.append("return_approvals_awaiting_reconciliation")
    if info["schema"] >= 37:
        data["cash_refunds_awaiting_reconciliation"] = retail_ops.open_cash_returns(database, info["schema"])
        if data["cash_refunds_awaiting_reconciliation"]:
            alerts.append("cash_refunds_awaiting_reconciliation")
    if data["eligible_queue_age_s"] > queue_age:
        alerts.append("gis_queue_stale")
    if data["integration_failures_15m"] > max_recent_failures:
        alerts.append("gis_failure_rate")
    if fiscal_path is not None:
        try:
            state = fiscal(fiscal_path, now, fiscal_max_age)
        except (ValueError, KeyError, TypeError, OSError):
            state = {"fiscal_snapshot_invalid": 1}
        data.update(state)
        alerts.extend(name for name in ("fiscal_snapshot_stale", "fiscal_snapshot_invalid",
                                       "fiscal_attention", "shift_limit", "fiscal_storage_limit",
                                       "fiscal_capacity_limit") if state.get(name, 0) > 0)
    return {"captured_utc": now.isoformat(), "metrics": data, "alerts": alerts}


def prometheus(report):
    return "".join(f"# TYPE retail_{name} gauge\nretail_{name} {value}\n"
                   for name, value in sorted(report["metrics"].items()))


def save_bundle(path, report):
    # Only the three fixed, deliberately sanitized entries. No env, logs, paths,
    # raw status snapshots, database or credentials are included.
    fd = os.open(path, os.O_CREAT | os.O_EXCL | os.O_WRONLY, 0o600)
    with os.fdopen(fd, "wb") as target:
        try:
            with zipfile.ZipFile(target, "w", compression=zipfile.ZIP_DEFLATED) as bundle:
                bundle.writestr("diagnostics.json", json.dumps(report, indent=2))
                bundle.writestr("retail.prom", prometheus(report))
                bundle.writestr("README.txt", "Server reachability is TCP only. Fiscal data are optional.\n")
            target.flush()
            os.fsync(target.fileno())
        except BaseException:
            target.close()
            path.unlink()
            raise


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("database")
    parser.add_argument("volume", type=Path)
    parser.add_argument("--port", type=int, default=5080)
    parser.add_argument("--free-mib", type=int, default=2048)
    parser.add_argument("--queue", type=int, default=100)
    parser.add_argument("--queue-age", type=int, default=300)
    parser.add_argument("--max-recent-failures", type=int, default=0)
    parser.add_argument("--fiscal", type=Path)
    parser.add_argument("--fiscal-max-age", type=int, default=90)
    parser.add_argument("--format", choices=["json", "prometheus"], default="json")
    parser.add_argument("--bundle", type=Path)
    args = parser.parse_args()
    os.environ.setdefault("PGCONNECT_TIMEOUT", "10")
    report = collect(args.database, args.volume, args.port, args.free_mib, args.queue,
                     args.queue_age, args.max_recent_failures, args.fiscal, args.fiscal_max_age)
    if args.bundle:
        save_bundle(args.bundle, report)
    if args.format == "json":
        print(json.dumps(report, sort_keys=True))
    else:
        sys.stdout.write(prometheus(report))
    return 2 if report["alerts"] else 0


if __name__ == "__main__":
    try:
        sys.exit(main())
    except (ValueError, OSError, sp.SubprocessError) as error:
        print(type(error).__name__, file=sys.stderr)
        sys.exit(1)
