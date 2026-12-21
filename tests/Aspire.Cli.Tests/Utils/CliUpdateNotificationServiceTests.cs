// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Cli.Interaction;
using Aspire.Cli.Npm;
using Aspire.Cli.NuGet;
using Aspire.Cli.Tests.Acquisition;
using Aspire.Cli.Tests.TestServices;
using Aspire.Cli.Utils;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Semver;
using NuGetPackage = Aspire.Shared.NuGetPackageCli;
using Microsoft.AspNetCore.InternalTesting;

namespace Aspire.Cli.Tests.Utils;

[Collection(EnvVarMutatingTestCollection.Name)]
public class CliUpdateNotificationServiceTests(ITestOutputHelper outputHelper)
{
    [Fact]
    public async Task PrereleaseWillRecommendUpgradeToPrereleaseOnSameVersionFamily()
    {
        var currentVersion = VersionHelper.GetDefaultTemplateVersion();
        TaskCompletionSource<string> suggestedVersionTcs = new();

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, configure =>
        {
            configure.NuGetPackageCacheFactory = (sp) =>
            {
                var cache = new FakeNuGetPackageCache { GetCliPackagesAsyncCallback = (_, _, _, _) => Task.FromResult<IEnumerable<NuGetPackage>>([
                    // Should be ignored because it's lower than current prerelease version.
                    new NuGetPackage { Id = "Aspire.Cli", Version = "9.3.1", Source = "nuget.org" },

                    // Should be selected because it is higher than 9.4.0-dev (dev and preview sort using alphabetical sort).
                    new NuGetPackage { Id = "Aspire.Cli", Version = "9.4.0-preview", Source = "nuget.org" }, 

                    // Should be ignored because it is lower than 9.4.0-dev (dev and preview sort using alpha).
                    new NuGetPackage { Id = "Aspire.Cli", Version = "9.4.0-beta", Source = "nuget.org" }
                ]) }; return cache;
            };

            configure.InteractionServiceFactory = (sp) =>
            {
                var interactionService = new TestInteractionService();
                interactionService.DisplayVersionUpdateNotificationCallback = (newerVersion) =>
                {
                    suggestedVersionTcs.SetResult(newerVersion);
                };

                return interactionService;
            };

            configure.CliUpdateNotifierFactory = sp => CreateCliUpdateNotifier(sp, "9.4.0-dev");
        });

        using var provider = services.BuildServiceProvider();
        var notifier = provider.GetRequiredService<ICliUpdateNotifier>();

        await notifier.CheckForCliUpdatesAsync(workspace.WorkspaceRoot, CancellationToken.None).DefaultTimeout();
        notifier.NotifyIfUpdateAvailable();
        var suggestedVersion = await suggestedVersionTcs.Task.DefaultTimeout();

        Assert.Equal("9.4.0-preview", suggestedVersion);
    }

    [Fact]
    public async Task PrereleaseWillRecommendUpgradeToStableInCurrentVersionFamily()
    {
        var currentVersion = VersionHelper.GetDefaultTemplateVersion();
        TaskCompletionSource<string> suggestedVersionTcs = new();

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, configure =>
        {
            configure.NuGetPackageCacheFactory = (sp) =>
            {
                var cache = new FakeNuGetPackageCache { GetCliPackagesAsyncCallback = (_, _, _, _) => Task.FromResult<IEnumerable<NuGetPackage>>([
                    // Should be selected because stable sorts higher than preview.
                    new NuGetPackage { Id = "Aspire.Cli", Version = "9.4.0", Source = "nuget.org" },

                    // Should be ignored because its prerelease but in a higher version family.
                    new NuGetPackage { Id = "Aspire.Cli", Version = "9.5.0-preview", Source = "nuget.org" },
                ]) }; return cache;
            };

            configure.InteractionServiceFactory = (sp) =>
            {
                var interactionService = new TestInteractionService();
                interactionService.DisplayVersionUpdateNotificationCallback = (newerVersion) =>
                {
                    suggestedVersionTcs.SetResult(newerVersion);
                };

                return interactionService;
            };

            configure.CliUpdateNotifierFactory = sp => CreateCliUpdateNotifier(sp, "9.4.0-dev");
        });

        using var provider = services.BuildServiceProvider();
        var notifier = provider.GetRequiredService<ICliUpdateNotifier>();

        await notifier.CheckForCliUpdatesAsync(workspace.WorkspaceRoot, CancellationToken.None).DefaultTimeout();
        notifier.NotifyIfUpdateAvailable();
        var suggestedVersion = await suggestedVersionTcs.Task.DefaultTimeout();

        Assert.Equal("9.4.0", suggestedVersion);
    }

    [Fact]
    public async Task StableWillOnlyRecommendGoingToNewerStable()
    {
        var currentVersion = VersionHelper.GetDefaultTemplateVersion();
        TaskCompletionSource<string> suggestedVersionTcs = new();

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, configure =>
        {
            configure.NuGetPackageCacheFactory = (sp) =>
            {
                var cache = new FakeNuGetPackageCache { GetCliPackagesAsyncCallback = (_, _, _, _) => Task.FromResult<IEnumerable<NuGetPackage>>([
                    // Should be ignored because its stable in a higher version family.
                    new NuGetPackage { Id = "Aspire.Cli", Version = "9.5.0", Source = "nuget.org" }, 

                    // Should be ignored because its prerelease but in a (even) higher version family.
                    new NuGetPackage { Id = "Aspire.Cli", Version = "9.6.0-preview", Source = "nuget.org" },
                ]) }; return cache;
            };

            configure.InteractionServiceFactory = (sp) =>
            {
                var interactionService = new TestInteractionService();
                interactionService.DisplayVersionUpdateNotificationCallback = (newerVersion) =>
                {
                    suggestedVersionTcs.SetResult(newerVersion);
                };

                return interactionService;
            };

            configure.CliUpdateNotifierFactory = sp => CreateCliUpdateNotifier(sp, "9.4.0");
        });

        using var provider = services.BuildServiceProvider();
        var notifier = provider.GetRequiredService<ICliUpdateNotifier>();

        await notifier.CheckForCliUpdatesAsync(workspace.WorkspaceRoot, CancellationToken.None).DefaultTimeout();
        notifier.NotifyIfUpdateAvailable();
        var suggestedVersion = await suggestedVersionTcs.Task.DefaultTimeout();

        Assert.Equal("9.5.0", suggestedVersion);
    }

    [Fact]
    public void NotifyIfUpdateAvailable_WithoutCachedPackages_DoesNotNotify()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, configure =>
        {
            configure.InteractionServiceFactory = sp =>
            {
                var interactionService = new TestInteractionService();
                interactionService.DisplayVersionUpdateNotificationCallback = _ =>
                {
                    Assert.Fail("Should not notify before package metadata has been cached.");
                };

                return interactionService;
            };

            configure.CliUpdateNotifierFactory = sp => CreateCliUpdateNotifier(sp, "9.4.0");
        });

        using var provider = services.BuildServiceProvider();
        var notifier = provider.GetRequiredService<ICliUpdateNotifier>();

        notifier.NotifyIfUpdateAvailable();
    }

    [Fact]
    public async Task NotifyIfUpdateAvailable_UsesDotnetToolCommandForNativeAotToolStorePath()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        TestInteractionService? interactionService = null;

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, configure =>
        {
            UseProcessPath(configure, "/home/test/.dotnet/tools/.store/aspire.cli/9.4.0/aspire.cli.linux-x64/9.4.0/tools/any/linux-x64/aspire");

            configure.NuGetPackageCacheFactory = _ => new FakeNuGetPackageCache
            {
                GetCliPackagesAsyncCallback = (_, _, _, _) => Task.FromResult<IEnumerable<NuGetPackage>>([
                    new NuGetPackage { Id = "Aspire.Cli", Version = "9.5.0", Source = "nuget.org" }
                ])
            };

            configure.InteractionServiceFactory = _ =>
            {
                interactionService = new TestInteractionService();
                return interactionService;
            };

            configure.CliUpdateNotifierFactory = sp => CreateCliUpdateNotifier(sp, "9.4.0");
        });

        using var provider = services.BuildServiceProvider();
        var notifier = provider.GetRequiredService<ICliUpdateNotifier>();

        await notifier.CheckForCliUpdatesAsync(workspace.WorkspaceRoot, CancellationToken.None).DefaultTimeout();
        notifier.NotifyIfUpdateAvailable();

        Assert.NotNull(interactionService);
        Assert.Equal("dotnet tool update -g Aspire.Cli", interactionService.LastVersionUpdateCommand);
    }

    [Fact]
    public async Task GetVersionStatusAsync_DotnetToolWithInheritedNpmMarker_UsesNuGet()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var npmCallCount = 0;

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, configure =>
        {
            UseProcessPath(configure, "/home/test/.dotnet/tools/.store/aspire.cli/9.4.0/aspire.cli.linux-x64/9.4.0/tools/any/linux-x64/aspire");
            configure.NuGetPackageCacheFactory = _ => new FakeNuGetPackageCache
            {
                GetCliPackagesAsyncCallback = (_, _, _, _) => Task.FromResult<IEnumerable<NuGetPackage>>([
                    new NuGetPackage { Id = "Aspire.Cli", Version = "9.5.0", Source = "nuget.org" }
                ])
            };
            configure.NpmRunnerFactory = _ => new FakeNpmRunner
            {
                GetLatestVersionAsyncCallback = (_, _) =>
                {
                    Interlocked.Increment(ref npmCallCount);
                    return Task.FromResult(SemVersion.Parse("99.0.0", SemVersionStyles.Strict));
                }
            };
            configure.CliUpdateNotifierFactory = sp => CreateCliUpdateNotifier(sp, "9.4.0");
        });

        UseNpmInstallEnvironment(services);
        using var provider = services.BuildServiceProvider();
        var notifier = provider.GetRequiredService<ICliUpdateNotifier>();

        var status = await notifier.GetVersionStatusAsync(workspace.WorkspaceRoot, CancellationToken.None).DefaultTimeout();

        Assert.Equal(0, npmCallCount);
        Assert.Equal("9.5.0", status.LatestVersion);
        Assert.Equal("dotnet tool update -g Aspire.Cli", status.UpdateCommand);
    }

    [Fact]
    public async Task NotifyIfUpdateAvailable_UsesToolPathCommandForCustomToolPath()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var toolPath = Path.Combine(workspace.CreateDirectory("install").FullName, "custom tool path");
        var processPath = CreateCustomToolPathInstall(toolPath);
        TestInteractionService? interactionService = null;

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, configure =>
        {
            UseProcessPath(configure, processPath);

            configure.NuGetPackageCacheFactory = _ => new FakeNuGetPackageCache
            {
                GetCliPackagesAsyncCallback = (_, _, _, _) => Task.FromResult<IEnumerable<NuGetPackage>>([
                    new NuGetPackage { Id = "Aspire.Cli", Version = "9.5.0", Source = "nuget.org" }
                ])
            };

            configure.InteractionServiceFactory = _ =>
            {
                interactionService = new TestInteractionService();
                return interactionService;
            };

            configure.CliUpdateNotifierFactory = sp => CreateCliUpdateNotifier(sp, "9.4.0");
        });

        using var provider = services.BuildServiceProvider();
        var notifier = provider.GetRequiredService<ICliUpdateNotifier>();

        await notifier.CheckForCliUpdatesAsync(workspace.WorkspaceRoot, CancellationToken.None).DefaultTimeout();
        notifier.NotifyIfUpdateAvailable();

        Assert.NotNull(interactionService);
        Assert.Equal($"dotnet tool update --tool-path \"{toolPath}\" Aspire.Cli", interactionService.LastVersionUpdateCommand);
    }

    [Fact]
    public async Task NotifyIfUpdateAvailable_UsesAspireUpdateCommandForStandaloneArchivePath()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        TestInteractionService? interactionService = null;

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, configure =>
        {
            UseProcessPath(configure, "/home/test/.aspire/bin/aspire");

            configure.NuGetPackageCacheFactory = _ => new FakeNuGetPackageCache
            {
                GetCliPackagesAsyncCallback = (_, _, _, _) => Task.FromResult<IEnumerable<NuGetPackage>>([
                    new NuGetPackage { Id = "Aspire.Cli", Version = "9.5.0", Source = "nuget.org" }
                ])
            };

            configure.InteractionServiceFactory = _ =>
            {
                interactionService = new TestInteractionService();
                return interactionService;
            };

            configure.CliUpdateNotifierFactory = sp => CreateCliUpdateNotifier(sp, "9.4.0");
        });

        using var provider = services.BuildServiceProvider();
        var notifier = provider.GetRequiredService<ICliUpdateNotifier>();

        await notifier.CheckForCliUpdatesAsync(workspace.WorkspaceRoot, CancellationToken.None).DefaultTimeout();
        notifier.NotifyIfUpdateAvailable();

        Assert.NotNull(interactionService);
        Assert.Equal("aspire update", interactionService.LastVersionUpdateCommand);
    }

    [Fact]
    public async Task NotifyIfUpdateAvailable_UsesNpmVersionForNpmInstall()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        using var npmScope = NpmInstallDetection.UseEnvironmentForTesting(new Dictionary<string, string?>());
        var nuGetCallCount = 0;
        TestInteractionService? interactionService = null;

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, configure =>
        {
            UseProcessPath(configure, "/home/test/.aspire/bin/aspire");

            configure.NuGetPackageCacheFactory = _ => new FakeNuGetPackageCache
            {
                GetCliPackagesAsyncCallback = (_, _, _, _) =>
                {
                    Interlocked.Increment(ref nuGetCallCount);
                    return Task.FromResult<IEnumerable<NuGetPackage>>(
                    [
                        new NuGetPackage { Id = "Aspire.Cli", Version = "99.0.0", Source = "nuget.org" }
                    ]);
                }
            };

            configure.NpmRunnerFactory = _ => new FakeNpmRunner
            {
                GetLatestVersionAsyncCallback = (packageName, _) =>
                {
                    Assert.Equal(NpmInstallDetection.ExpectedPackageName, packageName);
                    return Task.FromResult(SemVersion.Parse("9.5.0", SemVersionStyles.Strict));
                }
            };

            configure.InteractionServiceFactory = _ =>
            {
                interactionService = new TestInteractionService
                {
                    DisplayVersionUpdateNotificationCallback = version => Assert.Equal("9.5.0", version)
                };
                return interactionService;
            };

            configure.CliUpdateNotifierFactory = sp => CreateCliUpdateNotifier(sp, "9.4.0");
        });

        UseNpmInstallEnvironment(services);
        using var provider = services.BuildServiceProvider();
        var notifier = provider.GetRequiredService<ICliUpdateNotifier>();

        await notifier.CheckForCliUpdatesAsync(workspace.WorkspaceRoot, CancellationToken.None).DefaultTimeout();
        notifier.NotifyIfUpdateAvailable();

        Assert.NotNull(interactionService);
        Assert.Equal(0, nuGetCallCount);
        Assert.Equal("npm install -g @microsoft/aspire-cli@latest", interactionService.LastVersionUpdateCommand);
        Assert.True(notifier.IsUpdateAvailable());
    }

    [Fact]
    public async Task NotifyIfUpdateAvailable_ConcurrentRefreshUsesConsistentCachedVersions()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var currentVersionLookupStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCurrentVersionLookup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var npmRefreshStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseNpmRefresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var notificationVersion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var npmCallCount = 0;
        TestInteractionService? interactionService = null;

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, configure =>
        {
            UseProcessPath(configure, "/home/test/.aspire/bin/aspire");
            configure.NpmRunnerFactory = _ => new FakeNpmRunner
            {
                GetLatestVersionAsyncCallback = async (_, cancellationToken) =>
                {
                    if (Interlocked.Increment(ref npmCallCount) == 1)
                    {
                        return SemVersion.Parse("9.5.0", SemVersionStyles.Strict);
                    }

                    npmRefreshStarted.TrySetResult();
                    await releaseNpmRefresh.Task.WaitAsync(cancellationToken);
                    return SemVersion.Parse("9.6.0", SemVersionStyles.Strict);
                }
            };
            configure.InteractionServiceFactory = _ =>
            {
                interactionService = new TestInteractionService
                {
                    DisplayVersionUpdateNotificationCallback = version => notificationVersion.TrySetResult(version)
                };
                return interactionService;
            };
            configure.CliUpdateNotifierFactory = sp => CreateCliUpdateNotifier(
                sp,
                "9.4.0",
                () =>
                {
                    currentVersionLookupStarted.TrySetResult();
                    releaseCurrentVersionLookup.Task.GetAwaiter().GetResult();
                });
        });

        UseNpmInstallEnvironment(services);
        using var provider = services.BuildServiceProvider();
        var notifier = provider.GetRequiredService<ICliUpdateNotifier>();

        await notifier.CheckForCliUpdatesAsync(workspace.WorkspaceRoot, CancellationToken.None).DefaultTimeout();
        var notificationTask = Task.Run(notifier.NotifyIfUpdateAvailable);
        Task? refreshTask = null;

        try
        {
            await currentVersionLookupStarted.Task.WaitAsync(TestContext.Current.CancellationToken).DefaultTimeout();
            refreshTask = notifier.CheckForCliUpdatesAsync(workspace.WorkspaceRoot, CancellationToken.None);
            await npmRefreshStarted.Task.WaitAsync(TestContext.Current.CancellationToken).DefaultTimeout();
            releaseCurrentVersionLookup.TrySetResult();
            await notificationTask.DefaultTimeout();
        }
        finally
        {
            releaseCurrentVersionLookup.TrySetResult();
            releaseNpmRefresh.TrySetResult();
        }

        await notificationTask.DefaultTimeout();
        if (refreshTask is not null)
        {
            await refreshTask.DefaultTimeout();
        }

        Assert.NotNull(interactionService);
        Assert.True(notificationVersion.Task.IsCompleted);
        Assert.Equal("9.5.0", await notificationVersion.Task);
    }

    [Fact]
    public async Task GetVersionStatusAsync_UsesInjectedEnvironmentInsteadOfAmbientNpmMarker()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        using var npmScope = NpmInstallDetection.UseEnvironmentForTesting(CreateNpmInstallEnvironment());

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, configure =>
        {
            UseProcessPath(configure, "/home/test/.aspire/bin/aspire");
            configure.NuGetPackageCacheFactory = _ => new FakeNuGetPackageCache
            {
                GetCliPackagesAsyncCallback = (_, _, _, _) => Task.FromResult<IEnumerable<NuGetPackage>>([
                    new NuGetPackage { Id = "Aspire.Cli", Version = "9.5.0", Source = "nuget.org" }
                ])
            };
            configure.CliUpdateNotifierFactory = sp => CreateCliUpdateNotifier(sp, "9.4.0");
        });

        using var provider = services.BuildServiceProvider();
        var notifier = provider.GetRequiredService<ICliUpdateNotifier>();

        var status = await notifier.GetVersionStatusAsync(workspace.WorkspaceRoot, CancellationToken.None).DefaultTimeout();

        Assert.Equal("9.5.0", status.LatestVersion);
        Assert.Equal("aspire update", status.UpdateCommand);
    }

    [Theory]
    [InlineData("9.4.0")]
    [InlineData("9.3.0")]
    [InlineData("9.4.0-preview.1")]
    public async Task NotifyIfUpdateAvailable_DoesNotNotifyWhenNpmLatestIsNotNewer(string latestVersion)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, configure =>
        {
            configure.NpmRunnerFactory = _ => new FakeNpmRunner
            {
                LatestVersion = SemVersion.Parse(latestVersion, SemVersionStyles.Strict)
            };
            configure.InteractionServiceFactory = _ => new TestInteractionService
            {
                DisplayVersionUpdateNotificationCallback = _ =>
                    Assert.Fail("An equal or older npm latest version must not produce an update notification.")
            };
            configure.CliUpdateNotifierFactory = sp => CreateCliUpdateNotifier(sp, "9.4.0");
        });

        UseNpmInstallEnvironment(services);
        using var provider = services.BuildServiceProvider();
        var notifier = provider.GetRequiredService<ICliUpdateNotifier>();

        await notifier.CheckForCliUpdatesAsync(workspace.WorkspaceRoot, CancellationToken.None).DefaultTimeout();
        notifier.NotifyIfUpdateAvailable();

        Assert.False(notifier.IsUpdateAvailable());
    }

    [Fact]
    public async Task GetVersionStatusAsync_NpmFailureReturnsErrorAndCanRetry()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var callCount = 0;

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, configure =>
        {
            configure.NpmRunnerFactory = _ => new FakeNpmRunner
            {
                GetLatestVersionAsyncCallback = (_, _) =>
                {
                    var call = Interlocked.Increment(ref callCount);
                    return call == 1
                        ? Task.FromException<SemVersion>(new HttpRequestException("registry unreachable"))
                        : Task.FromResult(SemVersion.Parse("9.5.0", SemVersionStyles.Strict));
                }
            };
            configure.CliUpdateNotifierFactory = sp => CreateCliUpdateNotifier(sp, "9.4.0");
        });

        UseNpmInstallEnvironment(services);
        using var provider = services.BuildServiceProvider();
        var notifier = provider.GetRequiredService<ICliUpdateNotifier>();

        var failedStatus = await notifier.GetVersionStatusAsync(workspace.WorkspaceRoot, CancellationToken.None).DefaultTimeout();

        Assert.Equal("registry unreachable", failedStatus.UpdateCheckError);
        Assert.Null(failedStatus.LatestVersion);

        // A failed lookup must not be cached: doctor has to be able to retry after a transient
        // registry failure during the background notification check.
        var retriedStatus = await notifier.GetVersionStatusAsync(workspace.WorkspaceRoot, CancellationToken.None).DefaultTimeout();

        Assert.Null(retriedStatus.UpdateCheckError);
        Assert.Equal("9.5.0", retriedStatus.LatestVersion);
        Assert.Equal(2, callCount);
    }

    [Fact]
    public async Task GetVersionStatusAsync_NpmTimeoutReportsTimeoutMessage()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, configure =>
        {
            configure.NpmRunnerFactory = _ => new FakeNpmRunner
            {
                LatestVersionFailure = new TimeoutException("Timed out after 10 seconds while resolving @microsoft/aspire-cli@latest through npm.")
            };
            configure.CliUpdateNotifierFactory = sp => CreateCliUpdateNotifier(sp, "9.4.0");
        });

        UseNpmInstallEnvironment(services);
        using var provider = services.BuildServiceProvider();
        var notifier = provider.GetRequiredService<ICliUpdateNotifier>();

        var status = await notifier.GetVersionStatusAsync(workspace.WorkspaceRoot, CancellationToken.None).DefaultTimeout();

        Assert.Equal(
            "Timed out after 10 seconds while resolving @microsoft/aspire-cli@latest through npm.",
            status.UpdateCheckError);
        Assert.Null(status.LatestVersion);
    }

    [Fact]
    public async Task GetVersionStatusAsync_CallerCancellationPropagatesFromNpmLookup()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, configure =>
        {
            configure.CliUpdateNotifierFactory = sp => CreateCliUpdateNotifier(sp, "9.4.0");
        });

        UseNpmInstallEnvironment(services);
        using var provider = services.BuildServiceProvider();
        var notifier = provider.GetRequiredService<ICliUpdateNotifier>();

        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        // Cancellation must surface rather than being reported as an update-check error, because
        // callers treat cancellation as "no answer yet" instead of "the registry said no".
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => notifier.GetVersionStatusAsync(workspace.WorkspaceRoot, cancellation.Token)).DefaultTimeout();
    }

    [Fact]
    public async Task GetVersionStatusAsync_CallerCancellationWhileNpmCheckIsRunning_Propagates()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var npmCheckStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, configure =>
        {
            configure.NpmRunnerFactory = _ => new FakeNpmRunner
            {
                GetLatestVersionAsyncCallback = async (_, cancellationToken) =>
                {
                    npmCheckStarted.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                    return new SemVersion(9, 5, 0);
                }
            };
            configure.CliUpdateNotifierFactory = sp => CreateCliUpdateNotifier(sp, "9.4.0");
        });

        UseNpmInstallEnvironment(services);
        using var provider = services.BuildServiceProvider();
        var notifier = provider.GetRequiredService<ICliUpdateNotifier>();
        using var cancellation = new CancellationTokenSource();

        var statusTask = notifier.GetVersionStatusAsync(workspace.WorkspaceRoot, cancellation.Token);

        await npmCheckStarted.Task.WaitAsync(TestContext.Current.CancellationToken).DefaultTimeout();
        await cancellation.CancelAsync();

        // Cancellation must bubble out instead of being reported as an update-check failure.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => statusTask).DefaultTimeout();
    }

    [Fact]
    public async Task StableWillNotRecommendUpdatingToPreview()
    {
        var currentVersion = VersionHelper.GetDefaultTemplateVersion();

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, configure =>
        {
            configure.NuGetPackageCacheFactory = (sp) =>
            {
                var cache = new FakeNuGetPackageCache { GetCliPackagesAsyncCallback = (_, _, _, _) => Task.FromResult<IEnumerable<NuGetPackage>>([
                    new NuGetPackage { Id = "Aspire.Cli", Version = "9.4.0-preview", Source = "nuget.org" },
                    new NuGetPackage { Id = "Aspire.Cli", Version = "9.5.0-preview", Source = "nuget.org" },
                ]) }; return cache;
            };

            configure.InteractionServiceFactory = (sp) =>
            {
                var interactionService = new TestInteractionService();
                interactionService.DisplayVersionUpdateNotificationCallback = (newerVersion) =>
                {
                    Assert.Fail("Should not suggest a preview version when current version is stable.");
                };

                return interactionService;
            };

            configure.CliUpdateNotifierFactory = sp => CreateCliUpdateNotifier(sp, "9.4.0");
        });

        using var provider = services.BuildServiceProvider();
        var notifier = provider.GetRequiredService<ICliUpdateNotifier>();

        await notifier.CheckForCliUpdatesAsync(workspace.WorkspaceRoot, CancellationToken.None).DefaultTimeout();
        notifier.NotifyIfUpdateAvailable();
    }

    [Fact]
    public async Task NotifyIfUpdateAvailableAsync_WithNewerStableVersion_DoesNotThrow()
    {
        // Arrange
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);

        // Replace the NuGetPackageCache with our test implementation
        var nugetCache = new FakeNuGetPackageCache
        {
            GetCliPackagesAsyncCallback = (_, _, _, _) => Task.FromResult<IEnumerable<NuGetPackage>>([
                new NuGetPackage { Id = "Aspire.Cli", Version = "9.0.0", Source = "nuget.org" }
            ])
        };
        services.AddSingleton<INuGetPackageCache>(nugetCache);
        services.AddSingleton<ICliUpdateNotifier, CliUpdateNotifier>();

        using var provider = services.BuildServiceProvider();
        var service = provider.GetRequiredService<ICliUpdateNotifier>();

        // Act & Assert (should not throw)
        await service.CheckForCliUpdatesAsync(workspace.WorkspaceRoot, CancellationToken.None).DefaultTimeout();
        service.NotifyIfUpdateAvailable();
    }

    [Fact]
    public async Task NotifyIfUpdateAvailableAsync_WithEmptyPackages_DoesNotThrow()
    {
        // Arrange
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);

        // Replace the NuGetPackageCache with our test implementation
        services.AddSingleton<INuGetPackageCache>(new FakeNuGetPackageCache());
        services.AddSingleton<ICliUpdateNotifier, CliUpdateNotifier>();

        using var provider = services.BuildServiceProvider();
        var service = provider.GetRequiredService<ICliUpdateNotifier>();

        // Act & Assert (should not throw)
        await service.CheckForCliUpdatesAsync(workspace.WorkspaceRoot, CancellationToken.None).DefaultTimeout();
        service.NotifyIfUpdateAvailable();
    }

    private static string CreateCustomToolPathInstall(string toolPath)
    {
        var processPath = Path.Combine(toolPath, GetAspireExecutableName());
        var storeExecutablePath = Path.Combine(
            toolPath,
            ".store",
            "aspire.cli",
            "9.4.0",
            "aspire.cli.linux-x64",
            "9.4.0",
            "tools",
            "any",
            "linux-x64",
            GetAspireExecutableName());

        Directory.CreateDirectory(toolPath);
        Directory.CreateDirectory(Path.GetDirectoryName(storeExecutablePath)!);
        File.WriteAllText(processPath, string.Empty);
        File.WriteAllText(storeExecutablePath, string.Empty);

        return processPath;
    }

    private static string GetAspireExecutableName()
    {
        return OperatingSystem.IsWindows() ? "aspire.exe" : "aspire";
    }

    private static IReadOnlyDictionary<string, string?> CreateNpmInstallEnvironment()
    {
        return new Dictionary<string, string?>
        {
            [NpmInstallDetection.PackageEnvironmentVariableName] = NpmInstallDetection.ExpectedPackageName,
            [NpmInstallDetection.PackageVersionEnvironmentVariableName] = "9.4.0",
            [NpmInstallDetection.PackageRidEnvironmentVariableName] = "linux-x64"
        };
    }

    private static void UseProcessPath(CliServiceCollectionTestOptions options, string? processPath)
    {
        options.ProcessPathProviderFactory = _ => new TestProcessPathProvider(processPath);
    }

    private static void UseNpmInstallEnvironment(IServiceCollection services)
    {
        services.AddSingleton<IEnvironment>(new TestEnvironment(CreateNpmInstallEnvironment()));
    }

    private static CliUpdateNotifierWithPackageVersionOverride CreateCliUpdateNotifier(
        IServiceProvider serviceProvider,
        string currentVersion,
        Action? currentVersionCallback = null)
    {
        return new CliUpdateNotifierWithPackageVersionOverride(
            currentVersion,
            serviceProvider.GetRequiredService<ILogger<CliUpdateNotifier>>(),
            serviceProvider.GetRequiredService<INuGetPackageCache>(),
            serviceProvider.GetRequiredService<INpmRunner>(),
            serviceProvider.GetRequiredService<IInteractionService>(),
            serviceProvider.GetRequiredService<IProcessPathProvider>(),
            serviceProvider.GetRequiredService<IEnvironment>(),
            serviceProvider.GetRequiredService<CliExecutionContext>(),
            currentVersionCallback);
    }
}

internal sealed class CliUpdateNotifierWithPackageVersionOverride(
    string currentVersion,
    ILogger<CliUpdateNotifier> logger,
    INuGetPackageCache nuGetPackageCache,
    INpmRunner npmRunner,
    IInteractionService interactionService,
    IProcessPathProvider processPathProvider,
    IEnvironment environment,
    CliExecutionContext executionContext,
    Action? currentVersionCallback = null)
    : CliUpdateNotifier(
        logger,
        nuGetPackageCache,
        npmRunner,
        interactionService,
        processPathProvider,
        environment,
        executionContext)
{
    protected override SemVersion? GetCurrentVersion()
    {
        currentVersionCallback?.Invoke();
        return SemVersion.Parse(currentVersion, SemVersionStyles.Strict);
    }
}