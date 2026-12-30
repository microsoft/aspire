const fs = require('node:fs/promises');
const { spawnSync } = require('node:child_process');
const backport = require('../../../.github/workflows/backport.js');

// Mirrors the subset of @actions/exec that backport.js uses: exec() and getExecOutput() throw on a
// non-zero exit code, and exec() streams output to the optional stdout/stderr listeners.
function run(command, args, options) {
    const result = spawnSync(command, args, { encoding: 'utf8' });
    options?.listeners?.stdout?.(Buffer.from(result.stdout ?? ''));
    options?.listeners?.stderr?.(Buffer.from(result.stderr ?? ''));
    if (result.status !== 0) {
        throw new Error(`The process '${command}' failed with exit code ${result.status}`);
    }

    return result;
}

const exec = {
    exec: async (command, args, options) => {
        run(command, args, options);
        return 0;
    },
    getExecOutput: async (command, args) => {
        const result = run(command, args);
        return { exitCode: 0, stdout: result.stdout, stderr: result.stderr };
    },
};

async function main() {
    const inputPath = process.argv[2];
    if (!inputPath) {
        throw new Error('Expected the input payload file path as the first argument.');
    }

    const request = JSON.parse(await fs.readFile(inputPath, 'utf8'));
    const result = await dispatch(request.operation, request.payload ?? {});
    process.stdout.write(JSON.stringify({ result }));
}

async function dispatch(operation, payload) {
    switch (operation) {
        case 'getBackportCommit':
            return backport.getBackportCommit(payload.pullRequest);

        case 'applyBackport':
            process.chdir(payload.repoPath);
            return await backport.applyBackport(exec, payload.mergeCommitSha);

        default:
            throw new Error(`Unsupported operation '${operation}'.`);
    }
}

main().catch(error => {
    process.stderr.write(`${error.stack ?? error}\n`);
    process.exitCode = 1;
});
