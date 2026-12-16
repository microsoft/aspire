import * as sinon from 'sinon';
import * as vscode from 'vscode';
import { resetContributedResourceDebuggersSettingForTests } from '../../capabilities';

export interface ContributedDebuggerStubOptions {
    /** Value of `aspire.enableContributedResourceDebuggers`. */
    enabled?: boolean;
    /** Other extensions that `vscode.extensions.getExtension` reports as installed, such as C#. */
    installedExtensionIds?: string[];
}

/** Installs an extension that declares `aspireResourceDebuggers` for the debug types, plus any other listed extensions. */
export function stubContributedDebugger(debugTypes: string[], { enabled = true, installedExtensionIds = [] }: ContributedDebuggerStubOptions = {}): void {
    const extension = {
        id: 'test.debugger',
        packageJSON: { contributes: { aspireResourceDebuggers: debugTypes.map(debugType => ({ debugType })) } },
    } as vscode.Extension<unknown>;
    const installedExtensions = installedExtensionIds.map(id => ({ id, packageJSON: {} }) as vscode.Extension<unknown>);
    sinon.stub(vscode.extensions, 'getExtension').callsFake(extensionId =>
        installedExtensions.find(installedExtension => installedExtension.id === extensionId));
    sinon.stub(vscode.extensions, 'all').get(() => [extension, ...installedExtensions]);
    sinon.stub(vscode.workspace, 'getConfiguration').callThrough().withArgs('aspire').returns(createAspireConfiguration(enabled));
    resetContributedResourceDebuggersSettingForTests();
}

/** An `aspire` configuration section with `enableContributedResourceDebuggers` set to the value. */
export function createAspireConfiguration(enabled: boolean): vscode.WorkspaceConfiguration {
    return {
        get: (key: string, defaultValue?: unknown) => key === 'enableContributedResourceDebuggers' ? enabled : defaultValue,
    } as vscode.WorkspaceConfiguration;
}
