import * as vscode from 'vscode';
import * as path from 'path';
import { applyEdits, modify, parse as parseJsonc, type ParseError } from 'jsonc-parser';
import { aspireConfigExists, failedToConfigureLaunchJson, defaultConfigurationName, selectAppHostToLaunch, selectLaunchConfigurationToUpdate, selectDashboardLaunchBehavior, dashboardLaunchNoneLabel, dashboardLaunchNoneDescription, dashboardLaunchNotificationLabel, dashboardLaunchNotificationDescription, dashboardLaunchExternalBrowserLabel, dashboardLaunchExternalBrowserDescription, dashboardLaunchIntegratedBrowserLabel, dashboardLaunchIntegratedBrowserDescription, dashboardLaunchChromeLabel, dashboardLaunchChromeDescription, dashboardLaunchEdgeLabel, dashboardLaunchEdgeDescription, dashboardLaunchFirefoxLabel, dashboardLaunchFirefoxDescription } from '../loc/strings';
import type { DashboardLaunchBehavior } from '../debugger/AspireDebugSession';
import { type AppHostDiscoveryService, type CandidateAppHostDisplayInfo, formatAppHostLanguage, isBuildableAppHostCandidate, selectWorkspaceAppHostPath } from '../utils/appHostDiscovery';
import { sortCandidatesByPath } from '../utils/appHostCandidateSelection';
import { findConfiguredAppHostPaths } from '../utils/appHostProjectFiles';
import { getComparisonKey } from '../utils/paths/comparison';
import { isSameFileSystemEntry } from '../utils/paths/fileSystemIdentity';
import { extensionLogOutputChannel } from '../utils/logging';

type DashboardLaunchBehaviorQuickPickItem = vscode.QuickPickItem & {
    value: DashboardLaunchBehavior;
};

type LaunchJson = {
    configurations?: unknown[];
    [key: string]: unknown;
};

type AspireLaunchConfiguration = {
    type: 'aspire';
    name?: unknown;
    program?: unknown;
};

type LaunchTarget = {
    workspaceFolder: vscode.WorkspaceFolder;
    appHostPath?: string;
};

export async function configureLaunchJsonCommand(appHostDiscoveryService: AppHostDiscoveryService) {
    try {
        const { workspaceFolder, appHostPath } = await selectLaunchTarget(appHostDiscoveryService);
        const launchJsonPath = path.join(workspaceFolder.uri.fsPath, '.vscode', 'launch.json');
        const vscodeDir = path.join(workspaceFolder.uri.fsPath, '.vscode');
        const vscodeUri = vscode.Uri.file(vscodeDir);
        const launchUri = vscode.Uri.file(launchJsonPath);
        let launchConfig: LaunchJson = {
            version: '0.2.0',
            configurations: []
        };

        let existingText: string | undefined;
        try {
            const existingContent = await vscode.workspace.fs.readFile(launchUri);
            existingText = Buffer.from(existingContent).toString('utf8');
        } catch (error) {
            if (!(error instanceof vscode.FileSystemError && error.code === 'FileNotFound')) {
                throw error;
            }
        }

        if (existingText !== undefined) {
            const parseErrors: ParseError[] = [];
            const parsedLaunchConfig = parseJsonc(existingText, parseErrors) as unknown;
            if (parseErrors.length > 0) {
                throw new Error('launch.json contains invalid JSON.');
            }

            if (!isLaunchJson(parsedLaunchConfig)) {
                throw new Error('launch.json root must be an object.');
            }

            launchConfig = parsedLaunchConfig;

            const aspireConfigurations = (launchConfig.configurations ?? [])
                .map((configuration, index) => ({ configuration, index }))
                .filter((entry): entry is { configuration: AspireLaunchConfiguration; index: number } =>
                    isAspireLaunchConfiguration(entry.configuration));
            if (aspireConfigurations.length > 0) {
                if (appHostPath) {
                    let selectedConfiguration = aspireConfigurations[0];
                    if (aspireConfigurations.length > 1) {
                        const selected = await vscode.window.showQuickPick(
                            aspireConfigurations.map(entry => ({
                                label: typeof entry.configuration.name === 'string' ? entry.configuration.name : defaultConfigurationName,
                                description: typeof entry.configuration.program === 'string' ? entry.configuration.program : undefined,
                                entry,
                            })),
                            { placeHolder: selectLaunchConfigurationToUpdate, ignoreFocusOut: true });
                        if (!selected) {
                            throw new vscode.CancellationError();
                        }
                        selectedConfiguration = selected.entry;
                    }

                    const program = getProgram(workspaceFolder, appHostPath);
                    if (selectedConfiguration.configuration.program !== program) {
                        const edits = modify(existingText, ['configurations', selectedConfiguration.index, 'program'], program, {
                            formattingOptions: { insertSpaces: true, tabSize: 2 },
                        });
                        await vscode.workspace.fs.writeFile(launchUri, Buffer.from(applyEdits(existingText, edits), 'utf8'));
                    }
                }
                vscode.window.showInformationMessage(aspireConfigExists);
                vscode.window.showTextDocument(await vscode.workspace.openTextDocument(launchUri));
                return;
            }
        }

        const dashboardBrowser = await promptForDashboardLaunchBehavior();
        if (!dashboardBrowser) {
            throw new vscode.CancellationError();
        }

        const defaultConfig = {
            type: 'aspire',
            request: 'launch',
            name: defaultConfigurationName,
            program: getProgram(workspaceFolder, appHostPath),
            dashboardBrowser
        };

        // Check if .vscode directory exists, create if not
        try {
            await vscode.workspace.fs.stat(vscodeUri);
        } catch {
            // Directory doesn't exist, create it
            await vscode.workspace.fs.createDirectory(vscodeUri);
        }

        const updatedContent = existingText === undefined
            ? JSON.stringify({ ...launchConfig, configurations: [defaultConfig] }, null, 2)
            : applyEdits(existingText, launchConfig.configurations
                ? modify(existingText, ['configurations', -1], defaultConfig, { isArrayInsertion: true, formattingOptions: { insertSpaces: true, tabSize: 2 } })
                : modify(existingText, ['configurations'], [defaultConfig], { formattingOptions: { insertSpaces: true, tabSize: 2 } }));
        await vscode.workspace.fs.writeFile(launchUri, Buffer.from(updatedContent, 'utf8'));

        const document = await vscode.workspace.openTextDocument(launchUri);
        await vscode.window.showTextDocument(document);


    } catch (error) {
        if (error instanceof vscode.CancellationError) {
            throw error;
        }

        vscode.window.showErrorMessage(failedToConfigureLaunchJson(error));
    }
}

/**
 * Resolves the AppHost to launch: the active editor's AppHost, then the single or default
 * AppHost of the active (or only AppHost-containing) folder, otherwise a prompt. Without any
 * discovered AppHost, falls back to the first workspace folder.
 */
async function selectLaunchTarget(appHostDiscoveryService: AppHostDiscoveryService): Promise<LaunchTarget> {
    const folders = vscode.workspace.workspaceFolders ?? [];
    const activeUri = vscode.window.activeTextEditor?.document.uri;
    const activeFolder = activeUri ? vscode.workspace.getWorkspaceFolder(activeUri) : undefined;
    if (activeUri && activeFolder) {
        const candidate = await appHostDiscoveryService.tryFindCandidateForEditorFile(activeUri.fsPath, activeFolder).catch(() => undefined);
        if (candidate && isBuildableAppHostCandidate(candidate)) {
            return toLaunchTarget(activeFolder, candidate.path);
        }
    }

    const discoverFolder = async (workspaceFolder: vscode.WorkspaceFolder) => {
        let candidates: CandidateAppHostDisplayInfo[] = [];
        try {
            candidates = await appHostDiscoveryService.discover(workspaceFolder);
        }
        catch (error) {
            extensionLogOutputChannel.warn(`Failed to discover AppHost candidates for workspace ${workspaceFolder.uri.fsPath}: ${error}`);
        }
        return { workspaceFolder, candidates, buildable: sortCandidatesByPath(candidates.filter(isBuildableAppHostCandidate)) };
    };
    const settledPath = (entry: Awaited<ReturnType<typeof discoverFolder>>) =>
        entry.buildable.length > 0 ? selectWorkspaceAppHostPath(entry.workspaceFolder, entry.candidates) : Promise.resolve(undefined);

    // An explicit choice in another root takes precedence over an incidental single
    // candidate, without starting discovery in roots that have no configured choice.
    const activeEntry = activeFolder ? await discoverFolder(activeFolder) : undefined;
    const activePath = activeEntry ? await settledPath(activeEntry) : undefined;
    if (activeEntry && activePath) {
        const activeIsSelected = activeEntry.buildable.some(candidate =>
            candidate.selected && isSameFileSystemEntry(candidate.path, activePath));
        if (activeIsSelected) {
            return toLaunchTarget(activeEntry.workspaceFolder, activePath);
        }

        const otherConfigured = await Promise.all(folders
            .filter(folder => folder.uri.toString() !== activeEntry.workspaceFolder.uri.toString())
            .map(async workspaceFolder => ({ workspaceFolder, paths: await findConfiguredAppHostPaths(workspaceFolder) })));
        const configuredEntries = await Promise.all(otherConfigured
            .filter(entry => entry.paths.length > 0)
            .map(async entry => ({ ...await discoverFolder(entry.workspaceFolder), paths: entry.paths })));
        const configuredOptions = configuredEntries.flatMap(entry => entry.buildable
            .filter(candidate => entry.paths.some(configuredPath => isSameFileSystemEntry(candidate.path, configuredPath)))
            .map(candidate => ({ workspaceFolder: entry.workspaceFolder, candidate })));
        const configuredPaths = new Set(configuredOptions.map(option => getComparisonKey(path.resolve(option.candidate.path))));
        if (configuredPaths.size === 1) {
            return toLaunchTarget(configuredOptions[0].workspaceFolder, configuredOptions[0].candidate.path);
        }
        if (configuredPaths.size === 0) {
            return toLaunchTarget(activeEntry.workspaceFolder, activePath);
        }
    }

    const discovered = await Promise.all(folders.map(workspaceFolder =>
        activeEntry && workspaceFolder.uri.toString() === activeEntry.workspaceFolder.uri.toString() ? activeEntry : discoverFolder(workspaceFolder)));
    const withAppHosts = discovered.filter(entry => entry.buildable.length > 0);
    if (withAppHosts.length === 0) {
        return { workspaceFolder: folders[0] };
    }

    if (withAppHosts.length === 1 && withAppHosts[0] !== activeEntry) {
        const selectedPath = await settledPath(withAppHosts[0]);
        if (selectedPath) {
            return toLaunchTarget(withAppHosts[0].workspaceFolder, selectedPath);
        }
    }

    const allOptions = withAppHosts.flatMap(entry => entry.buildable.map(candidate => ({ workspaceFolder: entry.workspaceFolder, candidate })));
    const selectedOptions = allOptions.filter(option => option.candidate.selected);
    const selectedPaths = new Set(selectedOptions.map(option => getComparisonKey(path.resolve(option.candidate.path))));
    if (selectedPaths.size === 1) {
        return toLaunchTarget(selectedOptions[0].workspaceFolder, selectedOptions[0].candidate.path);
    }

    const options = [...new Map(allOptions.map(option => [getComparisonKey(path.resolve(option.candidate.path)), option])).values()];
    if (options.length === 1) {
        return toLaunchTarget(options[0].workspaceFolder, options[0].candidate.path);
    }

    const selected = await vscode.window.showQuickPick(options.map(option => ({
        label: path.relative(option.workspaceFolder.uri.fsPath, option.candidate.path),
        description: [folders.length > 1 ? option.workspaceFolder.name : undefined, option.candidate.language ? formatAppHostLanguage(option.candidate.language) : undefined].filter(Boolean).join(' · ') || undefined,
        detail: option.candidate.path,
        option,
    })), {
        placeHolder: selectAppHostToLaunch,
        ignoreFocusOut: true,
    });
    if (!selected) {
        throw new vscode.CancellationError();
    }

    return toLaunchTarget(selected.option.workspaceFolder, selected.option.candidate.path);
}

function toLaunchTarget(discoveredIn: vscode.WorkspaceFolder, appHostPath: string): LaunchTarget {
    // Nested workspace folders: write launch.json into the innermost folder containing the AppHost.
    return { workspaceFolder: vscode.workspace.getWorkspaceFolder(vscode.Uri.file(appHostPath)) ?? discoveredIn, appHostPath };
}

function getProgram(workspaceFolder: vscode.WorkspaceFolder, appHostPath: string | undefined): string {
    if (!appHostPath) {
        return '${workspaceFolder}';
    }

    const relativePath = path.relative(workspaceFolder.uri.fsPath, appHostPath);
    return path.isAbsolute(relativePath)
        ? appHostPath
        : relativePath ? `\${workspaceFolder}/${relativePath.split(path.sep).join('/')}` : '${workspaceFolder}';
}

async function promptForDashboardLaunchBehavior(): Promise<DashboardLaunchBehavior | undefined> {
    const items: DashboardLaunchBehaviorQuickPickItem[] = [
        {
            label: dashboardLaunchNoneLabel,
            description: dashboardLaunchNoneDescription,
            value: 'none',
        },
        {
            label: dashboardLaunchNotificationLabel,
            description: dashboardLaunchNotificationDescription,
            value: 'notification',
        },
        {
            label: dashboardLaunchExternalBrowserLabel,
            description: dashboardLaunchExternalBrowserDescription,
            value: 'openExternalBrowser',
        },
        {
            label: dashboardLaunchIntegratedBrowserLabel,
            description: dashboardLaunchIntegratedBrowserDescription,
            value: 'integratedBrowser',
        },
        {
            label: dashboardLaunchChromeLabel,
            description: dashboardLaunchChromeDescription,
            value: 'debugChrome',
        },
        {
            label: dashboardLaunchEdgeLabel,
            description: dashboardLaunchEdgeDescription,
            value: 'debugEdge',
        },
        {
            label: dashboardLaunchFirefoxLabel,
            description: dashboardLaunchFirefoxDescription,
            value: 'debugFirefox',
        },
    ];

    const selected = await vscode.window.showQuickPick(items, {
        placeHolder: selectDashboardLaunchBehavior,
    });

    return selected?.value;
}

function isLaunchJson(value: unknown): value is LaunchJson {
    return typeof value === 'object' && value !== null && !Array.isArray(value)
        && (!('configurations' in value) || value.configurations === undefined || Array.isArray(value.configurations));
}

function isAspireLaunchConfiguration(value: unknown): value is AspireLaunchConfiguration {
    return typeof value === 'object'
        && value !== null
        && 'type' in value
        && value.type === 'aspire';
}
