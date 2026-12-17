#!/usr/bin/env python3
"""Synthetic exact-lot stock only: creates a new local PG cluster, no payment device or other service."""
from datetime import datetime, timedelta, timezone
import os
from pathlib import Path
import secrets
import socket
import subprocess as sp
import tempfile
import time

ROOT = Path(__file__).resolve().parents[2]
FIXTURE = ROOT / "tools/Retail.ExactLot.FixtureHost/bin/Release/net10.0/Retail.ExactLot.FixtureHost.dll"
PRODUCTION = ROOT / "src/Retail.Server/bin/Release/net10.0/Retail.Server.dll"


def port():
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        return sock.getsockname()[1]


def wait_ready(process, number):
    end = time.monotonic() + 45
    while time.monotonic() < end:
        if process.poll() is not None:
            raise RuntimeError(f"server exited: {process.returncode}")
        try:
            with socket.create_connection(("127.0.0.1", number), timeout=0.3):
                return
        except OSError:
            time.sleep(0.1)
    raise RuntimeError("local test server did not start")


def stop(process, force=False):
    if process is not None and process.poll() is None:
        (process.kill if force else process.terminate)()
        try:
            process.wait(timeout=10)
        except sp.TimeoutExpired:
            process.kill()
            process.wait()


def main():
    if not FIXTURE.is_file() or not PRODUCTION.is_file():
        raise RuntimeError("Build tools/Retail.ExactLot.FixtureHost and src/Retail.Server in Release first")
    with tempfile.TemporaryDirectory(prefix="retail-exact-lot-") as workdir:
        work = Path(workdir)
        password = secrets.token_hex(24)
        (work / "passwd").write_text(password + "\n")
        clock = work / "clock"
        clock.write_text("2031-02-14T20:59:59Z\n")
        fixture_db = "retail_exact_fixture_" + secrets.token_hex(8)
        dirty_db = "retail_exact_fixture_" + secrets.token_hex(8)
        db_port = port()
        pg_env = dict(os.environ, PGPORT=str(db_port), PGHOST="127.0.0.1", PGUSER="exact_fixture",
                      PGPASSWORD=password, PGDATABASE=fixture_db, PGCONNECT_TIMEOUT="2")
        # No caller-supplied server configuration or secrets for either temporary host.
        keep = ("PATH", "HOME", "DOTNET_ROOT", "DOTNET_CLI_HOME", "LD_LIBRARY_PATH", "TZDIR", "TMPDIR")
        isolated_env = {key: os.environ[key] for key in keep if key in os.environ}
        isolated_env["Logging__LogLevel__Default"] = "Warning"
        isolated_env["HOME"] = workdir
        def dsn(database):
            return f"Host=127.0.0.1;Port={db_port};Database={database};Username=exact_fixture;Password={password}"
        isolated_env.update(EXACT_LOT_FIXTURE_TOKEN=secrets.token_hex(32), EXACT_LOT_FIXTURE_DATABASE=dsn(fixture_db),
                            EXACT_LOT_FIXTURE_CLOCK=str(clock),
                            EXACT_LOT_FIXTURE_MARKDOWN_ADMIN_TOKEN=secrets.token_hex(32),
                            EXACT_LOT_FIXTURE_MARKDOWN_ADMIN_EXPIRES_UTC=(
                                datetime.now(timezone.utc) + timedelta(minutes=5)).strftime("%Y-%m-%dT%H:%M:%SZ"))

        def run(*args, env=isolated_env, **kwargs):
            return sp.run(args, env=env, cwd=work, check=True, timeout=60, **kwargs)

        def psql(query, database=fixture_db):
            return run("psql", "-XAt", "-v", "ON_ERROR_STOP=1", "-d", database, "-c", query,
                       env=pg_env, text=True, capture_output=True).stdout.strip()

        def fixture(mode, selected_port, env=isolated_env):
            return sp.Popen(["dotnet", str(FIXTURE), mode, str(selected_port)], cwd=work, env=env)

        def exercise(mode, selected_port, env=isolated_env):
            run("dotnet", str(FIXTURE), mode, f"http://127.0.0.1:{selected_port}", str(work / "state"), env=env)

        run("initdb", "-D", str(work / "pg"), "-U", "exact_fixture", "-A", "scram-sha-256",
            f"--pwfile={work / 'passwd'}", "--no-locale", "-E", "UTF8", "--no-instructions",
            env=pg_env, stdout=sp.DEVNULL)
        (work / "passwd").unlink()
        database = production = server = None
        try:
            server = sp.Popen(["postgres", "-D", str(work / "pg"), "-h", "127.0.0.1", "-c", "unix_socket_directories=",
                               "-p", str(db_port)], cwd=work, env=pg_env, stdout=sp.DEVNULL)
            wait_ready(server, db_port)
            psql(f'CREATE DATABASE "{fixture_db}"', "postgres")
            psql(f'CREATE DATABASE "{dirty_db}"', "postgres")
            psql('CREATE DATABASE "exact_fixture_old_server"', "postgres")
            psql("CREATE TABLE unrelated_records (id integer);", dirty_db)
            proof = sp.run(["dotnet", str(FIXTURE), "create", str(port())],
                           cwd=work, env=dict(isolated_env, EXACT_LOT_FIXTURE_DATABASE=dsn(dirty_db)),
                           capture_output=True, text=True, timeout=30)
            assert proof.returncode and "pristine disposable database" in proof.stderr, proof.stderr
            assert psql("SELECT to_regclass('exact_fixture_identity') IS NULL", dirty_db) == "t"

            old_port = port()
            old_admin = secrets.token_hex(24)
            production = sp.Popen(["dotnet", str(PRODUCTION)], cwd=work, env=dict(
                isolated_env, JournalPort=str(old_port), ConnectionStrings__Journal=dsn("exact_fixture_old_server"),
                RetailAdmin__Login="fixture_admin", RetailAdmin__Password=old_admin,
                RetailRegisterPin__Pepper=secrets.token_hex(32)))
            wait_ready(production, old_port)
            exercise("check-unsupported", old_port, dict(isolated_env, EXACT_LOT_FIXTURE_OLD_ADMIN=old_admin))
            stop(production)

            expired = sp.run(["dotnet", str(FIXTURE), "create", str(port())],
                             cwd=work, env=dict(isolated_env, EXACT_LOT_FIXTURE_MARKDOWN_ADMIN_EXPIRES_UTC="2000-01-01T00:00:00Z"),
                             capture_output=True, text=True, timeout=30)
            assert expired.returncode and "future UTC expiry" in expired.stderr, expired.stderr
            assert psql("SELECT to_regclass('exact_fixture_identity') IS NULL") == "t"

            number = port()
            database = fixture("create", number)
            wait_ready(database, number)
            exercise("check-no-legacy", number)
            exercise("exercise-before", number)

            # Crash the process with a durable Begin and another entirely unpaid Prepare.
            stop(database, force=True)
            assert psql("SELECT count(*) FROM exact_fixture_hold") == "2"
            assert psql("SELECT count(*) FROM inventory_document WHERE kind = 'sale'") == "0"
            later = work / "clock-next"
            later.write_text("2031-02-14T21:00:00Z\n")
            later.replace(clock)
            number = port()
            database = fixture("serve", number)
            wait_ready(database, number)
            exercise("exercise-after", number)

            assert psql("SELECT count(*) FROM exact_fixture_hold") == "0"
            assert psql("SELECT count(*) FROM exact_fixture_sale WHERE state = 4") == "1"
            assert psql("""SELECT m.lot_id, m.quantity_milli FROM inventory_movement m JOIN inventory_document d
                ON d.id = m.document_id WHERE d.kind = 'sale'""") == "1|-1250"
            assert psql("""SELECT lot_id, sum(quantity_milli) FROM inventory_movement
                GROUP BY lot_id ORDER BY lot_id""") == "1|6750\n2|3000"
            assert psql("SELECT count(*) FROM audit_entry WHERE action = 'inventory.sale_posted'") == "1"
            assert psql("SELECT count(*) FROM prototype_events") == "0"
            assert psql("SELECT count(*) FROM exact_fixture_markdown_operation") == "8"
            assert psql("SELECT count(*) FROM exact_fixture_lot_markdown WHERE cancelled_by IS NULL") == "0"
            assert psql("""SELECT action, count(*) FROM audit_entry WHERE action LIKE 'fixture.lot_markdown_%'
                AND actor_id = '019b0000-0000-7000-8000-000000000011'
                GROUP BY action ORDER BY action""") == "fixture.lot_markdown_applied|4\nfixture.lot_markdown_cancelled|4"
            assert psql("SELECT amount_kopecks FROM inventory_product_price ORDER BY effective_from") == "1200\n2200"
            print("Passed: one exact movement, eight admin audit records, no catalog price changes or retail journal.")
        finally:
            stop(database)
            stop(production)
            stop(server)


if __name__ == "__main__":
    main()
