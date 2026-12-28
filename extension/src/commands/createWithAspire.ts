import * as vscode from 'vscode';
import {
    addAspireToWorkspaceDescription,
    addAspireToWorkspaceLabel,
    createNewAspireAppDescription,
    createNewAspireAppLabel,
    createWithAspirePlaceholder,
} from '../loc/strings';
import { type HandledCommandOutcome, isCommandCancellation } from '../utils/telemetry';
import type { AppHostDiscoveryService } from '../utils/appHostDiscovery';
import { extensionLogOutputChannel } from '../utils/logging';
import { selectCommandTarget } from '../utils/workspace';

interface CreateWithAspireItem extends vscode.QuickPickItem {
    readonly command: 'aspire-vscode.new' | 'aspire-vscode.init';
}

// Creating a new app never needs discovery, so a slow folder must not hold the picker for long.
export const createWithAspireDiscoveryWaitMs = 2000;

/**
 * Entry point for the Aspire pane's "Set up Aspire" action. Offers the two
 * existing creation workflows (aspire new / aspire init) using outcome-oriented
 * language rather than requiring the user to already know the CLI command names,
 * then delegates to the corresponding command so the CLI invocation, target
 * resolution, and telemetry stay owned by a single implementation.
 *
 * Initialization is withheld only from folders where discovery found an AppHost candidate, even
 * an unbuildable one or one with no selected default. Anything short of that proof (a missing or
 * older CLI, a failed or slow discovery, an empty result) keeps init available, as it was before
 * this filtering existed. Init can still create an AppHost or redirect configuration when
 * discovery is incomplete, but hiding it wrongly leaves an empty folder with no way to add Aspire.
 */
export async function createWithAspireCommand(appHostDiscoveryService: AppHostDiscoveryService): Promise<HandledCommandOutcome | undefined> {
    const folders = vscode.workspace.workspaceFolders ?? [];
    const initializedFolders = new Set<string>();
    const cancellationSource = new vscode.CancellationTokenSource();
    const getEligibleFolders = () => (vscode.workspace.workspaceFolders ?? [])
        .filter(folder => folders.some(original => original.uri.toString() === folder.uri.toString())
            && !initializedFolders.has(folder.uri.toString()));
    try {
        await discoverInitializedFolders(appHostDiscoveryService, folders, initializedFolders, cancellationSource.token);
        const eligibleFolders = getEligibleFolders();

        const items: CreateWithAspireItem[] = [
            {
                label: createNewAspireAppLabel,
                detail: createNewAspireAppDescription,
                command: 'aspire-vscode.new',
            },
        ];

        if ((folders.length === 0 && (vscode.workspace.workspaceFolders?.length ?? 0) === 0) || eligibleFolders.length > 0) {
            items.push({
                label: addAspireToWorkspaceLabel,
                detail: addAspireToWorkspaceDescription,
                command: 'aspire-vscode.init',
            });
        }

        const selected = await vscode.window.showQuickPick(items, {
            placeHolder: createWithAspirePlaceholder,
        });

        if (!selected) {
            throw new vscode.CancellationError();
        }

        if (selected.command === 'aspire-vscode.new') {
            return vscode.commands.executeCommand<HandledCommandOutcome | undefined>(selected.command, 'tree');
        }

        const currentEligibleFolders = getEligibleFolders();
        if (currentEligibleFolders.length === 0 && (folders.length > 0 || (vscode.workspace.workspaceFolders?.length ?? 0) > 0)) {
            throw new vscode.CancellationError();
        }

        const target = await selectCommandTarget(currentEligibleFolders);
        if (target.kind === 'workspaceFolder'
            ? !getEligibleFolders().some(folder => folder.uri.toString() === target.workspaceFolder.uri.toString())
            : (vscode.workspace.workspaceFolders?.length ?? 0) > 0) {
            throw new vscode.CancellationError();
        }

        return vscode.commands.executeCommand<HandledCommandOutcome | undefined>(selected.command, target, 'tree');
    }
    finally {
        // Detach this command's progress listeners without cancelling the shared tree discovery.
        cancellationSource.cancel();
        cancellationSource.dispose();
    }
}

async function discoverInitializedFolders(
    appHostDiscoveryService: AppHostDiscoveryService,
    folders: readonly vscode.WorkspaceFolder[],
    initializedFolders: Set<string>,
    cancellationToken: vscode.CancellationToken,
): Promise<void> {
    let timer: ReturnType<typeof setTimeout> | undefined;
    let stopScheduling = false;
    let nextFolder = 0;
    const timedOut = new Promise<void>(resolve => {
        timer = setTimeout(() => {
            extensionLogOutputChannel.info('AppHost discovery is still running; offering init for folders without known candidates.');
            resolve();
        }, createWithAspireDiscoveryWaitMs);
    });
    const discoverNextFolder = async () => {
        while (!stopScheduling && !cancellationToken.isCancellationRequested && nextFolder < folders.length) {
            const folder = folders[nextFolder++];
            if (!vscode.workspace.workspaceFolders?.some(current => current.uri.toString() === folder.uri.toString())) {
                continue;
            }

            const markInitialized = () => initializedFolders.add(folder.uri.toString());
            try {
                const candidates = await appHostDiscoveryService.discover(folder, false, cancellationToken, markInitialized);
                if (candidates.length > 0) {
                    markInitialized();
                }
            }
            catch (error) {
                if (isCommandCancellation(error)) {
                    throw error;
                }

                extensionLogOutputChannel.warn(`Failed to discover AppHost candidates for workspace ${folder.uri.fsPath}; offering init unless candidates were reported: ${error}`);
            }
        }
    };
    try {
        // A timeout must not free a worker to start another scan while its shared scan is still running.
        const workers = Array.from({ length: Math.min(4, folders.length) }, () => discoverNextFolder());
        await Promise.race([Promise.all(workers), timedOut]);
    }
    finally {
        stopScheduling = true;
        clearTimeout(timer);
    }
}
