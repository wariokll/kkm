#!/usr/bin/env python3
"""Exercise a fixed, synthetic three-register rollout; never run package code.

The only accepted target is the opaque ID returned by init. No existing
registers, external manifests, keys or package paths can be supplied.
"""
import argparse
from contextlib import ExitStack, closing, contextmanager
from dataclasses import asdict
import datetime as dt
import json
import os
from pathlib import Path
import shutil
import sqlite3
import sys
import tempfile
from unittest.mock import patch
import uuid
import zipfile

import retail_register_activation as activation
import retail_register_update as updater


NAMES = ("A", "B", "C")
OLD = "0.1.0"
NEW = "0.1.1"
OLD_BYTES = b"SYNTHETIC offline register; no executable code; v1\n"
NEW_BYTES = b"SYNTHETIC offline register; no executable code; v2\n"
SCOPE = "three_disposable_plain_sqlite_emulators_no_binary_execution"
ID = updater.common.GENERATION
HASH = updater.common.DIGEST


class Blocked(ValueError):
    """Fixed diagnostic safe for public lab output."""


class LostReply(Exception):
    pass


def fail(code):
    raise Blocked(code)


def require_runtime():
    if not sys.platform.startswith("linux") or os.geteuid() == 0:
        fail("non_root_linux_required")
    if any(key in os.environ for key in updater.CIPHER_ENV):
        fail("sqlcipher_not_a_lab_profile")
    if os.environ.get("RETAIL_KKT_DRIVER") not in (None, "emulator"):
        fail("not_an_emulator_driver")
    os.environ["RETAIL_KKT_DRIVER"] = "emulator"


def require_window(start, through):
    try:
        updater.window(start, through)
    except ValueError as error:
        if str(error) == "Outside maintenance window":
            fail("maintenance_window_closed")
        fail("invalid_maintenance_window")


def store_new(path, document):
    flags = os.O_WRONLY | os.O_CREAT | os.O_EXCL | os.O_NOFOLLOW
    with os.fdopen(os.open(path, flags, 0o600), "wb") as file:
        data = activation.json_bytes(document)
        file.write(data)
        file.flush()
        os.fchmod(file.fileno(), 0o400)
        os.fsync(file.fileno())
    activation.sync_directory(path.parent)
    return activation.sha(data)


def read_doc(path):
    _, data = activation.read_file(path)
    doc = activation.strict_json(data)
    if activation.json_bytes(doc) != data:
        fail("noncanonical_lab_metadata")
    return doc, activation.sha(data)


def lab_base(create=False):
    base = Path("/tmp") / f"retail-register-rollout-lab-{os.geteuid()}"
    if create:
        base.mkdir(mode=0o700, exist_ok=True)
    activation.private_directory(base)
    return base


def fixture_paths(lab, name):
    assert name in NAMES
    return lab / f"{name}-release", lab / f"{name}-data"


def create_databases(data):
    stock = f"""
        PRAGMA user_version={updater.SCHEMA["stock"]};
        CREATE TABLE cash_sale(receipt_id text, journal_sequence int, receipt blob, queue_created_at_utc_ms integer);
        CREATE TABLE cash_sale_fiscal(receipt_id text, confirmation blob);
        CREATE TABLE cash_egais_cancellation(receipt_id text, completed int);
        CREATE TABLE cash_marked_cancellation(receipt_id text, completed int);
        CREATE TABLE cash_egais_card_refund(status int);
        CREATE TABLE held_basket(status text);
    """ + "".join(f"CREATE TABLE {name}(id int);" for name in updater.PENDING)
    fiscal = """
        PRAGMA user_version=6;
        CREATE TABLE fiscal_emulator_device(singleton int);
        INSERT INTO fiscal_emulator_device VALUES(1);
        CREATE TABLE fiscal_emulator_shift(z_report blob);
        INSERT INTO fiscal_emulator_shift VALUES(X'77');
        CREATE TABLE fiscal_emulator_sale(receipt_id text);
    """
    terminal = "PRAGMA user_version=1; CREATE TABLE terminal_payment(receipt text, status int);"
    for filename, sql in ((updater.STOCK, stock), (updater.FISCAL, fiscal), (updater.TERMINAL, terminal)):
        path = data / filename
        with closing(sqlite3.connect(path)) as db:
            db.executescript("PRAGMA journal_mode=WAL;" + sql + "PRAGMA wal_checkpoint(TRUNCATE);")
        path.chmod(0o600)
    updater.verify_quiet(data)


def seed_member(lab, name):
    root, data = fixture_paths(lab, name)
    root.mkdir(mode=0o700)
    data.mkdir(mode=0o700)
    (root / "releases").mkdir(mode=0o700)
    initial = {"id": uuid.uuid4().hex, "version": OLD}
    generation = root / "releases" / initial["id"]
    generation.mkdir(mode=0o700)
    reg = generation / "register"
    reg.mkdir(mode=0o700)
    # This is deliberately neither a shell script nor an application payload.
    binary = updater.binary(reg, updater.common.rid())
    binary.write_bytes(OLD_BYTES)
    binary.chmod(0o600)
    create_databases(data)
    binding = uuid.uuid4().hex
    marker = data / updater.MARKER
    marker.write_text(updater.BINDING + binding + "\n", encoding="ascii")
    marker.chmod(0o600)
    updater.common.write(root / "active.json", {"format": 2, "binding": binding,
                                              "data_directory": str(data), "storage": "plain",
                                              "current": initial, "previous": None})
    return {"name": name, "binding": binding,
            "root": list(activation.private_directory(root)),
            "data": list(activation.private_directory(data)),
            "db_signatures": updater.database_signature(data),
            "db_sha256": activation.sha(activation.json_bytes(activation.databases(data)))}


def write_fixture_zip(package):
    release = {"product": "retail-register-emulator", "rid": updater.common.rid(),
               "schemas": updater.SCHEMA, "previous": OLD, "version": NEW}
    binary = updater.binary(Path("register"), release["rid"])
    with zipfile.ZipFile(package, "x", compression=zipfile.ZIP_DEFLATED) as archive:
        archive.writestr("release.json", activation.json_bytes(release))
        archive.writestr(binary.as_posix(), NEW_BYTES)
    package.chmod(0o600)


def initialize():
    require_runtime()
    base = lab_base(create=True)
    lab = base / uuid.uuid4().hex
    lab.mkdir(mode=0o700)
    try:
        registers = [seed_member(lab, name) for name in NAMES]
        package = lab / "candidate.zip"
        write_fixture_zip(package)
        _, digest = activation.read_file(package, digest=True, limit=updater.LIMIT)
        store_new(lab / "fixture.json", {"format": 1, "lab": lab.name,
                                        "identity": list(activation.private_directory(lab)),
                                        "package_sha256": digest, "registers": registers})
    except BaseException:
        # Only this invocation's new, private directory; never clean up a resumed lab.
        shutil.rmtree(lab)
        raise
    return {"lab": lab.name, "sha256": digest}


def open_lab(lab_id):
    require_runtime()
    if not ID.fullmatch(lab_id):
        fail("invalid_lab_id")
    lab = lab_base() / lab_id
    lab_inode = activation.private_directory(lab)
    doc, digest = read_doc(lab / "fixture.json")
    if set(doc) != {"format", "lab", "identity", "package_sha256", "registers"} or type(doc["format"]) is not int \
            or doc["format"] != 1 or doc["lab"] != lab_id or doc["identity"] != list(lab_inode) \
            or not isinstance(doc["package_sha256"], str) or not HASH.fullmatch(doc["package_sha256"]) \
            or not isinstance(doc["registers"], list) or len(doc["registers"]) != len(NAMES):
        fail("invalid_lab_identity")
    used = {lab_inode}
    bindings = set()
    for name, row in zip(NAMES, doc["registers"]):
        root, data = fixture_paths(lab, name)
        if not isinstance(row, dict) or set(row) != {"name", "binding", "root", "data", "db_signatures", "db_sha256"} \
                or row["name"] != name or not isinstance(row["binding"], str) or not ID.fullmatch(row["binding"]) \
                or row["binding"] in bindings:
            fail("duplicate_or_invalid_lab_member")
        bindings.add(row["binding"])
        for label, path in (("root", root), ("data", data)):
            inode = activation.private_directory(path)
            if row[label] != list(inode) or inode in used or inode[0] != lab_inode[0]:
                fail("duplicate_or_replaced_lab_directory")
            used.add(inode)
    return lab, doc, digest


@contextmanager
def all_leases(lab_id):
    lab, doc, digest = open_lab(lab_id)
    with ExitStack() as stack:
        locks = {}
        for name in NAMES:
            _, data = fixture_paths(lab, name)
            try:
                locks[name] = stack.enter_context(updater.lease(data))
            except ValueError as error:
                if str(error) == "Register is open or a maintenance lock needs manual reconciliation":
                    fail("member_busy_or_lock_requires_manual_reconciliation")
                raise
        # Verify the exact registry and pinned physical directories once the whole
        # group is held. Exiting only releases locks we acquired ourselves.
        if (lab, doc, digest) != open_lab(lab_id):
            fail("lab_identity_changed_during_lock")
        yield lab, doc, digest, locks


@contextmanager
def candidate_snapshot(lab, registry, digest):
    if not HASH.fullmatch(digest) or digest != registry["package_sha256"]:
        fail("package_digest_not_approved_for_lab")
    source = lab / "candidate.zip"
    initial, observed = activation.read_file(source, digest=True, limit=updater.LIMIT)
    if observed != digest:
        fail("package_checksum_changed")
    with updater.verified_package(source, digest, lab) as verified:
        if activation.stamp(source.lstat()) != activation.stamp(initial):
            fail("package_identity_changed")
        with tempfile.NamedTemporaryFile(prefix=".approved-", suffix=".zip", dir=lab) as snapshot:
            shutil.copyfileobj(verified, snapshot)
            snapshot.flush()
            path = Path(snapshot.name)
            with tempfile.TemporaryDirectory(prefix=".preview-", dir=lab) as work:
                scratch = Path(work)
                item = updater.extract(path, digest, scratch)
                binary = updater.binary(scratch / "register", item["rid"])
                entries = {entry.relative_to(scratch).as_posix() for entry in scratch.rglob("*")}
                if item["version"] != NEW or item["previous"] != OLD or binary.read_bytes() != NEW_BYTES or \
                        entries != {"register", binary.relative_to(scratch).as_posix(), "release.json"}:
                    fail("package_is_not_the_synthetic_fixture")
                tree = activation.tree_digest(scratch)
            yield path, item, tree


def snapshot_member(lab, registry_row, lock):
    name = registry_row["name"]
    root, data = fixture_paths(lab, name)
    # Do not open a database handed in after init, even at the same path.
    if tuple(updater.database_signature(data)) != freeze(registry_row["db_signatures"]) or \
            activation.sha(activation.json_bytes(activation.databases(data))) != registry_row["db_sha256"]:
        fail("synthetic_fixture_database_changed")
    state, _ = updater.verify_current(root, data, lock)  # plain SQLite: never executes the binary
    if state["binding"] != registry_row["binding"] or state["storage"] != "plain":
        fail("member_binding_or_mode_changed")
    exe = updater.binary(updater.release(root, state["current"]), updater.common.rid())
    _, contents = activation.read_file(exe, private=False)
    if contents not in (OLD_BYTES, NEW_BYTES):
        fail("member_is_not_the_synthetic_fixture")
    return root, data, state


def prepare(lab_id, digest, start, through):
    require_window(start, through)
    with all_leases(lab_id) as (lab, registry, registry_digest, locks), \
            candidate_snapshot(lab, registry, digest) as (_, item, tree):
        rows = []
        for row in registry["registers"]:
            name = row["name"]
            root, data, state = snapshot_member(lab, row, locks[name])
            if state["current"]["version"] != item["previous"]:
                fail("member_predecessor_mismatch")
            rows.append({"name": name, "generation": uuid.uuid4().hex,
                         "snapshot": asdict(activation.snapshot_locked(lab, root, data, locks[name]))})
        document = {"format": 1, "lab": lab_id, "registry_sha256": registry_digest, "package_sha256": digest,
                    "tree_sha256": tree, "version": item["version"], "start": start.isoformat(),
                    "through": through.isoformat(), "registers": rows}
        require_window(start, through)
        token = store_new(lab / "approved-plan.json", document)
    return {"lab": lab_id, "plan_sha256": token, "registers": list(NAMES)}


def freeze(value):
    return tuple(map(freeze, value)) if isinstance(value, list) else value


def decode_member(doc, row, plan_digest, start, through):
    if not isinstance(row, dict) or set(row) != {"name", "generation", "snapshot"} or not isinstance(row["snapshot"], dict) \
            or set(row["snapshot"]) != {"directories", "pointer", "token", "previous_tree", "databases"}:
        fail("invalid_plan_member")
    snapshot = activation.Snapshot(**{k: freeze(v) for k, v in row["snapshot"].items()})
    return activation.Approval(snapshot, plan_digest, doc["package_sha256"], doc["tree_sha256"],
                               doc["version"], row["generation"], start, through)


def existing(path):
    return path.exists() or path.is_symlink()


def inspect_member(lab, row, lock, approval):
    """Read-only classification under the same lease subsequently given to apply."""
    root, data, _ = snapshot_member(lab, row, lock)
    before, after = activation.validate_approval(approval)
    state, token = activation.check_sources(lab, root, data, lock, approval.expected, before)
    target = root / "releases" / approval.generation
    journal = root / (".activation-" + approval.generation + ".receipt")
    next_pointer = root / (".activation-" + approval.generation + ".next")
    receipt = activation.read_receipt(journal, approval, after)
    if receipt is None:
        if state != before or token != approval.expected.token or existing(target) or existing(next_pointer):
            fail("unknown_member_state")
        return "pending"
    if activation.tree_digest(target) != approval.tree_sha256:
        fail("member_release_tree_changed")
    token_expected = tuple(receipt["pointer"])
    if receipt["phase"] == "committed":
        if state == after and token == token_expected and not existing(next_pointer):
            return "committed"
    elif state == before and token == approval.expected.token:
        value, raw = activation.read_file(next_pointer)
        if activation.identity(value) == token_expected and raw == activation.json_bytes(after):
            return "prepared"
    elif state == after and token[:2] == token_expected and not existing(next_pointer):
        value, raw = activation.read_file(root / "active.json")
        if activation.stamp(value) == token and raw == activation.json_bytes(after):
            return "prepared"
    fail("unknown_member_state")


def rollout(lab_id, expected_plan_digest, resume=False, simulate=False):
    if not HASH.fullmatch(expected_plan_digest):
        fail("invalid_plan_digest")
    report = {"lab": lab_id, "registers": {name: "not_attempted" for name in NAMES}}
    with all_leases(lab_id) as (lab, registry, registry_digest, locks):
        plan, digest = read_doc(lab / "approved-plan.json")
        if digest != expected_plan_digest or set(plan) != {"format", "lab", "registry_sha256", "package_sha256",
                                                             "tree_sha256", "version", "start", "through", "registers"} \
                or type(plan["format"]) is not int or plan["format"] != 1 or plan["lab"] != lab_id \
                or plan["registry_sha256"] != registry_digest or plan["version"] != NEW:
            fail("approved_plan_changed")
        start, through = dt.datetime.fromisoformat(plan["start"]), dt.datetime.fromisoformat(plan["through"])
        require_window(start, through)
        rows = plan["registers"]
        if not isinstance(rows, list) or len(rows) != len(NAMES) or \
                any(not isinstance(member, dict) or member.get("name") != label for member, label in zip(rows, NAMES)):
            fail("invalid_ordered_group")
        approvals = [decode_member(plan, row, digest, start, through) for row in rows]
        if len({item.generation for item in approvals}) != len(approvals):
            fail("duplicate_target_generation")
        with candidate_snapshot(lab, registry, plan["package_sha256"]) as (archive, _, tree):
            if tree != plan["tree_sha256"]:
                fail("approved_tree_changed")
            # Full preflight, including previously completed members, happens
            # while holding all the same nonblocking maintenance leases.
            states = [inspect_member(lab, row, locks[row["name"]], approved)
                      for row, approved in zip(registry["registers"], approvals)]
            ranks = {"committed": 0, "prepared": 1, "pending": 2}
            if states != sorted(states, key=ranks.get) or states.count("prepared") > 1:
                fail("nonsequential_receipt_state")
            if not resume and any(state != "pending" for state in states):
                fail("explicit_resume_required")
            require_window(start, through)
            for name, approved in zip(NAMES, approvals):
                root, data = fixture_paths(lab, name)
                original_write = updater.common.write

                def drop_commit_response(path, record):
                    if name == "B" and record["phase"] == "committed":
                        raise LostReply
                    return original_write(path, record)

                try:
                    require_window(start, through)
                    if simulate and name == "B":
                        with patch.object(updater.common, "write", side_effect=drop_commit_response):
                            result = activation.activate_locked(lab, root, data, locks[name], approved, archive)
                    else:
                        result = activation.activate_locked(lab, root, data, locks[name], approved, archive)
                except LostReply:
                    report["registers"][name] = "outcome_unconfirmed"
                    return 1, {**report, "status": "stopped", "reason": "synthetic_lost_reply", "stopped_at": name}
                except (ValueError, KeyError, TypeError, OSError, sqlite3.Error, zipfile.BadZipFile) as error:
                    report["registers"][name] = "blocked_or_unconfirmed"
                    reason = str(error) if isinstance(error, Blocked) else "activation_refused"
                    return 1, {**report, "status": "stopped", "reason": reason, "stopped_at": name}
                report["registers"][name] = result
    return 0, {**report, "status": "complete"}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    sub = parser.add_subparsers(dest="action", required=True)
    sub.add_parser("init")
    pre = sub.add_parser("prepare")
    pre.add_argument("lab")
    pre.add_argument("--sha256", required=True)
    pre.add_argument("--start", required=True, type=dt.datetime.fromisoformat)
    pre.add_argument("--through", required=True, type=dt.datetime.fromisoformat)
    for action in ("apply", "resume"):
        command = sub.add_parser(action)
        command.add_argument("lab")
        command.add_argument("--plan-sha256", required=True)
        if action == "apply":
            command.add_argument("--simulate-lost-reply", action="store_true")
    args = parser.parse_args()
    try:
        if args.action == "init":
            rc, report = 0, initialize()
        elif args.action == "prepare":
            rc, report = 0, prepare(args.lab, args.sha256, args.start, args.through)
        else:
            rc, report = rollout(args.lab, args.plan_sha256, args.action == "resume",
                                 getattr(args, "simulate_lost_reply", False))
    except Blocked as error:
        rc, report = 2, {"status": "refused", "reason": str(error)}
    except (ValueError, KeyError, TypeError, OSError, sqlite3.Error, zipfile.BadZipFile):
        rc, report = 2, {"status": "refused", "reason": "unsafe_or_unavailable_fixture"}
    print(json.dumps({"scope": SCOPE, **report}, sort_keys=True))
    return rc


if __name__ == "__main__":
    sys.exit(main())
