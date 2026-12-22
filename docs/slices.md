# Slices

Slices let you name parts of an AppHost and run or deploy only the part you are
working on. A slice controls which resources start automatically during a run. It
does not automatically add referenced resources or dependencies.

The public slice APIs are experimental. Suppress `ASPIRESLICES001` to use them from
C#:

```csharp
#pragma warning disable ASPIRESLICES001

var catalog = builder.AddSlice("catalog")
    .WithDisplayName("Catalog")
    .WithDescription("Catalog API and database.");

var database = builder.AddPostgres("database").WithSlices(catalog);

builder.AddDotnetProject("catalog-api", "../Catalog/Catalog.csproj")
    .WithSlices(catalog)
    .WithReference(database)
    .WaitFor(database);
```

`AddSlice` declares a slice. `WithSlices` adds a resource to one or more slices,
and repeated calls add membership rather than replacing it. Slice names are
case-insensitive and can't contain whitespace, `,`, or `;`.

Polyglot AppHosts use the same model through their generated bindings. For example,
a TypeScript AppHost can reuse a slice handle across resources:

```typescript
const catalog = await builder.addSlice("catalog");

await builder
    .addExecutable("catalog-api", "node", ".", ["server.mjs"])
    .withSlices([catalog]);
```

Run the slice with:

```shell
aspire run --slice catalog
```

`--slice` also works with `aspire start`. Pass several names with spaces, commas,
or repeated options; Aspire runs the union of their members.

## Selection and precedence

| Selection | Example | Behavior |
|---|---|---|
| CLI option | `aspire run --slice catalog` | Highest precedence. The launcher passes the selection to the AppHost in `ASPIRE_SLICE_SELECTION`. |
| Configuration | `Aspire:Slice=catalog` | Sets a default from `appsettings.json`, a launch profile, an environment variable such as `Aspire__Slice`, or AppHost arguments. |
| No selection | `aspire run` | Preserves the normal full-application run. |

`ASPIRE_SLICE_SELECTION` is owned by the launcher so AppHost configuration can't
override an explicit `--slice`. Set `Aspire:Slice` when you want a default. Its
value is one string containing slice names separated by spaces or commas.

Resources launched by an AppHost don't inherit its slice selection or default
slice environment variables. A nested AppHost can choose its own slice, for
example by setting `Aspire__Slice` on that resource with `WithEnvironment`.

The CLI checks that the AppHost supports slices before using `--slice`. An unknown
slice fails before resources start rather than falling back to a full run.

For .NET project AppHosts, `--launch-profile` can name a `Project` profile created
by the build. With `--no-build`, the profile and build output must already exist.

## Startup behavior

Members of a selected slice are eligible to start automatically. A member already
marked with `WithExplicitStart` still needs an explicit start. Resources outside
the selection stay in the application model but do not start automatically.

Children inherit slice membership from structural parents and
`WithParentRelationship` parents, not the other way around. Add a database's
server to the slice if it should start automatically; selecting only the
database doesn't start the server. References and waits don't add membership
either.

Use `ExcludeFromSlices()` for a shared support resource that should keep its normal
startup behavior for every selection:

```csharp
builder.AddContainer("otel-collector", "otel/opentelemetry-collector")
    .ExcludeFromSlices();
```

Exclusion is inherited by children and does not override `WithExplicitStart`.

If a selected resource uses `WaitFor`, `WaitForStart`, or `WaitForCompletion` on a
resource that did not start, it remains **Waiting**. Its `WaitingFor` property lists
the blockers. Start the dependency normally, or add it to the slice if it should
always start with that workload. `WithReference` passes configuration but does not
make a resource wait.

Before startup, the AppHost logs the plan. For example:

```text
Slice 'frontend': starts automatically: frontend; not in slice: backend; explicit start: manual.
```

The selection remains in effect for the AppHost session, including resource
restarts and watch rebuilds.

### Project builds

Unselected .NET projects normally build the first time you start them. Persistent
resources and projects that share a build can still build at startup. The AppHost
logs the plan:

```text
Project builds: at startup: frontend; on first start: backend.
```

MSBuild `ProjectReference` dependencies can still build with the AppHost or a
selected project. Building them does not start their resources.

## Inspecting slices in the Dashboard

The Resources page shows the selected slices and keeps unselected resources
visible with **Not in slice** status. A waiting resource's **Status** card lists
its blockers under **Waiting for** and marks dependencies that need an explicit
start.

## Deploy a slice

Use the same slice definitions for a scoped Azure deployment:

```shell
aspire deploy --slice catalog
```

Only the selected apps deploy. Aspire-generated infrastructure outside the slice
can be reused when its saved deployment state is unchanged. Run a full
`aspire deploy` first, and again whenever shared infrastructure or the Azure
deployment scope changes. A full deploy refreshes the saved Bicep bindings,
including when you remove a parameter override to use the template default.

Scoped deploy prompts for parameters needed by the deployment, including
parameters used only to select an Azure resource group or subscription.

If a selected resource depends on raw Bicep added with `AddBicepTemplate` or
`AddBicepTemplateString`, include that dependency in the slice or run a full
`aspire deploy` instead. A prior full deploy does not make raw Bicep eligible for
reuse outside the slice.

If a scoped deploy would skip an app-wide pipeline step required by `Deploy`,
it stops and names the step. Run a full `aspire deploy` instead. App-wide steps
that a selected step already depends on still run.
