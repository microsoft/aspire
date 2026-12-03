// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Cli.Configuration;
using Aspire.Cli.Interaction;

namespace Aspire.Cli.Projects;

/// <summary>
/// Service for managing AppHost language selection and persistence.
/// </summary>
internal sealed class LanguageService : ILanguageService
{
    private const string LanguageConfigKey = "appHost.language";

    private readonly IConfigurationService _configurationService;
    private readonly IInteractionService _interactionService;
    private readonly IAppHostProjectFactory _projectFactory;
    private readonly ILanguageDiscovery _languageDiscovery;
    private readonly CliExecutionContext _executionContext;
    private readonly IEnvironment _environment;

    public LanguageService(
        IConfigurationService configurationService,
        IInteractionService interactionService,
        IAppHostProjectFactory projectFactory,
        ILanguageDiscovery languageDiscovery,
        CliExecutionContext executionContext,
        IEnvironment environment)
    {
        _configurationService = configurationService;
        _interactionService = interactionService;
        _projectFactory = projectFactory;
        _languageDiscovery = languageDiscovery;
        _executionContext = executionContext;
        _environment = environment;
    }

    /// <inheritdoc />
    public async Task<IAppHostProject?> GetConfiguredProjectAsync(CancellationToken cancellationToken = default)
    {
        // Try new nested key first, then fall back to legacy flat key.
        // TODO: Remove "language" fallback once legacy .aspire/settings.json is no longer supported.
        // Tracked by https://github.com/microsoft/aspire/issues/15239
        var languageId = await _configurationService.GetConfigurationAsync(LanguageConfigKey, cancellationToken)
            ?? await _configurationService.GetConfigurationAsync("language", cancellationToken);

        if (string.IsNullOrWhiteSpace(languageId))
        {
            return null;
        }

        var language = _languageDiscovery.GetLanguageById(languageId);
        return language is not null ? _projectFactory.GetProject(language) : null;
    }

    /// <inheritdoc />
    public async Task SetLanguageAsync(IAppHostProject project, bool isGlobal = false, CancellationToken cancellationToken = default)
    {
        await SetLanguageAsync(project.LanguageId, isGlobal, cancellationToken);
    }

    private async Task SetLanguageAsync(string languageId, bool isGlobal, CancellationToken cancellationToken)
    {
        await _configurationService.SetConfigurationAsync(
            LanguageConfigKey,
            languageId,
            isGlobal,
            cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IAppHostProject> PromptForProjectAsync(CancellationToken cancellationToken = default)
    {
        var (project, _) = await PromptForProjectWithLanguageAsync(cancellationToken);
        return project;
    }

    /// <summary>
    /// Prompts for project selection and returns both the project and the language info.
    /// </summary>
    private async Task<(IAppHostProject project, LanguageInfo language)> PromptForProjectWithLanguageAsync(CancellationToken cancellationToken)
    {
        // Get all available languages from discovery
        var languages = (await _languageDiscovery.GetAvailableLanguagesAsync(cancellationToken)).ToList();

        // If only one option is available, return it without prompting
        if (languages.Count == 1)
        {
            var lang = languages[0];
            return (_projectFactory.GetProject(lang), lang);
        }

        _interactionService.DisplayMarkdown(
            """
            # Select AppHost Language

            Choose the programming language for your Aspire AppHost.
            This selection will be saved for future use.
            """);

        var selected = await _interactionService.PromptForSelectionAsync(
            "Which language would you like to use?",
            languages,
            GetLanguageDisplayName,
            cancellationToken: cancellationToken);

        return (_projectFactory.GetProject(selected), selected);
    }

    // The static LanguageInfo.DisplayName for TypeScript is "TypeScript (Node.js)" because the toolchain
    // is only known once the workspace is inspected. Resolve it against the working directory (an
    // "aspire init" AppHost is created under it, and resolution walks up to the workspace lockfile) so the
    // prompt names the package manager that will actually be used, e.g. "TypeScript (Bun)".
    private string GetLanguageDisplayName(LanguageInfo language)
    {
        return TypeScriptAppHostToolchainResolver.IsTypeScriptLanguage(language)
            ? TypeScriptAppHostToolchainResolver.GetTypeScriptDisplayName(_executionContext.WorkingDirectory, _environment)
            : language.DisplayName;
    }

    /// <inheritdoc />
    public async Task<IAppHostProject> GetOrPromptForProjectAsync(
        string? explicitLanguageId = null,
        bool saveLanguageSelection = true,
        CancellationToken cancellationToken = default)
    {
        var selection = await GetOrPromptForProjectSelectionAsync(explicitLanguageId, saveLanguageSelection, cancellationToken);

        return selection.Project;
    }

    /// <inheritdoc />
    public async Task<AppHostProjectSelection> GetOrPromptForProjectSelectionAsync(
        string? explicitLanguageId = null,
        bool saveLanguageSelection = true,
        CancellationToken cancellationToken = default)
    {
        // If explicitly specified, use that
        if (!string.IsNullOrWhiteSpace(explicitLanguageId))
        {
            var language = _languageDiscovery.GetLanguageById(explicitLanguageId);
            if (language is null)
            {
                _interactionService.DisplayError($"Unknown language: '{explicitLanguageId}'");
                throw new ArgumentException($"Unknown language: '{explicitLanguageId}'", nameof(explicitLanguageId));
            }

            return new AppHostProjectSelection(_projectFactory.GetProject(language), ShouldPersistSelection: false);
        }

        // Check if configured
        var configuredProject = await GetConfiguredProjectAsync(cancellationToken);
        if (configuredProject is not null)
        {
            return new AppHostProjectSelection(configuredProject, ShouldPersistSelection: false);
        }

        // Prompt for selection
        var (selectedProject, selectedLanguage) = await PromptForProjectWithLanguageAsync(cancellationToken);

        // Save the language ID
        if (saveLanguageSelection)
        {
            await SetLanguageAsync(selectedLanguage.LanguageId, isGlobal: false, cancellationToken);
            _interactionService.DisplayMessage(KnownEmojis.CheckMarkButton, $"Language preference saved to local configuration: {GetLanguageDisplayName(selectedLanguage)}");
        }

        return new AppHostProjectSelection(selectedProject, ShouldPersistSelection: !saveLanguageSelection);
    }
}
