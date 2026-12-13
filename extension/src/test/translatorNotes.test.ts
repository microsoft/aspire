import * as assert from 'node:assert/strict';
import { execFileSync, spawnSync } from 'node:child_process';
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';

type CatalogEntry = string | { message: string; comment?: unknown };
type Catalog = Record<string, CatalogEntry>;

const script = resolve(__dirname, '..', '..', 'scripts', 'check-translator-notes.cjs');
const { findTranslatorNoteIssues }: {
    findTranslatorNoteIssues(base: Catalog, head: Catalog, manifest: object): { findings: string[]; skipped: string[] };
} = require(script);

suite('VS Code translator notes', () => {
    test('checks only new or changed English text', () => {
        const base: Catalog = {
            'command.start': 'Start',
            'command.stop': 'Stop',
            'command.restart': 'Restart {0}',
            'command.open': { message: 'Open', comment: ['Old note.'] },
        };
        const head: Catalog = {
            'command.open': { message: 'Open' },
            'command.restart': { message: 'Restart {0}', comment: ['Command Palette action.'] },
            'command.start': 'Start the AppHost',
            'command.stop': 'Stop',
            'command.new': 'New',
            'walkthrough.docs': {
                message: '[Open the docs](command:aspire-vscode.openDocs)',
                comment: ['Walkthrough link. Keep the command:aspire-vscode.openDocs link target unchanged.'],
            },
        };

        assert.deepEqual(findTranslatorNoteIssues(base, head, {}), {
            findings: [
                'extension/package.nls.json:command.new: missing translator context; add a non-empty "comment" array.',
                'extension/package.nls.json:command.start: missing translator context; add a non-empty "comment" array.',
            ],
            skipped: [],
        });
    });

    test('requires notes to mention each placeholder', () => {
        const head: Catalog = {
            progress: { message: 'Started {0} of {1}', comment: ['Status bar text. {0} is the started resource count.'] },
            formatted: { message: 'Took {0:N2} seconds', comment: ['Notification about elapsed time.'] },
            literal: { message: 'Use {{0}} as a template', comment: ['Hint text with a literal template token.'] },
            blank: { message: 'Run {0}', comment: ['  '] },
            text: { message: 'Run {0}', comment: 'Command text. {0} is the AppHost name.' },
        };

        assert.deepEqual(findTranslatorNoteIssues({}, head, {}).findings, [
            'extension/package.nls.json:blank: missing translator context; add a non-empty "comment" array.',
            'extension/package.nls.json:formatted: translator note does not mention {0}.',
            'extension/package.nls.json:progress: translator note does not mention {1}.',
            'extension/package.nls.json:text: missing translator context; add a non-empty "comment" array.',
        ]);
    });

    test('skips keys used by top-level manifest fields', () => {
        const manifest = {
            displayName: '%extension.displayName%',
            description: '%extension.description%',
            contributes: { commands: [{ title: '%command.title%' }] },
        };

        assert.deepEqual(findTranslatorNoteIssues({}, {
            'extension.displayName': 'Aspire',
            'extension.description': 'Build distributed apps',
            'command.title': 'Start',
        }, manifest), {
            findings: ['extension/package.nls.json:command.title: missing translator context; add a non-empty "comment" array.'],
            skipped: [
                'Skipped extension/package.nls.json:extension.description: top-level package.json fields need plain strings.',
                'Skipped extension/package.nls.json:extension.displayName: top-level package.json fields need plain strings.',
            ],
        });
    });

    test('requires top-level manifest keys to stay plain strings', () => {
        const manifest = { description: '%extension.description%' };
        const head: Catalog = { 'extension.description': { message: 'Aspire', comment: ['Marketplace description.'] } };

        assert.deepEqual(findTranslatorNoteIssues({ 'extension.description': 'Aspire' }, head, manifest), {
            findings: ['extension/package.nls.json:extension.description: top-level package.json fields need a plain string.'],
            skipped: [],
        });
    });

    test('compares commits or the working tree from the command line', () => {
        const repo = mkdtempSync(join(tmpdir(), 'aspire-translator-notes-'));
        try {
            const git = (...args: string[]) => execFileSync('git', args, { cwd: repo, encoding: 'utf8' }).trim();
            const write = (catalog: Catalog) =>
                writeFileSync(join(repo, 'extension', 'package.nls.json'), JSON.stringify(catalog, null, '\t'));
            const check = (...args: string[]) => spawnSync(process.execPath, [script, ...args], {
                cwd: join(repo, 'extension'),
                encoding: 'utf8',
                env: { ...process.env, ELECTRON_RUN_AS_NODE: '1' },
            });

            git('init', '-q');
            git('config', 'user.email', 'test@example.com');
            git('config', 'user.name', 'Test');
            mkdirSync(join(repo, 'extension'));
            writeFileSync(join(repo, 'extension', 'package.json'), JSON.stringify({ description: '%extension.description%' }));
            write({ 'extension.description': 'Aspire', 'command.start': 'Start' });
            git('add', '.');
            git('-c', 'commit.gpgsign=false', 'commit', '-qm', 'base');
            const base = git('rev-parse', 'HEAD');

            write({ 'extension.description': 'Aspire tools', 'command.start': 'Start', 'command.stop': 'Stop' });
            const workingTree = check('--base', base);
            assert.equal(workingTree.status, 1, workingTree.stderr);
            assert.equal(workingTree.stderr.trim(),
                'extension/package.nls.json:command.stop: missing translator context; add a non-empty "comment" array.');
            assert.match(workingTree.stdout, /Skipped extension\/package\.nls\.json:extension\.description:/);

            git('-c', 'commit.gpgsign=false', 'commit', '-qam', 'head');
            write({ 'extension.description': 'Aspire tools', 'command.start': 'Start', 'command.stop': { message: 'Stop', comment: ['Command.'] } });
            assert.equal(check('--base', base, '--head', 'HEAD').status, 1);
            assert.equal(check('--base', base).status, 0);
            assert.equal(check('--base', 'missing-commit').status, 2);

            writeFileSync(join(repo, 'extension', 'package.nls.json'), '{');
            assert.equal(check('--base', base).status, 2);
        } finally {
            rmSync(repo, { recursive: true, force: true });
        }
    });
});
