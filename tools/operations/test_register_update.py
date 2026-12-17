import datetime as dt
import hashlib
import os
from pathlib import Path
import shutil
import sqlite3
import subprocess as sp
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
            PRAGMA user_version=14;
            CREATE TABLE cash_sale(receipt_id text, journal_sequence int, receipt blob, queue_created_at_utc_ms integer);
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
        for unsupported in (13, 15, 999):
            self.execute(self.stock, f"PRAGMA user_version={unsupported};")
            with self.subTest(schema=unsupported), self.assertRaisesRegex(ValueError, "schema"):
                update.verify_quiet(self.data)

    @patch("retail_register_update.probe_capability")
    def test_refuses_previous_stock_schema_package_and_binary(self, probe):
        probe.return_value = b"retail-register-maintenance:1:stock=13:fiscal=6:terminal=1"
        with self.assertRaisesRegex(ValueError, "compatible controlled-emulator contract"):
            update.capabilities(update.binary(self.publish, update.common.rid()))
        old = {"product": "retail-register-emulator", "rid": update.common.rid(),
               "schemas": {**update.SCHEMA, "stock": 13}, "version": "0.1.1", "previous": "0.1.0"}
        with self.assertRaisesRegex(ValueError, "Unsupported register version or local schema"):
            update.manifest(old)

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

    def test_optional_cash_return_intent_blocks_maintenance(self):
        update.verify_quiet(self.data)  # pre-upgrade schema 14
        self.execute(self.stock, "CREATE TABLE pending_cash_return_approval(id int);")
        update.verify_quiet(self.data)
        self.execute(self.stock, "INSERT INTO pending_cash_return_approval VALUES(1);")
        with self.assertRaisesRegex(ValueError, "pending"):
            update.verify_quiet(self.data)

    def test_all_known_queues_checked(self):
        for table in update.PENDING:
            self.execute(self.stock, f"INSERT INTO {table} VALUES(1);")
            with self.subTest(table=table), self.assertRaisesRegex(ValueError, "pending"):
                update.verify_quiet(self.data)
            self.execute(self.stock, f"DELETE FROM {table};")
        self.execute(self.stock, "INSERT INTO cash_sale(receipt_id,journal_sequence,receipt) VALUES('other-cashier',NULL,X'7B7D');")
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

    @patch("retail_register_update.capabilities")
    def test_checkpointed_plain_wal_creates_no_sidecars(self, _):
        for db in (self.stock, self.fiscal):
            self.execute(db, "PRAGMA journal_mode=WAL; PRAGMA wal_checkpoint(TRUNCATE);")
        before = update.database_signature(self.data)
        paths = {path.name for path in self.data.iterdir()}
        item = update.enroll(self.root, self.data, self.publish, "0.1.0")
        status = update.check(self.root, self.data)
        self.assertEqual((status["version"], status["generation"]), (item["version"], item["id"]))
        package = update.pack(self.publish, self.package, "0.1.1", "0.1.0")
        update.switch(self.root, self.data, self.start, self.through, self.package, package["sha256"])
        update.switch(self.root, self.data, self.start, self.through)
        self.assertEqual(update.database_signature(self.data), before)
        self.assertEqual({path.name for path in self.data.iterdir()}, paths | {update.MARKER})

    @patch("retail_register_update.capabilities")
    def test_check_pairing_and_unknown_legacy(self, _):
        copied = self.data.parent / "unrelated-data"
        shutil.copytree(self.data, copied)
        other_root = self.root.parent / "unrelated-release"
        other_root.mkdir()
        update.enroll(self.root, self.data, self.publish, "0.1.0")
        update.enroll(other_root, copied, self.publish, "0.1.0")
        pointer = (self.root / "active.json").read_bytes()
        before = self.stock.read_bytes()
        result = update.check(self.root, self.data)
        self.assertEqual((result["storage"], result["pending"]), ("plain", 0))
        self.assertEqual(self.stock.read_bytes(), before)
        self.assertEqual((self.root / "active.json").read_bytes(), pointer)
        with update.lease(self.data):
            with self.assertRaisesRegex(ValueError, "maintenance lock"):
                update.check(self.root, self.data)
            with self.assertRaisesRegex(ValueError, "not securely paired"):
                update.check(self.root, copied)
            with self.assertRaisesRegex(ValueError, "not securely paired"):
                update.switch(self.root, copied, self.start, self.through)
        marker = self.data / update.MARKER
        marker.write_text("retail-managed-emulator:1\n", encoding="ascii")
        with self.assertRaisesRegex(ValueError, "binding does not match"):
            update.check(self.root, self.data)

    @patch("retail_register_update.capabilities")
    def test_package_refuses_unlabelled_raw_key(self, _):
        path = self.publish / "empty-looking.txt"
        path.write_text("ac" * 32 + "\n", encoding="ascii")
        with self.assertRaisesRegex(ValueError, "raw key material"):
            update.pack(self.publish, self.package, "0.1.1", "0.1.0")
        self.assertFalse(self.package.exists())

    @patch("retail_register_update.sp.run")
    def test_cipher_probe_does_not_send_key_or_data_to_old_binary(self, run):
        settings = dict(zip(update.CIPHER_ENV, ("fixture-key-path", "fixture-library", "fixture-checksum")))
        with patch.dict(os.environ, settings):
            exe = update.binary(self.publish, update.common.rid())
            run.return_value = sp.CompletedProcess([], 78, stdout=b"")
            with self.assertRaisesRegex(ValueError, "no verified SQLCipher"):
                update.verify_release_data(self.data, exe, {"token": "fixture-lease"}, "sqlcipher")
            self.assertEqual(run.call_count, 1)
            argv, call = run.call_args.args[0], run.call_args.kwargs
            self.assertEqual(argv[-1], "--managed-register-cipher-contract")
            self.assertTrue(all(name not in call["env"] for name in update.CIPHER_ENV))
            self.assertNotEqual(call["env"]["RETAIL_REGISTER_DATA"], str(self.data))
            self.assertNotIn("RETAIL_REGISTER_UPDATE_LEASE", call["env"])

    @patch("retail_register_update.capabilities")
    @patch("retail_register_update.verify_release_data")
    def test_cipher_mode_missing_or_mixed_settings_fail_without_probe(self, probe, _):
        settings = dict(zip(update.CIPHER_ENV, ("fixture-key", "fixture-library", "fixture-checksum")))
        with patch.dict(os.environ, settings):
            update.enroll(self.root, self.data, self.publish, "0.1.0")
        probe.reset_mock()
        with self.assertRaisesRegex(ValueError, "mode does not match"):
            update.check(self.root, self.data)
        with patch.dict(os.environ, {update.CIPHER_ENV[0]: "fixture-key"}):
            with self.assertRaisesRegex(ValueError, "All three"):
                update.check(self.root, self.data)
        probe.assert_not_called()

    @patch("retail_register_update.capabilities")
    def test_plan_inspects_exact_candidate_and_never_enrolls(self, _):
        previous = update.enroll(self.root, self.data, self.publish, "0.1.0")
        package = update.pack(self.publish, self.package, "0.1.1", "0.1.0")
        before_files = {p.relative_to(self.root): p.read_bytes() for p in self.root.rglob("*") if p.is_file()}
        before_databases = self.stock.read_bytes(), self.fiscal.read_bytes()
        scratch_parent = self.root.parent / "scratch"
        scratch_parent.mkdir()
        with patch.dict(os.environ, {"TMPDIR": str(scratch_parent)}):
            result = update.plan(self.root, self.data, self.package, package["sha256"])
        self.assertEqual(result, {"version": "0.1.0", "generation": previous["id"], "storage": "plain",
                                  "pending": 0, "shift_open": False, "schemas": update.SCHEMA,
                                  "candidate_version": "0.1.1", "sha256": package["sha256"],
                                  "authorizes_update": False})
        self.assertEqual(before_files, {p.relative_to(self.root): p.read_bytes()
                                       for p in self.root.rglob("*") if p.is_file()})
        self.assertEqual(before_databases, (self.stock.read_bytes(), self.fiscal.read_bytes()))
        self.assertEqual(list(scratch_parent.iterdir()), [])
        self.assertFalse((self.data / update.LEASE).exists())

    @patch("retail_register_update.capabilities")
    def test_plan_refuses_wrong_digest_predecessor_and_open_shift(self, capability):
        update.enroll(self.root, self.data, self.publish, "0.1.0")
        wrong = update.pack(self.publish, self.package, "0.1.2", "0.1.1")
        capability.reset_mock()
        with self.assertRaisesRegex(ValueError, "checksum"):
            update.plan(self.root, self.data, self.package, "0" * 64)
        with self.assertRaisesRegex(ValueError, "predecessor"):
            update.plan(self.root, self.data, self.package, wrong["sha256"])
        self.execute(self.fiscal, "INSERT INTO fiscal_emulator_shift VALUES(NULL);")
        with self.assertRaisesRegex(ValueError, "shift is open"):
            update.plan(self.root, self.data, self.package, wrong["sha256"])
        capability.assert_not_called()
        self.assertFalse((self.data / update.LEASE).exists())

    @patch("retail_register_update.capabilities")
    def test_plan_unsafe_temporary_path_fails_before_temp_probe(self, _):
        update.enroll(self.root, self.data, self.publish, "0.1.0")
        alias = self.root.parent / "external-link"
        alias.symlink_to(self.data, target_is_directory=True)
        for setting, path in (("TMPDIR", str(self.root / "no-create")), ("TEMP", str(alias))):
            with self.subTest(setting=setting), patch.dict(os.environ, {setting: path}), \
                patch("retail_register_update.tempfile.TemporaryDirectory") as mkdir, \
                patch("retail_register_update.tempfile.gettempdir") as probe:
                with self.assertRaisesRegex(ValueError, "scratch must be outside"):
                    update.plan(self.root, self.data, self.package, "0" * 64)
                mkdir.assert_not_called()
                probe.assert_not_called()
        self.assertFalse((self.data / update.LEASE).exists())

    @patch("retail_register_update.capabilities")
    def test_plan_never_opens_nonregular_or_unreadable_candidate(self, _):
        update.enroll(self.root, self.data, self.publish, "0.1.0")
        directory = self.root.parent
        supplied = [directory]
        if hasattr(os, "mkfifo"):
            fifo = directory / "offered.fifo"
            os.mkfifo(fifo)
            supplied.append(fifo)
        alias = directory / "operator-alias"
        alias.symlink_to(self.stock)
        supplied.append(alias)
        for path in supplied:
            with self.subTest(path=path.name), self.assertRaisesRegex(ValueError, "regular file"):
                update.plan(self.root, self.data, path, "0" * 64)
        with self.assertRaises(FileNotFoundError):
            update.plan(self.root, self.data, self.package, "0" * 64)

    def test_extraction_uses_same_privately_verified_bytes(self):
        original = b"approved candidate bytes"
        self.package.write_bytes(original)
        digest = hashlib.sha256(original).hexdigest()
        with update.verified_package(self.package, digest, self.root.parent) as verified:
            self.package.write_bytes(b"candidate changed")
            self.assertEqual(verified.read(), original)
