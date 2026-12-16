import json
from pathlib import Path
import subprocess as sp
import sys
import tempfile
import unittest

import retail_watch as watch


def healthy():
    return {"alerts": [], "metrics": {"server_tcp_up": 1}}


def unhealthy():
    return {"alerts": ["disk"], "metrics": {"server_tcp_up": 1}}


def inaccessible():
    raise sp.CalledProcessError(1, ["psql"])


class WatchTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        self.state = self.root / "alert_state.json"
        self.prom = self.root / "retail.prom"
        self.events = []

    def step(self, probe):
        return watch.observe(self.state, self.prom, probe, self.events.append, lambda: 1700000000)

    def test_transitions_across_invocations(self):
        self.assertEqual(self.step(healthy), set())
        self.step(unhealthy)
        self.step(unhealthy)
        self.step(healthy)
        self.assertEqual([(event["event"], event["alert"]) for event in map(json.loads, self.events)],
                         [("opened", "disk"), ("cleared", "disk")])
        self.assertIn("retail_watch_alerts_active 0", self.prom.read_text())

    def test_failed_probe_is_not_a_recovery(self):
        self.step(unhealthy)
        self.assertEqual(self.step(inaccessible), {"disk", "probe_unavailable"})
        self.assertNotIn("retail_server_tcp_up", self.prom.read_text())
        self.assertIn("retail_watch_probe_up 0", self.prom.read_text())
        self.step(healthy)
        self.assertEqual([(e["event"], e["alert"]) for e in map(json.loads, self.events)],
                         [("opened", "disk"), ("opened", "probe_unavailable"),
                          ("cleared", "disk"), ("cleared", "probe_unavailable")])

    def test_lock(self):
        with watch.singleton(self.state):
            with self.assertRaises(ValueError):
                with watch.singleton(self.state):
                    self.fail("Concurrent monitor acquired lock")

    def test_bad_args_never_write_state(self):
        cmd = [sys.executable, watch.__file__, "source", str(self.root),
               "--checks", "0", "--state", str(self.state)]
        self.assertEqual(sp.run(cmd, capture_output=True).returncode, 1)
        self.assertFalse(self.state.exists())
