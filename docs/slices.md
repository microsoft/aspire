# Slices

Slices select named subsets of an application's resources for a local run.
They work with containers, executables, .NET projects, and resources that honor
`WithExplicitStart`. Selection controls automatic startup; it does not pull required
dependencies into the slice. Slices do not change publishing or deployment.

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
┌───────────┬─────────────────┬────────────────┬────────────────────────────────┐
│ Resource  │ Slices          │ Inherited from │ Startup                        │
├───────────┼─────────────────┼────────────────┼────────────────────────────────┤
│ api       │ catalog, shared │ frontend       │ Automatic                      │
│ cache     │ catalog         │ -              │ Explicit start; Not in slice   │
│ database  │ shared          │ -              │ Not in slice                   │
│ helper    │ -               │ -              │ Ignores slices                 │
└───────────┴─────────────────┴────────────────┴────────────────────────────────┘
```

**All slices** includes declared empty slices. Explicit start and slice exclusion are
independent, so `cache` needs both a manual Start and is outside the selection.
**Automatic** means the resource keeps its ordinary startup behavior, not that a
passive child resource starts a process of its own.

This is the finalized startup plan, not live resource state. Starting an excluded
resource later does not rewrite the plan. Use ordinary `aspire describe` to see
what is running now. Its **Blocked by** column appears when a resource is waiting
on a slice blocker. JSON output and the MCP resource list include the blocker
name, reason, and dependency path while the wait is pending. Inspection does not
evaluate callbacks, start resources, or trigger builds.

Like ordinary `describe`, the inspection leaves out hidden helpers such as project
rebuilders and terminal hosts; add `--include-hidden` to list them. A resource name, `--follow`, Mermaid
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
**Explicit start** when they apply. For a resource that didn't start because
it's outside the selected slices, **State details** says **Not in slice**. Resources that use `ExcludeFromSlices()` show only their membership.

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
