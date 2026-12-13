---
name: slices-testing
description: Validate Aspire slice selection, first-start .NET builds, manual dependency startup, and scoped `aspire deploy --slice` in a local AppHost. Use when testing named or multiple selected slices, slice diagnostics, deferred builds, scoped deployment plans, or the Dashboard's blocker controls.
---

# Test Aspire slices

Use the [source CLI workflow](../run-playground-apphosts/SKILL.md) to set up the
SDK and run against the current checkout. Check `aspire ps` for an existing run
before starting the same AppHost. Use `--isolated` and pass the exact AppHost
path to every command.

## Reproduce a blocked startup

TestShop needs a container runtime. Its `order-worker` slice selects
`orderprocessor` without selecting its RabbitMQ dependency:

```bash
app=playground/TestShop/TestShop.AppHost/TestShop.AppHost.csproj
./run-aspire.sh start --apphost "$app" --slice order-worker --isolated --non-interactive
./run-aspire.sh describe --slices --apphost "$app" --non-interactive
./run-aspire.sh describe orderprocessor --format json --apphost "$app" --non-interactive
```

Wait for `orderprocessor` to report `Waiting` and `messaging` as its
`not-in-slice` blocker. Unrelated workloads should remain `NotStarted`. In the
Dashboard, confirm that the slice banner reports resources not running in the
selected slices and that its **Show** toggle reveals `messaging`, then open
`orderprocessor` and start `messaging` from **Blocked by**. To test the CLI
instead, run `./run-aspire.sh resource messaging start --apphost "$app" --non-interactive`.

```bash
./run-aspire.sh wait orderprocessor --status up --timeout 120 --apphost "$app" --non-interactive
./run-aspire.sh describe orderprocessor --format json --apphost "$app" --non-interactive
./run-aspire.sh stop --apphost "$app" --non-interactive
```

Confirm the blocker is gone from the live resource, while `describe --slices`
still reports the initial startup decision. For multi-slice coverage, start a separate
run with `--slice catalog basket orders` and check that all three slices are
selected. To check configuration selection, set `Aspire__Slice="catalog basket"`
instead of passing `--slice`; an indexed key such as `Aspire__Slice__0=catalog` must
fail before resources start with an error asking for a space- or comma-separated
string, and must not start the full application. For the control run, omit the
selector and use the unfiltered `https` launch profile.

## Check first-start builds

TestShop's AppHost references its projects with `ProjectReference`, so it builds
them with the AppHost. Use a scratch AppHost with two .NET projects in separate
slices and no AppHost `ProjectReference` (see the example in
[Project builds](../../../docs/slices.md#project-builds)). Run it with one slice
selected and check:

- `describe --slices` shows **On first start** for the unselected project and
  **At startup** for the selected one. The AppHost log has a `Project builds:` line.
- The build resource for the unselected project stays hidden until you start that
  project. Starting it builds and then launches it.
- With a compile error, the project goes to `FailedToStart`. Its console starts with
  `Build failed. See <build resource> for compiler output:`, `describe` shows
  `FailedToStart (build failed, see <build resource>)`, and the Dashboard state
  tooltip names the build resource. After fixing the error, Start builds again and
  `resource.sliceBuildFailedIn` goes away.
- Named volumes for containers outside the selection still exist after startup.

## Check a scoped deploy

Scoped deploy needs an Azure subscription, so check the plan first. Run
`aspire deploy --slice catalog orders --list-steps` against an AppHost with an
Azure Container Apps or App Service environment. It must not deploy. Steps for
resources outside the selected slices carry the dependency note, and
`--format json` sets `sliceScope` to `selected` or `dependency` on every step.
Unknown slice names, `--clear-cache`, `aspire publish --slice`, and
`aspire destroy --slice` must fail before the AppHost starts, and an AppHost
built against an older Aspire.Hosting must stop with an incompatibility error
instead of deploying everything.

When you deploy for real, start with a full `aspire deploy`, then deploy one
slice with no changes and check that it reuses the environment. Change only the
environment (for example, its dashboard) and check that the scoped deploy stops
and asks for `--allow-dependency-changes`, then succeeds with it. Adding other
compute to the environment template with `ConfigureInfrastructure` must still
block the scoped deploy even with the flag.

See [Slices](../../../docs/slices.md) for the selection, dependency, and build rules.
