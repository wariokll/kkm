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
