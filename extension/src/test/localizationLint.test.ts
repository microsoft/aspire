import * as assert from 'node:assert/strict';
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

    test('runs the manifest catalog rule in the default ESLint configuration', async () => {
        const eslint = new ESLint({ cwd: extensionRoot });
        const [result] = await eslint.lintText("export const yesLabel = 'Yes';", {
            filePath: join(extensionRoot, 'src/loc/strings.ts'),
        });

        assert.equal(result.fatalErrorCount, 0, JSON.stringify(result.messages));
        assert.ok(result.messages.some(({ ruleId, severity, message }) =>
            ruleId === 'localization/manifest-catalog' && severity === 2 &&
            message === 'Unused package.nls.json key "aspire-vscode.strings.no".'));
    });

    test('reports missing manifest label references and unused catalog keys', () => {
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
            'aspire-vscode.strings.error': 'Error: {0}',
            'aspire-vscode.strings.stopLabel': 'Stop',
            'aspire-vscode.strings.startLabel': 'Start',
            'aspire-vscode.strings.unusedLabel': 'Not imported',
            dotnet: 'No catalog lookup uses this key',
            'used.by.code': 'Open',
            'unused.same.text': 'Stop',
            'unused.in.comment': 'Unused',
            'obsolete.but.baselined': 'Old',
        };
        const sources = {
            'src/loc/strings.ts': [
                "export const errorMessage = (error: string) => vscode.l10n.t('Error: {0}', error);",
                "export const stopLabel = vscode.l10n.t('Stop');",
                "export const startLabel = vscode.l10n.t('Start');",
                "export const unusedLabel = vscode.l10n.t('Not imported');",
            ].join('\n'),
            'src/prompts.ts': [
                "import { errorMessage, stopLabel as stop } from './loc/strings';",
                "import * as messages from './loc/strings';",
                "const runtime = 'dotnet';",
                'showMessage(errorMessage(error), stop, messages.startLabel);',
                "const label = labels['used.by.code'];",
                "// Don't count 'unused.in.comment'.",
            ].join('\n'),
        };

        assert.deepEqual(findManifestIssues(manifest, catalog, sources, ['obsolete.but.baselined', 'missing']), [
            'package.json contributes.commands[0].category references missing package.nls.json key "missing".',
            'package.json contributes.commands[1].title references missing package.nls.json key "constructor".',
            'Unused package.nls.json key "aspire-vscode.strings.unusedLabel".',
            'Unused package.nls.json key "dotnet".',
            'Unused package.nls.json key "unused.in.comment".',
            'Unused package.nls.json key "unused.same.text".',
        ]);
    });
});
