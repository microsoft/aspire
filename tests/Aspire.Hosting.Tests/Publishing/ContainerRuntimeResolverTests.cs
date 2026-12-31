// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIRECONTAINERRUNTIME001

using Aspire.Hosting.Dcp;
using Aspire.Hosting.Publishing;
using Aspire.Hosting.Utils;
using Aspire.Shared;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Aspire.Hosting.Tests.Publishing;

public class ContainerRuntimeResolverTests
{
    private static ContainerRuntimeResolver CreateResolver(
        string? configuredRuntime = null,
        IServiceProvider? serviceProvider = null,
        Func<ILogger, CancellationToken, Task<ContainerRuntimeInfo?>>? detectRuntimeAsync = null)
    {
        var services = new ServiceCollection();
        services.AddKeyedSingleton<IContainerRuntime, FakeContainerRuntime>("docker");
        services.AddKeyedSingleton<IContainerRuntime, FakeContainerRuntime>("podman");
        services.AddKeyedSingleton<IContainerRuntime, FakeContainerRuntime>("wslc");
        var sp = serviceProvider ?? services.BuildServiceProvider();

        var dcpOptions = Options.Create(new DcpOptions { ContainerRuntime = configuredRuntime });
        return new ContainerRuntimeResolver(sp, dcpOptions, NullLoggerFactory.Instance)
        {
            // Detection must not reach the installed runtimes: starting the real wslc.exe boots a VM that
            // can freeze hosted Windows runners. See https://github.com/microsoft/aspire/issues/21570
            DetectRuntimeAsync = detectRuntimeAsync ?? ((_, _) => throw new InvalidOperationException("This test should not detect a container runtime."))
        };
    }

    [Fact]
    public async Task ResolveAsync_ReturnsSameInstance_OnSubsequentCalls()
    {
        var resolver = CreateResolver(configuredRuntime: "docker");

        var first = await resolver.ResolveAsync();
        var second = await resolver.ResolveAsync();

        Assert.Same(first, second);
    }

    [Fact]
    public async Task ResolveAsync_ReturnsSameTask_WhenCached()
    {
        var resolver = CreateResolver(configuredRuntime: "docker");

        var task1 = resolver.ResolveAsync();
        var task2 = resolver.ResolveAsync();

        Assert.Same(task1, task2);
        await task1;
    }

    [Theory]
    [InlineData("podman")]
    [InlineData("PODMAN")]
    [InlineData("Docker")]
    [InlineData("wslc")]
    [InlineData("WSLC")]
    public async Task ResolveAsync_ConfiguredRuntime_ReturnsKeyedService(string configuredRuntime)
    {
        var resolver = CreateResolver(configuredRuntime);

        var runtime = await resolver.ResolveAsync();

        Assert.NotNull(runtime);
    }

    [Fact]
    public async Task ResolveAsync_BuiltInWslcIsWindowsOnly()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        builder.Services.Configure<DcpOptions>(options => options.ContainerRuntime = "WSLC");
        using var app = builder.Build();
        var resolver = app.Services.GetRequiredService<IContainerRuntimeResolver>();

        if (OperatingSystem.IsWindows())
        {
            Assert.IsType<WslcContainerRuntime>(await resolver.ResolveAsync());
        }
        else
        {
            var exception = await Assert.ThrowsAsync<DistributedApplicationException>(
                () => resolver.ResolveAsync());
            Assert.Equal(
                "WSLc container publishing is only supported on Windows. Use Docker or Podman on this host.",
                exception.Message);
        }
    }

    [Fact]
    public async Task ResolveAsync_CustomConfiguredRuntime_PreservesKeyedRegistration()
    {
        var services = new ServiceCollection();
        services.AddKeyedSingleton<IContainerRuntime, FakeContainerRuntime>("custom-runtime");
        using var provider = services.BuildServiceProvider();
        var resolver = CreateResolver("custom-runtime", provider);

        Assert.Same(provider.GetRequiredKeyedService<IContainerRuntime>("custom-runtime"), await resolver.ResolveAsync());
    }

    [Fact]
    public async Task ResolveAsync_AfterCancellation_RetriesWithNewToken()
    {
        var detections = 0;
        var resolver = CreateResolver(detectRuntimeAsync: (_, cancellationToken) =>
        {
            detections++;
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<ContainerRuntimeInfo?>(new ContainerRuntimeInfo
            {
                Key = KnownContainerRuntimes.Docker,
                Executable = "docker",
                Name = "Docker",
                IsInstalled = true,
                IsRunning = true
            });
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => resolver.ResolveAsync(new CancellationToken(canceled: true)));

        // A valid token must detect again instead of returning the cached cancellation.
        Assert.NotNull(await resolver.ResolveAsync(CancellationToken.None));
        Assert.Equal(2, detections);
    }
}
