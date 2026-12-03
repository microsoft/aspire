---
description: |
  Twice-daily dependency security reconciliation for microsoft/aspire. Reads the
  open Dependabot alerts (including malware alerts) and the code scanning alerts
  that map to a package or action version, then reconciles every alert against
  the open Dependabot pull requests:

    1. When an open Dependabot PR fixes an alert, the agent requests approval via
       the `approve-dependabot-pr` safe-output job. That job re-verifies every
       gate deterministically (Dependabot author, manifest-only diff, no new
       package source, green CI, non-breaking version change, 7-day cooldown)
       before the Aspire bot App submits an APPROVE review.
    2. When no Dependabot PR covers an alert, the agent upgrades the affected
       manifests itself and opens a single `auto-sec` labeled PR, or updates the
       already-open `auto-sec` PR instead of opening another.

  Alert details never leave the run: PR bodies and summaries describe the
  package upgrades only, and the run summary contains counts.

max-daily-ai-credits: -1

on:
  schedule:
    - cron: "17 */12 * * *"   # Every 12 hours (00:17 and 12:17 UTC)
  workflow_dispatch:

# Only run in the canonical repository, on main. Forks have neither the alerts
# nor the Aspire bot App secrets. A dispatch from another branch would load that
# branch's gate module and base the auto-sec branch on its manifests while
# reconciling main's alerts.
if: github.repository == 'microsoft/aspire' && github.ref == 'refs/heads/main'

# Never run two reconciliations at once: both would target the same auto-sec
# branch and could race on approvals.
concurrency:
  group: auto-sec
  cancel-in-progress: false

timeout-minutes: 60

# The agent is read-only. Dependabot and code scanning use separate GITHUB_TOKEN
# permissions; security-events alone cannot read Dependabot alerts.
# https://github.blog/changelog/2026-09-03-github-actions-early-september-2026-updates/
# Approvals, PR creation, and pushes happen in separate safe-output jobs.
permissions:
  contents: read
  pull-requests: read
  security-events: read
  vulnerability-alerts: read
  copilot-requests: write

network:
  allowed:
    - defaults
    - github
    - node
    - python
    - dotnet
    # Approved dnceng feeds from NuGet.config and .npmrc.
    - pkgs.dev.azure.com
    - dnceng.pkgs.visualstudio.com

tools:
  edit:
  # Package managers are needed to regenerate lockfiles. The prompt requires
  # `--ignore-scripts` (npm, yarn) or `--lockfile-only` (pnpm, via corepack) so no
  # dependency install script runs in the agent.
  bash: ["cat", "ls", "grep", "head", "tail", "wc", "jq", "sed", "find", "diff", "git", "node", "npm", "yarn", "corepack", "uv"]
  github:
    toolsets: [repos, pull_requests]
    # Dependabot and the Aspire bot author the PRs this workflow reconciles. The
    # default integrity filter would hide them; the server stays scoped to this
    # repository through `allowed-repos`. The server uses the workflow token (not
    # the Aspire bot App) because a minted App token would also request the
    # workflow's `security-events` permission, which the App does not need.
    min-integrity: none
    allowed-repos:
      - microsoft/aspire

pre-agent-steps:
  # The container backend appends to this file. Creating it as the runner keeps
  # the post-agent scrub able to rewrite it without relaxing access permissions.
  - name: Initialize runner-owned safe outputs
    env:
      GH_AW_SAFE_OUTPUTS: ${{ steps.set-runtime-paths.outputs.GH_AW_SAFE_OUTPUTS }}
    run: |
      set -euo pipefail
      umask 077
      set -o noclobber
      : > "${GH_AW_SAFE_OUTPUTS}"
  # Pin the exact uv release so each run executes reviewed tooling; bump deliberately.
  - name: Install uv
    run: pipx install uv==0.12.22
  # The agent can write to the checkout, so the post-agent scrub step runs this
  # copy of the gate module, taken before the agent starts and stored outside the
  # agent sandbox mounts. A second copy goes into the untracked `.auto-sec` input
  # directory so the agent can run `preflight` from the current workflow revision
  # even after checking out an older auto-sec branch whose helper predates it. That
  # copy is advisory only; the scrub never trusts it.
  - name: Copy gate module for the agent output scrub
    run: |
      mkdir -p "${RUNNER_TEMP}/auto-sec-gate" .auto-sec
      cp .github/workflows/auto-sec/auto-sec.js "${RUNNER_TEMP}/auto-sec-gate/auto-sec.js"
      cp .github/workflows/auto-sec/auto-sec.js .auto-sec/auto-sec.js
  - name: Collect alerts and Dependabot pull requests
    env:
      GH_TOKEN: ${{ github.token }}
      REPO: ${{ github.repository }}
    run: bash .github/workflows/auto-sec/collect.sh

# Runs in the agent job after the framework's secret-redaction slot (whose parser
# the hardening pass withholds), before the step
# summaries, the safe-output ingestion, and the public `agent` artifact upload. The
# agent reads private alert details, so this deletes its transcript and logs, drops
# free-text outputs, and empties the outputs and patches if anything is off-template.
secret-masking:
  steps:
    # AWF runs its containers through sudo, so the firewall and proxy logs under
    # /tmp/gh-aw/sandbox are root-owned. gh-aw reclaims them in "Print firewall logs",
    # which runs after the scrub and is withheld, so the scrub could not delete them.
    # Reclaim ownership first; output is discarded because paths can be private.
    # https://github.com/github/gh-aw-actions/blob/53d0749e19424a918acd82b4d140264ce48f2f14/setup/sh/print_firewall_logs.sh
    - name: Reclaim agent work directory ownership for the scrub
      id: auto_sec_reclaim
      if: always()
      run: |
        exec >/dev/null 2>&1
        sudo -n chown -R "$(id -u):$(id -g)" -- /tmp/gh-aw || true
        sudo -n chmod -R u+rwX -- /tmp/gh-aw || true
    - name: Scrub auto-sec agent transcript and outputs
      id: auto_sec_scrub
      if: always()
      uses: actions/github-script@3a2844b7e9c422d3c10d287c895573f7108da1b3 # v9.0.0
      env:
        GH_AW_SAFE_OUTPUTS: ${{ steps.set-runtime-paths.outputs.GH_AW_SAFE_OUTPUTS }}
      with:
        script: await require(`${process.env.RUNNER_TEMP}/auto-sec-gate/auto-sec.js`).runAgentOutputScrub({ core, github, context });

# The compiler has no post-agent publication condition hook. After compiling, run
# node .github/workflows/auto-sec/publication-guard.js to gate every later agent step
# on this scrub's successful outcome and explicit publication_ready output, and
# restrict uploads to validated outputs and the two canonical patch filenames.
# Telemetry-dependent summaries report withholding instead of parsing writable files.
# The same pass suppresses host-shell streams before the gateway and agent start,
# and withholds pre-scrub diagnostic parsers that could re-emit private log content.

safe-outputs:
  github-app:
    client-id: ${{ secrets.ASPIRE_BOT_APP_ID }}
    private-key: ${{ secrets.ASPIRE_BOT_PRIVATE_KEY }}
    owner: "microsoft"
    repositories: ["aspire"]
  # These outputs carry free agent text into public issues, and the agent sees private
  # alert details, so they are never published. The agent-job scrub also drops them.
  report-missing-tool:
    create-issue: false
  report-missing-data:
    create-issue: false
  report-incomplete:
    create-issue: false
  report-failure-as-issue: false
  create-pull-request:
    max: 1
    title-prefix: "[auto-sec] "
    labels: [auto-sec]
    draft: false
    # One long-lived branch keeps at most one auto-sec PR open. `recreate-ref`
    # lets the branch be reused after a closed bot PR; the live create gate below
    # rejects any open PR or a stale ref not still bound to that closed bot flow.
    preserve-branch-name: true
    recreate-ref: true
    allowed-branches: ["auto-sec/security-updates"]
    if-no-changes: ignore
    # Use the `am` patch transport so the patch content gate below inspects exactly
    # what the handler applies; a bundle would bypass it.
    patch-format: am
    allowed-files: &auto-sec-files
      - "**/package.json"
      - "**/package-lock.json"
      - "**/npm-shrinkwrap.json"
      - "**/yarn.lock"
      - "**/pnpm-lock.yaml"
      - "**/uv.lock"
      - "**/pyproject.toml"
      - "Directory.Packages.props"
      - "**/Directory.Packages.props"
      - "package.json"
      - "package-lock.json"
      - "yarn.lock"
      - "uv.lock"
      - "pyproject.toml"
    # The upgrade manifests are this workflow's purpose, so they are excluded from
    # gh-aw's protected-file guard. Feed and SDK configuration (NuGet.Config,
    # global.json, .npmrc) and anything under .github/ stay protected.
    protected-files: &auto-sec-protected
      policy: blocked
      exclude:
        - package.json
        - package-lock.json
        - npm-shrinkwrap.json
        - yarn.lock
        - pnpm-lock.yaml
        - uv.lock
        - pyproject.toml
        - Directory.Packages.props
  push-to-pull-request-branch:
    max: 1
    target: "*"
    required-labels: [auto-sec]
    required-title-prefix: "[auto-sec]"
    # The branch-protection pre-flight requests `administration: read`, which the
    # Aspire bot App installation does not grant (422 on token mint). The
    # auto-sec branch is a bot-owned topic branch and is never protected.
    check-branch-protection: false
    if-no-changes: ignore
    patch-format: am
    allowed-files: *auto-sec-files
    protected-files: *auto-sec-protected
  # Runs in the safe_outputs job after its checkout and before the handlers.
  # Creation must not reset an active or unowned branch; pushes must target the
  # open bot-authored auto-sec/security-updates PR in this repository.
  # The conditions match the
  # job's checkout step, which only runs when a code-writing output was emitted.
  steps:
    - name: Restrict creation to an unused or closed bot branch
      if: (!cancelled()) && contains(needs.agent.outputs.output_types, 'create_pull_request')
      uses: actions/github-script@3a2844b7e9c422d3c10d287c895573f7108da1b3 # v9.0.0
      env:
        GH_AW_AGENT_OUTPUT: ${{ steps.setup-agent-output-env.outputs.GH_AW_AGENT_OUTPUT }}
      with:
        script: |
          const gate = require(`${process.env.GITHUB_WORKSPACE}/.github/workflows/auto-sec/auto-sec.js`);
          await gate.runCreateTargetGate({ github, context, core });
    - name: Restrict pushes to the auto-sec branch
      if: (!cancelled()) && contains(needs.agent.outputs.output_types, 'push_to_pull_request_branch')
      uses: actions/github-script@3a2844b7e9c422d3c10d287c895573f7108da1b3 # v9.0.0
      env:
        GH_AW_AGENT_OUTPUT: ${{ steps.setup-agent-output-env.outputs.GH_AW_AGENT_OUTPUT }}
      with:
        script: |
          const gate = require(`${process.env.GITHUB_WORKSPACE}/.github/workflows/auto-sec/auto-sec.js`);
          await gate.runPushTargetGate({ github, context, core });
    # The file allowlist admits executable manifests, so this gate fails the job
    # unless every changed manifest is a dependency-version-only edit of its full
    # base file and no file adds an unapproved package source. Because the patch
    # is public, no added line may contain advisory text and comment-capable
    # lockfiles may not gain comments. JSON lockfile additions must use recognized
    # dependency-data syntax, not free-text metadata. Each patch artifact is checked
    # independently even when another artifact changes the same path.
    - name: Validate auto-sec patch contents
      if: (!cancelled()) && (contains(needs.agent.outputs.output_types, 'create_pull_request') || contains(needs.agent.outputs.output_types, 'push_to_pull_request_branch'))
      uses: actions/github-script@3a2844b7e9c422d3c10d287c895573f7108da1b3 # v9.0.0
      with:
        script: |
          const gate = require(`${process.env.GITHUB_WORKSPACE}/.github/workflows/auto-sec/auto-sec.js`);
          await gate.runPatchContentGate({ github, context, core });
    # The agent sees private alert details, so every string the handlers publish (PR
    # title and body, push message, commit authors and messages) must match the fixed
    # templates in the prompt. Anything else fails the job before a handler runs.
    - name: Validate auto-sec public text
      if: (!cancelled()) && (contains(needs.agent.outputs.output_types, 'create_pull_request') || contains(needs.agent.outputs.output_types, 'push_to_pull_request_branch'))
      uses: actions/github-script@3a2844b7e9c422d3c10d287c895573f7108da1b3 # v9.0.0
      env:
        GH_AW_AGENT_OUTPUT: ${{ steps.setup-agent-output-env.outputs.GH_AW_AGENT_OUTPUT }}
      with:
        script: |
          const gate = require(`${process.env.GITHUB_WORKSPACE}/.github/workflows/auto-sec/auto-sec.js`);
          await gate.runPublicTextGate({ core, github, context });
  jobs:
    approve-dependabot-pr:
      name: "Approve Dependabot PR"
      description: |
        Request an approval for an open Dependabot pull request that fixes at
        least one open alert. Emit one item per pull request. The job re-checks
        every gate (Dependabot author, manifest-only diff, no new package source,
        green CI, non-breaking update, 7-day cooldown, fixes an open alert) and
        silently skips pull requests that fail any of them.
      # The framework caps an output type at one item unless the job declares a
      # larger max. The approval job itself bounds attempts with MAX_APPROVALS in
      # auto-sec.js, so keep the two values equal.
      max: 10
      runs-on: ubuntu-latest
      needs: [safe_outputs]
      permissions:
        contents: read
        pull-requests: read
        checks: read
        statuses: read
        security-events: read
        vulnerability-alerts: read
      inputs:
        pr_number:
          description: "Number of the open Dependabot pull request."
          required: true
          type: number
        head_sha:
          description: "Full 40-character head commit SHA the request was evaluated against."
          required: true
          type: string
      steps:
        - name: Check out gate module
          uses: actions/checkout@v7.0.1
          with:
            persist-credentials: false
            path: _gate
            sparse-checkout: |
              .github/workflows/auto-sec/auto-sec.js
            sparse-checkout-cone-mode: false
        - name: Mint aspire-bot token
          id: approver-token
          uses: actions/create-github-app-token@v3.2.0
          with:
            client-id: ${{ secrets.ASPIRE_BOT_APP_ID }}
            private-key: ${{ secrets.ASPIRE_BOT_PRIVATE_KEY }}
            owner: microsoft
            repositories: aspire
            permission-pull-requests: write
        - name: Verify gates and approve
          uses: actions/github-script@3a2844b7e9c422d3c10d287c895573f7108da1b3 # v9.0.0
          env:
            APPROVER_TOKEN: ${{ steps.approver-token.outputs.token }}
            AUTO_SEC_BOT_LOGIN: aspire-repo-bot[bot]
          with:
            script: |
              const gate = require(`${process.env.GITHUB_WORKSPACE}/_gate/.github/workflows/auto-sec/auto-sec.js`);
              const approver = getOctokit(process.env.APPROVER_TOKEN);
              await gate.runApprovalJob({ github, approver, context, core });
---

# Auto-sec dependency reconciliation

You reconcile the open dependency security alerts of `microsoft/aspire` against the
open Dependabot pull requests. Every alert must end this run in exactly one of
these states:

- **dependabot-pr**: an open Dependabot PR fixes it, and you requested approval.
- **auto-sec-pr**: you fixed it in the single `auto-sec` pull request.
- **blocked**: it cannot be fixed safely this run (reason codes below).

## Rules that are never negotiable

1. **Never** change a package source or feed: do not edit `NuGet.config`,
   `.npmrc`, `.yarnrc*`, `global.json`, `uv.toml`, pip index settings, or any
   `registry`/`resolved`/`source` URL in a lockfile to a new source. Only the
   dnceng public feeds (`https://pkgs.dev.azure.com/dnceng/public/_packaging/...` and
   `https://dnceng.pkgs.visualstudio.com/public/_packaging/...`) and sources the file
   already uses are acceptable.
2. **7-day cooldown.** Never propose a version published less than 7 days ago.
   Check every candidate version with:
   `node .github/workflows/auto-sec/auto-sec.js lookup <npm|pip|nuget> <name> <version>`
   and use it only when `cooldown_satisfied` is `true`. Pick the lowest version that
   is at or above the first patched version and satisfies the cooldown.
3. **Non-breaking only.** Stay within the current major version (within the current
   minor for `0.x`). If the only fix is a breaking upgrade, mark the alert
   `blocked: breaking-upgrade-required`.
4. **No advisory details in public output.** PR titles, bodies, commit messages,
   and safe-output text may name packages and versions only. Never mention GHSA or
   CVE ids, severities, vulnerability descriptions, or the words "vulnerability",
   "exploit", or "malware".
5. Never run dependency install scripts or build backends. Always pass
   `--ignore-scripts` to `npm` and `yarn`, `--lockfile-only` to `pnpm` (which then
   never runs scripts), and `--no-build` to `uv`.
   Never edit files outside dependency manifests and lockfiles.

## Inputs

The pre-agent step wrote these private files (read them with `cat`/`jq`).
The compiled logging boundary suppresses gateway/agent stdout and stderr before
execution; the later scrub separately prevents transcript and artifact publication.
Do not print alert contents into public safe outputs:

- `.auto-sec/alerts.json`: open Dependabot alerts. `malware: true` marks malware
  alerts; they have no `first_patched_version`, and the only fix is moving to a
  version outside every `vulnerable_ranges` entry. Never remove a dependency; if no
  such non-breaking version exists, mark the alert `blocked: no-safe-version`.
- `.auto-sec/code-scanning.json`: `version_alerts` are code scanning alerts tied to
  an action or package version; `other_rule_counts` are code findings that are out
  of scope for this workflow.
- `.auto-sec/dependabot-prs.json`: open Dependabot PRs with parsed `updates`
  (`name`, `from`, `to`), changed `files`, a `checks` rollup, and
  `covered_alerts`: the alert numbers the PR provably fixes, computed by the same
  module the approval job uses, and `already_approved`: whether the approval bot
  already approved the current head.
- `.auto-sec/auto-sec-prs.json`: open pull requests labeled `auto-sec`.
- `.auto-sec/plan.json`: the precomputed disposition of every alert, produced by the
  same module that gates publication. `counts` totals the dispositions. `fixes` lists
  the exact `manifest_path`, `package`, `from`, and `to` of each change to make (the
  lowest stable, non-breaking release that is outside every advisory range and past the
  7-day cooldown). `alerts` gives each alert's `disposition`: `dependabot-pr`, `fix`,
  `blocked` (with its `reason` code), or `agent` (the planner could not decide; its
  `note` says why). Treat the plan as authoritative. Do not re-derive versions,
  cooldowns, or blocked reasons for alerts it has already decided, and do not stop
  early: apply every entry in `fixes`.
- `.github/dependabot.yml`: the repository Dependabot configuration (its
  `cooldown.default-days: 7` is the policy the cooldown rule enforces).

## Step 1: Match alerts to Dependabot PRs

Use each PR's `covered_alerts` as the only source of truth for which alerts it
fixes. Do not match alerts to PRs yourself: a PR covers an alert only when the
alert number is listed in that PR's `covered_alerts`.

For every PR with a non-empty `covered_alerts` that is **not** a GitHub Actions
update and whose `already_approved` is `false`, emit one `approve_dependabot_pr`
item with `pr_number` and the full `head_sha`, up to 10 items per run (the approval
job's per-run limit). An `already_approved` PR already has the bot's approval at
its current head, so requesting it again wastes the quota; still treat its alerts
as covered. When more than 10 PRs qualify, request the PRs that cover the most
alerts first, then the lowest PR numbers. The approval job verifies green CI,
the cooldown, the manifest-only diff, the package source, and the version change
itself, and skips PRs that fail any check, so request approval even when CI is
still running. Still treat alerts as covered by the PR; do not duplicate the fix in
the auto-sec PR. The approval job never approves a PR that updates a package with a
`malware: true` alert; such PRs stay with a human reviewer, so do not request
approval for them, but still treat the alert as covered by the PR.

## Step 2: Fix the remaining alerts in the auto-sec PR

The alerts to fix are the entries in `.auto-sec/plan.json` `fixes`. Each `fixes` entry
already names the manifest, package, current version, and the exact target version, so
apply it with the matching ecosystem command below and do not choose another version.
Entries with `disposition: blocked` keep the planned `reason`; do not retry them.
Entries with `disposition: agent` are the only alerts you evaluate yourself, using the
ecosystem rules below (including `lookup` for NuGet and the registry-failed cases); use
`blocked: update-failed` if they still cannot be resolved. If a command for a `fixes`
entry fails, revert that directory and report those alerts as `blocked: update-failed`;
a failure in one directory never stops the remaining entries.

**Choose the working branch.**

- If `.auto-sec/auto-sec-prs.json` has an open PR on `auto-sec/security-updates`,
  update that PR: `git fetch origin auto-sec/security-updates` then
  `git checkout -B auto-sec/security-updates FETCH_HEAD`. Merge in the latest
  default branch only if the PR can no longer be cleanly updated
  (`git fetch origin main && git merge --no-edit FETCH_HEAD`); if that conflicts,
  mark the remaining alerts `blocked: auto-sec-pr-conflict` and stop.
- Otherwise start from the current checkout:
  `git checkout -B auto-sec/security-updates`.

Skip alerts the existing auto-sec PR already fixes.

**Fix by ecosystem.** Change only the alert's own manifest directory.

Each patch must contain a real reconstructed dependency version change; never
submit a metadata-only patch. Regenerate integrity/checksum/hash and other package
metadata only for the specific entry whose version changes. An unrelated upgrade
or another copy of the same package does not authorize editing an unchanged entry.
New or re-keyed entries at an already installed version must preserve its metadata.
Preserve npm project/package identities. npm workspace-root selectors and pnpm
importer/snapshot references must select installed targets with matching version
changes, without changing the consumer's artifact metadata. If other metadata
regeneration on an unchanged owner is required, report `blocked: update-failed`.

- **npm** (`package-lock.json`): in the manifest directory run
  `npm install <name>@<version> --package-lock-only --ignore-scripts` for direct
  dependencies. For transitive dependencies, prefer
  `npm update <name> --package-lock-only --ignore-scripts`; if the parent pins an
  old range, update an existing `overrides` version in `package.json`. Edit only
  single-bound selectors (such as exact, caret, or tilde versions); leave compound
  selectors such as `>=1 <2` unchanged, or report `blocked: update-failed` when the
  fix requires changing one. The policy cannot verify every bound of a compound
  selector. Do not add
  new entries: the manifest gate permits only version-token replacements. If a
  fix requires a new override, mark the alert `blocked: update-failed`.
  Keep the registry the lockfile already uses.
  In JSON lockfiles, add dependency data only inside recognized npm dependency maps
  or package entries. Do not add arbitrary metadata keys, even when their values
  look like versions, and do not duplicate JSON properties.
- **yarn** (`yarn.lock`): use `yarn up <name>@<version> --mode=update-lockfile`
  (Berry) or `yarn upgrade <name>@<version> --ignore-scripts` (classic), whichever
  matches the directory, or update an existing `resolutions` version for transitive
  dependencies. If a new entry is required, mark it `blocked: update-failed`.
- **pnpm** (`pnpm-lock.yaml`): in the manifest directory run
  `corepack pnpm update <name>@<version> --lockfile-only` for direct dependencies.
  For transitive dependencies, update an existing `pnpm.overrides` version in
  `package.json`, then run `corepack pnpm install --lockfile-only`. If a new entry
  is required, mark it `blocked: update-failed`. Never run
  `npm` or `yarn` in a pnpm directory; they would write a second lockfile.
- **pip** (`uv.lock`): in the project directory run
  `uv lock --no-build --upgrade-package <name>==<version>`. `--no-build` stops uv
  from running a source distribution's build backend to read its metadata. If uv
  cannot resolve without building from source, mark the alert
  `blocked: source-build-required`.
- **nuget** (`Directory.Packages.props`): update a `PackageVersion` entry only
  when its `Version` is a literal and the lookup reports
  `available_on_approved_feed: true`. If the `Version` is an MSBuild property
  (for example `$(MicrosoftExtensionsAIVersion)`), the version is shared or flows
  from Arcade dependency flow through `eng/Versions.props`; do not replace it with
  a literal. Mark the alert `blocked: nuget-version-managed`. Otherwise, if the
  version is not mirrored, mark it `blocked: nuget-not-mirrored`. Never add a feed.
- **actions** and version-mapped code scanning alerts: do not edit workflow
  files. Mark them `blocked: actions-pin-requires-maintainer`; action pins must be
  updated together with the repository Actions allow-list.
- **Any other ecosystem or manifest** (for example Maven `pom.xml`, Gradle, Go
  modules, Cargo, or pip `requirements.txt`): this workflow cannot approve or fix
  it. Mark the alert `blocked: unsupported-ecosystem`; Dependabot PRs for these
  ecosystems stay with a human reviewer.

For `agent` entries only: if no compliant version exists yet, use
`blocked: no-version-past-cooldown`. If a command fails or the result does not
resolve, revert that directory with `git checkout -- <dir>` and use
`blocked: update-failed`.

After the edits, review `git diff --stat` and `git diff` for each lockfile. All
lockfile additions are restricted to recognized dependency/version/artifact
data; new metadata such as descriptions, notes, funding, or license text is not
supported. If regeneration requires unsupported metadata, revert that directory
and mark it `blocked: update-failed`.

Stage only the modified tracked manifests and lockfiles with
`git add -u -- <paths>`; never use `git add .` or `git add -A`, because the
private `.auto-sec` inputs are untracked. Then, before committing, run:

`node .auto-sec/auto-sec.js preflight`

This runs the same patch-content checks as the publication scrub, using the
helper copy taken from the current workflow revision (the working branch may
carry an older `.github/workflows/auto-sec/auto-sec.js` without `preflight`; do
not run that one). It also verifies that the generated commit message and PR
table rows fit the publication templates and row limit. If it exits
nonzero, revert every rejected directory in both the index and the working tree
with `git restore --source=HEAD --staged --worktree -- <dir>`, mark its alerts
`blocked: update-failed`, and rerun preflight on whatever remains staged; do not
commit or emit a PR output for a rejected patch.
If it succeeds, use its `commit_message` exactly for the commit and push message,
and paste its `pr_table_rows` exactly into a new PR body. Do not derive either
summary from the alert list or from package names mentioned elsewhere in the
diff. Do not stage any additional files after preflight.

Summary rows match the exact manifest, package, old version, and new version in
the fully reconstructed patch, with exactly one row per manifest/package/target
and no omitted updates. Missing trusted bases or unsupported scalar encodings
block publication.

Confirm
only dependency manifests changed, no new registry host appears, and every version
change is within the same major. Commit once with exactly this message: the subject
`Update dependencies`, a blank line, then one line per distinct package/from/target
tuple (`<name> <from> -> <to>`, for example `lodash 4.17.20 -> 4.17.21`).
Cover every reconstructed prior version and target; identical tuples repeated
across manifests appear only once. Empty, partial, and duplicate summaries are
rejected, including case and version-prefix aliases. Each commit must describe
its own changes, and a push message must cover the complete emitted patch batch.
Intermediate-only targets absent from the final reconstructed files remain blocked.
Do not invent a prior version for a newly introduced package. Use the default
git identity; never pass `--author` or change `user.name`/`user.email`. The
safe-output job rejects any other commit message, author, title, or body.

**Emit the safe output.**

Emit at most one code-writing output: create or push, never both. Duplicate
code-writing requests are rejected before publication.

- Existing auto-sec PR: emit `push_to_pull_request_branch` with that PR's number and
  the same commit message as `message`.
- No existing PR, and you committed changes: emit `create_pull_request` with branch
  `auto-sec/security-updates`, title `Automated dependency updates`, and this body:

  ```markdown
  This is an automated pull request created by the auto-sec workflow.

  It updates the following dependencies to newer, non-breaking versions that have
  been published for at least 7 days and resolve from the existing package sources:

  | Package | Manifest | From | To |
  | --- | --- | --- | --- |
  | ... | ... | ... | ... |

  This table records the initial update batch. Subsequent automated updates are
  listed in the commit history; review the full branch diff for the current changes.

  No package sources or feeds were changed. Please review the lockfile diffs and
  CI results before merging.
  ```

  Use exactly this text with one table row per updated package
  (`| <name> | <manifest path> | <from> | <to> |`); each row's package and target
  version must appear in your commit.

- Nothing to change: emit no PR output.

## Step 3: Report

Finish with a single `noop` message containing counts only, in exactly this form:
`alerts=12 dependabot-pr=3 auto-sec-pr=6 blocked=3 (nuget-not-mirrored=1, breaking-upgrade-required=2) code-findings-out-of-scope=344`.
Omit the parenthesized breakdown only when `blocked=0`. Otherwise include unique
reason codes with positive counts summing exactly to `blocked`, using only the codes
defined above. Start from `.auto-sec/plan.json` `counts`: `dependabot-pr` and the
`blocked` reasons are already final; `fix` alerts count as `auto-sec-pr` unless their
directory failed (move those to `blocked: update-failed`), and each `agent` alert
counts under the state you resolved it to. Every in-scope alert must have exactly one disposition:
`alerts = dependabot-pr + auto-sec-pr + blocked`. The alert total includes both
Dependabot alerts (including malware) and version-mapped code scanning alerts.
The scrub binds both totals to a runner-owned snapshot from collection; editing
the input files or inventing totals fails publication.
Do not list package names, alert numbers, or advisory ids in this
message; any other text fails the run. Do not emit `report_missing_tool`, `report_missing_data`,
or `report_incomplete`; they are dropped.
