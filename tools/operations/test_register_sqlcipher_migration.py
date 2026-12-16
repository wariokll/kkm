"""Tests use disposable SQLite data and an explicitly configured real SQLCipher shell."""

import os
from pathlib import Path
import secrets
import sqlite3
import subprocess
import sys
import tempfile
import unittest

PROGRAM = Path(__file__).with_name("migrate_register_sqlcipher.py")
SQLCIPHER = os.environ.get("RETAIL_TEST_SQLCIPHER")
SYNTHETIC = "Private test receipt 0d41cb82-1b62-4bae-a59b-683fe86ec76a"
SCHEMA = """
PRAGMA auto_vacuum=FULL;
PRAGMA user_version=11;
PRAGMA application_id=7142015;
CREATE TABLE cash_register(id TEXT NOT NULL);
CREATE TABLE stock_cursor(server TEXT);
CREATE TABLE cached_stock(name TEXT COLLATE NOCASE);
CREATE TABLE cash_sale(id INTEGER PRIMARY KEY AUTOINCREMENT, payload BLOB);
CREATE TABLE cash_sale_fiscal(receipt INTEGER REFERENCES cash_sale(id));
CREATE INDEX cash_sale_fiscal_receipt ON cash_sale_fiscal(receipt);
CREATE VIEW cashier_summary AS SELECT id FROM cash_sale;
CREATE TRIGGER add_fiscal_confirmation AFTER INSERT ON cash_sale BEGIN
  INSERT INTO cash_sale_fiscal(receipt) VALUES(new.id);
END;
INSERT INTO cash_register VALUES('rt-synth');
INSERT INTO cash_sale(payload) VALUES(x'0001500061626300FF');
"""


@unittest.skipUnless(SQLCIPHER, "set RETAIL_TEST_SQLCIPHER to a trusted SQLCipher 4.22+ shell")
class MigrationTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix="kkm-sqlcipher-test-")
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        self.source = self.root / "касса ' А.db"
        self.output = self.root / "новая ' касса.db"
        self.key = secrets.token_hex(32)
        self.keyfile = self.root / "private.key"
        self.keyfile.touch(mode=0o600)
        self.keyfile.write_bytes(self.key.encode("ascii") + b"\r\n")
        db = sqlite3.connect(self.source)
        try:
            db.executescript(SCHEMA)
            db.execute("INSERT INTO cached_stock VALUES(?)", (SYNTHETIC,))
            db.commit()
        finally:
            db.close()

    def migrate(self, source=None, output=None):
        result = subprocess.run(
            [sys.executable, os.fspath(PROGRAM), os.fspath(source or self.source), os.fspath(output or self.output),
             "--sqlcipher", SQLCIPHER, "--key-file", os.fspath(self.keyfile), "--timeout", "20"],
            capture_output=True, text=True, timeout=30, check=False)
        self.assertNotIn(self.key, result.stdout + result.stderr)
        self.assertNotIn(SYNTHETIC, result.stdout + result.stderr)
        return result

    def test_round_trip_verifies_encryption_and_preserves_every_receipt(self):
        original = self.source.read_bytes()
        self.assertIn(SYNTHETIC.encode(), original)
        result = self.migrate()
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(self.source.read_bytes(), original)
        self.assertNotIn(SYNTHETIC.encode(), self.output.read_bytes())
        if os.name == "posix":
            self.assertEqual(self.output.stat().st_mode & 0o077, 0)
            self.assertEqual(self.output.stat().st_nlink, 1)
        with sqlite3.connect(self.output.as_uri() + "?mode=ro", uri=True) as plain:
            with self.assertRaises(sqlite3.DatabaseError):
                plain.execute("SELECT COUNT(*) FROM sqlite_schema").fetchone()
        reopened = subprocess.run([SQLCIPHER, "-batch", "-bail", "-init", os.devnull, "-readonly", os.fspath(self.output)],
            input=f"""PRAGMA key = "x'{self.key}'";
PRAGMA user_version;
PRAGMA application_id;
PRAGMA auto_vacuum;
SELECT hex(payload) FROM cash_sale;
SELECT seq FROM sqlite_sequence WHERE name='cash_sale';
SELECT receipt FROM cash_sale_fiscal;
SELECT name FROM cached_stock;
SELECT COUNT(*) FROM sqlite_schema WHERE name IN ('add_fiscal_confirmation','cashier_summary','cash_sale_fiscal_receipt');
""", text=True, capture_output=True, timeout=15, check=False)
        self.assertEqual(reopened.returncode, 0)
        self.assertEqual(reopened.stdout.splitlines()[-8:],
                         ["11", "7142015", "1", "0001500061626300FF", "1", "1", SYNTHETIC, "3"])
        self.assertEqual(list(self.root.glob(".kkm-sqlcipher-*")), [])

    def test_no_overwrite_no_in_place_and_no_reuse_of_encrypted_source(self):
        before = self.source.read_bytes()
        self.output.write_bytes(b"do not replace")
        result = self.migrate()
        self.assertNotEqual(result.returncode, 0)
        self.assertEqual(self.output.read_bytes(), b"do not replace")
        self.assertNotEqual(self.migrate(output=self.source).returncode, 0)
        self.assertEqual(self.source.read_bytes(), before)
        self.output.unlink()
        self.assertEqual(self.migrate().returncode, 0)
        another = self.root / "next.db"
        self.assertNotEqual(self.migrate(source=self.output, output=another).returncode, 0)
        self.assertFalse(another.exists())

    def test_active_wal_refused_but_checkpointed_wal_mode_can_be_migrated(self):
        db = sqlite3.connect(self.source)
        try:
            db.execute("PRAGMA journal_mode=WAL")
            db.execute("INSERT INTO cached_stock VALUES('another test entry')")
            db.commit()
            self.assertTrue(Path(str(self.source) + "-wal").is_file())
            result = self.migrate()
            self.assertNotEqual(result.returncode, 0)
            self.assertIn("WAL", result.stderr)
            self.assertFalse(self.output.exists())
        finally:
            db.close()
        self.assertFalse(Path(str(self.source) + "-wal").exists())
        before = self.source.read_bytes()
        result = self.migrate()
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(self.source.read_bytes(), before)
        self.assertFalse(Path(str(self.source) + "-wal").exists())

    def test_unknown_database_and_foreign_key_corruption_are_refused(self):
        unknown = self.root / "unknown.db"
        db = sqlite3.connect(unknown)
        try:
            db.execute("CREATE TABLE unrelated(x INTEGER)")
            db.commit()
        finally:
            db.close()
        self.assertNotEqual(self.migrate(source=unknown).returncode, 0)
        self.assertFalse(self.output.exists())
        db = sqlite3.connect(self.source)
        try:
            db.execute("INSERT INTO cash_sale_fiscal VALUES(10000)")
            db.commit()
        finally:
            db.close()
        error = self.migrate()
        self.assertNotEqual(error.returncode, 0)
        self.assertIn("foreign keys", error.stderr)
        self.assertFalse(self.output.exists())

    def test_key_file_strict_format(self):
        self.keyfile.write_bytes(b"A" * 64)
        self.assertNotEqual(self.migrate().returncode, 0)
        self.keyfile.write_bytes(self.key.encode("ascii") + b"\n\n")
        self.assertNotEqual(self.migrate().returncode, 0)
        self.assertFalse(self.output.exists())

    @unittest.skipUnless(os.name == "posix", "POSIX key-file permissions")
    def test_key_file_with_permissions_or_symlink_is_refused(self):
        self.keyfile.chmod(0o644)
        self.assertNotEqual(self.migrate().returncode, 0)
        actual = self.root / "key-real"
        self.keyfile.rename(actual)
        self.keyfile.symlink_to(actual)
        self.assertNotEqual(self.migrate().returncode, 0)
        self.assertFalse(self.output.exists())


if __name__ == "__main__":
    unittest.main()
