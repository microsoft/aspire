import * as fs from 'fs';
import http = require('http');
import https = require('https');
import * as os from 'os';
import * as path from 'path';
import * as net from 'node:net';
import * as vscode from 'vscode';
import { azureFunctionsExtensionId, csharpExtensionId } from '../../capabilities';
import { AspireResourceExtendedDebugConfiguration, AzureFunctionsExternalBuildLaunchConfiguration, ExecutableLaunchConfiguration, isAzureFunctionsLaunchConfiguration, isAzureFunctionsNodeLaunchConfiguration } from '../../dcp/types';
import {
    azureFunctionsCmdDelayedExpansion,
    azureFunctionsCmdPercentArgument,
    azureFunctionsExternalBuildEvaluationFailed,
    azureFunctionsHostStartupTimedOut,
    azureFunctionsInvalidExternalBuildConfiguration,
    azureFunctionsInvalidProcessId,
    azureFunctionsJsonOutputFileHeldByStoppedLaunch,
    azureFunctionsJsonOutputFileInUse,
    azureFunctionsJsonOutputFileUnresolvedLink,
    azureFunctionsNodeInspectorPortAllocationFailed,
    azureFunctionsPowerShellShimArgument,
    azureFunctionsSdkCombinedPortOption,
    azureFunctionsSdkEndpointConflict,
    azureFunctionsTaskExitedBeforeStartup,
    azureFunctionsTemporaryFolderCharacters,
    azureFunctionsUnsupportedSdkInvocation,
    azureFunctionsUnsupportedTaskShell,
    azureFunctionsWorkerStartupTimedOut,
    invalidLaunchConfiguration,
    prebuiltProjectOutputMissing
} from '../../loc/strings';
import { assertNoTerminalControlCharacters, quoteShellArg } from '../../utils/AspireTerminalProvider';
import { quoteCmdArgument } from '../../utils/cmdShim';
import { extensionLogOutputChannel } from '../../utils/logging';
import { AlreadyStartedResourceDebugSession, ResourceDebuggerExtension } from '../debuggerExtensions';
import { DotNetService, getBuildEnvironmentSuppress, parseSdkSerializedArguments } from './dotnet';
import { cleanupRun, registerRunCleanup } from '../runCleanupRegistry';

const AF_EXTENSION_ID = azureFunctionsExtensionId;
const NODE_WORKER_ARGUMENTS_ENV = 'languageWorkers__node__arguments';
const NODE_INSPECTOR_HOST = '127.0.0.1';
const reservedNodeInspectorPorts = new Set<number>();
const DEFAULT_PICK_PROCESS_TIMEOUT_SECONDS = 30;
const FUNC_HOST_DEFAULT_PORT = 7071;
const POLL_INTERVAL_MS = 100;
const REQUEST_TIMEOUT_MS = 1_000;
const TASK_SHUTDOWN_TIMEOUT_MS = 30_000;
const TEMP_DIRECTORY_CLEANUP_TIMEOUT_MS = 30_000;
const TEMP_DIRECTORY_CLEANUP_RETRY_DELAY_MS = 100;
// Node validates process IDs by signed 32-bit coercion before dispatching to the OS.
// Keep debugger attach within that same supported range.
const MAX_WORKER_PROCESS_ID = 0x7fffffff;
const TEMP_DIRECTORY_CLEANUP_MAX_ATTEMPTS =
    TEMP_DIRECTORY_CLEANUP_TIMEOUT_MS / TEMP_DIRECTORY_CLEANUP_RETRY_DELAY_MS;

type FuncHostTaskShell = 'cmd' | 'fish' | 'powershell' | 'posix';

type FuncHostInvocation = {
    command: string;
};

type FuncHostEndpointOptions = {
    port?: number;
    portSpecified: boolean;
    // A single-dash option name longer than one letter, such as "-port", sets the port. Core Tools splits such a name
    // into single-letter options, so the port can't be removed without dropping the others.
    combinedPortOption: boolean;
    useHttps: boolean;
    useHttpsSpecified: boolean;
    cert?: string;
    certSpecified: boolean;
    password?: string;
    passwordSpecified: boolean;
    invalid: boolean;
    tokenIndexes: Set<number>;
};

type TerminalProfileConfiguration = {
    path?: string | string[];
    source?: string;
};

type WorkerProcessIdDiscovery = {
    jsonOutputFile: string;
    initialContents: string;
};

type NodeInspectorPortProbe = {
    port: number;
    close: () => Promise<void>;
};

type NodeInspectorPortReservation = {
    port: number;
    releaseForLaunch: () => Promise<void>;
    release: () => void;
};

type FuncRunState = {
    runId: string;
    task?: vscode.Task;
    taskExecution?: vscode.TaskExecution;
    taskProcessId?: number;
    workerProcessId?: number;
    ownedTempDirectory?: string;
    jsonOutputFileKey?: string;
    taskExitCode?: number;
    taskLaunchStarted: boolean;
    // The promise that vscode.tasks.executeTask returns. It can still produce a task after the startup timeout ends the
    // launch, so cleanup waits for it, rather than taskExecutionReady, to learn whether VS Code started a task.
    taskLaunch?: Thenable<vscode.TaskExecution>;
    taskExecutionReadyResolved: boolean;
    taskExecutionReady: Promise<vscode.TaskExecution | undefined>;
    resolveTaskExecutionReady: (execution: vscode.TaskExecution | undefined) => void;
    taskStarted: Promise<void>;
    resolveTaskStarted: () => void;
    taskExited: Promise<number>;
    resolveTaskExited: (exitCode: number) => void;
    taskStartSubscription?: vscode.Disposable;
    taskEndSubscription?: vscode.Disposable;
    startupAbortController: AbortController;
    startupTimeout?: NodeJS.Timeout;
    shutdownTimeout?: NodeJS.Timeout;
    tempDirectoryCleanupRetryTimer?: NodeJS.Timeout;
    tempDirectoryCleanup?: Promise<void>;
    cleanup?: Promise<void>;
    stop?: Promise<void>;
    terminateRequested: boolean;
    stopRequested: boolean;
    disposed: boolean;
};

type JsonOutputFileClaim = {
    owner: FuncRunState;
    released: Promise<void>;
    release: () => void;
};

// Why a launch couldn't claim a worker startup file: another launch that is running uses it, or the host of a stopped
// launch that uses it didn't exit before this launch's startup deadline.
type JsonOutputFileClaimResult = 'claimed' | 'in-use' | 'held-by-stopped-launch';

// Worker startup files that launches read, keyed by canonical path, for --json-output-file values that come from the
// SDK RunArguments, the launch profile, or the resource arguments. Core Tools appends to such a file from every host
// that uses it, and the dotnet-worker-startup event identifies only the worker process, so a launch can't tell its
// worker from one that another host writing to the same file starts, such as a replica's. A launch therefore holds the
// file from the moment it reads the file's existing contents until VS Code reports that its Core Tools task exited,
// even when that takes longer than the bounded shutdown wait of its cleanup, or when terminating the task fails.
const jsonOutputFileClaims = new Map<string, JsonOutputFileClaim>();

function getJsonOutputFileKey(jsonOutputFile: string): string {
    const canonicalPath = getCanonicalJsonOutputFilePath(jsonOutputFile);
    // Windows and macOS file systems are case-insensitive by default, so differently cased paths can name one file.
    return process.platform === 'win32' || process.platform === 'darwin'
        ? canonicalPath.toLowerCase()
        : canonicalPath;
}

function getCanonicalJsonOutputFilePath(jsonOutputFile: string): string {
    // Launches can reach one file through different paths, such as a symbolic link, a junction, or macOS's /tmp, which
    // links to /private/tmp. Core Tools creates the file when it first writes to it, so resolve the file's directory
    // while the file doesn't exist yet.
    try {
        return fs.realpathSync.native(jsonOutputFile);
    } catch {
        // A symbolic link that doesn't lead to an existing file, such as alias.json -> worker.json before worker.json
        // exists, can't be keyed through its directory like a file that doesn't exist yet: Core Tools opens the file for
        // appending through the link, which creates worker.json, and from then on the link resolves to worker.json's
        // key. Launches that use the link and launches that use worker.json, or a restarted launch that uses the link
        // again, would hold different keys for one file. Reject the link instead.
        if (isSymbolicLink(jsonOutputFile)) {
            throw new Error(azureFunctionsJsonOutputFileUnresolvedLink(jsonOutputFile));
        }

        try {
            return path.join(fs.realpathSync.native(path.dirname(jsonOutputFile)), path.basename(jsonOutputFile));
        } catch {
            return jsonOutputFile;
        }
    }
}

function isSymbolicLink(filePath: string): boolean {
    try {
        return fs.lstatSync(filePath).isSymbolicLink();
    } catch {
        return false;
    }
}

async function claimJsonOutputFile(state: FuncRunState, key: string, deadline: number): Promise<JsonOutputFileClaimResult> {
    for (; ;) {
        const holder = jsonOutputFileClaims.get(key);
        if (!holder) {
            let release!: () => void;
            const released = new Promise<void>(resolve => release = resolve);
            jsonOutputFileClaims.set(key, { owner: state, released, release });
            state.jsonOutputFileKey = key;
            return 'claimed';
        }

        // A holder that isn't stopping runs at the same time as this launch, so both hosts would write to the file.
        if (!holder.owner.cleanup) {
            return 'in-use';
        }

        // A stopping holder's host may still be starting, and it can append a worker startup event after this launch
        // reads the file, which this launch would attribute to its own worker. DCP can start a replacement run, for
        // example when a resource restarts, before the stopped host exits, so wait for that exit rather than fail.
        if (!await waitForJsonOutputFileRelease(holder, deadline, state.startupAbortController.signal)) {
            return 'held-by-stopped-launch';
        }
    }
}

function waitForJsonOutputFileRelease(claim: JsonOutputFileClaim, deadline: number, signal: AbortSignal): Promise<boolean> {
    throwIfAborted(signal);

    return new Promise<boolean>((resolve, reject) => {
        let timeout: NodeJS.Timeout | undefined;
        const abort = (): void => {
            clearTimeout(timeout);
            reject(signal.reason);
        };
        const finish = (released: boolean): void => {
            clearTimeout(timeout);
            signal.removeEventListener('abort', abort);
            resolve(released);
        };
        timeout = setTimeout(() => finish(false), Math.max(0, deadline - Date.now()));
        signal.addEventListener('abort', abort, { once: true });
        void claim.released.then(() => finish(true));
    });
}

function releaseJsonOutputFile(state: FuncRunState): void {
    const key = state.jsonOutputFileKey;
    if (key === undefined) {
        return;
    }

    state.jsonOutputFileKey = undefined;
    const claim = jsonOutputFileClaims.get(key);
    if (claim?.owner === state) {
        jsonOutputFileClaims.delete(key);
        claim.release();
    }

    // Cleanup leaves the task-end listener to a claim that outlives it, so dispose of the listener once it's no longer needed.
    if (state.disposed) {
        state.taskEndSubscription?.dispose();
        state.taskEndSubscription = undefined;
    }
}

async function waitForFuncTaskToSettle(state: FuncRunState): Promise<void> {
    if (state.taskLaunch) {
        try {
            await state.taskLaunch;
        } catch {
            // executeTask rejected, so VS Code didn't start a task.
            return;
        }
    } else if (!state.taskExecution) {
        // The launch failed before it asked VS Code to start its task.
        return;
    }

    // Only the task-end listener resolves this, so cleanup keeps that listener while a claim waits for it.
    await state.taskExited;
}

function releaseJsonOutputFileWhenTaskSettles(state: FuncRunState): void {
    if (state.jsonOutputFileKey === undefined) {
        return;
    }

    void waitForFuncTaskToSettle(state).then(() => releaseJsonOutputFile(state));
}

function createFuncRunState(runId: string): FuncRunState {
    let resolveTaskExecutionReady!: (execution: vscode.TaskExecution | undefined) => void;
    const taskExecutionReady = new Promise<vscode.TaskExecution | undefined>(resolve => resolveTaskExecutionReady = resolve);
    let resolveTaskStarted!: () => void;
    const taskStarted = new Promise<void>(resolve => resolveTaskStarted = resolve);
    let resolveTaskExited!: (exitCode: number) => void;
    const taskExited = new Promise<number>(resolve => resolveTaskExited = resolve);

    return {
        runId,
        taskLaunchStarted: false,
        taskExecutionReadyResolved: false,
        taskExecutionReady,
        resolveTaskExecutionReady,
        taskStarted,
        resolveTaskStarted,
        taskExited,
        resolveTaskExited,
        startupAbortController: new AbortController(),
        terminateRequested: false,
        stopRequested: false,
        disposed: false
    };
}

function setTaskExecution(state: FuncRunState, execution: vscode.TaskExecution): void {
    state.taskExecution ??= execution;
    if (!state.taskExecutionReadyResolved) {
        state.taskExecutionReadyResolved = true;
        state.resolveTaskExecutionReady(state.taskExecution);
    }
}

function completeTaskExecutionDiscovery(state: FuncRunState): void {
    if (!state.taskExecutionReadyResolved) {
        state.taskExecutionReadyResolved = true;
        state.resolveTaskExecutionReady(undefined);
    }
}

function removeOwnedTempDirectory(state: FuncRunState): Promise<void> {
    if (state.tempDirectoryCleanup) {
        return state.tempDirectoryCleanup;
    }

    let resolveCleanup!: () => void;
    const cleanup = new Promise<void>(resolve => resolveCleanup = resolve);
    state.tempDirectoryCleanup = cleanup;
    const tempDirectory = state.ownedTempDirectory;
    if (!tempDirectory) {
        resolveCleanup();
        return cleanup;
    }

    let attempt = 1;
    const remove = (): void => {
        try {
            fs.rmSync(tempDirectory, { recursive: true, force: true });
            state.ownedTempDirectory = undefined;
            state.tempDirectoryCleanupRetryTimer = undefined;
            resolveCleanup();
        } catch (error) {
            if (attempt < TEMP_DIRECTORY_CLEANUP_MAX_ATTEMPTS) {
                attempt++;
                // TaskExecution.terminate() only requests termination. Keep retrying for
                // a bounded shutdown period so Windows can release Core Tools files.
                state.tempDirectoryCleanupRetryTimer = setTimeout(remove, TEMP_DIRECTORY_CLEANUP_RETRY_DELAY_MS);
                state.tempDirectoryCleanupRetryTimer.unref();
                return;
            }

            state.tempDirectoryCleanupRetryTimer = undefined;
            resolveCleanup();
        }
    };

    remove();
    return cleanup;
}

function finalizeOwnedTempDirectoryRemoval(state: FuncRunState): void {
    const tempDirectory = state.ownedTempDirectory;
    if (!tempDirectory) {
        return;
    }

    try {
        fs.rmSync(tempDirectory, { recursive: true, force: true });
    } catch (error) {
        extensionLogOutputChannel.warn(`Failed to remove Azure Functions temporary directory ${tempDirectory}: ${error}`);
    } finally {
        state.ownedTempDirectory = undefined;
    }
}

function disposeFuncRunState(state: FuncRunState): void {
    if (state.disposed) {
        return;
    }

    state.disposed = true;
    if (state.startupTimeout) {
        clearTimeout(state.startupTimeout);
        state.startupTimeout = undefined;
    }
    if (state.shutdownTimeout) {
        clearTimeout(state.shutdownTimeout);
        state.shutdownTimeout = undefined;
    }
    state.taskStartSubscription?.dispose();
    state.taskStartSubscription = undefined;
    // A claimed worker startup file is released only when this listener observes the task's exit, which can happen
    // after cleanup ends. releaseJsonOutputFile disposes of the listener then.
    if (state.jsonOutputFileKey === undefined) {
        state.taskEndSubscription?.dispose();
        state.taskEndSubscription = undefined;
    }
}

function requestFuncTaskTermination(state: FuncRunState, taskExecution: vscode.TaskExecution): boolean {
    if (state.terminateRequested) {
        return true;
    }

    state.terminateRequested = true;
    extensionLogOutputChannel.info(`Terminating func host task for runId ${state.runId}`);
    try {
        taskExecution.terminate();
        return true;
    } catch (error) {
        extensionLogOutputChannel.warn(`Failed to terminate Azure Functions task for runId ${state.runId}: ${error}`);
        return false;
    }
}

async function terminateFuncTaskAndWaitForExit(state: FuncRunState): Promise<void> {
    let taskExecution = state.taskExecution;
    if (!taskExecution && state.taskLaunchStarted) {
        taskExecution = await state.taskExecutionReady;
    }
    if (!taskExecution || state.taskExitCode !== undefined) {
        return;
    }

    if (!requestFuncTaskTermination(state, taskExecution)) {
        return;
    }

    await new Promise<void>(resolve => {
        let settled = false;
        const finish = (): void => {
            if (settled) {
                return;
            }

            settled = true;
            if (state.shutdownTimeout) {
                clearTimeout(state.shutdownTimeout);
                state.shutdownTimeout = undefined;
            }
            resolve();
        };

        void state.taskExited.then(() => finish());
        state.shutdownTimeout = setTimeout(() => {
            extensionLogOutputChannel.warn(
                `Azure Functions task for runId ${state.runId} did not report an exit within ${TASK_SHUTDOWN_TIMEOUT_MS / 1_000} seconds after termination.`);
            finish();
        }, TASK_SHUTDOWN_TIMEOUT_MS);
        state.shutdownTimeout.unref();
    });
}

async function runFuncCleanup(state: FuncRunState): Promise<void> {
    state.startupAbortController.abort();
    // A user-supplied worker startup file stays claimed until the task exits, even after the bounded shutdown wait below
    // ends: a host that is still running can append a worker startup event to the file.
    releaseJsonOutputFileWhenTaskSettles(state);
    await Promise.all([
        terminateFuncTaskAndWaitForExit(state),
        removeOwnedTempDirectory(state)
    ]);
    // The task can release its last Windows file lock at the same moment the
    // bounded retry window ends, so make one final attempt after task shutdown.
    finalizeOwnedTempDirectoryRemoval(state);
    disposeFuncRunState(state);
}

function cleanupFuncRun(state: FuncRunState): Promise<void> {
    if (state.cleanup) {
        return state.cleanup;
    }

    let resolveCleanup!: () => void;
    let rejectCleanup!: (error: unknown) => void;
    const cleanup = new Promise<void>((resolve, reject) => {
        resolveCleanup = resolve;
        rejectCleanup = reject;
    });
    state.cleanup = cleanup;
    void runFuncCleanup(state).then(resolveCleanup, rejectCleanup);

    return cleanup;
}

async function activateAzureFunctionsExtension(): Promise<void> {
    const extension = vscode.extensions.getExtension(AF_EXTENSION_ID);
    if (!extension) {
        throw new Error(`Azure Functions extension (${AF_EXTENSION_ID}) is not installed`);
    }

    // Activating the extension registers its `func` task definition and listeners.
    // Do not use startFuncProcess: vscode-azurefunctions 1.22.0 creates an unregistered
    // dynamic task type that VS Code 1.130 and later reject before Core Tools starts.
    await extension.activate();
}

function getPickProcessTimeoutSeconds(): number {
    const configuredTimeout = vscode.workspace.getConfiguration('azureFunctions').get<number>('pickProcessTimeout');
    return typeof configuredTimeout === 'number' && Number.isFinite(configuredTimeout) && configuredTimeout > 0
        ? configuredTimeout
        : DEFAULT_PICK_PROCESS_TIMEOUT_SECONDS;
}

function parseFuncHostEndpointOptions(args: string[]): FuncHostEndpointOptions {
    // Core Tools parses "func host start" options with AccentedCommandLineParser, a fork of Fluent Command Line Parser:
    // https://github.com/Azure/azure-functions-core-tools/blob/2478459731bc05141f360b0db26fdadc62c07937/eng/build/Packages.props#L20
    // Options start with "--" or "-" ("/" doesn't start an option), and either prefix works with an option's short or
    // long name. A value follows "=" or ":", or is the next argument that isn't an option. The first occurrence of an
    // option wins. A name after a single dash that is longer than one letter is split into single-letter options that
    // share the value. For example:
    //   --port 7071   --p 7071   -p=7071   -p:7071   --useHttps false   --useHttps-
    //   -port 7071    (sets -p, -o, -r, and -t to 7071)
    const result: FuncHostEndpointOptions = {
        portSpecified: false,
        combinedPortOption: false,
        useHttps: false,
        useHttpsSpecified: false,
        certSpecified: false,
        passwordSpecified: false,
        invalid: false,
        tokenIndexes: new Set<number>()
    };

    for (let index = 0; index < args.length; index++) {
        const argument = args[index];
        let port = parseOptionValue(args, index, argument, ['--port', '-p', '--p']);
        if (!port) {
            port = parseCombinedShortOptions(args, index, argument, 'p');
            result.combinedPortOption ||= port !== undefined;
        }
        if (port) {
            result.tokenIndexes.add(index);
            if (port.consumedNext) {
                result.tokenIndexes.add(index + 1);
                index++;
            }
            if (!result.portSpecified) {
                result.portSpecified = true;
                const value = parsePortValue(port.value);
                if (value === undefined) {
                    result.invalid = true;
                } else {
                    result.port = value;
                }
            }
            continue;
        }

        const useHttps = parseBooleanOption(args, index, argument, '--useHttps');
        if (useHttps) {
            result.tokenIndexes.add(index);
            if (useHttps.consumedNext) {
                result.tokenIndexes.add(index + 1);
                index++;
            }
            if (!result.useHttpsSpecified) {
                result.useHttpsSpecified = true;
                if (useHttps.value === undefined) {
                    result.invalid = true;
                } else {
                    result.useHttps = useHttps.value;
                }
            }
            continue;
        }

        const cert = parseOptionValue(args, index, argument, ['--cert']);
        if (cert) {
            result.tokenIndexes.add(index);
            if (cert.consumedNext) {
                result.tokenIndexes.add(index + 1);
                index++;
            }
            if (!result.certSpecified) {
                result.certSpecified = true;
                if (cert.value === undefined) {
                    result.invalid = true;
                } else {
                    result.cert = cert.value;
                }
            }
            continue;
        }

        const password = parseOptionValue(args, index, argument, ['--password']);
        if (password) {
            result.tokenIndexes.add(index);
            if (password.consumedNext) {
                result.tokenIndexes.add(index + 1);
                index++;
            }
            if (!result.passwordSpecified) {
                result.passwordSpecified = true;
                if (password.value === undefined) {
                    result.invalid = true;
                } else {
                    result.password = password.value;
                }
            }
        }
    }

    return result;
}

function parseOptionValue(
    args: string[],
    index: number,
    argument: string,
    names: string[]
): { value: string | undefined; consumedNext: boolean } | undefined {
    for (const name of names) {
        if (argument === name) {
            const next = args[index + 1];
            return {
                value: next === undefined || isCommandLineOption(next) ? undefined : next,
                consumedNext: next !== undefined && !isCommandLineOption(next)
            };
        }

        if (argument.startsWith(`${name}=`) || argument.startsWith(`${name}:`)) {
            return { value: argument.slice(name.length + 1), consumedNext: false };
        }
    }

    return undefined;
}

function parseCombinedShortOptions(
    args: string[],
    index: number,
    argument: string,
    shortName: string
): { value: string | undefined; consumedNext: boolean } | undefined {
    // A single-dash argument whose name has more than one letter, such as "-port 7071" or "-tp=30", sets each of its
    // letters as a short option with the same value.
    const assignment = argument.search(/[=:]/);
    const optionName = assignment < 0 ? argument : argument.slice(0, assignment);
    if (optionName.length < 3 || !optionName.startsWith('-') || optionName.startsWith('--') || !optionName.includes(shortName)) {
        return undefined;
    }

    if (assignment >= 0) {
        return { value: argument.slice(assignment + 1), consumedNext: false };
    }

    const next = args[index + 1];
    return {
        value: next === undefined || isCommandLineOption(next) ? undefined : next,
        consumedNext: next !== undefined && !isCommandLineOption(next)
    };
}

function parseBooleanOption(
    args: string[],
    index: number,
    argument: string,
    name: string
): { value: boolean | undefined; consumedNext: boolean } | undefined {
    if (argument === `${name}+`) {
        return { value: true, consumedNext: false };
    }
    if (argument === `${name}-`) {
        return { value: false, consumedNext: false };
    }

    const parsed = parseOptionValue(args, index, argument, [name]);
    if (!parsed) {
        return undefined;
    }

    if (parsed.value === undefined) {
        return { value: true, consumedNext: false };
    }

    return { value: parseBooleanValue(parsed.value), consumedNext: parsed.consumedNext };
}

function parseBooleanValue(value: string): boolean | undefined {
    switch (value.toLowerCase()) {
        case 'true':
        case 'on':
        case '1':
            return true;
        case 'false':
        case 'off':
        case '0':
            return false;
        default:
            return undefined;
    }
}

// Core Tools binds --port to an int with int.TryParse, which Fluent Command Line Parser's Int32 option parser calls:
// https://github.com/fclp/fluent-command-line-parser/blob/db447adcc6b30a0e9fe778d894a54cdd89c7b8c5/FluentCommandLineParser/Internals/Parsing/OptionParsers/Int32CommandLineOptionParser.cs#L52
// AzureFunctionsHostOptions.Parse uses int.TryParse too, so CLI launches accept the same values. With its default
// NumberStyles.Integer, int.TryParse accepts ASCII digits with an optional leading sign, padded with optional white
// space (U+0009-U+000D and U+0020). Number() also accepts forms that int.TryParse rejects, such as "1e3", "0x1BB",
// "7071.0", and values padded with other Unicode white space.
const PORT_VALUE_PATTERN = /^[\t\n\v\f\r ]*[+-]?[0-9]+[\t\n\v\f\r ]*$/;

function parsePortValue(value: string | undefined): number | undefined {
    if (value === undefined || !PORT_VALUE_PATTERN.test(value)) {
        return undefined;
    }

    const port = Number(value);
    return port > 0 && port <= 65_535 ? port : undefined;
}

function isCommandLineOption(value: string): boolean {
    return value.startsWith('-');
}

function normalizeSdkFunctionsHostArguments(sdkArgs: string[], modelArgs: string[], launchProfilePort: number | undefined): string[] {
    const sdk = parseFuncHostEndpointOptions(sdkArgs);
    // The SDK's endpoint options are removed below, which would also drop the other options combined with the port.
    if (sdk.combinedPortOption) {
        throw new Error(azureFunctionsSdkCombinedPortOption);
    }
    if (sdk.invalid) {
        throw new Error(azureFunctionsSdkEndpointConflict);
    }

    const model = parseFuncHostEndpointOptions(modelArgs);
    if (launchProfilePort !== undefined && (model.invalid || model.port === undefined)) {
        throw new Error(azureFunctionsSdkEndpointConflict);
    }

    if (sdk.tokenIndexes.size === 0) {
        return sdkArgs;
    }

    // Replicated hosts listen on allocated target ports, not the profile's public
    // port. Validate SDK settings against the declaration before removing them.
    const expectedPort = launchProfilePort ?? model.port;
    const conflicts =
        (sdk.portSpecified && (model.port === undefined || sdk.port !== expectedPort)) ||
        (sdk.useHttpsSpecified && sdk.useHttps !== model.useHttps) ||
        (sdk.certSpecified && (!model.certSpecified || sdk.cert !== model.cert)) ||
        (sdk.passwordSpecified && (!model.passwordSpecified || sdk.password !== model.password));
    if (conflicts) {
        throw new Error(azureFunctionsSdkEndpointConflict);
    }

    return sdkArgs.filter((_argument, index) => !sdk.tokenIndexes.has(index));
}

function getFuncHostPort(args: string[]): number {
    return parseFuncHostEndpointOptions(args).port ?? FUNC_HOST_DEFAULT_PORT;
}

function createFuncTask(rawArgs: string[], commandLine: string, buildOutputPath: string, env: Record<string, string>): vscode.Task {
    return new vscode.Task(
        { type: 'func', command: 'host start', args: rawArgs },
        vscode.TaskScope.Workspace,
        'func: host start',
        'func',
        new vscode.ShellExecution(commandLine, {
            cwd: buildOutputPath,
            env
        }));
}

function createTaskExitError(exitCode: number): Error {
    return new Error(azureFunctionsTaskExitedBeforeStartup(exitCode));
}

function throwIfAborted(signal: AbortSignal): void {
    if (signal.aborted) {
        throw signal.reason;
    }
}

function delay(milliseconds: number, signal: AbortSignal): Promise<void> {
    throwIfAborted(signal);

    return new Promise((resolve, reject) => {
        const timeout = setTimeout(() => {
            signal.removeEventListener('abort', abort);
            resolve();
        }, milliseconds);
        const abort = (): void => {
            clearTimeout(timeout);
            signal.removeEventListener('abort', abort);
            reject(signal.reason);
        };
        signal.addEventListener('abort', abort, { once: true });
    });
}

async function probeFuncHostStatus(protocol: typeof http | typeof https, port: number, signal: AbortSignal): Promise<boolean> {
    throwIfAborted(signal);

    return await new Promise((resolve, reject) => {
        let settled = false;
        const finish = (result: boolean): void => {
            if (settled) {
                return;
            }

            settled = true;
            signal.removeEventListener('abort', abort);
            resolve(result);
        };
        const fail = (error: unknown): void => {
            if (settled) {
                return;
            }

            settled = true;
            signal.removeEventListener('abort', abort);
            reject(error);
        };
        const request = protocol.request({
            hostname: '127.0.0.1',
            port,
            path: '/admin/host/status',
            method: 'GET',
            rejectUnauthorized: false
        }, response => {
            if (response.statusCode !== 200) {
                response.resume();
                finish(false);
                return;
            }

            let body = '';
            response.setEncoding('utf8');
            response.on('data', chunk => body += chunk);
            response.on('end', () => {
                try {
                    const state = (JSON.parse(body) as { state?: unknown }).state;
                    finish(typeof state === 'string' && state.toLowerCase() === 'running');
                } catch {
                    finish(false);
                }
            });
        });
        const abort = (): void => {
            request.destroy();
            fail(signal.reason);
        };
        signal.addEventListener('abort', abort, { once: true });
        request.setTimeout(REQUEST_TIMEOUT_MS, () => {
            request.destroy();
            finish(false);
        });
        request.on('error', () => signal.aborted ? fail(signal.reason) : finish(false));
        request.end();
    });
}

async function waitForFuncHostRunning(port: number, deadline: number, timeoutSeconds: number, signal: AbortSignal): Promise<void> {
    while (Date.now() < deadline) {
        throwIfAborted(signal);
        if (await probeFuncHostStatus(http, port, signal) || await probeFuncHostStatus(https, port, signal)) {
            return;
        }

        await delay(POLL_INTERVAL_MS, signal);
    }

    throw new Error(azureFunctionsHostStartupTimedOut(timeoutSeconds, port));
}

function getJsonOutputFileArgument(args: string[]): string | undefined {
    // Core Tools binds the first occurrence of the option, in any of these forms:
    //   --json-output-file worker.json
    //   --json-output-file=worker.json
    //   --json-output-file:worker.json
    for (let index = 0; index < args.length; index++) {
        const argument = args[index];
        if (argument === '--json-output-file') {
            return args[index + 1];
        }

        const match = /^--json-output-file[=:](.+)$/.exec(argument);
        if (match) {
            return match[1];
        }
    }

    return undefined;
}

function ensureFlagEnabled(args: string[], flag: string): void {
    // Core Tools binds the first occurrence of a flag, in any of these forms, and takes the arguments that follow it up
    // to the next option as its values:
    //   --flag   --flag true   --flag off   --flag=false   --flag:false   --flag+   --flag-
    // Remove every occurrence together with its values, then insert the bare flag where the first one was, so the
    // first occurrence Core Tools reads enables the flag.
    let firstMatch = -1;
    for (let index = 0; index < args.length;) {
        if (!isFlagOccurrence(args[index], flag)) {
            index++;
            continue;
        }

        let end = index + 1;
        while (end < args.length && !isCommandLineOption(args[end])) {
            end++;
        }

        args.splice(index, end - index);
        if (firstMatch < 0) {
            firstMatch = index;
        }
    }

    args.splice(firstMatch >= 0 ? firstMatch : args.length, 0, flag);
}

function isFlagOccurrence(argument: string, flag: string): boolean {
    return argument === flag ||
        argument === `${flag}+` ||
        argument === `${flag}-` ||
        argument.startsWith(`${flag}=`) ||
        argument.startsWith(`${flag}:`);
}

function readJsonOutputFile(jsonOutputFile: string): string | undefined {
    try {
        return fs.readFileSync(jsonOutputFile, 'utf8');
    } catch (error) {
        const code = (error as NodeJS.ErrnoException).code;
        if (code !== 'ENOENT') {
            extensionLogOutputChannel.warn(`Failed to read Azure Functions worker startup JSON: ${error}`);
        }
    }

    return undefined;
}

function readWorkerProcessId(discovery: WorkerProcessIdDiscovery): number | undefined {
    const contents = readJsonOutputFile(discovery.jsonOutputFile);
    if (contents === undefined) {
        return undefined;
    }

    // Core Tools appends newline-delimited JSON. For example:
    //   {"name":"dotnet-worker-startup","workerProcessId":4242}
    // Ignore content captured before this launch and use the latest valid worker event;
    // unrelated lines and a partially-written final line are expected while polling.
    const launchContents = contents.startsWith(discovery.initialContents)
        ? contents.slice(discovery.initialContents.length)
        : contents;
    let workerProcessId: number | undefined;
    for (const line of launchContents.split(/\r?\n/)) {
        if (!line) {
            continue;
        }

        let parsed: unknown;
        try {
            parsed = JSON.parse(line) as unknown;
        } catch {
            // The final NDJSON line may still be in flight.
            continue;
        }

        if (typeof parsed !== 'object' || parsed === null) {
            continue;
        }

        const event = parsed as { name?: unknown; workerProcessId?: unknown };
        if (event.name !== 'dotnet-worker-startup') {
            continue;
        }

        if (typeof event.workerProcessId !== 'number' ||
            !Number.isInteger(event.workerProcessId) ||
            event.workerProcessId <= 0 ||
            event.workerProcessId > MAX_WORKER_PROCESS_ID) {
            throw new Error(azureFunctionsInvalidProcessId(String(event.workerProcessId)));
        }

        workerProcessId = event.workerProcessId;
    }

    return workerProcessId;
}

async function waitForWorkerProcessId(discovery: WorkerProcessIdDiscovery, deadline: number, timeoutSeconds: number, signal: AbortSignal): Promise<number> {
    while (Date.now() < deadline) {
        throwIfAborted(signal);
        const workerProcessId = readWorkerProcessId(discovery);
        if (workerProcessId !== undefined) {
            return workerProcessId;
        }

        await delay(POLL_INTERVAL_MS, signal);
    }

    throw new Error(azureFunctionsWorkerStartupTimedOut(timeoutSeconds));
}

function getFuncHostCommandLine(invocation: FuncHostInvocation, args: string[], temporaryFolder?: string): string {
    const commandArgs = ['host', 'start', ...args];
    for (const argument of [invocation.command, ...commandArgs]) {
        assertNoTerminalControlCharacters(argument);
    }

    // These characters have the same literal meaning in the supported task shells.
    // Avoid resolving the configured shell when no argument needs shell-specific quoting.
    if ([invocation.command, ...commandArgs].every(argument => /^[A-Za-z0-9_./:-]+$/.test(argument))) {
        return [invocation.command, ...commandArgs].join(' ');
    }

    // cmd.exe can't carry "%" or "!" (see quoteFuncHostArgument). When they come from the OS temporary folder that
    // holds the generated worker metadata file, name that folder instead of blaming arguments the user never supplied.
    const temporaryFolderError = temporaryFolder !== undefined && /[%!]/.test(temporaryFolder)
        ? azureFunctionsTemporaryFolderCharacters(temporaryFolder)
        : undefined;
    const shell = getFuncHostTaskShell();
    if (shell === 'powershell') {
        return getPowerShellFuncHostCommandLine(invocation.command, commandArgs, temporaryFolderError);
    }

    if (shell === 'cmd' && temporaryFolderError) {
        throw new Error(temporaryFolderError);
    }

    return [invocation.command, ...commandArgs]
        .map(argument => quoteFuncHostArgument(argument, shell))
        .join(' ');
}

function quotePowerShellLiteral(value: string): string {
    // PowerShell treats typographic apostrophes as string delimiters too.
    return `'${value.replace(/['\u2018\u2019\u201A\u201B]/g, '$&$&')}'`;
}

function getPowerShellFuncHostCommandLine(command: string, args: string[], shimArgumentError?: string): string {
    // Tasks cross two independent boundaries: Windows' native -Command parsing and
    // PowerShell's call to func. Legacy native passing drops empty strings and consumes
    // quotes, whereas Standard passing requires the original strings. Resolve aliases
    // before choosing so a func.cmd shim gets cmd/CRT quoting even in PowerShell 7.
    // https://learn.microsoft.com/powershell/module/microsoft.powershell.core/about/about_parsing#passing-arguments-that-contain-quote-characters
    // Inline quoted tokens suppress Unix wildcard/tilde expansion; splatting loses
    // that protection even when the array was constructed from quoted literals.
    const literalArgs = args.map(quotePowerShellLiteral).join(' ');
    const legacyArgs = args.map(argument => quotePowerShellLiteral(quoteCmdArgument(argument))).join(' ');
    // npm's func.ps1 forwards $args to Node, reintroducing Unix expansion. Bypass
    // only its complete known token stream when Node is native; custom scripts
    // and functions must continue receiving their original arguments.
    // https://github.com/npm/cmd-shim/blob/main/lib/index.js
    const npmShimSource = String.raw`$basedir=Split-Path $MyInvocation.MyCommand.Definition -Parent
$exe=""
if ($PSVersionTable.PSVersion -lt "6.0" -or $IsWindows) {
  $exe=".exe"
}
$ret=0
if (Test-Path "$basedir/node$exe") {
  if ($MyInvocation.ExpectingInput) {
    $input | & "$basedir/node$exe" "$basedir/node_modules/azure-functions-core-tools/lib/main.js" $args
  } else {
    & "$basedir/node$exe" "$basedir/node_modules/azure-functions-core-tools/lib/main.js" $args
  }
  $ret=$LASTEXITCODE
} else {
  if ($MyInvocation.ExpectingInput) {
    $input | & "node$exe" "$basedir/node_modules/azure-functions-core-tools/lib/main.js" $args
  } else {
    & "node$exe" "$basedir/node_modules/azure-functions-core-tools/lib/main.js" $args
  }
  $ret=$LASTEXITCODE
}
exit $ret`.split('\n').map(quotePowerShellLiteral).join(' + [char]10 + ');
    const script = [
        '& {',
        `$command = Get-Command ${quotePowerShellLiteral(command)} -ErrorAction Stop;`,
        "while ($command.CommandType -eq 'Alias') { $command = $command.ResolvedCommand };",
        String.raw`$shim = $command.CommandType -eq 'Application' -and $command.Path -match '\.(cmd|bat)$';`,
        ...(args.some(argument => /[%!]/.test(argument))
            ? [`if ($shim) { [Console]::Error.WriteLine(${quotePowerShellLiteral(shimArgumentError ?? azureFunctionsPowerShellShimArgument)}); exit 1 };`]
            : []),
        // This preference does not exist in Windows PowerShell 5.1 or early PowerShell 7.
        '$passing = Get-Variable PSNativeCommandArgumentPassing -ValueOnly -ErrorAction SilentlyContinue;',
        // A policy-blocked script has no ScriptBlock. Keep its normal invocation/error path.
        "$npmShim = $command.CommandType -eq 'ExternalScript' -and [IO.Path]::GetFileName($command.Path) -eq 'func.ps1' -and $null -ne $command.ScriptBlock;",
        'if ($npmShim) {',
        'function Get-AspireShimTokens($text) { $tokens = $null; $null = [System.Management.Automation.Language.Parser]::ParseInput($text, [ref]$tokens, [ref]$null);',
        "($tokens | Where-Object { $_.Kind -notin 'Comment', 'NewLine', 'EndOfInput' } | ForEach-Object { $_.Text }) -join [char]0 };",
        `$npmShim = (Get-AspireShimTokens $command.ScriptBlock.ToString()) -ceq (Get-AspireShimTokens (${npmShimSource}));`,
        '};',
        "$native = $command.CommandType -eq 'Application';",
        'if ($npmShim) {',
        "$nodeName = if ($PSVersionTable.PSVersion -lt '6.0' -or $IsWindows) { 'node.exe' } else { 'node' };",
        '$nodePath = Join-Path ([IO.Path]::GetDirectoryName($command.Path)) $nodeName;',
        '$node = if (Test-Path -LiteralPath $nodePath) { Get-Command $nodePath -ErrorAction Stop } else { Get-Command $nodeName -ErrorAction Stop };',
        "while ($node.CommandType -eq 'Alias') { $node = $node.ResolvedCommand };",
        "$native = $node.CommandType -eq 'Application';",
        '};',
        // A batch shim needs an already-serialized cmd command line, including in Standard
        // mode. Scope the preference to this invocation; never change the terminal profile.
        "if ($shim) { $PSNativeCommandArgumentPassing = 'Legacy' };",
        'if ($npmShim -and $native) {',
        "$entryPoint = Join-Path ([IO.Path]::GetDirectoryName($command.Path)) 'node_modules/azure-functions-core-tools/lib/main.js';",
        `if (!$passing -or $passing -eq 'Legacy') { & $node "$entryPoint" ${legacyArgs} } else { & $node "$entryPoint" ${literalArgs} }`,
        "} elseif ($native -and ($shim -or !$passing -or $passing -eq 'Legacy')) {",
        `& $command ${legacyArgs}`,
        '} else {',
        `& $command ${literalArgs}`,
        '};',
        // Even a following type test resets $?, hiding a custom script/function failure.
        '$succeeded = $?;',
        "if ($command.CommandType -eq 'Application' -or $npmShim) { exit $LASTEXITCODE };",
        'if (!$succeeded) { exit 1 }',
        '}',
    ].join(' ');

    // VS Code hands -Command to Windows with verbatim arguments. Preserve the script's
    // double quotes through that outer boundary before PowerShell parses its literals.
    return process.platform === 'win32'
        ? script.replace(/(\\*)"/g, (_match: string, backslashes: string) => `${backslashes}${backslashes}\\"`)
        : script;
}

function quoteFuncHostArgument(argument: string, shell: Exclude<FuncHostTaskShell, 'powershell'>): string {
    // Keep ordinary flags and paths unchanged so the Azure Functions extension can
    // still inspect exact flag values before it flattens the array for ShellExecution.
    const isShellSafe = shell === 'posix' || shell === 'fish'
        ? /^[A-Za-z0-9_./:-]+$/.test(argument)
        : /^[A-Za-z0-9_./:\\-]+$/.test(argument);
    if (isShellSafe) {
        return argument;
    }

    if (shell === 'cmd') {
        // cmd.exe expands %NAME% even inside double quotes. There is no command-line
        // escape that preserves an arbitrary percent sequence before a .cmd shim runs.
        if (argument.includes('%')) {
            throw new Error(azureFunctionsCmdPercentArgument);
        }

        // Delayed expansion can be enabled by the terminal profile or the Command
        // Processor registry settings. No quoting form preserves arbitrary !
        // sequences through a .cmd shim under both expansion modes.
        if (argument.includes('!')) {
            throw new Error(azureFunctionsCmdDelayedExpansion);
        }

        return quoteCmdArgument(argument);
    }

    if (shell === 'fish') {
        // Fish only recognizes \' and \\ inside single quotes, so escape both before
        // wrapping the argument. See https://fishshell.com/docs/current/language.html#quotes.
        return `'${argument.replace(/[\\']/g, value => `\\${value}`)}'`;
    }

    return quoteShellArg(argument, 'linux');
}

function getSdkFunctionsHostInvocation(runCommand: string, runArguments: string): FuncHostInvocation & { args: string[] } {
    const commandName = (command: string): string => path.win32.basename(path.posix.basename(command)).toLowerCase();
    const isFuncCommand = (command: string): boolean => /^(?:func|func\.(?:exe|cmd|bat|ps1))$/.test(commandName(command));
    let tokens = parseSdkSerializedArguments(runArguments);
    let command = runCommand;
    if (/^cmd(?:\.exe)?$/.test(commandName(runCommand))) {
        // Microsoft.Azure.Functions.Worker.Sdk ComputeRunArguments emits:
        //   Windows: RunCommand=cmd, RunArguments=/C func start <SDK RunArguments>
        //   Unix:    RunCommand=func, RunArguments=start <SDK RunArguments>
        // Only unwrap this transport wrapper, preserving the exact selected Core Tools
        // command rather than replacing it with whichever `func` appears first on PATH.
        if (tokens[0]?.toLowerCase() !== '/c' || !tokens[1] || !isFuncCommand(tokens[1])) {
            throw new Error(azureFunctionsUnsupportedSdkInvocation);
        }
        command = tokens[1];
        tokens = tokens.slice(2);
    } else if (!isFuncCommand(runCommand)) {
        throw new Error(azureFunctionsUnsupportedSdkInvocation);
    }

    const startIndex = tokens[0]?.toLowerCase() === 'host' ? 1 : 0;
    if (tokens[startIndex]?.toLowerCase() !== 'start') {
        throw new Error(azureFunctionsUnsupportedSdkInvocation);
    }

    return {
        command,
        args: tokens.slice(startIndex + 1)
    };
}

function getFuncHostTaskShell(): FuncHostTaskShell {
    const platform = process.platform === 'win32' ? 'windows' : process.platform === 'darwin' ? 'osx' : 'linux';
    const terminalConfiguration = vscode.workspace.getConfiguration('terminal.integrated');
    const automationProfile = terminalConfiguration.get<TerminalProfileConfiguration | null>(`automationProfile.${platform}`);
    if (automationProfile) {
        return classifyFuncHostTaskShell(automationProfile) ?? throwUnsupportedTaskShell();
    }

    const defaultProfileName = terminalConfiguration.get<string>(`defaultProfile.${platform}`);
    if (defaultProfileName) {
        const profiles = terminalConfiguration.get<Record<string, TerminalProfileConfiguration | null>>(`profiles.${platform}`);
        const defaultProfile = profiles?.[defaultProfileName] ?? undefined;
        return classifyFuncHostTaskShell(defaultProfile, defaultProfileName) ?? throwUnsupportedTaskShell();
    }

    if (process.platform === 'win32') {
        // PowerShell is VS Code's Windows task-shell default when no automation or
        // default profile is configured.
        return 'powershell';
    }

    const loginShell = process.env.SHELL;
    if (!loginShell) {
        return 'posix';
    }

    return classifyFuncHostTaskShell({ path: loginShell }) ?? throwUnsupportedTaskShell();
}

function classifyFuncHostTaskShell(profile: TerminalProfileConfiguration | undefined, profileName?: string): FuncHostTaskShell | undefined {
    const paths = typeof profile?.path === 'string' ? [profile.path] : profile?.path ?? [];
    const identity = [profileName, profile?.source, ...paths].filter((value): value is string => !!value).join(' ').toLowerCase();

    if (identity.includes('powershell') || identity.includes('pwsh')) {
        return 'powershell';
    }

    if (identity.includes('command prompt') || /(?:^|[\\/\s])cmd(?:\.exe)?(?:$|\s)/.test(identity)) {
        return 'cmd';
    }

    if (/(?:^|[\\/\s])fish(?:\.exe)?(?:$|\s)/.test(identity)) {
        return 'fish';
    }

    if (identity.includes('git bash') || identity.includes('wsl') || identity.includes('cygwin') || identity.includes('msys') ||
        /(?:^|[\\/\s])(ba|da|a|z|fi|k)?sh(?:\.exe)?(?:$|\s)/.test(identity)) {
        return 'posix';
    }

    return undefined;
}

function throwUnsupportedTaskShell(): never {
    throw new Error(azureFunctionsUnsupportedTaskShell);
}

async function createNodeInspectorPortProbe(): Promise<NodeInspectorPortProbe> {
    return await new Promise<NodeInspectorPortProbe>((resolve, reject) => {
        const server = net.createServer();

        server.once('error', error => reject(new Error(azureFunctionsNodeInspectorPortAllocationFailed, { cause: error })));
        server.listen(0, NODE_INSPECTOR_HOST, () => {
            const address = server.address();
            if (typeof address !== 'object' || address === null) {
                server.close();
                reject(new Error(azureFunctionsNodeInspectorPortAllocationFailed));
                return;
            }

            let closePromise: Promise<void> | undefined;
            resolve({
                port: address.port,
                close: () => closePromise ??= new Promise<void>((resolveClose, rejectClose) => {
                    server.close(error => {
                        if (error) {
                            rejectClose(new Error(azureFunctionsNodeInspectorPortAllocationFailed, { cause: error }));
                            return;
                        }

                        resolveClose();
                    });
                })
            });
        });
    });
}

async function reserveNodeInspectorPort(): Promise<NodeInspectorPortReservation> {
    for (let attempt = 0; attempt < 20; attempt++) {
        const probe = await createNodeInspectorPortProbe();
        if (!reservedNodeInspectorPorts.has(probe.port)) {
            reservedNodeInspectorPorts.add(probe.port);
            let released = false;
            return {
                port: probe.port,
                // Keep the OS listener open until the task is ready to start. The Node worker
                // must bind this same port, so the listener cannot remain open after launch.
                releaseForLaunch: probe.close,
                release: () => {
                    if (released) {
                        return;
                    }

                    released = true;
                    reservedNodeInspectorPorts.delete(probe.port);
                    void probe.close().catch(error => extensionLogOutputChannel.error(
                        `Failed to release Azure Functions Node inspector port ${probe.port}: ${error}`));
                }
            };
        }

        await probe.close();
    }

    throw new Error(azureFunctionsNodeInspectorPortAllocationFailed);
}

export const azureFunctionsNodeDebuggerExtension: ResourceDebuggerExtension = {
    resourceType: 'azure-functions-node',
    debugAdapter: 'pwa-node',
    extensionId: null,
    getDisplayName: (launchConfig: ExecutableLaunchConfiguration) => {
        if (isAzureFunctionsNodeLaunchConfiguration(launchConfig)) {
            return `Azure Functions: ${path.basename(launchConfig.app_directory)}`;
        }

        return 'Azure Functions';
    },
    getSupportedFileTypes: () => ['.ts', '.js'],
    getProjectFile: (launchConfig) => {
        if (isAzureFunctionsNodeLaunchConfiguration(launchConfig)) {
            return launchConfig.app_directory;
        }

        throw new Error(invalidLaunchConfiguration(JSON.stringify(launchConfig)));
    },
    createDebugSessionConfigurationCallback: async (launchConfig, args, env, launchOptions, debugConfiguration: AspireResourceExtendedDebugConfiguration): Promise<void> => {
        if (!isAzureFunctionsNodeLaunchConfiguration(launchConfig)) {
            extensionLogOutputChannel.info(`The resource type was not azure-functions-node for ${JSON.stringify(launchConfig)}`);
            throw new Error(invalidLaunchConfiguration(JSON.stringify(launchConfig)));
        }

        if (!launchConfig.app_directory || !launchConfig.command) {
            throw new Error(invalidLaunchConfiguration(JSON.stringify(launchConfig)));
        }

        const dcpEnv = Object.fromEntries(
            (env ?? []).filter(e => e.value !== undefined).map(e => [e.name, e.value])
        );
        const effectiveEnv = {
            ...dcpEnv,
            ...debugConfiguration.env
        };

        if (!launchOptions.debug) {
            debugConfiguration.type = 'pwa-node';
            debugConfiguration.request = 'launch';
            debugConfiguration.runtimeExecutable = launchConfig.command;
            debugConfiguration.runtimeArgs = args ?? [];
            debugConfiguration.cwd = launchConfig.app_directory;
            debugConfiguration.env = effectiveEnv;
            debugConfiguration.noDebug = true;

            delete debugConfiguration.program;
            delete debugConfiguration.args;
            return;
        }

        const inspectorPortReservation = await reserveNodeInspectorPort();
        const debugPort = inspectorPortReservation.port;
        const debugEnv = {
            ...effectiveEnv,
            // Microsoft Learn documents Node Functions debugging as the Functions host
            // passing inspector arguments to the language worker with
            // `languageWorkers__node__arguments`, and the Azure Functions VS Code
            // extension uses the same setting for its "Attach to Node Functions" flow.
            // Keep this scoped to the VS Code debug task instead of modeling a resource
            // endpoint so normal `aspire start`, service discovery, and publish never
            // expose an inspector port.
            // See:
            // - https://learn.microsoft.com/azure/azure-functions/functions-reference-node#debugging
            // - https://github.com/microsoft/vscode-azurefunctions/blob/2f16b4b6ac536842ac69d06d088fdff47f7421e4/src/debug/NodeDebugProvider.ts
            [NODE_WORKER_ARGUMENTS_ENV]: `--inspect=${NODE_INSPECTOR_HOST}:${debugPort}`
        };

        // The Node worker uses the built-in JavaScript debugger, independently of the
        // .NET Functions build, worker-PID discovery, and Azure Functions extension.
        const task = new vscode.Task(
            { type: 'shell', task: 'azure-functions-node' },
            vscode.TaskScope.Workspace,
            `func: ${path.basename(launchConfig.app_directory)}`,
            'aspire',
            new vscode.ShellExecution(launchConfig.command, args ?? [], {
                cwd: launchConfig.app_directory,
                env: debugEnv
            })
        );
        task.presentationOptions = {
            reveal: vscode.TaskRevealKind.Always,
            panel: vscode.TaskPanelKind.Dedicated
        };

        let taskExecution: vscode.TaskExecution | undefined;
        let stopped = false;
        registerRunCleanup(debugConfiguration.runId, () => {
            stopped = true;
            taskExecution?.terminate();
            inspectorPortReservation.release();
        });
        try {
            await inspectorPortReservation.releaseForLaunch();
            if (stopped) {
                throw new Error(invalidLaunchConfiguration(JSON.stringify(launchConfig)));
            }

            taskExecution = await vscode.tasks.executeTask(task);
            // Cleanup can run while executeTask is pending. Do not leave that late
            // task running after its parent Aspire session has already stopped.
            if (stopped) {
                taskExecution.terminate();
                throw new Error(invalidLaunchConfiguration(JSON.stringify(launchConfig)));
            }
        } catch (error) {
            cleanupRun(debugConfiguration.runId);
            throw error;
        }

        debugConfiguration.type = 'pwa-node';
        debugConfiguration.request = 'attach';
        debugConfiguration.address = NODE_INSPECTOR_HOST;
        debugConfiguration.port = debugPort;
        debugConfiguration.restart = true;
        debugConfiguration.sourceMaps = true;
        debugConfiguration.continueOnAttach = true;
        if (launchConfig.language === 'typescript' && debugConfiguration.outFiles === undefined) {
            debugConfiguration.outFiles = [path.join(launchConfig.app_directory, 'dist/**/*.js')];
        }
        debugConfiguration.resolveSourceMapLocations = ['**', '!**/node_modules/**'];
        debugConfiguration.cwd = launchConfig.app_directory;

        delete debugConfiguration.program;
        delete debugConfiguration.args;
        delete debugConfiguration.console;
        delete debugConfiguration.env;
    }
};

export const azureFunctionsDebuggerExtension: ResourceDebuggerExtension = {
    resourceType: 'azure-functions',
    debugAdapter: 'coreclr',
    extensionId: csharpExtensionId,
    getDisplayName: (launchConfig: ExecutableLaunchConfiguration) => {
        if (isAzureFunctionsLaunchConfiguration(launchConfig) && launchConfig.project_path) {
            return `Azure Functions: ${path.basename(launchConfig.project_path)}`;
        }
        return 'Azure Functions';
    },
    getSupportedFileTypes: () => ['.cs', '.csproj'],
    getProjectFile: (launchConfig) => {
        if (isAzureFunctionsLaunchConfiguration(launchConfig)) {
            if (launchConfig.type === 'azure-functions-with-external-build.v1') {
                validateFunctionsExternalBuildMetadata(launchConfig);
            }
            return launchConfig.project_path;
        }
        throw new Error(invalidLaunchConfiguration('Azure Functions'));
    },
    createDebugSessionConfigurationCallback: async (launchConfig, args, env, launchOptions, debugConfiguration: AspireResourceExtendedDebugConfiguration): Promise<AlreadyStartedResourceDebugSession | void> => {
        if (!isAzureFunctionsLaunchConfiguration(launchConfig)) {
            throw new Error(invalidLaunchConfiguration('Azure Functions'));
        }
        if (launchConfig.type === 'azure-functions-with-external-build.v1') {
            validateFunctionsExternalBuildMetadata(launchConfig);
        }

        const rawArgs = [...(args ?? [])];
        let funcHostInvocation: FuncHostInvocation = { command: 'func' };
        // Validate caller-provided arguments before building the project. The final
        // argument list is quoted again after generated Core Tools flags are appended.
        getFuncHostCommandLine(funcHostInvocation, rawArgs);

        const runId = debugConfiguration.runId;
        const projectPath = launchConfig.project_path;
        const dotNetService = new DotNetService(launchOptions.debugSession, {
            buildEnvironmentSuppress: getBuildEnvironmentSuppress(launchConfig),
        });
        let buildOutputPath: string;
        if (launchConfig.type === 'azure-functions-with-external-build.v1') {
            // This contract is emitted only after Aspire's coordinated build completes.
            // Even forceBuild must not replace that build or evaluate with runtime-only env.
            // ComputeRunArguments supplies both the host directory and SDK-only host options.
            // Aspire leaves those SDK arguments to this launcher for external-build IDE runs.
            let properties: Awaited<ReturnType<DotNetService['getDotNetProjectRunProperties']>>;
            try {
                properties = await dotNetService.getDotNetProjectRunProperties(
                    projectPath,
                    launchConfig.build_configuration,
                    launchConfig.build_environment,
                    launchConfig.build_working_directory);
            } catch {
                // MSBuild diagnostics can echo build properties, including secrets. Do not
                // serialize the launch payload or propagate its raw evaluation error.
                throw new Error(azureFunctionsExternalBuildEvaluationFailed(projectPath));
            }
            if (!isAbsoluteFunctionsPath(properties.targetPath) || !isAbsoluteFunctionsPath(properties.runWorkingDirectory)) {
                throw new Error(azureFunctionsInvalidExternalBuildConfiguration);
            }
            const sdkInvocation = getSdkFunctionsHostInvocation(properties.runCommand, properties.runArguments);
            funcHostInvocation = { command: sdkInvocation.command };
            getFuncHostCommandLine(funcHostInvocation, sdkInvocation.args);
            rawArgs.unshift(...normalizeSdkFunctionsHostArguments(sdkInvocation.args, rawArgs, launchConfig.launch_profile_port));
            getFuncHostCommandLine(funcHostInvocation, rawArgs);
            if (!fs.existsSync(properties.targetPath)) {
                throw new Error(prebuiltProjectOutputMissing(projectPath, properties.targetPath));
            }
            buildOutputPath = properties.runWorkingDirectory;
            if (!fs.existsSync(buildOutputPath)) {
                throw new Error(prebuiltProjectOutputMissing(projectPath, buildOutputPath));
            }
        } else {
            // Legacy hosting packages do not coordinate Functions builds. Always build,
            // since path resources need not be AppHost ProjectReferences and may be stale.
            extensionLogOutputChannel.info(`Building Azure Functions project before starting func host: ${projectPath}`);
            await dotNetService.buildDotNetProject(projectPath);
            const targetPath = await dotNetService.getDotNetTargetPath(projectPath);
            buildOutputPath = path.dirname(targetPath);
        }
        extensionLogOutputChannel.info(`Starting Azure Functions project with a registered func task: ${projectPath} (buildPath: ${buildOutputPath})`);

        // ShellExecution inherits the VS Code process environment. Only add the
        // DCP-specific values so the task environment stays equivalent to the old path.
        const dcpEnv = Object.fromEntries(
            (env ?? []).filter(e => e.value !== undefined).map(e => [e.name, e.value])
        );
        await activateAzureFunctionsExtension();
        const state = createFuncRunState(runId);
        registerRunCleanup(runId, () => {
            void cleanupFuncRun(state);
        });
        // Waiting for a stopping launch to release a shared worker startup file counts against the startup timeout.
        const timeoutSeconds = getPickProcessTimeoutSeconds();
        const startupDeadline = Date.now() + timeoutSeconds * 1_000;
        const jsonOutputFileArgument = getJsonOutputFileArgument(rawArgs);
        let workerProcessIdDiscovery: WorkerProcessIdDiscovery;
        let ownedJsonOutputFileArgument: string | undefined;
        let temporaryFolder: string | undefined;
        if (jsonOutputFileArgument) {
            const jsonOutputFile = path.resolve(buildOutputPath, jsonOutputFileArgument);
            let claim: JsonOutputFileClaimResult;
            try {
                claim = await claimJsonOutputFile(state, getJsonOutputFileKey(jsonOutputFile), startupDeadline);
            } catch (error) {
                cleanupRun(runId);
                throw error;
            }
            if (claim !== 'claimed') {
                cleanupRun(runId);
                throw new Error(claim === 'in-use'
                    ? azureFunctionsJsonOutputFileInUse(jsonOutputFile)
                    : azureFunctionsJsonOutputFileHeldByStoppedLaunch(jsonOutputFile));
            }

            workerProcessIdDiscovery = {
                jsonOutputFile,
                initialContents: readJsonOutputFile(jsonOutputFile) ?? ''
            };
        } else {
            // Keep this directory out of the Functions script root (the build output). The Functions host restarts when a
            // directory appears in or disappears from the script root, and the restarted host sends its function loads
            // to the same .NET isolated worker again, which rejects them ("A function with the id ... already exists"),
            // so every invocation fails until the host exits:
            // https://github.com/Azure/azure-functions-host/issues/12272
            // Replicas sharing one output directory, and cleanup that Windows delays while Core Tools still holds the
            // file, would otherwise change the root's directories while another host is running.
            const tempDirectory = fs.mkdtempSync(path.join(os.tmpdir(), 'aspire-functions-worker-'));
            state.ownedTempDirectory = tempDirectory;
            temporaryFolder = path.dirname(tempDirectory);
            const jsonOutputFile = path.join(tempDirectory, 'worker-startup.json');
            workerProcessIdDiscovery = { jsonOutputFile, initialContents: '' };
            // Core Tools accepts forward slashes on Windows too. They keep a typical temp path free of characters that
            // need task-shell quoting. A temporary folder containing "%" or "!" can't be passed through cmd.exe at all;
            // getFuncHostCommandLine reports the folder in that case.
            ownedJsonOutputFileArgument = jsonOutputFile.split(path.sep).join('/');
        }
        if (launchOptions.debug) {
            ensureFlagEnabled(rawArgs, '--dotnet-isolated-debug');
        }
        ensureFlagEnabled(rawArgs, '--enable-json-output');
        if (ownedJsonOutputFileArgument) {
            rawArgs.push('--json-output-file', ownedJsonOutputFileArgument);
        }

        let commandLine: string;
        try {
            commandLine = getFuncHostCommandLine(funcHostInvocation, rawArgs, temporaryFolder);
        } catch (error) {
            cleanupRun(runId);
            throw error;
        }

        state.task = createFuncTask(rawArgs, commandLine, buildOutputPath, dcpEnv);
        let completeSession: ((exitCode: number) => void) | undefined;
        let completed = false;
        const complete = (exitCode: number): void => {
            if (completed) {
                return;
            }

            completed = true;
            completeSession?.(exitCode);
        };

        // Register both process listeners before executeTask so a fast task start or
        // exit cannot race listener registration. Before executeTask resolves, task
        // object identity identifies this launch; afterward only its exact execution
        // is accepted.
        state.taskStartSubscription = vscode.tasks.onDidStartTaskProcess(event => {
            if (state.taskExecution && event.execution !== state.taskExecution) {
                return;
            }
            if (!state.taskExecution && event.execution.task !== state.task) {
                return;
            }

            setTaskExecution(state, event.execution);
            state.taskProcessId = event.processId;
            state.resolveTaskStarted();
        });
        state.taskEndSubscription = vscode.tasks.onDidEndTaskProcess(event => {
            if (state.taskExecution && event.execution !== state.taskExecution) {
                return;
            }
            if (!state.taskExecution && event.execution.task !== state.task) {
                return;
            }
            if (state.taskExitCode !== undefined) {
                return;
            }

            setTaskExecution(state, event.execution);
            state.taskExitCode = event.exitCode ?? 0;
            state.startupAbortController.abort(createTaskExitError(state.taskExitCode));
            state.resolveTaskExited(state.taskExitCode);
            // The listener outlives cleanup while a claimed worker startup file waits for this exit, and nothing is left
            // to clean up then.
            if (!state.cleanup) {
                cleanupRun(runId);
            }
            if (!launchOptions.debug && completeSession && !state.stopRequested) {
                let normalizedExitCode = state.taskExitCode;
                // Exit code 143 is SIGTERM on macOS and Linux, matching the normal
                // debug-adapter termination path in adapterTracker.
                if ((process.platform === 'darwin' || process.platform === 'linux') && normalizedExitCode === 143) {
                    normalizedExitCode = 0;
                }
                complete(normalizedExitCode);
            }
        });

        try {
            const startupTimedOut = new Promise<never>((_, reject) => {
                state.startupTimeout = setTimeout(() => reject(new Error(launchOptions.debug
                    ? azureFunctionsWorkerStartupTimedOut(timeoutSeconds)
                    : azureFunctionsHostStartupTimedOut(timeoutSeconds, getFuncHostPort(rawArgs)))), Math.max(0, startupDeadline - Date.now()));
            });
            state.taskLaunchStarted = true;
            try {
                const taskExecution = vscode.tasks.executeTask(state.task).then(execution => {
                    setTaskExecution(state, execution);
                    if (state.startupAbortController.signal.aborted && state.taskExitCode === undefined) {
                        requestFuncTaskTermination(state, execution);
                    }
                    return execution;
                });
                state.taskLaunch = taskExecution;
                await Promise.race([taskExecution, startupTimedOut]);
            } catch (error) {
                completeTaskExecutionDiscovery(state);
                throw error;
            }
            if (!state.taskProcessId) {
                await Promise.race([
                    state.taskStarted,
                    state.taskExited.then(exitCode => Promise.reject(createTaskExitError(exitCode))),
                    startupTimedOut
                ]);
            }

            const workerProcessId = waitForWorkerProcessId(
                workerProcessIdDiscovery,
                startupDeadline,
                timeoutSeconds,
                state.startupAbortController.signal);
            const readiness = launchOptions.debug
                ? workerProcessId
                : Promise.all([
                    waitForFuncHostRunning(
                        getFuncHostPort(rawArgs),
                        startupDeadline,
                        timeoutSeconds,
                        state.startupAbortController.signal),
                    workerProcessId
                ]).then(([, processId]) => processId);
            const processId = await Promise.race([
                readiness,
                state.taskExited.then(exitCode => Promise.reject(createTaskExitError(exitCode))),
                startupTimedOut
            ]);
            if (launchOptions.debug && state.taskExitCode !== undefined) {
                throw createTaskExitError(state.taskExitCode);
            }
            if (state.taskExitCode === undefined) {
                state.workerProcessId = processId;
            }
            extensionLogOutputChannel.info(`Azure Functions process started for runId ${runId} (PID: ${processId})`);

            if (!launchOptions.debug) {
                const termination = new Promise<number>(resolve => completeSession = resolve);
                if (state.taskExitCode !== undefined) {
                    let normalizedExitCode = state.taskExitCode;
                    if ((process.platform === 'darwin' || process.platform === 'linux') && normalizedExitCode === 143) {
                        normalizedExitCode = 0;
                    }
                    complete(normalizedExitCode);
                }

                return {
                    id: runId,
                    processId,
                    session: { id: runId } as vscode.DebugSession,
                    stopSession: () => {
                        if (!state.stop) {
                            state.stopRequested = true;
                            cleanupRun(runId);
                            state.stop = (state.cleanup ?? Promise.resolve()).then(() => complete(-1));
                        }

                        return state.stop;
                    },
                    termination
                };
            }

            debugConfiguration.type = 'coreclr';
            debugConfiguration.request = 'attach';
            debugConfiguration.processId = String(processId);

            delete debugConfiguration.program;
            delete debugConfiguration.args;
            delete debugConfiguration.cwd;
            delete debugConfiguration.console;
            delete debugConfiguration.env;
        } catch (error) {
            completeTaskExecutionDiscovery(state);
            cleanupRun(runId);
            if (state.taskExitCode !== undefined) {
                throw createTaskExitError(state.taskExitCode);
            }
            throw error;
        } finally {
            if (state.startupTimeout) {
                clearTimeout(state.startupTimeout);
                state.startupTimeout = undefined;
            }
            state.taskStartSubscription?.dispose();
            state.taskStartSubscription = undefined;
        }
    }
};

export const externalBuildAzureFunctionsDebuggerExtension: ResourceDebuggerExtension = {
    ...azureFunctionsDebuggerExtension,
    resourceType: 'azure-functions-with-external-build.v1',
    getSupportedFileTypes: () => ['.csproj', '.fsproj', '.vbproj']
};

function isAbsoluteFunctionsPath(value: unknown): value is string {
    return typeof value === 'string' && value.trim().length > 0 && !value.includes('\0') && path.isAbsolute(value);
}

function validateFunctionsExternalBuildMetadata(configuration: AzureFunctionsExternalBuildLaunchConfiguration): void {
    const environment = configuration.build_environment;
    if (configuration.suppress_build !== true ||
        !isAbsoluteFunctionsPath(configuration.project_path) ||
        !isAbsoluteFunctionsPath(configuration.build_working_directory) ||
        (configuration.launch_profile_port !== undefined &&
            (!Number.isInteger(configuration.launch_profile_port) ||
                configuration.launch_profile_port <= 0 || configuration.launch_profile_port > 65535)) ||
        (configuration.mode !== undefined && configuration.mode !== 'Debug' && configuration.mode !== 'NoDebug') ||
        (configuration.build_configuration !== undefined &&
            (typeof configuration.build_configuration !== 'string' ||
                configuration.build_configuration.trim().length === 0 ||
                /[\0\r\n]/.test(configuration.build_configuration))) ||
        (environment !== undefined &&
            (!environment || typeof environment !== 'object' || Array.isArray(environment) ||
                Object.entries(environment).some(([name, value]) =>
                    name.trim().length === 0 || /[=\0]/.test(name) ||
                    typeof value !== 'string' || value.includes('\0'))))) {
        throw new Error(azureFunctionsInvalidExternalBuildConfiguration);
    }
}
