import * as assert from 'assert';
import * as fs from 'fs/promises';
import * as path from 'path';
import * as vscode from 'vscode';
import * as sinon from 'sinon';
import { parse as parseJsonc } from 'jsonc-parser';

import { configureLaunchJsonCommand } from '../commands/configureLaunchJson';
import type { AppHostDiscoveryService, CandidateAppHostDisplayInfo } from '../utils/appHostDiscovery';

suite('configureLaunchJsonCommand', () => {
    test('prompts for dashboard launch behavior and writes it to launch.json', async () => {
        const sandbox = sinon.createSandbox();
        const tempRoot = await createTestWorkspace();

        try {
            const workspaceFolder = {
                uri: vscode.Uri.file(tempRoot),
                name: 'workspace',
                index: 0,
            } as vscode.WorkspaceFolder;

            sandbox.stub(vscode.workspace, 'workspaceFolders').value([workspaceFolder]);
            const showQuickPickStub = sandbox.stub(vscode.window, 'showQuickPick').callsFake(async items => {
                const quickPickItems = items as readonly (vscode.QuickPickItem & { value: string })[];

                return quickPickItems.find(item => item.value === 'notification');
            });
            sandbox.stub(vscode.workspace, 'openTextDocument').resolves({} as vscode.TextDocument);
            sandbox.stub(vscode.window, 'showTextDocument').resolves({} as vscode.TextEditor);

            await configureLaunchJsonCommand(createDiscovery());

            const launchJsonPath = path.join(tempRoot, '.vscode', 'launch.json');
            const launchJson = JSON.parse(await fs.readFile(launchJsonPath, 'utf8'));
            assert.strictEqual(showQuickPickStub.callCount, 1);
            assert.strictEqual(launchJson.configurations[0].dashboardBrowser, 'notification');
            assert.strictEqual(launchJson.configurations[0].program, '${workspaceFolder}');
        }
        finally {
            sandbox.restore();
            await fs.rm(tempRoot, { recursive: true, force: true });
        }
    });

    test('does not write launch.json when dashboard launch behavior selection is canceled', async () => {
        const sandbox = sinon.createSandbox();
        const tempRoot = await createTestWorkspace();

        try {
            const workspaceFolder = {
                uri: vscode.Uri.file(tempRoot),
                name: 'workspace',
                index: 0,
            } as vscode.WorkspaceFolder;

            sandbox.stub(vscode.workspace, 'workspaceFolders').value([workspaceFolder]);
            sandbox.stub(vscode.window, 'showQuickPick').resolves(undefined);

            await assert.rejects(
                () => configureLaunchJsonCommand(createDiscovery()),
                error => error instanceof vscode.CancellationError
            );

            const launchJsonPath = path.join(tempRoot, '.vscode', 'launch.json');
            await assert.rejects(() => fs.stat(launchJsonPath), (error: NodeJS.ErrnoException) => error.code === 'ENOENT');
        }
        finally {
            sandbox.restore();
            await fs.rm(tempRoot, { recursive: true, force: true });
        }
    });

    test('does not prompt for dashboard launch behavior when Aspire launch configuration already exists', async () => {
        const sandbox = sinon.createSandbox();
        const tempRoot = await createTestWorkspace();

        try {
            const vscodeDir = path.join(tempRoot, '.vscode');
            const launchJsonPath = path.join(vscodeDir, 'launch.json');
            await fs.mkdir(vscodeDir);
            const originalLaunchJson = `{
  // Existing launch.json files often contain comments because VS Code treats them as JSONC.
  "version": "0.2.0",
  "configurations": [
    {
      "type": "aspire",
      "request": "launch",
      "name": "Custom Aspire AppHost",
      "program": "\${workspaceFolder}"
    }
  ]
}
`;
            await fs.writeFile(launchJsonPath, originalLaunchJson);

            const workspaceFolder = {
                uri: vscode.Uri.file(tempRoot),
                name: 'workspace',
                index: 0,
            } as vscode.WorkspaceFolder;

            sandbox.stub(vscode.workspace, 'workspaceFolders').value([workspaceFolder]);
            const showQuickPickStub = sandbox.stub(vscode.window, 'showQuickPick').resolves(undefined);
            const showInformationMessageStub = sandbox.stub(vscode.window, 'showInformationMessage').resolves(undefined);
            sandbox.stub(vscode.workspace, 'openTextDocument').resolves({} as vscode.TextDocument);
            sandbox.stub(vscode.window, 'showTextDocument').resolves({} as vscode.TextEditor);

            await configureLaunchJsonCommand(createDiscovery());

            assert.strictEqual(showQuickPickStub.callCount, 0);
            assert.strictEqual(showInformationMessageStub.callCount, 1);
            assert.strictEqual(await fs.readFile(launchJsonPath, 'utf8'), originalLaunchJson);
        }
        finally {
            sandbox.restore();
            await fs.rm(tempRoot, { recursive: true, force: true });
        }
    });

    test('updates the chosen AppHost in an existing configuration without losing JSONC or other settings', async () => {
        const sandbox = sinon.createSandbox();
        const tempRoot = await createTestWorkspace();

        try {
            const vscodeDir = path.join(tempRoot, '.vscode');
            await fs.mkdir(vscodeDir);
            const launchJsonPath = path.join(vscodeDir, 'launch.json');
            const original = `{
  // Keep the user's comment and custom dashboard setting.
  "configurations": [{
    "type": "aspire",
    "request": "launch",
    "name": "Custom Aspire",
    "program": "\${workspaceFolder}/A.csproj",
    "dashboardBrowser": "none"
  }]
}
`;
            await fs.writeFile(launchJsonPath, original);
            stubWorkspace(sandbox, [createFolder(tempRoot, 0)]);
            const quickPick = stubQuickPick(sandbox);
            sandbox.stub(vscode.window, 'showInformationMessage').resolves(undefined);

            await configureLaunchJsonCommand(createDiscovery({ [tempRoot]: [buildable(path.join(tempRoot, 'B.csproj'))] }));

            const updated = await fs.readFile(launchJsonPath, 'utf8');
            const parsed = parseJsonc(updated);
            assert.strictEqual(quickPick.callCount, 0);
            assert.ok(updated.includes("// Keep the user's comment and custom dashboard setting."));
            assert.deepStrictEqual(parsed.configurations, [{
                type: 'aspire',
                request: 'launch',
                name: 'Custom Aspire',
                program: '${workspaceFolder}/B.csproj',
                dashboardBrowser: 'none',
            }]);
        }
        finally {
            sandbox.restore();
            await fs.rm(tempRoot, { recursive: true, force: true });
        }
    });

    test('does not overwrite an invalid existing launch.json', async () => {
        const sandbox = sinon.createSandbox();
        const tempRoot = await createTestWorkspace();

        try {
            const vscodeDir = path.join(tempRoot, '.vscode');
            await fs.mkdir(vscodeDir);
            const launchJsonPath = path.join(vscodeDir, 'launch.json');
            const original = '{ "configurations": [';
            await fs.writeFile(launchJsonPath, original);
            stubWorkspace(sandbox, [createFolder(tempRoot, 0)]);
            const showError = sandbox.stub(vscode.window, 'showErrorMessage').resolves(undefined);

            await configureLaunchJsonCommand(createDiscovery());

            assert.strictEqual(showError.callCount, 1);
            assert.strictEqual(await fs.readFile(launchJsonPath, 'utf8'), original);
        }
        finally {
            sandbox.restore();
            await fs.rm(tempRoot, { recursive: true, force: true });
        }
    });

    test('updates only the chosen existing Aspire configuration', async () => {
        const sandbox = sinon.createSandbox();
        const tempRoot = await createTestWorkspace();

        try {
            const vscodeDir = path.join(tempRoot, '.vscode');
            await fs.mkdir(vscodeDir);
            await fs.writeFile(path.join(vscodeDir, 'launch.json'), JSON.stringify({
                configurations: [
                    { type: 'aspire', name: 'First', program: '${workspaceFolder}/A.csproj' },
                    { type: 'aspire', name: 'Second', program: '${workspaceFolder}/B.csproj' },
                ],
            }));
            stubWorkspace(sandbox, [createFolder(tempRoot, 0)]);
            const quickPick = stubQuickPick(sandbox, items => items.find(item => item.label === 'Second'));
            sandbox.stub(vscode.window, 'showInformationMessage').resolves(undefined);

            await configureLaunchJsonCommand(createDiscovery({ [tempRoot]: [buildable(path.join(tempRoot, 'C.csproj'))] }));

            assert.strictEqual(quickPick.callCount, 1);
            assert.deepStrictEqual((await readLaunchJson(tempRoot)).configurations, [
                { type: 'aspire', name: 'First', program: '${workspaceFolder}/A.csproj' },
                { type: 'aspire', name: 'Second', program: '${workspaceFolder}/C.csproj' },
            ]);
        }
        finally {
            sandbox.restore();
            await fs.rm(tempRoot, { recursive: true, force: true });
        }
    });

    test('writes launch.json into the workspace folder containing the only AppHost', async () => {
        const sandbox = sinon.createSandbox();
        const firstRoot = await createTestWorkspace();
        const secondRoot = await createTestWorkspace();

        try {
            const [first, second] = [firstRoot, secondRoot].map(createFolder);
            const appHostPath = path.join(secondRoot, 'AppHost', 'AppHost.csproj');
            stubWorkspace(sandbox, [first, second]);
            const showQuickPickStub = stubQuickPick(sandbox);

            await configureLaunchJsonCommand(createDiscovery({ [secondRoot]: [buildable(appHostPath)] }));

            assert.strictEqual(showQuickPickStub.callCount, 1);
            await assertMissing(path.join(firstRoot, '.vscode'));
            const launchJson = await readLaunchJson(secondRoot);
            assert.strictEqual(launchJson.configurations[0].program, '${workspaceFolder}/AppHost/AppHost.csproj');
        }
        finally {
            sandbox.restore();
            await fs.rm(firstRoot, { recursive: true, force: true });
            await fs.rm(secondRoot, { recursive: true, force: true });
        }
    });

    test('prompts for the AppHost when several are found and records the selection', async () => {
        const sandbox = sinon.createSandbox();
        const firstRoot = await createTestWorkspace();
        const secondRoot = await createTestWorkspace();

        try {
            const [first, second] = [firstRoot, secondRoot].map(createFolder);
            const firstAppHost = path.join(firstRoot, 'apphost.ts');
            const secondAppHost = path.join(secondRoot, 'Store', 'Store.AppHost.csproj');
            stubWorkspace(sandbox, [first, second]);
            const offered: string[] = [];
            stubQuickPick(sandbox, items => {
                offered.push(...items.map(item => item.detail ?? ''));
                return items.find(item => item.detail === secondAppHost);
            });

            await configureLaunchJsonCommand(createDiscovery({ [firstRoot]: [buildable(firstAppHost)], [secondRoot]: [buildable(secondAppHost)] }));

            assert.deepStrictEqual(offered, [firstAppHost, secondAppHost]);
            await assertMissing(path.join(firstRoot, '.vscode'));
            const launchJson = await readLaunchJson(secondRoot);
            assert.strictEqual(launchJson.configurations[0].program, '${workspaceFolder}/Store/Store.AppHost.csproj');
        }
        finally {
            sandbox.restore();
            await fs.rm(firstRoot, { recursive: true, force: true });
            await fs.rm(secondRoot, { recursive: true, force: true });
        }
    });

    test('does not write launch.json when AppHost selection is canceled', async () => {
        const sandbox = sinon.createSandbox();
        const tempRoot = await createTestWorkspace();

        try {
            stubWorkspace(sandbox, [createFolder(tempRoot, 0)]);
            const showQuickPickStub = stubQuickPick(sandbox, () => undefined);
            const candidates = [buildable(path.join(tempRoot, 'A', 'A.csproj')), buildable(path.join(tempRoot, 'B', 'B.csproj'))];

            await assert.rejects(
                () => configureLaunchJsonCommand(createDiscovery({ [tempRoot]: candidates })),
                error => error instanceof vscode.CancellationError
            );

            assert.strictEqual(showQuickPickStub.callCount, 1);
            await assertMissing(path.join(tempRoot, '.vscode'));
        }
        finally {
            sandbox.restore();
            await fs.rm(tempRoot, { recursive: true, force: true });
        }
    });

    test('uses the selected default AppHost without prompting for one', async () => {
        const sandbox = sinon.createSandbox();
        const tempRoot = await createTestWorkspace();

        try {
            stubWorkspace(sandbox, [createFolder(tempRoot, 0)]);
            const showQuickPickStub = stubQuickPick(sandbox);
            const selected = { ...buildable(path.join(tempRoot, 'B', 'B.csproj')), selected: true };

            await configureLaunchJsonCommand(createDiscovery({ [tempRoot]: [buildable(path.join(tempRoot, 'A', 'A.csproj')), selected] }));

            assert.strictEqual(showQuickPickStub.callCount, 1);
            const launchJson = await readLaunchJson(tempRoot);
            assert.strictEqual(launchJson.configurations[0].program, '${workspaceFolder}/B/B.csproj');
        }
        finally {
            sandbox.restore();
            await fs.rm(tempRoot, { recursive: true, force: true });
        }
    });

    test('uses the explicitly selected AppHost across workspace folders', async () => {
        const sandbox = sinon.createSandbox();
        const firstRoot = await createTestWorkspace();
        const secondRoot = await createTestWorkspace();

        try {
            stubWorkspace(sandbox, [createFolder(firstRoot, 0), createFolder(secondRoot, 1)]);
            const quickPick = stubQuickPick(sandbox);
            const selected = { ...buildable(path.join(secondRoot, 'apphost.ts')), selected: true };

            await configureLaunchJsonCommand(createDiscovery({
                [firstRoot]: [buildable(path.join(firstRoot, 'apphost.ts'))],
                [secondRoot]: [selected],
            }));

            assert.strictEqual(quickPick.callCount, 1);
            await assertMissing(path.join(firstRoot, '.vscode'));
            assert.strictEqual((await readLaunchJson(secondRoot)).configurations[0].program, '${workspaceFolder}/apphost.ts');
        }
        finally {
            sandbox.restore();
            await fs.rm(firstRoot, { recursive: true, force: true });
            await fs.rm(secondRoot, { recursive: true, force: true });
        }
    });

    test('does not offer duplicate AppHosts discovered in overlapping folders', async () => {
        const sandbox = sinon.createSandbox();
        const outerRoot = await createTestWorkspace();
        const innerRoot = path.join(outerRoot, 'project');
        await fs.mkdir(innerRoot);

        try {
            stubWorkspace(sandbox, [createFolder(outerRoot, 0), createFolder(innerRoot, 1)]);
            const quickPick = stubQuickPick(sandbox);
            const candidate = buildable(path.join(innerRoot, 'apphost.ts'));

            await configureLaunchJsonCommand(createDiscovery({ [outerRoot]: [candidate], [innerRoot]: [candidate] }));

            assert.strictEqual(quickPick.callCount, 1);
            await assertMissing(path.join(outerRoot, '.vscode'));
            assert.strictEqual((await readLaunchJson(innerRoot)).configurations[0].program, '${workspaceFolder}/apphost.ts');
        }
        finally {
            sandbox.restore();
            await fs.rm(outerRoot, { recursive: true, force: true });
        }
    });

    test('uses a workspace-relative path for an AppHost outside the workspace folder', async () => {
        const sandbox = sinon.createSandbox();
        const checkoutRoot = await createTestWorkspace();
        const movedRoot = `${checkoutRoot}-moved`;
        const workspaceRoot = path.join(checkoutRoot, 'frontend');
        const externalRoot = path.join(checkoutRoot, 'AppHost');
        await fs.mkdir(workspaceRoot);
        await fs.mkdir(externalRoot);

        try {
            stubWorkspace(sandbox, [createFolder(workspaceRoot, 0)]);
            stubQuickPick(sandbox);
            const appHostPath = path.join(externalRoot, 'apphost.ts');
            await fs.writeFile(appHostPath, '');

            await configureLaunchJsonCommand(createDiscovery({ [workspaceRoot]: [buildable(appHostPath)] }));

            const relativePath = path.relative(workspaceRoot, appHostPath).split(path.sep).join('/');
            assert.strictEqual((await readLaunchJson(workspaceRoot)).configurations[0].program, `\${workspaceFolder}/${relativePath}`);
            await fs.rename(checkoutRoot, movedRoot);
            const movedProgram = (await readLaunchJson(path.join(movedRoot, 'frontend'))).configurations[0].program as string;
            const movedAppHostPath = path.resolve(path.join(movedRoot, 'frontend'), movedProgram.replace('${workspaceFolder}/', ''));
            assert.strictEqual(movedAppHostPath, path.join(movedRoot, 'AppHost', 'apphost.ts'));
            assert.ok((await fs.stat(movedAppHostPath)).isFile());
        }
        finally {
            sandbox.restore();
            await fs.rm(checkoutRoot, { recursive: true, force: true });
            await fs.rm(movedRoot, { recursive: true, force: true });
        }
    });

    test('prefers the AppHost open in the active editor', async () => {
        const sandbox = sinon.createSandbox();
        const firstRoot = await createTestWorkspace();
        const secondRoot = await createTestWorkspace();

        try {
            const [first, second] = [firstRoot, secondRoot].map(createFolder);
            const activeAppHost = path.join(secondRoot, 'apphost.ts');
            stubWorkspace(sandbox, [first, second], vscode.Uri.file(activeAppHost));
            const showQuickPickStub = stubQuickPick(sandbox);

            await configureLaunchJsonCommand(createDiscovery({ [firstRoot]: [buildable(path.join(firstRoot, 'apphost.ts'))], [secondRoot]: [buildable(activeAppHost)] }));

            assert.strictEqual(showQuickPickStub.callCount, 1);
            const launchJson = await readLaunchJson(secondRoot);
            assert.strictEqual(launchJson.configurations[0].program, '${workspaceFolder}/apphost.ts');
        }
        finally {
            sandbox.restore();
            await fs.rm(firstRoot, { recursive: true, force: true });
            await fs.rm(secondRoot, { recursive: true, force: true });
        }
    });

    test('does not select an unbuildable AppHost from the active editor', async () => {
        const sandbox = sinon.createSandbox();
        const activeRoot = await createTestWorkspace();
        const otherRoot = await createTestWorkspace();

        try {
            const activePath = path.join(activeRoot, 'apphost.ts');
            stubWorkspace(sandbox, [createFolder(activeRoot, 0), createFolder(otherRoot, 1)], vscode.Uri.file(activePath));
            const quickPick = stubQuickPick(sandbox);

            await configureLaunchJsonCommand(createDiscovery({
                [activeRoot]: [{ ...buildable(activePath), status: 'unbuildable' }],
                [otherRoot]: [buildable(path.join(otherRoot, 'apphost.ts'))],
            }));

            assert.strictEqual(quickPick.callCount, 1);
            await assertMissing(path.join(activeRoot, '.vscode'));
            assert.strictEqual((await readLaunchJson(otherRoot)).configurations[0].program, '${workspaceFolder}/apphost.ts');
        }
        finally {
            sandbox.restore();
            await fs.rm(activeRoot, { recursive: true, force: true });
            await fs.rm(otherRoot, { recursive: true, force: true });
        }
    });

    test('uses the active folder\'s only AppHost without waiting on discovery in other roots', async () => {
        const sandbox = sinon.createSandbox();
        const activeRoot = await createTestWorkspace();
        const otherRoot = await createTestWorkspace();

        try {
            const [active, other] = [activeRoot, otherRoot].map(createFolder);
            stubWorkspace(sandbox, [active, other], vscode.Uri.file(path.join(activeRoot, 'README.md')));
            stubQuickPick(sandbox);
            const discovery = createDiscovery({ [activeRoot]: [buildable(path.join(activeRoot, 'apphost.ts'))] });
            const discover = discovery.discover.bind(discovery);
            // The other root's discovery never completes.
            discovery.discover = folder => folder.uri.fsPath === otherRoot ? new Promise(() => { }) : discover(folder);

            await configureLaunchJsonCommand(discovery);

            const launchJson = await readLaunchJson(activeRoot);
            assert.strictEqual(launchJson.configurations[0].program, '${workspaceFolder}/apphost.ts');
        }
        finally {
            sandbox.restore();
            await fs.rm(activeRoot, { recursive: true, force: true });
            await fs.rm(otherRoot, { recursive: true, force: true });
        }
    });

    test('prefers a configured AppHost in another root over an incidental active-folder candidate', async () => {
        const sandbox = sinon.createSandbox();
        const activeRoot = await createTestWorkspace();
        const otherRoot = await createTestWorkspace();

        try {
            const configPath = path.join(otherRoot, 'aspire.config.json');
            await fs.writeFile(configPath, JSON.stringify({ appHost: { path: 'apphost.ts' } }));
            stubWorkspace(sandbox, [createFolder(activeRoot, 0), createFolder(otherRoot, 1)], vscode.Uri.file(path.join(activeRoot, 'README.md')));
            (vscode.workspace.findFiles as sinon.SinonStub).callsFake(async (pattern: vscode.RelativePattern) =>
                pattern.baseUri.fsPath === otherRoot && pattern.pattern === '**/aspire.config.json' ? [vscode.Uri.file(configPath)] : []);
            const quickPick = stubQuickPick(sandbox);

            await configureLaunchJsonCommand(createDiscovery({
                [activeRoot]: [buildable(path.join(activeRoot, 'apphost.ts'))],
                [otherRoot]: [{ ...buildable(path.join(otherRoot, 'apphost.ts')), selected: true }],
            }));

            assert.strictEqual(quickPick.callCount, 1);
            await assertMissing(path.join(activeRoot, '.vscode'));
            assert.strictEqual((await readLaunchJson(otherRoot)).configurations[0].program, '${workspaceFolder}/apphost.ts');
        }
        finally {
            sandbox.restore();
            await fs.rm(activeRoot, { recursive: true, force: true });
            await fs.rm(otherRoot, { recursive: true, force: true });
        }
    });

    test('offers AppHosts from every folder when the active folder has several and no default', async () => {
        const sandbox = sinon.createSandbox();
        const activeRoot = await createTestWorkspace();
        const otherRoot = await createTestWorkspace();

        try {
            const [active, other] = [activeRoot, otherRoot].map(createFolder);
            const appHosts = [path.join(activeRoot, 'A', 'A.csproj'), path.join(activeRoot, 'B', 'B.csproj'), path.join(otherRoot, 'apphost.ts')];
            stubWorkspace(sandbox, [active, other], vscode.Uri.file(path.join(activeRoot, 'README.md')));
            const offered: string[] = [];
            stubQuickPick(sandbox, items => {
                offered.push(...items.map(item => item.detail ?? ''));
                return items.find(item => item.detail === appHosts[2]);
            });

            await configureLaunchJsonCommand(createDiscovery({ [activeRoot]: appHosts.slice(0, 2).map(buildable), [otherRoot]: [buildable(appHosts[2])] }));

            assert.deepStrictEqual(offered, appHosts);
            const launchJson = await readLaunchJson(otherRoot);
            assert.strictEqual(launchJson.configurations[0].program, '${workspaceFolder}/apphost.ts');
        }
        finally {
            sandbox.restore();
            await fs.rm(activeRoot, { recursive: true, force: true });
            await fs.rm(otherRoot, { recursive: true, force: true });
        }
    });
});

type TestQuickPickItem = vscode.QuickPickItem & { value?: string };

function createFolder(root: string, index: number): vscode.WorkspaceFolder {
    return { uri: vscode.Uri.file(root), name: path.basename(root), index };
}

function buildable(appHostPath: string): CandidateAppHostDisplayInfo {
    return { path: appHostPath, language: path.extname(appHostPath) === '.ts' ? 'typescript' : 'csharp', status: 'buildable' };
}

function createDiscovery(candidatesByRoot: Record<string, CandidateAppHostDisplayInfo[]> = {}): AppHostDiscoveryService {
    const all = Object.values(candidatesByRoot).flat();
    return {
        discover: async (folder: vscode.WorkspaceFolder) => candidatesByRoot[folder.uri.fsPath] ?? [],
        tryFindCandidateForEditorFile: async (filePath: string) => all.find(candidate => candidate.path === filePath),
    } as unknown as AppHostDiscoveryService;
}

function stubWorkspace(sandbox: sinon.SinonSandbox, folders: vscode.WorkspaceFolder[], activeUri?: vscode.Uri): void {
    sandbox.stub(vscode.workspace, 'workspaceFolders').value(folders);
    sandbox.stub(vscode.workspace, 'getWorkspaceFolder').callsFake(uri =>
        [...folders].sort((a, b) => b.uri.fsPath.length - a.uri.fsPath.length)
            .find(folder => uri.fsPath.startsWith(folder.uri.fsPath + path.sep)));
    // No aspire.config.json files, so the configured-default lookup finds nothing.
    sandbox.stub(vscode.workspace, 'findFiles').resolves([]);
    sandbox.stub(vscode.window, 'activeTextEditor').value(activeUri ? { document: { uri: activeUri } } : undefined);
    sandbox.stub(vscode.workspace, 'openTextDocument').resolves({} as vscode.TextDocument);
    sandbox.stub(vscode.window, 'showTextDocument').resolves({} as vscode.TextEditor);
}

// Answers the dashboard prompt with 'notification' and delegates any AppHost prompt to pickAppHost.
function stubQuickPick(sandbox: sinon.SinonSandbox, pickAppHost: (items: readonly TestQuickPickItem[]) => TestQuickPickItem | undefined = () => assert.fail('unexpected AppHost prompt')): sinon.SinonStub {
    return sandbox.stub(vscode.window, 'showQuickPick').callsFake(async items => {
        const quickPickItems = items as readonly TestQuickPickItem[];
        return quickPickItems.some(item => item.value !== undefined)
            ? quickPickItems.find(item => item.value === 'notification')
            : pickAppHost(quickPickItems);
    });
}

async function readLaunchJson(root: string) {
    return JSON.parse(await fs.readFile(path.join(root, '.vscode', 'launch.json'), 'utf8'));
}

async function assertMissing(filePath: string) {
    await assert.rejects(() => fs.stat(filePath), (error: NodeJS.ErrnoException) => error.code === 'ENOENT');
}

async function createTestWorkspace() {
    const tempRoot = path.resolve(__dirname, '..', '..', '.test-workspaces', 'configure-launch-json');
    await fs.mkdir(tempRoot, { recursive: true });

    return await fs.mkdtemp(path.join(tempRoot, 'workspace-'));
}
