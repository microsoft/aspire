# CI failure publication dry run

Nothing below was sent to GitHub, and the history branch was not pushed. Issue numbers, comment IDs and check run IDs from 999999001 upward are synthetic placeholders, including where they appear in rendered bodies and links.

## Issues

### Update issue #77

- Changes: body, state → open
- Labels: ` ci-failure-cause `

```markdown
<!-- ci-failure-cause:debugger-timeout -->
<!-- ci-failure-cause-type:flaky-test -->
Operator notes: keep this.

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
- Cause issue: https://github.com/microsoft/aspire/issues/77

Analyzed failed run: https://github.com/microsoft/aspire/actions/runs/123 (attempt 1)

Analysis run: https://github.com/microsoft/aspire/actions/runs/456
```
