❌ **CI Failure Analysis: Code Issue Detected**

The CI build failed due to issue(s) caused by changes in this PR.

**Summary**: ` Tests failed after a classified failure. `

**Not retried automatically**: retry limit reached. Please fix the issue and push an updated commit.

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
<summary>Failed job</summary>

- [` Tests `](https://github.com/microsoft/aspire/actions/runs/123/job/123) — ` Classified failure ` (code-issue)

</details>

<details>
<summary>Failed test</summary>

- ` Aspire.Tests.SampleTests.Fails ` in job [` Tests `](https://github.com/microsoft/aspire/actions/runs/123/job/123) (flaky)
  - **Reason**: ` Classified test failure `

</details>

<details>
<summary>Occurrences</summary>

[` sample-cause `](https://github.com/microsoft/aspire/issues/456): Showing 2 most recent of 3 occurrences.

| Date | Build | Job | Context |
|------|-------|-----|----|
| 2026-05-12 | [789](https://github.com/microsoft/aspire/actions/runs/789) | ` Tests / Linux ` | main |
| 2026-05-10 | [456](https://github.com/microsoft/aspire/actions/runs/456) | ` Tests / Windows ` | #100 |

</details>

</details>

[Failed CI run (attempt 3)](https://github.com/microsoft/aspire/actions/runs/123/attempts/3)

