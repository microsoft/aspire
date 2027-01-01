# Project V2 stage 1 - .NET language integration and Aspire watch

Reviewed against `main` commit `865f72b830` and the watch spike [#21821][spike] (head `7b7aec0b66`) on
**2026-11-29**; PR 1 (W1-W4) was re-checked against `main` commit `b2cd7e4f72` on **2026-12-07**, and PR 2
(W5-W8) against `main` commit `371d3b47d1` on **2026-12-11**. The .NET
language integration foundation is on `main` (Appendix A). **Watch is implemented
only in the spike**; PR 2 adds its building blocks, unused until PR 3 and PR 4 (section 2).
The spike is a ~40,000-line exploration that will not merge as is; it is the
**reference implementation and behavioral baseline** for the pull requests in section 5, which re-land
the feature in reviewable pieces. Statements about the spike describe its head commit; they are not a
fresh execution of every check it reports.

## 1. Goal and motivation

Project V2 makes a C# program an ordinary language-integrated Aspire resource, rather than coupling its
build and launch to a C# AppHost's project-reference graph and generated `Projects.*` metadata. Services
are added **by path**, just as Go, Python, and JavaScript services are. The language integration package
owns how its services run and watch; the same model works from C# and polyglot AppHosts.

The broader [Project V2 vision][vision] must remain possible as this vertical slice is implemented:

- **Programmatic build and launch configuration:** integration defaults and AppHost overrides can
  influence builds, launch/debug behavior, and deployment.
- **Reliable watch:** service edits and shared-library edits update the affected services, with the
  watch infrastructure automatically managed as system resources.
- **Partial runs:** select resources, compute their dependency closure, build that closure efficiently,
  and allow additional resources to start on demand.
- **Persistent execution:** services can survive an AppHost shutdown and be adopted by a later run.
- **Container execution:** a project can run in a container instead of as a local OS process, potentially
  initially limited to SDK-container-publishable programs.
- **Debugging:** preserve non-watch F5/startup debugging and attachment; investigate combinations with
  watch without assuming that watch itself supplies a debugger.
- **Explicit event/callback contracts:** define ordering, concurrency, cardinality, and which callbacks
  may execute during dependency analysis even for resources that will not run.
- **Orthogonal capabilities:** do not unnecessarily prevent combinations such as partial, persistent,
  watched runs.
- **No major capability take-backs:** preserve publishing and top-tier framework support, including
  Blazor and Azure Functions, before claiming the full migration complete.

This plan delivers the initial vertical slice:

1. **`Aspire.Hosting.Dotnet` and `DotnetProjectResource : ExecutableResource`**, with
   `AddDotnetProject` / polyglot `addDotnetProject`, publishing, and default-template adoption.
   **Delivered** (Appendix A).
2. **Coordinated initial builds**, followed by launches from the selected build output. **Delivered.**
   Unwatched services move to `dotnet run` launches when `dotnet run` can keep their environment out of MSBuild
   evaluation (D57, U21).
3. **Watch** (sections 3-5):
   - compatible C# `AddDotnetProject` services are hot reloaded **by default** in developer runs (D21), from
     C# and polyglot AppHosts, with AppHost-owned opt-out, per-resource overrides, and a per-run switch
     (`--no-watch`, D22, D30);
   - **AppHost-edit watching** is opt-in (`features.defaultWatchEnabled`, D31): a compatible project-based C#
     AppHost is reconstructed after edits (built after default-on resource watching ships, D20), and
     managed-server polyglot AppHosts keep their language-native AppHost watching.

   Implemented only in the spike; re-landed by the pull requests in section 5.

Partial-run selection, complete persistent/container-execution support, watch-under-debugger, Blazor
gateway and Azure Functions watching, and an events/callbacks redesign remain broader-roadmap work
(section 9), not delivery promises of this slice.

## 2. Status and baseline

| Area | `main` | Spike [#21821][spike] |
|---|---|---|
| Package, resource, polyglot export, publishing, templates (Appendix A) | Delivered | Unchanged |
| Coordinated builds, IDE launch parity, `WithBuildEnvironment` | Delivered | Extended with the watch build handoff |
| `RunConfiguration.WatchEnabled` (`ASPIREWATCH001`) | Delivered, default `false` | Default `true` in Run mode; `DistributedApplicationOptions.DefaultResourceWatchEnabled` |
| Watcher payloads, resolver, runtime checks | PR 2 (W6): two payloads (10.0.405, 11.0.101), packed only with `IncludeDotnetWatchPayloads=true` (CI builds; official packages from PR 5); resolver and runtime checks, not used yet | Two bundled payloads (10.0.403, 11.0.100) |
| WatchHost, SDK-bound evaluation adapter, project graph | PR 2 (W5, W8): built, tested, and packed with the payloads; not used yet | Implemented; validated on Linux only |
| Watch end-to-end tests | PR 2 (W7): process-driven harness and the `payload` scenario | Linux-only Python verifier |
| Service watching (coordinator, preflight, lifecycle commands) | None | Implemented; validated on Linux only |
| Generic core hooks (lifecycle override, snapshot projection, pending-start cancellation, ...) | None | Implemented; experimental; no API review |
| `aspire run --watch` and C# AppHost generations | None. `features.defaultWatchEnabled` runs a project-based C# AppHost under the SDK's `dotnet watch`, which launches and hot reloads only projects in the AppHost's `ProjectReference` graph (in practice `AddProject<T>`); path-based services the AppHost does not reference, including template `AddDotnetProject` services, fail to start ([#20997][aspire-20997]); see DQ-8 | Implemented; legacy path retired |
| CTRL+R reload and watch coverage reporting | None | Implemented |
| Windows and macOS end-to-end validation | n/a | **Not done** |
| Threat model, API review, performance measurement, aspire.dev docs | n/a | **Not done** |

The spike adds about 39,600 lines: `Aspire.Hosting.Dotnet` and WatchHost source 9.1k and tests 7.3k;
`Aspire.Cli` source 2.5k, resources 3.1k (2.65k of them generated XLF) and tests 4.5k; CLI end-to-end tests
3.6k; core `Aspire.Hosting`, RemoteHost, and Dashboard source 1.8k and tests 2.7k, plus 2.4k of per-language
code-generation snapshots; playground 2.0k. Two files dominate: `DotnetWatchCoordinator.cs` (3,823 lines; its
`WatchServer` class alone is about 2,200 lines under six locks) and `DotnetWatchPreflightTests.cs` (2,034
lines).

## 3. Decisions

These decisions come from the spike and its review discussion. In this plan, the *owner* is the feature owner
who opened the spike and reviewed it (@davidfowl), and the *requester* is the developer driving watch and
this plan (@karolz-ms); both committed to the spike. **Status** says how settled each decision is:
*Delivered* (on `main`); *Agreed* (an explicit owner or requester statement in the spike discussion or in this
plan's decision review, or a
requester-approved decision of the original plan); or *Baseline* (the spike's choice without such a
statement; a design decision in section 4 can change it).

| ID | Decision | Source | Status |
|---|---|---|---|
| D1 | **The .NET language integration is `Aspire.Hosting.Dotnet`**, a peer of the other language packages, not a special project category in core. | Original plan | Delivered |
| D2 | **Project V2 uses `DotnetProjectResource : ExecutableResource`.** Core retains `ProjectResource` and `AddProject<T>`, now deprecated ([#21360][aspire-21360]); existing calls are not silently redirected to V2. | Original plan | Delivered |
| D3 | **Compatible `AddDotnetProject` resources are hot reloaded by default in Run mode ("resource watching"), and the AppHost decides.** Resolution order (D23): a resource's own `WithWatch(bool)` (the last call wins; `WithWatch(true)` makes watching a requirement), then the per-run switch (D22), which can only turn the default off and beats every configuration source, then the `AppHost:Run:DefaultResourceWatchEnabled` setting (D32) from any configuration source, then `DistributedApplicationOptions.DefaultResourceWatchEnabled` (code, polyglot `defaultResourceWatchEnabled`), then the built-in default (D21). A plain `dotnet run` of the AppHost behaves like `aspire run`. | Owner requirements in the [spike review][spike-review]: "always watch the dotnet projects inside the apphost", with opt-in/out "in the apphost itself"; `142ace962d` | Agreed (scope: D21; per-run switch: D22; order: D23; names: D32; API shape: D36) |
| D4 | **AppHost-edit watching is turned on by `features.defaultWatchEnabled` (D31), and `--no-watch` turns it off for one run (D30).** Project-based C# AppHosts are rebuilt and replaced by the CLI (D29); managed-server polyglot AppHosts use language-native AppHost watching; native protocol-v2 servers are not AppHost-watched (they warn once), nor are file-based C# AppHosts until the CLI's direct launch supports them (D43). | `62518183a6`, `142ace962d` | Baseline, amended by D30, D31, and D43 (the C# AppHost part comes after W26: D20) |
| D5 | **Ownership split.** Core exposes run configuration and the lifecycle/state seams that integration-owned watching needs (public, D27), not watch mechanics. `Aspire.Hosting.Dotnet` owns service watching (preflight, watch groups, WatchHost, watcher resolution). The CLI owns AppHost-edit watching (the generation controller), effective selection, and terminal UX. | Original plan D5, `6952f8f86e`, `62518183a6` | Agreed (seam form: D27) |
| D6 | **Pinned watcher payloads, one per supported SDK major (10.0.405 and 11.0.101 from PR 2; the spike and this review used 10.0.403 and 11.0.100), ship inside `Aspire.Hosting.Dotnet`**, repacked under `tools/dotnet-watch/<major>/`, so no run-time download is needed; official packages carry them from PR 5 on (W16 turns on the packing gate in section 5; D18). Projects that select an unsupported SDK major run unwatched with one diagnostic. `ASPIRE_DOTNET_WATCH_TOOL_PATH` is an authoritative override; an invalid override is never ignored. Supersedes the original "acquire at watch-run time". An SDK-provided watcher (U14) is the long-term way to drop the payload (W27). | `fa0c3adb04` (owner-authored), `926bb56610`; decision review, 2026-12-01 (DQ-1, option A); pins bumped in PR 2's decision review, 2026-12-11, because 10.0.403 is affected by CVE-2026-114155 ([dotnet/sdk#57040][sdk-57040]) | Agreed (payload size: D38; runtime floor: D39; new majors: D40; removal: D41) |
| D7 | **The watcher performs the only initial build of effectively watched services.** Their `DotnetProgramBuildCompletionAnnotation` follows the current watcher's current build, as `main`'s coordinator checks the latest build attempt before every EF operation (EF commands run with `--no-build`): an EF operation waits while the current watcher's build runs, including the first build after a watcher replacement, and fails with that build's error summary (D35) if it failed, because the annotation requires build failures to propagate; a later operation succeeds once the watcher recovers. Waiting after a failure, up to a timeout, was not chosen. Hot reload changes only the running process, so the build output that EF uses lacks the changes applied since the group's last full build, which is a new watcher's initial build, for example after Rebuild (W14); the watcher replays those changes on relaunch (U5). While any hot reload attempt has happened in the group since that build, the annotation fails too, with a notice that the changes are not in the build output yet and to run Rebuild and retry; status events do not tell applied changes from attempts with nothing to apply (U4), so every attempt counts until U4's events ship. A failed initial build recovers when the source is fixed. Ordinary resources keep coordinated builds; the ones that share outputs with watched projects finish before the watcher starts, so the two builds never race. Ownership is decided in preflight, before build-plan handoff, and is never downgraded afterwards. Supersedes the original "keep the coordinated build and accept the watcher's extra build". | `2749b35d9f`, `62518183a6`; decision review, 2026-11-30 (DQ-3 part 1, option A); EF readiness amended after review of the plan, 2026-12-02 and 2026-12-03 (for hot reload changes missing from the build output, rebuilding automatically, running with a warning, or building EF into a private output tree was not chosen) | Agreed (build-context parity: D25) |
| D8 | **IDE ownership.** Real IDE-owned runs (`ASPIRE_EXTENSION_DEBUG_SESSION_ID`, `DEBUG_SESSION_*`) keep IDE build, debug, and hot reload; Aspire starts no service watchers (`WithWatch` has no effect) and does not watch C# AppHost edits. Debug-session settings that the upstream `host` command injects do not transfer ownership. Watch under a debugger is not supplied. | Original plan, `62518183a6` | Agreed (wording updated with D30) |
| D9 | **Non-watch F5 parity is required.** Capability negotiation and legacy `project` launch payloads are preserved. | Original plan | Delivered |
| D10 | **Aspire owns the service proxy and the watcher supervisor**, so service environment travels over a private pipe and secret values never appear on command lines (public certificate trust paths are the one exception, U1). The spike places both in `Aspire.Hosting.Dotnet.WatchHost` (net10.0, framework-dependent, `RollForward=Major`, run with `dotnet exec`, shipped with the payloads), so the CLI hosts neither. | Original plan D10 (private-pipe delivery); `6952f8f86e` (location); PR 2's decision review, 2026-12-10 (location kept; hosting it in the CLI bundle, re-executing the AppHost, or native per-platform executables was not chosen) | Agreed (delivery; environment fidelity: D24; location) |
| D11 | **Protocol-only observation.** Watch state comes only from status-pipe events; watcher console output never decides state. It appears in the hidden watch resource's logs, and after a failed build its error lines are also summarized (D35). Other missing information (changed files, timing, replica identity, compile errors during hot reload) is an accepted loss until upstream provides it (U4). | `aff05697f3` | Baseline, amended by D35 |
| D12 | **No raw `dotnet watch` output in the `aspire run` terminal.** The terminal prints only Aspire-authored notices (exact logger category and EventId allow-list), including for AppHost build and startup failures. Full output goes to resource logs and the CLI log file. | Owner requirement in the [spike review][spike-review]: "we dont want any dotnet watch output in aspire run"; `142ace962d` | Agreed |
| D13 | **Failure model.** An implicitly watched resource that cannot be watched (persistent lifetime, custom launch tool, `WaitForCompletion` target, a `WithTesting` resource while `aspire test` collects it, unsupported SDK major, `WithBuildEnvironment` values or a graph that fails D25's rule, unprovable build isolation, duplicate project names) runs unwatched with a notice. `WithWatch(true)` turns the same condition into a startup error. After build handoff, infrastructure failures fence and clean up the affected watch group and never silently revert it to ordinary execution. Known watcher bugs that have a workaround are documented limitations (U15), not exclusions; when such a bug makes a launch fail, Aspire's failure notice explains the workaround, because the watcher's own error may not (U15(b)). | Owner review of always-on risks ("implicit watch should exclude with a notice"); `142ace962d`, `712a2f9357`; `WithTesting` added after review of the plan, 2026-12-02; watcher bugs with a workaround kept as documented limitations after review of the plan, 2026-12-03 (a version-gated exclusion, or holding default-on until a fixed watcher ships, was not chosen); `WithBuildEnvironment` values and D25's rule added in PR 2's review of evaluation findings, 2026-12-16 | Agreed |
| D14 | **AppHost edits replace the complete AppHost generation** (v1): the CLI stops the old AppHost, its watch groups, and their children, then, once their cleanup is confirmed (D47), starts a fresh AppHost, model, and backchannel. The AppHost itself is not hot reloaded, because hot reload does not rerun model construction; the CLI detects edits itself (D29). | Requester's answer in the [spike discussion][spike-answers] ("intended for v1") | Agreed for v1 of AppHost-edit watching, built after W26 (D20; future options in section 9) |
| D15 | **Lifecycle commands of watched services.** Restart relaunches the project's running instances without a build; Rebuild replaces the watch group's watcher with a fresh one that builds from source; Start after a manual Stop or crash restarts the group; Stop of an instance that has not launched cancels its pending start; relaunches skip `WaitFor` dependencies already satisfied in the run; CTRL+R reloads what the run watches. Command results say what happened and what to do next. | `b539cc193f`, implementing owner suggestions | Agreed |
| D16 | **Watch groups.** One hidden `dotnet-watch` server resource per evaluated group (SDK scope; dedicated groups for file-based apps; `WithBuildEnvironment` projects run unwatched in v1, D25). Replicas and duplicate entry points share a group and are observed per project, not per replica. Resources whose graphs share a physical project or overlapping output folders form a component; if any member is unwatched (including legacy `AddProject<T>` resources and `AddMsTest` test projects, D48) or members need different build contexts, the whole component runs on ordinary builds, with a notice that names the shared project. A graph whose project adds references in a target is incomplete, so it counts as unknown for this rule (W11). | `6b9a29f1ee`, `712a2f9357`; decision review, 2026-12-01 (DQ-9, option A); no `WithBuildEnvironment` groups after PR 2's review of evaluation findings, 2026-12-16 (D25); graphs with references added by targets in PR 2's review of evaluation findings, 2026-12-18 | Agreed (component rule; `AddMsTest`: D48); Baseline (group shape) |
| D17 | **Legacy `AddProject` resources are not watched**; each gets a migration notice. The whole-AppHost `dotnet watch` path and per-project `DOTNET_WATCH` launches are retired. | `712a2f9357`; the requester confirmed it in review "for this V2-only coordinator scope", accepting that `AddProject` apps lose per-service hot reload | Agreed for the re-landed feature through D33 and D34 (a plain `dotnet watch` of the AppHost keeps `main`'s behavior) |
| D18 | **Delivery: seven pull requests, each leaving the product usable.** The work items of section 5 (W1-W26) land in seven PRs in dependency order, each production quality with its own tests and a reviewable size (about 10k changed lines per PR is a guideline, not a hard limit). After each PR, Aspire only gains scenarios or improves existing ones; breaking changes come only from settled decisions, and D33's window (C# AppHost edits need a restart from PR 5 until PR 7) is the one temporary take-back. Resource watching stays off by default until PR 6. PR 5 turns payload packing on in official packages together with retiring `main`'s legacy path (W16), so users can opt into V2 service watching as soon as `AddProject` hot reload leaves `aspire run`; that brings the threat model (W23) and W25's payload signing and published-package checks into PR 5. The spike is a reference, not a merge source. | This plan; decision review, 2026-12-02 (seven PRs; requester principle: "after each PR the product remains USABLE") | Agreed |
| D19 | **Until the legacy watch path is retired, V2 resources stay away from the SDK watcher's Aspire service.** When the AppHost runs under the SDK's `dotnet watch` (`DOTNET_WATCH=1` with `DEBUG_SESSION_PORT` but no `DEBUG_SESSION_INFO`), `AddDotnetProject` resources use the full coordinated build and run as ordinary processes, so template services, `WithBuildEnvironment`, and the app-wide `WithDotnetBuildEnvironment` ([#22607][aspire-22607]) work, under `aspire run` with `features.defaultWatchEnabled` and under a plain `dotnet watch` of the AppHost. `AddProject<T>` resources keep the watcher's hot reload, and other path-based `ProjectResource`s keep `main`'s behavior (D56). | Decision review, 2026-11-30 (DQ-8 short-term question, option S1); scope re-checked against `main` on 2026-12-07 | Agreed (from W16 on, it matters only for a plain `dotnet watch` of the AppHost: D33; path-based `ProjectResource`s: D56) |
| D20 | **C# AppHost-edit watching is built after default-on resource watching ships.** W18-W20 (generation replacement, D14) start after W26, so the first release covers service watching only. What C# AppHost edits do until then, and how AppHost-edit watching is turned on, is DQ-6 (D30, D31, D33). | Decision review, 2026-11-30 (DQ-6 part 1, option B) | Agreed |
| D21 | **Resource watching is on by default for developer runs only.** `aspire run`, `aspire start`, and a plain `dotnet run` of the AppHost watch by default. `Aspire.Hosting.Testing` and `aspire test` default to off, as the testing builder does for the dashboard, and tests can opt in. Test hosts change only the built-in default, so an AppHost that enables watching in code is watched in tests too (D3's order). CI is not detected: CI runs of `aspire run` or `aspire start` watch unless they opt out. | Decision review, 2026-11-30 (DQ-5, option B1) | Agreed |
| D22 | **A CLI switch turns the resource-watch default off for one run.** Resources without their own choice then run unwatched; a resource's `WithWatch(true)` or `WithWatch(false)` still applies. The switch is `--no-watch` (D30), and it beats every configuration source, including arguments passed to the AppHost (D23). | Decision review, 2026-11-30 (requester, with DQ-5) | Agreed (precedence and the equivalent without the CLI: D23; switch: D30) |
| D23 | **Configuration beats the AppHost-wide code option for the resource-watch default**, as for developer certificates (`DeveloperCertificateService`). Order: a resource's `WithWatch`, then the per-run switch (`--no-watch`, D22, D30), then `AppHost:Run:DefaultResourceWatchEnabled` (D32) from any configuration source (command line, environment variables, user secrets, `appsettings.json`), then `DefaultResourceWatchEnabled` in code, then the built-in default (D21). The CLI passes the switch to the AppHost as a private value rather than as that key, and core applies it after configuration when it resolves `RunConfiguration.DefaultResourceWatchEnabled`, so arguments passed to the AppHost cannot turn the default back on for the run. Without the CLI, `AppHost__Run__DefaultResourceWatchEnabled=false` turns the default off through configuration. Reverses the spike, where the code option won. | Decision review, 2026-11-30 (DQ-13, option C); switch placement amended after review of the plan, 2026-12-02 | Agreed (invalid values: D54) |
| D24 | **Watched services get their environment through the hot reload agent until U1 is fixed.** The proxy forwards the variables of the service's final resolved configuration by name over the private resource pipe (D46), and the watcher's agent sets them inside the service before `Main`. Only the public `SSL_CERT_DIR`/`SSL_CERT_FILE` paths go on the command line (`-e`); variables that exist only for the watcher are reset, to an empty value when the service has none, which removes the variable only in services on runtimes before .NET 9; preflight excludes projects where the agent cannot work. The resulting differences from unwatched runs are accepted and documented: settings read before startup hooks run (for example `DOTNET_gcServer`, `CORECLR_*` profilers, `LD_LIBRARY_PATH`) are ignored on every OS, native code on Linux and macOS does not see the values, in services on .NET 9 or later a watcher-only variable that the service does not set is defined with an empty value instead of being absent, and a service whose agent does not load starts without its Aspire configuration. Services that need those settings opt out with `WithWatch(false)`; the per-run switch (D22) turns the default off for a run. W27 adopts the upstream fix when U1 ships. | Decision review, 2026-11-30 (DQ-2, option A) | Agreed |
| D25 | **The watcher gets nothing that a project file can override, and preflight checks the values that watching needs.** An assignment in a project file overrides an environment variable ([MSBuild docs][msbuild-env-vars]), and the watcher takes no build arguments (U7). In v1 the watcher gets no configuration, because Debug is the default and v1 watches Debug builds only (D26), and no `WithBuildEnvironment` values: such resources run unwatched with a notice (D13) until the watcher takes build properties ([dotnet/sdk#57535][sdk-57535]). A `Configuration` variable in the AppHost's environment is removed from the watcher's environment as well, and from the environment of its evaluation in the watcher's context (W11, W12): SDK 11's `dotnet build` would make it a global property, while the watcher's design-time builds and that evaluation would keep it an environment value that a project file overrides (section 7.3). File-based apps get only `StartupHookSupport` and `MetadataUpdaterSupport` through the watcher's environment (U12). With nothing to override, the watcher's builds, its design-time builds, and Aspire's ordinary builds all evaluate each project from its own files, whatever the SDK turns into global properties (section 7.3). Preflight evaluates each watched project once, in the watcher's context, and watches it only if every evaluation in its graph ends with `Configuration=Debug` in that casing (which a C# AppHost's ordinary builds pass as a global property; output folders keep the configuration's casing, so a project that ends with `debug` builds into other folders on a case-sensitive file system), with `Platform=AnyCPU` when the watcher builds several project files through its temporary `.slnx` (which makes both global), and, for a file-based app, with both prerequisites `true`; no reference may change global properties either, in its metadata or through a target, and no target may add references, because the build context and outputs of such references are then unknown. Otherwise the resource runs unwatched with a notice (D13). Only final values are checked: a project that changes its configuration only temporarily during evaluation builds under watch as its files say, as with plain `dotnet watch` (a documented limitation, W24). This replaces the spike's comparison of two evaluations. | Decision review, 2026-11-30 (DQ-3 part 2, option P3); configuration forwarding stated after review of the plan, 2026-12-03; check refined in PR 2's decision review, 2026-12-10; replaced by option P2 in PR 2's review of evaluation findings, 2026-12-16 (keeping P3's check of passed values, isolating watched outputs, and dropping `--configuration Debug` from ordinary builds were not chosen; DQ-3); exact `Debug` casing and the removal of an inherited `Configuration` in PR 2's review of evaluation findings, 2026-12-17; targets that add or change references in PR 2's review of evaluation findings, 2026-12-18 | Agreed |
| D26 | **In v1, resource watching covers Debug builds only.** When the AppHost's build configuration (`AppHost:BuildConfiguration`, which every V2 resource of a C# AppHost builds with) is not `Debug` in that casing (output folders keep it, D25), including custom configurations, resources run unwatched with a notice (D13), and `WithWatch(true)` fails at startup. Polyglot AppHosts have no build configuration (core resolves none for them), so coordinated builds and watchers build each of their projects in its own default configuration, except that SDK 11's `dotnet build` makes a `Configuration` variable in the AppHost's environment the configuration of coordinated builds ([dotnet/sdk `f03b697e21`][sdk-f03b697e21]), which W8's evaluation in the ordinary context follows; for them, the configuration that W8's evaluation reports for each project (D25) decides, by the same rule. The watcher's environment carries no configuration (D25) and no `Optimize` or `EnableHotReloadInRuntimeConfigDevFile` overrides: with output folders shared with ordinary builds (D16), MSBuild does not recompile when only `Optimize` changes (U18), so watched services could run optimized code, and unoptimized code could reach later Release builds and publishes. Non-Debug watching can come later (DQ-14 options N1 or N3, or more simply once U18 is fixed). | Decision review, 2026-12-01 (DQ-14, option N2); polyglot AppHosts after review of the plan, 2026-12-03 (treating a missing configuration as Debug or as not Debug, or building polyglot services in Debug, was not chosen); no configuration in the watcher's environment after PR 2's review of evaluation findings, 2026-12-16 (D25); exact `Debug` casing and SDK 11's configuration from the environment in PR 2's review of evaluation findings, 2026-12-17 | Agreed |
| D27 | **Core exposes public experimental seams for integration-owned lifecycles, without production `InternalsVisibleTo`.** Under a new generic core diagnostic ID, `ASPIRERESOURCELIFECYCLE001` (D53; not `ASPIREWATCH001`), with API review before merge: a lifecycle-command override (ordered composition; an override registered too late to take effect is diagnosed), a per-instance current-state read, a dependency-wait filter (API review may fold it into `WaitBehavior`), and an application-state source that core merges with its own states by precedence rules core owns (D50, D51), so an integration cannot mask core states such as `Waiting` and `FailedToStart`. The state source replaces the spike's snapshot projection (D50). The pending-start cancellation API follows the same rules (W2; behavior: D28). | Decision review, 2026-12-01 (DQ-4 part 1, option E); requester principle: avoid `InternalsVisibleTo` proliferation | Agreed (state-source contract: D50, D51; late configuration callback: D46, D52; ID: D53) |
| D28 | **Stop cancels a start that is still waiting, for every resource.** Stop is enabled while a resource is `Waiting`; a start canceled before it reaches DCP ends `NotStarted` instead of `FailedToStart`; a Stop that finds nothing to stop succeeds ("isn't running"), at the cost of one more DCP request per Stop; failures of replicas created together are reported per replica. A pending-start registry tracks each start until it reaches DCP, including replicas that start together, restarts, and a Stop that races with DCP creating the object. Integrations cancel pending starts through a public experimental API (D27); watch uses it so a watched instance that has not launched can be stopped (D15). Ships with a release note. | Decision review, 2026-12-01 (DQ-4 part 2, option 1) | Agreed (`UnresolvedParameters`: D55) |
| D29 | **The CLI detects C# AppHost edits; the AppHost does not run under the watcher's `host` command.** The CLI observes the AppHost's evaluated inputs (sharing W8's evaluation and W13's observer), rebuilds the AppHost, and replaces the generation (D14) only after the build succeeds; a failed build leaves the old generation running. Each generation runs from its own copy of the build output, so the rebuild never writes files that a running generation uses (D42). `Aspire.Hosting` gets no module initializer, `MetadataUpdateHandler`, or private notification protocol, and the AppHost needs no `host` workarounds (U3, U13). A gate before W18 measures edit-to-new-generation latency, including the copy (D42), on the spike's 2-core baseline and on Windows, and confirms the CLI can observe the AppHost's inputs without duplicating W8 or W13; if it fails, DQ-7 is revisited, or DQ-16 if only copying is too slow. The CLI's change source is pluggable: `host` with upstream status and control pipes (DQ-7 option C) may be added later, only after U13 (execution-service opt-out and status/control pipes) and U3 ship, and only if it measurably beats D29 or a cheaper-AppHost-edit design needs AppHost hot reload; D29 then stays as the fallback for older SDKs. | Decision review, 2026-12-01 (DQ-7, option D, with C as a conditional later step) | Agreed (output folder: D42) |
| D30 | **`aspire run` and `aspire start` take an opt-out-only `--no-watch`; there is no `--watch`.** `--no-watch` turns AppHost-edit watching off for the run and is D22's switch: it turns the resource-watch default off ahead of every configuration source (D23), so only resources with `WithWatch(true)` stay watched. Without it, the AppHost decides resource watching (D3, D21), and AppHost edits follow `features.defaultWatchEnabled` (D31); as on `main` since [#11633][aspire-11633], there is no per-run opt-in. To watch AppHost edits but not services, combine the flag with `AppHost:Run:DefaultResourceWatchEnabled=false` from any configuration source. A bare `--watch` keeps reaching the AppHost, as on `main`. A three-state `--watch` was chosen first and revisited the same day, because the owner removed `aspire run --watch` in favor of the flag ([#11632][aspire-11632]); in the spike, `--watch[=true\|false]` controlled AppHost edits only. | Decision review, 2026-12-01 (DQ-6 part 2a, revisited: opt-out only) | Agreed |
| D31 | **`features.defaultWatchEnabled` stays the persistent default for AppHost edits: `true` turns AppHost-edit watching on.** It keeps its default (off) and its scopes (the repository's `aspire.config.json`, the user's with `--global`, or the environment), and it now covers AppHost edits only, because resources are watched by default (D21) and turned off in the AppHost's configuration (D23). `false` does not turn resource watching off, and `--no-watch` overrides `true` for one run (D30). The flag's description, the help text, and aspire.dev say so. The flag was introduced as a step toward watch on by default ([#11632][aspire-11632]); AppHost-edit watching on by default (DQ-6 option C) can come later by flipping its built-in default after the D29 measurement, and an explicit `false` then opts out. | Decision review, 2026-12-01 (DQ-6 part 2b, option A) | Agreed (name kept: D32) |
| D32 | **The resource-watch default has one name everywhere: `DefaultResourceWatchEnabled`.** The code option keeps it; the configuration key becomes `AppHost:Run:DefaultResourceWatchEnabled` (environment `AppHost__Run__DefaultResourceWatchEnabled`) and the read-only property `RunConfiguration.DefaultResourceWatchEnabled`, replacing `AppHost:Run:WatchEnabled` and `RunConfiguration.WatchEnabled`. Those shipped in 13.5 under `ASPIREWATCH001`, but nothing on `main` sets or reads them, so no alias is kept; the `ASPIREWATCH001` docs page and the polyglot DTO change with them. `features.defaultWatchEnabled` keeps its name (D31). Exact names go through API review (W4). | Decision review, 2026-12-01 (DQ-15, option B) | Agreed |
| D33 | **The CLI retires the whole-AppHost `dotnet watch` path in W16; until W19 ships, C# AppHost edits need a restart.** With `features.defaultWatchEnabled`, `aspire run` and `aspire start` start a project-based C# AppHost through the normal launch path, as without the flag (a direct launch, with `dotnet run` as the fallback; D43), and print a one-time notice per run that AppHost edits need a restart until C# AppHost-edit watching ships. TypeScript AppHosts keep their language-native watching, and IDE launches are unchanged. This removes [#13929][aspire-13929], [#22627][aspire-22627], [#14116][aspire-14116], and the command-line exposure of service environment (U1) from `aspire run`. W16 lands in PR 5, which also turns payload packing on (D18), so these users can opt into V2 service watching in the same release; C# AppHost edits need a restart until W19 (PR 7). The SDK's own `dotnet watch` of the AppHost project remains available, with V2 services unwatched there (D19). `AddProject<T>` resources stay unwatched in `aspire run` (D34). | Decision review, 2026-12-01 (DQ-6 part 2c, option M2) | Agreed (packing timing: D18) |
| D34 | **`AddProject` resources stay unwatched in Aspire-owned runs, each with a migration notice.** In `aspire run`, `aspire start`, and a plain `dotnet run` of the AppHost, `ProjectResource`-based resources (`AddProject<T>`, the obsolete `AddCSharpApp`, Azure Functions, MAUI) launch as on `main` without the legacy path; each `AddProject` or `AddCSharpApp` resource gets one notice that points to `AddDotnetProject` and the migration guide. No per-project watcher or coordinator extension is built for the deprecated API. IDE hot reload under a debugger is unchanged (D8); V2 resources that share a project or output folder with one of them run unwatched (D16); a plain `dotnet watch` of the AppHost stays the SDK's own loop and keeps `main`'s behavior (D19). | Decision review, 2026-12-01 (DQ-8 long-term, option A) | Agreed |
| D35 | **Failed builds of watched services get the same error summary as unwatched ones; the protocol alone decides failure.** When `build_complete` reports `success:false` (initial builds and rebuilds), Aspire runs `main`'s coordinated-build error extraction (`DotnetProjectBuildCoordinator`: up to 20 `error CODE:` lines, otherwise the output tail) over the output of that build attempt only, because a watcher stays alive across builds and its stored output holds earlier attempts. Status events carry no timestamp or attempt ID (U4), and output arrives on a separate channel, timestamped by DCP when it is captured, so an attempt's window starts where the previous attempt's window ended (or when the watcher started), not at its `building` event, which Aspire can read after the build's first output lines; events are timestamped when they are read from the status pipe, not when they are processed, and the summary waits briefly (bounded) after `build_complete` for output that arrives late. Attribution is best effort until structured errors ship: when builds run back to back, a summary can show a line from the previous attempt. It prints one terminal summary (for example "build failed for api: 2 errors (first: Program.cs(16,54): CS1002 …); see …"), and copies the lines into the affected services' logs. The text only picks which lines to show (D11). Compile errors that block a hot reload attempt stay undetectable until U4 ships, so that notice is worded neutrally (for example "change sent to api; if it doesn't take effect, check 'dotnet-watch' logs for compile errors"). W27 adopts structured errors when [dotnet/sdk#56966][sdk-56966] ships. | Decision review, 2026-12-01 (DQ-11, option B); per-attempt output after review of the plan, 2026-12-03 (keeping only the newest errors, or waiting for structured errors, was not chosen); the window's start revised the same day (keeping the `building` event with a fixed margin was not chosen) | Agreed |
| D36 | **Per-resource watching keeps the spike's `WithWatch(bool enabled = true)`.** `false` opts the resource out; `true`, including a bare `WithWatch()`, makes watching a requirement: the resource is watched even when the AppHost default is off, and startup fails if it cannot be watched (D13). The last call wins, and there is no best-effort opt-in. Polyglot keeps `withWatch({ enabled })`. `DotnetProjectWatchAnnotation` becomes internal, `WithWatch` stays experimental until graduation, and its docs say plainly that `true` means required. API review (W11) can still adjust the name. | Decision review, 2026-12-01 (DQ-12, option A) | Agreed |
| D37 | **Watch end-to-end tests have two C# layers.** Service behavior runs as process-driven scenarios against packed packages, like `Aspire.Templates.Tests` (`aspire start`, file edits, HTTP checks, `aspire resource` commands), on Linux, Windows, and macOS; only terminal scenarios (terminal output, CTRL+R) use Hex1b in the Linux container (`Aspire.Cli.EndToEnd.Tests`). W7 builds the process-driven harness and the `payload` scenario; each feature work item ports its scenarios from the spike's Python verifier, which serves as the specification and is not merged. Process and cleanup checks sit behind small per-OS helpers. Pull requests run Linux and a Windows smoke subset; the full matrix, including macOS, runs outside pull requests, as the template tests do; each job stays within the 30-minute budget. | Decision review, 2026-12-01 (DQ-10, option D) | Agreed |
| D38 | **Watcher payloads ship without satellite resource assemblies.** The repack drops the 143 `*.resources.dll` files (13 cultures; about 4.0 MB compressed and 12.1 MB extracted per payload, so two payloads add about 20 MB compressed and 55 MB extracted per package version instead of 28 and 79) and leaves the payload's `deps.json` unchanged: payload validation and the `payload` end-to-end scenario require `runtime` assets only, because the .NET host treats missing resource assets as informational ([host source][host-missing-resources]). Roslyn, `Microsoft.DotNet.ProjectTools`, and `System.CommandLine` text in the hidden `dotnet-watch` logs is then English for every user; build errors stay localized because they come from the SDK's own `dotnet build`, and the watcher's own messages are English-only already. Revisit before payload text reaches the terminal or dashboard, for example U4's structured compile errors (D35, W27). | Decision review, 2026-12-02 (DQ-1 payload size, option S3) | Agreed |
| D39 | **Each watcher runs on the newest installed runtime patch of its major.** Upstream builds the package to require its own release's runtime patch (10.0.404 requires 10.0.15 of `Microsoft.NETCore.App` and `Microsoft.AspNetCore.App`; U19), so each pin bump would stop watching on machines without the newest patch. The repack writes an Aspire runtimeconfig for each GA payload (prerelease payloads keep their own, D40), with the payload's `configProperties` and both frameworks lowered to `<major>.0.0`, and Aspire launches the watcher with `dotnet exec --runtimeconfig <Aspire file> --depsfile <payload deps.json>`; the payload's own files stay unchanged, and the runtime check reads the Aspire file. Upstream did not build the watcher for older runtimes, so W25 runs full hot reload sessions on installations whose newest runtime is older than the upstream requirement. The upstream fix (U19) is listed but not filed yet; W27 drops the override for payloads that no longer need it. | Decision review, 2026-12-02 (DQ-1 runtime floor, options V4 and V5) | Agreed |
| D40 | **The next SDK major's watcher ships in daily builds from its first release candidate; stable builds carry GA watchers only.** When `main` moves to the next major's RC1 SDK (as [#19999][aspire-19999] did for .NET 11, two days after RC1), it adds that major's RC watcher as one more payload, restored from `dotnet-public` (which carries every released .NET 11 preview and RC watcher), bumps it with each RC, and switches to the GA watcher when that .NET version ships (as [#22070][aspire-22070] did the day after GA). A build check fails any build that produces stable package versions (`StabilizePackageVersion=true`) while a prerelease payload is pinned, whether or not the packing gate (section 5) packs it, so a release branch cut during the RCs switches to the GA watcher, or drops that major, before it stabilizes. Prerelease payloads keep their own runtimeconfig: D39's `<major>.0.0` floor cannot apply to them, and they need their own prerelease runtime or a newer one (they roll forward to later RCs and to GA). Earlier previews, and RC SDKs with stable-versioned Aspire packages, run unwatched with the unsupported-major notice (D6, D13), which in the spike tells users to select a supported SDK in `global.json`. This follows the Blazor gateway tool, pinned to `11.0.0-rc.1` on `main` ([#19432][aspire-19432]) until GA. | Decision review, 2026-12-02 (DQ-1 new SDK majors, option N3) | Agreed |
| D41 | **A major's watcher payload is removed in the first Aspire release after that .NET major's end of support.** Removal also drops the major's SDK from CI, its contract tests, and any version-specific evaluation-adapter code, and the release notes list it as a breaking change. .NET 10 and 11 both leave support on 2028-11-14, so their payloads leave together; in 2026, Aspire's November major followed .NET 8 and 9 leaving support and carried the matching baseline change ([#20614][aspire-20614]). Projects that still select a removed SDK run unwatched with the unsupported-major notice, and `WithWatch(true)` fails startup (D13). From a new major's GA until the older pair leaves support (November 2027 to November 2028), stable packages carry three GA payloads (10, 11, and 12; about 31 MB compressed after D38 if 12's payload is similar), and daily builds add the next major's RC from RC1 (D40). | Decision review, 2026-12-02 (DQ-1 payload removal, option R2) | Agreed |
| D42 | **In runs that watch C# AppHost edits, every AppHost generation, the first included, runs from a private copy of the AppHost's build output, on every OS.** Windows locks the files that a running .NET application has loaded, so D29's rebuild into the output folder fails while the old generation runs from it (DQ-16). With copies, the rebuild writes to an output folder that no generation runs from; after it succeeds, the CLI copies the output for the next generation while the old one still runs, so copying adds to edit-to-new-generation latency but not to downtime, and the first copy adds to startup time. A copy is deleted when its generation exits. Each run holds a file lease on its copies (`HeldFileLease`, as coordinated builds do), and a later run removes only copies whose lease is gone, after a grace period, keeping active or unknown ones, because `aspire run` continues even when it fails to stop an earlier instance. Runs without AppHost-edit watching start the AppHost as today. The D29 gate measures the copy on Linux and Windows; if copying is too slow, DQ-16 is revisited. Generations start from their copies through the normal direct launch (D43), copies live under the AppHost's `obj` folder (D44), and `AddProject` services, which copies do not cover, keep their last build (D45). | Decision review, 2026-12-02 (DQ-16, option B), after review of the plan; lease-based cleanup after review of the plan, 2026-12-03 (owner records, or no cleanup at startup, were not chosen) | Agreed (follow-ups: D43, D44, D45) |
| D43 | **Each generation starts from its copy through the CLI's normal direct launch.** For a built C# AppHost, the CLI reads `RunCommand`, `RunArguments`, `TargetPath`, and `RunWorkingDirectory` from a cached MSBuild probe, applies `Project` launch profiles itself (`DOTNET_LAUNCH_PROFILE`, `applicationUrl` as `ASPNETCORE_URLS`, environment variables, `commandLineArgs`), and starts the AppHost directly, with `dotnet run` only as a fallback. A generation uses the same launch with the paths into `TargetPath`'s folder pointing to the copy, so its environment, launch profile, working directory, and process lifetime match a normal run. The launch must also be copy-safe: `RunCommand` is the SDK's launcher executable next to `TargetPath`, or `dotnet` with `exec "<TargetPath>"`, because the direct launch otherwise accepts any existing command, which could start the normal output instead of the copy. After each successful rebuild, the CLI queries this launch metadata again, bypassing its in-memory and disk caches: the in-memory cache is keyed only by the project file's path and modification time, so it misses changes to imported files such as `Directory.Build.props`. The query runs before the old generation stops, so it adds latency, not downtime. AppHosts that the direct launch cannot start (file-based or multi-targeted AppHosts, launch profiles other than `Project`, or the `dotnetAppHostDirectLaunchDisabled` setting), and AppHosts without a copy-safe launch, are not AppHost-watched: they start as without watching, and a notice says why AppHost edits need a restart. Covering them later extends the direct launch instead of adding a second launch path. | Decision review, 2026-12-02 (DQ-16 follow-up 1, option L1); copy-safe launch and metadata refresh added after review of the plan, 2026-12-03 | Agreed (kept by D57) |
| D44 | **Generation copies live under the AppHost's intermediate folder (`obj`).** Aspire already keeps files there: `Aspire:Store:Path` is the AppHost's `BaseIntermediateOutputPath`, and coordinated builds use its `.aspire/build` folder. That keeps them on the build output's volume, where `File.Copy` clones instead of copying bytes if the file system supports it (`copy_file_range` on Linux from .NET 7, `clonefile` on macOS from .NET 8, ReFS and Dev Drive volumes on Windows 11 with KB5034848 and later); on NTFS it copies bytes. Copies are protected like the build output, the SDK excludes the intermediate folder from default item globs, and the fixed location lets a later run find copies that a killed CLI left behind and remove them once their lease is gone (D42). The CLI's AppHost probe also reports the intermediate path. | Decision review, 2026-12-02 (DQ-16 follow-up 2, option P1) | Agreed |
| D45 | **AppHost rebuilds during a watched run do not build the projects that the AppHost references without using their output in its build, such as `AddProject` services; those projects keep their last build until the run restarts.** The AppHost's build builds them (the obsolete `Aspire.AppHost.Sdk` marks them `ReferenceOutputAssembly=false`, which still builds them), and they run from their own output folders with `dotnet run --no-build`, so on Windows rebuilding an edited one while it runs fails; copies (D42) cover only the AppHost's own output. A watched rebuild therefore skips every reference marked `ReferenceOutputAssembly=false` without an `OutputItemType`, with or without `IsAspireProjectResource`, through a private build property. References with an `OutputItemType` still build, because the AppHost's build consumes their output; analyzers and source generators (`OutputItemType="Analyzer"`, which also set `ReferenceOutputAssembly=false`) are among them, so generator edits take effect. The rebuild builds exactly the graph that D49 checks. Skipped projects, including tools that the AppHost launches from their outputs, keep their last build; replacements relaunch those services from their existing build, and the CLI says once per run that `AddProject` services pick up edits only after a restart, pointing to `AddDotnetProject` (D34). The first build of each run still builds them. | Decision review, 2026-12-02 (DQ-16 follow-up 3, option R3); widened to every reference that the AppHost does not compile against after review of the plan, 2026-12-03 (checking those references instead was not chosen), then narrowed the same day to references without an `OutputItemType`, so analyzers and source generators still build (building only `OutputItemType="Analyzer"` references was not chosen) | Agreed (references that the AppHost's build uses: D49) |
| D46 | **Watched services receive the variables of their final resolved configuration.** Core gets a public experimental hook that runs after every configuration step that adds variables (environment callbacks, certificate trust, HTTPS certificate configuration), reviewed with W3's other seams; `Aspire.Hosting.Dotnet` uses it to compute the names that the proxy forwards (D24), so variables added late, such as the Kestrel certificate path and password, reach watched services. The proxy reads the values from its own environment at launch; they still travel only on the private pipe, never on command lines. | Decision review, 2026-12-02 (DQ-17, option E1), after review of the plan | Agreed (shape and placement: D52) |
| D47 | **A generation is replaced only after its resources are confirmed cleaned up.** An ordinary AppHost shutdown cleans up resources in the background (`DcpOptions.WaitForResourceCleanup` defaults to `false`, and the CLI does not set it), so a replacement could collide with the old generation's containers or ports. The CLI therefore stops the old AppHost with `StopAppHostRequest { WaitForResourceCleanup = true }`, as `aspire stop` does, and starts the replacement only after `ResourcesCleanedUp`. If cleanup is not confirmed within the timeout, the run ends with an error, as `aspire stop` reports it; starting the replacement anyway with a warning was rejected because of those collisions. AppHosts that cannot confirm cleanup (no `SupportsStopResourceCleanupV1` capability) are not AppHost-watched. | Decision review, 2026-12-02, after review of the plan | Agreed |
| D48 | **`AddMsTest` test projects count as unwatched build owners.** `AddMsTest` starts with the app and builds its test project inside its own `dotnet run`, outside coordinated builds, so its build can overlap the watcher's build of projects that the test project shares (for example the service it tests, or ServiceDefaults). W8 and W11 therefore evaluate each `AddMsTest` project graph, with the project path, configuration, and target framework that `AddMsTest` records in an internal annotation, and count it as an unwatched member of the components it touches: under D16, services that share a project or output folder with it run unwatched, with the notice that names the shared project. On `main`, those values exist only in `AddMsTest`'s launch arguments, and `MsTestResource` keeps only its working directory; the annotation is a dedicated one, not `IProjectMetadata`, which would change how the resource launches. Bringing `AddMsTest` into coordinated builds, and exempting it from D16, is left to the testing feature's owners. | Decision review, 2026-12-02 (DQ-18, option K1), after review of the plan; recorded project identity after review of the plan, 2026-12-03 (parsing the launch arguments, or inferring the project from the working directory, was not chosen) | Agreed |
| D49 | **AppHosts whose compiled build graph overlaps running services are not AppHost-watched.** A watched AppHost rebuild builds every project that the AppHost compiles against or whose output its build otherwise uses (references with an `OutputItemType`, such as analyzers and source generators). When that graph includes a project that a running service builds or runs from (an `AddProject` or `AddDotnetProject` service, or a library such as ServiceDefaults that one of them uses), the rebuild would write outputs that the service has loaded (Windows locks) and that its watcher builds at the same time; copies (D42) protect only the AppHost's own output, and D45 skips every other reference, so the rebuild builds exactly this graph. Such AppHosts start as without watching, with a notice that names the shared project and how to fix it (`ReferenceOutputAssembly="false"`, without an `OutputItemType`, on a service reference; otherwise, removing the reference); their services stay watched. The current templates' AppHosts reference no projects. | Decision review, 2026-12-03 (DQ-19, option G1), after review of the plan; analyzer and generator references included after review of the plan the same day | Agreed |
| D50 | **A watched service's published state describes the service, and core owns its phases.** The application-state source (D27) is a callback that core calls on every update of an instance, under the instance's notification lock as for command-state callbacks, with the proxy's state as DCP last reported it, which core records per instance. The callback returns a state with its style, exit code, timestamps, and PID, or nothing to show the proxy's state. Core's own states always win: `NotStarted`, `Waiting`, `UnresolvedParameters`, and `Hidden`, which a source can't report, and the `Starting`, `Building`, and `FailedToStart` that core publishes for a start, a Rebuild, or a failed start. Otherwise the source reports the service's status in the normal vocabulary (`Starting`, `Running`, `Stopping`, `Finished`, `Exited`, `FailedToStart`, `RuntimeUnhealthy`, `Building`, or custom states) and is responsible for its truth, which core can't check for any state. Readers that want the service (`WaitFor`, health checks, HTTP commands, `WaitForCompletion`, `aspire wait`, the dashboard) follow it, and the URLs of a resource with a source are active only while its published state is `Running`. A callback that throws falls back to the proxy's state, with one warning per instance. Watch reports only what it observes (W10): never `Finished`, because the watcher reports only non-zero exits (U4), and a custom in-progress state instead of `Waiting` during a planned watcher replacement. | Decision review, 2026-12-07 (DQ-4 part 3, option A with one merged state; a pushed state, the spike's projection, and a separate opt-in application state were not chosen, and the projection is no longer D27's fallback; limiting sources to custom states plus `Starting`, `Running`, `Stopping`, and `FailedToStart` was withdrawn, because true terminal states have the right effects and core can't verify any state) | Agreed (lifecycle commands: D51) |
| D51 | **Integrations that supply an application state must replace the lifecycle commands.** Core's built-in Start, Stop, Restart, and Rebuild decide from the published state, which D50 lets describe the application instead of the process that core manages: an application that reports `Finished` while its proxy runs would hide Stop and enable a Start that deletes and recreates the proxy. Core therefore checks at startup that a resource with an application-state source replaces Start, Stop, and Restart, and Rebuild where the resource has it, through W3's lifecycle-command override, and fails with a clear error otherwise. Watch replaces all four (D15). Start detection for deferred JavaScript installers ([#21504][aspire-21504]) still reads the published `Starting`, which is harmless until such a resource gets a source. A later release can let core's commands read core's record of the proxy instead, without breaking anyone. | Decision review, 2026-12-07 (DQ-4 part 3; core's commands reading its record of the proxy, or documentation only, was not chosen) | Agreed |
| D52 | **D46's hook is a callback that runs after the configuration steps that add variables and before value resolution.** It is a callback annotation shaped like the certificate-trust and HTTPS certificate callbacks (mutable arguments and environment), plus the instance name. Core runs it after environment callbacks, certificate trust, and HTTPS certificate configuration, the last steps that add variables, and before preparation and value resolution, so whatever it adds is prepared and resolved like other values. It sees every name but unresolved values, which is enough: watch adds only the list of names to forward, and the proxy reads the values from its own environment at launch, after DCP has filled in its templates (allocated ports, the OTEL service name and instance ID). Resolved values never pass through the callback. A variable whose value resolves to null is dropped later, so the list can name a variable that the proxy doesn't have; the proxy skips it. | Decision review, 2026-12-07 (DQ-17 follow-up, option A′; a callback after value resolution, an annotation over the shipped `IExecutionConfigurationGatherer`, and an eventing event were not chosen) | Agreed |
| D53 | **The generic core diagnostic ID is `ASPIRERESOURCELIFECYCLE001`.** It covers every seam of D27, D28, and D46: the lifecycle-command override and its startup check (D51), the per-instance current-state read, the dependency-wait filter, the application-state source (D50), the late configuration callback (D52), and pending-start cancellation. Watch APIs (`DefaultResourceWatchEnabled`, `WithWatch`) keep `ASPIREWATCH001`. The APIs can graduate one at a time under the shared ID. PR 1 requests the aka.ms link, adds the aspire.dev page, and adds a row to `docs/list-of-diagnostics.md`. | Decision review, 2026-12-07 (DQ-4 part 4; `ASPIRELIFECYCLE001`, `ASPIREEXTENSIBILITY001`, the callback under `ASPIREEXTENSION001`, and a numbered family were not chosen) | Agreed |
| D54 | **An invalid `AppHost:Run:DefaultResourceWatchEnabled` value is ignored, with a warning.** Core reads the key with the shared `GetBool` parser: `true` or `false` in any case, or an integer (0 is `false`, any other integer is `true`). Any other value is ignored, so the code option, then the built-in default, applies, as `DeveloperCertificateService` does for its settings, and core logs one warning per run that names the value; W15 shows it in the `aspire run` terminal. After W26, a mistyped opt-out therefore leaves watching on, and the warning is how users find out. `main`'s `AppHost:Run:WatchEnabled`, which D32 drops without an alias, treats anything but `true` or `false`, including `1`, as `false`. | Decision review, 2026-12-07 (DQ-13 follow-up, options D and B; treating an invalid value as `false`, or failing startup, was not chosen) | Agreed |
| D55 | **Stop stays unavailable in the dashboard while a resource shows `UnresolvedParameters`.** D28 predates that state ([#22291][aspire-22291]). A start waits for parameter values either in connection-string handlers, before its dependency wait, or during configuration resolution, after W2's cancellation cutoff (the spike's commit point, after connection-string handlers and the dependency wait and before configuration resolution). W2 keeps D28 as written: the dashboard offers no Stop in this state; a Stop from the CLI or MCP, which run commands whatever their published state, cancels a start that hasn't reached the cutoff, and returns at once with a message naming the missing parameters when the start is past it, instead of waiting for the values. Canceling through configuration resolution, so that Stop works in this state everywhere, is a follow-up issue. | Decision review, 2026-12-07 (DQ-4 part 2 follow-up, option A; moving the cutoff to just before DCP creates the object, or offering Stop only before the cutoff, was not chosen for PR 1) | Agreed |
| D56 | **D19 covers `AddDotnetProject` only; other path-based `ProjectResource`s keep `main`'s behavior under the SDK's `dotnet watch`.** The obsolete `AddCSharpApp` and the deprecated `AddProject(name, path)` overloads are still handed to the SDK watcher's session: projects that the AppHost references are hot reloaded, and others fail with "not found in the project graph" ([#13207][aspire-13207]). Running them all as processes would take hot reload from referenced projects and start competing watchers; telling the two apart through the AppHost's generated `Projects.*` metadata needs a core change and misses indirect references. No new work goes into the deprecated APIs (D34). W1 posts the workaround on #13207: migrate to `AddDotnetProject`, which D19 fixes, or reference the project. After W16 this matters only for a plain `dotnet watch` of the AppHost (D33). | Decision review, 2026-12-07 (DQ-8 short-term follow-up, option (a); running them as processes, a `Projects.*` membership check, or `dotnet run` launches were not chosen) | Agreed |
| D57 | **C# service resources launch through `dotnet run`; Aspire does not start their build output itself.** Watched services already do: the watcher launches each as `dotnet run --no-build`, and the proxy puts `--project` or `--file`, `-p:RunWorkingDirectory`, and the `--` boundary into the request's application arguments, which the `resource` command forwards to `dotnet run` by contract (U2). Unwatched `.csproj` services keep `main`'s direct launch from `ComputeRunArguments` (F5) until `dotnet run` can leave named variables of its own environment out of MSBuild evaluation while still passing them to the application (U21); W27 then switches them to `dotnet run --no-build`, with every variable that Aspire sets for the service named as runtime-only, and does the same for file-based apps, which already use `dotnet run --file --no-build`. DCP keeps setting and filling in the process environment as today. Build inputs stay global properties, as today, and the `ComputeRunArguments` query stays only to publish `TargetPath` and `UseAppHost`, which VS Code's attach uses. The process that DCP tracks then becomes `dotnet run`, with the application as its child. Exceptions: IDE launches stay with the IDE (D8, D9); the CLI keeps its direct launch of a built C# AppHost (D43), which saves about 1.3 s per start ([#17335][aspire-17335]) and starts each AppHost generation from its copy (D42); the Blazor gateway and other resources whose launch tool is replaced keep their own launch and run unwatched (D13, U20). | Decision review, 2026-12-11, from review of section 6 by the `dotnet/sdk` watch owner ([#23174][aspire-23174]: "Aspire should not implement process launching"). Unwatched services keep the direct launch until U21 ships (switching now, with the environment fed to evaluation as the legacy `ProjectResource` does, was not chosen; waiting for the env file of [dotnet/sdk#57520][sdk-57520] was chosen first and replaced the same day by U21, because DCP fills in some values only in the process environment and #57520 is about delivering values securely, which unwatched launches already do); the CLI keeps its direct AppHost launch (launching every AppHost, or only AppHost generations, through `dotnet run` was not chosen, although `dotnet run --no-build -p:OutDir=<copy>/` starts a copy: DQ-16); IDE launches were never in scope | Agreed |

**API maturity.** `DotnetProjectResource`, `AddDotnetProject`, and the package's ordinary consumer APIs are
stable, and the package follows normal repository versioning from Aspire 17.0 ([#21703][aspire-21703]).
Integration-authoring seams (`IDotnetProgramResource`, `WithProjectDefaults`, .NET publishing/build-completion
APIs) keep `ASPIREPROJECTS001`. Run configuration keeps `ASPIREWATCH001`, whose [docs page][aspirewatch001]
covers only `RunConfiguration` (its `WatchEnabled` property becomes `DefaultResourceWatchEnabled`, D32). New
watch APIs (`WithWatch`, `DefaultResourceWatchEnabled`) must be experimental until graduation (the spike left
`WithWatch` unmarked), and `DotnetProjectWatchAnnotation` becomes internal (D36). Core lifecycle seams are
public and use their own generic diagnostic ID, `ASPIRERESOURCELIFECYCLE001` (D27, D53). Do not hand-edit generated `api/*.cs`, ATS, or
capability baselines.

## 4. Design decisions

Each item below records a design choice with real trade-offs that the spike made provisionally, or did not
make: its context, the options considered, and the outcome of the decision review. The spike's choice is
labeled **baseline**; it is the reference behavior, not a recommendation. Work items that depend on an open
question say so and must not start the dependent part until it is settled.

**Status:** every design decision is made. Decided: DQ-8 (D19, D34, D56), DQ-6 (D20, D30, D31, D33), DQ-5
(D21, D22), DQ-13 (D23, D54), DQ-2 (D24), DQ-3 (D7, D25), DQ-9 (D16), DQ-14 (D26), DQ-1 (D6, D38, D39, D40,
D41), DQ-4 (D27, D28, D50, D51, D53, D55), DQ-7 (D29), DQ-15 (D32), DQ-11 (D35), DQ-12 (D36), DQ-10 (D37),
DQ-16 (D42, D43, D44, D45), DQ-17 (D46, D52), DQ-18 (D48), and DQ-19 (D49). D50-D56 are follow-ups from
planning PR 1 against `main` on 2026-12-07. D57 (launching through `dotnet run`) came from review of section 6
on 2026-12-11.

### DQ-1 Where do watcher payloads come from?

**Context.** A watcher loads MSBuild from the SDK that the watched projects select, so Aspire needs one
payload per supported SDK major (U14). Each payload is about 14 MB compressed and 39 MB extracted
(10.0.403: 14.2/39.4 MB; 11.0.100: 14.3/39.7 MB), dominated by Roslyn assemblies (about 23 MB) and their
satellite resources (about 12 MB), which the SDK already ships for its own `dotnet watch`. The tool is a
`DotnetTool` package, so `PackageReference` fails with NU1212. It is published to NuGet (the nuget.org mirror
used for this review lists 10.0.200-10.0.404 and 11.0.100; on 2026-12-11, `dotnet-public` listed 10.0.200-10.0.405
and 11.0.100-preview.1 through 11.0.101), servicing is frequent, and every new SDK major
needs a new payload. For scale, the 17.0.0 `Aspire.Hosting.Dotnet` package is 0.3 MB, and the win-x64 DCP
and Dashboard packages are 44.6 and 43.7 MB. C# AppHosts on `main` default to `AspireUseCliBundle=true`, so a
plain `dotnet run` delegates to the Aspire CLI, which supplies DCP and the Dashboard from its bundle
([bundle spec][bundle-spec]). The original plan (D6 before the spike) chose run-time acquisition; the spike
first downloaded the watcher at run time with a SHA-512 check, until the owner-authored commit `fa0c3adb04`
replaced that with bundling. The [alternative spike][alt-spike] acquires one major at run time with
`dotnet tool install`, using the AppHost's NuGet configuration, into a private cache under the Aspire home
directory. On the review machine, a cold install took 3-5 s per major, and SDK 10 could not install the
11.0.100 package (it targets .NET 11 only).

| Option | Pros | Cons |
|---|---|---|
| **A. Bundle every supported major in `Aspire.Hosting.Dotnet`** (baseline) | Offline after restore; deterministic: the package ships exactly the watcher versions its code was tested with; identical for C# and polyglot (prebuilt servers read the package's `tools/` folder); implemented and tested | About +28 MB compressed (about +79 MB extracted) per package version, growing with each major, restored by every AppHost that uses the package even when watching is off (once packing turns on in PR 5, D18); Aspire must repin and release for watcher servicing and new majors; repackaged binaries need signing verification in the official build |
| **B. Per-major satellite packages** (for example `Aspire.Hosting.Dotnet.Watch.Sdk10`), selected by the SDK major | Base package stays small; users restore only what their SDKs need; still offline after restore | More packages to build, sign, and version. The selection must happen before restore: a package's `buildTransitive` targets are imported only after the restore that would bring in the satellite, so the reference has to come from templates or `aspire add`, an AppHost SDK/props-level `PackageDownload`, or the CLI and polyglot server restoring it on demand. Mixed-SDK apps need several; servicing is still Aspire-owned |
| **C. Ship watchers in the Aspire CLI bundle** (like DCP and the Dashboard) | Integration package stays small; one delivery path for runtime components, which C# AppHosts already reach through `dotnet run`; covers polyglot AppHosts; watcher fixes ship with CLI updates | Every per-RID CLI download grows about 28 MB, whether or not it runs C# services; the watcher version follows the CLI, not the AppHost's `Aspire.Hosting.Dotnet`, so a CLI-to-package compatibility contract is needed; hosts that bypass the CLI (`AspireUseCliBundle=false`, in-process test hosts) must find an installed bundle or stay unwatched; the package that owns watching (D5) depends on the CLI for its payload |
| **D. Acquire on demand at run time** (original D6; the alternative spike) | No package or bundle growth; downloads only the majors a machine uses, once per version; uses the user's NuGet sources, credentials, and mirrors | A network step on the first watched run after each upgrade, which default-on (D21) makes nearly every developer's; first-run latency; an offline or failed acquisition leaves the run unwatched (D13); cache locking and repair; mirrors must carry the package; acquisition needs an SDK of the watcher's major or newer |
| **E. Use an SDK-provided Aspire watcher** (needs U14 upstream), falling back to A-D for SDKs that predate it | No payload; always matches the selected SDK's MSBuild, Roslyn, and runtime; serviced with the SDK; new majors work without an Aspire release | Depends on `dotnet/sdk` work and SDK adoption; needs protocol version negotiation; Aspire cannot hotfix watcher bugs; a fallback is still needed for older SDKs |

**Decided (2026-12-01): A** (D6). E remains the long-term way to drop the payload (U14, W27).

**Payload size.** In each payload, 143 satellite resource assemblies take about 4.0 MB compressed and
12.1 MB extracted (28% and 31%): 11 localized assemblies (the Roslyn set, `Microsoft.DotNet.ProjectTools`,
and `System.CommandLine`) in 13 cultures. The watcher's own assemblies have no translations, and build
errors come from the `dotnet build` that the watcher spawns, which uses the SDK's own resources, so the
satellites affect only Roslyn and project-tools text in the hidden `dotnet-watch` logs (D12). The .NET host
treats resource assets that `deps.json` lists but the disk lacks as informational
([host source][host-missing-resources]). On the 10.0.404 payload under de-DE and ja-JP, Roslyn reports
CS1002 in German ("; erwartet.") and Japanese with the satellites, and in English without them, with the
same exit code and no host error. The spike's payload validation rejects payloads whose `resources` assets
are missing.

| Option | Pros | Cons |
|---|---|---|
| **S1. Keep all satellites** (baseline) | Messages stay translated; upstream files unchanged | About 4 MB compressed (12 MB extracted) more per payload: about 8 MB (24 MB) per package version with two majors |
| **S2. Remove the files and their `deps.json` entries** | 28% smaller compressed; the payload stays self-consistent | Edits an upstream file; non-English users see English Roslyn text next to localized build errors in the hidden logs |
| **S3. Remove the files; validation skips `resources` assets** | Same savings; smallest change; verified | `deps.json` lists absent files, which the host tolerates; same mixed-language logs as S2 |
| **S4. Keep some cultures** | Partial savings | Which cultures to keep is arbitrary |

**Decided (2026-12-02): S3** (D38).

**Runtime floor.** Each watcher package requires the exact runtime patch of its release for both
`Microsoft.NETCore.App` and `Microsoft.AspNetCore.App`: 10.0.403 needs 10.0.14, 10.0.404 needs 10.0.15,
and 11.0.100 needs 11.0.0. Newer patches are accepted, older ones never. The cause is a repository-wide
setting in `dotnet/sdk` that pins every project to the runtime patch it ships with
([`Directory.Build.targets`][sdk-runtime-pin]). Tool packages from the same release that are built in other
repositories require a `.0.0` runtime: dotnet-ef 10.0.15 (`dotnet/efcore`) requires 8.0.0 with major
roll-forward, and dotnet-openapi and dotnet-sql-cache 10.0.15 (`dotnet/aspnetcore`) require 10.0.0. .NET
shipped 10.0.13, 10.0.14, and 10.0.15 within four weeks (October 13 and 25, November 10, 2026), so each pin
bump would stop watching on machines without the newest patch: implicitly watched resources run unwatched
with a notice, and `WithWatch(true)` fails startup (D13). Fixes in the payload itself (the watcher, the
agent it injects, Roslyn) still need a pin bump. With a private 10.0.0 runtime, the 10.0.404 payload fails
to start as shipped; launched with `dotnet exec --runtimeconfig` pointing at a copy whose frameworks require
10.0.0, it starts, parses its command line, and runs Roslyn. Full hot reload sessions on an older runtime
were not tested.

| Option | Pros | Cons |
|---|---|---|
| **V1. Track the latest watcher** | Fixes arrive immediately; simplest | Each bump stops watching on machines one patch behind; Aspire 17.0.0 (November 18) would have required a runtime released 8 days earlier |
| **V2. Lag by time** (the newest watcher whose runtime is at least N days old; watcher security fixes bump at once) | Users who update monthly stay covered (N=30 selects 10.0.403 on 2026-12-02) | Fixes arrive later; the security exception needs early notice from the .NET team |
| **V3. Two payloads per major** | Covers older and newer runtimes | About 14 MB compressed per extra payload; twice the test matrix |
| **V4. Aspire supplies a runtimeconfig that requires `<major>.0.0`** | Removes the floor; upstream files unchanged; verified at startup | Runs the watcher on runtimes upstream did not build it for |
| **V5. Upstream builds the package to require `<major>.0.0`** | Fixes the cause; later pins need no override | Applies to future releases only; needs `dotnet/sdk` work |

**Decided (2026-12-02): V4, with V5 as an upstream ask** (D39, U19). U19 is listed in section 6 but not filed
yet.

**New SDK majors.** Upstream published a watcher for each of .NET 11's seven previews and three release
candidates (February 10 to October 25, 2026), versioned like its SDK and available on `dotnet-public`.
Outside Visual Studio, `dotnet` uses the highest installed SDK, previews included, unless `global.json` pins
one ([matching rules][global-json-matching]). Aspire templates add no `global.json`, so installing a preview
SDK moves an app to it, and apps that target the next major cannot fall back (SDK 10 rejects `net11.0` with
NETSDK1045). With a preview SDK, no service is watched: V2 resources need a payload, `AddProject` resources
stay unwatched (D34), and the SDK's own `dotnet watch` of the AppHost leaves V2 services unwatched (D19). A
preview watcher needs its own prerelease runtime or a newer one: the preview 7 and RC2 watchers start on the
RC3 runtime, the preview 7 and RC3 watchers start on GA 11.0.0, and the GA watcher refuses the RC3 runtime.
Whether an older preview watcher works with a newer preview SDK's MSBuild is unverified, and the evaluation
adapter already needed version-specific code when .NET 11 moved file-based-app types. Aspire's own build
moved to the .NET 11 RC1 SDK two days after RC1 ([#19999][aspire-19999]), `main` pinned the Blazor gateway
tool to `11.0.0-rc.1` in a prerelease-only package ([#19432][aspire-19432]), and both switched to GA the day
after GA ([#22070][aspire-22070]); Aspire 17.0.0 shipped eight days after .NET 11 GA.

| Option | Pros | Cons |
|---|---|---|
| **N1. GA only** (baseline) | Simplest; stable packages carry only GA bits | Preview-SDK users get no watching for about nine months a year; the new payload, and any adapter fixes it needs, are first exercised at GA |
| **N2. GA only, with CI tests against the next major from RC1** (nothing shipped) | The GA payload is ready for the first Aspire release after GA; adapter breaks surface about two months early; no packaging change | Preview-SDK users stay unwatched; CI needs the RC SDKs, which the repository's own build already uses |
| **N3. Daily builds bundle the RC watcher from RC1; stable builds stay GA-only** (the gateway pattern) | N2's benefits, plus daily-build users on RC SDKs get watching | Two or three pin bumps per cycle; a release branch cut during the RCs must switch to GA before shipping, so stable builds need a guard against prerelease payloads |
| **N4. Same as N3, from preview 1** | Longest coverage for daily-build users; earliest warning of upstream breaks | About ten pin bumps per cycle; more churn in SDK internals; still nothing for stable users |
| **N5. Opt-in run-time download of the watcher that matches the selected SDK** (the alternative spike's code) | Works on any Aspire channel, for any preview, the day it ships | Brings back DQ-1's option D as a second code path; runs watcher versions Aspire never tested (U14); some SDKs have no package (none for 10.0.1xx) |

**Decided (2026-12-02): N3** (D40).

**Payload removal.** Without a rule, the package gains a payload every year. After D38 each is about 10 MB
compressed (27 MB extracted), assuming later majors stay similar, and each needs its SDK in CI, its contract
tests, and any version-specific adapter code. The payload is chosen by SDK major, not target framework, and
`dotnet` uses the newest installed SDK even for projects that target an older .NET
([version selection][sdk-selection]), so removing a payload affects only projects whose `global.json` (or
only installed SDK) selects that major. Since .NET 9, STS releases get 24 months of support and LTS releases
36, so each LTS and the following STS leave support on the same day: .NET 8 and 9 on 2026-11-10, .NET 10
and 11 on 2028-11-14. [#20614][aspire-20614] raised Aspire's baseline to .NET 10 about five weeks before
.NET 8 and 9 left support and shipped in 17.0 as a documented breaking change; after such a change an
AppHost must target the new baseline, so it needs that SDK or newer. The CLI's minimum SDK is no substitute:
it only requires that some installed SDK qualifies ([source][cli-sdk-check]). Only the latest Aspire release
is supported, with about one major a year, each in November ([support policy][aspire-support]), so users who
need a removed major keep watching only on an unsupported Aspire version. A major's watcher gets no fixes
after that major's end of support.

| Option | Pros | Cons |
|---|---|---|
| **R1. Remove when Aspire's .NET baseline drops the major** (as [#20614][aspire-20614] did) | One rule for all of Aspire; by then AppHosts need a newer SDK, so only services pinned to an older SDK by their own `global.json` lose watching | Timing depends on a separate decision; if the baseline ever lagged .NET's end of support, Aspire would ship an unserviced watcher |
| **R2. Remove in the first Aspire release after the major's .NET end of support** | Predictable; never ships an unsupported watcher; matches what happened in 2026; lands in the November major, where breaking changes go | Three GA payloads every other year (November 2027 to November 2028: 10, 11, 12), plus the next major's RC watcher in daily builds from September to November 2028 |
| **R3. Keep only the two newest GA majors** | Size stays at about 20 MB compressed; fewer SDKs in CI | Drops 10 in November 2027, a year before its end of support, while Aspire still supports `net10.0` |
| **R4. Move all but the two newest majors into opt-in packages** (for example `Aspire.Hosting.Dotnet.Watch.Sdk10`) | Default size bounded; projects pinned to an older SDK can still opt in | More packages to build, sign, and version; users must find and add it; DQ-1 already rejected per-major packages (option B) |

**Decided (2026-12-02): R2** (D41).

**Affects:** W6 (repack, validation, launch arguments, and prerelease payloads), W24 (documentation), W25
(official build, runtime matrix, and the yearly steps for adding and removing majors), W27 (U14, U19).

### DQ-2 How should service environment reach watched services until U1 is fixed?

**Context.** Upstream applies request variables inside the app through the hot reload agent (U1): values
are invisible to native code and to host/runtime settings read before startup hooks, are skipped when the
runtime reports no hot reload capabilities, and the app inherits the watcher's environment. The
process-level alternative, `-e`, exposes values on command lines ([dotnet/sdk#57001][sdk-57001]).

| Option | Pros | Cons |
|---|---|---|
| **A. Agent delivery plus an allowlist** (baseline): app-model variables over the private pipe; only public `SSL_CERT_DIR`/`SSL_CERT_FILE` via `-e`; watcher-only variables reset through the agent (to the service's value or, when it has none, to an empty one, which removes the variable only before .NET 9); preflight excludes contexts without a working agent | No values on command lines; works with shipped watchers | Native and runtime-startup consumers silently differ from non-watch runs (for example `DOTNET_gcServer`, `CORECLR_*` profilers for APM or OpenTelemetry auto-instrumentation, `LD_LIBRARY_PATH`); on .NET 9 and later, watcher-only variables stay defined with empty values; allowlist maintenance; a preflight gap leaves a service without configuration |
| **B. A plus classification:** detect variables that need process-level visibility (prefixes such as `DOTNET_`, `COMPlus_`, `CORECLR_`, `LD_`, `DYLD_`, `SSL_`, plus integration-declared names); then warn and keep watching (B0), run such resources unwatched with a notice (B1), or pass non-secret ones with `-e` (B2) | B0 makes the differences visible; B1 and B2 keep non-watch fidelity; B0 and B1 add nothing to command lines | Heuristic name lists (`DOTNET_ENVIRONMENT` shares a prefix but works); B0 keeps the difference until the user opts out; B1 leaves more resources unwatched; B2 needs reliable secrecy information, but environment callbacks produce arbitrary strings and only parameters carry a secret flag, and it needs security sign-off |
| **C. One watcher per resource whose process environment is the resource environment** | Real OS environment and non-watch parity; no command-line exposure | One MSBuild+Roslyn watcher process per resource (memory, no shared builds of common libraries, slower startup); resource variables leak into the watcher's own MSBuild evaluation (environment variables become MSBuild properties); environment changes need a watcher restart; U3 leakage remains |
| **D. Keep watch experimental and opt-in until U1 ships** | Never ships semantics that differ from non-watch runs | Delays default-on watching; depends on the SDK release cadence; conflicts with the owner requirement to watch by default |

**Decided (2026-11-30): A** (D24).

**Affects:** W5 (WatchHost), W12 (environment callback), W23 (threat model), W24 (documentation), W26
(default-on).

### DQ-3 Who performs the initial build of watched services, and how does it match an unwatched build?

**Context.** Aspire's coordinated build (Appendix A, F5) builds each project with its exact context: the
AppHost's build configuration (`AppHost:BuildConfiguration`) plus `WithBuildEnvironment` variables and global
properties. A failed build is reported with the MSBuild error lines from its own output. The watcher always
restores and builds its projects when it starts (both pins; a temporary `.slnx` when there are several). It
takes no build arguments, only environment variables, which project files can override (U7). It starts hot
reload from that build's PDBs, launches services from its outputs, and reuses the same context for every
later rebuild. So whoever builds first, a watched service runs what the watcher's context produces, and
outputs shared with unwatched resources need isolation (DQ-9). Only an upstream external-build mode (U7)
removes that work.

**Part 1: who builds first?**

| Option | Pros | Cons |
|---|---|---|
| **A. The watcher is the sole initial builder** (baseline) | One build per project; a failed initial build recovers when the source is fixed; the watcher never replaces output that Aspire built; small changes to Aspire's build (about 70 lines in the spike's coordinator) | Startup compile errors come only from the watcher, so what users see depends on DQ-11; a watcher that fails before its first build leaves no output to fall back to (D13 fences the group) |
| **B. Coordinated build first, then the watcher builds again** (original D7) | Aspire's build plan is unchanged; startup compile errors show their error lines, as in unwatched runs; outputs exist before the watcher starts | Every watched project is built twice: mostly up-to-date checks when the contexts match (not measured), a full rebuild that replaces Aspire's output when they differ (for example in non-Debug configurations, where watched builds turn optimization off); a startup compile error either fails the services or is reported twice; part 2 and isolation are still needed |
| **C. Coordinated build stays the only initial build; the watcher trusts it** (needs U7) | Exact fidelity with one build; no part 2 | Not possible with the shipped watchers; the upstream ask is not filed yet |

**Decided (2026-11-30): A** (D7). C stays the upstream ask (U7); W27 adopts it when it ships.

**Part 2: how is the watcher's build kept equal to an unwatched build?** Only the watcher's environment can
carry the build context. The spike passes the configuration that way, adding `Optimize=false` and
`EnableHotReloadInRuntimeConfigDevFile=true` for non-Debug configurations (v1 watches Debug builds only,
D26), plus the `WithBuildEnvironment` values. Each configuration and each `WithBuildEnvironment` project gets
its own watcher, because an environment applies to a whole process. Preflight evaluates every watched project
twice, as Aspire's build would (global properties) and as the watcher will (environment), even when nothing
is passed, and watches it only when the graphs match, tolerating the watcher's own adaptations. Every option
below keeps one evaluation per project for the graph, isolation (DQ-9), and the agent checks (optimized
builds, disabled startup hooks or metadata updates), plus the check of the temporary `.slnx` that
multi-project groups build through (SDK selection and the starting folder; solution-level properties are not
modeled in v1, decided in PR 2's decision review on 2026-12-09). No first-party integration calls
`WithBuildEnvironment`.

| Option | Pros | Cons |
|---|---|---|
| **P1. Prove the match** (baseline): compare the two evaluations | Watches non-Debug runs and `WithBuildEnvironment` projects; compares whole graphs, including referenced projects; implemented and tested in the spike | A second evaluation of every watched project; extra watchers per configuration and per `WithBuildEnvironment` project; the comparison's tolerances and the non-Debug adaptations to maintain and test |
| **P2. In v1, watch only contexts that pass nothing to the watcher**: the Debug configuration without `WithBuildEnvironment`; other projects run unwatched with a notice (D13), and support can widen later | No precedence comparison, configuration split, or dedicated build-environment watchers; no non-Debug adaptations; smaller test matrix | Non-Debug runs and `WithBuildEnvironment` projects are not watched in v1; file-based apps still need their environment adaptations, which the single evaluation checks |
| **P3. Check the passed values instead of comparing graphs**: one evaluation in the watcher's context; watch only if every project keeps each passed value (a project that overrides one would build differently) and no reference changes global properties (the spike's adapter already rejects those) | P1's scope without the second evaluation | Not proven equivalent to P1: it assumes that, for evaluation, an environment value acts like a global property unless a project overrides it or a reference removes it, which MSBuild owners should confirm (W8 already needs their review) |

**Decided (2026-11-30): P3** (D25), pending confirmation by MSBuild owners (W8). PR 2's decision review
(2026-12-10) made the check precise: a project fails it when an evaluation-time assignment gives a passed
property a different value, even if a later assignment restores it; same-value assignments pass.

**Revised (2026-12-16): P2** (D25), in PR 2's review of evaluation findings. Nine of the fifteen findings of
PR 2's reviews were in the model of MSBuild that P3 needs, most recently a temporary override in a file-based
app, projects reached through symbolic links, and references that skip framework negotiation. The watcher's own
builds don't follow one model either: SDK 11's `dotnet build` and `dotnet run` make a `Configuration`
environment variable a global property, while the watcher's in-process design-time builds keep it an environment
value, and the temporary `.slnx` makes `Configuration` and `Platform` global (section 7.3). When the watcher gets
nothing that a project can override, its builds and Aspire's evaluate each project from its own files, so D25
checks the final values that watching needs instead of proving equivalence. Aspire's ordinary builds keep
passing `--configuration Debug`, so a project that changes its configuration only temporarily during evaluation
builds differently under watch (a documented limitation). Not chosen: keeping P3 and fixing each finding;
isolating watched outputs (DQ-9 option C), which would keep `WithBuildEnvironment` projects watchable at DQ-9
C's costs; and also dropping `--configuration Debug` from ordinary builds when it is the default, which would
remove the limitation but change `main` for projects that set their own configuration.

**Affects:** W8 (evaluation), W11 (planner and grouping), W12 (watcher environment, `compatibility`
scenario).

### DQ-4 What core extensibility should `Aspire.Hosting` expose for integration-owned lifecycles?

**Part 1: the form of the core seams.** The spike gives `Aspire.Hosting.Dotnet` no `InternalsVisibleTo`
access to core (the original plan recorded "public seams, not production `InternalsVisibleTo`" as a
decision), so it added public experimental APIs, all under `ASPIREWATCH001`:
`ResourceLifecycleCommandOverrideAnnotation`, `ResourceSnapshotProjectionAnnotation`,
`ResourceNotificationService.GetCurrentStates`, `ResourceDependencyWaitFilterAnnotation`,
`ResourceCommandService.TryCancelPendingStartAsync`, `ResourceStartCancellationResult`, and
`DistributedApplicationOptions.DefaultResourceWatchEnabled`. Only the last is watch-specific. The
[alternative spike][alt-spike] added the same lifecycle-command override and snapshot projection. Core
already grants `InternalsVisibleTo` to several shipping integration packages, including a language
integration (`Aspire.Hosting.Blazor`, `Aspire.Hosting.Go`, `Aspire.Hosting.EntityFrameworkCore`, and
`Aspire.Hosting.Qdrant` in `Aspire.Hosting.csproj`). The snapshot projection rewrites every publication of a
resource, including the core states that `WaitFor` and failure detection rely on; the spike's first
projection hid `FailedToStart` and `Waiting` until review caught it. Projections and overrides are "last
annotation wins" with manual chaining, and an override added after DCP preparation silently has no effect.
No API review has happened.

| Option | Pros | Cons |
|---|---|---|
| **A. Land the fine-grained hooks** (baseline), after API review, under a generic diagnostic ID instead of `ASPIREWATCH001` | Small, already-exercised seams; each testable alone; other proxy or launcher integrations can use them | The snapshot projection is a very broad hook with hard-to-enforce purity and composition rules; several overlapping concepts for API review; graduation tied to whichever consumer matures last |
| **B. One higher-level seam**: an integration-supplied lifecycle owner for an executable resource (start/stop/restart/rebuild handlers plus a separate "application state source" merged with core state by rules core owns) | Core keeps control of its state machine; one concept to review and document; composition rules defined once | New design work and a larger single API; less proven than the spike's hooks; may still need `GetCurrentStates` and wait control |
| **C. Keep service watching in core `Aspire.Hosting`** so no public seams are needed | No new public API | Contradicts D1/D5 (the language package owns watch); pulls payloads and watch code into core |
| **D. Internal seams plus `InternalsVisibleTo` for `Aspire.Hosting.Dotnet`** (the precedent of Blazor, Go, EF, and Qdrant) | No public API review for watch-only seams; the broad projection hook stays internal and can change freely; W3 and the W24 review shrink | Lockstep versioning between core and the package; seams unavailable to third-party integrations; reverses the original plan's decision |
| **E. A, but replace the snapshot projection with an application-state source** that core merges with its own states by rules core owns | Keeps the low-risk hooks both spikes needed; integrations cannot mask core states such as `Waiting` and `FailedToStart`; the precedence rules overlap the specification W10 needs anyway | The state source is new design work; W3 and W10 grow; API review still covers several concepts |

**Decided (2026-12-01): E** (D27). D was rejected because avoiding `InternalsVisibleTo` proliferation is a
high-priority design principle.

**Part 2: should Stop cancel a start that is still waiting** (part of the spike's
`TryCancelPendingStartAsync` work)? It changes Stop for every resource: Stop is enabled in `Waiting`,
canceled starts end `NotStarted` instead of `FailedToStart`, and Stop of a missing DCP object succeeds.
Options: (1) land as a general improvement (baseline); (2) use cancellation only from integration-replaced
Stop commands; (3) a narrower rule (cancel only during the dependency wait) with a much smaller
`PendingStartRegistry`; (4) defer to after v1, which would change D15.

**Decided (2026-12-01): option 1** (D28).

**Part 2 follow-up: Stop while a resource shows `UnresolvedParameters`** (2026-12-07).
[#22291][aspire-22291], which landed after D28, added that state for a start blocked on a missing parameter
value; `main` treats it like `Starting`, so the dashboard offers no Stop. A start waits for parameters either
in connection-string handlers, before its dependency wait (database passwords usually block there), or
during configuration resolution, after the spike's cancellation cutoff (variables and arguments that read a
parameter). The CLI and MCP run Stop whatever the command's published state; on `main` such a Stop waits until
the value arrives. Options: (A) keep D28 as written, and have a CLI or MCP Stop that reaches a start past the
cutoff return at once with a message naming the missing parameters; (B) move the cutoff to just before DCP
creates the object and offer Stop in this state; a canceled resolution then leaves what a failed one leaves
today (cached callback results and certificate files that the next start replaces, and container-network
tunnel endpoints); (C) offer Stop in this state only before the cutoff, so it appears and disappears within
one state.

**Decided (2026-12-07): A** (D55), with B as a follow-up issue.

**Part 3: the application-state contract** (2026-12-07). The published state carries two meanings: what core
is doing (`NotStarted`, `Waiting`, `UnresolvedParameters`, `Hidden`, and core's own `Starting` and
`Building`), and what the running process is doing (`Running`, `Stopping`, `Finished`, `Exited`,
`FailedToStart`, custom states). For an ordinary executable, the process that core launches is the service; a
watched service has a proxy in between. DCP rewrites state, exit code, PID, and timestamps on every update,
and core starts every update from the last published snapshot, so core must record the proxy's state per
instance to tell a DCP observation from its own earlier output (the spike recognized DCP snapshots by their
`executable.pid` property and kept the proxy's state in hidden `dotnet-watch.transport.*` properties). Readers
of the published state fall into two groups: readers that want the service (`WaitFor`, health checks, HTTP
commands, `WaitForCompletion`, `aspire wait`, the dashboard), which behave better with the application's
truth, and readers that manage the process (core's built-in Start, Stop, Restart, and Rebuild, and start
detection for deferred JavaScript installers, [#21504][aspire-21504]).

| Option | Pros | Cons |
|---|---|---|
| **A. Core asks the integration** on every update, passing the proxy's recorded state; the callback returns a state or nothing | Decides from the exact DCP observation, with no stale window; ports from the spike | Integration code runs under core's notification lock, so it must be fast and pure, and core must contain its exceptions |
| **B. The integration pushes** a state that core keeps and merges | No integration code under the lock | Shows a stale state after an unexpected proxy exit or a new start, until the next push |
| **B′. A pushed state that core drops** when the proxy's run ends or core starts or stops the instance, unless marked as a planned replacement | No integration code under the lock, and no stale `Running` | A bigger API and more rules in core |
| **C. The spike's projection** with core-enforced guardrails (D27's fallback until this decision) | Most flexible | Very broad; core can't make integrations keep it pure |

Follow-up choices: one merged state, or a separate opt-in application state that readers choose to read (no
merging, but every service reader, including the dashboard, CLI, VS Code extension, MCP, and third-party code,
must change, and it reverses D27); for the merged state, which states a source may report (only custom states
plus `Starting`, `Running`, `Stopping`, and `FailedToStart`, or everything but core's phases); how core's
process readers stay correct (core reads its record of the proxy, integrations with a source must replace the
lifecycle commands, or documentation only); what a callback that throws does (fall back to the proxy's state,
fail the publication as command-state callbacks do, or fail the instance); and URL activity (follow the
published state, or keep following DCP's view of the proxy).

**Decided (2026-12-07): A, with one merged state** (D50): core's own states win, sources can't report
`NotStarted`, `Waiting`, `UnresolvedParameters`, or `Hidden`, every other state is available to them, and a
source answers for its truth. Limiting sources to a few states was withdrawn: core
can't verify any state, `Running` included, so the limit forbade only true reports. Integrations with a source
replace the lifecycle commands, checked at startup (D51); a callback that throws falls back to the proxy's
state with one warning; URLs follow the published state.

**Part 4: the generic diagnostic ID** (2026-12-07). Candidates: `ASPIRELIFECYCLE001` (short, but the public
`Aspire.Hosting.Lifecycle` namespace is about the AppHost's lifecycle), `ASPIRERESOURCELIFECYCLE001`
(unambiguous, long), `ASPIREEXTENSIBILITY001` (names no feature, close to `ASPIREEXTENSION001`), the D46
callback under `ASPIREEXTENSION001` and the rest under a new ID, or a numbered family. No existing ID covers
resource lifecycle, commands, or state, and API review keeps an ID to one feature ([#13290][aspire-13290-review]).

**Decided (2026-12-07): `ASPIRERESOURCELIFECYCLE001`** (D53).

**Affects:** W2, W3, W10, W24 (API review), and every service-watch work item.

### DQ-5 What is the scope of default-on resource watching?

**Context.** The owner requirement is to always watch .NET projects inside the AppHost, with opt-in/out in
the AppHost. In the spike every Run-mode builder defaults `RunConfiguration.WatchEnabled` to `true`: plain
`dotnet run` of an AppHost, `aspire start` (detached), `Aspire.Hosting.Testing` integration tests, and CI
runs; after rebasing, `aspire test` runs too ([#21527][aspire-21527] landed after the spike). Only IDE-owned
runs, `--no-build`, and discovery or native-server launches suppress it (commit `398e805490` had to opt
repository tests out). Each watch group adds a watcher process
(MSBuild and Roslyn), project-input polling, and watcher-owned builds; startup cost against a plain run was
never measured (the spike's own review asked for it).

| Option | Pros | Cons |
|---|---|---|
| **A. Every Run-mode launch** (baseline) | One rule; matches the owner requirement literally | Integration tests and CI pay watcher cost and gain nondeterminism; test authors must opt out |
| **B. Developer runs only**: default-on for `aspire run`, `aspire start`, and direct AppHost runs; default-off for `Aspire.Hosting.Testing`, `aspire test`, and when a CI environment is detected | Keeps tests and CI deterministic and fast | More rules to document; detection heuristics (CI variables); test hosts still need an explicit opt-in path |
| **C. Hosting default stays `false`; launchers opt in** (the CLI, and later IDE tooling, project `AppHost:Run:WatchEnabled=true` unless the user configured it) | Simple; library default unchanged for tests and custom hosts | Plain `dotnet run` of an AppHost does not watch; contradicts "the AppHost decides, the CLI stops deciding" |

**Decided (2026-11-30): developer runs only, without CI detection** (option B without its CI part; D21), plus
a per-run CLI switch (D22, D23).

Any option also needs a **performance gate** before default-on ships (W22): startup, memory, and
steady-state CPU against plain runs on representative hardware.

**Affects:** W4 (resolution order; it can land first because the default stays `false`), W11 and W12 (test
hosts), W16 (`aspire test`), W22 (budgets), W26 (enablement).

### DQ-6 How is AppHost-edit watching activated, and what do C# AppHost edits do until it ships?

**Context.** On `main`, `features.defaultWatchEnabled` (default off) runs a project-based C# AppHost under the
SDK's `dotnet watch` (not in `aspire test` runs or when the VS Code extension launches the AppHost; service
behavior in DQ-8) and turns on a TypeScript AppHost's native watch; [aspire.dev][hot-reload-docs] documents
that. The flag replaced `aspire run --watch` in September 2025 ([#11633][aspire-11633]): the owner asked to
remove the option and gate watch behind a flag, off "for now", to dogfood it "before we turn it on by
default" ([#11632][aspire-11632]). With `--non-interactive`, the SDK watcher restarts the AppHost after edits
that cannot take effect, but the CLI connects to a C# AppHost once and does not reconnect after such a restart
(the TypeScript path does). The spike adds `aspire run --watch[=bool]`, redefines both as **AppHost edits
only**, and reconstructs C# AppHosts through `host` (D4, D14). Measured on a 2-core Linux VM at spike commit
`dd4b6f716`, an AppHost edit was detected after about 45 s and the replacement took another 60-70 s. The
re-landed design detects and rebuilds in the CLI instead (D29). The owner's open question was whether watch
becomes the default or `--watch` goes away.

**Part 1 decided (2026-11-30):** C# AppHost-edit watching is built after W26 (D20). Part 2 is three
questions: the CLI controls (2a), the persistent default for AppHost edits (2b), and what C# AppHost edits do
until W19-W20 ship (2c).

**Part 2a: CLI controls.** Resource watching is on by default (D21), and a per-run switch turns that default
off (D22, D23); its name was left to this question.

| Option | Pros | Cons |
|---|---|---|
| **1. Two separate controls** (baseline plus D22): `--watch[=true\|false]` for AppHost edits only, and a new switch for the resource default | Each flag does one thing; matches the spike | Two flags; `--watch false` leaves services watched, which users reaching for an opt-out will not expect |
| **2. One three-state `--watch`**: without it, the AppHost decides resources and the persistent default decides AppHost edits; `--watch` adds AppHost edits; `--watch false` turns both off, as D22's switch | One flag; the opt-out users reach for works; no new name | Asymmetric; AppHost edits without service watching need `AppHost:Run:WatchEnabled=false` from configuration; `WithWatch(true)` resources stay watched |
| **3. Two explicit scopes** (`--watch-apphost`, `--watch-resources`); a bare `--watch` fails | Unambiguous and symmetric; room for more scopes | Long flags; differs from the spike; an error on the spelling users try first |
| **4. Watch everything by default**; `--watch false` turns both off | One "watch is on" story | Every AppHost edit costs a rebuild and a full replacement; latency unmeasured (D29 gate); an extra observer and rebuild in every run; C# behavior changes again when W19 ships |

**Decided (2026-12-01): 2**, then revisited the same day: `aspire run --watch` was removed in
[#11633][aspire-11633] at the owner's request ([#11632][aspire-11632]), so option 2 would bring back an opt-in
the owner had removed.

| Revisit option | Pros | Cons |
|---|---|---|
| **Keep option 2** | A per-run opt-in for AppHost edits | Re-adds an option the owner removed; redundant if AppHost-edit watching is ever on by default; a bare `--watch` stops reaching the AppHost |
| **Keep option 2, pending owner confirmation** | No building on a contested CLI shape | One more open item |
| **Opt-out only: `--no-watch`**, which turns off AppHost-edit watching and the resource default for one run; only the persistent default turns AppHost-edit watching on | Matches the owner's direction and a later default flip; same style as `--no-build`; a bare `--watch` still reaches the AppHost | No per-run opt-in for AppHost edits (as on `main`); differs from both spikes |

**Revisit decided (2026-12-01): opt-out only** (D30).

**Part 2b: the persistent default for AppHost edits** (what applies without `--watch`). `aspire config set
features.defaultWatchEnabled true` writes the repository's `aspire.config.json`, which is usually committed and
so applies to the team; `--global` writes the user's `~/.aspire/aspire.config.json`. The CLI also reads
`features__defaultWatchEnabled` from the environment, below both files. [aspire.dev][hot-reload-docs]
documents the flag as the way to watch C# and TypeScript AppHosts and C# project resources; with D21 and D23,
only AppHost edits are left for it. The `features` section is described as flags for "experimental or
optional features", but it already holds long-lived preferences (`updateNotificationsEnabled`,
`showDeprecatedPackages`, `gitWorktreeIsolationEnabled`). In every option, an explicit `--watch` or
`--watch false` wins, and a persistent off switch for resource watching stays in the AppHost's configuration
(D23).

| Option | Pros | Cons |
|---|---|---|
| **A. Keep `features.defaultWatchEnabled`**: `true` acts like `--watch` (baseline) | No new key or migration; reads naturally under D30 ("`--watch` by default"); existing users keep the nearest equivalent | Stays among feature flags; can be misread as turning service watching on; `false` does not mean `--watch false` |
| **B. A new dedicated key** (for example `watch.appHost` in `aspire.config.json`), with `defaultWatchEnabled` as a deprecated alias for a while | Self-describing name outside the feature flags; a home for later watch settings (polling, manual trigger) | Migration and documentation churn; two names during the alias period; a name to agree on |
| **C. AppHost-edit watching on by default**; a persistent setting or `--watch false` turns it off | One "everything is watched" story; answers the owner's question | Each successful AppHost build replaces the generation, which restarts non-persistent containers (data without volumes is lost); latency unmeasured (D29 gate); TypeScript AppHosts change at once and C# AppHosts again after W19 |
| **D. No persistent default**: only `--watch`; `defaultWatchEnabled` is retired with a notice | One control; least code | Take-back for users of the documented workflow; runs not started by typing `aspire run` (TypeScript AppHosts launched by VS Code) lose AppHost watching unless the launcher passes `--watch` |

**Decided (2026-12-01): A** (D31). Option C stays possible later as a flip of the flag's built-in default
(`updateNotificationsEnabled` already defaults on) once the D29 gate has measured replacement latency; an
explicit `false` then opts out. These options were written for the first D30; under the revisited D30 there
is no `--watch`, so `true` turns AppHost-edit watching on and `--no-watch` overrides it for one run.

**Part 2c: until W19-W20 ship.**

| Option | Pros | Cons |
|---|---|---|
| **M1. Keep `main`'s legacy path for C# AppHosts until W19** (the SDK's `dotnet watch` when AppHost-edit watching is requested, with D19) | No take-back: `AddProject` services keep hot reload | Its problems last until W19: restarts end the `aspire run` session ([#13929][aspire-13929]), orphaned watchers after Ctrl+C ([#22627][aspire-22627]), Azure Functions wait for an IDE ([#14116][aspire-14116]), command-line exposure on unpatched SDKs; the SDK watcher's session looks IDE-owned (D8), so after W26 the flag turns V2 service watching off; two watch systems must honor `--no-watch` and `--no-build` |
| **M2. Retire the legacy path in W16; C# AppHost edits need a restart**, with a one-time notice per run (as for native AppHost servers) | One watch system from W16 on; the CLI owns the AppHost process, so the legacy problems leave `aspire run`; simplest W16 and W19 | Take-back for C# AppHost users of `defaultWatchEnabled` until W19-W20 (no AppHost restarts; `AddProject` hot reload per DQ-8), with nothing in exchange until W26 |
| **M3. Keep the legacy path, fenced** so Aspire's service watching runs under it | No take-back, and V2 services are watched | Two watchers in one run; each AppHost restart tears down every watch group and still ends the CLI session (#13929); new code for a path W19 deletes |
| **M4. Keep the legacy path until W26, then retire it** (M1, then M2) | The take-back lands with default-on V2 hot reload; avoids the D8 inversion, which starts at W26 | The legacy problems last until W26; W16 must make the legacy path honor `--no-watch` and `--no-build`; C# users still wait from W26 to W19 |

**Decided (2026-12-01): M2** (D33). D18 (2026-12-02) moved payload packing to PR 5, with W16, so users can
opt into V2 service watching as soon as the legacy path retires; C# AppHost edits still need a restart
until W19 (PR 7).

**Affects:** W16 (CLI controls; retiring the legacy path), W18-W20 (AppHost generations), W24 (docs).

### DQ-7 How are C# AppHost edits detected?

**Context.** Under D14 the AppHost's hot reload is only a change signal: every metadata update replaces the
whole generation. Using `host` for that signal costs the U3 and U13 workarounds, AppHost compatibility
gates (Debug, a single target framework, a supported SDK major), and about 45 s of detection in the spike's
measurement, which the CLI analysis attributes to `host` itself. `host` provides no status events (U13), so
the spike adds a `MetadataUpdateHandler` and a `[ModuleInitializer]` to `Aspire.Hosting`: code that runs at
load time in **every** AppHost (a no-op unless the run is CLI-owned), restores MSBuild variables the
watcher leaked (U3), and sends fire-and-forget `HostStarted`/`ModelInvalidated` messages to the CLI over a
private channel. If `HostStarted` is lost, the first generation waits out the 120-second startup timeout and
a replacement waits with no deadline. The [alternative spike][alt-spike] uses the same mechanism. Of the
spike's 60-70 s replacement, most is the AppHost rebuild and every watch group's fresh initial build.

| Option | Pros | Cons |
|---|---|---|
| **A. `host` plus a module initializer and handler in `Aspire.Hosting`** (baseline) | Works for every C# AppHost without extra references; rude edits and method edits both detected by the watcher | Load-time code and environment mutation in a shipping library (CA2255 suppressed); private IPC in core; a lost `HostStarted` delays startup until the timeout; all `host` composition risks |
| **B. `host` plus a detector injected only for CLI-owned watch runs** (a startup hook or assembly supplied through `DOTNET_STARTUP_HOOKS`) | Nothing runs in ordinary AppHosts | Startup hooks are another moving part (U1 shows their limits) and must coexist with the hot reload agent's hook; `host` composition risks remain |
| **C. `host` with upstream status and control pipes** (U13) | No Aspire code inside the AppHost for detection | Upstream dependency; U3 still needs the environment restore |
| **D. No `host`: the CLI observes the AppHost's evaluated inputs** (reusing the W13 observer), builds the AppHost itself, and replaces the generation only after a successful build | No module initializer, no `host` composition (U3, U13), fewer AppHost gates; detection latency bounded by polling plus build time; the AppHost runs exactly as in a normal run | The CLI must evaluate the AppHost's inputs; observer code is shared across packages or duplicated; build-failure UX must be built (the old generation keeps running); no AppHost hot reload at all (D14 does not use it); latency must be measured before choosing |
| **E. Decide when PR 7 starts**, after measuring D and checking U13 | Nothing before W26 depends on it; better information | PR 7's shape stays uncertain |

**Decided (2026-12-01): D** (D29), with a measurement gate before W18. C is a conditional later step: under
`host` the watcher owns the AppHost process, so adopting it means a second ownership model in the CLI, and D
remains the fallback for older SDKs. Later finding (2026-12-02): Windows does not let the rebuild overwrite
a running AppHost's files, so under D each generation runs from a copy of the build output (DQ-16, D42)
rather than exactly as in a normal run.

**Affects:** W18, W19, W27.

### DQ-8 What happens to legacy `AddProject` resources and `defaultWatchEnabled` users?

**Context.** `AddProject` is deprecated on `main` ([#21360][aspire-21360]) but still supported. With
`features.defaultWatchEnabled`, `aspire run` runs a project-based C# AppHost under the SDK's `dotnet watch`
(DQ-6 lists the exceptions). Because the AppHost has the `Aspire` project capability, that watcher starts its
Aspire execution service and injects `DEBUG_SESSION_PORT`, `DEBUG_SESSION_TOKEN`, and
`DEBUG_SESSION_SERVER_CERTIFICATE` without a capability list (U13). The AppHost treats this as a
capability-less IDE session and sends its IDE-launchable project resources to that watcher, which can launch
only projects in the AppHost's `ProjectReference` graph:

- Referenced projects (`AddProject<T>` resources) are hot reloaded by the watcher. `AddProject`-family
  resources that stay on the process path (persistent, `WithTerminal`) restart on change through
  `dotnet watch --no-hot-reload`, except file-based ones, which are not watched.
- Path-based resources whose project the AppHost does not reference, which includes every template service
  (`AddDotnetProject`), are rejected: the watcher reports "not found in the project graph" and the service
  fails to start ([#20997][aspire-20997]; [#13207][aspire-13207] reports the same for `AddCSharpApp`). Any
  `WithBuildEnvironment` resource fails AppHost startup, because a capability-less session selects build-only
  coordination, which rejects it. File-based and process-launched `AddDotnetProject` resources run
  unwatched.

Service environment then travels as in U1. Unpatched SDKs put it on service command lines
([dotnet/sdk#57001][sdk-57001] shows this with 10.0.302): CVE-2026-69806 (advisory
[dotnet/sdk#56167][sdk-56167], rated for Linux) affects 10.0.100-10.0.110 and all of 10.0.3xx, and is fixed in
10.0.111 and 10.0.400 ([dotnet/sdk#56198][sdk-56198] for 11.0); both pinned sources have the fix. After Ctrl+C,
the watcher can outlive the run and restart the AppHost by itself ([#22627][aspire-22627], reported on 17.0.0).
Apart from the reported issues, this comes from reading `main` and the watcher sources, not from running them.
The spike fences the injected session settings (U13), leaves `AddProject` resources unwatched with a migration
notice, and retires the legacy path; the requester confirmed that for the spike's scope (D17).

| Option | Pros | Cons |
|---|---|---|
| **A. Unwatched with a migration notice** (baseline) | One watch mechanism; nothing new on a deprecated API and no risk to its launch path; the notice nudges migration | No CLI hot reload until an app migrates (IDE hot reload still works); mixed apps lose watching on parts shared with `AddProject` resources (D16) |
| **B. Per-project SDK `dotnet watch` for `ProjectResource`** (extend `main`'s `DOTNET_WATCH` launch branch, with hot reload, whenever resource watching is on) | `AddProject` apps get hot reload without migrating; reuses a core code path | A second watch system in core: independent parallel builds per project (shared projects race), an extra build at startup, no status for the dashboard or CLI notices, lifecycle commands act on the watcher process; Functions and MAUI need exclusions |
| **C. Extend the new coordinator to `ProjectResource`** | One mechanism for all .NET projects; mixed apps fully watched | Reaches only apps that reference `Aspire.Hosting.Dotnet` unless watching moves into core (against D5); new core seams to take over `ProjectResource` launches (D27); different launch metadata; Functions and MAUI exclusions; the largest scope, on a deprecated API |
| **D. A, plus automated migration** (a code fix or CLI command that rewrites `AddProject<T>` calls and adds the package) | Makes A cheap for most apps; helps the deprecation beyond watch | New tooling outside the watch feature (its own work item); no code-fix infrastructure in `src` today; typed builders, generics, and EF still need the guide |

**Long-term question decided (2026-12-01): A** (D34).

**Short-term question for `main`.** `main` has the behavior above (#20997 and #22627 were reported against
17.0 builds), so the V2 failure needs its own decision before the re-landed design replaces the legacy path
(W1):

| Option | Pros | Cons |
|---|---|---|
| **S1. Keep `AddDotnetProject` resources off an SDK watcher's execution service**: when the AppHost runs under `dotnet watch` (`DOTNET_WATCH=1`) with injected session settings, start V2 resources as processes with coordinated builds, as when no IDE is attached | Template services start again, under `aspire run` and under a plain `dotnet watch` of the AppHost (the #20997 repro); `AddProject` users keep hot reload; a small hosting change, similar to the spike's fencing (U13) | V2 services stay unwatched on the legacy path; relies on `DOTNET_WATCH` to recognize the SDK watcher's session; leaves #22627 and the environment issues (U1, #57001) |
| **S2. Stop running C# AppHosts under `dotnet watch` from the CLI**, retiring the legacy path as the spike does (`defaultWatchEnabled` keeps only TypeScript native watching; a notice explains the change) | Removes #20997, #22627, and any remaining command-line exposure from `aspire run` at once; matches the target design | Takes hot reload away from `AddProject` users now; their way back is migrating to `AddDotnetProject` once V2 watching ships; a plain `dotnet watch` of the AppHost still fails for V2 services unless S1 is also done |
| **S3. Document the limitation only** | No code change | Template services keep failing with "not found in the project graph" |

**Decided (2026-11-30): S1** (D19), implemented in W1. D33 later retires the whole-AppHost path from
`aspire run` in W16, so after W16 D19 matters only for a plain `dotnet watch` of the AppHost.

**Short-term follow-up: other path-based `ProjectResource`s** (2026-12-07). The obsolete `AddCSharpApp` and
the deprecated `AddProject(name, path)` overloads create `ProjectResource`s, which D19 does not move: under the
SDK watcher's session, projects that the AppHost references are hot reloaded, others fail
([#13207][aspire-13207]), and file-based ones run unwatched. A C# AppHost compiles `Projects.*` types with the
absolute paths of the project references marked as Aspire resources, so a runtime check is possible, but it
misses indirect references, and plain `Microsoft.NET.Sdk` AppHosts mark none by default. Options: (a) don't
cover them; (b) run them all as processes, each under its own `dotnet watch --no-hot-reload`, so referenced
projects lose hot reload and get two builders; (c) check them against `Projects.*` in core; (d) as (b) or
(c), but launch with `dotnet run`, unwatched.

**Decided (2026-12-07): (a)** (D56).

**Affects:** W1 (short term), W11 (component rule, migration notice), W16, W24 (breaking-change notes).

### DQ-9 Can a project shared with an unwatched resource stay watched?

**Context.** Two build owners must not write the same files. The watcher builds every project in its graph,
including shared libraries such as ServiceDefaults, and rebuilds them after edits that hot reload cannot
apply. Aspire builds unwatched resources before the watcher starts (D7), and Rebuild can build them again
during the run, for V2 and legacy `AddProject<T>` resources. Both spikes (this one and the
[alternative spike][alt-spike]) group resources whose graphs share a physical project or overlapping output
folders, and keep the whole group on ordinary builds when any member is unwatched or members need different
build contexts. Templates reference one ServiceDefaults project from every service, so one unwatched resource
turns off watching for all of them: a `WaitForCompletion` migrator, `WithWatch(false)`, a persistent
lifetime, a custom launch tool, a project that fails D25's check, or any legacy `AddProject<T>` service. A
spike review comment raised this and suggested counting only overlapping output folders, or letting the
watcher own shared references; the spike kept the conservative rule (`712a2f9357`). Counting only output
folders changes nothing unless the outputs differ, which option C provides.

Verified with SDK 10.0.404 and 11.0.100 (plain builds and `dotnet run --no-build`, not under the watcher): an
`ArtifactsPath` environment variable moves a project's `bin`, `obj`, and restore files, and those of its
references, into a private tree that builds incrementally beside the ordinary outputs. Repositories that set
their own `ArtifactsPath` override the variable; `ArtifactsPivots` then separates only the compile outputs.
For file-based apps, SDK 11 honors `ArtifactsPath`, SDK 10 ignores it for the app itself (pivots work), and
`dotnet run --file --no-build` launches the file's most recent build.

| Option | Pros | Cons |
|---|---|---|
| **A. Exclude the whole component** (baseline, both spikes), with a notice that names the shared project | No concurrent writes from Aspire's own builds; simple; implemented and tested | Template-shaped apps lose all watching when one member is unwatched or any service uses `AddProject<T>`; components that share a project across build contexts lose watching |
| **B1. The watcher owns shared projects**: unwatched resources still build first at startup (D7); during the run, their Rebuild (V2 and legacy) uses `BuildProjectReferences=false` and waits while the watcher reports `building` | Template apps with a migrator and mixed legacy apps stay watched; Rebuild keeps working | A rebuilt unwatched resource picks up the watcher's build of the shared project; the watcher starts builds on its own, so waiting narrows the race but does not close it; new logic in the coordinated build and in core's legacy rebuilder; components across build contexts still lose watching |
| **B2. As B1 at startup, but Rebuild is refused** for unwatched resources that share a project with a running watcher (restarting the run rebuilds them) | Smallest change (the spike already intercepts Rebuild of unwatched resources); template and mixed legacy apps stay watched | Those resources cannot be rebuilt during a run; components across build contexts still lose watching |
| **C. Watched builds use a private output tree** (`ArtifactsPath`, or `ArtifactsPivots` when the repository sets its own artifacts path; a final-value check like D25's confirms the value survives); the conflict test becomes overlapping output folders | Nothing is shared, so template apps, mixed legacy apps, and components across build contexts stay watched; non-Debug watching works (DQ-14); Rebuild unchanged; IDE and terminal builds no longer collide with the watcher | First watched run of each group is a full build; extra disk; `AppContext.BaseDirectory` and its layout change unless the repository already uses an artifacts path; `dotnet-ef --no-build` and similar tools need the same variable; projects with their own output paths, and a file-based app used by watched and unwatched resources, keep A's rule; with pivots, restore files stay shared |

**Decided (2026-12-01): A** (D16). Non-Debug watching with shared output folders is DQ-14. `AddMsTest` test
projects count as unwatched members (DQ-18, D48).

**Affects:** W8, W11, W24 (document the rule next to `WithWatch(false)` and `WaitForCompletion`).

### DQ-10 How are watch end-to-end scenarios written and run?

**Context.** The spike's end-to-end suite is 15 C# Hex1b test classes that each run one scenario of a
3,368-line Python verifier in the Linux test container: 13 scenarios, 14 new PR-gated CI jobs. The verifier
relies on `/proc` process identity, `pidfd` signaling, and a POSIX PTY for CTRL+R and CTRL+C; it installs the
.NET 11 SDK at test time and creates fixtures inside the repository. The repository's CLI end-to-end tests
are C# Hex1b tests that run in Docker on Linux only (`cli-e2e-testing` skill), so no Hex1b-based suite covers
Windows or macOS. Process-driven C# tests against packed packages already run on Linux and Windows, and on
macOS outside pull requests (`Aspire.Templates.Tests`).

| Option | Pros | Cons |
|---|---|---|
| **A. Keep the Python verifier** (baseline), split into a harness module plus one module per scenario | Already written and passing on Linux; expressive process checks | A second language in the test suite; one opaque command per test; Linux-only |
| **B. Port to C# Hex1b tests** | One language and the repository's helpers; failures in xUnit | Porting about 3,400 lines; process checks rebuilt in C#; still Linux-only |
| **C. C# for the CLI-facing scenarios, real-watcher contract tests (W9) for service behavior**, keeping only a thin Linux-only process-cleanup check | Smallest end-to-end surface; most behavior covered by faster, cross-platform tests | Less end-to-end evidence for service scenarios; needs careful division of coverage |
| **D. Two layers**: process-driven C# scenarios for service behavior on Linux, Windows, and macOS, plus Hex1b on Linux for terminal scenarios only | Real end-to-end evidence on all three OSes, which W21 needs; one language; an existing cross-platform pattern | The most new harness code; slower and costlier Windows and macOS jobs; per-OS process checks |

**Decided (2026-12-01): D** (D37).

**Affects:** W7, W21, and the end-to-end part of every feature work item.

### DQ-11 How are compile errors in watched services surfaced?

**Context.** The status protocol reports whether a build failed (`build_complete`, for initial builds and
rebuilds) but carries no error text, and `hot_reload_applied` follows every apply attempt, including ones
blocked by compile errors (U4). Because of D7, the watcher's output is the only source of startup compile
errors. On `main`, when a coordinated build of unwatched services fails, Aspire scans the build resource's
stored output for `error CODE:` lines and puts up to 20 of them (or the output tail) into the failure
message (`DotnetProjectBuildCoordinator`); the exit code decides failure. Because of D11 and D12, the spike
prints only a pointer to the hidden watch resource's logs, and its hot reload notice reads as success. The
owner's review asked for "build failed for api: N errors (first: CS1525 ...), see resource logs" whenever the
CLI can tell; an earlier spike version printed `❌ Build error in api: Program.cs(16,54): CS1002` by reading
console output, which D11 removed.

| Option | Pros | Cons |
|---|---|---|
| **A. Pointer to the watch resource logs** (baseline; in effect, wait for upstream) | No parsing; already built | Misses the owner's request; errors only on a hidden resource; hot reload compile errors read as success |
| **B. Summarize failed builds the way `main` does**: on `build_complete` with `success:false`, run `main`'s error-line extraction over the watch output; one terminal summary and the lines in the affected services' logs; state from the protocol only | Meets the owner's request where the protocol can tell; watched and unwatched failures look alike; no extra build | Best-effort text (localized messages pass through); a group's errors show for all its services; hot reload compile errors stay undetectable |
| **C. Run an Aspire-owned diagnostic build on failure** to get structured diagnostics | Accurate, structured errors | An extra build per failure; must not write the watcher's outputs; still nothing for hot reload attempts |
| **D. Parse watcher output continuously** for the terminal | Also catches compile errors in hot reload attempts | Reverses D11 (text decides state); fragile across SDK versions and locales; console lines cannot be correlated with status events |

Every option adopts structured errors when U4 ([dotnet/sdk#56966][sdk-56966]) ships (W27).

**Decided (2026-12-01): B** (D35).

**Affects:** W9 (interpreter), W12 (notices and logs), W15 (terminal).

### DQ-12 What is the public API shape for per-resource watching?

**Context.** The spike adds `WithWatch(bool enabled = true)` (polyglot `withWatch({ enabled })`) and a public
`DotnetProjectWatchAnnotation`. `WithWatch(true)` means "watching is required, fail otherwise", while the
implicit default means "best effort"; `WithWatch(false)` opts out. A bare `WithWatch()` therefore means
"fail if this cannot be watched", and there is no best-effort opt-in when the AppHost default is off. After
D32 the vocabulary is "watch". Aspire precedents: a bool (`WithEndpointProxySupport(bool)`), enums
(`WithLifetime(ContainerLifetime)`, `WithImagePullPolicy`, exported to TypeScript as enums), and verbs
(`WithExplicitStart()`, `ExcludeFromManifest()`, `DisableForwardedHeaders()`). Neither per-resource API was
marked experimental, and no API review happened.

| Option | Pros | Cons |
|---|---|---|
| **A. `WithWatch(bool enabled = true)`, `true` = required** (baseline) | Smallest surface; already exported to polyglot and tested | `WithWatch()` reads as "turn on" but means "fail if impossible"; no best-effort opt-in |
| **B. `WithWatch(bool enabled = true)`, `true` = best-effort opt-in**; no requirement | The bool means what it says; simplest model | Amends D13: an unwatchable resource can no longer fail startup; tests cannot enforce watching |
| **C. An enum, `WithWatch(WatchMode.Disabled \| Enabled \| Required)`** (`Enabled` is best effort) | Every behavior explicit; follows `WithLifetime`; room for later modes | A new public enum; the common opt-out is wordier |
| **D. Verbs: `WithWatch(bool required = false)` and `WithoutWatch()`** | Each call states its intent; the opt-out reads like other Aspire opt-outs | Two members, and "last call wins" spans both; two polyglot exports |

Renaming `enabled` to `required` was also considered: alone, it makes `WithWatch(required: false)` read as
"best effort" while it turns watching off, and making the name honest needs a separate opt-out (option D).

**Decided (2026-12-01): A** (D36). The annotation becomes internal, and the docs say that `true` means required.

**Affects:** W4, W11, W24.

### DQ-13 Does the per-run switch beat an AppHost-wide setting in code?

**Context.** D22 adds a CLI switch that turns the resource-watch default off for one run; a resource's own
`WithWatch` choice still applies. D3's order today is: the AppHost-wide code option
(`DefaultResourceWatchEnabled`), then the `AppHost:Run:WatchEnabled` setting (from `appsettings.json`,
environment variables, or the command line), then the built-in default (D21). In the spike, a resource
without its own choice is unwatched whenever that default is off, and a `WithWatch(true)` resource is
still watched. The CLI already passes the AppHost a private suppression value for `--no-build`. The
switch's name, and how it relates to `--watch`, are settled with DQ-6 (D30: the switch is `--no-watch`).

Aspire's precedent runs the other way: developer-certificate trust and HTTPS termination resolve
configuration first (`ASPIRE_DEVELOPER_CERTIFICATE_DEFAULT_TRUST`,
`ASPIRE_DEVELOPER_CERTIFICATE_DEFAULT_HTTPS_TERMINATION`), then the code option
(`TrustDeveloperCertificate`, `DeveloperCertificateDefaultHttpsTerminationEnabled`), then the built-in
default (`DeveloperCertificateService`). `AllowUnsecuredTransport` and `ASPIRE_ALLOW_UNSECURED_TRANSPORT` can
each turn unsecured transport on. No existing Aspire setting lets the code option beat configuration.

| Option | Pros | Cons |
|---|---|---|
| **A. The switch beats the AppHost-wide setting from any source.** Order: the resource's choice, then the per-run switch, then the AppHost-wide setting (code, then configuration), then the built-in default. A new environment variable gives the same per-run override without the CLI (plain `dotnet run`, scripts). | The switch always works; one rule to explain | Changes D3's order; adds a public environment variable, because the existing setting can also come from `appsettings.json`, which is AppHost-wide, not per run |
| **B. The switch only sets `AppHost:Run:WatchEnabled=false`** for the run; D3's order is unchanged, so the code option still wins. The setting is the documented equivalent without the CLI. | No new precedence rule or variable | The switch has no effect when the AppHost enables watching in code, and users must know where their default comes from; the reverse of Aspire's precedent |
| **C. Follow the developer-certificate precedent.** Configuration beats the code option: `AppHost:Run:WatchEnabled` from any source overrides `DefaultResourceWatchEnabled`, which overrides the built-in default. The switch sets the setting to `false` for the run; `AppHost__Run__WatchEnabled=false` is the equivalent without the CLI. | Consistent with Aspire and with common CLI conventions; the switch always works; no new variable | Reverses D3's order; an `appsettings.json` value also beats the code option, as it does for developer certificates |

Each option turns watching off only, as D22 describes; a form that also turns it on can be added later.

**Decided (2026-11-30): C** (D23). D32 later renamed the key `AppHost:Run:DefaultResourceWatchEnabled`.
Amended 2026-12-02 after review of the plan: an environment variable that sets the key loses to arguments
passed to the AppHost, because `DistributedApplicationBuilder` adds the command line last, so the switch is
a private value that core applies after configuration (D23). The order among configuration sources and the
code option is unchanged.

**Follow-up: invalid values** (2026-12-07). `main` parses `AppHost:Run:WatchEnabled` with `bool.TryParse`, so
anything else, including `1`, means `false`. `DeveloperCertificateService` reads its settings with the shared
`GetBool`, which also accepts integers and ignores other values, falling through to the code option; other
settings on `main` turn invalid values into `false` or fail startup. After W26 the key's main use is opting
out. Options: (A) an invalid value means `false`, with a warning (fails safe for opt-outs, but a typo beats a
valid `true` in code); (B) it is ignored, with a warning (a bad value never overrides code, but a mistyped
opt-out leaves watching on); (C) startup fails; (D) parse with `GetBool` first, then A or B for the rest.

**Decided (2026-12-07): D with B** (D54).

**Affects:** W4 (resolution order; invalid values, D54), W11 (policy), W15 (the invalid-value warning in the
terminal), W16 (CLI switch), W24 (docs).

### DQ-14 How are non-Debug configurations watched when the watcher shares output folders?

**Context.** Hot reload needs unoptimized code, so for non-Debug configurations (an AppHost built in Release,
for example) the spike passes `Optimize=false` through the watcher's environment. With DQ-9's
decision (D16), the watcher writes the same output folders as ordinary builds, IDE builds, and
`dotnet publish`, and MSBuild's up-to-date check ignores `Optimize` (U18). Verified with SDK 10.0.404 and
11.0.100: when ordinary Release outputs exist, a Release build with `Optimize=false` from the environment
compiles nothing, so watched services run optimized code while the watcher, which decides from evaluated
properties, treats them as hot-reloadable; and once a watched build compiles unoptimized code, later ordinary
Release builds keep it and `dotnet publish -c Release` ships it. `EnableHotReloadInRuntimeConfigDevFile` is
not affected (the SDK hashes it for its runtime configuration files), and Debug watching is not affected.

| Option | Pros | Cons |
|---|---|---|
| **N1. Watched non-Debug builds use a private output tree** (`ArtifactsPath` through the watcher's environment, or `ArtifactsPivots` when the repository sets its own artifacts path; a final-value check like D25's confirms the value survives); Debug keeps the shared folders (D16) | Watched services always run unoptimized code; ordinary outputs and publishes are never touched; the mechanism is verified (DQ-9 option C) | For non-Debug watched runs: a full first build per group, extra disk, a different `AppContext.BaseDirectory` and layout unless the repository already uses an artifacts path, and `dotnet-ef --no-build` needs the same variable; a second output arrangement to test |
| **N2. Do not watch non-Debug configurations in v1**: such resources run unwatched with a notice (D13), `WithWatch(true)` fails, and the non-Debug adaptations (`Optimize=false`, `EnableHotReloadInRuntimeConfigDevFile=true`) wait for a later release | Simplest; nothing to leak; fewer watcher configurations and tests | An AppHost run in a non-Debug configuration watches nothing; narrows D25 |
| **N3. Make `Optimize` part of the up-to-date check**: the watcher's environment adds an Aspire targets file (`CustomAfterMicrosoftCommonTargets`) that adds `Optimize` to the items `_GenerateCompileDependencyCache` hashes, so switching between watched and ordinary builds recompiles | Keeps the normal output layout; verified on both SDKs: a watched build recompiles unoptimized code, a repeat is incremental, an ordinary build afterwards recompiles optimized code, and publish ships optimized code | Every switch between watched and ordinary non-Debug builds recompiles the watched graph in place; an IDE or terminal build during a watched run flips the outputs under running services; depends on an internal (underscore-prefixed) target and item, so contract tests must cover each SDK; a repository that sets `CustomAfterMicrosoftCommonTargets` falls back (a final-value check like D25's) |

Also considered: cleaning outputs before or after a watched run (cannot cover IDE builds or a killed run),
and documenting the behavior (ships unoptimized code).

**Decided (2026-12-01): N2** (D26). Configurations other than Debug, including custom ones, run unwatched in
v1. N1 and N3 stay available for a later release; a fix for U18 would make in-place non-Debug watching
simpler.

**Affects:** W11 (eligibility), W12 (watcher environment; the `compatibility` scenario), W24 (docs), U18.

### DQ-15 How are the watch settings named so their scope is obvious?

**Context.** After D30 and D31, `features.defaultWatchEnabled` (CLI configuration) turns AppHost-edit
watching on, while the resource-watch default is `DefaultResourceWatchEnabled` in code and
`AppHost:Run:WatchEnabled` in configuration, read back as `RunConfiguration.WatchEnabled`. Three things
confuse: `defaultWatchEnabled` and `DefaultResourceWatchEnabled` are one word apart but control different
things; `AppHost:Run:WatchEnabled` reads like "watch the AppHost" but controls services; and the configuration
key and the code option control the same thing under different names. `AppHost:Run:WatchEnabled` and
`RunConfiguration.WatchEnabled` shipped in 13.5 under `ASPIREWATCH001`, but nothing on `main` sets or reads
them; `DefaultResourceWatchEnabled` exists only in the spike; `defaultWatchEnabled` is documented on
aspire.dev.

| Option | Pros | Cons |
|---|---|---|
| **A. Keep the names**, explained in docs and help | No renames or aliases | All three confusions stay |
| **B. One name for the resource default everywhere**: `DefaultResourceWatchEnabled` in code, `AppHost:Run:DefaultResourceWatchEnabled` in configuration, and the matching `RunConfiguration` property; no alias, because the old names do nothing on `main` | Removes the misleading key and the code/configuration mismatch; cheap | Changes a shipped experimental API (docs page, polyglot DTO); the CLI flag still does not say what it watches |
| **C. Scope names on both sides**: B, plus `features.appHostWatchEnabled` with `defaultWatchEnabled` as a deprecated alias for a release or two | Every name states its scope | B's cost plus a CLI migration; amends D31 |
| **D. "Hot reload" for services, "watch" for the AppHost**: `DefaultHotReloadEnabled` in code, configuration, and run configuration; the per-resource verb per DQ-12 | Two words for two behaviors; no CLI migration | "Hot reload" undersells the restarts after edits it cannot apply; "watch" remains in `ASPIREWATCH001`, the hidden `dotnet-watch` resources, and `--no-watch`; pre-empts DQ-12 |

**Decided (2026-12-01): B** (D32). Exact names go through API review (W4).

**Affects:** W4 (names), W11 (policy), W16 (CLI projection), W24 (docs).

### DQ-16 How does the CLI rebuild a C# AppHost while it runs?

**Context.** D29 rebuilds the AppHost into its output folder while the old generation runs from that folder,
and replaces the generation only after the build succeeds. Windows locks the files that a running .NET
application has loaded: rebuilding a console app while it ran (SDK 10.0.404) retried the copy (MSB3026),
then failed after about 10 s (MSB3027, MSB3021), and the app kept running. ASP.NET Core documents the same
lock for IIS and offers [shadow copying][ancm-shadow-copy] for it. So under D29 as first written, every
AppHost edit on Windows would end in a failed build. Linux and macOS were not checked. Core reads the
AppHost's project directory and the DCP and dashboard paths from metadata compiled into the AppHost
assembly, not from the folder it runs from, so `AppHost:Path` and the values derived from it do not depend
on that folder.

The AppHost's build also builds the projects it references. The obsolete `Aspire.AppHost.Sdk` marks
`AddProject` references `ReferenceOutputAssembly=false`, which [still builds them][msbuild-projectreference],
and those services run from their own output folders ([launch recipes][launch-recipes]), so a rebuild that
must recompile a running `AddProject` service meets the same lock. Path-based `AddDotnetProject` services
need no reference.

| Option | Pros | Cons |
|---|---|---|
| **A. Two alternating output folders**: each rebuild writes to the folder that no generation runs from | Works on every OS; a failed build keeps the old generation; compilation stays incremental | Redirecting the output folder also redirects referenced projects unless the rebuild skips them; while a generation runs from the normal folder, other builds of the AppHost still collide with it; untested |
| **B. Each generation runs from a private copy** of the build output, the first included (shadow copying) | The same on every OS, and the rebuild never writes files that a running generation uses; builds are unchanged; other builds of the AppHost are not blocked by the running generation either; the copy is made while the old generation runs, so it adds latency, not downtime | One copy per generation, including at startup (cost not measured); the launch must point at the copy instead of the output folder |
| **C. Stop first on Windows**: stop the old generation, then build and start the new one | Simplest; no copies or launch changes; also covers running `AddProject` services, which stop with the generation | On Windows the AppHost is down for every build, and a failed build leaves nothing running, which loses D29's main benefit there; behavior differs by OS |
| **D. Build to a staging folder**, then copy into the output folder after the old generation stops | The AppHost starts as today | A's redirection problem; the copy lengthens downtime; an interrupted copy leaves old and new files mixed |
| **E. Rename locked files aside** before each build | Normal folder, build, and launch | Windows only; renaming files that the runtime holds open is untested; the old generation could load a newly built assembly that it had not loaded yet |

**Decided (2026-12-02): B** (D42), on every OS, for runs that watch C# AppHost edits. Its three follow-ups
were decided the same day.

**Starting a generation from its copy.** `main` starts a built C# AppHost directly: it reads `RunCommand`,
`RunArguments`, `TargetPath`, and `RunWorkingDirectory` from a cached MSBuild probe and applies `Project`
launch profiles itself. It falls back to `dotnet run` for file-based and multi-targeted AppHosts, `dotnet`
run commands without `exec`, other profile types (such as `Executable`), unreadable launch settings, and the
`dotnetAppHostDirectLaunchDisabled` setting; a direct launch joins the CLI's job object, while `dotnet run`
nests its own. Starting from a copy means the same launch with the paths into `TargetPath`'s folder
rewritten.

| Option | Pros | Cons |
|---|---|---|
| **L1. Direct launch only**; AppHosts that need the `dotnet run` fallback are not AppHost-watched | One launch path, with a normal run's environment, launch profile, and process lifetime | Those AppHosts, file-based ones included, are not AppHost-watched until the direct launch supports them |
| **L2. L1, plus `dotnet run --no-build` redirected to the copy** for those AppHosts | Every AppHost covered | A second launch path with a different process lifetime; redirecting through a global `OutDir` is unverified |
| **L3. L1, plus stop-first** for those AppHosts | Every AppHost covered without a new launch mechanism | Those AppHosts are down for every build, and nothing runs after a failed build |

**Decided (2026-12-02): L1** (D43). Later finding (2026-12-11): with SDK 11.0.100, `dotnet run --no-build
-p:OutDir=<copy>/` starts the copy's executable and writes nothing (checked with a console app, not an AppHost),
so L2's redirection works; D57 keeps the direct launch anyway, for its startup time. Review of the plan (2026-12-03) added two conditions. Generations need a
copy-safe launch, because the direct launch accepts any existing run command and a custom one could start
the normal output; rewriting custom commands was rejected, because a custom executable can load anything.
The CLI also queries the launch metadata again after every successful rebuild, because its in-memory cache
misses changes to imported files; querying only after observed changes, or reading the metadata from the
build, were not chosen.

**Where copies live.** `File.Copy` clones instead of copying bytes only within one volume: on Linux through
`copy_file_range` (.NET 7, on file systems such as Btrfs and XFS), on macOS APFS through `clonefile`
(.NET 8), and on Windows ReFS and Dev Drive volumes (Windows 11 with KB5034848 and later). NTFS always
copies bytes. The SDK excludes the intermediate folder from default item globs.

| Option | Pros | Cons |
|---|---|---|
| **P1. Under the AppHost's intermediate folder** (`obj`) | On the build output's volume, so copies are clones where supported; protected like the output; a fixed location to clean up; removed with `obj` | Files that MSBuild does not own in `obj`; the probe must also report the intermediate path |
| **P2. Under the CLI cache** (`~/.aspire/cache`, next to `apphost-info`) | User-private; removed by `aspire cache clear` | Often on a different volume than the repository, so full copies; disk use in the user profile |
| **P3. In the CLI's temporary storage** | Private by default | Usually on a different volume; some Linux distributions keep `/tmp` in memory; cleanup needs a naming scheme |

**Decided (2026-12-02): P1** (D44).

**Running `AddProject` services that a rebuild must recompile.** The AppHost's build builds them, and they
run `dotnet run --no-build` from their own output folders (the generated `Projects.*` metadata sets
`SuppressBuild`). Incremental builds skip unchanged projects, so the lock appears only after a running
`AddProject` service was edited; AppHosts on the obsolete SDK reference every C# service this way.

| Option | Pros | Cons |
|---|---|---|
| **R1. No special handling**: the rebuild fails on Windows, and a notice names the service and asks for a restart | No work | AppHost edits stop applying after any edit to an `AddProject` service |
| **R2. Skip them during the rebuild and build them after the old generation stops** | A replacement acts like a restart for them | Their build adds to downtime; if it fails, they cannot start because the old generation is gone; a build coordinator for a deprecated API (D34) |
| **R3. Skip them; they keep their last build until the run restarts**, with a notice | No locks or new failure modes; little work; consistent with D34 | After a replacement, an edited `AddProject` service still runs its old code |
| **R4. No AppHost-edit watching for AppHosts with `AddProject` references** | Simplest | AppHosts that are not migrated lose it for good, compared with `defaultWatchEnabled` on `main` |

**Decided (2026-12-02): R3** (D45). Review of the plan (2026-12-03) widened the skip to every reference that
the AppHost does not compile against, with or without `IsAspireProjectResource`. A later review the same day
kept references with an `OutputItemType`, such as analyzers and source generators, building.

**Affects:** W18 (copies, D44), W19 (launch and qualifying AppHosts, D43; `AddProject` services, D45), PR 7's
threat-model update.

### DQ-17 How do watched services get variables added after environment callbacks?

**Context.** The proxy forwards a watched service's variables by name over the private resource pipe (D24).
The spike computes the names in a final environment callback (`ASPIRE_DOTNET_WATCH_FORWARD_ENV`), but core
resolves an executable's configuration in order: environment callbacks, then certificate trust, then HTTPS
certificate configuration, then preparation. Certificate trust adds `SSL_CERT_DIR` and `SSL_CERT_FILE`
(paths, which D24 passes with `-e`), and the HTTPS callback for project resources adds
`Kestrel__Certificates__Default__Path` and `Kestrel__Certificates__Default__Password`, a secret (not verified
for `AddDotnetProject`). Names captured in the callback miss them, so a watched service can lose its HTTPS
certificate. Integrations can add trust and HTTPS callbacks through public annotations, but none is
guaranteed to run last, preparation runs after them, and DQ-4's seams (D27, D28) include no hook after
resolution. Raised in review of the plan.

| Option | Pros | Cons |
|---|---|---|
| **E1. A core hook after configuration resolution** (W3, experimental, with its API review): the integration reads the final variable names and sets the forwarding list | Exact; values stay on the private pipe; other integrations can use it | New core API |
| **E2. The proxy forwards everything it receives** except watcher-only variables | No core change | Must tell the service's variables from the environment the proxy inherits (not verified); forwards more than needed |
| **E3. Capture the names in an HTTPS-certificate callback registered last** | No new API | "Last" is not guaranteed, and preparation still runs after it |

**Decided (2026-12-02): E1** (D46).

**Follow-up: the hook's shape** (2026-12-07). Core builds an executable's configuration in this order:
arguments, environment callbacks, certificate trust, HTTPS certificate callbacks, preparation
(container-network endpoints, no variables), value resolution, and the launch plan. DCP then fills in
templates, such as allocated ports and the OTEL service name and instance ID, when it launches the process, so
only the launched proxy's environment has the final values, and the proxy forwards by name. Options: (A) a
callback after value resolution, which sees resolved values (DCP's templates still unfilled) but must splice
its variable into the read-only resolved result; (A′) a callback shaped like the certificate callbacks that runs after the certificate steps
and before resolution, which sees every name and unresolved values; (C) an annotation over the shipped
`IExecutionConfigurationGatherer`, at the same point, without the instance name; (B) an eventing event with a
mutable environment, while Aspire events are notifications.

**Decided (2026-12-07): A′** (D52).

**Affects:** W3 (hook), W12 (forwarding), W23 (secret values on the pipe).

### DQ-18 Who owns builds of `AddMsTest` test projects that share projects with watched services?

**Context.** `AddMsTest` starts with the app and runs `dotnet run --project <test project>` without
`--no-build`, so it builds inside its own process, outside coordinated builds; its docs say so. It adds no
`WaitFor` of its own. When the test project references a watched service or a shared library such as
ServiceDefaults, its build can overlap the watcher's build of the same projects. A similar overlap already
exists on `main` against coordinated builds. Under D16, any unwatched member of a component keeps the whole
component on ordinary builds, and an MSTest resource is never watched. Raised in review of the plan.

| Option | Pros | Cons |
|---|---|---|
| **K1. Count its project graph as an unwatched build owner** (D16's rule) | Closes the race with no new mechanism; consistent with D16 | Services that share projects with the test project, such as the service it tests, run unwatched, with D16's notice |
| **K2. Bring its build into coordinated builds** and launch it with `--no-build` | Fixes `main`'s race with coordinated builds | Under D16, shared services still run unwatched; changes `AddMsTest` (a restart no longer rebuilds; build errors move to the shared build resource) and the coordinated build (a second kind of participant; no framework selection); about 1-1.5k lines (estimate); needs the testing feature's owners |
| **K2 with a D16 exemption for MSTest** | Shared services stay watched | K2's cost plus a narrow form of DQ-9's rejected option B2 (Rebuild refused while the watcher runs) |
| **K3. Its build waits for the watcher's first build** | Services stay watched; small | Narrows the race at startup only; later rebuilds can still overlap |
| **K4. Document it as a known limitation** | No work | Concurrent builds of the same projects can still fail or leave inconsistent outputs |

**Decided (2026-12-02): K1** (D48). Review of the plan (2026-12-03) found that `AddMsTest` keeps its project,
configuration, and target framework only in its launch arguments, so it now records them in an internal
annotation for W8's evaluation.

**Affects:** W8 (evaluation), W11 (component analysis), W24 (docs).

### DQ-19 What does a watched AppHost rebuild do when the AppHost compiles against projects that services use?

**Context.** D45 skips the references whose output the AppHost's build does not use. Plain
`Microsoft.NET.Sdk` AppHosts do not get the obsolete SDK's `ReferenceOutputAssembly=false`, so they can
compile against service projects. In this repository, `Terminals.AppHost` references `Terminals.Repl`, which
it also runs with `AddDotnetProject`; `Mongo.AppHost` references `Mongo.ApiService`, also run with
`AddDotnetProject`, and ServiceDefaults, which that service uses. A watched AppHost rebuild then writes
outputs that running services have loaded (Windows locks) and that service watchers build at the same time.
Copies (D42) protect only the AppHost's own output. The current templates' AppHosts reference no projects.
Raised in review of the plan.

| Option | Pros | Cons |
|---|---|---|
| **G1. Exclude these AppHosts from AppHost-edit watching**, with a notice that names the shared project and the fix | Services stay watched; small; only unusual AppHosts are affected | Those AppHosts lose AppHost-edit watching until the reference changes |
| **G2. Skip those references too**, compiling against their existing outputs | Everything stays watched | The AppHost can compile against outdated code |
| **G3. Count the AppHost's graph as an unwatched build owner** (D16) | Removes the race between builds | Shared services run unwatched; running services still hold Windows locks; couples the two features |
| **G4. Build watched AppHosts into a private artifacts tree** (`ArtifactsPath`) | No shared writes; both features stay on | A full first build and extra disk; Aspire's store folder in `obj` moves unless overridden; repositories with their own output paths still need G1; not verified for AppHosts |
| **G5. Document it as a known limitation** | No work | Rebuilds can fail on Windows and race with service watchers |

**Decided (2026-12-03): G1** (D49).

**Affects:** W19 (qualifying AppHosts), PR 7's docs.

## 5. Work breakdown - pull requests

The spike proved the design end to end but cannot be reviewed as one change. The work items below
(W1-W27) re-implement it in dependency order and land in seven pull requests (D18). Each work item is
roughly 0.5k-3k changed lines including tests, so each PR is about 2k-7k; sizes of CLI and core work items
also include generated XLF (about 65 lines per new string). Every PR costs a review and coordination cycle,
and very large changes are hard to review, so about 10k changed lines per PR is a guideline, not a hard
limit. W27 is recurring maintenance outside the seven PRs.

**Rules for every pull request**

- **Every PR leaves the product usable.** After each PR, Aspire only gains scenarios or improves existing
  ones; nothing is taken away to come back later. Breaking changes are allowed when a settled decision makes
  them. D33's window is the one exception: from PR 5 until PR 7, C# AppHosts that use
  `defaultWatchEnabled` need a restart after AppHost edits (DQ-6 option M1 would avoid it).
- **The spike is a reference, not a merge source.** Port code into the factored types named in each work
  item, and fix the spike defects listed under "Fix while landing". Line references below are to spike head
  `7b7aec0b66`. Keep the `spike/project-v2-csharpprogram-watch` branch available until the feature ships,
  and name the spike files and commits each PR ports in its description.
- **API reviews are batched per PR**: PR 1 (W2, W3, W4) and PR 3 (`WithWatch`).
- **Resource watching stays off by default until PR 6.** The Run-mode default of
  `RunConfiguration.DefaultResourceWatchEnabled` stays `false` until W26; until then resource watching is
  active only with `AppHost:Run:DefaultResourceWatchEnabled=true`, the code option, or `WithWatch(true)`.
  New public APIs are `[Experimental]`.
- **Payload packing turns on in PR 5.** W6 gates packing behind the opt-in MSBuild property
  `IncludeDotnetWatchPayloads` (default off), which covers everything watch adds to `Aspire.Hosting.Dotnet`:
  the payloads, the WatchHost, the evaluation adapter, and the `buildTransitive` targets. Until PR 5, official
  packages contain none of it, so opt-in resource watching (PR 4) works only with CI-built packages; the
  `ASPIRE_DOTNET_WATCH_TOOL_PATH` override replaces only the watcher, so it cannot make an official package
  watch. CI and end-to-end builds pack with the gate on. W16 turns the gate on in PR 5, together with retiring
  `main`'s legacy path, so the release
  that removes `AddProject` hot reload from `aspire run` also lets users opt into V2 service watching (D18).
  Shipping the payload brings forward the threat model (W23) and W25's payload signing and
  published-package checks, which must pass before PR 5 merges.
- **Tests land with the behavior they cover**, including the end-to-end scenario each work item makes
  meaningful. Run the smallest relevant test projects with MTP filters; real-watcher contract tests are
  outerloop.
- **Cross-platform and performance evidence start early.** From PR 3 on, run the contract tests on Windows,
  macOS, and Linux, plus a minimal end-to-end subset wherever the DQ-10 harness supports it; from PR 4 on,
  record startup and memory against plain runs. W21 and W22 (PR 6) are the final gates, not the first look;
  problems found earlier are fixed in the PR that introduced them.
- **The first release ships with workarounds.** Plan as if no section 6 item that is not implemented yet ships
  before it: each PR carries the workarounds it needs, and W27 removes them as fixes ship.
- **Workarounds stay isolated and linked.** Every upstream workaround gets a comment with its section 6
  item, so W27 can remove it.

### 5.1 Summary

| PR | Work items | Size | Needs | Key reviews | User-visible |
|---|---|---|---|---|---|
| **1. Core foundations** | W1, W2, W3, W4 | ~4.5k | - | Core owners; one API review (W2-W4) | Stop change (D28, D55), D32 rename and invalid-value warning (D54), W1 fixes (including [#20997][aspire-20997]) |
| **2. SDK and payload plumbing** | W5, W6, W7, W8 | ~14k (as built; about half tests) | - | Integration; MSBuild/SDK owners (W8); CI owners; testing (W8's `AddMsTest` annotation); CLI (W6's repo-mode polyglot server) | No |
| **3. Watch model** | W9, W10, W11 | ~6.1k | PR 1, PR 2 | Integration; API review (`WithWatch`) | No |
| **4. Opt-in service watching** | W12, W13, W14 | ~5.7k | PR 3 | Integration; core (backchannel); CI (D37's Windows subset) | Opt-in, with CI-built packages |
| **5. CLI and watcher in releases** | W15, W16, W17, W23; W25's signing and published-package checks | ~6k plus fixes | PR 4 | CLI owners; security; official build; telemetry review | Legacy path retired (D33); opt-in V2 watching with released packages; `--no-watch`; `--no-build` skips watching; package about 20 MB larger |
| **6. Readiness and default-on** | W21, W22, W24, the rest of W25, W26 | ~2k plus fixes | PR 5 | Docs; CI; product sign-off | Resource watching on by default (D21) |
| **7. C# AppHost-edit watching** | W18, W19, W20 | ~6.7k (spike) | PR 6 | CLI owners | C# AppHost edits watched again |

PR 1 and PR 2 are independent and can be reviewed in parallel; PRs 3-7 follow in order.

```mermaid
flowchart LR
    PR1["PR 1: core foundations<br/>W1-W4"]
    PR2["PR 2: SDK and payload plumbing<br/>W5-W8"]
    PR3["PR 3: watch model<br/>W9-W11"]
    PR4["PR 4: opt-in service watching<br/>W12-W14"]
    PR5["PR 5: CLI and watcher in releases<br/>W15-W17, W23"]
    PR6["PR 6: readiness and default-on<br/>W21, W22, W24-W26"]
    PR7["PR 7: C# AppHost-edit watching<br/>W18-W20"]
    PR1 --> PR3
    PR2 --> PR3 --> PR4 --> PR5 --> PR6 --> PR7
```

Work items by pull request:

| Work item | Title | Size | Prerequisites | Decisions | Visible without opting in? |
|---|---|---|---|---|---|
| **PR 1 - Core foundations** | | | | | |
| W1 | Independent fixes on `main` | ~0.8k plus D19 | - | DQ-8 (D19, D56) | Bug fixes only |
| W2 | Stop cancels a start that is still waiting | ~2.1k | - | DQ-4 (D28, D53, D55) | **Yes** (Stop semantics) |
| W3 | Lifecycle and state seams | ~0.4k plus the state source | - | DQ-4, DQ-17 (D27, D46, D50-D53) | No |
| W4 | Resource-watch option and shared watch contracts | ~0.5k | - | DQ-13, DQ-15 (D32, D54; API review) | Experimental rename (D32); invalid-value warning (D54) |
| **PR 2 - SDK and payload plumbing** | | | | | |
| W5 | WatchHost executable | ~3.6k | - | - | No |
| W6 | Watcher payloads, resolver, and runtime checks | ~3.8k | W5 | DQ-1 (D38, D39, D40) | No |
| W7 | Watch end-to-end harness and payload scenario | ~1.7k | W6 | DQ-10 | No |
| W8 | SDK-bound evaluation adapter and project graph | ~4.8k | W6 | - | No |
| **PR 3 - Watch model** | | | | | |
| W9 | Watcher protocol primitives and real-watcher contract tests | ~2.0k | W4, W5, W6 | DQ-11 | No |
| W10 | Watched-resource state machine | ~1.7k | W3 | DQ-4 (D50, D51, D55) | No |
| W11 | Watch policy, eligibility, and preflight planner | ~2.4k | W3, W4, W8, W9 | DQ-8, DQ-12 | No (opt-in) |
| **PR 4 - Opt-in service watching** | | | | | |
| W12 | Watch group runtime: first end-to-end hot reload | ~2.7k (splittable) | W1, W5, W9, W10, W11 | DQ-11, DQ-17 (D46, D52) | No (opt-in) |
| W13 | Project-file observation and guarded refresh | ~1.0k | W12 | - | No (opt-in) |
| W14 | Reload, recovery, and backchannel watch RPCs | ~2.0k | W2, W13 | - | No (capability-gated) |
| **PR 5 - CLI and watcher in releases** | | | | | |
| W15 | CLI process plumbing, watch notices, and coverage | ~1.6k | W4, W14 | DQ-11, DQ-13 (D54) | No (gated) |
| W16 | CLI watch controls, launch constraints, and polyglot | ~1.6k | W4, W12 | DQ-6, DQ-8 | **Yes** (`defaultWatchEnabled`, `--no-build`, watcher in official packages) |
| W17 | CTRL+R: rebuild watched services | ~2.2k | W14, W15 | - | Only with watch groups |
| W23 | Security review and threat model | varies | W12 | - | Fixes only |
| **PR 6 - Readiness and default-on** | | | | | |
| W21 | Windows and macOS validation | varies | W12-W14 | DQ-10 | Fixes only |
| W22 | Performance gate | varies | W12-W14 | - | Fixes only |
| W24 | Graduation review, documentation, and playground | ~1.5k text | W14, W16 | DQ-1, DQ-4 (D53), DQ-6, DQ-8, DQ-12, DQ-13 (D54) | Docs |
| W25 | Distribution, official build, and servicing | varies | W6, W9 | DQ-1 (D39, D40, D41) | No |
| W26 | Enable resource watching by default | ~0.5k | W12-W16, W21-W25 | - | **Yes** (the feature) |
| **PR 7 - C# AppHost-edit watching** | | | | | |
| W18 | AppHost generation controller and change detection (inert) | ~2.9k in the spike; re-estimate at the D29 gate | W15, W16, W26 | DQ-6 | No |
| W19 | C# AppHost watching by rebuild and replacement | ~2.6k in the spike; re-estimate at the D29 gate | W18 | DQ-6, DQ-8 | **Yes** (`defaultWatchEnabled` users) |
| W20 | CTRL+R: reload the AppHost generation | ~1.2k | W17, W19 | DQ-6 | `defaultWatchEnabled` users |
| **Recurring** | | | | | |
| W27 | Upstream adoption (recurring) | varies | upstream fixes | - | Fixes only |

Sizes come from the spike and are approximate; PR 2's are as built.

### PR 1 - Core foundations

W1-W4: fixes on `main`, and the core seams, option, and shared contracts that service watching builds on.
Core owners review it, with one API review for W2's cancellation API, W3's seams, and W4's option; PR 1 also
sets up the new diagnostic ID, `ASPIRERESOURCELIFECYCLE001` (D53).
User-visible: the Stop change (D28, D55), the D32 rename, and the W1 fixes. Independent of PR 2.

#### W1 - Independent fixes on `main`

- **Scope.** Bugs on `main` that the spike or this plan's analysis exposed, landed
  with PR 1 (a fix that needs servicing on a release branch can go first as its own PR). Each was confirmed
  on `main` `b2cd7e4f72` by reading the code on 2026-12-07:
  - lost callback values: core caches each environment and argument callback's result for a start, but
    `EnvironmentVariablesExecutionConfigurationGatherer` and `ArgumentsExecutionConfigurationGatherer` run the
    callbacks on one shared collection that a cached result never updates. When earlier callbacks are cached
    and later ones aren't, the cached values are lost: a cached `WithEnvironment("A", "1")` followed by a new
    `WithEnvironment("B", "2")` yields only `B`, and a callback that reads `A` throws. Each callback must start
    from a copy of the result so far. The dependency collection in `ResourceExtensions`, which caches callback
    results for containers, has the same pattern and caches incomplete snapshots, so it is fixed too. The known
    case, [#18860][aspire-18860] (EF migrations), is fixed inside EF by [#20198][aspire-20198]; the gatherers'
    callback loops are unchanged since caching arrived in [#15503][aspire-15503];
  - RemoteHost: stop owned hosts before disposing handles, dispose every handle even after failures, and
    await client cleanup on shutdown (`HandleRegistry`, `JsonRpcServer`). The spike's fix also closes three
    handle leaks (a pipe whose accept was canceled, a socket whose stream constructor throws, and a stream whose
    scheduling was canceled) and reports several disposal failures as one `AggregateException`, which changes
    the exception that callers see;
  - CLI backchannel: deserialize log `EventId` correctly. The AppHost sends it through Newtonsoft
    (`{"EventId":{"Id":1,...}}`), and the CLI's System.Text.Json options can't construct the struct, so the ID
    always arrives as 0. The CLI's own filter uses `EventName` ([#21611][aspire-21611]), but the VS Code
    extension matches log records by event ID, so records with a non-zero ID can appear twice (from reading
    the code; not reproduced), and W15's notice filter needs the ID. The fix is a CLI-side converter; the
    AppHost keeps sending `EventName` for older CLIs;
  - keep V2 resources away from the SDK watcher's Aspire service (D19): when the AppHost runs under the SDK's
    `dotnet watch` (`DOTNET_WATCH=1` with `DEBUG_SESSION_PORT` but no `DEBUG_SESSION_INFO`),
    `DotnetProjectBuildCoordinator` selects the full coordinated build instead of build-only coordination, so
    `AddDotnetProject` resources declare a `project-with-external-build` launch, which a capability-less
    session cannot take, and run as ordinary processes. This fixes [#20997][aspire-20997] for `aspire run`
    with `features.defaultWatchEnabled` and for a plain `dotnet watch` of the AppHost, and the startup failures
    of `WithBuildEnvironment` and the app-wide `WithDotnetBuildEnvironment` ([#22607][aspire-22607]) in that
    session; existing unit tests reproduce both failures with `DEBUG_SESSION_PORT` alone, but reproduce
    #20997 end to end first. Visual Studio's capability-less sessions, which don't set `DOTNET_WATCH`, keep
    build-only coordination. File-based V2 apps still run as processes, now after the coordinated build and
    with `--no-build`, as in a terminal run. V2 processes inherit the watcher's `DOTNET_WATCH`,
    `DOTNET_MODIFIABLE_ASSEMBLIES`, and `DEBUG_SESSION_*` variables, as the dashboard already does; confirm
    that this is harmless. Other path-based `ProjectResource`s (`AddCSharpApp`, `AddProject(name, path)`) are
    not covered (D56); W1 posts the workaround on [#13207][aspire-13207]. The orphaned watcher after Ctrl+C
    ([#22627][aspire-22627]) is tracked separately for 17.0.x.

  The spike's dashboard fix (classifying custom resource states by their published `StateStyle` in summary
  counts) is already on `main` ([#22460][aspire-22460]), and [#22852][aspire-22852] and [#22727][aspire-22727]
  removed the other places where it applied, so W1 no longer includes it.
- **Fix while landing.** The spike's gatherer fix also switched callbacks to a case-insensitive dictionary
  (`StringComparers.EnvironmentVariableName`), which makes `FOO` and `foo` collide on Linux and macOS and
  throws when it copies a dictionary that holds both; keep `main`'s case-sensitive semantics unless that change
  is deliberately approved. Rebase the spike's RemoteHost and backchannel hunks onto [#22821][aspire-22821] and
  [#21145][aspire-21145]. Update the `Aspire.Hosting.Dotnet` README and XML docs that say legacy IDE sessions
  reject build settings: an SDK `dotnet watch` session now accepts them.
- **Tests.** Regression tests for partly cached environment and argument callbacks and for the dependency
  collection (`ExecutionConfigurationGathererTests`); the spike's RemoteHost tests; `EventId` deserialization
  from both wire shapes (the AppHost's PascalCase and the native AppHost server's camelCase); for D19,
  launch-plan tests for V2 resources under an SDK-watcher session (process launch, `WithBuildEnvironment` and
  `WithDotnetBuildEnvironment` accepted, file-based apps built by the coordinator), for `AddProject<T>`
  resources (still IDE-launched), and the existing Visual Studio capability-less tests, unchanged.

#### W2 - Stop cancels a start that is still waiting

- **Scope.** `PendingStartRegistry`; `DcpExecutor`, `IDcpExecutor`, `DcpResourceWatcher`, and
  `DcpExecutorEvents` changes; `ApplicationOrchestrator` and `ResourceStopResult`; the Stop command enabled
  in `Waiting`; strings; and the seam integrations use to cancel a pending start (spike:
  `ResourceCommandService.TryCancelPendingStartAsync` and `ResourceStartCancellationResult`; public per D27,
  under `ASPIRERESOURCELIFECYCLE001` (D53), with **API review before merge**). Splittable
  into executor (~1.45k) and orchestrator/command/seam (~0.65k) commits. Off the critical path: only W14
  consumes it.
- **Behavior change (D28).** This changes Stop for every resource: Stop is enabled while `Waiting`, a
  canceled start ends `NotStarted` instead of `FailedToStart`, Stop of a missing DCP object succeeds, and
  every Stop costs one more DCP GET. The cancellation cutoff is the spike's commit point: after the
  connection-string handlers and the dependency wait, and before configuration resolution; a start past it
  can't be canceled.
- **`UnresolvedParameters` (D55).** The dashboard still offers no Stop in this state. A Stop from the CLI or
  MCP cancels a start that hasn't reached the cutoff; when the start is past it, in configuration resolution,
  the Stop returns at once with a message naming the missing parameters instead of waiting for the values.
  The cancellation seam reports such a start, with the parameter names, so integration-owned Stop commands
  (D51) can return the same message. File the follow-up issue for canceling through configuration resolution.
- **Fix while landing.** Rebuild on `main` rather than copying the spike: [#22291][aspire-22291] publishes
  `Starting` before connection-string handlers, waits for initialization on a manual start of a persistent
  resource that waits for parameters, and makes Rebuild leave replicas that wait for parameters alone, and
  [#22684][aspire-22684] added shared resource cleanup to `ApplicationOrchestrator`. Document the
  lock-ordering invariant (the registry lock is taken inside the
  per-instance notification lock); narrow the broad catches (`DcpExecutor.cs:1011`, `:1330`;
  `ApplicationOrchestrator.cs:832`); bound how long Stop waits for a canceled start to unwind; reconcile
  `Try...` returning an enum but throwing for unknown resources; add a direct test of the cancellation seam
  and the missing `Partition` trait to `PendingStartRegistryTests`.
- **Tests.** `DcpExecutorTests`, `PendingStartRegistryTests`, `ApplicationOrchestratorTests`, and the
  `TestDcpExecutor` updates, including Stop during `UnresolvedParameters` before and past the cutoff (D55).
  Release note for the Stop change.

#### W3 - Lifecycle and state seams

- **Scope.** Per D27, public experimental seams under `ASPIRERESOURCELIFECYCLE001` (D53; shared with W2's
  seam), with **API review before merge**: the lifecycle-command override
  (`ResourceLifecycleCommandOverrideAnnotation` in the spike), a per-instance current-state read (the spike's
  `ResourceNotificationService.GetCurrentStates`; consider a name next to `TryGetCurrentState`), the
  dependency-wait filter (`ResourceDependencyWaitFilterAnnotation`, or a `WaitBehavior` option if API review
  prefers), the application-state source of D50, replacing the spike's `ResourceSnapshotProjectionAnnotation`,
  and the late configuration callback of D46 and D52 (W12 forwards variables with it). For the state source,
  core records each instance's DCP-reported state (state, exit code, PID, timestamps) apart from what it
  publishes and passes it to the callback; applies its own states first; falls back to the proxy's state, with
  one warning, when the callback throws; and keeps the URLs of a resource with a state source inactive unless
  its published state is `Running` (D50). Core also checks at startup that a resource with a state source replaces its lifecycle
  commands (D51). D50 fixes core's side of the precedence; W10's specification defines what watch reports. No
  `InternalsVisibleTo`. Independent of W2.
- **Fix while landing.** Define ordered composition for overrides instead of "last annotation wins";
  diagnose lifecycle overrides added after DCP preparation, which currently have no effect silently. Core's
  record of the proxy's state replaces the spike's workarounds (recognizing DCP snapshots by their
  `executable.pid` property, and keeping the proxy's state in hidden `dotnet-watch.transport.*` properties).
- **Tests.** `ResourceCommandAnnotationTests`, `ResourceNotificationTests`, `ApplicationOrchestratorTests`
  additions: precedence of core's states, the fallback when the callback throws, URL activity, D51's startup
  check, and the callback's place after the certificate steps and before resolution (D52). Inert without
  annotations.

#### W4 - Resource-watch option and shared watch contracts

- **Scope.** `DistributedApplicationOptions.DefaultResourceWatchEnabled` (experimental; name per D32, **API
  review before merge**) and its polyglot `CreateBuilderOptions` export; the same name for the configuration
  key and the run configuration (`AppHost:Run:DefaultResourceWatchEnabled`,
  `RunConfiguration.DefaultResourceWatchEnabled`, replacing the `WatchEnabled` names, D32); the resolution
  order of D3 and D23 (the per-run switch beats configuration, which beats the code option) **with the
  Run-mode default still `false`**; parsing with the shared `GetBool` and the one-time warning that names an
  invalid value, which is ignored (D54); shared
  `src/Shared/ResourceWatch.cs` (configuration key, the private per-run switch, suppression values,
  capabilities, coverage property names and states, **and the notice category and
  EventIds**, which the spike duplicated in the CLI as a hard-coded 7100-7114 list); the
  service-watch half of `DotnetWatchOwnership.cs` (its AppHost-generation half carries the spike's private
  channel settings, which D29 does not need); exclusion of private variables from DCP's environment
  (`DcpEnvironmentVariables`).
- **Fix while landing.** Reverse the spike's precedence, where the code option beat configuration, and its XML
  docs (D23); the spike also turned an invalid value into `false`, which D54 replaces; replace the 2,370 lines
  of new per-language `CreateBuilderOptions` snapshots with
  targeted assertions; remove core XML docs that reference `Aspire.Hosting.Dotnet` APIs; align the DTO
  property accessor with its siblings (`set`, not `init`).
- **Tests.** `OperationModesTests` (default stays off; resolution order per D23; invalid values per D54: `0`
  and `1` parse, and `yes` is ignored with a warning, so a code `true` applies), code-generation tests,
  `DcpEnvironmentTests`.

### PR 2 - SDK and payload plumbing

W5-W8: the WatchHost, the watcher payloads and their resolver (D38-D40), the end-to-end harness, and the
SDK-bound evaluation adapter. MSBuild/SDK owners review W8, and CI owners review W7; testing-feature owners
review W8's `AddMsTest` annotation, and CLI owners W6's repo-mode polyglot server change. Nothing is
user-visible: official packages carry no payload yet. Independent of PR 1. As built, PR 2 is about 14k changed
lines, about half of them tests; the decision review kept it as one PR above the 10k guideline (2026-12-12).

PR 2's decision review (2026-12-09 to 2026-12-11) settled its implementation choices; the work items below
record them. Across the work items:

- **Pins.** 10.0.405 and 11.0.101, pinned by hand in `eng/Versions.props`: 10.0.400-10.0.403 are affected by
  CVE-2026-114155 ([dotnet/sdk#57040][sdk-57040]: another local user can replace the temporary solution that a
  multi-project watcher builds), and the newest releases also match CI's test SDKs. Their watcher source equals the
  verified 10.0.403 and 11.0.100 sources except the fix (section 7.1). Later bumps go through W9's contract tests. The WatchHost and the adapter target `AspireDotnetWatchToolTargetFramework`
  (`net10.0`), defined next to the pins, and a build check fails if it is newer than the lowest pinned major.
- **Packing gate.** `IncludeDotnetWatchPayloads` (section 5's rule); restore and the in-repo layout do not
  depend on it.
- **Test SDKs.** `Aspire.Hosting.Dotnet.Tests` and the end-to-end project set `RequiresTestSdk`, and one shared
  locator finds SDK 10 and 11 (`artifacts/bin/dotnet-10` and `dotnet-11`, a local override, then the
  installation on `PATH`). A missing SDK fails the affected tests only on GitHub Actions, where
  `RequiresTestSdk` installs both (`tests/workloads.proj`); elsewhere (locally, Azure DevOps agents, Helix)
  they skip with instructions, until W25 provisions SDKs more broadly.
- **Helix.** `Aspire.Hosting.Dotnet.Tests` locates payloads through build-machine paths stamped into the test
  assembly, so it leaves Helix and runs on Azure DevOps agents in the weekly pipeline (W9, W25).
- **Independence from PR 1.** The WatchHost reserves the `ASPIRE_DOTNET_WATCH_` prefix instead of using W4's
  shared names, callers of the evaluator pass the variable names to remove, and the resolver returns
  structured reasons that W11 and W16 turn into notices with W4's EventIds.
- **Upstream links.** Workaround comments link the section 6 issues (pinned upstream source until an issue is
  filed).

#### W5 - WatchHost executable

- **Scope.** `src/Aspire.Hosting.Dotnet.WatchHost` (`proxy`, `server` supervisor, `LaunchGate`,
  `ShutdownSignal`) and `src/Shared/DotnetWatch/DotnetWatchHostProtocol.cs`, plus an entry for its owned-tree
  launch path in `docs/specs/process-management.md`. A separate framework-dependent executable shipped in
  `Aspire.Hosting.Dotnet` (D10's location, kept in PR 2's decision review); W6 packs it.
- **Behavior to preserve.** Private-pipe environment forwarding by name (D10, D24): the proxy forwards only the
  names its caller lists (D46, D52) and passes `-e` only for listed `SSL_CERT_DIR` and `SSL_CERT_FILE`, empty
  values included (U1); `--project` or `--file`, `-p:RunWorkingDirectory`, and the `--` boundary in the request's
  application arguments, which the watcher forwards to `dotnet run` (U2, D57); the launch gate (U9); exit codes that
  never imply application success (64 usage, 69 launch/connect failure, 70 rejected, 71 cleanup failure, 75 server
  disconnected; a requested stop exits 0, before or after the proxy connects); a missing supervisor completion
  report maps to 69, not the supervisor's 137, through a completion path that the WatchHost owns (the shared
  `ChildProcess` is unchanged); the `server` supervisor's bounded shutdown (grace period, then tree kill) that
  compensates for U16; process-tree containment through the shared `ProcessSupervisor` (the spike's own job object
  killed the host before it could return its exit code).
- **Fix while landing.** Drop the unused `DotnetWatchAppHostProtocol.cs` include; drop the spike's
  always-forwarded `SSL_CERT_*` and `Kestrel__Certificates__*` variables (D46, D52 list what services need);
  replace `DotnetWatchOwnership.cs` and the `DEBUG_SESSION_*` blanking with a reserved prefix: no
  `ASPIRE_DOTNET_WATCH_*` variable is forwarded or restored, and `server` removes them all from the
  watcher's environment; write the cleanup acknowledgement atomically and only after verified cleanup, and
  exit 71 without it when cleanup fails (the spike crashed); on Windows, verify the cleanup by waiting until every
  process of a job that `server` joins before it starts the guardian has exited, because the shared supervisor
  waits only for the guardian and its kill-on-close job ends the rest of the tree asynchronously (a shared fix is
  proposed to the CLI and RemoteHost owners, after which this wait can go); re-enable CTRL+C at startup on
  Windows; on Windows, start the guardian on a hidden console of its own (`CreateNoWindow`), so that DCP's stop
  request, a console control event, reaches only `server` (a watcher without web projects exits on it, and the
  guardian's job would then end the services before the grace period); decode the watcher's output as UTF-8; add
  Windows coverage for tree kill and grace, including a watcher without web projects (the spike's
  `ServerHostTests` skip them on Windows); document the forwarding name lists, why each exists, and their format
  (JSON arrays of names, read with a shared helper, because a name can contain any separator).
- **Tests.** `ResourceProxyTests`, `LaunchGateTests`, `ServerHostTests` (out of process on every OS, with a
  fake watcher executable).

#### W6 - Watcher payloads, resolver, and runtime checks

- **Scope.** Per D6: `PackageDownload` of each pinned payload (always restored, so the in-repo layout and tests
  have it), completeness checks, repack under `tools/dotnet-watch/<major>/` and WatchHost under
  `tools/dotnet-watch-host/` (W8 adds the evaluation adapter there), packed only with the gate (section 5);
  `buildTransitive` targets (packed with the gate) that set the two directories, with trailing separators, and
  stamp `aspiredotnetwatchtoolsdir` and `aspiredotnetwatchhostdir` into AppHosts; in-repo layout
  (`Directory.Build.props`, `Aspire.RepoTesting.targets`, the repo-mode polyglot server);
  `DotnetWatchToolResolver` and shared `DotnetWatchPayload` validation; the `--list-runtimes` check under the
  effective roll-forward policy; package-load-location resolution for prebuilt polyglot servers;
  `ASPIRE_DOTNET_WATCH_TOOL_PATH` (from any AppHost configuration source, like the DCP and Dashboard path
  overrides); `eng/Versions.props` pins; test-trigger map. There is no prelaunch target: the spike's
  `ResolveAspireDotnetWatch` found a watcher to run the AppHost itself, which D29 does not need (the CLI
  rebuilds and replaces the AppHost), so W18 adds what PR 7 needs. The resolver picks the payload by SDK
  major (release SDKs of a pinned major are accepted; a prerelease SDK older than the payload is
  unsupported), reads the pins and whether payloads were packed from assembly metadata, and returns
  structured reasons (unsupported SDK, payloads not packed or incomplete, invalid override or one for
  another major, missing runtime or WatchHost) with details and a fix hint, from which W11 and W16 write the
  notices. Per D38, the repack drops satellite resource assemblies and
  validation requires only `runtime` assets. Per D39, the repack also writes an Aspire runtimeconfig for
  each GA payload (`Microsoft.DotNet.HotReload.Watch.Aspire.versions.runtimeconfig.json`, next to the watcher
  DLL: the payload's `configProperties`, both frameworks at `<major>.0.0`), every watcher launch
  (W9's contract tests, W12's watch groups) passes it with `--runtimeconfig` and the payload's `deps.json`
  with `--depsfile`, and the `--list-runtimes` check reads it; a shipped GA payload without it is reported as
  incomplete, not as a missing runtime. Each runtimeconfig of a watcher or the WatchHost, the Aspire one
  included, must reference `Microsoft.NETCore.App`, because the .NET host cannot start a program whose
  runtimeconfig references no framework; validation reports one that doesn't as incomplete.
  Watchers start with `--roll-forward Minor` and
  the WatchHost with `--roll-forward Major`, and the check applies the same policy. Like the .NET host, the
  check also follows the runtimeconfig of each framework that it selects, so a watcher is not reported as
  runnable when the newest ASP.NET Core patch of its major requires a newer `Microsoft.NETCore.App` patch
  than the installation has (the host never selects an older ASP.NET Core patch instead). Per D40, a payload can be
  prerelease: it keeps its own runtimeconfig, and a build check fails stable-versioned builds
  (`StabilizePackageVersion=true`) whenever one is pinned.
- **Fix while landing.** Add the packing gate (see the rules above); fix the stale "default" rows of
  `AppHostSdkTargetsTests` (they predate the `<major>/` layout); replace "run without --watch" guidance in
  resource-watch errors (there is no `--watch`; point to `WithWatch(false)` or `--no-watch`); remove the
  test-only `ResolveSdkAsync` and the duplicated payload records; document that the tool-path override is a
  code-execution trust point.
- **Tests.** `DotnetWatchToolRuntimeTests`, resolver tests, payload-layout tests, and `AppHostSdkTargetsTests`
  (including hermetic packing tests against a fake package root), covering the trimmed payload layout (D38) and
  the Aspire runtimeconfig (D39).

#### W7 - Watch end-to-end harness and payload scenario

- **Scope.** `tests/Aspire.Hosting.Dotnet.EndToEnd.Tests`: the end-to-end runner, only the helpers its first
  scenario needs, and the `payload` scenario: the packed layout and bytes (the `buildTransitive` targets,
  each major's watcher files without satellites, the WatchHost and the adapter), the Aspire runtimeconfig,
  AppHosts pinned to SDK 10 and 11 that restore from the packed packages and build with their metadata pointing
  at the restored package, a brief start of each packed watcher and of the WatchHost without a .NET host
  failure, and no acquisition, proven by inspecting the isolated NuGet cache, tool stores, Aspire home, and
  restore output. It fails everywhere, telling the developer to pack with the gate, when the packed package
  has no payloads. W12 checks the run-time part of the spike's payload checks (a watch run uses the packaged
  watcher and WatchHost and downloads nothing). Later scenarios land with their feature work items (listed
  below).
  Per D37: a process-driven C# harness for service scenarios on Linux, Windows, and macOS, and Hex1b on Linux
  only for terminal scenarios (`terminal` and the CTRL+R parts); the spike's 3,368-line Linux-only Python
  verifier is the specification for each scenario, not merge source.
- **Fix while landing.** Don't download SDKs at test time (provision SDK 10 and 11 in the test image and on
  the runners); create workspaces under test temporary storage, not inside the repository; group scenarios
  into CI jobs within the 30-minute budget instead of one job per class (the spike added 14 PR-gated jobs).
  With one scenario, pull requests run it fully on Linux and Windows, and macOS runs it outside them; D37's
  Windows smoke subset is designed with W12's scenarios (CI owners review PR 4).
  Register the test project and jobs in the test-trigger map; keep diagnostics readable when containers
  create files.
- **Tests.** The scenario itself.

#### W8 - SDK-bound evaluation adapter and project graph

- **Scope.** The adapter as a real project, `src/Aspire.Hosting.Dotnet.WatchEvaluation` (compiled against
  `Microsoft.Build` reference assemblies and run on the selected SDK's MSBuild with `dotnet exec`), its packing
  under `tools/dotnet-watch-host/` and the matching payload validation, `DotnetWatchProjectGraph` (which also
  evaluates `AddMsTest` test projects with the project, configuration, and target framework that `AddMsTest`
  records in an internal annotation that W8 adds, D48, and reports each project's configuration, D26, and the
  browser-tools settings of web projects, U15), and the evaluation protocol and limits, in
  `src/Shared/DotnetWatch` without hosting types, so W18 can add a CLI client.
  Needs review by MSBuild/SDK owners: it pins one SDK per evaluation process (U17), runs with the NuGet SDK
  resolver, and evaluates file-based apps through `dotnet build <app>.cs -getProperty/-getItem` instead of the
  spike's reflection over SDK internals (`VirtualProjectBuilder`, `Microsoft.DotNet.FileBasedPrograms`). D25
  replaces the spike's comparison of two evaluations per watched project with one evaluation in the watcher's
  context and a check of its final values (`DotnetWatchProjectGraph.FindBuildContextProblems`, which W11 calls);
  the graph comparison stays for the temporary `.slnx` and guarded refresh (W13). With U7, the scope would
  shrink to output-isolation checks. Evaluation returns the graph with per-project issues and throws only for
  hard failures; a project that fails D25's rule can be evaluated again in the ordinary context, for D16's
  component rule (W11 decides). The ordinary context models the CLI of each SDK: when a build passes no
  configuration, SDK 11 makes a `Configuration` environment variable a global property (section 7.3), as for an
  `AddMsTest` launch without one. Projects are evaluated at the paths that the build uses, symbolic links kept,
  because MSBuild derives the project directory, the `Directory.Build.*` files, and relative references and
  outputs from them, and are identified by their physical paths; a project that the graph reaches through two
  paths is reported, because MSBuild builds it once per path. SDKs older than 10 are unsupported for evaluation.
  No target runs: a target outside the .NET installation that adds `ProjectReference` items, or changes a
  reference's build context, is reported from its body (`TargetAddsReferences`, `ReferenceChangesGlobalProperties`),
  because the build follows references that evaluation cannot see; a task output whose item name has an expression
  counts as adding them, except in the targets of NuGet packages, which use such names to give each item an item type
  of its own (XliffTasks); file-based apps, whose targets the CLI queries do not show, projects that a target builds
  through the `MSBuild` task or `Exec`, and references that a package's target adds through such a name are not
  detected (W24).
  Requests can carry several roots that share an SDK scope and environment, and each run caches its SDK queries.
  Refresh-only data (Compile items, package references, refresh classification) is left to W13, and
  profiling activities to W22.
- **Fix while landing.** Locate the adapter through `builder.AppHostAssembly`, not
  `Assembly.GetEntryAssembly()` (in-process hosts such as `Aspire.Hosting.Testing` otherwise fail preflight);
  stop compiling `DotnetWatchProjectEvaluationProtocol.cs` into two assemblies implicitly; make the tests
  skip cleanly when SDK 10 or 11 is missing, and provision both in CI; evaluate references without the
  root's `TargetFramework`, `RuntimeIdentifier`, and `SelfContained`, and every framework of a multi-targeted
  reference (a root that another root reaches is evaluated as a root and again as that reference when the two
  contexts differ), and report the properties of each of those evaluations, which the graph comparison checks per
  build context; references that skip framework negotiation (`SkipGetTargetFrameworkProperties`, or
  `SetTargetFramework` without `EnableDynamicPlatformResolution`) keep the referencing project's framework and
  runtime, which evaluation does not follow, but what they write still overlaps reported outputs (an undeclared
  framework fails the build, NETSDK1005; an inherited runtime builds into a subfolder of a reported folder or, in
  the artifacts layout, beside one, under the reported `obj/<project>/`); count `Properties` and
  `UndefineProperties` reference metadata, and `SetTargetFramework` assignments besides the framework, as
  global-property changes, which leave the reference's build context and outputs unknown (D13, D25; the spike
  accepted them); enable the NuGet SDK resolver; diagnose build-environment names that differ only in case.
- **Tests.** `DotnetWatchProjectGraphTests` (real SDKs), including projects, references, and file-based apps that
  end with another configuration (also `debug`, whose output folders differ on case-sensitive file systems), platform,
  or hot reload prerequisite, one that assigns and restores its configuration (D25's limitation), an `AddMsTest`
  project that its launch builds without a configuration while the environment has one (SDK 11 passes it as a
  global property), reference metadata that changes global properties, targets that add references or change their
  build context (reported without running them; also through task outputs whose item names are escaped or have
  expressions, except expressions in the targets of NuGet packages), and projects reached through symbolic links; and
  model tests without an SDK.

### PR 3 - Watch model

W9-W11: the watcher protocol and real-watcher contract tests, the watched-resource state machine, and the
watch policy and preflight planner with `WithWatch` (API review). Nothing is user-visible. Needs PR 1 and
PR 2.

#### W9 - Watcher protocol primitives and real-watcher contract tests

- **Scope.** `DotnetWatchStatus` (bounded NDJSON reader), `DotnetWatchEventInterpreter` (notices with the
  shared EventIds from W4), `DotnetWatchControlPipeServer`, private run-directory and socket helpers (0700
  directories, 0600 sockets, current-user pipes, CoreFx pipe-path length validation), and
  `DotnetWatchContractTests`, which pin the upstream behaviors this design depends on (launch request,
  status lifecycle, `rebuild` restarting without building, orphan relaunch, unapplied package changes), and
  that a service's SIGTERM handler completes when the watcher stops it through `dotnet run` on Linux and macOS
  (U22), run with each SDK of W25's feature-band matrix, because `dotnet run` comes from the project's SDK, not
  the payload. These tests are the gate for every future pin change. The notice set, in particular what a failed build
  reports, follows D35.
- **Fix while landing.** Allocate every directory through `ITemporaryStorage` (the spike hard-codes `/tmp` for
  the pinned-SDK root). `Aspire.Hosting.Dotnet.Tests` has been off Helix since PR 2 (its tests find payloads
  through build-machine paths) and runs weekly on Azure DevOps agents; to bring it back to Helix, make payloads
  resolvable relative to the test output and provide SDK 10 and 11 there (here or in W25).
- **Tests.** `DotnetWatchStatusReaderTests`, `DotnetWatchEventInterpreterTests`, part of
  `DotnetWatchServerInfrastructureTests`, `DotnetWatchContractTests` (outerloop).

#### W10 - Watched-resource state machine

- **Scope.** `IDotnetWatchGroup`, `DotnetWatchGroupFailure`, and `DotnetWatchMember` (application state
  published through W3's state source, separating proxy transport from application state; lifecycle command
  overrides; first-start claims; owned stop/start), tested against a fake group. Land as partials (state,
  commands, first start). Write the `docs/specs` document before W12 starts: the member state machine and
  its precedence rules (failure, manual stop, coordinator stop/start, model, terminal, application), with the
  core-versus-application part that W3 implements in core (D27, D50), and the per-group operation queue that
  W12 implements. Per D50, the member reports only what watch observes: a custom in-progress state rather
  than `Waiting` during a planned watcher replacement, and never `Finished`, because the watcher reports only
  non-zero exits (U4). It replaces all four lifecycle commands (D51), and its Stop follows D55 while an
  instance shows `UnresolvedParameters`.
- **Fix while landing.** Replace the duplicated literals for canceled and not-running command results with
  localized resources in `Aspire.Hosting.Dotnet` (`CommandStrings` is internal to `Aspire.Hosting`, and D27
  rules out `InternalsVisibleTo`); publish a start time for watched resources (the owner's usage run found
  that the dashboard shows none for them).
- **Tests.** `DotnetWatchMemberTests`.

#### W11 - Watch policy, eligibility, and preflight planner

- **Scope.** Policy gates (Run mode, `RunConfiguration.DefaultResourceWatchEnabled`, suppression values, IDE
  ownership); eligibility (exclude `WaitForCompletion` targets, `WithTesting` resources while `aspire test`
  collects them (D13), persistent lifetimes, custom launches, multi-targeted runnable projects (the request
  cannot select a target framework until U2's `--framework` ships), and non-Debug configurations (D26; for
  polyglot AppHosts, which have no build configuration, each project's evaluated configuration), or fail
  with `WithWatch(true)`); the planner (evaluate project resources, and `AddMsTest` test projects as
  unwatched build owners, evaluated with the project, configuration, and target framework that `AddMsTest`
  records in W8's internal annotation, D48; iterate ownership over output components, merge groups that
  share outputs, detect duplicate project names, pin the SDK for multi-root temp directories, apply D25's rule
  (W8's `FindBuildContextProblems`, asking for `Platform=AnyCPU` in groups whose project files the watcher builds
  through its temporary `.slnx`; the solution lists only the roots, so checking their references too is
  conservative, and file-based apps build on their own) to evaluations in the watcher's context whose requests list
  `Configuration` in `RemovedEnvironmentVariables`, as W12 removes it from the watcher's environment (D25), and
  exclude `WithBuildEnvironment` and `WithDotnetBuildEnvironment` resources (D25), report exclusions, guard
  ordinary Rebuild); experimental
  `WithWatch` with an internal `DotnetProjectWatchAnnotation` (D36: `WithWatch(true)` means "required", unlike
  the implicit default; API review before merge); `DotnetProjectBuildCoordinator` hooks. The planner only
  computes groups and diagnostics; no build handoff yet.
- **Fix while landing.** Do not log "[watch] ... default is disabled" or publish exclusion status for every
  `AddDotnetProject` resource when watching was not requested; replace the static `ConditionalWeakTable`
  registries with builder-scoped state and the `*ForTesting` hooks with injected seams; reserve the
  `dotnet-watch` resource name only when a group is created; emit the `AddProject` migration notice (D34);
  bound preflight cost (cache evaluations per generation; scope "unknown" reasons to the SDK scope or output
  root, so one unevaluable project does not disable all watching; a graph with a `TargetAddsReferences` issue is
  such an "unknown" reason for D16, like an unevaluable project, because its build builds projects that the graph
  lacks); split the spike's 2,034-line
  `DotnetWatchPreflightTests` into planner, runtime, refresh, and reload classes. Before evaluating
  `WithBuildEnvironment` resources in the ordinary context (they run unwatched, D25, and their outputs count for
  D16), resolve values named `Configuration` or `TargetFramework` the way the build coordinator applies them:
  W8's evaluator rejects a request that passes either value twice. W8's evaluator handles file-based apps on
  every SDK 10 band, so whether the watcher supports them on older bands is decided here, with W9's contract
  evidence.
- **Tests.** `DotnetWatchEligibilityTests` (including the polyglot configuration rule, D26, and the exclusion of
  `WithBuildEnvironment` resources, D25), planner tests.

### PR 4 - Opt-in service watching

W12-W14: watch groups and the first end-to-end hot reload, project-file refresh, and reload, recovery, and
the backchannel RPCs. Opt-in only, and until PR 5 only with CI-built packages (section 5's packing rule).

#### W12 - Watch group runtime: first end-to-end hot reload

- **Scope.** BeforeStart orchestration; proxy launch rewrite (`WithLaunchToolArgs` to
  `dotnet exec <WatchHost> proxy ...`), `WaitFor` on the group server, and the EF build-output barrier,
  which follows the current watcher's current build and fails requests while that build has failed, or while
  hot reload changes since the group's last full build are missing from its output (D7);
  forwarding and restoring the environment, with the names to forward computed by W3's late configuration
  callback (D46, D52), written with `DotnetWatchHostProtocol.FormatVariableNames` (a JSON array, because a
  variable name can contain any character but `=`), and the values read by the proxy from its own environment at
  launch; the hidden `dotnet-watch` server resource with its health check;
  status monitoring with post-restore revalidation; terminal notices and `[watch]` resource-log lines,
  including the failed-build summary (D35) and, under affected .NET 11 watchers, the launch-failure notice
  for web projects whose browser tools are off, which names the setting that W8's evaluation reports, the
  upstream issue, and the opt-out (D13, U15);
  Restart through the control pipe (its `rebuild` command relaunches the project's running instances without
  building); Stop by stopping the instance's proxy, which closes its resource-pipe connection so the watcher
  terminates the application (the control pipe has no stop command, U5);
  failure fencing; contained-cleanup acknowledgement before deleting run directories, with a new cleanup marker
  for each server (`server` refuses a marker that already exists, because an earlier server's marker would
  confirm the cleanup of a watcher that is still running); shutdown;
  watcher-environment build properties: none but the hot reload prerequisites of file-based apps (D25, U12), so
  no configuration and no `WithBuildEnvironment` values, and no extra settings for other configurations (D26); a
  `Configuration` variable that the AppHost's environment would pass on is removed (D25), and W12 decides whether
  watched services get it back by forwarding its name through the proxy (D46), as unwatched services inherit it.
  Until W14, Rebuild reports that the run must be restarted.
  Splittable: W12a (server resource, launch rewrite, build handoff, EF barrier, status, notices, failure
  fencing, contained cleanup, shutdown; everything D13 requires once a build is handed off) and W12b
  (Restart through the control pipe, and Stop through the proxy).
- **Fix while landing.** Restructure the spike's `WatchServer` (about 2,200 lines, six locks, volatile flags,
  nested completion sources) around one serialized operation queue per group, as specified in W10; make
  restart and reload timeouts configurable; align `AsWatchSystemResource` docs with the hidden, refused server
  commands; record the first startup and memory baseline (see the rules above). Handle containers whose PID 1
  does not reap orphaned processes (for example `sleep infinity` without `--init`, common in dev containers): the
  shared supervisor's cleanup verification counts the zombies of the watcher's killed services as alive, so the
  WatchHost's `server` cannot confirm cleanup and exits 71 (found in a Linux container while validating PR 2; with
  an init process it passes). For example, make the guardian a child subreaper that reaps them (CLI and RemoteHost
  owners share that code).
- **End to end.** The parts of `builds` (SDK 11 and 10: initial build failure, recovery by a source fix, EF
  barrier, including an EF command during a rebuild, one that fails after a failed build, a retry after
  recovery, and one that fails after a hot reload, D7; Restart and Stop with W12b), `replicas`, and
  `compatibility` (a Release AppHost runs its services unwatched with a notice and fails with
  `WithWatch(true)`, D26; a web project with browser tools off fails to launch on SDK 11 with the notice that
  names its setting, U15; launch profile, working directory, arguments, file-based app) that don't need W14,
  plus `https`, and the run-time part of the spike's payload checks (a watch run uses the packaged watcher and
  WatchHost and downloads nothing; W7 checks the packed bytes). With these scenarios, design D37's Windows
  smoke subset for pull requests (CI owners review).

#### W13 - Project-file observation and guarded refresh

- **Scope.** The polling observer of evaluated project and import inputs plus ancestor `Directory.*` and
  `global.json` files (polling replaced `FileSystemWatcher`, which exhausted Linux inotify instances); the
  maintenance loop; guarded refresh (stop instances, stop the server with confirmed cleanup, revalidate,
  start a fresh watcher, resume); keeping the last good graph after a transient evaluation failure;
  restarting a stuck file-based app's dedicated watcher; the refresh-only evaluation data that W8 leaves out
  (Compile items, package references, and the classification of what a change needs). Restarting the group after a
  package or project reference change is U6's workaround: W9's `PackageReferenceChangeIsNotDeployedByTheWatcher`
  contract test pins the failure it prevents, and W27 drops that restart once a pinned watcher passes the test (U6:
  [dotnet/sdk#57567][sdk-57567]). File-based apps report only their `.cs` file and the `Directory.*` files that
  apply to them as imports, not the files that those import (U23), so the observer also covers those files, or
  its notice says that edits to them need a restart.
- **Fix while landing.** Observe `NuGet.config`; measure and reduce polling cost (the spike stats every
  evaluated import, including SDK files, four times a second per group).
- **End to end.** `isolation`.

#### W14 - Reload, recovery, and backchannel watch RPCs

- **Scope.** Rebuild with a fresh watcher; recovery from recoverable group failures; Start after Stop or
  crash; requested-start ordering; canceling a watched member's pending start through the W2 seam; orphan
  purge (U10); core `WatchResourceWatchStatusAsync` (`resource-watch-status.v1`) and
  `ReloadWatchedResourcesAsync` (`resource-watch-reload.v1`) with their DTOs, placed with the main
  backchannel contract.
- **Fix while landing.** Serve the status stream only to subscribers and only when watch-tagged resources
  exist; keep the existing `GetDashboardUrlsAsync_InPublishMode_ThrowsWithPublishGuidance` row (the spike
  dropped it); resolve the conflicts with `main`'s `test-lifetime.v1` and `test-reporting.v1` capabilities.
- **Tests.** Reload and recovery tests; `AppHostRpcTargetTests`.
- **End to end.** The rest of `builds`, `replicas`, and `compatibility`: watched Rebuild and its group
  isolation, an EF command that hot reload had blocked and that succeeds after Rebuild (D7), Start after
  Stop, replica restart/stop/start, `resource file rebuild`, and Rebuild refused after unconfirmed cleanup.

### PR 5 - CLI and watcher in releases

W15-W17 and W23: CLI plumbing and notices, CLI controls with the retirement of `main`'s legacy path
(D33), CTRL+R, and the threat model. W16 also turns payload packing on in official packages (D18), so
opt-in V2 service watching works with released packages from this PR on. Before it merges, the threat
model (W23) and W25's payload signing and published-package checks must pass. Opt-in watching ships
before the final Windows/macOS and performance gates (PR 6) and stays experimental until then.

#### W15 - CLI process plumbing, watch notices, and coverage

- **Scope.** Process plumbing (new invocation options, `Clone`-based forwarding, graceful-shutdown target,
  `-getTargetResult`, watcher-output marking), backchannel clients for the W14 RPCs, notice forwarding by
  exact category and EventId (including D54's invalid-value warning), the coverage line, and suppression of
  raw watcher output (D12). A failed build prints the D35 summary.
- **Fix while landing.** Use a new option name for the owned-connector behavior (`main` already uses
  `DisableExtensionLaunch` for `aspire test`); print coverage only when the AppHost advertises the
  capability **and** reports watch-tagged resources (the spike printed "coverage unavailable" for every
  older AppHost); no always-on "AppHost edits" row; review that `CreateInstrumentedProcessOptions` now
  forwards every option for all commands (the spike widened it) and keep only what each command needs.
- **End to end.** The no-raw-output part of `terminal`.

#### W16 - CLI watch controls, launch constraints, and polyglot

- **Scope.** `--no-watch` on `aspire run` and `aspire start` (D30): it turns AppHost-edit watching off and
  passes the AppHost (C# or the polyglot AppHost server) the private per-run switch, which core applies after
  configuration, so arguments passed to the AppHost cannot override it (D22, D23); without it, AppHost edits
  follow `features.defaultWatchEnabled` (D31) and the CLI sets nothing for resources. IDE ownership;
  `--no-build` suppressing implicit watching while conflicting with explicit requirements; `--detach`
  forwarding; Aspire Terminal ownership; private environment projection into the AppHost and the polyglot
  AppHost server (suppression values `no-build`, `discovery`, `native`);
  native protocol-v2 warning; language-native guest AppHost watching. Turn payload packing on in official
  packages (moved from W26, D18), so the release that retires the legacy path also lets users opt into V2
  service watching, and document in the package README that `ASPIRE_DOTNET_WATCH_TOOL_PATH` names code the
  AppHost runs (a trust point, reviewed with W23; PR 2 documents it only in code, because nothing reads it
  before PR 4).
- **Fix while landing.** Restore guest-native AppHost watching in IDE-owned runs (`main` enables it; the
  spike lost the separate flag from its own commit `dfd893a8d6`); make `aspire test` runs default to no resource
  watching (D21); make `aspire start` forward `--no-watch`; say in the help text that `--no-watch` keeps
  `WithWatch(true)` resources watched; describe `defaultWatchEnabled` as covering AppHost edits only (D31);
  do not port the spike's `--watch` option; remove dead strings and checks; check VS Code's Run Without
  Debugging, where the extension also sets `ASPIRE_EXTENSION_DEBUG_SESSION_ID`, so services may get neither
  Aspire's watching (D8) nor the IDE's hot reload. Tell the run hook apart from a user's `--no-build`:
  `main`'s hook (`Aspire.Hosting.AppHost.in.targets`) delegates a plain `dotnet run` to
  `aspire run --no-build`, because `dotnet run` has just built the AppHost, while the spike turns every
  `--no-build` into the `no-build` suppression; a plain `dotnet run` would then run services unwatched,
  against D21, and fail when a resource has `WithWatch(true)`. The hook should instead mark the AppHost as
  already built (for example with its own private marker), which neither suppresses nor rejects watching.
  Retire `main`'s legacy path (D33): with `defaultWatchEnabled`, a project-based C# AppHost starts through
  the normal launch path, as without the flag (a direct launch, with `dotnet run` as the fallback), and the
  CLI prints a one-time notice per run that AppHost edits need a restart until W19; ship a breaking-change
  note with the release that contains PR 5.
- **End to end.** `policy` (including a plain `dotnet run` of the AppHost, which goes through the run hook:
  with `AppHost:Run:DefaultResourceWatchEnabled=true` its services are watched, not suppressed, and a
  `WithWatch(true)` service is watched, not rejected; W26 checks the built-in default), `native`, `typescript`
  (including a service whose default configuration is Release, which runs unwatched, D26).

#### W17 - CTRL+R: rebuild watched services

- **Scope.** The interactive key listener, Services mode through `ReloadWatchedResourcesAsync`, per-group
  results, hint text, and reload telemetry (needs telemetry and privacy review).
- **Fix while landing.** Avoid silently consuming unrelated keystrokes, or document it; keep availability
  rules (interactive terminal only; not in CI, JSON output, `--detach`, or the VS Code extension).
- **End to end.** CTRL+R part of `terminal`.

#### W23 - Security review and threat model

Threat-model and fix: local IPC (resource, status, and control channels; Windows ACLs; 0700/0600
Unix permissions; session identity), environment forwarding (D24, U1), the `SSL_CERT_*` command-line
exception, the authoritative tool-path override, payload integrity, private run directories, and telemetry
content. The spike recorded "no threat model" in its checklist. Finish it before PR 5 merges, because PR 5
ships the watcher in official packages; fixes land in PR 5 or in the PR that introduced the problem.

### PR 6 - Readiness and default-on

W21, W22, W24, W25, and W26: the final Windows/macOS and performance gates, graduation review and
documentation, the rest of distribution and servicing, and the default flip as the last commit, so it
can be reverted alone.

#### W21 - Windows and macOS validation

Run the contract tests and the process-driven end-to-end scenarios (D37) on Windows and macOS runners and fix
what they find: resource, status, and control named pipes and their single-instance behavior; job-object
containment and exit codes; Unix socket path limits under `/var/folders`; case-insensitive paths; signal
mapping; `LaunchGate` mutexes; `TMP`/`TEMP` redirection; that DCP's stop reaches the WatchHost on Windows (W5
runs the watcher's tree on a console of its own, so DCP's console control event reaches only the WatchHost).
W7 already runs the `payload` scenario on
Windows in pull requests and on macOS outside them; add the contract-test jobs and any scenario jobs still
missing. Linux success says nothing about these platforms.

#### W22 - Performance gate

Measure on representative hardware, with the `startup-perf` skill and profiling activities that W22 adds
(PR 2 re-lands no profiling; name them per `main`'s conventions rather than the spike's
`aspire/hosting/dotnet-watch/*`): startup of plain and resource-watched runs; preflight
process launches (the spike estimates about 22 per watched project plus 6 per other project per group,
sequential); watcher memory; polling CPU; first-edit latency (about 4 s in the spike); project-file refresh
(15-29 s). Set budgets, optimize (parallel and cached evaluation, narrower scope, polling intervals), and keep
the outerloop `startup` scenario. Default-on (W26) requires agreed budgets.

#### W24 - Graduation review, documentation, and playground

Graduation review of the public APIs and diagnostic IDs already reviewed when they landed (W2, W3, W4,
W11): which stay experimental, under which IDs, and what changed since their review. Also: the protocol specs
in `docs/specs` and an update of W10's state-machine spec; the integration README (split from the spike's 220
lines by feature); aspire.dev ([Hot Reload and watch][hot-reload-docs], `ASPIREWATCH001` with the D32 rename
and D54's parsing, and the `ASPIRERESOURCELIFECYCLE001` page added with PR 1 (D53), updated for what
graduates); breaking-change notes for the CLI changes
(`defaultWatchEnabled` now covers AppHost edits
only, and C# AppHosts no longer run under `dotnet watch` (D31, D33), `AddProject` resources lose the watching
that `defaultWatchEnabled` gives them on `main` (D34), `--no-build` suppresses instead
of failing, IDE-owned runs ignore the default, new private environment variables); `--no-watch` as the
per-run switch (D22, D30), the test-host default (D21), the environment differences of watched services (D24),
non-Debug configurations and multi-targeted services running unwatched (D26, U2), `WithBuildEnvironment`
resources and projects whose files give them another configuration or platform running unwatched, and a project
that changes its configuration only temporarily during evaluation building under watch as its files say (D25),
the SDKs that run unwatched (previews of the next major,
its release candidates outside daily builds, and majors past their end of support; D40, D41), the .NET 11
watcher's launch failure for web projects whose browser tools are off and its opt-out (U15), graceful shutdown cut
short for watched services on Linux and macOS with SDKs that have U22's race, if its fix has not shipped by then,
and the shared-project rule (D16 and D48, next to `WithWatch(false)` and `WaitForCompletion`) in aspire.dev, and
that a multi-project watch group builds through the watcher's temporary solution, so a project whose outputs depend
on solution properties (for example `$(SolutionDir)`) builds elsewhere than in an unwatched run, which v1 does not
detect (DQ-3); that references a target adds make a project file's resource run unwatched, while v1 detects no such
target for file-based apps, no project that a target builds through the `MSBuild` task or `Exec`, and no reference
that a NuGet package's target adds through an item name with an expression (W8); a
trimmed `playground/DotnetProjectWatch` without historical records, screenshots, or the `SPIKE` header (its
`package-lock.json` needs explicit approval), or an extension of `playground/DotnetProject`.

#### W25 - Distribution, official build, and servicing

Per D6, in PR 5, before packing turns on (D18): verify signing of repackaged payloads in the official build
(validate with the internal `microsoft-aspire` pipeline), and run the prebuilt polyglot server path against a
published package. The rest lands in PR 6: test the SDK feature-band matrix; provision SDK 10 and 11 in CI
beyond the GitHub Actions jobs that PR 2 covers (Azure DevOps agents and Helix, where those tests skip);
restore Helix execution for watch tests (`Aspire.Hosting.Dotnet.Tests` has been off Helix since PR 2). Per
D39, run full hot reload sessions on installations whose newest
runtime of the major is older than the payload's upstream requirement (for example SDK 10.0.400, which carries
runtime 10.0.11). Contract tests (W9) gate every pin bump; with D39's runtimeconfig, a bump no longer raises the
runtime floor. Per D40, document the yearly next-major steps (add the RC1 watcher on `main` when the repository
moves to the RC1 SDK, bump it with each RC, switch to the GA watcher at GA, and switch or drop it on release
branches cut during the RCs), and run the contract and end-to-end tests against the RC payload while `main`
carries one. Per D41, the steps also remove a major's payload, its CI SDK, its contract tests, and its
version-specific adapter code in the first Aspire release after that major's end of support (for 10 and 11,
after 2028-11-14), listed as a breaking change.

#### W26 - Enable resource watching by default

Flip the Run-mode default for developer runs (D21) while test hosts stay off: `Aspire.Hosting.Testing`
defaults to no resource watching, as it does for the dashboard, and `aspire test` (W16) passes the same
default. Payload packing is already on (PR 5, D18). Opt the remaining coordinated-build and contract tests
out explicitly, keep the Blazor gateway excluded (custom launch), finalize docs and release notes. Requires
W21-W25. Land the flip as the last commit of PR 6, so it can be reverted alone. End to end: `policy` checks the
built-in default, so a plain `dotnet run` of the AppHost and `aspire run` watch services by default, and
`aspire test` doesn't (D21).

### PR 7 - C# AppHost-edit watching

W18-W20 start after W26 ships in PR 6 (D20), follow D29 (the CLI detects AppHost edits and rebuilds), and
depend on DQ-6. Before AppHost-edit watching covers C# AppHosts, they repeat for the AppHost what W21-W24
do for services: Windows and macOS validation, performance budgets for replacements, a threat-model
update (including the generation copies, D42), and docs (including which AppHosts are not AppHost-watched,
D43, D47, D49). If the D29 re-estimate grows this PR well past the size guideline, land the inert
controller (W18) as its own PR first.

#### W18 - AppHost generation controller and change detection (inert)

- **Gate first (D29).** Before this work starts, measure edit-to-new-generation latency, including the copy
  of each generation (D42), on the spike's 2-core baseline and on Windows; confirm that the CLI can observe
  the AppHost's evaluated inputs by sharing W8's evaluation and W13's observer rather than duplicating them.
  If the gate fails, revisit DQ-7, or DQ-16 if only copying is too slow. The CLI finds the evaluation adapter
  and the AppHost's SDK and `dotnet` executable with plain MSBuild property queries of the AppHost (PR 2 ships no prelaunch
  target), and runs the adapter through its own client on `IChildProcessFactory`, sharing W8's protocol;
  decide whether the CLI uses the adapter from the AppHost's restored `Aspire.Hosting.Dotnet` or a copy in
  its bundle.
- **Scope.** The CLI generation controller (coalescing; a complete drain that stops the old AppHost and
  waits for confirmed resource cleanup, D47; a fresh AppHost and backchannel), wired but inert; each
  generation's copy of the build output under the AppHost's `obj` folder (D42, D44), the first included, made
  after a successful build while the old generation still runs and deleted when its generation exits; the
  CLI-side change source: observe the AppHost's evaluated inputs, rebuild the AppHost without building the
  projects it references but whose output its build does not use, such as `AddProject` services (D45;
  analyzers and source generators still build), and request a replacement only after a successful build (a
  failed build keeps the old generation running and reports the error). Keep the change source pluggable so
  a `host`-based source (DQ-7 option C) can be added later. No AppHost-side code: no module initializer,
  `MetadataUpdateHandler`, or private notification protocol in `Aspire.Hosting`. Splittable into change
  source and controller.
- **Fix while landing.** Do not skip a replacement when the rebuilt AppHost assembly is unchanged:
  referenced libraries and configuration read while building the model can change the model without
  changing that assembly; sweep stale generation state, including copies left behind by a killed CLI,
  deleting only copies whose lease is gone (D42); define how many edits a pending rebuild coalesces.

#### W19 - C# AppHost watching by rebuild and replacement

- **Scope.** Turn on D29 for project-based C# AppHosts per DQ-6: which AppHosts qualify (without hot reload,
  fewer than `host` required; AppHosts do not qualify if the direct launch cannot start them, file-based
  ones included, or if their launch is not copy-safe (D43), if they cannot confirm resource cleanup (D47),
  or if their compiled build graph includes a project that a running service builds or runs from (D49);
  decide whether a plain `dotnet run` with `defaultWatchEnabled` watches AppHost edits: the run hook hands
  the CLI an AppHost that is already built (W16), and on `main` that run fails with
  `NoBuildNotSupportedWithWatchMode`); querying the launch metadata again after each successful rebuild,
  bypassing the CLI's caches, and launching each generation from its copy through the normal direct launch
  (D42, D43); accepting each generation's backchannel; detecting early exit of the AppHost; replacement
  after a successful rebuild and confirmed resource cleanup (D47); the once-per-run notice that
  `AddProject` services pick up edits only after a restart (D45); removing the restart notice that W16
  added (D33) for qualifying AppHosts, and saying why for the others (D43, D47, D49).
- **Fix while landing.** Define behavior when the AppHost exits after startup in a watch run (the spike
  keeps waiting silently); make the summary row correct for `--detach`, and stop showing its "model changes
  replace the AppHost generation" wording for polyglot language-native watching, where it is inaccurate;
  measure the replacement ladder against the budget set for PR 7.
- **End to end.** `csharp` (also on Windows, where each rebuild must succeed while the previous generation
  runs, D42), `csharp` on SDK 10, `mixed-sdk`.

#### W20 - CTRL+R: reload the AppHost generation

- **Scope.** AppHost mode of CTRL+R, reload handover to the replacement generation, and the interactive
  wait after a failed replacement build. **End to end:** CTRL+R part of `csharp`.

### Recurring

W27 is maintenance driven by upstream releases, outside the seven PRs.

#### W27 - Upstream adoption (recurring)

As section 6 items ship, remove the matching workaround behind a version check, extend the contract tests,
and update pins. When an SDK-provided watcher ships (U14), switch to it and keep the bundled payloads as the
fallback for older SDKs (D6). When U13 and U3 ship, evaluate a `host`-based AppHost change source against
D29's conditions. When U19 ships, drop D39's runtimeconfig for payloads that require only `<major>.0.0`.
When the pinned .NET 11 watcher includes U15(b)'s fix, drop the launch-failure notice for web projects whose
browser tools are off (D13). Before structured compile errors from U4 reach the terminal (D35), revisit D38:
they come from the payload's Roslyn, so without satellites they would be English. When a pinned watcher passes
W9's package contract test (U6), drop W13's restart after package and project-reference changes. When U2's
`--framework` ships, watch multi-targeted services. When the watcher takes build properties (U7,
[dotnet/sdk#57535][sdk-57535]), pass `WithBuildEnvironment` values to it as global properties and watch those
resources (D25).

When U21 ships, apply D57 to unwatched services as one change: launch `.csproj` services with
`dotnet run --no-build` and name every variable that Aspire sets for the service as runtime-only (the names
come from D52's callback, as for the watch proxy; DCP fills in values as today), with build inputs still passed
as global properties (configuration, the `WithBuildEnvironment` response file, the artifacts path, and the
Windows MSBuild salt), and do the same for file-based apps; keep the `ComputeRunArguments` query only for the `TargetPath` and `UseAppHost`
properties, report the launch command as `run`, and let VS Code's attach use `TargetPath` for `run` launches
too; check `WithTerminal` (the terminal now belongs to `dotnet run`), CTRL+C and stop signals (the selected
SDK must include the fix for U22, or the application loses graceful shutdown), the PID that
`aspire describe` and the dashboard show (`dotnet run`'s), the extra process per instance, and startup time
against the direct launch; and document that runtime startup settings in a service's environment (profilers,
startup hooks) also apply to the `dotnet run` process (U21). When U1 ships, watched services get their
environment at the process level, replacing D24's agent delivery.

## 6. Upstream .NET SDK watcher issues and asks

Aspire's watch depends on `Microsoft.DotNet.HotReload.Watch.Aspire` (`dotnet/sdk`
`src/Dotnet.Watch/Watch.Aspire`) and the watch core it shares with the SDK's `dotnet watch`. Every item
below was verified against the sources of the spike's pins (11.0.100 is `dotnet/dotnet` [`297acf93`][w-rev11];
10.0.403 is [`5a2162be`][w-rev10], with identical launch, status, and control code) or against the spike's measured
behavior, and was checked against open `dotnet/sdk` issues on 2026-11-29. PR 2's pins, 10.0.405 and 11.0.101, have
the same watcher source except the CVE-2026-114155 fix (section 7.1). "To file" means no existing issue was found;
file it and replace the marker with the link. The items that were "to file" were filed on 2026-12-14, after the
`dotnet/sdk` watch owner's review in [#23174][aspire-23174], with their repros re-run on the 10.0.405 and 11.0.101
watchers; U19 stays held. The plan assumes that items not implemented yet do not ship before the first release,
which uses the workarounds listed here (section 5).

Priority: **P0** blocks a supported (non-experimental) release or is a security concern; **P1** forces
substantial Aspire workarounds or excludes common scenarios; **P2** affects quality, UX, or less common
scenarios.

| ID | Upstream behavior | Effect on Aspire and current workaround | Ask | Tracking | Priority |
|---|---|---|---|---|---|
| U1 | **Service environment cannot be delivered securely and faithfully.** `server` launches each service as `dotnet run --no-build`. Request variables go over RPC to the in-app hot reload agent, which applies them with `Environment.SetEnvironmentVariable` before `Main` ([client][w-client], [agent][w-agent]; the CVE-2026-69806 fix: advisory [dotnet/sdk#56167][sdk-56167], merged for 11.0 in [dotnet/sdk#56198][sdk-56198], present in both pinned sources). On Unix that changes only .NET's managed environment: native code (`getenv` in OpenSSL, native libraries) cannot see the values. Host/runtime settings read before startup hooks (`DOTNET_*` runtime knobs, `CORECLR_*` profiler settings used by APM and OpenTelemetry auto-instrumentation, `DOTNET_ADDITIONAL_DEPS`) are ignored. The client sends nothing when the runtime reports no hot reload capabilities, and nothing reaches the app if the agent cannot load; the service then starts **without its Aspire configuration** (ports, connection strings, OTLP). The app also inherits the watcher process's own environment. The only process-level channel, `-e NAME=VALUE` (also the `resource` command's `--environment`), exposes values on process command lines ([dotnet/sdk#57001][sdk-57001]). | Watched and non-watched runs can behave differently, and secrets cannot use the process-level path. The spike forwards only app-model variable names over a private pipe (`ASPIRE_DOTNET_WATCH_FORWARD_ENV`), resets watcher-only variables through the agent (`ASPIRE_DOTNET_WATCH_RESTORE_ENV`), sends only public `SSL_CERT_DIR`/`SSL_CERT_FILE` with `-e`, and excludes contexts where the agent cannot work (projects that disable startup hooks or metadata updates, including non-Debug configurations that set them unconditionally). The reset uses an empty value when the service has none, because the request cannot carry a removal; since .NET 9 `Environment.SetEnvironmentVariable` sets an empty value instead of removing the variable, so in services on .NET 9 or later such a variable stays defined with an empty value. Aspire keeps this approach until U1 is fixed (D24). | Apply request variables to the launched **process** environment (not its command line), independently of hot reload capability; allow a clean, explicit environment instead of inheriting the watcher's; report delivery failures as status events. [dotnet/sdk#57520][sdk-57520] proposes the mechanism: an env file for `dotnet run` whose variables reach only the launched process. Keeping variables out of target resolution is a separate ask (U21). | [dotnet/sdk#57520][sdk-57520] (what `server` needs from it: [comment][sdk-57520-aspire]) | P0 |
| U2 | **Thin launch contract.** Requests name the entry point (`EntryPoint`, set from the `resource` command's `--entrypoint`: a `.csproj` file or a file-based app's `.cs` file), but `server` uses it only to identify the project and to run `dotnet run` from its directory ([source][w-plf-options]). Unlike `host`, which passes the entry point as `--project` or `--file` ([source][w-host-args]), `server` puts neither on the `dotnet run` command line, and requests have no target framework. The `resource` command forwards its remaining arguments to `dotnet run` as `ApplicationArguments` ([source][w-plf-args]), so the project or file, the working directory, and the `--` boundary before the application's own arguments can be passed that way. | The proxy passes `--project`/`--file`, `-p:RunWorkingDirectory=...`, and `--` as forwarded arguments; W9's contract tests pin how the watcher forwards them. Multi-targeted runnable projects cannot select a framework and run unwatched with a notice (W11). Aspire launches through `dotnet run` (D57); hosts that are not started by `dotnet run` are U20. | A target framework for multi-targeted projects. | `--entrypoint` accepts a project or a `.cs` file; remaining arguments are forwarded to `dotnet run`; `--framework`: [dotnet/sdk#57534][sdk-57534] (open) | P1 |
| U3 | **Watcher environment leaks into applications.** The tool calls `MSBuildLocator.RegisterMSBuildPath(--sdk)` and sets `DOTNET_HOST_PATH` in its own process ([source][w-program]); MSBuild locator variables (`MSBUILD_EXE_PATH`, `MSBuildExtensionsPath`, `MSBuildSDKsPath`) and any variable set to influence the watcher's build are inherited by every launched application, and in `host` mode by the AppHost and all of its children. | Builds started by an AppHost under `host` used the AppHost's MSBuild for services pinned to another SDK. The spike records the AppHost's own values in a private variable that the AppHost restores at startup, and resets watcher-only variables in services through the agent; in services on .NET 9 or later, a variable that the service does not set stays defined with an empty value, because the agent cannot remove it (U1). D29 keeps the AppHost out of `host`, so only services remain affected. | Remove watcher-internal variables from launched processes, or launch with an explicit environment (U1). | [dotnet/sdk#57520][sdk-57520] | P1 |
| U4 | **Status protocol gaps.** Events carry only `type`, project paths, `success`, and `exitCode` ([schema][w-status-event]). `error` is declared but never populated ([source][w-status]); `hot_reload_applied` follows every apply attempt (applied, nothing to apply, or blocked by compile errors); there is no changed-file list or timing; `process_started`/`process_exited` have no PID or request/replica identity; `process_exited` is emitted only for non-zero exits outside restarts and cancellation ([source][w-plf-exit]); there is no agent-connected or ready event and no protocol version handshake. | No compile errors for hot reload attempts (D35 summarizes failed builds from captured output, best effort), no per-replica crash attribution, no `WaitForCompletion` support, no real application PID for `aspire describe` or VS Code resource debugging ([#18602][aspire-18602]). The spike documents these as accepted losses, points notices at the hidden `dotnet-watch` resource logs, and models project-group state. | [dotnet/sdk#56966][sdk-56966] (structured `error`, `no_changes`/`apply_blocked`/`file_changed`, `elapsedMs`, replica id), plus PID in `process_started`, exit events for every exit (including 0), an agent-connected event, a versioned handshake, and a timestamp or build-attempt ID on status events, so callers can match captured output to builds (D35). | [dotnet/sdk#56966][sdk-56966]; the additions: [comment][sdk-56966-aspire] | P1 |
| U5 | **Control protocol.** The only command, `rebuild`, is documented in [dotnet/sdk#53192][sdk-53192] as "a forced rebuild and restart" but only terminates and relaunches currently running processes of the listed projects ([source][w-control]): it does not build, skips crashed processes, and replays earlier deltas. Commands get no response. There is no per-request restart, real rebuild, add/remove root (roots are fixed at server start), delta-history reset, or single-instance stop. | Aspire maps Restart to project-wide relaunch and implements Rebuild, recovery, and project-file changes by replacing the whole group's watcher (15-29 s in the spike's measurements). Replicas cannot be restarted individually. | A request/response protocol with `restart {request}`, a `rebuild` that builds, root add/remove, and history reset. Related: [dotnet/sdk#52018][sdk-52018] (restart one project with CTRL+R). | [dotnet/sdk#57560][sdk-57560]; related: [dotnet/sdk#52018][sdk-52018] | P1 |
| U6 | **Project-file changes are not applied.** After `PackageReference`, `ProjectReference`, or import changes the watcher re-evaluates and restores the graph and updates its workspace ([source][w-reeval]) but neither rebuilds nor relaunches affected projects, and relaunches replay earlier deltas. The watcher has a step that deploys a project's copy-local dependencies to its output (`DeployProjectDependenciesAsync` for `ProjectsToRedeploy`), but it did not run for an added package in the pinned watchers. Repro with plain `dotnet watch` on SDK 11.0.100 (2026-12-11): adding `Humanizer.Core` 2.14.1 logs "No managed code changes to apply"; an edit that then calls `Humanize()` is applied, and every request fails with `FileNotFoundException` for `Humanizer`, with the same PID, no rude edit, no restart, and no `Humanizer.dll` in the output. | Adding a package fails at run time (`FileNotFoundException`, `MethodAccessException`). The spike polls project and import inputs itself and restarts the group with a fresh watcher; the first release keeps that restart (W13), and W9's contract test pins the failure for `server` on both pins. | Rebuild and relaunch affected projects (or emit a restart-required event) and discard stale delta history. | The watch owner: adding a package or project reference need not restart, because watch deploys the package binary to the output directory, and reports a rude edit and restarts the project when it can't; a specific repro was requested. Repro posted on [#23174][aspire-23174-u6]; filed as [dotnet/sdk#57567][sdk-57567]. Re-run on the 11.0.101 and 10.0.405 watchers: only package references fail (an added project reference is built and deployed), because the update builder returns before it records `ProjectsToRedeploy` when a change has nothing to apply | P1 |
| U7 | **No caller control over builds.** `server` passes no build arguments ([source][w-build-args]): no per-root global properties, configuration, target framework, RID, or artifacts path, and no mode that trusts a caller-performed initial build. Process environment is the only input, and it has lower precedence than properties set in project files. | Aspire cannot reproduce its coordinated build context (`WithBuildEnvironment`, `AppHost:BuildConfiguration`, `--artifacts-path` forwarding [#21579][aspire-21579], RIDs). The spike evaluates graphs through an SDK-bound adapter to prove equivalence, gives build-environment projects their own watcher, and requires project-level hot reload settings for non-Debug builds. v1 instead passes the watcher nothing that a project can override, so `WithBuildEnvironment` resources run unwatched until build properties ship, and preflight checks the values that watching needs (D25). Without a trusted external build, keeping Aspire's build would mean building twice, so the watcher is the only initial builder (D7, DQ-3). | Per-root global properties and configuration in `server` (or per resource registration), and an external-initial-build mode with a readiness handshake. | Build properties: [dotnet/sdk#57535][sdk-57535] (syntax and scope: [comment][sdk-57535-aspire]); external initial build: [dotnet/sdk#57564][sdk-57564] | P1 |
| U8 | **Multi-root builds use a temporary solution** ([source][w-slnx]), a workaround for [dotnet/sdk#51311][sdk-51311]. The temp directory's `global.json` scope can select a different SDK, and two projects with the same file name are rejected ([dotnet/sdk#57360][sdk-57360]). The solution also makes `Configuration` and `Platform=AnyCPU` global properties of the roots (section 7.3). | The spike gives affected groups a private temp directory pinned with `global.json` (then restores `TMPDIR`/`TMP`/`TEMP` for services) and runs duplicate-name groups unwatched. D25 requires `Platform=AnyCPU` in such groups. | Build several roots without the temp solution, or create it where SDK resolution matches `--sdk`; accept duplicate project names. | [dotnet/sdk#51311][sdk-51311], [dotnet/sdk#57360][sdk-57360] (fixed by [dotnet/sdk#57362][sdk-57362]) | P2 |
| U9 | **Concurrent first launches of one web project race** on the browser refresh server ("Server not started"), reproducible on `dotnet/sdk` main per the spike. | Replica launches are serialized by a per-project launch gate (named mutex plus marker file). | Make concurrent launches of the same project safe. | [dotnet/sdk#57568][sdk-57568] | P2 |
| U10 | **Unowned relaunches.** A crashed application is relaunched on the next edit even after its requesting connection closed. | An orphan process can hold the stopped instance's port. The spike replaces the group's watcher to remove it. | Relaunch only for a live request. | [dotnet/sdk#57569][sdk-57569] | P2 |
| U11 | **Delta replay on automatic restarts.** Some SDK-accepted edits (for example, a method return-type delete/reinsert) replay a deleted-method delta on every automatic child restart, and are not classified as rude edits. | Documented workaround: Rebuild or CTRL+R (fresh watcher); Restart reapplies the faulty delta. | Fix the replay or classify the edit as rude. | [dotnet/sdk#57566][sdk-57566]: specific to `server`, whose restart after a runtime rude edit relaunches the existing build with the earlier updates; `dotnet watch` rebuilds first and recovers | P2 |
| U12 | **File-based apps in server mode.** Status paths name the virtual `app.cs.csproj`; a failed build of the virtual project cannot be rebuilt; a project-file change can crash a shared watcher; new files in the app's directory (including unrelated outputs) can fail its restore; the file-app `PublishAot` defaults disable startup hooks and metadata updates (every edit fails with ENC0097 on .NET 10). | The spike maps paths, gives each file app its own watcher, restarts it after failed builds, forces `StartupHookSupport`/`MetadataUpdaterSupport`, and documents dedicated directories. | Fix each; enable hot reload prerequisites for file-based apps under watch. | Virtual project path, with a request to service the crash fix [dotnet/sdk#56939][sdk-56939]: [dotnet/sdk#57565][sdk-57565] (the restore failure also affects plain `dotnet watch app.cs`). The .NET 10 `PublishAot` defaults are not filed: plain `dotnet watch` warns and restarts by design, `#:property StartupHookSupport=true` enables hot reload, and .NET 11 targets have it by default. With SDK 11.0.101, `dotnet run --file` without `--configuration` or `--framework` doesn't forward SIGTERM, and the watcher launches services without either, so a file-based app that the watcher stops keeps running, with its port, until `server` ends the watcher's process tree: [dotnet/sdk#57091][sdk-57091]. Aspire's unwatched launches pass `--configuration`, and DCP stops their whole process tree, so they are not affected. | P2 |
| U13 | **`host` command composition.** `host` creates the watcher's Aspire execution service whenever the root has the `Aspire` capability and injects `DEBUG_SESSION_*` settings ([source][w-host-factory]), with no opt-out. This is shared watcher code, so the SDK's own `dotnet watch` does the same (DQ-8). The execution service launches only projects in the root's `ProjectReference` graph and fails other launch requests (HTTP 500), so services whose projects the root does not reference cannot start under it ([#20997][aspire-20997]). It has no status or control pipe, so callers cannot observe AppHost builds, rude-edit restarts, or process identity, or request a restart. | The spike keeps launch ownership with a private CLI owner marker, detects AppHost changes with an Aspire `MetadataUpdateHandler` and a private notification channel, and identifies replacement processes by PID and start time. D29 detects AppHost edits in the CLI instead, so AppHost watching no longer needs `host`. | An execution-service opt-out, and status/control pipes for `host` with process identity. | [dotnet/sdk#57570][sdk-57570] | P2 (needed for DQ-7 option C later, and for the legacy path, DQ-8) |
| U14 | **Distribution and versioning.** The tool is a `DotnetTool` package ([NU1212][nu1212] for `PackageReference`), separate from the SDK's own `dotnet-watch`. A watcher works only with SDKs of its major (it loads that SDK's MSBuild) and needs the runtime patch it was built for (U19). Each payload is about 14 MB compressed (39 MB extracted), mostly Roslyn and its satellite resources that the SDK already ships. Servicing is frequent (10.0.404 is already published). Protocols are unversioned, and `--help` throws ([dotnet/sdk#53697][sdk-53697]). | Aspire must ship or acquire one payload per SDK major and cannot support a new SDK major until it does; it bundles them in `Aspire.Hosting.Dotnet` (D6). | Ship the Aspire watcher commands with the SDK (matched to the selected SDK), or at least as a regular package; version the protocols with capability negotiation; fix `--help`. | [dotnet/sdk#53697][sdk-53697] (`--help`); [dotnet/sdk#57571][sdk-57571] | P1 |
| U15 | **Known bugs in the shipped pins.** (a) 10.0.4xx applies no static web asset updates on macOS/Linux ([dotnet/sdk#54309][sdk-54309], closed; fixed for 11 only by [dotnet/sdk#54536][sdk-54536]). (b) 11.0.100 fails to launch a web project whose browser tools are disabled, in Debug too (`StaticWebAssetsEnabled`, `JSModulesEnabled`, or `EnableHotReloadInRuntimeConfigDevFile` set to `false`, or no `HotReloadBrowserToolsAssetPrefix`), with `KeyNotFoundException` for event 1021 ([dotnet/sdk#57358][sdk-57358], [dotnet/sdk#57123][sdk-57123]). (c) The hot reload startup hook can block forever before `Main` when the handshake never completes ([dotnet/sdk#56918][sdk-56918]); environment delivery happens in the same handshake (U1). | (a) Documented limitation. (b) Documented limitation (D13): watching only Debug builds (D26) avoids the non-Debug trigger; an affected web project in Debug still fails to launch, and Aspire's failure notice names the setting, the upstream issue, and the opt-out (`WithWatch(false)`), because the watcher's own error ("The given key '1021' was not present in the dictionary") does not point to it (W12). (c) A watched service can hang without diagnostics. | (a) Backport [dotnet/sdk#54536][sdk-54536] to `release/10.0.4xx`; (b) fix in 11.0.1xx servicing; (c) add a timeout and diagnostics. | (a) backport requested on [dotnet/sdk#54536][sdk-54536] (2026-10-19, and Aspire's [comment][sdk-54536-aspire]; not in 10.0.405; it affects projects evaluated from another directory, which a multi-project `server` always does); (b) draft fix [dotnet/sdk#57128][sdk-57128]; (c) as listed | (a) P2, (b) P1, (c) P1 |
| U16 | **Shutdown and containment.** The watcher reacts to Ctrl+C only when its stdin is a console. DCP redirects stdin; with web projects the watcher then ignores SIGTERM and SIGINT (the browser refresh server's generic host consumes them), can still relaunch services on file changes, and is killed only after DCP's timeout (10-50 s later); with other projects it exits at once without stopping the applications it launched. When it stops an application, it kills only `dotnet run` after its 5-second grace period, so the application can keep running. Whether the processes it launched were cleaned up is not observable through the protocol. | The spike runs the watcher under the WatchHost `server` supervisor: on a stop signal it allows a short grace period, then kills the contained process tree (a kill-on-close job object on Windows, its own process group on Unix) and writes a cleanup acknowledgement, which the coordinator waits for before reusing or deleting the run directory. | Honor SIGTERM or stdin close (or add a `shutdown` control command), terminate launched applications, and report completed cleanup. | [dotnet/sdk#57561][sdk-57561] (`main`'s legacy path shows a related symptom: the watcher outlives Ctrl+C, [#22627][aspire-22627]) | P1 |
| U17 | **Smaller contract gaps.** (a) The evaluated graph, outputs, and build-context precedence are not exposed, and the watcher's own restore adds imports after a caller's evaluation. (b) `LaunchResourceRequest.LaunchProfileName` (`Optional<string?>`) rejects JSON `null`. (c) The watcher opens a new control-pipe client per `ProjectLauncher`. (d) The resource pipe acknowledges a request before the launch and never carries the application's exit code. | (a) The spike's SDK-bound evaluation adapter reflects over SDK internals that moved between majors (`VirtualProjectBuilder`, `Microsoft.DotNet.FileBasedPrograms`) and re-evaluates after the first successful build (W8; post-build re-evaluation: W12). (b) The spike sends `{"HasValue":false,"Value":null}`. (c) Its control-pipe server accepts repeated connections and keeps the latest. (d) Proxy exit codes never mean application success; health comes from the first `build_complete`. | (a) A graph-and-outputs status event, or caller-supplied build context (U7); (b) accept `null` or omission; (c) one persistent control connection per server; (d) an exit-status record on the resource pipe and a ready event (U4). | (a) [dotnet/sdk#57572][sdk-57572]; (b) and (d) [dotnet/sdk#57562][sdk-57562] (re-run: a null or missing `LaunchProfileName` also stops the listener for later requests, and profile names are never applied); (c) not filed (a new control connection starts only after Ctrl+R in a terminal) | P2 |
| U18 | **MSBuild's up-to-date check ignores `Optimize`.** `_GenerateCompileDependencyCache` hashes sources, references, `DefineConstants`, `LangVersion`, `Deterministic`, `PathMap`, and resources (SDK 11.0.100 `Microsoft.Common.CurrentVersion.targets`), so `CoreCompile` does not rerun when only `Optimize` changes. Not specific to the watcher. | A watched non-Debug build over existing ordinary outputs compiles nothing, so services run optimized code; unoptimized output from a watched build survives later ordinary builds and `dotnet publish` (verified with SDK 10.0.404 and 11.0.100). Aspire does not watch non-Debug configurations in v1 (D26). | Include `Optimize`, and other compiler options that change the output, in the compile up-to-date hash. | [dotnet/msbuild#15882][msbuild-15882] | P2 |
| U19 | **The watcher package requires the exact runtime patch of its release.** `dotnet/sdk` pins every project in the repository to the runtime patch it ships with ([`Directory.Build.targets`][sdk-runtime-pin]: `RuntimeFrameworkVersion` for `Microsoft.NETCore.App`, `DefaultRuntimeFrameworkVersion` for `Microsoft.AspNetCore.App`), so 10.0.403 requires 10.0.14 and 10.0.404 requires 10.0.15 of both frameworks and rejects older patches. Tool packages from the same release that are built in other repositories require a `.0.0` runtime (dotnet-ef 10.0.15: 8.0.0 with major roll-forward; dotnet-openapi and dotnet-sql-cache 10.0.15: 10.0.0). | Each pin bump would stop watching on machines without the newest patch, and .NET shipped three patches in four weeks (October-November 2026). Aspire launches the watcher with its own runtimeconfig that requires `<major>.0.0` (D39), which runs it on runtimes upstream did not build it for. | Build the package to require `<major>.0.0` of both frameworks, like the tool packages of the same release that are built in other repositories. | Held: listed but not filed yet (decision review, 2026-12-02); no existing issue found on 2026-12-02 | P1 |
| U20 | **No hot reload for hosts that the watcher does not launch.** The watcher launches every application with `dotnet run` (U2) and hot reloads only the processes it launches, which it prepares with its startup hook, agent pipe, and browser-refresh settings. The Blazor gateway runs as `dotnet tool exec Microsoft.AspNetCore.Components.Gateway.Cli` and serves Blazor WebAssembly client projects, so those clients cannot be hot reloaded through it; the same applies to any resource whose launch tool is replaced (`WithLaunchToolArgs`). Inferred from the watcher's launch design; not tried with the gateway. | The gateway and resources with a replaced launch tool run unwatched (D13, W26), and the vision's Blazor goal (section 1) has no watch path yet. | A way for a host that Aspire launches to serve hot-reloaded WebAssembly clients: the watcher attaching to a process that it did not start, or a supported way to launch the gateway under the watcher. | [dotnet/sdk#57573][sdk-57573] | P2 |
| U21 | **`dotnet run` evaluates the project with its whole environment.** Before it launches the application, `dotnet run --no-build` evaluates the project and runs `ComputeRunArguments` to find what to start, and MSBuild reads every environment variable as a property. A variable meant only for the application can therefore change the selected output (`TargetPath`, `RunCommand`) when its name matches a property that the project or SDK reads but does not set. Global properties override such values, so only properties outside the caller's global properties are exposed. | Unwatched services keep the direct launch from `ComputeRunArguments` (F5), which evaluates in the build's context (D57). | A way to name variables in `dotnet run`'s environment as runtime-only: excluded from evaluation and target resolution, still passed to the application (for example a list of names in an option or a variable; `dotnet run` could remove them from its own environment before evaluating and set them on the launched process). Names only, so no values reach command lines. This does not stop runtime startup settings (profilers, startup hooks, `DOTNET_gcServer`) from applying to the `dotnet run` process itself; the legacy `ProjectResource` has the same behavior. | [dotnet/sdk#57563][sdk-57563] | P2 |
| U22 | **`dotnet run` cuts its application's graceful shutdown short on Linux and macOS (11.0.2xx and later).** When `dotnet run` receives SIGTERM, its exit handler forwards SIGTERM to the application and waits, while its main thread, which polls a cancellation token every 100 ms, kills the application's process tree as soon as it sees the cancellation; an application whose SIGTERM handling takes longer than one poll interval is killed partway through shutdown. The race came with [dotnet/sdk#56332][sdk-56332] on `main` and was backported to `release/11.0.2xx` ([dotnet/sdk#57228][sdk-57228]); neither pinned source has it (their `dotnet run` forwards SIGTERM on exit and waits). Windows is not affected. Not reproduced by Aspire; from the fix's analysis and the sources. | The watcher launches services through the `dotnet` muxer, so `dotnet run` comes from the SDK the project selects, not from the payload. With an affected SDK, watched services on Linux and macOS lose graceful shutdown (shutdown hooks, final telemetry export, data flushed on exit) whenever the watcher stops them, because it sends SIGTERM to `dotnet run`: Stop and Restart (W12), automatic restarts after edits that cannot be hot reloaded, and watcher replacement (W13, W14). Aspire cannot work around it, because the proxy cannot reach the application process: a documented limitation (W24), detected by W9's contract test. D57's switch of unwatched services (W27) depends on the fix, because DCP would then stop `dotnet run` instead of the application. | Merge [dotnet/sdk#57522][sdk-57522] and backport it to `release/11.0.2xx`. | [dotnet/sdk#57522][sdk-57522] (open); [dotnet/sdk#57512][sdk-57512]; backport to `release/11.0.2xx` requested: [comment][sdk-57522-aspire] | P1 |
| U23 | **File-based app evaluation reports no imports.** `dotnet build <app>.cs -getProperty/-getItem`, through which W8 evaluates file-based apps without SDK internals, returns property values and items only, and its evaluation-only path attaches no logger besides the console and binary loggers. A binary log would list the imports, but it also writes evaluated values to disk, including passed values that can be secrets. From the SDK sources; not tried. | The evaluated graph lists a file-based app's `.cs` file and the `Directory.*` files that apply to it as its imports, but not the files that those import, so W13's observer cannot see edits to them without more work (W13). | Report the evaluation's imports in the JSON of the property and item queries (for example an `Imports` entry or a `-getImports` switch), for file-based apps and project files alike. | To file | P2 |

Other open upstream items that touch Aspire scenarios but do not drive this plan:
[dotnet/sdk#50156][sdk-50156] (Blazor WebAssembly delta failure under an AppHost) and
[dotnet/sdk#53058][sdk-53058] (an Aspire-mode watch test failing on Linux and macOS).

**Engagement.** File new items with minimal repros, and agree ownership with the `dotnet/sdk` hot reload owners
before Aspire builds more workarounds. U19 is held: file it only when the hold is lifted. U1, U4, U7, and U14
have the most leverage: together they would remove most of the WatchHost environment handling, the evaluation adapter's equivalence
checks, the accepted observation losses, and the payload logistics. W27 removes workarounds as fixes
ship; until then each workaround stays isolated behind the contract it compensates for, with a comment
linking its upstream item.

## 7. Verified watcher contract (reference)

This section records the upstream contract the design depends on. Section 6 lists its gaps.

### 7.1 Versions, payloads, and runtime

| Version | Source revision | Payload | Runtime requirement |
|---|---|---|---|
| `10.0.405` (pinned from PR 2) | `dotnet/dotnet` [`13555f31`][w-rev10-405] (published 2026-12-08) | `tools/net10.0/any/`, 182 files, 14.2 MB nupkg, 39.4 MB extracted | `Microsoft.NETCore.App` and `Microsoft.AspNetCore.App` 10.0.16 |
| `11.0.101` (pinned from PR 2) | `dotnet/dotnet` [`d203efbc`][w-rev11-101] (published 2026-12-08) | `tools/net11.0/any/`, 182 files, 14.3 MB nupkg, 39.7 MB extracted | `Microsoft.NETCore.App` and `Microsoft.AspNetCore.App` 11.0.1 |
| `10.0.403` (verified, used by the spike) | `dotnet/dotnet` [`5a2162be`][w-rev10] (published 2026-10-25) | `tools/net10.0/any/`, 182 files, 14.2 MB nupkg, 39.4 MB extracted | `Microsoft.NETCore.App` and `Microsoft.AspNetCore.App` 10.0.14 |
| `11.0.100` (verified, used by the spike) | `dotnet/dotnet` [`297acf93`][w-rev11] | `tools/net11.0/any/`, 182 files, 14.3 MB nupkg, 39.7 MB extracted | `Microsoft.NETCore.App` and `Microsoft.AspNetCore.App` 11.0.0 |

Sections 6 and 7 were verified against the 10.0.403 and 11.0.100 sources. The watcher source
(`src/sdk/src/Dotnet.Watch`) of 11.0.101 is identical to 11.0.100's, and 10.0.405's differs from 10.0.403's only by
the fix for CVE-2026-114155 ([dotnet/sdk#57040][sdk-57040]; watcher 10.0.400-10.0.403 affected, fixed in 10.0.404):
the temporary solution of a multi-project build lives in a private `dotnet-watch-<random>` folder and stays open
read-only while it builds, as in 11.0.100. The other assemblies of the newer payloads are servicing builds with the
same file layout and `configProperties`. All four are `DotnetTool` packages on the approved `dotnet-public` feed; do
not add nuget.org as a repository package source. The runtime requirements
above are upstream's; Aspire lowers them to `<major>.0.0` with its own runtimeconfig (D39, U19). The
installed command is `Microsoft.DotNet.HotReload.Watch.Aspire`; direct invocation is
`dotnet exec <full-tool-dll-path> ...` with the adjacent payload. A watcher loads MSBuild from the SDK
passed with `--sdk`, so it works only with SDKs of its major. Each SDK installs the runtime patch its
MSBuild needs and the watcher runs on the newest installed patch of its major, so later SDK patches of the
same major are expected to work; other feature bands are unverified. Tool runtime, selected MSBuild SDK,
and application target framework are three separate compatibility checks. `PackageReference` fails with
[NU1212][nu1212], and [`PackageDownload`][package-download] neither flows transitively nor becomes a
packed dependency.

### 7.2 Commands

All commands accept `--verbose` or `--quiet`, not both.

| Command | Required options | Other surface |
|---|---|---|
| `server` | `--sdk <sdk-directory>`, `--server <resource-pipe>` | Repeatable `--resource <path>`; optional `--status-pipe` and `--control-pipe`. No build-configuration, property, target-framework, RID, or `--no-build` options. |
| `resource` | `--server <resource-pipe>`, `--entrypoint <path>` | `--environment`/`-e NAME=VALUE`, `--no-launch-profile`, `--launch-profile`/`-lp`, application arguments. Aspire does not use it (D10). |
| `host` | `--sdk <sdk-directory>`, `--entrypoint <path>` | Launch-profile options and application arguments. No status or control pipe. |

`--sdk` is the SDK directory (for example `C:\Program Files\dotnet\sdk\10.0.403`), not the installation root
or a version; resolve it in each project's own `global.json` scope. See the
[pinned command definitions][watch-commands].

### 7.3 Builds, pipes, lifecycle, and environment

- `server` and `host` perform the initial restore and build, then incremental work. Several roots build
  through a temporary `.slnx`; file-based apps build separately. Roots are fixed when the server starts.
- Builds are separate `dotnet build` processes; the watcher's project graph and its design-time builds, which hot
  reload compiles from, run in its own process. On SDK 11, `dotnet build` and `dotnet run` default
  `--configuration` from a `Configuration` environment variable, which makes it a global property
  ([dotnet/sdk `f03b697e21`][sdk-f03b697e21]); SDK 10 keeps it an environment value, as in-process evaluation does
  on both. W8's evaluation in the ordinary context follows each SDK's CLI, and the watcher's environment carries no
  `Configuration` (D25). The temporary `.slnx` lists only the root project files ([source][w-slnx]) and makes
  `Configuration` and `Platform=AnyCPU` global properties of them, while their references keep their own
  configuration and platform (verified with SDK 10.0.403 and 11.0.100).
- The `--server` resource pipe is created after the initial build; one connection carries one launch
  request (version byte `1`, 7-bit-length-prefixed UTF-8 JSON with `EntryPoint`, `ApplicationArguments`,
  `EnvironmentVariables`, `LaunchProfileName`), then an ACK byte, then output records (type `1` stdout or `2`
  stderr, length-prefixed text). The ACK precedes the launch and says nothing about application health.
  Disconnecting terminates that application. See the [resource protocol][watch-resource].
- The caller owns `--status-pipe` (one JSON event per line: `building`, `build_complete`,
  `hot_reload_applied`, `restarting`, `process_started`, `process_exited`) and `--control-pipe` (one JSON
  command per line; only `{"type":"rebuild","projects":[...]}`, which restarts running projects without
  building). Events name project paths only. See [status and control][watch-status].
- Services start as `dotnet run --no-build` in the entry point's directory, without `--project` or `--file`
  (U2). Watcher-internal variables (`DOTNET_WATCH`, startup hook, modifiable assemblies, agent pipe name)
  are passed with `-e`; request
  variables reach the app through the hot reload agent's managed `Environment.SetEnvironmentVariable`, only
  when the runtime reports hot reload capabilities (U1). The app inherits the watcher's own environment,
  including MSBuild locator variables (U3).
- `host`, like the SDK's own `dotnet watch` with hot reload (which `main`'s legacy path uses, DQ-8), creates
  the watcher's Aspire execution service when the root project has the `Aspire` capability and passes
  `DEBUG_SESSION_PORT`, `DEBUG_SESSION_TOKEN`, and `DEBUG_SESSION_SERVER_CERTIFICATE` to the AppHost through
  the agent (U1) ([factory selection][w-host-factory]). The service launches only projects in the root's
  `ProjectReference` graph; other run-session requests fail with HTTP 500. Hot reload of AppHost method
  bodies does not rerun model construction; rude edits restart the AppHost process.
- Build failures leave the watcher waiting for edits rather than exiting. Do not infer startup failure,
  health, or topology changes from the watcher process alone.

## 8. Lessons learned from the spike

**Process and scope**

- A ~40k-line change could not be reviewed as a unit: successive review passes kept finding real defects,
  and several fixes introduced new ones (the environment-cache fix aliased caches; the job-object fix lost
  exit codes; `KillOnParentExit` did not contain the process tree). Land in layers with default-off
  switches (D18).
- The upstream contract is thinner than its documentation suggests (`rebuild` does not build; status
  `error` is never populated; request environment is managed-only). Pin it with real-watcher contract tests
  (W9) before building on it, and re-run them for every pin change.
- Console-output parsing was abandoned as fragile (D11); the cost is the accepted losses of U4.
- Owner requirements changed the failure model mid-spike: once watching is on by default, implicit
  incompatibilities must degrade with a notice, and only explicit requirements may fail (D13).
- An owner request can collide with an earlier design choice: compile errors in `aspire run` cannot come from
  protocol-only observation (D11). The spike documented the gap instead of resolving it; such conflicts
  belong in the design decisions (DQ-11, resolved by D35).

**Platform behavior**

- One `FileSystemWatcher` per directory and ancestor exhausted Linux inotify instances (190 for a
  three-service app against a common limit of 128) and crashed the AppHost; polling a finite evaluated input
  set replaced it (W13).
- macOS limits Unix socket paths to 104 bytes. Redirecting `TMPDIR` under `/var/folders/...` broke the
  watcher's hot reload pipe; short private roots plus a path-length check fixed it (W9).
- A Windows job object that contained the supervising host killed it before it returned its exit code;
  contain only the child tree (W5). `PR_SET_PDEATHSIG` kills only the direct child; a guardian that owns the
  process group is needed for tree cleanup.
- Path identity must be normalized consistently (symlinks, casing), or notices and restarts miss aliased
  resources.

**Concurrency and state**

- Races found in review: status pipe versus DCP log ordering; `build_complete` arriving before
  `process_started` while a restart held a lock (deadlock); launch-gate generation ordering. One serialized
  operation queue per group is the recommended structure (W10, W12).
- A state hook must not swallow Aspire's own states (`FailedToStart`, `Waiting`), and planned
  coordinator stops must not appear as failures (W3, W10; D27 and D50 make core own that precedence).
- Transient evaluation errors (a half-typed project file saved by autosave) must not fence a group; one
  unevaluable project must not disable unrelated watching; an excluded project's build failure must not
  fail independent groups (W11, W13).
- EF operations need a build-output barrier that follows the watcher's current build, not only its first
  successful one, and that fails while that build has failed or while hot reload changes are missing from the
  output; relaunches must skip dependencies that already completed (for example migrations) (W12, W14).
- Run directories must be deleted only after contained cleanup is acknowledged (W12).

**AppHost watching**

- Hot reload cannot update the model, so complete generation replacement is the v1 mechanism (D14). The
  CLI must authenticate the real AppHost before accepting its backchannel and watch the real child process,
  because the `host` wrapper outlives it.
- A watcher matches one SDK major: the repository's SDK 11 AppHost could not use the .NET 10 watcher until
  the 11.0.100 payload shipped, and mixed-SDK applications need both.
- The `host` command leaks its MSBuild environment into the AppHost and its builds (U3).
- A watcher that runs the AppHost poses as a capability-less IDE session (`DEBUG_SESSION_*`), and the AppHost
  then routes its IDE-launchable project resources to that watcher, which can launch only projects in the
  AppHost's `ProjectReference` graph. `main`'s legacy path relies on this for `AddProject<T>`, and services
  the AppHost does not reference, such as template `AddDotnetProject` services, fail there
  ([#20997][aspire-20997]); the spike had to fence it to keep launch ownership (U13, DQ-8).

**Engineering**

- Watch tests located payloads through build-machine paths and had to leave Helix; end-to-end scenarios had
  to be split across classes to fit the 30-minute CI budget; container-created files blocked diagnostics
  collection. Plan for these in W7, W9, and W25.
- Repository rules found late: temporary storage only through `ITemporaryStorage` (RS0030), non-security
  hashes with `XxHash3`, and temporary sockets under private short directories.
- Measurements from the spike (Linux, 2 cores): first hot reload about 4 s, later edits under 1 s;
  project-file refresh 15-29 s; AppHost change detected after about 45 s and replaced 60-70 s later; watch
  groups ready 23-30 s after preflight. None were compared with plain runs (W22).

## 9. Compatibility gates and roadmap boundaries

Start with verified watch contexts and explicit, actionable exclusions. Preserve broad support where
semantics are established; do not silently fall back after handoff.

| Gate | Required verification | Work items |
|---|---|---|
| Build and launch fidelity | The watcher gets nothing that a project can override (D25): `WithBuildEnvironment` resources, and with them RIDs, run unwatched in v1, and preflight rejects graphs that don't end with D25's values (`Configuration=Debug`, `Platform=AnyCPU` for the temporary `.slnx`, and the file-based prerequisites). A configuration that a project changes only temporarily during evaluation, and other solution properties of the temporary `.slnx`, are not detected in v1 (D25, DQ-3); W24 documents both. Evaluation runs no target: targets that add references or change their build context are detected in project files only, and projects that a target builds through the `MSBuild` task or `Exec`, and references that a NuGet package's target adds through an item name with an expression, are not detected (W8, D16); W24 documents them. Non-Debug configurations are not watched in v1 (D26). | W8, W11, W12 |
| Entry point, arguments, profiles | `--project`/`--file`, the `--` boundary, working directory, and the three-state launch profile across the real wire contract. | W5, W9, W12 |
| Per-instance control and completion | Replicas and duplicate paths without per-replica attribution; `WaitForCompletion` targets, and `WithTesting` resources under `aspire test`, excluded; proxy completion never presented as application completion. | W10, W12 |
| Environment fidelity and secrecy | Agent delivery as D24 describes; no secret values on command lines; differences from non-watch runs documented. | W5, W12, W23, W24 |
| Pipes, startup, cleanup | Current-user pipes on every OS; timeouts; disconnects; restarts; cleanup acknowledgements (U16); no orphan processes. | W9, W12, W21 |
| Test and CI hosts | `Aspire.Hosting.Testing` and `aspire test` default to no resource watching; CI runs of `aspire run` and `aspire start` watch unless they opt out or pass `--no-watch` (D21, D22, D30). | W11, W16, W26 |
| Interplay with other features | VS Code resource debugging ([#18602][aspire-18602]) needs the real application PID (U4); stable ports ([#21013][aspire-21013]) across generation replacement; `aspire stop` and `--detach` during replacement. | W14, W19, W21 |
| C# AppHost composition | Run-hook recursion, and backchannel authentication and reconnection for each generation. Rebuilds succeed while the previous generation runs, on Windows too, because each generation runs from its own copy (D42, D44) and rebuilds skip projects whose output the AppHost's build does not use, such as running `AddProject` services (D45); copies are removed after their generation exits. AppHosts that the direct launch cannot start, or that lack a copy-safe launch, are not AppHost-watched (D43), nor are AppHosts whose compiled build graph overlaps running services (D49). Replacement waits for confirmed resource cleanup (D47). The AppHost does not run under `host` (D29), so U3 and U13 apply to it only if DQ-7 option C is adopted later. | W18, W19 |
| Tool upgrades | Re-run contract tests and re-verify runtime, protocol, and build semantics before changing a pin. | W9, W25, W27 |

**Roadmap boundaries (not in this slice)**

- **Blazor gateway and other custom launch tools** stay unwatched until the watcher can hot reload clients
  of a host that it did not launch (U20).
- **Azure Functions** stays unwatched. `AddDotnetAzureFunction` (`AzureFunctionsResource : DotnetProjectResource`)
  provides non-watch execution, coordinated initial builds, and capability-negotiated IDE debugging, and still
  starts Core Tools (`func host start`), which launches the isolated worker. The obsolete `AddAzureFunctionsProject`
  (`AzureFunctionsProjectResource : ProjectResource`) keeps its legacy path. Launching is not what blocks watching
  Functions: `dotnet run` starts .NET Functions projects through the Functions SDK's run command
  (`func host start`), but the watcher crashes on net10.0 Functions projects ([dotnet/sdk#54764][sdk-54764]).
  Watching also needs its own Functions-host and isolated-worker design; it must not replace that launch chain
  with ordinary .NET worker execution. Launch-contract and capability-precedence tests run on every supported OS
  without Core Tools or containers; the Linux `Hosting.Azure` lane also provisions Core Tools 4.17.0 for the real
  process, HTTP, and queue scenario and runs the SDK-image coverage.
- **Persistent lifetimes, `WaitForCompletion` targets, and `WithTesting` resources under `aspire test`**
  stay unwatched until upstream reports complete process exits (U4) and Aspire defines adoption semantics.
- **Watch under a debugger** stays IDE-owned (D8).
- **Non-Debug configurations** stay unwatched (D26) until watched and ordinary builds can no longer reuse
  each other's optimization setting: separate output folders (DQ-14 option N1), or an up-to-date check that
  covers `Optimize` (DQ-14 option N3, or U18 upstream).
- **Cheaper AppHost edits.** Beyond complete replacement (D14), options are restarting only the AppHost
  while adopting running resources (needs the persistent-execution vision item) or rerunning model
  construction in a fresh builder and applying a model diff (needs the events/callbacks redesign).
- **AppHost-edit watching on by default** (DQ-6 option C) can follow the D29 measurement as a flip of
  `defaultWatchEnabled`'s built-in default; an explicit `false` then opts out (D31).
- **Annotation-based resource flavoring** ([#8984][resource-flavoring]) remains compatible; it is not a
  prerequisite.
- **Events/callbacks redesign** remains deferred. Watch must document any callback ordering or repetition it
  introduces (for example, relaunches that skip satisfied waits).

## Appendix A. Delivered foundation

The original sessions 1-5c are on `main`. Their headings keep the original numbers for continuity; the
bullets record the contracts that watch sessions must preserve.

### F1 - .NET package and executable-based project resource (former Session 1)

[#18442](https://github.com/microsoft/aspire/pull/18442), with follow-ups
[#18981](https://github.com/microsoft/aspire/pull/18981) and
[#19026](https://github.com/microsoft/aspire/pull/19026).

- `DotnetProjectResource` implements `IResourceWithServiceDiscovery`, `IContainerFilesDestinationResource`,
  and `IDotnetProgramResource`, and carries `ProjectLaunchDefaultsAnnotation`. `AddDotnetProject` accepts a
  project file, a directory containing one `.csproj`, or a `.cs` file (file apps need .NET 10+), and
  validates the input on the resource-start path.
- Polyglot `addDotnetProject` takes a plain-data `DotnetProjectOptions` DTO (`launchProfileName`,
  `excludeLaunchProfile`, `excludeKestrelEndpoints`).
- The default tool invocation uses `WithLaunchToolArgs`, separate from program arguments; watch rewrites
  the launch tool, never the program arguments.
- Both Blazor gateway variants launch through the official `Microsoft.AspNetCore.Components.Gateway.Cli`
  tool; this custom launch is why the gateway is not watched.

Evidence: [package implementation][dotnet-source], `DotnetProjectOptionsTests`,
`AddDotnetProjectBlazorGatewayTests`, Blazor polyglot fixtures.

### F1b - Playground (former Session 1b)

[#18654](https://github.com/microsoft/aspire/pull/18654). [`playground/DotnetProject`][playground] has C# and
TypeScript AppHosts, two services referencing a shared library, and a file-based worker. Playgrounds now use
`AddDotnetProject` broadly ([#22343](https://github.com/microsoft/aspire/pull/22343)). The spike added a
separate `playground/DotnetProjectWatch` (W24 decides which to keep).

### F2 - Non-watch debugging and launch parity (former Session 2)

[#18729](https://github.com/microsoft/aspire/pull/18729),
[#19552](https://github.com/microsoft/aspire/pull/19552),
[#19678](https://github.com/microsoft/aspire/pull/19678),
[#21624](https://github.com/microsoft/aspire/pull/21624), and
[#22081](https://github.com/microsoft/aspire/pull/22081).

- The [executable launch recipes][launch-recipes] and DCP launch policy produce an immutable launch plan
  shared by legacy and executable resources.
- Coordinated V2 builds negotiate `project-with-external-build.v1`. The coordinator also runs when the
  launcher's capability list excludes `project` (those resources run as DCP processes). Project-capable IDEs
  without the external-build capability get build-only coordination with the legacy `project` payload and
  no build suppression, so a clean Visual Studio F5 works.
- Separate file-based apps are not mutually serialized in build-only IDE sessions; chain affected file apps
  with `WaitForStart(..., WaitBehavior.StopOnResourceUnavailable)`.
- The VS Code debugger understands externally built projects and file apps; VS Code can also attach to
  running .NET resources ([#18602][aspire-18602]).

### F3 - Core run configuration state (former Session 3)

[#18863](https://github.com/microsoft/aspire/pull/18863). `RunConfiguration` is an immutable `[AspireDto]`
with `bool WatchEnabled`, read from `AppHost:Run:WatchEnabled` on both Run-mode construction paths;
non-boolean values yield `false`; publish contexts report defaults. Experimental under `ASPIREWATCH001`.
On `main` nothing consumes it yet. W4 renames it (D32) and changes how invalid values are handled (D54).

### F4 - Watcher acquisition (former Session 4)

Not delivered. Superseded by D6, DQ-1, and W6.

### F5 - Coordinated initial builds and output-bound launches (former Session 5)

[#19678](https://github.com/microsoft/aspire/pull/19678), with unified restore in
[#20294](https://github.com/microsoft/aspire/pull/20294).

- `DotnetProjectBuildCoordinator` materializes the active model's build plan in the `BeforeStart`
  pipeline's final action; removed or replaced resources are not built. Projects are grouped by physical
  `global.json` identity and build configuration; explicit `WithBuildEnvironment` callbacks select direct
  builds.
- Traversal projects are content-addressed, leased artifacts under `Aspire:Store:Path/.aspire/build`. Each
  group restores once and builds in parallel; `Aspire:Dotnet:RestoreProjectsIndividually=true` opts into
  per-root restore.
- Services wait for the whole successful build chain; failure handling waits for a settled exit code.
- After coordinated builds, `.csproj` resources query `ComputeRunArguments` (`RunCommand`, `RunArguments`,
  `RunWorkingDirectory`) and launch that output directly; file apps use `dotnet run --file <path>
  --no-build`. Rebuild builds and restarts through the project rebuilder. D57 moves `.csproj` launches to
  `dotnet run --no-build` when U21 ships (W27); the query then stays only for
  `TargetPath` and `UseAppHost`.
- `WithBuildEnvironment` supplies build-only variables and global properties for `.csproj` resources through
  protected response files. It is **not** a secret transport. An AppHost `--artifacts-path` is forwarded to
  project resource launches ([#21579][aspire-21579]).

Evidence: [coordinator][build-coordinator], `DotnetProjectBuildCoordinatorTests`,
`DotnetProjectBuildEnvironmentTests`, `DotnetProjectRunPropertiesResolverTests`, [README][dotnet-readme].

### F5b - .NET program publishing and consumer parity (former Session 5b)

[#19997](https://github.com/microsoft/aspire/pull/19997). Core separates `IDotnetProgramResource` identity
from the `WithDotnetProgramPublishing` capability; V2 projects publish through the shared SDK image
pipeline and are recognized by the compute integrations ([publishing source][publishing-source]). EF Core
APIs wait for build output through `DotnetProgramBuildCompletionAnnotation` (under watch it follows the
watcher's current build and fails while hot reload changes are missing from the output, D7). **EF does
not receive Aspire-specific build values as MSBuild global properties**; it warns once per operation. Keep
that limitation explicit.

### F5c - Default adoption and API graduation (former Session 5c)

[#20490](https://github.com/microsoft/aspire/pull/20490),
[#20582](https://github.com/microsoft/aspire/pull/20582),
[#20825](https://github.com/microsoft/aspire/pull/20825),
[#20867](https://github.com/microsoft/aspire/pull/20867),
[#21360][aspire-21360], and [#21703][aspire-21703]. `AddCSharpApp` and `Aspire.AppHost.Sdk` (`ASPIRE012`) are
obsolete; templates use `Microsoft.NET.Sdk` with explicit `Aspire.Hosting.AppHost` and
`Aspire.Hosting.Dotnet` references and path-based services. `AddProject` is deprecated; SDK-style F# and VB
projects are supported. The package is stable and follows normal versioning from Aspire 17.0.

## References

| Subject | Reference |
|---|---|
| Watch spike, discussion, owner requirements, requester answers | [#21821][spike], [owner review][spike-review], [requester answers][spike-answers] |
| Alternative watch spike (package-owned run-time acquisition, explicit `--watch`) | [#21869][alt-spike] |
| Overall vision | [Project Resource V2 goals][vision] |
| Watch tracking item | [#15710](https://github.com/microsoft/aspire/issues/15710) |
| Original prototype (historical) | [karolz-ms/aspire-watch](https://github.com/karolz-ms/aspire-watch) |
| Upstream sources (pinned) | [10.0.405][w-rev10-405], [11.0.101][w-rev11-101]; verified: [10.0.403][w-rev10], [11.0.100][w-rev11]; [commands][watch-commands], [resource protocol][watch-resource], [status and control][watch-status] |
| User-facing docs to update | [Hot Reload and watch][hot-reload-docs], [ASPIREWATCH001][aspirewatch001] |
| Current package behavior | [Aspire.Hosting.Dotnet README][dotnet-readme] |
| Resource flavoring proposal | [#8984][resource-flavoring] |

[spike]: https://github.com/microsoft/aspire/pull/21821
[alt-spike]: https://github.com/microsoft/aspire/pull/21869
[spike-review]: https://github.com/microsoft/aspire/pull/21821#issuecomment-6719056114
[spike-answers]: https://github.com/microsoft/aspire/pull/21821#issuecomment-7171120952
[vision]: https://github.com/microsoft/aspire/issues/16386#issuecomment-4300443345
[resource-flavoring]: https://github.com/microsoft/aspire/issues/8984
[aspire-11632]: https://github.com/microsoft/aspire/issues/11632
[aspire-11633]: https://github.com/microsoft/aspire/pull/11633
[aspire-13207]: https://github.com/microsoft/aspire/issues/13207
[aspire-13290-review]: https://github.com/microsoft/aspire/pull/13290#discussion_r2586034295
[aspire-13929]: https://github.com/microsoft/aspire/issues/13929
[aspire-14116]: https://github.com/microsoft/aspire/issues/14116
[aspire-15503]: https://github.com/microsoft/aspire/pull/15503
[aspire-17335]: https://github.com/microsoft/aspire/pull/17335
[aspire-18602]: https://github.com/microsoft/aspire/pull/18602
[aspire-18860]: https://github.com/microsoft/aspire/issues/18860
[aspire-19432]: https://github.com/microsoft/aspire/pull/19432
[aspire-19999]: https://github.com/microsoft/aspire/pull/19999
[aspire-20198]: https://github.com/microsoft/aspire/pull/20198
[aspire-20997]: https://github.com/microsoft/aspire/issues/20997
[aspire-20614]: https://github.com/microsoft/aspire/pull/20614
[aspire-21013]: https://github.com/microsoft/aspire/pull/21013
[aspire-21145]: https://github.com/microsoft/aspire/pull/21145
[aspire-21360]: https://github.com/microsoft/aspire/pull/21360
[aspire-21504]: https://github.com/microsoft/aspire/pull/21504
[aspire-21527]: https://github.com/microsoft/aspire/pull/21527
[aspire-21579]: https://github.com/microsoft/aspire/pull/21579
[aspire-21611]: https://github.com/microsoft/aspire/pull/21611
[aspire-21703]: https://github.com/microsoft/aspire/pull/21703
[aspire-22070]: https://github.com/microsoft/aspire/pull/22070
[aspire-22291]: https://github.com/microsoft/aspire/pull/22291
[aspire-22460]: https://github.com/microsoft/aspire/pull/22460
[aspire-22607]: https://github.com/microsoft/aspire/pull/22607
[aspire-22627]: https://github.com/microsoft/aspire/issues/22627
[aspire-22684]: https://github.com/microsoft/aspire/pull/22684
[aspire-22727]: https://github.com/microsoft/aspire/pull/22727
[aspire-22821]: https://github.com/microsoft/aspire/pull/22821
[aspire-22852]: https://github.com/microsoft/aspire/pull/22852
[aspire-23174]: https://github.com/microsoft/aspire/pull/23174
[aspire-23174-u6]: https://github.com/microsoft/aspire/pull/23174#issuecomment-7640442896
[hot-reload-docs]: https://aspire.dev/app-host/hot-reload-and-watch/
[aspirewatch001]: https://aspire.dev/diagnostics/aspirewatch001/
[aspire-support]: https://aspire.dev/support/
[bundle-spec]: ../specs/bundle.md
[sdk-50156]: https://github.com/dotnet/sdk/issues/50156
[sdk-51311]: https://github.com/dotnet/sdk/issues/51311
[sdk-52018]: https://github.com/dotnet/sdk/issues/52018
[sdk-53058]: https://github.com/dotnet/sdk/issues/53058
[sdk-53192]: https://github.com/dotnet/sdk/pull/53192
[sdk-53697]: https://github.com/dotnet/sdk/issues/53697
[sdk-54309]: https://github.com/dotnet/sdk/issues/54309
[sdk-54536]: https://github.com/dotnet/sdk/pull/54536
[sdk-54536-aspire]: https://github.com/dotnet/sdk/pull/54536#issuecomment-7711889179
[sdk-54764]: https://github.com/dotnet/sdk/issues/54764
[sdk-56167]: https://github.com/dotnet/sdk/issues/56167
[sdk-56198]: https://github.com/dotnet/sdk/pull/56198
[sdk-56332]: https://github.com/dotnet/sdk/pull/56332
[sdk-56918]: https://github.com/dotnet/sdk/issues/56918
[sdk-56939]: https://github.com/dotnet/sdk/pull/56939
[sdk-56966]: https://github.com/dotnet/sdk/issues/56966
[sdk-56966-aspire]: https://github.com/dotnet/sdk/issues/56966#issuecomment-7711802307
[sdk-57001]: https://github.com/dotnet/sdk/issues/57001
[sdk-57040]: https://github.com/dotnet/sdk/issues/57040
[sdk-57091]: https://github.com/dotnet/sdk/issues/57091
[sdk-57123]: https://github.com/dotnet/sdk/issues/57123
[sdk-57128]: https://github.com/dotnet/sdk/pull/57128
[sdk-57228]: https://github.com/dotnet/sdk/pull/57228
[sdk-57358]: https://github.com/dotnet/sdk/issues/57358
[sdk-57360]: https://github.com/dotnet/sdk/issues/57360
[sdk-57362]: https://github.com/dotnet/sdk/pull/57362
[sdk-57512]: https://github.com/dotnet/sdk/issues/57512
[sdk-57520]: https://github.com/dotnet/sdk/issues/57520
[sdk-57520-aspire]: https://github.com/dotnet/sdk/issues/57520#issuecomment-7711804502
[sdk-57522]: https://github.com/dotnet/sdk/pull/57522
[sdk-57522-aspire]: https://github.com/dotnet/sdk/pull/57522#issuecomment-7711891045
[sdk-57534]: https://github.com/dotnet/sdk/pull/57534
[sdk-57535]: https://github.com/dotnet/sdk/issues/57535
[sdk-57535-aspire]: https://github.com/dotnet/sdk/issues/57535#issuecomment-7711806388
[sdk-57560]: https://github.com/dotnet/sdk/issues/57560
[sdk-57561]: https://github.com/dotnet/sdk/issues/57561
[sdk-57562]: https://github.com/dotnet/sdk/issues/57562
[sdk-57563]: https://github.com/dotnet/sdk/issues/57563
[sdk-57564]: https://github.com/dotnet/sdk/issues/57564
[sdk-57565]: https://github.com/dotnet/sdk/issues/57565
[sdk-57566]: https://github.com/dotnet/sdk/issues/57566
[sdk-57567]: https://github.com/dotnet/sdk/issues/57567
[sdk-57568]: https://github.com/dotnet/sdk/issues/57568
[sdk-57569]: https://github.com/dotnet/sdk/issues/57569
[sdk-57570]: https://github.com/dotnet/sdk/issues/57570
[sdk-57571]: https://github.com/dotnet/sdk/issues/57571
[sdk-57572]: https://github.com/dotnet/sdk/issues/57572
[sdk-57573]: https://github.com/dotnet/sdk/issues/57573
[sdk-f03b697e21]: https://github.com/dotnet/sdk/commit/f03b697e21d1513e1889abc347d2087d94565048
[w-rev10]: https://github.com/dotnet/dotnet/tree/5a2162bea6845eabc1fc721624a43568c65db3b1/src/sdk/src/Dotnet.Watch
[w-rev11]: https://github.com/dotnet/dotnet/tree/297acf930fb0f5c07fd4e51d78e521b4ad2e5d1f/src/sdk/src/Dotnet.Watch
[w-rev10-405]: https://github.com/dotnet/dotnet/tree/13555f31c663b9fca05fc48a172e8be68c334d5c/src/sdk/src/Dotnet.Watch
[w-rev11-101]: https://github.com/dotnet/dotnet/tree/d203efbcc95e6e682202de9bfe890a1bfd20a3f9/src/sdk/src/Dotnet.Watch
[watch-commands]: https://github.com/dotnet/dotnet/tree/297acf930fb0f5c07fd4e51d78e521b4ad2e5d1f/src/sdk/src/Dotnet.Watch/Watch.Aspire/Commands
[watch-resource]: https://github.com/dotnet/dotnet/tree/297acf930fb0f5c07fd4e51d78e521b4ad2e5d1f/src/sdk/src/Dotnet.Watch/Watch.Aspire/Resource
[watch-status]: https://github.com/dotnet/dotnet/tree/297acf930fb0f5c07fd4e51d78e521b4ad2e5d1f/src/sdk/src/Dotnet.Watch/Watch.Aspire/Server
[w-client]: https://github.com/dotnet/dotnet/blob/297acf930fb0f5c07fd4e51d78e521b4ad2e5d1f/src/sdk/src/Dotnet.Watch/HotReloadClient/DefaultHotReloadClient.cs#L84-L103
[w-agent]: https://github.com/dotnet/dotnet/blob/297acf930fb0f5c07fd4e51d78e521b4ad2e5d1f/src/sdk/src/Dotnet.Watch/HotReloadAgent.Host/Listener.cs#L121-L141
[w-plf-options]: https://github.com/dotnet/dotnet/blob/297acf930fb0f5c07fd4e51d78e521b4ad2e5d1f/src/sdk/src/Dotnet.Watch/Watch.Aspire/Server/ProcessLauncherFactory.cs#L299-L313
[w-plf-args]: https://github.com/dotnet/dotnet/blob/297acf930fb0f5c07fd4e51d78e521b4ad2e5d1f/src/sdk/src/Dotnet.Watch/Watch.Aspire/Server/ProcessLauncherFactory.cs#L316-L348
[w-host-args]: https://github.com/dotnet/dotnet/blob/297acf930fb0f5c07fd4e51d78e521b4ad2e5d1f/src/sdk/src/Dotnet.Watch/Watch.Aspire/Host/AspireHostLauncher.cs#L46-L52
[w-plf-exit]: https://github.com/dotnet/dotnet/blob/297acf930fb0f5c07fd4e51d78e521b4ad2e5d1f/src/sdk/src/Dotnet.Watch/Watch.Aspire/Server/ProcessLauncherFactory.cs#L241-L256
[w-program]: https://github.com/dotnet/dotnet/blob/297acf930fb0f5c07fd4e51d78e521b4ad2e5d1f/src/sdk/src/Dotnet.Watch/Watch.Aspire/Program.cs#L11-L17
[w-status-event]: https://github.com/dotnet/dotnet/blob/297acf930fb0f5c07fd4e51d78e521b4ad2e5d1f/src/sdk/src/Dotnet.Watch/Watch.Aspire/Server/WatchStatusEvent.cs
[w-status]: https://github.com/dotnet/dotnet/blob/297acf930fb0f5c07fd4e51d78e521b4ad2e5d1f/src/sdk/src/Dotnet.Watch/Watch.Aspire/Server/StatusReportingLoggerFactory.cs#L32-L84
[w-control]: https://github.com/dotnet/dotnet/blob/297acf930fb0f5c07fd4e51d78e521b4ad2e5d1f/src/sdk/src/Dotnet.Watch/Watch.Aspire/Server/WatchControlReader.cs#L97-L111
[w-reeval]: https://github.com/dotnet/dotnet/blob/297acf930fb0f5c07fd4e51d78e521b4ad2e5d1f/src/sdk/src/Dotnet.Watch/Watch/HotReload/HotReloadDotNetWatcher.cs#L377-L426
[w-slnx]: https://github.com/dotnet/dotnet/blob/297acf930fb0f5c07fd4e51d78e521b4ad2e5d1f/src/sdk/src/Dotnet.Watch/Watch/HotReload/HotReloadDotNetWatcher.cs#L1126-L1171
[w-host-factory]: https://github.com/dotnet/dotnet/blob/297acf930fb0f5c07fd4e51d78e521b4ad2e5d1f/src/sdk/src/Dotnet.Watch/Watch/HotReload/HotReloadDotNetWatcher.cs#L149-L181
[w-build-args]: https://github.com/dotnet/dotnet/blob/297acf930fb0f5c07fd4e51d78e521b4ad2e5d1f/src/sdk/src/Dotnet.Watch/Watch.Aspire/Server/AspireWatcherLauncher.cs#L22-L37
[sdk-runtime-pin]: https://github.com/dotnet/dotnet/blob/5a2162bea6845eabc1fc721624a43568c65db3b1/src/sdk/Directory.Build.targets#L56-L79
[host-missing-resources]: https://github.com/dotnet/runtime/blob/4c3c15ce09e962942f29778d5b36f55beb3b9f98/src/native/corehost/hostpolicy/deps_resolver.cpp#L366-L382
[nu1212]: https://learn.microsoft.com/en-us/nuget/reference/errors-and-warnings/nu1212
[global-json-matching]: https://learn.microsoft.com/en-us/dotnet/core/tools/global-json#matching-rules
[sdk-selection]: https://learn.microsoft.com/en-us/dotnet/core/versions/selection
[package-download]: https://learn.microsoft.com/en-us/nuget/consume-packages/packagedownload-functionality
[ancm-shadow-copy]: https://learn.microsoft.com/en-us/aspnet/core/host-and-deploy/iis/advanced#shadow-copy
[msbuild-15882]: https://github.com/dotnet/msbuild/issues/15882
[msbuild-projectreference]: https://learn.microsoft.com/en-us/visualstudio/msbuild/common-msbuild-project-items#projectreference
[msbuild-env-vars]: https://learn.microsoft.com/en-us/visualstudio/msbuild/how-to-use-environment-variables-in-a-build
[dotnet-source]: ../../src/Aspire.Hosting.Dotnet
[dotnet-readme]: ../../src/Aspire.Hosting.Dotnet/README.md
[cli-sdk-check]: ../../src/Aspire.Cli/DotNet/DotNetSdkInstaller.cs
[launch-recipes]: ../../src/Aspire.Hosting/ApplicationModel/ExecutableLaunchRecipe.cs
[build-coordinator]: ../../src/Aspire.Hosting.Dotnet/DotnetProjectBuildCoordinator.cs
[publishing-source]: ../../src/Aspire.Hosting/ApplicationModel/DotnetProgramPublishing.cs
[playground]: ../../playground/DotnetProject
