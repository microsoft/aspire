# Telemetry run history for orchestration-integrated AI development loops

**Status:** In-progress.

## Summary

Make retained telemetry runs discoverable and addressable through the CLI and Dashboard HTTP API. An agent should be able to capture a run ID, stop the application, and later investigate that exact run through CLI commands without restarting the AppHost.

## Goals

- Enable agent-driven AI development loops that record telemetry, recover it after an application or agent session ends, and compare evidence across runs.
- Help developers and agents validate code changes against a recorded baseline, using run IDs and startup provenance to distinguish each iteration.
- Make captured telemetry from all resources in a run available through that run, regardless of resource type.
- Print the effective run ID in `aspire start` and `aspire run` output, including when Aspire generates it.
- Include the run ID in `aspire ps` JSON results.
- Add `aspire runs`, with optional AppHost filtering and table or JSON output.
- Expose run discovery and explicit run selection to HTTP clients and agents.
- Query retained telemetry when neither the AppHost nor its Dashboard is running by starting a temporary Dashboard, querying it, and stopping it.
- Never substitute current-run data for a requested historical run.

## Non-goals

- Restarting an AppHost or its resources to investigate history.
- Changing persistence modes, retention limits, pinning, or schema migration policy.
- Automatically capturing console logs that are not already captured by the Dashboard.
- Making resource commands, lifecycle operations, or `aspire describe` operate on historical resources.
- Adding run discovery, run-ID selection, or temporary historical readers to MCP tools.
- Adding new metrics-query, historical export, or cross-run comparison APIs. Existing metrics remain stored and viewable in the Dashboard.
- Providing a production telemetry service or searching another user's data or other machines.

## Example usage: agent development loop

A developer asks an agent:

> The catalog page is slow. Find the cause, make a targeted fix, and use telemetry to show whether the same workload improves without introducing errors.

The example application has a `frontend` and a `catalogservice`. The agent uses a repeatable workload of 20 catalog-page requests with the same input data, concurrency, and warm-up procedure for each run.

### 1. Record a baseline

The agent starts the unchanged application, records the effective run ID from successful startup output, and waits for readiness:

```powershell
$appHost = 'C:\work\shop\Shop.AppHost\Shop.AppHost.csproj'
$dataDirectory = 'C:\work\shop\.aspire\dashboard-data'
$env:ASPIRE_DASHBOARD_DATA_DIRECTORY = $dataDirectory

$baseline = aspire start --apphost $appHost --run-id catalog-baseline-20261019-01 `
    --format json --non-interactive | ConvertFrom-Json
$baselineRunId = $baseline.runId

aspire wait frontend --apphost $appHost --non-interactive
aspire describe frontend --apphost $appHost --format json --non-interactive
```

The agent checks command exit codes and confirms that startup returned a run ID before proceeding. It uses the reported ID rather than assuming the requested value became effective.

Using the frontend URL returned by `describe`, the agent executes the workload and checks the responses for correctness as well as recording telemetry. It then stops the application and inspects the baseline's retained spans:

```powershell
aspire stop --apphost $appHost --non-interactive
aspire otel spans --run-id $baselineRunId --limit 200 --format json
```

The baseline shows repeated database lookups within each catalog request. The agent explains the evidence and proposes consolidating those lookups without changing the returned products.

### 2. Change the code and record a candidate

The developer approves the targeted change. The agent edits the catalog service, runs the relevant tests, and starts a new run rather than mixing the changed application's telemetry into the baseline:

```powershell
$candidate = aspire start --apphost $appHost --run-id catalog-candidate-20261019-01 `
    --format json --non-interactive | ConvertFrom-Json
$candidateRunId = $candidate.runId

aspire wait frontend --apphost $appHost --non-interactive
aspire describe frontend --apphost $appHost --format json --non-interactive
```

The agent checks startup success, discovers the new frontend URL, and repeats the same workload and response checks. After the workload finishes, it stops the candidate:

```powershell
aspire stop --apphost $appHost --non-interactive
```

### 3. Recover and compare the evidence

With neither application run active, the agent retrieves each run's telemetry independently:

```powershell
foreach ($runId in @($baselineRunId, $candidateRunId))
{
    aspire otel traces --run-id $runId --limit 200 --format json > "$runId-traces.json"
    aspire otel spans --run-id $runId --limit 200 --format json > "$runId-spans.json"
    aspire otel logs --run-id $runId --limit 200 --format json > "$runId-logs.json"
}
```

The CLI starts and stops a temporary reader Dashboard as needed; it does not restart the AppHost. The agent compares the returned snapshots itself. There is no dedicated cross-run comparison command or API.

For matching workload requests, the agent compares request durations, database calls per request, and correlated warnings and errors. It verifies that the query limits and retained data cover the workload before drawing conclusions; an empty result or a truncated sample is not proof of an improvement. Console logs can supplement this evidence only if their streams were captured while the run was live.

The agent reports both run IDs, the code change, response checks, and representative trace/span evidence to the developer. If the candidate is still slow or introduces an error, the developer asks the agent to refine the change. The agent repeats the edit, test, run, and compare steps with a new unique run ID, keeping the original baseline available while it remains retained.

If the agent session ends, a later session can recover the run IDs and startup provenance without running the application again:

```powershell
aspire runs --apphost $appHost --format json
```

It can then query the selected IDs to resume the investigation. Recovery depends on the runs still being retained; run history is not a permanent archive.

## Run identity and storage

### Identity

A run ID identifies a telemetry run, not an AppHost process, resource process, trace, or CLI invocation. The Dashboard stores and serves that run. In `Run` persistence mode, it identifies one retained database. Resource restarts and AppHost watch updates that keep the same Dashboard database do not create a new ID.

Restarting or rebuilding only the Dashboard from the same running AppHost reopens its retained run. Hosting passes the same host-reserved run configuration it used at startup, and the Dashboard reopens the run if it was already published. Starting a new AppHost with `--run-id` is not a resume.

For the Dashboard, `Resume` with an explicit run ID reopens that retained database under `runs/<id>/`; `Resume` without a run ID still uses the application-named database under `resumes/`. Resuming by ID preserves the run's original ID spelling, start time, provenance, pin state, and telemetry. It requires the same exclusive per-run lock as a writer and fails if the run is in use, missing, or incompatible. It never replaces the database or creates a new run.

For an AppHost launch, Hosting's reservation is authoritative for both generated and requested IDs. For a standalone Dashboard, the Dashboard allocates the ID. The AppHost reports that identity over the existing backchannels; the CLI must not reconstruct it from a timestamp, PID, directory name, or a requested value.

Run IDs are unique within a Dashboard data root, across applications. This matches the existing shared `<data-root>/runs/<run-id>` layout and allows a run ID returned by unfiltered discovery to identify one run without an additional AppHost argument. Different data roots can contain the same ID.

### Generated and requested IDs

`aspire start` and `aspire run` accept optional `--run-id <id>`. Omitting it preserves automatic UTC timestamp IDs in the existing invariant Gregorian `yyyyMMddTHHmmssfffZ` format. Automatic collisions allocate a different ID; concurrent processes must never share a writable database.

Detached launches through `aspire start` or `aspire run --detach` forward an explicit ID as `--run-id <id>` to the child `aspire run`, before any `--` AppHost argument separator. The child CLI passes the ID through normal Dashboard configuration. Launch-profile settings may override that value; no separate run-ID environment marker forces the CLI choice. Captured startup metadata continues to use the environment handoff.

For polyglot AppHosts, the CLI passes the run configuration and captured metadata to the final managed server that starts the Dashboard. Capture can overlap server preparation and SDK bootstrap; neither waits for the metadata.

A requested ID:

- Contains 1-64 ASCII characters: letters, digits, hyphens, or underscores, beginning and ending with a letter or digit.
- Rejects path separators, dots, whitespace, Unicode, and traversal. Filesystem naming restrictions, including Windows reserved device names, are left to filesystem operations.
- Is reserved case-insensitively across all platforms: `RunA` and `runa` cannot identify separate runs in one root. Preserve the spelling chosen at creation and return it in output.
- Must not already exist or be reserved by another launch or Dashboard, even for another application. A duplicate fails without overwriting or reusing data.
- Requires `Run` persistence for a new AppHost launch. An explicit AppHost ID with `None`, `Resume`, or a disabled Dashboard fails clearly.

Validate explicit CLI IDs at the CLI boundary and configured IDs in Hosting and Dashboard. An explicitly empty or whitespace-only CLI value is invalid; an empty optional configuration value is absent. Reserve the ID using the existing cross-process locking model, not a check-then-create sequence. Retention orders by start metadata, not by user-specified ID.

For a requested ID, launch success requires that Hosting reserved the ID it resolved from its configuration, including launch-profile overrides; the CLI reports the ID the AppHost returns rather than requiring it to equal the original option. An older AppHost that cannot report an ID or a duplicate reservation must not produce successful named-run output. Stop the processes owned by that failed launch.

### Authoritative reservation and AppHost startup

The CLI validates an explicit `--run-id` but does not check whether the ID is available or reconstruct AppHost configuration. Hosting resolves configured IDs and data roots using the actual AppHost configuration, including launch profiles and application code. For a requested ID, Hosting's reservation is the sole authority for duplicate detection.

When the app model contains the Dashboard resource and the Dashboard uses `Run` persistence, Hosting reserves the run before creating any DCP resource, including the Dashboard. Hosting uses the requested ID when one is configured and otherwise generates a timestamp ID with the same allocation code that a standalone Dashboard uses. Reservation uses the shared code in the resolved data root:

1. Resolve a canonical per-ID lock path in the shared runs directory so case variants and different AppHosts contend for the same lock on every platform.
2. Acquire the exclusive cross-process lock before creating the run directory. An ID already reserved by another launch fails as a duplicate.
3. While holding the lock, check for an existing run directory, including case variants. A completed run still owns its ID even though its writer released the lock.
4. Create the run directory and hold the lock for the AppHost's lifetime. Creation, historical leasing, and pruning agree on the canonical lock identity, so other Dashboards and the CLI neither reuse nor prune the run while the AppHost runs. If the AppHost process exits, the operating system releases the lock.
5. When the orchestrator stops during AppHost shutdown, delete the run directory if the Dashboard never published `run.json`, then release the lock. This doesn't depend on the AppHost disposing the application. Do not remove another run to make room.

A duplicate or failed reservation fails AppHost startup with `run_id_already_exists`, `dashboard_run_unsupported`, or `dashboard_run_startup_failed` before any application resource starts, so no owned workloads need cleanup. Resources start in their normal order; the Dashboard does not gate application resources.

Hosting passes the reserved data root, `Run` persistence, the run ID, and `Dashboard:Run:ReservedByHost=true` (`DASHBOARD__RUN__RESERVEDBYHOST`) to the Dashboard. A Dashboard with this setting opens the existing directory whose name matches the ID exactly, and does not take the run lock that its AppHost holds. If `run.json` exists, for example after a Dashboard restart, it resumes that run. Otherwise it removes any partial database left by an earlier Dashboard process and starts the run. It never deletes the reserved directory. The setting requires a run ID and `Run` persistence.

Reservation and the Dashboard configuration are the same whether the Dashboard resource is an executable, a project, or a container.

#### Dashboard capabilities

The Dashboard publishes `aspire-dashboard.capabilities.json` next to its executable in its build output, bundle, and NuGet package:

```json
{
  "capabilities": [
    "host-reserved-run"
  ]
}
```

When Hosting launches the Dashboard from a configured path that exists, it reads this file before reserving. For `aspire-managed`, it reads the file in the sibling `dashboard` directory, where `aspire-managed dashboard` runs the Dashboard. If the Dashboard doesn't declare `host-reserved-run`, it would ignore the reserved run, so the AppHost would report a run ID that has no telemetry. Hosting fails AppHost startup with `dashboard_run_unsupported` before any resource starts. The message names the Dashboard directory and says to update the Aspire CLI and the `Aspire.Hosting.AppHost` package to match `Aspire.Hosting`, or to set the persistence mode to `None`. A missing, unreadable, or malformed file declares no capabilities, and unknown capability names are ignored.

This can happen when the Dashboard is older than `Aspire.Hosting`. For example, an older Aspire CLI passes its bundled Dashboard, or an integration package moves `Aspire.Hosting` ahead of the `Aspire.Hosting.AppHost` version that selects the Dashboard package. Hosting uses a file rather than the Dashboard version because single-file Dashboard executables on Linux and macOS don't expose a readable version.

Because Hosting knows the ID before the Dashboard starts, it reports the run ID and data root over the existing backchannels without reading them back from the Dashboard. `None` and `Resume` persistence don't reserve a run; the AppHost passes the persistence mode and any configured data root, and reports no run ID.

A standalone Dashboard communicates startup failures through process exit codes: `100` for unexpected failure, `101` for configuration validation, `102` for address-in-use, and `103` for a duplicate run ID. Human-readable stderr provides diagnostics and recovery guidance. When Hosting rejects a requested ID, it aborts AppHost startup, and the CLI preserves exit code `24` for foreground and detached launches, even if the detached child exits before the parent receives the backchannel error.

The CLI may build the AppHost and stop an existing instance before discovering a duplicate. Orchestration infrastructure may also be prepared before reservation. Rejecting a duplicate does not restore an instance stopped by the normal replacement-launch flow.

Limitations:

- Hosting's resolved data root takes precedence over a root set only in a Dashboard configuration file.
- A container Dashboard must be able to reach Hosting's resolved data root at the same path, for example through a bind mount.
- Hosting only checks Dashboard capabilities for a Dashboard it launches from a configured path. A Dashboard resource that the app model supplies, such as a project or container, is not checked; if it predates host-reserved runs, it ignores `Dashboard:Run:ReservedByHost` and the AppHost reports a run ID that the Dashboard never publishes.
- The reservation has no token. Any Dashboard started with `Dashboard:Run:ReservedByHost=true` adopts an existing run directory with that ID, so the setting is only for Dashboards launched by the reserving AppHost.
- If the AppHost process crashes before the Dashboard publishes, an unpublished run directory remains. It is not listed as a run, but it keeps the ID reserved until it is deleted.

### Duplicate-ID launch errors

If `aspire start --run-id <id>` or `aspire run --run-id <id>` specifies an ID that already exists or is reserved by another launch, fail with the stable error code `run_id_already_exists` and dedicated CLI exit code `CliExitCodes.RunIdAlreadyExists` (value `24`). This includes foreground, detached, and JSON launches, case-only duplicates, and duplicates belonging to another application in the same data root.

Write a localized, actionable message to stderr containing the stable error code, requested ID, resolved data root when known, and recovery guidance. Hosting reports the data root in which it attempted the reservation; a standalone Dashboard prints its actual resolved root in its stderr diagnostic. For example:

```text
Error [run_id_already_exists]: Run ID 'incident-42-before' already exists or is reserved in Dashboard data directory 'C:\Users\me\.aspire\dashboard'. Choose a different --run-id or omit --run-id to generate a new ID.
```

Do not return a successful launch object, silently generate a replacement for a requested ID, overwrite the existing run, or reduce this failure to a generic Dashboard-startup error. Preserve the typed duplicate error from the authoritative reservation through the AppHost and detached CLI child to the invoking command; do not infer it by parsing human-readable logs. Concurrent reservation conflicts and completed-run conflicts produce the same code and message.

Duplicate reservation must not modify the existing run or stop its owning processes. Clean up only resources owned by the failed launch before returning the duplicate-ID exit code. This does not undo stopping an existing instance as part of the CLI's normal replacement-launch flow.

### AppHost association

Store the optional `appHostPath` entry in the run's `Metadata` dictionary. Hosting supplies the canonical absolute path of the AppHost entry point used by CLI discovery, covering project-based, file-based, and polyglot AppHosts.

`ApplicationName` remains the logical Dashboard application name; it is not a substitute for AppHost identity. AppHosts with the same display name must still be independently filterable.

Use existing platform-aware AppHost path normalization and comparison. Historical filtering must not require that the AppHost file still exists, build it, evaluate its configuration, or discover a replacement project. Moving an AppHost does not rewrite its existing history.

Existing metadata without an AppHost path remains discoverable without an `appHostPath` dictionary entry. Do not guess a path from the application name. Such runs appear in unfiltered results and remain selectable by ID, but do not match an AppHost-path filter. Standalone runs also omit the AppHost path. Readers import legacy root-level `AppHostPath`, `GitCommit`, and `GitIsDirty` into the dictionary; explicitly nested values take precedence.

### Run options and metadata

Add `DashboardOptions.Run` with `RunId` and `Metadata`, a `Dictionary<string, string>`. Bind these through the normal Dashboard options configuration:

```text
DASHBOARD__RUN__RUNID=incident-42
DASHBOARD__RUN__METADATA__appHostPath=C:\work\shop\AppHost.cs
DASHBOARD__RUN__METADATA__gitCommit=0123456789abcdef0123456789abcdef01234567
DASHBOARD__RUN__METADATA__gitIsDirty=true
DASHBOARD__RUN__METADATA__gitRepository=https://github.com/microsoft/aspire.git
DASHBOARD__RUN__METADATA__gitBranch=main
DASHBOARD__RUN__METADATA__customKey=custom value
```

The equivalent configuration paths are `Dashboard:Run:RunId` and `Dashboard:Run:Metadata:<key>`. CLI and Hosting pass all explicitly configured metadata entries to the Dashboard, preserving their initial values across detached launches and watch updates. The Dashboard run store reads the bound options rather than individual environment variables.

Metadata names and values retain the spelling supplied by configuration, including when written to `run.json`. Lookup of known keys is case-insensitive, matching configuration behavior; keys differing only by case are not distinct. No dictionary-key naming policy canonicalizes names. Persist the entries under the `metadata` object in `run.json` and expose them under `metadata` in CLI, HTTP, and MCP discovery JSON. Fixed persisted properties use camelCase; readers also accept existing PascalCase publications.

Metadata values are strings, not typed JSON values. Arbitrary explicitly supplied metadata is supported; do not automatically capture the process environment or put credentials in metadata. Run identity, timestamps, persistence schema version, and lifecycle flags remain dedicated fields.

### Initial code provenance

Persist optional Git provenance entries in the run's metadata dictionary so agents can identify the code associated with startup. Do not record Hosting, Dashboard, or CLI product versions. This is metadata only; it does not require a telemetry database schema change.

The `run.json` fragment uses camelCase for fixed properties while preserving dictionary-key casing:

```json
{
  "metadata": {
    "gitCommit": "0123456789abcdef0123456789abcdef01234567",
    "gitIsDirty": "true",
    "gitRepository": "https://github.com/microsoft/aspire.git",
    "gitBranch": "main"
  }
}
```

| Field | Meaning |
|-------|---------|
| `gitCommit` | Full HEAD commit ID from the repository containing the AppHost entry point, when available |
| `gitIsDirty` | Boolean string indicating staged, unstaged, or untracked non-ignored changes |
| `gitRepository` | Origin remote URL, when configured; URL user information, query strings, and fragments are removed from captured values |
| `gitBranch` | Current branch name, when HEAD is attached to a branch; empty or absent for detached HEAD |

Capture missing Git provenance entries during startup, resolving the repository from the AppHost entry-point path rather than the CLI's working directory. Support Git worktrees. Preserve configured entries, including empty values indicating unknown provenance. Detached launchers forward configured metadata without running Git; the child CLI captures missing entries. No separate capture marker is needed.

Start Git collection once the AppHost and launch options are validated. Overlap collection with stopping existing instances, SDK/certificate/bundle checks, builds, server preparation, and dependency installation. Await the result only when finalizing the AppHost launch environment, including on `--no-build` paths. Guest runtimes also complete pre-execution build/check commands before awaiting metadata. Preserve launch-profile overrides when merging the completed snapshot on the startup path, not from a background writer. Cancel and await collection on early failure or cancellation.

Provenance is a startup snapshot, not a guaranteed pre-build snapshot or an atomic view across all Git commands. Build and dependency preparation can modify the checkout while collection runs; the captured dirty flag may reflect those changes.

Provenance collection uses bounded, cancellable operations. The Git status check disables rename detection because only the dirty flag is needed; renamed files still count as changes. A missing repository, unavailable Git executable, unborn HEAD, or failed inspection leaves the affected entries absent or empty. Empty values can clear inherited launch configuration and mean unknown, never false. Report inspection failures through diagnostic logging without preventing an otherwise valid launch. Standalone runs have no AppHost Git provenance.

Capture only the `origin` remote URL, not a list of remotes; do not fall back to another remote when origin is absent. Preserve scp-style Git addresses such as `git@github.com:microsoft/aspire.git`. Do not persist credentials from captured URLs. A repository without commits can still have a branch name.

Do not capture environment variables, credentials, file contents, or working-tree patches. Git provenance is context, not an exact description of uncommitted code or of every dependency in a distributed application.

Write the provenance fields when publishing the run and preserve them during pinning and clean-shutdown metadata updates. Historical queries and temporary Dashboards read the stored values; they must not replace them with the current checkout. Legacy metadata without these fields remains valid and reports unknown provenance.

Provenance describes startup only, using the run's existing `StartedAtUtc` (`startedAtUtc` in catalog responses) as its timestamp rather than a separate provenance timestamp. A run can contain subsequent watch updates, rebuilds, and resource restarts that use different code without changing its ID. Do not overwrite the initial snapshot or claim it identifies every telemetry item in the run. Per-generation provenance is outside this proposal; agents needing revision-isolated comparisons should create separate runs.

### Data root

For an AppHost-managed Dashboard, a relative `Dashboard:Data:Directory` (or `ASPIRE_DASHBOARD_DATA_DIRECTORY` override) resolves from the AppHost directory, regardless of the process working directory.

Local discovery uses `ASPIRE_DASHBOARD_DATA_DIRECTORY` when set, otherwise the `dashboard` directory under `ASPIRE_HOME` (by default, `~/.aspire`). The same rule applies to `aspire runs` and historical diagnostic commands. A relative path resolves from the CLI working directory. There is no command-line option for the data root.

With `--run-id`, `--apphost` is an optional identity filter, not a request to launch or evaluate that AppHost. The local CLI matches the absolute path and its best-effort filesystem-resolved form, so an alias can match the canonical path and a deleted AppHost can still match its stored path. Without an explicit filter, historical selection searches the resolved data root and does not implicitly narrow to the current working directory or selected AppHost.

Only retained databases under `runs/` belong to the catalog, including when a Dashboard resumes one by ID. `None` and `Resume` without a run ID do not appear as retained executions. An active non-retained Dashboard can still report its current ID, but that ID is not a promise of later availability.

## CLI

### Launch output

Add a `Run ID` row to the existing startup summary for both foreground `aspire run` and detached launches through `aspire start` or `aspire run --detach`. Print the effective ID for both generated and requested IDs. Preserve it in non-interactive and extension-host summaries; it must not exist only in a transient progress display.

Example summary fragment:

```text
AppHost:  C:\work\shop\Shop.AppHost\Shop.AppHost.csproj
Run ID:   20261012T041314628Z
```

Add camel-case `runId` to the existing launch JSON object:

```json
{
  "appHostPid": 12345,
  "cliPid": 12340,
  "dashboardUrl": "https://localhost:17010/login?t=token",
  "logFile": "C:\\work\\shop\\Shop.AppHost\\.aspire\\logs\\apphost.log",
  "runId": "20261012T041314628Z"
}
```

Do not add foreground JSON support as part of this proposal; preserve the current restriction that `aspire run --format json` requires `--detach`.

If the Dashboard is disabled or unavailable, or an older host cannot report its ID, ordinary launches preserve existing behavior: display `Run ID: unavailable` and return `runId: null` in launch JSON. Do not fabricate an ID. This exception does not apply to an explicitly requested ID, which must fail without confirmation.

### `aspire ps`

Add `runId` to each running AppHost object in `aspire ps --format json`, without changing the array shape or existing fields:

```json
[
  {
    "appHostPath": "C:\\work\\shop\\Shop.AppHost\\Shop.AppHost.csproj",
    "appHostPid": 12345,
    "status": "running",
    "sdkVersion": "13.6.0",
    "cliPid": 12340,
    "dashboardUrl": "https://localhost:17010/login?t=token",
    "runId": "20261012T041314628Z"
  }
]
```

Apply the same additive field to default follow-mode records and the AppHost objects in `--output snapshot`; preserve the last known ID in a stopped delta. A changed effective ID is a meaningful update even if path and PID are unchanged. Use null for unavailable IDs in default output; the versioned snapshot protocol can omit an unavailable optional field. Its protocol version remains unchanged.

`ps` still lists running AppHosts, not retained runs. It never starts a temporary Dashboard just to enrich an ID. The table format need not change.

### `aspire runs`

```text
aspire runs [--apphost <path>] [--format <table|json>]
```

- Default to a table. JSON returns one array containing the same runs.
- Without `--apphost`, list runs across all AppHosts and standalone Dashboards in the resolved root, regardless of the current directory or selected AppHost.
- With `--apphost`, include only runs whose stored AppHost path matches the supplied absolute path or its best-effort filesystem-resolved form. Resolve relative paths against the command's working directory.
- Include published active runs and retained stopped runs, including pinned and incompatible runs. Unpublished partial startup directories are not runs.
- Sort by `startedAtUtc` descending, then ordinal `runId` for deterministic ties. Pinning does not change this ordering.
- Do not start an AppHost or Dashboard, open every database, prune history, or create a missing data root. Read run metadata directly through shared catalog logic.
- Refresh the catalog per invocation; do not reuse the Dashboard UI's startup-time discovery snapshot.

The table contains Run ID, Application, AppHost, Started (UTC), and Compatible. Render unavailable paths as `-`, and preserve the full run ID so it can be copied. End time and pin status remain available in JSON.

JSON example:

```json
[
  {
    "runId": "20261012T041314628Z",
    "applicationName": "Shop",
    "appHostPath": "C:\\work\\shop\\Shop.AppHost\\Shop.AppHost.csproj",
    "startedAtUtc": "2026-10-12T04:13:14.628Z",
    "endedAtUtc": "2026-10-12T04:18:02.100Z",
    "cleanShutdown": true,
    "isCompatible": true,
    "isPinned": false,
    "metadata": {
      "appHostPath": "C:\\work\\shop\\Shop.AppHost\\Shop.AppHost.csproj",
      "gitCommit": "0123456789abcdef0123456789abcdef01234567",
      "gitIsDirty": "true"
    }
  },
  {
    "runId": "incident-42-before",
    "applicationName": "Worker",
    "startedAtUtc": "2026-10-12T03:00:00.000Z",
    "endedAtUtc": null,
    "cleanShutdown": false,
    "isCompatible": true,
    "isPinned": true,
    "metadata": {
      "appHostPath": "C:\\work\\worker\\Worker.AppHost\\apphost.cs"
    }
  }
]
```

All dedicated fields are present; unavailable end times are null and metadata without entries is `{}`. `cleanShutdown: false` and a missing end time can mean an active run or an unclean stop, not necessarily an application failure. `isCompatible` compares the recorded database schema with the querying Dashboard version; it does not guarantee that the database still exists or can be opened.

Expose the stored name/value entries under `metadata` on each catalog object in CLI JSON, HTTP list/detail responses, and MCP `list_runs` results, without changing dictionary-key casing. The table uses the `appHostPath` metadata entry and remains unchanged.

No matching runs or a nonexistent root is success: an empty table with a no-runs message, or `[]` in JSON. Permission failures or invalid published metadata produce an explicit diagnostic and nonzero exit, not a success-shaped empty or partial catalog. A run disappearing during enumeration is an expected race and is omitted.

### Historical diagnostics

Add optional `--run-id <id>` to:

- `aspire logs`
- `aspire otel logs`
- `aspire otel traces`
- `aspire otel spans`

Preserve existing filters and output shapes. Without `--run-id`, preserve live command behavior, including live backchannel console logs and streaming. With it, resolve one run first and apply all resource, trace, search, severity, and limit filters within that run.

Historical queries are finite snapshots. Reject `--follow` with `--run-id`, even when the supplied ID happens to be the active run. Active-run snapshots may reflect ongoing ingestion; a stopped historical database is read-only.

The `aspire otel` commands support their existing `--dashboard-url` and authentication flow for direct Dashboard queries. An explicit URL selects that server's catalog and must not fall back to a local root. It is mutually exclusive with `--apphost`. Do not add `--dashboard-url` or `--api-key` to `aspire logs`; it resolves local history and obtains credentials automatically.

With a run ID, an unknown resource or trace is distinct from an unknown run. A successful empty telemetry result is valid, but is not proof that a workload ran successfully.

## HTTP API

Use the existing `/api/telemetry` route group, API enablement, and authentication policy. Do not introduce unauthenticated metadata endpoints.

### Discovery

Add:

```http
GET /api/telemetry/runs
GET /api/telemetry/runs?appHostPath=C%3A%5Cwork%5Cshop%5CShop.AppHost%5CShop.AppHost.csproj
GET /api/telemetry/runs/{runId}
```

The list returns the same JSON array and ordering as `aspire runs`, scoped to the server's configured data root. Filtering is optional and requires an absolute AppHost path; the server must not resolve a client's relative path against its own working directory. The detail endpoint returns one catalog object or a run-specific 404. Both include incompatible metadata without opening the database.

Discovery works in an AppHost Dashboard, a standalone Dashboard, or the temporary history reader. It is independent of the browser's selected run and the server's current persistence mode. No HTTP parameter can select an arbitrary filesystem data root.

API credentials authorize access to retained runs across the configured root, not just the serving AppHost's application. This is an intentional expansion of API visibility: document it alongside API security guidance and test it explicitly. Deployments needing isolation must use separate data roots or disable the API.

### Run selection

Add optional `runId` to all telemetry read endpoints:

| Endpoint | Selected data |
|----------|---------------|
| `/api/telemetry/resources` | Telemetry resource identities from the selected run |
| `/api/telemetry/logs` | Structured logs |
| `/api/telemetry/traces` | Traces |
| `/api/telemetry/traces/{traceId}` | One trace's spans |
| `/api/telemetry/spans` | Spans |
| `/api/telemetry/console-logs` (new) | Captured console-log snapshot |

An omitted ID retains existing current-run behavior on ordinary Dashboards. A supplied ID selects only that run. Resolve the run and acquire its repository lease before resolving resource names or trace IDs. Run selection is request-scoped; it must not mutate a global service or the UI's selected data source. Concurrent queries for different runs cannot affect one another or live ingestion.

Reuse the current repositories for the serving Dashboard's active run. These request leases borrow the pool-owned repositories; releasing a request lease must not dispose them or end live subscriptions. Open stopped databases read-only using the existing data-source pool and run leases. Hold the lease through response serialization and release it on success, error, cancellation, and client disconnect. A database still owned by a different writer cannot be opened as stopped history.

A Dashboard whose current run is in the `runs` directory holds that run ID under a lock, so a matching ID selects its current run. A `None` Dashboard (including the CLI's temporary reader) and a `Resume` Dashboard without a requested run ID name their run after its start time without reserving that ID. After a clock change, that ID can equal a retained run's ID, so these Dashboards look up retained runs first and select their current run only when no retained run matches.

The new console-log endpoint accepts `runId`, repeated `resource`, `search`, and `limit` parameters, returning the existing CLI snapshot shape `{ "logs": [...] }` with `resourceName`, optional `timestamp`, `content`, and `isError` fields. Hidden-resource filtering remains the default, with explicit `includeHidden=true` matching CLI behavior. Query captured logs only; this endpoint does not trigger capture. It does not support streaming.

Apply console-log filters and limits in the repository. A tail across resources selects the newest matching captured lines globally, then returns them chronologically with deterministic ties. Do not concatenate per-resource tails or materialize the entire history to return a small limit. Preserve original timestamp precision; use stored capture order to order untimestamped lines and break timestamp ties.

### Errors and compatibility

Return Problem Details with a stable `code` extension. Preserve these codes through CLI and MCP errors rather than translating every 404 into run-not-found.

| HTTP status | Code | Meaning |
|-------------|------|---------|
| 400 | `invalid_run_id` | Invalid ID |
| 400 | `historical_streaming_not_supported` | Run ID combined with streaming |
| 401 | Existing authentication behavior | Missing or invalid credentials |
| 404 | `run_not_found` | Run absent, pruned, or outside the selected root |
| 404 | `resource_not_found` | Run exists but requested resource does not |
| 404 | `trace_not_found` | Run exists but requested trace does not |
| 409 | `run_in_use` | Another process owns the database and cannot serve this request |
| 409 | `run_schema_incompatible` | Retained schema cannot be read by this Dashboard |
| 500 | `run_catalog_failed` | Catalog or run-detail metadata cannot be read or is malformed |
| 500 | `run_read_failed` | Selected run metadata or telemetry cannot be read |

Filesystem, database, and malformed published metadata failures return structured Problem Details with diagnostic logging. Never create or migrate a historical database to satisfy a read.

Clients use the new discovery/detail contract as a support check. Missing discovery endpoints and HTML fallback responses cannot be accepted as historical support. Ordinary live queries continue to work with older versions.

## Temporary Dashboard lifecycle

For local run-scoped telemetry, the CLI first resolves the retained run and root. Prefer a Dashboard on that root whose reported active run ID matches the requested run. Compare data roots after resolving symbolic links and filesystem casing, so aliases such as macOS `/tmp` and `/private/tmp`, a symlinked home directory, or a Windows junction identify the same root. Same-root Dashboards share a catalog, but only the owner can read an active run. If no matching Dashboard is reachable, try other Dashboards on that root, which can serve stopped runs. Wait up to five seconds for each AppHost to return its Dashboard information, then skip unresponsive AppHosts. If no suitable Dashboard is found, start a temporary Dashboard; do not start the AppHost.

Dashboard UI links in run-scoped output, such as `dashboardUrl` on log entries and traces, always open the Dashboard's current run, because the UI has no URL parameter that selects a retained run. Emit them only when the serving Dashboard owns the requested run. Omit them when another same-root Dashboard or a temporary Dashboard serves the query. An explicit `--dashboard-url` keeps its links because the user chose that Dashboard.

Share bundle acquisition, binary selection, process launching, authentication setup, and layout leases with `aspire dashboard run`, rather than maintaining a second launcher. The automatic invocation differs from the user-facing foreground command:

1. Start an owned background standalone Dashboard process using the resolved root and `None` persistence. There is no special Dashboard history-reader mode; the CLI supplies the Dashboard configuration.
2. Bind only to loopback on an OS-assigned port. Use a fresh API key and browser token supplied via environment, not process arguments. Do not launch a browser. Before applying explicit reader and bundle settings, filter inherited configuration that could change the reader's data, authentication, listeners, or diagnostics. ASP.NET Core also reads `ASPNETCORE_` and `DOTNET_` prefixed variables as configuration with the prefix removed, so remove one such prefix before matching. Filter names that start case-insensitively with `ASPIRE_`, `DASHBOARD_`, `DOTNET_DASHBOARD_`, `LOGGING_`, `Dashboard:`, `Logging:`, `Kestrel__`, `Kestrel:`, or `OTEL_`, and the `AllowedHosts`, `URLS`, `HTTP_PORTS`, and `HTTPS_PORTS` settings. Matching ignores case, because Unix environment names are case-sensitive while configuration keys are not: an inherited `aspnetcore_urls` would otherwise compete with the reader's explicit `ASPNETCORE_URLS`. Keep the Dashboard telemetry opt-out settings so the reader honors them. Preserve other variables, including runtime and OS settings such as `DOTNET_ROOT`. Rely on Dashboard defaults for non-persistence, authentication modes, API availability, and disabled AppHost/OTLP endpoints.
3. Discover the assigned frontend URL from the child process's standard stdout log (`Now listening on: http://127.0.0.1:<port>`), without writing an endpoint file or creating a coordination directory. With inherited logging configuration removed, use the Dashboard's default plain-text console logging for startup discovery. Then verify authenticated API readiness and run-history support with a bounded startup timeout; the announcement alone does not establish API readiness.
4. Query the requested run through the same HTTP endpoints and output conversion as a running Dashboard.
5. On completion, cancellation, startup failure, query failure, or broken output pipe, stop and await the owned process and release its layout and repository leases.

The temporary Dashboard uses the ordinary authenticated browser UI and a disposable current database outside the retained data root. It does not publish a new retained run, prune or pin retained runs, initialize or migrate retained schemas, or modify historical telemetry. Requests without a run ID retain ordinary current-run behavior; the CLI supplies the requested ID for historical queries.

The temporary process belongs to the CLI command invocation and is stopped when that invocation finishes. Reusing a user's Dashboard never gives the CLI ownership of that process.

Ensure abnormal CLI termination cannot leave an indefinite reader process. Use the shared CLI launcher's `OwnedTree` supervision rather than a Dashboard-specific parent watchdog. Cleanup uses a separate bounded budget after query cancellation; never terminate processes by name.

Keep temporary launch output, progress, URLs, and credentials out of JSON stdout. Report failures explicitly. An API-disabled server, authentication failure, incompatible schema, or explicit remote URL must not trigger a silent local fallback that bypasses the selected server's policy.

Direct HTTP clients need a running server. They can use an explicitly started standalone Dashboard against the appropriate root; the CLI provides the automatic lifecycle described above.

## Agent access

Agents use `aspire runs` and the diagnostic CLI commands to discover and query retained runs. MCP tools remain live-only: do not add `list_runs`, `runId`, per-invocation historical `appHostPath` filters, or a data-root parameter. Preserve their existing schemas, formatting, resource exclusions, and AppHost selection behavior. Dashboard-only MCP mode continues to expose only its existing structured-log and trace tools.

Example agent workflow:

```powershell
$launch = aspire start --apphost .\Shop.AppHost\Shop.AppHost.csproj --format json | ConvertFrom-Json
$runId = $launch.runId
# Exercise the application, then stop it with the existing lifecycle commands.
aspire runs --apphost .\Shop.AppHost\Shop.AppHost.csproj --format json
aspire otel traces --run-id $runId --has-error --format json
aspire otel logs --run-id $runId --severity Error --format json
aspire logs apiservice --run-id $runId --tail 100 --format json
```

The diagnostic commands still work after the AppHost and Dashboard stop. An agent can also start a second run, record its different ID, and apply the same filters to both. Every historical query must carry the intended run ID; trace correlation also stays within that run.

## Retention and capture limitations

Retain existing per-application pruning, pinning, telemetry limits, and schema compatibility rules. A run ID is a handle while data is retained, not a durable archive.

Console-log capture remains unchanged: logs are persisted only when their stream is viewed or exported. Without `--head` or `--tail`, `aspire logs --run-id` returns all matching retained console lines. Direct HTTP requests that omit `limit` still return at most the newest 200 matching lines. Neither can reconstruct lines never captured. Document this limitation in CLI help; missing console output is not evidence that nothing was logged.

Console-log search uses the same rules for live and retained snapshots: every case-insensitive fragment must match the raw text, ANSI-stripped text, or resource label on the same line. Quoted phrases stay together. Search is applied before `--head` or `--tail` (or the HTTP `limit`).

After an unclean shutdown, the end time can remain null. Listing metadata does not prove that the run is still active or that all telemetry was flushed. Discovery and query can race with retention; report a run-specific error if it disappears before its read lease is acquired.

## Implementation boundaries and acceptance criteria

Implementation should share catalog, path comparison, ID validation, and root resolution across CLI discovery and Dashboard APIs. Keep CLI historical selection out of UI circuit state. Extend backchannel metadata additively so older consumers remain compatible.

On implementation, update the existing persistence, HTTP API, and CLI output specifications alongside help text. MCP schemas remain unchanged.

Focused tests must verify:

- Generated and requested IDs appear consistently in foreground, detached, non-interactive, extension-host, and JSON launch output.
- `ps` JSON snapshots, default follow deltas, and versioned snapshot streams report the effective ID without launching a Dashboard.
- Requested-ID confirmation fails correctly with older hosts, failed Dashboards, duplicate races, and non-`Run` persistence; owned failed launches are cleaned up.
- Both launch commands leave duplicate detection to authoritative reservation by Hosting before any resource starts. A rejected reservation fails AppHost startup with CLI exit code `24` and leaves no application workloads or owned launch processes running. A standalone Dashboard reports a duplicate with exit code `103`.
- Duplicate requested IDs consistently return `run_id_already_exists` and the dedicated exit code, with the requested ID, data root, and recovery guidance on stderr, no successful launch output, and no changes to the existing run.
- ID validation, invariant formatting, cross-application uniqueness, case-only duplicates, and reservation work on Windows, Linux, and macOS.
- Unfiltered run discovery spans AppHosts; explicit filtering distinguishes same-name applications and supports deleted entry-point files. Legacy and standalone null paths remain visible only without a path filter.
- Run options bind run identity and string metadata through normal configuration. Environment-variable metadata key casing is preserved in persisted JSON and discovery responses. Legacy flat provenance remains readable, and AppHost filtering looks up the metadata key case-insensitively.
- Initial Git provenance is persisted under `metadata` in `run.json` and returned consistently through CLI and HTTP catalogs. Product versions are not recorded. Detached launches preserve the original snapshot; missing Git, unborn HEAD, dirty worktrees, and inspection failures produce correct unknown values and diagnostics without failing launch.
- Pinning, shutdown, watch updates, and temporary historical readers preserve the initial provenance. Queries after checkout changes return the original values, and legacy runs report unknown provenance without a database migration.
- Table and JSON results contain the same runs, deterministic ordering, pinned and incompatible entries, and correct empty/error behavior.
- Existing historical telemetry can be queried with no AppHost or Dashboard running. Temporary queries create no catalog entry, change no retained data or retention state, and leave no owned processes or locks.
- Temporary startup, authentication, cancellation, concurrent CLI queries, query errors, and broken output pipes release ownership reliably.
- Concurrent requests select different databases safely; retention cannot delete a leased database; another writer produces an explicit busy result.
- Unknown runs, resources, traces, incompatible schemas, API disablement, and old servers produce distinct errors without current-run fallback.
- Ordinary live query and streaming behavior is preserved.
- Cross-resource console tails honor the exact limit and deterministic global order without loading all captured logs.
- Console snapshots with captured data and empty SQL results work in the production Native AOT Dashboard, not only the dynamic-code-enabled test host.
- Lazy console capture is preserved and clearly surfaced. Existing live MCP tool schemas, resource exclusions, selection, and dashboard-only behavior remain unchanged.
