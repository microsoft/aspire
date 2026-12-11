🔍 **CI Failure Analysis: Transient Infrastructure Failure**

The CI build failed due to transient infrastructure issues.

**Summary**: Tests failed after a classified failure\.

<details>
<summary><b>Failure details</b></summary>

<details open>
<summary>Error messages (2)</summary>

- ` Aspire.Tests.SampleTests.Fails `:

      Assert.Equal() Failure

  - **Stack Trace** (first frames):

        at Aspire.Tests.SampleTests.Fails()
        at System.RuntimeMethodHandle.Invoke()

- [` Tests `](https://github.com/microsoft/aspire/actions/runs/123/job/123):

      error: classified failure

</details>

<details>
<summary>Failed job (1)</summary>

- **Transient**: Classified failure
  - [` Tests `](https://github.com/microsoft/aspire/actions/runs/123/job/123)

</details>

<details>
<summary>Failed test (1)</summary>

- **Flaky**: Classified test failure
  - ` Aspire.Tests.SampleTests.Fails ` in [` Tests `](https://github.com/microsoft/aspire/actions/runs/123/job/123)

</details>

<details>
<summary>Tracked cause (1)</summary>

[` sample-cause `](https://github.com/microsoft/aspire/issues/456): Showing 2 most recent of 3 occurrences.

| Date | Build | Job | Context |
|------|-------|-----|----|
| 2026-05-12 | [789](https://github.com/microsoft/aspire/actions/runs/789) | ` Tests / Linux ` | main |
| 2026-05-10 | [456](https://github.com/microsoft/aspire/actions/runs/456) | ` Tests / Windows ` | #100 |

</details>

🤖 *This analysis is AI-generated and may be inaccurate.*

</details>

You can re-run the failed jobs from the [workflow run page](https://github.com/microsoft/aspire/actions/runs/123).

[Failed CI run (attempt 3)](https://github.com/microsoft/aspire/actions/runs/123/attempts/3)

