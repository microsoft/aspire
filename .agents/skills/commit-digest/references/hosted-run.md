# Hosted invocation

The manually dispatched `.github/workflows/commit-digest.md` is a thin caller of
this skill. It does not configure a cadence or publish GitHub issues.

The agent sandbox has no `GH_TOKEN`, and `github.com` / `api.github.com` are not
on its AWF network allowlist. Use the configured GitHub MCP tools for PR/issue
data, local Git for history, and `context.json` for the captured issue aggregate;
do not use shell `gh` or direct HTTP requests for GitHub metadata.

1. Read `/tmp/gh-aw/digest/context.json`. Set `RUN_NOW` from `run_now`,
   `COMMIT_DIGEST_STATE_DIR` from `state_dir`, `DIGEST_MODE` from `mode`, and
   `DIGEST_MAIN_TIP` from `source_tip`; do not recapture the clock. Host step
   environment variables may not be forwarded into the agent sandbox, so use
   this context file rather than assuming they are present.
   Use `closed_issues.count` as the opening closed-issue statistic. Its `query`
   and `source` record the body-free GraphQL search aggregate captured during
   preparation; it is not the number of accessible issue payloads. Do not fetch
   issue bodies to recount it or bypass any data-access integrity filter.
2. Before changing directory, set `SKILL_ROOT` to the absolute path of this
   repository's `.agents/skills/commit-digest`. Run the skill in the context's
   `source_dir` for `daily --quiet` or `weekly --quiet` as requested.
   The reporting source is always `microsoft/aspire`; the workflow repository
   holds its own memory branch. This lets a personal test repository exercise the
   real public report without writing Aspire's memory.
3. Use the existing complete first-parent history and captured source tip. Do not
   fetch a newer tip halfway through the run. Follow the skill's UTC-day cache
   validation and repair phases. Write diagnostics only under
   `/tmp/gh-aw/digest/diagnostics/`, not among persisted cache files.
4. Generate the expected report and all required daily JSONL indexes. An empty
   verified day still needs an empty index; a missing file is not a zero day.
   Extract substantive PR descriptions rather than assessment/revision boilerplate;
   refresh unusable cached excerpts even when marked `enrichment_status: complete`.
   Author descriptions from substantive full PR-body content, not by
   script-copying `body_excerpt`. Omit `Fixes`, `Related`, `Follow-up`, and
   `Depends-on` lead-ins, source list markers, and stacked-PR coordination notes.
   If a full body is unavailable, follow the skill's existing metadata-gap rules.
5. Validate from the original skill directory:

   ```bash
   python3 "$SKILL_ROOT/scripts/workflow.py" validate \
     --mode "$DIGEST_MODE" --run-dir /tmp/gh-aw/digest
   ```

6. Call the `save_cache` safe-output tool once. Only its separate, detection-gated
   job has write permission. It rechecks staged data and persists the bounded
   state with the trusted script from the workflow's source revision.

All detailed reporting rules remain in `SKILL.md`. Do not replace them with a
generic commit list. Partial metadata must remain honestly qualified; transport,
validation, or persistence failures must not be reported as a successful run.
Validation and the writer require the closed-issue metric to match the captured
aggregate and reject the observed copied PR-assessment paragraph. Accessible
detail-list limitations do not make a successful search aggregate partial;
the report still retains the search indexing/reopens caveat.

The custom cache writer deliberately differs from built-in gh-aw repo-memory:
the latter overlays uploaded files and does not delete omitted historical files
([v1.2.2 reference](https://github.com/github/gh-aw/blob/v1.2.2/docs/src/content/docs/reference/repo-memory.md#custom-validation)).
Explicit replacement of this dedicated branch's current tree makes retention
effective without rewriting history or touching other workflows' memory.
