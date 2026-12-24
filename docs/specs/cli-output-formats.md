# Aspire CLI output formats

This document is the source of truth for machine-readable Aspire CLI output formats used by tools that integrate with Aspire through the CLI. It is not a full command reference; use `aspire --help` and command-specific help for complete option lists.

## Conventions

Commands that support `--format json` emit JSON intended for tooling. Snapshot commands emit one JSON document after the command has finished collecting data. Streaming commands emit newline-delimited JSON (NDJSON), where each line is a complete JSON document that can be parsed independently.

Streaming output should be the streamed form of the command's JSON content rather than a separate lifecycle protocol. Unless a command documents a different shape, each NDJSON line is an item or batch of items that would otherwise appear in the non-streaming JSON output. Completion is represented by the process exiting and the stream reaching end-of-file, not by a synthetic `complete` event.

Most JSON output uses camel-case property names. Properties whose values are not available can be omitted or written as `null`, depending on the command-specific serializer.

## Pipeline steps

`aspire do --list-steps --format json` starts the selected AppHost in inspection mode and returns pipeline steps registered while building the application model. Inspection does not run `BeforeStart` callbacks, raise publish events, or execute pipeline steps. The AppHost still starts its registered hosted services so the CLI backchannel can connect. Steps added dynamically by `BeforeStart` are not included. Supplying a step name filters the result to that step and its transitive dependencies.

```json
[
  {
    "name": "deploy-api",
    "description": "Deploy the API",
    "dependsOn": [
      "publish-api"
    ],
    "tags": [
      "deploy-compute"
    ],
    "resourceName": "api"
  }
]
```

| Field | Description |
| ----- | ----------- |
| `name` | Unique pipeline step name. |
| `description` | Optional description of the step. |
| `dependsOn` | Names of direct dependencies. |
| `tags` | Tags associated with the step. |
| `resourceName` | Name of the associated resource, when applicable. |

## AppHost discovery and lifecycle

### `aspire ls`

`aspire ls` lists candidate AppHost project files in the current workspace.

```bash
aspire ls [--all] [--format json] [--stream]
```

By default, the command outputs a human-readable table. Use `--format json` for a stable JSON snapshot after discovery completes:

```json
[
  {
    "path": "/path/to/MyApp.AppHost/MyApp.AppHost.csproj",
    "language": "C#",
    "status": "buildable"
  },
  {
    "path": "/path/to/ts-app/apphost.ts",
    "language": "TypeScript",
    "status": "possibly-unbuildable"
  }
]
```

Use `--format json --stream` to receive discovery results as NDJSON, with one complete AppHost candidate object per line. `--stream` is valid only with `--format json`.

```json
{"path":"/path/to/MyApp.AppHost/MyApp.AppHost.csproj","language":"C#","status":"buildable"}
{"path":"/path/to/ts-app/apphost.ts","language":"TypeScript","status":"possibly-unbuildable"}
```

Stream output is emitted in arrival order from parallel discovery; lines are not sorted. The non-streaming `--format json` snapshot above is sorted by `path`. If you need a deterministic order for streamed output, pipe through your own sort step (for example `jq -s 'sort_by(.path)'`).

If discovery finds no AppHost candidates, the stream emits no lines. The stream does not emit `started`, `complete`, or `canceled` control records; use the command's exit code and end-of-file to detect stream completion.

#### AppHost candidate fields

| Field | Applies to | Description |
| ----- | ---------- | ----------- |
| `path` | All candidates | Full path to the candidate AppHost project file. |
| `language` | All candidates | Detected AppHost language, such as `C#` or `TypeScript`. |
| `status` | All candidates | Candidate validation status, such as `buildable` or `possibly-unbuildable`. |

### `aspire start` and `aspire run --detach`

`aspire start --format json` and `aspire run --detach --format json` emit the same launch result shape:

```json
{
  "appHostPath": "/path/to/MyApp.AppHost/MyApp.AppHost.csproj",
  "appHostPid": 12345,
  "cliPid": 12340,
  "dashboardUrl": "https://localhost:17010/login?t=token",
  "logFile": "/path/to/MyApp.AppHost/.aspire/logs/apphost.log"
}
```

| Field | Description |
| ----- | ----------- |
| `appHostPath` | Full path to the AppHost project file. |
| `appHostPid` | Process ID for the launched AppHost process. |
| `cliPid` | Process ID for the CLI child process that owns the detached AppHost run. |
| `dashboardUrl` | Dashboard URL with login token, when available. |
| `logFile` | Path to the detached AppHost log file. |

## Runtime state

### `aspire ps`

`--output <default|snapshot>` selects the output mode; `--format` selects the
encoding. Omitting `--output` is equivalent to `--output default` and preserves
the existing table, JSON array, and follow-mode delta output described below.
`--output snapshot` requires `--follow --format json` and selects the
[full snapshot stream](#snapshot-output) for monitoring tools.

`aspire ps --format json` lists running AppHosts:

```json
[
  {
    "appHostPath": "/path/to/MyApp.AppHost/MyApp.AppHost.csproj",
    "appHostPid": 12345,
    "status": "running",
    "sdkVersion": "13.0.0",
    "cliPid": 12340,
    "dashboardUrl": "https://localhost:17010/login?t=token"
  }
]
```

`aspire ps` returns only AppHost-level information. Use [`aspire describe`](#aspire-describe) to inspect or stream the resources that belong to an AppHost.

`aspire ps --follow --format json` streams newline-delimited AppHost objects. New or changed AppHosts are emitted with `"status": "running"`. When an AppHost stops, it is emitted one last time with `"status": "stopped"` so consumers can remove it from their state:

```json
{"appHostPath":"/path/to/MyApp.AppHost/MyApp.AppHost.csproj","appHostPid":12345,"status":"running"}
{"appHostPath":"/path/to/MyApp.AppHost/MyApp.AppHost.csproj","appHostPid":12345,"status":"stopped"}
```

Unchanged backchannel-connection notifications do not refetch AppHost metadata or
dashboard URLs. A genuinely changed connection set is enriched again, including
a replacement connection for the same AppHost path and PID. Identical serialized
AppHost records are still omitted from the default follow stream.

#### Snapshot output

`--output snapshot` is a public, opt-in stream for tools that need complete
AppHost lists, process identities, aggregate resource health, and liveness
notifications. The native tray companion is one consumer; the mode is not
tray-specific. It does not change the default output formats.

```bash
aspire ps --output snapshot --follow --format json --non-interactive --nologo
```

Messages retain an in-band `version` field (currently `1`); no command-line
protocol version is needed. Consumers should reject unsupported versions and
ignore additional fields in supported versions. The shared DTOs,
source-generated JSON context, and limits are defined in
`src/Shared/TrayCliProtocol.cs`.

Only protocol messages appear on stdout, as compact newline-delimited JSON.
Diagnostics go to stderr; progress, banners, and update notifications do not
appear on stdout. Unknown output modes and invalid arguments exit nonzero.
Help and parser failures, and invalid `ps` invocations, may produce no protocol
message. Consumers must reject missing or malformed responses rather than parse
diagnostic text.

##### Discovery stream

`ps` requires both `--follow` and `--format json`. Discovery is read-only: it
does not collect orphaned AppHosts, prune sockets, or create discovery directories.
The first message is a complete snapshot **after initial discovery finishes**,
including an empty list when there are no AppHosts:

```json
{"version":1,"type":"snapshot","appHosts":[]}
{"version":1,"type":"snapshot","appHosts":[{"appHostPath":"/absolute/path/apphost.cs","appHostPid":12345,"processStartTimeUnixMilliseconds":1789250000000,"dashboardUrl":"http://localhost:18888/login?t=token","health":"healthy"}]}
{"version":1,"type":"heartbeat"}
{"version":1,"type":"snapshot","appHosts":[]}
```

Each snapshot replaces the previous list; removal is represented by absence, not
a `stopped` delta. Lists are ordered by ordinal path, PID, start time, then dashboard
URL. Identical snapshots are suppressed. Discovery polls once per second, and a
capacity-one, latest-wins queue coalesces changes when the consumer is slow.
The initial snapshot is never coalesced away. Heartbeats are emitted every ten
seconds after the first snapshot and do not modify the consumer's state.

`processStartTimeUnixMilliseconds` is the stable process lifetime read from the
operating system using `ProcessStartTimeHelper`. It is omitted when unavailable;
such a row can be displayed and its dashboard opened, but it must not enable Stop.
`dashboardUrl` is optional. Lookups run with at most eight concurrent RPCs, a
two-second deadline per lookup, and a five-second enrichment budget per snapshot.
Timed-out, failed, or not-yet-started lookups leave the URL unavailable without
removing the AppHost or failing discovery. Cancellation stops outstanding waits;
it does not disconnect or stop AppHosts. An RPC that has not acknowledged cancellation
retains its concurrency slot across snapshots, and is not retried while outstanding.
Paths and PIDs identify AppHosts, not launcher CLI
processes. Dashboard URLs may contain login tokens and should not be logged.

`health` is an additive, optional field in protocol version 1. Known values are
`healthy`, `warning`, and `unhealthy`. Missing or unrecognized values mean **unknown**,
not healthy, so older producers remain compatible. Health does not change the
AppHost's process identity.

The CLI maintains one resource snapshot subscription per discovered AppHost
lifetime, using the existing backchannel snapshot watcher and its version
reconciliation. Resource transitions publish complete snapshots without waiting
for discovery changes. They use the same latest-wins output queue, and do not
initiate dashboard URL lookups or poll individual AppHosts for resource health.

The aggregate uses visible resources, excluding both the hidden flag and legacy
`Hidden` state. Successfully completed jobs and resources without a lifetime
(no state or `Active`, with no health reports) are neutral. Failed starts, unhealthy
runtimes, nonzero terminal exit codes, error state styles, and failed health checks
produce `unhealthy`. Waiting, starting, building, stopping, not-started resources,
missing parameter values, degraded health, and pending initial checks produce
`warning`. A failed check takes precedence over another pending check. Running
resources with healthy checks, or no registered checks as in the dashboard, are
healthy; all applicable resources must be healthy for the aggregate to be healthy.
An empty or entirely non-applicable resource set is unknown.

Health is unknown until the initial resource load completes, and becomes unknown
again if the resource stream ends or fails. Resource-stream failures are logged
without removing a still-discovered AppHost or failing discovery. Removed or
replaced AppHosts cancel their subscriptions; a new connection never inherits
the previous lifetime's health.

A discovery failure is not an empty snapshot. It emits a terminal error and exits
nonzero. Exceeding 1,000 AppHosts or 1,048,576 UTF-16 characters per serialized
message also emits a terminal error rather than truncating the list:

```json
{"version":1,"type":"error","errorCode":"discovery_failed"}
{"version":1,"type":"error","errorCode":"limit_exceeded"}
```

The producer cancels and observes its watcher when stdout closes or cancellation
is requested. Heartbeat writes detect a disconnected consumer even if the AppHost
list has not changed. Consumer disconnect is normal completion (exit code 0), not
a discovery error; it does not emit an error message or the failure-log notice.
An already-detected discovery or limit failure still exits nonzero if writing its
terminal error encounters a closed pipe.
End-of-file ends the stream; there is no `complete` message. If monitoring must
continue, restart discovery and replace state with the next initial snapshot.
Treat a stream without an initial snapshot as unavailable, not as an empty list.

### Experimental exact stop response

The native tray's lifetime-guarded stop mode remains a separate experimental,
hidden protocol. `--output` is a `ps` option, not a `stop` option.

```bash
aspire stop --protocol-version 1 --format json --apphost /absolute/path/apphost.cs --pid 12345 --started-at 1789250000000 --non-interactive --nologo
```

The protocol requires `--apphost` with an absolute file path, a positive AppHost
`--pid`, and a positive `--started-at` Unix-millisecond value copied from the
selected snapshot. `--all` and `--force` are forbidden. Directories are not
searched; the full path and PID must match exactly (case-insensitive paths only
on Windows).

Supplying `--started-at` without `--protocol-version 1 --format json` is rejected
before discovery or any stop RPC. A lifetime-guarded request never falls back to
legacy PID-only stopping when the version or format is missing or unsupported.

After selecting one live connection, the CLI re-reads the process's stable
lifetime and requires exact equality with `--started-at` before sending any RPC.
It retains that original connection through shutdown: no re-selection, process
tree escalation, launcher termination, sibling batching, or persistent cleanup.
Success is reported only after the connection-bound stop request succeeds and
exit of that lifetime is verified within the existing ten-second shutdown budget.

Exactly one result is emitted for an executed stop request, with `exitCode` equal
to the process exit code:

```json
{"version":1,"outcome":"stopped","exitCode":0}
```

| Outcome | Meaning |
| ------- | ------- |
| `stopped` | The selected AppHost lifetime exited successfully. |
| `not_found` | No live connection matches the requested full path and PID. |
| `ambiguous` | More than one connection matches; nothing is stopped. |
| `identity_mismatch` | The PID belongs to a different process lifetime; no RPC is sent. |
| `identity_unavailable` | The stable lifetime cannot be read; no RPC is sent. |
| `stop_failed` | Discovery, RPC, or shutdown verification failed, or the request was cancelled. |
| `invalid_request` | Required arguments are missing/invalid, incompatible flags were supplied, or the version is unsupported. |

Every outcome other than `stopped` has a nonzero exit code. Without
`--protocol-version`, existing `stop --pid` behavior is unchanged.

### `aspire describe`

For scripts that query a running AppHost, use `--apphost <path>` to select it explicitly.
If selection is required and the CLI cannot show a picker, `describe` exits with code 21 (`MissingRequiredArgument`)
and writes guidance to stderr instead of emitting a JSON snapshot.
If the connection drops before a one-shot snapshot is ready, `describe` exits with code 1 and writes
a diagnostic to stderr instead of emitting a partial snapshot.

The standard table's **Type** column shows the resource's type display name, such as
`Redis` or `PostgreSQL Server`. Integrations supply defaults from their resource classes;
`.WithResourceTypeDisplayName("ASP.NET Core")` overrides the label for an individual resource.
Resources without a specific label, and older AppHosts that do not supply this metadata,
fall back to the technical resource type. This is presentation metadata only: it does not
change resource identity, service discovery, or OpenTelemetry's `service.name`.

For `Finished` and `Exited` resources with a known exit code, the snapshot table's
**State** cell includes the code, for example `Finished (exit code: -532462766)`.
Nonzero exits are highlighted red; zero exits remain neutral. When no exit code
is available, the cell shows only the state. This presentation applies only to
the table without `--follow`; JSON and NDJSON retain the separate `state` and
numeric `exitCode` fields.

Without `--follow`, when the dashboard reports no telemetry from a `Running` resource
whose AppHost configured OTLP export for it, the table is followed by a note naming those
resources and explaining that the `OTEL_*` settings only take effect when the app registers
an OpenTelemetry SDK. JSON snapshot output carries the same information in `telemetryReceived`.

`aspire resources` is an alias for `aspire describe`. Use `--format mermaid` to export a resource graph snapshot directly to stdout:

```bash
aspire resources --format mermaid >> file.txt
aspire describe --format mermaid > resources.mmd
```

The output is an unfenced `flowchart LR` diagram with deterministic node identifiers, escaped resource labels, and directed relationships. Hidden resources are excluded unless `--include-hidden` is supplied or a specific resource is requested. Parameters, endpoints, configuration values, and resource state are not exported. References outside the selected resource set and self-references are omitted. Replicas appear as separate nodes.

Progress and informational messages go to stderr, so redirection captures only Mermaid source. When no AppHost is running, the command preserves the existing successful empty-result behavior and writes no diagram. `--follow` is not supported with Mermaid output; each invocation captures one snapshot. Appending multiple invocations with `>>` produces multiple diagrams, not a merged diagram.

`aspire describe --format json` emits a snapshot wrapper with one or more resources:

```json
{
  "resources": [
    {
      "name": "api",
      "displayName": "api",
      "resourceType": "Project",
      "resourceTypeDisplayName": "ASP.NET Core",
      "state": "Running",
      "stateStyle": "success",
      "healthStatus": "Healthy",
      "source": "/path/to/Api/Api.csproj",
      "dashboardUrl": "https://localhost:17010/resources/api",
      "urls": [
        {
          "name": "https",
          "displayName": "HTTPS",
          "url": "https://localhost:5001"
        }
      ],
      "environment": {
        "ASPNETCORE_ENVIRONMENT": "Development"
      },
      "properties": {
        "project.path": "/path/to/Api/Api.csproj"
      }
    }
  ]
}
```

`aspire describe --format json --follow` emits NDJSON. Each line is a resource object, not the snapshot wrapper:

```json
{"name":"api","displayName":"api","resourceType":"Project","resourceTypeDisplayName":"ASP.NET Core","state":"Starting","stateStyle":"info"}
{"name":"api","displayName":"api","resourceType":"Project","resourceTypeDisplayName":"ASP.NET Core","state":"Running","stateStyle":"success","healthStatus":"Healthy"}
```

#### Resource fields

`aspire describe` and `aspire describe --follow` share the resource object shape:

| Field | Description |
| ----- | ----------- |
| `name` | Stable resource name. |
| `displayName` | User-facing resource name. |
| `resourceType` | Resource type, such as `Project`, `Container`, or `Executable`. |
| `resourceTypeDisplayName` | Human-readable type label, such as `Redis` or `PostgreSQL Server`. Falls back to `resourceType` when no label is supplied. Not a stable discriminator for behavior. |
| `uid` | Resource unique ID, when available. |
| `state` | Current resource state. |
| `stateStyle` | UI style hint for the state. |
| `creationTimestamp` | Resource creation time, when available. |
| `startTimestamp` | Resource start time, when available. |
| `stopTimestamp` | Resource stop time, when available. |
| `source` | Source path, image, or executable, depending on resource type. |
| `exitCode` | Process exit code, when the resource has exited. |
| `healthStatus` | Current health status, when available. |
| `dashboardUrl` | Dashboard URL for the resource, when available. |
| `telemetryReceived` | Whether the dashboard has received any telemetry from the resource. Present only in snapshot output (not `--follow`), when the AppHost configured OTLP export for the resource (the AppHost set `OTEL_EXPORTER_OTLP_ENDPOINT` on it; an inherited or image-defined value doesn't count) and the dashboard telemetry API could be read. `false` usually means the app doesn't register an OpenTelemetry SDK, or hasn't done any work yet. |
| `relationships` | Related resources as `{ "type": "...", "resourceName": "..." }`. |
| `urls` | Endpoint objects with `name`, `displayName`, `url`, and `isInternal`. |
| `volumes` | Volume objects with `source`, `target`, `mountType`, and `isReadOnly`. |
| `properties` | Resource properties keyed by property name. Common debug-related keys include `project.path`, `project.launchProfile`, `project.launchCommand`, `project.configuration`, `project.targetFramework`, `project.targetPath`, `project.useAppHost`, and `resource.launchConfigurationType`. For current AppHosts, `project.launchCommand` is `run`, `watch`, `ide`, `direct`, or `null` when a .NET project launch command cannot be classified. |
| `environment` | Environment variables keyed by variable name. |
| `healthReports` | Health report objects keyed by report name. |
| `commands` | Resource command metadata keyed by command name. |
| `connect` | The command that reaches the resource with its own client, when its integration declares one. See [Connect commands](#connect-commands). |

#### Connect commands

Hosting integrations can declare how to reach their resource with the vendor's own client, for example `psql` or `redis-cli`. The resolved declaration appears as `connect` in `aspire describe --format json` and in the MCP `list_resources` output:

```json
"connect": {
  "command": "docker exec -i 3f9c2a6b1d4e sh -c '[ -n \"$REDIS_PASSWORD\" ] && export REDISCLI_AUTH=\"$REDIS_PASSWORD\"; exec redis-cli -h 127.0.0.1 -p 6379 \"$@\"' sh",
  "runs": "container",
  "tool": "redis-cli",
  "append": "<command>, for example INFO"
}
```

| Field | Description |
| ----- | ----------- |
| `command` | The command, ending where the client's own arguments go. Run it with those arguments appended. |
| `runs` | `container` when the client runs inside the resource's container, or `host` when it runs on the host (for example because the image has no client). |
| `tool` | The client the command runs. For `host` commands, the client must be installed on the host. |
| `append` | What to append to the command, when the integration describes it. |
| `note` | Additional guidance, when the integration provides it. |

For `container`, the command uses the container runtime orchestration selected (`docker`, `podman`, or `wslc`) and the ID of the running container, and wraps the integration's script in `sh -c '<script> "$@"' sh` so that appended arguments reach the client. The command runs `exec -i` without a TTY, so input piped to it, such as a SQL script, reaches the client. Credentials are read from the container's own environment variables, so only variable names are shown. The container ID changes when the container restarts, so use the `connect` from the latest output rather than a saved command. For `host`, the command uses the resource's published endpoint. Commands are POSIX `sh` command lines that rely on POSIX quoting (and, for some `host` commands, `env`), so they are not directly runnable from `cmd.exe` or PowerShell; on Windows, run them from a POSIX shell such as Git Bash or WSL.

A command can reference only literal text and the resource's own endpoint values, never parameters or connection strings, and is refreshed whenever the resource publishes an update. Treat `command`, `append`, and `note` as public: integrations must not put secret values in literal text, and `connect` is omitted when any of its fields contains the value of a resolved secret parameter, because a partially redacted command would not run. That check cannot look inside a command substitution (`$(...)` or backticks), `${...}`, a here-document (`<<`), a process substitution (`<(...)`), or `$'...'` and `$"..."` quoting, so when the AppHost has any resolved secret parameter, `connect` is also omitted for a command that uses one of them where a shell would interpret it. Plain variable references such as `"$REDIS_PASSWORD"` are not affected. `connect` is omitted for resources without a declaration, before the referenced endpoints are allocated, when a command references an undefined endpoint, a target port that is not fixed, or browser origins, for `container` declarations until the container is running and reports its container ID, when the container runtime is not yet known or is not one of the built-in Docker, Podman, or WSLc runtimes, and on resources that do not run as containers. It is also omitted when an endpoint value or the container ID contains characters a shell would interpret, or when an endpoint value starts with `-`, which a client would read as an option. Integration defaults never replace a command the AppHost declares with `WithConnectCommandLine`.

The MCP `list_resources` output bounds these values, so they can differ from `aspire describe`:

- `connect` is omitted when `command` is longer than 2,048 characters, because a shortened command would run something else.
- `append` is omitted when it is longer than 256 Unicode scalar values, because it can contain argument syntax.
- `runs`, `tool`, and `note` are truncated to 256 Unicode scalar values.
- Control characters in `append`, `runs`, `tool`, and `note` are replaced with spaces.

Use `aspire describe --format json` to get the complete values.

For recognized IDE-managed .NET project launches, `project.launchCommand` is `ide`. In that mode,
`executable.pid`, when present, identifies the application process rather than a `dotnet run` or
`dotnet watch` launcher.

For coordinated .NET projects launched directly through the SDK's `RunCommand`,
`project.launchCommand` is `direct` and `resource.launchConfigurationType` is
`project-with-external-build.v1`. The executable can be a native apphost or `dotnet exec`,
and `executable.pid` identifies the application itself. `project.configuration`, when present,
comes from the coordinated build rather than application arguments. `project.targetPath` is the
authoritative MSBuild `TargetPath` produced with the coordinated build inputs, and
`project.useAppHost` is `true` or `false` according to the corresponding MSBuild property.
Debugger clients must verify that the reported process matches this authoritative project output
before attaching.

### `aspire wait`

`aspire wait <resource>...` waits for one or more named resources, and `aspire wait --all` waits for every
resource the AppHost starts. All resources share the `--timeout` budget and are waited for concurrently.

A resource is done when it reaches the `--status` target (`healthy` by default). For `healthy` and `up`,
a resource that exits with code 0, such as a database migration, also counts as done and is reported
as `completed`. The first resource that fails, for example by exiting with a nonzero code, stops the
remaining waits, which are reported as `cancelled`. A resource without health checks is healthy as soon
as it runs, so exits are also watched until the whole wait ends: a resource that exits after its own
wait succeeded is still reported as `completed` or `failure`. A resource can stop before its exit code is
reported; such a stop is neither `completed` nor `failure`, so the wait gives the exit code about two seconds,
never past `--timeout`, to arrive. If it does not, the resource is reported as `unknown`: it stopped, but whether
it succeeded is not known. Some resources never report an exit code, for example a Dev Tunnel port that stops
forwarding. An `unknown` resource does not stop the other waits, and an exit code that arrives while they are
still running settles it as `completed` or `failure`. `--all` first waits until the AppHost reports
every resource, so it does not miss resources that are still being registered while the AppHost starts.
This wait counts toward `--timeout`. `--all` then excludes hidden resources, unless `--include-hidden` is passed, and skips explicit-start
resources, such as those using `WithExplicitStart`, that are not starting or running: those that have not
been started yet, and those whose last manual run has stopped, such as a closed tracked browser. This includes
child resources that follow such a parent's lifetime, such as a database on an explicit-start server. An
explicit-start resource that is already starting or running is waited on. Child resources that follow a
parent's lifetime report the parent's exit code along with its state. AppHosts that predate the `resource-inventory.v1`
backchannel capability do not report explicit-start resources, so `--all` skips resources whose state is
`NotStarted` instead. `--all` also skips resources in the `Active` state, such as certificate authority
collections: they have no lifetime and never run or stop.

Without `--format json`, a single resource name keeps the original one-line success or error message.
Multiple names and `--all` print a table to stdout with each resource's outcome, final state and non-internal
endpoint URLs, followed by a summary. A failed wait writes the summary to stderr. Like `aspire describe`, the
table has no borders when stdout is not an interactive terminal:

```text
Name       Outcome   State                   URLs
admin      skipped   NotStarted              -
api        success   Running                 https://localhost:7001, http://localhost:5001
migrations completed Finished (exit code: 0) -
✅ Done waiting for 2 resources. (12.4s)
```

The `Outcome` column uses the same values as `resources[].outcome` below. When a failure has no state, for
example a name that was not found, the `State` column shows the error instead.

`aspire wait --format json` emits one document after every wait ends:

```json
{
  "outcome": "failure",
  "status": "healthy",
  "resources": [
    {
      "name": "api-x7k2q",
      "displayName": "api",
      "outcome": "cancelled",
      "state": "Starting",
      "urls": []
    },
    {
      "name": "worker",
      "displayName": "worker",
      "outcome": "failure",
      "state": "Exited",
      "exitCode": 1,
      "urls": [],
      "error": "Stopped waiting for resource 'worker' to become healthy because it stopped in state 'Exited' with exit code 1."
    }
  ]
}
```

| Field | Description |
| ----- | ----------- |
| `outcome` | `success`, `failure`, or `timeout` for the whole wait. Matches the exit code. |
| `status` | Target status: `healthy`, `up`, or `down`. |
| `resources[].name` | Runtime resource name, or the requested name when the resource was not found. |
| `resources[].displayName` | User-facing resource name, when available. |
| `resources[].outcome` | `success`, `completed`, `skipped`, `timeout`, `cancelled`, `unknown`, or `failure`. |
| `resources[].state` | Resource state when the wait ended. |
| `resources[].healthStatus` | Health status, when available. |
| `resources[].exitCode` | Process exit code, when the resource has exited. |
| `resources[].urls` | Endpoint objects with `name`, `displayName`, `url`, and `isInternal`, as in `aspire describe`. |
| `resources[].error` | Failure detail, when available. |

The exit code is `0` when every waited resource is done, `18` when any resource fails or is `unknown`, and `17`
when none failed or is `unknown` but at least one timed out.
If the connection drops during the wait or while loading the inventory for `--all`, `wait` exits with
code `18` and writes a diagnostic to stderr. JSON output reports `"outcome": "failure"` with an empty
`resources` array because no resource-level outcome is reported for the interrupted wait.

## Logs

### `aspire logs`

Text output displays resource names and log messages literally. For example,
`[warning]` and `:rocket:` in a log message are not interpreted as console markup.

`aspire logs --format json` emits a snapshot wrapper:

```json
{
  "logs": [
    {
      "resourceName": "api",
      "timestamp": "2026-05-17T16:00:00.000Z",
      "content": "Now listening on: https://localhost:5001",
      "isError": false
    }
  ]
}
```

`timestamp` is present when `--timestamps` is specified and the log line has a timestamp.

If the connection drops before a one-shot snapshot is ready, `logs` exits with code 1 and writes
a diagnostic to stderr instead of emitting a partial snapshot.

`aspire logs --format json --follow` emits NDJSON. Each line is one log entry:

```json
{"resourceName":"api","content":"Starting","isError":false}
{"resourceName":"api","content":"Unhandled exception","isError":true}
```

| Field | Description |
| ----- | ----------- |
| `resourceName` | Resource that produced the log line. |
| `timestamp` | Parsed timestamp, when requested and available. |
| `content` | Log line content. |
| `isError` | `true` when the line came from stderr. |

## OpenTelemetry

### `aspire otel logs`

`aspire otel logs --format json` emits an array of structured log objects:

```json
[
  {
    "logId": 42,
    "spanId": "6f1d...",
    "traceId": "4bf92f...",
    "message": "Request finished HTTP/1.1 GET /products",
    "severity": "Information",
    "resourceName": "api",
    "attributes": {
      "http.request.method": "GET"
    },
    "source": "Microsoft.AspNetCore.Hosting.Diagnostics",
    "dashboardUrl": "https://localhost:17010/structuredlogs?logEntryId=42"
  }
]
```

`aspire otel logs --format json --follow` emits NDJSON. Each line is a JSON array containing the structured logs from one streamed telemetry batch.

### `aspire otel spans`

`aspire otel spans --format json` emits an array of span objects:

```json
[
  {
    "traceId": "4bf92f...",
    "spanId": "6f1d...",
    "parentSpanId": "3c2a...",
    "kind": "Server",
    "name": "GET /products",
    "status": "Ok",
    "source": "api",
    "destination": "catalogdb",
    "durationMs": 37,
    "timestamp": "2026-05-17T16:00:00Z",
    "attributes": {
      "http.response.status_code": "200 OK"
    },
    "dashboardUrl": "https://localhost:17010/traces/detail/4bf92f...?spanId=6f1d..."
  }
]
```

`aspire otel spans --format json --follow` emits NDJSON. Each line is a JSON array containing the spans from one streamed telemetry batch.

### `aspire otel traces`

`aspire otel traces --format json` emits an array of trace objects:

```json
[
  {
    "traceId": "4bf92f...",
    "durationMs": 142,
    "title": "GET /products",
    "spans": [
      {
        "traceId": "4bf92f...",
        "spanId": "6f1d...",
        "kind": "Server",
        "name": "GET /products",
        "source": "api",
        "durationMs": 37,
        "attributes": {}
      }
    ],
    "hasError": false,
    "timestamp": "2026-05-17T16:00:00Z",
    "dashboardUrl": "https://localhost:17010/traces/detail/4bf92f..."
  }
]
```

`aspire otel traces --trace-id <trace-id> --format json` emits a single trace object with the same shape.

#### Trace summary view

`--view` selects what is emitted for each trace and is independent of `--format`. The default, `--view full`, is the shape above. `aspire otel traces --view summary --format json` emits an array with one summary object per trace, oldest trace first:

```json
[
  {
    "traceId": "0af765...",
    "title": "GET /orders",
    "timestamp": "2026-05-17T16:00:00Z",
    "durationMs": 1200,
    "spanCount": 4,
    "resources": ["frontend", "api"],
    "hasError": true,
    "rootSpan": {
      "spanId": "1000...",
      "name": "GET /orders",
      "kind": "Server",
      "source": "frontend",
      "durationMs": 1200,
      "status": "Error",
      "httpStatus": "500 Internal Server Error"
    },
    "slowestSpan": {
      "spanId": "2000...",
      "name": "postgres",
      "kind": "Client",
      "source": "api",
      "destination": "ordersdb",
      "durationMs": 900,
      "status": "Ok",
      "statement": "SELECT * FROM orders WHERE customer_id = $1"
    },
    "firstErrorSpan": {
      "spanId": "2001...",
      "name": "postgres",
      "kind": "Client",
      "source": "api",
      "destination": "ordersdb",
      "durationMs": 70,
      "status": "Error",
      "statusMessage": "permission denied",
      "statement": "UPDATE orders SET status = 'seen'",
      "exception": "Npgsql.PostgresException: 25006: cannot execute UPDATE in a read-only transaction"
    },
    "dashboardUrl": "https://localhost:17010/traces/detail/0af765..."
  }
]
```

`aspire otel traces --trace-id <trace-id> --view summary --format json` emits a single summary object with the same shape.

Each summary object has the same shape as a trace in the MCP `list_traces` tool's summary response; both are produced by the same code. The MCP tool also limits its response to a token budget and can drop older traces to fit. The CLI emits every trace returned for the requested `--limit`.

| Field | Description |
| ----- | ----------- |
| `traceId` | Trace ID. Pass it to `--trace-id` to get the full trace. |
| `title` | Name of the root span. |
| `timestamp` | Start time of the root span. |
| `durationMs` | Duration of the whole trace, rounded to whole milliseconds. |
| `spanCount` | Number of spans in the trace. |
| `resources` | Distinct names of the resources in the trace, in the order their first spans started. At most 16 names are listed. |
| `resourcesOmitted` | Number of resource names left out of `resources`. Present only when names were left out. |
| `hasError` | Whether any span in the trace has an error status. |
| `rootSpan` | The span without a parent, or the top-most received span when the trace has none. |
| `slowestSpan` | The span, other than the root span, with the most self time (duration not covered by its own children). Omitted when the trace has only one span. |
| `firstErrorSpan` | The failed span that ended first, which is usually the closest to the origin of the failure. Omitted when no span failed. |
| `dashboardUrl` | Dashboard link to the trace. Omitted when the dashboard URL isn't available. |

`rootSpan`, `slowestSpan` and `firstErrorSpan` share the same shape, and can refer to the same span:

| Field | Description |
| ----- | ----------- |
| `spanId` | Span ID. |
| `name` | Span name. |
| `kind` | Span kind, such as `Server` or `Client`. |
| `source` | Name of the resource that emitted the span. |
| `destination` | Name of the resource the span calls, or the peer service name or address recorded on the span (for example, `localhost:5432`) when the dashboard can't match it to a resource. Omitted when neither is known. |
| `durationMs` | Span duration, rounded to whole milliseconds. |
| `status` | `Ok` or `Error`. Omitted when the status is unset. |
| `statusMessage` | Status message reported with the span. |
| `httpStatus` | HTTP response status code and reason phrase, such as `500 Internal Server Error`, or only the code, such as `206`, when the CLI has no phrase for it. |
| `statement` | Database statement, from the `db.query.text` or `db.statement` attribute. |
| `exception` | Type and message of the first exception recorded on the span, without its stack trace. |

Fields without a value are omitted. Long strings are shortened and end with `...[TRUNCATED]`: resource names (`resources`, `source` and `destination`) at 128 bytes, and `title`, `name`, `statusMessage`, `statement` and `exception` at 512 bytes, measured as serialized UTF-8 JSON before the marker is added.

Use `--view full --format json` for other values without the summary's truncation. The full CLI view omits span events in both formats. For exception details, open the trace in the Aspire dashboard (using `dashboardUrl` when available), select the span, and look for the `exception` event in the **Events** section.

## Documentation

### `aspire docs`

`aspire docs list --format json` emits an array of documentation pages:

```json
[
  {
    "title": "Service discovery",
    "slug": "service-discovery",
    "summary": "Learn how Aspire apps discover services.",
    "sourceUrl": "https://aspire.dev/fundamentals/service-discovery/"
  }
]
```

`aspire docs search <query> --format json` emits an array of search results:

```json
[
  {
    "title": "Service discovery",
    "slug": "service-discovery",
    "sourceUrl": "https://aspire.dev/fundamentals/service-discovery/",
    "content": "Service discovery lets services find each other...",
    "section": "Configuration",
    "score": 12.5
  }
]
```

`aspire docs get <slug|url|path> --format json` emits a documentation page:

```json
{
  "title": "Service discovery",
  "slug": "service-discovery",
  "summary": "Learn how Aspire apps discover services.",
  "sourceUrl": "https://aspire.dev/fundamentals/service-discovery/",
  "content": "# Service discovery\n...",
  "sections": [
    "Overview",
    "Configuration"
  ]
}
```

`sourceUrl` is the page's canonical URL from the docs source and is omitted when the source doesn't provide one.

### `aspire docs api`

The `language` field in `aspire docs api` output is one of `csharp`, `typescript`, or `go`.

`aspire docs api list <scope> --format json` emits an array of API items:

```json
[
  {
    "id": "aspire.hosting.applicationmodel",
    "name": "Aspire.Hosting.ApplicationModel",
    "language": "csharp",
    "kind": "namespace",
    "parentId": "aspire.hosting",
    "memberGroup": "Namespaces"
  }
]
```

`aspire docs api search <query> --format json` emits an array of API search results:

```json
[
  {
    "id": "aspire.hosting.applicationmodel.resource",
    "name": "Resource",
    "language": "csharp",
    "kind": "class",
    "parentId": "aspire.hosting.applicationmodel",
    "memberGroup": "Types",
    "summary": "Represents a resource in an Aspire app model.",
    "score": 42.0
  }
]
```

`aspire docs api get <id> --format json` emits one API content item:

```json
{
  "id": "aspire.hosting.applicationmodel.resource",
  "name": "Resource",
  "language": "csharp",
  "kind": "class",
  "url": "https://learn.microsoft.com/dotnet/api/aspire.hosting.applicationmodel.resource",
  "parentId": "aspire.hosting.applicationmodel",
  "memberGroup": "Types",
  "content": "# Resource\n..."
}
```

## Integrations

### `aspire integration list` and `aspire integration search`

`aspire integration list --format json` and `aspire integration search <query> --format json` emit arrays of integration packages:

```json
[
  {
    "name": "Redis",
    "package": "Aspire.Hosting.Redis",
    "version": "13.0.0"
  }
]
```

## Secrets and configuration

### `aspire secret list`

Secret commands accept `--environment` / `-e`, defaulting to `Development`. Names contain 1-80 ASCII letters, digits, hyphens, or underscores and must start with a letter or digit. Dots, path separators, whitespace, and Windows reserved device names (`CON`, `PRN`, `AUX`, `NUL`, `COM1`-`COM9`, and `LPT1`-`LPT9`) are rejected. For example, use `prod-eu`, not `prod/eu`.

Environment names are case-insensitive. Subsequent commands reuse an existing file regardless of the requested casing, preserving the filename's spelling for display. The same resolution applies when Hosting loads secrets for the final AppHost environment.

These restrictions apply to secret commands, not to existing AppHost environment names. Run and deployment commands with names such as `QA.EU` or `Local Development` continue to work, but do not automatically select an Aspire secrets file. Existing configuration inputs remain available. Set `ASPIRE_SECRETS_FILE` to an explicit JSON file path to load and persist Aspire secrets for such environments; explicit file selection takes precedence over automatic environment-file selection.

`aspire secret list --format json` emits a JSON object whose property names are secret keys and whose values are secret values:

```json
{
  "ConnectionStrings__redis": "localhost:6379",
  "ApiKey": "secret-value"
}
```

The JSON form includes secret values. Do not redirect it to logs or files unless that destination is allowed to contain secrets.

`aspire secret list --all --format json` groups the same secret objects by environment name. `--all` cannot be combined with `--environment`.

`aspire secret get <key>` emits the secret value as raw text on stdout. `aspire secret path` emits the Aspire environment secrets file path as raw text on stdout, without loading, importing, or migrating secrets. It can therefore locate the environment store even when its JSON is malformed. If a data operation encounters malformed JSON in an environment store, legacy user-secrets file, or migration source, it fails with the affected file path and one-based line and byte position so the file can be repaired. Invalid JSON is not automatically escaped or overwritten; a connection string containing `server\sql` must be stored in JSON as `"server\\sql"`.

### `aspire doctor`

`aspire doctor --format json` emits environment checks and a summary:

```json
{
  "checks": [
    {
      "category": "environment",
      "name": "operating-system",
      "status": "pass",
      "message": "Operating system: Linux Ubuntu 24.04",
      "metadata": {
        "osType": "Linux",
        "displayName": "Linux Ubuntu",
        "version": "24.04",
        "description": "Ubuntu 24.04.2 LTS"
      }
    },
    {
      "category": "sdk",
      "name": "dotnet-sdk",
      "status": "pass",
      "message": ".NET SDK is installed."
    },
    {
      "category": "container",
      "name": "daemon-running",
      "status": "warning",
      "message": "Container runtime is not running.",
      "fix": "Start Docker Desktop.",
      "link": "https://learn.microsoft.com/dotnet/aspire/"
    },
    {
      "category": "devtools",
      "name": "vscode-extension",
      "status": "warning",
      "message": "VS Code is installed, but the Aspire extension is not installed",
      "fix": "Install the Aspire extension from the VS Code Marketplace for an integrated Aspire experience.",
      "link": "https://aka.ms/aspire/vscode-extension",
      "metadata": {
        "vsCodeInstalled": true,
        "extensionInstalled": false,
        "extensionId": "microsoft-aspire.aspire-vscode"
      }
    }
  ],
  "summary": {
    "passed": 2,
    "warnings": 2,
    "failed": 0
  }
}
```

`status` is one of `pass`, `warning`, or `fail`. Individual checks can include `details`, `fix`, `link`, or command-specific `metadata`.

The `devtools` category surfaces development-tooling recommendations. The `vscode-extension` check only appears when VS Code is detected: it reports `warning` when the [Aspire VS Code extension](https://aka.ms/aspire/vscode-extension) is missing and `pass` when it is installed. Its `metadata` exposes `vsCodeInstalled` (bool), `extensionInstalled` (bool), and `extensionId` (string).

The `environment` check `config-source` reports machine configuration-source availability without acquiring or authenticating to the repository. Its `metadata` includes `available` (bool). An available candidate also includes `repository`, `path`, optional `ref`, and `origin` (`ASPIRE_INIT_SOURCE_URL` or `microsoftEmployee`). Invalid candidate settings produce a warning instead of asserting availability.

When doctor identifies a current AppHost, `apphost-config-source` in the `apphost` category reports its nearest local configuration's choice. Its `metadata` includes `appHostPath`, `settingsFile`, and `state` (`bound`, `optedOut`, or `unconfigured`). Bound sources also include `repository`, `path`, optional `ref`, and optional `appliedVersion`. An unconfigured AppHost with an available candidate gets a non-blocking warning and an `aspire update` suggestion; an explicit opt-out is reported as `pass`. Without an AppHost, or without both a saved choice and a candidate, no project adoption check is emitted. Invalid project bindings produce warnings. These checks do not change configuration or fetch source content.

### `aspire config info`

`aspire config info --json` is a hidden tooling command that emits configuration paths, feature metadata, settings schemas, and advertised CLI capabilities:

```json
{
  "localSettingsPath": "/repo/.aspire/settings.json",
  "globalSettingsPath": "/home/user/.aspire/globalsettings.json",
  "availableFeatures": [
    {
      "name": "feature-name",
      "description": "Feature description.",
      "defaultValue": false
    }
  ],
  "localSettingsSchema": {
    "properties": []
  },
  "globalSettingsSchema": {
    "properties": []
  },
  "configFileSchema": {
    "properties": []
  },
  "capabilities": [
    "capability-name"
  ]
}
```

The `isolated-launch.v1` capability indicates that `aspire run` accepts the `--isolated` option.

The `agent-mcp.v1` capability indicates that `aspire agent mcp` is supported. Tooling gates automatic MCP server registration on this capability being advertised explicitly: a CLI that omits it — including one old enough not to emit `capabilities` at all — is never handed the command.

## MCP tooling

### `aspire mcp tools`

`aspire mcp tools --format json` emits the MCP tools exposed by running resources:

```json
[
  {
    "resource": "api",
    "tool": "get-products",
    "description": "Gets products.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "category": {
          "type": "string"
        }
      }
    }
  }
]
```

## Hidden tooling outputs

### `aspire extension get-apphosts`

`aspire extension get-apphosts` is a hidden extension-integration command. It emits snake-case JSON:

```json
{
  "selected_project_file": "/repo/MyApp.AppHost/MyApp.AppHost.csproj",
  "all_project_file_candidates": [
    "/repo/MyApp.AppHost/MyApp.AppHost.csproj",
    "/repo/Other.AppHost/Other.AppHost.csproj"
  ]
}
```

### `aspire sdk dump`

The SDK commands (`sdk generate`, `sdk dump`, and `sdk export`) create their scanner working directories under `<ASPIRE_HOME>/tmp/sdk/<unique-id>`, not the OS temporary directory. Scanner configuration and build artifacts stay inside that directory, isolated from ancestor workspace settings. Each invocation removes its working directory on completion, including preparation failures. Normal AppHost integration caches remain workspace-local.

`aspire sdk dump --format json` is a hidden SDK-generation command that emits Aspire type-system capabilities:

```json
{
  "packages": [
    {
      "name": "Aspire.Hosting.Redis",
      "version": "13.0.0"
    }
  ],
  "capabilities": [],
  "handleTypes": [],
  "dtoTypes": [],
  "enumTypes": [],
  "exportedValues": [],
  "diagnostics": []
}
```

The top-level arrays are:

| Field | Description |
| ----- | ----------- |
| `packages` | Packages or projects scanned for capabilities. `version` is the version that was **requested**, not the one NuGet resolved: package restore uses a minimum-version reference, so the assembly actually scanned may be newer. Use `aspire sdk export` when the version label has to be exact. Project references are omitted because they have no version. |
| `capabilities` | Builder methods and other callable capabilities. |
| `handleTypes` | Resource or builder handle types. |
| `dtoTypes` | DTO types used by capabilities. |
| `enumTypes` | Enum types used by capabilities. |
| `exportedValues` | Exported constants or structured values. |
| `diagnostics` | Errors, warnings, and informational diagnostics from capability discovery. |

Each entry in `capabilities` includes an `isExperimental` boolean indicating whether the callable API is experimental. It is `true` when `System.Diagnostics.CodeAnalysis.ExperimentalAttribute` applies to the member (including a property accessor), an enclosing type, its module, or its assembly; otherwise it is `false` (the default). Consumers of older output that omits this field should treat it as `false`.

`aspire sdk dump --format ci` emits a stable text format intended for diffs rather than JSON parsing.

### `aspire sdk export`

`aspire sdk export --package Name@Version --language typescript` restores the exact integration package version and writes one canonical JSON document to standard output. `Aspire.Hosting` can only be exported at the CLI's SDK version. The selected language's code-generation package cannot be exported because it supplies the generator instead of an integration API surface. Omit `--package` to export `Aspire.Hosting` at the running CLI's SDK version. Diagnostics are written to standard error.

The top-level fields are `schemaVersion`, `language`, `generator`, `package`, `modules`, and `declarations`. The language exporter owns the schema; the CLI passes it through without reshaping it.

TypeScript (`--language typescript`) and Go (`--language go`) ship exporters. The Go exporter projects through the same code paths as the Go SDK generator, so every `declaration` is the Go the generator emits, including the surface that is written by hand rather than discovered from capabilities: `Build()` on the builder, the `Get`, `Required`, `Value`, and `RequiredValue` helpers on interaction input collections, `Err()` on every handle, `ToMap()` on options and DTO structs, and the runtime types. Go `modules[].items[]` have kind `function`, `interface`, `augmentation`, `dto`, `options`, `enum`, `variable`, or `type`; an `augmentation` lists the members a package adds to a type that another package declares. Capability-backed members carry `capabilityId`, and members that the generator writes itself are marked `synthesized`. The top-level `declarations` hold the Go fragments that signatures refer to. Go names are resolved over the exported package and the types it references, not over a whole app host. When an app host combines integrations whose names collide, the generated SDK can qualify a name that this reference gives bare, and an `options` struct that several packages could share is documented by each package under its own `typeId`. The `Any<Type>` interfaces, which accept a handle type or any type derived from it, follow the same rule: one exists only when the set holds a type derived from its base, so a signature here can name a handle interface where an app host that includes the derived type's integration accepts `Any<Type>`.

Go field and constant members include `type` (the declared Go type) and `optional` (a boolean), additive to schema version 1. This includes DTO fields, options fields, runtime fields, enum constants, and exported value leaves. DTO optionality comes from ATS property metadata: neither a pointer type nor the generated `omitempty` tag alone means the property can be omitted. Options fields are optional; constants and exported value leaves are not. Consumers do not need to parse `declaration` to recover these values.

For example, an options field is exported as:

```json
{
  "id": "WithPersistenceOptions.Mode",
  "kind": "field",
  "name": "Mode",
  "declaration": "Mode *TestPersistenceMode `json:\"mode,omitempty\"`",
  "jsonName": "mode",
  "type": "*TestPersistenceMode",
  "optional": true
}
```
