"""Read-only local readiness report for explicitly enrolled emulator directories."""

import argparse
import datetime as dt
import json
import os
from pathlib import Path
import re
import stat
import subprocess as sp
import sys

import retail_register_update as updater


LIMIT = 16
ALIAS = re.compile(r"[A-Za-z0-9][A-Za-z0-9_.-]{0,31}\Z")
STATUS_SCRIPT = Path(__file__).with_name("retail_register_update.py")


def unique_keys(items):
    result = {}
    for key, value in items:
        if key in result:
            raise ValueError("Duplicate manifest fields")
        result[key] = value
    return result


def private_existing_directory(value):
    if not isinstance(value, str) or not Path(value).is_absolute():
        raise ValueError("Use absolute local paths")
    candidate = Path(value)
    actual = candidate.resolve(strict=True)
    metadata = actual.stat()
    if candidate != actual or not stat.S_ISDIR(metadata.st_mode):
        raise ValueError("Use canonical directories without symlinks")
    if metadata.st_uid != os.geteuid() or metadata.st_mode & 0o077:
        raise ValueError("Directories must be private and owned by the operator")
    return actual


def read_config(path):
    # The manifest contains only local paths and anonymized names, never a secret.
    with path.open("rb") as source:
        raw = source.read(65537)
    if len(raw) > 65536:
        raise ValueError("Oversized register manifest")
    doc = json.loads(raw, object_pairs_hook=unique_keys)
    if not isinstance(doc, dict) or set(doc) != {"registers"}:
        raise ValueError("Expected a registers list")
    supplied = doc["registers"]
    if not isinstance(supplied, list) or not 1 <= len(supplied) <= LIMIT:
        raise ValueError("Use 1 to 16 local emulators")
    aliases, directories, result = set(), [], []
    for item in supplied:
        if not isinstance(item, dict) or set(item) != {"name", "root", "data"}:
            raise ValueError("Unexpected register fields")
        name = item["name"]
        if not isinstance(name, str) or not ALIAS.fullmatch(name) or name.casefold() in aliases:
            raise ValueError("Use unique anonymized register names")
        root, data = (private_existing_directory(item[field]) for field in ("root", "data"))
        for path in (root, data):
            if any(path.is_relative_to(other) or other.is_relative_to(path) for other in directories):
                raise ValueError("All deployment and data directories must be distinct and non-nested")
            directories.append(path)
        aliases.add(name.casefold())
        result.append((name, root, data))
    return result


def active_release(root, data):
    path = root / "active.json"
    if path.is_symlink() or not path.is_file():
        raise ValueError("Missing or invalid active release")
    state = updater.read_enrolled(root, data)
    destination = updater.release(root, state["current"])
    executable = updater.binary(destination, updater.common.rid())
    if executable.resolve(strict=True) != executable or not executable.is_file() or not os.access(executable, os.X_OK):
        raise ValueError("No accessible active emulator binary")
    return state


def check_one(root, data, package=None, digest=None):
    try:
        start = active_release(root, data)
        # Reuse the same enrolled-emulator, locking, integrity, shift and queue checks
        # as the single-register updater. Do not separately open its SQLite files.
        action = ["check"] if package is None else ["plan", str(package), digest]
        result = sp.run([sys.executable, "-B", str(STATUS_SCRIPT), "--root", str(root), "--data", str(data), *action],
                        stdin=sp.DEVNULL, capture_output=True, check=False)
        if result.returncode:
            try:
                error = json.loads(result.stderr).get("error")
            except (ValueError, AttributeError):
                error = None
            reason = {
                "Register is open or a maintenance lock needs manual reconciliation": "register_busy",
                "Fiscal shift is open": "shift_open",
                "Register has pending work": "pending_operations",
                "Unknown local database schema": "unknown_schema",
                "Package checksum mismatch": "package_checksum",
                "Package requires a different predecessor": "package_predecessor",
            }.get(error if isinstance(error, str) else None)
            return {"status": "blocked", **({"reason": reason} if reason else {})}
        report = json.loads(result.stdout)
        if not isinstance(report, dict) or type(report.get("pending")) is not int or report["pending"] != 0 \
                or report.get("shift_open") is not False or report.get("schemas") != updater.SCHEMA:
            return {"status": "unknown"}
        storage = report.get("storage")
        if storage not in ("plain", "sqlcipher") or storage != start["storage"]:
            return {"status": "unknown"}
        if (report.get("version") != start["current"]["version"] or
                report.get("generation") != start["current"]["id"] or
                start != active_release(root, data)):
            return {"status": "changed_during_check"}
        details = {"version": start["current"]["version"], "storage": storage}
        if package is not None:
            candidate = report.get("candidate_version")
            if (report.get("sha256") != digest or report.get("authorizes_update") is not False
                    or updater.common.version(candidate) <= updater.common.version(details["version"])):
                return {"status": "unknown"}
            return {"status": "candidate_checked", **details, "candidate_version": candidate}
        return {"status": "ready_at_check", **details}
    except (OSError, ValueError, KeyError, TypeError, sp.SubprocessError):
        return {"status": "unknown"}


def validate_package(path, digest, registers):
    if not updater.common.DIGEST.fullmatch(digest):
        raise ValueError("Invalid package digest")
    actual = path.resolve(strict=True)
    metadata = actual.stat()
    if (path.absolute() != actual or not stat.S_ISREG(metadata.st_mode) or
            any(actual.is_relative_to(directory) for _, root, data in registers for directory in (root, data))):
        raise ValueError("Use a regular package outside all registered directories")
    return actual


def rollout_plan(registers, package, digest):
    checks = []
    stopped_at = None
    for name, root, data in registers:
        if stopped_at is None:
            result = check_one(root, data, package, digest)
            if result["status"] != "candidate_checked":
                stopped_at = name
        else:
            result = {"status": "not_checked_after_stop"}
        checks.append({"name": name, **result})
    return {"package_sha256": digest, "stopped_at": stopped_at, "registers": checks,
            "mode": "rollout_dry_run", "on_failure": "stop_before_next",
            "recheck_before_install": True}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("manifest", type=Path)
    parser.add_argument("--package", type=Path, help="trusted candidate for ordered rollout dry run")
    parser.add_argument("--sha256", help="expected digest from an independent release receipt")
    args = parser.parse_args()
    if (args.package is None) != (args.sha256 is None):
        parser.error("--package and --sha256 are required together")
    if not sys.platform.startswith("linux") or os.geteuid() == 0:
        parser.error("Use a non-root Linux operator account")
    if os.environ.get("RETAIL_KKT_DRIVER") != "emulator":
        parser.error("Set RETAIL_KKT_DRIVER=emulator explicitly")
    try:
        registers = read_config(args.manifest)
    except (ValueError, OSError):
        # Never leak paths or copy arbitrary manifest content into the output.
        print(json.dumps({"error": "invalid_local_manifest"}), file=sys.stderr)
        return 2
    if args.package is None:
        checks = [{"name": name, **check_one(root, data)} for name, root, data in registers]
        report = {"registers": checks}
        passed = all(check["status"] == "ready_at_check" for check in checks)
    else:
        try:
            package = validate_package(args.package, args.sha256, registers)
        except (OSError, ValueError):
            print(json.dumps({"error": "invalid_local_package"}), file=sys.stderr)
            return 2
        report = rollout_plan(registers, package, args.sha256)
        passed = report["stopped_at"] is None
    print(json.dumps({"checked_utc": dt.datetime.now(dt.timezone.utc).isoformat(), **report,
                      "scope": "local_emulators_only", "authorizes_update": False}, sort_keys=True))
    return 0 if passed else 1


if __name__ == "__main__":
    sys.exit(main())
