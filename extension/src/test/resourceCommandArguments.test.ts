import * as assert from 'assert';
import * as sinon from 'sinon';
import * as vscode from 'vscode';
import * as cliModule from '../utils/process/cliProcess';
import { AspireTerminalProvider } from '../utils/AspireTerminalProvider';
import {
    buildResourceCommandCliArgs,
    collectResourceCommandArguments,
    confirmSecretArgumentWarning,
    getResourceCommandArgumentValidationMessage,
    hasDynamicResourceCommandArguments,
    resourceCommandSecretWarningSuppressedKey,
    ResourceCommandArgumentValue,
} from '../views/ResourceCommandArguments';
import { createResourceCommandArgumentLoader } from '../views/ResourceCommandArgumentsLoader';
import { ResourceCommandArgumentInputJson } from '../data/AppHostDataRepository';
import { parseCliJsonOutput } from '../data/appHostCliRunner';
import {
    resourceCommandArgumentInputTitle,
    resourceCommandArgumentsTitle,
    resourceCommandFileFilterLabel,
    resourceCommandFileInputsUnsupported,
    resourceCommandFileLocationUnsupported,
    resourceCommandSelectFiles,
    resourceCommandSkipFile,
    selectFileTitle,
} from '../loc/strings';
import { extensionLogOutputChannel } from '../utils/logging';
import { workspaceFolderCliPathTarget } from '../utils/cliPathVariables';

function makeInput(overrides: Partial<ResourceCommandArgumentInputJson> = {}): ResourceCommandArgumentInputJson {
    return {
        name: 'message',
        label: 'Message',
        description: null,
        inputType: 'Text',
        required: false,
        placeholder: null,
        value: null,
        options: null,
        maxLength: null,
        ...overrides,
    };
}

function createLoadingQuickPick() {
    return {
        title: '',
        placeholder: '',
        busy: false,
        enabled: true,
        ignoreFocusOut: false,
        show: sinon.spy(),
        dispose: sinon.spy(),
    };
}

class TestMemento implements vscode.Memento {
    private readonly values = new Map<string, unknown>();

    keys(): readonly string[] {
        return [...this.values.keys()];
    }

    get<T>(key: string): T | undefined;
    get<T>(key: string, defaultValue: T): T;
    get<T>(key: string, defaultValue?: T): T | undefined {
        return this.values.has(key) ? this.values.get(key) as T : defaultValue;
    }

    update(key: string, value: unknown): Thenable<void> {
        this.values.set(key, value);
        return Promise.resolve();
    }

    setKeysForSync(): void {
    }
}

suite('ResourceCommandArguments', () => {
    suite('file inputs', () => {
        let sandbox: sinon.SinonSandbox;

        setup(() => {
            sandbox = sinon.createSandbox();
        });

        teardown(() => {
            sandbox.restore();
        });

        function makeFileInput(required: boolean, maxFileCount = 1): ResourceCommandArgumentInputJson {
            return parseCliJsonOutput<ResourceCommandArgumentInputJson>(JSON.stringify({
                ...makeInput({ name: 'attachments', label: 'Attachments', required }),
                inputType: 'File',
                fileFilter: '.txt',
                maxFileCount,
            }));
        }

        function selectFileAction(label: string) {
            return sandbox.stub(vscode.window, 'showQuickPick').callsFake(async items => {
                const choices = await items as readonly vscode.QuickPickItem[];
                const selected = choices.find(item => item.label === label);
                assert.ok(selected, `Expected file action: ${label}`);
                return selected;
            });
        }

        test('selects one file and submits its path as one option', async () => {
            const file = vscode.Uri.file('/workspace/report.txt');
            const picker = sandbox.stub(vscode.window, 'showOpenDialog').resolves([file]);

            const result = await collectResourceCommandArguments('import', {
                description: null,
                argumentInputs: [makeFileInput(true)],
            });

            sinon.assert.calledOnce(picker);
            const options = picker.firstCall.args[0];
            assert.strictEqual(options?.canSelectMany ?? false, false);
            assert.strictEqual(options?.canSelectFiles ?? true, true);
            assert.strictEqual(options?.canSelectFolders ?? false, false);
            assert.strictEqual(options?.title, resourceCommandArgumentInputTitle(resourceCommandArgumentsTitle('import'), 'Attachments'));
            assert.strictEqual(options?.openLabel, selectFileTitle);
            assert.deepStrictEqual(options?.filters, { [resourceCommandFileFilterLabel]: ['txt'] });
            assert.deepStrictEqual(result, { args: ['--', `--attachments=${file.fsPath}`], containsSecret: false });
        });

        test('selects multiple files and submits one option per path', async () => {
            const first = vscode.Uri.file('/workspace/first report.txt');
            const second = vscode.Uri.file('/workspace/second.txt');
            const picker = sandbox.stub(vscode.window, 'showOpenDialog').resolves([first, second]);

            const result = await collectResourceCommandArguments('import', {
                description: null,
                argumentInputs: [makeFileInput(true, 2)],
            });

            sinon.assert.calledOnce(picker);
            assert.strictEqual(picker.firstCall.args[0]?.canSelectMany, true);
            assert.strictEqual(picker.firstCall.args[0]?.openLabel, resourceCommandSelectFiles);
            assert.deepStrictEqual(result, {
                args: ['--', `--attachments=${first.fsPath}`, `--attachments=${second.fsPath}`],
                containsSecret: false,
            });
        });

        test('skips an optional file without opening the picker', async () => {
            const action = selectFileAction(resourceCommandSkipFile);
            const picker = sandbox.stub(vscode.window, 'showOpenDialog').resolves(undefined);

            const result = await collectResourceCommandArguments('import', {
                description: null,
                argumentInputs: [makeFileInput(false)],
            });

            sinon.assert.calledOnce(action);
            sinon.assert.notCalled(picker);
            assert.deepStrictEqual(result, { args: [], containsSecret: false });
        });

        test('cancels the command when the optional file picker is dismissed', async () => {
            const action = selectFileAction(selectFileTitle);
            const picker = sandbox.stub(vscode.window, 'showOpenDialog').resolves(undefined);

            const result = await collectResourceCommandArguments('import', {
                description: null,
                argumentInputs: [makeFileInput(false)],
            });

            sinon.assert.calledOnce(action);
            sinon.assert.calledOnce(picker);
            assert.strictEqual(result, undefined);
        });

        test('cancels when no optional file action is chosen', async () => {
            sandbox.stub(vscode.window, 'showQuickPick').resolves(undefined);
            const picker = sandbox.stub(vscode.window, 'showOpenDialog');

            const result = await collectResourceCommandArguments('import', {
                description: null,
                argumentInputs: [makeFileInput(false)],
            });

            sinon.assert.notCalled(picker);
            assert.strictEqual(result, undefined);
        });

        test('cancels when the file picker returns an empty selection', async () => {
            sandbox.stub(vscode.window, 'showOpenDialog').resolves([]);

            const result = await collectResourceCommandArguments('import', {
                description: null,
                argumentInputs: [makeFileInput(true)],
            });

            assert.strictEqual(result, undefined);
        });

        test('does not apply a partial file filter', async () => {
            const picker = sandbox.stub(vscode.window, 'showOpenDialog').resolves([vscode.Uri.file('/workspace/report.txt')]);

            for (const fileFilter of ['.txt, image/*', 'text/plain', '.tar.gz, .txt']) {
                await collectResourceCommandArguments('import', {
                    description: null,
                    argumentInputs: [{ ...makeFileInput(true), fileFilter }],
                });
                assert.strictEqual(picker.lastCall.args[0]?.filters, undefined, fileFilter);
            }
        });

        test('rejects a non-file URI instead of submitting a path', async () => {
            sandbox.stub(vscode.window, 'showOpenDialog').resolves([vscode.Uri.parse('untitled:report.txt')]);
            const warning = sandbox.stub(vscode.window, 'showWarningMessage').resolves(undefined);

            const result = await collectResourceCommandArguments('import', {
                description: null,
                argumentInputs: [makeFileInput(true)],
            });

            sinon.assert.calledWith(warning, resourceCommandFileLocationUnsupported);
            assert.strictEqual(result, undefined);
        });

        test('warns when the CLI omits file selection metadata', async () => {
            const picker = sandbox.stub(vscode.window, 'showOpenDialog');
            const warning = sandbox.stub(vscode.window, 'showWarningMessage').resolves(undefined);

            const result = await collectResourceCommandArguments('import', {
                description: null,
                argumentInputs: [makeInput({ inputType: 'File', required: true })],
            });

            sinon.assert.notCalled(picker);
            sinon.assert.calledWith(warning, resourceCommandFileInputsUnsupported);
            assert.strictEqual(result, undefined);
        });

        test('keeps multiple file paths on a compatible dynamic reload', async () => {
            const first = vscode.Uri.file('/workspace/first report.txt');
            const second = vscode.Uri.file('/workspace/second.txt');
            const picker = sandbox.stub(vscode.window, 'showOpenDialog').resolves([first, second]);
            sandbox.stub(vscode.window, 'createQuickPick').returns(createLoadingQuickPick() as unknown as vscode.QuickPick<vscode.QuickPickItem>);
            const input = {
                ...makeFileInput(true),
                maxFileCount: undefined,
                allowMultipleFiles: true,
                dynamicLoading: { alwaysLoadOnStart: true },
            };
            const expectedArgs = ['--', `--attachments=${first.fsPath}`, `--attachments=${second.fsPath}`];
            const reloadArgs: string[][] = [];

            const result = await collectResourceCommandArguments('import', {
                description: null,
                argumentInputs: [input],
            }, {
                loadDynamicArguments: async values => {
                    reloadArgs.push(buildResourceCommandCliArgs(values));
                    return [{ ...input, label: 'Updated attachments', value: null }];
                },
            });

            sinon.assert.calledOnce(picker);
            assert.strictEqual(picker.firstCall.args[0]?.canSelectMany, true);
            assert.deepStrictEqual(reloadArgs, [[], expectedArgs]);
            assert.deepStrictEqual(result, { args: expectedArgs, containsSecret: false });
        });

        test('prompts again if reloaded metadata no longer allows the selected file count', async () => {
            const first = vscode.Uri.file('/workspace/first.txt');
            const second = vscode.Uri.file('/workspace/second.txt');
            const picker = sandbox.stub(vscode.window, 'showOpenDialog');
            picker.onFirstCall().resolves([first, second]);
            picker.onSecondCall().resolves([second]);
            sandbox.stub(vscode.window, 'createQuickPick').returns(createLoadingQuickPick() as unknown as vscode.QuickPick<vscode.QuickPickItem>);
            const input = { ...makeFileInput(true, 2), dynamicLoading: { alwaysLoadOnStart: true } };

            const result = await collectResourceCommandArguments('import', {
                description: null,
                argumentInputs: [input],
            }, {
                loadDynamicArguments: async values => [{ ...input, maxFileCount: values.length > 0 ? 1 : 2 }],
            });

            sinon.assert.calledTwice(picker);
            assert.strictEqual(picker.secondCall.args[0]?.canSelectMany, false);
            assert.deepStrictEqual(result, { args: ['--', `--attachments=${second.fsPath}`], containsSecret: false });
        });
    });

    test('builds exact-name command options after delimiter', () => {
        const values: ResourceCommandArgumentValue[] = [
            { input: makeInput({ name: 'LogLevel', inputType: 'Choice' }), value: 'Debug' },
            { input: makeInput({ name: 'timeoutMilliseconds', inputType: 'Number' }), value: '1000' },
        ];

        assert.deepStrictEqual(buildResourceCommandCliArgs(values), [
            '--',
            '--LogLevel=Debug',
            '--timeoutMilliseconds=1000',
        ]);
    });

    test('encodes boolean values as single option tokens', () => {
        const values: ResourceCommandArgumentValue[] = [
            { input: makeInput({ name: 'enabled', inputType: 'Boolean' }), value: 'false' },
        ];

        assert.deepStrictEqual(buildResourceCommandCliArgs(values), ['--', '--enabled=false']);
    });

    test('submits choice option values instead of display labels', () => {
        const values: ResourceCommandArgumentValue[] = [
            {
                input: makeInput({
                    name: 'mode',
                    inputType: 'Choice',
                    options: {
                        'dry-run': 'Dry run',
                    },
                }),
                value: 'dry-run',
            },
        ];

        assert.deepStrictEqual(buildResourceCommandCliArgs(values), ['--', '--mode=dry-run']);
    });

    test('preserves spaces quotes and shell metacharacters as single argument values', () => {
        const value = 'hello world "quoted" $PATH ; & | < >';
        const values: ResourceCommandArgumentValue[] = [
            { input: makeInput({ name: 'message' }), value },
        ];

        assert.deepStrictEqual(buildResourceCommandCliArgs(values), ['--', `--message=${value}`]);
    });

    test('preserves option-like values without splitting them off as new options', () => {
        const values: ResourceCommandArgumentValue[] = [
            { input: makeInput({ name: 'message' }), value: '--help' },
            { input: makeInput({ name: 'flag', inputType: 'Choice' }), value: '-x' },
        ];

        assert.deepStrictEqual(buildResourceCommandCliArgs(values), [
            '--',
            '--message=--help',
            '--flag=-x',
        ]);
    });

    test('skips empty optional non-boolean inputs but submits booleans', () => {
        const values: ResourceCommandArgumentValue[] = [
            { input: makeInput({ name: 'optionalText', inputType: 'Text' }), value: '' },
            { input: makeInput({ name: 'optionalSecret', inputType: 'SecretText' }), value: '' },
            { input: makeInput({ name: 'optionalNumber', inputType: 'Number' }), value: '' },
            { input: makeInput({ name: 'requireHealthy', inputType: 'Boolean' }), value: 'false' },
        ];

        assert.deepStrictEqual(buildResourceCommandCliArgs(values), ['--', '--requireHealthy=false']);
    });

    test('submits empty value to clear a prefilled text or choice default', () => {
        const values: ResourceCommandArgumentValue[] = [
            { input: makeInput({ name: 'message', inputType: 'Text', value: 'previous' }), value: '' },
            { input: makeInput({ name: 'token', inputType: 'SecretText', value: 'old-token' }), value: '' },
            {
                input: makeInput({
                    name: 'mode',
                    inputType: 'Choice',
                    value: 'previous',
                    allowCustomChoice: true,
                }),
                value: '',
            },
        ];

        assert.deepStrictEqual(buildResourceCommandCliArgs(values), [
            '--',
            '--message=',
            '--token=',
            '--mode=',
        ]);
    });

    test('skips empty number even when a default value was prefilled', () => {
        const values: ResourceCommandArgumentValue[] = [
            { input: makeInput({ name: 'timeout', inputType: 'Number', value: '42' }), value: '' },
        ];

        assert.deepStrictEqual(buildResourceCommandCliArgs(values), []);
    });

    test('omits delimiter when no values are submitted', () => {
        const values: ResourceCommandArgumentValue[] = [
            { input: makeInput({ name: 'optional' }), value: '' },
        ];

        assert.deepStrictEqual(buildResourceCommandCliArgs(values), []);
    });

    test('validates required input', () => {
        const input = makeInput({ required: true });

        assert.strictEqual(getResourceCommandArgumentValidationMessage(input, '   '), 'This field is required.');
    });

    test('does not require boolean input text', () => {
        const input = makeInput({ inputType: 'Boolean', required: true });

        assert.strictEqual(getResourceCommandArgumentValidationMessage(input, ''), undefined);
    });

    test('validates invariant-culture numbers', () => {
        const input = makeInput({ inputType: 'Number' });

        assert.strictEqual(getResourceCommandArgumentValidationMessage(input, '1.5'), undefined);
        assert.strictEqual(getResourceCommandArgumentValidationMessage(input, '-1.5'), undefined);
        assert.strictEqual(getResourceCommandArgumentValidationMessage(input, '.5'), undefined);
        assert.strictEqual(getResourceCommandArgumentValidationMessage(input, '1e3'), undefined);
        assert.strictEqual(getResourceCommandArgumentValidationMessage(input, '+1.5E-2'), undefined);
        assert.strictEqual(getResourceCommandArgumentValidationMessage(input, '1,5'), 'Enter a number using invariant culture, for example 1, -1.5, or 1e3.');
    });

    test('validates maximum length', () => {
        const input = makeInput({ maxLength: 3 });

        assert.strictEqual(getResourceCommandArgumentValidationMessage(input, 'abcd'), 'Value must be 3 characters or fewer.');
    });

    test('detects enabled dynamic arguments', () => {
        assert.strictEqual(hasDynamicResourceCommandArguments({
            description: null,
            argumentInputs: [
                makeInput({ name: 'browser' }),
                makeInput({ dynamicLoading: { alwaysLoadOnStart: true, dependsOnInputs: ['browser'] } }),
            ],
        }), true);
    });

    test('detects disabled dynamic arguments', () => {
        assert.strictEqual(hasDynamicResourceCommandArguments({
            description: null,
            argumentInputs: [
                makeInput({ dynamicLoading: { alwaysLoadOnStart: true }, disabled: true }),
            ],
        }), true);
    });

    test('blocks dynamic arguments when no loader is available', async () => {
        const warningStub = sinon.stub(vscode.window, 'showWarningMessage').resolves(undefined);
        const quickPickStub = sinon.stub(vscode.window, 'showQuickPick');

        try {
            const result = await collectResourceCommandArguments('open', {
                description: null,
                argumentInputs: [
                    makeInput({ inputType: 'SecretText' }),
                    makeInput({ inputType: 'Choice', dynamicLoading: { dependsOnInputs: ['message'] } }),
                ],
            });

            assert.strictEqual(result, undefined);
            assert.strictEqual(warningStub.calledOnce, true);
            assert.strictEqual(quickPickStub.called, false);
        }
        finally {
            warningStub.restore();
            quickPickStub.restore();
        }
    });

    test('focuses only the typed custom value, not an option whose value reads like its description', async () => {
        type Item = vscode.QuickPickItem & { value: string };
        let changeValue: (value: string) => void = () => { };
        let accept: () => void = () => { };
        const state = { value: '', items: [] as Item[], activeItems: [] as Item[], selectedItems: [] as Item[] };
        const quickPick = Object.assign(state, {
            ...createLoadingQuickPick(),
            onDidChangeValue: (handler: (value: string) => void) => { changeValue = handler; return { dispose() { } }; },
            onDidAccept: (handler: () => void) => { accept = handler; return { dispose() { } }; },
            onDidHide: () => ({ dispose() { } }),
            show: sinon.spy((): void => {
                // An option's raw value is shown as its description, the same field the custom-value row
                // uses for "Custom value". Typing a label that matches an option adds no custom row.
                state.value = 'Production';
                changeValue('Production');
                assert.deepStrictEqual(state.activeItems, []);
                state.value = 'Staging';
                changeValue('Staging');
                assert.deepStrictEqual(state.activeItems.map((item: Item) => item.value), ['Staging']);
                state.selectedItems = [state.activeItems[0]];
                accept();
            }),
        });
        const createQuickPickStub = sinon.stub(vscode.window, 'createQuickPick').returns(quickPick as unknown as vscode.QuickPick<vscode.QuickPickItem>);

        try {
            const result = await collectResourceCommandArguments('deploy', {
                description: null,
                argumentInputs: [
                    makeInput({ name: 'environment', inputType: 'Choice', allowCustomChoice: true, options: { 'Custom value': 'Production Archive', production: 'Production' } }),
                ],
            });

            assert.deepStrictEqual(result?.args, ['--', '--environment=Staging']);
        }
        finally {
            createQuickPickStub.restore();
        }
    });

    test('loads dynamic arguments before prompting', async () => {
        const warningStub = sinon.stub(vscode.window, 'showWarningMessage').resolves(undefined);
        const quickPick = createLoadingQuickPick();
        const createQuickPickStub = sinon.stub(vscode.window, 'createQuickPick').returns(quickPick as unknown as vscode.QuickPick<vscode.QuickPickItem>);
        let loadCount = 0;

        try {
            const result = await collectResourceCommandArguments('open', {
                description: null,
                argumentInputs: [
                    makeInput({ inputType: 'Choice', dynamicLoading: { alwaysLoadOnStart: true } }),
                ],
            }, {
                loadDynamicArguments: async values => {
                    assert.deepStrictEqual(values, []);
                    loadCount++;
                    return [
                        makeInput({ inputType: 'Choice', disabled: true, dynamicLoading: { alwaysLoadOnStart: true } }),
                    ];
                },
            });

            assert.deepStrictEqual(result?.args, []);
            assert.strictEqual(result?.containsSecret, false);
            assert.strictEqual(loadCount, 1);
            assert.strictEqual(warningStub.called, false);
            assert.strictEqual(quickPick.show.calledOnce, true);
            assert.strictEqual(quickPick.dispose.calledOnce, true);
            assert.strictEqual(quickPick.busy, true);
            assert.strictEqual(quickPick.enabled, false);
            assert.strictEqual(quickPick.placeholder, 'Updating command inputs...');
        }
        finally {
            createQuickPickStub.restore();
            warningStub.restore();
        }
    });

    test('loads initially disabled dynamic arguments before deciding whether to prompt', async () => {
        const warningStub = sinon.stub(vscode.window, 'showWarningMessage').resolves(undefined);
        let loadCount = 0;

        try {
            const result = await collectResourceCommandArguments('open', {
                description: null,
                argumentInputs: [
                    makeInput({ inputType: 'Choice', disabled: true, dynamicLoading: { alwaysLoadOnStart: true } }),
                ],
            }, {
                loadDynamicArguments: async values => {
                    assert.deepStrictEqual(values, []);
                    loadCount++;
                    return [
                        makeInput({ inputType: 'Choice', disabled: true, dynamicLoading: { alwaysLoadOnStart: true } }),
                    ];
                },
            });

            assert.deepStrictEqual(result?.args, []);
            assert.strictEqual(result?.containsSecret, false);
            assert.strictEqual(loadCount, 1);
            assert.strictEqual(warningStub.called, false);
        }
        finally {
            warningStub.restore();
        }
    });

    test('handles dynamic reload that removes a pending input', async () => {
        const warningStub = sinon.stub(vscode.window, 'showWarningMessage').resolves(undefined);

        let acceptCallback: (() => void) | undefined;
        const inputBox: any = {
            value: '',
            title: '',
            step: 0,
            totalSteps: 0,
            password: false,
            prompt: '',
            placeholder: '',
            ignoreFocusOut: false,
            validationMessage: undefined,
            onDidChangeValue: () => ({ dispose() { } }),
            onDidAccept: (callback: () => void) => {
                acceptCallback = callback;
                return { dispose() { } };
            },
            onDidHide: () => ({ dispose() { } }),
            show() {
                // Simulate the user typing a value and accepting after the prompt is shown.
                inputBox.value = 'first-answer';
                queueMicrotask(() => acceptCallback?.());
            },
            dispose: () => { },
        };
        const inputBoxStub = sinon.stub(vscode.window, 'createInputBox').callsFake(() => inputBox as vscode.InputBox);

        try {
            const result = await collectResourceCommandArguments('open', {
                description: null,
                argumentInputs: [
                    makeInput({ name: 'first', inputType: 'Text', dynamicLoading: { alwaysLoadOnStart: true } }),
                    makeInput({ name: 'second', inputType: 'Text' }),
                ],
            }, {
                loadDynamicArguments: async values => {
                    // After the first answer, the AppHost removes the second input entirely.
                    // Previously this would throw because the loop continued to read inputs[1].
                    if (values.length === 0) {
                        return [
                            makeInput({ name: 'first', inputType: 'Text', dynamicLoading: { alwaysLoadOnStart: true } }),
                            makeInput({ name: 'second', inputType: 'Text' }),
                        ];
                    }

                    return [
                        makeInput({ name: 'first', inputType: 'Text', dynamicLoading: { alwaysLoadOnStart: true } }),
                    ];
                },
            });

            assert.deepStrictEqual(result?.args, ['--', '--first=first-answer']);
            assert.strictEqual(result?.containsSecret, false);
            assert.strictEqual(warningStub.called, false);
        }
        finally {
            inputBoxStub.restore();
            warningStub.restore();
        }
    });

    test('shared dynamic argument loader invokes load-arguments with current values', async () => {
        const withProgressStub = sinon.stub(vscode.window, 'withProgress').callsFake((_options: any, task: any) => task(undefined, undefined));
        const warningStub = sinon.stub(vscode.window, 'showWarningMessage').resolves(undefined);
        const stdinEnd = sinon.spy();
        const terminalProvider = {
            getAspireCliExecutablePath: async () => 'aspire',
        } as AspireTerminalProvider;

        let capturedCommand: string | undefined;
        let capturedArgs: string[] | undefined;
        let capturedEnv: unknown;
        const spawnStub = sinon.stub(cliModule, 'spawnCliProcess').callsFake((_terminalProvider, command, args, options) => {
            capturedCommand = command;
            capturedArgs = args;
            capturedEnv = options?.env;
            queueMicrotask(() => {
                options?.stdoutCallback?.('[{"name":"item","inputType":"Choice","options":{"banana":"Banana"}}]');
                options?.exitCallback?.(0);
            });

            return { stdin: { end: stdinEnd } } as any;
        });

        try {
            const loader = createResourceCommandArgumentLoader({
                cliExecutionProvider: terminalProvider,
                resourceName: 'argument-commands',
                commandName: 'dependent-arguments',
                appHostPath: '/repo/AppHost.csproj',
            });

            const path = vscode.Uri.file('/workspace/fruit report.txt').fsPath;
            const loadedInputs = await loader([
                { input: makeInput({ name: 'category', inputType: 'Choice' }), value: 'fruit' },
                { input: makeInput({ name: 'attachments', inputType: 'File', allowMultipleFiles: true }), value: [path] },
            ]);

            assert.strictEqual(capturedCommand, 'aspire');
            assert.deepStrictEqual(capturedArgs, [
                'resource',
                'argument-commands',
                'dependent-arguments',
                '--load-arguments',
                '--non-interactive',
                '--apphost',
                '/repo/AppHost.csproj',
                '--nologo',
                '--',
                '--category=fruit',
                `--attachments=${path}`,
            ]);
            assert.deepStrictEqual(capturedEnv, [{ name: 'ASPIRE_NON_INTERACTIVE', value: 'true' }]);
            assert.strictEqual(stdinEnd.calledOnce, true);
            assert.strictEqual(warningStub.called, false);
            assert.strictEqual(withProgressStub.calledOnce, true);
            assert.strictEqual(loadedInputs?.[0]?.name, 'item');
            assert.strictEqual(loadedInputs?.[0]?.options?.banana, 'Banana');
        }
        finally {
            spawnStub.restore();
            warningStub.restore();
            withProgressStub.restore();
        }
    });

    test('shared dynamic argument loader resolves the CLI using the target derived from the appHost path', async () => {
        const withProgressStub = sinon.stub(vscode.window, 'withProgress').callsFake((_options: any, task: any) => task(undefined, undefined));
        const folder = { name: 'a', index: 0, uri: vscode.Uri.file('/repo') } as vscode.WorkspaceFolder;
        const getWorkspaceFolderStub = sinon.stub(vscode.workspace, 'getWorkspaceFolder').returns(folder);
        const getAspireCliExecutablePathStub = sinon.stub().resolves('/repo/bin/aspire');
        const terminalProvider = {
            getAspireCliExecutablePath: getAspireCliExecutablePathStub,
        } as unknown as AspireTerminalProvider;
        const spawnStub = sinon.stub(cliModule, 'spawnCliProcess').callsFake((_terminalProvider, _command, _args, options) => {
            queueMicrotask(() => {
                options?.stdoutCallback?.('[]');
                options?.exitCallback?.(0);
            });

            return { stdin: { end: () => { } } } as any;
        });

        try {
            const loader = createResourceCommandArgumentLoader({
                cliExecutionProvider: terminalProvider,
                resourceName: 'argument-commands',
                commandName: 'dependent-arguments',
                appHostPath: '/repo/AppHost.csproj',
            });

            await loader([]);

            assert.ok(getAspireCliExecutablePathStub.calledOnceWith(workspaceFolderCliPathTarget(folder)));
        }
        finally {
            spawnStub.restore();
            withProgressStub.restore();
            getWorkspaceFolderStub.restore();
        }
    });

    test('shared dynamic argument loader retries without nologo when an older CLI rejects it', async () => {
        const withProgressStub = sinon.stub(vscode.window, 'withProgress').callsFake((_options: any, task: any) => task(undefined, undefined));
        const warningStub = sinon.stub(vscode.window, 'showWarningMessage').resolves(undefined);
        const terminalProvider = {
            getAspireCliExecutablePath: async () => 'aspire',
        } as AspireTerminalProvider;
        const capturedArgs: string[][] = [];
        const spawnStub = sinon.stub(cliModule, 'spawnCliProcess').callsFake((_terminalProvider, _command, args = [], options) => {
            capturedArgs.push(args);
            queueMicrotask(() => {
                if (args.includes('--nologo')) {
                    options?.stderrCallback?.("Unrecognized command or argument '--nologo'.");
                    options?.exitCallback?.(1);
                } else {
                    options?.stdoutCallback?.('[{"name":"item","inputType":"Choice","options":{"banana":"Banana"}}]');
                    options?.exitCallback?.(0);
                }
            });

            return { stdin: { end() { } } } as any;
        });

        try {
            const loader = createResourceCommandArgumentLoader({
                cliExecutionProvider: terminalProvider,
                resourceName: 'argument-commands',
                commandName: 'dependent-arguments',
                appHostPath: '/repo/AppHost.csproj',
            });

            const loadedInputs = await loader([
                { input: makeInput({ name: 'category', inputType: 'Choice' }), value: '--nologo' },
            ]);

            assert.deepStrictEqual(capturedArgs[0], [
                'resource',
                'argument-commands',
                'dependent-arguments',
                '--load-arguments',
                '--non-interactive',
                '--apphost',
                '/repo/AppHost.csproj',
                '--nologo',
                '--',
                '--category=--nologo',
            ]);
            assert.deepStrictEqual(capturedArgs[1], [
                'resource',
                'argument-commands',
                'dependent-arguments',
                '--load-arguments',
                '--non-interactive',
                '--apphost',
                '/repo/AppHost.csproj',
                '--',
                '--category=--nologo',
            ]);
            assert.strictEqual(warningStub.called, false);
            assert.strictEqual(loadedInputs?.[0]?.name, 'item');
        }
        finally {
            spawnStub.restore();
            warningStub.restore();
            withProgressStub.restore();
        }
    });

    test('shared dynamic argument loader fails when stdout contains non-json output', async () => {
        const withProgressStub = sinon.stub(vscode.window, 'withProgress').callsFake((_options: any, task: any) => task(undefined, undefined));
        const warningStub = sinon.stub(vscode.window, 'showWarningMessage').resolves(undefined);
        const terminalProvider = {
            getAspireCliExecutablePath: async () => 'aspire',
        } as AspireTerminalProvider;
        const spawnStub = sinon.stub(cliModule, 'spawnCliProcess').callsFake((_terminalProvider, _command, _args, options) => {
            queueMicrotask(() => {
                options?.stdoutCallback?.('A new version of Aspire is available.\n');
                options?.stdoutCallback?.('[{"name":"item","inputType":"Choice","options":{"banana":"Banana"}}]');
                options?.exitCallback?.(0);
            });

            return { stdin: { end() { } } } as any;
        });

        try {
            const loader = createResourceCommandArgumentLoader({
                cliExecutionProvider: terminalProvider,
                resourceName: 'argument-commands',
                commandName: 'dependent-arguments',
                appHostPath: '/repo/AppHost.csproj',
            });

            const loadedInputs = await loader([]);

            assert.strictEqual(loadedInputs, undefined);
            assert.strictEqual(withProgressStub.calledOnce, true);
            assert.strictEqual(warningStub.calledOnce, true);
        }
        finally {
            spawnStub.restore();
            warningStub.restore();
            withProgressStub.restore();
        }
    });

    test('shared dynamic argument loader does not log raw failed command output', async () => {
        const withProgressStub = sinon.stub(vscode.window, 'withProgress').callsFake((_options: any, task: any) => task(undefined, undefined));
        const warningStub = sinon.stub(vscode.window, 'showWarningMessage').resolves(undefined);
        const logWarnStub = sinon.stub(extensionLogOutputChannel, 'warn');
        const terminalProvider = {
            getAspireCliExecutablePath: async () => 'aspire',
        } as AspireTerminalProvider;
        const spawnStub = sinon.stub(cliModule, 'spawnCliProcess').callsFake((_terminalProvider, _command, _args, options) => {
            queueMicrotask(() => {
                options?.stderrCallback?.('secret stderr detail');
                options?.exitCallback?.(1);
            });

            return { stdin: { end() { } } } as any;
        });

        try {
            const loader = createResourceCommandArgumentLoader({
                cliExecutionProvider: terminalProvider,
                resourceName: 'argument-commands',
                commandName: 'dependent-arguments',
                appHostPath: '/repo/AppHost.csproj',
            });

            const loadedInputs = await loader([]);

            assert.strictEqual(loadedInputs, undefined);
            const logMessages = logWarnStub.getCalls().map(call => String(call.args[0])).join('\n');
            assert.match(logMessages, /aspire resource --load-arguments exited with code 1/);
            assert.doesNotMatch(logMessages, /secret stderr detail/);
        }
        finally {
            spawnStub.restore();
            logWarnStub.restore();
            warningStub.restore();
            withProgressStub.restore();
        }
    });

    test('shared dynamic argument loader fails when no AppHost path is provided', async () => {
        const withProgressStub = sinon.stub(vscode.window, 'withProgress').callsFake((_options: any, task: any) => task(undefined, undefined));
        const warningStub = sinon.stub(vscode.window, 'showWarningMessage').resolves(undefined);
        const spawnStub = sinon.stub(cliModule, 'spawnCliProcess');
        const terminalProvider = {
            getAspireCliExecutablePath: async () => 'aspire',
        } as AspireTerminalProvider;

        try {
            const loader = createResourceCommandArgumentLoader({
                cliExecutionProvider: terminalProvider,
                resourceName: 'argument-commands',
                commandName: 'dependent-arguments',
                appHostPath: undefined,
            });

            const loadedInputs = await loader([]);

            assert.strictEqual(loadedInputs, undefined);
            assert.strictEqual(spawnStub.called, false);
            assert.strictEqual(withProgressStub.called, false);
            assert.strictEqual(warningStub.calledOnce, true);
        }
        finally {
            spawnStub.restore();
            warningStub.restore();
            withProgressStub.restore();
        }
    });

    test('stores secret warning suppression when requested', async () => {
        const memento = new TestMemento();
        const suppressWarningItem: vscode.QuickPickItem & { suppressFutureWarnings: boolean } = { label: "Don't show again", suppressFutureWarnings: true };
        const quickPickStub = sinon.stub(vscode.window, 'showQuickPick').resolves(suppressWarningItem as never);
        const warningStub = sinon.stub(vscode.window, 'showWarningMessage');

        try {
            assert.strictEqual(await confirmSecretArgumentWarning(memento), true);
            assert.strictEqual(memento.get(resourceCommandSecretWarningSuppressedKey), true);
            assert.strictEqual(warningStub.called, false);
        }
        finally {
            quickPickStub.restore();
            warningStub.restore();
        }
    });

    test('skips secret warning when suppression is stored', async () => {
        const memento = new TestMemento();
        await memento.update(resourceCommandSecretWarningSuppressedKey, true);
        const quickPickStub = sinon.stub(vscode.window, 'showQuickPick');

        try {
            assert.strictEqual(await confirmSecretArgumentWarning(memento), true);
            assert.strictEqual(quickPickStub.called, false);
        }
        finally {
            quickPickStub.restore();
        }
    });
});
