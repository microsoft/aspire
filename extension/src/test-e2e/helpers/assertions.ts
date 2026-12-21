import * as fs from 'fs';
import * as http from 'http';
import * as https from 'https';
import * as path from 'path';
import type { AspireAppHostState as AppHostState, AspireDebugSessionState, AspireExtensionE2EControlStatus as ExtensionE2EControlStatus, AspireExtensionE2EStateFile as ExtensionE2EStateFile, AspireExtensionE2ETaskProcessEvent as TaskProcessEvent, AspireExtensionStateSnapshot as ExtensionStateSnapshot, AspireResourceState as ResourceState } from '../../types/extensionApi';
import { getDebugConsoleStreamKey, redactDashboardLoginTokens } from '../../testing/dashboardLoginTokenRedaction';
import { getControlFilePath, getDevCertPath, getPrimaryAppHostProjectPath, getRunId, getStateFilePath, getWorkspaceRoot } from './paths';

type CommandInvocation = ExtensionE2EStateFile['commandInvocations'][number];
type BrowserDebugSession = ExtensionE2EStateFile['browserDebugSessions'][number];
interface DebugConsoleLine {
    readonly category: ExtensionE2EStateFile['debugConsoleOutputs'][number]['category'];
    readonly text: string;
}
interface Deadline {
    readonly started: number;
    readonly timeoutMs: number;
}

let controlRevision = Date.now();
let atomicWriteSequence = 0;
let workspaceFolderOpened = false;

export async function waitForRepositoryIdle(timeoutMs = 120000): Promise<ExtensionE2EStateFile> {
    return await waitForExtensionState(file => file.state.isWorkspaceAppHostDiscoveryComplete && !file.state.isRepositoryLoading, 'repository to become idle', timeoutMs);
}

export async function waitForWorkspaceAppHost(timeoutMs = 120000): Promise<ExtensionE2EStateFile> {
    return await waitForWorkspaceAppHostCandidate(getPrimaryAppHostProjectPath(), timeoutMs);
}

/**
 * Waits for discovery to surface a specific AppHost.
 *
 * Opening the workspace folder is part of the wait rather than a precondition: discovery does not
 * run at all while the harness still has its own folder open, so a caller that skips it observes an
 * empty candidate list until the timeout.
 */
export async function waitForWorkspaceAppHostCandidate(appHostPath: string, timeoutMs = 120000): Promise<ExtensionE2EStateFile> {
    const deadline = createDeadline(timeoutMs);
    await ensureWorkspaceFolderOpen(deadline);
    return await waitForExtensionState(
        file => file.state.workspaceAppHostCandidatePaths.some(candidate => isSamePath(candidate, appHostPath)),
        `workspace AppHost candidate '${appHostPath}'`,
        getRemainingTimeout(deadline, `workspace AppHost candidate '${appHostPath}'`));
}

export async function waitForSelectedWorkspaceAppHost(appHostPath = getPrimaryAppHostProjectPath(), timeoutMs = 120000): Promise<ExtensionE2EStateFile> {
    const deadline = createDeadline(timeoutMs);
    await ensureWorkspaceFolderOpen(deadline);
    return await waitForExtensionState(
        file => file.state.workspaceAppHostPath !== undefined && isSamePath(file.state.workspaceAppHostPath, appHostPath),
        `selected workspace AppHost '${appHostPath}'`,
        getRemainingTimeout(deadline, `selected workspace AppHost '${appHostPath}'`));
}

export async function waitForRunningAppHost(timeoutMs = 180000): Promise<ExtensionE2EStateFile> {
    return await waitForExtensionState(file => findRunningAppHost(file.state) !== undefined, 'running AppHost', timeoutMs);
}

export async function waitForAppHostLaunching(appHostPath = getPrimaryAppHostProjectPath(), timeoutMs = 60000): Promise<ExtensionE2EStateFile> {
    return await waitForExtensionState(
        file => file.state.launchingPaths.some(launchingPath => isSamePath(launchingPath, appHostPath)),
        `AppHost '${appHostPath}' to enter launching state`,
        timeoutMs);
}

export async function waitForNoRunningAppHost(timeoutMs = 90000, appHostPath = getPrimaryAppHostProjectPath()): Promise<ExtensionE2EStateFile> {
    return await waitForExtensionState(
        file =>
            findRunningAppHost(file.state, appHostPath) === undefined
            && !file.state.launchingPaths.some(launchingPath => isSamePath(launchingPath, appHostPath))
            && !file.state.stoppingPaths.some(stoppingPath => isSamePath(stoppingPath, appHostPath)),
        `AppHost '${appHostPath}' to stop`,
        timeoutMs);
}

export async function waitForResource(resourceName: string, timeoutMs = 120000): Promise<ExtensionE2EStateFile> {
    return await waitForExtensionState(file => getResources(file.state).some(resource => isResourceMatch(resource, resourceName)), `resource '${resourceName}'`, timeoutMs);
}

export async function waitForResourceState(resourceName: string, states: readonly string[], timeoutMs = 120000): Promise<ExtensionE2EStateFile> {
    return await waitForExtensionState(file => getResources(file.state).some(resource => isResourceMatch(resource, resourceName) && resource.state !== null && states.includes(resource.state)), `resource '${resourceName}' state ${states.join(' or ')}`, timeoutMs);
}

export async function waitForRunningResourceWithUrl(resourceName: string, protocol: string, timeoutMs = 120000): Promise<ExtensionE2EStateFile> {
    return await waitForExtensionState(file => {
        const resource = findResource(file.state, resourceName);
        return resource?.state === 'Running'
            && resource.urls?.some(url => new URL(url.url).protocol === protocol) === true;
    }, `resource '${resourceName}' to be Running with a '${protocol}' URL`, timeoutMs);
}

export async function waitForDashboardUrl(timeoutMs = 120000): Promise<ExtensionE2EStateFile> {
    return await waitForExtensionState(file => typeof file.dashboardUrl === 'string' && file.dashboardUrl.length > 0, 'dashboard URL', timeoutMs);
}

/**
 * Waits for the AppHost debug session to report startup completion.
 *
 * Fails as soon as an observed session for the AppHost ends before completing startup, unless the AppHost is
 * still launching or a newer debug launch for it has been recorded (an intentional restart). Without this, a crashed AppHost keeps
 * the caller polling for its full timeout and a shard of such waits can exhaust the E2E process timeout
 * before Mocha writes any failure details.
 */
export async function waitForDebugSessionStartup(appHostPath = getPrimaryAppHostProjectPath(), timeoutMs = 180000): Promise<ExtensionE2EStateFile> {
    let observedLaunchSequence: number | undefined;
    return await waitForExtensionState(
        file => file.state.debugSessions.some(session => isDebugSessionForAppHost(session, appHostPath) && session.startupCompleted),
        'debug AppHost startup',
        timeoutMs,
        file => {
            const latestLaunchSequence = getLatestDebugLaunchSequence(file, appHostPath);
            if (file.state.debugSessions.some(session => isDebugSessionForAppHost(session, appHostPath))) {
                observedLaunchSequence = latestLaunchSequence;
                return undefined;
            }

            if (observedLaunchSequence === undefined) {
                return undefined;
            }

            if (latestLaunchSequence > observedLaunchSequence) {
                observedLaunchSequence = undefined;
                return undefined;
            }

            // Keep the observation while the AppHost is launching: if the flag clears without a newer launch or
            // session, the observed session still ended before startup completed.
            if (file.state.launchingPaths.some(launchingPath => isSamePath(launchingPath, appHostPath))) {
                return undefined;
            }

            return `The debug session for AppHost '${appHostPath}' ended before startup completed.\n`
                + `Last debug console output:\n${formatRecentDebugConsoleOutput(file, appHostPath)}`;
        });
}

export async function waitForDebugDashboardUrl(appHostPath = getPrimaryAppHostProjectPath(), timeoutMs = 120000): Promise<ExtensionE2EStateFile> {
    return await waitForExtensionState(file => file.state.debugSessions.some(session => isDebugSessionForAppHost(session, appHostPath) && typeof session.dashboardUrl === 'string' && session.dashboardUrl.length > 0), 'debug dashboard URL', timeoutMs);
}

export async function waitForHttpText(url: string, expectedText: string, timeoutMs = 120000, descriptionUrl = sanitizeUrlForDiagnostics(url)): Promise<string> {
    const started = Date.now();
    let lastError: string | undefined;

    while (Date.now() - started < timeoutMs) {
        try {
            const { body } = await getHttpResponse(url);
            if (body.includes(expectedText)) {
                return expectedText;
            }

            lastError = `response did not contain '${expectedText}': ${body}`;
        }
        catch (error) {
            lastError = error instanceof Error ? error.message : String(error);
        }

        await new Promise(resolve => setTimeout(resolve, 500));
    }

    throw new Error(`Timed out waiting for ${descriptionUrl} to return '${expectedText}'. Last error: ${lastError ?? '<none>'}`);
}

export async function waitForNoDebugSessions(timeoutMs = 90000): Promise<ExtensionE2EStateFile> {
    return await waitForExtensionState(file => file.state.debugSessions.length === 0, 'debug sessions to stop', timeoutMs);
}

export async function waitForBrowserDebugSession(timeoutMs = 120000): Promise<BrowserDebugSession> {
    const file = await waitForExtensionState(
        stateFile => stateFile.browserDebugSessions.some(session => session.parentSessionType === 'aspire'),
        'dashboard browser debug session to start',
        timeoutMs);
    const session = file.browserDebugSessions.find(candidate => candidate.parentSessionType === 'aspire');
    if (!session) {
        throw new Error('Dashboard browser debug session was not found even though the state predicate matched.');
    }

    return session;
}

export async function waitForNoBrowserDebugSessions(timeoutMs = 120000): Promise<ExtensionE2EStateFile> {
    return await waitForExtensionState(file => file.browserDebugSessions.length === 0, 'browser debug sessions to terminate', timeoutMs);
}

export function getBrowserDebugSessions(): readonly BrowserDebugSession[] {
    return readStateFile().browserDebugSessions;
}

export async function waitForTaskProcessEvent(
    predicate: (event: TaskProcessEvent) => boolean,
    description: string,
    timeoutMs = 60000,
    afterSequence = 0,
): Promise<TaskProcessEvent> {
    const file = await waitForExtensionState(
        stateFile => stateFile.taskProcessEvents.some(event => event.sequence > afterSequence && predicate(event)),
        description,
        timeoutMs);
    const event = file.taskProcessEvents.find(candidate => candidate.sequence > afterSequence && predicate(candidate));
    if (!event) {
        throw new Error(`Task process event '${description}' was not found even though the state predicate matched.`);
    }

    return event;
}

export function getTaskProcessEventCount(): number {
    return Math.max(0, ...readStateFile().taskProcessEvents.map(event => event.sequence));
}

export async function waitForCommandOutcome(command: string, outcome: CommandInvocation['outcome'], timeoutMs = 60000, afterInvocationSequence = 0): Promise<CommandInvocation> {
    const file = await waitForExtensionState(stateFile => stateFile.commandInvocations.some(event => event.command === command && event.sequence > afterInvocationSequence && event.outcome === outcome), `${command} ${outcome} outcome`, timeoutMs);
    const event = file.commandInvocations.find(candidate => candidate.command === command && candidate.sequence > afterInvocationSequence && candidate.outcome === outcome);
    if (!event) {
        throw new Error(`Command '${command}' did not produce '${outcome}' even though the state predicate matched.`);
    }

    return event;
}

export function getCommandInvocationCount(command?: string): number {
    const file = readStateFile();
    const matchingEvents = command
        ? file.commandInvocations.filter(event => event.command === command)
        : file.commandInvocations;

    return Math.max(0, ...matchingEvents.map(event => event.sequence));
}

export function getStoppingPathEventCount(): number {
    return Math.max(0, ...readStateFile().stoppingPathEvents.map(event => event.sequence));
}

export async function waitForStoppingPathEvent(appHostPath: string, state: 'entered' | 'left', afterSequence: number, timeoutMs = 60000): Promise<ExtensionE2EStateFile['stoppingPathEvents'][number]> {
    const file = await waitForExtensionState(
        stateFile => stateFile.stoppingPathEvents.some(event => event.sequence > afterSequence && event.state === state && isSamePath(event.appHostPath, appHostPath)),
        `AppHost '${appHostPath}' stopping path ${state} event`,
        timeoutMs);
    const event = file.stoppingPathEvents.find(candidate => candidate.sequence > afterSequence && candidate.state === state && isSamePath(candidate.appHostPath, appHostPath));
    if (!event) {
        throw new Error(`Stopping path '${state}' event for '${appHostPath}' was not found even though the state predicate matched.`);
    }

    return event;
}

export async function waitForTerminalCommand(
    predicate: (event: ExtensionE2EStateFile['terminalCommands'][number]) => boolean,
    description: string,
    timeoutMs = 60000,
    afterCommandSequence = 0,
): Promise<ExtensionE2EStateFile['terminalCommands'][number]> {
    const file = await waitForExtensionState(stateFile => stateFile.terminalCommands.some(event => event.sequence > afterCommandSequence && predicate(event)), description, timeoutMs);
    const event = file.terminalCommands.find(candidate => candidate.sequence > afterCommandSequence && predicate(candidate));
    if (!event) {
        throw new Error(`Terminal command '${description}' was not found even though the state predicate matched.`);
    }

    return event;
}

export function getTerminalCommandCount(): number {
    return Math.max(0, ...readStateFile().terminalCommands.map(event => event.sequence));
}

export async function waitForDebugLaunch(
    predicate: (event: ExtensionE2EStateFile['debugLaunches'][number]) => boolean,
    description: string,
    timeoutMs = 60000,
    afterLaunchSequence = 0,
): Promise<ExtensionE2EStateFile['debugLaunches'][number]> {
    const file = await waitForExtensionState(stateFile => stateFile.debugLaunches.some(event => event.sequence > afterLaunchSequence && predicate(event)), description, timeoutMs);
    const event = file.debugLaunches.find(candidate => candidate.sequence > afterLaunchSequence && predicate(candidate));
    if (!event) {
        throw new Error(`Debug launch '${description}' was not found even though the state predicate matched.`);
    }

    return event;
}

export function getDebugLaunchCount(): number {
    return Math.max(0, ...readStateFile().debugLaunches.map(event => event.sequence));
}

export async function waitForDebugConsoleOutput(
    expectedText: string,
    appHostPath = getPrimaryAppHostProjectPath(),
    timeoutMs = 60000,
    afterSequence = 0): Promise<ExtensionE2EStateFile['debugConsoleOutputs'][number]> {
    const file = await waitForExtensionState(
        stateFile => stateFile.debugConsoleOutputs.some(event =>
            event.sequence > afterSequence &&
            event.appHostPath !== undefined &&
            isSamePath(event.appHostPath, appHostPath) &&
            event.output.includes(expectedText)),
        `debug console output containing '${expectedText}'`,
        timeoutMs);
    const event = file.debugConsoleOutputs.find(candidate =>
        candidate.sequence > afterSequence &&
        candidate.appHostPath !== undefined &&
        isSamePath(candidate.appHostPath, appHostPath) &&
        candidate.output.includes(expectedText));
    if (!event) {
        throw new Error(`Debug console output containing '${expectedText}' was not found even though the state predicate matched.`);
    }

    return event;
}

export function getDebugConsoleOutputCount(): number {
    return Math.max(0, ...readStateFile().debugConsoleOutputs.map(event => event.sequence));
}

export function getTreeAppHostLabel(state: ExtensionStateSnapshot): string {
    return state.workspaceAppHostName ?? path.basename(getPrimaryAppHostProjectPath());
}

export function getResources(state: ExtensionStateSnapshot): readonly ResourceState[] {
    const runningAppHost = findRunningAppHost(state);
    return state.workspaceResources.length > 0 ? state.workspaceResources : runningAppHost?.resources ?? [];
}

export function findResource(state: ExtensionStateSnapshot, resourceName: string): ResourceState | undefined {
    return getResources(state).find(resource => isResourceMatch(resource, resourceName));
}

export function findRunningAppHost(state: ExtensionStateSnapshot, appHostPath = getPrimaryAppHostProjectPath()): AppHostState | undefined {
    return state.workspaceAppHost && isSamePath(state.workspaceAppHost.appHostPath, appHostPath)
        ? state.workspaceAppHost
        : state.appHosts.find(appHost => isSamePath(appHost.appHostPath, appHostPath));
}

export async function waitForExtensionState(
    predicate: (file: ExtensionE2EStateFile) => boolean,
    description: string,
    timeoutMs = 60000,
    getTerminalFailure?: (file: ExtensionE2EStateFile) => string | undefined,
): Promise<ExtensionE2EStateFile> {
    const started = Date.now();
    let lastState: ExtensionE2EStateFile | undefined;
    let lastError: Error | undefined;

    while (Date.now() - started < timeoutMs) {
        let terminalFailure: string | undefined;
        try {
            const file = readStateFile();
            lastState = file;
            if (predicate(file)) {
                return file;
            }

            terminalFailure = getTerminalFailure?.(file);
        }
        catch (error) {
            lastError = error instanceof Error ? error : new Error(String(error));
        }

        if (terminalFailure !== undefined) {
            throw new Error(`Stopped waiting for ${description} after ${Date.now() - started}ms: ${terminalFailure}\nLast state: ${formatStateFileForDiagnostics(lastState)}`);
        }

        await delay(200);
    }

    throw new Error(`Timed out after ${timeoutMs}ms waiting for ${description}.\nLast error: ${lastError?.message ?? '<none>'}\nLast state: ${formatStateFileForDiagnostics(lastState)}`);
}

/**
 * Serializes the state file for a failure message. Mocha prints failure messages to the CI log and records them in
 * mocha.json, but the state file keeps full dashboard URLs because tests use them to sign in. Every dashboardUrl is
 * reduced to its origin, as scripts/run-e2e.js does for the uploaded state file, and any remaining dashboard login
 * token, for example in a resource URL or in proof output, is redacted.
 */
function formatStateFileForDiagnostics(file: ExtensionE2EStateFile | undefined): string {
    if (file === undefined) {
        return '<none>';
    }

    return redactDashboardLoginTokens(JSON.stringify(
        file,
        (key, value: unknown) => key === 'dashboardUrl' && typeof value === 'string' && value.length > 0
            ? getUrlOriginForDiagnostics(value)
            : value,
        2));
}

function getUrlOriginForDiagnostics(url: string): string {
    try {
        return new URL(url).origin;
    }
    catch {
        return '<redacted>';
    }
}

export function readStateFile(): ExtensionE2EStateFile {
    const maxAttempts = process.platform === 'win32' ? 10 : 1;
    for (let attempt = 1; ; attempt++) {
        try {
            const stateFile = JSON.parse(fs.readFileSync(getStateFilePath(), 'utf8')) as ExtensionE2EStateFile;
            // An extension host left behind by an earlier run keeps writing this file, so reject a
            // foreign snapshot rather than asserting against another run's state. Waiters retry on
            // a throw, which lets the intended host's next write win.
            const runId = getRunId();
            if (runId !== undefined && stateFile.runId !== undefined && stateFile.runId !== runId) {
                throw new Error(
                    `The E2E state file was written by run '${stateFile.runId}' but this run is '${runId}'. `
                    + 'An extension host from an earlier run is still writing to it; close leftover VS Code instances.');
            }

            return stateFile;
        }
        catch (error) {
            if (attempt >= maxAttempts || !isRetryableStateFileReadError(error)) {
                throw error;
            }

            sleepSynchronously(25);
        }
    }
}

async function ensureWorkspaceFolderOpen(deadline: Deadline): Promise<void> {
    if (workspaceFolderOpened) {
        return;
    }

    const expectedPath = getWorkspaceRoot();
    if (await tryWaitForWorkspaceFolder(expectedPath, deadline, 5000)) {
        workspaceFolderOpened = true;
        return;
    }

    const openWorkspaceStatus = await applyE2eControl(
        { command: { name: 'openWorkspaceFolder', folderPath: expectedPath } },
        'started',
        getRemainingTimeout(deadline, 'openWorkspaceFolder control to start', 10000));
    const openWorkspaceRevision = openWorkspaceStatus.revision;
    if (await tryWaitForWorkspaceFolder(expectedPath, deadline, 120000, openWorkspaceRevision)) {
        workspaceFolderOpened = true;
        return;
    }

    throwIfControlFailed(openWorkspaceRevision);
    const folders = await getWorkspaceFolders(getRemainingTimeout(deadline, 'workspace folder diagnostics', 10000))
        .catch(error => `failed to query workspace folders: ${error instanceof Error ? error.message : String(error)}`);
    throw new Error(`Timed out after ${deadline.timeoutMs}ms waiting for VS Code to open E2E workspace '${expectedPath}'. Last workspace folders: ${JSON.stringify(folders)}`);
}

async function tryWaitForWorkspaceFolder(expectedPath: string, deadline: Deadline, timeoutMs: number, openWorkspaceRevision?: number): Promise<boolean> {
    const endsAt = Date.now() + getRemainingTimeout(deadline, `VS Code workspace folder '${expectedPath}'`, timeoutMs);
    while (Date.now() < endsAt) {
        if (openWorkspaceRevision !== undefined) {
            throwIfControlFailed(openWorkspaceRevision);
        }

        const queryTimeoutMs = Math.min(10000, Math.max(1, endsAt - Date.now()), getRemainingTimeout(deadline, 'workspace folder query'));
        const folders = await getWorkspaceFolders(queryTimeoutMs).catch(() => []);
        if (folders.some(folder => folder.fileName && isSamePath(folder.fileName, expectedPath))) {
            return true;
        }

        await delay(Math.min(200, Math.max(1, endsAt - Date.now())));
    }

    return false;
}

async function getWorkspaceFolders(timeoutMs: number): Promise<Array<{ fileName?: string }>> {
    const status = await applyE2eControl({ command: { name: 'getWorkspaceFolders' } }, 'applied', timeoutMs);
    return Array.isArray(status.result) ? status.result as Array<{ fileName?: string }> : [];
}

function throwIfControlFailed(revision: number): void {
    const control = readStateFile().control;
    if (control?.revision === revision && control.status === 'error') {
        throw new Error(`Failed to apply E2E control revision ${revision}: ${control.errorMessage ?? '<unknown>'}`);
    }
}

export async function applyE2eControl(payload: Record<string, unknown>, waitFor: 'started' | 'applied' = 'applied', timeoutMs = 10000): Promise<ExtensionE2EControlStatus> {
    const controlFilePath = getControlFilePath();
    if (!controlFilePath) {
        return { revision: -1, status: 'applied' };
    }

    const revision = ++controlRevision;
    writeJsonFileAtomic(controlFilePath, { revision, runId: getRunId(), ...payload });
    const stateFile = await waitForExtensionState(
        file => file.control?.revision === revision && (file.control.status === 'error' || (waitFor === 'applied' ? file.control.status === 'applied' : file.control.startedObserved === true)),
        `E2E control revision ${revision}`,
        timeoutMs);

    if (stateFile.control?.status === 'error') {
        throw new Error(`Failed to apply E2E control revision ${revision}: ${stateFile.control.errorMessage ?? '<unknown>'}`);
    }

    if (!stateFile.control) {
        throw new Error(`E2E control revision ${revision} completed without reporting status.`);
    }

    return stateFile.control;
}

function writeJsonFileAtomic(filePath: string, value: unknown): void {
    const temporaryPath = `${filePath}.${process.pid}.${atomicWriteSequence++}.tmp`;
    fs.writeFileSync(temporaryPath, JSON.stringify(value, undefined, 2));
    try {
        renameFileWithRetry(temporaryPath, filePath);
    }
    finally {
        fs.rmSync(temporaryPath, { force: true });
    }
}

function renameFileWithRetry(sourcePath: string, destinationPath: string): void {
    const maxAttempts = process.platform === 'win32' ? 10 : 1;
    for (let attempt = 1; ; attempt++) {
        try {
            fs.renameSync(sourcePath, destinationPath);
            return;
        }
        catch (error) {
            if (attempt >= maxAttempts || !isRetryableRenameError(error)) {
                throw error;
            }

            sleepSynchronously(25);
        }
    }
}

function createDeadline(timeoutMs: number): Deadline {
    return {
        started: Date.now(),
        timeoutMs,
    };
}

function getRemainingTimeout(deadline: Deadline, description: string, capMs?: number): number {
    const remaining = deadline.timeoutMs - (Date.now() - deadline.started);
    if (remaining <= 0) {
        throw new Error(`Timed out after ${deadline.timeoutMs}ms waiting for ${description}.`);
    }

    return capMs === undefined ? remaining : Math.min(remaining, capMs);
}

function delay(ms: number): Promise<void> {
    return new Promise(resolve => setTimeout(resolve, ms));
}

export function isSamePath(left: string, right: string): boolean {
    const resolvedLeft = canonicalizePath(left);
    const resolvedRight = canonicalizePath(right);
    return process.platform === 'win32'
        ? resolvedLeft.toLowerCase() === resolvedRight.toLowerCase()
        : resolvedLeft === resolvedRight;
}

function canonicalizePath(value: string): string {
    const resolved = path.resolve(value);
    return fs.existsSync(resolved) ? fs.realpathSync.native(resolved) : resolved;
}

function isRetryableStateFileReadError(error: unknown): boolean {
    if (process.platform !== 'win32') {
        return false;
    }

    if (error instanceof SyntaxError) {
        return true;
    }

    if (!error || typeof error !== 'object' || !('code' in error)) {
        return false;
    }

    return error.code === 'EPERM' || error.code === 'EACCES' || error.code === 'EBUSY' || error.code === 'ENOENT';
}

function isRetryableRenameError(error: unknown): boolean {
    if (process.platform !== 'win32' || !error || typeof error !== 'object' || !('code' in error)) {
        return false;
    }

    return error.code === 'EPERM' || error.code === 'EACCES' || error.code === 'EBUSY' || error.code === 'EEXIST';
}

function isDebugSessionForAppHost(session: AspireDebugSessionState, appHostPath: string): boolean {
    return session.appHostPath !== undefined && isSamePath(session.appHostPath, appHostPath);
}

function getLatestDebugLaunchSequence(file: ExtensionE2EStateFile, appHostPath: string): number {
    return Math.max(0, ...file.debugLaunches
        .filter(launch => isSamePath(launch.appHostPath, appHostPath))
        .map(launch => launch.sequence));
}

export function formatRecentDebugConsoleOutput(file: ExtensionE2EStateFile, appHostPath: string, maxLines = 40): string {
    // Several sources write raw chunks to the debug console, so one line can span several events, possibly with
    // events from another source, stream or session in between. For example:
    //   { debugSessionId: 's1', source: 'cliMessage', category: 'stdout', output: 'Dashboard: ' }
    //   { debugSessionId: 's1', source: 'cli', category: 'stderr', output: 'warn: unrelated\n' }
    //   { debugSessionId: 's1', source: 'cliMessage', category: 'stdout', output: 'https://localhost:17410/login?t=<redacted>\n', startsMidLine: true }
    // Rebuild complete lines per session, source and category before truncating. The bridge redacts dashboard
    // login tokens when it captures each chunk; redacting the rebuilt lines again is a backstop. The state file
    // keeps only its most recent events, so when the event that started a line was evicted, the rest of that
    // line is replaced with a marker instead of being shown as a whole line.
    const lines: DebugConsoleLine[] = [];
    const partialLines = new Map<string, DebugConsoleLine>();
    const orphanedStreams = new Set<string>();
    for (const event of file.debugConsoleOutputs) {
        if (event.appHostPath === undefined || !isSamePath(event.appHostPath, appHostPath)) {
            continue;
        }

        const streamKey = getDebugConsoleStreamKey(event);
        let output = event.output;
        if (event.startsMidLine && !partialLines.has(streamKey) && !orphanedStreams.has(streamKey)) {
            orphanedStreams.add(streamKey);
            lines.push({ category: event.category, text: '<truncated>' });
        }

        if (orphanedStreams.has(streamKey)) {
            const lineEnd = output.indexOf('\n');
            if (lineEnd < 0) {
                continue;
            }

            orphanedStreams.delete(streamKey);
            output = output.slice(lineEnd + 1);
        }

        const segments = `${partialLines.get(streamKey)?.text ?? ''}${output}`.split('\n');
        const partialLine = segments.pop() ?? '';
        lines.push(...segments.map(text => ({ category: event.category, text })));
        if (partialLine.length > 0) {
            partialLines.set(streamKey, { category: event.category, text: partialLine });
        }
        else {
            partialLines.delete(streamKey);
        }
    }

    lines.push(...partialLines.values());
    // Mocha prints failure messages to the CI log, which scripts/run-e2e.js cannot redact after the run.
    const output = lines
        .map(line => `[${line.category}] ${redactDashboardLoginTokens(line.text).trimEnd()}`)
        .slice(-maxLines)
        .join('\n');
    return output.length > 0 ? output : '<none>';
}

function isResourceMatch(resource: ResourceState, resourceName: string): boolean {
    return resource.name === resourceName || resource.displayName === resourceName;
}

export function getHttpResponse(
    url: string,
    requestHeaders: Readonly<Record<string, string>> = {},
    redirectLimit = 5,
    cookies: string[] = []): Promise<{ body: string; headers: http.IncomingHttpHeaders }> {
    return new Promise((resolve, reject) => {
        const parsed = new URL(url);
        const headers: Record<string, string> = {
            ...requestHeaders,
            'accept-encoding': 'identity',
        };
        if (cookies.length > 0) {
            headers.cookie = cookies.join('; ');
        }

        const handleResponse = (response: http.IncomingMessage): void => {
            const setCookie = response.headers['set-cookie'] ?? [];
            const nextCookies = [...cookies, ...setCookie.map(cookie => cookie.split(';', 1)[0])];
            if (response.statusCode && response.statusCode >= 300 && response.statusCode < 400 && response.headers.location) {
                if (redirectLimit === 0) {
                    reject(new Error('too many redirects'));
                    return;
                }

                response.resume();
                response.on('end', () => {
                    getHttpResponse(new URL(response.headers.location!, parsed).toString(), requestHeaders, redirectLimit - 1, nextCookies).then(resolve, reject);
                });
                return;
            }

            const chunks: Buffer[] = [];
            response.on('data', chunk => chunks.push(Buffer.isBuffer(chunk) ? chunk : Buffer.from(chunk)));
            response.on('end', () => {
                const body = Buffer.concat(chunks).toString('utf8');
                if (response.statusCode && response.statusCode >= 400) {
                    reject(new Error(`HTTP ${response.statusCode}: ${body}`));
                    return;
                }

                resolve({ body, headers: response.headers });
            });
        };
        const request = parsed.protocol === 'https:'
            ? https.get(parsed, { headers, ca: readTrustedDevCertificate() }, handleResponse)
            : http.get(parsed, { headers }, handleResponse);

        request.on('error', reject);
        request.setTimeout(10000, () => {
            request.destroy(new Error('request timed out'));
        });
    });
}

/**
 * The Dashboard and HTTPS resource endpoints in the E2E AppHost are served with the ASP.NET Core
 * development certificate, which clean machines and hosted runners do not trust. Trust exactly that
 * certificate instead of turning verification off: chain and host name checks still run, so a server
 * presenting any other certificate is rejected. The runner exports the public PEM before launch; when
 * it is unavailable the default trust store applies.
 */
function readTrustedDevCertificate(): Buffer | undefined {
    const certificatePath = getDevCertPath();
    return certificatePath === undefined ? undefined : fs.readFileSync(certificatePath);
}

function sanitizeUrlForDiagnostics(url: string): string {
    try {
        const parsed = new URL(url);
        if (parsed.searchParams.has('t')) {
            parsed.searchParams.set('t', '<redacted>');
        }

        return parsed.toString();
    } catch {
        return '<invalid URL>';
    }
}

export function sleepSynchronously(milliseconds: number): void {
    const buffer = new SharedArrayBuffer(4);
    Atomics.wait(new Int32Array(buffer), 0, 0, milliseconds);
}
