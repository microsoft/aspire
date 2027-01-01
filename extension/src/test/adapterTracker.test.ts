import * as assert from 'assert';
import * as sinon from 'sinon';
import * as vscode from 'vscode';
import { createDebugAdapterTracker } from '../debugger/adapterTracker';
import { sessionEndExitCodeGracePeriodMs } from '../debugger/resourceRunTermination';
import AspireDcpServer from '../dcp/AspireDcpServer';
import { AspireResourceExtendedDebugConfiguration, ServiceLogsNotification, SessionTerminatedNotification } from '../dcp/types';

suite('Debug Adapter Tracker Tests', () => {
    let dcpServer: sinon.SinonStubbedInstance<AspireDcpServer>;
    let debugSession: vscode.DebugSession;
    let registerFactoryStub: sinon.SinonStub;

    setup(() => {
        dcpServer = sinon.createStubInstance(AspireDcpServer);

        // Create a mock debug session with AspireResourceExtendedDebugConfiguration
        debugSession = {
            id: 'test-session-1',
            type: 'coreclr',
            name: 'Test Session',
            workspaceFolder: undefined,
            configuration: {
                runId: 'run-123',
                debugSessionId: 'debug-456',
                type: 'coreclr',
                name: 'Test Debug Config',
                request: 'launch'
            } as AspireResourceExtendedDebugConfiguration,
            customRequest: sinon.stub(),
            getDebugProtocolBreakpoint: sinon.stub()
        };

        // Stub registerDebugAdapterTrackerFactory to record calls and allow .lastCall
        registerFactoryStub = sinon.stub(vscode.debug, 'registerDebugAdapterTrackerFactory').callsFake((_type, factory) => {
            // Return a disposable, as expected by the code under test
            return { dispose: () => {} };
        });
    });

    teardown(() => {
        sinon.restore();
    });

    function createAppHostSession(): vscode.DebugSession {
        return {
            ...debugSession,
            configuration: { ...debugSession.configuration, isApphost: true }
        };
    }

    function createInitializeResponse() {
        return {
            type: 'response',
            seq: 2,
            request_seq: 1,
            success: true,
            command: 'initialize',
            body: { supportsConfigurationDoneRequest: true, supportsRestartRequest: true }
        };
    }

    test('exit code 0 is sent as 0', async () => {
        const disposable = createDebugAdapterTracker(dcpServer as any, 'coreclr');
        const factory = registerFactoryStub.lastCall.args[1];
        const tracker = factory.createDebugAdapterTracker(debugSession);

        // Call onExit with code 0
        tracker.onExit(0);

        // Verify notification was sent with exit code 0
        assert.strictEqual(dcpServer.sendNotification.calledOnce, true);
        const notification = dcpServer.sendNotification.firstCall.args[0] as SessionTerminatedNotification;
        assert.strictEqual(notification.notification_type, 'sessionTerminated');
        assert.strictEqual(notification.session_id, 'run-123');
        assert.strictEqual(notification.dcp_id, 'debug-456');
        assert.strictEqual(notification.exit_code, 0);

        disposable.dispose();
    });

    test('exit code 1 is sent as 1', async () => {
        const disposable = createDebugAdapterTracker(dcpServer as any, 'coreclr');
        const factory = registerFactoryStub.lastCall.args[1];
        const tracker = factory.createDebugAdapterTracker(debugSession);

        // Call onExit with code 1
        tracker.onExit(1);

        // Verify notification was sent with exit code 1
        assert.strictEqual(dcpServer.sendNotification.calledOnce, true);
        const notification = dcpServer.sendNotification.firstCall.args[0] as SessionTerminatedNotification;
        assert.strictEqual(notification.exit_code, 1);

        disposable.dispose();
    });

    test('browser adapter exit does not send a terminal notification', () => {
        (debugSession.configuration as AspireResourceExtendedDebugConfiguration).resourceType = 'browser';
        const disposable = createDebugAdapterTracker(dcpServer as any, 'pwa-msedge');
        const factory = registerFactoryStub.lastCall.args[1];
        const tracker = factory.createDebugAdapterTracker(debugSession);

        tracker.onExit(0);

        assert.strictEqual(dcpServer.sendNotification.called, false);
        disposable.dispose();
    });

    test('non-browser adapter exit still sends a terminal notification', () => {
        (debugSession.configuration as AspireResourceExtendedDebugConfiguration).resourceType = 'node';
        const disposable = createDebugAdapterTracker(dcpServer as any, 'node');
        const factory = registerFactoryStub.lastCall.args[1];
        const tracker = factory.createDebugAdapterTracker(debugSession);

        tracker.onExit(0);

        assert.strictEqual(dcpServer.sendNotification.calledOnce, true);
        assert.strictEqual(dcpServer.sendNotification.firstCall.args[0].notification_type, 'sessionTerminated');
        disposable.dispose();
    });

    test('exit code 143 on macOS is converted to 0', async () => {
        // Mock process.platform to return 'darwin'
        const originalPlatform = process.platform;
        Object.defineProperty(process, 'platform', {
            value: 'darwin',
            configurable: true
        });

        try {
            const disposable = createDebugAdapterTracker(dcpServer as any, 'coreclr');
            const factory = registerFactoryStub.lastCall.args[1];
            const tracker = factory.createDebugAdapterTracker(debugSession);

            // Call onExit with code 143 (SIGTERM)
            tracker.onExit(143);

            // Verify notification was sent with exit code 0 (converted from 143)
            assert.strictEqual(dcpServer.sendNotification.calledOnce, true);
            const notification = dcpServer.sendNotification.firstCall.args[0] as SessionTerminatedNotification;
            assert.strictEqual(notification.notification_type, 'sessionTerminated');
            assert.strictEqual(notification.session_id, 'run-123');
            assert.strictEqual(notification.dcp_id, 'debug-456');
            assert.strictEqual(notification.exit_code, 0, 'Exit code 143 should be converted to 0 on macOS');

            disposable.dispose();
        } finally {
            // Restore original platform
            Object.defineProperty(process, 'platform', {
                value: originalPlatform,
                configurable: true
            });
        }
    });

    test('exit code 143 on Linux is converted to 0', async () => {
        // Mock process.platform to return 'linux'
        const originalPlatform = process.platform;
        Object.defineProperty(process, 'platform', {
            value: 'linux',
            configurable: true
        });

        try {
            const disposable = createDebugAdapterTracker(dcpServer as any, 'coreclr');
            const factory = registerFactoryStub.lastCall.args[1];
            const tracker = factory.createDebugAdapterTracker(debugSession);

            // Call onExit with code 143 (SIGTERM)
            tracker.onExit(143);

            // Verify notification was sent with exit code 0 (converted from 143)
            assert.strictEqual(dcpServer.sendNotification.calledOnce, true);
            const notification = dcpServer.sendNotification.firstCall.args[0] as SessionTerminatedNotification;
            assert.strictEqual(notification.exit_code, 0, 'Exit code 143 should be converted to 0 on Linux');

            disposable.dispose();
        } finally {
            // Restore original platform
            Object.defineProperty(process, 'platform', {
                value: originalPlatform,
                configurable: true
            });
        }
    });

    test('exit code 143 on Windows is NOT converted', async () => {
        // Mock process.platform to return 'win32'
        const originalPlatform = process.platform;
        Object.defineProperty(process, 'platform', {
            value: 'win32',
            configurable: true
        });

        try {
            const disposable = createDebugAdapterTracker(dcpServer as any, 'coreclr');
            const factory = registerFactoryStub.lastCall.args[1];
            const tracker = factory.createDebugAdapterTracker(debugSession);

            // Call onExit with code 143
            tracker.onExit(143);

            // Verify notification was sent with exit code 143 (NOT converted on Windows)
            assert.strictEqual(dcpServer.sendNotification.calledOnce, true);
            const notification = dcpServer.sendNotification.firstCall.args[0] as SessionTerminatedNotification;
            assert.strictEqual(notification.exit_code, 143, 'Exit code 143 should NOT be converted to 0 on Windows');

            disposable.dispose();
        } finally {
            // Restore original platform
            Object.defineProperty(process, 'platform', {
                value: originalPlatform,
                configurable: true
            });
        }
    });

    test('undefined exit code is sent as 0', async () => {
        const disposable = createDebugAdapterTracker(dcpServer as any, 'coreclr');
        const factory = registerFactoryStub.lastCall.args[1];
        const tracker = factory.createDebugAdapterTracker(debugSession);

        // Call onExit with undefined
        tracker.onExit(undefined);

        // Verify notification was sent with exit code 0
        assert.strictEqual(dcpServer.sendNotification.calledOnce, true);
        const notification = dcpServer.sendNotification.firstCall.args[0] as SessionTerminatedNotification;
        assert.strictEqual(notification.exit_code, 0);

        disposable.dispose();
    });

    test('exited event exit code takes precedence over adapter onExit code', async () => {
        const disposable = createDebugAdapterTracker(dcpServer as any, 'coreclr');
        const factory = registerFactoryStub.lastCall.args[1];
        const tracker = factory.createDebugAdapterTracker(debugSession);

        // Debuggee reports non-zero exit via the DAP `exited` event...
        tracker.onDidSendMessage({
            type: 'event',
            event: 'exited',
            body: { exitCode: 1 }
        });

        // ...but the debug adapter itself exits cleanly with 0.
        tracker.onExit(0);

        assert.strictEqual(dcpServer.sendNotification.calledOnce, true);
        const notification = dcpServer.sendNotification.firstCall.args[0] as SessionTerminatedNotification;
        assert.strictEqual(notification.notification_type, 'sessionTerminated');
        assert.strictEqual(notification.exit_code, 1, 'The debuggee exit code from the exited event should be reported');

        disposable.dispose();
    });

    function stubSessionTermination(): vscode.EventEmitter<vscode.DebugSession> {
        const terminated = new vscode.EventEmitter<vscode.DebugSession>();
        sinon.stub(vscode.debug, 'onDidTerminateDebugSession').callsFake(terminated.event);
        return terminated;
    }

    test('session termination reports the run when the adapter never exits', () => {
        // Server-hosted and inline adapters have no process, so VS Code never calls onExit.
        const terminated = stubSessionTermination();
        const disposable = createDebugAdapterTracker(dcpServer as any, 'coreclr');
        const factory = registerFactoryStub.lastCall.args[1];
        const tracker = factory.createDebugAdapterTracker(debugSession);

        tracker.onDidSendMessage({
            type: 'event',
            event: 'exited',
            body: { exitCode: 3 }
        });
        terminated.fire(debugSession);

        assert.strictEqual(dcpServer.sendNotification.calledOnce, true);
        const notification = dcpServer.sendNotification.firstCall.args[0] as SessionTerminatedNotification;
        assert.strictEqual(notification.notification_type, 'sessionTerminated');
        assert.strictEqual(notification.session_id, 'run-123');
        assert.strictEqual(notification.dcp_id, 'debug-456');
        assert.strictEqual(notification.exit_code, 3);

        disposable.dispose();
        terminated.dispose();
    });

    test('session termination without an exit code reports the run without exit_code after the grace period', () => {
        const clock = sinon.useFakeTimers();
        const terminated = stubSessionTermination();
        const disposable = createDebugAdapterTracker(dcpServer as any, 'coreclr');
        const factory = registerFactoryStub.lastCall.args[1];
        factory.createDebugAdapterTracker(debugSession);

        terminated.fire(debugSession);
        clock.tick(sessionEndExitCodeGracePeriodMs - 1);
        assert.strictEqual(dcpServer.sendNotification.called, false);

        clock.tick(1);
        assert.strictEqual(dcpServer.sendNotification.calledOnce, true);
        const notification = dcpServer.sendNotification.firstCall.args[0] as SessionTerminatedNotification;
        assert.strictEqual(notification.notification_type, 'sessionTerminated');
        assert.strictEqual('exit_code' in notification, false);

        disposable.dispose();
        terminated.dispose();
    });

    test('adapter exit after session termination supplies the exit code when no exited event was sent', () => {
        const clock = sinon.useFakeTimers();
        const terminated = stubSessionTermination();
        const disposable = createDebugAdapterTracker(dcpServer as any, 'coreclr');
        const factory = registerFactoryStub.lastCall.args[1];
        const tracker = factory.createDebugAdapterTracker(debugSession);

        terminated.fire(debugSession);
        clock.tick(10);
        tracker.onExit(5);
        clock.tick(sessionEndExitCodeGracePeriodMs);

        assert.strictEqual(dcpServer.sendNotification.calledOnce, true);
        assert.strictEqual((dcpServer.sendNotification.firstCall.args[0] as SessionTerminatedNotification).exit_code, 5);

        disposable.dispose();
        terminated.dispose();
    });

    test('disposing the tracker factory during the grace period reports the run without exit_code', () => {
        const clock = sinon.useFakeTimers();
        const terminated = stubSessionTermination();
        const disposable = createDebugAdapterTracker(dcpServer as any, 'coreclr');
        const factory = registerFactoryStub.lastCall.args[1];
        factory.createDebugAdapterTracker(debugSession);

        terminated.fire(debugSession);
        disposable.dispose();
        clock.tick(sessionEndExitCodeGracePeriodMs);

        assert.strictEqual(dcpServer.sendNotification.calledOnce, true);
        assert.strictEqual('exit_code' in dcpServer.sendNotification.firstCall.args[0], false);

        terminated.dispose();
    });

    test('adapter exit and session termination report the run once', () => {
        const terminated = stubSessionTermination();
        const disposable = createDebugAdapterTracker(dcpServer as any, 'coreclr');
        const factory = registerFactoryStub.lastCall.args[1];
        const tracker = factory.createDebugAdapterTracker(debugSession);

        tracker.onExit(2);
        terminated.fire(debugSession);

        assert.strictEqual(dcpServer.sendNotification.calledOnce, true);
        assert.strictEqual((dcpServer.sendNotification.firstCall.args[0] as SessionTerminatedNotification).exit_code, 2);

        disposable.dispose();
        terminated.dispose();
    });

    test('session termination before adapter exit reports the run once', () => {
        const terminated = stubSessionTermination();
        const disposable = createDebugAdapterTracker(dcpServer as any, 'coreclr');
        const factory = registerFactoryStub.lastCall.args[1];
        const tracker = factory.createDebugAdapterTracker(debugSession);

        tracker.onDidSendMessage({
            type: 'event',
            event: 'exited',
            body: { exitCode: 1 }
        });
        terminated.fire(debugSession);
        tracker.onExit(0);

        assert.strictEqual(dcpServer.sendNotification.calledOnce, true);
        assert.strictEqual((dcpServer.sendNotification.firstCall.args[0] as SessionTerminatedNotification).exit_code, 1);

        disposable.dispose();
        terminated.dispose();
    });

    test('termination of another session does not report the run', () => {
        const terminated = stubSessionTermination();
        const disposable = createDebugAdapterTracker(dcpServer as any, 'coreclr');
        const factory = registerFactoryStub.lastCall.args[1];
        factory.createDebugAdapterTracker(debugSession);

        terminated.fire({ ...debugSession, id: 'other-session' });

        assert.strictEqual(dcpServer.sendNotification.called, false);

        disposable.dispose();
        terminated.dispose();
    });

    test('browser session termination does not send a terminal notification', () => {
        (debugSession.configuration as AspireResourceExtendedDebugConfiguration).resourceType = 'browser';
        const terminated = stubSessionTermination();
        const disposable = createDebugAdapterTracker(dcpServer as any, 'pwa-msedge');
        const factory = registerFactoryStub.lastCall.args[1];
        factory.createDebugAdapterTracker(debugSession);

        terminated.fire(debugSession);

        assert.strictEqual(dcpServer.sendNotification.called, false);

        disposable.dispose();
        terminated.dispose();
    });

    test('apphost session termination does not send a terminal notification', () => {
        const terminated = stubSessionTermination();
        const appHostSession = createAppHostSession();
        const disposable = createDebugAdapterTracker(dcpServer as any, 'coreclr', { debugSessionId: 'debug-456' });
        const factory = registerFactoryStub.lastCall.args[1];
        factory.createDebugAdapterTracker(appHostSession);

        terminated.fire(appHostSession);

        assert.strictEqual(dcpServer.sendNotification.called, false);

        disposable.dispose();
        terminated.dispose();
    });

    test('disposing the tracker factory stops listening for session termination', () => {
        const terminated = stubSessionTermination();
        const disposable = createDebugAdapterTracker(dcpServer as any, 'coreclr');
        const factory = registerFactoryStub.lastCall.args[1];
        factory.createDebugAdapterTracker(debugSession);

        disposable.dispose();
        terminated.fire(debugSession);

        assert.strictEqual(dcpServer.sendNotification.called, false);

        terminated.dispose();
    });

    for (const command of ['terminate', 'disconnect']) {
        test(`non-native restart via ${command} keeps the run and forwards the relaunched process`, () => {
            const terminated = stubSessionTermination();
            const disposable = createDebugAdapterTracker(dcpServer as any, 'coreclr');
            const factory = registerFactoryStub.lastCall.args[1];
            const oldTracker = factory.createDebugAdapterTracker(debugSession);

            oldTracker.onWillReceiveMessage({ type: 'request', seq: 1, command, arguments: { restart: true } });
            terminated.fire(debugSession);
            oldTracker.onExit(143);

            const newTracker = factory.createDebugAdapterTracker(debugSession);
            newTracker.onDidSendMessage({ type: 'event', event: 'process', body: { systemProcessId: 4242 } });
            newTracker.onDidSendMessage({ type: 'event', event: 'exited', body: { exitCode: 7 } });
            terminated.fire(debugSession);

            const notifications = dcpServer.sendNotification.getCalls().map(call => call.args[0]);
            assert.deepStrictEqual(notifications.map(n => n.notification_type), ['processRestarted', 'sessionTerminated']);
            assert.strictEqual((notifications[1] as SessionTerminatedNotification).exit_code, 7);

            disposable.dispose();
            terminated.dispose();
        });
    }

    test('failed non-native restart reports the run when VS Code ends the session again', () => {
        const terminated = stubSessionTermination();
        const disposable = createDebugAdapterTracker(dcpServer as any, 'coreclr');
        const factory = registerFactoryStub.lastCall.args[1];
        const tracker = factory.createDebugAdapterTracker(debugSession);

        tracker.onWillReceiveMessage({ type: 'request', seq: 1, command: 'terminate', arguments: { restart: true } });
        terminated.fire(debugSession);
        assert.strictEqual(dcpServer.sendNotification.called, false);

        terminated.fire(debugSession);

        assert.strictEqual(dcpServer.sendNotification.calledOnce, true);
        assert.strictEqual(dcpServer.sendNotification.firstCall.args[0].notification_type, 'sessionTerminated');

        disposable.dispose();
        terminated.dispose();
    });

    test('terminate without restart ends the run', () => {
        const terminated = stubSessionTermination();
        const disposable = createDebugAdapterTracker(dcpServer as any, 'coreclr');
        const factory = registerFactoryStub.lastCall.args[1];
        const tracker = factory.createDebugAdapterTracker(debugSession);

        tracker.onWillReceiveMessage({ type: 'request', seq: 1, command: 'terminate', arguments: { restart: false } });
        tracker.onExit(0);

        assert.strictEqual(dcpServer.sendNotification.calledOnce, true);
        assert.strictEqual((dcpServer.sendNotification.firstCall.args[0] as SessionTerminatedNotification).exit_code, 0);

        disposable.dispose();
        terminated.dispose();
    });

    test('falls back to adapter onExit code when no exited event is observed', async () => {
        const disposable = createDebugAdapterTracker(dcpServer as any, 'coreclr');
        const factory = registerFactoryStub.lastCall.args[1];
        const tracker = factory.createDebugAdapterTracker(debugSession);

        // No `exited` event; only the adapter exit code is available.
        tracker.onExit(3);

        assert.strictEqual(dcpServer.sendNotification.calledOnce, true);
        const notification = dcpServer.sendNotification.firstCall.args[0] as SessionTerminatedNotification;
        assert.strictEqual(notification.exit_code, 3);

        disposable.dispose();
    });

    test('falls back to adapter onExit code when exited event has a non-number exit code', async () => {
        const disposable = createDebugAdapterTracker(dcpServer as any, 'coreclr');
        const factory = registerFactoryStub.lastCall.args[1];
        const tracker = factory.createDebugAdapterTracker(debugSession);

        // Malformed `exited` event without a numeric exitCode; the guard should
        // ignore it and leave the adapter exit code to be used.
        tracker.onDidSendMessage({
            type: 'event',
            event: 'exited',
            body: {}
        });
        tracker.onExit(2);

        assert.strictEqual(dcpServer.sendNotification.calledOnce, true);
        const notification = dcpServer.sendNotification.firstCall.args[0] as SessionTerminatedNotification;
        assert.strictEqual(notification.exit_code, 2);

        disposable.dispose();
    });

    test('exited event exit code of 0 is used even when adapter exit code differs', async () => {
        const disposable = createDebugAdapterTracker(dcpServer as any, 'coreclr');
        const factory = registerFactoryStub.lastCall.args[1];
        const tracker = factory.createDebugAdapterTracker(debugSession);

        tracker.onDidSendMessage({
            type: 'event',
            event: 'exited',
            body: { exitCode: 0 }
        });
        tracker.onExit(1);

        assert.strictEqual(dcpServer.sendNotification.calledOnce, true);
        const notification = dcpServer.sendNotification.firstCall.args[0] as SessionTerminatedNotification;
        assert.strictEqual(notification.exit_code, 0, 'A zero exited-event code must not be overridden by the adapter code');

        disposable.dispose();
    });

    test('process event resets a captured exit code so a clean restart reports 0', async () => {
        const disposable = createDebugAdapterTracker(dcpServer as any, 'coreclr');
        const factory = registerFactoryStub.lastCall.args[1];
        const tracker = factory.createDebugAdapterTracker(debugSession);

        // A prior run exited non-zero, then the debuggee restarts (process event with a
        // valid PID) and exits cleanly. The stale 1 must not leak into the new run.
        tracker.onDidSendMessage({
            type: 'event',
            event: 'exited',
            body: { exitCode: 1 }
        });
        tracker.onDidSendMessage({
            type: 'event',
            event: 'process',
            body: { systemProcessId: 4242 }
        });
        tracker.onExit(0);

        const terminated = findSessionTerminated(dcpServer);
        assert.strictEqual(terminated.exit_code, 0, 'The process event should clear the captured exit code from the prior run');

        disposable.dispose();
    });

    test('reports the debuggee process for non-AppHost sessions', () => {
        const processHandler = sinon.spy();
        const disposable = createDebugAdapterTracker(dcpServer as any, 'coreclr', undefined, processHandler);
        const factory = registerFactoryStub.lastCall.args[1];
        const tracker = factory.createDebugAdapterTracker(debugSession);

        tracker.onDidSendMessage({
            type: 'event',
            event: 'process',
            body: { systemProcessId: 4242 }
        });

        assert.strictEqual(processHandler.calledOnceWithExactly(debugSession, 4242), true);
        disposable.dispose();
    });

    test('clears the tracked debuggee process on missing restart PIDs and exit', () => {
        const processHandler = sinon.spy();
        const disposable = createDebugAdapterTracker(dcpServer as any, 'coreclr', undefined, processHandler);
        const factory = registerFactoryStub.lastCall.args[1];
        const tracker = factory.createDebugAdapterTracker(debugSession);

        tracker.onDidSendMessage({
            type: 'event',
            event: 'process',
            body: {}
        });
        tracker.onDidSendMessage({
            type: 'event',
            event: 'exited',
            body: { exitCode: 0 }
        });

        assert.deepStrictEqual(processHandler.getCalls().map(call => call.args), [
            [debugSession, undefined],
            [debugSession, undefined],
        ]);
        disposable.dispose();
    });

    test('process event without a system process ID still resets a captured exit code', async () => {
        const disposable = createDebugAdapterTracker(dcpServer as any, 'coreclr');
        const factory = registerFactoryStub.lastCall.args[1];
        const tracker = factory.createDebugAdapterTracker(debugSession);

        // `systemProcessId` is optional in DAP. Even when the restart is reported without
        // it, the captured exit code must still be cleared for the new run.
        tracker.onDidSendMessage({
            type: 'event',
            event: 'exited',
            body: { exitCode: 1 }
        });
        tracker.onDidSendMessage({
            type: 'event',
            event: 'process',
            body: {}
        });
        tracker.onExit(0);

        const terminated = findSessionTerminated(dcpServer);
        assert.strictEqual(terminated.exit_code, 0, 'A PID-less process event must still clear the captured exit code');

        disposable.dispose();
    });

    test('exited event exit code 143 on Linux is converted to 0', async () => {
        const originalPlatform = process.platform;
        Object.defineProperty(process, 'platform', {
            value: 'linux',
            configurable: true
        });

        try {
            const disposable = createDebugAdapterTracker(dcpServer as any, 'coreclr');
            const factory = registerFactoryStub.lastCall.args[1];
            const tracker = factory.createDebugAdapterTracker(debugSession);

            // SIGTERM-terminated debuggee reports 143 via the exited event.
            // The adapter code is a distinct sentinel so the asserted 0 can only
            // come from converting the exited-event 143, not the adapter code.
            tracker.onDidSendMessage({
                type: 'event',
                event: 'exited',
                body: { exitCode: 143 }
            });
            tracker.onExit(7);

            assert.strictEqual(dcpServer.sendNotification.calledOnce, true);
            const notification = dcpServer.sendNotification.firstCall.args[0] as SessionTerminatedNotification;
            assert.strictEqual(notification.exit_code, 0, 'Exit code 143 from the exited event should be converted to 0 on Linux');

            disposable.dispose();
        } finally {
            Object.defineProperty(process, 'platform', {
                value: originalPlatform,
                configurable: true
            });
        }
    });

    test('exited event exit code 143 on Windows is NOT converted', async () => {
        const originalPlatform = process.platform;
        Object.defineProperty(process, 'platform', {
            value: 'win32',
            configurable: true
        });

        try {
            const disposable = createDebugAdapterTracker(dcpServer as any, 'coreclr');
            const factory = registerFactoryStub.lastCall.args[1];
            const tracker = factory.createDebugAdapterTracker(debugSession);

            // Windows never converts 143, so the exited-event code must survive as-is.
            // The adapter code is a distinct sentinel so the asserted 143 can only
            // come from the exited event, not the adapter code.
            tracker.onDidSendMessage({
                type: 'event',
                event: 'exited',
                body: { exitCode: 143 }
            });
            tracker.onExit(7);

            assert.strictEqual(dcpServer.sendNotification.calledOnce, true);
            const notification = dcpServer.sendNotification.firstCall.args[0] as SessionTerminatedNotification;
            assert.strictEqual(notification.exit_code, 143, 'Exit code 143 from the exited event should NOT be converted to 0 on Windows');

            disposable.dispose();
        } finally {
            Object.defineProperty(process, 'platform', {
                value: originalPlatform,
                configurable: true
            });
        }
    });

    test('ignores VS Code cleanup disconnects after an AppHost terminated or exited event', () => {
        for (const event of ['terminated', 'exited']) {
            const terminationRequested = sinon.stub();
            const disposable = createDebugAdapterTracker(
                dcpServer as any,
                'pwa-node',
                {
                    debugSessionId: 'debug-456',
                    onTerminationRequested: terminationRequested,
                });
            const factory = registerFactoryStub.lastCall.args[1];
            const tracker = factory.createDebugAdapterTracker({
                ...debugSession,
                configuration: {
                    ...debugSession.configuration,
                    isApphost: true
                }
            });

            tracker.onDidSendMessage({
                type: 'event',
                event,
                body: event === 'exited' ? { exitCode: 1 } : {}
            });
            tracker.onWillReceiveMessage({
                type: 'request',
                seq: 1,
                command: 'disconnect',
                arguments: { terminateDebuggee: false }
            });

            sinon.assert.notCalled(terminationRequested);
            disposable.dispose();
        }
    });

    test('ignores VS Code cleanup disconnects before an AppHost terminated or exited event', () => {
        const terminationRequested = sinon.stub();
        const disposable = createDebugAdapterTracker(
            dcpServer as any,
            'pwa-node',
            {
                debugSessionId: 'debug-456',
                onTerminationRequested: terminationRequested,
            });
        const factory = registerFactoryStub.lastCall.args[1];
        const tracker = factory.createDebugAdapterTracker({
            ...debugSession,
            configuration: {
                ...debugSession.configuration,
                isApphost: true
            }
        });

        tracker.onWillReceiveMessage({
            type: 'request',
            seq: 1,
            command: 'disconnect',
            arguments: { terminateDebuggee: false }
        });

        sinon.assert.notCalled(terminationRequested);
        disposable.dispose();
    });

    test('reports an explicit AppHost disconnect before the adapter terminates', () => {
        const terminationRequested = sinon.stub();
        const disposable = createDebugAdapterTracker(
            dcpServer as any,
            'pwa-node',
            {
                debugSessionId: 'debug-456',
                onTerminationRequested: terminationRequested,
            });
        const factory = registerFactoryStub.lastCall.args[1];
        const tracker = factory.createDebugAdapterTracker({
            ...debugSession,
            configuration: {
                ...debugSession.configuration,
                isApphost: true
            }
        });

        tracker.onWillReceiveMessage({
            type: 'request',
            seq: 1,
            command: 'disconnect',
            arguments: { terminateDebuggee: true }
        });
        tracker.onDidSendMessage({
            type: 'event',
            event: 'terminated',
            body: {}
        });

        sinon.assert.calledOnceWithExactly(terminationRequested, 'debug-456');
        disposable.dispose();
    });

    test('reports an explicit AppHost disconnect after a restarted process begins', () => {
        const terminationRequested = sinon.stub();
        const disposable = createDebugAdapterTracker(
            dcpServer as any,
            'pwa-node',
            {
                debugSessionId: 'debug-456',
                onTerminationRequested: terminationRequested,
            });
        const factory = registerFactoryStub.lastCall.args[1];
        const tracker = factory.createDebugAdapterTracker({
            ...debugSession,
            configuration: {
                ...debugSession.configuration,
                isApphost: true
            }
        });

        tracker.onDidSendMessage({
            type: 'event',
            event: 'exited',
            body: { exitCode: 1 }
        });
        tracker.onDidSendMessage({
            type: 'event',
            event: 'process',
            body: { systemProcessId: 4242 }
        });
        tracker.onWillReceiveMessage({
            type: 'request',
            seq: 1,
            command: 'disconnect',
            arguments: { terminateDebuggee: true }
        });

        sinon.assert.calledOnceWithExactly(terminationRequested, 'debug-456');
        disposable.dispose();
    });

    test('does not treat a launch configuration restart property as an AppHost restart request', () => {
        const restartRequested = sinon.stub().returns(true);
        const disposable = createDebugAdapterTracker(
            dcpServer as any,
            'pwa-node',
            {
                debugSessionId: 'debug-456',
                onRestartRequested: restartRequested,
            });
        const factory = registerFactoryStub.lastCall.args[1];
        const tracker = factory.createDebugAdapterTracker({
            ...debugSession,
            configuration: {
                ...debugSession.configuration,
                isApphost: true
            }
        });
        const launchRequest = {
            type: 'request',
            seq: 1,
            command: 'launch',
            arguments: { restart: true }
        };

        tracker.onWillReceiveMessage(launchRequest);

        sinon.assert.notCalled(restartRequested);
        assert.strictEqual(launchRequest.arguments.restart, true);
        disposable.dispose();
    });

    test('non-telemetry output events are sent as service logs', async () => {
        const disposable = createDebugAdapterTracker(dcpServer as any, 'node');
        const factory = registerFactoryStub.lastCall.args[1];
        const tracker = factory.createDebugAdapterTracker(debugSession);

        const testCases: { category?: string, output: string, expectedIsStdErr: boolean, expectedLogMessage: string }[] = [
            { category: 'stdout', output: 'stdout line\n', expectedIsStdErr: false, expectedLogMessage: 'stdout line' },
            { category: 'stderr', output: 'stderr line\n', expectedIsStdErr: true, expectedLogMessage: 'stderr line' },
            { category: 'console', output: 'VITE ready\n', expectedIsStdErr: false, expectedLogMessage: 'VITE ready' },
            { category: 'important', output: 'important line\n', expectedIsStdErr: false, expectedLogMessage: 'important line' },
            { category: 'debug', output: 'debug line\n', expectedIsStdErr: false, expectedLogMessage: 'debug line' },
            { output: 'default console line\n', expectedIsStdErr: false, expectedLogMessage: 'default console line' }
        ];

        for (const testCase of testCases) {
            dcpServer.sendNotification.resetHistory();

            tracker.onDidSendMessage({
                type: 'event',
                event: 'output',
                body: {
                    category: testCase.category,
                    output: testCase.output
                }
            });

            assert.strictEqual(dcpServer.sendNotification.calledOnce, true);
            const notification = dcpServer.sendNotification.firstCall.args[0] as ServiceLogsNotification;
            assert.strictEqual(notification.notification_type, 'serviceLogs');
            assert.strictEqual(notification.session_id, 'run-123');
            assert.strictEqual(notification.dcp_id, 'debug-456');
            assert.strictEqual(notification.is_std_err, testCase.expectedIsStdErr);
            assert.strictEqual(notification.log_message, testCase.expectedLogMessage);
        }

        disposable.dispose();
    });

    test('telemetry output event is not sent as service log', async () => {
        const disposable = createDebugAdapterTracker(dcpServer as any, 'node');
        const factory = registerFactoryStub.lastCall.args[1];
        const tracker = factory.createDebugAdapterTracker(debugSession);

        tracker.onDidSendMessage({
            type: 'event',
            event: 'output',
            body: {
                category: 'telemetry',
                output: '{"eventName":"nodeTelemetry"}'
            }
        });

        assert.strictEqual(dcpServer.sendNotification.called, false);

        disposable.dispose();
    });

    test('apphost output events are mirrored to output callback without service log notification', async () => {
        const outputCallback = sinon.stub();
        const disposable = createDebugAdapterTracker(dcpServer as any, 'pwa-node', {
            debugSessionId: 'debug-456',
            onOutput: outputCallback
        });
        const factory = registerFactoryStub.lastCall.args[1];
        const tracker = factory.createDebugAdapterTracker({
            ...debugSession,
            configuration: {
                ...debugSession.configuration,
                isApphost: true
            }
        });

        tracker.onDidSendMessage({
            type: 'event',
            event: 'output',
            body: {
                category: 'stderr',
                output: 'tsx compile error\n'
            }
        });

        assert.strictEqual(outputCallback.calledOnceWith('tsx compile error\n', 'stderr'), true);
        assert.strictEqual(dcpServer.sendNotification.called, false);

        disposable.dispose();
    });

    test('apphost output only feeds the tracker that owns its debug session', async () => {
        const owningCallback = sinon.stub();
        const unrelatedCallback = sinon.stub();
        const owningDisposable = createDebugAdapterTracker(dcpServer as any, 'coreclr', {
            debugSessionId: 'debug-456',
            onOutput: owningCallback
        });
        const owningFactory = registerFactoryStub.lastCall.args[1];
        const unrelatedDisposable = createDebugAdapterTracker(dcpServer as any, 'coreclr', {
            debugSessionId: 'other-session',
            onOutput: unrelatedCallback
        });
        const unrelatedFactory = registerFactoryStub.lastCall.args[1];
        const appHostSession = {
            ...debugSession,
            configuration: { ...debugSession.configuration, isApphost: true }
        };

        const outputEvent = {
            type: 'event',
            event: 'output',
            body: { category: 'stdout', output: 'Repeated AppHost output\n' }
        };
        owningFactory.createDebugAdapterTracker(appHostSession).onDidSendMessage(outputEvent);
        unrelatedFactory.createDebugAdapterTracker(appHostSession)?.onDidSendMessage(outputEvent);

        assert.strictEqual(owningCallback.calledOnceWith('Repeated AppHost output\n', 'stdout'), true);
        assert.strictEqual(unrelatedCallback.called, false);
        assert.strictEqual(dcpServer.sendNotification.called, false);

        owningDisposable.dispose();
        unrelatedDisposable.dispose();
    });

    test('apphost restart only feeds the tracker that owns its debug session', async () => {
        const owningCallback = sinon.stub().returns(true);
        const unrelatedCallback = sinon.stub().returns(true);
        const owningDisposable = createDebugAdapterTracker(dcpServer as any, 'coreclr', {
            debugSessionId: 'debug-456',
            onRestartRequested: owningCallback
        });
        const owningFactory = registerFactoryStub.lastCall.args[1];
        const unrelatedDisposable = createDebugAdapterTracker(dcpServer as any, 'coreclr', {
            debugSessionId: 'other-session',
            onRestartRequested: unrelatedCallback
        });
        const unrelatedFactory = registerFactoryStub.lastCall.args[1];
        const appHostSession = {
            ...debugSession,
            configuration: { ...debugSession.configuration, isApphost: true }
        };
        const unrelatedDisconnectRequest = {
            command: 'disconnect',
            arguments: { restart: true }
        };
        const owningDisconnectRequest = {
            command: 'disconnect',
            arguments: { restart: true }
        };

        unrelatedFactory.createDebugAdapterTracker(appHostSession)?.onWillReceiveMessage(unrelatedDisconnectRequest);
        owningFactory.createDebugAdapterTracker(appHostSession).onWillReceiveMessage(owningDisconnectRequest);

        assert.strictEqual(owningCallback.calledOnceWith('debug-456'), true);
        assert.strictEqual(unrelatedCallback.called, false);
        assert.strictEqual(unrelatedDisconnectRequest.arguments.restart, true);
        assert.strictEqual(owningDisconnectRequest.arguments.restart, false);

        owningDisposable.dispose();
        unrelatedDisposable.dispose();
    });

    test('apphost sessions that disable direct restart advertise no restart request support', () => {
        const disposable = createDebugAdapterTracker(dcpServer as any, 'go', {
            debugSessionId: 'debug-456',
            disableDirectRestart: true
        });
        const factory = registerFactoryStub.lastCall.args[1];
        const tracker = factory.createDebugAdapterTracker(createAppHostSession());
        const initializeResponse = createInitializeResponse();

        tracker.onDidSendMessage(initializeResponse);

        assert.deepStrictEqual(initializeResponse.body, {
            supportsConfigurationDoneRequest: true,
            supportsRestartRequest: false
        });

        disposable.dispose();
    });

    test('apphost sessions keep the adapter restart request support unless direct restart is disabled', () => {
        const disposable = createDebugAdapterTracker(dcpServer as any, 'coreclr', {
            debugSessionId: 'debug-456'
        });
        const factory = registerFactoryStub.lastCall.args[1];
        const tracker = factory.createDebugAdapterTracker(createAppHostSession());
        const initializeResponse = createInitializeResponse();

        tracker.onDidSendMessage(initializeResponse);

        assert.strictEqual(initializeResponse.body.supportsRestartRequest, true);

        disposable.dispose();
    });

    test('apphost direct restart is only disabled for the tracker that owns its debug session', () => {
        const owningDisposable = createDebugAdapterTracker(dcpServer as any, 'go', {
            debugSessionId: 'debug-456',
            disableDirectRestart: true
        });
        const owningFactory = registerFactoryStub.lastCall.args[1];
        const unrelatedDisposable = createDebugAdapterTracker(dcpServer as any, 'go', {
            debugSessionId: 'other-session',
            disableDirectRestart: true
        });
        const unrelatedFactory = registerFactoryStub.lastCall.args[1];
        const appHostSession = createAppHostSession();
        const unrelatedResponse = createInitializeResponse();
        const owningResponse = createInitializeResponse();

        unrelatedFactory.createDebugAdapterTracker(appHostSession)?.onDidSendMessage(unrelatedResponse);
        owningFactory.createDebugAdapterTracker(appHostSession).onDidSendMessage(owningResponse);

        assert.strictEqual(unrelatedResponse.body.supportsRestartRequest, true);
        assert.strictEqual(owningResponse.body.supportsRestartRequest, false);

        owningDisposable.dispose();
        unrelatedDisposable.dispose();
    });

    test('resource sessions keep the adapter restart request support when the apphost disables direct restart', () => {
        // The tracker for an adapter type is shared by the AppHost and the resources that use the same
        // adapter, and DCP tracks a resource restart through the adapter's process event.
        const disposable = createDebugAdapterTracker(dcpServer as any, 'go', {
            debugSessionId: 'debug-456',
            disableDirectRestart: true
        });
        const factory = registerFactoryStub.lastCall.args[1];
        const tracker = factory.createDebugAdapterTracker(debugSession);
        const initializeResponse = createInitializeResponse();

        tracker.onDidSendMessage(initializeResponse);

        assert.strictEqual(initializeResponse.body.supportsRestartRequest, true);

        disposable.dispose();
    });

    test('apphost direct restart handling leaves every other message untouched', () => {
        const restartRequested = sinon.stub().returns(true);
        const disposable = createDebugAdapterTracker(dcpServer as any, 'go', {
            debugSessionId: 'debug-456',
            disableDirectRestart: true,
            onRestartRequested: restartRequested
        });
        const factory = registerFactoryStub.lastCall.args[1];
        const tracker = factory.createDebugAdapterTracker(createAppHostSession());
        const adapterMessages = [
            { type: 'response', seq: 3, request_seq: 2, success: true, command: 'launch', body: { supportsRestartRequest: true } },
            { type: 'response', seq: 4, request_seq: 1, success: false, command: 'initialize', message: 'adapter failed to start' },
            { type: 'event', seq: 5, event: 'initialized' },
            { type: 'event', seq: 6, event: 'process', body: { name: 'apphost', systemProcessId: 4242 } },
            { type: 'request', seq: 7, command: 'runInTerminal', arguments: { args: ['apphost'] } }
        ];
        const clientRequests = [
            { type: 'request', seq: 1, command: 'initialize', arguments: { adapterID: 'go' } },
            { type: 'request', seq: 2, command: 'launch', arguments: { mode: 'debug' } }
        ];

        for (const message of adapterMessages) {
            const expected = JSON.parse(JSON.stringify(message));
            tracker.onDidSendMessage(message);
            assert.deepStrictEqual(message, expected);
        }

        for (const request of clientRequests) {
            const expected = JSON.parse(JSON.stringify(request));
            tracker.onWillReceiveMessage(request);
            assert.deepStrictEqual(request, expected);
        }

        sinon.assert.notCalled(restartRequested);
        disposable.dispose();
    });

    test('apphost lifecycle events are not sent as DCP run-session notifications', async () => {
        const unrelatedDcpServer = sinon.createStubInstance(AspireDcpServer);
        const owningDisposable = createDebugAdapterTracker(dcpServer as any, 'coreclr', {
            debugSessionId: 'debug-456'
        });
        const owningFactory = registerFactoryStub.lastCall.args[1];
        const unrelatedDisposable = createDebugAdapterTracker(unrelatedDcpServer as any, 'coreclr', {
            debugSessionId: 'other-session'
        });
        const unrelatedFactory = registerFactoryStub.lastCall.args[1];
        const appHostSession = {
            ...debugSession,
            configuration: { ...debugSession.configuration, runId: '', isApphost: true }
        };
        const owningTracker = owningFactory.createDebugAdapterTracker(appHostSession);
        const unrelatedTracker = unrelatedFactory.createDebugAdapterTracker(appHostSession);

        assert.notStrictEqual(owningTracker, undefined);
        assert.strictEqual(unrelatedTracker, undefined);

        owningTracker.onDidSendMessage({
            type: 'event',
            event: 'process',
            body: { systemProcessId: 4242 }
        });
        owningTracker.onDidSendMessage({
            type: 'event',
            event: 'exited',
            body: { exitCode: 7 }
        });
        owningTracker.onExit(0);

        assert.strictEqual(dcpServer.sendNotification.callCount, 0);
        assert.strictEqual(unrelatedDcpServer.sendNotification.callCount, 0);

        owningDisposable.dispose();
        unrelatedDisposable.dispose();
    });

    test('resource output events are not mirrored to output callback', async () => {
        const outputCallback = sinon.stub();
        const disposable = createDebugAdapterTracker(dcpServer as any, 'pwa-node', {
            debugSessionId: 'debug-456',
            onOutput: outputCallback
        });
        const factory = registerFactoryStub.lastCall.args[1];
        const tracker = factory.createDebugAdapterTracker(debugSession);

        tracker.onDidSendMessage({
            type: 'event',
            event: 'output',
            body: {
                category: 'stderr',
                output: 'resource error\n'
            }
        });

        assert.strictEqual(outputCallback.called, false);
        assert.strictEqual(dcpServer.sendNotification.calledOnce, true);

        disposable.dispose();
    });

    test('does not send notification if debug session lacks runId', async () => {
        // Create session without proper configuration
        const invalidSession = {
            ...debugSession,
            configuration: {
                type: 'coreclr',
                name: 'Test',
                request: 'launch'
            }
        };

        const disposable = createDebugAdapterTracker(dcpServer as any, 'coreclr');
        const factory = registerFactoryStub.lastCall.args[1];
        const tracker = factory.createDebugAdapterTracker(invalidSession);

        assert.strictEqual(tracker, undefined);

        // Verify notification was NOT sent
        assert.strictEqual(dcpServer.sendNotification.called, false);

        disposable.dispose();
    });

    test('does not track leased parent debug session without runId', async () => {
        const leasedParentSession = {
            ...debugSession,
            configuration: {
                type: 'coreclr',
                name: 'Aspire test run',
                request: 'launch',
                env: {
                    DCP_INSTANCE_ID_PREFIX: 'aspire-extension-test-run-123-'
                }
            }
        };

        const disposable = createDebugAdapterTracker(dcpServer as any, 'coreclr');
        const factory = registerFactoryStub.lastCall.args[1];
        const tracker = factory.createDebugAdapterTracker(leasedParentSession);

        assert.strictEqual(tracker, undefined);
        assert.strictEqual(dcpServer.sendNotification.called, false);

        disposable.dispose();
    });
});

// Returns the single sessionTerminated notification sent during a test. A restart
// sequence also emits a processRestarted notification, so we can't rely on firstCall.
function findSessionTerminated(dcpServer: sinon.SinonStubbedInstance<AspireDcpServer>): SessionTerminatedNotification {
    const terminated = dcpServer.sendNotification.getCalls()
        .map(call => call.args[0])
        .find((notification): notification is SessionTerminatedNotification => notification.notification_type === 'sessionTerminated');

    assert.ok(terminated, 'Expected a sessionTerminated notification to be sent');
    return terminated;
}
