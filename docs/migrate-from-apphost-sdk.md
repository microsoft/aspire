# Migrating off Aspire.AppHost.Sdk

`Aspire.AppHost.Sdk` is obsolete (see diagnostic [`ASPIRE012`](list-of-diagnostics.md)) but remains
functional for staged migration, including original `ProjectReference`-based C# resources.
No removal date has been agreed. It historically did two things for a C# AppHost project:

1. Defaulted AppHost `ProjectReference` items to `IsAspireProjectResource=true`, generating
   `Projects.*` metadata for `AddProject` declarations and linking service builds to the
   AppHost's build graph. The reference alone did not register a running resource.
2. Added implicit `PackageReference` items for the dashboard and DCP packages for the current RID.

Both responsibilities have supported alternatives:

* **Project Resource v2** (the [`AddDotnetProject`](../src/Aspire.Hosting.Dotnet/DotnetProjectHostingExtensions.cs)
  API) replaces (1) with path-based declarations and coordinated service builds, without
  requiring generated `Projects.*` metadata.
* The **Aspire CLI bundle** (`AspireUseCliBundle=true`) replaces (2) by resolving the dashboard and
  DCP from the Aspire CLI installation instead of adding RID-specific package references.

This guide walks through migrating a C# AppHost project off `Aspire.AppHost.Sdk`.
All six legacy .NET-hosting `AddProject` overloads are also obsolete, independently of
the SDK diagnostic. They remain functional for staged migration. See the
[AddProject migration guide](migrate-from-addproject.md) for overload/profile translations,
returned resources, generic definitions/calls, and supported legacy exceptions.

Agent-assisted migration belongs to the existing
[`aspire-project-v2-migration` plugin skill](https://github.com/microsoft/aspire-skills/blob/main/skills/aspire-project-v2-migration/SKILL.md),
not a duplicate repository-local skill. Its capability-gated SDK-removal guidance
is proposed in [microsoft/aspire-skills#93](https://github.com/microsoft/aspire-skills/pull/93);
until that companion merges and publishes, do not assume an installed plugin has it.

## 1. Switch the project SDK

Before:

```xml
<Project Sdk="Aspire.AppHost.Sdk/9.x.x">
```

After:

```xml
<Project Sdk="Microsoft.NET.Sdk">
```

Keep the AppHost identity explicit in the project file:

```xml
<PropertyGroup>
  <IsAspireHost>true</IsAspireHost>
</PropertyGroup>
```

Tools such as `azd` query `IsAspireHost` before restoring packages to decide whether to
generate infrastructure from the AppHost. The old SDK supplied this property before restore;
with the plain SDK, the default from `Aspire.Hosting.AppHost` is only available after its
NuGet imports have been generated. Declaring the property explicitly preserves detection
on clean CI agents. Otherwise, `azd provision` can treat the project as an ordinary .NET
service and look for a checked-in `infra/main.bicep` instead of generating infrastructure.
Restoring the AppHost before starting `azd` is a workaround for this detection gap.
This applies to project-based (`.csproj`) AppHosts; see [File-based AppHosts](#file-based-apphosts)
for the `azd` limitation that affects `apphost.cs`.

## 2. Add explicit AppHost and .NET project integration packages

Choose a release that supports `AddDotnetProject`. Add explicit references to
`Aspire.Hosting.AppHost` and `Aspire.Hosting.Dotnet` at compatible versions from that release;
`AddDotnetProject` is provided by the latter package, not by `Aspire.Hosting.AppHost`.
Replace `17.x.x` below with an available version; it is not a literal package version.

```xml
<ItemGroup>
  <PackageReference Include="Aspire.Hosting.AppHost" Version="17.x.x" />
  <PackageReference Include="Aspire.Hosting.Dotnet" Version="17.x.x" />
</ItemGroup>
```

The `Aspire.Hosting.AppHost` package establishes `IsAspireHost` and supplies the AppHost targets,
including `dotnet run` integration. It does not automatically promote ordinary project
references into resources.

After NuGet restore, the AppHost package makes `$(AspireHostingSDKVersion)` available to
properties in the project file. Unlike the old SDK, its `.props` import depends on restore,
so don't use this property in `Directory.Build.props` or other imports that run before
NuGet's generated `.props` file.

### Central Package Management

If `ManagePackageVersionsCentrally` is enabled, place the AppHost and Dotnet versions
on `PackageVersion` items in `Directory.Packages.props` and omit `Version` from the
corresponding `PackageReference` items in the AppHost project. Do not remove the explicit
AppHost reference during migration.

New AppHost templates currently emit explicit package versions. Creating an AppHost
under an existing CPM root therefore requires this manual adjustment before restore;
otherwise NuGet reports `NU1008`, even if matching central versions already exist.
This is an expanded limitation compared with the former SDK-only AppHost template.
Starter service projects and optional integrations may also need their package versions
moved to the central file. See [NuGet/Home#12967](https://github.com/NuGet/Home/issues/12967).

## 3. Install the required Aspire CLI bundle

```xml
<PropertyGroup>
  <AspireUseCliBundle>true</AspireUseCliBundle>
</PropertyGroup>
```

The bundle is the default and cannot be disabled. The explicit property above can be omitted.
Setting it to `false` produces the unsuppressible `ASPIRE013` error.
The dashboard and DCP are resolved from your Aspire CLI installation
(see [the CLI bundle spec](specs/bundle.md)) instead of being added as RID-specific
`PackageReference` items. Make sure the [Aspire CLI](https://get.aspire.dev) is installed.

## 4. Convert ProjectReference-based resources to AddDotnetProject

`Aspire.AppHost.Sdk` defaulted every `ProjectReference` to `IsAspireProjectResource=true`, which
generated a `Projects.<Name>` metadata class used by `builder.AddProject<Projects.Name>(...)`
resource declarations. With Project Resource v2, add each ordinary service explicitly with
`AddDotnetProject` and its real project path. Remove a `ProjectReference` only when it is
no longer needed for metadata, assembly references, or other build inputs:

Before:

```xml
<ItemGroup>
  <ProjectReference Include="..\MyService\MyService.csproj" />
</ItemGroup>
```

```csharp
var myService = builder.AddProject<Projects.MyService>("myservice");
```

After:

```csharp
var myService = builder.AddDotnetProject("myservice", "../MyService/MyService.csproj");
```

Paths are AppHost-relative, not relative to the current shell directory. Inspect the original
reference or metadata; a normalized `Projects.*` class name cannot reliably be transformed into
a filename. V2 supports SDK-style `.csproj`, `.fsproj`, and `.vbproj` files, directories containing
exactly one total supported project, and file-based `.cs` apps requiring .NET 10 or later.
It does not add script/old-project-system support or implement the new service/AppHost watcher.

If a referenced project should remain a plain `ProjectReference` (for example, a shared library that
isn't itself an orchestrated resource), keep the `ProjectReference` item and set
`IsAspireProjectResource="false"` on it, or simply leave it as-is once the SDK's automatic
defaulting is gone - under plain `Microsoft.NET.Sdk`, `ProjectReference` items are never
auto-promoted to Aspire resources.

Preserve resource names and equivalent endpoint configuration, references, waits, and other chained
configuration. Review overloads individually: C#'s explicit string `launchProfileName: null` disables
profiles, while a null options property or legacy polyglot null selects defaults. Use
`options => options.ExcludeLaunchProfile = true` for the C# string-null case.
`AddDotnetProject` returns `IResourceBuilder<DotnetProjectResource>`, not a legacy project builder.
The [canonical guide](migrate-from-addproject.md) covers typed helpers and fluent API selection.

Keep metadata/build references still needed by `WithMigrationsProject<Projects.Data>()`,
Blazor client metadata, test fixtures, custom integrations, or intentionally legacy resources.
Functions, MAUI, custom subtype/metadata contracts, and external-build ownership may require
staying on the legacy path; removing the SDK is not automatically equivalent for those cases.

`AddDotnetProject` builds its resource project when running it. Removing the resource
`ProjectReference` means `dotnet build` of the AppHost alone no longer builds that service;
keep resource projects in the solution and in CI build/publish inputs.
Also preserve required test payloads and selection edges: a runtime service path does not package
its sources or outputs for a remote test runner.

## File-based AppHosts

Replace the obsolete SDK directive with explicit package directives:

```csharp
#:package Aspire.Hosting.AppHost@17.x.x
#:package Aspire.Hosting.Dotnet@17.x.x
#:property AspireUseCliBundle=true
```

Use actual compatible package versions, retain run configuration and user secrets, and migrate
resource declarations as above. The AppHost package disables Native AOT for file-based AppHosts,
matching the old SDK behavior.

`azd` does not evaluate MSBuild properties for file-based AppHosts. It recognizes `apphost.cs`
only when the file contains the `#:sdk Aspire.AppHost.Sdk` directive
(see [`IsSingleFileAspireHost`](https://github.com/Azure/azure-dev/blob/main/cli/azd/pkg/tools/dotnet/dotnet.go)),
so neither `IsAspireHost` nor restoring the AppHost first makes a migrated `apphost.cs` detectable.
If you deploy a file-based AppHost with `azd`, keep the `#:sdk` directive for now and suppress
`ASPIRE012` with `#:property SuppressAspireAppHostSdkObsoleteWarning=true`, or convert the AppHost
to a `.csproj` project that declares `IsAspireHost` as described in step 1.

## Verify the migration

Restore and build the AppHost, then run it with the matching Aspire CLI installation.
Verify the dashboard starts, resource names and endpoints are unchanged, services return
expected responses, and Restart/Rebuild work. Check service-to-service references and waits,
not just whether the AppHost compiles. Build the solution separately to check genuine library
references and resource-project build inputs.

An unresolved CLI bundle produces the `ASPIRE009` warning with installation/setup guidance.
The build still succeeds so build-only jobs don't need a CLI installation, and the AppHost
resolves the bundle again when it starts. If the AppHost is run on this machine, fix the
installation or explicit bundle path rather than suppressing the diagnostic.
Pinned DNX selection uses the CLI version paired with `Aspire.Hosting.AppHost`, independently
of an older SDK retained during staged migration.

### Build-only jobs

By default, a build that can't find the bundle runs `aspire setup`, through DNX if necessary. That needs
network access and can take minutes before it gives up. Jobs that never run the AppHost, such as
compile-only CI or CodeQL, can skip it:

```shell
dotnet build -p:AspireSkipCliBundleResolution=true
```

MSBuild also reads the property from an environment variable with the same name, which helps when the
job doesn't control the build command. The build then does no bundle lookup or setup and doesn't report
`ASPIRE009`.

The property affects only the build. The AppHost still needs the bundle to run: `aspire run` supplies the
paths, and other launches look for an installed bundle at startup and fail with installation guidance if
there is none. Don't set the property for jobs that run `Aspire.Hosting.Testing` tests unless the bundle is
already installed.

## Suppressing the warning temporarily

If you need more time to migrate, you can suppress `ASPIRE012` while you plan the migration:

```xml
<PropertyGroup>
  <SuppressAspireAppHostSdkObsoleteWarning>true</SuppressAspireAppHostSdkObsoleteWarning>
  <!-- or: -->
  <NoWarn>$(NoWarn);ASPIRE012</NoWarn>
</PropertyGroup>
```

This suppresses only `ASPIRE012`, not `AddProject`'s `CS0618`. For a genuinely retained legacy
call, use a localized `CS0618` suppression with its compatibility rationale.
Suppression does not migrate resources or remove the need for a working CLI bundle.
The obsolete SDK remains functional for users who have not migrated.
