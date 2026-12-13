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

To select more than one slice, put the names in one string separated by spaces or
commas (`"catalog basket"` or `"catalog,basket"`). Arrays aren't supported: a value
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

An explicit CLI selection takes precedence over `Aspire:Slice` defaults from environment variables, JSON, and launch profiles. The CLI
passes it as `Aspire:CliSlice`, so AppHost arguments that set that key, such as
`"commandLineArgs": "--Aspire:CliSlice=basket"`, would replace `--slice`. The CLI
rejects that launch. It also rejects profile arguments that use MSBuild properties,
such as `"commandLineArgs": "$(SliceArgs)"`, because `dotnet run` expands them after
the check; pass AppHost arguments after `--` instead. Use `Aspire:Slice` for a default selection. Without a CLI
selection, standard AppHost configuration still applies:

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
aspire deploy --slice catalog orders
aspire deploy --slice catalog,orders
```

Select several slices with spaces, commas, or a repeated `--slice`. The deployment
covers the union of their members. Slice names match case-insensitively, and an
unknown name fails before anything deploys.

Only an explicit `--slice` scopes a deployment. The `Aspire:Slice` run default does
not apply. App settings, user secrets, and environment variables cannot select a
deployment slice or grant permission to change its dependencies. If the AppHost does
not support scoped deployment, the CLI stops rather than deploying the full
application. For .NET AppHosts, a scoped deploy launches the verified AppHost
assembly directly instead of using MSBuild `RunCommand` or `RunArguments`
overrides. The CLI owns this launch even when you run the command from VS Code.

A scoped deployment runs the pipeline steps for the selected resources and the
steps they depend on, limited to steps a full `aspire deploy` runs. Steps that run
only for other operations, such as teardown steps for `aspire destroy`, are skipped. It prompts only for parameters used by those resources
and their dependencies, or for parameters explicitly included in the slice.

Preview the scoped plan without deploying:

```shell
aspire deploy --slice catalog --list-steps
aspire deploy --slice catalog --list-steps --format json
```

The preview lists the steps a scoped deployment would run. Steps for resources
outside the selected slices are marked as dependencies; a scoped deployment reuses
them, or changes their infrastructure only with `--allow-dependency-changes`. In
JSON output, each step has a `sliceScope` of `selected` or `dependency`. Like other
`--list-steps` output, the preview runs the AppHost in inspection mode, so it does
not compare against saved deployment state and does not include steps added at
startup.

The initial .NET AppHost build still follows MSBuild `ProjectReference` entries,
including references to projects outside the slice. A compile error in one of
those projects can stop deployment before the scoped pipeline starts.

Scoped deployment checks the current Bicep inputs against saved
deployment state before reusing infrastructure outside the slice. For a template
added with `AddBicepTemplate`, that includes the local module files it references.
If those modules weren't recorded at the last deployment, the template counts as changed. This is not a live
Azure drift check. If infrastructure needs changes, or the Azure
environment has not been deployed yet, run a full `aspire deploy` or opt in to
infrastructure changes:

```shell
aspire deploy --slice catalog --allow-dependency-changes
```

That flag never redeploys an app outside the slice. A Bicep template outside the
slice that declares a container app, job, web app, or container group, or uses a
registry module that can't be inspected, can't be changed by a scoped deploy; run a
full `aspire deploy` instead. If your slice references
another app, the other app is assumed to be deployed already. If the pipeline
requires deploying it, add it to the slice or run a full deployment.
Changes to shared infrastructure can still affect apps that use it.

Azure Container Apps and App Service environments include an embedded Aspire
dashboard by default. The dashboard is the one piece of compute a scoped deploy
can create or update, and only with `--allow-dependency-changes`, even when the
environment itself is in the slice. Without the flag, a scoped deploy that would
change an environment with a dashboard stops and asks you to re-run with the flag,
run a full `aspire deploy`, or use `WithDashboard(false)`. Any other compute
embedded in the environment template, such as a container app or web app added
with `ConfigureInfrastructure`, still blocks a scoped deploy when the environment
needs changes; run a full `aspire deploy` for that. To change the Azure target
when the configured resource group, subscription, or location differs from the
saved deployment, run a full deployment.

Azure Container Apps still prepares every app in the environment before a scoped
deploy, because references between apps need their definitions. Only selected apps
are deployed, but configuration for every app, such as `WithEnvironment` callbacks,
has to succeed.

Docker Compose and Kubernetes do not support scoped deployment. `--slice` cannot
be used with `aspire publish`, `aspire destroy`, or `--clear-cache`. A scoped
deployment also rejects environment-owned pipeline steps that the environment has
not explicitly allowed for startup or deployment.

## Startup behavior

Members of a selected slice remain eligible for automatic startup unless they are already
marked for explicit start. Resources excluded from slice selection keep their
existing startup configuration. Other resources stay in the model and are marked
for explicit start, including resources in other slices and resources with no slice
membership. Slice membership does not override an existing `WithExplicitStart`.
Integrations that initialize independently and do not honor `WithExplicitStart`,
such as cloud provisioning, can still run when their resources are outside the
selected slice. Named container volumes are created at startup for every container,
including containers outside the selected slices. .NET projects outside the selected
slices usually build the first time they start; see [Project builds](#project-builds).
Discovery reports the selection decision, not whether an integration actually initialized.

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

A Start command doesn't return while its resource is **Waiting**. For example,
with only `catalog` selected:

```bash
# Blocks: frontend waits for basketservice, which isn't in the slice
aspire resource frontend start

# From another terminal, either start the blocker...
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

When at least one .NET project builds on first start, a second line lists when
each project builds:

```text
Project builds: at startup: frontend; on first start: backend.
```

Empty groups are left out. Projects that the AppHost project references can also
build at startup, as part of the AppHost build.

Without a deferred build, the build plan matches a normal run and isn't logged.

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

## Inspecting slices from the CLI

Start the AppHost with a slice, then inspect its startup plan from another terminal:

```bash
aspire run --slice catalog
```

```bash
aspire describe --slices
aspire describe --slices --format json
```

```text
Selected slice: catalog
All slices: catalog, empty, shared
┌───────────┬─────────────────┬────────────────┬────────────────────────────────┬──────────────────────────────┐
│ Resource  │ Slices          │ Inherited from │ Startup                        │ Build                        │
├───────────┼─────────────────┼────────────────┼────────────────────────────────┼──────────────────────────────┤
│ api       │ catalog, shared │ frontend       │ Automatic                      │ At startup                   │
│ cache     │ catalog         │ -              │ Explicit start; Not in slice   │ At startup (persistent)      │
│ database  │ shared          │ -              │ Not in slice                   │ At startup (shared with api) │
│ helper    │ -               │ -              │ Ignores slices                 │ -                            │
│ worker    │ shared          │ -              │ Automatic                      │ On first start               │
└───────────┴─────────────────┴────────────────┴────────────────────────────────┴──────────────────────────────┘
```

**All slices** includes declared empty slices. Explicit start and slice exclusion are
independent, so `cache` needs both a manual Start and is outside the selection.
**Automatic** means the resource keeps its ordinary startup behavior, not that a
passive child resource starts a process of its own. **Build** shows when each .NET
project builds, and **-** for resources Aspire doesn't build. JSON output writes the
same values as `AtStartup`, `AtStartupPersistent`, `AtStartupShared` (with
`buildSharedWith`), `OnFirstStart`, and `NotCoordinated`.

This is the finalized startup plan, not live resource state. Starting an excluded
resource later does not rewrite the plan. Use ordinary `aspire describe` to see
what is running now. Its **Blocked by** column appears when a resource is waiting
on a slice blocker. JSON output and the MCP resource list include the blocker
name, reason, and dependency path while the wait is pending. Inspection does not
evaluate callbacks, start resources, or trigger builds.

Like ordinary `describe`, the inspection leaves out hidden helpers such as project
rebuilders, terminal hosts, and generated project builds; add `--include-hidden` to list them. A resource name, `--follow`, Mermaid
output, and `--include-disabled-commands` are unsupported in this mode.
An older AppHost reports that slice inspection is unsupported rather than
falling back to the ordinary resource list.

## Inspecting slices in the Dashboard

The Dashboard Resources page shows a banner with the selected slices, the number
of other resources, and a **Show** toggle, for example
**Slice: Catalog · 17 other resources · Show**. Parameters outside the
slices still resolve and show as running. The slice description appears when one slice is selected.
Resources outside the selected slices are hidden until you select **Show**; then
they're marked **Not in slice**. **Show hidden resources** doesn't reveal them.
A resource you open or link to directly stays visible either way. The
all-resources graph follows the same toggle and draws separate boundaries for
slices and resource tags, with one node per resource. Showing or hiding
resources doesn't change which resources started.

Resource details show **Slices** in the Status card (the resource's effective
memberships, or **None**). Hover over or focus a slice to see its members,
including resources that inherit membership. Hidden members appear when
**Show hidden resources** is enabled. Status also shows **Inherited from** and
**Explicit start** when they apply, and **Build** shows when a .NET project
builds, using the same values as `aspire describe --slices`. For a resource that
didn't start because it's outside the selected slices, **State details** says
**Not in slice**. Resources that use `ExcludeFromSlices()` show only their
membership.

The Dashboard reads these facts from each resource's properties, so a resource
added after startup isn't treated as outside the selected slices. A read-only
Dashboard and historical runs don't have the current selection, so they show
every resource without the banner.

When a selected resource is waiting on a blocker, the resource list's tooltip and
full-width view read **Waiting for messaging (not in slice)** or
**Waiting for messaging (needs explicit start)**. The overview shows
**Blocked by** with the reason, such as **messaging isn't in a selected slice.**,
and the dependency path when the blocker is indirect. Use the blocker's **Start**
action (for example, **Start messaging**) to start just that resource. For a
replicated blocker, Start targets one replica at a time. If Start isn't
available, **View** opens the blocker's details. The dependent resumes when its
wait is satisfied.

### Try it in TestShop

From the repository root, with a container runtime running:

```bash
app=playground/TestShop/TestShop.AppHost/TestShop.AppHost.csproj
aspire start --apphost "$app" --slice order-worker --isolated
aspire describe orderprocessor --apphost "$app"
```

In the Dashboard, `orderprocessor` waits for `messaging`, which isn't in
`order-worker`. Select **Show** in the slice banner to see it, or open
`orderprocessor` and start `messaging` from **Blocked by**. To do the same from
the terminal:

```bash
aspire resource messaging start --apphost "$app"
aspire wait orderprocessor --status up --timeout 120 --apphost "$app"
aspire stop --apphost "$app"
```

## Project builds

When slices are selected, the AppHost's .NET build coordinator builds only what
the selected run needs at startup: the .NET projects that start automatically and
their MSBuild `ProjectReference` dependencies. A .NET project outside the selected
slices builds the first time you start it. You don't need a separate Rebuild.
Without a selection, builds work the same as a normal run. Publishing is unchanged.

Some projects outside the selected slices still build at startup:

- Projects with a persistent lifetime, including an inherited one, build at startup
  because DCP needs their build output to register them. Building one doesn't
  start it. **Build** shows **At startup (persistent)**.
- Registrations that point at the same project file share one build. If any of them
  starts automatically, the shared build runs at startup. **Build** shows
  **At startup (shared with frontend)**, naming the resource that needs it.
- Projects that the AppHost project references with `ProjectReference` build as part
  of the AppHost build, outside the coordinator. **Build** doesn't track them.

A compile-time `ProjectReference` can build a project whose resource is outside the
selected slices. That builds it but doesn't start it or add a readiness wait.

While a first-start build runs, the resource stays **Starting**. Build progress
and compiler output belong to the build resource, `__dotnet-project-build` or a
numbered variant. Build resources for first-start builds are hidden until they
start, stay visible while they build or after they fail, and hide again after a
successful build. Build-completion consumers, such as EF migration commands, start
or join the build they need without waiting for the application to be ready.

Coordinated builds are serialized, so the startup build, first-start builds, and
Rebuild commands don't race while writing shared `bin` and `obj` directories.

### When a build fails

The resource that couldn't start shows **Failed to start**. Its console log names
the build resource and copies the first five compiler errors:

```text
Build failed. See __dotnet-project-build-2 for compiler output:
/src/Beta/Program.cs(1,6): error CS1002: ; expected [/src/Beta/Beta.csproj]
```

In the Dashboard, hover over the state for the same message. `aspire describe`
shows **FailedToStart (build failed, see __dotnet-project-build-2)**. The
`resource.sliceBuildFailedIn` property holds the build resource name, and the next
start clears it. For the full compiler output, read the build resource's logs:

```bash
aspire describe --include-hidden
aspire logs __dotnet-project-build-2
```

Fix the error and start the resource again. The next start retries the build
before launching.

### Try first-start builds

In an AppHost with `Aspire.Hosting.Dotnet`, use two independent .NET projects and
no AppHost `ProjectReference` to either one. Replace the paths with your projects
and run the commands from the AppHost directory.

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

The startup build includes `alpha` but not `beta`, and `aspire describe --slices`
shows **On first start** for `beta`. Existing build output from an earlier run
isn't evidence that a project built in this one, so check the build resource's
logs. Then start `beta` from the Dashboard or another terminal:

```bash
aspire resource beta start
```

`beta` builds and then launches. To try the failure path, add a compile error to
`Beta`, start it, fix the error, and start it again.

To see a persistent project build at startup, replace the `beta` registration:

```csharp
#pragma warning disable ASPIREPERSISTENCE001

builder.AddDotnetProject("beta", "../Beta/Beta.csproj")
    .WithSlices(beta)
    .WithPersistentLifetime();
```

`beta` now builds at startup but still waits for you to start it.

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

TestShop's AppHost references its projects with `ProjectReference`, so they build
with the AppHost and it doesn't show first-start builds. Use the example in
[Project builds](#project-builds) for that.

In the Dashboard, the slice banner lists the selected slices. Select **Show** to
see the resources outside them. Showing them doesn't start them.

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
