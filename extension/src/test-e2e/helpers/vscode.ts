import type { AspireExtensionE2EControlCommand } from '../../types/extensionApi';
import { applyE2eControl } from './assertions';
import { BottomBarPanel, By, ContextMenu, EditorView, InputBox, Menu, ModalDialog, Notification, SideBarView, TreeItem, TreeSection, VSBrowser, WebView, Workbench } from './extester';
import { error as webDriverError } from 'selenium-webdriver';

const escapeKey = '\uE00C';
const aspireAppHostsSectionTitle = 'AppHosts';
const blockingWebDriverLifecycleErrorNames = new Set([
    'InvalidSessionIdError',
    'NoSuchSessionError',
    'NoSuchWindowError',
    'SessionNotCreatedError',
]);
const transientContextMenuErrorNames = new Set([
    'NoSuchElementError',
    'StaleElementReferenceError',
    'TimeoutError',
]);
const blockingWebDriverLifecycleMessageFragments = [
    'session deleted because of page crash',
    'disconnected: not connected to devtools',
    'chrome not reachable',
];

export async function openAspireView(): Promise<TreeSection> {
    let lastSectionTitles: string[] = [];

    for (let attempt = 0; attempt < 3; attempt++) {
        await executeCommandFromPalette('workbench.view.extension.aspire-panel');

        try {
            const section = await VSBrowser.instance.driver.wait(async () => {
                try {
                    const sections = await new SideBarView().getContent().getSections();
                    lastSectionTitles = await Promise.all(sections.map(section => section.getTitle()));
                    const aspireSection = sections.find((_, index) => lastSectionTitles[index] === aspireAppHostsSectionTitle);
                    return aspireSection ?? false;
                }
                catch (error) {
                    throwIfWebDriverSessionFailure(error);
                    return false;
                }
            }, 10000, `Timed out waiting for '${aspireAppHostsSectionTitle}' section.`);

            return section;
        }
        catch (error) {
            throwIfWebDriverSessionFailure(error);
            await delay(250);
        }
    }

    return await VSBrowser.instance.driver.wait(async () => {
        try {
            const sections = await new SideBarView().getContent().getSections();
            lastSectionTitles = await Promise.all(sections.map(section => section.getTitle()));
            const aspireSection = sections.find((_, index) => lastSectionTitles[index] === aspireAppHostsSectionTitle);
            return aspireSection ?? false;
        }
        catch (error) {
            throwIfWebDriverSessionFailure(error);
            return false;
        }
    }, 30000, `Timed out waiting for '${aspireAppHostsSectionTitle}' section. Visible sections: ${lastSectionTitles.join(', ') || '<none>'}.`);
}

/**
 * Switches the side bar away from the Aspire container so the AppHosts view is hidden.
 *
 * The extension keeps its `aspire describe --follow` resource streams alive only while this
 * view is visible, so hiding it puts the repository back into the cold state a window that
 * has never opened the view is in. Tests use it to prove a read-only surface answers from an
 * authoritative read rather than from whatever a stream happened to leave behind.
 */
export async function hideAspireView(timeoutMs = 30000): Promise<void> {
    await executeCommandFromPalette('workbench.view.explorer');
    await VSBrowser.instance.driver.wait(async () => {
        try {
            const sections = await new SideBarView().getContent().getSections();
            const titles = await Promise.all(sections.map(section => section.getTitle()));
            return !titles.includes(aspireAppHostsSectionTitle);
        }
        catch (error) {
            throwIfWebDriverSessionFailure(error);
            return false;
        }
    }, timeoutMs, `Timed out waiting for the '${aspireAppHostsSectionTitle}' section to be hidden.`);
}

export async function observeVisibleSideBarSectionTitles(durationMs = 2000): Promise<string[]> {
    const observedTitles = new Set<string>();
    const deadline = Date.now() + durationMs;

    do {
        const sections = await new SideBarView().getContent().getSections();
        const titles = await Promise.all(sections.map(section => section.getTitle()));
        for (const title of titles) {
            observedTitles.add(title);
        }

        await delay(100);
    } while (Date.now() < deadline);

    return [...observedTitles];
}

export async function waitForExplorerSelection(expectedPath: readonly string[], timeoutMs = 30000): Promise<void> {
    let lastSelection: { focused: boolean; path: string[] } = { focused: false, path: [] };

    try {
        await VSBrowser.instance.driver.wait(async () => {
            lastSelection = await VSBrowser.instance.driver.executeScript<{ focused: boolean; path: string[] }>(`
                const explorer = document.querySelector('.explorer-folders-view');
                const rows = [...explorer?.querySelectorAll('.monaco-list-row') ?? []]
                    .sort((a, b) => Number(a.getAttribute('data-index')) - Number(b.getAttribute('data-index')));
                const selectedIndex = rows.findIndex(row => row.classList.contains('selected'));
                const labels = [];
                let level = Infinity;
                // Monaco recycles DOM rows; data-index preserves tree order, while aria-level identifies parents.
                for (let index = selectedIndex; index >= 0; index--) {
                    const row = rows[index];
                    const rowLevel = Number(row.getAttribute('aria-level'));
                    if (rowLevel > 0 && rowLevel < level) {
                        const label = row.querySelector('.label-name')?.textContent?.trim();
                        if (label) {
                            labels.unshift(label);
                        }
                        level = rowLevel;
                    }
                }
                return { focused: Boolean(explorer?.contains(document.activeElement)), path: labels };
            `);
            const selectedPath = lastSelection.path.slice(-expectedPath.length);
            return lastSelection.focused
                && selectedPath.length === expectedPath.length
                && selectedPath.every((label, index) => label === expectedPath[index]);
        }, timeoutMs, `Timed out waiting for Explorer to focus and select '${expectedPath.join('/')}'.`);
    }
    catch (error) {
        throw withWaitDiagnostics(error, [`Last Explorer selection: ${JSON.stringify(lastSelection)}`]);
    }
}

export async function waitForTreeItem(section: TreeSection, label: string, timeoutMs = 30000): Promise<TreeItem> {
    let lastLabel: string | undefined;
    const findMatchingItem = async (candidateSection: TreeSection): Promise<TreeItem | false> => {
        const item = await candidateSection.findItem(label, 4);
        if (!item) {
            return false;
        }

        // Monaco can recycle the row after ExTester matched it but before findItem returns.
        lastLabel = await item.getLabel();
        return lastLabel === label ? item : false;
    };

    try {
        return await VSBrowser.instance.driver.wait(async () => {
            try {
                const item = await findMatchingItem(section);
                if (item) {
                    return item;
                }
            }
            catch (error) {
                throwIfWebDriverSessionFailure(error);
            }

            try {
                const sections = await new SideBarView().getContent().getSections();
                const sectionTitles = await Promise.all(sections.map(section => section.getTitle()));
                const currentSection = sections.find((_, index) => sectionTitles[index] === aspireAppHostsSectionTitle);
                return currentSection ? await findMatchingItem(currentSection) : false;
            }
            catch (error) {
                throwIfWebDriverSessionFailure(error);
                return false;
            }
        }, timeoutMs, `Timed out waiting for tree item '${label}'.`);
    }
    catch (error) {
        throw withWaitDiagnostics(error, [`Last observed tree item label: ${JSON.stringify(lastLabel)}`]);
    }
}

export async function waitForAppHostsTreePath(labels: readonly string[], timeoutMs = 30000): Promise<string[]> {
    if (labels.length === 0) {
        throw new Error('An AppHosts tree path must contain at least one label.');
    }

    let lastRows: { label: string; level: number; index: number }[] = [];
    try {
        return await VSBrowser.instance.driver.wait(async () => {
            try {
                // Read labels and hierarchy in one browser turn. Returning a live TreeItem then
                // calling getLabel/findChildItem leaves another row-recycling race (#20335).
                lastRows = await VSBrowser.instance.driver.executeScript<typeof lastRows>(`
                    const titles = Array.from(document.querySelectorAll('.part.sidebar .pane > .pane-header > .title'));
                    const title = titles.find(candidate => candidate.textContent?.trim() === arguments[0]);
                    const pane = title?.closest('.pane');
                    if (!pane || pane.getClientRects().length === 0) {
                        return [];
                    }

                    return Array.from(pane.querySelectorAll('.monaco-list-row'))
                        .filter(row => row.getClientRects().length > 0)
                        .map(row => ({
                            label: row.querySelector('.monaco-highlighted-label')?.textContent ?? '',
                            level: Number(row.getAttribute('aria-level') ?? '0'),
                            index: Number(row.getAttribute('data-index') ?? '-1'),
                        }))
                        .filter(row => Number.isInteger(row.level) && row.level > 0
                            && Number.isInteger(row.index) && row.index >= 0)
                        .sort((left, right) => left.index - right.index);
                `, aspireAppHostsSectionTitle);
            }
            catch (error) {
                if (error instanceof webDriverError.StaleElementReferenceError) {
                    return false;
                }
                throw error;
            }

            // Monaco rows are flattened: aria-level describes depth and data-index describes
            // tree order, which can differ from DOM order when virtualized rows are recycled.
            const ancestors: typeof lastRows = [];
            let previousIndex = -1;
            for (const row of lastRows) {
                // A gap may contain another parent that has scrolled out of the rendered rows.
                if (row.index !== previousIndex + 1) {
                    ancestors.length = 0;
                }
                previousIndex = row.index;
                while (ancestors.length > 0 && ancestors[ancestors.length - 1].level >= row.level) {
                    ancestors.pop();
                }
                if (ancestors.length > 0 && ancestors[ancestors.length - 1].level !== row.level - 1) {
                    ancestors.length = 0;
                }
                ancestors.push(row);

                const path = ancestors.slice(-labels.length).map(ancestor => ancestor.label);
                if (path.length === labels.length && path.every((label, index) => label === labels[index])) {
                    return path;
                }
            }
            return false;
        }, timeoutMs, `Timed out waiting for AppHosts tree path ${labels.map(label => JSON.stringify(label)).join(' > ')}.`);
    }
    catch (error) {
        throw withWaitDiagnostics(error, [`Last observed AppHosts tree rows: ${JSON.stringify(lastRows)}`]);
    }
}

export async function waitForChildTreeItem(parent: TreeItem, label: string, timeoutMs = 30000): Promise<TreeItem> {
    return await VSBrowser.instance.driver.wait(async () => {
        try {
            return await parent.findChildItem(label) ?? false;
        }
        catch (error) {
            throwIfWebDriverSessionFailure(error);
            return false;
        }
    }, timeoutMs, `Timed out waiting for child tree item '${label}' on '${await parent.getLabel()}'.`);
}

export async function waitForTreeItemDescription(section: TreeSection, label: string, expectedDescription: string, timeoutMs = 30000): Promise<TreeItem> {
    let lastDescription: string | undefined;

    try {
        return await VSBrowser.instance.driver.wait(async () => {
            try {
                let item = await section.findItem(label, 4);
                if (!item) {
                    const sections = await new SideBarView().getContent().getSections();
                    const sectionTitles = await Promise.all(sections.map(section => section.getTitle()));
                    const currentSection = sections.find((_, index) => sectionTitles[index] === aspireAppHostsSectionTitle);
                    item = currentSection ? await currentSection.findItem(label, 4) : undefined;
                }

                if (!item) {
                    lastDescription = undefined;
                    return false;
                }

                lastDescription = await item.getDescription();
                return lastDescription === expectedDescription ? item : false;
            }
            catch (error) {
                throwIfWebDriverSessionFailure(error);
                return false;
            }
        }, timeoutMs, `Timed out waiting for tree item '${label}' description '${expectedDescription}'.`);
    }
    catch (error) {
        throw withWaitDiagnostics(error, [`Last description for '${label}': ${JSON.stringify(lastDescription)}`]);
    }
}

// ExTester's openContextMenu() only waits for the menu on the first right-click of a session. Once
// VS Code has created the shared `.context-view` container (it stays in the DOM after the menu closes),
// later calls right-click and immediately look up `.monaco-menu`, so a slow render fails with:
//   NoSuchElementError: no such element: Unable to locate element: {"method":"css selector","selector":".monaco-menu"}
// See https://github.com/redhat-developer/vscode-extension-tester/blob/main/packages/page-objects/src/components/ElementWithContextMenu.ts
// When that immediate lookup fails, wait for the menu to become visible within the remaining budget.
// Only re-right-click a freshly located row when the menu never appears or the row went stale.
export async function openTreeItemContextMenu(section: TreeSection, label: string, timeoutMs = 60000): Promise<Menu> {
    const deadline = Date.now() + timeoutMs;
    let lastError: unknown;

    for (let attempt = 0; attempt < 3; attempt++) {
        const item = await waitForTreeItem(section, label, Math.max(deadline - Date.now(), 1000));
        try {
            return await item.openContextMenu();
        }
        catch (error) {
            throwIfWebDriverSessionFailure(error);
            if (!(error instanceof Error) || !transientContextMenuErrorNames.has(error.name)) {
                throw error;
            }

            lastError = error;
        }

        // Leave time for later attempts while still allowing a slow menu render to finish.
        const remainingAttempts = 3 - attempt;
        const renderWaitMs = Math.max(Math.floor((deadline - Date.now()) / remainingAttempts), 1000);
        if (await waitForVisibleContextMenu(renderWaitMs)) {
            return new ContextMenu(new Workbench());
        }

        // Close a partially opened menu so the next right-click starts from a dismissed state.
        await VSBrowser.instance.driver.actions().sendKeys(escapeKey).perform();
    }

    throw new Error(`Failed to open the context menu for tree item '${label}' after 3 attempts: ${lastError instanceof Error ? lastError.message : String(lastError)}`);
}

async function waitForVisibleContextMenu(timeoutMs: number): Promise<boolean> {
    try {
        await VSBrowser.instance.driver.wait(async () => {
            try {
                const menus = await VSBrowser.instance.driver.findElements(By.css('.monaco-workbench .monaco-menu'));
                for (const menu of menus) {
                    if (await menu.isDisplayed()) {
                        return true;
                    }
                }
            }
            catch (error) {
                throwIfWebDriverSessionFailure(error);
            }

            return false;
        }, timeoutMs);
        return true;
    }
    catch (error) {
        throwIfWebDriverSessionFailure(error);
        return false;
    }
}

export async function selectContextMenuItem(item: TreeItem, label: string): Promise<void> {
    const menu = await item.openContextMenu();
    try {
        await menu.select(label);
    }
    finally {
        try {
            await menu.close();
        }
        catch (error) {
            throwIfWebDriverSessionFailure(error);
        }
    }
}

export async function clickTreeItemAction(item: TreeItem, label: string): Promise<void> {
    const action = await item.getActionButton(label);
    if (!action) {
        throw new Error(`Tree item action '${label}' was not found on '${await item.getLabel()}'.`);
    }

    await action.click();
}

export async function clickTreeItem(section: TreeSection, label: string, timeoutMs = 30000): Promise<TreeItem> {
    const item = await waitForTreeItem(section, label, timeoutMs);
    await item.click();
    return item;
}

export async function executeCommandFromPalette(command: string): Promise<void> {
    let lastError: unknown;

    for (let attempt = 0; attempt < 3; attempt++) {
        try {
            await dismissActiveInput();
            await new Workbench().executeCommand(command);
            return;
        }
        catch (error) {
            lastError = error;
            await dismissActiveInput();
            await delay(250);
        }
    }

    throw lastError;
}

export async function reloadWindow(): Promise<void> {
    await dismissActiveInput();
    await new Workbench().executeCommand('Developer: Reload Window');
}

export async function cancelActiveInput(): Promise<void> {
    const input = await VSBrowser.instance.driver.wait(async () => {
        try {
            return await InputBox.create();
        }
        catch (error) {
            throwIfWebDriverSessionFailure(error);
            return false;
        }
    }, 30000, 'Timed out waiting for active input to appear.');
    await input.cancel();
}

export async function answerActiveInput(value: string, expectedPlaceholder: string, timeoutMs = 30000): Promise<void> {
    const input = await waitForActiveInput(expectedPlaceholder, undefined, timeoutMs);
    await input.setText(value);
    await input.confirm();
}

// VS Code's simple file dialog (files.simpleDialog.enable) navigates asynchronously as the path is typed. If Enter
// arrives while that navigation is still pending, the dialog consumes Enter to refresh its listing instead of
// resolving, leaving the prompt open. Only confirm once the dialog has settled on the typed path's parent folder.
export async function answerActiveSimpleFileDialog(folderPath: string, timeoutMs = 30000): Promise<void> {
    const input = await waitForActiveInput('Folder path', undefined, timeoutMs);
    const expectedLabel = folderPath.split(/[\\/]/).filter(segment => segment.length > 0).pop() ?? folderPath;
    let lastState = '<none>';
    const readDialogState = async (): Promise<{ value: string; labels: string[] }> => {
        const value = await input.getText();
        const picks = await input.getQuickPicks();
        const labels = await Promise.all(picks.map(pick => pick.getLabel()));
        lastState = `value '${value}', visible labels: ${labels.join(', ') || '<none>'}`;
        return { value, labels };
    };

    // Typing before the initial listing has loaded lets the dialog's first navigation overwrite the typed path.
    await VSBrowser.instance.driver.wait(async () => {
        try {
            return (await readDialogState()).labels.length > 0;
        }
        catch (error) {
            throwIfWebDriverSessionFailure(error);
            return false;
        }
    }, timeoutMs, `Timed out waiting for the folder dialog listing to load. Last state: ${lastState}.`);

    await input.setText(folderPath);
    await VSBrowser.instance.driver.wait(async () => {
        try {
            const { value, labels } = await readDialogState();
            return value === folderPath && labels.includes(expectedLabel);
        }
        catch (error) {
            throwIfWebDriverSessionFailure(error);
            return false;
        }
    }, timeoutMs, `Timed out waiting for the folder dialog to navigate to '${folderPath}'. Last state: ${lastState}.`);
    await input.confirm();
}

export async function waitForActiveInput(expectedPlaceholder: string, expectedTitle?: string, timeoutMs = 30000): Promise<InputBox> {
    let lastPrompt = '<none>';
    return await VSBrowser.instance.driver.wait(async () => {
        try {
            const candidate = await InputBox.create();
            const placeholder = await candidate.getPlaceHolder();
            const title = await candidate.getTitle();
            lastPrompt = `${title ?? '<no title>'} / ${placeholder}`;
            return placeholder === expectedPlaceholder
                && (expectedTitle === undefined || title === expectedTitle)
                ? candidate
                : false;
        }
        catch (error) {
            throwIfWebDriverSessionFailure(error);
            return false;
        }
    }, timeoutMs, `Timed out waiting for input '${expectedTitle ?? '<any title>'}' / '${expectedPlaceholder}'. Last prompt: ${lastPrompt}.`);
}

export async function answerActiveInputByMessage(value: string, expectedMessage: string, timeoutMs = 30000): Promise<void> {
    let lastMessage = '<none>';
    const input = await VSBrowser.instance.driver.wait(async () => {
        try {
            const widgets = await VSBrowser.instance.driver.findElements(By.css('.quick-input-widget'));
            for (const widget of widgets) {
                if (!await widget.isDisplayed()) {
                    continue;
                }

                const messages = await widget.findElements(By.css('.quick-input-message'));
                lastMessage = (await Promise.all(messages.map(message => message.getText()))).join(' ');
                if (!lastMessage.includes(expectedMessage)) {
                    continue;
                }

                const inputs = await widget.findElements(By.css('.quick-input-box input'));
                for (const candidate of inputs) {
                    if (await candidate.isDisplayed()) {
                        return candidate;
                    }
                }
            }

            return false;
        }
        catch (error) {
            throwIfWebDriverSessionFailure(error);
            return false;
        }
    }, timeoutMs, `Timed out waiting for input message '${expectedMessage}'. Last message: ${lastMessage}.`);
    await input.click();
    await input.sendKeys(value, '\uE007');
}

export async function chooseActiveQuickPick(label: string, timeoutMs = 30000): Promise<void> {
    const input = await VSBrowser.instance.driver.wait(async () => {
        try {
            return await InputBox.create();
        }
        catch (error) {
            throwIfWebDriverSessionFailure(error);
            return false;
        }
    }, timeoutMs, 'Timed out waiting for active quick pick to appear.');
    let visibleLabels: string[] = [];
    const item = await VSBrowser.instance.driver.wait(async () => {
        try {
            const picks = await input.getQuickPicks();
            visibleLabels = await Promise.all(picks.map(pick => pick.getLabel()));
            for (const pick of picks) {
                if (await pick.getLabel() === label) {
                    return pick;
                }
            }

            return false;
        }
        catch (error) {
            throwIfWebDriverSessionFailure(error);
            return false;
        }
    }, timeoutMs, `Timed out waiting for quick pick '${label}'. Visible labels: ${visibleLabels.join(', ') || '<none>'}.`);
    await item.select();
}

export async function chooseActiveQuickPickAtIndex(index: number, timeoutMs = 30000): Promise<void> {
    const input = await VSBrowser.instance.driver.wait(async () => {
        try {
            return await InputBox.create();
        }
        catch (error) {
            throwIfWebDriverSessionFailure(error);
            return false;
        }
    }, timeoutMs, 'Timed out waiting for active quick pick to appear.');
    let visibleLabels: string[] = [];
    const item = await VSBrowser.instance.driver.wait(async () => {
        try {
            const picks = await input.getQuickPicks();
            visibleLabels = await Promise.all(picks.map(pick => pick.getLabel()));
            return picks[index] ?? false;
        }
        catch (error) {
            throwIfWebDriverSessionFailure(error);
            return false;
        }
    }, timeoutMs, `Timed out waiting for quick pick index ${index}. Visible labels: ${visibleLabels.join(', ') || '<none>'}.`);
    await item.select();
}

export async function getActiveQuickPickLabels(timeoutMs = 30000): Promise<string[]> {
    const input = await VSBrowser.instance.driver.wait(async () => {
        try {
            return await InputBox.create();
        }
        catch (error) {
            throwIfWebDriverSessionFailure(error);
            return false;
        }
    }, timeoutMs, 'Timed out waiting for active quick pick to appear.');

    return await VSBrowser.instance.driver.wait(async () => {
        try {
            const picks = await input.getQuickPicks();
            const labels = await Promise.all(picks.map(pick => pick.getLabel()));
            return labels.length > 0 ? labels : false;
        }
        catch (error) {
            throwIfWebDriverSessionFailure(error);
            return false;
        }
    }, timeoutMs, 'Timed out waiting for active quick pick labels.');
}

export async function waitForNotificationMessage(expectedText: string, timeoutMs = 30000): Promise<Notification> {
    return await VSBrowser.instance.driver.wait(async () => {
        try {
            const notifications = await new Workbench().getNotifications();
            for (const notification of notifications) {
                const message = await notification.getMessage();
                if (message.includes(expectedText)) {
                    return notification;
                }
            }

            return false;
        }
        catch (error) {
            // VS Code can replace notification elements while Selenium reads them, so let the
            // next WebDriver poll reacquire the current notification list.
            if (error instanceof webDriverError.StaleElementReferenceError) {
                return false;
            }

            throw error;
        }
    }, timeoutMs, `Timed out waiting for notification containing '${expectedText}'.`);
}

export async function takeNotificationAction(expectedText: string, actionTitle: string, timeoutMs = 30000): Promise<void> {
    await VSBrowser.instance.driver.wait(async () => {
        try {
            const notifications = await new Workbench().getNotifications();
            for (const notification of notifications) {
                if ((await notification.getMessage()).includes(expectedText)) {
                    await notification.takeAction(actionTitle);
                    return true;
                }
            }

            return false;
        }
        catch (error) {
            throwIfWebDriverSessionFailure(error);
            if (error instanceof webDriverError.ElementClickInterceptedError) {
                // VS Code can leave a custom hover over a notification action after Selenium
                // positions the pointer. Escape dismisses that hover so the next poll can click.
                await VSBrowser.instance.driver.actions().sendKeys(escapeKey).perform();
                return false;
            }
            if (error instanceof webDriverError.StaleElementReferenceError
                || error instanceof webDriverError.NoSuchElementError) {
                return false;
            }

            throw error;
        }
    }, timeoutMs, `Timed out selecting notification action '${actionTitle}' from '${expectedText}'.`);
}

export interface ModalDialogInteraction {
    message: string;
    details: string;
}

// Screenshot capture for flows that change UI without a modal dialog. `interactWithModalDialog`
// captures while a dialog is on screen; tools that open UI directly need their own capture point.
export async function captureScreenshot(name: string): Promise<void> {
    await VSBrowser.instance.takeScreenshot(name).catch(() => undefined);
}

async function getMatchingModalDialog(expectedText: string | undefined): Promise<{ dialog: ModalDialog; message: string; details: string } | undefined> {
    const dialogs = await VSBrowser.instance.driver.findElements(By.css('.monaco-dialog-box'));
    if (dialogs.length === 0) {
        return undefined;
    }

    const dialog = new ModalDialog();
    const message = await dialog.getMessage();
    const details = await dialog.getDetails().catch(error => {
        if (error instanceof webDriverError.NoSuchElementError) {
            return '';
        }

        throw error;
    });
    // Debug launch errors can have an empty heading with the entire
    // "Unable to launch browser: ..." message in the details element.
    if ((!message && !details) || (expectedText && !`${message}\n${details}`.includes(expectedText))) {
        return undefined;
    }

    return { dialog, message, details };
}

export async function interactWithModalDialog(
    buttonTitle: string,
    timeoutMs = 120000,
    screenshotName?: string,
    expectedText?: string): Promise<ModalDialogInteraction> {
    let lastError: unknown;
    const expectedTextDescription = expectedText ? ` containing '${expectedText}'` : '';
    const interaction = await VSBrowser.instance.driver.wait(async () => {
        try {
            const match = await getMatchingModalDialog(expectedText);
            if (!match) {
                return false;
            }

            if (screenshotName) {
                await VSBrowser.instance.takeScreenshot(screenshotName).catch(() => undefined);
            }

            const { dialog, message, details } = match;
            await dialog.pushButton(buttonTitle);
            return { message, details };
        }
        catch (error) {
            lastError = error;
            return false;
        }
    }, timeoutMs, `Timed out waiting for a modal dialog${expectedTextDescription} with a '${buttonTitle}' button. Last error: ${lastError}`);

    return interaction as ModalDialogInteraction;
}

export type AcceptedModalDialog = ModalDialogInteraction;
export const acceptModalDialog = interactWithModalDialog;

export async function dismissModalDialogIfPresent(
    buttonTitle: string,
    timeoutMs: number,
    screenshotName: string,
    expectedText: string): Promise<void> {
    let match: Awaited<ReturnType<typeof getMatchingModalDialog>>;
    try {
        match = await VSBrowser.instance.driver.wait(
            async () => {
                try {
                    return await getMatchingModalDialog(expectedText) ?? false;
                }
                catch (error) {
                    if (error instanceof webDriverError.NoSuchElementError
                        || error instanceof webDriverError.StaleElementReferenceError) {
                        return false;
                    }

                    throw error;
                }
            },
            timeoutMs);
    }
    catch (error) {
        if (error instanceof webDriverError.TimeoutError) {
            return;
        }

        throw error;
    }

    // Absence is expected during successful teardown; an interaction failure is not.
    await VSBrowser.instance.takeScreenshot(screenshotName).catch(() => undefined);
    await match.dialog.pushButton(buttonTitle);
}

export async function getOpenEditorTitles(): Promise<string[]> {
    return await new EditorView().getOpenEditorTitles();
}

export async function waitForOpenEditorCount(minimum: number, timeoutMs = 120000): Promise<string[]> {
    return await VSBrowser.instance.driver.wait(async () => {
        const titles = await getOpenEditorTitles();
        return titles.length >= minimum ? titles : false;
    }, timeoutMs, `Timed out waiting for at least ${minimum} open editor(s).`);
}

export async function isPanelVisible(): Promise<boolean> {
    return (await new BottomBarPanel().getRect()).height > 0;
}

export async function setPanelVisible(visible: boolean, timeoutMs = 30000): Promise<void> {
    await new BottomBarPanel().toggle(visible);
    await waitForPanelVisibility(visible, timeoutMs);
}

export async function waitForPanelVisibility(visible: boolean, timeoutMs = 30000): Promise<void> {
    await VSBrowser.instance.driver.wait(
        async () => await isPanelVisible() === visible,
        timeoutMs,
        `Timed out waiting for the panel to become ${visible ? 'visible' : 'hidden'}.`);
}

export async function getNotificationCount(): Promise<number> {
    return (await new Workbench().getNotifications()).length;
}

export async function getNotificationMessages(): Promise<string[]> {
    const notifications = await new Workbench().getNotifications();
    return await Promise.all(notifications.map(notification => notification.getMessage()));
}

export async function dismissAllNotifications(timeoutMs = 30000): Promise<void> {
    await VSBrowser.instance.driver.wait(async () => {
        try {
            const notifications = await new Workbench().getNotifications();
            if (notifications.length === 0) {
                return true;
            }

            // Clicking a toast's clear action needs the toast hovered, and toasts re-layout as others
            // arrive or expire. VS Code's own command clears every notification without the DOM.
            await applyE2eControl({ command: { name: 'clearAllNotifications' } satisfies AspireExtensionE2EControlCommand });
            return false;
        }
        catch (error) {
            throwIfWebDriverSessionFailure(error);
            if (error instanceof webDriverError.StaleElementReferenceError) {
                return false;
            }

            throw error;
        }
    }, timeoutMs, 'Timed out dismissing VS Code notifications.');
}

export async function waitForNotificationCountGreaterThan(count: number, timeoutMs = 30000): Promise<void> {
    await VSBrowser.instance.driver.wait(async () => {
        const currentCount = await getNotificationCount();
        return currentCount > count;
    }, timeoutMs, `Timed out waiting for notification count to exceed ${count}.`);
}

export async function getCurrentTerminalChannel(): Promise<string> {
    return await (await new BottomBarPanel().openTerminalView()).getCurrentChannel();
}

export async function waitForTerminalChannel(expectedText: string, timeoutMs = 30000): Promise<string> {
    return await VSBrowser.instance.driver.wait(async () => {
        try {
            const channel = await getCurrentTerminalChannel();
            return channel.includes(expectedText) ? channel : false;
        }
        catch (error) {
            throwIfWebDriverSessionFailure(error);
            return false;
        }
    }, timeoutMs, `Timed out waiting for terminal channel containing '${expectedText}'.`);
}

export async function waitForEditorTitle(expectedText: string, timeoutMs = 60000, options?: { matchCase?: boolean }): Promise<string> {
    const expected = options?.matchCase === false ? expectedText.toLowerCase() : expectedText;
    let lastTitles: string[] = [];

    try {
        return await VSBrowser.instance.driver.wait(async () => {
            lastTitles = await new EditorView().getOpenEditorTitles();
            return lastTitles.find(title => options?.matchCase === false ? title.toLowerCase().includes(expected) : title.includes(expected)) ?? false;
        }, timeoutMs, `Timed out waiting for editor title containing '${expectedText}'.`);
    }
    catch (error) {
        throw withWaitDiagnostics(error, [`Open editor titles: ${formatDiagnosticList(lastTitles)}`]);
    }
}

/**
 * Waits for a CodeLens whose text contains <paramref name="expectedText"/> in the named editor.
 *
 * The widget spans are read directly rather than through `TextEditor.getCodeLenses()` because that
 * API enumerates `.//span[contains(@widgetid, 'codelens.widget')]/a[@id]` -- only the *clickable*
 * lenses. A lens contributed with an empty command id is rendered by VS Code as plain text rather
 * than a link, so it has no anchor element and is structurally invisible to that API. Aspire's
 * entry point warnings are exactly that shape: they state a fact and have nothing to navigate to.
 *
 * One widget exists per line and holds every lens on it, so the returned strings are per line and
 * read like the editor does, e.g. `Run | Debug | ⚠️ Do not click the Java Run or Debug actions...`.
 */
export async function waitForCodeLensText(fileName: string, expectedText: string, timeoutMs = 60000): Promise<string[]> {
    return await waitForCodeLensLines(
        fileName,
        texts => texts.some(text => text.includes(expectedText)),
        `a CodeLens containing '${expectedText}'`,
        timeoutMs);
}

/** Waits until the per-line CodeLens texts read as {@link waitForCodeLensText} describes satisfy `predicate`. */
export async function waitForCodeLensLines(
    fileName: string,
    predicate: (texts: readonly string[]) => boolean,
    description: string,
    timeoutMs = 60000): Promise<string[]> {
    let lastTexts: string[] = [];

    try {
        return await VSBrowser.instance.driver.wait(async () => {
            try {
                await new EditorView().openEditor(fileName);
                lastTexts = await VSBrowser.instance.driver.executeScript<string[]>(
                    `return Array.from(document.querySelectorAll('[widgetid*="codelens.widget"]')).map(widget => widget.innerText || widget.textContent || '');`);
            }
            catch (error) {
                throwIfWebDriverSessionFailure(error);
                return false;
            }

            return predicate(lastTexts) ? lastTexts : false;
        }, timeoutMs, `Timed out waiting for ${description} in '${fileName}'.`);
    }
    catch (error) {
        throw withWaitDiagnostics(error, [`CodeLenses: ${formatDiagnosticList(lastTexts)}`]);
    }
}

/**
 * Clicks the CodeLens link whose text is exactly `title`, the way a user would. Clickable lenses are
 * `a[id]` anchors inside the line's `codelens.widget` span.
 *
 * VS Code runs the lens command from the editor's mouse-down handler, not from a DOM `click` listener
 * (https://github.com/microsoft/vscode/blob/main/src/vs/editor/contrib/codelens/browser/codelensController.ts),
 * so an in-page `HTMLElement.click()` never executes the command. A WebDriver click sends real pointer
 * events. The anchors are re-rendered whenever the provider refreshes, so a stale handle is retried.
 */
export async function clickCodeLens(fileName: string, title: string, timeoutMs = 60000): Promise<void> {
    await VSBrowser.instance.driver.wait(async () => {
        try {
            await new EditorView().openEditor(fileName);
            const links = await VSBrowser.instance.driver.findElements(By.css('[widgetid*="codelens.widget"] a[id]'));
            for (const link of links) {
                if ((await link.getText()).trim() === title) {
                    await link.click();
                    return true;
                }
            }

            return false;
        }
        catch (error) {
            throwIfWebDriverSessionFailure(error);
            return false;
        }
    }, timeoutMs, `Timed out waiting to click the '${title}' CodeLens in '${fileName}'.`);
}

export async function waitForWorkbenchText(expectedText: string, timeoutMs = 30000): Promise<string> {
    let lastText = '';

    try {
        return await VSBrowser.instance.driver.wait(async () => {
            lastText = await getWorkbenchAndWebviewText();
            return lastText.includes(expectedText) ? lastText : false;
        }, timeoutMs, `Timed out waiting for workbench text containing '${expectedText}'.`);
    }
    catch (error) {
        throw withWaitDiagnostics(error, [`Last workbench/webview text (${lastText.length} chars):\n${truncateDiagnosticText(lastText)}`]);
    }
}

export async function waitForAnyWorkbenchText(expectedTexts: readonly string[], timeoutMs = 30000): Promise<string> {
    let lastText = '';
    const expectedTextDescription = expectedTexts.map(text => `'${text}'`).join(' or ');

    try {
        return await VSBrowser.instance.driver.wait(async () => {
            lastText = await getWorkbenchAndWebviewText();
            return expectedTexts.some(text => lastText.includes(text)) ? lastText : false;
        }, timeoutMs, `Timed out waiting for workbench text containing ${expectedTextDescription}.`);
    }
    catch (error) {
        throw withWaitDiagnostics(error, [`Last workbench/webview text (${lastText.length} chars):\n${truncateDiagnosticText(lastText)}`]);
    }
}

const appHostsSectionTransitionStateKey = '__aspireAppHostsSectionTransition';

export async function startAppHostsSectionTextTransition(expectedTexts: readonly string[], expectedPattern: RegExp, timeoutMs = 30000): Promise<void> {
    await VSBrowser.instance.driver.wait(async () => {
        return await VSBrowser.instance.driver.executeScript<boolean>(`
            const [stateKey, sectionTitle, expectedTexts, patternSource, patternFlags] = arguments;
            const titles = Array.from(document.querySelectorAll('.part.sidebar .pane > .pane-header > .title'));
            const title = titles.find(candidate => candidate.textContent?.trim() === sectionTitle);
            const pane = title?.closest('.pane');
            if (!pane || pane.getClientRects().length === 0) {
                return false;
            }

            const expectedPattern = new RegExp(patternSource, patternFlags);
            const matchesExpectedText = element => {
                expectedPattern.lastIndex = 0;
                return element.getClientRects().length > 0
                    && expectedTexts.every(text => element.innerText.includes(text))
                    && expectedPattern.test(element.innerText);
            };
            const trackedRow = Array.from(pane.querySelectorAll('.monaco-list-row')).find(matchesExpectedText);
            if (!trackedRow) {
                return false;
            }

            window[stateKey]?.observer?.disconnect();
            const state = { lastNonMatchingAt: 0, trackedRow };
            state.observer = new MutationObserver(records => {
                const sawNonMatchingText = records.some(record =>
                    Array.from(record.removedNodes).some(node => node === trackedRow || node.contains?.(trackedRow)))
                    || !trackedRow.isConnected
                    || !matchesExpectedText(trackedRow);
                if (sawNonMatchingText) {
                    state.lastNonMatchingAt = Date.now();
                }
            });
            state.observer.observe(pane, { childList: true, subtree: true, characterData: true });
            window[stateKey] = state;
            return true;
        `, appHostsSectionTransitionStateKey, aspireAppHostsSectionTitle, expectedTexts, expectedPattern.source, expectedPattern.flags);
    }, timeoutMs, `Timed out starting '${aspireAppHostsSectionTitle}' section text transition tracking.`);
}

export async function cancelAppHostsSectionTextTransition(): Promise<void> {
    await VSBrowser.instance.driver.executeScript(`
        window[arguments[0]]?.observer?.disconnect();
        delete window[arguments[0]];
    `, appHostsSectionTransitionStateKey).catch(() => undefined);
}

export async function waitForAppHostsSectionTextAfterTransition(expectedTexts: readonly string[], expectedPattern: RegExp, notBeforeTimestamp: number, timeoutMs = 30000): Promise<string> {
    let lastText = '';
    const expectedDescription = [...expectedTexts.map(text => `'${text}'`), expectedPattern.toString()].join(' and ');

    try {
        return await VSBrowser.instance.driver.wait(async () => {
            const result = await VSBrowser.instance.driver.executeScript<{ matched: boolean; text: string }>(`
                const [stateKey, sectionTitle, expectedTexts, patternSource, patternFlags, notBeforeTimestamp] = arguments;
                return new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(() => {
                    const state = window[stateKey];
                    const titles = Array.from(document.querySelectorAll('.part.sidebar .pane > .pane-header > .title'));
                    const title = titles.find(candidate => candidate.textContent?.trim() === sectionTitle);
                    const pane = title?.closest('.pane');
                    const text = pane && pane.getClientRects().length > 0 ? pane.innerText : '';
                    const expectedPattern = new RegExp(patternSource, patternFlags);
                    const matchesExpectedText = row => {
                        expectedPattern.lastIndex = 0;
                        return row.getClientRects().length > 0
                            && expectedTexts.every(expectedText => row.innerText.includes(expectedText))
                            && expectedPattern.test(row.innerText);
                    };
                    const matchingRow = pane
                        ? Array.from(pane.querySelectorAll('.monaco-list-row')).find(matchesExpectedText)
                        : undefined;
                    const matched = Boolean(state?.lastNonMatchingAt >= notBeforeTimestamp && matchingRow);
                    if (matched) {
                        state.observer.disconnect();
                        delete window[stateKey];
                    }
                    resolve({ matched, text });
                })));
            `, appHostsSectionTransitionStateKey, aspireAppHostsSectionTitle, expectedTexts, expectedPattern.source, expectedPattern.flags, notBeforeTimestamp);
            lastText = result.text;
            return result.matched ? lastText : false;
        }, timeoutMs, `Timed out waiting for '${aspireAppHostsSectionTitle}' section text to transition back to ${expectedDescription}.`);
    }
    catch (error) {
        await VSBrowser.instance.driver.executeScript(`
            window[arguments[0]]?.observer?.disconnect();
            delete window[arguments[0]];
        `, appHostsSectionTransitionStateKey).catch(() => undefined);
        throw withWaitDiagnostics(error, [`Last '${aspireAppHostsSectionTitle}' section text (${lastText.length} chars):\n${truncateDiagnosticText(lastText)}`]);
    }
}

export async function waitForWorkbenchTextAfterIntegratedBrowserNavigation(expectedText: string | readonly string[], timeoutMs = 120000): Promise<string> {
    const expectedTexts = Array.isArray(expectedText) ? expectedText : [expectedText];
    const expectedTextDescription = expectedTexts.map(text => `'${text}'`).join(' or ');
    let lastReload = 0;
    let reloadCount = 0;
    let lastText = '';

    try {
        return await VSBrowser.instance.driver.wait(async () => {
            lastText = await getWorkbenchAndWebviewText();
            if (expectedTexts.some(text => lastText.includes(text))) {
                return lastText;
            }

            if ((lastText.includes('Failed to Load Page') || lastText.includes('ERR_CONNECTION_REFUSED')) && Date.now() - lastReload > 5000) {
                lastReload = Date.now();
                reloadCount++;
                // VS Code's integrated browser can navigate as soon as the extension receives
                // a healthy dashboard URL, before Chromium has a successful connection open.
                await executeCommandFromPalette('workbench.action.webview.reloadWebview');
            }

            return false;
        }, timeoutMs, `Timed out waiting for integrated browser text containing ${expectedTextDescription}.`);
    }
    catch (error) {
        throw withWaitDiagnostics(error, [
            `Integrated browser reload attempts: ${reloadCount}`,
            `Last workbench/webview text (${lastText.length} chars):\n${truncateDiagnosticText(lastText)}`
        ]);
    }
}

export async function closeAllEditors(): Promise<void> {
    await new EditorView().closeAllEditors();
}

async function getWorkbenchAndWebviewText(): Promise<string> {
    const driver = VSBrowser.instance.driver;
    const outerText = await driver.executeScript<string>('return document.body?.innerText ?? "";');
    const webview = new WebView();

    try {
        await webview.switchToFrame(1000);
        const webviewText = await (await webview.findWebElement(By.css('body'))).getText();
        return `${outerText}\n${webviewText}`;
    }
    catch (error) {
        throwIfWebDriverSessionFailure(error);
        return outerText;
    }
    finally {
        try {
            await webview.switchBack();
        }
        catch (error) {
            throwIfWebDriverSessionFailure(error);
        }
    }
}

function withWaitDiagnostics(error: unknown, diagnostics: string[]): Error {
    const originalMessage = error instanceof Error ? error.message : String(error);
    const enrichedError = new Error(`${originalMessage}\n\n${diagnostics.join('\n')}`);

    if (error instanceof Error) {
        enrichedError.name = error.name;
        if (error.stack) {
            enrichedError.stack = `${enrichedError.message}\nCaused by: ${error.stack}`;
        }
    }

    return enrichedError;
}

function throwIfWebDriverSessionFailure(error: unknown): void {
    if (!(error instanceof Error)) {
        return;
    }

    if (blockingWebDriverLifecycleErrorNames.has(error.name)) {
        throw error;
    }

    // Selenium uses WebDriverError for both transient failures and browser lifecycle failures:
    //   unknown error: session deleted because of page crash
    //   unknown error: disconnected: not connected to DevTools
    //   unknown error: chrome not reachable
    const message = error.message.toLowerCase();
    if (error.name === 'WebDriverError' &&
        blockingWebDriverLifecycleMessageFragments.some(fragment => message.includes(fragment))) {
        throw error;
    }
}

function formatDiagnosticList(values: string[]): string {
    return values.length === 0 ? '(none)' : values.map(value => JSON.stringify(value)).join(', ');
}

function truncateDiagnosticText(text: string, maxLength = 4000): string {
    if (text.length <= maxLength) {
        return text || '(empty)';
    }

    return `${text.slice(0, maxLength)}\n... truncated ${text.length - maxLength} chars`;
}

async function dismissActiveInput(): Promise<void> {
    await VSBrowser.instance.driver.actions().sendKeys(escapeKey).perform();
}

function delay(ms: number): Promise<void> {
    return new Promise(resolve => setTimeout(resolve, ms));
}
