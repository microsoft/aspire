❌ **CI Failure Analysis: Code Issue Detected**

The CI build failed due to issue(s) caused by changes in this PR.

**Not retried automatically**: code issue. Please fix the issue and push an updated commit.

<details>
<summary><b>Failure details</b></summary>

<details open>
<summary>Error messages (2)</summary>

- ` Aspire.Tests.SampleTests.Asserts `:

      Assert.Equal() Failure

- ` Aspire.Tests.SampleTests.Crashes `: no error message

  - **Stack Trace** (first frames):

        at Aspire.Tests.SampleTests.Crashes()

  - **Standard Error** (sensitive values redacted):

        Fatal error.

</details>

<details>
<summary>Failed jobs (2)</summary>

- **Caused by this PR**: Test host crashed
  - [` Tests `](https://github.com/microsoft/aspire/actions/runs/123/job/1)
- **Caused by this PR**: Assertion failed
  - [` Tests `](https://github.com/microsoft/aspire/actions/runs/123/job/2)

</details>

<details>
<summary>Failed tests (3)</summary>

- **Caused by this PR**: Assertion failed
  - ` Aspire.Tests.SampleTests.Asserts ` in [` Tests `](https://github.com/microsoft/aspire/actions/runs/123/job/2)
- **Caused by this PR**: Test host crashed
  - ` Aspire.Tests.SampleTests.Crashes ` in [` Tests `](https://github.com/microsoft/aspire/actions/runs/123/job/1)
  - ` Aspire.Tests.SampleTests.Silent `

</details>

🤖 *This analysis is AI-generated and may be inaccurate.*

</details>

