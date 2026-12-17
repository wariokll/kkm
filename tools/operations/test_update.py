import hashlib
import json
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch
import uuid
import zipfile

import retail_update as update


class OfflineUpdateTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        (self.root / "releases").mkdir()
        (self.root / "backups").mkdir()
        self.old = {"generation": uuid.uuid4().hex, "version": "0.1.0", "schema": 35, "database": "retail"}
        self.new = {"generation": uuid.uuid4().hex, "version": "0.1.1", "schema": 36,
                    "database": "retail_drill_test"}
        self.info = {"version": self.new["version"], "previous_version": self.old["version"],
                     "schema": self.new["schema"], "previous_schema": self.old["schema"], "rid": update.rid()}
        approvals = patch("retail_update.retail_ops.open_return_approvals", return_value=0)
        self.approvals = approvals.start()
        self.addCleanup(approvals.stop)
        self.active = self.root / "active.json"
        update.write(self.active, self.old)

    def test_roundtrip(self):
        installed = self.root / "publish" / "server"
        installed.mkdir(parents=True)
        executable = update.executable(installed.parent, update.rid())
        executable.write_bytes(b"test-binary")
        package = self.root / "release.zip"
        data = update.build_package(installed, package, "0.1.1", 36, "0.1.0", 35)
        target = self.root / "unpacked"
        self.assertEqual(update.stage(package, data["sha256"], target, update.rid()), self.info)
        self.assertEqual(update.executable(target, update.rid()).read_bytes(), b"test-binary")
        with self.assertRaises(FileExistsError):
            update.build_package(installed, package, "0.1.1", 36, "0.1.0", 35)

    def test_checksum(self):
        package = self.root / "release.zip"
        package.write_bytes(b"nondelivery")
        with self.assertRaisesRegex(ValueError, "checksum"):
            update.stage(package, "1" * 64, self.root / "unpacked", update.rid())

    def test_unsafe_archive_paths(self):
        for name in ("server/../../escaped", "server/windows\\escape", "server/dir/NUL.txt",
                     "SERVER/file.txt", "server/test.key", "server/appsettings.Production.json"):
            with self.subTest(name=name):
                package = self.root / "release.zip"
                with zipfile.ZipFile(package, "w") as archive:
                    archive.writestr("release.json", json.dumps(self.info))
                    archive.writestr(name, b"fail")
                checksum = hashlib.sha256(package.read_bytes()).hexdigest()
                with self.assertRaises(ValueError):
                    update.stage(package, checksum, self.root / "unpacked", update.rid())
                self.assertFalse((self.root / "unpacked").exists())

    def test_manifest_validation(self):
        for fields in ({"schema": 33}, {"schema": True}, {"previous_version": "0.1.2"},
                       {"version": "0.4.0-rc3"}, {"rid": "unexpected"}):
            with self.subTest(fields=fields), self.assertRaises(ValueError):
                update.manifest(self.info | fields, update.rid())

    def prepared(self):
        for pointer in self.old, self.new:
            target = update.executable(update.generation(self.root, pointer), update.rid())
            target.parent.mkdir(parents=True)
            target.touch()
        state = {"old": self.old, "new": self.new, "source_stamp": "original", "staged_stamp": "candidate"}
        update.write(update.generation(self.root, self.new) / "prepared.json", state)

    @patch("retail_update.database_is_quiet")
    @patch("retail_update.fingerprint")
    def test_activation_and_rollback(self, fingerprint, _):
        fingerprint.side_effect = ("original", "candidate", "original", "candidate")
        self.prepared()
        update.change(self.root, self.new["generation"], rollback=False)
        self.assertEqual(update.read(self.active), self.new)
        update.change(self.root, self.new["generation"], rollback=True)
        self.assertEqual(update.read(self.active), self.old)

    @patch("retail_update.database_is_quiet")
    @patch("retail_update.fingerprint")
    def test_never_rollback_after_write(self, fingerprint, _):
        fingerprint.side_effect = ("original", "new-sale")
        self.prepared()
        update.write(self.active, self.new)
        with self.assertRaisesRegex(ValueError, "changed"):
            update.change(self.root, self.new["generation"], rollback=True)
        self.assertEqual(update.read(self.active), self.new)

    @patch("retail_update.database_is_quiet", side_effect=ValueError("server is active"))
    def test_never_update_running_server(self, _):
        self.prepared()
        with self.assertRaisesRegex(ValueError, "active"):
            update.change(self.root, self.new["generation"], rollback=False)
        self.assertEqual(update.read(self.active), self.old)

    @patch("retail_update.database_is_quiet")
    @patch("retail_update.retail_ops.summary")
    @patch("retail_update.retail_ops.backup")
    @patch("retail_update.stage")
    def test_version_gate_before_backup(self, stage, backup, summary, _):
        stage.return_value = self.info | {"previous_version": "0.0.1"}
        summary.return_value = {"schema": 35, "pending": 0, "review": 0}
        with self.assertRaisesRegex(ValueError, "predecessor"):
            update.prepare(self.root, self.root / "zip", "0" * 64, "age", self.root / "key")
        backup.assert_not_called()
        self.assertEqual(list((self.root / "releases").iterdir()), [])
        self.assertEqual(update.read(self.active), self.old)


    @patch("retail_update.database_is_quiet")
    @patch("retail_update.retail_ops.summary")
    @patch("retail_update.retail_ops.open_cash_returns", return_value=2)
    @patch("retail_update.stage")
    def test_pending_refunds_stop_prepare_before_snapshot(self, stage, pending, summary, _):
        self.old["schema"] = 37
        update.write(self.active, self.old)
        summary.return_value = {"schema": 37, "pending": 0, "review": 0}
        with self.assertRaisesRegex(ValueError, "cash refunds"):
            update.prepare(self.root, self.root / "zip", "0" * 64, "age", self.root / "key")
        pending.assert_called_once_with("retail", 37)
        stage.assert_not_called()
        self.assertEqual(update.read(self.active), self.old)

    @patch("retail_update.database_is_quiet")
    @patch("retail_update.retail_ops.summary")
    @patch("retail_update.retail_ops.open_cash_returns")
    @patch("retail_update.stage")
    def test_pre37_approval_blocks_prepare_before_package(self, stage, cash, summary, _):
        self.old["schema"] = 36
        update.write(self.active, self.old)
        summary.return_value = {"schema": 36, "pending": 0, "review": 0}
        self.approvals.return_value = 1
        with self.assertRaisesRegex(ValueError, "return approvals"):
            update.prepare(self.root, self.root / "zip", "0" * 64, "age", self.root / "key")
        self.approvals.assert_called_once_with("retail", 36)
        cash.assert_not_called()
        stage.assert_not_called()
        self.assertEqual(update.read(self.active), self.old)

    @patch("retail_update.database_is_quiet")
    @patch("retail_update.retail_ops.open_cash_returns", side_effect=[0, 1])
    @patch("retail_update.fingerprint")
    def test_pending_refunds_stop_switch_without_writing_pointer(self, fingerprint, pending, _):
        self.old["schema"], self.new["schema"] = 36, 37
        update.write(self.active, self.old)
        self.prepared()
        with self.assertRaisesRegex(ValueError, "cash refunds"):
            update.change(self.root, self.new["generation"], rollback=False)
        self.assertEqual(update.read(self.active), self.old)
        self.assertEqual(pending.call_count, 2)
        fingerprint.assert_not_called()


if __name__ == "__main__":
    unittest.main()
