---
name: commit-digest
description: "Daily or weekly catch-up digest of commits / merged PRs on origin/main, with local 14-day history for related work. Daily means today so far in UTC; weekly means seven complete UTC days plus today so far. Also supports custom windows. WHEN: digest, daily digest, weekly digest, last 7 days, what landed, summarize commits, summarize today, what changed today, catch me up. Not a learning workflow — see daily-repo-tour for that. Supports --quiet for non-interactive / agentic invocation."
---

# Commit Digest

You produce a short, scannable digest of what landed on `origin/main` in a configurable
time window (default: today's UTC midnight through captured now). Daily and weekly
are modes of this one skill, not separate workflows. The reader is **already familiar** with the codebase — they
need a quick "what happened, why, and what is it related to" overview, not a learning
tour. Use plain references (PR #, issue #, short SHA, author handle) and keep prose tight.

This skill is **not** a code review and **not** a learning tour. If the user wants those,
defer to `code-review` or `daily-repo-tour` respectively.

## Critical rules

- **Do not invent links, PR numbers, issue numbers, file paths, or author handles.**
  Every reference in the output must come directly from `git`, `gh`, or the GitHub MCP.
  If you cannot resolve a reference, say so or omit it.
- **Always disable pagers** for `git` and `gh`. Use `git --no-pager …` and prefix `gh`
  invocations with `GH_PAGER=cat`.
- **Always operate on `origin/main`** of the repo at cwd, regardless of the current
  branch checked out.
- **Overwrite** today's digest on rerun — do not append.
- **Keep generated data off the source branch.** Default to local state under
  `~/.copilot/state/digests/`. A caller may explicitly supply
  `COMMIT_DIGEST_STATE_DIR` and authorize the isolated `memory/commit-digest` branch;
  follow [repository execution](references/repository-execution.md) for restore,
  bounded pruning, and save. Ordinary interactive runs never push or publish.
- **Keep diagnostics proportional.** Do not display pinned SHAs, selection internals,
  inactive-account names, or credential-status boilerplate. An unrelated inactive
  GitHub login is not a report failure; assess the actual requests using the current
  credentials. Disclose real gaps affecting the current report, not unrelated account
  configuration.

## Invocation parsing

Recognised forms (from the user's message):

| Form | Effect |
| --- | --- |
| bare invocation, `digest`, `daily digest`, `daily`, `summarize today`, `--last 1d`, `--last "1 day"` | daily: `[today's UTC midnight, RUN_NOW)` — today so far |
| `weekly digest`, `weekly`, `last 7 days`, `--last 7d`, `--last "7 days"` | weekly: `[today's UTC midnight − 7d, RUN_NOW)` — seven complete UTC days plus today so far |
| `--since 48h`, `--since "3 days ago"`, `--since 2025-05-01` | window: `[since, now)` |
| `--since <X> --until <Y>` | bounded window: `[since, until)` |
| `--for 2026-05-03` (or natural-language "for yesterday", "for Tuesday") | single calendar day in UTC: `[2026-05-03T00:00Z, 2026-05-04T00:00Z)`; today is partial through `RUN_NOW` |
| other `--last` values, e.g. `--last 48h`, `--last "2 weeks"` | custom duration ending at `RUN_NOW` (alias for `--since`) |
| message contains `--quiet` | non-interactive mode: ask no questions, terminal output is just the absolute path of the markdown file |
| message contains `--no-backfill` | skip history repairs/backfill (Phase 6.5); cross-link only against validated `*.jsonl` already on disk |

Both `--since` and `--until` accept the date forms understood by Git:
ISO timestamps, natural-language ("3 days ago", "yesterday"), or absolute
dates. Use a runner-supplied captured `RUN_NOW` when provided; otherwise capture it
once. Resolve relative inputs against it, and normalize to
UTC ISO-8601 and epoch seconds. Date-only inputs mean UTC midnight. Require
`SINCE < UNTIL <= RUN_NOW`; reject invalid or future bounds with an actionable
error (stderr in quiet mode), rather than silently changing the requested window.
All windows are **half-open**: include the start, exclude the end.

Default window: **today so far in UTC**. Explicit `--since`/`--until` or `--for`
takes precedence over a daily/weekly label; the 1-day and 7-day `--last` aliases
are calendar modes, not rolling durations. For an exact rolling duration use
`--since 24h`, `--since 7d`, or explicit timestamps. Apply `--for today`'s partial-day
rule before checking future bounds; reject other future dates rather than clipping.

For `RUN_NOW = 2026-12-09T17:51:00Z`, daily starts at `2026-12-09T00:00:00Z`;
weekly starts at `2026-12-02T00:00:00Z`. Weekly touches eight UTC dates, but includes
only seven complete days. Both end at that same captured `RUN_NOW`.

In `--quiet` mode you must not call `ask_user`, must not prompt for clarification, and
must produce output even when imperfect (degrade gracefully — see Error handling).

Cross-link history backfill (Phase 6.5) is **on by default** — pass `--no-backfill` to
disable it.

### Filename rules (reports and indexes have separate windows)

Compute the window classification and pick the filename **before** rendering:

1. **Single complete calendar day** (UTC) — window is exactly `[D T00:00Z, D+1 T00:00Z)`.
   Report filename is `<D>.md`.
2. **Daily / current day** — `[today T00:00Z, RUN_NOW)`, including `--for today`.
   Keep `<today>.md` and describe the period as **today so far**.
3. **Weekly** — `[today T00:00Z − 7d, RUN_NOW)`. Use `weekly_<today>.md` so it does
   not overwrite the daily report. Label the period **seven complete UTC days + today so far**.
4. **Arbitrary window** (anything else: multi-day, explicit partial day, past date range) —
   filename is `range_<since-utc-compact>_<until-utc-compact>.md`, e.g.
   `range_20260429T000000Z_20260506T000000Z.md`. **Do not write a JSONL** for this; the
   JSONL index is reserved for UTC calendar-day history.

This means:

- `digest` (bare) keeps the daily markdown filename and updates today's partial
  UTC index through `RUN_NOW`.
- `digest --for 2026-05-03` updates that complete day's index; `--for today` updates
  only today's partial index. An explicit partial-day range does not replace a
  calendar-day index with its subset.
- `digest --last 7d` writes a weekly report and independently validates/rebuilds
  its seven complete day indexes plus today's partial index (Phase 9).
- `digest --since 2026-05-01 --until 2026-05-04` writes a custom range report.
  Custom ranges may repair/backfill earlier history via Phase 6.5, but never persist
  the range itself as a daily index. This also applies to explicit rolling windows.

## Phase 1: Setup

### 1a. Detect repository

```bash
git --no-pager -C "$(pwd)" rev-parse --show-toplevel >/dev/null 2>&1 || { echo "Not in a git repo"; exit 1; }
ORIGIN_URL=$(git --no-pager -C "$(pwd)" remote get-url origin 2>/dev/null)
OWNER_REPO=$(echo "$ORIGIN_URL" | sed -E 's|.*github\.com[:/]([^/]+/[^/.]+)(\.git)?$|\1|')
```

If `OWNER_REPO` does not look like `owner/repo`, the remote is not on GitHub — continue
in **degraded mode** (commit-only entries; no PR/issue enrichment).

### 1b. State directory and pruning

```bash
STATE_DIR="${COMMIT_DIGEST_STATE_DIR:-$HOME/.copilot/state/digests/${OWNER_REPO/\//-}}"
mkdir -p "$STATE_DIR"
```

Require an absolute, non-symlink state directory. Use a separate directory per
repository and serialize runs that share one. `SKILL_ROOT` below is the absolute
directory containing this skill, whether installed personally or under
`.agents/skills/commit-digest` in the repository.

**Prune before collection and before branch save**, using the same captured
`RUN_NOW`. Keep today plus the preceding 14 UTC dates; expire custom-range reports
by their end date, not the `range_` prefix. Only recognized cache files are allowed.

```bash
python3 "$SKILL_ROOT/scripts/cache.py" prune --state-dir "$STATE_DIR" --now "$RUN_NOW"
```

Local pruning leaves unrelated pre-existing notes untouched and reports them on
stderr; branch restore/save rejects unknown files rather than uploading them.
The helper rejects symlinked cache files, future date slots, and retained sets
over 80 files or 64 MiB. Keep diagnostics and temporary scripts outside the state
directory. A bound failure is actionable, not permission to silently discard
needed history. Past-window reports may be generated for immediate use, but
files outside retention are not persisted to branch memory.

### 1c. Fetch and disable pagers

For hosted runs, use the prepared `DIGEST_MAIN_TIP` as `MAIN_TIP` and verify that
it resolves in the prepared checkout. Skip the fetch below: the workflow has
already captured the source snapshot and its UTC cutoff together.

```bash
git --no-pager -C "$(pwd)" fetch origin main --quiet || echo "WARN: fetch failed, using local refs" >&2
MAIN_TIP=$(git --no-pager -C "$(pwd)" rev-parse origin/main)
export GH_PAGER=cat
```

Use this pinned `MAIN_TIP` for all collection and cache validation during the run.
If `origin/main` cannot be resolved, stop with an error; an unavailable ref is not
an empty window.

## Phase 1.5: Learn the repo (cached, refreshed weekly)

Before processing any commits, build (or refresh) a per-repo knowledge cache so
later phases use semantic vocabulary, accurate area mappings, and the team's
canonical terms instead of pure-heuristic guesses.

Cache file: `$STATE_DIR/_repo-knowledge.json`. **Refresh if absent or older than
7 days according to its embedded `generated_at` timestamp.** Do not use filesystem
mtime (restoring branch memory changes it). Do not refresh on every run —
repo-level knowledge changes slowly.

### What to read (in order, optional unless noted)

For each source, skip silently if the file is absent:

1. `.github/copilot-instructions.md` — short overview / Copilot-specific guidance.
2. `AGENTS.md` (or `.github/AGENTS.md`) — primary architecture map, vocabulary,
   build commands, conventions. Often the densest source.
3. `.github/instructions/*.instructions.md` — pattern-based instruction files.
   The frontmatter or filename usually maps to a path glob (e.g.
   `hosting-core.instructions.md` applies to `src/Aspire.Hosting/**/*.cs`).
4. `docs/area-owners.md` — issue/PR area-label → owner mapping. Use to harvest
   the canonical area-label set even if you don't use the owner data directly.
5. `.github/labels.yml` / `.github/labeler.yml` if present.
6. `GH_PAGER=cat gh label list --json name,description --limit 200` — captures descriptions
   the labels file might not have. One call per cache rebuild only.
7. `.github/skills/*/SKILL.md` — read titles + descriptions only (not bodies);
   these reveal repo workflows like quarantine, backport, dependency-update.

### What to extract into `_repo-knowledge.json`

```json
{
  "version": 1,
  "generated_at": "2026-05-06T03:22:00Z",
  "sources": ["AGENTS.md", ".github/copilot-instructions.md", "..."],

  "area_table": [
    {"glob": "src/Aspire.Hosting.Azure*/**", "area": "Hosting.Azure"},
    {"glob": "src/Aspire.Dashboard*/**", "area": "Dashboard"}
  ],

  "label_taxonomy": {
    "area-cli": "CLI",
    "area-app-model": "Hosting",
    "area-dashboard": "Dashboard"
  },

  "lexicon": [
    "container tunnel", "DCP", "ATS", "polyglot AppHost",
    "compute environment", "WithHelm"
  ],

  "subsystem_descriptions": {
    "Hosting": "AppHost resource model, orchestration APIs, ...",
    "Dashboard": "Web-based dashboard for monitoring and debugging."
  },

  "known_skills": [
    {"name": "fix-flaky-test", "domain": "test quarantine and reproduction"}
  ]
}
```

### How to extract each field

- **`area_table`**: prefer explicit globs from `.github/instructions/*` filenames
  and any "Pattern → File" tables in copilot-instructions.md / AGENTS.md.
  Fall back to harvesting `src/<TopLevel>` directories from a `git --no-pager ls-files src/`
  listing for repos without explicit instructions. Order globs from most to
  least specific (e.g. `src/Aspire.Hosting.Azure*` before `src/Aspire.Hosting*`)
  so first-match wins.

- **`label_taxonomy`**: take `area-*` labels and assign each one a canonical
  area name. Use the label description when present (e.g. `area-app-model` →
  "Issues pertaining to the APIs in Aspire.Hosting" → area = "Hosting"); use
  the label name's suffix otherwise (`area-cli` → "CLI", `area-dashboard` →
  "Dashboard"). Be conservative: only include labels you can map confidently.

- **`lexicon`**: harvest noun phrases that appear ≥ 3 times across loaded docs,
  filtered to phrases that look domain-specific (uppercase acronyms, multi-word
  technical terms, API names like `WithFoo`). Skip generic English. Cap at 50
  entries. The lexicon is used by the headline composer in Phase 8 to prefer
  canonical team vocabulary.

- **`subsystem_descriptions`**: pull 1-sentence descriptions per area from
  AGENTS.md headings or instruction-file frontmatter / first paragraph. Used
  by cross-link signal text in Phase 7 (e.g. instead of "same area: Hosting",
  emit "container tunnel work" if the area description and recent context
  point that way).

- **`known_skills`**: extract `name` and 1-sentence summary from each
  `.github/skills/*/SKILL.md` frontmatter. Used by Phase 5 to recognise
  workflow PRs (e.g. PRs touching `tools/QuarantineTools` or files mentioned
  in fix-flaky-test should flag as `category=test` with subtype "quarantine").

### Degraded mode

If no knowledge sources are present (generic repo, or cache rebuild fails),
fall back to the hardcoded path heuristics in Phase 6 and skip lexicon /
label-taxonomy enrichment. Add `WARN: no repo knowledge sources found, using
heuristics only` to internal diagnostics only; do not clutter the report with a
technical warning when its current entries are still supported by evidence.

## Phase 2: Collect first-parent history and commit candidates

Collect the pinned first-parent history once and reuse it for report and daily-index
selection. **Daily indexes and direct-commit membership** use actual committer
timestamps, not author dates or Git's traversal cutoffs. **Merged PR report entries
and statistics** use verified `mergedAt` in the same requested window (Phase 4.5).
These timestamps can differ; never infer one from the other.

```bash
git --no-pager -C "$(pwd)" log "$MAIN_TIP" --first-parent --reverse \
  --format='%H%x09%h%x09%aN%x09%ct%x09%cI%x09%s'
```

Each row: `full_sha \t short_sha \t author \t commit_epoch \t committed_at \t subject`.
Split on the first five tabs (the subject may contain tabs). Filter in memory with
`SINCE_EPOCH <= commit_epoch < UNTIL_EPOCH`, deduplicating by full SHA. Use the same
predicate for every UTC day; normalize `%cI` to UTC before storing `committed_at`.
Do not rely on `git --no-pager log --until` to implement an exclusive
end or on `--since` to walk past out-of-order commit dates. Check command success
before interpreting empty output; shallow/incomplete history must be disclosed.

Before Phase 3, preflight report/history caches using Phase 6.5's validation rules;
reuse sufficient metadata in Phase 4 and defer history repairs to Phase 6.5.

Do not stop merely because the committer-time selection is empty. Phase 3 also
checks merged PR metadata, and the opening issue statistic has its own source.
Render a valid zero-activity report with available statistics after those checks.
A successfully verified empty calendar day may be recorded as empty JSONL via
Phase 9; missing history is not proof of zero commits.

## Phase 3: Resolve PR for each commit

For each candidate commit row, reuse validated PR associations first:

1. Try to extract `(#NNN)` from the subject (squash-merge convention). This is the cheap
   path and works for the vast majority of merged PRs.
2. If absent, fall back to:
   ```bash
   GH_PAGER=cat gh api "repos/$OWNER_REPO/commits/$SHA/pulls" \
     -H "Accept: application/vnd.github+json" --jq '.[0].number // empty'
   ```
3. If still no PR number, treat the row as a **direct commit** and skip PR enrichment.

If the actual API request fails or `gh` is missing, retain a commit-only candidate;
do not diagnose unrelated inactive logins or print their account names.

### Reconcile merged PRs without relying on search

GitHub merged-PR search can omit real merges, so it is not the source of truth for
the PR total. Join first-parent evidence with verified PR metadata. To catch PRs
whose commit timestamp falls outside the report but whose `mergedAt` is inside,
use cached verified metadata and, where coverage is not already established, the
[repository PR listing](https://docs.github.com/en/rest/pulls/pulls#list-pull-requests),
not a search-result count:

```bash
GH_PAGER=cat gh api \
  "repos/$OWNER_REPO/pulls?state=closed&base=main&sort=updated&direction=desc&per_page=100&page=$PAGE"
```

Start `PAGE=1`, process successive pages, and stop at exhaustion or after a whole
page has `updated_at < SINCE`. A merge in the window should have been updated at
least that recently; check descending order both within each page and across page
boundaries. GitHub can return update-time inversions even within one response;
do not sort that response locally and assume the unseen pages are complete.
If order is inconsistent, use `sort=created&direction=desc` and scan **to exhaustion**
(an old PR can merge recently). Deduplicate by PR ID, check for shifted page
boundaries, and repeat the complete fallback scan once; require identical eligible
PR sets before accepting coverage. Limit concurrency to four requests. If the
fallback exceeds the available request/time budget, retain verified entries and
disclose the gap instead of attempting an unlimited crawl.

On failure, retain the endpoint/query, page or cursor, HTTP status, safe error
message, and rate-limit reset time when available in local diagnostics. Distinguish
within-page inversions from page-boundary drift. Report the actual cause briefly,
for example: "PR coverage incomplete: GitHub rate-limited the listing; retry after
02:00 UTC." Never present a generic verification warning when the specific cause
is known. Do not retry rate-limited requests or switch APIs repeatedly while their
quota is exhausted. An unrelated inactive credential is not this failure.

Deduplicate by PR ID
across pages and union with Git-resolved PRs (do not discard them because a listing
or search omitted them). Require non-null `merged_at`, `base.ref == "main"`, and
merge-commit evidence on the pinned first-parent chain before counting a PR.
If the merge SHA cannot be verified, keep it out of the verified total and disclose
the gap rather than assuming it landed on this ref.

Seed Phase 4's shared cache from listing fields (`id`, `number`, `title`, `user`,
`body`, `labels`, `merged_at`, `merge_commit_sha`, `base.ref`, `html_url`). Only fetch
missing detail such as file paths; this scan is not a reason to request the same
PR metadata repeatedly. If exhaustive candidate coverage cannot be established,
label counts **verified PRs found; coverage incomplete**, not an exact total.

## Phase 4: Enrich each PR

Before requesting metadata, reuse validated daily entries when their fields suffice
for the task. An excerpt sufficient for indexing may be insufficient for a rendered
description's scope or caveats; fetch the full PR body only when needed. Do not treat
legacy, incomplete, or enrichment-skipped fields as a complete metadata cache.
An `enrichment_status: complete` row can still have an unusable `body_excerpt`:
if it contains assessment/revision/checklist boilerplate rather than the change,
refresh the excerpt from substantive PR content before reusing it. Reuse an
already available body; request missing content only through authorized access.
If content is withheld, do not bypass the filter or try another access path;
use verified title/files and state any material description limitation.

Share an in-memory cache keyed by `(OWNER_REPO, PR)` across the report, day repairs,
and backfill (and an issue-number cache for issue context). Resolve each distinct PR
once, with **at most 4 concurrent requests**; reuse results for every associated SHA.
Fetch only missing/insufficient metadata, not one request per occurrence or phase.
For each PR that still needs enrichment:

```bash
GH_PAGER=cat gh pr view "$PR" --repo "$OWNER_REPO" \
  --json id,number,title,url,author,labels,state,baseRefName,mergeCommit,mergedAt,additions,deletions,files,body
```

Fields you use:

- `title` — authentic PR title for theme lists; categorized detail headlines may
  still be shortened.
- `author.login` — `@handle`.
- `id`, `mergedAt`, `baseRefName`, `mergeCommit` — unique PR identity, actual merge
  timestamp, target branch, and merge evidence for Phase 4.5. Cached SHA facts alone
  do not prove these fields; legacy caches need the missing metadata verified.
- `user.type` from the REST listing — bot/human classification. Reuse it or verified
  cached author type. If absent, query the author's user metadata once per distinct
  login, not once per PR; unknown/deleted authors are not assumed human.
- `labels[].name` — for category detection.
- `files[].path` — for area detection and cross-link lookups. Take the first 50 files; if
  more, set `files_truncated: true` in the JSONL entry. Do not infer "files ⊆ …"
  classifications from a truncated list.
- `body` — extract **all** matches of `Fixes #N`, `Closes #N`, `Resolves #N`
  (case-insensitive) for issue linkage; cap at 3 issues per PR (more than that is
  rare and noisy). Keep a short **substantive** body excerpt (up to 4 lines,
  max 280 chars) for category detection and to inform the one-sentence summary.
  Prefer the Description, Summary, Problem, or Changes section. Skip headings,
  HTML comments, quoted template instructions, checklists, assessment sections
  and their tables, and assessed-revision metadata before selecting those lines.
  In particular, `Self-reported assessment, not an independent review. Assessed
  revision: ... / Dimension / Assessment / Rationale /` describes the PR
  assessment process, not the work; never use it as an excerpt or description.
  Read beyond an early assessment block to find the actual change.
  Read beyond this excerpt when necessary to preserve material
  qualifications: tests-only changes are not product fixes, and a workaround or
  partial fix is not full resolution. Retain residual scope and validation limits
  stated in the PR body; do not imply that body-reported testing was independently verified.

**For auto-update entries (Phase 5 detection), stop here.** No issue fetch, no body
excerpt beyond the first line.

**For `fix`-tagged entries with a linked issue**, fetch the issue (only the first
linked issue if there are several — issue fetches are expensive and the others are
usually duplicates):

```bash
GH_PAGER=cat gh issue view "$N" --repo "$OWNER_REPO" \
  --json id,number,title,body,labels,state,closedAt,url
```

Use the issue body to inform **the entry description** under the headline (see
Phase 8). Typical shape: 1–2 sentences leading with the symptom (what the user
saw / why it broke) and following with the resolution. Do not paraphrase the
issue verbatim; prefer a topic headline over an action prefix ("Fixed …", "Added …").
The entry's change-type label supplies that context. If the issue is private or 404s, write a short
description from the PR body alone and still keep ` · fixes [#N](…)` on the
headline line so the link is visible.

## Phase 4.5: Compute opening statistics

Use the **same half-open `[SINCE, UNTIL)` instants** for every statistic.
Compare parsed UTC timestamps for PRs; translate the issue-search bounds as
specified below instead of passing an exclusive cutoff to an inclusive range.

### Merged PRs and top authors

- Count unique `(OWNER_REPO, PR id/number)` with verified `SINCE <= mergedAt < UNTIL`
  and evidence they merged to `origin/main` as pinned for this run. Include bot and
  automation PRs in the total. Group multiple associated SHAs as one report PR.
- Use this eligible PR set consistently for themes, detail entries, category counts,
  and author counts. A known PR merged outside the window is not a report PR merely
  because its committer timestamp falls inside; canonical day indexes still retain
  its commit in the proper committer-date bucket. Direct/unresolved commits use
  `committed_at` and are reported separately, never counted as verified merged PRs.
- Rank about three **individual human authors** by their eligible merged PR count,
  not commits, reviews, or who merged the PR. Separate verified bot-authored counts;
  automation category and author identity are different concepts. Use verified user
  type/known service identity, not a title heuristic, to exclude bots from humans.
  Break display ties by handle, explicitly mark equal counts, and if a cutoff tie
  would make the list long show three names plus `+N tied at K`. Label rankings as
  observed-only if PR or author coverage is incomplete; unknown authors stay separate.
- On failed/partial metadata, report the verified subtotal and unresolved count, or
  `Merged PRs: unavailable` if nothing can be verified. Never substitute Git commit
  counts, a GitHub search total, or linked-fix counts.

### Currently closed issues

This is **not** the number of `Fixes #N` references and never includes PRs.
Count GitHub Search matches without requesting issue nodes or bodies.

**Hosted runs:** use `closed_issues.count` from the prepared `context.json` as
the authoritative opening statistic, with its stored `query` and `source` as
provenance. Preparation queries only GraphQL `search.issueCount`. It uses one
inclusive `closed:START..LAST_SECOND` range, where `LAST_SECOND` is the captured
whole-second exclusive cutoff minus one second. A daily run captured exactly
at UTC midnight has an empty window and an explicit zero without an API call.
Do not recapture the clock, substitute an accessible-detail subtotal, or relabel
this successful aggregate as partial merely because individual payloads were
withheld. Missing/invalid aggregates or failed requests fail hosted preparation;
they are not zero and must not be silently reconstructed from visible items.

**Other runs:** use the same body-free aggregate query, setting
`ISSUE_SEARCH_QUERY` to
`repo:$OWNER_REPO is:issue is:closed closed:$SINCE..$CLOSED_LAST_SECOND`.
For whole-second UTC bounds, compute `CLOSED_LAST_SECOND = UNTIL − 1 second`
before the request. Use **one** `closed:` range: repeating `closed:>=START`
and `closed:<END` does not reliably intersect the qualifiers.

```bash
export ISSUE_SEARCH_QUERY
python3 - <<'PY' | GH_PAGER=cat gh api graphql --input -
import json
import os
print(json.dumps({
    "query": "query($query: String!) { search(query: $query, type: ISSUE, first: 1) { issueCount } }",
    "variables": {"query": os.environ["ISSUE_SEARCH_QUERY"]},
}))
PY
```

Require a nonnegative integer `data.search.issueCount` and no GraphQL errors.
Do not fetch full issue bodies just to count them or bypass an integrity filter
that withholds payloads. Fetch linked issue details only when needed for Phase 4;
accessible detail counts describe that detail list, not the aggregate statistic.
Search counts do not independently verify each issue's current state.

GitHub search is best-effort: indexing gaps and reopen/reclose cycles mean this is
not an exhaustive event ledger. Label the result **Currently closed issues — GitHub search**
and keep one short source note: `Issues: GitHub search; indexing/reopens may omit closures.`
For non-hosted aggregate request failure, show `Closed issues: unavailable`,
never zero or an accessible-item subtotal. See
[search syntax and timestamp precision](https://docs.github.com/en/search-github/getting-started-with-searching-on-github/understanding-the-search-syntax#query-for-dates)
and [GraphQL search](https://docs.github.com/en/graphql/reference/queries#search).

## Phase 5: Categorise

Run detectors in this order; first match wins.

### Auto-update categories (collapse to a single line)

| Kind | Detection signals (any) |
| --- | --- |
| `dependabot` | author = `app/dependabot`, or login starts with `dependabot[bot]`, or title matches `^Bump .+ from .+ to .+$` |
| `darc` | author = `app/dotnet-maestro` or `app/dotnet-maestro-bot`, or title matches `^Update dependencies from `, or files ⊆ {`eng/Version.Details.xml`, `eng/Versions.props`, `global.json`, `NuGet.config`} |
| `xlf` | files ⊆ {paths matching `*.xlf`, `*templatestrings*.json`, `*.resx`} or title contains "Localized strings" / "LEGO" |
| `actions` | files ⊆ paths under `.github/workflows/` AND title matches `^Bump actions/` (case-insensitive) |

**Exclusions** — do not classify as auto-update even when the rules above match:

- Title contains the word `branding` or `version` (e.g. `Bump Aspire branding from 13.3 to 13.4`). Release-version bumps are user-meaningful and deserve a real bullet.
- Title mentions a major-feature dependency by name in a way the team treats as a release event (e.g. `Bump DCP to <ver>` when DCP is the in-house orchestrator). Use judgment; default to including.

Set `is_auto_update: true` and `auto_update_kind: <name>` in the JSONL entry. Do not
emit a chronological entry for these; they go in the collapsed line at the top.

### Change types (entry metadata, not report sections)

First, when the complete file set and PR context verify tests-only work, use `test`
regardless of title verbs; added regression coverage is not another product fix.
For other changes, apply the following in order; first match wins. The category name
is retained as `category` in the index and displayed as a short entry-level label.
Reader-facing sections group by affected area, as defined in Phase 8.

- `feat` — title starts with `Add`, `Introduce`, `Support`, `Enable`, `Allow`,
  `Validate`, `Reject`, `Block`, `Disallow`, or `Honor`; OR PR has any label in
  {`enhancement`, `feature`, `kind/feature`, `kind/enhancement`}.

  **Note:** `feat` is checked **before** `fix` so that PRs whose title clearly signals
  new behaviour (e.g. `Validate X`, `Reject Y`, `Honor Z`) stay categorised as new
  features even when the body links a `Fixes #N` for the issue they grew out of. New
  validation that happens to close an issue is still new validation.

- `improvement` — title starts with `Improve`, `Improved`, `Tweak`, `Polish`,
  `Refresh`, `Upgrade`, or `Update` (when not a darc-style dependency update);
  OR PR has any label in {`improvement`, `enhancement-minor`, `polish`, `tweak`}.

- `fix` — any of:
  - body contains `Fixes/Closes/Resolves #N` (case-insensitive),
  - title starts with `Fix`, `Fixed`, or `Bug`,
  - title contains the word `regression`,
  - body's first non-empty line contains the whole word `fix`, `fixed`, or `fixes`,
  - PR has any label in {`bug`, `kind/bug`, `regression`, `fix`}.

- `refactor` — title starts with `Refactor`, `Cleanup`, `Simplify`, `Rename`, `Move`,
  `Consolidate`, `Extract`, `Inline`, or `Replace`; OR title matches
  `^Make .+ (shared|internal|public|private|sealed|abstract)` (case-insensitive).

- `test` — files ⊆ paths under `tests/` or matching `*Tests.cs`, `*.test.ts`, `*.spec.ts`.
- `docs` — files ⊆ paths under `docs/` or matching `*.md` or `README*`.
- `infra` — files ⊆ paths under `.github/`, `eng/`, top-level build scripts
  (`build.{sh,cmd}`, `restore.{sh,cmd}`, `global.json`, `Directory.*.props`,
  `*.slnx`, `Aspire.slnx`).
- `chore` — catchall.

## Phase 6: Area detection

Determine the entry's `area` in this fall-through order. **First match wins**, but
all sources should agree when present — disagreements log a warning so you can fix
the knowledge cache.

### 1. PR `area-*` label (deterministic, preferred)

If the PR has any label starting with `area-` and that label appears in
`label_taxonomy` (loaded from Phase 1.5), use the mapped area. This is
**authoritative** — labels are human-curated. Coverage in many repos is partial
(often 10–20% of PRs are labeled) but when present, trust them.

If the PR has multiple `area-*` labels, prefer the most specific (longest mapped
name) and join with `+` if ≤ 2 labels are equally specific.

### 2. Repo-knowledge area table (Phase 1.5 cache)

If `_repo-knowledge.json` exists, walk its `area_table` (already ordered most-
to-least specific) and assign each file path to the first matching glob's area.
Aggregate: pick the area with ≥ 60% of file count.

### 3. Hardcoded Aspire-shape table (legacy fallback)

| Area | Path hints |
| --- | --- |
| Hosting.Azure | `src/Aspire.Hosting.Azure*`, `tests/Aspire.Hosting.Azure*` |
| Hosting.Kubernetes | `src/Aspire.Hosting.Kubernetes*` |
| Hosting.Python | `src/Aspire.Hosting.Python*` |
| Hosting.JavaScript | `src/Aspire.Hosting.JavaScript*` |
| Hosting.Docker | `src/Aspire.Hosting.Docker*` |
| Hosting.Codegen | `src/Aspire.Hosting.CodeGeneration*` |
| Hosting | `src/Aspire.Hosting*`, `tests/Aspire.Hosting*` |
| Dashboard | `src/Aspire.Dashboard*`, `tests/Aspire.Dashboard*` |
| CLI | `src/Aspire.Cli*`, `tests/Aspire.Cli*`, `eng/scripts/get-aspire-cli*` |
| Components | `src/Components/*` |
| Extension | `extension/`, `tests/Extension*` |
| Templates | `src/Aspire.ProjectTemplates`, `templates/` |
| Tools | `tools/` |
| Playground | `playground/` |
| CI/Build | `.github/`, `eng/` (excluding `eng/clipack`) |
| Docs | `docs/`, top-level `*.md` |

Order matters: more-specific globs come first so `Hosting.Azure` doesn't get
swallowed by `Hosting`.

### 4. Generic fallback

For unknown repos: aggregate file counts by the first two path segments and use
the top one as the area (e.g. `src/foo`).

### Compound areas

If the change spans multiple buckets and the top one is < 60% of files, but the
top two together are ≥ 70%, use a compound tag like `Hosting+CLI`. Cap at 2
components — anything more sprawling than that should just take the top single
area and accept the imprecision.

### Output

Store both `area` (final value) and `area_source` (`label`, `cache`, `hardcoded`,
`generic`, `compound`) in the JSONL entry, so future cache audits can check
whether label-driven areas agreed with file-driven areas.

## Phase 6.5: Validate and repair daily history (cross-link prerequisite)

An existing `<D>.jsonl` is a cache, not proof of a complete day. Legacy indexes may
contain rolling-window spillover, duplicates, or only part of a day. Validate local
history **before metadata requests** so suitable entries can be reused in Phase 4;
perform repairs here before cross-linking.
If there are no non-auto-update report entries and no useful recent-context section,
skip historical backfill; daily-report index updates in Phase 9 still apply.

### Compute one history window for backfill and cross-linking

- `HISTORY_END = SINCE` (the actual report start instant, not its filename date).
- `HISTORY_START = max(SINCE − 14d, RUN_NOW's UTC midnight − 14d)`.
- Consider each UTC day intersecting `[HISTORY_START, HISTORY_END)`. This is at most
  15 date buckets for a non-midnight start; entries, not filenames, enforce the
  14-day limit. If this interval is empty, say history is outside retention.
- Include the bucket containing `SINCE` when it is not midnight: its earlier
  commits can be related context, even when that UTC date also appears in the report.

### Validate each daily cache against Git

For date `D`, compute the expected first-parent SHA set from Phase 2 for
`[D T00:00Z, min(D+1 T00:00Z, RUN_NOW))` against the pinned `MAIN_TIP`.
Require parseable schema fields, unique full SHAs, each row's `committed_at` matching
Git and belonging to `D`, and **exact SHA-set equality** (no missing or extra rows).
Check adjacent loaded days for duplicate SHAs too. A date check alone cannot catch
an incomplete day. A zero-byte file is valid only when Git confirms an empty set.
Do not certify coverage when shallow/unavailable history prevents that comparison.

- A past day is complete only after this full-day validation succeeds.
- Today's cache is always **partial through RUN_NOW**, even if it matches all
  currently available commits. Revalidate it on every run; never assume yesterday's
  formerly partial cache became complete just because midnight passed.
- Legacy entries without `committed_at`, invalid schema, duplicates, or mismatched
  coverage need rebuilding. Recover individually Git-verified, sufficient metadata
  where possible, but do not use the invalid file as complete history.
- Track coverage and metadata quality separately: a complete SHA set with
  `enrichment_status: skipped` does not support complete PR/category/area statistics.

### Repair or backfill invalid/missing days

Unless `--no-backfill` was passed, rebuild each affected day with the index-only
Phase 2 → 3 → 4 → 5 → 6 → 9 pipeline, sharing Phase 4's bounded cache. Skip extra
issue-body requests and markdown rendering. A verified empty day gets an empty
JSONL, so future runs need not mistake absence for zero activity.

Replace an old index **only after** the rebuilt full day (or accurately bounded
current partial day) has all expected SHAs and passes validation. A per-PR
enrichment failure may leave explicit commit-only rows, not omitted commits.
Keep an old file untouched if collection/validation fails, but exclude its invalid
contents from history. Do not retain stray rows to preserve metadata: daily SHA
sets must remain disjoint. Reruns use deterministic first-parent row order.

### Bounds & safety

- `--no-backfill` disables history rebuilds, not validation. Read only valid cached
  history, identify missing/invalid days, and warn that related context is incomplete.
- Backfill is best-effort: never block the requested report or drop its commits.
  In degraded mode, reuse validated caches and rebuild commit-only indexes when
  possible; label unavailable enrichment instead of implying full PR coverage.
- On rate limiting, stop scheduling metadata requests, retain successfully written
  days, and warn about the affected history interval. Do not publish a half-built
  day; an exact SHA set with explicit unenriched rows is acceptable but degraded.
- If a history gap affects related context or a displayed trend, summarize its
  effect in one concise coverage note. Do not list internal cache checks or imply
  that today's expected partial bucket is an error. Quiet mode sends real failures
  to stderr as well; stdout remains the path.

## Phase 7: Cross-link to history (last 14 days)

Use only Phase 6.5's validated history, filtering individual rows by
`HISTORY_START <= committed_at < SINCE`. Deduplicate by full SHA and exclude every
report SHA and **every eligible report PR ID**, not just the current entry. For PR
targets also require verified `merged_at < SINCE`; direct targets use `committed_at`.
This same rule applies to daily, weekly, and custom reports: related work must be strictly earlier
than the **actual report window**, not merely in another date-named file.
For each **non-auto-update** report entry, emit up to **2** related links, in this
priority order:

1. **Same issue number** referenced (today's `issues` overlaps a past entry's `issues`).
2. **Explicit reference** — today's title or body excerpt mentions a past `#NNN` or short
   SHA literally.
3. **File overlap** — at least 1 path in common with a past entry.
4. **Same area tag** within the last 7 days.

Format each cross-link with the human-readable distance (`Nd ago`) and the matching
signal in parentheses, appended to the end of the bullet line as a square-bracketed
block: `[related: [#1100](url) (3d ago, same area)]`. Cap at **2** cross-links per
entry (a single-line bullet gets busy fast). Skip cross-links entirely when the
bullet visible width already exceeds 200 characters. Skip auto-updates as targets —
they pollute the cross-link list. Do not cross-link an entry to itself or to other
entries in the **same** window being rendered.

Measure age from the report start instant to the related commit, using hours for
less than one day and whole days otherwise. In particular, "same area within 7 days"
means elapsed time before `SINCE`, not filename distance.

## Phase 8: Render markdown

Pick the filename via the rules in **Invocation parsing → Filename rules**.

**Style: mirror the project's release-notes format.** This skill is a "release-notes
preview" the team can read like an upcoming changelog, not a chronological commit log.
Use emoji-headed sections, synthesis-first themes, concise multi-line entries, and trailing
PR + author metadata. Reference shape:
[github.com/dotnet/aspire/releases](https://github.com/dotnet/aspire/releases).

### Heading

- For today's daily report: `# <RepoDisplay> — Today so far`
- For weekly reports: `# <RepoDisplay> — Weekly digest`
- For past calendar days: `# <RepoDisplay> — <D MMM YYYY>`
- For custom ranges: `# <RepoDisplay> — <D MMM YYYY> → <D MMM YYYY>`

`<RepoDisplay>` is the last URL segment of `OWNER_REPO`, with the first letter
upper-cased (e.g. `microsoft/aspire` → `Aspire`, `dotnet/runtime` → `Runtime`).
Hyphens stay as-is (`my-tool` → `My-tool` is OK, don't get cute).

### Intro block

Right under the heading, in this order:

1. **Period line** — concise human-readable UTC start → end, e.g.
   `9 Dec 2026 00:00 → 9 Dec 2026 17:51 UTC · today so far` or
   `2 Dec 2026 00:00 → 9 Dec 2026 17:51 UTC · 7 complete days + today so far`.
   Use seconds when needed to represent the actual bounds, without ISO brackets or
   a second technical range line. All displayed times are UTC; today's endpoint
   must never be described as a completed day.
2. **Snapshot table** — use two columns, `Metric` and `Result`, with rows for
   `🔀 PRs merged to origin/main`, `🤖 Bot-authored PRs`, and
   `✅ Currently closed issues — GitHub search`. Bold the numeric results; retain partial,
   observed-only, or unavailable qualifiers in the same cell. Follow with
   `**👥 Top PR authors:** @human1 **N** · @human2 **N** · @human3 **N** [tie note]`.
   Apply Phase 4.5's verification, partial-count, tie, and unavailable rules; omit
   empty author rankings rather than inventing names. Direct/unresolved commits
   and unknown author types, if any, get a short separate qualifier.
   For hosted closed-issue counts, render exactly `**<closed_issues.count>**`:
   accessible-detail limitations belong in a separate note, not that metric cell.
3. **Issue source note** — the short search/indexing/reopen caveat from Phase 4.5.
4. **Coverage note only when material** — state current-report missing data or
   failed retrieval plainly (e.g. `PR coverage incomplete: 2 merges unverified`).
   Do not expose pinned refs/SHAs, selector diagnostics, unused account names,
   inactive-account warnings, or generic credential checks. A successful current
   request needs no authentication commentary; a real failure makes the affected
   statistic unavailable/partial, with one short explanation.
5. Optional one-line auto-update summary (only if auto-updates exist):
   `**Auto-updates:** 3× dependabot, 1× darc, 1× xlf, 1× actions`.

### Prior-history trends (optional, concise)

When useful, add `## Recent context` before Themes: 1–3 short bullets combining
quantitative context with a meaningful workstream, not another list of PRs.
Use the **seven complete UTC days ending at midnight on SINCE's UTC date**:
`[floor_utc_day(SINCE) − 7d, floor_utc_day(SINCE))`. This baseline never overlaps
the report, including weekly reports. Reuse Phase 6.5's validated buckets; do not
silently expand retention or fetch extra history solely for this optional section.

State the baseline dates and denominator. For complete coverage, report distinct
PR totals only where verified merge metadata establishes that baseline window,
auto-updates separately, and at most one useful area/category observation. Complete
committer-date buckets alone cannot certify merge-date totals across their edges.
Do not compare today so far to complete days, or weekly's seven days plus today to
a complete seven-day baseline, as if durations matched.
Do not claim acceleration, slowdown, or percentages without comparable non-overlapping
windows and verified counts. Qualitative continuity should name what is progressing
and preserve tests-only scope, workarounds, residual limitations, and PR-reported
validation caveats just as entry descriptions do.

Missing/invalid days are **unknown**, never zero; current partial days never count
as complete. If fewer than seven days are validated (or metadata is insufficient),
omit quantitative trends or explicitly state `N/7 days verified` with the missing
dates and label any totals as observed-only. Do not extrapolate or silently compute
a "seven-day" trend from the subset.

### Themes section (visible summaries, collapsed PR lists)

After the intro block (and optional recent context), render `## 🌟 Themes` before
categorized details. Each theme has a **useful 1–3 sentence synthesis** explaining
what changed and why it matters, followed directly by its associated PR list.
Keep tests-only work distinct from product behavior, retain residual scope and
PR-reported validation limits, and do not manufacture a coherent workstream from
unrelated entries. Keep synthesis to two short sentences where possible; preserve
essential limits, but leave detailed testing evidence in the collapsed entries.
Wrap every associated PR or issue list in `<details>`, even a single item, not
the synthesis. Use one relevant emoji per theme headline as a scanning cue
(for example `🚀` startup, `📊` dashboard, `☁️` Azure, `🧪` test reliability);
do not add emojis to every PR title or decorate every sentence.

```markdown
## 🌟 Themes

### <Relevant emoji> <Theme name>

<1–3 sentences synthesizing the change, impact, and important scope limits.>

<details>
<summary>🔎 Explore <N> PRs</summary>

- [#<PR1>](<url>) — <Actual PR1 title from verified metadata>
- [#<PR2>](<url>) — <Actual PR2 title from verified metadata>
- ...

</details>

### <Relevant emoji> <Theme name>

<1–3 sentences of synthesis.>

<details>
<summary>🔎 Explore <N> PRs</summary>

- ...

</details>
```

Rules for the themes section:

- **Emoji theme heading + short synthesis below.** Use level-three headings
  so themes remain navigable; avoid numbered prose blocks.
- **Synthesis, then authentic titles.** One PR per line with its link and actual
  title, not a vague description or rewritten headline. Escape Markdown where
  necessary without changing the title's words. Do not stuff multiple PRs on one
  line. If the title is unverified, omit it from the theme and disclose the metadata
  gap; do not invent a title.
- **Count the listed set.** Deduplicate associated PR IDs; `<N> PRs`, the visible
  list, and any `<summary>` count must agree. Prefer one primary theme per PR;
  theme counts need not sum to all PRs because automation and standalone entries
  may appear only in the opening counts or categorized details.
- **Collapse every theme list**, regardless of length. Keep the heading and
  synthesis visible; use `<details><summary>🔎 Explore N PRs</summary>` around
  only the titles. Apply the same rule to standalone issue lists. Inline
  references in a short sentence do not need their own disclosure block.
- **3–8 themes typical.** A daily report with 5 PRs may have only 1–2 themes
  (or even none — skip the whole section if there's no narrative). A 10-day
  report with 100+ PRs benefits from 6–10.
- **Author/group attribution when meaningful.** "10 PRs, mostly @adamint"
  is more useful than "10 PRs". Use sparingly — don't attach an author to
  every theme; only when one author dominates.
- **Standalone PRs that didn't fit a theme** remain in categorized details;
  do not add a noisy inline list of miscellaneous PRs to Themes.

Worked example of a long theme:

```markdown
### 🚀 <Evidence-backed theme>

<1–3 sentences explaining what these five PRs change, why it matters, and any limits.>

<details>
<summary>🔎 Explore 5 PRs</summary>

- [#<PR1>](<url>) — <Actual title 1>
- [#<PR2>](<url>) — <Actual title 2>
- [#<PR3>](<url>) — <Actual title 3>
- [#<PR4>](<url>) — <Actual title 4>
- [#<PR5>](<url>) — <Actual title 5>

</details>
```

Worked example of a short theme (also collapsed):

```markdown
### 🧪 <Evidence-backed theme>

<1–3 sentences of synthesis; distinguish test coverage from changed product behavior.>

<details>
<summary>🔎 Explore 3 PRs</summary>

- [#<PR1>](<url>) — <Actual title 1>
- [#<PR2>](<url>) — <Actual title 2>
- [#<PR3>](<url>) — <Actual title 3>

</details>
```

If the entry set genuinely doesn't have themes (e.g. 3 unrelated PRs in a daily
report), omit the themes section entirely and let the section listings speak for
themselves.

### Sections

Group by the work's primary affected area, not by whether it is a fix or feature.
Use verified file paths, area labels, and PR context together. Choose one group per
entry; do not duplicate a cross-cutting PR to inflate section counts. Associated
tests stay with the product change. Incomplete file metadata cannot prove that a
PR is tests-only; use verified scope or Other rather than guessing.

| Primary scope | Section header |
| --- | --- |
| Hosting model, orchestration, hosting testing library, service defaults/discovery | `## 🏗️ Core hosting` |
| Resource/provider-specific hosting packages and client integrations | `## 🔌 Integrations` |
| Aspire CLI, CLI templates, and command behavior | `## 💻 CLI` |
| Dashboard UI, telemetry, and dashboard protocols | `## 📊 Dashboard` |
| Build, CI workflows, engineering scripts, infrastructure-test harnesses | `## ⚙️ CI & engineering` |
| Standalone tests-only work, excluding CI/build infrastructure work above | `## 🧪 Tests` |
| Unresolved/mixed scope, general docs, editor tooling, other standalone changes | `## 📦 Other` |

Render these groups in this order and skip empty sections. Detect CI/build
infrastructure work first, then standalone tests-only work; for remaining work,
prefer the principal product surface over incidental files or generic title
verbs. Core hosting does not mean every `Aspire.Hosting.*` package: resource-
specific hosting integrations belong under Integrations. Preserve useful
sub-area names in entry text. Do not recategorize historical `category` metadata;
the change type and reader-facing area are independent.

Always include the entry count in the header: `## 💻 CLI (42)`. The sum of
section entries plus auto-updates must equal the distinct report-entry set.

Within each section, order entries by `mergedAt` ascending (fall back to
`committed_at` for direct/unresolved commits; break ties by SHA). Before saving,
check adjacent sort keys are nondecreasing. This display order is independent of
the committer-time predicate for daily indexes; merged PR report membership uses
the verified merge-time predicate from Phase 4.5.

### Section collapse rule (`<details>`)

Every nonempty categorized section is **wrapped in a `<details>` block** so
the default view shows the snapshot, themes, and section counts, not a wall of
entries. This applies to daily and weekly reports, including one-entry sections.

Render shape:

```markdown
## 💻 CLI (42)

<details>
<summary>Show all 42 CLI changes</summary>

- **Headline 1** — [#PR1](url) by @author …

  Description paragraph for entry 1.

  [related: …]

- **Headline 2** — [#PR2](url) by @author …

  Description paragraph for entry 2.

</details>
```

**Because categorized sections are behind a click, use the full multi-line entry format
inside them — not the compact one-liner.** The reader has explicitly opted into
detail by expanding. Apply the entry rules below (bold headline + blank +
description + blank + optional related) inside the details block. Do not
abbreviate.

Always render the section's `## Header (N)` line **outside** the `<details>`,
not inside the `<summary>`. The header stays in the document outline / TOC even
when collapsed; the `<summary>` provides the click-to-expand affordance with a
short hint like `Show all 42 CLI changes`.

The themes section itself (described above) is **never** collapsed —
themes are the orientation the reader needs first. If the themes section grows
unwieldy (> 10 themes), tighten the prose; don't hide it behind a click.

### Entry format (headline + description, scannable)

The reader scans the **bold headlines down the left edge** and only reads
descriptions for items that catch their interest. Optimise for that workflow.

Each entry is a top-level bullet with the structure:

```
- **<Topic headline, 4–8 words>** — [#PR](pr-url) by @author · <Fix / Feature / Improvement / Refactor / Tests / Docs / Infrastructure / Chore>[ · fixes [#N](issue-url)[, [#M](issue-url)]]

  <One- or two-sentence description, OR nested bullets for multi-part changes.>

  [related: [#NNNN](url) (<Nd> ago, <signal>)]
```

**Critical: leave a blank line after the headline line, before the description, and
before the `[related: …]` line.** Without the blank line, GFM treats the description
as a continuation of the headline paragraph and the bold headline visually fuses with
the prose. The blank line turns each block into its own paragraph inside the list
item, so the headline sits on its own line and the reader can scan headlines
independently of bodies.

Indent the description (and nested bullets, and the `[related:]` line) by **2 spaces**
so they hang under the bullet's text, not under the bullet marker. Leave a blank line
between entries (so two consecutive entries produce a clean visual break, not just a
line wrap).

#### Headline (the bold line)

- **Topic, not action.** The section names the area; the entry-level change type
  distinguishes fixes from features and tests. The headline names the *thing* being changed.
  - ✅ `**\`HostUrl\` under the container tunnel**`
  - ✅ `**Helm chart options consolidated on \`WithHelm(...)\`**`
  - ❌ `**Fixed HostUrl resolution under the container tunnel**` (prefer the topic)
- **4–8 words** typical, hard cap 12. Compress aggressively. Use code formatting
  for API names, paths, and CLI commands so they pop in scan view.
- **Use the team's vocabulary, not your paraphrase.** When the repo-knowledge
  cache (Phase 1.5) provides a `lexicon`, prefer canonical terms from it over
  generic paraphrases. For Aspire that means "container tunnel" not "tunnel
  proxy", "DCP" not "the orchestrator", "ATS" not "the type system", "polyglot
  AppHost" not "non-C# AppHost". When in doubt, scan recent JSONL `body_excerpt`
  fields — terms used by multiple PR authors are canonical.
- **Don't reuse the PR title verbatim.** PR titles often add framing the reader
  can already see (`Fix X`, `Add Y`); strip it. The reader can click the PR link
  for the full title.
- **Trailing meta on the same line, after `— `.** Format:
  `[#NNNN](pr-url) by @author` plus optional ` · fixes [#N](issue-url)[, ...]`
  for fix entries, plus optional ` · backport of [#NNNN](pr-url)` if the PR is a
  backport, plus optional ` · N files` only when ≥ 30. Keep this in this exact
  order: `PR · fixes · backport · files`. No file count, SHA, or commit URL by
  default.

#### Description (the body line / nested bullets)

Use **one of two shapes**, picking whichever fits the change:

**(a) Single description line** — for changes with one cohesive story:

```
- **`HostUrl` under the container tunnel** — [#16684](…) by @danegsta · fixes [#16641](…), [#16642](…)

  Containers referencing app-model host ports were hitting `FailToStart` because the endpoint was read before allocation. Now treated as a dependency and resolved via the endpoint's async port property.
```

Aim for 1–2 sentences. Lead with the symptom, follow with the fix; or lead with
the change, follow with the why. No section verb echo (`Fixed …`, `Added …`).
Describe the work, not PR assessment/checklist/revision boilerplate. If a cached
excerpt is only boilerplate, follow Phase 4's refresh rule rather than copying it.
Author the description from substantive full PR-body content; `body_excerpt`
is an indexing aid, not a script-copyable rendering template. Omit `Fixes`,
`Related`, `Follow-up`, and `Depends-on` lead-ins, source list markers, and
stacked-PR coordination notes. Existing metadata-gap rules still apply.

**(b) Nested bullets** — for multi-part changes (PR body says "three fixes",
"two improvements", or contains a numbered list of distinct changes):

```
- **Extension Run Without Debugging — three fixes** — [#16794](…) by @adamint

  - Restored the build (the `watch` expression wrongly skipped it for extension hosts).
  - Honored the IDE's `SupportedLaunchConfigurations` for `"project"`, so VS Code without the C# extension falls back to `ExecutionType.Process` instead of dying.
  - Removed the always-no-op `NoExtensionLaunch` flag.
```

Each nested bullet is itself one short sentence. Don't nest more than one level.
If a PR has both a coherent story AND multiple distinct changes, prefer (a) and
mention "(N parts)" in the headline rather than over-nesting.

#### Cross-links (the related line)

Append on a third line as `[related: …]`. Cap at 2 cross-links per entry; pick the
two strongest signals (priority: same-issue / mention > file overlap > same area).
Skip cross-links entirely if the entry is already busy (long description + many
nested bullets).

```
  [related: [#16537](…) (1d ago, container tunnel), [#16162](…) (13d ago, TS AppHost toolchains)]
```

Cross-link signal text should be a **human-readable topic** (e.g. `container tunnel`,
`milestone changelog`, `CLI init flow`), not the literal signal name (`file overlap`,
`same area`) — the reader cares why this is related, not how the matcher decided.

### Auto-updates

Auto-updates are **never** rendered as bullets. They appear only in the Auto-updates
counts line in the intro block. The JSONL still records them for reproducible counts
and trends, but they are excluded as cross-link targets.

### Daily, weekly, and custom reports

**One shared format.** Weekly and custom reports work the same way as daily
reports — all categorized sections wrap in `<details>` so the default view
stays scannable, and the entries inside collapsed sections use the full
multi-line format. There's no separate "compact range format" anymore.

What differs by mode:

- **Weekly and custom windows > 36h lead with Themes** when there are substantive
  entries. If there is no supported common narrative, say so briefly rather than
  inventing one; an empty/automation-only report needs no Themes. For daily reports,
  Themes are optional when there is no meaningful synthesis.
- **Sections aggregate across the whole window in `mergedAt` order** for range
  reports — no per-day subheadings within sections (readers care about "all
  CLI changes this week", not "CLI changes on Tuesday").
- **Cross-links inside collapsed sections are still rendered**, but as part of
  the entry — no special treatment.

### Truncation

Collapsing every categorized section handles default-view size concerns. Only
apply additional truncation when a **single section exceeds 60 entries**: keep
the first 40 entries inside the `<details>` block in full, then add a nested
`<details><summary>Plus N more (one-line summary)</summary>` containing
one-liners (`- title ([#PR](url) by @author)`) for the remainder.

### Worked example

This is a layout template, not evidence about real PRs or issue counts. Replace
placeholders with verified metadata; the two listed PRs below are distinct.

```markdown
# Aspire — Today so far

9 Dec 2026 00:00 → 9 Dec 2026 17:51 UTC · today so far

| Metric | Result |
|---|---|
| 🔀 PRs merged to origin/main | **2** |
| 🤖 Bot-authored PRs | **0** |
| ✅ Currently closed issues — GitHub search | **<I>** |

**👥 Top PR authors:** @<human1> **1** · @<human2> **1** (tied)

Issues: GitHub search; indexing/reopens may omit closures.

## 🌟 Themes

### 🚀 <Evidence-backed theme>

<1–3 sentences explaining the outcome and why it matters. Make clear that only
the first PR changes product behavior; the second adds regression coverage.>

<details>
<summary>🔎 Explore 2 PRs</summary>

- [#<PR1>](<url>) — <Actual product-fix PR title>
- [#<PR2>](<url>) — <Actual tests-only PR title>

</details>

## 💻 CLI (1)

<details>
<summary>Show 1 CLI change</summary>

- **<CLI product topic>** — [#<PR1>](<url>) by @<human1> · Fix

  <Symptom, resolution, and any remaining scope limitation supported by the PR.>

  [related: [#<earlierPR>](<url>) (2d ago, <topic>)]

</details>

## 🧪 Tests (1)

<details>
<summary>Show 1 test</summary>

- **<Regression coverage topic>** — [#<PR2>](<url>) by @<human2> · Tests

  <What the test proves; do not describe tests-only work as another product fix.>

</details>
```

## Phase 9: Persist JSONL index

Calendar-day indexes are independent of report filenames and windows. Daily mode
validates/rebuilds today's partial index; past `--for` requests rebuild that complete
day. Weekly mode validates/rebuilds its seven complete days and today so far as
**eight separate UTC buckets**, never as one weekly JSONL. Custom ranges only use
Phase 6.5's history repairs. `--no-backfill` does not suppress daily/weekly report-day
index validation and updates.

For each date `D`, select the **whole day** from Phase 2, using
`[D T00:00Z, D+1 T00:00Z)` for past days and `[D T00:00Z, RUN_NOW)` for today.
Do not just filter the report's eligible PRs: committer dates and merge dates can
differ, and a partial/custom report cannot establish whole-day coverage.
Reuse valid caches and shared metadata,
deduplicate by SHA, and validate exact coverage as in Phase 6.5 before replacement.
Today's file remains partial, never a full-day baseline. Index rebuilds do not
change the report's selected entries or bounds.

Write `$STATE_DIR/<D>.jsonl`, one entry per SHA (including auto-updates and direct
commits). Schema:

```json
{
  "sha": "abc...",
  "short_sha": "abc1234",
  "pr": 1234,
  "pr_id": "PR_...",
  "title": "...",
  "author": "alice",
  "author_type": "User",
  "committed_at": "2026-05-05T12:34:01Z",
  "merged_at": "2026-05-05T12:34:00Z",
  "base_branch": "main",
  "merge_sha": "abc...",
  "category": "fix",
  "area": "Hosting",
  "area_source": "cache",
  "files": ["src/Aspire.Hosting/Foo.cs", "..."],
  "files_truncated": false,
  "issues": [999],
  "body_excerpt": "up to 4 substantive lines, max 280 chars",
  "is_auto_update": false,
  "auto_update_kind": null,
  "enrichment_status": "complete"
}
```

`committed_at` comes from Git and determines **index date** membership; verified
`merged_at` determines merged-PR report/statistic membership and display order.
Retain verified PR identity, branch, merge SHA, and author type for later reuse.
Missing fields in legacy caches cannot establish those facts: fetch only the
missing metadata before claiming verified statistics. For direct commits use
`pr: null`, `pr_id: null`, and `merged_at: null`; unknown author type is null.
For failed enrichment use `enrichment_status: "skipped"` plus
an `enrichment_reason` (e.g. `rate limit`), retaining the SHA and Git-proven fields;
do not fabricate empty metadata as if fetched successfully. Use these quality
markers to retry missing enrichment on a later run.

Write **atomically** to a unique sibling `*.tmp` inside `$STATE_DIR`, validate its
schema, boundaries, and exact SHA set, then rename over the destination. On failure,
remove only that staging file, preserve the old index, exclude invalid old data
from this run, and warn. Successfully verified empty days use zero-byte JSONL;
they are distinct from missing or failed days. No day may contain another day's SHA.

## Phase 10: Output

- Default mode:
  - Save the final markdown (including human-readable UTC bounds, today-so-far labels, and
    coverage warnings) before printing. Read that artifact back; do not compose a
    separate terminal summary or change its counts, header, or order.
  - Print the markdown file contents to the terminal. If > 80 lines, print the first 80
    and then `... (full digest at <abs-path>)`.
  - End with the absolute path of the `.md` file on its own line.
- `--quiet` mode:
  - Print **only** the absolute path of the `.md` file on its own line. Nothing else.
  - Zero-activity reports still produce a markdown path; unavailable statistics are
    not zero activity and must remain identified in the artifact.

## Error handling

| Condition | Behavior |
| --- | --- |
| cwd is not a git repo | `--quiet`: exit 1 with stderr message. interactive: tell the user and exit. |
| `origin` not on github.com | proceed with commit-only evidence; mark unavailable GitHub statistics once, without technical/account boilerplate. |
| `gh` not installed, or an actual current API request fails | reuse suitable verified metadata where possible; mark affected current statistics unavailable/partial with one concise reason. Do not print inactive-account warnings or names, or treat a global credential-status failure as proof the actual request cannot work. |
| `gh` rate-limited mid-run | stop scheduling requests; render **all** selected commits, using `(enrichment skipped: rate limit)` for unresolved metadata. Indexes must still have their exact expected SHA sets, with skipped-enrichment markers; never save only enriched rows. Warn that PR counts/categories may be incomplete. |
| `git fetch` failed | continue with local `origin/main`; disclose `Current landing data may be stale: fetch failed.` once, without printing a pinned SHA or credential/account diagnostics. |
| No eligible PRs/direct commits | render a zero-landing report with the independently collected issue statistic and no empty Themes/category sections. Verified empty daily indexes may be written; failed collection is unavailable, not zero. |
| Invalid/partial legacy daily cache | validate against pinned Git history and rebuild accurately before atomic replacement; if repair fails, preserve the file but exclude invalid data and identify the coverage gap. |
| Backfill (Phase 6.5) fails or is interrupted | keep validated JSONL already written; render the report and add one coverage note only if displayed related context/trends are affected. Never block the requested report on backfill. |
| Issue 404 / private | omit the issue context from the bullet (still keep `(fixes #N)` so the link is visible) and continue. |

Never crash silently. In `--quiet` mode, write all warnings to stderr; stdout is reserved
for the single path line.

## Examples

### Daily: today so far

> **User:** daily digest
>
> At captured now `2026-12-09T17:51:00Z`, the report starts:
>
> ```markdown
> # Aspire — Today so far
>
> 9 Dec 2026 00:00 → 9 Dec 2026 17:51 UTC · today so far
> ```
>
> Statistics, synthesis/title lists, and categorized details follow the shared
> template above. Save `2026-12-09.md`; print that artifact with the 80-line rule,
> then its absolute path. `--last 1d` and `--for today` select the same period.

### Non-interactive

> **User:** digest --quiet
>
> **Output (stdout):**
> ```
> /Users/.../state/digests/microsoft-aspire/2026-12-09.md
> ```

### No landings in a custom window

> **User:** digest --since 2026-12-09T17:21Z --until 2026-12-09T17:51Z --quiet
>
> When verified there are no eligible PRs/direct commits, still save the report
> with zero landings and the independently collected issue statistic (or unavailable):
>
> **Output (stdout):**
> ```
> /Users/.../state/digests/microsoft-aspire/range_20261209T172100Z_20261209T175100Z.md
> ```

### Past single day

> **User:** digest --for 2026-05-03
>
> Renders `# Aspire — 3 May 2026` with the same section structure. Updates the daily
> history slot for 2026-05-03 (overwrites if present).

### Weekly: seven complete days plus today so far

> **User:** digest --last 7d
>
> At captured now `2026-12-09T17:51:00Z`, the report starts:
>
> ```markdown
> # Aspire — Weekly digest
>
> 2 Dec 2026 00:00 → 9 Dec 2026 17:51 UTC · 7 complete days + today so far
> ```
>
> Save `weekly_2026-12-09.md`. `weekly digest` and `last 7 days` select the same
> period; an explicit `--since 7d` remains a rolling custom duration.
> Sections (🏗️ Core hosting / 🔌 Integrations / 💻 CLI / etc.)
> aggregate across the whole window in `mergedAt` order — **no per-day subheadings**
> within sections (readers care about "CLI changes this week", not "CLI changes on Tuesday").
> Auto-updates collapse into one summary line in the intro.
>
> Validate/rebuild eight independent UTC date indexes: Dec 2–8 complete, Dec 9
> partial through captured now. Never save a weekly JSONL or call Dec 9 complete.
> Related links point strictly before 2 Dec 2026 00:00 UTC.

### Bounded past range

> **User:** digest --since 2026-05-01 --until 2026-05-04 --quiet
>
> **Output (stdout):**
> ```
> /Users/.../state/digests/microsoft-aspire/range_20260501T000000Z_20260504T000000Z.md
> ```

## After running

In interactive mode only, after printing the digest, do **not** ask follow-up questions
unless the user has expressed interest in a specific entry. Stay silent and let them
drive. (This skill is a snapshot, not a conversation starter.)
