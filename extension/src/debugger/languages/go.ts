import * as vscode from 'vscode';
import { AspireResourceExtendedDebugConfiguration, ExecutableLaunchConfiguration, isGoLaunchConfiguration } from "../../dcp/types";
import { attachDebuggerConfigurationName, attachDebuggerUnavailable, goDisplayName, goLabel, invalidLaunchConfiguration } from "../../loc/strings";
import { extensionLogOutputChannel } from "../../utils/logging";
import { ResourceDebuggerExtension } from "../debuggerExtensions";
import { ResourceAttachConfigurationError, type ResourceAttachProvider, type ResourceDebugResourceSnapshot } from '../resourceDebugContracts';
import {
    getLaunchedChildProcessDiscoveryDetail,
    launchedChildProcessResolver,
    type LaunchedChildProcess,
    type LaunchedChildProcessIdentity,
} from '../launchedChildProcessDiscovery';

const executablePidPropertyName = 'executable.pid';
const executablePathPropertyName = 'executable.path';
const resourceLaunchConfigurationTypePropertyName = 'resource.launchConfigurationType';
const goBuildExecutablePattern = /(?:^|[\\/])go-build[^\\/\s]*(?:[\\/][^\\/\s]+)*[\\/]exe[\\/][^\\/]+$/i;
const cachedGoRunExecutablePattern = /(?:^|[\\/])[0-9a-f]{2}[\\/][0-9a-f]{16,}-d[\\/][^\\/]+$/i;

interface GoAttachDebuggerResourceInfo {
    readonly parentPid: number;
    readonly resourceLabel: string;
}

interface GoApplicationProcessResolver {
    resolveApplicationPid(goProcessId: number, cancellationToken?: vscode.CancellationToken): Promise<number>;
}

function getProjectFile(launchConfig: ExecutableLaunchConfiguration): string {
    if (isGoLaunchConfiguration(launchConfig)) {
        return launchConfig.program || launchConfig.working_directory || '';
    }

    throw new Error(invalidLaunchConfiguration(JSON.stringify(launchConfig)));
}

export const goDebuggerExtension: ResourceDebuggerExtension = {
    resourceType: 'go',
    debugAdapter: 'go',
    extensionId: 'golang.go',
    getDisplayName: (launchConfiguration: ExecutableLaunchConfiguration) => {
        if (isGoLaunchConfiguration(launchConfiguration)) {
            const displayPath = launchConfiguration.program || launchConfiguration.working_directory || '';
            return displayPath ? goDisplayName(vscode.workspace.asRelativePath(displayPath)) : goLabel;
        }

        return goLabel;
    },
    getSupportedFileTypes: () => ['.go'],
    getProjectFile: (launchConfig) => getProjectFile(launchConfig),
    createDebugSessionConfigurationCallback: async (launchConfig, args, _env, launchOptions, debugConfiguration: AspireResourceExtendedDebugConfiguration): Promise<void> => {
        if (!isGoLaunchConfiguration(launchConfig)) {
            extensionLogOutputChannel.info(`The resource type was not go for ${JSON.stringify(launchConfig)}`);
            throw new Error(invalidLaunchConfiguration(JSON.stringify(launchConfig)));
        }

        debugConfiguration.type = 'go';
        debugConfiguration.request = 'launch';
        debugConfiguration.mode = 'debug';
        debugConfiguration.debugAdapter = 'dlv-dap';
        debugConfiguration.noDebug = !launchOptions.debug;

        const program = launchConfig.program || launchConfig.working_directory;
        if (program) {
            debugConfiguration.program = program;
        }

        if (launchConfig.working_directory) {
            debugConfiguration.cwd = launchConfig.working_directory;
        }

        if (launchConfig.build_flags) {
            debugConfiguration.buildFlags = launchConfig.build_flags;
        }

        debugConfiguration.args = args ?? [];
    }
};

// Splits the Go AppHost launch command the CLI sends into the pieces the debug adapter needs.
//
// GoLanguageSupport starts the AppHost with `go run .` from the AppHost directory, and the CLI
// prepends the resolved executable, so the command arrives as:
//
//   ["C:\\Program Files\\Go\\bin\\go.exe", "run", "."]
//   ["/usr/local/go/bin/go", "run", ".", ...appHostArgs]
//
// The Go debug adapter builds and starts the package itself, so the executable and the `run` verb are
// dropped and only the package and the AppHost's own arguments are kept. The executable is checked
// rather than launched: the adapter finds the toolchain through the Go extension's own settings.
//
// Returns null for any other shape, including `go run` flags such as -tags or -race and a package
// that is not a relative directory. A launch configuration has no place for flags on this path, and
// forwarding one would hand a flag to the adapter as the program to debug.
export function parseGoAppHostCommand(args: string[]): { packagePath: string; appHostArgs: string[] } | null {
    if (args.length < 3) {
        return null;
    }

    // Split on both separators so the name is found whichever path flavour the CLI reported. The CLI
    // resolves `go` through PATH/PATHEXT, so on Windows a version-manager shim can arrive as go.cmd or go.bat.
    const executable = args[0].split(/[\\/]/).pop()?.toLowerCase().replace(/\.(exe|cmd|bat)$/, '');
    if (executable !== 'go') {
        return null;
    }

    // The caller resolves the package against the AppHost directory, which is only valid for a relative
    // directory (".", "./cmd/apphost", "..\apphost"). An import path such as example.com/apphost is not one.
    if (args[1] !== 'run' || !/^\.\.?([\\/]|$)/.test(args[2])) {
        return null;
    }

    return {
        packagePath: args[2],
        appHostArgs: args.slice(3)
    };
}

export function createGoResourceAttachProvider(processResolver: GoApplicationProcessResolver): ResourceAttachProvider {
    return {
        id: 'go',
        requiredDebuggerExtensions: [{
            id: 'golang.go',
            label: goLabel,
        }],
        canRecognizeResource: resource => canRecognizeGoAttachDebuggerResource(resource),
        canAttachToResource: resource => getGoAttachDebuggerResourceInfo(resource) !== undefined,
        createDebugConfiguration: async (resource, cancellationToken) =>
            await createGoAttachDebugConfiguration(resource, processResolver, cancellationToken),
    };
}

export const goResourceAttachProvider: ResourceAttachProvider =
    createGoResourceAttachProvider({
        resolveApplicationPid: async (goProcessId, cancellationToken) =>
            await launchedChildProcessResolver.resolveProcessId(
                goProcessId,
                createGoRunProcessIdentity(),
                cancellationToken),
    });

export function createGoRunProcessIdentity(): LaunchedChildProcessIdentity {
    return {
        isLauncher: process => isGoToolProcess(process),
        isCandidate: process => isGoBuildApplication(process),
    };
}

function canRecognizeGoAttachDebuggerResource(resource: ResourceDebugResourceSnapshot): boolean {
    return getLaunchConfigurationType(resource) === 'go' && isGoExecutable(resource);
}

function getGoAttachDebuggerResourceInfo(resource: ResourceDebugResourceSnapshot): GoAttachDebuggerResourceInfo | undefined {
    if (resource.state !== 'Running' || !canRecognizeGoAttachDebuggerResource(resource)) {
        return undefined;
    }

    const parentPid = getProcessId(resource);
    if (parentPid === undefined) {
        return undefined;
    }

    return {
        parentPid,
        resourceLabel: resource.displayName ?? resource.name,
    };
}

function describeGoAttachIneligibility(resource: ResourceDebugResourceSnapshot): string {
    if (resource.state !== 'Running') {
        return `resource state is '${resource.state ?? '<none>'}', not 'Running'`;
    }

    if (!canRecognizeGoAttachDebuggerResource(resource)) {
        return 'resource is not a Go executable launched with a Go launch configuration';
    }

    return `resource has no valid '${executablePidPropertyName}' property`;
}

async function createGoAttachDebugConfiguration(
    resource: ResourceDebugResourceSnapshot,
    processResolver: GoApplicationProcessResolver,
    cancellationToken?: vscode.CancellationToken,
): Promise<vscode.DebugConfiguration> {
    const attachInfo = getGoAttachDebuggerResourceInfo(resource);
    if (!attachInfo) {
        extensionLogOutputChannel.warn(
            `Go attach unavailable for resource '${resource.name}': ${describeGoAttachIneligibility(resource)}.`);
        throw new ResourceAttachConfigurationError('resourceNotAttachable', attachDebuggerUnavailable);
    }

    let applicationPid: number;
    const resolveStartedAt = Date.now();
    try {
        applicationPid = await processResolver.resolveApplicationPid(attachInfo.parentPid, cancellationToken);
    }
    catch (error) {
        if (error instanceof vscode.CancellationError || cancellationToken?.isCancellationRequested) {
            throw new vscode.CancellationError();
        }

        // The user-facing error stays generic; the log records why the `go run` child could not be
        // resolved so intermittent failures (for example in CI) can be diagnosed.
        const detail = getLaunchedChildProcessDiscoveryDetail(error) ??
            (error instanceof Error ? error.name : typeof error);
        extensionLogOutputChannel.warn(
            `Go attach for resource '${resource.name}' could not resolve the application process launched by go process ${attachInfo.parentPid} after ${Date.now() - resolveStartedAt}ms: ${detail}`);
        throw new ResourceAttachConfigurationError('resourceNotAttachable', attachDebuggerUnavailable);
    }

    if (!Number.isInteger(applicationPid) || applicationPid <= 0) {
        extensionLogOutputChannel.warn(
            `Go attach for resource '${resource.name}' resolved an invalid application process id '${applicationPid}'.`);
        throw new ResourceAttachConfigurationError('resourceNotAttachable', attachDebuggerUnavailable);
    }

    return {
        type: 'go',
        request: 'attach',
        mode: 'local',
        debugAdapter: 'dlv-dap',
        name: attachDebuggerConfigurationName(attachInfo.resourceLabel),
        processId: applicationPid,
    };
}

function getLaunchConfigurationType(resource: ResourceDebugResourceSnapshot): string | undefined {
    const value = resource.properties?.[resourceLaunchConfigurationTypePropertyName];
    return typeof value === 'string' ? value : undefined;
}

function isGoExecutable(resource: ResourceDebugResourceSnapshot): boolean {
    const executablePath = resource.properties?.[executablePathPropertyName];
    if (typeof executablePath !== 'string') {
        return false;
    }

    const executableName = executablePath.split(/[\\/]/).pop()?.toLowerCase();
    return executableName === 'go' || executableName === 'go.exe';
}

function getProcessId(resource: ResourceDebugResourceSnapshot): number | undefined {
    const value = resource.properties?.[executablePidPropertyName];
    if (typeof value === 'number' && Number.isInteger(value) && value > 0) {
        return value;
    }

    if (typeof value !== 'string') {
        return undefined;
    }

    const processId = Number(value);
    return Number.isInteger(processId) && processId > 0 ? processId : undefined;
}

function isGoBuildApplication(process: LaunchedChildProcess): boolean {
    return isGoRunApplicationPath(process.executable);
}

function isGoToolProcess(process: LaunchedChildProcess): boolean {
    const executableName = process.executable.split(/[\\/]/).pop()?.toLowerCase();
    return executableName === 'go' || executableName === 'go.exe';
}

function isGoRunApplicationPath(path: string | undefined): boolean {
    return path !== undefined &&
        (goBuildExecutablePattern.test(path) || cachedGoRunExecutablePattern.test(path));
}
