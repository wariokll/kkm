import datetime as dt
from pathlib import Path
import sqlite3
import tempfile
import unittest
from unittest.mock import patch

import retail_register_update as update


class RegisterReleaseTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        home = Path(temp.name)
        self.data = home / "data"
        self.root = home / "app"
        self.publish = home / "publish"
        self.package = home / "next.zip"
        for path in (self.data, self.root, self.publish):
            path.mkdir()
        update.binary(self.publish, update.common.rid()).write_bytes(b"fixture assembly")
        self.stock = self.data / update.STOCK
        self.fiscal = self.data / update.FISCAL
        self.execute(self.stock, """
            PRAGMA user_version=13;
            CREATE TABLE cash_sale(receipt_id text, journal_sequence int, receipt blob);
            CREATE TABLE cash_sale_fiscal(receipt_id text, confirmation blob);
            CREATE TABLE cash_egais_cancellation(receipt_id text, completed int);
            CREATE TABLE cash_marked_cancellation(receipt_id text, completed int);
            CREATE TABLE cash_egais_card_refund(status int);
            CREATE TABLE held_basket(status text);
        """ + "".join(f"CREATE TABLE {name}(id int);" for name in update.PENDING))
        self.execute(self.fiscal, """
            PRAGMA user_version=6;
            CREATE TABLE fiscal_emulator_device(singleton int);
            INSERT INTO fiscal_emulator_device VALUES(1);
            CREATE TABLE fiscal_emulator_shift(z_report blob);
            INSERT INTO fiscal_emulator_shift VALUES(X'77');
            CREATE TABLE fiscal_emulator_sale(receipt_id text);
        """)
        now = dt.datetime.now(dt.timezone.utc)
        self.start, self.through = now - dt.timedelta(minutes=1), now + dt.timedelta(minutes=5)
        env = patch.dict("os.environ", {"RETAIL_KKT_DRIVER": "emulator"})
        env.start()
        self.addCleanup(env.stop)

    def execute(self, database, sql):
        db = sqlite3.connect(database)
        try:
            db.executescript(sql)
        finally:
            db.close()

    def test_exact_emulator_schemas_read_only(self):
        before = self.stock.read_bytes(), self.fiscal.read_bytes()
        update.verify_quiet(self.data)
        self.assertEqual((self.stock.read_bytes(), self.fiscal.read_bytes()), before)
        self.execute(self.stock, "PRAGMA user_version=14;")
        with self.assertRaisesRegex(ValueError, "schema"):
            update.verify_quiet(self.data)

    def test_opaque_or_encrypted_database_refused(self):
        opaque = b"unreadable sqlite header" * 10
        self.stock.write_bytes(opaque)
        with self.assertRaises(sqlite3.DatabaseError):
            update.verify_quiet(self.data)
        self.assertEqual(self.stock.read_bytes(), opaque)

    def test_open_shift_refused(self):
        self.execute(self.fiscal, "INSERT INTO fiscal_emulator_shift VALUES(NULL);")
        with self.assertRaisesRegex(ValueError, "shift is open"):
            update.verify_quiet(self.data)

    def test_all_known_queues_checked(self):
        for table in update.PENDING:
            self.execute(self.stock, f"INSERT INTO {table} VALUES(1);")
            with self.subTest(table=table), self.assertRaisesRegex(ValueError, "pending"):
                update.verify_quiet(self.data)
            self.execute(self.stock, f"DELETE FROM {table};")
        self.execute(self.stock, "INSERT INTO cash_sale VALUES('other-cashier',NULL,X'7B7D');")
        with self.assertRaisesRegex(ValueError, "pending"):
            update.verify_quiet(self.data)

    def test_unmatched_payments_and_db_sidecar_refused(self):
        self.execute(self.fiscal, "INSERT INTO fiscal_emulator_sale VALUES('orphan');")
        with self.assertRaisesRegex(ValueError, "no local receipt"):
            update.verify_quiet(self.data)
        self.execute(self.fiscal, "DELETE FROM fiscal_emulator_sale;")
        terminal = self.data / update.TERMINAL
        self.execute(terminal, "PRAGMA user_version=1; CREATE TABLE terminal_payment(receipt text,status int);"
                               "INSERT INTO terminal_payment VALUES('no-receipt',1);")
        with self.assertRaisesRegex(ValueError, "no local receipt"):
            update.verify_quiet(self.data)
        self.execute(terminal, "DELETE FROM terminal_payment;")
        (self.data / (update.STOCK + "-wal")).touch()
        with self.assertRaisesRegex(ValueError, "sidecar"):
            update.verify_quiet(self.data)

    @patch("retail_register_update.capabilities")
    def test_update_and_rollback_preserve_databases(self, _):
        prior = update.enroll(self.root, self.data, self.publish, "0.1.0")
        before = self.stock.read_bytes(), self.fiscal.read_bytes()
        package = update.pack(self.publish, self.package, "0.1.1", "0.1.0")
        with update.lease(self.data):
            with self.assertRaisesRegex(ValueError, "maintenance lock"):
                update.switch(self.root, self.data, self.start, self.through, self.package, package["sha256"])
        candidate = update.switch(self.root, self.data, self.start, self.through, self.package, package["sha256"])
        self.assertEqual(candidate["version"], "0.1.1")
        self.assertEqual(update.switch(self.root, self.data, self.start, self.through), prior)
        self.assertEqual((self.stock.read_bytes(), self.fiscal.read_bytes()), before)

    @patch("retail_register_update.capabilities")
    def test_does_not_activate_wrong_package_or_outside_window(self, _):
        update.enroll(self.root, self.data, self.publish, "0.1.0")
        package = update.pack(self.publish, self.package, "0.1.2", "0.1.1")
        pointer = self.root / "active.json"
        previous = pointer.read_bytes()
        with self.assertRaisesRegex(ValueError, "predecessor"):
            update.switch(self.root, self.data, self.start, self.through, self.package, package["sha256"])
        with self.assertRaisesRegex(ValueError, "Outside"):
            update.switch(self.root, self.data, self.start-dt.timedelta(hours=1),
                          self.through-dt.timedelta(hours=1), self.package, package["sha256"])
        with self.assertRaisesRegex(ValueError, "checksum"):
            update.switch(self.root, self.data, self.start, self.through, self.package, "0" * 64)
        self.assertEqual(pointer.read_bytes(), previous)

    def test_enrollment_rejects_production_driver(self):
        with patch.dict("os.environ", {"RETAIL_KKT_DRIVER": "poscenter"}):
            with self.assertRaisesRegex(ValueError, "emulator"):
                update.check_directory(self.data, enroll=True)
