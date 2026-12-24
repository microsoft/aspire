#!/usr/bin/env python3
"""Collect and normalize CI observations, then compute the Aspire health report.

The scheduled publisher and the local canvas both enter through
``collect_rolling_report``. It collects the needed date ranges, normalizes run
attempts, and saves reusable source state separately from the computed report.
``published_seed.py`` filters that state for the public data branch, while
``rolling_pages.py`` renders the report for the canvas.

Subcommands
-----------
  window       Compute + validate the report windows from --now. Asserts the
               headline span is exactly N calendar days (kills the recurring
               "7-day window under a 6d header" bug).
  compute      Read raw gh/az run JSON -> deterministic data.json
               (pooled lane rates, today's per-day cells, build-time
               percentiles, rerun split). Pure function of its inputs.
  merge-perday Read the previously-published issue body + today's data.json ->
               new per-day table (frozen rows copied verbatim, today's row
               recomputed, rows older than the chart window rolled off) and a
               perday.json the chart consumes. Makes freezing mechanical.
  chart        perday.json -> trend PNG (internal lanes, low-n de-emphasis,
               partial-today marker, no emoji glyphs).
  pulse        Read raw gh/az run JSON -> deterministic Pulse (#18232) numbers:
               per-lane 36h pass rate, signed delta vs a trailing baseline,
               the volume-scaled activity bar, the Wilson 95% CI for thin
               lanes, the status dot, the rerun actor split, the build-time
               p50 per lane (+ a `slower` spike flag vs the 7d norm). Emits
               both a data dict and ready-to-paste markdown cells so the agent
               never hand-rolls a bar fill or Wilson interval.
  pulse-prepare
               Validate saved Pulse snapshots, project normalized inputs, and
               write a complete source manifest.
  pulse-evidence
               Extract bounded failed jobs, tests, and signatures from saved
               per-job logs with check-run annotation fallback.
  pulse-validate
               Validate the rendered Pulse structure, helper-owned values,
               action counts, and optional published-body equality.
  rolling-prepare
               Normalize GH CI push runs plus internal Azure DevOps CI builds
               and resolve each GitHub run's first countable attempt.
  rolling-jobs
               Project and cache compact failed-job metadata for coarse
               diagnostics without downloading logs or annotations.
  rolling-compute
               Compute rolling scorecards, failure-type trends, recurring
               families, rerun summaries, and chart data.
  rolling-render
               Render and validate private audit Markdown, chart, and machine JSON.
               rolling_workflow.py owns production Pages HTML/public projection.
  rolling-chart-check
               Render deterministic production-density charts and validate
               final-DPI text layout without provider access.

Counting rules:
  * GH Actions run counts  : status=="completed" AND conclusion in
                             {success, failure}; success := conclusion=="success".
                             cancelled / skipped / in-progress are not counted.
  * AzDO build counts       : status=="completed" AND result in
                             {succeeded, partiallySucceeded, failed};
                             success := result in {succeeded, partiallySucceeded}.
                             canceled / in-progress are not counted.
  * Dedup by run id before counting.
  * Day bucket = the run's *trigger* time (GH createdAt / AzDO queue), so a
    build that crosses midnight is attributed to the day it started.
  * Lane headline rate is POOLED: sum(success)/sum(total) over the window. This
    is already volume-weighting -- a low-build weekend cannot swing the
    headline. Per-day cells are the only place low volume distorts, and the
    chart de-emphasizes them visually.
"""
import argparse, hashlib, json, datetime as dt, io, math, os, re, tempfile, time, zipfile
from collections import Counter, defaultdict
from concurrent.futures import ThreadPoolExecutor, as_completed
from pathlib import Path
import shutil
import subprocess
import random as _random
import sys
import threading
from urllib.parse import quote
from email.utils import parsedate_to_datetime
import xml.etree.ElementTree as ET

CHART_DAYS = 18  # trailing calendar days shown in the trend chart
_AZDO_DEFINITION_ID = 1602
_AZDO_DEFINITION_NAME = "microsoft-aspire"
_AZDO_CI_REASONS = {"batchedCI", "individualCI"}
ROLLING_SOURCE_STATE_SCHEMA_VERSION = 5
ROLLING_AZDO_OUTCOME_POLICY_VERSION = 1
ROLLING_COLLECTION_POLICY = "through-invocation-v1"
ROLLING_STATE_SHARD_PATH = re.compile(
    r"rolling-state/(?:dates/\d{4}-\d{2}-\d{2}|evidence/(?:github-[1-9]\d*|azure-[0-9a-f]{64}))-[0-9a-f]{64}\.json"
)
ROLLING_CLASSIFICATION_CACHE_SCHEMA_VERSION = 2
ROLLING_EVIDENCE_PARSER_VERSION = 3
ROLLING_ARTIFACT_SELECTION_POLICY_VERSION = 2
ROLLING_TEST_EVIDENCE_CACHE_SCHEMA_VERSION = 2
# A result archive is optional evidence, not an input to run counts. Bound
# the download, total expansion, and individual entries independently so one
# unusually large or malformed archive can't consume the collection budget.
ROLLING_EVIDENCE_MAX_COMPRESSED_BYTES = 250 * 1024 * 1024
ROLLING_EVIDENCE_MAX_UNCOMPRESSED_BYTES = 1024 * 1024 * 1024
ROLLING_EVIDENCE_MAX_ENTRY_BYTES = 256 * 1024 * 1024
ROLLING_EVIDENCE_MAX_ARCHIVE_ENTRIES = 25_000
ROLLING_EVIDENCE_MAX_SECONDS = 180
ROLLING_EVIDENCE_CLOCK_SKEW = dt.timedelta(minutes=5)
CHART_LEFT = 0.08
CHART_RIGHT = 0.98
CHART_DPI = 130
ROLLING_DISPLAY_DAYS = 21
ROLLING_HEALTH_TARGETS = {"rolling_ci": 100, "pr_first_try": 70}
# GitHub repository whose workflows the lanes name. A lane configuration may set
# "repository"; when it does not, it describes microsoft/aspire. Leaving the field out
# of the Aspire configuration keeps its cached collections valid, because the cache
# identity includes the whole configuration.
DEFAULT_GITHUB_REPOSITORY = "microsoft/aspire"
_GITHUB_REPOSITORY_PATTERN = re.compile(r"[A-Za-z0-9][A-Za-z0-9-]*/[A-Za-z0-9._-]+")
_github_repository = DEFAULT_GITHUB_REPOSITORY


def repository_of(config):
    """The owner/name a lane configuration describes."""
    repository = config.get("repository", DEFAULT_GITHUB_REPOSITORY)
    if not isinstance(repository, str) or not _GITHUB_REPOSITORY_PATTERN.fullmatch(repository):
        raise ValueError("rolling configuration repository must be an owner/name string")
    return repository


def configure_repository(config):
    """Point GitHub API calls and links at the repository the configuration describes.
    One process collects one repository, so this is set once before collection."""
    global _github_repository
    _github_repository = repository_of(config)
    return _github_repository


def github_repository():
    return _github_repository


ROLLING_DEFAULT_CONFIG = {
    "rolling_window_days": 7,
    "graph_history_days": 21,
    "history_retention_days": 90,
    "health_thresholds": {"green": 75, "orange": 50},
    "primary_lane": "github-ci-main",
    "diagnostics_lane": "github-ci-main",
    "pr_ci": {
        "id": "github-pr-ci",
        "provider": "github-actions",
        "workflow": "ci.yml",
        "event": "pull_request",
        "label": "PR CI",
        "attempt_one_population": True,
    },
    "lanes": [
        {
            "id": "github-ci-main",
            "provider": "github-actions",
            "workflow": "ci.yml",
            "event": "push",
            "branch": "main",
            "label": "GitHub CI — main",
            "primary": True,
            "diagnostics": True,
        },
        {
            "id": "github-outerloop-main",
            "provider": "github-actions",
            "workflow": "tests-outerloop.yml",
            "event": "schedule",
            "branch": "main",
            "label": "GitHub outerloop — main",
            "primary": False,
            "diagnostics": True,
        },
        {
            "id": "azdo-internal-main",
            "provider": "azure-devops",
            "organization": "dnceng",
            "project": "internal",
            "definition_id": 1602,
            "definition_name": "microsoft-aspire",
            "branch": "refs/heads/main",
            "eligible_reasons": ["batchedCI", "individualCI"],
            "label": "AzDO internal — main",
            "primary": False,
            "diagnostics": False,
        },
        {
            "id": "azdo-source-index-main",
            "provider": "azure-devops",
            "organization": "dnceng",
            "project": "internal",
            "definition_id": 1693,
            "definition_name": "microsoft-aspire-source-index",
            "branch": "refs/heads/main",
            "eligible_reasons": ["schedule"],
            "label": "AzDO source index — main",
            "primary": False,
            "diagnostics": False,
        },
    ],
}


# ----------------------------------------------------------------------------- helpers
def _parse(ts):
    if not ts:
        return None
    value = ts.replace("Z", "+00:00")
    # Azure DevOps emits variable fractional-second precision. Python 3.9 accepts
    # three or six digits, so normalize to six without changing the represented time.
    fractional = re.match(r"^(.*\.)(\d+)([+-]\d{2}:\d{2})$", value)
    if fractional:
        digits = (fractional.group(2) + "000000")[:6]
        value = f"{fractional.group(1)}{digits}{fractional.group(3)}"
    return dt.datetime.fromisoformat(value)


def _day(ts):
    p = _parse(ts)
    return p.strftime("%Y-%m-%d") if p else None


def _date_set(end_date, ndays):
    """Set of YYYY-MM-DD strings for the ndays calendar days ending on end_date (inclusive)."""
    return {(end_date - dt.timedelta(days=i)).strftime("%Y-%m-%d") for i in range(ndays)}


def _completed_weekday_dates(now):
    """Five completed UTC Monday-Friday dates before now's UTC date, oldest first."""
    dates = []
    day = now.date() - dt.timedelta(days=1)
    while len(dates) < 5:
        if day.weekday() < 5:
            dates.append(day.isoformat())
        day -= dt.timedelta(days=1)
    return list(reversed(dates))


def _pct(s, t):
    return round(100 * s / t) if t else None


def _cell(s, t):
    return f"{_pct(s, t)}% ({s}/{t})" if t else "—"


def _release_sort_key(branch):
    match = re.fullmatch(r"release/(\d+(?:\.\d+)*)", branch or "")
    if not match:
        return ()
    return tuple(int(part) for part in match.group(1).split("."))


def _release_lane_key(prefix, branch):
    return f"{prefix}:{branch}"


def _is_versioned_release_branch(branch):
    # Servicing trains are exactly release/17.0, not release/<user>/<topic>
    # or release/17.0/extra. ASCII digits keep branch identities literal.
    return isinstance(branch, str) and re.fullmatch(r"release/[0-9]+\.[0-9]+", branch) is not None


def _load_json(path):
    if not path:
        return []
    with open(path, encoding="utf-8") as stream:
        return json.load(stream)


def _write_json(path, value):
    with open(path, "w", encoding="utf-8") as stream:
        json.dump(value, stream, indent=2)
        stream.write("\n")


def _write_json_atomic(path, value, *, compact=False):
    path = Path(path)
    path.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.NamedTemporaryFile(
        "w",
        encoding="utf-8",
        newline="\n",
        dir=path.parent,
        prefix=f".{path.name}.",
        delete=False,
    ) as stream:
        json.dump(value, stream, sort_keys=compact, separators=(",", ":") if compact else None,
                  indent=None if compact else 2)
        stream.write("\n")
        temporary_path = Path(stream.name)
    temporary_path.replace(path)


def _rolling_json_bytes(value):
    return (json.dumps(value, sort_keys=True, separators=(",", ":")) + "\n").encode()


def _rolling_json_digest(value):
    return hashlib.sha256(_rolling_json_bytes(value)).hexdigest()


def _rolling_evidence_shard_id(key):
    if re.fullmatch(r"github:[1-9]\d*:[1-9]\d*", key):
        return key.rsplit(":", 1)[0].replace(":", "-")
    if re.fullmatch(r"azure:[a-z0-9._~%-]+/[a-z0-9._~%-]+/[1-9]\d*:[1-9]\d*:1", key):
        return "azure-" + _rolling_json_digest(key.rsplit(":", 1)[0])
    return None


def rolling_state_files(state):
    """Encode normalized state as a manifest and bounded date/run shards."""
    files = {}
    dates = sorted(set(state["complete_dates"]) | set(state["pr_ci_complete_dates"]))
    references = {}
    for day in dates:
        dt.date.fromisoformat(day)
        content = _rolling_json_bytes({
            "records": [row for row in state["records"] if _day(row["created_at"]) == day],
            "pr_ci_records": [
                row for row in state["pr_ci_records"] if _day(row["created_at"]) == day
            ],
        })
        files[f"rolling-state/dates/{day}-{hashlib.sha256(content).hexdigest()}.json"] = content
    by_run = defaultdict(dict)
    for key, value in state["evidence"]["attempts"].items():
        shard_id = _rolling_evidence_shard_id(key)
        if shard_id is None:
            raise ValueError("invalid evidence shard identity")
        by_run[shard_id][key] = value
    for run, attempts in sorted(by_run.items()):
        content = _rolling_json_bytes(attempts)
        files[f"rolling-state/evidence/{run}-"
              f"{hashlib.sha256(content).hexdigest()}.json"] = content
    for path, content in files.items():
        references[path] = hashlib.sha256(content).hexdigest()
    metadata = {key: value for key, value in state.items()
                if key not in ("records", "pr_ci_records", "evidence")}
    metadata["evidence"] = {key: value for key, value in state["evidence"].items()
                            if key != "attempts"}
    files["rolling-source-state.json"] = _rolling_json_bytes({
        "storage_schema": 1, "state": metadata, "shards": references,
    })
    return files


def rolling_state_references(manifest):
    if not isinstance(manifest, dict):
        raise ValueError("invalid rolling source state")
    if "storage_schema" not in manifest:
        return {}
    if manifest.get("storage_schema") != 1 or not isinstance(manifest.get("state"), dict):
        raise ValueError("unsupported rolling state manifest")
    references = manifest.get("shards")
    if not isinstance(references, dict) or any(
        not isinstance(path, str)
        or not ROLLING_STATE_SHARD_PATH.fullmatch(path)
        or not isinstance(sha, str) or not re.fullmatch(r"[0-9a-f]{64}", sha)
        or not path.endswith(f"-{sha}.json")
        for path, sha in references.items()
    ):
        raise ValueError("invalid rolling state shard references")
    expected_dates = set(manifest["state"].get("complete_dates") or []) | set(
        manifest["state"].get("pr_ci_complete_dates") or [])
    actual_dates = [Path(path).name[:10] for path in references if "/dates/" in path]
    if set(actual_dates) != expected_dates or len(actual_dates) != len(expected_dates):
        raise ValueError("rolling state date shards are incomplete")
    evidence_runs = [Path(path).stem.rsplit("-", 1)[0]
                     for path in references if "/evidence/" in path]
    if len(set(evidence_runs)) != len(evidence_runs):
        raise ValueError("rolling state contains duplicate evidence shards")
    if not isinstance(manifest["state"].get("evidence"), dict):
        raise ValueError("rolling state evidence metadata is invalid")
    return references


def decode_rolling_source_state(manifest, read_shard):
    """Read legacy monoliths or verify every shard before exposing split state."""
    references = rolling_state_references(manifest)
    if "storage_schema" not in manifest:
        return manifest
    state = {**manifest["state"], "records": [], "pr_ci_records": [],
             "evidence": {**manifest["state"]["evidence"], "attempts": {}}}
    for path, sha in sorted(references.items()):
        content = read_shard(path)
        if hashlib.sha256(content).hexdigest() != sha:
            raise ValueError(f"rolling state shard hash mismatch: {path}")
        value = json.loads(content)
        if "/dates/" in path:
            day = Path(path).name[:10]
            dt.date.fromisoformat(day)
            if not isinstance(value, dict) or set(value) != {"records", "pr_ci_records"}:
                raise ValueError(f"invalid rolling state date shard: {path}")
            for key in ("records", "pr_ci_records"):
                if not isinstance(value[key], list) or any(
                        not isinstance(row, dict) or _day(row.get("created_at")) != day
                        for row in value[key]):
                    raise ValueError(f"misplaced rolling state records: {path}")
                state[key].extend(value[key])
        else:
            run = Path(path).stem.rsplit("-", 1)[0]
            if not isinstance(value, dict) or not value or any(
                    _rolling_evidence_shard_id(key) != run
                    for key in value):
                raise ValueError(f"invalid rolling evidence shard: {path}")
            state["evidence"]["attempts"].update(value)
    for key in ("records", "pr_ci_records"):
        state[key].sort(key=lambda row: (
            row.get("created_at") or "", row.get("source") or "", str(row.get("id") or "")))
    return state


def load_rolling_source_state(path):
    path = Path(path)
    return decode_rolling_source_state(_load_json(path), lambda name: (path.parent / name).read_bytes())


def write_rolling_source_state(path, state):
    path = Path(path)
    files = rolling_state_files(state)
    # Content-addressed shards never overwrite a prior manifest's bytes.
    for name, content in files.items():
        target = path if name == "rolling-source-state.json" else path.parent / name
        if name != "rolling-source-state.json" and target.exists():
            if target.read_bytes() != content:
                raise ValueError(f"rolling state shard hash mismatch: {name}")
            continue
        _write_json_atomic(target, json.loads(content), compact=True)
    owned = path.parent / "rolling-state"
    for candidate in owned.glob("*/*.json"):
        name = candidate.relative_to(path.parent).as_posix()
        if ROLLING_STATE_SHARD_PATH.fullmatch(name) and name not in files:
            candidate.unlink()


class RollingCollectionCheckpoint:
    """A hash-verified journal bound to one immutable collection invocation."""

    def __init__(self, directory, identity):
        self.directory = Path(directory)
        self.path = self.directory / "collection-checkpoint.json"
        self.identity = identity
        if self.path.exists():
            self.manifest = _load_json(self.path)
            if (self.manifest.get("schema") != 1
                    or self.manifest.get("identity") != identity
                    or not isinstance(self.manifest.get("files"), dict)):
                raise ValueError("collection checkpoint is incompatible; start a fresh collection")
            for name in self.manifest["files"]:
                self.load(name)
        else:
            self.manifest = {"schema": 1, "identity": identity, "files": {}}
            _write_json_atomic(self.path, self.manifest)

    def load(self, name):
        if not isinstance(name, str) or not re.fullmatch(
                r"(?:raw-[A-Za-z0-9_.-]+|evidence-progress)/[A-Za-z0-9_.-]+\.json", name):
            raise ValueError("invalid collection checkpoint path")
        sha = self.manifest["files"].get(name)
        if sha is None:
            return None
        path = self.directory / name
        if not path.is_file():
            raise ValueError(f"collection checkpoint is missing or corrupt: {name}")
        if sha == "attempt-progress" and name.startswith("evidence-progress/"):
            envelope = _load_json(path)
            if (not isinstance(envelope, dict)
                    or envelope.get("identity") != _rolling_json_digest(self.identity)
                    or _rolling_json_digest(envelope.get("data")) != envelope.get("sha256")):
                raise ValueError(f"collection checkpoint is missing or corrupt: {name}")
            return envelope["data"]
        if (not isinstance(sha, str) or not re.fullmatch(r"[0-9a-f]{64}", sha)
                or hashlib.sha256(path.read_bytes()).hexdigest() != sha):
            raise ValueError(f"collection checkpoint is missing or corrupt: {name}")
        return _load_json(path)

    def save(self, name, value):
        previous = self.load(name)
        path = self.directory / name
        if name.startswith("evidence-progress/"):
            # Mutable attempt progress commits its identity and checksum in one
            # atomic file, so a crash cannot leave the journal pointing at old bytes.
            _write_json_atomic(path, {
                "identity": _rolling_json_digest(self.identity),
                "sha256": _rolling_json_digest(value), "data": value,
            }, compact=True)
            marker = "attempt-progress"
        else:
            if previous is not None:
                if previous != value:
                    raise ValueError(f"collection listing checkpoint changed: {name}")
                return
            _write_json_atomic(path, value)
            marker = hashlib.sha256(path.read_bytes()).hexdigest()
        if name not in self.manifest["files"]:
            self.manifest["files"][name] = marker
            _write_json_atomic(self.path, self.manifest)

    def name(self, path):
        return Path(path).relative_to(self.directory).as_posix()


class _RollingReleasePopulationError(ValueError):
    """A well-formed configuration contains an unsupported release population."""


def validate_rolling_config(config):
    config = json.loads(json.dumps(config))
    config.setdefault("health_thresholds", dict(ROLLING_DEFAULT_CONFIG["health_thresholds"]))
    config.setdefault("pr_ci", json.loads(json.dumps(ROLLING_DEFAULT_CONFIG["pr_ci"])))
    repository_of(config)
    for key in ("rolling_window_days", "graph_history_days", "history_retention_days"):
        if not isinstance(config.get(key), int) or config[key] < 1:
            raise ValueError(f"rolling configuration {key} must be a positive integer")
    thresholds = config.get("health_thresholds")
    # Retained history can still carry the old name for the middle band.
    if isinstance(thresholds, dict) and "yellow" in thresholds and "orange" not in thresholds:
        thresholds["orange"] = thresholds.pop("yellow")
    if (
        not isinstance(thresholds, dict)
        or not 0 <= thresholds.get("orange", -1) <= thresholds.get("green", -1) <= 100
    ):
        raise ValueError(
            "rolling configuration health_thresholds must satisfy "
            "0 <= orange <= green <= 100 (percent of target)"
        )
    lanes = config.get("lanes")
    if not isinstance(lanes, list) or not lanes:
        raise ValueError("rolling configuration must contain ordered lanes")
    lane_ids = [lane.get("id") for lane in lanes]
    if any(not lane_id for lane_id in lane_ids) or len(set(lane_ids)) != len(lane_ids):
        raise ValueError("rolling configuration lane ids must be unique and non-empty")
    for role in ("primary_lane", "diagnostics_lane"):
        if config.get(role) not in lane_ids:
            raise ValueError(f"rolling configuration {role} must reference a configured lane")
    for lane in lanes:
        if lane.get("provider") not in ("github-actions", "azure-devops"):
            raise ValueError(f"unsupported rolling lane provider for {lane.get('id')}")
        if not lane.get("label"):
            raise ValueError(f"rolling lane {lane.get('id')} is missing a label")
    pr_ci = config.get("pr_ci")
    if (
        not isinstance(pr_ci, dict)
        or pr_ci.get("provider") != "github-actions"
        or not pr_ci.get("id")
        or not pr_ci.get("workflow")
        or pr_ci.get("event") != "pull_request"
        or not pr_ci.get("label")
        or pr_ci.get("attempt_one_population") is not True
    ):
        raise ValueError(
            "rolling configuration pr_ci must define a GitHub pull_request lane "
            "with attempt_one_population=true"
        )
    # Validate unrelated fields first: obsolete release populations may be discarded
    # from prior history, but must not hide a corrupt lane or PR configuration.
    # Identity projection must succeed too (for example, sorting eligible reasons).
    _rolling_lane_identity(config)
    release_population_error = None
    for lane in lanes:
        branch = lane.get("branch")
        bare_branch = branch.removeprefix("refs/heads/") if isinstance(branch, str) else ""
        inferred_release = (bare_branch == "release" or bare_branch.startswith("release/")
                            or re.search(r"-release-[^-]+$", lane["id"]))
        literal_id_suffix = "-branch-" + hashlib.sha256(bare_branch.encode()).hexdigest()[:12]
        if inferred_release and not lane["id"].endswith(literal_id_suffix):
            expected = (bare_branch if lane["provider"] == "github-actions"
                        else "refs/heads/" + bare_branch)
            if not _is_versioned_release_branch(bare_branch) or branch != expected:
                message = (
                    f"rolling lane {lane['id']} must use an exact versioned release branch "
                    "release/<major>.<minor> in its provider namespace")
                if not isinstance(branch, str):
                    raise ValueError(message)
                release_population_error = release_population_error or message
    if release_population_error is not None:
        raise _RollingReleasePopulationError(release_population_error)
    return config


def _load_rolling_config(path=None):
    return load_rolling_config_from_prompt(path) if path else validate_rolling_config(ROLLING_DEFAULT_CONFIG)


def load_rolling_config_from_prompt(path):
    text = Path(path).read_text(encoding="utf-8")
    if Path(path).suffix == ".json":
        from sources import compile_config
        return compile_config(json.loads(text))
    matches = re.findall(
        r"^## Configuration\s+.*?^```json\s*\n(.*?)^```\s*$",
        text,
        flags=re.MULTILINE | re.DOTALL,
    )
    if len(matches) != 1:
        raise ValueError("rolling prompt must contain exactly one final JSON configuration block")
    if text.find("## Configuration") < text.find("## Report structure"):
        raise ValueError("rolling prompt configuration block must follow the static report contract")
    return validate_rolling_config(json.loads(matches[0]))


# ----------------------------------------------------------------------------- gh / az counting
def _gh_counted(r):
    return r.get("status") == "completed" and r.get("conclusion") in ("success", "failure")


def _gh_ok(r):
    return r.get("conclusion") == "success"


def _az_counted(r):
    return r.get("status") == "completed" and r.get("result") in (
        "succeeded", "partiallySucceeded", "failed")


def _az_ok(r):
    return r.get("result") in ("succeeded", "partiallySucceeded")


def _gh_id(r):
    return r.get("databaseId") or r.get("id")


def _gh_perday(runs, pred):
    """Return {day: [success, total]} for GH runs matching pred, deduped by id."""
    seen, by = set(), defaultdict(lambda: [0, 0])
    for r in runs:
        rid = _gh_id(r)
        if rid in seen or not _gh_counted(r) or not pred(r):
            continue
        seen.add(rid)
        d = _day(r.get("createdAt") or r.get("created_at"))
        by[d][1] += 1
        if _gh_ok(r):
            by[d][0] += 1
    return by


def _az_perday(runs):
    seen, by = set(), defaultdict(lambda: [0, 0])
    for r in runs:
        rid = r.get("id")
        if rid in seen or not _az_counted(r):
            continue
        seen.add(rid)
        d = _day(r.get("queue") or r.get("queueTime") or r.get("finish") or r.get("finishTime"))
        by[d][1] += 1
        if _az_ok(r):
            by[d][0] += 1
    return by


def _pool(byday, days):
    s = sum(byday[d][0] for d in days if d in byday)
    t = sum(byday[d][1] for d in days if d in byday)
    return s, t


# ----------------------------------------------------------------------------- subcommand: window
def cmd_window(args):
    now = _parse(args.now) if "T" in args.now else dt.datetime.fromisoformat(args.now + "T00:00:00+00:00")
    if now.tzinfo is None:
        now = now.replace(tzinfo=dt.timezone.utc)
    end = now.date()
    n = args.days
    this_days = sorted(_date_set(end, n))
    prior_end = end - dt.timedelta(days=n)
    prior_days = sorted(_date_set(prior_end, n))
    chart_days = sorted(_date_set(end, CHART_DAYS))
    # Hard assertion: inclusive span must equal n days exactly.
    span = (dt.date.fromisoformat(this_days[-1]) - dt.date.fromisoformat(this_days[0])).days + 1
    assert span == n, f"window span {span} != {n}; refusing to mislabel header"
    out = {
        "now": now.isoformat(),
        "days": n,
        "this_window": {"start": this_days[0], "end": this_days[-1], "label": _label(this_days[0], this_days[-1])},
        "prior_window": {"start": prior_days[0], "end": prior_days[-1], "label": _label(prior_days[0], prior_days[-1])},
        "this_days": this_days,
        "prior_days": prior_days,
        "chart_days": chart_days,
    }
    print(json.dumps(out, indent=2))
    return out


def _label(start, end):
    s = dt.date.fromisoformat(start)
    e = dt.date.fromisoformat(end)
    mon = lambda d: d.strftime("%b")
    if s.month == e.month:
        return f"{mon(s)} {s.day}\u2013{e.day}, {e.year}"
    return f"{mon(s)} {s.day}\u2013{mon(e)} {e.day}, {e.year}"


# ----------------------------------------------------------------------------- subcommand: compute
def cmd_compute(args):
    # recompute window inline (don't print twice)
    now = _parse(args.now) if "T" in args.now else dt.datetime.fromisoformat(args.now + "T00:00:00+00:00")
    if now.tzinfo is None:
        now = now.replace(tzinfo=dt.timezone.utc)
    end = now.date()
    n = args.days
    this_days = _date_set(end, n)
    prior_days = _date_set(end - dt.timedelta(days=n), n)
    today = end.strftime("%Y-%m-%d")

    push = _load_json(args.push)
    pr = _load_json(args.pr)
    outer = _load_json(args.outer)
    az_main = _load_json(args.az_main)
    az_rel = _load_json(args.az_release)

    lanes = {}

    def gh_lane(key, runs, pred):
        by = _gh_perday(runs, pred)
        s_t, t_t = _pool(by, this_days)
        s_p, t_p = _pool(by, prior_days)
        lanes[key] = {
            "this": [s_t, t_t], "prior": [s_p, t_p],
            "rate": _pct(s_t, t_t), "prior_rate": _pct(s_p, t_p),
            "today": by.get(today, [0, 0]),
        }

    def az_lane(key, runs):
        by = _az_perday(runs)
        s_t, t_t = _pool(by, this_days)
        s_p, t_p = _pool(by, prior_days)
        lanes[key] = {
            "this": [s_t, t_t], "prior": [s_p, t_p],
            "rate": _pct(s_t, t_t), "prior_rate": _pct(s_p, t_p),
            "today": by.get(today, [0, 0]),
        }

    gh_lane("ghmain", push, lambda r: (r.get("headBranch") or r.get("head_branch")) == "main")
    gh_release_branches = sorted(
        {
            r.get("headBranch") or r.get("head_branch")
            for r in push
            if _gh_counted(r)
            and _day(r.get("createdAt") or r.get("created_at")) in this_days
            and str(r.get("headBranch") or r.get("head_branch") or "").startswith("release/")
        },
        key=_release_sort_key,
        reverse=True,
    )
    for branch in gh_release_branches:
        gh_lane(
            _release_lane_key("ghrelease", branch),
            push,
            lambda r, branch=branch: (r.get("headBranch") or r.get("head_branch")) == branch,
        )

    gh_lane(
        "outermain",
        outer,
        lambda r: r.get("event") == "schedule"
        and (r.get("headBranch") or r.get("head_branch")) == "main",
    )
    outer_release_branches = sorted(
        {
            r.get("headBranch") or r.get("head_branch")
            for r in outer
            if _gh_counted(r)
            and r.get("event") == "schedule"
            and _day(r.get("createdAt") or r.get("created_at")) in this_days
            and str(r.get("headBranch") or r.get("head_branch") or "").startswith("release/")
        },
        key=_release_sort_key,
        reverse=True,
    )
    for branch in outer_release_branches:
        gh_lane(
            _release_lane_key("outerrelease", branch),
            outer,
            lambda r, branch=branch: r.get("event") == "schedule"
            and (r.get("headBranch") or r.get("head_branch")) == branch,
        )

    az_lane("intmain", az_main)
    az_release_branches = sorted(
        {
            (r.get("sourceBranch") or "").removeprefix("refs/heads/")
            for r in az_rel
            if _az_counted(r)
            and _day(r.get("queue") or r.get("queueTime") or r.get("finish") or r.get("finishTime")) in this_days
            and str(r.get("sourceBranch", "")).startswith("refs/heads/release/")
        },
        key=_release_sort_key,
        reverse=True,
    )
    for branch in az_release_branches:
        az_lane(
            _release_lane_key("intrelease", branch),
            [
                r
                for r in az_rel
                if (r.get("sourceBranch") or "").removeprefix("refs/heads/") == branch
            ],
        )
    gh_lane("pr", pr, lambda r: True)

    data = {
        "now": now.isoformat(),
        "today": today,
        "days": n,
        "lanes": lanes,
        "today_cells": {
            "pr": lanes["pr"]["today"],
            "ghmain": lanes["ghmain"]["today"],
            "intmain": lanes["intmain"]["today"],
        },
    }
    with open(args.out, "w", encoding="utf-8") as stream:
        json.dump(data, stream, indent=2)
    print(f"wrote {args.out}")
    for k, v in lanes.items():
        print(f"  {k:11s} this={v['this'][0]}/{v['this'][1]} ({v['rate']}%)  "
              f"prior={v['prior'][0]}/{v['prior'][1]} ({v['prior_rate']}%)  today={v['today']}")
    return data


# ----------------------------------------------------------------------------- subcommand: merge-perday
PERDAY_ROW = re.compile(
    r"\|\s*`?(\w{3} \d\d)`?\s*\|\s*_?(—|\d+% \(\d+/\d+\))_?\s*\|\s*_?(—|\d+% \(\d+/\d+\))_?\s*\|"
    r"(?:\s*_?(—|\d+% \(\d+/\d+\))_?\s*\|)?")


def cmd_merge_perday(args):
    """Splice today's recomputed row into the frozen per-day table from the prev body."""
    prev = open(args.prev).read() if args.prev else ""
    data = json.load(open(args.today))
    today_label = dt.date.fromisoformat(data["today"]).strftime("%b %d")

    # Parse existing rows: label -> (pr, main, internal) raw cell strings.
    rows = {}
    order = []
    for m in PERDAY_ROW.finditer(prev):
        label, c1, c2, c3 = m.group(1), m.group(2), m.group(3), m.group(4)
        rows[label] = (c1, c2, c3 if c3 else "—")
        order.append(label)

    tc = data["today_cells"]
    rows[today_label] = (_cell(*tc["pr"]), _cell(*tc["ghmain"]), _cell(*tc["intmain"]))
    if today_label not in order:
        order.insert(0, today_label)

    # Sort newest-first, keep only CHART_DAYS most recent.
    def lbl_date(l):
        return dt.datetime.strptime(f"{l} {data['today'][:4]}", "%b %d %Y").date()

    ordered = sorted(set(order), key=lbl_date, reverse=True)[:CHART_DAYS]

    md = ["| Day | PR % | GH main % | Internal main % |", "|---|---|---|---|"]
    perday = []
    for l in ordered:
        pr, mn, intr = rows[l]
        low = _is_low(pr) or _is_low(mn)
        fmt = lambda c: f"_{c}_" if (low and c != "—") else c
        md.append(f"| `{l}` | {fmt(pr)} | {fmt(mn)} | {fmt(intr)} |")
        perday.append({"day": l, "pr": _nums(pr), "ghmain": _nums(mn), "intmain": _nums(intr)})
    perday.reverse()  # chart wants oldest-first

    open(args.out_md, "w").write("\n".join(md) + "\n")
    json.dump({"today": data["today"], "rows": perday}, open(args.out_json, "w"), indent=2)
    print(f"wrote {args.out_md} and {args.out_json} ({len(ordered)} rows)")


def _nums(cell):
    m = re.search(r"\((\d+)/(\d+)\)", cell or "")
    return [int(m.group(1)), int(m.group(2))] if m else None


def _is_low(cell, floor=5):
    n = _nums(cell)
    return bool(n) and n[1] < floor


# ----------------------------------------------------------------------------- subcommand: chart
def cmd_chart(args):
    import matplotlib
    matplotlib.use("Agg")
    import matplotlib.pyplot as plt

    pd = json.load(open(args.data))
    rows = pd["rows"]
    labels = [r["day"] for r in rows]
    x = list(range(len(rows)))

    def series(key):
        pct, n = [], []
        for r in rows:
            v = r.get(key)
            pct.append(100 * v[0] / v[1] if v and v[1] else None)
            n.append(v[1] if v else 0)
        return pct, n

    pr_pct, pr_n = series("pr")
    m_pct, m_n = series("ghmain")
    im_pct, im_n = series("intmain")

    fig, ax = plt.subplots(figsize=(12, 5.4))

    def plot_lane(pct, n, color, label, floor):
        xs = [xi for xi, p in zip(x, pct) if p is not None]
        ys = [p for p in pct if p is not None]
        ns = [nn for nn, p in zip(n, pct) if p is not None]
        ax.plot(xs, ys, "-", color=color, lw=1.8, label=label, zorder=3, alpha=0.9)
        for xi, yi, nn in zip(xs, ys, ns):
            low = nn < floor
            ax.scatter(xi, yi, s=20 + nn * 1.6,
                       facecolors="white" if low else color,
                       edgecolors=color, linewidths=1.3,
                       alpha=0.45 if low else 0.95, zorder=4)

    plot_lane(pr_pct, pr_n, "#1f77b4", "PR validation", 15)
    plot_lane(m_pct, m_n, "#2ca02c", "GH main (push)", 5)
    plot_lane(im_pct, im_n, "#ff7f0e", "Internal AzDO main", 5)

    # partial-today marker
    if pr_pct and pr_pct[-1] is not None:
        ax.scatter(x[-1], pr_pct[-1], marker="s", s=140, facecolors="none",
                   edgecolors="gray", linewidths=1.2, zorder=6)
        ax.annotate("partial\n(today)", (x[-1], pr_pct[-1]), xytext=(-2, -30),
                    textcoords="offset points", fontsize=7, color="gray", ha="center")

    ax.set_ylim(-4, 108)
    ax.set_xticks(x)
    ax.set_xticklabels(labels, rotation=45, ha="right", fontsize=8)
    ax.set_ylabel("pass rate %")
    ax.axhline(80, color="gray", ls=":", lw=0.8, alpha=0.5)
    ax.set_title(
        f"{github_repository()} CI daily pass rate \u2014 PR, GH main, internal AzDO "
        f"({len(rows)}d, direct counts)\n"
        "hollow/faded = low build count that day (don't over-read); marker size \u221d #builds",
        fontsize=10.5)
    ax.grid(True, axis="y", alpha=0.3)
    ax.legend(loc="lower right", fontsize=8.5, framealpha=0.9)
    fig.tight_layout()
    fig.savefig(args.out, dpi=130)
    print(f"wrote {args.out}")


# ----------------------------------------------------------------------------- subcommand: pulse
import math


def _load_runs(path):
    """Accept either a JSON array or JSONL (one object per line) of run objects."""
    if not path:
        return []
    with open(path, encoding="utf-8") as source:
        txt = source.read().strip()
    if not txt:
        return []
    try:
        v = json.loads(txt)
        return v if isinstance(v, list) else [v]
    except json.JSONDecodeError:
        return [json.loads(line) for line in txt.splitlines() if line.strip()]


def _run_field(r, *names):
    """First present value among names; supports nested 'a.b' paths."""
    for n in names:
        if "." in n:
            cur, ok = r, True
            for part in n.split("."):
                if isinstance(cur, dict) and part in cur:
                    cur = cur[part]
                else:
                    ok = False
                    break
            if ok and cur is not None:
                return cur
        elif r.get(n) is not None:
            return r[n]
    return None


def _wilson(s, t, z=1.96):
    """Wilson 95% interval as (lo%, hi%) ints. t must be > 0."""
    ph = s / t
    d = 1 + z * z / t
    c = (ph + z * z / (2 * t)) / d
    h = z * math.sqrt(ph * (1 - ph) / t + z * z / (4 * t * t)) / d
    return round(max(0.0, c - h) * 100), round(min(1.0, c + h) * 100)


def _bar(rate, t):
    """Volume-scaled activity bar: length encodes sample size, fill encodes pass rate."""
    if t == 0:
        return "\u2014 no runs (36h)"
    L = min(14, max(2, round(6 * math.log10(t + 1))))
    fill = round((rate / 100) * L)
    return "\U0001f7e9" * fill + "\U0001f7e5" * (L - fill)


def _p50(vals):
    if not vals:
        return None
    xs = sorted(vals)
    n = len(xs)
    mid = n // 2
    return round((xs[mid] if n % 2 else (xs[mid - 1] + xs[mid]) / 2), 1)


def _arrow(delta):
    if delta > 0.05:
        return "\u25b2"   # up
    if delta < -0.05:
        return "\u25bc"   # down
    return "\u25ac"        # flat


def _dot(rate):
    # Two-state, matching the established Pulse convention (>=70% reads green).
    return "\U0001f7e2" if rate is not None and rate >= 70 else "\U0001f534"


def _pulse_lane(s36, t36, s7, t7):
    rate = 100 * s36 / t36 if t36 else None
    rate7 = 100 * s7 / t7 if t7 else None
    delta = (rate - rate7) if (rate is not None and rate7 is not None) else None
    out = {
        "s36": s36, "t36": t36, "rate": (round(rate) if rate is not None else None),
        "s7": s7, "t7": t7, "rate7": (round(rate7) if rate7 is not None else None),
        "delta": (round(delta, 1) if delta is not None else None),
        "bar": _bar(rate if rate is not None else 0, t36),
        "dot": _dot(rate), "ci": None,
    }
    if 0 < t36 < 10:
        lo, hi = _wilson(s36, t36)
        out["ci"] = f"95% CI {lo}\u2013{hi}%"
    # ready-to-paste pass-rate cell
    if t36 == 0:
        out["cell"] = "\u26aa \u2014 no runs (36h)"
    else:
        inner = f"{out['rate']}% ({s36}/{t36}" + (f", {out['ci']}" if out["ci"] else "") + ")"
        if out["delta"] is None:
            out["cell"] = f"{out['dot']} {inner}"
        else:
            out["cell"] = f"{out['dot']} {inner} \u00b7 {_arrow(delta)} {abs(out['delta']):.1f}"
    return out


# Per-lane URL template for the *latest build* link in the 36h table. GH lanes link
# to the specific Actions run; AzDO lanes to that build's results page.
_GITHUB_RUN_URL = "https://github.com/{repository}/actions/runs/{id}"
_LATEST_URL = {
    "ghmain":     _GITHUB_RUN_URL,
    "outermain":  _GITHUB_RUN_URL,
    "pr":         _GITHUB_RUN_URL,
    "intmain":    "https://dev.azure.com/dnceng/internal/_build/results?buildId={id}&view=results",
}


def _latest_cell(latest, key=None):
    """Ready-to-paste 'Latest build' cell: red/green dot of the lane's most recent
    in-window completed run + its trigger time, linked to that run/build."""
    if not latest:
        return "\u26aa \u2014"
    dot = "\U0001f7e2" if latest["success"] else "\U0001f534"
    t = latest["ts"]
    label = t.strftime("%b ") + str(t.day) + t.strftime(" %H:%M")
    if key and (key.startswith("ghrelease:") or key.startswith("outerrelease:")):
        tmpl = _GITHUB_RUN_URL
    elif key and key.startswith("intrelease:"):
        tmpl = "https://dev.azure.com/dnceng/internal/_build/results?buildId={id}&view=results"
    else:
        tmpl = _LATEST_URL.get(key)
    if tmpl and latest.get("id") is not None:
        return f"{dot} [{label}]({tmpl.format(id=latest['id'], repository=github_repository())})"
    return f"{dot} {label}"


def cmd_pulse(args):
    now = _parse(args.now)
    if now.tzinfo is None:
        now = now.replace(tzinfo=dt.timezone.utc)
    w36 = now - dt.timedelta(hours=args.hours)
    w7 = now - dt.timedelta(days=args.baseline_days)

    def _ghts(r):
        return _parse(_run_field(r, "created_at", "createdAt"))

    def _gh_count(runs, pred, start):
        seen, s, t, durs, latest = set(), 0, 0, [], None
        for r in runs:
            rid = _run_field(r, "id", "databaseId")
            if rid in seen:
                continue
            ts = _ghts(r)
            if ts is None or ts < start or ts > now:
                continue
            if _run_field(r, "status") != "completed":
                continue
            concl = _run_field(r, "conclusion")
            if concl not in ("success", "failure") or not pred(r):
                continue
            seen.add(rid)
            t += 1
            ok = concl == "success"
            if ok:
                s += 1
            if latest is None or ts > latest["ts"]:
                latest = {"ts": ts, "success": ok, "id": rid}
            st = _parse(_run_field(r, "run_started_at", "runStartedAt") or _run_field(r, "created_at", "createdAt"))
            en = _parse(_run_field(r, "updated_at", "updatedAt"))
            if st and en and en > st:
                durs.append((en - st).total_seconds() / 60)
        return s, t, durs, latest

    def _azts(r):
        return _parse(_run_field(r, "queue", "queueTime") or _run_field(r, "finish", "finishTime"))

    def _az_count(runs, start):
        seen, s, t, durs, latest = set(), 0, 0, [], None
        for r in runs:
            rid = _run_field(r, "id")
            if rid in seen:
                continue
            ts = _azts(r)
            if ts is None or ts < start or ts > now:
                continue
            if _run_field(r, "status") != "completed":
                continue
            res = _run_field(r, "result")
            if res not in ("succeeded", "partiallySucceeded", "failed"):
                continue
            seen.add(rid)
            t += 1
            ok = res in ("succeeded", "partiallySucceeded")
            if ok:
                s += 1
            if latest is None or ts > latest["ts"]:
                latest = {"ts": ts, "success": ok, "id": rid}
            st = _parse(_run_field(r, "start", "startTime") or _run_field(r, "queue", "queueTime"))
            en = _parse(_run_field(r, "finish", "finishTime"))
            if st and en and en > st:
                durs.append((en - st).total_seconds() / 60)
        return s, t, durs, latest

    pr = _load_runs(args.pr)
    push = _load_runs(args.push)
    outer = _load_runs(args.outer)
    az_main = _load_runs(args.az_main)
    az_rel = _load_runs(args.az_release)

    def br(r):
        return _run_field(r, "head_branch", "headBranch")

    def _gh_release_branches(runs, event=None):
        return sorted(
            {
                br(r)
                for r in runs
                if _gh_counted(
                    {
                        "status": _run_field(r, "status"),
                        "conclusion": _run_field(r, "conclusion"),
                    }
                )
                and (event is None or _run_field(r, "event") == event)
                and (_ghts(r) is not None and w36 <= _ghts(r) <= now)
                and str(br(r) or "").startswith("release/")
            },
            key=_release_sort_key,
            reverse=True,
        )

    def _az_release_branches(runs):
        return sorted(
            {
                str(_run_field(r, "source_branch", "sourceBranch") or "").removeprefix("refs/heads/")
                for r in runs
                if _az_counted(
                    {
                        "status": _run_field(r, "status"),
                        "result": _run_field(r, "result"),
                    }
                )
                and (_azts(r) is not None and w36 <= _azts(r) <= now)
                and str(_run_field(r, "source_branch", "sourceBranch") or "").startswith("refs/heads/release/")
            },
            key=_release_sort_key,
            reverse=True,
        )

    lane_defs = [
        ("ghmain", lambda: (_gh_count(push, lambda r: br(r) == "main", w36),
                            _gh_count(push, lambda r: br(r) == "main", w7))),
    ]
    for branch in _gh_release_branches(push):
        lane_defs.append(
            (
                _release_lane_key("ghrelease", branch),
                lambda branch=branch: (
                    _gh_count(push, lambda r: br(r) == branch, w36),
                    _gh_count(push, lambda r: br(r) == branch, w7),
                ),
            )
        )
    lane_defs.append(
        ("outermain", lambda: (_gh_count(outer, lambda r: _run_field(r, "event") == "schedule" and br(r) == "main", w36),
                               _gh_count(outer, lambda r: _run_field(r, "event") == "schedule" and br(r) == "main", w7)))
    )
    for branch in _gh_release_branches(outer, event="schedule"):
        lane_defs.append(
            (
                _release_lane_key("outerrelease", branch),
                lambda branch=branch: (
                    _gh_count(outer, lambda r: _run_field(r, "event") == "schedule" and br(r) == branch, w36),
                    _gh_count(outer, lambda r: _run_field(r, "event") == "schedule" and br(r) == branch, w7),
                ),
            )
        )
    lane_defs.append(("intmain", lambda: (_az_count(az_main, w36), _az_count(az_main, w7))))
    for branch in _az_release_branches(az_rel):
        branch_runs = [
            r
            for r in az_rel
            if str(_run_field(r, "source_branch", "sourceBranch") or "").removeprefix("refs/heads/") == branch
        ]
        lane_defs.append(
            (
                _release_lane_key("intrelease", branch),
                lambda branch_runs=branch_runs: (_az_count(branch_runs, w36), _az_count(branch_runs, w7)),
            )
        )
    lane_defs.append(("pr", lambda: (_gh_count(pr, lambda r: True, w36), _gh_count(pr, lambda r: True, w7))))
    lanes = {}
    for key, fn in lane_defs:
        (s36, t36, d36, l36), (s7, t7, d7, _l7) = fn()
        lane = _pulse_lane(s36, t36, s7, t7)
        lane["latest"] = ({"ts": l36["ts"].isoformat(), "success": l36["success"], "id": l36["id"]}
                          if l36 else None)
        lane["latest_cell"] = _latest_cell(l36, key)
        p50_36, p50_7 = _p50(d36), _p50(d7)
        lane["p50_min"] = p50_36
        lane["p50_min_7d"] = p50_7
        # "builds suddenly slower": p50 >=25% worse than the 7d norm, with enough samples either side
        lane["slower"] = bool(
            p50_36 is not None and p50_7 is not None and t36 >= 3 and t7 >= 5
            and p50_36 >= 1.25 * p50_7)
        if lane["slower"]:
            lane["buildtime_note"] = (f"\u23f1\ufe0f build time p50 ~{round(p50_36)}m "
                                      f"(\u25b2 vs ~{round(p50_7)}m 7d-avg)")
        lanes[key] = lane

    # ---- rerun actor split over PR runs in the 36h window with run_attempt > 1 ----
    seen = set()
    bot, hum = [], []
    for r in pr:
        rid = _run_field(r, "id", "databaseId")
        if rid in seen:
            continue
        ts = _ghts(r)
        if ts is None or ts < w36 or ts > now:
            continue
        att = _run_field(r, "run_attempt", "runAttempt") or 1
        if att <= 1:
            continue
        seen.add(rid)
        actor = _run_field(r, "actor", "triggering_actor.login", "triggeringActor.login")
        (bot if actor == "github-actions[bot]" else hum).append(r)

    def _stat(rs):
        runs = len(rs)
        rr = sum((_run_field(r, "run_attempt", "runAttempt") or 1) - 1 for r in rs)
        succ = sum(1 for r in rs if _run_field(r, "conclusion") == "success")
        fail = sum(1 for r in rs if _run_field(r, "conclusion") == "failure")
        canc = runs - succ - fail
        return {"runs": runs, "reruns": rr, "rescued": succ, "stillred": fail, "cancelled": canc}

    botbr = {br(r) for r in bot if br(r)}
    humbr = {br(r) for r in hum if br(r)}
    allbr = botbr | humbr
    hum_only = [r for r in hum if br(r) not in botbr]
    reruns = {
        "bot": _stat(bot), "human": _stat(hum), "all": _stat(bot + hum),
        "human_only": _stat(hum_only),
        "distinct_branches": len(allbr), "both": len(botbr & humbr),
    }
    b, h, a = reruns["bot"], reruns["human"], reruns["all"]
    branch_word = "branch" if reruns["distinct_branches"] == 1 else "branches"
    both_word = "branch" if reruns["both"] == 1 else "branches"
    human_only_run_word = "run" if reruns["human_only"]["runs"] == 1 else "runs"
    all_run_word = "run" if a["runs"] == 1 else "runs"
    reruns["bullets"] = [
        f"\U0001f916 **Auto-rerun bot:** {b['reruns']} reruns across {b['runs']} PR runs \u2192 "
        f"**{b['rescued']} rescued** red\u2192green; {b['stillred']} still red, {b['cancelled']} cancelled.",
        f"\U0001f9d1 **Manual (human) reruns:** {h['reruns']} reruns across {h['runs']} PR runs "
        f"({reruns['both']} branches the bot also reran) \u2192 on the {reruns['human_only']['runs']} "
        f"human-only {human_only_run_word}: **{reruns['human_only']['rescued']} rescued**, "
        f"{reruns['human_only']['stillred']} still red, {reruns['human_only']['cancelled']} cancelled.",
        f"\U0001f517 **Combined: {reruns['distinct_branches']} distinct PR {branch_word}** needed a rerun in the window "
        f"across {a['runs']} rerun-bearing {all_run_word} "
        f"({a['rescued']} went green, {a['stillred']} still red, {a['cancelled']} cancelled); "
        f"**{reruns['both']} PR {both_word}** needed both bot + human.",
    ]

    def _lbl(t):
        return t.strftime("%a %b ") + str(t.day) + t.strftime(" %H:%M")

    out = {
        "window": {
            "now": now.isoformat(),
            "w36_start": w36.isoformat(), "baseline_start": w7.isoformat(),
            "label": f"{_lbl(w36)} \u2192 {_lbl(now)} UTC",
            "today": now.strftime("%b ") + str(now.day),
        },
        "lanes": lanes,
        "reruns": reruns,
    }
    if args.out:
        json.dump(out, open(args.out, "w"), indent=2)
    print(json.dumps(out, indent=2, ensure_ascii=False))
    return out


def _project_gh_run(run):
    actor = run.get("triggering_actor") or {}
    return {
        "id": run.get("id"),
        "event": run.get("event"),
        "head_branch": run.get("head_branch"),
        "created_at": run.get("created_at"),
        "run_started_at": run.get("run_started_at"),
        "updated_at": run.get("updated_at"),
        "run_attempt": run.get("run_attempt"),
        "conclusion": run.get("conclusion"),
        "status": run.get("status"),
        "actor": actor.get("login"),
    }


def _source_manifest_entry(path, rows, time_fields=()):
    times = sorted(
        str(row.get(field))
        for row in rows
        for field in time_fields
        if isinstance(row, dict) and row.get(field)
    )
    return {
        "file": Path(path).name,
        "rows": len(rows),
        "oldest_trigger": times[0] if times else None,
        "newest_trigger": times[-1] if times else None,
    }


def _load_gh_bucket(path):
    pages = _load_json(path)
    runs = [run for page in pages for run in page.get("workflow_runs", [])]
    reported_total = pages[0].get("total_count", 0) if pages else 0
    if reported_total != len(runs):
        raise ValueError(
            f"{Path(path).name} is incomplete: API reported {reported_total}, saved {len(runs)}"
        )
    if len(runs) >= 1000:
        raise ValueError(f"{Path(path).name} reached the GitHub 1000-result cap")
    if any(run.get("id") is None for run in runs):
        raise ValueError(f"{Path(path).name} projection is missing id")
    return runs, reported_total


def prepare_pulse_inputs(raw_dir, out_dir, issue_start_path, collection_start, now):
    """Normalize saved Pulse snapshots and write a complete source manifest."""
    raw_dir = Path(raw_dir)
    out_dir = Path(out_dir)
    issue_start_path = Path(issue_start_path)
    out_dir.mkdir(parents=True, exist_ok=True)

    sources = []
    ci_runs = []
    for path in sorted(raw_dir.glob("ci-*.pages.json")):
        runs, reported_total = _load_gh_bucket(path)
        ci_runs.extend(runs)
        entry = _source_manifest_entry(path, runs, ("created_at",))
        entry["reported_total"] = reported_total
        sources.append(entry)

    outer_runs = []
    for path in sorted(raw_dir.glob("outer-*.pages.json")):
        runs, reported_total = _load_gh_bucket(path)
        outer_runs.extend(runs)
        entry = _source_manifest_entry(path, runs, ("created_at",))
        entry["reported_total"] = reported_total
        sources.append(entry)

    az_path = raw_dir / "az-builds.json"
    az_builds = _load_json(az_path)
    sources.append(_source_manifest_entry(az_path, az_builds, ("queueTime", "finishTime")))

    for name in ("issues-ci-failure-cause.json", "issues-automation-broken.json"):
        path = raw_dir / name
        rows = _load_json(path)
        sources.append(_source_manifest_entry(path, rows, ("updatedAt",)))

    issue_start = _load_json(issue_start_path)
    sources.append(_source_manifest_entry(issue_start_path, [issue_start], ("updatedAt",)))

    projected_ci = [_project_gh_run(run) for run in ci_runs]
    push = [run for run in projected_ci if run["event"] == "push"]
    pr = [run for run in projected_ci if run["event"] == "pull_request"]
    outer = [_project_gh_run(run) for run in outer_runs]
    az = [
        {
            field: build.get(field)
            for field in (
                "id", "result", "status", "startTime", "finishTime", "queueTime", "sourceBranch"
            )
        }
        for build in az_builds
    ]
    az_main = [build for build in az if build["sourceBranch"] == "refs/heads/main"]
    az_release = [
        build
        for build in az
        if str(build["sourceBranch"] or "").startswith("refs/heads/release/")
    ]

    normalized = {
        "push.json": push,
        "pr.json": pr,
        "outer.json": outer,
        "az-main.json": az_main,
        "az-release.json": az_release,
    }
    for name, rows in normalized.items():
        _write_json(out_dir / name, rows)

    manifest = {
        "collection_start": collection_start,
        "now": now,
        "sources": sorted(sources, key=lambda entry: entry["file"]),
        "normalized": [
            _source_manifest_entry(
                name,
                rows,
                ("created_at", "queueTime"),
            )
            for name, rows in normalized.items()
        ],
    }
    _write_json(out_dir / "manifest.json", manifest)
    return manifest


def cmd_pulse_prepare(args):
    manifest = prepare_pulse_inputs(
        args.raw_dir,
        args.out_dir,
        args.issue_start,
        args.collection_start,
        args.now,
    )
    print(json.dumps(manifest, indent=2))
    return manifest


# ----------------------------------------------------------------------------- subcommand: rolling-prepare
def _project_rolling_run(run):
    actor = run.get("triggering_actor") or {}
    return {
        "id": run.get("id"),
        "identity": f"github:{run.get('id')}",
        "source": "github",
        "event": run.get("event"),
        "branch": run.get("head_branch"),
        "head_sha": run.get("head_sha"),
        "created_at": run.get("created_at"),
        "run_started_at": run.get("run_started_at"),
        "updated_at": run.get("updated_at"),
        "latest_attempt": run.get("run_attempt") or 1,
        "final_status": run.get("status"),
        "final_conclusion": run.get("conclusion"),
        "rerun_actor": actor.get("login"),
    }


def _project_azdo_build(build):
    branch = str(build.get("sourceBranch") or "")
    if branch.startswith("refs/heads/"):
        branch = branch.removeprefix("refs/heads/")
    result = build.get("result")
    if _az_counted(build):
        initial_conclusion = "success" if _az_ok(build) else "failure"
    else:
        initial_conclusion = None
    return {
        "id": build.get("id"),
        "identity": f"azure-devops:{build.get('id')}",
        "source": "azure-devops",
        "branch": branch,
        "head_sha": build.get("sourceVersion"),
        "created_at": build.get("queueTime"),
        "updated_at": build.get("finishTime") or build.get("startTime"),
        "latest_attempt": 1,
        "initial_attempt": 1 if initial_conclusion else None,
        "initial_status": build.get("status"),
        "initial_conclusion": initial_conclusion,
        "final_status": build.get("status"),
        "final_conclusion": initial_conclusion,
        "provider_result": result,
        "outcome_policy_version": ROLLING_AZDO_OUTCOME_POLICY_VERSION,
        "counted": initial_conclusion is not None,
        "reason": build.get("reason"),
        "build_number": build.get("buildNumber"),
        "jobs_file": None,
    }


def _apply_azdo_outcome_policy(record, lane):
    if record.get("source") != "azure-devops":
        return record
    record = _scope_azure_row(record, lane)
    if record.get("outcome_policy_version") == ROLLING_AZDO_OUTCOME_POLICY_VERSION:
        return record
    # Retained builds include the provider result, so the policy can be applied
    # without fetching old builds or invalidating unrelated GitHub evidence.
    build = {"status": record.get("final_status"), "result": record["provider_result"]}
    conclusion = ("success" if _az_ok(build) else "failure") if _az_counted(build) else None
    return {**record, "initial_conclusion": conclusion, "final_conclusion": conclusion,
            "initial_attempt": 1 if conclusion else None, "counted": conclusion is not None,
            "outcome_policy_version": ROLLING_AZDO_OUTCOME_POLICY_VERSION}


def _azdo_source_id(lane):
    scope = "/".join(quote(lane[key].lower(), safe="").lower() for key in ("organization", "project"))
    return f"azure:{scope}/{lane['definition_id']}"


def _scope_azure_row(row, lane):
    source_id = _azdo_source_id(lane)
    return {**row, "source_id": source_id, "identity": f"{source_id}:{row['id']}"}


def _scope_cached_azure_rows(state):
    lanes = {lane["id"]: lane for lane in state["identity"]["lanes"]}
    return {**state, "records": [
        _scope_azure_row(row, lanes[row["lane_id"]])
        if row.get("source") == "azure-devops" else row
        for row in state["records"]
    ]}


def prepare_azdo_inputs(raw_dir, now, lane=None, expected_dates=None):
    """Validate and normalize daily Azure DevOps build snapshots."""
    raw_dir = Path(raw_dir)
    expected_days = set(expected_dates or _rolling_dates(now, 14))
    bucket_paths = sorted(raw_dir.glob("azdo-*.builds.json"))
    bucket_days = {
        path.name.removeprefix("azdo-").removesuffix(".builds.json")
        for path in bucket_paths
    }
    missing_days = sorted(expected_days - bucket_days)
    if missing_days:
        raise ValueError(
            "Azure DevOps snapshot is unavailable or incomplete; missing daily buckets: "
            + ", ".join(missing_days)
        )

    sources = []
    raw_builds = []
    for path in bucket_paths:
        bucket_day = path.name.removeprefix("azdo-").removesuffix(".builds.json")
        if bucket_day not in expected_days:
            continue
        payload = _load_json(path)
        pages = payload if isinstance(payload, list) else [payload]
        builds = []
        reported_count = 0
        for index, page in enumerate(pages):
            page_builds = page.get("value") if isinstance(page, dict) else None
            page_count = page.get("count") if isinstance(page, dict) else None
            if not isinstance(page_builds, list) or not isinstance(page_count, int):
                raise ValueError(
                    f"{path.name} is not an Azure DevOps builds response with count and value"
                )
            if page_count != len(page_builds):
                raise ValueError(
                    f"{path.name} reported {page_count} builds but contained "
                    f"{len(page_builds)} on page {index + 1}"
                )
            continuation = page.get("continuation_token")
            is_last = index == len(pages) - 1
            if is_last and continuation:
                raise ValueError(
                    f"{path.name} has an unconsumed continuation token on page {index + 1}"
                )
            if not is_last and not continuation:
                raise ValueError(
                    f"{path.name} has another page after page {index + 1} without a "
                    "continuation token"
                )
            if is_last and page_count >= 1000:
                raise ValueError(
                    f"{path.name} may be truncated at 1000 builds; use a smaller UTC bucket"
                )
            builds.extend(page_builds)
            reported_count += page_count
        misplaced = [
            build.get("id")
            for build in builds
            if str(build.get("queueTime") or "")[:10] != bucket_day
        ]
        if misplaced:
            raise ValueError(
                f"{path.name} contains builds outside its UTC day: {misplaced[:5]}"
            )
        expected_definition_id = (lane or {}).get(
            "definition_id",
            _AZDO_DEFINITION_ID,
        )
        expected_definition_name = (lane or {}).get(
            "definition_name",
            _AZDO_DEFINITION_NAME,
        )
        wrong_definition = [
            build.get("id")
            for build in builds
            if (build.get("definition") or {}).get("id") != expected_definition_id
            or (build.get("definition") or {}).get("name") != expected_definition_name
        ]
        if wrong_definition:
            raise ValueError(
                f"{path.name} contains builds outside Azure DevOps definition "
                f"{expected_definition_id} ({expected_definition_name}): "
                f"{wrong_definition[:5]}"
            )
        raw_builds.extend(builds)
        entry = _source_manifest_entry(path, builds, ("queueTime",))
        entry["reported_total"] = reported_count
        sources.append(entry)

    normalized = []
    seen = set()
    for build in raw_builds:
        build_id = build.get("id")
        source_branch = str(build.get("sourceBranch") or "")
        eligible_reasons = set((lane or {}).get("eligible_reasons") or _AZDO_CI_REASONS)
        expected_branch = (lane or {}).get("branch")
        if build_id in seen or build.get("reason") not in eligible_reasons:
            continue
        if expected_branch and source_branch != expected_branch:
            continue
        if not expected_branch and source_branch != "refs/heads/main":
            continue
        if now is not None and _parse(build["queueTime"]) > _parse(now):
            continue
        seen.add(build_id)
        projected = _project_azdo_build(build)
        projected["lane_id"] = (lane or {}).get("id", "azdo-internal-main")
        normalized.append(_apply_azdo_outcome_policy(projected, lane) if lane else projected)
    normalized.sort(key=lambda build: (build.get("created_at") or "", build["id"]))
    return normalized, sorted(sources, key=lambda entry: entry["file"])


def _first_countable_attempt(run, attempts):
    if run["latest_attempt"] <= 1:
        attempts = [
            {
                "run_attempt": 1,
                "status": run["final_status"],
                "conclusion": run["final_conclusion"],
                "run_started_at": run.get("run_started_at"),
                "updated_at": run.get("updated_at"),
            }
        ]
    for attempt in sorted(attempts, key=lambda value: value.get("run_attempt") or 0):
        if attempt.get("status") == "completed" and attempt.get("conclusion") in ("success", "failure"):
            return attempt
    return None


def normalize_github_lane_runs(raw_runs, lane, attempts_by_id=None):
    attempts_by_id = attempts_by_id or {}
    normalized = []
    seen = set()
    for raw_run in raw_runs:
        run = _project_rolling_run(raw_run)
        if run["id"] in seen:
            continue
        if run["event"] != lane.get("event"):
            continue
        if lane.get("branch") and run["branch"] != lane.get("branch"):
            continue
        seen.add(run["id"])
        attempts = attempts_by_id.get(run["id"], [])
        if lane.get("event") == "pull_request":
            if run["latest_attempt"] <= 1:
                initial = {
                    "run_attempt": 1,
                    "status": run["final_status"],
                    "conclusion": run["final_conclusion"],
                    "run_started_at": run.get("run_started_at"),
                    "updated_at": run.get("updated_at"),
                }
            else:
                initial = next(
                    (
                        attempt
                        for attempt in attempts
                        if attempt.get("run_attempt") == 1
                    ),
                    None,
                )
        else:
            initial = _first_countable_attempt(run, attempts)
        counted = (
            initial is not None
            and initial.get("status") == "completed"
            and initial.get("conclusion") in ("success", "failure")
        )
        run.update(
            {
                "lane_id": lane["id"],
                "workflow": lane.get("workflow"),
                "initial_attempt": initial.get("run_attempt") if initial else None,
                "initial_status": initial.get("status") if initial else None,
                "initial_conclusion": initial.get("conclusion") if initial else None,
                "initial_started_at": initial.get("run_started_at") if initial else None,
                "initial_completed_at": initial.get("updated_at") if initial else None,
                "counted": counted,
                "jobs_file": (
                    f"{run['id']}.attempt-{initial.get('run_attempt')}.jobs.pages.json"
                    if initial
                    else None
                ),
            }
        )
        normalized.append(run)
    return normalized


def _prepare_github_lane_dir(raw_dir, lane, now, expected_dates=None):
    raw_dir = Path(raw_dir)
    expected_days = set(expected_dates or _rolling_dates(now, 14))
    bucket_paths = sorted(raw_dir.glob("*-*.pages.json"))
    bucket_days = {path.name[-21:-11] for path in bucket_paths}
    missing_days = sorted(expected_days - bucket_days)
    if missing_days:
        raise ValueError(
            f"{lane['id']} snapshot is incomplete; missing daily buckets: "
            + ", ".join(missing_days)
        )
    raw_runs = []
    sources = []
    for path in bucket_paths:
        bucket_day = path.name[-21:-11]
        if bucket_day not in expected_days:
            continue
        page_runs, reported_total = _load_gh_bucket(path)
        misplaced = [
            run.get("id")
            for run in page_runs
            if str(run.get("created_at") or "")[:10] != bucket_day
        ]
        if misplaced:
            raise ValueError(f"{path.name} contains runs outside its UTC day: {misplaced[:5]}")
        raw_runs.extend(page_runs)
        entry = _source_manifest_entry(path, page_runs, ("created_at",))
        entry["reported_total"] = reported_total
        sources.append(entry)
    attempts = {}
    for raw_run in raw_runs:
        if _parse(raw_run["created_at"]) > _parse(now):
            continue
        if (
            raw_run.get("event") != lane.get("event")
            or (
                lane.get("branch")
                and raw_run.get("head_branch") != lane.get("branch")
            )
        ):
            continue
        if (raw_run.get("run_attempt") or 1) <= 1:
            continue
        attempts_path = raw_dir / f"{raw_run['id']}.attempts.json"
        if not attempts_path.exists():
            raise ValueError(f"missing attempt history for rerun-bearing run {raw_run['id']}")
        values = _load_json(attempts_path)
        expected_attempts = (
            [1]
            if lane.get("event") == "pull_request"
            else list(range(1, (raw_run.get("run_attempt") or 1) + 1))
        )
        attempt_numbers = sorted(value.get("run_attempt") for value in values)
        if attempt_numbers != expected_attempts:
            raise ValueError(
                f"incomplete attempt history for run {raw_run['id']}: "
                f"expected {expected_attempts}, found {attempt_numbers}"
            )
        attempts[raw_run["id"]] = values
        sources.append(_source_manifest_entry(attempts_path, values))
    return normalize_github_lane_runs(
        [run for run in raw_runs if _parse(run["created_at"]) <= _parse(now)],
        lane, attempts,
    ), sources


def prepare_rolling_inputs(
    raw_dir,
    out_dir,
    now,
    azdo_raw_dir=None,
    outerloop_raw_dir=None,
    config_path=None,
    raw_dirs_by_lane=None,
    expected_dates=None,
    allow_empty_refresh=False,
):
    """Normalize GitHub runs and Azure DevOps builds for rolling reliability."""
    raw_dir = Path(raw_dir)
    out_dir = Path(out_dir)
    out_dir.mkdir(parents=True, exist_ok=True)
    config = _load_rolling_config(config_path)
    if raw_dirs_by_lane is not None:
        normalized = []
        sources = []
        for lane in config["lanes"]:
            lane_raw_dir = raw_dirs_by_lane.get(lane["id"])
            if lane_raw_dir is None:
                raise ValueError(f"missing configured lane input directory for {lane['id']}")
            lane_expected = (
                expected_dates.get(lane["id"])
                if isinstance(expected_dates, dict)
                else expected_dates
            )
            if lane["provider"] == "github-actions":
                lane_runs, lane_sources = _prepare_github_lane_dir(
                    lane_raw_dir, lane, now, expected_dates=lane_expected
                )
            else:
                lane_runs, lane_sources = prepare_azdo_inputs(
                    lane_raw_dir,
                    now,
                    lane,
                    expected_dates=lane_expected,
                )
            normalized.extend(lane_runs)
            sources.extend(lane_sources)
        normalized.sort(
            key=lambda run: (
                run.get("created_at") or "",
                run.get("source") or "",
                run["id"],
            )
        )
        if not normalized and not allow_empty_refresh:
            raise ValueError("rolling snapshot contains no configured runs")
        if not allow_empty_refresh and not any(
            run.get("lane_id") == config["primary_lane"] and run.get("counted")
            for run in normalized
        ):
            raise ValueError(
                f"{config['primary_lane']} contains no countable configured runs"
            )
        _write_json(out_dir / "runs.json", normalized)
        manifest = {
            "now": now,
            "runs": len(normalized),
            "counted_runs": sum(1 for run in normalized if run["counted"]),
            "rerun_runs": sum(1 for run in normalized if run["latest_attempt"] > 1),
            "lane_counts": {
                lane["id"]: sum(
                    1 for run in normalized if run.get("lane_id") == lane["id"]
                )
                for lane in config["lanes"]
            },
            "sources": sorted(sources, key=lambda entry: entry["file"]),
        }
        _write_json(out_dir / "manifest.json", manifest)
        return manifest

    expected_days = set(
        _rolling_dates(now, config["rolling_window_days"] * 2)
    )
    bucket_paths = sorted(raw_dir.glob("ci-*.pages.json"))
    bucket_days = {
        path.name.removeprefix("ci-").removesuffix(".pages.json")
        for path in bucket_paths
    }
    missing_days = sorted(expected_days - bucket_days)
    if missing_days:
        raise ValueError(
            "rolling snapshot is incomplete; missing daily buckets: "
            + ", ".join(missing_days)
        )

    sources = []
    raw_runs = []
    for path in bucket_paths:
        bucket_day = path.name.removeprefix("ci-").removesuffix(".pages.json")
        if bucket_day not in expected_days:
            continue
        runs, reported_total = _load_gh_bucket(path)
        misplaced = [
            run.get("id")
            for run in runs
            if str(run.get("created_at") or "")[:10] != bucket_day
        ]
        if misplaced:
            raise ValueError(
                f"{path.name} contains runs outside its UTC day: {misplaced[:5]}"
            )
        raw_runs.extend(runs)
        entry = _source_manifest_entry(path, runs, ("created_at",))
        entry["reported_total"] = reported_total
        sources.append(entry)

    normalized = []
    seen = set()
    for raw_run in raw_runs:
        if _parse(raw_run["created_at"]) > _parse(now):
            continue
        run = _project_rolling_run(raw_run)
        if run["id"] in seen or run["event"] != "push":
            continue
        if run["branch"] != "main":
            continue
        seen.add(run["id"])

        attempts = []
        if run["latest_attempt"] > 1:
            attempts_path = raw_dir / f"{run['id']}.attempts.json"
            if not attempts_path.exists():
                raise ValueError(f"missing attempt history for rerun-bearing run {run['id']}")
            attempts = _load_json(attempts_path)
            attempt_numbers = [attempt.get("run_attempt") for attempt in attempts]
            expected_attempts = list(range(1, run["latest_attempt"] + 1))
            if sorted(attempt_numbers) != expected_attempts:
                raise ValueError(
                    f"incomplete attempt history for run {run['id']}: "
                    f"expected {expected_attempts}, found {sorted(attempt_numbers)}"
                )
            sources.append(_source_manifest_entry(attempts_path, attempts))

        initial = _first_countable_attempt(run, attempts)
        run["initial_attempt"] = initial.get("run_attempt") if initial else None
        run["initial_status"] = initial.get("status") if initial else None
        run["initial_conclusion"] = initial.get("conclusion") if initial else None
        run["counted"] = initial is not None
        run["lane_id"] = "github-ci-main"
        run["workflow"] = "ci.yml"
        run["jobs_file"] = (
            f"{run['id']}.attempt-{run['initial_attempt']}.jobs.pages.json"
            if initial
            else None
        )
        normalized.append(run)

    if outerloop_raw_dir is not None:
        outer_lane = next(lane for lane in config["lanes"] if lane["id"] == "github-outerloop-main")
        outer_runs, outer_sources = _prepare_github_lane_dir(
            outerloop_raw_dir,
            outer_lane,
            now,
        )
        normalized.extend(outer_runs)
        sources.extend(outer_sources)
    if azdo_raw_dir is not None:
        azdo_lane = next(lane for lane in config["lanes"] if lane["id"] == "azdo-internal-main")
        azdo_runs, azdo_sources = prepare_azdo_inputs(azdo_raw_dir, now, azdo_lane)
        normalized.extend(azdo_runs)
        sources.extend(azdo_sources)
    normalized.sort(
        key=lambda run: (
            run.get("created_at") or "",
            run.get("source") or "",
            run["id"],
        )
    )
    if not normalized:
        raise ValueError("rolling snapshot contains no configured runs")
    if not any(
        run["counted"]
        and run["branch"] == "main"
        and run.get("source") == "github"
        for run in normalized
    ):
        raise ValueError("rolling snapshot contains no countable main push runs")
    if azdo_raw_dir is not None and not any(
        run["counted"]
        and run["branch"] == "main"
        and run.get("source") == "azure-devops"
        for run in normalized
    ):
        raise ValueError(
            "Azure DevOps snapshot contains no countable definition 1602 main CI builds"
        )
    _write_json(out_dir / "runs.json", normalized)
    manifest = {
        "now": now,
        "runs": len(normalized),
        "counted_runs": sum(1 for run in normalized if run["counted"]),
        "rerun_runs": sum(1 for run in normalized if run["latest_attempt"] > 1),
        "source_counts": {
            source: sum(1 for run in normalized if run.get("source") == source)
            for source in ("github", "azure-devops")
        },
        "sources": sorted(sources, key=lambda entry: entry["file"]),
    }
    _write_json(out_dir / "manifest.json", manifest)
    return manifest


def cmd_rolling_prepare(args):
    manifest = prepare_rolling_inputs(
        args.raw_dir,
        args.out_dir,
        args.now,
        azdo_raw_dir=args.azdo_raw_dir,
        outerloop_raw_dir=args.outerloop_raw_dir,
        config_path=args.config,
    )
    print(json.dumps(manifest, indent=2))
    return manifest


_ANSI_ESCAPE = re.compile(r"\x1b\[[0-9;]*[A-Za-z]")
_CARET_ANSI_ESCAPE = re.compile(r"\^\[\[[0-9;]*[A-Za-z]")
_FAILED_TEST = re.compile(
    r"\bfailed\s+([A-Za-z_][A-Za-z0-9_.]+)(?:\([^)]*\))?\s+\(",
    re.IGNORECASE,
)
_SIGNATURES = (
    re.compile(r"Expected rows not found:[^\r\n]+", re.IGNORECASE),
    re.compile(r"error: release version \d+ not supported", re.IGNORECASE),
    re.compile(r"Failed to start debug session[^\r\n]*", re.IGNORECASE),
    re.compile(r"hosted runner lost communication with the server", re.IGNORECASE),
    re.compile(r"aria-prohibited-attr:[^\r\n]*", re.IGNORECASE),
    re.compile(r"Expected values to be strictly equal", re.IGNORECASE),
)


def _unique(values):
    return list(dict.fromkeys(value for value in values if value))


def _clean_log_text(text):
    return _CARET_ANSI_ESCAPE.sub("", _ANSI_ESCAPE.sub("", text))


def _extract_e2e_failures(text):
    failures = []
    collecting = False
    for line in text.splitlines():
        stripped = line.strip()
        if stripped.lower() == "failed e2e tests:":
            collecting = True
            continue
        if collecting and stripped.startswith("- "):
            failures.append(stripped[2:].strip())
            continue
        if collecting and stripped:
            collecting = False
    return failures


def extract_pulse_evidence(jobs_pages_path, logs_dir):
    """Extract compact failed-job evidence without bringing full logs into context."""
    pages = _load_json(jobs_pages_path)
    jobs = [
        job
        for page in pages
        for job in page.get("jobs", [])
        if job.get("conclusion") == "failure"
        and not re.search(r"(?:Final Test Results|Final Results)$", job.get("name", ""))
    ]
    logs_dir = Path(logs_dir)
    failed_tests = []
    signatures = []
    annotation_fallback_jobs = []
    unavailable_log_jobs = []

    for job in jobs:
        job_id = job.get("id")
        log_path = logs_dir / f"{job_id}.log"
        annotations_path = logs_dir / f"{job_id}.annotations.json"
        if log_path.exists() and log_path.stat().st_size:
            text = _clean_log_text(log_path.read_text(encoding="utf-8", errors="replace"))
            failed_tests.extend(match.group(1) for match in _FAILED_TEST.finditer(text))
            failed_tests.extend(_extract_e2e_failures(text))
            for pattern in _SIGNATURES:
                signatures.extend(match.group(0).strip() for match in pattern.finditer(text))
        elif annotations_path.exists():
            annotations = _load_json(annotations_path)
            annotation_fallback_jobs.append(job_id)
            for annotation in annotations:
                message = str(annotation.get("message") or "").strip()
                if message:
                    signatures.append(message)
        else:
            unavailable_log_jobs.append(job_id)

    return {
        "failed_jobs": [
            {
                "id": job.get("id"),
                "name": job.get("name"),
                "url": job.get("html_url"),
            }
            for job in jobs
        ],
        "failed_tests": _unique(failed_tests)[:50],
        "signatures": _unique(signatures)[:20],
        "annotation_fallback_jobs": annotation_fallback_jobs,
        "unavailable_log_jobs": unavailable_log_jobs,
    }


def cmd_pulse_evidence(args):
    evidence = extract_pulse_evidence(args.jobs_pages, args.logs_dir)
    if args.out:
        _write_json(args.out, evidence)
    print(json.dumps(evidence, indent=2))
    return evidence


# ----------------------------------------------------------------------------- subcommand: rolling-jobs
_FAILED_JOB_CONCLUSIONS = {"failure", "cancelled", "timed_out", "startup_failure"}
_AGGREGATOR_JOB_NAMES = {"Final Results", "Tests / Final Test Results"}
_TEST_STEP = re.compile(
    r"^Run (?:nuget dependent )?tests\b|^Run .*E2E(?: tests)?\b",
    re.IGNORECASE,
)
_BUILD_STEP = re.compile(
    r"\b(?:build|compile|pack|restore|validate|validation|prepare|generate|publish)\b",
    re.IGNORECASE,
)
_WORKFLOW_STEP = re.compile(
    r"\b(?:track ci failure|report|summary|metadata|upload|workflow|artifact)\b",
    re.IGNORECASE,
)
_CATEGORY_ORDER = ("test", "build", "workflow")
_CATEGORY_LABELS = {
    "test": "Test",
    "build": "Build / tooling",
    "workflow": "Workflow / other",
}
_FAILURE_EVIDENCE_ORDER = ("confirmed_test", "other", "insufficient")
_FAILURE_EVIDENCE_LABELS = {
    "confirmed_test": "Confirmed test failure",
    "other": "Other confirmed failure",
    "insufficient": "Insufficient evidence",
}
_FAILURE_EVIDENCE_HISTORY_KEYS = {
    "confirmed_test": "confirmed_test_failed",
    "other": "other_failed",
    "insufficient": "insufficient_failed",
}
_ANSI_ESCAPE = re.compile(r"\x1b\[[0-9;]*[A-Za-z]")
_FAILED_TEST_NAME = re.compile(
    r"\bfailed\s+([A-Z][A-Za-z0-9_.+`]+(?:\([^)\r\n]*\))?)"
    r"(?:\s+\([^)\r\n]+\)|\s*$)",
    re.IGNORECASE | re.MULTILINE,
)
_FAILED_TEST_SUMMARY = re.compile(
    r"Test run summary:\s*Failed!.*?\bfailed:\s*[1-9][0-9]*\b",
    re.IGNORECASE | re.DOTALL,
)


class _RangeCollectionFallback(Exception):
    pass


class _RangeCollectionCapped(_RangeCollectionFallback):
    pass


def _github_run_matches_lane(run, lane):
    return (
        run.get("event") == lane.get("event")
        and (
            not lane.get("branch")
            or run.get("head_branch") == lane.get("branch")
        )
    )


def _load_jobs_pages(path):
    pages = _load_json(path)
    jobs = [job for page in pages for job in page.get("jobs", [])]
    reported_total = pages[0].get("total_count") if pages else 0
    if reported_total is not None and reported_total != len(jobs):
        raise ValueError(
            f"{Path(path).name} is incomplete: API reported {reported_total}, saved {len(jobs)}"
        )
    return jobs


def _failed_steps(job):
    return [
        str(step.get("name") or "")
        for step in job.get("steps") or []
        if step.get("conclusion") in _FAILED_JOB_CONCLUSIONS
    ]


def _compact_failed_jobs(jobs):
    return [
        {
            "id": job.get("id"),
            "name": job.get("name"),
            "conclusion": job.get("conclusion"),
            "failed_steps": _failed_steps(job),
        }
        for job in jobs
        if job.get("conclusion") in _FAILED_JOB_CONCLUSIONS
        and job.get("name") not in _AGGREGATOR_JOB_NAMES
    ]


def _classify_rolling_job(job):
    names = [str(job.get("name") or ""), *(job.get("failed_steps") or [])]
    if any(_TEST_STEP.search(name) or re.search(r"\btests?\b", name, re.IGNORECASE) for name in names):
        return "test"
    if any(_BUILD_STEP.search(name) for name in names):
        return "build"
    return "workflow"


def _summarize_rolling_job_log(evidence):
    if not evidence.get("available"):
        return {
            "available": False,
            "confirmed_test": False,
            "test_names": [],
            "error": evidence.get("error"),
        }
    text = _ANSI_ESCAPE.sub("", str(evidence.get("text") or ""))
    names = {
        match.group(1).strip()
        for match in _FAILED_TEST_NAME.finditer(text)
        if "." in match.group(1)
    }
    return {
        "available": True,
        "confirmed_test": bool(names or _FAILED_TEST_SUMMARY.search(text)),
        "test_names": sorted(names),
        "error": None,
    }


def classify_rolling_failure_evidence(jobs, job_logs):
    test_names = set()
    confirmed_test = False
    unavailable = []
    for job in jobs:
        job_id = job.get("id")
        evidence = job_logs.get(job_id) or {}
        summary = (
            evidence
            if "confirmed_test" in evidence
            else _summarize_rolling_job_log(evidence)
        )
        if not summary.get("available"):
            unavailable.append(job_id)
            continue
        if summary.get("confirmed_test"):
            confirmed_test = True
            test_names.update(
                name
                for name in summary.get("test_names") or []
                if "." in name
            )

    if confirmed_test:
        kind = "confirmed_test"
    elif jobs and all(_classify_rolling_job(job) != "test" for job in jobs):
        kind = "other"
    else:
        kind = "insufficient"
    return {
        "kind": kind,
        "test_names": sorted(test_names),
        "jobs_checked": len(jobs) - len(unavailable),
        "jobs_unavailable": len(unavailable),
    }


def _xml_local_name(tag):
    return str(tag).rsplit("}", 1)[-1]


def _rolling_attempt_window(run):
    started = _parse(run.get("initial_started_at"))
    completed = _parse(run.get("initial_completed_at"))
    if started is None or completed is None or completed < started:
        return None
    return (
        started - ROLLING_EVIDENCE_CLOCK_SKEW,
        completed + ROLLING_EVIDENCE_CLOCK_SKEW,
    )


def _rolling_timestamp_in_attempt(value, window):
    try:
        timestamp = _parse(value)
    except (TypeError, ValueError):
        return False
    return (
        timestamp is not None
        and timestamp.tzinfo is not None
        and window[0] <= timestamp <= window[1]
    )


def _parse_trx_evidence(
    root, window, seen_failed_cases, deadline=None, monotonic=time.monotonic
):
    failed = 0
    unverifiable = 0
    # Reports without an id need a copy identity, but serializing the report
    # for every failed case makes large failure incidents quadratic.
    report_context = root.get("id") or hashlib.sha256(ET.tostring(root)).hexdigest()
    for result_index, result in enumerate(root.iter()):
        if _xml_local_name(result.tag) != "UnitTestResult":
            continue
        if deadline is not None and monotonic() > deadline:
            return failed, unverifiable, True
        result_start = result.get("startTime")
        if _rolling_timestamp_in_attempt(result_start, window) and (
            not result.get("endTime")
            or _rolling_timestamp_in_attempt(result.get("endTime"), window)
        ):
            if str(result.get("outcome") or "").lower() != "failed":
                continue
            # TRX executionId distinguishes repeats; computerName and TestRun id
            # distinguish matrix executions. Identical copied reports share context.
            identity = (
                "trx",
                report_context,
                result.get("executionId"),
                result_index,
                result.get("computerName"),
                result.get("testId"),
                result.get("testName"),
                result_start,
            )
            identity = hashlib.sha256(repr(identity).encode()).hexdigest()
            if identity in seen_failed_cases:
                continue
            seen_failed_cases.add(identity)
            failed += 1
        else:
            unverifiable += 1
    return failed, unverifiable, False


def _parse_junit_evidence(
    root, window, seen_failed_cases, deadline=None, monotonic=time.monotonic
):
    failed = 0
    unverifiable = 0
    suites = (
        [root]
        if _xml_local_name(root.tag) == "testsuite"
        else [
            element
            for element in root.iter()
            if _xml_local_name(element.tag) == "testsuite"
        ]
    )
    for suite_index, suite in enumerate(suites):
        suite_context = hashlib.sha256(ET.tostring(suite)).hexdigest()
        for case_index, case in enumerate(suite):
            if _xml_local_name(case.tag) != "testcase":
                continue
            if deadline is not None and monotonic() > deadline:
                return failed, unverifiable, True
            has_failure = any(
                _xml_local_name(child.tag) in ("failure", "error")
                for child in case
            )
            case_timestamp = case.get("timestamp")
            if _rolling_timestamp_in_attempt(case_timestamp, window):
                if not has_failure:
                    continue
                identity = (
                    "junit",
                    suite_context,
                    suite_index,
                    case_index,
                    tuple(sorted(case.attrib.items())),
                    case.get("classname"),
                    case.get("name"),
                    case_timestamp,
                )
                identity = hashlib.sha256(repr(identity).encode()).hexdigest()
                if identity in seen_failed_cases:
                    continue
                seen_failed_cases.add(identity)
                failed += 1
            else:
                unverifiable += 1
    return failed, unverifiable, False


class _RollingEvidenceLimitError(Exception):
    def __init__(self, reason):
        super().__init__(reason)
        self.reason = reason


class _RollingArtifactSizeLimitError(RuntimeError):
    pass


class _RollingArtifactGoneError(RuntimeError):
    pass


def _read_rolling_evidence_entry(package, entry, deadline, monotonic):
    if entry.file_size > ROLLING_EVIDENCE_MAX_ENTRY_BYTES:
        raise _RollingEvidenceLimitError("archive_entry_size_limit")
    chunks = []
    total = 0
    with package.open(entry) as stream:
        while True:
            if deadline is not None and monotonic() > deadline:
                raise _RollingEvidenceLimitError("collection_time_limit")
            chunk = stream.read(1024 * 1024)
            if not chunk:
                break
            total += len(chunk)
            if total > ROLLING_EVIDENCE_MAX_ENTRY_BYTES:
                raise _RollingEvidenceLimitError(
                    "archive_entry_size_limit"
                )
            chunks.append(chunk)
    return b"".join(chunks)


_ROLLING_AGGREGATE_PLATFORMS = ("ubuntu-latest", "windows-latest", "macos-latest")


def _rolling_test_log(name):
    return (isinstance(name, str) and name.lower().startswith("logs-")
            and name.lower() not in {"logs-runsheet", "logs-enumerate-tests-linux",
                                     "logs-enumerate-tests-windows", "logs-enumerate-tests-macos"})


def _rolling_aggregate_covers(marker, expected_artifacts):
    expected = marker.get("expected_sources")
    downloads = marker.get("downloads")
    sources = marker.get("sources")
    if (marker.get("expected_sources_known") is not True
            or not isinstance(expected, list) or not all(map(_rolling_test_log, expected))
            or len(set(expected)) != len(expected)
            or downloads != dict.fromkeys(_ROLLING_AGGREGATE_PLATFORMS, "success")
            or not isinstance(sources, list)):
        return False
    covered = {}
    names = set()
    for source in sources:
        if not isinstance(source, dict):
            return False
        artifact_id, name = source.get("id"), source.get("name")
        if (type(artifact_id) is not int or artifact_id <= 0 or not _rolling_test_log(name)
                or not name.endswith(tuple("-" + platform for platform in _ROLLING_AGGREGATE_PLATFORMS))
                or artifact_id in covered or name in names or source.get("covered") is not True):
            return False
        covered[artifact_id] = name
        names.add(name)
    return set(expected) <= names and all(covered.get(artifact_id) == name
                                          for artifact_id, name in expected_artifacts)


def _rolling_archive_marker(package, entries, name, deadline, monotonic):
    matches = [entry for entry in entries if entry.filename == name]
    if not matches:
        return None
    if len(matches) != 1 or matches[0].file_size > 1024 * 1024:
        return {}
    try:
        value = json.loads(_read_rolling_evidence_entry(package, matches[0], deadline, monotonic))
    except (ValueError, RecursionError):
        return {}
    return value if isinstance(value, dict) else {}


def classify_rolling_test_artifact(
    archive_bytes,
    run,
    artifact,
    *,
    deadline=None,
    monotonic=time.monotonic,
    max_uncompressed_bytes=ROLLING_EVIDENCE_MAX_UNCOMPRESSED_BYTES,
    seen_failed_cases=None,
    max_entries=ROLLING_EVIDENCE_MAX_ARCHIVE_ENTRIES,
    expected_artifacts=(),
):
    """Return compact failed-test evidence without retaining test identities."""
    uncompressed_bytes = 0
    failed = 0
    parsed_files = 0
    unverifiable = 0
    incomplete = []
    entry_count = 0
    attempt_label_verified = False
    if seen_failed_cases is None:
        seen_failed_cases = set()
    window = _rolling_attempt_window(run)
    if window is None:
        return {
            "kind": "other",
            "reason": "missing_attempt_window",
            "failed_test_cases": 0,
            "artifact_id": artifact.get("id"),
            "artifact_name": artifact.get("name"),
            "archive_entries": entry_count,
        }
    artifact_in_window = _rolling_timestamp_in_attempt(
        artifact.get("created_at"),
        window,
    )
    if not artifact_in_window:
        return {
            "kind": "other", "reason": "artifact_outside_attempt",
            "failed_test_cases": 0, "artifact_id": artifact.get("id"),
            "artifact_name": artifact.get("name"),
        }
    if len(archive_bytes) > ROLLING_EVIDENCE_MAX_COMPRESSED_BYTES:
        return {
            "kind": "other",
            "reason": "archive_size_limit",
            "failed_test_cases": 0,
            "artifact_id": artifact.get("id"),
            "artifact_name": artifact.get("name"),
        }
    try:
        with zipfile.ZipFile(io.BytesIO(archive_bytes)) as package:
            entries = package.infolist()
            entry_count = len(entries)
            if entry_count > max_entries:
                return {
                    "kind": "other",
                    "reason": "archive_entry_limit",
                    "archive_entries": entry_count,
                    "failed_test_cases": 0,
                    "artifact_id": artifact.get("id"),
                    "artifact_name": artifact.get("name"),
                }
            uncompressed_bytes = sum(entry.file_size for entry in entries)
            if uncompressed_bytes > max_uncompressed_bytes:
                return {
                    "kind": "other",
                    "reason": "archive_uncompressed_size_limit",
                    "failed_test_cases": 0,
                    "artifact_id": artifact.get("id"),
                    "artifact_name": artifact.get("name"),
                }
            is_aggregate = _rolling_artifact_priority(artifact) == 0
            multiple_attempts = run.get("latest_attempt", 1) > 1
            # Workflow markers such as {"runId":"123","runAttempt":2} distinguish
            # reruns inside the timestamp tolerance; result timestamps still have to match.
            marker = _rolling_archive_marker(
                package, entries, "ci-health-aggregate.json" if is_aggregate else "test-artifact-metadata.json",
                deadline, monotonic)
            rejection = None
            if is_aggregate:
                if (not marker or type(marker.get("version")) is not int or marker["version"] != 1
                        or type(marker.get("run_id")) is not int or type(marker.get("attempt")) is not int):
                    rejection = "unverifiable_provenance" if multiple_attempts or marker is not None else None
                    incomplete.append("unverifiable_provenance")
                elif (marker["run_id"], marker["attempt"]) != (run["id"], run["initial_attempt"]):
                    rejection = "unverifiable_provenance"
                else:
                    attempt_label_verified = True
                    if not _rolling_aggregate_covers(marker, expected_artifacts):
                        incomplete.append("unverifiable_provenance")
            elif marker is None:
                if multiple_attempts:
                    rejection = "unverifiable_provenance"
            else:
                run_key, attempt = marker.get("runId"), marker.get("runAttempt")
                if (("runId" in marker and not isinstance(run_key, str))
                        or ("runAttempt" in marker and (type(attempt) is not int or attempt <= 0))
                        or (run_key is None and attempt is None)
                        or (multiple_attempts and (run_key is None or attempt is None))):
                    rejection = "unverifiable_provenance"
                elif ((run_key is not None and run_key != str(run["id"]))
                        or (attempt is not None and attempt != run["initial_attempt"])):
                    rejection = "artifact_outside_attempt"
                else:
                    attempt_label_verified = run_key is not None and attempt is not None
            if rejection:
                return {
                    "kind": "other",
                    "reason": rejection,
                    "failed_test_cases": 0,
                    "artifact_id": artifact.get("id"),
                    "artifact_name": artifact.get("name"),
                    "uncompressed_bytes": uncompressed_bytes,
                    "archive_entries": entry_count,
                }
            for entry in entries:
                lower_name = entry.filename.lower()
                if entry.is_dir():
                    continue
                if not (
                    lower_name.endswith(".trx")
                    or lower_name.endswith(".xml")
                ):
                    continue
                try:
                    root = ET.fromstring(
                        _read_rolling_evidence_entry(
                            package,
                            entry,
                            deadline,
                            monotonic,
                        )
                    )
                except ET.ParseError:
                    incomplete.append("malformed_result")
                    continue
                root_name = _xml_local_name(root.tag)
                if root_name == "TestRun":
                    file_failed, file_unverifiable, limited = _parse_trx_evidence(
                        root,
                        window,
                        seen_failed_cases,
                        deadline,
                        monotonic,
                    )
                elif root_name in ("testsuite", "testsuites"):
                    file_failed, file_unverifiable, limited = _parse_junit_evidence(
                        root,
                        window,
                        seen_failed_cases,
                        deadline,
                        monotonic,
                    )
                else:
                    if lower_name.endswith(".trx"):
                        incomplete.append("malformed_result")
                    continue
                parsed_files += 1
                failed += file_failed
                unverifiable += file_unverifiable
                if limited:
                    raise _RollingEvidenceLimitError("collection_time_limit")
            if deadline is not None and monotonic() > deadline:
                raise _RollingEvidenceLimitError("collection_time_limit")
    except _RollingEvidenceLimitError as error:
        incomplete.append(error.reason)
    except zipfile.BadZipFile:
        incomplete.append("malformed_archive")
    except (NotImplementedError, RuntimeError):
        incomplete.append("malformed_archive")
    if unverifiable:
        incomplete.append("unverifiable_provenance")
    if failed:
        kind = "test"
        reason = "structured_failed_test"
    elif incomplete:
        kind = "other"
        reason = incomplete[0]
    elif parsed_files:
        kind = "other"
        reason = "no_failed_test"
    else:
        kind = "other"
        reason = "no_recognized_result_files"
    return {
        "kind": kind,
        "reason": reason,
        "failed_test_cases": failed,
        "artifact_id": artifact.get("id"),
        "artifact_name": artifact.get("name"),
        "parsed_files": parsed_files,
        "uncompressed_bytes": uncompressed_bytes,
        "archive_entries": entry_count,
        "incomplete_reasons": sorted(set(incomplete)),
        "failed_test_cases_lower_bound": bool(incomplete),
        "valid_aggregate": parsed_files > 0 and not incomplete,
        "attempt_label_verified": attempt_label_verified,
    }


def _rolling_test_evidence_cache_key(run):
    identity = run.get("identity") or f"github:{run['id']}"
    return f"{identity}:{run['initial_attempt']}"


def _rolling_artifact_identity(artifacts, run):
    metadata_values = [
        json.dumps(
            artifact.get("workflow_run"),
            sort_keys=True,
            separators=(",", ":"),
        )
        for artifact in artifacts
    ]
    workflow_metadata = sorted(set(metadata_values))
    workflow_metadata_indices = {
        value: index for index, value in enumerate(workflow_metadata)
    }
    attempt_window = _rolling_attempt_window(run)
    artifact_rows = [
        [
            artifact.get("id"),
            artifact.get("name"),
            artifact.get("size_in_bytes"),
            artifact.get("created_at"),
            artifact.get("updated_at"),
            artifact.get("expired"),
            artifact.get("digest"),
            workflow_metadata_indices[metadata],
            _rolling_timestamp_in_attempt(
                artifact.get("created_at"), attempt_window
            ),
        ]
        for artifact, metadata in zip(artifacts, metadata_values)
    ]
    artifact_rows.sort(
        key=lambda row: json.dumps(row, separators=(",", ":"))
    )
    metadata = json.dumps(
        {
            "workflow_run_metadata": [
                json.loads(metadata) for metadata in workflow_metadata
            ],
            "artifacts": artifact_rows,
        },
        sort_keys=True,
        separators=(",", ":"),
    )
    return "sha256:" + hashlib.sha256(metadata.encode()).hexdigest()


def _rolling_cached_artifact_identity(identity):
    if isinstance(identity, str) and identity.startswith("{"):
        # Legacy cache identities used these exact canonical metadata bytes.
        return "sha256:" + hashlib.sha256(identity.encode()).hexdigest()
    return identity


def _rolling_artifact_priority(artifact):
    name = str(artifact.get("name") or "").lower()
    if name == "all-testresults":
        return 0
    if name.startswith("logs-"):
        return 1
    return 99


def _select_rolling_test_artifacts(run, artifacts):
    window = _rolling_attempt_window(run)
    if window is None:
        return [], "missing_attempt_window"
    matching = []
    expired = False
    for artifact in artifacts:
        workflow_run = artifact.get("workflow_run") or {}
        if workflow_run.get("id") not in (None, run.get("id")):
            continue
        priority = _rolling_artifact_priority(artifact)
        if priority == 99 or (
            run.get("workflow") == "tests-outerloop.yml" and priority == 0
        ):
            continue
        if artifact.get("expired"):
            expired = True
        matching.append(artifact)
    if not matching:
        return [], "expired_artifact" if expired else "missing_artifact"
    matching.sort(
        key=lambda artifact: (
            _rolling_artifact_priority(artifact),
            artifact.get("created_at") or "",
            artifact.get("id") or 0,
        )
    )
    return matching, None


def _rolling_evidence_needs_retry(record, run, now, force_full):
    if force_full:
        return True
    if record.get("retry_count", 0) >= 3:
        return False
    # A quota reset can consume the inspection budget even for an old run.
    # Retry on the next refresh, including partial test results, rather than
    # treating the time limit as proof the artifact contains no more evidence.
    if (record.get("reason") == "collection_time_limit"
            or "collection_time_limit" in (record.get("incomplete_reasons") or [])):
        return True
    if record.get("reason") not in {
        "missing_artifact", "expired_artifact", "artifact_outside_attempt",
        "unverifiable_provenance", "missing_attempt_window",
    }:
        return False
    completed_at = _parse(run.get("initial_completed_at"))
    if completed_at is None:
        return False
    return _parse(now) - completed_at < dt.timedelta(hours=24)


def _rolling_test_evidence_cache(attempts):
    return {
        "schema_version": ROLLING_TEST_EVIDENCE_CACHE_SCHEMA_VERSION,
        "parser_version": ROLLING_EVIDENCE_PARSER_VERSION,
        "selection_policy_version": ROLLING_ARTIFACT_SELECTION_POLICY_VERSION,
        "attempts": {key: attempts[key] for key in sorted(attempts)},
    }


def _rolling_incomplete_evidence_reasons(evidence):
    reasons = set(evidence.get("incomplete_reasons") or ())
    if evidence["reason"] in {"missing_artifact", "expired_artifact", "artifact_outside_attempt"}:
        reasons.add(evidence["reason"])
    return reasons


def _rolling_evidence_matches_attempt(evidence, run):
    return (all(evidence.get(field) == run.get(field) for field in
                ("identity", "created_at", "initial_attempt", "initial_started_at", "initial_completed_at"))
            and (evidence.get("attempt_label_verified") is True
                 or (evidence.get("latest_attempt") or 1) == run.get("latest_attempt", 1)))


def _retain_rolling_test_failures(evidence, previous, run, reasons):
    if (previous and previous.get("kind") == "test"
            and previous["failed_test_cases"] > evidence["failed_test_cases"]
            and _rolling_evidence_matches_attempt(previous, run)):
        # Both inspections may include the same test cases, so never add the counts.
        return {**evidence, "kind": "test", "reason": previous["reason"],
                "failed_test_cases": previous["failed_test_cases"],
                "attempt_label_verified": previous.get("attempt_label_verified") is True,
                "failed_test_cases_lower_bound": True, "incomplete_reasons": sorted(reasons)}
    return evidence


def build_rolling_test_evidence(
    runs,
    config,
    now,
    cache,
    list_artifacts,
    download_artifact,
    *,
    force_full=False,
    checkpoint=None,
    metrics=None,
    collection_checkpoint=None,
    refresh_dates=None,
):
    """Classify counted first-attempt failures using artifacts from that attempt.

    Reuse evidence for unchanged attempts, but recheck refreshed runs because
    artifacts can arrive late or expire. Only the compact classification is
    retained; a missing artifact does not change whether the run was counted.
    """
    config = validate_rolling_config(config)
    diagnostic_lane_ids = _rolling_diagnostic_lane_ids(config)
    active_dates = set(_rolling_dates(now, _rolling_source_retention_days(config)))
    selected = [
        run
        for run in runs
        if run.get("lane_id") in diagnostic_lane_ids
        and run.get("counted")
        and run.get("initial_conclusion") == "failure"
        and _day(run.get("created_at")) in active_dates
    ]
    compatible_cache = (
        isinstance(cache, dict)
        and cache.get("schema_version")
        == ROLLING_TEST_EVIDENCE_CACHE_SCHEMA_VERSION
        and cache.get("parser_version") == ROLLING_EVIDENCE_PARSER_VERSION
        and cache.get("selection_policy_version")
        == ROLLING_ARTIFACT_SELECTION_POLICY_VERSION
    )
    cached_attempts = dict(cache.get("attempts") or {}) if compatible_cache else {}
    attempts = {}
    list_requests = 0
    download_requests = 0
    cache_hits = 0
    reused_without_listing = 0
    cache_miss_reasons = defaultdict(int)
    artifact_list_seconds = 0.0
    artifact_download_seconds = 0.0
    artifact_parse_seconds = 0.0
    for run in selected:
        key = _rolling_test_evidence_cache_key(run)
        cached = cached_attempts.get(key)
        latest_attempt = run.get("latest_attempt", 1)
        rerun_changed = cached is not None and (cached.get("latest_attempt") or 1) != latest_attempt
        if rerun_changed and cached.get("attempt_label_verified") is not True:
            # A previously unlabelled archive is no longer sufficient once the
            # run has another attempt inside the timestamp tolerance.
            cached = None
        carried = run.get("source_refresh") is not None
        untouched = (not force_full and refresh_dates is not None
                     and _day(run.get("created_at"))
                     not in _rolling_lane_refresh_dates(refresh_dates, run.get("lane_id")))
        if (cached and not rerun_changed and (carried or untouched) and all(
                cached.get(field) == run.get(field) for field in (
                    "identity", "created_at", "lane_id", "initial_started_at", "initial_completed_at"
                ))):
            attempts[key] = cached
            cache_hits += 1
            reused_without_listing += 1
            continue
        progress_name = f"evidence-progress/{key.replace(':', '-')}.json"
        progress = collection_checkpoint.load(progress_name) if collection_checkpoint else None
        run_identity = _rolling_json_digest(run)
        if progress is not None and progress.get("run_identity") != run_identity:
            raise ValueError(f"incompatible evidence checkpoint for {key}")
        if progress is not None and progress.get("complete") is not None:
            attempts[key] = progress["complete"]
            cache_hits += 1
            continue
        if progress is None:
            if carried:
                # The run was absent from a fresh listing and may have been
                # deleted. It still counts as a failure, but there is no
                # verified artifact to classify it by.
                artifacts = []
            else:
                list_requests += 1
                artifact_list_started = time.perf_counter()
                artifacts = list_artifacts(run)
                artifact_list_seconds += time.perf_counter() - artifact_list_started
            progress = {"run_identity": run_identity, "artifacts": artifacts, "inspections": []}
            if collection_checkpoint is not None:
                collection_checkpoint.save(progress_name, progress)
        else:
            artifacts = progress["artifacts"]
        if not isinstance(artifacts, list):
            raise ValueError(f"artifact list for run {run['id']} is invalid")
        eligible_artifacts, reason = _select_rolling_test_artifacts(run, artifacts)
        available_logs = [(artifact.get("id"), artifact["name"]) for artifact in eligible_artifacts
                          if _rolling_test_log(artifact.get("name")) and not artifact.get("expired")
                          and _rolling_timestamp_in_attempt(artifact.get("created_at"), _rolling_attempt_window(run))]
        artifact_identity = _rolling_artifact_identity(eligible_artifacts, run)
        if cached and (
            not force_full
            and not rerun_changed
            and (cached.get("latest_attempt") is not None or cached.get("selection_tier") != "all-testresults")
            and _rolling_cached_artifact_identity(cached.get("artifact_identity")) == artifact_identity
            and cached.get("initial_started_at") == run.get("initial_started_at")
            and cached.get("initial_completed_at") == run.get("initial_completed_at")
            and not _rolling_evidence_needs_retry(cached, run, now, force_full)
        ):
            # The cache key and artifact check identify the same run attempt,
            # even if its diagnostics lane has been renamed.
            attempts[key] = {**cached, "artifact_identity": artifact_identity, "lane_id": run["lane_id"]}
            if collection_checkpoint is not None:
                progress["complete"] = attempts[key]
                collection_checkpoint.save(progress_name, progress)
            cache_hits += 1
            continue
        if not compatible_cache:
            cache_miss_reason = "cache_incompatible"
        elif not cached:
            cache_miss_reason = "attempt_not_cached"
        elif force_full:
            cache_miss_reason = "forced_full"
        elif rerun_changed:
            cache_miss_reason = "latest_attempt_changed"
        elif _rolling_cached_artifact_identity(cached.get("artifact_identity")) != artifact_identity:
            cache_miss_reason = "artifact_identity_changed"
        elif (
            cached.get("initial_started_at") != run.get("initial_started_at")
            or cached.get("initial_completed_at")
            != run.get("initial_completed_at")
        ):
            cache_miss_reason = "attempt_window_changed"
        else:
            cache_miss_reason = "negative_evidence_retry"
        cache_miss_reasons[cache_miss_reason] += 1
        retry_count = (
            cached.get("retry_count", 0) + 1
            if cached and _rolling_cached_artifact_identity(cached.get("artifact_identity")) == artifact_identity
            else 1
        )
        if not eligible_artifacts:
            evidence = {
                "kind": "other",
                "reason": reason,
                "failed_test_cases": 0,
            }
        else:
            consumed_seconds = progress.get("consumed_seconds", 0)
            if (progress.get("download_interrupted")
                    and consumed_seconds >= ROLLING_EVIDENCE_MAX_SECONDS):
                raise RuntimeError(f"artifact inspection budget exhausted for {key}")
            evidence_started = time.monotonic() - consumed_seconds
            downloaded_bytes = 0
            uncompressed_bytes = 0
            checked = []
            other_results = []
            evidence = None
            failed_test_cases = 0
            log_attempt_labels_verified = True
            seen_failed_cases = set()
            archive_entries = 0
            selection_tier = "logs"
            fallback_started = False
            rejected_aggregates = []
            best_aggregate = None
            for artifact_index, artifact in enumerate(eligible_artifacts):
                is_aggregate = _rolling_artifact_priority(artifact) == 0
                if not is_aggregate and not _rolling_test_log(artifact.get("name")):
                    continue
                if not is_aggregate and not fallback_started:
                    rejected_aggregates = other_results
                    other_results = []
                    fallback_started = True
                if artifact.get("expired"):
                    other_results.append({
                        "kind": "other", "reason": "expired_artifact",
                        "failed_test_cases": 0,
                    })
                    continue
                if not _rolling_timestamp_in_attempt(
                    artifact.get("created_at"), _rolling_attempt_window(run)
                ):
                    other_results.append({
                        "kind": "other", "reason": "artifact_outside_attempt",
                        "failed_test_cases": 0,
                    })
                    continue
                if not is_aggregate and selection_tier == "all-testresults":
                    continue
                if is_aggregate:
                    # Only one valid aggregate can be authoritative.
                    seen_failed_cases = set()
                size = artifact.get("size_in_bytes")
                inspection = next(
                    (row for row in progress["inspections"] if row["index"] == artifact_index),
                    None,
                )
                if not isinstance(size, int) or size < 0:
                    raise ValueError(
                        f"invalid artifact size metadata for run {run['id']}"
                    )
                if (inspection is None
                        and downloaded_bytes + size > ROLLING_EVIDENCE_MAX_COMPRESSED_BYTES):
                    other_results.append(
                        {
                            "kind": "other",
                            "reason": "archive_size_limit",
                            "failed_test_cases": 0,
                            "artifact_id": artifact.get("id"),
                            "artifact_name": artifact.get("name"),
                        }
                    )
                    continue
                deadline = evidence_started + ROLLING_EVIDENCE_MAX_SECONDS
                if time.monotonic() > deadline and inspection is None:
                    if progress.get("download_interrupted"):
                        raise RuntimeError(f"artifact inspection budget exhausted for {key}")
                    other_results.append(
                        {
                            "kind": "other",
                            "reason": "collection_time_limit",
                            "failed_test_cases": 0,
                        }
                    )
                    break
                if inspection is not None:
                    result = dict(inspection["result"])
                    downloaded_bytes = inspection["downloaded_bytes"]
                    uncompressed_bytes = inspection["uncompressed_bytes"]
                    archive_entries = inspection["archive_entries"]
                    seen_failed_cases.update(inspection["new_failed_cases"])
                else:
                    result = None
                if result is None:
                    download_requests += 1
                    prior_failed_cases = set(seen_failed_cases) if collection_checkpoint else None
                    download_started = time.perf_counter()
                    try:
                        archive_bytes = download_artifact(
                            artifact,
                            deadline,
                            ROLLING_EVIDENCE_MAX_COMPRESSED_BYTES
                            - downloaded_bytes,
                        )
                    except _RollingArtifactGoneError:
                        other_results.append({
                            "kind": "other",
                            "reason": "missing_artifact",
                            "failed_test_cases": 0,
                            "artifact_id": artifact.get("id"),
                            "artifact_name": artifact.get("name"),
                        })
                        continue
                    except _RollingArtifactSizeLimitError:
                        other_results.append(
                            {
                                "kind": "other",
                                "reason": "archive_size_limit",
                                "failed_test_cases": 0,
                                "artifact_id": artifact.get("id"),
                                "artifact_name": artifact.get("name"),
                            }
                        )
                        break
                    except Exception:
                        if collection_checkpoint is not None:
                            progress["consumed_seconds"] = time.monotonic() - evidence_started
                            progress["download_interrupted"] = True
                            collection_checkpoint.save(progress_name, progress)
                        raise
                    finally:
                        artifact_download_seconds += (
                            time.perf_counter() - download_started
                        )
                    if not isinstance(archive_bytes, bytes):
                        raise ValueError(
                            f"artifact download for run {run['id']} did not return bytes"
                        )
                    if time.monotonic() > deadline:
                        other_results.append(
                            {
                                "kind": "other",
                                "reason": "collection_time_limit",
                                "failed_test_cases": 0,
                            }
                        )
                        break
                    if (
                        downloaded_bytes + len(archive_bytes)
                        > ROLLING_EVIDENCE_MAX_COMPRESSED_BYTES
                    ):
                        other_results.append(
                            {
                                "kind": "other",
                                "reason": "archive_size_limit",
                                "failed_test_cases": 0,
                                "artifact_id": artifact.get("id"),
                                "artifact_name": artifact.get("name"),
                            }
                        )
                        break
                    downloaded_bytes += len(archive_bytes)
                    parse_started = time.perf_counter()
                    result = classify_rolling_test_artifact(
                        archive_bytes,
                        run,
                        artifact,
                        deadline=deadline,
                        monotonic=time.monotonic,
                        max_uncompressed_bytes=(
                            ROLLING_EVIDENCE_MAX_UNCOMPRESSED_BYTES
                            - uncompressed_bytes
                        ),
                        seen_failed_cases=seen_failed_cases,
                        max_entries=ROLLING_EVIDENCE_MAX_ARCHIVE_ENTRIES - archive_entries,
                        expected_artifacts=available_logs,
                    )
                    artifact_parse_seconds += time.perf_counter() - parse_started
                    uncompressed_bytes += result.get("uncompressed_bytes", 0)
                    archive_entries += result.get("archive_entries", 0)
                    if collection_checkpoint is not None:
                        progress["inspections"].append({
                            "index": artifact_index, "result": result,
                            "downloaded_bytes": downloaded_bytes,
                            "uncompressed_bytes": uncompressed_bytes,
                            "archive_entries": archive_entries,
                            "new_failed_cases": sorted(seen_failed_cases - prior_failed_cases),
                        })
                        progress["consumed_seconds"] = time.monotonic() - evidence_started
                        progress["download_interrupted"] = False
                        collection_checkpoint.save(progress_name, progress)
                checked.append(artifact.get("id"))
                if is_aggregate:
                    if result.get("valid_aggregate"):
                        selection_tier = "all-testresults"
                        evidence = result
                        other_results = []
                        break
                    if result["kind"] == "test" and (best_aggregate is None
                            or result["failed_test_cases"] > best_aggregate["failed_test_cases"]):
                        best_aggregate = result
                    # Reject the invalid aggregate as a tier, not as a source to
                    # combine with fallback results. Reset copy deduplication.
                    seen_failed_cases = set()
                    rejected = dict(result)
                    rejected["kind"] = "other"
                    rejected["failed_test_cases"] = 0
                    rejected["reason"] = (result.get("incomplete_reasons") or [result["reason"]])[0]
                    other_results.append(rejected)
                    continue
                if result["reason"] in {
                    "archive_uncompressed_size_limit", "archive_entry_limit",
                    "archive_entry_size_limit", "collection_time_limit",
                } and result["kind"] != "test":
                    other_results.append(result)
                    break
                if result["kind"] == "test":
                    failed_test_cases += result["failed_test_cases"]
                    log_attempt_labels_verified &= result.get("attempt_label_verified") is True
                    evidence = dict(result)
                    evidence["failed_test_cases"] = failed_test_cases
                    evidence["attempt_label_verified"] = log_attempt_labels_verified
                    if result.get("incomplete_reasons"):
                        other_results.append(result)
                    continue
                other_results.append(result)
            if evidence is None:
                priority = {
                    "collection_time_limit": 0,
                    "archive_size_limit": 1,
                    "archive_uncompressed_size_limit": 1,
                    "archive_entry_limit": 1,
                    "archive_entry_size_limit": 1,
                    "invalid_artifact_metadata": 2,
                    "unverifiable_provenance": 3,
                    "malformed_archive": 4,
                    "malformed_result": 5,
                    "no_recognized_result_files": 5,
                    "no_failed_test": 6,
                }
                evidence = min(
                    other_results or rejected_aggregates,
                    key=lambda result: priority.get(result["reason"], 5),
                    default={"kind": "other", "reason": "missing_artifact", "failed_test_cases": 0},
                )
            if selection_tier != "all-testresults":
                if best_aggregate is not None and best_aggregate["failed_test_cases"] > evidence["failed_test_cases"]:
                    evidence = dict(best_aggregate)
                other_results.extend(rejected_aggregates)
            evidence["artifacts_checked"] = checked
            evidence["selection_tier"] = selection_tier
            evidence["rejected_aggregate_reasons"] = sorted({
                result["reason"] for result in rejected_aggregates
            })
            incomplete_reasons = sorted({
                reason
                for result in other_results
                for reason in (
                    result.get("incomplete_reasons") or [result["reason"]]
                )
                if reason != "no_failed_test"
            })
            evidence["incomplete_reasons"] = incomplete_reasons
            evidence["failed_test_cases_lower_bound"] = bool(incomplete_reasons)
        incomplete_reasons = _rolling_incomplete_evidence_reasons(evidence)
        if (cached and cached.get("kind") == "test"
                and _rolling_evidence_matches_attempt(cached, run)):
            listed_ids = {artifact.get("id") for artifact in eligible_artifacts}
            missing_reasons = _rolling_incomplete_evidence_reasons(cached) & {"missing_artifact", "expired_artifact"}
            if set(cached.get("artifacts_checked", ())) - listed_ids - {None}:
                missing_reasons.add("missing_artifact")
            # The cached checks now describe only the surviving archives.
            if missing_reasons and (evidence.get("selection_tier") != "all-testresults"
                                    or evidence["failed_test_cases"] < cached["failed_test_cases"]):
                incomplete_reasons.update(missing_reasons)
                evidence.update(failed_test_cases_lower_bound=True, incomplete_reasons=sorted(incomplete_reasons))
        if incomplete_reasons:
            evidence = _retain_rolling_test_failures(evidence, cached, run, incomplete_reasons)
        evidence.update(
            {
                "run_id": run["id"],
                "identity": run.get("identity"),
                "lane_id": run["lane_id"],
                "created_at": run["created_at"],
                "initial_attempt": run["initial_attempt"],
                "latest_attempt": latest_attempt,
                "initial_started_at": run.get("initial_started_at"),
                "initial_completed_at": run.get("initial_completed_at"),
                "observed_at": _parse(now).isoformat(),
                "retry_count": retry_count,
                "artifact_identity": artifact_identity,
                "selection_policy_version": ROLLING_ARTIFACT_SELECTION_POLICY_VERSION,
                "parser_version": ROLLING_EVIDENCE_PARSER_VERSION,
            }
        )
        attempts[key] = evidence
        if collection_checkpoint is not None:
            progress["complete"] = evidence
            collection_checkpoint.save(progress_name, progress)
        if checkpoint is not None:
            checkpoint(_rolling_test_evidence_cache(attempts))
    if metrics is not None:
        incomplete_reason_counts = Counter(
            reason
            for attempt in attempts.values()
            for reason in attempt.get("incomplete_reasons", [])
        )
        metrics.update(
            {
                "selected_failed_runs": len(selected),
                "cache_hits": cache_hits,
                "reused_without_listing": reused_without_listing,
                "cache_misses": sum(cache_miss_reasons.values()),
                "cache_miss_reasons": dict(sorted(cache_miss_reasons.items())),
                "artifact_list_requests": list_requests,
                "artifact_list_seconds": round(artifact_list_seconds, 3),
                "artifact_downloads": download_requests,
                "artifact_download_seconds": round(
                    artifact_download_seconds, 3
                ),
                "artifact_parse_seconds": round(artifact_parse_seconds, 3),
                "lower_bound_attempts": sum(
                    bool(attempt.get("failed_test_cases_lower_bound"))
                    for attempt in attempts.values()
                ),
                "incomplete_reason_counts": dict(
                    sorted(incomplete_reason_counts.items())
                ),
            }
        )
    summaries = [
        {
            "id": run["id"],
            "identity": run.get("identity"),
            "lane_id": run["lane_id"],
            "workflow": run.get("workflow"),
            "created_at": run["created_at"],
            "initial_attempt": run["initial_attempt"],
            "failure_evidence": attempts[_rolling_test_evidence_cache_key(run)],
        }
        for run in selected
    ]
    return (
        {"runs": summaries},
        _rolling_test_evidence_cache(
            {
                _rolling_test_evidence_cache_key(run): attempts[
                    _rolling_test_evidence_cache_key(run)
                ]
                for run in selected
            }
        ),
    )


def _rolling_diagnostic_lane_ids(config):
    lane_ids = [
        lane["id"]
        for lane in config["lanes"]
        if lane.get("provider") == "github-actions" and lane.get("diagnostics")
    ]
    if not lane_ids:
        lane_ids.append(config["diagnostics_lane"])
    return lane_ids


def _rolling_classification_cache(attempts, evidence_jobs):
    return {
        "schema_version": ROLLING_CLASSIFICATION_CACHE_SCHEMA_VERSION,
        "parser_version": ROLLING_EVIDENCE_PARSER_VERSION,
        "attempts": {key: attempts[key] for key in sorted(attempts)},
        "evidence_jobs": {
            key: evidence_jobs[key] for key in sorted(evidence_jobs)
        },
    }


def build_rolling_job_summary(
    runs,
    config,
    now,
    cache,
    fetch_jobs,
    fetch_job_log=None,
    max_workers=4,
    checkpoint=None,
    metrics=None,
):
    config = validate_rolling_config(config)
    if max_workers < 1:
        raise ValueError("rolling job collection max_workers must be positive")
    diagnostics_lane_ids = _rolling_diagnostic_lane_ids(config)
    window_dates = set(_rolling_dates(now, config["rolling_window_days"] * 2))
    cache_schema = cache.get("schema_version")
    cache_parser = cache.get("parser_version")
    attempts = (
        dict(cache.get("attempts") or {})
        if cache_schema in (None, ROLLING_CLASSIFICATION_CACHE_SCHEMA_VERSION)
        else {}
    )
    evidence_jobs = (
        dict(cache.get("evidence_jobs") or {})
        if cache_schema in (None, ROLLING_CLASSIFICATION_CACHE_SCHEMA_VERSION)
        and cache_parser in (None, ROLLING_EVIDENCE_PARSER_VERSION)
        else {}
    )
    selected = [
        run
        for run in runs
        if (run.get("lane_id") or _assign_configured_lane(run, config))
        in diagnostics_lane_ids
        and run.get("counted")
        and run.get("initial_conclusion") == "failure"
        and _day(run.get("created_at")) in window_dates
    ]
    missing = []
    for run in selected:
        attempt_key = f"{run['id']}:{run['initial_attempt']}"
        if attempt_key not in attempts:
            missing.append((attempt_key, run))
    if metrics is not None:
        metrics["attempt_cache_hits"] = len(selected) - len(missing)
        metrics["attempt_fetches"] = len(missing)

    if missing:
        worker_count = min(max_workers, len(missing))
        with ThreadPoolExecutor(max_workers=worker_count) as pool:
            futures = [
                (attempt_key, run, pool.submit(fetch_jobs, run))
                for attempt_key, run in missing
            ]
            for attempt_key, run, future in futures:
                try:
                    attempts[attempt_key] = _compact_failed_jobs(future.result())
                    if checkpoint is not None:
                        checkpoint(
                            _rolling_classification_cache(attempts, evidence_jobs)
                        )
                except Exception as exc:
                    raise RuntimeError(
                        f"failed to fetch jobs for run {run['id']} "
                        f"attempt {run['initial_attempt']}: {exc}"
                    ) from exc
    if fetch_job_log is not None:
        missing_evidence = []
        positive_hits = 0
        negative_hits = 0
        expired_negatives = 0
        for run in selected:
            attempt_key = f"{run['id']}:{run['initial_attempt']}"
            for job in attempts[attempt_key]:
                evidence_key = f"{attempt_key}:{job['id']}"
                cached_evidence = evidence_jobs.get(evidence_key)
                expired_negative = False
                if cached_evidence and not cached_evidence.get("available"):
                    observed_at = _parse(cached_evidence.get("observed_at"))
                    expired_negative = (
                        observed_at is None
                        or _parse(now) - observed_at >= dt.timedelta(hours=24)
                    )
                    if expired_negative:
                        expired_negatives += 1
                    else:
                        negative_hits += 1
                elif cached_evidence:
                    positive_hits += 1
                if cached_evidence is None or expired_negative:
                    missing_evidence.append((evidence_key, run, job))
        if metrics is not None:
            metrics["evidence_positive_hits"] = positive_hits
            metrics["evidence_negative_hits"] = negative_hits
            metrics["evidence_expired_negatives"] = expired_negatives
            metrics["evidence_log_fetches"] = len(missing_evidence)
        if missing_evidence:
            worker_count = min(max_workers, len(missing_evidence))
            with ThreadPoolExecutor(max_workers=worker_count) as pool:
                futures = [
                    (
                        evidence_key,
                        run,
                        job,
                        pool.submit(fetch_job_log, run, job),
                    )
                    for evidence_key, run, job in missing_evidence
                ]
                for evidence_key, run, job, future in futures:
                    try:
                        summary = _summarize_rolling_job_log(
                            future.result()
                        )
                        if not summary["available"]:
                            summary["observed_at"] = _parse(now).isoformat()
                        evidence_jobs[evidence_key] = summary
                        if checkpoint is not None:
                            checkpoint(
                                _rolling_classification_cache(
                                    attempts,
                                    evidence_jobs,
                                )
                            )
                    except Exception as exc:
                        raise RuntimeError(
                            f"failed to fetch log for run {run['id']} "
                            f"attempt {run['initial_attempt']} job {job['id']}: {exc}"
                        ) from exc
    summaries = []
    for run in selected:
        lane_id = run.get("lane_id") or _assign_configured_lane(run, config)
        attempt_key = f"{run['id']}:{run['initial_attempt']}"
        jobs = attempts[attempt_key]
        categories = sorted({_classify_rolling_job(job) for job in jobs})
        job_evidence = {
            job["id"]: evidence_jobs[f"{attempt_key}:{job['id']}"]
            for job in jobs
            if f"{attempt_key}:{job['id']}" in evidence_jobs
        }
        summaries.append(
            {
                "id": run["id"],
                "identity": run.get("identity"),
                "lane_id": lane_id,
                "workflow": run.get("workflow"),
                "created_at": run["created_at"],
                "initial_attempt": run["initial_attempt"],
                "categories": categories or ["workflow"],
                "jobs": jobs,
                "failure_evidence": classify_rolling_failure_evidence(
                    jobs,
                    job_evidence,
                ),
            }
        )
    active_keys = {f"{run['id']}:{run['initial_attempt']}" for run in selected}
    active_evidence_keys = {
        f"{attempt_key}:{job['id']}"
        for attempt_key in active_keys
        for job in attempts[attempt_key]
        if f"{attempt_key}:{job['id']}" in evidence_jobs
    }
    return (
        {"now": now, "runs": summaries},
        _rolling_classification_cache(
            {key: attempts[key] for key in active_keys},
            {key: evidence_jobs[key] for key in active_evidence_keys},
        ),
    )


def collect_rolling_job_summaries(
    runs_path,
    cache_path,
    out_path,
    now,
    config_path=None,
    fetch_jobs=None,
    fetch_job_log=None,
    metrics=None,
):
    runs = _load_json(runs_path)
    config = _load_rolling_config(config_path)
    cache_path = Path(cache_path)
    cache = _load_json(cache_path) if cache_path.exists() else {}
    if fetch_jobs is None:
        raise ValueError("rolling job collection requires a jobs fetcher")
    output, updated_cache = build_rolling_job_summary(
        runs,
        config,
        now,
        cache,
        fetch_jobs,
        fetch_job_log=fetch_job_log,
        checkpoint=lambda value: _write_json_atomic(cache_path, value),
        metrics=metrics,
    )
    _write_json_atomic(cache_path, updated_cache)
    _write_json(out_path, output)
    return output


def _collector_failure_detail(result):
    return _collector_redact(
        getattr(result, "stderr", None)
        or getattr(result, "stdout", None)
        or ""
    ).strip()


def _redact_credentials(value):
    text = value.decode("utf-8", "replace") if isinstance(value, bytes) else str(value or "")
    try:
        tokens = json.loads(os.environ.get("ASPIRE_TEAM_CI_GITHUB_TOKENS", "[]"))
    except ValueError:
        tokens = []
    secrets = tokens if isinstance(tokens, list) else []
    secrets = [*secrets, os.environ.get("AZURE_DEVOPS_EXT_PAT")]
    for secret in secrets:
        if isinstance(secret, str) and secret:
            text = text.replace(secret, "[REDACTED]")
            escaped = json.dumps(secret, ensure_ascii=True)[1:-1]
            if escaped != secret:
                text = text.replace(escaped, "[REDACTED]")
    return text


def _collector_redact(value):
    text = _redact_credentials(value)
    text = re.sub(r"\b(?:gh[pousr]_[A-Za-z0-9_]+|github_pat_[A-Za-z0-9_]+)\b",
                  "[REDACTED]", text)
    text = re.sub(r"(?i)(authorization\s*[:=]\s*(?:bearer\s+|basic\s+|token\s+)?)[^\s\"']+",
                  r"\1[REDACTED]", text)
    text = re.sub(r"(https?://)[^/@\s]+:[^/@\s]+@", r"\1[REDACTED]@", text)
    return re.sub(r"""(?i)((?:access[_-]?token|token|password|secret|sig|pat)["']?\s*[=:]\s*["']?)[^\s&"']+""",
                  r"\1[REDACTED]", text)


def _collector_safe_command(command):
    safe, hide = [], False
    for arg in command:
        safe.append("[REDACTED]" if hide else _collector_redact(arg))
        hide = arg.lower() in ("--token", "--password", "--secret", "--pat")
    # Commands contain scoped query fields, not environment values. Bound even
    # unexpected caller input so diagnostic files cannot grow without limit.
    remaining, bounded = 4096, []
    for arg in safe:
        bounded.append(arg[:remaining])
        remaining -= len(bounded[-1])
        if remaining <= 0:
            break
    return bounded


def _collector_excerpt(detail):
    return _collector_redact(detail).encode("utf-8")[-2048:].decode("utf-8", "ignore")


def _collector_check_read(command):
    """Fields imply POST in gh; only explicit GET can carry query fields."""
    if command[:2] == ["gh", "api"] and "graphql" not in command:
        methods, fields = [], False
        args = iter(command[2:])
        long_values = {"--method", "--field", "--raw-field", "--input", "--header",
                       "--hostname", "--cache", "--jq", "--preview", "--template"}
        long_switches = {"--include", "--paginate", "--silent", "--slurp",
                         "--verbose", "--help", "--allow-escape-sequences"}
        for arg in args:
            if not arg.startswith("-"):
                continue
            if arg.startswith("--"):
                name, separator, value = arg.partition("=")
                if name in long_switches:
                    continue
                if name not in long_values:
                    raise ValueError("unverified read-only collection option")
                if not separator:
                    value = next(args, "")
                option = name
            else:
                # gh/pflag accepts "-iXPOST" and "-iX=POST": boolean flags
                # group, but the first value-taking flag consumes the rest.
                group = arg[1:]
                while group and group[0] in "ih":
                    group = group[1:]
                if not group or group[0] not in "XFfHqpt":
                    if group or arg == "-":
                        raise ValueError("unverified read-only collection option")
                    continue
                option = group[0]
                value = group[1:]
                if value.startswith("="):
                    value = value[1:]
                elif not value:
                    value = next(args, "")
            if option in ("X", "--method"):
                methods.append(value)
            elif option in ("f", "F", "--field", "--raw-field", "--input"):
                fields = True
        if any(method != "GET" for method in methods) or (fields and not methods):
            raise ValueError("read-only collection refuses non-GET commands")
        return
    methods = []
    for index, arg in enumerate(command):
        if arg in ("-X", "--method", "--http-method"):
            methods.append(command[index + 1] if index + 1 < len(command) else "")
        elif arg.startswith(("--method=", "--http-method=")):
            methods.append(arg.split("=", 1)[1])
        elif arg.startswith("-X"):
            methods.append(arg[2:])
    if any(method != "GET" for method in methods):
        raise ValueError("read-only collection refuses non-GET commands")
    if command[:3] == ["az", "devops", "invoke"] and all(
            name in command and command.index(name) + 1 < len(command) and
            command[command.index(name) + 1] == value
            for name, value in (("--area", "build"), ("--resource", "builds"))):
        return
    raise ValueError("unverified read-only collection command")


def _is_collector_rate_limit(detail):
    lowered = detail.lower()
    return bool(re.search(r"\b429\b", lowered)) or any(marker in lowered for marker in (
        "secondary rate limit", "api rate limit exceeded", "primary rate limit",
        "rate limit exceeded", "too many requests"))


def _is_transient_collector_failure(detail):
    lowered = detail.lower()
    rate = _is_collector_rate_limit(detail)
    if re.search(r"\b(?:401|404|422)\b", lowered) or (
            re.search(r"\b403\b", lowered) and not rate):
        return False
    if any(marker in lowered for marker in (
            "unknown flag", "unknown option", "invalid argument", "unrecognized argument",
            "bad credentials", "authentication failed", "requires authentication")):
        return False
    if rate or re.search(r"\b(?:429|5\d\d)\b", lowered):
        return True
    # Go's transport emits 'Get "https://api.github.com/...": EOF'.
    # Anchor the full error line, not an EOF word in a JSON response body.
    if re.search(r'(?m)^(?:get|post|head) "https?://[^"\r\n]+": eof[ \t]*$', lowered):
        return True
    return any(
        marker in lowered
        for marker in (
            "http 429",
            "http 500",
            "http 502",
            "http 503",
            "http 504",
            "bad gateway",
            "service unavailable",
            "gateway timeout",
            "server is busy", "server busy", "tf400898",
            "could not resolve host", "name resolution", "no such host",
            "connection reset", "connection aborted", "connection refused",
            "unexpected eof", "i/o timeout", "tls handshake timeout",
            "remotedisconnected", "timed out", "temporary failure",
            "remote end closed connection", "network is unreachable",
        )
    )


def _collector_retry_delay(detail, attempt, random=None, wall_clock=None):
    random = _random.random if random is None else random
    wall_clock = time.time if wall_clock is None else wall_clock
    hint = 0.0
    # Header-bearing callers may provide "Retry-After: 12" or an HTTP date.
    # Normal gh api stderr omits response headers; do not add --include,
    # because it would corrupt JSON and binary stdout.
    match = re.search(r"(?im)retry-after\s*:\s*([^\r\n]+)", detail)
    if match:
        try:
            hint = float(match[1].strip())
        except ValueError:
            try:
                hint = parsedate_to_datetime(match[1].strip()).timestamp() - wall_clock()
            except (ValueError, TypeError, OverflowError):
                pass
    match = re.search(r"(?im)x-ratelimit-reset\s*:\s*(\d+)", detail)
    if match:
        hint = max(hint, int(match[1]) - wall_clock())
    backoff = min(30, 2 ** (attempt - 1)) * (.5 + random())
    if not hint > 0 and _is_collector_rate_limit(detail):
        backoff = max(30, backoff)
    return min(30, max(hint, backoff)), "header" if hint >= backoff else "fallback"


def _collector_diagnostics(command_runner, history, failed, diagnostics=None):
    location = "exception/result.provider_attempts"
    try:
        sink = getattr(command_runner, "record_provider_attempts", None)
        if sink is not None and (failed or len(history) > 1):
            location = sink(history) or location
        if diagnostics is not None:
            _write_json_atomic(Path(diagnostics), {"attempts": history})
            location = str(diagnostics)
    except Exception:
        location += " (diagnostic file unavailable)"
    try:
        if failed:
            last = history[-1] if history else {}
            command = " ".join(last.get("command", [])[:3])[:160]
            excerpt = last.get("stderr_excerpt", "deadline exhausted")[-512:].replace("\n", " ")
            print(f"Read-only collection {command} failed after {len(history)} attempt(s): "
                  f"{excerpt}; "
                  f"details: {location}", file=sys.stderr)
    except Exception:
        pass


def _provider_retry_recorder(directory):
    path = directory / "provider-retries.json"
    histories = _load_json(path) if path.is_file() else []
    lock = threading.Lock()

    def record(history):
        # Persist retries even if discovery or collection cannot publish a report.
        with lock:
            histories.append({"attempts": history})
            del histories[:-128]
            _write_json_atomic(path, histories)
        return str(path)

    return record


def _run_collector_command(
    command,
    command_runner=subprocess.run,
    *,
    max_attempts=4,
    timeout=120,
    sleep=None,
    validate_result=None,
    deadline=None,
    budget=120,
    monotonic=None,
    random=None,
    wall_clock=None,
    diagnostics=None,
):
    """Retry reads four times within 120s (artifacts: 180s), never writes.

    Backoff is 2**(attempt-1) with 0.5–1.5 jitter and a 30s sleep cap.
    Provider retry hints override shorter backoff, subject to that cap.
    Throttling without a usable hint uses a 30s fallback floor.
    Histories live on results/errors and, during report collection, in the
    work directory's bounded provider-retries.json; diagnostics are best effort.
    """
    _collector_check_read(command)
    if not 1 <= max_attempts <= 16 or timeout <= 0 or budget <= 0:
        raise ValueError("collector retry bounds must be positive (at most 16 attempts)")
    sleep = time.sleep if sleep is None else sleep
    monotonic = time.monotonic if monotonic is None else monotonic
    end = monotonic() + budget
    if deadline is not None:
        end = min(end, deadline)
    history = []
    for attempt in range(1, max_attempts + 1):
        remaining = end - monotonic()
        if remaining <= 0:
            detail = history[-1]["stderr_excerpt"] if history else "deadline exhausted"
            error = RuntimeError(f"read-only collection command exceeded time limit: {detail}")
            error.provider_attempts = history
            _collector_diagnostics(command_runner, history, True, diagnostics)
            raise error
        started = monotonic()
        error = result = None
        try:
            result = command_runner(
                command,
                check=False,
                capture_output=True,
                text=True,
                timeout=min(timeout, remaining),
            )
        except subprocess.TimeoutExpired as exc:
            detail = _collector_redact(exc.stderr or exc.output or "subprocess timeout")
            error = RuntimeError(
                f"read-only collection command timed out after {timeout} seconds: {_collector_excerpt(detail)}")
            error.__cause__ = exc
            category = "transient"
        except Exception as exc:
            error, detail, category = exc, _collector_redact(str(exc)), "unexpected"
        else:
            if result.returncode == 0:
                # Successful stdout can be an entire result archive. Only
                # inspect it as text when the command actually fails.
                detail, category = "", "success"
            else:
                detail = _collector_failure_detail(result)
                category = "transient" if _is_transient_collector_failure(detail) else "permanent"
        if error is None and category == "success" and validate_result is not None:
            try:
                validate_result(result)
            except ValueError as exc:
                error = ValueError(f"{exc} (attempt {attempt}/{max_attempts})")
                detail, category = _collector_redact(str(exc)), "transient"
            except Exception as exc:
                error, detail, category = exc, _collector_redact(str(exc)), "unexpected"
        history.append({
            "attempt": attempt, "command": _collector_safe_command(command),
            "exit_code": getattr(result, "returncode", None), "classification": category,
            "elapsed_seconds": max(0, monotonic() - started),
            "stderr_excerpt": _collector_excerpt(detail)
            if category != "success" else "", "delay_seconds": 0, "delay_source": None,
        })
        if category == "transient" and attempt < max_attempts:
            delay, delay_source = _collector_retry_delay(detail, attempt, random, wall_clock)
            if delay < end - monotonic():
                history[-1]["delay_seconds"] = delay
                history[-1]["delay_source"] = delay_source
                sleep(delay)
                continue
        _collector_diagnostics(command_runner, history, category != "success", diagnostics)
        if error is not None:
            error.provider_attempts = history
            raise error
        result.provider_attempts = history
        return result
    raise AssertionError("collector retry loop did not return")


def _run_collector_json(
    command, command_runner=subprocess.run, *, expected_type=None, validate=None, context=None
):
    parsed = None

    def parse_result(result):
        nonlocal parsed
        try:
            pages = json.loads(result.stdout)
        except json.JSONDecodeError as exc:
            detail = (
                f"collection command returned invalid JSON: {' '.join(_collector_safe_command(command)[:3])}"
            )
            raise ValueError(f"{context}: {detail}" if context else detail) from exc
        if expected_type is not None and not isinstance(pages, expected_type):
            raise ValueError(f"{context or 'collection command'}: expected JSON {expected_type.__name__}")
        if validate is not None:
            validate(pages)
        parsed = pages

    result = _run_collector_command(
        command,
        command_runner,
        validate_result=parse_result,
    )
    if getattr(result, "returncode", 0) != 0:
        detail = _collector_failure_detail(result)
        error = RuntimeError(
            "read-only collection command failed: "
            f"{_collector_excerpt(detail) or getattr(result, 'returncode', 'unknown error')}"
        )
        error.provider_attempts = result.provider_attempts
        raise error
    return parsed


def _run_collector_bytes(
    command,
    command_runner=subprocess.run,
    *,
    max_attempts=4,
    timeout=180,
    max_bytes=ROLLING_EVIDENCE_MAX_COMPRESSED_BYTES,
    deadline=None,
    sleep=time.sleep,
    monotonic=time.monotonic,
    random=None,
    wall_clock=None,
    diagnostics=None,
):
    def download(command, **kwargs):
        with tempfile.TemporaryFile() as output:
            result = command_runner(
                command, check=False, stdout=output, stderr=subprocess.PIPE,
                text=False, timeout=kwargs["timeout"],
            )
            output.seek(0, io.SEEK_END)
            output_size = output.tell()
            output.seek(0)
            stdout = output.read(max_bytes + 1)
            if output_size > max_bytes or len(stdout) > max_bytes:
                raise _RollingArtifactSizeLimitError(
                    "read-only artifact download exceeded size limit")
        result.stdout = stdout
        return result

    download.record_provider_attempts = getattr(command_runner, "record_provider_attempts", None)
    result = _run_collector_command(
        command, download, max_attempts=max_attempts, timeout=timeout, budget=180,
        deadline=deadline, sleep=sleep, monotonic=monotonic, random=random,
        wall_clock=wall_clock, diagnostics=diagnostics)
    if getattr(result, "returncode", 0) != 0:
        detail = _collector_failure_detail(result)
        # The artifact may expire between enumeration and download.
        error_type = _RollingArtifactGoneError if re.match(r"GitHub API HTTP 410\b", detail) else RuntimeError
        error = error_type(f"read-only artifact download failed: {_collector_excerpt(detail) or result.returncode}")
        error.provider_attempts = result.provider_attempts
        raise error
    return result.stdout


def _fetch_rolling_run_artifacts(run, command_runner=subprocess.run):
    pages = _run_collector_json(
        [
            "gh",
            "api",
            "--paginate",
            "--slurp",
            f"/repos/{github_repository()}/actions/runs/{run['id']}/artifacts?per_page=100",
        ],
        command_runner,
        expected_type=list,
    )
    if not pages or not isinstance(pages[0], dict):
        raise ValueError(f"artifact enumeration for run {run['id']} is missing its first page")
    reported = pages[0].get("total_count")
    if not isinstance(reported, int) or reported < 0:
        raise ValueError(f"artifact enumeration for run {run['id']} has no valid total")
    if any(
        not isinstance(page, dict)
        or not isinstance(page.get("artifacts"), list)
        or page.get("total_count") != reported
        for page in pages
    ):
        raise ValueError(f"artifact enumeration for run {run['id']} is inconsistent")
    artifacts = [
        artifact
        for page in pages
        for artifact in page.get("artifacts", [])
    ]
    if reported != len(artifacts):
        raise ValueError(
            f"artifacts for run {run['id']} are incomplete: "
            f"reported {reported}, found {len(artifacts)}"
        )
    artifact_ids = [artifact.get("id") for artifact in artifacts]
    if any(artifact_id is None for artifact_id in artifact_ids) or len(
        set(artifact_ids)
    ) != len(artifact_ids):
        raise ValueError(f"artifact enumeration for run {run['id']} contains duplicate IDs")
    return artifacts


def _download_rolling_artifact(
    artifact,
    command_runner=subprocess.run,
    *,
    deadline=None,
    max_bytes=ROLLING_EVIDENCE_MAX_COMPRESSED_BYTES,
):
    return _run_collector_bytes(
        [
            "gh",
            "api",
            f"/repos/{github_repository()}/actions/artifacts/{artifact['id']}/zip",
        ],
        command_runner,
        deadline=deadline,
        max_bytes=max_bytes,
    )


def _fetch_rolling_attempt_jobs(run, command_runner=subprocess.run):
    pages = _run_collector_json(
        [
            "gh",
            "api",
            "--paginate",
            "--slurp",
            f"/repos/{github_repository()}/actions/runs/{run['id']}/attempts/"
            f"{run['initial_attempt']}/jobs?per_page=50",
        ],
        command_runner,
        expected_type=list,
    )
    jobs = [job for page in pages for job in page.get("jobs", [])]
    reported = pages[0].get("total_count") if pages else 0
    if reported != len(jobs):
        raise ValueError(
            f"jobs for run {run['id']} attempt {run['initial_attempt']} are incomplete"
        )
    return jobs


def _fetch_rolling_job_log(run, job, command_runner=subprocess.run):
    result = _run_collector_command(
        [
            "gh",
            "api",
            "--allow-escape-sequences",
            f"/repos/{github_repository()}/actions/jobs/{job['id']}/logs",
        ],
        command_runner,
    )
    if result.returncode == 0:
        return {"available": True, "text": result.stdout, "error": None}
    detail = (result.stderr or result.stdout or "").strip()
    if (
        "log not found" in detail.lower()
        or "not found" in detail.lower()
        or "http 404" in detail.lower()
    ):
        return {"available": False, "text": "", "error": detail or "log not found"}
    raise RuntimeError(detail or f"gh run view exited with {result.returncode}")


def _github_runs_command(lane, start, end, through=None, *, event=None):
    # Pass ranges such as created=2026-10-03T00:00:00Z..2026-10-03T23:59:59Z
    # as fields so gh encodes the query, rather than embedding raw timestamps.
    upper = f"{end}T23:59:59Z"
    if isinstance(through, str) and _parse(through) < _parse(upper):
        upper = _parse(through).astimezone(dt.timezone.utc).isoformat().replace("+00:00", "Z")
    command = [
        "gh",
        "api",
        "--paginate",
        "--slurp",
        "-X",
        "GET",
        f"/repos/{github_repository()}/actions/workflows/{lane['workflow']}/runs",
        "-f",
        "per_page=100",
        "-f",
        f"created={start}T00:00:00Z..{upper}",
    ]
    if event is not None:
        command.extend(["-f", f"event={event}"])
    return command


def _save_rolling_provider_file(path, value, command_runner):
    checkpoint = getattr(command_runner, "checkpoint", None)
    if not isinstance(checkpoint, RollingCollectionCheckpoint):
        _write_json_atomic(path, value)
    else:
        checkpoint.save(checkpoint.name(path), value)


def _load_rolling_provider_file(path, command_runner):
    checkpoint = getattr(command_runner, "checkpoint", None)
    return (checkpoint.load(checkpoint.name(path))
            if isinstance(checkpoint, RollingCollectionCheckpoint) else None)


def _write_github_daily_buckets(raw_dir, dates, runs, command_runner=subprocess.run):
    by_day = {day: [] for day in dates}
    for run in runs:
        day = str(run.get("created_at") or "")[:10]
        if day not in by_day:
            raise _RangeCollectionFallback("GitHub range contains an out-of-range timestamp")
        by_day[day].append(run)
    for day in dates:
        daily_runs = sorted(
            by_day[day],
            key=lambda run: (run.get("created_at") or "", run.get("id") or 0),
        )
        pages = [{"total_count": len(daily_runs), "workflow_runs": daily_runs}]
        _validate_github_daily_pages(pages, {"id": raw_dir.name}, day)
        _save_rolling_provider_file(raw_dir / f"runs-{day}.pages.json", pages, command_runner)


def _collect_github_range(lane, dates, raw_dir, command_runner, *, event=None):
    pages = _run_collector_json(
        _github_runs_command(lane, dates[0], dates[-1],
                             getattr(command_runner, "collection_now", None), event=event),
        command_runner,
        expected_type=list,
    )
    if not isinstance(pages, list) or not pages or not isinstance(pages[0], dict):
        raise _RangeCollectionFallback("GitHub range response has no first page")
    reported_total = pages[0].get("total_count")
    if type(reported_total) is not int or reported_total < 0:
        raise _RangeCollectionFallback("GitHub range omitted or invalidated the result count")
    runs = []
    for page in pages:
        page_runs = page.get("workflow_runs") if isinstance(page, dict) else None
        if (
            not isinstance(page_runs, list)
            or type(page.get("total_count")) is not int
            or page["total_count"] != reported_total
        ):
            raise _RangeCollectionFallback("GitHub range pagination is inconsistent")
        runs.extend(page_runs)
    if any(not isinstance(run, dict) or type(run.get("id")) is not int for run in runs):
        raise _RangeCollectionFallback("GitHub range build identities are incomplete")
    ids = [run["id"] for run in runs]
    if (
        len(runs) != min(reported_total, 1000)
        or len(set(ids)) != len(ids)
    ):
        raise _RangeCollectionFallback("GitHub range completeness cannot be proven")
    if event is not None:
        lower = _parse(dates[0] + "T00:00:00Z")
        upper = _parse(dates[-1] + "T23:59:59Z")
        cutoff = _parse(getattr(command_runner, "collection_now", None))
        if cutoff is not None:
            upper = min(upper, cutoff)
        for run in runs:
            created = _parse(run.get("created_at"))
            if (run.get("event") != event or created is None or created.tzinfo is None
                    or created < lower or created > upper):
                raise _RangeCollectionFallback("GitHub range event or timestamps are inconsistent")
    if reported_total >= 1000:
        raise _RangeCollectionCapped("GitHub range reached the result cap")
    _write_github_daily_buckets(raw_dir, dates, runs, command_runner)
    return [
        run
        for run in runs
        if _github_run_matches_lane(run, lane)
    ]


def _validate_github_daily_pages(pages, lane, day, *, event=None, through=None):
    context = f"{lane['id']} GitHub daily listing {day}"
    if not isinstance(pages, list) or not pages or not isinstance(pages[0], dict):
        raise ValueError(f"{context}: missing first page")
    reported = pages[0].get("total_count")
    runs = [
        run
        for page in pages
        if isinstance(page, dict) and isinstance(page.get("workflow_runs"), list)
        for run in page["workflow_runs"]
    ]
    page_totals = [
        page.get("total_count") if isinstance(page, dict) else None for page in pages
    ]
    counts = (
        f"API reported {reported!r}, received {len(runs)}; "
        f"page totals {page_totals}"
    )
    if type(reported) is not int or reported < 0 or reported >= 1000:
        raise ValueError(f"{context}: invalid or capped result count; {counts}")
    if any(
        not isinstance(page, dict)
        or not isinstance(page.get("workflow_runs"), list)
        or type(page.get("total_count")) is not int
        or page["total_count"] != reported
        for page in pages
    ):
        raise ValueError(f"{context}: inconsistent pagination; {counts}")
    if len(runs) != reported:
        raise ValueError(f"{context}: incomplete pagination; {counts}")
    if any(
        not isinstance(run, dict) or type(run.get("id")) is not int
        for run in runs
    ):
        raise ValueError(f"{context}: missing or invalid run ID; {counts}")
    if len({run["id"] for run in runs}) != len(runs):
        raise ValueError(f"{context}: duplicate run IDs; {counts}")
    if any(str(run.get("created_at") or "")[:10] != day for run in runs):
        raise ValueError(f"{context}: out-of-range timestamp; {counts}")
    if event is not None:
        lower, upper = _parse(day + "T00:00:00Z"), _parse(day + "T23:59:59Z")
        cutoff = _parse(through)
        if cutoff is not None:
            upper = min(upper, cutoff)
        for run in runs:
            created = _parse(run.get("created_at"))
            if (run.get("event") != event or created is None or created.tzinfo is None
                    or created < lower or created > upper):
                raise ValueError(f"{context}: event or timestamps are inconsistent")


def _collect_github_daily(lane, dates, raw_dir, command_runner, *, event=None):
    selected_runs = []
    for day in dates:
        path = raw_dir / f"runs-{day}.pages.json"
        pages = _load_rolling_provider_file(path, command_runner)
        if pages is None:
            pages = _run_collector_json(
                _github_runs_command(lane, day, day,
                                     getattr(command_runner, "collection_now", None), event=event),
                command_runner,
                validate=lambda pages: _validate_github_daily_pages(
                    pages, lane, day, event=event,
                    through=getattr(command_runner, "collection_now", None)),
                context=f"{lane['id']} GitHub daily listing {day}",
            )
            _save_rolling_provider_file(path, pages, command_runner)
        _validate_github_daily_pages(
            pages, lane, day, event=event,
            through=getattr(command_runner, "collection_now", None))
        for page in pages:
            for run in page.get("workflow_runs", []):
                if _github_run_matches_lane(run, lane):
                    selected_runs.append(run)
    return selected_runs


def _reuse_github_daily_buckets(source_raw_dir, dates, raw_dir):
    selected_runs = []
    for day in dates:
        source = source_raw_dir / f"runs-{day}.pages.json"
        if not source.exists():
            raise ValueError(f"missing reusable GitHub daily bucket for {day}")
        destination = raw_dir / source.name
        shutil.copyfile(source, destination)
        for page in _load_json(destination):
            selected_runs.extend(
                run
                for run in page.get("workflow_runs", [])
                if run.get("created_at", "")[:10] == day
            )
    return selected_runs


def _collect_github_lane(
    lane,
    dates,
    raw_dir,
    command_runner,
    daily_source_dir=None,
):
    groups = _contiguous_date_groups(dates)
    if len(groups) > 1:
        for group in groups:
            _collect_github_lane(lane, group, raw_dir, command_runner, daily_source_dir)
        return
    raw_dir.mkdir(parents=True, exist_ok=True)
    if daily_source_dir is not None:
        all_runs = _reuse_github_daily_buckets(
            Path(daily_source_dir),
            dates,
            raw_dir,
        )
        selected_runs = [
            run for run in all_runs if _github_run_matches_lane(run, lane)
        ]
        for day in dates:
            path = raw_dir / f"runs-{day}.pages.json"
            pages = _load_json(path)
            _validate_github_daily_pages(pages, lane, day)
            _save_rolling_provider_file(path, pages, command_runner)
    elif lane.get("workflow") == "ci.yml" or any(
        _load_rolling_provider_file(raw_dir / f"runs-{day}.pages.json", command_runner)
        is not None for day in dates
    ):
        selected_runs = _collect_github_daily(
            lane, dates, raw_dir, command_runner
        )
    else:
        try:
            selected_runs = _collect_github_range(
                lane, dates, raw_dir, command_runner
            )
        except _RangeCollectionFallback:
            selected_runs = _collect_github_daily(
                lane, dates, raw_dir, command_runner
            )
    attempt_requests = []
    for run in selected_runs:
        through = getattr(command_runner, "collection_now", None)
        if isinstance(through, str) and _parse(run["created_at"]) > _parse(through):
            continue
        latest_attempt = run.get("run_attempt") or 1
        if latest_attempt <= 1:
            continue
        attempts = (
            (1,)
            if lane.get("event") == "pull_request"
            else range(1, latest_attempt + 1)
        )
        attempt_requests.extend((run, attempt) for attempt in attempts)
    attempts_by_run = defaultdict(list)
    missing_attempts = []
    for run, attempt in attempt_requests:
        path = raw_dir / f"{run['id']}.attempt-{attempt}.json"
        value = _load_rolling_provider_file(path, command_runner)
        if value is None:
            missing_attempts.append((run, attempt))
        else:
            if value.get("run_attempt") != attempt or value.get("id", run["id"]) != run["id"]:
                raise ValueError(f"invalid checkpoint attempt metadata for run {run['id']}")
            attempts_by_run[run["id"]].append(value)
    attempt_requests = missing_attempts
    if attempt_requests:
        with ThreadPoolExecutor(max_workers=min(4, len(attempt_requests))) as pool:
            futures = {
                pool.submit(
                    _run_collector_json,
                    [
                        "gh",
                        "api",
                        f"/repos/{github_repository()}/actions/runs/{run['id']}/attempts/{attempt}",
                    ],
                    command_runner,
                    expected_type=dict,
                ): (run, attempt)
                for run, attempt in attempt_requests
            }
            failure = None
            for future in as_completed(futures):
                run, attempt = futures[future]
                try:
                    value = future.result()
                    if (value.get("run_attempt") != attempt
                            or value.get("id", run["id"]) != run["id"]):
                        raise ValueError(
                            f"attempt metadata for run {run['id']} returned the wrong attempt"
                        )
                    attempts_by_run[run["id"]].append(value)
                    _save_rolling_provider_file(
                        raw_dir / f"{run['id']}.attempt-{attempt}.json", value, command_runner)
                except Exception as exc:
                    if failure is None:
                        failure = exc
            if failure is not None:
                raise failure
    for run_id in sorted(attempts_by_run):
        _write_json(
            raw_dir / f"{run_id}.attempts.json",
            sorted(
                attempts_by_run[run_id],
                key=lambda value: value["run_attempt"],
            ),
        )


def _azdo_builds_command(lane, start, end, continuation=None, through=None):
    upper = f"{end}T00:00:00Z"
    if isinstance(through, str) and _parse(through) < _parse(upper):
        upper = _parse(through).astimezone(dt.timezone.utc).isoformat().replace("+00:00", "Z")
    # Z preserves the queue filters through CLI query encoding.
    lower_bound = (_parse(start + "T00:00:00Z") - dt.timedelta(seconds=1)).isoformat().replace("+00:00", "Z")
    upper_bound = (_parse(upper) + dt.timedelta(seconds=1)).isoformat().replace("+00:00", "Z")
    query_parameters = [
        f"definitions={lane['definition_id']}",
        # API "after/before" predicates must not exclude exact queue boundaries.
        f"minTime={lower_bound}",
        f"maxTime={upper_bound}",
        "queryOrder=queueTimeAscending",
        "$top=1000",
    ]
    if continuation:
        query_parameters.append(f"continuationToken={continuation}")
    return [
        "az",
        "devops",
        "invoke",
        "--org",
        f"https://dev.azure.com/{lane['organization']}",
        "--area",
        "build",
        "--resource",
        "builds",
        "--route-parameters",
        f"project={lane['project']}",
        "--query-parameters",
        *query_parameters,
        "--api-version",
        "7.1",
        "-o",
        "json",
    ]


def _fetch_azdo_range_pages(lane, start, end, command_runner):
    pages = []
    continuation = None
    seen_tokens = set()
    lower, upper = _parse(start + "T00:00:00Z"), _parse(end + "T00:00:00Z")
    cutoff = _parse(getattr(command_runner, "collection_now", None))
    effective_upper = min(upper, cutoff) if cutoff is not None else upper
    while True:
        page = _run_collector_json(
            _azdo_builds_command(lane, start, end, continuation,
                                 getattr(command_runner, "collection_now", None)),
            command_runner,
            expected_type=dict,
        )
        if not isinstance(page, dict):
            raise _RangeCollectionFallback("Azure range response is not an object")
        page_builds = page.get("value")
        page_count = page.get("count")
        if not isinstance(page_builds, list) or page_count != len(page_builds):
            raise _RangeCollectionFallback("Azure range count is inconsistent")
        for build in page_builds:
            queued = _parse(build.get("queueTime"))
            if (queued is None or queued.tzinfo is None
                    or queued < lower - dt.timedelta(seconds=1)
                    or queued > effective_upper + dt.timedelta(seconds=1)):
                raise _RangeCollectionFallback("Azure queue timestamp is outside the padded query")
        pages.append(page)
        next_token = page.get("continuation_token")
        if not next_token:
            if page_count >= 1000:
                # Timestamps already passed padded-query bounds; corruption is not a cap fallback.
                _validate_azdo_range_builds(
                    lane, {str(build["queueTime"])[:10]
                           for collected in pages for build in collected["value"]}, pages)
                raise _RangeCollectionCapped("Azure range may be capped")
            # Validate the padded query, then restore exact half-open UTC buckets
            # and the inclusive invocation cutoff before registering the listing.
            for collected in pages:
                retained = []
                for build in collected["value"]:
                    queued = _parse(build.get("queueTime"))
                    if queued >= lower and queued < upper and (cutoff is None or queued <= cutoff):
                        retained.append(build)
                collected["value"] = retained
                collected["count"] = len(retained)
            return pages
        if next_token in seen_tokens:
            raise _RangeCollectionFallback("Azure range continuation repeated")
        seen_tokens.add(next_token)
        continuation = next_token


def _validate_azdo_range_builds(lane, dates, pages):
    builds = [build for page in pages for build in page["value"]]
    ids = [build.get("id") for build in builds]
    if any(build_id is None for build_id in ids) or len(set(ids)) != len(ids):
        raise _RangeCollectionFallback("Azure range build identities are incomplete")
    expected_definition = lane["definition_id"]
    expected_definition_name = lane.get("definition_name", _AZDO_DEFINITION_NAME)
    for build in builds:
        definition = build.get("definition") or {}
        day = str(build.get("queueTime") or "")[:10]
        if (
            definition.get("id") != expected_definition
            or definition.get("name") != expected_definition_name
            or day not in dates
        ):
            raise _RangeCollectionFallback(
                "Azure range definition or timestamps are inconsistent"
            )
    return builds


def _write_azdo_daily_buckets(raw_dir, dates, builds, command_runner=subprocess.run):
    by_day = {day: [] for day in dates}
    for build in builds:
        by_day[str(build["queueTime"])[:10]].append(build)
    for day in dates:
        daily_builds = sorted(
            by_day[day],
            key=lambda build: (build.get("queueTime") or "", build.get("id") or 0),
        )
        # Normalize only fully validated range results into replayable bounded pages.
        chunks = [daily_builds[index:index + 999] for index in range(0, len(daily_builds), 999)] or [[]]
        pages = [{"count": len(chunk), "value": chunk,
                  **({"continuation_token": f"normalized-{index + 1}"}
                     if index + 1 < len(chunks) else {})}
                 for index, chunk in enumerate(chunks)]
        _save_rolling_provider_file(
            raw_dir / f"azdo-{day}.builds.json",
            pages,
            command_runner,
        )


def _collect_azdo_daily(lane, dates, raw_dir, command_runner):
    for day in dates:
        path = raw_dir / f"azdo-{day}.builds.json"
        if _load_rolling_provider_file(path, command_runner) is not None:
            prepare_azdo_inputs(raw_dir, None, lane, expected_dates=[day])
            continue
        next_day = (dt.date.fromisoformat(day) + dt.timedelta(days=1)).isoformat()
        pages = _fetch_azdo_range_pages(
            lane, day, next_day, command_runner
        )
        _validate_azdo_range_builds(lane, {day}, pages)
        # Validate before registering this date as reusable.
        _write_json_atomic(path, pages)
        prepare_azdo_inputs(raw_dir, None, lane, expected_dates=[day])
        _save_rolling_provider_file(path, pages, command_runner)


def _contiguous_date_groups(dates):
    groups = []
    for day in dates:
        if (not groups or dt.date.fromisoformat(day)
                - dt.date.fromisoformat(groups[-1][-1]) != dt.timedelta(days=1)):
            groups.append([])
        groups[-1].append(day)
    return groups


def _collect_azdo_lane(lane, dates, raw_dir, command_runner):
    groups = _contiguous_date_groups(dates)
    if len(groups) > 1:
        for group in groups:
            _collect_azdo_lane(lane, group, raw_dir, command_runner)
        return
    raw_dir.mkdir(parents=True, exist_ok=True)
    if any(_load_rolling_provider_file(raw_dir / f"azdo-{day}.builds.json", command_runner)
           is not None for day in dates):
        _collect_azdo_daily(lane, dates, raw_dir, command_runner)
        return
    next_day = (
        dt.date.fromisoformat(dates[-1]) + dt.timedelta(days=1)
    ).isoformat()
    try:
        pages = _fetch_azdo_range_pages(
            lane, dates[0], next_day, command_runner
        )
        builds = _validate_azdo_range_builds(lane, set(dates), pages)
        _write_azdo_daily_buckets(raw_dir, dates, builds, command_runner)
    except _RangeCollectionFallback:
        _collect_azdo_daily(lane, dates, raw_dir, command_runner)


# Resolved-lane configurations use these discovery templates; source configs
# specify release selection per workflow or pipeline.
ROLLING_RELEASE_TEMPLATES = (("github-actions", "github-ci-main"), ("azure-devops", "azdo-internal-main"))


def _release_template(config, template_id):
    return next((lane for lane in config["lanes"] if lane["id"] == template_id), None)


def resolve_rolling_config(base, discovery, now):
    """Pin independently discovered provider/branch lanes to this collection."""
    config = validate_rolling_config(base)
    dates = _rolling_dates(now, _rolling_source_retention_days(config))
    if (set(discovery) != {"status", "start", "through", "github-actions", "azure-devops"}
            or discovery["status"] != "complete" or discovery["start"] != dates[0]
            or _parse(discovery["through"]) != _parse(now)):
        raise ValueError("release coverage unavailable or discovery cutoff incompatible")
    for provider, template_id in ROLLING_RELEASE_TEMPLATES:
        branches = discovery[provider]
        if (not isinstance(branches, list)
                or any(not _is_versioned_release_branch(branch) for branch in branches)
                or branches != sorted(set(branches))):
            raise ValueError("invalid discovered release branch population")
        template = _release_template(config, template_id)
        if template is None:
            if branches:
                raise ValueError(f"release branches discovered without a {template_id} lane")
            continue
        for branch in branches:
            lane = dict(template)
            lane.update({
                "id": template_id.removesuffix("-main") + "-release-" + hashlib.sha256(branch.encode()).hexdigest()[:12],
                "branch": branch if provider == "github-actions" else "refs/heads/" + branch,
                "label": ("GitHub CI" if provider == "github-actions" else "AzDO internal") + " — " + branch,
                "primary": False, "diagnostics": False,
            })
            config["lanes"].append(lane)
    return validate_rolling_config(config)


def _discover_github_runs(template, dates, directory, runner):
    """All runs of the main lane's workflow and event in the window, on any branch."""
    gh = dict(template)
    gh.pop("branch")
    gh_dir = directory / "raw-github"
    gh_dir.mkdir(exist_ok=True)
    if any(_load_rolling_provider_file(gh_dir / f"runs-{day}.pages.json", runner)
           is not None for day in dates):
        github_runs = _collect_github_daily(gh, dates, gh_dir, runner, event=gh["event"])
    else:
        try:
            github_runs = _collect_github_range(gh, dates, gh_dir, runner, event=gh["event"])
        except _RangeCollectionFallback:
            # Wide GitHub listings can be capped or return inconsistent page totals.
            # Accept a result only if the independent daily listings validate.
            github_runs = _collect_github_daily(gh, dates, gh_dir, runner, event=gh["event"])
    return github_runs


def _discover_azdo_builds(az, dates, directory, runner):
    """All builds of the main lane's pipeline in the window, on any branch."""
    az_dir = directory / "raw-azure"
    az_dir.mkdir(exist_ok=True)
    if any(_load_rolling_provider_file(az_dir / f"azdo-{day}.builds.json", runner)
           is not None for day in dates):
        _collect_azdo_daily(az, dates, az_dir, runner)
    else:
        next_day = (dt.date.fromisoformat(dates[-1]) + dt.timedelta(days=1)).isoformat()
        try:
            pages = _fetch_azdo_range_pages(az, dates[0], next_day, runner)
            builds = _validate_azdo_range_builds(az, dates, pages)
            _write_azdo_daily_buckets(az_dir, dates, builds, runner)
        except _RangeCollectionCapped:
            # Only a dense range is split; malformed or unbounded responses still fail closed.
            _collect_azdo_daily(az, dates, az_dir, runner)
    builds = []
    for day in dates:
        pages = _load_rolling_provider_file(az_dir / f"azdo-{day}.builds.json", runner)
        builds.extend(_validate_azdo_range_builds(az, [day], pages))
    return builds


def discover_rolling_releases(config, now, directory, *, command_runner=subprocess.run,
                             context_digest=None):
    """Complete date-window listings establish activity, including unevaluated runs."""
    config = validate_rolling_config(config)
    directory = Path(directory)
    directory.mkdir(parents=True, exist_ok=True)
    checkpoint = RollingCollectionCheckpoint(directory, {
        "now": now, "config": config, "purpose": "release-discovery-v1",
        "bundle_identity": rolling_bundle_source(),
        "prepare_context_sha256": context_digest,
    })

    def runner(command, **kwargs):
        return command_runner(command, **kwargs)

    runner.checkpoint = checkpoint
    runner.collection_now = now
    dates = _rolling_dates(now, _rolling_source_retention_days(config))
    github_runs, builds = [], []
    gh_template = _release_template(config, "github-ci-main")
    if gh_template is not None:
        github_runs = _discover_github_runs(gh_template, dates, directory, runner)
    az = _release_template(config, "azdo-internal-main")
    if az is not None:
        builds = _discover_azdo_builds(az, dates, directory, runner)
    branches = {
        "github-actions": {run["head_branch"] for run in github_runs
                           if _is_versioned_release_branch(run.get("head_branch"))
                           and _parse(run["created_at"]) <= _parse(now)},
        "azure-devops": {build["sourceBranch"].removeprefix("refs/heads/") for build in builds
                          if isinstance(build.get("sourceBranch"), str)
                          and build["sourceBranch"].startswith("refs/heads/")
                          and _is_versioned_release_branch(
                              build["sourceBranch"].removeprefix("refs/heads/"))
                          and build.get("reason") in az["eligible_reasons"]
                          and _parse(build["queueTime"]) <= _parse(now)},
    }
    discovery = {"status": "complete", "start": dates[0], "through": now,
                 **{provider: sorted(values) for provider, values in branches.items()}}
    resolve_rolling_config(config, discovery, now)
    return discovery


def rolling_bundle_paths():
    # The canvas copy is identified by its own files: the lane configuration and
    # the collector, renderer and store modules that produce the report.
    root = Path(__file__).resolve().parent
    return {name: root / name for name in (
        "config.json", "ci_health.py", "rolling_pages.py", "shared_json_store.py", "run.py", "sources.py",
        "published_seed.py",
    )}


def rolling_prompt_path():
    return rolling_bundle_paths()["config.json"]


def _rolling_manifest_digest(files):
    return hashlib.sha256(
        json.dumps(files, sort_keys=True, separators=(",", ":")).encode()
    ).hexdigest()


def validate_rolling_bundle_source(source, *, allow_legacy=False):
    """Allow historical manifests only for collected identities during recovery."""
    if not isinstance(source, dict) or set(source) != {"kind", "sha256", "files"}:
        raise ValueError("invalid execution bundle identity")
    files = source["files"]
    expected_files = set(rolling_bundle_paths())
    supported_files = [expected_files]
    if allow_legacy:
        historical = expected_files - {"scripts/rolling_run.py"}
        issue_era = historical - {"scripts/rolling_pages.py"}
        supported_files.extend([historical, issue_era,
                                issue_era - {"scripts/shared_json_store.py"}])
    if (source["kind"] != "bundle"
            or not isinstance(files, dict) or set(files) not in supported_files
            or any(not isinstance(value, str) or not re.fullmatch(r"[0-9a-f]{64}", value)
                   for value in files.values())
            or source["sha256"] != _rolling_manifest_digest(files)):
        raise ValueError("invalid execution bundle manifest")


def rolling_repository_configs_dir():
    # Lane configurations for repositories other than microsoft/aspire, one JSON file each.
    return Path(__file__).resolve().parent / "repos"


def rolling_bundle_source(prompt_path=None):
    paths = rolling_bundle_paths()
    if (prompt_path is not None
            and Path(prompt_path).resolve() != rolling_prompt_path().resolve()):
        prompt_path = Path(prompt_path).resolve()
        if prompt_path.parent != rolling_repository_configs_dir() or prompt_path.suffix != ".json":
            raise ValueError("rolling prompt is outside the execution bundle")
        paths = {**paths, "repos/" + prompt_path.name: prompt_path}
    files = {}
    for name, path in paths.items():
        if not path.is_file():
            raise ValueError(f"execution bundle file is missing: {name}")
        files[name] = hashlib.sha256(path.read_bytes()).hexdigest()
    return {"kind": "bundle", "sha256": _rolling_manifest_digest(files), "files": files}


def _rolling_execution_source(prompt_path, require_clean=True, *, mode=None):
    prompt_path = Path(prompt_path).resolve()
    if mode == "local" or (mode is None and (Path(__file__).resolve().parent.parent
                                           / "references").is_dir()):
        return rolling_bundle_source(prompt_path)
    if mode not in (None, "hosted"):
        raise ValueError("source mode must be local or hosted")
    script_path = Path(__file__).resolve()
    root_result = subprocess.run(
        ["git", "--no-pager", "-C", str(prompt_path.parent), "rev-parse", "--show-toplevel"],
        check=True,
        capture_output=True,
        text=True,
        timeout=30,
    )
    repository_root = Path(root_result.stdout.strip()).resolve()
    tracked_paths = [prompt_path, script_path]
    common_prompt_path = prompt_path.with_name("aspire-ci-report-common.prompt.txt")
    if common_prompt_path.exists():
        tracked_paths.append(common_prompt_path)
    test_path = script_path.with_name("test_ci_health.py")
    if test_path.exists():
        tracked_paths.append(test_path)
    relative_paths = [
        str(path.relative_to(repository_root))
        for path in tracked_paths
    ]
    commit_result = subprocess.run(
        ["git", "--no-pager", "-C", str(repository_root), "rev-parse", "HEAD"],
        check=True,
        capture_output=True,
        text=True,
        timeout=30,
    )
    status_result = subprocess.run(
        [
            "git",
            "--no-pager",
            "-C",
            str(repository_root),
            "status",
            "--porcelain",
            "--",
            *relative_paths,
        ],
        check=True,
        capture_output=True,
        text=True,
        timeout=30,
    )
    dirty = bool(status_result.stdout.strip())
    if require_clean and dirty:
        raise ValueError(
            "rolling collector source files are modified; commit the prompt, collector, "
            "and tests before generating publishable artifacts"
        )
    return {
        "commit": commit_result.stdout.strip(),
        "dirty": dirty,
        "paths": relative_paths,
    }


def _preflight_rolling_renderer(config=None, out_dir=None):
    try:
        import matplotlib

        matplotlib.use("Agg")
        import matplotlib.dates
        import matplotlib.font_manager
        import matplotlib.pyplot
        import matplotlib.textpath
    except ImportError as exc:
        raise RuntimeError(
            "matplotlib renderer dependencies must be available before provider collection"
        ) from exc
    config = validate_rolling_config(
        ROLLING_DEFAULT_CONFIG if config is None else config,
    )
    if out_dir is not None:
        return _check_rolling_chart_layout(config, Path(out_dir))
    with tempfile.TemporaryDirectory(prefix="rolling-chart-layout-") as directory:
        return _check_rolling_chart_layout(config, Path(directory))


def collect_rolling_report(
    prompt_path,
    work_dir,
    now,
    cache_path,
    chart_url,
    data_url,
    pr_chart_url=None,
    previous_data_path=None,
    source_state_path=None,
    force_full=False,
    verify_clean_source=True,
    command_runner=subprocess.run,
    source_mode=None,
    expected_source=None,
    source_seed="explicit_source_state",
    resolved_config=None,
    require_incremental=False,
):
    """Collect and validate a report without publishing it.

    ``resolved_config`` names concrete lanes after release-branch discovery.
    ``source_state_path`` supplies observations that can be reused and receives
    the updated state. The checkpoint is different: it records progress within
    this invocation, using a frozen copy of its inputs so a retry resumes the
    same collection instead of starting with partly refreshed inputs.
    """
    started = time.monotonic()
    config = validate_rolling_config(resolved_config) if resolved_config is not None else load_rolling_config_from_prompt(prompt_path)
    configure_repository(config)
    execution_source = _rolling_execution_source(
        prompt_path,
        require_clean=verify_clean_source,
        mode=source_mode,
    )
    if expected_source is not None and execution_source != expected_source:
        raise ValueError("execution bundle changed since preparation")
    work_dir = Path(work_dir)
    work_dir.mkdir(parents=True, exist_ok=True)
    cache_path = Path(cache_path) if cache_path else None
    config_path = work_dir / "rolling-config.json"
    _write_json(config_path, config)
    source_state_path = Path(
        source_state_path or work_dir / "rolling-source-state.json"
    )
    seed_dir = work_dir / "collection-inputs"
    seed_index_path = seed_dir / "inputs.json"
    if (work_dir / "collection-checkpoint.json").exists():
        if not seed_index_path.is_file():
            raise ValueError("collection checkpoint seed inputs are missing")
        seed_index = _load_json(seed_index_path)
        source_state = (
            load_rolling_source_state(seed_dir / "rolling-source-state.json")
            if seed_index["source_state"] is not None else None
        )
        previous = (
            _load_json(seed_dir / "previous-data.json")
            if seed_index["previous_data"] is not None else None
        )
        if (_rolling_json_digest(source_state) != seed_index["source_state_sha256"]
                or _rolling_json_digest(previous) != seed_index["previous_data_sha256"]):
            raise ValueError("collection checkpoint seed inputs are corrupt")
    else:
        source_state = (
            load_rolling_source_state(source_state_path) if source_state_path.exists() else None
        )
        previous = _load_json(previous_data_path) if previous_data_path else None
        seed_dir.mkdir(parents=True, exist_ok=True)
        if source_state is not None:
            if (isinstance(source_state, dict)
                    and all(key in source_state for key in
                            ("records", "pr_ci_records", "complete_dates", "pr_ci_complete_dates"))
                    and isinstance(source_state.get("evidence"), dict)
                    and isinstance(source_state["evidence"].get("attempts"), dict)
                    and all(_rolling_evidence_shard_id(key) is not None
                            for key in source_state["evidence"]["attempts"])):
                write_rolling_source_state(seed_dir / "rolling-source-state.json", source_state)
            else:
                _write_json_atomic(seed_dir / "rolling-source-state.json", source_state)
            source_state = load_rolling_source_state(seed_dir / "rolling-source-state.json")
        if previous is not None:
            _write_json_atomic(seed_dir / "previous-data.json", previous)
        seed_index = {
            "source_state": True if source_state is not None else None,
            "previous_data": True if previous is not None else None,
            "source_state_sha256": _rolling_json_digest(source_state),
            "previous_data_sha256": _rolling_json_digest(previous),
        }
        _write_json_atomic(seed_index_path, seed_index)
    # Reject unusable saved history before run and evidence collection.
    previous_history = _compatible_rolling_previous_history(previous, config)
    if previous_history is not None:
        _validate_history_rows(previous_history, config, now, require_newest_date=False)
    previous_data_path = seed_dir / "previous-data.json" if previous is not None else None
    resumed = (work_dir / "collection-checkpoint.json").exists()
    collection_checkpoint = RollingCollectionCheckpoint(work_dir, {
        "now": now, "config": config, "execution_source": execution_source,
        "bundle_identity": rolling_bundle_source(prompt_path),
        "source_schema": ROLLING_SOURCE_STATE_SCHEMA_VERSION,
        "parser": ROLLING_EVIDENCE_PARSER_VERSION,
        "selection_policy": ROLLING_ARTIFACT_SELECTION_POLICY_VERSION,
        "evidence_schema": ROLLING_TEST_EVIDENCE_CACHE_SCHEMA_VERSION,
        "force_full": force_full, "chart_url": chart_url, "data_url": data_url,
        "pr_chart_url": pr_chart_url, "inputs": seed_index,
        "prepare_context_sha256": (
            hashlib.sha256((work_dir / "prepare-context.json").read_bytes()).hexdigest()
            if (work_dir / "prepare-context.json").exists() else None
        ),
    })
    prior_source_state = source_state if isinstance(source_state, dict) else {}
    refresh = select_rolling_refresh(
        config,
        now,
        source_state,
        force_full=force_full,
    )
    dates = refresh["dates"]
    lane_dates = refresh["lane_dates"]
    pr_dates = refresh["pr_dates"]
    if require_incremental:
        full_dates = _rolling_dates(now, _rolling_source_retention_days(config))
        if pr_dates == full_dates and all(days == full_dates for days in lane_dates.values()):
            raise ValueError("refresh would rebuild all CI history; use an explicit manual rebuild "
                             "or restore a compatible seed with retained dates")
    command_counts = defaultdict(int)
    def tracked_command_runner(command, **kwargs):
        command_counts[tuple(command)] += 1
        return command_runner(command, **kwargs)

    tracked_command_runner.checkpoint = collection_checkpoint
    tracked_command_runner.collection_now = now
    tracked_command_runner.record_provider_attempts = _provider_retry_recorder(work_dir)
    raw_dirs_by_lane = {}
    lane_seconds = {}
    collection_started = time.monotonic()
    pr_lane = config["pr_ci"]
    pr_lane_started = time.monotonic()
    pr_raw_dir = work_dir / f"raw-{pr_lane['id']}"
    _collect_github_lane(pr_lane, pr_dates, pr_raw_dir, tracked_command_runner)
    lane_seconds[pr_lane["id"]] = round(
        time.monotonic() - pr_lane_started,
        3,
    )
    for lane in config["lanes"]:
        lane_started = time.monotonic()
        raw_dir = work_dir / f"raw-{lane['id']}"
        raw_dirs_by_lane[lane["id"]] = raw_dir
        if lane["provider"] == "github-actions":
            _collect_github_lane(
                lane,
                lane_dates[lane["id"]],
                raw_dir,
                tracked_command_runner,
                # The PR lane's daily buckets hold every event for the shared workflow,
                # but only for the PR refresh dates; a lane collecting more dates (for
                # example, newly added) queries the provider itself.
                daily_source_dir=(
                    pr_raw_dir
                    if lane.get("workflow") == pr_lane.get("workflow")
                    and set(lane_dates[lane["id"]]) <= set(pr_dates)
                    else None
                ),
            )
        elif lane["provider"] == "azure-devops":
            _collect_azdo_lane(lane, lane_dates[lane["id"]], raw_dir, tracked_command_runner)
        lane_seconds[lane["id"]] = round(time.monotonic() - lane_started, 3)
    prepared = work_dir / "prepared"
    prepare_rolling_inputs(
        next(iter(raw_dirs_by_lane.values())),
        prepared,
        now,
        config_path=config_path,
        raw_dirs_by_lane=raw_dirs_by_lane,
        expected_dates=lane_dates,
        allow_empty_refresh=True,
    )
    refreshed_records = _load_json(prepared / "runs.json")
    refreshed_pr_records, _ = _prepare_github_lane_dir(
        pr_raw_dir,
        pr_lane,
        now,
        expected_dates=pr_dates,
    )
    source_state = merge_rolling_source_state(
        source_state,
        refreshed_records,
        config,
        now,
        lane_dates,
        refresh["mode"],
        refreshed_pr_records=refreshed_pr_records,
        pr_refresh_dates=pr_dates,
    )
    _write_json(
        prepared / "runs.json",
        source_state["records"] + source_state["pr_ci_records"],
    )
    collection_seconds = round(time.monotonic() - collection_started, 3)

    evidence_processing_started = time.monotonic()
    diagnostics_path = work_dir / "diagnostics.json"
    evidence_input = source_state.get("evidence") or {}
    evidence_metrics = {}
    diagnostics, evidence_cache = build_rolling_test_evidence(
        source_state["records"],
        config,
        now,
        evidence_input,
        lambda run: _fetch_rolling_run_artifacts(
            run,
            tracked_command_runner,
        ),
        lambda artifact, deadline, max_bytes: _download_rolling_artifact(
            artifact,
            tracked_command_runner,
            deadline=deadline,
            max_bytes=max_bytes,
        ),
        force_full=force_full,
        metrics=evidence_metrics,
        collection_checkpoint=collection_checkpoint,
        refresh_dates=lane_dates,
    )
    for row in source_state["records"]:
        if (row["source"] == "azure-devops"
                and _day(row["created_at"]) not in lane_dates[row["lane_id"]]
                and (key := f"{row['identity']}:1") in evidence_input.get("attempts", {})):
            evidence_cache["attempts"][key] = evidence_input["attempts"][key]
    source_state["evidence"] = evidence_cache
    _write_json(diagnostics_path, diagnostics)
    if cache_path is not None:
        _write_json_atomic(cache_path, evidence_cache)
    evidence_processing_seconds = round(
        time.monotonic() - evidence_processing_started,
        3,
    )
    report_computation_started = time.monotonic()
    data = compute_rolling_health(
        prepared / "runs.json",
        diagnostics_path,
        now,
        config_path=config_path,
        previous_data_path=previous_data_path,
        allow_empty=True,
    )
    report_computation_seconds = round(
        time.monotonic() - report_computation_started,
        3,
    )
    data["collection"] = {
        "complete": True,
        "source_seed": source_seed,
        "resumed": resumed,
        "timing_scope": "current_execution",
        "mode": refresh["mode"],
        "refresh_selection": refresh["selection"],
        "refresh_dates": dates,
        "lane_refresh_dates": lane_dates,
        "pr_refresh_dates": pr_dates,
        # Dates where at least one lane or PR CI reused cached records.
        "reused_dates": sorted(set(refresh["full_dates"]) - _rolling_fully_refreshed(lane_dates, pr_dates)),
        "reused_date_observations": {
            day: (prior_source_state.get("date_observed_at") or {}).get(day)
            for day in sorted(set(refresh["full_dates"]) - _rolling_fully_refreshed(lane_dates, pr_dates))
        },
        "reuse_provenance": {
            "status": "previously_collected_not_reverified",
            "last_full_reconciliation": prior_source_state.get("last_full_reconciliation"),
            "evidence_observed_at": "preserved_per_attempt",
        },
        "fetched_records": len(refreshed_records),
        "fetched_pr_records": len(refreshed_pr_records),
        "active_records": len(source_state["records"]),
        "active_pr_records": len(source_state["pr_ci_records"]),
        "reused_records": sum(
            1
            for record in source_state["records"]
            if _day(record.get("created_at"))
            not in _rolling_lane_refresh_dates(lane_dates, record.get("lane_id"))
        ),
        "replaced_records": sum(
            1
            for record in prior_source_state.get("records") or []
            if _day(record.get("created_at"))
            in _rolling_lane_refresh_dates(lane_dates, record.get("lane_id"))
        ),
        "lane_seconds": lane_seconds,
        "provider_commands": sum(command_counts.values()),
        "provider_retries": sum(
            max(0, count - 1) for count in command_counts.values()
        ),
        "evidence": evidence_metrics,
        "collection_seconds": collection_seconds,
        "source_freshness": summarize_rolling_source_freshness(
            source_state, config, now
        ),
    }
    data["execution_source"] = execution_source
    data_path = work_dir / "rolling-health.json"
    state_writing_started = time.monotonic()
    write_rolling_source_state(source_state_path, source_state)
    state_writing_seconds = round(
        time.monotonic() - state_writing_started,
        3,
    )
    data["collection"]["phase_seconds"] = {
        "evidence_processing_seconds": evidence_processing_seconds,
        "report_computation_seconds": report_computation_seconds,
        "state_writing_seconds": state_writing_seconds,
    }
    data["collection"]["total_seconds"] = round(time.monotonic() - started, 3)
    _write_json(data_path, data)
    checkpoint_data_path = work_dir / "collection-data.json"
    _write_json_atomic(checkpoint_data_path, data)
    _write_json_atomic(
        work_dir / "collection-ready.json",
        {
            "schema": 3,
            "now": now,
            "prepare_context_sha256": collection_checkpoint.identity["prepare_context_sha256"],
            "computed_data_sha256": hashlib.sha256(
                checkpoint_data_path.read_bytes()
            ).hexdigest(),
            "source_state_sha256": hashlib.sha256(
                source_state_path.read_bytes()
            ).hexdigest(),
        },
    )
    rendering_started = time.monotonic()
    # The canvas renders the HTML report only; PNG charts were for issue posts.
    if pr_chart_url is None:
        pr_chart_url = chart_url.replace("rolling-health.png", "pr-ci-health.png")
    body = render_rolling_body(data, chart_url, data_url, pr_chart_url)
    rendering_seconds = round(time.monotonic() - rendering_started, 3)
    validation_started = time.monotonic()
    validate_rolling_body(body, data)
    validation_seconds = round(time.monotonic() - validation_started, 3)
    data["collection"]["phase_seconds"] = {
        "evidence_processing_seconds": evidence_processing_seconds,
        "report_computation_seconds": report_computation_seconds,
        "rendering_seconds": rendering_seconds,
        "validation_seconds": validation_seconds,
        "state_writing_seconds": state_writing_seconds,
    }
    data["collection"]["total_seconds"] = round(time.monotonic() - started, 3)
    _write_json(data_path, data)
    (work_dir / "body.md").write_text(body, encoding="utf-8")
    _write_json(work_dir / "rolling-health-public.json", data)
    _write_json(work_dir / "collection-metrics.json", data["collection"])
    return {
        "data": str(data_path),
        "body": str(work_dir / "body.md"),
        "public_json": str(work_dir / "rolling-health-public.json"),
        "cache": str(cache_path),
        "source_state": str(source_state_path),
        "metrics": str(work_dir / "collection-metrics.json"),
    }


# ----------------------------------------------------------------------------- subcommands: rolling-compute / rolling-render
def _in_window(ts, start, end, include_start=True):
    value = _parse(ts)
    if value is None:
        return False
    return (value >= start if include_start else value > start) and value <= end


def _lane_key(source, branch):
    return f"{source}:{branch}"


def _run_source(run):
    return run.get("source") or "github"


def _count_initial(runs, source, branch, start=None, end=None, dates=None):
    selected = [
        run
        for run in runs
        if _run_source(run) == source
        and run.get("branch") == branch
        and run.get("counted")
        and (
            _day(run.get("created_at")) in dates
            if dates is not None
            else _in_window(run.get("created_at"), start, end)
        )
    ]
    successes = sum(1 for run in selected if run.get("initial_conclusion") == "success")
    return [successes, len(selected)]


def _meaningful_delta(current, prior):
    current_success, current_total = current
    prior_success, prior_total = prior
    if not current_total or not prior_total:
        return {"label": "—", "delta": None, "meaningful": False}
    current_rate = 100 * current_success / current_total
    prior_rate = 100 * prior_success / prior_total
    delta = current_rate - prior_rate
    current_ci = _wilson(current_success, current_total)
    prior_ci = _wilson(prior_success, prior_total)
    intervals_separate = current_ci[0] > prior_ci[1] or current_ci[1] < prior_ci[0]
    outcome_difference = abs(
        current_success - round(prior_total and prior_success / prior_total * current_total)
    )
    meaningful = intervals_separate or (abs(delta) >= 10 and outcome_difference >= 3)
    if not meaningful:
        label = "≈ flat"
    elif delta > 0:
        label = f"↑ {round(delta)} pts"
    else:
        label = f"↓ {abs(round(delta))} pts"
    return {"label": label, "delta": round(delta, 1), "meaningful": meaningful}


def _failure_change(current, prior):
    change = _meaningful_delta(current, prior)
    if change["delta"] is None:
        direction = "—"
    else:
        current_rate = round(100 * current[0] / current[1])
        prior_rate = round(100 * prior[0] / prior[1])
        if current_rate < prior_rate:
            direction = "🟢 Improving"
        elif current_rate > prior_rate:
            direction = "🔴 Worsening"
        else:
            direction = "⚪ Flat"
    return {**change, "direction": direction}


def _rate_cell(value):
    success, total = value
    return f"{success}/{total} · {round(100 * success / total)}%" if total else "—"


def _health_signal(value, thresholds, *, target=ROLLING_HEALTH_TARGETS["rolling_ci"]):
    if value is None:
        return {"level": "unavailable", "label": "Unavailable"}
    passed, total = value
    if not total:
        return {"level": "none", "label": "⚪ No data"}
    # Compare counts directly so display rounding cannot move a boundary.
    if 10000 * passed >= total * target * thresholds["green"]:
        return {"level": "green", "label": "🟢 Healthy"}
    if 10000 * passed >= total * target * thresholds["orange"]:
        return {"level": "orange", "label": "🟠 Watch"}
    return {"level": "red", "label": "🔴 Unhealthy"}


def _family_counts(evidence_runs, dates):
    counts = defaultdict(set)
    for run in evidence_runs:
        if _day(run.get("created_at")) not in dates:
            continue
        for family_id in run.get("family_ids") or []:
            counts[family_id].add(run["id"])
    return counts


def _completed_dates(now, count):
    """Historical completed-date policy, retained only for old report recovery."""
    end = _parse(now).astimezone(dt.timezone.utc).date() - dt.timedelta(days=1)
    return [(end - dt.timedelta(days=offset)).isoformat() for offset in range(count - 1, -1, -1)]


def _rolling_dates(now, count):
    end = _parse(now).astimezone(dt.timezone.utc).date()
    return [(end - dt.timedelta(days=offset)).isoformat() for offset in range(count - 1, -1, -1)]


def rolling_report_dates(data, count):
    policy = data.get("collection_policy")
    if policy is None:
        return _completed_dates(data["now"], count)
    if policy != ROLLING_COLLECTION_POLICY:
        raise ValueError("unsupported rolling collection policy")
    return _rolling_dates(data["now"], count)


def _add_rolling_rates(rows, window_days):
    for index, row in enumerate(rows):
        if index + 1 < window_days:
            row["rolling_pass_rate"] = None
            row["rolling_passed"] = None
            row["rolling_failed"] = None
            continue
        window = rows[index - window_days + 1:index + 1]
        passed = sum(item["passed"] for item in window)
        failed = sum(item["failed"] for item in window)
        total = passed + failed
        row["rolling_pass_rate"] = round(100 * passed / total, 1) if total else None
        row["rolling_passed"] = passed
        row["rolling_failed"] = failed
    return rows


def build_rolling_history(runs, config, now, retention_days=None):
    config = validate_rolling_config(config)
    retention_days = retention_days or config["history_retention_days"]
    dates = _rolling_dates(now, retention_days)
    lanes = {}
    for lane in config["lanes"]:
        by_day = {day: {"date": day, "passed": 0, "failed": 0} for day in dates}
        for run in runs:
            if run.get("lane_id") != lane["id"] or not run.get("counted"):
                continue
            if _parse(run["created_at"]) > _parse(now):
                continue
            day = _day(run.get("created_at"))
            if day not in by_day:
                continue
            if run.get("initial_conclusion") == "success":
                by_day[day]["passed"] += 1
            else:
                by_day[day]["failed"] += 1
        lanes[lane["id"]] = _add_rolling_rates(
            [by_day[day] for day in dates],
            config["rolling_window_days"],
        )
    return {
        "lane_identity": _rolling_lane_identity(config),
        "coverage": {
            "start": dates[0],
            "end": dates[-1],
            "days": len(dates),
            "reduced": len(dates) < config["history_retention_days"],
        },
        "lanes": lanes,
    }


def _rolling_lane_identity(config):
    return [
        {
            "id": lane["id"],
            "provider": lane["provider"],
            "workflow": lane.get("workflow"),
            "event": lane.get("event"),
            "branch": lane.get("branch"),
            "organization": lane.get("organization"),
            "project": lane.get("project"),
            "definition_id": lane.get("definition_id"),
            "definition_name": lane.get("definition_name"),
            "eligible_reasons": sorted(lane.get("eligible_reasons") or []),
            "diagnostics": bool(lane.get("diagnostics")),
        }
        for lane in config["lanes"]
    ]


def _rolling_source_state_identity(config):
    config = validate_rolling_config(config)
    return {
        "rolling_window_days": config["rolling_window_days"],
        "graph_history_days": config["graph_history_days"],
        "evidence_parser_version": ROLLING_EVIDENCE_PARSER_VERSION,
        "lanes": _rolling_lane_identity(config),
        "pr_ci": {
            key: config["pr_ci"].get(key)
            for key in (
                "id",
                "provider",
                "workflow",
                "event",
                "attempt_one_population",
            )
        },
    }


def _rolling_shared_identity(identity):
    """The source-state identity minus its lane list. Lanes are cached independently, so
    adding, removing or changing one lane must not discard the other lanes' records."""
    if not isinstance(identity, dict):
        return None
    return {key: value for key, value in identity.items() if key != "lanes"}


def _rolling_reusable_lane_ids(source_state, config):
    """Lane ids whose cached records can be reused: the lane is still configured with
    exactly the identity (workflow, event, branch, definition, ...) it was collected with."""
    identity = source_state.get("identity") if isinstance(source_state, dict) else None
    prior = (identity or {}).get("lanes") if isinstance(identity, dict) else None
    if not isinstance(prior, list):
        return set()
    current = {lane["id"]: lane for lane in _rolling_lane_identity(config)}
    # A cached Azure result without the provider outcome cannot be reclassified.
    missing_outcomes = {record["lane_id"] for record in source_state.get("records", [])
                        if record.get("source") == "azure-devops"
                        and record.get("outcome_policy_version") != ROLLING_AZDO_OUTCOME_POLICY_VERSION
                        and "provider_result" not in record}
    def population(lane):
        if lane is None or lane["provider"] != "azure-devops":
            return lane
        return {key: value for key, value in {
            **lane, "branch": lane["branch"].removeprefix("refs/heads/"),
            "event": "build", "source_id": _azdo_source_id(lane),
        }.items() if key not in {"definition_name", "organization", "project"}}

    return {lane.get("id") for lane in prior
            if isinstance(lane, dict) and population(current.get(lane.get("id"))) == population(lane)
            and lane.get("id") not in missing_outcomes}


def _rolling_lane_refresh_dates(refresh_dates, lane_id):
    """refresh_dates is one date set for every lane, or a {lane_id: dates} mapping."""
    if isinstance(refresh_dates, dict):
        return set(refresh_dates.get(lane_id) or ())
    return set(refresh_dates)


def _rolling_fully_refreshed(lane_dates, pr_dates):
    """Dates refreshed for every lane and for PR CI."""
    return set(pr_dates).intersection(*map(set, lane_dates.values()))


def _compatible_rolling_previous_history(previous_data, config):
    previous_history = previous_data.get("history") if previous_data else None
    if (
        previous_history
        and previous_history.get("lane_identity") != _rolling_lane_identity(config)
    ):
        previous_config = previous_data.get("config")
        try:
            previous_identity = (
                _rolling_source_state_identity(previous_config) if previous_config else None)
        except _RollingReleasePopulationError:
            # For example, old discovery admitted release/<user>/<topic>.
            # Its history is not the current population; never reuse its counts.
            previous_identity = None
        if previous_identity == _rolling_source_state_identity(config):
            previous_history = json.loads(json.dumps(previous_history))
            previous_history["lane_identity"] = _rolling_lane_identity(config)
        else:
            previous_history = None
    return previous_history


def _rolling_source_retention_days(config):
    return max(
        config["history_retention_days"],
        config["rolling_window_days"] * 2,
        config["graph_history_days"] + config["rolling_window_days"] - 1,
    )


def _validate_rolling_source_state(source_state, config, *, now=None):
    observations = source_state.get("date_observed_at")
    if observations is not None:
        if not isinstance(observations, dict):
            raise ValueError("rolling source date observations are invalid")
        for day, timestamp in observations.items():
            dt.date.fromisoformat(day)
            if timestamp is not None:
                parsed = _parse(timestamp)
                if parsed is None or parsed.tzinfo is None:
                    raise ValueError("rolling source date observation timestamp is invalid")
    complete_dates = source_state.get("complete_dates")
    records = source_state.get("records")
    if not isinstance(complete_dates, list) or any(
        not isinstance(day, str) for day in complete_dates
    ):
        raise ValueError("rolling source state complete_dates is invalid")
    if len(set(complete_dates)) != len(complete_dates):
        raise ValueError("rolling source state contains duplicate complete dates")
    if not isinstance(records, list):
        raise ValueError("rolling source state records is invalid")
    # Records belong to the lanes the state was collected for, which can differ from the
    # current configuration's lanes; merge_rolling_source_state drops removed lanes.
    identity_lanes = (source_state.get("identity") or {}).get("lanes")
    lane_ids = (
        {lane.get("id") for lane in identity_lanes if isinstance(lane, dict)}
        if isinstance(identity_lanes, list)
        else {lane["id"] for lane in config["lanes"]}
    )
    identities = [record.get("identity") for record in records]
    if any(identity is None for identity in identities) or len(set(identities)) != len(
        identities
    ):
        raise ValueError("rolling source state contains duplicate or missing identities")
    for record in records:
        if (
            record.get("lane_id") not in lane_ids
            or _day(record.get("created_at")) not in complete_dates
        ):
            raise ValueError("rolling source state record population is invalid")
        if now is not None and _parse(record["created_at"]) > _parse(now):
            raise ValueError("rolling source state contains runs after the invocation cutoff")
        _validate_rolling_record_source_refresh(record)
    pr_complete_dates = source_state.get("pr_ci_complete_dates") or []
    pr_records = source_state.get("pr_ci_records") or []
    if not isinstance(pr_complete_dates, list) or any(
        not isinstance(day, str) for day in pr_complete_dates
    ):
        raise ValueError("rolling source state pr_ci_complete_dates is invalid")
    if len(set(pr_complete_dates)) != len(pr_complete_dates):
        raise ValueError("rolling source state contains duplicate PR CI complete dates")
    if not isinstance(pr_records, list):
        raise ValueError("rolling source state pr_ci_records is invalid")
    pr_identities = [record.get("identity") for record in pr_records]
    if any(identity is None for identity in pr_identities) or len(
        set(pr_identities)
    ) != len(pr_identities):
        raise ValueError("rolling source state contains duplicate or missing PR identities")
    for record in pr_records:
        if (
            record.get("lane_id") != config["pr_ci"]["id"]
            or _day(record.get("created_at")) not in pr_complete_dates
        ):
            raise ValueError("rolling source state PR CI population is invalid")
        if now is not None and _parse(record["created_at"]) > _parse(now):
            raise ValueError("rolling source state contains runs after the invocation cutoff")
        _validate_rolling_record_source_refresh(record)
    evidence = source_state.get("evidence")
    if not isinstance(evidence, dict):
        raise ValueError("rolling source state evidence cache is invalid")
    if (
        evidence.get("schema_version")
        != ROLLING_TEST_EVIDENCE_CACHE_SCHEMA_VERSION
        or evidence.get("parser_version") != ROLLING_EVIDENCE_PARSER_VERSION
        or evidence.get("selection_policy_version")
        != ROLLING_ARTIFACT_SELECTION_POLICY_VERSION
        or not isinstance(evidence.get("attempts"), dict)
    ):
        raise ValueError("rolling source state evidence cache is incompatible")


def _validate_rolling_record_source_refresh(record):
    freshness = record.get("source_refresh")
    if freshness is None:
        return
    if (
        not record.get("counted")
        or not isinstance(freshness, dict)
        or freshness.get("status") != "carried_forward_unverified"
        or set(freshness)
        != {
            "status",
            "first_missing_at",
            "last_missing_at",
            "last_verified_full_refresh",
        }
    ):
        raise ValueError("rolling source state record refresh provenance is invalid")
    try:
        first_missing = _parse(freshness.get("first_missing_at"))
        last_missing = _parse(freshness.get("last_missing_at"))
    except (TypeError, ValueError) as exc:
        raise ValueError(
            "rolling source state record refresh provenance is invalid"
        ) from exc
    last_verified = freshness.get("last_verified_full_refresh")
    try:
        verified_date = dt.date.fromisoformat(last_verified) if last_verified else None
    except (TypeError, ValueError):
        verified_date = None
    if (
        first_missing is None
        or first_missing.tzinfo is None
        or last_missing is None
        or last_missing.tzinfo is None
        or last_missing < first_missing
        or (
            last_verified is not None
            and (
                not isinstance(last_verified, str)
                or verified_date is None
                or verified_date.isoformat() != last_verified
                or verified_date > first_missing.date()
            )
        )
    ):
        raise ValueError("rolling source state record refresh provenance is invalid")


def summarize_rolling_source_freshness(source_state, config, now, *, include_partial=True):
    config = validate_rolling_config(config)
    date_range = _rolling_dates if include_partial else _completed_dates
    completed = date_range(now, config["rolling_window_days"] * 2)
    current_dates = set(completed[-config["rolling_window_days"]:])
    prior_dates = set(completed[:-config["rolling_window_days"]])
    chart_dates = set(
        date_range(
            now,
            config["graph_history_days"] + config["rolling_window_days"] - 1,
        )
    )
    weekday_dates = set(_completed_weekday_dates(_parse(now)))
    groups = {}
    for population, key in (
        ("reliability", "records"),
        ("pr_ci", "pr_ci_records"),
    ):
        for record in source_state.get(key) or []:
            freshness = record.get("source_refresh")
            if freshness is None:
                continue
            _validate_rolling_record_source_refresh(record)
            lane_id = record["lane_id"]
            group = groups.setdefault(
                (population, lane_id),
                {
                    "population": population,
                    "lane_id": lane_id,
                    "count": 0,
                    "source_dates": [],
                    "first_missing_at": [],
                    "last_missing_at": [],
                    "last_verified_full_refresh_dates": set(),
                    "last_verified_unknown": False,
                    "affected": set(),
                },
            )
            day = _day(record["created_at"])
            group["count"] += 1
            group["source_dates"].append(day)
            group["first_missing_at"].append(freshness["first_missing_at"])
            group["last_missing_at"].append(freshness["last_missing_at"])
            verified = freshness["last_verified_full_refresh"]
            if verified is None:
                group["last_verified_unknown"] = True
            else:
                group["last_verified_full_refresh_dates"].add(verified)
            if day in current_dates:
                group["affected"].add("current_window")
            if day in prior_dates:
                group["affected"].add("prior_window")
            if day in weekday_dates:
                group["affected"].add("last_five_weekdays")
            if day in chart_dates:
                group["affected"].add("rolling_chart")

    window_order = (
        "current_window",
        "prior_window",
        "last_five_weekdays",
        "rolling_chart",
    )
    ordered_lanes = {
        lane["id"]: index for index, lane in enumerate(config["lanes"])
    }
    ordered_lanes[config["pr_ci"]["id"]] = len(ordered_lanes)
    result = []
    for group in sorted(
        groups.values(),
        key=lambda item: (
            item["population"] != "reliability",
            ordered_lanes.get(item["lane_id"], len(ordered_lanes)),
        ),
    ):
        verified_dates = sorted(group["last_verified_full_refresh_dates"])
        result.append(
            {
                "population": group["population"],
                "lane_id": group["lane_id"],
                "count": group["count"],
                "source_date_start": min(group["source_dates"]),
                "source_date_end": max(group["source_dates"]),
                "first_missing_at": min(group["first_missing_at"]),
                "last_missing_at": max(group["last_missing_at"]),
                "last_verified_full_refresh_dates": verified_dates,
                "last_verified_unknown": group["last_verified_unknown"],
                "affected_windows": [
                    window for window in window_order if window in group["affected"]
                ],
            }
        )
    return {"total": sum(group["count"] for group in result), "groups": result}


# Once a week the collector re-lists recent days to pick up provider changes an
# incremental refresh cannot see: an older run rerun later (changing its result after
# reruns), a deleted run, or a run an earlier listing missed. Late reruns happen within
# days of the original run, so only the last RECHECK_DAYS are re-listed; older days
# keep their cached records.
ROLLING_RECHECK_INTERVAL_DAYS = 7
ROLLING_RECHECK_DAYS = 30


def _rolling_recheck_dates(full_dates):
    # At short retention, preserve the oldest covered day rather than turning
    # a weekly recheck into a rebuild. The refresh plan still fills missing days.
    return set(full_dates[1:][-ROLLING_RECHECK_DAYS:])


def _rolling_reconciliation_age(last_full, newest):
    try:
        return (dt.date.fromisoformat(newest) - dt.date.fromisoformat(last_full)).days
    except (TypeError, ValueError):
        return None


def _rolling_previous_rerun_days(full_dates, last_full):
    # A rerun can change a completed run after it ages out of the current recheck window.
    previous_start = dt.date.fromisoformat(last_full) - dt.timedelta(days=ROLLING_RECHECK_DAYS)
    return {day for day in full_dates[1:-ROLLING_RECHECK_DAYS] if day >= previous_start.isoformat()}


def _rolling_partial_days(dates, observations):
    # A list taken during the UTC day cannot account for runs created later that day.
    return {day for day in dates[:-1]
            if (stamp := _parse(observations.get(day))) is not None
            and stamp.astimezone(dt.timezone.utc).date() <= dt.date.fromisoformat(day)}


def select_rolling_refresh(config, now, source_state=None, force_full=False):
    config = validate_rolling_config(config)
    full_dates = _rolling_dates(now, _rolling_source_retention_days(config))
    pr_full_dates = list(full_dates)
    source_state_is_dict = isinstance(source_state, dict)
    prior_evidence = (
        source_state.get("evidence") or {} if source_state_is_dict else {}
    )
    prior_identity_matches = (
        _rolling_shared_identity(source_state.get("identity"))
        == _rolling_shared_identity(_rolling_source_state_identity(config))
        if source_state_is_dict
        else False
    )
    compatible = (
        source_state_is_dict
        and source_state.get("schema_version")
        == ROLLING_SOURCE_STATE_SCHEMA_VERSION
        and prior_identity_matches
        and prior_evidence.get("schema_version")
        == ROLLING_TEST_EVIDENCE_CACHE_SCHEMA_VERSION
        and prior_evidence.get("parser_version")
        == ROLLING_EVIDENCE_PARSER_VERSION
        and prior_evidence.get("selection_policy_version")
        == ROLLING_ARTIFACT_SELECTION_POLICY_VERSION
    )
    complete_dates = set()
    pr_complete_dates = set()
    last_full = None
    missing_dates = set()
    days_since_last_full = None
    seed_lane_coverage = {}
    saved_coverage = {}
    global_observations = {}
    if compatible:
        if not force_full:
            _validate_rolling_source_state(source_state, config)
        complete_dates = set(source_state.get("complete_dates") or [])
        pr_complete_dates = set(source_state.get("pr_ci_complete_dates") or [])
        missing_dates = (set(full_dates) - complete_dates) | (
            set(pr_full_dates) - pr_complete_dates
        )
        seed_lane_coverage = source_state.get("seed_lane_coverage", {})
        saved_coverage = source_state.get("lane_coverage", {})
        global_observations = source_state.get("date_observed_at") or {}
        last_full = source_state.get("last_full_reconciliation")
        if any(set(value["dates"]) != (pr_complete_dates if lane_id == config["pr_ci"]["id"] else complete_dates)
               or value["last_full"] != last_full for lane_id, value in saved_coverage.items()):
            seed_lane_coverage = saved_coverage
        for coverage in seed_lane_coverage.values():
            missing_dates.update(set(full_dates) - set(coverage["dates"]))
        days_since_last_full = _rolling_reconciliation_age(last_full, full_dates[-1])
    if force_full:
        mode = "forced-full"
        reason = "forced_full"
    elif not compatible:
        mode = "bootstrap"
        reason = (
            "initial_bootstrap"
            if source_state is None
            else "source_state_incompatible"
        )
    elif seed_lane_coverage:
        mode = "incremental"
        reason = "per_lane_seed_coverage"
    elif days_since_last_full is None or days_since_last_full < 0:
        mode = "periodic-full"
        reason = "invalid_reconciliation_date"
    elif days_since_last_full >= ROLLING_RECHECK_INTERVAL_DAYS:
        mode = "weekly-recheck"
        reason = "weekly_recheck"
    else:
        mode = "incremental"
        reason = "recent_and_missing_dates"
    incremental_dates = set(full_dates[-3:])
    unfinished_dates = {
        _day(record.get("created_at"))
        for key in ("records", "pr_ci_records")
        for record in (source_state.get(key) or [] if compatible else [])
        if record.get("final_status") not in (None, "completed")
    }.intersection(full_dates)
    retry_dates = set()
    if compatible and mode in ("incremental", "weekly-recheck"):
        for record in source_state.get("records") or []:
            if (not record.get("counted") or record.get("initial_conclusion") != "failure"
                    or record.get("source_refresh")):
                continue
            cached = prior_evidence["attempts"].get(_rolling_test_evidence_cache_key(record))
            if cached and _rolling_evidence_needs_retry(cached, record, now, False):
                retry_dates.add(_day(record.get("created_at")))
    retry_dates.intersection_update(full_dates)
    recent_dates = incremental_dates | unfinished_dates | retry_dates
    recheck_dates = _rolling_recheck_dates(full_dates)
    if mode == "weekly-recheck":
        recent_dates |= recheck_dates | _rolling_previous_rerun_days(full_dates, last_full)
    selected_dates = sorted(recent_dates | missing_dates)
    # A lane that is new, or whose identity changed, has no reusable records: collect its
    # full history while unchanged lanes refresh only the selected dates.
    reusable_lanes = (
        _rolling_reusable_lane_ids(source_state, config) if compatible else set()
    )
    full_history_lanes = []

    def dates_for(lane_id, full, reusable):
        if mode in ("incremental", "weekly-recheck") and reusable:
            observations = (seed_lane_coverage or saved_coverage).get(lane_id, {}).get(
                "date_observed_at", global_observations)
            partial = _rolling_partial_days(full, observations)
            if not seed_lane_coverage:
                return sorted(set(selected_dates) | partial)
            coverage = seed_lane_coverage.get(lane_id, {"dates": [], "last_full": None})
            lane_missing = (set(full) - set(coverage["dates"])) | partial
            age = _rolling_reconciliation_age(coverage["last_full"], full[-1])
            if age is not None and 0 <= age < ROLLING_RECHECK_INTERVAL_DAYS:
                return sorted(recent_dates | lane_missing)
            if age is not None and age >= ROLLING_RECHECK_INTERVAL_DAYS:
                return sorted(recent_dates | recheck_dates | lane_missing |
                              _rolling_previous_rerun_days(full, coverage["last_full"]))
        if compatible and (not reusable or (mode == "incremental" and seed_lane_coverage)):
            full_history_lanes.append(lane_id)
        return full

    lane_dates = {lane["id"]: dates_for(lane["id"], full_dates, lane["id"] in reusable_lanes)
                  for lane in config["lanes"]}
    pr_dates = dates_for(config["pr_ci"]["id"], pr_full_dates, compatible)
    return {
        "mode": mode,
        "dates": (
            sorted(set().union(*map(set, lane_dates.values())))
            if mode in ("incremental", "weekly-recheck") else full_dates
        ),
        "lane_dates": lane_dates,
        "full_dates": full_dates,
        "pr_dates": pr_dates,
        "pr_full_dates": pr_full_dates,
        "selection": {
            "reason": reason,
            "compatible_source_state": compatible,
            "prior_state_schema_version": (
                source_state.get("schema_version") if source_state_is_dict else None
            ),
            "prior_state_identity_matches": prior_identity_matches,
            "full_history_lanes": sorted(full_history_lanes),
            "prior_evidence_parser_version": prior_evidence.get("parser_version"),
            "prior_selection_policy_version": prior_evidence.get(
                "selection_policy_version"
            ),
            "prior_last_full_reconciliation": last_full,
            "days_since_last_full": days_since_last_full,
            "prior_complete_date_count": len(complete_dates),
            "prior_pr_ci_complete_date_count": len(pr_complete_dates),
            "missing_dates": sorted(missing_dates),
            "unfinished_dates": sorted(unfinished_dates),
            "negative_evidence_retry_dates": sorted(retry_dates),
            "overlap_days": 3,
            "reconciliation_interval_days": ROLLING_RECHECK_INTERVAL_DAYS,
            "recheck_days": ROLLING_RECHECK_DAYS,
            "missing_dates_outside_incremental_window": sorted(
                missing_dates - incremental_dates
            ),
        },
    }


def carry_rolling_unverified(record, last_full, missing_at):
    prior = record.get("source_refresh")
    if prior:
        return {**record, "source_refresh": {
            **prior, "last_missing_at": max(prior["last_missing_at"], missing_at)}}
    try:
        date = dt.date.fromisoformat(last_full)
    except (TypeError, ValueError):
        date = None
    return {**record, "source_refresh": {
        "status": "carried_forward_unverified",
        "first_missing_at": missing_at,
        "last_missing_at": missing_at,
        "last_verified_full_refresh": last_full if date is not None and last_full >= _day(record["created_at"]) else None,
    }}


def merge_rolling_source_state(
    source_state,
    refreshed_records,
    config,
    now,
    refresh_dates,
    mode,
    refreshed_pr_records=None,
    pr_refresh_dates=None,
):
    config = validate_rolling_config(config)
    if isinstance(source_state, dict) and source_state.get("identity", {}).get("lanes") is not None:
        source_state = _scope_cached_azure_rows(source_state)
    full_dates = set(_rolling_dates(now, _rolling_source_retention_days(config)))
    # refresh_dates is one date set for every lane, or {lane_id: dates} when lanes
    # refresh different dates (a newly added lane collects its full history).
    lane_refresh_dates = {
        lane["id"]: _rolling_lane_refresh_dates(refresh_dates, lane["id"])
        for lane in config["lanes"]
    }
    all_refresh_dates = set().union(*lane_refresh_dates.values())
    pr_refresh_dates = set(all_refresh_dates if pr_refresh_dates is None else pr_refresh_dates)
    # A date counts as freshly observed only when every lane and PR CI refreshed it; a
    # newly added lane collecting old dates must not make the other lanes' cached
    # records for those dates look re-verified.
    observed_dates = set(pr_refresh_dates).intersection(*lane_refresh_dates.values())
    # Records of removed lanes, or of lanes whose identity changed, describe another
    # population; they are never carried into the new state.
    reusable_lanes = _rolling_reusable_lane_ids(source_state, config)
    prior_evidence = (
        source_state.get("evidence") or {}
        if isinstance(source_state, dict)
        else {}
    )
    compatible_source = (
        isinstance(source_state, dict)
        and mode != "bootstrap"
        and source_state.get("schema_version")
        == ROLLING_SOURCE_STATE_SCHEMA_VERSION
        and _rolling_shared_identity(source_state.get("identity"))
        == _rolling_shared_identity(_rolling_source_state_identity(config))
        and prior_evidence.get("schema_version")
        == ROLLING_TEST_EVIDENCE_CACHE_SCHEMA_VERSION
        and prior_evidence.get("parser_version")
        == ROLLING_EVIDENCE_PARSER_VERSION
        and prior_evidence.get("selection_policy_version")
        == ROLLING_ARTIFACT_SELECTION_POLICY_VERSION
    )
    now_text = _parse(now).astimezone(dt.timezone.utc).isoformat().replace("+00:00", "Z")
    retained_missing = {"records": [], "pr_ci_records": []}
    if compatible_source:
        for key, refreshed, dates_of in (
            ("records", refreshed_records,
             lambda record: lane_refresh_dates.get(record.get("lane_id"), set())),
            ("pr_ci_records", refreshed_pr_records or [], lambda record: pr_refresh_dates),
        ):
            refreshed_ids = {
                record.get("identity")
                for record in refreshed
                if _day(record.get("created_at")) in full_dates.intersection(dates_of(record))
            }
            for prior_record in source_state.get(key) or []:
                if key == "records" and prior_record.get("lane_id") not in reusable_lanes:
                    continue
                if (
                    not prior_record.get("counted")
                    or _day(prior_record.get("created_at"))
                    not in full_dates.intersection(dates_of(prior_record))
                    or prior_record.get("identity") in refreshed_ids
                ):
                    continue
                retained_missing[key].append(carry_rolling_unverified(
                    prior_record, source_state.get("last_full_reconciliation"), now_text))

    records = list(retained_missing["records"])
    if isinstance(source_state, dict):
        records.extend(
            record
            for record in source_state.get("records") or []
            if record.get("lane_id") in reusable_lanes
            and _day(record.get("created_at"))
            in full_dates - lane_refresh_dates[record["lane_id"]]
        )
    records.extend(
        {
            **{key: value for key, value in record.items() if key != "source_refresh"}
        }
        for record in refreshed_records
        if _day(record.get("created_at"))
        in lane_refresh_dates.get(record.get("lane_id"), set())
    )
    lanes = {lane["id"]: lane for lane in config["lanes"]}
    records = [_apply_azdo_outcome_policy(record, lanes[record["lane_id"]]) for record in records]
    identities = [record.get("identity") for record in records]
    if any(identity is None for identity in identities) or len(set(identities)) != len(
        identities
    ):
        raise ValueError("rolling source state contains duplicate or missing identities")
    records.sort(
        key=lambda record: (
            record.get("created_at") or "",
            record.get("source") or "",
            str(record.get("id") or ""),
        )
    )
    last_full = (
        max(full_dates)
        if mode in ("bootstrap", "daily-full", "periodic-full", "weekly-recheck", "forced-full")
        else source_state.get("last_full_reconciliation")
    )
    pr_full_dates = set(full_dates)
    if mode == "incremental" and (coverage := source_state.get("seed_lane_coverage", source_state.get("lane_coverage"))):
        # A partial refresh cannot advance every lane's reconciliation date.
        recheck_dates = _rolling_recheck_dates(sorted(full_dates))
        reconciliations = [
            max(full_dates) if refreshed >= recheck_dates else coverage.get(lane_id, {}).get("last_full")
            for lane_id, refreshed in (*lane_refresh_dates.items(), (config["pr_ci"]["id"], pr_refresh_dates))
        ]
        last_full = min(reconciliations) if all(reconciliations) else None
    pr_records = list(retained_missing["pr_ci_records"])
    if isinstance(source_state, dict):
        pr_records.extend(
            record
            for record in source_state.get("pr_ci_records") or []
            if _day(record.get("created_at")) in pr_full_dates - pr_refresh_dates
        )
    pr_records.extend(
        {key: value for key, value in record.items() if key != "source_refresh"}
        for record in refreshed_pr_records or []
        if _day(record.get("created_at")) in pr_refresh_dates
    )
    pr_identities = [record.get("identity") for record in pr_records]
    if any(identity is None for identity in pr_identities) or len(
        set(pr_identities)
    ) != len(pr_identities):
        raise ValueError("rolling source state contains duplicate or missing PR identities")
    pr_records.sort(
        key=lambda record: (
            record.get("created_at") or "",
            str(record.get("id") or ""),
        )
    )
    coverage = {}
    prior = source_state or {}
    prior_coverage = prior.get("seed_lane_coverage", prior.get("lane_coverage", {}))
    for lane_id, refreshed in (*lane_refresh_dates.items(), (config["pr_ci"]["id"], pr_refresh_dates)):
        pr = lane_id == config["pr_ci"]["id"]
        previous = {}
        if compatible_source and (pr or lane_id in reusable_lanes):
            previous = prior_coverage.get(lane_id, {
                "dates": prior.get("pr_ci_complete_dates" if pr else "complete_dates", []),
                "date_observed_at": prior.get("date_observed_at") or {},
                "last_full": prior.get("last_full_reconciliation"),
            })
        dates = full_dates & (set(previous.get("dates", ())) | refreshed)
        stamps = previous.get("date_observed_at", {})
        reconciled = max(full_dates) if refreshed >= _rolling_recheck_dates(sorted(full_dates)) else previous.get("last_full")
        coverage[lane_id] = {"dates": sorted(dates), "last_full": reconciled,
                             "date_observed_at": {day: now_text if day in refreshed else stamps[day]
                                                  for day in dates if day in refreshed or stamps.get(day)}}
    return {
        "schema_version": ROLLING_SOURCE_STATE_SCHEMA_VERSION,
        "identity": _rolling_source_state_identity(config),
        "last_full_reconciliation": last_full,
        "lane_coverage": coverage,
        "date_observed_at": {
            day: now_text if day in observed_dates else (
                (source_state.get("date_observed_at") or {}).get(day)
                if isinstance(source_state, dict) else None
            )
            for day in sorted(full_dates.intersection(
                (set(source_state.get("complete_dates") or [])
                 if isinstance(source_state, dict) else set()) | all_refresh_dates
            ))
        },
        "complete_dates": sorted(
            (
                set(source_state.get("complete_dates") or [])
                if isinstance(source_state, dict)
                else set()
            )
            .intersection(full_dates)
            .union(all_refresh_dates)
        ),
        "records": records,
        "pr_ci_complete_dates": sorted(
            (
                set(source_state.get("pr_ci_complete_dates") or [])
                if isinstance(source_state, dict)
                else set()
            )
            .intersection(pr_full_dates)
            .difference(pr_refresh_dates)
            .union(pr_refresh_dates)
        ),
        "pr_ci_records": pr_records,
        "evidence": (
            source_state.get("evidence")
            if isinstance(source_state, dict)
            and source_state.get("schema_version")
            == ROLLING_SOURCE_STATE_SCHEMA_VERSION
            else _rolling_test_evidence_cache({})
        ),
    }


def _validate_history_rows(
    history,
    config,
    now,
    require_refresh_days=None,
    require_newest_date=True,
    include_partial=True,
):
    if history.get("lane_identity") != _rolling_lane_identity(config):
        raise ValueError("rolling history lane identity does not match configuration")
    expected_lane_ids = [lane["id"] for lane in config["lanes"]]
    if list(history.get("lanes", {})) != expected_lane_ids:
        raise ValueError("rolling history lane order does not match configuration")
    lane_dates = None
    for lane_id in expected_lane_ids:
        rows = history["lanes"][lane_id]
        dates = [row.get("date") for row in rows]
        if lane_dates is None:
            lane_dates = dates
        elif dates != lane_dates:
            raise ValueError("rolling history lanes do not share identical dates")
        parsed = [dt.date.fromisoformat(day) for day in dates]
        if any(
            right - left != dt.timedelta(days=1)
            for left, right in zip(parsed, parsed[1:])
        ):
            raise ValueError(f"rolling history lane {lane_id} contains date gaps")
    lane_dates = lane_dates or []
    expected_end = (_rolling_dates if include_partial else _completed_dates)(now, 1)[-1]
    if (
        lane_dates
        and require_newest_date
        and lane_dates[-1] != expected_end
    ):
        raise ValueError("rolling history does not end on the expected UTC date")
    if lane_dates and lane_dates[-1] > expected_end:
        raise ValueError("rolling history contains a future UTC date")
    if require_refresh_days and len(lane_dates) != require_refresh_days:
        raise ValueError(
            f"rolling refresh must contain {require_refresh_days} UTC dates"
        )
    return lane_dates


def merge_rolling_history(current, previous, config, now, refresh_days=None):
    config = validate_rolling_config(config)
    retention_days = _rolling_source_retention_days(config)
    refresh_days = refresh_days or retention_days
    _validate_history_rows(current, config, now, require_refresh_days=refresh_days)
    if previous is not None:
        _validate_history_rows(
            previous,
            config,
            now,
            require_newest_date=False,
        )
    # The comparison and chart need their full windows even at short retention.
    retention_dates = set(_rolling_dates(now, retention_days))
    lanes = {}
    for lane in config["lanes"]:
        lane_id = lane["id"]
        by_date = {}
        if previous:
            by_date.update({row["date"]: dict(row) for row in previous["lanes"][lane_id]})
        by_date.update({row["date"]: dict(row) for row in current["lanes"][lane_id]})
        rows = [by_date[day] for day in sorted(by_date) if day in retention_dates]
        lanes[lane_id] = _add_rolling_rates(rows, config["rolling_window_days"])
    dates = [row["date"] for row in lanes[config["lanes"][0]["id"]]]
    return {
        "lane_identity": _rolling_lane_identity(config),
        "coverage": {
            "start": dates[0],
            "end": dates[-1],
            "days": len(dates),
            "reduced": len(dates) < retention_days,
            "refresh_days": refresh_days,
        },
        "lanes": lanes,
    }


def _sum_history_rows(rows):
    passed = sum(row["passed"] for row in rows)
    failed = sum(row["failed"] for row in rows)
    return [passed, passed + failed]


def _assign_configured_lane(run, config):
    if run.get("lane_id"):
        return run["lane_id"]
    source = _run_source(run)
    for lane in config["lanes"]:
        if lane["provider"] == "github-actions" and source == "github":
            workflow = run.get("workflow") or "ci.yml"
            if (
                workflow == lane.get("workflow")
                and run.get("branch") == lane.get("branch")
                and (not lane.get("event") or run.get("event") in (None, lane["event"]))
            ):
                return lane["id"]
        if lane["provider"] == "azure-devops" and source == "azure-devops":
            branch = str(lane.get("branch") or "").removeprefix("refs/heads/")
            if run.get("branch") == branch:
                return lane["id"]
    return None


def _percentile(values, percentile):
    values = sorted(values)
    if not values:
        return None
    position = (len(values) - 1) * percentile
    lower = int(position)
    upper = min(lower + 1, len(values) - 1)
    return values[lower] + (values[upper] - values[lower]) * (position - lower)


def _pr_ci_duration_minutes(run):
    started = _parse(run.get("initial_started_at"))
    completed = _parse(run.get("initial_completed_at"))
    if started is None or completed is None:
        return None
    duration = (completed - started).total_seconds() / 60
    return duration if 0 <= duration <= 360 else None


def _classify_pr_ci_run(run, skip_success_under_minutes=None):
    conclusion = run.get("initial_conclusion")
    duration = _pr_ci_duration_minutes(run)
    if conclusion == "cancelled":
        return "superseded"
    if conclusion == "action_required":
        return "awaiting_approval"
    if conclusion == "startup_failure":
        return "startup_failure"
    if (conclusion == "success" and duration is not None
            and skip_success_under_minutes is not None and duration < skip_success_under_minutes):
        return "ci_skipped"
    if conclusion in ("success", "failure"):
        return conclusion
    return "incomplete"


def _pr_ci_period_stats(runs, skip_success_under_minutes=None):
    classified = [(run, _classify_pr_ci_run(run, skip_success_under_minutes)) for run in runs]
    evaluated = [
        (run, classification)
        for run, classification in classified
        if classification in ("success", "failure")
    ]
    initial_green = sum(
        1 for _, classification in evaluated if classification == "success"
    )
    initial_failed = len(evaluated) - initial_green
    final_green = sum(
        1 for run, _ in evaluated if run.get("final_conclusion") == "success"
    )
    recovered = sum(
        1
        for run, classification in evaluated
        if classification == "failure" and run.get("final_conclusion") == "success"
    )
    green_durations = [
        duration
        for run, classification in evaluated
        if classification == "success"
        and (duration := _pr_ci_duration_minutes(run)) is not None
    ]
    red_durations = [
        duration
        for run, classification in evaluated
        if classification == "failure"
        and (duration := _pr_ci_duration_minutes(run)) is not None
    ]
    attempt_one_durations = [
        duration
        for run, _ in evaluated
        if (duration := _pr_ci_duration_minutes(run)) is not None
    ]
    return {
        "triggered": len(runs),
        "evaluated": len(evaluated),
        "initial_green": initial_green,
        "final_green": final_green,
        "initial_failed": initial_failed,
        "rerun_recovered": recovered,
        "final_failed": sum(
            1 for run, _ in evaluated if run.get("final_conclusion") == "failure"
        ),
        "final_cancelled_after_rerun": sum(
            1 for run, _ in evaluated if run.get("final_conclusion") == "cancelled"
        ),
        "excluded": {
            key: sum(1 for _, classification in classified if classification == key)
            for key in (
                "superseded",
                "awaiting_approval",
                "ci_skipped",
                "startup_failure",
                "incomplete",
            )
        },
        "green_minutes": {
            "n": len(green_durations),
            "p50": _percentile(green_durations, 0.5),
            "p90": _percentile(green_durations, 0.9),
        },
        "red_minutes": {
            "n": len(red_durations),
            "p50": _percentile(red_durations, 0.5),
            "p90": _percentile(red_durations, 0.9),
        },
        "attempt_one_minutes": {
            "n": len(attempt_one_durations),
            "p50": _percentile(attempt_one_durations, 0.5),
            "p90": _percentile(attempt_one_durations, 0.9),
        },
        "duration_unreliable": sum(
            1 for run, _ in evaluated if _pr_ci_duration_minutes(run) is None
        ),
    }


def build_pr_ci_summary(runs, config, now):
    now_value = _parse(now).astimezone(dt.timezone.utc)
    window_days = config["rolling_window_days"]
    completed_dates = _rolling_dates(now, _rolling_source_retention_days(config))
    current_dates = completed_dates[-window_days:]
    prior_dates = completed_dates[-window_days * 2:-window_days]
    last_five_weekdays = _completed_weekday_dates(now_value)
    skip_minutes = config["pr_ci"].get("skip_success_under_minutes")

    def select(dates):
        date_set = set(dates)
        return [
            run
            for run in runs
            if run.get("lane_id") == config["pr_ci"]["id"]
            and _day(run.get("created_at")) in date_set
            and _parse(run["created_at"]) <= now_value
        ]

    trend = []
    for end_date in completed_dates[-config["graph_history_days"]:]:
        end = dt.date.fromisoformat(end_date)
        dates = [
            (end - dt.timedelta(days=offset)).isoformat()
            for offset in range(window_days - 1, -1, -1)
        ]
        stats = _pr_ci_period_stats(select(dates), skip_minutes)
        trend.append(
            {
                "date": end_date,
                "initial": (
                    100 * stats["initial_green"] / stats["evaluated"]
                    if stats["evaluated"]
                    else None
                ),
                "final": (
                    100 * stats["final_green"] / stats["evaluated"]
                    if stats["evaluated"]
                    else None
                ),
                "recovered": (
                    100 * stats["rerun_recovered"] / stats["evaluated"]
                    if stats["evaluated"]
                    else None
                ),
                "n": stats["evaluated"],
                "duration_p50": stats["attempt_one_minutes"]["p50"],
                "duration_p90": stats["attempt_one_minutes"]["p90"],
            }
        )
    return {
        "label": config["pr_ci"]["label"],
        "current": _pr_ci_period_stats(select(current_dates), skip_minutes),
        "prior": _pr_ci_period_stats(select(prior_dates), skip_minutes),
        "last_five_weekdays": _pr_ci_period_stats(select(last_five_weekdays), skip_minutes),
        "trend": trend,
    }


def compute_rolling_health(
    runs_path,
    diagnostics_path,
    now,
    config_path=None,
    previous_data_path=None,
    allow_empty=False,
):
    runs = _load_json(runs_path)
    diagnostics = _load_json(diagnostics_path)
    config = _load_rolling_config(config_path)
    for run in runs:
        run["lane_id"] = _assign_configured_lane(run, config)
    runs = [run for run in runs if run.get("lane_id")
            and _parse(run["created_at"]) <= _parse(now)]
    diagnostic_runs = diagnostics.get("runs", [])
    diagnostics_lane = config["diagnostics_lane"]
    diagnostic_lane_ids = _rolling_diagnostic_lane_ids(config)
    for run in diagnostic_runs:
        run["lane_id"] = run.get("lane_id") or _assign_configured_lane(run, config)
    diagnostic_runs = [
        run for run in diagnostic_runs if run.get("lane_id") in diagnostic_lane_ids
    ]
    now_value = _parse(now).astimezone(dt.timezone.utc)
    if not runs and not allow_empty:
        raise ValueError("rolling input has no normalized runs")
    current_history = build_rolling_history(
        runs,
        config,
        now,
        retention_days=_rolling_source_retention_days(config),
    )
    previous_data = _load_json(previous_data_path) if previous_data_path else None
    previous_history = _compatible_rolling_previous_history(previous_data, config)
    history = merge_rolling_history(
        current_history,
        previous_history,
        config,
        now,
        refresh_days=_rolling_source_retention_days(config),
    )
    window_days = config["rolling_window_days"]
    completed_dates = _rolling_dates(now, max(21, window_days * 2))
    current_dates = completed_dates[-window_days:]
    prior_dates = completed_dates[-window_days * 2:-window_days]
    current_date_set = set(current_dates)
    prior_date_set = set(prior_dates)
    last_five_weekdays = _completed_weekday_dates(now_value)
    last_five_weekday_set = set(last_five_weekdays)

    lanes = {}
    for lane in config["lanes"]:
        lane_rows = history["lanes"][lane["id"]]
        rows_by_date = {row["date"]: row for row in lane_rows}
        current = _sum_history_rows(
            [rows_by_date[day] for day in current_dates if day in rows_by_date]
        )
        prior = _sum_history_rows(
            [rows_by_date[day] for day in prior_dates if day in rows_by_date]
        )
        recent = _sum_history_rows(
            [
                rows_by_date[day]
                for day in last_five_weekdays
                if day in rows_by_date
            ]
        )
        latest = max(
            (
                run
                for run in runs
                if run.get("lane_id") == lane["id"]
                and _parse(run["created_at"]) <= now_value
            ),
            key=lambda run: run.get("created_at") or "",
            default=None,
        )
        lanes[lane["id"]] = {
            **lane,
            "recent": recent,
            "current": current,
            "prior": prior,
            "change": _meaningful_delta(current, prior),
            "health": _health_signal(current, config["health_thresholds"]),
            "latest": (
                {
                    "id": latest["id"],
                    "identity": latest.get("identity"),
                    "source": latest.get("source"),
                    "created_at": latest["created_at"],
                    "initial_conclusion": latest["initial_conclusion"],
                    "final_status": latest.get("final_status"),
                    "final_conclusion": latest.get("final_conclusion"),
                }
                if latest
                else None
            ),
        }

    rerun_runs = [
        run
        for run in runs
        if run.get("lane_id") == diagnostics_lane
        and run.get("latest_attempt", 1) > 1
        and _day(run.get("created_at")) in current_date_set
    ]
    reruns = {
        "runs": len(rerun_runs),
        "recovered": sum(
            1
            for run in rerun_runs
            if run.get("initial_conclusion") == "failure" and run.get("final_conclusion") == "success"
        ),
        "human": sum(1 for run in rerun_runs if run.get("rerun_actor") != "github-actions[bot]"),
        "bot": sum(1 for run in rerun_runs if run.get("rerun_actor") == "github-actions[bot]"),
        "unrecovered": sum(1 for run in rerun_runs if run.get("final_conclusion") != "success"),
    }

    evidence_by_attempt = {}
    for diagnostic_run in diagnostic_runs:
        key = (
            diagnostic_run.get("identity")
            or f"github:{diagnostic_run.get('id')}",
            diagnostic_run.get("initial_attempt"),
        )
        if key in evidence_by_attempt:
            raise ValueError(f"duplicate structured evidence for {key[0]} attempt {key[1]}")
        evidence = diagnostic_run.get("failure_evidence")
        if not isinstance(evidence, dict):
            raise ValueError(
                f"missing structured evidence for {key[0]} attempt {key[1]}"
            )
        kind = evidence.get("kind")
        reason = evidence.get("reason")
        failed_test_cases = evidence.get("failed_test_cases")
        if (
            kind not in ("test", "other")
            or not isinstance(reason, str)
            or not reason
            or not isinstance(failed_test_cases, int)
            or isinstance(failed_test_cases, bool)
            or failed_test_cases < 0
            or (kind == "test" and failed_test_cases == 0)
            or (kind == "other" and failed_test_cases != 0)
        ):
            raise ValueError(
                f"invalid structured evidence for {key[0]} attempt {key[1]}"
            )
        evidence_by_attempt[key] = evidence

    failure_evidence_lanes = {}
    evidence_coverage = {}
    evidence_incidents = {}
    active_evidence_dates = set(
        _rolling_dates(now, _rolling_source_retention_days(config))
    )
    for lane_id in diagnostic_lane_ids:
        lane_rows = history["lanes"][lane_id]
        rows_by_date = {row["date"]: row for row in lane_rows}
        for row in lane_rows:
            if row["date"] not in active_evidence_dates:
                continue
            row["test_failed"] = 0
            row["other_failed"] = 0
            row["evidence_reasons"] = {}
            row["failed_test_case_counts"] = []
            row["failed_test_incidents"] = []
            row["max_failed_test_cases"] = 0
        for run in runs:
            if (
                run.get("lane_id") != lane_id
                or not run.get("counted")
                or run.get("initial_conclusion") != "failure"
            ):
                continue
            day = _day(run.get("created_at"))
            row = rows_by_date.get(day)
            if row is None:
                continue
            key = (
                run.get("identity") or f"github:{run.get('id')}",
                run.get("initial_attempt"),
            )
            evidence = evidence_by_attempt.get(key)
            if evidence is None:
                raise ValueError(
                    f"missing structured evidence for {key[0]} attempt {key[1]}"
                )
            if evidence.get("kind") == "test":
                row["test_failed"] += 1
                row["failed_test_incidents"].append({
                    "identity": key[0],
                    "initial_attempt": key[1],
                    "failed_test_cases": evidence["failed_test_cases"],
                    "lower_bound": evidence.get("failed_test_cases_lower_bound", False),
                    "incomplete_reasons": evidence.get("incomplete_reasons", []),
                })
                row["failed_test_case_counts"].append(
                    evidence.get("failed_test_cases") or 0
                )
                row["max_failed_test_cases"] = max(
                    row["max_failed_test_cases"],
                    evidence.get("failed_test_cases") or 0,
                )
            else:
                row["other_failed"] += 1
                reason = evidence.get("reason") or "unclassified"
                row["evidence_reasons"][reason] = (
                    row["evidence_reasons"].get(reason, 0) + 1
                )
        for row in lane_rows:
            if row["date"] not in active_evidence_dates:
                continue
            if row["test_failed"] + row["other_failed"] != row["failed"]:
                raise ValueError(
                    f"{lane_id} {row['date']} structured evidence does not "
                    "partition failed runs"
                )

        def period_counts(date_set):
            period_rows = [row for row in lane_rows if row["date"] in date_set]
            test_count = sum(row["test_failed"] for row in period_rows)
            other_count = sum(row["other_failed"] for row in period_rows)
            return test_count, other_count

        current_test, current_other = period_counts(current_date_set)
        prior_test, prior_other = period_counts(prior_date_set)
        current_failed_total = current_test + current_other
        prior_failed_total = prior_test + prior_other
        failure_evidence_lanes[lane_id] = {
            "label": lanes[lane_id]["label"],
            "test": {
                "current": [current_test, current_failed_total],
                "prior": [prior_test, prior_failed_total],
                "change": _failure_change(
                    [current_test, current_failed_total],
                    [prior_test, prior_failed_total],
                ),
            },
            "other": {
                "current": [current_other, current_failed_total],
                "prior": [prior_other, prior_failed_total],
            },
        }
        graph_rows = lane_rows[-config["graph_history_days"]:]
        reasons = defaultdict(int)
        incidents = []
        for row in graph_rows:
            for reason, count in row["evidence_reasons"].items():
                reasons[reason] += count
            incidents.extend(
                {"date": row["date"], **incident}
                for incident in row.get("failed_test_incidents", [])
            )
        evidence_coverage[lane_id] = dict(sorted(reasons.items()))
        evidence_incidents[lane_id] = incidents

    primary_lane = config["primary_lane"]
    main_change = lanes[primary_lane]["change"]
    verdict = "holding"
    if main_change["meaningful"]:
        verdict = "improving" if main_change["delta"] > 0 else "regressing"

    output = {
        "now": now_value.isoformat(),
        "collection_policy": ROLLING_COLLECTION_POLICY,
        "partial_date": now_value.date().isoformat(),
        "windows": {
            "current": {"start": current_dates[0], "end": current_dates[-1]},
            "prior": {"start": prior_dates[0], "end": prior_dates[-1]},
            "last_five_weekdays": last_five_weekdays,
        },
        "config": config,
        "history": history,
        "lanes": lanes,
        "reruns": reruns,
        "pr_ci": build_pr_ci_summary(runs, config, now),
        "failure_evidence_lanes": failure_evidence_lanes,
        "evidence_coverage": evidence_coverage,
        "evidence_incidents": evidence_incidents,
        "chart": history["lanes"][primary_lane][-config["graph_history_days"]:],
        "verdict": verdict,
    }
    return output


def cmd_rolling_compute(args):
    output = compute_rolling_health(
        args.runs,
        args.diagnostics,
        args.now,
        config_path=args.config,
        previous_data_path=args.previous_data,
    )
    _write_json(args.out, output)
    print(json.dumps(output, indent=2))
    return output


def cmd_rolling_collect(args):
    output = collect_rolling_report(
        args.prompt,
        args.work_dir,
        args.now,
        args.cache,
        args.chart_url,
        args.data_url,
        pr_chart_url=args.pr_chart_url,
        previous_data_path=args.previous_data,
        source_state_path=args.source_state,
        force_full=args.force_full,
    )
    print(json.dumps(output, indent=2))
    return output


def _configure_completed_date_axis(axis, dates, plt, mdates):
    if not dates:
        return

    tick_step = max(1, len(dates) // 8)
    tick_dates = list(dates[::tick_step])
    if tick_dates[-1] != dates[-1]:
        tick_dates.append(dates[-1])
    if len(dates) > 1:
        axis.set_xlim(
            dates[0] - dt.timedelta(hours=12),
            dates[-1] + dt.timedelta(hours=12),
        )
    axis.set_xticks(tick_dates)
    axis.xaxis.set_major_formatter(mdates.DateFormatter("%b %d"))
    plt.setp(axis.get_xticklabels(), rotation=35, ha="right", fontsize=8)


def build_rolling_chart_figure(data):
    import matplotlib
    matplotlib.use("Agg")
    import matplotlib.dates as mdates
    import matplotlib.pyplot as plt
    from matplotlib.font_manager import FontProperties
    from matplotlib.textpath import TextPath

    config = validate_rolling_config(data["config"])
    history = data["history"]
    graph_days = config["graph_history_days"]
    diagnostic_lanes = [
        lane
        for lane in config["lanes"]
        if lane.get("provider") == "github-actions" and lane.get("diagnostics")
    ]
    base_height = 7.2 + 2.6 * len(diagnostic_lanes)
    extra_card_rows = max(0, math.ceil(len(config["lanes"]) / 2) - 2)
    figure_height = base_height * (1 + extra_card_rows * 0.065)
    fig, axes = plt.subplots(
        1 + len(diagnostic_lanes),
        1,
        figsize=(15, figure_height),
        gridspec_kw={
            "height_ratios": [3, *([1.15] * len(diagnostic_lanes))],
            "hspace": 0.86,
        },
    )
    axes = list(axes) if len(diagnostic_lanes) else [axes]
    trend_axis = axes[0]
    composition_axes = {
        lane["id"]: axes[index + 1]
        for index, lane in enumerate(diagnostic_lanes)
    }
    lane_colors = ("#0969da", "#8250df", "#1a7f37", "#bf8700", "#cf222e")
    lane_lines = {}
    badges = {}
    outlier_breaks = {}
    bar_annotations = []
    incident_candidates = []
    all_case_counts = [
        count
        for lane in diagnostic_lanes
        for row in history["lanes"][lane["id"]][-graph_days:]
        for count in row.get("failed_test_case_counts", [])
        if count > 0
    ]
    chart_dates = []
    for index, lane in enumerate(config["lanes"]):
        rows = history["lanes"][lane["id"]][-graph_days:]
        dates = [dt.date.fromisoformat(row["date"]) for row in rows]
        if not chart_dates:
            chart_dates = dates
        rate_x = [
            date
            for date, row in zip(dates, rows)
            if row.get("rolling_pass_rate") is not None
        ]
        rate_y = [
            row["rolling_pass_rate"]
            for row in rows
            if row.get("rolling_pass_rate") is not None
        ]
        color = lane_colors[index % len(lane_colors)]
        line = trend_axis.plot(
            rate_x,
            rate_y,
            color=color,
            lw=2.5,
            marker="o",
            markersize=4,
            label=lane["label"],
        )[0]
        lane_lines[lane["id"]] = line

        recent_rows = rows[-3:]
        recent_passed = sum(row["passed"] for row in recent_rows)
        recent_total = sum(row["passed"] + row["failed"] for row in recent_rows)
        current_rows = rows[-config["rolling_window_days"]:]
        current_passed = sum(row["passed"] for row in current_rows)
        current_total = sum(row["passed"] + row["failed"] for row in current_rows)
        current_rate = 100 * current_passed / current_total if current_total else None
        recent_rate = 100 * recent_passed / recent_total if recent_total else None
        if current_rate is None or recent_rate is None:
            delta_text = "no comparable rate"
        else:
            delta = recent_rate - current_rate
            sign = "+" if delta >= 0 else "−"
            delta_text = f"{sign}{abs(delta):.0f} pts"
        current_text = (
            f"{current_passed}/{current_total} · {current_rate:.0f}%"
            if current_rate is not None
            else "no runs"
        )
        recent_text = (
            f"{recent_passed}/{recent_total} · {recent_rate:.0f}%"
            if recent_rate is not None
            else "no runs"
        )
        badge_text = (
            f"{lane['label']}\n"
            f"{config['rolling_window_days']}d {current_text}\n"
            f"last 3 dates {recent_text} ({delta_text})"
        )
        card_column = index % 2
        card_row = index // 2
        badges[lane["id"]] = fig.text(
            0.08 + card_column * 0.46,
            1 - base_height * (0.075 + card_row * 0.065) / figure_height,
            badge_text,
            color=color,
            fontsize=8,
            va="top",
            bbox={
                "boxstyle": "round,pad=0.35",
                "facecolor": "white",
                "edgecolor": color,
                "alpha": 0.95,
            },
        )

    trend_axis.set_title(
        f"{config['rolling_window_days']}-day rolling initial pass rate",
        loc="left",
        fontsize=15,
        fontweight="bold",
        pad=18,
    )
    trend_axis.text(
        0,
        1.01,
        f"Each point includes that date and the preceding {config['rolling_window_days'] - 1} UTC dates.",
        transform=trend_axis.transAxes,
        fontsize=9.5,
        color="#57606a",
    )
    trend_axis.set_ylabel("Initial pass rate (%)")
    trend_axis.set_ylim(0, 100)
    trend_axis.set_yticks(range(0, 101, 20))
    trend_axis.grid(True, axis="both", alpha=0.25)
    # Activity-discovered release lanes must wrap instead of overflowing the PNG.
    legend_columns = len(config["lanes"]) if len(config["lanes"]) <= 4 else 3
    trend_axis.legend(loc="upper left", frameon=False, ncol=legend_columns)
    for spine in ("top", "right"):
        trend_axis.spines[spine].set_visible(False)
    if chart_dates:
        _configure_completed_date_axis(trend_axis, chart_dates, plt, mdates)
        trend_axis.set_xlabel("UTC date (today partial)" if data.get("collection_policy")
                              == ROLLING_COLLECTION_POLICY else "Completed UTC date")

    for index, lane in enumerate(diagnostic_lanes):
        composition_axis = composition_axes[lane["id"]]
        rows = history["lanes"][lane["id"]][-graph_days:]
        dates = [dt.date.fromisoformat(row["date"]) for row in rows]
        test_counts = [row.get("test_failed", 0) for row in rows]
        other_counts = [
            row.get(
                "other_failed",
                max(0, row.get("failed", 0) - row.get("test_failed", 0)),
            )
            for row in rows
        ]
        totals = [
            test_count + other_count
            for test_count, other_count in zip(test_counts, other_counts)
        ]
        ordered_totals = sorted(totals, reverse=True)
        highest = ordered_totals[0] if ordered_totals else 0
        second_highest = ordered_totals[1] if len(ordered_totals) > 1 else 0
        isolated_outlier = highest >= 10 and highest > 2 * second_highest
        baseline = second_highest if isolated_outlier else highest
        axis_max = max(4, 2 * math.ceil((1.2 * baseline) / 2))
        outlier_index = totals.index(highest) if isolated_outlier else None
        displayed_test = list(test_counts)
        displayed_other = list(other_counts)
        if outlier_index is not None:
            displayed_test[outlier_index] = (
                axis_max * test_counts[outlier_index] / highest
            )
            displayed_other[outlier_index] = (
                axis_max * other_counts[outlier_index] / highest
            )
        composition_axis.bar(
            dates,
            displayed_test,
            color="#d97706",
            width=0.75,
            label="Test",
        )
        composition_axis.bar(
            dates,
            displayed_other,
            bottom=displayed_test,
            color="#8c959f",
            width=0.75,
            label="Other",
        )
        for row_index, date in enumerate(dates):
            total = totals[row_index]
            if not total or row_index == outlier_index:
                continue
            edge = row_index in (0, len(dates) - 1)
            bar_width_points = (
                fig.get_figwidth() * 72 * (CHART_RIGHT - CHART_LEFT)
                * 0.75 / max(1, (dates[-1] - dates[0]).days)
                * (0.5 if edge else 1)
            )
            # Exact date bounds expose only half of each boundary bar. Center
            # white values in the visible half rather than on the clipped edge.
            label_x = mdates.date2num(date)
            if row_index == 0:
                label_x += 0.75 / 4
            elif row_index == len(dates) - 1:
                label_x -= 0.75 / 4

            def value_fits_width(value):
                text_width = TextPath(
                    (0, 0), str(value),
                    prop=FontProperties(size=8, weight="bold"),
                ).get_extents().width
                return text_width + 2 <= bar_width_points

            test_fits = (
                not test_counts[row_index]
                or (
                    displayed_test[row_index] >= max(1.0, axis_max * 0.16)
                    and value_fits_width(test_counts[row_index])
                )
            )
            other_fits = (
                not other_counts[row_index]
                or (
                    displayed_other[row_index] >= max(1.0, axis_max * 0.16)
                    and value_fits_width(other_counts[row_index])
                )
            )
            if test_fits and other_fits:
                if test_counts[row_index]:
                    composition_axis.text(
                        label_x,
                        displayed_test[row_index] / 2,
                        str(test_counts[row_index]),
                        ha="center",
                        va="center",
                        color="white",
                        fontsize=8,
                        fontweight="bold",
                    )
                if other_counts[row_index]:
                    composition_axis.text(
                        label_x,
                        displayed_test[row_index] + displayed_other[row_index] / 2,
                        str(other_counts[row_index]),
                        ha="center",
                        va="center",
                        color="white",
                        fontsize=8,
                        fontweight="bold",
                    )
            else:
                parts = []
                if test_counts[row_index]:
                    parts.append(f"T{test_counts[row_index]}")
                if other_counts[row_index]:
                    parts.append(f"O{other_counts[row_index]}")
                annotation = composition_axis.annotate(
                    " · ".join(parts),
                    xy=(
                        mdates.date2num(date),
                        displayed_test[row_index] + displayed_other[row_index],
                    ),
                    xytext=(0, 5),
                    textcoords="offset points",
                    ha="center",
                    va="bottom",
                    fontsize=8,
                    color="#24292f",
                    annotation_clip=False,
                    clip_on=False,
                )
                bar_annotations.append(annotation)
        if outlier_index is not None:
            outlier_date = dates[outlier_index]
            for offset in (-0.16, 0.06):
                composition_axis.plot(
                    [
                        mdates.date2num(outlier_date) + offset,
                        mdates.date2num(outlier_date) + offset + 0.1,
                    ],
                    [axis_max * 0.86, axis_max * 0.94],
                    color="white",
                    lw=4,
                    solid_capstyle="round",
                    zorder=5,
                )
                composition_axis.plot(
                    [
                        mdates.date2num(outlier_date) + offset,
                        mdates.date2num(outlier_date) + offset + 0.1,
                    ],
                    [axis_max * 0.86, axis_max * 0.94],
                    color="#24292f",
                    lw=1,
                    solid_capstyle="round",
                    zorder=6,
                )
            outlier_breaks[lane["id"]] = True
            annotation = composition_axis.annotate(
                f"↑ {outlier_date.strftime('%b')} {outlier_date.day} · "
                f"T{test_counts[outlier_index]} · "
                f"O{other_counts[outlier_index]} · {highest} total",
                xy=(mdates.date2num(outlier_date), axis_max),
                xytext=(0, 5),
                textcoords="offset points",
                ha=(
                    "left" if outlier_index == 0
                    else "right" if outlier_index == len(dates) - 1
                    else "center"
                ),
                va="bottom",
                fontsize=8,
                fontweight="bold",
                color="#24292f",
                annotation_clip=False,
                clip_on=False,
                bbox={
                    "boxstyle": "round,pad=0.25",
                    "facecolor": "white",
                    "edgecolor": "#24292f",
                    "alpha": 0.92,
                },
            )
            bar_annotations.append(annotation)
        else:
            outlier_breaks[lane["id"]] = False
        for row_index, row in enumerate(rows):
            case_incidents = row.get("failed_test_incidents") or [
                {"failed_test_cases": count, "lower_bound": False}
                for count in row.get("failed_test_case_counts", [])
            ]
            for case_incident in case_incidents:
                candidate = case_incident["failed_test_cases"]
                others = list(all_case_counts)
                if candidate in others:
                    others.remove(candidate)
                comparison = _percentile(others, 0.5) if others else 1
                if candidate >= 25 and candidate >= 5 * comparison:
                    incident_candidates.append({
                        "lane_id": lane["id"],
                        "lane_label": lane["label"],
                        "date": dates[row_index],
                        "count": candidate,
                        "lower_bound": case_incident.get("lower_bound", False),
                    })
        composition_axis.set_title(
            lane["label"],
            loc="left",
            fontsize=11,
            fontweight="bold",
            pad=6,
        )
        composition_axis.set_ylabel("Failed runs")
        composition_axis.set_ylim(0, axis_max)
        composition_axis.set_yticks(range(0, axis_max + 1, max(1, axis_max // 4)))
        composition_axis.grid(True, axis="y", alpha=0.25)
        composition_axis.set_axisbelow(True)
        for spine in ("top", "right"):
            composition_axis.spines[spine].set_visible(False)
        _configure_completed_date_axis(
            composition_axis,
            chart_dates,
            plt,
            mdates,
        )
        composition_axis.set_xlabel("UTC date (today partial)" if data.get("collection_policy")
                                    == ROLLING_COLLECTION_POLICY else "Completed UTC date")
        if index == 0:
            # Keep leaders anchored to bars outside the legend's footprint.
            composition_axis.legend(
                loc="upper right",
                bbox_to_anchor=(1, 1.7),
                frameon=False,
                ncol=2,
            )
        if index == 0:
            composition_axis.text(
                0,
                1.42,
                f"Failed initial runs by evidence — latest {graph_days} days",
                transform=composition_axis.transAxes,
                fontsize=14,
                fontweight="bold",
            )
            composition_axis.text(
                0,
                1.24,
                "Structured test-result evidence; each pipeline uses its own failed-run scale.",
                transform=composition_axis.transAxes,
                fontsize=9.5,
                color="#57606a",
            )

    fig.suptitle(
        f"Rolling CI Health — latest {graph_days} days"
        + (f" · today partial through {_parse(data['now']):%H:%M} UTC"
           if data.get("collection_policy") == ROLLING_COLLECTION_POLICY else ""),
        x=0.08,
        y=0.985,
        ha="left",
        fontsize=19,
        fontweight="bold",
    )
    if data.get("collection_policy") == ROLLING_COLLECTION_POLICY:
        for axis in axes:
            start = dt.datetime.combine(chart_dates[-1], dt.time()) - dt.timedelta(hours=12)
            axis.axvspan(start, start + dt.timedelta(days=1), color="#bf8700", alpha=0.08)
    incident_candidates.sort(
        key=lambda incident: (
            -incident["count"],
            incident["date"],
            incident["lane_id"],
        )
    )
    visible_incidents = incident_candidates[:3]
    if visible_incidents:
        incident_text = "Large incidents: " + " | ".join(
            f"{incident['date'].strftime('%b')} {incident['date'].day} · "
            f"{'≥' if incident['lower_bound'] else ''}"
            f"{incident['count']} failed test cases in one run"
            for incident in visible_incidents
        )
    else:
        incident_text = "Large incidents: none in the visible period"
    fig.text(
        0.08,
        0.018,
        incident_text,
        fontsize=8,
        color="#57606a",
        ha="left",
    )
    fig.subplots_adjust(
        left=CHART_LEFT,
        right=CHART_RIGHT,
        top=0.78 * base_height / figure_height,
        bottom=0.08,
    )
    fig.set_dpi(CHART_DPI)
    _place_chart_annotations(fig, bar_annotations)
    return fig, {
        "trend_axis": trend_axis,
        "composition_axes": composition_axes,
        "lane_lines": lane_lines,
        "badges": badges,
        "outlier_breaks": outlier_breaks,
        "incidents": visible_incidents,
    }


def _chart_text_artists(figure):
    from matplotlib.text import Text

    artists = list(figure.texts)
    for axis in figure.axes:
        artists.extend(
            [
                *(child for child in axis.get_children() if isinstance(child, Text)),
                axis.xaxis.label,
                axis.yaxis.label,
                *axis.get_xticklabels(),
                *axis.get_yticklabels(),
            ]
        )
        legend = axis.get_legend()
        if legend is not None:
            artists.extend(legend.get_texts())
    return [
        artist
        for artist in artists
        if artist.get_visible() and artist.get_text().strip()
    ]


def _place_chart_annotations(figure, annotations):
    """Place labels at final DPI, using leaders only for horizontal displacement."""
    from matplotlib.path import Path as PlotPath
    from matplotlib.transforms import Bbox

    figure.canvas.draw()
    renderer = figure.canvas.get_renderer()
    padding = renderer.points_to_pixels(2)
    obstacles = [
        (artist.get_text(), artist.get_window_extent(renderer).padded(padding))
        for artist in _chart_text_artists(figure)
        if artist not in annotations
    ]
    for axis in figure.axes:
        legend = axis.get_legend()
        if legend is not None:
            obstacles.append(("legend", legend.get_window_extent(renderer).padded(padding)))
    leaders = []

    for annotation in annotations:
        axis = annotation.axes
        axis_box = axis.get_window_extent(renderer)
        original_position = annotation.get_position()
        anchor = axis.transData.transform(annotation.xy)
        original_box = annotation.get_window_extent(renderer)
        annotation.update_bbox_position_size(renderer)
        patch = annotation.get_bbox_patch()
        if patch is not None:
            original_box = Bbox.union([original_box, patch.get_window_extent(renderer)])
        # Search only this lane's plot and header. Prefer vertical shifts to
        # retain the date association before searching horizontal positions.
        left = axis_box.x0 + padding
        right = axis_box.x1 - padding - original_box.width
        if right < left:
            raise ValueError(
                f"chart annotation is wider than its lane at {figure.dpi:g} DPI: "
                f"{annotation.get_text()!r}"
            )
        top = min(figure.bbox.y1 - padding, axis_box.y1 + axis_box.height * 0.4)
        bottom = original_box.y0
        step = renderer.points_to_pixels(8)
        preferred_x = max(left, min(original_box.x0, right))
        xs = [preferred_x]
        for distance in range(1, math.ceil(axis_box.width / step) + 1):
            xs.extend(
                x for x in (preferred_x - distance * step, preferred_x + distance * step)
                if left <= x <= right
            )
        candidates = sorted(
            ((x, bottom + row * step)
             for row in range(max(0, math.floor((top - bottom - original_box.height) / step) + 1))
             for x in xs),
            key=lambda point: (
                point[0] != preferred_x,
                (point[0] - original_box.x0) ** 2 + (point[1] - bottom) ** 2,
            ),
        )
        blockers = set()
        for x, y in candidates:
            annotation.set_position((
                original_position[0] + (x - original_box.x0) * 72 / figure.dpi,
                original_position[1] + (y - original_box.y0) * 72 / figure.dpi,
            ))
            box = annotation.get_window_extent(renderer)
            annotation.update_bbox_position_size(renderer)
            if patch is not None:
                box = Bbox.union([box, patch.get_window_extent(renderer)])
            conflicts = [text for text, obstacle in obstacles if box.overlaps(obstacle)]
            endpoint = (max(box.x0, min(anchor[0], box.x1)), box.y0)
            leader = PlotPath([anchor, endpoint])
            needs_leader = not box.x0 <= anchor[0] <= box.x1
            if needs_leader:
                conflicts.extend(
                    text for text, obstacle in obstacles
                    if leader.intersects_bbox(obstacle, filled=False)
                )
            if any(
                previous.intersects_bbox(box.padded(padding), filled=False)
                for previous in leaders
            ):
                conflicts.append("previous annotation leader")
            if conflicts:
                blockers.update(conflicts)
                continue
            if not figure.bbox.contains(box.x0, box.y0) or not figure.bbox.contains(box.x1, box.y1):
                continue
            obstacles.append((annotation.get_text(), box.padded(padding)))
            if needs_leader:
                points = figure.transFigure.inverted().transform([anchor, endpoint])
                axis.plot(
                    points[:, 0], points[:, 1], transform=figure.transFigure,
                    color="#57606a", lw=0.6, clip_on=False, zorder=2,
                )
                leaders.append(leader)
            break
        else:
            raise ValueError(
                f"no collision-free chart annotation position at {figure.dpi:g} DPI "
                f"for {annotation.get_text()!r} at {annotation.xy!r} "
                f"in {axis.get_title(loc='left')!r}; "
                f"tried {len(candidates)} positions; blockers: {sorted(blockers)!r}"
            )


def validate_chart_text_layout(figure):
    figure.canvas.draw()
    renderer = figure.canvas.get_renderer()
    figure_box = figure.bbox
    artists = _chart_text_artists(figure)
    boxes = []
    for artist in artists:
        if artist.get_fontsize() < 8:
            raise ValueError(
                f"chart text is smaller than 8 pt: {artist.get_text()!r}"
            )
        box = artist.get_window_extent(renderer)
        if artist.axes is not None and artist.get_color() == "white":
            axis_box = artist.axes.get_window_extent(renderer)
            if box.x0 < axis_box.x0 or box.x1 > axis_box.x1:
                raise ValueError(
                    f"bar value is outside the visible plot: {artist.get_text()!r}"
                )
        if (
            box.x0 < figure_box.x0
            or box.y0 < figure_box.y0
            or box.x1 > figure_box.x1
            or box.y1 > figure_box.y1
        ):
            raise ValueError(
                f"chart text is outside the saved image: {artist.get_text()!r}"
            )
        boxes.append((artist.get_text(), box))
    collisions = []
    for index, (first_text, first_box) in enumerate(boxes):
        for second_text, second_box in boxes[index + 1:]:
            overlap_width = max(
                0,
                min(first_box.x1, second_box.x1)
                - max(first_box.x0, second_box.x0),
            )
            overlap_height = max(
                0,
                min(first_box.y1, second_box.y1)
                - max(first_box.y0, second_box.y0),
            )
            if overlap_width * overlap_height > 1:
                collisions.append((first_text, second_text))
    if collisions:
        first, second = collisions[0]
        raise ValueError(
            f"chart text overlaps at final DPI: {first!r} and {second!r}"
        )


def render_rolling_chart(data, out_path):
    import matplotlib.pyplot as plt

    figure, _ = build_rolling_chart_figure(data)
    figure.set_dpi(CHART_DPI)
    validate_chart_text_layout(figure)
    figure.savefig(
        out_path,
        dpi=CHART_DPI,
        metadata={"Software": "ci_health.py", "Creation Time": None},
    )
    plt.close(figure)


def build_pr_ci_chart_figure(data):
    import matplotlib
    matplotlib.use("Agg")
    import matplotlib.dates as mdates
    import matplotlib.pyplot as plt

    pr_ci = data["pr_ci"]
    graph_days = data["config"]["graph_history_days"]
    graph_rows = data.get("chart", pr_ci["trend"])[-graph_days:]
    graph_dates = [
        dt.date.fromisoformat(row["date"])
        for row in graph_rows
    ]
    visible_dates = {date.isoformat() for date in graph_dates}
    trend = [
        row
        for row in pr_ci["trend"]
        if row["date"] in visible_dates
        if row["initial"] is not None and row["final"] is not None
    ]
    dates = [dt.date.fromisoformat(row["date"]) for row in trend]
    figure, (rate_axis, duration_axis) = plt.subplots(
        2,
        1,
        figsize=(15, 8.8),
        gridspec_kw={"height_ratios": [1.35, 1], "hspace": 0.55},
    )
    figure.text(
        CHART_LEFT,
        0.975,
        f"PR CI health — latest {graph_days} days"
        + (f" · today partial through {_parse(data['now']):%H:%M} UTC"
           if data.get("collection_policy") == ROLLING_COLLECTION_POLICY else ""),
        fontsize=20,
        weight="bold",
        va="top",
    )
    rate_axis.set_title(
        "Are PRs getting a green CI result?",
        loc="left",
        fontsize=16,
        weight="bold",
        pad=26,
    )
    rate_axis.text(
        0,
        1.03,
        f"Trailing {data['config']['rolling_window_days']}-date rate; each point includes that date and the preceding {data['config']['rolling_window_days'] - 1} UTC dates. Gap = rerun recovery.",
        transform=rate_axis.transAxes,
        color="#57606a",
        fontsize=10,
    )
    initial = [row["initial"] for row in trend]
    final = [row["final"] for row in trend]
    recovery_top = [
        row["initial"] + row["recovered"]
        for row in trend
    ]
    rate_axis.fill_between(
        dates,
        initial,
        recovery_top,
        color="#2da44e",
        alpha=0.12,
        label="Initial reds recovered by rerun",
    )
    rate_axis.plot(
        dates,
        final,
        "-o",
        color="#1a7f37",
        lw=2.6,
        ms=4,
        label="Final green (after reruns)",
    )
    rate_axis.plot(
        dates,
        initial,
        "-o",
        color="#0969da",
        lw=2.6,
        ms=4,
        label="Initial green (attempt 1)",
    )
    rate_axis.set_ylim(0, 100)
    rate_axis.set_ylabel("Runs green (%)")
    rate_axis.grid(alpha=0.3)
    rate_axis.legend(loc="upper left", frameon=False, ncol=3)

    duration_rows = [
        row
        for row in trend
        if row["duration_p50"] is not None and row["duration_p90"] is not None
    ]
    duration_dates = [dt.date.fromisoformat(row["date"]) for row in duration_rows]
    medians = [row["duration_p50"] for row in duration_rows]
    p90s = [row["duration_p90"] for row in duration_rows]
    duration_axis.set_title(
        "How long does the first PR CI run take?",
        loc="left",
        fontsize=16,
        weight="bold",
        pad=26,
    )
    duration_axis.text(
        0,
        1.04,
        "Attempt-1 wall clock, run start to completion, evaluated runs only. CI-skipped runs are excluded.",
        transform=duration_axis.transAxes,
        color="#57606a",
        fontsize=10,
    )
    duration_axis.fill_between(
        duration_dates,
        medians,
        p90s,
        color="#8250df",
        alpha=0.12,
    )
    duration_axis.plot(
        duration_dates,
        p90s,
        "--",
        color="#8250df",
        lw=2,
        label="p90",
    )
    duration_axis.plot(
        duration_dates,
        medians,
        "-o",
        color="#8250df",
        lw=2.6,
        ms=4,
        label="Median",
    )
    duration_axis.set_ylim(0, max(p90s or [1]) * 1.25)
    duration_axis.set_ylabel("Minutes")
    duration_axis.grid(alpha=0.3)
    duration_axis.legend(loc="upper left", frameon=False, ncol=2)
    duration_axis.set_xlabel(
        "UTC date by run creation (today partial)" if data.get("collection_policy")
        == ROLLING_COLLECTION_POLICY else "Completed UTC date (by run creation)")
    for axis in (rate_axis, duration_axis):
        _configure_completed_date_axis(axis, graph_dates, plt, mdates)
        if data.get("collection_policy") == ROLLING_COLLECTION_POLICY:
            start = dt.datetime.combine(graph_dates[-1], dt.time()) - dt.timedelta(hours=12)
            axis.axvspan(start, start + dt.timedelta(days=1), color="#bf8700", alpha=0.08)
        for spine in ("top", "right"):
            axis.spines[spine].set_visible(False)
    figure.subplots_adjust(
        left=CHART_LEFT,
        right=CHART_RIGHT,
        top=0.88,
        bottom=0.09,
    )
    return figure, {"rate_axis": rate_axis, "duration_axis": duration_axis}


def render_pr_ci_chart(data, out_path):
    import matplotlib.pyplot as plt

    figure, _ = build_pr_ci_chart_figure(data)
    figure.set_dpi(CHART_DPI)
    validate_chart_text_layout(figure)
    figure.savefig(
        out_path,
        dpi=CHART_DPI,
        metadata={"Software": "ci_health.py", "Creation Time": None},
    )
    plt.close(figure)


def _check_rolling_chart_layout(config, out_dir):
    """Exercise the real renderers with dense labels and clipped boundary bars."""
    import platform
    import matplotlib

    config = validate_rolling_config(config)
    graph_days = max(21, config["graph_history_days"])
    config["graph_history_days"] = graph_days
    diagnostic_lanes = [
        lane for lane in config["lanes"]
        if lane["provider"] == "github-actions" and lane.get("diagnostics")
    ]
    dates = [
        (dt.date(2026, 10, 12) + dt.timedelta(days=index)).isoformat()
        for index in range(graph_days)
    ]
    out_dir.mkdir(parents=True, exist_ok=True)
    charts = []
    for outlier_index in (None, 0, 1, 2, graph_days // 2, graph_days - 2, graph_days - 1):
        history = {}
        for lane in config["lanes"]:
            rows = []
            for index, date in enumerate(dates):
                if lane["id"] == config["primary_lane"]:
                    test, other = [(15, 0), (4, 0), (10, 2)][index] if index < 3 else (7, 1)
                else:
                    test, other = 1, 0
                if lane in diagnostic_lanes and index == outlier_index:
                    test, other = 100, 20
                rows.append({
                    "date": date, "passed": 20, "failed": test + other,
                    "test_failed": test, "other_failed": other,
                    "rolling_pass_rate": 80,
                    "failed_test_case_counts": [250 if index in (3, 5, 7) else 1],
                })
            history[lane["id"]] = rows
        data = {
            "config": config,
            "collection_policy": ROLLING_COLLECTION_POLICY,
            "now": f"{dates[-1]}T14:00:00Z",
            "history": {"lanes": history},
            "pr_ci": {"trend": [
                {"date": date, "initial": 80, "final": 90, "recovered": 10,
                 "duration_p50": 20, "duration_p90": 45}
                for date in dates
            ]},
        }
        name = "dense" if outlier_index is None else f"outlier-{outlier_index}"
        path = out_dir / f"rolling-{name}.png"
        render_rolling_chart(data, path)
        charts.append(path)
    pr_path = out_dir / "pr-ci.png"
    render_pr_ci_chart(data, pr_path)
    charts.append(pr_path)
    for path in charts:
        with path.open("rb") as image:
            if image.read(8) != b"\x89PNG\r\n\x1a\n":
                raise ValueError(f"chart layout check did not produce a PNG: {path.name}")
    return {
        "dates": graph_days,
        "diagnostic_lanes": len(diagnostic_lanes),
        "dpi": CHART_DPI,
        "python": platform.python_version(),
        "matplotlib": matplotlib.__version__,
        "charts": [str(path.resolve()) for path in charts],
    }


def cmd_rolling_chart_check(args):
    result = _preflight_rolling_renderer(
        load_rolling_config_from_prompt(args.prompt), args.out_dir,
    )
    print(json.dumps(result, indent=2))
    return result


def rolling_chart_blurb(window_days, graph_days=21, *, include_partial=True):
    preceding = window_days - 1
    preceding_text = {
        0: "no preceding calendar days",
        1: "the preceding one calendar day",
        6: "the preceding six calendar days",
    }.get(preceding, f"the preceding {preceding} calendar days")
    domain = "UTC dates (today partial)" if include_partial else "completed UTC dates"
    recent = "dates (today partial)" if include_partial else "completed dates"
    return (
        f"The lines show each pipeline’s trailing {window_days}-date initial pass rate "
        f"across the latest {graph_days} {domain}; each point includes that "
        f"date and {preceding_text.replace('calendar days', 'UTC dates')}. Higher is better. "
        f"Summary cards compare the authoritative rolling window with the latest three {recent} "
        "and include pass/run counts so low-volume periods remain visible."
    )


def _azdo_project_url(lane):
    return "https://dev.azure.com/" + "/".join(quote(lane[key], safe="") for key in ("organization", "project"))


def _latest_cell_rolling(latest, lane):
    if not latest:
        return "⚪ —"
    conclusion = latest["initial_conclusion"]
    dot = {"success": "🟢", "failure": "🔴"}.get(conclusion, "⚪")
    timestamp = _parse(latest["created_at"])
    label = timestamp.strftime("%b ") + str(timestamp.day)
    if latest.get("source") == "azure-devops":
        url = (
            f"{_azdo_project_url(lane)}/_build/results"
            f"?buildId={latest['id']}"
        )
    else:
        url = f"https://github.com/{github_repository()}/actions/runs/{latest['id']}"
    pending = latest.get("final_status") not in (None, "completed")
    suffix = " · in progress" if pending else " · not counted" if conclusion is None else ""
    return f"{dot} [{label}]({url}){suffix}"


def _rolling_lane_url(lane):
    if lane["provider"] == "azure-devops":
        url = (
            f"{_azdo_project_url(lane)}/_build"
            f"?definitionId={lane['definition_id']}"
        )
    else:
        query_branch = quote(lane["branch"], safe="")
        url = (
            f"https://github.com/{github_repository()}/actions/workflows/"
            f"{lane['workflow']}?query=event%3A{lane['event']}+branch%3A{query_branch}"
        )
    return url


def _rolling_lane_label(lane):
    return f"[**{lane['label']}**]({_rolling_lane_url(lane)})"


def _pr_rate_cell(stats, numerator):
    denominator = stats["evaluated"]
    if not denominator:
        return "—"
    value = stats[numerator]
    return f"{value}/{denominator} · {100 * value / denominator:.0f}%"


def _pr_recovery_cell(stats):
    denominator = stats["initial_failed"]
    if not denominator:
        return "—"
    value = stats["rerun_recovered"]
    return f"{value}/{denominator} · {100 * value / denominator:.0f}%"


def _pr_duration_cell(stats, color):
    values = stats[f"{color}_minutes"]
    if values["p50"] is None or values["p90"] is None:
        return "—"
    return f"{values['p50']:.0f} / {values['p90']:.0f} min"


def _point_delta(current, prior, numerator, denominator):
    if not current[denominator] or not prior[denominator]:
        return "—"
    delta = (
        100 * current[numerator] / current[denominator]
        - 100 * prior[numerator] / prior[denominator]
    )
    if abs(delta) < 2:
        return "≈ flat"
    return f"{'↑' if delta > 0 else '↓'} {abs(delta):.0f} pts"


def render_rolling_body(data, chart_url, data_url, pr_chart_url=None):
    config = validate_rolling_config(data["config"])
    generated_at = _parse(data["now"]).astimezone(dt.timezone.utc)
    partial = data.get("collection_policy") == ROLLING_COLLECTION_POLICY
    date_label = "UTC dates (today partial)" if partial else "completed UTC dates"
    pr_chart_url = pr_chart_url or chart_url.replace(
        "rolling-health.png",
        "pr-ci-health.png",
    )
    primary = data["lanes"][config["primary_lane"]]
    primary_rate = _rate_cell(primary["current"])
    body = [
        f"# {primary['health']['label']} · {primary['label']}: "
        f"{primary_rate} initial green · {primary['change']['label']}",
        "",
        f"<sub>Generated {generated_at:%Y-%m-%d %H:%M} UTC · "
        f"{len(config['lanes'])} configured reliability lanes · trailing "
        f"{config['rolling_window_days']} {date_label} vs prior window · "
        f"{config['graph_history_days']}-date chart</sub>",
        "",
        f"> **Net: {data['verdict']}.** Compare rolling-lane pass rates and PR CI rerun and "
        f"duration metrics with the prior {config['rolling_window_days']}-date window to track "
        "improvement or regression.",
    ]
    if partial:
        body.extend([
            "",
            f"<sub>Data through {generated_at:%Y-%m-%d %H:%M:%S} UTC by run creation; "
            "today is partial. Current-window comparisons are provisional against a full "
            "prior window. Pending runs are not successes or failures; provider outcomes "
            "are observed during collection. Last 5 weekdays remains completed weekdays.</sub>",
        ])
    azdo_definitions = [
        f"{lane['organization']}/{lane['project']} pipeline {lane['definition_id']}"
        for lane in config["lanes"]
        if lane["provider"] == "azure-devops"
    ]
    azdo_source_text = (
        f"read-only Azure DevOps build records: {', '.join(dict.fromkeys(azdo_definitions))} · "
        if azdo_definitions else ""
    )
    body.extend(
        [
            "",
            "### 📊 Rolling reliability",
            "",
            f"| Lane | Prior {config['rolling_window_days']}d | "
            f"Current {config['rolling_window_days']}d | Δ | Last 5 weekdays | Latest |",
            "| --- | ---: | ---: | ---: | --- | --- |",
        ]
    )
    for lane_config in config["lanes"]:
        lane = data["lanes"][lane_config["id"]]
        body.append(
            f"| {_rolling_lane_label(lane_config)}<br>{lane['health']['label']} | "
            f"{_rate_cell(lane['prior'])} | "
            f"{_rate_cell(lane['current'])} | {lane['change']['label']} | "
            f"{_rate_cell(lane['recent'])} | "
            f"{_latest_cell_rolling(lane['latest'], lane_config)} |"
        )
    collection = data.get("collection", {})
    if collection.get("reused_dates"):
        body.extend([
            "",
            "<sub>Source freshness: "
            f"{len(collection['reused_dates'])} dates reuse previously collected "
            "records and evidence, not newly verified provider data. "
            "Observation times (unknown for legacy state) are in the report JSON; "
            f"last full reconciliation: {collection['reuse_provenance']['last_full_reconciliation']}. "
            f"Provider corrections to the last {ROLLING_RECHECK_DAYS} days are checked at the next weekly recheck.</sub>",
        ])
    source_freshness = collection.get("source_freshness", {})
    if source_freshness.get("total", 0):
        lane_labels = {lane["id"]: lane["label"] for lane in config["lanes"]}
        lane_labels[config["pr_ci"]["id"]] = config["pr_ci"]["label"]
        window_labels = {
            "current_window": f"current {config['rolling_window_days']}-date comparison",
            "prior_window": f"prior {config['rolling_window_days']}-date comparison",
            "last_five_weekdays": "last five weekdays",
            "rolling_chart": f"{config['graph_history_days']}-date chart",
        }
        details = []
        for group in source_freshness["groups"]:
            affected = [
                window_labels[window] for window in group["affected_windows"]
            ]
            impact = (
                "may affect " + ", ".join(affected)
                if affected
                else (
                    "do not affect the current comparisons, weekday summary, "
                    "or chart"
                )
            )
            verified_dates = group["last_verified_full_refresh_dates"]
            if group["last_verified_unknown"]:
                verified = "prior full-refresh date unknown for some records"
            elif len(verified_dates) == 1:
                verified = f"last verified in full refresh {verified_dates[0]}"
            elif verified_dates:
                verified = (
                    f"last verified in full refreshes {verified_dates[0]} through "
                    f"{verified_dates[-1]}"
                )
            else:
                verified = "prior full-refresh date unavailable"
            label = lane_labels[group["lane_id"]]
            if group["population"] == "pr_ci":
                label += " final/rerun outcomes"
            details.append(
                f"{group['count']} {label} record(s), "
                f"{group['source_date_start']} through {group['source_date_end']} "
                f"(first missing {group['first_missing_at']}; {verified}; {impact})"
            )
        body.extend(
            [
                "",
                "<sub>⚠️ Complete refreshed listings omitted "
                f"{source_freshness['total']} previously counted records. Their last known "
                "results are retained but unverified: "
                + "; ".join(details)
                + ".</sub>",
            ]
        )
    if data["reruns"]["runs"]:
        reruns = data["reruns"]
        body.extend(
            [
                "",
                f"<sub>Reruns: {reruns['runs']} runs · {reruns['recovered']} recovered · "
                f"{reruns['human']} human / {reruns['bot']} bot · "
                f"{reruns['unrecovered']} remained red or incomplete.</sub>",
            ]
        )
    body.extend(
        [
            "",
            "### 📈 Reliability and failure trends",
            "",
            f"![Configured rolling reliability lanes]({chart_url})",
            "",
            rolling_chart_blurb(
                config["rolling_window_days"],
                config["graph_history_days"],
                include_partial=partial,
            ),
            "",
            "The stacked bars count failed workflow runs, not failed test cases. "
            "`Test` means the run's initial failed attempt produced structured TRX, "
            "JUnit, or equivalent failed-test evidence. `Other` means no structured "
            "failed test was confirmed, including missing or malformed result artifacts.",
        ]
    )
    coverage_parts = []
    for lane in config["lanes"]:
        if not lane.get("diagnostics"):
            continue
        reasons = data.get("evidence_coverage", {}).get(lane["id"], {})
        if not reasons:
            continue
        reason_text = ", ".join(
            f"{reason.replace('_', ' ')}: {count}"
            for reason, count in sorted(reasons.items())
        )
        coverage_parts.append(f"{lane['label']} — {reason_text}")
    unavailable_lanes = [
        lane["label"]
        for lane in config["lanes"]
        if not lane.get("diagnostics")
    ]
    if coverage_parts:
        body.extend(
            [
                "",
                "<sub>Other evidence coverage: "
                + "; ".join(coverage_parts)
                + ".</sub>",
            ]
        )
    if unavailable_lanes:
        body.extend(
            [
                "",
                "<sub>Structured test-result classification is unavailable for "
                + " and ".join(unavailable_lanes)
                + ".</sub>",
            ]
        )
    if data["history"]["coverage"]["reduced"]:
        body.extend(
            [
                "",
                f"<sub>Historical coverage is reduced: {data['history']['coverage']['days']} "
                f"completed UTC dates are available; retention target is "
                f"{config['history_retention_days']}.</sub>",
            ]
        )
    pr_ci = data["pr_ci"]
    current = pr_ci["current"]
    prior = pr_ci["prior"]
    recent = pr_ci["last_five_weekdays"]
    initial_delta = _point_delta(current, prior, "initial_green", "evaluated")
    final_delta = _point_delta(current, prior, "final_green", "evaluated")
    recovery_delta = _point_delta(
        current,
        prior,
        "rerun_recovered",
        "initial_failed",
    )
    duration_current = current["attempt_one_minutes"]["p50"]
    duration_prior = prior["attempt_one_minutes"]["p50"]
    if duration_current is None or duration_prior is None:
        duration_delta = "—"
    elif abs(duration_current - duration_prior) < 2:
        duration_delta = "≈ flat"
    else:
        duration_delta = f"{duration_current - duration_prior:+.0f} min median"
    initial_rate = (
        100 * current["initial_green"] / current["evaluated"]
        if current["evaluated"]
        else None
    )
    final_rate = (
        100 * current["final_green"] / current["evaluated"]
        if current["evaluated"]
        else None
    )
    attempt_one_median = current["attempt_one_minutes"]["p50"]
    attempt_one_median_text = (
        f"{attempt_one_median:.0f} min"
        if attempt_one_median is not None
        else "—"
    )
    if initial_rate is None:
        pr_headline = (
            "**No evaluated PR CI runs are available for the current window.**"
        )
    else:
        pr_headline = (
            f"**{initial_rate:.0f}% of PR CI runs pass on the first attempt "
            f"({initial_delta}); {final_rate:.0f}% end green after reruns "
            f"({final_delta}). The first run takes a median "
            f"{attempt_one_median_text}.**"
        )
    body.extend(
        [
            "",
            "### 🔁 PR CI",
            "",
            pr_headline,
            "",
            f"| Metric | Prior {config['rolling_window_days']}d | "
            f"Current {config['rolling_window_days']}d | Δ | Last 5 weekdays |",
            "| --- | ---: | ---: | ---: | --- |",
            f"| Initial green (attempt 1) | {_pr_rate_cell(prior, 'initial_green')} | "
            f"{_pr_rate_cell(current, 'initial_green')} | {initial_delta} | "
            f"{_pr_rate_cell(recent, 'initial_green')} |",
            f"| Final green (after reruns) | {_pr_rate_cell(prior, 'final_green')} | "
            f"{_pr_rate_cell(current, 'final_green')} | {final_delta} | "
            f"{_pr_rate_cell(recent, 'final_green')} |",
            f"| Initial red → green on rerun | {_pr_recovery_cell(prior)} | "
            f"{_pr_recovery_cell(current)} | {recovery_delta} | "
            f"{_pr_recovery_cell(recent)} |",
            f"| Attempt-1 duration · median / p90 | "
            f"{_pr_duration_cell(prior, 'attempt_one')} | "
            f"{_pr_duration_cell(current, 'attempt_one')} | {duration_delta} | "
            f"{_pr_duration_cell(recent, 'attempt_one')} |",
            "",
            f"![PR CI pass rates and duration]({pr_chart_url})",
            "",
            f"The top panel shows the trailing {config['rolling_window_days']}-date share of "
            "PR CI runs that were green on the first attempt and after reruns. The shaded gap "
            "is runs that went green only after a rerun. The bottom panel shows how long the "
            "first evaluated run takes from start to completion.",
            "",
            f"<sub>Current window: {current['triggered']} PR CI runs triggered. "
            f"{current['evaluated']} were evaluated; excluded: "
            f"{current['excluded']['superseded']} cancelled (usually superseded by a newer push), "
            f"{current['excluded']['awaiting_approval']} fork runs awaiting approval, "
            f"{current['excluded']['startup_failure']} startup failures, and "
            f"{current['excluded']['ci_skipped']} CI-skipped runs, and "
            f"{current['excluded']['incomplete']} pending/incomplete runs. "
            f"{current['duration_unreliable']} evaluated runs over 6 h or without reliable "
            "timestamps were excluded from duration percentiles.</sub>",
        ]
    )
    body.extend(
        [
            "",
            "<details>",
            "<summary>Methodology</summary>",
            "",
            "- Initial reliability uses the first completed success/failure attempt.",
            "- Failure-evidence bars count failed initial workflow runs. `Test` requires an "
            "explicit failed test in a structured result artifact from that same attempt; "
            "`Other` is unconfirmed and includes unavailable or malformed evidence.",
            "- Failed-test-case counts never change bar height and are shown only for an "
            "unusually large single-run incident.",
            f"- Reliability windows use {date_label}; the current window is "
            f"{config['rolling_window_days']} calendar dates.",
            "- Last 5 weekdays uses the five most recent completed UTC Monday-Friday dates "
            "before the report's authoritative UTC date; the current partial date is excluded.",
            "- Azure DevOps counts completed `succeeded`, `partiallySucceeded`, and `failed` "
            "CI builds; succeeded and partiallySucceeded are green.",
            "- Azure DevOps exposes build records rather than numbered attempt history here, "
            "so each CI build ID is one build-level initial result.",
            f"- PR CI counts `{config['pr_ci']['workflow']}` `pull_request` workflow runs, not unique pull requests.",
            "- PR CI evaluates attempt 1 only when it concluded success or failure; cancelled, "
            "action-required, startup-failure, and configured CI-skipped runs are excluded.",
            *([f"- CI-skipped is approximated as an attempt-1 success under {minutes:g} minutes; "
               "jobs are not fetched for every run because that makes collection prohibitively slow."]
              if (minutes := config["pr_ci"].get("skip_success_under_minutes")) is not None else []),
            "- Final green uses the latest attempt at collection time and can still rise for "
            "recent dates as reruns complete.",
            "- An initial red mixes genuine PR bugs with CI flakiness. Only initial-red-to-green "
            "rerun recovery is a flakiness signal for the unchanged commit.",
            "- PR duration is attempt-1 run start to completion. Values over six hours are "
            "excluded because GitHub can mutate the run update timestamp later.",
            "- Queue wait is not tracked per run. In the Sep 25–Oct 1, 2026 prototype sample, "
            "6,098 jobs across 30 PR runs measured a 7-second median and 18-second p90, so the "
            "reported duration is overwhelmingly execution time.",
            "- Direction follows the signed point change: improving, flat, or worsening.",
            f"- Targets: watched rolling CI workflows/pipelines "
            f"{ROLLING_HEALTH_TARGETS['rolling_ci']}%; PR CI first try "
            f"{ROLLING_HEALTH_TARGETS['pr_first_try']}%. PR after reruns is not rated.",
            f"- Health is green at {config['health_thresholds']['green']}% of target or above, "
            f"orange at {config['health_thresholds']['orange']}% of target up to the green "
            "boundary, and red below the orange boundary. Missing coverage and no data "
            "are distinct from red.",
        ]
    )
    body.extend(
        [
            "",
            "</details>",
            "",
            f"<!-- rolling-ci-health:data-url {data_url} -->",
            f"<sub>Sources: attempt-specific GitHub Actions runs; "
            f"{azdo_source_text}"
            f"generated {data['now']}.</sub>",
        ]
    )
    return "\n".join(body) + "\n"


def validate_rolling_body(body, data):
    errors = []
    config = validate_rolling_config(data["config"])
    expected_dates = rolling_report_dates(data, config["rolling_window_days"] * 2)
    if data.get("collection_policy") == ROLLING_COLLECTION_POLICY:
        width = config["rolling_window_days"]
        if (data.get("partial_date") != expected_dates[-1]
                or data.get("windows", {}).get("current") != {
                    "start": expected_dates[-width], "end": expected_dates[-1]}
                or data.get("windows", {}).get("prior") != {
                    "start": expected_dates[0], "end": expected_dates[-width - 1]}):
            errors.append("rolling comparison windows or partial date are inconsistent")
    size = len(body.encode("utf-8"))
    if size > 15_000:
        errors.append(f"body is {size} bytes; limit is 15000")
    required = [
        "# ",
        "<sub>Generated ",
        "### 📊 Rolling reliability",
        "### 📈 Reliability and failure trends",
        "### 🔁 PR CI",
        "<!-- rolling-ci-health:data-url ",
    ]
    positions = []
    for marker in required:
        try:
            positions.append(body.index(marker))
        except ValueError:
            errors.append(f"missing required marker {marker}")
    if positions and positions != sorted(positions):
        errors.append("required sections are out of order")
    chart_url_match = re.search(
        r"!\[Configured rolling reliability lanes\]\(([^)]+)\)",
        body,
    )
    data_url_match = re.search(
        r"<!-- rolling-ci-health:data-url ([^ ]+) -->",
        body,
    )
    pr_chart_url_match = re.search(
        r"!\[PR CI pass rates and duration\]\(([^)]+)\)",
        body,
    )
    if chart_url_match is None:
        errors.append("missing rolling reliability chart")
    if pr_chart_url_match is None:
        errors.append("missing PR CI chart")
    if data_url_match is None:
        errors.append("missing machine-data URL")
    if chart_url_match and pr_chart_url_match and data_url_match:
        expected_body = render_rolling_body(
            data,
            chart_url_match.group(1),
            data_url_match.group(1),
            pr_chart_url_match.group(1),
        )
        if body != expected_body:
            errors.append("body differs from deterministic render")
    chart_last = data["chart"][-1] if data.get("chart") else None
    if (
        chart_last
        and chart_last["rolling_passed"] is not None
        and [chart_last["rolling_passed"], chart_last["rolling_passed"] + chart_last["rolling_failed"]]
        != data["lanes"][config["primary_lane"]]["current"]
    ):
        errors.append("chart last point does not equal primary rolling scorecard")
    # The same resolver as computation: without explicit diagnostics lanes, evidence
    # comes from diagnostics_lane.
    expected_diagnostic_lanes = _rolling_diagnostic_lane_ids(config)
    failure_evidence_lanes = data.get("failure_evidence_lanes", {})
    if list(failure_evidence_lanes) != expected_diagnostic_lanes:
        errors.append("failure-evidence lane order does not match configuration")
    active_evidence_dates = set(
        rolling_report_dates(data, _rolling_source_retention_days(config))
    )
    for lane_id, values in failure_evidence_lanes.items():
        lane = data["lanes"][lane_id]
        current_failed = lane["current"][1] - lane["current"][0]
        prior_failed = lane["prior"][1] - lane["prior"][0]
        test_values = values.get("test", {})
        other_values = values.get("other", {})
        if test_values.get("current", [None, None])[1] != current_failed:
            errors.append(f"{lane_id} current Test denominator is incorrect")
        if test_values.get("prior", [None, None])[1] != prior_failed:
            errors.append(f"{lane_id} prior Test denominator is incorrect")
        if (
            test_values.get("current", [0])[0]
            + other_values.get("current", [0])[0]
            != current_failed
        ):
            errors.append(f"{lane_id} current evidence buckets do not sum to failures")
        if (
            test_values.get("prior", [0])[0]
            + other_values.get("prior", [0])[0]
            != prior_failed
        ):
            errors.append(f"{lane_id} prior evidence buckets do not sum to failures")
        for row in data["history"]["lanes"][lane_id]:
            if row["date"] not in active_evidence_dates:
                continue
            test_count = row.get("test_failed")
            other_count = row.get("other_failed")
            if (
                not isinstance(test_count, int)
                or not isinstance(other_count, int)
                or test_count < 0
                or other_count < 0
                or test_count + other_count != row["failed"]
            ):
                errors.append(
                    f"{lane_id} {row['date']} evidence does not partition failed runs"
                )
            case_counts = row.get("failed_test_case_counts")
            if (
                not isinstance(case_counts, list)
                or any(not isinstance(count, int) or count < 0 for count in case_counts)
                or len(case_counts) != test_count
            ):
                errors.append(
                    f"{lane_id} {row['date']} failed-test-case metadata is invalid"
                )
    if "test_names" in json.dumps(data):
        errors.append("rolling output must not retain individual test names")
    for lane in config["lanes"]:
        if _rolling_lane_label(lane) not in body:
            errors.append(f"missing linked lane label for {lane['id']}")
    if list(data.get("lanes", {})) != [lane["id"] for lane in config["lanes"]]:
        errors.append("rendered lane order does not match configuration")
    if rolling_chart_blurb(
        config["rolling_window_days"],
        config["graph_history_days"],
        include_partial=data.get("collection_policy") == ROLLING_COLLECTION_POLICY,
    ) not in body:
        errors.append("missing generated chart explanation")
    if "The stacked bars count failed workflow runs, not failed test cases." not in body:
        errors.append("missing structured failure-evidence explanation")
    try:
        _validate_history_rows(
            data["history"], config, data["now"],
            include_partial=data.get("collection_policy") == ROLLING_COLLECTION_POLICY,
        )
    except ValueError as exc:
        errors.append(str(exc))
    expected_header = (
        f"| Lane | Prior {config['rolling_window_days']}d | "
        f"Current {config['rolling_window_days']}d | Δ | Last 5 weekdays | Latest |"
    )
    if expected_header not in body:
        errors.append("rolling reliability table columns or order are incorrect")
    prohibited_columns = (
        "| 72h |",
        "Cancelled/excluded",
        "unknown cause",
        "Recurring failure families",
    )
    if any(column in body for column in prohibited_columns):
        errors.append("prohibited rolling reliability column is present")
    if errors:
        raise ValueError("; ".join(errors))
    return {
        "bytes": size,
        "pr_ci_evaluated": data["pr_ci"]["current"]["evaluated"],
    }


def cmd_rolling_render(args):
    data = _load_json(args.data)
    render_rolling_chart(data, args.chart_out)
    render_pr_ci_chart(data, args.pr_chart_out)
    body = render_rolling_body(
        data,
        args.chart_url,
        args.data_url,
        args.pr_chart_url,
    )
    validation = validate_rolling_body(body, data)
    Path(args.body_out).write_text(body, encoding="utf-8")
    _write_json(args.json_out, data)
    print(json.dumps(validation, indent=2))
    return validation


def _validate_h1_status_segments(body):
    first_line = body.splitlines()[0] if body.splitlines() else ""
    status_strip = first_line.split(" — **", 1)[0].removeprefix("# ")
    invalid = [
        segment
        for segment in status_strip.split(" · ")
        if segment.startswith("🔴")
        and not re.search(r"\b(?:100|[1-9]?\d)%(?!\d)", segment)
        and "red at the tip" not in segment.casefold()
    ]
    if invalid:
        raise ValueError(
            "red status segment lacks a rate or 'red at the tip': "
            + ", ".join(invalid)
        )


def validate_pulse_body(body_path, data_path, published_json_path=None):
    """Validate the deterministic Pulse structure and helper-owned values."""
    with open(body_path, encoding="utf-8") as stream:
        body = stream.read()
    data = _load_json(data_path)
    errors = []

    byte_count = len(body.encode("utf-8"))
    if byte_count > 12_000:
        errors.append(f"body is {byte_count} bytes; limit is 12000")
    if len(re.findall(r"^# ", body, flags=re.MULTILINE)) != 1:
        errors.append("body must contain exactly one H1")
    try:
        _validate_h1_status_segments(body)
    except ValueError as exc:
        errors.append(str(exc))
    if "aim:queue" in body:
        errors.append("body contains an aim:queue marker")

    required = [
        "> ### ",
        "<sub>Window:",
        "### 📊",
        "### 🧩",
        "### 🔁",
        "<sub>Sources:",
    ]
    try:
        positions = [body.index(marker) for marker in required]
        if positions != sorted(positions):
            errors.append("required sections are out of order")
    except ValueError as exc:
        errors.append(f"missing required section: {exc}")

    details = len(re.findall(r"^<details>$", body, flags=re.MULTILINE))
    if details != 2:
        errors.append(f"body has {details} details folds; expected 2")

    diagnosis_rows = re.findall(r"^\| ([🔴🟡⚪]) \|", body, flags=re.MULTILINE)
    red_rows = diagnosis_rows.count("🔴")
    if len(diagnosis_rows) > 5:
        errors.append(f"body has {len(diagnosis_rows)} diagnosis rows; maximum is 5")
    if red_rows > 3:
        errors.append(f"body has {red_rows} red rows; maximum is 3")

    match = re.search(r"\*\*(\d+) items? for a dev\*\*", body)
    if match:
        action_count = int(match.group(1))
    elif "— **nothing needs you**" in body:
        action_count = 0
    else:
        action_count = None
        errors.append("H1 is missing the action count")
    if action_count is not None and action_count != red_rows:
        errors.append(f"H1 action count {action_count} does not match {red_rows} red rows")

    for lane_key, lane in data.get("lanes", {}).items():
        for field in ("bar", "cell", "latest_cell"):
            value = lane.get(field)
            if value and value not in body:
                errors.append(f"missing helper value lanes.{lane_key}.{field}")
    for bullet in data.get("reruns", {}).get("bullets", []):
        if bullet not in body:
            errors.append("missing helper-generated rerun bullet")

    published_matches = None
    if published_json_path:
        published = _load_json(published_json_path).get("body", "")
        published_matches = body.rstrip("\n") == published.rstrip("\n")
        if not published_matches:
            errors.append("published body differs from the local body")

    if errors:
        raise ValueError("; ".join(errors))

    return {
        "bytes": byte_count,
        "action_count": action_count,
        "red_rows": red_rows,
        "diagnosis_rows": len(diagnosis_rows),
        "details": details,
        "published_matches": published_matches,
    }


def cmd_pulse_validate(args):
    result = validate_pulse_body(args.body, args.data, args.published_json)
    print(json.dumps(result, indent=2))
    return result


# ----------------------------------------------------------------------------- main
def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = ap.add_subparsers(dest="cmd", required=True)

    w = sub.add_parser("window")
    w.add_argument("--now", required=True, help="YYYY-MM-DD or ISO instant (UTC)")
    w.add_argument("--days", type=int, default=6)
    w.set_defaults(func=cmd_window)

    c = sub.add_parser("compute")
    c.add_argument("--now", required=True)
    c.add_argument("--days", type=int, default=6)
    c.add_argument("--push")
    c.add_argument("--pr")
    c.add_argument("--outer")
    c.add_argument("--az-main")
    c.add_argument("--az-release")
    c.add_argument("--out", default="data.json")
    c.set_defaults(func=cmd_compute)

    m = sub.add_parser("merge-perday")
    m.add_argument("--prev", help="path to previously-published issue body markdown")
    m.add_argument("--today", required=True, help="data.json from compute")
    m.add_argument("--out-md", default="perday.md")
    m.add_argument("--out-json", default="perday.json")
    m.set_defaults(func=cmd_merge_perday)

    ch = sub.add_parser("chart")
    ch.add_argument("--data", required=True, help="perday.json from merge-perday")
    ch.add_argument("--out", default="trend.png")
    ch.set_defaults(func=cmd_chart)

    p = sub.add_parser("pulse")
    p.add_argument("--now", required=True, help="ISO instant (UTC), e.g. 2026-06-21T05:15:00Z")
    p.add_argument("--hours", type=int, default=36, help="activity window (default 36h)")
    p.add_argument("--baseline-days", type=int, default=7, help="Δ baseline window (default 7d)")
    p.add_argument("--push", help="ci.yml push runs (JSON array or JSONL)")
    p.add_argument("--pr", help="ci.yml pull_request runs")
    p.add_argument("--outer", help="tests-outerloop.yml runs")
    p.add_argument("--az-main", help="AzDO def 1602 main builds")
    p.add_argument("--az-release", help="AzDO def 1602 builds from all release/* branches")
    p.add_argument("--out", default="", help="optional path to also write the JSON")
    p.set_defaults(func=cmd_pulse)

    pp = sub.add_parser("pulse-prepare")
    pp.add_argument("--raw-dir", required=True, help="directory containing saved raw snapshots")
    pp.add_argument("--out-dir", required=True, help="directory for normalized inputs and manifest")
    pp.add_argument("--issue-start", required=True, help="starting issue JSON snapshot")
    pp.add_argument("--collection-start", required=True, help="UTC collection-start timestamp")
    pp.add_argument("--now", required=True, help="authoritative UTC timestamp captured after snapshots")
    pp.set_defaults(func=cmd_pulse_prepare)

    rp = sub.add_parser("rolling-prepare")
    rp.add_argument("--raw-dir", required=True, help="saved GitHub rolling run and attempt snapshots")
    rp.add_argument(
        "--azdo-raw-dir",
        required=True,
        help="saved daily Azure DevOps definition 1602 build snapshots",
    )
    rp.add_argument(
        "--outerloop-raw-dir",
        required=True,
        help="saved daily tests-outerloop.yml run and attempt snapshots",
    )
    rp.add_argument("--config", help="rolling lane configuration JSON")
    rp.add_argument("--out-dir", required=True, help="directory for normalized rolling inputs")
    rp.add_argument("--now", required=True, help="authoritative UTC timestamp captured after snapshots")
    rp.set_defaults(func=cmd_rolling_prepare)

    rcompute = sub.add_parser("rolling-compute")
    rcompute.add_argument("--runs", required=True, help="runs.json from rolling-prepare")
    rcompute.add_argument("--diagnostics", required=True, help="compact rolling job summary JSON")
    rcompute.add_argument("--now", required=True, help="authoritative UTC timestamp")
    rcompute.add_argument("--config", help="rolling lane configuration JSON")
    rcompute.add_argument("--previous-data", help="previous published rolling-health JSON")
    rcompute.add_argument("--out", required=True, help="computed rolling-health JSON")
    rcompute.set_defaults(func=cmd_rolling_compute)

    rrender = sub.add_parser("rolling-render")
    rrender.add_argument("--data", required=True, help="rolling-compute JSON")
    rrender.add_argument("--body-out", required=True, help="rendered report Markdown")
    rrender.add_argument("--json-out", required=True, help="machine-readable report JSON")
    rrender.add_argument("--chart-out", required=True, help="rendered PNG")
    rrender.add_argument("--chart-url", required=True, help="published chart URL")
    rrender.add_argument("--pr-chart-out", required=True, help="rendered PR CI PNG")
    rrender.add_argument("--pr-chart-url", required=True, help="published PR CI chart URL")
    rrender.add_argument("--data-url", required=True, help="published machine-readable JSON URL")
    rrender.set_defaults(func=cmd_rolling_render)

    rcheck = sub.add_parser(
        "rolling-chart-check",
        help="validate production-density chart layout without provider access",
    )
    rcheck.add_argument(
        "--prompt", default=str(rolling_prompt_path()),
        help="rolling prompt containing the chart lane configuration",
    )
    rcheck.add_argument("--out-dir", required=True, help="directory for synthetic check PNGs")
    rcheck.set_defaults(func=cmd_rolling_chart_check)

    rcollect = sub.add_parser("rolling-collect")
    rcollect.add_argument(
        "--prompt",
        default=str(rolling_prompt_path()),
        help="rolling prompt containing the final machine-readable configuration",
    )
    rcollect.add_argument("--work-dir", required=True, help="collection and rendered output directory")
    rcollect.add_argument("--cache", help="legacy compact failed-job summary cache")
    rcollect.add_argument(
        "--source-state",
        required=True,
        help="compact normalized active-window source state",
    )
    rcollect.add_argument("--previous-data", help="previous published rolling-health JSON")
    rcollect.add_argument(
        "--force-full",
        action="store_true",
        help="force full 2x-window reconciliation",
    )
    rcollect.add_argument("--now", required=True, help="authoritative UTC timestamp")
    rcollect.add_argument("--chart-url", required=True, help="future immutable chart URL")
    rcollect.add_argument("--pr-chart-url", required=True, help="future immutable PR CI chart URL")
    rcollect.add_argument("--data-url", required=True, help="future immutable JSON URL")
    rcollect.set_defaults(func=cmd_rolling_collect)

    pe = sub.add_parser("pulse-evidence")
    pe.add_argument("--jobs-pages", required=True, help="saved paginated jobs response")
    pe.add_argument("--logs-dir", required=True, help="directory containing <job-id>.log/annotations.json")
    pe.add_argument("--out", help="optional compact evidence JSON output")
    pe.set_defaults(func=cmd_pulse_evidence)

    pv = sub.add_parser("pulse-validate")
    pv.add_argument("--body", required=True, help="rendered Pulse markdown")
    pv.add_argument("--data", required=True, help="ci_health.py pulse JSON")
    pv.add_argument("--published-json", help="optional gh issue view JSON containing body")
    pv.set_defaults(func=cmd_pulse_validate)

    args = ap.parse_args()
    args.func(args)


if __name__ == "__main__":
    main()
