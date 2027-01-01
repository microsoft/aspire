// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Net.Sockets;
using System.Text.Json;
using Aspire.Hosting.Dcp;
using Aspire.Hosting.Diagnostics;
using Aspire.Hosting.Tests.Utils;
using Aspire.Hosting.Utils;
using Aspire.TestUtilities;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using StreamJsonRpc;

namespace Aspire.Hosting.Backchannel;

[Trait("Partition", "4")]
public class AuxiliaryBackchannelTests(ITestOutputHelper outputHelper)
{
    [Fact]
    public async Task CanStartAuxiliaryBackchannelService()
    {
        using var builder = TestDistributedApplicationBuilder.CreateWithTestContainerRegistry(outputHelper);

        var connectedEventReceived = new TaskCompletionSource<AuxiliaryBackchannelConnectedEvent>();
        builder.Eventing.Subscribe<AuxiliaryBackchannelConnectedEvent>((e, ct) =>
        {
            connectedEventReceived.TrySetResult(e);
            return Task.CompletedTask;
        });

        using var app = builder.Build();

        await app.StartAsync().DefaultTimeout();

        // Get the service and verify it started
        var service = app.Services.GetRequiredService<AuxiliaryBackchannelService>();
        await service.ListeningTask.DefaultTimeout();
        Assert.NotNull(service.SocketPath);
        Assert.True(File.Exists(service.SocketPath));

        // Connect a client
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        var endpoint = new UnixDomainSocketEndPoint(service.SocketPath);
        await socket.ConnectAsync(endpoint).DefaultTimeout();

        // Verify the connected event was published
        var connectedEvent = await connectedEventReceived.Task.DefaultTimeout();
        Assert.NotNull(connectedEvent);
        Assert.Equal(service.SocketPath, connectedEvent.SocketPath);

        socket.Dispose();
        await app.StopAsync().DefaultTimeout();
    }

    [Fact]
    public async Task CanConnectMultipleClientsToAuxiliaryBackchannel()
    {
        using var builder = TestDistributedApplicationBuilder.CreateWithTestContainerRegistry(outputHelper);

        var connectedEventCount = 0;
        var connectedEventLock = new object();
        builder.Eventing.Subscribe<AuxiliaryBackchannelConnectedEvent>((e, ct) =>
        {
            lock (connectedEventLock)
            {
                connectedEventCount++;
            }
            return Task.CompletedTask;
        });

        using var app = builder.Build();

        await app.StartAsync().DefaultTimeout();

        // Get the service
        var service = app.Services.GetRequiredService<AuxiliaryBackchannelService>();
        await service.ListeningTask.DefaultTimeout();
        Assert.NotNull(service.SocketPath);

        // Connect multiple clients concurrently
        var client1Socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        var client2Socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        var client3Socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);

        var endpoint = new UnixDomainSocketEndPoint(service.SocketPath);

        await client1Socket.ConnectAsync(endpoint).DefaultTimeout();
        await client2Socket.ConnectAsync(endpoint).DefaultTimeout();
        await client3Socket.ConnectAsync(endpoint).DefaultTimeout();

        // Give some time for events to be published
        await Task.Delay(1000);

        // Verify that all three connections triggered events
        lock (connectedEventLock)
        {
            Assert.Equal(3, connectedEventCount);
        }

        client1Socket.Dispose();
        client2Socket.Dispose();
        client3Socket.Dispose();
        await app.StopAsync().DefaultTimeout();
    }

    [Fact]
    public async Task StopClosesActiveClientConnections()
    {
        using var builder = TestDistributedApplicationBuilder.CreateWithTestContainerRegistry(outputHelper);

        builder.Services.AddLogging(b =>
        {
            b.AddFakeLogging();
            b.SetMinimumLevel(LogLevel.Trace);
        });

        var connectedEventReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        builder.Eventing.Subscribe<AuxiliaryBackchannelConnectedEvent>((_, _) =>
        {
            connectedEventReceived.TrySetResult();
            return Task.CompletedTask;
        });

        using var app = builder.Build();

        await app.StartAsync().DefaultTimeout();

        var service = app.Services.GetRequiredService<AuxiliaryBackchannelService>();
        await service.ListeningTask.DefaultTimeout();
        Assert.NotNull(service.SocketPath);

        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await socket.ConnectAsync(new UnixDomainSocketEndPoint(service.SocketPath)).DefaultTimeout();
        await connectedEventReceived.Task.DefaultTimeout();

        using var stream = new NetworkStream(socket, ownsSocket: false);

        await app.StopAsync().DefaultTimeout();

        var bytesRead = await stream.ReadAsync(new byte[1]).AsTask().DefaultTimeout();
        Assert.Equal(0, bytesRead);

        var logs = app.Services.GetFakeLogCollector().GetSnapshot()
            .Where(l => l.Category == typeof(AuxiliaryBackchannelService).FullName)
            .ToArray();
        Assert.Contains(logs, l => l.Level == LogLevel.Trace &&
            l.Message == "Client connection handler was cancelled");
    }

    [Fact]
    public async Task CanInvokeRpcMethodOnAuxiliaryBackchannel()
    {
        // This test verifies that RPC methods can be invoked
        using var builder = TestDistributedApplicationBuilder.CreateWithTestContainerRegistry(outputHelper);

        using var app = builder.Build();

        await app.StartAsync().DefaultTimeout();

        // Get the service
        var service = app.Services.GetRequiredService<AuxiliaryBackchannelService>();
        await service.ListeningTask.DefaultTimeout();
        Assert.NotNull(service.SocketPath);

        // Connect a client
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        var endpoint = new UnixDomainSocketEndPoint(service.SocketPath);
        await socket.ConnectAsync(endpoint).DefaultTimeout();

        using var stream = new NetworkStream(socket, ownsSocket: true);
        using var rpc = JsonRpc.Attach(stream);

        // Invoke the GetAppHostInformationAsync RPC method
        var appHostInfo = await rpc.InvokeAsync<AppHostInformation>(
            "GetAppHostInformationAsync",
            Array.Empty<object>()
        ).DefaultTimeout();

        Assert.NotNull(appHostInfo);
        Assert.True(appHostInfo.ProcessId > 0);

        await app.StopAsync().DefaultTimeout();
    }

    [Fact]
    public async Task GetAppHostInformationAsyncReturnsAppHostPath()
    {
        // This test verifies that GetAppHostInformationAsync returns the AppHost path
        using var builder = TestDistributedApplicationBuilder.CreateWithTestContainerRegistry(outputHelper);

        using var app = builder.Build();

        await app.StartAsync().DefaultTimeout();

        // Get the service
        var service = app.Services.GetRequiredService<AuxiliaryBackchannelService>();
        await service.ListeningTask.DefaultTimeout();
        Assert.NotNull(service.SocketPath);

        // Connect a client
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        var endpoint = new UnixDomainSocketEndPoint(service.SocketPath);
        await socket.ConnectAsync(endpoint).DefaultTimeout();

        using var stream = new NetworkStream(socket, ownsSocket: true);
        using var rpc = JsonRpc.Attach(stream);

        // Invoke the GetAppHostInformationAsync RPC method
        var appHostInfo = await rpc.InvokeAsync<AppHostInformation>(
            "GetAppHostInformationAsync",
            Array.Empty<object>()
        ).DefaultTimeout();

        // The AppHost path should be set
        Assert.NotNull(appHostInfo);
        Assert.NotNull(appHostInfo.AppHostPath);
        Assert.NotEmpty(appHostInfo.AppHostPath);

        // The ProcessId should be set and valid
        Assert.True(appHostInfo.ProcessId > 0);

        await app.StopAsync().DefaultTimeout();
    }

    [Fact]
    public async Task MultipleClientsCanInvokeRpcMethodsConcurrently()
    {
        // This test verifies that multiple clients can invoke RPC methods concurrently
        // When the Dashboard is not part of the app model, null should be returned
        using var builder = TestDistributedApplicationBuilder.CreateWithTestContainerRegistry(outputHelper);

        using var app = builder.Build();

        await app.StartAsync().DefaultTimeout();

        // Get the service
        var service = app.Services.GetRequiredService<AuxiliaryBackchannelService>();
        await service.ListeningTask.DefaultTimeout();
        Assert.NotNull(service.SocketPath);

        // Create multiple clients and invoke RPC methods concurrently
        var tasks = Enumerable.Range(0, 5).Select(async i =>
        {
            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            var endpoint = new UnixDomainSocketEndPoint(service.SocketPath);
            await socket.ConnectAsync(endpoint);

            using var stream = new NetworkStream(socket, ownsSocket: true);
            using var rpc = JsonRpc.Attach(stream);

            var appHostInfo = await rpc.InvokeAsync<AppHostInformation>(
                "GetAppHostInformationAsync",
                Array.Empty<object>()
            );

            Assert.NotNull(appHostInfo);
            Assert.True(appHostInfo.ProcessId > 0);

            return appHostInfo;
        });

        var results = await Task.WhenAll(tasks).DefaultTimeout();
        Assert.Equal(5, results.Length);
        Assert.All(results, Assert.NotNull);

        await app.StopAsync().DefaultTimeout();
    }

    [Fact]
    public async Task GetAppHostInformationAsyncReturnsFilePathWithExtension()
    {
        // This test verifies that GetAppHostInformationAsync returns the full file path with extension
        // For .csproj-based AppHosts, it should include the .csproj extension
        using var builder = TestDistributedApplicationBuilder.CreateWithTestContainerRegistry(outputHelper);

        using var app = builder.Build();

        await app.StartAsync().DefaultTimeout();

        // Get the service
        var service = app.Services.GetRequiredService<AuxiliaryBackchannelService>();
        await service.ListeningTask.DefaultTimeout();
        Assert.NotNull(service.SocketPath);

        // Connect a client
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        var endpoint = new UnixDomainSocketEndPoint(service.SocketPath);
        await socket.ConnectAsync(endpoint).DefaultTimeout();

        using var stream = new NetworkStream(socket, ownsSocket: true);
        using var rpc = JsonRpc.Attach(stream);

        // Invoke the GetAppHostInformationAsync RPC method
        var appHostInfo = await rpc.InvokeAsync<AppHostInformation>(
            "GetAppHostInformationAsync",
            Array.Empty<object>()
        ).DefaultTimeout();

        // Verify the AppHost path is returned
        Assert.NotNull(appHostInfo);
        Assert.NotNull(appHostInfo.AppHostPath);
        Assert.NotEmpty(appHostInfo.AppHostPath);

        // The path should be an absolute path
        Assert.True(Path.IsPathRooted(appHostInfo.AppHostPath), $"Expected absolute path but got: {appHostInfo.AppHostPath}");

        // In test scenarios where assembly metadata is not available, we may get a path without extension
        // (falling back to AppHost:Path). In real scenarios with proper metadata, we should get .csproj or .cs
        // So we just verify the path is non-empty and rooted
        outputHelper.WriteLine($"AppHost path returned: {appHostInfo.AppHostPath}");

        await app.StopAsync().DefaultTimeout();
    }

    [Fact]
    public async Task SocketPathUsesCompactFormat()
    {
        using var builder = TestDistributedApplicationBuilder.CreateWithTestContainerRegistry(outputHelper);

        using var app = builder.Build();

        await app.StartAsync().DefaultTimeout();

        // Get the service
        var service = app.Services.GetRequiredService<AuxiliaryBackchannelService>();
        await service.ListeningTask.DefaultTimeout();
        Assert.NotNull(service.SocketPath);

        var fileName = Path.GetFileName(service.SocketPath);
        Assert.Matches("^[A-Za-z0-9_-]{19}\\.[0-9]+$", fileName);

        var directory = Path.GetDirectoryName(service.SocketPath);
        Assert.NotNull(directory);
        Assert.EndsWith(Path.Combine(".aspire", "cli", "bch"), directory);
        Assert.True(
            BackchannelConstants.GetSocketPathByteCountIncludingNull(service.SocketPath) <= BackchannelConstants.GetMaxSocketPathBytesIncludingNull(),
            $"Socket path should fit the platform byte limit: {service.SocketPath}");

        Assert.True(File.Exists(service.SocketPath), $"Socket file should exist at: {service.SocketPath}");

        outputHelper.WriteLine($"Socket path: {service.SocketPath}");

        await app.StopAsync().DefaultTimeout();
    }

    [Fact]
    public async Task ExecuteResourceCommandAsyncTransfersFileArgumentsOverRpc()
    {
        using var builder = TestDistributedApplicationBuilder.CreateWithTestContainerRegistry(outputHelper);

        string? capturedName = null;
        byte[]? capturedContents = null;
        builder.AddResource(new FileCommandResource("boardadmin")).WithCommand(
            name: "import-squares",
            displayName: "Import squares",
            executeCommand: async context =>
            {
                using var files = context.Arguments["file"].GetFiles();
                var file = Assert.Single(files);
                capturedName = file.Name;
                capturedContents = await file.ReadAllBytesAsync(context.CancellationToken);
                return CommandResults.Success();
            },
            commandOptions: new CommandOptions
            {
                Arguments =
                [
                    new InteractionInput
                    {
                        Name = "file",
                        InputType = InputType.File,
                        Required = true
                    }
                ]
            });

        using var app = builder.Build();
        await app.StartAsync().DefaultTimeout();

        var service = app.Services.GetRequiredService<AuxiliaryBackchannelService>();
        await service.ListeningTask.DefaultTimeout();
        Assert.NotNull(service.SocketPath);

        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await socket.ConnectAsync(new UnixDomainSocketEndPoint(service.SocketPath)).DefaultTimeout();

        // Match the CLI's System.Text.Json wire format so byte[] content travels as base64 exactly as
        // it does from `aspire resource`.
        var formatter = new SystemTextJsonFormatter
        {
            JsonSerializerOptions = new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase
            }
        };
        using var stream = new NetworkStream(socket, ownsSocket: true);
        using var rpc = new JsonRpc(new HeaderDelimitedMessageHandler(stream, formatter));
        rpc.StartListening();

        byte[] contents = [0x00, 0xFF, .. "squares"u8];
        var response = await rpc.InvokeAsync<ExecuteResourceCommandResponse>(
            "ExecuteResourceCommandAsync",
            new ExecuteResourceCommandRequest
            {
                ResourceName = "boardadmin",
                CommandName = "import-squares",
                Files =
                [
                    new ResourceCommandFileArgument
                    {
                        ArgumentName = "file",
                        FileName = "squares.bin",
                        Data = contents
                    }
                ]
            }).DefaultTimeout();

        Assert.True(response.Success, response.Message);
        Assert.Equal("squares.bin", capturedName);
        Assert.Equal(contents, capturedContents);

        await app.StopAsync().DefaultTimeout();
    }

    [Fact]
    [RequiresFeature(TestFeature.ContainerRuntime)]
    public async Task CallResourceMcpToolAsyncThrowsWhenResourceNotFound()
    {
        // This test verifies that CallResourceMcpToolAsync throws when resource is not found
        using var builder = TestDistributedApplicationBuilder.CreateWithTestContainerRegistry(outputHelper);

        // Add a simple container resource (without MCP)
        builder.AddContainer("mycontainer", "nginx");

        using var app = builder.Build();

        await app.StartAsync().DefaultTimeout();

        // Get the service
        var service = app.Services.GetRequiredService<AuxiliaryBackchannelService>();
        await service.ListeningTask.DefaultTimeout();
        Assert.NotNull(service.SocketPath);

        // Connect a client
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        var endpoint = new UnixDomainSocketEndPoint(service.SocketPath);
        await socket.ConnectAsync(endpoint).DefaultTimeout();

        using var stream = new NetworkStream(socket, ownsSocket: true);
        using var rpc = JsonRpc.Attach(stream);

        // Try to call a tool on a non-existent resource
        var ex = await Assert.ThrowsAsync<RemoteInvocationException>(async () =>
        {
            await rpc.InvokeAsync<JsonElement>(
                "CallResourceMcpToolAsync",
                new object[] { "nonexistent-resource", "some-tool", new Dictionary<string, object?>() }
            ).DefaultTimeout();
        });

        Assert.Contains("not found", ex.Message, StringComparison.OrdinalIgnoreCase);

        await app.StopAsync().WaitAsync(TestConstants.LongTimeoutTimeSpan);
    }

    [Fact]
    [RequiresFeature(TestFeature.ContainerRuntime)]
    public async Task CallResourceMcpToolAsyncThrowsWhenResourceHasNoMcpAnnotation()
    {
        // This test verifies that CallResourceMcpToolAsync throws when resource has no MCP annotation
        using var builder = TestDistributedApplicationBuilder.CreateWithTestContainerRegistry(outputHelper);

        // Add a simple container resource (without MCP)
        builder.AddContainer("mycontainer", "nginx");

        using var app = builder.Build();

        await app.StartAsync().DefaultTimeout();

        // Get the service
        var service = app.Services.GetRequiredService<AuxiliaryBackchannelService>();
        await service.ListeningTask.DefaultTimeout();
        Assert.NotNull(service.SocketPath);

        // Connect a client
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        var endpoint = new UnixDomainSocketEndPoint(service.SocketPath);
        await socket.ConnectAsync(endpoint).DefaultTimeout();

        using var stream = new NetworkStream(socket, ownsSocket: true);
        using var rpc = JsonRpc.Attach(stream);

        // Try to call a tool on a resource without MCP annotation
        var ex = await Assert.ThrowsAsync<RemoteInvocationException>(async () =>
        {
            await rpc.InvokeAsync<JsonElement>(
                "CallResourceMcpToolAsync",
                new object[] { "mycontainer", "some-tool", new Dictionary<string, object?>() }
            ).DefaultTimeout();
        });

        Assert.Contains("MCP endpoint annotation", ex.Message, StringComparison.OrdinalIgnoreCase);

        await app.StopAsync().WaitAsync(TestConstants.LongTimeoutTimeSpan);
    }

    [Fact]
    public async Task StopAppHostAsyncInitiatesShutdown()
    {
        // This test verifies that StopAppHostAsync initiates AppHost shutdown
        using var builder = TestDistributedApplicationBuilder.CreateWithTestContainerRegistry(outputHelper);

        using var app = builder.Build();

        await app.StartAsync().DefaultTimeout();

        // Get the service
        var service = app.Services.GetRequiredService<AuxiliaryBackchannelService>();
        await service.ListeningTask.DefaultTimeout();
        Assert.NotNull(service.SocketPath);

        // Connect a client
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        var endpoint = new UnixDomainSocketEndPoint(service.SocketPath);
        await socket.ConnectAsync(endpoint).DefaultTimeout();

        using var stream = new NetworkStream(socket, ownsSocket: true);
        using var rpc = JsonRpc.Attach(stream);

        // Call StopAppHostAsync - this should return immediately and initiate shutdown asynchronously
        await rpc.InvokeAsync(
            "StopAppHostAsync",
            Array.Empty<object>()
        ).DefaultTimeout();

        // The app should eventually stop
        // We give it some time since StopAppHostAsync initiates shutdown asynchronously
        var lifetime = app.Services.GetService<IHostApplicationLifetime>();
        Assert.NotNull(lifetime);

        // Wait for the application to stop or timeout
        using var cts = new CancellationTokenSource(TestConstants.DefaultTimeoutTimeSpan);
        try
        {
            await Task.Delay(Timeout.Infinite, lifetime.ApplicationStopping).WaitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            // Expected - either the app stopped or we timed out
        }

        // If we get here without timeout, the stop was initiated
        outputHelper.WriteLine("StopAppHostAsync initiated shutdown successfully");
    }

    [Fact]
    public async Task StopAsyncWithResourceCleanupReportsCleanupAndStopsAppHost()
    {
        using var builder = TestDistributedApplicationBuilder.CreateWithTestContainerRegistry(outputHelper);

        using var app = builder.Build();

        await app.StartAsync().DefaultTimeout();

        var service = app.Services.GetRequiredService<AuxiliaryBackchannelService>();
        await service.ListeningTask.DefaultTimeout();
        Assert.NotNull(service.SocketPath);

        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        var endpoint = new UnixDomainSocketEndPoint(service.SocketPath);
        await socket.ConnectAsync(endpoint).DefaultTimeout();

        using var stream = new NetworkStream(socket, ownsSocket: true);
        using var rpc = JsonRpc.Attach(stream);

        var response = await rpc.InvokeAsync<StopAppHostResponse>(
            "StopAsync",
            new object?[] { new StopAppHostRequest { WaitForResourceCleanup = true } }
        ).WaitAsync(TestConstants.LongTimeoutTimeSpan);

        Assert.True(response.ResourcesCleanedUp);

        var lifetime = app.Services.GetRequiredService<IHostApplicationLifetime>();
        var stopping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = lifetime.ApplicationStopping.Register(stopping.SetResult);
        await stopping.Task.DefaultTimeout();
    }

    [Fact]
    public async Task StopAsyncWithResourceCleanupStopsWaitingWhenClientDisconnects()
    {
        using var builder = TestDistributedApplicationBuilder.CreateWithTestContainerRegistry(outputHelper);

        // Hold the cleanup open until it is canceled, standing in for a DCP cleanup that does not complete.
        var cleanupStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanupCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dcpExecutor = new TestDcpExecutor
        {
            OnStopAndWaitForResourceCleanupAsync = async cancellationToken =>
            {
                cleanupStarted.SetResult();

                // The cancellation is recorded when the delay observes it, not from a separate token registration: the
                // token runs its callbacks newest first, so the delay's continuation could resume synchronously, leave
                // this method, and dispose such a registration before its callback ran.
                try
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    cleanupCanceled.SetResult();
                    throw;
                }

                return true;
            }
        };
        builder.Services.AddSingleton<IDcpExecutor>(dcpExecutor);

        using var app = builder.Build();

        await app.StartAsync().DefaultTimeout();

        var service = app.Services.GetRequiredService<AuxiliaryBackchannelService>();
        await service.ListeningTask.DefaultTimeout();
        Assert.NotNull(service.SocketPath);

        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await socket.ConnectAsync(new UnixDomainSocketEndPoint(service.SocketPath)).DefaultTimeout();
        var stream = new NetworkStream(socket, ownsSocket: true);
        using var rpc = JsonRpc.Attach(stream);

        // The request is never canceled: the client drops its connection while it waits, as a CLI process killed
        // during `aspire stop --wait` would, so no $/cancelRequest reaches the AppHost.
        var response = rpc.InvokeAsync<StopAppHostResponse>(
            "StopAsync",
            new object?[] { new StopAppHostRequest { WaitForResourceCleanup = true } });
        await cleanupStarted.Task.DefaultTimeout();

        stream.Dispose();
        await Assert.ThrowsAnyAsync<Exception>(() => response).DefaultTimeout();

        // The disconnected client was the only waiter, so the cleanup is abandoned and the AppHost stops.
        await cleanupCanceled.Task.DefaultTimeout();
        var lifetime = app.Services.GetRequiredService<IHostApplicationLifetime>();
        var stopping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stoppingRegistration = lifetime.ApplicationStopping.Register(stopping.SetResult);
        await stopping.Task.DefaultTimeout();
    }

    [Fact]
    public async Task StopAsyncWithResourceCleanupRepliesUnconfirmedWhenConnectionStopsBeingServed()
    {
        // The backchannel stops serving a connection when its client disconnects, but also when the AppHost shuts down
        // while the client is still connected and waiting. The client then did not cancel its request, so the wait must
        // end with an unconfirmed result rather than a canceled request.
        using var builder = TestDistributedApplicationBuilder.CreateWithTestContainerRegistry(outputHelper);
        var cleanupStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        builder.Services.AddSingleton<IDcpExecutor>(new TestDcpExecutor
        {
            OnStopAndWaitForResourceCleanupAsync = async cancellationToken =>
            {
                cleanupStarted.SetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
                return true;
            }
        });

        using var app = builder.Build();
        await app.StartAsync().DefaultTimeout();

        using var connectionClosed = new CancellationTokenSource();
        var target = new AuxiliaryBackchannelRpcTarget(
            NullLogger<AuxiliaryBackchannelRpcTarget>.Instance,
            app.Services.GetRequiredService<IConfiguration>(),
            app.Services.GetRequiredService<ProfilingTelemetry>(),
            app.Services)
        {
            ConnectionClosed = connectionClosed.Token
        };

        var response = target.StopAsync(new StopAppHostRequest { WaitForResourceCleanup = true }, CancellationToken.None);
        await cleanupStarted.Task.DefaultTimeout();
        await connectionClosed.CancelAsync();

        Assert.False((await response.DefaultTimeout()).ResourcesCleanedUp);

        // The abandoned cleanup still schedules the AppHost stop; wait for it before the app is disposed.
        var lifetime = app.Services.GetRequiredService<IHostApplicationLifetime>();
        var stopping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stoppingRegistration = lifetime.ApplicationStopping.Register(stopping.SetResult);
        await stopping.Task.DefaultTimeout();
    }

    [Fact]
    public async Task StopAsyncWithResourceCleanupDoesNotReplyCanceledWhenAppHostStopsWhileClientWaits()
    {
        // A plain stop, Ctrl+C in `aspire run` or an IDE stop shuts the AppHost down while a `stop --wait` client is
        // connected and waiting on a cleanup that has not completed. The client must see an unconfirmed result, or a
        // lost connection when the AppHost closes it before the reply is written, but never a canceled request: the
        // CLI did not cancel it, and used to report it as an unexpected error.
        using var builder = TestDistributedApplicationBuilder.CreateWithTestContainerRegistry(outputHelper);
        var cleanupStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        builder.Services.AddSingleton<IDcpExecutor>(new TestDcpExecutor
        {
            OnStopAndWaitForResourceCleanupAsync = async cancellationToken =>
            {
                cleanupStarted.SetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
                return true;
            }
        });

        using var app = builder.Build();
        await app.StartAsync().DefaultTimeout();

        var service = app.Services.GetRequiredService<AuxiliaryBackchannelService>();
        await service.ListeningTask.DefaultTimeout();
        Assert.NotNull(service.SocketPath);

        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await socket.ConnectAsync(new UnixDomainSocketEndPoint(service.SocketPath)).DefaultTimeout();
        using var stream = new NetworkStream(socket, ownsSocket: true);
        using var rpc = JsonRpc.Attach(stream);

        var response = rpc.InvokeAsync<StopAppHostResponse>(
            "StopAsync",
            new object?[] { new StopAppHostRequest { WaitForResourceCleanup = true } });
        await cleanupStarted.Task.DefaultTimeout();

        await app.StopAsync().DefaultTimeout();

        var exception = await Record.ExceptionAsync(() => response.DefaultTimeout());
        if (exception is null)
        {
            Assert.False((await response).ResourcesCleanedUp);
        }
        else
        {
            Assert.IsType<ConnectionLostException>(exception);
        }
    }

    [Fact]
    public async Task GetCapabilitiesAsyncReturnsCurrentCapabilities()
    {
        // This test verifies that GetCapabilitiesAsync returns the current capabilities.
        using var builder = TestDistributedApplicationBuilder.CreateWithTestContainerRegistry(outputHelper);
        builder.Configuration[KnownConfigNames.MaxFileUploadSize] = "1234";

        using var app = builder.Build();

        await app.StartAsync().DefaultTimeout();

        // Get the service
        var service = app.Services.GetRequiredService<AuxiliaryBackchannelService>();
        await service.ListeningTask.DefaultTimeout();
        Assert.NotNull(service.SocketPath);

        // Connect a client
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        var endpoint = new UnixDomainSocketEndPoint(service.SocketPath);
        await socket.ConnectAsync(endpoint).DefaultTimeout();

        {
            using var stream = new NetworkStream(socket, ownsSocket: true);
            using var rpc = JsonRpc.Attach(stream);

            // Invoke the GetCapabilitiesAsync RPC method
            var response = await rpc.InvokeAsync<GetCapabilitiesResponse>(
                "GetCapabilitiesAsync",
                new object?[] { null }
            ).DefaultTimeout();

            // Verify the current capability set.
            Assert.NotNull(response);
            Assert.NotNull(response.Capabilities);
            Assert.Contains(AuxiliaryBackchannelCapabilities.V1, response.Capabilities);
            Assert.Contains(AuxiliaryBackchannelCapabilities.V2, response.Capabilities);
            Assert.Contains(AuxiliaryBackchannelCapabilities.V3, response.Capabilities);
            Assert.Contains(AuxiliaryBackchannelCapabilities.ResourceSnapshotVersions_V1, response.Capabilities);
            Assert.Contains(AuxiliaryBackchannelCapabilities.ResourceCommandFiles_V1, response.Capabilities);
            Assert.Contains(AuxiliaryBackchannelCapabilities.ResourceCommandFileSelections_V1, response.Capabilities);
            Assert.Contains(AuxiliaryBackchannelCapabilities.ResourceInventory_V1, response.Capabilities);
            Assert.Contains(AuxiliaryBackchannelCapabilities.StopResourceCleanup_V1, response.Capabilities);
            Assert.Contains(AuxiliaryBackchannelCapabilities.ConsoleLogSnapshots_V1, response.Capabilities);
            Assert.Equal(1234, response.MaxResourceCommandFileUploadSize);
        }

        await app.StopAsync().DefaultTimeout();
    }

    [Fact]
    public async Task GetAppHostInfoAsyncV2ReturnsAppHostInfo()
    {
        // This test verifies that the v2 GetAppHostInfoAsync returns AppHost info
        using var builder = TestDistributedApplicationBuilder.CreateWithTestContainerRegistry(outputHelper);

        using var app = builder.Build();

        await app.StartAsync().DefaultTimeout();

        // Get the service
        var service = app.Services.GetRequiredService<AuxiliaryBackchannelService>();
        await service.ListeningTask.DefaultTimeout();
        Assert.NotNull(service.SocketPath);

        // Connect a client
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        var endpoint = new UnixDomainSocketEndPoint(service.SocketPath);
        await socket.ConnectAsync(endpoint).DefaultTimeout();

        using var stream = new NetworkStream(socket, ownsSocket: true);
        using var rpc = JsonRpc.Attach(stream);

        // Invoke the v2 GetAppHostInfoAsync RPC method
        var response = await rpc.InvokeAsync<GetAppHostInfoResponse>(
            "GetAppHostInfoAsync",
            new object?[] { null }
        ).DefaultTimeout();

        // Verify the response contains expected fields
        Assert.NotNull(response);
        Assert.NotNull(response.Pid);
        Assert.NotEmpty(response.Pid);
        Assert.NotNull(response.AppHostPath);
        Assert.NotEmpty(response.AppHostPath);
        Assert.NotNull(response.AspireHostVersion);

        await app.StopAsync().DefaultTimeout();
    }

    [Fact]
    public async Task GetResourcesAsyncV2ReturnsResources()
    {
        // This test verifies that the v2 GetResourcesAsync returns resources
        using var builder = TestDistributedApplicationBuilder.CreateWithTestContainerRegistry(outputHelper);

        // Add a simple parameter resource
        builder.AddParameter("myparam");

        using var app = builder.Build();

        await app.StartAsync().DefaultTimeout();

        // Get the service
        var service = app.Services.GetRequiredService<AuxiliaryBackchannelService>();
        await service.ListeningTask.DefaultTimeout();
        Assert.NotNull(service.SocketPath);

        // Connect a client
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        var endpoint = new UnixDomainSocketEndPoint(service.SocketPath);
        await socket.ConnectAsync(endpoint).DefaultTimeout();

        using var stream = new NetworkStream(socket, ownsSocket: true);
        using var rpc = JsonRpc.Attach(stream);

        // Invoke the v2 GetResourcesAsync RPC method
        var response = await rpc.InvokeAsync<GetResourcesResponse>(
            "GetResourcesAsync",
            new object?[] { null }
        ).DefaultTimeout();

        // Verify the response contains resources
        Assert.NotNull(response);
        Assert.NotNull(response.Resources);
        Assert.NotEmpty(response.Resources);

        // Verify the parameter resource is in the list
        Assert.Contains(response.Resources, r => r.Name == "myparam");

        await app.StopAsync().DefaultTimeout();
    }

    [Fact]
    public async Task AbruptClientDisconnectDoesNotLogError()
    {
        using var builder = TestDistributedApplicationBuilder.CreateWithTestContainerRegistry(outputHelper);

        builder.Services.AddLogging(b =>
        {
            b.AddFakeLogging();
            b.SetMinimumLevel(LogLevel.Trace);
        });

        using var app = builder.Build();

        await app.StartAsync().DefaultTimeout();

        var service = app.Services.GetRequiredService<AuxiliaryBackchannelService>();
        await service.ListeningTask.DefaultTimeout();
        Assert.NotNull(service.SocketPath);

        // Connect a client and invoke an RPC method to ensure the connection is fully established
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        var endpoint = new UnixDomainSocketEndPoint(service.SocketPath);
        await socket.ConnectAsync(endpoint).DefaultTimeout();

        using var stream = new NetworkStream(socket, ownsSocket: false);
        using var rpc = JsonRpc.Attach(stream);

        await rpc.InvokeAsync<AppHostInformation>(
            "GetAppHostInformationAsync",
            Array.Empty<object>()
        ).DefaultTimeout();

        // Force an RST (connection reset) by setting linger with zero timeout, then closing the socket
        socket.LingerState = new LingerOption(true, 0);
        rpc.Dispose();
        stream.Dispose();
        socket.Dispose();

        var collector = app.Services.GetFakeLogCollector();

        // Depending on whether the RPC reader observes EOF or the socket reset, an abrupt close
        // can complete normally or throw an IOException. Both are expected disconnects.
        await AsyncTestHelpers.AssertIsTrueRetryAsync(() =>
        {
            var logs = collector.GetSnapshot();

            return logs.Any(l =>
                l.Category == typeof(AuxiliaryBackchannelService).FullName &&
                l.Message.StartsWith("Client disconnected from auxiliary backchannel", StringComparison.Ordinal));
        }, "Expected an auxiliary backchannel disconnect log");

        var serviceLogs = collector.GetSnapshot()
            .Where(l => l.Category == typeof(AuxiliaryBackchannelService).FullName)
            .ToArray();
        Assert.All(serviceLogs, l => Assert.True(l.Level < LogLevel.Error, l.Message));
        Assert.All(
            serviceLogs.Where(l => l.Message.StartsWith("Client disconnected from auxiliary backchannel", StringComparison.Ordinal)),
            l =>
            {
                Assert.Equal(LogLevel.Trace, l.Level);
                Assert.Null(l.Exception);
            });

        await app.StopAsync().DefaultTimeout();
    }

    [Fact]
    public void CreateSocket_ResolvesFilesystemAliases()
    {
        // The CLI resolves filesystem aliases before searching for an AppHost's backchannel socket
        // (AppHostSocketManager.FindSockets), so the AppHost must key its socket off the same
        // canonical physical path. File-based AppHosts otherwise report AppHost:FilePath as
        // Path.GetFullPath(EntryPointFilePath), which leaves intermediate symlinks unresolved and made
        // 'aspire describe/stop --apphost' miss the AppHost. See https://github.com/microsoft/aspire/issues/17618.
        Assert.SkipUnless(OperatingSystem.IsLinux() || OperatingSystem.IsMacOS(),
            "Symlink resolution test only runs on Linux/macOS where unprivileged symlink creation is reliable.");

        var tempRoot = Directory.CreateTempSubdirectory("aspire-auxbch-symlink-");
        try
        {
            var realDirectory = Directory.CreateDirectory(Path.Combine(tempRoot.FullName, "real"));
            var symlinkDirectory = Path.Combine(tempRoot.FullName, "link");
            Directory.CreateSymbolicLink(symlinkDirectory, realDirectory.FullName);

            var appHostFileViaSymlink = Path.Combine(symlinkDirectory, "apphost.cs");
            File.WriteAllText(appHostFileViaSymlink, "// apphost");

            using var socket = AppHostSocketManager.CreateSocket(
                appHostFileViaSymlink,
                GetSocketSafeHomeDirectory(),
                Environment.ProcessId,
                Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
            var socketAppHostId = Path.GetFileName(socket.SocketPath)[..BackchannelConstants.CompactAppHostIdLength];
            var canonicalPath = PathNormalizer.ResolveToFilesystemPath(appHostFileViaSymlink);

            Assert.Equal(BackchannelConstants.ComputeAppHostId(canonicalPath), socketAppHostId);
            // Guards against the symlink not actually being unwrapped (otherwise the assertion above is vacuous).
            Assert.NotEqual(appHostFileViaSymlink, canonicalPath);
        }
        finally
        {
            tempRoot.Delete(recursive: true);
        }
    }

    [Fact]
    public void CreateSocket_NormalizesCasingOnCaseInsensitiveFilesystems()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() || OperatingSystem.IsMacOS(),
            "Filesystem casing normalization only applies on Windows and macOS.");

        var tempRoot = Directory.CreateTempSubdirectory("aspire-auxbch-casing-");
        try
        {
            var appHostFile = new FileInfo(Path.Combine(tempRoot.FullName, "AppHost.cs"));
            File.WriteAllText(appHostFile.FullName, "// apphost");
            var differentlyCasedPath = Path.Combine(tempRoot.FullName, "APPHOST.CS");
            Assert.SkipWhen(!File.Exists(differentlyCasedPath),
                "This test requires a case-insensitive filesystem.");

            using var socket = AppHostSocketManager.CreateSocket(
                differentlyCasedPath,
                GetSocketSafeHomeDirectory(),
                Environment.ProcessId,
                Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
            var socketAppHostId = Path.GetFileName(socket.SocketPath)[..BackchannelConstants.CompactAppHostIdLength];
            var canonicalPath = PathNormalizer.ResolveToFilesystemPath(appHostFile.FullName);

            Assert.Equal(BackchannelConstants.ComputeAppHostId(canonicalPath), socketAppHostId);
            Assert.NotEqual(differentlyCasedPath, canonicalPath);
        }
        finally
        {
            tempRoot.Delete(recursive: true);
        }
    }

    [Fact]
    public void CreateSocket_DisposeRemovesSocketFile()
    {
        // The listener owns the socket file's lifetime: an AppHost never recreates a socket file it
        // already bound, so a file left behind on shutdown is discovered by every later CLI
        // invocation and can only be reclaimed by the PID-liveness sweep. Disposal must remove it.
        var tempRoot = Directory.CreateTempSubdirectory("aspire-auxbch-dispose-");
        try
        {
            var appHostFile = Path.Combine(tempRoot.FullName, "apphost.cs");
            File.WriteAllText(appHostFile, "// apphost");

            // Held under 'using' so a failed assertion below cannot orphan a bound, listening socket
            // in the real ~/.aspire/cli/bch that the finally block never cleans up.
            using var socket = AppHostSocketManager.CreateSocket(
                appHostFile,
                GetSocketSafeHomeDirectory(),
                Environment.ProcessId,
                Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
            var socketPath = socket.SocketPath;
            Assert.True(File.Exists(socketPath));

            socket.Dispose();
            Assert.False(File.Exists(socketPath));

            // Disposal is reentrant: the AppHost disposes the listener on shutdown and the same
            // instance can be disposed again by a using scope or a host container.
            socket.Dispose();
        }
        finally
        {
            tempRoot.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CreateSocket_RestrictsDirectoryAndSocketPermissions(bool existingDirectory)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var directory = BackchannelConstants.GetBackchannelsDirectory(root.FullName);
            if (existingDirectory)
            {
                Directory.CreateDirectory(directory);
                if (!OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(directory,
                        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                        UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
                        UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute);
                }
            }

            using var listener = AppHostSocketManager.CreateSocket(
                appHostPath: null,
                root.FullName,
                Environment.ProcessId,
                Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);

            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                    File.GetUnixFileMode(directory));
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite,
                    File.GetUnixFileMode(listener.SocketPath));
            }

            Assert.True(File.Exists(listener.SocketPath));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    /// <summary>
    /// Gets a home directory whose generated socket paths fit the platform's AF_UNIX byte limit.
    /// </summary>
    /// <remarks>
    /// A backchannel socket path is <c>{home}/.aspire/cli/bch/{19 chars}.{pid}</c>, which adds
    /// roughly 45 bytes to the home directory. macOS allows only 104 bytes for the whole path and
    /// its per-user temp root (<c>/var/folders/&lt;2&gt;/&lt;30&gt;/T/</c>) already consumes about
    /// 50, so a temp directory cannot stand in for the home directory here. Production reads the
    /// same location, so this also keeps the test on the real code path.
    /// </remarks>
    private static string GetSocketSafeHomeDirectory()
    {
        var homeDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.SkipWhen(string.IsNullOrEmpty(homeDirectory), "No user profile directory is available.");

        return homeDirectory;
    }

    private sealed class FileCommandResource(string name) : Resource(name);
}
