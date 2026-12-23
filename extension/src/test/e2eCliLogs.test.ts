import * as assert from 'assert';
import fs from 'fs';
import * as os from 'os';
import * as path from 'path';
import * as sinon from 'sinon';
import { readCliLogs } from '../test-e2e/helpers/logs';

suite('E2E CLI log reader', () => {
    let runRoot: string;
    let logsRoot: string;
    let previousRunRoot: string | undefined;

    setup(() => {
        previousRunRoot = process.env.ASPIRE_EXTENSION_E2E_RUN_ROOT;
        runRoot = fs.mkdtempSync(path.join(fs.realpathSync(os.tmpdir()), 'aspire-e2e-cli-logs-'));
        logsRoot = path.join(runRoot, 'aspire-home', 'logs');
        fs.mkdirSync(logsRoot, { recursive: true });
        process.env.ASPIRE_EXTENSION_E2E_RUN_ROOT = runRoot;
    });

    teardown(() => {
        sinon.restore();
        if (previousRunRoot === undefined) {
            delete process.env.ASPIRE_EXTENSION_E2E_RUN_ROOT;
        } else {
            process.env.ASPIRE_EXTENSION_E2E_RUN_ROOT = previousRunRoot;
        }

        fs.rmSync(runRoot, { recursive: true, force: true });
    });

    test('readCliLogs returns the contents of every CLI log', () => {
        fs.writeFileSync(path.join(logsRoot, 'cli_a.log'), 'first\n');
        fs.writeFileSync(path.join(logsRoot, 'cli_b.log'), 'second\n');
        fs.writeFileSync(path.join(logsRoot, 'ignored.txt'), 'not a log\n');

        assert.strictEqual(readCliLogs(), 'first\n\nsecond\n');
    });

    test('readCliLogs skips a log the CLI deletes after it was listed', () => {
        const vanishingLog = path.join(logsRoot, 'cli_a.log');
        fs.writeFileSync(vanishingLog, 'discarded after a successful command\n');
        fs.writeFileSync(path.join(logsRoot, 'cli_b.log'), 'kept\n');

        const readFileSync = fs.readFileSync;
        sinon.stub(fs, 'readFileSync').callsFake(((file: fs.PathOrFileDescriptor, options?: unknown) => {
            if (file === vanishingLog) {
                fs.rmSync(vanishingLog);
            }

            return (readFileSync as (file: fs.PathOrFileDescriptor, options?: unknown) => string | Buffer)(file, options);
        }) as typeof fs.readFileSync);

        assert.strictEqual(readCliLogs(), '\nkept\n');
    });

    test('readCliLogs still reports read errors other than a missing file', () => {
        fs.writeFileSync(path.join(logsRoot, 'cli_a.log'), 'unused\n');
        sinon.stub(fs, 'readFileSync').throws(Object.assign(new Error('permission denied'), { code: 'EACCES' }));

        assert.throws(() => readCliLogs(), /permission denied/);
    });
});
