# Aspire CLI

The Aspire CLI is used to create, run, and manage Aspire-based distributed applications.

## Usage

```text
aspire <command> [options]
```

## Global Options

| Option | Description |
|--------|-------------|
| `-h, /h` | Show help and usage information. |
| `-v, --version` | Show version information. |
| `-l, --log-level` | Set the minimum log level for console output (Trace, Debug, Information, Warning, Error, Critical). |
| `--non-interactive` | Run the command in non-interactive mode, disabling all interactive prompts and spinners. |
| `--nologo` | Suppress the startup banner and telemetry notice. |
| `--banner` | Display the animated Aspire CLI welcome banner. |
| `--wait-for-debugger` | Wait for a debugger to attach before executing the command. |

## Commands

### App Commands

| Command | Description |
|---------|-------------|
| `new` | Create a new app from an Aspire starter template. |
| `init` | Initialize Aspire in an existing codebase. |
| `add [<integration>]` | Add a hosting integration to the apphost. |
| `update` | Update integrations in the Aspire project. |
| `run` | Run an apphost in development mode. |
| `test` | Run an apphost until all test resources finish, then shut it down. |
| `stop` | Stop a running apphost or the specified resource. |
| `ps` | List running apphosts. |

C# AppHosts created with Aspire 17 or later use package directives instead of the obsolete AppHost SDK. When targeting an earlier Aspire release, the empty template retains its SDK directive so it does not require the newer `Aspire.Hosting.Dotnet` package.

### Creating a project in a non-empty directory

`aspire new` asks for confirmation before applying a template to a non-empty output
directory. Declining or cancelling leaves the directory unchanged. Use
`--allow-non-empty` to explicitly permit this without prompting, including in
non-interactive mode:

```bash
aspire new aspire-empty --language csharp --name MyApp --output . --allow-non-empty --non-interactive
```

The option applies to built-in, local, and repository templates. Confirming or
using the option permits replacing matching template output files; unrelated
files and supported scaffolding merges are preserved. Without this option, non-interactive
creation in a non-empty directory fails with guidance to supply it or choose
another output directory. Template writers reject conflicting directories and
symbolic-link output paths. When replacing existing output, native .NET templates
generate in an isolated staging directory before validating and publishing files.
Their packages are restored after the selected NuGet settings are merged; restore
failure reports an error instead of successful project creation.
Guest-language reapplication preserves existing run profiles and adds missing defaults.
Root package scripts pass configured paths with spaces or shell metacharacters as
working-directory data, so they do not depend on the scaffolding machine's shell quoting.
Files appearing during later template prompts do not grant overwrite permission;
only confirmation or `--allow-non-empty` does.
Built-in templates merge required channel or `--source` settings into existing
NuGet configuration, preserving unrelated sources and settings.
An explicit `globalPackagesFolder` is retained; staging adds `.nugetpackages`
only when that setting is absent.
Local and repository templates use their own NuGet-recognized configuration filename
casing, without retaining a second recognized configuration with different casing.
Other spellings that NuGet ignores remain unrelated files. Computed package versions
also account for local feed files retained in the output directory.

### Running test resources

Mark any resource with `WithTesting()` to include it in `aspire test`. The public
testing APIs are experimental (`ASPIRETESTING001`):

```csharp
#pragma warning disable ASPIRETESTING001
var api = builder.AddProject<Projects.Api>("api");
builder.AddExecutable("tests", "test-runner", ".")
    .WithReference(api)
    .WaitFor(api)
    .WithTesting();
```

```bash
aspire test --apphost ./AppHost/AppHost.csproj
```

The independent command shares AppHost build, launch, and shutdown infrastructure
with `aspire run`, but disables hot reload and waits for every annotated resource
(including replicas) and every collector, even after another test fails.
Unannotated services remain available until both execution and collection finish.
The annotation does not change the lifetime of `aspire run`.

A terminal resource state with exit code `0` passes. Nonzero exit codes, failure
to start, and an unhealthy runtime fail the run. If a terminal snapshot has no
exit code, Aspire waits up to five seconds for a later exit-code notification;
an exit code that remains unknown fails rather than passing or waiting forever.
Custom resources must publish a terminal state and exit code through
`ResourceNotificationService`.

Testing has its own command orchestration and localized output, using the existing
AppHost project and backchannel services. Normal `aspire run` keeps its existing
implementation, presentation, and lifetime.

The command returns `0` when all tests pass, `23` when any test fails, and `130`
when cancelled. Missing test annotations, an incompatible AppHost, startup
failure, premature AppHost exit, or shutdown failure also return a nonzero code
with diagnostics. A test that never reaches a terminal state continues running
until cancelled or an explicitly supplied command deadline expires. Detached execution, profile capture, and
extension-managed debug sessions are not supported. Framework-specific result parsers and resource helpers are not provided.

Each invocation creates a unique directory under `~/.aspire/testruns` (or the
configured Aspire home) before the AppHost starts.
`WithTesting(Func<ResourceTestingContext, Task>)` registers one asynchronous
runtime collector. `WithTesting()` marks a resource without result collection:

```csharp
#pragma warning disable ASPIRETESTING001
var tests = builder.AddExecutable("tests", "test-runner", ".");
tests.WithTesting(async context =>
{
    await context.WaitForCompletionAsync();
    // Read your framework's reports from its independently configured location,
    // stage artifacts into context.OutputPath, then publish observed results.
    context.PublishResult(new TestResult { Name = "example", Outcome = TestOutcome.Passed });
});
```

The callback does not run during model definition or ordinary run/publish.
It is not a prelaunch configuration hook: framework helpers must coordinate their
runner's arguments/environment and report location independently, without
depending on callback execution before its first await.
During testing, `ResourceTestingContext.OutputPath` is an existing private
`<run-id>/<logical-resource-name>` directory shared by that resource's replicas;
`ResourceTestingContext.TestingContext.OutputPath` identifies the containing
invocation through its `TestingContext`. Repeated `WithTesting`
calls replace the collector while retaining the same run context and output
destination. A marker-only call clears the collector. No testing directory is
invented outside testing.

Collectors start alongside resource execution, before the CLI connects.
`ResourceTestingContext` provides the logical resource name, isolated output
path, containing run context, and collection cancellation token. Its
`WaitForCompletionAsync()` helper shares authoritative resource/replica tracking,
including already-finished resources and late exit codes. It returns resource
execution success, not collection success. Its optional cancellation token adds
caller-local cancellation; the default still observes run cancellation, including
`--timeout-seconds` and Ctrl+C. A supplied token cannot disable that bound, and
cancelling one wait does not cancel shared completion tracking or other waiters.
Collectors may publish results live
without waiting, or await completion before harvesting artifacts. Each resource's
collector runs concurrently with the others and is awaited before final output and teardown;
an early-returning collector does not end resource execution.

Use `PublishResult(TestResult)` to report an observed name, outcome, optional
duration, and optional framework message. `TestOutcome` uses the implicit order
`Failed`, `Passed`, `Skipped`, `Inconclusive`, `Error`, `TimedOut`, `Cancelled`;
its default is `Failed`, and the `Outcome` property remains required.
Only `Passed` and `Skipped` are non-failing. All other outcomes, including
`Inconclusive`, make testing unsuccessful even when the process exits zero.
Published `TimedOut`/`Cancelled` outcomes are ordinary test failures (exit `23`),
not command deadline expiry (`17`) or user cancellation (`130`). They do not
cancel other resources, change the run's deadline, or fabricate unobserved tests.
Resource identity is assigned by the context. Unsuccessful results and collector exceptions fail the
run without discarding earlier results or stopping other tests. Results cannot
be published after a collector returns or is cancelled. Marker-only
`WithTesting()` remains usable without individual-result collection. Containers
must explicitly mount the host output path and configure their in-container
destination; their process identity must have access to the mount.

Interactive runs show a **Tests are running** header, print AppHost, dashboard,
and log locations as append-only labeled lines, stream the annotated
resources' state changes and individual results, and show per-resource result totals
after collection followed by an overall verdict without a duplicate resource table.
The CLI prints the output directory and a clickable `summary.json` path, falling
back to a plain path when terminal hyperlinks are unavailable.

`summary.json` is updated during execution and finalized after shutdown. Its
`schemaVersion: 1` JSON includes `runId`, `outputPath`, `summaryPath`,
`startedAt`, `completedAt`, `cliExitCode`, and the run diagnostic in `error`.
`testResults` is an object keyed by logical resource name. Each entry contains
execution fields (`resourceId`, `state`, `exitCode`, `expectedReplicas`, `outcome`),
`collectorStatus`, `collectorError`, `outputPath`, and nested `testCases` with
`name`, `outcome`, nullable `durationMilliseconds`, and nullable `message`.
Use `testResults[resourceName].outputPath` to find that resource's artifact directory.
Multi-replica resources retain per-instance execution details in `replicas`;
different or unavailable replica exits leave the logical `exitCode` null.
`collectorStatus: "notConfigured"` means no collector is configured; null means
no collector observation is available, not successful collection. Collector
failure retains earlier cases and independently fails the run.

`testSummary` contains the overall `outcome` and `passed`, `failed`, and `skipped`
counts derived only from actual published cases.
Individual outcomes are preserved as `failed`, `passed`, `skipped`, `inconclusive`,
`error`, `timedOut`, or `cancelled`. The `failed` total includes all five
unsuccessful outcomes; `passed` and `skipped` count only their named outcomes.
Text resource summaries use that same failure count and classify only skips as
`other`. No published result is omitted from the aggregate counts.
Resource execution outcomes remain separate from individual test results; an
exit code never fabricates individual test counts. Cancelled and failed
runs retain observed outcomes and mark unfinished resources `incomplete`; an
artifact write failure is reported and cannot turn a failed run into success.

Use `aspire test --keep-alive` to inspect the dashboard after tests finish,
whether they passed or failed. The summary is written and shown once at resource
and collector completion; both the CLI and AppHost remain in the foreground, with supporting
services available until stopped. Tests are not rerun. Ctrl+C performs normal
teardown and returns `130`, preserving resource outcomes in the final file.
AppHost/RPC failures still terminate the session with diagnostics.

Use `aspire test --timeout-seconds 120` to bound the whole command in CI. The
monotonic deadline starts before AppHost discovery/build, includes startup,
resource execution and collectors, and also limits `--keep-alive` inspection.
It does not replace the separate AppHost startup timeout and has no default.
Acceptable values are integers from `1` through `4294967` seconds (the timer's
supported range); invalid values are rejected before creating artifacts.
On expiry, the CLI cancels execution, allows up to five additional seconds for
bounded teardown, and returns `17`. Unfinished runs have
`testSummary.outcome: "timedOut"` and an explicit deadline diagnostic, retaining
published cases and marking still-unfinished execution outcomes and collector
statuses `incomplete`. If inspection expires after
collection completed, the completed `passed`/`failed` outcome and completion time
are preserved while the final file records exit `17` and the timeout diagnostic.
Explicit user cancellation takes precedence and still returns `130`.

Use `aspire test --format json` for a single summary object on stdout, matching
the persisted `summary.json` after shutdown. Diagnostics go to stderr; stdout
contains no interactive header, status lines, tables, or hyperlinks. Unsupported
options produce a failure object with null run/output paths before creating
artifacts. With `--keep-alive --format json`, stdout is emitted once when tests
complete, with `cliExitCode: null` because the CLI is still running. The persisted
file is updated with the final CLI exit code and any inspection/shutdown errors
when the session ends; no second JSON object is emitted.

On Unix, the dedicated test-run directories are created with mode `0700` and
CLI-owned files with mode `0600`. On Windows, directories use protected
current-user-only ACLs and files inherit those permissions, rather than Unix
modes. Unsafe symbolic-link paths and writable Unix ancestors below the trusted
home/temp roots are rejected. Existing dedicated `testruns` permissions are
hardened without changing the Aspire home directory's permissions. These
permissions do not configure files written by test frameworks.

### Resource Management

| Command | Description |
|---------|-------------|
| `start <resource>` | Start a stopped resource. |
| `stop [<resource>]` | Stop a running apphost or the specified resource. |
| `restart <resource>` | Restart a running resource. |
| `wait <resource>... \| --all` | Wait for one or more resources, or every resource, to reach a target status. |
| `command <resource> <command>` | Execute a command on a resource. |

### Monitoring

| Command | Description |
|---------|-------------|
| `describe [<resource>]` | Describe resources in a running apphost. |
| `logs [<resource>]` | Display logs from resources in a running apphost. |
| `otel` | View OpenTelemetry data (logs, spans, traces) from a running apphost. |

### Deployment

| Command | Description |
|---------|-------------|
| `publish` | Generate deployment artifacts for an apphost. |
| `deploy` | Deploy an apphost to its deployment targets. |
| `destroy` | Destroy a previously deployed AppHost environment. |
| `do <step>` | Execute a specific pipeline step and its dependencies. |

### Tools & Configuration

| Command | Description |
|---------|-------------|
| `config` | Manage CLI configuration including feature flags. |
| `secret` | Manage AppHost secrets. |
| `cache` | Manage disk cache for CLI operations. |
| `completions script [<shell>]` | Generate a completion script for Bash, Zsh, Fish, or PowerShell 7+. |
| `doctor` | Diagnose Aspire environment issues and verify setup. |
| `docs` | Browse and search Aspire documentation and API reference from aspire.dev. |
| `agent` | Manage AI agent specific setup. |

### Setting secrets

Set a secret using a masked interactive prompt, a positional value, or an
environment variable already supplied to the CLI process:

```bash
aspire secret set Parameters:api_key
aspire secret set Parameters:api_key example-value
aspire secret set Parameters:api_key --envvar API_KEY
aspire secret set Parameters:api_key --envvar API_KEY --apphost ./AppHost.csproj
aspire secret set Parameters:api_key --envvar API_KEY --environment Production
```

When neither a positional value nor `--envvar` is supplied, the CLI prompts
for the value without displaying it. Empty values are accepted, including at the
prompt. `--non-interactive` requires a positional value or `--envvar` and
never prompts. Canceling the prompt does not initialize or modify the secrets store.

Do not combine a positional value with `--envvar`. An unset source
variable fails without prompting, initializing, or modifying the secrets store.
Environment values are stored verbatim, without trimming or shell expansion.
AppHost discovery works the same for all value sources.
All value sources support `--environment` to select the AppHost environment's
Aspire secrets file; the default environment is `Development`.

`--envvar` keeps the secret value out of the command line, shell history,
and CLI diagnostics. Expanding a shell variable into the positional value does
not provide that protection. The process environment may still be inspectable;
environment-variable input is not a guarantee that the secret cannot be read.

### Updating .NET AppHosts

`aspire update` preserves package-only AppHosts: it updates their
`Aspire.Hosting.AppHost` reference without adding `Aspire.AppHost.Sdk`.
SDK-based AppHosts remain supported, including C#, F#, and Visual Basic project
files and C# file-based AppHosts with an SDK directive.

For non-central package references declared in imported build files, the updater
changes the original declaration rather than adding a duplicate to the AppHost.
Imported SDK versions are updated in place when evaluation identifies one
declaring file, including older SDKs without the SDK-use marker. Inactive SDK
imports in shared build files do not turn package-only AppHosts into SDK projects.
Ambiguous imported declarations require an explicit SDK version
update instead of guessing which shared file to change.
Automatic SDK rewrites are limited to unconditional declarations. Conditional
SDK declarations that cannot be safely classified require an explicit version
edit; source fallback does not guess whether their MSBuild conditions are active.

Explicit channel updates apply confirmed changes without a validation restore.
Use `aspire update --channel <channel> --dry-run` to validate with temporary
NuGet caches instead, without proposing or applying changes. Configuration
conflicts still fail in either mode. Dry runs restore source files from adjacent
backups; leftover backups require separate consent to replace. See the
[update validation details](../../docs/specs/polyglot-integration-restore.md#shared-policy-previews-and-net-persistence).

Validation restore output is saved to the CLI log and displayed when restore
fails. The CLI attempts to remove credentials from package source URLs, but
redaction is best effort, not a security guarantee. Check logs and error
messages for sensitive information before sharing them.

By default, CLI logs are stored under the user's Aspire home. On Unix, the CLI
restricts log files and the log directory to the current user; on Windows, it
relies on inherited filesystem ACLs. Logs remain accessible to processes running
as the same user, and custom `--log-file` locations may have different directory
and ACL properties.

## Configured template sources

Register named local directories or Git repositories in the
CLI's global configuration. Source management is always global; no `--global` flag is needed.

Interactive `aspire new` offers **Search for more templates** only when at least
one valid global template source is configured. Checking availability reads source
definitions only; it does not discover templates or contact remote sources.

```bash
aspire template source add company --path /absolute/path/to/company-templates
aspire template source add examples --repository https://github.com/microsoft/aspire-templates
aspire template source add release --repository https://github.com/microsoft/aspire-templates --ref release/17.0 --path templates
aspire template source remove examples
aspire template source list
aspire template source list --format json
```

This writes the following shape to the global `~/.aspire/aspire.config.json` file:

```json
{
  "templateSources": {
    "company": {
      "path": "/absolute/path/to/company-templates"
    },
    "release": {
      "repository": "https://github.com/microsoft/aspire-templates",
      "ref": "release/17.0",
      "path": "templates"
    }
  }
}
```

Use an absolute path on your platform (for example, `C:\Templates` on Windows).
Local directories and Git repositories can contain one or more .NET template-engine
templates using `.template.config/template.json`, including templates in subdirectories.
Project-level `templateSources` settings are not used.

All sources must use objects; path and URL string shorthands are not accepted.
Source names cannot contain dots, colons, or control characters. Adding a name
that already exists (case-insensitively) fails without overwriting it.
The `templateSources` section and source names are matched case-insensitively, preserving
their existing spelling. Source add/remove fail rather than write without the
global configuration lock.
Source-management commands defer normalization until a validated update under the
target file's lock. Rejected source-management operations leave configuration bytes
unchanged and do not normalize project settings or migrate legacy files at startup.
Existing `config` commands retain their normal startup migration and normalization.

`source list` displays source names and their configured fields in a table.
`--format json` writes only a JSON object keyed by source name to stdout, matching
the global `templateSources` object (without the surrounding `templateSources` property):

```json
{
  "company": {
    "path": "/absolute/path/to/company-templates"
  },
  "release": {
    "repository": "https://github.com/microsoft/aspire-templates",
    "ref": "release/17.0",
    "path": "templates"
  }
}
```

Source-management commands require the modern global `aspire.config.json`.
If only legacy `globalsettings.json` exists, they fail without modifying it.
Run `aspire config info` to perform the existing startup migration, then retry.

Listing sorts sources by name, preserves configured fields without adding defaults,
and includes incomplete source objects so they can be inspected while editing.
No configured sources produces `{}` in JSON mode. Invalid/unreadable global
configuration fails with a nonzero exit code and diagnostics on stderr, not an
empty success result. Startup normalization and legacy-config migration also leave
configuration files untouched when listing. Listing does not scan directories, resolve
Git refs, or clone repositories.

The `repository` value must be an HTTPS or SSH URL, for example
`https://github.com/microsoft/aspire-templates` or
`ssh://git@github.com/microsoft/aspire-templates.git`.
SCP-style addresses such as `git@github.com:owner/repo.git`, other URL schemes,
query strings, and fragments are not accepted. HTTPS URLs must not contain user
information; SSH URLs may contain a username but no password.
Use Git's existing credential helper or SSH authentication rather than storing credentials
in a template source. The CLI must be able to access the repository without an
interactive Git credential prompt.

Use a repository object to select a branch, tag, or full commit SHA with `ref`, or
limit discovery to a repository-relative `path`. Omit `ref` to use the default `HEAD`
and omit `path` to search the repository root (`.`). Paths must stay inside the
repository and must not traverse symbolic links. Git sources use
`repository`, `ref`, and `path`; supplied values must
be nonempty strings.
Unknown source fields are ignored when reading configuration for compatibility
with newer CLI versions. Invalid combinations and edits to unknown fields are
rejected before saving. For stepwise
editing with `aspire config set templateSources.<name>.<field> <value> --global`, incomplete
Git objects are allowed until discovery, but supplied paths are still validated;
`source add` always requires a complete source.

Each search resolves the selected ref to a commit and reuses a cached checkout of
that commit, cloning only when it is not already cached. Multiple paths and refs
resolving to the same repository commit share its checkout. Generation uses the
selected checkout even if the remote subsequently changes. The existing explicit `--template-repository`,
`--template-repository-ref`, and `--template-path` options are unchanged.

Run `aspire new` interactively and select **Search for more templates** beneath the
default templates. Enter text to search template names and descriptions, or leave
it empty to list everything. Matching is case-insensitive, and results show the
source name to distinguish templates with identical names. Duplicate labels within
one source receive numeric suffixes. Select a result to
create a project with the normal local-template parameter prompts.
Search input remains visible while typing but is excluded from prompt diagnostic logs.
Configured templates cannot be combined with `--source`, `--version`, `--channel`,
or `--language`; package/version choices are owned by the template. Supplying any
of these options therefore keeps the picker restricted to built-in templates.

Directories are scanned and repositories are acquired only when searching, not when
displaying help or the default picker. Repository resolution and cloning show progress.
Malformed source configuration fails the command rather than skipping entries.
A source that cannot be read, resolved, authenticated, or cloned produces a warning
without blocking other sources. Cancellation stops the search. You can search again
or return to the default templates without creating project files.
Repeated queries reuse template-engine sessions for local directories and unchanged
Git checkouts, keeping selected template callbacks alive through generation.

## Examples

To initialize an empty C# AppHost without discovering incidental `.sln` or `.slnx` files, run this from the repository root:

```bash
aspire init --file-based --language csharp
```

This creates `apphost.cs` and its supporting configuration in the current directory instead of creating a solution-based AppHost project. `--file-based` requires C#: it reports an error before scaffolding if another language is selected explicitly, configured, or chosen at the language prompt. Omit `--file-based` (or pass `--file-based false`) to use normal non-C# scaffolding. It does not overwrite existing AppHosts or suppress agent setup.

```bash
# Create a new Aspire application
aspire new

# Run the apphost
aspire run

# Start in the background (useful for CI and agent environments)
aspire start --isolated

# Check resource status
aspire describe

# Stream resource state changes
aspire describe --follow

# View logs
aspire logs
aspire logs webapi

# Stop the apphost
aspire stop

# Wait for a resource to be healthy (CI/scripts)
aspire start
aspire wait webapi --timeout 60

# Wait for several resources, or for every resource the AppHost starts
aspire wait webapi cache --timeout 60
aspire wait --all

# Add an integration
aspire add redis

# Diagnose environment issues
aspire doctor

# Search the API reference
aspire docs api search "RunAsEmulator" --language csharp

# Search Aspire documentation
aspire docs search "redis"
```

## Stopping a specific AppHost instance

Use the AppHost PID reported by `aspire ps` (not its launcher CLI PID) to stop one
instance, including an instance outside the current working directory or worktree:

```bash
aspire stop --pid 12345
aspire stop --apphost /absolute/path/AppHost.csproj --pid 12345 --non-interactive --nologo
```

`--pid` requires a positive integer. When combined with `--apphost`, the full
project or file path must match the connected AppHost's path exactly (case-insensitive
on Windows); directories are not searched. A missing instance, path mismatch, or
ambiguous connection fails with a nonzero exit code without selecting another instance.

Instance-targeted stops use only the selected live backchannel and wait for that
AppHost to exit. They do not stop sibling instances of the same project, clean up
orphaned sockets or persistent resources, or fall back to killing process trees.
An unavailable stop RPC or shutdown timeout fails without escalation. `--pid`
cannot be combined with `--all` or `--force`. Without `--pid`, existing project-level
stop behavior is unchanged.

## Waiting for resources to be torn down

By default, `aspire stop` returns once the AppHost process has exited. The AppHost's
resources, such as containers, can still be stopping in the background at that point,
so a start issued right away can find a container with a fixed name still running.
Use `--wait` to return only after the resources that a normal shutdown removes have
been torn down:

```bash
aspire stop --wait
```

With `--wait`, the AppHost tears its resources down before it exits and confirms when
they are gone. This covers the resources that a normal shutdown removes, such as
executables and non-persistent containers. Persistent resources, such as containers
configured with a persistent lifetime, are intentionally kept running by a normal
shutdown, including with `--wait`. To remove them too, add `--force`
(`aspire stop --wait --force`); the command then cleans up the persistent resources
after the AppHost stops and reports when that cleanup completes.

The command waits up to 120 seconds for the teardown confirmation; use
`--timeout <seconds>` to change it (for example, `aspire stop --wait --timeout 300`).
`--timeout` requires `--wait`. The command exits with code 9 if the AppHost's Aspire
version does not support waiting; the AppHost is still stopped. If the wait times out,
the command does not signal the AppHost: it exits with code 17 once the AppHost has
stopped on its own. An AppHost can keep running while another `aspire stop --wait` is
still waiting for the same teardown; the command then leaves it running, does not run
the `--force` cleanup, and exits with code 2. The same applies when the connection to
the AppHost fails, whether before the teardown request is sent or after it may have
reached it, because another `aspire stop --wait` may still be waiting for a teardown:
the command does not signal the AppHost, and it exits with code 2 whether or not the
AppHost stops. Run
`aspire stop` without `--wait` to stop it immediately; an `aspire stop --wait` that is still
waiting then reports that the teardown was not confirmed and exits with code 2. `--wait` can be combined with
`--pid`, `--all`, and `--force`.

### Desktop tray companion (Preview)

The native macOS, Windows, and glibc Linux CLI bundles include the Aspire menu
bar or system tray companion:

```bash
aspire tray start
aspire tray stop
```

`start` starts the companion or restores its existing icon, and returns only after
the native UI is ready and protects its bundle version with its own lease.
`stop` requests and acknowledges graceful companion shutdown; it does not stop
user AppHosts. Both helper invocations have a 30-second deadline.
Cancellation is honored before startup, but once the start helper launches, a
first Ctrl+C waits for its bounded readiness and lease handoff rather than killing
it prematurely. The command then reports the helper's result.

The companion comes from the leased CLI bundle at
`tray/Aspire Tray.app/Contents/MacOS/aspire-tray` on macOS, or
`tray/aspire-tray.exe` alongside `tray/Aspire.ico` on Windows, or
`tray/aspire-tray` alongside `tray/Aspire.png` on Linux. Starting it passes the absolute
invoking CLI executable and the leased version directory; it never copies a
private CLI, searches `PATH`, or falls back to a checkout-relative executable.
The CLI holds its bundle lease until the helper exits, and the native GUI holds
its own lease for its lifetime. If readiness fails, the helper terminates and
waits for its newly launched GUI process before releasing the launcher lease;
an already-running companion is not terminated by a failed start.

These commands are in preview and available on macOS, Windows, and glibc Linux (x64/ARM64).
Starting the companion requires an interactive desktop and
a native CLI, not a managed development build or `dotnet aspire.dll`. A missing
bundle or tray payload fails explicitly; install a platform-matching bundle containing the
companion rather than using a standalone CLI binary.

Linux additionally requires GTK 3, an Ayatana/compatible AppIndicator library,
and a StatusNotifierItem-capable panel. GNOME needs an AppIndicator extension;
Waybar needs its `tray` module enabled. Missing desktop support is reported rather
than installed automatically. See [Linux desktop requirements](../Aspire.Tray/README.md#linux-desktop-support).

Before upgrading from an older preview, quit its running companion using its
**Quit** action. Preview single-instance identifiers have changed, so
`aspire tray stop` in this version does not manage an older preview's instance.

### AppHost snapshot output

`aspire ps --output <default|snapshot>` selects the output mode. The default
preserves existing output. Monitoring tools, including the native tray, can use
`snapshot` with `--follow --format json` for complete AppHost lists, process
identities, aggregate resource health, heartbeats, and typed errors:

```bash
aspire ps --output snapshot --follow --format json --non-interactive --nologo
```

Snapshot discovery is read-only and emits only NDJSON on stdout. Messages include
`version: 1` for compatibility; callers do not select a protocol version.
See the [snapshot output contract](../../docs/specs/cli-output-formats.md#snapshot-output)
for fields, empty snapshots, health values, heartbeats, errors, and limits.

### Experimental native tray stop protocol

The tray's separate, hidden stop mode provides typed, lifetime-guarded results:

```bash
aspire stop --protocol-version 1 --format json --apphost /absolute/path/AppHost.csproj --pid 12345 --started-at 1789250000000 --non-interactive --nologo
```

Pass `--started-at` from the selected row's `processStartTimeUnixMilliseconds`;
do not enable Stop if that value is unavailable. `--started-at` requires
`--protocol-version 1 --format json`; incomplete requests are rejected rather
than falling back to legacy PID-only stopping. This experimental mode uses
protocol-only stdout and does not change ordinary stop behavior. See the
[exact stop contract and outcomes](../../docs/specs/cli-output-formats.md#experimental-exact-stop-response).

## Shell completion

`aspire completions script [bash|fish|pwsh|zsh]` writes a shell script to stdout.
When omitted, the shell is inferred from `SHELL`, falling back to `pwsh` on Windows.
Specify the shell explicitly in installers and profiles: a login shell need not be
the shell currently running. `cmd.exe` and Windows PowerShell are not supported.

The hooks query the CLI's live command model for commands, subcommands, options,
and values with completion sources (including enum values). They do not need
`dotnet-suggest`. Tab requests do not execute commands, launch AppHosts, prefetch
packages, collect telemetry, or write CLI logs or first-use state. Suggestions do
not query running resources or search package feeds.

Bash and Zsh complete the current command after separators and preserve literal
arguments inside single or double quotes. Bash also decodes ANSI-C quotes such as
`$'a\tb'`, including their escape sequences. Input is decoded without evaluating
shell substitutions; accepting a suggestion must not execute its contents.
Settings used for completion are normalized in memory without rewriting the
configuration files.

The examples below assume `aspire` is on PATH. They resolve the active command
on every request, so upgrades and switching install routes do not pin completion
to an old binary. Do not replace it with a versioned npm cache, tool store, or
Homebrew staging path.

### Bash

Enable in the current shell:

```bash
source <(aspire completions script bash)
```

For future interactive shells, add this once to `~/.bashrc`:

```bash
if command -v aspire >/dev/null 2>&1; then
    source <(aspire completions script bash)
fi
```

If you use login shells, ensure the login profile sources `~/.bashrc`.
Remove the block to disable persistent completion; `complete -r aspire` removes
the registration from the current shell.

### Zsh

If you manage Zsh initialization yourself, source the script after `compinit`.
Otherwise, the generated script initializes the completion system, excluding
insecure completion directories rather than prompting during profile loading:

```zsh
source <(aspire completions script zsh)
```

For persistence, add the following once to `${ZDOTDIR:-$HOME}/.zshrc`, after
the existing `compinit` call:

```zsh
if (( $+commands[aspire] )); then
    source <(aspire completions script zsh)
fi
```

Alternatively, save the generated script as `_aspire` in a directory on `fpath`
before calling `compinit`. Remove your source block or `_aspire` file to undo
setup; `compdef -d aspire` removes the current session's registration.

### Fish

Enable in the current shell:

```fish
aspire completions script fish | source
```

For persistence, save the generated file in Fish's user completion directory:

```fish
set -l completion_dir ~/.config/fish/completions
if set -q XDG_CONFIG_HOME
    set completion_dir "$XDG_CONFIG_HOME/fish/completions"
end
mkdir -p "$completion_dir"
aspire completions script fish > "$completion_dir/aspire.fish"
```

Remove that file to undo persistent setup; `complete --erase --command aspire`
and `functions --erase __aspire_complete` remove the current session's registration
and helper.

### PowerShell 7+

Enable in the current session:

```powershell
aspire completions script pwsh | Out-String | Invoke-Expression
```

For persistence, add this once to your chosen PowerShell profile:

```powershell
if (Get-Command aspire -ErrorAction SilentlyContinue) {
    aspire completions script pwsh | Out-String | Invoke-Expression
}
```

`$PROFILE.CurrentUserAllHosts` applies to all PowerShell hosts for the current
user and edition; `$PROFILE` applies only to the current host. Obtain the path
inside **pwsh**, not Windows PowerShell. Create the profile's parent directory
and file if needed, without replacing existing contents. Do not modify a signed
profile or change execution policy to enable completions. Remove the block and
start a new session to undo registration. `-NoProfile` deliberately skips profiles.

### Installation routes

| Route | Completion setup |
|-------|------------------|
| Custom release scripts | Generate a completion file and register it in the supported user's shell. `--skip-completions` / `-SkipCompletions` opts out. Dry-run/WhatIf does not write registration. |
| PR/dogfood scripts | Keep transient installs out of persistent profiles; use the printed activation instructions for the session. |
| WinGet | Portable ZIP installation has no post-install hook. Installation notes point to manual setup above. |
| npm global install | Use the manual setup above. npm lifecycle hooks do not reliably identify the user's shell, can be disabled, and have no uninstall hook. No profile edits occur during npm install. |
| .NET global or `--tool-path` install | Use the manual setup above after putting the tool shim on PATH. `dotnet tool install` has no supported publisher post-install hook. |
| Homebrew cask | Homebrew owns generated Bash/Zsh/Fish scripts and a PowerShell loader. Shell activation remains user-controlled; see below. |

Custom release scripts keep generated files at
`$HOME/.aspire/completions/aspire.{bash,zsh,fish,ps1}`. Bash registration uses
`.bashrc` and the first existing login profile; a newly created `.bash_profile`
also sources `.bashrc`. Zsh registration uses `${ZDOTDIR:-$HOME}/.zshrc`, Fish uses
`${XDG_CONFIG_HOME:-$HOME/.config}/fish/conf.d/aspire-completions.fish`, and PowerShell
uses `$PROFILE.CurrentUserAllHosts`. Entries are marked `Aspire CLI completions`.

`--skip-path` / `-SkipPath` and archive dogfood installs only generate an artifact
under `<CLI-directory>/completions`, with manual activation instructions. The explicitly
selected CLI directory can be outside the user home; artifact writes remain confined
to that directory and reject redirection outside it. A link explicitly selected as
the installation root anchors the boundary at its target; links below that root
cannot redirect artifact writes elsewhere. Package-manager dogfood modes
do not register profiles. Automatic profile writes and persistent user completion
files remain home-confined; redirected/symlinked profiles, elevated installs, unsupported shells,
older PowerShell engines, and signed profiles can require manual setup. `AllSigned`
policy leaves generated PowerShell files untouched as well. Installers report the
reason and do not change execution policy. Older CLIs without the generation command
leave working completion files intact.

Shell functions cannot be installed into a parent process by its child installer.
Open a new shell or explicitly source the generated file to activate registration.
Reinstalling custom scripts updates their generated files without duplicating
registration. Removing the CLI does not remove user-owned profile entries: remove
the Aspire source block and generated completion file as well, without deleting
the rest of your profile. Saved scripts query the current CLI dynamically; regenerate
them when upgrading to a version that changes the shell integration protocol.

Local .NET tools (`dotnet aspire` / `dotnet tool run aspire`) and `npx` / `npm exec`
are different outer commands and are **not** completed by these hooks. A local npm
setup must remain scoped to a session with the intended `node_modules/.bin` on PATH.
Generating a script through a local-tool command does not add `aspire` to the parent
shell or register completion for `dotnet`.

Homebrew uses `etc/bash_completion.d/aspire`, `share/zsh/site-functions/_aspire`,
`share/fish/vendor_completions.d/aspire.fish`, and
`share/pwsh/completions/_aspire.ps1` under `brew --prefix`. Configure your shell's
Homebrew completion paths/loader as described in
[Homebrew's shell completion documentation](https://docs.brew.sh/Shell-Completion).
For PowerShell, explicitly dot-source the generated file in your chosen profile:

```powershell
. (Join-Path (brew --prefix) 'share/pwsh/completions/_aspire.ps1')
```

This PowerShell file is a loader that gets the current script from `aspire` when
sourced. Homebrew installs it as a managed artifact so fresh prefixes do not depend
on the completion generator's sandbox being able to create `share/pwsh`.

Homebrew removes its files on uninstall, but not your profile entry. Its native
completion generator has no completion-specific opt-out; custom installer flags
do not apply to Homebrew. No installer should change machine-wide profiles or
shell execution policies.

## Browser certificate trust configuration

On Linux, the NSS databases used to trust the Aspire development certificate can be configured locally or in the user-level Aspire configuration:

```bash
aspire config set --global certificates.nssDbPaths "firefox=/path/to/firefox/profile:chromium=/path/to/chromium/nssdb"
```

Prefix a path with `firefox=` or `chromium=` to apply the trust settings expected by that browser family.

The `certificates.nssDbPaths` setting takes precedence over the upstream `DOTNET_DEV_CERTS_NSSDB_PATHS` environment variable. When the Aspire setting has no value, the CLI preserves the upstream behavior.

## Diagnostic log policy

On Unix, CLI diagnostic log files use owner-only read/write permissions (`0600`), including when an existing log file is reused. The dedicated Aspire logs directory uses owner-only access (`0700`), repairing permissions if it already exists. Newly created custom log directories also use `0700`; existing custom parent directories and Windows file permission behavior are unchanged.

The dedicated Aspire logs directory is `logs` under the Aspire home directory. For script, local-hive, and PR installations, that is the installation prefix, even when `ASPIRE_HOME` is set. Otherwise it is `ASPIRE_HOME` when set, or `~/.aspire`. Automatic logs use the names `cli_<yyyyMMddTHHmmss>_<8 hex>.log` and `cli_<yyyyMMddTHHmmssfff>_detach-child_<32 hex>.log`. Retention keeps about 1,000 eligible automatic logs. When a writer closes a retained log, Aspire creates a matching completion marker under `cli/log-retention/completed` in the same Aspire home. Marked logs are immediately eligible. For unmarked logs, including legacy and crash logs, both the last-write time and any valid timestamp in the generated filename must be at least a week old. This protects a recent log if its last-write time is backdated. The one-week cutoff is a heuristic that avoids relying on process IDs, but a quiet detached session could still be active after a week without writes.

Commands whose automatic logs are retained by policy run a cancellable background sweep. One-shot commands that may discard their log skip startup pruning. If no startup sweep ran and Aspire retains an automatic log or couldn't open it, Aspire runs a final sweep after closing any writer and attempting to mark the retained log complete. The final sweep has a one-second budget for starting new filesystem work; in-flight work finishes before exit. Successfully discarded one-shot logs do not trigger cleanup.

A sweep examines at most 50,000 automatic logs and 50,000 completion markers, and stops early once it finds enough eligible logs to keep 1,000 and delete up to 10,000, so its cost stays bounded in very large directories. A log whose marker isn't examined is treated as unmarked for that sweep. Markers whose logs were deleted elsewhere are removed only by a sweep that examines every log. Generated names start with a UTC timestamp, so on filesystems that list files in name order, such as NTFS, the oldest logs are found and deleted first. On other filesystems, a sweep can delete a log while an older one remains, but a log is only deleted when at least 1,000 newer eligible logs were found. A sweep that runs out of time during the scan makes no deletions, and a batch of undeletable oldest logs can prevent progress. Concurrent sweeps use `cli/log-retention/prune.lock`; when another sweep holds the lock, cleanup is skipped. `aspire cache clear` performs its own cleanup, preserving the lock file and markers for logs it could not delete, as well as unrelated files in the marker directory. It also clears the unreachable AppHost socket markers under `cli/log-retention`, so the next run that reports such a socket keeps its log.

Custom `--log-file` targets are not subject to automatic pruning. Neither the supplied path nor its resolved location may be at or under the Aspire home's `logs` or `cli` directories. On Windows, use a regular filesystem path, such as a drive or UNC path. Aspire opens a custom target only after successfully binding and validating that option. If a filename starts with a dash, use an inline value on the command line (such as `--log-file=--nologo`) or qualify the path (such as `--log-file ./--nologo`). Configuration and parse failures, including rejected custom log paths, use an automatic log instead. For a detached child, that log uses the parent's validated generated path.

Automatic logs are kept by default. The CLI decides whether to delete a log after the command and its teardown complete successfully. Only one-shot queries opt in: `aspire ps`, `aspire describe`, `aspire ls`, `aspire --version`, and the tooling commands `aspire config info` and `aspire extension get-apphosts`. The log is kept when the command:

* fails, is cancelled, or has a parse error, including unrecognized arguments
* logs a warning, an error, or an exception
* shows a warning or an error, including during startup
* stops an orphaned AppHost
* removes a stale socket left by an older AppHost version, or is the first run whose removal attempt fails
* is the first run that cannot connect to an AppHost that may still be running (best-effort: runs that report the same AppHost at the same moment can each keep their log, and every such run keeps its log when the CLI can't record the report under the logs directory)
* runs in `--follow` mode
* fails while shutting down
* is run with `--debug`, `--log-level`, `--log-file`, or `--capture-profile`

Diagnostic logs can contain sensitive data, including dashboard login URLs captured from AppHost output. Review logs before sharing them.

## Additional documentation

* [CLI output formats](../../docs/specs/cli-output-formats.md)
* https://aspire.dev
* https://learn.microsoft.com/microsoft/aspire

## Feedback & contributing

https://github.com/microsoft/aspire
