/// <reference types="mocha" />

import * as assert from 'assert';
import * as path from 'path';
import * as sinon from 'sinon';
import * as vscode from 'vscode';
import { createWithAspireCommand, createWithAspireDiscoveryWaitMs } from '../commands/createWithAspire';
import { AspireEditorCommandProvider } from '../editor/AspireEditorCommandProvider';
import { AppHostLaunchService } from '../services/AppHostLaunchService';
import { AppHostDiscoveryService, type CandidateAppHostDisplayInfo } from '../utils/appHostDiscovery';
import { AspireTerminalProvider } from '../utils/AspireTerminalProvider';
import { windowCliPathTarget, workspaceFolderCliPathTarget } from '../utils/cliPathVariables';
import { createWorkspaceFolder } from './testHelpers';

interface WorkspaceFolderItem extends vscode.QuickPickItem {
    folder: vscode.WorkspaceFolder;
}

function createAppHostCandidate(folder: vscode.WorkspaceFolder): CandidateAppHostDisplayInfo {
    return {
        path: vscode.Uri.joinPath(folder.uri, 'AppHost.csproj').fsPath,
        language: 'csharp',
        status: 'buildable',
    };
}

suite('createWithAspireCommand', () => {
    let sandbox: sinon.SinonSandbox;
    let showQuickPickStub: sinon.SinonStub;
    let showWorkspaceFolderPickStub: sinon.SinonStub;
    let showErrorMessageStub: sinon.SinonStub;
    let executeCommandStub: sinon.SinonStub;
    let workspaceFoldersStub: sinon.SinonStub;
    let activeTextEditorStub: sinon.SinonStub;
    let discoverStub: sinon.SinonStub;
    let discovery: AppHostDiscoveryService;
    let terminalProvider: sinon.SinonStubbedInstance<AspireTerminalProvider>;

    setup(() => {
        sandbox = sinon.createSandbox();
        showQuickPickStub = sandbox.stub(vscode.window, 'showQuickPick').callsFake(
            async items => (await items).find(item => 'command' in item && item.command === 'aspire-vscode.init'));
        showWorkspaceFolderPickStub = sandbox.stub(vscode.window, 'showWorkspaceFolderPick');
        showErrorMessageStub = sandbox.stub(vscode.window, 'showErrorMessage').resolves(undefined);
        executeCommandStub = sandbox.stub(vscode.commands, 'executeCommand').resolves(undefined);
        workspaceFoldersStub = sandbox.stub(vscode.workspace, 'workspaceFolders').value(undefined);
        activeTextEditorStub = sandbox.stub(vscode.window, 'activeTextEditor').value(undefined);
        sandbox.stub(vscode.workspace, 'getWorkspaceFolder').callsFake(uri =>
            vscode.workspace.workspaceFolders?.find(folder =>
                uri.toString() === folder.uri.toString() || uri.toString().startsWith(`${folder.uri.toString()}/`)));
        sandbox.stub(vscode.workspace, 'findFiles').resolves([]);
        terminalProvider = sandbox.createStubInstance(AspireTerminalProvider);
        discovery = new AppHostDiscoveryService(terminalProvider);
        discoverStub = sandbox.stub(discovery, 'discover').resolves([]);
    });

    teardown(() => {
        discovery.dispose();
        sandbox.restore();
    });

    for (const folders of [undefined, []]) {
        test(`offers both actions when workspace folders are ${folders === undefined ? 'undefined' : 'empty'}`, async () => {
            workspaceFoldersStub.value(folders);

            await createWithAspireCommand(discovery);

            const items = showQuickPickStub.firstCall.args[0] as { command: string }[];
            assert.deepStrictEqual(items.map(item => item.command), ['aspire-vscode.new', 'aspire-vscode.init']);
            assert.strictEqual(discoverStub.called, false);
            assert.ok(executeCommandStub.calledOnceWithExactly('aspire-vscode.init', windowCliPathTarget, 'tree'));
        });
    }

    test('offers both actions and targets the folder without an AppHost', async () => {
        const folder = createWorkspaceFolder('without-apphost', path.resolve('repo', 'without-apphost'));
        workspaceFoldersStub.value([folder]);

        await createWithAspireCommand(discovery);

        const items = showQuickPickStub.firstCall.args[0] as { command: string }[];
        assert.deepStrictEqual(items.map(item => item.command), ['aspire-vscode.new', 'aspire-vscode.init']);
        assert.ok(discoverStub.calledOnce);
        assert.strictEqual(discoverStub.firstCall.args[0], folder);
        assert.ok(executeCommandStub.calledOnceWithExactly('aspire-vscode.init', workspaceFolderCliPathTarget(folder), 'tree'));
    });

    test('hides add-Aspire when the workspace folder has an AppHost', async () => {
        const folder = createWorkspaceFolder('with-apphost', path.resolve('repo', 'with-apphost'));
        workspaceFoldersStub.value([folder]);
        discoverStub.resolves([createAppHostCandidate(folder)]);
        showQuickPickStub.callsFake(async (items: { command: string }[]) => items.find(item => item.command === 'aspire-vscode.new'));

        await createWithAspireCommand(discovery);

        const items = showQuickPickStub.firstCall.args[0] as { command: string }[];
        assert.deepStrictEqual(items.map(item => item.command), ['aspire-vscode.new']);
        assert.ok(discoverStub.calledOnce);
        assert.strictEqual(discoverStub.firstCall.args[0], folder);
        assert.ok(executeCommandStub.calledOnceWithExactly('aspire-vscode.new', 'tree'));
    });

    for (const scenario of [
        {
            name: 'multiple AppHosts without a default',
            candidates: [
                { fileName: 'First.AppHost.csproj', language: 'csharp', status: 'buildable' },
                { fileName: 'Second.AppHost.csproj', language: 'csharp', status: 'buildable' },
            ],
        },
        {
            name: 'a possibly-unbuildable AppHost',
            candidates: [
                { fileName: 'apphost.ts', language: 'typescript/nodejs', status: 'possibly-unbuildable' },
            ],
        },
    ]) {
        test(`hides add-Aspire for ${scenario.name}`, async () => {
            const folder = createWorkspaceFolder('with-apphosts', path.resolve('repo', 'with-apphosts'));
            workspaceFoldersStub.value([folder]);
            discoverStub.resolves(scenario.candidates.map(candidate => ({
                path: vscode.Uri.joinPath(folder.uri, candidate.fileName).fsPath,
                language: candidate.language,
                status: candidate.status,
            })));
            const launchService = new AppHostLaunchService({
                getCapabilityStatus: async () => 'supported',
            });
            const provider = new AspireEditorCommandProvider(discovery, launchService);
            showQuickPickStub.callsFake(async (items: { command: string }[]) => items.find(item => item.command === 'aspire-vscode.new'));

            try {
                assert.strictEqual(await provider.getAppHostPath(folder.uri), null);
                await createWithAspireCommand(discovery);

                const items = showQuickPickStub.firstCall.args[0] as { command: string }[];
                assert.deepStrictEqual(items.map(item => item.command), ['aspire-vscode.new']);
                assert.ok(executeCommandStub.calledOnceWithExactly('aspire-vscode.new', 'tree'));
            }
            finally {
                provider.dispose();
                launchService.dispose();
            }
        });
    }

    test('hides add-Aspire when every folder in a multi-root workspace has an AppHost', async () => {
        const folderA = createWorkspaceFolder('a', path.resolve('repo', 'a'));
        const folderB = createWorkspaceFolder('b', path.resolve('repo', 'b'), 1);
        workspaceFoldersStub.value([folderA, folderB]);
        discoverStub.withArgs(folderA).resolves([createAppHostCandidate(folderA)]);
        discoverStub.withArgs(folderB).resolves([createAppHostCandidate(folderB)]);
        showQuickPickStub.callsFake(async (items: { command: string }[]) => items.find(item => item.command === 'aspire-vscode.new'));

        await createWithAspireCommand(discovery);

        const items = showQuickPickStub.firstCall.args[0] as { command: string }[];
        assert.deepStrictEqual(items.map(item => item.command), ['aspire-vscode.new']);
        assert.strictEqual(discoverStub.callCount, 2);
        assert.ok(executeCommandStub.calledOnceWithExactly('aspire-vscode.new', 'tree'));
    });

    test('targets the only eligible folder in a mixed workspace', async () => {
        const folderA = createWorkspaceFolder('a', path.resolve('repo', 'a'));
        const folderB = createWorkspaceFolder('b', path.resolve('repo', 'b'), 1);
        workspaceFoldersStub.value([folderA, folderB]);
        discoverStub.withArgs(folderA).resolves([createAppHostCandidate(folderA)]);

        await createWithAspireCommand(discovery);

        const items = showQuickPickStub.firstCall.args[0] as { command: string }[];
        assert.deepStrictEqual(items.map(item => item.command), ['aspire-vscode.new', 'aspire-vscode.init']);
        assert.strictEqual(showQuickPickStub.calledOnce, true);
        assert.ok(executeCommandStub.calledOnceWithExactly('aspire-vscode.init', workspaceFolderCliPathTarget(folderB), 'tree'));
    });

    test('targets the eligible folder when the active editor belongs to an initialized folder', async () => {
        const folderA = createWorkspaceFolder('a', path.resolve('repo', 'a'));
        const folderB = createWorkspaceFolder('b', path.resolve('repo', 'b'), 1);
        workspaceFoldersStub.value([folderA, folderB]);
        activeTextEditorStub.value({ document: { uri: vscode.Uri.joinPath(folderA.uri, 'Program.cs') } });
        discoverStub.withArgs(folderA).resolves([createAppHostCandidate(folderA)]);

        await createWithAspireCommand(discovery);

        assert.strictEqual(showQuickPickStub.calledOnce, true);
        assert.ok(executeCommandStub.calledOnceWithExactly('aspire-vscode.init', workspaceFolderCliPathTarget(folderB), 'tree'));
    });

    test('preserves the active editor target when its folder is eligible', async () => {
        const folderA = createWorkspaceFolder('a', path.resolve('repo', 'a'));
        const folderB = createWorkspaceFolder('b', path.resolve('repo', 'b'), 1);
        const folderC = createWorkspaceFolder('c', path.resolve('repo', 'c'), 2);
        workspaceFoldersStub.value([folderA, folderB, folderC]);
        activeTextEditorStub.value({ document: { uri: vscode.Uri.joinPath(folderC.uri, 'Program.cs') } });
        discoverStub.withArgs(folderA).resolves([createAppHostCandidate(folderA)]);

        await createWithAspireCommand(discovery);

        assert.strictEqual(showQuickPickStub.calledOnce, true);
        assert.ok(executeCommandStub.calledOnceWithExactly('aspire-vscode.init', workspaceFolderCliPathTarget(folderC), 'tree'));
    });

    test('offers only eligible folders in workspace order when the active folder is initialized', async () => {
        const folderA = createWorkspaceFolder('a', path.resolve('repo', 'a'));
        const folderB = createWorkspaceFolder('b', path.resolve('repo', 'b'), 1);
        const folderC = createWorkspaceFolder('c', path.resolve('repo', 'c'), 2);
        workspaceFoldersStub.value([folderA, folderB, folderC]);
        activeTextEditorStub.value({ document: { uri: vscode.Uri.joinPath(folderA.uri, 'Program.cs') } });
        discoverStub.withArgs(folderA).resolves([createAppHostCandidate(folderA)]);
        showQuickPickStub.onSecondCall().callsFake(async (items: WorkspaceFolderItem[]) => items[1]);

        await createWithAspireCommand(discovery);

        assert.deepStrictEqual(showQuickPickStub.secondCall.args[0], [folderB, folderC].map(folder => ({
            label: folder.name,
            description: folder.uri.fsPath,
            folder,
        })));
        assert.strictEqual(showWorkspaceFolderPickStub.called, false);
        assert.ok(executeCommandStub.calledOnceWithExactly('aspire-vscode.init', workspaceFolderCliPathTarget(folderC), 'tree'));
    });

    test('distinguishes eligible folders with duplicate names', async () => {
        const folderA = createWorkspaceFolder('app', path.resolve('repo', 'a'));
        const folderB = createWorkspaceFolder('app', path.resolve('repo', 'b'), 1);
        workspaceFoldersStub.value([folderA, folderB]);
        showQuickPickStub.onSecondCall().callsFake(async (items: WorkspaceFolderItem[]) => items[1]);

        await createWithAspireCommand(discovery);

        assert.deepStrictEqual(showQuickPickStub.secondCall.args[0], [folderA, folderB].map(folder => ({
            label: folder.name,
            description: folder.uri.fsPath,
            folder,
        })));
        assert.ok(executeCommandStub.calledOnceWithExactly('aspire-vscode.init', workspaceFolderCliPathTarget(folderB), 'tree'));
    });

    test('throws cancellation before invoking init when the eligible-folder picker is dismissed', async () => {
        workspaceFoldersStub.value([
            createWorkspaceFolder('a', path.resolve('repo', 'a')),
            createWorkspaceFolder('b', path.resolve('repo', 'b'), 1),
        ]);
        showQuickPickStub.onSecondCall().resolves(undefined);

        await assert.rejects(() => createWithAspireCommand(discovery), error => error instanceof vscode.CancellationError);

        assert.strictEqual(showQuickPickStub.callCount, 2);
        assert.strictEqual(executeCommandStub.called, false);
    });

    test('offers init for a folder whose discovery failed, since failure is not proof of an AppHost', async () => {
        const folder = createWorkspaceFolder('a', path.resolve('repo', 'a'));
        workspaceFoldersStub.value([folder]);
        discoverStub.rejects(new Error('aspire ls is not supported by this CLI'));

        await createWithAspireCommand(discovery);

        const items = showQuickPickStub.firstCall.args[0] as { command: string }[];
        assert.deepStrictEqual(items.map(item => item.command), ['aspire-vscode.new', 'aspire-vscode.init']);
        assert.strictEqual(showErrorMessageStub.called, false);
        assert.ok(executeCommandStub.calledOnceWithExactly('aspire-vscode.init', workspaceFolderCliPathTarget(folder), 'tree'));
    });

    test('keeps a folder with a failed discovery eligible next to an empty one', async () => {
        const folderA = createWorkspaceFolder('a', path.resolve('repo', 'a'));
        const folderB = createWorkspaceFolder('b', path.resolve('repo', 'b'), 1);
        workspaceFoldersStub.value([folderA, folderB]);
        discoverStub.withArgs(folderA).rejects(new Error('discovery failed'));
        showQuickPickStub.onSecondCall().callsFake(async (items: WorkspaceFolderItem[]) => items.find(item => item.folder === folderB));

        await createWithAspireCommand(discovery);

        const folderItems = showQuickPickStub.secondCall.args[0] as WorkspaceFolderItem[];
        assert.deepStrictEqual(folderItems.map(item => item.folder), [folderA, folderB]);
        assert.ok(executeCommandStub.calledOnceWithExactly('aspire-vscode.init', workspaceFolderCliPathTarget(folderB), 'tree'));
    });

    test('shows the picker with init once discovery has run for the wait limit', async () => {
        const clock = sandbox.useFakeTimers();
        const folder = createWorkspaceFolder('slow', path.resolve('repo', 'slow'));
        workspaceFoldersStub.value([folder]);
        discoverStub.returns(new Promise(() => { }));

        const command = createWithAspireCommand(discovery);
        await clock.tickAsync(createWithAspireDiscoveryWaitMs);
        await command;

        const items = showQuickPickStub.firstCall.args[0] as { command: string }[];
        assert.deepStrictEqual(items.map(item => item.command), ['aspire-vscode.new', 'aspire-vscode.init']);
        assert.ok(executeCommandStub.calledOnceWithExactly('aspire-vscode.init', workspaceFolderCliPathTarget(folder), 'tree'));
    });

    test('propagates discovery cancellation without offering setup actions', async () => {
        workspaceFoldersStub.value([createWorkspaceFolder('a', path.resolve('repo', 'a'))]);
        discoverStub.rejects(new vscode.CancellationError());

        await assert.rejects(() => createWithAspireCommand(discovery), error => error instanceof vscode.CancellationError);

        assert.strictEqual(showQuickPickStub.called, false);
        assert.strictEqual(showErrorMessageStub.called, false);
        assert.strictEqual(executeCommandStub.called, false);
    });

    test('hides init for a streamed candidate even when discovery outlasts the wait limit', async () => {
        const clock = sandbox.useFakeTimers();
        const folder = createWorkspaceFolder('streaming', path.resolve('repo', 'streaming'));
        workspaceFoldersStub.value([folder]);
        discoverStub.callsFake((_folder, _force, _token, onCandidate) => {
            onCandidate(createAppHostCandidate(folder));
            return new Promise(() => { });
        });
        showQuickPickStub.callsFake(async (items: { command: string }[]) => items[0]);

        const command = createWithAspireCommand(discovery);
        await clock.tickAsync(createWithAspireDiscoveryWaitMs);
        await command;

        assert.deepStrictEqual(showQuickPickStub.firstCall.args[0].map((item: { command: string }) => item.command), ['aspire-vscode.new']);
        assert.ok(executeCommandStub.calledOnceWithExactly('aspire-vscode.new', 'tree'));
        assert.strictEqual(discoverStub.firstCall.args[2].isCancellationRequested, true);
    });

    test('does not initialize a folder that reports a candidate while the action picker is open', async () => {
        const clock = sandbox.useFakeTimers();
        const folder = createWorkspaceFolder('streaming', path.resolve('repo', 'streaming'));
        workspaceFoldersStub.value([folder]);
        discoverStub.returns(new Promise(() => { }));
        showQuickPickStub.callsFake(async (items: { command: string }[]) => {
            discoverStub.firstCall.args[3](createAppHostCandidate(folder));
            return items.find(item => item.command === 'aspire-vscode.init');
        });

        const command = assert.rejects(() => createWithAspireCommand(discovery), error => error instanceof vscode.CancellationError);
        await clock.tickAsync(createWithAspireDiscoveryWaitMs);
        await command;

        assert.strictEqual(executeCommandStub.called, false);
    });

    test('bounds unfinished discoveries and stops scheduling when the picker wait expires', async () => {
        const clock = sandbox.useFakeTimers();
        const folders = Array.from({ length: 10 }, (_, index) =>
            createWorkspaceFolder(`folder-${index}`, path.resolve('repo', `folder-${index}`), index));
        workspaceFoldersStub.value(folders);
        let completeFirst!: (candidates: CandidateAppHostDisplayInfo[]) => void;
        discoverStub.returns(new Promise(() => { }));
        discoverStub.onFirstCall().returns(new Promise<CandidateAppHostDisplayInfo[]>(resolve => { completeFirst = resolve; }));
        showQuickPickStub.callsFake(async (items: { command: string }[]) => items[0]);

        const command = createWithAspireCommand(discovery);
        assert.strictEqual(discoverStub.callCount, 4);
        await clock.tickAsync(createWithAspireDiscoveryWaitMs);
        await command;
        completeFirst([]);
        await clock.tickAsync(0);

        assert.strictEqual(discoverStub.callCount, 4);
        assert.ok(executeCommandStub.calledOnceWithExactly('aspire-vscode.new', 'tree'));
    });

    test('advances discovery workers when scans complete before the wait limit', async () => {
        const folders = Array.from({ length: 6 }, (_, index) =>
            createWorkspaceFolder(`folder-${index}`, path.resolve('repo', `folder-${index}`), index));
        workspaceFoldersStub.value(folders);
        discoverStub.callsFake(async folder => [createAppHostCandidate(folder)]);
        showQuickPickStub.callsFake(async (items: { command: string }[]) => items[0]);

        await createWithAspireCommand(discovery);

        assert.strictEqual(discoverStub.callCount, folders.length);
        assert.deepStrictEqual(showQuickPickStub.firstCall.args[0].map((item: { command: string }) => item.command), ['aspire-vscode.new']);
    });

    test('removes folders dropped during discovery from the eligible targets', async () => {
        const folderA = createWorkspaceFolder('a', path.resolve('repo', 'a'));
        const folderB = createWorkspaceFolder('b', path.resolve('repo', 'b'), 1);
        workspaceFoldersStub.value([folderA, folderB]);
        discoverStub.callsFake(async () => {
            workspaceFoldersStub.value([folderB]);
            return [];
        });

        await createWithAspireCommand(discovery);

        assert.ok(executeCommandStub.calledOnceWithExactly('aspire-vscode.init', workspaceFolderCliPathTarget(folderB), 'tree'));
    });

    test('shows only new when all initial workspace folders are removed during discovery', async () => {
        workspaceFoldersStub.value([createWorkspaceFolder('a', path.resolve('repo', 'a'))]);
        discoverStub.callsFake(async () => {
            workspaceFoldersStub.value([]);
            return [];
        });
        showQuickPickStub.callsFake(async (items: { command: string }[]) => items[0]);

        await createWithAspireCommand(discovery);

        assert.deepStrictEqual(showQuickPickStub.firstCall.args[0].map((item: { command: string }) => item.command), ['aspire-vscode.new']);
        assert.ok(executeCommandStub.calledOnceWithExactly('aspire-vscode.new', 'tree'));
    });

    test('cancels init when its only folder is removed while the action picker is open', async () => {
        workspaceFoldersStub.value([createWorkspaceFolder('a', path.resolve('repo', 'a'))]);
        showQuickPickStub.callsFake(async (items: { command: string }[]) => {
            workspaceFoldersStub.value([]);
            return items.find(item => item.command === 'aspire-vscode.init');
        });

        await assert.rejects(() => createWithAspireCommand(discovery), error => error instanceof vscode.CancellationError);

        assert.strictEqual(executeCommandStub.called, false);
    });

    test('cancels init when the chosen folder is removed while the folder picker is open', async () => {
        const folderA = createWorkspaceFolder('a', path.resolve('repo', 'a'));
        const folderB = createWorkspaceFolder('b', path.resolve('repo', 'b'), 1);
        workspaceFoldersStub.value([folderA, folderB]);
        showQuickPickStub.onSecondCall().callsFake(async (items: WorkspaceFolderItem[]) => {
            workspaceFoldersStub.value([folderA]);
            return items[1];
        });

        await assert.rejects(() => createWithAspireCommand(discovery), error => error instanceof vscode.CancellationError);

        assert.strictEqual(executeCommandStub.called, false);
    });

    test('returns the handled cancellation from delegated new', async () => {
        const handledCancellation = { success: false as const, canceled: true };
        showQuickPickStub.callsFake(async (items: { command: string }[]) => items.find(item => item.command === 'aspire-vscode.new'));
        executeCommandStub.resolves(handledCancellation);

        const result = await createWithAspireCommand(discovery);

        assert.strictEqual(result, handledCancellation);
        assert.ok(executeCommandStub.calledOnceWithExactly('aspire-vscode.new', 'tree'));
    });

    test('returns the handled error from delegated init', async () => {
        const handledError = { success: false as const, errorKind: 'Error' };
        executeCommandStub.resolves(handledError);

        const result = await createWithAspireCommand(discovery);

        assert.strictEqual(result, handledError);
        assert.ok(executeCommandStub.calledOnceWithExactly('aspire-vscode.init', windowCliPathTarget, 'tree'));
    });

    test('throws cancellation when the action picker is dismissed', async () => {
        showQuickPickStub.resolves(undefined);

        await assert.rejects(() => createWithAspireCommand(discovery), error => error instanceof vscode.CancellationError);

        assert.strictEqual(executeCommandStub.called, false);
    });
});
