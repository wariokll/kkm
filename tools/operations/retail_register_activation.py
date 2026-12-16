"""Internal compare-and-switch for preflighted disposable Linux emulators.

Not a CLI or a readiness check. The trusted lab coordinator must validate the
current and approved candidate under the same lease before calling this module.
This layer does not run either binary, open SQLite, or provide a sandbox.
"""
from dataclasses import dataclass
import datetime as dt
import hashlib
import json
import os
from pathlib import Path
import stat
import sys
import tempfile

import retail_register_update as updater

LIMIT = 65536


def reject(reason):
    raise ValueError(reason)


def json_bytes(value):
    return json.dumps(value, sort_keys=True, separators=(",", ":"), allow_nan=False).encode("ascii") + b"\n"


def strict_json(data):
    def pairs(items):
        result = {}
        for key, value in items:
            if key in result:
                reject("Duplicate activation metadata fields")
            result[key] = value
        return result

    result = json.loads(data, object_pairs_hook=pairs)
    if not isinstance(result, dict):
        reject("Invalid activation metadata")
    return result


def sha(data):
    return hashlib.sha256(data).hexdigest()


def stamp(value):
    return (value.st_dev, value.st_ino, value.st_size, value.st_mtime_ns, value.st_ctime_ns)


def identity(value):
    return (value.st_dev, value.st_ino)


def private_directory(path):
    if not path.is_absolute() or path.resolve(strict=True) != path:
        reject("Activation requires canonical local directory paths")
    value = path.lstat()
    if not stat.S_ISDIR(value.st_mode) or value.st_uid != os.geteuid() or value.st_mode & 0o077:
        reject("Activation requires private fixture directories")
    return identity(value)


def read_file(path, digest=False, private=True, sync=False, limit=None):
    flags = os.O_RDONLY | os.O_NONBLOCK | os.O_NOFOLLOW
    with os.fdopen(os.open(path, flags), "rb") as file:
        before = os.fstat(file.fileno())
        forbidden = 0o077 if private else 0o022
        if not stat.S_ISREG(before.st_mode) or before.st_uid != os.geteuid() or before.st_nlink != 1 \
                or before.st_mode & forbidden:
            reject("Activation encountered an unsafe file")
        if limit is not None and before.st_size > limit:
            reject("Activation file exceeds the size limit")
        if digest:
            size = 0
            checksum = hashlib.sha256()
            for chunk in iter(lambda: file.read(1024 * 1024), b""):
                size += len(chunk)
                if limit is not None and size > limit:
                    reject("Activation file exceeds the size limit")
                checksum.update(chunk)
            contents = checksum.hexdigest()
        else:
            contents = file.read(LIMIT + 1)
            if len(contents) > LIMIT:
                reject("Activation metadata exceeds the size limit")
        if stamp(before) != stamp(os.fstat(file.fileno())) or stamp(before) != stamp(path.lstat()):
            reject("Activation file changed during inspection")
        if sync:
            os.fsync(file.fileno())
    return before, contents


def sync_directory(path):
    fd = os.open(path, os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW)
    try:
        os.fsync(fd)
    finally:
        os.close(fd)


def tree_digest(directory, sync=False):
    """Fingerprint every regular file and directory by relative path, mode and bytes."""
    if directory.resolve(strict=True) != directory:
        reject("Activation release directory is not canonical")
    checksum = hashlib.sha256()
    device = directory.lstat().st_dev

    def visit(path):
        value = path.lstat()
        if value.st_uid != os.geteuid() or value.st_dev != device or value.st_mode & 0o022:
            reject("Activation release tree crosses an unsafe path")
        label = "." if path == directory else path.relative_to(directory).as_posix()
        if stat.S_ISDIR(value.st_mode):
            checksum.update(json_bytes([label, "dir", stat.S_IMODE(value.st_mode)]))
            for child in sorted(path.iterdir(), key=lambda entry: entry.name):
                visit(child)
            if sync:
                sync_directory(path)
        elif stat.S_ISREG(value.st_mode):
            before, digest = read_file(path, digest=True, private=False, sync=sync)
            if stamp(value) != stamp(before):
                reject("Activation release file changed during inspection")
            checksum.update(json_bytes([label, "file", stat.S_IMODE(value.st_mode), value.st_size, digest]))
        else:
            reject("Activation release tree contains a link or special file")
        if stamp(path.lstat()) != stamp(value):
            reject("Activation release tree changed during inspection")

    visit(directory)
    return checksum.hexdigest()


@dataclass(frozen=True)
class Snapshot:
    directories: tuple
    pointer: str
    token: tuple
    previous_tree: str
    databases: tuple


@dataclass(frozen=True)
class Approval:
    expected: Snapshot
    approval_sha256: str
    package_sha256: str
    tree_sha256: str
    version: str
    generation: str
    start: dt.datetime
    through: dt.datetime


def fixture_identity(lab, root, data, lease):
    if not sys.platform.startswith("linux") or os.geteuid() == 0:
        reject("Activation only supports a non-root Linux lab")
    if lab != root.parent or lab != data.parent or root == data:
        reject("Activation requires separate fixture subdirectories in one private lab")
    paths = (lab, root, data, root / "releases")
    ids = tuple(private_directory(p) for p in paths)
    if len(set(ids)) != len(ids) or len({ident[0] for ident in ids}) != 1:
        reject("Activation fixture directories collide or are on different filesystems")
    updater.check_directory(data)
    _, value = read_file(data / updater.LEASE)
    if not updater.common.GENERATION.fullmatch(lease["token"]) or value != (lease["token"] + "\n").encode("ascii"):
        reject("Activation requires the caller's existing maintenance lease")
    return ids


def active_state(root, data):
    value, payload = read_file(root / "active.json")
    state = strict_json(payload)
    read_file(data / updater.MARKER)
    if type(state.get("format")) is not int or updater.read_enrolled(root, data) != state:
        reject("Activation enrollment changed during inspection")
    if stamp(value) != stamp((root / "active.json").lstat()):
        reject("Activation pointer changed during inspection")
    updater.verify_mode(state)
    return state, stamp(value)


def databases(data):
    before = updater.database_signature(data)
    result = tuple(None if expected is None else read_file(data / name, digest=True)
                   for name, expected in zip((updater.STOCK, updater.FISCAL, updater.TERMINAL), before))
    if updater.database_signature(data) != before or any(
            result[i] is not None and stamp(result[i][0]) != value for i, value in enumerate(before)):
        reject("Activation database changed during inspection")
    return tuple(None if value is None else (before[i], value[1]) for i, value in enumerate(result))


def snapshot_locked(lab, root, data, lease):
    """Capture immutable comparison inputs under the caller's existing lease."""
    ids = fixture_identity(lab, root, data, lease)
    state, token = active_state(root, data)
    old = updater.release(root, state["current"])
    return Snapshot(ids, json_bytes(state).decode("ascii"), token, tree_digest(old), databases(data))


def validate_approval(approval):
    if not all(updater.common.DIGEST.fullmatch(value) for value in
               (approval.approval_sha256, approval.package_sha256, approval.tree_sha256)):
        reject("Activation requires approved exact digests")
    if not updater.common.GENERATION.fullmatch(approval.generation):
        reject("Activation requires a preassigned generation")
    before = strict_json(approval.expected.pointer.encode("ascii"))
    if (approval.generation in {p["id"] for p in (before["current"], before["previous"]) if p is not None}
            or updater.common.version(approval.version) <= updater.common.version(before["current"]["version"])):
        reject("Activation target is not a newer distinct generation")
    target = {"id": approval.generation, "version": approval.version}
    return before, {**before, "current": target, "previous": before["current"]}


def receipt_record(approval, after, phase, pointer):
    # Never include paths or secret material beyond the hash of the bound input.
    expected = approval.expected
    baseline = sha(json_bytes([expected.directories, expected.pointer, expected.token,
                                expected.previous_tree, expected.databases]))
    return {"version": 1, "phase": phase, "approval_sha256": approval.approval_sha256,
            "package_sha256": approval.package_sha256, "tree_sha256": approval.tree_sha256,
            "baseline_sha256": baseline, "target_sha256": sha(json_bytes(after)), "pointer": list(pointer),
            "start_utc": approval.start.astimezone(dt.timezone.utc).isoformat(),
            "through_utc": approval.through.astimezone(dt.timezone.utc).isoformat()}


def read_receipt(path, approval, after):
    try:
        _, payload = read_file(path)
    except FileNotFoundError:
        return None
    record = strict_json(payload)
    phase, token = record.get("phase"), record.get("pointer")
    length = {"prepared": 2, "committed": 5}.get(phase) if isinstance(phase, str) else None
    if not length or not isinstance(token, list) or len(token) != length \
            or any(type(value) is not int or value < 0 for value in token) \
            or json_bytes(record) != json_bytes(receipt_record(approval, after, phase, token)):
        reject("Activation receipt does not match the approved transition")
    return record


def check_sources(lab, root, data, lease, expected, before):
    if fixture_identity(lab, root, data, lease) != expected.directories:
        reject("Activation fixture identity changed")
    if tree_digest(updater.release(root, before["current"])) != expected.previous_tree \
            or databases(data) != expected.databases:
        reject("Activation fixture content changed")
    return active_state(root, data)


def stage_archive(lab, root, approval, before, package, target):
    if package is None:
        reject("Activation requires the original approved archive")
    if package.parent != lab or package.resolve(strict=True) != package:
        reject("Activation archive must be a canonical fixture file")
    # Verified ZIP parsing below uses one nofollow fd and the exact hashed private
    # bytes; the lab anchor is private, not an attacker-writable package drop.
    initial, checksum = read_file(package, digest=True, limit=updater.LIMIT)
    if checksum != approval.package_sha256:
        reject("Activation archive checksum mismatch")
    with tempfile.TemporaryDirectory(prefix=".activation-", dir=root / "releases") as work:
        staged = Path(work)
        manifest = updater.extract(package, approval.package_sha256, staged)
        if stamp(package.lstat()) != stamp(initial):
            reject("Activation archive identity changed during inspection")
        if manifest["version"] != approval.version or manifest["previous"] != before["current"]["version"]:
            reject("Activation archive has the wrong version or predecessor")
        if tree_digest(staged, sync=True) != approval.tree_sha256:
            reject("Activation archive tree does not match approval")
        if target.exists() or target.is_symlink():
            reject("Activation target already exists without an exact receipt")
        staged.rename(target)
        sync_directory(root / "releases")


def activate_locked(lab, root, data, lease, approval, package=None):
    """Complete one exact transition or refuse; does not launch a release or roll it back.

    An existing prepared receipt can be reconciled without the ZIP, but only
    with the previously fsynced, byte-matching target tree and pointer inode.
    Unknown or incomplete state is deliberately left for manual reconciliation.
    """
    before, after = validate_approval(approval)
    updater.window(approval.start, approval.through)
    expected = approval.expected
    active = root / "active.json"
    target = root / "releases" / approval.generation
    journal = root / (".activation-" + approval.generation + ".receipt")
    next_pointer = root / (".activation-" + approval.generation + ".next")
    state, token = check_sources(lab, root, data, lease, expected, before)
    receipt = read_receipt(journal, approval, after)
    if receipt is None:
        if state != before or token != expected.token or next_pointer.exists() or next_pointer.is_symlink() \
                or target.exists() or target.is_symlink():
            reject("Unexpected activation state without a matching receipt")
        stage_archive(lab, root, approval, before, package, target)
        fd = os.open(next_pointer, os.O_WRONLY | os.O_CREAT | os.O_EXCL | os.O_NOFOLLOW, 0o600)
        with os.fdopen(fd, "wb") as file:
            file.write(json_bytes(after))
            file.flush()
            os.fsync(file.fileno())
            next_token = identity(os.fstat(file.fileno()))
        sync_directory(root)
        receipt = receipt_record(approval, after, "prepared", next_token)
        updater.common.write(journal, receipt)

    if tree_digest(target, sync=True) != approval.tree_sha256:
        reject("Activation target tree changed")
    state, token = check_sources(lab, root, data, lease, expected, before)
    pointer = tuple(receipt["pointer"])
    updater.window(approval.start, approval.through)
    if receipt["phase"] == "committed":
        if state != after or token != pointer or next_pointer.exists() or next_pointer.is_symlink():
            reject("Committed activation no longer matches the register")
        return "already_applied"

    if state == before and token == expected.token:
        # If resuming after the prepared write itself reported an fsync error,
        # make its data and the directory entries durable before the replace.
        read_file(journal, sync=True)
        value, contents = read_file(next_pointer, sync=True)
        if identity(value) != pointer or contents != json_bytes(after):
            reject("Prepared activation pointer changed")
        sync_directory(root)
        updater.window(approval.start, approval.through)
        next_pointer.replace(active)
        sync_directory(root)
        outcome = "activated"
    elif state == after and token[:2] == pointer and not (next_pointer.exists() or next_pointer.is_symlink()):
        # A previous invocation replaced active.json but did not confirm durability.
        value, contents = read_file(active, sync=True)
        if stamp(value) != token or contents != json_bytes(after):
            reject("Installed activation pointer does not match the prepared bytes")
        sync_directory(root)
        outcome = "recovered"
    else:
        reject("Prepared activation does not match the register")
    state, token = check_sources(lab, root, data, lease, expected, before)
    if state != after or token[:2] != pointer:
        reject("Activation pointer changed before confirmation")
    updater.common.write(journal, receipt_record(approval, after, "committed", token))
    return outcome
