# Auto-rerun transient CI failures

This document explains how the `Auto rerun transient CI failures` workflow handles completed `CI` pull request runs. Retry decisions for both pull request and `main` runs are made by the agentic [Analyze CI Failure](analyze-ci-failure.md) workflow; see [Retry policies](analyze-ci-failure.md#retry-policies) for how the two differ.

## How it works at a glance

The workflow [`auto-rerun-transient-ci-failures.yml`](../../.github/workflows/auto-rerun-transient-ci-failures.yml) has two responsibilities:

- **Pull request analysis dispatch.** A failed pull request run is handed to the [Analyze CI Failure](analyze-ci-failure.md#pull-request-runs) workflow, which decides whether to retry it and comments on the PR. This workflow never retries runs itself.
- **Retry passed.** When a retried pull request run passes, the run's analysis comment is marked "Retry Passed".

Failed `main` runs trigger the Analyze CI Failure workflow directly through `workflow_run`, so this workflow takes no part in them.

**Scheduled `Outerloop Tests` runs use a separate, simpler workflow.** Outerloop runs have no associated PR, so they are rerun unconditionally (no analysis, no PR comment). See [Auto-rerun outerloop failures](auto-rerun-outerloop-failures.md).

## When does it trigger?

Both jobs run on `workflow_run` when a `CI` run completes.

| Job | Runs for | Behavior |
|-----|----------|----------|
| `dispatch-pr-analysis` | Failed `pull_request` runs, attempts 1 to 3 | Dispatches `analyze-ci-failure.lock.yml` with `scope: pull-request`, unless `CI_PR_ANALYSIS_MODE` disables it. The dispatch request makes up to three attempts, because the analyzer's fallback can't run if the analyzer never starts. |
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
`CiRetryPolicy.MaxPullRequestRetries` + 1, so the final automatic attempt
still gets a report comment. Later attempts come from manual reruns and are not
analyzed.

When a `CI` pull request run succeeds on attempt 2 or later and the mode is
unset or `enforce`, the `mark-pr-retry-passed` job runs the analyzer's
`workflow pr-retry-passed` command. If the run's analysis comment records an
earlier failed attempt, the command marks that comment "Retry Passed" with a
link to the passing attempt.
## Test failure retry patterns

The file [`eng/test-retry-patterns.json`](../../eng/test-retry-patterns.json) lists known transient test and job failure patterns. The [Analyze CI Failure](analyze-ci-failure.md) workflow includes it in the evidence for every analysis, and the agent consults it when deciding whether a failure is `transient-infra` or `flaky-test`. Nothing matches these patterns mechanically; retries follow the analysis verdict. Changes to this file go through normal PR review; the patterns are not user-supplied at runtime.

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

The analyzer tests validate the file structure. Run them after modifying the file:

```bash
dotnet test --project tests/AnalyzeCiFailure.Tests/AnalyzeCiFailure.Tests.csproj --no-launch-profile -- \
  --filter-method "*.TestRetryPatternsJson*" \
  --filter-not-trait "quarantined=true" --filter-not-trait "outerloop=true"
```

## Tests

Retry decisions, freshness checks and comments are covered by the analyzer tests in
[`tests/AnalyzeCiFailure.Tests`](../../tests/AnalyzeCiFailure.Tests). The workflow's
job `if` conditions need validation in the actual workflow; source-text assertions do
not establish their behavior.