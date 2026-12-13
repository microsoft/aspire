// Checks translator notes on added or changed English VS Code strings: vscode.l10n.t calls in
// extension/src and entries in extension/package.nls.json.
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
const ts = require('typescript');

const catalogPath = 'extension/package.nls.json';
const manifestPath = 'extension/package.json';
const sourceRoot = 'extension/src/';
// These entries copy runtime strings for translators. The note belongs on the vscode.l10n.t call.
const runtimeCopyPrefix = 'aspire-vscode.strings.';

class CheckError extends Error {}

// Match .NET-style format items such as {0} or {0:N2}, the same as the RESX check. Consume
// escaped opening braces first: {{0}} is literal, while {{{1}}} contains an item for index 1.
const formatItem = /\{\{|\{([0-9]+) *(?:, *-?[0-9]+ *)?(?::[^{}]*)?\}/g;

// vscode.l10n.t takes positional {0} arguments or named {name} arguments from an object:
//   vscode.l10n.t('Started {0} of {1}', started, total)
//   vscode.l10n.t('Open {path}', { path })
// See https://code.visualstudio.com/api/references/vscode-api#l10n. Manifest text isn't formatted,
// so only the RESX-style numeric items count there: {debugSessionId} in a setting description is literal.
const runtimePlaceholder = /\{([0-9]+|[A-Za-z_][A-Za-z0-9_]*)\}/g;

function runtimePlaceholders(text) {
    return new Set([...text.matchAll(runtimePlaceholder)].map(match => match[1].replace(/^0+(?=.)/, '')));
}

function missingPlaceholders(message, note, placeholders) {
    const mentioned = placeholders(note);
    return [...placeholders(message)].filter(token => !mentioned.has(token))
        .sort((a, b) => a.length - b.length || (a < b ? -1 : a > b ? 1 : 0));
}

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
        if (key.startsWith(runtimeCopyPrefix) ||
            (Object.hasOwn(base, key) && readEntry(key, base[key]).message === message)) {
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
        const missing = missingPlaceholders(message, note, placeholderIndices);
        if (missing.length > 0) {
            findings.push(`${catalogPath}:${key}: translator note does not mention ${missing.map(index => `{${index}}`).join(', ')}.`);
        }
    }
    return { findings, skipped };
}

function literalText(node) {
    return node !== undefined && (ts.isStringLiteral(node) || ts.isNoSubstitutionTemplateLiteral(node)) ? node.text : undefined;
}

function isL10nT(callee) {
    if (!ts.isPropertyAccessExpression(callee) || callee.name.text !== 't') {
        return false;
    }
    const target = callee.expression;
    return (ts.isIdentifier(target) && target.text === 'l10n') ||
        (ts.isPropertyAccessExpression(target) && target.name.text === 'l10n');
}

// Finds vscode.l10n.t calls with literal English text:
//   vscode.l10n.t('Start')
//   vscode.l10n.t({ message: 'Set Up', comment: 'Button label; "Set Up" is an imperative verb.' })
// Each comment line becomes a separate XLF <note> line, and the importer drops line breaks, so a
// note must be one string, or an array that holds one string, with no line breaks.
function runtimeCalls(path, text) {
    const source = ts.createSourceFile(path, text, ts.ScriptTarget.Latest, false, ts.ScriptKind.TS);
    const calls = [];
    function visit(node) {
        if (ts.isCallExpression(node) && isL10nT(node.expression) && node.arguments.length > 0) {
            const argument = node.arguments[0];
            let message = literalText(argument);
            let note;
            if (message === undefined && ts.isObjectLiteralExpression(argument)) {
                const property = name => argument.properties.find(p =>
                    ts.isPropertyAssignment(p) && (ts.isIdentifier(p.name) || ts.isStringLiteral(p.name)) && p.name.text === name);
                message = literalText(property('message')?.initializer);
                const comment = property('comment')?.initializer;
                if (comment !== undefined && ts.isArrayLiteralExpression(comment)) {
                    const lines = comment.elements.map(literalText);
                    note = lines.every(line => line !== undefined) ? lines.join('\n') : undefined;
                } else if (literalText(comment) !== undefined) {
                    note = literalText(comment);
                }
            }
            if (message !== undefined) {
                const line = source.getLineAndCharacterOfPosition(node.getStart(source)).line + 1;
                calls.push({ message, note, location: `${path}:${line}` });
            }
        }
        ts.forEachChild(node, visit);
    }
    visit(source);
    return calls;
}

function findRuntimeNoteIssues(base, head) {
    // Compare English text against every base call, so moved calls and note-only edits don't count.
    const existing = new Set(Object.entries(base).flatMap(([path, text]) => runtimeCalls(path, text).map(call => call.message)));
    const findings = [];
    for (const path of Object.keys(head).sort()) {
        for (const { message, note, location } of runtimeCalls(path, head[path])) {
            if (existing.has(message)) {
                continue;
            }
            if (note === undefined || note.trim().length === 0) {
                findings.push(`${location}: missing translator context; add a "comment" to the vscode.l10n.t call.`);
            } else if (/[\r\n]/.test(note)) {
                findings.push(`${location}: translator note must be a single line.`);
            } else {
                const missing = missingPlaceholders(message, note, runtimePlaceholders);
                if (missing.length > 0) {
                    findings.push(`${location}: translator note does not mention ${missing.map(token => `{${token}}`).join(', ')}.`);
                }
            }
        }
    }
    return findings;
}

function isProductionSource(path) {
    return path.startsWith(sourceRoot) && path.endsWith('.ts') && !path.endsWith('.d.ts') &&
        !path.startsWith(`${sourceRoot}test/`) && !path.startsWith(`${sourceRoot}test-e2e/`);
}

// Reads production sources from a commit, or tracked and untracked files in the working tree.
function readSources(workspace, commit) {
    const listing = commit === undefined
        ? gitOutput(workspace, ['ls-files', '-z', '--cached', '--others', '--exclude-standard', '--', sourceRoot])
        : gitOutput(workspace, ['ls-tree', '-r', '-z', '--name-only', commit, '--', sourceRoot]);
    const paths = [...new Set(listing.split('\0'))].filter(isProductionSource);
    const sources = {};
    if (commit === undefined) {
        for (const path of paths) {
            const text = readAt(workspace, commit, path);
            if (text !== undefined) {
                sources[path] = text;
            }
        }
        return sources;
    }
    // Read every blob in one git process. Each object comes back as a header and its content:
    //   <oid> blob <size>\n<content>\n
    const result = git(workspace, ['cat-file', '--batch'], paths.map(path => `${commit}:${path}\n`).join(''), 'buffer');
    if (result.status !== 0) {
        throw new CheckError(`git cat-file --batch exited with ${result.status}: ${result.stderr.toString().trim()}`);
    }
    const output = result.stdout;
    let offset = 0;
    for (const path of paths) {
        const headerEnd = output.indexOf(0x0a, offset);
        const header = output.toString('utf8', offset, headerEnd).split(' ');
        if (headerEnd < 0 || header[1] !== 'blob') {
            throw new CheckError(`${path}: could not read from ${commit}`);
        }
        const size = Number(header[2]);
        sources[path] = output.toString('utf8', headerEnd + 1, headerEnd + 1 + size);
        offset = headerEnd + 1 + size + 1;
    }
    return sources;
}

// 'buffer' returns raw bytes, so cat-file object sizes line up with offsets.
function git(workspace, args, input, encoding = 'utf8') {
    const options = { cwd: workspace, input, maxBuffer: 64 * 1024 * 1024 };
    const result = spawnSync('git', args, encoding === 'buffer' ? options : { ...options, encoding });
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
    const result = { findings: [], skipped: [] };
    const headCatalog = readAt(workspace, headCommit, catalogPath);
    if (headCatalog !== undefined) {
        const baseCatalog = readAt(workspace, baseCommit, catalogPath);
        const manifest = readAt(workspace, headCommit, manifestPath);
        Object.assign(result, findTranslatorNoteIssues(
            baseCatalog === undefined ? {} : readCatalog(baseCatalog, `${catalogPath} at ${baseCommit}`),
            readCatalog(headCatalog, catalogPath),
            manifest === undefined ? {} : readCatalog(manifest, manifestPath)));
    }
    result.findings.push(...findRuntimeNoteIssues(readSources(workspace, baseCommit), readSources(workspace, headCommit)));
    return result;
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

module.exports = { findTranslatorNoteIssues, findRuntimeNoteIssues };
