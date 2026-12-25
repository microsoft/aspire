import * as assert from 'node:assert/strict';
import { execFileSync, spawnSync } from 'node:child_process';
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join, resolve } from 'node:path';

type CatalogEntry = string | { message: string; comment?: unknown };
type Catalog = Record<string, CatalogEntry>;
type Sources = Record<string, string>;

const script = resolve(__dirname, '..', '..', 'scripts', 'check-translator-notes.cjs');
const { findTranslatorNoteIssues, findRuntimeNoteIssues }: {
    findTranslatorNoteIssues(base: Catalog, head: Catalog, manifest: object): { findings: string[]; skipped: string[] };
    findRuntimeNoteIssues(base: Sources, head: Sources): string[];
} = require(script);

suite('VS Code translator notes', () => {
    test('checks only new or changed manifest text', () => {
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
                'extension/package.nls.json:command.open: missing translator context; add a non-empty "comment" array.',
                'extension/package.nls.json:command.restart: translator note does not mention {0}.',
                'extension/package.nls.json:command.start: missing translator context; add a non-empty "comment" array.',
            ],
            skipped: [],
        });
    });

    test('requires manifest notes to mention each numeric placeholder', () => {
        const head: Catalog = {
            progress: { message: 'Started {0} of {1}', comment: ['Status bar text. {0} is the started resource count.'] },
            formatted: { message: 'Took {0:N2} seconds', comment: ['Notification about elapsed time.'] },
            literal: { message: 'Use {{0}} as a template', comment: ['Hint text with a literal template token.'] },
            variable: { message: 'Use ${workspaceFolder:name} or {debugSessionId}', comment: ['Setting description.'] },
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

    test('checks only new or changed vscode.l10n.t text', () => {
        const base: Sources = {
            'extension/src/loc/strings.ts': [
                "export const start = vscode.l10n.t('Start');",
                "export const stop = vscode.l10n.t('Stop');",
                "export const open = vscode.l10n.t({ message: 'Open', comment: 'Old note.' });",
            ].join('\n'),
            'extension/src/old.ts': "const moved = l10n.t('Moved');",
        };
        const head: Sources = {
            'extension/src/loc/strings.ts': [
                "export const start = vscode.l10n.t('Start the AppHost');",
                "export const stop = vscode.l10n.t('Stop');",
                "export const open = vscode.l10n.t('Open');",
                "export const added = vscode.l10n.t(`Added`);",
                "export const noted = vscode.l10n.t({ message: 'Noted', comment: 'Button label.' });",
                "export const dynamic = vscode.l10n.t(message);",
                "export const reopen = vscode.l10n.t('Open');",
            ].join('\n'),
            'extension/src/new.ts': "const moved = l10n.t('Moved');\nconst other = foo.t('Not localized');",
        };

        assert.deepEqual(findRuntimeNoteIssues(base, head), [
            'extension/src/loc/strings.ts:1: missing translator context; add a "comment" to the vscode.l10n.t call.',
            'extension/src/loc/strings.ts:3: missing translator context; add a "comment" to the vscode.l10n.t call.',
            'extension/src/loc/strings.ts:4: missing translator context; add a "comment" to the vscode.l10n.t call.',
            'extension/src/loc/strings.ts:7: missing translator context; add a "comment" to the vscode.l10n.t call.',
        ]);
    });

    test('matches duplicate vscode.l10n.t text to unchanged calls before checking the rest', () => {
        const base: Sources = {
            'extension/src/a.ts': "vscode.l10n.t({ message: 'Open', comment: 'Button label.' });",
            'extension/src/b.ts': "vscode.l10n.t('Close');",
            'extension/src/c.ts': "vscode.l10n.t({ message: 'Save', comment: 'Old note.' });",
        };
        const head: Sources = {
            'extension/src/a.ts': [
                "vscode.l10n.t('Open');",
                "vscode.l10n.t({ message: 'Open', comment: 'Button label.' });",
            ].join('\n'),
            'extension/src/b.ts': [
                "vscode.l10n.t({ message: 'Close', comment: 'Menu item.' });",
                "vscode.l10n.t('Close');",
            ].join('\n'),
            'extension/src/c.ts': [
                "vscode.l10n.t('Save');",
                "vscode.l10n.t({ message: 'Save', comment: 'New note.' });",
            ].join('\n'),
        };

        assert.deepEqual(findRuntimeNoteIssues(base, head), [
            'extension/src/a.ts:1: missing translator context; add a "comment" to the vscode.l10n.t call.',
            'extension/src/c.ts:1: missing translator context; add a "comment" to the vscode.l10n.t call.',
        ]);
    });

    test('keeps an existing call matched to its declaration when a new copy of its text is added', () => {
        const base: Sources = {
            'extension/src/loc/strings.ts': "export const closePanel = vscode.l10n.t('Close');",
        };
        const head: Sources = {
            'extension/src/loc/strings.ts': [
                "export const closePanel = vscode.l10n.t({ message: 'Close', comment: 'Button that closes the panel.' });",
                "export const closeWorkspace = vscode.l10n.t('Close');",
            ].join('\n'),
        };

        assert.deepEqual(findRuntimeNoteIssues(base, head), [
            'extension/src/loc/strings.ts:2: missing translator context; add a "comment" to the vscode.l10n.t call.',
        ]);
    });

    test('follows aliased vscode l10n imports', () => {
        const head: Sources = {
            'extension/src/alias.ts': [
                "import { l10n as loc } from 'vscode';",
                "import * as code from 'vscode';",
                "loc.t('Aliased');",
                "code.l10n.t('Namespaced');",
                "other.t('Not localized');",
            ].join('\n'),
        };

        assert.deepEqual(findRuntimeNoteIssues({}, head), [
            'extension/src/alias.ts:3: missing translator context; add a "comment" to the vscode.l10n.t call.',
            'extension/src/alias.ts:4: missing translator context; add a "comment" to the vscode.l10n.t call.',
        ]);
    });

    test('requires single-line vscode.l10n.t notes that mention each placeholder', () => {
        const head: Sources = {
            'extension/src/loc/strings.ts': [
                "vscode.l10n.t({ message: 'Started {0} of {1}', comment: 'Status text. {0} is the started count.', args: [a, b] });",
                "vscode.l10n.t({ message: 'Open {name}', comment: 'Command text.', args: { name } });",
                "vscode.l10n.t({ message: 'Open {path}', comment: ['Command text. {path} is a folder path.'], args: { path } });",
                "vscode.l10n.t({ message: 'Two lines', comment: ['First line.', 'Second line.'] });",
                "vscode.l10n.t({ message: 'Broken', comment: 'First line.\\nSecond line.' });",
                "vscode.l10n.t({ message: 'Blank', comment: ' ' });",
                "vscode.l10n.t({ message: 'Dynamic', comment: note });",
                "vscode.l10n.t({ message: 'Open {resource-name}', comment: 'Command text.', args: { 'resource-name': name } });",
                "vscode.l10n.t({ message: 'Item {01}', comment: 'List text. {1} is the item.', args: { '01': item } });",
            ].join('\n'),
        };

        assert.deepEqual(findRuntimeNoteIssues({}, head), [
            'extension/src/loc/strings.ts:1: translator note does not mention {1}.',
            'extension/src/loc/strings.ts:2: translator note does not mention {name}.',
            'extension/src/loc/strings.ts:4: translator note must be a single line.',
            'extension/src/loc/strings.ts:5: translator note must be a single line.',
            'extension/src/loc/strings.ts:6: missing translator context; add a "comment" to the vscode.l10n.t call.',
            'extension/src/loc/strings.ts:7: missing translator context; add a "comment" to the vscode.l10n.t call.',
            'extension/src/loc/strings.ts:8: translator note does not mention {resource-name}.',
            'extension/src/loc/strings.ts:9: translator note does not mention {01}.',
        ]);
    });

    test('compares commits or the working tree from the command line', () => {
        const repo = mkdtempSync(join(tmpdir(), 'aspire-translator-notes-'));
        try {
            const git = (...args: string[]) => execFileSync('git', args, { cwd: repo, encoding: 'utf8' }).trim();
            const write = (path: string, text: string) => {
                mkdirSync(dirname(join(repo, path)), { recursive: true });
                writeFileSync(join(repo, path), text);
            };
            const writeCatalog = (catalog: Catalog) => write('extension/package.nls.json', JSON.stringify(catalog, null, '\t'));
            const check = (...args: string[]) => spawnSync(process.execPath, [script, ...args], {
                cwd: join(repo, 'extension'),
                encoding: 'utf8',
                env: { ...process.env, ELECTRON_RUN_AS_NODE: '1' },
            });

            git('init', '-q');
            git('config', 'user.email', 'test@example.com');
            git('config', 'user.name', 'Test');
            write('extension/package.json', JSON.stringify({ description: '%extension.description%' }));
            writeCatalog({ 'extension.description': 'Aspire', 'command.start': 'Start' });
            write('extension/src/loc/strings.ts', "export const yes = vscode.l10n.t('Yes');\n");
            write('extension/src/test/fixture.ts', "vscode.l10n.t('Test only');\n");
            write('extension/src/old/removed.ts', "vscode.l10n.t('Removed');\n");
            git('add', '.');
            git('-c', 'commit.gpgsign=false', 'commit', '-qm', 'base');
            const base = git('rev-parse', 'HEAD');

            writeCatalog({ 'extension.description': 'Aspire tools', 'command.start': 'Start', 'command.stop': 'Stop' });
            write('extension/src/loc/strings.ts', "export const yes = vscode.l10n.t('Yes');\nexport const no = vscode.l10n.t('No');\n");
            write('extension/src/test/fixture.ts', "vscode.l10n.t('Changed test only');\n");
            git('add', '.');
            git('-c', 'commit.gpgsign=false', 'commit', '-qm', 'head');
            const expected = [
                'extension/package.nls.json:command.stop: missing translator context; add a non-empty "comment" array.',
                'extension/src/loc/strings.ts:2: missing translator context; add a "comment" to the vscode.l10n.t call.',
            ].join('\n');

            const committed = check('--base', base, '--head', 'HEAD');
            assert.equal(committed.status, 1, committed.stderr);
            assert.equal(committed.stderr.trim(), expected);
            assert.match(committed.stdout, /Skipped extension\/package\.nls\.json:extension\.description:/);

            // Replacing a tracked file's folder with a file makes the old path unreadable, not missing.
            rmSync(join(repo, 'extension', 'src', 'old'), { recursive: true });
            write('extension/src/old', '');
            const workingTree = check('--base', base);
            assert.equal(workingTree.status, 1, workingTree.stderr);
            assert.equal(workingTree.stderr.trim(), expected);

            writeCatalog({ 'extension.description': 'Aspire tools', 'command.start': 'Start', 'command.stop': { message: 'Stop', comment: ['Command.'] } });
            write('extension/src/loc/strings.ts', "export const yes = vscode.l10n.t('Yes');\nexport const no = vscode.l10n.t({ message: 'No', comment: 'Button label.' });\n");
            assert.equal(check('--base', base).status, 0);
            assert.equal(check('--base', base, '--head', 'HEAD').status, 1);
            assert.equal(check('--base', 'missing-commit').status, 2);

            write('extension/package.nls.json', '{');
            assert.equal(check('--base', base).status, 2);
        } finally {
            // On Windows CI, removing the temp repo can keep failing with EPERM after the test, while
            // something still holds a handle on it. Cleanup is best effort so that error can't hide or
            // replace the test result; the runner's temp folder is discarded with the job.
            try {
                rmSync(repo, { recursive: true, force: true, maxRetries: 5, retryDelay: 200 });
            } catch {
                // Leave the folder behind.
            }
        }
    });
});
