# .NET app hosting integration

Use this integration to model, configure, and orchestrate SDK-style C#, F#, and Visual Basic
projects and file-based C# apps (added **by path**) in an Aspire solution. It is the .NET peer of `Aspire.Hosting.Go`,
`Aspire.Hosting.Python`, and `Aspire.Hosting.JavaScript`. It also supports executables acquired from
NuGet .NET tool packages.

## Getting started

### Prerequisites

The **.NET SDK** must be available on the PATH of the machine running the AppHost. File-based C# apps
(`.cs`) require **.NET 10 or later**.
CLI tool resources use `dotnet tool exec` and also require **.NET SDK 10 or later**.

### Add the integration

From your AppHost directory, add the `Aspire.Hosting.Dotnet` integration with the Aspire CLI:

```bash
aspire add Aspire.Hosting.Dotnet
```

## Usage example

In the AppHost, add a .NET app resource by path. The path can point at an SDK-style project
file (`.csproj`, `.fsproj`, or `.vbproj`), a directory containing exactly one supported project
in total, or a file-based C# app (`.cs`). Paths are relative to the AppHost directory, not the
shell's working directory; replace the example paths with your actual service paths.

**C#**

```csharp
var builder = DistributedApplication.CreateBuilder(args);

var api = builder.AddDotnetProject("api", "../api/api.csproj")
    .WithHttpEndpoint(port: 8080)
    .WithExternalHttpEndpoints();

builder.Build().Run();
```

**TypeScript**

```typescript
import { createBuilder } from "./.aspire/modules/aspire.mjs";

const builder = await createBuilder();

const api = await builder.addDotnetProject("api", "../api/api.csproj")
    .withHttpEndpoint({ port: 8080 })
    .withExternalHttpEndpoints();

await builder.build().run();
```

Before resources start, Aspire collects projects with compatible SDK and environment contexts into
generated MSBuild traversal projects under the AppHost's intermediate output. Build groups run serially, while projects within
each traversal group share one NuGet graph restore and can build in parallel. Outside legacy project-only IDE
sessions, file-based apps use serialized direct builds so their `#:project` references cannot build shared
outputs concurrently. Launch-profile and `WithEnvironment` values are runtime configuration and do not
prevent projects from sharing a traversal build. Each traditional project is then launched with the
`RunCommand` and `RunArguments` resolved from the already-built project, so runtime environment variables
cannot change which output is selected. File-based apps launch with `dotnet run --file <path> --no-build`
after their direct build; uncoordinated file-based launches use `--no-cache` instead. Start and Restart reuse
the coordinated output, matching project-based resources. Use the Rebuild command after source changes to
rebuild and restart the resource.

On Windows, coordinated builds and rebuilds can reuse MSBuild workers within an AppHost run. Aspire gives each
DCP run its own MSBuild handshake salt, so these builds normally cannot reuse workers from another run or an
external build. This avoids builds connecting to workers that DCP is terminating at the end of a previous run,
but it can increase warm-start time. Node reuse stays enabled, except for builds of projects marked with
`DisableMSBuildNodeReuseAnnotation`, such as Azure Functions projects (see
[Authoring specialized .NET integrations](#authoring-specialized-net-integrations)). The handshake salt is an MSBuild
implementation detail, not a security boundary. On Linux and macOS, MSBuild workers outlive DCP, so Aspire leaves the
handshake salt unchanged; workers are shared with other builds and can be stopped with
`dotnet build-server shutdown --msbuild`.

Outside IDE sessions, processes that Aspire starts through DCP, including coordinated builds and rebuilds, don't
inherit `MSBuildSDKsPath`, `MSBuildExtensionsPath`, or `MSBUILD_EXE_PATH` from the AppHost process. These variables
point at the SDK of the tool that started the AppHost: the .NET CLI exports the first two to the processes it starts,
such as an AppHost launched by `dotnet run` or `dotnet test`, and `dotnet watch` exports all three. A `dotnet` started
for a resource can resolve a different SDK, for example through another `global.json`, so each one locates MSBuild and
derives its paths from the SDK it actually runs. Use `global.json` to select a project's SDK.

In an IDE session, Aspire removes these variables only when the IDE advertises the `build-environment-suppress.v1`
capability, as the Aspire VS Code extension does, or when the session is the .NET SDK's `dotnet watch`, which builds
the projects it launches itself. The extension's launch configurations for coordinated build output list the same
names in the `build_environment_suppress` field, so it evaluates that output without them too. Other IDE sessions,
including Visual Studio and versions of the Aspire VS Code extension that don't advertise the capability, evaluate
build output with their own environment, which an AppHost they launch inherits. In those sessions, the processes that
Aspire starts inherit these variables as well, so builds and the IDE's evaluation of their output use the same SDK
paths.

When you attach the VS Code debugger to a resource that is already running, there is no launch configuration,
so the extension evaluates the project with its own environment. The extension also uses its own environment for
a file-based app whose default launch profile is an `Executable` profile when it launches the app with launch
profiles disabled or with another profile, because it starts that app with `dotnet run --file`. If VS Code was
started with any of these variables pointing at a different SDK, restart it without them before attaching to a
resource or launching such an app.

To pass explicit values to coordinated builds deliberately, use the
[build environment](#configure-the-build-environment) APIs: `WithDotnetBuildEnvironment` for all project builds,
or `WithBuildEnvironment` for one resource. The values must describe the SDK that the build's `dotnet` resolves;
values from another SDK cause the mixed-SDK failures this behavior avoids, such as `MSB4216` in multithreaded
builds. `WithEnvironment` sets values only for the launched process. Legacy project-only IDE sessions, such as
Visual Studio, reject build environment settings when the AppHost starts, and file-based apps don't support them.

Legacy project-only IDE sessions keep the existing file-app launch path. File apps wait for the final
coordinated project prebuild, preventing overlap with that prebuild, but separate file apps are not mutually
serialized and can still race when sharing `#:project` outputs. In capability-less Visual Studio sessions,
`WaitForStart` only waits for the `dotnet run` process to start, not for its implicit build to finish.
To avoid shared-output races, run outside the legacy IDE session (for example, with `aspire run`) or use an
external-build-capable IDE so Aspire coordinates file-app builds. Within a legacy session, configure an
application-readiness health check on the preceding app and use `WaitFor` on the next app; the check must
only pass after the preceding app has finished building. Without such a check, `WaitFor` does not provide
a build-completion barrier either.

When the AppHost runs under the .NET SDK's `dotnet watch` (a plain `dotnet watch` of the AppHost project, or
`aspire run` with the `defaultWatchEnabled` feature), the watcher also acts as a project-only IDE session, but
it can launch only projects that the AppHost references. Aspire doesn't send `AddDotnetProject` resources to it:
they run as ordinary processes after the coordinated build, as outside an IDE, so `WithBuildEnvironment` and
`WithDotnetBuildEnvironment` work and file-based apps are coordinated too. These processes aren't watched; use
the Rebuild command after source changes. The watcher still launches and hot reloads `AddProject<T>` resources.
It also receives `AddCSharpApp` and path-based `AddProject` resources, and fails to start them with "not found in
the project graph" unless the AppHost references their projects; use `AddDotnetProject` for those. The
processes inherit the watcher's `DOTNET_WATCH`, `DOTNET_WATCH_ITERATION`, and `DOTNET_MODIFIABLE_ASSEMBLIES`
variables, as the dashboard does. As outside an IDE, neither they nor their builds inherit the watcher's MSBuild
path variables, so each project builds with the SDK it selects. Because of `DOTNET_WATCH`, Blazor Web apps on
ASP.NET Core 11 or later don't serve their hot reload settings in Development, so the browser's developer tools
show a failed request for `/_framework/dotnet-browser-tools/hot-reload-settings.json`; the app works normally.

Endpoints, environment variables, and service discovery are configured from the project's
`launchSettings.json` and Kestrel configuration. V2 VB services prefer
`My Project/launchSettings.json`, falling back to `Properties/launchSettings.json`.
Legacy service-profile discovery is unchanged.

### Migrating from AddProject or AddCSharpApp

All six legacy `AddProject` overloads, `AddCSharpApp`, and their polyglot exports are obsolete.
Add this integration and use `AddDotnetProject` / `addDotnetProject` with the actual project path,
not a guessed conversion of a generated `Projects.*` name. The extension methods are in
`Aspire.Hosting`; explicitly typed resources also need `using Aspire.Hosting.Dotnet`.

The new API returns `IResourceBuilder<DotnetProjectResource>`, not a
`ProjectResource` / `CSharpAppResource` builder. Update returns, stored values, generic definitions,
explicit generic calls, and model queries separately. Ordinary concrete `WithReplicas`,
`DisableForwardedHeaders`, `WithEndpointsInEnvironment`, and `GetProjectMetadata` calls are stable;
shared integration-authoring seams remain experimental.

Use the canonical [AddProject migration guide](../../docs/migrate-from-addproject.md) for all six
overload mappings, C#/polyglot null differences, compile-correct typed/fluent examples,
build ownership, EF, composition, and retained legacy exceptions. Existing legacy calls keep
their launch/publishing behavior. Use `AddDotnetAzureFunction` from the
[Functions integration](../Aspire.Hosting.Azure.Functions/README.md) for .NET isolated-worker
Functions apps; ordinary `AddDotnetProject` does not replace the Functions host/debug contract.
MAUI retains its specialized factory.

F#/VB support covers SDK-style project files, not scripts or old project systems. The new
service/AppHost watcher is not implemented. Rebuild and non-watch debugging do not imply
`aspire run --watch` support.

### Disabling multithreaded builds

Set `Aspire:Dotnet:DisableMultithreadedBuild` to `true` in the AppHost's configuration to disable
MSBuild's multithreaded mode for Aspire-managed coordinated builds and Rebuild commands. For one
run, set the environment variable before starting the AppHost:

```bash
Aspire__Dotnet__DisableMultithreadedBuild=true aspire run
```

Alternatively, add it to the AppHost's `appsettings.json`:

```json
{
  "Aspire": {
    "Dotnet": {
      "DisableMultithreadedBuild": true
    }
  }
}
```

The setting accepts `true`, `false`, and integers (`0` is false; nonzero is true). Missing, empty,
or invalid values default to `false`. It is read when build arguments are evaluated. When enabled,
Aspire passes `-mt:false` for SDKs that support the switch; older or unsupported SDKs do not receive
the switch. This selects MSBuild's non-multithreaded mode, but does not disable all build
parallelism. It does not affect the initial AppHost compilation, publishing, or IDE-owned builds.

### Restoring projects individually

Coordinated project builds restore all projects in a compatible group together, without introducing
solution-specific MSBuild properties. This avoids repeatedly restoring overlapping project graphs.
Like solution-level restore, it does not invoke each root project's `Restore` target separately.
Custom targets attached directly to that target, such as `BeforeTargets="Restore"` or
`AfterTargets="Restore"`, therefore do not run for each project.

Individual restore is a supported alternative for projects that depend on those hooks.
Set `Aspire:Dotnet:RestoreProjectsIndividually` to `true` in the **AppHost's configuration**.
For example, set `Aspire__Dotnet__RestoreProjectsIndividually=true` in the
environment before starting the AppHost, or add the following to its `appsettings.json`:

```json
{
  "Aspire": {
    "Dotnet": {
      "RestoreProjectsIndividually": true
    }
  }
}
```

The setting defaults to `false` and is read when the build plan is created. It applies to every
generated traversal in that AppHost; it is not a resource runtime environment variable. With
individual restore, each root project's restore runs serially while builds remain parallel.

A traversal also uses the per-project restore path when the selected NuGet restore targets are
unavailable or its top-level MSBuild context enables `RestoreUseStaticGraphEvaluation`. NuGet's
static restore requires a restore-capable entry project, which the generated SDK-less traversal is
not. The reason for selecting individual restore is reported in the build resource's logs. Restore
failures are not retried using another strategy.

Direct builds for file-based apps and project-specific build environments, individual Rebuild
commands, and publishing are unchanged.

### Select a launch profile

Configure a .NET service's launch profile independently of the AppHost language:

**C#**

```csharp
builder.AddDotnetProject("api", "../api/api.csproj",
    options => options.LaunchProfileName = "https");
```

**TypeScript**

```typescript
await builder.addDotnetProject("api", "../api/api.csproj", {
    launchProfileName: "https"
});
```

Omitting the options, or leaving `launchProfileName` null, selects the default profile.
Set `excludeLaunchProfile: true` to disable profiles; this takes precedence over a supplied
profile name. Set `excludeKestrelEndpoints: true` to stop deriving model endpoints from Kestrel
configuration; this does not rewrite or disable the service's own Kestrel configuration.
The corresponding C# `ProjectResourceOptions` properties have the same behavior.

When migrating the obsolete C# string overload, `launchProfileName: null` instead meant
**disable profiles**: translate it to `options => options.ExcludeLaunchProfile = true`.
Legacy polyglot omitted/null arguments mean default options, not profile exclusion.
See the [migration guide](../../docs/migrate-from-addproject.md#c-launch-profiles-null-is-not-always-the-default).

The plain-data `DotnetProjectOptions` input is specific to the polyglot `addDotnetProject` API.
It does not change the shared `ProjectResourceOptions` handle used by the legacy polyglot
`addProject` and `addCSharpApp` APIs.

### Configure the build environment

Use `WithDotnetBuildEnvironment` on the distributed application builder to pass an app-wide
environment variable and matching MSBuild global property to coordinated run-mode SDK-style
.NET project builds. Project-specific `WithBuildEnvironment` values override an app-wide value
with the same name. These values are not added to launched project environments; configure the
same variable with `WithEnvironment` separately when it is needed at runtime.

```csharp
builder.WithDotnetBuildEnvironment("SkipAssets", "true");
builder.AddDotnetProject("worker", "../worker/worker.csproj");
```

**TypeScript**

```typescript
await builder.withDotnetBuildEnvironment("SkipAssets", "true");
await builder.addDotnetProject("worker", "../worker/worker.csproj");
```

IDE debugging requires a launcher that advertises `project-with-external-build.v1`. Aspire rejects
this API when the active IDE session supports only the legacy project launch contract because that
launcher cannot reliably locate output produced with app-wide build settings. The .NET SDK's `dotnet watch`
is not rejected, because .NET project resources run as processes when it runs the AppHost.

Use `WithBuildEnvironment` when an environment variable must affect MSBuild evaluation for an SDK-style
`.csproj`, `.fsproj`, or `.vbproj` resource. File-based `.cs` apps do not support build-only environment variables and are rejected when
`WithBuildEnvironment` is called. Projects with build-specific environment variables use serialized direct
builds instead of a shared traversal build. Build environment variables are not added to the launched process;
configure the same variable with `WithEnvironment` as well when it is needed at runtime. The same build-only
values are applied when the project is published through the .NET SDK container targets.
On Windows, Aspire composes the configured or inherited `MSBUILDNODEHANDSHAKESALT` value with the current
run's salt only in the coordinated build or rebuild process environment. The build and Aspire's query of the
built project's launch properties both receive the original value (empty when no salt is set) as an MSBuild
global property, so `$(MSBUILDNODEHANDSHAKESALT)` evaluates to that value in both and ignores a value assigned
in the project or its imports. Aspire passes the original value to IDE launches, including Azure Functions IDE
launches, only for a salt configured with `WithBuildEnvironment`, as part of the build environment. File-based
app launches (`dotnet run --file --no-build`) never receive it. When an inherited or unset salt isn't passed, a
value assigned in the project takes effect in those launches but not in the build, so don't assign
`MSBUILDNODEHANDSHAKESALT` in a project whose output paths depend on it.

IDE debugging with `WithBuildEnvironment` requires a launcher that advertises
`project-with-external-build.v1` and consumes the coordinated build context. Aspire rejects legacy
project-only IDE sessions because those launchers cannot reliably locate customized build output. The .NET
SDK's `dotnet watch` is not rejected, because .NET project resources run as processes when it runs the AppHost.

Container publishing rejects build environment properties that can redirect the artifact tracked by Aspire:
`ContainerRepository`, `ContainerImageTag`, `ContainerImageTags`, `ContainerRegistry`,
`ContainerImageName`, `PublishImageTag`, `AutoGenerateImageTag`, `RegistryUrl`,
`ContainerArchiveOutputPath`, `ContainerImageFormat`, `LocalRegistry`, `RuntimeIdentifier`,
`RuntimeIdentifiers`, `ContainerRuntimeIdentifier`, and `ContainerRuntimeIdentifiers`. Configure
supported image identity, destination, format, and target platform settings with
`WithContainerBuildOptions` instead.

Do not use `WithBuildEnvironment` for secrets. Aspire carries these values in build process environments
and, for external-build-capable IDEs, launch metadata. Protected temporary MSBuild response files
preserve global-property semantics without exposing values in process command lines, but values can
appear in build diagnostics and are not a general-purpose secret transport.

**C#**

```csharp
builder.AddDotnetProject("worker", "../worker/worker.csproj")
    .WithBuildEnvironment("BUILD_FLAVOR", "custom");
```

**TypeScript**

```typescript
await builder
    .addDotnetProject("worker", "../worker/worker.csproj")
    .withBuildEnvironment("BUILD_FLAVOR", "custom");
```

### EF Core operations

EF Core migration operations wait for the coordinated build in run mode, without waiting for the application
to start. However, `dotnet-ef` does not receive `WithBuildEnvironment` customizations as MSBuild global properties.
The EF integration warns once per requested operation and continues, including when generating publish scripts
or bundles. EF may use suitable output, select different or stale output, or fail because the expected output
is missing. Ordinary run-mode EF commands retain `--no-build`; publish-time script and bundle generation
allow EF to build the participating projects.

Where equivalent, use shared project-file or `Directory.Build.props` settings so the coordinated build and EF
evaluate the same values. Runtime `WithEnvironment` is not an equivalent workaround. See the
[EF Core integration guidance](../Aspire.Hosting.EntityFrameworkCore/README.md#coordinated-builds-and-custom-build-inputs)
for the remaining compatibility risk.

## .NET CLI tools

Use the experimental `AddDotnetCliTool` API to acquire a NuGet .NET tool package when the resource
starts. It does not permanently install the tool. `WithArgs` supplies arguments to the tool, not
to `dotnet tool exec`.

**C#**

```csharp
#pragma warning disable ASPIREDOTNETCLITOOL001

builder.AddDotnetCliTool("ef", "dotnet-ef")
    .WithToolVersion("10.0.*")
    .WithArgs("--help");
```

**TypeScript**

```typescript
await builder.addDotnetCliTool("ef", "dotnet-ef")
    .withToolVersion("10.0.*")
    .withArgs(["--help"]);
```

`WithToolPrerelease` allows prerelease packages when no explicit version is set.
`WithToolSource` adds package sources; combine it with `WithToolIgnoreExistingFeeds` to use only
the configured sources. `WithToolIgnoreFailedSources` treats source failures as warnings.
The resource retains executable environment, endpoint, custom launch-argument, and manifest
publishing support. It is classified as a tool in the dashboard.

### Migrating from AddDotnetTool

The core `AddDotnetTool` factories, `DotnetToolResource`, and `DotnetToolAnnotation` are deprecated
but remain functional in `Aspire.Hosting`. The six legacy `WithTool*` methods are not deprecated
and remain supported for `AddEFMigrations` callbacks. Existing binaries and generated clients do not
need a rebuild, an additional package, or SDK regeneration just to keep working.
Source builds treating warnings as errors may need a targeted `CS0618` suppression while migrating.
The original experimental diagnostic, `ASPIREDOTNETTOOL`, still applies to that legacy API.

To opt into the replacement, add `Aspire.Hosting.Dotnet` and replace `AddDotnetTool` with
`AddDotnetCliTool`. For explicit types and annotation queries, replace `DotnetToolResource` and
`DotnetToolAnnotation` with `DotnetCliToolResource` and `DotnetCliToolAnnotation` from
`Aspire.Hosting.Dotnet`. Factory extensions remain in `Aspire.Hosting`, and the six `WithTool*`
method names are unchanged. The new family uses diagnostic `ASPIREDOTNETCLITOOL001`.

The resource families are independent types, so update typed builders, custom subclasses, and
model queries together. New polyglot callers regenerate their SDK after adding this integration;
both API families can coexist. EF migration callbacks intentionally continue receiving the
legacy `DotnetToolResource` in this release.

## MSTest test resources (experimental)

`AddMsTest` / `addMsTest` adds an executable MSTest `.csproj` as a run-only test resource.
All MSTest hosting APIs are experimental under `ASPIRETESTING001`.
The test project must enable the Microsoft.Testing.Platform (MTP) runner and register
`Microsoft.Testing.Extensions.TrxReport`. `MSTest.Sdk` with its Default extensions profile
provides both. Legacy VSTest library projects are not supported; Aspire does not modify
project dependencies, SDK selection, or runner configuration.

**C#**

```csharp
#pragma warning disable ASPIRETESTING001

var api = builder.AddDotnetProject("api", "../Api/Api.csproj");

builder.AddMsTest("api-tests", "../Api.Tests/Api.Tests.csproj")
    .WithReference(api)
    .WaitFor(api);
```

**TypeScript**

```typescript
const api = await builder.addDotnetProject("api", "../Api/Api.csproj");

await builder.addMsTest("api-tests", "../Api.Tests/Api.Tests.csproj")
    .withReference(api)
    .waitFor(api);
```

The preview CLI command is disabled by default. Run the application with
`features__testCommandEnabled=true aspire test` to opt in for that invocation.
This flag gates CLI registration only; it does not change the hosting APIs or ordinary runs.
The CLI reports the run's output location under its
`testruns` directory. Each logical resource has a private directory named after it directly
under the run directory (`<run>/api-tests`).
Before launch, the integration allocates a fresh temporary report directory independently
of the runtime collector and configures the runner to write `results.trx` there.
The asynchronous `WithTesting(context => ...)` collector starts only during testing,
waits for process completion, stages the report tree into `context.OutputPath`, and
publishes individual test results to the common run. Failed processes still have their reports collected.
The callback receives a `ResourceTestingContext`: `context.OutputPath` is the resource
directory, while `context.TestingContext.OutputPath` is the containing run root.
Generated TypeScript exposes the same root through `await context.testingContext().outputPath()`.
Missing reports, malformed XML, unsupported outcomes, and inconsistent counters fail
collection explicitly. Passing tests cannot override a failed process or failed collection.
Explicit TRX outcomes preserve their meaning: `Passed` maps to Passed, `Failed` to Failed,
`Error` to Error, `Timeout` to TimedOut, `Inconclusive` to Inconclusive, and `Aborted` to
Cancelled. MTP's `NotExecuted` represents a skipped test and maps to Skipped; a run-level
abort does not rewrite it or invent results for tests with no reported row.
Only Passed and Skipped are non-failing, including when a process exits zero.
Published TimedOut or Cancelled results are ordinary test failures, not command timeout
or interruption.

The [MTP TRX serializer](https://github.com/microsoft/testfx/blob/v4.4.0/src/Platform/Microsoft.Testing.Extensions.TrxReport/TrxReportEngine.Results.cs)
currently writes timeout rows as `Failed` and distinguishes them only in aggregate counters.
Its [state converter](https://github.com/microsoft/testfx/blob/v4.4.0/src/Platform/Microsoft.Testing.Extensions.TrxReport/Streaming/TrxTestResultExtractor.cs)
also collapses error/cancellation into `Failed`. Those reports retain
Failed: this integration cannot recover per-test identities or categories lost upstream.
Summary counters are reconciled without inferring which failed row timed out.
A failed TRX run summary causes a collection error only when no individual failing
outcome explains it, without manufacturing individual error results. With failing cases,
collection can complete successfully while the overall test outcome fails.
Unknown/progress-only test states fail explicitly.

Raw reports and attachments within that fresh report tree remain in the resource directory.
Paths referenced by the TRX are not followed; symbolic links/reparse points in either tree
are rejected. Runner temporary files are cleaned up by the AppHost's file-system service
on disposal (unless its debugging preservation option is enabled). Runner files and staged
copies use their respective writer's permissions; no per-file `0600` guarantee is made.
Calling `WithTesting` again replaces the built-in collector while retaining the runtime
output context; a marker-only call clears collection, without removing runner setup.

Execution uses `dotnet run --project <absolute.csproj> --no-launch-profile -- <runner args>`,
with the project directory as its working directory. Builds and restores are independent
of `AddDotnetProject`'s coordinated builds, so avoid concurrent builds of shared outputs.
Environment variables, service references, endpoints, and dependency waits compose as on
other executable resources. The test application must consume the injected configuration;
`WithReference` does not itself configure a test's HTTP client.

Use `MsTestOptions` to select a configuration, one target framework, or runner arguments:

```csharp
builder.AddMsTest("api-tests", "../Api.Tests/Api.Tests.csproj",
    new Aspire.Hosting.Dotnet.MsTestOptions
    {
        Configuration = "Release",
        TargetFramework = "net10.0",
        Args = ["--filter", "FullyQualifiedName~Smoke"]
    });
```

The TypeScript options object uses `configuration`, `targetFramework`, and `args`.
Multi-targeted projects require an explicit framework. Arguments are separate tokens, not
shell-quoted strings; `WithArgs` also appends runner arguments after the `--` separator.
Report destination flags, report filenames, response files, and MTP server mode are reserved.
Only one invocation per resource is supported during testing: replicas, restarts, retries,
merged reports, and nested legacy TRX results are not supported. Data-driven MTP results are
kept separately by execution identity even when display names repeat.

During ordinary `aspire run`, the project still executes, but Aspire does not add reporting
arguments or collect results. MSTest resources are excluded from publish/deploy output.
Cancellation follows the common testing lifecycle and prevents further result publication;
whether shutdown leaves a finalized TRX depends on the runner's shutdown behavior.

See [MSTest runner configuration](https://learn.microsoft.com/dotnet/core/testing/unit-testing-mstest-running-tests)
and [MTP test reports](https://learn.microsoft.com/dotnet/core/testing/microsoft-testing-platform-test-reports)
for prerequisites and reporting options.

## Authoring specialized .NET integrations

The experimental generic `AddDotnetProject<TResource>` overload supports resources derived from
`DotnetProjectResource`. It accepts a resource name/path, a factory receiving the resource name
and resolved working directory, an integration-specific external-build capability, a resource
configuration callback, and a run-argument transform. It returns the specialized builder without
replacing its resource object. Callers opt into diagnostic `ASPIREPROJECTS001`.

| Shared factory | Integration configuration callback and transform |
|---|---|
| Resolves paths and supplies one managed metadata annotation | Chooses common or full framework defaults |
| Constructs and registers the resource | Configures framework endpoints, storage, and additional telemetry |
| Coordinates builds using the supplied capability | Selects IDE launch support and produces its specialized payload |
| Configures the SDK-selected process invocation and tool arguments | Transforms the SDK run arguments it owns; consumes the supplied program/profile arguments in custom IDE launchers |
| Enables SDK container publishing | Adds framework-specific deployment annotations |

The configuration callback runs after metadata is attached and before final launch wiring observes
the selected debug-support annotation. Do not register the resource again, replace its metadata,
or copy the coordinator into the integration.

The run-argument transform is required. Aspire calls it when it launches an SDK-style project's
coordinated build output as a process, after `ComputeRunArguments` succeeds; it isn't called for
file-based apps or when an IDE launches the resource. It receives the resource, the SDK's run command,
which is informational and can't be changed, and the SDK's `RunArguments` parsed into a list. It returns
the arguments to launch with, which precede the program and launch-profile arguments. Return a non-null
list that keeps every argument the integration doesn't own; ordinary projects pass
`static (_, _, arguments) => arguments`. For example, the Functions integration removes listener options
from the SDK's host arguments that its endpoint configuration owns, and rejects conflicting values.
Aspire calls the transform again when the resource restarts, so keep it deterministic and free of side
effects. A later `WithLaunchToolArgs` call replaces the transformed arguments.

Use experimental `WithDotnetBaseDefaults` for common .NET profile/environment, telemetry/logging,
metadata validation, and Rebuild infrastructure without IDE debugging, ASP.NET endpoint, or web-server
settings. Specialized integrations explicitly register their own debug support.
Use `WithProjectDefaults` for the full ordinary-project behavior, including ordinary project debugging,
Kestrel/application URL discovery, and web-server certificate/port configuration. Apply only one of these defaults helpers,
once per resource. Neither helper replaces the factory's build/launch/publishing responsibilities.

Integrations that supply listening-address environment variables use experimental
`ShouldInjectEndpointEnvironment(resource, endpoint)` to honor the shared HTTP/HTTPS eligibility,
explicit target-port environment variables, and composed `WithEndpointsInEnvironment` filters.
This helper does not remove endpoints or change ingress. Preserve explicit environment values;
callers opting out of automatic configuration must still configure an appropriate listening address.

Integrations whose projects run MSBuild tasks that keep build outputs open after they finish (for example, by not
disposing a file stream) add experimental `DisableMSBuildNodeReuseAnnotation` in the configuration callback. The
.NET 11 SDK keeps MSBuild processes running between builds, so on Windows such a handle makes the next build of the
project fail with `CS2012`. For a marked resource on Windows, Aspire passes `-nodeReuse:false` to the coordinated
build that includes the project and to the resource's Rebuild command, so their MSBuild processes exit when the
build finishes. Other projects in the same coordinated build share the setting, and every such build starts MSBuild
from scratch, which makes it slower. The annotation has no effect on Linux and macOS, where open files don't prevent
replacing build outputs, and doesn't change builds that an IDE runs. The Functions integration applies it to every
.NET Functions project.

An IDE must advertise the integration's own external-build contract before Aspire coordinates that
integration's IDE build. Ordinary `project-with-external-build.v1` support is not sufficient for a
specialized launcher such as Functions. A specialized IDE-built fallback waits for an existing
coordinated initial-build batch before launching. This intentionally allows an unrelated failed initial
build to block the fallback; no batch is created solely for it. A generic `project` fallback retains
the ordinary-project coordinated prebuild without suppressing the IDE build.
Legacy launchers reject `WithBuildEnvironment`; framework integrations must also reject other
customized settings their fallback contract cannot represent.

## Publishing

Resources created with `AddDotnetProject` participate in the same .NET SDK container publishing pipeline as
legacy project resources. Project files, directories containing a single supported project file, and file-based
C# apps are emitted as project resources in the Aspire manifest and can be deployed through supported compute
environments.

Constructing `DotnetProjectResource` directly does not supply metadata, SDK publishing, or registration
with the coordinated-build planner. Use the factory and compose annotations/configuration rather than
subclassing to obtain those behaviors.

File-based apps preserve the .NET SDK's publishing defaults, including Native AOT. Native AOT cannot compile
across operating systems, so publishing a file-based app from Windows or macOS to a Linux container can fail.
To publish a framework-dependent container instead, add this directive to the C# file:

```csharp
#:property PublishAot=false
```

Alternatively, run publishing on the target operating system to retain Native AOT. Aspire reports focused
guidance when it detects this cross-operating-system failure.

### Archive output paths

Set `Destination` to `ContainerImageDestination.Archive` in `WithContainerBuildOptions` to save an SDK-built
image as an archive. An archive-only SDK build does not require Docker or Podman to be running; layering files
from another container still requires a container runtime. With Docker, the layering build uses Docker's local
image store and `docker image save` exports the result. Docker Engine 25 or later is required for
`ContainerImageFormat.Oci`, because older engines do not write an OCI image layout; Podman supports both formats.

Layered archive publishing uses private temporary image tags and does not overwrite or delete an existing
local image with the configured destination name and tag. The archive still contains that configured image
identity. Temporary images are cleaned up after publishing, including when a build fails or is canceled.

For .NET SDK publishing, a non-existent `OutputPath` with any filename extension is an explicit archive
filename. This includes custom extensions such as `image.custom`, not only `.tar`. A path without an extension,
a path ending in the platform's directory separator, or an existing directory is a directory, and the archive is
written to `<LocalImageName>.tar` in that directory. A registry-qualified name is flattened into one file name;
for example, `team/program` is written to `team-program.tar`. Prefer an explicit archive filename when configuring
output consumed by other tools.

Archives are always written as uncompressed tar files, matching the .NET SDK. A `.tar.gz` or `.tgz` filename
does not compress the archive, and Aspire logs a warning when one is configured. This also applies to
Dockerfile/container-runtime publishing. The filename, location, and
format are the same whether or not `PublishWithContainerFiles` layers files into the image.

These conventions are based on the .NET SDK's, but Aspire chooses the directory filename itself.
Dockerfile/container-runtime publishing uses the same explicit-filename rule, but a directory receives
`<LocalImageName>-<LocalImageTag>.tar`. See the [SDK archive publishing documentation](https://learn.microsoft.com/dotnet/core/containers/sdk-publish#publish-net-app-to-a-tarball).

### Other publishing options

Call `PublishAsDockerFile(...)` or `publishAsDockerFile(...)` to use an explicit Dockerfile instead of .NET SDK
container publishing. Call `ExcludeFromManifest()` or `excludeFromManifest()` when the resource is intentionally
available only during local orchestration.

## Migrating from legacy project resources

Start with the [AddProject migration guide](../../docs/migrate-from-addproject.md).
For C# and TypeScript AppHosts targeting a version that includes Project V2, the
[`aspire-project-v2-migration` agent skill](https://github.com/microsoft/aspire-skills/tree/main/skills/aspire-project-v2-migration)
assesses existing project resources and proposes a migration for approval before editing.
It preserves supported resource configuration and identifies unsupported patterns. Its inventory must
be updated separately for SDK-style F#/VB support, stable consumer APIs, and retained Functions, MAUI,
custom-metadata/subtype, and external-build exceptions; an installed skill may predate those changes.
It does not upgrade the AppHost's Aspire version.

## Additional documentation

- https://aspire.dev/integrations/gallery/
- [Aspire documentation](https://aspire.dev/)

## Feedback & contributing

https://github.com/microsoft/aspire
