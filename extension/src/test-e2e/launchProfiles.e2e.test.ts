import * as assert from 'assert';
import * as fs from 'fs';
import * as path from 'path';
import type { ProjectLaunchConfiguration } from '../dcp/types';
import { getCommandInvocationCount, waitForCommandOutcome, waitForDebugSessionStartup, waitForNoDebugSessions, waitForNoRunningAppHost, waitForRepositoryIdle, waitForResourceState, waitForSelectedWorkspaceAppHost, waitForWorkspaceAppHost } from './helpers/assertions';
import { executeE2eControlCommand, removePath, restoreWorkspaceAppHostConfig, runE2eTeardown, stopAppHostIfRunning, writeFileWithRetry, writeWorkspaceAppHostConfigForPath } from './helpers/fixtures';
import { runProcess } from './helpers/process';
import { getProcessEntry } from './helpers/processArguments';
import { getCliPath, getPrimaryAppHostProjectPath, getWorkspaceRoot } from './helpers/paths';
import { acceptModalDialog, openAspireView } from './helpers/vscode';

suite('Aspire launch profiles E2E', function () {
    this.timeout(240000);

    const appHostProjectPath = getPrimaryAppHostProjectPath();
    const appHostDirectory = path.dirname(appHostProjectPath);
    const launchSettingsDirectory = path.join(appHostDirectory, 'Properties');
    const launchSettingsPath = path.join(launchSettingsDirectory, 'launchSettings.json');
    const launchJsonPath = path.join(getWorkspaceRoot(), '.vscode', 'launch.json');
    const appHostSourcePath = path.join(appHostDirectory, 'AppHost.cs');
    const denoAppHostDirectory = path.join(getWorkspaceRoot(), 'DenoAppHost');
    const denoAppHostPath = path.join(denoAppHostDirectory, 'apphost.mts');
    let originalLaunchSettings: FileSnapshot | undefined;
    let originalLaunchJson: FileSnapshot | undefined;
    let originalAppHostSource: FileSnapshot | undefined;
    let launchSettingsDirectoryExisted: boolean | undefined;

    teardown(async () => {
        await runE2eTeardown([
            () => executeE2eControlCommand({ name: 'stopDebugging' }),
            () => waitForNoDebugSessions().catch(() => undefined),
            () => waitForNoRunningAppHost().catch(() => undefined),
            () => fs.existsSync(denoAppHostPath) ? stopAppHostIfRunning(denoAppHostPath) : undefined,
            () => fs.existsSync(denoAppHostPath) ? waitForNoRunningAppHost(90000, denoAppHostPath) : undefined,
            () => restoreWorkspaceAppHostConfig(),
            () => removePath(denoAppHostDirectory, { recursive: true, force: true }),
            () => restoreFile(launchSettingsPath, originalLaunchSettings),
            () => restoreFile(launchJsonPath, originalLaunchJson),
            () => restoreFile(appHostSourcePath, originalAppHostSource),
            () => removeDirectoryIfCreated(launchSettingsDirectory, launchSettingsDirectoryExisted),
        ], 'Launch profiles E2E teardown failed.');
    });

    test('debugs a Deno AppHost through the built-in JavaScript debugger', async function () {
        this.timeout(600000);

        fs.mkdirSync(denoAppHostDirectory, { recursive: true });
        await runProcess(
            getCliPath(),
            ['init', '--language', 'typescript', '--non-interactive', '--suppress-agent-init'],
            { cwd: denoAppHostDirectory, timeoutMs: 180000 });
        const packageJsonPath = path.join(denoAppHostDirectory, 'package.json');
        const packageJson = JSON.parse(fs.readFileSync(packageJsonPath, 'utf8')) as Record<string, unknown>;
        packageJson.packageManager = 'deno@2.9.0';
        writeFileWithRetry(packageJsonPath, JSON.stringify(packageJson, undefined, 2));
        await runProcess('deno', ['install'], { cwd: denoAppHostDirectory, timeoutMs: 180000 });

        writeWorkspaceAppHostConfigForPath(denoAppHostPath);
        await openAspireView();
        await waitForSelectedWorkspaceAppHost(denoAppHostPath, 180000);
        // The wait above can open the workspace folder, which restarts the window with Explorer showing.
        await openAspireView();

        const beforeDebug = getCommandInvocationCount('aspire-vscode.debugAppHost');
        await executeE2eControlCommand({ name: 'debugAppHost', appHostPath: denoAppHostPath }, { waitFor: 'started' });
        await waitForCommandOutcome('aspire-vscode.debugAppHost', 'success', 60000, beforeDebug);
        // Deno's --inspect-wait blocks before evaluating apphost.mts, so AppHost startup proves
        // that pwa-node connected to the inspector and allowed execution to continue.
        await waitForDebugSessionStartup(denoAppHostPath, 300000);
    });

    test('uses the AppHost launch profile selected by launch.json', async () => {
        originalLaunchSettings = captureFile(launchSettingsPath);
        launchSettingsDirectoryExisted = fs.existsSync(launchSettingsDirectory);

        await openAspireView();
        await waitForRepositoryIdle();

        fs.mkdirSync(launchSettingsDirectory, { recursive: true });
        writeFileWithRetry(launchSettingsPath, JSON.stringify({
            profiles: {
                h1: {
                    commandName: 'Project',
                    environmentVariables: {
                        mode: '1',
                    },
                },
                h2: {
                    commandName: 'Project',
                    applicationUrl: 'http://localhost:15002',
                    environmentVariables: {
                        mode: '2',
                    },
                },
            },
        }, undefined, 2));

        const launchConfig: ProjectLaunchConfiguration = {
            type: 'project',
            project_path: appHostProjectPath,
        };
        const controlStatus = await executeE2eControlCommand({
            name: 'createResourceDebugConfiguration',
            launchConfig,
            env: [
                { name: 'mode', value: '1' },
                { name: 'DOTNET_LAUNCH_PROFILE', value: 'h1' },
                { name: 'ASPNETCORE_URLS', value: 'http://localhost:15001' },
                { name: 'EXPLICIT', value: 'from-cli' },
            ],
            debug: false,
            isApphost: true,
            debuggers: {
                apphost: {
                    launchProfile: 'h2',
                    env: {
                        EXPLICIT: 'from-launch-json',
                    },
                },
            },
            environmentKeys: ['mode', 'DOTNET_LAUNCH_PROFILE', 'ASPNETCORE_URLS', 'EXPLICIT'],
        }, { timeoutMs: 180000 });
        const debugConfiguration = controlStatus.result as PreparedDebugConfiguration;

        assert.deepStrictEqual(debugConfiguration.environment, {
            mode: '2',
            DOTNET_LAUNCH_PROFILE: 'h2',
            ASPNETCORE_URLS: 'http://localhost:15002',
            EXPLICIT: 'from-launch-json',
        });

        const cliHandoffLaunchConfig: ProjectLaunchConfiguration = {
            ...launchConfig,
            launch_profile: 'H2',
        };
        const cliHandoffStatus = await executeE2eControlCommand({
            name: 'createResourceDebugConfiguration',
            launchConfig: cliHandoffLaunchConfig,
            env: [
                { name: 'mode', value: '1' },
                { name: 'DOTNET_LAUNCH_PROFILE', value: 'h1' },
                { name: 'ASPNETCORE_URLS', value: 'http://localhost:15001' },
            ],
            debug: false,
            isApphost: true,
            environmentKeys: ['mode', 'DOTNET_LAUNCH_PROFILE', 'ASPNETCORE_URLS'],
        }, { timeoutMs: 180000 });
        const cliHandoffConfiguration = cliHandoffStatus.result as PreparedDebugConfiguration;

        assert.deepStrictEqual(cliHandoffConfiguration.environment, {
            mode: '2',
            DOTNET_LAUNCH_PROFILE: 'H2',
            ASPNETCORE_URLS: 'http://localhost:15002',
        });
    });

    test('uses nested launch profiles for the actual AppHost resource graph without C#', async function () {
        this.timeout(600000);
        originalLaunchSettings = captureFile(launchSettingsPath);
        originalLaunchJson = captureFile(launchJsonPath);
        originalAppHostSource = captureFile(appHostSourcePath);
        assert.ok(originalAppHostSource.exists, 'Expected generated AppHost source.');
        launchSettingsDirectoryExisted = fs.existsSync(launchSettingsDirectory);

        await openAspireView();
        await waitForWorkspaceAppHost();
        await waitForRepositoryIdle();
        fs.mkdirSync(launchSettingsDirectory, { recursive: true });
        writeFileWithRetry(launchSettingsPath, JSON.stringify({
            profiles: {
                h1: { commandName: 'Project', environmentVariables: { mode: '1' } },
                h2: { commandName: 'Project', environmentVariables: { mode: '2' } },
            },
        }, undefined, 2));
        const appHostSource = originalAppHostSource.content.replace(
            'builder.Build().Run();',
            `if (builder.Configuration["mode"] == "2")
{
    builder.AddExecutable("e2e-profile-two", "node", ".", "-e", "setInterval(() => {}, 1000)");
}

builder.Build().Run();`);
        assert.notStrictEqual(appHostSource, originalAppHostSource.content, 'Expected generated AppHost source to contain builder.Build().Run().');
        writeFileWithRetry(appHostSourcePath, appHostSource);
        fs.mkdirSync(path.dirname(launchJsonPath), { recursive: true });
        writeFileWithRetry(launchJsonPath, JSON.stringify({
            version: '0.2.0',
            configurations: [{
                type: 'aspire',
                request: 'launch',
                name: 'Nested h2',
                program: appHostProjectPath,
                dashboardBrowser: 'none',
                debuggers: { apphost: { launchProfile: 'h2' } },
            }],
        }, undefined, 2));

        const status = await executeE2eControlCommand({
            name: 'startDebugging',
            configurationName: 'Nested h2',
        }, { timeoutMs: 180000 });
        assert.strictEqual(status.result, true);
        await waitForDebugSessionStartup(appHostProjectPath, 180000);
        await Promise.all([
            waitForResourceState('e2e-worker', ['Running'], 120000),
            waitForResourceState('e2e-profile-two', ['Running'], 120000),
        ]);
    });

    test('starts the union of CLI slices over conflicting launch profile and debugger slice settings', async function () {
        this.timeout(600000);
        originalLaunchSettings = captureFile(launchSettingsPath);
        originalLaunchJson = captureFile(launchJsonPath);
        originalAppHostSource = captureFile(appHostSourcePath);
        assert.ok(originalAppHostSource.exists, 'Expected generated AppHost source.');
        launchSettingsDirectoryExisted = fs.existsSync(launchSettingsDirectory);

        await openAspireView();
        await waitForWorkspaceAppHost();
        await waitForRepositoryIdle();
        // Every spelling below names a slice the CLI did not select. The scalar keys must be
        // replaced and the array entries blanked, or 'other' would join the selection.
        fs.mkdirSync(launchSettingsDirectory, { recursive: true });
        writeFileWithRetry(launchSettingsPath, JSON.stringify({
            profiles: {
                slices: {
                    commandName: 'Project',
                    environmentVariables: {
                        Aspire__Slice: 'other',
                        Aspire__CliSlice: 'other',
                        Aspire__CliSlice__0: 'other',
                        'aspire:clislice:1': 'other',
                    },
                },
            },
        }, undefined, 2));
        const appHostSource = originalAppHostSource.content.replace(
            'builder.Build().Run();',
            `#pragma warning disable ASPIRESLICES001
var catalogSlice = builder.AddSlice("catalog");
var basketSlice = builder.AddSlice("basket");
var otherSlice = builder.AddSlice("other");
builder.AddExecutable("e2e-slice-catalog", "node", ".", "-e", "setInterval(() => {}, 1000)").WithSlices(catalogSlice);
builder.AddExecutable("e2e-slice-basket", "node", ".", "-e", "setInterval(() => {}, 1000)").WithSlices(basketSlice);
builder.AddExecutable("e2e-slice-other", "node", ".", "-e", "setInterval(() => {}, 1000)").WithSlices(otherSlice);
#pragma warning restore ASPIRESLICES001

builder.Build().Run();`);
        assert.notStrictEqual(appHostSource, originalAppHostSource.content, 'Expected generated AppHost source to contain builder.Build().Run().');
        writeFileWithRetry(appHostSourcePath, appHostSource);
        const launchConfigurationName = 'Aspire CLI slices E2E';
        fs.mkdirSync(path.dirname(launchJsonPath), { recursive: true });
        writeFileWithRetry(launchJsonPath, JSON.stringify({
            version: '0.2.0',
            configurations: [{
                type: 'aspire',
                request: 'launch',
                name: launchConfigurationName,
                program: appHostProjectPath,
                command: 'run',
                launchProfile: 'slices',
                args: ['--slice', 'catalog', '--slice', 'basket'],
                dashboardBrowser: 'none',
                debuggers: { apphost: { env: { 'Aspire:CliSlice': 'other' } } },
            }],
        }, undefined, 2));

        const status = await executeE2eControlCommand({
            name: 'startDebugging',
            configurationName: launchConfigurationName,
        }, { timeoutMs: 600000 });
        assert.strictEqual(status.result, true);
        await waitForDebugSessionStartup(appHostProjectPath, 600000);
        await Promise.all([
            waitForResourceState('e2e-slice-catalog', ['Running'], 180000),
            waitForResourceState('e2e-slice-basket', ['Running'], 180000),
            waitForResourceState('e2e-slice-other', ['NotStarted'], 180000),
            waitForResourceState('e2e-worker', ['NotStarted'], 180000),
        ]);
        assert.deepStrictEqual(
            await getAspireCliArguments(appHostProjectPath, argument => argument === '--slice' || argument === 'catalog' || argument === 'basket'),
            ['--slice', 'catalog', '--slice', 'basket']);
    });

    test('forwards launch profiles from launch.json and the AppHost start tool to the selected CLI', async () => {
        originalLaunchSettings = captureFile(launchSettingsPath);
        originalLaunchJson = captureFile(launchJsonPath);
        launchSettingsDirectoryExisted = fs.existsSync(launchSettingsDirectory);

        await openAspireView();
        await waitForRepositoryIdle();
        const discovered = await waitForWorkspaceAppHost();
        const appHostPath = discovered.state.workspaceAppHostPath ?? appHostProjectPath;
        const relativeAppHostPath = path.relative(getWorkspaceRoot(), appHostPath).split(path.sep).join('/');

        fs.mkdirSync(launchSettingsDirectory, { recursive: true });
        writeFileWithRetry(launchSettingsPath, JSON.stringify({
            profiles: {
                'Development HTTPS': {
                    commandName: 'Project',
                },
                '--no-build': {
                    commandName: 'Project',
                },
            },
        }, undefined, 2));

        const launchConfigurationName = 'Aspire launch profile E2E';
        fs.mkdirSync(path.dirname(launchJsonPath), { recursive: true });
        writeFileWithRetry(launchJsonPath, JSON.stringify({
            version: '0.2.0',
            configurations: [{
                type: 'aspire',
                request: 'launch',
                name: launchConfigurationName,
                program: appHostPath,
                command: 'run',
                launchProfile: 'Development HTTPS',
                dashboardBrowser: 'none',
            }],
        }, undefined, 2));

        const launchStatus = await executeE2eControlCommand({
            name: 'startDebugging',
            configurationName: launchConfigurationName,
        }, { timeoutMs: 600000 });
        assert.strictEqual(launchStatus.result, true);
        await waitForDebugSessionStartup(appHostPath, 600000);
        assert.deepStrictEqual(
            await getAspireCliLaunchProfileArgument(appHostPath),
            '--launch-profile=Development HTTPS');

        await executeE2eControlCommand({ name: 'stopDebugging' });
        await waitForNoDebugSessions(180000);
        await waitForNoRunningAppHost(180000, appHostPath);

        const invocation = invokeLanguageModelTool({
            appHostPath: relativeAppHostPath,
            mode: 'run',
            launchProfile: '--no-build',
        });
        invocation.catch(() => undefined);
        const dialog = await acceptModalDialog('Yes', 180000, 'launch-profile-language-model-tool');
        const toolResult = await invocation;

        assert.strictEqual(dialog.message, 'Start Aspire AppHost');
        assert.strictEqual(dialog.details, `Start the Aspire AppHost ${relativeAppHostPath} in run mode using launch profile --no-build?`);
        assert.strictEqual(toolResult.outcome, 'started');
        assert.strictEqual(toolResult.requestedMode, 'run');
        assert.strictEqual(toolResult.effectiveMode, 'run');
        await waitForDebugSessionStartup(appHostPath, 600000);
        assert.deepStrictEqual(
            await getAspireCliLaunchProfileArgument(appHostPath),
            '--launch-profile=--no-build');
    });
});

interface PreparedDebugConfiguration {
    environment: Record<string, string | undefined>;
}

interface LifecycleToolResult {
    outcome: string;
    requestedMode?: string;
    effectiveMode?: string;
}

type FileSnapshot =
    | { exists: false }
    | { exists: true; content: string };

async function invokeLanguageModelTool(input: Record<string, unknown>): Promise<LifecycleToolResult> {
    const status = await executeE2eControlCommand({
        name: 'invokeLanguageModelTool',
        toolName: 'aspire_apphost_start',
        input,
    }, { timeoutMs: 600000 });
    if (status.errorMessage) {
        throw new Error(`AppHost start tool failed: ${status.errorMessage}`);
    }

    const result = status.result as { results: string[] };
    assert.strictEqual(result.results.length, 1);
    return JSON.parse(result.results[0]) as LifecycleToolResult;
}

async function getAspireCliLaunchProfileArgument(appHostPath: string): Promise<string | undefined> {
    return (await getAspireCliArguments(appHostPath, argument => argument.startsWith('--launch-profile=')))[0];
}

async function getAspireCliArguments(appHostPath: string, predicate: (argument: string) => boolean): Promise<string[]> {
    const status = await executeE2eControlCommand({ name: 'getDebugSessionProcessInfo', appHostPath });
    const processInfo = status.result as { cliPid?: number };
    assert.ok(processInfo.cliPid, `Expected the E2E state bridge to report the Aspire CLI process: ${JSON.stringify(status)}`);

    const processEntry = await getProcessEntry(processInfo.cliPid);
    assert.ok(processEntry, `Expected Aspire CLI process ${processInfo.cliPid} to still be running.`);
    return processEntry.arguments.filter(predicate);
}

function captureFile(filePath: string): FileSnapshot {
    return fs.existsSync(filePath)
        ? { exists: true, content: fs.readFileSync(filePath, 'utf8') }
        : { exists: false };
}

function restoreFile(filePath: string, snapshot: FileSnapshot | undefined): void {
    if (snapshot === undefined) {
        return;
    }

    if (!snapshot.exists) {
        fs.rmSync(filePath, { force: true });
        return;
    }

    writeFileWithRetry(filePath, snapshot.content);
}

function removeDirectoryIfCreated(directoryPath: string, existed: boolean | undefined): void {
    if (existed === false && fs.existsSync(directoryPath)) {
        fs.rmdirSync(directoryPath);
    }
}
