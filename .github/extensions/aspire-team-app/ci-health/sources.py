"""Resolve source definitions into concrete, non-overlapping run populations.

A source names a GitHub workflow or Azure DevOps pipeline. A lane pairs it
with a specific branch. Keep discovery separate from compilation so a newly
discovered release branch adds a lane without changing the others' identities.
"""

import hashlib
import json
import re
import subprocess
from pathlib import Path

import ci_health as health


RELEASE_SELECTOR = "release/*"
GITHUB = "github-actions"
AZURE = "azure-devops"
SOURCE_FIELDS = {"id", "label", "provider", "branches", "critical", "diagnostics_branches"}
PROVIDER_FIELDS = {
    GITHUB: {"workflow", "event"},
    AZURE: {"organization", "project", "definition_id", "definition_name", "eligible_reasons"},
}


def is_sources_config(config):
    return isinstance(config, dict) and ("schema_version" in config or "sources" in config)


def _fields(value, allowed, context):
    if not isinstance(value, dict):
        raise ValueError(f"{context} must be an object")
    unknown = value.keys() - allowed
    if unknown:
        raise ValueError(f"{context} has unsupported fields: {', '.join(sorted(unknown))}")


def _text(value):
    return isinstance(value, str) and bool(value.strip())


def _matches(pattern, value):
    return isinstance(value, str) and re.fullmatch(pattern, value) is not None


def _branch(value):
    # A literal is a bare Git branch, not a ref, revision expression or glob.
    return (_matches(r"[^\s~^:?*\[\\\x00-\x1f\x7f]+", value)
            and not value.startswith(("refs/", "-", "/")) and not value.endswith(".")
            and ".." not in value and "@{" not in value and value != "@"
            and all(part and not part.startswith(".") and not part.endswith(".lock")
                    for part in value.split("/")))


def _strings(values, predicate):
    return (isinstance(values, list) and all(predicate(value) for value in values)
            and len(set(values)) == len(values))


def _workflow(value):
    return _matches(r"[\w.-]+\.ya?ml", value)


def _lane_id(source_id, branch):
    if branch == "main":
        return f"{source_id}-main"
    kind = "release" if health._is_versioned_release_branch(branch) else "branch"
    return f"{source_id}-{kind}-{hashlib.sha256(branch.encode()).hexdigest()[:12]}"


def _lane(source, branch, roles):
    source_id, provider = source["id"], source["provider"]
    ref = (source_id, branch)
    return {
        "id": _lane_id(*ref),
        "provider": provider,
        **{key: source[key] for key in PROVIDER_FIELDS[provider]},
        "branch": f"refs/heads/{branch}" if provider == AZURE else branch,
        "label": f"{source['label']} — {branch}",
        "primary": ref == roles["primary_lane"],
        "diagnostics": ref == roles["diagnostics_lane"] or branch in source.get("diagnostics_branches", []),
        "critical": source.get("critical", False),
    }


def validate_populations(lanes):
    populations = {}
    for lane in lanes:
        provider = lane["provider"]
        branch = lane.get("branch")
        if provider == GITHUB:
            key = (provider, lane["workflow"], lane["event"], branch)
            reasons = {None}
        else:
            key = (provider, lane["organization"].casefold(), lane["project"].casefold(),
                   int(lane["definition_id"]), branch)
            reasons = set(lane.get("eligible_reasons") or health._AZDO_CI_REASONS)
        owners = populations.setdefault(key, {})
        shared = reasons.intersection(owners)
        if shared:
            reason = min(shared)
            raise ValueError(f"overlapping CI populations: {owners[reason]} and {lane['id']} "
                             f"both track {key}{f' ({reason})' if reason else ''}")
        owners.update(dict.fromkeys(reasons, lane["id"]))


def compile_config(config, discovered=None):
    """Compile literal branches first, followed by branches discovered for each source."""
    if not isinstance(config, dict):
        raise ValueError("CI configuration must be an object")
    if not is_sources_config(config):
        return health.validate_rolling_config(config)
    _fields(config, {"schema_version", "repository", "primary_lane", "diagnostics_lane",
                     "pr_ci", "sources", "history_retention_days", "health_thresholds"}, "CI configuration")
    if type(config.get("schema_version")) is not int or config["schema_version"] != 1:
        raise ValueError("CI configuration schema_version must be 1")
    if not _text(config.get("repository")):
        raise ValueError("CI configuration requires a repository (owner/name)")
    repository = health.repository_of(config)
    pr = config.get("pr_ci")
    _fields(pr, {"workflow", "skip_success_under_minutes"}, "pr_ci")
    if not _workflow(pr.get("workflow")):
        raise ValueError("pr_ci.workflow must be a workflow filename")
    if "skip_success_under_minutes" in pr:
        minutes = pr["skip_success_under_minutes"]
        if type(minutes) not in (int, float) or not 0 < minutes < float("inf"):
            raise ValueError("pr_ci.skip_success_under_minutes must be positive and finite")
    retention = config.get("history_retention_days", 90)
    if type(retention) is not int or retention < 1:
        raise ValueError("history_retention_days must be a positive integer")
    thresholds = config.get("health_thresholds", health.ROLLING_DEFAULT_CONFIG["health_thresholds"])
    _fields(thresholds, {"green", "orange"}, "health_thresholds")
    if any(type(thresholds.get(key)) not in (int, float) for key in ("green", "orange")):
        raise ValueError("health_thresholds requires numeric green and orange values")

    sources = config.get("sources")
    if not isinstance(sources, list) or not sources:
        raise ValueError("CI configuration requires a non-empty sources array")
    by_id = {}
    for source in sources:
        _fields(source, SOURCE_FIELDS | set().union(*PROVIDER_FIELDS.values()), "source")
        source_id, provider = source.get("id"), source.get("provider")
        if not _matches(r"[a-z0-9]+(?:-[a-z0-9]+)*", source_id):
            raise ValueError("source id must use lowercase letters, digits and hyphens")
        if source_id in by_id:
            raise ValueError(f"duplicate source id: {source_id}")
        if not isinstance(provider, str) or provider not in PROVIDER_FIELDS:
            raise ValueError(f"{source_id}: unsupported provider")
        allowed = SOURCE_FIELDS | PROVIDER_FIELDS[provider]
        if provider == AZURE:
            allowed -= {"diagnostics_branches"}
        _fields(source, allowed, source_id)
        branches = source.get("branches")
        if not _text(source.get("label")) or type(source.get("critical", False)) is not bool:
            raise ValueError(f"{source_id}: label must be text and critical must be boolean")
        if not _strings(branches, lambda branch: branch == RELEASE_SELECTOR or _branch(branch)) or not branches:
            raise ValueError(f"{source_id}: branches must be unique bare branch names or {RELEASE_SELECTOR}")
        if not _strings(source.get("diagnostics_branches", []),
                        lambda branch: _branch(branch) and branch in branches):
            raise ValueError(f"{source_id}: diagnostics_branches must be declared literal branches")
        if provider == GITHUB:
            if (not _workflow(source.get("workflow")) or not _matches(r"[a-z_]+", source.get("event"))
                    or source["event"] == "pull_request"):
                raise ValueError(f"{source_id}: requires a workflow filename and a non-PR event")
        elif (not _matches(r"[A-Za-z0-9][A-Za-z0-9-]*", source.get("organization"))
              or not _text(source.get("project")) or source["project"] in (".", "..")
              or not _text(source.get("definition_name"))
              or type(source.get("definition_id")) is not int or source["definition_id"] <= 0
              or not _strings(source.get("eligible_reasons"), lambda value: _matches(r"[A-Za-z]+", value))
              or not source["eligible_reasons"]):
            raise ValueError(f"{source_id}: requires organization, project, definition_id, definition_name "
                             "and non-empty eligible_reasons")
        by_id[source_id] = source

    roles = {}
    for role in ("primary_lane", "diagnostics_lane"):
        ref = config.get(role)
        _fields(ref, {"source", "branch"}, role)
        source_id, branch = ref.get("source"), ref.get("branch")
        source = by_id.get(source_id) if isinstance(source_id, str) else None
        if not source or not _branch(branch) or branch not in source["branches"]:
            raise ValueError(f"{role} must reference a declared literal branch")
        if role == "diagnostics_lane" and source["provider"] != GITHUB:
            raise ValueError(f"{role} must reference a GitHub workflow")
        roles[role] = (source_id, branch)

    discovered = discovered or {}
    for source_id, branches in discovered.items():
        source = by_id.get(source_id)
        if (source is None or RELEASE_SELECTOR not in source["branches"]
                or not _strings(branches, lambda branch: isinstance(branch, str)
                                and health._is_versioned_release_branch(branch))):
            raise ValueError(f"{source_id}: invalid discovered release branch population")
    # Keep delivery lanes in source order, including when a discovered release
    # becomes pinned or an inactive pinned release resumes activity.
    lanes = [_lane(source, branch, roles) for source in sources for branch in source["branches"]
             if branch != RELEASE_SELECTOR and not health._is_versioned_release_branch(branch)]
    for source in sources:
        pinned = {branch for branch in source["branches"] if health._is_versioned_release_branch(branch)}
        branches = pinned.union(discovered.get(source["id"], ()))
        lanes.extend(_lane(source, branch, roles) for branch in sorted(branches))

    pr_lane = {"id": "github-pr-ci", "provider": GITHUB, "event": "pull_request",
               "label": "PR CI", "attempt_one_population": True, **pr}
    ids = [lane["id"] for lane in (*lanes, pr_lane)]
    if len(set(ids)) != len(ids):
        raise ValueError("generated CI lane IDs collide")
    validate_populations(lanes)
    return health.validate_rolling_config({
        **({"repository": repository} if repository != health.DEFAULT_GITHUB_REPOSITORY else {}),
        "rolling_window_days": 7, "graph_history_days": 21, "history_retention_days": retention,
        "health_thresholds": thresholds,
        **{role: _lane_id(*ref) for role, ref in roles.items()},
        "pr_ci": pr_lane, "lanes": lanes,
    })


def load_config(path):
    path = Path(path)
    if path.suffix != ".json":
        return health.load_rolling_config_from_prompt(path)
    return json.loads(path.read_text(encoding="utf-8"))


def discover(config, now, directory, *, command_runner=subprocess.run, record_provider_attempts=None):
    """Discover releases independently for each workflow/event or pipeline."""
    directory = Path(directory)
    dates = health._rolling_dates(now, health._rolling_source_retention_days(compile_config(config)))
    coverage = {"status": "complete", "start": dates[0], "through": now, GITHUB: [], AZURE: []}
    discovered = {}
    for source in config["sources"]:
        if RELEASE_SELECTOR not in source["branches"]:
            continue
        source_dir = directory / source["id"]
        source_dir.mkdir(parents=True, exist_ok=True)
        checkpoint = health.RollingCollectionCheckpoint(source_dir, {
            "now": now, "source": source, "repository": config["repository"],
            "purpose": "release-source-discovery", "bundle_identity": health.rolling_bundle_source(),
        })

        def runner(command, **kwargs):
            return command_runner(command, **kwargs)

        runner.checkpoint = checkpoint
        runner.collection_now = now
        runner.record_provider_attempts = record_provider_attempts
        provider = source["provider"]
        try:
            if provider == GITHUB:
                runs = health._discover_github_runs({**source, "branch": None}, dates, source_dir, runner)
                branches = {run["head_branch"] for run in runs
                            if health._is_versioned_release_branch(run.get("head_branch"))
                            and health._parse(run["created_at"]) <= health._parse(now)}
            else:
                builds = health._discover_azdo_builds(source, dates, source_dir, runner)
                branches = {build["sourceBranch"].removeprefix("refs/heads/") for build in builds
                            if isinstance(build.get("sourceBranch"), str)
                            and build["sourceBranch"].startswith("refs/heads/")
                            and health._is_versioned_release_branch(build["sourceBranch"].removeprefix("refs/heads/"))
                            and build.get("reason") in source["eligible_reasons"]
                            and health._parse(build["queueTime"]) <= health._parse(now)}
        except Exception as error:
            message = f"release coverage unavailable for {source['id']}: {error}"
            try:
                health._write_json_atomic(directory / "coverage.json", {
                    "status": "unavailable", "start": dates[0], "through": now, "source": source["id"],
                })
            except OSError as receipt_error:
                message += f" (could not write coverage receipt: {receipt_error})"
            raise ValueError(message) from error
        discovered[source["id"]] = sorted(branches)
        coverage[provider] = sorted(set(coverage[provider]) | branches)
    return discovered, coverage
