// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.CommandLine;
using System.Globalization;
using System.IO.Hashing;
using System.Text;
using Aspire.Cli.Bundles;
using Aspire.Cli.Commands;
using Aspire.Cli.Git;
using Aspire.Cli.Interaction;
using Aspire.Cli.NuGet;
using Aspire.Cli.Packaging;
using Aspire.Cli.Resources;
using Aspire.Cli.Utils;
using Aspire.Shared;
using Microsoft.Extensions.Logging;
using Microsoft.TemplateEngine.Abstractions;
using Microsoft.TemplateEngine.Abstractions.Installer;
using Microsoft.TemplateEngine.Edge;
using Microsoft.TemplateEngine.Edge.Settings;
using Microsoft.TemplateEngine.Edge.Template;
using Microsoft.TemplateEngine.Utils;
using Spectre.Console;

namespace Aspire.Cli.Templating;

internal sealed partial class TemplateEngineFactory(
    CliExecutionContext executionContext,
    IBundleService bundleService,
    IInteractionService interactionService,
    INewCommandPrompter prompter,
    ICliHostEnvironment hostEnvironment,
    IGitClient git,
    TimeProvider timeProvider,
    IPackagingService packagingService,
    TemplateNuGetConfigService templateNuGetConfigService,
    INuGetClient nuGetClient,
    ILogger<TemplateEngineFactory> logger) : ITemplateFactory, IDisposable
{
    private readonly List<IDisposable> _resources = [];
    private readonly Dictionary<string, ITemplate[]> _discoveredTemplates = new(StringComparer.Ordinal);
    private bool _disposed;

    public IEnumerable<ITemplate> GetTemplates() => [];

    public Task<IEnumerable<ITemplate>> GetInitTemplatesAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IEnumerable<ITemplate>>([]);

    public async Task<IEnumerable<ITemplate>> GetTemplatesAsync(TemplateSource? source, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (source is null)
        {
            logger.LogDebug("Skipping template-engine discovery because no template source was supplied.");
            return [];
        }

        cancellationToken.ThrowIfCancellationRequested();
        var fullPath = source.Repository is null
            ? Path.GetFullPath(source.Path, executionContext.WorkingDirectory.FullName)
            : await GetRepositoryTemplateAsync(source.Repository, source.Path, source.RepositoryRef, cancellationToken);
        if (_discoveredTemplates.TryGetValue(fullPath, out var cached))
        {
            logger.LogDebug("Reusing {TemplateCount} discovered templates from {TemplatePath}.", cached.Length, fullPath);
            return cached;
        }

        // Reuse engine sessions for unchanged directories and immutable Git checkouts.
        // A ref can advance between searches; previously returned callbacks remain pinned.
        var resourceCount = _resources.Count;
        try
        {
            var templates = await DiscoverTemplatesAsync(fullPath, cancellationToken);
            _discoveredTemplates.Add(fullPath, templates);
            return templates;
        }
        catch
        {
            // Failed or cancelled installations have no callbacks that need their mounts.
            for (var index = _resources.Count - 1; index >= resourceCount; index--)
            {
                _resources[index].Dispose();
                _resources.RemoveAt(index);
            }
            throw;
        }
    }

    private async Task<ITemplate[]> DiscoverTemplatesAsync(string fullPath, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(fullPath))
        {
            logger.LogDebug("Template discovery directory {TemplatePath} does not exist.", fullPath);
            throw new TemplateDiscoveryException(CliExitCodes.InvalidCommand,
                string.Format(CultureInfo.CurrentCulture, NewCommandStrings.TemplateDirectoryNotFound, fullPath));
        }

        logger.LogDebug("Discovering templates in {TemplatePath}.", fullPath);

        // Register concrete built-ins instead of loading engine extensions dynamically, which
        // Native AOT cannot support. A virtual hive keeps these templates out of dotnet new's state.
        // https://github.com/dotnet/sdk/blob/main/src/TemplateEngine/Microsoft.TemplateEngine.Edge/DefaultTemplateEngineHost.cs
        var components = Microsoft.TemplateEngine.Edge.Components.AllComponents
            .Concat(Microsoft.TemplateEngine.Orchestrator.RunnableProjects.Components.AllComponents).ToList();
        var diagnostics = new TemplateEngineLoggerProvider();
        // The engine host disposes its logger factory, which must not own the application's logger factory.
        var engineLoggerFactory = LoggerFactory.Create(builder => builder
            .SetMinimumLevel(LogLevel.Error)
            .AddProvider(diagnostics));
        var host = new TemplateEngineHost(components, engineLoggerFactory);
        _resources.Add(host);
        var settings = new EngineEnvironmentSettings(host, virtualizeSettings: true);
        _resources.Add(settings);
        var manager = new TemplatePackageManager(settings);
        _resources.Add(manager);
        var installed = await manager.GetBuiltInManagedProvider().InstallAsync([new InstallRequest(fullPath)], cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var failures = installed.Where(result => !result.Success).ToArray();
        if (failures.Length > 0)
        {
            logger.LogDebug("Template source installation failed for {TemplatePath}; {FailureCount} install results failed.", fullPath, failures.Length);
            throw new TemplateDiscoveryException(CliExitCodes.FailedToInstallTemplates,
                string.Format(CultureInfo.CurrentCulture, NewCommandStrings.LocalTemplateLoadFailed,
                    string.Join(", ", failures.Select(result => result.Error))));
        }

        var creator = new TemplateCreator(settings);
        var templates = (await manager.GetTemplatesAsync(cancellationToken))
            .OrderBy(template => template.Name, StringComparer.OrdinalIgnoreCase)
            .Select(template => new CallbackTemplate(
                GetTemplateName(template),
                template.Name,
                (context, name) => OutputPathHelper.GetUniqueDefaultOutputPath(name, context.WorkingDirectory.FullName),
                _ => { },
                (_, templateInputs, result, token) => ApplyAsync(settings, creator, template, templateInputs, result, token))
            {
                SearchDescription = template.Description
            })
            .ToArray();
        cancellationToken.ThrowIfCancellationRequested();
        if (templates.Length == 0)
        {
            var errors = diagnostics.Errors;
            logger.LogDebug("No templates were discovered in {TemplatePath}.", fullPath);
            if (errors.Length > 0)
            {
                var diagnostic = string.Join(Environment.NewLine, errors);
                logger.LogError("Template engine failed to load templates from {TemplatePath}: {Diagnostic}", fullPath, diagnostic);
                throw new TemplateDiscoveryException(CliExitCodes.InvalidCommand,
                    string.Format(CultureInfo.CurrentCulture, NewCommandStrings.LocalTemplateLoadFailed,
                        TemplateEngineLoggerProvider.RemoveStackTraces(diagnostic)));
            }

            throw new TemplateDiscoveryException(CliExitCodes.InvalidCommand,
                string.Format(CultureInfo.CurrentCulture, NewCommandStrings.NoLocalTemplatesFound, fullPath));
        }

        // Returned callbacks still use the engine's mounts. Keep them alive through generation;
        // immutable repository checkouts are retained in the SHA-keyed cache across invocations.
        logger.LogDebug("Discovered {TemplateCount} templates in the configured source.", templates.Length);
        return templates;
    }

    private async Task<string> GetRepositoryTemplateAsync(string repository, string templatePath, string? reference, CancellationToken cancellationToken)
    {
        var cacheRoot = Path.Combine(executionContext.CacheDirectory.FullName, "git");
        var pathRoot = Path.Combine(cacheRoot, "repository");
        var relativePath = TemplateSource.GetRepositoryRelativePath(templatePath, pathRoot);

        interactionService.DisplaySourceTrustWarning(executionContext);
        try
        {
            // Ref resolution can authenticate even when its commit is already cached.
            // Keep Git outside animated status so authentication prompts remain visible.
            var resolveRemoteRef = reference is null || !GitClient.IsCommitSha(reference);
            logger.LogDebug("Resolving repository template source; remote reference lookup required: {ResolveRemoteRef}.", resolveRemoteRef);
            if (resolveRemoteRef)
            {
                interactionService.DisplayTemplateGitFetchNotice(repository, templatePath, reference, hostEnvironment.SupportsInteractiveTerminalInput);
            }
            var sha = await WithGitTimeoutAsync(
                token => git.ResolveReferenceAsync(repository, reference, executionContext.WorkingDirectory, GitCommandMode.Captured, token), cancellationToken);
            logger.LogDebug("Resolved repository template source to commit {Commit}.", sha);
            cancellationToken.ThrowIfCancellationRequested();
            // Different paths and refs at the same commit share the complete repository snapshot.
            // NUL separates the repository address and SHA without ambiguous delimiters.
            var identity = $"{repository}\0{sha}";
            var key = Convert.ToHexString(XxHash3.Hash(Encoding.UTF8.GetBytes(identity))).ToLowerInvariant();
            var cacheDirectory = Path.Combine(cacheRoot, key);
            DirectoryHelper.CreateWithOwnerOnlyPermissions(cacheRoot);
            if (Directory.Exists(cacheDirectory))
            {
                logger.LogDebug("Reusing cached repository template checkout at {CacheDirectory}.", cacheDirectory);
                return GetRepositoryTemplatePath(cacheDirectory, relativePath);
            }

            logger.LogDebug("Repository template checkout is not cached; fetching commit {Commit}.", sha);
            if (!resolveRemoteRef)
            {
                interactionService.DisplayTemplateGitFetchNotice(repository, templatePath, reference, hostEnvironment.SupportsInteractiveTerminalInput);
            }
            using var checkout = TemporaryCacheDirectory.Create(cacheRoot, "repo", DeleteCheckout, DeleteLease);
            var repositoryRoot = new DirectoryInfo(Path.Combine(checkout.FullName, "repository"));
            await CheckoutRepositoryAsync(repository, repositoryRoot, sha, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            // Root templates must not copy Git history/configuration into generated projects.
            Directory.Move(Path.Combine(repositoryRoot.FullName, ".git"), Path.Combine(checkout.FullName, ".git"));
            GetRepositoryTemplatePath(checkout.FullName, relativePath);
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                // Publish only complete checkouts. Concurrent invocations can safely use the winner;
                // the losing temporary checkout is removed by its lease owner on disposal.
                checkout.MoveTo(cacheDirectory);
                logger.LogDebug("Published repository template checkout at {CacheDirectory}.", cacheDirectory);
            }
            catch (IOException) when (Directory.Exists(cacheDirectory))
            {
                logger.LogDebug("Repository template checkout was already cached at {CacheDirectory}.", cacheDirectory);
            }

            return GetRepositoryTemplatePath(cacheDirectory, relativePath);
        }
        catch (GitReferenceException ex)
        {
            logger.LogDebug("Repository template reference was not found or the checkout did not match the requested commit.");
            throw new TemplateDiscoveryException(CliExitCodes.FailedToInstallTemplates,
                string.Format(CultureInfo.CurrentCulture, NewCommandStrings.TemplateRepositoryRefNotFound, ex.Reference));
        }
        catch (GitCommandException ex)
        {
            logger.LogDebug("Repository template acquisition failed: {Failure}, exit code {ExitCode}.", ex.Failure, ex.ExitCode);
            var message = ex.ExitCode is int exitCode
                ? string.Format(CultureInfo.CurrentCulture, NewCommandStrings.TemplateRepositoryGitExited, exitCode, ex.Message)
                : ex.Message;
            throw new TemplateDiscoveryException(CliExitCodes.FailedToInstallTemplates, message);
        }
    }

    private Task CheckoutRepositoryAsync(string repository, DirectoryInfo destination, string commitSha, CancellationToken cancellationToken) =>
        WithGitTimeoutAsync(async token =>
        {
            if (!GitClient.IsCommitSha(commitSha))
            {
                throw new ArgumentException("A full commit SHA is required.", nameof(commitSha));
            }
            if (!Path.IsPathRooted(repository) && !repository.Contains(':'))
            {
                var localPath = Path.GetFullPath(repository, executionContext.WorkingDirectory.FullName);
                if (Directory.Exists(localPath))
                {
                    logger.LogDebug("Resolving repository template source as a local repository.");
                    repository = localPath;
                }
            }

            // Fetch the resolved SHA rather than a movable ref. Depth-one fetches also avoid
            // local clone hard links, so cleanup cannot change source object attributes.
            // https://git-scm.com/docs/git-fetch
            var location = new GitRepositoryLocation(destination, IsBare: false);
            await git.InitializeAsync(executionContext.WorkingDirectory, location,
                commitSha.Length == 64 ? "sha256" : "sha1", GitCommandMode.Captured, token);
            await git.FetchAsync(location, repository, commitSha, GitCommandMode.Captured, token);
            await git.CheckoutAsync(location, GitCommandMode.Captured, token);
            var actualSha = await git.GetCommitAsync(location, "HEAD", GitCommandMode.Captured, token);
            if (!string.Equals(actualSha, commitSha, StringComparison.OrdinalIgnoreCase))
            {
                logger.LogDebug("Repository template checkout commit {ActualCommit} does not match resolved commit {ExpectedCommit}.", actualSha, commitSha);
                throw new GitReferenceException(commitSha);
            }

            logger.LogDebug("Verified repository template checkout at commit {Commit}.", actualSha);
            return true;
        }, cancellationToken);

    private async Task<T> WithGitTimeoutAsync<T>(Func<CancellationToken, Task<T>> operation, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var deadline = new CancellationTokenSource(GitClient.OperationTimeout, timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        try
        {
            return await operation(linked.Token);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            logger.LogDebug("Repository template Git operation timed out.");
            throw new GitCommandException(GitFailure.TimedOut, null);
        }
    }

    private static string GetRepositoryTemplatePath(string checkout, string relativePath)
    {
        var repositoryRoot = Path.Combine(checkout, "repository");
        var fullPath = Path.GetFullPath(relativePath, repositoryRoot);
        // A repository-relative path must not escape through a checked-out symbolic link.
        for (var directory = new DirectoryInfo(fullPath); directory is not null && directory.FullName != repositoryRoot; directory = directory.Parent)
        {
            if (directory.LinkTarget is not null)
            {
                throw new TemplateDiscoveryException(CliExitCodes.InvalidCommand, NewCommandStrings.TemplateRepositoryPathInvalid);
            }
        }

        if (!Directory.Exists(fullPath))
        {
            throw new TemplateDiscoveryException(CliExitCodes.InvalidCommand,
                string.Format(CultureInfo.CurrentCulture, NewCommandStrings.TemplateDirectoryNotFound, fullPath));
        }

        return fullPath;
    }

    private void DeleteCheckout(string path)
    {
        try
        {
            DeleteTemplateDirectory(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Could not delete template checkout because cleanup failed with {ExceptionType}.", ex.GetType().Name);
        }
    }

    private static void DeleteTemplateDirectory(string path)
    {
        if (Directory.Exists(path))
        {
            // Git object files can be read-only on Windows. Do not follow repository
            // symlinks while clearing that bit or touch files outside this directory.
            foreach (var file in Directory.EnumerateFiles(path, "*", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint
            }))
            {
                var attributes = File.GetAttributes(file);
                if ((attributes & FileAttributes.ReadOnly) != 0)
                {
                    File.SetAttributes(file, attributes & ~FileAttributes.ReadOnly);
                }
            }
            Directory.Delete(path, recursive: true);
        }
    }

    private void DeleteLease(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Could not delete template checkout lease because cleanup failed with {ExceptionType}.", ex.GetType().Name);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        for (var i = _resources.Count - 1; i >= 0; i--)
        {
            _resources[i].Dispose();
        }

        _resources.Clear();
        _discoveredTemplates.Clear();
    }

    private async Task<TemplateResult> ApplyAsync(IEngineEnvironmentSettings settings, TemplateCreator creator, ITemplateInfo template, TemplateInputs inputs, ParseResult parseResult, CancellationToken cancellationToken)
    {
        var hostConfiguration = await TemplateHostConfiguration.LoadAsync(settings, template, cancellationToken);
        TemplatePromptDefaults promptDefaults;
        try
        {
            promptDefaults = await TemplatePromptDefaults.LoadAsync(settings, template, hostConfiguration, cancellationToken);
        }
        catch (TemplateAuthoringException ex)
        {
            return CreationFailed(CreationResultStatus.TemplateIssueDetected, ex.Message);
        }

        var name = inputs.Name is { } explicitName && ProjectNameValidator.IsProjectNameValid(explicitName)
            ? explicitName
            : await prompter.PromptForProjectNameAsync(
                string.IsNullOrWhiteSpace(template.DefaultName) ? GetTemplateName(template) : template.DefaultName, parseResult, cancellationToken);
        var isExtensionHost = ExtensionHelper.IsExtensionHost(interactionService, out _, out _);
        var createSubdirectory = await OutputPathHelper.PromptExtensionCreateProjectNameSubdirectoryAsync(
            interactionService, isExtensionHost, inputs.Output is not null, name, cancellationToken);
        var output = await OutputPathHelper.ResolveOutputPathAsync(
            inputs.Output,
            executionContext.WorkingDirectory.FullName,
            () => prompter.PromptForOutputPath(
                OutputPathHelper.GetUniqueDefaultOutputPath(name, executionContext.WorkingDirectory.FullName),
                parseResult,
                OutputPathHelper.CreateOutputPathValidator(executionContext.WorkingDirectory.FullName, allowNonEmpty: true),
                OutputPathHelper.CreateProjectNameSubdirectoryOutputPathResolver(createSubdirectory, name),
                cancellationToken),
            interactionService,
            parseResult,
            hostEnvironment,
            cancellationToken);
        if (output is null)
        {
            return new TemplateResult(CliExitCodes.FailedToCreateNewProject);
        }

        var outputPath = output.Path;
        var allowNonEmptyOutput = output.AllowNonEmpty;
        var parameters = new Dictionary<string, string?>(StringComparer.Ordinal);
        var computedParameters = hostConfiguration.ValueSources.Keys.ToHashSet(StringComparer.Ordinal);
        PackageChannel? identityChannel = null;
        PackageChannel? templateChannel = null;
        // Root NuGet policy is explicitly requested by the selected host file, independently
        // of language tags and AspireVersion. A polyglot template can pin its SDK version
        // without needing a root config; a template with .NET consumers can opt in.
        // Resolve required policy before generation so an unavailable channel cannot leave files.
        if (hostConfiguration.CreateNuGetConfig)
        {
            templateChannel = await GetIdentityPackageChannelAsync(cancellationToken);
            if (templateChannel is null)
            {
                return new TemplateResult(CliExitCodes.InvalidCommand);
            }
            identityChannel = templateChannel;
        }
        try
        {
            var evaluatedDefaults = promptDefaults.Evaluate(settings, name, cancellationToken);
            // Disabled parameters must be skipped before injecting well-known values even without
            // prompts: a full SDK version is not a valid value for a major/minor-only choice.
            var promptState = template.ParameterDefinitions.Any(parameter =>
                !string.IsNullOrEmpty(parameter.Precedence.IsEnabledCondition) || !string.IsNullOrEmpty(parameter.Precedence.IsRequiredCondition))
                ? new TemplateParameterPromptState(settings, template, name, logger, computedParameters)
                : null;
            foreach (var parameter in promptState?.Parameters ?? template.ParameterDefinitions)
            {
                if (parameter.IsName || parameter.Type != "parameter" ||
                    parameter.Precedence.PrecedenceDefinition is PrecedenceDefinition.Implicit or PrecedenceDefinition.Disabled)
                {
                    continue;
                }

                cancellationToken.ThrowIfCancellationRequested();
                if (promptState is not null && !promptState.IsEnabled(parameter))
                {
                    continue;
                }

                string? value;
                if (computedParameters.Contains(parameter.Name))
                {
                    // Render valid version-shaped placeholders only in disposable staging.
                    // The final render always receives the resolved package version instead.
                    value = "0.0.0";
                }
                else if (parameter.Name.Equals("AspireVersion", StringComparison.OrdinalIgnoreCase))
                {
                    value = executionContext.IdentitySdkVersion;
                }
                else if (parameter.Name.Equals("AspireNuGetSource", StringComparison.OrdinalIgnoreCase))
                {
                    identityChannel ??= await GetIdentityPackageChannelAsync(cancellationToken);
                    if (identityChannel is null)
                    {
                        return new TemplateResult(CliExitCodes.InvalidCommand);
                    }

                    // Ambient channels do not identify one feed. Leave the template's own
                    // default intact rather than injecting the channel's display label.
                    value = identityChannel.Mappings is { Length: > 0 } ? identityChannel.SourceDetails : parameter.DefaultValue;
                }
                else if (!hostEnvironment.SupportsInteractiveInput || hostConfiguration.IsHidden(parameter.Name))
                {
                    // Leave hidden values unset, not explicitly defaulted: coalesce symbols use
                    // whether a value was supplied to choose generated fallbacks such as random ports.
                    continue;
                }
                else
                {
                    var defaultValue = evaluatedDefaults.GetValueOrDefault(parameter.Name);
                    value = await PromptForParameterAsync(
                        parameter, promptState?.IsRequired(parameter) ?? parameter.Precedence.IsRequired,
                        hostConfiguration.GetDisplayName(parameter.Name), defaultValue ?? parameter.DefaultValue, cancellationToken);
                    if (defaultValue is not null && value == defaultValue)
                    {
                        // Accepting a projected fallback must remain omission: submitting it as
                        // user input changes native coalesce and suppliedness semantics.
                        continue;
                    }
                }

                if (value is null)
                {
                    continue;
                }

                if (promptState is not null && !promptState.TrySetValue(parameter, value))
                {
                    return CreationFailed(CreationResultStatus.InvalidParamValues, parameter.Name);
                }

                parameters[parameter.Name] = value;
            }
        }
        catch (TemplateAuthoringException ex)
        {
            return CreationFailed(CreationResultStatus.TemplateIssueDetected, ex.Message);
        }

        if (computedParameters.Any(parameters.ContainsKey))
        {
            return await CreateWithComputedValuesAsync(
                creator, template, name, outputPath, parameters, hostConfiguration, templateChannel, allowNonEmptyOutput, cancellationToken);
        }

        // Validate through the engine before it creates the output directory. TemplateCreator
        // returns post-actions as metadata; this flow deliberately does not execute them.
        var preview = await creator.InstantiateAsync(template, name, null, outputPath, parameters, dryRun: true, cancellationToken: cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (preview.Status != CreationResultStatus.Success)
        {
            return CreationFailed(preview);
        }

        if (!await PrepareOutputAsync(outputPath, allowNonEmptyOutput, cancellationToken))
        {
            return new TemplateResult(CliExitCodes.FailedToCreateNewProject);
        }

        OutputPathHelper.EnsureOutputDirectoryCanBeWritten(output);
        foreach (var change in preview.CreationEffects!.FileChanges)
        {
            var filePath = Path.GetFullPath(change.TargetRelativePath, outputPath);
            OutputPathHelper.EnsureOutputFileCanBeWritten(outputPath, filePath);
        }
        OutputPathHelper.NormalizeDestinationNuGetConfigCasing(outputPath, preview.CreationEffects.FileChanges.Select(change => change.TargetRelativePath));

        var result = await interactionService.ShowStatusAsync(
            TemplatingStrings.CreatingNewProject,
            () => creator.InstantiateAsync(template, name, null, outputPath, parameters, cancellationToken: cancellationToken),
            emoji: KnownEmojis.Rocket);
        cancellationToken.ThrowIfCancellationRequested();
        if (result.Status != CreationResultStatus.Success)
        {
            return CreationFailed(result);
        }

        if (templateChannel is not null)
        {
            await templateNuGetConfigService.CreateNuGetConfigIfMissingAsync(templateChannel, outputPath, cancellationToken);
        }

        interactionService.DisplaySuccess(string.Format(CultureInfo.CurrentCulture, TemplatingStrings.ProjectCreatedSuccessfully, outputPath));
        return new TemplateResult(CliExitCodes.Success, outputPath);
    }

    private async Task<bool> PrepareOutputAsync(string outputPath, bool allowNonEmptyOutput, CancellationToken cancellationToken)
    {
        // Source templates validate with a dry run or a staged render. Wait until that succeeds
        // to extract the bundle, then check for files added while we were preparing the project.
        cancellationToken.ThrowIfCancellationRequested();
        await bundleService.EnsureExtractedAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        var outputError = OutputPathHelper.ValidateOutputPath(outputPath, executionContext.WorkingDirectory.FullName, allowNonEmpty: allowNonEmptyOutput);
        if (outputError is not null)
        {
            interactionService.DisplayError(outputError);
            return false;
        }

        return true;
    }

    private async Task<PackageChannel?> GetIdentityPackageChannelAsync(CancellationToken cancellationToken)
    {
        // Resolve source projection and explicitly requested NuGet policy against the same CLI
        // identity used for version injection, without querying feeds. PackagingService also
        // handles PR hives and explicit local/source overrides.
        var channels = (await packagingService.GetChannelsAsync(cancellationToken, executionContext.IdentityChannel)).ToArray();
        var channel = channels.FirstOrDefault(channel =>
            string.Equals(channel.Name, executionContext.IdentityChannel, StringComparisons.ChannelName));
        if (channel is null)
        {
            interactionService.DisplayError(string.Format(CultureInfo.CurrentCulture,
                NewCommandStrings.NoChannelFoundMatching,
                executionContext.IdentityChannel,
                string.Join(", ", channels.Select(channel => channel.Name))));
        }

        return channel;
    }

    private async Task<string?> PromptForParameterAsync(ITemplateParameter parameter, bool required, string? displayName, string? defaultValue, CancellationToken cancellationToken)
    {
        var prompt = (!string.IsNullOrWhiteSpace(displayName) ? displayName
            : !string.IsNullOrWhiteSpace(parameter.DisplayName)
            ? parameter.DisplayName
            : !string.IsNullOrWhiteSpace(parameter.Description) ? parameter.Description : parameter.Name).EscapeMarkup();
        if (string.Equals(parameter.DataType, "bool", StringComparison.OrdinalIgnoreCase))
        {
            var value = await interactionService.PromptConfirmAsync(
                prompt,
                binding: PromptBinding.CreateDefault(bool.TryParse(defaultValue, out var booleanDefault) && booleanDefault),
                cancellationToken: cancellationToken);
            return value ? "true" : "false";
        }

        if (parameter.Choices is { Count: > 0 } choices)
        {
            // Multi-choice defaults accept "web|worker" or "web,worker"; single-choice keys are literal.
            var defaults = defaultValue is { } choiceDefault
                ? parameter.AllowMultipleValues ? choiceDefault.Split(MultiValueParameter.MultiValueSeparators) : [choiceDefault]
                : [];
            var keys = choices.Keys.OrderByDescending(key => defaults.Contains(key, StringComparer.OrdinalIgnoreCase)).ToArray();
            string FormatChoice(string key) => (string.IsNullOrWhiteSpace(choices[key].DisplayName) ? key : choices[key].DisplayName).EscapeMarkup();
            if (parameter.AllowMultipleValues)
            {
                var selected = await interactionService.PromptForSelectionsAsync(
                    prompt, keys, FormatChoice,
                    preSelected: keys.Where(key => defaults.Contains(key, StringComparer.OrdinalIgnoreCase)),
                    optional: !required,
                    cancellationToken: cancellationToken);
                return string.Join('|', selected);
            }

            if (!required && string.IsNullOrEmpty(defaultValue))
            {
                // The extension identifies choices by display text, so the skip label must also be unique.
                var skipLabel = TemplatingStrings.Skip.EscapeMarkup();
                while (keys.Any(key => FormatChoice(key) == skipLabel))
                {
                    skipLabel = $"({skipLabel})";
                }

                // Omission is distinct from an empty value or a template choice whose key is "Skip".
                var optionalChoices = keys.Select(key => (Value: (string?)key, DisplayName: FormatChoice(key)))
                    .Prepend((Value: (string?)null, DisplayName: skipLabel));
                var selected = await interactionService.PromptForSelectionAsync(
                    prompt, optionalChoices, choice => choice.DisplayName, cancellationToken: cancellationToken);
                return selected.Value;
            }

            return await interactionService.PromptForSelectionAsync(prompt, keys, FormatChoice, cancellationToken: cancellationToken);
        }

        return await interactionService.PromptForStringAsync(
            prompt,
            required: required,
            binding: PromptBinding.CreateDefault<string?>(defaultValue ?? string.Empty),
            cancellationToken: cancellationToken);
    }

    private TemplateResult CreationFailed(ITemplateCreationResult result) => CreationFailed(result.Status, result.ErrorMessage);

    private TemplateResult CreationFailed(CreationResultStatus status, string? errorMessage)
    {
        interactionService.DisplayError(string.Format(CultureInfo.CurrentCulture, NewCommandStrings.LocalTemplateCreationFailed, status, errorMessage));
        return new TemplateResult(CliExitCodes.FailedToCreateNewProject);
    }

    private static string GetTemplateName(ITemplateInfo template) =>
        template.ShortNameList.Count > 0 ? template.ShortNameList[0] : template.Identity;
}
