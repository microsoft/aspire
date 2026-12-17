// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json;
using Aspire.Hosting.RemoteHost.Ats;
using Aspire.Hosting.RemoteHost.Diagnostics;
using Aspire.Hosting.RemoteHost.Language;
using Aspire.Shared.Tests;
using Aspire.Tests.Utils;
using Aspire.TypeSystem;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Aspire.Hosting.RemoteHost.Tests;

// These tests drive capability discovery over in-memory JSON-RPC with real-time timeouts, so every
// round trip needs prompt thread pool dispatch. Other classes in this assembly run long synchronous,
// CPU-bound work on pool threads; on saturated CI machines the pool then injects threads only every few
// seconds and discovery can exceed its timeout. Run this class without parallel test interference.
[Collection(nameof(IntegrationHostLauncherTests))]
public class IntegrationHostLauncherTests(ITestOutputHelper output)
{
    [Fact]
    public async Task StartAsync_BootstrapSkipsUnavailableIntegrationHosts()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ASPIRE_INTEGRATION_HOSTS_ENABLED"] = "true",
            ["ASPIRE_INTEGRATION_HOST_BOOTSTRAP"] = "true",
            ["IntegrationHosts:0:PackageName"] = "needs-generated-sdk"
        }).Build();
        using var registry = new ExternalCapabilityRegistry(NullLogger<ExternalCapabilityRegistry>.Instance);
        await using var launcher = IntegrationHostTestServices.CreateLauncher(
            new LanguageSupportResolver(services, () => [], NullLogger<LanguageSupportResolver>.Instance),
            registry,
            configuration,
            new ApplicationLifetime(NullLogger<ApplicationLifetime>.Instance),
            NullLogger<IntegrationHostLauncher>.Instance);

        await launcher.StartAsync(TestContext.Current.CancellationToken);
        await launcher.ReadyAsync(TestContext.Current.CancellationToken);
        await launcher.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task StartAsync_InvalidIntegrationFaultsReadiness()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ASPIRE_INTEGRATION_HOSTS_ENABLED"] = "true",
            ["IntegrationHosts:0:PackageName"] = "missing-language-and-entrypoint"
        }).Build();
        using var registry = new ExternalCapabilityRegistry(NullLogger<ExternalCapabilityRegistry>.Instance);
        await using var launcher = IntegrationHostTestServices.CreateLauncher(
            new LanguageSupportResolver(services, () => [], NullLogger<LanguageSupportResolver>.Instance),
            registry,
            configuration,
            new ApplicationLifetime(NullLogger<ApplicationLifetime>.Instance),
            NullLogger<IntegrationHostLauncher>.Instance);

        var startupException = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            launcher.StartAsync(TestContext.Current.CancellationToken));
        var readinessException = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            launcher.ReadyAsync(TestContext.Current.CancellationToken));

        Assert.Same(startupException, readinessException);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StartAsync_DisabledIntegrationHostsFaultReadinessBeforeBootstrap(bool bootstrap)
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ASPIRE_INTEGRATION_HOST_BOOTSTRAP"] = bootstrap.ToString(),
            ["IntegrationHosts:0:PackageName"] = "disabled-integration"
        }).Build();
        using var registry = new ExternalCapabilityRegistry(NullLogger<ExternalCapabilityRegistry>.Instance);
        await using var launcher = IntegrationHostTestServices.CreateLauncher(
            new LanguageSupportResolver(services, () => [], NullLogger<LanguageSupportResolver>.Instance),
            registry, configuration,
            new ApplicationLifetime(NullLogger<ApplicationLifetime>.Instance),
            NullLogger<IntegrationHostLauncher>.Instance);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            launcher.StartAsync(TestContext.Current.CancellationToken));
        var readinessException = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            launcher.ReadyAsync(TestContext.Current.CancellationToken));

        Assert.Equal("Integration hosts require ASPIRE_INTEGRATION_HOSTS_ENABLED=true.", exception.Message);
        Assert.Same(exception, readinessException);
    }

    [Fact]
    public async Task InitializeHostsAsync_WaitsForEveryRegistrationBeforeDiscovery()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        using var registry = new ExternalCapabilityRegistry(NullLogger<ExternalCapabilityRegistry>.Instance);
        await using var launcher = IntegrationHostTestServices.CreateLauncher(
            new LanguageSupportResolver(services, () => [], NullLogger<LanguageSupportResolver>.Instance),
            registry, new ConfigurationBuilder().Build(),
            new ApplicationLifetime(NullLogger<ApplicationLifetime>.Instance), NullLogger<IntegrationHostLauncher>.Instance);
        var discoveryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var firstConnection = new IntegrationHostTestConnection(_ =>
        {
            discoveryStarted.TrySetResult();
            return Task.FromResult(JsonSerializer.SerializeToElement(new[]
            {
                new { id = "test/first", method = "first", returnType = new { typeId = "void", category = "Primitive" } }
            }));
        });
        using var secondConnection = new IntegrationHostTestConnection(
            JsonSerializer.SerializeToElement(new[]
            {
                new { id = "test/second", method = "second", returnType = new { typeId = "void", category = "Primitive" } }
            }));
        registry.AddIntegrationHost(firstConnection.ServerRpc);

        var initialization = launcher.InitializeHostsAsync(
            2, Timeout.InfiniteTimeSpan, TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.False(initialization.IsCompleted);
        Assert.False(discoveryStarted.Task.IsCompleted);
        registry.AddIntegrationHost(secondConnection.ServerRpc);
        await initialization.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.True(registry.IsRegistered("test/first"));
        Assert.True(registry.IsRegistered("test/second"));
    }

    [Fact]
    public async Task InitializeHostsAsync_MissingRegistrationStopsDiscovery()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        using var registry = new ExternalCapabilityRegistry(NullLogger<ExternalCapabilityRegistry>.Instance);
        await using var launcher = IntegrationHostTestServices.CreateLauncher(
            new LanguageSupportResolver(services, () => [], NullLogger<LanguageSupportResolver>.Instance),
            registry, new ConfigurationBuilder().Build(),
            new ApplicationLifetime(NullLogger<ApplicationLifetime>.Instance), NullLogger<IntegrationHostLauncher>.Instance);
        using var connection = new IntegrationHostTestConnection(
            JsonSerializer.SerializeToElement(new[] { new { id = "test/partial" } }));
        registry.AddIntegrationHost(connection.ServerRpc);

        var exception = await Assert.ThrowsAsync<TimeoutException>(() =>
            launcher.InitializeHostsAsync(2, TimeSpan.Zero, TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));

        Assert.StartsWith("Only 1 of 2 integration hosts registered", exception.Message);
        Assert.False(registry.IsRegistered("test/partial"));
    }

    [Fact]
    public async Task InitializeHostsAsync_DisconnectedRegistrationCannotPublishPartialCapabilities()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        using var registry = new ExternalCapabilityRegistry(NullLogger<ExternalCapabilityRegistry>.Instance);
        await using var launcher = IntegrationHostTestServices.CreateLauncher(
            new LanguageSupportResolver(services, () => [], NullLogger<LanguageSupportResolver>.Instance),
            registry, new ConfigurationBuilder().Build(),
            new ApplicationLifetime(NullLogger<ApplicationLifetime>.Instance), NullLogger<IntegrationHostLauncher>.Instance);
        using var connection = new IntegrationHostTestConnection(
            JsonSerializer.SerializeToElement(new[] { new { id = "test/partial" } }));
        registry.AddIntegrationHost(connection.ServerRpc);
        registry.MarkHostUnavailable(connection.ServerRpc);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            launcher.InitializeHostsAsync(1, TimeSpan.Zero, TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));

        Assert.Equal("Only 0 of 1 integration hosts remain connected for capability discovery.", exception.Message);
        Assert.Throws<InvalidOperationException>(() => registry.AugmentContext(new AtsContext
        {
            Capabilities = [],
            HandleTypes = [],
            DtoTypes = [],
            EnumTypes = [],
            ExportedValues = [],
            Diagnostics = []
        }));
    }

    [Fact]
    public async Task InitializeHostsAsync_CancellationStopsWaitingForRegistration()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        using var registry = new ExternalCapabilityRegistry(NullLogger<ExternalCapabilityRegistry>.Instance);
        await using var launcher = IntegrationHostTestServices.CreateLauncher(
            new LanguageSupportResolver(services, () => [], NullLogger<LanguageSupportResolver>.Instance),
            registry,
            new ConfigurationBuilder().Build(),
            new ApplicationLifetime(NullLogger<ApplicationLifetime>.Instance), NullLogger<IntegrationHostLauncher>.Instance);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        var initialization = launcher.InitializeHostsAsync(
            1, Timeout.InfiniteTimeSpan, TimeSpan.FromSeconds(10), cancellation.Token);
        Assert.False(initialization.IsCompleted);
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => initialization);
    }

    [Fact]
    public async Task StopAsync_ExpiredTokenLeavesTheHostsStoppingAndDisposalWaitsForThem()
    {
        // The server's host passes one token to every hosted service's stop and cancels it once its shutdown timeout has
        // passed, for example after the applications that the integration hosts serve used it up. The launcher's stop
        // then returns with a warning, rather than failing the server's stop, and its disposal waits for the hosts.
        using var services = new ServiceCollection().BuildServiceProvider();
        using var workspace = TemporaryWorkspace.Create(output);
        var entryPoint = Path.Combine(workspace.Path, "host.mts");
        File.WriteAllText(entryPoint, string.Empty);
        var processes = new TestIntegrationHostProcessFactory
        {
            StartResult = true,
            RunningProcessId = int.MaxValue,
            ReleaseDisposal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        var settings = new IntegrationHostConfiguration(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ASPIRE_INTEGRATION_HOSTS_ENABLED"] = "true",
            ["REMOTE_APP_HOST_SOCKET_PATH"] = "test-socket",
            ["IntegrationHosts:0:Language"] = "test/launch",
            ["IntegrationHosts:0:PackageName"] = "example",
            ["IntegrationHosts:0:HostEntryPoint"] = entryPoint
        }).Build());
        var logger = new RecordingLogger<IntegrationHostLauncher>();
        using var registry = new ExternalCapabilityRegistry(NullLogger<ExternalCapabilityRegistry>.Instance);
        var launcher = new IntegrationHostLauncher(
            new IntegrationHostProcessLauncher(
                new LanguageSupportResolver(services, () => [typeof(TestIntegrationLanguageSupport).Assembly], NullLogger<LanguageSupportResolver>.Instance),
                settings, RemoteHostProfilingTelemetry.Disabled, logger, processes, TestTemporaryStorage.Create(), TimeProvider.System),
            registry, settings, new ApplicationLifetime(NullLogger<ApplicationLifetime>.Instance), logger, RemoteHostProfilingTelemetry.Disabled,
            TimeProvider.System);
        // The test host never registers, so the start waits for it until the stop cancels the wait.
        var starting = launcher.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            await processes.ChildStarted.Task.DefaultTimeout();
            using var expired = new CancellationTokenSource();
            expired.Cancel();

            await launcher.StopAsync(expired.Token).DefaultTimeout();

            Assert.Single(logger.Entries, entry =>
                entry.Level == LogLevel.Warning &&
                entry.Message == "The integration hosts didn't stop within the server's shutdown timeout, so they're stopped when the server is disposed.");
            var disposal = launcher.DisposeAsync().AsTask();
            Assert.False(disposal.IsCompleted);
            processes.ReleaseDisposal.TrySetResult();
            await disposal.DefaultTimeout();
            Assert.Equal(1, processes.DisposeCount);
        }
        finally
        {
            processes.ReleaseDisposal.TrySetResult();
            await launcher.DisposeAsync().AsTask().DefaultTimeout();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => starting).DefaultTimeout();
        }
    }

    [Fact]
    public void CreateProcessStartInfo_PreservesArgumentBoundariesAndExpandsEntryPoint()
    {
        var entryPoint = Path.GetFullPath(Path.Combine("integration packages", "host entry.mts"));
        var startInfo = IntegrationHostProcessLauncher.CreateProcessStartInfo(
            "integration-runtime",
            [
                "--no-install",
                "tsx",
                "{entryPoint}",
                "--entry={entryPoint}",
                "{entryPoint};{entryPoint}",
                "--label=a \"quoted\" value",
                @"C:\tools with spaces\trailing\",
                "\\\"",
                "",
                "{otherPlaceholder}"
            ],
            entryPoint,
            isWindows: false);

        Assert.Equal(
            [
                "--no-install",
                "tsx",
                entryPoint,
                $"--entry={entryPoint}",
                $"{entryPoint};{entryPoint}",
                "--label=a \"quoted\" value",
                @"C:\tools with spaces\trailing\",
                "\\\"",
                "",
                "{otherPlaceholder}"
            ],
            startInfo.ArgumentList.ToArray());
        Assert.Empty(startInfo.Arguments);
        Assert.Equal("integration-runtime", startInfo.FileName);
        Assert.Equal(Path.GetDirectoryName(entryPoint), startInfo.WorkingDirectory);
        Assert.False(startInfo.UseShellExecute);
        Assert.True(startInfo.RedirectStandardOutput);
        Assert.True(startInfo.RedirectStandardError);
    }

    [Fact]
    public void CreateProcessStartInfo_AllowsEmptyArgumentList()
    {
        var entryPoint = Path.GetFullPath("host.mts");

        var startInfo = IntegrationHostProcessLauncher.CreateProcessStartInfo("integration-runtime", [], entryPoint, isWindows: false);

        Assert.Empty(startInfo.ArgumentList);
        Assert.Empty(startInfo.Arguments);
    }

    [Theory]
    [InlineData("npx.cmd")]
    [InlineData("npx.CMD")]
    [InlineData("npx.bat")]
    public void CreateProcessStartInfo_WindowsBatchShim_UsesOuterQuotedCommand(string shim)
    {
        var command = $@"C:\Program Files\%TEMP%\nodejs\{shim}";
        var entryPoint = Path.GetFullPath(Path.Combine("integration %TEMP%! packages", "host entry.mts"));

        var startInfo = IntegrationHostProcessLauncher.CreateProcessStartInfo(
            command, ["--no-install", "tsx", "{entryPoint}", "", "literal %PATH%! & value"], entryPoint, isWindows: true);

        Assert.Equal(Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe", startInfo.FileName);
        Assert.Empty(startInfo.ArgumentList);
        Assert.Equal(
            "/D /V:OFF /S /C \"\"%ASPIRE_COMMAND_SHIM_PATH%\" \"%ASPIRE_COMMAND_SHIM_ARGUMENT_0%\" \"%ASPIRE_COMMAND_SHIM_ARGUMENT_1%\" \"%ASPIRE_COMMAND_SHIM_ARGUMENT_2%\" \"\" \"%ASPIRE_COMMAND_SHIM_ARGUMENT_4%\"\"",
            startInfo.Arguments);
        Assert.Equal(command, startInfo.Environment["ASPIRE_COMMAND_SHIM_PATH"]);
        Assert.Equal(
            ["--no-install", "tsx", entryPoint, "literal %PATH%! & value"],
            startInfo.Environment
                .Where(variable => variable.Key.StartsWith("ASPIRE_COMMAND_SHIM_ARGUMENT_", StringComparison.Ordinal))
                .OrderBy(variable => variable.Key, StringComparer.Ordinal)
                .Select(variable => variable.Value));
        Assert.False(startInfo.UseShellExecute);
        Assert.True(startInfo.RedirectStandardOutput);
        Assert.True(startInfo.RedirectStandardError);
    }
}

[CollectionDefinition(nameof(IntegrationHostLauncherTests), DisableParallelization = true)]
public sealed class IntegrationHostLauncherTestsCollection;
