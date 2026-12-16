"""Release packers must never include recognised local databases or their journals."""

from contextlib import closing
import hashlib
import json
from pathlib import Path, PurePosixPath
import sqlite3
import tempfile
import unittest
from unittest.mock import patch
import zipfile

import retail_register_update as register
import retail_update as server


class ReleasePrivacyTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)

    def test_local_files_are_rejected_without_blocking_runtime_libraries(self):
        for name in (
            ".env", ".env.production", "server.env", "appsettings.Production.json",
            "identity.p12", "key.pk8", "data.db", "data.DB-WAL", "data.db-shm",
            "stock-cache.db-journal", "audit.sqlite3-WAL", "local.db3",
            "catalog.sqlite-shm", ".retail-managed", ".retail-release.lock",
        ):
            with self.subTest(name=name):
                self.assertTrue(server.forbidden(PurePosixPath("nested", name)))
        for name in ("Retail.Server.runtimeconfig.json", "SQLitePCLRaw.core.dll", "libsqlite3.so", "UiCatalog.axaml"):
            with self.subTest(name=name):
                self.assertFalse(server.forbidden(PurePosixPath("runtimes", name)))

    @patch("retail_register_update.capabilities")
    def test_real_wal_bytes_are_rejected_by_both_packers(self, _):
        # A committed row remains in the WAL while the connection is still open.
        source = self.root / "source.db"
        marker = "SYNTHETIC LOCAL STOCK ROW NOT FOR DISTRIBUTION"
        with closing(sqlite3.connect(source)) as sqlite:
            sqlite.execute("PRAGMA journal_mode=WAL")
            sqlite.execute("CREATE TABLE inventory(value TEXT)")
            sqlite.execute("INSERT INTO inventory VALUES (?)", (marker,))
            sqlite.commit()
            wal = source.with_name(source.name + "-wal").read_bytes()
        self.assertIn(marker.encode(), wal)
        for product in ("server", "register"):
            with self.subTest(product=product):
                publish = self.root / product
                publish.mkdir()
                executable = (server.executable(self.root, server.rid()) if product == "server"
                              else register.binary(publish, server.rid()))
                executable.write_bytes(b"synthetic release binary")
                (publish / "stock-cache.db-wal").write_bytes(wal)
                package = self.root / f"{product}.zip"
                with self.assertRaises(ValueError):
                    if product == "server":
                        server.build_package(publish, package, "0.1.1", 36, "0.1.0", 35)
                    else:
                        register.pack(publish, package, "0.1.1", "0.1.0")
                self.assertFalse(package.exists())

    def test_existing_packages_with_local_files_are_rejected_before_publication(self):
        rid = server.rid()
        for product, manifest in (
            ("server", {"version": "0.1.1", "previous_version": "0.1.0", "schema": 36,
                        "previous_schema": 35, "rid": rid}),
            ("register", {"product": "retail-register-emulator", "rid": rid, "schemas": register.SCHEMA,
                          "version": "0.1.1", "previous": "0.1.0"}),
        ):
            for name in ("stock-cache.db-wal", "stock-cache.db-shm", "stock-cache.db-journal", ".env"):
                with self.subTest(product=product, name=name):
                    package = self.root / f"{product}-{name}.zip"
                    target = self.root / f"{product}-{name}-unpacked"
                    if product == "register":
                        target.mkdir()
                    exe = (server.executable(target, rid) if product == "server"
                           else register.binary(target / "register", rid))
                    with zipfile.ZipFile(package, "w") as archive:
                        archive.writestr("release.json", json.dumps(manifest))
                        archive.writestr(exe.relative_to(target).as_posix(), b"synthetic release binary")
                        archive.writestr(f"{product}/{name}", b"disposable test fixture")
                    digest = hashlib.sha256(package.read_bytes()).hexdigest()
                    with self.assertRaises(ValueError):
                        if product == "server":
                            server.stage(package, digest, target, rid)
                        else:
                            register.extract(package, digest, target)
                    self.assertFalse((target / product / name).exists())
