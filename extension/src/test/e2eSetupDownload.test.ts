import * as assert from 'assert';
import * as path from 'path';

interface SetupDownloadCall {
    command: string;
    args: string[];
    env: Record<string, string>;
    options: { timeout: number; terminateOrphansUnder: string };
}

interface SetupDownloadModule {
    downloadSetupArtifacts(options: {
        env: Record<string, string | undefined>;
        nodeExecutable: string;
        extesterCli: string;
        vscodeVersion: string;
        downloadDirectory: string;
        extestEnv: Record<string, string>;
        beforeRetry: () => void;
        execute: (command: string, args: string[], env: Record<string, string>, options: SetupDownloadCall['options']) => void;
        logStep: (title: string) => void;
        sleep: (milliseconds: number) => void;
    }): void;
}

const extensionRoot = path.resolve(__dirname, '..', '..');
const setupDownload = require(path.join(extensionRoot, 'scripts', 'e2e-setup-download.js')) as SetupDownloadModule;

const rateLimited = () => new Error('HTTP 429 from raw.githubusercontent.com');

/**
 * Runs the runner's download step with a fake downloader that fails the first `failures[step]`
 * attempts of each ExTester command, and a fake sleep that records the waits instead of blocking.
 */
function runSetupDownload(env: Record<string, string | undefined>, failures: Record<string, number>) {
    const calls: SetupDownloadCall[] = [];
    const attemptsByCommand = new Map<string, number>();
    const sleeps: number[] = [];
    const steps: string[] = [];
    let cleanups = 0;
    let error: unknown;

    try {
        setupDownload.downloadSetupArtifacts({
            env,
            nodeExecutable: 'node-under-test',
            extesterCli: 'extester-cli.js',
            vscodeVersion: '1.130.0',
            downloadDirectory: '/downloads',
            extestEnv: { CODE_VERSION: '1.130.0' },
            beforeRetry: () => { cleanups++; },
            execute: (command, args, executeEnv, options) => {
                calls.push({ command, args, env: executeEnv, options });
                const extesterCommand = args[1];
                const attempt = (attemptsByCommand.get(extesterCommand) ?? 0) + 1;
                attemptsByCommand.set(extesterCommand, attempt);
                if (attempt <= (failures[extesterCommand] ?? 0)) {
                    throw rateLimited();
                }
            },
            logStep: title => steps.push(title),
            sleep: milliseconds => sleeps.push(milliseconds),
        });
    }
    catch (caught) {
        error = caught;
    }

    return { calls, sleeps, steps, cleanups, error, attempts: Object.fromEntries(attemptsByCommand) };
}

suite('E2E setup download wiring', () => {
    test('uses five attempts with doubling waits by default and recovers on the last one', () => {
        const result = runSetupDownload({}, { 'get-chromedriver': 4 });

        assert.strictEqual(result.error, undefined);
        assert.deepStrictEqual(result.attempts, { 'get-vscode': 1, 'get-chromedriver': 5 });
        assert.deepStrictEqual(result.sleeps, [15000, 30000, 60000, 120000]);
        assert.strictEqual(result.cleanups, 4);
        assert.deepStrictEqual(result.steps, ['Downloading VS Code', 'Downloading ChromeDriver']);
    });

    test('gives up after the default attempts and never reaches ChromeDriver when VS Code keeps failing', () => {
        const result = runSetupDownload({}, { 'get-vscode': 99 });

        assert.ok(result.error instanceof Error && result.error.message.includes('429'));
        assert.deepStrictEqual(result.attempts, { 'get-vscode': 5 });
        assert.deepStrictEqual(result.sleeps, [15000, 30000, 60000, 120000]);
    });

    test('passes the ExTester command, storage, version, environment and bounds to every attempt', () => {
        const result = runSetupDownload({}, { 'get-chromedriver': 1 });

        assert.deepStrictEqual(result.calls.map(call => call.args), [
            ['extester-cli.js', 'get-vscode', '--storage', '/downloads', '--code_version', '1.130.0'],
            ['extester-cli.js', 'get-chromedriver', '--storage', '/downloads', '--code_version', '1.130.0'],
            ['extester-cli.js', 'get-chromedriver', '--storage', '/downloads', '--code_version', '1.130.0'],
        ]);
        for (const call of result.calls) {
            assert.strictEqual(call.command, 'node-under-test');
            assert.deepStrictEqual(call.env, { CODE_VERSION: '1.130.0' });
            assert.deepStrictEqual(call.options.timeout, 240000);
            assert.strictEqual(call.options.terminateOrphansUnder, '/downloads');
        }
    });

    test('honours the attempt, delay, backoff and timeout overrides', () => {
        const result = runSetupDownload({
            ASPIRE_EXTENSION_E2E_SETUP_DOWNLOAD_RETRY_ATTEMPTS: '3',
            ASPIRE_EXTENSION_E2E_SETUP_DOWNLOAD_RETRY_DELAY_MS: '100',
            ASPIRE_EXTENSION_E2E_SETUP_DOWNLOAD_RETRY_BACKOFF_FACTOR: '3',
            ASPIRE_EXTENSION_E2E_SETUP_DOWNLOAD_TIMEOUT_MS: '5000',
        }, { 'get-vscode': 99 });

        assert.ok(result.error instanceof Error);
        assert.deepStrictEqual(result.attempts, { 'get-vscode': 3 });
        assert.deepStrictEqual(result.sleeps, [100, 300]);
        assert.deepStrictEqual(result.calls.map(call => call.options.timeout), [5000, 5000, 5000]);
    });

    test('keeps a fixed delay when the backoff factor is 1 and caps growth for raised attempt counts', () => {
        const fixed = runSetupDownload({ ASPIRE_EXTENSION_E2E_SETUP_DOWNLOAD_RETRY_BACKOFF_FACTOR: '1' }, { 'get-vscode': 99 });
        assert.deepStrictEqual(fixed.sleeps, [15000, 15000, 15000, 15000]);

        const raised = runSetupDownload({ ASPIRE_EXTENSION_E2E_SETUP_DOWNLOAD_RETRY_ATTEMPTS: '8' }, { 'get-vscode': 99 });
        assert.deepStrictEqual(raised.sleeps, [15000, 30000, 60000, 120000, 120000, 120000, 120000]);
    });

    test('rejects a setting that is not a positive integer before downloading anything', () => {
        for (const name of [
            'ASPIRE_EXTENSION_E2E_SETUP_DOWNLOAD_RETRY_ATTEMPTS',
            'ASPIRE_EXTENSION_E2E_SETUP_DOWNLOAD_RETRY_DELAY_MS',
            'ASPIRE_EXTENSION_E2E_SETUP_DOWNLOAD_RETRY_BACKOFF_FACTOR',
            'ASPIRE_EXTENSION_E2E_SETUP_DOWNLOAD_TIMEOUT_MS',
        ]) {
            const result = runSetupDownload({ [name]: '0.5' }, {});

            assert.ok(result.error instanceof Error && result.error.message.includes(name), name);
            assert.strictEqual(result.calls.length, 0, name);
        }
    });
});
