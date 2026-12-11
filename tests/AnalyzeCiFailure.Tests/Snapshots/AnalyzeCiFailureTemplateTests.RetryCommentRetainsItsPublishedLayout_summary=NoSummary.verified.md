🔁 **CI Failure Analysis: Retrying Failed Jobs (retry 1 of 2)**

The failures appear to be caused by transient infrastructure issues.

<details>
<summary><b>Failure details</b></summary>

<details open>
<summary>Error message (1)</summary>

- [` Tests `](https://github.com/microsoft/aspire/actions/runs/123/job/123):

      error NU1301: Unable to load the service index for source.

</details>

<details>
<summary>Failed job (1)</summary>

- **Transient**: Package restore timed out
  - [` Tests `](https://github.com/microsoft/aspire/actions/runs/123/job/123)

</details>

<details>
<summary>Tracked cause (1)</summary>

` sample-cause `: Showing 2 most recent of 3 occurrences.

| Date | Build | Job | Context |
|------|-------|-----|----|
| 2026-05-12 | [789](https://github.com/microsoft/aspire/actions/runs/789) | ` Tests / Linux ` | main |
| 2026-05-10 | [456](https://github.com/microsoft/aspire/actions/runs/456) | ` Tests / Windows ` | #100 |

</details>

🤖 *This analysis is AI-generated and may be inaccurate.*

</details>

[Failed CI run (attempt 1)](https://github.com/microsoft/aspire/actions/runs/123/attempts/1) · [Retry (attempt 2)](https://github.com/microsoft/aspire/actions/runs/123/attempts/2)

