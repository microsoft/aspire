import * as assert from 'assert';
import fs = require('fs');
import * as os from 'os';
import * as path from 'path';
import * as sinon from 'sinon';
import { readCliLogs } from '../test-e2e/helpers/logs';

const textFileSystem: { readFileSync(file: fs.PathOrFileDescriptor, encoding: BufferEncoding): string } = fs;

suite('Extension E2E CLI logs', () => {
    let runRoot: string;
    let logPath: string;
    let previousRunRoot: string | undefined;
    const sandbox = sinon.createSandbox();

    setup(() => {
        previousRunRoot = process.env.ASPIRE_EXTENSION_E2E_RUN_ROOT;
        runRoot = fs.mkdtempSync(path.join(os.tmpdir(), 'aspire-e2e-logs-'));
        process.env.ASPIRE_EXTENSION_E2E_RUN_ROOT = runRoot;
        const logsRoot = path.join(runRoot, 'aspire-home', 'logs');
        fs.mkdirSync(logsRoot, { recursive: true });
        logPath = path.join(logsRoot, 'cli-pruned.log');
        fs.writeFileSync(logPath, 'pruned log');
        fs.writeFileSync(path.join(logsRoot, 'cli-retained.log'), 'retained log');
    });

    teardown(() => {
        sandbox.restore();
        if (previousRunRoot === undefined) {
            delete process.env.ASPIRE_EXTENSION_E2E_RUN_ROOT;
        } else {
            process.env.ASPIRE_EXTENSION_E2E_RUN_ROOT = previousRunRoot;
        }

        fs.rmSync(runRoot, { recursive: true, force: true });
    });

    test('retains readable logs when another log is pruned after enumeration', () => {
        const readFileSync = textFileSystem.readFileSync;
        sandbox.stub(textFileSystem, 'readFileSync').callsFake((file, encoding) => {
            if (file === logPath) {
                fs.unlinkSync(logPath);
            }

            return readFileSync(file, encoding);
        });

        assert.strictEqual(readCliLogs(), 'retained log');
    });

    test('propagates read failures other than a missing file', () => {
        const failure = Object.assign(new Error('CLI log access denied'), { code: 'EACCES' });
        const readFileSync = textFileSystem.readFileSync;
        const readStub = sandbox.stub(textFileSystem, 'readFileSync').callsFake(readFileSync);
        readStub.withArgs(logPath, 'utf8').throws(failure);

        assert.throws(() => readCliLogs(), error => error === failure);
    });
});
