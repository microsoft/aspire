import * as assert from 'assert';
import * as fs from 'fs';
import * as os from 'os';
import * as path from 'path';
import * as sinon from 'sinon';
import * as vscode from 'vscode';
import * as cliPath from '../utils/cliPath';
import {
    AspireMcpServerDefinitionProvider,
    canonicalizeMcpAppHostPath,
    createAspireMcpServerDefinition,
} from '../mcp/AspireMcpServerDefinitionProvider';
import { CliPathResolutionTarget } from '../utils/cliPathVariables';
import { agentMcpCapability, agentMcpDiscoveryCapability, CapabilityStatus, lsJsonStreamCapability } from '../types/configInfo';
import { CandidateAppHostDisplayInfo } from '../utils/appHostCandidateTypes';
import { ConfigInfoOptions, ConfigInfoProvider } from '../utils/configInfoProvider';
import { AppHostDiscoveryService } from '../utils/appHostDiscovery';
import type { AspireTerminalProvider } from '../utils/AspireTerminalProvider';
import * as cliProcess from '../utils/process/cliProcess';
import { removeDirectorySafely } from './testHelpers';

suite('AspireMcpServerDefinitionProvider definition tests', () => {
    test('wraps Windows command shims for VS Code MCP launchers', () => {
        const platformStub = sinon.stub(process, 'platform').value('win32');
        const originalComSpec = process.env.ComSpec;
        process.env.ComSpec = 'C:\\Windows\\System32\\cmd.exe';

        try {
            const cliPath = 'C:\\Program Files\\a&b,c;d%NAME%\\aspire.cmd';
            const definition = createAspireMcpServerDefinition(cliPath, 'C:\\repo\\a&b\\AppHost.csproj');

            assert.strictEqual(definition.label, 'Aspire');
            assert.strictEqual(definition.command, process.env.ComSpec);
            assert.deepStrictEqual(definition.args, [
                '/d',
                '/v:off',
                '/c',
                'C:\\Program^ Files\\a^&b^,c^;d%NAME%\\aspire.cmd',
                'agent',
                'mcp',
                '--apphost',
                'C:\\repo\\a^&b\\AppHost.csproj',
            ]);
        }
        finally {
            platformStub.restore();

            if (originalComSpec === undefined) {
                delete process.env.ComSpec;
            }
            else {
                process.env.ComSpec = originalComSpec;
            }
        }
    });

    // A `dotnet tool install --global` shim sits at `%USERPROFILE%\.dotnet\tools\aspire.cmd` and
    // AppHost projects routinely live under a spaced path such as `C:\Users\a b\source\My App`.
    // VS Code double-quotes any token containing a space before handing it to `cmd.exe`, which is
    // the only construction a batch shim's `%1` split preserves, so the wrapper must stand aside.
    test('launches a Windows command shim directly when VS Code can quote every token', () => {
        const platformStub = sinon.stub(process, 'platform').value('win32');
        const originalComSpec = process.env.ComSpec;
        process.env.ComSpec = 'C:\\Windows\\System32\\cmd.exe';

        try {
            const cliPath = 'C:\\Users\\a b\\.dotnet\\tools\\aspire.cmd';
            const appHostPath = 'C:\\Users\\a b\\source\\My App\\AppHost.csproj';
            const definition = createAspireMcpServerDefinition(cliPath, appHostPath, {
                deps: {
                    isAbsolute: () => true,
                    fileExists: candidate => candidate === cliPath,
                    realpath: () => undefined,
                },
            });

            assert.strictEqual(definition.command, cliPath);
            assert.deepStrictEqual(definition.args, ['agent', 'mcp', '--apphost', appHostPath]);
        }
        finally {
            platformStub.restore();

            if (originalComSpec === undefined) {
                delete process.env.ComSpec;
            }
            else {
                process.env.ComSpec = originalComSpec;
            }
        }
    });

    test('pins the AppHost project path into the MCP launch arguments', () => {
        const cliPath = 'C:\\Program Files\\Aspire\\aspire.exe';
        const appHostPath = 'C:\\repo\\AppHost\\AppHost.csproj';
        const definition = createAspireMcpServerDefinition(cliPath, appHostPath, {
            deps: {
                isAbsolute: () => true,
                fileExists: candidate => candidate === cliPath,
                realpath: () => undefined,
            },
        });

        assert.strictEqual(definition.command, cliPath);
        assert.deepStrictEqual(definition.args, ['agent', 'mcp', '--apphost', appHostPath]);
        assert.deepStrictEqual(definition.env, { AspireCliPath: cliPath });
    });

    test('coalesces bounded AppHost canonicalization by normalized path and retries after settlement', async () => {
        const clock = sinon.useFakeTimers({
            shouldClearNativeTimers: true,
            toFake: ['setTimeout', 'clearTimeout'],
        });
        const primaryPath = path.join(path.sep, 'repo', 'AppHost.csproj');
        const equivalentPrimaryPath = path.join(path.sep, 'repo', 'nested', '..', 'AppHost.csproj');
        const otherPath = path.join(path.sep, 'repo', 'Other.csproj');
        let resolvePrimary!: (value: string) => void;
        let resolveOther!: (value: string) => void;
        const primaryLookup = new Promise<string>(resolve => resolvePrimary = resolve);
        const otherLookup = new Promise<string>(resolve => resolveOther = resolve);
        let returnRecoveredResult = false;
        const recoveredPath = path.join(path.sep, 'repo', 'physical', 'AppHost.csproj');
        const realpath = sinon.stub(fs.promises, 'realpath').callsFake(appHostPath => {
            if (returnRecoveredResult) {
                return Promise.resolve(recoveredPath);
            }

            return path.resolve(appHostPath.toString()) === primaryPath ? primaryLookup : otherLookup;
        });

        try {
            const primaryRequest = canonicalizeMcpAppHostPath(primaryPath, 1_000);
            const equivalentRequest = canonicalizeMcpAppHostPath(equivalentPrimaryPath, 1_000);
            const otherRequest = canonicalizeMcpAppHostPath(otherPath, 1_000);

            await clock.tickAsync(1_000);
            await Promise.all([
                assert.rejects(primaryRequest, /AppHost canonicalization did not complete within 1000ms/),
                assert.rejects(equivalentRequest, /AppHost canonicalization did not complete within 1000ms/),
                assert.rejects(otherRequest, /AppHost canonicalization did not complete within 1000ms/),
            ]);
            assert.strictEqual(realpath.callCount, 2, 'equivalent paths must share one bounded lookup while distinct paths remain independent');

            returnRecoveredResult = true;
            resolvePrimary(primaryPath);
            resolveOther(otherPath);
            await clock.tickAsync(0);

            assert.strictEqual(await canonicalizeMcpAppHostPath(primaryPath, 1_000), recoveredPath);
            assert.strictEqual(realpath.callCount, 3, 'a settled lookup must be removed so a later refresh can retry');
        }
        finally {
            resolvePrimary(primaryPath);
            resolveOther(otherPath);
            await clock.tickAsync(0);
            realpath.restore();
            clock.restore();
        }
    });

    // `aspire agent mcp` can build an AppHost, and that build inherits this environment. Forwarding
    // an unbundled framework-dependent CLI path makes ResolveAspireCliBundle stamp bundle assets
    // from a CLI that has no bundle layout, so the MCP server must apply the same forwardability
    // guard every other AspireCliPath producer applies.
    test('does not forward an unbundled framework-dependent CLI path to the MCP server', () => {
        // Build the paths with `path` rather than literals: the production guard derives the
        // adjacent assembly with path.dirname/path.join, which emits backslashes on Windows, so a
        // hardcoded POSIX literal would never match there and the test would silently pass.
        const cliPath = path.join(path.sep, 'repo', 'artifacts', 'bin', 'Aspire.Cli', 'Debug', 'aspire');
        const cliAssemblyPath = path.join(path.dirname(cliPath), 'aspire.dll');
        const appHostPath = path.join(path.sep, 'repo', 'AppHost', 'AppHost.csproj');
        const definition = createAspireMcpServerDefinition(cliPath, appHostPath, {
            deps: {
                isAbsolute: () => true,
                // An inner-loop `dotnet build` output: the apphost sits next to aspire.dll with no
                // install sidecar and no adjacent bundle layout.
                fileExists: candidate => candidate === cliPath || candidate === cliAssemblyPath,
                realpath: () => undefined,
            },
        });

        assert.strictEqual(definition.command, cliPath);
        assert.deepStrictEqual(definition.args, ['agent', 'mcp', '--apphost', appHostPath]);
        // VS Code overlays this record on the parent environment. Null removes an ambient value;
        // omitting the key would let a stale AspireCliPath leak into the MCP child process.
        assert.deepStrictEqual(definition.env, { AspireCliPath: null });
    });
});

interface ConfigurationInspection {
    globalValue?: boolean;
    workspaceValue?: boolean;
    workspaceFolderValue?: boolean;
}

interface HarnessOptions {
    folders: vscode.WorkspaceFolder[];
    trusted?: boolean;
    inspectFor?: (scope: vscode.ConfigurationScope | undefined) => ConfigurationInspection | undefined;
    cliPathFor?: (folder: vscode.WorkspaceFolder) => string | undefined;
    capabilityFor?: (folder: vscode.WorkspaceFolder, capability: string) => CapabilityStatus;
    candidatesFor?: (folder: vscode.WorkspaceFolder) => Promise<CandidateAppHostDisplayInfo[]>;
    canonicalPathFor?: (appHostPath: string) => string;
    /** Makes CLI resolution reject for a folder, standing in for a spawn or filesystem failure. */
    resolveErrorFor?: (folder: vscode.WorkspaceFolder) => Error | undefined;
    /** Makes the capability probe reject for a folder, standing in for a CLI probe failure. */
    capabilityErrorFor?: (folder: vscode.WorkspaceFolder) => Error | undefined;
}

class ProviderHarness {
    readonly provider: AspireMcpServerDefinitionProvider;
    readonly candidateChangeEmitter = new vscode.EventEmitter<vscode.WorkspaceFolder>();
    readonly forwardingEmitter = new vscode.EventEmitter<CliPathResolutionTarget>();
    readonly resolveStub: sinon.SinonStub;
    readonly capabilityStub: sinon.SinonStub;
    readonly discoverStub: sinon.SinonStub;
    configChangeHandler: ((event: vscode.ConfigurationChangeEvent) => void) | undefined;
    workspaceFolderChangeHandler: (() => void) | undefined;
    trustGrantHandler: (() => void) | undefined;

    private readonly _restores: (() => void)[] = [];
    private readonly _trustDescriptor: PropertyDescriptor | undefined;

    constructor(options: HarnessOptions) {
        const folders = options.folders;
        const workspaceFoldersStub = sinon.stub(vscode.workspace, 'workspaceFolders').value(folders);
        this._restores.push(() => workspaceFoldersStub.restore());
        this._trustDescriptor = Object.getOwnPropertyDescriptor(vscode.workspace, 'isTrusted');
        Object.defineProperty(vscode.workspace, 'isTrusted', { value: options.trusted ?? true, configurable: true });
        this._restores.push(stubRestore(sinon.stub(vscode.workspace, 'onDidChangeConfiguration').callsFake(handler => {
            this.configChangeHandler = handler as (event: vscode.ConfigurationChangeEvent) => void;
            return { dispose: () => { } };
        })));
        this._restores.push(stubRestore(sinon.stub(vscode.workspace, 'onDidChangeWorkspaceFolders').callsFake(handler => {
            this.workspaceFolderChangeHandler = handler as () => void;
            return { dispose: () => { } };
        })));
        this._restores.push(stubRestore(sinon.stub(vscode.workspace, 'onDidGrantWorkspaceTrust').callsFake(handler => {
            this.trustGrantHandler = handler as () => void;
            return { dispose: () => { } };
        })));
        this._restores.push(stubRestore(sinon.stub(vscode.workspace, 'getConfiguration').callsFake((_section, scope) => ({
            get: sinon.stub().returns(undefined),
            has: sinon.stub().returns(true),
            inspect: sinon.stub().callsFake(() => options.inspectFor?.(scope as vscode.ConfigurationScope | undefined)),
            update: sinon.stub().resolves(),
        } as unknown as vscode.WorkspaceConfiguration))));

        this.resolveStub = sinon.stub().callsFake(async (target: CliPathResolutionTarget) => {
            const folder = target.kind === 'workspaceFolder' ? target.workspaceFolder : folders[0];
            const resolveError = options.resolveErrorFor?.(folder);
            if (resolveError) {
                throw resolveError;
            }

            const resolved = options.cliPathFor === undefined
                ? path.join(folder.uri.fsPath, 'aspire')
                : options.cliPathFor(folder);
            return resolved === undefined
                ? { available: false, cliPath: 'aspire', source: 'not-found' }
                : { available: true, cliPath: resolved, source: 'configured' };
        });
        this.capabilityStub = sinon.stub().callsFake(async (capability: string, probeOptions?: ConfigInfoOptions) => {
            const target = probeOptions?.target;
            const folder = target?.kind === 'workspaceFolder' ? target.workspaceFolder : folders[0];
            const capabilityError = options.capabilityErrorFor?.(folder);
            if (capabilityError) {
                throw capabilityError;
            }

            return options.capabilityFor?.(folder, capability) ?? 'supported';
        });
        this.discoverStub = sinon.stub().callsFake(async (folder: vscode.WorkspaceFolder) =>
            await (options.candidatesFor?.(folder) ?? Promise.resolve([])));
        this._restores.push(stubRestore(sinon.stub(vscode.workspace, 'findFiles').resolves([])));
        this._restores.push(stubRestore(sinon.stub(fs.promises, 'realpath').callsFake(async appHostPath =>
            options.canonicalPathFor?.(appHostPath.toString()) ?? appHostPath.toString())));

        this.provider = new AspireMcpServerDefinitionProvider({
            appHostDiscovery: {
                discover: this.discoverStub,
                onDidChangeCandidates: this.candidateChangeEmitter.event,
            },
            capabilityProbe: { getCapabilityStatus: this.capabilityStub },
        }, { resolve: this.resolveStub, onDidChangeForwarding: this.forwardingEmitter.event } as unknown as cliPath.CliPathResolver);
    }

    definitions(): vscode.McpStdioServerDefinition[] {
        return (this.provider.provideMcpServerDefinitions(new vscode.CancellationTokenSource().token) ?? []) as vscode.McpStdioServerDefinition[];
    }

    /**
     * Makes the workspace-trust read throw so a refresh fails outside any per-folder gate. This is
     * the only way to reach the terminal handler without reaching into the provider's internals.
     */
    breakWorkspaceTrust(): void {
        Object.defineProperty(vscode.workspace, 'isTrusted', {
            get: () => {
                throw new Error('workspace trust unavailable');
            },
            configurable: true,
        });
    }

    dispose(): void {
        this.provider.dispose();
        this.candidateChangeEmitter.dispose();
        this.forwardingEmitter.dispose();
        if (this._trustDescriptor) {
            Object.defineProperty(vscode.workspace, 'isTrusted', this._trustDescriptor);
        }
        for (const restore of this._restores.reverse()) {
            restore();
        }
    }
}

function stubRestore(stub: { restore: () => void }): () => void {
    return () => stub.restore();
}

function workspaceFolder(name: string, folderPath: string, index: number): vscode.WorkspaceFolder {
    return { index, name, uri: vscode.Uri.file(folderPath) };
}

function appHostCandidate(folder: vscode.WorkspaceFolder, ...segments: string[]): CandidateAppHostDisplayInfo {
    return { path: path.join(folder.uri.fsPath, ...segments), language: 'csharp', status: 'buildable' };
}

suite('AspireMcpServerDefinitionProvider registration tests', () => {
    teardown(() => {
        sinon.restore();
    });

    // Every published definition is a process VS Code launches, so the set must not grow with the
    // number of discovered AppHosts. See https://github.com/microsoft/aspire/issues/22486.
    test('registers one unpinned definition when several AppHosts are buildable and none is selected', async () => {
        const folder = workspaceFolder('app', '/repo/app', 0);
        const candidates = Array.from({ length: 200 }, (_, index) => appHostCandidate(folder, `${index}`, 'AppHost.csproj'));
        const harness = new ProviderHarness({
            folders: [folder],
            candidatesFor: async () => candidates,
        });

        try {
            await harness.provider.refresh();

            assert.deepStrictEqual(harness.definitions().map(definition => ({
                label: definition.label,
                command: definition.command,
                args: definition.args,
                cwd: definition.cwd?.fsPath,
            })), [{
                label: 'Aspire (app)',
                command: path.join(folder.uri.fsPath, 'aspire'),
                args: ['agent', 'mcp'],
                cwd: folder.uri.fsPath,
            }]);
        }
        finally {
            harness.dispose();
        }
    });

    test('pins only the selected AppHost when several are buildable', async () => {
        const folder = workspaceFolder('app', '/repo/app', 0);
        const first = appHostCandidate(folder, 'src', 'AppHost', 'AppHost.csproj');
        const second = { ...appHostCandidate(folder, 'other', 'AppHost.csproj'), selected: true };
        const harness = new ProviderHarness({
            folders: [folder],
            candidatesFor: async () => [first, second],
        });

        try {
            await harness.provider.refresh();

            assert.deepStrictEqual(harness.definitions().map(definition => ({
                label: definition.label,
                args: definition.args,
            })), [{
                label: 'Aspire (app: other/AppHost.csproj)',
                args: ['agent', 'mcp', '--apphost', path.resolve(second.path)],
            }]);
        }
        finally {
            harness.dispose();
        }
    });

    // An older CLI's unpinned server keeps using the AppHost it found even after another starts, so
    // such a CLI only ever gets pinned servers.
    test('registers a pinned definition per AppHost when the CLI cannot discover later AppHosts', async () => {
        const folder = workspaceFolder('app', '/repo/app', 0);
        const first = appHostCandidate(folder, 'first', 'AppHost.csproj');
        const second = { ...appHostCandidate(folder, 'second', 'AppHost.csproj'), selected: true };
        const external: CandidateAppHostDisplayInfo = { path: path.resolve('/external/AppHost.csproj'), language: 'csharp', status: 'buildable' };
        const harness = new ProviderHarness({
            folders: [folder],
            capabilityFor: (_folder, capability) => capability === agentMcpDiscoveryCapability ? 'unsupported' : 'supported',
            candidatesFor: async () => [
                second,
                first,
                external,
                { path: path.join(folder.uri.fsPath, 'broken', 'AppHost.csproj'), language: 'csharp', status: 'unsupported' },
            ],
        });

        try {
            await harness.provider.refresh();

            assert.deepStrictEqual(harness.definitions().map(definition => ({
                label: definition.label,
                args: definition.args,
            })), [{
                label: 'Aspire (app: first/AppHost.csproj)',
                args: ['agent', 'mcp', '--apphost', path.resolve(first.path)],
            }, {
                label: 'Aspire (app: second/AppHost.csproj)',
                args: ['agent', 'mcp', '--apphost', path.resolve(second.path)],
            }]);
        }
        finally {
            harness.dispose();
        }
    });

    test('keeps the other pinned definitions when one AppHost cannot be canonicalized for an older CLI', async () => {
        const folder = workspaceFolder('app', '/repo/app', 0);
        const broken = appHostCandidate(folder, 'broken', 'AppHost.csproj');
        const healthy = appHostCandidate(folder, 'healthy', 'AppHost.csproj');
        const harness = new ProviderHarness({
            folders: [folder],
            capabilityFor: (_folder, capability) => capability === agentMcpDiscoveryCapability ? 'unsupported' : 'supported',
            candidatesFor: async () => [broken, healthy],
            canonicalPathFor: appHostPath => {
                if (appHostPath === path.resolve(broken.path)) {
                    throw new Error('realpath failed');
                }

                return appHostPath;
            },
        });

        try {
            await harness.provider.refresh();

            assert.deepStrictEqual(harness.definitions().map(definition => definition.label), [
                'Aspire (app: healthy/AppHost.csproj)',
            ]);
        }
        finally {
            harness.dispose();
        }
    });

    test('chooses the registration shape from the CLI of each workspace folder', async () => {
        const older = workspaceFolder('older', '/repo/older', 0);
        const newer = workspaceFolder('newer', '/repo/newer', 1);
        const harness = new ProviderHarness({
            folders: [older, newer],
            capabilityFor: (folder, capability) =>
                folder.index === 0 && capability === agentMcpDiscoveryCapability ? 'unsupported' : 'supported',
            candidatesFor: async folder => [
                appHostCandidate(folder, 'first', 'AppHost.csproj'),
                appHostCandidate(folder, 'second', 'AppHost.csproj'),
            ],
        });

        try {
            await harness.provider.refresh();

            assert.deepStrictEqual(harness.definitions().map(definition => definition.label).sort(), [
                'Aspire (newer)',
                'Aspire (older: first/AppHost.csproj)',
                'Aspire (older: second/AppHost.csproj)',
            ]);
        }
        finally {
            harness.dispose();
        }
    });

    test('does not register definitions when the discovery capability probe cannot complete', async () => {
        const folder = workspaceFolder('app', '/repo/app', 0);
        const harness = new ProviderHarness({
            folders: [folder],
            capabilityFor: (_folder, capability) => capability === agentMcpDiscoveryCapability ? 'unavailable' : 'supported',
            candidatesFor: async () => [appHostCandidate(folder, 'AppHost.csproj')],
        });

        try {
            await harness.provider.refresh();

            assert.deepStrictEqual(harness.definitions(), []);
        }
        finally {
            harness.dispose();
        }
    });

    test('excludes AppHost candidates that are not buildable', async () => {
        const folder = workspaceFolder('app', '/repo/app', 0);
        const buildable = appHostCandidate(folder, 'AppHost', 'AppHost.csproj');
        const harness = new ProviderHarness({
            folders: [folder],
            candidatesFor: async () => [
                buildable,
                { path: path.join(folder.uri.fsPath, 'broken', 'AppHost.csproj'), language: 'csharp', status: 'unsupported' },
            ],
        });

        try {
            await harness.provider.refresh();

            assert.deepStrictEqual(harness.definitions().map(definition => definition.args), [
                ['agent', 'mcp', '--apphost', path.resolve(buildable.path)],
            ]);
        }
        finally {
            harness.dispose();
        }
    });

    test('registers per-folder definitions with folder-qualified labels in a multi-root workspace', async () => {
        const folderA = workspaceFolder('a', '/repo/a', 0);
        const folderB = workspaceFolder('b', '/repo/b', 1);
        const candidateA = appHostCandidate(folderA, 'AppHost.csproj');
        const candidateB = appHostCandidate(folderB, 'AppHost.csproj');
        const harness = new ProviderHarness({
            folders: [folderA, folderB],
            cliPathFor: folder => path.join(folder.uri.fsPath, 'aspire'),
            candidatesFor: async folder => folder.index === 0 ? [candidateA] : [candidateB],
        });

        try {
            await harness.provider.refresh();

            assert.deepStrictEqual(harness.definitions().map(definition => ({
                label: definition.label,
                command: definition.command,
                args: definition.args,
                cwd: definition.cwd?.fsPath,
            })), [
                {
                    label: 'Aspire (a: AppHost.csproj)',
                    command: path.join(folderA.uri.fsPath, 'aspire'),
                    args: ['agent', 'mcp', '--apphost', path.resolve(candidateA.path)],
                    cwd: folderA.uri.fsPath,
                },
                {
                    label: 'Aspire (b: AppHost.csproj)',
                    command: path.join(folderB.uri.fsPath, 'aspire'),
                    args: ['agent', 'mcp', '--apphost', path.resolve(candidateB.path)],
                    cwd: folderB.uri.fsPath,
                },
            ]);
        }
        finally {
            harness.dispose();
        }
    });

    // VS Code identifies an MCP server by its label, so a label that depends on how many folders
    // are open would rename - and therefore restart - a server when an unrelated folder is added.
    test('keeps the pinned label and definition stable when another workspace folder is added', async () => {
        const folderA = workspaceFolder('a', '/repo/a', 0);
        const folderB = workspaceFolder('b', '/repo/b', 1);
        const candidateA = appHostCandidate(folderA, 'AppHost.csproj');
        const candidateB = appHostCandidate(folderB, 'AppHost.csproj');
        const folders = [folderA];
        const harness = new ProviderHarness({
            folders,
            cliPathFor: folder => path.join(folder.uri.fsPath, 'aspire'),
            candidatesFor: async folder => folder.index === 0 ? [candidateA] : [candidateB],
        });

        try {
            await harness.provider.refresh();
            const [initialDefinition] = harness.definitions();
            assert.strictEqual(initialDefinition.label, 'Aspire (a: AppHost.csproj)');

            folders.push(folderB);
            await harness.provider.refresh();

            const definitions = harness.definitions();
            assert.strictEqual(definitions[0], initialDefinition, 'adding a folder must not recreate an existing pinned definition');
            assert.deepStrictEqual(definitions.map(definition => definition.label), [
                'Aspire (a: AppHost.csproj)',
                'Aspire (b: AppHost.csproj)',
            ]);
        }
        finally {
            harness.dispose();
        }
    });

    // Nested multi-root folders each discover the AppHost that lives under both of them. Two
    // definitions would mean two MCP servers building and serving the same project.
    test('registers one definition for an AppHost discovered by nested workspace folders', async () => {
        const outerFolder = workspaceFolder('repo', '/repo', 0);
        const innerFolder = workspaceFolder('app', '/repo/app', 1);
        const appHostPath = path.join(innerFolder.uri.fsPath, 'AppHost.csproj');
        const harness = new ProviderHarness({
            folders: [outerFolder, innerFolder],
            cliPathFor: () => '/repo/aspire',
            candidatesFor: async () => [{ path: appHostPath, language: 'csharp', status: 'buildable' }],
        });

        try {
            await harness.provider.refresh();

            assert.deepStrictEqual(harness.definitions().map(definition => ({
                label: definition.label,
                args: definition.args,
                cwd: definition.cwd?.fsPath,
            })), [
                {
                    label: 'Aspire (repo: app/AppHost.csproj)',
                    args: ['agent', 'mcp', '--apphost', path.resolve(appHostPath)],
                    cwd: outerFolder.uri.fsPath,
                },
            ]);
        }
        finally {
            harness.dispose();
        }
    });

    test('regenerates the label when the owning workspace folder is removed', async () => {
        const outerFolder = workspaceFolder('repo', '/repo', 0);
        const innerFolder = workspaceFolder('app', '/repo/app', 1);
        const folders = [outerFolder, innerFolder];
        const appHostPath = path.join(innerFolder.uri.fsPath, 'AppHost.csproj');
        const harness = new ProviderHarness({
            folders,
            cliPathFor: () => '/repo/aspire',
            candidatesFor: async () => [{ path: appHostPath, language: 'csharp', status: 'buildable' }],
        });

        try {
            await harness.provider.refresh();
            const initialDefinition = harness.definitions()[0];
            assert.strictEqual(initialDefinition.label, 'Aspire (repo: app/AppHost.csproj)');

            folders.shift();
            await harness.provider.refresh();
            const updatedDefinition = harness.definitions()[0];
            assert.notStrictEqual(updatedDefinition, initialDefinition);
            assert.deepStrictEqual(harness.definitions().map(definition => ({
                label: definition.label,
                args: definition.args,
                cwd: definition.cwd?.fsPath,
            })), [{
                label: 'Aspire (app: AppHost.csproj)',
                args: ['agent', 'mcp', '--apphost', path.resolve(appHostPath)],
                cwd: innerFolder.uri.fsPath,
            }]);

            await harness.provider.refresh();
            assert.strictEqual(harness.definitions()[0], updatedDefinition);
        }
        finally {
            harness.dispose();
        }
    });

    test('keeps a child path beginning with two dots workspace-relative in its label', async () => {
        const folder = workspaceFolder('repo', '/repo', 0);
        const appHostPath = path.join(folder.uri.fsPath, '..app', 'AppHost.csproj');
        const harness = new ProviderHarness({
            folders: [folder],
            candidatesFor: async () => [{ path: appHostPath, language: 'csharp', status: 'buildable' }],
        });

        try {
            await harness.provider.refresh();

            assert.strictEqual(
                harness.definitions()[0].label,
                'Aspire (repo: ..app/AppHost.csproj)');
        }
        finally {
            harness.dispose();
        }
    });

    test('rejects labels with identity-changing characters from folder names or AppHost paths', async () => {
        const unsafeCharacters = [
            { name: 'control', value: '\n' },
            { name: 'bidi', value: '\u202e' },
            { name: 'zero-width', value: '\u200b' },
        ];

        for (const unsafeCharacter of unsafeCharacters) {
            for (const source of ['folder', 'path'] as const) {
                const root = `/repo/${unsafeCharacter.name}-${source}`;
                const folder = workspaceFolder(
                    source === 'folder' ? `repo${unsafeCharacter.value}name` : 'repo',
                    root,
                    0);
                const candidate = appHostCandidate(
                    folder,
                    source === 'path' ? `App${unsafeCharacter.value}Host.csproj` : 'AppHost.csproj');
                const harness = new ProviderHarness({
                    folders: [folder],
                    candidatesFor: async () => [candidate],
                });

                try {
                    await harness.provider.refresh();

                    assert.deepStrictEqual(
                        harness.definitions(),
                        [],
                        `${unsafeCharacter.name} characters from the ${source} must reject the pin`);
                }
                finally {
                    harness.dispose();
                }
            }
        }
    });

    test('publishes normal Unicode in a bounded server label', async () => {
        const folder = workspaceFolder('répō-应用', '/repo/unicode', 0);
        const candidate = appHostCandidate(folder, '服务', 'AppHost-🚀.csproj');
        const harness = new ProviderHarness({
            folders: [folder],
            candidatesFor: async () => [candidate],
        });

        try {
            await harness.provider.refresh();

            assert.strictEqual(
                harness.definitions()[0].label,
                'Aspire (répō-应用: 服务/AppHost-🚀.csproj)');
        }
        finally {
            harness.dispose();
        }
    });

    test('rejects overlong folder and AppHost path labels without truncating either identity', async () => {
        const folders = [
            workspaceFolder('f'.repeat(600), '/repo/long-folder', 0),
            workspaceFolder('repo', '/repo/long-path', 1),
        ];
        const candidates = [
            appHostCandidate(folders[0], 'AppHost.csproj'),
            appHostCandidate(folders[1], `${'p'.repeat(600)}.csproj`),
        ];
        const harness = new ProviderHarness({
            folders,
            candidatesFor: async folder => [candidates[folder.index]],
        });

        try {
            await harness.provider.refresh();

            assert.deepStrictEqual(harness.definitions(), []);
        }
        finally {
            harness.dispose();
        }
    });

    test('rejects a collision suffix that would exceed the label bound instead of truncating', async () => {
        const maximumLabelLength = 512;
        const fixedLabel = 'Aspire (: AppHost.csproj)';
        const folderName = 'r'.repeat(maximumLabelLength - fixedLabel.length);
        const firstFolder = workspaceFolder(folderName, '/checkout/one', 0);
        const secondFolder = workspaceFolder(folderName, '/checkout/two', 1);
        const expectedLabel = `Aspire (${folderName}: AppHost.csproj)`;
        assert.strictEqual(expectedLabel.length, maximumLabelLength);
        const harness = new ProviderHarness({
            folders: [firstFolder, secondFolder],
            candidatesFor: async folder => [appHostCandidate(folder, 'AppHost.csproj')],
        });

        try {
            await harness.provider.refresh();

            assert.deepStrictEqual(
                harness.definitions().map(definition => definition.label),
                [expectedLabel]);
        }
        finally {
            harness.dispose();
        }
    });

    test('retains case-distinct canonical AppHost paths on Windows', async () => {
        const platformStub = sinon.stub(process, 'platform').value('win32');
        const folder = workspaceFolder('app', '/repo/app', 0);
        const nestedFolder = workspaceFolder('nested', '/repo/app', 1);
        const harness = new ProviderHarness({
            folders: [folder, nestedFolder],
            cliPathFor: () => '/repo/aspire',
            candidatesFor: async owner => [owner.index === 0
                ? appHostCandidate(folder, 'AppHost', 'AppHost.csproj')
                : appHostCandidate(folder, 'apphost', 'apphost.csproj')],
        });

        try {
            await harness.provider.refresh();

            assert.deepStrictEqual(harness.definitions().map(definition => definition.args), [
                ['agent', 'mcp', '--apphost', path.resolve(folder.uri.fsPath, 'AppHost', 'AppHost.csproj')],
                ['agent', 'mcp', '--apphost', path.resolve(folder.uri.fsPath, 'apphost', 'apphost.csproj')],
            ]);
        }
        finally {
            harness.dispose();
            platformStub.restore();
        }
    });

    // A pinned MCP server outlives the refresh that created it and is launched from whatever
    // working directory VS Code chooses, so a relative candidate must be anchored before it is
    // baked into the arguments.
    test('resolves relative AppHost candidate paths against the owning folder', async () => {
        const folder = workspaceFolder('app', '/repo/app', 0);
        const harness = new ProviderHarness({
            folders: [folder],
            candidatesFor: async () => [{ path: path.join('AppHost', 'AppHost.csproj'), language: 'csharp', status: 'buildable' }],
        });

        try {
            await harness.provider.refresh();

            assert.deepStrictEqual(harness.definitions().map(definition => ({
                label: definition.label,
                args: definition.args,
            })), [
                {
                    label: 'Aspire (app: AppHost/AppHost.csproj)',
                    args: ['agent', 'mcp', '--apphost', path.resolve(folder.uri.fsPath, 'AppHost', 'AppHost.csproj')],
                },
            ]);
        }
        finally {
            harness.dispose();
        }
    });

    test('keeps an existing label stable when a same-named folder introduces a collision', async () => {
        const firstFolder = workspaceFolder('repo', '/checkout/one/repo', 0);
        const secondFolder = workspaceFolder('repo', '/checkout/two/repo', 1);
        const folders = [firstFolder];
        const firstCandidate = appHostCandidate(firstFolder, 'AppHost.csproj');
        const secondCandidate = appHostCandidate(secondFolder, 'AppHost.csproj');
        const harness = new ProviderHarness({
            folders,
            cliPathFor: folder => path.join(folder.uri.fsPath, 'aspire'),
            candidatesFor: async folder => folder.index === 0 ? [firstCandidate] : [secondCandidate],
        });

        try {
            await harness.provider.refresh();
            const initialDefinition = harness.definitions()[0];
            assert.strictEqual(initialDefinition.label, 'Aspire (repo: AppHost.csproj)');

            folders.push(secondFolder);
            await harness.provider.refresh();
            const collidingDefinitions = harness.definitions();

            assert.strictEqual(collidingDefinitions.length, 2);
            assert.strictEqual(collidingDefinitions[0], initialDefinition);
            assert.strictEqual(collidingDefinitions[0].label, 'Aspire (repo: AppHost.csproj)');
            assert.match(collidingDefinitions[1].label, /^Aspire \(repo: AppHost\.csproj\) \[[a-z0-9]+\]$/);
            assert.deepStrictEqual(collidingDefinitions.map(definition => definition.args), [
                ['agent', 'mcp', '--apphost', path.resolve(firstCandidate.path)],
                ['agent', 'mcp', '--apphost', path.resolve(secondCandidate.path)],
            ]);

            folders.pop();
            await harness.provider.refresh();

            assert.deepStrictEqual(harness.definitions(), [initialDefinition]);
        }
        finally {
            harness.dispose();
        }
    });

    test('deduplicates selector aliases by canonical AppHost identity', async () => {
        const firstFolder = workspaceFolder('repo', '/checkout/repo', 0);
        const secondFolder = workspaceFolder('linked', '/checkout/linked', 1);
        const canonicalPath = path.resolve(firstFolder.uri.fsPath, 'AppHost.csproj');
        const firstCandidate = appHostCandidate(firstFolder, 'AppHost.csproj');
        const linkedCandidate = appHostCandidate(secondFolder, 'AppHost.csproj');
        const harness = new ProviderHarness({
            folders: [firstFolder, secondFolder],
            candidatesFor: async folder => folder.index === 0 ? [firstCandidate] : [linkedCandidate],
            canonicalPathFor: () => canonicalPath,
        });

        try {
            await harness.provider.refresh();

            assert.deepStrictEqual(harness.definitions().map(definition => ({
                label: definition.label,
                args: definition.args,
            })), [{
                label: 'Aspire (repo: AppHost.csproj)',
                args: ['agent', 'mcp', '--apphost', canonicalPath],
            }]);
        }
        finally {
            harness.dispose();
        }
    });

    test('rejects AppHost candidates whose canonical path escapes the workspace root', async () => {
        const folder = workspaceFolder('repo', '/checkout/repo', 0);
        const linkedCandidate = appHostCandidate(folder, 'linked/AppHost.csproj');
        const canonicalWorkspaceRoot = path.resolve('/canonical/repo');
        const canonicalExternalPath = path.resolve('/canonical/external/AppHost.csproj');
        const harness = new ProviderHarness({
            folders: [folder],
            candidatesFor: async () => [linkedCandidate],
            canonicalPathFor: appHostPath => appHostPath === path.resolve(folder.uri.fsPath)
                ? canonicalWorkspaceRoot
                : canonicalExternalPath,
        });

        try {
            await harness.provider.refresh();

            assert.deepStrictEqual(harness.definitions(), []);
        }
        finally {
            harness.dispose();
        }
    });

    test('accepts a physical AppHost candidate under an aliased workspace root', async () => {
        const folder = workspaceFolder('repo', '/checkout/repo-alias', 0);
        const canonicalWorkspaceRoot = path.resolve('/canonical/repo');
        const canonicalAppHostPath = path.join(canonicalWorkspaceRoot, 'AppHost.csproj');
        const candidate: CandidateAppHostDisplayInfo = {
            path: canonicalAppHostPath,
            language: 'csharp',
            status: 'buildable',
        };
        const harness = new ProviderHarness({
            folders: [folder],
            candidatesFor: async () => [candidate],
            canonicalPathFor: appHostPath =>
                appHostPath === path.resolve(folder.uri.fsPath)
                    ? canonicalWorkspaceRoot
                    : canonicalAppHostPath,
        });

        try {
            await harness.provider.refresh();

            assert.deepStrictEqual(harness.definitions().map(definition => ({
                label: definition.label,
                args: definition.args,
            })), [{
                label: 'Aspire (repo: AppHost.csproj)',
                args: ['agent', 'mcp', '--apphost', canonicalAppHostPath],
            }]);
        }
        finally {
            harness.dispose();
        }
    });

    test('does not publish a refresh that was in flight when the provider was disposed', async () => {
        const folder = workspaceFolder('app', '/repo/app', 0);
        const candidate = appHostCandidate(folder, 'AppHost.csproj');
        let startDiscovery: (() => void) | undefined;
        let completeDiscovery: ((candidates: CandidateAppHostDisplayInfo[]) => void) | undefined;
        // Wait on discovery actually starting rather than on elapsed time: the refresh reaches it
        // only after the CLI and capability gates resolve.
        const discoveryStarted = new Promise<void>(resolve => startDiscovery = resolve);
        const discoveryResult = new Promise<CandidateAppHostDisplayInfo[]>(resolve => completeDiscovery = resolve);
        const harness = new ProviderHarness({
            folders: [folder],
            candidatesFor: () => {
                startDiscovery!();
                return discoveryResult;
            },
        });
        let changeCount = 0;
        const subscription = harness.provider.onDidChangeMcpServerDefinitions(() => changeCount++);

        try {
            const pendingRefresh = harness.provider.refresh();
            await discoveryStarted;
            harness.provider.dispose();
            completeDiscovery!([candidate]);
            await pendingRefresh;

            assert.deepStrictEqual(harness.definitions(), []);
            assert.strictEqual(changeCount, 0, 'a disposed provider must not publish or announce definitions');
        }
        finally {
            subscription.dispose();
            harness.dispose();
        }
    });

    test('does not register definitions when the CLI omits the agent MCP capability', async () => {
        const folder = workspaceFolder('app', '/repo/app', 0);
        const harness = new ProviderHarness({
            folders: [folder],
            capabilityFor: () => 'unsupported',
            candidatesFor: async () => [appHostCandidate(folder, 'AppHost.csproj')],
        });

        try {
            await harness.provider.refresh();

            assert.deepStrictEqual(harness.definitions(), []);
            assert.ok(harness.discoverStub.notCalled, 'discovery must not run for a CLI without the capability');
            assert.strictEqual(harness.capabilityStub.firstCall.args[0], agentMcpCapability);
        }
        finally {
            harness.dispose();
        }
    });

    test('does not register definitions when the capability probe cannot complete', async () => {
        const folder = workspaceFolder('app', '/repo/app', 0);
        const harness = new ProviderHarness({
            folders: [folder],
            capabilityFor: () => 'unavailable',
            candidatesFor: async () => [appHostCandidate(folder, 'AppHost.csproj')],
        });

        try {
            await harness.provider.refresh();

            assert.deepStrictEqual(harness.definitions(), []);
        }
        finally {
            harness.dispose();
        }
    });

    test('does not register definitions when AppHost discovery fails', async () => {
        const folder = workspaceFolder('app', '/repo/app', 0);
        const harness = new ProviderHarness({
            folders: [folder],
            candidatesFor: async () => {
                throw new Error('discovery failed');
            },
        });

        try {
            await harness.provider.refresh();

            assert.deepStrictEqual(harness.definitions(), []);
        }
        finally {
            harness.dispose();
        }
    });

    // A rejecting gate must not propagate out of `Promise.all` into an unhandled rejection that
    // leaves the previously published servers running against a CLI that can no longer be probed.
    test('drops stale definitions when CLI resolution rejects', async () => {
        const folder = workspaceFolder('app', '/repo/app', 0);
        const candidate = appHostCandidate(folder, 'AppHost.csproj');
        let resolveError: Error | undefined;
        const harness = new ProviderHarness({
            folders: [folder],
            resolveErrorFor: () => resolveError,
            candidatesFor: async () => [candidate],
        });

        try {
            await harness.provider.refresh();
            assert.strictEqual(harness.definitions().length, 1);

            resolveError = new Error('cli resolution failed');
            await harness.provider.refresh();

            assert.deepStrictEqual(harness.definitions(), [], 'a failed gate must fail closed rather than keep stale servers');
        }
        finally {
            harness.dispose();
        }
    });

    test('drops stale definitions when the capability probe rejects', async () => {
        const folder = workspaceFolder('app', '/repo/app', 0);
        const candidate = appHostCandidate(folder, 'AppHost.csproj');
        let capabilityError: Error | undefined;
        const harness = new ProviderHarness({
            folders: [folder],
            capabilityErrorFor: () => capabilityError,
            candidatesFor: async () => [candidate],
        });

        try {
            await harness.provider.refresh();
            assert.strictEqual(harness.definitions().length, 1);

            capabilityError = new Error('config info failed');
            await harness.provider.refresh();

            assert.deepStrictEqual(harness.definitions(), []);
        }
        finally {
            harness.dispose();
        }
    });

    test('keeps registering healthy folders when another folder fails', async () => {
        const folderA = workspaceFolder('a', '/repo/a', 0);
        const folderB = workspaceFolder('b', '/repo/b', 1);
        const candidateA = appHostCandidate(folderA, 'AppHost.csproj');
        const candidateB = appHostCandidate(folderB, 'AppHost.csproj');
        const harness = new ProviderHarness({
            folders: [folderA, folderB],
            cliPathFor: folder => path.join(folder.uri.fsPath, 'aspire'),
            capabilityErrorFor: folder => folder.index === 0 ? new Error('config info failed') : undefined,
            candidatesFor: async folder => folder.index === 0 ? [candidateA] : [candidateB],
        });

        try {
            await harness.provider.refresh();

            assert.deepStrictEqual(harness.definitions().map(definition => definition.args), [
                ['agent', 'mcp', '--apphost', path.resolve(candidateB.path)],
            ]);
        }
        finally {
            harness.dispose();
        }
    });

    test('publishes an empty set when a refresh fails outside per-folder work', async () => {
        const folder = workspaceFolder('app', '/repo/app', 0);
        const candidate = appHostCandidate(folder, 'AppHost.csproj');
        const harness = new ProviderHarness({
            folders: [folder],
            candidatesFor: async () => [candidate],
        });

        try {
            await harness.provider.refresh();
            assert.strictEqual(harness.definitions().length, 1);

            harness.breakWorkspaceTrust();
            await harness.provider.refresh();

            assert.deepStrictEqual(harness.definitions(), []);
        }
        finally {
            harness.dispose();
        }
    });

    // A pinned path that cannot be turned into a Windows shim launch must not take the whole
    // refresh - and therefore every other AppHost's registration - down with it.
    test('skips only the AppHost whose Windows shim launch cannot be constructed', async () => {
        const platformStub = sinon.stub(process, 'platform').value('win32');
        const originalComSpec = process.env.ComSpec;
        process.env.ComSpec = 'C:\\Windows\\System32\\cmd.exe';
        const folder = workspaceFolder('app', '/repo/app', 0);
        const otherFolder = workspaceFolder('other', '/repo/other', 1);
        // cmd.exe expands `%NAME%` before a batch shim sees its arguments and quoting cannot make
        // it literal, so this pin has no safe launch while the sibling pin does.
        const rejected = appHostCandidate(folder, '%NAME%', 'AppHost.csproj');
        const launchable = appHostCandidate(otherFolder, 'ok', 'AppHost.csproj');
        const harness = new ProviderHarness({
            folders: [folder, otherFolder],
            cliPathFor: () => 'C:\\tools\\aspire.cmd',
            candidatesFor: async owner => owner.index === 0 ? [rejected] : [launchable],
        });

        try {
            await harness.provider.refresh();

            assert.deepStrictEqual(harness.definitions().map(definition => definition.args), [
                ['agent', 'mcp', '--apphost', path.resolve(launchable.path)],
            ]);
        }
        finally {
            harness.dispose();
            platformStub.restore();

            if (originalComSpec === undefined) {
                delete process.env.ComSpec;
            }
            else {
                process.env.ComSpec = originalComSpec;
            }
        }
    });

    test('does not register definitions when the CLI is unavailable', async () => {
        const folder = workspaceFolder('app', '/repo/app', 0);
        const harness = new ProviderHarness({
            folders: [folder],
            cliPathFor: () => undefined,
            candidatesFor: async () => [appHostCandidate(folder, 'AppHost.csproj')],
        });

        try {
            await harness.provider.refresh();

            assert.deepStrictEqual(harness.definitions(), []);
            assert.ok(harness.capabilityStub.notCalled);
        }
        finally {
            harness.dispose();
        }
    });

    test('does not register definitions in an untrusted workspace', async () => {
        const folder = workspaceFolder('app', '/repo/app', 0);
        const harness = new ProviderHarness({
            folders: [folder],
            trusted: false,
            candidatesFor: async () => [appHostCandidate(folder, 'AppHost.csproj')],
        });

        try {
            await harness.provider.refresh();

            assert.deepStrictEqual(harness.definitions(), []);
            assert.ok(harness.resolveStub.notCalled);
        }
        finally {
            harness.dispose();
        }
    });

    test('registers definitions when the registration setting has no explicit value', async () => {
        const folder = workspaceFolder('app', '/repo/app', 0);
        const candidate = appHostCandidate(folder, 'AppHost.csproj');
        const harness = new ProviderHarness({
            folders: [folder],
            inspectFor: () => ({}),
            candidatesFor: async () => [candidate],
        });

        try {
            await harness.provider.refresh();

            assert.deepStrictEqual(harness.definitions().map(definition => definition.args), [
                ['agent', 'mcp', '--apphost', path.resolve(candidate.path)],
            ]);
        }
        finally {
            harness.dispose();
        }
    });

    test('registers definitions when the registration setting is explicitly enabled', async () => {
        const folder = workspaceFolder('app', '/repo/app', 0);
        const candidate = appHostCandidate(folder, 'AppHost.csproj');
        const harness = new ProviderHarness({
            folders: [folder],
            inspectFor: () => ({ globalValue: true }),
            candidatesFor: async () => [candidate],
        });

        try {
            await harness.provider.refresh();

            assert.deepStrictEqual(harness.definitions().map(definition => definition.args), [
                ['agent', 'mcp', '--apphost', path.resolve(candidate.path)],
            ]);
        }
        finally {
            harness.dispose();
        }
    });

    test('does not register definitions when the registration setting is explicitly disabled', async () => {
        const folder = workspaceFolder('app', '/repo/app', 0);
        const harness = new ProviderHarness({
            folders: [folder],
            inspectFor: () => ({ globalValue: false }),
            candidatesFor: async () => [appHostCandidate(folder, 'AppHost.csproj')],
        });

        try {
            await harness.provider.refresh();

            assert.deepStrictEqual(harness.definitions(), []);
            assert.ok(harness.resolveStub.notCalled);
        }
        finally {
            harness.dispose();
        }
    });

    test('prefers a folder opt-out over an enabling workspace value', async () => {
        const folderA = workspaceFolder('a', '/repo/a', 0);
        const folderB = workspaceFolder('b', '/repo/b', 1);
        const candidateB = appHostCandidate(folderB, 'AppHost.csproj');
        const harness = new ProviderHarness({
            folders: [folderA, folderB],
            inspectFor: scope => scope?.toString() === folderA.uri.toString()
                ? { workspaceFolderValue: false, workspaceValue: true, globalValue: true }
                : { workspaceValue: true, globalValue: true },
            candidatesFor: async folder => folder.index === 0
                ? [appHostCandidate(folderA, 'AppHost.csproj')]
                : [candidateB],
        });

        try {
            await harness.provider.refresh();

            assert.deepStrictEqual(harness.definitions().map(definition => ({
                label: definition.label,
                args: definition.args,
            })), [
                { label: 'Aspire (b: AppHost.csproj)', args: ['agent', 'mcp', '--apphost', path.resolve(candidateB.path)] },
            ]);
        }
        finally {
            harness.dispose();
        }
    });

    test('prefers a workspace opt-out over an enabling global value', async () => {
        const folder = workspaceFolder('app', '/repo/app', 0);
        const harness = new ProviderHarness({
            folders: [folder],
            inspectFor: () => ({ workspaceValue: false, globalValue: true }),
            candidatesFor: async () => [appHostCandidate(folder, 'AppHost.csproj')],
        });

        try {
            await harness.provider.refresh();

            assert.deepStrictEqual(harness.definitions(), []);
        }
        finally {
            harness.dispose();
        }
    });

    test('keeps the selected AppHost definition stable when discovery adds and removes AppHosts', async () => {
        const folder = workspaceFolder('app', '/repo/app', 0);
        const selected = { ...appHostCandidate(folder, 'kept', 'AppHost.csproj'), selected: true };
        let candidates = [selected, appHostCandidate(folder, 'removed', 'AppHost.csproj')];
        const harness = new ProviderHarness({
            folders: [folder],
            candidatesFor: async () => candidates,
        });

        try {
            await harness.provider.refresh();
            const [initialDefinition] = harness.definitions();

            candidates = [selected, appHostCandidate(folder, 'zadded', 'AppHost.csproj')];
            await harness.provider.refresh();
            const updatedDefinitions = harness.definitions();

            assert.strictEqual(updatedDefinitions.length, 1);
            assert.strictEqual(updatedDefinitions[0], initialDefinition, 'an unchanged selection must keep its pinned definition');
        }
        finally {
            harness.dispose();
        }
    });

    test('switches between pinned and unpinned definitions as the AppHost choice becomes ambiguous', async () => {
        const folder = workspaceFolder('app', '/repo/app', 0);
        const first = appHostCandidate(folder, 'first', 'AppHost.csproj');
        const second = appHostCandidate(folder, 'second', 'AppHost.csproj');
        let candidates = [first];
        const harness = new ProviderHarness({
            folders: [folder],
            candidatesFor: async () => candidates,
        });

        try {
            await harness.provider.refresh();
            assert.deepStrictEqual(harness.definitions().map(definition => definition.args), [
                ['agent', 'mcp', '--apphost', path.resolve(first.path)],
            ]);

            candidates = [first, second];
            await harness.provider.refresh();
            assert.deepStrictEqual(harness.definitions().map(definition => definition.args), [['agent', 'mcp']]);

            candidates = [first, { ...second, selected: true }];
            await harness.provider.refresh();
            assert.deepStrictEqual(harness.definitions().map(definition => definition.args), [
                ['agent', 'mcp', '--apphost', path.resolve(second.path)],
            ]);
        }
        finally {
            harness.dispose();
        }
    });

    test('fires a change event only when the pinned definition set changes', async () => {
        const folder = workspaceFolder('app', '/repo/app', 0);
        const candidate = appHostCandidate(folder, 'AppHost.csproj');
        let candidates = [candidate];
        const harness = new ProviderHarness({
            folders: [folder],
            candidatesFor: async () => candidates,
        });
        let changeCount = 0;
        const subscription = harness.provider.onDidChangeMcpServerDefinitions(() => changeCount++);

        try {
            await harness.provider.refresh();
            assert.strictEqual(changeCount, 1);

            await harness.provider.refresh();
            assert.strictEqual(changeCount, 1, 'an unchanged refresh must not restart MCP servers');

            candidates = [];
            await harness.provider.refresh();
            assert.strictEqual(changeCount, 2);
        }
        finally {
            subscription.dispose();
            harness.dispose();
        }
    });

    test('refreshes when AppHost discovery candidates change', () => {
        const folder = workspaceFolder('app', '/repo/app', 0);
        const harness = new ProviderHarness({ folders: [folder] });
        const refresh = sinon.stub(harness.provider, 'refresh').resolves();

        try {
            harness.candidateChangeEmitter.fire(folder);

            assert.ok(refresh.calledOnce);
        }
        finally {
            harness.dispose();
        }
    });

    test('refreshes when the registration setting changes', () => {
        const harness = new ProviderHarness({ folders: [workspaceFolder('app', '/repo/app', 0)] });
        const refresh = sinon.stub(harness.provider, 'refresh').resolves();

        try {
            harness.configChangeHandler!({
                affectsConfiguration: section => section === 'aspire.registerMcpServerInWorkspace',
            });

            assert.ok(refresh.calledOnce);
        }
        finally {
            harness.dispose();
        }
    });

    test('refreshes when the configured CLI executable path changes', () => {
        const harness = new ProviderHarness({ folders: [workspaceFolder('app', '/repo/app', 0)] });
        const refresh = sinon.stub(harness.provider, 'refresh').resolves();

        try {
            harness.configChangeHandler!({
                affectsConfiguration: section => section === 'aspire.aspireCliExecutablePath',
            });

            assert.ok(refresh.calledOnce);
        }
        finally {
            harness.dispose();
        }
    });

    test('refreshes when workspace folders change', () => {
        const harness = new ProviderHarness({ folders: [workspaceFolder('app', '/repo/app', 0)] });
        const refresh = sinon.stub(harness.provider, 'refresh').resolves();

        try {
            harness.workspaceFolderChangeHandler!();

            assert.ok(refresh.calledOnce);
        }
        finally {
            harness.dispose();
        }
    });

    test('refreshes when workspace trust is granted', () => {
        const harness = new ProviderHarness({ folders: [workspaceFolder('app', '/repo/app', 0)] });
        const refresh = sinon.stub(harness.provider, 'refresh').resolves();

        try {
            harness.trustGrantHandler!();

            assert.ok(refresh.calledOnce);
        }
        finally {
            harness.dispose();
        }
    });

    test('refreshes when CLI path forwarding changes', () => {
        const harness = new ProviderHarness({ folders: [workspaceFolder('app', '/repo/app', 0)] });
        const refresh = sinon.stub(harness.provider, 'refresh').resolves();

        try {
            harness.forwardingEmitter.fire({ kind: 'window' });

            assert.ok(refresh.calledOnce);
        }
        finally {
            harness.dispose();
        }
    });

    test('coalesces refresh bursts into one follow-up with the latest result', async () => {
        const folder = workspaceFolder('app', '/repo/app', 0);
        const candidate = appHostCandidate(folder, 'AppHost.csproj');
        let completeOlderDiscovery: ((candidates: CandidateAppHostDisplayInfo[]) => void) | undefined;
        let markOlderDiscoveryStarted: (() => void) | undefined;
        const olderDiscoveryStarted = new Promise<void>(resolve => markOlderDiscoveryStarted = resolve);
        let discoveryCall = 0;
        const harness = new ProviderHarness({
            folders: [folder],
            candidatesFor: () => {
                discoveryCall++;
                if (discoveryCall === 1) {
                    markOlderDiscoveryStarted!();
                    return new Promise<CandidateAppHostDisplayInfo[]>(resolve => completeOlderDiscovery = resolve);
                }

                return Promise.resolve([]);
            },
        });

        try {
            const olderRefresh = harness.provider.refresh();
            await olderDiscoveryStarted;
            const newerRefreshes = Array.from({ length: 10 }, () => harness.provider.refresh());

            completeOlderDiscovery!([candidate]);
            await Promise.all([olderRefresh, ...newerRefreshes]);

            assert.strictEqual(discoveryCall, 2, 'a burst must produce only one follow-up refresh');
            assert.deepStrictEqual(harness.definitions(), [], 'the follow-up result must win');
        }
        finally {
            harness.dispose();
        }
    });
});

suite('AspireMcpServerDefinitionProvider CLI rejection tests', () => {
    test('refreshes when CLI resolution rejects a configured path', async () => {
        cliPath.resetRejectedConfiguredCliPathForForwarding();
        const candidateChangeEmitter = new vscode.EventEmitter<vscode.WorkspaceFolder>();
        const provider = new AspireMcpServerDefinitionProvider({
            appHostDiscovery: { discover: async () => [], onDidChangeCandidates: candidateChangeEmitter.event },
            capabilityProbe: { getCapabilityStatus: async () => 'supported' },
        });
        const refresh = sinon.stub(provider, 'refresh').resolves();

        try {
            await cliPath.resolveCliPath({
                getConfiguredPath: () => '/invalid/aspire',
                getWorkspaceFolders: () => [],
                getDefaultPaths: () => [],
                isConfiguredPathAutoConfigured: () => false,
                findOnPath: async () => 'aspire',
                findAtDefaultPath: async () => undefined,
                tryExecute: async () => false,
                getExecutableCandidates: (candidate: string) => [candidate],
                setConfiguredPath: async () => { },
                updateResolvedPathForForwarding: () => { },
            });

            assert.ok(refresh.called, 'MCP definitions should refresh when another consumer rejects the configured CLI');
        }
        finally {
            provider.dispose();
            candidateChangeEmitter.dispose();
            cliPath.resetRejectedConfiguredCliPathForForwarding();
        }
    });
});

// The suites above hand the provider a candidate list. These run the real discovery service over
// `aspire ls` output and an on-disk aspire.config.json, because the number of servers VS Code
// launches depends on how discovery marks the selected AppHost reaching the provider intact.
suite('AspireMcpServerDefinitionProvider discovery integration tests', () => {
    // Matches the candidate count reported in https://github.com/microsoft/aspire/issues/22486.
    const appHostCount = 217;
    let sandbox: sinon.SinonSandbox;
    let workspaceRoot: string;
    let folder: vscode.WorkspaceFolder;
    let workspaceFolders: vscode.WorkspaceFolder[];
    let appHostPaths: string[];
    let discovery: AppHostDiscoveryService;
    let provider: AspireMcpServerDefinitionProvider;
    // AppHost config files below the workspace root, in the order the file search returns them.
    let nestedConfigPaths: string[];

    setup(async () => {
        sandbox = sinon.createSandbox();
        nestedConfigPaths = [];
        workspaceRoot = await fs.promises.realpath(await fs.promises.mkdtemp(path.join(os.tmpdir(), 'aspire-mcp-discovery-')));
        folder = workspaceFolder('repo', workspaceRoot, 0);
        appHostPaths = Array.from({ length: appHostCount }, (_, index) =>
            path.join(workspaceRoot, `app${String(index).padStart(3, '0')}`, 'AppHost.csproj'));
        await Promise.all(appHostPaths.map(async appHostPath => {
            await fs.promises.mkdir(path.dirname(appHostPath), { recursive: true });
            await fs.promises.writeFile(appHostPath, '<Project />');
        }));

        workspaceFolders = [folder];
        sandbox.stub(vscode.workspace, 'workspaceFolders').value(workspaceFolders);
        sandbox.stub(vscode.workspace, 'findFiles').callsFake(async include => {
            const pattern = (include as vscode.RelativePattern).pattern;
            const configPath = path.join(workspaceRoot, 'aspire.config.json');
            return pattern === '**/aspire.config.json'
                ? [...nestedConfigPaths, configPath].filter(candidate => fs.existsSync(candidate)).map(candidate => vscode.Uri.file(candidate))
                : [];
        });
        // Real watchers on a temp directory deliver events on their own schedule. Tests drive
        // refreshes explicitly so each assertion observes a known workspace state.
        sandbox.stub(vscode.workspace, 'createFileSystemWatcher').callsFake(() => ({
            onDidCreate: () => ({ dispose: () => { } }),
            onDidChange: () => ({ dispose: () => { } }),
            onDidDelete: () => ({ dispose: () => { } }),
            dispose: () => { },
        } as unknown as vscode.FileSystemWatcher));
        sandbox.stub(ConfigInfoProvider.prototype, 'getConfigInfo').resolves({
            capabilities: [lsJsonStreamCapability],
        } as unknown as Awaited<ReturnType<ConfigInfoProvider['getConfigInfo']>>);
        sandbox.stub(cliProcess, 'spawnCliProcess').callsFake((_terminalProvider, _command, _args, options) => {
            for (const appHostPath of appHostPaths) {
                options?.lineCallback?.(JSON.stringify({ path: appHostPath, language: 'csharp', status: 'buildable' }));
            }
            options?.exitCallback?.(0);
            return { kill: () => true } as unknown as ReturnType<typeof cliProcess.spawnCliProcess>;
        });

        discovery = new AppHostDiscoveryService({
            getAspireCliExecutablePath: async () => 'aspire',
        } as unknown as AspireTerminalProvider);
        provider = new AspireMcpServerDefinitionProvider({
            // Force a rescan on every refresh: the stubbed watchers never invalidate the cache.
            appHostDiscovery: {
                discover: workspace => discovery.discover(workspace, true),
                onDidChangeCandidates: discovery.onDidChangeCandidates,
            },
            capabilityProbe: { getCapabilityStatus: async () => 'supported' },
        }, {
            resolve: async () => ({ available: true, cliPath: path.join(workspaceRoot, 'aspire'), source: 'configured' }),
            onDidChangeForwarding: () => ({ dispose: () => { } }),
        } as unknown as cliPath.CliPathResolver);
    });

    teardown(async () => {
        provider?.dispose();
        discovery?.dispose();
        sandbox.restore();
        await removeDirectorySafely(workspaceRoot);
    });

    const definitionArgs = () => (provider.provideMcpServerDefinitions(new vscode.CancellationTokenSource().token) as vscode.McpStdioServerDefinition[])
        .map(definition => definition.args);

    const writeConfig = async (directory: string, appHostPath: string) => {
        const configPath = path.join(directory, 'aspire.config.json');
        await fs.promises.writeFile(configPath, JSON.stringify({
            appHost: { path: path.relative(directory, appHostPath).split(path.sep).join('/') },
        }));
        return configPath;
    };

    const writeNestedConfig = async (appHostPath: string) =>
        nestedConfigPaths.push(await writeConfig(path.dirname(appHostPath), appHostPath));

    // Without a root config, discovery marks whichever nested config the file search returns first.
    // Pinning that would target an arbitrary AppHost that changes with the search order.
    test('stays unpinned when nested configs name different AppHosts, in any search order', async () => {
        await writeNestedConfig(appHostPaths[3]);
        await writeNestedConfig(appHostPaths[7]);

        await provider.refresh();
        assert.deepStrictEqual(definitionArgs(), [['agent', 'mcp']]);

        nestedConfigPaths.reverse();
        await provider.refresh();
        assert.deepStrictEqual(definitionArgs(), [['agent', 'mcp']]);
    });

    test('pins the AppHost named by the only nested config', async () => {
        await writeNestedConfig(appHostPaths[7]);

        await provider.refresh();

        assert.deepStrictEqual(definitionArgs(), [['agent', 'mcp', '--apphost', appHostPaths[7]]]);
    });

    test('prefers the root config over nested configs returned before it', async () => {
        await writeNestedConfig(appHostPaths[3]);
        await writeNestedConfig(appHostPaths[7]);
        await writeConfig(workspaceRoot, appHostPaths[100]);
        await provider.refresh();

        assert.deepStrictEqual(definitionArgs(), [['agent', 'mcp', '--apphost', appHostPaths[100]]]);
    });

    test('honors a legacy root settings file over nested configs', async () => {
        await writeNestedConfig(appHostPaths[3]);
        await writeNestedConfig(appHostPaths[7]);
        const settingsDirectory = path.join(workspaceRoot, '.aspire');
        await fs.promises.mkdir(settingsDirectory);
        await fs.promises.writeFile(path.join(settingsDirectory, 'settings.json'), JSON.stringify({
            appHostPath: path.relative(settingsDirectory, appHostPaths[100]).split(path.sep).join('/'),
        }));

        await provider.refresh();

        assert.deepStrictEqual(definitionArgs(), [['agent', 'mcp', '--apphost', appHostPaths[100]]]);
    });

    test('stays unpinned rather than using a nested config when the root config names a missing AppHost', async () => {
        await writeNestedConfig(appHostPaths[3]);
        await writeConfig(workspaceRoot, path.join(workspaceRoot, 'missing', 'AppHost.csproj'));

        await provider.refresh();

        assert.deepStrictEqual(definitionArgs(), [['agent', 'mcp']]);
    });

    const writeRootFile = async (segments: string[], contents: string) => {
        const filePath = path.join(workspaceRoot, ...segments);
        await fs.promises.mkdir(path.dirname(filePath), { recursive: true });
        await fs.promises.writeFile(filePath, contents);
    };

    const writeLegacySettings = (appHostPath: string) => writeRootFile(['.aspire', 'settings.json'], JSON.stringify({
        appHostPath: path.relative(path.join(workspaceRoot, '.aspire'), appHostPath).split(path.sep).join('/'),
    }));

    test('accepts comments, trailing commas, and a byte order mark in the root config', async () => {
        const relativePath = path.relative(workspaceRoot, appHostPaths[100]).split(path.sep).join('/');
        await writeRootFile(['aspire.config.json'], `\uFEFF{\n  // selected\n  "appHost": { "path": "${relativePath}", },\n}`);

        await provider.refresh();

        assert.deepStrictEqual(definitionArgs(), [['agent', 'mcp', '--apphost', appHostPaths[100]]]);
    });

    test('stays unpinned rather than using legacy settings when the root config is malformed', async () => {
        await writeRootFile(['aspire.config.json'], '{ "appHost": ');
        await writeLegacySettings(appHostPaths[100]);

        await provider.refresh();

        assert.deepStrictEqual(definitionArgs(), [['agent', 'mcp']]);
    });

    test('uses legacy settings when the root config names no AppHost', async () => {
        await writeRootFile(['aspire.config.json'], '{ "channel": "stable" }');
        await writeLegacySettings(appHostPaths[100]);

        await provider.refresh();

        assert.deepStrictEqual(definitionArgs(), [['agent', 'mcp', '--apphost', appHostPaths[100]]]);
    });

    for (const [description, contents] of [
        ['has a trailing comma', '{ "appHostPath": "../app100/AppHost.csproj", }'],
        ['has a comment', '{ /* selected */ "appHostPath": "../app100/AppHost.csproj" }'],
        ['is not an object', '[]'],
    ]) {
        // The CLI rejects each of these, so nested configs must not supply a pin in their place.
        test(`stays unpinned when the legacy settings file ${description}`, async () => {
            await writeNestedConfig(appHostPaths[7]);
            await writeRootFile(['.aspire', 'settings.json'], contents);

            await provider.refresh();

            assert.deepStrictEqual(definitionArgs(), [['agent', 'mcp']]);
        });
    }

    for (const [description, contents] of [
        ['is an array', '[]'],
        ['has an AppHost that is not an object', '{ "appHost": "app100/AppHost.csproj" }'],
        ['has an AppHost path that is not a string', '{ "appHost": { "path": 100 } }'],
    ]) {
        test(`stays unpinned rather than using legacy settings when the root config ${description}`, async () => {
            await writeRootFile(['aspire.config.json'], contents);
            await writeLegacySettings(appHostPaths[100]);

            await provider.refresh();

            assert.deepStrictEqual(definitionArgs(), [['agent', 'mcp']]);
        });
    }

    for (const [description, contents] of [
        ['is null', 'null'],
        ['has a null AppHost', '{ "appHost": null }'],
        ['has a null AppHost path', '{ "appHost": { "path": null } }'],
    ]) {
        test(`uses legacy settings when the root config ${description}`, async () => {
            await writeRootFile(['aspire.config.json'], contents);
            await writeLegacySettings(appHostPaths[100]);

            await provider.refresh();

            assert.deepStrictEqual(definitionArgs(), [['agent', 'mcp', '--apphost', appHostPaths[100]]]);
        });
    }

    test('matches root config property names without regard to case', async () => {
        await writeRootFile(['aspire.config.json'], '{ "AppHost": { "Path": "app100/AppHost.csproj" } }');
        await writeLegacySettings(appHostPaths[7]);

        await provider.refresh();

        assert.deepStrictEqual(definitionArgs(), [['agent', 'mcp', '--apphost', appHostPaths[100]]]);
    });

    for (const [description, segments, contents] of [
        ['root config', ['aspire.config.json'], { appHost: { path: 'app100\\AppHost.csproj' } }],
        ['legacy settings file', ['.aspire', 'settings.json'], { appHostPath: '..\\app100\\AppHost.csproj' }],
    ] as const) {
        // Only macOS and Linux can fail this: Windows treats a backslash as a separator already.
        test(`accepts backslash separators in the ${description}`, async () => {
            await writeRootFile([...segments], JSON.stringify(contents));

            await provider.refresh();

            assert.deepStrictEqual(definitionArgs(), [['agent', 'mcp', '--apphost', appHostPaths[100]]]);
        });
    }

    test('accepts an absolute AppHost path in the root config', async () => {
        await writeRootFile(['aspire.config.json'], JSON.stringify({ appHost: { path: appHostPaths[100] } }));

        await provider.refresh();

        assert.deepStrictEqual(definitionArgs(), [['agent', 'mcp', '--apphost', appHostPaths[100]]]);
    });

    test('limits hung identity checks across folders and registers unpinned servers until they finish', async () => {
        await writeConfig(workspaceRoot, appHostPaths[100]);
        const secondRoot = path.dirname(appHostPaths[50]);
        await writeConfig(secondRoot, appHostPaths[50]);
        workspaceFolders.push(workspaceFolder('nested', secondRoot, 1));
        // Ignore case: on Windows the configured path carries the lowercase drive letter of
        // `Uri.fsPath`, while discovery reports the candidates as the CLI spelled them.
        const candidatePaths = new Set(appHostPaths.map(appHostPath => appHostPath.toLowerCase()));
        let release = () => { };
        const released = new Promise<void>(resolve => release = resolve);
        let startedBeforeRelease = 0;
        const stat = fs.promises.stat;
        sandbox.stub(fs.promises, 'stat').callsFake((async (filePath: fs.PathLike, options?: fs.StatOptions) => {
            if (candidatePaths.has(String(filePath).toLowerCase())) {
                startedBeforeRelease++;
                await released;
            }

            return await stat(filePath, options);
        }) as typeof fs.promises.stat);

        try {
            await provider.refresh();

            assert.deepStrictEqual(definitionArgs(), [['agent', 'mcp'], ['agent', 'mcp']]);
            assert.strictEqual(startedBeforeRelease, 2);
        }
        finally {
            // In-flight identity checks are shared process-wide, so none may stay pending.
            release();
        }

        // This refresh queues behind the released checks, so it also drains them.
        await provider.refresh();
        assert.deepStrictEqual(
            definitionArgs().map(args => args[3]).sort(),
            [appHostPaths[50], appHostPaths[100]].sort());
    });

    test('stays unpinned when the root config names an AppHost outside the workspace folder', async () => {
        const externalDirectory = await fs.promises.realpath(await fs.promises.mkdtemp(path.join(os.tmpdir(), 'aspire-mcp-external-')));
        try {
            const externalAppHostPath = path.join(externalDirectory, 'AppHost.csproj');
            await fs.promises.writeFile(externalAppHostPath, '<Project />');
            await writeConfig(workspaceRoot, externalAppHostPath);
            // Discovery reports a configured AppHost even when it lives outside the folder.
            appHostPaths.push(externalAppHostPath);

            await provider.refresh();

            assert.deepStrictEqual(definitionArgs(), [['agent', 'mcp']]);
        }
        finally {
            await removeDirectorySafely(externalDirectory);
        }
    });

    test('publishes a single unpinned server for a workspace with hundreds of AppHosts', async () => {
        await provider.refresh();

        assert.deepStrictEqual(definitionArgs(), [['agent', 'mcp']]);
    });

    test('follows the AppHost selected in aspire.config.json without growing the server set', async () => {
        const configPath = path.join(workspaceRoot, 'aspire.config.json');
        const select = (appHostPath: string) => fs.promises.writeFile(configPath, JSON.stringify({
            appHost: { path: path.relative(workspaceRoot, appHostPath).split(path.sep).join('/') },
        }));

        await select(appHostPaths[5]);
        await provider.refresh();
        assert.deepStrictEqual(definitionArgs(), [['agent', 'mcp', '--apphost', appHostPaths[5]]]);

        await select(appHostPaths[200]);
        await provider.refresh();
        assert.deepStrictEqual(definitionArgs(), [['agent', 'mcp', '--apphost', appHostPaths[200]]]);

        await fs.promises.rm(configPath);
        await provider.refresh();
        assert.deepStrictEqual(definitionArgs(), [['agent', 'mcp']]);
    });
});
