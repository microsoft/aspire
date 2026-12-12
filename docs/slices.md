# Slices

Slices select a named subset of an application's resources for a local run or a
scoped deployment. For local runs, they work with containers, executables, .NET
projects, and resources that honor `WithExplicitStart`. Run selection controls
automatic startup; it does not pull required dependencies into the slice.

The public slice APIs are experimental and may change or be removed.
Suppress `ASPIRESLICES001` to opt in when calling them from C#.

```csharp
#pragma warning disable ASPIRESLICES001

var catalogSlice = builder.AddSlice("catalog")
    .WithDisplayName("Catalog")
    .WithDescription("Catalog API and database.")
    .WithTags("backend");
var basketSlice = builder.AddSlice("basket").WithTags("backend");

var database = builder.AddPostgres("database").WithSlices(catalogSlice);
var cache = builder.AddRedis("cache").WithSlices(basketSlice);
var catalog = builder.AddDotnetProject("catalog", "../Catalog/Catalog.csproj")
    .WithSlices(catalogSlice)
    .WithReference(database)
    .WaitFor(database);
```

Declare slices in the AppHost. `AddSlice` returns a handle you can reuse on multiple
resources, and can declare a slice that has no members yet. `WithSlices` adds
membership without replacing existing memberships. Names and tags are case-insensitive.
TypeScript, Python, Go, Java, and Rust AppHosts can also declare slices, set their
metadata, and attach handles to resources using their generated bindings.
In Rust, pass `slice.clone()` in the vector to `with_slices` if you need to reuse
the handle on another resource.

Configuration selects a slice; it doesn't define one. For example, put this
default in the AppHost's `appsettings.json`:

```json
{
  "Aspire": {
    "Slice": "catalog"
  }
}
```

Use a single name or tag, not a list. A selection that doesn't match a declared
slice or tag fails before resources start, rather than running the full application.
Configuration defaults such as `Aspire:Slice` in `appsettings.json` require a
version of Aspire.Hosting that supports slices. Older versions ignore these defaults
and start everything. Use `--slice` or `--slice-tag` to have the CLI check for slice
support before launch.

## Selecting a slice

Use `--slice` with `aspire run` or `aspire start`. Named slices work with C# and
polyglot AppHosts, including detached runs and AppHost watch mode.

The CLI checks the built Hosting assembly for slice support before launching an
AppHost with a CLI or environment selector. If the artifact doesn't declare support,
update the AppHost SDK or bundle. A version number alone doesn't enable slices.
For .NET AppHosts, use a `Project` launch profile and the default SDK run command so
the CLI can verify what it will run. For these runs, the CLI launches the AppHost
itself rather than letting an editor extension choose a different target. To debug
the AppHost, attach to the running process.

```powershell
aspire start --apphost playground\TestShop\TestShop.AppHost\TestShop.AppHost.csproj --slice catalog --isolated
aspire run --apphost .\apphost.mts --slice basket
```

`aspire run --slice-tag backend` selects the combined membership of all slices
with that tag. Use one selector, not both.

An explicit CLI selector takes precedence over `Aspire:Slice` and `Aspire:SliceTag`
defaults from environment variables, JSON, and launch profiles. Without a CLI
selector, standard AppHost configuration still applies:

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
aspire deploy --slice-tag backend
```

Only an explicit `--slice` or `--slice-tag` scopes a deployment. The `Aspire:Slice`
and `Aspire:SliceTag` run defaults do not apply. App settings, user secrets, and
environment variables cannot select a deployment slice or grant permission to
change its dependencies. If the AppHost does not support scoped deployment, the
CLI stops rather than deploying the full application. For .NET AppHosts, a
scoped deploy launches the verified AppHost assembly directly instead of using
MSBuild `RunCommand` or `RunArguments` overrides. The CLI owns this launch even
when you run the command from VS Code.

A scoped deployment runs the pipeline steps for the selected resources and the
steps they depend on. It prompts only for parameters used by those resources
and their dependencies, or for parameters explicitly included in the slice.

The initial .NET AppHost build still follows MSBuild `ProjectReference` entries,
including references to projects outside the slice. A compile error in one of
those projects can stop deployment before the scoped pipeline starts.

Scoped deployment checks the current Bicep inputs against saved
deployment state before reusing infrastructure outside the slice. This is not a
live Azure drift check. If infrastructure needs changes, or the Azure
environment has not been deployed yet, run a full `aspire deploy` or opt in to
infrastructure changes:

```shell
aspire deploy --slice catalog --allow-dependency-changes
```

That flag never redeploys an app outside the slice. If your slice references
another app, the other app is assumed to be deployed already. If the pipeline
requires deploying it, add it to the slice or run a full deployment.
Changes to shared infrastructure can still affect apps that use it.

Standard Azure Container Apps environments include an embedded Aspire dashboard by
default. A scoped deploy can't create or update an environment with an
embedded dashboard, even with `--allow-dependency-changes`. Run a full
`aspire deploy` first to create or update the environment, then deploy the
slice. To create or update the environment from a scoped deploy instead, use
`WithDashboard(false)` and remove any other embedded compute from the
environment template. The same restriction applies to App Service environments
with an embedded dashboard. To change the Azure target when the configured
resource group, subscription, or location differs from the saved deployment,
run a full deployment.

Docker Compose and Kubernetes do not support scoped deployment. Slice selectors
cannot be used with `aspire publish`, `aspire destroy`, `--clear-cache`, or
`--list-steps`. A scoped deployment also rejects environment-owned pipeline
steps that the environment has not explicitly allowed for startup or deployment.

## Startup behavior

Selected members remain eligible for automatic startup unless they are already
marked for explicit start. Resources excluded from slice selection keep their
existing startup configuration. Other resources stay in the model and are marked
for explicit start, including resources in other slices and resources with no slice
membership. Slice membership does not override an existing `WithExplicitStart`.
Integrations that initialize independently and do not honor `WithExplicitStart`,
such as cloud provisioning, can still run when their resources are outside the
selected slice. Discovery reports the selection decision, not whether an
integration actually initialized.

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
in both slices. Its memberships are available to discovery tools, but selecting either
slice does not start it or its dependencies.

Aspire reports the local dependencies a starting resource is still waiting for,
including transitive dependencies. Only authored waits count:
`WaitFor`, `WaitForStart`, and `WaitForCompletion`. A reference such as `WithReference`
wires configuration but never holds a resource in **Waiting**. If an automatically
started resource only references a local dependency outside the slice, Aspire warns
at startup but starts the resource normally. Add the dependency to the slice or run
`aspire resource <name> start` before connecting. If a waited-for local
dependency would not start automatically, the dependent resource stays in **Waiting**.
Start the dependency manually and the dependent resumes automatically once its wait
is satisfied. Aspire records the dependency path through waits, connection-string
redirects, and passive-child lifetime owners. This includes dependencies marked with
`WithExplicitStart`, even if they belong to the slice. These paths explain the current
wait; they don't add startup conditions. A resource only waits for its own declared
dependencies, even if an intermediate resource was force-started.
Parameters, connection-string resources, external services, and standalone resources
without a lifetime are not local execution dependencies. Cloud resources initialized
independently of local processes are not local execution dependencies either, but an
Azure resource running as a local emulator is. A wait on a passive child can
require its local lifetime owner; select the owner, not the child, for automatic
startup. A `WaitForCompletion` on a resource without a lifetime is ignored. `WaitFor`
and `WaitForStart` can still add a separate wait for its parent.

For example, if `frontend` waits for `database` and its server is excluded, the
dependency path is:

```text
frontend --wait--> database --lifetime owner--> server
```

Add required dependencies to the slice if you want them to start automatically, and
use `WaitFor` when a dependent must not start before its dependency is ready.

After startup, manual Start and Restart use the ordinary resource lifecycle. They
do not enforce the slice or automatically start dependencies. Start those
dependencies yourself if the resource needs them. Starting the waiting resource
itself forces it past its dependency waits; it doesn't start the blockers or
bypass unresolved parameters.

### Startup summary

For a valid selection, the AppHost logs the finalized startup plan before resources
start. The summary separates visible local execution resources eligible for automatic
startup, excluded by the selected slice, or already configured for explicit start.
A second summary lists coordinated .NET builds planned initially and builds deferred
until a later cold Start.

For example, with three executable resources and no coordinated .NET builds:

```text
Slice 'frontend' (visible resources): eligible for automatic startup: frontend; excluded by slice: backend, manual; explicit start: manual.
Coordinated builds: initial: (none); eager for persistent resources: (none); shared with initial builds: (none); deferred: (none). AppHost project-reference builds may also run eagerly.
```

The summary reports decisions, not dependency activation. A required dependency that
is missing from the slice stays excluded; the selected resource waits for it.
Effective-persistent projects and compatible registrations that share one
physical project identity can appear in the initial build list even when one resource
is excluded. Legacy AppHost project references can also build eagerly outside the
coordinated plan.

Resources marked with `ExcludeFromSliceSelectionAnnotation` keep their
existing startup configuration regardless of slice membership. The annotation
does not remove an existing `WithExplicitStart` setting. It is currently applied
to the internal .NET coordinated build resources, the framework dashboard, and
per-replica terminal support hosts. Initial builds and the dashboard retain their
automatic startup; deferred builds start on demand. Terminal hosts remain
available even for unselected workloads, so those workloads can still be started
manually later without starting hidden dependencies separately. Other hidden
resources do not automatically opt out.

The selection lasts for the AppHost session. Watching, rebuilding, or restarting a
resource retains the selection. Restarting the AppHost process recomputes it;
in-process hot reload does not rerun startup. Editing the configuration does not
dynamically switch slices in an already running AppHost.

## Inspecting slices from the CLI

Start the AppHost with a slice, then inspect its startup plan from another terminal:

```bash
aspire run --slice catalog
```

```bash
aspire describe --slices
aspire describe --slices --format json
```

The table shows the selected slice, every known slice (including declared empty
slices), and each resource's effective memberships, inheritance source, startup
decision, and build type. Explicit startup and exclusion are independent: a
resource can require an explicit Start and also be outside the selected slice.
**Default startup** means the resource keeps its ordinary startup behavior, not
that a passive child resource starts a process of its own.

This is the finalized startup plan, not live resource state. Starting an excluded
resource later does not rewrite the plan. Use ordinary `aspire describe` to see
what is running now. Its **Blocked by** column appears when a resource is waiting
on a slice blocker. JSON output and the MCP resource list include the blocker
name, reason, and dependency path while the wait is pending. Inspection does not
evaluate callbacks, start resources, or trigger builds.

The inspection includes hidden helpers, so `--include-hidden` is unnecessary and
cannot be combined with `--slices`. A resource name, `--follow`, Mermaid
output, and `--include-disabled-commands` are also unsupported in this mode.
An older AppHost reports that slice inspection is unsupported rather than
falling back to the ordinary resource list.

## Inspecting slices in the Dashboard

The Dashboard Resources page shows the active slice and its description, if set.
Resources excluded at startup are hidden by default. Turn on **Show hidden
resources**, or open a direct link to an excluded resource, to see it marked
**Not in slice**. Slice filters work alongside resource tag filters and don't
change which resources started. The all-resources graph also hides excluded
resources until **Show hidden resources** is enabled. The graph draws separate
boundaries for slices and resource tags, with one node per resource. Tags on
a slice organize selection; they aren't applied to its resources.

Resource details show **Slices** (the resource's effective memberships)
in both Status and Properties, without repeating the AppHost's active slice.
Hover over or focus a slice to see its effective members, including
resources that inherit membership. Hidden members appear when **Show hidden resources**
is enabled. Details also show the inheritance source,
and explicit-start setting when relevant. For a resource excluded from initial
startup, **State details** explains **Not in active slice 'catalog'**.
If its build is deferred, the explanation adds **, deferred build**.
Hover over or focus the active slice's name in the explanation to see its members.
When a selected resource is waiting, the overview shows **Blocked by** with the
reason and dependency path. Use the blocker's **Start** action (for example,
**Start messaging**) to start just that resource. For a replicated blocker, Start
targets one replica at a time. If Start isn't available, **View** opens the
blocker's details. The dependent resumes when its wait is satisfied.

### Try it in TestShop

From the repository root, with a container runtime running:

```bash
app=playground/TestShop/TestShop.AppHost/TestShop.AppHost.csproj
aspire start --apphost "$app" --slice order-worker --isolated
aspire describe orderprocessor --apphost "$app"
```

In the Dashboard, `orderprocessor` waits for `messaging`, which isn't in
`order-worker`. Turn on **Show hidden resources** to see it, or open
`orderprocessor` and start `messaging` from **Blocked by**. To do the same from
the terminal:

```bash
aspire resource messaging start --apphost "$app"
aspire wait orderprocessor --status up --timeout 120 --apphost "$app"
aspire stop --apphost "$app"
```

## Project builds

When a slice is selected, the AppHost's .NET build coordinator initially builds
automatically starting coordinator-owned project roots and their MSBuild
`ProjectReference` dependencies. An unrelated, excluded coordinator-owned project
root is not built initially. Compatible registrations of the same physical project
share one coordinated build, including when that build is deferred until cold Start.
A shared project identity is built initially when any compatible registration needs
it initially, even if another registration is excluded from automatic startup.
A compile-time reference can still build a project whose resource is excluded from
runtime startup; building it does not start that resource.

For sliced runs, named container volumes are provisioned when a container that
uses them starts. An excluded container's volumes aren't created just because it
is present in the model. Shared volumes are provisioned once.

An ordinary Start of an excluded, never-built non-persistent .NET project builds
it before launch. A separate Rebuild is not required. Build-completion consumers,
such as EF migration commands, trigger or join the needed build without waiting
for the application to be ready. While a deferred build runs, the application
remains Starting; progress and compiler output belong to the build resource.
A resource waiting on a dependency remains Waiting until that dependency is ready.

Internal deferred build resources are hidden from default resource lists before
they start and after a successful build. They remain visible while building or
after a failure. The excluded application resources remain visible and startable.

### Finding failed-build logs

In the Dashboard, open **Console logs** and select the build resource,
`__dotnet-project-build` or a numbered variant, rather than the application.
Enable **Show hidden resources** if needed. The AppHost's build-failure message
names the exact resource to inspect.

From the AppHost directory, find that resource and read its output:

```bash
aspire describe --include-hidden
aspire logs <build-resource-name>
```

The full compiler output belongs to the build resource's console. The AppHost
console contains the failure summary and bounded MSBuild diagnostics; compiler
output is not copied into the application's console.

### Build ownership

Coordinator-owned output-writing builds are conservatively serialized. This includes
initial builds, deferred cold-Start builds, and Rebuild commands, so separate build
processes do not race while writing shared `bin` and `obj` directories.

There are eager cases that do not imply automatic runtime startup:

- Legacy AppHost `ProjectReference` projects build as part of the AppHost build.
- .NET resources with an effective persistent lifetime, including an inherited
  lifetime, build eagerly because DCP registration needs their build-produced run
  properties. They do not automatically start just because they were built.
- Compatible registrations that resolve to one physical project share its build.
  An initially required registration can therefore make that shared build eager for
  an excluded registration too.

Build ownership remains capability-based. An extension host that owns project builds
does not also use AppHost-owned coordinated builds. Without a selected slice, normal
full-run build behavior applies. Publishing is unchanged. Fully lazy persistent and
legacy builds are not included.

### Try selective builds and cold Start

In an AppHost with `Aspire.Hosting.Dotnet`, use two independent .NET projects and
no AppHost `ProjectReference` to either project. Replace the paths with your
projects. Run the commands from the AppHost directory.

```csharp
#pragma warning disable ASPIRESLICES001

var builder = DistributedApplication.CreateBuilder(args);
var alpha = builder.AddSlice("alpha");
var beta = builder.AddSlice("beta");
builder.AddDotnetProject("alpha", "../Alpha/Alpha.csproj").WithSlices(alpha);
builder.AddDotnetProject("beta", "../Beta/Beta.csproj").WithSlices(beta);
builder.Build().Run();
```

```bash
aspire run --slice alpha
```

With AppHost-owned builds, the initial coordinated build includes `alpha`, not
the unrelated `beta` root. Check the build output; previously existing artifacts
are not evidence that a project built in this run. Start `beta` from the dashboard,
or in another terminal:

```bash
aspire resource beta start
```

The cold Start builds `beta` before launching it. To try the failure path, introduce
a compile error in `Beta`, start it, fix the error, and select Start again. The
new attempt retries the build before launching.

### Compile references and runtime dependencies

If `Alpha.csproj` has a `ProjectReference` to `Shared.csproj`, MSBuild builds
`Shared` with `alpha`, even if a separate resource for `Shared` is outside the
selected slice. That compile-time reference does not start the resource or create
a runtime readiness wait.

For a runtime dependency, declare membership and readiness separately. In these
snippets, `Backend` is a web project with an `http` launch-profile endpoint.
Use either snippet in place of the resources in the earlier AppHost:

```csharp
var frontend = builder.AddSlice("frontend");
var backend = builder.AddDotnetProject("backend", "../Backend/Backend.csproj")
    .WithSlices(frontend);
builder.AddDotnetProject("frontend", "../Frontend/Frontend.csproj")
    .WithSlices(frontend)
    .WithReference(backend)
    .WaitFor(backend);
```

```bash
aspire run --slice frontend
```

If the frontend only uses the backend inside a callback, use this alternative and
declare the relationship explicitly so the Dashboard and `describe` show it:

```csharp
var frontend = builder.AddSlice("frontend");
var backend = builder.AddDotnetProject("backend", "../Backend/Backend.csproj")
    .WithSlices(frontend);
builder.AddDotnetProject("frontend", "../Frontend/Frontend.csproj")
    .WithSlices(frontend)
    .WithReferenceRelationship(backend.Resource)
    .WithEnvironment(context => context.EnvironmentVariables["BACKEND_URL"] = backend.GetEndpoint("http"));
```

This relationship does not wait for readiness, and if `backend` is instead assigned
only to another slice, `frontend` starts without it. Add `.WaitFor(backend)` if the
frontend must wait; it then stays in **Waiting** until you start `backend`.

### Try the eager exceptions

With the independent `alpha` and `beta` example above, a legacy AppHost project
reference to `Beta.csproj` makes Beta part of the AppHost build even when `alpha`
is selected. Add this to an `ItemGroup` in the AppHost project:

```xml
<ProjectReference Include="../Beta/Beta.csproj" />
```

Alternatively, remove that AppHost reference and replace the earlier `beta`
registration with:

```csharp
#pragma warning disable ASPIREPERSISTENCE001

builder.AddDotnetProject("beta", "../Beta/Beta.csproj")
    .WithSlices(beta)
    .WithPersistentLifetime();
```

```bash
aspire run --slice alpha
```

Beta builds eagerly in either case, but remains explicitly started when it is
outside the selected slice.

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

TestShop's AppHost has legacy `ProjectReference` entries for its projects, so it
is not a clean demonstration of deferred initial builds. Its `catalogservice`
and `basketservice` both reference `TestShop.ServiceDefaults` at compile time;
that does not make either service a runtime dependency of the other.

In the Dashboard, filter the Resources page by `catalog`, `basket`, `frontend`, or
`orders`. The filter is useful for reviewing the current plan, but it does not switch
the running slice or start filtered resources.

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
