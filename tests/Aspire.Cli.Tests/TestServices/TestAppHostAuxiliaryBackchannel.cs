// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aspire.Cli.Backchannel;
using Aspire.Hosting.Backchannel;
using ModelContextProtocol.Protocol;

namespace Aspire.Cli.Tests.TestServices;

/// <summary>
/// A test implementation of IAppHostAuxiliaryBackchannel for unit testing.
/// </summary>
internal sealed class TestAppHostAuxiliaryBackchannel : IAppHostAuxiliaryBackchannel
{
    private int _getResourceSnapshotsCallCount;
    private int _getLaunchGroupsCallCount;
    private int _getDashboardUrlsCallCount;
    private int _lastGetResourceSnapshotsIncludeHidden = -1;
    private int _disposeCallCount;

    public string Hash { get; set; } = "test-hash";

    private IAppHostSocket _socket = new TestAppHostSocket("/tmp/test.sock");

    public IAppHostSocket Socket
    {
        get => _socket;
        set => _socket = value;
    }
    public string SocketPath
    {
        get => Socket.SocketPath;
        set => Socket = new TestAppHostSocket(value);
    }
    public AppHostInformation? AppHostInfo { get; set; }
    public bool IsInScope { get; set; } = true;
    public DateTimeOffset ConnectedAt { get; set; } = DateTimeOffset.UtcNow;
    public bool SupportsV2 { get; set; } = true;
    public bool SupportsV3 { get; set; }
    public bool SupportsTerminalsV1 { get; set; } = true;
    public bool SupportsResourceSnapshotVersionsV1 { get; set; }
    public bool SupportsLaunchGroupsV1 { get; set; }
    public bool SupportsStopResourceCleanupV1 { get; set; } = true;

    /// <summary>
    /// Gets or sets the resource snapshots to return from GetResourceSnapshotsAsync and WatchResourceSnapshotsAsync.
    /// </summary>
    public List<ResourceSnapshot> ResourceSnapshots { get; set; } = [];

    /// <summary>
    /// Gets or sets the dashboard URLs state to return from GetDashboardUrlsAsync.
    /// </summary>
    public DashboardUrlsState? DashboardUrlsState { get; set; }
    public Func<CancellationToken, Task<DashboardUrlsState?>>? GetDashboardUrlsHandler { get; set; }

    /// <summary>
    /// Gets or sets the AppHost info response to return from GetAppHostInfoV2Async.
    /// </summary>
    public GetAppHostInfoResponse? AppHostInfoResponse { get; set; }
    public Func<CancellationToken, Task<GetAppHostInfoResponse?>>? GetAppHostInfoV2Handler { get; set; }

    public WaitForAppHostReadyResponse? WaitForAppHostReadyResponse { get; set; }
    public Func<CancellationToken, Task<WaitForAppHostReadyResponse?>>? WaitForAppHostReadyHandler { get; set; }

    public GetLaunchGroupsResponse? LaunchGroupsResponse { get; set; }
    public Func<CancellationToken, Task<GetLaunchGroupsResponse?>>? GetLaunchGroupsHandler { get; set; }
    public int GetLaunchGroupsCallCount => Volatile.Read(ref _getLaunchGroupsCallCount);
    public int GetDashboardUrlsCallCount => Volatile.Read(ref _getDashboardUrlsCallCount);

    /// <summary>
    /// Gets or sets whether the fake AppHost advertises the resource inventory capability. When it does,
    /// WaitForResourcesInitializedAsync awaits <see cref="WaitForResourcesInitializedHandler"/> if set.
    /// </summary>
    public bool SupportsResourceInventoryV1 { get; set; }
    public Func<CancellationToken, Task>? WaitForResourcesInitializedHandler { get; set; }

    /// <summary>
    /// Gets or sets the log lines to return from GetResourceLogsAsync.
    /// </summary>
    public List<ResourceLogLine> LogLines { get; set; } = [];

    /// <summary>
    /// Gets or sets the result to return from StopAppHostAsync.
    /// </summary>
    public bool StopAppHostResult { get; set; } = true;

    private int _stopAppHostCallCount;
    public int StopAppHostCallCount => Volatile.Read(ref _stopAppHostCallCount);
    public Func<CancellationToken, Task<bool>>? StopAppHostHandler { get; set; }

    private int _stopAppHostAndWaitForResourceCleanupCallCount;
    public int StopAppHostAndWaitForResourceCleanupCallCount => Volatile.Read(ref _stopAppHostAndWaitForResourceCleanupCallCount);

    /// <summary>
    /// Gets or sets the handler for StopAppHostAndWaitForResourceCleanupAsync. By default the teardown is confirmed.
    /// </summary>
    public Func<CancellationToken, Task<bool>>? StopAppHostAndWaitForResourceCleanupHandler { get; set; }

    /// <summary>
    /// Gets or sets the function to call when CallResourceMcpToolAsync is invoked.
    /// </summary>
    public Func<string, string, IReadOnlyDictionary<string, JsonElement>?, CancellationToken, Task<CallToolResult>>? CallResourceMcpToolHandler { get; set; }

    /// <summary>
    /// Gets or sets the function to call when GetResourceSnapshotsAsync is invoked.
    /// If null, returns the ResourceSnapshots list.
    /// </summary>
    public Func<CancellationToken, Task<List<ResourceSnapshot>>>? GetResourceSnapshotsHandler { get; set; }

    /// <summary>
    /// Gets the number of snapshot requests made through this backchannel.
    /// </summary>
    public int GetResourceSnapshotsCallCount => Volatile.Read(ref _getResourceSnapshotsCallCount);
    public int DisposeCallCount => Volatile.Read(ref _disposeCallCount);

    /// <summary>
    /// Gets the include-hidden value from the latest snapshot request.
    /// </summary>
    public bool? LastGetResourceSnapshotsIncludeHidden => Volatile.Read(ref _lastGetResourceSnapshotsIncludeHidden) switch
    {
        0 => false,
        1 => true,
        _ => null
    };

    /// <summary>
    /// Gets or sets the function to call when WatchResourceSnapshotsAsync is invoked.
    /// If null, yields the ResourceSnapshots list.
    /// </summary>
    public Func<bool, CancellationToken, IAsyncEnumerable<ResourceSnapshot>>? WatchResourceSnapshotsHandler { get; set; }

    /// <summary>
    /// Gets or sets the function to call when GetResourceLogsAsync is invoked.
    /// If null, yields the LogLines list.
    /// </summary>
    public Func<string?, bool, CancellationToken, IAsyncEnumerable<ResourceLogLine>>? GetResourceLogsHandler { get; set; }

    /// <summary>
    /// Gets or sets the function to call when GetConsoleLogsAsync is invoked.
    /// If null, falls back to GetResourceLogsAsync.
    /// </summary>
    public Func<GetConsoleLogsRequest, CancellationToken, IAsyncEnumerable<ResourceLogLine>>? GetConsoleLogsHandler { get; set; }

    /// <summary>
    /// Gets or sets the function to call when GetConsoleLogBatchesAsync is invoked.
    /// If null, falls back to GetConsoleLogsAsync or GetResourceLogsAsync.
    /// </summary>
    public Func<GetConsoleLogsRequest, CancellationToken, IAsyncEnumerable<ResourceLogBatch>>? GetConsoleLogBatchesHandler { get; set; }

    public Task<DashboardUrlsState?> GetDashboardUrlsAsync(CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _getDashboardUrlsCallCount);
        Interlocked.Increment(ref _dashboardInfoRequestCount);
        return GetDashboardUrlsHandler?.Invoke(cancellationToken) ?? Task.FromResult(DashboardUrlsState);
    }

    public Task<GetAppHostInfoResponse?> GetAppHostInfoV2Async(CancellationToken cancellationToken = default)
    {
        if (GetAppHostInfoV2Handler is not null)
        {
            return GetAppHostInfoV2Handler(cancellationToken);
        }

        if (AppHostInfoResponse is not null)
        {
            return Task.FromResult<GetAppHostInfoResponse?>(AppHostInfoResponse);
        }

        if (AppHostInfo is null)
        {
            return Task.FromResult<GetAppHostInfoResponse?>(null);
        }

        return Task.FromResult<GetAppHostInfoResponse?>(new GetAppHostInfoResponse
        {
            Pid = AppHostInfo.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            AspireHostVersion = "unknown",
            AppHostPath = AppHostInfo.AppHostPath,
            CliProcessId = AppHostInfo.CliProcessId,
            StartedAt = AppHostInfo.StartedAt,
            CliLogFilePath = AppHostInfo.CliLogFilePath
        });
    }

    public Task<WaitForAppHostReadyResponse?> WaitForAppHostReadyAsync(CancellationToken cancellationToken = default)
    {
        if (!SupportsV3)
        {
            return Task.FromResult<WaitForAppHostReadyResponse?>(null);
        }

        if (WaitForAppHostReadyHandler is not null)
        {
            return WaitForAppHostReadyHandler(cancellationToken);
        }

        return Task.FromResult(WaitForAppHostReadyResponse);
    }

    public Task<GetLaunchGroupsResponse?> GetLaunchGroupsAsync(CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _getLaunchGroupsCallCount);
        return GetLaunchGroupsHandler?.Invoke(cancellationToken) ?? Task.FromResult(LaunchGroupsResponse);
    }

    public async Task<bool> WaitForResourcesInitializedAsync(CancellationToken cancellationToken = default)
    {
        if (!SupportsResourceInventoryV1)
        {
            return false;
        }

        if (WaitForResourcesInitializedHandler is not null)
        {
            await WaitForResourcesInitializedHandler(cancellationToken).ConfigureAwait(false);
        }

        return true;
    }

    public Task<List<ResourceSnapshot>> GetResourceSnapshotsAsync(bool includeHidden, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _getResourceSnapshotsCallCount);
        Interlocked.Exchange(ref _lastGetResourceSnapshotsIncludeHidden, includeHidden ? 1 : 0);

        if (GetResourceSnapshotsHandler is not null)
        {
            return GetResourceSnapshotsHandler(cancellationToken);
        }

        var snapshots = includeHidden
            ? ResourceSnapshots
            : ResourceSnapshots.Where(s => !ResourceSnapshotMapper.IsHiddenResource(s)).ToList();
        return Task.FromResult(snapshots);
    }

    public async IAsyncEnumerable<ResourceSnapshot> WatchResourceSnapshotsAsync(bool includeHidden, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (WatchResourceSnapshotsHandler is not null)
        {
            await foreach (var snapshot in WatchResourceSnapshotsHandler(includeHidden, cancellationToken).WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                yield return snapshot;
            }
            yield break;
        }

        foreach (var snapshot in ResourceSnapshots)
        {
            if (!includeHidden && ResourceSnapshotMapper.IsHiddenResource(snapshot))
            {
                continue;
            }

            yield return snapshot;
        }
        await Task.CompletedTask;
    }

    public async IAsyncEnumerable<ResourceLogLine> GetResourceLogsAsync(
        string? resourceName = null,
        bool follow = false,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (GetResourceLogsHandler is not null)
        {
            await foreach (var line in GetResourceLogsHandler(resourceName, follow, cancellationToken).WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                yield return line;
            }
            yield break;
        }

        var lines = resourceName is null
            ? LogLines
            : LogLines.Where(l => string.Equals(l.ResourceName, resourceName, StringComparison.OrdinalIgnoreCase)
                                || l.ResourceName.StartsWith(resourceName + "-", StringComparison.OrdinalIgnoreCase));

        foreach (var line in lines)
        {
            yield return line;
        }
        await Task.CompletedTask;
    }

    public async IAsyncEnumerable<ResourceLogLine> GetConsoleLogsAsync(
        GetConsoleLogsRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var logLines = SupportsV2 && GetConsoleLogsHandler is not null
            ? GetConsoleLogsHandler(request, cancellationToken)
            : GetResourceLogsAsync(request.ResourceName, request.Follow, cancellationToken);

        await foreach (var line in logLines.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            yield return line;
        }
    }

    public async IAsyncEnumerable<ResourceLogBatch> GetConsoleLogBatchesAsync(
        GetConsoleLogsRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (SupportsV3 && GetConsoleLogBatchesHandler is not null)
        {
            await foreach (var batch in GetConsoleLogBatchesHandler(request, cancellationToken).WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                yield return batch;
            }
            yield break;
        }

        var logLines = request.ResourceName is null && !SupportsV3
            ? GetResourceLogsAsync(resourceName: null, follow: request.Follow, cancellationToken)
            : GetConsoleLogsAsync(request, cancellationToken);

        var maxBatchSize = request.Follow ? 1 : 256;
        var lines = new List<ResourceLogLine>(maxBatchSize);
        await foreach (var line in logLines.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            lines.Add(line);

            if (lines.Count == maxBatchSize)
            {
                yield return new ResourceLogBatch { Lines = lines.ToArray() };
                lines.Clear();
            }
        }

        if (lines.Count > 0)
        {
            yield return new ResourceLogBatch { Lines = lines.ToArray() };
        }
    }

    public Task<bool> StopAppHostAsync(CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _stopAppHostCallCount);
        return StopAppHostHandler?.Invoke(cancellationToken) ?? Task.FromResult(StopAppHostResult);
    }

    public Task<bool> StopAppHostAndWaitForResourceCleanupAsync(CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _stopAppHostAndWaitForResourceCleanupCallCount);
        return StopAppHostAndWaitForResourceCleanupHandler?.Invoke(cancellationToken) ?? Task.FromResult(true);
    }

    /// <summary>
    /// Gets or sets the result to return from ExecuteResourceCommandAsync.
    /// </summary>
    public ExecuteResourceCommandResponse ExecuteResourceCommandResult { get; set; } = new ExecuteResourceCommandResponse { Success = true };

    public JsonNode? ExecuteResourceCommandArguments { get; private set; }

    public ExecuteResourceCommandOptions? ExecuteResourceCommandOptions { get; private set; }

    public int ExecuteResourceCommandCallCount { get; private set; }

    public Task<ExecuteResourceCommandResponse> ExecuteResourceCommandAsync(
        string resourceName,
        string commandName,
        ExecuteResourceCommandOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ExecuteResourceCommandCallCount++;
        ExecuteResourceCommandOptions = options;
        ExecuteResourceCommandArguments = options?.Arguments;
        return Task.FromResult(ExecuteResourceCommandResult);
    }

    /// <summary>
    /// Gets or sets the result to return from WaitForResourceAsync.
    /// </summary>
    public WaitForResourceResponse WaitForResourceResult { get; set; } = new WaitForResourceResponse { Success = true, State = "Running" };

    /// <summary>
    /// Gets or sets the function invoked by WaitForResourceAsync.
    /// </summary>
    public Func<string, string, int, CancellationToken, Task<WaitForResourceResponse>>? WaitForResourceHandler { get; set; }

    public Task<WaitForResourceResponse> WaitForResourceAsync(
        string resourceName,
        string status,
        int timeoutSeconds,
        CancellationToken cancellationToken = default)
    {
        if (WaitForResourceHandler is not null)
        {
            return WaitForResourceHandler(resourceName, status, timeoutSeconds, cancellationToken);
        }

        return Task.FromResult(WaitForResourceResult);
    }

    public Task<CallToolResult> CallResourceMcpToolAsync(
        string resourceName,
        string toolName,
        IReadOnlyDictionary<string, JsonElement>? arguments,
        CancellationToken cancellationToken = default)
    {
        if (CallResourceMcpToolHandler is not null)
        {
            return CallResourceMcpToolHandler(resourceName, toolName, arguments, cancellationToken);
        }

        return Task.FromResult(new CallToolResult
        {
            Content = [new TextContentBlock { Text = $"Mock result for {resourceName}/{toolName}" }]
        });
    }

    /// <summary>
    /// Gets or sets the dashboard info response to return from GetDashboardInfoV2Async. When it is null, the response is
    /// built from <see cref="DashboardUrlsState"/>, as the real backchannel does for an AppHost without the v2 API.
    /// </summary>
    public GetDashboardInfoResponse? DashboardInfoResponse { get; set; }

    /// <summary>
    /// Gets or sets a handler that replaces GetDashboardInfoV2Async, for example to simulate an AppHost that never replies.
    /// </summary>
    public Func<CancellationToken, Task<GetDashboardInfoResponse?>>? GetDashboardInfoV2Handler { get; set; }

    /// <summary>
    /// Gets the number of times GetDashboardInfoV2Async or GetDashboardUrlsAsync was called.
    /// </summary>
    public int DashboardInfoRequestCount => _dashboardInfoRequestCount;
    private int _dashboardInfoRequestCount;

    public async Task<GetDashboardInfoResponse?> GetDashboardInfoV2Async(CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _dashboardInfoRequestCount);
        if (GetDashboardInfoV2Handler is not null)
        {
            return await GetDashboardInfoV2Handler(cancellationToken).ConfigureAwait(false);
        }

        if (DashboardInfoResponse is not null)
        {
            return DashboardInfoResponse;
        }

        // Mirror AppHostAuxiliaryBackchannel's v1 fallback: build the response from the dashboard URLs, without the
        // API URL and token that only the v2 API provides.
        var urlsState = await (GetDashboardUrlsHandler?.Invoke(cancellationToken) ?? Task.FromResult(DashboardUrlsState)).ConfigureAwait(false);
        if (urlsState is null)
        {
            return null;
        }

        string?[] urls = [urlsState.BaseUrlWithLoginToken, urlsState.CodespacesUrlWithLoginToken];
        return new GetDashboardInfoResponse
        {
            DashboardUrls = [.. urls.OfType<string>().Where(url => url.Length > 0)],
            IsHealthy = urlsState.DashboardHealthy
        };
    }

    /// <summary>
    /// Gets or sets the terminal info response to return from GetTerminalInfoAsync.
    /// </summary>
    public GetTerminalInfoResponse TerminalInfoResponse { get; set; } = new GetTerminalInfoResponse { IsAvailable = false };

    public Func<string, CancellationToken, Task<GetTerminalInfoResponse>>? GetTerminalInfoHandler { get; set; }

    public Task<GetTerminalInfoResponse> GetTerminalInfoAsync(string resourceName, CancellationToken cancellationToken = default)
    {
        if (GetTerminalInfoHandler is not null)
        {
            return GetTerminalInfoHandler(resourceName, cancellationToken);
        }

        return Task.FromResult(TerminalInfoResponse);
    }

    /// <summary>
    /// Gets or sets the response returned by ListTerminalsAsync. Defaults to an empty list so
    /// existing tests that don't care about the new RPC don't have to set anything.
    /// </summary>
    public ListTerminalsResponse ListTerminalsResponse { get; set; } = new ListTerminalsResponse { ResourceTerminals = [], AppHostTerminals = [] };

    public Task<ListTerminalsResponse> ListTerminalsAsync(CancellationToken cancellationToken = default)
    {
        return Task.FromResult(ListTerminalsResponse);
    }

    public void Dispose()
    {
        Interlocked.Increment(ref _disposeCallCount);
    }
}
