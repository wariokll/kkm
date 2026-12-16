import os
from pathlib import Path
import subprocess as sp
import tempfile
import unittest

import retail_wal


class WalTests(unittest.TestCase):
    def test_allowed_postgres_segments(self):
        for name in ("000000010000000000000008", "00000002.history", "000000010000000000000008.00000028.backup"):
            self.assertEqual(retail_wal.entry(Path("/archive"), name), Path("/archive") / name)
        for name in ("../escape", "/abs", "000000020000000000000001.partial", "x", "00000002.HISTORY"):
            with self.assertRaises(ValueError):
                retail_wal.entry(Path("/archive"), name)

    @unittest.skipUnless(os.getenv("RETAIL_OPS_INTEGRATION") == "1", "requires age")
    def test_archive_replay_retry_and_conflict(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            age_key = root / "identity"
            sp.run(["age-keygen", "-o", str(age_key)], check=True, stderr=sp.DEVNULL)
            recipient = sp.check_output(["age-keygen", "-y", str(age_key)], text=True).strip()
            archive = root / "arc"
            archive.mkdir()
            source = root / "source"
            source.write_bytes(b"fixture")
            name = "000000010000000000000008"
            retail_wal.archive(archive, name, source, recipient)
            content = (archive / name / "wal.age").read_bytes()
            retail_wal.archive(archive, name, source, recipient)
            self.assertEqual((archive / name / "wal.age").read_bytes(), content)
            target = root / "restored"
            self.assertFalse(retail_wal.restore(archive, "00000002.history", target, age_key))
            self.assertFalse(target.exists())
            self.assertTrue(retail_wal.restore(archive, name, target, age_key))
            self.assertEqual(target.read_bytes(), b"fixture")
            source.write_bytes(b"new")
            with self.assertRaises(ValueError):
                retail_wal.archive(archive, name, source, recipient)
            (archive / name / "wal.age").write_bytes(content[:-1])
            with self.assertRaises(ValueError):
                retail_wal.restore(archive, name, target, age_key)
            self.assertEqual(target.read_bytes(), b"fixture")
