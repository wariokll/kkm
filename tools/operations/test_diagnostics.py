import datetime as dt
import json
import os
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch
import zipfile

import retail_diagnostics as diag


class DiagnosticsTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        self.status = self.root / "private-fiscal.json"

    def test_extract_and_sanitize(self):
        self.status.write_text(json.dumps({
            "DeviceId": "DO-NOT-INCLUDE", "Attention": "PRIVATE-DRIVER-MESSAGE",
            "OpenShift": {"Shift": {"Login": "PRIVATE-CASHIER"}, "ClosesBy": "2030-01-02T03:04:05+00:00"},
            "Storage": {"Validity": 0, "Capacity": 2, "HasExpiration": True, "HasDocumentsRemaining": True}
        }))
        now = dt.datetime(2030, 1, 2, 3, 0, tzinfo=dt.timezone.utc)
        os.utime(self.status, (now.timestamp(), now.timestamp()))
        result = diag.fiscal(self.status, now, 90)
        self.assertEqual((result["shift_seconds_remaining"], result["shift_limit"], result["fiscal_capacity_limit"]),
                         (245, 1, 2))
        bundle = self.root / "out.zip"
        diag.save_bundle(bundle, {"metrics": result, "alerts": ["shift_limit"]})
        with zipfile.ZipFile(bundle) as out:
            self.assertEqual(set(out.namelist()), {"diagnostics.json", "README.txt", "retail.prom"})
            for item in out.infolist():
                body = out.read(item)
                self.assertNotIn(b"PRIVATE", body)
                self.assertNotIn(b"DO-NOT", body)
        with self.assertRaises(FileExistsError):
            diag.save_bundle(bundle, {"metrics": result, "alerts": []})

    def test_stale_status(self):
        self.status.write_text("invalid")
        os.utime(self.status, (100, 100))
        self.assertEqual(diag.fiscal(self.status, dt.datetime.now(dt.timezone.utc), 90),
                         {"fiscal_snapshot_stale": 1})

    @patch("retail_diagnostics.retail_ops.health")
    @patch("retail_diagnostics.recent")
    def test_warning(self, recent, health):
        recent.return_value = {"eligible_queue_age_s": 400, "integration_failures_15m": 4}
        health.return_value = {"schema": 38, "tcp": True, "free_mib": 1000, "pending": 1, "review": 0,
                               "audit_head_ok": True, "alerts": []}
        data = diag.collect("demo", self.root, 5080, 30, 100, 300, 3, self.status)
        self.assertEqual(set(data["alerts"]), {"gis_queue_stale", "gis_failure_rate", "fiscal_snapshot_invalid"})
        self.assertIn("retail_integration_failures_15m 4", diag.prometheus(data))
