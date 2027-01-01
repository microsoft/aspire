// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aspire.Cli.Backchannel;
using Aspire.Cli.Diagnostics;
using Aspire.Cli.Telemetry;
using Aspire.Cli.Tests.TestServices;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using StreamJsonRpc;

namespace Aspire.Cli.Tests.Backchannel;

public class AppHostAuxiliaryBackchannelTests(ITestOutputHelper outputHelper)
{
    [Fact]
    public async Task GetResourceSnapshotsAsync_SendsClientCapabilities()
    {
        using var server = TestAppHostBackchannelServer.Start();
        using var backchannel = await server.ConnectAsync().DefaultTimeout();

        var snapshots = await backchannel.GetResourceSnapshotsAsync(includeHidden: true).DefaultTimeout();

        var snapshot = Assert.Single(snapshots);
        Assert.Equal("api", snapshot.Name);
        Assert.NotNull(server.Target.GetResourcesRequest);
        Assert.Contains(AuxiliaryBackchannelCapabilities.V3, server.Target.GetResourcesRequest.ClientCapabilities);
        Assert.Contains(AuxiliaryBackchannelCapabilities.ResourceSnapshotVersions_V1, server.Target.GetResourcesRequest.ClientCapabilities);
    }

    [Fact]
    public async Task WatchResourceSnapshotsAsync_SendsClientCapabilities()
    {
        using var server = TestAppHostBackchannelServer.Start();
        using var backchannel = await server.ConnectAsync().DefaultTimeout();

        using var watchCancellation = new CancellationTokenSource();
        await using var enumerator = backchannel.WatchResourceSnapshotsAsync(includeHidden: true, watchCancellation.Token).GetAsyncEnumerator();

        Assert.True(await enumerator.MoveNextAsync().DefaultTimeout());
        await watchCancellation.CancelAsync();

        var resource = enumerator.Current;
        Assert.Equal("api", resource.Name);
        Assert.NotNull(server.Target.WatchResourcesRequest);
        Assert.Contains(AuxiliaryBackchannelCapabilities.V3, server.Target.WatchResourcesRequest.ClientCapabilities);
        Assert.Contains(AuxiliaryBackchannelCapabilities.ResourceSnapshotVersions_V1, server.Target.WatchResourcesRequest.ClientCapabilities);
    }

    [Fact]
    public async Task ConnectAsync_WhenResourceSnapshotVersionsCapabilityAdvertised_SupportsVersions()
    {
        using var server = TestAppHostBackchannelServer.Start();
        using var backchannel = await server.ConnectAsync().DefaultTimeout();

        Assert.True(backchannel.SupportsResourceSnapshotVersionsV1);
    }

    [Fact]
    public async Task ConnectAsync_ReceivesResourceCommandFileUploadLimit()
    {
        using var server = TestAppHostBackchannelServer.Start();
        server.Target.Capabilities = [AuxiliaryBackchannelCapabilities.V1, AuxiliaryBackchannelCapabilities.ResourceCommandFiles_V1];
        server.Target.MaxResourceCommandFileUploadSize = 1234;
        using var backchannel = await server.ConnectAsync().DefaultTimeout();

        Assert.True(backchannel.SupportsResourceCommandFilesV1);
        Assert.Equal(1234, backchannel.MaxResourceCommandFileUploadSize);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecuteResourceCommandAsync_SendsFileSelectionsOnlyWhenAdvertised(bool supportsFileSelections)
    {
        using var server = TestAppHostBackchannelServer.Start();
        server.Target.Capabilities = supportsFileSelections
            ? [AuxiliaryBackchannelCapabilities.V1, AuxiliaryBackchannelCapabilities.ResourceCommandFiles_V1, AuxiliaryBackchannelCapabilities.ResourceCommandFileSelections_V1]
            : [AuxiliaryBackchannelCapabilities.V1, AuxiliaryBackchannelCapabilities.ResourceCommandFiles_V1];
        using var backchannel = await server.ConnectAsync().DefaultTimeout();

        await backchannel.ExecuteResourceCommandAsync("api", "import", new ExecuteResourceCommandOptions
        {
            ValidateOnly = true,
            ReturnArgumentInputs = true,
            Arguments = new JsonObject { ["mode"] = "merge" },
            SelectedFileArgumentNames = ["inputFile"]
        }).DefaultTimeout();

        var request = server.Target.CommandRequest;
        Assert.True(request.GetProperty("validateOnly").GetBoolean());
        Assert.True(request.GetProperty("returnArgumentInputs").GetBoolean());
        Assert.Equal("merge", request.GetProperty("arguments").GetProperty("mode").GetString());
        Assert.Equal(supportsFileSelections, request.TryGetProperty("selectedFileArgumentNames", out var names));
        if (supportsFileSelections)
        {
            Assert.Equal("inputFile", Assert.Single(names.EnumerateArray()).GetString());
        }
    }

    [Theory]
    // The released lists. They are literals because they must not change with the constants.
    [InlineData("aux.v1 aux.v2 aux.v3 resource-snapshot-versions.v1", true)] // Native server in 17.0.
    [InlineData("aux.v1 aux.v2 aux.v3 terminals.v1 resource-snapshot-versions.v1", false)] // Managed AppHost in 17.0.
    [InlineData("aux.v1 aux.v2 aux.v3 terminals.v1", false)]
    [InlineData("aux.v1 aux.v2 aux.v3", false)]
    [InlineData("aux.v1", false)]
    // Later AppHosts say so, whatever else they support.
    [InlineData("aux.v1 aux.v2 aux.v3 terminals.v1 resource-snapshot-versions.v1 ordered-console-logs.v1", true)]
    public async Task ConnectAsync_SendsConsoleLogsInOrder_RecognizesNativeAppHosts(string capabilities, bool expected)
    {
        using var server = TestAppHostBackchannelServer.Start();
        server.Target.Capabilities = capabilities.Split(' ');
        using var backchannel = await server.ConnectAsync().DefaultTimeout();

        Assert.Equal(expected, backchannel.SendsConsoleLogsInOrder);
    }

    [Fact]
    public async Task GetTerminalInfoAsync_WhenTerminalsCapabilityMissing_ReturnsUnavailableWithoutCallingRpc()
    {
        // Terminals_V1 is absent from the server capabilities. The
        // TestAppHostRpcTarget also deliberately exposes no GetTerminalInfoAsync
        // method, so if the production capability gate is ever removed the call
        // would route to JsonRpc and fail with RemoteMethodNotFoundException —
        // i.e. this test would fail loudly the right way.
        using var server = TestAppHostBackchannelServer.Start();
        using var backchannel = await server.ConnectAsync().DefaultTimeout();

        var response = await backchannel.GetTerminalInfoAsync("frontend").DefaultTimeout();

        Assert.False(response.IsAvailable);
        Assert.Null(response.Replicas);
    }

    [Fact]
    public async Task ListTerminalsAsync_WhenTerminalsCapabilityMissing_ReturnsEmptyWithoutCallingRpc()
    {
        // See GetTerminalInfoAsync_WhenTerminalsCapabilityMissing_*: the server
        // exposes no ListTerminalsAsync handler, so reaching the RPC would
        // throw RemoteMethodNotFoundException. The capability gate must
        // short-circuit before that happens.
        using var server = TestAppHostBackchannelServer.Start();
        using var backchannel = await server.ConnectAsync().DefaultTimeout();

        var response = await backchannel.ListTerminalsAsync().DefaultTimeout();

        Assert.Empty(response.ResourceTerminals);
        Assert.Empty(response.AppHostTerminals);
    }

    [Fact]
    public async Task GetDashboardUrlsAsync_WhenRpcMissing_ReturnsNullWithoutRetainingLogFile()
    {
        // Older AppHosts don't expose GetDashboardUrlsAsync, and neither does the test target. Polling commands
        // such as `aspire ps` call it on every run, so the expected fallback must not keep the run's log.
        using var workspace = new TemporaryWorkspace(outputHelper, Directory.CreateTempSubdirectory("dashboard-urls-"));
        var fileLoggerProvider = new FileLoggerProvider(
            Path.Combine(workspace.WorkspaceRoot.FullName, "cli.log"), logsDirectory: null, new TestStartupErrorWriter(), isAutomaticLog: true);
        using var loggerFactory = LoggerFactory.Create(builder => builder.SetMinimumLevel(LogLevel.Trace).AddProvider(fileLoggerProvider));
        using var server = TestAppHostBackchannelServer.Start();
        using var backchannel = await server.ConnectAsync(loggerFactory.CreateLogger<AppHostAuxiliaryBackchannel>()).DefaultTimeout();

        Assert.Null(await backchannel.GetDashboardUrlsAsync().DefaultTimeout());

        Program.FinalizeCliLog(fileLoggerProvider, discardRequested: true, CancellationToken.None);
        Assert.False(File.Exists(fileLoggerProvider.LogFilePath));
    }

    [Theory]
    [InlineData(nameof(TestAppHostRpcTarget.GetAppHostInformationAsync))]
    [InlineData(nameof(TestAppHostRpcTarget.GetCapabilitiesAsync))]
    public async Task ConnectAsync_WhenHandshakeRpcStalls_TimesOutAndDisposesConnection(string stalledMethod)
    {
        using var server = TestAppHostBackchannelServer.Start(stalledMethod);

        var connectTask = server.ConnectAsync(TimeSpan.FromSeconds(3));
        await server.WaitForStalledMethodEntryAsync().DefaultTimeout();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connectTask).DefaultTimeout();
        await server.WaitForClientDisconnectAsync().DefaultTimeout();
    }

    [Fact]
    public async Task StopAppHostAndWaitForResourceCleanupAsync_WhenAppHostWithholdsResponse_StopsWaitingWhenCanceled()
    {
        using var server = TestAppHostBackchannelServer.Start(nameof(TestAppHostRpcTarget.StopAsync));
        using var backchannel = await server.ConnectAsync().DefaultTimeout();
        using var cancellation = new CancellationTokenSource();

        var stopTask = backchannel.StopAppHostAndWaitForResourceCleanupAsync(cancellation.Token);
        await server.WaitForStalledMethodEntryAsync().DefaultTimeout();
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stopTask).DefaultTimeout();
    }

    [Fact]
    public async Task StopAppHostAndWaitForResourceCleanupAsync_WhenBackchannelDisposed_ReportsRequestNotSent()
    {
        using var server = TestAppHostBackchannelServer.Start();
        var backchannel = await server.ConnectAsync().DefaultTimeout();
        backchannel.Dispose();

        var exception = await Assert.ThrowsAsync<AppHostRequestNotSentException>(() => backchannel.StopAppHostAndWaitForResourceCleanupAsync()).DefaultTimeout();

        Assert.IsType<ObjectDisposedException>(exception.InnerException);
    }

    private sealed class TestAppHostBackchannelServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly List<IDisposable> _disposables = [];
        private readonly TaskCompletionSource _clientDisconnected = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private TestAppHostBackchannelServer(string? stalledMethod)
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            Target = new TestAppHostRpcTarget(stalledMethod);
        }

        public TestAppHostRpcTarget Target { get; }

        public static TestAppHostBackchannelServer Start(string? stalledMethod = null)
        {
            var server = new TestAppHostBackchannelServer(stalledMethod);
            server._listener.Start();

            return server;
        }

        public Task<AppHostAuxiliaryBackchannel> ConnectAsync() => ConnectAsyncCore(handshakeTimeout: null, NullLogger.Instance);

        public Task<AppHostAuxiliaryBackchannel> ConnectAsync(ILogger logger) => ConnectAsyncCore(handshakeTimeout: null, logger);

        public Task<AppHostAuxiliaryBackchannel> ConnectAsync(TimeSpan handshakeTimeout) => ConnectAsyncCore(handshakeTimeout, NullLogger.Instance);

        private async Task<AppHostAuxiliaryBackchannel> ConnectAsyncCore(TimeSpan? handshakeTimeout, ILogger logger)
        {
            var clientSocket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            var acceptTask = _listener.AcceptSocketAsync();
            await clientSocket.ConnectAsync((IPEndPoint)_listener.LocalEndpoint).DefaultTimeout();
            var serverSocket = await acceptTask.DefaultTimeout();
            var serverStream = new NetworkStream(serverSocket, ownsSocket: true);
            var messageHandler = new HeaderDelimitedMessageHandler(serverStream, serverStream, BackchannelJsonSerializerContext.CreateRpcMessageFormatter());
            var rpc = new JsonRpc(messageHandler, Target);
            rpc.Disconnected += (_, _) => _clientDisconnected.TrySetResult();
            rpc.StartListening();
            _disposables.Add(rpc);
            _disposables.Add(messageHandler);
            _disposables.Add(serverStream);

            if (handshakeTimeout is { } timeout)
            {
                return await AppHostAuxiliaryBackchannel.CreateFromSocketAsync(new TestAppHostSocket("socket.hash1"), isInScope: true, logger, new ProfilingTelemetry(new ConfigurationBuilder().Build()), clientSocket, timeout, CancellationToken.None).DefaultTimeout();
            }

            return await AppHostAuxiliaryBackchannel.CreateFromSocketAsync(new TestAppHostSocket("socket.hash1"), isInScope: true, logger, new ProfilingTelemetry(new ConfigurationBuilder().Build()), clientSocket, CancellationToken.None).DefaultTimeout();
        }

        public Task WaitForClientDisconnectAsync() => _clientDisconnected.Task;

        public Task WaitForStalledMethodEntryAsync() => Target.WaitForStalledMethodEntryAsync();

        public void Dispose()
        {
            Target.ReleaseStall();

            foreach (var disposable in _disposables)
            {
                disposable.Dispose();
            }

            _listener.Stop();
        }
    }

    private sealed class TestAppHostRpcTarget
    {
        private readonly int _processId = Environment.ProcessId;
        private readonly string? _stalledMethod;
        private readonly TaskCompletionSource _stalledMethodEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _releaseStall = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string[] Capabilities { get; set; } =
        [
            AuxiliaryBackchannelCapabilities.V1,
            AuxiliaryBackchannelCapabilities.V2,
            AuxiliaryBackchannelCapabilities.ResourceSnapshotVersions_V1,
            AuxiliaryBackchannelCapabilities.StopResourceCleanup_V1
        ];
        public long? MaxResourceCommandFileUploadSize { get; set; }

        public TestAppHostRpcTarget(string? stalledMethod)
        {
            _stalledMethod = stalledMethod;
        }

        public GetResourcesRequest? GetResourcesRequest { get; private set; }

        public WatchResourcesRequest? WatchResourcesRequest { get; private set; }

        public JsonElement CommandRequest { get; private set; }

        public Task<ExecuteResourceCommandResponse> ExecuteResourceCommandAsync(JsonElement request)
        {
            CommandRequest = request.Clone();
            return Task.FromResult(new ExecuteResourceCommandResponse { Success = true });
        }

        public async Task<AppHostInformation> GetAppHostInformationAsync(CancellationToken cancellationToken = default)
        {
            _ = cancellationToken;
            await StallIfRequestedAsync(nameof(GetAppHostInformationAsync));

            return new AppHostInformation
            {
                AppHostPath = "/path/to/AppHost.csproj",
                ProcessId = _processId
            };
        }

        public async Task<GetCapabilitiesResponse> GetCapabilitiesAsync(GetCapabilitiesRequest? request = null, CancellationToken cancellationToken = default)
        {
            _ = request;
            _ = cancellationToken;
            await StallIfRequestedAsync(nameof(GetCapabilitiesAsync));

            return new GetCapabilitiesResponse
            {
                Capabilities = Capabilities,
                MaxResourceCommandFileUploadSize = MaxResourceCommandFileUploadSize
            };
        }

        public Task<GetResourcesResponse> GetResourcesAsync(GetResourcesRequest? request = null, CancellationToken cancellationToken = default)
        {
            _ = cancellationToken;
            GetResourcesRequest = request;

            return Task.FromResult(new GetResourcesResponse
            {
                Resources = [CreateResourceSnapshot()]
            });
        }

        public async IAsyncEnumerable<ResourceSnapshot> WatchResourcesAsync(WatchResourcesRequest? request = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            WatchResourcesRequest = request;
            yield return CreateResourceSnapshot();
            await Task.CompletedTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        public async Task<StopAppHostResponse> StopAsync(StopAppHostRequest? request = null, CancellationToken cancellationToken = default)
        {
            _ = request;
            _ = cancellationToken;

            // A stalled stop ignores the cancellation notification, modeling an AppHost that never replies.
            await StallIfRequestedAsync(nameof(StopAsync));

            return new StopAppHostResponse { ResourcesCleanedUp = true };
        }

        private static ResourceSnapshot CreateResourceSnapshot() =>
            new()
            {
                Name = "api",
                ResourceType = "Project"
            };

        public void ReleaseStall() => _releaseStall.TrySetResult();

        public Task WaitForStalledMethodEntryAsync() => _stalledMethodEntered.Task;

        private Task StallIfRequestedAsync(string method)
        {
            if (_stalledMethod != method)
            {
                return Task.CompletedTask;
            }

            _stalledMethodEntered.TrySetResult();
            return _releaseStall.Task;
        }
    }
}
