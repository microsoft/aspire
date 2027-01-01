# Contributing to the Aspire VS Code extension

How to set up your machine, the code layout, and the fastest inner-loop for changes.

Bug fixes, new commands, debugger-language support, walkthrough content, settings, and docs are all welcome. To find a starting point, browse [`area-vscode-extension` issues labeled `good first issue` or `help wanted`](https://github.com/microsoft/aspire/issues?q=is%3Aissue+is%3Aopen+label%3Aarea-vscode-extension+label%3A%22good+first+issue%22%2C%22help+wanted%22).

## Install prerequisites

- Node.js 22 or later (LTS recommended) — `npm` must be on the PATH (it ships with Node.js). The
  build scripts (`build.sh` / `build.ps1`) install a pinned [Corepack](https://github.com/nodejs/corepack)
  via `npm install -g corepack@<version>` from the configured registry and seed
  Corepack's cache with the Yarn release pinned by the `packageManager` field in
  `extension/package.json`. You do **not** need to install Yarn yourself.
- Visual Studio Code (latest) or Visual Studio Code Insiders
- [Aspire CLI](https://aspire.dev/get-started/install-cli/) must be installed and available in the PATH

> No repository write access or credentials are needed to build. Dependencies come from the public `dotnet-public-npm` Azure Artifacts feed; every version pinned in `yarn.lock` is already cached and served anonymously, so `yarn install` works for everyone. See the [npm mirror note](#updating-the-yarn-version) for the one edge case maintainers hit when bumping pinned tool versions.

## Quick start: extension-only changes

For TypeScript/UI changes that don't require debugging the Aspire CLI itself, skip the full repository build (and its .NET prerequisites) and use any Aspire CLI on your PATH (install one with the **Aspire: Install Aspire CLI (stable)** command).

From `extension/`:

```bash
corepack yarn install   # restore dependencies
```

Open `extension/` in VS Code and launch **Run Extension** (`F5`) to start an Extension Development Host with your build. The launch config runs the `tasks: watch extension` preLaunchTask (which executes `yarn watch`) to keep `dist/` up to date while you edit. After rebuilds, re-launch or run **Developer: Reload Window** in the host to pick up changes.

## Project structure

Source lives under `extension/src/`:

| Directory | Contents |
|-----------|----------|
| `commands/` | Command Palette commands (`Aspire: …`) and handlers |
| `views/` | Aspire sidebar tree views and resource UI |
| `debugger/` | Debug session orchestration; `debugger/languages/` adds per-language support (C#, Python, Node.js, …) |
| `dcp/` | Integration with the orchestrator (Developer Control Plane) |
| `server/` | RPC server the Aspire CLI talks to |
| `services/` | Long-lived services (CLI discovery, telemetry, settings, …) |
| `mcp/` | Model Context Protocol server registration |
| `editor/` | Editor features; `editor/parsers/` parses apphost files for CodeLens and validation |
| `loc/` | Localized string definitions (`strings.ts`) |
| `utils/` | Shared helpers |
| `test/` | `*.test.ts` unit tests run by `@vscode/test-electron` |

Also: `package.json` declares commands, settings, and contribution points; `walkthrough/` holds the Get Started Markdown; `package.nls.json` (+ `package.nls.*.json`) hold localized `package.json` strings.

## AppHost discovery

Candidate discovery and default selection are separate. Successful `aspire ls` results are authoritative, including an empty result, for both buffered and streaming output. Configuration can select a returned candidate, but never manufactures one. The legacy `extension get-apphosts` adapter preserves the CLI's `selected_project_file`, including older results where that project is absent from the enumerated candidate list. If both CLI discovery paths fail, file discovery applies the same AppHost-project content check to scanned projects and configured .NET projects outside the workspace. File aliases use filesystem identity when available; case-only paths with distinct identities remain separate. Missing, unreadable, and non-AppHost files do not become buildable candidates.

### Background CLI lifecycle

Status and resource watchers run while the Aspire panel or an AppHost editor is visible, an AppHost run/debug session or attached resource debugger is active, or an explicit consumer needs data. Background tabs alone do not keep polling alive. Active watchers keep the configured polling interval and refresh when monitoring resumes.

One-shot CLI commands complete after their stdout and stderr pipes close, not when the direct
process exits. Windows can deliver final output chunks after exit; resolving earlier can truncate
JSON snapshots or omit diagnostics needed for compatibility retries. Configured command timeouts
and caller cancellation still bound the wait if a descendant keeps a pipe open. Disabling the
timeout removes that deadline; it does not change cancellation support.

## Building the full repository (extension + CLI)

Run `build.ps1` (Windows) or `build.sh` (Mac/Linux) from the repository root to compile the CLI, install extension dependencies, and localize. Use this when debugging the extension and CLI together. See [docs/contributing.md](/docs/contributing.md) and [docs/machine-requirements.md](/docs/machine-requirements.md) for the .NET prerequisites.

## Run extension locally

- Open the extension folder in Visual Studio Code.
- Launch either the `Run Extension` or `Run Extension (cli stop on entry)` launch configuration. The latter will set an environment variable that causes the CLI to wait until a debugger is attached to execute its logic.

See [AppHost launch profiles in the README](./README.md#apphost-launch-profiles) for `launch.json` configuration and C# extension requirements.

### Optional: set the CLI path

To debug the Aspire CLI together with the extension, set `Aspire Cli Executable Path` to the CLI output path. You can use an absolute path or a workspace token. If you opened the `extension` folder, the local build is:

```json
"aspire.aspireCliExecutablePath": "${workspaceFolder}/../artifacts/bin/Aspire.Cli/Debug/net11.0/aspire"
```

`${workspaceFolder}` uses the folder that owns the current operation. In a multi-root workspace, `${workspaceFolder:name}` selects the uniquely named folder. Plain relative paths are not resolved; use a workspace token when the path should move with the checkout.

Pointing at the raw build output makes the extension invoke your dev CLI, but that path is intentionally not forwarded as `AspireCliPath` (see Dogfooding below). To also dogfood bundle metadata, use an installed/bundled CLI layout instead.

You may also want to use the `Run Extension (cli stop on entry)` launch configuration, as `Run Extension` does not prevent the Aspire CLI from executing immediately.

You can use the `Aspire: Extension settings` command to open VS Code settings directly to the Aspire extension category.

#### Dogfooding a CLI build alongside the extension

When `Aspire Cli Executable Path` resolves to an existing **absolute** path that is not a raw framework-dependent local CLI build output, the extension forwards that value as the `AspireCliPath` MSBuild property/environment variable to terminals, tasks, and debug processes in that workspace folder. The Aspire SDK's `ResolveAspireCliBundle` task uses `AspireCliPath` (defined in [`src/Aspire.Hosting.Tasks/ResolveAspireCliBundle.cs`](/src/Aspire.Hosting.Tasks/ResolveAspireCliBundle.cs)) to locate the matching bundle layout — DCP, dashboard, and terminal-host binaries — and bakes those paths into the built AppHost as `[AssemblyMetadata]` attributes. Without this forwarding, MSBuild probes `PATH` and can stamp the *stable* CLI's bundle into the AppHost while the extension is launching it through the *dev* CLI, producing surprising runtime mismatches such as `<unresolved-aspire-terminalhost>` even though the new CLI is correctly invoked (tracked in [issue #18073](https://github.com/microsoft/aspire/issues/18073)).

A tokenized setting is expanded to an absolute path before validation. A plain relative value (for example the bare `aspire` literal) or an absolute path that no longer exists is intentionally not forwarded because `ResolveAspireCliBundle` stops with a warning for invalid explicit `AspireCliPath` values instead of probing `PATH`. A raw framework-dependent local build output such as `artifacts/bin/Aspire.Cli/Debug/net11.0/aspire` is also not forwarded because it can make `ResolveAspireCliBundle` fall back to unrelated `ASPIRE_HOME` metadata. Symlinks to that raw local build output are filtered the same way. To dogfood bundle metadata end-to-end, point the setting at an installed/bundled CLI layout with a sidecar or adjacent bundle assets. Clear the setting to revert to default PATH/ASPIRE_HOME resolution.

## Running tests

Unit tests are `*.test.ts` files under `src/test/`, run via `@vscode/test-electron`. From `extension/`:

```bash
corepack yarn test
```

This compiles tests and sources, lints, then runs the suite (`corepack yarn lint` lints only). Add or update tests for behavior changes, and ensure tests and lint pass before opening a PR.

The unit-test VS Code build is pinned in `.vscode-test.mjs`. CI pre-downloads it with `node scripts/download-unit-test-vscode.cjs`, which retries the download because `@vscode/test-electron` does not retry its VS Code releases-service request and that service occasionally returns a non-JSON body. Running the script locally is optional; `yarn test` downloads the build on demand.

To run a single unit-test file or a filtered subset, compile the tests first and pass Mocha selectors through `unit-test`:

```bash
corepack yarn compile-tests
corepack yarn compile
corepack yarn unit-test --run out/test/configInfoProvider.test.js
corepack yarn unit-test --grep "parseConfigInfoOutput"
corepack yarn unit-test --run out/test/configInfoProvider.test.js --run out/test/extensionApi.test.js
```

Editor-assistance regressions live in `editorAssistanceTools.test.ts`; shared ordinal name matching is covered by `strings.test.ts` and `launchProfiles.test.ts`. Model-facing resource sources must reject the same unsafe Unicode categories as metadata, including leading and trailing controls before trimming container images. Keep their separate length limits: 256 Unicode scalar values for sources and 128 UTF-16 code units for metadata. `dotnetDebugger.test.ts` covers both emitted process errors and synchronous Node argument-validation errors.

Functions launch-contract regressions live in `azureFunctionsDebugger.test.ts`, with related coverage in `dcpTypes.test.ts`, `debuggerInstallHints.test.ts`, `launchFailureStore.test.ts`, `aspireCodeLensProvider.test.ts`, `editorAssistanceTools.test.ts`, and `e2eStateFileBridge.test.ts`. Exercise the legacy build path as well as `azure-functions-with-external-build.v1`: the latter must not build even for force-build requests, must evaluate SDK run properties with the supplied build configuration/environment/directory, must suppress exactly the inherited variables listed in `build_environment_suppress`, and must not copy build-only environment into the host task. Its SDK `RunArguments` precede caller/DCP arguments exactly once; only the leading `func start`, `func host start`, or `cmd /C func ...` invocation is replaced by the registered task. Unsupported SDK commands, invalid authoritative metadata, and missing prebuilt output are errors, never permission to rebuild.

On Windows, the launcher tests round-trip the full argument vector through Windows PowerShell 5.1 and PowerShell 7 when available, using a real Node executable, a forwarding `.cmd` shim, and npm's forwarding `func.ps1` shape, not a PowerShell function standing in for a native command. Both Functions contracts cover Legacy, Windows, and Standard passing where supported, ASCII and typographic apostrophes, embedded double quotes, empty values followed by more arguments, backslashes before quotes, trailing backslashes, and delimiter-like input. The PowerShell shim cases exercise both PATH-selected and colocated Node binaries, including nonzero exit propagation. Tasks cross an outer native `-Command` boundary and an inner native Core Tools boundary; quoting one does not protect the other. The launcher retains shell command resolution, chooses serialization for the resolved native/shim target and passing mode, and scopes the batch-shim preference to that invocation without changing terminal profiles. Only npm's complete Core Tools shim token stream receives special handling; custom functions/scripts and a function replacing Node still receive raw strings. Custom command failures retain plain PowerShell's failure status instead of being hidden by wrapper bookkeeping. Batch shims explicitly reject percent and exclamation-mark values that cmd expansion could corrupt. macOS PowerShell Legacy/Standard native and PS1 probes do not validate Windows' outer boundary or its shim behavior. The Functions E2E startup check fails immediately if its task exits or the resource fails to start, preserving terminal output before teardown.

Multi-root lifecycle tests must round-trip returned `appHostPath` selectors through subsequent operations. MCP registration tests must cover ownership changes between nested workspace folders while preserving labels and definitions for unaffected pins.

Resource source navigation uses path-bearing metadata, not the display-only `resource.source`. `project.path` takes precedence over `resource.sourcePath`, which hosting publishes for language application directories even when terminal or persistent execution disables debugging. For older hosts without that property, a nonempty `resource.launchConfigurationType` selects `executable.workDir` instead of the runtime/launcher `executable.path`. Regression fixtures must include existing absolute launchers, such as Python's interpreter and Java's Windows `cmd.exe`, so they cannot pass through a missing-file fallback.

Start/stop confirmations expire against monotonic time. Expiry regressions must vary wall time independently, checking just before and exactly at the deadline for both tools.

The launch-failure store retains one sanitized failure per AppHost for 30 minutes using monotonic time, with a global limit of 50 AppHosts. A replacement refreshes expiry and write-order eviction; reads do not. Cover reads and writes, including the production singleton, when testing clock changes. Verify duplicate-capture suppression by counting writes, not retained entries. CLI filesystem normalization coverage must include caseless Unicode names such as Hangul, not only names with upper/lowercase variants.

The store is a fallback for failures that can outlive a debug session or happen before one exists, not a second logging system. It keeps only the six bounded failure fields; detailed errors remain in the existing Output, CLI, and resource logs.

The CLI's shared resource-wait budget is covered by `ResourceWaitServiceTests` and `WaitForResourcesToolTests` under `tests/Aspire.Cli.Tests/`. Clock-jump regressions must vary UTC independently of monotonic elapsed time; advancing both clocks together does not test this failure.

### End-to-end tests

UI end-to-end tests live under `src/test-e2e`. They run a packaged VSIX in a real VS Code instance through ExTester, using a real Aspire CLI and a generated AppHost workspace.

The `apphost-tree` group checks native follower ownership through panel visibility, background AppHost tabs, view switches, polling restarts, and window reload. A hidden panel retains a follower only while an AppHost editor is visible, an AppHost run/debug session or attached resource debugger is active, or an explicit consumer holds a data lease; background tabs and passive debugger-install hints do not keep it alive. Assert live process ownership, not just spawn counts. Restore settings through orderly reload/shutdown, never by signalling historical PIDs, and confirm follow mode resumes when monitoring is needed again.

For read-only AppHosts tree assertions, use `waitForAppHostsTreePath` with exact labels (for example, `[appHostLabel, 'Run AppHost']`). It captures visible labels and parent/child relationships together; a `TreeItem` returned by a lookup can refer to a recycled row by the time a later `getLabel()` or child lookup runs. Repository readiness alone does not prevent this UI race. Keep handle-returning helpers for interactions, and do not wait for discovery completion when asserting streamed candidates.

Run one fixture-compatible E2E group from `extension/`. The default all-spec glob now spans the core C# suite, Java playground suites, and the Java starter suite, which require different workspaces and must run separately. Use one of the existing subset examples below.

On Linux, run the E2E command under `xvfb-run -a` when no desktop session is available. On Windows, `ASPIRE_EXTENSION_E2E_CLI_PATH` can point at an `.exe` or `.cmd` wrapper, including paths with spaces. Set `ASPIRE_EXTENSION_E2E_VSIX=/path/to/aspire-extension.vsix` to test an existing package instead of letting the runner create one. The runner defaults to VS Code 1.130.0 while ExTester 8.23.0 remains the newest version anonymously available from `dotnet-public-npm`. ExTester 8.23.0 launches the obsolete `Contents/MacOS/Electron` path, but VS Code 1.130.0 supplies only the canonical `Contents/MacOS/Code` executable; it does not supply an `Electron -> Code` compatibility symlink. The shared cache therefore validates `Code`. For each macOS run, the projection keeps `Contents/MacOS` run-local and adds the legacy `Electron -> Code` link there, so ExTester cleanup or replacement cannot mutate shared content. Override `ASPIRE_EXTENSION_E2E_VSCODE_VERSION` with another concrete version, or with ExTester's `min`/`max`, when you need to investigate package-supported behavior. On macOS, concrete versions at or above 1.131.0 are rejected until ExTester is upgraded; Linux and Windows use compatible executable paths. `latest` is rejected because it moves independently of the pinned dependency, so a cache key built from that literal would keep serving the first release downloaded after the alias changed. `min` and `max` are deterministic because the cache key also includes the pinned ExTester version whose support metadata resolves them. The runner also pins `CODE_VERSION` and `CODE_TYPE` for the ExTester child process, so an ambient value cannot make it download a version or a release stream the cache key does not describe. To investigate another ExTester version, update the pinned `vscode-extension-tester` package and regenerate `yarn.lock` from `dotnet-public-npm`. The VS Code user data is forced to English (`locale.json` plus `VSCODE_NLS_CONFIG`) so UI text assertions are deterministic across machines.

VS Code and its matching ChromeDriver are cached under `<git-common-dir>/aspire-extension-e2e-cache`, so the main checkout and every linked worktree reuse the same immutable downloads instead of re-acquiring them on each run. Settings, installed extensions, workspaces, screenshots, diagnostics, and `ASPIRE_HOME` stay isolated under the per-run temporary root, so concurrent runs cannot interfere with each other or mutate the shared cache. Cache entries are partitioned by OS, architecture, VS Code version, and ExTester version, so switching any of those acquires a separate entry rather than invalidating the existing one. Set `ASPIRE_EXTENSION_E2E_CACHE_ROOT` to override the cache location. To force a clean acquisition, first stop every E2E process using the cache, then delete the cache directory. A checkout under an awkward path works on every platform: ExTester interpolates the storage path into unquoted shell commands - `unzip -qo <archive>` when unpacking on macOS and Linux, and `<chromedriver> -v` when checking an already downloaded driver everywhere, Windows included - so any cache path containing something the command interpreter would act on is staged through an inert link under the per-run temporary root instead of being handed over verbatim. On macOS and Linux that means a space, `(`, `&`, `$`, `;` or a quote; on Windows it means a space, `&`, `%`, `^`, `!` or any of the `,`, `;` and `=` that end a `cmd.exe` command token, and the link is a junction so no elevation is needed. Because the tools are already present, the test run itself passes `--offline` to ExTester.

The runner makes five total attempts (four retries) at external VS Code and ChromeDriver downloads by default, waiting 15 seconds after the first failure and doubling the wait after each later one (15, 30, 60 and 120 seconds). The growing wait spreads the attempts out, which makes a rate-limited HTTP 429 less likely to repeat, but it does not guarantee that a retry lands outside the server's rate-limit window. The two-minute cap limits how far the wait grows; a configured base delay above two minutes is used as is, not shortened. Override `ASPIRE_EXTENSION_E2E_SETUP_DOWNLOAD_RETRY_ATTEMPTS` (the total number of attempts), `ASPIRE_EXTENSION_E2E_SETUP_DOWNLOAD_RETRY_DELAY_MS`, `ASPIRE_EXTENSION_E2E_SETUP_DOWNLOAD_RETRY_BACKOFF_FACTOR` (use `1` for a fixed delay), or `ASPIRE_EXTENSION_E2E_SETUP_DOWNLOAD_TIMEOUT_MS` when diagnosing acquisition issues. A download that hits its timeout is not just signalled: ExTester shells out to `unzip` on macOS and Linux, so any process still writing under the staging path is found in `ps` output and killed, and the partly unpacked `vscode-temp-*` directory it abandoned is deleted before the retry starts. If those processes cannot be enumerated or confirmed dead, the run fails instead of retrying, because wiping and republishing a directory something may still be writing into is the corruption that cleanup exists to prevent. Downloads deliberately stay in the terminal's foreground process group so Ctrl-C still reaches them. Concurrent runs each populate a private candidate directory and publish it as the next numbered generation (`entry-000001`, `entry-000002`, ...) inside the entry's directory, so nothing on the hot path deletes or overwrites shared state and there is no lock to wait on. Readers pick the newest generation that validates, so a half-written or corrupt entry is stepped over rather than wedging the cache. Each cache-entry group reserves at most two generations: one normal generation plus one immutable replacement. If neither validates, the runner fails before another download or publication instead of creating a third generation. This also covers a concurrent publisher reserving the replacement during population: the in-flight candidate is discarded before rename. Stop every E2E process using the group before manually deleting it for recovery. Published generations are never deleted - an entry is not written to after it is published, so its timestamp cannot distinguish a warm entry from abandoned debris, and a concurrent run may be executing VS Code straight out of it. That also rules out any automatic repair for a group whose highest generation cannot be advanced, so publishing a name later runs could not read back is refused outright rather than done silently. Only leftover candidates are reclaimed, and only once the process that created one has exited (or a week has passed, since process ids get recycled) and it has been untouched for six hours - a candidate's timestamp stops moving while an extraction works deep inside a subdirectory, so age alone cannot tell an in-flight download from debris. The `.zip`/`.tar.gz` archives ExTester downloads are deleted once they have been unpacked, which keeps roughly 350 MB per entry off disk; ExTester only reads an archive when it is about to download, and it skips the download entirely once the unpacked binaries report a matching version.

Windows CI persists only the Windows tool groups matching
`.git/aspire-extension-e2e-cache/v*/win32-x64` with `actions/cache`, excluding
the sibling mutable `nuget-packages/<shard>` state.
The exact key includes the RID and hashes of the runner, cache implementation, and lockfile;
there are no fallback restore keys. Restored entries undergo runner validation, and misses
retain bounded download retries. Linux CI and local runs are unchanged.

[GitHub's branch-scoped cache](https://github.com/actions/cache/blob/55cc8345863c7cc4c66a329aec7e433d2d1c52a9/README.md#cache-scopes)
is saved only after a successful job; fork PRs may restore without permission to save.
Concurrent cold shards can still download independently.

To validate CI persistence on a writable ref:

1. Run a Windows shard with an unused key; confirm `Extension E2E download cache populated` and a successful cache save.
2. Repeat with unchanged key inputs; confirm action restore, `Extension E2E download cache hit`, and no VS Code or ChromeDriver download.

A local archive round-trip checks the runner's restored-entry path, not GitHub's restore/save orchestration.

Some extension E2E tests intentionally cover bugs fixed by the current repo-built CLI. When running the extension suite against an older published CLI to check backward compatibility, set `ASPIRE_EXTENSION_E2E_SKIP_CURRENT_CLI_REGRESSIONS=true` so those current-CLI-only regressions are skipped instead of failing on the older CLI bug.

The suite can be sharded by running separate VS Code windows/processes, which is how CI keeps the long UI paths parallel instead of relying on Mocha-level parallelism inside one extension host:

```bash
ASPIRE_EXTENSION_E2E_SHARD=command-palette ASPIRE_EXTENSION_E2E_SPEC=out/test-e2e/test-e2e/commandPalette.e2e.test.js ASPIRE_EXTENSION_E2E_CLI_PATH=/path/to/aspire corepack yarn test:e2e
ASPIRE_EXTENSION_E2E_SHARD=settings-files ASPIRE_EXTENSION_E2E_SPEC=out/test-e2e/test-e2e/settingsFiles.e2e.test.js ASPIRE_EXTENSION_E2E_CLI_PATH=/path/to/aspire corepack yarn test:e2e
ASPIRE_EXTENSION_E2E_SHARD=discovery-configuration ASPIRE_EXTENSION_E2E_SPEC=out/test-e2e/test-e2e/discoveryConfiguration.e2e.test.js ASPIRE_EXTENSION_E2E_CLI_PATH=/path/to/aspire corepack yarn test:e2e
ASPIRE_EXTENSION_E2E_SHARD=dynamic-debug-configuration ASPIRE_EXTENSION_E2E_SPEC=out/test-e2e/test-e2e/dynamicDebugConfiguration.e2e.test.js ASPIRE_EXTENSION_E2E_CLI_PATH=/path/to/aspire corepack yarn test:e2e
ASPIRE_EXTENSION_E2E_SHARD=apphost-tree ASPIRE_EXTENSION_E2E_SPEC=out/test-e2e/test-e2e/appHostTree.e2e.test.js ASPIRE_EXTENSION_E2E_CLI_PATH=/path/to/aspire corepack yarn test:e2e
ASPIRE_EXTENSION_E2E_SHARD=tree-actions ASPIRE_EXTENSION_E2E_SPEC=out/test-e2e/test-e2e/treeActions.e2e.test.js ASPIRE_EXTENSION_E2E_CLI_PATH=/path/to/aspire corepack yarn test:e2e
ASPIRE_EXTENSION_E2E_SHARD=debug-dashboard ASPIRE_EXTENSION_E2E_SPEC=out/test-e2e/test-e2e/debugDashboard.e2e.test.js ASPIRE_EXTENSION_E2E_CLI_PATH=/path/to/aspire corepack yarn test:e2e
ASPIRE_EXTENSION_E2E_SHARD=zero-to-running ASPIRE_EXTENSION_E2E_SPEC=out/test-e2e/test-e2e/zeroToRunning.e2e.test.js ASPIRE_EXTENSION_E2E_CLI_PATH=/path/to/aspire corepack yarn test:e2e
ASPIRE_EXTENSION_E2E_SHARD=package-surface ASPIRE_EXTENSION_E2E_SPEC=out/test-e2e/test-e2e/packageSurface.e2e.test.js ASPIRE_EXTENSION_E2E_CLI_PATH=/path/to/aspire corepack yarn test:e2e
ASPIRE_EXTENSION_E2E_SHARD=edge-cases ASPIRE_EXTENSION_E2E_SPEC=out/test-e2e/test-e2e/edgeCases.e2e.test.js ASPIRE_EXTENSION_E2E_CLI_PATH=/path/to/aspire corepack yarn test:e2e
ASPIRE_EXTENSION_E2E_ENABLE_AZURE_FUNCTIONS=true ASPIRE_EXTENSION_E2E_INSTALL_AZURE_FUNCTIONS_VSIX=true ASPIRE_EXTENSION_E2E_DOTNET_RUNTIME_VSIX=/path/to/vscode-dotnet-runtime.vsix ASPIRE_EXTENSION_E2E_CSHARP_VSIX=/path/to/vscode-csharp.vsix ASPIRE_EXTENSION_E2E_AZURE_RESOURCE_GROUPS_VSIX=/path/to/vscode-azureresourcegroups.vsix ASPIRE_EXTENSION_E2E_AZURE_FUNCTIONS_VSIX=/path/to/vscode-azurefunctions.vsix ASPIRE_EXTENSION_E2E_SHARD=azure-functions ASPIRE_EXTENSION_E2E_SPEC=out/test-e2e/test-e2e/azureFunctions.e2e.test.js ASPIRE_EXTENSION_E2E_CLI_PATH=/path/to/aspire corepack yarn test:e2e
ASPIRE_EXTENSION_E2E_ENABLE_WINUI=true ASPIRE_EXTENSION_E2E_DOTNET_RUNTIME_VSIX=/path/to/vscode-dotnet-runtime.vsix ASPIRE_EXTENSION_E2E_CSHARP_VSIX=/path/to/vscode-csharp-win32-x64.vsix ASPIRE_EXTENSION_E2E_SHARD=winui-debug ASPIRE_EXTENSION_E2E_SPEC=out/test-e2e/test-e2e/winUiDebug.e2e.test.js ASPIRE_EXTENSION_E2E_CLI_PATH=/path/to/aspire corepack yarn test:e2e
```

#### Blazor WebAssembly browser debugger E2E

Run the managed browser debugger proof with platform-specific .NET Install Tool and C# VSIX files:

```bash
ASPIRE_EXTENSION_E2E_SHARD=browser-debugger \
ASPIRE_EXTENSION_E2E_SPEC=out/test-e2e/test-e2e/browserDebugger.e2e.test.js \
ASPIRE_EXTENSION_E2E_DOTNET_RUNTIME_VSIX="$DOTNET_RUNTIME_VSIX" \
ASPIRE_EXTENSION_E2E_CSHARP_VSIX="$CSHARP_VSIX" \
corepack yarn test:e2e
```

Linux exercises Chrome, while Windows exercises Edge. The shard generates standalone, hosted-global, and hosted-per-page `net11.0` fixtures. Both VSIX files must match the current platform, and C# must be 2.145.15-prerelease or newer.

Missing and outdated C# checks send their expected localized diagnostic to the test bridge. The bridge compares it to the thrown message inside the extension host and fails if the message differs or configuration unexpectedly succeeds; raw errors and stacks remain out of exported test state.

Before starting the AppHost, the shard awaits C# activation, which installs its runtime dependencies, and checks that `VSWebAssemblyBridge` is present. It does not wait for language-server project import to check this runtime component. If the component is missing, setup reloads the isolated extension host to let C# reacquire and validate it, with at most three activation attempts. Other activation errors fail immediately, and a component that remains missing fails setup explicitly instead of falling back to the legacy proxy. The managed-breakpoint scenarios themselves are never retried.

Each managed proof uses a separate browser profile under the test run's temporary root. A browser lock left by another scenario therefore cannot block its launch. Profiles are removed by the runner after VS Code exits and are not included in uploaded diagnostics; the breakpoint, debug-session shutdown, and command-reset assertions still have to pass.

The Windows shard launches VS Code with `__COMPAT_LAYER=DetectorsAppHealth` to cover [Edge's compatibility-layer relaunch](https://github.com/microsoft/aspire/issues/20151). The extension explicitly unsets this variable only in Edge's browser-launch environment so js-debug can track the original browser process through managed breakpoint discovery.

The browser debugger fixtures target the .NET version pinned by the repository's `global.json`. Their NuGet sources must include the matching daily feed because the standalone Blazor gateway is acquired as a .NET tool at run time.

The browser debugger fixture requests the AppHost SDK version of `Aspire.Hosting.Blazor` when it finds an exact local match. If release branding leaves Blazor prerelease while stabilizing the SDK, the runner looks for a same-patch fallback directly in the first local package directory containing that SDK version, with repository artifacts preceding cached hives. For a prerelease SDK, the runner always requests the SDK version.

The E2E workflow and PR installer stage a build's packages together in a flat hive directory. Unrelated hives cannot supply the fallback. PR builds version every package with the same `-pr.*` suffix as the SDK, so a same-patch `-pr.*` package is never used as the fallback, even when a stale one sits beside the SDK.

If the runner finds no eligible companion, it still requests the AppHost SDK version. The generated `PackageReference` uses a [bare version, which NuGet treats as an inclusive minimum](https://learn.microsoft.com/en-us/nuget/concepts/package-versioning#version-ranges), not an exact pin. If the requested version is unavailable, restore can resolve a higher compatible version from a configured source.

Both Azure Functions shards require Azure Functions Core Tools v4 (`func`) on `PATH`, plus the real .NET Install Tool and C# extensions because they debug the generated C# AppHost. The .NET Functions shard additionally installs Azure Resource Groups and Azure Functions into the isolated VS Code instance, generates a dedicated HTTPS certificate with shell-sensitive arguments, and activates the Azure Functions extension so it registers its `func` task definition and listeners. Aspire then creates and runs a registered `func: host start` task for the generated .NET isolated Functions resource; the shard probes its HTTPS endpoint and verifies that stopping the Aspire resource ends the same VS Code task.

On Windows, the Core Tools prerequisite probe supports the official archive's `func.exe` and falls back to npm's `func.cmd` shim only when the executable is absent. A broken or inaccessible native installation remains an error rather than silently selecting another installation.

The current-build .NET Functions fixture uses the path-based `AddDotnetAzureFunction(name, projectPath)` entry point (exported as `addDotnetAzureFunction` for TypeScript AppHosts) and a plain `Microsoft.NET.Sdk` AppHost with matching AppHost, Dotnet, and Functions package versions. The generated C# AppHost defaults to Release, which its builder publishes through `AppHost:BuildConfiguration`; coordinated builds and Functions IDE metadata consume that same key. Guest AppHosts leave it unset instead of inheriting the prebuilt server's configuration. Portable, unoptimized symbols keep the AppHost breakpoint reliable. Both scenarios read the actual running AppHost's configuration witness, so a CLI global Debug override cannot pass just because the project file says Release. The Functions Release/custom-output build probe records each non-design-time build, while an HTTP endpoint reports the assembly's build context and runtime environment. The synthetic PFX password contains an apostrophe, a backslash, and an embedded double quote; the launch profile CRT-serializes these values before JSON escaping. A reserved CORS origin is configured only in project `RunArguments`, and actual HTTPS response headers must allow it both initially and after restarting the resource. The NoDebug scenario also checks that Aspire builds once, the extension does not rebuild or leak build-only settings, and stopping/starting the resource owns a fresh task without rebuilding. The Debug scenario requires a real `coreclr` attachment to the isolated worker, a matching HTTP-handler source breakpoint, and worker/task shutdown. The fixture retains Worker SDK `2.0.7`; this migration does not update Functions dependencies.

The current-build shard also temporarily changes the Functions fixture to two replicas and adds a test-owned fixed public port to its HTTPS launch profile. It requires both registered Functions tasks and resource instances to run, verifies the public HTTPS port and one coordinated build, and checks both task processes exit when the AppHost stops. The fixture source and profile are restored before the Debug scenario.

Set `ASPIRE_EXTENSION_E2E_SKIP_CURRENT_CLI_REGRESSIONS=true` when testing older published packages. That selects the existing `AddAzureFunctionsProject`/AppHost-SDK fixture and skips V2 build-context assertions and the V2-only replica scenario, while retaining the real legacy NoDebug and Debug scenarios. `e2eLaunchProfile.test.ts` checks generated fixture contents; those source/writer checks are not runtime evidence. Run the Functions E2E shard with freshly built packages and an isolated package cache to validate the actual hosting-to-extension contract.

Both `azure-functions` and `azure-functions-with-external-build.v1` are advertised and registered only when the C# and Azure Functions extensions are installed. They share Core Tools tasks, JSON worker-PID discovery, and coreclr attach orchestration. Old hosting packages still use `azure-functions` and always build in the extension. New hosting packages negotiate the Functions-specific external-build capability independently of ordinary `project-with-external-build.v1`. Without that capability, the legacy Functions launcher supports only Debug builds without build-only environment settings; unsupported customization fails before launch. The generic `project` fallback retains the coordinated prebuild and forwards the requested configuration. Actual Visual Studio support for the new contract is separate from this extension.

Launch configurations for externally built output (`project-with-external-build.v1` and `azure-functions-with-external-build.v1`) list inherited environment variables in `build_environment_suppress`, currently `MSBuildSDKsPath`, `MSBuildExtensionsPath`, and `MSBUILD_EXE_PATH`. The extension advertises `build-environment-suppress.v1`, which promises that `DotNetService` removes the listed names before it starts `dotnet` to evaluate, build, or query (`run-api`) a resource's output, and then applies `build_environment`, so it evaluates the build's output with the same SDK targets. The AppHost runs its coordinated builds without these variables only when no IDE is attached, when the AppHost runs under the .NET SDK's `dotnet watch`, or when the IDE advertises that capability. Older extensions don't advertise it, so their sessions' builds keep inheriting the variables and match those extensions' own evaluation. Hosts that predate the field leave it out because their build inherited the environment, so nothing is suppressed for them. An invalid value is ignored with a warning in the extension log. Two paths keep VS Code's environment, which are known limitations that the Aspire.Hosting.Dotnet README describes: attaching to a resource that is already running has no launch configuration, and a file-based app whose default launch profile is an `Executable` profile, launched with launch profiles disabled or with another profile, starts `dotnet run --file` through the debug adapter without `DotNetService`, so the listed names aren't removed for it.

For a source-built CLI without an embedded runtime payload, set process-scoped `AspireCliBundlePath` and `ASPIRE_LAYOUT_PATH` to an existing runtime layout. The runner validates its DCP, dashboard, managed, terminal-host, and AppHost-server executables instead of invoking the unavailable `setup` command. This keeps the current CLI and local hosting packages under test; record the supplied runtime asset version separately. The run's `ASPIRE_HOME`, VS Code profile, and package cache remain isolated.

The separate `azure-functions-node` shard runs `azureFunctionsNode.e2e.test.ts`, which uses a dependency-free Node v3 HTTP Functions fixture and the source-built hosting integration to verify Core Tools startup, a real `pwa-node` inspector attachment, an HTTP-handler breakpoint with a matching source stack frame, and task/process/inspector cleanup. It does not install the Azure Resource Groups or Azure Functions extensions because the Node worker attaches directly through VS Code's built-in JavaScript debugger. With Core Tools on `PATH`, run that proof using:

```bash
ASPIRE_EXTENSION_E2E_ENABLE_AZURE_FUNCTIONS=true \
ASPIRE_EXTENSION_E2E_DOTNET_RUNTIME_VSIX=/path/to/vscode-dotnet-runtime.vsix \
ASPIRE_EXTENSION_E2E_CSHARP_VSIX=/path/to/vscode-csharp.vsix \
ASPIRE_EXTENSION_E2E_SHARD=azure-functions-node \
ASPIRE_EXTENSION_E2E_SPEC=out/test-e2e/test-e2e/azureFunctionsNode.e2e.test.js \
ASPIRE_EXTENSION_E2E_CLI_PATH=/path/to/aspire \
corepack yarn test:e2e
```

CI runs both shards on Linux with pinned, checksum-verified copies of Core Tools 4.17.0, .NET Install Tool 3.1.0, and C# 2.148.23 for Linux x64. Only the .NET Functions shard also installs Azure Resource Groups 0.12.7 and Azure Functions 1.22.0.

The offline E2E settings disable Go's language server. The pinned Go extension otherwise [awaits installation of `gopls` during activation](https://github.com/golang/vscode-go/blob/v0.56.0/extension/src/goMain.ts#L138) before registering its debug adapter, which can block resource startup and shutdown. The resource-debug scenarios exercise real .NET and Go debuggers without requiring language-server features.

The `winui-debug` shard is Windows-only. It installs pinned .NET Install Tool and C# VSIX files into the offline VS Code instance, generates a self-contained unpackaged WinUI project, and debugs it as an Aspire project resource. The fixture puts design-time intermediate outputs under `obj\design-time\` while keeping normal build outputs and NuGet restore assets at their standard paths. This separates the XAML compiler's JSON inputs, generated code, and saved state even when the C# language server reloads the project during Aspire's build. Waiting for initial project-load completion alone cannot prevent those later reloads from racing the real build. Before starting Aspire, the shard verifies that the C# definition provider resolves the XAML-generated `InitializeComponent` method from the isolated design-time directory. The app then writes a readiness marker from `Application.OnLaunched`; reaching that marker proves WinUI passed the `Application.Start` failure point covered by the regression. Dependabot does not update the raw Marketplace VSIX URLs or checksums. Treat them as regression inputs rather than current-version dependencies: rebaseline them manually only when VS Code compatibility requires it or the fixture is deliberately moved, and before changing the C# version verify that the old `TargetPath` launch still reproduces [the original crash](https://github.com/microsoft/aspire/issues/19091) while the `RunCommand` launch passes.

`ASPIRE_EXTENSION_E2E_SPEC` accepts either one compiled spec path or a glob, so local runs can target one spec or a small subset without editing the test runner:

```bash
corepack yarn compile-e2e
ASPIRE_EXTENSION_E2E_SHARD=debug-dashboard-local ASPIRE_EXTENSION_E2E_SPEC=out/test-e2e/test-e2e/debugDashboard.e2e.test.js ASPIRE_EXTENSION_E2E_CLI_PATH=/path/to/aspire corepack yarn test:e2e
ASPIRE_EXTENSION_E2E_SHARD=fast-subset ASPIRE_EXTENSION_E2E_SPEC='out/test-e2e/test-e2e/{commandPalette,settingsFiles}.e2e.test.js' ASPIRE_EXTENSION_E2E_CLI_PATH=/path/to/aspire corepack yarn test:e2e
ASPIRE_EXTENSION_E2E_SHARD=tree-subset ASPIRE_EXTENSION_E2E_SPEC='out/test-e2e/test-e2e/*Tree.e2e.test.js' ASPIRE_EXTENSION_E2E_CLI_PATH=/path/to/aspire corepack yarn test:e2e
```

Windows spec paths are normalized to forward-slash globs before ExTester consumes them. A successful process exit without a completed passing test is a blocking harness failure, including empty and all-skipped runs; it is never an advisory pass.

The runner disables VS Code updates at process startup, before the test settings are loaded. This keeps the pinned cached application immutable; on macOS, an automatic update can otherwise replace the app while a run is using it and invalidate ExTester's executable path.

The current shards cover command palette and terminal routing, settings-file creation/opening with an isolated Aspire home, workspace AppHost discovery/configuration changes, remembered multi-root dynamic debug configuration selection, AppHost run/stop/resource rendering, tree action commands for copy/open/log/resource operations, debug/dashboard lifecycle, unpackaged WinUI resource debugging, Azure Functions HTTPS startup and termination through the real Functions extension, a zero-to-running flow that routes the Aspire new/add terminal commands, creates a C# AppHost through the CLI, adds an integration package, registers a source breakpoint, and debugs the generated AppHost, the `package.json` contribution surface including exact activation events, command registration, menu/view/settings inventory, JSON validation, walkthrough command registration, CodeLens routing, and debug launch command routing, plus negative-path edge cases for invalid control payloads, missing tree targets, CLI-independent settings commands, and launch-state cleanup.

Diagnostics are left under `extension/.test-results`, `extension/.test-storage`, and `extension/.test-workspaces`, with shard-specific subdirectories when `ASPIRE_EXTENSION_E2E_SHARD` is set. The runner sets `ASPIRE_HOME` to an isolated per-run directory so settings-file failures do not touch or depend on the real user profile. Before cleanup it collects explicit diagnostic inputs: Aspire logs, `cache/apphost-info` metadata (excluding CLI leases), global `aspire.config.json`, VS Code logs/settings and screenshots, workspace `.aspire/logs`, current/legacy workspace settings, selected generated E2E project sources, and the WinUI readiness marker. It does not traverse Dashboard persistence, other Aspire-home caches/packages, workspace `.aspire/integrations` or generated SDK caches, or active Crashpad metrics. These diagnostic folders are ignored by git; `extension-e2e-tests.yml` uploads the prepared directories without a second file-selection allowlist.

Each source and file is attempted independently, and text is redacted before being written into the diagnostic folders. A copy or redaction failure remains a cleanup failure even if the tests passed, but does not prevent collecting the remaining diagnostics. Missing optional sources are allowed; files disappearing during traversal and unsupported file types such as symlinks are reported rather than silently ignored.

Linux CI shards also record the Xvfb display with `ffmpeg`. The default workflow mode is `ASPIRE_EXTENSION_E2E_RECORDING_MODE=always`, which keeps and uploads `extension/.test-recordings/<shard>/*.mp4` for both successful and failing Linux shards. Set `ASPIRE_EXTENSION_E2E_RECORDING_MODE=failure` when you only want failed-run videos, or `off` to disable recording. The default capture size is `1280x1024`, matching the hosted Xvfb display; override with `ASPIRE_EXTENSION_E2E_RECORDING_SIZE` if you run under a larger display. Recording is intentionally Linux-only because the Windows E2E jobs do not run under Xvfb and hosted desktop capture is less reliable.

E2E tests should avoid fixed sleeps for readiness. Prefer the observation state written by the extension test bridge, ExTester wait APIs, unique generated workspaces, explicit per-phase timeouts, and cleanup through `aspire stop --apphost`. This is intentionally stricter than a normal smoke test because the suite runs a real VS Code, CLI, AppHost, terminal, and dashboard path. See https://github.com/microsoft/aspire/issues/17727 for the original tracking issue.

Language-model tool tests must assert the bridge's `invocation` field before counting a call as public API coverage. `vscode.lm.invokeTool` identifies the public API; `registeredToolDirect` and `registeredToolCanceled` identify direct adapter calls that bypass it. The lifecycle suite also injects a real compiler error and checks that `aspire_explain_launch_failure` reports it after CLI-initiated shutdown.

## Localizing user-facing strings

All user-facing text must be localized:

- Strings shown from extension code: add a `vscode.l10n.t` call to `src/loc/strings.ts`. Use the object form, `vscode.l10n.t({ message, args, comment })`, to give translators a note, and keep the comment on one line.
- `package.json` contribution strings (command titles, setting descriptions, …): use a `%placeholder%` key defined in `package.nls.json`.

`yarn lint` checks VS Code notifications, prompts, and related UI calls for hardcoded text, and for
error text such as `error.message` shown without a localized sentence around it. If you add a helper
that passes its arguments on to a notification or prompt, add it to `promptWrappers` in
`eslint.config.mjs` so its callers are checked too. Lint also checks for missing manifest labels and
unused manifest keys in `package.nls.json`. Existing
findings are listed in `scripts/localization-lint-baseline.json`; remove an entry when you fix it
rather than adding new exceptions.

A new `vscode.l10n.t` call, a call whose English message changed, and a new or changed `package.nls.json`
entry also need a translator note, except keys used by top-level `package.json` fields, which stay plain
strings. Changing only a call's arguments doesn't need one, and adding a note to an already translated
runtime string changes its key, so leave existing notes alone unless the string needs retranslating. CI checks this on pull requests; see [Translator notes](../docs/contributing.md#translator-notes) for the format and the local command.

After editing `package.nls.json` or `strings.ts`, run `yarn run localize` and commit the generated catalog
changes. `loc/aspire-vscode.xliff` is the English reference. It has a `package` section exported from
`package.nls.json` and a `bundle` section exported from the `vscode.l10n.t` calls into `l10n/bundle.l10n.json`.
Each `loc/xlf/aspire-vscode.<locale>.xlf` carries the same English sources so OneLoc can seed its input
from any locale. New units have no translation. A `package` translation whose English changed is kept and
marked for review. A runtime string is keyed by its English text and comment, so changing either creates a
new unit and drops the old translation. Edit a runtime comment on purpose when you want a string
retranslated, and avoid casual comment edits that would throw away a good translation. OneLoc returns the
translated `.xlf` files, which the build imports into `package.nls.<language>.json` and
`l10n/bundle.l10n.<language>.json`. Don't hand-edit the generated catalogs, the JSON, or the translations in
the locale `.xlf` files; the next OneLoc handback overwrites them.

## Updating dependency overrides

The extension is built with **yarn**, pinned to the version recorded in `packageManager` of `package.json`. `package.json` uses `resolutions` for transitive dependency pins and `yarn.lock` is the authoritative lockfile.

When pinning a transitive dependency (e.g. to address a security advisory), add the pin to `resolutions` and regenerate `yarn.lock` in the same change:

```bash
corepack yarn install
```

The build rejects public registry URLs in `yarn.lock`; ensure regenerated entries resolve through the `dotnet-public-npm` feed (public, so no credentials are needed to consume it).

> **Check feed availability before pinning a just-published version.** `dotnet-public-npm` mirrors npmjs on a lag, and package metadata can appear before its tarball is anonymously available. CI then fails at `yarn install --frozen-lockfile`; for example:
>
> ```text
> error Error: https://pkgs.dev.azure.com/dnceng/public/_packaging/dotnet-public-npm/npm/registry/vscode-extension-tester/-/vscode-extension-tester-8.24.0.tgz: Request failed "401 Unauthorized"
> ```
>
> This is easy to miss locally, because a global `.npmrc` pointing at another registry lets `yarn install` succeed on your machine while the rewritten `yarn.lock` URL remains unavailable to anonymous CI. The options are to wait or to pin a version the approved feed already serves anonymously. Check the whole set of new `resolved` URLs, since a bump also drags in transitive dependencies published at the same time:
>
> ```bash
> git diff origin/main -- yarn.lock | grep '^+.*resolved "' | sed 's/^+ *resolved "//; s/".*$//' | sort -u \
>   | while read -r url; do echo "$(curl -s -o /dev/null -w '%{http_code}' "$url")  $url"; done
> ```
>
> Only `303` confirms that the tarball is anonymously available and safe to pin. `401` means it is unavailable to anonymous consumers; treat any other status as inconclusive rather than assuming the package is ready.
>
> Pinning back to the previous release is not automatically a neutral fallback for `vscode-extension-tester`, because consecutive releases can declare disjoint VS Code ranges. Compare the `supportedVersions` field of both candidates before downgrading — 8.23.0 declares `1.109.5`–`1.111.0` while 8.24.0 declares `1.129.1`–`1.131.0`, so reverting the pin while using `min`/`max` would move the alias backwards. If the approved feed does not anonymously serve the newer package yet, keep the available dependency and use a concrete VS Code default until the package can be safely updated:
>
> ```bash
> npm view vscode-extension-tester@8.24.0 supportedVersions
> ```

## Updating the Yarn version

Edit the `"packageManager": "yarn@x.y.z"` field in `extension/package.json`. The next `build.sh` / `build.ps1` run seeds Corepack's cache with that version before calling `corepack yarn …`. No further changes are required in `build.sh`, `build.ps1`, or `extension/Extension.proj`.

> **npm mirror note.** `.npmrc` and the build scripts' `NPM_REGISTRY` route npm downloads through the dnceng `dotnet-public-npm` Azure Artifacts feed. Anonymous reads of cached versions work without credentials, covering everything pinned in `yarn.lock`. Exception: the *first* request for a never-cached version triggers a pull-through fetch that fails with HTTP 401 (subsequent reads succeed). This only affects maintainers bumping the pinned Corepack or Yarn version; pre-seed with credentials via `npm install --global --registry https://pkgs.dev.azure.com/dnceng/public/_packaging/dotnet-public-npm/npm/registry/ corepack@<version>` or `npm pack --registry https://pkgs.dev.azure.com/dnceng/public/_packaging/dotnet-public-npm/npm/registry/ yarn@<version>`. Don't point `COREPACK_NPM_REGISTRY` at this feed for Yarn: Corepack requests the `/<package>/<version>` route, which Azure Artifacts returns 404 for even when the package exists.

## Troubleshooting

### `EACCES` from `npm install --global` on Linux/macOS

The build scripts run `npm install --global corepack@<version>` to pin the Corepack version. On systems where Node.js is installed from a package manager (apt, yum, the official `.pkg`), the npm global prefix is typically `/usr/lib/node_modules` or `/usr/local/lib/node_modules`, which is root-owned. The install will fail with `EACCES`. The cleanest fix is to use a Node version manager that puts the npm prefix in your home directory:

- [`nvm`](https://github.com/nvm-sh/nvm) — installs Node and configures the npm prefix automatically.
- [`fnm`](https://github.com/Schniz/fnm), [`asdf`](https://asdf-vm.com/), [`volta`](https://volta.sh/) — same idea, different tradeoffs.

Alternatively, point npm at a user-writable prefix without changing your Node install:

```bash
mkdir -p ~/.npm-global
npm config set prefix ~/.npm-global
export PATH="$HOME/.npm-global/bin:$PATH"   # add to ~/.bashrc or ~/.zshrc
```

### `corepack version mismatch` from `build.sh` / `build.ps1`

This means the `corepack` resolved from `PATH` is not the one we just installed via `npm install -g`. Most often the system Node install (`/usr/bin/corepack`, `%ProgramFiles%\nodejs\corepack.cmd`) is sitting in front of the npm global bin directory. On Windows, ensure `%APPDATA%\npm` comes before `%ProgramFiles%\nodejs` on `PATH`. On Linux/macOS, follow the `EACCES` remediation above and the npm prefix will be on `PATH` ahead of the system Node directory.
