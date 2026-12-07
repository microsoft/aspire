// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIREINTERACTION001 // IInteractionService is experimental.
#pragma warning disable ASPIREPERSISTENCE001 // WithPersistentLifetime is experimental.

using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Eventing;
using Aspire.Hosting.Maui;
using Aspire.Hosting.Maui.Annotations;
using Aspire.Hosting.Maui.Lifecycle;
using Aspire.Hosting.Maui.Utilities;
using Aspire.Hosting.Tests.Utils;
using Aspire.Hosting.Utils;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aspire.Hosting.Tests;

public class MauiEmulatorSelectionTests(ITestOutputHelper outputHelper)
{
    private static readonly object s_androidSdkEnvironmentLock = new();

    [Fact]
    public void ParseAvdList_WithMultipleAvds_ReturnsAll()
    {
        var result = AndroidEmulatorEnumerator.ParseAvdList("""
            Pixel_5_API_35
            Pixel_9_API_36
            """);

        Assert.Collection(
            result,
            option =>
            {
                Assert.Equal("Pixel_5_API_35", option.Id);
                Assert.Equal("Pixel 5 API 35", option.DisplayName);
            },
            option =>
            {
                Assert.Equal("Pixel_9_API_36", option.Id);
                Assert.Equal("Pixel 9 API 36", option.DisplayName);
            });
    }

    [Fact]
    public void ParseAvdList_FiltersNoisyOutput()
    {
        var result = AndroidEmulatorEnumerator.ParseAvdList("""
            INFO    | Storing crashdata in: /tmp/android-user/emu-crash-35.1.20.db
            WARNING | unexpected diagnostic
            Pixel_5_API_35
            Pixel.Tablet_API_36
            Pixel Tablet API 36
            INFO_Phone_API_36
            """);

        Assert.Collection(
            result,
            option => Assert.Equal("Pixel_5_API_35", option.Id),
            option => Assert.Equal("Pixel.Tablet_API_36", option.Id),
            option =>
            {
                Assert.Equal("Pixel Tablet API 36", option.Id);
                Assert.Equal("Pixel Tablet API 36", option.DisplayName);
            },
            option => Assert.Equal("INFO_Phone_API_36", option.Id));
    }

    [Fact]
    public void ParseRunningEmulatorSerials_ReturnsOnlineAndStartingEmulators()
    {
        var serials = AndroidEmulatorEnumerator.ParseRunningEmulatorSerials("""
            List of devices attached
            emulator-5554	device
            emulator-5556	offline
            R5CT	device
            emulator-5558	device product:sdk_gphone64_arm64
            """);

        Assert.Equal(["emulator-5554", "emulator-5556", "emulator-5558"], serials);
    }

    [Fact]
    public void ParseAvdNameForRunningEmulator_IgnoresOkLine()
    {
        var avdName = AndroidEmulatorEnumerator.ParseAvdNameForRunningEmulator("""
            Pixel_5_API_35
            OK
            """);

        Assert.Equal("Pixel_5_API_35", avdName);
    }

    [Fact]
    public void FindAndroidToolPath_FallsBackToAndroidSdkRootWhenAndroidHomeDoesNotContainTool()
    {
        using var androidHome = TemporaryWorkspace.Create(outputHelper);
        using var androidSdkRoot = TemporaryWorkspace.Create(outputHelper);
        var relativePath = Path.Combine("emulator", "emulator");
        var expectedPath = Path.Combine(androidSdkRoot.Path, relativePath);
        if (OperatingSystem.IsWindows())
        {
            expectedPath += ".exe";
        }

        Directory.CreateDirectory(Path.GetDirectoryName(expectedPath)!);
        File.WriteAllText(expectedPath, string.Empty);

        WithAndroidSdkEnvironment(androidHome.Path, androidSdkRoot.Path, () =>
        {
            var path = AndroidEmulatorEnumerator.FindAndroidToolPath("emulator", relativePath);

            Assert.Equal(expectedPath, path);
        });
    }

    [Fact]
    public void GetAndroidSdkRoots_UsesEnvironmentVariablesBeforePlatformDefaults()
    {
        var userProfile = Path.Combine("home", "user");
        var localApplicationData = Path.Combine(userProfile, "AppData", "Local");

        var roots = AndroidEmulatorEnumerator.GetAndroidSdkRoots(
            androidHome: Path.Combine("custom", "android-home"),
            androidSdkRoot: Path.Combine("custom", "android-sdk-root"),
            userProfile,
            localApplicationData,
            isWindows: true,
            isMacOS: false);

        Assert.Equal(
            [
                Path.Combine("custom", "android-home"),
                Path.Combine("custom", "android-sdk-root"),
                Path.Combine(localApplicationData, "Android", "Sdk")
            ],
            roots);
    }

    [Fact]
    public void GetAndroidSdkRoots_AddsPlatformDefaultSdkRoots()
    {
        var userProfile = Path.Combine("home", "user");
        var localApplicationData = Path.Combine(userProfile, "AppData", "Local");

        var windowsRoots = AndroidEmulatorEnumerator.GetAndroidSdkRoots(
            androidHome: null,
            androidSdkRoot: null,
            userProfile,
            localApplicationData,
            isWindows: true,
            isMacOS: false);
        var macOSRoots = AndroidEmulatorEnumerator.GetAndroidSdkRoots(
            androidHome: null,
            androidSdkRoot: null,
            userProfile,
            localApplicationData,
            isWindows: false,
            isMacOS: true);
        var linuxRoots = AndroidEmulatorEnumerator.GetAndroidSdkRoots(
            androidHome: null,
            androidSdkRoot: null,
            userProfile,
            localApplicationData,
            isWindows: false,
            isMacOS: false);
        var windowsRootsFromUserProfile = AndroidEmulatorEnumerator.GetAndroidSdkRoots(
            androidHome: null,
            androidSdkRoot: null,
            userProfile,
            localApplicationData: null,
            isWindows: true,
            isMacOS: false);

        Assert.Equal([Path.Combine(localApplicationData, "Android", "Sdk")], windowsRoots);
        Assert.Equal([Path.Combine(userProfile, "Library", "Android", "sdk")], macOSRoots);
        Assert.Equal([Path.Combine(userProfile, "Android", "Sdk")], linuxRoots);
        Assert.Equal([Path.Combine(userProfile, "AppData", "Local", "Android", "Sdk")], windowsRootsFromUserProfile);
    }

    [Fact]
    public void FindAndroidToolPath_FallsBackToDefaultSdkRoot()
    {
        using var userProfile = TemporaryWorkspace.Create(outputHelper);
        using var localApplicationData = TemporaryWorkspace.Create(outputHelper);
        var relativePath = Path.Combine("emulator", "emulator");
        var roots = AndroidEmulatorEnumerator.GetAndroidSdkRoots(
            androidHome: null,
            androidSdkRoot: null,
            userProfile.Path,
            localApplicationData.Path,
            isWindows: false,
            isMacOS: true);

        var expectedPath = Path.Combine(userProfile.Path, "Library", "Android", "sdk", relativePath);
        if (OperatingSystem.IsWindows())
        {
            expectedPath += ".exe";
        }

        Directory.CreateDirectory(Path.GetDirectoryName(expectedPath)!);
        File.WriteAllText(expectedPath, string.Empty);

        var path = AndroidEmulatorEnumerator.FindAndroidToolPath("emulator", relativePath, roots);

        Assert.Equal(expectedPath, path);
    }

    [Fact]
    public void FindAndroidToolPath_ReturnsPathExecutableWhenNoSdkRootContainsTool()
    {
        using var androidHome = TemporaryWorkspace.Create(outputHelper);
        var expectedPath = OperatingSystem.IsWindows() ? "emulator.exe" : "emulator";

        WithAndroidSdkEnvironment(androidHome.Path, androidSdkRoot: null, () =>
        {
            var path = AndroidEmulatorEnumerator.FindAndroidToolPath("emulator", Path.Combine("emulator", "emulator"));

            Assert.Equal(expectedPath, path);
        });
    }

    [Fact]
    public void ParseSimctlOutput_WithDevices_ParsesIosSimulators()
    {
        var result = IOSSimulatorEnumerator.ParseSimctlOutput("""
            {
              "devices": {
                "com.apple.CoreSimulator.SimRuntime.iOS-18-2": [
                  { "udid": "AAAA-BBBB", "name": "iPhone 16 Pro", "state": "Shutdown", "isAvailable": true },
                  { "udid": "CCCC-DDDD", "name": "iPad Air", "state": "Shutdown", "isAvailable": false }
                ],
                "com.apple.CoreSimulator.SimRuntime.tvOS-18-2": [
                  { "udid": "EEEE-FFFF", "name": "Apple TV", "state": "Shutdown", "isAvailable": true }
                ],
                "com.apple.CoreSimulator.SimRuntime.iOS-17-0": [
                  { "udid": "GGGG-HHHH", "name": "iPhone 15", "state": "Shutdown", "isAvailable": true }
                ]
              }
            }
            """, NullLogger.Instance);

        Assert.Collection(
            result,
            option =>
            {
                Assert.Equal("AAAA-BBBB", option.Id);
                Assert.Equal("iPhone 16 Pro - iOS 18.2", option.DisplayName);
            },
            option =>
            {
                Assert.Equal("GGGG-HHHH", option.Id);
                Assert.Equal("iPhone 15 - iOS 17.0", option.DisplayName);
            });
    }

    [Fact]
    public void ParseSimctlOutput_WithNoisyOutput_ParsesJsonPayload()
    {
        var result = IOSSimulatorEnumerator.ParseSimctlOutput("""
            2026-06-29 10:00:00.000 simctl[1234:5678] diagnostic noise {not JSON}
            {
              "devices": {
                "com.apple.CoreSimulator.SimRuntime.iOS-18-2": [
                  { "udid": "AAAA-BBBB", "name": "iPhone {16} Pro", "state": "Shutdown", "isAvailable": true }
                ]
              }
            }
            trailing noise {"ignored": true}
            """, NullLogger.Instance);

        var option = Assert.Single(result);
        Assert.Equal("AAAA-BBBB", option.Id);
        Assert.Equal("iPhone {16} Pro - iOS 18.2", option.DisplayName);
    }

    [Fact]
    public void ParseSimctlOutput_WithNoDevicesJson_ThrowsActionableError()
    {
        var ex = Assert.Throws<DistributedApplicationException>(() =>
            IOSSimulatorEnumerator.ParseSimctlOutput("""
                2026-06-29 10:00:00.000 simctl[1234:5678] diagnostic noise {not JSON}
                trailing noise {"ignored": true}
                """, NullLogger.Instance));

        Assert.Contains("Unable to parse xcrun simctl list devices available -j output", ex.Message);
        Assert.Contains("'devices' property", ex.Message);
    }

    [Fact]
    public void ParseSimctlOutput_WithEmptyDevicesObject_ReturnsEmpty()
    {
        var result = IOSSimulatorEnumerator.ParseSimctlOutput("""
            {
              "devices": {}
            }
            """, NullLogger.Instance);

        Assert.Empty(result);
    }

    [Fact]
    public void FormatRuntimeName_FormatsAppleRuntimeIdentifier()
    {
        Assert.Equal("iOS 18.2", IOSSimulatorEnumerator.FormatRuntimeName("com.apple.CoreSimulator.SimRuntime.iOS-18-2"));
        Assert.Equal("tvOS 18.2", IOSSimulatorEnumerator.FormatRuntimeName("com.apple.CoreSimulator.SimRuntime.tvOS-18-2"));
        Assert.Equal("unknown", IOSSimulatorEnumerator.FormatRuntimeName("something.unknown"));
    }

    [Fact]
    public async Task AndroidEmulator_WithoutExplicitId_PromptsAndSetsAdbTarget()
    {
        await using var env = await EmulatorSelectionTestEnvironment.CreateAsync(
            androidEmulators:
            [
                new("Pixel_5_API_35", "Pixel 5 API 35"),
                new("Pixel_9_API_36", "Pixel 9 API 36")
            ]);

        var publishTask = env.PublishBeforeResourceStartedAsync(env.Android);
        var interaction = await env.InteractionService.Interactions.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("Select Android Emulator", interaction.Title);
        Assert.Collection(
            interaction.Inputs[0].Options!,
            option => Assert.Equal(KeyValuePair.Create("Pixel_5_API_35", "Pixel 5 API 35"), option),
            option => Assert.Equal(KeyValuePair.Create("Pixel_9_API_36", "Pixel 9 API 36"), option));

        interaction.CompletionTcs.SetResult(InteractionResult.Ok(new InteractionInput
        {
            Name = "target",
            InputType = InputType.Choice,
            Value = "Pixel_9_API_36"
        }));

        await publishTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("Pixel_9_API_36", env.StartedAndroidAvdName);
        Assert.Equal("-p:AdbTarget=-s emulator-5556", MauiPlatformHelper.GetSelectedTargetMsBuildArgument(env.Android));

        var args = await ArgumentEvaluator.GetArgumentListAsync(env.Android, env.App.Services);
        Assert.Equal(["run", "-f", "net10.0-android", "-p:AdbTarget=-s emulator-5556"], args);
    }

    [Fact]
    public async Task AndroidEmulator_WithoutExplicitId_AutoSelectsSingleEmulator()
    {
        await using var env = await EmulatorSelectionTestEnvironment.CreateAsync(
            androidEmulators: [new("Pixel_5_API_35", "Pixel 5 API 35")]);

        await env.PublishBeforeResourceStartedAsync(env.Android);

        Assert.Equal("Pixel_5_API_35", env.StartedAndroidAvdName);
        Assert.Equal("-p:AdbTarget=-s emulator-5556", MauiPlatformHelper.GetSelectedTargetMsBuildArgument(env.Android));
        Assert.False(env.InteractionService.Interactions.Reader.TryRead(out _));
    }

    [Fact]
    public async Task IOSSimulator_WithoutExplicitId_PromptsAndSetsDeviceName()
    {
        await using var env = await EmulatorSelectionTestEnvironment.CreateAsync(
            iOSSimulators:
            [
                new("AAAA-BBBB", "iPhone 16 Pro - iOS 18.2"),
                new("CCCC-DDDD", "iPad Air - iOS 18.2")
            ]);

        var publishTask = env.PublishBeforeResourceStartedAsync(env.IOSSimulator);
        var interaction = await env.InteractionService.Interactions.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("Select iOS Simulator", interaction.Title);
        interaction.CompletionTcs.SetResult(InteractionResult.Ok(new InteractionInput
        {
            Name = "target",
            InputType = InputType.Choice,
            Value = "CCCC-DDDD"
        }));

        await publishTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("-p:_DeviceName=:v2:udid=CCCC-DDDD", MauiPlatformHelper.GetSelectedTargetMsBuildArgument(env.IOSSimulator));

        var args = await ArgumentEvaluator.GetArgumentListAsync(env.IOSSimulator, env.App.Services);
        Assert.Contains("-p:_DeviceName=:v2:udid=CCCC-DDDD", args);
    }

    [Fact]
    public async Task ExplicitIds_BypassSelectionPrompt()
    {
        await using var env = await EmulatorSelectionTestEnvironment.CreateAsync(
            addExplicitTargets: true,
            androidEmulators: [new("Pixel_5_API_35", "Pixel 5 API 35")],
            iOSSimulators: [new("E25BBE37-69BA-4720-B6FD-D54C97791E79", "iPhone 16 Pro - iOS 18.2")]);

        await env.PublishBeforeResourceStartedAsync(env.Android);
        await env.PublishBeforeResourceStartedAsync(env.IOSSimulator);

        Assert.False(env.Android.TryGetLastAnnotation<SelectedEmulatorAnnotation>(out _));
        Assert.False(env.IOSSimulator.TryGetLastAnnotation<SelectedEmulatorAnnotation>(out _));
        Assert.False(env.InteractionService.Interactions.Reader.TryRead(out _));

        var androidArgs = await ArgumentEvaluator.GetArgumentListAsync(env.Android, env.App.Services);
        Assert.Contains("-p:AdbTarget=-s emulator-5554", androidArgs);

        var iosArgs = await ArgumentEvaluator.GetArgumentListAsync(env.IOSSimulator, env.App.Services);
        Assert.Contains("-p:_DeviceName=:v2:udid=E25BBE37-69BA-4720-B6FD-D54C97791E79", iosArgs);
    }

    [Fact]
    public async Task PublishMode_WithOmittedTargets_DoesNotEnumerateOrSelectTargets()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var projectPath = Path.Combine(workspace.Path, "TempMauiProject.csproj");
        File.WriteAllText(projectPath, MauiTestHelper.CreateProjectContent("net10.0-android;net10.0-ios"));

        using var appBuilder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        var maui = appBuilder.AddMauiProject("mauiapp", projectPath);
        var android = maui.AddAndroidEmulator("android").Resource;
        var iosSimulator = maui.AddiOSSimulator("ios-simulator").Resource;

        await using var app = appBuilder.Build();
        var interactionService = new TestInteractionService { IsAvailable = true };
        var subscriber = new MauiEmulatorSelectionEventSubscriber(
            interactionService,
            app.Services.GetRequiredService<ResourceNotificationService>(),
            app.Services.GetRequiredService<ResourceLoggerService>(),
            app.Services.GetRequiredService<ILogger<MauiEmulatorSelectionEventSubscriber>>())
        {
            AndroidEnumeratorOverride = (_, _) => throw new InvalidOperationException("Android enumeration should not run in publish mode."),
            IOSSimulatorEnumeratorOverride = (_, _) => throw new InvalidOperationException("iOS simulator enumeration should not run in publish mode."),
            EnsureAndroidEmulatorRunningOverride = (_, _, _) => throw new InvalidOperationException("Android emulator startup should not run in publish mode.")
        };

        var eventing = app.Services.GetRequiredService<IDistributedApplicationEventing>();
        await subscriber.SubscribeAsync(
            eventing,
            app.Services.GetRequiredService<DistributedApplicationExecutionContext>(),
            CancellationToken.None);

        await eventing.PublishAsync(new BeforeResourceStartedEvent(android, app.Services), CancellationToken.None);
        await eventing.PublishAsync(new BeforeResourceStartedEvent(iosSimulator, app.Services), CancellationToken.None);

        Assert.True(android.TryGetLastAnnotation<SelectedEmulatorAnnotation>(out var androidSelection));
        Assert.True(iosSimulator.TryGetLastAnnotation<SelectedEmulatorAnnotation>(out var iosSelection));
        Assert.Null(androidSelection.SelectedId);
        Assert.Null(iosSelection.SelectedId);
        Assert.Null(MauiPlatformHelper.GetSelectedTargetMsBuildArgument(android));
        Assert.Null(MauiPlatformHelper.GetSelectedTargetMsBuildArgument(iosSimulator));
        Assert.False(interactionService.Interactions.Reader.TryRead(out _));
    }

    [Fact]
    public async Task PersistentResource_WithOmittedTarget_ThrowsActionableError()
    {
        await using var env = await EmulatorSelectionTestEnvironment.CreateAsync(
            usePersistentAndroidLifetime: true,
            androidEmulators: [new("Pixel_5_API_35", "Pixel 5 API 35")]);

        var ex = await Assert.ThrowsAsync<DistributedApplicationException>(
            () => env.PublishBeforeResourceStartedAsync(env.Android));

        Assert.Contains("Automatic or interactive Android emulator selection is not supported for persistent resources", ex.Message);
        Assert.Contains("adb serial", ex.Message);
        Assert.Null(env.StartedAndroidAvdName);
        Assert.False(env.InteractionService.Interactions.Reader.TryRead(out _));
    }

    [Fact]
    public async Task NonInteractiveMultipleTargets_ThrowsActionableError()
    {
        await using var env = await EmulatorSelectionTestEnvironment.CreateAsync(
            interactionAvailable: false,
            androidEmulators:
            [
                new("Pixel_5_API_35", "Pixel 5 API 35"),
                new("Pixel_9_API_36", "Pixel 9 API 36")
            ]);

        var ex = await Assert.ThrowsAsync<DistributedApplicationException>(
            () => env.PublishBeforeResourceStartedAsync(env.Android));

        Assert.Contains("interactive selection is not available", ex.Message);
        Assert.Contains("Aspire Dashboard", ex.Message);
        Assert.Contains("adb serial", ex.Message);
        Assert.Contains("Available Android Virtual Devices", ex.Message);
        Assert.Contains("Pixel_5_API_35", ex.Message);
    }

    [Fact]
    public async Task NoTargetsFound_ThrowsActionableError()
    {
        await using var env = await EmulatorSelectionTestEnvironment.CreateAsync(androidEmulators: []);

        var ex = await Assert.ThrowsAsync<DistributedApplicationException>(
            () => env.PublishBeforeResourceStartedAsync(env.Android));

        Assert.Contains("No Android emulators found", ex.Message);
        Assert.Contains("Android Studio Device Manager", ex.Message);
    }

    [Fact]
    public async Task PromptCancellation_CancelsResourceStart()
    {
        await using var env = await EmulatorSelectionTestEnvironment.CreateAsync(
            androidEmulators:
            [
                new("Pixel_5_API_35", "Pixel 5 API 35"),
                new("Pixel_9_API_36", "Pixel 9 API 36")
            ]);

        var publishTask = env.PublishBeforeResourceStartedAsync(env.Android);
        var interaction = await env.InteractionService.Interactions.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        interaction.CompletionTcs.SetResult(InteractionResult.Cancel<InteractionInput>());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => publishTask);
    }

    [Fact]
    public async Task PromptCancellation_OverridesFailedToStartWithExitedState()
    {
        await using var env = await EmulatorSelectionTestEnvironment.CreateAsync(
            androidEmulators:
            [
                new("Pixel_5_API_35", "Pixel 5 API 35"),
                new("Pixel_9_API_36", "Pixel 9 API 36")
            ]);

        var publishTask = env.PublishBeforeResourceStartedAsync(env.Android);
        var interaction = await env.InteractionService.Interactions.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        interaction.CompletionTcs.SetResult(InteractionResult.Cancel<InteractionInput>());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => publishTask);
        await env.NotificationService.PublishUpdateAsync(env.Android, s => s with
        {
            State = new ResourceStateSnapshot(KnownResourceStates.FailedToStart, KnownResourceStateStyles.Error)
        });

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await env.NotificationService.WaitForResourceAsync(
            env.Android.Name,
            e => string.Equals(e.Snapshot.State?.Text, KnownResourceStates.Exited, StringComparison.Ordinal),
            cts.Token);
    }

    [Fact]
    public async Task PromptCancellation_OverridesStartingWithExitedState()
    {
        await using var env = await EmulatorSelectionTestEnvironment.CreateAsync(
            androidEmulators:
            [
                new("Pixel_5_API_35", "Pixel 5 API 35"),
                new("Pixel_9_API_36", "Pixel 9 API 36")
            ]);

        await env.NotificationService.PublishUpdateAsync(env.Android, s => s with
        {
            State = new ResourceStateSnapshot(KnownResourceStates.Starting, KnownResourceStateStyles.Info)
        });

        var publishTask = env.PublishBeforeResourceStartedAsync(env.Android);
        var interaction = await env.InteractionService.Interactions.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        interaction.CompletionTcs.SetResult(InteractionResult.Cancel<InteractionInput>());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => publishTask);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await env.NotificationService.WaitForResourceAsync(
            env.Android.Name,
            e => string.Equals(e.Snapshot.State?.Text, KnownResourceStates.Exited, StringComparison.Ordinal),
            cts.Token);
    }

    [Fact]
    public async Task CancellationDuringEnumeration_OverridesStartingWithExitedState()
    {
        var enumerationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var env = await EmulatorSelectionTestEnvironment.CreateAsync(
            androidEnumerator: async (_, cancellationToken) =>
            {
                enumerationStarted.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return [];
            });

        await env.NotificationService.PublishUpdateAsync(env.Android, s => s with
        {
            State = new ResourceStateSnapshot(KnownResourceStates.Starting, KnownResourceStateStyles.Info)
        });

        using var startCts = new CancellationTokenSource();
        var publishTask = env.PublishBeforeResourceStartedAsync(env.Android, startCts.Token);

        await enumerationStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await startCts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => publishTask);

        using var waitCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await env.NotificationService.WaitForResourceAsync(
            env.Android.Name,
            e => string.Equals(e.Snapshot.State?.Text, KnownResourceStates.Exited, StringComparison.Ordinal),
            waitCts.Token);
    }

    [Fact]
    public async Task CancellationDuringSingleTargetAndroidStartup_OverridesStartingWithExitedState()
    {
        var startupStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var env = await EmulatorSelectionTestEnvironment.CreateAsync(
            androidEmulators: [new("Pixel_5_API_35", "Pixel 5 API 35")],
            ensureAndroidEmulatorRunning: async (_, _, cancellationToken) =>
            {
                startupStarted.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return "emulator-5556";
            });

        await env.NotificationService.PublishUpdateAsync(env.Android, s => s with
        {
            State = new ResourceStateSnapshot(KnownResourceStates.Starting, KnownResourceStateStyles.Info)
        });

        using var startCts = new CancellationTokenSource();
        var publishTask = env.PublishBeforeResourceStartedAsync(env.Android, startCts.Token);

        await startupStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await startCts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => publishTask);

        using var waitCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await env.NotificationService.WaitForResourceAsync(
            env.Android.Name,
            e => string.Equals(e.Snapshot.State?.Text, KnownResourceStates.Exited, StringComparison.Ordinal),
            waitCts.Token);
    }

    [Fact]
    public async Task AndroidToolingTimeoutDuringPollingDelay_ThrowsActionableError()
    {
        var ex = await Assert.ThrowsAsync<DistributedApplicationException>(() =>
            AndroidEmulatorEnumerator.WaitForAndroidToolingAsync(
                _ => Task.FromResult(false),
                TimeSpan.FromMilliseconds(1),
                TimeSpan.FromSeconds(30),
                "Timed out waiting for Android emulator.",
                CancellationToken.None));

        Assert.Equal("Timed out waiting for Android emulator.", ex.Message);
    }

    [Fact]
    public async Task AndroidToolingCallerCancellation_PreservesOperationCanceledException()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            AndroidEmulatorEnumerator.WaitForAndroidToolingAsync(
                token =>
                {
                    token.ThrowIfCancellationRequested();
                    return Task.FromResult(false);
                },
                TimeSpan.FromMinutes(1),
                TimeSpan.FromSeconds(30),
                "Timed out waiting for Android emulator.",
                cts.Token));
    }

    [Fact]
    public async Task AndroidEmulatorProcessExitBeforeSerial_ThrowsActionableError()
    {
        var ex = await Assert.ThrowsAsync<DistributedApplicationException>(() =>
            AndroidEmulatorEnumerator.WaitForEmulatorSerialAsync(
                "Pixel Tablet API 36",
                _ => Task.FromResult<string?>(null),
                () => "Android emulator 'Pixel Tablet API 36' exited with code 1 before it appeared in adb. Details: emulator output",
                TimeSpan.FromMinutes(1),
                TimeSpan.FromSeconds(30),
                CancellationToken.None));

        Assert.Equal("Android emulator 'Pixel Tablet API 36' exited with code 1 before it appeared in adb. Details: emulator output", ex.Message);
    }

    [Fact]
    public async Task ExistingAndroidEmulator_WaitsForBootBeforeReturningSerial()
    {
        var waitedForBoot = false;

        var serial = await AndroidEmulatorEnumerator.GetReadyRunningEmulatorSerialForAvdAsync(
            "Pixel_5_API_35",
            _ => Task.FromResult<string?>("emulator-5554"),
            (bootSerial, _) =>
            {
                Assert.Equal("emulator-5554", bootSerial);
                waitedForBoot = true;
                return Task.CompletedTask;
            },
            NullLogger.Instance,
            CancellationToken.None);

        Assert.Equal("emulator-5554", serial);
        Assert.True(waitedForBoot);
    }

    [Fact]
    public async Task PendingRunningAndroidEmulator_WaitsForAvdNameBeforeReturningSerial()
    {
        var probeCount = 0;

        var serial = await AndroidEmulatorEnumerator.WaitForPendingRunningEmulatorSerialForAvdAsync(
            "Pixel_5_API_35",
            _ =>
            {
                probeCount++;
                return Task.FromResult(probeCount == 1
                    ? AndroidEmulatorEnumerator.RunningEmulatorSerialProbeResult.Pending()
                    : AndroidEmulatorEnumerator.RunningEmulatorSerialProbeResult.Found("emulator-5556"));
            },
            TimeSpan.FromSeconds(5),
            TimeSpan.FromMilliseconds(1),
            NullLogger.Instance,
            CancellationToken.None);

        Assert.Equal("emulator-5556", serial);
        Assert.Equal(2, probeCount);
    }

    [Fact]
    public async Task PendingRunningAndroidEmulator_AllowsLaunchWhenPendingEmulatorResolvesToDifferentAvd()
    {
        var probeCount = 0;

        var serial = await AndroidEmulatorEnumerator.WaitForPendingRunningEmulatorSerialForAvdAsync(
            "Pixel_5_API_35",
            _ =>
            {
                probeCount++;
                return Task.FromResult(probeCount == 1
                    ? AndroidEmulatorEnumerator.RunningEmulatorSerialProbeResult.Pending()
                    : AndroidEmulatorEnumerator.RunningEmulatorSerialProbeResult.NotFound());
            },
            TimeSpan.FromSeconds(5),
            TimeSpan.FromMilliseconds(1),
            NullLogger.Instance,
            CancellationToken.None);

        Assert.Null(serial);
        Assert.Equal(2, probeCount);
    }

    [Fact]
    public async Task PendingRunningAndroidEmulator_AllowsLaunchWhenPendingEmulatorNeverReportsAvdName()
    {
        var serial = await AndroidEmulatorEnumerator.WaitForPendingRunningEmulatorSerialForAvdAsync(
            "Pixel_5_API_35",
            _ => Task.FromResult(AndroidEmulatorEnumerator.RunningEmulatorSerialProbeResult.Pending()),
            TimeSpan.FromMilliseconds(50),
            TimeSpan.FromMilliseconds(1),
            NullLogger.Instance,
            CancellationToken.None).DefaultTimeout();

        Assert.Null(serial);
    }

    [Fact]
    public async Task ExistingAndroidEmulator_RetriesBootProbeFailure()
    {
        var probeCount = 0;

        await AndroidEmulatorEnumerator.WaitForEmulatorBootAsync(
            "emulator-5556",
            _ =>
            {
                probeCount++;
                if (probeCount == 1)
                {
                    throw new DistributedApplicationException("device is offline");
                }

                return Task.FromResult(true);
            },
            TimeSpan.FromSeconds(5),
            TimeSpan.FromMilliseconds(1),
            NullLogger.Instance,
            CancellationToken.None);

        Assert.Equal(2, probeCount);
    }

    [Fact]
    public async Task ConcurrentAndroidStartsForSameAvd_AreSerialized()
    {
        var concurrentStarts = 0;
        var maxConcurrentStarts = 0;
        var startEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var env = await EmulatorSelectionTestEnvironment.CreateAsync(
            addSecondAndroidEmulator: true,
            androidEmulators: [new("Pixel_5_API_35", "Pixel 5 API 35")],
            ensureAndroidEmulatorRunning: async (avdName, _, cancellationToken) =>
            {
                Assert.Equal("Pixel_5_API_35", avdName);
                var currentStarts = Interlocked.Increment(ref concurrentStarts);
                UpdateMaxConcurrentStarts(currentStarts);
                startEntered.TrySetResult();

                try
                {
                    await releaseStart.Task.WaitAsync(cancellationToken);
                    return "emulator-5556";
                }
                finally
                {
                    Interlocked.Decrement(ref concurrentStarts);
                }
            });

        var firstStart = env.PublishBeforeResourceStartedAsync(env.Android);
        var secondStart = env.PublishBeforeResourceStartedAsync(env.SecondAndroid);

        await startEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(100);
        Assert.Equal(1, Volatile.Read(ref maxConcurrentStarts));

        releaseStart.SetResult();
        await Task.WhenAll(firstStart, secondStart).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, Volatile.Read(ref maxConcurrentStarts));

        void UpdateMaxConcurrentStarts(int currentStarts)
        {
            while (true)
            {
                var previous = Volatile.Read(ref maxConcurrentStarts);
                if (currentStarts <= previous ||
                    Interlocked.CompareExchange(ref maxConcurrentStarts, currentStarts, previous) == previous)
                {
                    return;
                }
            }
        }
    }

    [Fact]
    public async Task CancellationToken_CancelsBeforePromptCompletes()
    {
        await using var env = await EmulatorSelectionTestEnvironment.CreateAsync(
            androidEmulators:
            [
                new("Pixel_5_API_35", "Pixel 5 API 35"),
                new("Pixel_9_API_36", "Pixel 9 API 36")
            ]);

        using var cts = new CancellationTokenSource();
        var publishTask = env.PublishBeforeResourceStartedAsync(env.Android, cts.Token);
        var interaction = await env.InteractionService.Interactions.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        cts.Cancel();
        interaction.CompletionTcs.SetResult(InteractionResult.Cancel<InteractionInput>());

        await Assert.ThrowsAsync<OperationCanceledException>(() => publishTask);
    }

    private static void WithAndroidSdkEnvironment(string? androidHome, string? androidSdkRoot, Action action)
    {
        lock (s_androidSdkEnvironmentLock)
        {
            var previousAndroidHome = Environment.GetEnvironmentVariable("ANDROID_HOME");
            var previousAndroidSdkRoot = Environment.GetEnvironmentVariable("ANDROID_SDK_ROOT");
            try
            {
                Environment.SetEnvironmentVariable("ANDROID_HOME", androidHome);
                Environment.SetEnvironmentVariable("ANDROID_SDK_ROOT", androidSdkRoot);
                action();
            }
            finally
            {
                Environment.SetEnvironmentVariable("ANDROID_HOME", previousAndroidHome);
                Environment.SetEnvironmentVariable("ANDROID_SDK_ROOT", previousAndroidSdkRoot);
            }
        }
    }

    private sealed class EmulatorSelectionTestEnvironment : IAsyncDisposable
    {
        private DirectoryInfo TempDirectory { get; } = Directory.CreateTempSubdirectory();

        public DistributedApplication App { get; private set; } = null!;
        public TestInteractionService InteractionService { get; private set; } = null!;
        public MauiAndroidEmulatorResource Android { get; private set; } = null!;
        public MauiAndroidEmulatorResource SecondAndroid { get; private set; } = null!;
        public MauiiOSSimulatorResource IOSSimulator { get; private set; } = null!;
        public string? StartedAndroidAvdName { get; private set; }
        public ResourceNotificationService NotificationService => App.Services.GetRequiredService<ResourceNotificationService>();

        public async Task PublishBeforeResourceStartedAsync(IResource resource, CancellationToken cancellationToken = default)
        {
            var eventing = App.Services.GetRequiredService<IDistributedApplicationEventing>();
            await eventing.PublishAsync(new BeforeResourceStartedEvent(resource, App.Services), cancellationToken);
        }

        public static async Task<EmulatorSelectionTestEnvironment> CreateAsync(
            bool addExplicitTargets = false,
            bool interactionAvailable = true,
            bool usePersistentAndroidLifetime = false,
            bool addSecondAndroidEmulator = false,
            IReadOnlyList<EmulatorOption>? androidEmulators = null,
            IReadOnlyList<EmulatorOption>? iOSSimulators = null,
            Func<ILogger, CancellationToken, Task<IReadOnlyList<EmulatorOption>>>? androidEnumerator = null,
            Func<string, ILogger, CancellationToken, Task<string>>? ensureAndroidEmulatorRunning = null)
        {
            var env = new EmulatorSelectionTestEnvironment();
            var projectPath = Path.Combine(env.TempDirectory.FullName, "TempMauiProject.csproj");
            File.WriteAllText(projectPath, MauiTestHelper.CreateProjectContent("net10.0-android;net10.0-ios"));

            var appBuilder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions
            {
                DisableDashboard = true
            });

            var maui = appBuilder.AddMauiProject("mauiapp", projectPath);
            var androidBuilder = addExplicitTargets
                ? maui.AddAndroidEmulator("android", "emulator-5554")
                : maui.AddAndroidEmulator("android");
            if (usePersistentAndroidLifetime)
            {
                androidBuilder.WithPersistentLifetime();
            }

            var android = androidBuilder.Resource;
            var secondAndroid = addSecondAndroidEmulator
                ? maui.AddAndroidEmulator("android-2").Resource
                : null;
            var iosSimulator = addExplicitTargets
                ? maui.AddiOSSimulator("ios-simulator", "E25BBE37-69BA-4720-B6FD-D54C97791E79").Resource
                : maui.AddiOSSimulator("ios-simulator").Resource;

            var app = appBuilder.Build();
            var interactionService = new TestInteractionService
            {
                IsAvailable = interactionAvailable
            };

            var subscriber = new MauiEmulatorSelectionEventSubscriber(
                interactionService,
                app.Services.GetRequiredService<ResourceNotificationService>(),
                app.Services.GetRequiredService<ResourceLoggerService>(),
                app.Services.GetRequiredService<ILogger<MauiEmulatorSelectionEventSubscriber>>())
            {
                AndroidEnumeratorOverride = androidEnumerator ?? ((_, _) => Task.FromResult(androidEmulators ?? [])),
                IOSSimulatorEnumeratorOverride = (_, _) => Task.FromResult(iOSSimulators ?? []),
                EnsureAndroidEmulatorRunningOverride = ensureAndroidEmulatorRunning ?? ((avdName, _, _) =>
                {
                    env.StartedAndroidAvdName = avdName;
                    return Task.FromResult("emulator-5556");
                })
            };

            await subscriber.SubscribeAsync(
                app.Services.GetRequiredService<IDistributedApplicationEventing>(),
                app.Services.GetRequiredService<DistributedApplicationExecutionContext>(),
                CancellationToken.None);

            env.App = app;
            env.InteractionService = interactionService;
            env.Android = android;
            env.SecondAndroid = secondAndroid!;
            env.IOSSimulator = iosSimulator;

            return env;
        }

        public async ValueTask DisposeAsync()
        {
            await App.DisposeAsync();
            TempDirectory.Delete(recursive: true);
        }
    }
}
