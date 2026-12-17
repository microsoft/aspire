// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json;
using System.Text.Json.Nodes;
using Aspire.Hosting.RemoteHost.Ats;
using Aspire.Hosting.RemoteHost.Language;
using Aspire.Tests.Utils;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Aspire.Hosting.RemoteHost.Tests;

public class RemoteHostServerTests(ITestOutputHelper outputHelper)
{
    [Fact]
    public async Task HandleRegistry_DefaultSessionKeepsHandlesConnectionScoped()
    {
        var builder = RemoteHostServer.CreateBuilder([]);
        using var host = builder.Build();
        using var resource = new CancellationTokenSource();
        string handleId;

        await using (var firstScope = host.Services.CreateAsyncScope())
        {
            handleId = firstScope.ServiceProvider.GetRequiredService<HandleRegistry>()
                .Register(resource, "test/Disposable");
        }

        Assert.Throws<ObjectDisposedException>(() => resource.Token);
        await using var secondScope = host.Services.CreateAsyncScope();
        Assert.False(secondScope.ServiceProvider.GetRequiredService<HandleRegistry>()
            .TryGet(handleId, out _, out _));
    }

    [Fact]
    public async Task HandleRegistry_IsSharedAcrossGuestAndIntegrationHostScopes()
    {
        var builder = RemoteHostServer.CreateBuilder(["ASPIRE_INTEGRATION_HOSTS_ENABLED=true"]);
        using var host = builder.Build();
        using var resource = new CancellationTokenSource();
        string handleId;

        await using (var guestScope = host.Services.CreateAsyncScope())
        {
            var guestHandles = guestScope.ServiceProvider.GetRequiredService<HandleRegistry>();
            handleId = guestHandles.Register(resource, "test/Resource");
        }

        await using var integrationScope = host.Services.CreateAsyncScope();
        var integrationHandles = integrationScope.ServiceProvider.GetRequiredService<HandleRegistry>();
        Assert.Same(resource, integrationHandles.GetObject(handleId));
        _ = resource.Token;

        host.Dispose();
        Assert.Throws<ObjectDisposedException>(() => resource.Token);
    }

    [Fact]
    public async Task StopAsync_ShutsDownSharedApplicationsWhileTheIntegrationHostsRun()
    {
        // With integration hosts, the guest and the integration hosts share the server's handle registry, which the server
        // disposes only after its hosted services stop, and the integration hosts stop with them. An application in that
        // registry shuts down as soon as the server starts to stop, so that its shutdown can still use the integration
        // hosts, for example to run the callbacks that they own.
        using var workspace = new TemporaryWorkspace(outputHelper, Directory.CreateTempSubdirectory());
        var socketPath = OperatingSystem.IsWindows()
            ? $"aspire-remotehost-test-{Guid.NewGuid():N}"
            : Path.Combine(workspace.Path, "rpc", "rpc.sock");
        using var host = RemoteHostServer.CreateBuilder([
            "ASPIRE_INTEGRATION_HOSTS_ENABLED=true",
            $"REMOTE_APP_HOST_SOCKET_PATH={socketPath}"
        ]).Build();
        await host.StartAsync(TestContext.Current.CancellationToken).DefaultTimeout();
        var capabilities = host.Services.GetRequiredService<ExternalCapabilityRegistry>();
        using var integrationHost = new IntegrationHostTestConnection(
            JsonSerializer.SerializeToElement(new
            {
                capabilities = new[]
                {
                    new
                    {
                        id = "test.external/onShutdown",
                        method = "onShutdown",
                        returnType = new { typeId = "string", category = "Primitive" }
                    }
                }
            }),
            (_, _) => Task.FromResult<JsonNode?>(JsonValue.Create("handled")));
        capabilities.AddIntegrationHost(integrationHost.ServerRpc);
        await capabilities.InitializeAllHostsAsync(1, TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        var shutdownCall = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new ShutdownCallbackHostedService(async () =>
        {
            try
            {
                shutdownCall.TrySetResult((await capabilities.TryInvokeAsync("test.external/onShutdown", null)).Result);
            }
            catch (Exception ex)
            {
                shutdownCall.TrySetException(ex);
            }
        });
        await using var application = RemoteHostShutdownTestServices.CreateApplication(service);
        // As a guest's run, which the server's shutdown stops through the run.
        var run = application.RunAsync(CancellationToken.None);
        await service.Started.Task.DefaultTimeout();
        host.Services.GetRequiredService<HandleRegistry>().Register(application, "test/Application");

        await host.StopAsync(TestContext.Current.CancellationToken).DefaultTimeout();

        Assert.Equal("handled", (await shutdownCall.Task.DefaultTimeout())!.GetValue<string>());
        await run.DefaultTimeout();
        // Disposing the server disposes the shared registry, which doesn't shut the application down a second time.
        await ((IAsyncDisposable)host).DisposeAsync();
        Assert.Equal(1, service.StopCount);
    }

    [Fact]
    public async Task StopAsync_LeavesSharedApplicationsToTheServersDisposalAfterAnIntegrationHostFailure()
    {
        // When an integration host failure stops the session, a shared application mustn't shut down before the server
        // closes the guest's connection: the guest's run would return successfully, and the guest and the CLI would report
        // that the session stopped normally. The server shuts the application down when it disposes the registry instead.
        using var workspace = new TemporaryWorkspace(outputHelper, Directory.CreateTempSubdirectory());
        var socketPath = OperatingSystem.IsWindows()
            ? $"aspire-remotehost-test-{Guid.NewGuid():N}"
            : Path.Combine(workspace.Path, "rpc", "rpc.sock");
        using var host = RemoteHostServer.CreateBuilder([
            "ASPIRE_INTEGRATION_HOSTS_ENABLED=true",
            $"REMOTE_APP_HOST_SOCKET_PATH={socketPath}"
        ]).Build();
        await host.StartAsync(TestContext.Current.CancellationToken).DefaultTimeout();
        var service = new ShutdownCallbackHostedService(() => Task.CompletedTask);
        await using var application = RemoteHostShutdownTestServices.CreateApplication(service);
        // As a guest's run, which ends when the application shuts down.
        var run = application.RunAsync(CancellationToken.None);
        await service.Started.Task.DefaultTimeout();
        host.Services.GetRequiredService<HandleRegistry>().Register(application, "test/Application");

        host.Services.GetRequiredService<IntegrationHostLauncher>().StopSession(
            new InvalidOperationException("Integration host 'test' owns callbacks that cannot be restored by restarting the host."));
        await host.StopAsync(TestContext.Current.CancellationToken).DefaultTimeout();

        Assert.Equal(0, service.StopCount);
        Assert.False(run.IsCompleted);

        await ((IAsyncDisposable)host).DisposeAsync();
        await run.DefaultTimeout();
        Assert.Equal(1, service.StopCount);
    }

    [Fact]
    public void AppHostLogLevelOverridesConfiguredDefaultLogLevel()
    {
        var builder = RemoteHostServer.CreateBuilder([
            "Logging:LogLevel:Default=Information",
            "ASPIRE_APPHOST_LOGLEVEL=Trace"
        ]);

        using var host = builder.Build();

        var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("RemoteHostLogLevelTest");
        Assert.True(logger.IsEnabled(LogLevel.Trace));
    }
}