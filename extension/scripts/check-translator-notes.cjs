// Checks translator notes on added or changed English VS Code strings in extension/package.nls.json.
//
//   node extension/scripts/check-translator-notes.cjs --base <commit> [--head <commit>]
//
// Run from anywhere in the repository. --base is the commit to compare against (use the merge
// base for PR changes). --head is the commit to check; without it, the working tree is checked.
//
// Exit codes: 0 when every new or changed string has a note that mentions its placeholders,
// 1 when any finding is reported, and 2 when the check can't run.
//
// This mirrors eng/scripts/check-resx-translator-notes.cs. See "Translator notes" in
// docs/contributing.md for the note format.

const { spawnSync } = require('node:child_process');
const { readFileSync } = require('node:fs');
const { join } = require('node:path');

const catalogPath = 'extension/package.nls.json';
const manifestPath = 'extension/package.json';

class CheckError extends Error {}

// Match .NET-style format items such as {0} or {0:N2}, the same as the RESX check. Consume
// escaped opening braces first: {{0}} is literal, while {{{1}}} contains an item for index 1.
const formatItem = /\{\{|\{([0-9]+) *(?:, *-?[0-9]+ *)?(?::[^{}]*)?\}/g;

function placeholderIndices(text) {
    const indices = new Set();
    for (const match of text.matchAll(formatItem)) {
        if (match[1] !== undefined) {
            indices.add(match[1].replace(/^0+(?=.)/, ''));
        }
    }
    return indices;
}

// package.nls.json values are either plain strings or the form the VS Code l10n tooling
// turns into an XLF <note>:
//   "command.restore": "Restore packages"
//   "command.restore": { "message": "Restore packages", "comment": ["Command Palette action."] }
function readEntry(key, value) {
    if (typeof value === 'string') {
        return { message: value, note: '' };
    }
    if (value === null || typeof value !== 'object' || Array.isArray(value) || typeof value.message !== 'string') {
        throw new CheckError(`${catalogPath}:${key}: expected a string or an object with a string "message"`);
    }
    // @vscode/l10n-dev joins the array into the <note>, so a string or other shape isn't a valid note.
    const comment = value.comment;
    const note = Array.isArray(comment) && comment.every(line => typeof line === 'string') ? comment.join('\n').trim() : '';
    return { message: value.message, note };
}

function readCatalog(text, source) {
    let catalog;
    try {
        catalog = JSON.parse(text);
    } catch (error) {
        throw new CheckError(`${source}: ${error.message}`);
    }
    if (catalog === null || typeof catalog !== 'object' || Array.isArray(catalog)) {
        throw new CheckError(`${source}: expected a JSON object`);
    }
    return catalog;
}

// vsce copies top-level fields such as "description" into Marketplace metadata verbatim, so
// keys they reference must stay plain strings and can't carry a note.
function topLevelKeys(manifest) {
    const keys = new Set();
    for (const value of Object.values(manifest ?? {})) {
        const key = typeof value === 'string' ? /^%([^%]+)%$/.exec(value)?.[1] : undefined;
        if (key) {
            keys.add(key);
        }
    }
    return keys;
}

function findTranslatorNoteIssues(base, head, manifest) {
    const exempt = topLevelKeys(manifest);
    const findings = [];
    const skipped = [];
    for (const key of Object.keys(head).sort()) {
        const { message, note } = readEntry(key, head[key]);
        if (exempt.has(key) && typeof head[key] !== 'string') {
            findings.push(`${catalogPath}:${key}: top-level package.json fields need a plain string.`);
            continue;
        }
        // Compare English text verbatim, so key order, formatting, the plain-to-object form,
        // and note-only edits don't count as changes.
        if (Object.hasOwn(base, key) && readEntry(key, base[key]).message === message) {
            continue;
        }
        if (exempt.has(key)) {
            skipped.push(`Skipped ${catalogPath}:${key}: top-level package.json fields need plain strings.`);
            continue;
        }
        if (note.length === 0) {
            findings.push(`${catalogPath}:${key}: missing translator context; add a non-empty "comment" array.`);
            continue;
        }
        const mentioned = placeholderIndices(note);
        const missing = [...placeholderIndices(message)].filter(index => !mentioned.has(index))
            .sort((a, b) => a.length - b.length || (a < b ? -1 : a > b ? 1 : 0));
        if (missing.length > 0) {
            findings.push(`${catalogPath}:${key}: translator note does not mention ${missing.map(index => `{${index}}`).join(', ')}.`);
        }
    }
    return { findings, skipped };
}

function git(workspace, args) {
    const result = spawnSync('git', args, { cwd: workspace, encoding: 'utf8', maxBuffer: 64 * 1024 * 1024 });
    if (result.error) {
        throw new CheckError(`could not start git: ${result.error.message}`);
    }
    return result;
}

function gitOutput(workspace, args) {
    const result = git(workspace, args);
    if (result.status !== 0) {
        throw new CheckError(`git ${args.join(' ')} exited with ${result.status}: ${result.stderr.trim()}`);
    }
    return result.stdout;
}

function resolveCommit(workspace, revision) {
    return gitOutput(workspace, ['rev-parse', '--verify', '--end-of-options', `${revision}^{commit}`]).trim();
}

// Returns undefined only when the file doesn't exist; any other read failure stops the check.
function readAt(workspace, commit, path) {
    if (commit === undefined) {
        try {
            return readFileSync(join(workspace, path), 'utf8');
        } catch (error) {
            if (error.code === 'ENOENT') {
                return undefined;
            }
            throw new CheckError(`${path}: ${error.message}`);
        }
    }
    if (gitOutput(workspace, ['ls-tree', '--name-only', commit, '--', path]).trim() === '') {
        return undefined;
    }
    return gitOutput(workspace, ['cat-file', 'blob', `${commit}:${path}`]);
}

function check(workspace, baseCommit, headCommit) {
    const headCatalog = readAt(workspace, headCommit, catalogPath);
    if (headCatalog === undefined) {
        return { findings: [], skipped: [] };
    }
    const baseCatalog = readAt(workspace, baseCommit, catalogPath);
    const manifest = readAt(workspace, headCommit, manifestPath);
    return findTranslatorNoteIssues(
        baseCatalog === undefined ? {} : readCatalog(baseCatalog, `${catalogPath} at ${baseCommit}`),
        readCatalog(headCatalog, catalogPath),
        manifest === undefined ? {} : readCatalog(manifest, manifestPath));
}

function usage(error) {
    console.error(`VS Code translator note check could not run: ${error}.`);
    console.error('Usage: node extension/scripts/check-translator-notes.cjs --base <commit> [--head <commit>]');
    return 2;
}

function main(args) {
    let baseArgument;
    let headArgument;
    for (let i = 0; i < args.length; i++) {
        if (args[i] === '--base' && i + 1 < args.length) {
            baseArgument = args[++i];
        } else if (args[i] === '--head' && i + 1 < args.length) {
            headArgument = args[++i];
        } else {
            return usage(`unexpected argument '${args[i]}'`);
        }
    }
    if (baseArgument === undefined) {
        return usage('--base is required');
    }

    let result;
    try {
        const workspace = gitOutput(process.cwd(), ['rev-parse', '--show-toplevel']).replace(/\r?\n$/, '');
        const baseCommit = resolveCommit(workspace, baseArgument);
        const headCommit = headArgument === undefined ? undefined : resolveCommit(workspace, headArgument);
        result = check(workspace, baseCommit, headCommit);
    } catch (error) {
        if (error instanceof CheckError) {
            console.error(`VS Code translator note check could not run: ${error.message}`);
            return 2;
        }
        throw error;
    }

    result.skipped.forEach(line => console.log(line));
    result.findings.forEach(line => console.error(line));
    return result.findings.length > 0 ? 1 : 0;
}

if (require.main === module) {
    process.exitCode = main(process.argv.slice(2));
}

module.exports = { findTranslatorNoteIssues };
