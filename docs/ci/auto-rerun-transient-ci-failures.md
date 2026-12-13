# Auto-rerun transient CI failures

This document explains how the `Auto rerun transient CI failures` workflow handles completed `CI` runs.

## How it works at a glance

The workflow [`auto-rerun-transient-ci-failures.yml`](../../.github/workflows/auto-rerun-transient-ci-failures.yml) has three responsibilities:

- **Current-`main` retries.** A failed `push` run for the current `main` SHA is retried once when every real failed job matches a narrow infrastructure allowlist. See [Current-main selective retry policy](#current-main-selective-retry-policy).
- **Pull request analysis dispatch.** A failed pull request run is handed to the agentic [Analyze CI Failure](analyze-ci-failure.md#pull-request-runs) workflow, which decides whether to retry it and comments on the PR. This workflow never retries pull request runs itself.
- **Retry passed.** When a retried pull request run passes, the run's analysis comment is marked "Retry Passed".

Before requesting a current-`main` rerun, the workflow re-fetches the run, `refs/heads/main`, and the workflow's main run list. It skips the write unless the run is still the same completed failed attempt, the failed SHA is still current, no newer main CI run supersedes it, and the attempt cap is not exceeded. The GitHub API has no atomic expected-attempt precondition, so the final run revalidation minimizes but cannot eliminate the check-to-write race.

If the main rerun request fails, the workflow logs the GitHub error message and HTTP
status when available, includes them in the failure summary, and warns that GitHub
may already have started the rerun.

**Scheduled `Outerloop Tests` runs use a separate, simpler workflow.** Outerloop runs have no associated PR, so they are rerun unconditionally (no analysis, no PR comment). See [Auto-rerun outerloop failures](auto-rerun-outerloop-failures.md).

## When does it trigger?

All jobs run on `workflow_run` when a `CI` run completes.

| Job | Runs for | Behavior |
|-----|----------|----------|
| `analyze-transient-failures` and `rerun-transient-failures` | Failed `push` runs on `main` | Selectively reruns failed jobs once from source attempt 1 when every real failed job matches the narrow current-main infrastructure allowlist and the failed run is still the latest run for the current `main` SHA. |
| `dispatch-pr-analysis` | Failed `pull_request` runs, attempts 1 to 3 | Dispatches `analyze-ci-failure.lock.yml` with `scope: pull-request`, unless `CI_PR_ANALYSIS_MODE` disables it. |
| `mark-pr-retry-passed` | Successful `pull_request` runs on attempt 2 or later | Runs the analyzer's `workflow pr-retry-passed` command in enforce mode. |

### Handoff to the Analyze CI Failure workflow

The repository variable `CI_PR_ANALYSIS_MODE` controls pull request handling:

| Value | Behavior |
|-------|----------|
| unset or `enforce` | The analyzer is dispatched for each failed PR run within the attempt cap. It retries transient-infrastructure and flaky-test failures at most twice per run, posts a report instead of retrying deterministic failures such as compilation errors, and comments on the PR. |
| `shadow` | The analyzer is dispatched but only reports its decision. PR runs are not retried automatically. |
| any other value, such as `off` | No PR analysis is dispatched and PR runs are not retried automatically. |

When the analyzer cannot reach a decision, for example because collection or
the agent failed, its `require-publication` fallback retries the failed jobs
within the same two-retry budget and records that analysis was unavailable in
the run's comment. See [Pull-request runs](analyze-ci-failure.md#pull-request-runs).

`dispatch-pr-analysis` analyzes attempts up to
`PullRequestRetryPolicy.MaxAutomaticRetries` + 1, so the final automatic attempt
still gets a report comment. Later attempts come from manual reruns and are not
analyzed.

When a `CI` pull request run succeeds on attempt 2 or later and the mode is
unset or `enforce`, the `mark-pr-retry-passed` job runs the analyzer's
`workflow pr-retry-passed` command. If the run's analysis comment records an
earlier failed attempt, the command marks that comment "Retry Passed" with a
link to the passing attempt.

The current-main attempt cap is `mainMaxRunAttempt` in
[`auto-rerun/rerun-main.js`](../../.github/workflows/auto-rerun/rerun-main.js).
It is 1, so only the first failed rolling `main` attempt can request a retry.

## Current-main selective retry policy

Current-main reruns are intentionally narrow. After ignoring `Final Results` and `Tests / Final Test Results`, the run must have at least one failed job, no more than the configured retryable-job cap, and **every** remaining failed job must match one of these conditions:

1. A check-run annotation contains GitHub's hosted-runner-loss message: `The hosted runner lost communication with the server.`
2. The job diagnostics contain a failed `Get` or `Head` request to `https://netaspireci.azurecr.io/v2/...` followed on the same line, within 500 characters, by `connect: connection refused` or `Connection reset by peer`.
3. The job diagnostics contain a failed `Get` or `Head` request to `https://mcr.microsoft.com/v2/...` followed on the same line, within 500 characters, by HTTP 503, `503 Service Unavailable`, or `ServiceUnavailable`. A bare image name or `CONTAINER1014` is not enough.
4. The job diagnostics contain Windows process initialization exit `-1073741502` or `0xC0000142`, at least one `Run tests*` or `Run nuget dependent tests*` step succeeded, and every failed step is a post-test reporting or cleanup step. A failed, skipped, or absent test execution step prevents this override.

Registry retries require at least one failed step and no failed test execution
step. This includes `Run tests*` and `Run nuget dependent tests*`, plus extension
E2E tests, polyglot SDK validation, starter startup validation, Native AOT
Dashboard tests (including the extraction/smoke step), and the packaged CLI smoke
test. These lanes are defined in [`tests.yml`](../../.github/workflows/tests.yml)
and its reusable workflows. A recovered image pull can appear alongside an
unrelated failing test in the same job, so registry signals cannot override test
execution failures. This also deliberately skips genuine registry outages
encountered inside tests. Successful validation or smoke steps do not satisfy the
separate Windows post-test exception's successful-test requirement.

Generic messages such as `Operation timed out`, generic container failures, and the patterns in `eng/test-retry-patterns.json` do not make a current-main run eligible.

The all-failures requirement is strict because GitHub's `rerun-failed-jobs` endpoint reruns the failed set for the attempt rather than accepting the matched job IDs as an atomic subset. One unmatched failure vetoes the whole run.

## Test failure retry patterns

The file [`eng/test-retry-patterns.json`](../../eng/test-retry-patterns.json) lists known transient test and job failure patterns. The [Analyze CI Failure](analyze-ci-failure.md) workflow includes it in the evidence for every analysis, and the agent consults it when deciding whether a failure is `transient-infra` or `flaky-test`. Nothing matches these patterns mechanically, and current-main reruns do not use them. Changes to this file go through normal PR review; the patterns are not user-supplied at runtime.

### File structure

```json
{
  "version": 1,
  "testFailurePatterns": [ ... ],
  "jobFailurePatterns": [ ... ]
}
```

- **`version`**: Schema version. Currently `1`. Reserved for future schema migrations.
- **`testFailurePatterns`**: Rules describing individual failed tests and their output.
- **`jobFailurePatterns`**: Rules describing job log text.

### Adding a new pattern

> **Note**: The snippets below show only the relevant pattern entry. Add the pattern to the corresponding array (`testFailurePatterns` or `jobFailurePatterns`) in the full config file shown above.

**Example**: Tests in the Redis integration project occasionally fail with `ECONNRESET` due to container startup races. To record them as transient:

```json
{
  "testFailurePatterns": [
    {
      "output": "ECONNRESET",
      "reason": "Transient network connection reset"
    }
  ]
}
```

If the pattern should only apply to a specific test project or test name:

```json
{
  "testFailurePatterns": [
    {
      "testProject": "Aspire.Hosting.Redis.Tests",
      "output": "ECONNRESET",
      "reason": "Redis container transient connection reset"
    }
  ]
}
```

For job-level log matching (e.g., a Windows-specific process init failure):

```json
{
  "jobFailurePatterns": [
    {
      "jobName": { "regex": ".*windows.*" },
      "output": "0xC0000142",
      "reason": "Windows process initialization failure"
    }
  ]
}
```

### Rule fields

#### Common to both rule types

| Field | Required | Type | Description |
|-------|----------|------|-------------|
| `reason` | **Yes** | string | Human-readable explanation of why the failure is transient |
| `output` | No | string or `{"regex": "..."}` | Text in the test output or job log |
| `enabled` | No | boolean | Defaults to `true`. Set `false` to temporarily disable a rule without deleting it |

#### `testFailurePatterns` fields

| Field | Type | Describes |
|-------|------|-----------|
| `testName` | string or `{"regex": "..."}` | Fully qualified test name from TRX (e.g., `Aspire.Hosting.Redis.Tests.RedisFunctionalTests.TestMethod`) |
| `testProject` | string or `{"regex": "..."}` | Test project name derived from TRX filename (e.g., `Aspire.Hosting.Redis.Tests`) |
| `output` | string or `{"regex": "..."}` | The failed test's error message, stack trace, and output |

#### `jobFailurePatterns` fields

| Field | Type | Describes |
|-------|------|-----------|
| `jobName` | string or `{"regex": "..."}` | GitHub Actions job name (e.g., `Tests / Run ubuntu-latest Aspire.Hosting.Redis.Tests`) |
| `output` | string or `{"regex": "..."}` | The job log text |

### Rule semantics

- **Plain string**: case-insensitive substring.
- **`{"regex": "..."}`**: case-insensitive regular expression.
- **Within a rule**: all specified fields must match.
- **Across rules**: any matching rule is sufficient.
- **`enabled: false`**: the rule is ignored but kept for reference if the same transient issue recurs.

Prefer specific rules, such as `testProject` plus `output`, over broad `output`-only rules so the analysis does not treat a deterministic failure as transient. The `reason` text should explain why the failure is transient.

The Infrastructure tests validate the file structure. Run them after modifying the file:

```bash
dotnet test --project tests/Infrastructure.Tests/Infrastructure.Tests.csproj --no-launch-profile -- \
  --filter-class "*.AutoRerunTransientCiFailuresTests" \
  --filter-not-trait "quarantined=true" --filter-not-trait "outerloop=true"
```

## Safety rails

Current-main reruns apply these rails:

| Rail | Detail |
|------|--------|
| **Attempt limit** | Source attempts use `mainMaxRunAttempt` (1), defined in [`auto-rerun/rerun-main.js`](../../.github/workflows/auto-rerun/rerun-main.js), allowing exactly one retry. |
| **Retryable job cap** | At least 1 but no more than 5 retryable jobs (default), and every real failed job must match. |
| **Non-aggregator** | Aggregator jobs (`Final Results`, `Tests / Final Test Results`) are excluded from analysis. |

When a rerun is requested, GitHub reruns **all** failed jobs for that attempt ? not just the matched ones. This is a GitHub API constraint (there is no API for atomically rerunning a subset of failed jobs). The matched-job count and safety rails are the eligibility gate; once eligible, the rerun covers the full failed set.

Current-main reruns have additional fail-closed rails:

- every non-aggregate failed job must match the narrow current-main allowlist
- Hosting-1 and Hosting-5 are never eligible for automatic current-main reruns
- the live run must still be a `push` of `.github/workflows/ci.yml` on `main` for the trusted SHA
- the live run must still be completed with a failure conclusion
- the live attempt, run number, and workflow identity must equal the values validated before polling
- `refs/heads/main` must still point to the failed SHA
- no main run for the same workflow may have a greater run number
- the source attempt must not exceed the `mainMaxRunAttempt` policy

Rerun decisions and skip reasons are reported in the workflow logs and job summary. If GitHub rejects the rerun request, the workflow fails directly so the request failure remains visible.

## Architecture and file layout

| File | Role |
|------|------|
| [`.github/workflows/auto-rerun-transient-ci-failures.yml`](../../.github/workflows/auto-rerun-transient-ci-failures.yml) | Two thin callers for current-main analysis (read-only) and execution (write-capable), plus the `dispatch-pr-analysis` and `mark-pr-retry-passed` jobs |
| [`.github/workflows/auto-rerun-transient-ci-failures.js`](../../.github/workflows/auto-rerun-transient-ci-failures.js) | Dispatcher: validates the source context and runs the current-main policy for each phase |
| [`.github/workflows/auto-rerun/rerun-main.js`](../../.github/workflows/auto-rerun/rerun-main.js) | Current-main policy: narrow allowlist, one retry, final freshness checks, and rerun execution |
| [`.github/workflows/auto-rerun/common.js`](../../.github/workflows/auto-rerun/common.js) | Shared diagnostics, eligibility primitives, failed-job rerun request, and reporting |
| [`.github/workflows/auto-rerun/github.js`](../../.github/workflows/auto-rerun/github.js) | Shared attempt-scoped job, annotation, and log access |
| [`eng/test-retry-patterns.json`](../../eng/test-retry-patterns.json) | Known transient failure patterns, used as analysis evidence |
| [`tests/.../auto-rerun-transient-ci-failures.harness.js`](../../tests/Infrastructure.Tests/WorkflowScripts/auto-rerun-transient-ci-failures.harness.js) | Node.js test harness: bridges C# xUnit tests to the JS module functions |
| [`tests/.../AutoRerunTransientCiFailuresTests.cs`](../../tests/Infrastructure.Tests/WorkflowScripts/AutoRerunTransientCiFailuresTests.cs) | C# test class: behavior-focused tests covering the current-main policy |

The YAML passes GitHub context and the phase to the JavaScript dispatcher. The
dispatcher serializes the main policy's analysis object into workflow outputs.
`rerun-main.js` owns its eligibility gates, live-run lookups, validation, and
request error handling; `common.js` contains shared rerun-request and reporting
operations, while `github.js` provides shared attempt-scoped job, annotation,
and log access.

The two current-main jobs are separate to keep the analysis job's `GITHUB_TOKEN` read-only.
GitHub Actions permissions are fixed per job: permission levels cannot use
expressions, and a token cannot be escalated between steps. Only the execution
job gets rerun permission. See
[GitHub's job permissions reference](https://docs.github.com/en/actions/reference/workflows-and-actions/workflow-syntax#jobsjob_idpermissions).

Analysis emits a serialized decision. Execution selects the same policy from
that decision, checks eligibility, and revalidates the live run, current `main`
SHA, and run-list ordering immediately before the shared failed-job rerun
request.

## Tests

The automated tests live in `tests/Infrastructure.Tests/WorkflowScripts/AutoRerunTransientCiFailuresTests.cs`.

They are intentionally behavior-focused rather than regex-focused:

- they use representative fixtures for each supported behavior
- they keep representative job and step fixtures anchored to the current CI workflow names so matcher coverage does not drift from the implementation
- they invoke the dispatcher and main policy through the Node.js harness, including policy selection, the attempt cap, execution freshness checks, and rerun-request outcomes
- they validate the `eng/test-retry-patterns.json` structure

Workflow-only gates such as the job `if` conditions and the
`rerun_execution_eligible` job gate need validation in the actual workflow.
Source-text assertions do not establish their behavior and should not be copied
or mechanically updated as regression coverage.

### Running the tests

```bash
dotnet test --project tests/Infrastructure.Tests/Infrastructure.Tests.csproj --no-launch-profile -- \
  --filter-class "*.AutoRerunTransientCiFailuresTests" \
  --filter-not-trait "quarantined=true" --filter-not-trait "outerloop=true"
```

These tests require Node.js to be installed (the harness invokes `node` to run the JS module).
