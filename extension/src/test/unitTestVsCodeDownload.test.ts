import * as assert from 'assert';
import * as path from 'path';

interface UnitTestDownloadModule {
    downloadWithRetries(
        download: (options: { version: string }) => Promise<string>,
        options: { version: string },
        retry: {
            attempts: number;
            retryDelayMs: number;
            sleep: (milliseconds: number) => Promise<void>;
            warn: (message: string) => void;
        }): Promise<string>;
}

const extensionRoot = path.resolve(__dirname, '..', '..');
const { downloadWithRetries } = require(path.join(extensionRoot, 'scripts', 'download-unit-test-vscode.cjs')) as UnitTestDownloadModule;

suite('Unit-test VS Code download retry', () => {
    function createRetryOptions() {
        const sleeps: number[] = [];
        const warnings: string[] = [];
        return {
            sleeps,
            warnings,
            retry: {
                attempts: 3,
                retryDelayMs: 100,
                sleep: async (milliseconds: number) => { sleeps.push(milliseconds); },
                warn: (message: string) => { warnings.push(message); },
            },
        };
    }

    test('recovers when the releases service returns a body that is not JSON', async () => {
        const { retry, sleeps, warnings } = createRetryOptions();
        let calls = 0;

        const result = await downloadWithRetries(async options => {
            calls++;
            if (calls === 1) {
                throw new SyntaxError('Unexpected token < in JSON at position 0');
            }

            return `/cache/vscode-${options.version}`;
        }, { version: '1.131.0' }, retry);

        assert.strictEqual(result, '/cache/vscode-1.131.0');
        assert.strictEqual(calls, 2);
        assert.deepStrictEqual(sleeps, [100]);
        assert.strictEqual(warnings.length, 1);
        assert.ok(warnings[0].includes('attempt 1/3'));
        assert.ok(warnings[0].includes('Unexpected token'));
    });

    test('rethrows the last error once the attempts run out', async () => {
        const { retry, sleeps } = createRetryOptions();
        let calls = 0;

        await assert.rejects(
            downloadWithRetries(async () => {
                calls++;
                throw new Error(`failure ${calls}`);
            }, { version: '1.131.0' }, retry),
            /failure 3/);

        assert.strictEqual(calls, 3);
        assert.deepStrictEqual(sleeps, [100, 200]);
    });

    test('does not wait or warn when the first attempt succeeds', async () => {
        const { retry, sleeps, warnings } = createRetryOptions();

        await downloadWithRetries(async () => '/cache/vscode', { version: '1.131.0' }, retry);

        assert.deepStrictEqual(sleeps, []);
        assert.deepStrictEqual(warnings, []);
    });
});
