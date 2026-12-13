# Slices

Slices select named subsets of an application's resources for a local run or a
scoped deployment. For local runs, they work with containers, executables, .NET
projects, and resources that honor `WithExplicitStart`. Run selection controls
automatic startup; it does not pull required dependencies into the slice.

The public slice APIs are experimental and may change or be removed.
Suppress `ASPIRESLICES001` to opt in when calling them from C#.

```csharp
#pragma warning disable ASPIRESLICES001

var catalogSlice = builder.AddSlice("catalog")
    .WithDisplayName("Catalog")
    .WithDescription("Catalog API and database.");
var basketSlice = builder.AddSlice("basket");

var database = builder.AddPostgres("database").WithSlices(catalogSlice);
var cache = builder.AddRedis("cache").WithSlices(basketSlice);
var catalog = builder.AddDotnetProject("catalog", "../Catalog/Catalog.csproj")
    .WithSlices(catalogSlice)
    .WithReference(database)
    .WaitFor(database);
```

Declare slices in the AppHost. `AddSlice` returns a handle you can reuse on multiple
resources, and can declare a slice that has no members yet. `WithSlices` adds
membership without replacing existing memberships. Slice names are case-insensitive
and can't contain whitespace, `,`, or `;`.
TypeScript, Python, Go, Java, and Rust AppHosts can also declare slices, set their
display name and description, attach handles to resources, and call
`excludeFromSlices` using their generated bindings. A slice handle exposes its
read-only name. In Rust, pass `slice.clone()` in the vector to `with_slices` if
you need to reuse the handle on another resource.

Configuration selects slices; it doesn't define them. For example, put this
default in the AppHost's `appsettings.json`:

```json
{
  "Aspire": {
    "Slice": "catalog"
  }
}
```

To select more than one slice by default, put the names in one string separated by
spaces or commas (`"catalog basket"` or `"catalog,basket"`). Arrays aren't supported: a value
such as `"Slice": ["catalog", "basket"]` or an indexed key such as `Aspire__Slice__0`
fails before resources start. Configuration overrides one key at a time, so an
override such as `Aspire__Slice=""` couldn't clear entries an array defines.
An empty string selects nothing, so a launch profile or environment variable can
clear an `appsettings.json` default with `Aspire__Slice=""`.
The selection is the combined membership of every named slice. A selection that
names an undeclared slice fails before resources start, rather than running the
full application.
Configuration defaults such as `Aspire:Slice` in `appsettings.json` require a
version of Aspire.Hosting that supports slices. Older versions ignore these defaults
and start everything. Use `--slice` to have the CLI check for slice support before
launch.

## Selecting slices

Use `--slice` with `aspire run` or `aspire start`. Named slices work with C# and
polyglot AppHosts, including detached runs and AppHost watch mode.

The CLI checks the built Hosting assembly for slice support before launching an
AppHost with a CLI or environment selector. If the artifact doesn't declare support,
update the AppHost SDK or bundle. A version number alone doesn't enable slices.
For .NET AppHosts, use the default SDK run command and, if you use a launch
profile, choose a `Project` profile. Executable profiles and custom run commands
are rejected when a slice is selected. The CLI doesn't check the VS Code
debugger's own `debuggers.apphost.launchProfile` setting.

```powershell
aspire start --apphost playground\TestShop\TestShop.AppHost\TestShop.AppHost.csproj --slice catalog --isolated
aspire run --apphost .\apphost.mts --slice basket
aspire run --slice catalog basket -- --my-apphost-arg
```

`--slice` accepts several names, separated by spaces or commas or by repeating the
option. Put AppHost arguments after `--` so they aren't read as slice names.

`--slice` takes precedence over `Aspire:Slice` defaults from any configuration
source, including launch profiles and AppHost arguments. The launcher passes the
explicit selection in `ASPIRE_SLICE_SELECTION`, which the AppHost reads directly
from its process environment. Use `Aspire:Slice` to set a default:

```powershell
$env:Aspire__Slice = "catalog"
aspire start --apphost playground\TestShop\TestShop.AppHost\TestShop.AppHost.csproj --isolated
```

For IDE run/debug, put `"Aspire__Slice": "catalog"` in the AppHost launch profile's
`environmentVariables`. TestShop includes `https_catalog`, `https_basket`,
`https_frontend`, and `https_order_worker` profiles. The CLI option is also
preserved when an Aspire terminal delegates run/debug to VS Code.

Omit the selection to preserve the existing full-application run.

## Deploy a slice

Use the same slice definitions to deploy a subset of your AppHost to Azure Container
Apps or Azure App Service, or to deploy plain Azure Bicep resources:

```shell
aspire deploy --slice catalog
```

Only the selected apps deploy. Infrastructure outside the slices is reused only
when its checksum matches saved deployment state. If it changed, was never deployed,
or the resource group, subscription, or location differs, run a full `aspire deploy`.
Raw `AddBicepTemplate` dependencies containing modules also require a full deploy:
the checksum does not cover their module files. This is not a live Azure drift check.

Select several slices with spaces, commas, or a repeated `--slice`. The deployment
covers their union and prompts only for parameters used by those resources and their
dependencies. The `Aspire:Slice` run default does not scope a deployment. An older
AppHost fails rather than silently deploying the full application.

Azure Container Apps and App Service support scoped deployment. Docker Compose and
Kubernetes do not. `--slice` cannot be combined with `aspire publish`, `aspire destroy`,
`--clear-cache`, or `--list-steps`.

The initial AppHost build still follows MSBuild `ProjectReference` entries.
Container Apps prepares every app's configuration for cross-app references,
but builds and deploys only the selected apps.

## Startup behavior

Members of a selected slice remain eligible for automatic startup unless they are already
marked for explicit start. Resources excluded from slice selection keep their
existing startup configuration. Other resources stay in the model and are marked
for explicit start, including resources in other slices and resources with no slice
membership. Slice membership does not override an existing `WithExplicitStart`.
Integrations that initialize independently and do not honor `WithExplicitStart`,
such as cloud provisioning, can still run when their resources are outside the
selected slice. Projects can still build and named container volumes can still
be created at startup for resources outside the selected slice. Discovery reports the
selection decision, not whether an integration actually initialized.

### Membership, inheritance, and overrides

Structural children (`IResourceWithParent`) and children linked with `WithParentRelationship`
inherit their parents' slice memberships, including through multiple levels. A child's own
slices add to that membership. References, waits, and connection-string redirects don't
provide membership. Use `WithSlices` for resources shared by multiple slices.

For example, `catalogdb` inherits both slices from its PostgreSQL server, while
`operationsdb` also belongs to `operations`:

```csharp
var catalog = builder.AddSlice("catalog");
var frontend = builder.AddSlice("frontend");
var operations = builder.AddSlice("operations");
var postgres = builder.AddPostgres("postgres").WithSlices(catalog, frontend);
var catalogDb = postgres.AddDatabase("catalogdb");
var operationsDb = postgres.AddDatabase("operationsdb").WithSlices(operations);
```

This does not select `postgres` when only `operations` is selected. A selected
resource that requires `operationsdb` waits for `postgres` to start.

Membership can describe more than one useful run without making a resource automatic:

```csharp
var basket = builder.AddSlice("basket");
var orders = builder.AddSlice("orders");
var frontend = builder.AddSlice("frontend");
var catalog = builder.AddSlice("catalog");

var messaging = builder.AddRabbitMQ("messaging")
    .WithSlices(basket, orders, frontend);

var diagnostics = builder.AddExecutable("diagnostics", "dotnet", ".")
    .WithSlices(catalog, frontend)
    .WithExplicitStart();
```

`messaging` is eligible in any of its three slices. `diagnostics` remains user-started
in both slices. Selecting either slice does not start it or its dependencies.

A resource in **Waiting** shows which resources it's waiting for. If one is outside
the selected slices or marked with `WithExplicitStart`, start it with
`aspire resource <name> start`. The waiting resource resumes once its waits are
satisfied. If a dependency is also waiting, check what that resource is waiting for.

Only authored waits count: `WaitFor`, `WaitForStart`, and `WaitForCompletion`.
`WithReference` wires configuration but doesn't hold a resource in **Waiting**. If
an automatically started resource only references a local dependency outside the
slice, Aspire warns at startup but starts the resource normally.

Parameters, connection-string resources, external services, and standalone resources
without a lifetime are not local execution dependencies. Cloud resources initialized
independently of local processes are not local execution dependencies either, but an
Azure resource running as a local emulator is. A wait on a passive child can
require its local lifetime owner; select the owner, not the child, for automatic
startup. A `WaitForCompletion` on a resource without a lifetime is ignored. `WaitFor`
and `WaitForStart` can still add a separate wait for its parent.

Add required dependencies to the slice if you want them to start automatically, and
use `WaitFor` when a dependent must not start before its dependency is ready.

After startup, manual Start and Restart use the ordinary resource lifecycle. They
do not enforce the slice or automatically start dependencies. Start those
dependencies yourself if the resource needs them. Starting the waiting resource
itself forces it past its dependency waits; it doesn't start the dependencies or
bypass unresolved parameters.

A Start command doesn't return while its resource is **Waiting**. For example,
with only `catalog` selected:

```bash
# Blocks: frontend waits for basketservice, which isn't in the slice
aspire resource frontend start

# From another terminal, either start the dependency...
aspire resource basketservice start
# ...or start frontend again to skip its waits
aspire resource frontend start
```

Either one lets the first command finish.

### Startup summary

For a valid selection, the AppHost logs the finalized startup plan before resources
start. It groups visible local execution resources by whether they start automatically,
aren't in a selected slice, or need an explicit start. Empty groups are left out.

For example, with three executable resources:

```text
Slice 'frontend': starts automatically: frontend; not in slice: backend, manual; explicit start: manual.
```

The summary reports decisions, not dependency activation. A required dependency that
is missing from the slice stays excluded; the selected resource waits for it.

Resources marked with `ExcludeFromSlices()` keep their existing startup
configuration regardless of slice membership. Use it for shared support resources
that every slice needs:

```csharp
builder.AddContainer("otel-collector", "otel/opentelemetry-collector").ExcludeFromSlices();
```

It does not remove an existing `WithExplicitStart` setting. Child resources inherit
it the same way they inherit slice membership, so a JavaScript app's installer
starts with its exempt app. Aspire also applies it
to the internal .NET build resources, the framework dashboard, and
per-replica terminal support hosts. Terminal hosts remain
available even for unselected workloads, so those workloads can still be started
manually later without starting hidden dependencies separately. Other hidden
resources do not automatically opt out.

The selection lasts for the AppHost session. Watching, rebuilding, or restarting a
resource retains the selection. Restarting the AppHost process recomputes it;
in-process hot reload does not rerun startup. Editing the configuration does not
dynamically switch slices in an already running AppHost.

### Project builds

When slices are selected, .NET projects outside the selected slices normally
build the first time you start them. Persistent resources and projects that share
a startup build can still build at startup. The Dashboard shows when each
coordinated project builds. If a build is deferred, the AppHost logs the plan:

```text
Project builds: at startup: frontend; on first start: backend.
```

MSBuild `ProjectReference` dependencies can still build as part of the AppHost
build or a selected project's build. That doesn't start their resources.

## Inspecting slices in the Dashboard

The Resources banner shows the selected slices and, if only one is selected, its
description. Resources outside the selection still appear in the table and graph.
If a resource didn't start because it wasn't selected, its state details say
**Not in slice**. The graph outlines slice groups, and hovering over or focusing
a slice in a resource's **Status** card shows its members.

When a resource is waiting, its **Status** card lists the dependencies under
**Waiting for**. Select a dependency to open it. Dependencies outside the
selection are marked **Not in slice**; other dependencies that haven't started
are marked **Needs explicit start**. Use the dependency's normal **Start** command.

## TestShop

TestShop uses its PostgreSQL resources to show the difference between structural
inheritance and UI relationships. The `postgres` server declares `catalog` and
`frontend`; its structural `catalogdb` child has no direct declaration and inherits
both. pgAdmin has a management relationship to PostgreSQL rather than a structural
parent, so it declares only `catalog` directly.

The `catalog` slice contains PostgreSQL, pgAdmin, catalog initialization, and the
replicated catalog service. Redis, messaging, basket, orders, frontend, and the
gateway are marked for explicit start.

The `basket` slice contains Redis and its admin resources, messaging, and the basket
service. The `frontend` slice includes the frontend and gateway, both services,
and their database/cache/messaging dependencies, but not the order processor.
The `orders` slice contains messaging and the order processor.

`messaging` demonstrates direct membership in `basket`, `orders`, and `frontend`.
`activity-generator` declares `frontend` membership but also uses
`WithExplicitStart`, so it remains user-started. Redis Commander and Redis Insight
also declare `basket` directly; their management relationships do not inherit the
Redis server's `frontend` membership.

To start `basketservice` after a catalog-only run, manually start its dependencies
(`basketcache` and `messaging`) as well. Start does not automatically start them:

```bash
aspire run --apphost playground/TestShop/TestShop.AppHost/TestShop.AppHost.csproj --slice catalog
# In another terminal:
aspire resource basketcache start --apphost playground/TestShop/TestShop.AppHost/TestShop.AppHost.csproj
aspire resource messaging start --apphost playground/TestShop/TestShop.AppHost/TestShop.AppHost.csproj
aspire resource basketservice start --apphost playground/TestShop/TestShop.AppHost/TestShop.AppHost.csproj
```

Stop and clear `Aspire:Slice` (or choose the ordinary `https` launch profile)
for a full run.
