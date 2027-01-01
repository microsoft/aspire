// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json;
using Aspire.Hosting.Backchannel;
using ModelContextProtocol.Protocol;

namespace Aspire.Cli.Backchannel;

/// <summary>
/// Represents a connection to an AppHost instance via the auxiliary backchannel.
/// </summary>
internal interface IAppHostAuxiliaryBackchannel : IDisposable
{
    /// <summary>
    /// Gets the socket used by this connection.
    /// </summary>
    IAppHostSocket Socket { get; }

    /// <summary>
    /// Gets the socket path for this connection.
    /// </summary>
    string SocketPath => Socket.SocketPath;

    /// <summary>
    /// Gets the AppHost information.
    /// </summary>
    AppHostInformation? AppHostInfo { get; }

    /// <summary>
    /// Gets a value indicating whether this AppHost is within the scope of the MCP server's working directory.
    /// </summary>
    bool IsInScope { get; }

    /// <summary>
    /// Gets the timestamp when this connection was established.
    /// </summary>
    DateTimeOffset ConnectedAt { get; }

    /// <summary>
    /// Gets a value indicating whether the AppHost supports v2 API.
    /// </summary>
    bool SupportsV2 { get; }

    /// <summary>
    /// Gets a value indicating whether the AppHost supports v3 API.
    /// </summary>
    bool SupportsV3 { get; }

    /// <summary>
    /// Gets AppHost information using the v2 API.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The AppHost information response.</returns>
    Task<GetAppHostInfoResponse?> GetAppHostInfoV2Async(CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets a value indicating whether the AppHost advertises the
    /// <c>terminals.v1</c> capability — covers both the per-replica terminal info
    /// surface returned by <see cref="GetTerminalInfoAsync"/> AND the per-resource
    /// list returned by <see cref="ListTerminalsAsync"/> (with current grid size,
    /// attached peer count, and peer details on <see cref="TerminalReplicaInfo"/>).
    /// These surfaces ship together and are gated by a single capability flag.
    /// </summary>
    bool SupportsTerminalsV1 { get; }

    /// <summary>
    /// Gets a value indicating whether resource snapshots include monotonic versions usable for ordering.
    /// </summary>
    bool SupportsResourceSnapshotVersionsV1 { get; }

    /// <summary>
    /// Gets a value indicating whether resource command file arguments are supported.
    /// </summary>
    bool SupportsResourceCommandFilesV1 { get; }

    /// <summary>
    /// Gets the AppHost's effective aggregate limit for resource command file uploads.
    /// </summary>
    long? MaxResourceCommandFileUploadSize { get; }

    /// <summary>
    /// Gets the Dashboard URLs from the AppHost.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The dashboard URL state including health and resolved dashboard URLs.</returns>
    Task<DashboardUrlsState?> GetDashboardUrlsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Waits until the AppHost reaches its startup readiness point.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The AppHost startup readiness response, or null if unavailable.</returns>
    Task<WaitForAppHostReadyResponse?> WaitForAppHostReadyAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Waits until every resource in the AppHost has published its initial snapshot, so a following
    /// <see cref="GetResourceSnapshotsAsync"/> call returns the complete resource inventory.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// <see langword="true"/> when the AppHost confirmed initialization, which also means snapshots report
    /// <see cref="ResourceSnapshot.IsExplicitStart"/>; <see langword="false"/> when the AppHost predates this capability.
    /// </returns>
    Task<bool> WaitForResourcesInitializedAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets the current resource snapshots from the AppHost.
    /// </summary>
    /// <param name="includeHidden">When <see langword="true"/>, includes resources with hidden state.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A list of resource snapshots representing current state.</returns>
    Task<List<ResourceSnapshot>> GetResourceSnapshotsAsync(bool includeHidden, CancellationToken cancellationToken = default);

    /// <summary>
    /// Watches for resource snapshot changes and streams them from the AppHost.
    /// </summary>
    /// <param name="includeHidden">When <see langword="true"/>, includes resources with hidden state.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>An async enumerable of resource snapshots as they change.</returns>
    IAsyncEnumerable<ResourceSnapshot> WatchResourceSnapshotsAsync(bool includeHidden, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets resource log lines from the AppHost.
    /// </summary>
    /// <param name="resourceName">Optional resource name. If null, streams logs from all resources.</param>
    /// <param name="follow">If true, continuously streams new logs. If false, returns existing logs and completes.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>An async enumerable of log lines.</returns>
    IAsyncEnumerable<ResourceLogLine> GetResourceLogsAsync(
        string? resourceName = null,
        bool follow = false,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets console log lines from the AppHost.
    /// </summary>
    /// <param name="request">The console log request.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>An async enumerable of log lines.</returns>
    IAsyncEnumerable<ResourceLogLine> GetConsoleLogsAsync(
        GetConsoleLogsRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets console log lines from the AppHost in batches.
    /// </summary>
    /// <param name="request">The console log request.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>An async enumerable of log batches.</returns>
    IAsyncEnumerable<ResourceLogBatch> GetConsoleLogBatchesAsync(
        GetConsoleLogsRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Stops the AppHost by sending a stop request via the backchannel.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>True if the stop request was sent successfully, false otherwise.</returns>
    Task<bool> StopAppHostAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets a value indicating whether the AppHost advertises the <c>stop-resource-cleanup.v1</c> capability,
    /// meaning <see cref="StopAppHostAndWaitForResourceCleanupAsync"/> can confirm that its resources were torn down.
    /// </summary>
    bool SupportsStopResourceCleanupV1 { get; }

    /// <summary>
    /// Gets a value indicating whether the AppHost advertises the <c>console-log-snapshots.v1</c> capability, meaning
    /// <see cref="GetConsoleLogBatchesAsync"/> honors <see cref="GetConsoleLogsRequest.Snapshot"/>.
    /// </summary>
    bool SupportsConsoleLogSnapshotsV1 { get; }

    /// <summary>
    /// Gets a value indicating whether the AppHost sends existing console log lines in the order they were logged across
    /// all resources, as the native AppHost server does. That order must be kept, because a timestamp found in one of its
    /// lines was written by the application.
    /// </summary>
    bool SendsConsoleLogsInOrder { get; }

    /// <summary>
    /// Asks the AppHost to tear down its resources, waits for the teardown to complete, and then stops the AppHost.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token that bounds how long to wait for the teardown.</param>
    /// <returns>
    /// <see langword="true"/> if the AppHost confirmed that its resources were torn down; otherwise <see langword="false"/>.
    /// The AppHost initiates its stop in both cases.
    /// </returns>
    /// <exception cref="AppHostRequestNotSentException">
    /// The request was not sent because the connection is not available, so the AppHost did not receive it.
    /// </exception>
    Task<bool> StopAppHostAndWaitForResourceCleanupAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Calls an MCP tool on a resource via the AppHost backchannel.
    /// </summary>
    /// <param name="resourceName">The name of the resource.</param>
    /// <param name="toolName">The name of the tool to call.</param>
    /// <param name="arguments">Optional arguments to pass to the tool.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The result of the tool call.</returns>
    Task<CallToolResult> CallResourceMcpToolAsync(
        string resourceName,
        string toolName,
        IReadOnlyDictionary<string, JsonElement>? arguments,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets Dashboard information using the v2 API.
    /// Falls back to v1 if not supported.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The Dashboard information response.</returns>
    Task<GetDashboardInfoResponse?> GetDashboardInfoV2Async(CancellationToken cancellationToken = default);

    /// <summary>
    /// Executes a command on a resource.
    /// </summary>
    /// <param name="resourceName">The name of the resource.</param>
    /// <param name="commandName">The name of the command (e.g., "start", "stop", "restart").</param>
    /// <param name="options">Options for command execution.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The result of the command execution.</returns>
    Task<ExecuteResourceCommandResponse> ExecuteResourceCommandAsync(
        string resourceName,
        string commandName,
        ExecuteResourceCommandOptions? options = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Waits for a resource to reach a target status on the AppHost side.
    /// </summary>
    /// <param name="resourceName">The name of the resource.</param>
    /// <param name="status">The target status ("up", "healthy", "down").</param>
    /// <param name="timeoutSeconds">The timeout in seconds.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The result of the wait operation.</returns>
    Task<WaitForResourceResponse> WaitForResourceAsync(
        string resourceName,
        string status,
        int timeoutSeconds,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets terminal information for a resource.
    /// </summary>
    /// <param name="resourceName">The resource name.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Terminal information for the resource.</returns>
    Task<GetTerminalInfoResponse> GetTerminalInfoAsync(
        string resourceName,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists every <c>WithTerminal</c>-enabled resource in the AppHost. Returns an empty list when
    /// no resource is configured. Each entry includes per-replica current grid size and attached
    /// peer details (when <see cref="TerminalSummary.IsHostReachable"/> is true). Backs
    /// <c>aspire terminal ps</c>. Gated on <see cref="SupportsTerminalsV1"/>; older AppHosts
    /// without this capability return an empty response.
    /// </summary>
    Task<ListTerminalsResponse> ListTerminalsAsync(CancellationToken cancellationToken = default);
}
