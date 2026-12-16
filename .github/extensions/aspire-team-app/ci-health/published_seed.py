"""Read, write, and merge the portable GitHub-only collector cache.

The local cache and the public seed serve different purposes. The seed lets
readers skip already observed GitHub runs without sharing local-only fields,
Azure DevOps records, or raw artifacts. Readers validate the envelope and
per-lane compatibility before mixing it with their local observations.
"""

import gzip
from http.client import HTTPException
import io
import json
import os
import re
import subprocess
import urllib.request
from urllib.error import HTTPError
import zlib
from datetime import date
from pathlib import Path
from urllib.parse import quote

import ci_health as health
import sources
from shared_json_store import _digest, _encoded

BRANCH = "memory/ci-health"
FILENAME = "ci-health-seed.json.gz"
SCHEMA = 2
# Bound both transfers and expanded JSON: a small gzip can expand far beyond
# the download budget. Row limits also bound the work of validation and merging.
MAX_COMPRESSED_BYTES = 16 * 1024 * 1024
MAX_JSON_BYTES = 64 * 1024 * 1024
MAX_RECORDS = 100_000
MAX_EVIDENCE = 25_000
UNAVAILABLE = (AttributeError, EOFError, KeyError, OSError, TypeError, ValueError,
               RecursionError, subprocess.SubprocessError, zlib.error)
_RECORD_FIELDS = (
    "id", "identity", "source", "lane_id", "workflow", "event", "branch", "created_at",
    "latest_attempt", "final_status", "final_conclusion", "initial_attempt", "initial_conclusion",
    "initial_started_at", "initial_completed_at", "counted", "source_refresh", "rerun_actor",
)
_EVIDENCE_FIELDS = (
    "run_id", "identity", "lane_id", "created_at", "initial_attempt", "initial_started_at",
    "initial_completed_at", "observed_at", "retry_count", "artifact_identity", "parser_version",
    "selection_policy_version", "kind", "reason", "failed_test_cases",
    "failed_test_cases_lower_bound", "incomplete_reasons",
)
_REASONS = frozenset("""
    archive_entry_limit archive_entry_size_limit archive_size_limit archive_uncompressed_size_limit
    artifact_outside_attempt
    collection_time_limit expired_artifact malformed_archive malformed_result missing_artifact
    missing_attempt_window no_failed_test no_recognized_result_files structured_failed_test
    unverifiable_provenance
""".split())
_STATUS = {"completed", "in_progress", "pending", "queued", "requested", "waiting"}
_CONCLUSIONS = {"action_required", "cancelled", "failure", "neutral", "skipped", "stale",
                "startup_failure", "success", "timed_out"}


def identity(config):
    return {
        "repository": health.repository_of(config),
        "history_retention_days": config["history_retention_days"],
        "source": health._rolling_shared_identity(health._rolling_source_state_identity(config)),
    }


def _attempts(state, records):
    attempts = state["evidence"]["attempts"]
    return {key: attempts[key] for record in records
            if (key := health._rolling_test_evidence_cache_key(record)) in attempts}


def _project_record(record):
    result = {key: record.get(key) for key in _RECORD_FIELDS if key != "source_refresh"}
    # Rerun statistics distinguish only bots from humans. Links are constructed
    # from the trusted repository and run ID, never supplied by the snapshot.
    result["rerun_actor"] = "github-actions[bot]" if result["rerun_actor"] == "github-actions[bot]" else None
    if record.get("source_refresh"):
        result["source_refresh"] = record["source_refresh"]
    return result


def _project_lane(lane):
    fields = ("id", "provider", "workflow", "event", "branch", "diagnostics")
    return health._rolling_lane_identity({"lanes": [{field: lane[field] for field in fields}]})[0]


def github_state(state):
    lanes = [_project_lane(lane) for lane in state["identity"]["lanes"] if lane["provider"] == sources.GITHUB]
    ids = {lane["id"] for lane in lanes}
    records = [_project_record(record) for record in state["records"]
               if record["lane_id"] in ids and record["source"] == "github"]
    pr_records = [_project_record(record) for record in state["pr_ci_records"] if record["source"] == "github"]
    attempts = _attempts(state, (*records, *pr_records))
    return {
        **{key: state[key] for key in ("schema_version", "last_full_reconciliation",
                                      "date_observed_at", "complete_dates",
                                      "pr_ci_complete_dates")},
        "identity": {**state["identity"], "lanes": lanes},
        "records": records,
        "pr_ci_records": pr_records,
        "evidence": health._rolling_test_evidence_cache({
            key: {field: row[field] for field in _EVIDENCE_FIELDS if field in row}
            for key, row in attempts.items()}),
    }


def encode(config, collected_at, state):
    content = {"schema_version": SCHEMA, "identity": identity(config),
               "collected_at": collected_at, "state": github_state(state)}
    return _encoded({**content, "sha256": _digest(content)}) + b"\n"


def _timestamp(value):
    if not sources._matches(r"\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d{1,6})?(?:Z|\+00:00)", value):
        raise ValueError("published seed contains a noncanonical UTC timestamp")
    return health._parse(value)


def _integer(value, minimum=1):
    return type(value) is int and value >= minimum


def _validate_records(state, lanes, pr_lane, cutoff, retained):
    records, pr = state["records"], state["pr_ci_records"]
    attempts = state["evidence"]["attempts"]
    if not (isinstance(records, list) and isinstance(pr, list) and isinstance(attempts, dict)):
        raise ValueError("published seed has invalid record or evidence collections")
    if len(records) + len(pr) > MAX_RECORDS or len(attempts) > MAX_EVIDENCE:
        raise ValueError("published seed exceeds its record or evidence count limit")
    indexed = {}
    for rows, population in ((records, lanes), (pr, {pr_lane["id"]: pr_lane})):
        for row in rows:
            lane = population.get(row["lane_id"])
            if (not lane or row["source"] != "github" or not _integer(row["id"])
                    or row["identity"] != f"github:{row['id']}"
                    or not _integer(row["latest_attempt"])
                    or (row["initial_attempt"] is not None and
                        (not _integer(row["initial_attempt"]) or row["initial_attempt"] > row["latest_attempt"]))
                    or row["workflow"] != lane["workflow"] or row["event"] != lane["event"]
                    or (lane.get("branch") is not None and row["branch"] != lane["branch"])
                    or (row["branch"] is not None and not sources._branch(row["branch"]))
                    or type(row["counted"]) is not bool or row["final_status"] not in _STATUS
                    or (row["counted"] and (row["initial_attempt"] is None
                                            or row["initial_conclusion"] not in ("success", "failure")))
                    or any(value is not None and value not in _CONCLUSIONS
                           for value in (row["initial_conclusion"], row["final_conclusion"]))
                    or _timestamp(row["created_at"]) > cutoff or health._day(row["created_at"]) not in retained):
                raise ValueError("published seed contains an invalid normalized GitHub record")
            for field in ("initial_started_at", "initial_completed_at"):
                if row[field] is not None:
                    _timestamp(row[field])
            if row["counted"] and row["initial_conclusion"] == "failure":
                indexed[health._rolling_test_evidence_cache_key(row)] = row
    for key, item in attempts.items():
        record = indexed.get(key)
        reasons = item.get("incomplete_reasons", [])
        if (not record or not _integer(item["run_id"]) or item["run_id"] != record["id"]
                or not _integer(item["initial_attempt"])
                or any(item.get(name) != record[name] for name in (
                    "identity", "lane_id", "created_at", "initial_attempt",
                    "initial_started_at", "initial_completed_at"))
                or not _integer(item["retry_count"], 0) or not _integer(item["failed_test_cases"], 0)
                or item["kind"] not in ("test", "other") or item["reason"] not in _REASONS
                or not isinstance(reasons, list) or any(reason not in _REASONS for reason in reasons)
                or type(item.get("failed_test_cases_lower_bound", False)) is not bool
                or item["parser_version"] != health.ROLLING_EVIDENCE_PARSER_VERSION
                or item["selection_policy_version"] != health.ROLLING_ARTIFACT_SELECTION_POLICY_VERSION
                or not sources._matches(r"sha256:[0-9a-f]{64}", item["artifact_identity"])):
            raise ValueError("published seed contains invalid GitHub test evidence")
        if _timestamp(item["observed_at"]) > cutoff:
            raise ValueError("published seed has a future evidence observation")


def _trim_state(state, days):
    """An older valid seed can supply retained dates, but never out-of-window shards."""
    dates = set(days)
    records = [row for row in state["records"] if health._day(row["created_at"]) in dates]
    pr_records = [row for row in state["pr_ci_records"] if health._day(row["created_at"]) in dates]
    return {**state, "records": records, "pr_ci_records": pr_records,
            "complete_dates": [day for day in state["complete_dates"] if day in dates],
            "pr_ci_complete_dates": [day for day in state["pr_ci_complete_dates"] if day in dates],
            "date_observed_at": {day: at for day, at in state["date_observed_at"].items() if day in dates},
            "evidence": health._rolling_test_evidence_cache(_attempts(state, (*records, *pr_records)))}


def decode(raw, config, now, *, reuse_compatible=False):
    envelope = json.loads(raw)
    if (not isinstance(envelope, dict)
            or set(envelope) != {"schema_version", "identity", "collected_at", "state", "sha256"}
            or type(envelope["schema_version"]) is not int
            or envelope["schema_version"] != SCHEMA):
        raise ValueError("unsupported published seed schema")
    if envelope["sha256"] != _digest({k: v for k, v in envelope.items() if k != "sha256"}):
        raise ValueError("published seed checksum mismatch")
    current = identity(config)
    previous = envelope["identity"]
    if previous != current and not reuse_compatible:
        raise ValueError("published seed collection identity does not match")
    if (previous.keys() != current.keys()
            or previous["repository"] != current["repository"]
            or previous["source"].keys() != current["source"].keys()
            or previous["source"]["evidence_parser_version"] != current["source"]["evidence_parser_version"]):
        raise ValueError("published seed collection identity cannot be migrated")
    prior_pr = previous["source"]["pr_ci"]
    collected_at = _timestamp(envelope["collected_at"])
    if collected_at > now:
        raise ValueError("published seed cutoff is invalid")
    state = envelope["state"]
    if (state["schema_version"] != health.ROLLING_SOURCE_STATE_SCHEMA_VERSION
            or health._rolling_shared_identity(state["identity"]) != previous["source"]):
        raise ValueError("published seed source state is incompatible")
    lanes = state["identity"]["lanes"]
    if (not lanes or len({lane["id"] for lane in lanes}) != len(lanes)
            or any(lane != _project_lane(lane) or lane["provider"] != sources.GITHUB
                   or not sources._matches(r"[a-z0-9][a-z0-9-]{0,127}", lane["id"])
                   or lane["id"] == prior_pr["id"] or not sources._workflow(lane["workflow"])
                   or not sources._matches(r"[a-z_]+", lane["event"]) or lane["event"] == "pull_request"
                   or not sources._branch(lane["branch"]) or type(lane["diagnostics"]) is not bool for lane in lanes)):
        raise ValueError("published seed contains an invalid GitHub lane identity")
    # Validate dates against the snapshot's old window, not the new settings.
    # Check only dates present in the payload; never allocate a range from untrusted settings.
    retention_config = {**previous["source"], "history_retention_days": previous["history_retention_days"]}
    for key in ("rolling_window_days", "graph_history_days", "history_retention_days"):
        if not _integer(retention_config[key]):
            raise ValueError("published seed contains invalid retention settings")
    retention = health._rolling_source_retention_days(retention_config)

    def retained_date(day):
        parsed = date.fromisoformat(day)
        return parsed.isoformat() == day and 0 <= (collected_at.date() - parsed).days < retention

    for field in ("complete_dates", "pr_ci_complete_dates"):
        if not isinstance(state[field], list) or not all(map(retained_date, state[field])):
            raise ValueError("published seed contains coverage dates outside its retention window")
    if not isinstance(state["date_observed_at"], dict) or not all(map(retained_date, state["date_observed_at"])):
        raise ValueError("published seed contains observation dates outside its retention window")
    for observed in state["date_observed_at"].values():
        if observed is not None and _timestamp(observed) > collected_at:
            raise ValueError("published seed has a future date observation")
    retained = set(state["complete_dates"]) | set(state["pr_ci_complete_dates"])
    _validate_records(state, {lane["id"]: lane for lane in lanes}, prior_pr, collected_at, retained)
    # No URL fields are portable; every generated run URL is a github.com link.
    if state != github_state(state):
        raise ValueError("published seed contains fields outside the GitHub data allowlist")
    health._validate_rolling_source_state(state, {"pr_ci": prior_pr}, now=envelope["collected_at"])
    full = state["last_full_reconciliation"]
    if full != date.fromisoformat(full).isoformat() or full > collected_at.date().isoformat():
        raise ValueError("published seed reconciliation date is invalid")
    if reuse_compatible:
        # The planner compares delivery lanes individually after branch discovery.
        # If PR CI changed, backfill just that population, not the delivery lanes.
        state["identity"] = {**current["source"], "lanes": lanes}
        if prior_pr != current["source"]["pr_ci"]:
            state["pr_ci_records"] = []
            state["pr_ci_complete_dates"] = []
    state = _trim_state(state, health._rolling_dates(now.isoformat(), health._rolling_source_retention_days(config)))
    if reuse_compatible:
        state["seed_lane_coverage"] = {
            lane["id"]: {"dates": state["complete_dates"], "last_full": full} for lane in lanes
        }
        state["seed_lane_coverage"][config["pr_ci"]["id"]] = {
            "dates": state["pr_ci_complete_dates"], "last_full": full
        }
    return collected_at, state


def read_bytes(data, config, now, *, reuse_compatible=False):
    if len(data) > MAX_COMPRESSED_BYTES:
        raise ValueError("published seed exceeds the compressed size limit")
    with gzip.GzipFile(fileobj=io.BytesIO(data)) as stream:
        raw = stream.read(MAX_JSON_BYTES + 1)
    if len(raw) > MAX_JSON_BYTES:
        raise ValueError("published seed exceeds the uncompressed size limit")
    return decode(raw, config, now, reuse_compatible=reuse_compatible)


def file_bytes(path):
    with Path(path).open("rb") as stream:
        data = stream.read(MAX_COMPRESSED_BYTES + 1)
    if len(data) > MAX_COMPRESSED_BYTES:
        raise ValueError("published seed exceeds the compressed size limit")
    return data


def location(repository=None, branch=None):
    return (repository or os.environ.get("ASPIRE_CI_SEED_REPOSITORY") or health.DEFAULT_GITHUB_REPOSITORY,
            branch or os.environ.get("ASPIRE_CI_SEED_BRANCH") or BRANCH)


def _download(url):
    # raw.githubusercontent.com serves the file bytes unchanged, needs no sign-in for a public
    # repository, and does not count against the REST rate limit. `gh api` with the raw media
    # type fails on this binary gzip body ("transform: short source buffer").
    request = urllib.request.Request(url, headers={"User-Agent": "aspire-team-app-ci-health"})
    with urllib.request.urlopen(request, timeout=15) as response:
        content_length = response.headers.get("Content-Length")
        data = response.read(MAX_COMPRESSED_BYTES + 1)
    if len(data) > MAX_COMPRESSED_BYTES:
        raise ValueError("published seed exceeds the compressed size limit")
    # A bounded HTTP read can return early without raising IncompleteRead.
    if content_length is not None and len(data) < int(content_length):
        raise OSError(f"incomplete seed response: read {len(data)} of {content_length} bytes")
    return data


class SeedReadError(ValueError):
    """Transport or HTTP failure, as distinct from an invalid seed payload."""

    def __init__(self, repository, branch, cause):
        super().__init__(f"could not read published seed from {repository}@{branch}: {cause}")
        self.status = cause.code if isinstance(cause, HTTPError) else None


def get(config, now, *, repository=None, branch=None, revision=None, reuse_compatible=False):
    override = os.environ.get("ASPIRE_CI_SEED_FILE")
    if override:
        return read_bytes(file_bytes(override), config, now, reuse_compatible=reuse_compatible)
    repository, branch = location(repository, branch)
    if not re.fullmatch(r"[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+", repository):
        raise ValueError("invalid published seed repository; expected owner/name")
    # refs/heads/ keeps a branch name containing "/" unambiguous in the raw URL.
    ref = revision or f"refs/heads/{quote(branch, safe='/')}"
    url = f"https://raw.githubusercontent.com/{repository}/{ref}/{FILENAME}"
    try:
        data = _download(url)
    except (OSError, HTTPException) as exc:
        if isinstance(exc, HTTPError):
            exc.close()
        raise SeedReadError(repository, branch, exc) from exc
    try:
        return read_bytes(data, config, now, reuse_compatible=reuse_compatible)
    except EOFError as exc:
        # A short body without Content-Length is only detectable by gzip.
        raise SeedReadError(repository, branch, exc) from exc


def _newer_rows(remote_rows, cached_rows, remote, cached, published_at, local_at, retained):
    """Keep counted local-only runs when an independently collected seed omits them."""
    newer = {row["identity"]: (row, remote) for row in remote_rows}
    for row in cached_rows:
        day = health._day(row["created_at"])
        if day not in retained:
            continue
        key = row["identity"]
        if key in newer:
            remote_date = health._day(newer[key][0]["created_at"])
            remote_at = health._parse(remote["date_observed_at"].get(remote_date)) or published_at
            cached_at = health._parse((cached.get("date_observed_at") or {}).get(day)) or local_at
            if cached_at > remote_at:
                newer[key] = row, cached
        elif row["counted"]:
            carried = health.carry_rolling_unverified(row, cached.get("last_full_reconciliation"),
                                                     published_at.isoformat().replace("+00:00", "Z"))
            newer[key] = carried, cached
    return list(newer.values())


def merge(local, published, config, now):
    """Merge the freshest compatible observations per lane, including PR CI."""
    published_at, remote = published
    local_at = health._parse(local["now"]) if local is not None else None
    cached = local["state"] if local is not None else None
    remote_ids = health._rolling_reusable_lane_ids(remote, config)
    cached_ids = health._rolling_reusable_lane_ids(cached, config) if cached is not None else set()
    newer = local_at is None or published_at > local_at
    take_remote = remote_ids if newer else remote_ids - cached_ids
    if not take_remote and not newer:
        return None
    take_cached = cached_ids - take_remote
    pr = remote if newer else cached
    delivery = [(state, ids) for state, ids in ((remote, take_remote), (cached, take_cached)) if ids]
    retained = set(health._rolling_dates(now.isoformat(), health._rolling_source_retention_days(config)))
    remote_rows = [row for row in remote["records"] if row["lane_id"] in take_remote]
    cached_rows = [] if cached is None else cached["records"]
    records_and_states = _newer_rows(
        remote_rows, [row for row in cached_rows if row["lane_id"] in take_remote & cached_ids],
        remote, cached, published_at, local_at, retained)
    records_and_states.extend((row, cached) for row in cached_rows if row["lane_id"] in take_cached)
    pr_records_and_states = _newer_rows(
        remote["pr_ci_records"], cached["pr_ci_records"] if cached is not None else [],
        remote, cached, published_at, local_at, retained) if newer else [
            (row, cached) for row in cached["pr_ci_records"]]
    contributors = [state for state, _ in delivery]
    if not any(pr is state for state in contributors):
        contributors.append(pr)
    dates = [set(state["complete_dates"]) for state in contributors]
    observations = [state.get("date_observed_at", {}) for state in contributors]
    shared_dates = set.intersection(*dates)
    # Preserve every contributor's records while carrying coverage by lane, so
    # gaps in an older local Azure cache don't force GitHub dates to be re-read.
    all_dates = set.union(*dates) | {health._day(row["created_at"]) for row, _ in records_and_states}
    full_dates = [state.get("last_full_reconciliation") for state in contributors]
    coverage = {
        lane_id: {"dates": state["complete_dates"], "last_full": state["last_full_reconciliation"]}
        for state, ids in delivery for lane_id in ids
    }
    coverage[config["pr_ci"]["id"]] = {"dates": pr["pr_ci_complete_dates"],
                                       "last_full": pr["last_full_reconciliation"]}
    merged = {
        **pr,
        "identity": {**pr["identity"], "lanes": [
            lane for lane in health._rolling_lane_identity(config)
            if lane["id"] in take_remote | take_cached]},
        "complete_dates": sorted(all_dates),
        "pr_ci_complete_dates": sorted(set(pr["pr_ci_complete_dates"]) |
                                       {health._day(row["created_at"]) for row, _ in pr_records_and_states}),
        "seed_lane_coverage": coverage,
        "date_observed_at": {day: min(observed[day] for observed in observations)
                             for day in shared_dates if all(obs.get(day) for obs in observations)},
        "last_full_reconciliation": min(full_dates) if all(full_dates) else None,
        "records": [row for row, _ in records_and_states],
        "pr_ci_records": [row for row, _ in pr_records_and_states],
        "evidence": health._rolling_test_evidence_cache({
            key: value for row, state in (*records_and_states, *pr_records_and_states)
            for key, value in _attempts(state, [row]).items()}),
    }
    health._validate_rolling_source_state(merged, config, now=now.isoformat())
    return merged
