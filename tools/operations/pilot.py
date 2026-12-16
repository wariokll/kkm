"""Aggregate completed pilot shifts and reconcile inventory. No live system access."""
import argparse
import csv
import datetime as dt
import json
from pathlib import Path
import re
import sys

SHIFTS = "day,store,register,shift,sales,failed,p95_ms,support,gis_manual,recovery_s,critical"
STOCK = "day,store,warehouse,product,lot,quantity_milli"


def records(path, fields):
    with path.open(encoding="utf-8-sig", newline="") as file:
        reader = csv.reader(file, strict=True)
        if next(reader, None) != fields.split(","):
            raise ValueError(f"{path.name}: expected {fields}")
        for row in reader:
            if len(row) != len(fields.split(",")) or any(not v or v != v.strip() for v in row):
                raise ValueError(f"{path.name}:{reader.line_num}: invalid column")
            day = dt.date.fromisoformat(row[0])
            if str(day) != row[0]:
                raise ValueError("Expected YYYY-MM-DD")
            yield (day, *row[1:])


def number(value, signed=False):
    if not re.fullmatch(r"-?[0-9]{1,18}" if signed else r"[0-9]{1,18}", value):
        raise ValueError("Expected integer of up to 18 digits")
    return int(value)


def snapshot(path):
    balances = {}
    for *key, qty in records(path, STOCK):
        if tuple(key) in balances:
            raise ValueError(f"{path.name}: duplicate stock key")
        balances[tuple(key)] = number(qty, signed=True)
    return balances


def evaluate(shifts, reference, actual, through, weeks, stores):
    if weeks < 1 or weeks > 52 or not stores or len(stores) != len(set(stores)):
        raise ValueError("Set 1..52 weeks and distinct stores")
    if through >= dt.date.today():
        raise ValueError("Use completed local calendar days only")
    days = {(through - dt.timedelta(days=i), store) for i in range(weeks * 7) for store in stores}
    seen, working = set(), set()
    sales = failed = support = gis = critical = longest = worst_p95 = 0
    for day, store, register, shift, *counts in records(shifts, SHIFTS):
        if (day, store) not in days:
            continue
        key = (day, store, register, shift)
        if key in seen:
            raise ValueError("Duplicate shift")
        seen.add(key)
        working.add((day, store))
        total, errors, p95, calls, manual, recovery, bugs = map(number, counts)
        if errors > total or (total > errors and p95 == 0):
            raise ValueError("Inconsistent shift metrics")
        sales += total
        failed += errors
        support += calls
        gis += manual
        critical += bugs
        longest = max(longest, recovery)
        worst_p95 = max(worst_p95, p95)
    left, right = snapshot(reference), snapshot(actual)
    coverage = working & {k[:2] for k in left} & {k[:2] for k in right}
    missing = [{"day": str(day), "store": store} for day, store in sorted(days - coverage)]
    differences = []
    for key in sorted(left.keys() | right.keys()):
        if key[:2] in days and left.get(key) != right.get(key):
            day, store, warehouse, product, lot = key
            differences.append(dict(day=str(day), store=store, warehouse=warehouse,
                                    product=product, lot=lot, reference_milli=left.get(key),
                                    actual_milli=right.get(key)))
    return {
        "from": str(min(days)[0]), "through": str(through), "stores": stores,
        "shifts": len(seen), "sales_attempted": sales, "sales_failed": failed,
        "success_percent": round(100 * (sales - failed) / sales, 4) if sales else None,
        "worst_shift_p95_ms": worst_p95,
        "support_per_shift": round(support / len(seen), 3) if seen else None,
        "gis_manual": gis, "longest_recovery_s": longest,
        "critical": critical, "missing_store_days": missing, "stock_differences": differences,
        "needs_investigation": bool(missing or differences or critical or failed or not sales),
        "customer_decision": "not_evaluated"
    }


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ("shifts", "reference", "actual"):
        parser.add_argument(name, type=Path)
    parser.add_argument("--through", required=True, type=dt.date.fromisoformat)
    parser.add_argument("--weeks", required=True, type=int)
    parser.add_argument("--store", required=True, action="append", dest="stores")
    try:
        report = evaluate(**vars(parser.parse_args()))
        print(json.dumps(report, sort_keys=True, indent=2))
        sys.exit(2 if report["needs_investigation"] else 0)
    except (ValueError, OSError, csv.Error, OverflowError) as error:
        print(str(error), file=sys.stderr)
        sys.exit(1)
