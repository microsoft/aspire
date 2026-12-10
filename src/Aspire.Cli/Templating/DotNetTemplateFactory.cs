// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.CommandLine;
using System.Globalization;
using Aspire.Cli.Certificates;
using Aspire.Cli.Commands;
using Aspire.Cli.Configuration;
using Aspire.Cli.DotNet;
using Aspire.Cli.Interaction;
using Aspire.Cli.NuGet;
using Aspire.Cli.Packaging;
using Aspire.Cli.Projects;
using Aspire.Cli.Resources;
using Aspire.Cli.Telemetry;
using Aspire.Cli.Utils;
using Microsoft.Extensions.Logging;

namespace Aspire.Cli.Templating;

internal class DotNetTemplateFactory(
    IInteractionService interactionService,
    IDotNetCliRunner runner,
    ICertificateService certificateService,
    INewCommandPrompter prompter,
    CliExecutionContext executionContext,
    IDotNetSdkInstaller sdkInstaller,
    IFeatures features,
    AspireCliTelemetry telemetry,
    ICliHostEnvironment hostEnvironment,
    TemplateNuGetConfigService templateNuGetConfigService,
    IEnvironment environment,
    ILogger<DotNetTemplateFactory> logger)
    : ITemplateFactory
{
    private const string NoTestFramework = "None";

    // Template-specific options
    private readonly Option<bool?> _localhostTldOption = new("--localhost-tld")
    {
        Description = TemplatingStrings.UseLocalhostTld_Description,
        DefaultValueFactory = _ => false
    };
    private readonly Option<bool?> _useRedisCacheOption = new("--use-redis-cache")
    {
        Description = TemplatingStrings.UseRedisCache_Description,
        DefaultValueFactory = _ => false
    };
    private readonly Option<string?> _testFrameworkOption = new("--test-framework")
    {
        Description = TemplatingStrings.PromptForTFMOptions_Description
    };
    private readonly Option<string?> _xunitVersionOption = new("--xunit-version")
    {
        Description = TemplatingStrings.EnterXUnitVersion_Description
    };

    public IEnumerable<ITemplate> GetTemplates()
    {
        if (!IsDotNetOnPath())
        {
            return [];
        }

        var showAllTemplates = features.IsFeatureEnabled(KnownFeatures.ShowAllTemplates, false);
        return GetTemplatesCore(showAllTemplates);
    }

    public async Task<IEnumerable<ITemplate>> GetTemplatesAsync(TemplateSource? source, CancellationToken cancellationToken = default)
    {
        if (source is not null)
        {
            return [];
        }

        if (!await IsDotNetSdkAvailableAsync(cancellationToken))
        {
            return [];
        }

        var showAllTemplates = features.IsFeatureEnabled(KnownFeatures.ShowAllTemplates, false);
        return GetTemplatesCore(showAllTemplates);
    }

    public async Task<IEnumerable<ITemplate>> GetInitTemplatesAsync(CancellationToken cancellationToken = default)
    {
        if (!await IsDotNetSdkAvailableAsync(cancellationToken))
        {
            return [];
        }

        return [CreateSingleFileTemplate()];
    }

    private async Task<bool> IsDotNetSdkAvailableAsync(CancellationToken cancellationToken)
    {
        try
        {
            var check = await sdkInstaller.CheckAsync(cancellationToken);
            return check.Success;
        }
        catch
        {
            return false;
        }
    }

    private bool IsDotNetOnPath()
    {
        // Check the private SDK installation first.
        var sdkInstallPath = Path.Combine(executionContext.SdksDirectory.FullName, "dotnet", DotNetSdkInstaller.MinimumSdkVersion);
        if (Directory.Exists(sdkInstallPath))
        {
            return true;
        }

        // Fall back to checking for dotnet on the system PATH.
        var dotnetFileName = environment.IsWindows() ? "dotnet.exe" : "dotnet";
        var pathVariable = environment.GetEnvironmentVariable("PATH") ?? string.Empty;

        foreach (var directory in pathVariable.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                if (File.Exists(Path.Combine(directory, dotnetFileName)))
                {
                    return true;
                }
            }
            catch
            {
                // Skip directories that can't be accessed.
            }
        }

        return false;
    }

    private IEnumerable<ITemplate> GetTemplatesCore(bool showAllTemplates)
    {
        yield return new CallbackTemplate(
            "aspire-starter",
            TemplatingStrings.AspireStarter_Description,
            (ctx, projectName) => OutputPathHelper.GetUniqueDefaultOutputPath(projectName, ctx.WorkingDirectory.FullName),
            ApplyExtraAspireStarterOptions,
            (template, inputs, parseResult, ct) => ApplyTemplateAsync(template, inputs, parseResult, PromptForExtraAspireStarterOptionsAsync, ct),
            languageId: KnownLanguageId.CSharp
            );

        yield return new CallbackTemplate(
            "aspire-ts-cs-starter",
            TemplatingStrings.AspireJsFrontendStarter_Description,
            (ctx, projectName) => OutputPathHelper.GetUniqueDefaultOutputPath(projectName, ctx.WorkingDirectory.FullName),
            ApplyExtraAspireJsFrontendStarterOptions,
            (template, inputs, parseResult, ct) => ApplyTemplateAsync(template, inputs, parseResult, PromptForExtraAspireJsFrontendStarterOptionsAsync, ct),
            languageId: KnownLanguageId.CSharp
            );

        if (showAllTemplates)
        {
            yield return new CallbackTemplate(
                KnownTemplateId.DotNetEmptyAppHost,
                TemplatingStrings.AspireEmptyDotNetTemplate_Description,
                (ctx, projectName) => OutputPathHelper.GetUniqueDefaultOutputPath(projectName, ctx.WorkingDirectory.FullName),
                ApplyDevLocalhostTldOption,
                ApplyTemplateWithNoExtraArgsAsync,
                languageId: KnownLanguageId.CSharp,
                isEmpty: true
                );

            yield return new CallbackTemplate(
                "aspire-apphost",
                TemplatingStrings.AspireAppHost_Description,
                (ctx, projectName) => OutputPathHelper.GetUniqueDefaultOutputPath(projectName, ctx.WorkingDirectory.FullName),
                ApplyDevLocalhostTldOption,
                ApplyTemplateWithNoExtraArgsAsync,
                languageId: KnownLanguageId.CSharp
                );

            yield return new CallbackTemplate(
                "aspire-servicedefaults",
                TemplatingStrings.AspireServiceDefaults_Description,
                (ctx, projectName) => OutputPathHelper.GetUniqueDefaultOutputPath(projectName, ctx.WorkingDirectory.FullName),
                _ => { },
                ApplyTemplateWithNoExtraArgsAsync,
                languageId: KnownLanguageId.CSharp
                );
        }

        // Folded into the last yieled template.
        var msTestTemplate = new CallbackTemplate(
            "aspire-mstest",
            TemplatingStrings.AspireMSTest_Description,
            (ctx, projectName) => OutputPathHelper.GetUniqueDefaultOutputPath(projectName, ctx.WorkingDirectory.FullName),
            _ => { },
            ApplyTemplateWithNoExtraArgsAsync,
            languageId: KnownLanguageId.CSharp
            );

        // Folded into the last yielded template.
        var nunitTemplate = new CallbackTemplate(
            "aspire-nunit",
            TemplatingStrings.AspireNUnit_Description,
            (ctx, projectName) => OutputPathHelper.GetUniqueDefaultOutputPath(projectName, ctx.WorkingDirectory.FullName),
            _ => { },
            ApplyTemplateWithNoExtraArgsAsync,
            languageId: KnownLanguageId.CSharp
            );

        // Folded into the last yielded template.
        var xunitTemplate = new CallbackTemplate(
            "aspire-xunit",
            TemplatingStrings.AspireXUnit_Description,
            (ctx, projectName) => OutputPathHelper.GetUniqueDefaultOutputPath(projectName, ctx.WorkingDirectory.FullName),
            _ => { },
            (template, inputs, parseResult, ct) => ApplyTemplateAsync(template, inputs, parseResult, PromptForExtraAspireXUnitOptionsAsync, ct),
            languageId: KnownLanguageId.CSharp
            );

        // Prepends a test framework selection step then calls the
        // underlying test template.
        if (showAllTemplates)
        {
            yield return new CallbackTemplate(
                "aspire-test",
                TemplatingStrings.IntegrationTestsTemplate_Description,
                (ctx, projectName) => OutputPathHelper.GetUniqueDefaultOutputPath(projectName, ctx.WorkingDirectory.FullName),
                _ => { },
                async (template, inputs, parseResult, ct) =>
                {
                    var testTemplate = await prompter.PromptForTemplateAsync(
                        [msTestTemplate, xunitTemplate, nunitTemplate],
                        ct
                    );

                    var testCallbackTemplate = (CallbackTemplate)testTemplate;
                    return await testCallbackTemplate.ApplyTemplateAsync(inputs, parseResult, ct);
                },
                languageId: KnownLanguageId.CSharp);
        }
    }

    private CallbackTemplate CreateSingleFileTemplate()
    {
        return new CallbackTemplate(
            "aspire-apphost-singlefile",
            TemplatingStrings.AspireAppHostSingleFile_Description,
            (ctx, projectName) => OutputPathHelper.GetUniqueDefaultOutputPath(projectName, ctx.WorkingDirectory.FullName),
            ApplyDevLocalhostTldOption,
            (template, inputs, parseResult, ct) => ApplySingleFileTemplate(template, inputs, parseResult, PromptForExtraAspireSingleFileOptionsAsync, ct),
            languageId: KnownLanguageId.CSharp,
            isEmpty: true
            );
    }

    private async Task<string[]> PromptForExtraAspireStarterOptionsAsync(ParseResult result, CancellationToken cancellationToken)
    {
        var extraArgs = new List<string>();

        await PromptForDevLocalhostTldOptionAsync(result, extraArgs, cancellationToken);
        await PromptForRedisCacheOptionAsync(result, extraArgs, cancellationToken);
        await PromptForTestFrameworkOptionsAsync(result, extraArgs, cancellationToken);

        return extraArgs.ToArray();
    }

    private async Task<string[]> PromptForExtraAspireSingleFileOptionsAsync(ParseResult result, CancellationToken cancellationToken)
    {
        var extraArgs = new List<string>();

        await PromptForDevLocalhostTldOptionAsync(result, extraArgs, cancellationToken);

        return extraArgs.ToArray();
    }

    private async Task<string[]> PromptForExtraAspireJsFrontendStarterOptionsAsync(ParseResult result, CancellationToken cancellationToken)
    {
        var extraArgs = new List<string>();

        await PromptForDevLocalhostTldOptionAsync(result, extraArgs, cancellationToken);
        await PromptForRedisCacheOptionAsync(result, extraArgs, cancellationToken);

        return extraArgs.ToArray();
    }

    private async Task<string[]> PromptForExtraAspireXUnitOptionsAsync(ParseResult result, CancellationToken cancellationToken)
    {
        var extraArgs = new List<string>();

        await PromptForXUnitVersionOptionsAsync(result, extraArgs, cancellationToken);

        return extraArgs.ToArray();
    }

    private async Task PromptForDevLocalhostTldOptionAsync(ParseResult result, List<string> extraArgs, CancellationToken cancellationToken)
    {
        var binding = PromptBinding.CreateBoolConfirm(result, _localhostTldOption, defaultValue: false);

        var useLocalhostTld = await interactionService.PromptConfirmAsync(
            TemplatingStrings.UseLocalhostTld_Prompt,
            binding: binding,
            cancellationToken: cancellationToken);

        if (useLocalhostTld)
        {
            interactionService.DisplayMessage(KnownEmojis.CheckMarkButton, TemplatingStrings.UseLocalhostTld_UsingLocalhostTld);
            extraArgs.Add("--localhost-tld");
        }
    }

    private async Task PromptForRedisCacheOptionAsync(ParseResult result, List<string> extraArgs, CancellationToken cancellationToken)
    {
        var binding = PromptBinding.CreateBoolConfirm(result, _useRedisCacheOption, interactiveDefault: true, nonInteractiveDefault: false);

        var useRedisCache = await interactionService.PromptConfirmAsync(
            TemplatingStrings.UseRedisCache_Prompt,
            binding: binding,
            cancellationToken: cancellationToken);

        if (useRedisCache)
        {
            interactionService.DisplayMessage(KnownEmojis.CheckMarkButton, TemplatingStrings.UseRedisCache_UsingRedisCache);
            extraArgs.Add("--use-redis-cache");
        }
    }

    private async Task PromptForTestFrameworkOptionsAsync(ParseResult result, List<string> extraArgs, CancellationToken cancellationToken)
    {
        var binding = PromptBinding.Create(result, _testFrameworkOption);
        var (wasProvided, _) = binding.Resolve();

        if (!wasProvided)
        {
            if (!hostEnvironment.SupportsInteractiveInput)
            {
                return;
            }

            var createTestProject = await interactionService.PromptConfirmAsync(
                TemplatingStrings.PromptForTFMOptions_Prompt,
                binding: PromptBinding.CreateDefault(false),
                cancellationToken: cancellationToken);

            if (!createTestProject)
            {
                return;
            }
        }

        var testFramework = await interactionService.PromptForSelectionAsync(
            TemplatingStrings.PromptForTFM_Prompt,
            ["MSTest", "NUnit", "xUnit.net", NoTestFramework],
            choice => string.Equals(choice, NoTestFramework, StringComparison.Ordinal) ? TemplatingStrings.None : choice,
            binding: binding,
            cancellationToken: cancellationToken);

        if (!string.Equals(testFramework, NoTestFramework, StringComparisons.CliInputOrOutput))
        {
            if (string.Equals(testFramework, "xUnit.net", StringComparison.OrdinalIgnoreCase))
            {
                await PromptForXUnitVersionOptionsAsync(result, extraArgs, cancellationToken);
            }

            interactionService.DisplayMessage(KnownEmojis.CheckMarkButton, string.Format(CultureInfo.CurrentCulture, TemplatingStrings.PromptForTFM_UsingForTesting, testFramework));

            extraArgs.Add("--test-framework");
            extraArgs.Add(testFramework);
        }
    }

    private async Task PromptForXUnitVersionOptionsAsync(ParseResult result, List<string> extraArgs, CancellationToken cancellationToken)
    {
        var binding = PromptBinding.Create(result, _xunitVersionOption, "v3mtp");

        var xunitVersion = await interactionService.PromptForSelectionAsync(
            TemplatingStrings.EnterXUnitVersion_Prompt,
            ["v2", "v3", "v3mtp"],
            choice => choice,
            binding: binding,
            cancellationToken: cancellationToken);

        extraArgs.Add("--xunit-version");
        extraArgs.Add(xunitVersion);
    }

    private void ApplyExtraAspireStarterOptions(Command command)
    {
        ApplyDevLocalhostTldOption(command);

        AddOptionIfMissing(command, _useRedisCacheOption);
        AddOptionIfMissing(command, _testFrameworkOption);
        AddOptionIfMissing(command, _xunitVersionOption);
    }

    private void ApplyExtraAspireJsFrontendStarterOptions(Command command)
    {
        ApplyDevLocalhostTldOption(command);

        AddOptionIfMissing(command, _useRedisCacheOption);
    }

    private void ApplyDevLocalhostTldOption(Command command)
    {
        AddOptionIfMissing(command, _localhostTldOption);
    }

    private static void AddOptionIfMissing(Command command, Option option)
    {
        if (!command.Options.Contains(option))
        {
            command.Options.Add(option);
        }
    }

    private async Task<TemplateResult> ApplyTemplateWithNoExtraArgsAsync(CallbackTemplate template, TemplateInputs inputs, ParseResult parseResult, CancellationToken cancellationToken)
    {
        return await ApplyTemplateAsync(template, inputs, parseResult, (_, _) => Task.FromResult(Array.Empty<string>()), cancellationToken);
    }

    private async Task<TemplateResult> ApplySingleFileTemplate(CallbackTemplate template, TemplateInputs inputs, ParseResult parseResult, Func<ParseResult, CancellationToken, Task<string[]>> extraArgsCallback, CancellationToken cancellationToken)
    {
        // For single-file templates invoked via InitCommand, use the working directory as the output
        if (inputs.UseWorkingDirectory)
        {
            return await ApplyTemplateAsync(
                template,
                inputs,
                executionContext.WorkingDirectory.Name,
                new TemplateOutputPath(executionContext.WorkingDirectory.FullName, AllowNonEmpty: false),
                parseResult,
                extraArgsCallback,
                cancellationToken
                );
        }
        else
        {
            return await ApplyTemplateAsync(
                template,
                inputs,
                parseResult,
                extraArgsCallback,
                cancellationToken
                );
        }
    }

    private async Task<TemplateResult> ApplyTemplateAsync(CallbackTemplate template, TemplateInputs inputs, ParseResult parseResult, Func<ParseResult, CancellationToken, Task<string[]>> extraArgsCallback, CancellationToken cancellationToken)
    {
        if (!await SdkInstallHelper.EnsureSdkInstalledAsync(sdkInstaller, interactionService, telemetry, cancellationToken: cancellationToken))
        {
            return new TemplateResult(CliExitCodes.SdkNotInstalled);
        }

        var name = await GetProjectNameAsync(inputs, template.Name, parseResult, cancellationToken);
        var outputPath = await GetOutputPathAsync(inputs, template.PathDeriver, name, parseResult, cancellationToken);

        if (outputPath is null)
        {
            return new TemplateResult(CliExitCodes.FailedToCreateNewProject);
        }

        return await ApplyTemplateAsync(template, inputs, name, outputPath, parseResult, extraArgsCallback, cancellationToken);
    }

    private async Task<TemplateResult> ApplyTemplateAsync(CallbackTemplate template, TemplateInputs inputs, string name, TemplateOutputPath output, ParseResult parseResult, Func<ParseResult, CancellationToken, Task<string[]>> extraArgsCallback, CancellationToken cancellationToken)
    {
        var outputPath = output.Path;
        try
        {
            // Resolve the template package first, matching the pre-extraction order in
            // release/13.3. Surfacing channel/version errors before prompting for extra args
            // avoids discarding answers the user just gave.
            var query = new TemplatePackageQuery(
                RequestedChannel: inputs.Channel,
                VersionOverride: inputs.Version,
                SourceOverride: inputs.Source,
                IncludePrHives: true);

            var selectedTemplateDetails = await templateNuGetConfigService.ResolveTemplatePackageAsync(query, cancellationToken);

            // Some templates have additional arguments that need to be applied to the `dotnet new` command
            // when it is executed. This callback will get those arguments and potentially prompt for them.
            var extraArgs = await extraArgsCallback(parseResult, cancellationToken);
            if (output.AllowNonEmpty)
            {
                // Generate away from existing files: SDK --force follows destination links.
                // Restore must wait until publication and the selected NuGet policy are in place.
                extraArgs = [.. extraArgs, "--force", "--no-restore"];
            }

            var installOutcome = await templateNuGetConfigService.InstallTemplatePackageAsync(
                selectedTemplateDetails,
                sourceOverride: inputs.Source,
                runner,
                TemplatingStrings.GettingTemplates,
                statusEmoji: KnownEmojis.Ice,
                cancellationToken);

            if (installOutcome.ExitCode != 0)
            {
                interactionService.DisplayLines(installOutcome.OutputLines);
                interactionService.DisplayError(string.Format(CultureInfo.CurrentCulture, TemplatingStrings.TemplateInstallationFailed, installOutcome.ExitCode));
                return new TemplateResult(CliExitCodes.FailedToInstallTemplates);
            }

            interactionService.DisplayMessage(KnownEmojis.Package, string.Format(CultureInfo.CurrentCulture, TemplatingStrings.UsingProjectTemplatesVersion, installOutcome.TemplateVersion));

            using var staging = output.AllowNonEmpty ? CreateStagingDirectory(outputPath) : null;
            var newProjectCollector = new OutputCollector();
            var newProjectExitCode = await interactionService.ShowStatusAsync(
                TemplatingStrings.CreatingNewProject,
                async () =>
                {
                    var options = new ProcessInvocationOptions()
                    {
                        StandardOutputCallback = newProjectCollector.AppendOutput,
                        StandardErrorCallback = newProjectCollector.AppendOutput,
                    };

                    var result = await runner.NewProjectAsync(
                                template.Name,
                                name,
                                staging?.FullName ?? outputPath,
                                extraArgs,
                                options,
                                cancellationToken);

                    return result;
                }, emoji: KnownEmojis.Rocket);

            if (newProjectExitCode != 0)
            {
                // Exit code 73 indicates that the output directory already contains files from a previous project
                // See: https://github.com/microsoft/aspire/issues/9685
                if (newProjectExitCode == 73)
                {
                    interactionService.DisplayError(TemplatingStrings.ProjectAlreadyExists);
                    return new TemplateResult(CliExitCodes.FailedToCreateNewProject);
                }

                interactionService.DisplayLines(newProjectCollector.GetLines());
                interactionService.DisplayError(string.Format(CultureInfo.CurrentCulture, TemplatingStrings.ProjectCreationFailed, newProjectExitCode));
                return new TemplateResult(CliExitCodes.FailedToCreateNewProject);
            }

            var generatedFiles = staging is not null
                ? PublishStagedTemplate(staging.FullName, output, selectedTemplateDetails.Channel,
                    configureNuGet: !string.IsNullOrWhiteSpace(inputs.Source) || selectedTemplateDetails.Channel.ShouldCreateNuGetConfig(), cancellationToken)
                : [];

            // Trust certificates (result not used since we're not launching an AppHost)
            _ = await certificateService.EnsureCertificatesTrustedAsync(cancellationToken);

            // Persist the resolved channel and exact SDK version into the scaffolded project's
            // aspire.config.json for channels whose name should be pinned (pr-<N>, daily, staging,
            // local). Local hives can contain packages from several builds, so the version keeps
            // later integration discovery aligned with the template package selected here.
            // Without this pin, `aspire update` on the new project skips the local-config
            // step in its channel-resolution precedence and falls through to either an
            // interactive prompt (when hives exist) or the Implicit/nuget.org channel —
            // silently moving a project scaffolded by a PR or daily CLI onto stable/nuget.org.
            // The `stable` channel is intentionally NOT persisted (ShouldPersistChannelName
            // excludes it): its packages live on nuget.org, so `aspire add`/`aspire restore`
            // continue to use the ambient NuGet config without a per-project pin. Mirrors the
            // TypeScript starter behavior in CliTemplateFactory.TypeScriptStarterTemplate.
            if (selectedTemplateDetails.Channel.ShouldPersistChannelName())
            {
                var config = AspireConfigFile.LoadOrCreate(outputPath);
                config.Channel = selectedTemplateDetails.Channel.Name;
                config.SdkVersion = selectedTemplateDetails.Package.Version;
                config.Save(outputPath);
            }

            // For channels that route Aspire packages to a custom feed, optionally create or update
            // a NuGet.config. If none exists in the current working directory, create one in the
            // newly created project's output directory. The `stable` channel is skipped inside
            // PromptToCreateNuGetConfigAsync (ShouldCreateNuGetConfig) because its packages
            // are on nuget.org and a <clear/>-based config would clobber the user's ambient sources.
            if (!await templateNuGetConfigService.CreateNuGetConfigForSourceOverrideAsync(inputs.Source, selectedTemplateDetails.Channel, outputPath, allowExistingConfig: output.AllowNonEmpty, cancellationToken))
            {
                await templateNuGetConfigService.PromptToCreateNuGetConfigAsync(selectedTemplateDetails.Channel, outputPath, allowExistingConfig: output.AllowNonEmpty, cancellationToken);
            }

            if (staging is not null)
            {
                var solutions = generatedFiles.Where(path => Path.GetExtension(path) is ".sln" or ".slnx").ToArray();
                var restoreTargets = solutions.Length > 0
                    ? solutions
                    : generatedFiles.Where(path => Path.GetExtension(path) is ".csproj" or ".fsproj" or ".vbproj").ToArray();
                foreach (var target in restoreTargets)
                {
                    var collector = new OutputCollector();
                    var restoreExitCode = await interactionService.ShowStatusAsync(
                        TemplatingStrings.RestoringTemplatePackages,
                        () => runner.RestoreAsync(new FileInfo(Path.Combine(outputPath, target)),
                            new ProcessInvocationOptions
                            {
                                StandardOutputCallback = collector.AppendOutput,
                                StandardErrorCallback = collector.AppendOutput
                            }, cancellationToken));
                    if (restoreExitCode != 0)
                    {
                        interactionService.DisplayLines(collector.GetLines());
                        interactionService.DisplayError(string.Format(CultureInfo.CurrentCulture, TemplatingStrings.TemplateRestoreFailed, restoreExitCode));
                        return new TemplateResult(CliExitCodes.FailedToCreateNewProject);
                    }
                }
            }

            interactionService.DisplaySuccess(string.Format(CultureInfo.CurrentCulture, TemplatingStrings.ProjectCreatedSuccessfully, outputPath));

            return new TemplateResult(CliExitCodes.Success, outputPath);
        }
        catch (OperationCanceledException)
        {
            return new TemplateResult(CliExitCodes.Cancelled);
        }
        catch (Exceptions.ChannelNotFoundException ex)
        {
            interactionService.DisplayError(ex.Message);
            return new TemplateResult(CliExitCodes.FailedToCreateNewProject);
        }
        catch (EmptyChoicesException ex)
        {
            interactionService.DisplayError(ex.Message);
            return new TemplateResult(CliExitCodes.FailedToCreateNewProject);
        }
        catch (NuGetPackageCacheException ex)
        {
            // Surface NuGet feed search failures (offline, inaccessible feed, etc.) with a friendly error
            // instead of letting them bubble up to the top-level "unexpected error" handler. The pre-extraction
            // init code went straight to `dotnet new install` and never invoked a NuGet search, so this catch
            // restores parity with the prior init failure mode for these scenarios.
            interactionService.DisplayError(ex.Message);
            return new TemplateResult(CliExitCodes.FailedToCreateNewProject);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Native template publication failed.");
            interactionService.DisplayError(ex.Message);
            return new TemplateResult(CliExitCodes.FailedToCreateNewProject);
        }
    }

    private TemporaryCacheDirectory CreateStagingDirectory(string outputPath)
    {
        var parent = Directory.GetParent(Path.TrimEndingDirectorySeparator(outputPath))?.FullName ?? outputPath;
        Directory.CreateDirectory(parent);
        return TemporaryCacheDirectory.Create(parent, "aspire-template",
            path => CleanupTemporaryPath(path, isDirectory: true),
            path => CleanupTemporaryPath(path, isDirectory: false));
    }

    private void CleanupTemporaryPath(string path, bool isDirectory)
    {
        try
        {
            if (isDirectory)
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, recursive: true);
                }
            }
            else
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not clean up native template staging path {Path}.", path);
        }
    }

    private static string[] PublishStagedTemplate(string stagingRoot, TemplateOutputPath output, PackageChannel channel, bool configureNuGet, CancellationToken cancellationToken)
    {
        OutputPathHelper.EnsureOutputDirectoryCanBeWritten(output);
        var files = new List<string>();
        var directories = new Stack<DirectoryInfo>();
        directories.Push(new DirectoryInfo(stagingRoot));
        while (directories.TryPop(out var directory))
        {
            OutputPathHelper.EnsureOutputDirectoryCanBeCreated(output.Path, Path.Combine(output.Path, Path.GetRelativePath(stagingRoot, directory.FullName)));
            foreach (var entry in directory.EnumerateFileSystemInfos())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (entry.LinkTarget is not null)
                {
                    throw new IOException(TemplatingStrings.TemplateStagingLinkNotSupported);
                }
                if (entry is DirectoryInfo child)
                {
                    directories.Push(child);
                }
                else
                {
                    var relativePath = Path.GetRelativePath(stagingRoot, entry.FullName);
                    OutputPathHelper.EnsureOutputFileCanBeWritten(output.Path, Path.Combine(output.Path, relativePath));
                    files.Add(relativePath);
                }
            }
        }
        if (channel.ShouldPersistChannelName())
        {
            OutputPathHelper.EnsureOutputFileCanBeWritten(output.Path, Path.Combine(output.Path, AspireConfigFile.FileName));
        }
        if (configureNuGet)
        {
            var targetDirectory = new DirectoryInfo(output.Path);
            FileInfo? config = null;
            if (targetDirectory.Exists)
            {
                DotNetAppHostNuGetConfigMerger.TryFindNuGetConfigInDirectory(targetDirectory, out config);
            }
            OutputPathHelper.EnsureOutputFileCanBeWritten(output.Path, config?.FullName ?? Path.Combine(output.Path, "nuget.config"));
        }
        cancellationToken.ThrowIfCancellationRequested();
        OutputPathHelper.NormalizeDestinationNuGetConfigCasing(output.Path, files);
        FileSystemHelper.CopyDirectory(stagingRoot, output.Path, overwrite: true);
        return files.ToArray();
    }

    private async Task<string> GetProjectNameAsync(TemplateInputs inputs, string templateName, ParseResult parseResult, CancellationToken cancellationToken)
    {
        if (inputs.Name is not { } name || !ProjectNameValidator.IsProjectNameValid(name))
        {
            var defaultName = templateName;
            name = await prompter.PromptForProjectNameAsync(defaultName, parseResult, cancellationToken);
        }

        return name;
    }

    private async Task<TemplateOutputPath?> GetOutputPathAsync(TemplateInputs inputs, Func<CliExecutionContext, string, string> pathDeriver, string projectName, ParseResult parseResult, CancellationToken cancellationToken)
    {
        var isExtensionHost = ExtensionHelper.IsExtensionHost(interactionService, out _, out _);
        var createProjectNameSubdirectory = await OutputPathHelper.PromptExtensionCreateProjectNameSubdirectoryAsync(
            interactionService,
            isExtensionHost,
            inputs.Output is not null,
            projectName,
            cancellationToken);

        var outputPathResolver = OutputPathHelper.CreateProjectNameSubdirectoryOutputPathResolver(createProjectNameSubdirectory, projectName);
        return await OutputPathHelper.ResolveOutputPathAsync(
            inputs.Output,
            executionContext.WorkingDirectory.FullName,
            async () =>
            {
                var defaultPath = pathDeriver(executionContext, projectName);
                var validator = OutputPathHelper.CreateOutputPathValidator(executionContext.WorkingDirectory.FullName, allowNonEmpty: true);
                return await prompter.PromptForOutputPath(defaultPath, parseResult, validator, outputPathResolver, cancellationToken);
            },
            interactionService,
            parseResult,
            hostEnvironment,
            cancellationToken);
    }
}
