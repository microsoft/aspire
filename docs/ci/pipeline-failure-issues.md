# Scheduled deployment, smoke and actionlint failure issues

Scheduled failures on `main` in `deployment-tests.yml`,
`tests-daily-smoke.yml` and `update-actionlint.yml` are reported by
[Analyze CI Failure](analyze-ci-failure.md), not by in-workflow reporter jobs.
PR and manually dispatched runs do not enter this scheduled reporting path.

## Evidence and triage

| Workflow | Evidence | Additional issue labels |
|---|---|---|
| Deployment E2E | `deployment-test-results-<shortname>` TRX after the deployment-test step executes; jobs/logs for setup failures | `automation-broken`, `area-testing`, `deployment-e2e` |
| Daily CLI smoke | `smoke-test-results-<quality>` TRX after the smoke-test step executes | `automation-broken`, `area-cli` |
| Update actionlint | Job steps and logs; no structured test requirement | `automation-broken`, `area-engineering-systems` |

Observed test failures also retain `failing-test` triage. Labels are added
without removing operator-owned labels. Smoke CLI version information remains
in the source run's summary and artifacts; it is not copied into issue comments.
New deployment issues retain the trusted `/cc @microsoft/aspire-team`
notification.
Deployment subscription provisioning is best-effort and does not itself
establish a gating failure.

Validated causes are published as separate signature issues. A repeat
updates the matching open issue; recurrence after closure creates a fresh issue
linking the previous one. More than ten causes use paced individual-issue batches
with durable pending progress. See the analyzer documentation for replay,
publication limits and manual recovery.

## Missing evidence and reporting failures

Missing required TRX does not authorize an invented infrastructure cause.
It produces a limited report and fails the scheduled analyzer's completion gate.
The [scheduled-workflow watchdog](monitor-scheduled-workflows.md) reports failed
analyzer executions, including collection, classification and publication
failures, as reporting-infrastructure issues.

The watchdog separately backstops source `startup_failure` and `timed_out` runs.
It does not duplicate ordinary source failures as workflow-wide trackers.
Its reporting-infrastructure issues retain their workflow-wide lifecycle,
separate from signature issues. Analyzer reporting issues require manual
closure: an unrelated or skipped analyzer success cannot establish recovery.
