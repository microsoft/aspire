const appHostOption = '--apphost';

/**
 * Uppercases a leading Windows drive letter (`c:\foo` becomes `C:\foo`).
 *
 * VS Code reports file system paths with a lowercase drive letter (`Uri.fsPath`), while the .NET SDK and
 * MSBuild use the uppercase form. A project that is reached through both spellings makes the static web assets
 * SDK fail Blazor WebAssembly builds with "Source file ... does not exist for framework asset materialization"
 * because it compares the content root and the asset path with a case-sensitive `StartsWith`.
 * See https://github.com/microsoft/aspire/issues/21621.
 */
export function uppercaseWindowsDriveLetter(value: string, platform: NodeJS.Platform = process.platform): string {
    return platform === 'win32' ? value.replace(/^[a-z](?=:([\\/]|$))/, drive => drive.toUpperCase()) : value;
}

/**
 * Applies {@link uppercaseWindowsDriveLetter} to the working directory and to the value of `--apphost`, which are
 * the paths the Aspire CLI hands to MSBuild. Arguments after `--` belong to the AppHost and are left untouched.
 */
export function normalizeCliSpawnPaths(workingDirectory: string, args: string[] | undefined, platform: NodeJS.Platform = process.platform): { workingDirectory: string; args: string[] | undefined } {
    const appHostArgsStart = args?.indexOf('--') ?? -1;
    return {
        workingDirectory: uppercaseWindowsDriveLetter(workingDirectory, platform),
        args: args?.map((arg, index) => (appHostArgsStart === -1 || index < appHostArgsStart) && args[index - 1] === appHostOption
            ? uppercaseWindowsDriveLetter(arg, platform)
            : arg),
    };
}
