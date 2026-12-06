# Testing on CI

This document describes the test infrastructure for CI pipelines in the Aspire repository. The infrastructure is designed to be platform-agnostic, with a canonical matrix format that can be consumed by GitHub Actions, Azure DevOps, or other CI systems.

## Overview

The CI test infrastructure uses a unified matrix generation system that:

1. Enumerates all test projects and their metadata
2. Optionally splits large test projects into parallel jobs
3. Generates a canonical test matrix (platform-agnostic)
4. Expands the matrix for specific CI platforms (GitHub Actions, Azure DevOps)
5. Runs tests in parallel across multiple operating systems

For how MTP diagnostic arguments (hang dump, crash dump, etc.) flow through this pipeline, see [MTP Args Pipeline](mtp-args-pipeline.md).

Windows GitHub Actions jobs that restore or consume NuGet packages should use
`${{ github.workspace }}/.nuget/packages`. Multi-platform jobs should set
`NUGET_PACKAGES` through `GITHUB_ENV` only on Windows so restore, build, and test
steps share the same cache. When a step is the only NuGet consumer, set the
variable at step scope. Linux and macOS should retain their existing cache behavior.

## Architecture

```text
┌─────────────────────────────────────────────────────────────────────┐
│                         MSBuild Phase                                │
│  (TestEnumerationRunsheetBuilder.targets + build-test-matrix.ps1)   │
│                                                                      │
│  ┌──────────────┐    ┌──────────────┐    ┌─────────────────────┐   │
│  │ .tests-      │    │ .tests-      │    │ canonical-test-     │   │
│  │ metadata.json│ ─► │ partitions.  │ ─► │ matrix.json         │   │
│  │ (per project)│    │ json (split) │    │ (canonical format)  │   │
│  └──────────────┘    └──────────────┘    └─────────────────────┘   │
└─────────────────────────────────────────────────────────────────────┘
                                │
                                ▼
┌─────────────────────────────────────────────────────────────────────┐
│                    Platform-Specific Expansion                       │
│                                                                      │
│  ┌─────────────────────────┐    ┌─────────────────────────┐        │
│  │ expand-test-matrix-     │    │ (future)                │        │
│  │ github.ps1              │    │ expand-test-matrix-     │        │
│  │ • OS → runner mapping   │    │ azdo.ps1                │        │
│  │ • { "include": [...] }  │    │ • OS → vmImage mapping  │        │
│  └─────────────────────────┘    └─────────────────────────┘        │
└─────────────────────────────────────────────────────────────────────┘
```

## Test Matrix Generation Flow

### Phase 1: Test Enumeration

The `enumerate-tests` GitHub Action (`.github/actions/enumerate-tests/action.yml`) triggers a special build:

```bash
./build.sh -test /p:TestRunnerName=TestEnumerationRunsheetBuilder
```

This invokes `eng/TestEnumerationRunsheetBuilder/TestEnumerationRunsheetBuilder.targets` for each test project, which:

- Checks OS compatibility via `RunOnGithubActions{Linux/Windows/MacOS}` properties
- Determines if the project uses test splitting (`SplitTestsOnCI` property)
- Writes a `.tests-metadata.json` file to `artifacts/helix/` containing:
  - `projectName`, `shortName`, `testProjectPath`
  - `supportedOSes` array (e.g., `["windows", "linux", "macos"]`)
  - `properties` object with boolean flags (defined in `eng/testing/CITestsProperties.props`): `requiresNugets`, `requiresTestSdk`, `requiresCliArchive`, `enablePlaywrightInstall`, `nonBlockingTestFailures`, `requiresJava`
  - `testSessionTimeout`, `testHangTimeout` values
  - `uncollectedTestsSessionTimeout`, `uncollectedTestsHangTimeout` values
  - `splitTests` flag
  - `runners` object (optional, only present when custom runners are configured)

### Phase 2: Test Partition Discovery

For projects with `SplitTestsOnCI=true`, the `GenerateTestPartitionsForCI` target runs `eng/scripts/split-test-projects-for-ci.ps1`, which:

1. **Attempts partition extraction**: Uses `tools/ExtractTestPartitions` to scan the test assembly for `[Trait("Partition", "name")]` attributes on test classes
2. **If partitions found**: Writes entries like `collection:PartitionName` plus `uncollected:*` (safety net for tests without partition traits). Note: the term "collection" here refers to partition groups, not xUnit `[Collection]` attributes which serve a different purpose (shared test fixtures).
3. **If no partitions found**: Falls back to class-based splitting using `--list-tests` output, writing entries like `class:Namespace.ClassName`

Output: `.tests-partitions.json` file alongside the metadata file.

### Phase 3: Canonical Matrix Generation

After all projects build, `eng/AfterSolutionBuild.targets` runs `eng/scripts/build-test-matrix.ps1`, which:

1. Collects all `.tests-metadata.json` files
2. For split test projects, reads the corresponding `.tests-partitions.json`
3. Applies default values for missing properties
4. Normalizes boolean values
5. Creates matrix entries:
   - **Regular tests**: One entry per project
   - **Partition-based splits**: One entry per partition + one for `uncollected:*`
   - **Class-based splits**: One entry per test class
6. Outputs `artifacts/canonical-test-matrix.json` in canonical format (entries with a `properties` sub-object containing boolean flags like `requiresNugets`, `requiresCliArchive`, `requiresGitHubToken`)

**Canonical format:**
```json
{
  "tests": [
    {
      "name": "Templates-StarterTests",
      "shortname": "Templates-StarterTests",
      "testProjectPath": "tests/Aspire.Templates.Tests/...",
      "supportedOSes": ["windows", "linux", "macos"],
      "properties": {
        "requiresNugets": true,
        "requiresTestSdk": true,
        "requiresCliArchive": false,
        "enablePlaywrightInstall": false,
        "nonBlockingTestFailures": false
      },
      "testSessionTimeout": "20m",
      "testHangTimeout": "10m",
      "extraTestArgs": "--filter-class \"...\""
    },
    {
      "name": "Hosting-Docker",
      "shortname": "Hosting-Docker",
      "testProjectPath": "tests/Aspire.Hosting.Tests/...",
      "supportedOSes": ["linux"],
      "properties": {
        "requiresNugets": false,
        "requiresTestSdk": false,
        "requiresCliArchive": false,
        "enablePlaywrightInstall": false,
        "nonBlockingTestFailures": false
      },
      "testSessionTimeout": "30m",
      "extraTestArgs": "--filter-trait \"Partition=Docker\"",
      "runners": { "macos": "macos-latest-xlarge" }
    }
  ]
}
```

### Phase 4: Platform-Specific Expansion

Each CI platform has a thin script that transforms the canonical matrix:

**GitHub Actions** (`eng/scripts/expand-test-matrix-github.ps1`):
- Expands each entry for every OS in its `supportedOSes` array
- Maps OS names to GitHub runners (`linux` → `ubuntu-latest`, etc.)
- Preserves dependency metadata within the `properties` sub-object (including `requiresNugets`, `requiresCliArchive`, `requiresGitHubToken`), and custom runner overrides on each expanded entry
- Outputs a single `all_tests` matrix, which `.github/workflows/tests.yml` further splits by dependency type and OS using `eng/scripts/split-test-matrix-by-deps.ps1`

**Azure DevOps** (future):
- Would map OS names to vmImage or pool names
- Would output Azure DevOps matrix format: `{ ConfigName: { vars } }`

This separation keeps 90% of the logic platform-agnostic while allowing each CI system to use its native matrix format.

### Phase 5: Test Execution

Pull requests run `.github/actions/select-tests` before enumeration to select the affected .NET tests and non-.NET jobs. Non-PR events force an `ALL` selection, so rolling builds retain the complete test graph. Extension release metadata follows the same path: changes to `extension/package.json` and `extension/CHANGELOG.md` select extension unit and E2E validation without creating a .NET matrix.

In `.github/workflows/tests.yml`, the workflow:

1. Receives the OS-expanded `all_tests` matrix from the `enumerate-tests` action
2. Splits that matrix with `eng/scripts/split-test-matrix-by-deps.ps1` into 5 buckets:
   - `tests_matrix_no_nugets`
   - `tests_matrix_requires_nugets_linux`
   - `tests_matrix_requires_nugets_windows`
   - `tests_matrix_requires_nugets_macos`
   - `tests_matrix_requires_cli_archive`
3. Runs the CI jobs so the critical path stays as short as possible:
    - `tests_no_nugets`: Runs immediately after enumeration
    - `build_packages`: Produces the shared package feed used by all package-dependent jobs
    - `build_cli_archive_linux`, `build_cli_archive_windows`, `build_cli_archive_macos`: Build native CLI archives and the matching RID-specific DCP/Dashboard packages in parallel with `build_packages`
    - `tests_requires_nugets_linux`, `tests_requires_nugets_windows`, `tests_requires_nugets_macos`: Wait for `build_packages` plus only the CLI archive job for their OS
    - `tests_requires_cli_archive`: Waits for `build_packages` and `build_cli_archive_linux`
    - `polyglot_validation`: Waits for `build_packages` and `build_cli_archive_linux`

Each job invokes `.github/workflows/run-tests.yml` with matrix parameters including `extraTestArgs` for filtering (e.g., `--filter-trait "Partition=X"`).

> **Note:** The workflow automatically prepends `--filter-not-trait "quarantined=true" --filter-not-trait "outerloop=true"` before any `extraTestArgs`, ensuring quarantined and outerloop tests are always excluded from the main test run.

### Why the jobs are structured this way

The workflow intentionally favors shorter dependency chains over a smaller number of larger jobs:

1. **`no_nugets` jobs start first** so pure managed/unit test coverage begins as soon as enumeration finishes.
2. **`build_packages` and the CLI archive jobs run in parallel** because the CLI archive workflow builds its own RID-specific DCP and Dashboard packages locally. That removes a serial dependency where archive creation would otherwise wait for the shared package build.
3. **`requires_nugets` is split by OS** because each OS-specific test group needs the RID-specific DCP/Dashboard packages produced by that platform's CLI archive job. Splitting the jobs prevents Linux tests from waiting on the slower Windows or macOS archive builds.
4. **`tests_requires_cli_archive` and `polyglot_validation` only depend on the Linux archive** because the current consumers in those buckets use the Linux CLI archive path. That keeps linux-only validation on the fastest available path instead of blocking on unrelated Windows or macOS work.
5. **The `results` job depends on every relevant lane** so the workflow still reports a single final status after the parallelized work completes.

#### GitHub Actions 256-Job Limit

GitHub Actions enforces a maximum of 256 jobs per `strategy.matrix`. The matrix splitter fails explicitly if any dependency bucket exceeds that limit, so the workflow cannot silently omit test entries.

## Enabling Test Splitting for a Project

To split a test project into parallel CI jobs, add these properties to the `.csproj`:

```xml
<PropertyGroup>
  <!-- Enable test splitting -->
  <SplitTestsOnCI>true</SplitTestsOnCI>
  <TestClassNamePrefixForCI>Aspire.YourProject.Tests</TestClassNamePrefixForCI>

  <!-- Optional: Custom timeouts -->
  <TestSessionTimeout>30m</TestSessionTimeout>
  <TestHangTimeout>15m</TestHangTimeout>
  <UncollectedTestsSessionTimeout>15m</UncollectedTestsSessionTimeout>  <!-- default: 15m -->
  <UncollectedTestsHangTimeout>10m</UncollectedTestsHangTimeout>        <!-- default: 10m -->
</PropertyGroup>
```

### Using Partition Traits (Recommended)

For explicit control over test grouping, add `[Trait("Partition", "name")]` to test classes:

```csharp
[Trait("Partition", "Docker")]
public class DockerResourceTests
{
    // Tests that require Docker
}

[Trait("Partition", "Publishing")]
public class PublishingTests
{
    // Publishing-related tests
}
```

Tests without a `Partition` trait run in a separate `uncollected` job, ensuring nothing is missed.

### Class-Based Splitting (Fallback)

If no `Partition` traits are found, the infrastructure automatically falls back to class-based splitting, creating one CI job per test class. This is less efficient but requires no code changes.

### Experimental short CLI E2E A/B trial (do not merge)

On PR events, `tests.yml` opts into `-ShortCliE2EAbExperiment` in
`eng/scripts/split-test-matrix-by-deps.ps1`. The original selected shards
remain unchanged. When all three Linux helper classes (`AppHostVersionTests`,
`LocalDeploymentTestHelpersTests`, `ViteTestHelpersTests`) have identical
project, properties and MTP arguments, the matrix adds three observations:
each has three independent control shards and one independent batch job.
Other rows and non-PR events retain normal splitting.

All replicas use the same reusable workflow and prerequisites. Control names
end in `-AB-control-1` through `-3`; batch names end in `-AB-batch-1` through
`-3`. Stable member ordering makes artifact names independent of enumeration.
The batch carries original rows in `cliE2eBatch`; setup/unpacking happens once,
but `eng/scripts/run-cli-e2e-batch.sh` starts a separate process per class.
Later members run after failures; missing results and zero executed tests fail
the batch. Original short names remain visible to Java/Go setup checks.

Every replica has distinct artifact and TRX names, including in the merged
`All-TestResults` artifact. `compare_cli_e2e_ab` downloads only trial artifacts
without merging their directories and runs `eng/scripts/compare-cli-e2e-ab.ps1`.
It requires nonempty, passed results and exact case-name multisets for every
control/batch class against its same-run original. Its failure gates final
results, and its table is uploaded as `cli-e2e-ab-comparison`.

This adds twelve test jobs and one comparison job; it is not a CI optimization
to ship. Observation numbers identify cohorts, not synchronized starts or
controlled runner allocation. Extra jobs change scheduling/cache pressure;
sharing a runner changes host isolation despite separate test processes.
Compare per-cohort runner minutes, setup/test timings and critical-path job
spans, not total experimental workflow cost. Three samples support only an
exploratory result. Disable the splitter switch to restore the original matrix.
The mutually exclusive `-BatchShortCliE2EClasses` switch supports a replacement
batch trial without additive replicas.

## Controlling OS Compatibility

By default, tests run on Linux and Windows. macOS is **disabled by default** — only tests that explicitly opt in will run on macOS. To configure which OSes a project runs on:

```xml
<PropertyGroup>
  <!-- Only run on Linux (e.g., Docker-dependent tests) -->
  <RunOnGithubActionsWindows>false</RunOnGithubActionsWindows>
  <RunOnGithubActionsLinux>true</RunOnGithubActionsLinux>
  <RunOnGithubActionsMacOS>false</RunOnGithubActionsMacOS>
</PropertyGroup>
```

To opt a project into macOS runs (e.g., only on push/merge, not on pull requests):

```xml
<PropertyGroup>
  <!-- Run on macOS in GitHub Actions, but only outside of pull requests -->
  <RunOnGithubActionsMacOS Condition=" '$(IsGitHubActionsRunner)' == 'true' and '$(IsGithubPullRequest)' != 'true' ">true</RunOnGithubActionsMacOS>
</PropertyGroup>
```

## Requiring NuGet Packages

For tests that need the built Aspire packages (e.g., template tests, end-to-end tests):

```xml
<PropertyGroup>
  <RequiresNugets>true</RequiresNugets>
  <!-- Also common for template tests -->
  <RequiresTestSdk>true</RequiresTestSdk>
</PropertyGroup>
```

These tests wait for the `build_packages` job before running. In the main `tests.yml` workflow they are then split by OS so each lane can also wait for the matching RID-specific packages produced by that platform's CLI archive job.

## Requiring CLI Native Archives

For tests that need native CLI archives (e.g., CLI end-to-end tests):

```xml
<PropertyGroup>
  <RequiresNugets>true</RequiresNugets>
  <RequiresCliArchive>true</RequiresCliArchive>
</PropertyGroup>
```

These tests wait for both the `build_packages` job and the Linux CLI archive job before running. Today that lane is Linux-only, so it depends on `build_cli_archive_linux` instead of every CLI archive build. The workflow also sets `GH_TOKEN`, `GITHUB_PR_NUMBER`, and `GITHUB_PR_HEAD_SHA` environment variables for CLI E2E test scenarios.

## Requiring GitHub Token

For tests that need access to the GitHub API (e.g., downloading PR artifacts, querying PR metadata):

```xml
<PropertyGroup>
  <RequiresGitHubToken>true</RequiresGitHubToken>
</PropertyGroup>
```

This makes the `GH_TOKEN` environment variable available to the test runner. The token is the automatic `github.token` provided by GitHub Actions. Note that `RequiresCliArchive` also implies `GH_TOKEN` availability for backward compatibility.

## Enabling Playwright

For tests that require Playwright browser automation:

```xml
<PropertyGroup>
  <EnablePlaywrightInstall>true</EnablePlaywrightInstall>
</PropertyGroup>
```

This flag is tracked in the test metadata and controls whether Playwright browsers are installed during the test build step.

## CI Test Property Registry

All boolean test properties (such as `RequiresNugets`, `RequiresTestSdk`, `RequiresCliArchive`, `EnablePlaywrightInstall`) are defined in a single source of truth:

**`eng/testing/CITestsProperties.props`**

```xml
<ItemGroup>
  <CITestsProperty Include="requiresNugets" MSBuildProp="RequiresNugets" Default="false" />
  <CITestsProperty Include="requiresTestSdk" MSBuildProp="RequiresTestSdk" Default="false" />
  <CITestsProperty Include="requiresCliArchive" MSBuildProp="RequiresCliArchive" Default="false" />
  <CITestsProperty Include="enablePlaywrightInstall" MSBuildProp="EnablePlaywrightInstall" Default="false" />
  <CITestsProperty Include="nonBlockingTestFailures" MSBuildProp="NonBlockingTestFailures" Default="false" />
</ItemGroup>
```

Each `CITestsProperty` item has three attributes:

| Attribute | Description |
|-----------|-------------|
| `Include` | The JSON key name used in metadata files and workflow properties (camelCase) |
| `MSBuildProp` | The MSBuild property name read from test project `.csproj` files (PascalCase) |
| `Default` | The default value when the property is not set in a test project |

### How it flows through the system

1. **MSBuild targets** (`TestEnumerationRunsheetBuilder.targets`, `SpecializedTestRunsheetBuilderBase.targets`) import this file and iterate `@(CITestsProperty)` to dynamically resolve property values and emit the `"properties"` JSON object — no hardcoded property names in the targets.
2. **PowerShell scripts** (`build-test-matrix.ps1`) parse the `.props` XML at startup to build the defaults dictionary and copy properties generically — no per-property code blocks.
3. **GitHub Actions workflows** (`run-tests.yml`) read properties from the opaque `properties` JSON string with bespoke `if:` conditions for each property that controls unique workflow behavior.

Both `tests-outerloop.yml` and `tests-quarantine.yml` include
`eng/testing/CITestsProperties.props` in their PR path filters because the
specialized runsheet builder imports this registry. A registry-only change
therefore triggers specialized PR smoke validation of the emitted metadata.
Outerloop-only inputs, such as the advisory artifact filter, do not trigger
quarantine validation.

`NonBlockingTestFailures` is a narrow opt-in for test projects whose results
should remain visible without gating the workflow. Known test outcomes such as
failed tests, session aborts, and test-host crashes are reported in the job
summary and artifacts, while missing evidence, unknown exit codes, and runner
or configuration failures still fail the job. A project-level opt-in also fails
when zero tests execute. Specialized workflows that intentionally apply a trait
filter across project/OS combinations can explicitly allow a valid zero-test
result.

The reusable test job reports success only after that classification succeeds,
so aggregate `Final Results` jobs do not need a separate exclusion list.
Infrastructure failures still propagate as failed dependencies.

### Adding a new boolean test property

1. Add one line to `eng/testing/CITestsProperties.props`:
   ```xml
   <CITestsProperty Include="myNewFlag" MSBuildProp="MyNewFlag" Default="false" />
   ```
2. Set the MSBuild property in the test project's `.csproj`:
   ```xml
   <PropertyGroup>
     <MyNewFlag>true</MyNewFlag>
   </PropertyGroup>
   ```
3. Add behavioral logic in the GitHub Actions workflow YAML (e.g., `if:` conditions in `run-tests.yml`) to act on the new property.

## Custom GitHub Actions Runners

By default, tests run on `ubuntu-latest`, `windows-latest`, and `macos-latest`. To override the runner for a specific OS (e.g., to use larger runners or specific OS versions), set the corresponding property in the test project's `.csproj`:

```xml
<PropertyGroup>
  <!-- Use a larger macOS runner for this test project -->
  <GithubActionsRunnerMacOS>macos-latest-xlarge</GithubActionsRunnerMacOS>

  <!-- Use a specific Ubuntu version -->
  <GithubActionsRunnerLinux>ubuntu-24.04</GithubActionsRunnerLinux>

  <!-- Use a specific Windows version -->
  <GithubActionsRunnerWindows>windows-2022</GithubActionsRunnerWindows>
</PropertyGroup>
```

Only set the properties you need to override — unset properties use the default runners. The overrides are emitted as a `runners` object in the test metadata JSON and flow through the canonical matrix to the GitHub Actions expansion, where they replace the default `runs-on` value for the corresponding OS.

## Deployment Tests

Deployment end-to-end tests have a separate flow from the standard test matrix:

1. The `enumerate-tests` action builds the deployment test project with `GenerateTestPartitionsForCI`
2. A separate `generate_deployment_matrix` step reads the generated partitions
3. The deployment matrix is output independently from the main test matrices
4. Deployment tests run in a dedicated workflow (`tests-deployment.yml`) with Azure credentials

## File Artifacts

During enumeration, these files are generated in `artifacts/`:

| File | Description |
|------|-------------|
| `helix/<ProjectName>.tests-metadata.json` | Project metadata (OS support, timeouts, flags) |
| `helix/<ProjectName>.tests-partitions.json` | Partition/class list for split projects |
| `canonical-test-matrix.json` | Canonical matrix (platform-agnostic) |

## Scripts and Configuration Reference

| File | Purpose |
|------|---------|
| `eng/testing/CITestsProperties.props` | Single source of truth for CI test property names, defaults, and MSBuild mappings |
| `eng/scripts/build-test-matrix.ps1` | Generates canonical matrix from metadata files |
| `eng/scripts/expand-test-matrix-github.ps1` | Expands canonical matrix for GitHub Actions |
| `eng/scripts/split-test-projects-for-ci.ps1` | Discovers test partitions/classes for splitting |

## Debugging Test Enumeration

To run enumeration locally and inspect the generated matrix:

```bash
./build.sh -test \
  /p:TestRunnerName=TestEnumerationRunsheetBuilder \
  /p:TestMatrixOutputPath=artifacts/canonical-test-matrix.json \
  /p:IncludeTemplateTests=true \
  /p:GenerateCIPartitions=true
```

Then inspect:
- `artifacts/helix/*.tests-metadata.json` for per-project metadata
- `artifacts/helix/*.tests-partitions.json` for split test entries
- `artifacts/canonical-test-matrix.json` for the canonical matrix

To test GitHub-specific expansion locally:

```powershell
pwsh eng/scripts/expand-test-matrix-github.ps1 `
  -CanonicalMatrixFile artifacts/canonical-test-matrix.json `
  -OutputMatrixFile artifacts/github-matrix.json
```
