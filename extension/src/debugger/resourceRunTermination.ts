// How long a session end without a known exit code waits for onExit.
export const sessionEndExitCodeGracePeriodMs = 1000;

type Phase = 'running' | 'restartRequested' | 'awaitingRelaunch' | 'reported';

/**
 * Decides when a resource debug session has really ended and reports it once.
 *
 * Lives per VS Code session ID rather than per adapter tracker: a non-native restart ends the
 * session and relaunches it with the same ID and a new tracker, and that must not end the run.
 */
export class ResourceRunTermination {
    private _phase: Phase = 'running';
    private _debuggeeExitCode: number | undefined;
    private _gracePeriodTimer: ReturnType<typeof setTimeout> | undefined;

    /**
     * @param _report Called once with the exit code, or `undefined` when it is unknown.
     */
    constructor(private readonly _report: (exitCode: number | undefined) => void) {
    }

    onDebuggeeProcess(): void {
        // A new process invalidates the exit code of the previous one.
        this._debuggeeExitCode = undefined;
    }

    onDebuggeeExited(exitCode: number): void {
        this._debuggeeExitCode = exitCode;
    }

    /**
     * VS Code sends `terminate` or `disconnect` with `restart: true` before a non-native restart.
     */
    onRestartRequested(): void {
        if (this._phase === 'running') {
            this._phase = 'restartRequested';
        }
    }

    /**
     * A new adapter tracker was created for the same session ID.
     */
    onRelaunched(): void {
        if (this._phase === 'reported') {
            return;
        }

        this._clearGracePeriod();
        this._debuggeeExitCode = undefined;
        this._phase = 'running';
    }

    onAdapterExited(adapterExitCode: number | undefined): void {
        if (this._phase === 'running') {
            this._reportNow(this._debuggeeExitCode ?? adapterExitCode ?? 0);
        }
    }

    onSessionEnded(): void {
        switch (this._phase) {
            case 'running':
                if (this._debuggeeExitCode !== undefined) {
                    this._reportNow(this._debuggeeExitCode);
                }
                else {
                    // onExit can still bring the real code: on Unix, VS Code's
                    // ExecutableDebugAdapter.stopSession sends SIGTERM without waiting for the exit.
                    this._gracePeriodTimer ??= setTimeout(() => this._reportNow(undefined), sessionEndExitCodeGracePeriodMs);
                }
                break;
            case 'restartRequested':
                this._phase = 'awaitingRelaunch';
                break;
            case 'awaitingRelaunch':
                // VS Code ends the session a second time when the relaunch fails.
                this._reportNow(this._debuggeeExitCode);
                break;
        }
    }

    /**
     * Reports a run that is waiting for onExit instead of dropping it.
     */
    dispose(): void {
        if (this._gracePeriodTimer !== undefined) {
            this._reportNow(undefined);
        }
    }

    private _reportNow(exitCode: number | undefined): void {
        if (this._phase === 'reported') {
            return;
        }

        this._phase = 'reported';
        this._clearGracePeriod();
        this._report(exitCode);
    }

    private _clearGracePeriod(): void {
        if (this._gracePeriodTimer !== undefined) {
            clearTimeout(this._gracePeriodTimer);
            this._gracePeriodTimer = undefined;
        }
    }
}
