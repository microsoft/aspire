import * as assert from 'assert';
import * as sinon from 'sinon';
import { ResourceRunTermination, sessionEndExitCodeGracePeriodMs } from '../debugger/resourceRunTermination';

suite('ResourceRunTermination', () => {
    let clock: sinon.SinonFakeTimers;
    let reports: (number | undefined)[];
    let termination: ResourceRunTermination;

    setup(() => {
        clock = sinon.useFakeTimers();
        reports = [];
        termination = new ResourceRunTermination(exitCode => reports.push(exitCode));
    });

    teardown(() => {
        clock.restore();
    });

    test('adapter exit reports the debuggee exit code over the adapter exit code', () => {
        termination.onDebuggeeExited(3);
        termination.onAdapterExited(0);

        assert.deepStrictEqual(reports, [3]);
    });

    test('adapter exit without any exit code reports 0', () => {
        termination.onAdapterExited(undefined);

        assert.deepStrictEqual(reports, [0]);
    });

    test('a new debuggee process clears the previous exit code', () => {
        termination.onDebuggeeExited(3);
        termination.onDebuggeeProcess();
        termination.onSessionEnded();
        clock.tick(sessionEndExitCodeGracePeriodMs);

        assert.deepStrictEqual(reports, [undefined]);
    });

    test('session end with a known exit code reports immediately', () => {
        termination.onDebuggeeExited(1);
        termination.onSessionEnded();

        assert.deepStrictEqual(reports, [1]);
    });

    test('session end without an exit code waits for adapter exit', () => {
        termination.onSessionEnded();
        clock.tick(sessionEndExitCodeGracePeriodMs - 1);
        termination.onAdapterExited(5);
        clock.tick(sessionEndExitCodeGracePeriodMs);

        assert.deepStrictEqual(reports, [5]);
    });

    test('session end without an exit code reports undefined after the grace period', () => {
        termination.onSessionEnded();
        clock.tick(sessionEndExitCodeGracePeriodMs - 1);
        assert.deepStrictEqual(reports, []);

        clock.tick(1);
        assert.deepStrictEqual(reports, [undefined]);
    });

    test('reports only once', () => {
        termination.onAdapterExited(2);
        termination.onSessionEnded();
        termination.onSessionEnded();
        termination.onAdapterExited(3);
        clock.tick(sessionEndExitCodeGracePeriodMs);

        assert.deepStrictEqual(reports, [2]);
    });

    test('restart ignores the old adapter exit and session end', () => {
        termination.onRestartRequested();
        termination.onSessionEnded();
        termination.onAdapterExited(143);
        clock.tick(sessionEndExitCodeGracePeriodMs);

        assert.deepStrictEqual(reports, []);
    });

    test('relaunch resumes tracking with a fresh exit code', () => {
        termination.onDebuggeeExited(143);
        termination.onRestartRequested();
        termination.onSessionEnded();
        termination.onRelaunched();
        termination.onAdapterExited(4);

        assert.deepStrictEqual(reports, [4]);
    });

    test('relaunch before the old session end is reported still resumes tracking', () => {
        termination.onRestartRequested();
        termination.onRelaunched();
        termination.onDebuggeeExited(6);
        termination.onSessionEnded();

        assert.deepStrictEqual(reports, [6]);
    });

    test('second session end after a restart request reports the failed relaunch', () => {
        termination.onRestartRequested();
        termination.onSessionEnded();
        termination.onSessionEnded();

        assert.deepStrictEqual(reports, [undefined]);
    });

    test('relaunch cancels a pending grace period', () => {
        termination.onSessionEnded();
        termination.onRelaunched();
        clock.tick(sessionEndExitCodeGracePeriodMs);

        assert.deepStrictEqual(reports, []);
    });

    test('dispose reports a run waiting for adapter exit', () => {
        termination.onSessionEnded();
        termination.dispose();
        clock.tick(sessionEndExitCodeGracePeriodMs);

        assert.deepStrictEqual(reports, [undefined]);
    });

    test('dispose does not report a running session', () => {
        termination.dispose();
        termination.onRestartRequested();
        termination.dispose();

        assert.deepStrictEqual(reports, []);
    });
});
