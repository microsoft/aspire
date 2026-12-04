# Integrations

This folder contains Aspire applications used within this repository for testing.

These are not intended as samples! In order to develop in this repository, we need some non-standard approaches that are not recommended or might not work elsewhere.

To find samples, see https://github.com/microsoft/aspire-samples

## File-based apps

Single-source AppHosts use `apphost.cs`, and single-source services keep their existing
entry-point filename (usually `Program.cs`). From the application directory, run an
AppHost with `aspire start --apphost apphost.cs --non-interactive`, or run a service with
`dotnet run Program.cs`. Existing launch profiles and application settings remain beside
the entry point. The `aspire.config.json` files select the appropriate AppHost.

To build a file-based app without starting it, pass its source path explicitly:

```powershell
dotnet build playground\HealthChecks\HealthChecksSandbox.AppHost\apphost.cs
dotnet build playground\HealthChecks\HealthChecksSandbox.PlainHealthService\Program.cs
```

File-based apps are solution items and are not built by a solution build. Their directives
preserve the repository's target framework, assembly names, namespaces, secrets IDs, and
project dependencies. `AspirePlaygroundReferences` lists first-party integrations for the
shared playground build to resolve to source projects in-repo or built packages on Helix.
The AppHost SDK is imported from source, like the existing FileBasedApps playground;
the commented `#:sdk Aspire.AppHost.Sdk` directive documents the normal out-of-repo SDK.

Projects remain where they are simpler or necessary: multi-source apps, Razor/Blazor,
MAUI clients, Azure Functions, EF migration tooling, shared libraries, custom build/code-generation inputs,
AppHosts referenced as compiled test fixtures, and playgrounds specifically exercising
project-based behavior (DotnetProject, ProjectResourceExtensions, NativeIntegrations,
AspireCliTesting, and aspireify evaluation fixtures). Kafka playgrounds are unchanged.

## Refresh playground manifests

Run `pwsh -File eng/refreshManifests.ps1` from the repository root. The script builds the
repository and runs the `generate-manifest` profile for each `*AppHost.csproj` or
`apphost.cs` that defines one. File-based AppHosts are built explicitly first.
Publishing directly from the build outputs does not start the orchestrator or require installing
a released Aspire CLI.

If the build or a manifest command fails, the script stops before the workflow can publish a
partial update.
