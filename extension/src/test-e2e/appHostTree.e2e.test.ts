import * as assert from 'assert';
import * as fs from 'fs';
import { findRunningAppHost, getCommandInvocationCount, getResources, getTreeAppHostLabel, isSamePath, waitForCommandOutcome, waitForDashboardUrl, waitForExtensionState, waitForNoDebugSessions, waitForNoRunningAppHost, waitForRepositoryIdle, waitForResource, waitForRunningAppHost, waitForWorkspaceAppHost } from './helpers/assertions';
import { assertClipboardMatchesLastExpectationForE2E, captureWorkspaceAppHostPathClipboardExpectationForE2E, executeE2eControlCommand, getCliWrapperInvocationCount, getCliWrapperInvocations, getPsFollowProcesses, getWorkspaceSettingsPath, isProcessAlive, reloadWorkspaceForE2E, restoreClipboardSnapshotForE2E, restoreE2eCliPathForE2E, restoreWorkspaceCliPath, runE2eTeardown, setCliUnavailableForE2E, setE2eCliPathForE2E, setTerminalCommandExecutionSuppressedForE2E, snapshotClipboardForE2E, stopAppHostIfRunning, stopPrimaryAppHostIfRunning, touchPrimaryAppHostProject, writeGatedPsCliWrapper, writeGatedStreamingDiscoveryCliWrapper, writeStreamingDiscoveryCliWrapper, writeTrackedDelayedPsCliWrapper, writeTrackedStreamingDiscoveryCliWrapper, writeWorkspaceSetting } from './helpers/fixtures';
import { getPrimaryAppHostProjectPath } from './helpers/paths';
import { cancelActiveInput, cancelAppHostsSectionTextTransition, clickTreeItem, executeCommandFromPalette, getNotificationMessages, observeVisibleSideBarSectionTitles, openAspireView, openTreeItemContextMenu, startAppHostsSectionTextTransition, waitForAppHostsSectionTextAfterTransition, waitForAppHostsTreePath, waitForChildTreeItem, waitForNotificationMessage, waitForTreeItem, waitForTreeItemDescription, waitForTreeItemState, waitForWorkbenchText } from './helpers/vscode';

const cliStartupTimeoutMs = getCliStartupTimeoutMs();

suite('Aspire AppHost tree E2E', function () {
    // The first real AppHost launch pays for an isolated CLI bundle extraction and cold build.
    // Leave the CLI's full startup budget plus another budget for the scenario and its cleanup.
    this.timeout(cliStartupTimeoutMs * 2);

    teardown(async () => {
        await runE2eTeardown([
            () => restoreClipboardSnapshotForE2E(),
            () => setCliUnavailableForE2E(false),
            () => setTerminalCommandExecutionSuppressedForE2E(false),
            () => restoreE2eCliPathForE2E(),
            () => restoreWorkspaceCliPath(),
            () => executeE2eControlCommand({ name: 'switchToWorkspaceView' }),
            () => executeE2eControlCommand({ name: 'stopDebugging' }),
            () => stopPrimaryAppHostIfRunning(),
            () => waitForNoDebugSessions().catch(() => undefined),
            () => waitForNoRunningAppHost().catch(() => undefined),
        ], 'AppHost tree E2E teardown failed.');
    });

    test('discovers the workspace AppHost and renders it in the Aspire view', async () => {
        await openAspireView();
        await waitForWorkspaceAppHost();
        const stateFile = await waitForRepositoryIdle();
        const label = getTreeAppHostLabel(stateFile.state);
        await openAspireView();

        assert.deepStrictEqual(await waitForAppHostsTreePath([label, 'Run AppHost']), [label, 'Run AppHost']);
        assert.ok(stateFile.state.workspaceAppHostCandidatePaths.length >= 1);
    });

    test('does not activate the Aspire view when the window reloads with Explorer selected', async () => {
        await openAspireView();
        await waitForRepositoryIdle();
        await waitForWorkspaceAppHost();
        await executeE2eControlCommand({ name: 'openFile', filePath: getPrimaryAppHostProjectPath() });

        try {
            await executeCommandFromPalette('workbench.view.explorer');
            await reloadWorkspaceForE2E();
            await waitForRepositoryIdle();
            await waitForWorkspaceAppHost();

            const visibleSectionTitles = await observeVisibleSideBarSectionTitles();
            assert.ok(
                !visibleSectionTitles.includes('AppHosts'),
                `Aspire stole sidebar focus after reload. Visible sections: ${visibleSectionTitles.join(', ')}`);
        } finally {
            await executeE2eControlCommand({ name: 'closeAllEditors' });
        }
    });

    test('owns at most one ps follower through view, editor, settings, and reload transitions', async () => {
        await openAspireView();
        await waitForWorkspaceAppHost();
        await waitForRepositoryIdle();

        const pollingSetting = 'aspire.appHostsPollingInterval';
        const settings: unknown = JSON.parse(fs.readFileSync(getWorkspaceSettingsPath(), 'utf8'));
        assert.ok(settings !== null && typeof settings === 'object' && !Array.isArray(settings));
        const previousPollingInterval = pollingSetting in settings ? settings[pollingSetting] : undefined;
        let observationFailure: unknown;
        const liveFollowers = () => {
            const live = getPsFollowProcesses()
                .filter(record => !record.exited && isProcessAlive(record.pid));
            assert.ok(live.length <= 1, `Overlapping owned ps followers: ${JSON.stringify(live)}`);
            return live;
        };
        const observe = setInterval(() => {
            try {
                liveFollowers();
            } catch (error) {
                // Timers cannot reject the awaited UI operation. Preserve and surface the first
                // failure at its next boundary instead of losing a short-lived overlap.
                observationFailure ??= error;
            }
        }, 10);
        const waitForFollowers = async (count: number, minimumInvocations = 0) => {
            await waitForExtensionState(() => {
                if (observationFailure !== undefined) {
                    throw observationFailure;
                }
                const live = liveFollowers();
                return live.length === count
                    && getPsFollowProcesses().length >= minimumInvocations;
            }, `${count} owned ps follower(s) after at least ${minimumInvocations} starts`, 30_000);
        };

        try {
            await executeE2eControlCommand({ name: 'closeAllEditors' });
            await openAspireView();
            await waitForRepositoryIdle();
            writeWorkspaceSetting(pollingSetting, 1000);
            await waitForFollowers(1);

            await executeCommandFromPalette('workbench.view.explorer');
            await waitForFollowers(0);
            await openAspireView();
            await waitForFollowers(1);
            await executeE2eControlCommand({ name: 'switchToGlobalView' });
            await waitForFollowers(1);
            await executeE2eControlCommand({ name: 'switchToWorkspaceView' });
            await waitForFollowers(1);

            await executeE2eControlCommand({ name: 'openFile', filePath: getPrimaryAppHostProjectPath() });
            await executeE2eControlCommand({ name: 'openFile', filePath: getWorkspaceSettingsPath() });
            await executeCommandFromPalette('workbench.view.explorer');
            await waitForFollowers(0);
            await executeE2eControlCommand({ name: 'closeAllEditors' });
            await waitForFollowers(0);

            await openAspireView();
            await waitForFollowers(1);
            const startsBeforeSettingsChange = getPsFollowProcesses().length;
            writeWorkspaceSetting(pollingSetting, 1100);
            await waitForFollowers(1, startsBeforeSettingsChange + 1);

            await executeE2eControlCommand({ name: 'openFile', filePath: getPrimaryAppHostProjectPath() });
            await executeCommandFromPalette('workbench.view.explorer');
            const previousOwner = liveFollowers();
            const previousStarts = getPsFollowProcesses().length;
            await reloadWorkspaceForE2E();
            await waitForExtensionState(() => previousOwner.every(previous =>
                getPsFollowProcesses().some(current => current.id === previous.id && current.exited)),
            'previous extension-host ps followers to exit', 30_000);
            await waitForFollowers(1, previousStarts + 1);
            await executeE2eControlCommand({ name: 'closeAllEditors' });
            await waitForFollowers(0);
            assert.strictEqual(observationFailure, undefined);
        } finally {
            try {
                await runE2eTeardown([
                    () => executeE2eControlCommand({ name: 'closeAllEditors' }),
                    () => executeCommandFromPalette('workbench.view.explorer'),
                    async () => { writeWorkspaceSetting(pollingSetting, previousPollingInterval); },
                    async () => {
                        await reloadWorkspaceForE2E();
                        await waitForWorkspaceAppHost();
                        await waitForFollowers(0);
                    },
                ], 'ps follower lifecycle cleanup failed.');
            } finally {
                clearInterval(observe);
            }
        }
    });

    test('shows streamed candidates while AppHost discovery is still running', async () => {
        await openAspireView();
        await waitForWorkspaceAppHost();

        await setE2eCliPathForE2E(writeStreamingDiscoveryCliWrapper(15_000));
        const invocationCountBefore = getCommandInvocationCount('aspire-vscode.refreshAppHosts');
        await executeE2eControlCommand({ name: 'refreshAppHosts' }, { waitFor: 'started' });

        const partialState = await waitForExtensionState(
            file => file.state.isWorkspaceAppHostDiscoveryComplete === false &&
                file.state.workspaceAppHostCandidatePaths.some(candidatePath => isSamePath(candidatePath, getPrimaryAppHostProjectPath())),
            'streamed AppHost candidate before discovery completes',
            30000);
        assert.strictEqual(partialState.state.isWorkspaceAppHostDiscoveryComplete, false);
        await openAspireView();
        const partialLabel = getTreeAppHostLabel(partialState.state);
        assert.deepStrictEqual(await waitForAppHostsTreePath([partialLabel]), [partialLabel]);
        await waitForWorkbenchText('Discovering AppHosts...');
        // Discovery progress must render in the status bar. A progress notification stays on screen
        // for as long as discovery runs and cannot be dismissed
        // (https://github.com/microsoft/aspire/issues/19036).
        const notificationMessages = await getNotificationMessages();
        assert.deepStrictEqual(
            notificationMessages.filter(message => message.includes('Discovering AppHosts')),
            [],
            `AppHost discovery progress must not use a notification. Notifications: ${JSON.stringify(notificationMessages)}`);

        await waitForCommandOutcome('aspire-vscode.refreshAppHosts', 'success', 30000, invocationCountBefore);
        const finalState = await waitForRepositoryIdle();
        assert.strictEqual(finalState.state.isWorkspaceAppHostDiscoveryComplete, true);
        assert.ok(finalState.state.workspaceAppHostCandidatePaths.some(candidatePath => isSamePath(candidatePath, getPrimaryAppHostProjectPath())));
    });

    test('file changes queue one rediscovery', async () => {
        await openAspireView();
        await waitForWorkspaceAppHost();

        const wrapper = writeTrackedStreamingDiscoveryCliWrapper();
        await setE2eCliPathForE2E(wrapper.cliPath);
        const invocationCountBefore = getCommandInvocationCount('aspire-vscode.refreshAppHosts');
        await executeE2eControlCommand({ name: 'refreshAppHosts' }, { waitFor: 'started' });
        await waitForExtensionState(
            file => file.state.isWorkspaceAppHostDiscoveryComplete === false,
            'streaming AppHost discovery to start');

        for (let i = 0; i < 3; i++) {
            touchPrimaryAppHostProject();
            await new Promise(resolve => setTimeout(resolve, 400));
        }

        await waitForCommandOutcome('aspire-vscode.refreshAppHosts', 'success', 30000, invocationCountBefore);
        await waitForRepositoryIdle();
        assert.strictEqual(getCliWrapperInvocationCount(wrapper.invocationLogPath), 2);
    });

    test('refresh shows loading until an AppHost appears', async () => {
        await openAspireView();
        await waitForWorkspaceAppHost();

        await setE2eCliPathForE2E(writeStreamingDiscoveryCliWrapper());
        const invocationCountBefore = getCommandInvocationCount('aspire-vscode.refreshAppHosts');
        await executeE2eControlCommand({ name: 'refreshAppHosts' }, { waitFor: 'started' });

        await waitForWorkspaceRediscoveryLoading('workspace AppHost refresh loading state');

        const candidateState = await waitForExtensionState(
            file => !file.state.isRepositoryLoading
                && file.state.isWorkspaceAppHostDiscoveryComplete === false
                && file.state.workspaceAppHostCandidatePaths.some(candidatePath => isSamePath(candidatePath, getPrimaryAppHostProjectPath())),
            'first streamed AppHost candidate to clear refresh loading',
            30000);
        assert.strictEqual(candidateState.state.isRepositoryLoading, false);

        await waitForCommandOutcome('aspire-vscode.refreshAppHosts', 'success', 30000, invocationCountBefore);
        await waitForRepositoryIdle();
    });

    test('global refresh pulls authoritative AppHost state without workspace discovery', async () => {
        await openAspireView();
        await waitForRepositoryIdle();
        await executeE2eControlCommand({ name: 'switchToGlobalView' });
        await waitForExtensionState(
            file => file.state.viewMode === 'global' && !file.state.isRepositoryLoading,
            'global AppHost view to become idle');

        const wrapper = writeTrackedDelayedPsCliWrapper();
        await setE2eCliPathForE2E(wrapper.cliPath);
        await executeE2eControlCommand({ name: 'globalRefreshAppHosts' }, { waitFor: 'started' });

        const loadingState = await waitForExtensionState(
            file => file.state.viewMode === 'global' && file.state.isRepositoryLoading,
            'global AppHost refresh loading state',
            30000);
        assert.strictEqual(loadingState.state.isRepositoryLoading, true);
        await waitForWorkbenchText('Searching for AppHosts...', 30000);

        const freshState = await waitForExtensionState(
            file => file.state.viewMode === 'global' && !file.state.isRepositoryLoading,
            'fresh global AppHost state',
            30000);
        assert.strictEqual(freshState.state.isRepositoryLoading, false);

        const invocations = getCliWrapperInvocations(wrapper.invocationLogPath);
        assert.ok(
            invocations.some(args => args[0] === 'ps' && !args.includes('--follow')),
            'global refresh should pull an authoritative ps snapshot');
        assert.ok(
            invocations.every(args => args[0] !== 'ls'),
            'global refresh should not start workspace discovery');
    });

    test('global refresh clears loading after switching to the workspace view', async () => {
        await openAspireView();
        await waitForRepositoryIdle();
        await executeE2eControlCommand({ name: 'switchToGlobalView' });
        await waitForExtensionState(
            file => file.state.viewMode === 'global' && !file.state.isRepositoryLoading,
            'global AppHost view to become idle');

        const psGate = writeGatedPsCliWrapper();
        try {
            await setE2eCliPathForE2E(psGate.cliPath);
            await executeE2eControlCommand({ name: 'globalRefreshAppHosts' }, { waitFor: 'started' });
            await waitForExtensionState(
                file => file.state.viewMode === 'global' && file.state.isRepositoryLoading,
                'global AppHost refresh loading state',
                30000);

            await executeE2eControlCommand({ name: 'switchToWorkspaceView' });
            const workspaceLoadingState = await waitForExtensionState(
                file => file.state.viewMode === 'workspace' && file.state.isRepositoryLoading,
                'workspace view to retain the shared ps refresh loading state',
                30000);
            assert.strictEqual(workspaceLoadingState.state.isRepositoryLoading, true);
        }
        finally {
            // The shared ps refresh stays in flight until this release, however slow the view switch is.
            psGate.releasePsSnapshot();
        }

        const freshWorkspaceState = await waitForExtensionState(
            file => file.state.viewMode === 'workspace' && !file.state.isRepositoryLoading,
            'fresh ps snapshot to clear workspace loading',
            30000);
        assert.strictEqual(freshWorkspaceState.state.isRepositoryLoading, false);

        await executeE2eControlCommand({ name: 'switchToGlobalView' });
        const freshGlobalState = await waitForExtensionState(
            file => file.state.viewMode === 'global' && !file.state.isRepositoryLoading,
            'completed ps snapshot to clear hidden global loading',
            30000);
        assert.strictEqual(freshGlobalState.state.isRepositoryLoading, false);
    });

    test('running AppHosts appear before slow discovery results', async () => {
        await openAspireView();
        await waitForRepositoryIdle();
        const discovered = await waitForWorkspaceAppHost();
        const appHostPath = discovered.state.workspaceAppHostPath ?? getPrimaryAppHostProjectPath();
        const appHostLabel = getTreeAppHostLabel(discovered.state);
        await openAspireView();

        const runInvocationBefore = getCommandInvocationCount('aspire-vscode.runAppHost');
        await executeE2eControlCommand({ name: 'runAppHost', appHostPath }, { waitFor: 'started' });
        await waitForCommandOutcome('aspire-vscode.runAppHost', 'success', 60000, runInvocationBefore);
        // Match the E2E runner's CLI startup budget so CI contention cannot make the test abandon a
        // launch that the CLI still legitimately considers in progress.
        const running = await waitForRunningAppHost(cliStartupTimeoutMs);
        const runningAppHost = findRunningAppHost(running.state);
        assert.ok(runningAppHost);
        const authoritativeSnapshotAppHostPid = runningAppHost.appHostPid + 1_000_000;

        // Gate both refresh paths so the running AppHost can be asserted before workspace
        // discovery produces a candidate, without depending on the transient loading state.
        const discoveryGate = writeGatedStreamingDiscoveryCliWrapper(runningAppHost.appHostPath, authoritativeSnapshotAppHostPid);
        await setE2eCliPathForE2E(discoveryGate.cliPath);
        const invocationCountBefore = getCommandInvocationCount('aspire-vscode.refreshAppHosts');
        try {
            await startAppHostsSectionTextTransition([appHostLabel], /\(\d+ resources\)/);
            await executeE2eControlCommand({ name: 'refreshAppHosts' }, { waitFor: 'started' });

            await discoveryGate.waitForPsSnapshotRequest();
            await discoveryGate.waitForLsCandidateRequest();
            const snapshotReleasedAt = Date.now();
            discoveryGate.releasePsSnapshot();
            const runningBeforeDiscovery = await waitForExtensionState(
                file => file.state.isWorkspaceAppHostDiscoveryComplete === false
                    && file.state.isRepositoryLoading === false
                    && file.state.workspaceAppHostCandidatePaths.length === 0
                    && findRunningAppHost(file.state)?.appHostPid === authoritativeSnapshotAppHostPid,
                'fresh running AppHost snapshot before workspace discovery produces a candidate',
                30000);
            assert.ok(findRunningAppHost(runningBeforeDiscovery.state));

            // The idle row already contains the AppHost label. Requiring its resource-count
            // description proves VS Code rendered the fresh snapshot before discovery is released.
            await waitForAppHostsSectionTextAfterTransition([appHostLabel], /\(\d+ resources\)/, snapshotReleasedAt);

            discoveryGate.releaseLsCandidate();
            const candidateAfterRunning = await waitForExtensionState(
                file => file.state.isWorkspaceAppHostDiscoveryComplete === false
                    && file.state.workspaceAppHostCandidatePaths.some(candidatePath => isSamePath(candidatePath, getPrimaryAppHostProjectPath()))
                    && findRunningAppHost(file.state) !== undefined,
                'streamed workspace AppHost candidate after the running AppHost is restored',
                30000);
            assert.strictEqual(candidateAfterRunning.state.isRepositoryLoading, false);

            await waitForCommandOutcome('aspire-vscode.refreshAppHosts', 'success', 30000, invocationCountBefore);
            await waitForRepositoryIdle();
        } finally {
            await runE2eTeardown([
                () => cancelAppHostsSectionTextTransition(),
                () => discoveryGate.releasePsSnapshot(),
                () => discoveryGate.releaseLsCandidate(),
            ], 'Running-before-discovery E2E cleanup failed.');
        }
    });

    test('clicking the Path tree item copies the AppHost path and shows a confirmation notification', async () => {
        await openAspireView();
        await waitForRepositoryIdle();
        await snapshotClipboardForE2E();
        const discovered = await waitForWorkspaceAppHost();
        const appHostLabel = getTreeAppHostLabel(discovered.state);
        const section = await openAspireView();

        // The Path row only appears under an idle (non-running) workspace AppHost item, so exercise
        // it before starting the AppHost. See https://github.com/microsoft/aspire/issues/18578.
        const idleItem = await waitForTreeItem(section, appHostLabel);
        await idleItem.expand();

        for (const actionLabel of ['Deploy AppHost', 'Publish AppHost', 'Run pipeline step', 'Debug pipeline step']) {
            assert.ok(await waitForChildTreeItem(idleItem, actionLabel), `Expected '${actionLabel}' under the idle AppHost.`);
        }

        // Labels below match loc/strings.ts (appHostPathLabel / appHostPathCopiedToClipboard); the
        // E2E host runs in English so the literals are stable, mirroring other tree-item labels
        // asserted in this suite (e.g. 'Run AppHost').
        const pathItem = await waitForChildTreeItem(idleItem, 'Path');
        await captureWorkspaceAppHostPathClipboardExpectationForE2E();
        await pathItem.click();

        // The notification only fires after a successful copy, so its appearance proves the click
        // routed through aspire-vscode.copyAppHostPath rather than reading a stale clipboard value.
        await waitForNotificationMessage('AppHost path copied to clipboard.');
        await assertClipboardMatchesLastExpectationForE2E();
    });

    test('runs, shows resources and dashboard state, routes resource commands, and stops from the tree', async () => {
        await openAspireView();
        await waitForRepositoryIdle();
        const discovered = await waitForWorkspaceAppHost();
        const appHostLabel = getTreeAppHostLabel(discovered.state);
        let section = await openAspireView();

        const idleItem = await waitForTreeItem(section, appHostLabel);
        await idleItem.expand();
        await clickTreeItem(section, 'Run AppHost');
        await waitForCommandOutcome('aspire-vscode.runAppHost', 'success');

        const running = await waitForRunningAppHost();
        assert.ok(running.state.appHosts.length >= 1 || running.state.workspaceAppHost);

        const workerState = await waitForResource('e2e-worker');
        const dashboard = await waitForDashboardUrl();
        assert.ok(dashboard.dashboardUrl?.startsWith('http'));

        section = await openAspireView();
        const runningItem = await waitForTreeItem(section, appHostLabel);
        await runningItem.expand();
        const workerItem = await waitForTreeItem(section, 'e2e-worker');
        assert.ok(workerItem);
        assert.ok(getResources(workerState.state).some(resource => (resource.displayName ?? resource.name) === 'e2e-worker'));

        // The resource row ends with the CLI-reported source. For a project resource that is the
        // project file name, so the row identifies what the resource actually runs without
        // rendering an absolute path. Waiting on the description also pins the segment order
        // (type, state, then source) rather than just the presence of the file name.
        const workerDescription = await waitForTreeItemDescription(
            section,
            'e2e-worker',
            'Project · Running · AspireE2E.Worker.csproj');
        assert.strictEqual(await workerDescription.getDescription(), 'Project · Running · AspireE2E.Worker.csproj');

        // "Collapse all resources" collapses and keeps the selected resource, and leaves the AppHost open.
        const expandedWorker = await clickTreeItem(section, 'e2e-worker');
        await expandedWorker.expand();
        assert.strictEqual(await expandedWorker.isExpanded(), true);
        const appHostMenu = await openTreeItemContextMenu(section, appHostLabel);
        await appHostMenu.select('Collapse all resources');
        await waitForCommandOutcome('aspire-vscode.collapseAll', 'success');
        await waitForTreeItemState(section, 'e2e-worker', { expanded: false, selected: true });
        await waitForTreeItemState(section, appHostLabel, { expanded: true });

        await executeE2eControlCommand({ name: 'executeResourceCommand', resourceName: 'e2e-worker' }, { waitFor: 'started' });
        await cancelActiveInput();
        await waitForCommandOutcome('aspire-vscode.executeResourceCommand', 'canceled');

        await setTerminalCommandExecutionSuppressedForE2E(true);
        try {
            await executeE2eControlCommand(
                { name: 'stopAppHost', appHostPath: discovered.state.workspaceAppHostPath ?? getPrimaryAppHostProjectPath() },
                { waitFor: 'started' });
            await waitForCommandOutcome('aspire-vscode.stopAppHost', 'success');
            await waitForNoDebugSessions();
            await waitForNoRunningAppHost();
        } finally {
            await setTerminalCommandExecutionSuppressedForE2E(false);
        }
    });

    async function waitForWorkspaceRediscoveryLoading(description: string): Promise<void> {
        const loadingState = await waitForExtensionState(
            file => file.state.isRepositoryLoading
                && file.state.isWorkspaceAppHostDiscoveryComplete === false
                && file.state.workspaceAppHostPath === undefined
                && file.state.workspaceAppHostCandidatePaths.length === 0,
            description,
            30000);
        assert.strictEqual(loadingState.state.isRepositoryLoading, true);

        const loadingText = await waitForWorkbenchText('Searching for AppHosts...', 30000);
        assert.ok(!loadingText.includes('No Aspire AppHosts detected in this workspace.'));
    }

    test('workspace view return clears stale stopped AppHost after returning to Aspire view', async () => {
        await openAspireView();
        await waitForRepositoryIdle();
        const discovered = await waitForWorkspaceAppHost();
        const appHostPath = discovered.state.workspaceAppHostPath ?? getPrimaryAppHostProjectPath();

        await executeE2eControlCommand({ name: 'switchToWorkspaceView' });

        // Prior tests can leave a debug session attached to the same AppHost path.
        // Normalize to a no-debug/no-running baseline before validating stale-state clearing.
        await executeE2eControlCommand({ name: 'stopDebugging' });
        await waitForNoDebugSessions(120000);
        await stopAppHostIfRunning(appHostPath);
        await waitForNoRunningAppHost(120000, appHostPath);

        await executeE2eControlCommand({ name: 'runAppHost', appHostPath }, { waitFor: 'started' });
        await waitForCommandOutcome('aspire-vscode.runAppHost', 'success');
        await waitForRunningAppHost();

        await executeCommandFromPalette('workbench.view.explorer');
        await stopAppHostIfRunning(appHostPath);

        await openAspireView();
        await waitForNoRunningAppHost(120000, appHostPath);
    });

    test('global view return clears stale stopped AppHost after returning to Aspire view', async () => {
        await openAspireView();
        await waitForRepositoryIdle();
        const discovered = await waitForWorkspaceAppHost();
        const appHostPath = discovered.state.workspaceAppHostPath ?? getPrimaryAppHostProjectPath();

        await executeE2eControlCommand({ name: 'switchToGlobalView' });

        // Prior tests can leave a debug session attached to the same AppHost path.
        // Normalize to a no-debug/no-running baseline before validating stale-state clearing.
        await executeE2eControlCommand({ name: 'stopDebugging' });
        await waitForNoDebugSessions(120000);
        await stopAppHostIfRunning(appHostPath);
        await waitForNoRunningAppHost(120000, appHostPath);

        await executeE2eControlCommand({ name: 'runAppHost', appHostPath }, { waitFor: 'started' });
        await waitForCommandOutcome('aspire-vscode.runAppHost', 'success');
        await waitForRunningAppHost();

        await executeCommandFromPalette('workbench.view.explorer');
        await stopAppHostIfRunning(appHostPath);

        await openAspireView();
        await waitForNoRunningAppHost(120000, appHostPath);
    });
});

function getCliStartupTimeoutMs(): number {
    // run-e2e.js forwards the effective CLI timeout as a positive integer number of seconds,
    // for example ASPIRE_CLI_START_TIMEOUT=300.
    const configuredSeconds = Number(process.env.ASPIRE_CLI_START_TIMEOUT);
    if (!Number.isInteger(configuredSeconds) || configuredSeconds <= 0) {
        throw new Error(`ASPIRE_CLI_START_TIMEOUT must be a positive integer for AppHost tree E2E tests. Got '${process.env.ASPIRE_CLI_START_TIMEOUT ?? '<unset>'}'.`);
    }

    return configuredSeconds * 1000;
}
