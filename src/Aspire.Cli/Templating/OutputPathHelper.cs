// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.CommandLine;
using System.Globalization;
using Aspire.Cli.Commands;
using Aspire.Cli.DotNet;
using Aspire.Cli.Interaction;
using Aspire.Cli.Resources;
using Aspire.Cli.Utils;
using Spectre.Console;

namespace Aspire.Cli.Templating;

internal static class OutputPathHelper
{
    /// <summary>
    /// Resolves the output path by prompting if not provided, validating if explicit,
    /// and converting to an absolute path.
    /// </summary>
    internal static async Task<TemplateOutputPath?> ResolveOutputPathAsync(
        string? outputPath,
        string workingDirectory,
        Func<Task<string>> promptCallback,
        IInteractionService interactionService,
        ParseResult parseResult,
        ICliHostEnvironment hostEnvironment,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(outputPath))
        {
            outputPath = await promptCallback();
        }
        else
        {
            var earlyError = ValidateOutputPath(outputPath, workingDirectory, allowNonEmpty: true);
            if (earlyError is not null)
            {
                interactionService.DisplayError(earlyError);
                return null;
            }
        }

        var fullPath = Path.GetFullPath(outputPath, workingDirectory);
        var allowNonEmpty = parseResult.GetValue(NewCommand.s_allowNonEmptyOption);
        if (IsNonEmptyDirectory(fullPath))
        {
            var supportsPrompts = hostEnvironment.SupportsInteractiveInput ||
                (ExtensionHelper.IsExtensionHost(interactionService, out _, out _) && interactionService.SupportsSelectionPrompts);
            if (!supportsPrompts && !parseResult.GetValue(NewCommand.s_allowNonEmptyOption))
            {
                interactionService.DisplayError(string.Format(CultureInfo.CurrentCulture, NewCommandStrings.NonEmptyOutputRequiresConsent, fullPath, NewCommand.s_allowNonEmptyOption.Name, NewCommand.s_outputOption.Name));
                throw NonInteractiveException.ForRequiredInput($"'{NewCommand.s_allowNonEmptyOption.Name}'");
            }

            var confirmed = await interactionService.PromptConfirmAsync(
                NewCommandStrings.ConfirmNonEmptyOutput,
                binding: PromptBinding.Create(parseResult, NewCommand.s_allowNonEmptyOption, defaultValue: false),
                cancellationToken: cancellationToken);
            if (!confirmed)
            {
                interactionService.DisplayCancellationMessage();
                return null;
            }

            allowNonEmpty = true;
        }

        return new TemplateOutputPath(fullPath, allowNonEmpty);
    }

    internal static void EnsureOutputDirectoryCanBeWritten(TemplateOutputPath output)
    {
        var error = ValidateOutputPath(output.Path, output.Path, allowNonEmpty: output.AllowNonEmpty);
        if (error is not null)
        {
            throw new IOException(error);
        }
    }

    internal static void EnsureOutputFileCanBeWritten(string outputPath, string filePath)
    {
        EnsureOutputPathIsNotLinked(outputPath, filePath);
        EnsureOutputDirectoryCanBeCreated(outputPath, Path.GetDirectoryName(filePath)!);
        if (Directory.Exists(filePath))
        {
            throw new IOException(string.Format(CultureInfo.CurrentCulture, NewCommandStrings.TemplateOutputFileExists, filePath));
        }
    }

    internal static void EnsureOutputDirectoryCanBeCreated(string outputPath, string directoryPath)
    {
        EnsureOutputPathIsNotLinked(outputPath, directoryPath);
        var currentPath = Path.GetFullPath(directoryPath);
        while (true)
        {
            if (File.Exists(currentPath))
            {
                throw new IOException(string.Format(CultureInfo.CurrentCulture, NewCommandStrings.TemplateOutputFileExists, currentPath));
            }
            if (Path.GetRelativePath(outputPath, currentPath) == ".")
            {
                break;
            }
            currentPath = Path.GetDirectoryName(currentPath)!;
        }
    }

    internal static void NormalizeDestinationNuGetConfigCasing(string outputPath, IEnumerable<string> relativePaths)
    {
        var renames = new List<(string Source, string Destination)>();
        foreach (var configPath in relativePaths.Where(path =>
            DotNetAppHostNuGetConfigMerger.IsNuGetConfigFileName(Path.GetFileName(path))))
        {
            var destination = Path.GetFullPath(configPath, outputPath);
            var directory = new DirectoryInfo(Path.GetDirectoryName(destination)!);
            if (directory.Exists &&
                DotNetAppHostNuGetConfigMerger.TryFindNuGetConfigInDirectory(directory, out var existingConfig) &&
                !string.Equals(existingConfig.Name, Path.GetFileName(destination), StringComparison.Ordinal))
            {
                EnsureOutputFileCanBeWritten(outputPath, existingConfig.FullName);
                // Config discovery rejects multiple case variants. Keep one config,
                // using the template's filename.
                renames.Add((existingConfig.FullName, destination));
            }
        }
        foreach (var (source, destination) in renames)
        {
            File.Move(source, destination);
        }
    }

    internal static void EnsureOutputPathIsNotLinked(string outputPath, string filePath)
    {
        var relativePath = Path.GetRelativePath(outputPath, filePath);
        if (Path.IsPathRooted(relativePath) || relativePath == ".." ||
            relativePath.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
        {
            throw new IOException(string.Format(CultureInfo.CurrentCulture, NewCommandStrings.TemplateOutputFileExists, filePath));
        }

        // Consent covers regular output files, not writes redirected outside the
        // selected directory by an existing file or parent-directory symbolic link.
        var currentPath = outputPath;
        foreach (var segment in relativePath.Split(Path.DirectorySeparatorChar))
        {
            currentPath = Path.Combine(currentPath, segment);
            if (new FileInfo(currentPath).LinkTarget is not null)
            {
                throw new IOException(string.Format(CultureInfo.CurrentCulture, NewCommandStrings.TemplateOutputFileExists, currentPath));
            }
        }
    }

    /// <summary>
    /// Returns a unique default output path based on the given base name.
    /// Invalid path characters are stripped from <paramref name="baseName"/>.
    /// If all characters are invalid, <c>"output"</c> is used as the fallback name.
    /// If <c>./{baseName}</c> already exists and is non-empty, appends
    /// a numeric suffix (<c>-2</c>, <c>-3</c>, …) until an available name is found.
    /// </summary>
    internal static string GetUniqueDefaultOutputPath(string baseName, string workingDirectory)
    {
        baseName = SanitizeBaseName(baseName);

        var baseCandidate = $"./{baseName}";
        if (!IsNonEmptyDirectory(Path.GetFullPath(baseCandidate, workingDirectory)))
        {
            return baseCandidate;
        }

        for (var i = 2; i < 1000; i++)
        {
            var candidate = $"{baseCandidate}-{i}";
            if (!IsNonEmptyDirectory(Path.GetFullPath(candidate, workingDirectory)))
            {
                return candidate;
            }
        }

        // Fallback — extremely unlikely to reach here.
        return baseCandidate;
    }

    /// <summary>
    /// Creates a validator that checks whether the given output path contains invalid characters
    /// or refers to a non-empty existing directory.
    /// </summary>
    internal static Func<string, ValidationResult> CreateOutputPathValidator(string workingDirectory, bool allowNonEmpty = false)
    {
        return path =>
        {
            var validationResult = ValidateOutputPath(path, workingDirectory, isExplicitOutput: false, allowNonEmpty: allowNonEmpty);
            if (validationResult is not null)
            {
                return ValidationResult.Error(validationResult);
            }

            return ValidationResult.Success();
        };
    }

    internal static async Task<bool> PromptExtensionCreateProjectNameSubdirectoryAsync(
        IInteractionService interactionService,
        bool isExtensionHost,
        bool isExplicitOutput,
        string projectName,
        CancellationToken cancellationToken)
    {
        if (!isExtensionHost
            || isExplicitOutput
            || !CanCreateProjectNameSubdirectory(projectName))
        {
            return false;
        }

        var subdirectoryChoice = string.Format(CultureInfo.CurrentCulture, NewCommandStrings.CreateProjectNameSubdirectoryChoice, projectName);
        var selectedChoice = await interactionService.PromptForSelectionAsync(
            NewCommandStrings.SelectProjectCreationLocation,
            [subdirectoryChoice, NewCommandStrings.CreateProjectDirectlyInSelectedFolderChoice],
            static choice => choice,
            cancellationToken: cancellationToken);

        return string.Equals(selectedChoice, subdirectoryChoice, StringComparison.Ordinal);
    }

    internal static Func<string, string>? CreateProjectNameSubdirectoryOutputPathResolver(bool createProjectNameSubdirectory, string projectName)
    {
        if (!createProjectNameSubdirectory || !CanCreateProjectNameSubdirectory(projectName))
        {
            return null;
        }

        return outputPath => AppendProjectNameSubdirectory(outputPath, projectName);
    }

    /// <summary>
    /// Validates a (possibly relative) output path before resolution. Returns an error message if the path
    /// contains invalid characters or targets a non-empty existing directory, or <see langword="null"/> if valid.
    /// </summary>
    internal static string? ValidateOutputPath(string path, string workingDirectory, bool isExplicitOutput = true, bool allowNonEmpty = false)
    {
        // Validate the path before calling Path.GetFullPath to avoid exceptions from invalid characters.
        if (ContainsInvalidPathChars(path))
        {
            return string.Format(CultureInfo.CurrentCulture, NewCommandStrings.OutputPathContainsInvalidCharacters, path);
        }

        var fullPath = Path.GetFullPath(path, workingDirectory);
        if (!allowNonEmpty && IsNonEmptyDirectory(fullPath))
        {
            var format = isExplicitOutput ? NewCommandStrings.OutputDirectoryNotEmptyNonInteractive : NewCommandStrings.OutputDirectoryNotEmptyInteractive;
            return string.Format(CultureInfo.CurrentCulture, format, fullPath);
        }

        return null;
    }

    private static string AppendProjectNameSubdirectory(string outputPath, string projectName)
    {
        var normalizedOutputPath = Path.TrimEndingDirectorySeparator(outputPath);
        return string.Equals(Path.GetFileName(normalizedOutputPath), projectName, StringComparison.OrdinalIgnoreCase)
            ? normalizedOutputPath
            : Path.Combine(normalizedOutputPath, projectName);
    }

    private static bool CanCreateProjectNameSubdirectory(string projectName) =>
        !projectName.Equals(".", StringComparison.Ordinal)
        && !projectName.Equals("..", StringComparison.Ordinal);

    private static string SanitizeBaseName(string baseName)
    {
        var invalidChars = Path.GetInvalidPathChars();
        var sanitized = string.Concat(baseName.Where(c => !invalidChars.Contains(c)));
        return sanitized.Length > 0 ? sanitized : "output";
    }

    private static bool ContainsInvalidPathChars(string path)
    {
        return path.AsSpan().IndexOfAny(Path.GetInvalidPathChars()) >= 0;
    }

    internal static bool IsNonEmptyDirectory(string fullPath)
    {
        return Path.IsPathRooted(fullPath) && Directory.Exists(fullPath) && Directory.EnumerateFileSystemEntries(fullPath).Any();
    }
}

// Directory contents can change during later prompts; generation must retain
// the user's consent rather than infer overwrite permission from those contents.
internal sealed record TemplateOutputPath(string Path, bool AllowNonEmpty);
