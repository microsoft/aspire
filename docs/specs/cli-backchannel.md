# CLI Auxiliary Backchannel

This document describes the design philosophy and patterns for the CLI-to-AppHost RPC communication channel.

## Local socket permissions

Filesystem-backed sockets use `SocketPermissionHelper` from `src/Shared`. Before binding,
the listener creates or validates its dedicated parent directory to be owner-only. On Linux
and macOS, directories use `0700` (including the execute bit needed for traversal), and
socket files use `0600` before the listener starts accepting connections. New directories
are created with restrictive permissions rather than relying on the process umask.

On Windows, socket directories use a protected DACL granting the current user full control,
with inheritance for child directories and socket files. Unix mode APIs are not called.
The remote AppHost uses a named pipe on Windows instead, with a current-user-only pipe ACL.
Without an explicit socket path, the Unix remote AppHost uses
`~/.aspire/cli/bch/remote-app-host.sock`.

Aspire repairs permissions on its own default `.aspire/cli/bch`, `.aspire/trmnl`, and
`.aspire/pty` directories and allocated DCP session directories. Explicit overrides,
including `ASPIRE_BACKCHANNEL_PATH`, `REMOTE_APP_HOST_SOCKET_PATH`, and
`AppHost:TerminalHostDirectory`, keep their exact paths and can use arbitrary directory names.
A missing override directory is created with owner-only permissions. An existing override
is validated without changing its permissions: Unix directories must have mode `0700`;
Windows directories must be owned by the current user and have a protected DACL granting
that user inheritable full control, with no other principals except optional SYSTEM access.
Unsuitable permissions prevent startup with an error directing the caller to correct them
or choose a new dedicated directory. Socket binding never repairs existing directories.

The working directory, profile root, filesystem root, and shared temporary root are rejected.
The configured user profile and temporary roots are trusted bases and may resolve through
symbolic links to existing directories. Links below those bases are rejected, including
links at `.aspire`, `cli`, or the socket directory itself. Paths outside either base are
checked for links through all ancestors. These checks are point-in-time validation;
configured paths must have trusted ancestors that other users cannot replace.
Directory permissions do not isolate processes running as the same user or protect against
privileged administrators.

Process-backed AppHost terminals (both docked and interaction prompts) also configure
Hex1b's Windows PTY helper socket directory before creating the deferred workload. Aspire
secures `%USERPROFILE%\.aspire\pty` and supplies a unique explicit
`WindowsPtyProxySocketPath` to each workload. An existing `HEX1B_PTY_SHIM_SOCKET_DIR`
override is read without changing the process environment, normalized to an absolute path,
and validated with the same override policy; unsafe directories or permission failures prevent
terminal creation. Socket paths are checked against the native endpoint length limit
before creating directories. Sockets live in an Aspire-owned `proxy` subdirectory
so Hex1b's startup ACL enforcement does not rewrite the override directory's permissions.
The shorter unique filenames keep paths within the previous allocation's length budget.
Hex1b snapshots the explicit path before deferred startup,
so later parent or child environment changes cannot redirect it. Hex1b owns socket cleanup.
Linux and macOS use direct PTYs and need no socket path.

## Philosophy

The auxiliary backchannel exists because the CLI and AppHost are **separately versioned components** that need to communicate reliably across version boundaries. Users may run:

- A new CLI against an old AppHost (updated CLI, existing project)
- An old CLI against a new AppHost (CI environment with pinned CLI)

This creates a **compatibility matrix** that we must handle gracefully. The backchannel is designed with these principles:

### 1. Never Break Existing Clients

Once a method signature ships, it ships forever. We don't remove methods or change their signatures. Instead, we deprecate and add new methods alongside them.

### 2. Design for Extensibility from Day One

Every method takes a **single request object** and returns a **single response object**. This allows us to add optional properties later without breaking the wire format.

**Bad** (can't add parameters without breaking):
```csharp
Task<Logs> GetLogsAsync(string resourceName, bool follow)
```

**Good** (can add `TailLines`, `Filter`, etc. later):
```csharp
Task<GetLogsResponse> GetLogsAsync(GetLogsRequest request)
```

### 3. Capability Negotiation Over Version Numbers

Rather than exposing a version number and maintaining a compatibility table, we use **capability strings**. The client asks "what can you do?" and adapts accordingly.

```text
CLI: "What capabilities do you have?"
AppHost: ["aux.v1", "aux.v2"]
CLI: "Great, I'll use v2 methods"
```

If the method doesn't exist (old AppHost), the CLI catches the exception and falls back.

### 4. The Contract is the Interface

The C# interface **is** the spec. We don't maintain a separate IDL or proto file. The interface with its XML docs is the source of truth:

```csharp
public interface IAuxiliaryBackchannel
{
    Task<GetCapabilitiesResponse> GetCapabilitiesAsync(GetCapabilitiesRequest? request = null);
    Task<GetResourcesResponse> GetResourcesAsync(GetResourcesRequest? request = null);
    IAsyncEnumerable<ResourceSnapshot> WatchResourcesAsync(WatchResourcesRequest? request = null);
    // ...
}
```

## Contract Rules

When adding or modifying backchannel methods, follow these rules:

```csharp
// =============================================================================
// Auxiliary Backchannel Contract Rules:
//
// 1. All methods take a single request object (nullable where sensible)
// 2. All methods return a response object (or IAsyncEnumerable<T> for streaming)
// 3. Request/response types are sealed classes with { get; init; } properties
// 4. Required properties use 'required' keyword
// 5. Optional properties are nullable (T?) - can be added without breaking
// 6. Empty request classes are allowed (for future expansion)
// 7. Method names: Get*Async, Watch*Async (streaming), Call*Async (actions)
// =============================================================================
```

### Why These Rules?

**Rule 1 & 2 (Request/Response objects)**: Allows adding parameters and return fields without changing the method signature.

**Rule 3 (Sealed classes with init)**: Immutable after construction, thread-safe, clear intent.

**Rule 4 & 5 (Required vs nullable)**: Makes the contract explicit. Required = must be set. Nullable = optional, can be added later.

**Rule 6 (Empty request classes)**: Even if a method needs no parameters today, wrap it in a request object. Tomorrow you might need to add filtering, pagination, or options.

**Rule 7 (Naming convention)**: Consistent naming makes the API predictable.

## Versioning Strategy

### Capability Strings

```csharp
internal static class AuxiliaryBackchannelCapabilities
{
    public const string V1 = "aux.v1";  // 13.1 baseline
    public const string V2 = "aux.v2";  // 13.2+ with request objects
    public const string V3 = "aux.v3";  // 13.4+ with batched console log streaming
    public const string ResourceSnapshotVersions_V1 = "resource-snapshot-versions.v1";
    public const string ResourceCommandFiles_V1 = "resource-command-files.v1";
    public const string ResourceCommandFileSelections_V1 = "resource-command-file-selections.v1";
    public const string ResourceInventory_V1 = "resource-inventory.v1";
    public const string StopResourceCleanup_V1 = "stop-resource-cleanup.v1";
    public const string ConsoleLogSnapshots_V1 = "console-log-snapshots.v1";
    public const string OrderedConsoleLogs_V1 = "ordered-console-logs.v1";
}
```

### What Shipped When

| Version | Capability | Methods |
|---------|------------|---------|
| 13.1 | `aux.v1` | `GetAppHostInformationAsync()`, `GetDashboardMcpConnectionInfoAsync()`, `StopAppHostAsync()` |
| 13.2 | `aux.v2` | All v1 methods + new request-object-based methods |
| 13.4 | `aux.v3` | All v2 methods + `GetConsoleLogBatchesAsync(GetConsoleLogsRequest)` |

### Console Log Request Compatibility

`GetConsoleLogsRequest.ResourceName` was required when the v2 console log methods shipped. In v3 it is optional: a `null` resource name requests logs for all resources. V2 callers that need all-resource logs should continue to use the legacy `GetResourceLogsAsync` method rather than sending a null `ResourceName` to v2 console log methods.

### Console Log Snapshot Compatibility

When the AppHost advertises `console-log-snapshots.v1`, `GetConsoleLogBatchesAsync` honors `GetConsoleLogsRequest.Snapshot`:

```csharp
internal sealed class ConsoleLogSnapshotOptions
{
    public required ConsoleLogSnapshotDirection Direction { get; init; }  // "Head" or "Tail"
    public required int Limit { get; init; }
    public Dictionary<string, string>? ResourceLabels { get; init; }      // Replica id -> label shown by the client
}
```

It returns the first or last `Limit` matching lines of every requested resource and replica, merged in log order. `Snapshot` can't be combined with `Follow`, and other RPCs ignore it. It is an explicit option because released CLIs already send `Tail` and filter the result again with their own resource names: without `Snapshot`, `Tail` is only an optimization that the client must apply again. The AppHost keeps the last lines read when the request covers a single replica and has no `Search`, and otherwise returns every matching line.

Lines are ordered by their timestamp. An untimestamped line takes the timestamp of the previous line from the same replica, and ties are broken by replica name and then by position in the replica. Lines a replica writes before its first timestamped line come first, in the order they were read. An invalid timestamp prefix is kept as message text and the line is treated as untimestamped.

`Search` is split into fragments with the same rules as the CLI's `--search`, and a line matches when every fragment is found in its content or label. The label is the replica's entry in `ResourceLabels`, or the replica id when the map doesn't have it. Without a map, it is the requested `ResourceName`, or the replica id in an all-resource snapshot. The AppHost must match the labels the client shows, because a client can't recover lines that the limit left out. `aspire logs` sends the labels of the resource inventory it read before the request, because replicas can start or stop in between; the MCP `list_console_logs` tool sends none because it shows the requested name on every line. For the same reason, the AppHost leaves hidden resources out of an all-resource snapshot when `IncludeHidden = false`, and the client doesn't check visibility again.

The last batch of a snapshot, and no other batch, sets `ResourceLogBatch.TotalMatchCount` to the number of matching lines, including those the limit left out. When nothing matches, the AppHost sends one empty batch with a count of `0`. A client must only treat the lines as selected when it receives the count: without it, the request was served by an RPC that ignores `Snapshot`.

Without the capability or the count, the client reads the whole history, without `Search` or `Tail`, and makes the same selection itself. Those options can't be used there: older AppHosts match `Search` as one substring, filtering removes the timestamped line that an untimestamped match continues, and `Tail` keeps the last lines read, which can be older than the dropped ones because in-memory lines are read before the DCP history.

### Ordered Console Log Compatibility

An AppHost that advertises `ordered-console-logs.v1` returns the lines of a non-follow request in the order they were logged across all resources. The client must select from that order and ignore timestamps in the lines. The native AppHost server advertises it: it sends only the text the application wrote, so a timestamp at the start of a line is the application's own.

The native server in 17.0 sends ordered lines without advertising the capability. The CLI recognizes it by its capability list, the only released one that has `resource-snapshot-versions.v1` without `terminals.v1`.

### Resource Snapshot Version Compatibility

When both sides advertise `resource-snapshot-versions.v1`, `ResourceSnapshot.Version` is monotonic and can order the initial GET against watch updates. The CLI starts the watch before the GET and retains the newest snapshot when the calls overlap.

Older AppHosts omit `ResourceSnapshot.Version`, which deserializes as `0`. Without the capability, the CLI treats snapshot ordering as unknown and preserves the legacy GET-first behavior. A version of `0` must not participate in stale-snapshot comparisons.

### Resource Command File Compatibility

When both sides advertise `resource-command-files.v1`, file-type resource command arguments are transferred in `ExecuteResourceCommandRequest.Files`. A CLI connected to an older AppHost rejects file arguments with an upgrade diagnostic instead of forwarding a path as a scalar value that the command cannot read as an uploaded file.

The capabilities response includes the AppHost's effective aggregate upload limit as `MaxResourceCommandFileUploadSize`. The CLI requires this limit before reading files; an AppHost that does not advertise it must be upgraded. Files are buffered as byte arrays, so individual files cannot exceed the .NET array size limit even if the AppHost permits larger uploads. MIME filters are matched using the uploaded file name's inferred content type.

An AppHost that advertises `resource-command-file-selections.v1` accepts optional `ExecuteResourceCommandRequest.SelectedFileArgumentNames` on metadata-only loads (`ValidateOnly` and `ReturnArgumentInputs`, with no uploads). The CLI sends only the declared input names for explicitly selected file paths, not the paths, file names, or bytes. The AppHost matches those names to known file inputs and uses them only to decide which dependent loaders to run. Loaders do not receive files from these hints, and required file inputs still fail validation without an actual upload. Execution and ordinary validation ignore the hints and use attached files to satisfy file dependencies. For an older AppHost, including one that only advertises `resource-command-files.v1`, the CLI omits the field and retains the previous metadata request behavior.

### Resource Inventory Compatibility

Resource listings include only resources that have published a state, so a listing taken while the AppHost is starting can be partial. When the AppHost advertises `resource-inventory.v1`, `WaitForResourcesInitializedAsync(WaitForResourcesInitializedRequest)` completes once every resource in the application model has published its initial snapshot. `aspire wait --all` calls it before listing resources.

The MCP `wait_for_resources` tool does not use this handshake, so omitting `resourceNames` is not equivalent to `aspire wait --all`. The tool selects the visible resources that are not excluded from MCP from a single `GetResourceSnapshotsAsync` read, without waiting for the inventory. During startup it can therefore report success while missing resources that have not published a state yet. It also does not skip explicit-start resources, so a `healthy` wait that includes one the AppHost never starts on its own times out.

The same capability means `ResourceSnapshot.IsExplicitStart` reports whether the resource has `ExplicitStartupAnnotation`, or inherits it from the nearest parent that owns its lifetime. For example, a database added to a server container that uses `WithExplicitStart` reports `true`, because it follows the server's state and cannot start on its own. A child that runs on its own, such as a container or project with a parent, only reports its own annotation. Older AppHosts omit the field, which deserializes as `false`, so the CLI only relies on it when the capability is advertised. Without the capability, `aspire wait --all` falls back to `WaitForAppHostReadyAsync` and treats `NotStarted` resources as waiting for an explicit start.

### Resource Wait Response Compatibility

When a `healthy` or `up` wait stops because the resource reached a terminal state, `WaitForResourceAsync` returns `Success = false` with the `State`, `HealthStatus`, and `ExitCode` of the snapshot that stopped the wait, so the CLI can report a resource that exited with code 0 as completed.

`ErrorMessage` is human-readable text, not a stable contract; consumers should use `State`, `ExitCode`, and the response flags instead of parsing it. When a `healthy` wait stops and the snapshot has an exit code, the message reports the stopped state and exit code (`Stopped waiting for resource '<name>' to become healthy because it stopped in state '<state>' with exit code <code>.`). Without an exit code it keeps the previous `... because it failed to start.` text. The `up` wait message is unchanged.

Older AppHosts omit `ExitCode`, and their `healthy` wait returns only `ErrorMessage` when it stops. For those AppHosts the CLI reads the exit code from the resource snapshot watch and, if the watch has not caught up after a short grace period, from a `GetResourceSnapshotsAsync` read bounded by the wait timeout.

When the requested name is a display name shared by several replicas, the AppHost does not wait and returns `Success = false` with `ResourceAmbiguous = true`. The CLI reports that as a failure that asks for an exact instance name and never resolves it as a completion. Older AppHosts omit `ResourceAmbiguous`; for them the CLI confirms a display-name match against a full `GetResourceSnapshotsAsync` read before treating it as a single resource.

### Stop Resource Cleanup Compatibility

When the AppHost advertises `stop-resource-cleanup.v1`, `StopAsync(StopAppHostRequest)` honors `WaitForResourceCleanup = true`: the AppHost asks DCP to clean up the application resources, waits until DCP reports the cleanup complete, responds with `StopAppHostResponse.ResourcesCleanedUp`, and then stops itself. The client bounds the wait with its cancellation token; the AppHost still stops when the wait is canceled. Concurrent requests share one cleanup: each receives its result, the cleanup is canceled once no client is waiting for it any more, and the AppHost stops once, after the cleanup completes. A client stops waiting when it cancels its request or disconnects, and also when the AppHost shuts down for another reason (for example a plain `aspire stop` from another client): the AppHost then stops serving every connection, so the cleanup is canceled, and each waiter that can still be reached receives `ResourcesCleanedUp = false`. `aspire stop --wait` uses this to return only after resources such as fixed-name containers are gone.

Older AppHosts ignore `WaitForResourceCleanup` and stop without waiting. Without the capability, the CLI does not send the request, stops the AppHost normally, and reports that the teardown could not be confirmed.

### Compatibility Matrix

| CLI | AppHost | Behavior |
|-----|---------|----------|
| Old | Old | Works (v1) |
| Old | New | Works (v1 methods still exist) |
| New | Old | Works (CLI detects missing capability, falls back) |
| New | New | Works (uses the highest shared capability) |

## Adding New Methods

### Step 1: Define the Request/Response Types

```csharp
internal sealed class GetSomethingRequest
{
    public string? Filter { get; init; }  // Optional from day one
}

internal sealed class GetSomethingResponse
{
    public required SomethingData[] Items { get; init; }
}
```

### Step 2: Add to the Server

```csharp
public Task<GetSomethingResponse> GetSomethingAsync(
    GetSomethingRequest? request = null,
    CancellationToken cancellationToken = default)
{
    // Implementation
}
```

### Step 3: Add to JSON Serializer Context (for AOT)

```csharp
[JsonSerializable(typeof(GetSomethingRequest))]
[JsonSerializable(typeof(GetSomethingResponse))]
internal partial class BackchannelJsonSerializerContext : JsonSerializerContext
```

### Step 4: Add to CLI Client with Fallback

```csharp
public async Task<GetSomethingResponse> GetSomethingAsync(...)
{
    if (!SupportsV3)
    {
        // Fall back to older behavior or return empty/default
        return new GetSomethingResponse { Items = [] };
    }
    
    return await _rpc.InvokeAsync<GetSomethingResponse>("GetSomethingAsync", [request], ct);
}
```

## Adding New Properties

Optional properties normally need no new capability - just add the property:

```csharp
internal sealed class GetResourcesRequest
{
    public string? Filter { get; init; }
    public int? Limit { get; init; }     // NEW - old clients send null, old servers ignore it
}
```

No version bump is needed when an omitted property is distinguishable from an intentional value.
Semantic behavior must be capability-gated when absence deserializes to a valid default. For example,
the CLI only uses `ResourceSnapshot.Version` for ordering when both sides advertise
`resource-snapshot-versions.v1`; older AppHosts deserialize the missing version as `0`.

## Transport Details

- **Protocol**: JSON-RPC 2.0 over StreamJsonRpc
- **Transport**: Unix domain sockets
- **Socket path**: `{temp}/auxi.sock.{hash}` (hash from AppHost project path)
- **Serialization**: System.Text.Json with source generation for AOT

## Thread Safety

- Request/response types are immutable (`init` properties)
- CLI caches capabilities in `ImmutableHashSet<string>`
- Server methods are stateless - they resolve services per-call

## What NOT to Do

❌ **Don't add positional parameters to methods**
```csharp
// BAD - can't extend
Task<Logs> GetLogsAsync(string name, bool follow, int? tail)
```

❌ **Don't remove or rename methods**
```csharp
// BAD - breaks old clients
// Removed: GetResourceSnapshotsAsync
```

❌ **Don't change property types**
```csharp
// BAD - breaks serialization
public int Count { get; init; }  // was string
```

❌ **Don't make optional properties required**
```csharp
// BAD - breaks old clients that don't send it
public required string Filter { get; init; }  // was optional
```

## Summary

The backchannel is designed for **long-term compatibility**. The patterns may seem overly cautious for internal APIs, but they pay off when users mix CLI and AppHost versions in the real world. When in doubt, add a new method rather than modifying an existing one.
