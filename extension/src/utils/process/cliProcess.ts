import { ChildProcessWithoutNullStreams, execFile, spawn } from "child_process";
import * as fs from "fs";
import { EnvVar } from "../../dcp/types";
import { extensionLogOutputChannel } from "../../utils/logging";
import { AspireTerminalProvider } from "../../utils/AspireTerminalProvider";
import { CmdShimSpawnCommand, getCmdShimSpawnCommand, shouldWrapWithCmd } from "../../utils/cmdShim";
import * as readline from 'readline';
import * as vscode from 'vscode';
import { EnvironmentVariables } from "../../utils/environment";
import { normalizeCliSpawnPaths } from "../../utils/paths/windowsDriveLetter";

const processShutdownGracePeriodMs = 5_000;
const processShutdownConfirmationIntervalMs = 50;
const windowsForcedTaskkillCloseReserveMs = 250;
const windowsForcedTaskkillTotalReserveMs = 1_250;
const windowsTaskkillProcessNotFoundExitCode = 128;
const managedPosixProcessGroups = new WeakSet<ChildProcessWithoutNullStreams>();
const cliProcessSpawned = new vscode.EventEmitter<CliProcessSpawnEvent>();

// Cached OS process creation time (Unix milliseconds) for this extension host on macOS and Windows.
// Resolved once because every CLI spawn stamps it into the child environment; `undefined` means it is not
// resolved yet or could not be read. Linux reads /proc on demand instead.
let currentProcessStartTimeUnixMilliseconds: number | undefined;
let startTimeLookup: Promise<void> | undefined;

export interface CliProcessSpawnEvent {
    readonly childProcess: ChildProcessWithoutNullStreams;
    readonly args: readonly string[];
}

export const onDidSpawnCliProcess = cliProcessSpawned.event;

export interface SpawnProcessOptions {
    stdoutCallback?: (data: string) => void;
    stderrCallback?: (data: string) => void;
    processExitCallback?: (code: number | null) => void;
    exitCallback?: (code: number | null) => void;
    errorCallback?: (error: Error) => void;
    lineCallback?: (line: string) => void;
    env?: EnvVar[];
    workingDirectory?: string;
    debugSessionId?: string,
    noDebug?: boolean;
    noExtensionVariables?: boolean;
    createProcessGroup?: boolean;
}

export type CliSpawnCommand = CmdShimSpawnCommand;

export function getCliSpawnCommand(command: string, args?: string[]): CliSpawnCommand {
    if (shouldWrapWithCmd(command)) {
        return getCmdShimSpawnCommand(command, args ?? []);
    }

    return { command, args: args ?? [] };
}

export function getCliSpawnDiagnostics(command: string, args: string[] | undefined, workingDirectory: string, noDebug: boolean | undefined, debugSessionId: string | undefined, env: Record<string, string | undefined>): string {
    const startupTimeout = getEnvironmentValue(env, EnvironmentVariables.ASPIRE_CLI_START_TIMEOUT);
    return `Spawning Aspire CLI process: ${[command, ...redactCliArgsForLogging(args)].join(' ')}; cwd=${workingDirectory}; noDebug=${noDebug}; debugSessionId=${debugSessionId}; ${EnvironmentVariables.ASPIRE_CLI_START_TIMEOUT}=${startupTimeout}`;
}

export function mergeCliSpawnEnvironment(env: Record<string, string | undefined>, envVars?: EnvVar[]): void {
    if (!envVars) {
        return;
    }

    if (envVars.some(e => e.name === EnvironmentVariables.ASPIRE_CLI_PARENT_PID)) {
        removeInheritedCliParentStartTimes(env);
    }

    for (const e of envVars) {
        if (process.platform === 'win32') {
            const incomingKey = e.name.toLowerCase();
            const existingKeys = Object.keys(env).filter(key => key.toLowerCase() === incomingKey && key !== e.name);
            for (const key of existingKeys) {
                delete env[key];
            }
        }

        env[e.name] = e.value;
    }
}

/**
 * Drops launcher start times inherited from the extension host's own environment before a new launcher
 * identity is stamped. They describe another process: left in place, one would be paired with the new
 * PID when no start time is sent, and an inherited `_STABLE` value would take precedence over a fresh
 * `ASPIRE_CLI_PARENT_STARTED`. Either way the CLI would treat a healthy launcher as dead and exit.
 */
function removeInheritedCliParentStartTimes(env: Record<string, string | undefined>): void {
    // Environment variable names are case-insensitive on Windows, but this plain object is not.
    const normalize = (name: string) => process.platform === 'win32' ? name.toUpperCase() : name;
    const startTimeNames = new Set<string>([
        EnvironmentVariables.ASPIRE_CLI_PARENT_STARTED,
        EnvironmentVariables.ASPIRE_CLI_PARENT_STARTED_STABLE,
    ]);

    for (const key of Object.keys(env)) {
        if (startTimeNames.has(normalize(key))) {
            delete env[key];
        }
    }
}

/**
 * Environment that lets a long-running CLI command (`aspire ps --follow`, `aspire describe --follow`)
 * watch the extension host and exit when the host disappears.
 *
 * Without it, a force-killed extension host (which never runs `deactivate`) leaves the CLI running as
 * an orphan, and an idle `--follow` command never writes to its broken stdout pipe, so it never
 * discovers that nobody is reading. On Windows the tracked child is the `cmd.exe` shim rather than the
 * CLI itself, so the extension cannot reliably kill that grandchild from its side.
 *
 * The start time lets the CLI reject a recycled PID, and the CLI treats a mismatch as a dead launcher.
 * It must therefore be the value the CLI itself would read for this process, in the clock domain named
 * by the variable that carries it:
 * - Linux: `ASPIRE_CLI_PARENT_STARTED_STABLE`, milliseconds since boot from `/proc/self/stat`.
 * - macOS and Windows: `ASPIRE_CLI_PARENT_STARTED`, whole Unix seconds of the OS creation time.
 *
 * When the OS value is unavailable no start time is sent and the CLI watches the PID alone. A weaker
 * PID-reuse guard is preferable to an estimate such as `Date.now() - process.uptime() * 1000`, which
 * drifts across wall-clock steps and suspend/resume and would make the CLI exit under a healthy host.
 */
export function getCliParentWatchdogEnvironment(): EnvVar[] {
    if (process.platform === 'linux') {
        return buildCliParentWatchdogEnvironment(process.pid, process.platform, readLinuxProcessStartTimeMillisecondsSinceBoot());
    }

    if (currentProcessStartTimeUnixMilliseconds === undefined) {
        // Kick off the lookup in case activation did not, so later spawns carry the start time.
        void warmCurrentProcessStartTime();
    }

    return buildCliParentWatchdogEnvironment(process.pid, process.platform, currentProcessStartTimeUnixMilliseconds);
}

/**
 * Formats a launcher identity for the CLI. `startTimeMilliseconds` counts from boot on Linux and from the
 * Unix epoch elsewhere, and is `undefined` when the OS value is unavailable.
 *
 * Exported for tests: the OS lookup runs an external command that can fail on a constrained machine, and
 * only one platform's lookup can run on any given machine.
 */
export function buildCliParentWatchdogEnvironment(processId: number, platform: NodeJS.Platform, startTimeMilliseconds: number | undefined): EnvVar[] {
    const environment: EnvVar[] = [
        { name: EnvironmentVariables.ASPIRE_CLI_PARENT_PID, value: String(processId) },
    ];

    if (startTimeMilliseconds === undefined) {
        return environment;
    }

    if (platform === 'linux') {
        environment.push({ name: EnvironmentVariables.ASPIRE_CLI_PARENT_STARTED_STABLE, value: String(startTimeMilliseconds) });
    } else {
        // Truncate, matching the CLI's DateTimeOffset.ToUnixTimeSeconds(). Rounding up would use up the
        // whole one-second identity tolerance before any real clock jitter.
        environment.push({ name: EnvironmentVariables.ASPIRE_CLI_PARENT_STARTED, value: String(Math.floor(startTimeMilliseconds / 1000)) });
    }

    return environment;
}

/**
 * Resolves and caches the OS process creation time on macOS and Windows ahead of the first CLI spawn.
 * Safe to call repeatedly: the lookup is started at most once, and a failed lookup is not retried so a
 * broken platform command cannot spawn a process on every CLI launch. It runs an external command
 * asynchronously because blocking the extension host would stall every CLI spawn.
 *
 * Sources mirror the CLI's `Process.StartTime`:
 * - macOS: `ps -o lstart=`.
 * - Windows: `Win32_Process.CreationDate`, since Node exposes no creation time there. This is a
 *   different API from the `GetProcessTimes` behind `Process.StartTime`; the CLI's one-second identity
 *   tolerance absorbs the difference.
 */
export function warmCurrentProcessStartTime(): Promise<void> {
    startTimeLookup ??= resolveCurrentProcessStartTimeUnixMilliseconds()
        .then(startTime => {
            currentProcessStartTimeUnixMilliseconds = startTime;
        })
        .catch(() => {
            // The watchdog stays armed with the PID alone.
        });

    return startTimeLookup;
}

async function resolveCurrentProcessStartTimeUnixMilliseconds(): Promise<number | undefined> {
    switch (process.platform) {
        case 'darwin':
            return await queryProcessStartTimeUnixMilliseconds('ps', ['-o', 'lstart=', '-p', String(process.pid)]);
        case 'win32':
            return await queryWindowsProcessStartTimeUnixMilliseconds();
        default:
            return undefined;
    }
}

function readLinuxProcessStartTimeMillisecondsSinceBoot(): number | undefined {
    let stat: string;
    try {
        stat = fs.readFileSync('/proc/self/stat', 'utf8');
    } catch {
        // /proc is not mounted (unusual on Linux, but possible in restricted sandboxes).
        return undefined;
    }

    // /proc/<pid>/stat fields start as:
    //   12345 (process name may contain spaces or parentheses) S 1 2 3 ...
    // The start time is field 22, in clock ticks since boot. Split after the final ')' so a process
    // name containing spaces or parentheses does not shift the field indexes.
    const closeParenIndex = stat.lastIndexOf(')');
    if (closeParenIndex < 0) {
        return undefined;
    }

    const fields = stat.slice(closeParenIndex + 2).split(' ');
    const startTicks = Number(fields[19]);
    if (!Number.isSafeInteger(startTicks) || startTicks < 0) {
        return undefined;
    }

    // The same boot-relative millisecond identity ProcessStartTimeHelper.TryGetProcessStartTime computes,
    // so the values compare exactly. Deliberately not converted to wall-clock time via /proc/stat btime,
    // which shifts when the clock is adjusted.
    return Math.floor((startTicks * 1000) / getLinuxClockTicksPerSecond());
}

function getLinuxClockTicksPerSecond(): number {
    // sysconf(_SC_CLK_TCK) is the value the CLI divides start ticks by, and it is USER_HZ: 100 on every
    // Linux ABI we run on. Read it rather than assume, but read it from the auxv the kernel exposes at
    // /proc/self/auxv instead of shelling out to `getconf`.
    const entrySize = process.arch.includes('64') ? 16 : 8;
    try {
        return parseLinuxClockTicksPerSecond(fs.readFileSync('/proc/self/auxv'), entrySize);
    } catch {
        // Fall through to the USER_HZ default below.
    }

    return linuxClockTicksPerSecondFallback;
}

/**
 * The value `sysconf(_SC_CLK_TCK)` returns on every Linux ABI we run on (USER_HZ).
 */
export const linuxClockTicksPerSecondFallback = 100;

/**
 * Reads `AT_CLKTCK` from a `/proc/self/auxv` payload.
 *
 * Each auxv entry is two C `long`s, so the stride is `2 * sizeof(long)`: 16 bytes on 64-bit and 8 bytes
 * on 32-bit (armv7, i686). Hardcoding either one misparses the other, which is why the caller derives
 * `entrySize` from the pointer size Node was built for. `AT_CLKTCK` is 17 on every architecture.
 *
 * Exported for tests: the 32-bit layout cannot be produced on a 64-bit CI runner, so both layouts are
 * exercised against synthetic buffers.
 */
export function parseLinuxClockTicksPerSecond(auxv: Buffer, entrySize: 8 | 16): number {
    for (let offset = 0; offset + entrySize <= auxv.length; offset += entrySize) {
        const type = entrySize === 16 ? Number(auxv.readBigUInt64LE(offset)) : auxv.readUInt32LE(offset);
        if (type !== 17) {
            continue;
        }

        const ticksPerSecond = entrySize === 16
            ? Number(auxv.readBigUInt64LE(offset + 8))
            : auxv.readUInt32LE(offset + 4);
        if (Number.isSafeInteger(ticksPerSecond) && ticksPerSecond > 0) {
            return ticksPerSecond;
        }
    }

    return linuxClockTicksPerSecondFallback;
}

async function queryProcessStartTimeUnixMilliseconds(command: string, args: string[]): Promise<number | undefined> {
    // `ps` prints a wall-clock time without a zone. In local time the hour repeated when daylight saving
    // ends is ambiguous, and reading it an hour off would make the CLI exit under a healthy host, so ask
    // for UTC. The C locale keeps the month and day names parseable by Date.parse.
    const stdout = await execFileText(command, args, { ...process.env, LC_ALL: 'C', TZ: 'UTC0' });
    return stdout === undefined ? undefined : parsePsStartTimeUnixMilliseconds(stdout);
}

/**
 * Parses the output of `ps -o lstart=` run with `TZ=UTC0` and the C locale, for example
 * `Sun Nov  1 01:30:00 2026` (no header because of the `=`, and a padded single-digit day).
 *
 * Exported for tests: the macOS lookup cannot run on other platforms.
 */
export function parsePsStartTimeUnixMilliseconds(output: string): number | undefined {
    const value = output.trim();
    // Without an explicit zone Date.parse would read the value in the extension host's local time.
    const startTime = value ? Date.parse(`${value} UTC`) : NaN;
    return Number.isFinite(startTime) ? startTime : undefined;
}

async function queryWindowsProcessStartTimeUnixMilliseconds(): Promise<number | undefined> {
    // Node has no API for a process's creation time, and the CLI reads it via Process.StartTime
    // (GetProcessTimes). Win32_Process.CreationDate is the same system time value.
    const script = `(Get-CimInstance -ClassName Win32_Process -Filter "ProcessId = ${process.pid}").CreationDate.ToUniversalTime().ToString('o')`;
    const stdout = await execFileText(
        'powershell.exe',
        ['-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-Command', script]);
    const startTime = stdout === undefined ? NaN : Date.parse(stdout.trim());
    return Number.isFinite(startTime) ? startTime : undefined;
}

function execFileText(command: string, args: string[], env?: NodeJS.ProcessEnv): Promise<string | undefined> {
    return new Promise(resolve => {
        execFile(command, args, { env, timeout: 10_000, windowsHide: true, encoding: 'utf8' }, (error, stdout) => {
            resolve(error ? undefined : stdout);
        });
    });
}

export function spawnCliProcess(terminalProvider: AspireTerminalProvider, command: string, args?: string[], options?: SpawnProcessOptions): ChildProcessWithoutNullStreams {
    const { workingDirectory, args: normalizedArgs } = normalizeCliSpawnPaths(
        options?.workingDirectory ?? vscode.workspace.workspaceFolders?.[0]?.uri.fsPath ?? process.cwd(),
        args);
    const env: Record<string, string | undefined> = {};
    const spawnCommand = getCliSpawnCommand(command, normalizedArgs);

    Object.assign(env, terminalProvider.createEnvironment(options?.debugSessionId, options?.noDebug, options?.noExtensionVariables, command));
    mergeCliSpawnEnvironment(env, options?.env);

    extensionLogOutputChannel.info(getCliSpawnDiagnostics(spawnCommand.command, spawnCommand.diagnosticArgs ?? spawnCommand.args, workingDirectory, options?.noDebug, options?.debugSessionId, env));

    const createProcessGroup = process.platform !== 'win32' && options?.createProcessGroup === true;
    const child = spawn(spawnCommand.command, spawnCommand.args, {
        cwd: workingDirectory,
        env: env,
        shell: false,
        detached: createProcessGroup,
        windowsVerbatimArguments: spawnCommand.windowsVerbatimArguments,
    });
    if (createProcessGroup) {
        managedPosixProcessGroups.add(child);
    }

    // Set UTF-8 encoding so Node reassembles multi-byte characters across chunk boundaries instead of yielding broken bytes.
    child.stdout.setEncoding('utf8');
    child.stderr.setEncoding('utf8');

    if (options?.lineCallback) {
        const rl = readline.createInterface(child.stdout);
        rl.on('line', line => {
            options?.lineCallback?.(line);
        });
    }

    child.stdout.on("data", (data: string) => {
        options?.stdoutCallback?.(data);
    });

    child.stderr.on("data", (data: string) => {
        options?.stderrCallback?.(data);
    });

    child.on('error', (error) => {
        options?.errorCallback?.(error);
    });

    child.on('exit', (code) => {
        options?.processExitCallback?.(code);
    });

    child.on("close", (code) => {
        options?.exitCallback?.(code);
    });

    cliProcessSpawned.fire({ childProcess: child, args: args ?? [] });
    return child;
}

export function terminateCliProcess(childProcess: ChildProcessWithoutNullStreams, description: string, options?: { suppressTimeoutWarning?: boolean; force?: boolean }): Promise<void> {
    const pendingSpawnClose = childProcess.pid === undefined && childProcess.exitCode === null && childProcess.signalCode === null
        ? observeChildProcessClose(childProcess)
        : undefined;
    const spawnCloseDeadline = Date.now() + processShutdownGracePeriodMs;
    const termination = process.platform === 'win32'
        ? terminateWindowsCliProcess(childProcess, description, options)
        : terminatePosixCliProcess(childProcess, description, options);
    if (!pendingSpawnClose) {
        return termination;
    }

    // Failed spawns have no PID, but their error/close events arrive asynchronously.
    // Confirm close before treating a raced termination rejection as a cleanup failure.
    // https://nodejs.org/api/child_process.html#event-close
    return termination.catch(async error => {
        if (childProcess.pid !== undefined || !await pendingSpawnClose.wait(Math.max(0, spawnCloseDeadline - Date.now()))) {
            throw error;
        }
        managedPosixProcessGroups.delete(childProcess);
    }).finally(() => pendingSpawnClose.dispose());
}

function terminatePosixCliProcess(childProcess: ChildProcessWithoutNullStreams, description: string, options?: { suppressTimeoutWarning?: boolean; force?: boolean }): Promise<void> {
    return new Promise((resolve, reject) => {
        const processGroupPid = managedPosixProcessGroups.has(childProcess)
            ? childProcess.pid
            : undefined;
        let exited = childProcess.exitCode !== null || childProcess.signalCode !== null;
        let forceKillTimer: ReturnType<typeof setTimeout> | undefined;
        let confirmationTimer: ReturnType<typeof setTimeout> | undefined;
        let confirmationDeadline: number | undefined;
        let forceSignalSent = false;
        let settled = false;
        const hasLiveProcessGroup = () => processGroupPid !== undefined && isPosixProcessGroupAlive(processGroupPid);
        const forceTermination = (): boolean => {
            if (forceSignalSent) {
                return true;
            }

            try {
                forceSignalSent = terminateCliProcessTree(childProcess, true);
                if (!forceSignalSent) {
                    extensionLogOutputChannel.warn(`Failed to forcefully terminate ${description}.`);
                }
            } catch (error) {
                extensionLogOutputChannel.error(`Failed to forcefully terminate ${description}: ${String(error)}`);
            }

            return forceSignalSent;
        };
        const settle = (error?: Error) => {
            if (settled) {
                return;
            }

            settled = true;
            exited = true;
            childProcess.off('close', onExit);
            childProcess.off('exit', onExit);
            if (forceKillTimer) {
                clearTimeout(forceKillTimer);
                forceKillTimer = undefined;
            }
            if (confirmationTimer) {
                clearTimeout(confirmationTimer);
                confirmationTimer = undefined;
            }
            if (error) {
                // Keep group ownership on failure so a live-leader retry cannot degrade to
                // leader-only termination and leave its descendants behind.
                reject(error);
            } else {
                managedPosixProcessGroups.delete(childProcess);
                resolve();
            }
        };
        const rejectUnconfirmedTermination = (message: string) => {
            const error = new Error(message);
            if (!options?.suppressTimeoutWarning) {
                extensionLogOutputChannel.warn(error.message);
            }
            settle(error);
        };
        const scheduleProcessGroupConfirmation = () => {
            if (settled || confirmationTimer) {
                return;
            }

            confirmationDeadline ??= Date.now() + processShutdownGracePeriodMs;
            confirmationTimer = setTimeout(confirmProcessGroupExit, processShutdownConfirmationIntervalMs);
            confirmationTimer.unref();
        };
        const confirmProcessGroupExit = () => {
            confirmationTimer = undefined;
            if (settled) {
                return;
            }

            if (!hasLiveProcessGroup()) {
                settle();
                return;
            }

            if (confirmationDeadline !== undefined && Date.now() >= confirmationDeadline) {
                rejectUnconfirmedTermination(`Could not confirm ${description} process group termination within ${processShutdownGracePeriodMs}ms.`);
                return;
            }

            scheduleProcessGroupConfirmation();
        };
        const scheduleChildExitConfirmation = () => {
            confirmationTimer = setTimeout(() => {
                confirmationTimer = undefined;
                rejectUnconfirmedTermination(`Could not confirm ${description} termination within ${processShutdownGracePeriodMs}ms after forced termination.`);
            }, processShutdownGracePeriodMs);
            confirmationTimer.unref();
        };
        const onExit = () => {
            if (settled) {
                return;
            }

            exited = true;
            if (forceKillTimer) {
                clearTimeout(forceKillTimer);
                forceKillTimer = undefined;
            }
            if (processGroupPid !== undefined) {
                let processGroupAlive = hasLiveProcessGroup();
                if (!forceSignalSent && processGroupAlive) {
                    // Once the leader exits, force any remaining descendants immediately. Delaying another
                    // negative-PID signal would allow the operating system to recycle the process-group ID.
                    if (!forceTermination()) {
                        settle(new Error(`Could not forcefully terminate ${description}.`));
                        return;
                    }
                    processGroupAlive = hasLiveProcessGroup();
                }

                if (processGroupAlive) {
                    scheduleProcessGroupConfirmation();
                    return;
                }
            }

            settle();
        };

        if (!exited) {
            childProcess.once('close', onExit);
            childProcess.once('exit', onExit);
        } else {
            if (processGroupPid !== undefined) {
                if (hasLiveProcessGroup()) {
                    if (!forceTermination()) {
                        settle(new Error(`Could not forcefully terminate ${description}.`));
                        return;
                    }
                }
                if (hasLiveProcessGroup()) {
                    scheduleProcessGroupConfirmation();
                    return;
                }
            }
            settle();
            return;
        }

        if (options?.force) {
            if (!forceTermination()) {
                settle(new Error(`Could not forcefully terminate ${description}.`));
                return;
            }
            if (processGroupPid !== undefined) {
                scheduleProcessGroupConfirmation();
            } else {
                scheduleChildExitConfirmation();
            }
            return;
        }

        try {
            if (!childProcess.killed) {
                const signalSent = terminateCliProcessTree(childProcess, false);
                if (!signalSent) {
                    extensionLogOutputChannel.warn(`Failed to terminate ${description}.`);
                    if (childProcess.pid === undefined) {
                        settle(new Error(`Could not terminate ${description} because no process identifier was available.`));
                        return;
                    }
                }
            }
        } catch (error) {
            extensionLogOutputChannel.error(`Failed to terminate ${description}: ${String(error)}`);
            if (childProcess.pid === undefined) {
                settle(new Error(`Could not terminate ${description} because no process identifier was available.`));
                return;
            }
        }

        forceKillTimer = setTimeout(() => {
            forceKillTimer = undefined;
            if (exited) {
                return;
            }

            if (childProcess.exitCode !== null || childProcess.signalCode !== null) {
                onExit();
                return;
            }

            if (!options?.suppressTimeoutWarning) {
                extensionLogOutputChannel.warn(`${description} did not exit within ${processShutdownGracePeriodMs}ms; forcing termination.`);
            }

            if (!forceTermination()) {
                settle(new Error(`Could not forcefully terminate ${description}.`));
                return;
            }
            if (processGroupPid !== undefined) {
                scheduleProcessGroupConfirmation();
            } else {
                scheduleChildExitConfirmation();
            }
        }, processShutdownGracePeriodMs);
        forceKillTimer.unref();
    });
}

function terminateCliProcessTree(childProcess: ChildProcessWithoutNullStreams, force: boolean): boolean {
    if (managedPosixProcessGroups.has(childProcess) && childProcess.pid !== undefined) {
        try {
            // A detached POSIX child is a process-group leader. Signaling its negative PID
            // terminates Aspire and its descendants together.
            // https://nodejs.org/api/child_process.html#optionsdetached
            return process.kill(-childProcess.pid, force ? 'SIGKILL' : 'SIGTERM');
        } catch (error) {
            if (isNoSuchProcessError(error)) {
                return true;
            }

            throw error;
        }
    }

    return childProcess.kill(force ? 'SIGKILL' : undefined);
}

async function terminateWindowsCliProcess(
    childProcess: ChildProcessWithoutNullStreams,
    description: string,
    options?: { suppressTimeoutWarning?: boolean; force?: boolean }
): Promise<void> {
    if (childProcess.exitCode !== null || childProcess.signalCode !== null) {
        return;
    }

    const childClose = observeChildProcessClose(childProcess);
    const deadline = Date.now() + processShutdownGracePeriodMs;
    const remainingTime = () => Math.max(0, deadline - Date.now());
    const waitForClose = () => childClose.wait(remainingTime());
    const killLeaderAsFallback = async (taskkillError: unknown): Promise<void> => {
        if (childClose.hasClosed() || childProcess.exitCode !== null || childProcess.signalCode !== null) {
            return;
        }

        extensionLogOutputChannel.warn(
            `Failed to terminate ${description} with taskkill; falling back to the CLI leader process: ${String(taskkillError)}`);
        if (!childProcess.kill('SIGKILL')) {
            // Windows denies TerminateProcess for a process that is already exiting, so taskkill fails
            // when it races a short-lived command finishing on its own. Node then reports the leader as
            // already gone before it has observed the exit. A successful exit that taskkill did not cause
            // (forced termination exits with 1) is the same outcome as the leader exiting before
            // termination started, which needs no process-tree cleanup.
            if (remainingTime() > 0
                && await waitForClose()
                && childProcess.signalCode === null
                && childProcess.exitCode === 0) {
                return;
            }
            throw taskkillError;
        }
        if (remainingTime() === 0) {
            throw taskkillError;
        }
        if (!await waitForClose()) {
            throw new Error(`${description} did not report exit within ${processShutdownGracePeriodMs}ms after taskkill failed and the leader was killed.`);
        }
        // TerminateProcess only confirms the leader exited. Descendants may still be orphaned, so
        // preserve the taskkill failure instead of reporting successful process-tree cleanup.
        throw taskkillError;
    };
    try {
        if (childProcess.pid === undefined) {
            if (!childProcess.kill(options?.force ? 'SIGKILL' : undefined)) {
                throw new Error(`Could not terminate ${description} because no process identifier was available.`);
            }
            if (!await waitForClose()) {
                throw new Error(`${description} did not report exit within ${processShutdownGracePeriodMs}ms after termination.`);
            }
            return;
        }

        const runTaskkillWithinDeadline = async (force: boolean): Promise<number | null> => {
            try {
                const closeReserveMs = force ? windowsForcedTaskkillCloseReserveMs : 0;
                return await runTaskkill(
                    childProcess,
                    description,
                    force,
                    Math.max(0, remainingTime() - closeReserveMs));
            }
            catch (error) {
                await killLeaderAsFallback(error);
                throw error;
            }
        };

        const forceRequested = options?.force === true;
        const firstExitCode = await runTaskkillWithinDeadline(forceRequested);
        if (childClose.hasClosed()) {
            return;
        }

        if (firstExitCode === windowsTaskkillProcessNotFoundExitCode) {
            if (!await waitForClose()) {
                throw new Error(`taskkill could not find ${description} PID ${childProcess.pid}, but the process did not report exit within ${processShutdownGracePeriodMs}ms.`);
            }
            return;
        }

        if (!forceRequested) {
            // A nonzero graceful result means the tree was not terminated. Escalate immediately
            // instead of rejecting before `/f` gets a chance to clean up descendants.
            if (firstExitCode === 0) {
                const forcedTaskkillReserveMs = Math.min(windowsForcedTaskkillTotalReserveMs, remainingTime());
                if (await childClose.wait(Math.max(0, remainingTime() - forcedTaskkillReserveMs))) {
                    return;
                }
            }

            if (!options?.suppressTimeoutWarning) {
                extensionLogOutputChannel.warn(`${description} did not exit within ${processShutdownGracePeriodMs}ms; forcing termination.`);
            }

            const forcedExitCode = await runTaskkillWithinDeadline(true);
            if (childClose.hasClosed()) {
                return;
            }
            if (forcedExitCode === windowsTaskkillProcessNotFoundExitCode) {
                if (!await waitForClose()) {
                    throw new Error(`taskkill could not find ${description} PID ${childProcess.pid}, but the process did not report exit within ${processShutdownGracePeriodMs}ms.`);
                }
                return;
            }
            if (forcedExitCode !== 0) {
                await killLeaderAsFallback(new Error(
                    `taskkill for ${description} exited with code ${forcedExitCode} while PID ${childProcess.pid} remained live.`));
                return;
            }
        }
        else if (firstExitCode !== 0) {
            await killLeaderAsFallback(new Error(
                `taskkill for ${description} exited with code ${firstExitCode} while PID ${childProcess.pid} remained live.`));
            return;
        }

        if (!await waitForClose()) {
            throw new Error(`${description} did not report exit within ${processShutdownGracePeriodMs}ms after taskkill succeeded.`);
        }
    }
    finally {
        childClose.dispose();
    }
}

function runTaskkill(
    childProcess: ChildProcessWithoutNullStreams,
    description: string,
    force: boolean,
    timeoutMs: number
): Promise<number | null> {
    return new Promise((resolve, reject) => {
        const args = ['/pid', String(childProcess.pid), '/t'];
        if (force) {
            args.push('/f');
        }

        const taskkill = spawn('taskkill.exe', args, {
            stdio: 'ignore',
            windowsHide: true,
        });
        let settled = false;
        const timer = setTimeout(() => {
            if (settled) {
                return;
            }

            settled = true;
            taskkill.off('error', onError);
            taskkill.off('close', onClose);
            try {
                taskkill.kill('SIGKILL');
            } catch {
                // The bounded failure remains authoritative even if the helper exits during cleanup.
            }
            reject(new Error(`taskkill for ${description} did not exit within ${timeoutMs}ms.`));
        }, timeoutMs);
        timer.unref();
        const cleanup = () => {
            clearTimeout(timer);
            taskkill.off('error', onError);
            taskkill.off('close', onClose);
        };
        const onError = (error: Error) => {
            if (settled) {
                return;
            }

            settled = true;
            cleanup();
            reject(new Error(`Failed to run taskkill for ${description} (PID ${childProcess.pid}): ${error.message}`));
        };
        const onClose = (code: number | null) => {
            if (settled) {
                return;
            }

            settled = true;
            cleanup();
            resolve(code);
        };

        taskkill.once('error', onError);
        taskkill.once('close', onClose);
    });
}

function isPosixProcessGroupAlive(pid: number): boolean {
    try {
        return process.kill(-pid, 0);
    } catch (error) {
        return error instanceof Error && 'code' in error && error.code === 'EPERM';
    }
}

function isNoSuchProcessError(error: unknown): boolean {
    return error instanceof Error && 'code' in error && error.code === 'ESRCH';
}

function observeChildProcessClose(childProcess: ChildProcessWithoutNullStreams): {
    hasClosed(): boolean;
    wait(timeoutMs: number): Promise<boolean>;
    dispose(): void;
} {
    let closed = false;
    let resolveClose: (() => void) | undefined;
    const closePromise = new Promise<void>(resolve => {
        resolveClose = resolve;
    });
    const onClose = () => {
        if (closed) {
            return;
        }

        closed = true;
        childProcess.off('close', onClose);
        resolveClose?.();
    };
    childProcess.once('close', onClose);

    return {
        hasClosed(): boolean {
            return closed;
        },
        async wait(timeoutMs: number): Promise<boolean> {
            if (closed) {
                return true;
            }

            return await new Promise(resolve => {
                let settled = false;
                const complete = (result: boolean) => {
                    if (settled) {
                        return;
                    }

                    settled = true;
                    clearTimeout(timer);
                    resolve(result);
                };
                const timer = setTimeout(() => complete(false), timeoutMs);
                timer.unref();
                void closePromise.then(() => complete(true));
            });
        },
        dispose(): void {
            childProcess.off('close', onClose);
        },
    };
}

export function redactCliArgsForLogging(args: string[] | undefined): string[] {
    if (!args) {
        return [];
    }

    const delimiterIndex = args.indexOf('--');
    if (delimiterIndex === -1) {
        return args;
    }

    // Resource command arguments after "--" can include values collected from secret prompts.
    // Keep the stable command shape that helps diagnose debug launches, but do not persist
    // user-provided command values in the extension log.
    return [...args.slice(0, delimiterIndex + 1), '<redacted>'];
}

function getEnvironmentValue(env: Record<string, string | undefined>, key: string): string | undefined {
    if (process.platform !== 'win32' || env[key] !== undefined) {
        return env[key];
    }

    const matchingKey = Object.keys(env).find(k => k.toLowerCase() === key.toLowerCase());
    return matchingKey ? env[matchingKey] : undefined;
}
