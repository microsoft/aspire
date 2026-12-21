# Azure Container Registry hosting integration

Use this integration to model, configure, and orchestrate an Azure Container Registry for container images in an Aspire solution.

## Getting started

### Prerequisites

- An Aspire AppHost and a running container runtime, such as Docker, for building and pushing container images.
- For deployment, an Azure subscription with permission to create resources and assign roles, and the Azure CLI authenticated with `az login`.

### Add the integration

From your AppHost directory, add the `Aspire.Hosting.Azure.ContainerRegistry` integration with the Aspire CLI:

```bash
aspire add Aspire.Hosting.Azure.ContainerRegistry
```

The example also uses the Azure Container Apps deployment target:

```bash
aspire add Aspire.Hosting.Azure.AppContainers
```

## Usage example

Then, in the AppHost, add a registry and attach it to an Azure Container Apps environment.
The example uses the core `AddDockerfile` API and assumes a `worker` subdirectory of the AppHost directory contains a Dockerfile for a background application.

**C#**

```csharp
using Aspire.Hosting;

var builder = DistributedApplication.CreateBuilder(args);

var registry = builder.AddAzureContainerRegistry("registry");

builder.AddAzureContainerAppEnvironment("env")
    .WithAzureContainerRegistry(registry);

builder.AddDockerfile("worker", "worker");

builder.Build().Run();
```

**TypeScript**

```typescript
import { createBuilder } from './.aspire/modules/aspire.mjs';

const builder = await createBuilder();

const registry = await builder.addAzureContainerRegistry("registry");
const environment = await builder.addAzureContainerAppEnvironment("env");
await environment.withAzureContainerRegistry(registry);

await builder.addDockerfile("worker", "worker");

await builder.build().run();
```

`WithAzureContainerRegistry` selects the registry used by the environment's deployment pipeline and managed-identity image pulls; it is not a runtime connection reference.
Without an explicit registry, the Container Apps environment creates a default registry.

The registry is deployment infrastructure by default and is not provisioned during local runs unless a workload references it with `WithReference`. `aspire publish` generates its Bicep; `aspire deploy` provisions it and pushes the application's images as part of deployment.
See the [Container Apps deployment guide](https://aspire.dev/deployment/azure/container-apps/) for Azure settings, deployment, and cleanup.

### Reference the registry from a workload

Use `WithReference` when application code needs registry access. During local runs, a registry is provisioned only when a workload references it, enabling the standard Azure development-time provisioning and dashboard commands. This requires Azure authentication and permissions to create resources and assign roles. Registries that are only declared or used by a compute environment for deployment are not provisioned during local runs.

```csharp
var registry = builder.AddAzureContainerRegistry("registry");
builder.AddDockerfile("worker", "worker").WithReference(registry);
```

Azure Container Apps and App Service environments also expose their default registry through `GetAzureContainerRegistry()`. Reference that registry from a workload to provision it during local runs and grant the workload `AcrPull` during deployment.

The connection string is the registry's login server hostname, for example `myregistry.azurecr.io`, injected as `ConnectionStrings__registry`. Referencing workloads receive `AcrPull` by default in deployment; local runs assign it to the development principal. Use `WithRoleAssignments(registry, ContainerRegistryBuiltInRole.AcrPush)` on the workload when it needs push access instead.

Use `RunAsExisting` or `AsExisting` to resolve outputs and assign roles against an existing registry. Referencing a registry that uses `WithRunMode` fails at startup, because `WithRunMode` intentionally bypasses Azure provisioning and role assignments.

### Include the registry in local runs

Use `WithRunMode` to show an existing registry in the dashboard and reference it as the default container registry without Azure provisioning. Mark the resource as existing first, and provide its exact login server because the Azure `loginServer` output is unavailable without deployment.

```csharp
var registry = builder.AddAzureContainerRegistry("registry")
    .RunAsExisting("myregistry", "myresourcegroup")
    .WithRunMode("myregistry.azurecr.io");
```

`AsExisting` can be used instead when the registry should be treated as existing in both modes. `WithRunMode` adds only a reference resource; it neither starts a local registry container nor provisions or modifies Azure resources. It has no effect on publish/deploy behavior.

## Connection Properties

`WithReference` also injects the following properties using the resource name as the environment-variable prefix (for example `REGISTRY_HOST`).

| Property | Description |
|----------|-------------|
| `Host` | Registry login server hostname, such as `myregistry.azurecr.io`. |
| `Uri` | HTTPS endpoint, such as `https://myregistry.azurecr.io`. |

## Schedule image cleanup

`WithPurgeTask` schedules image cleanup, retaining the newest `keep` matching tags per repository
and removing other matching tags older than `ago`. Defaults are `keep: 3` and `ago: 0` (no age
protection); younger tags are retained, so more than `keep` can remain.

**C#**

```csharp
registry.WithPurgeTask("0 1 * * *",
    filter: "myapp:.*",
    ago: TimeSpan.FromDays(7),
    keep: 5);
```

**TypeScript**

```typescript
await registry.withPurgeTask("0 1 * * *", {
    filter: "myapp:.*",
    ago: 7 * 24 * 60 * 60 * 1000,
    keep: 5
});
```

**Warning:** Cleanup also deletes eligible untagged manifests in matching repositories, regardless
of age, which can break digest-based pulls and rollbacks. Locked artifacts and dependencies of
retained images remain protected. See
[ACR purge behavior](https://learn.microsoft.com/azure/container-registry/container-registry-auto-purge).

## Additional documentation

* https://aspire.dev/integrations/gallery/
* https://aspire.dev/integrations/cloud/azure/azure-container-registry/azure-container-registry-host/
* https://aspire.dev/app-host/container-registry/
* https://learn.microsoft.com/azure/container-registry/

## Feedback & contributing

https://github.com/microsoft/aspire
