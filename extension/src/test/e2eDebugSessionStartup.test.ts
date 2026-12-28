import * as assert from 'assert';
import fs from 'fs';
import * as os from 'os';
import * as path from 'path';
import * as sinon from 'sinon';
import { formatRecentDebugConsoleOutput, waitForDebugSessionStartup, waitForExtensionState } from '../test-e2e/helpers/assertions';
import { appendDebugConsoleOutput, createDebugConsoleCaptureState } from '../testing/e2eStateFileBridge';
import type { AspireAppHostState, AspireDebugConsoleOutputSource, AspireDebugSessionState, AspireExtensionE2EDebugConsoleOutput, AspireExtensionE2EStateFile, AspireResourceState } from '../types/extensionApi';

suite('E2E debug AppHost startup wait', () => {
    const environmentNames = [
        'ASPIRE_EXTENSION_E2E_STATE_FILE',
        'ASPIRE_EXTENSION_E2E_PRIMARY_APPHOST',
        'ASPIRE_EXTENSION_E2E_RUN_ID',
    ] as const;
    const loginUrl = 'https://localhost:17410/login?t=0123456789abcdef';
    let directory: string;
    let statePath: string;
    let previousEnvironment: Record<string, string | undefined>;
    let snapshot: AspireExtensionE2EStateFile;
    let appHostPath: string;

    setup(() => {
        previousEnvironment = Object.fromEntries(environmentNames.map(name => [name, process.env[name]]));
        directory = fs.mkdtempSync(path.join(fs.realpathSync(os.tmpdir()), 'aspire-e2e-debug-startup-'));
        statePath = path.join(directory, 'state.json');
        appHostPath = path.join(directory, 'AppHost.csproj');
        process.env.ASPIRE_EXTENSION_E2E_STATE_FILE = statePath;
        process.env.ASPIRE_EXTENSION_E2E_PRIMARY_APPHOST = appHostPath;
        process.env.ASPIRE_EXTENSION_E2E_RUN_ID = 'debug-startup';
        snapshot = {
            extensionHostSessionId: 'debug-startup',
            updatedAt: '2026-01-01T00:00:00Z',
            runId: 'debug-startup',
            state: {
                viewMode: 'workspace',
                isRepositoryLoading: false,
                isWorkspaceAppHostDiscoveryComplete: true,
                hasError: false,
                errorMessage: undefined,
                workspaceAppHost: undefined,
                workspaceAppHostName: 'AppHost',
                workspaceAppHostPath: appHostPath,
                workspaceAppHostCandidatePaths: [appHostPath],
                workspaceAppHostDescription: undefined,
                workspaceResources: [],
                appHosts: [],
                launchingPaths: [],
                stoppingPaths: [],
                debugSessions: [],
            },
            commandInvocations: [],
            terminalCommands: [],
            debugLaunches: [],
            debugConsoleOutputs: [],
            stoppingPathEvents: [],
            taskProcessEvents: [],
            browserDebugSessions: [],
        };
    });

    teardown(() => {
        for (const name of environmentNames) {
            const previousValue = previousEnvironment[name];
            if (previousValue === undefined) {
                delete process.env[name];
            }
            else {
                process.env[name] = previousValue;
            }
        }
        fs.rmSync(directory, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
    });

    test('fails fast when the observed debug session ends before startup completes', async () => {
        snapshot.debugLaunches = [launch(1)];
        snapshot.debugConsoleOutputs = [{
            sequence: 1,
            debugSessionId: 'session-1',
            appHostPath,
            source: 'appHost',
            category: 'stderr',
            output: 'Unhandled exception. System.IO.InvalidDataException: Service aspire-dashboard-otlp-grpc should have valid address at this point\n',
        }];
        writeState([startingSession()]);

        // The waiter reads its first snapshot synchronously before yielding to its polling delay.
        const pending = waitForDebugSessionStartup(appHostPath, 600000);
        writeState([]);

        await assert.rejects(pending, (error: Error) => {
            assert.ok(error.message.startsWith('Stopped waiting for debug AppHost startup after '), error.message);
            assert.ok(error.message.includes(`The debug session for AppHost '${appHostPath}' ended before startup completed.`), error.message);
            assert.ok(error.message.includes('[stderr] Unhandled exception. System.IO.InvalidDataException'), error.message);
            return true;
        });
    });

    test('keeps waiting when the AppHost is still launching after its session ends', async () => {
        snapshot.debugLaunches = [launch(1)];
        writeState([startingSession()]);

        const pending = waitForDebugSessionStartup(appHostPath, 1000);
        snapshot.state.launchingPaths = [appHostPath];
        writeState([]);

        await assertTimesOut(pending);
    });

    test('fails fast when the launching flag clears after the observed session ended', async () => {
        snapshot.debugLaunches = [launch(1)];
        writeState([startingSession()]);
        // Serve one snapshot per poll so the waiter deterministically sees the session, then the session gone while
        // the AppHost is still launching, then the launching flag cleared without a newer launch.
        const snapshots = [
            serialize([startingSession()], []),
            serialize([], [appHostPath]),
            serialize([], []),
        ];
        let reads = 0;
        const readFileSync = fs.readFileSync;
        const stub = sinon.stub(fs, 'readFileSync').callsFake(((file: fs.PathOrFileDescriptor, options?: unknown) =>
            file === statePath
                ? snapshots[Math.min(reads++, snapshots.length - 1)]
                : readFileSync(file, options as BufferEncoding)) as typeof fs.readFileSync);

        try {
            await assert.rejects(waitForDebugSessionStartup(appHostPath, 600000), (error: Error) => {
                assert.ok(error.message.includes(`The debug session for AppHost '${appHostPath}' ended before startup completed.`), error.message);
                return true;
            });
        }
        finally {
            stub.restore();
        }

        assert.strictEqual(reads, snapshots.length);
    });

    test('keeps waiting when a newer launch replaced the ended session', async () => {
        snapshot.debugLaunches = [launch(1)];
        writeState([startingSession()]);

        const pending = waitForDebugSessionStartup(appHostPath, 1000);
        snapshot.debugLaunches = [launch(1), launch(2)];
        writeState([]);

        await assertTimesOut(pending);
    });

    test('keeps waiting for a debug session that has not appeared yet', async () => {
        writeState([]);

        await assertTimesOut(waitForDebugSessionStartup(appHostPath, 1000));
    });

    test('resolves once the debug session completes startup', async () => {
        writeState([startingSession()]);

        const pending = waitForDebugSessionStartup(appHostPath, 5000);
        writeState([{ ...startingSession(), startupCompleted: true }]);

        const file = await pending;
        assert.strictEqual(file.state.debugSessions[0].startupCompleted, true);
    });

    test('formats recent AppHost output without the dashboard login token', () => {
        snapshot.debugConsoleOutputs = [
            { sequence: 1, debugSessionId: 'session-1', appHostPath, source: 'appHost', category: 'stdout', output: 'Dashboard: \n' },
            { sequence: 2, debugSessionId: 'session-1', appHostPath, source: 'appHost', category: 'stdout', output: 'https://localhost:17410/login?t=0123456789abcdef\n' },
            { sequence: 3, debugSessionId: 'session-1', appHostPath, source: 'appHost', category: 'stderr', output: 'Program.cs(1,8): error CS1029: #error: probe\n' },
        ];

        assert.strictEqual(
            formatRecentDebugConsoleOutput(snapshot, appHostPath),
            '[stdout] Dashboard:\n[stdout] https://localhost:17410/login?t=<redacted>\n[stderr] Program.cs(1,8): error CS1029: #error: probe');
    });

    test('rebuilds a line split across output events with other sources and streams in between', () => {
        snapshot.debugConsoleOutputs = [
            { sequence: 1, debugSessionId: 'session-1', appHostPath, source: 'appHostAdapter', category: 'stdout', output: 'Login: https://localhost:17410/login?t=' },
            { sequence: 2, debugSessionId: 'session-1', appHostPath, source: 'cli', category: 'stdout', output: 'AppHost started\n' },
            { sequence: 3, debugSessionId: 'session-1', appHostPath, source: 'appHostAdapter', category: 'stderr', output: 'warn: unrelated\n' },
            { sequence: 4, debugSessionId: 'session-2', appHostPath, source: 'appHostAdapter', category: 'stdout', output: 'other session\n' },
            { sequence: 5, debugSessionId: 'session-1', appHostPath, source: 'appHostAdapter', category: 'stdout', output: '0123', startsMidLine: true },
            { sequence: 6, debugSessionId: 'session-1', appHostPath, source: 'appHostAdapter', category: 'stdout', output: '456789abcdef\nNext line\n', startsMidLine: true },
        ];

        assert.strictEqual(
            formatRecentDebugConsoleOutput(snapshot, appHostPath),
            '[stdout] AppHost started\n[stderr] warn: unrelated\n[stdout] other session\n[stdout] Login: https://localhost:17410/login?t=<redacted>\n[stdout] Next line');
    });

    test('truncates recent AppHost output by line after redacting a split dashboard login token', () => {
        snapshot.debugConsoleOutputs = [
            { sequence: 1, debugSessionId: 'session-1', appHostPath, source: 'appHostAdapter', category: 'stdout', output: 'https://localhost:17410/login?t=' },
            { sequence: 2, debugSessionId: 'session-1', appHostPath, source: 'appHostAdapter', category: 'stdout', output: '0123456789abcdef\n', startsMidLine: true },
            { sequence: 3, debugSessionId: 'session-1', appHostPath, source: 'appHostAdapter', category: 'stdout', output: 'Last line\n' },
        ];

        assert.strictEqual(
            formatRecentDebugConsoleOutput(snapshot, appHostPath, 2),
            '[stdout] https://localhost:17410/login?t=<redacted>\n[stdout] Last line');
    });

    test('replaces the tail of a line whose start was evicted with a marker', () => {
        snapshot.debugConsoleOutputs = [
            { sequence: 41, debugSessionId: 'session-1', appHostPath, source: 'appHostAdapter', category: 'stdout', output: '<redacted>', startsMidLine: true },
            { sequence: 42, debugSessionId: 'session-1', appHostPath, source: 'appHostAdapter', category: 'stderr', output: 'warn: unrelated\n' },
            { sequence: 43, debugSessionId: 'session-1', appHostPath, source: 'appHostAdapter', category: 'stdout', output: '', startsMidLine: true },
            { sequence: 44, debugSessionId: 'session-1', appHostPath, source: 'appHostAdapter', category: 'stdout', output: '\nNext line\n', startsMidLine: true },
        ];

        assert.strictEqual(
            formatRecentDebugConsoleOutput(snapshot, appHostPath),
            '[stdout] <truncated>\n[stderr] warn: unrelated\n[stdout] Next line');
    });

    test('redacts a dashboard login token when it is captured, including after its URL prefix is evicted', () => {
        const outputs: AspireExtensionE2EDebugConsoleOutput[] = [];
        const captureState = createDebugConsoleCaptureState();
        let sequence = 0;
        const append = (debugSessionId: string, source: AspireDebugConsoleOutputSource, output: string) => appendDebugConsoleOutput(
            outputs,
            captureState,
            { debugSessionId, appHostPath, source, category: 'stdout', output },
            ++sequence);
        append('session-1', 'appHostAdapter', 'Login: https://localhost:17410/login?t=');
        append('session-1', 'cli', 'AppHost started\n');
        append('session-1', 'appHostAdapter', '0123456789abcdef\n');
        append('session-1', 'appHostAdapter', 'Next line\n');
        for (let index = 0; index < 497; index++) {
            append('session-2', 'cli', `noise ${index}\n`);
        }
        snapshot.debugConsoleOutputs = outputs;

        assert.strictEqual(outputs.length, 500);
        assert.deepStrictEqual(
            outputs.slice(0, 3).map(output => ({ sequence: output.sequence, source: output.source, output: output.output, startsMidLine: output.startsMidLine })),
            [
                { sequence: 2, source: 'cli', output: 'AppHost started\n', startsMidLine: undefined },
                { sequence: 3, source: 'appHostAdapter', output: '<redacted>\n', startsMidLine: true },
                { sequence: 4, source: 'appHostAdapter', output: 'Next line\n', startsMidLine: undefined },
            ]);
        assert.strictEqual(
            formatRecentDebugConsoleOutput(snapshot, appHostPath, outputs.length),
            ['[stdout] AppHost started', '[stdout] <truncated>', '[stdout] Next line', ...Array.from({ length: 497 }, (_, index) => `[stdout] noise ${index}`)].join('\n'));
    });

    test('keeps dashboard login tokens out of the state in a timeout message', async () => {
        writeStateFile(createStateWithDashboardUrls(loginUrl, loginUrl));

        await assert.rejects(waitForExtensionState(() => false, 'an unreachable state', 300), (error: Error) => {
            assert.ok(error.message.startsWith('Timed out after 300ms waiting for an unreachable state.'), error.message);
            assert.deepStrictEqual(getLastState(error.message), getSanitizedState());
            return true;
        });
    });

    test('keeps dashboard login tokens out of the state in a terminal failure message', async () => {
        writeStateFile(createStateWithDashboardUrls(loginUrl, loginUrl));

        await assert.rejects(waitForExtensionState(() => false, 'an unreachable state', 600000, () => 'the AppHost stopped'), (error: Error) => {
            assert.ok(error.message.startsWith('Stopped waiting for an unreachable state after '), error.message);
            assert.deepStrictEqual(getLastState(error.message), getSanitizedState());
            return true;
        });
    });

    // A state file with every kind of dashboard URL it records, and the same login URL in console and proof output.
    function createStateWithDashboardUrls(dashboardUrl: string, otherUrl: string): AspireExtensionE2EStateFile {
        const resource: AspireResourceState = {
            name: 'api',
            displayName: 'api',
            resourceType: 'Project',
            state: 'Running',
            projectPath: null,
            dashboardUrl,
            urls: [{ name: 'https', displayName: 'https', url: otherUrl, isInternal: false }],
            commands: null,
        };
        const appHost: AspireAppHostState = { appHostPath, appHostPid: 1234, dashboardUrl, resources: [resource] };
        return {
            ...snapshot,
            dashboardUrl,
            state: {
                ...snapshot.state,
                workspaceAppHost: appHost,
                workspaceResources: [resource],
                appHosts: [appHost],
                debugSessions: [{ appHostPath, dashboardUrl, startupCompleted: false }],
            },
            debugConsoleOutputs: [{ sequence: 1, debugSessionId: 'session-1', appHostPath, source: 'cli', category: 'stdout', output: `Dashboard: ${otherUrl}\n` }],
            control: { revision: 1, status: 'applied', result: { outputEvents: [{ sessionId: 'coreclr-1', sessionType: 'coreclr', output: `Login to the dashboard at ${otherUrl}\n` }] } },
        };
    }

    function getSanitizedState(): unknown {
        return JSON.parse(JSON.stringify(createStateWithDashboardUrls('https://localhost:17410', 'https://localhost:17410/login?t=<redacted>')));
    }

    function getLastState(message: string): unknown {
        const marker = '\nLast state: ';
        const index = message.indexOf(marker);
        assert.ok(index >= 0, message);
        return JSON.parse(message.slice(index + marker.length));
    }

    function writeStateFile(state: AspireExtensionE2EStateFile): void {
        fs.writeFileSync(statePath, JSON.stringify(state));
    }

    function startingSession(): AspireDebugSessionState {
        return { appHostPath, dashboardUrl: undefined, startupCompleted: false };
    }

    function launch(sequence: number): AspireExtensionE2EStateFile['debugLaunches'][number] {
        return { sequence, appHostPath, command: 'run', noDebug: false, executionSuppressed: false };
    }

    function serialize(debugSessions: readonly AspireDebugSessionState[], launchingPaths: readonly string[]): string {
        return JSON.stringify({ ...snapshot, state: { ...snapshot.state, debugSessions, launchingPaths } });
    }

    function writeState(debugSessions: readonly AspireDebugSessionState[]): void {
        snapshot.state.debugSessions = debugSessions;
        fs.writeFileSync(statePath, JSON.stringify(snapshot));
    }

    async function assertTimesOut(pending: Promise<unknown>): Promise<void> {
        await assert.rejects(pending, (error: Error) => {
            assert.ok(error.message.startsWith('Timed out after 1000ms waiting for debug AppHost startup.'), error.message);
            return true;
        });
    }
});
