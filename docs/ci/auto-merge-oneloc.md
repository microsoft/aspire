# Auto-merge OneLoc handbacks

[`auto-merge-oneloc.yml`](../../.github/workflows/auto-merge-oneloc.yml) approves
localization handbacks with the independent Aspire GitHub App and enables
**squash auto-merge**. It does not merge directly or bypass required CI.

Only open, non-draft PRs authored by `dotnet-oneloc-localization[bot]`, from
`microsoft/aspire` to its own `main`, qualify. Every changed path must be an
`.xlf` file under a `src/**/xlf/` directory or `extension/loc/xlf/`. Renames must
have an XLF localization path on both sides. Empty or incomplete file listings,
forks, other authors, and mixed changes are left alone. Titles are not trusted.

The workflow handles opened, reopened, synchronized, edited, and ready-for-review
events. It reads current PR metadata, paginates files and reviews, and rechecks
the head and scope immediately before each write. Approval uses `commit_id`;
auto-merge uses `expectedHeadOid`. A racing push fails rather than enabling
auto-merge for an uninspected head. Reruns reuse the App's approval for that head.

## Maintainer setup

The workflow fails closed until an **active ruleset targeting `main`** requires:

- The repository's intended CI status checks, including the aggregate CI gate.
- At least one approving review and **Dismiss stale pull request approvals when
  new commits are pushed**. This prevents a later mixed/source push from reusing
  the XLF approval.

Inspect the effective rules with `gh api repos/microsoft/aspire/rules/branches/main`.
Classic branch protection alone is not sufficient for this workflow's preflight.
At implementation time, the readable rules required zero approvals and no status
checks; a maintainer needs to configure these requirements before rollout.
Do not weaken other review/check requirements to accommodate localization.

Repository auto-merge and squash merging must be enabled (both were already
enabled at implementation time). Keep the Aspire App **out of bypass lists** for
all applicable protection/rulesets. The workflow uses normal GitHub auto-merge,
so its CI guarantee depends on actual required checks and a non-bypassing App.

The existing `ASPIRE_BOT_APP_ID` and `ASPIRE_BOT_PRIVATE_KEY` secrets select the
Aspire App. Its installation on `microsoft/aspire` needs **Contents: read and
write** (auto-merge and branch-rule reads) and **Pull requests: read and write**
(reviews). The workflow downscopes the installation token to this repository
and those permissions, and the token action revokes it at job cleanup. No new
secret, PAT, workflow permission, or `GITHUB_TOKEN` approval setting is needed.
If installation permissions are missing, an App owner must grant them.

The reviewer is the Aspire App, not `github-actions[bot]` or the authoring OneLoc
App. An independent App with write access can supply the ordinary approving
review; it cannot replace a required human/team/code-owner-specific review.
Do not configure such a requirement expecting this workflow to satisfy it.
See GitHub's [required review rules](https://docs.github.com/en/repositories/configuring-branches-and-merges-in-your-repository/managing-protected-branches/about-protected-branches#require-pull-request-reviews-before-merging).

## Why not the other automation paths?

The policy service has [`approvePullRequest` and `enableAutoMerge` actions](https://github.com/dotnet/docs-desktop/blob/main/.github/policies/auto-merge.yml),
but its fork and rename-source filtering could not be verified from accessible
documentation. The API helper makes those boundaries explicit and testable.

Arcade documents [`AutoCompletePr`](https://github.com/dotnet/arcade/blob/main/Documentation/OneLocBuild.md#onelocbuild-template-parameters)
as requiring permission to bypass checks. Leave it disabled: it does not provide
the required independent approval and CI-preserving boundary.

## Execution and validation

`pull_request_target` runs only the helper checked out at the event's trusted
`main` base SHA, with checkout credentials disabled. It never checks out a PR
head/merge ref, downloads PR artifacts, parses translation contents, or executes
PR code. Changed paths are API data, not shell/script input.

The behavioral suite runs through `Infrastructure.Tests` and can also run with:

```bash
node --test tests/Infrastructure.Tests/WorkflowScripts/auto-merge-oneloc.test.js
actionlint .github/workflows/auto-merge-oneloc.yml
```

After the workflow lands and setup is complete, use the next qualifying OneLoc
event as a canary. Confirm the Aspire App approval counts toward the required
review, auto-merge is **squash**, and the PR remains unmerged while a required
check is pending or failing. Local API-fake tests cannot establish installation
permissions or prove that live branch rules count the review. Do not waive a
failed check. This automation does not change translation validation or source
strings.
