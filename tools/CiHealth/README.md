# CI health collector

The GitHub Actions workflow uses `collect` and `publish` with `config.json`.
Those commands and the GitHub snapshot format are unchanged by Azure support.

## Azure DevOps

Run the Azure commands from a trusted local checkout, outside GitHub Actions.
Both commands use Azure CLI sign-in or `AZURE_DEVOPS_EXT_PAT` for read-only Build
API access; Git uses the configured Azure DevOps credential helper separately.
Publication additionally requires write access to `memory/ci-health` in the
internal Aspire repository.

The official Azure DevOps .NET client discovers Build API routes at the
organization endpoint, then fetches data from the internal project. It keeps the
original JSON and continuation headers so validation sees all cursor values
and preserves the exact source timestamps. Build data requests must return
HTTP 200; partial responses cannot establish date coverage. The `api_requests`
receipt counts Build data requests; `http_requests` also counts route discovery.

```sh
dotnet run --project tools/CiHealth -- collect-azure --out-dir /path/to/private/new-audit
dotnet run --project tools/CiHealth -- publish-azure \
  --seed-file /path/to/private/new-audit/ci-health-azure.json.gz \
  --expected-head '<expected_head from the collection receipt>'
```

Collection tracks official CI (1602) on `main` and the single highest numeric
`release/<major>.<minor>` branch in the internal mirror, plus scheduled source
indexing (1693) on `main`. A higher branch takes precedence even if it has no
builds yet. The collector reconciles 90 UTC dates; it retains missing counted
builds for tracked lanes within that window and labels them unverified.
Builds whose latest start or finish is after the collection cutoff are picked
up on the next refresh.
Completed builds use timeline evidence for retries and failed stages/jobs. If
a stage or job advances after the cutoff before its timeline is read,
collection fails rather than reporting that evidence at the older cutoff.
These pipelines are not tracked as test pipelines: new evidence reports no
recognized test results, not a passing test run. Historical evidence is reused
when the build is unchanged. Collection has a 10-minute deadline; publication
has a four-minute deadline.

The Azure commands require Git to resolve exactly one fetch and one push URL,
both matching the internal Aspire repository. Publication checks the push URL
again just before pushing. Use a trusted Git installation, configuration and
credential helper; do not change the Git configuration while the command runs.
Azure collection reads the existing private `ci-health-azure.json.gz` snapshot
and never pushes.
The collector reads schema 2 and 3 snapshots for migration and writes schema 4,
which records the pipeline's source repository ID and the release selected from
its refs (or `null` when there is no numeric release).
Publication preserves the previous commit and other files; rejects builds that
start or finish after the cutoff, an older cutoff, or a changed repository or
release selection; and uses the captured branch head as a push lease. If the
lease is stale, collect again rather than supplying a new
head for an old snapshot. Before retrying an interrupted push, check whether
the attempted commit reached the branch. Superseded releases remain available
in earlier commits, but are no longer refreshed in the active snapshot.
