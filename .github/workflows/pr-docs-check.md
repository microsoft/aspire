---
description: |
  Analyzes merged pull requests for significant user-facing changes. When a
  PR is merged against main or release/* branches, this workflow determines
  whether microsoft/aspire.dev needs a documentation PR. If documentation
  updates are required, it opens a ready-for-review PR with the changes
  following the doc-writer skill conventions. The docs PR targets the aspire.dev branch
  resolved from the source PR's release reasoning (PR milestone, linked-issue
  milestone, then source PR base), using the matching release/* branch when it
  already exists and falling back to aspire.dev main otherwise. It assigns the
  source PR's author and assignees (plus the merger when the author is not on
  the Aspire team), requests review from the SME and
  Copilot, and comments on the original PR with a link to the docs PR (or a
  "no docs needed" message). The workflow never merges docs PRs.

max-daily-ai-credits: -1

on:
  pull_request:
    types: [closed]
    branches:
      - main
      - release/*
  workflow_dispatch:
    inputs:
      pr_number:
        description: "PR number to analyze"
        required: true
        type: string
  stale-check: false

if: >-
  (github.event.pull_request.merged == true || github.event_name == 'workflow_dispatch')
  && github.repository == 'microsoft/aspire'

# Cap the number of agent turns. `max-turns` is the supported field; the older
# `max-runs` alias is deprecated and rejected under strict compilation. It
# compiles to TWO rails on the agent job: the engine turn budget
# (`GH_AW_MAX_TURNS`) and the AWF proxy's `maxRuns`. The proxy refuses further
# inference once EITHER `maxRuns` OR the 25M `maxEffectiveTokens` rail is hit.
# Historically the proxy `maxRuns` defaulted to 500 and was never reached: a
# deterministic `create_pull_request` failure ("No changes to commit") sent the
# agent into a retry loop that crossed the 25M effective-token rail and
# hard-failed the run.
#
# Prepared skill/patch inputs and bounded research reduce wasted invocations.
# The prompt reserves the final calls for completion, queues the notification
# before terminal PR creation, and prohibits retrying deterministic failures.
# Keep the cap as a backstop; incomplete output still fails outcome validation.
# Raised from 50 to 80 after large docs PRs hit "Maximum LLM invocations
# exceeded (50 / 50)" (#21157).
max-turns: 80

checkout:
  # Check out aspire.dev EXACTLY ONCE, as the current workspace, because that is
  # where documentation changes are authored and the docs branch is created.
  #
  # IMPORTANT: do NOT add a second `microsoft/aspire.dev` checkout (e.g. a mirror
  # under `_repos/aspire.dev`) to this agent-job `checkout:` block. gh-aw builds a
  # checkout manifest keyed by the lowercased repo slug, and the LAST entry for a
  # slug wins (see build_checkout_manifest.cjs). A second `microsoft/aspire.dev`
  # entry shadows this current-workspace entry, so the `create_pull_request`
  # safe-output's `findRepoCheckout("microsoft/aspire.dev")` resolves to the
  # mirror instead of the workspace where the agent actually created the docs
  # branch. The handler then pins the branch with
  # `git -C <mirror> rev-parse --verify refs/heads/<branch>^{commit}`, which fails
  # with `fatal: Needed a single revision` because the branch only exists in the
  # workspace (microsoft/aspire#18319, run 27765082872). The manifest already
  # maps `microsoft/aspire.dev -> path="."` (the workspace) here, so a mirror is
  # not needed for the handler to rediscover the target repo. The compiler-generated
  # safe-outputs job checks out the target repo at its workspace root for bundle apply.
  - repository: microsoft/aspire.dev
    # gh-aw v0.85+ otherwise places cross-repository checkouts in a directory
    # named after the repository, but this workflow authors docs at workspace root.
    path: .
    github-app:
      client-id: ${{ secrets.ASPIRE_BOT_APP_ID }}
      private-key: ${{ secrets.ASPIRE_BOT_PRIVATE_KEY }}
      owner: "microsoft"
      repositories: ["aspire.dev"]
    current: true

# The deterministic helpers in .github/workflows/pr-docs-check/ are C# file-based apps, one per
# task (signals.cs, people.cs, validate-outcome.cs, ...), run on the preinstalled ubuntu-latest
# .NET SDK as `env -C <app dir> dotnet run <app>.cs -- <args>`. Running from the app directory
# makes its own global.json select the SDK and its NuGet.config restore System.CommandLine from
# the dnceng dotnet-public feed; otherwise the aspire.dev workspace's files (from whichever docs
# branch is checked out) would. Pass absolute paths to the apps. Each app holds its own logic;
# code shared by several apps lives in Lib/ and is pulled in with `#:include`. Tests are file-based
# xUnit apps in tests/ (`#:ref ../<app>.cs`). Several steps capture an app's stdout, so keep the
# CLI banner and telemetry notice out of it.
env:
  DOTNET_CLI_TELEMETRY_OPTOUT: "1"
  DOTNET_NOLOGO: "1"

permissions:
  contents: read
  pull-requests: read
  issues: read
  copilot-requests: write

network:
  allowed:
    - defaults
    - github

tools:
  github:
    toolsets: [repos, issues, pull_requests]
    # Keep the guard policy explicit so gh-aw does not inject a separate
    # auto-lockdown github-script step with an independently resolved action pin.
    min-integrity: approved
    allowed-repos:
      - microsoft/*
    github-app:
      client-id: ${{ secrets.ASPIRE_BOT_APP_ID }}
      private-key: ${{ secrets.ASPIRE_BOT_PRIVATE_KEY }}
      owner: "microsoft"
      repositories: ["aspire.dev", "aspire"]

jobs:
  validate-docs-outcome:
    name: "Validate documentation outcome"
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
            .github/workflows/pr-docs-check
          sparse-checkout-cone-mode: false
      - name: Download agent output
        uses: actions/download-artifact@v8.0.2
        with:
          name: agent
          path: /tmp/gh-aw/
      - name: Mint aspire-bot token (microsoft/aspire.dev)
        id: aspire-dev-token
        if: needs.safe_outputs.outputs.created_pr_url != ''
        uses: actions/create-github-app-token@v3.4.0
        with:
          client-id: ${{ secrets.ASPIRE_BOT_APP_ID }}
          private-key: ${{ secrets.ASPIRE_BOT_PRIVATE_KEY }}
          owner: microsoft
          repositories: aspire.dev
          permission-pull-requests: read
      - name: Resolve drafted PR base
        id: drafted-pr-base
        if: needs.safe_outputs.outputs.created_pr_url != ''
        env:
          CREATED_PR_URL: ${{ needs.safe_outputs.outputs.created_pr_url }}
          GH_TOKEN: ${{ steps.aspire-dev-token.outputs.token }}
        run: |
          set -euo pipefail

          if ! [[ "${CREATED_PR_URL}" =~ ^https://github\.com/microsoft/aspire\.dev/pull/([1-9][0-9]*)$ ]]; then
            echo "ERROR: Created PR URL is not a microsoft/aspire.dev pull request." >&2
            exit 1
          fi

          ACTUAL_BASE="$(gh api \
            "/repos/microsoft/aspire.dev/pulls/${BASH_REMATCH[1]}" \
            --jq '.base.ref // ""')"
          if ! [[ "${ACTUAL_BASE}" =~ ^(main|release/[0-9]+\.[0-9]+(\.[0-9]+)?)$ ]]; then
            echo "ERROR: Drafted PR has an invalid target branch." >&2
            exit 1
          fi

          echo "base=${ACTUAL_BASE}" >> "${GITHUB_OUTPUT}"
      - name: Require a conclusive documentation outcome
        env:
          CREATED_PR_BASE: ${{ steps.drafted-pr-base.outputs.base }}
          CREATED_PR_URL: ${{ needs.safe_outputs.outputs.created_pr_url }}
          EXPECTED_SOURCE_PR_NUMBER: ${{ github.event.pull_request.number || github.event.inputs.pr_number }}
        run: >-
          env -C .github/workflows/pr-docs-check dotnet run validate-outcome.cs --
          --agent-output /tmp/gh-aw/agent_output.json
          --raw-safe-outputs /tmp/gh-aw/safeoutputs.jsonl
          --created-pr-url "${CREATED_PR_URL}"
          --created-pr-base "${CREATED_PR_BASE}"
          --expected-source-pr-number "${EXPECTED_SOURCE_PR_NUMBER}"

safe-outputs:
  github-app:
    client-id: ${{ secrets.ASPIRE_BOT_APP_ID }}
    private-key: ${{ secrets.ASPIRE_BOT_PRIVATE_KEY }}
    owner: "microsoft"
    repositories: ["aspire.dev", "aspire"]
  steps:
    - name: Check out safe-output target resolver
      if: contains(needs.agent.outputs.output_types, 'create_pull_request')
      uses: actions/checkout@v7.0.1
      with:
        path: _resolver
        persist-credentials: false
        sparse-checkout: .github/workflows/pr-docs-check
        sparse-checkout-cone-mode: false
    - name: Resolve safe-output patch base from canonical agent output
      id: resolve-target
      if: contains(needs.agent.outputs.output_types, 'create_pull_request')
      env:
        EXPECTED_SOURCE_PR_NUMBER: ${{ github.event.pull_request.number || github.event.inputs.pr_number }}
      run: |
        set -euo pipefail
        trap 'rm -rf -- _resolver' EXIT
        env -C _resolver/.github/workflows/pr-docs-check dotnet run resolve-safe-output-target.cs -- \
          --agent-output /tmp/gh-aw/agent_output.json \
          --raw-safe-outputs /tmp/gh-aw/safeoutputs.jsonl \
          --github-output "${GITHUB_OUTPUT}" \
          --expected-source-pr-number "${EXPECTED_SOURCE_PR_NUMBER}"
    # The agent's bundle requires the aspire.dev base commit it branched from, but
    # this job's checkout and the handler's base fetch are depth 1 at the CURRENT
    # base tip. When the base branch advances between the agent and safe-outputs
    # jobs, the handler refuses to apply the bundle ("Bundle prerequisites are
    # unavailable locally"). Fetch exactly the missing prerequisites instead of
    # setting allow-full-history-fetch, which unshallows all of aspire.dev. This
    # step fails closed: publishing stops unless every prerequisite is an
    # ancestor of the base.
    - name: Provision docs bundle prerequisites
      if: contains(needs.agent.outputs.output_types, 'create_pull_request')
      env:
        BASE_BRANCH: ${{ steps.resolve-target.outputs.branch || 'main' }}
      run: |
        set -euo pipefail
        shopt -s nullglob

        # A git bundle starts with a text header that ends at the first blank line;
        # the packfile follows. Prerequisite commits are the lines prefixed with '-':
        #   # v2 git bundle
        #   -072738ddd1f33ccd56be2a56eb5103e930de7a0d Merge commit '...' into release/17.1
        #   ef3f908d86cde9eb9fd8c3a5f962d60b37cff1da refs/heads/docs/pr-23116-49473203782-1
        #   <blank line>
        # https://git-scm.com/docs/gitformat-bundle
        prereqs=()
        for bundle in /tmp/gh-aw/aw-*.bundle; do
          while IFS= read -r line; do
            [[ -z "${line}" ]] && break
            if [[ "${line}" =~ ^-([0-9a-f]{40}|[0-9a-f]{64})([[:space:]]|$) ]]; then
              prereqs+=("${BASH_REMATCH[1]}")
            fi
          done < "${bundle}"
        done

        unique=()
        missing=()
        declare -A seen=()
        for sha in "${prereqs[@]}"; do
          [[ -n "${seen[${sha}]:-}" ]] && continue
          seen["${sha}"]=1
          unique+=("${sha}")
          git cat-file -e "${sha}^{commit}" 2>/dev/null || missing+=("${sha}")
        done
        if (( ${#unique[@]} == 0 )); then
          echo "Bundle declares no prerequisites; nothing to provision."
          exit 0
        fi
        # The agent branches once from the base, so a bundle normally has one
        # prerequisite. Refuse anything unexpected rather than publishing it.
        if (( ${#unique[@]} > 5 )); then
          echo "::error::Bundle declares ${#unique[@]} prerequisites; refusing to publish."
          exit 1
        fi

        if (( ${#missing[@]} > 0 )); then
          echo "Fetching missing bundle prerequisites: ${missing[*]}"
          if ! git fetch --no-tags --depth=1 origin "${missing[@]}"; then
            echo "::error::Could not fetch bundle prerequisites from origin."
            exit 1
          fi
        fi

        # When signing commits, the handler replays origin/<base>..HEAD; a
        # prerequisite that is not an ancestor of the base (for example a
        # disconnected shallow root) would be replayed into the docs PR. Every
        # prerequisite is checked, including ones that were already present.
        unconnected=()
        find_unconnected() {
          unconnected=()
          local sha
          for sha in "${unique[@]}"; do
            git merge-base --is-ancestor "${sha}" "refs/remotes/origin/${BASE_BRANCH}" 2>/dev/null \
              || unconnected+=("${sha}")
          done
        }
        find_unconnected
        if (( ${#unconnected[@]} == 0 )); then
          echo "Bundle prerequisites are connected to origin/${BASE_BRANCH}: ${unique[*]}"
          exit 0
        fi

        # Deepening the base back to the oldest unconnected prerequisite only
        # fetches commits merged while this run was in flight.
        read -r oldest < <(git log --no-walk --format=%ct "${unconnected[@]}" | sort -n)
        (( since = oldest - 3600 ))
        if ! git fetch --no-tags --shallow-since="@${since}" origin \
          "+refs/heads/${BASE_BRANCH}:refs/remotes/origin/${BASE_BRANCH}"; then
          echo "::error::Could not deepen origin/${BASE_BRANCH} to the bundle prerequisites."
          exit 1
        fi

        # The base can still be disconnected after a successful deepen, for
        # example when its history was rewritten after the agent branched.
        find_unconnected
        if (( ${#unconnected[@]} > 0 )); then
          echo "::error::Bundle prerequisites are not ancestors of origin/${BASE_BRANCH}: ${unconnected[*]}"
          exit 1
        fi
        echo "Bundle prerequisites are connected to origin/${BASE_BRANCH}: ${unique[*]}"
  create-pull-request:
    title-prefix: "[docs] "
    labels: [docs-from-code]
    # NOTE: do NOT set static `reviewers:` or `assignees:` here. Who owns the
    # docs PR depends on the source aspire PR (author, merger, assignees, and
    # reviews), so the trusted `notify-source-pr` safe-output job resolves and
    # applies people after creation. The agent never supplies logins.
    #
    # Open docs PRs ready for review: maintainers always marked the drafts ready
    # anyway, and GitHub does not request CODEOWNERS reviews on draft PRs.
    # https://docs.github.com/en/repositories/managing-your-repositorys-settings-and-features/customizing-your-repository/about-code-owners
    # The workflow never merges docs PRs; a human still reviews and merges them.
    draft: false
    # Generate the agent-time patch against the aspire.dev branch selected below.
    # At apply time, the separate safe-outputs job resolves that trusted branch
    # from canonical output or the safe-output server metadata retained in raw
    # JSONL, then cross-checks it against the drafted notification.
    base-branch: ${{ steps.resolve-target.outputs.branch || 'main' }}
    allowed-base-branches:
      - main
      - release/*
    target-repo: "microsoft/aspire.dev"
    # Keep protected-file handling explicit in the source of truth. Copilot
    # workflows automatically protect AGENTS.md alongside dependency manifests
    # and repository security config unless this policy is intentionally relaxed.
    protected-files: blocked
    fallback-as-issue: true
  jobs:
    notify-source-pr:
      name: "Notify source PR"
      description: |
        Post the documentation analysis result as a comment on the source
        microsoft/aspire pull request. When a docs PR (or its fallback issue)
        was opened on microsoft/aspire.dev, the job also assigns people and
        requests reviewers from the source PR deterministically; do not pass
        any logins.

        Emit exactly one `notify_source_pr` item per run. On the drafting path,
        prepare both payloads, emit this notification intent immediately BEFORE
        `create_pull_request`, then make PR creation your final action. Use `result:
        "drafted"` when you are ready to emit `create_pull_request`; use `result:
        "skipped"` when no docs PR is needed; use `result: "draft_failed"` when
        docs WERE required but you could not produce a docs PR (a genuine
        failure that must be surfaced, not reported as a green no-op). DO NOT
        try to embed the drafted PR's URL or number in the `summary` text — the
        workflow knows them from the safe-outputs handler and will substitute
        the real values.
      runs-on: ubuntu-latest
      needs: [safe_outputs]
      permissions:
        # Reads this run attempt's start time to bind the fallback issue lookup.
        actions: read
        contents: read
      inputs:
        source_pr_number:
          description: "PR number on microsoft/aspire that triggered this run."
          required: true
          type: number
        result:
          description: "'drafted' when ready to request a docs PR on microsoft/aspire.dev (post-processing verifies creation); 'skipped' if no docs PR was needed; 'draft_failed' if docs were required but a docs PR could not be prepared."
          required: true
          type: string
        target_branch:
          description: "Effective target branch on microsoft/aspire.dev (only meaningful when result is 'drafted')."
          required: false
          type: string
        summary:
          description: "Short markdown summary of the documentation changes (when drafted) or rationale (when skipped). 1-3 sentences plus optional bullet list. DO NOT include the drafted PR URL or number — the workflow injects those automatically."
          required: true
          type: string
      steps:
        - name: Check out outcome validator
          uses: actions/checkout@v7.0.1
          with:
            persist-credentials: false
            path: _validator
            sparse-checkout: |
              .github/workflows/pr-docs-check
            sparse-checkout-cone-mode: false
        # Also minted when no PR URL exists: people are applied to the
        # `fallback-as-issue` docs issue on that path. Minting is best-effort so a
        # failure never suppresses the source PR comment for skipped or no-docs
        # outcomes; the drafted PR base check still requires the token.
        - name: Mint aspire-bot token (microsoft/aspire.dev)
          id: aspire-dev-token
          continue-on-error: true
          uses: actions/create-github-app-token@v3.4.0
          with:
            client-id: ${{ secrets.ASPIRE_BOT_APP_ID }}
            private-key: ${{ secrets.ASPIRE_BOT_PRIVATE_KEY }}
            owner: microsoft
            repositories: aspire.dev
            # Reads the docs PR base and requests reviewers (pull requests); lists
            # issues to find the fallback issue, assigns people, and updates the
            # PR or issue body with the people footer (issues).
            permission-issues: write
            permission-pull-requests: write
        - name: Resolve drafted PR base
          id: drafted-pr-base
          if: needs.safe_outputs.outputs.created_pr_url != ''
          env:
            CREATED_PR_URL: ${{ needs.safe_outputs.outputs.created_pr_url }}
            GH_TOKEN: ${{ steps.aspire-dev-token.outputs.token }}
          run: |
            set -euo pipefail

            if [ -z "${GH_TOKEN}" ]; then
              echo "ERROR: The microsoft/aspire.dev token could not be minted." >&2
              exit 1
            fi

            if ! [[ "${CREATED_PR_URL}" =~ ^https://github\.com/microsoft/aspire\.dev/pull/([1-9][0-9]*)$ ]]; then
              echo "ERROR: Created PR URL is not a microsoft/aspire.dev pull request." >&2
              exit 1
            fi

            ACTUAL_BASE="$(gh api \
              "/repos/microsoft/aspire.dev/pulls/${BASH_REMATCH[1]}" \
              --jq '.base.ref // ""')"
            if ! [[ "${ACTUAL_BASE}" =~ ^(main|release/[0-9]+\.[0-9]+(\.[0-9]+)?)$ ]]; then
              echo "ERROR: Drafted PR has an invalid target branch." >&2
              exit 1
            fi

            echo "base=${ACTUAL_BASE}" >> "${GITHUB_OUTPUT}"
        - name: Prepare trusted documentation outcome
          env:
            CREATED_PR_BASE: ${{ steps.drafted-pr-base.outputs.base }}
            CREATED_PR_URL: ${{ needs.safe_outputs.outputs.created_pr_url }}
          run: >-
            env -C _validator/.github/workflows/pr-docs-check dotnet run validate-outcome.cs --
            --agent-output "${GH_AW_AGENT_OUTPUT}"
            --raw-safe-outputs "$(dirname "${GH_AW_AGENT_OUTPUT}")/safeoutputs.jsonl"
            --created-pr-url "${CREATED_PR_URL}"
            --created-pr-base "${CREATED_PR_BASE}"
            --github-event-path "${GITHUB_EVENT_PATH}"
            --write-side-effect-outcome "${RUNNER_TEMP}/pr-docs-check-side-effect-outcome.json"
        - name: Mint aspire-bot token (microsoft/aspire)
          id: aspire-token
          uses: actions/create-github-app-token@v3.4.0
          with:
            client-id: ${{ secrets.ASPIRE_BOT_APP_ID }}
            private-key: ${{ secrets.ASPIRE_BOT_PRIVATE_KEY }}
            owner: microsoft
            repositories: aspire
            # Lists, minimizes, and creates comments on the source pull request,
            # and reads its reviews to resolve docs PR people.
            permission-issues: write
            permission-pull-requests: write
        - name: Post status comment on source PR
          uses: actions/github-script@v9.0.0
          env:
            CANONICAL_OUTCOME_PATH: ${{ runner.temp }}/pr-docs-check-side-effect-outcome.json
            DRAFT_PR_URL: ${{ needs.safe_outputs.outputs.created_pr_url }}
            DRAFT_PR_NUMBER: ${{ needs.safe_outputs.outputs.created_pr_number }}
          with:
            github-token: ${{ steps.aspire-token.outputs.token }}
            script: |
              const fs = require('fs');
              const MARKER = '<!-- pr-docs-check:notify-source-pr -->';
              const SUMMARY_MAX = 2000;

              const outputPath = process.env.CANONICAL_OUTCOME_PATH;
              if (!outputPath || !fs.existsSync(outputPath)) {
                core.warning(`Canonical outcome file not found at ${outputPath}; skipping comment.`);
                return;
              }

              let outcome;
              try {
                outcome = JSON.parse(fs.readFileSync(outputPath, 'utf8'));
              } catch (e) {
                core.warning(`Failed to parse canonical outcome: ${e.message}`);
                return;
              }
              if (!outcome.allow_comment) {
                core.warning(`Canonical outcome rejected source comment: ${outcome.diagnostic || 'unknown reason'}`);
                return;
              }

              const sourcePrNumber = outcome.source_pr_number;
              const renderKind = (outcome.render_kind || '').toString();
              const targetBranch = (outcome.target_branch || '').toString().trim();
              const draftUrl = (process.env.DRAFT_PR_URL || '').trim();
              const draftNumber = (process.env.DRAFT_PR_NUMBER || '').trim();

              // Bound the agent-supplied summary so a malformed item can't blow up the comment.
              let summary = (outcome.summary || '').toString().trim();
              if (summary.length > SUMMARY_MAX) {
                summary = summary.slice(0, SUMMARY_MAX) + '\n\n_(summary truncated)_';
              }

              let body;
              if (renderKind === 'drafted') {
                const branchSuffix = targetBranch ? ` targeting \`${targetBranch}\`` : '';
                const numberDisplay = draftNumber || '?';
                body = [
                  MARKER,
                  `📝 Documentation has been drafted in [microsoft/aspire.dev#${numberDisplay}](${draftUrl})${branchSuffix}.`,
                  '',
                  summary,
                  '',
                  '> [!NOTE]',
                  '> This PR needs human review before merging.'
                ].join('\n');
              } else if (renderKind === 'drafted_missing_pr') {
                // Agent intended to draft a PR but the safe-outputs handler did not produce
                // a created_pr_url. Surface this as a failure rather than a "skipped" result.
                body = [
                  MARKER,
                  '⚠️ Documentation drafting was attempted but the docs PR could not be confirmed.',
                  '',
                  `See the workflow run for details: ${process.env.GITHUB_SERVER_URL}/${process.env.GITHUB_REPOSITORY}/actions/runs/${process.env.GITHUB_RUN_ID}`,
                  '',
                  summary
                ].join('\n');
              } else if (renderKind === 'draft_failed') {
                // Docs were required, but the agent could not prepare a valid
                // draft. Keep this distinct from "skipped": docs are still owed.
                body = [
                  MARKER,
                  '⚠️ Documentation was required for this change, but a docs PR could not be drafted automatically.',
                  '',
                  summary,
                  '',
                  `See the workflow run for details: ${process.env.GITHUB_SERVER_URL}/${process.env.GITHUB_REPOSITORY}/actions/runs/${process.env.GITHUB_RUN_ID}`
                ].join('\n');
              } else if (renderKind === 'skipped') {
                body = [
                  MARKER,
                  '✅ No documentation update needed.',
                  '',
                  summary
                ].join('\n');
              } else {
                body = [
                  MARKER,
                  '⚠️ The documentation workflow returned an invalid or inconsistent result and could not confirm the outcome.',
                  '',
                  summary,
                  '',
                  `See the workflow run for details: ${process.env.GITHUB_SERVER_URL}/${process.env.GITHUB_REPOSITORY}/actions/runs/${process.env.GITHUB_RUN_ID}`
                ].join('\n');
              }

              // Best-effort hide-older-comments: minimize prior comments on this PR that
              // carry our marker. Mirrors the framework's hide-older-comments behavior
              // for re-runs of the same workflow on the same PR.
              try {
                const existing = await github.paginate(github.rest.issues.listComments, {
                  owner: 'microsoft',
                  repo: 'aspire',
                  issue_number: sourcePrNumber,
                  per_page: 100,
                });
                for (const c of existing) {
                  if (c.body && c.body.includes(MARKER)) {
                    try {
                      await github.graphql(
                        `mutation($id: ID!) { minimizeComment(input: { subjectId: $id, classifier: OUTDATED }) { minimizedComment { isMinimized } } }`,
                        { id: c.node_id }
                      );
                    } catch (e) {
                      core.warning(`Failed to minimize comment ${c.id}: ${e.message}`);
                    }
                  }
                }
              } catch (e) {
                core.warning(`Failed to enumerate prior comments: ${e.message}`);
              }

              try {
                await github.rest.issues.createComment({
                  owner: 'microsoft',
                  repo: 'aspire',
                  issue_number: sourcePrNumber,
                  body,
                });
              } catch (e) {
                // Locked conversations reject bot comments even after a docs PR
                // was created. Preserve that outcome without hiding other 403s.
                if (e.status !== 403 || e.response?.data?.message !== 'Unable to create comment because issue is locked.') {
                  throw e;
                }
                core.warning(`Source PR microsoft/aspire#${sourcePrNumber} is locked; the documentation outcome is recorded in the job summary.`);
                await core.summary
                  .addRaw(`Source PR microsoft/aspire#${sourcePrNumber} is locked; no comment was posted.\n\n`)
                  .addRaw(body)
                  .write();
                return;
              }
              core.info(`Posted ${renderKind || 'unknown'} comment on microsoft/aspire#${sourcePrNumber}`);
        # Who owns the docs PR is resolved here from the live source PR, never from
        # agent output (the agent job can write to anything it hands over). Every
        # people operation is best-effort: a failure is a warning, not a failed run.
        - name: Resolve docs PR people from the source PR
          id: people-resolve
          if: ${{ !cancelled() }}
          continue-on-error: true
          env:
            CANONICAL_OUTCOME_PATH: ${{ runner.temp }}/pr-docs-check-side-effect-outcome.json
            GH_TOKEN: ${{ steps.aspire-token.outputs.token }}
            PEOPLE_DIR: ${{ runner.temp }}/pr-docs-check-people
          run: |
            set -euo pipefail

            if [ ! -f "${CANONICAL_OUTCOME_PATH}" ] \
              || [ "$(jq -r '.allow_people == true' "${CANONICAL_OUTCOME_PATH}")" != "true" ]; then
              echo "Canonical outcome does not allow people operations; skipping."
              exit 0
            fi
            SOURCE_PR_NUMBER="$(jq -r '.source_pr_number' "${CANONICAL_OUTCOME_PATH}")"
            if ! [[ "${SOURCE_PR_NUMBER}" =~ ^[1-9][0-9]*$ ]]; then
              echo "ERROR: Canonical source PR number '${SOURCE_PR_NUMBER}' is not a positive integer." >&2
              exit 1
            fi

            mkdir -p "${PEOPLE_DIR}"
            gh api "/repos/microsoft/aspire/pulls/${SOURCE_PR_NUMBER}" > "${PEOPLE_DIR}/pr.json"
            gh api --paginate "/repos/microsoft/aspire/pulls/${SOURCE_PR_NUMBER}/reviews?per_page=100" \
              | jq -s 'add // []' > "${PEOPLE_DIR}/reviews.json"
            # The merger is assigned only when the effective author is not on the
            # Aspire team (write, maintain, or admin; the API reports maintain as
            # write). A failed lookup counts as not on the team. Candidates are
            # validated GitHub logins, so they are safe in the URL.
            # https://docs.github.com/en/rest/collaborators/collaborators#get-repository-permissions-for-a-user
            : > "${PEOPLE_DIR}/team.txt"
            env -C _validator/.github/workflows/pr-docs-check dotnet run people.cs -- team-candidates \
              "${PEOPLE_DIR}/pr.json" > "${PEOPLE_DIR}/candidates.txt"
            while IFS= read -r login; do
              permission="$(gh api "/repos/microsoft/aspire/collaborators/${login}/permission" --jq '.permission' 2>/dev/null || true)"
              case "${permission}" in
                admin|write) echo "${login}" >> "${PEOPLE_DIR}/team.txt" ;;
              esac
            done < "${PEOPLE_DIR}/candidates.txt"
            jq -R -s 'split("\n") | map(select(length > 0))' "${PEOPLE_DIR}/team.txt" > "${PEOPLE_DIR}/team.json"
            env -C _validator/.github/workflows/pr-docs-check dotnet run people.cs -- resolve \
              "${PEOPLE_DIR}/pr.json" "${PEOPLE_DIR}/reviews.json" "${PEOPLE_DIR}/team.json" \
              "${PEOPLE_DIR}/people.json"
            cat "${PEOPLE_DIR}/people.json"
        # A rerun keeps GITHUB_RUN_ID, so the fallback issue lookup below also needs
        # this attempt's start time to ignore issues opened by earlier attempts.
        # https://docs.github.com/en/rest/actions/workflow-runs#get-a-workflow-run-attempt
        - name: Read run attempt start time
          id: attempt-start
          if: ${{ !cancelled() && steps.people-resolve.outcome == 'success' && needs.safe_outputs.outputs.created_pr_url == '' }}
          continue-on-error: true
          env:
            GH_TOKEN: ${{ github.token }}
          run: |
            set -euo pipefail
            STARTED_AT="$(gh api \
              "/repos/${GITHUB_REPOSITORY}/actions/runs/${GITHUB_RUN_ID}/attempts/${GITHUB_RUN_ATTEMPT}" \
              --jq '.run_started_at // ""')"
            echo "started_at=${STARTED_AT}" >> "${GITHUB_OUTPUT}"
        - name: Assign people and request reviewers on docs PR
          id: people-apply
          if: ${{ !cancelled() && steps.people-resolve.outcome == 'success' && steps.aspire-dev-token.outputs.token != '' }}
          continue-on-error: true
          uses: actions/github-script@v9.0.0
          env:
            ASPIRE_BOT_SLUG: ${{ steps.aspire-dev-token.outputs.app-slug }}
            CANONICAL_OUTCOME_PATH: ${{ runner.temp }}/pr-docs-check-side-effect-outcome.json
            COPILOT_REVIEW_MODE: ${{ vars.COPILOT_REVIEW_MODE }}
            CREATED_PR_NUMBER: ${{ needs.safe_outputs.outputs.created_pr_number }}
            PEOPLE_DIR: ${{ runner.temp }}/pr-docs-check-people
            RUN_ATTEMPT_STARTED_AT: ${{ steps.attempt-start.outputs.started_at }}
          with:
            github-token: ${{ steps.aspire-dev-token.outputs.token }}
            script: |
              const fs = require('fs');
              const path = require('path');
              const owner = 'microsoft';
              const repo = 'aspire.dev';
              // The only bot ever requested, and only as a reviewer. Same identity as
              // organization-funded-copilot-reviews.yml, gated by the same variable.
              const copilotReviewer = 'copilot-pull-request-reviewer[bot]';
              // Mirrors People.IsValidLogin: only well-formed human logins reach the API.
              const loginPattern = /^[A-Za-z0-9](?:[A-Za-z0-9]|-(?=[A-Za-z0-9])){0,38}$/;
              const humans = values => (Array.isArray(values) ? values : [])
                .filter(login => typeof login === 'string' && loginPattern.test(login));

              const peoplePath = path.join(process.env.PEOPLE_DIR, 'people.json');
              if (!fs.existsSync(peoplePath)) {
                core.info('No resolved people for this outcome; skipping.');
                return;
              }
              const people = JSON.parse(fs.readFileSync(peoplePath, 'utf8'));
              const outcome = JSON.parse(fs.readFileSync(process.env.CANONICAL_OUTCOME_PATH, 'utf8'));

              let target = null;
              const prNumber = parseInt(String(process.env.CREATED_PR_NUMBER || ''), 10);
              if (Number.isInteger(prNumber) && prNumber > 0) {
                target = { number: prNumber, isPull: true };
              } else if (outcome.render_kind === 'drafted_missing_pr') {
                // gh-aw's `fallback-as-issue` body footer links the run that created it:
                //   https://github.com/microsoft/aspire/actions/runs/26201234567
                // The body is editable and reruns share the run id, so a match must also
                // be opened by the safe-outputs app (the same aspire-bot app minted
                // above) during this attempt. Anything but exactly one match is
                // ambiguous and skipped, so another run's issue is never modified. The
                // REST list is used instead of search because the search index lags
                // behind just-created issues.
                const startedAt = Date.parse(process.env.RUN_ATTEMPT_STARTED_AT || '');
                const botSlug = (process.env.ASPIRE_BOT_SLUG || '').trim();
                if (Number.isNaN(startedAt) || !botSlug) {
                  core.warning('Run attempt start time or app identity is unavailable; skipping fallback issue people.');
                  return;
                }
                const botLogin = `${botSlug}[bot]`;
                const repoPattern = process.env.GITHUB_REPOSITORY.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
                const runPattern = new RegExp(`/${repoPattern}/actions/runs/${process.env.GITHUB_RUN_ID}(?![0-9])`);
                const { data: issues } = await github.rest.issues.listForRepo({
                  owner, repo, creator: botLogin, state: 'all', sort: 'created', direction: 'desc', per_page: 50,
                });
                const matches = issues.filter(issue =>
                  !issue.pull_request
                  && issue.user?.login === botLogin
                  && issue.user?.type === 'Bot'
                  && Date.parse(issue.created_at) >= startedAt
                  && runPattern.test(issue.body || ''));
                if (matches.length > 1) {
                  core.warning(`Found ${matches.length} candidate fallback issues for this run attempt; skipping people.`);
                  return;
                }
                if (matches.length === 1) {
                  target = { number: matches[0].number, isPull: false };
                }
              }
              if (!target) {
                core.info('No docs PR or fallback issue was created; skipping people.');
                return;
              }

              const rows = [];
              let assigned = [];
              const wanted = humans(people.assignees);
              if (wanted.length > 0) {
                try {
                  // GitHub silently drops logins that cannot be assigned in this
                  // repository (for example community authors without access), so
                  // the response is the source of truth for who was kept.
                  const { data } = await github.rest.issues.addAssignees({
                    owner, repo, issue_number: target.number, assignees: wanted,
                  });
                  assigned = (data.assignees || []).map(assignee => assignee.login);
                } catch (e) {
                  core.warning(`Failed to assign ${wanted.join(', ')} on ${owner}/${repo}#${target.number}: ${e.message}`);
                }
              }
              const assignedKeys = new Set(assigned.map(login => login.toLowerCase()));
              for (const login of wanted) {
                rows.push([login, 'assignee', assignedKeys.has(login.toLowerCase()) ? 'assigned' : 'not assignable; mentioned']);
              }
              for (const login of humans(people.overflow)) {
                rows.push([login, 'assignee', 'over the assignee cap; mentioned']);
              }
              fs.writeFileSync(path.join(process.env.PEOPLE_DIR, 'assigned.json'), JSON.stringify(assigned));
              core.setOutput('number', String(target.number));

              if (target.isPull) {
                const sme = humans([people.sme_login])[0];
                if (sme) {
                  try {
                    await github.rest.pulls.requestReviewers({ owner, repo, pull_number: target.number, reviewers: [sme] });
                    rows.push([sme, `reviewer (${people.sme_source})`, 'requested']);
                  } catch (e) {
                    core.warning(`Failed to request reviewer ${sme} on ${owner}/${repo}#${target.number}: ${e.message}`);
                    rows.push([sme, `reviewer (${people.sme_source})`, 'request failed']);
                  }
                }

                // Same modes as organization-funded-copilot-reviews.yml: `enabled`
                // requests, `disabled` skips, and anything else (default) is a dry run.
                const mode = process.env.COPILOT_REVIEW_MODE || 'dry-run';
                if (mode === 'enabled') {
                  try {
                    await github.rest.pulls.requestReviewers({ owner, repo, pull_number: target.number, reviewers: [copilotReviewer] });
                    rows.push([copilotReviewer, 'reviewer', 'requested']);
                  } catch (e) {
                    core.warning(`Failed to request Copilot review on ${owner}/${repo}#${target.number}: ${e.message}`);
                    rows.push([copilotReviewer, 'reviewer', 'request failed']);
                  }
                } else {
                  rows.push([copilotReviewer, 'reviewer', mode === 'disabled' ? 'disabled' : 'dry run']);
                }
              }

              await core.summary
                .addHeading(`Docs ${target.isPull ? 'PR' : 'fallback issue'} people: ${owner}/${repo}#${target.number}`, 3)
                .addTable([
                  [{ data: 'Login', header: true }, { data: 'Role', header: true }, { data: 'Result', header: true }],
                  ...rows,
                ])
                .write();
        - name: Write people footer on docs PR
          if: ${{ !cancelled() && steps.people-apply.outputs.number != '' }}
          continue-on-error: true
          env:
            GH_TOKEN: ${{ steps.aspire-dev-token.outputs.token }}
            PEOPLE_DIR: ${{ runner.temp }}/pr-docs-check-people
            TARGET_NUMBER: ${{ steps.people-apply.outputs.number }}
          run: |
            set -euo pipefail

            if ! [[ "${TARGET_NUMBER}" =~ ^[1-9][0-9]*$ ]]; then
              echo "ERROR: Docs PR or issue number '${TARGET_NUMBER}' is not a positive integer." >&2
              exit 1
            fi

            # The footer is written here rather than by the agent because gh-aw's
            # safe-output sanitizer neutralizes agent-authored @mentions (it wraps
            # them in backticks), so they never notify anyone.
            gh api "/repos/microsoft/aspire.dev/issues/${TARGET_NUMBER}" --jq '.body // ""' > "${PEOPLE_DIR}/body.md"
            env -C _validator/.github/workflows/pr-docs-check dotnet run people.cs -- footer \
              "${PEOPLE_DIR}/people.json" "${PEOPLE_DIR}/assigned.json" \
              "${PEOPLE_DIR}/body.md" "${PEOPLE_DIR}/new-body.md"
            if cmp -s "${PEOPLE_DIR}/body.md" "${PEOPLE_DIR}/new-body.md"; then
              echo "People footer is already up to date."
              exit 0
            fi
            gh api -X PATCH "/repos/microsoft/aspire.dev/issues/${TARGET_NUMBER}" \
              -F "body=@${PEOPLE_DIR}/new-body.md" > /dev/null
            echo "Updated people footer on microsoft/aspire.dev#${TARGET_NUMBER}."

# The agent that follows used to resolve the target microsoft/aspire.dev
# branch itself (PR milestone -> linked-issue milestone -> PR base, then
# "does that release branch exist on aspire.dev?"). That worked only
# inconsistently because it depended on the model running the right git/gh
# commands and interpreting them correctly.
#
# This pre-agent step does the resolution deterministically before the
# agent starts and writes the result to .pr-docs-check/target.json. The
# agent reads that file verbatim and never re-derives the branch.
pre-agent-steps:
  - name: Check out pre-agent scripts
    # The `checkout:` block above made microsoft/aspire.dev the current
    # workspace because that's where the doc PR is authored. We need a sparse,
    # side-by-side checkout of microsoft/aspire before target resolution so the
    # tested checkout helper can switch branches and restore trusted runtime
    # configuration deterministically.
    #
    # For a merged pull_request:closed event, the default `ref` is the updated
    # base branch; for workflow_dispatch, it is the dispatcher-selected ref.
    # Both select the helper version associated with the workflow being run.
    uses: actions/checkout@v7.0.1
    with:
      persist-credentials: false
      repository: microsoft/aspire
      path: _repos/aspire
      sparse-checkout: |
        .github/workflows/pr-docs-check
      sparse-checkout-cone-mode: false
  # Mint a short-lived installation token from the aspire-bot GitHub App so
  # the resolver below can read PR/issue metadata from microsoft/aspire AND
  # list branches on microsoft/aspire.dev. The default GITHUB_TOKEN is scoped
  # to the repository running this workflow (microsoft/aspire) and cannot
  # reliably read branches of microsoft/aspire.dev, even though it is public —
  # cross-repo reads with the workflow token are blocked by GitHub's scoping
  # and can be further restricted by org policy.
  #
  # The same app installation is already trusted by this workflow's
  # `checkout:` block, `tools.github.github-app`, and `safe-outputs.github-app`
  # entries with `repositories: ["aspire.dev", "aspire"]`, so we just mint a
  # token with the same two repos here.
  - name: Mint app token for target-branch resolver
    id: resolve-target-app-token
    uses: actions/create-github-app-token@v3.4.0
    with:
      client-id: ${{ secrets.ASPIRE_BOT_APP_ID }}
      private-key: ${{ secrets.ASPIRE_BOT_PRIVATE_KEY }}
      owner: microsoft
      repositories: |
        aspire
        aspire.dev
      # Reads source PR and linked issue metadata, and aspire.dev branches.
      permission-contents: read
      permission-issues: read
      permission-pull-requests: read
  - name: Resolve and check out target aspire.dev branch
    id: resolve-target
    env:
      GH_TOKEN: ${{ steps.resolve-target-app-token.outputs.token }}
      # event.pull_request.number is set on `pull_request: closed` triggers;
      # inputs.pr_number is set when a maintainer manually re-runs via
      # workflow_dispatch. The activation `if:` already guarantees one of
      # these is present.
      PR_NUMBER: "${{ github.event.pull_request.number || github.event.inputs.pr_number }}"
    run: |
      set -euo pipefail

      mkdir -p .pr-docs-check
      OUT=.pr-docs-check/target.json

      if [ -z "${PR_NUMBER}" ]; then
        echo "ERROR: PR_NUMBER is empty; cannot resolve target branch." >&2
        exit 1
      fi
      # PR_NUMBER reaches this script either from `github.event.pull_request.number`
      # (already an integer at the GitHub Actions layer) or from the
      # `workflow_dispatch` `pr_number` string input (free-form, supplied by a
      # maintainer). Reject anything that isn't a positive integer up front so
      # downstream `jq --argjson` and `gh api` calls produce a clear error
      # instead of an opaque parse failure.
      if ! [[ "${PR_NUMBER}" =~ ^[1-9][0-9]*$ ]]; then
        echo "ERROR: PR_NUMBER '${PR_NUMBER}' is not a positive integer." >&2
        exit 1
      fi
      if ! git -C "${GITHUB_WORKSPACE}" rev-parse --is-inside-work-tree >/dev/null 2>&1; then
        echo "ERROR: Aspire.dev workspace is not a Git work tree: ${GITHUB_WORKSPACE}" >&2
        exit 1
      fi

      echo "Resolving target microsoft/aspire.dev branch for microsoft/aspire#${PR_NUMBER}"
      # --- 1. Fetch source PR metadata from microsoft/aspire ---------------
      # We need the PR's own milestone, base branch, and body. The body is
      # later scanned for `Closes/Fixes/Resolves #N` linked-issue refs.
      PR_JSON="$(mktemp)"
      gh api "/repos/microsoft/aspire/pulls/${PR_NUMBER}" > "${PR_JSON}"

      PR_MILESTONE_TITLE="$(jq -r '.milestone.title // empty' "${PR_JSON}")"
      PR_BASE_REF="$(jq -r '.base.ref // empty' "${PR_JSON}")"

      echo "PR milestone : '${PR_MILESTONE_TITLE}'"
      echo "PR base ref  : '${PR_BASE_REF}'"

      # --- 2. Extract linked issue numbers from the PR body ----------------
      # GitHub recognizes these closing keywords (case-insensitive), with an
      # optional `:` after the keyword, optional `owner/repo`, and a `#N`:
      #
      #   close, closes, closed,
      #   fix,   fixes,  fixed,
      #   resolve, resolves, resolved
      #
      # Examples it must accept:
      #   Fixes #123
      #   Fixes: #123
      #   Closes microsoft/aspire#456
      #   Resolves: microsoft/aspire#789
      #
      # See:
      # https://docs.github.com/en/issues/tracking-your-work-with-issues/linking-a-pull-request-to-an-issue#linking-a-pull-request-to-an-issue-using-a-keyword
      #
      # Only same-repo refs (no owner/repo, or `microsoft/aspire`) are kept;
      # cross-repo references in linked issues don't help us pick a docs
      # release branch.
      #
      # `linked-issues` shares its pattern with pr.json's `linked_issues`, so
      # the agent sees the same set that picked the branch. We deliberately do
      # NOT swallow its errors with `|| true`: if it fails, the resolver should
      # fail loudly rather than silently pick the wrong branch from an empty
      # linked-issue set.
      LINKED_FILE="$(mktemp)"
      env -C _repos/aspire/.github/workflows/pr-docs-check dotnet run linked-issues.cs -- "${PR_JSON}" > "${LINKED_FILE}"

      LINKED_ISSUES=()
      while IFS= read -r n; do
        [ -n "${n}" ] && LINKED_ISSUES+=("${n}")
      done < "${LINKED_FILE}"
      rm -f "${LINKED_FILE}"

      if [ "${#LINKED_ISSUES[@]}" -gt 0 ]; then
        echo "Linked issues : ${LINKED_ISSUES[*]}"
      else
        echo "Linked issues : <none>"
      fi

      # --- 3. Fetch milestone for each linked issue ------------------------
      # Stop at the first non-empty milestone for the priority resolution
      # below, but record every issue's milestone (or null) for observability.
      LINKED_ISSUE_MILESTONE_TITLE=""
      LINKED_ARR=()
      for n in "${LINKED_ISSUES[@]:-}"; do
        [ -z "${n}" ] && continue
        ISSUE_JSON="$(mktemp)"
        # A linked-issue ref may be deleted, transferred, or otherwise
        # unreadable. Treat fetch failure as "no milestone" rather than
        # aborting the entire workflow.
        if gh api "/repos/microsoft/aspire/issues/${n}" > "${ISSUE_JSON}" 2>/dev/null; then
          m="$(jq -r '.milestone.title // empty' "${ISSUE_JSON}")"
        else
          m=""
          echo "  WARN: could not fetch microsoft/aspire#${n}; treating milestone as empty"
        fi
        rm -f "${ISSUE_JSON}"
        LINKED_ARR+=("$(jq -n --arg num "${n}" --arg ms "${m}" \
          '{number: ($num|tonumber), milestone: (if ($ms|length)>0 then $ms else null end)}')")
        if [ -z "${LINKED_ISSUE_MILESTONE_TITLE}" ] && [ -n "${m}" ]; then
          LINKED_ISSUE_MILESTONE_TITLE="${m}"
        fi
      done

      if [ "${#LINKED_ARR[@]}" -gt 0 ]; then
        LINKED_ISSUES_JSON="$(printf '%s\n' "${LINKED_ARR[@]}" | jq -s '.')"
      else
        LINKED_ISSUES_JSON="[]"
      fi

      # --- 4. Pick a candidate target branch -------------------------------
      # Priority (first match wins):
      #   1. PR milestone title (normalized)
      #   2. Linked-issue milestone title (normalized)
      #   3. PR base branch if it matches release/X.Y[.Z]
      #   4. main
      #
      # Milestone normalization: `^v?(\d+)\.(\d+)(?:\.(\d+))?` matched as a
      # prefix, so titles like "13.3", "v13.3", "13.3 - Preview 1" all map
      # to release/13.3, and "13.2.1" maps to release/13.2.1.
      normalize_milestone() {
        local title="$1"
        local m
        m="$(printf '%s' "${title}" | grep -oE '^v?[0-9]+\.[0-9]+(\.[0-9]+)?' | head -n1 || true)"
        if [ -z "${m}" ]; then
          return 1
        fi
        m="${m#v}"
        printf 'release/%s' "${m}"
      }

      CANDIDATE=""
      CANDIDATE_SOURCE=""
      CANDIDATE_SOURCE_DETAIL=""

      if [ -z "${CANDIDATE}" ] && [ -n "${PR_MILESTONE_TITLE}" ]; then
        if c="$(normalize_milestone "${PR_MILESTONE_TITLE}")"; then
          CANDIDATE="${c}"
          CANDIDATE_SOURCE="pr_milestone"
          CANDIDATE_SOURCE_DETAIL="${PR_MILESTONE_TITLE}"
        fi
      fi

      if [ -z "${CANDIDATE}" ] && [ -n "${LINKED_ISSUE_MILESTONE_TITLE}" ]; then
        if c="$(normalize_milestone "${LINKED_ISSUE_MILESTONE_TITLE}")"; then
          CANDIDATE="${c}"
          CANDIDATE_SOURCE="linked_issue_milestone"
          CANDIDATE_SOURCE_DETAIL="${LINKED_ISSUE_MILESTONE_TITLE}"
        fi
      fi

      if [ -z "${CANDIDATE}" ] && [[ "${PR_BASE_REF}" =~ ^release/[0-9]+\.[0-9]+(\.[0-9]+)?$ ]]; then
        CANDIDATE="${PR_BASE_REF}"
        CANDIDATE_SOURCE="pr_base"
        CANDIDATE_SOURCE_DETAIL="${PR_BASE_REF}"
      fi

      if [ -z "${CANDIDATE}" ]; then
        CANDIDATE="main"
        CANDIDATE_SOURCE="fallback_main"
        CANDIDATE_SOURCE_DETAIL="no milestone, linked-issue milestone, or release/* base ref resolved"
      fi

      echo "Candidate     : ${CANDIDATE} (source: ${CANDIDATE_SOURCE})"

      # --- 5. Enumerate release/* branches on microsoft/aspire.dev ---------
      # Query aspire.dev directly. The generated PR checkout configures origin
      # for microsoft/aspire before this step, so its remote-tracking refs must
      # never be used to infer which branches exist in aspire.dev. The GH_TOKEN
      # used here is the aspire-bot installation token minted at the top of
      # `pre-agent-steps`, which has explicit `contents: read` on both
      # microsoft/aspire and microsoft/aspire.dev — the default GITHUB_TOKEN
      # is scoped only to the workflow's own repo and cannot read aspire.dev's
      # branch list reliably.
      ENUMERATION_SOURCE=""
      RELEASE_BRANCHES_FILE="$(mktemp)"
      : > "${RELEASE_BRANCHES_FILE}"

      env -C _repos/aspire/.github/workflows/pr-docs-check dotnet run enumerate-release-branches.cs -- \
        > "${RELEASE_BRANCHES_FILE}"
      ENUMERATION_SOURCE="gh_api"

      # De-duplicate and sort so the JSON output is deterministic across runs.
      sort -u -o "${RELEASE_BRANCHES_FILE}" "${RELEASE_BRANCHES_FILE}"

      AVAILABLE_BRANCHES_JSON="$(jq -R -s 'split("\n") | map(select(length > 0))' "${RELEASE_BRANCHES_FILE}")"
      echo "Release branches on aspire.dev (source=${ENUMERATION_SOURCE}):"
      if [ -s "${RELEASE_BRANCHES_FILE}" ]; then
        sed 's/^/  - /' "${RELEASE_BRANCHES_FILE}"
      else
        echo "  <none>"
      fi

      # --- 6. Compute the effective target branch --------------------------
      # Policy (in priority order):
      #   1. exact_match: CANDIDATE is a release/* branch that exists on
      #      aspire.dev → use it as-is.
      #   2. latest_release_fallback: aspire.dev has at least one release/*
      #      branch → use the highest-versioned one. This covers both:
      #        - CANDIDATE was `main` (no milestone/linked-issue/base-ref
      #          signal) — docs for upcoming-release work should still land
      #          on the staged release/* branch, not on aspire.dev's main.
      #        - CANDIDATE was a release/* (e.g. release/13.3) that no
      #          longer exists on aspire.dev (already shipped, branch
      #          deleted). The docs site only keeps a release/* branch for
      #          the upcoming release; older release-branch content is
      #          merged into main on aspire.dev as those releases ship.
      #   3. main_fallback: aspire.dev has no release/* at all → use main.
      #
      # Sort release branches with sort -V *after* stripping the
      # "release/" prefix so the numeric version compares cleanly:
      # "release/13.4" beats "release/9.5" (without -V, lexicographic
      # ordering would put 9.5 last; with -V on the bare versions, 13.4
      # comes last).
      LATEST_RELEASE=""
      if [ -s "${RELEASE_BRANCHES_FILE}" ]; then
        LATEST_RELEASE="$(
          sed -n 's|^release/||p' "${RELEASE_BRANCHES_FILE}" \
            | sort -V \
            | tail -n1 \
            | sed 's|^|release/|'
        )"
      fi

      EFFECTIVE=""
      RESOLUTION=""
      if [ "${CANDIDATE}" != "main" ] && grep -Fxq "${CANDIDATE}" "${RELEASE_BRANCHES_FILE}"; then
        EFFECTIVE="${CANDIDATE}"
        RESOLUTION="exact_match"
      elif [ -n "${LATEST_RELEASE}" ]; then
        EFFECTIVE="${LATEST_RELEASE}"
        RESOLUTION="latest_release_fallback"
        if [ "${CANDIDATE}" = "main" ]; then
          echo "Candidate was main; using latest aspire.dev release branch ${EFFECTIVE}"
        else
          echo "Candidate ${CANDIDATE} not present on microsoft/aspire.dev; using latest release branch ${EFFECTIVE} instead"
        fi
      else
        EFFECTIVE="main"
        RESOLUTION="main_fallback"
        echo "No release/* branches on microsoft/aspire.dev; falling back to main"
      fi

      rm -f "${RELEASE_BRANCHES_FILE}" "${PR_JSON}"

      echo "Effective     : ${EFFECTIVE} (resolution=${RESOLUTION})"
      echo "branch=${EFFECTIVE}" >> "${GITHUB_OUTPUT}"

      DOCS_WORK_BRANCH="docs/pr-${PR_NUMBER}-${GITHUB_RUN_ID}-${GITHUB_RUN_ATTEMPT}"

      # --- 7. Emit target.json ---------------------------------------------
      jq -n \
        --argjson pr_number "${PR_NUMBER}" \
        --arg pr_base_ref "${PR_BASE_REF}" \
        --arg candidate "${CANDIDATE}" \
        --arg candidate_source "${CANDIDATE_SOURCE}" \
        --arg candidate_source_detail "${CANDIDATE_SOURCE_DETAIL}" \
        --arg effective "${EFFECTIVE}" \
        --arg resolution "${RESOLUTION}" \
        --arg docs_work_branch "${DOCS_WORK_BRANCH}" \
        --argjson available "${AVAILABLE_BRANCHES_JSON}" \
        --arg enumeration_source "${ENUMERATION_SOURCE}" \
        --argjson linked_issues "${LINKED_ISSUES_JSON}" \
        '{
           source_pr_number: $pr_number,
           source_pr_base_ref: $pr_base_ref,
           candidate_target_branch: $candidate,
           candidate_source: $candidate_source,
           candidate_source_detail: $candidate_source_detail,
           effective_target_branch: $effective,
           docs_work_branch: $docs_work_branch,
           target_resolution: $resolution,
           available_release_branches: $available,
           enumeration_source: $enumeration_source,
           linked_issues: $linked_issues
         }' > "${OUT}"

      echo "--- ${OUT} ---"
      cat "${OUT}"

      # --- 8. Prepare the target-based documentation work branch ------------
      # The helper fetches only a missing target ref (without shallowifying a
      # full clone), creates a unique branch at the exact target tip, restores
      # trusted agent configuration, and keeps those runtime-only files out of
      # Git patches even if the agent uses broad staging.
      env -C _repos/aspire/.github/workflows/pr-docs-check dotnet run checkout-target.cs -- \
        "${EFFECTIVE}" \
        "${DOCS_WORK_BRANCH}"
  # Compute deterministic "is this PR user-facing?" signals from the PR
  # diff and body before the agent starts. Historically the agent reasoned
  # about this directly from the prompt's prose ("is this a significant
  # user-facing change?"), and PRs like microsoft/aspire#16939 — which adds
  # a new `--search` CLI option, a new MCP tool input parameter, a new
  # dashboard API query parameter, and even an explicit "User-facing
  # usage" section in the PR body — slipped past as "no docs needed".
  #
  # This step writes `.pr-docs-check/signals.json` with a broad catalog
  # of boolean triggers derived from objective evidence: changed-file
  # path patterns, diff hunk contents (added or removed lines), PR body
  # regexes, and PR labels. Each signal targets a specific user-facing
  # concern an end user would need to be told about:
  #
  #   - Public API surface (additions, deprecations, breaking removals)
  #   - New shipping packages and new integrations
  #   - CLI commands, options/switches, and user-facing CLI strings
  #   - MCP tools and their input schema
  #   - Dashboard pages and dashboard HTTP API endpoints
  #   - Container image names / tags / digests (image version bumps
  #     that alter user expectations)
  #   - Project templates (`dotnet new aspire-*` / `aspire init`)
  #   - Roslyn analyzers and the shipped diagnostic catalog
  #   - Default values and shipping constants
  #   - Preview / experimental API markers
  #   - Target-framework changes
  #   - Integration READMEs (which ship to nuget.org)
  #   - Security advisories (CVE / GHSA / `security` label)
  #   - Breaking-change markers (PR body or label)
  #
  # The agent reads the file verbatim (it must not re-derive the
  # signals) and treats `recommendation == "docs_required"` as a hard
  # "draft a docs PR" gate. The catalog deliberately favors high
  # recall over precision: false positives fall into the Step 5
  # allowlist and the worst case is a drafted docs PR that a human
  # closes (docs PRs never auto-merge), while a false negative
  # ships an undocumented user-facing change — the failure mode this
  # step exists to fix.
  #
  # The same robustness rationale applies as for `target.json` above:
  # this decision needs to be reliable across model versions, so it lives
  # in a deterministic shell step instead of relying on prompt judgment.
  # The catalog itself lives in a C# file-based app
  # (`.github/workflows/pr-docs-check/signals.cs`), covered by
  # `.github/workflows/pr-docs-check/tests/signals.tests.cs`, so it can be
  # reviewed with syntax highlighting and exercised locally.
  - name: Compute user-facing signals and PR context
    env:
      GH_TOKEN: ${{ steps.resolve-target-app-token.outputs.token }}
      PR_NUMBER: "${{ github.event.pull_request.number || github.event.inputs.pr_number }}"
    run: |
      set -euo pipefail

      mkdir -p .pr-docs-check
      OUT=.pr-docs-check/signals.json

      if [ -z "${PR_NUMBER}" ]; then
        echo "ERROR: PR_NUMBER is empty; cannot compute signals." >&2
        exit 1
      fi
      # Same input validation as the target-branch resolver above — reject
      # anything that isn't a positive integer so a bad `workflow_dispatch`
      # input fails loudly here rather than producing an opaque gh api error.
      if ! [[ "${PR_NUMBER}" =~ ^[1-9][0-9]*$ ]]; then
        echo "ERROR: PR_NUMBER '${PR_NUMBER}' is not a positive integer." >&2
        exit 1
      fi

      echo "Computing user-facing signals for microsoft/aspire#${PR_NUMBER}"

      # --- 1. Fetch PR metadata (body) and changed files (paths + patches) -
      # The files endpoint returns at most 30 files per page and is capped
      # at 300 files / 3000 lines total per the GitHub API; that's fine
      # for our purposes because signal detection only needs path patterns
      # and patch hunks, and any change large enough to overflow that cap
      # is almost certainly user-facing on path patterns alone. The
      # script also emits `diff_scan_skipped_due_to_missing_patch` when
      # the API omits a `patch` for a file matched by a diff trigger,
      # so very-large diffs gate conservatively.
      #
      # https://docs.github.com/en/rest/pulls/pulls#list-pull-requests-files
      PR_JSON="$(mktemp)"
      FILES_JSON="$(mktemp)"
      REVIEWS_JSON="$(mktemp)"
      gh api "/repos/microsoft/aspire/pulls/${PR_NUMBER}" > "${PR_JSON}"
      gh api --paginate "/repos/microsoft/aspire/pulls/${PR_NUMBER}/files?per_page=100" \
        | jq -s 'add // []' > "${FILES_JSON}"
      # Reviews drive SME resolution below. One paginated call here replaces a
      # GitHub tool round-trip the agent would otherwise make inside the loop.
      gh api --paginate "/repos/microsoft/aspire/pulls/${PR_NUMBER}/reviews?per_page=100" \
        | jq -s 'add // []' > "${REVIEWS_JSON}"

      FILE_COUNT="$(jq 'length' "${FILES_JSON}")"
      echo "Files in PR  : ${FILE_COUNT}"

      # --- 2. Run signal detection ----------------------------------------
      # The signal catalog lives in a C# file-based app so a malformed regex
      # fails the step loudly instead of being silently absorbed by a shell
      # pipeline, the catalog can be reviewed with syntax highlighting, and it
      # has its own test suite.
      env -C _repos/aspire/.github/workflows/pr-docs-check dotnet run signals.cs -- \
        "${PR_JSON}" "${FILES_JSON}" "${PWD}/${OUT}"

      # --- 3. Build compact PR context ------------------------------------
      # Reuse the same PR + files payloads (already fetched above) to write
      # .pr-docs-check/pr.json — the curated metadata the agent reads in
      # Step 1 instead of re-gathering it with several GitHub tool calls.
      # That gathering is fully deterministic, so doing it once here removes
      # those round-trips and the verbose API responses they add to context.
      # See Lib/PrContext.cs.
      PR_CONTEXT_OUT=.pr-docs-check/pr.json
      env -C _repos/aspire/.github/workflows/pr-docs-check dotnet run pr-context.cs -- \
        "${PR_JSON}" "${FILES_JSON}" "${PWD}/${PR_CONTEXT_OUT}"

      # --- 4. Resolve docs PR people (context only) ------------------------
      # Assignees and the SME reviewer are a deterministic function of the raw
      # PR + reviews, written to .pr-docs-check/people.json so the agent can
      # address open questions to the SME. This copy is never used for side
      # effects: the trusted notify-source-pr job recomputes it from the live
      # source PR before assigning or requesting anyone. See people.cs.
      PEOPLE_OUT=.pr-docs-check/people.json
      # Same team lookup as the notify-source-pr job; see the comment there.
      TEAM_TXT="$(mktemp)"
      TEAM_JSON="$(mktemp)"
      env -C _repos/aspire/.github/workflows/pr-docs-check dotnet run people.cs -- team-candidates \
        "${PR_JSON}" | while IFS= read -r login; do
          permission="$(gh api "/repos/microsoft/aspire/collaborators/${login}/permission" --jq '.permission' 2>/dev/null || true)"
          case "${permission}" in
            admin|write) echo "${login}" ;;
          esac
        done > "${TEAM_TXT}"
      jq -R -s 'split("\n") | map(select(length > 0))' "${TEAM_TXT}" > "${TEAM_JSON}"
      env -C _repos/aspire/.github/workflows/pr-docs-check dotnet run people.cs -- resolve \
        "${PR_JSON}" "${REVIEWS_JSON}" "${TEAM_JSON}" "${PWD}/${PEOPLE_OUT}"
      rm -f "${TEAM_TXT}" "${TEAM_JSON}"

      # Keep patches available for targeted reads without inflating pr.json or
      # spending model calls fetching and decoding the same API response again.
      mv "${FILES_JSON}" .pr-docs-check/files.json
      rm -f "${PR_JSON}" "${REVIEWS_JSON}"

      echo "--- ${OUT} ---"
      cat "${OUT}"
      echo "--- ${PR_CONTEXT_OUT} ---"
      cat "${PR_CONTEXT_OUT}"
      echo "--- ${PEOPLE_OUT} ---"
      cat "${PEOPLE_OUT}"

timeout-minutes: 20
---

# PR Documentation Check

Analyze a merged pull request in `microsoft/aspire` and determine whether documentation
updates are needed on the `microsoft/aspire.dev` documentation site. If updates are
needed, open a ready-for-review PR with the actual documentation changes.

## Context

- **Source repository**: `microsoft/aspire`
- **PR Number**: `${{ github.event.pull_request.number || github.event.inputs.pr_number }}`
- **PR Title**: `${{ github.event.pull_request.title }}`

> [!NOTE]
> The agent runs with `microsoft/aspire.dev` as the current workspace, so use
> GitHub tools for the source `microsoft/aspire` PR details and diff instead of
> expecting a local checkout of the merged PR contents to remain available.
>
> The target `microsoft/aspire.dev` branch (`release/X.Y[.Z]` or `main`) has
> already been resolved deterministically by a `pre-agent-steps:` shell step
> and written to `.pr-docs-check/target.json` in the workspace. **Do not**
> re-derive the target branch from milestones, linked issues, or the source
> PR base — read `effective_target_branch` from that file and use it verbatim.
>
> For security, this workflow only auto-activates for merged PRs whose head
> repository is `microsoft/aspire`. Unlike the old `pull_request_target` hook,
> fork-based PRs are intentionally excluded from automatic activation; use
> `workflow_dispatch` with `pr_number` when a maintainer wants to run the docs
> check manually for a merged fork PR.

## Execution budget and completion

Keep research bounded within the 80-invocation limit. Read the prepared
`.pr-docs-check/` inputs together, batch related searches and file reads, and
start finalizing by invocation 35 so editing and both safe outputs have room.
Do not repeat searches once you have enough evidence for the smallest accurate
documentation change. If you cannot safely finish a required draft, emit
`notify_source_pr` with `result: "draft_failed"` and the concrete blocker rather
than continuing research until the cap.

The workspace contains documentation, not the Aspire source tree.
`_repos/aspire` is a sparse checkout of workflow helpers only. Use cached
patches first and GitHub tools only for additional source context you actually
need. Never search the whole filesystem for missing inputs.

Prepare both final payloads before submitting them. On the drafting path,
emit the notification intent first, then `create_pull_request` as the final
action and stop. PR creation is a terminal safe output: never leave notification
preparation or emission until afterward.

## Step 1: Read PR Information

The source PR's metadata was gathered deterministically by a `pre-agent-steps:`
shell step and written to `.pr-docs-check/pr.json` in the workspace. **Read that
file** — do **not** re-fetch this metadata with GitHub tools. The fields you will
use are:

| Field | Purpose |
| --- | --- |
| `number`, `title`, `body` | Source PR identity and the author's own description of the change. |
| `author.login`, `author.type` | Author identity (`type` is `User` or `Bot`). |
| `base_ref`, `milestone`, `labels` | Context for the change. |
| `assignees` | Source PR assignees (for Copilot-authored PRs, the humans who started the session). |
| `linked_issues` | Same-repo issue numbers from `Closes`/`Fixes`/`Resolves #N` in the body. |
| `changed_files` | Each `{filename, status, additions, deletions}`. |

Diff hunks (`patch`) are omitted from this compact file but the already-fetched
changed-file payload is available in `.pr-docs-check/files.json`. Read only the
entries for files likely to affect user-facing behavior, configuration, or public
API surface, and only on the drafting path. Do not read the entire patch payload
into context. Use GitHub tools only when a needed patch is absent or insufficient;
do not re-fetch diffs already present locally. Do not fetch diffs on the cheap
skip path.

**Defer the expensive comment-thread reads until you actually need them.** They
are only required when you are writing documentation (Step 9), so do **not**
fetch them on the cheap skip path. When — and only when — Step 5 puts you on the
docs-drafting path, fetch:

- **Issue conversation comments** (`GET /repos/microsoft/aspire/issues/{N}/comments`)
  — author intent, reviewer Q&A, follow-up clarifications, and any "this is how a
  user will experience it" prose that doesn't appear in the PR body.
- **Review comments** (`GET /repos/microsoft/aspire/pulls/{N}/comments`) — reviewer
  concerns about wording, default values, and error messages that affect what
  users see.

**Treat the PR description, the changed files, and (on the drafting path) the
PR/review comment threads together as the canonical context.** Steps 9 and 10
must paraphrase the explanation the author and reviewers wrote, so the docs
reflect the change as it was reviewed — not as a model might re-imagine it from
filenames. Step 10 must cite at least one piece of evidence per triggered signal
category, and the comment threads are often where that evidence lives in
human-readable form.

## Step 2: Read the Docs PR People (context only)

Who owns the docs PR was resolved deterministically by a `pre-agent-steps:`
shell step (`people.cs`, a C# file-based app) and written to `.pr-docs-check/people.json`.
**Read that file for context only**; do **not** re-fetch assignees or reviews.

| Field | Meaning |
| --- | --- |
| `assignees` | Humans the workflow assigns to the docs PR: the source PR author and assignees, plus the merger when the author is not on the Aspire team. |
| `sme_login` | The subject-matter expert requested as reviewer, or `""` when none was resolved. |
| `sme_source` | How it was chosen: `approved_reviewer`, `substantive_reviewer`, or `none`. |

You never pass these logins anywhere. A trusted post-processing job assigns
people, requests the SME and Copilot reviews, and adds a footer that mentions
the source PR author (and the merger when assigned). Do **not** write `@` mentions in the PR body
or summary; refer to people as "the source PR author" or "the SME" instead.

## Step 3: Read the Pre-Resolved Target Branch

The target `microsoft/aspire.dev` branch was resolved before the agent started
by a deterministic `pre-agent-steps:` shell step. Its result is at
`.pr-docs-check/target.json` in the workspace. **Do not re-derive the target
branch from milestones, linked issues, or the source PR base** — those inputs
were already considered and the final answer is in this file.

Read `.pr-docs-check/target.json`. The fields you will use are:

| Field | Purpose |
| --- | --- |
| `effective_target_branch` | The branch you must base all docs edits and the docs PR on (`main` or `release/X.Y[.Z]`). |
| `docs_work_branch` | The unique local branch already created from `effective_target_branch`; use it unchanged as the docs PR head branch. |
| `candidate_source` | Why the candidate was chosen: `pr_milestone`, `linked_issue_milestone`, `pr_base`, or `fallback_main`. Use it in the PR description. |
| `candidate_source_detail` | The raw milestone title or base ref that drove the choice. Use it in the PR description. |
| `target_resolution` | How `effective_target_branch` was chosen: `exact_match`, `latest_release_fallback`, or `main_fallback`. Use it in the PR description. |

The remaining fields (`candidate_target_branch`, `available_release_branches`,
`enumeration_source`) are context only — don't second-guess the resolution.

The current workspace is `microsoft/aspire.dev`. The resolver has already
created and checked out `docs_work_branch` at the exact tip of
`effective_target_branch` before you started. Do not create another branch,
switch branches, or reset the workspace. Keep all docs edits and commits on
`docs_work_branch`. The `create_pull_request` safe output's `branch` field must
be set to exactly `docs_work_branch`, and its `base` field must be set to exactly
`effective_target_branch`.

## Step 4: Read the Pre-Computed User-Facing Signals

Whether a docs PR is required is gated by a fixed catalogue of objective
signals computed by the `Compute user-facing signals` pre-agent step.
The result is at `.pr-docs-check/signals.json` in the workspace. **Do
not re-derive these signals from the diff or the PR body** — the file is
the source of truth, and the goal of this design is to make the
decision reproducible across model versions.

Read `.pr-docs-check/signals.json`. The fields you will use are:

| Field | Purpose |
| --- | --- |
| `excluded` | `true` when the PR is out of scope for docs generation (currently: a backport). When `true` it **overrides `recommendation`** — go straight to the Step 5 exclusion branch and skip. |
| `exclusion_reasons` | The reason names that caused `excluded` (e.g. `head_branch_is_backport`, `title_release_prefix`, `body_backport_marker`, `backport_label`; the weak `base_branch_is_release` only appears here as supporting context alongside a strong marker). Empty when `excluded == false`. |
| `recommendation` | `"docs_required"` if any gating signal fired, otherwise `"docs_optional"`. This is the primary gate for Step 5 **unless `excluded == true`**. |
| `triggered_signals` | The names of the boolean signals that fired (the advisory `only_test_or_build_changes` and the meta `is_backport` are excluded from this list and never force `docs_required`). |
| `signal_count` | `len(triggered_signals)`. |
| `signals` | The full boolean map, including the advisory `only_test_or_build_changes` and the meta `is_backport`. |
| `evidence` | Per-triggered-signal list of `{ file, hint }` entries showing the changed file and the matching diff fragment or PR-body snippet. Use these to write the PR description and the `notify_source_pr` summary. |

The catalog favors recall over precision: a false positive at worst
drafts a docs PR a human closes (docs PRs never auto-merge), while a
false negative ships an undocumented user-facing change. You do **not**
need the full catalog definition here — `triggered_signals` and
`evidence` in `signals.json` tell you exactly which signals fired and
why, and the catalog itself is maintained in `signals.cs` (a C# file-based app).
Signal names are self-describing; they are grouped by source of evidence:

- **Group A — path-pattern** (which files changed): new/changed CLI
  commands, MCP tools, and CLI resource strings; new packages and
  hosting/client integrations; integration READMEs; public-API surface
  files (`src/*/api/*.cs`); dashboard pages; container image-tag files;
  project templates; the diagnostic catalog; analyzers; and
  `*Defaults.cs` / `*Constants.cs`.
- **Group B — diff-content** (what the patch added/removed): new CLI
  `Option<...>`; dashboard API endpoint changes;
  `[Obsolete]` / `[Experimental]` / `[DefaultValue]` attributes; new
  public types; breaking API removals from `api/*.cs`; container image
  version assignments; and target-framework changes.
- **Group C — PR-body**: a user-facing / usage / breaking-change heading,
  a long-form `--flag` mention, or breaking-change / security /
  deprecation prose.
- **Group D — PR-label**: a `breaking`-named or `security`-named label.
- **Advisory** `only_test_or_build_changes` (never gating; only narrows
  the Step 5 allowlist) and the conservative-recall gating fallback
  `diff_scan_skipped_due_to_missing_patch` (a Group B file whose `patch`
  the API omitted — treat as docs-required).

Before deciding in Step 5, **enumerate the triggered signals in your
internal reasoning** like:

> Triggered signals (5): `cli_command_added`, `cli_command_file_changed`, `cli_option_added`, `cli_resource_strings_changed`, `mcp_tool_file_changed`. Evidence: `LogsCommand.cs` is a new command file that adds `Option<string?>("--search")`; `LogsCommandStrings.resx` adds `SearchOptionDescription`; `ListConsoleLogsTool.cs` was modified to wire up the new search option.

This enumeration is not optional. The PR description you write in
Step 11 and the `summary` you emit in Step 10 must both cite at least
one `evidence` entry per triggered signal category so a human auditor
can verify the decision.

**Short-circuit:** if `excluded == true`, you do **not** need the
enumeration above — note the `exclusion_reasons` and go directly to the
Step 5 exclusion branch.

## Step 5: Decide Whether a Docs PR Is Required

The decision is driven by `.pr-docs-check/signals.json`.

### When `excluded == true` (checked first — overrides everything)

When `excluded` is `true`, the PR is **out of scope** for docs
generation and you must **not** draft a docs PR — regardless of
`recommendation`, `triggered_signals`, or the ambiguity rule below.

The current exclusion is **backport PRs**: a backport ports an
already-merged change onto a `release/*` branch, and its user-facing
documentation is authored against the original (forward) PR on the
default branch. Drafting a second docs PR for the backport is pure
duplicate noise. This workflow runs on `release/*` merges as well as
`main` (see the `on:` trigger), so backports reach this step and must
be filtered out here. Note that a `release/*` **base alone does not
exclude** — a direct release-only fix has the same base ref and *should*
be documented; `excluded` is only set when a strong backport marker
(backport head branch, `[release/...]` title, `Backport of #N` body, or
`backport` label) is present.

Take the `skipped` path: go to Step 6 and emit a single
`notify_source_pr` whose Step 5 branch is named
`"excluded → <reason>"`, citing the `exclusion_reasons` from
`signals.json`. Do **not** evaluate the `recommendation` branches below,
and do **not** apply the ambiguity rule.

### When `recommendation == "docs_required"`

A documentation PR is **mandatory**. Proceed to Step 7 and beyond.

There is exactly one allowed exception, and it has a hard evidentiary bar.
You may switch to the `skipped` path **only** when every triggered signal
is already documented by name in the existing `microsoft/aspire.dev`
docs — that is, the docs already mention the specific new flag, option,
API, tool, integration, page, endpoint, or behavior that the signal
identifies. To use this exception you **must** do all of the following:

1. For each triggered signal, search `src/frontend/src/content/docs/`
   (the docs content tree) for the exact identifier from the signal's
   `evidence` (for example, the flag name `--search`, the resx key
   `SearchOptionDescription`, the JSON property name, the API symbol).
2. Open the matching docs file and quote a sentence or code block that
   mentions the identifier by name.
3. In the `notify_source_pr` `summary` (Step 10), include — per
   triggered signal — the docs file path **and** the quoted text. Plain
   statements like *"the existing docs cover this area"* or *"this is
   internal"* are not acceptable; the audit trail must show the
   identifier appears in the docs verbatim.

If you cannot meet this bar for **every** triggered signal, draft the
docs PR. Partial coverage is not enough — if only some of the new
surface is documented, the PR must cover the rest.

### When `recommendation == "docs_optional"`

No deterministic user-facing signal fired. A docs PR is still required
when the change matches any of these positive triggers that the
pre-step cannot detect mechanically:

- A user-visible behavior change to an already-documented feature
  (for example, default values, output formats, error messages, or
  exit codes that ship to users and that the docs describe).
- A new environment variable, configuration key, or connection-string
  field exposed through existing public surface.
- A new supported version, runtime target, or platform mentioned in a
  docs `prerequisites` list.
- A change to user-visible localization strings already referenced by
  the docs site.

Otherwise, the `skipped` path is allowed **only** when the change
falls cleanly into one of these explicit allowlist categories. Pick
the single best fit:

| Allowlist category | Definition |
| --- | --- |
| `test_only` | Only files under `tests/` changed (matches `only_test_or_build_changes` *and* no source files changed). |
| `build_or_ci_only` | Only files under `eng/`, `.github/`, `playground/`, or top-level build config (`.editorconfig`, `global.json`, `Directory.Build.props`, `Directory.Build.targets`, `Directory.Packages.props`) changed. |
| `dependency_bump` | Only `Directory.Packages.props` (or equivalent package version files) changed and the change is purely a version bump with no behavior or surface change in this PR. |
| `internal_refactor` | The change touches `src/` but introduces no new or changed public types, methods, options, or strings. The PR title and body confirm this is purely internal. |
| `formatting_or_comment_only` | Pure typo fix, formatting, or code-comment-only change with no behavioral effect. |
| `bug_fix_restores_documented_behavior` | A bug fix that brings the implementation back in line with already-documented behavior. The docs already describe the intended behavior — the bug was the discrepancy. |
| `agent_or_skill_content` | Only files under `.agents/` changed (agent / skill content does not ship to `microsoft/aspire.dev`). |

If the change does not match exactly one of these categories, draft the
docs PR.

### Ambiguity rule

When the evidence is mixed or you are unsure, **draft the PR** (recall over
precision, as explained in Step 4). The workflow never merges the docs PR; a
human reviews it and merges or closes it. This rule does **not** apply
when `excluded == true` — an excluded PR is always skipped.

## Step 6: Emit the No-Docs Outcome (only when Step 5 allowed it)

This step runs **only** when Step 5 produced an allowed `skipped`
result. Emit a single `notify_source_pr` safe output with:

- `source_pr_number`: the source PR number from Step 1.
- `result`: `"skipped"`.
- `summary`: a structured markdown rationale that proves the decision.
  It **must** include:
  1. The Step 5 branch you took, named explicitly: either
     `"excluded → <reason>"` (use the `exclusion_reasons` from
     `signals.json`, e.g. `excluded → head_branch_is_backport`),
     `"docs_required → already documented by name"`, *or*
     `"docs_optional → <allowlist_category>"` (use the category name
     from the table above).
  2. The list of triggered signals from `.pr-docs-check/signals.json`
     (or "no signals triggered" when `signal_count == 0`).
  3. For the `already documented by name` branch: the per-signal docs
     file path and quoted sentence/code block from Step 5.
  4. For the allowlist branch: the changed-file globs that justify the
     chosen category (for example, *"all 4 changed files match `tests/**`"*).
  5. For the `excluded` branch: the `exclusion_reasons` from
     `signals.json` (for example, *"backport: base branch is
     `release/13.3` and title is prefixed `[release/13.3]`"*).

Then **stop**. Do **not** emit `create_pull_request` or any other safe
output on the no-docs path.

## Step 7: Read the doc-writer Skill

Read `.pr-docs-check/doc-writer/SKILL.md` and any relevant relative references.
The pre-agent helper materialized this skill from the exact selected
`microsoft/aspire.dev` commit, outside the trusted runtime configuration overlay.
Do not search `.agents`, `.github`, Git history, or the filesystem for another
copy. This skill contains comprehensive guidelines for
writing documentation on the Aspire docs site, including:

- Site structure and file organization
- Astro/MDX conventions and frontmatter requirements
- Required component imports (Starlight components)
- Formatting rules, code block conventions, and linking patterns

**You must follow all guidelines in the doc-writer skill when writing documentation.**

## Step 8: Browse Existing Documentation

Explore the existing documentation in `src/frontend/src/content/docs/` to:

- Identify pages that cover the affected feature area
- Confirm the documentation gap you identified in Step 5
- Determine whether existing pages need updates or new pages should be created
- Understand the current documentation structure, naming conventions, and patterns
- Find related pages that should be cross-referenced

**Keep this targeted.** Browse only the pages for the specific feature area the
triggering change touches — use the changed file paths and triggered signals to
narrow the search (e.g., grep the docs tree for the affected integration,
command, or API name). Do not read the whole docs tree or unrelated sections;
open at most a handful of candidate pages.

## Step 9: Write Documentation Changes

Based on your analysis, make the actual file changes in the workspace:

- **For updates to existing pages**: Edit the relevant `.mdx` files in place
- **For new pages**: Create new `.mdx` files in the appropriate directory following
  the doc-writer skill's conventions for frontmatter, imports, and structure

**Ground the documentation in the context you gathered in Step 1.** Specifically:

- Use the **source PR description** as the primary statement of what the
  change does and why. If the description includes "User-facing usage",
  "Breaking change", or example commands, those map directly to the
  user-oriented sections you write in the docs.
- Use the **list of changed files** (and their diff hunks for the
  surface-area files identified in Step 4's signals) to confirm the
  exact identifiers, flag names, option names, default values, and
  package IDs you cite in the docs. Never re-invent names; copy them
  verbatim from the diff.
- Use the **PR conversation and review comments** to capture nuance
  that doesn't appear in the PR body — reviewer-driven naming changes,
  follow-up clarifications about defaults, edge cases the author
  acknowledged, and any "we decided to do X for this reason" exchanges.
  These often answer the *why* questions a docs reader will ask.

If the PR description and comments contradict the diff (for example, the
body claims a flag is called `--search` but the resx says `--query`),
trust the diff for identifiers and ask the SME via the
`notify_source_pr` summary to clarify before merging the docs PR.

Keep the changes focused on the significant user-facing change that triggered this
workflow. Prefer updating the smallest correct set of pages over broad speculative edits.

Ensure all changes follow the doc-writer skill guidelines from Step 7. Include:
- Proper frontmatter (`title`, `description`)
- Required Starlight component imports
- Code examples where appropriate
- Cross-references to related documentation pages
- Correct use of Aside, Steps, Tabs, and other components

## Step 10: Prepare and Emit the Documentation Outcome

Finish the documentation edits and prepare the complete PR title, body, branch,
and base described in Step 11 before emitting any output.

Stage only the documentation paths you intentionally edited. Never use
`git add -A`, `git commit -a`, or include runtime-only `.agents`, `.github`,
`AGENTS.md`, `.mcp.json`, `.pr-docs-check`, or `_repos` changes. The deterministic
checkout helper also hides those runtime files from Git as defense in depth.

After staging, verify that the index contains at least one non-empty change
for an intended documentation path (for example, with
`git diff --cached --name-only -- <documentation paths>`). If no documentation
changes are staged, emit `notify_source_pr` with `result: "draft_failed"` and
state that there are no changes to commit, then stop without calling
`create_pull_request`.

Prepare a single `notify_source_pr` payload with:

- `source_pr_number`: the source PR number from Step 1.
- `result`: `"drafted"`.
- `target_branch`: `effective_target_branch` from `.pr-docs-check/target.json`.
- `summary`: a short summary of the changes and modified files, citing the
  triggered signals. Do not invent a PR URL or number.

If you cannot prepare a valid documentation patch, emit `result: "draft_failed"`
instead, naming the blocker and triggered signals, then stop. Only use
`"skipped"` when Step 5 permits it, or when the signal is a proven false positive
with no actual user-facing change; explain that evidence.

When both payloads are ready, emit `notify_source_pr` first and proceed
immediately to Step 11. `"drafted"` records intent, not a successful remote
operation: trusted post-processing verifies the actual PR before commenting or
requesting review. A notification without a created PR still fails validation.

## Step 11: Create the Docs PR and Stop

> [!IMPORTANT]
> Emit `create_pull_request` **exactly once**, and only after you have actually
> written documentation file changes to the workspace in Step 9. The safe output
> builds the PR from those workspace changes.
>
> **Stop after `create_pull_request`, whether it succeeds or fails.** Never
> re-emit it, retry a deterministic failure, push manually, or emit another
> notification. The notification intent was already recorded in Step 10.
> Trusted post-processing surfaces a missing PR as a failure, not as a skipped
> documentation update.
>
> A `create_pull_request` failure such as "No changes to commit" is
> deterministic: never retry it.

Create a ready-for-review pull request on `microsoft/aspire.dev` with:

**Base branch**: the `effective_target_branch` value from
`.pr-docs-check/target.json` (read in Step 3). When emitting the
`create_pull_request` safe output, set its `base` field to that exact string
(for example, `release/13.3`, `release/13.2.1`, or `main`). Do not derive or
modify this value.

**Head branch**: the `docs_work_branch` value from
`.pr-docs-check/target.json`. Set the safe output's `branch` field to that exact
string. Do not derive, rename, or replace it.

**Title**: A clear, concise title describing the documentation work
(the `[docs]` prefix will be added automatically)

**Description** that includes:
- A prominent link to the source PR: `Documents changes from microsoft/aspire#<number>`
- The target branch and how it was chosen, using `candidate_source`,
  `candidate_source_detail`, and `target_resolution` from
  `.pr-docs-check/target.json`. For example:
  - When `target_resolution` is `exact_match`: "Targeting `release/13.4`
    based on the source PR milestone `13.4`."
  - When `target_resolution` is `latest_release_fallback` and the candidate
    was a release branch: "Targeting `release/13.4` — the latest release
    branch on `microsoft/aspire.dev` — because `release/13.3` (from the
    source PR milestone `13.3`) does not exist there."
  - When `target_resolution` is `latest_release_fallback` and the candidate
    was `main`: "Targeting `release/13.4` — the latest release branch on
    `microsoft/aspire.dev` — because the source PR has no milestone or
    `release/*` base ref to derive a more specific target."
  - When `target_resolution` is `main_fallback`: "Falling back to `main`
    because `microsoft/aspire.dev` currently has no `release/*` branches."
- Why this PR is needed (the significant change and the docs gap it addresses)
- A summary of what documentation was added or changed
- A list of files modified or created
- Whether pages were updated or newly created

Do **not** include `reviewers`, `assignees`, or `@` mentions in the
`create_pull_request` emission. The `notify_source_pr` safe-output job assigns
people, requests reviews, and appends a people footer with real mentions.

> [!IMPORTANT]
> Do not call `add_comment` on any path. The `notify_source_pr` job uses the
> previously queued intent and the handler's real PR URL and number to post the
> outcome after validating the target base. No agent work remains
> after PR creation.
