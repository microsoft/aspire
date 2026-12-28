import * as assert from 'assert';
import nodeChildProcess = require('child_process');
import { spawnSync } from 'child_process';
import { EventEmitter } from 'events';
import * as fs from 'fs';
import * as os from 'os';
import * as path from 'path';
import { PassThrough } from 'stream';
import * as sinon from 'sinon';
import { buildCliParentWatchdogEnvironment, getCliParentWatchdogEnvironment, getCliSpawnCommand, getCliSpawnDiagnostics, linuxClockTicksPerSecondFallback, mergeCliSpawnEnvironment, parseLinuxClockTicksPerSecond, parsePsStartTimeUnixMilliseconds, spawnCliProcess, terminateCliProcess, warmCurrentProcessStartTime } from '../utils/process/cliProcess';
import { terminalCommandArgumentControlCharacters } from '../loc/strings';
import type { AspireTerminalProvider } from '../utils/AspireTerminalProvider';
import { canVsCodeQuoteCommandShimLaunch, getCmdShimSpawnCommandWithoutVerbatimArguments } from '../utils/cmdShim';
import { EnvironmentVariables } from '../utils/environment';
import { createE2ePsFollowProcessTracker } from '../testing/e2eStateFileBridge';
import { getPsFollowProcessLogPath, readPsFollowProcesses } from '../testing/psFollowProcessLog';

import { withScopedFakeTimers } from './helpers/scopedFakeTimers';
import { removeDirectorySafely } from './testHelpers';
suite('spawnCliProcess tests', () => {
    test('cli parent watchdog environment uses the start time variable for each platform clock domain', () => {
        const processId = { name: EnvironmentVariables.ASPIRE_CLI_PARENT_PID, value: '42' };

        assert.deepStrictEqual(buildCliParentWatchdogEnvironment(42, 'linux', 4990), [
            processId,
            { name: EnvironmentVariables.ASPIRE_CLI_PARENT_STARTED_STABLE, value: '4990' },
        ]);
        for (const platform of ['win32', 'darwin'] as const) {
            // The fraction is above one half so that rounding instead of truncating fails here.
            assert.deepStrictEqual(buildCliParentWatchdogEnvironment(42, platform, 1_700_000_000_999), [
                processId,
                { name: EnvironmentVariables.ASPIRE_CLI_PARENT_STARTED, value: '1700000000' },
            ]);
        }
    });

    test('cli parent watchdog environment sends only the process id without an OS start time', () => {
        for (const platform of ['linux', 'win32', 'darwin'] as const) {
            assert.deepStrictEqual(buildCliParentWatchdogEnvironment(42, platform, undefined), [
                { name: EnvironmentVariables.ASPIRE_CLI_PARENT_PID, value: '42' },
            ]);
        }
    });

    test('merging a launcher identity drops inherited start times', () => {
        for (const platform of ['linux', 'win32', 'darwin'] as const) {
            for (const startTimeMilliseconds of [undefined, 1_700_000_000_999]) {
                const platformStub = sinon.stub(process, 'platform').value(platform);
                try {
                    // Windows treats differently cased names as the same variable; elsewhere they are distinct.
                    const env: Record<string, string | undefined> = {
                        ASPIRE_CLI_PARENT_PID: '7',
                        ASPIRE_CLI_PARENT_STARTED: '1',
                        ASPIRE_CLI_PARENT_STARTED_STABLE: '2',
                        aspire_cli_parent_started_stable: '3',
                        UNRELATED: 'kept',
                    };
                    const identity = buildCliParentWatchdogEnvironment(42, platform, startTimeMilliseconds);

                    mergeCliSpawnEnvironment(env, identity);

                    assert.deepStrictEqual(env, {
                        ...(platform === 'win32' ? {} : { aspire_cli_parent_started_stable: '3' }),
                        ...Object.fromEntries(identity.map(e => [e.name, e.value])),
                        UNRELATED: 'kept',
                    });
                }
                finally {
                    platformStub.restore();
                }
            }
        }
    });

    test('merging variables without a launcher identity keeps an inherited one', () => {
        const env: Record<string, string | undefined> = {
            ASPIRE_CLI_PARENT_PID: '7',
            ASPIRE_CLI_PARENT_STARTED: '1',
        };

        mergeCliSpawnEnvironment(env, [{ name: 'UNRELATED', value: 'added' }]);

        assert.deepStrictEqual(env, {
            ASPIRE_CLI_PARENT_PID: '7',
            ASPIRE_CLI_PARENT_STARTED: '1',
            UNRELATED: 'added',
        });
    });

    test('cli parent watchdog environment reads the start time of this process from the OS', async function () {
        await warmCurrentProcessStartTime();
        const env = getCliParentWatchdogEnvironment();

        assert.strictEqual(env[0].value, String(process.pid));
        if (process.platform !== 'linux' && env.length === 1) {
            // The external lookup failed on this machine, which the extension tolerates by design.
            this.skip();
        }

        if (process.platform === 'linux') {
            const stat = fs.readFileSync('/proc/self/stat', 'utf8');
            const startTicks = Number(stat.slice(stat.lastIndexOf(')') + 2).split(' ')[19]);
            assert.strictEqual(env[1].value, String(Math.floor((startTicks * 1000) / 100)));
        } else {
            // process.uptime() starts slightly after process creation, so allow a few seconds of slack.
            const estimateSeconds = (Date.now() - process.uptime() * 1000) / 1000;
            assert.ok(Math.abs(Number(env[1].value) - estimateSeconds) < 5, `expected ${env[1].value} to be near ${estimateSeconds}`);
        }
    });

    test('reads ps start times as UTC regardless of the local time zone', () => {
        // 01:30 on this date occurs twice in US time zones, so a local-time reading would be ambiguous.
        assert.strictEqual(parsePsStartTimeUnixMilliseconds('Sun Nov  1 01:30:00 2026\n'), Date.UTC(2026, 10, 1, 1, 30, 0));
    });

    test('ignores ps output without a start time', () => {
        assert.strictEqual(parsePsStartTimeUnixMilliseconds('\n'), undefined);
        assert.strictEqual(parsePsStartTimeUnixMilliseconds('not a date'), undefined);
    });

    // AT_CLKTCK is 17; every other entry is filler so the scan has to walk past it.
    const auxvEntries: ReadonlyArray<readonly [number, number]> = [[6, 4096], [17, 250], [23, 0]];

    for (const entrySize of [16, 8] as const) {
        test(`reads AT_CLKTCK from a ${entrySize === 16 ? '64-bit' : '32-bit'} auxv layout`, () => {
            // The stride is 2 * sizeof(long), so a 32-bit Linux host (armv7, i686) uses 8-byte entries.
            // Hardcoding 16 bytes misparses that layout and silently falls back to USER_HZ, which is why
            // both layouts are pinned here rather than only the one this machine runs.
            assert.strictEqual(parseLinuxClockTicksPerSecond(buildAuxv(auxvEntries, entrySize), entrySize), 250);
        });

        test(`falls back to USER_HZ when a ${entrySize === 16 ? '64-bit' : '32-bit'} auxv has no AT_CLKTCK`, () => {
            assert.strictEqual(
                parseLinuxClockTicksPerSecond(buildAuxv([[6, 4096], [23, 0]], entrySize), entrySize),
                linuxClockTicksPerSecondFallback);
        });
    }

    test('ignores a zero AT_CLKTCK instead of dividing by it', () => {
        // A zero tick count would make the start-time conversion divide by zero and yield Infinity.
        assert.strictEqual(
            parseLinuxClockTicksPerSecond(buildAuxv([[17, 0]], 16), 16),
            linuxClockTicksPerSecondFallback);
    });

    test('records native ps followers before output and across extension-host tracker replacement', () => {
        const directory = fs.mkdtempSync(path.join(os.tmpdir(), 'aspire-native-ps-'));
        const stateFile = path.join(directory, 'state.json');
        const environmentStub = sinon.stub(process, 'env').value({
            ...process.env,
            ASPIRE_EXTENSION_E2E_ENABLE_BRIDGE: 'true',
            ASPIRE_EXTENSION_E2E_STATE_FILE: stateFile,
            ASPIRE_EXTENSION_E2E_CONTROL_FILE: path.join(directory, 'control.json'),
            ASPIRE_EXTENSION_E2E_RUN_ID: 'run',
        });
        const children = [createTestChildProcess(4805), createTestChildProcess(4805)];
        const spawnStub = sinon.stub(nodeChildProcess, 'spawn');
        spawnStub.onFirstCall().returns(children[0]);
        spawnStub.onSecondCall().returns(children[1]);
        const terminalProvider = { createEnvironment: () => ({}) } as AspireTerminalProvider;
        const firstTracker = createE2ePsFollowProcessTracker();
        let replacementTracker: { dispose(): void } | undefined;

        try {
            spawnCliProcess(terminalProvider, 'aspire', ['ps', '--follow', '--format', 'json']);
            const logPath = getPsFollowProcessLogPath(stateFile);
            assert.deepStrictEqual(readPsFollowProcesses(logPath, 'run').map(record => ({
                pid: record.pid, exited: record.exited,
            })), [{ pid: 4805, exited: false }]);

            firstTracker.dispose();
            children[0].emit('exit', 0);
            assert.deepStrictEqual(readPsFollowProcesses(logPath, 'run').map(record => record.exited), [true]);
            children[0].emit('close', 0);
            replacementTracker = createE2ePsFollowProcessTracker();
            spawnCliProcess(terminalProvider, 'aspire', ['ps', '--follow', '--format', 'json']);
            const records = readPsFollowProcesses(logPath, 'run');
            assert.deepStrictEqual(records.map(record => ({ pid: record.pid, exited: record.exited })), [
                { pid: 4805, exited: true },
                { pid: 4805, exited: false },
            ]);
            assert.notStrictEqual(records[0].id, records[1].id);
        } finally {
            children.forEach(child => {
                child.emit('exit', 0);
                child.emit('close', 0);
            });
            replacementTracker?.dispose();
            firstTracker.dispose();
            spawnStub.restore();
            environmentStub.restore();
            removeDirectorySafely(directory);
        }
    });

    for (const platform of ['linux', 'win32']) {
        test(`PID-less termination remains bounded without a confirmed close on ${platform}`, () => withScopedFakeTimers(async clock => {
            const platformStub = sinon.stub(process, 'platform').value(platform);
            const child = createTestChildProcess(4807);
            Object.defineProperty(child, 'pid', { value: undefined });
            child.kill.returns(false);

            try {
                const termination = terminateCliProcess(child, 'failed spawn', { force: true });
                let settled = false;
                void termination.catch(() => { settled = true; });
                await clock.tickAsync(4999);
                assert.strictEqual(settled, false);

                await clock.tickAsync(1);
                await assert.rejects(termination, platform === 'win32'
                    ? /no process identifier/
                    : /forcefully terminate/);
                assert.strictEqual(child.listenerCount('close'), 0);
            } finally {
                platformStub.restore();
            }
        }));
    }

    test('builds the child environment from the exact CLI command being launched', () => {
        const childProcess = createTestChildProcess(4801);
        const spawnStub = sinon.stub(nodeChildProcess, 'spawn').returns(childProcess);
        const createEnvironmentStub = sinon.stub().returns({});
        const terminalProvider = { createEnvironment: createEnvironmentStub } as unknown as AspireTerminalProvider;

        try {
            spawnCliProcess(terminalProvider, '/repo/a/bin/aspire', ['config', 'info']);

            assert.ok(createEnvironmentStub.calledOnceWith(undefined, undefined, undefined, '/repo/a/bin/aspire'));
        }
        finally {
            spawnStub.restore();
        }
    });

    test('routes process exit and close events to their respective callbacks', () => {
        const childProcess = createTestChildProcess(4803);
        const spawnStub = sinon.stub(nodeChildProcess, 'spawn').returns(childProcess);
        const processExitCallback = sinon.stub();
        const exitCallback = sinon.stub();
        const terminalProvider = { createEnvironment: () => ({}) } as AspireTerminalProvider;

        try {
            spawnCliProcess(terminalProvider, '/repo/a/bin/aspire', ['config', 'info'], {
                processExitCallback,
                exitCallback,
            });

            childProcess.emit('exit', 7);
            sinon.assert.calledOnceWithExactly(processExitCallback, 7);
            sinon.assert.notCalled(exitCallback);

            childProcess.emit('close', 7);
            sinon.assert.calledOnceWithExactly(processExitCallback, 7);
            sinon.assert.calledOnceWithExactly(exitCallback, 7);
        }
        finally {
            spawnStub.restore();
        }
    });

    test('passes the original cmd shim path to createEnvironment on Windows, not cmd.exe', () => {
        const platformStub = sinon.stub(process, 'platform').value('win32');
        const originalComSpec = process.env.ComSpec;
        process.env.ComSpec = 'C:\\Windows\\System32\\cmd.exe';
        const childProcess = createTestChildProcess(4802);
        const spawnStub = sinon.stub(nodeChildProcess, 'spawn').returns(childProcess);
        const createEnvironmentStub = sinon.stub().returns({});
        const terminalProvider = { createEnvironment: createEnvironmentStub } as unknown as AspireTerminalProvider;

        try {
            spawnCliProcess(terminalProvider, 'C:\\repo\\a\\aspire.cmd', ['config', 'info']);

            // createEnvironment must receive the original shim path so the terminal provider
            // can compute correct environment variables relative to the CLI install location.
            assert.ok(createEnvironmentStub.calledOnceWith(undefined, undefined, undefined, 'C:\\repo\\a\\aspire.cmd'));
            // The actual spawn must go through cmd.exe, not the shim directly.
            assert.strictEqual(spawnStub.firstCall.args[0], 'C:\\Windows\\System32\\cmd.exe');
            assert.notStrictEqual(spawnStub.firstCall.args[0], 'C:\\repo\\a\\aspire.cmd');
        }
        finally {
            spawnStub.restore();
            platformStub.restore();

            if (originalComSpec === undefined) {
                delete process.env.ComSpec;
            }
            else {
                process.env.ComSpec = originalComSpec;
            }
        }
    });

    test('launches the CLI on Windows with an uppercase drive letter in its working directory and --apphost value', () => {
        const platformStub = sinon.stub(process, 'platform').value('win32');
        const childProcess = createTestChildProcess(4804);
        const spawnStub = sinon.stub(nodeChildProcess, 'spawn').returns(childProcess);
        const terminalProvider = { createEnvironment: () => ({}) } as AspireTerminalProvider;

        try {
            spawnCliProcess(terminalProvider, 'C:\\repo\\a\\aspire.exe', ['run', '--apphost', 'c:\\work\\app\\app.csproj'], { workingDirectory: 'c:\\work\\app' });

            assert.deepStrictEqual(spawnStub.firstCall.args[1], ['run', '--apphost', 'C:\\work\\app\\app.csproj']);
            assert.strictEqual((spawnStub.firstCall.args[2] as { cwd: string }).cwd, 'C:\\work\\app');
        }
        finally {
            spawnStub.restore();
            platformStub.restore();
        }
    });

    test('creates POSIX process groups only for lifecycle-managed CLI processes', () => {
        const platformStub = sinon.stub(process, 'platform').value('linux');
        const children = [createTestChildProcess(4101), createTestChildProcess(4102)];
        const spawnStub = sinon.stub(nodeChildProcess, 'spawn');
        spawnStub.onFirstCall().returns(children[0]);
        spawnStub.onSecondCall().returns(children[1]);
        const terminalProvider = { createEnvironment: () => ({}) } as AspireTerminalProvider;

        try {
            spawnCliProcess(terminalProvider, '/usr/local/bin/aspire', ['run']);
            spawnCliProcess(terminalProvider, '/usr/local/bin/aspire', ['ls'], { createProcessGroup: true });

            assert.strictEqual(spawnStub.firstCall.args[2]?.detached, false);
            assert.strictEqual(spawnStub.secondCall.args[2]?.detached, true);
        }
        finally {
            spawnStub.restore();
            platformStub.restore();
        }
    });

    test('force kills a POSIX process group after the grace period while its leader is alive', () => withScopedFakeTimers(async clock => {
        const platformStub = sinon.stub(process, 'platform').value('linux');
        const processKillStub = sinon.stub(process, 'kill').returns(true);
        const childProcess = createTestChildProcess(4242);
        const spawnStub = sinon.stub(nodeChildProcess, 'spawn').returns(childProcess);
        const terminalProvider = { createEnvironment: () => ({}) } as AspireTerminalProvider;

        try {
            const child = spawnCliProcess(terminalProvider, '/usr/local/bin/aspire', ['ls'], { createProcessGroup: true });
            const termination = terminateCliProcess(child, 'test Aspire CLI');
            await clock.tickAsync(5000);

            assert.deepStrictEqual(processKillStub.args, [
                [-4242, 'SIGTERM'],
                [-4242, 'SIGKILL'],
            ]);
            assert.strictEqual(childProcess.kill.called, false);

            processKillStub.callsFake((_pid, signal) => {
                if (signal === 0) {
                    throw Object.assign(new Error('No such process'), { code: 'ESRCH' });
                }

                return true;
            });
            await clock.tickAsync(50);
            await termination;
        }
        finally {
            spawnStub.restore();
            processKillStub.restore();
            platformStub.restore();
        }
    }));

    test('force kills surviving POSIX descendants immediately when their leader exits', () => withScopedFakeTimers(async clock => {
        const platformStub = sinon.stub(process, 'platform').value('linux');
        let processGroupAlive = true;
        const noSuchProcess = Object.assign(new Error('No such process'), { code: 'ESRCH' });
        const processKillStub = sinon.stub(process, 'kill').callsFake((_pid, signal) => {
            if (signal === 0 && !processGroupAlive) {
                throw noSuchProcess;
            }

            return true;
        });
        const childProcess = createTestChildProcess(4343);
        const spawnStub = sinon.stub(nodeChildProcess, 'spawn').returns(childProcess);
        const terminalProvider = { createEnvironment: () => ({}) } as AspireTerminalProvider;

        try {
            const child = spawnCliProcess(terminalProvider, '/usr/local/bin/aspire', ['ls'], { createProcessGroup: true });
            const closeListenerCount = childProcess.listenerCount('close');
            const exitListenerCount = childProcess.listenerCount('exit');
            let settled = false;
            const termination = terminateCliProcess(child, 'test Aspire CLI').then(() => { settled = true; });
            childProcess.emit('close', null);
            await clock.tickAsync(0);

            assert.deepStrictEqual(processKillStub.args, [
                [-4343, 'SIGTERM'],
                [-4343, 0],
                [-4343, 'SIGKILL'],
                [-4343, 0],
            ]);
            assert.strictEqual(settled, false, 'Expected termination to wait until the surviving process group exits.');

            processGroupAlive = false;
            await clock.tickAsync(50);
            await termination;
            assert.strictEqual(settled, true);
            assert.strictEqual(childProcess.listenerCount('close'), closeListenerCount);
            assert.strictEqual(childProcess.listenerCount('exit'), exitListenerCount);
            assert.strictEqual(clock.countTimers(), 0);
        }
        finally {
            spawnStub.restore();
            processKillStub.restore();
            platformStub.restore();
        }
    }));

    test('rejects when a POSIX process group remains alive after forced termination', () => withScopedFakeTimers(async clock => {
        const platformStub = sinon.stub(process, 'platform').value('linux');
        const processKillStub = sinon.stub(process, 'kill').returns(true);
        const childProcess = createTestChildProcess(4595);
        const spawnStub = sinon.stub(nodeChildProcess, 'spawn').returns(childProcess);
        const terminalProvider = { createEnvironment: () => ({}) } as AspireTerminalProvider;

        try {
            const child = spawnCliProcess(terminalProvider, '/usr/local/bin/aspire', ['run'], { createProcessGroup: true });
            const closeListenerCount = childProcess.listenerCount('close');
            const exitListenerCount = childProcess.listenerCount('exit');
            let rejection: unknown;
            void terminateCliProcess(child, 'test Aspire CLI', { force: true }).catch(error => { rejection = error; });

            await clock.tickAsync(5000);

            assert.match(String(rejection), /Could not confirm test Aspire CLI process group termination within 5000ms/);
            assert.strictEqual(childProcess.listenerCount('close'), closeListenerCount);
            assert.strictEqual(childProcess.listenerCount('exit'), exitListenerCount);
            assert.strictEqual(clock.countTimers(), 0);
        }
        finally {
            spawnStub.restore();
            processKillStub.restore();
            platformStub.restore();
        }
    }));

    for (const failure of [
        { name: 'signal failure', signalFails: true },
        { name: 'confirmation timeout', signalFails: false },
    ]) {
        test(`retrying POSIX cleanup after ${failure.name} retains process-group ownership`, () => withScopedFakeTimers(async clock => {
            const platformStub = sinon.stub(process, 'platform').value('linux');
            let processGroupAlive = true;
            let signalFails = failure.signalFails;
            const processKillStub = sinon.stub(process, 'kill').callsFake((_pid, signal) => {
                if (signal === 'SIGKILL' && signalFails) {
                    throw Object.assign(new Error('Cannot signal process group'), { code: 'EPERM' });
                }
                if (signal === 0 && !processGroupAlive) {
                    throw Object.assign(new Error('No such process'), { code: 'ESRCH' });
                }
                return true;
            });
            const childProcess = createTestChildProcess(4596);
            const spawnStub = sinon.stub(nodeChildProcess, 'spawn').returns(childProcess);
            const terminalProvider = { createEnvironment: () => ({}) } as AspireTerminalProvider;

            try {
                const child = spawnCliProcess(terminalProvider, 'aspire', ['ps', '--follow'], { createProcessGroup: true });
                const rejection = assert.rejects(terminateCliProcess(child, 'test Aspire CLI', { force: true }));
                await clock.tickAsync(5000);
                await rejection;

                signalFails = false;
                let settled = false;
                const retry = terminateCliProcess(child, 'test Aspire CLI', { force: true }).then(() => { settled = true; });
                assert.deepStrictEqual(processKillStub.args.filter(args => args[1] === 'SIGKILL'), [
                    [-4596, 'SIGKILL'],
                    [-4596, 'SIGKILL'],
                ]);
                sinon.assert.notCalled(childProcess.kill);

                await clock.tickAsync(50);
                assert.strictEqual(settled, false, 'retry must confirm group exit, not just send the signal');
                processGroupAlive = false;
                await clock.tickAsync(50);
                await retry;
                assert.strictEqual(settled, true);
                assert.strictEqual(clock.countTimers(), 0);
            } finally {
                spawnStub.restore();
                processKillStub.restore();
                platformStub.restore();
            }
        }));
    }

    test('does not signal a POSIX process group after it exits with its leader', () => withScopedFakeTimers(async clock => {
        const platformStub = sinon.stub(process, 'platform').value('linux');
        const noSuchProcess = Object.assign(new Error('No such process'), { code: 'ESRCH' });
        const processKillStub = sinon.stub(process, 'kill');
        processKillStub.onFirstCall().returns(true);
        processKillStub.onSecondCall().throws(noSuchProcess);
        const childProcess = createTestChildProcess(4444);
        const spawnStub = sinon.stub(nodeChildProcess, 'spawn').returns(childProcess);
        const terminalProvider = { createEnvironment: () => ({}) } as AspireTerminalProvider;

        try {
            const child = spawnCliProcess(terminalProvider, '/usr/local/bin/aspire', ['ls'], { createProcessGroup: true });
            terminateCliProcess(child, 'test Aspire CLI');
            childProcess.emit('close', null);
            await clock.tickAsync(5000);

            assert.deepStrictEqual(processKillStub.args, [
                [-4444, 'SIGTERM'],
                [-4444, 0],
            ]);
        }
        finally {
            spawnStub.restore();
            processKillStub.restore();
            platformStub.restore();
        }
    }));

    test('force kills surviving POSIX descendants when termination starts after leader exit', () => withScopedFakeTimers(async clock => {
        const platformStub = sinon.stub(process, 'platform').value('linux');
        let processGroupAlive = true;
        const noSuchProcess = Object.assign(new Error('No such process'), { code: 'ESRCH' });
        const processKillStub = sinon.stub(process, 'kill').callsFake((_pid, signal) => {
            if (signal === 0 && !processGroupAlive) {
                throw noSuchProcess;
            }

            return true;
        });
        const childProcess = createTestChildProcess(4545, 0);
        const spawnStub = sinon.stub(nodeChildProcess, 'spawn').returns(childProcess);
        const terminalProvider = { createEnvironment: () => ({}) } as AspireTerminalProvider;

        try {
            const child = spawnCliProcess(terminalProvider, '/usr/local/bin/aspire', ['ls'], { createProcessGroup: true });
            let settled = false;
            const termination = terminateCliProcess(child, 'test Aspire CLI').then(() => { settled = true; });

            assert.deepStrictEqual(processKillStub.args, [
                [-4545, 0],
                [-4545, 'SIGKILL'],
                [-4545, 0],
            ]);
            assert.strictEqual(settled, false, 'Expected termination to wait until the surviving process group exits.');

            processGroupAlive = false;
            await clock.tickAsync(50);
            await termination;
            assert.strictEqual(settled, true);
        }
        finally {
            spawnStub.restore();
            processKillStub.restore();
            platformStub.restore();
        }
    }));

    test('runs Windows cmd wrappers through cmd.exe', () => {
        const platformStub = sinon.stub(process, 'platform').value('win32');
        const originalComSpec = process.env.ComSpec;
        process.env.ComSpec = 'C:\\Windows\\System32\\cmd.exe';

        try {
            const result = getCliSpawnCommand('C:\\Tools\\Aspire CLI\\aspire.cmd', ['config', 'info']);

            assert.strictEqual(result.command, process.env.ComSpec);
            assert.deepStrictEqual(result.args, ['/d', '/v:off', '/s', '/c', '""C:\\Tools\\Aspire CLI\\aspire.cmd" "config" "info""']);
            assert.strictEqual(result.windowsVerbatimArguments, true);
        }
        finally {
            platformStub.restore();

            if (originalComSpec === undefined) {
                delete process.env.ComSpec;
            }
            else {
                process.env.ComSpec = originalComSpec;
            }
        }
    });

    test('quotes hostile arguments when running Windows cmd wrappers', () => {
        const platformStub = sinon.stub(process, 'platform').value('win32');
        const originalComSpec = process.env.ComSpec;
        process.env.ComSpec = 'C:\\Windows\\System32\\cmd.exe';

        try {
            const result = getCliSpawnCommand('C:\\Tools\\Aspire CLI\\aspire.cmd', [
                'resource',
                'api&whoami',
                'echo',
                '--',
                '--message=hello & del C:\\important',
                '--literal="quoted"',
            ]);

            assert.strictEqual(result.command, process.env.ComSpec);
            assert.deepStrictEqual(result.args, [
                '/d',
                '/v:off',
                '/s',
                '/c',
                '""C:\\Tools\\Aspire CLI\\aspire.cmd" "resource" "api&whoami" "echo" "--" "--message=hello & del C:\\important" "--literal=""quoted""""'
            ]);
            assert.strictEqual(result.windowsVerbatimArguments, true);
        }
        finally {
            platformStub.restore();

            if (originalComSpec === undefined) {
                delete process.env.ComSpec;
            }
            else {
                process.env.ComSpec = originalComSpec;
            }
        }
    });

    test('rejects percent sequences that cmd command lines would expand', () => {
        const platformStub = sinon.stub(process, 'platform').value('win32');

        try {
            assert.throws(
                () => getCliSpawnCommand(
                    'C:\\Tools\\Aspire CLI\\aspire.cmd',
                    ['resource', 'api', 'echo', '--', '--path=%PATH%']),
                /Arguments containing %NAME% cannot be forwarded through a Windows \.cmd or \.bat shim/);
        }
        finally {
            platformStub.restore();
        }
    });

    test('allows percent expansion in a command shim path but not its forwarded arguments', () => {
        const result = getCmdShimSpawnCommandWithoutVerbatimArguments(
            'C:\\tools\\%ASPIRE_HOME%\\aspire.cmd',
            ['agent', 'mcp'],
        );

        assert.deepStrictEqual(result.args, [
            '/d',
            '/v:off',
            '/c',
            'C:\\tools\\%ASPIRE_HOME%\\aspire.cmd',
            'agent',
            'mcp',
        ]);
    });

    test('rejects non-verbatim cmd wrappers with multiple tokens requiring libuv quotes', () => {
        assert.throws(
            () => getCmdShimSpawnCommandWithoutVerbatimArguments(
                'C:\\Program Files\\Aspire\\aspire.cmd',
                ['--message=hello world'],
            ),
            /cannot safely quote arguments containing whitespace or quotes/);
    });

    test('rejects empty arguments in non-verbatim cmd wrappers', () => {
        assert.throws(
            () => getCmdShimSpawnCommandWithoutVerbatimArguments(
                'C:\\Program Files\\Aspire\\aspire.cmd',
                ['agent', ''],
            ),
            /cannot safely quote arguments containing whitespace or quotes/);
    });

    // cmd.exe strips carets before a batch file splits `%1`..`%9`, so a caret-escaped space in a
    // forwarded argument would silently become an argument separator. VS Code's own launcher
    // double-quotes any token containing a space, which is the only construction that survives
    // that split, so a shim launch whose tokens are all quotable must bypass the wrapper.
    test('reports a spaced AppHost argument as launchable without the cmd wrapper', () => {
        assert.ok(canVsCodeQuoteCommandShimLaunch(
            'C:\\Users\\a\\.dotnet\\tools\\aspire.cmd',
            ['agent', 'mcp', '--apphost', 'C:\\Users\\a\\src\\My App\\AppHost.csproj'],
        ));
        assert.ok(canVsCodeQuoteCommandShimLaunch(
            'C:\\Program Files\\a&b\\aspire.cmd',
            ['agent', 'mcp', '--apphost', 'C:\\src\\My Apps (2)\\App Host.csproj'],
        ));
    });

    test('reports unquotable command shim launches that still need the cmd wrapper', () => {
        const cases: [string, string[]][] = [
            // A metacharacter without whitespace is left unquoted by VS Code and splits the line.
            ['C:\\tools\\a&b\\aspire.cmd', ['agent', 'mcp']],
            ['C:\\tools\\aspire.cmd', ['agent', 'mcp', '--apphost', 'C:\\repo\\a&b\\AppHost.csproj']],
            // Percent pairs expand inside quotes too, so quoting cannot make them literal.
            ['C:\\tools\\%ASPIRE_HOME%\\aspire.cmd', ['agent', 'mcp']],
            ['C:\\tools\\aspire.cmd', ['agent', 'mcp', '--apphost', 'C:\\repo\\%NAME%\\AppHost.csproj']],
            // Control characters are terminal input before they are shell input.
            ['C:\\tools\\aspire.cmd', ['agent', 'mcp', '--apphost', 'C:\\repo\\a\nb\\AppHost.csproj']],
            ['C:\\tools\\aspire.cmd', ['agent', '']],
            ['C:\\tools\\aspire.cmd', ['agent', 'mcp', '--apphost', 'C:\\repo\\a"b\\AppHost.csproj']],
        ];

        for (const [command, args] of cases) {
            assert.strictEqual(
                canVsCodeQuoteCommandShimLaunch(command, args),
                false,
                `expected '${command}' with args ${JSON.stringify(args)} to require the cmd wrapper`);
        }
    });

    test('runs non-verbatim cmd wrappers from paths combining spaces and metacharacters', function () {
        if (process.platform !== 'win32') {
            this.skip();
        }

        const tempDirectory = fs.mkdtempSync(path.join(os.tmpdir(), 'aspire mcp&a^b(x),c;d-[e]-'));

        try {
            const wrapperPath = path.join(tempDirectory, 'aspire.cmd');
            fs.writeFileSync(wrapperPath, [
                '@echo off',
                'if "%~1"=="echo-argument" (',
                '  echo(%~2',
                '  exit /b 0',
                ')',
                'exit /b 1',
                '',
            ].join('\r\n'));

            const { command, args } = getCmdShimSpawnCommandWithoutVerbatimArguments(
                wrapperPath,
                ['echo-argument', 'mcp-started'],
            );
            const result = spawnSync(command, args, { encoding: 'utf8' });

            assert.strictEqual(result.status, 0, result.stderr);
            assert.strictEqual(result.stdout.trim(), 'mcp-started');
        }
        finally {
            removeDirectorySafely(tempDirectory);
        }
    });

    test('rejects control characters when running Windows cmd wrappers', () => {
        const platformStub = sinon.stub(process, 'platform').value('win32');
        const originalComSpec = process.env.ComSpec;
        process.env.ComSpec = 'C:\\Windows\\System32\\cmd.exe';

        try {
            const cases = [
                {
                    name: 'command path',
                    command: 'C:\\Tools\\Aspire\nCLI\\aspire.cmd',
                    args: ['resource', 'api', 'restart'],
                },
                {
                    name: 'resource name',
                    command: 'C:\\Tools\\Aspire CLI\\aspire.cmd',
                    args: ['resource', 'api\r\nwhoami', 'restart'],
                },
                {
                    name: 'command name',
                    command: 'C:\\Tools\\Aspire CLI\\aspire.bat',
                    args: ['resource', 'api', 'restart\x1b[31m'],
                },
                {
                    name: 'resource command argument',
                    command: 'C:\\Tools\\Aspire CLI\\aspire.cmd',
                    args: ['resource', 'api', 'echo-arguments', '--', '--message=hello\x03world'],
                },
            ];

            for (const { name, command, args } of cases) {
                assert.throws(
                    () => getCliSpawnCommand(command, args),
                    { message: terminalCommandArgumentControlCharacters },
                    name);
            }
        }
        finally {
            platformStub.restore();

            if (originalComSpec === undefined) {
                delete process.env.ComSpec;
            }
            else {
                process.env.ComSpec = originalComSpec;
            }
        }
    });

    test('doubles trailing backslashes when quoting Windows cmd wrapper arguments', () => {
        const platformStub = sinon.stub(process, 'platform').value('win32');
        const originalComSpec = process.env.ComSpec;
        process.env.ComSpec = 'C:\\Windows\\System32\\cmd.exe';

        try {
            const result = getCliSpawnCommand('C:\\Tools\\Aspire CLI\\aspire.cmd', [
                '--path=C:\\temp\\',
                'next',
            ]);

            assert.strictEqual(result.command, process.env.ComSpec);
            assert.deepStrictEqual(result.args, [
                '/d',
                '/v:off',
                '/s',
                '/c',
                String.raw`""C:\Tools\Aspire CLI\aspire.cmd" "--path=C:\temp\\" "next""`
            ]);
            assert.strictEqual(result.windowsVerbatimArguments, true);
        }
        finally {
            platformStub.restore();

            if (originalComSpec === undefined) {
                delete process.env.ComSpec;
            }
            else {
                process.env.ComSpec = originalComSpec;
            }
        }
    });

    test('doubles backslashes before embedded quotes when quoting Windows cmd wrapper arguments', () => {
        const platformStub = sinon.stub(process, 'platform').value('win32');
        const originalComSpec = process.env.ComSpec;
        process.env.ComSpec = 'C:\\Windows\\System32\\cmd.exe';

        try {
            const result = getCliSpawnCommand('C:\\Tools\\Aspire CLI\\aspire.cmd', [
                String.raw`--literal=C:\temp\"quoted"`,
            ]);

            assert.strictEqual(result.command, process.env.ComSpec);
            assert.deepStrictEqual(result.args, [
                '/d',
                '/v:off',
                '/s',
                '/c',
                String.raw`""C:\Tools\Aspire CLI\aspire.cmd" "--literal=C:\temp\\""quoted""""`
            ]);
            assert.strictEqual(result.windowsVerbatimArguments, true);
        }
        finally {
            platformStub.restore();

            if (originalComSpec === undefined) {
                delete process.env.ComSpec;
            }
            else {
                process.env.ComSpec = originalComSpec;
            }
        }
    });

    test('formats final startup timeout when spawning CLI process', () => {
        const message = getCliSpawnDiagnostics(
            '/usr/local/bin/aspire',
            ['run', '--apphost', '/workspace/AppHost.csproj'],
            '/workspace',
            false,
            'debug-session-id',
            {
                [EnvironmentVariables.ASPIRE_CLI_START_TIMEOUT]: '86400',
                ASPIRE_EXTENSION_TOKEN: 'secret-token',
            });

        assert.strictEqual(
            message,
            'Spawning Aspire CLI process: /usr/local/bin/aspire run --apphost /workspace/AppHost.csproj; cwd=/workspace; noDebug=false; debugSessionId=debug-session-id; ASPIRE_CLI_START_TIMEOUT=86400');
        assert.strictEqual(message.includes('secret-token'), false);
    });

    test('redacts command arguments after delimiter from spawn diagnostics', () => {
        const message = getCliSpawnDiagnostics(
            '/usr/local/bin/aspire',
            ['resource', 'database', 'reset-password', '--load-arguments', '--', '--password=s3cr3t'],
            '/workspace',
            undefined,
            undefined,
            {});

        assert.strictEqual(
            message,
            'Spawning Aspire CLI process: /usr/local/bin/aspire resource database reset-password --load-arguments -- <redacted>; cwd=/workspace; noDebug=undefined; debugSessionId=undefined; ASPIRE_CLI_START_TIMEOUT=undefined');
        assert.strictEqual(message.includes('s3cr3t'), false);
    });

    test('merges caller env case-insensitively on Windows', () => {
        const platformStub = sinon.stub(process, 'platform').value('win32');
        const env: Record<string, string | undefined> = {
            [EnvironmentVariables.ASPIRE_CLI_START_TIMEOUT]: '86400',
        };

        try {
            mergeCliSpawnEnvironment(env, [{ name: 'aspire_cli_start_timeout', value: '300' }]);

            assert.strictEqual(env.ASPIRE_CLI_START_TIMEOUT, undefined);
            assert.strictEqual(env.aspire_cli_start_timeout, '300');
        }
        finally {
            platformStub.restore();
        }
    });

    test('formats startup timeout diagnostics case-insensitively on Windows', () => {
        const platformStub = sinon.stub(process, 'platform').value('win32');

        try {
            const message = getCliSpawnDiagnostics(
                'C:\\Tools\\aspire.exe',
                ['run'],
                'C:\\workspace',
                false,
                'debug-session-id',
                {
                    aspire_cli_start_timeout: '300',
                });

            assert.strictEqual(
                message,
                'Spawning Aspire CLI process: C:\\Tools\\aspire.exe run; cwd=C:\\workspace; noDebug=false; debugSessionId=debug-session-id; ASPIRE_CLI_START_TIMEOUT=300');
        }
        finally {
            platformStub.restore();
        }
    });

    test('rejects percent expansion in Windows command shim arguments', () => {
        const platformStub = sinon.stub(process, 'platform').value('win32');

        try {
            assert.throws(
                () => getCliSpawnCommand('C:\\Tools\\aspire.cmd', ['run', '--', '%ASPIRE_SECRET%']),
                /Arguments containing %NAME% cannot be forwarded through a Windows \.cmd or \.bat shim/);
        }
        finally {
            platformStub.restore();
        }
    });

    test('allows a single unmatched percent in Windows command shim arguments', () => {
        const platformStub = sinon.stub(process, 'platform').value('win32');

        try {
            assert.doesNotThrow(
                () => getCliSpawnCommand('C:\\Tools\\aspire.cmd', ['run', '--', '100%']));
        }
        finally {
            platformStub.restore();
        }
    });

    test('rejects percent expansion sequences that span Windows command shim arguments', () => {
        const platformStub = sinon.stub(process, 'platform').value('win32');

        try {
            assert.throws(
                () => getCliSpawnCommand('C:\\Tools\\aspire.cmd', ['run', '--', 'before%', '%after']),
                /Arguments containing %NAME% cannot be forwarded through a Windows \.cmd or \.bat shim/);
        }
        finally {
            platformStub.restore();
        }
    });

    test('waits for taskkill and child close when terminating a Windows process tree', async () => {
        // Regression coverage for the Windows CI break: `terminateCliProcess` deliberately never
        // calls `child.kill` on Windows, because killing the leader there orphans its descendants.
        // A test that asserts on `child.kill` therefore passes on POSIX and fails on Windows.
        const platformStub = sinon.stub(process, 'platform').value('win32');
        const spawned: Array<{ command: string; args: readonly string[] }> = [];
        const taskkillUnref = sinon.stub();
        const taskkillProcess = Object.assign(new EventEmitter(), { unref: taskkillUnref });
        const spawnStub = sinon.stub(nodeChildProcess, 'spawn').callsFake(((command: string, args: readonly string[]) => {
            spawned.push({ command, args });
            return taskkillProcess as unknown as nodeChildProcess.ChildProcessWithoutNullStreams;
        }) as unknown as typeof nodeChildProcess.spawn);
        const child = createTestChildProcess(4747);

        try {
            let settled = false;
            const termination = terminateCliProcess(child, 'test Aspire CLI').then(() => { settled = true; });

            assert.deepStrictEqual(spawned, [{ command: 'taskkill.exe', args: ['/pid', '4747', '/t'] }]);
            assert.strictEqual(child.kill.callCount, 0);
            sinon.assert.notCalled(taskkillUnref);

            child.emit('close', null);
            await Promise.resolve();
            assert.strictEqual(settled, false, 'Expected termination to await taskkill completion after the child closes.');

            taskkillProcess.emit('close', 0);
            await termination;
            assert.strictEqual(settled, true);
            assert.strictEqual(child.listenerCount('close'), 0);
            assert.strictEqual(child.listenerCount('exit'), 0);
            assert.strictEqual(taskkillProcess.listenerCount('close'), 0);
            assert.strictEqual(taskkillProcess.listenerCount('error'), 0);
        }
        finally {
            spawnStub.restore();
            platformStub.restore();
        }
    });

    test('rejects when taskkill does not complete within the bounded deadline', () => withScopedFakeTimers(async clock => {
        const platformStub = sinon.stub(process, 'platform').value('win32');
        const taskkillKill = sinon.stub().returns(true);
        const taskkillProcess = Object.assign(new EventEmitter(), { kill: taskkillKill });
        const spawnStub = sinon.stub(nodeChildProcess, 'spawn').returns(
            taskkillProcess as unknown as nodeChildProcess.ChildProcessWithoutNullStreams);
        const child = createTestChildProcess(4848);

        try {
            let rejection: unknown;
            void terminateCliProcess(child, 'test Aspire CLI', { force: true }).catch(error => { rejection = error; });

            await clock.tickAsync(5000);

            assert.match(String(rejection), /test Aspire CLI did not report exit within 5000ms after taskkill failed and the leader was killed/);
            assert.deepStrictEqual(spawnStub.firstCall.args[1], ['/pid', '4848', '/t', '/f']);
            sinon.assert.calledOnceWithExactly(taskkillKill, 'SIGKILL');
            sinon.assert.calledOnceWithExactly(child.kill, 'SIGKILL');
            assert.strictEqual(child.listenerCount('close'), 0);
            assert.strictEqual(child.listenerCount('exit'), 0);
            assert.strictEqual(taskkillProcess.listenerCount('close'), 0);
            assert.strictEqual(taskkillProcess.listenerCount('error'), 0);
            assert.strictEqual(clock.countTimers(), 0);
        }
        finally {
            spawnStub.restore();
            platformStub.restore();
        }
    }));

    test('best-effort kills the leader but reports failure when taskkill cannot start', () => withScopedFakeTimers(async clock => {
        const platformStub = sinon.stub(process, 'platform').value('win32');
        const taskkillProcess = Object.assign(new EventEmitter(), { kill: sinon.stub().returns(true) });
        const spawnStub = sinon.stub(nodeChildProcess, 'spawn').returns(
            taskkillProcess as unknown as nodeChildProcess.ChildProcessWithoutNullStreams);
        const child = createTestChildProcess(4898);

        try {
            const termination = terminateCliProcess(child, 'test Aspire CLI', { force: true });
            taskkillProcess.emit('error', new Error('spawn failed'));
            await Promise.resolve();
            sinon.assert.calledOnceWithExactly(child.kill, 'SIGKILL');
            (child as unknown as { exitCode: number | null }).exitCode = 1;
            child.emit('close', 1);

            await assert.rejects(
                termination,
                /Failed to run taskkill for test Aspire CLI \(PID 4898\): spawn failed/);
            assert.strictEqual(child.listenerCount('close'), 0);
            assert.strictEqual(child.listenerCount('exit'), 0);
            assert.strictEqual(taskkillProcess.listenerCount('close'), 0);
            assert.strictEqual(taskkillProcess.listenerCount('error'), 0);
            assert.strictEqual(clock.countTimers(), 0);
        }
        finally {
            spawnStub.restore();
            platformStub.restore();
        }
    }));

    test('escalates a nonzero graceful taskkill result to forced tree termination', async () => {
        const platformStub = sinon.stub(process, 'platform').value('win32');
        const gracefulTaskkill = Object.assign(new EventEmitter(), { kill: sinon.stub().returns(true) });
        const forcedTaskkill = Object.assign(new EventEmitter(), { kill: sinon.stub().returns(true) });
        const spawnStub = sinon.stub(nodeChildProcess, 'spawn');
        spawnStub.onFirstCall().returns(gracefulTaskkill as unknown as nodeChildProcess.ChildProcessWithoutNullStreams);
        spawnStub.onSecondCall().returns(forcedTaskkill as unknown as nodeChildProcess.ChildProcessWithoutNullStreams);
        const child = createTestChildProcess(4949);

        try {
            const termination = terminateCliProcess(child, 'test Aspire CLI');
            gracefulTaskkill.emit('close', 5);
            await new Promise(resolve => setImmediate(resolve));
            assert.deepStrictEqual(spawnStub.secondCall.args[1], ['/pid', '4949', '/t', '/f']);

            (child as unknown as { exitCode: number | null }).exitCode = 1;
            child.emit('close', 1);
            forcedTaskkill.emit('close', 0);
            await termination;
            sinon.assert.notCalled(child.kill);
            assert.strictEqual(child.listenerCount('close'), 0);
            assert.strictEqual(child.listenerCount('exit'), 0);
            assert.strictEqual(gracefulTaskkill.listenerCount('close'), 0);
            assert.strictEqual(gracefulTaskkill.listenerCount('error'), 0);
            assert.strictEqual(forcedTaskkill.listenerCount('close'), 0);
            assert.strictEqual(forcedTaskkill.listenerCount('error'), 0);
        }
        finally {
            spawnStub.restore();
            platformStub.restore();
        }
    });

    test('does not re-target a PID after taskkill reports that it no longer exists', async () => {
        const platformStub = sinon.stub(process, 'platform').value('win32');
        const taskkillProcess = Object.assign(new EventEmitter(), { kill: sinon.stub().returns(true) });
        const spawnStub = sinon.stub(nodeChildProcess, 'spawn').returns(
            taskkillProcess as unknown as nodeChildProcess.ChildProcessWithoutNullStreams);
        const child = createTestChildProcess(4999);

        try {
            const termination = terminateCliProcess(child, 'test Aspire CLI', { force: true });
            taskkillProcess.emit('close', 128);
            await new Promise(resolve => setImmediate(resolve));

            sinon.assert.calledOnce(spawnStub);
            assert.deepStrictEqual(spawnStub.firstCall.args[1], ['/pid', '4999', '/t', '/f']);
            sinon.assert.notCalled(child.kill);

            (child as unknown as { exitCode: number | null }).exitCode = 0;
            child.emit('close', 0);
            await termination;
        }
        finally {
            spawnStub.restore();
            platformStub.restore();
        }
    });

    test('does not re-target a PID when forced taskkill escalation reports that it no longer exists', async () => {
        const platformStub = sinon.stub(process, 'platform').value('win32');
        const gracefulTaskkill = Object.assign(new EventEmitter(), { kill: sinon.stub().returns(true) });
        const forcedTaskkill = Object.assign(new EventEmitter(), { kill: sinon.stub().returns(true) });
        const spawnStub = sinon.stub(nodeChildProcess, 'spawn');
        spawnStub.onFirstCall().returns(gracefulTaskkill as unknown as nodeChildProcess.ChildProcessWithoutNullStreams);
        spawnStub.onSecondCall().returns(forcedTaskkill as unknown as nodeChildProcess.ChildProcessWithoutNullStreams);
        const child = createTestChildProcess(5049);

        try {
            const termination = terminateCliProcess(child, 'test Aspire CLI');
            gracefulTaskkill.emit('close', 5);
            await new Promise(resolve => setImmediate(resolve));
            forcedTaskkill.emit('close', 128);
            await new Promise(resolve => setImmediate(resolve));

            sinon.assert.calledTwice(spawnStub);
            assert.deepStrictEqual(spawnStub.secondCall.args[1], ['/pid', '5049', '/t', '/f']);
            sinon.assert.notCalled(child.kill);

            (child as unknown as { exitCode: number | null }).exitCode = 0;
            child.emit('close', 0);
            await termination;
        }
        finally {
            spawnStub.restore();
            platformStub.restore();
        }
    });

    test('accepts a nonzero taskkill result when the target process already exited', async () => {
        const platformStub = sinon.stub(process, 'platform').value('win32');
        const taskkillProcess = Object.assign(new EventEmitter(), { kill: sinon.stub().returns(true) });
        const spawnStub = sinon.stub(nodeChildProcess, 'spawn').returns(
            taskkillProcess as unknown as nodeChildProcess.ChildProcessWithoutNullStreams);
        const child = createTestChildProcess(5050);

        try {
            const termination = terminateCliProcess(child, 'test Aspire CLI', { force: true });
            (child as unknown as { exitCode: number | null }).exitCode = 0;
            child.emit('close', 0);
            taskkillProcess.emit('close', 128);

            await termination;
            sinon.assert.notCalled(child.kill);
            assert.strictEqual(child.listenerCount('close'), 0);
            assert.strictEqual(child.listenerCount('exit'), 0);
            assert.strictEqual(taskkillProcess.listenerCount('close'), 0);
            assert.strictEqual(taskkillProcess.listenerCount('error'), 0);
        }
        finally {
            spawnStub.restore();
            platformStub.restore();
        }
    });

    test('accepts a failed taskkill when the leader already finished on its own before its exit was observed', () => withScopedFakeTimers(async clock => {
        // Windows denies TerminateProcess for a process that is already exiting, so a forced taskkill
        // that races a short-lived CLI command's own successful exit fails before Node observes the exit.
        const platformStub = sinon.stub(process, 'platform').value('win32');
        const taskkillProcess = Object.assign(new EventEmitter(), { kill: sinon.stub().returns(true) });
        const spawnStub = sinon.stub(nodeChildProcess, 'spawn').returns(
            taskkillProcess as unknown as nodeChildProcess.ChildProcessWithoutNullStreams);
        const child = createTestChildProcess(5100);
        // libuv reports ESRCH, and ChildProcess.kill returns false, once the process has already exited.
        child.kill.returns(false);

        try {
            let settled: 'resolved' | 'rejected' | undefined;
            let rejection: unknown;
            const termination = terminateCliProcess(child, 'test Aspire CLI', { force: true }).then(
                () => { settled = 'resolved'; },
                error => { settled = 'rejected'; rejection = error; });
            taskkillProcess.emit('close', 255);
            await clock.tickAsync(0);
            sinon.assert.calledOnceWithExactly(child.kill, 'SIGKILL');

            (child as unknown as { exitCode: number | null }).exitCode = 0;
            child.emit('exit', 0, null);
            child.emit('close', 0, null);
            await clock.tickAsync(0);
            await termination;

            assert.strictEqual(settled, 'resolved', `Expected the natural exit to satisfy termination, but got: ${String(rejection)}`);
            sinon.assert.calledOnce(spawnStub);
            assert.deepStrictEqual(spawnStub.firstCall.args[1], ['/pid', '5100', '/t', '/f']);
            assert.strictEqual(child.listenerCount('close'), 0);
            assert.strictEqual(child.listenerCount('exit'), 0);
            assert.strictEqual(taskkillProcess.listenerCount('close'), 0);
            assert.strictEqual(taskkillProcess.listenerCount('error'), 0);
            assert.strictEqual(clock.countTimers(), 0);
        }
        finally {
            spawnStub.restore();
            platformStub.restore();
        }
    }));

    test('preserves a failed taskkill when the leader was terminated rather than finishing on its own', () => withScopedFakeTimers(async clock => {
        const platformStub = sinon.stub(process, 'platform').value('win32');
        const taskkillProcess = Object.assign(new EventEmitter(), { kill: sinon.stub().returns(true) });
        const spawnStub = sinon.stub(nodeChildProcess, 'spawn').returns(
            taskkillProcess as unknown as nodeChildProcess.ChildProcessWithoutNullStreams);
        const child = createTestChildProcess(5101);
        child.kill.returns(false);

        try {
            let rejection: unknown;
            const termination = terminateCliProcess(child, 'test Aspire CLI', { force: true }).catch(error => { rejection = error; });
            taskkillProcess.emit('close', 255);
            await clock.tickAsync(0);

            // taskkill /f terminates the leader with exit code 1. Its descendants are not proven gone.
            (child as unknown as { exitCode: number | null }).exitCode = 1;
            child.emit('exit', 1, null);
            child.emit('close', 1, null);
            await clock.tickAsync(0);
            await termination;

            assert.match(String(rejection), /taskkill for test Aspire CLI exited with code 255 while PID 5101 remained live/);
            assert.strictEqual(child.listenerCount('close'), 0);
            assert.strictEqual(child.listenerCount('exit'), 0);
            assert.strictEqual(clock.countTimers(), 0);
        }
        finally {
            spawnStub.restore();
            platformStub.restore();
        }
    }));

    test('rejects when a Windows child does not close after successful taskkill', () => withScopedFakeTimers(async clock => {
        const platformStub = sinon.stub(process, 'platform').value('win32');
        const taskkillProcess = Object.assign(new EventEmitter(), { kill: sinon.stub().returns(true) });
        const spawnStub = sinon.stub(nodeChildProcess, 'spawn').returns(
            taskkillProcess as unknown as nodeChildProcess.ChildProcessWithoutNullStreams);
        const child = createTestChildProcess(5151);

        try {
            let rejection: unknown;
            void terminateCliProcess(child, 'test Aspire CLI', { force: true }).catch(error => { rejection = error; });
            taskkillProcess.emit('close', 0);

            await clock.tickAsync(5000);

            assert.match(String(rejection), /test Aspire CLI did not report exit within 5000ms after taskkill succeeded/);
            assert.deepStrictEqual(spawnStub.firstCall.args[1], ['/pid', '5151', '/t', '/f']);
            sinon.assert.notCalled(child.kill);
            assert.strictEqual(child.listenerCount('close'), 0);
            assert.strictEqual(child.listenerCount('exit'), 0);
            assert.strictEqual(taskkillProcess.listenerCount('close'), 0);
            assert.strictEqual(taskkillProcess.listenerCount('error'), 0);
            assert.strictEqual(clock.countTimers(), 0);
        }
        finally {
            spawnStub.restore();
            platformStub.restore();
        }
    }));

    test('force terminates a POSIX process group immediately without waiting for the grace period', () => withScopedFakeTimers(async clock => {
        const platformStub = sinon.stub(process, 'platform').value('linux');
        let processGroupAlive = true;
        const noSuchProcess = Object.assign(new Error('No such process'), { code: 'ESRCH' });
        const processKillStub = sinon.stub(process, 'kill').callsFake((_pid, signal) => {
            if (signal === 0 && !processGroupAlive) {
                throw noSuchProcess;
            }

            return true;
        });
        const childProcess = createTestChildProcess(4646);
        const spawnStub = sinon.stub(nodeChildProcess, 'spawn').returns(childProcess);
        const terminalProvider = { createEnvironment: () => ({}) } as AspireTerminalProvider;

        try {
            const child = spawnCliProcess(terminalProvider, '/usr/local/bin/aspire', ['run'], { createProcessGroup: true });
            let settled = false;
            const termination = terminateCliProcess(child, 'test Aspire CLI', { force: true }).then(() => { settled = true; });

            // No SIGTERM and no escalation timer: a caller that is itself shutting down cannot rely
            // on an `unref`'d timer still being there five seconds later.
            assert.deepStrictEqual(processKillStub.args, [
                [-4646, 'SIGKILL'],
            ]);
            await clock.tickAsync(50);
            assert.strictEqual(settled, false, 'Expected forced termination to confirm that the process group exited.');

            processGroupAlive = false;
            await clock.tickAsync(50);
            await termination;
            assert.strictEqual(settled, true);
            assert.deepStrictEqual(processKillStub.args, [
                [-4646, 'SIGKILL'],
                [-4646, 0],
                [-4646, 0],
            ]);
        }
        finally {
            spawnStub.restore();
            processKillStub.restore();
            platformStub.restore();
        }
    }));
});

function buildAuxv(entries: ReadonlyArray<readonly [number, number]>, entrySize: 8 | 16): Buffer {
    // One trailing all-zero entry stands in for AT_NULL, matching the real payload's terminator.
    const buffer = Buffer.alloc(entrySize * (entries.length + 1));
    entries.forEach(([type, value], index) => {
        const offset = index * entrySize;
        if (entrySize === 16) {
            buffer.writeBigUInt64LE(BigInt(type), offset);
            buffer.writeBigUInt64LE(BigInt(value), offset + 8);
        } else {
            buffer.writeUInt32LE(type, offset);
            buffer.writeUInt32LE(value, offset + 4);
        }
    });
    return buffer;
}

function createTestChildProcess(pid: number, exitCode: number | null = null): nodeChildProcess.ChildProcessWithoutNullStreams & { kill: sinon.SinonStub } {
    const kill = sinon.stub().returns(true);
    return Object.assign(new EventEmitter(), {
        stdin: new PassThrough(),
        stdout: new PassThrough(),
        stderr: new PassThrough(),
        killed: false,
        exitCode,
        signalCode: null,
        pid,
        kill,
    }) as unknown as nodeChildProcess.ChildProcessWithoutNullStreams & { kill: sinon.SinonStub };
}
