import * as assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { ESLint } from 'eslint';

const extensionRoot = resolve(__dirname, '..', '..');

async function lintPrompts(source: string, config?: ESLint.Options['overrideConfig'], file = 'src/prompt-fixture.ts') {
    const eslint = new ESLint({ cwd: extensionRoot, overrideConfig: config });
    const [result] = await eslint.lintText(source, { filePath: join(extensionRoot, file) });
    assert.equal(result.fatalErrorCount, 0, JSON.stringify(result.messages));
    return result.messages
        .filter(message => message.ruleId === 'localization/no-hardcoded-prompts')
        .map(({ line, message, severity }) => ({ line, message, severity }));
}

suite('VS Code localization lint', () => {
    test('reports hardcoded notifications, details, and action labels', async () => {
        const messages = await lintPrompts([
            "import * as vscode from 'vscode';",
            'vscode.window.showWarningMessage(`Restart ${appName}?`,',
            "    { modal: true, detail: 'AppHost is still running.' },",
            "    'Restart', { title: 'Wait', isCloseAffordance: true });",
        ].join('\n'));

        assert.deepEqual(messages.map(({ line, severity }) => [line, severity]), [[2, 2], [3, 2], [4, 2], [4, 2]]);
        assert.ok(messages.every(({ message }) => message.includes('src/loc/strings.ts')));
    });

    test('reports input, picker, and progress text in inline options and local constants', async () => {
        const messages = await lintPrompts([
            "import { window as ui } from 'vscode';",
            "const title = 'Choose an environment';",
            "const options = { title, placeHolder: 'Select one', ignoreFocusOut: true };",
            "ui.showQuickPick([{ label: 'Dev', detail: environmentDetails }], options);",
            "ui.showInputBox({ prompt: 'Enter a name', placeHolder: 'Name', value: 'sample-app' });",
            "ui.withProgress({ title: 'Starting AppHost', location: 15 }, start);",
            'const picker = ui.createQuickPick();',
            "picker.placeholder = 'Select a resource';",
            "ui.showOpenDialog({ openLabel: 'Open project', filters: { Projects: ['csproj'] } });",
        ].join('\n'));

        assert.deepEqual(messages.map(({ line }) => line), [2, 3, 4, 5, 5, 6, 8, 9]);
    });

    test('allows localized and runtime values without linting unrelated calls or test fixtures', async () => {
        const source = [
            "import * as vscode from 'vscode';",
            "import { errorMessage, yesLabel } from './loc/strings';",
            'vscode.window.showErrorMessage(errorMessage(error), yesLabel);',
            'vscode.window.showQuickPick(userChoices, { title: remoteTitle });',
            'vscode.window.showInformationMessage(`${messageFromCli}`);',
            "const window = { showErrorMessage: console.error };",
            "window.showErrorMessage('Log only');",
            "function unrelated(vscode: OtherApi) { vscode.window.showWarningMessage('Not VS Code'); }",
        ].join('\n');

        assert.deepEqual(await lintPrompts(source), []);
        assert.deepEqual(await lintPrompts("import {window} from 'vscode'; window.showErrorMessage('Test only');",
            undefined, 'src/test/prompt-fixture.ts'), []);
    });

    test('requires inline VS Code translations to be declared in strings.ts', async () => {
        const messages = await lintPrompts([
            "import * as code from 'vscode';",
            "import { l10n, window } from 'vscode';",
            "window.showErrorMessage(code.l10n.t('Restart {0}?', appName));",
            "window.showInputBox({ prompt: l10n.t({ message: 'Enter a name', comment: ['Name of the app'] }) });",
        ].join('\n'));

        assert.deepEqual(messages.map(({ line }) => line), [3, 4]);
    });

    test('reports literal interpolations in otherwise dynamic templates', async () => {
        const messages = await lintPrompts([
            "import { window } from 'vscode';",
            "const title = 'Restart the AppHost';",
            'window.showInputBox({ title: `${title}` });',
            'window.showInputBox({ title: `${titleFromCli}` });',
        ].join('\n'));

        assert.deepEqual(messages.map(({ line }) => line), [2]);
    });

    test('reports hardcoded labels assigned to quick picker items', async () => {
        const messages = await lintPrompts([
            "import { window } from 'vscode';",
            'const picker = window.createQuickPick();',
            "picker.items = [...localizedItems, { label: 'Dev', description: environmentDescription }];",
        ].join('\n'));

        assert.deepEqual(messages.map(({ line }) => line), [3]);
    });

    test('recognizes local aliases of the VS Code window', async () => {
        const messages = await lintPrompts([
            "import * as vscode from 'vscode';",
            "import { window } from 'vscode';",
            'const ui = vscode.window;',
            'const sameUi = ui;',
            "sameUi.showWarningMessage('Restart?');",
            'const otherAlias = window;',
            "otherAlias.showErrorMessage('Failed');",
        ].join('\n'));

        assert.deepEqual(messages.map(({ line }) => line), [5, 7]);
    });

    test('only checks option values that can reach the prompt after spreads', async () => {
        const messages = await lintPrompts([
            "import { window } from 'vscode';",
            "const defaults = { title: 'Fallback title' };",
            'window.showInputBox({ ...defaults, title: localizedTitle });',
            "window.showInputBox({ title: 'Never shown', ...{ title: localizedTitle } });",
            'window.showInputBox({ ...defaults });',
            "window.showInputBox({ title: 'Sometimes shown', ...(named ? { title: localizedTitle } : {}) });",
        ].join('\n'));

        assert.deepEqual(messages.map(({ line }) => line), [2, 6]);
    });

    test('reports string and object input validation messages', async () => {
        const messages = await lintPrompts([
            "import { window } from 'vscode';",
            'const input = window.createInputBox();',
            "input.validationMessage = 'Enter a name';",
            "input.validationMessage = { message: 'Name is too long', severity: 2 };",
            'input.validationMessage = undefined;',
        ].join('\n'));

        assert.deepEqual(messages.map(({ line }) => line), [3, 4]);
    });

    test('checks showInputBox validation callbacks and ignores unrelated returns', async () => {
        const messages = await lintPrompts([
            "import { window } from 'vscode';",
            "const validate = value => value ? undefined : 'Enter a name';",
            'window.showInputBox({ validateInput: validate });',
            'window.showInputBox({ async validateInput(value) {',
            "    const getValue = () => 'Not a validation message';",
            "    if (value === getValue()) { return { message: 'Name is reserved', severity: 2 }; }",
            '    return localizedValidation;',
            '} });',
        ].join('\n'));

        assert.deepEqual(messages.map(({ line }) => line), [2, 6]);
    });

    test('checks local function declarations used as validation callbacks', async () => {
        const messages = await lintPrompts([
            "import { window } from 'vscode';",
            'window.showInputBox({ validateInput: validate });',
            'function validate(value: string) {',
            "    function unrelated() { return 'Not a validation message'; }",
            "    return value ? localizedValidation : 'Enter a name';",
            '}',
        ].join('\n'));

        assert.deepEqual(messages.map(({ line }) => line), [5]);
    });

    test('checks labels returned from quick-pick array maps', async () => {
        const messages = await lintPrompts([
            "import { window } from 'vscode';",
            "window.showQuickPick(environments.map(env => ({ label: env.name, detail: 'An environment' })));",
            "window.showQuickPick(environments.map(env => `${env.name}`));",
        ].join('\n'));

        assert.deepEqual(messages.map(({ line }) => line), [2]);
    });

    test('checks the value passed after a direct option assignment', async () => {
        const messages = await lintPrompts([
            "import { window } from 'vscode';",
            "const options = { title: 'Never shown', placeHolder: localizedPlaceholder };",
            'options.title = localizedTitle;',
            "options.placeHolder = 'New placeholder';",
            'window.showInputBox(options);',
        ].join('\n'));

        assert.deepEqual(messages.map(({ line }) => line), [4]);
    });

    test('checks direct option assignments through type assertions', async () => {
        const messages = await lintPrompts([
            "import { window, InputBoxOptions } from 'vscode';",
            "const options = { title: localizedTitle, placeHolder: 'Never shown' };",
            "options.title = 'New title';",
            'options.placeHolder = localizedPlaceholder;',
            'window.showInputBox((options as InputBoxOptions)!);',
        ].join('\n'));

        assert.deepEqual(messages.map(({ line }) => line), [3]);
    });

    test('grandfathers an existing occurrence without hiding a new one', async () => {
        const messages = await lintPrompts([
            "import { window } from 'vscode';",
            "window.showWarningMessage('Restart?');",
            "window.showWarningMessage('Restart?');",
            "window.showWarningMessage('Restart again?');",
        ].join('\n'), {
            rules: {
                'localization/no-hardcoded-prompts': ['error', { 'src/prompt-fixture.ts': {
                    'showWarningMessage message: Restart?': 1,
                } }],
            },
        });

        assert.deepEqual(messages.map(({ line }) => line), [3, 4]);
    });

    test('checks text passed to configured prompt wrappers', async () => {
        const messages = await lintPrompts([
            "import { showNotice } from './notices';",
            "showNotice('Restart?', { title: 'Restart AppHost', detail: localizedDetail });",
            "notices.showNotice(localizedText, { title: localizedTitle, detail: 'Still running' });",
            "showNotice(localizedText, { source: 'tree' });",
            "showOther('Not a wrapper');",
        ].join('\n'), {
            rules: {
                'localization/no-hardcoded-prompts': ['error', {}, { wrappers: { showNotice: ['0', '1.title', '1.detail'] } }],
            },
        });

        assert.deepEqual(messages.map(({ line, message }) => [line, message]), [
            [2, 'Use src/loc/strings.ts for showNotice argument 0: Restart?'],
            [2, 'Use src/loc/strings.ts for showNotice argument 1.title: Restart AppHost'],
            [3, 'Use src/loc/strings.ts for showNotice argument 1.detail: Still running'],
        ]);
    });

    test('reports raw error text in notifications and prompt wrappers', async () => {
        const messages = await lintPrompts([
            "import * as vscode from 'vscode';",
            'vscode.window.showErrorMessage(error.message);',
            'vscode.window.showWarningMessage(`${(err as Error).message}`);',
            'vscode.window.showErrorMessage(failedToStart(error.message));',
            'vscode.window.showInformationMessage(localized, { detail: error.message });',
            'showNotice(err.message);',
            "const notice = { message: noCsprojFound }, raw = { message: error.message };",
            'vscode.window.showInformationMessage(notice.message);',
            'vscode.window.showErrorMessage(raw.message);',
            'vscode.window.showErrorMessage(err?.message as string);',
            "vscode.window.showErrorMessage(err?.message ?? failedToStart('x'));",
            "const either = ok ? { message: failedToStart('x') } : err;",
            'vscode.window.showErrorMessage(either.message);',
            "const spread = { message: failedToStart('x'), ...response };",
            'vscode.window.showErrorMessage(spread.message);',
            "const extra = { code: 1 }, literalSpread = { message: noCsprojFound, ...extra, ...{ detail: 2 } };",
            'vscode.window.showErrorMessage(literalSpread.message);',
            "const shadowed = { message: noCsprojFound, ...{ message: error.message } };",
            'vscode.window.showErrorMessage(shadowed.message);',
        ].join('\n'), {
            rules: {
                'localization/no-hardcoded-prompts': ['error', {}, { wrappers: { showNotice: ['0'] } }],
            },
        });

        assert.deepEqual(messages.map(({ line, message }) => [line, message]), [
            [2, 'Pass error text through a localized string from src/loc/strings.ts for showErrorMessage message: error.message'],
            [3, 'Pass error text through a localized string from src/loc/strings.ts for showWarningMessage message: (err as Error).message'],
            [5, 'Pass error text through a localized string from src/loc/strings.ts for showInformationMessage options/action.detail: error.message'],
            [6, 'Pass error text through a localized string from src/loc/strings.ts for showNotice argument 0: err.message'],
            [7, 'Pass error text through a localized string from src/loc/strings.ts for showErrorMessage message: error.message'],
            [10, 'Pass error text through a localized string from src/loc/strings.ts for showErrorMessage message: err?.message'],
            [11, 'Pass error text through a localized string from src/loc/strings.ts for showErrorMessage message: err?.message'],
            [13, 'Pass error text through a localized string from src/loc/strings.ts for showErrorMessage message: either.message'],
            [15, 'Pass error text through a localized string from src/loc/strings.ts for showErrorMessage message: spread.message'],
            [18, 'Pass error text through a localized string from src/loc/strings.ts for showErrorMessage message: error.message'],
        ]);
    });

    test('runs the manifest catalog rule in the default ESLint configuration', async () => {
        const baseline = JSON.parse(readFileSync(join(extensionRoot, 'scripts', 'localization-lint-baseline.json'), 'utf8'));
        const config = await new ESLint({ cwd: extensionRoot }).calculateConfigForFile(join(extensionRoot, 'src/loc/strings.ts'));

        assert.deepEqual(config?.rules?.['localization/manifest-catalog'], [2, baseline.unusedCatalogKeys]);
    });

    test('reports missing manifest label references and unused manifest keys', () => {
        const { findManifestIssues }: {
            findManifestIssues(manifest: object, catalog: Record<string, string | { message: string; comment: string[] }>, sources: Record<string, string>, knownUnused: string[]): string[];
        } = require(join(extensionRoot, 'scripts', 'localization-lint.cjs'));
        const manifest = {
            contributes: {
                commands: [{ title: '%command.title%', category: '%missing%' }, { title: '%constructor%' }],
                configuration: { properties: { 'aspire.target': { enumDescriptions: ['%enum.first%', '100% complete'] } } },
            },
        };
        const catalog = {
            'command.title': 'Start',
            'enum.first': { message: '[Local](command:aspire-vscode.local)', comment: ['Keep the command link target unchanged.'] },
            'used.by.code': 'Open',
            'unused.same.text': 'Start',
            'unused.in.comment': 'Unused',
            'obsolete.but.baselined': 'Old',
        };
        const sources = {
            'src/prompts.ts': [
                "import * as strings from './loc/strings';",
                "const label = labels['used.by.code'];",
                "const runtime = strings['unused.same.text'];",
                "// Don't count 'unused.in.comment'.",
            ].join('\n'),
        };

        assert.deepEqual(findManifestIssues(manifest, catalog, sources, ['obsolete.but.baselined', 'missing']), [
            'package.json contributes.commands[0].category references missing package.nls.json key "missing".',
            'package.json contributes.commands[1].title references missing package.nls.json key "constructor".',
            'Unused package.nls.json key "unused.in.comment".',
            'Unused package.nls.json key "unused.same.text".',
        ]);
    });
});
