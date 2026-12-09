// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

extern alias RemoteHost;

using System.IO.Pipes;
using System.Net.Sockets;
using System.Text.Json;
using Aspire.Hosting.RemoteHost.Ats;
using Aspire.Hosting.RemoteHost.Diagnostics;
using Aspire.Shared.Tests;
using Aspire.Tests.Utils;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using StreamJsonRpc;
using Xunit;
// Aspire.Hosting and Aspire.Hosting.RemoteHost both compile the shared process primitives as internal
// types visible to this project; the aliases select RemoteHost's copies.
using ChildProcessFactory = RemoteHost::Aspire.Shared.ChildProcessFactory;
using IChildProcessFactory = RemoteHost::Aspire.Shared.IChildProcessFactory;

namespace Aspire.Hosting.RemoteHost.Tests;

public sealed class JsonRpcAuthenticationTests(ITestOutputHelper outputHelper)
{
    public static TheoryData<string, object?[]> ProtectedMethods => new()
    {
        { "cancelToken", ["ct_missing"] },
        { "invokeCapability", ["test-capability", null] },
        { "registerAsIntegrationHost", ["registration"] },
        { "invokeGuestCallback", ["callback", null] },
        { "getCapabilities", [] },
        { "generateCode", ["TypeScript"] },
        { "scaffoldAppHost", ["TypeScript", "/tmp/apphost", "AppHost"] },
        { "detectAppHostType", ["/tmp/apphost"] },
        { "getRuntimeSpec", ["TypeScript"] }
    };

    [Fact]
    public async Task Ping_DoesNotRequireAuthentication()
    {
        using var workspace = CreateSocketWorkspace();
        await using var server = await RemoteHostTestServer.StartAsync(workspace, existingDirectory: true);
        await using var client = await server.ConnectAsync();

        var result = await client.InvokeAsync<string>("ping");

        Assert.Equal("pong", result);
    }

    [Theory]
    [MemberData(nameof(ProtectedMethods))]
    public async Task ProtectedMethods_RequireAuthentication(string methodName, object?[] arguments)
    {
        using var workspace = CreateSocketWorkspace();
        await using var server = await RemoteHostTestServer.StartAsync(workspace, existingDirectory: true);
        await using var client = await server.ConnectAsync();

        var ex = await Assert.ThrowsAsync<RemoteInvocationException>(
            () => client.InvokeAsync<JsonElement?>(methodName, arguments));

        Assert.Contains("Client must authenticate before invoking AppHost RPC methods.", ex.Message);
    }

    [Fact]
    public async Task FailedAuthentication_ClosesConnection_AndPreventsFurtherCalls()
    {
        using var workspace = CreateSocketWorkspace();
        await using var server = await RemoteHostTestServer.StartAsync(workspace, existingDirectory: true);
        await using var client = await server.ConnectAsync();

        Assert.Equal("pong", await client.InvokeAsync<string>("ping"));

        await AssertRejectedAuthenticationAsync(client);
        await RemoteHostTestServer.WaitForDisconnectAsync(client);

        await Assert.ThrowsAnyAsync<Exception>(() => client.InvokeAsync<string>("ping"));
        await Assert.ThrowsAnyAsync<Exception>(() => client.InvokeAsync<bool>("cancelToken", ["ct_missing"]));
    }

    private static async Task AssertRejectedAuthenticationAsync(JsonRpcClientHandle client)
    {
        try
        {
            var authenticated = await client.InvokeAsync<bool>("authenticate", ["wrong-token"]);
            Assert.False(authenticated);
        }
        catch (ConnectionLostException)
        {
            // The server closes the connection immediately after rejecting the token, so the client may observe
            // the disconnect before it receives the boolean response.
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SocketPermissions_AreRestrictedBeforeServingClients(bool existingDirectory)
    {
        using var workspace = CreateSocketWorkspace();
        await using var server = await RemoteHostTestServer.StartAsync(workspace, existingDirectory);
        await using var client = await server.ConnectAsync();

        Assert.Equal("pong", await client.InvokeAsync<string>("ping"));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                File.GetUnixFileMode(Path.GetDirectoryName(server.SocketPath)!));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite,
                File.GetUnixFileMode(server.SocketPath));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectedSocketDirectory_DoesNotDeleteExistingFileOnDispose(bool symbolicLink)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var target = workspace.CreateDirectory("target");
        File.SetUnixFileMode(target.FullName,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.OtherRead);
        var originalMode = File.GetUnixFileMode(target.FullName);
        var existingFile = Path.Combine(target.FullName, "rpc.sock");
        await File.WriteAllTextAsync(existingFile, "not our socket");
        workspace.CreateDirectory(Path.Combine(".aspire", "cli"));
        var link = Path.Combine(workspace.Path, ".aspire", "cli", "bch");
        Directory.CreateSymbolicLink(link, target.FullName);

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["REMOTE_APP_HOST_SOCKET_PATH"] = symbolicLink ? Path.Combine(link, "rpc.sock") : existingFile
        }).Build();
        using var services = new ServiceCollection().BuildServiceProvider();
        using var server = new JsonRpcServer(
            configuration,
            services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<JsonRpcServer>.Instance,
            new RemoteHostProfilingTelemetry(configuration),
            TestTemporaryStorage.Create());

        await server.StartAsync(CancellationToken.None);
        await Assert.ThrowsAsync<IOException>(() => server.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(10)));
        server.Dispose();

        Assert.Equal("not our socket", await File.ReadAllTextAsync(existingFile));
        Assert.Equal(originalMode, File.GetUnixFileMode(target.FullName));
    }

    [Fact]
    public async Task ConnectionSetupFailure_ClosesClientStreamAndLogsError()
    {
        using var workspace = CreateSocketWorkspace();
        var socketPath = OperatingSystem.IsWindows()
            ? $"aspire-remotehost-test-{Guid.NewGuid():N}"
            : Path.Combine(workspace.Path, "rpc", "rpc.sock");
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["REMOTE_APP_HOST_SOCKET_PATH"] = socketPath
        }).Build();
        using var services = new ServiceCollection().BuildServiceProvider();
        var logger = new RecordingLogger<JsonRpcServer>();
        using var server = new JsonRpcServer(
            configuration,
            services.GetRequiredService<IServiceScopeFactory>(),
            logger,
            new RemoteHostProfilingTelemetry(configuration),
            TestTemporaryStorage.Create());

        await server.StartAsync(TestContext.Current.CancellationToken);
        await server.Listening.DefaultTimeout();
        await using var stream = await RemoteHostTestServer.ConnectToServerAsync(socketPath, TestContext.Current.CancellationToken);

        Assert.Equal(0, await stream.ReadAsync(new byte[1], TestContext.Current.CancellationToken).AsTask()
            .WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        var entry = Assert.Single(logger.Entries, entry => entry.Level >= LogLevel.Warning);
        Assert.Equal(LogLevel.Error, entry.Level);
        var error = Assert.IsType<InvalidOperationException>(entry.Exception);
        Assert.Equal($"No service for type '{typeof(RemoteAppHostService).FullName}' has been registered.", error.Message);
        Assert.Matches("^Client [0-9a-f]{8} unexpected error$", entry.Message);

        await server.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Listening_CompletesBeforeFirstConnectionAttempt()
    {
        // Host startup does not wait for BackgroundService.ExecuteAsync to create the endpoint
        // (https://github.com/microsoft/aspire/issues/18840). Repeat to cover that scheduling race.
        for (var i = 0; i < 20; i++)
        {
            using var workspace = CreateSocketWorkspace();
            await using var server = await RemoteHostTestServer.StartAsync(workspace, existingDirectory: true);
            await using var client = await server.ConnectAsync();

            Assert.Equal("pong", await client.InvokeAsync<string>("ping"));
        }
    }

    [Fact]
    public async Task Listening_FaultsWhenServerFailsBeforeListening()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var workspace = CreateSocketWorkspace();
        var blockingFile = Path.Combine(workspace.Path, "not-a-directory");
        await File.WriteAllTextAsync(blockingFile, string.Empty, TestContext.Current.CancellationToken);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["REMOTE_APP_HOST_SOCKET_PATH"] = Path.Combine(blockingFile, "rpc.sock")
        }).Build();
        using var services = new ServiceCollection().BuildServiceProvider();
        using var server = new JsonRpcServer(
            configuration,
            services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<JsonRpcServer>.Instance,
            new RemoteHostProfilingTelemetry(configuration),
            TestTemporaryStorage.Create());

        await server.StartAsync(TestContext.Current.CancellationToken);

        var error = await Assert.ThrowsAnyAsync<IOException>(() => server.Listening.DefaultTimeout());
        Assert.Same(error, await Assert.ThrowsAnyAsync<IOException>(() => server.ExecuteTask!.DefaultTimeout()));
    }

    [Fact]
    public async Task Listening_IsCanceledWhenServerStopsBeforeListening()
    {
        using var workspace = CreateSocketWorkspace();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["REMOTE_APP_HOST_SOCKET_PATH"] = OperatingSystem.IsWindows()
                ? $"aspire-remotehost-test-{Guid.NewGuid():N}"
                : Path.Combine(workspace.Path, "rpc", "rpc.sock")
        }).Build();
        using var services = new ServiceCollection().BuildServiceProvider();
        using var server = new JsonRpcServer(
            configuration,
            services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<JsonRpcServer>.Instance,
            new RemoteHostProfilingTelemetry(configuration),
            TestTemporaryStorage.Create());

        using var stopped = new CancellationTokenSource();
        stopped.Cancel();
        await server.StartAsync(stopped.Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => server.Listening.DefaultTimeout());
    }

    private TemporaryWorkspace CreateSocketWorkspace()
    {
        // The default workspace path includes the assembly name and can exceed Unix socket
        // path limits. Use a short root while retaining TemporaryWorkspace's cleanup retries.
        return new TemporaryWorkspace(outputHelper, Directory.CreateTempSubdirectory());
    }

    private sealed class RemoteHostTestServer : IAsyncDisposable
    {
        private const string RemoteAppHostToken = "ASPIRE_REMOTE_APPHOST_TOKEN";
        private readonly IHost _host;
        private readonly string _socketPath;

        public string SocketPath => _socketPath;

        private RemoteHostTestServer(IHost host, string socketPath)
        {
            _host = host;
            _socketPath = socketPath;
        }

        public static async Task<RemoteHostTestServer> StartAsync(TemporaryWorkspace workspace, bool existingDirectory)
        {
            if (!OperatingSystem.IsWindows() && existingDirectory)
            {
                var directory = Path.Combine(workspace.Path, "rpc");
                Directory.CreateDirectory(directory);
                File.SetUnixFileMode(directory,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            var socketPath = OperatingSystem.IsWindows()
                ? $"aspire-remotehost-test-{Guid.NewGuid():N}"
                : Path.Combine(workspace.Path, "rpc", "rpc.sock");

            var builder = Host.CreateApplicationBuilder();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["REMOTE_APP_HOST_SOCKET_PATH"] = socketPath,
                [RemoteAppHostToken] = "expected-token"
            });

            ConfigureServices(builder.Services);
            builder.ConfigureContainer(new DefaultServiceProviderFactory(new ServiceProviderOptions
            {
                ValidateOnBuild = true,
                ValidateScopes = true
            }));

            var host = builder.Build();
            await host.StartAsync();
            try
            {
                await host.Services.GetServices<IHostedService>().OfType<JsonRpcServer>().Single().Listening.DefaultTimeout();
            }
            catch
            {
                await host.StopAsync();
                host.Dispose();
                throw;
            }

            return new RemoteHostTestServer(host, socketPath);
        }

        public async Task<JsonRpcClientHandle> ConnectAsync()
        {
            var stream = await ConnectToServerAsync(_socketPath, CancellationToken.None);
            var formatter = new SystemTextJsonFormatter();
            var handler = new HeaderDelimitedMessageHandler(stream, stream, formatter);
            var rpc = new JsonRpc(handler);
            rpc.StartListening();

            return new JsonRpcClientHandle(stream, rpc);
        }

        public static async Task WaitForDisconnectAsync(JsonRpcClientHandle client)
        {
            var completedTask = await Task.WhenAny(client.Completion, Task.Delay(TimeSpan.FromSeconds(5)));
            Assert.Same(client.Completion, completedTask);
        }

        public async ValueTask DisposeAsync()
        {
            await _host.StopAsync();
            _host.Dispose();
        }

        private static void ConfigureServices(IServiceCollection services)
        {
            services.AddHostedService<JsonRpcServer>();

            services.AddSingleton<RemoteHostProfilingTelemetry>();
            services.AddSingleton<AssemblyLoader>();
            services.AddSingleton<Aspire.Hosting.RemoteHost.AtsContextFactory>();
            services.AddSingleton(sp => sp.GetRequiredService<Aspire.Hosting.RemoteHost.AtsContextFactory>().GetContext());
            services.AddSingleton<CodeGeneration.CodeGeneratorResolver>();
            services.AddScoped<CodeGeneration.CodeGenerationService>();
            services.AddSingleton<Language.LanguageSupportResolver>();
            services.AddScoped<Language.LanguageService>();

            // CodeGenerationService depends on ExternalCapabilityRegistry + IntegrationHostLauncher
            services.AddSingleton<Ats.ExternalCapabilityRegistry>();
            services.AddSingleton<Language.IntegrationHostLauncher>();
            services.AddSingleton(sp => new Language.IntegrationHostConfiguration(sp.GetRequiredService<IConfiguration>()));
            services.AddSingleton<Language.IntegrationHostProcessLauncher>();
            services.AddSingleton(TestTemporaryStorage.Create());
            services.AddSingleton<IChildProcessFactory, ChildProcessFactory>();
            services.AddSingleton(TimeProvider.System);

            services.AddScoped<JsonRpcAuthenticationState>();
            services.AddScoped<HandleRegistry>();
            services.AddScoped<CancellationTokenRegistry>();
            services.AddScoped<JsonRpcCallbackInvoker>();
            services.AddScoped<ICallbackInvoker>(sp => sp.GetRequiredService<JsonRpcCallbackInvoker>());
            services.AddScoped<Ats.AtsCallbackProxyFactory>();
            services.AddScoped(sp => new Lazy<Ats.AtsCallbackProxyFactory>(() => sp.GetRequiredService<Ats.AtsCallbackProxyFactory>()));
            services.AddScoped<Ats.AtsMarshaller>();
            services.AddScoped<Ats.CapabilityDispatcher>();
            services.AddScoped<RemoteAppHostService>();
        }

        // Callers must first observe JsonRpcServer.Listening, so a single connection attempt is expected to succeed.
        public static async Task<Stream> ConnectToServerAsync(string socketPath, CancellationToken cancellationToken)
        {
            // Bounds the single attempt (including time queued on the thread pool) so a stalled connect fails instead of hanging.
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TestConstants.DefaultTimeoutTimeSpan);

            if (OperatingSystem.IsWindows())
            {
                var pipeClient = new NamedPipeClientStream(".", socketPath, PipeDirection.InOut, PipeOptions.Asynchronous);
                try
                {
                    // A zero timeout makes one attempt instead of polling until the pipe appears.
                    await pipeClient.ConnectAsync(timeout: 0, timeoutCts.Token);
                    return pipeClient;
                }
                catch
                {
                    await pipeClient.DisposeAsync();
                    throw;
                }
            }

            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try
            {
                await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), timeoutCts.Token);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
    }

    private sealed class JsonRpcClientHandle : IAsyncDisposable
    {
        private readonly Stream _stream;
        private readonly JsonRpc _rpc;

        public JsonRpcClientHandle(Stream stream, JsonRpc rpc)
        {
            _stream = stream;
            _rpc = rpc;
        }

        public Task Completion => _rpc.Completion;

        public Task<T> InvokeAsync<T>(string methodName, params object?[] arguments)
            => _rpc.InvokeWithCancellationAsync<T>(methodName, arguments, CancellationToken.None);

        public async ValueTask DisposeAsync()
        {
            _rpc.Dispose();
            await _stream.DisposeAsync();
        }
    }
}
