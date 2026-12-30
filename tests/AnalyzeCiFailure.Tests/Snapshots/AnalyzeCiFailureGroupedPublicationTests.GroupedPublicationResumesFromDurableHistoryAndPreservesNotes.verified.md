<!-- ci-failure-cause:debugger-timeout -->
<!-- ci-failure-cause-type:flaky-test -->

## Build Information

Build: https://github.com/microsoft/aspire/actions/runs/123
Workflow: [CI](https://github.com/microsoft/aspire/actions/workflows/ci.yml) (`.github/workflows/ci.yml`)
Affected branch: `main`
Build error leg or test failing: ` Tests ` / ` Opaque/legacy/label `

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
