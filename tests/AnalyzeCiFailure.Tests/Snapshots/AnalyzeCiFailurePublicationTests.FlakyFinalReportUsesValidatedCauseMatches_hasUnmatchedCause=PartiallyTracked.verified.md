⚠️ **CI Failure Analysis: Unmatched Suspected Flaky-Test Causes**

At least one suspected flaky-test cause did not match a tracked cause.

<details>
<summary><b>Failure details</b></summary>

<details open>
<summary>Error message (1)</summary>

- ` Tests.Method(value: 1/2) ` and 1 other:

      Trusted debugger timeout

</details>

<details>
<summary>Failed job (1)</summary>

- **Flaky**
  - [` Tests `](https://github.com/microsoft/aspire/actions/runs/123/job/123)

</details>

<details>
<summary>Failed tests (2)</summary>

- **Flaky**: Timeout
  - ` Tests.Method(value: 1/2) ` in [` Tests `](https://github.com/microsoft/aspire/actions/runs/123/job/123)
  - ` Tests.Other ` in [` Tests `](https://github.com/microsoft/aspire/actions/runs/123/job/123)

</details>

<details>
<summary>Tracked cause (1)</summary>

[` debugger-timeout `](https://github.com/microsoft/aspire/issues/456): Showing 1 most recent of 1 occurrences.

| Date | Build | Job | Context |
|------|-------|-----|----|
| 2026-10-19 | [789](https://github.com/microsoft/aspire/actions/runs/789) | ` Tests / Linux ` | main |

</details>

🤖 *This analysis is AI-generated and may be inaccurate.*

</details>

**Suggested actions:**
- Check whether this PR added or changed the failing tests, or code they depend on
- Search [existing issues](https://github.com/microsoft/aspire/issues?q=is%3Aissue+label%3Atest-failure) to see if these tests are already known to be flaky

You can re-run the failed jobs from the [workflow run page](https://github.com/microsoft/aspire/actions/runs/123).

