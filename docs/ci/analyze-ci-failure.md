# Analyze CI failures

The CI analyzer collects bounded evidence, asks Copilot for classification
decisions, and independently validates those decisions before publishing.
**The agent matches mechanisms; the publisher owns durable history and issue
destinations.** A proposal or file claiming to be validated grants no authority.

## Components and trust boundaries

```text
Trusted collection → evidence.json + diagnosis context
                           ↓
                       agent → proposal.json
                           ↓
Trusted publisher → pure validation → fresh history/destination checks → effects
```

The implementation is in `tools/AnalyzeCiFailure/`:

- `Models/` groups related data types without changing their `AnalyzeCiFailure`
  namespace. `TransientContracts.cs` defines strict versioned evidence and
  proposal transfers; `CollectionModels.cs` contains evidence-collection requests
  and results, shared analysis progress and invocation outcomes;
  `EvidenceContracts.cs` contains read-only upstream views
  and compatible publication projections. `PriorContextContracts.cs` keeps
  tolerant historical discovery views, while `RunSummaryContracts.cs` defines
  persisted run summaries. `ValidationModels.cs` holds internal accepted values,
  `EvidencePaths.cs` holds local paths, and `AnalysisVocabulary.cs` preserves
  explicit enum wire names. These roles remain distinct despite sharing a
  directory.
- `Infrastructure/` contains the analyzer's GitHub metadata/error adapter,
  exact upstream ID decoding in `GitHubJson`, Git commands,
  and `AnalyzerCommandExecutor`, which binds command context and reports
  sanitized analyzer errors. Git commands use `Aspire.TestTools.ProcessRunner`,
  which terminates a running Git process tree and waits for Git to exit on cancellation.
  GitHub API requests use the source-linked `Aspire.TestTools.GitHubApiClient`.
  Cause-issue discovery, PR
  actionability, and analysis-comment matching remain analysis policy in
  `AnalysisPublicationQueries`, alongside the publisher rather than transport.
- `AnalysisCommands` registers commands, resolves input paths and owns short
  invocation lifetime boundaries. `EvidencePreparation` sequences collection
  and replay, while `EvidencePackageStore` reads validated inputs and writes or
  invalidates generated evidence views. Neither calls back into CLI registration.
- `GitHubActionsIntegration` writes output batches and optional step summaries,
  and interprets completion job results. `CiRetryPolicy` decides PR and main
  retries from the validated verdict. `WorkflowRunEffects` holds the shared live
  run checks and failed-job rerun request. `PullRequestEffects` performs PR
  fresh-state checks, reruns and comment upserts, `MainBranchEffects` checks that
  a main run is still current before retrying it, and `PullRequestFallback`
  retries or reports PR runs without a published analysis decision. Invocation directory announcements and inline
  error annotations remain at their existing lifetime/error boundaries.
- `WorkflowRunEvidenceCollector` acquires external data and parses selected test
  artifacts. It is single-use, including after failure or cancellation.
  Caller-owned `AnalysisProgress` and `InvocationCapture` retain established
  facts and partial captures across failures.
- `CauseHistoryStore` owns the history branch, fresh checkout, record layout,
  and commit/push receipts. The publisher owns occurrence and merge policy:
  occurrences are persisted before issue effects and resolved links afterward.
- `PriorCauseCatalogue` indexes historical records without I/O.
  `TestResultArtifacts` selects artifact expectations and allocates budgets;
  `TestResultArchiveExtractor` owns bounded ZIP validation and extraction.
- `TestFailureReader` parses TRX/Mocha data and deduplicates copied executions.
  Raw diagnostics are compared before sanitization or truncation.
- `WorkflowFailureDiagnosisContextBuilder.Build` projects captured in-memory
  facts into the agent summary and complete historical catalogue. It performs
  no filesystem, network or clock reads. Diagnostic JSON is parsed during
  acquisition; full historical attachments retain their original bytes.
- `AnalysisValidator.Validate(evidence, proposal, expectedRepository)` binds
  decisions to immutable evidence and derives the uniquely permitted verdict.
- `AnalysisPublisher` first decides the retry for main runs. A main run that is
  not retried has its history and destinations checked, occurrences recorded,
  issues published and issue links recorded; a retried run, or an attempt
  superseded by a newer attempt, leaves that to the next attempt. PR runs only
  retry or comment through `PullRequestEffects`,
  using accepted facts and fresh PR state; they never write history or issues.
- `PublicationEvidenceProjection` maps collected tests to publication-compatible
  evidence for validation. `MarkdownFormatting` handles code spans and
  indentation; it does not redact secrets.

All three privileged checkouts use trusted analyzer sources, never failed-PR
or agent-written code. The collection artifact is downloaded independently of
the proposal artifact. Publication validates again in its own process.
Paginated GitHub records must be objects; malformed rows fail explicitly rather
than becoming successful "no work" or "no matching issue" results.

### GitHub transport and credentials

The analyzer uses one shared HTTP client per invocation rather than launching
`gh api`, `gh issue`, or `gh pr comment` for each request. The existing static
`Aspire.TestTools.GitHubCli` and `GitHubActionsApi` facades remain CLI-backed for
their other consumers; this migration does not change those tools.

Authentication is lazy: `GH_TOKEN` takes precedence over `GITHUB_TOKEN`. When
neither is present, the client can retrieve the current github.com credential
once through `gh auth token`. Tokens remain in memory and never enter command
user-visible output, diagnostics or artifacts. An explicitly supplied token that fails
authentication does not fall back to another identity. Replay, validation and
help perform no credential lookup. The default client explicitly supports
github.com only; a different configured host is rejected rather than silently
receiving a github.com credential.

JSON reads follow same-origin `Link` pagination, retaining comparison metadata
and accepting a short page with a next link. The aggregate response is bounded
to 16 MiB and 1,000 pages. Signed log/artifact redirects require HTTPS and never
receive API credentials outside the API origin. Operation deadlines cover
response bodies as well as headers. Transient GET responses have at most three
attempts; a server-requested wait over five seconds fails instead of retrying
earlier than GitHub permits.

Log acquisition reads at most 10 MiB per job, then stores sanitized focused
excerpts rather than complete logs. Acquisition errors and truncation are
recorded; an excerpt that omits a diagnostic or final summary is a collection
limitation, not evidence that the full log contains no diagnostic. HTTP errors
expose the method, API path and status, not response bodies, authorization
headers or signed queries.
Artifact limits apply to actual received bytes, including partial files from
failed downloads, in addition to metadata and extraction checks.

Issue/comment creation validates returned JSON IDs and `html_url` values.
Label additions use the additive endpoint so operator labels survive updates.
Mutations are never automatically retried: a lost or invalid response records
an unknown receipt and preserves the existing publication recovery behavior.
Internal progress uses the nullable `HasRelevantFailures` flag; its external
name remains `has_work` (`HAS_WORK` / `has-work` at Actions boundaries).
Unknown means admission and failed-job discovery have not completed; false
means no relevant failures; true means relevant failures were discovered even
if a later phase fails. Readiness is a separate fact. Replay copies decoded run
facts and sets this flag before validating the bundle, so true in a failed
replay does not authorize its input.

Internal names do not change JSON fields, CLI arguments, artifact filenames
or status meanings. `NormalizedJsonNumber` represents mathematical JSON-number
equality in tolerant historical comparisons, not validated GitHub identity.
Upstream IDs still use separate exact-integer decoding. An `AnalysisOutcome` of `ready`
means evidence is ready, not that publication happened.

Git history still uses `git` and the existing `gh auth git-credential` helper.
The HTTP migration removes process-per-API-call overhead, not the separate Git
authentication dependency.

## Workflow-specific conventions

`Workflows/IGitHubWorkflowConventions` is the code-level extension point for a
GitHub workflow. `AspireCiWorkflowConventions` owns the current CI workflow's
path, aggregation-job recognition, step names, test-job naming patterns,
artifact-name construction and interrupted-execution rules. The collector
calls `DescribeTestArtifacts` once per actionable job. It returns one
`TestArtifactExpectation` per expected artifact, so a job can produce several explicitly
named artifacts. Each archive can also contain multiple TRX files, including
different target frameworks. Selection and availability checks use every
job/artifact expectation; finding one artifact cannot satisfy another.
Scheduled workflows are declared in the embedded catalogue
[`Workflows/scheduled-workflows.json`](../../tools/AnalyzeCiFailure/Workflows/scheduled-workflows.json)
rather than in per-workflow classes. It covers the test workflows (Outerloop,
Quarantine, daily smoke, deployment) and the scheduled automation workflows
(API and ATS diffs, manifests, dependency and model updates, cleanup, cache,
locker, backmerge, actionlint). Each entry gives the workflow path, its
display name, a `titleTag` for issue titles, optional non-gating jobs, and one
of these test-job kinds:

| `testJobs.kind` | Recognized job | Expected artifact |
|---|---|---|
| omitted | none; diagnosed from jobs and logs | none |
| `reusable-run-tests` | `<jobPrefix> / <project> / <project> (<runner>)` from `run-tests.yml` | `logs-<project>-<runner>` |
| `matrix-job-artifact` | `<jobName> (<key>)` whose `<testStepPrefix>…` step concluded | `<artifactPrefix><key>` |

`AspireScheduledWorkflowConventions` applies an entry. Outerloop uses
`reusable-run-tests`; a runsheet upload or a nested CLI archive build is not a
test job, and logs are optional when every test-execution step was skipped.
Archives containing `ignore-test-failures.marker` leave test evidence
unavailable rather than attributing a failed job to non-blocking test outcomes.
Deployment and daily-smoke use `matrix-job-artifact`, so setup failures before
the test step use job/log evidence instead. Quarantine has no `testJobs` because
known quarantined test failures are deliberately non-gating; actionlint has no
structured tests. Best-effort deployment subscription provisioning is listed in
`nonGatingJobs`. A malformed catalogue fails every invocation rather than
silently dropping a workflow.

Evidence policy is separate from the result format:

| Policy | Download resource limits | Missing or unreadable results |
|---|---|---|
| `Required` | Reserved first | Test evidence unavailable |
| `OptionalDiagnostics` | Remaining capacity | Absence or acquisition failure is diagnostic-only |
| `RequiredForInterruptedExecution` | Remaining capacity | Test evidence unavailable, including omission due to limits |

For C# jobs, `AspireCiWorkflowConventions` keeps the expected logs artifact
identity but uses `OptionalDiagnostics` only when a completed job concluded
with `failure`, `cancelled` or `timed_out` and the step metadata confirms
testing never started. All four execution steps from
`.github/workflows/run-tests.yml` must be present, completed and skipped, with
at least one step that failed, was cancelled or timed out before the first
execution step. A later log upload failure does not invalidate that proof.
All step statuses, conclusions and source numbers must be known and consistent.
Unknown or absent metadata, renamed or missing execution steps, and any
non-skipped step that is unnamed or matches the test-execution naming pattern
(including additional steps) still require TRX. Cancellation or timeout during
test execution requires TRX just like any other non-skipped test execution.
`artifact-plan` diagnostics expose `results_required` independently of the
producer identity. Current-attempt filtering and run/SHA validation still apply
to optional diagnostic archives; stale uploads cannot contribute observations.

These are inherited safety limits, not financial or analysis quotas: at most
20 selected artifacts, 100 MiB per archive, 1 GiB cumulative downloaded archives,
10,000 ZIP entries per archive, and 1 GiB cumulative expanded result data.
Required evidence is selected first. In the remaining capacity, results needed
to establish an interrupted execution's outcome take precedence over optional
diagnostics, followed by deterministic job-name/artifact-ID ordering.
Exceeding a limit cannot turn incomplete required evidence into an empty
successful result.

Artifact selection, acquisition and report parsing proceed independently.
Missing or malformed required results leave the inventory explicitly unavailable
and block publication, but successfully captured observations remain in the
bundle and summary. A malformed file does not discard other files in its archive,
and conflicting copies exclude that execution rather than unrelated failures.
Failed downloads and failed extractions consume the same shared budgets as
successful acquisitions.
TRX reports are processed across all selected archives; copied executions are
deduplicated only within the same producing job and execution ID, with matching
raw diagnostics. Distinct target-framework executions remain distinct.
Mocha failures are matched individually against completed tests: a hook or
blocking browser-session failure does not discard other completed assertions
in the same report. Excluded hook/harness entries remain bounded, redacted
diagnostic context in `diagnostics/job-<id>-mocha.log`; they do not become failed
test references or turn passing tests into failures. Their job-level publication
policy is tracked separately in [#21468](https://github.com/microsoft/aspire/issues/21468).
Each job retains complete diagnostic entries up to 65,536 Unicode code points,
plus one notice counting omitted entries. Retained entries are redacted once;
after the buffer fills, additional entries are counted but not redacted or retained.
Completed test failures are still collected after the diagnostic limit is reached.
Format alone does not determine whether evidence is required.

Setting-key redaction uses non-backtracking matching to keep processing linear
even for long prefixes. Secret values are redacted before display truncation,
without imposing a maximum length on recognized setting keys.

Artifact collection and parsing diagnostics include the canonical run URL,
attempt, workflow path, processing stage, and relevant job/artifact names.
Parsing errors additionally identify artifact ID and result file; conflicting
execution errors identify the job, execution and source artifacts. Text stays
bounded, redacted and inert in workflow logs, and the same failures are captured
in the collection problems. An artifact-acquisition setup failure or unexplained
required-result absence leaves evidence unavailable, never complete merely
because no reports were read.
Result-file names in diagnostics are generated safe extraction names, not
original ZIP-entry paths; the artifact ID identifies the archive to inspect.

To analyze another scheduled workflow whose jobs fit a catalogued kind:

1. Add an entry to `scheduled-workflows.json`. Its `name` must equal the
   workflow's `name:`.
2. Add the same name to both lists in `.github/workflows/analyze-ci-failure.md`
   (the `workflow_run.workflows` trigger and the scheduled admission
   `contains(fromJSON(...))` condition), then regenerate the lock with the
   repository-pinned gh-aw compiler. gh-aw frontmatter cannot read the catalogue;
   `AnalyzeCiFailureScheduledWorkflowCatalogTests` fails when the catalogue, the
   two lists, or the workflow display name disagree.
3. Remove any in-pipeline failure reporter from the source workflow and add a
   watchdog entry with the same `titleTag` in
   `.github/workflows/monitor-scheduled-workflows.config.json`, so the analyzer
   is the only issue filer and the watchdog backstops startup failures,
   timeouts and runs that were never analyzed.

Scheduled entries support only `schedule` runs on main. CI is analyzed for
pushes to `main` and to `release/*` servicing branches; both use the main scope
(serialized analysis, retry policy, cause issues), with branch history,
staleness and the issue's branch lines taken from the run's own branch. Branch
history searches the failed run's workflow ID for successful runs on that
branch with the same event (`push` for CI and `schedule` for scheduled
workflows). Dispatch-triggered source runs and other branches remain
unsupported. Workflows and branches share the repository's cause-history
branch, so one cause seen on main and a servicing branch is tracked in one issue.

### Cause issue titles and bodies

Cause issue titles start with a bracketed tag naming the source workflow:
`[CI]` for main and pull-request CI runs, `[CI release/13.2]` for a servicing
branch, and the catalogue `titleTag` for scheduled workflows, such as
`[Outerloop]`, `[Quarantine]`, `[Daily Smoke]`, `[Deployment E2E]` or
`[actionlint]`. A run-level aggregate issue uses the same tag. The
**Build Information** section starts with the run link, then
`Workflow: [<name>](<runs page>) (<path>)` and, for branch runs,
`Affected branch: <branch>`; the occurrence table lists each failing run.
Titles are display-only: issues are matched by the `ci-failure-cause` marker
and the stored issue URL, so issues filed under the earlier `[CI Failure]` and
`[Main CI Failure]` prefixes keep receiving occurrences. A non-main title is set
when the issue is created; a main-repository-breakage title is refreshed on each
update.

A workflow whose jobs fit no catalogued kind needs a new kind, or its own
`IGitHubWorkflowConventions` implementation selected explicitly from verified
workflow paths in `WorkflowRunEvidenceCollector`. There is no runtime plugin
discovery or agent-controlled loading. Return an empty list only for jobs
without supported structured evidence; reject malformed recognized jobs with a
useful bounded diagnostic, and preserve the collected job name in every plan.

Automatic analysis listens for failed CI attempts 1–3 and all failed scheduled
attempts of Outerloop, quarantine, daily CLI smoke, deployment E2E and actionlint
update workflows on main, retaining the triggering run and attempt. Outerloop's independent
automatic rerunner can create subsequent attempts while analysis is queued;
each failed attempt can therefore be analyzed. These workflows have no parallel
generic failure reporter. Scheduled issues retain `automation-broken` and
workflow-specific area labels; observed tests also retain `failing-test` triage.
Labels are additive. Main-scope scheduled causes retain their diagnostic title
and pattern instead of being rendered as a generic main-push breakage.

The scheduled-workflow watchdog backstops source startup failures/timeouts and
failed analyzer `workflow_run` executions. A missing required test artifact
produces a limited report and fails the completion check after diagnostic uploads,
making it visible to that reporting-infrastructure backstop without inventing a
signature. Scheduled analysis blocked by the daily AI credits guardrail also
fails the completion check after collection instead of silently skipping publication.
Threat detection uses strict failure handling for scheduled sources, so a detector
outage or unreadable verdict cannot leave publication skipped behind a green run.
Other source events retain the existing warning policy.
The watchdog also checks delivery: a failed scheduled source run with no
`runs/<run-id>.json` record on the history branch six hours after it completed
is reported on a per-workflow "Failed scheduled runs were not analyzed" issue.
Manual analyzer executions are not in its watch query, but a manual analysis
that publishes the run satisfies the delivery check.

Run/attempt/repository verification, artifact run/SHA checks, resource limits, safe ZIP
extraction, supported parsers, strict validation and effect gates stay in common
code. Workflow conventions cannot disable those checks. Artifact-to-job
association still relies on producer naming contracts; this seam does not add
a producing job ID to GitHub artifact metadata.

## Transient contracts

### Storage ownership and job handoffs

Only the Git branch `memory/ci-failure-analysis` is durable application history:
`causes/<id>.json` and `runs/<run-id>.json`. Collection and publication run on
different hosted runners and read the history independently.

Each invocation produces its own outputs:

```text
evidence/   Collected facts, agent summary, historical causes and diagnostics
replay/     Regenerated views of saved evidence
recovery/   Diagnostics retained when collection or publication has problems
diagnostics/ Decision summary for every outcome, including no-work and success
scratch/    Temporary working files; removed when the command finishes
```

Evidence, replay, recovery and diagnostic outputs remain available after the command exits.
Local callers can save them for investigation and remove them when no longer
needed. Each invocation leaves previous outputs unchanged.

Collection uploads `ci-failure-evidence`. The agent downloads it and uploads
`ci-analysis-output` containing `proposal.json`. Publication downloads the
evidence independently of the proposal. Recovery is never an input to
publication or rerun authorization.

The separate diagnostic artifact explains collection and publication decisions,
including job selection, PR association, artifact acquisition, evidence completeness
and log truncation. It includes stage durations and publication receipts identifying
confirmed history pushes and issue/comment operations. An unknown receipt means
the tool could not confirm the remote result; it is not proof that no effect occurred.
Diagnostics never authorize publication or retries.

Running progress is written to stderr and flushed to `diagnostics/progress.log`
before the final `summary.json` exists. Stdout retains its existing path outputs.
The trace names each phase, records stage durations and activity outcomes, and
reports sanitized problems without dumping captured payloads, subprocess arguments
or environment variables. Collection errors also name the failed operation:

```text
[time] [jobs] started: Listing workflow jobs
[time] [jobs] Listing workflow jobs failed: gh failed (1): gh: Server Error (HTTP 502)
[time] [jobs] failed: Listing workflow jobs duration_ms=15327
::error::Listing workflow jobs failed: gh failed (1): gh: Server Error (HTTP 502)
```

This is a job-list acquisition failure, not a test-result parsing failure.
Test collection and parsing have their own explicitly named phase. Redirect
stderr to a file to keep the running trace locally. The retained progress file
is capped at 2 MiB; after an explicit truncation notice, progress continues on
stderr. A progress-file write failure emits a warning and diagnostic record
without replacing the original acquisition error. Existing diagnostic-directory
uploads include the progress file alongside the final summary.

Operational failure issues and follow-up comments for main runs use gh-aw's
built-in templates, which link to the analyzer run. The analyzer run identifies its
triggering CI run. gh-aw does not support custom steps in the generated
`conclusion` job, so these reports cannot include a separately validated
source CI run link.

CI uploads diagnostic summaries for successful, no-work and failed invocations
and retains them for seven days. They are redacted and bounded, with omission
counts when detail is dropped. Full upstream responses and subprocess streams
are not diagnostic summaries.

Recovery captures available intermediate data, test reports and error details
for debugging failed, degraded or partially collected analyses. These captures
are redacted and size-limited, so they may be incomplete or unsuitable for
parsing. The recovery manifest identifies retained and omitted files. CI keeps
recovery artifacts for seven days; abrupt runner termination may prevent capture.

Replay (`replay --evidence-dir SAVED_EVIDENCE`) reads a complete evidence package
and regenerates views without modifying the original input. Saved evidence also
supports offline validation. Replay does not resume interrupted collection or
reparse raw test reports; recovery captures are diagnostic material, not
substitutes for a complete evidence package.

| File | Producer | Consumer |
|---|---|---|
| `ci-failure-analysis/evidence/evidence.json` | Collection boundary | Agent, validator, publisher |
| `ci-failure-analysis/evidence/collection-outcome.json` | Preparation and workflow boundary | Diagnostic outcome, not handoff authority |
| `ci-failure-analysis/evidence/analysis-summary.md` | Pure context projection and boundary writer | Agent |
| `ci-failure-analysis/evidence/history/cause-index.json`, `history/causes/*.json` | Complete historical discovery | Agent |
| `proposal.json` in `ci-analysis-output` | Agent | Validator and publisher |

Other captured upstream payloads and focused logs are diagnostic attachments,
not publication authority. Full historical attachments retain their original
contents; the focused preview is never the inventory.
Job-log focusing recognizes Node assertion headers such as
`AssertionError [ERR_ASSERTION]: web entered FailedToStart`, retaining the
failure message before the later generic exit-code annotation. Excerpts remain
bounded and do not independently establish a cause from that assertion.
Explicit failure anchors are selected before generic keyword contexts. Recognized
passing Mocha result lines are not failure anchors, even when their names contain
"failed". Selected context is rendered in source order within the 150-line focused
budget.

The versioned contracts use canonical positive 64-bit decimal **strings** for
GitHub IDs. Attempts are positive 32-bit JSON integers. Decoding rejects unknown
or duplicate decoded properties, missing required members, null collections,
invalid enums, malformed Unicode and noncanonical IDs. This is intentionally a
transient compatibility break: old multi-file proposals, scalar cause proposals,
shell scalar coercion and jq number-spelling compatibility are not supported.
Durable historical records retain their existing tolerant readers.
New versioned files require valid UTF-8; this does not change historical
record decoding or BOM handling.

### Evidence

The bundle captures repository/run/attempt, event-derived scope, SHA, run URL,
selected failed/interrupted jobs and their steps, structured test availability,
exact test names, opaque local refs, bounded diagnostics, ordered provenance,
prior reusable cause identities, and optional PR/main context.

An optional `runner_failure` job field captures the explicit hosted-runner-loss
annotation only when upstream step metadata also records an interrupted
`in_progress` step. A workflow-emitted matching annotation on a normally
completed job is diagnostic-only, not authority to excuse missing results.
Only this known interruption explains the absence of that job's
results; missing artifacts or unfinished steps alone do not. Existing malformed
or unreadable results are still acquisition problems, including expired or
ambiguous artifacts from that attempt. Ambiguous producing job names cannot
borrow another job's runner-loss annotation. Available observations
from interrupted jobs are retained. A confirmed runner-loss job without observed
test failures requires infrastructure classification and a covering cause.

Agent context presents per-job observation counts and groups identical diagnostic
records with all member refs. The complete inventory is unchanged, and different
groups remain separate evidence even when analysis finds a common mechanism.
Neither group size nor missing results establish infrastructure or flakiness.

PR identity is separate from nullable descriptive metadata: a metadata lookup
failure cannot erase a known subject number. Main comparison history retains
its available/incomplete/unavailable state. Incomplete history does not authorize
attribution and projects to null persistent candidate arrays.

Only an execution ID in the same producing job establishes a copied execution.
Copies retain all distinct sources. Identical failures without execution IDs
remain distinct. Stable `(name, job)` ordering precedes local ref assignment.
Publication selects the first source, preserves display-name presentation and
assigns durable `observation-{n}` only to ambiguous failures, using the
one-based index in the entire ordered failure list. Transient refs, artifact
IDs and all-source lists are never persisted.
Raw execution IDs remain unchanged for evidence deduplication. Their publication
projection is separately redacted, stripped of controls and bounded to 500
characters before entering durable run and cause-occurrence records.

### Proposal

The agent supplies schema version, repository/run/attempt identity, one decision
per job and test ref, and every distinct supported cause. Each cause is either:

- `existing`: a catalogue ID, claimed job IDs, test refs and reason;
- `new`: a definition containing ID/type/title/error pattern, claimed job IDs,
  test refs and reason.

There are no copied diagnostics, names, scope/PR/URL metadata, timestamps,
overall verdict, redundant cause-ID array or per-cause files. Reasons are
sanitized into new accepted values and truncated to 500 characters. New cause
title/pattern limits remain 238/500 characters after sanitization. Inputs are
not rewritten. Cause-level rationale is accepted diagnostic context, not a new
durable or rendered field.

Validation requires exact coverage, compatible cause/job/test relationships
and complete recurring-cause coverage. Compatible overlapping causes remain
allowed. Pure infrastructure has verdict `transient-infra`; compatible flaky
failures, optionally with infrastructure jobs, have `flaky-test`. PR
deterministic-only failures have `code-issue`, main deterministic-only failures
have `main-repository-breakage`, and deterministic plus transient evidence is
`mixed`, including mixed observations within one deterministic-classified job.
Unavailable structured evidence cannot authorize publication or reruns.

## Preparation outcomes and failure handling

- **ready**: exit 0, known work, usable bundle and required views written.
- **no-work**: exit 0, known run, no relevant failed jobs.
- **degraded**: exit 0, known work and usable job-level context, but supported
  required test-evidence acquisition/parsing failed; successfully observed
  failures remain available with an explicitly incomplete inventory.
- **failed**: nonzero exit, bounded problems and all facts established so far.
  `has_work` stays true after work discovery even if a later phase fails.

Optional PR metadata, changed-file, annotation and main-comparison failures
retain nonfatal fallbacks. History transport, projection, evidence/view/outcome
writes and cancellation are fatal, never degraded. Failed outcome finalization
is best-effort and must not hide the original error.

The history reader accepts a target branch and defaults to `main` for both
successful-run queries and merged-PR filtering; main comparison applies only to
main runs. This does not add a CLI branch selector.

`collect --github-output FILE` reports known run identity and work status through
GitHub Actions step outputs, including when collection fails. It also emits
`analysis_ready` and `collection_status`. Ready, no-work and usable degraded
preparation return exit 0; fatal collection, output failure and cancellation
return 1.
Local collection and replay use the same exit contract. Exit 0 means diagnostic
preparation completed, not that publication is authorized. Unavailable test
results remain explicit in the bundle and block validation, publication and reruns.
Test-inventory validation errors report expected and proposed decision counts
without copying untrusted test names into the diagnostic.

When test results are unavailable, collection writes `limited-analysis.md` to the
evidence package and, when provided by GitHub Actions, the step summary. This
deterministic report uses validated run identity and fixed problem categories,
not agent-written explanations or upstream diagnostic text. Detailed sanitized
annotations and acquisition errors remain in the evidence/diagnostic artifacts.
The report includes retained structured-failure and confirmed runner-loss counts.
The workflow does not request an AI diagnosis for this limited-evidence outcome.
No causal history, issues or analysis-based PR comments are authorized. In
enforce mode a PR run instead receives the pull-request fallback
described in [Pull-request runs](#pull-request-runs).

Known failure facts remain available to the completion checks.
Secondary output/outcome errors never hide the original collection failure.
`workflow check-completion` checks that known relevant failures reached an
accepted terminal outcome. `workflow require-publication` is an alias using
the same handler. Both interpret upstream job results rather than independently
verifying remote publication effects:

- Invalid `HAS_WORK` text fails.
- True plus `degraded` and successful collection can pass for PR analysis,
  but fails for `SOURCE_EVENT=push` or `schedule`. Neither has an independent
  failure reporter, so a limited report cannot silently consume that signal.
- Otherwise true plus successful publication passes regardless of the
  collection result.
- Otherwise true plus a successful pull-request fallback step
  (`FALLBACK_OUTCOME`) passes with a notice.
- Remaining true cases fail with collection status, collection job result,
  publication job result and fallback outcome in the diagnostic; false or
  absent flags pass.

A failed/cancelled collection or report write does not qualify for the
limited-report exception. The separate publication-success case still applies.
Its checkout, SDK setup and invocation run only when
work was collected, avoiding restore overhead and false alarms on no-work runs.
gh-aw gates publication on detection success. The separate status-only
completion job still runs when the agent or detection is skipped, including
degraded scheduled evidence and blocked scheduled diagnosis. Only PR limited
reports can complete successfully without publication.

## Publication and durable compatibility

The memory branch remains `memory/ci-failure-analysis`, with unchanged
`causes/<id>.json` and `runs/<run-id>.json` paths. New scheduled occurrences add
`run_attempt` and an attempt-specific `run_url`; old records remain readable.
New durable
IDs remain JSON numbers. Existing numeric-token comparison, legacy opaque
labels, unknown-field preservation, issue markers, labels, managed sections and
operator notes retain their established behavior.

Selected existing IDs must still be readable with matching identity/type in
fresh history. A new-ID collision rejects before writes, except a same-run
occurrence with matching identity/type is a replay: retain the stored definition
and first occurrence, then perform normal destination checks. Unselected
malformed historical records remain discoverable without becoming a global
publication gate.

All causes and destinations are preflighted before history pushes or issue
mutations. The two ordinary history pushes still surround issue effects.
An issue failure can therefore leave durable occurrences for a retry; there is
no publication journal or rollback. First-writer-per-cause/run behavior remains,
and current run summaries are still overwritten on publication.

For individual cause issues, a repeat updates the matching open issue. A CI push
or scheduled recurrence after closure creates a fresh issue containing a
`Previous issue:` link; it does not reopen or copy operator notes from the
closed issue. Issue discovery checks the managed occurrence receipt as well as
the current history link, recovering a successful create whose link push failed.
A closed issue already recording the same run is a replay, not a recurrence.
A run whose occurrence time (`--observed-at`, or the run's completion) is at or
before the issue's `closed_at` is also not a recurrence: it failed before the
closure, for example before the fix merged. Publication records it in history
and links the closed issue, without editing, reopening, or filing a new issue.
Replaying an older episode does not rewind the current issue link.
Matching uses managed `ci-failure-cause` identity and compatible cause type;
manually filed `failing-test-signature` issues are not automatically reused.
Test-name equality alone does not establish a shared mechanism.
Locked and duplicate-closed destinations still reject before writes. An
unreadable closed occurrence section rejects rather than guessing whether the
run was already reported. Run identity remains the replay key: later attempts
of the same run retain the first stored cause occurrence and its attempt.

PR runs never write recurring history or cause issues. Main breaks use cause
issues, not comments on a triggering merge PR.
PR-directed effects check fresh open/unlocked state. Rendering retains the
65,000-byte comment budget, issue-body budgets, Markdown inertness, Unicode
handling and secret redaction.

A new cause's `error_pattern` is a verbatim excerpt of one observed diagnostic,
without added ellipses, placeholders or commentary. Prior-cause retrieval uses a
case-sensitive literal substring match against collected diagnostics for its
diagnostic-match hint. This hint neither establishes a match nor rules one out.
Explanations belong in the title or reason.

Cause matching compares the diagnostic and failing phase, not just a shared
test, job or timeout message. For readiness timeouts, inspect earlier diagnostics
and captured last state before treating canceled launch, failed resource startup
and incomplete AppHost startup as one mechanism. Collection and replay project
evidence; they do not rerun the workflow agent's classification.

Structured fixture failures caused by runner infrastructure remain in the exact
test inventory with classification `transient-infra`; they are not omitted or
mislabelled flaky. Each must belong to an infrastructure-classified job covered
by an infrastructure cause. Job-level infrastructure causes cover these test
observations without introducing flaky-test identities into cause history.

### Bounded scheduled publication

Scheduled sources retain individual cause issues above ten signatures. Each
`publish` invocation handles at most ten pending causes. The run record stores
`pending_cause_ids` before issue effects and advances it with confirmed issue
links after a successful batch. An empty set means complete; a nonempty set
returns exit 3 and a pending diagnostic, not publication success.

The existing publication job revalidates the same captured evidence and proposal
for every batch, waits five minutes between batches, and accepts only exit 0 as
complete. The production `analyze-ci-failure-publish.sh` runner allows at most
twelve batches in a two-hour publication step, leaving sixty-five minutes beyond
the eleven pacing delays for execution. This bounds each
batch to at most thirty issue/label mutations and leaves room below GitHub's
[general content-generation limits](https://docs.github.com/rest/using-the-rest-api/rate-limits-for-the-rest-api#about-secondary-rate-limits);
other traffic and endpoint-specific limits can still cause rate limiting.
HTTP errors, including 403/429, stop immediately without retrying mutations.

All supported scheduled reports fail if a destination's managed section or body
budget prevents an occurrence update, including reports with ten or fewer
causes. Small reports retain ordinary occurrence history, not a pending queue;
repair the issue and rerun publication with its original artifacts. Other CI
sources retain their existing warning-only body-update policy.

An exhausted job budget fails explicitly with remaining causes durable. Rerun
the failed publication job with its original retained artifacts to resume.
Interrupted or ambiguous batches recover through issue occurrence receipts,
without creating duplicate issues or reopening completed episodes. Pending
publication rejects changed cause membership; a new diagnosis cannot silently
discard the remainder. Artifact loss requires investigation rather than
reconstructing publication authority from sanitized history.

An operator-cancelled workflow remains `cancelled` under GitHub's platform
semantics, not successful. Its pending set survives; the watchdog deliberately
does not convert operator cancellation into an infrastructure issue.

### Aggregate publication for other CI runs

Other CI runs retain the existing safeguard: above ten causes, all validated
causes remain in history, but publication creates or updates one run-level issue.
The aggregate lists every cause, affected jobs, observation counts, representative
diagnostics and known existing cause issue links. Many tests sharing one cause
do not trigger aggregate mode.

The source-run marker `<!-- ci-failure-overflow:<run-id> -->` identifies the
aggregate independently of its title. The run record stores `overflow_issue_url`;
individual cause `issue_url` values never point to an aggregate. Fresh destination
checks reject ambiguous, locked, malformed or non-automation-owned aggregate
issues before history or issue writes. Reprocessing preserves operator notes
outside managed sections and updates the same issue. Replayed causes render
their first-stored occurrence attribution rather than replacing it with a later
proposal's job membership.

Large reports use numbered, automation-owned managed continuation comments on
that issue rather than omitting causes. Retries discover already-created pages;
obsolete managed pages are marked superseded while retaining operator notes.
Validation and publication use compact aggregate-mode PR comments so an oversized
ordinary comment cannot reject overflow before publication.

## Retry policies

The analyzer is the only automatic retry for failed `CI` runs on pull requests
and `main`. `CiRetryPolicy` decides from the validated verdict, so a retry never
depends on a regular expression matching a log line. The policies differ because
a PR author is waiting on the result, while a `main` failure must stay visible
to the cause history and issues that track it.

| | Pull request runs | `main` runs |
| --- | --- | --- |
| Trigger | `workflow_dispatch` with `scope: pull-request`, sent by `auto-rerun-transient-ci-failures.yml` | `workflow_run` for completed `CI` push runs on `main` |
| Verdicts retried | `transient-infra` and `flaky-test` | `transient-infra` only. Flaky tests are tracked by cause issues instead. |
| Never retried | `code-issue`, `mixed`, `main-repository-breakage` | `flaky-test`, `code-issue`, `mixed`, `main-repository-breakage` |
| Retries per run | 2 (`CiRetryPolicy.MaxPullRequestRetries`) | 2 (`CiRetryPolicy.MaxMainRetries`) |
| Order of effects | Retry or report, with no shared state written | Retry first. History and cause issues are published only when the run is not retried. |
| Freshness checks | The run is the current, completed, failed attempt of `ci.yml`; the PR is open and unlocked and its head still matches the run; no earlier attempt of the run passed | The run is the current, completed, failed attempt of a `ci.yml` push to `main`, and `main` still points at the run's commit |
| No published analysis | `require-publication` retries within the same budget and records that analysis was unavailable | Not retried |
| Concurrency | One group per run, so analyses run in parallel | One shared group, so analyses and retries are serialized |
| Mode switch | `CI_PR_ANALYSIS_MODE`: `enforce` (default), `shadow` or off | None |
| Output | One edited PR comment per run, "Retry Passed" when a retry passes, and a check run (not in shadow mode) | Cause issues, run history, the publish job's step summary, and a check run |

Every published decision is also recorded as a completed `Analyze CI failure`
check run on the analyzed commit, so the verdict, attempt, and retry decision
are visible from the commit and its PR rather than only from the analyzer's
workflow run. The check run's conclusion is always `success`, because it reports
that the analysis completed rather than whether CI passed. The analyzed CI run
keeps its own failed checks, so this check never makes a failing commit look
green, and the publish job only warns when it can't be created. Its
summary links the analyzed CI run and the analyzer run. For PRs it also links
the PR comment, and for `main` it links each cause issue created or updated.
An analysis whose run attempt was superseded by a newer attempt creates no
check run, so it can't hide the newer attempt's decision. This also applies
when the subject PR is unknown, closed, or locked.

Never make `Analyze CI failure` a required check. It's only created when CI
fails, so a required check would leave passing PRs waiting for it.

The publish job creates the check run with an `aspire-repo-bot` installation
token, minted for that job with only `checks: write`. GitHub groups a check run
under a check suite owned by the app that created it, so the check run appears
in its own `aspire-repo-bot` group and its Details link opens the analyzer run.
Every other effect still uses `GITHUB_TOKEN`. When no app token can be minted,
such as on a fork, the check run is created with `GITHUB_TOKEN` instead. GitHub
then attaches it to an unrelated GitHub Actions workflow on the commit and may
ignore its `details_url`, which is why the summary also includes the run links
([community discussion](https://github.com/orgs/community/discussions/24616)).

Because `transient-infra` requires every failed job and test observation to be
an infrastructure failure, a `main` retry needs every failure to be
infrastructure, and one deterministic failure prevents it. GitHub's
`rerun-failed-jobs` endpoint reruns the whole failed set of an attempt, which is
why a partial match is never enough.

A retried `main` run writes no history or cause issues, so a failure that a
retry fixes is never recorded. The next attempt is analyzed again, and once the
retries are exhausted, or the verdict is not retryable, that attempt's causes
are recorded. The `collect-data` job analyzes `main` attempts up to
`CiRetryPolicy.MaxMainRetries` + 1 so the final automatic attempt can be recorded.

When `main` has moved past the failed commit, the newer push already runs CI, so
the retry is skipped and the run's causes are recorded immediately. When a newer
attempt of the same run has started, for example a manual rerun, the retry is
skipped and nothing is recorded, not even a check run, because that attempt's
own analysis records the outcome. This check also applies when the verdict
isn't retryable or the retry budget is exhausted. If the staleness checks or
the rerun request fail, the rerun may not have started, so the run's history
and issues are recorded, the check run reports that the retry didn't complete,
and the publish job fails so the failure stays visible.

[`eng/test-retry-patterns.json`](../../eng/test-retry-patterns.json) lists known
transient failure patterns. It is included in the evidence for the agent to
consult; nothing matches it mechanically. See
[Test failure retry patterns](auto-rerun-transient-ci-failures.md#test-failure-retry-patterns).

## Pull-request runs

Main pushes trigger the analyzer through `workflow_run`. Failed PR CI runs are
dispatched by `auto-rerun-transient-ci-failures.yml` as `workflow_dispatch`
with `scope: pull-request`, because gh-aw strict mode requires `workflow_run`
triggers to list branches. The dispatch is sent by `github-actions[bot]`, which
the frontmatter admits through `bots:`. Collection fails when a
`pull-request` dispatch names a run that is not a PR run.

The repository variable `CI_PR_ANALYSIS_MODE` controls PR analysis:

| Value | Behavior |
| --- | --- |
| unset or `enforce` | The analyzer retries and comments. It is the only automatic retry for PR runs. |
| `shadow` | PR runs are analyzed; the decision is written to the step summary and a notice. PR runs are not retried automatically. |
| any other value, such as `off` | PR runs are not dispatched or retried automatically. |

Main analyses share the `analyze-ci-failure` concurrency group so history and
issue writes stay serialized; the name is stable so queued and in-progress main
runs stay serialized across workflow updates. Each PR run has its own
`analyze-ci-failure-pr-<run id>` group, so PR analyses run in
parallel. That is safe because PR analysis never writes the memory branch,
cause issues or run summaries; it only reads the prior-cause catalogue.

`CiRetryPolicy` retries only `transient-infra` and `flaky-test`
verdicts, at most twice per run (attempts 1 and 2). `code-issue` and `mixed` verdicts are never retried. A retry
shows the agent's summary, and a final report gives the summary when the
failure is not retryable or retries are exhausted. Only a `code-issue` report
also states why it was not retried, because it asks the author to push a fix.

A `flaky-test` verdict is published under the neutral **Test Failures** heading.
The report says whether all suspected causes of failed test observations match
tracked causes or at least one did not match. An infrastructure cause counts
when it covers a job with infrastructure-classified failed tests, but not
when it covers only jobs without failed test observations. The catalogue
tracks causes, not individual tests, so a
match does not establish that a particular test is flaky. Tracked causes still
appear in the details. A retry without an agent summary uses the same cause
wording. If validated causes have tracking issues, a **Cause:** line appears
below the summary or fallback text with links to up to 10 distinct issues.
For a test-failure report or retry with at least one unmatched test-failure
cause, the line is labeled **Partial cause:** instead.
The links in this line and in **Tracked causes** show the current GitHub issue
title and number, or just the number if the title couldn't be fetched within
the shared two-second lookup budget. The analyzer checks that the PR and run
attempt are still current immediately before requesting a retry or, for a
final report, after title lookup and before posting. Issue titles use the same
redaction rules as PR titles: connection-string descriptions are preserved,
but assigned values are redacted.

Each PR run has one analysis comment, which is edited on every attempt instead
of adding a comment per attempt. The comment shows the latest attempt's retry
or report. Its last line links each failed attempt, followed by the retry
attempt while a retry is pending, or the attempt that passed:

```markdown
[Failed CI run (attempt 1)](…/attempts/1) · [Failed CI run (attempt 2)](…/attempts/2) · [Retry (attempt 3)](…/attempts/3)
```

Edits do not notify PR subscribers, so only the first attempt of a run sends a
notification.

Both comment kinds keep their detail in `<details>` sections nested in one
collapsed "Failure details" block, so the comment stays short by default.
Opening that block shows the first non-empty section expanded and the others
collapsed, followed by a note that the analysis is AI-generated. Each section
title includes its entry count, and job names in every section link to the
job's log in the failed attempt:

- **Error messages**: distinct failed-test errors and verified job error
  excerpts, de-duplicated by text. An error shared by several tests or jobs is
  attributed to the first and counted as "and N others". Test errors include
  the first stack frames and captured output when they fit; a test without an
  error message is listed with "no error message" when it has a stack trace or
  output to show.
- **Failed jobs**: each job and its failed step, listed under its
  classification (for example "Test failure" or "Caused by this PR") and reason.
- **Failed tests**: each test and its job, listed under its classification and
  reason. The job is matched by ID because job names are not unique.
- **Tracked causes**: for each previously tracked cause, a link to its issue
  and the most recent occurrences from its history, in the same table format as
  the cause issue.

Jobs or tests that share a classification and reason are listed together under
one reason line, because a single cause often fails many jobs or tests. The
agent's summary can use inline code for identifiers such as
`TestClass.TestMethod`. In summaries and reasons, paired backticks stay code,
other Markdown punctuation is escaped, and `@` mentions, `#` references and
autolinks are neutralized.

Each section lists at most 10 entries, followed by a "Showing 10 of N …" line,
because a broken build can fail every test job with the same error. A comment
that still exceeds the comment budget drops stack traces and captured test
output, and then lists only the leading entries that fit, followed by a count
of the rest. Tests are dropped first, then tracked causes, then error messages,
then jobs. The budget is checked during validation with the longest possible
issue link for each cause, and reserves room for the comment's markers and
attempt links, so a large failure still gets its comment.

The agent's `summary` is sanitized and bounded. It appears in PR comments and
in the `Analyze CI failure` check run and step summary for both PR and `main`
runs, but never in cause issues. A job's `error_excerpt` is kept
only when every nonblank line occurs in that job's captured log or annotations;
otherwise it is dropped with a warning. Each comment starts with two hidden
markers:

```markdown
<!-- analyze-ci-failure run:123 -->
<!-- analyze-ci-failure attempts:1=retried/flaky-test,2=reported/code-issue -->
```

The first identifies the run's comment, and only the bot's comment that starts
with it is edited. The second records each attempt's outcome and verdict so the
attempt links can be rebuilt; an attempt that is already recorded is not
published again. Before any effect the publisher checks that the PR is open and
unlocked, the run belongs to `.github/workflows/ci.yml`, the run attempt is
still current and a completed failure, the PR head still matches the run, and
no earlier attempt of the run passed; stale effects are skipped with a notice.

An earlier passing attempt proves the commit good, so a later failure of that
run can only come from a manual rerun of a passing attempt. Collection skips
such a PR run as `commit-already-passed`, so it gets no analysis, retry or
comment, and the comment keeps recording the passing retry. Other runs at the
same head SHA do not count: a run's test selection comes from its event
payload, so reopening a PR after adding the `run-full-ci` label runs the full
matrix at an unchanged SHA, and an earlier narrower success must not hide those
failures.

When a retried run passes, the `mark-pr-retry-passed` job in
`auto-rerun-transient-ci-failures.yml` runs `workflow pr-retry-passed`. It
replaces the comment's heading with "Retry Passed" and a link to the passing
attempt, keeping the earlier failure's details below, and ends the attempt
links with the passed attempt. It acts only in enforce
mode, for a completed successful `pull_request` run on attempt 2 or later whose
open, unlocked PR already has an analysis comment for an earlier attempt that
has not already recorded a passing attempt. A newer push does not stop it,
because the comment describes this run.

When a PR run in enforce mode has work but no published analysis decision, the
`require-publication` job runs `workflow pr-fallback`, which retries the failed
jobs without a verdict. One condition
covers every unpublished outcome: activation or collection failed, collection
found incomplete evidence, the daily AI credit cap was reached, the agent
failed, or threat detection rejected the proposal or could not run.

gh-aw normally runs a job after the agent only when detection is clean.
`require-publication` opts out with `detection-gate: status-only`, which gh-aw
allows only for jobs that cannot read agent-derived data. The job reads job
results, dispatch inputs and collection outputs, never the agent's output, so a
rejected proposal is never acted on.

The fallback first revalidates the run like the publisher and skips it when the
run is stale, including a manually dispatched analysis of another workflow's PR
run, or the run's comment already records this attempt, because a decision that
was already published stands. When collection failed before resolving the
subject PR, the fallback reads the live run, stops if it is not a PR run, and
resolves the PR the same way collection does; a PR that still cannot be resolved
is left alone with a notice, because a retry or comment needs a PR. Within the
two-retry budget it reruns the run's failed jobs and records in the run's
comment that analysis was unavailable and the jobs were retried, so every
attempt of a run shares one comment. Once retries are exhausted the fallback
records that analysis was unavailable and the run was not retried. A successful fallback, including a
deliberate skip, is an accepted terminal outcome, so the completion check passes
with a notice. A failed rerun or comment fails the job; the completion check
still runs and reports the fallback outcome.

PR runs do not create gh-aw operational issues. The frontmatter sets
`report-failure-as-issue`, `report-failed-jobs`, and the `create-issue`
settings of `report-missing-tool` and `report-incomplete` to
`${{ inputs.scope != 'pull-request' }}`, so the built-in `conclusion` job files
issues for agent failures, failed custom jobs, and the agent's missing-tool or
incomplete reports only for main runs. PR runs are frequent and
partly driven by PR content, and `report-failed-jobs` opens a new issue per run
without deduplication, so PR failures are reported through the PR retry or
comment and the analyzer run's status instead.

The analyzer cannot cover a run whose analysis was never admitted (for example a
skipped activation) or is cancelled. A threat-detection failure leaves the run
unanalyzed, but the `require-publication` fallback still handles it. A failed
`dispatch-pr-analysis` job leaves the PR run without an automatic retry.
The job analyzes attempts up to `CiRetryPolicy.MaxPullRequestRetries` + 1, so the last automatic
attempt still gets a report. Later attempts come from manual reruns and are not
analyzed.

IDs enter HTTP requests as canonical endpoint text, without JavaScript conversion.
Manual workflow inputs use strings.
Repository-controlled high-ID tests cannot prove the fidelity of GitHub-emitted
event expressions or hosted gh-aw runtime decoding.

## Commands and validation

```bash
dotnet run --project tools/AnalyzeCiFailure/AnalyzeCiFailure.csproj -- collect \
  --repo microsoft/aspire --run-id 12345 --run-attempt 1
dotnet run --project tools/AnalyzeCiFailure/AnalyzeCiFailure.csproj -- validate \
  --repo microsoft/aspire --evidence-dir ./downloaded-evidence \
  --analysis-dir ./downloaded-proposal
dotnet run --project tools/AnalyzeCiFailure/AnalyzeCiFailure.csproj -- publish \
  --repo microsoft/aspire --evidence-dir ./downloaded-evidence \
  --analysis-dir ./downloaded-proposal
dotnet run --project tools/AnalyzeCiFailure/AnalyzeCiFailure.csproj -- replay \
  --evidence-dir ./downloaded-evidence
```

`--working-dir`, `--history-dir` and `--observed-at` support local fixtures.
`--working-dir` selects the checkout used by subprocesses.
`--history-dir` optionally selects a new publication history checkout.
`--observed-at` dates new occurrences; it defaults to when the collected run
attempt completed (the attempt's `updated_at`), so publishing an old run later
records when it failed, and to the current UTC time for evidence without it.
The run summary's `analyzed_at` is the current UTC time, or `--observed-at`
when it is passed.
`replay --evidence-dir` regenerates views from an existing bundle into a fresh
invocation's `replay/`, without modifying the saved evidence package.
`collect` requires `--repo` and `--run-id`; an omitted `--run-attempt` selects the
latest attempt. `replay` requires `--evidence-dir` and does not accept repository
or run-selection options. Missing required options fail before acquisition.
`validate` remains a local, no-effect validator. Obsolete `--scripts-dir`,
`--result-file` and the old transient layout are not supported.

Commands that produce outputs print their paths as `workspace_dir`,
`evidence_dir`, `replay_dir`, `recovery_dir` and `diagnostics_dir`. Pass the saved or downloaded
evidence directory explicitly with `--evidence-dir` for replay, validation
and publication. `--github-output FILE` writes step outputs for scripted
invocations; it does not select an evidence output directory.

Local commands create invocation-owned temporary directories; they do not upload
GitHub artifacts or write a `ci-failure-data` directory beside the source.
The workflow uploads the declared evidence path after collection and fails if
that required path contains no files. Recovery and diagnostic uploads use
`always()` and optional-file handling so collection/publication errors retain
available diagnostics without hiding the original failure. Scratch archives and
Git metadata are not part of those uploads.

The workflow invokes C# directly:

```bash
dotnet run --project tools/AnalyzeCiFailure/AnalyzeCiFailure.csproj -- collect \
  --repo "$GITHUB_REPOSITORY" --run-id "$WORKFLOW_RUN_ID" \
  --run-attempt "$WORKFLOW_RUN_ATTEMPT" --github-output "$GITHUB_OUTPUT"
dotnet run --project tools/AnalyzeCiFailure/AnalyzeCiFailure.csproj -- workflow check-completion
dotnet run --project tools/AnalyzeCiFailure/AnalyzeCiFailure.csproj -- workflow pr-fallback \
  --repo "$GITHUB_REPOSITORY"
```

The workflow maps event inputs to explicit command options. Automatic collection
pins the triggering run attempt; manual collection pins `run_attempt` when given
and otherwise selects the latest. The same `collect` command serves local and workflow callers without
reading ambient event/run environment variables.

```bash
dotnet build tools/AnalyzeCiFailure/AnalyzeCiFailure.csproj --configuration Release
dotnet test --project tests/AnalyzeCiFailure.Tests/AnalyzeCiFailure.Tests.csproj \
  --no-launch-profile -- \
  --filter-not-trait "quarantined=true" --filter-not-trait "outerloop=true"
```

Analyzer-owned tests and snapshots live in `tests/AnalyzeCiFailure.Tests/`.
Workflow scenario classes run in parallel, and xUnit runs the tests within a class
serially, so keep Git-heavy scenario classes small enough that no single class
dominates the run. Process startup makes each Git command noticeably slower on
Windows than on Linux, so a publication fixture seeds a fresh `remote.git` with
one `git fast-import` instead of a clone, commit and push. Replays that reuse an
earlier publication's checkout still commit and push from that checkout. Most tests call the production command
entry point in-process with isolated output, working-directory, and environment
overrides and explicit evidence and proposal paths. Validation tests write
versioned inputs before making assertions about the command's diagnostics.
Tests for rendering, artifact selection, and completion policy call the
production helpers directly. A few tests still launch the analyzer as a
subprocess to cover argument parsing and completion-policy environment binding.
GitHub API fixtures serve responses in-process, including
pagination, partial downloads, and publication failures. Local history
scenarios use Git. Two Git command-boundary tests still use Bash to simulate
command failures and cancellation.
Generated Markdown snapshots preserve issue/comment layout and arbitrary
operator notes, so documentation lint excludes those verified outputs.
Generic process/report-reader and selector tests remain in `Infrastructure.Tests`.
Loose workflow inputs select the analyzer test project through
`eng/github-ci/test-trigger-map.yml`.
Compile changes with the repository-pinned gh-aw compiler without changing
action pins. Local tests and compiler output do not validate hosted artifact
transfer, permissions, source provenance or actual publication. Those require
separately authorized workflow execution in an isolated destination.
