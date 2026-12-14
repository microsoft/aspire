---
description: |
  Assesses merged microsoft/aspire pull requests for impact on the agent skills
  published from microsoft/aspire-skills. When a merged change makes skill
  guidance inaccurate, it opens one draft proposal on the aspire-skills `dev`
  branch and comments on the source PR with a link. Uncertain impact is reported
  on the source PR for human triage instead of being turned into guidance.
  Disabled unless the PR_SKILLS_CHECK_MODE repository variable enables it. The
  workflow never merges or marks proposals ready. See docs/ci/pr-skills-check.md.

on:
  pull_request:
    types: [closed]
    branches:
      - main
      - release/*
    # Only changes that can alter CLI commands, AppHost APIs, deployment, or
    # templates can make skill guidance stale. Unrelated merges never start a run.
    paths:
      - src/Aspire.Cli/**
      - src/Aspire.Hosting*/**
      - src/Aspire.AppHost.Sdk/**
      - src/Aspire.ProjectTemplates/**
  workflow_dispatch:
    inputs:
      pr_number:
        description: "Merged microsoft/aspire PR number to assess"
        required: true
        type: string
  stale-check: false

# Disabled by default. PR_SKILLS_CHECK_MODE is a repository Actions variable:
#   unset or any other value -> no runs
#   dispatch                 -> manual runs only, for a maintainer canary
#   enabled                  -> merged PRs and manual runs
if: >-
  github.repository == 'microsoft/aspire'
  && (
    (github.event_name == 'workflow_dispatch'
      && (vars.PR_SKILLS_CHECK_MODE == 'dispatch' || vars.PR_SKILLS_CHECK_MODE == 'enabled'))
    || (github.event.pull_request.merged == true && vars.PR_SKILLS_CHECK_MODE == 'enabled')
  )

# Serialize runs for the same source PR so a rerun cannot race the trusted
# duplicate check below.
concurrency:
  group: pr-skills-check-${{ github.event.pull_request.number || github.event.inputs.pr_number }}
  cancel-in-progress: false

max-turns: 40

checkout:
  # Check out aspire-skills exactly once, as the current workspace, because
  # proposals are authored there. A second checkout of the same repository would
  # shadow this entry in gh-aw's checkout manifest; see pr-docs-check.md.
  - repository: microsoft/aspire-skills
    ref: dev
    path: .
    github-app:
      client-id: ${{ secrets.ASPIRE_BOT_APP_ID }}
      private-key: ${{ secrets.ASPIRE_BOT_PRIVATE_KEY }}
      owner: "microsoft"
      repositories: ["aspire-skills"]
    current: true

permissions:
  contents: read
  pull-requests: read
  copilot-requests: write

network:
  allowed:
    - defaults
    - github
    # `npm ci` for the aspire-skills catalog generator and checks.
    - node

tools:
  github:
    toolsets: [repos, pull_requests]
    # Keep the guard policy explicit so gh-aw does not inject a separate
    # auto-lockdown step with an independently resolved action pin.
    min-integrity: approved
    allowed-repos:
      - microsoft/*
    github-app:
      client-id: ${{ secrets.ASPIRE_BOT_APP_ID }}
      private-key: ${{ secrets.ASPIRE_BOT_PRIVATE_KEY }}
      owner: "microsoft"
      repositories: ["aspire", "aspire-skills"]
  edit:
  bash:
    - "cat *"
    - "find *"
    - "git add *"
    - "git diff *"
    - "git status *"
    - "grep *"
    - "head *"
    - "jq *"
    - "ls *"
    - "npm ci --ignore-scripts"
    - "npm run catalog"
    - "node _repos/aspire/.github/workflows/pr-skills-check/pr-skills-check.cjs check-catalog"
    - "wc *"

jobs:
  validate-skills-outcome:
    name: "Validate skills outcome"
    needs: [agent, safe_outputs]
    if: >-
      (!cancelled())
      && needs.agent.result != 'skipped'
    runs-on: ubuntu-latest
    permissions:
      contents: read
    steps:
      - name: Check out outcome validator
        uses: actions/checkout@v7.0.1
        with:
          persist-credentials: false
          sparse-checkout: |
            .github/workflows/pr-skills-check
          sparse-checkout-cone-mode: false
      - name: Download agent output
        uses: actions/download-artifact@v8.0.2
        with:
          name: agent
          path: /tmp/gh-aw/
      - name: Mint aspire-bot token (microsoft/aspire-skills)
        id: skills-token
        if: needs.safe_outputs.outputs.created_pr_url != ''
        uses: actions/create-github-app-token@v3.4.0
        with:
          client-id: ${{ secrets.ASPIRE_BOT_APP_ID }}
          private-key: ${{ secrets.ASPIRE_BOT_PRIVATE_KEY }}
          owner: microsoft
          repositories: aspire-skills
          permission-pull-requests: read
      - name: Require a conclusive skills outcome
        env:
          CREATED_PR_URL: ${{ needs.safe_outputs.outputs.created_pr_url }}
          GH_TOKEN: ${{ steps.skills-token.outputs.token }}
          SOURCE_PR_NUMBER: ${{ github.event.pull_request.number || github.event.inputs.pr_number }}
        run: |
          set -euo pipefail

          CREATED_PR_JSON="${RUNNER_TEMP}/created-pr.json"
          if [[ "${CREATED_PR_URL}" =~ ^https://github\.com/microsoft/aspire-skills/pull/([1-9][0-9]*)$ ]]; then
            gh api "/repos/microsoft/aspire-skills/pulls/${BASH_REMATCH[1]}" > "${CREATED_PR_JSON}"
          fi

          OUTCOME="${RUNNER_TEMP}/outcome.json"
          node .github/workflows/pr-skills-check/pr-skills-check.cjs outcome \
            /tmp/gh-aw/agent_output.json "${SOURCE_PR_NUMBER}" "${OUTCOME}" \
            "${CREATED_PR_URL}" "${CREATED_PR_JSON}"

          {
            echo "### Skills check outcome"
            echo
            echo "- Source: microsoft/aspire#${SOURCE_PR_NUMBER}"
            echo "- Result: $(jq -r '.render_kind' "${OUTCOME}")"
            jq -r '.summary | select(length > 0)' "${OUTCOME}"
          } >> "${GITHUB_STEP_SUMMARY}"

          if [ "$(jq -r '.failed' "${OUTCOME}")" = "true" ]; then
            echo "ERROR: $(jq -r '.diagnostic' "${OUTCOME}")" >&2
            exit 1
          fi

safe-outputs:
  github-app:
    client-id: ${{ secrets.ASPIRE_BOT_APP_ID }}
    private-key: ${{ secrets.ASPIRE_BOT_PRIVATE_KEY }}
    owner: "microsoft"
    repositories: ["aspire-skills", "aspire"]
  steps:
    - name: Check out trusted proposal gate
      if: contains(needs.agent.outputs.output_types, 'create_pull_request')
      uses: actions/checkout@v7.0.1
      with:
        path: _gate
        persist-credentials: false
        sparse-checkout: .github/workflows/pr-skills-check
        sparse-checkout-cone-mode: false
    - name: Mint aspire-bot token for duplicate check (microsoft/aspire-skills)
      id: gate-token
      if: contains(needs.agent.outputs.output_types, 'create_pull_request')
      uses: actions/create-github-app-token@v3.4.0
      with:
        client-id: ${{ secrets.ASPIRE_BOT_APP_ID }}
        private-key: ${{ secrets.ASPIRE_BOT_PRIVATE_KEY }}
        owner: microsoft
        repositories: aspire-skills
        permission-pull-requests: read
    # The agent saw the existing proposals when it started, but another run or a
    # human could have opened one since. Recheck against live open AND closed
    # pull requests immediately before creation; a failure here stops the
    # create_pull_request handler, so nothing is published.
    - name: Enforce one proposal per source PR
      if: contains(needs.agent.outputs.output_types, 'create_pull_request')
      env:
        GH_TOKEN: ${{ steps.gate-token.outputs.token }}
        SOURCE_PR_NUMBER: ${{ github.event.pull_request.number || github.event.inputs.pr_number }}
      run: |
        set -euo pipefail
        trap 'rm -rf -- _gate' EXIT
        PULLS="${RUNNER_TEMP}/aspire-skills-pulls.json"
        gh api --paginate "/repos/microsoft/aspire-skills/pulls?state=all&per_page=100" \
          | jq -s 'add // []' > "${PULLS}"
        node _gate/.github/workflows/pr-skills-check/pr-skills-check.cjs gate \
          /tmp/gh-aw/agent_output.json "${SOURCE_PR_NUMBER}" "${PULLS}"
  create-pull-request:
    title-prefix: "[skills] "
    # Proposals stay drafts. A maintainer decides whether to mark one ready and
    # merge it; this workflow never does either.
    draft: true
    base-branch: dev
    allowed-base-branches:
      - dev
    target-repo: "microsoft/aspire-skills"
    protected-files: blocked
    # Uncertain or failed outcomes are reported on the source PR instead.
    fallback-as-issue: false
  jobs:
    notify-source-pr:
      name: "Notify source PR"
      description: |
        Record the skills assessment result for the source microsoft/aspire PR.
        Emit exactly one `notify_source_pr` item per run. Results:
        `drafted` (emit immediately BEFORE `create_pull_request`),
        `no_impact`, `needs_triage`, `draft_failed`, or `duplicate`.
        Do not include a proposal URL or number in `summary`; the workflow
        verifies and links the real proposal itself.
      runs-on: ubuntu-latest
      needs: [safe_outputs]
      permissions:
        contents: read
      inputs:
        source_pr_number:
          description: "Merged microsoft/aspire PR number being assessed."
          required: true
          type: number
        result:
          description: "One of drafted, no_impact, needs_triage, draft_failed, duplicate."
          required: true
          type: string
        summary:
          description: "Short markdown rationale: affected skills and the evidence from the source PR. No proposal URL or number."
          required: true
          type: string
      steps:
        - name: Check out outcome renderer
          uses: actions/checkout@v7.0.1
          with:
            persist-credentials: false
            path: _notify
            sparse-checkout: |
              .github/workflows/pr-skills-check
            sparse-checkout-cone-mode: false
        - name: Mint aspire-bot token (microsoft/aspire-skills)
          id: skills-token
          if: needs.safe_outputs.outputs.created_pr_url != ''
          uses: actions/create-github-app-token@v3.4.0
          with:
            client-id: ${{ secrets.ASPIRE_BOT_APP_ID }}
            private-key: ${{ secrets.ASPIRE_BOT_PRIVATE_KEY }}
            owner: microsoft
            repositories: aspire-skills
            permission-pull-requests: read
        - name: Prepare trusted skills outcome
          id: outcome
          # The detection job can succeed even when its verdict rejects the output.
          if: needs.detection.outputs.detection_success == 'true'
          env:
            CREATED_PR_URL: ${{ needs.safe_outputs.outputs.created_pr_url }}
            GH_TOKEN: ${{ steps.skills-token.outputs.token }}
            SOURCE_PR_NUMBER: ${{ github.event.pull_request.number || github.event.inputs.pr_number }}
          run: |
            set -euo pipefail

            CREATED_PR_JSON="${RUNNER_TEMP}/created-pr.json"
            if [[ "${CREATED_PR_URL}" =~ ^https://github\.com/microsoft/aspire-skills/pull/([1-9][0-9]*)$ ]]; then
              gh api "/repos/microsoft/aspire-skills/pulls/${BASH_REMATCH[1]}" > "${CREATED_PR_JSON}"
            fi

            OUTCOME="${RUNNER_TEMP}/pr-skills-check-outcome.json"
            node _notify/.github/workflows/pr-skills-check/pr-skills-check.cjs outcome \
              "${GH_AW_AGENT_OUTPUT}" "${SOURCE_PR_NUMBER}" "${OUTCOME}" \
              "${CREATED_PR_URL}" "${CREATED_PR_JSON}"
            echo "comment=$(jq -r '.comment' "${OUTCOME}")" >> "${GITHUB_OUTPUT}"
        - name: Mint aspire-bot token (microsoft/aspire)
          id: aspire-token
          if: steps.outcome.outputs.comment == 'true'
          uses: actions/create-github-app-token@v3.4.0
          with:
            client-id: ${{ secrets.ASPIRE_BOT_APP_ID }}
            private-key: ${{ secrets.ASPIRE_BOT_PRIVATE_KEY }}
            owner: microsoft
            repositories: aspire
            # Lists, minimizes, and creates comments on the source pull request.
            permission-issues: write
            permission-pull-requests: write
        - name: Post status comment on source PR
          if: steps.outcome.outputs.comment == 'true'
          uses: actions/github-script@v9.0.0
          env:
            OUTCOME_PATH: ${{ runner.temp }}/pr-skills-check-outcome.json
            HELPER_PATH: ${{ github.workspace }}/_notify/.github/workflows/pr-skills-check/pr-skills-check.cjs
            ASPIRE_BOT_SLUG: ${{ steps.aspire-token.outputs.app-slug }}
          with:
            github-token: ${{ steps.aspire-token.outputs.token }}
            script: |
              const fs = require('fs');
              const helper = require(process.env.HELPER_PATH);
              const outcome = JSON.parse(fs.readFileSync(process.env.OUTCOME_PATH, 'utf8'));
              const runUrl = `${process.env.GITHUB_SERVER_URL}/${process.env.GITHUB_REPOSITORY}/actions/runs/${process.env.GITHUB_RUN_ID}`;
              const body = helper.renderComment(outcome, runUrl);
              if (!body) {
                return;
              }

              const issue_number = outcome.source_pr_number;

              // Reruns for the same source PR replace the earlier status comment.
              try {
                const existing = await github.paginate(github.rest.issues.listComments, {
                  owner: 'microsoft', repo: 'aspire', issue_number, per_page: 100,
                });
                for (const comment of existing) {
                  if (helper.isPriorStatusComment(comment, process.env.ASPIRE_BOT_SLUG)) {
                    await github.graphql(
                      'mutation($id: ID!) { minimizeComment(input: { subjectId: $id, classifier: OUTDATED }) { minimizedComment { isMinimized } } }',
                      { id: comment.node_id });
                  }
                }
              } catch (e) {
                core.warning(`Failed to minimize earlier skills check comments: ${e.message}`);
              }

              try {
                await github.rest.issues.createComment({ owner: 'microsoft', repo: 'aspire', issue_number, body });
              } catch (e) {
                // Locked conversations reject bot comments; keep the outcome in the summary.
                if (e.status !== 403 || e.response?.data?.message !== 'Unable to create comment because issue is locked.') {
                  throw e;
                }
                core.warning(`microsoft/aspire#${issue_number} is locked; no comment was posted.`);
                await core.summary.addRaw(body).write();
              }

pre-agent-steps:
  - name: Check out pre-agent helpers
    uses: actions/checkout@v7.0.1
    with:
      persist-credentials: false
      repository: microsoft/aspire
      path: _repos/aspire
      sparse-checkout: |
        .github/workflows/pr-skills-check
      sparse-checkout-cone-mode: false
  - name: Mint aspire-bot read token (microsoft/aspire, microsoft/aspire-skills)
    id: context-token
    uses: actions/create-github-app-token@v3.4.0
    with:
      client-id: ${{ secrets.ASPIRE_BOT_APP_ID }}
      private-key: ${{ secrets.ASPIRE_BOT_PRIVATE_KEY }}
      owner: microsoft
      repositories: |
        aspire
        aspire-skills
      permission-contents: read
      permission-pull-requests: read
  - name: Gather source PR context and existing proposals
    env:
      GH_TOKEN: ${{ steps.context-token.outputs.token }}
      PR_NUMBER: "${{ github.event.pull_request.number || github.event.inputs.pr_number }}"
    run: |
      set -euo pipefail

      if ! [[ "${PR_NUMBER}" =~ ^[1-9][0-9]*$ ]]; then
        echo "ERROR: PR number '${PR_NUMBER}' is not a positive integer." >&2
        exit 1
      fi

      HELPER=_repos/aspire/.github/workflows/pr-skills-check/pr-skills-check.cjs
      OUT=.pr-skills-check
      mkdir -p "${OUT}"
      # Keep runtime inputs out of anything the agent stages.
      printf '%s\n' "/${OUT}/" '/_repos/' >> .git/info/exclude

      PR_JSON="$(mktemp)"
      gh api "/repos/microsoft/aspire/pulls/${PR_NUMBER}" > "${PR_JSON}"

      # Manual runs must name a merged PR on a branch this workflow serves, the
      # same branches the pull_request trigger accepts. The path filter applies
      # only to automatic runs; a maintainer choosing a PR is the human bound.
      if ! jq -e '.merged == true and (.base.ref | test("^(main|release/.+)$"))' "${PR_JSON}" > /dev/null; then
        echo "ERROR: microsoft/aspire#${PR_NUMBER} is not merged into main or release/*." >&2
        exit 1
      fi

      # The files API is capped at 3000 files; large PRs are still assessed
      # from the listed paths and patches. https://docs.github.com/en/rest/pulls/pulls#list-pull-requests-files
      gh api --paginate "/repos/microsoft/aspire/pulls/${PR_NUMBER}/files?per_page=100" \
        | jq -s 'add // []' > "${OUT}/files.json"
      node "${HELPER}" context "${PR_JSON}" "${OUT}/files.json" "${OUT}/context.json"

      PULLS="$(mktemp)"
      gh api --paginate "/repos/microsoft/aspire-skills/pulls?state=all&per_page=100" \
        | jq -s 'add // []' > "${PULLS}"
      node "${HELPER}" existing "${PULLS}" "${PR_NUMBER}" "${OUT}/existing-proposals.json"
      rm -f "${PR_JSON}" "${PULLS}"

      jq 'del(.body, .files)' "${OUT}/context.json"
      cat "${OUT}/existing-proposals.json"

timeout-minutes: 20
---

# Skills Impact Check

Assess whether a merged `microsoft/aspire` pull request makes the agent skills
in `microsoft/aspire-skills` inaccurate, and if so propose the smallest grounded
update as a draft pull request.

## Context

- **Source PR**: `microsoft/aspire#${{ github.event.pull_request.number || github.event.inputs.pr_number }}`
- **Workspace**: a checkout of `microsoft/aspire-skills` on `dev`.
- **Prepared inputs** (written by deterministic steps before you started):
  - `.pr-skills-check/context.json`: source PR metadata (title, body, base
    branch, milestone, merge commit SHA), the changed files, and
    `proposal_marker`.
  - `.pr-skills-check/files.json`: the source PR's changed files with patches.
  - `.pr-skills-check/existing-proposals.json`: aspire-skills pull requests,
    open or closed, that already propose an update for this source PR.

The workspace does not contain the Aspire source tree. Use the cached patches
first and the GitHub tools only for additional `microsoft/aspire` context you
actually need, such as a changed file's full content at `merge_commit_sha`.

## Budget

Keep research bounded within the 40-invocation limit. Start finalizing by
invocation 25. Never retry a deterministic failure. If you cannot finish a
required proposal, report `draft_failed` with the concrete blocker.

## Step 1: Stop early when there is nothing to do

1. If `existing-proposals.json` is non-empty, emit `notify_source_pr` with
   `result: "duplicate"`, list the existing proposals in `summary`, and stop.
   Never create a second proposal for the same source PR, even if the existing
   one is closed.
2. If the source PR is test-only, internal refactoring, or otherwise cannot
   change anything a skill tells an agent to do, emit `result: "no_impact"` with
   a one-sentence reason and stop.

## Step 2: Find affected guidance

List the shipped skills under `skills/` and read only the `SKILL.md` files and
references whose topic matches the source change: CLI commands and options,
AppHost and hosting APIs (`api_surface_files` lists public API changes),
deployment, templates, or terminal behavior. Use `grep` for the changed command,
option, method, or type names.

A skill is affected only when the merged change makes specific existing text
wrong or materially incomplete: a renamed or removed command, option, or API; a
changed default; or new required steps.

## Step 3: Decide with evidence

- **No affected text**: emit `result: "no_impact"` and stop.
- **Affected, and the semantics are proven** by the source PR's code, tests, XML
  documentation, or description: continue to Step 4.
- **Possibly affected, but the correct new guidance cannot be established** from
  the source PR (for example, behavior inferred only from a diff with no tests or
  documentation, or a change whose release timing is unclear): emit
  `result: "needs_triage"`, name the skills and lines to check and what is
  uncertain, and stop. Never invent API semantics, option names, or examples.

## Step 4: Edit and validate

Make the smallest edits that correct the affected guidance. Edit only files
under `skills/`; never edit `.github`, `CHANGELOG.md`, package manifests, or the
`.pr-skills-check` and `_repos` runtime inputs.

Then regenerate and check the catalogs, as the aspire-skills development guide
requires after changing shipped skills:

```bash
npm ci --ignore-scripts
npm run catalog
git add skills opencode
git diff --cached --name-only
node _repos/aspire/.github/workflows/pr-skills-check/pr-skills-check.cjs check-catalog
```

If any command fails, emit `result: "draft_failed"` with the failing command and
error, and stop. The draft proposal's own aspire-skills CI runs the full test
suite; maintainers review its results.

Confirm the staged files contain only the intended skill changes and regenerated
catalogs. If nothing is staged, emit `draft_failed` stating that there are no
changes to commit. The helper runs the upstream `catalog:check` script against
a detached snapshot of the staged files, because the checker reads `HEAD`.
Do not commit in the proposal checkout; safe outputs needs the staged patch.

## Step 5: Emit the outcome, then create the proposal and stop

Emit `notify_source_pr` first, with `source_pr_number`, `result: "drafted"`, and
a short `summary` of the affected skills and evidence.

Then emit `create_pull_request` exactly once as your final action:

- **Base**: `dev`.
- **Title**: a concise description of the skill change (the `[skills]` prefix
  is added automatically).
- **Body**, which must include:
  - The exact `proposal_marker` from `context.json`, once, on its own line.
  - `Proposes skill updates for microsoft/aspire#<number>` with a link.
  - Provenance: the source PR's base branch, milestone (or "none"), and
    `merge_commit_sha`. Say which Aspire release the guidance applies to, based
    on the milestone or base branch; if that is unclear, say so.
  - Why the current guidance is wrong, citing the source change.
  - The skills and files changed.
  - The validation commands you ran and their results.
  - A note that this is an automated draft that needs maintainer review.

Do not add reviewers, assignees, or `@` mentions. Do not call `add_comment`.
Stop after `create_pull_request`, whether it succeeds or fails; never retry it
or push manually.
