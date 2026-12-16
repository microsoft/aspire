"""List a repository's GitHub workflows that run on push or on a schedule.

A person picks workflows from this list and adds them to the repository's source
configuration; nothing is added automatically. The list comes from the runs the
repository actually had, so path-filtered workflows appear only if they ran in the
window, and disabled workflows are marked.

Usage:
    python3 workflows.py [--config <lane configuration>] [--days 30] [--json]

The repository is the configuration's "repository" field (microsoft/aspire for
config.json). Push runs count only on the default branch and release/<major>.<minor>
branches, because pushes to topic branches are not delivery signals.
"""
import argparse
import datetime as dt
import json
import os
import subprocess
from concurrent.futures import ThreadPoolExecutor
import sys
from pathlib import Path

import ci_health as health
import sources

EVENTS = ("push", "schedule")


def _gh_json(path, runner, valid_page, *, validate_pages=None):
    def validate(pages):
        if not pages or any(not isinstance(page, dict) or not valid_page(page) for page in pages):
            raise ValueError("GitHub workflow listing response has invalid pages")
        if validate_pages is not None:
            validate_pages(pages)

    return health._run_collector_json(
        ["gh", "api", "--paginate", "--slurp", path], runner, expected_type=list, validate=validate)


def _delivery_branch(branch, default_branch):
    return branch == default_branch or health._is_versioned_release_branch(branch or "")


def tracked_workflows(config):
    """Workflow file -> lane ids already in the configuration, including PR CI."""
    tracked = {}
    for lane in list(config["lanes"]) + [config["pr_ci"]]:
        if lane.get("provider") == "github-actions":
            tracked.setdefault(lane["workflow"], []).append(lane["id"])
    return tracked


def summarize(workflows, runs, default_branch, tracked):
    """One row per workflow that ran on push or schedule.

    workflows: GitHub workflow objects ({"id", "name", "path", "state"}).
    runs: workflow run objects ({"workflow_id", "event", "head_branch", "created_at",
          "conclusion", "html_url"}), newest first as the API returns them.
    """
    by_id = {workflow["id"]: workflow for workflow in workflows}
    rows = {}
    for run in runs:
        if run.get("event") not in EVENTS:
            continue
        if run["event"] == "push" and not _delivery_branch(run.get("head_branch"), default_branch):
            continue
        workflow = by_id.get(run.get("workflow_id"))
        if workflow is None:
            continue
        file = workflow["path"].rsplit("/", 1)[-1]
        row = rows.setdefault(file, {
            "workflow": file, "name": workflow["name"], "state": workflow["state"],
            "events": {}, "branches": set(), "last_conclusion": run.get("conclusion"),
            "last_run": run.get("created_at"), "last_url": run.get("html_url"),
            "tracked": tracked.get(file, []),
        })
        row["events"][run["event"]] = row["events"].get(run["event"], 0) + 1
        row["branches"].add(run.get("head_branch"))
        # The API lists newest first, so the first run seen stays the latest.
    result = []
    for row in rows.values():
        row["branches"] = sorted(branch for branch in row["branches"] if branch)
        result.append(row)
    result.sort(key=lambda row: (bool(row["tracked"]), row["state"] != "active", row["workflow"]))
    return result


def _runs_for_day(repository, event, day, runner):
    """All runs of one event created on one UTC date.

    The runs API returns at most 1,000 runs for a filtered query, so one query for the
    whole window silently drops runs; a single day stays well under the cap. Each page
    reports the query's total: {"total_count": 412, "workflow_runs": [...]}.
    """
    def validate(pages):
        total = pages[0]["total_count"]
        runs = [run for page in pages for run in page["workflow_runs"]]
        if len(runs) != total:
            raise ValueError(f"{repository} {event} runs on {day}: listed {len(runs)} of {total}")
        # New runs can shift pagination while GitHub is listing an active day.
        # Matching counts alone do not detect a duplicate replacing a missing run.
        if (any(page["total_count"] != total for page in pages)
                or any(not isinstance(run, dict) or type(run.get("id")) is not int for run in runs)
                or len({run["id"] for run in runs}) != total):
            raise ValueError(f"{repository} {event} runs on {day}: inconsistent pages")

    pages = _gh_json(
        f"/repos/{repository}/actions/runs?event={event}&created={day}&per_page=100", runner,
        lambda page: isinstance(page.get("workflow_runs"), list) and type(page.get("total_count")) is int,
        validate_pages=validate)
    return [run for page in pages for run in page["workflow_runs"]]


def collect(repository, days, runner=subprocess.run, now=None):
    now = now or dt.datetime.now(dt.timezone.utc)
    today = now.date()
    dates = [(today - dt.timedelta(days=offset)).isoformat() for offset in range(days)]
    # --slurp wraps even a single object in a list: [{"default_branch": "main", ...}]
    default_branch = _gh_json(f"/repos/{repository}", runner,
                              lambda page: isinstance(page.get("default_branch"), str))[0]["default_branch"]
    workflows = [workflow for page in _gh_json(f"/repos/{repository}/actions/workflows?per_page=100", runner,
                                               lambda page: isinstance(page.get("workflows"), list))
                 for workflow in page["workflows"]]
    with ThreadPoolExecutor(max_workers=8) as pool:
        batches = pool.map(lambda job: _runs_for_day(repository, job[0], job[1], runner),
                           [(event, day) for event in EVENTS for day in dates])
        runs = [run for batch in batches for run in batch]
    runs.sort(key=lambda run: run.get("created_at") or "", reverse=True)
    return default_branch, workflows, runs


def _table(rows, repository, days):
    lines = [f"{repository}: workflows that ran on push (default or release branches) or schedule "
             f"in the last {days} days", "",
             "| Workflow | Name | Runs | Branches | Last result | Tracked as |",
             "| --- | --- | --- | --- | --- | --- |"]
    for row in rows:
        runs = ", ".join(f"{event} {count}" for event, count in sorted(row["events"].items()))
        state = "" if row["state"] == "active" else f" ({row['state']})"
        lines.append(f"| `{row['workflow']}`{state} | {row['name']} | {runs} | "
                     f"{', '.join(row['branches'])} | {row['last_conclusion'] or 'in progress'} | "
                     f"{', '.join(row['tracked']) or '—'} |")
    return "\n".join(lines)


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    parser.add_argument("--config", help="lane configuration; defaults to config.json (microsoft/aspire)")
    parser.add_argument("--days", type=int, default=30, help="how far back to look (default 30)")
    parser.add_argument("--json", action="store_true", help="print JSON instead of a table")
    args = parser.parse_args(argv)
    # Data and links are github.com; an inherited GH_HOST would point `gh api` elsewhere.
    os.environ["GH_HOST"] = "github.com"
    config_path = Path(args.config).resolve() if args.config else health.rolling_prompt_path()
    config = sources.compile_config(sources.load_config(config_path))
    repository = health.repository_of(config)
    default_branch, workflows, runs = collect(repository, args.days)
    rows = summarize(workflows, runs, default_branch, tracked_workflows(config))
    print(json.dumps(rows, indent=2) if args.json else _table(rows, repository, args.days))
    return 0


if __name__ == "__main__":
    sys.exit(main())
