# CI failure publication dry run

Nothing below was sent to GitHub, and the history branch was not pushed. Issue numbers, comment IDs and check run IDs from 999999001 upward are synthetic placeholders, including where they appear in rendered bodies and links.

## Comments

### Create comment on #42

```markdown
<!-- analyze-ci-failure run:123 -->
<!-- analyze-ci-failure attempts:1=retried/flaky-test -->
🔁 **CI Failure Analysis: Retrying Failed Jobs (retry 1 of 2)**

At least one suspected test failure cause did not match a tracked cause.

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

🤖 *This analysis is AI-generated and may be inaccurate.*

</details>

<!-- analyze-ci-failure history -->
[Failed CI run (attempt 1)](https://github.com/microsoft/aspire/actions/runs/123/attempts/1) · [Retry (attempt 2)](https://github.com/microsoft/aspire/actions/runs/123/attempts/2)
```

## Other writes

### Rerun failed jobs

- ` POST repos/microsoft/aspire/actions/runs/123/rerun-failed-jobs `

### Check run: Analyze CI failure

- Commit: ` pr-head `
- Title: Test failures: retried failed jobs (retry 1 of 2)

```markdown
- Verdict: Test failures
- Attempt: 1
- Decision: retried failed jobs (retry 1 of 2)
- PR comment: https://github.com/microsoft/aspire/issues/42#issuecomment-999999001

Analyzed failed run: https://github.com/microsoft/aspire/actions/runs/123 (attempt 1)

Analysis run: https://github.com/microsoft/aspire/actions/runs/456
```
