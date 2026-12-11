import * as fs from 'fs';
import * as path from 'path';
import { spawnSync } from 'child_process';
import type { AspireExtensionE2EControlCommand, AspireExtensionE2EControlStatus } from '../../types/extensionApi';
import type { CandidateAppHostDisplayInfo } from '../../utils/appHostCandidateTypes';
import { getPsFollowProcessLogPath, readPsFollowProcesses, type PsFollowProcessRecord } from '../../testing/psFollowProcessLog';
import {
    lsJsonStreamCapability,
    type ConfigInfo,
} from '../../types/configInfo';
import { applyE2eControl, isSamePath, readStateFile, sleepSynchronously, waitForExtensionState } from './assertions';
import { VSBrowser } from './extester';
import { getCliPath, getControlFilePath, getPrimaryAppHostProjectPath, getRepoRoot, getRunId, getRunRoot, getStateFilePath, getWorkspaceRoot } from './paths';
import { ProcessError, runProcess } from './process';
import { reloadWindow } from './vscode';

const csharpFileHeader = `// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

`;

function createConfigInfo(capabilities: string[] = []): ConfigInfo {
    return {
        localSettingsPath: path.join(getWorkspaceRoot(), 'aspire.config.json'),
        globalSettingsPath: path.join(getWorkspaceRoot(), 'global-aspire.config.json'),
        availableFeatures: [],
        localSettingsSchema: { properties: [] },
        globalSettingsSchema: { properties: [] },
        capabilities,
    };
}

export function getWorkspaceSettingsPath(): string {
    return path.join(getWorkspaceRoot(), '.vscode', 'settings.json');
}

export function getGeneratedProjectRoot(projectName: string): string {
    const workspaceRoot = path.resolve(getWorkspaceRoot());
    const projectRoot = path.resolve(workspaceRoot, projectName);
    const relativePath = path.relative(workspaceRoot, projectRoot);
    if (relativePath === '' || relativePath.startsWith('..') || path.isAbsolute(relativePath)) {
        throw new Error(`Generated E2E project path must stay under the workspace root. Project name: ${projectName}`);
    }

    return projectRoot;
}

export function getGeneratedAppHostPath(projectName: string): string {
    return path.join(getGeneratedProjectRoot(projectName), 'apphost.cs');
}

export async function writeWorkspaceCliPath(cliPath: string): Promise<void> {
    const settingsPath = getWorkspaceSettingsPath();
    const settings = JSON.parse(fs.readFileSync(settingsPath, 'utf8')) as Record<string, unknown>;
    settings['aspire.aspireCliExecutablePath'] = cliPath;
    writeFileWithRetry(settingsPath, JSON.stringify(settings, undefined, 2));

    await applyE2eControl({ aspireCliExecutablePath: cliPath });
}

export async function setE2eCliPathForE2E(cliPath: string | undefined): Promise<void> {
    await applyE2eControl({ e2eCliExecutablePath: cliPath ?? null });
}

export async function restoreE2eCliPathForE2E(): Promise<void> {
    await setE2eCliPathForE2E(getCliPath());
}

export async function setCliUnavailableForE2E(forceCliUnavailable: boolean): Promise<void> {
    await applyE2eControl({ forceCliUnavailable });
}

export async function setTerminalCommandExecutionSuppressedForE2E(suppressTerminalCommandExecution: boolean): Promise<void> {
    await applyE2eControl({ suppressTerminalCommandExecution });
}

export async function setDebugLaunchSuppressedForE2E(suppressDebugLaunch: boolean): Promise<void> {
    await applyE2eControl({ suppressDebugLaunch });
}

export async function setShowStatusDelayForE2E(delayMs: number | undefined): Promise<void> {
    await applyE2eControl({ showStatusDelayMs: delayMs ?? null });
}

export async function resetDashboardDefaultChangedNotificationForE2E(): Promise<void> {
    await applyE2eControl({ resetDashboardDefaultChangedNotification: true });
}

export async function executeE2eControlCommand(
    command: AspireExtensionE2EControlCommand,
    options?: { waitFor?: 'started' | 'applied'; timeoutMs?: number }
): Promise<AspireExtensionE2EControlStatus> {
    const timeoutMs = options?.timeoutMs ?? (command.name === 'stopDebugging' ? 180000 : undefined);
    return await applyE2eControl({ command }, options?.waitFor ?? 'applied', timeoutMs);
}

export async function reloadWorkspaceForE2E(timeoutMs = 120000): Promise<void> {
    const deadline = Date.now() + timeoutMs;
    const previousExtensionHostSessionId = readStateFile().extensionHostSessionId;
    const controlFilePath = getControlFilePath();
    if (controlFilePath) {
        fs.rmSync(controlFilePath, { force: true });
    }

    await reloadWindow();
    await waitForExtensionState(
        file => file.extensionHostSessionId !== previousExtensionHostSessionId,
        'extension host to reload with the E2E workspace open',
        Math.max(1, deadline - Date.now()));
    await VSBrowser.instance.waitForWorkbench(Math.max(1, deadline - Date.now()));
}

export async function setWorkspaceFoldersForE2E(folders: readonly { folderPath: string; name?: string }[]): Promise<Array<{ name: string; uri: string; fileName: string }>> {
    const status = await executeE2eControlCommand({ name: 'setWorkspaceFolders', folders }, { timeoutMs: 30000 });
    return status.result as Array<{ name: string; uri: string; fileName: string }>;
}

export async function getWorkspaceFoldersForE2E(): Promise<Array<{ name: string; uri: string; fileName: string }>> {
    const status = await executeE2eControlCommand({ name: 'getWorkspaceFolders' });
    return status.result as Array<{ name: string; uri: string; fileName: string }>;
}

export async function setWorkspaceFolderCliPathForE2E(folderPath: string, cliPath: string): Promise<{ targetKey: string; cliPath: string }> {
    const status = await executeE2eControlCommand({ name: 'setWorkspaceFolderCliPath', folderPath, cliPath });
    return status.result as { targetKey: string; cliPath: string };
}

export async function clearWorkspaceFolderCliPathsForE2E(): Promise<void> {
    await executeE2eControlCommand({ name: 'clearWorkspaceFolderCliPaths' });
}

export async function restoreWorkspaceFoldersForE2E(options?: { waitForExtensionHostReload?: boolean; timeoutMs?: number }): Promise<void> {
    const workspaceRoot = getWorkspaceRoot();
    if (!options?.waitForExtensionHostReload) {
        await setWorkspaceFoldersForE2E([{ folderPath: workspaceRoot }]);
        return;
    }

    const deadline = Date.now() + (options.timeoutMs ?? 120000);
    const currentWorkspaceFolders = await getWorkspaceFoldersForE2E();
    // Changing the first folder restarts the host, but removing other roots does not.
    // https://code.visualstudio.com/api/references/vscode-api#workspace.onDidChangeWorkspaceFolders
    const extensionHostReloadRequired = currentWorkspaceFolders.length === 0 || !isSamePath(currentWorkspaceFolders[0].fileName, workspaceRoot);
    const previousExtensionHostSessionId = readStateFile().extensionHostSessionId;

    await setWorkspaceFoldersForE2E([{ folderPath: workspaceRoot }]);
    if (!extensionHostReloadRequired) {
        return;
    }

    await waitForExtensionState(
        file => file.extensionHostSessionId !== previousExtensionHostSessionId,
        'extension host to reload with the default E2E workspace open',
        Math.max(1, deadline - Date.now()));
    await VSBrowser.instance.waitForWorkbench(Math.max(1, deadline - Date.now()));
}

export async function snapshotClipboardForE2E(): Promise<void> {
    await executeE2eControlCommand({ name: 'snapshotClipboard' });
}

export async function restoreClipboardSnapshotForE2E(): Promise<void> {
    await executeE2eControlCommand({ name: 'restoreClipboardSnapshot' });
}

export async function captureWorkspaceAppHostPathClipboardExpectationForE2E(): Promise<void> {
    await executeE2eControlCommand({ name: 'captureWorkspaceAppHostPathClipboardExpectation' });
}

export async function assertClipboardMatchesLastExpectationForE2E(): Promise<void> {
    await executeE2eControlCommand({ name: 'assertClipboardMatchesLastExpectation' });
}

export async function runE2eTeardown(cleanups: ReadonlyArray<() => unknown | Promise<unknown>>, failureMessage: string): Promise<void> {
    const failures: unknown[] = [];
    for (const cleanup of cleanups) {
        try {
            await cleanup();
        } catch (error) {
            failures.push(error);
        }
    }

    if (failures.length > 0) {
        throw new AggregateError(failures.map(redactE2eTeardownFailure), formatE2eTeardownFailureMessage(failureMessage, failures.map(redactE2eTeardownFailure)));
    }
}

function formatE2eTeardownFailureMessage(failureMessage: string, failures: ReadonlyArray<string>): string {
    const formattedFailures = failures.map((failure, index) => `${index + 1}. ${failure}`);

    return `${failureMessage}\n${formattedFailures.join('\n')}`;
}

function redactE2eTeardownFailure(failure: unknown): string {
    const details = failure instanceof Error ? `${failure.name}: ${failure.message}` : String(failure);

    return details
        .replace(/https?:\/\/\S+/g, '<redacted-url>')
        .replace(/Last state:[\s\S]*/g, 'Last state: <redacted>');
}

export async function createEmptyAppHostProject(projectName: string, outputPath = getGeneratedProjectRoot(projectName)): Promise<string> {
    removePath(outputPath, { recursive: true, force: true });
    await runProcess(getCliPath(), [
        'new',
        'aspire-empty',
        '--name',
        projectName,
        '--output',
        outputPath,
        '--language',
        'csharp',
        ...getPackageSourceArgs(),
        '--suppress-agent-init',
        '--non-interactive',
        '--nologo',
    ], {
        cwd: getWorkspaceRoot(),
        timeoutMs: 180000,
    });
    await waitForPath(path.join(outputPath, 'apphost.cs'), 180000);
    await waitForPath(path.join(outputPath, 'aspire.config.json'), 180000);

    return outputPath;
}

export async function addIntegrationPackageToAppHost(integration: string, appHostPath: string): Promise<void> {
    await runProcess(getCliPath(), [
        'add',
        integration,
        '--apphost',
        appHostPath,
        '--non-interactive',
        '--nologo',
    ], {
        cwd: getWorkspaceRoot(),
        timeoutMs: 180000,
    });
    await waitForFileContent(appHostPath, integration, 180000);
}

export async function setSourceBreakpoint(filePath: string, line: number): Promise<void> {
    await executeE2eControlCommand({ name: 'setSourceBreakpoint', filePath, line, clearExisting: true });
    await waitForExtensionState(
        file => Array.isArray(file.control?.result) &&
            file.control.result.some((breakpoint: unknown) => isBreakpointAt(breakpoint, filePath, line)),
        `source breakpoint in ${filePath}:${line + 1}`,
        10000);
}

export async function clearBreakpoints(): Promise<void> {
    await executeE2eControlCommand({ name: 'clearBreakpoints' });
}

export async function removeGeneratedProject(projectName: string, knownAppHostPid?: number): Promise<void> {
    await waitForNoRunningAppHostPathOrStopKnownProcess(getGeneratedAppHostPath(projectName), 30000, knownAppHostPid, 'before deleting');
    removePath(getGeneratedProjectRoot(projectName), { recursive: true, force: true });
}

export function getRunningAppHostPid(appHostPath: string): number | undefined {
    return getRunningAppHostFromState(appHostPath)?.appHostPid;
}

export async function waitForRunningAppHostPid(appHostPath: string, timeoutMs: number): Promise<number> {
    const started = Date.now();
    while (Date.now() - started < timeoutMs) {
        const pid = getRunningAppHostPid(appHostPath);
        if (pid !== undefined) {
            return pid;
        }

        await delay(250);
    }

    throw new Error(`Timed out after ${timeoutMs}ms waiting for AppHost process state before stopping ${appHostPath}.`);
}

export function removePrimaryAppHostFixture(): void {
    removePath(path.join(getWorkspaceRoot(), 'AspireE2E.AppHost'), { recursive: true, force: true });
    removePath(path.join(getWorkspaceRoot(), 'AspireE2E.Worker'), { recursive: true, force: true });
    removeWorkspaceAppHostConfig();
}

export function writeBaselineActionCliWrapper(name: string): { cliPath: string; scriptPath: string } {
    const cliPath = writeCliWrapper(name, {
        configInfoJson: createConfigInfo(),
        // Keep the background update probe from building the temporary AppHost, which can
        // leave it busy at teardown. A local identity also avoids unavailable-probe retries.
        doctorJson: {
            checks: [{
                name: 'cli-version',
                metadata: { currentVersion: '0.0.0-e2e-secondary-actions', identityChannel: 'local' },
            }],
        },
    });
    return { cliPath, scriptPath: path.join(path.dirname(cliPath), `${name}.js`) };
}

export function writeInitTargetProofCliWrapper(name: string, invocationLogPath: string): string {
    removePath(invocationLogPath, { force: true });
    return writeCliWrapper(name, {
        configInfoJson: createConfigInfo(),
        lsCandidates: [],
        initInvocationLogPath: invocationLogPath,
    });
}

/**
 * A CLI whose `deploy` blocks until the test releases it. The extension
 * ends a durable non-Run operation when the CLI process exits, so holding the process is what
 * keeps one deploy observably in flight for the operating row and duplicate-action assertions.
 */
export function writeGatedDeployActionCliWrapper(name = 'aspire-gated-deploy-action'): {
    cliPath: string;
    waitForDeployRequest: () => Promise<void>;
    releaseDeploy: () => void;
    cleanup: () => void;
} {
    const gateDirectory = path.join(getWorkspaceRoot(), '.e2e-cli-wrappers', 'gated-deploy-action');
    const deployRequestFilePath = path.join(gateDirectory, 'deploy-request');
    const deployReleaseFilePath = path.join(gateDirectory, 'release-deploy');
    removePath(gateDirectory, { recursive: true, force: true });
    fs.mkdirSync(gateDirectory, { recursive: true });

    const cliPath = writeCliWrapper(name, {
        configInfoJson: createConfigInfo(),
        deployGateDirectory: gateDirectory,
        deployRequestFilePath,
        deployReleaseFilePath,
    });
    const scriptPath = path.join(path.dirname(cliPath), `${name}.js`);

    return {
        cliPath,
        waitForDeployRequest: () => waitForPath(deployRequestFilePath, 120_000),
        releaseDeploy: () => writeFileWithRetry(deployReleaseFilePath, ''),
        cleanup: () => {
            try {
                removePath(gateDirectory, { recursive: true, force: true });
            }
            finally {
                try {
                    removePath(cliPath, { force: true });
                }
                finally {
                    removePath(scriptPath, { force: true });
                }
            }
        },
    };
}

export function writeLegacyPipelineActionCliWrapper(name = 'aspire-legacy-pipeline-action'): string {
    return writeCliWrapper(name, {
        // Omitting `pipelines` keeps the extension-side input
        // fallback active for CLIs that cannot select a pipeline step through the interaction API.
        configInfoJson: createConfigInfo(),
    });
}

export function writeConfigInfoUnsupportedCliWrapper(name = 'aspire-no-config-info'): string {
    return writeCliWrapper(name, {
        configInfoExitCode: 42,
        configInfoStderr: 'config info is not available in this simulated old CLI',
    });
}

export function writeTokenlessStableCliWrapper(invocationLogPath: string): string {
    removePath(invocationLogPath, { force: true });
    if (process.platform !== 'win32') {
        return writeTokenlessStablePosixCliWrapper(invocationLogPath);
    }

    return writeCliWrapper('aspire-tokenless-stable-13-2', {
        configInfoJson: createConfigInfo(),
        invocationLogPath,
        versionOutput: '13.2.0',
    }, path.dirname(getCliPath()));
}

function writeTokenlessStablePosixCliWrapper(invocationLogPath: string): string {
    // AppHost targets validate that AspireCliPath belongs to a complete CLI bundle. Keep this
    // capability/version shim beside the isolated real CLI so the configured path retains that
    // bundle identity while the wrapper still controls the probe responses.
    const wrapperDirectory = path.dirname(getCliPath());
    const wrapperPath = path.join(wrapperDirectory, 'aspire-tokenless-stable-13-2');
    const logInvocationScript = `require('fs').appendFileSync(process.argv[1], JSON.stringify(process.argv.slice(2)) + '\\n')`;
    fs.mkdirSync(wrapperDirectory, { recursive: true });

    // The F5 argv assertion is tied to the configured CLI path. After handling the simulated
    // version and capability probes, replace the shell with the real CLI while preserving that
    // configured path as argv[0], so the long-lived process has the same identity as a native CLI.
    fs.writeFileSync(wrapperPath, [
        '#!/usr/bin/env bash',
        `${quotePosixShellArgument(process.execPath)} -e ${quotePosixShellArgument(logInvocationScript)} ${quotePosixShellArgument(invocationLogPath)} "$@"`,
        'if [ "$1" = "--version" ]; then',
        '  echo "13.2.0"',
        '  exit 0',
        'fi',
        'if [ "$1" = "config" ] && [ "$2" = "info" ]; then',
        `  printf "%s\\n" ${quotePosixShellArgument(JSON.stringify(createConfigInfo()))}`,
        '  exit 0',
        'fi',
        'for argument in "$@"; do',
        '  if [ "$argument" = "--include-disabled-commands" ]; then',
        '    echo "simulated old CLI does not support --include-disabled-commands" >&2',
        '    exit 123',
        '  fi',
        'done',
        `exec -a "$0" ${quotePosixShellArgument(getCliPath())} "$@"`,
        '',
    ].join('\n'), { mode: 0o755 });

    return wrapperPath;
}

export function writeStreamingDiscoveryCliWrapper(delayMs = 5_000, initialDelayMs = 1_500): string {
    return writeCliWrapper('aspire-streaming-discovery', {
        configInfoJson: createConfigInfo([lsJsonStreamCapability]),
        streamedLsCandidate: {
            path: getPrimaryAppHostProjectPath(),
            language: 'csharp',
            status: 'buildable',
            selected: true,
        },
        streamedLsDelayMs: delayMs,
        streamedLsInitialDelayMs: initialDelayMs,
    });
}

export function writeGatedStreamingDiscoveryCliWrapper(psSnapshotAppHostPath: string, psSnapshotAppHostPid: number): {
    cliPath: string;
    waitForPsSnapshotRequest: () => Promise<void>;
    waitForLsCandidateRequest: () => Promise<void>;
    releasePsSnapshot: () => void;
    releaseLsCandidate: () => void;
} {
    const gateDirectory = path.join(getWorkspaceRoot(), '.e2e-cli-wrappers', 'gated-streaming-discovery');
    const psSnapshotRequestFilePath = path.join(gateDirectory, 'ps-snapshot-request');
    const lsCandidateRequestFilePath = path.join(gateDirectory, 'ls-candidate-request');
    const psSnapshotReleaseFilePath = path.join(gateDirectory, 'release-ps-snapshot');
    const lsCandidateReleaseFilePath = path.join(gateDirectory, 'release-ls-candidate');
    removePath(gateDirectory, { recursive: true, force: true });
    fs.mkdirSync(gateDirectory, { recursive: true });

    const cliPath = writeCliWrapper('aspire-gated-streaming-discovery', {
        configInfoJson: createConfigInfo([lsJsonStreamCapability]),
        streamedLsCandidate: {
            path: getPrimaryAppHostProjectPath(),
            language: 'csharp',
            status: 'buildable',
            selected: true,
        },
        streamedLsDelayMs: 5_000,
        streamedLsRequestFilePath: lsCandidateRequestFilePath,
        streamedLsReleaseFilePath: lsCandidateReleaseFilePath,
        psSnapshotRequestFilePath,
        psSnapshotReleaseFilePath,
        psSnapshotAppHostPath,
        psSnapshotAppHostPid,
    });

    return {
        cliPath,
        waitForPsSnapshotRequest: () => waitForPath(psSnapshotRequestFilePath, 30_000),
        waitForLsCandidateRequest: () => waitForPath(lsCandidateRequestFilePath, 30_000),
        releasePsSnapshot: () => writeFileWithRetry(psSnapshotReleaseFilePath, ''),
        releaseLsCandidate: () => writeFileWithRetry(lsCandidateReleaseFilePath, ''),
    };
}

export function writeTrackedStreamingDiscoveryCliWrapper(delayMs = 4_000, initialDelayMs = 500): { cliPath: string; invocationLogPath: string } {
    const invocationLogPath = path.join(getWorkspaceRoot(), '.e2e-cli-wrappers', 'streaming-discovery-invocations.log');
    removePath(invocationLogPath, { force: true });
    const cliPath = writeCliWrapper('aspire-tracked-streaming-discovery', {
        configInfoJson: createConfigInfo([lsJsonStreamCapability]),
        streamedLsCandidate: {
            path: getPrimaryAppHostProjectPath(),
            language: 'csharp',
            status: 'buildable',
            selected: true,
        },
        streamedLsDelayMs: delayMs,
        streamedLsInitialDelayMs: initialDelayMs,
        streamedLsInvocationLogPath: invocationLogPath,
    });
    return { cliPath, invocationLogPath };
}

export function getCliWrapperInvocationCount(invocationLogPath: string): number {
    if (!fs.existsSync(invocationLogPath)) {
        return 0;
    }

    return fs.readFileSync(invocationLogPath, 'utf8')
        .split(/\r?\n/)
        .filter(line => line.length > 0)
        .length;
}

export async function waitForCliWrapperInvocation(invocationLogPath: string, timeoutMs: number): Promise<void> {
    const started = Date.now();
    while (Date.now() - started < timeoutMs) {
        if (getCliWrapperInvocationCount(invocationLogPath) > 0) {
            return;
        }

        await delay(500);
    }

    throw new Error(`Timed out after ${timeoutMs}ms waiting for an Aspire CLI wrapper invocation in ${invocationLogPath}.`);
}

export function touchPrimaryAppHostProject(): void {
    fs.appendFileSync(getPrimaryAppHostProjectPath(), '\n');
}

/**
 * A CLI whose `ps` snapshots block until the test releases them, so a refresh stays observably in
 * flight for as long as the test needs instead of for a fixed delay that a slow runner can outlast.
 */
export function writeGatedPsCliWrapper(): { cliPath: string; releasePsSnapshot: () => void } {
    const gateDirectory = path.join(getWorkspaceRoot(), '.e2e-cli-wrappers', 'gated-ps');
    const psSnapshotReleaseFilePath = path.join(gateDirectory, 'release-ps-snapshot');
    removePath(gateDirectory, { recursive: true, force: true });
    fs.mkdirSync(gateDirectory, { recursive: true });

    return {
        cliPath: writeCliWrapper('aspire-gated-ps', { psSnapshotReleaseFilePath }),
        releasePsSnapshot: () => writeFileWithRetry(psSnapshotReleaseFilePath, ''),
    };
}

export function writeTrackedDelayedPsCliWrapper(delayMs = 1_500): { cliPath: string; invocationLogPath: string } {
    const invocationLogPath = path.join(getWorkspaceRoot(), '.e2e-cli-wrappers', 'delayed-ps-invocations.log');
    removePath(invocationLogPath, { force: true });
    const cliPath = writeCliWrapper('aspire-tracked-delayed-ps', {
        invocationLogPath,
        psSnapshotDelayMs: delayMs,
    });
    return { cliPath, invocationLogPath };
}

export function getPsFollowProcesses(): PsFollowProcessRecord[] {
    const runId = getRunId();
    if (!runId) {
        throw new Error('ASPIRE_EXTENSION_E2E_RUN_ID is required to identify owned ps followers.');
    }
    return readPsFollowProcesses(getPsFollowProcessLogPath(getStateFilePath()), runId);
}

export function getCliWrapperInvocations(invocationLogPath: string): string[][] {
    if (!fs.existsSync(invocationLogPath)) {
        return [];
    }

    return fs.readFileSync(invocationLogPath, 'utf8')
        .split(/\r?\n/)
        .filter(line => line.length > 0)
        .map(line => JSON.parse(line) as string[]);
}

export async function restoreWorkspaceCliPath(): Promise<void> {
    await writeWorkspaceCliPath(getCliPath());
}

export function removeWorkspaceAppHostConfig(): void {
    removePath(getWorkspaceAppHostConfigPath(), { force: true });
}

export function writeWorkspaceAppHostConfig(value: unknown): void {
    writeFileWithRetry(getWorkspaceAppHostConfigPath(), JSON.stringify(value, undefined, 2));
}

export function writeWorkspaceAppHostConfigRaw(value: string): void {
    writeFileWithRetry(getWorkspaceAppHostConfigPath(), value);
}

export function restoreWorkspaceAppHostConfig(): void {
    writeWorkspaceAppHostConfig({
        appHost: {
            path: path.join('AspireE2E.AppHost', 'AspireE2E.AppHost.csproj'),
        },
    });
}

export function writeWorkspaceAppHostConfigForPath(appHostPath: string): void {
    const relativePath = path.relative(getWorkspaceRoot(), appHostPath);
    writeWorkspaceAppHostConfig({
        appHost: {
            path: relativePath,
        },
    });
}

export function writeWorkspaceSetting(key: string, value: unknown): void {
    const settingsPath = getWorkspaceSettingsPath();
    const settings = JSON.parse(fs.readFileSync(settingsPath, 'utf8')) as Record<string, unknown>;
    settings[key] = value;
    writeFileWithRetry(settingsPath, JSON.stringify(settings, undefined, 2));
}

export function writeLegacyAspireSettings(appHostPath = path.join('..', 'AspireE2E.AppHost', 'AspireE2E.AppHost.csproj')): void {
    const settingsPath = getLegacyAspireSettingsPath();
    fs.mkdirSync(path.dirname(settingsPath), { recursive: true });
    writeFileWithRetry(settingsPath, JSON.stringify({ appHostPath }, undefined, 2));
}

export function removeLegacyAspireSettings(): void {
    removePath(path.join(getWorkspaceRoot(), '.aspire'), { recursive: true, force: true });
}

export function createAdditionalAppHostCandidate(projectName = 'AspireE2E.SecondAppHost', kind: 'project' | 'single-file' = 'project'): string {
    const projectDirectory = path.join(getWorkspaceRoot(), projectName);
    fs.mkdirSync(projectDirectory, { recursive: true });

    if (kind === 'single-file') {
        const appHostPath = path.join(projectDirectory, 'apphost.cs');
        fs.writeFileSync(appHostPath, `${csharpFileHeader}#:sdk Aspire.AppHost.Sdk@${getAppHostSdkVersion()}

var builder = DistributedApplication.CreateBuilder(args);

builder.Build().Run();
`);

        return appHostPath;
    }

    fs.writeFileSync(path.join(projectDirectory, `${projectName}.csproj`), `<Project Sdk="Aspire.AppHost.Sdk/${getAppHostSdkVersion()}">

  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
  </PropertyGroup>

</Project>
`);

    fs.writeFileSync(path.join(projectDirectory, 'AppHost.cs'), `${csharpFileHeader}var builder = DistributedApplication.CreateBuilder(args);

builder.Build().Run();
`);

    return path.join(projectDirectory, `${projectName}.csproj`);
}

export function removeAdditionalAppHostCandidate(projectName = 'AspireE2E.SecondAppHost'): void {
    removePath(path.join(getWorkspaceRoot(), projectName), { recursive: true, force: true });
}

export function createExternalSingleFileAppHost(projectName = 'AspireE2E.ExternalAppHost'): string {
    const runRoot = getRunRoot();
    if (!runRoot) {
        throw new Error('ASPIRE_EXTENSION_E2E_RUN_ROOT is required to create an external AppHost fixture.');
    }

    const projectDirectory = path.join(runRoot, 'external-apphosts', projectName);
    removePath(projectDirectory, { recursive: true, force: true });
    fs.mkdirSync(projectDirectory, { recursive: true });
    const appHostPath = path.join(projectDirectory, 'apphost.cs');
    fs.writeFileSync(appHostPath, `${csharpFileHeader}#:sdk Aspire.AppHost.Sdk@${getAppHostSdkVersion()}

var builder = DistributedApplication.CreateBuilder(args);
builder.AddParameter("external-value");

builder.Build().Run();
`);

    return appHostPath;
}

export function removeExternalSingleFileAppHost(projectName = 'AspireE2E.ExternalAppHost'): void {
    const runRoot = getRunRoot();
    if (runRoot) {
        removePath(path.join(runRoot, 'external-apphosts', projectName), { recursive: true, force: true });
    }
}

export async function stopPrimaryAppHostIfRunning(): Promise<void> {
    await stopAppHostIfRunning(getPrimaryAppHostProjectPath());
}

export async function stopAppHostIfRunning(appHostPath: string): Promise<void> {
    const runningAppHostBeforeStop = getRunningAppHostFromState(appHostPath);
    const stopError = await tryStopAppHost(appHostPath);

    if (!stopError) {
        await waitForNoRunningAppHostPathOrStopKnownProcess(appHostPath, 30000, runningAppHostBeforeStop?.appHostPid, 'after stopping');
        return;
    }

    if (/not running|No running AppHost|No AppHost/i.test(stopError.message)) {
        await waitForNoRunningAppHostPathOrStopKnownProcess(appHostPath, 30000, runningAppHostBeforeStop?.appHostPid, 'after stopping');
        return;
    }

    if (/timed out|Failed to stop/i.test(stopError.message)) {
        if (runningAppHostBeforeStop?.appHostPid !== undefined) {
            await waitForNoRunningAppHostPathOrStopKnownProcess(appHostPath, 30000, runningAppHostBeforeStop.appHostPid, 'after stopping');
            return;
        }

        const runningAppHost = await getRunningAppHostAccordingToCli(appHostPath);
        if (!runningAppHost) {
            await waitForNoRunningAppHostPathOrStopKnownProcess(appHostPath, 30000, runningAppHostBeforeStop?.appHostPid, 'after stopping');
            return;
        }

        try {
            await waitForProcessExit(runningAppHost.appHostPid, 30000);
        }
        catch {
            if (isProcessRunning(runningAppHost.appHostPid)) {
                await stopProcess(runningAppHost.appHostPid, 30000);
            }
        }

        if (!await getRunningAppHostAccordingToCli(appHostPath)) {
            await waitForNoRunningAppHostPathOrStopKnownProcess(appHostPath, 30000, runningAppHostBeforeStop?.appHostPid, 'after stopping');
            return;
        }

        if (isProcessRunning(runningAppHost.appHostPid)) {
            await stopProcess(runningAppHost.appHostPid, 30000);
            await waitForNoRunningAppHostPathOrStopKnownProcess(appHostPath, 30000, runningAppHostBeforeStop?.appHostPid, 'after stopping');
            return;
        }

        throw new Error(`AppHost is still running according to aspire ps: ${appHostPath}`);
    }

    throw stopError;
}

async function tryStopAppHost(appHostPath: string): Promise<Error | undefined> {
    try {
        await runProcess(getCliPath(), ['stop', '--non-interactive', '--apphost', appHostPath], {
            cwd: getWorkspaceRoot(),
            timeoutMs: 60000,
        });
        return undefined;
    } catch (error) {
        if (error instanceof Error) {
            return error;
        }

        throw error;
    }
}

interface PsAppHost {
    appHostPath: string;
    appHostPid: number;
    status?: string;
}

async function getRunningAppHostAccordingToCli(appHostPath: string): Promise<PsAppHost | undefined> {
    const result = await runProcess(getCliPath(), ['ps', '--format', 'json', '--nologo'], {
        cwd: getWorkspaceRoot(),
        timeoutMs: 30000,
    });
    const appHosts = JSON.parse(result.stdout) as unknown;

    if (!Array.isArray(appHosts)) {
        throw new Error(`Unexpected aspire ps JSON output: ${result.stdout}`);
    }

    return appHosts.find(candidate => {
        if (!isPsAppHost(candidate)) {
            return false;
        }

        return candidate.status !== 'stopped' && isSamePath(candidate.appHostPath, appHostPath);
    });
}

function isPsAppHost(value: unknown): value is PsAppHost {
    if (typeof value !== 'object' || value === null) {
        return false;
    }

    const candidate = value as { appHostPath?: unknown; appHostPid?: unknown; status?: unknown };
    return typeof candidate.appHostPath === 'string'
        && typeof candidate.appHostPid === 'number'
        && Number.isInteger(candidate.appHostPid)
        && candidate.appHostPid > 0
        && (candidate.status === undefined || typeof candidate.status === 'string');
}

async function waitForNoRunningAppHostPath(appHostPath: string, timeoutMs: number, knownAppHostPid: number | undefined, actionDescription: string): Promise<void> {
    const started = Date.now();
    let lastKnownAppHostPid = knownAppHostPid;

    while (Date.now() - started < timeoutMs) {
        const runningAppHost = getRunningAppHostFromState(appHostPath);
        if (runningAppHost) {
            lastKnownAppHostPid = runningAppHost.appHostPid;
        }

        if (lastKnownAppHostPid === undefined || !isProcessRunning(lastKnownAppHostPid)) {
            return;
        }

        await delay(250);
    }

    const runningAppHost = getRunningAppHostFromState(appHostPath);
    throw new Error(`Timed out after ${timeoutMs}ms waiting for AppHost process ${runningAppHost?.appHostPid ?? lastKnownAppHostPid ?? '<unknown>'} to exit ${actionDescription} ${path.dirname(appHostPath)}.`);
}

async function waitForNoRunningAppHostPathOrStopKnownProcess(appHostPath: string, timeoutMs: number, knownAppHostPid: number | undefined, actionDescription: string): Promise<void> {
    try {
        await waitForNoRunningAppHostPath(appHostPath, timeoutMs, knownAppHostPid, actionDescription);
    }
    catch (error) {
        let runningAppHost: PsAppHost | undefined;
        try {
            runningAppHost = await getRunningAppHostAccordingToCli(appHostPath);
        }
        catch (cliError) {
            if (!isProcessTimeoutError(cliError) || knownAppHostPid === undefined) {
                throw cliError;
            }

            const runningAppHostFromState = getRunningAppHostFromState(appHostPath);
            if (runningAppHostFromState?.appHostPid !== knownAppHostPid) {
                throw error;
            }

            if (!isKnownAppHostProcess(knownAppHostPid, appHostPath)) {
                throw error;
            }

            await stopProcess(knownAppHostPid, 30000);
            await waitForNoRunningAppHostPath(appHostPath, 5000, knownAppHostPid, actionDescription);
            return;
        }

        // The extension state file can lag behind the CLI registry after stopDebugging:
        // it may still contain an AppHost PID even though aspire ps has already dropped
        // the AppHost. At that point the PID may be stale/reused, so don't SIGTERM it.
        if (!runningAppHost) {
            return;
        }

        if (!isProcessRunning(runningAppHost.appHostPid)) {
            throw error;
        }

        await stopProcess(runningAppHost.appHostPid, 30000);
        await waitForNoRunningAppHostPath(appHostPath, 5000, runningAppHost.appHostPid, actionDescription);
    }
}

function isProcessTimeoutError(error: unknown): boolean {
    return error instanceof ProcessError && /\btimed out after \d+ms\b/i.test(error.message);
}

function isKnownAppHostProcess(pid: number, appHostPath: string): boolean {
    const commandLine = getProcessCommandLine(pid);
    if (commandLine === undefined) {
        return false;
    }

    return normalizePathForCommandLineSearch(commandLine).includes(normalizePathForCommandLineSearch(appHostPath));
}

function getProcessCommandLine(pid: number): string | undefined {
    if (!Number.isInteger(pid) || pid <= 0) {
        return undefined;
    }

    if (process.platform === 'linux') {
        try {
            const commandLine = fs.readFileSync(`/proc/${pid}/cmdline`, 'utf8').replace(/\0/g, ' ').trim();
            return commandLine.length > 0 ? commandLine : undefined;
        }
        catch (error) {
            if (isProcessLookupError(error)) {
                return undefined;
            }

            throw error;
        }
    }

    if (process.platform === 'win32') {
        const result = spawnSync('powershell.exe', [
            '-NoProfile',
            '-NonInteractive',
            '-Command',
            `$process = Get-CimInstance Win32_Process -Filter "ProcessId = ${pid}"; if ($process) { $process.CommandLine }`,
        ], { encoding: 'utf8', timeout: 5000 });

        return result.status === 0 && result.stdout.trim().length > 0 ? result.stdout.trim() : undefined;
    }

    const result = spawnSync('ps', ['-p', String(pid), '-o', 'command='], { encoding: 'utf8', timeout: 5000 });
    return result.status === 0 && result.stdout.trim().length > 0 ? result.stdout.trim() : undefined;
}

function normalizePathForCommandLineSearch(value: string): string {
    return value.replace(/\\/g, '/').toLowerCase();
}

function isProcessLookupError(error: unknown): boolean {
    return error instanceof Error && 'code' in error && (error.code === 'ENOENT' || error.code === 'ESRCH' || error.code === 'EACCES' || error.code === 'EPERM');
}

function getRunningAppHostFromState(appHostPath: string) {
    const state = readStateFile().state;
    return state.workspaceAppHost && isSamePath(state.workspaceAppHost.appHostPath, appHostPath)
        ? state.workspaceAppHost
        : state.appHosts.find(candidate => isSamePath(candidate.appHostPath, appHostPath));
}

export function isProcessAlive(pid: number): boolean {
    return isProcessRunning(pid);
}

export async function waitForKnownProcessExit(pid: number, description: string, timeoutMs: number): Promise<void> {
    try {
        await waitForProcessExit(pid, timeoutMs);
    }
    catch (error) {
        throw new Error(`Timed out after ${timeoutMs}ms waiting for ${description} ${pid} to exit. Last error: ${error instanceof Error ? error.message : String(error)}`);
    }
}

async function waitForProcessExit(pid: number, timeoutMs: number): Promise<void> {
    const started = Date.now();
    while (Date.now() - started < timeoutMs) {
        if (!isProcessRunning(pid)) {
            return;
        }

        await delay(250);
    }

    throw new Error(`Timed out after ${timeoutMs}ms waiting for process ${pid} to exit.`);
}

async function stopProcess(pid: number, timeoutMs: number): Promise<void> {
    try {
        process.kill(pid, 'SIGTERM');
    }
    catch (error) {
        if (error instanceof Error && 'code' in error && error.code === 'ESRCH') {
            return;
        }

        throw error;
    }

    await waitForProcessExit(pid, timeoutMs);
}

function isProcessRunning(pid: number): boolean {
    if (!Number.isInteger(pid) || pid <= 0) {
        return false;
    }

    try {
        process.kill(pid, 0);
        return true;
    } catch (error) {
        return error instanceof Error && 'code' in error && error.code === 'EPERM';
    }
}

function getAppHostSdkVersion(): string {
    if (process.env.ASPIRE_EXTENSION_E2E_APPHOST_SDK_VERSION) {
        return process.env.ASPIRE_EXTENSION_E2E_APPHOST_SDK_VERSION;
    }

    const versionsProps = fs.readFileSync(path.join(getRepoRoot(), 'eng', 'Versions.props'), 'utf8');
    const major = getXmlProperty(versionsProps, 'MajorVersion');
    const minor = getXmlProperty(versionsProps, 'MinorVersion');
    const patch = getXmlProperty(versionsProps, 'PatchVersion');
    const prerelease = getXmlProperty(versionsProps, 'PreReleaseVersionLabel');
    return `${major}.${minor}.${patch}-${prerelease}`;
}

function getXmlProperty(xml: string, name: string): string {
    const match = xml.match(new RegExp(`<${name}>([^<]+)</${name}>`));
    if (!match) {
        throw new Error(`Unable to find ${name} in eng/Versions.props.`);
    }

    return match[1];
}

function getWorkspaceAppHostConfigPath(): string {
    return path.join(getWorkspaceRoot(), 'aspire.config.json');
}

function getLegacyAspireSettingsPath(): string {
    return path.join(getWorkspaceRoot(), '.aspire', 'settings.json');
}

function writeCliWrapper(
    name: string,
    options: {
        configInfoJson?: unknown;
        configInfoExitCode?: number;
        configInfoStderr?: string;
        doctorJson?: unknown;
        lsCandidates?: readonly CandidateAppHostDisplayInfo[];
        streamedLsCandidate?: unknown;
        streamedLsDelayMs?: number;
        streamedLsInitialDelayMs?: number;
        streamedLsRequestFilePath?: string;
        streamedLsReleaseFilePath?: string;
        streamedLsInvocationLogPath?: string;
        deployGateDirectory?: string;
        deployRequestFilePath?: string;
        deployReleaseFilePath?: string;
        invocationLogPath?: string;
        initInvocationLogPath?: string;
        psSnapshotDelayMs?: number;
        psSnapshotRequestFilePath?: string;
        psSnapshotReleaseFilePath?: string;
        psSnapshotAppHostPath?: string;
        psSnapshotAppHostPid?: number;
        versionOutput?: string;
    },
    wrapperDirectory = path.join(getWorkspaceRoot(), '.e2e-cli-wrappers'),
): string {
    fs.mkdirSync(wrapperDirectory, { recursive: true });

    const scriptPath = path.join(wrapperDirectory, `${name}.js`);
    fs.writeFileSync(scriptPath, `#!/usr/bin/env node
const { spawnSync } = require('child_process');
const fs = require('fs');
const path = require('path');
const realCli = ${JSON.stringify(getCliPath())};
const args = process.argv.slice(2);
${options.invocationLogPath === undefined ? '' : `fs.appendFileSync(${JSON.stringify(options.invocationLogPath)}, JSON.stringify(args) + '\\n');`}

function waitForReleaseFile(filePath, description, timeoutMs = 120000, releaseDirectory) {
  const deadline = Date.now() + timeoutMs;
  while (!fs.existsSync(filePath)) {
    if (releaseDirectory !== undefined && !fs.existsSync(releaseDirectory)) {
      return;
    }
    if (Date.now() >= deadline) {
      console.error(\`Timed out waiting for \${description} release file: \${filePath}\`);
      process.exit(124);
    }
    Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, 100);
  }
}

${options.versionOutput === undefined
        ? ''
        : `if (args.length === 1 && args[0] === '--version') {
  console.log(${JSON.stringify(options.versionOutput)});
  process.exit(0);
}

`}
if (args.includes('--include-disabled-commands')) {
  console.error('simulated old CLI does not support --include-disabled-commands');
  process.exit(123);
}

if (args[0] === 'config' && args[1] === 'info' && args.includes('--json')) {
${options.configInfoJson === undefined
        ? `  console.error(${JSON.stringify(options.configInfoStderr ?? 'config info is not available')});
  process.exit(${options.configInfoExitCode ?? 1});`
        : `  console.log(${JSON.stringify(JSON.stringify(options.configInfoJson))});
  process.exit(0);`}
}

${options.doctorJson === undefined
        ? ''
        : `if (args[0] === 'doctor' && args[1] === '--format' && args[2] === 'json' &&
    (args.length === 3 || (args.length === 4 && args[3] === '--nologo'))) {
  console.log(${JSON.stringify(JSON.stringify(options.doctorJson))});
  process.exit(0);
}

`}
${options.initInvocationLogPath === undefined
        ? ''
        : `if (args[0] === 'init') {
  fs.writeFileSync(${JSON.stringify(options.initInvocationLogPath)}, JSON.stringify({ cwd: process.cwd(), args }));
  process.exit(0);
}

`}
${options.lsCandidates === undefined
        ? ''
        : `if (args[0] === 'ls') {
  const candidates = ${JSON.stringify(options.lsCandidates)};
  if (args.includes('--stream')) {
    for (const candidate of candidates) {
      console.log(JSON.stringify(candidate));
    }
  } else {
    console.log(JSON.stringify(candidates));
  }
  process.exit(0);
}

`}
${options.deployReleaseFilePath === undefined
        ? ''
        : `// The extension keeps a durable deploy operation in flight until this process exits, so
// blocking here holds the operation open for as long as the test needs. The debug session has
// already started by then: the launch response is sent before the CLI is awaited.
if (args[0] === 'deploy') {
${options.deployRequestFilePath === undefined
            ? ''
            : `  try {
    fs.writeFileSync(${JSON.stringify(options.deployRequestFilePath)}, '');
  } catch (error) {
    if (error?.code !== 'ENOENT') {
      throw error;
    }
    process.exit(0);
  }`}
  // The test owns release timing. This fail-safe only prevents an orphaned CLI if its host crashes.
  waitForReleaseFile(${JSON.stringify(options.deployReleaseFilePath)}, 'gated deploy', 900000, ${JSON.stringify(options.deployGateDirectory)});
  process.exit(0);
}

`}
${options.streamedLsCandidate === undefined
        ? ''
        : `if (args[0] === 'ls') {
${options.streamedLsInvocationLogPath === undefined ? '' : `  fs.appendFileSync(${JSON.stringify(options.streamedLsInvocationLogPath)}, 'ls\\n');`}
  if (!args.includes('--format') || args[args.indexOf('--format') + 1] !== 'json' || !args.includes('--stream')) {
    console.error('Expected AppHost discovery to use ls --format json --stream.');
    process.exit(126);
  }

${options.streamedLsRequestFilePath === undefined ? '' : `  fs.writeFileSync(${JSON.stringify(options.streamedLsRequestFilePath)}, '');`}
${options.streamedLsReleaseFilePath === undefined ? '' : `  waitForReleaseFile(${JSON.stringify(options.streamedLsReleaseFilePath)}, 'streamed ls candidate');`}
  setTimeout(() => {
    console.log(${JSON.stringify(JSON.stringify(options.streamedLsCandidate))});
    setTimeout(() => process.exit(0), ${options.streamedLsDelayMs ?? 5_000});
  }, ${options.streamedLsInitialDelayMs ?? 0});
}
else {`}
if (args[0] === 'ps') {
${options.psSnapshotAppHostPath === undefined || options.psSnapshotAppHostPid === undefined
        ? ''
        : `  if (args.includes('--follow')) {
    // Keep the follow process alive without emitting a real-PID update that could overwrite the
    // marked authoritative snapshot. Restoring the E2E CLI path terminates this process.
    Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, 2_147_483_647);
    process.exit(0);
  }
`}
  if (!args.includes('--follow')) {
${options.psSnapshotRequestFilePath === undefined ? '' : `  fs.writeFileSync(${JSON.stringify(options.psSnapshotRequestFilePath)}, '');`}
${options.psSnapshotReleaseFilePath === undefined ? '' : `  waitForReleaseFile(${JSON.stringify(options.psSnapshotReleaseFilePath)}, 'ps snapshot');`}
    Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, ${options.psSnapshotDelayMs ?? 0});
${options.psSnapshotAppHostPath === undefined || options.psSnapshotAppHostPid === undefined
        ? ''
        : `    const result = spawnSync(realCli, args, {
      cwd: process.cwd(),
      env: process.env,
      encoding: 'utf8',
      shell: false,
    });
    if (result.error) {
      console.error(result.error.stack || result.error.message);
      process.exit(1);
    }
    if (result.stderr) {
      fs.writeSync(process.stderr.fd, result.stderr);
    }
    if ((result.status ?? (result.signal ? 1 : 0)) !== 0) {
      if (result.stdout) {
        fs.writeSync(process.stdout.fd, result.stdout);
      }
      process.exit(result.status ?? 1);
    }

    try {
      // aspire ps --format json emits one AppHost object or an array:
      //   [{ "appHostPath": "/workspace/AppHost.csproj", "appHostPid": 123, ... }]
      const payload = JSON.parse(result.stdout);
      const appHosts = Array.isArray(payload) ? payload : [payload];
      const normalizeAppHostPath = value => process.platform === 'win32'
        ? path.normalize(value).toLowerCase()
        : path.normalize(value);
      const targetPath = normalizeAppHostPath(${JSON.stringify(options.psSnapshotAppHostPath)});
      const appHost = appHosts.find(candidate =>
        typeof candidate?.appHostPath === 'string'
        && normalizeAppHostPath(candidate.appHostPath) === targetPath);
      if (!appHost) {
        console.error(\`The gated ps snapshot did not contain AppHost \${targetPath}: \${result.stdout}\`);
        process.exit(125);
      }
      appHost.appHostPid = ${options.psSnapshotAppHostPid};
      fs.writeSync(process.stdout.fd, JSON.stringify(payload) + '\\n');
      process.exit(0);
    }
    catch (error) {
      console.error(\`Failed to mark the gated ps snapshot: \${error instanceof Error ? error.stack || error.message : String(error)}\`);
      process.exit(125);
    }
`}
  }
}

const result = spawnSync(realCli, args, {
  cwd: process.cwd(),
  env: process.env,
  stdio: 'inherit',
  shell: false,
});

if (result.error) {
  console.error(result.error.stack || result.error.message);
  process.exit(1);
}

process.exit(result.status ?? (result.signal ? 1 : 0));
${options.streamedLsCandidate === undefined ? '' : '}'}
`);
    fs.chmodSync(scriptPath, 0o755);

    if (process.platform === 'win32') {
        const wrapperPath = path.join(wrapperDirectory, `${name}.cmd`);
        fs.writeFileSync(wrapperPath, `@echo off\r\n"${process.execPath}" "${scriptPath}" %*\r\n`);
        return wrapperPath;
    }

    const wrapperPath = path.join(wrapperDirectory, name);
    fs.writeFileSync(wrapperPath, `#!/usr/bin/env sh\nexec ${JSON.stringify(process.execPath)} ${JSON.stringify(scriptPath)} "$@"\n`);
    fs.chmodSync(wrapperPath, 0o755);

    return wrapperPath;
}

function quotePosixShellArgument(value: string): string {
    return `'${value.replace(/'/g, "'\\''")}'`;
}

function getPackageSourceArgs(): string[] {
    const args: string[] = [];
    args.push(...getPackageVersionArgs());
    if (process.env.ASPIRE_EXTENSION_E2E_PACKAGE_SOURCE) {
        args.push('--source', process.env.ASPIRE_EXTENSION_E2E_PACKAGE_SOURCE);
    }

    return args;
}

function getPackageVersionArgs(): string[] {
    return process.env.ASPIRE_EXTENSION_E2E_APPHOST_SDK_VERSION
        ? ['--version', process.env.ASPIRE_EXTENSION_E2E_APPHOST_SDK_VERSION]
        : [];
}

async function waitForPath(filePath: string, timeoutMs: number): Promise<void> {
    const started = Date.now();
    while (Date.now() - started < timeoutMs) {
        if (fs.existsSync(filePath)) {
            return;
        }

        await delay(500);
    }

    throw new Error(`Timed out after ${timeoutMs}ms waiting for ${filePath} to exist.`);
}

async function waitForFileContent(filePath: string, expectedText: string, timeoutMs: number): Promise<void> {
    const started = Date.now();
    let lastContent = '<missing>';
    while (Date.now() - started < timeoutMs) {
        if (fs.existsSync(filePath)) {
            lastContent = fs.readFileSync(filePath, 'utf8');
            if (lastContent.includes(expectedText)) {
                return;
            }
        }

        await delay(500);
    }

    throw new Error(`Timed out after ${timeoutMs}ms waiting for ${filePath} to contain '${expectedText}'. Last content:\n${lastContent}`);
}

function isBreakpointAt(value: unknown, filePath: string, line: number): boolean {
    if (!value || typeof value !== 'object') {
        return false;
    }

    const candidate = value as { filePath?: unknown; line?: unknown; enabled?: unknown };
    return candidate.filePath === filePath && candidate.line === line && candidate.enabled === true;
}

function delay(ms: number): Promise<void> {
    return new Promise(resolve => setTimeout(resolve, ms));
}

export function removePath(targetPath: string, options: fs.RmOptions): void {
    const maxAttempts = process.platform === 'win32' ? 40 : 1;
    for (let attempt = 1; ; attempt++) {
        try {
            fs.rmSync(targetPath, options);
            return;
        }
        catch (error) {
            if (attempt >= maxAttempts || !isRetryableFileSystemError(error)) {
                throw error;
            }

            sleepSynchronously(250);
        }
    }
}

export function writeFileWithRetry(filePath: string, content: string): void {
    const maxAttempts = process.platform === 'win32' ? 20 : 1;
    for (let attempt = 1; ; attempt++) {
        try {
            fs.writeFileSync(filePath, content);
            return;
        }
        catch (error) {
            if (attempt >= maxAttempts || !isRetryableFileSystemError(error)) {
                throw error;
            }

            sleepSynchronously(250);
        }
    }
}

function isRetryableFileSystemError(error: unknown): boolean {
    if (process.platform !== 'win32' || !error || typeof error !== 'object') {
        return false;
    }

    const code = (error as NodeJS.ErrnoException).code;
    return code === 'EBUSY' || code === 'EPERM' || code === 'EACCES' || code === 'ENOTEMPTY';
}
