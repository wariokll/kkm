import json
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

import retail_register_readiness as readiness
import retail_register_update as updater
import test_register_update


class RegisterReadinessTests(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.directory = Path(folder.name)
        self.manifest = self.directory / "fixture.json"
        environment = patch.dict("os.environ", {"RETAIL_KKT_DRIVER": "emulator"})
        environment.start()
        self.addCleanup(environment.stop)

    def test_two_enrolled_registers_only_open_shift_is_blocked(self):
        fixtures = []
        for _ in range(2):
            demo = test_register_update.RegisterReleaseTests()
            demo.setUp()
            self.addCleanup(demo.doCleanups)
            for path in (demo.root, demo.data):
                path.chmod(0o700)
            binary = updater.binary(demo.publish, updater.common.rid())
            binary.chmod(0o700)
            with patch.object(updater, "capabilities"):
                updater.enroll(demo.root, demo.data, demo.publish, "0.1.0")
            fixtures.append(demo)
        morning, evening = fixtures
        evening.execute(evening.fiscal, "INSERT INTO fiscal_emulator_shift VALUES(NULL);")
        self.manifest.write_text(json.dumps({"registers": [
            {"name": name, "root": str(demo.root), "data": str(demo.data)}
            for name, demo in zip(("Emulator-A", "Emulator-B"), fixtures)
        ]}))
        files = [file for demo in fixtures for file in
                 (demo.root / "active.json", demo.fiscal, demo.stock)]
        originals = [file.read_bytes() for file in files]
        configs = readiness.read_config(self.manifest)
        result = {name: readiness.check_one(root, data) for name, root, data in configs}
        self.assertEqual(result["Emulator-A"], {"status": "ready_at_check", "version": "0.1.0", "storage": "plain"})
        self.assertEqual(result["Emulator-B"], {"status": "blocked", "reason": "shift_open"})
        self.assertEqual(readiness.check_one(morning.root, evening.data), {"status": "unknown"})
        self.assertEqual([file.read_bytes() for file in files], originals)
        self.assertFalse(any((demo.data / updater.LEASE).exists() for demo in fixtures))
        with updater.lease(morning.data):
            self.assertEqual(readiness.check_one(morning.root, morning.data),
                             {"status": "blocked", "reason": "register_busy"})

    def test_rollout_checks_package_in_order_and_stops_without_installing(self):
        def new_register(version):
            demo = test_register_update.RegisterReleaseTests()
            demo.setUp()
            self.addCleanup(demo.doCleanups)
            for path in (demo.root, demo.data):
                path.chmod(0o700)
            exe = updater.binary(demo.publish, updater.common.rid())
            exe.write_bytes(b"#!/bin/sh\nprintf '%s\\n' '" + updater.CAPABILITY + b"'\n")
            exe.chmod(0o700)
            updater.enroll(demo.root, demo.data, demo.publish, version)
            return demo

        first, incompatible, last = (new_register(version) for version in ("0.1.0", "0.0.9", "0.1.0"))
        path = self.directory / "next.zip"
        digest = updater.pack(first.publish, path, "0.1.1", "0.1.0")["sha256"]
        demos = (first, incompatible, last)
        tracked = tuple(file for demo in demos for file in
                        (demo.root / "active.json", demo.fiscal, demo.stock))
        snapshots = [file.read_bytes() for file in tracked]
        directories = [folder for demo in demos for folder in (demo.root / "releases", demo.data)]
        layouts = [{file.name for file in folder.iterdir()} for folder in directories]
        registers = [(name, demo.root, demo.data) for name, demo in zip(("first", "stop", "last"), demos)]
        package = readiness.validate_package(path, digest, registers)
        with patch.object(readiness, "check_one", wraps=readiness.check_one) as check:
            started = readiness.rollout_plan(registers, package, digest)
        self.assertEqual([attempt.args[0] for attempt in check.call_args_list], [first.root, incompatible.root])
        self.assertEqual(started["stopped_at"], "stop")
        self.assertEqual(started["registers"], [
            {"name": "first", "status": "candidate_checked", "version": "0.1.0",
             "candidate_version": "0.1.1", "storage": "plain"},
            {"name": "stop", "status": "blocked", "reason": "package_predecessor"},
            {"name": "last", "status": "not_checked_after_stop"},
        ])
        self.assertTrue(started["recheck_before_install"])
        self.assertIsNone(readiness.rollout_plan(registers[::2], package, digest)["stopped_at"])
        self.assertEqual(readiness.rollout_plan(registers, package, "0" * 64)["stopped_at"], "first")
        self.assertEqual([file.read_bytes() for file in tracked], snapshots)
        self.assertEqual([{file.name for file in folder.iterdir()} for folder in directories], layouts)

    def test_rejects_package_with_symlink_or_inside_enrollment(self):
        private = self.directory / "private"
        private.mkdir(mode=0o700)
        package = private / "inside.zip"
        package.touch()
        linked = self.directory / "link.zip"
        linked.symlink_to(package)
        for path in [linked, package, private]:
            with self.subTest(path=path), self.assertRaisesRegex(ValueError, "regular package"):
                readiness.validate_package(path, "a" * 64, [("lab", private, private / "data")])

    def test_rejects_repeated_and_nested_paths(self):
        a, b = [self.directory / part for part in ("a", "b")]
        for path in (a, b):
            path.mkdir(mode=0o700)
        inside = a / "nested"
        inside.mkdir(mode=0o700)
        for data in (inside, a):
            with self.subTest(data=data):
                self.manifest.write_text(json.dumps({"registers": [{"name": "a", "root": str(a), "data": str(data)}]}))
                with self.assertRaisesRegex(ValueError, "distinct and non-nested"):
                    readiness.read_config(self.manifest)
        self.manifest.write_text('{"registers":[],"registers":[]}')
        with self.assertRaisesRegex(ValueError, "Duplicate"):
            readiness.read_config(self.manifest)

    def test_invalid_or_unexpected_output_is_not_ready(self):
        for result in ('{"shift_open":false,"pending":true}', '{"shift_open":false,"pending":0,"schemas":{"stock":999}}'):
            with self.subTest(result=result), patch.object(readiness, "active_release", return_value={"version": "0.1.0"}), \
                 patch.object(readiness.sp, "run", return_value=readiness.sp.CompletedProcess([], 0, result, "")):
                self.assertEqual(readiness.check_one(Path("/local/root"), Path("/local/data")),
                                 {"status": "unknown"})

    def test_does_not_authorize_after_release_changes_or_storage_disagrees(self):
        path = Path("/local/example")
        old = {"current": {"version": "0.1.0", "id": "a" * 32}, "storage": "sqlcipher"}
        new = {"current": {"version": "0.1.1", "id": "b" * 32}, "storage": "sqlcipher"}

        def expected_result(storage):
            return readiness.sp.CompletedProcess([], 0, json.dumps({
                "shift_open": False, "pending": 0, "schemas": updater.SCHEMA, "storage": storage,
                "generation": "a" * 32, "version": "0.1.0"
            }), "")

        with patch.object(readiness, "active_release", side_effect=[old, new]), \
             patch.object(readiness.sp, "run", return_value=expected_result("sqlcipher")):
            self.assertEqual(readiness.check_one(path / "root", path / "data"),
                             {"status": "changed_during_check"})
        with patch.object(readiness, "active_release", return_value=old), \
             patch.object(readiness.sp, "run", return_value=expected_result("plain")):
            self.assertEqual(readiness.check_one(path / "root", path / "data"), {"status": "unknown"})
