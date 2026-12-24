"""Read v3/v6 snapshots and adapt compatible observations to the local cache."""

from http.client import HTTPException
import json
import os
import re
import subprocess
import urllib.request
from urllib.error import HTTPError
import zlib
from uuid import UUID
from datetime import date
from pathlib import Path
from urllib.parse import quote

import ci_health as health
import sources
from shared_json_store import _digest, _encoded

BRANCH = "memory/ci-health"
FILENAME = "ci-health-seed.json.gz"
SCHEMA = 3
STATE_SCHEMA = 6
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
    "initial_started_at", "initial_completed_at", "counted", "rerun_actor",
    "source_id", "raw_reason", "raw_result", "url",
)
_EVIDENCE_FIELDS = (
    "run_id", "identity", "lane_id", "created_at", "initial_attempt", "initial_started_at",
    "initial_completed_at", "observed_at", "retry_count", "parser_version",
    "selection_policy_version", "kind", "reason", "failed_test_cases",
)
_REASONS = frozenset("""
    archive_entry_limit archive_entry_size_limit archive_size_limit archive_uncompressed_size_limit
    artifact_download_failed artifact_outside_attempt report_complexity_limit
    collection_time_limit expired_artifact malformed_archive malformed_result missing_artifact
    missing_attempt_window no_failed_test no_recognized_result_files structured_failed_test
    unverifiable_provenance
""".split())
_STATUS = {"completed", "in_progress", "pending", "queued", "requested", "waiting"}
_CONCLUSIONS = {"action_required", "cancelled", "failure", "neutral", "skipped", "stale",
                "startup_failure", "success", "timed_out"}
_AZURE_REASONS = set("""
    manual individualCI batchedCI schedule scheduleForced userCreated validateShelveset
    checkInShelveset pullRequest buildCompletion resourceTrigger
""".split())


def identity(config):
    return {
        "repository": health.repository_of(config),
        "history_retention_days": config["history_retention_days"],
        "source": health._rolling_shared_identity(health._rolling_source_state_identity(config)),
    }


def _attempts(state, records):
    attempts = state["evidence"]["attempts"]
    return {key: attempts[key] for record in records
            if (key := _local_evidence_key(record)) in attempts}


def _local_evidence_key(row):
    if row["source"] == "azure-devops":
        return f"{row['identity']}:1"
    return health._rolling_test_evidence_cache_key(row)


def _fields(value, required, optional=()):
    if not isinstance(value, dict) or not set(required) <= value.keys() <= set(required) | set(optional):
        raise ValueError("published seed fields are outside the v3 allowlist")


def _timestamp(value):
    if not sources._matches(r"\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d{1,6})?(?:Z|\+00:00)", value):
        raise ValueError("published seed contains a noncanonical UTC timestamp")
    return health._parse(value)


def _date(value):
    day = date.fromisoformat(value)
    if day.isoformat() != value:
        raise ValueError("published seed contains a noncanonical UTC date")
    return day


def _integer(value, minimum=1):
    return type(value) is int and minimum <= value <= 2**63 - 1


def _validate_lane(lane, repository, *, pr=False):
    expected = ("id", "provider", "source_id", "workflow", "event")
    _fields(lane, (*expected, "attempt_one_population") if pr else (
        *expected, "branch", "definition_id", "definition_name", "diagnostics",
        "eligible_reasons", "organization", "project"))
    if (not sources._matches(r"[a-z0-9][a-z0-9-]{0,127}", lane["id"])
            or not sources._matches(r"[a-z_]+", lane["event"])
            or (not pr and (not sources._branch(lane["branch"]) or type(lane["diagnostics"]) is not bool))):
        raise ValueError("published seed contains an invalid lane identity")
    if lane["provider"] == sources.GITHUB:
        if (lane["source_id"] != f"github:{repository}" or not sources._workflow(lane["workflow"])
                or (pr and (lane["event"] != "pull_request" or lane["attempt_one_population"] is not True))
                or (not pr and (lane["event"] == "pull_request" or lane["eligible_reasons"] != []
                    or any(lane[key] is not None for key in ("organization", "project", "definition_id", "definition_name"))))):
            raise ValueError("published seed contains an invalid GitHub population")
    elif (pr or lane["provider"] != sources.AZURE or lane["event"] != "build" or lane["workflow"] is not None
          or any(not sources._matches(r"[^/\\\x00-\x1f\x7f]+", lane[key])
                 or lane[key].strip() != lane[key] or lane[key] in (".", "..") for key in ("organization", "project"))
          or not _integer(lane["definition_id"]) or lane["source_id"] != health._azdo_source_id(lane)
          or not lane["eligible_reasons"]
          or not sources._strings(lane["eligible_reasons"],
                                  lambda reason: isinstance(reason, str) and reason in _AZURE_REASONS)
          or (lane["definition_name"] is not None
              and (not isinstance(lane["definition_name"], str) or not lane["definition_name"]))):
        raise ValueError("published seed contains an invalid Azure population")


def _validate_run(row, lane, observed, cutoff, retention, *, pr):
    azure = lane["provider"] == sources.AZURE
    _fields(row, (*_RECORD_FIELDS, "raw_status") if azure else _RECORD_FIELDS, ("source_refresh",))
    created = _timestamp(row["created_at"])
    day = created.date().isoformat()
    initial, latest = row["initial_attempt"], row["latest_attempt"]
    initial_result, final = row["initial_conclusion"], row["final_conclusion"]
    status, counted = row["final_status"], row["counted"]
    if (not _integer(row["id"]) or not _integer(latest)
            or (initial is not None and (not _integer(initial) or initial > latest))
            or row["source"] != lane["provider"] or row["source_id"] != lane["source_id"]
            or row["identity"] != f"{lane['source_id']}:{row['id']}"
            or row["workflow"] != lane["workflow"] or row["event"] != lane["event"]
            or (not pr and row["branch"] != lane["branch"])
            or (row["branch"] is not None and not sources._branch(row["branch"]))
            or type(counted) is not bool or not isinstance(status, str) or status not in _STATUS
            or any(value is not None and (not isinstance(value, str) or value not in _CONCLUSIONS)
                   for value in (initial_result, final))
            or created > cutoff or (cutoff.date() - created.date()).days >= retention
            or ("source_refresh" not in row and (day not in observed or created > _timestamp(observed[day])))):
        raise ValueError("published seed contains an invalid run or lane observation")
    if azure:
        path = lane["source_id"].removeprefix("azure:").rsplit("/", 1)[0]
        result = row["raw_result"]
        statuses = {"notStarted": "queued", "postponed": "waiting", "inProgress": "in_progress",
                    "cancelling": "in_progress", "completed": "completed"}
        conclusions = {None: None, "none": None, "succeeded": "success", "partiallySucceeded": "success",
                       "failed": "failure", "canceled": "cancelled"}
        if (not isinstance(result, str) and result is not None
                or not isinstance(row["raw_status"], str)
                or row["url"] != f"https://dev.azure.com/{path}/_build/results?buildId={row['id']}"
                or row["raw_reason"] not in lane["eligible_reasons"] or statuses.get(row["raw_status"]) != status
                or result not in conclusions or conclusions[result] != final
                or (status == "completed") != (final is not None)
                or counted != (final in ("success", "failure")) or latest != 1
                or (counted and (initial != 1 or initial_result != final))
                or (not counted and initial_result not in (None, final)) or row["rerun_actor"] is not None):
            raise ValueError("published seed contains an invalid Azure build outcome or URL")
    else:
        repository = lane["source_id"].removeprefix("github:")
        if (row["url"] != f"https://github.com/{repository}/actions/runs/{row['id']}"
                or row["raw_reason"] != lane["event"] or row["raw_result"] != final
                or (status != "completed" and final is not None) or (pr and initial != 1)
                or (counted and (initial is None or initial_result not in ("success", "failure")))
                or row["rerun_actor"] not in (None, "github-actions[bot]")):
            raise ValueError("published seed contains an invalid GitHub outcome or URL outside the allowlist")
    for field in ("initial_started_at", "initial_completed_at"):
        if row[field] is not None:
            _timestamp(row[field])
    if "source_refresh" in row:
        refresh = row["source_refresh"]
        health._validate_rolling_record_source_refresh(row)
        first = _timestamp(refresh["first_missing_at"])
        if (not counted or not created <= first <= _timestamp(refresh["last_missing_at"]) <= cutoff
                or (refresh["last_verified_full_refresh"] is not None
                    and _date(refresh["last_verified_full_refresh"]) > first.date())):
            raise ValueError("published seed contains invalid carry-forward provenance")


def _validate_evidence(item, row, cutoff):
    azure = row["source"] == sources.AZURE
    digest_field = "result_identity" if azure else "artifact_identity"
    _fields(item, (*_EVIDENCE_FIELDS, digest_field, *(("retry_scopes",) if azure else ())),
            ("failed_test_cases_lower_bound", "incomplete_reasons"))
    reasons = item.get("incomplete_reasons", [])
    if (not _integer(item["run_id"]) or item["run_id"] != row["id"]
            or any(item[key] != row[key] for key in ("identity", "lane_id", "created_at", "initial_attempt",
                                                    "initial_started_at", "initial_completed_at"))
            or not _integer(item["retry_count"], 0) or not _integer(item["failed_test_cases"], 0)
            or item["kind"] not in ("test", "other")
            or not isinstance(item["reason"], str) or item["reason"] not in _REASONS
            or not isinstance(reasons, list)
            or any(not isinstance(reason, str) or reason not in _REASONS for reason in reasons)
            or type(item.get("failed_test_cases_lower_bound", False)) is not bool
            or item["parser_version"] != health.ROLLING_EVIDENCE_PARSER_VERSION
            or item["selection_policy_version"] != health.ROLLING_ARTIFACT_SELECTION_POLICY_VERSION
            or not sources._matches(r"sha256:[0-9a-f]{64}", item[digest_field])
            or _timestamp(item["observed_at"]) > cutoff):
        raise ValueError("published seed contains invalid test evidence")
    if azure:
        scopes = item["retry_scopes"]
        if not isinstance(scopes, list) or len(scopes) > 1000:
            raise ValueError("published seed exceeds its Azure retry scope limit")
        seen = set()
        for scope in scopes:
            _fields(scope, ("kind", "timeline_id", "record_id", "attempt"))
            ids = [scope["timeline_id"], scope["record_id"]]
            if (scope["kind"] not in ("stage", "job") or not _integer(scope["attempt"], 2)
                    or any(not sources._matches(r"(?i)[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}", value)
                           or UUID(value).int == 0 for value in ids)):
                raise ValueError("published seed contains an invalid Azure retry scope")
            key = (scope["kind"], *map(UUID, ids), scope["attempt"])
            if key in seen:
                raise ValueError("published seed contains a duplicate Azure retry scope")
            seen.add(key)


def _local_row(row):
    local = {key: value for key, value in row.items() if key != "url"}
    if row["source"] == sources.GITHUB:
        # The local cache is already split by GitHub repository. Reuse its
        # existing keys so cached runs and artifact evidence still match.
        return {**local, "source": "github", "identity": f"github:{row['id']}"}
    return {**local, "provider_result": None if row["raw_result"] == "none" else row["raw_result"],
            "outcome_policy_version": health.ROLLING_AZDO_OUTCOME_POLICY_VERSION}


def decode(raw, config, now, *, reuse_compatible=False):
    envelope = json.loads(raw)
    _fields(envelope, ("schema_version", "identity", "collected_at", "state", "sha256"))
    if type(envelope["schema_version"]) is not int or envelope["schema_version"] != SCHEMA:
        raise ValueError("unsupported published seed schema; expected envelope v3")
    if envelope["sha256"] != _digest({key: value for key, value in envelope.items() if key != "sha256"}):
        raise ValueError("published seed checksum mismatch")
    current = identity(config)
    previous = envelope["identity"]
    _fields(previous, current)
    wire_source = previous["source"]
    _fields(wire_source, current["source"])
    repository = current["repository"]
    prior_pr = wire_source["pr_ci"]
    _validate_lane(prior_pr, repository, pr=True)
    local_pr = {key: value for key, value in prior_pr.items() if key != "source_id"}
    comparable = {**previous, "source": {**wire_source, "pr_ci": local_pr}}
    if not reuse_compatible and comparable != current:
        raise ValueError("published seed collection identity does not match")
    if (previous["repository"] != repository
            or wire_source["evidence_parser_version"] != health.ROLLING_EVIDENCE_PARSER_VERSION):
        raise ValueError("published seed collection identity is incompatible")
    cutoff = _timestamp(envelope["collected_at"])
    if cutoff > now:
        raise ValueError("published seed cutoff is in the future")
    window = {**wire_source, "history_retention_days": previous["history_retention_days"]}
    if any(not _integer(window[key]) for key in ("rolling_window_days", "graph_history_days", "history_retention_days")):
        raise ValueError("published seed retention is invalid")
    retention = health._rolling_source_retention_days(window)
    retained = set(health._rolling_dates(now.isoformat(), health._rolling_source_retention_days(config)))
    state = envelope["state"]
    _fields(state, ("schema_version", "identity", "coverage", "release_discovery", "records", "pr_ci_records", "evidence"))
    if type(state["schema_version"]) is not int or state["schema_version"] != STATE_SCHEMA:
        raise ValueError("unsupported published seed state; expected state v6")
    _fields(state["identity"], (*wire_source, "lanes"))
    if health._rolling_shared_identity(state["identity"]) != wire_source:
        raise ValueError("published seed state identity does not match")
    lanes = {}
    if not isinstance(state["identity"]["lanes"], list) or not state["identity"]["lanes"]:
        raise ValueError("published seed has no delivery lanes")
    for lane in state["identity"]["lanes"]:
        _validate_lane(lane, repository)
        if lane["id"] in lanes or lane["id"] == prior_pr["id"]:
            raise ValueError("published seed has a duplicate lane")
        lanes[lane["id"]] = lane

    _fields(state["coverage"], (*lanes, prior_pr["id"]))
    coverage = {}
    for lane_id, value in state["coverage"].items():
        _fields(value, ("last_full_reconciliation", "date_observed_at"))
        full = value["last_full_reconciliation"]
        observed = value["date_observed_at"]
        if (full is not None and _date(full) > cutoff.date()) or not isinstance(observed, dict):
            raise ValueError("published seed lane coverage is invalid")
        for day, timestamp in observed.items():
            parsed = _date(day)
            stamp = _timestamp(timestamp)
            if not 0 <= (cutoff.date() - parsed).days < retention or stamp > cutoff or stamp.date() < parsed:
                raise ValueError("published seed lane observation is outside its coverage")
        dates = {day: stamp for day, stamp in observed.items() if day in retained}
        coverage[lane_id] = {"dates": sorted(dates), "last_full": full, "date_observed_at": dates}

    discoveries = state["release_discovery"]
    if not isinstance(discoveries, dict):
        raise ValueError("published seed release discovery is invalid")
    for key, value in discoveries.items():
        _fields(value, ("start", "through"))
        if (not sources._matches(rf"github:{re.escape(repository)}:[\w.-]+\.ya?ml:[a-z_]+:release/\*", key)
                or ":pull_request:" in key or not _date(value["start"]) <= _date(value["through"]) <= cutoff.date()):
            raise ValueError("published seed contains an invalid release discovery range")

    evidence = state["evidence"]
    _fields(evidence, ("schema_version", "parser_version", "selection_policy_version", "attempts"))
    attempts = evidence["attempts"]
    if ({key: value for key, value in evidence.items() if key != "attempts"}
            != {"schema_version": 3, "parser_version": health.ROLLING_EVIDENCE_PARSER_VERSION,
                "selection_policy_version": health.ROLLING_ARTIFACT_SELECTION_POLICY_VERSION}
            or not isinstance(attempts, dict) or not all(isinstance(state[key], list) for key in ("records", "pr_ci_records"))):
        raise ValueError("published seed record or evidence collection is invalid")
    if len(state["records"]) + len(state["pr_ci_records"]) > MAX_RECORDS or len(attempts) > MAX_EVIDENCE:
        raise ValueError("published seed exceeds its record or evidence count limit")
    seen = set()
    eligible = {}
    delivery, pr_rows = [], []
    for key, population, target in (("records", lanes, delivery),
                                     ("pr_ci_records", {prior_pr["id"]: prior_pr}, pr_rows)):
        for row in state[key]:
            lane_id = row["lane_id"]
            if lane_id not in population:
                raise ValueError("published seed record has no matching lane")
            _validate_run(row, population[lane_id], state["coverage"][lane_id]["date_observed_at"],
                          cutoff, retention, pr=key == "pr_ci_records")
            if row["identity"] in seen:
                raise ValueError("published seed contains a duplicate run identity")
            seen.add(row["identity"])
            if row["source"] == sources.AZURE and row["final_status"] == "completed":
                eligible[f"{row['identity']}:1"] = row
            elif row["source"] == sources.GITHUB and row["counted"] and row["initial_conclusion"] == "failure":
                eligible[f"{row['identity']}:{row['initial_attempt']}"] = row
            if health._day(row["created_at"]) in retained:
                target.append(_local_row(row))
    local_attempts = {}
    retained_ids = {row["identity"] for row in (*delivery, *pr_rows)}
    for key, item in attempts.items():
        if key not in eligible:
            raise ValueError("published seed evidence has no eligible run")
        row = eligible[key]
        _validate_evidence(item, row, cutoff)
        local = _local_row(row)
        if local["identity"] in retained_ids:
            local_attempts[_local_evidence_key(local)] = {
                **item, "identity": local["identity"], "latest_attempt": local["latest_attempt"]}

    pr_id = config["pr_ci"]["id"]
    if local_pr != current["source"]["pr_ci"]:
        for row in pr_rows:
            local_attempts.pop(_local_evidence_key(row), None)
        pr_rows = []
        coverage.pop(prior_pr["id"])
        coverage[pr_id] = {"dates": [], "last_full": None, "date_observed_at": {}}
    local_lanes = [{key: value for key, value in lane.items() if key != "source_id"} for lane in lanes.values()]
    for lane in local_lanes:
        lane["eligible_reasons"] = sorted(lane["eligible_reasons"])
    return cutoff, {
        "schema_version": health.ROLLING_SOURCE_STATE_SCHEMA_VERSION,
        "identity": {**current["source"], "lanes": local_lanes},
        "records": delivery, "pr_ci_records": pr_rows,
        "complete_dates": sorted({day for lane_id in lanes for day in coverage[lane_id]["dates"]}
                                 | {health._day(row["created_at"]) for row in delivery}),
        "pr_ci_complete_dates": sorted(set(coverage[pr_id]["dates"]) | {health._day(row["created_at"]) for row in pr_rows}),
        "seed_lane_coverage": coverage,
        "evidence": health._rolling_test_evidence_cache(local_attempts),
    }


def read_bytes(data, config, now, *, reuse_compatible=False):
    if len(data) > MAX_COMPRESSED_BYTES:
        raise ValueError("published seed exceeds the compressed size limit")
    stream = zlib.decompressobj(wbits=31)
    raw = stream.decompress(data, MAX_JSON_BYTES + 1)
    if len(raw) > MAX_JSON_BYTES:
        raise ValueError("published seed exceeds the uncompressed size limit")
    if not stream.eof:
        raise EOFError("incomplete gzip seed")
    if stream.unused_data:
        raise ValueError("published seed must contain one gzip member")
    if raw != _encoded(json.loads(raw)) + b"\n":
        raise ValueError("published seed must use canonical JSON with a final LF")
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


def _lane_coverage(state, lane_id, *, pr=False):
    coverage = state.get("seed_lane_coverage", state.get("lane_coverage", {}))
    if lane_id in coverage:
        return coverage[lane_id]
    dates = state["pr_ci_complete_dates" if pr else "complete_dates"]
    observed = state.get("date_observed_at", {})
    return {"dates": dates, "last_full": state["last_full_reconciliation"],
            "date_observed_at": {day: observed[day] for day in dates if observed.get(day)}}


def _merge_lane(remote, cached, published_at, local_at, retained):
    """Prefer the most recent complete observation of each lane/date."""
    remote_state, remote_rows, remote_coverage = remote
    cached_state, cached_rows, cached_coverage = cached
    remote_dates = set(remote_coverage["dates"]) & retained
    cached_dates = set(cached_coverage["dates"]) & retained
    remote_observed = remote_coverage["date_observed_at"]
    cached_observed = cached_coverage["date_observed_at"]

    def prefers_remote(day):
        return day in remote_dates and (day not in cached_dates or
            (health._parse(remote_observed.get(day)) or published_at)
            > (health._parse(cached_observed.get(day)) or local_at))

    remote_wins = {day for day in remote_dates if prefers_remote(day)}
    cached_by_id = {row["identity"]: row for row in cached_rows if health._day(row["created_at"]) in retained}
    chosen = {}
    for row in remote_rows:
        day = health._day(row["created_at"])
        if day in retained and (day in remote_wins or day not in cached_dates):
            cached_row = cached_by_id.get(row["identity"])
            if cached_row is None or (
                (health._parse(remote_observed.get(day)) or published_at)
                > (health._parse(cached_observed.get(health._day(cached_row["created_at"]))) or local_at)
            ):
                chosen[row["identity"]] = row, remote_state
    for key, row in cached_by_id.items():
        if key in chosen:
            continue
        day = health._day(row["created_at"])
        if day in remote_wins and health._parse(row["created_at"]) <= health._parse(remote_observed[day]):
            if not row["counted"]:
                continue
            row = health.carry_rolling_unverified(row, cached_coverage["last_full"],
                                                 published_at.isoformat().replace("+00:00", "Z"))
        chosen[key] = row, cached_state
    observed = {day: stamp for day in cached_dates | remote_dates
                if (stamp := (remote_observed if day in remote_wins else cached_observed).get(day))}
    full_dates = [value for value in (remote_coverage["last_full"], cached_coverage["last_full"]) if value]
    coverage = {"dates": sorted(cached_dates | remote_dates), "last_full": max(full_dates, default=None),
                "date_observed_at": observed}
    used = bool(remote_wins or any(state is remote_state for _, state in chosen.values())
                or coverage["last_full"] != cached_coverage["last_full"])
    return list(chosen.values()), coverage, used


def _merge_attempts(chosen, remote, cached, remote_rows, cached_rows):
    attempts = {}
    used_remote = False
    for row, state in chosen:
        key = _local_evidence_key(row)
        preferred = state["evidence"]["attempts"].get(key)
        alternative_state, alternative_rows = (cached, cached_rows) if state is remote else (remote, remote_rows)
        if row["source"] == "github" and alternative_state is not None:
            alternate_row = alternative_rows.get((row["lane_id"], row["identity"]))
            other = alternative_state["evidence"]["attempts"].get(key)
            if (alternate_row is not None and other is not None and other.get("kind") == "test"
                    and (alternate_row.get("latest_attempt", 1) == row.get("latest_attempt", 1)
                         or (alternative_state is cached and other.get("attempt_label_verified") is True))
                    and health._rolling_evidence_matches_attempt(other, row)):
                if preferred is None:
                    preferred = other
                    if alternate_row["latest_attempt"] != row["latest_attempt"]:
                        preferred = {**other, "failed_test_cases_lower_bound": True,
                                     "incomplete_reasons": sorted(
                                         health._rolling_incomplete_evidence_reasons(other) | {"missing_artifact"})}
                    used_remote |= alternative_state is remote
                else:
                    reasons = health._rolling_incomplete_evidence_reasons(preferred)
                    if reasons or preferred.get("failed_test_cases_lower_bound"):
                        retained = health._retain_rolling_test_failures(
                            preferred, other, row, reasons | health._rolling_incomplete_evidence_reasons(other))
                        used_remote |= retained is not preferred and alternative_state is remote
                        preferred = retained
        if preferred is not None:
            attempts[key] = preferred
    return attempts, used_remote


def merge(local, published, config, now):
    """Merge matching populations; a missing Azure lane cannot replace a local one."""
    published_at, remote = published
    cached = health._scope_cached_azure_rows(local["state"]) if local is not None else None
    local_at = health._parse(local["now"]) if local is not None else published_at
    remote_ids = health._rolling_reusable_lane_ids(remote, config)
    cached_ids = health._rolling_reusable_lane_ids(cached, config)
    pr_id = config["pr_ci"]["id"]
    retained = set(health._rolling_dates(now.isoformat(), health._rolling_source_retention_days(config)))
    empty = {"dates": [], "last_full": None, "date_observed_at": {}}
    coverage, records = {}, {}
    used = False

    def by_lane(state):
        rows = {}
        if state is not None:
            for row in (*state["records"], *state["pr_ci_records"]):
                rows.setdefault(row["lane_id"], []).append(row)
        return rows

    remote_rows, cached_rows = by_lane(remote), by_lane(cached)
    for lane_id in sorted(remote_ids | cached_ids | {pr_id}):
        pr = lane_id == pr_id
        use_remote = pr or lane_id in remote_ids
        use_cached = cached is not None and (pr or lane_id in cached_ids)
        records[lane_id], coverage[lane_id], used_remote = _merge_lane(
            (remote, remote_rows.get(lane_id, ()), _lane_coverage(remote, lane_id, pr=pr))
            if use_remote else (remote, (), empty),
            (cached, cached_rows.get(lane_id, ()), _lane_coverage(cached, lane_id, pr=pr))
            if use_cached else (cached, (), empty),
            published_at, local_at, retained)
        used |= used_remote
    pr_records = records.pop(pr_id)
    delivery = [item for rows in records.values() for item in rows]

    def compatible_rows(by_lane, lane_ids):
        return {(lane_id, row["identity"]): row for lane_id in lane_ids | {pr_id}
                for row in by_lane.get(lane_id, ())}

    attempts, used_remote_evidence = _merge_attempts(
        (*delivery, *pr_records), remote, cached,
        compatible_rows(remote_rows, remote_ids), compatible_rows(cached_rows, cached_ids))
    if not used and not used_remote_evidence:
        return None
    record_days = {health._day(row["created_at"]) for row, _ in delivery}
    delivery_dates = set().union(*(coverage[lane_id]["dates"] for lane_id in records))
    dates = set.intersection(*(set(value["date_observed_at"]) for value in coverage.values()))
    observations = {day: min((value["date_observed_at"][day] for value in coverage.values()), key=health._parse)
                    for day in dates}
    reconciliations = [value["last_full"] for value in coverage.values()]
    merged = {
        "schema_version": health.ROLLING_SOURCE_STATE_SCHEMA_VERSION,
        "identity": {**remote["identity"], "lanes": [
            lane for lane in health._rolling_lane_identity(config) if lane["id"] in records]},
        "complete_dates": sorted(delivery_dates | record_days),
        "pr_ci_complete_dates": sorted(set(coverage[pr_id]["dates"]) |
                                       {health._day(row["created_at"]) for row, _ in pr_records}),
        "seed_lane_coverage": coverage,
        "date_observed_at": observations,
        "last_full_reconciliation": min(reconciliations) if all(reconciliations) else None,
        "records": [row for row, _ in delivery],
        "pr_ci_records": [row for row, _ in pr_records],
        "evidence": health._rolling_test_evidence_cache(attempts),
    }
    health._validate_rolling_source_state(merged, config, now=now.isoformat())
    return merged
