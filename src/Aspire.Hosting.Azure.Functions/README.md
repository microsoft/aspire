# Azure Functions hosting integration

Use this integration to model, configure, and orchestrate Azure Functions apps in an Aspire solution.

## Getting started

### Prerequisites

* An Aspire project based on the starter template.
* An Azure Functions app. C# isolated-worker apps can be referenced as SDK-style projects. TypeScript and JavaScript apps can be referenced by directory.
* Azure Functions Core Tools for local .NET and JavaScript Functions apps. TypeScript Functions apps normally reference `azure-functions-core-tools` from `devDependencies` and run it through an npm script.
* For .NET 10 apps using the current queue binding packages, use Core Tools 4.17.0, the version pinned in this repository's CI. Core Tools 4.13.0 lacks the `System.Memory.Data` 10 assembly required by those bindings. See the [Core Tools 4.17.0 release](https://github.com/Azure/azure-functions-core-tools/releases/tag/4.17.0).

### Add the integration

From your AppHost directory, add the `Aspire.Hosting.Azure.Functions` integration with the Aspire CLI:

```bash
aspire add Aspire.Hosting.Azure.Functions
```

Use `AddDotnetAzureFunction(name, projectPath)` / `addDotnetAzureFunction` for .NET Functions projects. It returns an
`AzureFunctionsResource` based on `DotnetProjectResource`, preserving the Functions host,
binding configuration, and publishing behavior. The old `AddAzureFunctionsProject` overloads
and `AzureFunctionsProjectResource` remain available but are obsolete. See the
[project migration guide](../../docs/migrate-from-addproject.md#azure-functions-projects).

## Usage example

In the AppHost, add an Azure Functions app resource and reference Azure resources with either C# or TypeScript.

**C# - .NET isolated worker project**

```csharp
using Aspire.Hosting.Azure;
using Aspire.Hosting.Azure.Functions;

var builder = DistributedApplication.CreateBuilder(args);

var storage = builder.AddAzureStorage("storage").RunAsEmulator();
var queue = storage.AddQueues("queue");
var blob = storage.AddBlobs("blob");

builder.AddDotnetAzureFunction("functions", "../AzureFunctionsEndToEnd.Functions/AzureFunctionsEndToEnd.Functions.csproj")
    .WithReference(queue)
    .WithReference(blob);

builder.Build().Run();
```

**TypeScript - .NET isolated worker project**

```typescript
import { createBuilder } from "./.aspire/modules/aspire.mjs";

const builder = await createBuilder();
const queue = await builder.addAzureStorage("storage").runAsEmulator().addQueues("queue");

await builder.addDotnetAzureFunction("functions", "../Functions/Functions.csproj")
    .withReference(queue);

await builder.build().run();
```

In C#, call `WithReference` on the builder that `AddDotnetAzureFunction` returns, or on a variable or helper result
declared as `IResourceBuilder<AzureFunctionsResource>`. C# selects `WithReference` by the builder's declared type, so a
builder held as `IResourceBuilder<DotnetProjectResource>` or passed through a generic `IResourceBuilder<T>` helper sets
an ordinary `ConnectionStrings__queue` value instead of the Functions binding settings, such as `queue__queueServiceUri`.
TypeScript and other polyglot AppHosts aren't affected.

For .NET Functions projects, the launch profile selected by `AddDotnetAzureFunction` configures the Functions
endpoint, the Core Tools options such as `--port` and `--useHttps`, and the profile's environment variables. Pass
`DotnetAzureFunctionOptions` to select another profile or none, for example
`new DotnetAzureFunctionOptions { ExcludeLaunchProfile = true }` / `{ excludeLaunchProfile: true }`; without a launch
profile, Aspire assigns the Core Tools port. A named profile must be defined in the project's
`Properties/launchSettings.json`; otherwise `AddDotnetAzureFunction` throws. The AppHost fails when it starts if launch
profile annotations added later, including in before-start callbacks, such as `ExcludeLaunchProfileAnnotation`, change
that selection. The endpoint keeps the port and scheme that the profile's `--port` and `--useHttps` options set when the
resource is added, so after you change those options in `launchSettings.json`, restart the AppHost; until then, the
resource fails to start. Aspire reads the profile's other Core Tools arguments for each launch, so changes to them apply
when the resource restarts. Multiple replicas of a profile that sets the port are the exception: they keep the profile
arguments captured when the AppHost started, so they ignore later changes to the profile until the AppHost restarts.
Aspire reads the profile's environment variables when the resource is added, as it does for `AddDotnetProject`
resources, so changes to them apply after the AppHost restarts.

For .NET Functions projects, `WithReplicas(2)` / `withReplicas(2)` keeps a launch profile's
`--port` as the public proxy port and assigns a separate listener port to each Functions
host. HTTPS, certificate settings, and other profile arguments are preserved. A single
replica retains the direct, fixed-port behavior. This does not change legacy Functions
resources or published container ports.

In publish mode, `WithEndpointsInEnvironment` / `withEndpointsInEnvironment` controls automatic
`ASPNETCORE_URLS` configuration. C# predicates compose; the generated API takes endpoint names,
with an empty list excluding all endpoints. Filters do not remove endpoints, change ingress or
Core Tools run arguments, or override explicit environment values. When opting out, configure a
listening address appropriate for the deployed Functions host.

For `AddDotnetAzureFunction` resources, automatic listening-address configuration
(`ASPNETCORE_URLS` when publishing, and Core Tools `--port` when running without a launch-profile
port) follows the Functions endpoint if it is renamed. If the endpoint is removed, an endpoint
added with its original name (`http`, or `https` for a launch profile using HTTPS) is used instead;
otherwise no listening address is configured.

On Windows, Aspire-owned builds of .NET Functions projects, including Rebuild, don't reuse MSBuild processes
(`-nodeReuse:false`), and other projects that share the same coordinated build don't either. The Functions worker
SDK's build tasks keep the compiled assembly open after they run, so a reused MSBuild process would make the next
build fail with `CS2012`. Starting MSBuild for every build adds about a second to each one. Builds that Aspire doesn't
run, such as `dotnet build` in a terminal, can still leave the assembly open; `dotnet build-server shutdown --msbuild`
releases it.

**C# - TypeScript or JavaScript app directory**

```csharp
#pragma warning disable ASPIREAZUREFUNCTIONS001

using Aspire.Hosting.Azure;
using Aspire.Hosting.Azure.Functions;

var builder = DistributedApplication.CreateBuilder(args);

var storage = builder.AddAzureStorage("storage").RunAsEmulator();
var blob = storage.AddBlobs("blob");

builder.AddAzureFunctionsApp("functions", "../functions", AzureFunctionsLanguage.TypeScript)
    .WithReference(blob);

builder.Build().Run();

#pragma warning restore ASPIREAZUREFUNCTIONS001
```

**TypeScript**

```typescript
import { AzureFunctionsLanguage, createBuilder } from "./.aspire/modules/aspire.mjs";

const builder = await createBuilder();

const storage = await builder.addAzureStorage("storage").runAsEmulator();
const blob = await storage.addBlobs("blob");

await builder.addAzureFunctionsApp("functions", "../functions", AzureFunctionsLanguage.TypeScript)
    .withReference(blob);

await builder.build().run();
```

## TypeScript and JavaScript Functions apps

The directory-based APIs (`AddAzureFunctionsApp`, `AzureFunctionsAppResource`, `AzureFunctionsLanguage`, and the app-specific extension overloads) are experimental pending API review and may change or be removed. C# callers must opt in by suppressing diagnostic `ASPIREAZUREFUNCTIONS001`, for example with `#pragma warning disable ASPIREAZUREFUNCTIONS001`. The .NET Functions APIs do not require this experimental opt-in.

Directory-based Functions apps run on the Azure Functions Node worker with `FUNCTIONS_WORKER_RUNTIME` set to `node`.

TypeScript apps are started with:

```shell
npm run start -- --port <port>
```

The Functions app should include scripts similar to the standard Azure Functions TypeScript template:

```json
{
  "scripts": {
    "build": "tsc",
    "prestart": "npm run build",
    "start": "func start"
  },
  "devDependencies": {
    "azure-functions-core-tools": "^4.0.0",
    "typescript": "^5.0.0"
  }
}
```

JavaScript apps are started directly with:

```shell
func host start --port <port>
```

Use `WithHostStorage` to choose the Azure Storage resource used by the Functions host. If host storage is not specified, Aspire adds an implicit storage resource for the Functions runtime.

When host storage is provisioned in Azure, the Functions app's identity receives the storage resource's default role
assignments, which for `AddAzureStorage` are the Storage Blob, Queue, and Table Data Contributor roles. The implicit storage
resource also grants Storage Account Contributor, which Blob storage bindings require on host storage. For storage selected
with `WithHostStorage`, grant any other roles that the host and its bindings need with `WithRoleAssignments`. Explicit role
assignments replace the storage resource's defaults for that app, so include every required role. See
[Grant permissions to an identity](https://learn.microsoft.com/azure/azure-functions/manage-connections#grant-permissions-to-an-identity).

## Publish and deployment

When a TypeScript or JavaScript Functions app does not include a `Dockerfile`, Aspire publish generates a Dockerfile that uses the official Azure Functions Node image, copies the app to `/home/site/wwwroot`, installs npm dependencies, and runs `npm run build` for TypeScript apps. After the build (or installation for JavaScript), it runs `npm prune --omit=dev` so the deployed app retains only production dependencies.

If the Functions app directory already contains a `Dockerfile`, Aspire uses that Dockerfile instead. Use this to select a different Azure Functions Node image, customize the Node version, or add project-specific build steps.

When deployed to Azure Container Apps, Functions resources are published with the container app
`kind` set to `functionapp`. .NET Functions use SDK container publishing and target port `8080`;
TypeScript and JavaScript Functions use port `80`. Functions apps cannot be published as
Container App Jobs.

## Debugging

.NET isolated-worker Functions projects start Core Tools, which hosts and launches the isolated
worker. The SDK selects the process invocation and host working directory; Aspire does not
launch the worker directly. Core Tools runs the function app in its working directory, the build
output, so `AddDotnetAzureFunction` resources reject `WithWorkingDirectory` when the AppHost starts.

An IDE advertising `azure-functions-with-external-build.v1` launches the output produced by
Aspire's coordinated build without rebuilding it. Build-only environment variables configured
with `WithBuildEnvironment` are used for that build and IDE output evaluation, not injected into
the host or worker runtime environment. On Windows, Aspire's coordinated build evaluates
`$(MSBUILDNODEHANDSHAKESALT)` as the configured or inherited value (empty when unset) and ignores a value
assigned in the project. IDE output evaluation receives that value only when it's configured with
`WithBuildEnvironment`, so don't assign `MSBUILDNODEHANDSHAKESALT` in a Functions project whose output
paths depend on it.

With an older IDE that supports the legacy Functions launcher, or a Visual Studio session (one that
advertises no launch capabilities, or only native `project` support) with the Functions project loaded in
the solution, the IDE builds the project.
Build-only environment customization is rejected for these legacy launchers rather than silently
launching mismatched output. The legacy Functions launcher also rejects non-Debug build configurations;
Visual Studio's generic project launcher receives the requested configuration explicitly.
The generic project fallback retains Aspire's coordinated prebuild, without suppressing the IDE build.
The legacy Functions fallback waits for the existing coordinated initial-build batch, including failures,
but does not add the Functions project to that batch. Upgrade the IDE integration or run outside the IDE
to use Aspire-owned builds with customized settings.
Ordinary project external-build support alone is not Functions external-build support.

The Aspire VS Code extension finds the isolated worker to attach to from Core Tools' worker startup event. It reads
that event from the file named by `--json-output-file` when the project's `RunArguments`, the launch profile, or the
resource arguments supply one, and otherwise from a temporary file of its own. Launches that run at the same time, such
as replicas, can't share such a file, because its events don't identify the Functions host that wrote them. The
extension rejects a launch whose `--json-output-file` another running launch already uses, so remove the option or run
a single replica. A launch whose `--json-output-file` a stopped launch uses, as when the resource restarts, waits until
that launch's Core Tools task exits, up to the startup timeout set by `azureFunctions.pickProcessTimeout`, and fails if
it doesn't. The extension also rejects a `--json-output-file` that is a symbolic link to a file that doesn't exist yet,
because it can't tell which file the Functions host will write until the host creates it. Create the file that the link
points to, or name that file instead of the link.

TypeScript and JavaScript Functions apps use VS Code JavaScript debugging. Aspire does not add a service-discovery endpoint for the Node inspector. During a VS Code debug session, the Aspire extension starts the Functions host with a loopback-only Node inspector port by setting `languageWorkers__node__arguments`, then attaches the JavaScript debugger to that port.

TypeScript debugging assumes the standard Azure Functions TypeScript output under `dist/**/*.js` unless an explicit VS Code debugger configuration overrides `outFiles`.

## Durable Task Scheduler (Durable Functions)

The Azure Functions hosting integration also provides resource APIs for using the Durable Task Scheduler (DTS) with Durable Functions.

In the AppHost, add a Scheduler resource, create one or more Task Hubs, and pass the connection string and hub name to your Functions app resource:

```csharp
using Aspire.Hosting.Azure;
using Aspire.Hosting.Azure.Functions;

var builder = DistributedApplication.CreateBuilder(args);

var storage = builder.AddAzureStorage("storage").RunAsEmulator();

var scheduler = builder.AddDurableTaskScheduler("scheduler")
    .RunAsEmulator();

var taskHub = scheduler.AddTaskHub("taskhub");

builder.AddDotnetAzureFunction("funcapp", "../AzureFunctionsWithDts.Functions/AzureFunctionsWithDts.Functions.csproj")
    .WithHostStorage(storage)
    .WithReference(taskHub);

builder.Build().Run();
```

### Use the DTS emulator

`RunAsEmulator()` starts a local container running the Durable Task Scheduler emulator.

When a Scheduler runs as an emulator, Aspire automatically provides:

* A "Manage" URL for the scheduler resource.
* A "Task Hub Dashboard" URL for each Task Hub resource.
* A `DTS_TASK_HUB_NAMES` environment variable on the emulator container listing the Task Hub names associated with that scheduler.

### Use an existing Scheduler

If you already have a Scheduler instance, configure the resource using its connection string:

```csharp
var schedulerConnectionString = builder.AddParameter(
    "dts-connection-string",
    "Endpoint=https://existing-scheduler.durabletask.io;Authentication=DefaultAzure");

var scheduler = builder.AddDurableTaskScheduler("scheduler")
    .RunAsExisting(schedulerConnectionString);

var taskHubName = builder.AddParameter("taskhub-name", "mytaskhub");
var taskHub = scheduler.AddTaskHub("taskhub").WithTaskHubName(taskHubName);
```

### Deploy a new Scheduler to Azure

When you publish your Aspire application, the Durable Task Scheduler and its Task Hubs are automatically provisioned as Azure resources via generated Bicep templates. The generated infrastructure includes:

* A `Microsoft.DurableTask/schedulers` resource with the `Consumption` SKU.
* A `Microsoft.DurableTask/schedulers/taskhubs` sub-resource for each Task Hub added in the app model.
* Role assignments granting the `Durable Task Data Contributor` role to applications that reference the Scheduler.

No additional configuration is needed. The connection string is automatically resolved from provisioning outputs using `DefaultAzure` authentication.

#### Use an existing Scheduler at publish time

To reference an existing Scheduler during deployment (instead of provisioning a new one), use `PublishAsExisting`:

```csharp
var existingName = builder.AddParameter("existingSchedulerName");
var scheduler = builder.AddDurableTaskScheduler("scheduler")
    .PublishAsExisting(existingName, resourceGroupParameter: default);

var taskHub = scheduler.AddTaskHub("taskhub");
```

#### Customize Scheduler infrastructure

You can modify the generated Bicep infrastructure using `ConfigureInfrastructure`. For example, to add additional provisioning outputs:

```csharp
var scheduler = builder.AddDurableTaskScheduler("scheduler")
    .ConfigureInfrastructure(infra =>
    {
        // Add a custom output to the generated Bicep
        infra.Add(new ProvisioningOutput("customOutput", typeof(string))
        {
            Value = "my-custom-value"
        });
    });
```

#### Role assignments

By default, applications that reference a Scheduler or Task Hub resource are assigned the **Durable Task Data Contributor** role, which provides full access to durable task data operations. The role is scoped to whichever DTS resource is referenced (the scheduler or a specific task hub).

To customize the role assigned to a referencing application, use `WithRoleAssignments`:

```csharp
var scheduler = builder.AddDurableTaskScheduler("scheduler");
var hub = scheduler.AddTaskHub("hub");

// Assign a narrower role scoped to the task hub
builder.AddAzureFunctionsProject<Projects.Company_FunctionApp>("worker")
    .WithRoleAssignments(hub, DurableTaskSchedulerBuiltInRole.DurableTaskWorker)
    .WithReference(hub);
```

The following built-in roles are available via `DurableTaskSchedulerBuiltInRole`:

| Role | Description |
|------|-------------|
| Durable Task Data Contributor | Full access to durable task data operations (default) |
| Durable Task Data Reader | Read-only access to durable task data |
| Durable Task Worker | Access to execute durable task orchestrations and activities |

## Additional documentation

* https://aspire.dev/integrations/gallery/
* https://aspire.dev/integrations/cloud/azure/azure-functions/azure-functions-host/
* https://learn.microsoft.com/azure/azure-functions
* https://learn.microsoft.com/azure/azure-functions/functions-reference-node
* https://learn.microsoft.com/azure/azure-functions/functions-how-to-custom-container
* https://learn.microsoft.com/azure/azure-functions/durable/durable-task-scheduler/durable-task-scheduler

## Feedback & contributing

https://github.com/microsoft/aspire
