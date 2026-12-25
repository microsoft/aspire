import * as vscode from 'vscode';
import { parse, printParseErrorCode, type ParseError } from 'jsonc-parser';

/**
 * Reads a JSON file from disk and parses it.
 * Accepts comments and trailing commas, which the CLI also accepts in `aspire.config.json`:
 * https://github.com/microsoft/aspire/blob/main/src/Aspire.Cli/JsonSourceGenerationContext.cs
 *
 * @throws SyntaxError when the content is not valid. Read failures surface as the file system's error.
 */
export async function readJsonFile(uri: vscode.Uri): Promise<any> {
    const buffer = await vscode.workspace.fs.readFile(uri);
    // TextDecoder drops a leading byte order mark, which the parser would otherwise reject.
    const raw = new TextDecoder().decode(buffer);
    const errors: ParseError[] = [];
    const json = parse(raw, errors, { allowTrailingComma: true });
    // jsonc-parser recovers from errors and returns a partial value, so errors must be checked.
    if (errors.length > 0) {
        throw new SyntaxError(`Invalid JSON in ${uri.fsPath}: ${printParseErrorCode(errors[0].error)} at offset ${errors[0].offset}.`);
    }

    return json;
}

/**
 * Reads a file that must be plain JSON, without comments or trailing commas. The CLI reads the
 * legacy `.aspire/settings.json` this way when it looks up the configured AppHost.
 *
 * @throws SyntaxError when the content is not valid. Read failures surface as the file system's error.
 */
export async function readStrictJsonFile(uri: vscode.Uri): Promise<any> {
    const buffer = await vscode.workspace.fs.readFile(uri);
    // TextDecoder drops a leading byte order mark, which the CLI also skips.
    return JSON.parse(new TextDecoder().decode(buffer));
}

/**
 * Represents the new aspire.config.json format.
 */
export interface AspireConfigFile {
    appHost?: {
        path?: string;
        language?: string;
    };
    sdk?: {
        version?: string;
    };
    channel?: string;
    features?: { [key: string]: boolean };
    profiles?: { [key: string]: AspireConfigProfile };
    packages?: { [key: string]: string };
}

export interface AspireConfigProfile {
    applicationUrl?: string;
    environmentVariables?: { [key: string]: string };
}

/**
 * Represents the legacy .aspire/settings.json format.
 */
export interface AspireSettingsFile {
    appHostPath?: string;
    [key: string]: any;
}

/**
 * The well-known filename for the new unified config format.
 */
export const aspireConfigFileName = 'aspire.config.json';

/**
 * Extracts the AppHost path from either the new aspire.config.json format or the legacy .aspire/settings.json format.
 * @param json The parsed JSON object from a config file.
 * @returns The AppHost path string, or null if not found.
 */
export function getAppHostPathFromConfig(json: any): string | null {
    // New format: appHost.path
    if (json?.appHost?.path && typeof json.appHost.path === 'string') {
        return json.appHost.path;
    }
    // Legacy format: appHostPath
    if (json?.appHostPath && typeof json.appHostPath === 'string') {
        return json.appHostPath;
    }
    return null;
}
