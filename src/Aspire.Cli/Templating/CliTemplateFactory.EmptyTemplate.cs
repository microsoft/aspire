// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Cli.Interaction;
using Aspire.Cli.Resources;
using Aspire.Cli.Scaffolding;
using Microsoft.Extensions.Logging;
using Semver;
using Spectre.Console;

namespace Aspire.Cli.Templating;

internal sealed partial class CliTemplateFactory
{
    private async Task<TemplateResult> ApplyEmptyAppHostTemplateAsync(CallbackTemplate template, TemplateInputs inputs, System.CommandLine.ParseResult parseResult, CancellationToken cancellationToken)
    {
        var languageId = inputs.Language;
        if (string.IsNullOrWhiteSpace(languageId))
        {
            _interactionService.DisplayError("Language selection is required.");
            return new TemplateResult(CliExitCodes.InvalidCommand);
        }

        var language = _languageDiscovery.GetLanguageById(languageId);
        if (language is null)
        {
            _interactionService.DisplayError($"Unknown language: '{languageId}'");
            return new TemplateResult(CliExitCodes.InvalidCommand);
        }

        var projectName = inputs.Name;
        if (string.IsNullOrWhiteSpace(projectName))
        {
            var defaultName = template.Name;
            projectName = await _prompter.PromptForProjectNameAsync(defaultName, parseResult, cancellationToken);
        }

        var outputPath = await ResolveOutputPathAsync(inputs, template.PathDeriver, projectName, parseResult, cancellationToken);
        if (outputPath is null)
        {
            return new TemplateResult(CliExitCodes.FailedToCreateNewProject);
        }

        _logger.LogDebug("Applying empty AppHost template. LanguageId: {LanguageId}, Language: {LanguageDisplayName}, ProjectName: {ProjectName}, OutputPath: {OutputPath}.", languageId, language.DisplayName, projectName, outputPath);

        var useLocalhostTld = await ResolveUseLocalhostTldAsync(parseResult, cancellationToken);

        TemplateResult templateResult;
        try
        {
            // `aspire new` only accepts a missing or empty output directory (OutputPathHelper.ValidateOutputPath),
            // so after a failed scaffold everything in it was written by this run and can be removed. Without
            // that, a retry of the same command fails because the directory is no longer empty.
            var outputDirectoryExisted = Directory.Exists(outputPath);
            var outputDirectoryWasEmpty = !outputDirectoryExisted || !Directory.EnumerateFileSystemEntries(outputPath).Any();

            if (!outputDirectoryExisted)
            {
                Directory.CreateDirectory(outputPath);
            }

            var isCsharp = language.LanguageId.Value.Equals(Projects.KnownLanguageId.CSharp, StringComparison.OrdinalIgnoreCase);
            if (isCsharp)
            {
                // Do this first so there is no prompt while status is displayed for creating project.
                if (!await _templateNuGetConfigService.CreateNuGetConfigForSourceOverrideAsync(inputs.Source, inputs.Channel, outputPath, cancellationToken))
                {
                    await _templateNuGetConfigService.PromptToCreateNuGetConfigAsync(inputs.Channel, outputPath, cancellationToken);
                }
            }

            templateResult = await _interactionService.ShowStatusAsync(
                TemplatingStrings.CreatingNewProject,
                (Func<Task<TemplateResult>>)(async () =>
                {
                    if (isCsharp)
                    {
                        _logger.LogDebug("Using embedded C# empty AppHost template for '{OutputPath}'.", outputPath);
                        await WriteCSharpEmptyAppHostAsync(inputs.Version, outputPath, projectName, useLocalhostTld, cancellationToken);

                        if (!string.IsNullOrEmpty(inputs.Channel))
                        {
                            var aspireVersion = string.IsNullOrWhiteSpace(inputs.Version)
                                ? _executionContext.IdentitySdkVersion
                                : inputs.Version;
                            var config = Configuration.AspireConfigFile.LoadOrCreate(outputPath);
                            config.Channel = inputs.Channel;
                            config.SdkVersion = aspireVersion;
                            config.Save(outputPath);
                        }
                    }
                    else
                    {
                        _logger.LogDebug("Using scaffolding service for language '{LanguageDisplayName}' in '{OutputPath}'.", language.DisplayName, outputPath);
                        var context = new ScaffoldContext(
                            language,
                            new DirectoryInfo(outputPath),
                            projectName,
                            SdkVersion: inputs.Version,
                            Channel: inputs.Channel,
                            PackageSourceOverride: inputs.Source);
                        var scaffolded = false;
                        try
                        {
                            scaffolded = await _scaffoldingService.ScaffoldAsync(context, cancellationToken);
                        }
                        finally
                        {
                            if (!scaffolded && outputDirectoryWasEmpty)
                            {
                                RemoveFailedScaffoldOutput(outputPath, deleteDirectory: !outputDirectoryExisted);
                            }
                        }

                        if (!scaffolded)
                        {
                            return new TemplateResult((int)CliExitCodes.FailedToCreateNewProject);
                        }

                        if (useLocalhostTld)
                        {
                            await ApplyLocalhostTldToScaffoldedRunProfileAsync(outputPath, projectName, cancellationToken);
                        }
                    }

                    return new TemplateResult((int)CliExitCodes.Success, outputPath);
                }), emoji: KnownEmojis.Rocket);

            if (templateResult.ExitCode != CliExitCodes.Success)
            {
                return templateResult;
            }

            if (!isCsharp)
            {
                await _templateNuGetConfigService.CreateNuGetConfigForSourceOverrideAsync(inputs.Source, inputs.Channel, outputPath, cancellationToken);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _interactionService.DisplayError($"Failed to create project files: {ex.Message}");
            return new TemplateResult(CliExitCodes.FailedToCreateNewProject);
        }

        _interactionService.DisplaySuccess($"Created {language.DisplayName.EscapeMarkup()} project at {outputPath.EscapeMarkup()}");
        DisplayPostCreationInstructions(outputPath);

        return templateResult;
    }

    private void RemoveFailedScaffoldOutput(string outputPath, bool deleteDirectory)
    {
        try
        {
            if (deleteDirectory)
            {
                Directory.Delete(outputPath, recursive: true);
                return;
            }

            // The directory was empty but already existed, for example `-o .`; keep the directory itself.
            var outputDirectory = new DirectoryInfo(outputPath);
            foreach (var entry in outputDirectory.EnumerateFileSystemInfos())
            {
                if (entry is DirectoryInfo directory && directory.LinkTarget is null)
                {
                    directory.Delete(recursive: true);
                }
                else
                {
                    entry.Delete();
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Failed to remove the output of the failed scaffold in '{OutputPath}'.", outputPath);
        }
    }

    private async Task<bool> ResolveUseLocalhostTldAsync(System.CommandLine.ParseResult parseResult, CancellationToken cancellationToken)
    {
        var binding = PromptBinding.CreateBoolConfirm(parseResult, _localhostTldOption, defaultValue: false);

        var useLocalhostTld = await _interactionService.PromptConfirmAsync(
            TemplatingStrings.UseLocalhostTld_Prompt,
            binding: binding,
            cancellationToken: cancellationToken);

        if (useLocalhostTld)
        {
            _interactionService.DisplayMessage(KnownEmojis.CheckMarkButton, TemplatingStrings.UseLocalhostTld_UsingLocalhostTld);
        }

        return useLocalhostTld;
    }

    private async Task ApplyLocalhostTldToScaffoldedRunProfileAsync(string outputPath, string projectName, CancellationToken cancellationToken)
    {
        var hostName = $"{projectName.ToLowerInvariant()}.dev.localhost";

        var aspireConfigPath = Path.Combine(outputPath, Configuration.AspireConfigFile.FileName);
        if (!File.Exists(aspireConfigPath))
        {
            _logger.LogDebug("Skipping localhost TLD update because aspire.config.json was not found in '{OutputPath}'.", outputPath);
            return;
        }

        var content = await File.ReadAllTextAsync(aspireConfigPath, cancellationToken);
        var updatedContent = content.Replace("://localhost", $"://{hostName}", StringComparison.Ordinal);
        if (!string.Equals(content, updatedContent, StringComparison.Ordinal))
        {
            await File.WriteAllTextAsync(aspireConfigPath, updatedContent, cancellationToken);
        }
    }

    private async Task WriteCSharpEmptyAppHostAsync(string? templateVersion, string outputPath, string projectName, bool useLocalhostTld, CancellationToken cancellationToken)
    {
        var aspireVersion = string.IsNullOrWhiteSpace(templateVersion)
            ? _executionContext.IdentitySdkVersion
            : templateVersion;
        var projectNameLower = projectName.ToLowerInvariant();
        var ports = GenerateRandomPorts();
        var hostName = useLocalhostTld ? $"{projectNameLower}.dev.localhost" : "localhost";
        string ApplyAllTokens(string content) => ApplyTokens(content, projectName, projectNameLower, aspireVersion, ports, hostName)
            .Replace("{{appHostDirectives}}", GetCSharpAppHostDirectives(aspireVersion), StringComparison.Ordinal);

        _logger.LogDebug("Writing C# empty AppHost template files to '{OutputPath}' with Aspire version '{AspireVersion}'.", outputPath, aspireVersion);
        await CopyTemplateTreeToDiskAsync("empty-apphost", outputPath, ApplyAllTokens, cancellationToken);
    }

    internal static string GetCSharpAppHostDirectives(string aspireVersion)
    {
        // The Dotnet integration and package-only AppHosts ship in Aspire 17.
        var version = SemVersion.Parse(aspireVersion, SemVersionStyles.Strict);
        var directives = version.Major >= 17
            ? $"#:package Aspire.Hosting.AppHost@{aspireVersion}\n#:package Aspire.Hosting.Dotnet@{aspireVersion}"
            : $"#:sdk Aspire.AppHost.Sdk@{aspireVersion}";

        // Earlier SDKs and some 17.0 previews defaulted away from the CLI bundle.
        // Keep the opt-in for all 17.0 previews because PR builds are not ordered by package version.
        if (version.Major < 17 ||
            (version.Major == 17 && version.Minor == 0 && version.Patch == 0 && version.IsPrerelease))
        {
            directives += "\n#:property AspireUseCliBundle=true";
        }

        return directives;
    }
}
