const fs = require('node:fs/promises');
const helper = require('../../../.github/workflows/pr-skills-check/pr-skills-check.js');

async function main() {
    const inputPath = process.argv[2];
    if (!inputPath) {
        throw new Error('Expected the input payload file path as the first argument.');
    }

    const request = JSON.parse(await fs.readFile(inputPath, 'utf8'));
    process.stdout.write(JSON.stringify({ result: dispatch(request.operation, request.payload ?? {}) }));
}

function dispatch(operation, payload) {
    switch (operation) {
        case 'findExistingProposals':
            return helper.findExistingProposals(payload.pulls, payload.sourcePr);

        case 'validateCreateRequest':
            try {
                return { ok: helper.validateCreateRequest(payload).ok, error: null };
            } catch (error) {
                return { ok: false, error: error.message };
            }

        case 'evaluateOutcome': {
            const outcome = helper.evaluateOutcome(payload);
            return { ...outcome, comment_body: helper.renderComment(outcome, 'https://example.test/run') };
        }

        default:
            throw new Error(`Unsupported operation '${operation}'.`);
    }
}

main().catch(error => {
    process.stderr.write(`${error.stack ?? error}\n`);
    process.exitCode = 1;
});
