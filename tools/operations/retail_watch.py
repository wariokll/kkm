"""Periodic local retail checks with durable, deduplicated alert transitions."""
import argparse
from contextlib import contextmanager
import datetime as dt
import fcntl
import json
import os
import re
from pathlib import Path
import subprocess as sp
import sys
import time
import uuid

import retail_diagnostics as diag


@contextmanager
def singleton(state):
    fd = os.open(state.with_name(state.name + ".lock"), os.O_CREAT | os.O_RDWR, 0o600)
    try:
        try:
            fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except BlockingIOError as error:
            raise ValueError("A local monitor already owns this state file") from error
        yield
    finally:
        os.close(fd)


def atomic_write(path, body):
    tmp = path.with_name("." + uuid.uuid4().hex)
    try:
        fd = os.open(tmp, os.O_CREAT | os.O_EXCL | os.O_WRONLY, 0o600)
        with os.fdopen(fd, "w", encoding="utf-8") as file:
            file.write(body)
            file.flush()
            os.fsync(file.fileno())
        tmp.replace(path)
        parent = os.open(path.parent, os.O_RDONLY)
        try:
            os.fsync(parent)
        finally:
            os.close(parent)
    finally:
        if tmp.exists():
            tmp.unlink()


def previous_alerts(state):
    if not state.exists():
        return set()
    with state.open("rb") as file:
        raw = file.read(32769)
    if len(raw) > 32768:
        raise ValueError("Oversized monitor state")
    value = json.loads(raw)
    if set(value) != {"version", "active", "checked_utc", "probe_ok"} or value["version"] != 1:
        raise ValueError("Invalid monitor state")
    labels = value["active"]
    if not isinstance(labels, list) or not all(isinstance(s, str) and s.isascii() and s.replace("_", "").isalnum()
                                               for s in labels):
        raise ValueError("Invalid monitor alert labels")
    return set(labels)


def observe(state, prometheus, probe, emit=print, now=time.time):
    last = previous_alerts(state)
    stamp = now()
    try:
        report = probe()
        active = set(report["alerts"])
        ok = True
    except (OSError, ValueError, sp.SubprocessError):
        # A failed probe is not evidence that known conditions recovered.
        active = last | {"probe_unavailable"}
        report = {"metrics": {}}
        ok = False
    report["metrics"]["watch_probe_up"] = int(ok)
    report["metrics"]["watch_unix_seconds"] = int(stamp)
    report["metrics"]["watch_alerts_active"] = len(active)
    if prometheus is not None:
        atomic_write(prometheus, diag.prometheus(report))
    utc = dt.datetime.fromtimestamp(stamp, dt.timezone.utc).isoformat()
    # Persist the new state first so repeated timer starts never emit the same
    # alert. A crash before emitting is visible via state/metrics inspection.
    atomic_write(state, json.dumps({"version": 1, "checked_utc": utc, "active": sorted(active),
                                    "probe_ok": ok}, sort_keys=True) + "\n")
    for kind, labels in (("opened", active - last), ("cleared", last - active)):
        for label in sorted(labels):
            emit(json.dumps({"utc": utc, "event": kind, "alert": label}, sort_keys=True))
    return active


def run(args):
    if (not re.fullmatch(r"[A-Za-z_][A-Za-z0-9_]{0,62}", args.database) or
        not 1 <= args.interval <= 86400 or not 1 <= args.checks <= 1440 or
        not 0 <= args.free_mib or not 0 <= args.queue or not 1 <= args.port <= 65535 or
        args.queue_age < 0 or args.recent_failures < 0 or
        args.prometheus is not None and args.state.resolve() == args.prometheus.resolve() or
        args.state.is_symlink() or args.prometheus is not None and args.prometheus.is_symlink()):
        raise ValueError("Invalid monitoring settings")
    os.environ.setdefault("PGCONNECT_TIMEOUT", "10")
    active = set()
    with singleton(args.state):
        for index in range(args.checks):
            active = observe(args.state, args.prometheus, lambda: diag.collect(
                args.database, args.volume, args.port, args.free_mib, args.queue,
                args.queue_age, args.recent_failures, args.fiscal),
                lambda line: print(line, flush=True))
            if index < args.checks - 1:
                time.sleep(args.interval)
    return 2 if active else 0


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("database")
    parser.add_argument("volume", type=Path)
    parser.add_argument("--state", type=Path, required=True)
    parser.add_argument("--prometheus", type=Path)
    parser.add_argument("--fiscal", type=Path)
    parser.add_argument("--interval", type=int, default=60, help="seconds after a check completes")
    parser.add_argument("--checks", type=int, default=1)
    parser.add_argument("--port", type=int, default=5080)
    parser.add_argument("--free-mib", type=int, default=2048)
    parser.add_argument("--queue", type=int, default=100)
    parser.add_argument("--queue-age", type=int, default=300)
    parser.add_argument("--recent-failures", type=int, default=0)
    return run(parser.parse_args())


if __name__ == "__main__":
    try:
        sys.exit(main())
    except (ValueError, KeyError, TypeError, OSError) as error:
        print(type(error).__name__, file=sys.stderr)
        sys.exit(1)
