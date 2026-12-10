"""Deterministic setup, validation, and completion gates for the hosted skill."""

import argparse
from datetime import datetime, timedelta, timezone
import json
import os
from pathlib import Path
import re
import subprocess

import cache


SOURCE = "https://github.com/microsoft/aspire.git"
ISSUE_COUNT_QUERY = (
    "query($query: String!) { search(query: $query, type: ISSUE, first: 1) { issueCount } }"
)


def closed_issue_query(mode, now):
    if now.utcoffset() != timedelta(0) or now.microsecond:
        raise ValueError("Closed-issue search requires a whole-second UTC cutoff")
    start = now.replace(hour=0, minute=0, second=0)
    if mode == "weekly":
        start -= timedelta(days=7)
    if start == now:
        return None
    # GitHub search ranges include both endpoints. For [00:00:00Z, 02:03:19Z),
    # use closed:00:00:00Z..02:03:18Z, not repeated closed: qualifiers.
    # https://docs.github.com/en/search-github/getting-started-with-searching-on-github/understanding-the-search-syntax#query-for-dates
    end = now - timedelta(seconds=1)
    return (
        "repo:microsoft/aspire is:issue is:closed "
        f"closed:{start.strftime('%Y-%m-%dT%H:%M:%SZ')}..{end.strftime('%Y-%m-%dT%H:%M:%SZ')}"
    )


def capture_closed_issues(mode, now):
    query = closed_issue_query(mode, now)
    if query is None:
        return {"query": None, "count": 0, "source": "empty UTC window"}
    try:
        result = subprocess.run(
            ["gh", "api", "graphql", "--input", "-"],
            input=json.dumps({"query": ISSUE_COUNT_QUERY, "variables": {"query": query}}),
            check=True, text=True, capture_output=True, timeout=60,
            env={**os.environ, "GH_PAGER": "cat"},
        )
    except subprocess.CalledProcessError as error:
        raise RuntimeError(f"Closed-issue aggregate query failed: {error.stderr.strip()}") from error
    except subprocess.TimeoutExpired as error:
        raise RuntimeError("Closed-issue aggregate query timed out after 60 seconds") from error
    try:
        payload = json.loads(result.stdout)
        if payload.get("errors"):
            raise ValueError("GraphQL returned errors")
        count = payload["data"]["search"]["issueCount"]
        if type(count) is not int or count < 0:
            raise ValueError("issueCount must be a nonnegative integer")
    except (ValueError, KeyError, TypeError, AttributeError) as error:
        raise ValueError(f"Invalid closed-issue aggregate response: {error}") from error
    return {"query": query, "count": count, "source": "GitHub GraphQL search.issueCount"}


def validate_report(text, context, mode, now):
    aggregate = context.get("closed_issues")
    query = closed_issue_query(mode, now)
    source = "empty UTC window" if query is None else "GitHub GraphQL search.issueCount"
    if (
        not isinstance(aggregate, dict)
        or aggregate.get("query") != query
        or aggregate.get("source") != source
        or type(aggregate.get("count")) is not int
        or aggregate["count"] < 0
        or (query is None and aggregate["count"] != 0)
    ):
        raise ValueError("Invalid or missing captured closed-issue aggregate")
    # The report uses a two-column Markdown table: | Metric | Result |.
    # Do not let an accessible-detail subtotal such as **123** observed (partial)
    # replace the body-free search aggregate when issue payloads are withheld.
    cells = []
    for line in text.splitlines():
        row = line.strip().split("|")
        if len(row) == 4 and row[1].strip().strip("*") == "✅ Currently closed issues — GitHub search":
            cells.append(row[2].strip())
    metric = re.fullmatch(r"\*\*(\d+|\d{1,3}(?:,\d{3})+)\*\*", cells[0]) if len(cells) == 1 else None
    if metric is None or int(metric[1].replace(",", "")) != aggregate["count"]:
        raise ValueError(
            "Report closed-issue metric must match captured search aggregate "
            f"**{aggregate['count']}** without a partial-detail qualifier"
        )
    if re.search(
        r"Self-reported assessment,\s*not an independent review\.\s*Assessed revision:",
        text, re.IGNORECASE,
    ):
        raise ValueError("Report contains copied PR assessment boilerplate; summarize the substantive change")


def report_name(mode, now):
    return ("weekly_" if mode == "weekly" else "") + now.date().isoformat() + ".md"


def configure_git_auth():
    # gh supplies credentials without storing a token in a URL or Git config.
    os.environ.update({
        "GIT_CONFIG_COUNT": "2",
        "GIT_CONFIG_KEY_0": "credential.helper",
        "GIT_CONFIG_VALUE_0": "",
        "GIT_CONFIG_KEY_1": "credential.helper",
        "GIT_CONFIG_VALUE_1": "!gh auth git-credential",
    })


def prepare(run_dir, mode):
    if run_dir.exists() and any(run_dir.iterdir()):
        raise ValueError("Preparation requires a new run directory")
    run_dir.mkdir(parents=True, exist_ok=True)
    state = run_dir / "state"
    state.mkdir()
    (run_dir / "diagnostics").mkdir()
    now = datetime.now(timezone.utc).replace(microsecond=0)
    repository = os.environ["GITHUB_REPOSITORY"]
    if not re.fullmatch(r"[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+", repository):
        raise ValueError("Invalid workflow repository")
    remote = f"https://github.com/{repository}.git"
    revision = cache.restore(state, remote, now)
    report = state / report_name(mode, now)
    # A previous run's report must not satisfy this run's completion gate.
    report.unlink(missing_ok=True)
    source = run_dir / "source"
    cache.git("clone", "--filter=blob:none", "--sparse", "--single-branch",
              "--branch", "main", SOURCE, str(source))
    tip = cache.git("rev-parse", "origin/main", cwd=source).stdout.strip()
    closed_issues = capture_closed_issues(mode, now)
    context = {
        "version": 1, "mode": mode, "run_now": now.isoformat(),
        "source_tip": tip, "source_dir": str(source), "state_dir": str(state),
        "report_name": report.name, "restored_revision": revision,
        "closed_issues": closed_issues,
    }
    (run_dir / "context.json").write_text(json.dumps(context, indent=2) + "\n")
    env = {
        "DIGEST_MODE": mode, "RUN_NOW": now.isoformat(),
        "COMMIT_DIGEST_STATE_DIR": str(state), "DIGEST_REPO_ROOT": str(source),
        "DIGEST_SKILL_ROOT": str(Path(__file__).resolve().parent.parent),
        "DIGEST_MAIN_TIP": tip,
    }
    with open(os.environ["GITHUB_ENV"], "a") as output:
        for key, value in env.items():
            output.write(f"{key}={value}\n")
    print(f"Prepared {mode} report at {tip}; restored memory {revision or 'empty'}")


def expected_commits(run_dir, context):
    tip = context["source_tip"]
    if not isinstance(tip, str) or not re.fullmatch(r"[0-9a-f]{40}", tip):
        raise ValueError("Invalid source snapshot")
    source = run_dir / "source"
    if not source.exists():
        cache.git("clone", "--filter=blob:none", "--sparse", "--single-branch",
                  "--branch", "main", SOURCE, str(source))
    if source.is_symlink():
        raise ValueError("Source checkout must not be a symlink")
    history = cache.git("log", "--first-parent", "origin/main",
                        "--format=%H%x09%cI", cwd=source).stdout.splitlines()
    # First-parent rows are SHA<TAB>committer-ISO-timestamp. Commit timestamps
    # can be out of order, so scan all rows rather than stopping at an old date.
    pinned = False
    result = {}
    for line in history:
        sha, stamp = line.split("\t")
        if sha == tip:
            pinned = True
        if pinned:
            result[sha] = cache.utc(stamp)
    if not pinned:
        raise ValueError("Source snapshot is not on origin/main's first-parent history")
    return result


def validate(run_dir, mode):
    context_path = run_dir / "context.json"
    if context_path.is_symlink():
        raise ValueError("Context must not be a symlink")
    context = json.loads(context_path.read_text())
    if not isinstance(context, dict) or context.get("version") != 1 or context.get("mode") != mode:
        raise ValueError("Invalid or mismatched run context")
    now = cache.utc(context["run_now"])
    commits = expected_commits(run_dir, context)
    state = run_dir / "state"
    if state.is_symlink():
        raise ValueError("State must not be a symlink")
    retained, _ = cache.prune(state, now)
    name = report_name(mode, now)
    report = state / name
    if report not in retained or not report.read_text().strip():
        raise ValueError(f"Missing generated report: {name}")
    validate_report(report.read_text(), context, mode, now)
    # Validate today's partial index, plus each complete weekly UTC day.
    days = 8 if mode == "weekly" else 1
    for offset in range(days):
        day = now.date() - timedelta(days=offset)
        path = state / f"{day.isoformat()}.jsonl"
        if path not in retained:
            raise ValueError(f"Missing calendar-day index: {path.name}")
        seen = set()
        for line in path.read_text().splitlines():
            row = json.loads(line)
            sha = row.get("sha") if isinstance(row, dict) else None
            if not isinstance(sha, str) or not re.fullmatch(r"[0-9a-f]{40}", sha) or sha in seen:
                raise ValueError(f"Invalid/duplicate SHA in {path.name}")
            seen.add(sha)
            stamp = cache.utc(row["committed_at"])
            if stamp.date() != day or stamp >= now:
                raise ValueError(f"Commit outside calendar-day coverage: {path.name}")
            if sha not in commits or commits[sha] != stamp:
                raise ValueError(f"Commit metadata differs from pinned Git history: {path.name}")
        expected = {sha for sha, stamp in commits.items() if stamp.date() == day and stamp < now}
        if seen != expected:
            raise ValueError(
                f"Incomplete calendar-day index {path.name}: "
                f"{len(expected - seen)} missing, {len(seen - expected)} extra commits"
            )
    print(f"Validated {name} and {days} daily indexes")
    return now


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("operation", choices=["prepare", "validate", "save", "check-completion"])
    parser.add_argument("--run-dir", type=Path)
    parser.add_argument("--mode", choices=["daily", "weekly"])
    parser.add_argument("--result")
    args = parser.parse_args()
    if args.operation == "check-completion":
        if args.result != "success":
            raise ValueError(f"Digest cache persistence did not complete: {args.result}")
        print("Report generation and cache persistence completed")
        return
    if not args.run_dir or not args.run_dir.is_absolute() or args.run_dir.is_symlink() or not args.mode:
        parser.error("--run-dir must be absolute and --mode is required")
    configure_git_auth()
    if args.operation == "prepare":
        prepare(args.run_dir, args.mode)
    else:
        now = validate(args.run_dir, args.mode)
        if args.operation == "save":
            remote = f"https://github.com/{os.environ['GITHUB_REPOSITORY']}.git"
            revision, removed = cache.save(args.run_dir / "state", remote, now)
            print(f"Persisted digest memory at {revision}; expired {removed} files")
            summary = os.environ.get("GITHUB_STEP_SUMMARY")
            if summary:
                with open(summary, "a") as output:
                    output.write(f"Report: `{report_name(args.mode, now)}` in the `commit-digest` artifact.\n\n")
                    output.write(f"Cache saved to `{cache.BRANCH}` at `{revision}`.\n")


if __name__ == "__main__":
    try:
        main()
    except (ValueError, KeyError, OSError, RuntimeError, subprocess.CalledProcessError) as error:
        detail = error.stderr.strip() if isinstance(error, subprocess.CalledProcessError) else str(error)
        raise SystemExit(f"Digest workflow failed: {detail}") from error
