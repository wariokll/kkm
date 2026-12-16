"""Verify one trusted age-encrypted backup in a freshly initialized local PostgreSQL 17."""
import argparse
from contextlib import contextmanager, closing
import datetime as dt
import fcntl
import hashlib
import hmac
import json
import os
from pathlib import Path
import re
import secrets
import signal
import shutil
import socket
import stat
import subprocess as sp
import sys
import tempfile
import time

from retail_ops import SUMMARY

TLS_NAME = "retail-drill.invalid"
ADMIN = "drill_bootstrap"
ROLE = "drill_reader"
DATABASE = "drill_archive"
PG_TOOLS = ("initdb", "postgres", "psql", "pg_restore")


class DrillError(RuntimeError):
    pass


@contextmanager
def regular(path, private=False):
    # Reject symlinks, pipes, devices and unsafe key permissions before reading.
    fd = os.open(path, os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK | os.O_CLOEXEC)
    with os.fdopen(fd, "rb") as file:
        mode = os.fstat(fd)
        if not stat.S_ISREG(mode.st_mode):
            raise DrillError("Inputs must be regular files")
        if private and (mode.st_uid != os.geteuid() or mode.st_mode & 0o077):
            raise DrillError("The age key must be owned by this user with no group/other access")
        yield file


@contextmanager
def secret_fd(label, value):
    fd = os.memfd_create(label, os.MFD_CLOEXEC | os.MFD_ALLOW_SEALING)
    try:
        os.fchmod(fd, 0o600)
        with os.fdopen(os.dup(fd), "wb") as file:
            file.write(value)
        os.lseek(fd, 0, os.SEEK_SET)
        # Linux UAPI constants: some Python distributions omit the names.
        fcntl.fcntl(fd, getattr(fcntl, "F_ADD_SEALS", 1033), 0x000F)
        yield fd
    finally:
        os.close(fd)


def descriptor(fd):
    return f"/proc/self/fd/{fd}"


def key_bytes(path):
    with regular(path, private=True) as file:
        raw = file.read(32769)
    lines = [line.strip() for line in raw.splitlines() if line.strip() and not line.startswith(b"#")]
    if len(raw) > 32768 or len(lines) != 1 or not re.fullmatch(rb"AGE-SECRET-KEY-1[023456789ACDEFGHJKLMNPQRSTUVWXYZ]{58}", lines[0]):
        raise DrillError("Supply one native age X25519 identity, not a plugin or passphrase")
    return lines[0] + b"\n"


def stage_archive(source, staged, expected):
    if not re.fullmatch(r"[a-fA-F0-9]{64}", expected):
        raise DrillError("Supply a separately trusted SHA-256 digest")
    digest = hashlib.sha256()
    size = 0
    with regular(source) as file:
        for chunk in iter(lambda: file.read(1024 * 1024), b""):
            size += len(chunk)
            digest.update(chunk)
            staged.write(chunk)
    if not size or not hmac.compare_digest(digest.hexdigest(), expected.lower()):
        raise DrillError("Encrypted archive does not match the trusted SHA-256")
    staged.flush()
    staged.seek(0)


def tools(pg_bin):
    result = {}
    for name in (*PG_TOOLS, "age", "openssl"):
        command = str(pg_bin / name) if pg_bin and name in PG_TOOLS else shutil.which(name)
        if not command or not Path(command).is_file() or not os.access(command, os.X_OK):
            raise DrillError(f"Trusted executable not found: {name}")
        # Preserve invocation name, including distribution wrappers for pg tools.
        result[name] = os.path.abspath(command)
    return result


def base_environment(root):
    # Do not inherit any libpq options, ssh/agent settings, library preload,
    # credentials, proxy state, service files or dotfiles from the operator.
    return {"PATH": "/usr/bin:/bin", "HOME": str(root), "TMPDIR": str(root),
            "LANG": "C.UTF-8", "LC_ALL": "C.UTF-8", "TZ": "UTC"}


def unused_loopback_port():
    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as sock:
        sock.bind(("127.0.0.1", 0))
        return sock.getsockname()[1]


class Cluster:
    def __init__(self, root, commands):
        self.cluster = root / "pg"
        self.cert = root / "cert.pem"
        self.key = root / "tls.key"
        self.env = base_environment(root)
        self.commands = commands
        self.port = unused_loopback_port()
        self.process = None

    def plain(self, name, args, timeout, descriptors=()):
        return sp.run([self.commands[name], *args], env=self.env, cwd=self.cluster.parent,
                      stdin=sp.DEVNULL, stdout=sp.PIPE, stderr=sp.DEVNULL, timeout=timeout,
                      check=True, pass_fds=descriptors)

    def postgres_env(self, username, password_fd):
        return {**self.env, "PGHOST": TLS_NAME, "PGHOSTADDR": "127.0.0.1", "PGPORT": str(self.port),
                "PGUSER": username, "PGSSLMODE": "verify-full", "PGSSLROOTCERT": str(self.cert),
                "PGCHANNELBINDING": "require", "PGCONNECT_TIMEOUT": "3", "PGGSSENCMODE": "disable",
                "PGPASSFILE": descriptor(password_fd)}

    def sql(self, db, sql, role, pass_fd, *, stdin=False, timeout=15):
        command = [self.commands["psql"], "-XAtw", "-v", "ON_ERROR_STOP=1", "-d", db]
        if not stdin:
            command += ["-c", sql]
        return sp.check_output(command, input=sql.encode("utf-8") if stdin else b"",
                               env=self.postgres_env(role, pass_fd), cwd=self.cluster.parent,
                               stderr=sp.DEVNULL, timeout=timeout, pass_fds=(pass_fd,))

    def initialize(self, admin_password):
        major = self.plain("postgres", ["--version"], 5).stdout.decode("ascii", "replace")
        if not re.search(r"PostgreSQL\)? 17\.", major):
            raise DrillError("The disposable restore requires PostgreSQL 17")
        with secret_fd("drill-init-password", admin_password.encode("ascii") + b"\n") as fd:
            self.plain("initdb", ["-D", str(self.cluster), "-U", ADMIN, "--auth=scram-sha-256",
                                 "--pwfile=" + descriptor(fd), "--no-instructions", "--no-sync",
                                 "--locale=C", "--encoding=UTF8"], 90, (fd,))
        (self.cluster / "pg_hba.conf").write_text(
            "hostssl all all 127.0.0.1/32 scram-sha-256\n", encoding="ascii")
        self.plain("openssl", ["req", "-x509", "-newkey", "rsa:2048", "-nodes", "-sha256", "-days", "1",
                               "-subj", "/CN=" + TLS_NAME, "-addext", "subjectAltName=DNS:" + TLS_NAME,
                               "-keyout", str(self.key), "-out", str(self.cert)], 30)
        self.key.chmod(0o600)
        # No Unix socket fallback, wildcard listener, external DNS or service name.
        self.process = sp.Popen([self.commands["postgres"], "-D", str(self.cluster),
                                 "-h", "127.0.0.1", "-p", str(self.port), "-c", "unix_socket_directories=",
                                 "-c", "ssl=on", "-c", "ssl_cert_file=" + str(self.cert),
                                 "-c", "ssl_key_file=" + str(self.key), "-c", "shared_buffers=32MB",
                                 "-c", "max_connections=8", "-c", "jit=off"],
                                env=self.env, cwd=self.cluster.parent, stdin=sp.DEVNULL,
                                stdout=sp.DEVNULL, stderr=sp.DEVNULL, start_new_session=True)

    def password(self, role, text):
        return secret_fd("drill-client-password",
                         f"{TLS_NAME}:{self.port}:*:{role}:{text}\n".encode("ascii"))

    def await_verified_session(self, pass_fd):
        marker = f"{self.cluster.resolve()}|127.0.0.1|t".encode("utf-8")
        until = time.monotonic() + 30
        while time.monotonic() < until:
            if self.process.poll() is not None:
                break
            try:
                result = self.sql("postgres", "SELECT current_setting('data_directory'), host(inet_server_addr()), "
                                  "(SELECT ssl FROM pg_stat_ssl WHERE pid=pg_backend_pid())", ADMIN, pass_fd, timeout=5)
                if result.strip() != marker:
                    raise DrillError("Disposable PostgreSQL instance identity did not match")
                return
            except (sp.CalledProcessError, sp.TimeoutExpired):
                time.sleep(0.2)
        raise DrillError("Fresh loopback PostgreSQL did not become ready with pinned TLS")

    def create_target(self, admin_fd, role_password):
        # The password is random ASCII, not caller data. Pass over stdin only.
        sql = (f"CREATE ROLE {ROLE} LOGIN NOINHERIT NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION "
               f"NOBYPASSRLS PASSWORD '{role_password}';\n"
               f"CREATE DATABASE {DATABASE} OWNER {ROLE} TEMPLATE template0;\n")
        self.sql("postgres", sql, ADMIN, admin_fd, stdin=True)

    def stream_restore(self, encrypted, key_fd, pg_fd, timeout):
        producer = sp.Popen([self.commands["age"], "--decrypt", "--identity", descriptor(key_fd)],
                            env=self.env, cwd=self.cluster.parent, stdin=encrypted,
                            stdout=sp.PIPE, stderr=sp.DEVNULL, pass_fds=(key_fd,))
        consumer = None
        try:
            consumer = sp.Popen([self.commands["pg_restore"], "-w", "--single-transaction",
                                 "--exit-on-error", "--no-owner", "--no-privileges", "--no-tablespaces",
                                 "--no-security-labels", "--no-publications", "--no-subscriptions",
                                 "-d", DATABASE], env=self.postgres_env(ROLE, pg_fd), cwd=self.cluster.parent,
                                stdin=producer.stdout, stdout=sp.DEVNULL, stderr=sp.DEVNULL, pass_fds=(pg_fd,))
            producer.stdout.close()
            restored = consumer.wait(timeout=timeout)
            decrypted = producer.wait(timeout=10)
            if restored or decrypted:
                raise DrillError("Archive decryption or disposable restore failed")
        finally:
            producer.stdout.close()
            for process in (consumer, producer):
                if process is not None:
                    if process.poll() is None:
                        process.kill()
                    process.wait()

    def stop(self):
        if self.process is None or self.process.poll() is not None:
            return
        try:
            # SIGINT is PostgreSQL fast stop. Target only the child we created.
            self.process.send_signal(signal.SIGINT)
            self.process.wait(timeout=15)
        except (ProcessLookupError, sp.TimeoutExpired):
            if self.process.poll() is None:
                os.killpg(self.process.pid, signal.SIGKILL)
                self.process.wait(timeout=10)


def run(archive, digest, key, pg_bin, timeout):
    if sys.platform != "linux" or os.geteuid() == 0:
        raise DrillError("Run as a non-root Linux user with a trusted PostgreSQL toolchain")
    if not 10 <= timeout <= 7200:
        raise DrillError("Restore timeout must be 10–7200 seconds")
    commands = tools(pg_bin)
    start = time.monotonic()
    with tempfile.TemporaryDirectory(prefix="retail-drill-", dir="/tmp") as work, \
         tempfile.TemporaryFile(dir=work) as staged:
        # Keep only verified encrypted bytes on disk; opening a second copy of
        # the caller's file after hashing would permit time-of-check races.
        stage_archive(archive, staged, digest)
        with secret_fd("age-identity", key_bytes(key)) as identity:
            cluster = Cluster(Path(work), commands)
            admin = secrets.token_hex(32)
            role = secrets.token_hex(32)
            try:
                cluster.initialize(admin)
                with cluster.password(ADMIN, admin) as fd:
                    cluster.await_verified_session(fd)
                    cluster.create_target(fd, role)
                with cluster.password(ROLE, role) as fd:
                    cluster.stream_restore(staged, identity, fd, timeout)
                    data = json.loads(cluster.sql(DATABASE, SUMMARY, ROLE, fd, timeout=60))
                if not data["schema"] or data["audit_head_ok"] is not True:
                    raise DrillError("Restored ledger or audit head did not validate")
            finally:
                cluster.stop()
    # Report success only after the temporary cluster and staging file are gone.
    return {"status": "verified_and_removed", "sha256": digest.lower(), "summary": data,
            "elapsed_seconds": round(time.monotonic() - start, 3),
            "checked_utc": dt.datetime.now(dt.timezone.utc).isoformat()}


def interrupt(_number, _frame):
    # A repeated stop must not interrupt cleanup of our own child or directory.
    for sig in (signal.SIGINT, signal.SIGTERM, signal.SIGHUP):
        signal.signal(sig, signal.SIG_IGN)
    raise DrillError("Restore drill interrupted")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("archive", type=Path)
    parser.add_argument("sha256", help="from a trusted, separate backup receipt")
    parser.add_argument("--identity", type=Path, required=True)
    parser.add_argument("--pg-bin", type=Path, help="directory with trusted PostgreSQL 17 binaries")
    parser.add_argument("--timeout", type=int, default=1800, help="maximum duration of pg_restore in seconds")
    args = parser.parse_args()
    saved = {sig: signal.signal(sig, interrupt) for sig in (signal.SIGINT, signal.SIGTERM, signal.SIGHUP)}
    try:
        print(json.dumps(run(args.archive, args.sha256, args.identity, args.pg_bin, args.timeout), sort_keys=True))
    finally:
        for sig, previous in saved.items():
            signal.signal(sig, previous)


if __name__ == "__main__":
    try:
        main()
    except DrillError as error:
        print(json.dumps({"error": str(error)}), file=sys.stderr)
        sys.exit(1)
    except (OSError, sp.SubprocessError, ValueError, KeyError) as error:
        # Exceptions can include file paths, arguments or records from a dump.
        print(json.dumps({"error": type(error).__name__}), file=sys.stderr)
        sys.exit(1)
