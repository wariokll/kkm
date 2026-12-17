"""Run: python3 -m unittest discover -s tools/operations -v"""
import datetime as dt
import hashlib
import json
import os
from pathlib import Path
import socket
import subprocess as sp
import sys
import tempfile
import unittest
from unittest.mock import patch
import uuid

import pilot
import retail_ops as ops


class OperationsTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)

    def test_digest_before_restore(self):
        archive = self.root / "backup"
        archive.write_bytes(b"bad")
        with patch("retail_ops.sp.run") as run:
            with self.assertRaises(ValueError):
                ops.restore(archive, "0" * 64, keep=True, identity=self.root)
            run.assert_not_called()

    def test_reject_bad_key_and_dsn(self):
        for db, recipient in (("x", "DEADBEEF"), ("host=unknown", "age1" + "0" * 58)):
            with self.assertRaises(ValueError):
                ops.backup(db, recipient, self.root)

    def test_must_not_drop_if_createdb_failed(self):
        archive = self.root / "backup"
        archive.write_bytes(b"test")
        with patch("retail_ops.sp.run", side_effect=sp.CalledProcessError(1, "createdb")) as run:
            with self.assertRaises(sp.CalledProcessError):
                ops.restore(archive, hashlib.sha256(b"test").hexdigest(), keep=False, identity=self.root)
            self.assertEqual(run.call_count, 1)

    def test_reject_failure_of_either_stream(self):
        good = [sys.executable, "-c", "import sys; sys.stdin.read()"]
        bad = [sys.executable, "-c", "import sys; sys.exit(17)"]
        for pair in ((good, bad), (bad, good)):
            with self.assertRaises(RuntimeError):
                ops.pipeline(*pair, sp.DEVNULL, sp.DEVNULL)

    def test_alerts(self):
        with patch("retail_ops.summary", return_value={"pending": 101, "review": 1}), \
             patch("retail_ops.socket.create_connection", side_effect=OSError):
            data = ops.health("test", 5080, self.root, 10**15, 100)
            self.assertEqual(data["alerts"], ["server_port", "disk", "queue", "gis_review"])

    def pilot_fixture(self):
        shifts, left, right = [self.root / name for name in ("shifts", "reference", "actual")]
        rows = [f"2025-01-0{i},01" for i in range(1, 8)]
        shifts.write_text(pilot.SHIFTS + "\n" + "".join(f"{r},A,1,7,0,180,1,0,0,0\n" for r in rows))
        for path in (left, right):
            path.write_text(pilot.STOCK + "\n" + "".join(f"{r},W,0001,L,-250\n" for r in rows))
        return shifts, left, right, dt.date(2025, 1, 7), 1, ["01"]

    def test_pilot_cli(self):
        shifts, left, right, *_ = self.pilot_fixture()
        cmd = [sys.executable, pilot.__file__, str(shifts), str(left), str(right),
               "--weeks", "1", "--through", "2025-01-07", "--store", "01"]
        report = json.loads(sp.check_output(cmd))
        self.assertEqual((report["sales_attempted"], report["shifts"]), (49, 7))
        self.assertEqual(report["customer_decision"], "not_evaluated")
        right.write_text(right.read_text().replace("-250", "0", 1))
        issue = sp.run(cmd, capture_output=True)
        self.assertEqual(issue.returncode, 2)
        self.assertEqual(json.loads(issue.stdout)["stock_differences"][0]["reference_milli"], -250)

    def test_pilot_does_not_hide_missing_lots_or_days(self):
        args = self.pilot_fixture()
        right = args[2]
        right.write_text(right.read_text().replace("2025-01-01,01,W,0001,L,-250\n", ""))
        report = pilot.evaluate(*args)
        self.assertTrue(report["needs_investigation"])
        self.assertIsNone(report["stock_differences"][0]["actual_milli"])
        self.assertEqual(len(report["missing_store_days"]), 1)

    def test_duplicate_shift_fails(self):
        args = self.pilot_fixture()
        shifts = args[0]
        shifts.write_text(shifts.read_text() + shifts.read_text().splitlines()[1] + "\n")
        with self.assertRaises(ValueError):
            pilot.evaluate(*args)

    def test_duplicate_lot_fails(self):
        args = self.pilot_fixture()
        left = args[1]
        left.write_text(left.read_text() + left.read_text().splitlines()[1] + "\n")
        with self.assertRaises(ValueError):
            pilot.evaluate(*args)

    @unittest.skipUnless(os.getenv("RETAIL_OPS_INTEGRATION") == "1", "requires isolated PG17")
    def test_pending_approvals_are_visible_before_and_after_cash_ledger_migration(self):
        name = "retail_test_" + uuid.uuid4().hex
        sp.run(["createdb", "-w", "-T", "template0", name], check=True)
        self.addCleanup(sp.run, ["dropdb", "-w", name], check=True)
        def sql(statement):
            sp.run(["psql", "-XAtw", "-v", "ON_ERROR_STOP=1", "-d", name, "-c", statement],
                   check=True, stdout=sp.DEVNULL)
        sql("""
            CREATE TABLE inventory_register_return_approval (receipt_id integer PRIMARY KEY);
            CREATE TABLE inventory_register_return (receipt_id integer PRIMARY KEY);
            INSERT INTO inventory_register_return_approval VALUES (1), (2);
            INSERT INTO inventory_register_return VALUES (2);
        """)
        self.assertEqual(ops.open_return_approvals(name, 36), 1)
        self.assertEqual(ops.open_cash_returns(name, 36), 0)
        sql("""
            CREATE TABLE inventory_register_cash_return_part (receipt_id integer, posted boolean);
            INSERT INTO inventory_register_return_approval VALUES (3);
            INSERT INTO inventory_register_cash_return_part VALUES (2,true), (3,false), (3,false);
        """)
        self.assertEqual(ops.open_return_approvals(name, 37), 2)
        self.assertEqual(ops.open_cash_returns(name, 37), 1)
        sql("INSERT INTO inventory_register_return VALUES (1), (3); "
            "UPDATE inventory_register_cash_return_part SET posted = true WHERE receipt_id = 3;")
        self.assertEqual(ops.open_return_approvals(name, 37), 0)
        self.assertEqual(ops.open_cash_returns(name, 37), 0)

    @unittest.skipUnless(os.getenv("RETAIL_OPS_INTEGRATION") == "1", "requires isolated PG17 and age")
    def test_encrypted_restore(self):
        # Ephemeral test key and one random database. Never write into PGDATABASE.
        identity = self.root / "test.key"
        sp.run(["age-keygen", "-o", str(identity)], check=True, stderr=sp.DEVNULL)
        recipient = sp.check_output(["age-keygen", "-y", str(identity)]).decode().strip()
        name = "retail_test_" + uuid.uuid4().hex
        sp.run(["createdb", "-w", "-T", "template0", name], check=True)
        self.addCleanup(sp.run, ["dropdb", "-w", name], check=True)
        sp.run(["psql", "-XAtw", "-v", "ON_ERROR_STOP=1", "-d", name, "-c", """
            CREATE TABLE inventory_schema(version int); INSERT INTO inventory_schema VALUES(17);
            CREATE TABLE prototype_events(event_id uuid);
            CREATE TABLE inventory_movement(quantity_milli bigint);
            INSERT INTO inventory_movement VALUES (-1234),(534);
            CREATE TABLE audit_head(singleton bool, position bigint, hash bytea);
            INSERT INTO audit_head VALUES(true,0,decode(repeat('00',32),'hex'));
            CREATE TABLE audit_entry(position bigint, hash bytea);
            CREATE TABLE integration_exchange(status int, reconcile_required bool);
            INSERT INTO integration_exchange VALUES(1,false),(5,true);
        """], check=True)
        cmd = [sys.executable, ops.__file__]
        with socket.socket() as sock:
            sock.bind(("127.0.0.1", 0))
            sock.listen(1)
            probe = sp.run([*cmd, "health", name, str(self.root), "--port", str(sock.getsockname()[1]),
                            "--min-free-mib", "0"],
                           capture_output=True)
            self.assertEqual(probe.returncode, 2)
            self.assertEqual(json.loads(probe.stdout)["alerts"], ["gis_review"])
        receipt = json.loads(sp.check_output([*cmd, "backup", name, recipient, str(self.root)]))
        file = self.root / receipt["archive"]
        result = json.loads(sp.check_output([*cmd, "restore", str(file), receipt["sha256"], "--identity", str(identity)]))
        self.assertEqual(result["stock_milli"], -700)
        self.assertEqual(result["movements"], 2)
        self.assertEqual(result["review"], 1)
        self.assertNotIn("restored_database", result)
