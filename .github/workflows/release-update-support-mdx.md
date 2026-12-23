---
description: |
  When a stable Aspire release is published in `microsoft/aspire`, draft a pull
  request in `microsoft/aspire.dev` that updates the support policy page
  (`src/frontend/src/content/docs/support.mdx`). Patch releases on the
  currently supported version update the row in the "Supported versions"
  table; major or minor releases demote the previously supported version into
  the "Out of support versions" table and replace the supported row; backport
  servicing patches on already-out-of-support versions update the matching
  out-of-support row. The "Last updated" date badge at the top of the file is
  refreshed in all three cases. When the release is newer than the site's
  latest release, the same PR also updates the header's Aspire CLI version
  badge (`latestAspireReleaseVersion` and `latestAspireReleaseDate` in
  `src/frontend/config/aspire-versions.mjs`).

max-daily-ai-credits: -1

on:
  release:
    types: [published]
  workflow_dispatch:
    inputs:
      tag_name:
        description: "Release tag to process (e.g. v13.2.4). Required for manual runs."
        required: true
        type: string
  stale-check: false
  # Stable releases are published by the `aspire-repo-bot` GitHub App. gh-aw's
  # activation gate checks the triggering actor's repo permission and GitHub
  # Apps do not appear as collaborators, so allow-list the App the same way as
  # other bot-triggered gh-aw workflows in this repo.
  bots: [aspire-repo-bot]

if: >-
  github.repository == 'microsoft/aspire'
  && (
    (github.event_name == 'release' && github.event.release.prerelease == false && github.event.release.draft == false)
    || github.event_name == 'workflow_dispatch'
  )

# Serialize runs so two near-simultaneous releases (for example a patch followed
# minutes later by a minor) cannot open conflicting support-page PRs at once.
# The agent prompt also reconciles against any open `[support]` automation PR
# at runtime; concurrency alone is not sufficient.
concurrency:
  group: release-update-support-mdx
  cancel-in-progress: false

checkout:
  # Check out aspire.dev exactly once at the workspace root because that is
  # where the support.mdx edit and PR branch are created. A second checkout of
  # the same repository would shadow this entry in gh-aw's checkout manifest,
  # causing create_pull_request to look for the branch in the wrong checkout.
  # The compiler-generated safe-outputs job checks out the target repo at its
  # workspace root for bundle apply.
  - repository: microsoft/aspire.dev
    # gh-aw v0.85+ otherwise derives "aspire.dev" for a cross-repository
    # checkout, changing the workspace layout used by this workflow.
    path: .
    github-app:
      client-id: ${{ secrets.ASPIRE_BOT_APP_ID }}
      private-key: ${{ secrets.ASPIRE_BOT_PRIVATE_KEY }}
      owner: "microsoft"
      repositories: ["aspire.dev"]
    current: true

permissions:
  contents: read
  pull-requests: read
  copilot-requests: write

network:
  allowed:
    - defaults
    - github
    # The CLI badge check reads the deployed install script (aspire.dev
    # redirects to ci.dot.net) and, when it uses the aka.ms stable channel,
    # that link's redirect target (without following it) to confirm which
    # version unpinned stable installs actually resolve.
    - aspire.dev
    - ci.dot.net
    - aka.ms

tools:
  github:
    toolsets: [repos, pull_requests]
    # Keep the guard policy explicit so gh-aw does not inject a separate
    # auto-lockdown github-script step with an independently resolved action
    # pin. Mirrors pr-docs-check.md.
    min-integrity: approved
    allowed-repos:
      - microsoft/*
    github-app:
      client-id: ${{ secrets.ASPIRE_BOT_APP_ID }}
      private-key: ${{ secrets.ASPIRE_BOT_PRIVATE_KEY }}
      owner: "microsoft"
      repositories: ["aspire.dev", "aspire"]

safe-outputs:
  github-app:
    client-id: ${{ secrets.ASPIRE_BOT_APP_ID }}
    private-key: ${{ secrets.ASPIRE_BOT_PRIVATE_KEY }}
    owner: "microsoft"
    repositories: ["aspire.dev", "aspire"]
  # gh-aw generates the target-repository checkout required by create-pull-request.
  # An additional actions/checkout step would trigger https://github.com/github/gh-aw/issues/50905
  # in v0.85.4 and downgrade the app token from contents: write to contents: read.
  create-pull-request:
    title-prefix: "[support] "
    labels: [docs-from-code]
    reviewers: "IEvangelist"
    draft: true
    base-branch: main
    # support.mdx only lives on aspire.dev's main branch, so disallow
    # release/* base overrides.
    allowed-base-branches:
      - main
    target-repo: "microsoft/aspire.dev"
    protected-files: blocked
    # Keep failures quiet on aspire.dev. Diagnostics for fail-closed paths
    # surface in the workflow run summary; a maintainer can re-run via
    # workflow_dispatch with the tag.
    fallback-as-issue: false

timeout-minutes: 15
---

# Update aspire.dev support page for a new Aspire release

Update `src/frontend/src/content/docs/support.mdx` on `microsoft/aspire.dev`
to reflect the Aspire release that triggered this run, update the header's
Aspire CLI version badge in `src/frontend/config/aspire-versions.mjs` when the
release is the newest public release, and open a draft pull request with the
change.

## Context

- **Source repository**: `microsoft/aspire`
- **Trigger event**: `${{ github.event_name }}`
- **Release tag**: `${{ github.event.release.tag_name || github.event.inputs.tag_name }}`
- **Release name**: `${{ github.event.release.name }}`

The release's `published_at` timestamp and `html_url` are not interpolated
into this prompt — fetch them in Step 1 using the GitHub API
(`GET /repos/microsoft/aspire/releases/tags/<tag>`).

> [!NOTE]
> The agent runs with `microsoft/aspire.dev` as the current workspace. The
> separate safe-outputs job creates its own mirror after the agent finishes;
> that mirror is not available here. Use GitHub tools for cross-repo lookups
> (release metadata on `microsoft/aspire`, open PRs on `microsoft/aspire.dev`).
>
> For security, this workflow only auto-activates for stable, non-prerelease
> releases on `microsoft/aspire`. Manual `workflow_dispatch` runs require a
> `tag_name` input.

## Step 1: Resolve release context

Determine the tag this run is processing:

- If `github.event_name == 'release'`, the tag is in
  `${{ github.event.release.tag_name }}`.
- If `github.event_name == 'workflow_dispatch'`, the tag is in
  `${{ github.event.inputs.tag_name }}`.

Then call the GitHub API for `microsoft/aspire` to fetch the full release
record by tag (`GET /repos/microsoft/aspire/releases/tags/<tag>`). Read its
`tag_name`, `name`, `published_at` (ISO 8601 UTC), `html_url`, `draft`, and
`prerelease` fields from the API response — do **not** rely on event-payload
fields beyond `tag_name` and `name`.

**Fail closed** (stop and write a diagnostic to the run summary) if any of
these are true:

- The release is not found.
- `release.draft == true`.
- `release.prerelease == true`.

Validate the tag against the regex `^v\d+\.\d+\.\d+$`. If it doesn't match,
fail closed.

Parse the version: strip the leading `v` and split into `MAJOR.MINOR.PATCH`.

Convert `release.published_at` (ISO 8601 UTC) into a calendar date string in
the en-US format `Month DD, YYYY` (for example, `April 22, 2026`). Use the
**UTC** calendar date — not local or Pacific time. This is the codified
policy for determinism. Note: the day of the month must not be zero-padded
(use `April 9, 2026`, not `April 09, 2026`); month name is the full English
name.

Separately, convert `release.published_at` into the **Pacific Time**
(`America/Los_Angeles`, observing daylight saving time) calendar date in
`YYYY-MM-DD` format (for example, `2026-12-15` for
`2026-12-16T07:04:20Z`). This is the CLI badge date. aspire.dev records
`latestAspireReleaseDate` as the Pacific Time date of the release
announcement, which can be one day earlier than the UTC date.

## Step 2: Read and structurally validate `support.mdx`

In the current `microsoft/aspire.dev` workspace, open
`src/frontend/src/content/docs/support.mdx` and confirm all of the following:

1. There is exactly one `<Badge text="📆 Last updated: <date>" variant="tip" size="large" />` line.
2. There is a `### Supported versions` section heading followed by exactly one
   markdown table whose header row reads
   `| Version | Original release date | Latest patch version | Patch release date | End of support |`
   (column widths/padding may vary; the **column titles** must match exactly)
   and whose body has **exactly one** data row.
3. There is a `### Out of support versions` section heading followed by exactly
   one markdown table with the same five-column header.

Also open `src/frontend/config/aspire-versions.mjs` and confirm it contains
exactly one line matching each of:

- `export const latestAspireReleaseVersion = '<MAJOR>.<MINOR>.<PATCH>';`
- `export const latestAspireReleaseDate = '<YYYY-MM-DD>';`

These two constants drive the `v<version>` Aspire CLI install badge in the
site header and the release date shown in the Install CLI dialog.

If any of these structural assumptions fail, **fail closed**: write a clear
diagnostic to the run summary explaining what was found and what was expected,
and stop. Do not attempt to repair either file or guess; a human reviewer
should look.

## Step 3: Classify the release

From the single supported row, parse the `MAJOR.MINOR` of the currently
supported version (for example, `Aspire 13.2` → `13.2`).

Compare numerically against the new release's `MAJOR.MINOR`:

- **Same `MAJOR.MINOR`** → **patch-on-supported** path.
- **New `MAJOR.MINOR` is greater** (lexicographically by `(MAJOR, MINOR)`
  tuple) → **major/minor bump** path.
- **New `MAJOR.MINOR` is less** → **backport servicing patch** path.

For the **backport servicing patch** path, locate the matching `Aspire X.Y`
row in the Out of support versions table. If no matching row exists, **fail
closed** with a diagnostic.

Independently, decide whether the CLI badge must change. The stable install
commands are unpinned, so the badge must only ever show the version those
commands actually install.

First, fetch `GET /repos/microsoft/aspire/releases/latest`. If the call fails
or its response has no `tag_name` matching `^v\d+\.\d+\.\d+$`, **fail
closed**: write a diagnostic to the run summary so a maintainer can retry, and
stop without emitting a safe output.

The release is **badge-eligible** only when both of these are true:

- The latest release's `tag_name` equals this run's tag.
- The new release's `MAJOR.MINOR.PATCH` is numerically **strictly greater**
  (by `(MAJOR, MINOR, PATCH)` tuple) than the current
  `latestAspireReleaseVersion`.

If the release is not badge-eligible, leave the badge unchanged and skip the
installer check below. This keeps backport servicing patches and replays of
older tags from touching the badge.

If the release is badge-eligible, confirm that every platform's deployed
stable installer resolves this version before changing the badge. The Install
CLI dialog shows one version for macOS, Linux, and Windows, so a single
platform matching isn't enough.

1. Download both deployed installers without running them:
   `curl -sSL https://aspire.dev/install.sh` (macOS and Linux) and
   `curl -sSL https://aspire.dev/install.ps1` (Windows). Both redirect to
   scripts published under `https://ci.dot.net/public/aspire/`. For each,
   read how it resolves an unpinned stable install.
2. If a script queries GitHub's latest release first (for example
   `api.github.com/repos/microsoft/aspire/releases/latest` or
   `github.com/microsoft/aspire/releases/latest/download/...`), the
   `/releases/latest` check above already confirms that script's version.
3. If a script uses the `https://aka.ms/dotnet/9/aspire/ga/daily` channel,
   check the redirect target of each archive it can download, without
   following the redirect:
   - `install.sh`: `aspire-cli-linux-x64.tar.gz`,
     `aspire-cli-linux-arm64.tar.gz`, `aspire-cli-osx-arm64.tar.gz`, and
     `aspire-cli-osx-x64.tar.gz`
   - `install.ps1`: `aspire-cli-win-x64.zip` and `aspire-cli-win-arm64.zip`

   For example,
   `curl -sS -o /dev/null -w '%{redirect_url}' https://aka.ms/dotnet/9/aspire/ga/daily/aspire-cli-linux-x64.tar.gz`
   returns a URL like
   `https://ci.dot.net/public/aspire/17.0.2-preview.1.26615.6/aspire-cli-linux-x64-17.0.2.tar.gz`.
   The version is the `MAJOR.MINOR.PATCH` after `aspire-cli-<rid>-` in the
   file name. Every archive must resolve the new release's version.

If every check confirms the version, update the badge in Step 5d.
Otherwise (a request fails, a script's source can't be determined, no
version can be parsed, or any archive still serves an older version), **do
not** fail the run: leave the badge unchanged, continue with the
`support.mdx` update so support history is recorded on time, and mark the
badge as **pending**. Write the reason, the failing platform, and both
versions to the run summary and include them in the PR body (see Step 7).
A maintainer can retry the badge by rerunning the workflow with this tag once
the installers catch up, but only while this tag is still GitHub's latest
release and after any open `[support]` draft for this tag has been merged.

## Step 4: Reconcile against any open automation PR (stale-state guard)

Before applying any edit, search `microsoft/aspire.dev` for **open** pull
requests whose title starts with `[support] ` and which modify
`src/frontend/src/content/docs/support.mdx`,
`src/frontend/config/aspire-versions.mjs`, or both.

- If **zero** such PRs are open, proceed to Step 5.
- If **exactly one** such PR is open:
  - Fetch its head ref's version of `support.mdx` and
    `src/frontend/config/aspire-versions.mjs`. If those files already reflect
    the target release state (badge date, table rows, and CLI badge constants
    match what you would produce in Step 5), this run is a duplicate. **No-op**: write
    "Open PR `<url>` already reflects Aspire `<version>`" to the run summary
    and stop without emitting a safe output.
  - Recommend merging and rerunning **only** when all of these are true: the
    open PR changes just `support.mdx` (not `aspire-versions.mjs`), its body's
    release link names this run's tag, its `support.mdx` matches what you
    would produce in Step 5, and Step 3 of this run confirmed the badge
    update. Then **fail closed** with a diagnostic: "Open PR `<url>` for
    Aspire `<version>` is still awaiting merge; merge it, then rerun this
    workflow for `<tag>` to update the CLI badge."
  - If the open PR also changes `aspire-versions.mjs`, **fail closed** with a
    diagnostic naming it, and tell maintainers to run that PR's pre-merge
    checklist (Step 7) before merging or closing it rather than merging it
    as-is.
  - Otherwise the existing PR represents a different (likely earlier) release
    that has not been merged yet. **Fail closed**: write a diagnostic naming
    the open PR and the new release, and stop. A maintainer should reconcile
    manually — applying this run's edits on top of stale `main` could demote
    the wrong supported version.
- If **more than one** such PR is open, **fail closed** with a diagnostic
  listing all of them.

## Step 5: Apply the edit in the workspace

Apply exactly one of the three edit shapes below. In every case, also update
the `<Badge text="📆 Last updated: <pubdate>" .../>` line so the badge text
shows the new release date.

Do **not** modify anything else in `support.mdx`. Only the `Last updated` badge
line and the rows of the Supported versions and Out of support versions tables
may change. Leave every other line untouched, including headings, prose, other
sections (for example, `Support of Aspire container images`), components,
imports, and frontmatter.

Preserve the existing column padding (number of spaces) in every table row
you touch so the diff stays minimal and the table stays visually aligned.

For the patch paths (5a and 5c), if the target row's `Latest patch version`
is already numerically **greater** than the new release's version (for
example, rerunning `v17.0.2` after `17.0.3` is recorded), leave `support.mdx`
completely untouched, including the `Last updated` badge, and note in the run
summary that the support page already records a newer patch.

Then apply 5d if Step 3 decided the CLI badge must change.

### 5a. Patch-on-supported path

Rewrite **only** the `Latest patch version` and `Patch release date` cells
of the single Supported row. Set `Latest patch version` to the new full
version (for example `13.2.4`) and `Patch release date` to the formatted
release date.

### 5b. Major/minor bump path

1. Read the current Supported row verbatim (including its `Latest patch
   version` and `Patch release date` cells, which represent the last patch
   shipped before this bump).
2. Insert that row at the **top** of the data rows in the Out of support
   versions table. Carry over its `Version`, `Original release date`,
   `Latest patch version`, and `Patch release date` cells unchanged. Set its
   `End of support` cell to the formatted release date of the new release.
3. Replace the Supported row with the new release. The cells are:
   - `Version`: `Aspire MAJOR.MINOR` (no patch)
   - `Original release date`: the formatted release date
   - `Latest patch version`: `MAJOR.MINOR.PATCH` (the full new version)
   - `Patch release date`: the formatted release date
   - `End of support`: `When next major or minor version is released.`
   (note the trailing period)

### 5c. Backport servicing patch path

Rewrite **only** the `Latest patch version` and `Patch release date` cells
of the matching `Aspire X.Y` row in the Out of support versions table. Set
`Latest patch version` to the new full version and `Patch release date` to
the formatted release date. Leave its `End of support` cell unchanged.

### 5d. CLI version badge

In `src/frontend/config/aspire-versions.mjs`, rewrite **only** the values of
these two lines:

- `latestAspireReleaseVersion`: the new full version without the leading `v`
  (for example `'17.0.2'`).
- `latestAspireReleaseDate`: the Pacific Time `YYYY-MM-DD` date from Step 1.

Keep the existing quote style and trailing semicolons. Do **not** change any
other line in that file, including `currentAspireMajorMinorVersion`,
`currentAspireVersion`, and `currentAspirePreviewVersion`; those track the
site's pinned packages and documentation placeholders and are updated by the
what's-new release process.

## Step 6: Idempotency check

After applying the edits, diff the workspace against the base branch (`main`).

- If there are **no** changes and Step 3 marked the CLI badge **pending**,
  write "No support page edit needed for Aspire `<version>`; CLI badge is
  still pending: `<reason>`" to the run summary, and stop without emitting a
  safe output.
- If there are **no** changes otherwise, write
  "aspire.dev already reflects Aspire `<version>`; no PR" to the run summary
  and stop without emitting a safe output.
- Otherwise note which of the two files changed and continue to Step 7.

## Step 7: Open the draft PR

Use the Step 6 diff to decide what the PR describes. Mention a file, its date
note, and its checklist items only when that file actually changed.

Emit a `create_pull_request` safe output with:

- **Title** (the `[support] ` prefix is added automatically):
  - Both files changed:
    `Update support page and CLI badge for Aspire <full-version> release`
  - Only `support.mdx` changed:
    `Update support page for Aspire <full-version> release`
  - Only `aspire-versions.mjs` changed:
    `Update CLI badge for Aspire <full-version> release`
- **Base branch**: `main`.
- **Body** with:
  - A prominent link to the source release:
    `Drafts the aspire.dev update for [microsoft/aspire@<tag>](<release_url>).`
  - A bullet per modified file.
  - When `support.mdx` changed:
    - One line classifying the release: `Patch on supported version`,
      `Major/minor bump (demoting Aspire X.Y to out-of-support)`, or
      `Backport servicing patch (Aspire X.Y is already out of support)`.
    - The note: `Support page dates resolved from the GitHub release
      `published_at` timestamp interpreted in **UTC**.`
  - When `aspire-versions.mjs` changed, the note: `The header CLI badge date
    uses the **Pacific Time** calendar date of `published_at`.`
  - When Step 3 marked the badge **pending**, a note: `CLI badge not updated:
    <reason> (<platform> installer resolves <installer-version>, release is
    <version>). After this PR merges, rerun this workflow for <tag> once every
    installer serves it, but only while <tag> is still the latest release.`
  - A reviewer checklist containing only the items for the changed files:
    - `support.mdx`: confirm the `Last updated` badge date matches the release
      date, the table rows reflect the intended classification, and column
      alignment is preserved.
    - `aspire-versions.mjs`: confirm the header CLI badge shows the new version
      and the Install CLI dialog shows the Pacific Time release date.
    - `aspire-versions.mjs`: immediately before merging, confirm the proposed
      `latestAspireReleaseVersion` still matches
      `https://github.com/microsoft/aspire/releases/latest` and is what both
      deployed installers (`https://aspire.dev/install.sh` and
      `https://aspire.dev/install.ps1`) install on every platform, repeating
      the Step 3 installer checks. If a newer release
      has shipped: close a badge-only draft; for a draft that also changes
      `support.mdx`, revert the stale `aspire-versions.mjs` changes and merge
      the `support.mdx` changes first, so its support history isn't lost.
      Then rerun the workflow for the latest tag.

The `safe-outputs.create-pull-request` configuration sets `draft: true`,
`reviewers: IEvangelist`, the `[support] ` title prefix, the `docs-from-code`
label, and locks the base to `main`. You only need to supply the title and
body content.
