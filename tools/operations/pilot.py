"""Reconcile completed pilot shifts, or run a labelled synthetic rehearsal. No live access."""
import argparse
import csv
from dataclasses import dataclass
import datetime as dt
from decimal import Decimal
from fractions import Fraction
import hashlib
import json
from pathlib import Path
import re
import sys

SHIFTS = "day,store,register,shift,sales,failed,p95_ms,support,gis_manual,recovery_s,critical"
STOCK = "day,store,warehouse,product,lot,quantity_milli"
DIFFERENCES = "day,store,warehouse,product,lot,reference_milli,actual_milli"
WINDOW_DAYS = "day,store"
SYNTHETIC = "SYNTHETIC"
SYNTHETIC_STORES = ("SYNTHETIC-01", "SYNTHETIC-02")
SYNTHETIC_THROUGH = dt.date(2025, 1, 19)
SYNTHETIC_WEEKS = 2


@dataclass(frozen=True)
class Limits:
    p95_ms: int | None = None
    support_per_shift: Decimal | None = None
    gis_manual: int | None = None
    recovery_s: int | None = None


SYNTHETIC_LIMITS = Limits(p95_ms=500, support_per_shift=Decimal("0.50"), gis_manual=0, recovery_s=60)


def parse_day(value):
    if not re.fullmatch(r"[0-9]{4}-[0-9]{2}-[0-9]{2}", value):
        raise ValueError("Expected YYYY-MM-DD")
    return dt.date.fromisoformat(value)


def records(path, fields):
    with path.open(encoding="utf-8-sig", newline="") as file:
        reader = csv.reader(file, strict=True)
        headers = fields.split(",")
        if next(reader, None) != headers:
            raise ValueError(f"{path.name}: expected {fields}")
        for row in reader:
            if len(row) != len(headers) or any(not v or v != v.strip() for v in row):
                raise ValueError(f"{path.name}:{reader.line_num}: invalid column")
            yield (parse_day(row[0]), *row[1:])


def number(value, signed=False):
    if not re.fullmatch(r"-?[0-9]{1,18}" if signed else r"[0-9]{1,18}", value):
        raise ValueError("Expected integer of up to 18 digits")
    return int(value)


def support_limit(value):
    if not re.fullmatch(r"[0-9]{1,10}(\.[0-9]{1,10})?", value):
        raise ValueError("Expected a nonnegative decimal support rate with a dot")
    return Decimal(value)


def snapshot(path):
    balances = {}
    for *key, qty in records(path, STOCK):
        if tuple(key) in balances:
            raise ValueError(f"{path.name}: duplicate stock key")
        balances[tuple(key)] = number(qty, signed=True)
    return balances


def evaluate(shifts, reference, actual, through, weeks, stores, limits=None, *, local_today=None):
    if weeks < 1 or weeks > 52 or not stores or len(stores) != len(set(stores)):
        raise ValueError("Set 1..52 weeks and distinct stores")
    if any(not store or store.strip() != store for store in stores):
        raise ValueError("Store identifiers must be nonempty and have no surrounding whitespace")
    synthetic_keys = [store.startswith(SYNTHETIC + "-") for store in stores]
    if any(synthetic_keys) and not all(synthetic_keys):
        raise ValueError("Do not mix synthetic and external store identifiers")
    if through >= (local_today or dt.date.today()):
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
    limits = limits or Limits()
    avg_support = Fraction(support, len(seen)) if seen else None
    criteria = [
        dict(id="missing_store_days", observed=len(missing), maximum=0, passed=not missing),
        dict(id="stock_differences", observed=len(differences), maximum=0, passed=not differences),
        dict(id="sales_failed", observed=failed, maximum=0, passed=failed == 0),
        dict(id="critical_defects", observed=critical, maximum=0, passed=critical == 0),
        dict(id="no_sales", observed=sales, minimum=1, passed=sales > 0),
    ]
    for key, observed, maximum in (
        ("worst_shift_p95_ms", worst_p95 if sales > failed else None, limits.p95_ms),
        ("support_per_shift", avg_support, limits.support_per_shift),
        ("gis_manual", gis if seen else None, limits.gis_manual),
        ("longest_recovery_s", longest if seen else None, limits.recovery_s),
    ):
        if maximum is not None and (not Decimal(maximum).is_finite() or maximum < 0):
            raise ValueError(f"{key}: threshold must be finite and nonnegative")
        # Use the exact ratio for the decision, not a rounded value from the report.
        passed = None if maximum is None else observed is not None and observed <= Fraction(maximum)
        display = round(float(observed), 3) if isinstance(observed, Fraction) else observed
        criteria.append(dict(id=key, observed=display,
                             maximum=str(maximum) if isinstance(maximum, Decimal) else maximum, passed=passed))
    reasons = [item["id"] for item in criteria if item["passed"] is False]
    return {
        "from": str(min(days)[0]), "through": str(through), "stores": list(stores),
        "data_origin": SYNTHETIC if all(synthetic_keys) else "external_unverified",
        "shifts": len(seen), "sales_attempted": sales, "sales_failed": failed,
        "success_percent": round(100 * (sales - failed) / sales, 4) if sales else None,
        "worst_shift_p95_ms": worst_p95,
        "support_per_shift": round(float(avg_support), 3) if avg_support is not None else None,
        "gis_manual": gis, "longest_recovery_s": longest,
        "critical": critical, "missing_store_days": missing, "stock_differences": differences,
        "criteria": criteria, "investigation_reasons": reasons, "needs_investigation": bool(reasons),
        "customer_decision": "not_evaluated"
    }


def write_csv(path, fields, rows):
    with path.open("x", encoding="utf-8", newline="") as output:
        writer = csv.writer(output, lineterminator="\n")
        writer.writerow(fields.split(","))
        writer.writerows(rows)


def write_json(path, payload):
    with path.open("x", encoding="utf-8", newline="\n") as output:
        output.write(json.dumps(payload, ensure_ascii=False, sort_keys=True, indent=2) + "\n")


def synthetic_fixture():
    """Fixture model only: closed-form oracle vs iterative replay of artificial local movements."""
    # product, lot, opening (milli), expected daily net (milli)
    initial = [
        ("SYNTHETIC-001", "SYNTHETIC-L01", 150_000, -2_000),
        ("SYNTHETIC-001", "SYNTHETIC-L02", 70_000, -2_000),
        ("SYNTHETIC-002", "SYNTHETIC-L03", 18_500, -750),
        ("SYNTHETIC-003", "SYNTHETIC-L04", -250, 0),
        ("SYNTHETIC-004", "SYNTHETIC-L05", 0, 0),
    ]
    # The replay counts every unique movement once, including a deliberate repeat per store-day.
    signed_sales = [(0, -1000)] * 3 + [(1, -1000)] * 2 + [(2, -250)] * 3
    states = {(store, p, lot): opening for store in SYNTHETIC_STORES for p, lot, opening, _ in initial}
    done, events, shifts, reference, actual, support = {}, [], [], [], [], []
    count = SYNTHETIC_WEEKS * 7
    first = SYNTHETIC_THROUGH - dt.timedelta(days=count - 1)

    def replay(day, store, shift, event_id, item, kind, delta, duration):
        product, lot, _, _ = initial[item]
        payload = (str(day), store, shift, event_id, kind, product, lot, delta, duration)
        previous = done.get(event_id)
        if previous is not None and previous != payload:
            raise ValueError("Synthetic event identifier reused for a different payload")
        events.append((*payload, "repeated" if previous is not None else "applied"))
        if previous is None:
            states[store, product, lot] += delta
            done[event_id] = payload

    for offset in range(count):
        day = first + dt.timedelta(days=offset)
        for store_index, store in enumerate(SYNTHETIC_STORES):
            warehouse, register = "SYNTHETIC-W01", "SYNTHETIC-REG01"
            for slot in range(2):
                shift = f"SYNTHETIC-S{offset + 1:02d}-{slot + 1}"
                times = []
                prefix = f"{store}-{offset + 1:02d}-{slot + 1}"
                for index, (item, delta) in enumerate(signed_sales[slot * 4:slot * 4 + 4]):
                    event_id = f"{prefix}-SALE-{index + 1}"
                    duration = 180 + offset * 4 + store_index * 10 + slot * 5 + index * 13
                    replay(day, store, shift, event_id, item, "sale", delta, duration)
                    times.append(duration)
                    if slot == 0 and index == 0:
                        replay(day, store, shift, event_id, item, "sale", delta, duration)
                if slot == 1:
                    replay(day, store, shift, f"{prefix}-STOCK", 0, "restock", 1000, "")
                calls = int((offset + store_index + slot) % 5 == 0)
                recovery = 15 + offset % 4 * 5 if calls else 0
                rank = (95 * len(times) + 99) // 100
                shifts.append((str(day), store, register, shift, len(times), 0,
                               sorted(times)[rank - 1], calls, 0, recovery, 0))
                if calls:
                    support.append((SYNTHETIC, str(day), store, register, shift, f"{prefix}-HELP",
                                    "exercise", "closed", "simulated offline warning; no fiscal action", recovery))
            for product, lot, opening, daily in initial:
                key = (str(day), store, warehouse, product, lot)
                reference.append((*key, opening + (offset + 1) * daily))
                actual.append((*key, states[store, product, lot]))
    return shifts, reference, actual, events, support


def synthetic_cases(shifts, reference, actual):
    """Individual, inspectable mutations against the same positive control."""
    yield "control", shifts, reference, actual, [], None
    swapped = actual.copy()
    swapped[0] = (*swapped[0][:-1], swapped[0][-1] + 1000)
    swapped[1] = (*swapped[1][:-1], swapped[1][-1] - 1000)
    yield "wrong_lots_same_total", shifts, reference, swapped, ["stock_differences"], None
    empty_lot = next(row for row in actual if row[-1] == 0)
    yield "missing_explicit_zero", shifts, reference, [row for row in actual if row != empty_lot], ["stock_differences"], None
    yield "missing_shift_day", shifts[2:], reference, actual, ["missing_store_days"], None
    yield "missing_stock_day", shifts, reference, [row for row in actual if row[:2] != actual[0][:2]], [
        "missing_store_days", "stock_differences"], None
    for case, column, value, reason in (
        ("failed_sale", 5, 1, "sales_failed"), ("critical_defect", 10, 1, "critical_defects"),
        ("slow_checkout", 6, 501, "worst_shift_p95_ms"), ("support_overload", 7, 100, "support_per_shift"),
        ("manual_gis", 8, 1, "gis_manual"), ("slow_recovery", 9, 61, "longest_recovery_s"),
        ("inconsistent_shift", 5, shifts[0][4] + 1, "Inconsistent shift metrics"),
        ("malformed_day", 0, "20250106", "Expected YYYY-MM-DD"),
    ):
        first = shifts[0][:column] + (value,) + shifts[0][column + 1:]
        valid = not case.startswith(("inconsistent", "malformed"))
        yield case, [first, *shifts[1:]], reference, actual, [reason] if valid else [], None if valid else reason
    no_sales = [(*row[:4], 0, 0, 0, *row[7:]) for row in shifts]
    yield "no_sales", no_sales, reference, actual, ["no_sales", "worst_shift_p95_ms"], None
    yield "duplicate_shift", [*shifts, shifts[0]], reference, actual, [], "Duplicate shift"
    yield "duplicate_lot", shifts, reference, [*actual, actual[0]], [], "duplicate stock key"


def synthetic(output):
    # Existing paths (including links) are intentionally not reused or overwritten.
    output.mkdir()
    shifts, reference, actual, events, support_log = synthetic_fixture()
    write_csv(output / "synthetic-events.csv",
              "day,store,shift,event_id,kind,product,lot,delta_milli,simulated_checkout_ms,replay_status", events)
    write_csv(output / "synthetic-support.csv",
              "data_origin,day,store,register,shift,incident_id,severity,status,summary,recovery_s", support_log)
    outcomes = []
    for name, shift_rows, old_rows, new_rows, expected_reasons, expected_error in synthetic_cases(shifts, reference, actual):
        case = output / name
        case.mkdir()
        sources = [case / f"synthetic-{kind}.csv" for kind in ("shifts", "reference", "actual")]
        for path, fields, rows in zip(sources, (SHIFTS, STOCK, STOCK), (shift_rows, old_rows, new_rows)):
            write_csv(path, fields, rows)
        report = None
        error = None
        try:
            report = evaluate(*sources, SYNTHETIC_THROUGH, SYNTHETIC_WEEKS, SYNTHETIC_STORES,
                              SYNTHETIC_LIMITS, local_today=SYNTHETIC_THROUGH + dt.timedelta(days=1))
        except (ValueError, csv.Error, OverflowError) as fault:
            error = str(fault)
        if report is None:
            code, reasons = 1, []
            checked = expected_error is not None and expected_error in error
            write_json(case / "synthetic-report.json", {"data_origin": SYNTHETIC, "invalid_input": error})
        else:
            reasons = report["investigation_reasons"]
            code = 2 if report["needs_investigation"] else 0
            checked = expected_error is None and reasons == expected_reasons
            if name == "wrong_lots_same_total":
                deltas = [row["actual_milli"] - row["reference_milli"] for row in report["stock_differences"]
                          if row["actual_milli"] is not None and row["reference_milli"] is not None]
                checked = checked and sorted(deltas) == [-1000, 1000]
            elif name == "missing_explicit_zero":
                diffs = report["stock_differences"]
                checked = checked and len(diffs) == 1 and diffs[0]["reference_milli"] == 0 and diffs[0]["actual_milli"] is None
            write_json(case / "synthetic-report.json", report)
            for filename, fields, key in (
                ("synthetic-stock-differences.csv", DIFFERENCES, "stock_differences"),
                ("synthetic-missing-store-days.csv", WINDOW_DAYS, "missing_store_days"),
            ):
                write_csv(case / filename, fields, ([row[column] for column in fields.split(",")] for row in report[key]))
        outcomes.append(dict(case=name, verified=checked, evaluator_code=code,
                             expected_reasons=expected_reasons, actual_reasons=reasons,
                             expected_error=expected_error, actual_error=error))
    applied_sales = sum(row[4] == "sale" and row[-1] == "applied" for row in events)
    repeated = sum(row[-1] == "repeated" for row in events)
    store_days = SYNTHETIC_WEEKS * 7 * len(SYNTHETIC_STORES)
    topology = (len(shifts) == 2 * store_days and sum(row[4] for row in shifts) == applied_sales == 8 * store_days
                and repeated == store_days and len(reference) == len(actual) == 5 * store_days
                and sum(row[7] for row in shifts) == len(support_log))
    passed = topology and all(row["verified"] for row in outcomes)
    summary = dict(data_origin=SYNTHETIC, rehearsal="reporting_and_reconciliation_only", weeks=SYNTHETIC_WEEKS,
                   through=str(SYNTHETIC_THROUGH), stores=SYNTHETIC_STORES, store_days=store_days, shifts=len(shifts),
                   simulated_sales=applied_sales, repeated_synthetic_events=repeated, stock_rows=len(actual),
                   fixture_topology_verified=topology, verified_cases=sum(row["verified"] for row in outcomes),
                   cases=outcomes, all_expectations_met=passed, real_pilot_completed=False,
                   customer_decision="not_evaluated", may_promote_pilot=False)
    write_csv(output / "synthetic-checks.csv", "data_origin,case,verified,evaluator_code,expected,observed",
              ((SYNTHETIC, row["case"], row["verified"], row["evaluator_code"],
                row["expected_error"] or ";".join(row["expected_reasons"]),
                row["actual_error"] or ";".join(row["actual_reasons"])) for row in outcomes))
    write_json(output / "synthetic-summary.json", summary)
    files = {path.relative_to(output).as_posix(): hashlib.sha256(path.read_bytes()).hexdigest()
             for path in sorted(output.rglob("*")) if path.is_file()}
    write_json(output / "synthetic-manifest.json", {"data_origin": SYNTHETIC, "schema": 1, "sha256": files})
    return summary


class StrictParser(argparse.ArgumentParser):
    def error(self, message):
        self.print_usage(sys.stderr)
        self.exit(1, f"{self.prog}: error: {message}\n")


def main(argv=None):
    argv = sys.argv[1:] if argv is None else argv
    try:
        if argv[:1] == ["synthetic"]:
            parser = StrictParser(prog="pilot.py synthetic", description="Generate and evaluate a two-week synthetic fixture only.")
            parser.add_argument("output", type=Path, help="new directory; existing paths are rejected")
            report = synthetic(parser.parse_args(argv[1:]).output)
            rc = 0 if report["all_expectations_met"] else 2
        else:
            parser = StrictParser(description=__doc__, epilog="Or: pilot.py synthetic NEW_OUTPUT_DIRECTORY")
            for name in ("shifts", "reference", "actual"):
                parser.add_argument(name, type=Path)
            parser.add_argument("--through", required=True, type=parse_day)
            parser.add_argument("--weeks", required=True, type=int)
            parser.add_argument("--store", required=True, action="append", dest="stores")
            parser.add_argument("--max-p95-ms", type=number)
            parser.add_argument("--max-support-per-shift", type=support_limit)
            parser.add_argument("--max-gis-manual", type=number)
            parser.add_argument("--max-recovery-s", type=number)
            args = parser.parse_args(argv)
            report = evaluate(args.shifts, args.reference, args.actual, args.through, args.weeks, args.stores,
                              Limits(args.max_p95_ms, args.max_support_per_shift, args.max_gis_manual, args.max_recovery_s))
            rc = 2 if report["needs_investigation"] else 0
        print(json.dumps(report, ensure_ascii=True, sort_keys=True, indent=2))
        return rc
    except (ValueError, OSError, csv.Error, OverflowError) as error:
        print(str(error), file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())
