// Deterministic helpers for .github/workflows/pr-skills-check.md.
//
// The agent proposes; these helpers decide. Every side effect (creating the
// microsoft/aspire-skills draft PR, commenting on the source PR) is gated on a
// result computed here from the triggering event and live GitHub data, never on
// agent-supplied identifiers alone. See docs/ci/pr-skills-check.md.
'use strict';

const fs = require('node:fs');
const { execFileSync } = require('node:child_process');
const { tmpdir } = require('node:os');
const { join } = require('node:path');

const SOURCE_REPO = 'microsoft/aspire';
const TARGET_REPO = 'microsoft/aspire-skills';
// aspire-skills contributor PRs target `dev`; `main` only receives release PRs.
// https://github.com/microsoft/aspire-skills/blob/main/docs/development.md
const TARGET_BRANCH = 'dev';
const MAX_PR_NUMBER = 10_000_000;
const SUMMARY_MAX = 2000;

// Every drafted proposal carries exactly one provenance marker in its body:
//   <!-- pr-skills-check:source=microsoft/aspire#23180 -->
// The trailing " -->" keeps #12 from matching #123.
const PROPOSAL_MARKER_PREFIX = `<!-- pr-skills-check:source=${SOURCE_REPO}#`;
const COMMENT_MARKER = '<!-- pr-skills-check:notify-source-pr -->';

const RESULTS = new Set(['drafted', 'no_impact', 'needs_triage', 'draft_failed', 'duplicate']);
const CREATED_PR_URL = /^https:\/\/github\.com\/microsoft\/aspire-skills\/pull\/([1-9][0-9]*)$/;
const API_SURFACE_FILE = /(^|\/)api\/[^/]+\.cs$/;

function parsePrNumber(value) {
    let number = null;
    if (typeof value === 'number' && Number.isInteger(value)) {
        number = value;
    } else if (typeof value === 'string' && /^[1-9][0-9]*$/.test(value)) {
        number = Number(value);
    }

    return number !== null && number > 0 && number <= MAX_PR_NUMBER ? number : null;
}

function requirePrNumber(value, name) {
    const number = parsePrNumber(value);
    if (number === null) {
        throw new Error(`${name} must be a positive integer, got ${JSON.stringify(value)}.`);
    }

    return number;
}

function proposalMarker(sourcePrNumber) {
    return `${PROPOSAL_MARKER_PREFIX}${requirePrNumber(sourcePrNumber, 'sourcePrNumber')} -->`;
}

function countOccurrences(text, needle) {
    let count = 0;
    for (let index = text.indexOf(needle); index !== -1; index = text.indexOf(needle, index + needle.length)) {
        count++;
    }

    return count;
}

// `pulls` is the REST list response for microsoft/aspire-skills with state=all,
// so closed and merged proposals count as existing. Closed proposals are kept
// because a maintainer closing a draft is a decision, not a request to re-propose.
function findExistingProposals(pulls, sourcePrNumber) {
    const marker = proposalMarker(sourcePrNumber);
    return (Array.isArray(pulls) ? pulls : [])
        .filter(pull => typeof pull?.body === 'string' && pull.body.includes(marker))
        .map(pull => ({
            number: pull.number,
            url: pull.html_url,
            state: pull.merged_at ? 'merged' : pull.state,
        }))
        .sort((left, right) => left.number - right.number);
}

function buildContext(pr, files) {
    const fileList = Array.isArray(files) ? files : [];
    return {
        source_repo: SOURCE_REPO,
        source_pr_number: requirePrNumber(pr?.number, 'pr.number'),
        source_pr_url: pr.html_url,
        title: pr.title ?? '',
        body: pr.body ?? '',
        author: pr.user?.login ?? null,
        base_ref: pr.base?.ref ?? null,
        merged: pr.merged === true,
        merged_at: pr.merged_at ?? null,
        merge_commit_sha: pr.merge_commit_sha ?? null,
        milestone: pr.milestone?.title ?? null,
        target_repo: TARGET_REPO,
        target_branch: TARGET_BRANCH,
        proposal_marker: proposalMarker(pr.number),
        changed_file_count: fileList.length,
        api_surface_files: fileList.map(file => file.filename).filter(name => API_SURFACE_FILE.test(name)),
        files: fileList.map(file => ({
            filename: file.filename,
            status: file.status,
            additions: file.additions,
            deletions: file.deletions,
            // The files API omits `patch` for binary or very large diffs; the
            // agent must then fetch the content instead of assuming no change.
            has_patch: typeof file.patch === 'string',
        })),
    };
}

function getItems(agentOutput) {
    return Array.isArray(agentOutput?.items) ? agentOutput.items : [];
}

function itemsOfType(agentOutput, type) {
    return getItems(agentOutput).filter(item => item?.type === type);
}

// Runs in the trusted safe-outputs job before gh-aw applies create_pull_request.
// Throwing fails that job, so no proposal is created.
function validateCreateRequest({ agentOutput, expectedSourcePr, pulls }) {
    const sourcePr = requirePrNumber(expectedSourcePr, 'expectedSourcePr');

    const creates = itemsOfType(agentOutput, 'create_pull_request');
    if (creates.length !== 1) {
        throw new Error(`Expected exactly one create_pull_request item, found ${creates.length}.`);
    }

    const notifications = itemsOfType(agentOutput, 'notify_source_pr');
    if (notifications.length !== 1) {
        throw new Error(`Expected exactly one notify_source_pr item, found ${notifications.length}.`);
    }

    const notification = notifications[0];
    if (notification.result !== 'drafted') {
        throw new Error(`notify_source_pr result must be drafted when creating a proposal, got ${JSON.stringify(notification.result)}.`);
    }

    if (parsePrNumber(notification.source_pr_number) !== sourcePr) {
        throw new Error(`notify_source_pr source_pr_number ${JSON.stringify(notification.source_pr_number)} does not match source PR ${sourcePr}.`);
    }

    const create = creates[0];
    for (const field of ['base', 'base_branch']) {
        if (create[field] !== undefined && create[field] !== TARGET_BRANCH) {
            throw new Error(`create_pull_request ${field} must be ${TARGET_BRANCH}, got ${JSON.stringify(create[field])}.`);
        }
    }

    const body = typeof create.body === 'string' ? create.body : '';
    if (countOccurrences(body, PROPOSAL_MARKER_PREFIX) !== 1 || !body.includes(proposalMarker(sourcePr))) {
        throw new Error(`create_pull_request body must contain exactly one provenance marker for ${SOURCE_REPO}#${sourcePr}.`);
    }

    const existing = findExistingProposals(pulls, sourcePr);
    if (existing.length > 0) {
        throw new Error(`A proposal for ${SOURCE_REPO}#${sourcePr} already exists: ${existing.map(proposal => `${proposal.url} (${proposal.state})`).join(', ')}.`);
    }

    return { ok: true };
}

function truncateSummary(value) {
    const summary = typeof value === 'string' ? value.trim() : '';
    return summary.length > SUMMARY_MAX ? `${summary.slice(0, SUMMARY_MAX)}\n\n_(summary truncated)_` : summary;
}

function invalid(sourcePr, diagnostic, comment) {
    return { render_kind: 'invalid', source_pr_number: sourcePr, summary: '', comment, failed: true, diagnostic };
}

// `createdPr` is the live REST pull request for `createdPrUrl`, fetched by the
// caller, so the reported proposal is checked against GitHub rather than the
// agent's description of it.
function evaluateOutcome({ agentOutput, expectedSourcePr, createdPrUrl, createdPr }) {
    const sourcePr = requirePrNumber(expectedSourcePr, 'expectedSourcePr');
    const url = typeof createdPrUrl === 'string' ? createdPrUrl.trim() : '';

    const notifications = itemsOfType(agentOutput, 'notify_source_pr');
    if (notifications.length !== 1) {
        return invalid(sourcePr, `Expected exactly one notify_source_pr item, found ${notifications.length}.`, false);
    }

    const notification = notifications[0];
    if (parsePrNumber(notification.source_pr_number) !== sourcePr) {
        return invalid(sourcePr, `notify_source_pr source_pr_number does not match source PR ${sourcePr}.`, false);
    }

    const result = notification.result;
    if (!RESULTS.has(result)) {
        return invalid(sourcePr, `Unsupported notify_source_pr result ${JSON.stringify(result)}.`, true);
    }

    if (result !== 'drafted' && url) {
        return invalid(sourcePr, `A proposal was created but the reported result is ${result}.`, true);
    }

    const outcome = {
        render_kind: result,
        source_pr_number: sourcePr,
        summary: truncateSummary(notification.summary),
        comment: result === 'needs_triage' || result === 'draft_failed',
        failed: false,
        diagnostic: '',
    };

    if (result !== 'drafted') {
        return outcome;
    }

    if (!url) {
        return { ...outcome, render_kind: 'drafted_missing_pr', comment: true, failed: true, diagnostic: 'No proposal was created for a drafted result.' };
    }

    const match = CREATED_PR_URL.exec(url);
    if (!match || parsePrNumber(createdPr?.number) !== Number(match[1])) {
        return invalid(sourcePr, 'The created pull request is not the reported microsoft/aspire-skills proposal.', true);
    }

    if (createdPr.base?.ref !== TARGET_BRANCH || createdPr.draft !== true || !String(createdPr.body ?? '').includes(proposalMarker(sourcePr))) {
        return invalid(sourcePr, `The created proposal must be a draft targeting ${TARGET_BRANCH} with the source PR marker.`, true);
    }

    return { ...outcome, comment: true, created_pr_url: url, created_pr_number: createdPr.number };
}

function renderComment(outcome, runUrl) {
    if (!outcome?.comment) {
        return null;
    }

    const lines = [COMMENT_MARKER];
    switch (outcome.render_kind) {
        case 'drafted':
            lines.push(
                `Skills update proposed in [${TARGET_REPO}#${outcome.created_pr_number}](${outcome.created_pr_url}) (draft).`,
                '',
                outcome.summary,
                '',
                '> [!NOTE]',
                '> The proposal is a draft. A microsoft/aspire-skills maintainer must review it before it is merged.');
            break;
        case 'needs_triage':
            lines.push(
                'This change may affect the guidance in microsoft/aspire-skills, but the impact could not be confirmed from the change alone. A maintainer should check the affected skills.',
                '',
                outcome.summary);
            break;
        case 'draft_failed':
            lines.push(
                'This change needs a microsoft/aspire-skills update, but a validated proposal could not be drafted automatically.',
                '',
                outcome.summary,
                '',
                `Workflow run: ${runUrl}`);
            break;
        default:
            lines.push(
                'The skills check could not confirm its result. No skills proposal is linked from this comment.',
                '',
                `Workflow run: ${runUrl}`);
            break;
    }

    return lines.join('\n').replace(/\n{3,}/g, '\n\n').trimEnd();
}

function isPriorStatusComment(comment, botSlug) {
    return Boolean(botSlug && comment.user?.type === 'Bot'
        && comment.user.login === `${botSlug}[bot]`
        && comment.body?.startsWith(`${COMMENT_MARKER}\n`));
}

function checkCatalog() {
    const git = (...args) => execFileSync('git', args, { encoding: 'utf8' }).trim();
    // The upstream checker reads HEAD. Validate the staged tree without advancing
    // the proposal checkout's HEAD or consuming the patch needed by safe outputs.
    const tree = git('write-tree');
    const snapshot = git('-c', 'user.name=Skills Check', '-c', 'user.email=skills-check@users.noreply.github.com',
        'commit-tree', tree, '-p', 'HEAD', '-m', 'Validate staged skills catalogs');
    const temporaryDirectory = fs.mkdtempSync(join(tmpdir(), 'pr-skills-catalog-'));
    const worktree = join(temporaryDirectory, 'snapshot');
    try {
        git('worktree', 'add', '--detach', worktree, snapshot);
        try {
            execFileSync(process.execPath, ['scripts/check-opencode-catalog.mjs'], { cwd: worktree, stdio: 'inherit' });
        } finally {
            git('worktree', 'remove', worktree);
        }
    } finally {
        fs.rmdirSync(temporaryDirectory);
    }
}

function readJson(path) {
    return JSON.parse(fs.readFileSync(path, 'utf8'));
}

function writeJson(path, value) {
    fs.writeFileSync(path, `${JSON.stringify(value, null, 2)}\n`);
}

function main(argv) {
    const [command, ...args] = argv;
    switch (command) {
        case 'context': {
            const [prPath, filesPath, outPath] = args;
            writeJson(outPath, buildContext(readJson(prPath), readJson(filesPath)));
            return 0;
        }
        case 'existing': {
            const [pullsPath, sourcePr, outPath] = args;
            writeJson(outPath, findExistingProposals(readJson(pullsPath), sourcePr));
            return 0;
        }
        case 'gate': {
            const [agentOutputPath, sourcePr, pullsPath] = args;
            validateCreateRequest({ agentOutput: readJson(agentOutputPath), expectedSourcePr: sourcePr, pulls: readJson(pullsPath) });
            process.stdout.write(`Proposal for ${SOURCE_REPO}#${sourcePr} passed the trusted gate.\n`);
            return 0;
        }
        case 'outcome': {
            // outcome <agent_output.json> <source PR> <out.json> [created PR URL] [created PR json]
            const [agentOutputPath, sourcePr, outPath, createdPrUrl = '', createdPrPath = ''] = args;
            const outcome = evaluateOutcome({
                agentOutput: fs.existsSync(agentOutputPath) ? readJson(agentOutputPath) : {},
                expectedSourcePr: sourcePr,
                createdPrUrl,
                createdPr: createdPrPath && fs.existsSync(createdPrPath) ? readJson(createdPrPath) : null,
            });
            writeJson(outPath, outcome);
            process.stdout.write(`${JSON.stringify(outcome)}\n`);
            return 0;
        }
        case 'check-catalog':
            checkCatalog();
            return 0;
        default:
            process.stderr.write('Usage: pr-skills-check.cjs <context|existing|gate|outcome|check-catalog> ...\n');
            return 2;
    }
}

module.exports = {
    COMMENT_MARKER,
    TARGET_BRANCH,
    buildContext,
    evaluateOutcome,
    findExistingProposals,
    isPriorStatusComment,
    proposalMarker,
    renderComment,
    validateCreateRequest,
};

if (require.main === module) {
    try {
        process.exitCode = main(process.argv.slice(2));
    } catch (error) {
        process.stderr.write(`ERROR: ${error.message}\n`);
        process.exitCode = 1;
    }
}
