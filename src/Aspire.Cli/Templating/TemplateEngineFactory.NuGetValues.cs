// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using Aspire.Cli.DotNet;
using Aspire.Cli.Interaction;
using Aspire.Cli.NuGet;
using Aspire.Cli.Packaging;
using Aspire.Cli.Resources;
using Aspire.Cli.Utils;
using Aspire.Shared;
using Microsoft.Extensions.Logging;
using Microsoft.TemplateEngine.Abstractions;
using Microsoft.TemplateEngine.Edge.Template;
using NuGet.Versioning;

namespace Aspire.Cli.Templating;

internal sealed partial class TemplateEngineFactory
{
    private async Task<TemplateResult> CreateWithComputedValuesAsync(
        TemplateCreator creator,
        ITemplateInfo template,
        string name,
        string outputPath,
        Dictionary<string, string?> parameters,
        TemplateHostConfiguration configuration,
        PackageChannel? channel,
        bool allowNonEmptyOutput,
        CancellationToken cancellationToken)
    {
        // Siblings inherit exactly the output directory's ancestor/user/machine settings.
        // Template-owned relative sources also resolve against the rendered template's files.
        // Neither render is published until resolution and configuration stability succeed.
        var parent = Directory.GetParent(Path.TrimEndingDirectorySeparator(outputPath))!.FullName;
        Directory.CreateDirectory(parent);
        using var preliminary = TemporaryCacheDirectory.Create(parent, "aspire-template", DeleteCheckout, DeleteLease);
        var result = await creator.InstantiateAsync(
            template, name, null, preliminary.FullName, parameters, cancellationToken: cancellationToken);
        if (result.Status != CreationResultStatus.Success)
        {
            return CreationFailed(result);
        }
        ReadNuGetConfigurationFiles(preliminary.FullName);
        var outputDirectory = new DirectoryInfo(outputPath);
        var hasRetainedRootConfig = outputDirectory.Exists &&
            DotNetAppHostNuGetConfigMerger.TryFindNuGetConfigInDirectory(outputDirectory, out _);
        if (channel is not null && !hasRetainedRootConfig)
        {
            await templateNuGetConfigService.CreateNuGetConfigIfMissingAsync(channel, preliminary.FullName, outputPath, cancellationToken);
        }
        var originalConfigs = ReadNuGetConfigurationFiles(preliminary.FullName);
        foreach (var (symbol, source) in configuration.ValueSources)
        {
            if (!parameters.ContainsKey(symbol))
            {
                continue;
            }

            var workingDirectory = GetValueSourceWorkingDirectory(preliminary.FullName, source.WorkingDirectory);
            IReadOnlyList<NuGetVersion> versions;
            try
            {
                var configPaths = GetValueSourceNuGetConfigPaths(preliminary.FullName, outputPath, workingDirectory);
                versions = await nuGetClient.GetPackageVersionsAsync(source.PackageId, workingDirectory, configPaths, cancellationToken);
            }
            catch (NuGetOperationException ex)
            {
                logger.LogDebug("Template package version lookup failed: {Output}", ex.Output);
                throw new TemplateDiscoveryException(CliExitCodes.FailedToCreateNewProject,
                    string.Format(CultureInfo.CurrentCulture, TemplatingStrings.TemplatePackageVersionLookupFailed, source.PackageId, symbol));
            }
            var selected = versions
                .Where(version => (source.AllowPrerelease || !version.IsPrerelease) &&
                    source.VersionRange.Satisfies(version) &&
                    (source.VersionRange.Float is null || source.VersionRange.Float.Satisfies(version)))
                .OrderByDescending(version => version, VersionComparer.VersionRelease)
                .FirstOrDefault();
            if (selected is null)
            {
                throw new TemplateDiscoveryException(CliExitCodes.FailedToCreateNewProject,
                    string.Format(CultureInfo.CurrentCulture, TemplatingStrings.TemplatePackageVersionNotFound,
                        source.PackageId, source.VersionRange, source.AllowPrerelease, symbol));
            }
            parameters[symbol] = selected.ToNormalizedString();
        }

        // Reuse the same leased path so local package locations stay stable between renders.
        // All files here belong to this invocation, not to the user's output directory.
        DeleteTemplateDirectory(preliminary.FullName);
        DirectoryHelper.CreateWithOwnerOnlyPermissions(preliminary.FullName);
        result = await interactionService.ShowStatusAsync(
            TemplatingStrings.CreatingNewProject,
            () => creator.InstantiateAsync(template, name, null, preliminary.FullName, parameters, cancellationToken: cancellationToken),
            emoji: KnownEmojis.Rocket);
        if (result.Status != CreationResultStatus.Success)
        {
            return CreationFailed(result);
        }
        ReadNuGetConfigurationFiles(preliminary.FullName);
        if (channel is not null && !hasRetainedRootConfig)
        {
            await templateNuGetConfigService.CreateNuGetConfigIfMissingAsync(channel, preliminary.FullName, outputPath, cancellationToken);
        }
        var finalConfigs = ReadNuGetConfigurationFiles(preliminary.FullName);
        if (originalConfigs.Count != finalConfigs.Count ||
            originalConfigs.Any(pair => !finalConfigs.TryGetValue(pair.Key, out var content) || !pair.Value.AsSpan().SequenceEqual(content)))
        {
            // A computed version must not choose its own feeds or credentials. Rendering again
            // also detects indirect dependencies, such as conditional sources or renamed configs.
            throw new TemplateDiscoveryException(CliExitCodes.FailedToCreateNewProject, TemplatingStrings.TemplateNuGetConfigurationChanged);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var outputError = OutputPathHelper.ValidateOutputPath(outputPath, executionContext.WorkingDirectory.FullName, allowNonEmpty: allowNonEmptyOutput);
        if (outputError is not null)
        {
            interactionService.DisplayError(outputError);
            return new TemplateResult(CliExitCodes.FailedToCreateNewProject);
        }
        if (Directory.Exists(outputPath))
        {
            foreach (var file in Directory.EnumerateFiles(preliminary.FullName, "*", SearchOption.AllDirectories))
            {
                OutputPathHelper.EnsureOutputFileCanBeWritten(outputPath, Path.Combine(outputPath, Path.GetRelativePath(preliminary.FullName, file)));
            }
            var configRenames = new List<(string Source, string Destination)>();
            foreach (var configPath in finalConfigs.Keys)
            {
                var destination = Path.Combine(outputPath, configPath);
                var configDirectory = new DirectoryInfo(Path.GetDirectoryName(destination)!);
                if (configDirectory.Exists &&
                    DotNetAppHostNuGetConfigMerger.TryFindNuGetConfigInDirectory(configDirectory, out var existingConfig) &&
                    !string.Equals(existingConfig.Name, Path.GetFileName(destination), StringComparison.Ordinal))
                {
                    OutputPathHelper.EnsureOutputFileCanBeWritten(outputPath, existingConfig.FullName);
                    // Config discovery rejects multiple case variants. Keep one config,
                    // using the template's filename.
                    configRenames.Add((existingConfig.FullName, destination));
                }
            }
            foreach (var (source, destination) in configRenames)
            {
                File.Move(source, destination);
            }
            // Keep an existing directory's identity, permissions, and current-directory users.
            FileSystemHelper.CopyDirectory(preliminary.FullName, outputPath, overwrite: allowNonEmptyOutput);
        }
        else
        {
            preliminary.MoveTo(outputPath);
        }
        interactionService.DisplaySuccess(string.Format(CultureInfo.CurrentCulture, TemplatingStrings.ProjectCreatedSuccessfully, outputPath));
        return new TemplateResult(CliExitCodes.Success, outputPath);
    }

    private static string GetValueSourceWorkingDirectory(string root, string relativePath)
    {
        var path = Path.GetFullPath(relativePath, root);
        var relative = Path.GetRelativePath(root, path);
        if (Path.IsPathRooted(relativePath) || relative == ".." ||
            relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal) ||
            !Directory.Exists(path))
        {
            throw new TemplateDiscoveryException(CliExitCodes.InvalidCommand,
                string.Format(CultureInfo.CurrentCulture, TemplatingStrings.TemplateValueSourceWorkingDirectoryInvalid, relativePath));
        }

        return path;
    }

    private static IReadOnlyList<string> GetValueSourceNuGetConfigPaths(string stagingRoot, string outputRoot, string workingDirectory)
    {
        var paths = new List<string>();
        var directory = new DirectoryInfo(workingDirectory);
        while (true)
        {
            var relativePath = Path.GetRelativePath(stagingRoot, directory.FullName);
            var outputDirectory = new DirectoryInfo(Path.Combine(outputRoot, relativePath));
            DotNetAppHostNuGetConfigMerger.TryFindNuGetConfigInDirectory(directory, out var stagedConfig);
            FileInfo? retainedConfig = null;
            if (outputDirectory.Exists)
            {
                DotNetAppHostNuGetConfigMerger.TryFindNuGetConfigInDirectory(outputDirectory, out retainedConfig);
            }
            // A template-owned config replaces the matching destination config on
            // publication, so only retained configs absent from the render govern lookup.
            if ((stagedConfig ?? retainedConfig) is { } config)
            {
                paths.Add(config.FullName);
            }
            if (relativePath == ".")
            {
                break;
            }
            directory = directory.Parent!;
        }

        return paths;
    }

    private static Dictionary<string, byte[]> ReadNuGetConfigurationFiles(string root)
    {
        var configs = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var directories = new Stack<DirectoryInfo>();
        directories.Push(new DirectoryInfo(root));
        while (directories.TryPop(out var directory))
        {
            foreach (var entry in directory.EnumerateFileSystemInfos())
            {
                if (entry.LinkTarget is not null)
                {
                    throw new TemplateDiscoveryException(CliExitCodes.InvalidCommand, TemplatingStrings.TemplateStagingLinkNotSupported);
                }
                if (entry is DirectoryInfo child)
                {
                    directories.Push(child);
                }
            }
            if (DotNetAppHostNuGetConfigMerger.TryFindNuGetConfigInDirectory(directory, out var config))
            {
                configs.Add(Path.GetRelativePath(root, config.FullName), File.ReadAllBytes(config.FullName));
            }
        }

        return configs;
    }
}
