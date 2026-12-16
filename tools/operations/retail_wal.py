"""Encrypted PostgreSQL WAL archive/restore hooks; not a base backup."""
import argparse
import json
import os
from pathlib import Path
import re
import subprocess as sp
import sys
import tempfile

from retail_ops import sha256

WAL_NAME = re.compile(r"(?:[0-9A-F]{24}(?:\.[0-9A-F]{8}\.backup)?|[0-9A-F]{8}\.history)")
HASH = re.compile(r"[a-f0-9]{64}")


def entry(root, name):
    if not WAL_NAME.fullmatch(name):
        raise ValueError("Invalid PostgreSQL WAL archive name")
    return root / name


def metadata(path):
    data = json.loads((path / "checksums.json").read_text(encoding="ascii"))
    if set(data) != {"wal", "ciphertext"} or any(not HASH.fullmatch(value) for value in data.values()):
        raise ValueError("Corrupt WAL archive metadata")
    return data


def sync_directory(path):
    if os.name == "posix":
        fd = os.open(path, os.O_RDONLY)
        try:
            os.fsync(fd)
        finally:
            os.close(fd)


def archive(root, name, wal, recipient):
    destination = entry(root, name)
    if not re.fullmatch(r"age1[a-z0-9]{58}", recipient):
        raise ValueError("Use the full age public key")
    with wal.open("rb") as source, tempfile.TemporaryDirectory(dir=root) as tmp:
        input_digest = sha256(source)
        staged = Path(tmp) / "entry"
        staged.mkdir(mode=0o700)
        with (staged / "wal.age").open("x+b") as output:
            sp.run(["age", "--encrypt", "--recipient", recipient], stdin=source, stdout=output,
                   stderr=sp.DEVNULL, check=True, timeout=300)
            output.flush()
            os.fsync(output.fileno())
            output.seek(0)
            cipher_digest = sha256(output)
        with (staged / "checksums.json").open("x", encoding="ascii") as output:
            json.dump({"wal": input_digest, "ciphertext": cipher_digest}, output)
            output.flush()
            os.fsync(output.fileno())
        sync_directory(staged)
        try:
            staged.rename(destination)
        except OSError:
            # PostgreSQL may retry a WAL archive request. Never overwrite a
            # published record; this also handles two archivers racing.
            if not destination.is_dir():
                raise
            data = metadata(destination)
            with (destination / "wal.age").open("rb") as existing:
                if data["wal"] != input_digest or data["ciphertext"] != sha256(existing):
                    raise ValueError("Existing archived WAL is different or corrupted")
        sync_directory(root)


def restore(root, name, wal, identity):
    path = entry(root, name)
    if not path.is_dir():
        return False  # Missing history/WAL files are normal during recovery probing.
    data = metadata(path)
    with (path / "wal.age").open("rb") as source, tempfile.TemporaryDirectory(dir=wal.parent) as tmp:
        if data["ciphertext"] != sha256(source):
            raise ValueError("Encrypted WAL checksum differs")
        plain = Path(tmp) / "wal"
        with plain.open("x+b") as target:
            plain.chmod(0o600)
            sp.run(["age", "--decrypt", "--identity", str(identity.resolve())], stdin=source, stdout=target,
                   stderr=sp.DEVNULL, check=True, timeout=300)
            target.flush()
            os.fsync(target.fileno())
            target.seek(0)
            if data["wal"] != sha256(target):
                raise ValueError("Restored WAL checksum differs")
        # Overwrite only PostgreSQL's requested scratch file, never the archive.
        plain.replace(wal)
        sync_directory(wal.parent)
        return True


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("command", choices=["archive", "restore"])
    parser.add_argument("root", type=Path)
    parser.add_argument("name")
    parser.add_argument("path", type=Path)
    parser.add_argument("credential", help="age public recipient for archive, private-key path for restore")
    args = parser.parse_args()
    if args.command == "archive":
        archive(args.root, args.name, args.path, args.credential)
        return 0
    return 0 if restore(args.root, args.name, args.path, Path(args.credential)) else 1


if __name__ == "__main__":
    try:
        # umask does not substitute for administrator-controlled permissions.
        os.umask(0o077)
        sys.exit(main())
    except (OSError, ValueError, TypeError, sp.SubprocessError) as error:
        print(type(error).__name__, file=sys.stderr)
        sys.exit(1)
