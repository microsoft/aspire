# CI failure issues

Failed `CI` runs ([`ci.yml`](../../.github/workflows/ci.yml)) on pushes to `main`
and `release/**` are reported by [Analyze CI Failure](analyze-ci-failure.md), the
same way as the scheduled workflows it covers. Each distinct cause gets its own
issue, titled with the workflow tag, for example `[CI] ...` for `main` and
`[CI release/13.2] ...` for a release branch. A repeat of the cause updates that
issue's occurrence table.

`ci.yml` has no in-workflow issue reporter. There is no per-branch "CI failing"
tracker that opens on a red push and closes on the next green one: that design
reopened and closed the same issue on every red/green alternation.

Pull request failures are not filed as issues. Analyze CI Failure comments on the
pull request instead, and per-test tracking issues are created on demand with the
[`/create-issue` command](../../.github/workflows/create-failing-test-issue.yml).

Runs the analyzer cannot diagnose (scheduled runs that fail to start or time out,
failed runs with no analysis record, and failed analyzer executions) are reported
by the [scheduled-workflow watchdog](monitor-scheduled-workflows.md).
