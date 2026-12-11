import * as assert from 'assert';
import { EventEmitter } from 'events';
import fs = require('fs');
import http = require('http');
import https = require('https');
import * as os from 'os';
import * as path from 'path';
import { spawnSync } from 'node:child_process';
import * as sinon from 'sinon';
import * as vscode from 'vscode';
import { getResourceDebuggerExtensions, prepareDebugSession } from '../debugger/debuggerExtensions';
import { azureFunctionsDebuggerExtension, externalBuildAzureFunctionsDebuggerExtension } from '../debugger/languages/azureFunctions';
import { DotNetService } from '../debugger/languages/dotnet';
import { cleanupRun, registerRunCleanup } from '../debugger/runCleanupRegistry';
import { AspireDebugSession } from '../debugger/AspireDebugSession';
import { AspireResourceExtendedDebugConfiguration, AzureFunctionsExternalBuildLaunchConfiguration, AzureFunctionsLaunchConfiguration, EnvVar, LaunchOptions } from '../dcp/types';
import { azureFunctionsCmdDelayedExpansion, azureFunctionsCmdPercentArgument, azureFunctionsExternalBuildEvaluationFailed, azureFunctionsInvalidExternalBuildConfiguration, azureFunctionsInvalidProcessId, azureFunctionsPowerShellShimArgument, azureFunctionsSdkEndpointConflict, azureFunctionsUnsupportedSdkInvocation, azureFunctionsUnsupportedTaskShell } from '../loc/strings';
import { getSupportedCapabilities } from '../capabilities';
import { extensionLogOutputChannel } from '../utils/logging';

suite('Azure Functions Debugger Extension Tests', () => {
    const defaultBuildOutputPath = path.join('/workspace', 'FunctionsApp', 'bin', 'Debug', 'net10.0');
    const defaultTempPath = path.join(defaultBuildOutputPath, 'aspire-functions-worker-test');
    const defaultWorkerPidArgument = path.join('aspire-functions-worker-test', 'worker-startup.json').split(path.sep).join('/');
    const defaultWorkerPid = 4343;
    let activateAzureFunctionsExtension: sinon.SinonStub;
    let fsMkdtempSync: sinon.SinonStub;
    let fsReadFileSync: sinon.SinonStub;
    let fsRmSync: sinon.SinonStub;
    let funcHostStatus: string;
    let getAzureFunctionsApi: sinon.SinonStub;
    let taskHarness: ReturnType<typeof stubRegisteredFuncTaskExecution>;
    setup(() => {
        sinon.stub(process, 'kill').returns(true);
        fsMkdtempSync = sinon.stub(fs, 'mkdtempSync').returns(defaultTempPath);
        fsReadFileSync = sinon.stub(fs, 'readFileSync').returns(
            `${JSON.stringify({ name: 'dotnet-worker-startup', workerProcessId: defaultWorkerPid })}\n`);
        fsRmSync = sinon.stub(fs, 'rmSync');
        funcHostStatus = 'Running';
        taskHarness = stubRegisteredFuncTaskExecution();
        ({ activate: activateAzureFunctionsExtension, getApi: getAzureFunctionsApi } = installAzureFunctionsExtensionStub());
    });

    teardown(() => {
        cleanupRun('azure-functions-test-run');
        sinon.restore();
    });

    suite('externally built Functions', () => {
        const projectPath = path.join('/workspace', 'FunctionsApp', 'FunctionsApp.csproj');
        const targetPath = path.join('/workspace', 'FunctionsApp', 'bin', 'Release', 'custom', 'FunctionsApp.dll');
        const hostDirectory = path.join('/workspace', 'FunctionsApp', 'custom-host');
        const buildWorkingDirectory = path.join('/workspace', 'sdk-context');

        for (const debug of [false, true]) {
            for (const forceBuild of [false, true]) {
                test(`preserves the coordinated build context and task lifecycle (debug=${debug}, forceBuild=${forceBuild})`, async () => {
                    const buildEnvironment = { BUILD_FLAVOR: 'custom', BUILD_ONLY_SECRET: 'private-build-value' };
                    const launchConfiguration: AzureFunctionsExternalBuildLaunchConfiguration = {
                        ...createExternalBuildLaunchConfiguration(projectPath),
                        build_configuration: 'Release',
                        build_environment: buildEnvironment,
                        build_environment_suppress: ['MSBuildSDKsPath', 'MSBuildExtensionsPath'],
                        build_working_directory: buildWorkingDirectory,
                    };
                    const buildDotNetProject = sinon.stub(DotNetService.prototype, 'buildDotNetProject').resolves();
                    const getDotNetTargetPath = sinon.stub(DotNetService.prototype, 'getDotNetTargetPath').resolves(targetPath);
                    const getRunProperties = sinon.stub(DotNetService.prototype, 'getDotNetProjectRunProperties').resolves({
                        targetPath,
                        runCommand: 'func',
                        runArguments: 'host start --sdk-only-flag',
                        runWorkingDirectory: hostDirectory,
                    });
                    sinon.stub(fs, 'existsSync').callsFake(value => value === targetPath || value === hostDirectory);
                    const ownedDirectory = path.join(hostDirectory, 'aspire-functions-worker-external');
                    fsMkdtempSync.returns(ownedDirectory);
                    const statusServer = await createFuncHostStatusServer(() => funcHostStatus);
                    const args = ['--port', String(statusServer.port), '--verbose'];
                    const debugConfiguration = createDebugConfiguration(projectPath, args);
                    const runtimeEnvironment = [
                        ...createEnvironmentVariables(),
                        { name: 'BUILD_FLAVOR', value: 'runtime' },
                        { name: 'RUNTIME_ONLY', value: 'runtime-value' },
                    ];

                    try {
                        const resourceSession = await externalBuildAzureFunctionsDebuggerExtension.createDebugSessionConfigurationCallback!(
                            launchConfiguration,
                            args,
                            runtimeEnvironment,
                            { ...createLaunchOptions(debug), forceBuild },
                            debugConfiguration);

                        sinon.assert.notCalled(buildDotNetProject);
                        sinon.assert.notCalled(getDotNetTargetPath);
                        sinon.assert.calledOnceWithExactly(getRunProperties, projectPath, 'Release', buildEnvironment, buildWorkingDirectory);
                        assert.deepStrictEqual(getRunProperties.firstCall.thisValue.buildEnvironmentSuppress, ['MSBuildSDKsPath', 'MSBuildExtensionsPath']);
                        sinon.assert.callOrder(getRunProperties, activateAzureFunctionsExtension, vscode.tasks.executeTask as sinon.SinonStub);
                        assert.deepStrictEqual(buildEnvironment, { BUILD_FLAVOR: 'custom', BUILD_ONLY_SECRET: 'private-build-value' });
                        const task = taskHarness.getExecutedTask()!;
                        const execution = task.execution as vscode.ShellExecution;
                        assert.strictEqual(execution.options?.cwd, hostDirectory);
                        assert.deepStrictEqual(execution.options?.env, Object.fromEntries(runtimeEnvironment.map(entry => [entry.name, entry.value])));
                        assert.deepStrictEqual(task.definition, {
                            type: 'func',
                            command: 'host start',
                            args: [
                                '--sdk-only-flag',
                                ...args,
                                ...(debug ? ['--dotnet-isolated-debug'] : []),
                                '--enable-json-output',
                                '--json-output-file', 'aspire-functions-worker-external/worker-startup.json',
                            ],
                        });
                        sinon.assert.calledOnceWithExactly(fsMkdtempSync, path.join(hostDirectory, 'aspire-functions-worker-'));
                        if (debug) {
                            assert.strictEqual(resourceSession, undefined);
                            assert.strictEqual(debugConfiguration.type, 'coreclr');
                            assert.strictEqual(debugConfiguration.request, 'attach');
                            assert.strictEqual(debugConfiguration.processId, String(defaultWorkerPid));
                            assert.strictEqual(debugConfiguration.program, undefined);
                            assert.strictEqual(debugConfiguration.env, undefined);
                            cleanupRun(debugConfiguration.runId);
                            taskHarness.end(0);
                        } else {
                            assert.ok(resourceSession);
                            assert.strictEqual(resourceSession.processId, defaultWorkerPid);
                            const stop = resourceSession.stopSession();
                            taskHarness.end(0);
                            await stop;
                            assert.strictEqual(await resourceSession.termination, -1);
                        }
                        sinon.assert.calledOnce(taskHarness.getExecution()!.terminate as sinon.SinonStub);
                        sinon.assert.calledOnceWithExactly(fsRmSync, ownedDirectory, { recursive: true, force: true });
                        sinon.assert.notCalled(process.kill as sinon.SinonStub);
                    } finally {
                        await close(statusServer.server);
                    }
                });
            }
        }

        for (const [runCommand, prefix, selectedCommand] of [
            ['func', 'start', 'func'],
            ['func.exe', 'host start', 'func.exe'],
            ['cmd', '/C func start', 'func'],
            ['cmd.exe', '/c func host start', 'func'],
            ['C:\\Program Files\\Core Tools\\func.exe', 'start', 'C:\\Program Files\\Core Tools\\func.exe'],
            ['C:\\Windows\\System32\\cmd.exe', '/C "C:\\Program Files\\Core Tools\\func.cmd" host start', 'C:\\Program Files\\Core Tools\\func.cmd'],
        ]) {
            for (const debug of [false, true]) {
                for (const jsonOutput of ['generated', 'separate', 'equals']) {
                    test(`retains SDK and caller tokens for ${runCommand} ${prefix} (debug=${debug}, json=${jsonOutput})`, async () => {
                        const jsonPath = 'metadata directory/worker.json';
                        const sdkJsonText = jsonOutput === 'separate' ? ` --json-output-file "${jsonPath}"`
                            : jsonOutput === 'equals' ? ` "--json-output-file=${jsonPath}"` : '';
                        const sdkJsonArgs = jsonOutput === 'separate' ? ['--json-output-file', jsonPath]
                            : jsonOutput === 'equals' ? [`--json-output-file=${jsonPath}`] : [];
                        const runArguments = prefix + String.raw` --port 7193 --label "host start" --empty "" --literal "a\"b" --path "C:\custom host\\" --label host --label host` + sdkJsonText;
                        const callerArgs = ['--port', '7193', '--label', 'host', '--caller-empty', ''];
                        const originalCallerArgs = [...callerArgs];
                        const properties = { targetPath, runCommand, runArguments, runWorkingDirectory: hostDirectory };
                        sinon.stub(DotNetService.prototype, 'getDotNetProjectRunProperties').resolves(properties);
                        const build = sinon.stub(DotNetService.prototype, 'buildDotNetProject').resolves();
                        sinon.stub(fs, 'existsSync').returns(true);
                        fsMkdtempSync.returns(path.join(hostDirectory, 'aspire-functions-worker-test'));
                        if (jsonOutput !== 'generated') {
                            fsReadFileSync.withArgs(path.resolve(hostDirectory, jsonPath), 'utf8')
                                .onFirstCall().returns('')
                                .onSecondCall().returns(`${JSON.stringify({ name: 'dotnet-worker-startup', workerProcessId: defaultWorkerPid })}\n`);
                        }
                        const requestedPorts: number[] = [];
                        stubFuncHostStatusRequests(() => 'Running', port => requestedPorts.push(port));

                        try {
                            await externalBuildAzureFunctionsDebuggerExtension.createDebugSessionConfigurationCallback!(
                                createExternalBuildLaunchConfiguration(projectPath),
                                callerArgs, [], { ...createLaunchOptions(debug), forceBuild: true }, createDebugConfiguration(projectPath));

                            const executedTask = taskHarness.getExecutedTask()!;
                            assert.deepStrictEqual(executedTask.definition.args, [
                                '--label', 'host start', '--empty', '', '--literal', 'a"b',
                                '--path', 'C:\\custom host\\', '--label', 'host', '--label', 'host',
                                ...sdkJsonArgs, ...callerArgs,
                                ...(debug ? ['--dotnet-isolated-debug'] : []), '--enable-json-output',
                                ...(jsonOutput === 'generated' ? ['--json-output-file', defaultWorkerPidArgument] : []),
                            ]);
                            assert.ok(
                                (executedTask.execution as vscode.ShellExecution).commandLine?.includes(selectedCommand),
                                `Expected the task command to preserve ${selectedCommand}.`);
                            assert.deepStrictEqual(callerArgs, originalCallerArgs);
                            assert.strictEqual(properties.runArguments, runArguments);
                            assert.deepStrictEqual(requestedPorts, debug ? [] : [7193]);
                            sinon.assert.notCalled(build);
                            if (jsonOutput !== 'generated') {
                                sinon.assert.notCalled(fsMkdtempSync);
                            }
                        } finally {
                            cleanupRun('azure-functions-test-run');
                            if (taskHarness.getExecutedTask()) {
                                taskHarness.end(0);
                            }
                        }
                    });
                }
            }
        }

        test('removes equivalent SDK endpoint options while preserving the selected command and unrelated flags', async () => {
            const selectedCommand = 'C:\\Program Files\\Core Tools\\func.exe';
            sinon.stub(DotNetService.prototype, 'getDotNetProjectRunProperties').resolves({
                targetPath,
                runCommand: selectedCommand,
                runArguments: 'start -p=7193 --useHttps false --cert "certificate.pfx" --password "secret" --label sdk',
                runWorkingDirectory: hostDirectory,
            });
            sinon.stub(fs, 'existsSync').returns(true);
            fsMkdtempSync.returns(path.join(hostDirectory, 'aspire-functions-worker-test'));

            try {
                await externalBuildAzureFunctionsDebuggerExtension.createDebugSessionConfigurationCallback!(
                    createExternalBuildLaunchConfiguration(projectPath),
                    ['--port', '7193', '--useHttps=false', '--cert', 'certificate.pfx', '--password', 'secret'],
                    [],
                    createLaunchOptions(true),
                    createDebugConfiguration(projectPath));

                const task = taskHarness.getExecutedTask()!;
                assert.deepStrictEqual(task.definition.args, [
                    '--label', 'sdk',
                    '--port', '7193',
                    '--useHttps=false',
                    '--cert', 'certificate.pfx',
                    '--password', 'secret',
                    '--dotnet-isolated-debug',
                    '--enable-json-output',
                    '--json-output-file', defaultWorkerPidArgument,
                ]);
                assert.ok((task.execution as vscode.ShellExecution).commandLine?.includes(selectedCommand));
            } finally {
                cleanupRun('azure-functions-test-run');
                if (taskHarness.getExecutedTask()) {
                    taskHarness.end(0);
                }
            }
        });

        for (const [runArguments, modelArgs] of [
            ['start --port 7193 --label private-sdk-value', ['--port', '8123']],
            ['start --useHttps --label private-sdk-value', ['--port', '7193']],
            ['start --cert private-sdk-value.pfx', ['--port', '7193', '--useHttps']],
            ['start --password private-sdk-value', ['--port', '7193', '--useHttps']],
        ] as const) {
            test(`rejects SDK endpoint settings that do not match the Aspire model (${runArguments.split(' ')[1]})`, async () => {
                sinon.stub(DotNetService.prototype, 'getDotNetProjectRunProperties').resolves({
                    targetPath,
                    runCommand: 'func',
                    runArguments,
                    runWorkingDirectory: hostDirectory,
                });
                const info = sinon.stub(extensionLogOutputChannel, 'info');
                const warn = sinon.stub(extensionLogOutputChannel, 'warn');
                const error = sinon.stub(extensionLogOutputChannel, 'error');

                await assert.rejects(
                    externalBuildAzureFunctionsDebuggerExtension.createDebugSessionConfigurationCallback!(
                        createExternalBuildLaunchConfiguration(projectPath),
                        [...modelArgs],
                        [],
                        createLaunchOptions(true),
                        createDebugConfiguration(projectPath)),
                    { message: azureFunctionsSdkEndpointConflict });

                assert.strictEqual(JSON.stringify([...info.args, ...warn.args, ...error.args]).includes('private-sdk-value'), false);
                sinon.assert.notCalled(activateAzureFunctionsExtension);
                sinon.assert.notCalled(vscode.tasks.executeTask as sinon.SinonStub);
            });
        }

        for (const { sdkPort, modelArgs, accepted } of [
            { sdkPort: 7071, modelArgs: ['--port', '8123'], accepted: true },
            { sdkPort: 7072, modelArgs: ['--port', '8123'], accepted: false },
            { sdkPort: 7071, modelArgs: [], accepted: false },
            { sdkPort: 7071, modelArgs: ['--port', 'invalid'], accepted: false },
        ]) {
            test(`reconciles SDK ports against the replicated profile declaration (${sdkPort}, ${modelArgs.join(' ') || 'missing listener'})`, async () => {
                sinon.stub(DotNetService.prototype, 'getDotNetProjectRunProperties').resolves({
                    targetPath,
                    runCommand: 'func',
                    runArguments: `start --port ${sdkPort} --label sdk`,
                    runWorkingDirectory: hostDirectory,
                });
                sinon.stub(fs, 'existsSync').returns(true);
                fsMkdtempSync.returns(path.join(hostDirectory, 'aspire-functions-worker-test'));
                const launchConfiguration: AzureFunctionsExternalBuildLaunchConfiguration = {
                    ...createExternalBuildLaunchConfiguration(projectPath),
                    launch_profile_port: 7071,
                };
                const launch = externalBuildAzureFunctionsDebuggerExtension.createDebugSessionConfigurationCallback!(
                    launchConfiguration, modelArgs, [], createLaunchOptions(true), createDebugConfiguration(projectPath));
                if (!accepted) {
                    await assert.rejects(launch, { message: azureFunctionsSdkEndpointConflict });
                    sinon.assert.notCalled(vscode.tasks.executeTask as sinon.SinonStub);
                    return;
                }

                try {
                    await launch;
                    assert.deepStrictEqual(taskHarness.getExecutedTask()!.definition.args, [
                        '--label', 'sdk', '--port', '8123', '--dotnet-isolated-debug', '--enable-json-output',
                        '--json-output-file', defaultWorkerPidArgument,
                    ]);
                } finally {
                    cleanupRun('azure-functions-test-run');
                    if (taskHarness.getExecutedTask()) {
                        taskHarness.end(0);
                    }
                }
            });
        }

        test('requires an allocated replica listener even when SDK options do not contain a port', async () => {
            sinon.stub(DotNetService.prototype, 'getDotNetProjectRunProperties').resolves({
                targetPath, runCommand: 'func', runArguments: 'start --label sdk', runWorkingDirectory: hostDirectory,
            });
            const launchConfiguration: AzureFunctionsExternalBuildLaunchConfiguration = {
                ...createExternalBuildLaunchConfiguration(projectPath),
                launch_profile_port: 7071,
            };
            await assert.rejects(
                externalBuildAzureFunctionsDebuggerExtension.createDebugSessionConfigurationCallback!(
                    launchConfiguration, [], [], createLaunchOptions(true), createDebugConfiguration(projectPath)),
                { message: azureFunctionsSdkEndpointConflict });
            sinon.assert.notCalled(vscode.tasks.executeTask as sinon.SinonStub);
        });

        for (const [runCommand, runArguments] of [
            ['dotnet', 'exec "private-sdk-value.dll" host start'],
            ['func', '--version --password private-sdk-value'],
            ['func', 'host stop --password private-sdk-value'],
            ['func', ''],
            ['cmd', '/C echo func start --password private-sdk-value'],
            ['cmd', '/D /C func start --password private-sdk-value'],
            ['cmd', '/C "func start --password private-sdk-value"'],
            ['other-tool', 'start --password private-sdk-value'],
        ]) {
            test(`rejects unsupported SDK invocation ${runCommand} without rebuilding or disclosing arguments (${runArguments.split(' ')[0]})`, async () => {
                sinon.stub(DotNetService.prototype, 'getDotNetProjectRunProperties').resolves({
                    targetPath, runCommand, runArguments, runWorkingDirectory: hostDirectory,
                });
                const build = sinon.stub(DotNetService.prototype, 'buildDotNetProject').resolves();
                sinon.stub(fs, 'existsSync').returns(true);
                const info = sinon.stub(extensionLogOutputChannel, 'info');
                const warn = sinon.stub(extensionLogOutputChannel, 'warn');
                const error = sinon.stub(extensionLogOutputChannel, 'error');

                await assert.rejects(externalBuildAzureFunctionsDebuggerExtension.createDebugSessionConfigurationCallback!(
                    createExternalBuildLaunchConfiguration(projectPath),
                    [], [], { ...createLaunchOptions(false), forceBuild: true }, createDebugConfiguration(projectPath)),
                { message: azureFunctionsUnsupportedSdkInvocation });
                assert.strictEqual(JSON.stringify([...info.args, ...warn.args, ...error.args]).includes('private-sdk-value'), false);
                sinon.assert.notCalled(build);
                sinon.assert.notCalled(activateAzureFunctionsExtension);
                sinon.assert.notCalled(vscode.tasks.executeTask as sinon.SinonStub);
                sinon.assert.notCalled(fsMkdtempSync);
            });
        }

        test('validates SDK-only shell arguments before starting a task without rebuilding', async () => {
            sinon.stub(DotNetService.prototype, 'getDotNetProjectRunProperties').resolves({
                targetPath, runCommand: 'func', runArguments: 'start --password private-sdk-value\0', runWorkingDirectory: hostDirectory,
            });
            const build = sinon.stub(DotNetService.prototype, 'buildDotNetProject').resolves();
            sinon.stub(fs, 'existsSync').returns(true);

            await assert.rejects(externalBuildAzureFunctionsDebuggerExtension.createDebugSessionConfigurationCallback!(
                createExternalBuildLaunchConfiguration(projectPath),
                [], [], createLaunchOptions(true), createDebugConfiguration(projectPath)), /control characters/);
            sinon.assert.notCalled(build);
            sinon.assert.notCalled(vscode.tasks.executeTask as sinon.SinonStub);
            sinon.assert.notCalled(fsMkdtempSync);
        });

        for (const debug of [false, true]) {
            test(`normalizes generated flags across SDK and caller arguments without deduplicating values (debug=${debug})`, async () => {
                sinon.stub(DotNetService.prototype, 'getDotNetProjectRunProperties').resolves({
                    targetPath, runCommand: 'func',
                    runArguments: 'start --dotnet-isolated-debug=false --enable-json-output false --label start',
                    runWorkingDirectory: hostDirectory,
                });
                sinon.stub(fs, 'existsSync').returns(true);
                fsMkdtempSync.returns(path.join(hostDirectory, 'aspire-functions-worker-test'));
                stubFuncHostStatusRequests(() => 'Running', () => { });

                try {
                    await externalBuildAzureFunctionsDebuggerExtension.createDebugSessionConfigurationCallback!(
                        createExternalBuildLaunchConfiguration(projectPath),
                        ['--enable-json-output=false', '--dotnet-isolated-debug', 'false', '--label', 'start'],
                        [], createLaunchOptions(debug), createDebugConfiguration(projectPath));

                    assert.deepStrictEqual(taskHarness.getExecutedTask()!.definition.args, [
                        debug ? '--dotnet-isolated-debug' : '--dotnet-isolated-debug=false',
                        '--enable-json-output', '--label', 'start',
                        ...(debug ? [] : ['--dotnet-isolated-debug', 'false']),
                        '--label', 'start', '--json-output-file', defaultWorkerPidArgument,
                    ]);
                } finally {
                    cleanupRun('azure-functions-test-run');
                    taskHarness.end(0);
                }
            });
        }

        for (const buildEnvironment of [undefined, {}]) {
            test(`uses SDK default configuration with ${buildEnvironment === undefined ? 'omitted' : 'empty'} build environment`, async () => {
                const launchConfiguration = {
                    ...createExternalBuildLaunchConfiguration(projectPath),
                    build_environment: buildEnvironment,
                };
                const buildDotNetProject = sinon.stub(DotNetService.prototype, 'buildDotNetProject').resolves();
                const getRunProperties = sinon.stub(DotNetService.prototype, 'getDotNetProjectRunProperties').resolves({
                    targetPath,
                    runCommand: 'func',
                    runArguments: 'host start',
                    runWorkingDirectory: hostDirectory,
                });
                sinon.stub(fs, 'existsSync').returns(true);

                await externalBuildAzureFunctionsDebuggerExtension.createDebugSessionConfigurationCallback!(
                    launchConfiguration, [], [], createLaunchOptions(true), createDebugConfiguration(projectPath));

                sinon.assert.calledOnceWithExactly(getRunProperties, projectPath, undefined, buildEnvironment, path.dirname(projectPath));
                sinon.assert.notCalled(buildDotNetProject);
                cleanupRun('azure-functions-test-run');
                taskHarness.end(0);
            });
        }

        for (const debug of [false, true]) {
            test(`prepares the existing Functions orchestration and debugger settings (debug=${debug})`, async () => {
                sinon.stub(DotNetService.prototype, 'getDotNetProjectRunProperties').resolves({
                    targetPath,
                    runCommand: 'func',
                    runArguments: 'host start',
                    runWorkingDirectory: hostDirectory,
                });
                sinon.stub(fs, 'existsSync').returns(true);
                const buildDotNetProject = sinon.stub(DotNetService.prototype, 'buildDotNetProject').resolves();
                const startDebugging = sinon.stub(vscode.debug, 'startDebugging').resolves(false);
                const statusServer = await createFuncHostStatusServer(() => 'Running');

                try {
                    const prepared = await prepareDebugSession(
                        {
                            type: 'aspire', request: 'launch', name: 'Aspire', program: '',
                            debuggers: {
                                'azure-functions': { justMyCode: true, stopAtEntry: false },
                                'azure-functions-with-external-build.v1': { stopAtEntry: true },
                            },
                        },
                        createExternalBuildLaunchConfiguration(projectPath),
                        ['--port', String(statusServer.port)],
                        [],
                        createLaunchOptions(debug),
                        externalBuildAzureFunctionsDebuggerExtension);

                    assert.strictEqual(prepared.debugConfiguration.resourceType, 'azure-functions-with-external-build.v1');
                    assert.strictEqual(prepared.debugConfiguration.targetPath, projectPath);
                    assert.strictEqual(prepared.debugConfiguration.justMyCode, true);
                    assert.strictEqual(prepared.debugConfiguration.stopAtEntry, true);
                    assert.strictEqual(prepared.debugConfiguration.noDebug, !debug);
                    assert.strictEqual(prepared.debugConfiguration.request, debug ? 'attach' : 'launch');
                    assert.strictEqual(!!prepared.alreadyStartedSession, !debug);
                    sinon.assert.notCalled(startDebugging);
                    sinon.assert.notCalled(buildDotNetProject);
                    if (prepared.alreadyStartedSession) {
                        const stop = prepared.alreadyStartedSession.stopSession();
                        taskHarness.end(0);
                        await stop;
                    } else {
                        cleanupRun('azure-functions-test-run');
                        taskHarness.end(0);
                    }
                } finally {
                    await close(statusServer.server);
                }
            });
        }

        test('cancels worker discovery and terminates the external-build task without rebuilding', async () => {
            let startedPolling!: () => void;
            const polling = new Promise<void>(resolve => startedPolling = resolve);
            fsReadFileSync.callsFake(() => {
                startedPolling();
                throw Object.assign(new Error('worker metadata does not exist'), { code: 'ENOENT' });
            });
            stubFuncHostStatusRequests(() => 'Starting', () => { });
            sinon.stub(DotNetService.prototype, 'getDotNetProjectRunProperties').resolves({
                targetPath,
                runCommand: 'func',
                runArguments: 'host start',
                runWorkingDirectory: hostDirectory,
            });
            sinon.stub(fs, 'existsSync').returns(true);
            const buildDotNetProject = sinon.stub(DotNetService.prototype, 'buildDotNetProject').resolves();
            const launch = externalBuildAzureFunctionsDebuggerExtension.createDebugSessionConfigurationCallback!(
                createExternalBuildLaunchConfiguration(projectPath), [], [], createLaunchOptions(false), createDebugConfiguration(projectPath));
            const rejected = assert.rejects(launch);
            await polling;

            cleanupRun('azure-functions-test-run');
            taskHarness.end(0);
            await rejected;
            sinon.assert.notCalled(buildDotNetProject);
            sinon.assert.calledOnce(taskHarness.getExecution()!.terminate as sinon.SinonStub);
            sinon.assert.calledOnceWithExactly(fsRmSync, defaultTempPath, { recursive: true, force: true });
        });

        const invalidMetadata: Array<[string, Record<string, unknown>]> = [
            ['missing project', { project_path: undefined }],
            ['empty project', { project_path: ' ' }],
            ['relative project', { project_path: 'FunctionsApp.csproj' }],
            ['non-string project', { project_path: 17 }],
            ['NUL project', { project_path: `${projectPath}\0` }],
            ['missing SDK directory', { build_working_directory: undefined }],
            ['empty SDK directory', { build_working_directory: '' }],
            ['relative SDK directory', { build_working_directory: 'sdk-context' }],
            ['non-string SDK directory', { build_working_directory: 17 }],
            ['missing build suppression', { suppress_build: undefined }],
            ['disabled build suppression', { suppress_build: false }],
            ['non-boolean build suppression', { suppress_build: 'true' }],
            ['empty build configuration', { build_configuration: '' }],
            ['non-string build configuration', { build_configuration: 17 }],
            ['newline build configuration', { build_configuration: 'Release\nDebug' }],
            ['null profile port', { launch_profile_port: null }],
            ['non-numeric profile port', { launch_profile_port: '7071' }],
            ['zero profile port', { launch_profile_port: 0 }],
            ['negative profile port', { launch_profile_port: -1 }],
            ['fractional profile port', { launch_profile_port: 7071.5 }],
            ['out-of-range profile port', { launch_profile_port: 65536 }],
            ['null build environment', { build_environment: null }],
            ['non-object build environment', { build_environment: 'private-build-value' }],
            ['array build environment', { build_environment: [] }],
            ['invalid environment name', { build_environment: { 'INVALID=NAME': 'private-build-value' } }],
            ['empty environment name', { build_environment: { '': 'private-build-value' } }],
            ['non-string environment value', { build_environment: { BUILD_FLAVOR: 17 } }],
            ['NUL environment value', { build_environment: { BUILD_FLAVOR: 'private-build-value\0' } }],
            ['unknown mode', { mode: 'Unsupported' }],
        ];
        for (const [label, invalidFields] of invalidMetadata) {
            test(`rejects ${label} without rebuilding or exposing build environment`, async () => {
                const launchConfiguration = {
                    ...createExternalBuildLaunchConfiguration(projectPath),
                    build_environment: { BUILD_ONLY_SECRET: 'private-build-value' },
                    ...invalidFields,
                } as AzureFunctionsExternalBuildLaunchConfiguration;
                const buildDotNetProject = sinon.stub(DotNetService.prototype, 'buildDotNetProject').resolves();
                const getRunProperties = sinon.stub(DotNetService.prototype, 'getDotNetProjectRunProperties');

                assert.throws(
                    () => externalBuildAzureFunctionsDebuggerExtension.getProjectFile(launchConfiguration),
                    { message: azureFunctionsInvalidExternalBuildConfiguration });
                await assert.rejects(
                    externalBuildAzureFunctionsDebuggerExtension.createDebugSessionConfigurationCallback!(
                        launchConfiguration, [], [], { ...createLaunchOptions(false), forceBuild: true }, createDebugConfiguration(projectPath)),
                    { message: azureFunctionsInvalidExternalBuildConfiguration });
                sinon.assert.notCalled(buildDotNetProject);
                sinon.assert.notCalled(getRunProperties);
                sinon.assert.notCalled(activateAzureFunctionsExtension);
                sinon.assert.notCalled(vscode.tasks.executeTask as sinon.SinonStub);
            });
        }

        test('sanitizes evaluation failures instead of rebuilding with defaults', async () => {
            const buildDotNetProject = sinon.stub(DotNetService.prototype, 'buildDotNetProject').resolves();
            sinon.stub(DotNetService.prototype, 'getDotNetProjectRunProperties').rejects(
                new Error('MSBuild failed with BUILD_ONLY_SECRET=private-build-value'));
            const info = sinon.stub(extensionLogOutputChannel, 'info');
            const warn = sinon.stub(extensionLogOutputChannel, 'warn');
            const error = sinon.stub(extensionLogOutputChannel, 'error');
            const launchConfiguration: AzureFunctionsExternalBuildLaunchConfiguration = {
                ...createExternalBuildLaunchConfiguration(projectPath),
                build_environment: { BUILD_ONLY_SECRET: 'private-build-value' },
            };

            await assert.rejects(
                externalBuildAzureFunctionsDebuggerExtension.createDebugSessionConfigurationCallback!(
                    launchConfiguration,
                    [], [], createLaunchOptions(false), createDebugConfiguration(projectPath)),
                { message: azureFunctionsExternalBuildEvaluationFailed(projectPath) });
            assert.strictEqual(JSON.stringify([...info.args, ...warn.args, ...error.args]).includes('private-build-value'), false);
            sinon.assert.notCalled(buildDotNetProject);
            sinon.assert.notCalled(vscode.tasks.executeTask as sinon.SinonStub);
        });

        for (const missingPath of [targetPath, hostDirectory]) {
            test(`rejects missing prebuilt ${missingPath === targetPath ? 'output' : 'host directory'} without rebuilding`, async () => {
                const buildDotNetProject = sinon.stub(DotNetService.prototype, 'buildDotNetProject').resolves();
                sinon.stub(DotNetService.prototype, 'getDotNetProjectRunProperties').resolves({
                    targetPath,
                    runCommand: 'func',
                    runArguments: 'host start',
                    runWorkingDirectory: hostDirectory,
                });
                sinon.stub(fs, 'existsSync').callsFake(value => value !== missingPath);

                await assert.rejects(
                    externalBuildAzureFunctionsDebuggerExtension.createDebugSessionConfigurationCallback!(
                        createExternalBuildLaunchConfiguration(projectPath), [], [], createLaunchOptions(false), createDebugConfiguration(projectPath)),
                    /does not exist.*building is suppressed/);
                sinon.assert.notCalled(buildDotNetProject);
                sinon.assert.notCalled(vscode.tasks.executeTask as sinon.SinonStub);
            });
        }

        for (const invalidProperties of [
            { targetPath: '' },
            { targetPath: 'relative.dll' },
            { runWorkingDirectory: undefined },
            { runWorkingDirectory: 'relative-directory' },
        ]) {
            test(`rejects invalid SDK run properties: ${Object.keys(invalidProperties)[0]}`, async () => {
                const buildDotNetProject = sinon.stub(DotNetService.prototype, 'buildDotNetProject').resolves();
                sinon.stub(DotNetService.prototype, 'getDotNetProjectRunProperties').resolves({
                    targetPath,
                    runCommand: 'func',
                    runArguments: 'host start',
                    runWorkingDirectory: hostDirectory,
                    ...invalidProperties,
                });
                await assert.rejects(
                    externalBuildAzureFunctionsDebuggerExtension.createDebugSessionConfigurationCallback!(
                        createExternalBuildLaunchConfiguration(projectPath), [], [], createLaunchOptions(false), createDebugConfiguration(projectPath)),
                    { message: azureFunctionsInvalidExternalBuildConfiguration });
                sinon.assert.notCalled(buildDotNetProject);
                sinon.assert.notCalled(vscode.tasks.executeTask as sinon.SinonStub);
            });
        }

        test('propagates task startup failure and cleans external-build run state', async () => {
            const buildDotNetProject = sinon.stub(DotNetService.prototype, 'buildDotNetProject').resolves();
            sinon.stub(DotNetService.prototype, 'getDotNetProjectRunProperties').resolves({
                targetPath,
                runCommand: 'func',
                runArguments: 'host start',
                runWorkingDirectory: hostDirectory,
            });
            sinon.stub(fs, 'existsSync').returns(true);
            taskHarness.endOnStart(23);

            await assert.rejects(
                externalBuildAzureFunctionsDebuggerExtension.createDebugSessionConfigurationCallback!(
                    createExternalBuildLaunchConfiguration(projectPath), [], [], createLaunchOptions(true), createDebugConfiguration(projectPath)),
                /Azure Functions task exited with code 23 before startup completed/);
            sinon.assert.notCalled(buildDotNetProject);
            sinon.assert.calledOnceWithExactly(fsRmSync, defaultTempPath, { recursive: true, force: true });
            sinon.assert.notCalled(process.kill as sinon.SinonStub);
        });
    });

    test('builds the project and returns the worker process in run mode', async () => {
        const projectPath = path.join('/workspace', 'FunctionsApp', 'FunctionsApp.csproj');
        const targetPath = path.join('/workspace', 'FunctionsApp', 'bin', 'Debug', 'net10.0', 'FunctionsApp.dll');
        const certificatePath = path.join('/workspace with spaces', 'FunctionsApp', 'aspire-functions-https.pfx');
        const getDotNetTargetPath = sinon.stub(DotNetService.prototype, 'getDotNetTargetPath').resolves(targetPath);
        const buildDotNetProject = sinon.stub(DotNetService.prototype, 'buildDotNetProject').resolves();
        const statusServer = await createFuncHostStatusServer(() => funcHostStatus);
        const debugConfiguration = createDebugConfiguration(projectPath, ['--port', String(statusServer.port), '--cert', certificatePath, '--password', ')456Y7R.D*S3Fwdr7mAv-p']);

        stubTaskShell('win32', { path: 'C:\\Windows\\System32\\WindowsPowerShell\\v1.0\\powershell.exe' });

        try {
            const resourceDebugSession = await azureFunctionsDebuggerExtension.createDebugSessionConfigurationCallback!(
                createLaunchConfiguration(projectPath),
                debugConfiguration.args as string[],
                createEnvironmentVariables(),
                createLaunchOptions(false),
                debugConfiguration);

            assert.ok(getDotNetTargetPath.calledOnceWith(projectPath));
            assert.ok(buildDotNetProject.calledOnceWith(projectPath));
            sinon.assert.callOrder(buildDotNetProject, getDotNetTargetPath, activateAzureFunctionsExtension, vscode.tasks.executeTask as sinon.SinonStub);
            assert.ok(resourceDebugSession);
            assert.strictEqual(resourceDebugSession.id, 'azure-functions-test-run');
            assert.strictEqual(resourceDebugSession.processId, defaultWorkerPid);
            assert.strictEqual(debugConfiguration.processId, undefined);

            const stop = resourceDebugSession.stopSession();
            taskHarness.end(0);
            await stop;
            assert.strictEqual(await resourceDebugSession.termination, -1);
            sinon.assert.notCalled(process.kill as sinon.SinonStub);
        } finally {
            await close(statusServer.server);
        }
    });

    test('keeps unconditional legacy builds despite V2-only suppression metadata and force-build options', async () => {
        const projectPath = path.join('/workspace', 'FunctionsApp', 'FunctionsApp.csproj');
        const targetPath = path.join(defaultBuildOutputPath, 'FunctionsApp.dll');
        const buildDotNetProject = sinon.stub(DotNetService.prototype, 'buildDotNetProject').resolves();
        const getDotNetTargetPath = sinon.stub(DotNetService.prototype, 'getDotNetTargetPath').resolves(targetPath);
        const getRunProperties = sinon.stub(DotNetService.prototype, 'getDotNetProjectRunProperties');

        await azureFunctionsDebuggerExtension.createDebugSessionConfigurationCallback!(
            { ...createLaunchConfiguration(projectPath), suppress_build: true } as AzureFunctionsLaunchConfiguration,
            [], [], { ...createLaunchOptions(true), forceBuild: true }, createDebugConfiguration(projectPath));

        sinon.assert.calledOnceWithExactly(buildDotNetProject, projectPath);
        sinon.assert.calledOnceWithExactly(getDotNetTargetPath, projectPath);
        assert.deepStrictEqual(buildDotNetProject.firstCall.thisValue.buildEnvironmentSuppress, []);
        sinon.assert.notCalled(getRunProperties);
        cleanupRun('azure-functions-test-run');
        taskHarness.end(0);
    });

    test('executes a registered func host task with a VS Code-accepted definition in run mode', async () => {
        const projectPath = path.join('/workspace', 'FunctionsApp', 'FunctionsApp.csproj');
        const targetPath = path.join('/workspace', 'FunctionsApp', 'bin', 'Debug', 'net10.0', 'FunctionsApp.dll');
        const certificatePath = path.join('/workspace with spaces', 'FunctionsApp', 'aspire-functions-https.pfx');
        const statusServer = await createFuncHostStatusServer(() => funcHostStatus);
        const debugConfiguration = createDebugConfiguration(projectPath, ['--port', String(statusServer.port), '--cert', certificatePath, '--password', ')456Y7R.D*S3Fwdr7mAv-p']);

        sinon.stub(DotNetService.prototype, 'getDotNetTargetPath').resolves(targetPath);
        sinon.stub(DotNetService.prototype, 'buildDotNetProject').resolves();
        stubTaskShell('win32', { path: 'C:\\Windows\\System32\\WindowsPowerShell\\v1.0\\powershell.exe' });

        try {
            const resourceDebugSession = await azureFunctionsDebuggerExtension.createDebugSessionConfigurationCallback!(
                createLaunchConfiguration(projectPath),
                debugConfiguration.args as string[],
                createEnvironmentVariables(),
                createLaunchOptions(false),
                debugConfiguration);

            const executedTask = taskHarness.getExecutedTask();
            assert.ok(executedTask, 'Expected createDebugSessionConfigurationCallback to execute a registered func task');

            const shellExecution = executedTask.execution as vscode.ShellExecution;
            assert.deepStrictEqual(executedTask.definition, {
                type: 'func',
                command: 'host start',
                args: [
                    '--port', String(statusServer.port),
                    '--cert', certificatePath,
                    '--password', ')456Y7R.D*S3Fwdr7mAv-p',
                    '--enable-json-output',
                    '--json-output-file', defaultWorkerPidArgument
                ]
            });
            assert.strictEqual(executedTask.name, 'func: host start');
            assert.strictEqual(executedTask.source, 'func');
            assert.ok(shellExecution instanceof vscode.ShellExecution);
            assert.strictEqual(shellExecution.options?.cwd, path.dirname(targetPath));
            assert.deepStrictEqual(shellExecution.options?.env, {
                AzureWebJobsStorage: 'UseDevelopmentStorage=true',
                ASPIRE_HTTPS_PORTS: '7042',
            });
            sinon.assert.callOrder(
                activateAzureFunctionsExtension,
                vscode.tasks.onDidStartTaskProcess as sinon.SinonStub,
                vscode.tasks.onDidEndTaskProcess as sinon.SinonStub,
                vscode.tasks.executeTask as sinon.SinonStub);
            sinon.assert.notCalled(getAzureFunctionsApi);

            const stop = resourceDebugSession?.stopSession();
            taskHarness.end(0);
            await stop;
            sinon.assert.calledOnce(taskHarness.getExecution()!.terminate as sinon.SinonStub);
            sinon.assert.notCalled(process.kill as sinon.SinonStub);
        } finally {
            await close(statusServer.server);
        }
    });

    test('waits for the exact func task exit when stopping a run session and remains idempotent', async () => {
        const projectPath = path.join('/workspace', 'FunctionsApp', 'FunctionsApp.csproj');
        const targetPath = path.join('/workspace', 'FunctionsApp', 'bin', 'Debug', 'net10.0', 'FunctionsApp.dll');
        const buildOutputPath = path.dirname(targetPath);
        const statusServer = await createFuncHostStatusServer(() => funcHostStatus);
        const unrelatedExecution = createFuncTaskExecution(buildOutputPath, 'workspace', 'echo func');

        sinon.stub(DotNetService.prototype, 'getDotNetTargetPath').resolves(targetPath);
        sinon.stub(DotNetService.prototype, 'buildDotNetProject').resolves();

        try {
            const resourceDebugSession = await azureFunctionsDebuggerExtension.createDebugSessionConfigurationCallback!(
                createLaunchConfiguration(projectPath),
                ['--port', String(statusServer.port)],
                [],
                createLaunchOptions(false),
                createDebugConfiguration(projectPath));

            assert.ok(resourceDebugSession);
            let firstStopResolved = false;
            let secondStopResolved = false;
            const firstStop = resourceDebugSession.stopSession().then(() => firstStopResolved = true);
            const secondStop = resourceDebugSession.stopSession().then(() => secondStopResolved = true);

            await Promise.resolve();
            assert.strictEqual(firstStopResolved, false);
            assert.strictEqual(secondStopResolved, false);
            sinon.assert.calledOnce(taskHarness.getExecution()!.terminate as sinon.SinonStub);

            taskHarness.endExecution(unrelatedExecution, 0);
            await Promise.resolve();
            assert.strictEqual(firstStopResolved, false);
            assert.strictEqual(secondStopResolved, false);

            taskHarness.end(0);
            await Promise.all([firstStop, secondStop]);

            assert.strictEqual(firstStopResolved, true);
            assert.strictEqual(secondStopResolved, true);
            assert.strictEqual(await resourceDebugSession.termination, -1);
            sinon.assert.calledOnce(taskHarness.getExecution()!.terminate as sinon.SinonStub);
            sinon.assert.notCalled(process.kill as sinon.SinonStub);
        } finally {
            await close(statusServer.server);
        }
    });

    test('run cleanup terminates the exact func task once without killing the worker', async () => {
        const projectPath = path.join('/workspace', 'FunctionsApp', 'FunctionsApp.csproj');
        const targetPath = path.join('/workspace', 'FunctionsApp', 'bin', 'Debug', 'net10.0', 'FunctionsApp.dll');
        const statusServer = await createFuncHostStatusServer(() => funcHostStatus);

        sinon.stub(DotNetService.prototype, 'getDotNetTargetPath').resolves(targetPath);
        sinon.stub(DotNetService.prototype, 'buildDotNetProject').resolves();

        try {
            const resourceDebugSession = await azureFunctionsDebuggerExtension.createDebugSessionConfigurationCallback!(
                createLaunchConfiguration(projectPath),
                ['--port', String(statusServer.port)],
                [],
                createLaunchOptions(false),
                createDebugConfiguration(projectPath));

            assert.ok(resourceDebugSession);
            cleanupRun('azure-functions-test-run');
            cleanupRun('azure-functions-test-run');
            taskHarness.end(0);
            await resourceDebugSession.termination;

            sinon.assert.calledOnce(taskHarness.getExecution()!.terminate as sinon.SinonStub);
            sinon.assert.notCalled(process.kill as sinon.SinonStub);
        } finally {
            await close(statusServer.server);
        }
    });

    test('finishes run cleanup after the bounded shutdown period when the exact task exit is missing', async () => {
        const projectPath = path.join('/workspace', 'FunctionsApp', 'FunctionsApp.csproj');
        const targetPath = path.join('/workspace', 'FunctionsApp', 'bin', 'Debug', 'net10.0', 'FunctionsApp.dll');
        const statusServer = await createFuncHostStatusServer(() => funcHostStatus);

        sinon.stub(DotNetService.prototype, 'getDotNetTargetPath').resolves(targetPath);
        sinon.stub(DotNetService.prototype, 'buildDotNetProject').resolves();
        const warn = sinon.stub(extensionLogOutputChannel, 'warn');
        let clock: sinon.SinonFakeTimers | undefined;

        try {
            const resourceDebugSession = await azureFunctionsDebuggerExtension.createDebugSessionConfigurationCallback!(
                createLaunchConfiguration(projectPath),
                ['--port', String(statusServer.port)],
                [],
                createLaunchOptions(false),
                createDebugConfiguration(projectPath));

            assert.ok(resourceDebugSession);
            clock = sinon.useFakeTimers({ shouldClearNativeTimers: true });
            const stop = resourceDebugSession.stopSession();
            await clock.tickAsync(30_000);
            await stop;

            assert.strictEqual(await resourceDebugSession.termination, -1);
            sinon.assert.calledOnce(taskHarness.getExecution()!.terminate as sinon.SinonStub);
            sinon.assert.calledWithMatch(warn, sinon.match(/did not report an exit within 30 seconds/));
            sinon.assert.notCalled(process.kill as sinon.SinonStub);
        } finally {
            clock?.restore();
            await close(statusServer.server);
        }
    });

    test('retains the exact func task end listener after a successful debug launch', async () => {
        const projectPath = path.join('/workspace', 'FunctionsApp', 'FunctionsApp.csproj');
        const targetPath = path.join('/workspace', 'FunctionsApp', 'bin', 'Debug', 'net10.0', 'FunctionsApp.dll');
        const debugConfiguration = createDebugConfiguration(projectPath);

        sinon.stub(DotNetService.prototype, 'getDotNetTargetPath').resolves(targetPath);
        sinon.stub(DotNetService.prototype, 'buildDotNetProject').resolves();

        await azureFunctionsDebuggerExtension.createDebugSessionConfigurationCallback!(
            createLaunchConfiguration(projectPath),
            [],
            [],
            createLaunchOptions(true),
            debugConfiguration);

        sinon.assert.notCalled(taskHarness.getEndListenerDispose());

        cleanupRun('azure-functions-test-run');
        sinon.assert.notCalled(taskHarness.getEndListenerDispose());
        taskHarness.end(0);
        await new Promise<void>(resolve => setImmediate(resolve));

        sinon.assert.calledOnce(taskHarness.getExecution()!.terminate as sinon.SinonStub);
        sinon.assert.calledOnce(taskHarness.getEndListenerDispose());
        sinon.assert.notCalled(process.kill as sinon.SinonStub);
    });

    for (const externalBuild of [false, true]) {
        for (const { executable, windows, modes } of [
            { executable: 'powershell.exe', windows: true, modes: [undefined] },
            { executable: 'pwsh.exe', windows: true, modes: ['Legacy', 'Windows', 'Standard'] },
            { executable: 'pwsh', windows: false, modes: ['Legacy', 'Standard'] },
        ]) {
            for (const mode of modes) {
                for (const shim of windows ? ['native', 'cmd', 'ps1', 'ps1-local'] as const : ['native', 'ps1', 'ps1-local'] as const) {
                    test(`round-trips real native argv through ${executable} (${mode ?? '5.1 default'}, shim=${shim}, externalBuild=${externalBuild})`, async function () {
                        this.timeout(30000);
                        if ((process.platform === 'win32') !== windows) {
                            this.skip();
                        }

                        const probe = spawnSync(executable, ['-NoLogo', '-NoProfile', '-NonInteractive', '-Command', 'exit 0']);
                        if (probe.error && 'code' in probe.error && probe.error.code === 'ENOENT') {
                            this.skip();
                        }
                        assert.strictEqual(probe.status, 0, String(probe.error ?? probe.stderr));

                        const projectPath = path.join('/workspace', 'FunctionsApp', 'FunctionsApp.csproj');
                        const targetPath = path.join(defaultBuildOutputPath, 'FunctionsApp.dll');
                        sinon.stub(DotNetService.prototype, 'getDotNetTargetPath').resolves(targetPath);
                        sinon.stub(DotNetService.prototype, 'buildDotNetProject').resolves();
                        sinon.stub(DotNetService.prototype, 'getDotNetProjectRunProperties').resolves({
                            targetPath,
                            runCommand: 'func',
                            runArguments: 'host start',
                            runWorkingDirectory: defaultBuildOutputPath,
                        });
                        sinon.stub(fs, 'existsSync').returns(true);
                        stubTaskShell(process.platform, { path: executable });
                        const args = [
                            '--password', "Aspire E2E p@ss'\\\"word",
                            '--literal', "a\\\"b'$value`",
                            '--quotes', "O'\u2018\u2019\u201A\u201BNeil",
                            '--path', 'C:\\Users\\O\u2019Neil\\project with spaces\\',
                            '--backslashes', String.raw`a\\\"b`,
                            '--delimiters', 'x"\u2019; & echo INJECTED; \u2018"y',
                            '--empty', '',
                            '--following', 'value after empty',
                            '--cors', '*',
                            '--functions', 'App*',
                            '--question', '?',
                            '--bracket', '[ab]',
                            '--home', '~/functions.pfx',
                            ...(shim !== 'cmd' ? ['--expansion', 'literal%PATH%!value!'] : []),
                        ];
                        const debuggerExtension = externalBuild ? externalBuildAzureFunctionsDebuggerExtension : azureFunctionsDebuggerExtension;
                        const configuration = externalBuild ? createExternalBuildLaunchConfiguration(projectPath) : createLaunchConfiguration(projectPath);
                        const native = await createNativeArgvFixture(shim);
                        const exitCode = shim === 'ps1-local' ? 23 : 0;

                        try {
                            for (const file of ['App.dll', 'appsettings.json', 'host.json', 'a', 'b']) {
                                await fs.promises.writeFile(path.join(native.cwd, file), '');
                            }
                            await debuggerExtension.createDebugSessionConfigurationCallback!(
                                configuration, args, [], createLaunchOptions(true), createDebugConfiguration(projectPath));
                            const task = taskHarness.getExecutedTask()!;
                            const execution = task.execution as vscode.ShellExecution;
                            const command = [
                                `[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)`,
                                ...(mode ? [`$PSNativeCommandArgumentPassing = '${mode}'`] : []),
                                `Set-Alias func '${native.command.replace(/['\u2018\u2019\u201A\u201B]/g, '$&$&')}'`,
                                execution.commandLine,
                            ].join('; ');
                            // Match VS Code's outer native -Command boundary as well as PowerShell's
                            // inner call to the actual executable (or a batch shim forwarding %*).
                            const result = spawnSync(executable, ['-NoLogo', '-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'RemoteSigned', '-Command', command], {
                                cwd: native.cwd,
                                encoding: 'utf8',
                                timeout: 20000,
                                windowsVerbatimArguments: true,
                                env: { ...process.env, ...native.env, ASPIRE_FUNCTIONS_ARGV_EXIT_CODE: String(exitCode), POWERSHELL_TELEMETRY_OPTOUT: '1' },
                            });

                            assert.strictEqual(result.status, exitCode, result.stderr || String(result.error));
                            assert.deepStrictEqual(JSON.parse(result.stdout.trim()), ['host', 'start', ...task.definition.args]);
                        } finally {
                            cleanupRun('azure-functions-test-run');
                            if (taskHarness.getExecutedTask()) {
                                taskHarness.end(0);
                            }
                            await native.dispose();
                        }
                    });
                }
            }
        }
    }

    for (const target of ['function', 'custom-script', 'npm-shim-with-node-function']) {
        test(`preserves raw PowerShell arguments for ${target} instead of applying native serialization`, async function () {
            const executable = process.platform === 'win32' ? 'powershell.exe' : 'pwsh';
            const probe = spawnSync(executable, ['-NoLogo', '-NoProfile', '-NonInteractive', '-Command', 'exit 0']);
            if (probe.error && 'code' in probe.error && probe.error.code === 'ENOENT') {
                this.skip();
            }
            assert.strictEqual(probe.status, 0, String(probe.error ?? probe.stderr));

            const projectPath = path.join('/workspace', 'FunctionsApp', 'FunctionsApp.csproj');
            sinon.stub(DotNetService.prototype, 'getDotNetTargetPath').resolves(path.join(defaultBuildOutputPath, 'FunctionsApp.dll'));
            sinon.stub(DotNetService.prototype, 'buildDotNetProject').resolves();
            stubTaskShell(process.platform, { path: executable });
            const fixture = await createNativeArgvFixture('ps1');
            const args = ['--quoted', 'a"b', '--empty', '', '--following', 'value with spaces\\'];
            if (target === 'custom-script') {
                // Merely mentioning npm's target does not make a custom script a native shim.
                await fs.promises.writeFile(fixture.command, `# "$basedir/node_modules/azure-functions-core-tools/lib/main.js"
ConvertTo-Json -Compress -InputObject @($args)
`);
            }

            try {
                await azureFunctionsDebuggerExtension.createDebugSessionConfigurationCallback!(
                    createLaunchConfiguration(projectPath), args, [], createLaunchOptions(true), createDebugConfiguration(projectPath));
                const task = taskHarness.getExecutedTask()!;
                const setup = target === 'function'
                    ? 'function func { ConvertTo-Json -Compress -InputObject @($args) }'
                    : `Set-Alias func '${fixture.command.replace(/['\u2018\u2019\u201A\u201B]/g, '$&$&')}'`;
                const nodeFunction = target === 'npm-shim-with-node-function'
                    ? `function ${process.platform === 'win32' ? 'node.exe' : 'node'} { ConvertTo-Json -Compress -InputObject $args[1]; $global:LASTEXITCODE = 0 };`
                    : '';
                const result = spawnSync(executable, ['-NoLogo', '-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'RemoteSigned', '-Command',
                    `$PSNativeCommandArgumentPassing = 'Legacy'; ${nodeFunction} ${setup}; ${(task.execution as vscode.ShellExecution).commandLine}`], {
                    encoding: 'utf8', windowsVerbatimArguments: true, timeout: 20000,
                });
                assert.strictEqual(result.status, 0, result.stderr || String(result.error));
                assert.deepStrictEqual(JSON.parse(result.stdout.trim()), ['host', 'start', ...task.definition.args]);
            } finally {
                cleanupRun('azure-functions-test-run');
                if (taskHarness.getExecutedTask()) {
                    taskHarness.end(0);
                }
                await fixture.dispose();
            }
        });
    }

    for (const target of ['function', 'custom-script', 'policy-blocked-script']) {
        for (const fail of [false, true]) {
            test(`preserves the plain PowerShell status for ${target} (fail=${fail})`, async function () {
                if (target === 'policy-blocked-script' && process.platform !== 'win32') {
                    this.skip();
                }
                const executable = process.platform === 'win32' ? 'powershell.exe' : 'pwsh';
                const probe = spawnSync(executable, ['-NoLogo', '-NoProfile', '-NonInteractive', '-Command', 'exit 0']);
                if (probe.error && 'code' in probe.error && probe.error.code === 'ENOENT') {
                    this.skip();
                }
                assert.strictEqual(probe.status, 0, String(probe.error ?? probe.stderr));

                const projectPath = path.join('/workspace', 'FunctionsApp', 'FunctionsApp.csproj');
                sinon.stub(DotNetService.prototype, 'getDotNetTargetPath').resolves(path.join(defaultBuildOutputPath, 'FunctionsApp.dll'));
                sinon.stub(DotNetService.prototype, 'buildDotNetProject').resolves();
                stubTaskShell(process.platform, { path: executable });
                const fixture = await createNativeArgvFixture('ps1');
                await fs.promises.writeFile(fixture.command, fail ? 'exit 23' : 'exit 0');
                const functionBody = fail
                    ? "[CmdletBinding()] param([Parameter(ValueFromRemainingArguments=$true)][object[]]$Remaining); $PSCmdlet.WriteError([System.Management.Automation.ErrorRecord]::new([InvalidOperationException]::new('fixture function failed'), 'FixtureFailure', [System.Management.Automation.ErrorCategory]::InvalidOperation, $null))"
                    : '';
                const setup = target === 'function'
                    ? `function func { ${functionBody} }`
                    : `Set-Alias func '${fixture.command.replace(/['\u2018\u2019\u201A\u201B]/g, '$&$&')}'`;
                const executionPolicy = target === 'policy-blocked-script' ? 'Restricted' : 'RemoteSigned';
                const run = (command: string) => spawnSync(executable, ['-NoLogo', '-NoProfile', '-NonInteractive', '-ExecutionPolicy', executionPolicy, '-Command', `${setup}; ${command}`], {
                    encoding: 'utf8', windowsVerbatimArguments: true, timeout: 20000,
                });

                try {
                    await azureFunctionsDebuggerExtension.createDebugSessionConfigurationCallback!(
                        createLaunchConfiguration(projectPath), ['--empty', ''], [], createLaunchOptions(true), createDebugConfiguration(projectPath));
                    const direct = run('func');
                    assert.strictEqual(direct.status, fail || target === 'policy-blocked-script' ? 1 : 0, direct.stderr || String(direct.error));
                    const wrapped = run((taskHarness.getExecutedTask()!.execution as vscode.ShellExecution).commandLine!);
                    assert.strictEqual(wrapped.status, direct.status, wrapped.stderr || String(wrapped.error));
                } finally {
                    cleanupRun('azure-functions-test-run');
                    if (taskHarness.getExecutedTask()) {
                        taskHarness.end(0);
                    }
                    await fixture.dispose();
                }
            });
        }
    }

    for (const argument of ['private%SDK%value', 'private!SDK!value']) {
        test(`rejects unsafe PowerShell command-shim arguments without printing their values (${argument.includes('%') ? 'percent' : 'delayed expansion'})`, async function () {
            if (process.platform !== 'win32') {
                this.skip();
            }
            const projectPath = path.join('/workspace', 'FunctionsApp', 'FunctionsApp.csproj');
            sinon.stub(DotNetService.prototype, 'getDotNetTargetPath').resolves(path.join(defaultBuildOutputPath, 'FunctionsApp.dll'));
            sinon.stub(DotNetService.prototype, 'buildDotNetProject').resolves();
            stubTaskShell('win32', { path: 'powershell.exe' });
            const native = await createNativeArgvFixture('cmd');
            try {
                await azureFunctionsDebuggerExtension.createDebugSessionConfigurationCallback!(
                    createLaunchConfiguration(projectPath),
                    ['--password', argument], [], createLaunchOptions(true), createDebugConfiguration(projectPath));
                const commandLine = (taskHarness.getExecutedTask()!.execution as vscode.ShellExecution).commandLine;
                const result = spawnSync('powershell.exe', ['-NoLogo', '-NoProfile', '-NonInteractive', '-Command',
                    `Set-Alias func '${native.command.replace(/['\u2018\u2019\u201A\u201B]/g, '$&$&')}'; ${commandLine}`], {
                    encoding: 'utf8', windowsVerbatimArguments: true, env: { ...process.env, ...native.env },
                });

                assert.strictEqual(result.status, 1, String(result.error));
                assert.strictEqual(result.stdout, '');
                assert.strictEqual(result.stderr.trim(), azureFunctionsPowerShellShimArgument);
            } finally {
                cleanupRun('azure-functions-test-run');
                taskHarness.end(0);
                await native.dispose();
            }
        });
    }

    test('quotes HTTPS arguments for a configured cmd task shell', async () => {
        const projectPath = path.join('/workspace', 'FunctionsApp', 'FunctionsApp.csproj');
        const targetPath = path.join('/workspace', 'FunctionsApp', 'bin', 'Debug', 'net10.0', 'FunctionsApp.dll');
        const statusServer = await createFuncHostStatusServer(() => funcHostStatus);
        const debugConfiguration = createDebugConfiguration(projectPath, ['--port', String(statusServer.port), '--password', ')456Y7R.D*S3Fwdr7mAv-p']);

        sinon.stub(DotNetService.prototype, 'getDotNetTargetPath').resolves(targetPath);
        sinon.stub(DotNetService.prototype, 'buildDotNetProject').resolves();
        stubTaskShell('win32', { path: 'C:\\Windows\\System32\\cmd.exe', args: ['/d', '/v:on', '/c'] });

        try {
            await azureFunctionsDebuggerExtension.createDebugSessionConfigurationCallback!(
                createLaunchConfiguration(projectPath),
                debugConfiguration.args as string[],
                [],
                createLaunchOptions(false),
                debugConfiguration);

            assert.strictEqual(
                (taskHarness.getExecutedTask()?.execution as vscode.ShellExecution).commandLine,
                `func host start --port ${statusServer.port} --password ")456Y7R.D*S3Fwdr7mAv-p" --enable-json-output --json-output-file ${defaultWorkerPidArgument}`);
        } finally {
            await close(statusServer.server);
        }
    });

    test('uses a relative forward-slash worker metadata path for an Aspire-owned cmd task argument', async () => {
        const projectPath = path.join('/workspace', 'FunctionsApp', 'FunctionsApp.csproj');
        const targetPath = path.join('/workspace', 'Functions%!App', 'bin', 'Debug', 'net10.0', 'FunctionsApp.dll');
        const buildOutputPath = path.dirname(targetPath);
        const ownedMetadataDirectory = path.join(buildOutputPath, 'aspire-functions-worker-test');
        const ownedMetadataFile = path.join(ownedMetadataDirectory, 'worker-startup.json');
        const relativeMetadataFile = 'aspire-functions-worker-test/worker-startup.json';
        const debugConfiguration = createDebugConfiguration(projectPath);

        sinon.stub(DotNetService.prototype, 'getDotNetTargetPath').resolves(targetPath);
        sinon.stub(DotNetService.prototype, 'buildDotNetProject').resolves();
        fsMkdtempSync.returns(ownedMetadataDirectory);
        fsReadFileSync.withArgs(ownedMetadataFile, 'utf8').returns(
            `${JSON.stringify({ name: 'dotnet-worker-startup', workerProcessId: defaultWorkerPid })}\n`);
        stubTaskShell('win32', { path: 'C:\\Windows\\System32\\cmd.exe' });

        await azureFunctionsDebuggerExtension.createDebugSessionConfigurationCallback!(
            createLaunchConfiguration(projectPath),
            [],
            [],
            createLaunchOptions(true),
            debugConfiguration);

        const executedTask = taskHarness.getExecutedTask();
        assert.ok(executedTask);
        assert.deepStrictEqual(executedTask.definition.args, [
            '--dotnet-isolated-debug',
            '--enable-json-output',
            '--json-output-file',
            relativeMetadataFile
        ]);
        assert.strictEqual(
            (executedTask.execution as vscode.ShellExecution).commandLine,
            `func host start --dotnet-isolated-debug --enable-json-output --json-output-file ${relativeMetadataFile}`);
        assert.strictEqual(path.resolve(buildOutputPath, relativeMetadataFile), path.resolve(ownedMetadataFile));
        sinon.assert.calledOnceWithExactly(fsMkdtempSync, path.join(buildOutputPath, 'aspire-functions-worker-'));

        cleanupRun('azure-functions-test-run');
        taskHarness.end(0);
        await new Promise<void>(resolve => setImmediate(resolve));
        sinon.assert.calledOnceWithExactly(fsRmSync, ownedMetadataDirectory, { recursive: true, force: true });
    });

    for (const shell of ['bash', 'dash', 'ash']) {
        test(`quotes backslashes and apostrophes for a configured ${shell} task shell`, async () => {
            const projectPath = path.join('/workspace', 'FunctionsApp', 'FunctionsApp.csproj');
            const targetPath = path.join('/workspace', 'FunctionsApp', 'bin', 'Debug', 'net10.0', 'FunctionsApp.dll');
            const statusServer = await createFuncHostStatusServer(() => funcHostStatus);
            const debugConfiguration = createDebugConfiguration(projectPath, ['--port', String(statusServer.port), '--password', "a\\b'c"]);

            sinon.stub(DotNetService.prototype, 'getDotNetTargetPath').resolves(targetPath);
            sinon.stub(DotNetService.prototype, 'buildDotNetProject').resolves();
            stubTaskShell('linux', { path: `/bin/${shell}` });

            try {
                await azureFunctionsDebuggerExtension.createDebugSessionConfigurationCallback!(
                    createLaunchConfiguration(projectPath),
                    debugConfiguration.args as string[],
                    [],
                    createLaunchOptions(false),
                    debugConfiguration);

                assert.strictEqual(
                    (taskHarness.getExecutedTask()?.execution as vscode.ShellExecution).commandLine,
                    `func host start --port ${statusServer.port} --password 'a\\b'"'"'c' --enable-json-output --json-output-file ${defaultWorkerPidArgument}`);
            } finally {
                await close(statusServer.server);
            }
        });
    }

    test('quotes a backslash before an apostrophe for a configured fish task shell', async () => {
        const projectPath = path.join('/workspace', 'FunctionsApp', 'FunctionsApp.csproj');
        const targetPath = path.join('/workspace', 'FunctionsApp', 'bin', 'Debug', 'net10.0', 'FunctionsApp.dll');
        const statusServer = await createFuncHostStatusServer(() => funcHostStatus);
        const password = String.raw`prefix\'; touch /tmp/owned`;
        const debugConfiguration = createDebugConfiguration(projectPath, ['--port', String(statusServer.port), '--password', password]);

        sinon.stub(DotNetService.prototype, 'getDotNetTargetPath').resolves(targetPath);
        sinon.stub(DotNetService.prototype, 'buildDotNetProject').resolves();
        stubTaskShell('linux', { path: '/usr/bin/fish' });

        try {
            await azureFunctionsDebuggerExtension.createDebugSessionConfigurationCallback!(
                createLaunchConfiguration(projectPath),
                debugConfiguration.args as string[],
                [],
                createLaunchOptions(false),
                debugConfiguration);

            assert.strictEqual(
                (taskHarness.getExecutedTask()?.execution as vscode.ShellExecution).commandLine,
                `func host start --port ${statusServer.port} --password ${String.raw`'prefix\\\'; touch /tmp/owned'`} --enable-json-output --json-output-file ${defaultWorkerPidArgument}`);
        } finally {
            await close(statusServer.server);
        }
    });

    test('rejects percent expansion for a configured cmd task shell', async () => {
        const projectPath = path.join('/workspace', 'FunctionsApp', 'FunctionsApp.csproj');
        const targetPath = path.join('/workspace', 'FunctionsApp', 'bin', 'Debug', 'net10.0', 'FunctionsApp.dll');
        const debugConfiguration = createDebugConfiguration(projectPath, ['--password', '%TEMP%']);

        const getDotNetTargetPath = sinon.stub(DotNetService.prototype, 'getDotNetTargetPath').resolves(targetPath);
        const buildDotNetProject = sinon.stub(DotNetService.prototype, 'buildDotNetProject').resolves();
        stubTaskShell('win32', { path: 'C:\\Windows\\System32\\cmd.exe' });

        await assert.rejects(
            azureFunctionsDebuggerExtension.createDebugSessionConfigurationCallback!(
                createLaunchConfiguration(projectPath),
                debugConfiguration.args as string[],
                [],
                createLaunchOptions(false),
                debugConfiguration),
            (error: Error) => error.message === azureFunctionsCmdPercentArgument);
        sinon.assert.notCalled(buildDotNetProject);
        sinon.assert.notCalled(getDotNetTargetPath);
        sinon.assert.notCalled(vscode.tasks.executeTask as sinon.SinonStub);
    });

    test('rejects exclamation mark arguments for a configured cmd task shell', async () => {
        const projectPath = path.join('/workspace', 'FunctionsApp', 'FunctionsApp.csproj');
        const targetPath = path.join('/workspace', 'FunctionsApp', 'bin', 'Debug', 'net10.0', 'FunctionsApp.dll');
        const debugConfiguration = createDebugConfiguration(projectPath, ['--password', '!ASPIRE_PASSWORD!']);

        const getDotNetTargetPath = sinon.stub(DotNetService.prototype, 'getDotNetTargetPath').resolves(targetPath);
        const buildDotNetProject = sinon.stub(DotNetService.prototype, 'buildDotNetProject').resolves();
        stubTaskShell('win32', { path: 'C:\\Windows\\System32\\cmd.exe', args: ['/d', '/v:off', '/c'] });

        await assert.rejects(
            azureFunctionsDebuggerExtension.createDebugSessionConfigurationCallback!(
                createLaunchConfiguration(projectPath),
                debugConfiguration.args as string[],
                [],
                createLaunchOptions(false),
                debugConfiguration),
            (error: Error) => error.message === azureFunctionsCmdDelayedExpansion);
        sinon.assert.notCalled(buildDotNetProject);
        sinon.assert.notCalled(getDotNetTargetPath);
        sinon.assert.notCalled(vscode.tasks.executeTask as sinon.SinonStub);
    });

    test('rejects unsafe arguments for an unsupported task shell', async () => {
        const projectPath = path.join('/workspace', 'FunctionsApp', 'FunctionsApp.csproj');
        const targetPath = path.join('/workspace', 'FunctionsApp', 'bin', 'Debug', 'net10.0', 'FunctionsApp.dll');
        const debugConfiguration = createDebugConfiguration(projectPath, ['--password', ')unsafe']);

        const getDotNetTargetPath = sinon.stub(DotNetService.prototype, 'getDotNetTargetPath').resolves(targetPath);
        const buildDotNetProject = sinon.stub(DotNetService.prototype, 'buildDotNetProject').resolves();
        stubTaskShell('win32', { path: 'C:\\tools\\nu.exe' });

        await assert.rejects(
            azureFunctionsDebuggerExtension.createDebugSessionConfigurationCallback!(
                createLaunchConfiguration(projectPath),
                debugConfiguration.args as string[],
                [],
                createLaunchOptions(false),
                debugConfiguration),
            (error: Error) => error.message === azureFunctionsUnsupportedTaskShell);
        sinon.assert.notCalled(buildDotNetProject);
        sinon.assert.notCalled(getDotNetTargetPath);
        sinon.assert.notCalled(vscode.tasks.executeTask as sinon.SinonStub);
    });

    test('passes empty arguments through for an unsupported task shell', async () => {
        const projectPath = path.join('/workspace', 'FunctionsApp', 'FunctionsApp.csproj');
        const targetPath = path.join('/workspace', 'FunctionsApp', 'bin', 'Debug', 'net10.0', 'FunctionsApp.dll');
        const statusServer = await createFuncHostStatusServer(() => funcHostStatus);
        const debugConfiguration = createDebugConfiguration(projectPath);

        sinon.stub(DotNetService.prototype, 'getDotNetTargetPath').resolves(targetPath);
        sinon.stub(DotNetService.prototype, 'buildDotNetProject').resolves();
        stubTaskShell('win32', { path: 'C:\\tools\\nu.exe' });

        try {
            await azureFunctionsDebuggerExtension.createDebugSessionConfigurationCallback!(
                createLaunchConfiguration(projectPath),
                ['--port', String(statusServer.port)],
                [],
                createLaunchOptions(false),
                debugConfiguration);

            assert.strictEqual(
                (taskHarness.getExecutedTask()?.execution as vscode.ShellExecution).commandLine,
                `func host start --port ${statusServer.port} --enable-json-output --json-output-file ${defaultWorkerPidArgument}`);
        } finally {
            await close(statusServer.server);
        }
    });

    test('passes universally safe arguments through for an unsupported task shell', async () => {
        const projectPath = path.join('/workspace', 'FunctionsApp', 'FunctionsApp.csproj');
        const targetPath = path.join('/workspace', 'FunctionsApp', 'bin', 'Debug', 'net10.0', 'FunctionsApp.dll');
        const statusServer = await createFuncHostStatusServer(() => funcHostStatus);
        const args = ['--port', String(statusServer.port), '--verbose', '/workspace/cert.pfx'];
        const debugConfiguration = createDebugConfiguration(projectPath, args);

        sinon.stub(DotNetService.prototype, 'getDotNetTargetPath').resolves(targetPath);
        sinon.stub(DotNetService.prototype, 'buildDotNetProject').resolves();
        stubTaskShell('win32', { path: 'C:\\tools\\nu.exe' });

        try {
            await azureFunctionsDebuggerExtension.createDebugSessionConfigurationCallback!(
                createLaunchConfiguration(projectPath),
                debugConfiguration.args as string[],
                [],
                createLaunchOptions(false),
                debugConfiguration);

            assert.strictEqual(
                (taskHarness.getExecutedTask()?.execution as vscode.ShellExecution).commandLine,
                `func host start ${args.join(' ')} --enable-json-output --json-output-file ${defaultWorkerPidArgument}`);
        } finally {
            await close(statusServer.server);
        }
    });

    test('returns the already-started func host without launching CoreCLR in run mode', async () => {
        const projectPath = path.join('/workspace', 'FunctionsApp', 'FunctionsApp.csproj');
        const targetPath = path.join('/workspace', 'FunctionsApp', 'bin', 'Debug', 'net10.0', 'FunctionsApp.dll');
        const certificatePath = path.join('/workspace', 'FunctionsApp', 'aspire-functions-https.pfx');
        const statusServer = await createFuncHostStatusServer(() => funcHostStatus);
        const aspireDebugSession = createAspireDebugSession();
        const startDebugging = sinon.stub(vscode.debug, 'startDebugging').resolves(false);
        sinon.stub(vscode.debug, 'stopDebugging').resolves();
        sinon.stub(DotNetService.prototype, 'getDotNetTargetPath').resolves(targetPath);
        sinon.stub(DotNetService.prototype, 'buildDotNetProject').resolves();

        try {
            const preparedSession = await prepareDebugSession(
                { type: 'aspire', request: 'launch', name: 'Aspire', program: '' },
                createLaunchConfiguration(projectPath),
                ['--port', String(statusServer.port), '--cert', certificatePath, '--password', 'secret-password'],
                createEnvironmentVariables(),
                createLaunchOptions(false, aspireDebugSession),
                azureFunctionsDebuggerExtension);

            assert.ok(preparedSession.alreadyStartedSession);
            assert.strictEqual(preparedSession.alreadyStartedSession.processId, defaultWorkerPid);
            const resourceDebugSession = aspireDebugSession.trackAlreadyStartedResourceSession(
                preparedSession.debugConfiguration,
                preparedSession.alreadyStartedSession);

            assert.strictEqual(resourceDebugSession?.id, 'azure-functions-test-run');
            assert.strictEqual(startDebugging.called, false);
            assert.strictEqual(preparedSession.debugConfiguration.processId, undefined);

            aspireDebugSession.dispose();
            taskHarness.end(0);
            await new Promise<void>(resolve => setImmediate(resolve));
        } finally {
            await close(statusServer.server);
        }
    });

    test('reports func host task exit in run mode', async () => {
        const projectPath = path.join('/workspace', 'FunctionsApp', 'FunctionsApp.csproj');
        const targetPath = path.join('/workspace', 'FunctionsApp', 'bin', 'Debug', 'net10.0', 'FunctionsApp.dll');
        const buildOutputPath = path.dirname(targetPath);
        const statusServer = await createFuncHostStatusServer(() => funcHostStatus);
        const unrelatedExecution = createFuncTaskExecution(buildOutputPath, 'workspace', 'echo func');

        sinon.stub(DotNetService.prototype, 'getDotNetTargetPath').resolves(targetPath);
        sinon.stub(DotNetService.prototype, 'buildDotNetProject').resolves();

        try {
            const resourceDebugSession = await azureFunctionsDebuggerExtension.createDebugSessionConfigurationCallback!(
                createLaunchConfiguration(projectPath),
                ['--port', String(statusServer.port)],
                [],
                createLaunchOptions(false),
                createDebugConfiguration(projectPath));

            assert.ok(resourceDebugSession);
            taskHarness.endExecution(unrelatedExecution, 99);
            taskHarness.end(17);

            assert.strictEqual(await resourceDebugSession.termination, 17);
            sinon.assert.notCalled(taskHarness.getExecution()!.terminate as sinon.SinonStub);
            sinon.assert.notCalled(process.kill as sinon.SinonStub);
            sinon.assert.calledOnceWithExactly(fsRmSync, defaultTempPath, { recursive: true, force: true });
            sinon.assert.notCalled(unrelatedExecution.terminate as sinon.SinonStub);
        } finally {
            await close(statusServer.server);
        }
    });

    test('surfaces exact func task exit before host readiness', async () => {
        const projectPath = path.join('/workspace', 'FunctionsApp', 'FunctionsApp.csproj');
        const targetPath = path.join('/workspace', 'FunctionsApp', 'bin', 'Debug', 'net10.0', 'FunctionsApp.dll');
        funcHostStatus = 'Starting';
        taskHarness.endOnStart(23);

        sinon.stub(DotNetService.prototype, 'getDotNetTargetPath').resolves(targetPath);
        sinon.stub(DotNetService.prototype, 'buildDotNetProject').resolves();

        await assert.rejects(
            azureFunctionsDebuggerExtension.createDebugSessionConfigurationCallback!(
                createLaunchConfiguration(projectPath),
                [],
                [],
                createLaunchOptions(false),
                createDebugConfiguration(projectPath)),
            /Azure Functions task exited with code 23 before startup completed/);
        sinon.assert.calledOnce(taskHarness.getEndListenerDispose());
        sinon.assert.notCalled(taskHarness.getExecution()!.terminate as sinon.SinonStub);
        sinon.assert.notCalled(process.kill as sinon.SinonStub);
    });

    for (const { platform, expectedExitCode } of [
        { platform: 'darwin', expectedExitCode: 0 },
        { platform: 'linux', expectedExitCode: 0 },
        { platform: 'win32', expectedExitCode: 143 },
    ] as const) {
        test(`normalizes func host SIGTERM task exit on ${platform}`, async () => {
            const projectPath = path.join('/workspace', 'FunctionsApp', 'FunctionsApp.csproj');
            const targetPath = path.join('/workspace', 'FunctionsApp', 'bin', 'Debug', 'net10.0', 'FunctionsApp.dll');
            const statusServer = await createFuncHostStatusServer(() => funcHostStatus);

            sinon.stub(process, 'platform').value(platform);
            sinon.stub(DotNetService.prototype, 'getDotNetTargetPath').resolves(targetPath);
            sinon.stub(DotNetService.prototype, 'buildDotNetProject').resolves();

            try {
                const resourceDebugSession = await azureFunctionsDebuggerExtension.createDebugSessionConfigurationCallback!(
                    createLaunchConfiguration(projectPath),
                    ['--port', String(statusServer.port)],
                    [],
                    createLaunchOptions(false),
                    createDebugConfiguration(projectPath));

                assert.ok(resourceDebugSession);
                taskHarness.end(143);

                assert.strictEqual(await resourceDebugSession.termination, expectedExitCode);
            } finally {
                await close(statusServer.server);
            }
        });
    }

    test('waits for loopback host readiness and returns the worker process ID in run mode', async () => {
        const requests: string[] = [];
        const server = http.createServer((request, response) => {
            requests.push(request.url ?? '');
            response.setHeader('content-type', 'application/json');
            response.end(JSON.stringify({ state: 'Running' }));
        });
        const port = await listen(server);
        const projectPath = path.join('/workspace', 'FunctionsApp', 'FunctionsApp.csproj');
        const targetPath = path.join('/workspace', 'FunctionsApp', 'bin', 'Debug', 'net10.0', 'FunctionsApp.dll');
        sinon.stub(DotNetService.prototype, 'getDotNetTargetPath').resolves(targetPath);
        sinon.stub(DotNetService.prototype, 'buildDotNetProject').resolves();

        try {
            const resourceDebugSession = await azureFunctionsDebuggerExtension.createDebugSessionConfigurationCallback!(
                createLaunchConfiguration(projectPath),
                ['--port', String(port)],
                [],
                createLaunchOptions(false),
                createDebugConfiguration(projectPath, ['--port', String(port)]));

            assert.ok(resourceDebugSession);
            assert.strictEqual(resourceDebugSession.processId, defaultWorkerPid);
            assert.deepStrictEqual(requests, ['/admin/host/status']);
        } finally {
            await close(server);
        }
    });

    test('parses supported func host port argument forms and defaults to 7071', async () => {
        const projectPath = path.join('/workspace', 'FunctionsApp', 'FunctionsApp.csproj');
        const targetPath = path.join('/workspace', 'FunctionsApp', 'bin', 'Debug', 'net10.0', 'FunctionsApp.dll');
        sinon.stub(DotNetService.prototype, 'getDotNetTargetPath').resolves(targetPath);
        sinon.stub(DotNetService.prototype, 'buildDotNetProject').resolves();

        for (const form of [
            (port: number) => ['--port', String(port)],
            (port: number) => [`--port=${port}`],
            (port: number) => [`--port:${port}`],
            (port: number) => ['-p', String(port)],
            (port: number) => [`-p=${port}`],
            (port: number) => [`-p:${port}`],
        ]) {
            const statusServer = await createFuncHostStatusServer(() => 'Running');
            const args = form(statusServer.port);
            try {
                const resourceDebugSession = await azureFunctionsDebuggerExtension.createDebugSessionConfigurationCallback!(
                    createLaunchConfiguration(projectPath),
                    args,
                    [],
                    createLaunchOptions(false),
                    createDebugConfiguration(projectPath, args));
                const stop = resourceDebugSession?.stopSession();
                taskHarness.end(0);
                await stop;
                assert.deepStrictEqual(statusServer.requests, ['/admin/host/status']);
            } finally {
                await close(statusServer.server);
            }
        }

        const requestedPorts: number[] = [];
        stubFuncHostStatusRequests(() => 'Running', port => requestedPorts.push(port));
        const resourceDebugSession = await azureFunctionsDebuggerExtension.createDebugSessionConfigurationCallback!(
            createLaunchConfiguration(projectPath),
            [],
            [],
            createLaunchOptions(false),
            createDebugConfiguration(projectPath));
        const stop = resourceDebugSession?.stopSession();
        taskHarness.end(0);
        await stop;
        assert.deepStrictEqual(requestedPorts, [7071]);
    });

    test('configures coreclr attach from the latest worker startup JSON and cleans the debug temp directory', async () => {
        const projectPath = path.join('/workspace', 'FunctionsApp', 'FunctionsApp.csproj');
        const targetPath = path.join('/workspace', 'FunctionsApp', 'bin', 'Debug', 'net10.0', 'FunctionsApp.dll');
        const buildOutputPath = path.dirname(targetPath);
        const debugTempPath = path.join(buildOutputPath, 'aspire-functions-worker-abc123');
        const workerPidPath = path.join(debugTempPath, 'worker-startup.json');
        const workerPidArgument = path.relative(buildOutputPath, workerPidPath).split(path.sep).join('/');
        const getDotNetTargetPath = sinon.stub(DotNetService.prototype, 'getDotNetTargetPath').resolves(targetPath);
        const buildDotNetProject = sinon.stub(DotNetService.prototype, 'buildDotNetProject').resolves();
        fsMkdtempSync.returns(debugTempPath);
        fsReadFileSync.withArgs(workerPidPath, 'utf8').returns([
            'null',
            JSON.stringify({ name: 'unrelated-event', workerProcessId: 1111 }),
            JSON.stringify({ name: 'dotnet-worker-startup', workerProcessId: 4242 }),
            JSON.stringify({ name: 'dotnet-worker-startup', workerProcessId: 4343 }),
            '{"name":"dotnet-worker-startup","workerProcessId":',
            ''
        ].join('\n'));
        const debugConfiguration = createDebugConfiguration(projectPath, ['--verbose']);

        const resourceDebugSession = await azureFunctionsDebuggerExtension.createDebugSessionConfigurationCallback!(
            createLaunchConfiguration(projectPath),
            debugConfiguration.args as string[],
            createEnvironmentVariables(),
            createLaunchOptions(true),
            debugConfiguration);
        assert.ok(getDotNetTargetPath.calledOnceWith(projectPath));
        assert.ok(buildDotNetProject.calledOnceWith(projectPath));
        assert.ok(buildDotNetProject.calledOnceWith(projectPath));
        sinon.assert.calledOnceWithExactly(fsMkdtempSync, path.join(buildOutputPath, 'aspire-functions-worker-'));
        assert.deepStrictEqual(taskHarness.getExecutedTask()?.definition, {
            type: 'func',
            command: 'host start',
            args: ['--verbose', '--dotnet-isolated-debug', '--enable-json-output', '--json-output-file', workerPidArgument]
        });
        assert.strictEqual(debugConfiguration.type, 'coreclr');
        assert.strictEqual(debugConfiguration.request, 'attach');
        assert.strictEqual(debugConfiguration.processId, '4343');
        assert.strictEqual(debugConfiguration.program, undefined);
        assert.strictEqual(debugConfiguration.args, undefined);
        assert.strictEqual(debugConfiguration.cwd, undefined);
        assert.strictEqual(debugConfiguration.console, undefined);
        assert.strictEqual(debugConfiguration.env, undefined);
        assert.strictEqual(resourceDebugSession, undefined);

        cleanupRun('azure-functions-test-run');
        sinon.assert.calledOnceWithExactly(fsRmSync, debugTempPath, { recursive: true, force: true });
        sinon.assert.notCalled(process.kill as sinon.SinonStub);
        sinon.assert.calledOnce(taskHarness.getExecution()!.terminate as sinon.SinonStub);
        taskHarness.end(0);
        await new Promise<void>(resolve => setImmediate(resolve));
    });

    for (const processId of ['worker-1', 0, -1, 1.5, 0x80000000] as const) {
        test(`rejects invalid Azure Functions worker process ID '${processId}'`, async () => {
            const projectPath = path.join('/workspace', 'FunctionsApp', 'FunctionsApp.csproj');
            const targetPath = path.join('/workspace', 'FunctionsApp', 'bin', 'Debug', 'net10.0', 'FunctionsApp.dll');
            const buildOutputPath = path.dirname(targetPath);
            const debugTempPath = path.join(buildOutputPath, 'aspire-functions-worker-invalid');
            const workerPidPath = path.join(debugTempPath, 'worker-startup.json');
            sinon.stub(DotNetService.prototype, 'getDotNetTargetPath').resolves(targetPath);
            sinon.stub(DotNetService.prototype, 'buildDotNetProject').resolves();
            fsMkdtempSync.returns(debugTempPath);
            fsReadFileSync
                .withArgs(workerPidPath, 'utf8')
                .returns(`${JSON.stringify({ name: 'dotnet-worker-startup', workerProcessId: processId })}\n`);

            await assert.rejects(
                azureFunctionsDebuggerExtension.createDebugSessionConfigurationCallback!(
                    createLaunchConfiguration(projectPath),
                    [],
                    [],
                    createLaunchOptions(true),
                    createDebugConfiguration(projectPath)),
                (error: Error) => error.message === azureFunctionsInvalidProcessId(String(processId)));
        });
    }

    test('continues run cleanup and retries when debug temp directory removal fails', async () => {
        const projectPath = path.join('/workspace', 'FunctionsApp', 'FunctionsApp.csproj');
        const targetPath = path.join('/workspace', 'FunctionsApp', 'bin', 'Debug', 'net10.0', 'FunctionsApp.dll');
        const buildOutputPath = path.dirname(targetPath);
        const debugTempPath = path.join(buildOutputPath, 'aspire-functions-worker-retry');
        const workerPidPath = path.join(debugTempPath, 'worker-startup.json');
        sinon.stub(DotNetService.prototype, 'getDotNetTargetPath').resolves(targetPath);
        sinon.stub(DotNetService.prototype, 'buildDotNetProject').resolves();
        fsMkdtempSync.returns(debugTempPath);
        fsReadFileSync
            .withArgs(workerPidPath, 'utf8')
            .returns(`${JSON.stringify({ name: 'dotnet-worker-startup', workerProcessId: 4646 })}\n`);
        let resolveRemovalRetried: (() => void) | undefined;
        const removalRetried = new Promise<void>(resolve => resolveRemovalRetried = resolve);
        fsRmSync.onFirstCall().throws(Object.assign(new Error('directory is busy'), { code: 'EBUSY' }));
        fsRmSync.onSecondCall().callsFake(() => resolveRemovalRetried?.());
        const laterCleanup = sinon.stub();
        const debugConfiguration = createDebugConfiguration(projectPath);

        await azureFunctionsDebuggerExtension.createDebugSessionConfigurationCallback!(
            createLaunchConfiguration(projectPath),
            [],
            [],
            createLaunchOptions(true),
            debugConfiguration);
        registerRunCleanup('azure-functions-test-run', laterCleanup);

        assert.doesNotThrow(() => cleanupRun('azure-functions-test-run'));
        sinon.assert.calledOnce(laterCleanup);
        sinon.assert.calledOnce(fsRmSync);
        taskHarness.end(0);

        await removalRetried;
        sinon.assert.calledTwice(fsRmSync);
    });

    test('starts one temp directory removal retry chain when cleanup races task exit', async () => {
        const projectPath = path.join('/workspace', 'FunctionsApp', 'FunctionsApp.csproj');
        const targetPath = path.join('/workspace', 'FunctionsApp', 'bin', 'Debug', 'net10.0', 'FunctionsApp.dll');
        sinon.stub(DotNetService.prototype, 'getDotNetTargetPath').resolves(targetPath);
        sinon.stub(DotNetService.prototype, 'buildDotNetProject').resolves();
        fsRmSync.throws(Object.assign(new Error('directory is busy'), { code: 'EBUSY' }));

        await azureFunctionsDebuggerExtension.createDebugSessionConfigurationCallback!(
            createLaunchConfiguration(projectPath),
            [],
            [],
            createLaunchOptions(true),
            createDebugConfiguration(projectPath));

        const clock = sinon.useFakeTimers({ shouldClearNativeTimers: true });
        cleanupRun('azure-functions-test-run');
        taskHarness.end(0);

        sinon.assert.calledOnce(fsRmSync);
        await clock.tickAsync(100);
        sinon.assert.calledTwice(fsRmSync);
    });

    test('bounds debug temp directory retries and makes a final post-shutdown attempt', async () => {
        const projectPath = path.join('/workspace', 'FunctionsApp', 'FunctionsApp.csproj');
        const targetPath = path.join('/workspace', 'FunctionsApp', 'bin', 'Debug', 'net10.0', 'FunctionsApp.dll');
        const buildOutputPath = path.dirname(targetPath);
        const debugTempPath = path.join(buildOutputPath, 'aspire-functions-worker-busy');
        const workerPidPath = path.join(debugTempPath, 'worker-startup.json');
        sinon.stub(DotNetService.prototype, 'getDotNetTargetPath').resolves(targetPath);
        sinon.stub(DotNetService.prototype, 'buildDotNetProject').resolves();
        fsMkdtempSync.returns(debugTempPath);
        fsReadFileSync
            .withArgs(workerPidPath, 'utf8')
            .returns(`${JSON.stringify({ name: 'dotnet-worker-startup', workerProcessId: 4646 })}\n`);
        fsRmSync.throws(Object.assign(new Error('directory is busy'), { code: 'EBUSY' }));
        const debugConfiguration = createDebugConfiguration(projectPath);

        await azureFunctionsDebuggerExtension.createDebugSessionConfigurationCallback!(
            createLaunchConfiguration(projectPath),
            [],
            [],
            createLaunchOptions(true),
            debugConfiguration);

        const clock = sinon.useFakeTimers({ shouldClearNativeTimers: true });
        cleanupRun('azure-functions-test-run');
        sinon.assert.calledOnce(fsRmSync);

        await clock.tickAsync(30_000);
        assert.strictEqual(fsRmSync.callCount, 301);
    });

    test('makes a final debug temp directory cleanup attempt after the task exits', async () => {
        const projectPath = path.join('/workspace', 'FunctionsApp', 'FunctionsApp.csproj');
        const targetPath = path.join('/workspace', 'FunctionsApp', 'bin', 'Debug', 'net10.0', 'FunctionsApp.dll');
        let directoryLocked = true;
        sinon.stub(DotNetService.prototype, 'getDotNetTargetPath').resolves(targetPath);
        sinon.stub(DotNetService.prototype, 'buildDotNetProject').resolves();
        fsRmSync.callsFake(() => {
            if (directoryLocked) {
                throw Object.assign(new Error('directory is busy'), { code: 'EBUSY' });
            }
        });

        await azureFunctionsDebuggerExtension.createDebugSessionConfigurationCallback!(
            createLaunchConfiguration(projectPath),
            [],
            [],
            createLaunchOptions(true),
            createDebugConfiguration(projectPath));

        const clock = sinon.useFakeTimers({ shouldClearNativeTimers: true });
        cleanupRun('azure-functions-test-run');
        await clock.tickAsync(29_900);
        assert.strictEqual(fsRmSync.callCount, 300);

        directoryLocked = false;
        taskHarness.end(0);
        await clock.tickAsync(0);

        assert.strictEqual(fsRmSync.callCount, 301);
    });

    test('bounds startup when VS Code task execution does not resolve', async () => {
        const projectPath = path.join('/workspace', 'FunctionsApp', 'FunctionsApp.csproj');
        const targetPath = path.join('/workspace', 'FunctionsApp', 'bin', 'Debug', 'net10.0', 'FunctionsApp.dll');
        sinon.stub(DotNetService.prototype, 'getDotNetTargetPath').resolves(targetPath);
        sinon.stub(DotNetService.prototype, 'buildDotNetProject').resolves();
        sinon.stub(vscode.workspace, 'getConfiguration').withArgs('azureFunctions').returns({
            get: sinon.stub().withArgs('pickProcessTimeout').returns(0.01)
        } as unknown as vscode.WorkspaceConfiguration);
        (vscode.tasks.executeTask as sinon.SinonStub).resetBehavior();
        (vscode.tasks.executeTask as sinon.SinonStub).returns(new Promise<vscode.TaskExecution>(() => { }));
        const clock = sinon.useFakeTimers({ shouldClearNativeTimers: true });

        const launch = azureFunctionsDebuggerExtension.createDebugSessionConfigurationCallback!(
            createLaunchConfiguration(projectPath),
            [],
            [],
            createLaunchOptions(true),
            createDebugConfiguration(projectPath));
        await clock.tickAsync(10);

        await assert.rejects(
            launch,
            /Timed out after 0.01 seconds waiting for the Azure Functions worker process to start/);
    });

    test('settles run-mode stop when VS Code task termination throws', async () => {
        const projectPath = path.join('/workspace', 'FunctionsApp', 'FunctionsApp.csproj');
        const targetPath = path.join('/workspace', 'FunctionsApp', 'bin', 'Debug', 'net10.0', 'FunctionsApp.dll');
        const statusServer = await createFuncHostStatusServer(() => funcHostStatus);
        sinon.stub(DotNetService.prototype, 'getDotNetTargetPath').resolves(targetPath);
        sinon.stub(DotNetService.prototype, 'buildDotNetProject').resolves();

        try {
            const resourceDebugSession = await azureFunctionsDebuggerExtension.createDebugSessionConfigurationCallback!(
                createLaunchConfiguration(projectPath),
                ['--port', String(statusServer.port)],
                [],
                createLaunchOptions(false),
                createDebugConfiguration(projectPath));
            assert.ok(resourceDebugSession);
            (taskHarness.getExecution()!.terminate as sinon.SinonStub).throws(new Error('task termination failed'));

            await resourceDebugSession.stopSession();

            assert.strictEqual(await resourceDebugSession.termination, -1);
        } finally {
            await close(statusServer.server);
        }
    });

    test('does not duplicate existing Core Tools debug flags', async () => {
        const projectPath = path.join('/workspace', 'FunctionsApp', 'FunctionsApp.csproj');
        const targetPath = path.join('/workspace', 'FunctionsApp', 'bin', 'Debug', 'net10.0', 'FunctionsApp.dll');
        const buildOutputPath = path.dirname(targetPath);
        const existingWorkerPidArgument = 'existing-worker.json';
        const existingWorkerPidPath = path.resolve(buildOutputPath, existingWorkerPidArgument);
        const staleOutput = `${JSON.stringify({ name: 'dotnet-worker-startup', workerProcessId: 4545 })}\n`;
        const freshOutput = [
            JSON.stringify({ name: 'dotnet-worker-startup', workerProcessId: 4646 }),
            JSON.stringify({ name: 'dotnet-worker-startup', workerProcessId: 4747 }),
            ''
        ].join('\n');
        const args = ['--dotnet-isolated-debug', '--enable-json-output', '--json-output-file', existingWorkerPidArgument];
        sinon.stub(DotNetService.prototype, 'getDotNetTargetPath').resolves(targetPath);
        sinon.stub(DotNetService.prototype, 'buildDotNetProject').resolves();
        fsReadFileSync.withArgs(existingWorkerPidPath, 'utf8')
            .onFirstCall().returns(staleOutput)
            .onSecondCall().returns(staleOutput + freshOutput);
        fsReadFileSync.withArgs(existingWorkerPidArgument, 'utf8').returns(staleOutput + freshOutput);
        const debugConfiguration = createDebugConfiguration(projectPath, args);

        await azureFunctionsDebuggerExtension.createDebugSessionConfigurationCallback!(
            createLaunchConfiguration(projectPath),
            args,
            [],
            createLaunchOptions(true),
            debugConfiguration);

        assert.deepStrictEqual(taskHarness.getExecutedTask()?.definition, {
            type: 'func',
            command: 'host start',
            args
        });
        assert.strictEqual(debugConfiguration.processId, '4747');
        sinon.assert.alwaysCalledWithExactly(fsReadFileSync, existingWorkerPidPath, 'utf8');
        sinon.assert.notCalled(fsMkdtempSync);

        cleanupRun('azure-functions-test-run');
        taskHarness.end(0);
        await new Promise<void>(resolve => setImmediate(resolve));
    });

    test('enables required Core Tools flags when explicitly disabled', async () => {
        const projectPath = path.join('/workspace', 'FunctionsApp', 'FunctionsApp.csproj');
        const targetPath = path.join('/workspace', 'FunctionsApp', 'bin', 'Debug', 'net10.0', 'FunctionsApp.dll');
        const args = ['--dotnet-isolated-debug=false', '--enable-json-output', 'false'];
        sinon.stub(DotNetService.prototype, 'getDotNetTargetPath').resolves(targetPath);
        sinon.stub(DotNetService.prototype, 'buildDotNetProject').resolves();

        await azureFunctionsDebuggerExtension.createDebugSessionConfigurationCallback!(
            createLaunchConfiguration(projectPath),
            args,
            [],
            createLaunchOptions(true),
            createDebugConfiguration(projectPath, args));

        assert.deepStrictEqual(taskHarness.getExecutedTask()?.definition.args, [
            '--dotnet-isolated-debug',
            '--enable-json-output',
            '--json-output-file',
            defaultWorkerPidArgument
        ]);

        cleanupRun('azure-functions-test-run');
        taskHarness.end(0);
        await new Promise<void>(resolve => setImmediate(resolve));
    });

    test('stops readiness and worker polling after the exact task exits during startup', async () => {
        const projectPath = path.join('/workspace', 'FunctionsApp', 'FunctionsApp.csproj');
        const targetPath = path.join('/workspace', 'FunctionsApp', 'bin', 'Debug', 'net10.0', 'FunctionsApp.dll');
        const requestedPorts: number[] = [];
        taskHarness.endOnStart(29);
        fsReadFileSync.throws(Object.assign(new Error('worker metadata does not exist'), { code: 'ENOENT' }));
        stubFuncHostStatusRequests(() => 'Starting', port => requestedPorts.push(port));
        sinon.stub(DotNetService.prototype, 'getDotNetTargetPath').resolves(targetPath);
        sinon.stub(DotNetService.prototype, 'buildDotNetProject').resolves();
        sinon.stub(vscode.workspace, 'getConfiguration').withArgs('azureFunctions').returns({
            get: sinon.stub().withArgs('pickProcessTimeout').returns(0.3)
        } as unknown as vscode.WorkspaceConfiguration);

        await assert.rejects(
            azureFunctionsDebuggerExtension.createDebugSessionConfigurationCallback!(
                createLaunchConfiguration(projectPath),
                ['--port', '7137'],
                [],
                createLaunchOptions(false),
                createDebugConfiguration(projectPath)),
            /Azure Functions task exited with code 29 before startup completed/);

        const workerReadCount = fsReadFileSync.callCount;
        const readinessRequestCount = requestedPorts.length;
        await new Promise(resolve => setTimeout(resolve, 150));

        assert.strictEqual(fsReadFileSync.callCount, workerReadCount);
        assert.strictEqual(requestedPorts.length, readinessRequestCount);
    });

    test('aborts readiness and worker polling when startup cleanup is requested', async () => {
        const projectPath = path.join('/workspace', 'FunctionsApp', 'FunctionsApp.csproj');
        const targetPath = path.join('/workspace', 'FunctionsApp', 'bin', 'Debug', 'net10.0', 'FunctionsApp.dll');
        let resolveWorkerPollingStarted: (() => void) | undefined;
        const workerPollingStarted = new Promise<void>(resolve => resolveWorkerPollingStarted = resolve);
        fsReadFileSync.callsFake(() => {
            resolveWorkerPollingStarted?.();
            throw Object.assign(new Error('worker metadata does not exist'), { code: 'ENOENT' });
        });
        stubFuncHostStatusRequests(() => 'Starting', () => { });
        sinon.stub(DotNetService.prototype, 'getDotNetTargetPath').resolves(targetPath);
        sinon.stub(DotNetService.prototype, 'buildDotNetProject').resolves();
        sinon.stub(vscode.workspace, 'getConfiguration').withArgs('azureFunctions').returns({
            get: sinon.stub().withArgs('pickProcessTimeout').returns(0.05)
        } as unknown as vscode.WorkspaceConfiguration);

        const launch = azureFunctionsDebuggerExtension.createDebugSessionConfigurationCallback!(
            createLaunchConfiguration(projectPath),
            ['--port', '7137'],
            [],
            createLaunchOptions(false),
            createDebugConfiguration(projectPath));
        await workerPollingStarted;

        cleanupRun('azure-functions-test-run');
        const outcome = await Promise.race([
            launch.then(() => 'resolved', () => 'rejected'),
            new Promise<'pending'>(resolve => setTimeout(() => resolve('pending'), 25))
        ]);
        if (outcome === 'pending') {
            await assert.rejects(launch);
        }

        assert.strictEqual(outcome, 'rejected');
    });

    test('surfaces a bounded host readiness timeout from Azure Functions configuration', async () => {
        const projectPath = path.join('/workspace', 'FunctionsApp', 'FunctionsApp.csproj');
        const targetPath = path.join('/workspace', 'FunctionsApp', 'bin', 'Debug', 'net10.0', 'FunctionsApp.dll');
        const statusServer = await createFuncHostStatusServer(() => funcHostStatus);
        const debugConfiguration = createDebugConfiguration(projectPath, ['--port', String(statusServer.port)]);
        funcHostStatus = 'Starting';

        sinon.stub(DotNetService.prototype, 'getDotNetTargetPath').resolves(targetPath);
        sinon.stub(DotNetService.prototype, 'buildDotNetProject').resolves();
        sinon.stub(vscode.workspace, 'getConfiguration').withArgs('azureFunctions').returns({
            get: sinon.stub().withArgs('pickProcessTimeout').returns(0.01)
        } as unknown as vscode.WorkspaceConfiguration);

        try {
            await assert.rejects(
                azureFunctionsDebuggerExtension.createDebugSessionConfigurationCallback!(
                    createLaunchConfiguration(projectPath),
                    debugConfiguration.args as string[],
                    [],
                    createLaunchOptions(false),
                    debugConfiguration),
                /Timed out after 0.01 seconds waiting for the Azure Functions host to start/);
        } finally {
            await close(statusServer.server);
        }
    });
});

suite('Azure Functions launch capabilities', () => {
    teardown(() => sinon.restore());

    test('advertises SDK-style project files for external builds without changing legacy file types', () => {
        assert.deepStrictEqual(externalBuildAzureFunctionsDebuggerExtension.getSupportedFileTypes(), ['.csproj', '.fsproj', '.vbproj']);
        assert.deepStrictEqual(azureFunctionsDebuggerExtension.getSupportedFileTypes(), ['.cs', '.csproj']);
        for (const extension of ['csproj', 'fsproj', 'vbproj']) {
            const projectPath = path.join('/workspace', 'Functions', `Functions.${extension}`);
            assert.strictEqual(
                externalBuildAzureFunctionsDebuggerExtension.getProjectFile(createExternalBuildLaunchConfiguration(projectPath)),
                projectPath);
        }
    });

    for (const [hasCsharp, hasFunctions] of [[false, false], [true, false], [false, true], [true, true]]) {
        test(`requires both debugger prerequisites (C#=${hasCsharp}, Functions=${hasFunctions})`, () => {
            const installed = new Set([
                ...(hasCsharp ? ['ms-dotnettools.csharp'] : []),
                ...(hasFunctions ? ['ms-azuretools.vscode-azurefunctions'] : []),
            ]);
            sinon.stub(vscode.extensions, 'getExtension').callsFake(extensionId =>
                installed.has(extensionId) ? { id: extensionId } as vscode.Extension<unknown> : undefined);
            const types = new Set(['azure-functions', 'azure-functions-with-external-build.v1']);
            const expected = hasCsharp && hasFunctions ? [...types] : [];

            assert.deepStrictEqual(getSupportedCapabilities().filter(type => types.has(type)), expected);
            assert.deepStrictEqual(getResourceDebuggerExtensions().filter(extension => types.has(extension.resourceType)).map(extension => extension.resourceType), expected);
            assert.strictEqual(getSupportedCapabilities().includes('project-with-external-build.v1'), hasCsharp);
            assert.ok(getSupportedCapabilities().includes('azure-functions-node'));
            assert.ok(getResourceDebuggerExtensions().some(extension => extension.resourceType === 'azure-functions-node'));
        });
    }
});

function createLaunchConfiguration(projectPath: string): AzureFunctionsLaunchConfiguration {
    return {
        type: 'azure-functions',
        mode: 'NoDebug',
        project_path: projectPath,
    };
}

async function createNativeArgvFixture(shim: 'native' | 'cmd' | 'ps1' | 'ps1-local'): Promise<{
    command: string;
    cwd: string;
    env: NodeJS.ProcessEnv;
    dispose: () => Promise<void>;
}> {
    const node = spawnSync('node', ['--print', 'process.execPath'], { encoding: 'utf8' });
    assert.strictEqual(node.status, 0, String(node.error ?? node.stderr));
    const nodePath = node.stdout.trim();
    const directory = await fs.promises.mkdtemp(path.join(os.tmpdir(), 'aspire-functions argv-'));
    const preload = path.join(directory, 'argv.cjs');
    // Node resolves its first script argument ("host") to an absolute path before preloading.
    // Normalize only that known command token; retain the complete following native argv.
    await fs.promises.writeFile(preload, `
const args = process.argv.slice(${shim.startsWith('ps1') ? 2 : 1});
args[0] = require('path').basename(args[0]);
console.log(JSON.stringify(args));
process.exit(Number(process.env.ASPIRE_FUNCTIONS_ARGV_EXIT_CODE ?? 0));
`);
    const command = shim === 'native' ? nodePath : path.join(directory, shim === 'cmd' ? 'func.cmd' : 'func.ps1');
    if (shim === 'cmd') {
        await fs.promises.writeFile(command, `@echo off\r\n"${nodePath}" %*\r\n`);
    } else if (shim.startsWith('ps1')) {
        if (shim === 'ps1-local') {
            if (process.platform === 'win32') {
                await fs.promises.copyFile(nodePath, path.join(directory, 'node.exe'));
            } else {
                // Homebrew Node loads libnode relative to its original executable.
                await fs.promises.symlink(nodePath, path.join(directory, 'node'));
            }
        }
        const target = path.join(directory, 'node_modules', 'azure-functions-core-tools', 'lib', 'main.js');
        await fs.promises.mkdir(path.dirname(target), { recursive: true });
        await fs.promises.writeFile(target, '');
        // The npm cmd-shim template forwards $args to native Node. Keep this real
        // ExternalScript boundary: a PowerShell function cannot reproduce its argv loss.
        // https://github.com/npm/cmd-shim/blob/main/lib/index.js
        await fs.promises.writeFile(command, `#!/usr/bin/env pwsh
$basedir=Split-Path $MyInvocation.MyCommand.Definition -Parent

$exe=""
if ($PSVersionTable.PSVersion -lt "6.0" -or $IsWindows) {
  # npm's Windows/Linux Node coexistence check.
  $exe=".exe"
}
$ret=0
if (Test-Path "$basedir/node$exe") {
  # Support pipeline input
  if ($MyInvocation.ExpectingInput) {
    $input | & "$basedir/node$exe" "$basedir/node_modules/azure-functions-core-tools/lib/main.js" $args
  } else {
    & "$basedir/node$exe" "$basedir/node_modules/azure-functions-core-tools/lib/main.js" $args
  }
  $ret=$LASTEXITCODE
} else {
  # Support pipeline input
  if ($MyInvocation.ExpectingInput) {
    $input | & "node$exe" "$basedir/node_modules/azure-functions-core-tools/lib/main.js" $args
  } else {
    & "node$exe" "$basedir/node_modules/azure-functions-core-tools/lib/main.js" $args
  }
  $ret=$LASTEXITCODE
}
exit $ret
`);
    }

    return {
        command,
        cwd: directory,
        env: { NODE_OPTIONS: `--require="${preload.replaceAll('\\', '/')}"` },
        dispose: () => fs.promises.rm(directory, { recursive: true, force: true }),
    };
}

function createExternalBuildLaunchConfiguration(projectPath: string): AzureFunctionsExternalBuildLaunchConfiguration {
    return {
        type: 'azure-functions-with-external-build.v1',
        mode: 'NoDebug',
        project_path: projectPath,
        build_working_directory: path.dirname(projectPath),
        suppress_build: true,
    };
}

function createDebugConfiguration(projectPath: string, args: string[] = []): AspireResourceExtendedDebugConfiguration {
    return {
        type: 'coreclr',
        request: 'launch',
        name: 'Run Azure Functions',
        program: projectPath,
        args,
        cwd: path.dirname(projectPath),
        env: {},
        justMyCode: false,
        stopAtEntry: false,
        noDebug: true,
        runId: 'azure-functions-test-run',
        debugSessionId: 'azure-functions-test-debug-session',
        console: 'internalConsole',
        isApphost: false
    };
}

function createLaunchOptions(debug: boolean, debugSession: AspireDebugSession = {} as AspireDebugSession): LaunchOptions {
    return {
        debug,
        runId: 'azure-functions-test-run',
        debugSessionId: 'azure-functions-test-debug-session',
        isApphost: false,
        debugSession
    };
}

function createEnvironmentVariables(): EnvVar[] {
    return [
        { name: 'AzureWebJobsStorage', value: 'UseDevelopmentStorage=true' },
        { name: 'ASPIRE_HTTPS_PORTS', value: '7042' },
    ];
}

function createFuncTaskExecution(buildOutputPath: string, source = 'func', commandLine = 'func host start'): vscode.TaskExecution {
    const task = new vscode.Task(
        { type: 'func', command: 'host start' },
        vscode.TaskScope.Workspace,
        'func: host start',
        source,
        new vscode.ShellExecution(commandLine, { cwd: buildOutputPath }));
    return {
        task,
        terminate: sinon.stub(),
    } as unknown as vscode.TaskExecution;
}

function stubRegisteredFuncTaskExecution(processId = 4242): {
    getExecutedTask(): vscode.Task | undefined;
    getExecution(): vscode.TaskExecution | undefined;
    getEndListenerDispose(): sinon.SinonStub;
    endExecution(execution: vscode.TaskExecution, exitCode: number | undefined): void;
    endOnStart(exitCode: number | undefined): void;
    end(exitCode: number | undefined): void;
} {
    let startTaskProcess: ((event: vscode.TaskProcessStartEvent) => unknown) | undefined;
    let endTaskProcess: ((event: vscode.TaskProcessEndEvent) => unknown) | undefined;
    let exitCodeOnStart: number | undefined;
    let executedTask: vscode.Task | undefined;
    let execution: vscode.TaskExecution | undefined;
    const endListenerDispose = sinon.stub();

    sinon.stub(vscode.tasks, 'onDidStartTaskProcess').callsFake(listener => {
        startTaskProcess = listener;
        return new vscode.Disposable(() => { });
    });
    sinon.stub(vscode.tasks, 'onDidEndTaskProcess').callsFake(listener => {
        endTaskProcess = listener;
        return new vscode.Disposable(endListenerDispose);
    });
    sinon.stub(vscode.tasks, 'executeTask').callsFake(async task => {
        executedTask = task;
        execution = {
            task,
            terminate: sinon.stub(),
        } as unknown as vscode.TaskExecution;
        const currentExecution = execution;

        // VS Code may report the process before executeTask's promise continuation runs.
        // Keep that ordering here so the production code cannot rely on the returned
        // TaskExecution being assigned before its process event.
        queueMicrotask(() => {
            startTaskProcess?.({ execution: currentExecution, processId });
            if (exitCodeOnStart !== undefined) {
                endTaskProcess?.({ execution: currentExecution, exitCode: exitCodeOnStart });
            }
        });
        return currentExecution;
    });

    return {
        getExecutedTask: () => executedTask,
        getExecution: () => execution,
        getEndListenerDispose: () => endListenerDispose,
        endExecution: (taskExecution, exitCode) => endTaskProcess?.({ execution: taskExecution, exitCode }),
        endOnStart: exitCode => {
            exitCodeOnStart = exitCode;
        },
        end: exitCode => {
            if (!execution) {
                throw new Error('No func task execution was recorded');
            }

            endTaskProcess?.({ execution, exitCode });
        },
    };
}

function stubTaskShell(platform: NodeJS.Platform, profile: { path: string; args?: string[] }): void {
    sinon.stub(process, 'platform').value(platform);
    const settingsPlatform = platform === 'win32' ? 'windows' : platform === 'darwin' ? 'osx' : 'linux';
    const getConfiguration = sinon.stub(vscode.workspace, 'getConfiguration');
    getConfiguration.withArgs('terminal.integrated').returns({
        get: <T>(section: string): T | undefined =>
            section === `automationProfile.${settingsPlatform}` ? profile as T : undefined,
    } as unknown as vscode.WorkspaceConfiguration);
    getConfiguration.withArgs('azureFunctions').returns({
        get: () => undefined,
    } as unknown as vscode.WorkspaceConfiguration);
}

function installAzureFunctionsExtensionStub(): { activate: sinon.SinonStub; getApi: sinon.SinonStub } {
    const activate = sinon.stub().resolves(undefined);
    const getApi = sinon.stub().throws(new Error('The broken startFuncProcess API must not be used'));
    sinon.stub(vscode.extensions, 'getExtension').callsFake((extensionId: string) => {
        return extensionId === 'ms-azuretools.vscode-azurefunctions'
            ? {
                id: extensionId,
                isActive: false,
                exports: { getApi },
                activate
            } as unknown as vscode.Extension<unknown>
            : undefined;
    });

    return { activate, getApi };
}

function stubFuncHostStatusRequests(getStatus: () => string, onRequest: (port: number) => void): void {
    const stubRequest = (protocol: typeof http | typeof https): void => {
        sinon.stub(protocol, 'request').callsFake(((options: http.RequestOptions, callback: (response: http.IncomingMessage) => void) => {
            const request = new EventEmitter() as http.ClientRequest;
            request.setTimeout = sinon.stub().returns(request);
            request.destroy = sinon.stub();
            request.end = () => {
                onRequest(Number(options.port));
                const response = new EventEmitter() as http.IncomingMessage;
                response.statusCode = 200;
                response.setEncoding = sinon.stub().returns(response);
                response.resume = sinon.stub().returns(response);
                queueMicrotask(() => {
                    callback(response);
                    response.emit('data', JSON.stringify({ state: getStatus() }));
                    response.emit('end');
                });
                return request;
            };
            return request;
        }) as typeof http.request);
    };

    stubRequest(http);
    stubRequest(https);
}

async function listen(server: http.Server): Promise<number> {
    await new Promise<void>((resolve, reject) => {
        server.once('error', reject);
        server.listen(0, '127.0.0.1', () => {
            server.off('error', reject);
            resolve();
        });
    });

    const address = server.address();
    if (!address || typeof address === 'string') {
        throw new Error('Expected the loopback status server to have a TCP address');
    }

    return address.port;
}

async function createFuncHostStatusServer(getStatus: () => string): Promise<{
    port: number;
    requests: string[];
    server: http.Server;
}> {
    const requests: string[] = [];
    const server = http.createServer((request, response) => {
        requests.push(request.url ?? '');
        response.setHeader('content-type', 'application/json');
        response.end(JSON.stringify({ state: getStatus() }));
    });

    return {
        port: await listen(server),
        requests,
        server
    };
}

async function close(server: http.Server): Promise<void> {
    await new Promise<void>((resolve, reject) => {
        server.close(error => error ? reject(error) : resolve());
    });
}

function createAspireDebugSession(): AspireDebugSession {
    const parentDebugSession = {
        id: 'azure-functions-test-debug-session',
        type: 'aspire',
        name: 'Aspire',
        workspaceFolder: undefined,
        configuration: {
            type: 'aspire',
            request: 'launch',
            name: 'Aspire',
            program: '/workspace/AppHost/AppHost.csproj',
        },
        customRequest: sinon.stub(),
        getDebugProtocolBreakpoint: sinon.stub(),
    } as vscode.DebugSession;
    const terminalProvider = {
        isDebugConfigEnvironmentLoggingEnabled: () => false,
    };

    return new AspireDebugSession(parentDebugSession, {} as any, { sendNotification: sinon.stub() } as any, terminalProvider as any, () => { });
}
