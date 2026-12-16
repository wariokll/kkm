from contextlib import closing
import datetime as dt
import os
from pathlib import Path
import sqlite3
import sys
import tempfile
import unittest
from unittest.mock import patch

import retail_register_activation as activation
import retail_register_group_lab as lab
import retail_register_update as updater


@unittest.skipUnless(sys.platform.startswith("linux") and os.geteuid() != 0, "non-root Linux synthetic lab")
class GroupRolloutTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        base = Path(temporary.name)
        env = patch.dict(os.environ, {"RETAIL_KKT_DRIVER": "emulator"}, clear=True)
        env.start()
        self.addCleanup(env.stop)
        private_home = patch.object(lab, "lab_base", return_value=base)
        private_home.start()
        self.addCleanup(private_home.stop)
        no_exec = patch.object(updater.sp, "Popen", side_effect=AssertionError("unexpected binary execution"))
        no_exec.start()
        self.addCleanup(no_exec.stop)
        init = lab.initialize()
        self.lab = base / init["lab"]
        self.digest = init["sha256"]
        self.original = self.state()
        self.databases = self.db_state()
        now = dt.datetime.now(dt.timezone.utc)
        self.start, self.through = now - dt.timedelta(minutes=1), now + dt.timedelta(minutes=2)

    def state(self):
        return {name: ((root / "active.json").read_bytes(), activation.stamp((root / "active.json").stat()),
                       sorted(entry.name for entry in root.iterdir()), activation.tree_digest(root / "releases"))
                for name in lab.NAMES for root, _ in [lab.fixture_paths(self.lab, name)]}

    def db_state(self):
        return {name: [(file.name, file.read_bytes()) for file in sorted(data.glob("*.db*"))]
                for name in lab.NAMES for _, data in [lab.fixture_paths(self.lab, name)]}

    def plan(self):
        return lab.prepare(self.lab.name, self.digest, self.start, self.through)["plan_sha256"]

    def rewrite(self, path, key, new):
        old = activation.strict_json(path.read_bytes())
        old[key] = new
        path.chmod(0o600)
        path.write_bytes(activation.json_bytes(old))

    def test_partial_then_exact_resume_does_not_switch_A_again(self):
        token = self.plan()
        self.assertEqual(self.state(), self.original)
        rc, first = lab.rollout(self.lab.name, token, simulate=True)
        self.assertEqual(rc, 1)
        self.assertEqual(first["registers"], {"A": "activated", "B": "outcome_unconfirmed", "C": "not_attempted"})
        after_failure = self.state()
        self.assertEqual(after_failure["C"], self.original["C"])
        self.assertNotEqual(after_failure["A"], self.original["A"])
        self.assertNotEqual(after_failure["B"], self.original["B"])
        with self.assertRaisesRegex(lab.Blocked, "explicit_resume_required"):
            lab.rollout(self.lab.name, token)
        self.assertEqual(self.state(), after_failure)
        rc, restarted = lab.rollout(self.lab.name, token, resume=True)
        self.assertEqual(rc, 0)
        self.assertEqual(restarted["registers"], {"A": "already_applied", "B": "recovered", "C": "activated"})
        complete = self.state()
        self.assertEqual(complete["A"], after_failure["A"])
        self.assertEqual(complete["B"][1], after_failure["B"][1])
        self.assertEqual(lab.rollout(self.lab.name, token, resume=True)[1]["registers"],
                         dict.fromkeys(lab.NAMES, "already_applied"))
        self.assertEqual(self.state(), complete)
        self.assertEqual(self.db_state(), self.databases)

    def test_late_pending_or_unknown_C_refuses_before_first_switch(self):
        token = self.plan()
        _, data = lab.fixture_paths(self.lab, "C")
        with closing(sqlite3.connect(data / updater.STOCK)) as db:
            db.execute(f"INSERT INTO {updater.PENDING[0]} VALUES (1)")
            db.commit()
        with self.assertRaisesRegex(lab.Blocked, "synthetic_fixture_database_changed"):
            lab.rollout(self.lab.name, token)
        self.assertEqual(self.state(), self.original)

    def test_predecessor_mismatch_on_last_member_does_not_create_plan(self):
        root, _ = lab.fixture_paths(self.lab, "C")
        path = root / "active.json"
        state = updater.common.read(path)
        state["current"]["version"] = "0.0.9"
        updater.common.write(path, state)
        before = self.state()
        with self.assertRaisesRegex(lab.Blocked, "member_predecessor_mismatch"):
            self.plan()
        self.assertFalse((self.lab / "approved-plan.json").exists())
        self.assertEqual(self.state(), before)

    def test_expired_plan_and_changed_package_do_not_switch(self):
        token = self.plan()
        original_window = updater.window
        with patch.object(updater, "window", side_effect=lambda a, b: original_window(a, b, now=b)), \
                self.assertRaisesRegex(lab.Blocked, "maintenance_window_closed"):
            lab.rollout(self.lab.name, token)
        self.assertEqual(self.state(), self.original)
        with (self.lab / "candidate.zip").open("ab") as package:
            package.write(b"changed")
        with self.assertRaisesRegex(lab.Blocked, "package_checksum_changed"):
            lab.rollout(self.lab.name, token)
        self.assertEqual(self.state(), self.original)

    def test_stale_plan_and_replaced_active_before_first_switch(self):
        token = self.plan()
        with self.assertRaisesRegex(lab.Blocked, "approved_plan_changed"):
            lab.rollout(self.lab.name, "a" * 64)
        root, _ = lab.fixture_paths(self.lab, "C")
        path = root / "active.json"
        updater.common.write(path, updater.common.read(path))
        changed = self.state()
        with self.assertRaisesRegex(lab.Blocked, "unknown_member_state"):
            lab.rollout(self.lab.name, token)
        self.assertEqual(self.state(), changed)

    def test_resume_rejects_replaced_A_same_version_before_any_new_write(self):
        token = self.plan()
        self.assertEqual(lab.rollout(self.lab.name, token, simulate=True)[0], 1)
        root, _ = lab.fixture_paths(self.lab, "A")
        path = root / "active.json"
        updater.common.write(path, updater.common.read(path))
        before = self.state()
        with self.assertRaisesRegex(lab.Blocked, "unknown_member_state"):
            lab.rollout(self.lab.name, token, resume=True)
        self.assertEqual(self.state(), before)
        self.assertEqual(self.state()["C"], self.original["C"])
        self.assertEqual(self.db_state(), self.databases)

    def test_resume_rejects_receipt_changed_after_loss(self):
        token = self.plan()
        self.assertEqual(lab.rollout(self.lab.name, token, simulate=True)[0], 1)
        root, _ = lab.fixture_paths(self.lab, "B")
        [receipt] = root.glob(".activation-*.receipt")
        self.rewrite(receipt, "package_sha256", "9" * 64)
        before = self.state()
        with self.assertRaisesRegex(ValueError, "receipt does not match"):
            lab.rollout(self.lab.name, token, resume=True)
        self.assertEqual(self.state(), before)
        self.assertEqual(self.state()["C"], self.original["C"])

    def test_lock_for_C_is_never_cleared_or_bypassed(self):
        token = self.plan()
        _, data = lab.fixture_paths(self.lab, "C")
        with updater.lease(data) as lock:
            with self.assertRaisesRegex(lab.Blocked, "member_busy_or_lock_requires_manual_reconciliation"):
                lab.rollout(self.lab.name, token)
            self.assertEqual((data / updater.LEASE).read_text().strip(), lock["token"])
            for name in ("A", "B"):
                _, other = lab.fixture_paths(self.lab, name)
                self.assertFalse((other / updater.LEASE).exists())
        self.assertEqual(self.state(), self.original)

    def test_duplicate_enrollment_binding_or_target_refuses_whole_group(self):
        token = self.plan()
        path = self.lab / "approved-plan.json"
        plan = activation.strict_json(path.read_bytes())
        plan["registers"][-1]["generation"] = plan["registers"][0]["generation"]
        self.rewrite(path, "registers", plan["registers"])
        with self.assertRaisesRegex(lab.Blocked, "duplicate_target_generation"):
            lab.rollout(self.lab.name, activation.sha(path.read_bytes()))
        registry = self.lab / "fixture.json"
        rows = activation.strict_json(registry.read_bytes())["registers"]
        rows[-1]["binding"] = rows[0]["binding"]
        self.rewrite(registry, "registers", rows)
        with self.assertRaisesRegex(lab.Blocked, "duplicate_or_invalid_lab_member"):
            lab.rollout(self.lab.name, token)
        self.assertEqual(self.state(), self.original)

    def test_symlink_alias_refused_and_plan_cannot_be_replaced_via_prepare(self):
        token = self.plan()
        with self.assertRaises(FileExistsError):
            self.plan()
        self.assertEqual(lab.read_doc(self.lab / "approved-plan.json")[1], token)
        _, data_a = lab.fixture_paths(self.lab, "A")
        _, data_c = lab.fixture_paths(self.lab, "C")
        data_c.rename(self.lab / "held-C")
        data_c.symlink_to(data_a, target_is_directory=True)
        with self.assertRaisesRegex(ValueError, "canonical local directory"):
            lab.rollout(self.lab.name, token)
        self.assertEqual(self.state(), self.original)
