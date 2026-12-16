import hashlib
import io
import os
from pathlib import Path
import shutil
import subprocess as sp
import tempfile
import unittest
from unittest.mock import patch

import retail_restore_drill as drill

SOURCE_SCHEMA = """
CREATE TABLE public.inventory_schema(version int);
INSERT INTO public.inventory_schema VALUES(36);
CREATE TABLE public.prototype_events(data text);
INSERT INTO public.prototype_events VALUES('not for diagnostic output');
CREATE TABLE public.inventory_movement(quantity_milli bigint);
INSERT INTO public.inventory_movement VALUES (-1234),(534);
CREATE TABLE public.audit_head(singleton bool, position bigint, hash bytea);
INSERT INTO public.audit_head VALUES(true,0,decode(repeat('00',32),'hex'));
CREATE TABLE public.audit_entry(position bigint, hash bytea);
CREATE TABLE public.integration_exchange(status int, reconcile_required bool);
INSERT INTO public.integration_exchange VALUES(1,false),(5,true);
"""


class RestoreDrillTests(unittest.TestCase):
    def setUp(self):
        work = tempfile.TemporaryDirectory()
        self.addCleanup(work.cleanup)
        self.root = Path(work.name)

    def test_digest_verified_before_any_cluster_or_key(self):
        encrypted = self.root / "backup.age"
        encrypted.write_bytes(b"fixture that is not the expected file")
        with patch("retail_restore_drill.tools", return_value={}), \
             patch("retail_restore_drill.Cluster") as cluster, \
             patch("retail_restore_drill.key_bytes") as key:
            with self.assertRaisesRegex(drill.DrillError, "SHA-256"):
                drill.run(encrypted, "0" * 64, self.root / "identity", None, 10)
            cluster.assert_not_called()
            key.assert_not_called()

    def test_staged_bytes_are_independent(self):
        encrypted = self.root / "backup.age"
        original = b"Issued trusted encrypted bytes"
        encrypted.write_bytes(original)
        output = io.BytesIO()
        drill.stage_archive(encrypted, output, hashlib.sha256(original).hexdigest())
        encrypted.write_bytes(b"More bytes changed")
        self.assertEqual(original, output.read())

    def test_credentials_and_dsn_controls_not_inherited(self):
        with patch.dict(os.environ, {"PGHOST": "external.invalid", "PGPORT": "13",
                                     "PGOPTIONS": "unsafe", "PGSSLMODE": "disable",
                                     "PGSERVICE": "wrong", "LD_PRELOAD": "/example",
                                     "GNUPGHOME": "/example/keys", "HOME": "/example/account"}):
            self.assertEqual(set(drill.base_environment(self.root)),
                             {"PATH", "HOME", "TMPDIR", "LANG", "LC_ALL", "TZ"})
            with patch("retail_restore_drill.unused_loopback_port", return_value=46201):
                cluster = drill.Cluster(self.root, {})
            local = cluster.postgres_env(drill.ROLE, 123)
            self.assertEqual(local["PGHOSTADDR"], "127.0.0.1")
            self.assertEqual(local["PGPORT"], "46201")
            self.assertEqual(local["PGSSLMODE"], "verify-full")
            self.assertEqual(local["PGCHANNELBINDING"], "require")
            self.assertTrue(local["PGSSLROOTCERT"].startswith(str(self.root)))
            self.assertNotIn("PGOPTIONS", local)
            self.assertNotIn("PGSERVICE", local)

    def test_reject_key_with_group_bits_or_plugin(self):
        path = self.root / "identity"
        key = b"AGE-SECRET-KEY-1" + b"Z" * 58 + b"\n"
        path.write_bytes(key)
        path.chmod(0o640)
        with self.assertRaisesRegex(drill.DrillError, "no group/other"):
            drill.key_bytes(path)
        path.chmod(0o600)
        self.assertEqual(drill.key_bytes(path), key)
        alias = self.root / "symlink"
        alias.symlink_to(path)
        with self.assertRaises(OSError):
            drill.key_bytes(alias)
        path.write_bytes(b"AGE-PLUGIN-1EXAMPLE\n")
        with self.assertRaisesRegex(drill.DrillError, "not a plugin"):
            drill.key_bytes(path)

    def test_key_descriptor_is_sealed(self):
        with drill.secret_fd("test-fixture", b"fixture") as fd:
            self.assertEqual(os.read(fd, 7), b"fixture")
            self.assertEqual(os.fstat(fd).st_mode & 0o777, 0o600)
            with self.assertRaises(PermissionError):
                os.write(fd, b"fail")
        with self.assertRaises(OSError):
            os.fstat(fd)

    @unittest.skipUnless(os.getenv("RETAIL_RESTORE_DRILL_INTEGRATION") == "1", "requires trusted PG17 tools and age")
    def test_encrypted_restore_reject_wrong_key_and_keep_source_untouched(self):
        commands = drill.tools(None)
        source_work = self.root / "source"
        source_work.mkdir(mode=0o700)
        source = drill.Cluster(source_work, commands)
        self.addCleanup(source.stop)
        admin, role = "fixture-admin-53-secret", "fixture-role-23-secret"
        source.initialize(admin)
        with source.password(drill.ADMIN, admin) as fd:
            source.await_verified_session(fd)
            source.create_target(fd, role)
        key = self.root / "identity"
        for identity in (key, self.root / "unrelated"):
            sp.run(["age-keygen", "-o", str(identity)], check=True, stdout=sp.DEVNULL, stderr=sp.DEVNULL)
        recipient = sp.check_output(["age-keygen", "-y", str(key)], text=True).strip()
        archived = self.root / "fixture.age"
        with source.password(drill.ROLE, role) as source_fd:
            source.sql(drill.DATABASE, SOURCE_SCHEMA, drill.ROLE, source_fd, stdin=True)
            with tempfile.TemporaryFile() as raw:
                sp.run([shutil.which("pg_dump"), "-Fc", "-w", "-d", drill.DATABASE],
                       env=source.postgres_env(drill.ROLE, source_fd), stdout=raw, check=True,
                       pass_fds=(source_fd,))
                raw.seek(0)
                with archived.open("xb") as encrypted:
                    sp.run([commands["age"], "--encrypt", "--recipient", recipient],
                           stdin=raw, stdout=encrypted, check=True)
            expected = hashlib.sha256(archived.read_bytes()).hexdigest()
            allocations = []
            real_temp = tempfile.TemporaryDirectory

            def track(*args, **kwargs):
                new = real_temp(*args, **kwargs)
                allocations.append(Path(new.name))
                return new

            inherited_pg = {k: v for k, v in source.postgres_env(drill.ROLE, source_fd).items()
                            if k.startswith("PG")}
            with patch.dict(os.environ, inherited_pg |
                            {"PGSERVICE": "must-not-use", "PGOPTIONS": "-c unknown_guc=1"}), \
                 patch("retail_restore_drill.tempfile.TemporaryDirectory", track):
                report = drill.run(archived, expected, key, None, 30)
                self.assertEqual(report["status"], "verified_and_removed")
                self.assertEqual(report["summary"]["stock_milli"], -700)
                self.assertEqual(report["summary"]["events"], 1)
                self.assertEqual(report["summary"]["review"], 1)
                self.assertNotIn("diagnostic output", str(report))
                self.assertFalse(allocations[-1].exists())

                with self.assertRaisesRegex(drill.DrillError, "decryption or disposable restore failed"):
                    drill.run(archived, expected, self.root / "unrelated", None, 30)
                self.assertFalse(allocations[-1].exists())

            self.assertEqual(source.sql(drill.DATABASE, "SELECT count(*) FROM prototype_events", drill.ROLE,
                                        source_fd).strip(), b"1")
            self.assertEqual(len(allocations), 2)
