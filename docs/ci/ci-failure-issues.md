# Release-branch CI failure issues

The `CI` workflow ([`ci.yml`](../../.github/workflows/ci.yml)) runs on every push
to a protected branch (`main`, `release/**`). When a push to a release branch
fails CI the branch is "red", and — unlike a PR failure, which the author sees in
their own checks — nobody necessarily owns it. This mechanism files a single
deduplicated GitHub issue per release branch when a push is red, and **closes it
automatically** once three consecutive later pushes to the same branch are green.

## `main` is tracked by Analyze CI Failure

Red `main` pushes are not tracked here. The Copilot-based
[`Analyze CI Failure`](analyze-ci-failure.md) workflow runs for every completed
`main` CI run and files one `[Main CI Failure]` issue per distinct failure cause,
so a single per-branch issue for `main` would duplicate it. `main` is also red
often enough that one rollup issue was closed and reopened on almost every push
and carried no signal. Analyze CI Failure does not run for `release/**`, so this
reporter still owns release branches.

The tracker job still runs on `main` pushes but exits without touching any issue.
Any rollup issue previously filed for `main` (titled ``CI failing on `main` ``)
is no longer updated and should be closed by hand.

It is a consumer of the shared, repo-agnostic tracking-issue engine
([`tracking-issue.js`](../../.github/workflows/tracking-issue.js)), alongside the
[scheduled-workflow scanner](monitor-scheduled-workflows.md), the
[specialized-test failure reporter](specialized-test-failure-issues.md), and the
[scheduled-pipeline failure reporter](pipeline-failure-issues.md).

## Push only — PR failures are excluded

The reporter runs only on `push` events. A failing **pull request** is the
author's to fix and already surfaces in the PR's checks, so filing an issue for it
would be noise. Per-test tracking issues are still created on demand via the
[`/create-issue` command](../../.github/workflows/create-failing-test-issue.yml).

## Per-branch keying

A red `release/13.3` and a red `release/13.4` are different problems, so the
dedup marker embeds the ref and each branch gets its own issue:

```text
<!-- ci-failure:ci.yml:push:release/13.3 -->
<!-- ci-failure:ci.yml:push:release/13.4 -->
```

## What gets filed

When a push to a release branch fails CI:

- **Title:** `CI failing on <ref>`, with the ref in backticks — for example, a
  red `release/13.3` produces the title ``CI failing on `release/13.3` ``.
- **Label:** `automation-broken`
- **Body marker:** the per-branch marker above, on the first line.
- **Close stamp:** a hidden `<!-- autoclose:true -->` stamp (see below).

The body is a fixed description written once at filing; each failed run is recorded
as a **comment** carrying the run link and commit. The comment intentionally does
**not** assert a failing-test list — a push can fail for non-test reasons (setup,
build, a non-TRX job), so it links the run rather than claiming specific tests.
Each comment embeds a hidden `<!-- run:<id> -->` marker used to dedup re-runs of
the same run.

## Self-closing after three green pushes

`ci.yml` runs on every push, so green pushes to the branch are the most timely
signal that it is no longer red — there is no need to wait for an external poll.
The same `ci_failure_tracker` job that files the issue also closes it, but only
after **three consecutive green pushes** to the same branch since the latest
recorded failure. Closing on the first green push made an intermittently red
branch close and reopen its issue on almost every push.

- Each green push before the third only updates a hidden stamp at the end of the
  body, for example `<!-- green-streak:2:<run id> -->`. Body edits do not notify
  subscribers. The run id keeps a re-run of an already-counted run from counting
  twice.
- The third green push closes the issue with a comment linking that run.
- A red push records its comment as usual and removes the stamp, restarting the
  count.
- A push that is neither red nor green (see below) neither counts nor resets.

The streak is kept on the issue because the Actions run list cannot rebuild it: a
no-relevant-changes push also concludes `success` at the workflow level while
skipping tests. `ci.yml` serializes runs per ref through its concurrency group, so
two tracker jobs never update one stamp at the same time.

A red push after the issue closes reopens the same issue. Closing already needs
three green pushes, so a reopen means the branch regressed after it was healthy,
and keeping one issue per branch keeps that history in one thread.

The `autoClose:true` body stamp records the close policy on the issue itself; an
issue whose body lost the stamp is never closed automatically. Test-failure issues
that should **not** auto-close (e.g. the specialized reporter's, where a green run
does not prove a flaky test fixed) carry no such stamp.

### Why explicit `needs.*.result` checks

A single job (`ci_failure_tracker`) handles both filing and closing: it runs on
every push (`if: always()`) and the script opens or closes based on the aggregate
CI result the workflow passes in env:

- `CI_RED` = `contains(needs.*.result, 'failure')` — file/update the issue.
- `CI_GREEN` = `actionlint`, `prepare_for_ci`, and `tests` all `success`
  — count a green push toward closing the issue.

These are derived from explicit `needs.*.result` checks rather than
`failure()`/`success()` because `tests` is **skipped** on
the no-relevant-changes path (`skip_workflow`). A skipped run is neither red nor
green, so the script leaves any open issue untouched — requiring all-`success` for
`CI_GREEN` avoids counting a docs-only push toward closing a still-red issue, and the failure
check avoids filing on a skip. Stabilization runs only on PRs when the
`STABILIZATION_ENABLED` output in `ci.yml` is `true`; it is intentionally skipped
on pushes and does not contribute to the push-only tracker's green result.

## Logic and tests

The reusable issue mechanics (marker dedup, the comment-recording loop with
per-run dedup, octokit primitives) live in the generic engine
[`tracking-issue.js`](../../.github/workflows/tracking-issue.js), unit-tested by
[`TrackingIssueTests`](../../tests/Infrastructure.Tests/WorkflowScripts/TrackingIssueTests.cs).

The reporter logic — the pure helpers (marker, title, body, comment, tracked-ref
filter, green-streak stamp) and the
`reportFailure()` / `resolveSuccess()` orchestrators (dispatched by `track()` from
the workflow) — lives in
[`report-ci-failure.js`](../../.github/workflows/report-ci-failure.js). The pure
helpers are unit-tested by
[`ReportCiFailureTests`](../../tests/Infrastructure.Tests/WorkflowScripts/ReportCiFailureTests.cs);
the orchestrators are driven against an in-memory octokit fake by
[`ReportCiFailureIntegrationTests`](../../tests/Infrastructure.Tests/WorkflowScripts/ReportCiFailureIntegrationTests.cs)
via the Node harness
[`report-ci-failure.integration.harness.js`](../../tests/Infrastructure.Tests/WorkflowScripts/report-ci-failure.integration.harness.js).

When changing the workflow job/step names or the module's exported contract, keep
the workflow YAML, the `.js` modules, the harnesses, the tests, and this doc
aligned.
