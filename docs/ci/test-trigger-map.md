# Test trigger map

A map of **repo path → CI targets that must run** when a matching file changes,
covering the .NET test projects and the validation/polyglot jobs in
[`tests.yml`](../../.github/workflows/tests.yml).

The machine-readable form lives at
[`eng/github-ci/test-trigger-map.yml`](../../eng/github-ci/test-trigger-map.yml). The tool that consumes it and
the rollout plan are in
[`test-trigger-selector-design.md`](./test-trigger-selector-design.md).

To inspect the authoritative computed result for a local change set, run
`SelectTests` with `--explain` and either `--changed-files` or `--from`:

```bash
dotnet run --project tools/SelectTests -- --changed-files changed-files.txt --explain
```

The output is produced by the same selector used in CI and includes the selected
projects, jobs, causes, unattributed files, and fallback status. Do not infer a
target set by reading the YAML; use this command (or the CI artifact) instead.
`--skip-layer1` is useful for focused Layer 2 tests, but is not an authoritative
PR result because it omits the MSBuild dependency graph.
The output is the real computed selection; without `--enforce`, audit mode only
means that CI continues to run the full matrix while reporting what would have
been selected.

## Two layers

Selective CI is split by **who can know a dependency**:

- **Layer 1 — derived (zero maintenance).** `tools/SelectTests` builds an
  MSBuild `ProjectGraph` from `Aspire.slnx` at the PR head and computes the
  reverse `ProjectReference` closure in process. It reports the full affected
  set — **production and test** projects.

  The graph indexes evaluated project inputs (`Compile`, `Content`, `None`,
  `EmbeddedResource`, `AdditionalFiles`, registered `AvailableItemName` types,
  and imports) by resolved `FullPath`. Linked/shared files therefore map to
  every consuming project. Deleted files and rename old paths fall back to
  longest-prefix project directory containment.

- **Layer 2 — curated (this file).** Only what the project graph provably cannot
  see. The selector unions Layer 1's result with the rules here.

Projects not represented by `Aspire.slnx` are Layer-1 blind spots and therefore
Layer 2's responsibility. That includes template placeholders, `playground/**`,
and RID-specific packaging projects under `eng/**`.

## What stays curated here

Only five selector matchers exist; a section is its own key only when the
selector treats it differently. Everything that is "a path glob set → a target
set" lives in one section (`path_rules`); the groupings inside it are comments.

`groups` are reusable bundles, not a matcher. `affected_project_rules` is
separate because it keys off the affected-**project** set by name, not file
paths.

| Section | What it is |
|---------|------------|
| `prefilter` | `{ patterns_file, keep_routed }`. Changed files matched by a pattern in `patterns_file` are **dropped before both layers run** (reaching neither Layer 1 nor Layer 2), except those carved out by `keep_routed` (files the selector routes to a target — `.github/workflows/**`, `eng/pipelines/**`, and the patterns file itself → `Infrastructure.Tests`). `patterns_file` is `eng/github-ci/ci-skip-entirely-patterns.txt`, the same list the top-level CI skip gate uses, read at runtime so the two can't drift; its glob syntax is the check-changed-files action's (ported in `ChangedFileFilter`). Why this — not `ignore` — is what stops the `README.md` fan-out: see [test-trigger-selector-design.md](./test-trigger-selector-design.md) §Layer 2. |
| `conventions` | `<name>`-capture pattern → target template, emitted only if the derived test exists (existence guard). Additive. Covers a test's own folder and the Hosting/Components integration dirs as a backstop for non-MSBuild files the graph cannot attribute. |
| `ignore` | globs Layer 2 accounts for with **no** target, so they do not trip the run-all fallback. Link-compiled `src/Shared` / `tests/Shared` / `Components/Common` files are attributed by Layer 1; the curated entries cover only paths that still need an explicit exemption. See [test-trigger-selector-design.md](./test-trigger-selector-design.md) §Layer 2. |
| `path_rules` | a path glob set → a target set (`test:` / `job:` / a group / `ALL`). The single general path matcher: catch-all-to-`ALL`, convention misses, non-.NET job loose-file triggers, and loose-file reads all live here under comment headers |
| `affected_project_rules` | an affected **production/non-test** project, matched by project-name glob against Layer 1's affected set, → a target set. Every project under `tests/` is excluded because test projects are selected through the Layer 1 intersection or explicit test rules. Follows the graph's transitive closure |
| `derived_targets` | "if any of these tests is selected, also run these jobs/tests" — a *test-set* relationship, not a file edge |
| `groups` | named, reusable bundles of `test:`/`job:` targets that expand recursively |

The map stays small by keeping each dependency in the layer that can prove it:

- broad run-all paths are `path_rules` entries whose target is `ALL`;
- a test project's own folder is a convention;
- override/job/loose-file buckets are all `path_rules`, because they have no
  distinct selector behavior;
- linked-file, `Components/Common`, and `src/Shared` / `tests/Shared` `*.cs` edges
  are owned by Layer 1 at runtime (the attributed-paths set), so they need no
  curated entry;
- docs and other no-CI files are dropped up front by `prefilter`, reading the
  CI skip-gate patterns file.

`THIRD-PARTY-NOTICES.TXT` is prefiltered like README files: it is packaged as
license text, not compiled or read by tests. A Layer 2 `ignore` entry would not
be sufficient because Layer 1 sees it as a packed `None` item in every packable
project. Notice-only changes skip main CI; accompanying source and build changes
still select their normal validation.

## Target vocabulary

| Target | Maps to |
|--------|---------|
| `test:<Name>` | a .NET test project `tests/<Name>` (a `run-tests.yml` matrix entry) |
| `job:polyglot` | `tests.yml` → [`polyglot-validation.yml`](../../.github/workflows/polyglot-validation.yml) (py/go/java/rust/ts) |
| `job:typescript-sdk` | `tests.yml` → [`typescript-sdk-tests.yml`](../../.github/workflows/typescript-sdk-tests.yml) |
| `job:typescript-api-compat` | `tests.yml` → [`typescript-api-compat.yml`](../../.github/workflows/typescript-api-compat.yml) |
| `job:extension-unit` | `tests.yml` `extension_tests_win` + `extension_bootstrap_linux` |
| `job:extension-e2e` | `tests.yml` → [`extension-e2e-tests.yml`](../../.github/workflows/extension-e2e-tests.yml) |
| `job:winget-installer` | `tests.yml` `prepare_winget_installer_artifacts` |
| `job:homebrew-installer` | `tests.yml` `prepare_homebrew_installer_artifacts` |
| `job:nix-package` | `tests.yml` `nix_package` |
| `job:cli-starter-validation` | `tests.yml` `cli_starter_validation_{linux,windows,macos}_{x64,arm64}` → [`cli-starter-validation.yml`](../../.github/workflows/cli-starter-validation.yml) |
| `job:native-dashboard-validation` | `tests.yml` `native_dashboard_validation_{linux,windows,macos}_{x64,arm64}` → [`native-dashboard-validation.yml`](../../.github/workflows/native-dashboard-validation.yml) |
| `job:deployment-e2e` | [`deployment-tests.yml`](../../.github/workflows/deployment-tests.yml) — *schedule/dispatch-only today* |
| `DOTNET_TESTS` | every .NET test project in the PR `run-tests.yml` matrix, without non-.NET PR-gated jobs |
| `ALL` | every selector target; PR CI runs the full PR test matrix and all PR-gated jobs, while independently scheduled, dispatched, or outerloop targets remain advisory |
| `<GROUP_NAME>` | a named group (see `groups:`) expanding **recursively** to its `test:`/`job:` members |

Starter validation runs C#, TypeScript, and Go starters on all six native runner
platforms. The Go scenario waits for an HTTP response from the frontend before
stopping the first run and after restart. After restart it also checks the API
on every platform and Redis on Linux.
Containerless macOS/Windows runners use `--use-redis-cache false`; the default
Redis-enabled starter remains covered by Linux runners and Docker CLI E2E tests.
Diagnostics are archived for upload without traversing `node_modules`: `aspire stop`
can return while npm is still rolling back an interrupted install. Dependency
cleanup is best effort, and symbolic links are archived without being followed.
Script changes also select the behavioral tests in `Infrastructure.Tests`.
Changes to their hosting/code-generation packages select this lane through runtime consumer rules.
The stabilization smoke separately scaffolds and restores Go and Java starters
against the isolated local stable feed; it runs only when the stabilization gate
is enabled, not through the test selector.

Unconditional baseline builds are not selector targets. Gated reusable
workflows are routed to the target they implement or serve.

### Independent native hosting lane

[`native-hosting-validation.yml`](../../.github/workflows/native-hosting-validation.yml)
is a dedicated PR/push/manual workflow, not a `tests.yml` selector target. Its
path filters conservatively cover all `src/**` and `eng/**`, root build/restore
inputs, shared test inputs, and `tests/Aspire.Hosting.Native.Core.Tests/**`.
The TypeScript Polyglot AppHost manifest copied into the CLI fixture is also
explicitly routed to this lane.
This deliberately includes transitive build dependencies and runtime-only
generated SDK, CLI, Dashboard, and smoke fixtures without maintaining another
project dependency list. Its workflow is classified in `ignore`; the general
workflow rule still selects infrastructure validation for the workflow file.
The harness script is classified in `ignore` because the dedicated lane, not
the infrastructure test suite, executes it.

The lane runs the published Native AOT executable smoke and all six TypeScript
smoke entry points using fresh generated SDK output, real Docker/DCP workloads,
the repo-built CLI/Dashboard, and headless Chromium. Building `AotSmoke` through
a project reference is not a substitute for executing this lane. Its existing
cleanup assertions remain enabled. Evidence is uploaded even on failure.

Both Linux and Windows run a fresh, opted-in TypeScript AppHost through the
repo-built CLI and published server, including `aspire describe` over the
existing CLI backchannels and clean guest/server exit. Windows additionally
exercises authenticated named-pipe RPC and listener ownership.

Run the same harness locally with Node.js 24+, Docker, and Native AOT build
prerequisites:

```bash
bash eng/scripts/test-native-hosting.sh linux-x64
# On an Apple Silicon host:
bash eng/scripts/test-native-hosting.sh osx-arm64
```

The harness restores the repository, builds CLI/Dashboard in Debug using the
default framework, publishes server/smoke in Release for net11, and installs
isolated npm/browser dependencies under `artifacts/native-hosting/ci` without
editing repository manifests. It executes RPC, runtime, workloads, revisions,
CLI, and auxiliary protocol/command scenarios; workload/revision/CLI scenarios
require the actual browser Dashboard. Logs and AppHost proof JSON are retained.
After pushing changes, inspect this workflow's real run and uploaded evidence;
local script or routing-test success alone does not prove GitHub CI passed.

## Rule categories

Rules are **additive**: a changed file activates the union of targets from every
matching rule, plus the Layer 1 projects. A `path_rules` entry whose target is
`ALL` selects the whole matrix.

Group names in a rule's targets expand recursively to their members.

### Named groups (`groups`)

Reusable bundles of `test:` and/or `job:` targets, so a rule can map to a named
set instead of repeating it. Example:

```yaml
groups:
  CLI_BUNDLE: [test:Aspire.Cli.EndToEnd.Tests, job:cli-starter-validation, job:extension-e2e, job:winget-installer, job:homebrew-installer]
```

Group members may themselves be group names; expansion is recursive and
cycle-safe.

### Conventions (`conventions`)

A `<name>` capture (one path segment) → a target template, emitted only when the
derived test exists in the matrix (existence guard), and additive. This includes
a test project's own folder and the integration/component backstop:

```text
tests/<name>/**               -> test:<name>
src/Aspire.Hosting.<name>/**  -> test:Aspire.Hosting.<name>.Tests
src/Components/<name>/**      -> test:<name>.Tests
```

`tests/Shared/**`, `src/Aspire.Hosting.Azure.CosmosDB/**`, `Orleans`, and other
dirs with no same-named test produce nothing here. They fall through to
`path_rules` / Layer 1.

### Catch-all → `ALL`

Categorized `path_rules` entries whose target is `ALL`. Build infrastructure and
broadly shared code re-run everything; keep the entries grouped by the reason the
input affects the whole regular PR-CI test matrix. Examples:

```text
global.json, NuGet.config
Directory.Build.*, Directory.Solution.props, Directory.Packages.props
eng/Build.props, eng/Testing.props, eng/Versions.props, eng/*.targets
eng/common/**, eng/OuterPreBuild.proj
tests/Shared/RepoTesting/**/*.props, tests/Shared/RepoTesting/**/*.targets
.github/workflows/tests.yml, run-tests.yml, ...
```

Some regular PR-CI infrastructure is narrower than `ALL`:

```text
.github/actions/enumerate-tests/**      -> DOTNET_TESTS
.github/actions/check-changed-files/**  -> test:Infrastructure.Tests
.github/actions/select-tests/**         -> test:Infrastructure.Tests
eng/github-ci/resolve-comparison-base.sh -> test:Infrastructure.Tests
.github/actions/setup-deno/**           -> test:Aspire.Hosting.JavaScript.Tests + job:extension-e2e
```

`enumerate-tests` only enumerates the managed .NET test-project matrix, so it
does not select extension, polyglot, installer, or other non-.NET PR-gated jobs.
When a local action has a broader or unclear blast radius, keep it conservative
with `ALL`.

`Directory.Packages.props` is intentionally here. Layer 1 uses a HEAD-only graph
and does not attempt two-commit central-package diffing, so central package
changes run `ALL`.

Note `eng/OuterPreBuild.proj` (build-wide project-name validation) is here, but
`eng/Bundle.proj` is **not** — it assembles only the CLI bundle, so it maps to
`CLI_BUNDLE`, not `ALL`. The `CreateLayout` project maps to the same group
through `affected_project_rules` because it performs that bundle assembly.

### Ignore (`ignore`)

Files Layer 2 deliberately accounts for with **no** target, so they do not trip
the run-all fallback. Entries are either covered precisely by Layer 1 or
intentionally outside GitHub PR CI. Shared source examples:

```text
src/Components/Common/**                          # link-compiled into many components; Layer 1 covers
src/Vendoring/OpenTelemetry.Instrumentation.*/**  # glob-compiled into Redis/Kafka components; Layer 1 covers
```

This also includes paths already exercised by unconditional or dedicated
workflows, schedule/dispatch-only inputs, and paths with no PR-CI consumer.
Each entry's YAML comment records which case applies.

The manifest updater invokes `eng/refreshManifests.ps1` only on schedule or dispatch.
`benchmarks/**` contains local profiling harnesses outside `Aspire.slnx` and the
PR build/test inputs. Ignoring these paths avoids unrelated run-all fallback;
it does not validate the script or harnesses. Add consumer routing if either
becomes an input to PR CI. Other changed files and Layer 1 remain additive.

### Path rules (`path_rules`)

The one general path-glob → targets matcher. `targets` may be `test:` / `job:` /
a group name / `ALL`. Comment headers in the YAML group the entries by intent;
the selector treats them all identically.

An optional `exclude_paths` array removes matching files from that rule only.
It uses the same case-sensitive glob syntax as `paths`; other matching rules
and Layer 1 remain additive. An excluded file still needs another owner,
an explicit `ignore` classification, or it triggers the normal run-all fallback.
Use exclusions for dedicated consumers carved out of a broad shared rule, such
as analyzer workflow inputs owned by `AnalyzeCiFailure.Tests`.

Highlights:

- **RESX metadata inputs** — the resource metadata tests read seven production
  project configurations and top-level resource filenames at runtime. Explicit
  paths select `Infrastructure.Tests` in addition to graph-owned consumers.
  Keep these paths aligned with the scenarios in `ResourceGeneratorMetadataTests`;
  the shared `Directory.Build.targets` is already covered by the `ALL` rule.
- **convention misses** — `src/Aspire.Hosting.Azure.*/**` →
  `test:Aspire.Hosting.Azure.Tests`, and
  `src/Aspire.Hosting.Integration.Analyzers/**` →
  `test:Aspire.Hosting.Analyzers.Tests`.
- **non-.NET job loose triggers** — only the paths the project graph cannot
  attribute, such as `tests/PolyglotAppHosts/**`, checked-in
  `*.tscompat.suppression.txt` baselines, `tools/TypeScriptApiCompat/**`, and
 `extension/**`. Checked-in `*.ats.txt` baselines under the project `api/`
 directories are
 generated artifacts dropped by the prefilter (see below) when they are the
 only changed files, so no dedicated rule routes them here. Hosting integration
 projects with polyglot fixtures are listed in `affected_project_rules`.
- **loose-file deps** — `eng/clipack/**`, `eng/dashboardpack/**`,
  `eng/dcppack/**`, `eng/winget/**`, `eng/homebrew/**`,
  `src/Aspire.ProjectTemplates/**`, `playground/**`, `.github/workflows/**`,
  `eng/Bundle.proj`, and `tools/CreateLayout/**`. Runtime consumers are
  additive: CLI and extension E2E execute the CLI archive and its Dashboard/DCP
  payloads, CLI E2E restores the built `Aspire.ProjectTemplates` package,
  Templates.Tests generates AppHosts that consume the Linux and Windows
  Dashboard/DCP packages, extension E2E copies `playground/JavaSpringBoot/**`,
  and the repository-root `.gitignore` controls whether that Java AppHost is
  discoverable. The `.gitignore` invariant is covered by a focused
  `Infrastructure.Tests` guard instead of the expensive extension E2E matrix.
  Dedicated package-input directories use broad `/**` rules when enumerating
  files or RIDs would let a newly added input silently miss its consumers.

Some shared files are consumed at runtime or in test archives rather than as
evaluated project inputs, so the project graph cannot infer those dependencies.
Keep explicit routes for these non-obvious consumers. Deleted shared inputs also
need routes because they are absent from the HEAD-only graph.

Native Dashboard validation is a custom job, not an MSBuild test-project
selection. Its path rule explicitly covers the native browser fixture's shared
timeout input (`tests/Shared/AsyncTestHelpers.cs`) and telemetry input
(`tests/Shared/Telemetry/TelemetryTestHelpers.cs`). Layer 1 selects the managed
consumers of those files but does not select the packaged native Dashboard job.
Keep these direct runtime dependencies in the native path rule rather than
deriving native validation from every change to the browser test project.

### Project rules (`affected_project_rules`)

An affected **production/non-test** project → a target set, matched by
project-**name** glob against Layer 1's affected set. Every project under
`tests/`, including non-matrix fixtures and support projects, is excluded here.
Test projects are selected through the Layer 1 intersection or explicit test
rules; these rules describe dependencies from production projects to additional
selector-gated jobs. Narrow those matches for expensive or class-sharded gated
targets; broader no-miss matching can be appropriate for smaller unsharded jobs
when maintaining an exhaustive allowlist would be more fragile than harmless
over-selection.

This is keyed by project identity rather than literal project-path
globs, so it follows the graph's transitive closure and survives project
directory moves. It is additive and inert when Layer 1 is explicitly skipped
with `--skip-layer1`; the loose-file `path_rules` still cover those triggers.

Project name means the `.csproj` base name, which is what Layer 1 emits.

The opt-in `Aspire.Hosting.Azure.Provisioning*` packages and their source
generator route to `job:polyglot`. The per-language AppHost fixtures load these
packages through `aspire.config.json`, so their SDK validation is not expressed
by the .NET project graph.

Hosting packages used by those fixtures also need routing entries even when
they have no dedicated fixture directory. For example, `Aspire.Hosting.Azure.FrontDoor`
is consumed by the base Azure fixtures alongside the CDN provisioning proxy.

```yaml
- projects: [Aspire.Hosting*, Aspire.Cli]
  targets: [job:typescript-api-compat]
```

ProjectGraph cannot see a test or job that restores repository-built packages
at runtime instead of referencing their projects. For expensive or
class-sharded selector-gated work, represent those edges with exact production
project names in `affected_project_rules`. Keep the list to packages the target
actually exercises; do not replace it with a broad family glob merely because
the target consumes some members of that family.

Do not expand or refine advisory targets that gate no PR jobs in an unrelated
PR focused on PR-gated work. Audit them when their workflow or routing is
intentionally in scope.

"Actually exercises" is relative to the target's execution lane. A regular-PR
target includes only consumers that run in regular PR CI; quarantined, disabled,
and outerloop-only scenarios do not justify an edge to that target. Adding or
removing `QuarantinedTest`, `ActiveIssue`, or `OuterloopTest` on a runtime
consumer requires auditing the exact map edge. Update the map and focused
regression coverage when the required target set changes; another eligible
scenario may still require the same edge.

For example, if the last regular-PR E2E scenario using a package becomes
quarantined, that package no longer justifies a curated runtime-only edge to the
job. If another eligible scenario uses it, retain the edge. This audit does not
change Layer 1 project-reference dependencies.

Do not add project or path entries just because a project contains quarantined
tests, or to select a quarantine workload. Discovery and scheduling of those
workloads should be automated separately rather than maintaining a project
inventory here. Real regular-PR dependencies and inputs to quarantine-runner
infrastructure are different concerns and retain their actual consumer routes.

This distinction is especially important for class-sharded E2E targets. The
[issue #19879 audit](https://github.com/microsoft/aspire/issues/19879) found
that broad Hosting routing created 772 unnecessary extension E2E jobs and
about 3,388 aggregate runner-minutes across 24 runs. A full CLI E2E selection
created 87–88 class jobs and consumed 398–440 aggregate runner-minutes across
four measured runs, plus its Docker image build. Representative CI runs are
[33596440076](https://github.com/microsoft/aspire/actions/runs/33596440076)
and
[33414997820](https://github.com/microsoft/aspire/actions/runs/33414997820).

Audit the complete affected consumer lists and corresponding loose-input routes
against their consuming workflows and execution lanes whenever routing or runtime
consumption changes. This does not require auditing unrelated map sections.
Do not duplicate the whole list in a test: it cannot detect a consumer missing
from both copies and encourages mechanically accepting over-selection. Tests
are regression guards for distinct routing boundaries:

- add a representative positive for each new or narrowed edge;
- record deliberately excluded consumers in focused negative cases; and
- audit intentionally duplicated consumer lists for consistency and exercise
  selector behavior through both `path_rules` and `affected_project_rules`,
  rather than asserting equality of configuration lists.

Treat a widened or relaxed negative expectation as a reason to re-check which
artifacts the workflow downloads and which lanes execute it.

### Derived targets (`derived_targets`)

"If **any** of these test projects is selected by either layer, also run these
targets." Applied to the union of Layer 1 and Layer 2 selected tests, to a
fixpoint.

A `test → test` edge whose target has its own rule is followed; cycles terminate.
This is how a job fires based on *which tests run*, not on which file changed:

```yaml
- tests: [test:Aspire.Acquisition.Tests]
  targets: [job:winget-installer, job:homebrew-installer]
```

The CLI starter validation jobs deliberately do not derive from selected test
projects. Test projects often aggregate dependencies that the starter scenarios
do not exercise, so a test-derived rule can fan unrelated changes into all six
platform jobs.

Instead, starter validation tracks the stable direct artifact boundaries:

- Affected-project rules cover the CLI and managed executables, AppHost SDK,
  TypeScript code generation and JavaScript hosting, and AppHost and PostgreSQL
  hosting packages, plus the CreateLayout bundle assembly.
- Exact path rules cover the C# starter template and template package project,
  executable CLI archive definitions, `eng/Bundle.proj`, and the PR installer
  used by the validation workflow.

Their closest aggregate test projects also reference Azure, browser, or Npgsql
client projects, unrelated templates, or test-only utilities and fakes.
Layer 1 still supplies transitive closure behind each direct production
boundary, without enumerating every implementation dependency.

## Maintenance

Agents authoring or reviewing selection changes should first read the scoped
[test-selection checklist](../../.github/instructions/test-trigger-map.instructions.md).
This section is the detailed routing contract and maintenance reference.

The map is hand-curated; there is no generator. Do not add a rule only because a
file changed or a verifier failed. First trace the file to the work that consumes
it.

1. **Decide which layer owns the dependency.**
   - If a project in the `Aspire.slnx`-rooted `ProjectGraph` evaluates the file
     and MSBuild expresses the dependency, Layer 1 owns it. Do not add a manual
     rule for a new `ProjectReference`, linked file, or ordinary project input.
     Verify evaluated items, imports, and consumer edges rather than assuming
     coverage from a path under `src/` or a directory containing a .NET project.
     Excluded assets, runtime-read files, and non-.NET inputs can still need
     curated routes. The selector's project-directory ownership heuristic only
     suppresses fallback; it does not establish graph attribution.
   - Otherwise it is a Layer 2 blind spot. Common examples are workflow
     implementations, scripts invoked by CI, and configuration read directly by
     a test or job.
   - Check Layer 2 conventions and overlapping rules before adding explicit
     paths. A test project's own directory already selects that test by
     convention. Keep an explicit entry only if it adds consumers or serves
     another necessary routing purpose, not merely to confirm existing
     selection. Apply the same check when removing redundant entries.
2. **Identify the actual consumer.** Follow script invocations, reusable-workflow
   calls, project imports, and job `needs:` edges. Determine whether the consumer
   is a selector-gated PR test/job, an unconditional or dedicated workflow, a
   schedule/dispatch-only workflow, or has no CI consumer.
3. **Choose the narrowest accurate representation.**
   - use `path_rules` for a path with specific `test:` or `job:` consumers;
   - use `ALL` only for inputs shared broadly enough to invalidate precise
     routing;
   - use `ignore` when Layer 2 must account for a path but the selector has no
     target to schedule; record why in the adjacent YAML comment;
   - add a top-level skip pattern only when the path cannot affect main CI, or a
     dedicated workflow fully validates it; preserve any `keep_routed` carve-out;
   - use `affected_project_rules` only when an affected production/non-test project
     implies work beyond the graph-selected tests, and `derived_targets` only
     when selecting one test inherently requires another target;
   - group related inputs with the same target set in one rule's `paths` or
     `projects` list, rather than creating a rule per file or dependency.
     Keep separate rules
     when consumers or routing constraints differ. A reviewer should be able to
     scan a logical dependency list and spot incorrect or missing members; use
     one shared reason and short comments for non-obvious dependencies rather
     than a separate entry and reason for each member. Reuse an existing target
     group for the same consumer set; introduce a new group only for a
     meaningful, reused set. Preserve routing boundaries rather than broadening
     globs solely to shorten the map;
   - keep `reason` to a short description of what the rule covers or why the
     target consumes the input. Add detail only for a non-obvious relationship
     or constraint. The `targets` field is the source of truth for the target
     list; do not repeat those names in `reason` or use it for PR narrative or
     investigation history. A category-level description is sufficient; the
     reason does not need to explain every target or make the rule
     self-contained. Keep discussion of alternative rule shapes or why a glob
     was split or broadened in the PR or maintenance documentation.
4. **Wire jobs end to end.** A selector-gated `job:` target needs a matching
   `run_*` output in `tests.yml`, a gate that consumes that output, and a route
   from any reusable workflow that implements the job. Targets outside those PR
   gates must remain advisory rather than appearing as PR-runnable work.
   `RealWorkflowJobGatesReachProductionSelectorBooleans` discovers `run_*`
   references in job-level `if:` conditions,
   checks their job dependencies and setup-output mappings, and runs the
   production selector against the real map to verify the referenced booleans
   exist. YAML parsing handles comments and scalar quoting; expression
   recognition supports whitespace and multiline values, dot access, and
   static single-quoted bracket access such as
   `needs['setup_for_tests'].outputs['run_polyglot']`. String literals are not
   output references. It resolves
   `fromJSON(steps.<step>.outputs.selection).run_*` mappings using the same
   normalization. Unsupported `run_*` references and dynamic `needs` output
   access fail with diagnostics rather than silently disappearing from
   coverage. Step-level conditions are outside this check's scan scope.
   This checks wiring consistency, not GitHub expression evaluation or actual
   workflow execution.
5. **Add focused regressions for the routing boundary.**
   - retain broad Layer 1 integration coverage that exercises actual graph
     attribution and verifies dependent .NET test projects are selected;
   - curated routing changes use the real map with a representative positive
     and focused negatives for deliberate exclusions;
   - special routes such as CLI-bundle consumers and Polyglot validation need
     one or two representative inputs per distinct mechanism, not a source-file
     inventory. Keep graph, path, affected-project, exclusion, and failure-path
     coverage distinct even when selected targets overlap;
   - intentionally duplicated consumer lists are audited for consistency and
     exercised through each routing mechanism, not compared for equality;
   - prefer independent consumer-discovery checks when reliable workflow
     dependencies, evaluated project metadata, or fixture declarations expose
     the relationship. Compare discovered consumers with production selection
     so future additions are protected without a copied inventory, and retain
     existing checks of this kind. Guard against empty or incomplete discovery,
     document recognized dependency/gate forms, and cover representative
     formatting and unsupported-reference cases;
   - representation-only regrouping reuses existing cases that exercise the
     affected routes. Compare expanded selections before and after cleanup;
     do not add assertions about rule counts, ordering, group names, or
     configuration-list equality. Identical targets alone do not justify
     merging rules with different purposes or routing constraints;
   - filtering-sensitive inputs exercise the production changed-file prefilter.
     Selector-only tests establish routing after filtering, not admission
     through the upstream workflow skip gate; validate that gate separately;
   - selector-engine behavior uses focused synthetic maps in
     `SelectTestsAcceptanceTests.cs`;
   - CLI rendering and side-channel behavior belongs in
     `SelectTestsCliTests.cs`;
   - action or workflow-gate behavior is validated through actual entry points
     where practical and in the consuming CI workflow, not through assertions
     on workflow source text.

Before removing a case, identify the retained assertion that catches its intended
regression. Where no equivalent behavioral check exists, state the gap rather
than claiming that a passing smaller suite proves coverage is unchanged.

After restoring the repository, run the focused selector suite:

```bash
dotnet test --project tests/Infrastructure.Tests/Infrastructure.Tests.csproj \
  --no-launch-profile -- \
  --filter-namespace "Infrastructure.Tests.TestTriggerMap" \
  --filter-not-trait "quarantined=true" \
  --filter-not-trait "outerloop=true"
```

Finally, inspect the PR audit comment or job summary. Confirm that every changed
file is attributed, the selected PR tests/jobs are the expected complete sets,
and independently scheduled targets appear only as advisory impact.

The hand-owned knowledge (`conventions`, `ignore`, `path_rules`,
`derived_targets`) encodes dependencies a fresh codebase read cannot recover, so
carry it forward. Never silently regenerate it.

## Caveats

- **Convention is a backstop, not the primary signal.** Normal compiled changes
  are attributed by Layer 1. The convention exists for non-MSBuild files the
  graph cannot see, and to keep the common case selective instead of falling to
  the run-all fallback.
- **Run-all fallback.** A changed file (anywhere, not just `src/**`) that no
  Layer 2 rule matched, that is not ignored, and that is not Layer-1-owned (under
  no project in `Aspire.slnx`) forces the full matrix. A missed test is a silent
  regression; an extra run is just slower. Files that need no CI are dropped by
  the `prefilter` before this point.
- **Layer 1 failure is fatal.** Audit mode returns run-all only after a
  successful selection. A graph-computation failure fails the selector in every
  mode.
- **Safety vs. selectivity.** The catch-all `ALL` rule, the run-all fallback, and
  the kill switch err toward `ALL`; otherwise the selector relies on Layer 1 for
  `src` coverage and the convention backstop for non-MSBuild files.
- **Independent workflow targets.** `deployment-e2e`,
  `Aspire.Dashboard.Playwright.Tests`, `Aspire.Deployment.EndToEnd.Tests`,
  `Aspire.EndToEnd.Tests`, and `Aspire.Oracle.EntityFrameworkCore.Tests` are not
  in the regular PR matrix today; their rules give the *would-be* trigger paths.
  Their own schedules, dispatches, or narrow PR workflow triggers decide whether
  they run. Comments and job summaries list them separately from work the PR
  selector can actually run. The API/ATS baseline regeneration workflows are
  independently scheduled or dispatched and ignored as selector targets, as
  described in `ignore` above.
- **Integration dirs with no test.** `src/Aspire.Hosting.Orleans`,
  `Aspire.Hosting.AppHost`, and `Aspire.Hosting.Tasks` have no dedicated test
  project. Their MSBuild files are owned by Layer 1, and their non-MSBuild files
  fall through to curated rules or the fallback.
