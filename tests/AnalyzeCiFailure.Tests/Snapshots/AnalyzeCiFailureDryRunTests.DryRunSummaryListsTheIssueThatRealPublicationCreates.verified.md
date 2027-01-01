# CI failure publication dry run

Nothing below was sent to GitHub, and the history branch was not pushed. Issue numbers, comment IDs and check run IDs from 999999001 upward are synthetic placeholders, including where they appear in rendered bodies and links.

## Issues

### Create issue #999999001: [CI Failure] Debugger timeout

- Labels: ` ci-failure-cause `, ` test-failure `

```markdown
<!-- ci-failure-cause:debugger-timeout -->
<!-- ci-failure-cause-type:flaky-test -->

## Build Information

Build: https://github.com/microsoft/aspire/actions/runs/123
Build error leg: ` Tests `

## Error Message

    Connection timed out

## Description

` Debugger timeout `

**Type**: flaky-test

<!-- ci-failure-tests:start -->
## Observed tests

- ` Tests.Method(value: 1/2) ` — job 123 (` Tests `)
- ` Tests.Other ` — job 123 (` Tests `)
<!-- ci-failure-tests:end -->

<!-- ci-failure-occurrences:start -->
## Occurrences

Showing 1 most recent of 1 occurrences.

| Date | Build | Job | Context |
|------|-------|-----|----|
| 2026-10-21 | [123](https://github.com/microsoft/aspire/actions/runs/123) | ` Tests ` | main |
<!-- ci-failure-occurrences:end -->
```

## Other writes

### Check run: Analyze CI failure

- Commit: `  `
- Title: Test failures: not retried: Flaky tests on main are tracked by cause issues instead of being retried.

```markdown
- Verdict: Test failures
- Attempt: 1
- Decision: not retried: Flaky tests on main are tracked by cause issues instead of being retried.
- Causes: recorded in history and cause issues
- Cause issue: https://github.com/microsoft/aspire/issues/999999001

Analyzed failed run: https://github.com/microsoft/aspire/actions/runs/123 (attempt 1)

Analysis run: https://github.com/microsoft/aspire/actions/runs/456
```
