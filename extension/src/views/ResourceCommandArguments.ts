import * as vscode from 'vscode';
import {
    fieldRequired,
    noLabel,
    resourceCommandArgumentsTitle,
    resourceCommandArgumentInputTitle,
    resourceCommandContinue,
    resourceCommandCustomChoice,
    resourceCommandCustomChoiceDescription,
    resourceCommandDynamicInputsUnsupported,
    resourceCommandFileCountExceeded,
    resourceCommandFileFilterLabel,
    resourceCommandFileInputsUnsupported,
    resourceCommandFileLocationUnsupported,
    resourceCommandLoadingDynamicInputs,
    resourceCommandSelectFiles,
    resourceCommandSkipFile,
    selectFileTitle,
    resourceCommandInvalidNumber,
    resourceCommandMaxLength,
    resourceCommandDontShowAgain,
    resourceCommandSecretWarning,
    yesLabel,
} from '../loc/strings';
import { ResourceCommandArgumentInputJson, ResourceCommandInputType, ResourceCommandJson } from '../data/AppHostDataRepository';

type ResourceCommandPromptValue = string | readonly string[];

export interface ResourceCommandArgumentValue {
    input: ResourceCommandArgumentInputJson;
    value: ResourceCommandPromptValue;
}

export interface CollectedResourceCommandArguments {
    args: string[];
    containsSecret: boolean;
}

export type ResourceCommandArgumentLoader = (values: readonly ResourceCommandArgumentValue[]) => Promise<ResourceCommandArgumentInputJson[] | undefined>;

interface ResourceCommandChoiceItem extends vscode.QuickPickItem {
    value: string;
    // Marks the row that submits the typed text. Options put their raw value in `description`, so the
    // translated custom-value description can't identify this row.
    isCustom?: boolean;
}

interface SecretWarningItem extends vscode.QuickPickItem {
    suppressFutureWarnings: boolean;
}

export const resourceCommandSecretWarningSuppressedKey = 'resourceCommandArguments.secretWarningSuppressed';

export interface ResourceCommandArgumentOptions {
    // Callers pass ExtensionContext.globalState here. The suppression is one extension-wide
    // preference for the current VS Code profile on this machine, not per workspace, AppHost,
    // project, resource, or command.
    secretWarningState?: vscode.Memento;
    loadDynamicArguments?: ResourceCommandArgumentLoader;
}

// Resource command number inputs are forwarded to hosting, which validates with
// double.TryParse(NumberStyles.Float, InvariantCulture). Accept examples like "1",
// "-1.5", ".5", and "1e3"; reject locale-specific values like "1,5".
const numberPattern = /^[+-]?(?:(?:\d+(?:\.\d*)?)|(?:\.\d+))(?:[eE][+-]?\d+)?$/;

export async function collectResourceCommandArguments(commandName: string, command: ResourceCommandJson | undefined, options?: ResourceCommandArgumentOptions): Promise<CollectedResourceCommandArguments | undefined> {
    let inputs = command?.argumentInputs ?? [];
    if (inputs.length === 0) {
        return { args: [], containsSecret: false };
    }

    if (hasDynamicInputs(inputs) && !options?.loadDynamicArguments) {
        await vscode.window.showWarningMessage(resourceCommandDynamicInputsUnsupported, { modal: true });
        return undefined;
    }

    const values: ResourceCommandArgumentValue[] = [];
    const commandTitle = resourceCommandArgumentsTitle(commandName);
    const loadedInputSignatures = new Set<string>();
    let secretWarningConfirmed = false;

    // Load before the first prompt so initially-disabled dependent inputs can become visible
    // once the AppHost applies defaults or AlwaysLoadOnStart callbacks.
    const initialLoadedInputs = await loadDynamicArgumentInputs(commandTitle, inputs, values, options?.loadDynamicArguments, loadedInputSignatures);
    if (!initialLoadedInputs) {
        return undefined;
    }

    inputs = initialLoadedInputs;
    if (inputs.length === 0) {
        return { args: [], containsSecret: false };
    }

    if (hasEnabledSecretInput(inputs)) {
        const confirmed = await confirmSecretArgumentWarning(options?.secretWarningState);
        if (!confirmed) {
            return undefined;
        }

        secretWarningConfirmed = true;
    }

    // Track which inputs have already been answered by name so a reload that removes,
    // renames, reorders, or conditionally hides an input cannot desynchronize the loop
    // from the current input set. Positional indexing across reloads is unsafe because
    // hosting does not document that the input set must stay stable across LoadCallback
    // invocations.
    const answeredNames = new Set<string>();

    while (true) {
        // Reload before each prompt because a previous answer can change later input metadata,
        // such as enabling an input, replacing choice options, or assigning a default value.
        const loadedInputs = await loadDynamicArgumentInputs(commandTitle, inputs, values, options?.loadDynamicArguments, loadedInputSignatures);
        if (!loadedInputs) {
            return undefined;
        }

        inputs = loadedInputs;
        discardIncompatibleFileAnswers(inputs, values, answeredNames);
        const input = inputs.find(candidate => !candidate.disabled && !answeredNames.has(candidate.name));
        if (!input) {
            break;
        }

        if (!secretWarningConfirmed && input.inputType === ResourceCommandInputType.SecretText) {
            const confirmed = await confirmSecretArgumentWarning(options?.secretWarningState);
            if (!confirmed) {
                return undefined;
            }

            secretWarningConfirmed = true;
        }

        const enabledInputs = inputs.filter(candidate => !candidate.disabled);
        const value = await promptForArgumentValue(commandTitle, input, values.length + 1, enabledInputs.length);
        if (value === undefined) {
            return undefined;
        }

        values.push({ input, value });
        answeredNames.add(input.name);
    }

    return {
        args: buildResourceCommandCliArgs(values),
        containsSecret: values.some(({ input, value }) =>
            input.inputType === ResourceCommandInputType.SecretText && typeof value === 'string' && shouldSubmitValue(input, value))
    };
}

export async function confirmSecretArgumentWarning(secretWarningState: vscode.Memento | undefined): Promise<boolean> {
    if (secretWarningState?.get<boolean>(resourceCommandSecretWarningSuppressedKey)) {
        return true;
    }

    const continueItem: SecretWarningItem = { label: resourceCommandContinue, suppressFutureWarnings: false };
    const dontShowAgainItem: SecretWarningItem = { label: resourceCommandDontShowAgain, suppressFutureWarnings: true };

    // Keep this warning in the QuickInput flow instead of a notification toast. Resource commands
    // already prompt for arguments here, and using a toast as a blocking pre-prompt can leave a
    // stale notification visible when focus immediately moves into the next input.
    const result = await vscode.window.showQuickPick(
        [continueItem, dontShowAgainItem],
        {
            title: resourceCommandSecretWarning,
            ignoreFocusOut: true,
        });

    if (result?.suppressFutureWarnings) {
        await secretWarningState?.update(resourceCommandSecretWarningSuppressedKey, true);
        return true;
    }

    return result !== undefined;
}

export function hasDynamicResourceCommandArguments(command: ResourceCommandJson | undefined): boolean {
    return command?.argumentInputs?.some(input => input.dynamicLoading) ?? false;
}

async function loadDynamicArgumentInputs(
    commandTitle: string,
    inputs: readonly ResourceCommandArgumentInputJson[],
    values: readonly ResourceCommandArgumentValue[],
    loader: ResourceCommandArgumentLoader | undefined,
    loadedInputSignatures: Set<string>): Promise<ResourceCommandArgumentInputJson[] | undefined> {
    if (!loader || !hasDynamicInputs(inputs)) {
        return [...inputs];
    }

    // Avoid repeatedly calling the AppHost for the same prompt state. Dynamic input names are
    // included because a load can replace the metadata shape as well as option/default values.
    const signature = createDynamicInputLoadSignature(inputs, values);
    if (loadedInputSignatures.has(signature)) {
        return [...inputs];
    }

    loadedInputSignatures.add(signature);
    const loadedInputs = await showDynamicInputLoading(commandTitle, loader(values));
    if (!loadedInputs) {
        return undefined;
    }

    return preserveCollectedValues(loadedInputs, values);
}

async function showDynamicInputLoading<T>(commandTitle: string, promise: Promise<T>): Promise<T> {
    const quickPick = vscode.window.createQuickPick();
    quickPick.title = commandTitle;
    quickPick.placeholder = resourceCommandLoadingDynamicInputs;
    quickPick.busy = true;
    quickPick.enabled = false;
    quickPick.ignoreFocusOut = true;
    quickPick.show();

    try {
        return await promise;
    }
    finally {
        quickPick.dispose();
    }
}

function hasDynamicInputs(inputs: readonly ResourceCommandArgumentInputJson[]): boolean {
    return inputs.some(input => input.dynamicLoading);
}

function createDynamicInputLoadSignature(inputs: readonly ResourceCommandArgumentInputJson[], values: readonly ResourceCommandArgumentValue[]): string {
    const dynamicInputNames = inputs
        .filter(input => input.dynamicLoading)
        .map(input => input.name)
        .sort();
    const collectedValues = values
        .map(({ input, value }) => [input.name, value] as const)
        .sort(([a], [b]) => a.localeCompare(b));

    return JSON.stringify({ dynamicInputNames, collectedValues });
}

function hasEnabledSecretInput(inputs: readonly ResourceCommandArgumentInputJson[]): boolean {
    return inputs.some(input => !input.disabled && input.inputType === ResourceCommandInputType.SecretText);
}

function preserveCollectedValues(inputs: readonly ResourceCommandArgumentInputJson[], values: readonly ResourceCommandArgumentValue[]): ResourceCommandArgumentInputJson[] {
    const valuesByName = new Map(values.map(({ input, value }) => [input.name, value]));
    // The AppHost returns fresh metadata, not the user's in-progress answers. File paths stay
    // separate from scalar defaults so a reload cannot replace them with a snapshot value.
    return inputs.map(input => {
        const value = valuesByName.get(input.name);
        return input.inputType !== ResourceCommandInputType.File && typeof value === 'string' ? { ...input, value } : input;
    });
}

function discardIncompatibleFileAnswers(
    inputs: readonly ResourceCommandArgumentInputJson[],
    values: ResourceCommandArgumentValue[],
    answeredNames: Set<string>,
): void {
    for (let index = values.length - 1; index >= 0; index--) {
        const { input, value } = values[index];
        const current = inputs.find(candidate => candidate.name === input.name);
        if (input.inputType !== ResourceCommandInputType.File && current?.inputType !== ResourceCommandInputType.File) {
            continue;
        }

        const maxCount = current?.inputType === ResourceCommandInputType.File ? getMaxFileCount(current) : undefined;
        if (current && !current.disabled && maxCount !== undefined && typeof value !== 'string' &&
            value.length <= maxCount && (!current.required || value.length > 0)) {
            continue;
        }

        values.splice(index, 1);
        answeredNames.delete(input.name);
    }
}

export function buildResourceCommandCliArgs(values: readonly ResourceCommandArgumentValue[]): string[] {
    const args: string[] = [];

    for (const { input, value } of values) {
        const optionName = `--${input.name}`;
        if (typeof value !== 'string') {
            for (const path of value) {
                args.push(`${optionName}=${path}`);
            }
            continue;
        }

        if (!shouldSubmitValue(input, value)) {
            continue;
        }

        if (input.inputType === ResourceCommandInputType.Boolean) {
            args.push(`${optionName}=${value === 'true' ? 'true' : 'false'}`);
        }
        else {
            // Use --name=value so that values starting with '-' or '--' are not parsed by
            // System.CommandLine as another option on the resource command.
            args.push(`${optionName}=${value}`);
        }
    }

    return args.length > 0 ? ['--', ...args] : [];
}

export function getResourceCommandArgumentValidationMessage(input: ResourceCommandArgumentInputJson, value: string): string | undefined {
    if (input.required && input.inputType !== ResourceCommandInputType.Boolean && value.trim().length === 0) {
        return fieldRequired;
    }

    if (input.maxLength !== null && input.maxLength !== undefined && value.length > input.maxLength) {
        return resourceCommandMaxLength(input.maxLength);
    }

    if (input.inputType === ResourceCommandInputType.Number && value.trim().length > 0 && !numberPattern.test(value.trim())) {
        return resourceCommandInvalidNumber;
    }

    return undefined;
}

async function promptForArgumentValue(title: string, input: ResourceCommandArgumentInputJson, step: number, totalSteps: number): Promise<ResourceCommandPromptValue | undefined> {
    switch (input.inputType) {
        case ResourceCommandInputType.File:
            return promptForFileArgument(title, input);
        case ResourceCommandInputType.Choice:
            return promptForChoiceArgument(title, input, step, totalSteps);
        case ResourceCommandInputType.Boolean:
            return promptForBooleanArgument(title, input, step, totalSteps);
        case ResourceCommandInputType.Text:
        case ResourceCommandInputType.SecretText:
        case ResourceCommandInputType.Number:
            return promptForTextArgument(title, input, step, totalSteps);
    }
}

function getMaxFileCount(input: ResourceCommandArgumentInputJson): number | undefined {
    const count = input.maxFileCount;
    if (typeof count === 'number' && Number.isSafeInteger(count) && count > 0) {
        return count;
    }

    if (typeof input.allowMultipleFiles === 'boolean') {
        return input.allowMultipleFiles ? Infinity : 1;
    }

    return undefined;
}

function getFilePickerFilters(filter: string | null | undefined): vscode.OpenDialogOptions['filters'] {
    const entries = filter?.split(',').map(entry => entry.trim());
    // The picker only represents simple extensions. Partially applying an accept list would
    // hide valid files, so leave mixed, MIME-only and compound extension lists to the AppHost.
    if (!entries?.every(entry => /^\.[a-z0-9][a-z0-9_-]*$/i.test(entry))) {
        return undefined;
    }

    return { [resourceCommandFileFilterLabel]: entries.map(entry => entry.slice(1)) };
}

async function promptForFileArgument(title: string, input: ResourceCommandArgumentInputJson): Promise<readonly string[] | undefined> {
    const maxCount = getMaxFileCount(input);
    if (maxCount === undefined) {
        await vscode.window.showWarningMessage(resourceCommandFileInputsUnsupported, { modal: true });
        return undefined;
    }

    const inputTitle = getArgumentInputTitle(title, input);
    const canSelectMany = maxCount > 1;
    const openLabel = canSelectMany ? resourceCommandSelectFiles : selectFileTitle;
    if (!input.required) {
        const selectItem = { label: openLabel, skip: false };
        const skipItem = { label: resourceCommandSkipFile, skip: true };
        const action = await vscode.window.showQuickPick([selectItem, skipItem], {
            title: inputTitle,
            placeHolder: input.placeholder ?? getArgumentPrompt(input),
            ignoreFocusOut: true,
        });
        if (!action) {
            return undefined;
        }
        if (action.skip) {
            return [];
        }
    }

    // A local picker in a remote window need not share a filesystem with the CLI process.
    if (vscode.env.remoteName) {
        await vscode.window.showWarningMessage(resourceCommandFileLocationUnsupported, { modal: true });
        return undefined;
    }

    const files = await vscode.window.showOpenDialog({
        title: inputTitle,
        openLabel,
        canSelectFiles: true,
        canSelectFolders: false,
        canSelectMany,
        filters: getFilePickerFilters(input.fileFilter),
    });
    if (!files?.length) {
        return undefined;
    }
    if (files.some(file => file.scheme !== 'file' || file.authority !== '')) {
        await vscode.window.showWarningMessage(resourceCommandFileLocationUnsupported, { modal: true });
        return undefined;
    }
    if (files.length > maxCount) {
        await vscode.window.showWarningMessage(resourceCommandFileCountExceeded(maxCount), { modal: true });
        return undefined;
    }

    return files.map(file => file.fsPath);
}

async function promptForTextArgument(title: string, input: ResourceCommandArgumentInputJson, step: number, totalSteps: number): Promise<string | undefined> {
    return new Promise<string | undefined>(resolve => {
        const inputBox = vscode.window.createInputBox();
        let settled = false;

        inputBox.title = getArgumentInputTitle(title, input);
        inputBox.step = step;
        inputBox.totalSteps = totalSteps;
        inputBox.value = input.value ?? '';
        inputBox.password = input.inputType === ResourceCommandInputType.SecretText;
        inputBox.prompt = getArgumentPrompt(input);
        inputBox.placeholder = input.placeholder ?? getArgumentLabel(input);
        inputBox.ignoreFocusOut = true;
        inputBox.validationMessage = getResourceCommandArgumentValidationMessage(input, inputBox.value);

        const finish = (value: string | undefined) => {
            if (!settled) {
                settled = true;
                inputBox.dispose();
                resolve(value);
            }
        };

        inputBox.onDidChangeValue(value => {
            inputBox.validationMessage = getResourceCommandArgumentValidationMessage(input, value);
        });
        inputBox.onDidAccept(() => {
            const validationMessage = getResourceCommandArgumentValidationMessage(input, inputBox.value);
            if (validationMessage) {
                inputBox.validationMessage = validationMessage;
                return;
            }

            finish(input.inputType === ResourceCommandInputType.Number ? inputBox.value.trim() : inputBox.value);
        });
        inputBox.onDidHide(() => finish(undefined));
        inputBox.show();
    });
}

async function promptForBooleanArgument(title: string, input: ResourceCommandArgumentInputJson, step: number, totalSteps: number): Promise<string | undefined> {
    const trueItem: ResourceCommandChoiceItem = { label: yesLabel, value: 'true' };
    const falseItem: ResourceCommandChoiceItem = { label: noLabel, value: 'false' };
    const items = [trueItem, falseItem];

    return new Promise<string | undefined>(resolve => {
        const quickPick = vscode.window.createQuickPick<ResourceCommandChoiceItem>();
        let settled = false;

        quickPick.title = getArgumentInputTitle(title, input);
        quickPick.step = step;
        quickPick.totalSteps = totalSteps;
        quickPick.placeholder = input.placeholder ?? getArgumentPrompt(input);
        quickPick.ignoreFocusOut = true;
        quickPick.items = items;
        quickPick.activeItems = [input.value?.toLowerCase() === 'true' ? trueItem : falseItem];

        const finish = (value: string | undefined) => {
            if (!settled) {
                settled = true;
                quickPick.dispose();
                resolve(value);
            }
        };

        quickPick.onDidAccept(() => finish((quickPick.selectedItems[0] ?? quickPick.activeItems[0])?.value));
        quickPick.onDidHide(() => finish(undefined));
        quickPick.show();
    });
}

async function promptForChoiceArgument(title: string, input: ResourceCommandArgumentInputJson, step: number, totalSteps: number): Promise<string | undefined> {
    const options = Object.entries(input.options ?? {});
    if (options.length === 0 && input.allowCustomChoice) {
        return promptForTextArgument(title, input, step, totalSteps);
    }

    return new Promise<string | undefined>(resolve => {
        const quickPick = vscode.window.createQuickPick<ResourceCommandChoiceItem>();
        let settled = false;

        quickPick.title = getArgumentInputTitle(title, input);
        quickPick.step = step;
        quickPick.totalSteps = totalSteps;
        quickPick.placeholder = input.placeholder ?? getArgumentPrompt(input);
        quickPick.ignoreFocusOut = true;
        quickPick.matchOnDescription = true;
        // Seed the QuickPick value so a custom default that is not among the predefined options
        // surfaces as the "Use custom value" item and is preselected.
        if (input.allowCustomChoice && input.value) {
            quickPick.value = input.value;
        }
        quickPick.items = createChoiceItems(input, quickPick.value);

        const activeItem = findChoiceItem(input, quickPick.items);
        if (activeItem) {
            quickPick.activeItems = [activeItem];
        }

        const finish = (value: string | undefined) => {
            if (!settled) {
                settled = true;
                quickPick.dispose();
                resolve(value);
            }
        };

        quickPick.onDidChangeValue(value => {
            if (input.allowCustomChoice) {
                quickPick.items = createChoiceItems(input, value);
                if (quickPick.items.length > 0 && quickPick.items[0].isCustom) {
                    quickPick.activeItems = [quickPick.items[0]];
                }
            }
        });
        quickPick.onDidAccept(() => {
            const selected = quickPick.selectedItems[0] ?? quickPick.activeItems[0];
            if (selected) {
                finish(selected.value);
                return;
            }

            if (input.allowCustomChoice) {
                finish(quickPick.value);
            }
        });
        quickPick.onDidHide(() => finish(undefined));
        quickPick.show();
    });
}

function createChoiceItems(input: ResourceCommandArgumentInputJson, customValue: string): ResourceCommandChoiceItem[] {
    const optionItems = Object.entries(input.options ?? {}).map(([value, label]) => ({
        label: label ?? value,
        description: label ? value : undefined,
        value,
    }));

    const trimmedCustomValue = customValue.trim();
    if (!input.allowCustomChoice || trimmedCustomValue.length === 0) {
        return optionItems;
    }

    const matchesExistingOption = optionItems.some(item =>
        item.value.localeCompare(trimmedCustomValue, undefined, { sensitivity: 'accent' }) === 0 ||
        item.label.localeCompare(trimmedCustomValue, undefined, { sensitivity: 'accent' }) === 0);

    if (matchesExistingOption) {
        return optionItems;
    }

    return [
        {
            label: resourceCommandCustomChoice(trimmedCustomValue),
            description: resourceCommandCustomChoiceDescription,
            value: trimmedCustomValue,
            isCustom: true,
        },
        ...optionItems,
    ];
}

function findChoiceItem(input: ResourceCommandArgumentInputJson, items: readonly ResourceCommandChoiceItem[]): ResourceCommandChoiceItem | undefined {
    if (input.value) {
        return items.find(item => item.value === input.value);
    }

    return !input.placeholder && !input.allowCustomChoice ? items[0] : undefined;
}

function shouldSubmitValue(input: ResourceCommandArgumentInputJson, value: string): boolean {
    if (input.inputType === ResourceCommandInputType.Boolean) {
        return true;
    }

    if (value.length > 0) {
        return true;
    }

    // Empty number values cannot be parsed by the CLI, so fall back to the snapshot default.
    if (input.inputType === ResourceCommandInputType.Number) {
        return false;
    }

    // The user cleared a prefilled value, so submit the empty string to override the snapshot default.
    return (input.value ?? '').length > 0;
}

function getArgumentPrompt(input: ResourceCommandArgumentInputJson): string {
    const label = getArgumentLabel(input);
    return input.description ? resourceCommandArgumentInputTitle(label, input.description) : label;
}

function getArgumentInputTitle(commandTitle: string, input: ResourceCommandArgumentInputJson): string {
    return resourceCommandArgumentInputTitle(commandTitle, getArgumentLabel(input));
}

function getArgumentLabel(input: ResourceCommandArgumentInputJson): string {
    return input.label ?? input.name;
}
