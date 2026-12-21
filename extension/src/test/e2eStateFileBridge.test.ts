import * as assert from 'assert';
import { X509Certificate } from 'crypto';
import { EventEmitter } from 'events';
import * as fs from 'fs';
import * as http from 'http';
import https = require('https');
import * as os from 'os';
import * as path from 'path';
import * as sinon from 'sinon';
import * as vm from 'vm';
import * as vscode from 'vscode';
import WebSocket from 'ws';

import { AspireExtensionContext } from '../AspireExtensionContext';
import { registerTreeViewCommands } from '../activation/registerTreeViewCommands';
import { csharpExtensionId, getCsharpBlazorWasmDebuggingSupport, minimumCsharpBlazorWasmDebuggingVersion, useCsharpExtensionVersionProviderForTests } from '../capabilities';
import { AppHostDataRepository, ViewMode } from '../data/AppHostDataRepository';
import type { BrowserLaunchConfiguration } from '../dcp/types';
import type { ResourceDebugger } from '../debugger/resourceDebugContracts';
import { csharpExtensionMissingForBlazorDebugging } from '../loc/strings';
import { AppHostLaunchService } from '../services/AppHostLaunchService';
import { AspireDebugSession } from '../debugger/AspireDebugSession';
import { cloneAppHostState } from '../extensionState';
import { captureDebugAdapterOutput, executeE2eControlCommand, isBrowserDebugSessionType, withResourceTraffic } from '../testing/e2eStateFileBridge';
import { DashboardLoginTokenStreamRedactor } from '../testing/dashboardLoginTokenRedaction';
import { pipelineInteractionCapability } from '../types/configInfo';
import { AspireExtensionE2EControlCommand } from '../types/extensionApi';
import { AspireTerminalProvider } from '../utils/AspireTerminalProvider';
import * as cliPathModule from '../utils/cliPath';
import * as configInfoProvider from '../utils/configInfoProvider';
import { workspaceFolderCliPathTarget } from '../utils/cliPathVariables';
import { extensionLogOutputChannel } from '../utils/logging';
import { createSelfSignedCertAsync } from '../utils/security';
import * as workspaceModule from '../utils/workspace';
import { AspireAppHostTreeProvider } from '../views/AspireAppHostTreeProvider';
import { EndpointUrlItem, ResourceItem } from '../views/treeItems/resourceItems';

import { withScopedFakeTimers } from './helpers/scopedFakeTimers';
import { createMockExtension, createWorkspaceFolder, removeDirectorySafely } from './testHelpers';

function createLaunchService(): AppHostLaunchService {
    return new AppHostLaunchService({
        getCapabilityStatus: async () => 'supported',
    });
}

function createResourceDebugger(): ResourceDebugger {
    return {
        canAttachToResource: () => false,
        debug: async () => ({ outcome: 'unsupportedResource' }),
    };
}

suite('E2E state file bridge', () => {
    let sandbox: sinon.SinonSandbox;
    let runRoot: string;

    setup(() => {
        sandbox = sinon.createSandbox();
        runRoot = fs.mkdtempSync(path.join(os.tmpdir(), 'aspire-e2e-bridge-'));
        sandbox.stub(process, 'env').value({ ...process.env, ASPIRE_EXTENSION_E2E_RUN_ROOT: runRoot });
    });

    teardown(() => {
        sandbox.restore();
        removeDirectorySafely(runRoot);
    });

    for (const debugType of ['coreclr', 'go'] as const) {
        test(`waits for ${debugType} breakpoint removal and target progress before detaching`, () => withScopedFakeTimers(async clock => {
            const sourcePath = path.join(runRoot, 'source.txt');
            const appHostPath = path.join(runRoot, 'AppHost.csproj');
            fs.writeFileSync(sourcePath, 'breakpoint source');
            process.env.ASPIRE_EXTENSION_E2E_WORKSPACE_ROOT = runRoot;
            sandbox.stub(vscode.workspace, 'workspaceFolders').value([createWorkspaceFolder('probe', runRoot)]);
            let startListener: ((session: vscode.DebugSession) => unknown) | undefined;
            let terminateListener: ((session: vscode.DebugSession) => unknown) | undefined;
            let trackerFactory: vscode.DebugAdapterTrackerFactory | undefined;
            let adapterTracker: vscode.DebugAdapterTracker | undefined;
            let removalAcknowledged = false;
            sandbox.stub(vscode.debug, 'onDidStartDebugSession').callsFake(listener => {
                startListener = listener;
                return { dispose() { } };
            });
            sandbox.stub(vscode.debug, 'onDidTerminateDebugSession').callsFake(listener => {
                terminateListener = listener;
                return { dispose() { } };
            });
            sandbox.stub(vscode.debug, 'registerDebugAdapterTrackerFactory').callsFake((_type, factory) => {
                trackerFactory = factory;
                return { dispose() { } };
            });
            const removeBreakpoints = sandbox.stub(vscode.debug, 'removeBreakpoints').callsFake(() => {
                adapterTracker?.onWillReceiveMessage?.({
                    type: 'request', command: 'setBreakpoints', seq: 2,
                    arguments: { source: { path: sourcePath }, breakpoints: [] },
                });
                setTimeout(() => {
                    removalAcknowledged = true;
                    adapterTracker?.onDidSendMessage?.({
                        type: 'response', command: 'setBreakpoints', request_seq: 2, success: true, body: { breakpoints: [] },
                    });
                }, 10);
            });
            sandbox.stub(vscode.debug, 'addBreakpoints');
            const executeCommand = sandbox.stub(vscode.commands, 'executeCommand').resolves(undefined);
            const session = createDebugSession('attach-proof', debugType, 'Attached worker', { request: 'attach' });
            let continueAccepted = false;
            let targetResponded = false;
            let detached = false;
            const customRequest = sandbox.stub().callsFake(async (request: string) => {
                if (request === 'continue') {
                    assert.strictEqual(removalAcknowledged, true, 'Continue must wait for the matching adapter acknowledgement.');
                    continueAccepted = true;
                    return { allThreadsContinued: true };
                }
                assert.strictEqual(request, 'stackTrace');
                return { stackFrames: [{ source: { path: sourcePath }, line: 1 }] };
            });
            session.customRequest = customRequest;
            const stopDebugging = sandbox.stub(vscode.debug, 'stopDebugging').callsFake(async stopped => {
                assert.strictEqual(stopped, session);
                assert.strictEqual(removeBreakpoints.called, true);
                assert.strictEqual(targetResponded, true, 'An accepted continue request is not proof of target progress.');
                assert.deepStrictEqual(
                    executeCommand.getCalls().map(call => call.args),
                    [['workbench.view.extension.aspire-panel']],
                    'The Aspire view must be shown before detaching.');
                detached = true;
                terminateListener?.(session);
            });
            sandbox.stub(Response.prototype, 'text').resolves('ok');
            sandbox.stub(globalThis, 'fetch').callsFake(async () => {
                if (continueAccepted && !detached) {
                    targetResponded = true;
                }
                return new Response('ok');
            });
            const resource = new ResourceItem({
                name: 'worker',
                displayName: 'worker',
                resourceType: debugType === 'coreclr' ? 'Project' : 'Executable',
                state: 'Running',
                stateStyle: null,
                healthStatus: null,
                healthReports: null,
                exitCode: null,
                dashboardUrl: null,
                urls: null,
                commands: null,
                properties: null,
            }, 42, false);
            const provider = {
                findEndpointElement: () => new EndpointUrlItem('http://localhost:12345', 'HTTP'),
                findResourceElement: () => resource,
            } as unknown as AspireAppHostTreeProvider;
            const tools = new Map([['aspire_resource_debug', {
                registered: true,
                tool: {
                    invoke: async () => {
                        const tracker = trackerFactory?.createDebugAdapterTracker(session);
                        assert.ok(tracker && !('then' in tracker));
                        adapterTracker = tracker;
                        startListener?.(session);
                        tracker.onWillReceiveMessage?.({ type: 'request', command: 'attach', arguments: {} });
                        tracker.onDidSendMessage?.({ type: 'response', command: 'setBreakpoints', success: true, body: { breakpoints: [{ verified: true }] } });
                        tracker.onDidSendMessage?.({ type: 'event', event: 'stopped', body: { reason: 'breakpoint', threadId: 7 } });
                        return new vscode.LanguageModelToolResult([new vscode.LanguageModelTextPart(JSON.stringify({
                            outcome: 'started', provider: debugType === 'coreclr' ? 'dotnet' : 'go',
                        }))]);
                    },
                },
            }]]);
            const result = executeE2eControlCommand(
                {} as vscode.ExtensionContext, {} as AspireExtensionContext,
                {} as AppHostDataRepository, createLaunchService(), provider, {} as AspireTerminalProvider,
                { hasSnapshot: false }, {}, tools, {
                    name: 'proveAttachedResourceDebugging',
                    appHostPath,
                    sourcePath,
                    resourceName: 'worker',
                    breakpointLine: 0,
                    expectedDebugType: debugType,
                    expectedResponse: 'ok',
                    timeoutMs: 2000,
                }, () => { });
            const completion = result.then(value => ({ value }), error => ({ error }));
            await clock.tickAsync(1000);
            const settled = await completion;
            if ('error' in settled) {
                throw settled.error;
            }
            const proof = settled.value as { resourceResponseAfterDetach: string; sessionTerminated: boolean };
            assert.strictEqual(proof.resourceResponseAfterDetach, 'ok');
            assert.strictEqual(proof.sessionTerminated, true);
            assert.strictEqual(stopDebugging.callCount, 1);
            assert.strictEqual(customRequest.withArgs('continue').callCount, 1);
        }));
    }

    test('validates HTTPS breakpoint traffic with the default trust store when no development certificate is exported', async () => {
        delete process.env.ASPIRE_EXTENSION_E2E_DEV_CERT_PATH;
        const request = new EventEmitter() as http.ClientRequest;
        const response = new EventEmitter() as http.IncomingMessage;
        response.statusCode = 200;
        response.resume = () => {
            queueMicrotask(() => response.emit('end'));
            return response;
        };
        const get = sandbox.stub(https, 'get').callsFake((_url, _options, callback) => {
            assert.ok(callback);
            callback(response);
            return request;
        });
        const fetch = sandbox.stub(globalThis, 'fetch');
        const originalGlobalTls = process.env.NODE_TLS_REJECT_UNAUTHORIZED;

        const hit = await withResourceTraffic('https://localhost:5001/base/proof', 'functions', async () => 'breakpoint');

        assert.strictEqual(hit, 'breakpoint');
        sinon.assert.calledOnce(get);
        assert.strictEqual(get.firstCall.args[0], 'https://localhost:5001/base/proof');
        const options = get.firstCall.args[1] as https.RequestOptions;
        assert.strictEqual(options.ca, undefined);
        assert.strictEqual(options.rejectUnauthorized, undefined);
        assert.ok(options.signal instanceof AbortSignal);
        sinon.assert.notCalled(fetch);
        assert.strictEqual(process.env.NODE_TLS_REJECT_UNAUTHORIZED, originalGlobalTls);
    });

    for (const presentsExportedCertificate of [true, false]) {
        test(`pins HTTPS breakpoint traffic to the exported development certificate and ${presentsExportedCertificate ? 'accepts it' : 'rejects another certificate'}`, async () => {
            const certificate = (await createSelfSignedCertAsync()).cert;
            const certificatePath = path.join(runRoot, 'aspnetcore-dev-cert.pem');
            fs.writeFileSync(certificatePath, certificate);
            process.env.ASPIRE_EXTENSION_E2E_DEV_CERT_PATH = certificatePath;
            const presentedFingerprint = presentsExportedCertificate ? new X509Certificate(certificate).fingerprint256 : 'AA:BB:CC';
            const request = new EventEmitter() as http.ClientRequest;
            const response = new EventEmitter() as http.IncomingMessage;
            response.statusCode = 200;
            (response as { socket: unknown }).socket = { getPeerCertificate: () => ({ fingerprint256: presentedFingerprint }) };
            const resume = sinon.spy(() => {
                queueMicrotask(() => response.emit('end'));
                return response;
            });
            const destroy = sinon.spy(() => response);
            response.resume = resume;
            response.destroy = destroy;
            const get = sandbox.stub(https, 'get').callsFake((_url, _options, callback) => {
                assert.ok(callback);
                callback(response);
                return request;
            });
            const fetch = sandbox.stub(globalThis, 'fetch');
            const log = sandbox.spy(extensionLogOutputChannel, 'info');
            const originalGlobalTls = process.env.NODE_TLS_REJECT_UNAUTHORIZED;

            const hit = await withResourceTraffic('https://localhost:5001/base/proof', 'functions', async () => 'breakpoint');

            assert.strictEqual(hit, 'breakpoint');
            sinon.assert.calledOnce(get);
            assert.strictEqual(get.firstCall.args[0], 'https://localhost:5001/base/proof');
            const options = get.firstCall.args[1] as https.RequestOptions;
            assert.strictEqual(options.ca, undefined);
            assert.strictEqual(options.rejectUnauthorized, false);
            assert.ok(options.signal instanceof AbortSignal);
            assert.strictEqual(resume.called, presentsExportedCertificate);
            assert.strictEqual(destroy.called, !presentsExportedCertificate);
            assert.strictEqual(
                log.calledWith(`Resource debug E2E traffic attempt for resource 'functions' failed: ERR_E2E_UNEXPECTED_CERTIFICATE.`),
                !presentsExportedCertificate);
            sinon.assert.notCalled(fetch);
            assert.strictEqual(process.env.NODE_TLS_REJECT_UNAUTHORIZED, originalGlobalTls);
        });
    }

    test('keeps ordinary HTTP breakpoint traffic on fetch', async () => {
        const fetch = sandbox.stub(globalThis, 'fetch').resolves(new Response('proof'));
        const get = sandbox.stub(https, 'get');

        const hit = await withResourceTraffic('http://localhost:5000/proof', 'functions', async () => 'breakpoint');

        assert.strictEqual(hit, 'breakpoint');
        sinon.assert.calledOnce(fetch);
        assert.strictEqual(fetch.firstCall.args[0], 'http://localhost:5000/proof');
        sinon.assert.notCalled(get);
    });

    test('captures the Functions launch contract without copying build-only metadata into E2E state', () => {
        const snapshot = cloneAppHostState({
            appHostPath: '/workspace/AppHost/AppHost.csproj',
            appHostPid: 123,
            cliPid: 124,
            dashboardUrl: null,
            resources: [{
                name: 'functions',
                displayName: 'functions',
                resourceType: 'Executable',
                state: 'Running',
                stateStyle: null,
                healthStatus: null,
                healthReports: null,
                exitCode: null,
                dashboardUrl: null,
                urls: [],
                commands: null,
                properties: {
                    'project.path': '/workspace/Functions/Functions.csproj',
                    'resource.launchConfigurationType': 'azure-functions-with-external-build.v1',
                    build_environment: '{"SECRET":"private-build-value"}',
                },
            }],
        }, false);

        assert.strictEqual(snapshot.resources?.[0].launchConfigurationType, 'azure-functions-with-external-build.v1');
        assert.strictEqual(snapshot.resources?.[0].projectPath, '/workspace/Functions/Functions.csproj');
        assert.strictEqual(JSON.stringify(snapshot).includes('private-build-value'), false);
    });

    for (const route of [
        { invocation: 'vscode.lm.invokeTool', direct: false, canceled: false },
        { invocation: 'registeredToolDirect', direct: true, canceled: false },
        { invocation: 'registeredToolCanceled', direct: false, canceled: true },
        { invocation: 'registeredToolCanceled', direct: true, canceled: true },
    ]) {
        test(`reports the actual tool invocation route: ${route.invocation}, direct=${route.direct}`, async () => {
            const repository = createRepository([]);
            const terminalProvider = {} as AspireTerminalProvider;
            const launchService = createLaunchService();
            const provider = new AspireAppHostTreeProvider(repository, terminalProvider, launchService, createResourceDebugger());
            const result = new vscode.LanguageModelToolResult([new vscode.LanguageModelTextPart('{"success":true}')]);
            const invoke = sandbox.stub().callsFake(async (_options, token: vscode.CancellationToken) => {
                assert.strictEqual(token.isCancellationRequested, route.canceled);
                return result;
            });
            const publicInvoke = sandbox.stub(vscode.lm, 'invokeTool').resolves(result);
            try {
                const response = await executeE2eControlCommand(
                    {} as vscode.ExtensionContext,
                    {} as AspireExtensionContext,
                    repository,
                    launchService,
                    provider,
                    terminalProvider,
                    { hasSnapshot: false },
                    {},
                    new Map([['aspire_test_tool', { registered: true, tool: { invoke } }]]),
                    {
                        name: 'invokeLanguageModelTool',
                        toolName: 'aspire_test_tool',
                        input: {},
                        invokeRegisteredToolDirectly: route.direct,
                        cancelBeforeInvocation: route.canceled,
                    },
                    () => { });

                assert.deepStrictEqual(response, {
                    registered: true,
                    invocation: route.invocation,
                    results: ['{"success":true}'],
                    cancellations: 0,
                    unexpectedFailures: 0,
                });
                assert.strictEqual(publicInvoke.callCount, route.direct || route.canceled ? 0 : 1);
                assert.strictEqual(invoke.callCount, route.direct || route.canceled ? 1 : 0);
            }
            finally {
                provider.dispose();
            }
        });
    }

    for (const direct of [false, true]) {
        test(`cancels concurrent timed tool invocations with direct=${direct}`, async () => {
            const repository = createRepository([]);
            const terminalProvider = {} as AspireTerminalProvider;
            const launchService = createLaunchService();
            const provider = new AspireAppHostTreeProvider(repository, terminalProvider, launchService, createResourceDebugger());
            const invoke = (_options: unknown, token: vscode.CancellationToken): Promise<vscode.LanguageModelToolResult> =>
                new Promise((_resolve, reject) => {
                    const subscription = token.onCancellationRequested(() => {
                        subscription.dispose();
                        reject(new vscode.CancellationError());
                    });
                });
            const publicInvoke = sandbox.stub(vscode.lm, 'invokeTool').callsFake((_name, options, token) => {
                assert.ok(token);
                return invoke(options, token);
            });
            try {
                const response = await executeE2eControlCommand(
                    {} as vscode.ExtensionContext,
                    {} as AspireExtensionContext,
                    repository,
                    launchService,
                    provider,
                    terminalProvider,
                    { hasSnapshot: false },
                    {},
                    new Map([['aspire_test_tool', { registered: true, tool: { invoke } }]]),
                    {
                        name: 'invokeLanguageModelTool',
                        toolName: 'aspire_test_tool',
                        input: {},
                        times: 2,
                        cancelAfterMs: 0,
                        invokeRegisteredToolDirectly: direct,
                    },
                    () => { });

                assert.deepStrictEqual(response, {
                    registered: true,
                    invocation: direct ? 'registeredToolDirect' : 'vscode.lm.invokeTool',
                    results: [],
                    cancellations: 2,
                    unexpectedFailures: 0,
                    cancelled: true,
                });
                assert.strictEqual(publicInvoke.callCount, direct ? 0 : 2);
            }
            finally {
                provider.dispose();
            }
        });
    }

    test('routes every AppHost action through the exact secondary tree element', async () => {
        const primaryPath = '/repo/primary/AppHost/AppHost.csproj';
        const secondaryPath = '/repo/secondary/AppHost/AppHost.csproj';
        const secondaryFolder = createWorkspaceFolder('secondary', '/repo/secondary');
        const secondaryTarget = workspaceFolderCliPathTarget(secondaryFolder);
        const cliPath = '/repo/secondary/tools/aspire';
        sandbox.stub(vscode.workspace, 'getWorkspaceFolder').callsFake(uri =>
            uri.path.startsWith(`${secondaryFolder.uri.path}/`) ? secondaryFolder : undefined);
        const repository = createRepository([primaryPath, secondaryPath], primaryPath);
        const terminalProvider = {
            resolveAspireCliPath: sandbox.stub().resolves({
                cliPath,
                available: true,
                source: 'configured',
            }),
        } as unknown as AspireTerminalProvider;
        const launchService = createLaunchService();
        const launchStub = sandbox.stub(launchService, 'launch').resolves();
        // The tree resolves the CLI itself through the canonical resolver, so pin it here rather
        // than letting a CLI installed on the test machine decide what the actions forward.
        sandbox.stub(cliPathModule, 'resolveCliPath').resolves({ cliPath, available: true, source: 'configured' });
        sandbox.stub(workspaceModule, 'checkCliAvailableOrRedirect').callsFake(
            async (_operation, _target, options) => ({
                cliPath: options?.pinnedCliPath ?? cliPath,
                available: true,
            }));
        sandbox.stub(configInfoProvider.ConfigInfoProvider.prototype, 'getCapabilityStatus').resolves('supported');
        sandbox.stub(configInfoProvider.ConfigInfoProvider.prototype, 'getConfigInfo').resolves({
            localSettingsPath: '/repo/secondary/aspire.config.json',
            globalSettingsPath: '/repo/global-aspire.config.json',
            availableFeatures: [],
            localSettingsSchema: { properties: [] },
            globalSettingsSchema: { properties: [] },
            capabilities: [
                pipelineInteractionCapability,
            ],
        });
        const provider = new AspireAppHostTreeProvider(repository, terminalProvider, launchService, createResourceDebugger());
        const registeredCommands = captureRegisteredTreeCommands(sandbox, provider, repository);
        sandbox.stub(vscode.commands, 'executeCommand').callsFake(async (commandId: string, ...args: unknown[]) => {
            const command = registeredCommands.get(commandId);
            if (!command) {
                throw new Error(`Command '${commandId}' was not registered.`);
            }

            return await command(...args);
        });
        const markStarted = sandbox.spy();

        const commands: AspireExtensionE2EControlCommand[] = [
            { name: 'deployAppHostAction', appHostPath: secondaryPath },
            { name: 'publishAppHostAction', appHostPath: secondaryPath },
            { name: 'runPipelineStepAppHostAction', appHostPath: secondaryPath },
            { name: 'debugPipelineStepAppHostAction', appHostPath: secondaryPath },
        ];
        for (const command of commands) {
            await dispatchControlCommand(command, repository, launchService, provider, terminalProvider, markStarted);
        }

        assert.deepStrictEqual(launchStub.getCalls().map(call => call.args), [
            [secondaryPath, 'deploy', false, undefined, secondaryTarget, cliPath],
            [secondaryPath, 'publish', false, undefined, secondaryTarget, cliPath],
            [secondaryPath, 'do', true, undefined, secondaryTarget, cliPath],
            [secondaryPath, 'do', false, undefined, secondaryTarget, cliPath],
        ]);
        assert.strictEqual(markStarted.callCount, 4);
        provider.dispose();
    });

    test('fails explicitly when the requested AppHost tree element cannot be found', async () => {
        const requestedPath = '/repo/missing/AppHost/AppHost.csproj';
        const repository = createRepository(['/repo/primary/AppHost/AppHost.csproj']);
        const terminalProvider = {} as AspireTerminalProvider;
        const launchService = createLaunchService();
        const provider = new AspireAppHostTreeProvider(repository, terminalProvider, launchService, createResourceDebugger());
        const executeCommandStub = sandbox.stub(vscode.commands, 'executeCommand').resolves(undefined);

        await assert.rejects(
            dispatchControlCommand(
                { name: 'deployAppHostAction', appHostPath: requestedPath },
                repository,
                launchService,
                provider,
                terminalProvider),
            error => error instanceof Error
                && error.message.includes('deployAppHostAction')
                && error.message.includes(requestedPath));

        assert.strictEqual(executeCommandStub.called, false);
        provider.dispose();
    });

    test('preserves existing command and legacy publish dispatch behavior', async () => {
        const appHostPath = '/repo/AppHost/AppHost.csproj';
        const repository = createRepository([appHostPath]);
        const terminalProvider = {} as AspireTerminalProvider;
        const launchService = createLaunchService();
        const launchStub = sandbox.stub(launchService, 'launch').resolves();
        const provider = new AspireAppHostTreeProvider(repository, terminalProvider, launchService, createResourceDebugger());
        const executeCommandStub = sandbox.stub(vscode.commands, 'executeCommand').resolves('refreshed');
        const markStarted = sandbox.spy();

        const refreshResult = await dispatchControlCommand(
            { name: 'refreshAppHosts' },
            repository,
            launchService,
            provider,
            terminalProvider,
            markStarted);
        await dispatchControlCommand(
            { name: 'publishAppHost', appHostPath },
            repository,
            launchService,
            provider,
            terminalProvider,
            markStarted);

        assert.strictEqual(refreshResult, 'refreshed');
        assert.deepStrictEqual(executeCommandStub.getCalls().map(call => call.args), [
            ['aspire-vscode.refreshAppHosts'],
        ]);
        assert.deepStrictEqual(launchStub.firstCall.args, [appHostPath, 'publish', true]);
        assert.strictEqual(markStarted.callCount, 2);
        provider.dispose();
    });

    test('clears notifications with the VS Code clear-all command', async () => {
        const repository = createRepository([]);
        const terminalProvider = {} as AspireTerminalProvider;
        const launchService = createLaunchService();
        const provider = {} as AspireAppHostTreeProvider;
        const executeCommandStub = sandbox.stub(vscode.commands, 'executeCommand').resolves();
        const markStarted = sandbox.spy();

        await dispatchControlCommand(
            { name: 'clearAllNotifications' },
            repository,
            launchService,
            provider,
            terminalProvider,
            markStarted);

        assert.deepStrictEqual(executeCommandStub.getCalls().map(call => call.args), [
            ['notifications.clearAll'],
        ]);
        assert.strictEqual(markStarted.callCount, 1);
    });

    test('scopes missing and exact C# extension version overrides to resource configuration creation', async () => {
        const repository = createRepository([]);
        const terminalProvider = {} as AspireTerminalProvider;
        const launchService = createLaunchService();
        const provider = {} as AspireAppHostTreeProvider;
        const clientProjectPath = path.resolve(__dirname, '..', '..', '..', 'src', 'Aspire.Cli', 'Aspire.Cli.csproj');
        const installedVersion = useCsharpExtensionVersionProviderForTests(() => '2.145.14');

        try {
            await assert.rejects(
                dispatchControlCommand({
                    name: 'createResourceDebugConfiguration',
                    launchConfig: {
                        type: 'browser',
                        url: 'https://localhost:7001',
                        browser: 'msedge',
                        web_root: clientProjectPath,
                    } as never,
                    csharpExtensionVersion: null,
                }, repository, launchService, provider, terminalProvider),
                /requires ms-dotnettools\.csharp/);
            assert.deepStrictEqual(getCsharpBlazorWasmDebuggingSupport(), {
                status: 'outdated',
                installedVersion: '2.145.14',
            });

            const result = await dispatchControlCommand({
                name: 'createResourceDebugConfiguration',
                launchConfig: {
                    type: 'browser',
                    url: 'https://localhost:7001',
                    browser: 'chrome',
                    web_root: clientProjectPath,
                } as never,
                csharpExtensionVersion: '2.145.15',
            }, repository, launchService, provider, terminalProvider) as Record<string, unknown>;

            assert.strictEqual(result.type, 'blazorwasm');
            assert.strictEqual(result.browser, 'chrome');
            assert.deepStrictEqual(getCsharpBlazorWasmDebuggingSupport(), {
                status: 'outdated',
                installedVersion: '2.145.14',
            });
        }
        finally {
            installedVersion.dispose();
        }
    });

    test('checks expected resource configuration diagnostics without returning errors', async () => {
        const launchConfig: BrowserLaunchConfiguration = {
            type: 'browser',
            url: 'https://localhost:7001',
            browser: 'chrome',
            web_root: path.resolve(__dirname, '..', '..', '..', 'src', 'Aspire.Cli', 'Aspire.Cli.csproj'),
        };
        const command = {
            name: 'createResourceDebugConfiguration',
            launchConfig,
            expectedErrorMessage: csharpExtensionMissingForBlazorDebugging(csharpExtensionId, minimumCsharpBlazorWasmDebuggingVersion),
        } satisfies AspireExtensionE2EControlCommand;
        const repository = createRepository([]);
        const launchService = createLaunchService();
        const provider = {} as AspireAppHostTreeProvider;
        const terminalProvider = {} as AspireTerminalProvider;

        const result = await dispatchControlCommand({
            ...command,
            csharpExtensionVersion: null,
        }, repository, launchService, provider, terminalProvider);
        assert.strictEqual(result, undefined);

        await assert.rejects(dispatchControlCommand({
            ...command,
            csharpExtensionVersion: '2.145.15',
        }, repository, launchService, provider, terminalProvider), assert.AssertionError);
    });

    test('recognizes managed Blazor roots and supported browser children without recognizing Firefox', () => {
        assert.strictEqual(isBrowserDebugSessionType('blazorwasm'), true);
        assert.strictEqual(isBrowserDebugSessionType('pwa-msedge'), true);
        assert.strictEqual(isBrowserDebugSessionType('pwa-chrome'), true);
        assert.strictEqual(isBrowserDebugSessionType('chrome'), true);
        assert.strictEqual(isBrowserDebugSessionType('msedge'), true);
        assert.strictEqual(isBrowserDebugSessionType('firefox'), false);
        assert.strictEqual(isBrowserDebugSessionType('coreclr'), false);
    });

    test('waits for the browser command to be enabled before starting the managed proof', () => withScopedFakeTimers(async clock => {
        const harness = createBlazorProofHarness(sandbox);
        harness.setBrowserCommandState('Disabled');
        const pending = dispatchControlCommand(
            harness.command, harness.repository, harness.launchService, harness.provider, harness.terminalProvider);
        await clock.tickAsync(100);
        assert.deepStrictEqual(harness.executedResourceCommands, []);

        harness.setBrowserCommandState('Enabled');
        await clock.tickAsync(500);
        await pending;
        assert.deepStrictEqual(harness.executedResourceCommands, ['debug-in-browser', 'stop-browser-debug']);
    }));

    test('reports an unavailable browser command instead of waiting for a nonexistent session', () => withScopedFakeTimers(async clock => {
        const harness = createBlazorProofHarness(sandbox);
        harness.setBrowserCommandState('Disabled');
        const pending = captureError(() => dispatchControlCommand(
            harness.command, harness.repository, harness.launchService, harness.provider, harness.terminalProvider));
        await clock.tickAsync(1100);

        assert.match((await pending).message, /enabled 'debug-in-browser' command/);
        assert.deepStrictEqual(harness.executedResourceCommands, []);
    }));

    test('isolates consecutive Blazor proofs from a profile lock left by the previous browser', async () => {
        const profiles: string[] = [];
        const harness = createBlazorProofHarness(sandbox, {
            beforeBrowserLaunch: configuration => {
                // js-debug defaults to one workspace profile and refuses another launch when its
                // platform lock exists, even if the previous VS Code sessions have terminated.
                const profile = typeof configuration.userDataDir === 'string'
                    ? configuration.userDataDir
                    : path.join(runRoot, '.shared-profile');
                const lock = path.join(profile, 'SingletonLock');
                if (fs.existsSync(lock)) {
                    throw new Error('It looks like a browser is already running from an old debug session.');
                }
                fs.mkdirSync(profile, { recursive: true });
                fs.writeFileSync(lock, '');
                profiles.push(profile);
            },
        });

        for (let iteration = 0; iteration < 2; iteration++) {
            await dispatchControlCommand(
                harness.command, harness.repository, harness.launchService, harness.provider, harness.terminalProvider);
        }

        assert.strictEqual(profiles.length, 2);
        assert.notStrictEqual(profiles[0], profiles[1]);
        for (const profile of profiles) {
            assert.strictEqual(path.dirname(profile), runRoot);
            assert.strictEqual(fs.existsSync(path.join(profile, 'SingletonLock')), true);
        }
    });

    test('requires an owned run root before creating a Blazor browser profile', async () => {
        const harness = createBlazorProofHarness(sandbox);
        delete process.env.ASPIRE_EXTENSION_E2E_RUN_ROOT;

        await assert.rejects(
            dispatchControlCommand(
                harness.command, harness.repository, harness.launchService, harness.provider, harness.terminalProvider),
            /requires an absolute ASPIRE_EXTENSION_E2E_RUN_ROOT/);
        assert.strictEqual(harness.executeCommand.called, false);
    });

    for (const bridgeInstalled of [false, true]) {
        test(`reports C# bridge readiness after activation when installed=${bridgeInstalled}`, async () => {
            const extensionPath = path.join(runRoot, 'csharp');
            const bridgeDirectory = path.join(extensionPath, '.vswebassemblybridge');
            fs.mkdirSync(bridgeDirectory, { recursive: true });
            if (bridgeInstalled) {
                fs.writeFileSync(path.join(bridgeDirectory, 'Microsoft.Diagnostics.BrowserDebugHost.dll'), '');
            }
            let finishActivation!: (api: object) => void;
            const activated = new Promise<object>(resolve => { finishActivation = resolve; });
            const extension = createMockExtension(csharpExtensionId, extensionPath, {});
            const activate = sandbox.stub(extension, 'activate').returns(activated);
            sandbox.stub(vscode.extensions, 'getExtension').withArgs(csharpExtensionId).returns(extension);
            let completed = false;

            const preparation = dispatchControlCommand(
                { name: 'prepareBlazorWasmDebugger' },
                createRepository([]), createLaunchService(), {} as AspireAppHostTreeProvider, {} as AspireTerminalProvider)
                .then(result => { completed = true; return result; });
            await Promise.resolve();
            assert.strictEqual(completed, false);
            finishActivation({});

            assert.strictEqual(await preparation, bridgeInstalled ? 'ready' : 'missing-bridge');
            assert.strictEqual(activate.calledOnce, true);
        });
    }

    test('rejects a missing C# extension before probing debugger dependencies', async () => {
        sandbox.stub(vscode.extensions, 'getExtension').withArgs(csharpExtensionId).returns(undefined);

        await assert.rejects(dispatchControlCommand(
            { name: 'prepareBlazorWasmDebugger' },
            createRepository([]), createLaunchService(), {} as AspireAppHostTreeProvider, {} as AspireTerminalProvider),
        /ms-dotnettools\.csharp is required/);
    });

    test('checks installed bridge dependencies without waiting for project import', async () => {
        const bridgeDirectory = path.join(runRoot, '.vswebassemblybridge');
        fs.mkdirSync(bridgeDirectory);
        fs.writeFileSync(path.join(bridgeDirectory, 'Microsoft.Diagnostics.BrowserDebugHost.dll'), '');
        const initializationFinished = sandbox.stub().rejects(new Error('Project import is not ready'));
        const extension = createMockExtension(csharpExtensionId, runRoot, { initializationFinished });
        sandbox.stub(vscode.extensions, 'getExtension').withArgs(csharpExtensionId).returns(extension);

        const status = await dispatchControlCommand(
            { name: 'prepareBlazorWasmDebugger' },
            createRepository([]), createLaunchService(), {} as AspireAppHostTreeProvider, {} as AspireTerminalProvider);

        assert.strictEqual(status, 'ready');
        assert.strictEqual(initializationFinished.called, false);
    });

    test('waits for C# project initialization before reporting the language server project set is fixed', async () => {
        let finishInitialization!: () => void;
        const initializationFinished = sandbox.stub().returns(new Promise<void>(resolve => { finishInitialization = resolve; }));
        const extension = createMockExtension(csharpExtensionId, runRoot, { initializationFinished });
        const activate = sandbox.spy(extension, 'activate');
        sandbox.stub(vscode.extensions, 'getExtension').withArgs(csharpExtensionId).returns(extension);
        let completed = false;

        const wait = dispatchControlCommand(
            { name: 'waitForCSharpProjectInitialization' },
            createRepository([]), createLaunchService(), {} as AspireAppHostTreeProvider, {} as AspireTerminalProvider)
            .then(result => { completed = true; return result; });
        await new Promise(resolve => setImmediate(resolve));
        assert.strictEqual(activate.calledOnce, true);
        assert.strictEqual(initializationFinished.calledOnce, true);
        assert.strictEqual(completed, false);

        finishInitialization();

        assert.strictEqual(await wait, 'initialized');
    });

    test('fails when C# project initialization does not finish in time', async () => {
        const extension = createMockExtension(csharpExtensionId, runRoot, { initializationFinished: () => new Promise<void>(() => { }) });
        sandbox.stub(vscode.extensions, 'getExtension').withArgs(csharpExtensionId).returns(extension);

        await assert.rejects(dispatchControlCommand(
            { name: 'waitForCSharpProjectInitialization', timeoutMs: 10 },
            createRepository([]), createLaunchService(), {} as AspireAppHostTreeProvider, {} as AspireTerminalProvider),
        /did not finish its initial project load within 10ms/);
    });

    test('rejects C# project initialization waits without an observable C# extension', async () => {
        const getExtension = sandbox.stub(vscode.extensions, 'getExtension');
        getExtension.withArgs(csharpExtensionId).returns(undefined);
        await assert.rejects(dispatchControlCommand(
            { name: 'waitForCSharpProjectInitialization' },
            createRepository([]), createLaunchService(), {} as AspireAppHostTreeProvider, {} as AspireTerminalProvider),
        /ms-dotnettools\.csharp is required to wait for C# project initialization/);

        getExtension.withArgs(csharpExtensionId).returns(createMockExtension(csharpExtensionId, runRoot, {}));
        await assert.rejects(dispatchControlCommand(
            { name: 'waitForCSharpProjectInitialization' },
            createRepository([]), createLaunchService(), {} as AspireAppHostTreeProvider, {} as AspireTerminalProvider),
        /did not export initializationFinished\(\)/);
    });

    test('does not misclassify a C# activation failure as a missing component', async () => {
        const error = new Error('C# activation failed');
        const extension = createMockExtension(csharpExtensionId, runRoot, {});
        sandbox.stub(extension, 'activate').rejects(error);
        sandbox.stub(vscode.extensions, 'getExtension').withArgs(csharpExtensionId).returns(extension);

        await assert.rejects(dispatchControlCommand(
            { name: 'prepareBlazorWasmDebugger' },
            createRepository([]), createLaunchService(), {} as AspireAppHostTreeProvider, {} as AspireTerminalProvider),
        caught => caught === error);
    });

    for (const closeMode of ['explicit', 'natural'] as const) {
        test(`proves managed Blazor debugging and ${closeMode === 'explicit' ? 'runs the stop command' : 'closes the browser naturally'}`, async () => {
            const harness = createBlazorProofHarness(sandbox, {
                closeMode,
                expectedBrowser: closeMode === 'natural' ? 'chrome' : 'edge',
                managedTopology: closeMode === 'natural' ? 'detached' : 'child',
                rootType: closeMode === 'natural' ? 'pwa-chrome' : undefined,
            });

            const proofTimeoutMs = closeMode === 'explicit' ? 120000 : harness.command.timeoutMs;
            const proof = await dispatchControlCommand(
                { ...harness.command, timeoutMs: proofTimeoutMs },
                harness.repository,
                harness.launchService,
                harness.provider,
                harness.terminalProvider) as Record<string, any>;

            assert.strictEqual(proof.proof, 'blazor-wasm-managed-breakpoint-hit');
            assert.strictEqual(proof.rootSession.type, closeMode === 'natural' ? 'pwa-chrome' : 'blazorwasm');
            assert.strictEqual(proof.rootSession.configuration.browser, harness.command.expectedBrowser);
            assert.strictEqual(proof.rootSession.configuration.projectPath, harness.clientProjectPath);
            assert.strictEqual(proof.rootSession.configuration.resourceType, 'browser');
            assert.strictEqual(
                proof.browserSession.type,
                harness.command.expectedBrowser === 'edge' ? 'pwa-msedge' : 'pwa-chrome');
            assert.strictEqual(proof.browserSession.parentSessionId, proof.rootSession.id);
            if (closeMode === 'explicit') {
                assert.strictEqual(proof.managedSession.parentSessionId, proof.rootSession.id);
            }
            else {
                assert.strictEqual(proof.managedSession.type, 'monovsdbg_wasm');
                assert.strictEqual(proof.managedSession.parentSessionId, undefined);
            }
            assert.strictEqual(proof.breakpointResponse.success, true);
            assert.strictEqual(proof.stoppedEvent.reason, 'breakpoint');
            assert.strictEqual(proof.stackTrace.stackFrames[0].source.path, harness.sourcePath);
            assert.strictEqual(proof.stackTrace.stackFrames[0].line, harness.command.breakpointLine + 1);
            assert.strictEqual(proof.commandStateAfterStop.state, 'Enabled');
            assert.strictEqual(harness.breakpoints.length, 0);
            assert.strictEqual(harness.startListenerDispose.calledOnce, true);
            assert.strictEqual(harness.terminateListenerDispose.calledOnce, true);
            assert.strictEqual(harness.trackerDispose.calledOnce, true);
            assert.strictEqual(harness.configurationDispose.calledOnce, true);
            assert.strictEqual(harness.stopDebugging.called, false);
            assert.strictEqual(path.dirname(harness.tracedConfiguration.trace.logFile), vscode.Uri.file('/repo/logs').fsPath);
            assert.match(path.basename(harness.tracedConfiguration.trace.logFile), /^blazor-debugadapter-[0-9a-f-]+\.json$/);
            if (closeMode === 'explicit') {
                assert.strictEqual(harness.tracedConfiguration.timeout, 90000);
            }
            else {
                assert.ok(harness.tracedConfiguration.timeout > 0 && harness.tracedConfiguration.timeout <= proofTimeoutMs);
            }

            const navigationExpression = harness.browserEvaluateExpressions.find(expression => expression.startsWith('window.location.replace'));
            assert.ok(navigationExpression);
            let navigationUrl: string | undefined;
            vm.runInNewContext(navigationExpression, {
                URL,
                document: { baseURI: 'https://localhost:5000/standalone/' },
                window: { location: { replace: (url: string) => { navigationUrl = url; } } },
            });
            assert.strictEqual(navigationUrl, 'https://localhost:5000/standalone/counter');
            const readinessExpression = harness.browserEvaluateExpressions.find(expression => expression.includes('document.readyState'));
            assert.ok(readinessExpression);
            let interactive = false;
            const document = {
                readyState: 'complete',
                querySelector: (selector: string) => selector === 'button[data-aspire-e2e-interactive="true"]'
                    ? (interactive ? {} : null)
                    : {},
            };
            assert.strictEqual(vm.runInNewContext(readinessExpression, { document }), false);
            interactive = true;
            assert.strictEqual(vm.runInNewContext(readinessExpression, { document }), true);

            if (closeMode === 'explicit') {
                assert.strictEqual(harness.executedResourceCommands.includes('stop-browser-debug'), true);
                assert.deepStrictEqual(harness.continueRequests, []);
                assert.strictEqual(harness.createCdpSocket.called, false);
            }
            else {
                assert.strictEqual(harness.executedResourceCommands.includes('stop-browser-debug'), false);
                assert.deepStrictEqual(harness.continueRequests, [{ threadId: 42 }]);
                assert.strictEqual(harness.executeCommand.calledWithExactly('extension.js-debug.requestCDPProxy', 'browser'), true);
                assert.deepStrictEqual(harness.createCdpSocket.firstCall.args, ['ws://127.0.0.1:9222/random-proxy-path']);
                assert.deepStrictEqual(harness.cdpSocket.send.firstCall.args.slice(0, 1), [
                    JSON.stringify({ id: 1, method: 'Page.close', params: {} }),
                ]);
                assert.strictEqual(harness.cdpSocket.terminate.calledOnce, true);
                assert.deepStrictEqual(harness.cdpSocket.eventNames(), []);
            }
        });
    }

    // js-debug v1.117.0's CDP proxy forwards Page.close with sendOrDie. When the page session ends
    // first, it replies with this error and keeps the client socket open.
    const targetClosedReply = '{"id":1,"error":{"code":0,"message":"Connection is closed"}}';

    for (const disconnection of ['socket close', 'target-closed reply'] as const) {
        test(`accepts target disconnection (${disconnection}) during Page.close only after all proof sessions terminate`, async () => {
            const harness = createBlazorProofHarness(sandbox, { closeMode: 'natural' });
            harness.cdpSocket.send.callsFake(() => {
                harness.terminateAllSessions();
                if (disconnection === 'socket close') {
                    harness.cdpSocket.readyState = WebSocket.CLOSED;
                    harness.cdpSocket.emit('close');
                }
                else {
                    harness.cdpSocket.emit('message', Buffer.from(targetClosedReply));
                }
            });

            const proof = await dispatchControlCommand(
                harness.command, harness.repository, harness.launchService, harness.provider, harness.terminalProvider) as Record<string, any>;

            assert.strictEqual(proof.commandStateAfterStop.state, 'Enabled');
            assert.strictEqual(harness.stopDebugging.called, false);
            assert.strictEqual(harness.cdpSocket.terminate.called, disconnection === 'target-closed reply');
            assert.deepStrictEqual(harness.cdpSocket.eventNames(), []);
        });
    }

    test('rejects a target-closed Page.close reply while a proof session remains active', async () => {
        const clock = sandbox.useFakeTimers({ shouldClearNativeTimers: true });
        const harness = createBlazorProofHarness(sandbox, { closeMode: 'natural' });
        harness.cdpSocket.send.callsFake(() => {
            harness.terminateSession('root');
            harness.terminateSession('browser');
            harness.setBrowserCommandState('Enabled');
            harness.cdpSocket.emit('message', Buffer.from(targetClosedReply));
        });

        const failure = captureError(() => dispatchControlCommand(
            harness.command, harness.repository, harness.launchService, harness.provider, harness.terminalProvider));
        await clock.tickAsync(1100);
        const error = await failure;
        const diagnostics = JSON.parse(error.message.split('\nDiagnostics:\n')[1]);

        assert.match(error.message, /'debug-in-browser' to be enabled after natural browser close/);
        assert.deepStrictEqual(diagnostics.activeSessionIds, ['managed']);
        assert.strictEqual(harness.stopDebugging.callCount, 1);
        assert.deepStrictEqual(harness.cdpSocket.eventNames(), []);
    });

    for (const remainingSession of ['root', 'browser', 'managed']) {
        test(`rejects acknowledged natural close while the ${remainingSession} session remains active`, () => withScopedFakeTimers(async clock => {
            const harness = createBlazorProofHarness(sandbox, { closeMode: 'natural' });
            harness.cdpSocket.send.callsFake(() => {
                for (const sessionId of ['root', 'browser', 'managed']) {
                    if (sessionId !== remainingSession) {
                        harness.terminateSession(sessionId);
                    }
                }
                harness.setBrowserCommandState('Enabled');
                harness.cdpSocket.emit('message', Buffer.from('{"id":1,"result":{}}'));
            });

            const failure = captureError(() => dispatchControlCommand(
                harness.command, harness.repository, harness.launchService, harness.provider, harness.terminalProvider));
            await clock.tickAsync(1100);
            const error = await failure;
            const diagnostics = JSON.parse(error.message.split('\nDiagnostics:\n')[1]);

            assert.match(error.message, /'debug-in-browser' to be enabled after natural browser close/);
            assert.deepStrictEqual(diagnostics.activeSessionIds, [remainingSession]);
            assert.deepStrictEqual(diagnostics.terminationEvents.map((event: { sessionId: string }) => event.sessionId),
                ['root', 'browser', 'managed'].filter(id => id !== remainingSession));
            assert.strictEqual(diagnostics.commandStateAfterClose.state, 'Enabled');
            assert.strictEqual(harness.stopDebugging.callCount, 1);
            assert.strictEqual(harness.stopDebugging.firstCall.args[0]?.id, remainingSession);
            assert.strictEqual(harness.cdpSocket.terminate.calledOnce, true);
            assert.deepStrictEqual(harness.cdpSocket.eventNames(), []);
        }));
    }

    test('requires command reset even after every proof session terminates naturally', () => withScopedFakeTimers(async clock => {
        const harness = createBlazorProofHarness(sandbox, { closeMode: 'natural' });
        harness.cdpSocket.send.callsFake(() => {
            harness.terminateAllSessions();
            harness.setBrowserCommandState('Disabled');
            harness.cdpSocket.emit('message', Buffer.from('{"id":1,"result":{}}'));
        });

        const failure = captureError(() => dispatchControlCommand(
            harness.command, harness.repository, harness.launchService, harness.provider, harness.terminalProvider));
        await clock.tickAsync(1100);
        const error = await failure;
        const diagnostics = JSON.parse(error.message.split('\nDiagnostics:\n')[1]);

        assert.deepStrictEqual(diagnostics.activeSessionIds, []);
        assert.strictEqual(diagnostics.commandStateAfterClose.state, 'Disabled');
        assert.strictEqual(harness.stopDebugging.called, false);
        assert.deepStrictEqual(harness.cdpSocket.eventNames(), []);
    }));

    for (const failureKind of ['cdp', 'transport', 'send', 'malformed'] as const) {
        test(`cleans up natural-close transport and sessions after a ${failureKind} failure`, async () => {
            const harness = createBlazorProofHarness(sandbox, { closeMode: 'natural' });
            harness.cdpSocket.send.callsFake((_data: string, callback: (error?: Error) => void) => {
                if (failureKind === 'cdp') {
                    harness.cdpSocket.emit('message', Buffer.from('{"id":1,"error":{"code":-32601,"message":"Method not found"}}'));
                }
                else if (failureKind === 'transport') {
                    harness.cdpSocket.emit('error', new Error('connection reset'));
                }
                else if (failureKind === 'send') {
                    callback(new Error('send failed'));
                }
                else {
                    harness.cdpSocket.emit('message', Buffer.from('not JSON'));
                }
            });

            const error = await captureError(() => dispatchControlCommand(
                harness.command, harness.repository, harness.launchService, harness.provider, harness.terminalProvider));

            assert.match(error.message, failureKind === 'cdp'
                ? /Browser CDP Page.close failed:.*Method not found/
                : failureKind === 'malformed' ? /Invalid browser CDP response/ : /Browser CDP transport failed/);
            assert.strictEqual(harness.stopDebugging.callCount, 3);
            assert.strictEqual(harness.cdpSocket.terminate.calledOnce, true);
            assert.deepStrictEqual(harness.cdpSocket.eventNames(), []);
            assert.strictEqual(harness.terminateListenerDispose.calledOnce, true);
            assert.strictEqual(harness.trackerDispose.calledOnce, true);
        });
    }

    test('rejects disconnection before Page.close is sent', async () => {
        const harness = createBlazorProofHarness(sandbox, { closeMode: 'natural' });
        harness.createCdpSocket.callsFake(() => {
            void Promise.resolve().then(() => {
                harness.cdpSocket.readyState = WebSocket.CLOSED;
                harness.cdpSocket.emit('close');
            });
            return harness.cdpSocket as unknown as WebSocket;
        });

        await assert.rejects(
            dispatchControlCommand(harness.command, harness.repository, harness.launchService, harness.provider, harness.terminalProvider),
            /Browser CDP connection closed before Page.close/);
        assert.strictEqual(harness.cdpSocket.send.called, false);
        assert.strictEqual(harness.stopDebugging.callCount, 3);
        assert.deepStrictEqual(harness.cdpSocket.eventNames(), []);
    });

    for (const phase of ['connection', 'response'] as const) {
        test(`bounds the natural-close ${phase} and releases its socket on timeout`, () => withScopedFakeTimers(async clock => {
            const harness = createBlazorProofHarness(sandbox, { closeMode: 'natural' });
            if (phase === 'connection') {
                harness.createCdpSocket.callsFake(() => harness.cdpSocket as unknown as WebSocket);
            }
            else {
                harness.cdpSocket.send.callsFake(() => {
                    // Neither an event nor another request's reply acknowledges Page.close.
                    harness.cdpSocket.emit('message', Buffer.from('{"method":"Debugger.resumed","params":{}}'));
                    harness.cdpSocket.emit('message', Buffer.from('{"id":2,"result":{}}'));
                });
            }

            const failure = captureError(() => dispatchControlCommand(
                harness.command, harness.repository, harness.launchService, harness.provider, harness.terminalProvider));
            await clock.tickAsync(1100);
            const error = await failure;

            assert.match(error.message, phase === 'connection' ? /waiting for browser CDP connection/ : /waiting for browser CDP Page.close response/);
            assert.strictEqual(harness.cdpSocket.terminate.calledOnce, true);
            assert.deepStrictEqual(harness.cdpSocket.eventNames(), []);
            assert.strictEqual(harness.stopDebugging.callCount, 3);
            assert.strictEqual(clock.countTimers(), 0);
        }));
    }

    test('does not count extension host timers scheduled while the natural-close connection times out', async () => {
        // Bridge-level repro of the original flake in the natural-close connection test above; the helper's
        // own isolation guarantees are covered in scopedFakeTimers.test.ts. The extension host runs other
        // callbacks while clock.tickAsync() yields. On Windows CI one of them scheduled a timer that was
        // still pending when the wait ended, and countTimers() reported it as the proof's own leaked timer.
        // Model that with a host timer due after the ticked window.
        let hostTimer: NodeJS.Timeout | undefined;
        const hostCallbackRan = new Promise<void>(resolve => setImmediate(() => {
            hostTimer = setTimeout(() => undefined, 5000);
            resolve();
        }));
        try {
            await withScopedFakeTimers(async clock => {
                const harness = createBlazorProofHarness(sandbox, { closeMode: 'natural' });
                harness.createCdpSocket.callsFake(() => harness.cdpSocket as unknown as WebSocket);

                const failure = captureError(() => dispatchControlCommand(
                    harness.command, harness.repository, harness.launchService, harness.provider, harness.terminalProvider));
                await clock.tickAsync(1100);
                const error = await failure;
                await hostCallbackRan;

                assert.match(error.message, /waiting for browser CDP connection/);
                assert.strictEqual(harness.cdpSocket.terminate.calledOnce, true);
                assert.strictEqual(clock.countTimers(), 0);
            });
        }
        finally {
            clearTimeout(hostTimer);
        }
    });

    test('bounds the CDP proxy request without opening a socket after its deadline', () => withScopedFakeTimers(async clock => {
        const harness = createBlazorProofHarness(sandbox, { closeMode: 'natural' });
        let resolveProxy!: (proxy: { host: string; port: number; path: string }) => void;
        harness.executeCommand.withArgs('extension.js-debug.requestCDPProxy', 'browser').returns(
            new Promise(resolve => { resolveProxy = resolve; }));
        const failure = captureError(() => dispatchControlCommand(
            harness.command, harness.repository, harness.launchService, harness.provider, harness.terminalProvider));

        await clock.tickAsync(1100);
        const error = await failure;
        resolveProxy({ host: '127.0.0.1', port: 9222, path: '/late-proxy' });
        await clock.tickAsync(0);

        assert.match(error.message, /waiting for browser CDP proxy/);
        assert.strictEqual(harness.createCdpSocket.called, false);
        assert.strictEqual(harness.stopDebugging.callCount, 3);
        assert.strictEqual(clock.countTimers(), 0);
    }));

    for (const proxy of [undefined, { host: '127.0.0.1', port: 9222 }, { host: '127.0.0.1', port: '9222', path: '/proxy' }]) {
        test(`rejects an incomplete CDP proxy endpoint ${JSON.stringify(proxy)}`, async () => {
            const harness = createBlazorProofHarness(sandbox, { closeMode: 'natural' });
            harness.executeCommand.withArgs('extension.js-debug.requestCDPProxy', 'browser').resolves(proxy);

            await assert.rejects(
                dispatchControlCommand(harness.command, harness.repository, harness.launchService, harness.provider, harness.terminalProvider),
                /js-debug did not return a valid browser CDP proxy endpoint/);
            assert.strictEqual(harness.createCdpSocket.called, false);
            assert.strictEqual(harness.stopDebugging.callCount, 3);
        });
    }

    for (const rootType of ['chrome', 'pwa-chrome'] as const) {
        for (const managedTopology of ['detached', 'sibling'] as const) {
            test(`recognizes a C#-rewritten ${rootType} root and ${managedTopology} WASM adapter`, async () => {
                const harness = createBlazorProofHarness(sandbox, {
                    expectedBrowser: 'chrome',
                    managedTopology,
                    rootType,
                });
                const proof = await dispatchControlCommand(
                    harness.command,
                    harness.repository,
                    harness.launchService,
                    harness.provider,
                    harness.terminalProvider) as Record<string, any>;

                assert.strictEqual(proof.rootSession.type, rootType);
                assert.strictEqual(proof.managedSession.type, 'monovsdbg_wasm');
                assert.strictEqual(proof.managedSession.parentSessionId,
                    managedTopology === 'detached' ? undefined : proof.rootSession.parentSessionId);
                assert.strictEqual(proof.stoppedEvent.reason, 'breakpoint');
                assert.strictEqual(proof.stackTrace.stackFrames[0].source.path, harness.sourcePath);
            });
        }
    }

    test('converts the first zero-based source line to DAP line one', async () => {
        const harness = createBlazorProofHarness(sandbox, { breakpointLine: 0 });
        const proof = await dispatchControlCommand(
            harness.command,
            harness.repository,
            harness.launchService,
            harness.provider,
            harness.terminalProvider) as Record<string, any>;

        assert.strictEqual(proof.breakpointResponse.body.breakpoints[0].line, 1);
        assert.strictEqual(proof.stackTrace.stackFrames[0].line, 1);
    });

    test('reports a rejected browser launch instead of timing out waiting for its child', async () => {
        const harness = createBlazorProofHarness(sandbox, { browserLaunchFailure: true, rootType: 'pwa-chrome', expectedBrowser: 'chrome' });
        await assert.rejects(
            dispatchControlCommand(
                { ...harness.command, timeoutMs: 1000 },
                harness.repository,
                harness.launchService,
                harness.provider,
                harness.terminalProvider),
            /Blazor debugger launch failed:.*Could not attach to main target/);
        assert.strictEqual(harness.configurationDispose.calledOnce, true);
        assert.strictEqual(harness.stopDebugging.called, true);
    });

    test('rejects invalid managed Blazor proof inputs before starting debugging', async () => {
        const harness = createBlazorProofHarness(sandbox);
        const invalidCommands = [
            { ...harness.command, sourcePath: '/outside/Counter.razor' },
            { ...harness.command, breakpointLine: -1 },
            { ...harness.command, breakpointLine: 0.5 },
            { ...harness.command, expectedBrowser: 'firefox' },
            { ...harness.command, expectedBrowser: 42 },
            { ...harness.command, timeoutMs: 0 },
        ] as unknown as AspireExtensionE2EControlCommand[];

        for (const command of invalidCommands) {
            await assert.rejects(
                dispatchControlCommand(
                    command,
                    harness.repository,
                    harness.launchService,
                    harness.provider,
                    harness.terminalProvider));
        }

        assert.strictEqual(harness.executeCommand.called, false);
    });

    test('requires a successful setBreakpoints response and cleans up proof state on failure', async () => {
        const harness = createBlazorProofHarness(sandbox, { breakpointResponseSuccess: false });

        const error = await captureError(() => dispatchControlCommand(
            harness.command,
            harness.repository,
            harness.launchService,
            harness.provider,
            harness.terminalProvider));

        assert.match(error.message, /setBreakpoints/);
        assert.match(error.message, /"launchRequests"/);
        assert.match(error.message, /"breakpointRequests"/);
        assert.match(error.message, /"breakpointResponses"/);
        assert.match(error.message, /"stoppedEvents"/);
        assert.match(error.message, /"stackTraceResponses"/);
        assert.strictEqual(harness.breakpoints.length, 0);
        assert.strictEqual(harness.startListenerDispose.calledOnce, true);
        assert.strictEqual(harness.terminateListenerDispose.calledOnce, true);
        assert.strictEqual(harness.trackerDispose.calledOnce, true);
        assert.strictEqual(harness.stopDebugging.callCount, 3);
    });

    test('finishes failed proof cleanup when an adapter never acknowledges stop', () => withScopedFakeTimers(async clock => {
        const harness = createBlazorProofHarness(sandbox, { breakpointResponseSuccess: false });
        harness.stopDebugging.callsFake(() => new Promise<void>(() => undefined));
        let failure: Error | undefined;
        const completion = captureError(() => dispatchControlCommand(
            harness.command,
            harness.repository,
            harness.launchService,
            harness.provider,
            harness.terminalProvider)).then(error => { failure = error; });

        await clock.tickAsync(2100);

        assert.ok(failure, 'the bridge must respond even when adapter cleanup hangs');
        assert.match(failure.message, /setBreakpoints/);
        assert.strictEqual(harness.stopDebugging.callCount, 3);
        assert.strictEqual(harness.startListenerDispose.calledOnce, true);
        assert.strictEqual(harness.terminateListenerDispose.calledOnce, true);
        assert.strictEqual(harness.trackerDispose.calledOnce, true);
        await completion;
    }));

    test('requires a breakpoint stopped event with a stack frame at the requested source and line', async () => {
        const harness = createBlazorProofHarness(sandbox, { stackSourcePath: '/repo/client/Pages/Other.razor' });

        const error = await captureError(() => dispatchControlCommand(
            harness.command,
            harness.repository,
            harness.launchService,
            harness.provider,
            harness.terminalProvider));

        assert.match(error.message, /managed breakpoint/);
        assert.match(error.message, /"reason": "breakpoint"/);
        assert.match(error.message, /Other\.razor/);
        assert.strictEqual(harness.breakpoints.length, 0);
        assert.strictEqual(harness.stopDebugging.callCount, 3);
    });
    for (const sessionKind of ['AppHost', 'child'] as const) {
        test(`fails the AppHost/resource proof immediately when the ${sessionKind} session terminates`, async () => {
            const harness = createAppHostAndResourceProofHarness(sandbox, runRoot);
            const compileError = "Program.cs(2,15): error CS0103: The name 'DistributedApplication' does not exist in the current context";
            try {
                harness.launch.callsFake(async () => {
                    const session = sessionKind === 'AppHost' ? harness.appHostSession : harness.childSession;
                    harness.startSession(session).onDidSendMessage?.({
                        type: 'event', event: 'output',
                        body: { output: compileError },
                    });
                    harness.terminateSession(session);
                });
                const error = await captureError(harness.run);
                assert.match(error.message, /terminated while waiting for breakpoint/);
                assert.match(error.message, /"terminatedSessions"/);
                const diagnosticsMarker = '\nDiagnostics:\n';
                const diagnostics = JSON.parse(error.message.slice(error.message.indexOf(diagnosticsMarker) + diagnosticsMarker.length)) as { outputEvents: { output: string }[] };
                assert.deepStrictEqual(
                    diagnostics.outputEvents.map(event => event.output),
                    // The Aspire (AppHost) session's own output is captured, tagged by source and redacted, in
                    // debugConsoleOutputs rather than in proof diagnostics.
                    sessionKind === 'AppHost' ? [] : [compileError]);
                harness.assertCleanedUp();
            }
            finally {
                harness.provider.dispose();
            }
        });
    }

    for (const command of ['launch', 'attach']) {
        test(`fails the AppHost/resource proof immediately on a rejected ${command} before the session starts`, async () => {
            const harness = createAppHostAndResourceProofHarness(sandbox, runRoot);
            try {
                harness.launch.callsFake(async () => {
                    harness.trackSession(harness.childSession).onDidSendMessage?.({
                        type: 'response', command, success: false, message: 'AppHost build failed',
                    });
                });
                const error = await captureError(harness.run);
                assert.ok(error.message.includes(`${command} failed`));
                assert.match(error.message, /AppHost build failed/);
                harness.assertCleanedUp();
            }
            finally {
                harness.provider.dispose();
            }
        });
    }

    test('fails the AppHost/resource proof during endpoint discovery when the AppHost exits', async () => {
        const harness = createAppHostAndResourceProofHarness(sandbox, runRoot);
        try {
            harness.launch.callsFake(async () => harness.hitAppHostBreakpoint());
            harness.appHostSession.customRequest = async request => {
                if (request === 'stackTrace') {
                    return { stackFrames: [{ source: { path: harness.command.appHostSourcePath }, line: 1 }] };
                }
                harness.terminateSession(harness.appHostSession);
                return {};
            };
            const error = await captureError(harness.run);
            assert.match(error.message, /terminated while waiting for an HTTP endpoint/);
            harness.assertCleanedUp();
        }
        finally {
            harness.provider.dispose();
        }
    });

    test('completes the AppHost/resource proof despite unrelated session failures and termination', async () => {
        const harness = createAppHostAndResourceProofHarness(sandbox, runRoot);
        try {
            const unrelated = createDebugSession('unrelated', 'coreclr', 'Other AppHost', { program: path.join(runRoot, 'Other.csproj') });
            harness.launch.callsFake(async () => {
                harness.startSession(unrelated).onDidSendMessage?.({
                    type: 'response', command: 'launch', success: false, message: 'Unrelated failure',
                });
                harness.terminateSession(unrelated);
                harness.hitAppHostBreakpoint();
                harness.startSession(harness.childSession).onDidSendMessage?.({
                    type: 'event', event: 'stopped', body: { reason: 'breakpoint', threadId: 2 },
                });
            });
            harness.childSession.customRequest = async request => request === 'stackTrace'
                ? { stackFrames: [{ source: { path: harness.command.resourceSourcePath }, line: 1 }] } : {};
            sandbox.stub(harness.provider, 'findEndpointElement').returns(new EndpointUrlItem('http://localhost:12345', 'HTTP'));
            sandbox.stub(globalThis, 'fetch').resolves(new Response());
            fs.writeFileSync(harness.command.appHostSourcePath, 'AppHost breakpoint');
            fs.writeFileSync(harness.command.resourceSourcePath, 'Resource breakpoint');
            const proof = await harness.run() as { proof: string };
            assert.strictEqual(proof.proof, 'aspire-apphost-and-resource-debug-breakpoints-hit');
            harness.assertCleanedUp();
        }
        finally {
            harness.provider.dispose();
        }
    });
});

suite('E2E proof debug adapter output capture', () => {
    test('redacts each debug session and category as a separate stream and skips the Aspire session', () => {
        const redactor = new DashboardLoginTokenStreamRedactor();
        const coreclr = { id: 'coreclr-1', type: 'coreclr' };

        assert.deepStrictEqual(
            [
                captureDebugAdapterOutput(coreclr, { category: 'stdout', output: 'Login to the dashboard at https://localhost:17410/login?t=' }, redactor),
                captureDebugAdapterOutput(coreclr, { category: 'console', output: 'Loaded module\n' }, redactor),
                captureDebugAdapterOutput({ id: 'aspire-1', type: 'aspire' }, { category: 'stdout', output: 'Dashboard: https://localhost:17410/login?t=0123456789abcdef\n' }, redactor),
                captureDebugAdapterOutput(coreclr, { category: 'stdout', output: '0123456789abcdef\n' }, redactor),
            ],
            [
                { sessionId: 'coreclr-1', sessionType: 'coreclr', output: 'Login to the dashboard at https://localhost:17410/login?t=' },
                { sessionId: 'coreclr-1', sessionType: 'coreclr', output: 'Loaded module\n' },
                undefined,
                { sessionId: 'coreclr-1', sessionType: 'coreclr', output: '<redacted>\n' },
            ]);
    });

    test('trims captured output only after redacting it', () => {
        assert.deepStrictEqual(
            captureDebugAdapterOutput(
                { id: 'coreclr-1', type: 'coreclr' },
                { output: 'Login to the dashboard at https://localhost:17410/login?t=0123456789abcdef\n' },
                new DashboardLoginTokenStreamRedactor(),
                16),
            { sessionId: 'coreclr-1', sessionType: 'coreclr', output: 'in?t=<redacted>\n' });
    });
});

function createAppHostAndResourceProofHarness(sandbox: sinon.SinonSandbox, workspaceRoot: string) {
    const appHostPath = path.join(workspaceRoot, 'AppHost.csproj');
    const command: Extract<AspireExtensionE2EControlCommand, { name: 'proveAppHostAndResourceDebugging' }> = {
        name: 'proveAppHostAndResourceDebugging',
        appHostPath,
        appHostSourcePath: path.join(workspaceRoot, 'Program.cs'),
        appHostBreakpointLine: 0,
        resourceName: 'functions',
        resourceSourcePath: path.join(workspaceRoot, 'index.js'),
        resourceBreakpointLine: 0,
        timeoutMs: 300000,
    };
    const repository = createRepository([appHostPath], appHostPath);
    const launchService = createLaunchService();
    const terminalProvider = {} as AspireTerminalProvider;
    const provider = new AspireAppHostTreeProvider(repository, terminalProvider, launchService, createResourceDebugger());
    const aspireContext = new AspireExtensionContext();
    const proofSession = sandbox.createStubInstance(AspireDebugSession);
    sandbox.stub(proofSession, 'startupCompleted').get(() => true);
    sandbox.stub(proofSession, 'appHostPath').get(() => appHostPath);
    sandbox.stub(aspireContext, 'aspireDebugSessions').get(() => [proofSession]);
    const disposals = [sandbox.spy(), sandbox.spy(), sandbox.spy()];
    let startListener: ((session: vscode.DebugSession) => unknown) | undefined;
    let terminateListener: ((session: vscode.DebugSession) => unknown) | undefined;
    let trackerFactory: vscode.DebugAdapterTrackerFactory | undefined;
    const breakpoints: vscode.Breakpoint[] = [];
    sandbox.stub(vscode.workspace, 'workspaceFolders').value([createWorkspaceFolder('repo', workspaceRoot)]);
    sandbox.stub(vscode.debug, 'onDidStartDebugSession').callsFake(listener => {
        startListener = listener;
        return { dispose: disposals[0] };
    });
    sandbox.stub(vscode.debug, 'onDidTerminateDebugSession').callsFake(listener => {
        terminateListener = listener;
        return { dispose: disposals[1] };
    });
    sandbox.stub(vscode.debug, 'registerDebugAdapterTrackerFactory').callsFake((_type, factory) => {
        trackerFactory = factory;
        return { dispose: disposals[2] };
    });
    sandbox.stub(vscode.debug, 'addBreakpoints').callsFake(added => breakpoints.push(...added));
    sandbox.stub(vscode.debug, 'removeBreakpoints').callsFake(removed => {
        for (const breakpoint of removed) {
            breakpoints.splice(breakpoints.indexOf(breakpoint), 1);
        }
    });
    const stopDebugging = sandbox.stub(vscode.debug, 'stopDebugging').resolves();
    const launch = sandbox.stub(vscode.commands, 'executeCommand').resolves();
    const appHostSession = createDebugSession('apphost', 'aspire', 'AppHost', { program: appHostPath });
    const childSession = createDebugSession('child', 'coreclr', 'AppHost child', {}, appHostSession);
    appHostSession.customRequest = async request => request === 'stackTrace'
        ? { stackFrames: [{ source: { path: command.appHostSourcePath }, line: 1 }] } : {};
    const trackSession = (session: vscode.DebugSession) => {
        const tracker = trackerFactory?.createDebugAdapterTracker(session);
        assert.ok(tracker && !('then' in tracker));
        return tracker;
    };
    const startSession = (session: vscode.DebugSession) => {
        const tracker = trackSession(session);
        startListener?.(session);
        return tracker;
    };
    return {
        command, provider, launch, appHostSession, childSession, trackSession, startSession,
        terminateSession: (session: vscode.DebugSession) => terminateListener?.(session),
        hitAppHostBreakpoint: () => startSession(appHostSession).onDidSendMessage?.({
            type: 'event', event: 'stopped', body: { reason: 'breakpoint', threadId: 1 },
        }),
        run: () => executeE2eControlCommand(
            {} as vscode.ExtensionContext,
            aspireContext,
            repository, launchService, provider, terminalProvider,
            { hasSnapshot: false }, {}, new Map(), command, () => { }),
        assertCleanedUp: () => {
            assert.strictEqual(breakpoints.length, 0);
            disposals.forEach(dispose => sinon.assert.calledOnce(dispose));
            sinon.assert.calledOnce(stopDebugging);
        },
    };
}

function createRepository(candidatePaths: readonly string[], selectedPath?: string): AppHostDataRepository {
    const onDidChangeData: vscode.Event<void> = () => ({ dispose: () => { } });
    return {
        viewMode: 'workspace' as ViewMode,
        appHosts: [],
        workspaceResources: [],
        workspaceAppHostPath: selectedPath,
        workspaceAppHostCandidatePaths: candidatePaths,
        workspaceAppHostName: undefined,
        workspaceAppHostDescription: undefined,
        onDidChangeData,
    } as unknown as AppHostDataRepository;
}

function captureRegisteredTreeCommands(
    sandbox: sinon.SinonSandbox,
    provider: AspireAppHostTreeProvider,
    repository: AppHostDataRepository,
): ReadonlyMap<string, (...args: unknown[]) => Promise<unknown>> {
    const commands = new Map<string, (...args: unknown[]) => Promise<unknown>>();
    sandbox.stub(vscode.commands, 'registerCommand').callsFake((commandId, callback) => {
        commands.set(commandId, callback as (...args: unknown[]) => Promise<unknown>);
        return { dispose: () => { } };
    });
    registerTreeViewCommands(provider, repository);

    return commands;
}

async function dispatchControlCommand(
    command: AspireExtensionE2EControlCommand,
    repository: AppHostDataRepository,
    launchService: AppHostLaunchService,
    provider: AspireAppHostTreeProvider,
    terminalProvider: AspireTerminalProvider,
    markStarted: () => void = () => { },
): Promise<unknown> {
    return await executeE2eControlCommand(
        { logUri: vscode.Uri.file('/repo/logs') } as vscode.ExtensionContext,
        {} as AspireExtensionContext,
        repository,
        launchService,
        provider,
        terminalProvider,
        { hasSnapshot: false },
        {},
        new Map(),
        command,
        markStarted);
}

interface BlazorProofHarnessOptions {
    closeMode?: 'explicit' | 'natural';
    breakpointResponseSuccess?: boolean;
    expectedBrowser?: 'edge' | 'chrome';
    stackSourcePath?: string;
    managedTopology?: 'child' | 'sibling' | 'detached';
    rootType?: 'chrome' | 'pwa-chrome';
    breakpointLine?: number;
    browserLaunchFailure?: boolean;
    beforeBrowserLaunch?: (configuration: vscode.DebugConfiguration) => void;
}

function createBlazorProofHarness(sandbox: sinon.SinonSandbox, options: BlazorProofHarnessOptions = {}) {
    const workspaceRoot = '/repo';
    const appHostPath = '/repo/AppHost/AppHost.csproj';
    const clientProjectPath = '/repo/client/Client.csproj';
    const sourcePath = '/repo/client/Pages/Counter.razor';
    const breakpointLine = options.breakpointLine ?? 12;
    const repository = createRepository([appHostPath], appHostPath);
    const launchService = createLaunchService();
    const terminalProvider = {} as AspireTerminalProvider;
    const startListenerDispose = sandbox.spy();
    const terminateListenerDispose = sandbox.spy();
    const trackerDispose = sandbox.spy();
    const configurationDispose = sandbox.spy();
    const cdpSocket = Object.assign(new EventEmitter(), {
        readyState: WebSocket.CONNECTING as number,
        send: sandbox.stub(),
        terminate: sandbox.stub(),
    });
    const createCdpSocket = sandbox.stub(WebSocket, 'WebSocket').callsFake(() => {
        void Promise.resolve().then(() => {
            cdpSocket.readyState = WebSocket.OPEN;
            cdpSocket.emit('open');
        });
        return cdpSocket as unknown as WebSocket;
    });
    Object.assign(createCdpSocket, {
        CONNECTING: WebSocket.CONNECTING,
        OPEN: WebSocket.OPEN,
        CLOSING: WebSocket.CLOSING,
        CLOSED: WebSocket.CLOSED,
    });
    cdpSocket.terminate.callsFake(() => {
        const connecting = cdpSocket.readyState === WebSocket.CONNECTING;
        cdpSocket.readyState = WebSocket.CLOSED;
        void Promise.resolve().then(() => {
            if (connecting) {
                cdpSocket.emit('error', new Error('WebSocket was closed before the connection was established'));
            }
            cdpSocket.emit('close');
        });
    });
    let configurationProvider: vscode.DebugConfigurationProvider | undefined;
    const continueRequests: unknown[] = [];
    let managedPaused = false;
    const breakpoints: vscode.Breakpoint[] = [{ enabled: true } as vscode.Breakpoint];
    const executedResourceCommands: string[] = [];
    const browserEvaluateExpressions: string[] = [];
    const expectedBrowser = options.expectedBrowser ?? 'edge';
    const activeSessions = new Map<string, vscode.DebugSession>();
    let startListener: ((session: vscode.DebugSession) => unknown) | undefined;
    let terminateListener: ((session: vscode.DebugSession) => unknown) | undefined;
    let trackerFactory: vscode.DebugAdapterTrackerFactory | undefined;
    let browserCommandState = 'Enabled';

    sandbox.stub(vscode.workspace, 'workspaceFolders').value([createWorkspaceFolder('repo', workspaceRoot)]);
    sandbox.stub(vscode.debug, 'breakpoints').get(() => breakpoints);
    sandbox.stub(vscode.debug, 'addBreakpoints').callsFake(added => breakpoints.push(...added));
    sandbox.stub(vscode.debug, 'removeBreakpoints').callsFake(removed => {
        for (const breakpoint of removed) {
            const index = breakpoints.indexOf(breakpoint);
            if (index >= 0) {
                breakpoints.splice(index, 1);
            }
        }
    });
    sandbox.stub(vscode.debug, 'onDidStartDebugSession').callsFake(listener => {
        startListener = listener;
        return { dispose: startListenerDispose };
    });
    sandbox.stub(vscode.debug, 'onDidTerminateDebugSession').callsFake(listener => {
        terminateListener = listener;
        return { dispose: terminateListenerDispose };
    });
    sandbox.stub(vscode.debug, 'registerDebugAdapterTrackerFactory').callsFake((_type, factory) => {
        trackerFactory = factory;
        return { dispose: trackerDispose };
    });
    sandbox.stub(vscode.debug, 'registerDebugConfigurationProvider').callsFake((_type, provider) => {
        configurationProvider = provider;
        return { dispose: configurationDispose };
    });

    const terminateSession = (sessionId: string) => {
        const session = activeSessions.get(sessionId);
        if (session) {
            activeSessions.delete(session.id);
            terminateListener?.(session);
        }
    };
    const terminateAllSessions = () => {
        for (const sessionId of [...activeSessions.keys()]) {
            terminateSession(sessionId);
        }
        browserCommandState = 'Enabled';
    };
    cdpSocket.send.callsFake((data: string) => {
        assert.strictEqual(managedPaused, false, 'Resume managed execution before closing the browser page.');
        const request = JSON.parse(data);
        assert.deepStrictEqual(request, { id: 1, method: 'Page.close', params: {} });
        void Promise.resolve().then(() => {
            terminateAllSessions();
            cdpSocket.emit('message', Buffer.from(JSON.stringify({ id: request.id, result: {} })));
        });
    });

    const compoundSession = createDebugSession('compound', 'compound', 'Blazor compound', {
        type: 'compound',
        request: 'launch',
    });
    const rootType = options.rootType ?? 'blazorwasm';
    const rootSession = createDebugSession('root', rootType, 'Debug client', {
        type: rootType,
        request: 'attach',
        browser: expectedBrowser,
        projectPath: clientProjectPath,
        resourceType: 'browser',
    }, options.managedTopology === 'sibling' ? compoundSession : undefined);
    const managedType = options.managedTopology === 'detached' || options.rootType !== undefined ? 'monovsdbg_wasm' : 'coreclr';
    const managedSession = createDebugSession('managed', managedType, 'Managed client', {
        type: managedType,
        request: 'attach',
        monoDebuggerOptions: { platform: 'browser' },
    }, options.managedTopology === 'detached' ? undefined : options.managedTopology === 'sibling' ? compoundSession : rootSession);
    managedSession.customRequest = sandbox.stub().callsFake(async (request: string, args?: unknown) => {
        if (request === 'continue') {
            continueRequests.push(args);
            managedPaused = false;
        }
        if (request === 'stackTrace') {
            return {
                stackFrames: [{
                    id: 1,
                    name: 'IncrementCount',
                    source: { path: options.stackSourcePath ?? sourcePath },
                    line: breakpointLine + 1,
                    column: 1,
                }],
            };
        }
        return {};
    });

    const browserSession = createDebugSession('browser', expectedBrowser === 'edge' ? 'pwa-msedge' : 'pwa-chrome', 'Browser', {
        type: expectedBrowser === 'edge' ? 'pwa-msedge' : 'pwa-chrome',
        request: 'launch',
    }, rootSession);
    browserSession.customRequest = sandbox.stub().callsFake(async (request: string, args?: { expression?: string }) => {
        if (request !== 'evaluate') {
            return {};
        }

        const expression = args?.expression ?? '';
        browserEvaluateExpressions.push(expression);
        if (expression.includes("document.querySelector('button.btn-primary')?.click()")) {
            assert.ok(expression.startsWith('setTimeout('), 'The click must not pause managed execution inside evaluate.');
            managedPaused = true;
            const tracker = trackerFactory?.createDebugAdapterTracker(managedSession) as vscode.DebugAdapterTracker | undefined;
            tracker?.onDidSendMessage?.({
                type: 'event',
                event: 'output',
                body: { output: 'Managed breakpoint reached.' },
            });
            tracker?.onDidSendMessage?.({
                type: 'event',
                event: 'stopped',
                body: { reason: 'breakpoint', threadId: 42 },
            });
        }
        return expression.includes('document.readyState')
            ? { result: 'true', variablesReference: 0 }
            : { result: '', variablesReference: 0 };
    });

    const startSession = (session: vscode.DebugSession) => {
        activeSessions.set(session.id, session);
        startListener?.(session);
    };
    const emitAdapterStartup = (session: vscode.DebugSession) => {
        const tracker = trackerFactory?.createDebugAdapterTracker(session) as vscode.DebugAdapterTracker | undefined;
        tracker?.onWillReceiveMessage?.({
            seq: 1,
            type: 'request',
            command: session.type === 'blazorwasm' ? 'attach' : 'launch',
            arguments: session.configuration,
        });
        if (session === managedSession) {
            tracker?.onWillReceiveMessage?.({
                seq: 2,
                type: 'request',
                command: 'setBreakpoints',
                arguments: {
                    source: { path: sourcePath },
                    breakpoints: [{ line: breakpointLine + 1 }],
                },
            });
            tracker?.onDidSendMessage?.({
                seq: 3,
                request_seq: 2,
                type: 'response',
                command: 'setBreakpoints',
                success: options.breakpointResponseSuccess ?? true,
                body: {
                    breakpoints: [{
                        verified: options.breakpointResponseSuccess ?? true,
                        line: breakpointLine + 1,
                        source: { path: sourcePath },
                    }],
                },
            });
        }
    };

    const provider = {
        findResourceCommandElement: ({ commandName }: { commandName: string }) => ({
            commandName,
            commandJson: {
                description: null,
                state: commandName === 'debug-in-browser' ? browserCommandState : 'Enabled',
                visibility: 'UI',
            },
            resourceItem: {
                resource: { name: 'client' },
                appHostPath,
            },
        }),
    } as unknown as AspireAppHostTreeProvider;

    const executeCommand = sandbox.stub(vscode.commands, 'executeCommand').callsFake(async (commandId: string, element?: { commandName?: string } | string) => {
        if (commandId === 'extension.js-debug.requestCDPProxy') {
            assert.strictEqual(element, browserSession.id);
            assert.strictEqual(managedPaused, false);
            return { host: '127.0.0.1', port: 9222, path: '/random-proxy-path' };
        }
        assert.strictEqual(commandId, 'aspire-vscode.executeResourceCommandItem');
        const commandName = typeof element === 'object' ? element.commandName ?? '' : '';
        executedResourceCommands.push(commandName);
        if (commandName === 'debug-in-browser') {
            browserCommandState = 'Disabled';
            await configurationProvider?.resolveDebugConfiguration?.(
                createWorkspaceFolder('repo', workspaceRoot), rootSession.configuration);
            options.beforeBrowserLaunch?.(rootSession.configuration);
            for (const session of [rootSession, browserSession, managedSession]) {
                if (session === browserSession && options.browserLaunchFailure) {
                    continue;
                }
                emitAdapterStartup(session);
                startSession(session);
                if (session === rootSession && options.browserLaunchFailure) {
                    const tracker = trackerFactory?.createDebugAdapterTracker(session) as vscode.DebugAdapterTracker | undefined;
                    tracker?.onDidSendMessage?.({
                        type: 'response',
                        command: 'launch',
                        success: false,
                        body: { error: { format: 'Unable to launch browser: Could not attach to main target' } },
                    });
                }
            }
        }
        else if (commandName === 'stop-browser-debug') {
            terminateAllSessions();
        }
    });
    const stopDebugging = sandbox.stub(vscode.debug, 'stopDebugging').callsFake(async (session?: vscode.DebugSession) => {
        if (session) {
            terminateSession(session.id);
        }
    });

    return {
        command: {
            name: 'proveBlazorWasmDebugging',
            appHostPath,
            resourceName: 'client',
            sourcePath,
            breakpointLine,
            requestPath: 'counter',
            expectedBrowser,
            closeMode: options.closeMode ?? 'explicit',
            timeoutMs: 1000,
        } as const,
        repository,
        launchService,
        provider,
        terminalProvider,
        clientProjectPath,
        sourcePath,
        breakpoints,
        executedResourceCommands,
        browserEvaluateExpressions,
        startListenerDispose,
        terminateListenerDispose,
        trackerDispose,
        configurationDispose,
        tracedConfiguration: rootSession.configuration,
        continueRequests,
        executeCommand,
        stopDebugging,
        cdpSocket,
        createCdpSocket,
        terminateSession,
        terminateAllSessions,
        setBrowserCommandState: (state: string) => { browserCommandState = state; },
    };
}

function createDebugSession(
    id: string,
    type: string,
    name: string,
    configuration: Record<string, unknown>,
    parentSession?: vscode.DebugSession,
): vscode.DebugSession {
    return {
        id,
        type,
        name,
        configuration: configuration as vscode.DebugConfiguration,
        parentSession,
        workspaceFolder: undefined,
        customRequest: async () => ({}),
        getDebugProtocolBreakpoint: async () => undefined,
    } as unknown as vscode.DebugSession;
}

async function captureError(action: () => Promise<unknown>): Promise<Error> {
    try {
        await action();
    }
    catch (error) {
        assert.ok(error instanceof Error);
        return error;
    }

    assert.fail('Expected the action to fail.');
}
