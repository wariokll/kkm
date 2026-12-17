#!/usr/bin/env python3
"""Exercise the retail stack in a disposable local cluster. No production config."""
import argparse
import csv
import json
import os
import re
from pathlib import Path
import secrets
import shutil
import socket
import subprocess as sp
import sys
import tempfile
import time

ROOT = Path(__file__).resolve().parents[2]
SCENARIOS = (
    "server", "inventory", "stock-expiry", "stock-expiry-lots", "access", "audit", "directory", "catalog", "commercial",
    "returns", "movements", "counts", "revaluation", "catalog-sync", "register-sales",
    "basket", "cash-sales", "cash-return-report", "card-crash", "integration-exchange", "marking-check", "marking-write-off",
    "marking-receipt", "egais-inbox", "egais-schedule",
)


def free_ports(count):
    sockets = []
    try:
        for _ in range(count):
            s = socket.socket()
            sockets.append(s)
            s.bind(("127.0.0.1", 0))
        return [s.getsockname()[1] for s in sockets]
    finally:
        for s in sockets:
            s.close()


def url(port):
    return f"http://127.0.0.1:{port}"


def fixtures(utm, schedule, piot, gis):
    return {
        "RetailAdmin__Login": "acceptance_admin",
        "RetailAdmin__Password": secrets.token_hex(24),
        "RetailRegisterPin__Pepper": secrets.token_hex(32),
        "Logging__LogLevel__Default": "Warning",
        "Integrations__EnableEmulator": "true",
        "Integrations__Secrets__exchange_acceptance": "synthetic-exchange-value",
        "Integrations__Utm__fixture__Address": url(utm),
        "Integrations__Utm__fixture__ParticipantId": "030000100001",
        "Integrations__Utm__schedule__Address": url(schedule),
        "Integrations__Utm__schedule__ParticipantId": "030000100011",
        "Integrations__Piot__BaseUrl": url(piot),
        "Integrations__Piot__StoreTimeZone": "Europe/Moscow",
        "Integrations__Piot__ClientName": "Retail test",
        "Integrations__Piot__ClientVersion": "0.1.0",
        "Integrations__Piot__ClientId": "20d15a2e-6cc3-4ee8-a6c4-e1e20dfd5005",
        "Integrations__Piot__ClientToken": "piot-fixture-only",
        "Integrations__Piot__TimeoutMilliseconds": "2000",
        "Integrations__Piot__Groups__8__RequireExpiration": "true",
        "Integrations__Piot__Groups__13__RequireExpiration": "false",
        "Integrations__Piot__Groups__13__RequireOwner": "true",
        "Integrations__GisMt__BaseUrl": url(gis),
        "Integrations__GisMt__ParticipantInn": "7700000000",
        "Integrations__GisMt__ReceiptSecretReference": "gis_mt_fixture",
        "Integrations__Secrets__gis_mt_fixture": "gis-mt-fixture-only",
    }


def wait_for_server(process, port):
    deadline = time.monotonic() + 60
    while time.monotonic() < deadline:
        if process.poll() is not None:
            raise RuntimeError(f"server exited with {process.returncode}")
        try:
            with socket.create_connection(("127.0.0.1", port), timeout=1):
                return
        except OSError:
            time.sleep(.25)
    raise RuntimeError("server did not start in 60 seconds")


def check_replay(work, pgenv, client, port, selected):
    # This cluster was created by this harness. The replay itself receives a least-privilege
    # account, so it cannot change the ledgers even if its own transaction guard regresses.
    password = secrets.token_hex(24)
    replay_role = "retail_replay_reader"
    schema = f"""
        CREATE ROLE {replay_role} LOGIN PASSWORD '{password}';
        ALTER ROLE {replay_role} SET default_transaction_read_only = on;
        GRANT USAGE ON SCHEMA public TO {replay_role};
        GRANT SELECT ON inventory_movement, inventory_lot, inventory_document,
            inventory_warehouse, inventory_marking_receipt_lot, inventory_stock_change TO {replay_role};
    """
    sp.run(["psql", "-X", "-v", "ON_ERROR_STOP=1", "-d", "retail_fixture"], cwd=work, env=pgenv,
           input=schema, text=True, stdout=sp.DEVNULL, check=True, timeout=30)
    query_env = client | {
        "RetailReports__Connection": f"Host=127.0.0.1;Port={port};Database=retail_fixture;"
                                    f"Username={replay_role};Password={password}"
    }
    cli = ROOT / "tools/Retail.BackOffice/bin/Release/net10.0/Retail.BackOffice.dll"
    first, second = work / "replay-stock-1", work / "replay-stock-2"
    for path in (first, second):
        sp.run(["dotnet", cli, "replay-stock", path], env=query_env, cwd=work, check=True, timeout=90)
    for name in ("Итог.csv", "Партии.csv", "Остатки.csv", "Расхождения.csv"):
        if (first / name).read_bytes() != (second / name).read_bytes():
            raise RuntimeError(f"Unchanged journal did not reproduce the same {name}")

    def read(name):
        with (first / name).open(encoding="utf-8-sig", newline="") as stream:
            return list(csv.reader(stream, delimiter=";"))[1:]

    summary = dict(read("Итог.csv"))
    if summary["Расхождений"] != "0":
        raise RuntimeError("The live stock index disagrees with the replay.")
    lots = read("Партии.csv")
    if "movements" in selected and not any(lot[5] and lot[7] for lot in lots):
        raise RuntimeError("The replay lost the source lot or expiration of a transfer.")
    if "counts" in selected:
        if not any(lot[4] == "inventory_count" and lot[10] == "0" for lot in lots):
            raise RuntimeError("The replay lost the depleted lot created by inventory count.")
        if int(summary["Нулевых товарных ключей"]) <= 0:
            raise RuntimeError("The replay omitted zero stock keys.")
    return {"movements": int(summary["Движений"]),
            "lots": int(summary["Партий с движениями"]),
            "zero_keys": int(summary["Нулевых товарных ключей"]),
            "sha256": summary["SHA-256 проекции"]}


def run(args, work, results):
    for binary in ("dotnet", "initdb", "pg_ctl", "createdb", "psql"):
        if not shutil.which(binary):
            raise RuntimeError(f"Put {binary} on PATH")
    version = sp.check_output(["initdb", "--version"], text=True).strip()
    if not version.startswith("initdb (PostgreSQL) 17."):
        raise RuntimeError(f"PostgreSQL 17 required, found {version}")
    print(version, flush=True)
    env = {"PATH": os.environ["PATH"], "HOME": str(work), "TMPDIR": str(work),
           "LANG": "C.UTF-8", "DOTNET_EnableDiagnostics": "0",
           "DOTNET_CLI_TELEMETRY_OPTOUT": "1", "AVALONIA_TELEMETRY_OPTOUT": "1"}
    for key in ("DOTNET_ROOT", "DOTNET_PROCESSOR_COUNT", "TZ"):
        if key in os.environ:
            env[key] = os.environ[key]
    pg, api, utm, schedule, piot, gis = free_ports(6)
    pg_user = "retail_fixture"
    password = secrets.token_hex(24)
    pgenv = env | {"PGUSER": pg_user, "PGPASSWORD": password,
                   "PGPORT": str(pg), "PGHOST": "127.0.0.1"}
    pgdata = str(work / "data")
    pwfile = work / "pgpass"
    pwfile.write_text(password + "\n", encoding="ascii")
    sp.run(["initdb", "-D", pgdata, "--locale=C.UTF-8", "-U", pg_user,
            "--auth=scram-sha-256", "--pwfile", str(pwfile)], cwd=work, env=env, check=True)
    pwfile.unlink()
    ctl = ["pg_ctl", "-D", pgdata, "-w"]
    opts = f"-h 127.0.0.1 -p {pg} -c unix_socket_directories='' -c shared_buffers=64MB -c jit=off"
    sp.run([*ctl, "-o", opts, "-l", str(work / "postgres.log"), "start"],
           cwd=work, env=env, check=True)
    try:
        sp.run(["createdb", "retail_fixture"], cwd=work, env=pgenv, check=True)
        client = env | fixtures(utm, schedule, piot, gis)
        client["RETAIL_TEST_TIMEOUT_FACTOR"] = str(args.timeout_factor)
        server_env = client | {
            "ConnectionStrings__Journal": f"Host=127.0.0.1;Port={pg};Database=retail_fixture;"
                                          f"Username={pg_user};Password={password}",
            "JournalPort": str(api),
        }
        server = ["dotnet", ROOT / "src/Retail.Server/bin/Release/net10.0/Retail.Server.dll"]
        if "marked-expiry" in args.selected:
            # This override is not part of the production server or deployment packages.
            clock = work / "marked-expiry-clock"
            clock.write_text("2031-02-14T20:59:59.0000000+00:00", encoding="ascii")
            warehouse_zone = "RetailMarkedSaleExpiry__WarehouseTimeZones__019aba91-7d00-7c5b-8517-a4340d550e6d"
            invalid_env = server_env | {warehouse_zone: "Russian Standard Time"}
            invalid = sp.run(server, cwd=work, env=invalid_env, timeout=15, capture_output=True, text=True)
            if invalid.returncode == 0 or "explicit IANA Area/Location time zone" not in invalid.stderr:
                raise RuntimeError("The production server did not reject an invalid warehouse time zone before running.")
            print("Invalid marking-expiry time zone: refused by the production server before serving.", flush=True)
            server_env[warehouse_zone] = "Europe/Moscow"
            server_env["Integrations__Piot__StoreTimeZone"] = "Etc/UTC"
            client["RETAIL_MARKED_EXPIRY_TEST_CLOCK"] = str(clock)
            client["ConnectionStrings__Journal"] = server_env["ConnectionStrings__Journal"]
            server = ["dotnet", ROOT / "tools/Retail.MarkedExpiry.FixtureHost/bin/Release/net10.0/Retail.MarkedExpiry.FixtureHost.dll", clock]
        benchmark = ROOT / "tools/Retail.Benchmarks/bin/Release/net10.0/Retail.Benchmarks.dll"
        extra = {"server": (300, 4), "marking-check": (piot,), "marking-write-off": (gis,),
                 "marking-receipt": (gis, piot), "marked-expiry": (gis, piot), "egais-inbox": (utm,), "egais-schedule": (schedule,)}
        process = sp.Popen(server, env=server_env, cwd=work)
        try:
            wait_for_server(process, api)
            if "cash-return-report" in args.selected:
                # The report process receives only a dedicated read-only role against this new fixture database.
                report_password = secrets.token_hex(24)
                sp.run(["psql", "-X", "-v", "ON_ERROR_STOP=1", "-d", "retail_fixture"], cwd=work, env=pgenv,
                       input=f"""
                           CREATE ROLE cash_report_reader LOGIN PASSWORD '{report_password}';
                           ALTER ROLE cash_report_reader SET default_transaction_read_only = on;
                           GRANT USAGE ON SCHEMA public TO cash_report_reader;
                           GRANT SELECT ON ALL TABLES IN SCHEMA public TO cash_report_reader;
                       """, text=True, stdout=sp.DEVNULL, check=True, timeout=30)
                client.update(RETAIL_CASH_REPORT_LAB="disposable-loopback", RetailReports__Connection=(
                    f"Host=127.0.0.1;Port={pg};Database=retail_fixture;Username=cash_report_reader;Password={report_password}"))
                extra["cash-return-report"] = (ROOT / "tools/Retail.BackOffice/bin/Release/net10.0/Retail.BackOffice.dll",)
            for name in args.selected:
                params = (str(work / "register"), 300) if name == "register" else (url(api), *extra.get(name, ()))
                print(f"== {name} ==", flush=True)
                entry = {"scenario": name, "passed": False}
                results.append(entry)
                start = time.monotonic()
                test = sp.run(["dotnet", benchmark, name, *map(str, params)],
                              env=client, cwd=work, timeout=180 * args.timeout_factor,
                              stdout=sp.PIPE, text=True)
                print(test.stdout, end="", flush=True)
                test.check_returncode()
                if name in ("register", "server"):
                    timings = re.findall(r"(p50|p95|p99|max) ([0-9.]+) ms", test.stdout)
                    if len(timings) != 4:
                        raise RuntimeError(f"Missing timing results for {name}")
                    entry["timings_ms"] = {label: float(value) for label, value in timings}
                    if name == "register":
                        entry["target_100ms_met"] = "exceeded the 100 ms" not in test.stdout
                    else:
                        rate = re.search(r"([0-9]+) events/s", test.stdout)
                        if rate:
                            entry["events_per_second"] = int(rate[1])
                entry.update(passed=True, seconds=round(time.monotonic()-start, 3))
            print("== stock-ledger-check ==", flush=True)
            result = {"scenario": "stock-ledger-check", "passed": False}
            results.append(result)
            start = time.monotonic()
            sp.run(["psql", "-X", "-d", "retail_fixture", "-f",
                    str(ROOT / "tools/acceptance/stock-ledger-check.sql")],
                   cwd=work, env=pgenv, check=True, timeout=40)
            result.update(passed=True, seconds=round(time.monotonic()-start, 3))
            print("== stock-replay ==", flush=True)
            result = {"scenario": "stock-replay", "passed": False}
            results.append(result)
            start = time.monotonic()
            result.update(check_replay(work, pgenv, client, pg, args.selected))
            result.update(passed=True, seconds=round(time.monotonic()-start, 3))
        finally:
            if process.poll() is None:
                process.terminate()
                try:
                    process.wait(timeout=15)
                except sp.TimeoutExpired:
                    process.kill()
                    process.wait()
    finally:
        sp.run([*ctl, "-m", "fast", "stop"], cwd=work, env=env, check=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    selection = parser.add_mutually_exclusive_group()
    selection.add_argument("--only", action="append", choices=("register", *SCENARIOS, "reception", "marked-expiry"),
                           help="run a subset; may be supplied more than once")
    selection.add_argument("--extra", action="append", default=[], choices=["reception"],
                           help="additional gRPC scenario from the integrated branch")
    parser.add_argument("--timeout-factor", type=int, default=1, choices=range(1, 5),
                        help="allow more time for long checkout/marking/EGAIS fixtures on busy hosts")
    parser.add_argument("--report", type=Path, help="new JSON report path; existing files are not replaced")
    args = parser.parse_args()
    args.selected = list(dict.fromkeys(args.only or ("register", *SCENARIOS, *args.extra)))
    if "marked-expiry" in args.selected and len(args.selected) != 1:
        parser.error("marked-expiry uses an isolated fixture host and must run alone")
    if args.report and args.report.exists():
        parser.error("report already exists")
    results = []
    completed = False
    try:
        with tempfile.TemporaryDirectory(prefix="retail-e2e-") as directory:
            run(args, Path(directory), results)
        completed = True
    except (OSError, RuntimeError, sp.SubprocessError) as error:
        print(f"Acceptance failed: {error}", file=sys.stderr)
        return 1
    finally:
        print(f"Passed {sum(item['passed'] for item in results)}/{len(args.selected) + 2}")
        if args.report:
            with args.report.open("x", encoding="utf-8") as output:
                json.dump({"completed": completed, "emulators": True, "requested": args.selected,
                           "timeout_factor": args.timeout_factor, "checks": results}, output, indent=2)
                output.write("\n")
    return 0


if __name__ == "__main__":
    sys.exit(main())
