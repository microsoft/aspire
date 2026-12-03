# Azure Kubernetes Service hosting integration

Use this integration to model, configure, and orchestrate an Azure Kubernetes Service (AKS) environment in an Aspire solution.

## Getting started

### Prerequisites

- An Azure subscription - [create one for free](https://azure.microsoft.com/free/)
- [Helm](https://helm.sh/docs/intro/install/) **v4.0.0 or later** on your `PATH`.

Aspire shells out to `helm upgrade --install` to deploy the generated chart and any `AddHelmChart(...)` releases, and validates the Helm version up front so missing or older installs produce a clear actionable error instead of cryptic flag failures.

### Add the integration

From your AppHost directory, add the `Aspire.Hosting.Azure.Kubernetes` integration with the Aspire CLI:

```bash
aspire add Aspire.Hosting.Azure.Kubernetes
aspire add Aspire.Hosting.Dotnet
```

## Usage example

In the AppHost, add an AKS environment and deploy services to it:

**C#**

```csharp
var aks = builder.AddAzureKubernetesEnvironment("aks");

var myService = builder.AddDotnetProject("myservice", "../MyService/MyService.csproj")
    .WithComputeEnvironment(aks);
```

**TypeScript**

```typescript
const aks = await builder.addAzureKubernetesEnvironment("aks");

const myService = await builder.addNodeApp("myService", "../my-service", "server.js")
    .withComputeEnvironment(aks);
```

### Existing clusters

Use the shared Azure existing-resource APIs to deploy to a pre-provisioned AKS cluster:

```csharp
var clusterName = builder.AddParameter("cluster-name");
var resourceGroup = builder.AddParameter("cluster-resource-group");
var subscription = builder.AddParameter("cluster-subscription");

var aks = builder.AddAzureKubernetesEnvironment("aks")
    .AsExistingInResourceGroup(clusterName, resourceGroup, subscription);
```

Use `AsExisting(clusterName, null)` when the cluster is in the application's Azure resource group. `PublishAsExisting` applies only when publishing/deploying.

An explicit existing-cluster resource group and subscription select the cluster independently of `Resource.Scope`, which controls the module deploying supporting infrastructure. A resource-group-only cluster reference inherits the module's subscription; an unscoped reference inherits its resource group too. Credential retrieval uses the cluster resource ID returned by provisioning.

Aspire references the cluster without changing its node pools, networking, or add-ons, and does not assign workloads to an automatically created `workload` node pool. Cluster-creation settings do not reconfigure an existing cluster. Explicit node-pool affinity must name a pool that already exists. The cluster must have a kubelet managed identity for registry access; workloads using Azure workload identity also require OIDC and workload identity to be enabled beforehand. Any ingress add-ons used by the application must already be installed and configured.

Existing private clusters can have their public DNS name disabled. The cluster FQDN output falls back to the private DNS name, or an empty string if neither name is available. Deploying to a private cluster still requires network connectivity and DNS resolution from the deployment host.

Aspire still provisions the default container registry, grants the cluster's kubelet identity `AcrPull` access, and creates workload identity federated credentials when needed. The deploying identity needs permission to create these supporting resources and role assignments, retrieve AKS credentials, and deploy Kubernetes workloads. `aspire destroy` removes the application's workloads and deletes the application's Azure resource group. Keep the existing cluster in a separate resource group if it must survive `aspire destroy`.

### Node pool configuration

Use callbacks to configure system and user node pools. Both receive an `AksNodePoolConfig` with a VM size of `Standard_D2s_v5` and an autoscaling range of 1-3 nodes. User pools can scale to zero; system pools require at least one node.

**C#**

```csharp
var aks = builder.AddAzureKubernetesEnvironment("aks")
    .WithSystemNodePool(pool =>
    {
        pool.VmSize = "Standard_D2as_v5";
        pool.OsSku = "AzureLinux";
    });

var workers = aks.AddNodePool("workers", pool =>
{
    pool.MinCount = 0;
    pool.MaxCount = 5;
    pool.OsSku = "AzureLinux";
});
```

**TypeScript**

```typescript
const aks = await builder.addAzureKubernetesEnvironment("aks");
await aks.withSystemNodePool(async pool => {
    pool.vmSize = "Standard_D2as_v5";
    pool.osSku = "AzureLinux";
});

const workers = await aks.addNodePool("workers", async pool => {
    pool.minCount = 0;
    pool.maxCount = 5;
    pool.osSku = "AzureLinux";
});
```

`OsSku` / `osSku` is optional. Leaving it unset omits `osSKU` from the generated Bicep and preserves the AKS default, including for automatically created pools. Values such as `AzureLinux` and `Ubuntu` select the OS SKU, not a specific OS image version; Azure validates availability and compatibility. These APIs configure Linux node pools.

Each `WithSystemNodePool` call replaces the previous system-pool configuration, including its OS SKU. The selected value is part of the app model and is retained when deployment regenerates Bicep. Changing the OS SKU of an existing pool can reimage nodes and disrupt workloads; follow the [AKS OS SKU migration guidance](https://learn.microsoft.com/azure/aks/upgrade-os-version).

The C# callback receives the configuration stored in the app model, not a copy. Extensions can compose further changes through the retained configuration or `workers.Resource.Config` until infrastructure generation. The final values are validated and applied to the generated Bicep at that point; later mutations do not change files already generated.

Existing parameter-based C# calls remain supported. TypeScript calls using scalar options must migrate to callbacks: replace `await aks.withSystemNodePool({ vmSize: "Standard_D2as_v5" })` with the callback above, and replace `await aks.addNodePool("workers", { minCount: 0 })` with `await aks.addNodePool("workers", async pool => { pool.minCount = 0; })`. Polyglot callbacks receive local data whose property changes are written back when the callback returns. Assign properties directly, without remote setters or per-property `await`.

### Existing container registries

Use an existing Azure Container Registry, including one in another resource group:

**C#**

```csharp
var registry = builder.AddAzureContainerRegistry("registry")
    .PublishAsExisting("myregistry", "registry-resource-group");

var aks = builder.AddAzureKubernetesEnvironment("aks")
    .WithContainerRegistry(registry);
```

**TypeScript**

```typescript
const registry = await builder.addAzureContainerRegistry("registry");
await registry.publishAsExisting("myregistry", { resourceGroup: "registry-resource-group" });

const aks = await builder.addAzureKubernetesEnvironment("aks");
await aks.withContainerRegistry(registry);
```

Aspire grants the AKS kubelet identity `AcrPull` at the registry's scope, independently of the cluster's resource group or subscription. This applies to both new and existing clusters and registries. For an existing cluster, Aspire reads its kubelet identity and deploys the grant in a separate module without creating a replacement identity. The deployment identity must have permission to create role assignments at the registry's scope, as well as push images to the registry.

`aspire destroy` preserves the existing registry only when it is outside the application's resource group. It deletes the entire application resource group, including any existing resources in that group, even those configured with `PublishAsExisting`. A registry in that group and its images are deleted.

`AcrPull` permits pulling images from every repository in the registry, including unrelated images in a shared registry. This is the same permission used for an automatically created registry. Workloads can potentially obtain kubelet identity tokens through the node's Instance Metadata Service (IMDS); enabling Workload Identity alone does not prevent this. Enforce workload isolation and review the [AKS IMDS restriction guidance](https://learn.microsoft.com/azure/aks/imds-restriction), including its preview status and host-network and privileged-workload limitations.

`aspire destroy` does not remove role assignments on a registry outside the application's resource group. Remove the kubelet's role assignment separately when it is no longer needed. Deleting its managed identity does not delete these external assignments.

### Cluster identities and permissions

For newly provisioned clusters, Aspire provisions separate user-assigned managed identities for the control plane and kubelets. Both inherit the cluster's resource-group and subscription scope, including scopes set through provisioning customization. Neither is a workload identity:

| Identity | Permissions |
| --- | --- |
| Kubelet | `AcrPull` on the selected registry. |
| Control plane | `Managed Identity Operator` on the kubelet identity, and `Network Contributor` on virtual networks selected through environment or node-pool `WithSubnet` calls. |

These role assignments are provisioned before the cluster. AKS grants the control-plane identity its normal infrastructure permissions in the AKS-managed node resource group; Aspire does not grant Contributor on the application resource group or subscription. If provisioning customization references other external resources, such as route tables, network security groups, or private DNS zones, configure the corresponding control-plane permissions separately. See [AKS managed identity role assignments](https://learn.microsoft.com/azure/aks/managed-identity-overview#control-plane-managed-identity-role-assignments).

The registry must use RBAC Registry Permissions mode for `AcrPull` to authorize image pulls. Registries using RBAC Registry + ABAC Repository Permissions mode require different roles and are not configured automatically by this integration.

#### Updating existing clusters

Clusters deployed with earlier versions used a system-assigned control-plane identity and an AKS-created kubelet identity. Redeploying with this version changes both identities. Changing the kubelet identity can trigger node-pool upgrades, which drain and reimage nodes and can disrupt workloads. Schedule the migration accordingly and follow the [pre-created kubelet identity guidance](https://learn.microsoft.com/azure/aks/pre-created-kubelet-managed-identity).

Custom role assignments on the old identities are not transferred automatically. Grant any additional permissions to the new identities before migration, and retain the old permissions until the control plane has switched identities and node pools have finished updating. The control plane can continue using its previous identity for several hours while cached tokens expire. Remove obsolete external assignments afterward.

### Cluster tier

AKS clusters use the **Standard** control-plane tier by default, providing an uptime SLA for production workloads. Standard includes a cluster-management charge in addition to the underlying Azure resource costs. See [AKS pricing tiers](https://learn.microsoft.com/azure/aks/free-standard-pricing-tiers) for current details.

Applying updated infrastructure to an existing Aspire-managed cluster changes its tier to Standard unless explicitly overridden. Upgrading the integration package alone does not change a deployed cluster.

To use the Free tier for development or testing, customize the infrastructure in a C# AppHost:

```csharp
using Azure.Provisioning.ContainerService;

var aks = builder.AddAzureKubernetesEnvironment("aks")
    .ConfigureInfrastructure(infrastructure =>
    {
        var cluster = infrastructure.GetProvisionableResources()
            .OfType<ContainerServiceManagedCluster>()
            .Single();

        cluster.Sku.Tier = ManagedClusterSkuTier.Free;
    });
```

The control-plane tier does not change node VM sizes or provide an application availability guarantee.

### Persistent volumes

Add a persistent volume to the AKS environment and mount it into a workload:

**C#**

```csharp
var data = aks.AddPersistentVolume("data")
    .WithCapacity("20Gi");

myService.WithPersistentVolume(data, "/data", env: "DATA_PATH");
```

**TypeScript**

```typescript
const data = await aks.addPersistentVolume("data");
await data.withCapacity("20Gi");

await myService.withKubernetesPersistentVolumeMount(data, "/data", { env: "DATA_PATH" });
```

When a project or executable runs locally, `DATA_PATH` points to a persistent directory in the AppHost's Aspire store. That store is normally under the AppHost intermediate-output directory, so cleaning build outputs can remove the local data. Local containers use a worktree-scoped container volume instead when the mount names an environment variable, and one persistent-volume resource cannot be shared between local containers and local projects or executables.

In AKS, `DATA_PATH` contains `/data`, the mounted volume path. When no storage class is specified, the generated claim uses the cluster's default storage class. A standard AKS cluster dynamically provisions an Azure managed disk. To request Premium SSD storage explicitly, call `WithStorageClass("managed-csi-premium")` in C# or `withStorageClass("managed-csi-premium")` in TypeScript.

#### Azure file shares

Use a statically provisioned Azure file share for shared, persistent storage. This
creates one managed identity per persistent volume and federates each consuming
workload's Kubernetes service account to it. It does not create a Kubernetes Secret,
grant storage access to the kubelet identity, or use a storage account key.

**C#**

```csharp
var files = builder.AddAzureStorage("storage").AddFiles("files");
var share = files.AddFileShare("media-share", "media");

var media = aks.AddPersistentVolume("media-volume")
    .WithAzureFileShare(share)
    .WithCapacity("100Gi");

myService.WithPersistentVolume(media, "/srv/media");
```

**TypeScript**

```typescript
const storage = await builder.addAzureStorage("storage");
const files = await storage.addFiles("files");
const share = await files.addFileShare("media-share", { fileShareName: "media" });

const media = await aks.addPersistentVolume("media-volume");
await media.withAzureFileShare(share);
await media.withCapacity("100Gi");

await myService.withKubernetesPersistentVolumeMount(media, "/srv/media");
```

Workload identity mounts require Azure Files CSI driver version 1.35.0 or later on
Linux nodes. Aspire grants the volume identity a data-plane-only role at storage-account
scope; the role has no Azure Resource Manager control-plane permissions but applies to every
file share in that account. Use separate storage accounts when volumes require independent
data-access boundaries. Storage accounts created by Aspire enable SMB OAuth and disable shared
key authentication. Existing storage accounts and file shares are not modified and must already
meet those authentication requirements.

Kubernetes does not allow the backing source of a deployed persistent volume to be changed in
place. To move a workload to another file share, create a persistent-volume resource with a
different name, migrate the data, and update the workload to use the new volume.

Azure infrastructure deployments are incremental. Removing a persistent volume or one of its
workload bindings does not remove previously provisioned managed identities, role assignments,
or federated credentials. Remove those resources explicitly, or run `aspire destroy` when the
application owns the deployment resource group.

## Additional documentation

* https://aspire.dev/integrations/gallery/
* https://aspire.dev/integrations/cloud/azure/aks/
* https://learn.microsoft.com/azure/aks/

## Feedback & contributing

https://github.com/microsoft/aspire
