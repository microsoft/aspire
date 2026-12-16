"""Versioned JSON snapshots shared by local tools, independent of their checkout."""
from contextlib import closing, contextmanager
import hashlib
import json
import os
from pathlib import Path
import re
import sqlite3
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
        # Repository-specific datasets include the GitHub repo slug. Keep
        # its punctuation without allowing path separators or dot segments.
        if not isinstance(dataset, str) or not re.fullmatch(r"[a-z][A-Za-z0-9._-]*", dataset):
            raise ValueError("invalid shared dataset name")
        if not isinstance(identity, dict) or not identity:
            raise ValueError("shared dataset identity must be a nonempty object")
        return self.root / dataset / (_digest(identity) + ".json")

    def read(self, dataset, identity):
        return self.read_snapshot(dataset, self.path(dataset, identity))

    def read_snapshot(self, dataset, path):
        """Read a snapshot using the dataset and identity encoded in its original path."""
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
        if envelope.get("dataset") != dataset or self.path(dataset, envelope.get("identity")) != path:
            raise StoreIncompatible(f"incompatible shared JSON identity: {path}")
        if set(envelope) != {"schema_version", "dataset", "identity", "payload", "sha256"}:
            raise ValueError(f"invalid shared JSON envelope: {path}")
        content = {key: value for key, value in envelope.items() if key != "sha256"}
        if envelope["sha256"] != _digest(content):
            raise ValueError(f"shared JSON snapshot digest mismatch: {path}")
        return envelope

    @contextmanager
    def lock_writes(self, directory):
        # Keep JSON as the storage format. An empty SQLite database supplies a
        # process-owned lock on macOS, Linux and Windows: closing the handle or
        # killing the process releases it without deleting any lock file.
        with closing(sqlite3.connect(directory / ".write-lock.sqlite3", timeout=0)) as lock:
            try:
                lock.execute("BEGIN IMMEDIATE")
            except sqlite3.OperationalError as exc:
                # Python before 3.11 doesn't expose SQLite's numeric error code.
                if (getattr(exc, "sqlite_errorname", None) == "SQLITE_BUSY"
                        or str(exc) == "database is locked"):
                    raise StoreConflict(f"shared JSON dataset is locked: {directory}") from exc
                raise
            yield

    def write(self, dataset, identity, payload, *, expected_digest=None):
        path = self.path(dataset, identity)
        content = {"schema_version": SCHEMA_VERSION, "dataset": dataset,
                   "identity": identity, "payload": payload}
        envelope = {**content, "sha256": _digest(content)}
        # Report payloads preserve configured lane order; only hashes sort keys.
        raw = json.dumps(envelope, separators=(",", ":"), allow_nan=False).encode() + b"\n"
        path.parent.mkdir(parents=True, exist_ok=True, mode=0o700)
        with self.lock_writes(path.parent):
            current = self.read(dataset, identity)
            actual = current["sha256"] if current is not None else None
            if actual != expected_digest:
                raise StoreConflict(f"shared JSON snapshot changed: {path}")
            temporary = None
            try:
                with tempfile.NamedTemporaryFile(dir=path.parent, prefix=".snapshot-",
                                                 delete=False) as stream:
                    temporary = Path(stream.name)
                    stream.write(raw)
                    stream.flush()
                    os.fsync(stream.fileno())
                os.replace(temporary, path)
            finally:
                if temporary is not None:
                    temporary.unlink(missing_ok=True)
        return envelope
