import * as vscode from 'vscode';
import { RunSessionInfo } from './dcp/types';

export type Capability =
    | 'prompting' // Support using VS Code to capture user input instead of CLI
    | 'baseline.v1'
    | 'secret-prompts.v1'
    | 'file-pickers.v1'
    | 'build-dotnet-using-cli' // Support building .NET projects using the CLI
    | 'devkit' // Support for .NET DevKit extension (old, used for determining whether to build .NET projects in extension)
    | 'ms-dotnettools.csdevkit' // Older AppHost versions used this extension identifier instead of devkit
    | 'project' // Support for running SDK-style .NET projects and file-based C# apps
    | 'project-with-external-build.v1' // Support for externally built SDK-style .NET projects
    | 'build-environment-suppress.v1' // .NET launchers remove the variables listed in build_environment_suppress before evaluating or building output
    | 'ms-dotnettools.csharp' // Older AppHost versions used this extension identifier instead of project
    | 'python' // Support for running Python projects
    | 'ms-python.python' // Older AppHost versions used this extension identifier instead of python
    | 'go' // Support for running Go projects
    | 'golang.go' // Older AppHost versions used this extension identifier instead of go
    | 'go-apphost.v1' // Support for debugging Go AppHosts through the Go extension's Delve adapter
    | 'rust' // Support for running Rust projects
    | 'ms-vscode.cpptools' // Rust debug adapter extension identifier on Windows (cppvsdbg)
    | 'vadimcn.vscode-lldb' // Rust debug adapter extension identifier on macOS/Linux (CodeLLDB)
    | 'node' // Support for running Node.js projects
    | 'deno.v1' // Support for debugging Deno AppHosts through js-debug's inspector attach path
    | 'bun' // Support for running Bun projects
    | 'oven.bun-vscode' // Bun debug adapter extension identifier
    | 'deno' // Support for running Deno projects (built-in to VS Code via js-debug)
    | 'browser' // Support for browser debugging (built-in to VS Code via js-debug)
    | 'azure-functions-node' // Support for running Azure Functions apps on the Node worker
    | 'maui' // Support for running .NET MAUI projects
    | 'ms-dotnettools.dotnet-maui' // MAUI debug adapter extension identifier
    | 'java' // Support for running Java projects
    | 'vscjava.vscode-java-debug' // Java debug adapter extension identifier
    | 'azure-functions' // Support for running Azure Functions projects
    | 'azure-functions-with-external-build.v1' // Support for Functions projects built by Aspire
    | 'message-actions.v1' // Support structured actions on interaction-service notifications
    | 'apphost-log-output.v1'; // Support structured AppHost log correlation in the debug console

export type Capabilities = Capability[];

export function isExtensionInstalled(extensionId: string): boolean {
    const extension = vscode.extensions.getExtension(extensionId);
    return !!extension;
}

export function isCsDevKitInstalled() {
    return isExtensionInstalled("ms-dotnettools.csdevkit");
}

export const csharpExtensionId = 'ms-dotnettools.csharp';
export const minimumCsharpBlazorWasmDebuggingVersion = '2.145.15-prerelease';
export const azureFunctionsExtensionId = 'ms-azuretools.vscode-azurefunctions';
export const mauiExtensionId = 'ms-dotnettools.dotnet-maui';
export const codeLldbExtensionId = 'vadimcn.vscode-lldb';

type CsharpExtensionVersionProvider = () => string | undefined;
let csharpExtensionVersionProvider: CsharpExtensionVersionProvider = () => {
    const extension = vscode.extensions.getExtension(csharpExtensionId);
    return typeof extension?.packageJSON?.version === 'string' ? extension.packageJSON.version : undefined;
};

export type CsharpBlazorWasmDebuggingSupport =
    | { status: 'missing' }
    | { status: 'outdated'; installedVersion: string }
    | { status: 'supported'; installedVersion: string };

export function useCsharpExtensionVersionProviderForTests(provider: CsharpExtensionVersionProvider): vscode.Disposable {
    const previous = csharpExtensionVersionProvider;
    csharpExtensionVersionProvider = provider;
    return new vscode.Disposable(() => { csharpExtensionVersionProvider = previous; });
}

export function getCsharpBlazorWasmDebuggingSupport(): CsharpBlazorWasmDebuggingSupport {
    const installedVersion = csharpExtensionVersionProvider();
    if (installedVersion === undefined) {
        return { status: 'missing' };
    }

    const installed = parseSemanticVersion(installedVersion);
    const minimum = parseSemanticVersion(minimumCsharpBlazorWasmDebuggingVersion)!;
    if (!installed || compareSemanticVersions(installed, minimum) < 0) {
        return { status: 'outdated', installedVersion };
    }

    return { status: 'supported', installedVersion };
}

type NumericVersionCore = readonly [major: number, minor: number, patch: number];

interface SemanticVersion {
    readonly core: NumericVersionCore;
    readonly prerelease: readonly string[];
}

function parseSemanticVersion(version: string): SemanticVersion | undefined {
    // SemVer permits only ASCII alphanumerics and hyphens in dot-separated prerelease/build
    // identifiers. Build metadata is validated here but intentionally omitted from the result
    // because it does not affect precedence. See https://semver.org/#spec-item-11.
    const identifier = '[0-9A-Za-z-]+';
    const match = new RegExp(
        `^(0|[1-9]\\d*)\\.(0|[1-9]\\d*)\\.(0|[1-9]\\d*)` +
        `(?:-(${identifier}(?:\\.${identifier})*))?` +
        `(?:\\+${identifier}(?:\\.${identifier})*)?$`).exec(version);
    if (!match) {
        return undefined;
    }

    const core: NumericVersionCore = [Number(match[1]), Number(match[2]), Number(match[3])];
    if (core.some(component => !Number.isSafeInteger(component))) {
        return undefined;
    }

    const prerelease = match[4]?.split('.') ?? [];
    if (prerelease.some(part => /^\d+$/.test(part) && part.length > 1 && part.startsWith('0'))) {
        return undefined;
    }

    return { core, prerelease };
}

function compareSemanticVersions(left: SemanticVersion, right: SemanticVersion): number {
    for (let index = 0; index < left.core.length; index++) {
        if (left.core[index] !== right.core[index]) {
            return left.core[index] - right.core[index];
        }
    }

    if (left.prerelease.length === 0 || right.prerelease.length === 0) {
        return right.prerelease.length - left.prerelease.length;
    }

    for (let index = 0; index < Math.min(left.prerelease.length, right.prerelease.length); index++) {
        const leftPart = left.prerelease[index];
        const rightPart = right.prerelease[index];
        if (leftPart === rightPart) {
            continue;
        }

        const leftIsNumeric = /^\d+$/.test(leftPart);
        const rightIsNumeric = /^\d+$/.test(rightPart);
        if (leftIsNumeric && rightIsNumeric) {
            return leftPart.length === rightPart.length
                ? (leftPart < rightPart ? -1 : 1)
                : leftPart.length - rightPart.length;
        }
        if (leftIsNumeric !== rightIsNumeric) {
            return leftIsNumeric ? -1 : 1;
        }

        return leftPart < rightPart ? -1 : 1;
    }

    return left.prerelease.length - right.prerelease.length;
}

export function isCsharpInstalled() {
    return isExtensionInstalled(csharpExtensionId);
}

let contributedResourceDebuggersEnabled: boolean | undefined;

// The CLI gets capabilities once per session, but each resource launch checks this again.
// Cache the first read for the rest of the window so resource launches don't break if the setting changes mid-session.
export function areContributedResourceDebuggersEnabled(): boolean {
    contributedResourceDebuggersEnabled ??= vscode.workspace.getConfiguration('aspire').get<boolean>('enableContributedResourceDebuggers', true);
    return contributedResourceDebuggersEnabled;
}

export function resetContributedResourceDebuggersSettingForTests(): void {
    contributedResourceDebuggersEnabled = undefined;
}

// Other extensions can declare that their debugger accepts the configurations Aspire creates for a debug type:
// "contributes": { "aspireResourceDebuggers": [{ "debugType": "coreclr" }] }
// See https://github.com/microsoft/aspire/issues/22209.
export function isContributedDebuggerInstalled(debugType: string): boolean {
    if (!areContributedResourceDebuggersEnabled()) {
        return false;
    }

    return vscode.extensions.all.some(extension => {
        const debuggers = extension.packageJSON?.contributes?.aspireResourceDebuggers;
        return Array.isArray(debuggers) && debuggers.some(debugger_ => debugger_?.debugType === debugType);
    });
}

export function isCoreClrDebuggerInstalled() {
    return isCsharpInstalled() || isContributedDebuggerInstalled('coreclr');
}

export function isPythonInstalled() {
    return isExtensionInstalled("ms-python.debugpy");
}

export function isGoInstalled() {
    return isExtensionInstalled("golang.go");
}

// Rust debugging depends on a native debugger extension. Prefer the Microsoft C++ extension's
// Windows-only cppvsdbg engine when it is available, but CodeLLDB is also a valid Windows adapter
// and is required for GNU Rust targets. CodeLLDB remains the default on macOS/Linux. See:
// https://code.visualstudio.com/docs/languages/rust#_install-debugging-support
export function getRustExtensionId(
    platform: NodeJS.Platform = process.platform,
    extensionInstalled?: (extensionId: string) => boolean
): 'ms-vscode.cpptools' | typeof codeLldbExtensionId {
    if (platform === 'win32'
        && extensionInstalled
        && !extensionInstalled('ms-vscode.cpptools')
        && extensionInstalled(codeLldbExtensionId)) {
        return codeLldbExtensionId;
    }

    return platform === 'win32' ? 'ms-vscode.cpptools' : codeLldbExtensionId;
}

export function isRustInstalled(platform: NodeJS.Platform = process.platform) {
    return isExtensionInstalled(getRustExtensionId(platform, isExtensionInstalled));
}

export function isAzureFunctionsExtensionInstalled() {
    return isExtensionInstalled(azureFunctionsExtensionId);
}

export function isMauiInstalled() {
    return isExtensionInstalled(mauiExtensionId);
}

export function isNodeInstalled() {
    // Node.js debugging uses VS Code's built-in js-debug, no extension needed
    return true;
}

export function isBunInstalled() {
    return isExtensionInstalled("oven.bun-vscode");
}

// The Java debug adapter cannot launch anything on its own: it resolves main classes, the
// classpath and project metadata through the redhat.java language server, which is why
// vscjava.vscode-java-debug declares redhat.java as an extension dependency and both ship together
// in the "Extension Pack for Java". java.ts also calls the redhat.java API directly to refresh the
// project configuration, so advertise Java support only when both are present.
// https://github.com/microsoft/vscode-java-debug#requirements
export const javaLanguageExtensionId = 'redhat.java';
export const javaDebugExtensionId = 'vscjava.vscode-java-debug';

export function isJavaInstalled(extensionInstalled: (extensionId: string) => boolean = isExtensionInstalled) {
    return extensionInstalled(javaLanguageExtensionId) && extensionInstalled(javaDebugExtensionId);
}

export function getSupportedCapabilities(platform: NodeJS.Platform = process.platform): Capabilities {
    const capabilities: Capabilities = ['prompting', 'baseline.v1', 'secret-prompts.v1', 'file-pickers.v1', 'message-actions.v1', 'build-dotnet-using-cli'];

    capabilities.push('apphost-log-output.v1');

    // The .NET launchers evaluate, build, and query (`run-api`) a resource's output through DotNetService, which first
    // removes the variables listed in the launch configuration's build_environment_suppress field. The AppHost only
    // stops passing those variables (the MSBuild SDK paths) to the builds it starts when the IDE advertises this, so
    // it doesn't depend on installed debuggers. CONTRIBUTING.md describes the launch path that keeps VS Code's
    // environment.
    capabilities.push('build-environment-suppress.v1');

    if (isCsDevKitInstalled()) {
        capabilities.push("devkit");
        capabilities.push("ms-dotnettools.csdevkit");
    }

    // coreclr in the C# extension also debugs SDK-style F# and VB projects.
    // A language extension alone does not supply this adapter.
    if (isCoreClrDebuggerInstalled()) {
        capabilities.push("project");
        capabilities.push("project-with-external-build.v1");
        capabilities.push(csharpExtensionId);

        // Azure Functions debugging requires both a coreclr debugger (attach to the worker
        // process) and the Azure Functions extension (to launch func host start).
        if (isAzureFunctionsExtensionInstalled()) {
            capabilities.push("azure-functions");
            capabilities.push("azure-functions-with-external-build.v1");
        }
    }

    if (isPythonInstalled()) {
        capabilities.push("python");
        capabilities.push("ms-python.python");
    }

    if (isGoInstalled()) {
        capabilities.push("go");
        capabilities.push("golang.go");
        // `go` only means "can debug Go resources", and extension builds that cannot launch a Go AppHost
        // advertise it too. The CLI gates AppHost launching on this separate versioned name so those
        // builds are never asked to start apphost.go (they would hand it to the .NET debugger).
        capabilities.push("go-apphost.v1");
    }

    if (isRustInstalled(platform)) {
        const rustExtensionId = getRustExtensionId(platform, isExtensionInstalled);
        capabilities.push("rust");
        capabilities.push(rustExtensionId);
    }

    if (isNodeInstalled()) {
        capabilities.push("node");
        capabilities.push("deno.v1");
        capabilities.push("browser");
        capabilities.push("azure-functions-node");
    }

    if (isBunInstalled()) {
        capabilities.push("bun");
        capabilities.push("oven.bun-vscode");
    }

    // Deno debugging uses VS Code's built-in js-debug, so no extension probe is required.
    capabilities.push("deno");

    if (isMauiInstalled()) {
        capabilities.push("maui");
        capabilities.push(mauiExtensionId);
    }

    if (isJavaInstalled()) {
        capabilities.push("java");
        capabilities.push(javaDebugExtensionId);
    }

    return capabilities;
}

export function getRunSessionInfo(): RunSessionInfo {
    return {
        protocols_supported: ["2024-03-03", "2024-04-23", "2025-10-01"],
        supported_launch_configurations: getSupportedCapabilities()
    };
}
