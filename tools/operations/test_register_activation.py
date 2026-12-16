import datetime as dt
from dataclasses import replace
import os
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch
import uuid

import retail_register_activation as activation
import retail_register_update as updater
import test_register_update


@unittest.skipUnless(sys.platform.startswith("linux") and os.geteuid() != 0,
                     "activation is a non-root Linux lab primitive")
class ActivationReceiptTests(unittest.TestCase):
    def setUp(self):
        fixture = test_register_update.RegisterReleaseTests()
        fixture.setUp()
        self.addCleanup(fixture.doCleanups)
        self.root, self.data, self.package = fixture.root, fixture.data, fixture.package
        self.lab = self.root.parent
        self.stock, self.fiscal = fixture.stock, fixture.fiscal
        for path in (self.root, self.data, self.stock, self.fiscal):
            path.chmod(0o700 if path.is_dir() else 0o600)
        # Real temporary SQLite emulator data, including checkpointed WAL mode;
        # only executable capability checks are stubbed during fixture creation.
        for database in (self.stock, self.fiscal):
            fixture.execute(database, "PRAGMA journal_mode=WAL; PRAGMA wal_checkpoint(TRUNCATE);")
        self.before_db = {path.name: path.read_bytes() for path in self.data.glob("*.db")}
        with patch.object(updater, "capabilities"):
            self.old = updater.enroll(self.root, self.data, fixture.publish, "0.1.0")
            updater.binary(fixture.publish, updater.common.rid()).write_bytes(b"candidate fixture executable")
            package_meta = updater.pack(fixture.publish, self.package, "0.1.1", "0.1.0")
        self.before_files = set(self.data.iterdir())
        self.package.chmod(0o600)
        (self.root / "releases").chmod(0o700)
        with tempfile.TemporaryDirectory(dir=self.lab) as stage:
            candidate = Path(stage)
            updater.extract(self.package, package_meta["sha256"], candidate)
            expected_tree = activation.tree_digest(candidate)
        self.active = self.root / "active.json"
        self.original = self.active.read_bytes()
        with updater.lease(self.data) as lock:
            updater.verify_current(self.root, self.data, lock)
            expected = activation.snapshot_locked(self.lab, self.root, self.data, lock)
        self.approval = activation.Approval(expected, "a" * 64, package_meta["sha256"], expected_tree,
                                              "0.1.1", uuid.uuid4().hex, fixture.start, fixture.through)
        self.target = self.root / "releases" / self.approval.generation
        self.journal = self.root / (".activation-" + self.approval.generation + ".receipt")
        self.next = self.root / (".activation-" + self.approval.generation + ".next")

    def apply(self, approval=None, package=None):
        with updater.lease(self.data) as lock:
            # The primitive must not launch code, including SQLCipher handshakes
            # or any packaged/injected fixtures: readiness is a caller duty.
            with patch.object(updater.sp, "Popen", side_effect=AssertionError("unexpected child")):
                return activation.activate_locked(self.lab, self.root, self.data, lock,
                                                  approval or self.approval, package)

    def verify_unchanged_databases(self):
        self.assertEqual(self.before_db, {path.name: path.read_bytes() for path in self.data.glob("*.db")})
        self.assertEqual(self.before_files, set(self.data.iterdir()))

    def authorize_then_fault(self, after_replace):
        if after_replace:
            original_write = updater.common.write

            def stop_before_commit(path, value):
                if path == self.journal and value["phase"] == "committed":
                    raise OSError("injected termination after pointer replacement")
                return original_write(path, value)

            fault = patch.object(updater.common, "write", side_effect=stop_before_commit)
        else:
            original_replace = Path.replace

            def stop_before_replace(path, target):
                if path == self.next:
                    raise OSError("injected termination before pointer replacement")
                return original_replace(path, target)

            fault = patch.object(Path, "replace", stop_before_replace)
        with fault, self.assertRaisesRegex(OSError, "injected termination"):
            self.apply(package=self.package)
        self.assertEqual(updater.common.read(self.journal)["phase"], "prepared")

    def test_exact_activation_and_noop_reuse_committed_receipt(self):
        self.assertEqual(self.apply(package=self.package), "activated")
        self.assertEqual(updater.read_enrolled(self.root, self.data)["previous"], self.old)
        self.assertEqual(updater.read_enrolled(self.root, self.data)["current"],
                         {"id": self.approval.generation, "version": self.approval.version})
        self.assertEqual(updater.common.read(self.journal)["phase"], "committed")
        tracked = tuple(activation.stamp(path.stat()) for path in (self.active, self.target, self.journal))
        self.package.unlink()
        with patch.object(updater, "extract", side_effect=AssertionError("re-extracted committed release")):
            self.assertEqual(self.apply(), "already_applied")
        self.assertEqual(tracked, tuple(activation.stamp(path.stat()) for path in (self.active, self.target, self.journal)))
        self.verify_unchanged_databases()

    def test_resumes_prepared_before_publish_without_reextracting(self):
        self.authorize_then_fault(after_replace=False)
        self.assertEqual(self.original, self.active.read_bytes())
        self.assertEqual(activation.identity(self.next.stat()), tuple(updater.common.read(self.journal)["pointer"]))
        self.package.unlink()
        with patch.object(updater, "extract", side_effect=AssertionError("re-extracted prepared release")):
            self.assertEqual(self.apply(), "activated")
        self.assertFalse(self.next.exists())
        self.assertEqual(updater.common.read(self.journal)["phase"], "committed")
        self.verify_unchanged_databases()

    def test_recovers_replaced_pointer_without_publishing_a_second_time(self):
        self.authorize_then_fault(after_replace=True)
        token = activation.stamp(self.active.stat())
        self.package.unlink()
        with patch.object(updater, "extract", side_effect=AssertionError("re-extracted committed release")):
            self.assertEqual(self.apply(), "recovered")
        self.assertEqual(token, activation.stamp(self.active.stat()))
        self.assertEqual(self.apply(), "already_applied")
        self.verify_unchanged_databases()

    def test_recovers_replace_before_parent_fsync(self):
        real_sync = activation.sync_directory

        def stop_after_replace(directory):
            if directory == self.root and self.active.read_bytes() != self.original:
                raise OSError("injected crash before parent fsync")
            return real_sync(directory)

        with patch.object(activation, "sync_directory", side_effect=stop_after_replace), \
                self.assertRaisesRegex(OSError, "before parent fsync"):
            self.apply(package=self.package)
        self.assertEqual(updater.common.read(self.journal)["phase"], "prepared")
        self.assertEqual(self.apply(), "recovered")
        self.verify_unchanged_databases()

    def test_refuses_staged_target_without_durable_intent(self):
        with patch.object(updater.common, "write", side_effect=OSError("cannot write receipt")), \
                self.assertRaisesRegex(OSError, "cannot write receipt"):
            self.apply(package=self.package)
        self.assertEqual(self.active.read_bytes(), self.original)
        self.assertTrue(self.target.is_dir())
        self.assertFalse(self.journal.exists())
        with self.assertRaisesRegex(ValueError, "Unexpected activation state"):
            self.apply(package=self.package)
        self.verify_unchanged_databases()

    def test_rejects_replaced_pointer_with_same_document_and_version(self):
        self.authorize_then_fault(after_replace=True)
        updater.common.write(self.active, updater.common.read(self.active))
        with self.assertRaisesRegex(ValueError, "Prepared activation does not match"):
            self.apply()
        self.assertEqual(updater.common.read(self.journal)["phase"], "prepared")
        self.verify_unchanged_databases()

    def test_rejects_edited_target_same_version_on_resume(self):
        self.authorize_then_fault(after_replace=False)
        exe = updater.binary(self.target / "register", updater.common.rid())
        exe.write_bytes(b"changed approved tree")
        with self.assertRaisesRegex(ValueError, "target tree changed"):
            self.apply()
        self.assertEqual(self.original, self.active.read_bytes())
        self.verify_unchanged_databases()

    def test_rejects_unexpected_pointer_before_staging(self):
        updater.common.write(self.active, updater.common.read(self.active))
        with self.assertRaisesRegex(ValueError, "Unexpected activation state"):
            self.apply(package=self.package)
        self.assertFalse(self.target.exists())
        self.assertFalse(self.journal.exists())

    def test_rejects_edited_fixture_db_and_foreign_lease(self):
        with updater.lease(self.data) as lock:
            with self.assertRaisesRegex(ValueError, "caller's existing maintenance lease"):
                activation.activate_locked(self.lab, self.root, self.data, {**lock, "token": uuid.uuid4().hex},
                                          self.approval, self.package)
            self.assertTrue((self.data / updater.LEASE).is_file())
        self.stock.write_bytes(self.stock.read_bytes() + b"changed")
        with self.assertRaisesRegex(ValueError, "fixture content changed"):
            self.apply(package=self.package)
        self.assertEqual(self.original, self.active.read_bytes())
        self.assertFalse(self.target.exists())

    def test_lost_receipt_or_unapproved_digest_does_not_authorize_apply(self):
        with self.assertRaisesRegex(ValueError, "checksum mismatch"):
            self.apply(replace(self.approval, package_sha256="b" * 64), self.package)
        self.assertFalse(self.target.exists())
        self.assertFalse(self.journal.exists())
        self.assertEqual(self.apply(package=self.package), "activated")
        with self.assertRaisesRegex(ValueError, "receipt does not match"):
            self.apply(replace(self.approval, approval_sha256="c" * 64))
        self.journal.unlink()
        with self.assertRaisesRegex(ValueError, "Unexpected activation state"):
            self.apply()
        self.verify_unchanged_databases()

    def test_rejects_links_and_window_before_mutating(self):
        linked = self.lab / "alias.zip"
        linked.symlink_to(self.package)
        with self.assertRaisesRegex(ValueError, "canonical fixture file"):
            self.apply(package=linked)
        hardlink = self.lab / "hardlink.zip"
        os.link(self.package, hardlink)
        with self.assertRaisesRegex(ValueError, "unsafe file"):
            self.apply(package=self.package)
        expired = replace(self.approval, start=self.approval.start - dt.timedelta(days=1),
                          through=self.approval.through - dt.timedelta(days=1))
        with self.assertRaisesRegex(ValueError, "Outside maintenance window"):
            self.apply(expired, self.package)
        self.assertFalse(self.target.exists())
        self.assertFalse(self.journal.exists())
        self.verify_unchanged_databases()
