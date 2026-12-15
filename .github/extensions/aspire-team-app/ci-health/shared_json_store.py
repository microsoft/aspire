"""Versioned JSON snapshots shared by local tools, independent of their checkout."""
import hashlib
import json
import os
from pathlib import Path
import re
import tempfile


ENV_ROOT = "GITHUB_WORKFLOW_DATA_DIR"
SCHEMA_VERSION = 1


class StoreConflict(ValueError):
    """Another writer owns the snapshot or changed the expected revision."""


class StoreIncompatible(ValueError):
    """An existing snapshot has a different format or identity."""


def storage_root():
    override = os.environ.get(ENV_ROOT)
    if override is not None:
        root = Path(override).expanduser()
        if not override or not root.is_absolute():
            raise ValueError(f"{ENV_ROOT} must be a nonempty absolute directory")
        return root
    return Path.home() / ".local" / "share" / "github-workflows"


def _encoded(value):
    return json.dumps(value, sort_keys=True, separators=(",", ":"), allow_nan=False).encode()


def _digest(value):
    return hashlib.sha256(_encoded(value)).hexdigest()


class SharedJsonStore:
    """Read or compare-and-swap a hash-verified JSON envelope.

    Only absent files return None. Corruption, incompatible envelopes, permission
    errors and concurrent writes are explicit errors, never cache misses.
    """

    def __init__(self, root=None):
        self.root = Path(root).expanduser() if root is not None else storage_root()
        if not self.root.is_absolute():
            raise ValueError("shared storage root must be absolute")

    def path(self, dataset, identity):
        if not isinstance(dataset, str) or not re.fullmatch(r"[a-z][a-z0-9-]*", dataset):
            raise ValueError("invalid shared dataset name")
        if not isinstance(identity, dict) or not identity:
            raise ValueError("shared dataset identity must be a nonempty object")
        return self.root / dataset / (_digest(identity) + ".json")

    def read(self, dataset, identity):
        path = self.path(dataset, identity)
        try:
            raw = path.read_bytes()
        except FileNotFoundError:
            return None
        try:
            envelope = json.loads(raw)
        except (ValueError, UnicodeError) as exc:
            raise ValueError(f"corrupt shared JSON snapshot: {path}") from exc
        if (not isinstance(envelope, dict)
                or type(envelope.get("schema_version")) is not int
                or envelope["schema_version"] != SCHEMA_VERSION):
            raise StoreIncompatible(f"incompatible shared JSON schema: {path}")
        if envelope.get("dataset") != dataset or envelope.get("identity") != identity:
            raise StoreIncompatible(f"incompatible shared JSON identity: {path}")
        if set(envelope) != {"schema_version", "dataset", "identity", "payload", "sha256"}:
            raise ValueError(f"invalid shared JSON envelope: {path}")
        content = {key: value for key, value in envelope.items() if key != "sha256"}
        if envelope["sha256"] != _digest(content):
            raise ValueError(f"shared JSON snapshot digest mismatch: {path}")
        return envelope

    def write(self, dataset, identity, payload, *, expected_digest=None):
        path = self.path(dataset, identity)
        content = {"schema_version": SCHEMA_VERSION, "dataset": dataset,
                   "identity": identity, "payload": payload}
        envelope = {**content, "sha256": _digest(content)}
        # Report payloads preserve configured lane order; only hashes sort keys.
        raw = json.dumps(envelope, separators=(",", ":"), allow_nan=False).encode() + b"\n"
        path.parent.mkdir(parents=True, exist_ok=True, mode=0o700)
        lock = path.with_suffix(".lock")
        try:
            lock.mkdir(mode=0o700)
        except FileExistsError as exc:
            raise StoreConflict(f"shared JSON snapshot is locked: {path}") from exc
        temporary = None
        try:
            current = self.read(dataset, identity)
            actual = current["sha256"] if current is not None else None
            if actual != expected_digest:
                raise StoreConflict(f"shared JSON snapshot changed: {path}")
            with tempfile.NamedTemporaryFile(dir=path.parent, prefix=".snapshot-",
                                             delete=False) as stream:
                temporary = Path(stream.name)
                stream.write(raw)
                stream.flush()
                os.fsync(stream.fileno())
            os.replace(temporary, path)
            temporary = None
        finally:
            if temporary is not None:
                temporary.unlink()
            lock.rmdir()
        return envelope
