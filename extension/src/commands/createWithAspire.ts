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
 * this filtering existed: offering init wrongly only means `aspire init` reports the existing
 * AppHost, while hiding it wrongly leaves an empty folder with no way to add Aspire.
 */
export async function createWithAspireCommand(appHostDiscoveryService: AppHostDiscoveryService): Promise<HandledCommandOutcome | undefined> {
    const folders = vscode.workspace.workspaceFolders ?? [];
    const hasAppHost = await Promise.all(folders.map(folder => folderHasDiscoveredAppHost(appHostDiscoveryService, folder)));
    const eligibleFolders = folders.filter((_, index) => !hasAppHost[index]);

    const items: CreateWithAspireItem[] = [
        {
            label: createNewAspireAppLabel,
            detail: createNewAspireAppDescription,
            command: 'aspire-vscode.new',
        },
    ];

    if (folders.length === 0 || eligibleFolders.length > 0) {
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

    const target = await selectCommandTarget(eligibleFolders);
    return vscode.commands.executeCommand<HandledCommandOutcome | undefined>(selected.command, target, 'tree');
}

async function folderHasDiscoveredAppHost(appHostDiscoveryService: AppHostDiscoveryService, folder: vscode.WorkspaceFolder): Promise<boolean> {
    let timer: ReturnType<typeof setTimeout> | undefined;
    // Stop waiting without cancelling: the discovery is shared with the AppHosts tree and its result is cached.
    const timedOut = new Promise<'timedOut'>(resolve => {
        timer = setTimeout(() => resolve('timedOut'), createWithAspireDiscoveryWaitMs);
    });
    try {
        const result = await Promise.race([appHostDiscoveryService.discover(folder), timedOut]);
        if (result === 'timedOut') {
            extensionLogOutputChannel.info(`AppHost discovery for ${folder.uri.fsPath} is still running; offering init for it.`);
            return false;
        }

        return result.length > 0;
    }
    catch (error) {
        if (isCommandCancellation(error)) {
            throw error;
        }

        extensionLogOutputChannel.warn(`Failed to discover AppHost candidates for workspace ${folder.uri.fsPath}; offering init for it: ${error}`);
        return false;
    }
    finally {
        clearTimeout(timer);
    }
}
