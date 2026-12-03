import * as assert from 'assert';
import * as fs from 'fs';
import * as path from 'path';
import { getBrowserDebugSessions, getCommandInvocationCount, getDebugConsoleOutputCount, getDebugLaunchCount, getStoppingPathEventCount, getTreeAppHostLabel, isSamePath, waitForAppHostLaunching, waitForBrowserDebugSession, waitForCommandOutcome, waitForDebugConsoleOutput, waitForDebugDashboardUrl, waitForDebugLaunch, waitForDebugSessionStartup, waitForExtensionState, waitForHttpText, waitForNoBrowserDebugSessions, waitForNoDebugSessions, waitForNoRunningAppHost, waitForRepositoryIdle, waitForRunningAppHost, waitForStoppingPathEvent, waitForWorkspaceAppHost } from './helpers/assertions';
import { VSBrowser } from './helpers/extester';
import { executeE2eControlCommand, resetDashboardDefaultChangedNotificationForE2E, restoreWorkspaceCliPath, runE2eTeardown, setCliUnavailableForE2E, setShowStatusDelayForE2E, stopPrimaryAppHostIfRunning, writeFileWithRetry, writeWorkspaceSetting } from './helpers/fixtures';
import { getPrimaryAppHostProjectPath } from './helpers/paths';
import { dismissModalDialogIfPresent, getNotificationMessages, openAspireView, waitForEditorTitle, waitForNotificationMessage, waitForTreeItem, waitForWorkbenchTextAfterIntegratedBrowserNavigation } from './helpers/vscode';

suite('Aspire debug dashboard E2E', function () {
    this.timeout(240000);

    const debugDashboardBrowserTestTimeoutMs = 900000;
    const debugDashboardTeardownTimeoutMs = 900000;
    let requireBrowserDebugSessionCleanup = false;

    teardown(async function () {
        this.timeout(debugDashboardTeardownTimeoutMs);
        // The Aspire session ending does not prove that VS Code stopped its child browser session,
        // which previously left orphaned dashboard browsers behind (https://github.com/microsoft/aspire/issues/19289).
        // Keep this assertion in teardown so its cleanup budget cannot hide the original launch error.
        const failOnBrowserDebugSessionCleanup = requireBrowserDebugSessionCleanup;
        requireBrowserDebugSessionCleanup = false;

        await runE2eTeardown([
            // Initial launch failures are reported by the browser-start assertion.
            // Teardown also checks after stopping the browser; late dialogs are dismissed
            // to unblock the workbench, not used as a second launch-success assertion.
            () => failOnBrowserDebugSessionCleanup
                ? dismissModalDialogIfPresent('Cancel', 10000, 'dashboard-debug-launch-failure', 'Unable to launch browser')
                : undefined,
            () => setCliUnavailableForE2E(false),
            () => setShowStatusDelayForE2E(undefined),
            () => resetDashboardDefaultChangedNotificationForE2E(),
            () => writeWorkspaceSetting('aspire.dashboardBrowser', undefined),
            () => writeWorkspaceSetting('aspire.enableAspireDashboardAutoLaunch', undefined),
            () => restoreWorkspaceCliPath(),
            () => executeE2eControlCommand({ name: 'stopDebugging' }),
            () => stopPrimaryAppHostIfRunning(),
            () => failOnBrowserDebugSessionCleanup
                ? waitForNoDebugSessions()
                : waitForNoDebugSessions().catch(() => undefined),
            () => failOnBrowserDebugSessionCleanup
                ? waitForNoBrowserDebugSessions()
                : waitForNoBrowserDebugSessions(15000).catch(() => undefined),
            () => failOnBrowserDebugSessionCleanup
                ? dismissModalDialogIfPresent('Cancel', 10000, 'dashboard-debug-launch-failure', 'Unable to launch browser')
                : undefined,
            () => waitForNoRunningAppHost().catch(() => undefined),
        ], 'Debug dashboard E2E teardown failed.');
    });

    test('debugs the AppHost with unconfigured dashboard launch defaults', async () => {
        await openAspireView();
        await resetDashboardDefaultChangedNotificationForE2E();
        await waitForRepositoryIdle();
        const discovered = await waitForWorkspaceAppHost();
        const appHostPath = discovered.state.workspaceAppHostPath ?? getPrimaryAppHostProjectPath();

        const before = getCommandInvocationCount('aspire-vscode.debugAppHost');
        await executeE2eControlCommand({ name: 'debugAppHost', appHostPath }, { waitFor: 'started' });
        await waitForCommandOutcome('aspire-vscode.debugAppHost', 'success', 60000, before);

        await waitForDebugSessionStartup();
        await waitForDebugConsoleOutput('Dashboard:', appHostPath, 120000);
        const dashboardUrl = await waitForDashboardLoginUrl(appHostPath);
        // Probing the origin proves the dashboard endpoint is available without trying to
        // authenticate through the one-time login URL. A 200 from the dashboard host is enough
        // for this regression: the unconfigured default must not auto-open, but the dashboard
        // URL must still be emitted for the panel/debug console path.
        await waitForHttpText(new URL(dashboardUrl).origin, 'Aspire', 120000);
        await waitForNotificationMessage('The Aspire Dashboard does not open automatically', 60000);

        await executeE2eControlCommand({ name: 'stopDebugging' });
        await waitForNoDebugSessions();
    });

    test('debugs the AppHost and opens the dashboard in the integrated browser', async () => {
        writeWorkspaceSetting('aspire.dashboardBrowser', 'integratedBrowser');

        await openAspireView();
        await waitForRepositoryIdle();
        const discovered = await waitForWorkspaceAppHost();
        const appHostLabel = getTreeAppHostLabel(discovered.state);
        const section = await openAspireView();

        const idleItem = await waitForTreeItem(section, appHostLabel);
        await idleItem.expand();
        await waitForTreeItem(section, 'Debug AppHost');
        const appHostPath = discovered.state.workspaceAppHostPath ?? getPrimaryAppHostProjectPath();
        const before = getCommandInvocationCount('aspire-vscode.debugAppHost');
        await executeE2eControlCommand({ name: 'debugAppHost', appHostPath }, { waitFor: 'started' });
        await waitForAppHostLaunching(appHostPath);
        await waitForCommandOutcome('aspire-vscode.debugAppHost', 'success', 60000, before);

        await waitForDebugSessionStartup();
        const dashboard = await waitForDebugDashboardUrl();
        const dashboardUrl = dashboard.state.debugSessions.find(session => session.dashboardUrl?.startsWith('http'))?.dashboardUrl;
        assert.ok(dashboardUrl);

        await waitForHttpText(dashboardUrl, 'Aspire', 120000, new URL(dashboardUrl).origin);
        if (process.platform === 'win32') {
            // Chromium webview text extraction is unreliable on hosted Windows runners after
            // integrated-browser navigation. The HTTP probe above proves the dashboard rendered
            // content, and Windows keeps the editor-title assertion as a weaker UI check.
            assert.ok((await waitForEditorTitle(new URL(dashboardUrl).host, 120000, { matchCase: false })).toLowerCase().includes(new URL(dashboardUrl).host.toLowerCase()));
        }
        else {
            const dashboardHost = new URL(dashboardUrl).host;
            const browserText = await waitForWorkbenchTextAfterIntegratedBrowserNavigation(['Resources', dashboardHost]);
            assert.ok(browserText.includes('Resources') || browserText.includes(dashboardHost));
        }

        await executeE2eControlCommand({ name: 'stopDebugging' });
        await waitForNoDebugSessions();
    });

    test('starts the AppHost without waiting for the dashboard debug browser and closes the browser on Windows', async function () {
        this.timeout(debugDashboardBrowserTestTimeoutMs);

        if (process.platform !== 'win32') {
            this.skip();
        }

        requireBrowserDebugSessionCleanup = true;
        writeWorkspaceSetting('aspire.dashboardBrowser', 'debugChrome');

        await openAspireView();
        await waitForRepositoryIdle();
        const discovered = await waitForWorkspaceAppHost();
        const appHostPath = discovered.state.workspaceAppHostPath ?? getPrimaryAppHostProjectPath();

        const before = getCommandInvocationCount('aspire-vscode.debugAppHost');
        await executeE2eControlCommand({ name: 'debugAppHost', appHostPath }, { waitFor: 'started' });
        await waitForCommandOutcome('aspire-vscode.debugAppHost', 'success', 60000, before);

        await waitForDebugSessionStartup();

        // The debug browser is only launched once the dashboard URL is known, so wait for that
        // milestone separately. Folding both waits into one budget makes a slow dashboard start
        // look like a missing browser session.
        await waitForDebugDashboardUrl();

        const browserSession = await waitForBrowserDebugSession();

        assert.deepStrictEqual(
            getBrowserDebugSessions().filter(session => session.parentSessionType === 'aspire').map(session => ({ id: session.id, type: session.type })),
            [{ id: browserSession.id, type: 'pwa-chrome' }]);
    });

    test('workspace debug stop removes running apphost', async () => {
        await waitForRepositoryIdle();
        const discovered = await waitForWorkspaceAppHost();
        const appHostPath = discovered.state.workspaceAppHostPath ?? getPrimaryAppHostProjectPath();

        await executeE2eControlCommand({ name: 'switchToWorkspaceView' });

        const beforeDebug = getCommandInvocationCount('aspire-vscode.debugAppHost');
        await executeE2eControlCommand({ name: 'debugAppHost', appHostPath }, { waitFor: 'started' });
        await waitForCommandOutcome('aspire-vscode.debugAppHost', 'success', 60000, beforeDebug);
        await waitForDebugSessionStartup(appHostPath);
        await waitForRunningAppHost();

        await setShowStatusDelayForE2E(2500);
        try {
            const beforeStoppingPathEvent = getStoppingPathEventCount();
            await executeE2eControlCommand({ name: 'stopDebugging' }, { waitFor: 'started' });
            await waitForStoppingPathEvent(appHostPath, 'entered', beforeStoppingPathEvent, 120000);
            await waitForNoDebugSessions();
            await waitForNoRunningAppHost(120000, appHostPath);
            await waitForExtensionState(
                file => !file.state.stoppingPaths.some(stoppingPath => isSamePath(stoppingPath, appHostPath)),
                `AppHost '${appHostPath}' to leave stopping state`,
                120000);
        } finally {
            await setShowStatusDelayForE2E(undefined);
        }
    });

    test('global debug stop removes running apphost', async () => {
        await openAspireView();
        await waitForRepositoryIdle();
        const discovered = await waitForWorkspaceAppHost();
        const appHostPath = discovered.state.workspaceAppHostPath ?? getPrimaryAppHostProjectPath();

        await executeE2eControlCommand({ name: 'switchToGlobalView' });

        const beforeDebug = getCommandInvocationCount('aspire-vscode.debugAppHost');
        await executeE2eControlCommand({ name: 'debugAppHost', appHostPath }, { waitFor: 'started' });
        await waitForCommandOutcome('aspire-vscode.debugAppHost', 'success', 60000, beforeDebug);
        await waitForDebugSessionStartup(appHostPath);
        await waitForRunningAppHost();

        await setShowStatusDelayForE2E(2500);
        try {
            const beforeStoppingPathEvent = getStoppingPathEventCount();
            await executeE2eControlCommand({ name: 'stopDebugging' }, { waitFor: 'started' });
            await waitForStoppingPathEvent(appHostPath, 'entered', beforeStoppingPathEvent, 120000);
            await waitForNoDebugSessions();
            await waitForNoRunningAppHost(120000, appHostPath);
            await waitForExtensionState(
                file => !file.state.stoppingPaths.some(stoppingPath => isSamePath(stoppingPath, appHostPath)),
                `AppHost '${appHostPath}' to leave stopping state`,
                120000);
        } finally {
            await setShowStatusDelayForE2E(undefined);
        }
    });

    test('publish session completion does not mark a running AppHost as stopping', async () => {
        await openAspireView();
        await waitForRepositoryIdle();
        const discovered = await waitForWorkspaceAppHost();
        const appHostPath = discovered.state.workspaceAppHostPath ?? getPrimaryAppHostProjectPath();
        const originalProjectContents = fs.readFileSync(appHostPath, 'utf8');
        const projectContentsWithoutAppHostExe = originalProjectContents.replace(
            '<PropertyGroup>',
            '<PropertyGroup>\n    <UseAppHost>false</UseAppHost>');
        assert.notStrictEqual(projectContentsWithoutAppHostExe, originalProjectContents, 'Expected the AppHost project to contain a PropertyGroup.');

        await executeE2eControlCommand({ name: 'switchToWorkspaceView' });

        const beforeDebug = getCommandInvocationCount('aspire-vscode.debugAppHost');
        try {
            // Publish rebuilds the AppHost while its debug session is running. On Windows the
            // generated apphost.exe is locked by that process, so run this fixture through its DLL.
            writeFileWithRetry(appHostPath, projectContentsWithoutAppHostExe);
            await executeE2eControlCommand({ name: 'debugAppHost', appHostPath }, { waitFor: 'started' });
            await waitForCommandOutcome('aspire-vscode.debugAppHost', 'success', 60000, beforeDebug);
            await waitForDebugSessionStartup(appHostPath);
            await waitForRunningAppHost();

            const beforeDebugLaunch = getDebugLaunchCount();
            await setShowStatusDelayForE2E(2500);
            const beforePublish = getCommandInvocationCount('aspire-vscode.publishAppHost');
            await executeE2eControlCommand({ name: 'publishAppHostAction', appHostPath }, { waitFor: 'started', timeoutMs: 30000 });
            await waitForCommandOutcome('aspire-vscode.publishAppHost', 'success', 60000, beforePublish);
            await waitForDebugLaunch(
                event => event.command === 'publish' && event.appHostPath !== undefined && isSamePath(event.appHostPath, appHostPath),
                `publish launch for AppHost '${appHostPath}'`,
                30000,
                beforeDebugLaunch);
            await waitForDebugConsoleOutput('publish completed successfully', appHostPath, 120000);
            await waitForExtensionState(
                file =>
                    file.state.debugSessions.length === 1 &&
                    file.state.debugSessions.some(session => session.appHostPath !== undefined && isSamePath(session.appHostPath, appHostPath) && session.startupCompleted) &&
                    !file.state.stoppingPaths.some(stoppingPath => isSamePath(stoppingPath, appHostPath)),
                `AppHost '${appHostPath}' to remain running without entering stopping state after publish`,
                30000);
        } finally {
            await setShowStatusDelayForE2E(undefined);
            writeFileWithRetry(appHostPath, originalProjectContents);
        }

        await executeE2eControlCommand({ name: 'stopDebugging' });
        await waitForNoDebugSessions();
        await waitForNoRunningAppHost(120000, appHostPath);
    });

    test('surfaces AppHost build failure logs in the debug console when the CLI exits after a build failure', async function () {
        if (process.env.ASPIRE_EXTENSION_E2E_SKIP_CURRENT_CLI_REGRESSIONS === 'true') {
            return;
        }

        await openAspireView();
        await waitForRepositoryIdle();
        const discovered = await waitForWorkspaceAppHost();
        const appHostPath = discovered.state.workspaceAppHostPath ?? getPrimaryAppHostProjectPath();
        const appHostSourcePath = path.join(path.dirname(appHostPath), 'AppHost.cs');
        const originalSource = fs.readFileSync(appHostSourcePath, 'utf8');
        const beforeDebugConsoleOutput = getDebugConsoleOutputCount();

        try {
            const brokenSource = originalSource.replace(
                'builder.Build().Run();',
                '__AspireE2EFlushRegressionMissingSymbol__();\n\nbuilder.Build().Run();');
            assert.notStrictEqual(brokenSource, originalSource, 'Expected AppHost fixture to contain builder.Build().Run().');
            writeFileWithRetry(appHostSourcePath, brokenSource);
            await setShowStatusDelayForE2E(2500);

            const before = getCommandInvocationCount('aspire-vscode.debugAppHost');
            await executeE2eControlCommand({ name: 'debugAppHost', appHostPath }, { waitFor: 'started' });
            await waitForCommandOutcome('aspire-vscode.debugAppHost', 'success', 60000, before);
            await waitForDebugConsoleOutput("__AspireE2EFlushRegressionMissingSymbol__' does not exist", appHostPath, 120000, beforeDebugConsoleOutput);
            await waitForDebugConsoleOutput('The project could not be built', appHostPath, 120000, beforeDebugConsoleOutput);
            const logOutput = await waitForDebugConsoleOutput('See logs at', appHostPath, 120000, beforeDebugConsoleOutput);
            assert.ok(!logOutput.output.includes('\u001b]8;'), `Expected debug console log output to omit terminal hyperlinks: ${JSON.stringify(logOutput.output)}`);
            const logFileMatch = /See logs at (.+?\.log)(?:\r?\n|$)/.exec(logOutput.output);
            assert.ok(logFileMatch, `Expected the Debug Console to contain a CLI log path: ${JSON.stringify(logOutput.output)}`);
            const logFilePath = logFileMatch[1].trim();

            const notification = await waitForNotificationMessage('The project could not be built.', 60000);
            const buildFailureNotifications = (await getNotificationMessages()).filter(message =>
                message.includes('The project could not be built') || message.includes('See logs at'));
            assert.deepStrictEqual(buildFailureNotifications, ['The project could not be built.']);
            await VSBrowser.instance.takeScreenshot('apphost-build-failure-notification').catch(() => undefined);

            await notification.takeAction('Open CLI Log');
            await waitForEditorTitle(path.basename(logFilePath), 60000);
            await VSBrowser.instance.takeScreenshot('apphost-build-failure-open-log').catch(() => undefined);
        }
        finally {
            await runE2eTeardown([
                () => setShowStatusDelayForE2E(undefined),
                () => executeE2eControlCommand({ name: 'closeAllEditors' }),
                () => writeFileWithRetry(appHostSourcePath, originalSource),
                () => executeE2eControlCommand({ name: 'stopDebugging' }),
                () => waitForNoDebugSessions().catch(() => undefined),
            ], 'Debug dashboard build failure cleanup failed.');
        }
    });
});

async function waitForDashboardLoginUrl(appHostPath: string): Promise<string> {
    const loginOutput = await waitForDebugConsoleOutput('/login?t=', appHostPath, 120000);
    const match = loginOutput.output.match(/https?:\/\/\S*\/login\?t=[^\s\u001b]+/);
    assert.ok(match, `Expected dashboard login URL in output: ${loginOutput.output}`);

    return match[0];
}
