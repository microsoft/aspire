# Scheduled-workflow failure notifications

Several scheduled GitHub Actions workflows in this repo run unattended
(generate diffs, refresh manifests/SDKs, update models/dependencies, clean up
deployments, retrain the labeler, backmerge releases). When one of them fails,
GitHub only emails the last person who edited the workflow file — so a broken
scheduled job can sit unnoticed for days.

[`monitor-scheduled-workflows.yml`](../../.github/workflows/monitor-scheduled-workflows.yml)
watches those workflows and files, updates, or closes a single deduplicated
GitHub issue per workflow.

This is the GitHub Actions counterpart to the internal AzDO build notifier.
It reuses the same file → update → close-on-green contract, keyed per *workflow*
instead of per branch.

## Schedule

Runs every 2 hours (`cron: '0 */2 * * *'`) and on `workflow_dispatch`. The
manual dispatch accepts a `dry_run` boolean that logs the issue actions it
*would* take without mutating anything on GitHub.

Each run fetches recent completed scheduled runs and processes the runs updated
in a three-hour polling window, oldest to newest. That prevents an hourly
workflow failure from being hidden by a later success before the next watchdog
tick; the per-run comment marker still deduplicates repeat observations.

## What it watches

The watch-list lives in
[`monitor-scheduled-workflows.config.json`](../../.github/workflows/monitor-scheduled-workflows.config.json)
(not in the workflow script), as an array of
`{ file, name, enabled, selfReports?, labels?, event?, autoClose? }` entries. The event defaults
to `schedule`; the analyzer reporting entry explicitly uses `workflow_run`.

**Full-watch entries** — workflows whose `failure` conclusion *unambiguously*
means "broken". The watchdog files an issue on any failure conclusion:

- `generate-api-diffs`, `generate-ats-diffs` (main and configured release branches)
- `refresh-manifests`
- `update-dependencies`, `update-ai-foundry-models`, `update-azure-vm-sizes`
- `deployment-cleanup`
- `labeler-cache-retention`
- `warm-cli-e2e-image-cache`
- `locker`
- `backmerge-release`
- `analyze-ci-failure.lock.yml`: collection, agent, completion and publication
  failures from automatic analyzer executions, including scheduled limited
  evidence. Its issue links the analyzer run, whose logs identify the source
  run. This entry has `autoClose: false`: unrelated and no-op analyzer successes
  do not prove recovery. Its issues require manual closure after investigation.
  A missing analyzer execution is detected separately, by the delivery check
  below.

**Backstop entries (`selfReports: true`)** — workflows whose normal failures are
handled by Analyze CI Failure. For these the
watchdog records **only** `startup_failure` and `timed_out` — the two
conclusions outside the analyzer's failure trigger — and **never**
plain `failure` (which the analyzer owns; recording it would double-file under a
second marker):

- `tests-outerloop`, `tests-quarantine` (see
  [specialized-test-failure-issues.md](specialized-test-failure-issues.md))
- `tests-daily-smoke`, `deployment-tests`, `update-actionlint` (see
  [pipeline-failure-issues.md](pipeline-failure-issues.md))

Because the analyzer is the only reporter of these plain failures, the watchdog
also checks that each one was analyzed. A failed scheduled run that completed
between six and nine hours ago must have a `runs/<run-id>.json` record on the
analyzer's `memory/ci-failure-analysis` history branch. The six-hour grace
covers analyzer queueing, Outerloop's automatic rerun attempts and paced batch
publication; the three-hour slice matches the polling window, so the two-hourly
schedule overlaps it. A missing record (HTTP 404) is recorded on a
per-workflow issue marked `<!-- automation-broken:<file>:unanalyzed -->` and
titled `Failed scheduled runs were not analyzed: <name>`, one comment per run.
That issue never auto-closes. Any other lookup error is logged as a warning
without filing, because it proves nothing about the run.

- **To add a full-watch workflow:** add a `{ "file", "name" }` entry (entries
  are watched by default).
- **To add a backstop for a self-reporting workflow:** add
  `"selfReports": true`.
- **To add labels** to the filed issue (beyond `automation-broken`): add a
  `"labels": [ ... ]` array.
- **To stop watching one** (without deleting it): set `"enabled": false`.
  Disabled entries are skipped and logged.

### Why backstop entries record only `startup_failure` / `timed_out`

Analyze CI Failure admits source `failure` conclusions. A source
`startup_failure` or `timed_out` is outside that trigger, so the watchdog retains
those signals. Ordinary failures are not also filed as workflow-wide issues.
The analyzer itself is full-watched: failed collection or publication, or a
scheduled limited-evidence completion failure, becomes a reporting-infrastructure
issue without guessing a source cause. The watchdog is not in the analyzer's
workflow-name list, avoiding recursive analysis.

### Deliberately excluded

- **`backmerge-release` infra** is full-watched here; it also files a "merge
  conflicts" issue on a *green* run (handled in its own workflow).
- **`workflow_call` building blocks** (e.g. `tests.yml`, `run-tests.yml`) —
  their failures surface in the caller, which is where the signal belongs.
- **`ci.yml`** — red-main push failures are filed (and self-closed) by ci.yml
  itself; see [ci-failure-issues.md](ci-failure-issues.md).
- **Other agentic `*.lock.yml` workflows** — `gh-aw` has its own error reporting.

## What gets filed

When a watched workflow has a completed scheduled run on `main` in the watchdog
polling window that concluded `failure`, `timed_out`, or `startup_failure`:

- **Title:** `Scheduled workflow failing: <display name>`
- **Label:** `automation-broken` (created idempotently by the workflow)
- **Body marker:** the first line is a hidden HTML comment
  `<!-- automation-broken:<workflow-file> -->`, used for dedup.

Only one open issue per workflow exists at a time. The body is a fixed
description written once at filing (the hidden marker plus prose); each failed
run is recorded as a **comment** carrying the run link, commit, and conclusion.
The comment is what fires notifications.

Comments are deduplicated by run: the scanner can observe the same failed run on
multiple ticks. Each comment embeds a hidden `<!-- run:<id> -->` marker; a run
whose comment already exists is a no-op (no duplicate comment) until a newer run
completes.

`cancelled` and `skipped` conclusions are intentionally ignored — operator
cancellation and skipped runs are not workflow defects. A `timed_out` run, by
contrast, is treated as a failure and files an issue. For **backstop entries**
(`selfReports: true`) a plain `failure` is also ignored (its analyzer
owns it); only `startup_failure` and `timed_out` file an issue, and the body says
so to distinguish it from signature issues. Issues carry `automation-broken`
plus any per-entry `labels`. Normal entries are stamped `autoclose:true`;
the analyzer reporting entry is stamped `autoclose:false`.

## What gets closed

When the newest completed scheduled run in the polling window concludes
`success`, any open `automation-broken` issue for that workflow gets a "latest
run succeeded" comment and is closed with `state_reason: completed`.
The analyzer entry is excluded even if an existing issue has an old
`autoclose:true` stamp: successful analysis of another source run, or a skipped
no-op invocation, cannot close an unresolved reporting failure.

## Dedup

These are workflow-wide infrastructure trackers, not analyzer signature issues.
Their shared tracking engine can reopen a closed tracker when a later run fails.
Normal entries close on green; the analyzer entry requires manual closure.
The analyzer's fresh-issue-after-closure policy for cause issues does not change
that infrastructure lifecycle.

Issue lookup uses `GET /issues?labels=automation-broken&state=open` (strongly
consistent) plus a local body-marker filter — the Search API is avoided because
its eventual-consistency window could let near-simultaneous runs each see
"0 hits". If two open issues ever carry the same marker, the oldest (lowest
number) is treated as canonical.

## Permissions and auth

The job uses the default `GITHUB_TOKEN` with `actions: read` (list runs) and
`issues: write` (file/comment/close). No app token is needed — issues are
created in the same repo and the watchdog deliberately does *not* trigger
downstream automation.

## Why it never fails noisily

Per-workflow run lookups are wrapped so a single unreadable workflow logs a
warning and is skipped rather than failing the whole watchdog run.

## Logic and tests

The reusable issue mechanics (marker dedup, the comment-recording loop with
per-run dedup, octokit primitives) live in the generic, repo-agnostic engine
[`tracking-issue.js`](../../.github/workflows/tracking-issue.js), shared with the
[specialized-test failure reporter](specialized-test-failure-issues.md), the
[scheduled-pipeline failure reporter](pipeline-failure-issues.md), the
[red-main CI reporter](ci-failure-issues.md), and
unit-tested by
[`TrackingIssueTests`](../../tests/Infrastructure.Tests/WorkflowScripts/TrackingIssueTests.cs).

The watchdog-specific content (markers, titles, body/comment formatting, the
record/close/noop decision) and the `run()` orchestrator that reads the config,
loops, and drives the engine live in
[`monitor-scheduled-workflows.js`](../../.github/workflows/monitor-scheduled-workflows.js),
invoked from the workflow's `github-script` step. The pure helpers are unit-tested by
[`MonitorScheduledWorkflowsTests`](../../tests/Infrastructure.Tests/WorkflowScripts/MonitorScheduledWorkflowsTests.cs)
via the Node harness
[`monitor-scheduled-workflows.harness.js`](../../tests/Infrastructure.Tests/WorkflowScripts/monitor-scheduled-workflows.harness.js).

When changing the workflow's job/step names or the module's exported contract,
keep the workflow YAML, the `.js` module, the harness, the test, and this doc
aligned.
