import * as fs from 'fs';
import * as path from 'path';
import * as vscode from 'vscode';
import { CliPathResolver, cliPathResolver } from '../utils/cliPath';
import { workspaceFolderCliPathTarget } from '../utils/cliPathVariables';
import { extensionLogOutputChannel } from '../utils/logging';
import { canVsCodeQuoteCommandShimLaunch, getCmdShimSpawnCommandWithoutVerbatimArguments, shouldWrapWithCmd } from '../utils/cmdShim';
import { getRegisterMcpServerInWorkspaceOverride, registerMcpServerInWorkspaceSetting } from '../utils/settings';
import { ASPIRE_CLI_PATH_ENV_VAR, getForwardableResolvedAspireCliPath, ResolvedCliPathDependencies } from '../utils/cliPathEnvironment';
import { agentMcpCapability, agentMcpDiscoveryCapability } from '../types/configInfo';
import type { CapabilityStatus } from '../types/configInfo';
import type { ConfigInfoOptions } from '../utils/configInfoProvider';
import type { CandidateAppHostDisplayInfo } from '../utils/appHostCandidateTypes';
import { findWorkspaceDefaultCandidate, isBuildableAppHostCandidate } from '../utils/appHostCandidateSelection';
import { isCapturedAppHostPathWithinDirectory } from '../utils/appHostIdentity';
import { findConfiguredAppHostPaths } from '../utils/appHostProjectFiles';
import { aspireConfigFileName, readJsonFile, readStrictJsonFile } from '../utils/cliTypes';
import { FileSystemEntryDescriptor, FileSystemEntryDescriptorIndex, getFileSystemEntryDescriptorAsync, isSameFileSystemEntryDescriptor } from '../utils/paths/fileSystemIdentity';
import { isSafeModelFacingIdentity } from '../utils/modelFacingIdentity';

const mcpServerLabel = 'Aspire';
const mcpServerArgs = ['agent', 'mcp'];
const appHostOption = '--apphost';
const aspireCliExecutablePathSetting = 'aspire.aspireCliExecutablePath';
const appHostCanonicalizationTimeoutMs = 5000;
const appHostIdentityTimeoutMs = 5000;
// Half of libuv's default thread pool of four, which every file system call in the extension host
// shares. Stats that hang on an unreachable drive hold their thread until the operating system gives
// up, so the limit applies across all folders and refreshes to leave threads for other work.
const appHostIdentityConcurrency = 2;
const maxMcpServerLabelLength = 512;
const inFlightAppHostCanonicalizations = new Map<string, Promise<string>>();
const inFlightAppHostIdentities = new Map<string, Promise<FileSystemEntryDescriptor>>();
const limitAppHostIdentityChecks = createConcurrencyLimiter(appHostIdentityConcurrency);

export interface AspireMcpServerDefinitionOptions {
    label?: string;
    cwd?: vscode.Uri;
    deps?: ResolvedCliPathDependencies;
}

/**
 * Builds the stdio definition VS Code uses to launch `aspire agent mcp`, pinned to one AppHost
 * when `appHostPath` is provided. Without it the server starts unpinned and the client chooses an
 * AppHost with the `select_apphost` tool.
 *
 * A pinned AppHost path is baked into the arguments when the definition is created so a running MCP
 * server keeps serving the AppHost it was registered for, even if discovery later reports a
 * different candidate set.
 *
 * Supported VS Code versions resolve the executable, quote a token only when it contains
 * whitespace, and hand the joined string to `cmd.exe` with verbatim arguments. See:
 * https://github.com/microsoft/vscode/blob/1.102.3/src/vs/workbench/api/node/extHostMcpNode.ts#L141-L167
 *
 * That handles a spaced AppHost path correctly, so a command shim is launched directly whenever
 * every token survives that quoting. Only the remaining case - a metacharacter in a token with no
 * whitespace, which VS Code leaves unquoted - is routed through cmd.exe so the metacharacter stays
 * literal. Routing everything through the wrapper is not an option: cmd.exe strips carets before a
 * batch shim splits `%1`, so the wrapper cannot carry a spaced argument.
 *
 * @throws When the pinned launch has no safe Windows representation. Callers registering many
 * AppHosts must contain this per AppHost so one unrepresentable path cannot block the others.
 */
export function createAspireMcpServerDefinition(
    cliPath: string,
    appHostPath: string | undefined,
    options: AspireMcpServerDefinitionOptions = {},
): vscode.McpStdioServerDefinition {
    const label = options.label ?? mcpServerLabel;
    // `aspire agent mcp` can build an AppHost, and that build inherits this environment. An
    // unbundled framework-dependent CLI path makes MSBuild's ResolveAspireCliBundle bind bundle
    // assets to a CLI that has no bundle layout (ASPIRE009), so it must not be forwarded. Every
    // other AspireCliPath producer applies the same guard. VS Code overlays this map on the parent
    // environment, so null is required to remove an ambient value and restore PATH probing.
    const forwardableCliPath = options.deps === undefined
        ? getForwardableResolvedAspireCliPath(cliPath)
        : getForwardableResolvedAspireCliPath(cliPath, options.deps);
    const env = { [ASPIRE_CLI_PATH_ENV_VAR]: forwardableCliPath ?? null };
    const args = appHostPath === undefined
        ? [...mcpServerArgs]
        : [...mcpServerArgs, appHostOption, appHostPath];
    let definition: vscode.McpStdioServerDefinition;
    if (!shouldWrapWithCmd(cliPath) || canVsCodeQuoteCommandShimLaunch(cliPath, args)) {
        definition = new vscode.McpStdioServerDefinition(label, cliPath, args, env);
    }
    else {
        const { command, args: shimArgs } = getCmdShimSpawnCommandWithoutVerbatimArguments(cliPath, args);
        definition = new vscode.McpStdioServerDefinition(label, command, shimArgs, env);
    }
    definition.cwd = options.cwd;
    return definition;
}

/**
 * The AppHost discovery surface the MCP provider depends on. {@link AppHostDiscoveryService}
 * satisfies it; declaring only what is used keeps the provider testable without a CLI.
 */
export interface McpAppHostDiscoverySource {
    discover(workspaceFolder: vscode.WorkspaceFolder): Promise<CandidateAppHostDisplayInfo[]>;
    readonly onDidChangeCandidates: vscode.Event<vscode.WorkspaceFolder>;
}

/**
 * The CLI capability surface the MCP provider depends on. {@link ConfigInfoProvider} satisfies it.
 */
export interface McpCapabilityProbe {
    getCapabilityStatus(capability: string, options?: ConfigInfoOptions): Promise<CapabilityStatus>;
}

export interface AspireMcpServerDefinitionProviderDependencies {
    appHostDiscovery: McpAppHostDiscoverySource;
    capabilityProbe: McpCapabilityProbe;
}

/**
 * Resolves one AppHost to the physical file an MCP definition will remain pinned to.
 *
 * Workspace folders can live on network filesystems where a realpath request may never return.
 * Registration is refresh-driven, so bounding that request lets a bad candidate be skipped rather
 * than permanently blocking every healthy definition and all later refreshes.
 */
export async function canonicalizeMcpAppHostPath(
    appHostPath: string,
    timeoutMs = appHostCanonicalizationTimeoutMs): Promise<string> {
    const canonicalization = getInFlightOperation(
        inFlightAppHostCanonicalizations,
        path.resolve(appHostPath),
        () => fs.promises.realpath(appHostPath));

    return await withTimeout(canonicalization, timeoutMs, `AppHost canonicalization did not complete within ${timeoutMs}ms.`);
}

async function withTimeout<T>(operation: Promise<T>, timeoutMs: number, message: string): Promise<T> {
    let timeout: ReturnType<typeof setTimeout> | undefined;
    try {
        return await Promise.race([
            operation,
            new Promise<never>((_, reject) => {
                timeout = setTimeout(() => reject(new Error(message)), timeoutMs);
            }),
        ]);
    }
    finally {
        if (timeout !== undefined) {
            clearTimeout(timeout);
        }
    }
}

function getInFlightOperation<T>(operations: Map<string, Promise<T>>, key: string, start: () => Promise<T>): Promise<T> {
    const existing = operations.get(key);
    if (existing !== undefined) {
        return existing;
    }

    // Node cannot cancel a file system call. Keep one operation per normalized lexical path even
    // after callers time out, otherwise every discovery refresh can add another blocked worker.
    // Settlement removes only this exact operation so a later refresh can retry.
    const operation = start();
    operations.set(key, operation);
    const clearOperation = () => {
        if (operations.get(key) === operation) {
            operations.delete(key);
        }
    };
    void operation.then(clearOperation, clearOperation);

    return operation;
}

function createConcurrencyLimiter(limit: number): <T>(operation: () => Promise<T>) => Promise<T> {
    let active = 0;
    const waiting: (() => void)[] = [];
    return async <T>(operation: () => Promise<T>) => {
        if (active < limit) {
            active++;
        }
        else {
            // A finishing operation hands its slot to the next waiter, so `active` stays unchanged.
            await new Promise<void>(resolve => waiting.push(resolve));
        }

        try {
            return await operation();
        }
        finally {
            const next = waiting.shift();
            if (next === undefined) {
                active--;
            }
            else {
                next();
            }
        }
    };
}

/**
 * Captures the filesystem identity of many paths without blocking the extension host.
 *
 * One deadline covers the whole set, so a hung network filesystem delays a refresh by a fixed
 * amount however many AppHosts there are.
 *
 * @throws When the identities cannot all be captured before the deadline.
 */
async function describeFileSystemEntries(filePaths: readonly string[]): Promise<FileSystemEntryDescriptor[]> {
    const descriptors = new Array<FileSystemEntryDescriptor>(filePaths.length);
    let nextIndex = 0;
    let abandoned = false;
    const describeRemaining = async () => {
        while (!abandoned && nextIndex < filePaths.length) {
            const index = nextIndex++;
            const resolvedPath = path.resolve(filePaths[index]);
            descriptors[index] = await getInFlightOperation(
                inFlightAppHostIdentities,
                resolvedPath,
                () => limitAppHostIdentityChecks(() => getFileSystemEntryDescriptorAsync(resolvedPath)));
        }
    };

    try {
        await withTimeout(
            Promise.all(Array.from({ length: appHostIdentityConcurrency }, describeRemaining)),
            appHostIdentityTimeoutMs,
            `AppHost identity checks did not complete within ${appHostIdentityTimeoutMs}ms.`);
    }
    finally {
        abandoned = true;
    }

    return descriptors;
}

interface ServerTarget {
    cliPath: string;
    /** `undefined` for a folder's unpinned server. */
    appHostPath: string | undefined;
    /** Folder-relative AppHost path shown in the label; `undefined` for an unpinned server. */
    labelPath: string | undefined;
    comparisonKey: string;
}

/**
 * A server target after cross-workspace deduplication, carrying the folder that owns it. The
 * owner supplies both the working directory and the display label, so it is part of the target from
 * this point on rather than being re-derived per definition.
 */
interface OwnedServerTarget extends ServerTarget {
    owner: vscode.WorkspaceFolder;
}

interface RegisteredDefinition {
    definition: vscode.McpStdioServerDefinition;
    cliPath: string;
}

/**
 * Provides Aspire MCP server definitions so the servers appear automatically in VS Code's MCP tools
 * list: at most one per workspace folder, given a CLI that advertises
 * {@link agentMcpDiscoveryCapability}.
 *
 * The server is pinned to the folder's selected AppHost, or to its only buildable AppHost. When
 * several AppHosts are buildable and none is unambiguously selected, one unpinned server is
 * registered instead.
 * VS Code launches every published definition, so publishing one per discovered AppHost would
 * start hundreds of processes in a large repository.
 * See https://github.com/microsoft/aspire/issues/22486.
 *
 * An older CLI's unpinned server does not notice on its own when another AppHost starts while one it
 * found stays connected, so it could act on the wrong AppHost without saying so. Such a CLI gets a
 * pinned server for each buildable AppHost that can be registered instead, however many there are.
 *
 * A definition is registered for a workspace folder only when the workspace is trusted, the user
 * has not opted out, the CLI resolved for that folder advertises {@link agentMcpCapability}, and
 * discovery reports at least one buildable AppHost. Every other case fails closed: a CLI that
 * predates the capability, a probe that cannot complete, or a gate that fails outright registers
 * nothing rather than launching a command the CLI may not understand or leaving a stale server
 * published against state that can no longer be verified.
 *
 * Pinned definitions are keyed by AppHost, not by folder, so nested multi-root folders that each
 * resolve to the same AppHost still yield a single server.
 */
export class AspireMcpServerDefinitionProvider implements vscode.McpServerDefinitionProvider<vscode.McpStdioServerDefinition> {
    private readonly _onDidChange = new vscode.EventEmitter<void>();
    readonly onDidChangeMcpServerDefinitions = this._onDidChange.event;

    private readonly _appHostDiscovery: McpAppHostDiscoverySource;
    private readonly _capabilityProbe: McpCapabilityProbe;
    private _definitions: vscode.McpStdioServerDefinition[] = [];
    private _definitionsByTarget = new Map<string, RegisteredDefinition>();
    private _refreshGeneration = 0;
    private _refreshPending = false;
    private _refreshPromise: Promise<void> | undefined;
    private _disposed = false;
    private _configChangeDisposable: vscode.Disposable | undefined;
    private _workspaceFolderChangeDisposable: vscode.Disposable | undefined;
    private _workspaceTrustGrantDisposable: vscode.Disposable | undefined;
    private _cliPathForwardingChangeDisposable: vscode.Disposable | undefined;
    private _candidateChangeDisposable: vscode.Disposable | undefined;

    constructor(
        dependencies: AspireMcpServerDefinitionProviderDependencies,
        private readonly _resolver: CliPathResolver = cliPathResolver,
    ) {
        this._appHostDiscovery = dependencies.appHostDiscovery;
        this._capabilityProbe = dependencies.capabilityProbe;

        // Re-evaluate when the explicit opt-in/opt-out or the CLI selection changes. A different
        // CLI can advertise a different capability set, so the capability probe reruns with it.
        this._configChangeDisposable = vscode.workspace.onDidChangeConfiguration(e => {
            if (e.affectsConfiguration(registerMcpServerInWorkspaceSetting)
                || e.affectsConfiguration(aspireCliExecutablePathSetting)) {
                void this.refresh();
            }
        });

        // Re-evaluate when workspace folders change
        this._workspaceFolderChangeDisposable = vscode.workspace.onDidChangeWorkspaceFolders(() => {
            void this.refresh();
        });

        this._workspaceTrustGrantDisposable = vscode.workspace.onDidGrantWorkspaceTrust(() => {
            void this.refresh();
        });

        // Another CLI consumer can discover that the configured path stopped
        // working or that an unpersisted fallback changed. Re-resolve the MCP
        // command so it cannot keep serving the stale path.
        this._cliPathForwardingChangeDisposable = this._resolver.onDidChangeForwarding(() => void this.refresh());

        // Discovery owns the authoritative AppHost candidate set and already watches the file
        // system for it, so subscribe to its change event instead of polling for new AppHosts.
        this._candidateChangeDisposable = this._appHostDiscovery.onDidChangeCandidates(() => void this.refresh());
    }

    refresh(): Promise<void> {
        this._refreshGeneration++;
        if (this._disposed) {
            return Promise.resolve();
        }

        this._refreshPending = true;
        this._refreshPromise ??= this._drainRefreshes();
        return this._refreshPromise;
    }

    /**
     * Runs at most one refresh graph at a time and collapses any event burst into one follow-up.
     *
     * Individual events still bump the generation immediately, so the in-flight graph cannot
     * publish stale definitions. The follow-up then observes the latest workspace state once.
     */
    private async _drainRefreshes(): Promise<void> {
        try {
            while (this._refreshPending && !this._disposed) {
                this._refreshPending = false;
                const refreshGeneration = this._refreshGeneration;
                await this._runRefresh(refreshGeneration);
            }
        }
        finally {
            this._refreshPromise = undefined;
        }
    }

    private async _runRefresh(refreshGeneration: number): Promise<void> {
        try {
            await this._refresh(refreshGeneration);
        }
        catch (error) {
            // Every caller is a VS Code event handler that discards this promise, so an escaping
            // rejection would become an unhandled rejection and silently leave the previously
            // published servers in place. Publishing nothing is the only safe outcome: the gates
            // that decide whether a server may run could not be evaluated, so no server may run.
            if (refreshGeneration !== this._refreshGeneration) {
                return;
            }

            extensionLogOutputChannel.error(`Unregistering Aspire MCP server definitions: refresh failed: ${error instanceof Error ? error.message : String(error)}`);
            this._publish([], new Map());
        }
    }

    private async _refresh(refreshGeneration: number): Promise<void> {
        const workspaceFolders = vscode.workspace.workspaceFolders ?? [];
        // Restricted Mode must never launch a repository-controlled CLI, so no folder is probed
        // until the whole workspace is trusted.
        const targetsByFolder = vscode.workspace.isTrusted
            ? await Promise.all(workspaceFolders.map(folder =>
                this._resolveServerTargetsSafely(folder, refreshGeneration)))
            : [];

        if (refreshGeneration !== this._refreshGeneration) {
            return;
        }

        const definitions: vscode.McpStdioServerDefinition[] = [];
        const definitionsByTarget = new Map<string, RegisteredDefinition>();
        const targets = selectWorkspaceServerTargets(workspaceFolders, targetsByFolder);
        const labels = createServerLabels(targets, this._definitionsByTarget);
        for (const [index, target] of targets.entries()) {
            const label = labels[index];
            if (!isSafeModelFacingIdentity(label, maxMcpServerLabelLength)) {
                // The label is VS Code's server identity. Reject it intact: removing or truncating
                // characters could make two different AppHosts publish the same visible identity.
                extensionLogOutputChannel.warn(
                    `Skipping Aspire MCP server registration because its label is unsafe or exceeds ${maxMcpServerLabelLength} characters.`);
                continue;
            }

            // The key is the AppHost identity, or the folder identity for an unpinned server, so reusing
            // an existing definition can only ever keep serving the same target. Reuse it when nothing else about the launch changed
            // so an unrelated refresh does not restart a running MCP server.
            const registered = this._definitionsByTarget.get(target.comparisonKey);
            let definition: vscode.McpStdioServerDefinition;
            if (registered !== undefined
                && registered.cliPath === target.cliPath
                && registered.definition.label === label
                && registered.definition.cwd?.toString() === target.owner.uri.toString()) {
                definition = registered.definition;
            }
            else {
                try {
                    definition = createAspireMcpServerDefinition(target.cliPath, target.appHostPath, { label, cwd: target.owner.uri });
                }
                catch (error) {
                    // A path with no safe Windows launch is a property of that server alone.
                    // Skipping only that one keeps every other server registered instead of
                    // aborting the refresh and freezing the whole published set.
                    extensionLogOutputChannel.warn(`Skipping Aspire MCP server registration for '${target.appHostPath ?? target.owner.uri.fsPath}': ${error instanceof Error ? error.message : String(error)}`);
                    continue;
                }
            }

            definitionsByTarget.set(target.comparisonKey, { definition, cliPath: target.cliPath });
            definitions.push(definition);
        }

        this._publish(definitions, definitionsByTarget);
    }

    private _publish(
        definitions: vscode.McpStdioServerDefinition[],
        definitionsByTarget: Map<string, RegisteredDefinition>,
    ): void {
        const changed = !areMcpDefinitionsEqual(this._definitions, definitions);
        this._definitions = definitions;
        this._definitionsByTarget = definitionsByTarget;

        if (changed) {
            extensionLogOutputChannel.info(`Aspire MCP server definitions changed: count=${definitions.length}`);
            this._onDidChange.fire();
        }
    }

    provideMcpServerDefinitions(_token: vscode.CancellationToken): vscode.ProviderResult<vscode.McpStdioServerDefinition[]> {
        return [...this._definitions];
    }

    dispose(): void {
        // Bumping the generation makes any in-flight refresh discard its result, and the flag
        // stops a later event from publishing through an already-disposed change emitter.
        this._disposed = true;
        this._refreshGeneration++;
        this._refreshPending = false;
        this._configChangeDisposable?.dispose();
        this._workspaceFolderChangeDisposable?.dispose();
        this._workspaceTrustGrantDisposable?.dispose();
        this._cliPathForwardingChangeDisposable?.dispose();
        this._candidateChangeDisposable?.dispose();
        this._onDidChange.dispose();
    }

    /**
     * Resolves one folder's registration without ever rejecting. A folder's gates are independent of
     * every other folder's, so a failure there must reduce that folder to zero registrations
     * rather than abort the refresh and freeze the whole published set.
     */
    private async _resolveServerTargetsSafely(
        workspaceFolder: vscode.WorkspaceFolder,
        refreshGeneration: number): Promise<ServerTarget[]> {
        try {
            return await this._resolveServerTargets(workspaceFolder, refreshGeneration);
        }
        catch (error) {
            extensionLogOutputChannel.warn(`Skipping Aspire MCP server registration for '${workspaceFolder.uri.fsPath}': ${error instanceof Error ? error.message : String(error)}`);
            return [];
        }
    }

    /**
     * Resolves the servers that may be registered for one workspace folder. Every gate is folder
     * scoped: the opt-out, the CLI, its capabilities, and discovery all belong to that folder, so
     * one folder can register servers while another registers none.
     */
    private async _resolveServerTargets(
        workspaceFolder: vscode.WorkspaceFolder,
        refreshGeneration: number): Promise<ServerTarget[]> {
        if (getRegisterMcpServerInWorkspaceOverride(workspaceFolder.uri) === false) {
            return [];
        }

        const target = workspaceFolderCliPathTarget(workspaceFolder);
        let cliResult: Awaited<ReturnType<CliPathResolver['resolve']>>;
        try {
            cliResult = await this._resolver.resolve(target);
        }
        catch (error) {
            extensionLogOutputChannel.warn(`Skipping Aspire MCP server registration for '${workspaceFolder.uri.fsPath}': CLI resolution failed: ${error instanceof Error ? error.message : String(error)}`);
            return [];
        }
        if (refreshGeneration !== this._refreshGeneration) {
            return [];
        }

        if (!cliResult.available) {
            return [];
        }

        // Strict advertisement: a CLI that does not report the capability - including one too old
        // to report capabilities at all - never gets `aspire agent mcp --apphost` spawned at it.
        const capabilityStatus = await this._probeCapability(agentMcpCapability, workspaceFolder, cliResult.cliPath);
        if (refreshGeneration !== this._refreshGeneration) {
            return [];
        }

        if (capabilityStatus !== 'supported') {
            extensionLogOutputChannel.info(`Skipping Aspire MCP server registration for '${workspaceFolder.uri.fsPath}': CLI capability '${agentMcpCapability}' is ${capabilityStatus}.`);
            return [];
        }

        const discoveryStatus = await this._probeCapability(agentMcpDiscoveryCapability, workspaceFolder, cliResult.cliPath);
        if (refreshGeneration !== this._refreshGeneration) {
            return [];
        }

        // An incomplete probe says nothing about the CLI, so neither registration shape is safe to pick.
        if (discoveryStatus === 'unavailable') {
            extensionLogOutputChannel.info(`Skipping Aspire MCP server registration for '${workspaceFolder.uri.fsPath}': CLI capability '${agentMcpDiscoveryCapability}' is ${discoveryStatus}.`);
            return [];
        }

        let candidates: CandidateAppHostDisplayInfo[];
        try {
            candidates = await this._appHostDiscovery.discover(workspaceFolder);
        }
        catch (error) {
            extensionLogOutputChannel.warn(`Skipping Aspire MCP server registration for '${workspaceFolder.uri.fsPath}': AppHost discovery failed: ${error instanceof Error ? error.message : String(error)}`);
            return [];
        }
        if (refreshGeneration !== this._refreshGeneration) {
            return [];
        }

        const buildableCandidates = candidates.filter(isBuildableAppHostCandidate);
        if (buildableCandidates.length === 0) {
            return [];
        }

        const lexicalWorkspaceRoot = path.resolve(workspaceFolder.uri.fsPath);
        let canonicalWorkspaceRoot: string;
        try {
            canonicalWorkspaceRoot = await canonicalizeMcpAppHostPath(lexicalWorkspaceRoot);
        }
        catch (error) {
            extensionLogOutputChannel.warn(`Skipping Aspire MCP server registration for '${workspaceFolder.uri.fsPath}': workspace root canonicalization failed: ${error instanceof Error ? error.message : String(error)}`);
            return [];
        }
        if (refreshGeneration !== this._refreshGeneration) {
            return [];
        }

        const folderContext: FolderContext = {
            workspaceFolder,
            cliPath: cliResult.cliPath,
            lexicalWorkspaceRoot,
            canonicalWorkspaceRoot,
        };

        if (discoveryStatus === 'unsupported') {
            const targets: ServerTarget[] = [];
            for (const candidate of buildableCandidates) {
                const pinned = await resolvePinnedTarget(folderContext, candidate);
                if (refreshGeneration !== this._refreshGeneration) {
                    return [];
                }
                if (pinned.kind === 'pinned') {
                    targets.push(pinned.target);
                }
                else if (pinned.kind === 'outsideFolder') {
                    extensionLogOutputChannel.warn(`Skipping Aspire MCP server registration for '${pinned.selectorPath}': canonical AppHost is outside its workspace folder.`);
                }
            }

            return targets;
        }

        let defaultCandidate: CandidateAppHostDisplayInfo | undefined;
        try {
            defaultCandidate = await findCandidateToPin(workspaceFolder, candidates, buildableCandidates);
        }
        catch (error) {
            // Without an answer the choice is unknown, which is what an unpinned server is for.
            // Registering nothing would take away a server the folder qualifies for.
            extensionLogOutputChannel.warn(`Not pinning the Aspire MCP server for '${workspaceFolder.uri.fsPath}': ${error instanceof Error ? error.message : String(error)}`);
            defaultCandidate = undefined;
        }
        if (refreshGeneration !== this._refreshGeneration) {
            return [];
        }
        const unpinnedTarget: ServerTarget = {
            cliPath: cliResult.cliPath,
            appHostPath: undefined,
            labelPath: undefined,
            comparisonKey: path.normalize(canonicalWorkspaceRoot),
        };
        if (defaultCandidate === undefined) {
            // Several AppHosts are buildable and none is clearly selected. Guessing would silently
            // pin the wrong one, and registering them all is unbounded, so leave the choice to the
            // client.
            return [unpinnedTarget];
        }

        const pinned = await resolvePinnedTarget(folderContext, defaultCandidate);
        if (refreshGeneration !== this._refreshGeneration) {
            return [];
        }
        if (pinned.kind === 'outsideFolder') {
            // A folder's configuration can name an AppHost outside the folder, which is never
            // pinned. Other candidates still deserve a server, so let the client choose among them.
            extensionLogOutputChannel.warn(`Not pinning the Aspire MCP server to '${pinned.selectorPath}': canonical AppHost is outside its workspace folder.`);
            return buildableCandidates.length > 1 ? [unpinnedTarget] : [];
        }

        return pinned.kind === 'pinned' ? [pinned.target] : [];
    }

    /** Reports `unavailable`, rather than rejecting, when the capability cannot be determined. */
    private async _probeCapability(
        capability: string,
        workspaceFolder: vscode.WorkspaceFolder,
        cliPath: string): Promise<CapabilityStatus> {
        try {
            return await this._capabilityProbe.getCapabilityStatus(capability, {
                suppressErrors: true,
                cliPath,
                target: workspaceFolderCliPathTarget(workspaceFolder),
            });
        }
        catch (error) {
            // `suppressErrors` covers reported CLI failures, not a probe that throws outright, so
            // an unexpected rejection still has to fail closed here.
            extensionLogOutputChannel.warn(`CLI capability probe failed for '${workspaceFolder.uri.fsPath}': ${error instanceof Error ? error.message : String(error)}`);
            return 'unavailable';
        }
    }
}

/** The facts about one workspace folder needed to pin a server to one of its AppHosts. */
interface FolderContext {
    workspaceFolder: vscode.WorkspaceFolder;
    cliPath: string;
    lexicalWorkspaceRoot: string;
    canonicalWorkspaceRoot: string;
}

type PinnedTargetResult =
    | { kind: 'pinned'; target: ServerTarget }
    /** The caller decides what this means for the folder, and logs it. */
    | { kind: 'outsideFolder'; selectorPath: string }
    /** The AppHost cannot be registered; the reason has been logged. */
    | { kind: 'skipped' };

async function resolvePinnedTarget(
    { workspaceFolder, cliPath, lexicalWorkspaceRoot, canonicalWorkspaceRoot }: FolderContext,
    candidate: CandidateAppHostDisplayInfo): Promise<PinnedTargetResult> {
    const selectorPath = path.resolve(workspaceFolder.uri.fsPath, candidate.path);
    let appHostPath: string;
    try {
        // The server can start after this refresh, so pin the physical file selected now
        // rather than leaving a symlink free to retarget before VS Code launches it.
        appHostPath = await canonicalizeMcpAppHostPath(selectorPath);
    }
    catch (error) {
        extensionLogOutputChannel.warn(`Skipping Aspire MCP server registration for '${selectorPath}': AppHost canonicalization failed: ${error instanceof Error ? error.message : String(error)}`);
        return { kind: 'skipped' };
    }
    if (!isCapturedAppHostPathWithinDirectory(appHostPath, canonicalWorkspaceRoot)) {
        return { kind: 'outsideFolder', selectorPath };
    }

    const labelPath = getContainedRelativePath(lexicalWorkspaceRoot, selectorPath)
        ?? getContainedRelativePath(canonicalWorkspaceRoot, appHostPath);
    if (labelPath === undefined || labelPath.length === 0) {
        extensionLogOutputChannel.warn(`Skipping Aspire MCP server registration for '${selectorPath}': AppHost label is outside its workspace folder.`);
        return { kind: 'skipped' };
    }

    // realpath has already produced the filesystem's exact canonical spelling. Key that
    // result ordinally so a Windows directory with case sensitivity enabled can retain
    // two distinct AppHosts; ordinary case-insensitive aliases already canonicalize to
    // the same spelling and still deduplicate across workspace folders.
    return {
        kind: 'pinned',
        target: {
            cliPath,
            appHostPath,
            labelPath,
            comparisonKey: path.normalize(appHostPath),
        },
    };
}

/**
 * Chooses the AppHost a folder's server is pinned to, or `undefined` when the choice is ambiguous.
 *
 * Discovery's `selected` flag cannot be trusted on its own: without a CLI selection it marks the
 * first match among every `aspire.config.json` anywhere in the folder, in whatever order the file
 * search returned them. A repository with many nested configs (samples, playgrounds) would be
 * pinned to an arbitrary AppHost that can change between refreshes, and a pinned server hides
 * `select_apphost`, so the client could not correct it.
 */
async function findCandidateToPin(
    workspaceFolder: vscode.WorkspaceFolder,
    candidates: readonly CandidateAppHostDisplayInfo[],
    buildableCandidates: readonly CandidateAppHostDisplayInfo[],
): Promise<CandidateAppHostDisplayInfo | undefined> {
    if (buildableCandidates.length === 1) {
        return buildableCandidates[0];
    }

    const candidatePaths = buildableCandidates.map(candidate => path.resolve(workspaceFolder.uri.fsPath, candidate.path));

    // The config at the folder root states the folder's choice, so nested configs cannot override it.
    const rootChoice = await readRootAppHostChoice(workspaceFolder);
    if (rootChoice !== undefined) {
        if (rootChoice.appHostPath === undefined) {
            return undefined;
        }

        const [configured, ...described] = await describeFileSystemEntries([rootChoice.appHostPath, ...candidatePaths]);
        return buildableCandidates.find((_, index) => isSameFileSystemEntryDescriptor(described[index], configured));
    }

    const nestedConfiguredPaths = await findConfiguredAppHostPaths(workspaceFolder);
    if (nestedConfiguredPaths.length > 1) {
        const descriptors = await describeFileSystemEntries([...nestedConfiguredPaths, ...candidatePaths]);
        // Index the configured paths so a repository with hundreds of both does not compare every pair.
        const configuredEntries = new FileSystemEntryDescriptorIndex();
        for (const descriptor of descriptors.slice(0, nestedConfiguredPaths.length)) {
            configuredEntries.add(descriptor);
        }
        const configuredCandidates = descriptors.slice(nestedConfiguredPaths.length)
            .filter(descriptor => configuredEntries.find(descriptor) !== undefined);
        if (configuredCandidates.length > 1) {
            return undefined;
        }
    }

    return findWorkspaceDefaultCandidate(candidates);
}

/**
 * The AppHost choice stated by a workspace folder's own configuration. `appHostPath` is `undefined`
 * when the configuration is broken, so the choice it was meant to state cannot be known.
 */
interface RootAppHostChoice {
    appHostPath: string | undefined;
}

/**
 * Reads the AppHost chosen by the workspace folder's own configuration, or `undefined` when it
 * states no choice. Follows the order and failure handling of the CLI's AppHost path lookup, but
 * does not validate the rest of either file as the CLI does:
 * https://github.com/microsoft/aspire/blob/main/src/Aspire.Cli/Projects/ProjectLocator.cs
 */
async function readRootAppHostChoice(workspaceFolder: vscode.WorkspaceFolder): Promise<RootAppHostChoice | undefined> {
    // `aspire.config.json` takes precedence. The legacy file beside it applies only when the current
    // one is absent or names no AppHost; a broken file ends the lookup instead. Relative AppHost
    // paths are relative to the directory of the file that declares them.
    const sources = [
        { segments: [aspireConfigFileName], read: readJsonFile, getAppHostPath: getModernAppHostPath },
        { segments: ['.aspire', 'settings.json'], read: readStrictJsonFile, getAppHostPath: getLegacyAppHostPath },
    ];
    for (const { segments, read, getAppHostPath } of sources) {
        const configPath = path.join(workspaceFolder.uri.fsPath, ...segments);
        let appHostPath: unknown;
        try {
            appHostPath = getAppHostPath(await read(vscode.Uri.file(configPath)));
        }
        catch (error) {
            if (error instanceof vscode.FileSystemError && error.code === 'FileNotFound') {
                continue;
            }

            extensionLogOutputChannel.warn(`Not pinning the Aspire MCP server: failed to read '${configPath}': ${error instanceof Error ? error.message : String(error)}`);
            return { appHostPath: undefined };
        }

        if (appHostPath === undefined || appHostPath === null) {
            continue;
        }

        return {
            appHostPath: typeof appHostPath === 'string' && appHostPath.length > 0
                ? resolveConfiguredAppHostPath(path.dirname(configPath), appHostPath)
                : undefined,
        };
    }

    return undefined;
}

// The CLI deserializes `aspire.config.json` into an object: a `null` document or `appHost` states
// nothing, while any other shape is an error.
function getModernAppHostPath(json: unknown): unknown {
    if (json === null) {
        return undefined;
    }

    const appHost = getPropertyIgnoringCase(asJsonObject(json), 'appHost');
    return appHost === undefined || appHost === null ? undefined : getPropertyIgnoringCase(asJsonObject(appHost), 'path');
}

function getLegacyAppHostPath(json: unknown): unknown {
    return asJsonObject(json).appHostPath;
}

// The CLI matches `aspire.config.json` property names without regard to case, and the last match wins:
// https://github.com/microsoft/aspire/blob/main/src/Aspire.Cli/JsonSourceGenerationContext.cs
function getPropertyIgnoringCase(object: Record<string, unknown>, name: string): unknown {
    const lowerCaseName = name.toLowerCase();
    const key = Object.keys(object).filter(candidate => candidate.toLowerCase() === lowerCaseName).pop();
    return key === undefined ? undefined : object[key];
}

// The CLI accepts either separator in a configured path on every platform, so a file written on
// Windows still resolves elsewhere:
// https://github.com/microsoft/aspire/blob/main/src/Shared/PathNormalizer.cs
function resolveConfiguredAppHostPath(configDirectory: string, configuredPath: string): string {
    const normalizedPath = configuredPath.replace(/[\\/]/g, path.sep);
    // Like the CLI, decide whether the path is rooted before converting separators: on macOS and
    // Linux a leading backslash does not make it absolute.
    return path.isAbsolute(configuredPath)
        ? path.resolve(normalizedPath)
        : path.join(configDirectory, normalizedPath);
}

function asJsonObject(value: unknown): Record<string, unknown> {
    if (typeof value !== 'object' || value === null || Array.isArray(value)) {
        throw new Error('Expected a JSON object.');
    }

    return value as Record<string, unknown>;
}

function compareOrdinal(left: string, right: string): number {
    if (left === right) {
        return 0;
    }

    return left < right ? -1 : 1;
}

function getContainedRelativePath(rootPath: string, candidatePath: string): string | undefined {
    const relativePath = path.relative(rootPath, candidatePath);
    return relativePath !== '..'
        && !relativePath.startsWith(`..${path.sep}`)
        && !path.isAbsolute(relativePath)
        ? relativePath
        : undefined;
}

/**
 * Reduces the per-folder targets so each AppHost is served once for the whole workspace.
 *
 * Nested multi-root folders can each discover the same AppHost, and registering it once per
 * folder would start two MCP servers competing over one project. The lowest-index folder that
 * discovered an AppHost owns it, so appending or removing an unrelated folder never moves
 * ownership - and therefore never renames or restarts - a definition that already exists.
 */
function selectWorkspaceServerTargets(
    workspaceFolders: readonly vscode.WorkspaceFolder[],
    targetsByFolder: readonly ServerTarget[][],
): OwnedServerTarget[] {
    const ownedTargetsByKey = new Map<string, OwnedServerTarget>();
    targetsByFolder.forEach((targets, index) => {
        const owner = workspaceFolders[index];
        for (const target of targets) {
            if (!ownedTargetsByKey.has(target.comparisonKey)) {
                ownedTargetsByKey.set(target.comparisonKey, { ...target, owner });
            }
        }
    });

    // Order by AppHost identity rather than discovery order so the published set - and the winner
    // of the duplicate-label guard - does not depend on which folder answered first.
    return [...ownedTargetsByKey.values()].sort((left, right) => compareOrdinal(left.comparisonKey, right.comparisonKey));
}

/**
 * Builds the display label for a server from its current owning folder's name and, when pinned,
 * the AppHost path.
 *
 * The label is always folder-qualified. Formatting it differently for a single-folder workspace
 * would rename - and so restart - an existing server the moment an unrelated folder is added.
 * For the same reason the folder name is used verbatim rather than being disambiguated with an
 * ordinal: an ordinal depends on how many folders share that name, so opening a second `repo`
 * folder would rename the first one's servers.
 */
function createServerLabel(target: OwnedServerTarget): string {
    if (target.labelPath === undefined) {
        return `${mcpServerLabel} (${target.owner.name})`;
    }

    const appHostLabel = target.labelPath.split(path.sep).join('/');
    return `${mcpServerLabel} (${target.owner.name}: ${appHostLabel})`;
}

/**
 * Preserves each surviving target's published label while its owner is unchanged, then
 * disambiguates new collisions.
 *
 * VS Code uses the label as the server identity. Recomputing suffixes from the current peer set
 * would rename and restart an existing server whenever a colliding folder appears or disappears.
 * Existing assignments are reserved first; a new collision receives a stable folder-URI suffix.
 */
function createServerLabels(
    targets: readonly OwnedServerTarget[],
    existingDefinitionsByTarget: ReadonlyMap<string, RegisteredDefinition>): string[] {
    const baseLabels = targets.map(createServerLabel);
    const registeredLabels = new Set<string>();
    const labels = targets.map(target => {
        const registered = existingDefinitionsByTarget.get(target.comparisonKey);
        // Changing the owner already recreates the server for its new cwd. Its label must
        // describe that owner rather than retain a folder that is no longer in the workspace.
        const existingLabel = registered !== undefined
            && registered.definition.cwd?.toString() === target.owner.uri.toString()
            ? registered.definition.label
            : undefined;
        if (existingLabel !== undefined && !registeredLabels.has(existingLabel)) {
            registeredLabels.add(existingLabel);
            return existingLabel;
        }

        return undefined;
    });

    return targets.map((target, index) => {
        const existingLabel = labels[index];
        if (existingLabel !== undefined) {
            return existingLabel;
        }

        const baseLabel = baseLabels[index];
        let label = registeredLabels.has(baseLabel)
            ? `${baseLabel} [${createStableStringIdentifier(target.owner.uri.toString())}]`
            : baseLabel;
        let collisionIndex = 2;
        while (registeredLabels.has(label)) {
            label = `${baseLabel} [${createStableStringIdentifier(target.owner.uri.toString())}-${collisionIndex++}]`;
        }
        registeredLabels.add(label);

        return label;
    });
}

function createStableStringIdentifier(value: string): string {
    let identifier = 0x811c9dc5;
    for (let index = 0; index < value.length; index++) {
        identifier = Math.imul(identifier ^ value.charCodeAt(index), 0x01000193);
    }

    return (identifier >>> 0).toString(36);
}

function areMcpDefinitionsEqual(
    left: readonly vscode.McpStdioServerDefinition[],
    right: readonly vscode.McpStdioServerDefinition[],
): boolean {
    return left.length === right.length && left.every((definition, index) => isSameMcpDefinition(definition, right[index]));
}

function isSameMcpDefinition(definition: vscode.McpStdioServerDefinition, other: vscode.McpStdioServerDefinition): boolean {
    return definition.label === other.label
        && definition.command === other.command
        && definition.cwd?.toString() === other.cwd?.toString()
        && definition.args.length === other.args.length
        && definition.args.every((argument, argumentIndex) => argument === other.args[argumentIndex])
        && JSON.stringify(definition.env) === JSON.stringify(other.env);
}
