# Aspire.Hosting.Maui

This library provides support for running .NET MAUI applications within an Aspire application model. It enables local development and debugging of MAUI apps alongside other services in your distributed application.

MAUI migration to the new .NET resource model is separate. Keep `AddMauiProject` and its six
platform resource shapes; ordinary `AddDotnetProject` does not replace their build, launch,
debug, or OTLP behavior. See the [project migration guide](../../docs/migrate-from-addproject.md#retained-legacy-scenarios).

## Getting Started

### Adding a MAUI Application

Add a MAUI project to your Aspire app host:

```csharp
var builder = DistributedApplication.CreateBuilder(args);

var mauiApp = builder.AddMauiProject("mauiapp", "../MauiApp/MauiApp.csproj");
```

### Adding Platform Targets

Add specific platform targets for your MAUI application:

```csharp
// Windows
mauiApp.AddWindowsDevice();

// macOS Catalyst
mauiApp.AddMacCatalystDevice();

// iOS Simulator
mauiApp.AddiOSSimulator();

// iOS Device
mauiApp.AddiOSDevice();

// Android Device
mauiApp.AddAndroidDevice();

// Android Emulator
mauiApp.AddAndroidEmulator();
```

You can optionally specify custom names and device/simulator IDs:

```csharp
mauiApp.AddWindowsDevice("my-windows-app");

// iOS with specific simulator UDID
mauiApp.AddiOSSimulator("iphone-15-sim", "E25BBE37-69BA-4720-B6FD-D54C97791E79");

// iOS with specific device UDID (requires device provisioning)
mauiApp.AddiOSDevice("my-iphone", "00008030-001234567890123A");

// Android emulator selected from available Android Virtual Devices when the resource starts
mauiApp.AddAndroidEmulator("android-emulator");

// Android with specific running emulator serial from adb devices
mauiApp.AddAndroidEmulator("pixel-7-emulator", "emulator-5554");

// Android with specific device serial
mauiApp.AddAndroidDevice("my-pixel", "abc12345");
```

```typescript
// Android emulator selected from available Android Virtual Devices when the resource starts
await mauiApp.addAndroidEmulator("android-emulator");

// Android with specific running emulator serial from adb devices
await mauiApp.addAndroidEmulator("pixel-7-emulator", { emulatorId: "emulator-5554" });

// iOS simulator selected from available simulators when the resource starts
await mauiApp.addiOSSimulator("ios-simulator");

// iOS with specific simulator UDID
await mauiApp.addiOSSimulator("iphone-15-sim", { simulatorId: "E25BBE37-69BA-4720-B6FD-D54C97791E79" });
```

> **Note on Device/Simulator ID Validation**: The iOS methods include validation to help detect common mistakes:
> - `AddiOSDevice()` will fail at startup if you pass a GUID-format ID (which is typical for Simulator UDIDs)
> - `AddiOSSimulator()` will fail at startup if you pass a non-GUID format ID (which is typical for device UDIDs)
> 
> These validation errors appear in the dashboard when you try to start the resource, making it clear if you've accidentally swapped device and simulator IDs.

## OpenTelemetry Connectivity for Mobile Platforms

Mobile devices, Android emulators, and iOS simulators cannot reach `localhost` where the Aspire dashboard's OTLP endpoint typically runs. This library provides a simple way to configure OpenTelemetry connectivity using dev tunnels.

### Using Dev Tunnel

Automatically create and configure a dev tunnel for the dashboard's OTLP endpoint. This is needed when running a .NET MAUI app on:
- Android emulator or device
- iOS simulator or device

You should not need this when running on Windows or Mac Catalyst (they can access localhost directly).

```csharp
// Android emulator with OTLP dev tunnel
mauiApp.AddAndroidEmulator()
    .WithOtlpDevTunnel();

// iOS simulator with OTLP dev tunnel
mauiApp.AddiOSSimulator()
    .WithOtlpDevTunnel();

// iOS device with OTLP dev tunnel
mauiApp.AddiOSDevice()
    .WithOtlpDevTunnel();
```

When `WithOtlpDevTunnel()` is not added, things will still work, however tracing, metrics and telemetry data will not be complete.

This method automatically:
- Resolves the dashboard's OTLP endpoint from configuration
- Creates a dev tunnel for it
- Configures the MAUI platform to use the tunneled endpoint
- Handles all service discovery and environment variable configuration

**Requirements:**
- Aspire.Hosting.DevTunnels package must be referenced
- Dev tunnel CLI must be installed (automatic prompt if missing)
- User must be logged in to dev tunnel service (automatic prompt if needed)

### Environment Variables Set

When you configure OTLP with dev tunnel, the following environment variables are automatically set:

- `OTEL_EXPORTER_OTLP_ENDPOINT`: The dev tunnel URL for the OTLP endpoint
- `OTEL_EXPORTER_OTLP_PROTOCOL`: Set to `http/protobuf` for the preferred dashboard OTLP/HTTP endpoint, or `grpc` when only OTLP/gRPC is available
- `OTEL_SERVICE_NAME`: The resource name
- `OTEL_RESOURCE_ATTRIBUTES`: Service instance ID

When both dashboard OTLP endpoints are available, MAUI dev tunnels prefer OTLP/HTTP. Android and iOS environment targets are reevaluated when their resource restarts so updated tunnel settings are applied to the relaunched app.

## Example: Complete Aspire App with MAUI

This staged mobile scenario deliberately retains its legacy backend declaration and generated
metadata/build references. Its local obsolete-warning suppression is not a recommendation for
new ordinary services. Migrate a companion backend independently only after validating the
complete platform/tunnel scenario.

```csharp
var builder = DistributedApplication.CreateBuilder(args);

// Add backend services
#pragma warning disable CS0618 // Retain the staged legacy MAUI scenario until its backend is validated independently.
var apiService = builder.AddProject<Projects.ApiService>("apiservice");
#pragma warning restore CS0618

// Create a dev tunnel for the API service
var apiTunnel = builder.AddDevTunnel("api-tunnel")
    .WithAnonymousAccess()
    .WithReference(apiService.GetEndpoint("https"));

// Add MAUI app with multiple platform targets
var mauiApp = builder.AddMauiProject("mauiapp", "../MauiApp/MauiApp.csproj");

// Windows - can access localhost directly
mauiApp.AddWindowsDevice()
    .WithReference(apiService);

// Android Emulator - needs dev tunnels for both API and OTLP
mauiApp.AddAndroidEmulator()
    .WithOtlpDevTunnel() // For telemetry
    .WithReference(apiService, apiTunnel); // For API calls

// Android Device - same configuration
mauiApp.AddAndroidDevice()
    .WithOtlpDevTunnel()
    .WithReference(apiService, apiTunnel);

// iOS Simulator - needs dev tunnels for both API and OTLP
mauiApp.AddiOSSimulator()
    .WithOtlpDevTunnel() // For telemetry
    .WithReference(apiService, apiTunnel); // For API calls

// iOS Device - same configuration
mauiApp.AddiOSDevice()
    .WithOtlpDevTunnel()
    .WithReference(apiService, apiTunnel);

builder.Build().Run();
```

## Platform-Specific Notes

### iOS

**Finding Simulator UDIDs:**
```bash
# Using simctl
/Applications/Xcode.app/Contents/Developer/usr/bin/simctl list

# Or use Xcode: Window > Devices and Simulators
```

**Device Requirements:**
- iOS development requires macOS
- Physical devices require provisioning: [Microsoft Learn - iOS Device Provisioning](https://learn.microsoft.com/dotnet/maui/ios/device-provisioning)
- Find device UDID in Xcode: Window > Devices and Simulators

### Android

**Finding Emulator Names:**
```bash
# List all available Android virtual devices
%ANDROID_HOME%\emulator\emulator.exe -list-avds

# Or use Android Studio: Tools > Device Manager
```

**Finding Device Serials:**
```bash
# List connected Android devices
adb devices
```

## Build Queue

When multiple MAUI platform targets reference the same project (e.g., Android, iOS, and Mac Catalyst all using the same `.csproj`), MSBuild cannot handle concurrent builds of the same project file. The hosting integration automatically serializes these builds using a per-project queue.

### How It Works

1. When you start multiple platform resources simultaneously, only one builds at a time
2. Other platforms show a **"Queued"** state in the dashboard while waiting
3. Each build shows a **"Building"** state with live MSBuild output in the resource logs
4. After a build completes and the app launches, the next queued build starts
5. You can click **Stop** on a queued or building resource to cancel it — the resource shows an **"Exited"** state with an orange indicator

### Key Behaviors

- **Per-project serialization**: The queue is scoped to each `MauiProjectResource`. If you have two separate MAUI projects, they build in parallel. Only platform targets sharing the same project are serialized.
- **Cancel support**: Clicking Stop on a Queued resource removes it from the queue. Clicking Stop on a Building resource kills the `dotnet build` process.
- **Restart after cancel**: You can start a cancelled resource again — it re-enters the queue.
- **Build timeout**: Builds that take longer than 10 minutes are automatically cancelled to prevent a hung build from blocking the queue.
- **DCP launch handoff**: After the serialized build completes for the AppHost configuration and platform MSBuild properties, DCP launches the app. Non-Android platforms invoke the MAUI Run target with restore/build work disabled and release the queue when DCP reports the launch process as running. Android launches through `dotnet run`, which builds the generated environment settings into the APK, deploys it, and starts `Microsoft.Android.Run`; the queue is released once the launch has deployed the app and computed its run command, not when the Android app exits. If Android launch work exceeds the handoff timeout, Aspire stops the launch before releasing the queue so another platform build cannot overlap it.
- **Android resource state and logs**: The Android resource stays **Running** while the app runs, and its console logs show the app's logcat output. When the app exits, the resource stops. Clicking **Stop** also stops the app on the emulator or device, for the Android user the launch ran as; if adb cannot stop the app, the Stop command reports the failure. Android workloads that start the app without waiting for it keep the earlier behavior: the resource shows **"Finished"** after deployment while the app keeps running.
- **Android device selection**: `dotnet run` cannot ask which device to use when more than one is connected, so Aspire passes the device to each launch. A device or emulator serial passed to `AddAndroidDevice` or `AddAndroidEmulator` is used as is. `AddAndroidEmulator` without a serial uses the emulator selected when the resource starts. `AddAndroidDevice` without a serial uses the only USB device attached, as `adb -d` resolves it. When adb cannot name a single USB device, the resource logs say why and the launch works only if the Android SDK lists exactly one device, so pass the serial of the one to use.

### Architecture

The build queue is implemented via:

- **`MauiBuildQueueAnnotation`**: Added to the parent `MauiProjectResource`, holds a `SemaphoreSlim(1,1)` and per-resource cancellation tokens
- **`MauiBuildQueueEventSubscriber`**: Subscribes to `BeforeResourceStartedEvent`, manages the queue, runs `dotnet build` as a subprocess, and replaces the default Stop command with a queue-aware version
- **`MauiBuildInfoAnnotation`**: Attached to each platform resource with the project path, working directory, target framework, configuration, and platform MSBuild properties used for the build subprocess
- **`ProjectLaunchArgsOverrideAnnotation`**: A core `Aspire.Hosting` annotation that overrides DCP's default `dotnet run` args, enabling `dotnet build --no-restore /t:Run -p:BuildDependsOn= -p:NoBuild=true` for non-Android MAUI projects after the serialized pre-build. Android uses `dotnet run --no-restore --no-launch-profile --project <project>`, which builds the generated environment settings into the APK, deploys it, and starts `Microsoft.Android.Run`. The generated Android targets file writes a launch signal after `ComputeRunArguments`; the signal releases the build queue and records the adb path, device, user, and package that Stop uses to stop the app.

## Requirements

- .NET 10.0 or later
- MAUI workload must be installed: `dotnet workload install maui`
- Platform-specific SDKs:
  - Windows: Windows SDK 10.0.19041.0 or later
  - macOS: Xcode with command-line tools
  - Android: Android SDK via Visual Studio or Android Studio

## Feedback & Issues

Please file issues at https://github.com/microsoft/aspire/issues
