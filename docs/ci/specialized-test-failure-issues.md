# Outerloop and quarantine failure issues

Scheduled failures on `main` in `tests-outerloop.yml` and
`tests-quarantine.yml` are reported by
[Analyze CI Failure](analyze-ci-failure.md). The workflows do not also publish
generic per-workflow failure issues.

## Outerloop

Outerloop's gating test jobs supply `logs-<project>-<runner>` archives.
The analyzer selects artifacts inside the triggering attempt's time window,
validates their run/SHA, and binds parsed failures to their producing jobs.
Same-named artifacts from earlier attempts cannot satisfy missing evidence.
CLI archive builds, runsheet uploads and final aggregation jobs are not test
producers.

Results marked `ignore-test-failures.marker` cannot establish a gating test
failure. Missing or unreadable required TRX produces a limited report rather
than a guessed signature; scheduled analyzer completion then fails so the
watchdog can report the evidence problem.

Observed test failures retain `failing-test` triage. Analyzer cause issues also
carry `ci-failure-cause` and scheduled reporting carries `automation-broken`.

## Quarantine

Quarantine intentionally passes `ignoreTestFailures: true` and
`allowZeroTests: true`. Known test failures are non-gating; an empty filtered lane
still requires valid zero-test TRX from the runner's evidence verifier.

A red quarantine job therefore represents infrastructure or evidence-verification
failure, not a new failing-test incident. The analyzer uses failed job steps and
logs, including `Verify test results exist`, without requiring or attributing
quarantined TRX failures.

## Lifecycle and backstops

Distinct validated causes get separate actionable issues. Repeats
update the matching open issue; recurrence after closure creates a new issue
with a previous-issue link. Same-run retries do not reopen closed issues.
Above ten causes, publication continues in paced batches of ten with durable
pending progress. A failed or interrupted batch can resume without duplicating
completed issue creation.

The [watchdog](monitor-scheduled-workflows.md) backstops source startup failures
and timeouts, and separately watches failed analyzer executions. Those
infrastructure trackers retain their own workflow-wide reopen behavior. Source
backstops close on green; analyzer reporting issues require manual closure
because unrelated or no-op successes do not establish recovery.
They are not signature issues. Hosted trigger delivery and a missing
analyzer execution are not established by that failed-execution backstop.
