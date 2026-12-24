"""Collect and render a repository's CI health report for the Aspire Team App.

This is the local, preparation-only entry point. It never publishes: it discovers
release branches, collects GitHub Actions with the canvas's active account tokens
and Azure DevOps runs with the Azure CLI credentials, renders the report, and writes the lane statuses the
canvas shows. Collection state is cached between runs, so most runs only refresh
recent dates. The cache is shared by all lanes of a repository: adding, removing or
changing a lane collects full history for that lane only.

Usage:
    python3 run.py --out <new empty directory> [--config <lane configuration>]

The lane configuration defaults to config.json (microsoft/aspire). Other repositories
use their own file under repos/, whose "repository" field names the GitHub repository.

The last stdout line is a JSON summary:
    {"ok": true, "audit": "<out>", "repository": "microsoft/aspire",
     "summary": "<out>/run-summary.json", "seconds": 87.2}
"""
import argparse
import datetime as dt
import hashlib
import json
import os
import re
import shutil
import subprocess
import sys
import time
import traceback
from pathlib import Path

import ci_health as health
from github_api import GitHubClient
import published_seed
import rolling_pages as pages
import sources
from shared_json_store import SharedJsonStore, StoreConflict, StoreIncompatible

DATASET = "aspire-team-ci-health"
# Collections written by the standalone Rolling CI Health workflow use the same
# collector and state format; a compatible one can seed the first microsoft/aspire run.
LEGACY_DATASET = "rolling-ci-health"
SCAN_LIMIT = 20
KEEP_RUNS = 5
# Seven days lets an inactive repo keep its recent state without storing every
# cache identity indefinitely. Cleanup never removes this run's active identity.
STALE_CACHE_SECONDS = 7 * 24 * 60 * 60


class ProviderAuthenticationError(RuntimeError):
    def __init__(self, code, message):
        super().__init__(message)
        self.code = code


def _collector_runner(repository):
    try:
        tokens = json.loads(os.environ.get("ASPIRE_TEAM_CI_GITHUB_TOKENS", "[]"))
    except ValueError as error:
        raise ValueError("Invalid canvas GitHub credentials.") from error
    if not isinstance(tokens, list):
        raise ValueError("Invalid canvas GitHub credentials.")
    github = GitHubClient(repository, tokens)
    try:
        azure_command = json.loads(os.environ.get("ASPIRE_TEAM_CI_AZURE_COMMAND", '["az"]'))
    except ValueError as error:
        raise ValueError("Invalid Azure CLI command.") from error
    if not isinstance(azure_command, list) or not azure_command or any(
            not isinstance(part, str) or not part for part in azure_command):
        raise ValueError("Invalid Azure CLI command.")
    azure_env = dict(os.environ)
    for name in list(azure_env):
        if (name.upper() in {"ASPIRE_TEAM_CI_GITHUB_TOKENS", "GH_TOKEN", "GITHUB_TOKEN",
                             "GH_ENTERPRISE_TOKEN", "GITHUB_ENTERPRISE_TOKEN", "GH_HOST",
                             "COPILOT_AGENT_SESSION_ID", "ASPIRE_TEAM_CI_AZURE_COMMAND"}
                or name.upper().startswith("COPILOT_GH_ACCOUNT_")):
            del azure_env[name]
    azure_env["AZURE_EXTENSION_USE_DYNAMIC_INSTALL"] = "no"

    def invoke(command, **kwargs):
        if command[:2] == ["gh", "api"]:
            result = github.run(command, **kwargs)
        elif command[:3] == ["az", "devops", "invoke"]:
            try:
                result = subprocess.run([*azure_command, *command[1:]], env=azure_env, **kwargs)
            except FileNotFoundError:
                raise RuntimeError("Azure CLI is not installed or is not available on PATH.") from None
        else:
            raise ValueError("Unsupported CI collection command.")
        # Provider output can echo arbitrary input; do not persist a selected credential
        # in raw collection checkpoints or retry diagnostics.
        for field in ("stdout", "stderr"):
            value = getattr(result, field, None)
            if isinstance(value, str):
                setattr(result, field, health._redact_credentials(value))
        if command[0] == "gh" and result.returncode and "GitHub API HTTP 401" in (result.stderr or ""):
            raise ProviderAuthenticationError(
                "github_auth_required",
                "GitHub token is required or invalid. Enable an account that watches this repository in Accounts.")
        if command[0] == "az" and result.returncode:
            detail = f"{result.stderr or ''}\n{result.stdout or ''}"
            if re.search(r"az login|not logged|authentication|TF400813|\b401\b", detail, re.IGNORECASE):
                raise ProviderAuthenticationError(
                    "azdo_auth_required",
                    "Azure DevOps authentication is required. Run az login or set AZURE_DEVOPS_EXT_PAT.")
            elif re.search(r"access denied|forbidden|TF401019|VS403|\b403\b", detail, re.IGNORECASE):
                result.stderr = "The current Azure DevOps credential cannot access this pipeline."
        return result

    return invoke


def _check_provider_access(config, runner, now):
    # Cached buckets can otherwise make a run appear successful without ever
    # contacting a provider whose credential has since disappeared.
    repository = health.repository_of(config)
    try:
        health._run_collector_json(
            ["gh", "api", f"/repos/{repository}/actions/runs?per_page=1"], runner, expected_type=dict)
    except RuntimeError as error:
        detail = str(error)
        if re.search(r"GitHub API HTTP (?:403|404)\b", detail) and "rate limit" not in detail.lower():
            raise ProviderAuthenticationError(
                "github_access_denied",
                "GitHub token cannot read this repository's Actions runs. Check repository and Actions permissions in Accounts.") from error
        raise
    today = now.date()
    checked = set()
    for lane in config["lanes"]:
        if lane["provider"] != "azure-devops":
            continue
        key = (lane["organization"], lane["project"], lane["definition_id"])
        if key in checked:
            continue
        checked.add(key)
        command = health._azdo_builds_command(
            lane, today.isoformat(), (today + dt.timedelta(days=1)).isoformat())
        command[command.index("$top=1000")] = "$top=1"
        health._run_collector_json(command, runner, expected_type=dict)


def _now():
    return dt.datetime.now(dt.timezone.utc).replace(microsecond=0)


def _iso(value):
    return value.isoformat().replace("+00:00", "Z")


def _write_json(path, value):
    path.write_text(json.dumps(value, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")


def _dataset(repository):
    """One cached collection per repository. microsoft/aspire keeps the original name so
    its existing cache stays usable; others get owner and name appended, for example
    "aspire-team-ci-health--dotnet--aspire-samples"."""
    if repository == health.DEFAULT_GITHUB_REPOSITORY:
        return DATASET
    owner, name = repository.split("/", 1)
    return f"{DATASET}--{owner}--{name}"


def _shared_config(config):
    """Identify reusable observations, not how the report presents them."""
    # Lanes are compared individually by the collector. The primary lane
    # selects the headline; unlike the diagnostics lane it doesn't decide
    # which evidence to gather.
    shared = {key: value for key, value in config.items()
              if key not in {"lanes", "health_thresholds", "primary_lane"}}
    if isinstance(shared.get("pr_ci"), dict):
        # The duration heuristic classifies retained records, not provider inputs.
        shared["pr_ci"] = {key: value for key, value in shared["pr_ci"].items()
                           if key not in {"label", "skip_success_under_minutes"}}
    return shared


def _identity(config):
    return {
        "config": _shared_config(config),
        "source_schema": health.ROLLING_SOURCE_STATE_SCHEMA_VERSION,
        "parser": health.ROLLING_EVIDENCE_PARSER_VERSION,
        "selection_policy": health.ROLLING_ARTIFACT_SELECTION_POLICY_VERSION,
        "evidence_schema": health.ROLLING_TEST_EVIDENCE_CACHE_SCHEMA_VERSION,
    }


def _usable(payload, config, now):
    """Whether a cached collection is complete and was collected with the same
    non-lane configuration. Its lanes may differ from the current ones."""
    try:
        if not isinstance(payload, dict) or set(payload) != {"now", "state", "public"}:
            return False
        collected_at = health._parse(payload["now"])
        data, state = payload["public"], payload["state"]
        if collected_at is None or collected_at > now:
            return False
        if (not isinstance(data.get("config"), dict)
                or _shared_config(data["config"]) != _shared_config(config)
                or data.get("collection", {}).get("complete") is not True
                or health._rolling_shared_identity(state.get("identity"))
                != health._rolling_shared_identity(health._rolling_source_state_identity(config))):
            return False
        health._validate_rolling_source_state(state, config, now=payload["now"])
        return True
    except (AttributeError, KeyError, TypeError, ValueError):
        return False


def _scan_seed(store, dataset, config, now):
    """The newest usable snapshot in a dataset directory, for example one written before
    the cache identity stopped including lanes, or by the standalone workflow."""
    directory = store.root / dataset
    if not directory.is_dir():
        return None
    snapshots = sorted(directory.glob("*.json"), key=lambda path: path.stat().st_mtime, reverse=True)
    for path in snapshots[:SCAN_LIMIT]:
        try:
            envelope = store.read_snapshot(dataset, path)
        except (OSError, ValueError, StoreIncompatible) as exc:
            print(f"Skipping unreadable CI cache snapshot: {exc}", file=sys.stderr)
            continue
        payload = envelope["payload"] if envelope is not None else None
        if _usable(payload, config, now):
            return payload, str(path)
    return None


def _seed(store, config, now):
    """Return (payload, digest, source): our snapshot, else another compatible snapshot
    of this repository, else a legacy one, else a cold start."""
    dataset = _dataset(health.repository_of(config))
    try:
        envelope = store.read(dataset, _identity(config))
    except StoreIncompatible:
        envelope = None
    if envelope is not None and _usable(envelope["payload"], config, now):
        return envelope["payload"], envelope["sha256"], "canvas_cache"
    expected = envelope["sha256"] if envelope is not None else None
    candidates = [(dataset, "canvas_cache")]
    if dataset == DATASET:
        candidates.append((LEGACY_DATASET, "rolling_ci_health_cache"))
    for candidate, label in candidates:
        found = _scan_seed(store, candidate, config, now)
        if found is not None:
            return found[0], expected, label + ":" + found[1]
    return None, expected, "cold"


def _gates(public, html):
    dates = public["covered_dates"]
    retention = len(public["current_dates"]) + len(public["prior_dates"])
    checks = {
        "collection_complete": public.get("collection", {}).get("complete", True) is not False,
        "date_coverage": len(dates) >= retention and public["pr_covered_dates"] == dates,
        "html_report": "<html" in html and 'data-ci-view="overview"' in html,
    }
    return {"passed": all(checks.values()),
            "checks": {name: "passed" if ok else "failed" for name, ok in checks.items()}}


def _prune(out, keep):
    # Only canvas-owned reports have UTC timestamp names such as
    # 20261214T183430Z-team-canvas. A standalone --out doesn't own its siblings.
    canvas_run = re.compile(r"[0-9]{8}T[0-9]{6}Z-team-canvas")
    if not canvas_run.fullmatch(out.name):
        return
    previous = sorted((path for path in out.parent.iterdir()
                       if path != out and not path.is_symlink()
                       and path.is_dir() and canvas_run.fullmatch(path.name)),
                      reverse=True)
    for path in previous[keep - 1:]:
        shutil.rmtree(path)


def _published_state(local, config, now):
    if health.repository_of(config) != health.DEFAULT_GITHUB_REPOSITORY:
        return None, None, None
    try:
        repository, branch = published_seed.location()
        seed = published_seed.get(config, now, repository=repository, branch=branch, reuse_compatible=True)
        merged = published_seed.merge(local, seed, config, now)
        metadata = {"kind": "published_seed", "cutoff": _iso(seed[0]),
                    "repository": repository, "branch": branch} if merged is not None else None
        return merged, metadata, None
    except published_seed.UNAVAILABLE as exc:
        warning = f"Published CI seed unavailable; using local collection state: {health._collector_redact(str(exc))[:256]}"
        print(warning, file=sys.stderr)
        return None, None, warning


def _cleanup(out, store, dataset, identity):
    work = out / "work"
    current = store.path(dataset, identity)
    stale_before = time.time() - STALE_CACHE_SECONDS
    stale = {}
    for path in current.parent.glob("*.json"):
        if path == current or not re.fullmatch(r"[0-9a-f]{64}\.json", path.name) or not path.is_file():
            continue
        try:
            snapshot = path.stat()
        except FileNotFoundError:
            continue
        if snapshot.st_mtime < stale_before and not path.with_suffix(".lock").exists():
            stale[path] = snapshot

    def size():
        total = 0
        for path in (*out.rglob("*"), *stale):
            try:
                if path.is_file():
                    total += path.stat().st_size
            except FileNotFoundError:
                # Another collection can already have removed a stale snapshot.
                continue
        return total

    before = size()
    # _scan_seed reads shared cache envelopes, not run directories. The canvas
    # reads only the summary and rendered files.
    keep = {"index.html", "lanes", "pages-health.json"}
    for path in [*work.iterdir(), *stale]:
        if path.parent == work and path.name in keep:
            continue
        try:
            if path in stale:
                # Check and delete under the same lock as writers; keep the
                # legacy marker check for snapshots owned by older collectors.
                with store.lock_writes(path.parent):
                    if not path.with_suffix(".lock").exists() and path.stat() == stale[path]:
                        path.unlink()
            elif path.is_dir() and not path.is_symlink():
                shutil.rmtree(path)
            else:
                path.unlink(missing_ok=True)
        except FileNotFoundError:
            continue
        except (OSError, StoreConflict) as exc:
            print(f"Could not prune CI health data at {path}: {exc}", file=sys.stderr)
    return {"before_bytes": before, "after_bytes": size()}


def run(out, config_path=None):
    started = time.monotonic()
    config_path = Path(config_path).resolve() if config_path else health.rolling_prompt_path()
    out = Path(out).resolve()
    if out.exists() and any(out.iterdir()):
        raise ValueError(f"output directory must be new or empty: {out}")
    work = out / "work"
    work.mkdir(parents=True, exist_ok=True)
    now = _now()
    now_text = _iso(now)
    raw_config = sources.load_config(config_path)
    base = sources.compile_config(raw_config)
    repository = health.configure_repository(base)
    command_runner = _collector_runner(repository)
    _check_provider_access(base, command_runner, now)
    release_dir = work / "release-discovery"
    if sources.is_sources_config(raw_config):
        discovered, discovery = sources.discover(
            raw_config, now_text, release_dir, command_runner=command_runner,
            record_provider_attempts=health._provider_retry_recorder(work),
        )
        config = sources.compile_config(raw_config, discovered)
    else:
        discovery = health.discover_rolling_releases(base, now_text, release_dir, command_runner=command_runner)
        config = health.resolve_rolling_config(base, discovery, now_text)
        sources.validate_populations(config["lanes"])

    store = SharedJsonStore()
    seed, expected_digest, seed_source = _seed(store, config, now)
    # Keep the local digest for the final write so another canvas instance's
    # newer collection is not overwritten by observations from the shared seed.
    merged, seed_metadata, seed_warning = _published_state(seed, config, now)
    if seed_metadata is None:
        seed_metadata = {"kind": "local_cache" if seed is not None else "none"}
    state_path = work / "rolling-source-state.json"
    previous_path = None
    if merged is not None:
        seed_source = "published_github_seed" + ("+" + seed_source if seed is not None else "")
        health.write_rolling_source_state(state_path, merged)
    elif seed is not None:
        health.write_rolling_source_state(state_path, seed["state"])
        previous_path = work / "previous-public.json"
        _write_json(previous_path, seed["public"])

    health.collect_rolling_report(
        config_path, work, now_text, None,
        "rolling-health.png", "rolling-health-public.json",
        previous_data_path=previous_path, source_state_path=state_path,
        source_mode="local", source_seed=seed_source, resolved_config=config, command_runner=command_runner,
    )
    data = json.loads((work / "rolling-health-public.json").read_bytes())
    state = health.load_rolling_source_state(state_path)

    public = pages.build_report(data, state, rendered_at=_iso(_now()))
    public["release_coverage"] = discovery
    public["data_path"] = "pages-health.json"
    public["lanes"] = pages.lane_statuses(public)
    html = pages.render_html(public)
    (work / "pages-health.json").write_bytes(health._rolling_json_bytes(public))
    (work / "index.html").write_text(html, encoding="utf-8")
    # The canvas shows each lane's card under its own lane table.
    (work / "lanes").mkdir(exist_ok=True)
    for lane in public["lanes"]:
        (work / "lanes" / f'{lane["id"]}.html').write_text(
            pages.render_lane_html(public, lane["id"]), encoding="utf-8")

    gates = _gates(public, html)
    summary = {
        "schema": 1,
        "repository": repository,
        "publication": "local only",
        "gates": gates,
        "report_sha256": hashlib.sha256((work / "index.html").read_bytes()).hexdigest(),
        "seed": seed_metadata,
        "mode": data["collection"]["mode"],
        "refresh_selection": data["collection"]["refresh_selection"],
        "provider_commands": data["collection"]["provider_commands"],
        "coverage": {"delivery_dates": len(public["covered_dates"]),
                     "pr_dates": len(public["pr_covered_dates"])},
        "release_discovery": discovery,
        "numbers": {"headline": public["headline"], "lanes": public["lanes"]},
        "artifacts": {"index.html": str(work / "index.html"),
                      "lanes": str(work / "lanes"),
                      "pages-health.json": str(work / "pages-health.json")},
    }
    if seed_warning is not None:
        summary["seed_warning"] = seed_warning
    if not gates["passed"]:
        _write_json(out / "run-summary.json", summary)
        raise ValueError("report gates failed: " + ", ".join(
            name for name, result in gates["checks"].items() if result != "passed"))
    dataset, identity = _dataset(repository), _identity(config)
    store.write(dataset, identity, {"now": now_text, "state": state, "public": data},
                expected_digest=expected_digest)
    summary["cleanup"] = _cleanup(out, store, dataset, identity)
    _write_json(out / "run-summary.json", summary)
    _prune(out, KEEP_RUNS)
    return {"ok": True, "audit": str(out), "repository": repository, "summary": str(out / "run-summary.json"),
            "seed": seed_source, "cleanup": summary["cleanup"],
            "seconds": round(time.monotonic() - started, 1)}


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    parser.add_argument("--out", required=True, help="new or empty directory for this run")
    parser.add_argument("--config", help="repository source configuration; defaults to config.json (microsoft/aspire)")
    args = parser.parse_args(argv)
    try:
        result = run(args.out, args.config)
    except ProviderAuthenticationError as exc:
        print(health._collector_redact(str(exc)), file=sys.stderr)
        print(json.dumps({"ok": False, "code": exc.code, "error": health._collector_redact(str(exc))}))
        return 1
    except Exception as exc:  # The canvas reads the last line; keep failures structured.
        print(health._collector_redact(traceback.format_exc()), file=sys.stderr)
        print(json.dumps({"ok": False, "error": health._collector_redact(f"{type(exc).__name__}: {exc}")}))
        return 1
    print(json.dumps(result))
    return 0


if __name__ == "__main__":
    sys.exit(main())
