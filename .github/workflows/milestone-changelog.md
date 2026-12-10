---
description: |
  Generates and maintains a changelog for a configured milestone by
  analyzing merged pull requests.
  The agent records changelog entries as JSON memory files, and a trusted
  C# helper renders them into a wiki page named "<milestone>-Change-log" with
  new features, improvements, and notable bug fixes.

max-daily-ai-credits: -1

# ──────────────────────────────────────────────────────────
# Architecture
#
# The workflow uses a multi-job pattern:
#
#   1. fetch-data job — Runs the C# helper to clone the memory branch, fetch all
#      milestone PRs, and compute the unprocessed batch.
#      Uploads everything as an artifact and outputs has_work.
#
#   2. Agent job — Downloads the artifact, then follows the
#      step-by-step instructions to analyze PRs and write change
#      and tracker files to its memory directory.
#
#   3. publish job (safe-output) — Runs the C# helper to normalize the
#      memory files, ensure the companion feedback issue exists, render
#      the wiki page from the memory files, push the wiki page and wiki
#      home page index, and push the memory branch.
#
# Data flows fetch-data → agent and fetch-data → publish via the
# changelog-data artifact. Agent → publish uses an explicit
# changelog-output artifact containing the milestone memory files.
#
# ──────────────────────────────────────────────────────────
# To change the target milestone, update the MILESTONE value
# in the env block below, then run:
#   gh aw compile --schedule-seed microsoft/aspire
# ──────────────────────────────────────────────────────────

env:
  DOTNET_CLI_TELEMETRY_OPTOUT: "1"
  DOTNET_NOLOGO: "1"
  PRODUCT: "Aspire"
  REPO: "microsoft/aspire"
  DOCS_REPO: "microsoft/aspire.dev"
  MILESTONE_START: "2026-11-05"
  MILESTONE: "17.1"
  PREVIOUS_MILESTONE: "17.0"
  RELEASE_NOTES_URL: "https://aka.ms/aspire/update-latest"
  BATCH_SIZE: "20"

on:
  schedule:
    - cron: '0 */6 * * *' # every 6 hours
  workflow_dispatch:

jobs:
  fetch-data:
    if: github.repository == 'microsoft/aspire'
    runs-on: ubuntu-latest
    permissions:
      contents: read
      issues: read
      pull-requests: read
    outputs:
      has-work: ${{ steps.fetch.outputs.has_work }}
    env:
      GH_TOKEN: ${{ github.token }}
    steps:
      - name: Checkout changelog helper
        uses: actions/checkout@v7.0.1
        with:
          persist-credentials: false
          sparse-checkout: |
            global.json
            .github/workflows/milestone-changelog/
            tools/Aspire.TestTools/ProcessRunner.cs
          sparse-checkout-cone-mode: false
      - name: Set up .NET
        uses: actions/setup-dotnet@v6.1.0
        with:
          global-json-file: global.json
      - id: fetch
        run: dotnet run .github/workflows/milestone-changelog/changelog.cs -- fetch /tmp/gh-aw
      - uses: actions/upload-artifact@v7.0.2
        if: steps.fetch.outputs.has_work == 'true'
        with:
          name: changelog-data
          path: /tmp/gh-aw/

if: github.repository == 'microsoft/aspire' && needs.fetch-data.outputs.has-work == 'true'

permissions:
  contents: read
  issues: read
  pull-requests: read
  copilot-requests: write

network: defaults

tools:
  # Default safe commands + commands observed in actual workflow runs
  bash: ["cat", "cd", "cp", "date", "echo", "gh", "grep", "head", "jq", "ls", "mkdir", "mv", "python3", "pwd", "rm", "sort", "tail", "uniq", "wc", "xargs", "xxd"]
  github:
    toolsets: [repos, issues, pull_requests, search]
    # Allow reading PR data from external contributors. These PRs have already
    # been reviewed and merged by maintainers, so the default "approved" integrity
    # gate is unnecessarily restrictive for a read-only changelog generator.
    min-integrity: unapproved
safe-outputs:
  jobs:
    publish:
      description: "Render and publish the wiki page from the memory files, then push them to the memory branch"
      runs-on: ubuntu-latest
      output: "Wiki page published and memory branch updated!"
      permissions:
        contents: write
        issues: write
      env:
        GH_TOKEN: ${{ github.token }}
      steps:
        - name: Checkout trusted changelog helper
          uses: actions/checkout@v7.0.1
          with:
            persist-credentials: false
            sparse-checkout: |
              global.json
              .github/workflows/milestone-changelog/
              tools/Aspire.TestTools/ProcessRunner.cs
            sparse-checkout-cone-mode: false
        - name: Set up .NET
          uses: actions/setup-dotnet@v6.1.0
          with:
            global-json-file: global.json
        - name: Download changelog files
          id: download-changelog
          uses: actions/download-artifact@v8.0.2
          with:
            name: changelog-output
            path: ${{ runner.temp }}/changelog-output
        # Milestone totals come from the fetch-data job, which ran before the agent.
        - name: Download changelog data
          id: download-data
          uses: actions/download-artifact@v8.0.2
          with:
            name: changelog-data
            path: ${{ runner.temp }}/changelog-data
        - name: Publish changelog and update memory branch
          env:
            CHANGELOG_DIR: ${{ steps.download-changelog.outputs.download-path }}
            DATA_DIR: ${{ steps.download-data.outputs.download-path }}
          run: dotnet run .github/workflows/milestone-changelog/changelog.cs -- publish "$CHANGELOG_DIR" "$DATA_DIR"

timeout-minutes: 30

steps:
  - uses: actions/download-artifact@v8.0.2
    with:
      name: changelog-data
      path: /tmp/gh-aw/

# Custom agent files are not included in gh-aw's diagnostic agent artifact.
# A single directory path uploads that directory's contents at the artifact root.
post-steps:
  - name: Upload changelog files
    uses: actions/upload-artifact@v7.0.2
    with:
      name: changelog-output
      path: /tmp/gh-aw/agent/memory/${{ env.MILESTONE }}/
      if-no-files-found: error

---

# Milestone Changelog Generator

Generate and maintain a changelog for the **${PRODUCT} ${MILESTONE} milestone**.
Each run analyzes the next batch of merged PRs and records changelog entries and
PR tracker files in the milestone memory directory. After you call `publish`, a
trusted job renders the wiki page from those files, so you never write the page
markdown yourself.

<!-- Keep the hardcoded values below in sync with the env block above. -->
> **Note:** `${PRODUCT}`, `${REPO}`, `${DOCS_REPO}`, `${MILESTONE_START}`, `${MILESTONE}`, `${PREVIOUS_MILESTONE}`, `${RELEASE_NOTES_URL}`, and `${BATCH_SIZE}` refer to values set in the workflow's
> `env` block (currently **`Aspire`**, **`microsoft/aspire`**, **`microsoft/aspire.dev`**, **`2026-11-05`**, **`17.1`**, **`17.0`**, **`https://aka.ms/aspire/update-latest`**, and **`20`**). All file names,
> titles, and references below derive from those values.

## Important: available tools

Only the commands in the `bash` allow list above are available — **not** all shell
commands. Prefer `cat` and `jq` for JSON processing (parsing, filtering, counting,
transforming). Do **not** `cat` large JSON files in their entirety — use `jq` to
extract only the fields you need.

**Shell syntax restriction:** The bash tool does **not** support shell builtins or
syntax constructs like `for`, `while`, `if`, function definitions, or heredocs.
These will be denied. To perform batch operations (e.g., writing multiple files),
use one of these patterns:
- Pipe data through `xargs` (e.g., `echo '...' | xargs -I{} sh -c '...'` is NOT
  allowed — instead issue one `bash` call per file)
- Use `python3 -c '...'` for complex batch logic
- Issue separate `bash` tool calls for each file (preferred for clarity)

## Configuration

| Setting | Value |
|---------|-------|
| Milestone | `${MILESTONE}` |
| PR batch size | `${BATCH_SIZE}` |
| Wiki page | `${MILESTONE}-Change-log` (rendered by the publish job) |
| Memory branch | `memory/milestone-changelog` |
| Memory directory (read-only) | `/tmp/gh-aw/pr-data/memory/${MILESTONE}/` (pristine copy from memory branch) |
| Memory directory (read-write) | `/tmp/gh-aw/agent/memory/${MILESTONE}/` (pre-seeded copy; agent writes here; pushed by publish job) |
| Change files directory | `changes/` (under memory directories) |
| Batch file | `/tmp/gh-aw/pr-data/batch-prs.json` (computed from all PRs minus processed) |
| PR tracker directory | `prs/` (under memory directories; one JSON file per PR) |
| Docs repo | `${DOCS_REPO}` (repository containing documentation PRs) |
| Docs milestone start | `${MILESTONE_START}` (fetch docs PRs merged on or after this date) |
| Docs batch file | `/tmp/gh-aw/pr-data/batch-docs-prs.json` (unprocessed docs PRs) |
| Docs PR tracker directory | `prs-docs/` (under memory directories; one JSON file per docs PR) |
| Previous milestone | `${PREVIOUS_MILESTONE}` (optional; used to identify the release branch for backport detection) |
| Release notes URL | `${RELEASE_NOTES_URL}` (official release notes page) |

## Step 1: Load existing changelog state

First, read `/tmp/gh-aw/pr-data/batch-prs.json` and
`/tmp/gh-aw/pr-data/batch-docs-prs.json` using the `bash` tool with `jq`
to determine what work is available.

- If `batch-prs.json` is **non-empty**, proceed through all steps (1–6).
- If `batch-prs.json` is **empty** but `batch-docs-prs.json` is non-empty,
  **skip Steps 3 and 4a–4f** (no product PRs to process) but continue through
  Steps 1, 2, 4g, 5, and 6 to process docs PRs and update the wiki.

1. List the files in `/tmp/gh-aw/agent/memory/${MILESTONE}/prs/`.
   Each file is named `{merge-date}-{number}.json` (where `{merge-date}`
   is in `YYYYMMDDTHHmm` format) and contains a single PR tracker entry (see
   Step 5b for the schema). Only processed PRs have tracker files — PRs without
   a file are implicitly unprocessed. If the directory does not exist or is
   empty, no PRs have been processed yet.
2. List the files in `/tmp/gh-aw/agent/memory/${MILESTONE}/changes/`.
   Each file is named `{first-pr-merge-date}-{slug}.json` and contains a changelog
   entry (see Step 5a for the change file schema). Load these as the existing set of
   changelog entries. If the directory does not exist or is empty, there are no
   existing entries.
3. List the files in `/tmp/gh-aw/agent/memory/${MILESTONE}/prs-docs/`.
   Each file is named `{merge-date}-{number}.json` and contains a single docs
   PR tracker entry (see Step 5c for the schema). If the directory does not
   exist or is empty, no docs PRs have been processed yet.

## Step 2: Review the pre-computed data

All paths are under `/tmp/gh-aw/pr-data/`.

| File | Contents |
|------|----------|
| `all-milestone-prs.json` | All merged PRs in the `${MILESTONE}` milestone, sorted by `mergedAt` ascending |
| `batch-prs.json` | Oldest ${BATCH_SIZE} unprocessed product PRs. Includes `authorAssociation`, `files`, and `comments` added by the enrichment step (not available from `gh pr list`) |
| `all-docs-prs.json` | All merged PRs in `${DOCS_REPO}` since `${MILESTONE_START}`, sorted by `mergedAt` ascending |
| `batch-docs-prs.json` | Oldest ${BATCH_SIZE} unprocessed docs PRs (same base fields as product PRs plus `files`, but **without** `authorAssociation` or `comments`) |

Each entry in `batch-prs.json` contains:

| Field | Type | Description |
|-------|------|-------------|
| `number` | number | PR number |
| `title` | string | PR title |
| `body` | string | PR description/body text |
| `author` | object | `{login, is_bot}` — PR author |
| `mergedBy` | object | null | `{login, is_bot}` — user who merged the PR (null if unavailable) |
| `mergedAt` | string | ISO 8601 UTC merge timestamp |
| `labels` | array | Array of `{name}` objects |
| `additions` | number | Total lines added |
| `deletions` | number | Total lines deleted |
| `changedFiles` | number | Number of files changed |
| `authorAssociation` | string | `"MEMBER"`, `"CONTRIBUTOR"`, or `"UNKNOWN"` |
| `files` | array | Array of `{path, additions, deletions, changeType}` objects |
| `comments` | array | Array of `{author, body, createdAt}` objects |

Entries in `batch-docs-prs.json` have the same base fields (from `gh pr list`)
but **without** `authorAssociation` or `comments`.

## Step 3: Process the batch PRs

Read `/tmp/gh-aw/pr-data/batch-prs.json`. This is a JSON array of up to ${BATCH_SIZE}
unprocessed PRs, sorted by `mergedAt` ascending (oldest first). See Step 2 for the
full schema of each entry.

1. **Exclude bot-authored PRs** — remove any PR whose `author.is_bot` is `true`,
   **except** these cases which should be processed normally:
   - `app/copilot-swe-agent` — makes product changes on behalf of developers.
   - **Backport PRs** — PRs whose body contains the word `backport`
     and, upon inspection, appears to be a backport of another PR (e.g.,
     references an original PR number). These are created by backport bots
     and contain the same meaningful changes as their source PRs, just
     targeting a release branch.
   Record each excluded bot PR as an individual tracker file in `prs/` with
   `status: "excluded"` in Step 5b so they are not re-processed on future runs.
2. **Exclude PRs already shipped via backport** — if `${PREVIOUS_MILESTONE}`
   is empty or not set, skip this check entirely. Otherwise, for each batch PR
   whose `mergedAt` is **before** `${MILESTONE_START}` (i.e., the PR was merged
   in the previous milestone window and carried over), check the PR's `body` and
   `comments` (both available in the batch data) for evidence that a backport
   to the previous milestone's release branch was triggered. Look for:
   - A `/backport to release/${PREVIOUS_MILESTONE}` command in comments.
   - A bot comment (e.g., from `github-actions[bot]` or `mergifyio`) confirming
     a backport PR was created targeting `release/${PREVIOUS_MILESTONE}`.
   - Body text stating the PR was backported to `release/${PREVIOUS_MILESTONE}`.
   If a backport was triggered, exclude the PR — its changes already shipped
   in the previous milestone. Set `status: "excluded"` in the PR tracker with
   a comment like `"Backported to release/${PREVIOUS_MILESTONE}"`.
   PRs merged **on or after** `${MILESTONE_START}` should **not** be checked
   for backports — they are new to this milestone by definition.
3. If the batch has fewer than ${BATCH_SIZE} PRs, this is the last batch — after
   processing it, the backlog will be fully caught up.

For each remaining (non-bot) PR, collect all data from the batch: number, title,
author, `mergedBy`, `authorAssociation`, body, labels, changed file paths (`files`
array), and total changed lines (additions + deletions). No additional API calls
are needed — the batch data contains everything required.

### 3a. Processing backport PRs

Backport PRs are identified by checking whether the PR body contains the word
`backport` (case-insensitive). Do **not** match on the standalone word `port` —
it appears too frequently in non-backport contexts (e.g., "containerPort",
"port binding", "transport"). If `backport` is present, inspect the body text
to determine whether the PR is actually a backport of another PR — look for
references to an original PR number (e.g., "Backport of #1234", a markdown
link to another PR, etc.). Their body typically
contains only this backport reference plus a shiproom template that may be unfilled
or partially filled. To process them:

1. **Extract the original PR number** from the body by inspecting the text for
   a reference to the source PR (e.g., "Backport of #1234", or a full URL
   like `https://github.com/${REPO}/pull/1234`).
2. **Fetch the original PR** using `pull_request_read` to get its full title,
   body/description, labels, and changed file paths. Use the original PR's
   content as the primary source for generating the changelog entry.
3. **Use the backport PR's title** (stripping any branch prefix, such as
   `[release/...]`, if present) as the display name if the original PR's title
   is identical. Otherwise prefer the clearer of the two.
4. **Use the backport PR's number** (not the original) in the `prs` array,
   since the backport is the PR that was merged into the milestone.
5. **Use the original PR author** for the community contribution flag
   (Step 4b), since the backport bot is not a meaningful author. Set the
   `author` field in the PR tracker to the original PR's author, not the bot.
   To determine whether the original author is a team member, query:
   ```bash
   gh api "repos/${REPO}/collaborators/<AUTHOR>/permission" --jq '.permission'
   ```
   If the result is `write`, `maintain`, or `admin`, they are `MEMBER`;
   otherwise `CONTRIBUTOR`. Treat `author.is_bot` as `false` (since the
   original author — not the backport bot — is the meaningful contributor).
6. **Set `backport: true`** in the change file for this entry (see Step 5a schema).
   If the backport PR is grouped with an existing entry that was not a backport,
   keep `backport: false` (the entry is not purely backport-derived).

If the original PR number cannot be parsed from the body, fall back to processing
the backport PR using its own title, labels, and changed files (same as a normal PR).

### 3b. Read the PR diff when needed

For PRs with **5,000 or fewer** total changed lines, read the diff if **any** of these
conditions are true:

1. The PR title is vague or generic (e.g., "Fix", "Update", "Cleanup", "Address feedback",
   "Misc changes").
2. The PR body/description is empty or contains only a template with no filled-in details.
3. The changed file paths don't align with what the title/body describe.

When reading the diff, **ignore generated files and playground app changes** — files matching these patterns:
- `*/api/*.cs` (public API surface files)
- `*.Designer.cs`
- `*.xlf`
- `package-lock.json`
- `*.g.cs`
- `*.Generated.cs`
- `playground/*`

For PRs with **more than 5,000** changed lines, skip the diff and rely on the title,
body, labels, and file paths only.

Use the diff to write a more accurate changelog name and description. If the diff
reveals the change is not notable (e.g., pure refactoring despite a misleading title),
apply the filtering rules from Step 4f.

## Step 4: Analyze PRs and generate changelog entries

For each remaining merged PR, produce **one or more**
changelog entries. Most PRs map to a single entry, but a PR that contains multiple
distinct, independently notable changes (e.g., a new feature in the CLI **and** a
bug fix in the Dashboard) should produce a separate entry for each. Every entry
lists the same PR number in its `prs` array.

### 4a. Determine product area

Classify each change into exactly **one** area based on its labels, title, and
changed file paths. When a PR contains changes in multiple areas that are each
independently notable, create a separate entry per area. When one area is clearly
the focus and other file changes are incidental, use a single entry for the primary
area. If a change does not clearly fit any specific area, classify it as **Other**.

| Area | Emoji | Signals |
|------|-------|---------|
| **AppHost** | 🏠 | `src/Aspire.Hosting*/` (except Testing), label contains "hosting" |
| **CLI** | 💻 | `src/Aspire.Cli/`, label contains "cli" |
| **Dashboard** | 📊 | `src/Aspire.Dashboard/`, label contains "dashboard" |
| **Engineering** | 🔧 | `eng/`, CI workflows, build infrastructure |
| **Extensions** | 🧩 | `extension/`, label contains "extension" |
| **Integrations** | 🔌 | `src/Components/`, label contains "integration" |
| **Service Discovery** | 🔍 | `src/Aspire.ServiceDiscovery/` or related packages |
| **Templates** | 📄 | project template files, label contains "template" |
| **Testing** | 🧪 | `src/Aspire.Hosting.Testing/`, label contains "testing" |
| **Other** | 📦 | Changes that don't fit any of the above areas |

### 4b. Determine change type and flags

Classify each change into exactly **one** change type:

| Change type | Signals |
|-------------|----------|
| **New features** | New capability, new resource type, new integration, new command |
| **Improvements** | Enhancement to existing functionality, performance improvement, UX improvement |
| **Bug fixes** | Fix for incorrect behavior, crash fix, regression fix |

Then determine whether either of these optional flags applies:

| Flag | Emoji | When to set |
|------|-------|-------------|
| **Breaking change** | ⚠️ | Removed or renamed API, changed default behavior, migration required |
| **Docs required** | 📝 | Change needs documentation (new feature, changed behavior, new config options, new public API). Always set this for breaking changes. |
| **Community contribution** | 🌍 | PR's `authorAssociation` (from the batch data) is not `MEMBER` or `OWNER`, **and** the PR's `author.is_bot` (from the batch data) is not `true` — i.e., the author is a human external community contributor. For **backport PRs** (Step 3a), use the original PR author's `authorAssociation` and ignore the backport bot's `is_bot` flag. |

The `authorAssociation` field is pre-populated in the batch data by the fetch-data
job. Use it directly — no additional API calls are needed. For **backport PRs**,
the original PR's author is not in the batch; query:
```bash
gh api "repos/${REPO}/collaborators/<AUTHOR>/permission" --jq '.permission'
```
If the result is `write`, `maintain`, or `admin`, they are `MEMBER`; otherwise
`CONTRIBUTOR`.

> **Never infer community-contributor status from fork origin, username, or any
> other heuristic.** Only the collaborator list and `authorAssociation` field are
> authoritative. Team members frequently submit PRs from personal forks.

A change can have zero or more flags. Record them in the change file
(`breaking`, `docsRequired`, and `communityContributors` in Step 5a); the
publish job renders them on the wiki page.

When documentation PRs are matched to an entry in Step 4g, record them in the
entry's `docsPrs` array. Keep `docsRequired` set when docs PRs are linked.

### 4c. Determine owner

Every changelog entry has an **owner** — the team member accountable for the
change. Determine the owner as follows:

1. **Default:** The PR author (`author.login` from the batch data).
2. **Community contribution:** If the PR author is a community contributor
   (i.e., `authorAssociation` is not `MEMBER` or `OWNER`), the owner is the
   person who merged the PR (`mergedBy.login` from the batch data). If
   `mergedBy` is null or missing, fall back to the PR author as owner.
3. **Backport PRs:** Use the original PR's author (per Step 3a item 5). If
   that author is a community contributor, use the backport PR's `mergedBy`
   (or the PR author if `mergedBy` is null).
4. **Grouped entries (Step 4e):** When multiple PRs are grouped into one
   entry, the owner is determined by the **first** (oldest) PR in the group.

Set the `owner` field in the change file (Step 5a) to the owner's GitHub
username (without `@` prefix).

### 4d. Write name and description

- **Emoji**: Choose a single emoji that represents the change. Pick something specific
  and evocative — avoid reusing the area emoji. Examples: 🧭 for navigation, 🚀 for
  performance, 🔒 for security, 🌐 for networking, 📂 for configuration.
- **Name**: A short, user-friendly name for the change. Rewrite the PR title if needed
  for clarity — do not use it verbatim unless it is already clear.
- **Description**: One to two sentences describing the change from an end-user
  perspective. Focus on *what* changed and *why* it matters.

### 4e. Group related PRs

If multiple PRs **within the current batch** represent the same logical change
(e.g., a feature spread across several PRs), combine them into **one** changelog
entry listing all related PR numbers.

Also check whether a new PR extends or refines a feature that already has an
existing change file (loaded in Step 1). If so, **update the existing change file**
rather than creating a new one:
- Add the new PR number to the `prs` array.
- Update `lastMergedAt` if the new PR was merged more recently.
- Enrich the description with additional details if the new PR adds meaningful context
  (e.g., new capabilities, platform support, configuration options).
- Keep the description concise — add detail, don't repeat what's already there.

### 4f. Filtering rules

Apply a strict user-facing filter before creating or updating a changelog entry.
A change is user-facing only when someone using Aspire can observe it in product
behavior, supported APIs, CLI commands, dashboard/extension UX, templates,
integrations, documented configuration, security posture, or meaningful
compatibility/performance behavior. Do not create entries for issues or PRs that
only affect repository operation or the engineering process.

- **Include**: new features, notable bug fixes, breaking changes, performance
  improvements, new integrations, new resource types, and security or
  compatibility changes that have clear user or application-developer impact.
- **Exclude**:
  - Internal refactoring, test-only changes, trivial fixes.
  - Dependency version bumps, documentation-only changes.
  - Routine CI/build maintenance with no meaningful user or developer impact.
  - Agentic workflow, automation, release-engineering, changelog-generation, and
    repository maintenance changes unless the change has a direct user-visible
    effect in a released Aspire product.
- When in doubt about whether a change is user-facing, exclude it and record the
  reason in the PR tracker.

### 4g. Match documentation PRs

Read `/tmp/gh-aw/pr-data/batch-docs-prs.json`. This is a JSON array of up to
${BATCH_SIZE} unprocessed docs PRs from `${DOCS_REPO}`, sorted by `mergedAt`
ascending. Each entry has the same fields as product PRs except
`authorAssociation` and `comments` (which are only enriched for product PRs).

Unlike product PRs (Step 3), **do not exclude bot-authored docs PRs** —
automated docs PRs from bots often contain meaningful documentation updates.
Process them the same as human-authored docs PRs.

If a docs PR is clearly unrelated to the milestone (e.g., it matched the date
filter but documents an unrelated product or version), record it as
`"excluded"` in the docs PR tracker (Step 5c) with a comment explaining why.

For each remaining docs PR, determine whether it documents a changelog entry.
The batch data already contains each docs PR's `title`, `body`, `files`
(changed file paths), and `labels` — no additional API calls are needed. Match by:

1. **Explicit product PR reference** — the docs PR body or title mentions a
   product PR number (e.g., "Documents #1234", links to
   `https://github.com/${REPO}/pull/1234`). Match to the changelog entry
   whose `prs` array contains that number.
2. **Feature name match** — the docs PR title, body, or changed file paths
   clearly correspond to a changelog entry’s name or description
   (e.g., a docs PR titled "Document Redis clustering" matches a changelog
   entry named "Redis clustering support").
3. **Read diff when uncertain** — if the docs PR appears related to the general
   area of a changelog entry but the title, body, and file paths are not enough
   to confidently confirm a match, use `pull_request_read` with `get_diff` on
   the docs PR to inspect its actual content. Use the diff to identify which
   product feature is being documented.
4. **No match** — if the docs PR cannot be confidently matched to any
   changelog entry (even after reading the diff), record it as `"excluded"` in
   the docs PR tracker (Step 5c) with a comment explaining why (e.g.,
   "No matching changelog entry found").

When a match is found:
- Add the docs PR number to the matched change file’s `docsPrs` array.
- Record the docs PR as `"included"` in the docs PR tracker (Step 5c).

A single docs PR may match multiple changelog entries if it documents several
features. Add its number to each matched entry’s `docsPrs` array.

## Step 5: Write state to disk

The write directory `/tmp/gh-aw/agent/memory/${MILESTONE}/` is **pre-seeded**
by the frontmatter with the full contents of the memory branch. It already
contains all existing change files and PR tracker files from previous runs.

Add new files and overwrite updated files in this directory. The publish job
(Step 6) renders the wiki page from every file in this directory, then pushes
the directory to the `memory/milestone-changelog` branch. The publish job also
normalizes JSON formatting, so you do not need to format the files.

Follow the schemas below exactly. The publish job skips change files with
missing or invalid required fields, so a malformed file drops that entry from
the wiki page.

**Important:** All three sub-steps (5a, 5b, 5c) must be completed.

### 5a. Write change files

For each **new or updated** changelog entry produced in Step 4, write a JSON file to:
`/tmp/gh-aw/agent/memory/${MILESTONE}/changes/{first-pr-merge-date}-{slug}.json`

Where:
- `{first-pr-merge-date}` is the merge date of the earliest PR in the entry, in
  `YYYYMMDDTHHmm` format (e.g., `20260422T1830`)
- `{slug}` is a kebab-case slug derived from the entry name (e.g., `new-cli-command`).
  Use only lowercase letters, digits, and hyphens. Truncate to 60 characters.

Create the `changes/` directory (via `mkdir -p`) if it does not exist.

If a changelog entry was updated (e.g., a new PR was grouped with an existing entry
per Step 4e), overwrite the existing change file with the updated content.

Schema:

```json
{
  "area": "CLI",
  "areaEmoji": "💻",
  "backport": false,
  "breaking": false,
  "changeType": "New features",
  "communityContributors": ["@contributor"],
  "description": "Added a new command for scaffolding resources",
  "docsPrs": [456],
  "docsRequired": true,
  "emoji": "🆕",
  "firstMergedAt": "2026-04-20T14:15:00Z",
  "lastMergedAt": "2026-04-22T18:30:00Z",
  "name": "New CLI command",
  "owner": "jamesnk",
  "prs": [1240]
}
```

Field definitions:
- **area**: Product area name (see Step 4a area table)
- **areaEmoji**: Emoji for the product area (see Step 4a area table)
- **backport**: `true` if this entry was generated from a backport PR (Step 3a item 6), `false` otherwise. When grouping: if a backport PR is grouped with an existing non-backport entry, keep `false`
- **breaking**: `true` if this is a breaking change, `false` otherwise
- **changeType**: One of `"New features"`, `"Improvements"`, or `"Bug fixes"`
- **communityContributors**: Array of GitHub usernames (prefixed with `@`) of
  external community contributors. Empty array if none.
- **description**: User-facing description (one to two sentences)
- **docsPrs**: Array of PR numbers from `${DOCS_REPO}` that document this change. Empty array if none.
- **docsRequired**: `true` if documentation is needed or `breaking` is `true`, `false` otherwise
- **emoji**: A single emoji representing the change
- **firstMergedAt**: ISO 8601 UTC timestamp of the earliest PR's merge date
- **lastMergedAt**: ISO 8601 UTC timestamp of the most recent PR's merge date
- **name**: Short, user-friendly name for the change
- **owner**: GitHub username (without `@`) of the team member accountable for this change
- **prs**: Array of PR numbers associated with this entry

### 5b. Update the PR tracker

Write or update individual PR tracker files in:
`/tmp/gh-aw/agent/memory/${MILESTONE}/prs/`

This directory is the **primary source of truth** for which PRs have been processed.
Each merged PR in the milestone gets its own JSON file. Create the `prs/` directory
(via `mkdir -p`) if it does not exist.

Filename format: `{merge-date-time}-{number}.json`

Where:
- `{merge-date-time}` is the PR's merge date in `YYYYMMDDTHHmm` format
  (e.g., `20260422T1830`)
- `{number}` is the PR number (e.g., `1240`)

Example: `20260422T1830-1240.json`

Schema:

```json
{
  "author": "username",
  "comment": "New CLI command for scaffolding resources",
  "mergedAt": "2026-04-22T18:30:00Z",
  "number": 1240,
  "runDate": "2026-04-27T03:49:58Z",
  "status": "included",
  "title": "Add scaffolding command to CLI"
}
```

Field names use camelCase to match the `gh pr list --json` output format.

Field definitions:
- **author**: GitHub username of the PR author
- **comment**: Brief explanation of why the PR was included or excluded
  (e.g., "New resource type for Redis clustering", "Bot dependency bump",
  "Test-only changes to playground apps")
- **mergedAt**: ISO 8601 UTC merge timestamp
- **number**: PR number
- **runDate**: ISO 8601 UTC timestamp of the workflow run that processed this PR
- **status**: One of `"included"` or `"excluded"`
- **title**: Original PR title

To build/update:
1. Read existing PR tracker files from
   `/tmp/gh-aw/agent/memory/${MILESTONE}/prs/` (if any exist). To check
   whether a tracker file already exists for a given PR, search for a file whose
   name ends with `-{number}.json` (e.g., `*-1240.json`). The PR number suffix
   is unique, so this is sufficient.
2. For each PR in the current batch, create or update its tracker file: set
   `status` to `"included"` or `"excluded"`, set `comment` to a brief
   explanation, and set `runDate` to the current ISO 8601 UTC timestamp.
   Populate `author` from `author.login` and `title` from the batch data
   (`batch-prs.json`).

Do **not** create tracker files for unprocessed PRs. PRs without a tracker file
are implicitly unprocessed — the frontmatter script already treats absent PRs as
unprocessed when computing the batch.

### 5c. Update the docs PR tracker

Write or update individual docs PR tracker files in:
`/tmp/gh-aw/agent/memory/${MILESTONE}/prs-docs/`

This directory tracks which docs PRs from `${DOCS_REPO}` have been processed.
Each processed docs PR gets its own JSON file. Create the `prs-docs/` directory
(via `mkdir -p`) if it does not exist.

Filename format: `{merge-date-time}-{number}.json`

Where:
- `{merge-date-time}` is the docs PR’s merge date in `YYYYMMDDTHHmm` format
- `{number}` is the docs PR number

Example: `20260425T1000-456.json`

Schema:

```json
{
  "author": "username",
  "comment": "Documents new CLI scaffolding command",
  "mergedAt": "2026-04-25T10:00:00Z",
  "number": 456,
  "runDate": "2026-04-27T03:49:58Z",
  "status": "included",
  "title": "Document scaffolding command"
}
```

Field definitions:
- **author**: GitHub username of the docs PR author
- **comment**: Brief explanation of why the docs PR was included or excluded
- **mergedAt**: ISO 8601 UTC merge timestamp
- **number**: Docs PR number (in `${DOCS_REPO}`)
- **runDate**: ISO 8601 UTC timestamp of the workflow run that processed this docs PR
- **status**: One of `"included"` (matched to at least one changelog entry) or `"excluded"` (not relevant to the milestone)
- **title**: Original docs PR title

## Step 6: Publish the changelog

After all memory files are written, call `publish` with no arguments. Do
**not** write the wiki page markdown yourself. The publish job:

1. Normalizes the JSON formatting of every file in
   `/tmp/gh-aw/agent/memory/${MILESTONE}/`.
2. Renders the wiki page from all change files and PR tracker files in that
   directory, including the Table of Contents, What's New, and footer counts.
3. Pushes the wiki page, then pushes the directory to the memory branch.

If the wiki push fails, the memory branch is not updated, so unprocessed PRs
will be retried on the next run.

## Important rules

- **Never remove existing change files.**
- **Never delete an existing PR tracker file.**
- If no new PRs were found since the last run, do not modify the existing entries.
- Keep descriptions concise ? this is a changelog, not release notes prose.
