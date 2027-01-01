# Aspire.Hosting.Dotnet.EndToEnd.Tests

End-to-end scenarios of the .NET integration (`Aspire.Hosting.Dotnet`) against the packages that the repository packs.
Each scenario runs real processes, such as `dotnet restore`, `dotnet build` and the tools that the packages ship, in an
isolated workspace, and checks what they produce on Linux, Windows and macOS.

## Two layers of end-to-end tests

- **Process-driven scenarios (this project).** A scenario creates a workspace outside the repository, restores and
  builds projects against the packed packages with a pinned .NET SDK, starts processes, and checks files, exit codes,
  outputs and process state. These scenarios run on all three operating systems.
- **Terminal scenarios (`tests/Aspire.Cli.EndToEnd.Tests`).** Hex1b drives a terminal in a Linux container, for
  behavior that is only visible in a terminal, such as the `aspire` command's interactive output and keyboard
  shortcuts.

Put a scenario in this project unless it needs a terminal.

## Scenarios

### `WatchPayloadTests`

Checks the .NET watch payloads in the packed `Aspire.Hosting.Dotnet` package:

- The package has the `buildTransitive` targets, one folder under `tools/dotnet-watch/` for each SDK major whose watcher
  is pinned in `eng/Versions.props` (with the watcher, its `deps.json` and runtimeconfig, every runtime asset that its
  `deps.json` lists, and the hot reload agents, but no satellite resource assemblies), and the watch host with the
  project evaluation adapter under `tools/dotnet-watch-host/`. It does not depend on the watcher tool package.
- Next to each GA watcher, `Microsoft.DotNet.HotReload.Watch.Aspire.versions.runtimeconfig.json` is upstream's
  runtimeconfig with both shared frameworks lowered to `<major>.0.0`, and upstream's own runtimeconfig is packed
  unchanged.
- For each pinned SDK major, an AppHost in the shape of the `aspire-apphost` template, pinned to that SDK with
  `global.json`, restores the packed packages and builds, and its assembly records the restored package's
  `tools/dotnet-watch/` and `tools/dotnet-watch-host/` folders.
- The restored watcher and watch host start with the `dotnet exec` arguments that Aspire uses, without a .NET host
  failure, and their own command line parsers report usage errors: the watcher's `server` command reports its missing
  `--sdk` option.
- Nothing is downloaded or installed after restore: the workspace's NuGet packages, `dotnet` tool stores, Aspire home
  and restore output do not change while the AppHost builds and the tools start.

## Running locally

The scenarios need the packed packages and the test SDKs. On Windows, use `.\build.cmd` and `.\dotnet.cmd` instead of
the shell scripts.

1. Restore the repository: `./restore.sh`.
2. Pack the packages with the .NET watch payloads (see the next section). Pass the properties as `/p:`, which both
   scripts forward to MSBuild; `build.cmd` reads `-p:` as a PowerShell parameter instead:

   ```bash
   ./build.sh -restore -build -pack /p:SkipTestProjects=true /p:SkipNativeBuild=true /p:InstallBrowsersForPlaywright=false /p:IncludeDotnetWatchPayloads=true
   ```

3. Provision the test SDKs into `artifacts/bin/dotnet-10` and `artifacts/bin/dotnet-11`:

   ```bash
   ./dotnet.sh build tests/workloads.proj -p:SkipPackageCheckForTemplatesTesting=true
   ```

4. Run the tests:

   ```bash
   ./dotnet.sh test --project tests/Aspire.Hosting.Dotnet.EndToEnd.Tests/Aspire.Hosting.Dotnet.EndToEnd.Tests.csproj --no-launch-profile -- --filter-not-trait "quarantined=true" --filter-not-trait "outerloop=true"
   ```

## The packing gate

`Aspire.Hosting.Dotnet` packs the .NET watchers, the watch host, the evaluation adapter and the `buildTransitive` targets
only when the `IncludeDotnetWatchPayloads` property is `true`, so official packages leave them out. CI's package build
sets it (`.github/workflows/build-packages.yml`). When the packed package has no payloads, the tests fail, locally as on
CI, with a message that gives the pack command; they never pass without testing the payloads.

## Packages and SDKs

- **Packages.** `BUILT_NUGETS_PATH` names the folder of packed packages; CI sets it. Locally the tests use
  `artifacts/packages/<configuration>/Shipping` of this checkout. The folder must have exactly one
  `Aspire.Hosting.Dotnet` package.
- **SDKs.** `TestSdkLocator` (`tests/Shared`) finds the SDK of each major in `artifacts/bin/dotnet-<major>`, which
  `tests/workloads.proj` installs (SDK 10 from `DotNetSdkNet10VersionForTesting` in `eng/Versions.props`, SDK 11 from
  `global.json`), then in the installation named by `ASPIRE_TEST_DOTNET_ROOT`, then through `DOTNET_ROOT` and `PATH`.
  On GitHub Actions the project's `RequiresTestSdk` provisions them before the tests run, and a missing SDK fails the
  test; elsewhere the test is skipped with instructions.

## Diagnostics

Each scenario run writes a log folder: under `TEST_LOG_PATH` when it is set (CI sets it to `artifacts/log/test-logs`,
which the test workflow uploads), otherwise under `logs/` in the test output folder. A run's folder,
`Aspire.Hosting.Dotnet.EndToEnd.Tests/<scenario>-sdk<major>/`, has:

- `commands.log`: every command with its working directory, exit code, duration and output;
- `restore.binlog` and `build.binlog`, and the MSBuild property queries (`properties-*.json`);
- `state-*.txt`: the workspace's NuGet packages, tool store files and Aspire home files at each checkpoint;
- after a failure, `workspace/`: a copy of the workspace without its NuGet packages, NuGet HTTP cache and `bin` folders
  (names that start with `.` get a `_` instead, so that the artifact upload keeps them). Locally, the workspace itself
  is also kept, and the test output gives its path.

## CI

The project runs only on GitHub Actions: on Linux and Windows for every run, and on macOS outside pull requests, in one
job per operating system with a 30-minute test session timeout. It does not run on Helix or on the Azure DevOps agents.
It waits for the package build (`RequiresNugets`) and provisions the test SDKs (`RequiresTestSdk`). The test-trigger map
(`eng/github-ci/test-trigger-map.yml`) selects it for changes to the packages that it restores, because the project graph
cannot see that dependency.

## Adding a scenario

- Use one `AppHostWorkspace` per scenario run: it keeps the NuGet packages, the `dotnet` home and the Aspire home in the
  workspace, writes nothing into the repository, and scrubs the environment of the test process. Restore from the
  workspace's `NuGet.config` is the only network access; install no SDK, tool or package at test time.
- Pick SDKs with `TestSdkLocator.Require(major)` and pin them with `global.json`.
- Start processes with `ProcessRunner` (through the workspace), which takes argument lists, applies a timeout, ends the
  whole process tree, and logs every command with its output.
- Assert on what the processes produce (files, metadata, exit codes, state) and compare complete sets. Put the command
  output into failure messages.
- Add checks of process identity and cleanup as small helpers per operating system when a scenario first needs them.
- Keep each CI job within the session timeout: when the project's run time grows, give scenario classes a
  `[Trait("Partition", "<name>")]` and set `SplitTestsOnCI` (see `docs/ci/TestingOnCI.md`).
- When a scenario consumes another package, add the package's project to this project's rule in the test-trigger map.
- When an SDK major's watcher is added to or removed from `eng/Versions.props`, update the pinned versions in the project
  file.
