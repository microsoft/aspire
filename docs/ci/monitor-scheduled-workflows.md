# Scheduled-workflow watchdog

[Analyze CI Failure](analyze-ci-failure.md) reports ordinary failures of the
scheduled workflows on `main` as cause issues titled with the workflow's tag, for
example `[API Diffs] ...` or `[Outerloop] ...`.
[`monitor-scheduled-workflows.yml`](../../.github/workflows/monitor-scheduled-workflows.yml)
reports what that analysis cannot:

- **Backstop:** a scheduled run that failed to start (`startup_failure`) or timed
  out (`timed_out`). The analyzer's `workflow_run` trigger admits only `failure`.
- **Unanalyzed:** a failed scheduled run with no analysis record, because its
  `workflow_run` event never produced a published analysis.
- **Reporting:** a failed Analyze CI Failure execution (collection, agent,
  completion or publication), including scheduled limited-evidence completion
  failures. Its issue links the analyzer run, whose logs identify the source run.

Plain `failure` of a scheduled workflow is never filed by the watchdog, so it
does not duplicate the analyzer's cause issues.

## Schedule

Runs every 2 hours (`cron: '0 */2 * * *'`) and on `workflow_dispatch`. The
manual dispatch accepts a `dry_run` boolean that logs the issue actions it
*would* take without mutating anything on GitHub.

Each run fetches recent completed runs on `main` (scheduled runs, or the
analyzer's `workflow_run` executions) and processes those updated in a
three-hour polling window, oldest to newest. A per-run comment marker
deduplicates repeat observations.

## What it watches

The watch list lives in
[`monitor-scheduled-workflows.config.json`](../../.github/workflows/monitor-scheduled-workflows.config.json)
as `{ file, name, titleTag, enabled?, labels?, event? }` entries:

- `name` is the workflow's `name:`, shown in issue titles and bodies.
- `titleTag` is the bracketed title tag, the same tag Analyze CI Failure uses for
  that workflow's cause issues.
- `event` defaults to `schedule`. The Analyze CI Failure entry uses
  `workflow_run`.
- `labels` are added to `automation-broken` on filed issues.
- `enabled: false` stops watching an entry without deleting it.

`MonitorScheduledWorkflowsTests.ConfigNamesMatchWorkflowDisplayNamesAndEveryEntryHasATitleTag`
checks each `name` against the workflow file.

To watch another scheduled workflow, add it to Analyze CI Failure first (see
[analyze-ci-failure.md](analyze-ci-failure.md)), then add an entry here with the
same tag.

### Analysis-record check

For every scheduled entry, a failed run that completed between six and nine
hours ago must have a `runs/<run-id>.json` record for the same attempt on the analyzer's
`memory/ci-failure-analysis` history branch. The six-hour grace covers analyzer
queueing, Outerloop's automatic rerun attempts and paced batch publication. The
three-hour slice matches the polling window, so the two-hourly schedule overlaps
it. A missing record (HTTP 404) or a record for another attempt is reported on
the workflow's unanalyzed issue. Other lookup errors and unreadable records are
logged as warnings without filing, because they prove
nothing about the run.

### Not watched

- **`workflow_call` building blocks** (for example `tests.yml`, `run-tests.yml`):
  their failures surface in the caller.
- **`ci.yml`**: Analyze CI Failure reports its push failures on `main` and
  `release/**`; see [ci-failure-issues.md](ci-failure-issues.md).
- **Other agentic `*.lock.yml` workflows**: `gh-aw` has its own error reporting.
- **This watchdog**: it is not in the analyzer's workflow list, so it is never
  analyzed recursively.

`backmerge-release` also files its own "merge conflicts" issue on a green run;
that issue is managed by the workflow itself.

## What gets filed

Each workflow has at most one open issue per kind, labelled `automation-broken`
plus any per-entry `labels`:

| Kind | Title | Body marker (first line) |
|---|---|---|
| Backstop | `[<tag>] Scheduled workflow did not complete: <name>` | `<!-- automation-broken:<file> -->` |
| Unanalyzed | `[<tag>] Failed scheduled runs were not analyzed: <name>` | `<!-- automation-broken:<file>:unanalyzed -->` |
| Reporting | `[Analyze CI Failure] Reporting workflow failing` | `<!-- automation-broken:analyze-ci-failure.lock.yml -->` |

The body is written once at filing. It names the workflow (name and a link to
the workflow file) and the branch, and explains the kind. Each run is recorded as
a **comment** carrying the run link, commit and conclusion, plus a hidden
`<!-- run:<id> -->` marker. The comment fires notifications, and the marker stops
a run seen on several ticks from being commented twice. Issues filed before
titles carried a tag use the same markers and still match.

`cancelled` and `skipped` conclusions are ignored: operator cancellation and
skipped runs are not workflow defects.

## Closing and recurrence

The watchdog never closes or reopens an issue. A successful run does not show
that a recorded failure was understood, and closing on green made issues flap
open and closed when a workflow alternated between red and green.

Close an issue manually once the cause is understood. If the same kind recurs
for that workflow afterwards, the watchdog files a **new** issue whose body ends
with `Previous issue: #<n>`, linking the newest closed one. A run already
recorded on any earlier episode is skipped rather than filed again.

Issue lookup uses `GET /issues?labels=automation-broken&state=all` (strongly
consistent) plus a local body-marker filter. The Search API is avoided because
its eventual-consistency window could let near-simultaneous runs each see
"0 hits". If two open issues carry the same marker, the oldest (lowest number)
is canonical.

## Permissions and auth

The job uses the default `GITHUB_TOKEN` with `contents: read` (checkout and the
analysis-record lookup), `actions: read` (list runs) and `issues: write` (file
and comment). No app token is needed: issues are created in the same repo, and
the watchdog deliberately does *not* trigger downstream automation.

## Why it never fails noisily

Per-workflow run lookups are wrapped so a single unreadable workflow logs a
warning and is skipped rather than failing the whole watchdog run.

## Logic and tests

The issue mechanics (marker lookup, the comment-recording loop with per-run
dedup and never-reopen recurrence, octokit primitives) live in
[`tracking-issue.js`](../../.github/workflows/tracking-issue.js), unit-tested by
[`TrackingIssueTests`](../../tests/Infrastructure.Tests/WorkflowScripts/TrackingIssueTests.cs).

The watchdog content (markers, titles, bodies, comments, run classification)
and the `run()` orchestrator live in
[`monitor-scheduled-workflows.js`](../../.github/workflows/monitor-scheduled-workflows.js),
invoked from the workflow's `github-script` step. The pure helpers are tested by
[`MonitorScheduledWorkflowsTests`](../../tests/Infrastructure.Tests/WorkflowScripts/MonitorScheduledWorkflowsTests.cs)
and `run()` by
[`MonitorScheduledWorkflowsIntegrationTests`](../../tests/Infrastructure.Tests/WorkflowScripts/MonitorScheduledWorkflowsIntegrationTests.cs),
through Node harnesses next to them.

When changing the workflow's job/step names or the module's exported contract,
keep the workflow YAML, the `.js` modules, the harnesses, the tests and this doc
aligned.
