---
description: |
  Analyzes failed CI builds using Copilot to determine whether the failure is
  transient (flaky test, infrastructure issue), caused by pull request changes,
  or a repository break on main. Pull request failures are reported on the PR;
  main repository breaks create a dedicated issue.

on:
  # Main-branch CI and supported scheduled runs arrive here directly. Main-branch CI analysis
  # also decides whether to retry. Failed pull-request CI runs are dispatched by
  # auto-rerun-transient-ci-failures.yml, because strict mode requires a positive branch scope for
  # workflow_run and pull-request head branches can have any name.
  workflow_run:
    workflows: ["CI", "Outerloop Tests", "Quarantined Tests", "Daily CLI Smoke Tests", "Deployment E2E Tests", "Update actionlint", "Generate API Diffs", "Generate ATS Diffs", "Refresh Manifests", "Update Dependencies", "Update Microsoft Foundry Models", "Update Azure VM Sizes", "Deployment Environment Cleanup", "Labeler: Cache Retention", "Warm CLI E2E Image Cache", "Locker - Lock stale issues and PRs", "Backmerge Release to Main"]
    types: [completed]
    # Scheduled workflows run on main; CI pushes to main and servicing branches are analyzed.
    branches: [main, "release/**"]
  workflow_dispatch:
    inputs:
      run_id:
        description: "Supported workflow run ID to analyze"
        required: true
        type: string
      run_attempt:
        description: "CI run attempt to analyze. Omit to analyze the latest attempt."
        required: false
        type: string
      scope:
        description: "'pull-request' runs in parallel with other analyses and is rejected unless the CI run is a pull-request run. 'main' is serialized with main-branch analyses."
        required: false
        default: main
        type: choice
        options: [main, pull-request]
  # The pull-request dispatch is sent with GITHUB_TOKEN, so admission sees github-actions[bot].
  bots: [github-actions]

jobs:
  # Reports a relevant CI failure that did not reach a published analysis decision. For a pull-request run, the
  # fallback retries the failed jobs, or explains the failure once retries are exhausted, so enforce mode
  # never leaves the PR silent. This covers every unpublished outcome: activation or collection failed, collection
  # found incomplete evidence, the daily AI credit cap was reached, the agent failed, or threat detection rejected the
  # proposal or could not run.
  require-publication:
    runs-on: ubuntu-latest
    # An explicit agent dependency makes this a downstream custom job in gh-aw. gh-aw normally runs such jobs only
    # after clean threat detection. status-only keeps this job running when detection rejects the proposal, fails, or
    # is skipped with the agent. gh-aw accepts status-only only for jobs that cannot read agent-derived data: this job
    # reads job results, dispatch inputs and collection outputs, which gh-aw requires to be passed through env, and
    # never the agent's output.
    # See https://github.com/github/gh-aw/blob/main/docs/adr/70997-enforce-detection-gates-for-custom-workflow-jobs.md
    detection-gate: status-only
    needs: [activation, agent, collect-data, publish_data]
    if: always()
    permissions:
      contents: read
      # The pull-request fallback reruns failed jobs and comments on the PR.
      actions: write
      pull-requests: write
    env:
      # A skipped activation means the dispatch was not admitted, so nothing may act on it. has-work is empty when
      # collection did not run or failed early, and the fallback still handles that run.
      FALLBACK_NEEDED: "${{ inputs.scope == 'pull-request' && needs.activation.result != 'skipped' && needs.collect-data.outputs.has-work != 'false' && needs.publish_data.result != 'success' }}"
      HAS_WORK: ${{ needs.collect-data.outputs.has-work }}
      RUN_SCOPE: ${{ needs.collect-data.outputs.run_scope }}
      # Collection outputs are missing when collection did not run or failed early; the dispatch inputs still
      # identify the run.
      RUN_ID: ${{ needs.collect-data.outputs.run_id || inputs.run_id }}
      RUN_ATTEMPT: ${{ needs.collect-data.outputs.run_attempt || inputs.run_attempt }}
      PR_NUMBERS: ${{ needs.collect-data.outputs.pr_numbers }}
      COLLECTION_STATUS: ${{ needs.collect-data.outputs.collection-status }}
      COLLECTION_RESULT: ${{ needs.collect-data.result }}
      PUBLICATION_RESULT: ${{ needs.publish_data.result }}
    steps:
      - name: Checkout trusted publication gate
        if: env.FALLBACK_NEEDED == 'true' || env.HAS_WORK == 'true'
        uses: actions/checkout@v7.0.1
        with:
          persist-credentials: false
          sparse-checkout: |
            global.json
            NuGet.config
            tools/AnalyzeCiFailure/
            tools/Aspire.TestTools/
          sparse-checkout-cone-mode: false
      - name: Set up analyzer SDK
        if: env.FALLBACK_NEEDED == 'true' || env.HAS_WORK == 'true'
        uses: actions/setup-dotnet@0f4a354dd5547a28c70b7853dbd95d5b67886e73 # v6.1.0
        with:
          global-json-file: global.json
      - name: Retry or explain unpublished pull-request analysis
        id: pr-fallback
        if: env.FALLBACK_NEEDED == 'true'
        env:
          CI_PR_ANALYSIS_MODE: ${{ vars.CI_PR_ANALYSIS_MODE || 'enforce' }}
          GH_TOKEN: ${{ github.token }}
        run: |
          dotnet run --project tools/AnalyzeCiFailure/AnalyzeCiFailure.csproj --configuration Release -- \
            workflow pr-fallback --repo "$GITHUB_REPOSITORY"
      # Report the missing publication even when the fallback failed. A successful pull-request fallback is an
      # accepted outcome, so a handled PR run does not fail this job.
      - name: Check completion for relevant CI failures
        if: "!cancelled() && env.HAS_WORK == 'true'"
        env:
          FALLBACK_OUTCOME: ${{ steps.pr-fallback.outcome }}
          SOURCE_EVENT: ${{ needs.collect-data.outputs.source_event }}
        run: |
          dotnet run --project tools/AnalyzeCiFailure/AnalyzeCiFailure.csproj --configuration Release -- \
            workflow check-completion
  collect-data:
    runs-on: ubuntu-latest
    # The run_attempt limit is CiRetryPolicy.MaxMainRetries + 1, so the final main attempt, which
    # isn't retried, is still analyzed and records its causes.
    if: >-
      github.repository == 'microsoft/aspire'
      && (
        github.event_name == 'workflow_dispatch'
        || (
          github.event.workflow_run.conclusion == 'failure'
          && (
            (github.event.workflow_run.name == 'CI'
                && github.event.workflow_run.event == 'push'
                && github.event.workflow_run.run_attempt <= 3)
            || (contains(fromJSON('["Outerloop Tests","Quarantined Tests","Daily CLI Smoke Tests","Deployment E2E Tests","Update actionlint","Generate API Diffs","Generate ATS Diffs","Refresh Manifests","Update Dependencies","Update Microsoft Foundry Models","Update Azure VM Sizes","Deployment Environment Cleanup","Labeler: Cache Retention","Warm CLI E2E Image Cache","Locker - Lock stale issues and PRs","Backmerge Release to Main"]'), github.event.workflow_run.name)
                && github.event.workflow_run.event == 'schedule'
                && github.event.workflow_run.head_branch == 'main')
          )
        )
      )
    permissions:
      contents: read
      actions: read
      checks: read
      pull-requests: read
    outputs:
      has-work: ${{ steps.collect.outputs.has_work }}
      analysis-ready: ${{ steps.collect.outputs.analysis_ready }}
      collection-status: ${{ steps.collect.outputs.collection_status }}
      run_id: ${{ steps.collect.outputs.run_id }}
      run_attempt: ${{ steps.collect.outputs.run_attempt }}
      run_url: ${{ steps.collect.outputs.run_url }}
      run_scope: ${{ steps.collect.outputs.run_scope }}
      source_event: ${{ steps.collect.outputs.source_event }}
      pr_numbers: ${{ steps.collect.outputs.pr_numbers }}
    env:
      GH_TOKEN: ${{ github.token }}
    steps:
      - name: Checkout trusted analyzer
        uses: actions/checkout@v7.0.1
        with:
          persist-credentials: false
          sparse-checkout: |
            global.json
            NuGet.config
            tools/AnalyzeCiFailure/
            tools/Aspire.TestTools/
            eng/test-retry-patterns.json
          sparse-checkout-cone-mode: false
      - name: Set up analyzer SDK
        uses: actions/setup-dotnet@0f4a354dd5547a28c70b7853dbd95d5b67886e73 # v6.1.0
        with:
          global-json-file: global.json
      - name: Collect CI failure evidence and context
        id: collect
        env:
          MANUAL_RUN_ID: ${{ inputs.run_id }}
          MANUAL_RUN_ATTEMPT: ${{ inputs.run_attempt }}
          WORKFLOW_RUN_ID: ${{ github.event.workflow_run.id }}
          WORKFLOW_RUN_ATTEMPT: ${{ github.event.workflow_run.run_attempt }}
          EVENT_NAME: ${{ github.event_name }}
        run: |
          args=(collect --repo "$GITHUB_REPOSITORY" --github-output "$GITHUB_OUTPUT")
          if [ "$EVENT_NAME" = "workflow_dispatch" ]; then
            args+=(--run-id "$MANUAL_RUN_ID")
            if [ -n "$MANUAL_RUN_ATTEMPT" ]; then
              args+=(--run-attempt "$MANUAL_RUN_ATTEMPT")
            fi
          elif [ "$EVENT_NAME" = "workflow_run" ]; then
            args+=(--run-id "$WORKFLOW_RUN_ID" --run-attempt "$WORKFLOW_RUN_ATTEMPT")
          else
            echo "::error::Unsupported workflow event"
            exit 1
          fi
          dotnet run --project tools/AnalyzeCiFailure/AnalyzeCiFailure.csproj --configuration Release -- \
            "${args[@]}"
      # The pull-request scope selects a parallel concurrency group, which is only safe because pull-request
      # publication never writes shared history. Fail before analysis if the trusted run scope disagrees.
      - name: Require a pull-request run for the pull-request scope
        if: >-
          inputs.scope == 'pull-request'
          && steps.collect.outputs.has_work == 'true'
          && steps.collect.outputs.run_scope != 'pull-request'
        run: |
          echo "::error::The pull-request scope was requested for a CI run that is not a pull-request run."
          exit 1
      - uses: actions/upload-artifact@v7.0.2
        if: steps.collect.outputs.has_work == 'true'
        with:
          name: ci-failure-evidence
          path: ${{ steps.collect.outputs.evidence_dir }}
          if-no-files-found: error
      - name: Upload collection recovery diagnostics
        if: always() && steps.collect.outputs.recovery_dir != ''
        uses: actions/upload-artifact@v7.0.2
        with:
          name: ci-failure-recovery-collection-${{ github.run_id }}-${{ github.run_attempt }}
          path: ${{ steps.collect.outputs.recovery_dir }}
          if-no-files-found: ignore
          retention-days: 7
      - name: Upload collection decision summary
        if: always() && steps.collect.outputs.diagnostics_dir != ''
        uses: actions/upload-artifact@v7.0.2
        with:
          name: ci-failure-diagnostics-collection-${{ github.run_id }}-${{ github.run_attempt }}
          path: ${{ steps.collect.outputs.diagnostics_dir }}
          if-no-files-found: ignore
          retention-days: 7

if: needs.collect-data.outputs.analysis-ready == 'true'

# Main-branch analyses push cause history and update cause issues, so they share one serialized group and
# preserve queued work. That group keeps the name analyze-ci-failure so queued and in-progress main runs stay
# serialized across workflow updates; it also serializes each main run's agent and conclusion jobs.
# Pull-request analyses only retry and comment on their own run, so each dispatched CI run gets its own group
# and they run in parallel. The discriminator applies the same split to the compiler-generated agent and
# conclusion job groups.
concurrency:
  group: analyze-ci-failure${{ inputs.scope == 'pull-request' && format('-pr-{0}', inputs.run_id) || '' }}
  cancel-in-progress: false
  queue: max
  job-discriminator: ${{ inputs.scope == 'pull-request' && format('pr-{0}', inputs.run_id) || 'main' }}

permissions:
  contents: read
  actions: read
  checks: read
  pull-requests: read
  issues: read
  copilot-requests: write

network:
  allowed:
    - defaults
    - github

safe-outputs:
  # gh-aw's conclusion job files [aw] issues for agent failures and failed custom jobs. Keep that operator signal
  # for main-branch runs. Pull-request runs are frequent, partly driven by PR content, and already report through
  # the PR retry or comment, so they must not create repository issues or use up the shared issue caps.
  report-failure-as-issue: "${{ inputs.scope != 'pull-request' }}"
  report-failed-jobs: "${{ inputs.scope != 'pull-request' }}"
  # The agent's diagnostic outputs file their own issues independently of the settings above.
  report-missing-tool:
    create-issue: "${{ inputs.scope != 'pull-request' }}"
  report-incomplete:
    create-issue: "${{ inputs.scope != 'pull-request' }}"
  threat-detection:
    # Scheduled failures have no parallel reporter; detector outages must fail the run.
    continue-on-error: ${{ github.event.workflow_run.event != 'schedule' }}
  jobs:
    publish-data:
      name: "Publish analysis data and retry or report the run"
      description: |
        For main-branch CI push runs, first retries the failed jobs (up to twice) when every failure is transient
        infrastructure. When the run is not retried, publishes the CI failure analysis to the memory
        branch and updates cause issues.
        For scheduled runs, records causes without retrying the source run.
        For pull-request runs, retries transient failures or comments on the PR without writing
        any shared state.
        Records the CI push or pull-request outcome as a successful "Analyze CI failure" check run on the analyzed commit.
        Write /tmp/gh-aw/agent/proposal.json. Emit exactly one publish_data item with string run_id
        and, only when present in trusted context, pr_numbers.
      runs-on: ubuntu-latest
      needs: [safe_outputs]
      if: needs.detection.result == 'success' && needs.detection.outputs.detection_success == 'true' && needs.safe_outputs.result == 'success'
      permissions:
        actions: write
        checks: write
        contents: write
        issues: write
        pull-requests: write
      inputs:
        run_id:
          description: "The workflow run ID that was analyzed."
          required: true
          type: string
        pr_numbers:
          description: "The unambiguous subject PR number. Omit when absent."
          required: false
          type: string
      env:
        GH_TOKEN: ${{ github.token }}
        # 'enforce' (the default when the variable is unset) lets this workflow retry and comment on PRs.
        # Any other value is shadow mode, which only reports the decision; PR runs are then not retried automatically.
        CI_PR_ANALYSIS_MODE: ${{ vars.CI_PR_ANALYSIS_MODE || 'enforce' }}
      steps:
        - name: Download CI analysis files
          id: download-analysis
          uses: actions/download-artifact@v8.0.2
          with:
            name: ci-analysis-output
            path: ${{ runner.temp }}/proposal
        - name: Checkout trusted analyzer
          uses: actions/checkout@v7.0.1
          with:
            persist-credentials: false
            sparse-checkout: |
              .github/workflows/analyze-ci-failure-publish.sh
              global.json
              NuGet.config
              tools/AnalyzeCiFailure/
              tools/Aspire.TestTools/
            sparse-checkout-cone-mode: false
        - name: Set up analyzer SDK
          uses: actions/setup-dotnet@0f4a354dd5547a28c70b7853dbd95d5b67886e73 # v6.1.0
          with:
            global-json-file: global.json
        - id: download-evidence
          uses: actions/download-artifact@v8.0.2
          with:
            name: ci-failure-evidence
            path: ci-failure-analysis/evidence/
        # GitHub files a check run created with GITHUB_TOKEN under an arbitrary GitHub Actions workflow on the commit
        # and ignores its details_url. An app token gives the check run aspire-repo-bot's own check suite and keeps the
        # link to this run. The analyzer falls back to GITHUB_TOKEN when no token is minted, such as on forks.
        # https://github.com/orgs/community/discussions/24616
        - name: Mint check run token
          id: checks-token
          continue-on-error: true
          uses: actions/create-github-app-token@f418cff399f7aef4c2f0ad47e25ca7a6abbdd6fc # v3.4.0
          with:
            client-id: ${{ secrets.ASPIRE_BOT_APP_ID }}
            private-key: ${{ secrets.ASPIRE_BOT_PRIVATE_KEY }}
            owner: microsoft
            repositories: aspire
            permission-checks: write
        - name: Publish analysis history and issues, retry the run, or comment on the PR
          id: publish
          timeout-minutes: 120
          env:
            ANALYSIS_DIR: ${{ steps.download-analysis.outputs.download-path }}
            EVIDENCE_DIR: ${{ steps.download-evidence.outputs.download-path }}
            CI_ANALYSIS_CHECKS_TOKEN: ${{ steps.checks-token.outputs.token }}
          run: |
            bash .github/workflows/analyze-ci-failure-publish.sh \
              --repo "$GITHUB_REPOSITORY" \
              --evidence-dir "$EVIDENCE_DIR" \
              --github-output "$GITHUB_OUTPUT" \
              --analysis-dir "$ANALYSIS_DIR"
        - name: Upload publication recovery diagnostics
          if: always() && steps.publish.outputs.recovery_dir != ''
          uses: actions/upload-artifact@v7.0.2
          with:
            name: ci-failure-recovery-publication-${{ github.run_id }}-${{ github.run_attempt }}
            path: ${{ steps.publish.outputs.recovery_dir }}
            if-no-files-found: ignore
            retention-days: 7
        - name: Upload publication decision summary
          if: always() && steps.publish.outputs.diagnostics_dir != ''
          uses: actions/upload-artifact@v7.0.2
          with:
            name: ci-failure-diagnostics-publication-${{ github.run_id }}-${{ github.run_attempt }}
            path: ${{ steps.publish.outputs.diagnostics_dir }}
            if-no-files-found: ignore
            retention-days: 7

steps:
  - uses: actions/download-artifact@v8.0.2
    with:
      name: ci-failure-evidence
      path: ci-failure-analysis/evidence/

post-steps:
  - name: Upload CI analysis files
    uses: actions/upload-artifact@v7.0.2
    with:
      name: ci-analysis-output
      path: /tmp/gh-aw/agent/proposal.json
      if-no-files-found: error
---

# Analyze CI Failure

Analyze the failed workflow run in **microsoft/aspire**. Determine the current failure mechanism, classify the evidence, and write the analysis files. The run scope is derived from the trusted workflow path, `event` and `head_branch`; never infer or change it from associated PRs. The main scope also covers CI pushes to `release/*` servicing branches: there, "main" in the rules below means the run's own branch, and cause issues name that branch.

## Read the prepared evidence

Read `ci-failure-analysis/evidence/analysis-summary.md`, then the complete `ci-failure-analysis/evidence/history/cause-index.json`. The early preview is not the complete history. Each indexed `file` points to the full original record, including occurrences, diagnostics, keyless infrastructure causes, and opaque legacy labels.

`ci-failure-analysis/evidence/collection-outcome.json` records collection problems and known progress. It is diagnostic context, never publication authority.

Use `ci-failure-analysis/evidence/evidence.json` as the authoritative run, job and structured-test inventory. Exact `name` values identify observations; `display_name` and summary previews are bounded/redacted presentation only. Do not truncate raw names, strip parameters, normalize methods, or split opaque legacy labels on `/`. All GitHub IDs are canonical decimal strings, never JSON numbers.

Read the bundle jobs, including failed and skipped steps. Classify the current failing operation before comparing history. A job name describes what the job intended to run, not what failed. A prerequisite download returning HTTP 504 and curl exit 22 while tests were skipped is infrastructure failure, not a flaky test.

Missing logs are a collection problem, not evidence of a known test failure. Use fetch diagnostics, annotations, and structured results; never substitute a prior cause's diagnostic for missing current evidence. Do not infer failed tests from logs.

Job-log attachments contain sanitized focused excerpts, not complete logs. Inspect the available excerpt and other collected diagnostics. If the diagnostic or final test summary is absent, report the limitation of the prepared evidence; absence from an excerpt does not show that the full log lacks a diagnostic or that no failure occurred.

Follow prerequisite failures upstream instead of using a downstream missing-artifact or packaging symptom as the cause. Log-only failures remain job diagnostics, not structured test observations.

A job's `runner_failure` records a confirmed hosted-runner-loss annotation. Missing results from that interrupted job do not invalidate the other jobs' observations. Classify a confirmed runner-loss job with no observed test failures as `transient-infra` and cover it with an infrastructure cause. If results were captured, retain and classify those observations using their actual diagnostics.

The summary groups exact diagnostic records and lists every member ref to make shared fixture failures visible. A large group is not automatically infrastructure: establish its mechanism, retain every observation, and do not invent independent flaky causes for a shared environment failure.

## Classification rules

- **`transient-infra`**: infrastructure outside the author's control. Examples include network/DNS/SSL failures, HTTP 5xx prerequisite downloads, registry rate limits, runner failures, NuGet feed failures, Git transport errors, and Windows process initialization errors (`0xC0000142`, `-1073741502`). Consult `eng/test-retry-patterns.json` through the prepared evidence.
- **`flaky-test`**: a test actually ran and failed, with independent transient/timing/environmental evidence in current trusted structured diagnostics. For PR scope, unchanged files are an indicator, not proof. Main scope also requires independent transient evidence. Missing logs, skipped tests, a matching job name, or an exit code do not establish flakiness.
- **`code-issue`**: deterministic PR-caused compilation, test, API compatibility, lint, or formatting failure. This classification is valid only for pull-request scope. Link the diagnostic to changed code.
- **`main-repository-breakage`**: deterministic compilation, test, API compatibility, lint, formatting, or semantic merge failure on main. It is not infrastructure merely because it is unrelated to the triggering merge.

For main, investigate every candidate merge since the last successful main run. Name a causal PR only when current diagnostics and changed code provide direct evidence and candidate history is a complete `ahead` comparison. Identical, behind, diverged, malformed, or incomplete comparisons are non-attributable: do not name any PR as causal, including the triggering merge.

Use overall verdict `transient-infra` when every job and test observation is infrastructure-caused; `flaky-test` when failures are all transient and at least one is flaky; `code-issue` when all failures are PR-caused; `main-repository-breakage` when all are deterministic main failures; otherwise `mixed`. For pull requests, the publisher automatically retries only `transient-infra` and `flaky-test` verdicts; for main, it retries only `transient-infra`. Never label a deterministic failure transient, or a flaky test infrastructure, to obtain a retry.

A single job can contain a deterministic failure and a flaky test. Classify the job by the deterministic failure, include the flaky observation and cause, and use `mixed` so neither is omitted.

## Match prior causes by mechanism

For tracked failures (`flaky-test`, `infra-failure`, `main-repository-breakage`), inspect relevant full prior records. Retrieval hints do not establish identity or exclude other records.

Reuse an existing cause ID only when category, failing phase, and current diagnostic agree. A shared method, job, or shard name does not establish a shared mechanism. One mechanism can cover several tests; one method can have different causes. A skipped test cannot match an earlier test assertion.

Cause IDs describe the failure mechanism, not a platform, shard, job, or test label. A shared timeout symptom across platforms does not establish a common mechanism, and a platform difference alone does not establish distinct causes.

For hook or resource-readiness timeouts, inspect the captured last state and earlier launch, build, resource, and transport diagnostics. A canceled launch, a resource reporting `FailedToStart`, and an AppHost whose startup never completed are different observations behind the same timeout wrapper. Do not merge them without evidence of a shared mechanism.

Differences only in timestamps, IDs, ports, or elapsed times do not establish different mechanisms.

When a mechanism matches a stored cause, use the `existing` cause variant with its `id`. Its type and stored descriptive fields are publisher-owned. Scalar `test_name` in history is opaque legacy descriptive metadata. Do not track PR code issues as recurring causes.

## Write the decision-only proposal

Always write only `/tmp/gh-aw/agent/proposal.json`:

```json
{
  "schema_version": 1,
  "run": {"repository": "microsoft/aspire", "id": "12345", "attempt": 1},
  "summary": "`DebuggerTests.AttachesToProcess` timed out waiting for the debug adapter",
  "jobs": [
    {
      "job_id": "67890",
      "classification": "flaky-test",
      "reason": "Intermittent timeout",
      "error_excerpt": "Timed out after 00:02:00 waiting for the debug adapter to attach"
    }
  ],
  "tests": [
    {
      "ref": "test-1",
      "classification": "flaky",
      "reason": "Independent evidence of intermittent behavior"
    }
  ],
  "causes": [
    {
      "kind": "existing",
      "id": "test-timeout",
      "job_ids": ["67890"],
      "test_refs": ["test-1"],
      "reason": "The current failed phase and diagnostic match the recorded mechanism."
    }
  ]
}
```

- Copy only the repository/run/attempt identity, job IDs and test refs from the bundle. Attempts are positive integers; IDs are canonical decimal strings.
- Include every trusted job and structured test ref exactly once, with no omissions, additions or duplicates. Multiple executions stay separate even when names and diagnostics agree.
- Test classifications are `flaky`, `code-issue` or `transient-infra`; job classifications follow the rules above. Preserve infrastructure-caused fixture failures as test observations rather than omitting them or labelling them flaky. Each infrastructure test must belong to an infrastructure job covered by an infrastructure cause; that job-level cause covers its observations without test refs. Reasons are single-line, at most 500 characters.
- Do not repeat names, PR/scope/URL metadata, timestamps, overall verdict or redundant cause IDs. Validation derives the verdict and binds all collected facts without changing the proposal.
- Optionally set `summary` to one line, at most 200 characters, stating what failed (for example the failing operation or test and its error). It appears in pull-request retry and report comments, and in the analysis check run and step summary for both pull-request and main runs. Use inline backticks for types, members, test names, and other code identifiers when useful. Do not use any other Markdown, HTML, links, or mentions. In PR summaries, describe the observed failure without calling the test flaky or assuming the failure is unrelated to the PR.
- Optionally set a job's `error_excerpt` to the key error lines for that job, at most 500 characters, copied verbatim from that job's log or annotations. Excerpts whose lines do not appear in the collected evidence are dropped, so never paraphrase or combine text from different sources.
- Include every distinct supported mechanism in `causes`, even above ten. Scheduled sources use bounded individual-issue batches; main push runs use one aggregate run-level issue above ten. Pull-request runs never write cause history or issues. Use `[]` for PR deterministic-only failures. Cover every tracked job and flaky ref with compatible causes; overlapping compatible coverage is allowed.

## Define a new cause only when no inspected prior record matches

Use this alternative inline in the proposal `causes` array (not a separate file):

```json
{
  "kind": "new",
  "definition": {
    "id": "test-timeout",
    "type": "flaky-test",
    "title": "Intermittent debugger timeout",
    "error_pattern": "Connection timed out"
  },
  "job_ids": ["67890"],
  "test_refs": ["test-1"],
  "reason": "No inspected prior record describes this mechanism."
}
```

- `id` is a lowercase hyphenated slug absent from the collected catalogue. Existing and new are distinct variants; never mix their fields.
- `type` is `flaky-test`, `infra-failure`, or `main-repository-breakage`. Never create a PR code-issue cause.
- `title` is a single-line description of at most 238 characters.
- Flaky causes reference the exact bundle-local `test_refs` classified flaky, sharing the same mechanism. Each referenced test belongs to a claimed job, and every claimed job contains a referenced observation. Infrastructure/main causes use an empty `test_refs` array.
- `error_pattern` is a verbatim, contiguous excerpt of the most specific observed diagnostic from one current evidence field or log for the claimed jobs or tests, up to 500 characters, optionally LF-delimited. Prefer the underlying error or failing operation over a generic timeout or exit-code wrapper. Preserve wording and line breaks; do not add ellipses, placeholders, paraphrases, commentary, diagnosis, or attribution. Choose a shorter excerpt to omit volatile values. Put explanations in `title` or `reason`. Do not include styling/unsafe controls.
- `job_ids` is a nonempty array of unique trusted string IDs, never names. Infrastructure/main causes require compatible classifications.
- Do not include `occurrences`, issue links or other publisher-owned fields. No transient refs, all-source lists or artifact IDs enter durable history.

Do not merge distinct mechanisms or omit observations to reduce issue count. A single compatible cause may cover several tests.

## Request effects

Always emit exactly one `publish-data` safe output with `run_id`, including code-issue verdicts and closed/locked PRs. Include `pr_numbers` only when trusted context contains a subject PR; omit it for main runs rather than sending an empty string. For pull requests the application decides from the validated verdict whether to retry the failed jobs, and posts a retry or final report comment; pull-request runs never write recurring history or cause issues. Main reports use cause issues, not PR comments, and the application retries a main run up to twice only for a `transient-infra` verdict, recording history and cause issues only once the run is not retried. Main cause issue titles and bodies derive from trusted context, not agent attribution; only `summary` also appears in the main check run and step summary. Publication rechecks open/unlocked PR state and the run attempt immediately before PR-directed effects.

Do not call GitHub MCP/API tools, post comments, or request reruns directly. All needed evidence is already prepared; deterministic validation, history, issue updates, retries, and PR comments belong to the application.
