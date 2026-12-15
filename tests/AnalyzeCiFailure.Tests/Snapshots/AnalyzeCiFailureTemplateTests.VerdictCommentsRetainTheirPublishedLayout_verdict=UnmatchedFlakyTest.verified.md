⚠️ **CI Failure Analysis: Unrecognized Test Failure(s)**

The CI build failed due to test failure(s) that do not match a known flaky test.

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

- **Flaky**: Classified failure
  - [` Tests `](https://github.com/microsoft/aspire/actions/runs/123/job/123)

</details>

<details>
<summary>Failed test (1)</summary>

- **Flaky**: Classified test failure
  - ` Aspire.Tests.SampleTests.Fails ` in [` Tests `](https://github.com/microsoft/aspire/actions/runs/123/job/123)

</details>

🤖 *This analysis is AI-generated and may be inaccurate.*

</details>

**Suggested actions:**
- Check whether this PR added or changed the failing tests, or code they depend on
- Search [existing issues](https://github.com/microsoft/aspire/issues?q=is%3Aissue+label%3Atest-failure) to see if these tests are already known to be flaky

You can re-run the failed jobs from the [workflow run page](https://github.com/microsoft/aspire/actions/runs/123).

