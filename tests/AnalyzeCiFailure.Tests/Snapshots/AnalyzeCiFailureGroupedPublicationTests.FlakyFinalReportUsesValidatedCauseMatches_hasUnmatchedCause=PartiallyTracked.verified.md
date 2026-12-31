⚠️ **CI Failure Analysis: Test Failures**

At least one suspected test failure cause did not match a tracked cause.

**Summary**: ` Tests.Other ` timed out waiting for the debug adapter\.\
**Partial cause:** [\[CI Failure\] Debugger timeout (#456)](https://github.com/microsoft/aspire/issues/456)

<details>
<summary><b>Failure details</b></summary>

<details open>
<summary>Error message (1)</summary>

- ` Tests.Method(value: 1/2) ` and 1 other:

      Trusted debugger timeout

</details>

<details>
<summary>Failed job (1)</summary>

- **Test failure**
  - [` Tests `](https://github.com/microsoft/aspire/actions/runs/123/job/123)

</details>

<details>
<summary>Failed tests (2)</summary>

- **Test failure**: Timeout
  - ` Tests.Method(value: 1/2) ` in [` Tests `](https://github.com/microsoft/aspire/actions/runs/123/job/123)
  - ` Tests.Other ` in [` Tests `](https://github.com/microsoft/aspire/actions/runs/123/job/123)

</details>

<details>
<summary>Tracked cause (1)</summary>

[\[CI Failure\] Debugger timeout (#456)](https://github.com/microsoft/aspire/issues/456): Showing 1 most recent of 1 occurrences.

| Date | Build | Job | Context |
|------|-------|-----|----|
| 2026-10-19 | [789](https://github.com/microsoft/aspire/actions/runs/789) | ` Tests / Linux ` | main |

</details>

🤖 *This analysis is AI-generated and may be inaccurate.*

</details>

