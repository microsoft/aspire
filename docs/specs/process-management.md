# Child process management

Aspire's CLI and AppHost server use a source-shared process implementation for launch, output forwarding, exit observation, cancellation, and disposal. Lifetime policy determines whether an execution owns only an ordinary child, contains a runtime and its workers, or preserves the special AppHost/DCP cleanup relationship.

This document describes process management, not integration discovery, RPC recovery, or the lifetime of resources created through the hosting model. Integration-specific behavior is documented in [Polyglot integrations](polyglot-integrations.md).

## Lifetime policies

| Policy | Intended use | Behavior |
| --- | --- | --- |
| `CallerManaged` | Ordinary commands whose ownership is managed by their caller | Launches the command directly. Cancellation and disposal use the shared shutdown implementation, but natural root exit does not establish that all descendants have exited. |
| `OwnedTree` | Helpers, primary guest-language runtimes, integration hosts, and integration package installation | Launches a guardian that contains the runtime and its workers. Owner death, natural runtime exit, cancellation, and disposal retire the contained scope. Successful full completion requires containment cleanup. |
| `AppHost` | .NET AppHosts and AppHost servers | Preserves existing console, Windows breakaway-job, and cooperative owner-watchdog behavior so DCP can finish resource cleanup. Does not add an owned-tree guardian. |

The `KillOnParentExit` option selects `OwnedTree` unless the caller explicitly selects `AppHost`. It is not just a Windows option for ordinary owned children.

Detachment is a separate launch option. Detached CLI children intentionally survive their launcher, have null standard handles, and are not guardian-owned. `Detached` and `OwnedTree` cannot be combined. Callers must retain or relinquish the execution according to their intended lifetime rather than disposing it while expecting the child to remain running.

Do not make every subprocess `OwnedTree`. Build servers can intentionally outlive a command, AppHosts need DCP breakaway, and detached launches explicitly have different ownership semantics.

## Components and ownership

The types under [`src/Shared`](../../src/Shared) are compiled into the CLI, RemoteHost, Aspire.Hosting, and the .NET watch host (`Aspire.Hosting.Dotnet.WatchHost`). They share source and behavior, not a single object or process. Every host creates children through the same `IChildProcessFactory` shape and `ChildProcessOptions` record; hosts differ only in the launch policy their factory applies. Aspire.Dashboard also compiles `IChildProcess`, `ChildProcess`, `ChildProcessOptions`, and `ProcessSupervisor`, but not the factory: its only `ChildProcess` is the internal-environment probe in the shared telemetry code, which constructs a `CallerManaged` `ChildProcess` directly.

| Component | Responsibility |
| --- | --- |
| `IChildProcess` / `ChildProcess` | Lazy OS launch, process identity, output pumps, root/full exit waits, shutdown, containment verification, and handle disposal. |
| `ChildProcessOptions` / `ChildProcessLifetime` | Lifetime policy, per-stream line or data output callbacks, standard input, environment filtering and overrides, console and parent-exit launch options, graceful-shutdown callbacks, deadlines, clock, and guardian launch construction. Hosts derive records from it for host-specific settings. |
| `IChildProcessFactory` / `ChildProcessFactory` | Injectable creation boundary for every host. `ChildProcessFactory` copies the caller's command and environment, then applies launch mode from the options so every child is spawned the same way. Console isolation and Windows parent-exit jobs require .NET 11. |
| `CliChildProcessFactory` | CLI implementation of `IChildProcessFactory`. Strips CLI identity variables, redacts forwarded AppHost arguments in logs, hides child windows, and pins UTF-8 output decoding before delegating to `ChildProcessFactory`. |
| `HostingChildProcessFactory` | Aspire.Hosting implementation of `IChildProcessFactory`. Enforces `CallerManaged` without `KillOnParentExit` before delegating to `ChildProcessFactory`, because user AppHost entry points do not host `ProcessSupervisor`. |
| `DotNetCliOptions` / `WithGracefulShutdown` | CLI policy adaptation. `DotNetCliOptions` derives from `ChildProcessOptions` to add the `dotnet` command-line choices made by `DotNetCliRunner`. `WithGracefulShutdown` connects the graceful-shutdown callbacks to the command-wide window and process-tree signaler; it does not implement another shutdown ladder. |
| `ProcessScope` | Holds an `IChildProcess` and its root-exit task for a supervising owner. Delegates full completion and disposal to the execution without adding termination policy. |
| `ProcessSupervisor` | Runs in a separate guardian process, establishes OS containment, launches the runtime, watches the owner, forwards graceful signals, and hands off runtime completion status. |
| `ParentProcessLivenessMonitor` / `ProcessStartTimeHelper` | Detects owner death using PID plus stable start identity rather than PID alone. |
| `ProcessSupervisorLogger` | Writes synchronously flushed guardian diagnostic records and forwards them to the owner's `ILogger` without losing severity. |
| `ProcessStartInfoHelper` | Formats executable arguments, including Windows batch shims and the .NET Framework argument-quoting path. |

CLI layout helpers use `LayoutProcessRunner`. `GuestRuntime` supplies its injected process factory to `ProcessGuestLauncher`, and integration package installation in `GuestAppHostProject` uses the same factory. RemoteHost's `IntegrationHostProcessLauncher` supplies the raw runtime command to `ChildProcessFactory` with `OwnedTree`, then retains the started execution in a `ProcessScope`.

Aspire.Hosting registers `HostingChildProcessFactory` as its `IChildProcessFactory`. Pipeline output capture runs Git through `RunAndCaptureTextAsync`, which uses the raw data callbacks and exact standard input so NUL-delimited records, line endings, and hashed input bytes are preserved. A zero exit fails with an I/O error when the input was not fully written; a nonzero exit returns the child's diagnostics. Capture does not require output to reach EOF: a descendant such as a Git filter's background job can hold an inherited pipe past the drain budget, but Git's own output is complete once it exits. Because a canceled capture returns no output, it sets `CanceledOutputDrainIdleTimeout` to zero so such a descendant does not delay cancellation. Hosting children stay `CallerManaged`: `OwnedTree` requires the owner's entry point to reenter `ProcessSupervisor`, and an AppHost's entry point belongs to the user.

The watch host's `server` command ([`ServerHost`](../../src/Aspire.Hosting.Dotnet.WatchHost/ServerHost.cs)) supplies the .NET watcher's command to an injected `ChildProcessFactory` with `OwnedTree`. Its guardian start-info hook reenters the watch host DLL through `dotnet exec --roll-forward Major`, because reentry keeps only the application's arguments and a global `DOTNET_ROLL_FORWARD` would otherwise override the host's roll-forward policy, and decodes the watcher's output as UTF-8. The watch host supplies its own completion path, next to its cleanup marker in the caller's private run directory (or in a private temporary directory when no marker is requested), so it can tell the watcher's exit code from a guardian that never reported one (exit code 69). While the watcher's standard input is redirected, a stop signal doesn't make it stop the services it launched (with web projects it ignores the signal; otherwise it exits without stopping them; [dotnet/sdk#57561](https://github.com/dotnet/sdk/issues/57561)), so on a stop request the watch host sends it none: it allows a grace period, ends the contained tree through the shared shutdown path, and writes the cleanup marker that its caller waits for only after disposal has verified the cleanup. On Windows, DCP's stop request is a console control event that reaches every process attached to the watch host's console or in its process group, so the watch host starts the guardian with `CreateNoWindow`, which owned-tree launch preserves: the guardian, the watcher, and the services share a hidden console of their own, and only the watch host receives the event. Otherwise a watcher without web projects would exit on it, and the guardian's job would end the services before the grace period. On Windows, where disposal waits only for the guardian while its kill-on-close job is still terminating the rest of the tree, the watch host joins a job object of its own before starting the guardian, purely to keep track of the processes of the tree (the guardian's job nests under it), and also waits, within the termination timeout, until every process in that job other than the watch host has exited. When cleanup cannot be verified, it writes no marker and exits with 71. It starts nothing when its marker already exists (exit code 64), because an earlier server's marker would otherwise confirm a cleanup that has not happened. The contract is documented in [`DotnetWatchHostProtocol`](../../src/Shared/DotnetWatch/DotnetWatchHostProtocol.cs).

Factories configure executions without starting them. This matters for extension-managed launches, which inspect command and environment metadata without starting a CLI-owned process. Guardian wrapping happens only inside `ChildProcess.StartAsync`, so constructing an execution does not allocate a guardian or orphan a runtime.

## Owned-tree launch and containment

1. The caller provides the runtime command and selects `OwnedTree`.
2. `ChildProcess.StartAsync` prepares a private completion path and calls `ProcessSupervisor.CreateStartInfo`. The guardian reenters the owner's executable; managed launches preserve the application DLL when reentering through `dotnet`.
3. The guardian receives the runtime command through a private environment handoff, preserving both raw `Arguments` and `ArgumentList`. The handoff also carries owner identity, completion path, and termination timeout.
4. Before launching the runtime, the guardian establishes an isolated Unix session/process group or enrolls itself in a Windows job.
5. The guardian launches the runtime using its own `ChildProcess` with `CallerManaged`. This avoids recursively creating guardians. The runtime inherits the guardian's output pipes and containment.
6. The guardian watches runtime exit and owner liveness independently of user code. Its private handoff variables are removed from the runtime's environment.

The guardian removes the normal CLI watchdog identity from its environment. A competing cooperative watchdog must not terminate it before it reaps descendants.

### Unix

The guardian establishes a new session/process group before spawning the runtime. Group membership survives runtime exit and descendant reparenting, unlike ancestry-based tree traversal. The guardian and the owning `ChildProcess` can therefore terminate workers after their original root has exited.

On retirement the guardian kills its group, including itself. If the guardian has already died, the owner still terminates and verifies the group. Startup cleanup also covers the interval before the guardian has established its group: the owner kills the root, then checks group cleanup again.

### Windows

The guardian enrolls itself in a non-breakaway, kill-on-close job before starting the runtime. Workers inherit the job. Closing the guardian's job handle, including on guardian death, causes the OS to terminate the contained processes.

Owned-tree launch preserves the caller's `CreateNoWindow` choice and restricts inherited handles. AppHost launches retain their separate breakaway policy; placing them inside a non-breakaway guardian job would prevent DCP from finishing container cleanup.

Containment is a lifecycle boundary, not a sandbox against hostile code. Workers must not deliberately escape their group or job.

## Exit observation and completion

`WaitForRootExitAsync` observes the directly launched OS process without waiting for inherited pipes to close. For an owned execution that process is the guardian, and `ProcessId` identifies the guardian, not the runtime. Supervisors use this early signal to begin recovery; it is not a substitute for verified cleanup.

`WaitForExitAsync` observes exit, verifies owned containment, and drains trailing output within the output-drain budget. Callers must await full completion or dispose the execution before treating its scope as retired.

The guardian writes the runtime's exit code to the private completion path before cleanup. This is necessary on Unix because group termination kills the guardian: its OS exit code is not the runtime's result. `ChildProcess` reads the runtime result while still requiring containment cleanup. A guardian that exits successfully without reporting command completion is an error, not a successful command.

The default completion directory is securely created on start and deleted on disposal, including failed launches. A caller-supplied completion path remains caller-owned.

Integration package installation succeeds only after command completion and cleanup have both been verified. Installation is a CLI restore operation; integration-host recovery does not reinstall dependencies.

## Launcher watchdogs for long-running commands

Streaming CLI commands (`aspire ps --follow`, `aspire describe --follow`) are spawned as child processes by a host such as the VS Code extension. A host that is force-killed never runs its own cleanup, and an idle follower never writes to its stdout pipe, so it never notices the broken pipe and would wait forever. `LauncherWatchdog` covers that case by watching the launcher and cancelling the command when the launcher disappears.

The launcher supplies its identity through environment variables (see `getCliParentWatchdogEnvironment()` in the extension):

| Variable | Value |
| --- | --- |
| `ASPIRE_CLI_PARENT_PID` | The launcher's process ID. Required. |
| `ASPIRE_CLI_PARENT_STARTED` | Start time in whole Unix seconds, compared against `Process.StartTime` with a one-second tolerance. Used on macOS and Windows. |
| `ASPIRE_CLI_PARENT_STARTED_STABLE` | Start time in the `ProcessStartTimeHelper.TryGetProcessStartTime` domain, in milliseconds. Takes precedence over the variable above. Used on Linux, where the value counts from boot. |

The start time guards against PID reuse, and a mismatch is treated as a dead launcher. A launcher that cannot read the OS value must omit it rather than estimate it; the PID is then watched alone. When `ASPIRE_CLI_PARENT_PID` is missing or invalid, as in an interactive invocation, no monitor is created and only the caller's own cancellation ends the command.

### Arm the watchdog before any awaited setup

A command must not arm the watchdog from inside its own execution. Connection resolution, the RPC handshake, and the initial state load can each stall on an unresponsive AppHost; a follower stuck in one of those awaits never reaches a later watchdog and is orphaned again. This ordering is enforced structurally rather than by convention:

- A command opts in by overriding `RunsUnderLauncherWatchdog(ParseResult)` on `BaseCommand`.
- `BaseCommand` calls `LauncherWatchdog.StartScope` **before** `ExecuteAsync` and replaces the invocation token with the scope's token. Command code therefore never holds an unwatched token.
- `LauncherWatchdogScope` owns both the linked `CancellationTokenSource` and the monitor, so the token and the monitor are created together. By convention `BaseCommand` is the only caller of `StartScope`; the compiler does not enforce this.

### Teardown

The watchdog tears down in two stages, mirroring `aspire-managed`:

1. Cancel the scope token so cooperative awaits unwind.
2. After the grace period, force-exit with code 124 for operations that ignore cancellation. Disposing the scope disarms this stage, except while a cancellation callback is still blocked: disposal waits for that callback, so only the force-exit can end the wait. The CLI exits through the `IProcessExit` service, so tests that run commands in-process can replace it, and both the poll and the grace period use the injected `TimeProvider`.

A launcher-triggered cancellation is a normal end of stream: `BaseCommand` maps it to a successful exit, and commands must not report it as a failure. The scope token is linked to the caller's token, so `BaseCommand` checks `LauncherWatchdogScope.LauncherExited` rather than the token.

The caller's own cancellation stays distinct from launcher loss, which never prints the cancellation message. The outcome of the caller's cancellation depends on how far the command got. During `describe --follow` setup (connection resolution and the initial snapshot load) it produces the cancelled exit code and message. Once streaming has started, both follow commands treat it as the normal end of the stream and return success, and `BaseCommand` prints the message only if the command takes longer than 200 ms to unwind.

Commands that need to stop background work (for example `ps --follow` stopping its watcher) cancel their own linked token source. `BaseCommand` alone disposes the scope, so the force-exit backstop stays armed until the command has unwound.

## Cancellation and disposal

`ChildProcess` owns the common shutdown implementation for both cancellation and disposal:

1. If the caller supplies an enabled graceful window and signaler, signal and exit observation run concurrently within that window.
2. If graceful exit does not finish in time, terminate the process tree and bound exit observation by the termination timeout. Windows `AppHost` executions configured with `KillEntireProcessTreeOnCancel = false` terminate only the root so DCP can finish resource cleanup. `OwnedTree` escalation always terminates the full tree.
3. For owned executions, retire and verify containment even if the root already exited.
4. Drain output and release process handles. Disposal is idempotent.

Without a graceful window, cleanup goes directly to the force-kill path. Force-tree cleanup does **not** send a courtesy signal first: the root could exit and reparent workers before the subsequent tree walk. Root-only Unix cleanup retains its courtesy signal.

On Unix, the guardian forwards graceful signals to the runtime while remaining alive to perform containment cleanup. On Windows, console events reach the guardian and runtime; the guardian suppresses its own early console-event exit so runtime cleanup can proceed.

Termination and group-disappearance phases are bounded. `ChildProcessOptions` defaults to five seconds for termination and five seconds of output-drain inactivity; callers can supply different values and a `TimeProvider`. The CLI supplies its shared command-wide graceful-shutdown window rather than allocating a new grace period for every child.

When a pipeline command or `aspire run --capture-profile` loses the backchannel before the AppHost acknowledges a stop, the AppHost is usually already exiting, so the CLI waits a bounded time for the run to complete. The budget covers five seconds for the AppHost to exit plus the default termination and output-drain windows, so trailing output and AppHost server teardown do not turn a known exit into a timeout. If the run still has not completed, the CLI reports a lost connection, cancels the launch, and gives teardown a bounded wait. If `--list-steps` already failed, the inspection error remains primary and any shutdown failure is logged.

Cleanup failures are logged and propagated. Cancellation plus failed termination preserves both errors. Launch owners preserve an operation failure together with a cleanup failure rather than losing one during disposal. Recovery must not start a replacement while cleanup of the previous scope is unverified.

## Output and diagnostics

Children never inherit their owner's input. By default they receive null input or an immediately closed redirected input writer, so package-manager lifecycle scripts see EOF rather than inheriting a terminal and blocking. A caller can instead supply an exact byte payload through `StandardInput`. It is written concurrently with output reads, without an added newline, and then closed. After the root exits, a pending write gets the output-drain budget before it is cancelled; caller cancellation ends that grace early. Delivery is best effort by default: a successful write only reaches the pipe buffer, so whether a child that ignores its input causes a write failure depends on payload size and timing. Callers that need to detect incomplete writes can set `RequireStandardInputWrite`. In that mode, `WaitForExitAsync` reports an I/O error after draining output if the child exits successfully but writing stdin failed. A nonzero exit still returns the child's exit code. Owned trees do not accept input because the guardian gives the runtime empty input.

Output pumps read stdout and stderr concurrently. Each stream is read either as lines or as data: `StandardOutputDataCallback` and `StandardErrorDataCallback` receive the bytes exactly as written, in unframed chunks that are valid only during the callback. Callbacks across both streams run one at a time, whichever mode each stream uses. An owned tree's stderr must be read as lines because it carries the guardian's diagnostic records. Root-exit observation is separate from output drain because a surviving descendant can hold inherited pipes open. When the drain budget is spent, disposal stops admitting callbacks, cancels the pumps, and closes the parent's ends of the pipes. An admitted callback that outlasts the termination timeout can complete after disposal; the timeout is logged.

Output drain after exit is bounded in both modes: an idle budget that progressing output resets, and a 30-second total deadline. After the caller cancels a wait, or when disposal stops a child that is still running, the drain uses `CanceledOutputDrainIdleTimeout` instead. It defaults to the regular idle budget, so the child gets its full grace period to deliver trailing output; a caller that discards output on cancellation can set it to zero to stop reading immediately. A throwing consumer callback does not stop the pump and back-pressure the runtime; its failure is logged during drain. Exhausting either budget produces a warning rather than an unbounded wait, and disposal then discards whatever remains unread. Typically that is output a surviving descendant writes after the root exits, but callbacks too slow to consume the root's buffered output within the total deadline also lose the rest of that output.

The npm CLI update lookup uses `OwnedTree`, limits captured stdout before splitting it into lines, and drains stderr without decoding or logging it. It rejects partial or oversized stdout rather than parsing a potentially valid-looking prefix. These capture modes are `StandardOutputCharacterLimit`, which applies only when stdout is read as lines, and `DiscardStandardError`, which cannot be combined with either stderr callback; `HasDrainedOutput` reports whether the output reached EOF within them.

Local Git discovery limits post-exit output drain waits, including retries for a backlogged thread pool, without imposing a deadline on Git itself. A starved pool can delay return, but the drain does not get a fresh budget once it can run again. Only stdout that reached EOF is used for discovery; incomplete stdout falls back to filesystem scanning, while an open stderr pipe does not discard complete stdout.

The guardian starts before normal application logging is initialized. `ProcessSupervisorLogger` writes single-line JSON records to inherited stderr with a reserved prefix, original severity, supervisor PID, and escaped exception text. It flushes synchronously because Unix group cleanup terminates the guardian itself.

The owner forwards valid records through `ILogger`. Startup and successful completion are informational; nonzero runtime completion and owner death are warnings; supervisor failures are errors. Ordinary runtime stderr remains separate. Malformed prefixed records produce a warning and preserve the original stderr line. These records are intentional diagnostic transport, not unstructured debugging console output.

## Command construction and testability

Callers pass raw runtime commands to injected factories rather than manually wrapping them in a guardian. `GuestRuntime` and scaffolding use the supplied `IChildProcessFactory` instead of creating a private factory. This keeps launch policy consistent and allows tests to substitute the creation boundary.

Windows `.cmd` and `.bat` commands still require `cmd.exe`. `ProcessStartInfoHelper` preserves empty arguments, quoted values, shell metacharacters, literal percent/exclamation text, and trailing backslashes. Guardian handoff preserves the formatter's raw command line rather than reconstructing it from `ArgumentList`.

Real-process tests under [`tests/Shared/Processes`](../../tests/Shared/Processes) exercise natural root exit, worker cleanup, cancellation, disposal, graceful forwarding, escalation, exit-code handoff, diagnostics, and Windows guardian-to-batch-to-final-child argument preservation. CLI adapter tests cover option propagation and real guardian console signaling. [`IntegrationHostLifetimeTests`](../../tests/Aspire.Cli.EndToEnd.Tests/IntegrationHostLifetimeTests.cs) exercises crashes, stalls, recovery, and cleanup through actual CLI runs.

MTP test executables cannot be blindly reentered as guardians: that would recursively run the tests. Shared fixtures reenter a minimal host compiled from production shared source, while CLI guardian tests reenter the actual CLI. They substitute the entry executable without replacing command handoff or OS containment. The watch host's `ServerHostTests` start the actual watch host, so its guardian reenters it unchanged.

When adding a launch path, choose its lifetime explicitly, reuse the injected factory, retain ownership until full completion or disposal, and verify actual child/worker identities in lifecycle tests. A root-exit assertion alone does not prove that an owned scope has been cleaned up.
