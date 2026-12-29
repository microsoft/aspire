// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.CommandLine;
using System.CommandLine.Completions;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aspire.Cli.Agents;
using Aspire.Cli.Agents.AspireSkills;
using Aspire.Cli.Agents.Copilot;
using Aspire.Cli.Agents.Hooks;
using Aspire.Cli.Agents.OpenCode;
using Aspire.Cli.Agents.Playwright;
using Aspire.Cli.Configuration;
using Aspire.Cli.Git;
using Aspire.Cli.Interaction;
using Aspire.Cli.Projects;
using Aspire.Cli.Resources;
using Aspire.Cli.Utils;
using Microsoft.Extensions.Logging;
using Spectre.Console;

namespace Aspire.Cli.Commands;

/// <summary>
/// Command that initializes configuration and copied skills for selected agents.
/// This is the new command under 'aspire agent init'.
/// </summary>
internal sealed class AgentInitCommand : BaseCommand
{
    private readonly IAgentEnvironmentDetector _agentEnvironmentDetector;
    private readonly IReadOnlyList<IAgentClient> _clients;
    private readonly PlaywrightCliInstaller _playwrightCliInstaller;
    private readonly IGitRepository _gitRepository;
    private readonly ILanguageDiscovery _languageDiscovery;
    private readonly ITelemetryHookConfigurator _telemetryHookConfigurator;
    private readonly ICliHostEnvironment _hostEnvironment;
    private readonly IConfigurationService _configurationService;
    private readonly IProjectLocator _projectLocator;
    private readonly ILogger<AgentInitCommand> _logger;
    private static readonly string[] s_skillChoices =
        [CommonAgentApplicators.AspireSkillName, SkillDefinition.PlaywrightCli.Name, SkillDefinition.DotnetInspect.Name];

    public AgentInitCommand(
        IAgentEnvironmentDetector agentEnvironmentDetector,
        IEnumerable<IAgentClient> clients,
        PlaywrightCliInstaller playwrightCliInstaller,
        IGitRepository gitRepository,
        ILanguageDiscovery languageDiscovery,
        ITelemetryHookConfigurator telemetryHookConfigurator,
        IConfigurationService configurationService,
        IProjectLocator projectLocator,
        CommonCommandServices services)
        : base("init", AgentCommandStrings.InitCommand_Description, services)
    {
        _agentEnvironmentDetector = agentEnvironmentDetector;
        _clients = clients.ToArray();
        AgentsOption = CreateAgentsOption(_clients);
        _playwrightCliInstaller = playwrightCliInstaller;
        _gitRepository = gitRepository;
        _languageDiscovery = languageDiscovery;
        _telemetryHookConfigurator = telemetryHookConfigurator;
        _hostEnvironment = services.HostEnvironment;
        _configurationService = configurationService;
        _projectLocator = projectLocator;
        _logger = services.LoggerFactory.CreateLogger<AgentInitCommand>();
        Options.Add(s_workspaceRootOption);
        Options.Add(s_mcpOption);
        Options.Add(s_removeSkillCopiesOption);
        Options.Add(AgentsOption);
        Options.Add(s_scopeOption);
        Options.Add(s_skillsOption);
    }

    internal Option<string?> AgentsOption { get; }
    internal static readonly Option<AgentConfigurationScope> s_scopeOption = CreateScopeOption();

    internal static readonly Option<string?> s_workspaceRootOption = new("--workspace-root")
    {
        Description = AgentCommandStrings.InitCommand_WorkspaceRootOptionDescription
    };

    internal static readonly Option<string?> s_skillsOption = CreateSkillsOption();

    /// <summary>
    /// Confirms whether standalone <c>aspire agent init</c> configures the Aspire MCP server for
    /// selected agent environments. This option is only registered on this command — <c>aspire
    /// new</c> and <c>aspire init</c> do not add it, so MCP configuration is unavailable from
    /// those chained flows by construction. Omitting the option defaults to "no"; passing
    /// <c>--mcp</c> opts in, and <c>--mcp=false</c> is an explicit opt-out.
    /// </summary>
    internal static readonly Option<bool?> s_mcpOption = new("--mcp")
    {
        Description = AgentCommandStrings.InitCommand_McpOptionDescription,
        Recursive = true
    };

    /// <summary>
    /// Authorizes deleting copied Aspire skill folders that the Aspire skills plugin replaces at the
    /// selected scope. Those folders can contain user edits, so omitting the option asks interactively
    /// (defaulting to "no") and keeps them in non-interactive runs.
    /// </summary>
    internal static readonly Option<bool?> s_removeSkillCopiesOption = new("--remove-skill-copies")
    {
        Description = AgentCommandStrings.InitCommand_RemoveSkillCopiesOptionDescription,
        Recursive = true
    };

    private static Option<string?> CreateSkillsOption()
    {
        var supportedSkills = string.Join(",", s_skillChoices);
        var option = new Option<string?>("--skills")
        {
            HelpName = "skills",
            Description = string.Format(CultureInfo.InvariantCulture, AgentCommandStrings.InitCommand_SkillsOptionDescription,
                supportedSkills, ConsoleInteractionService.AllChoice, ConsoleInteractionService.NoneChoice),
            Recursive = true,
            Arity = ArgumentArity.ExactlyOne,
            CustomParser = result =>
            {
                if (result.Tokens.Count != 1)
                {
                    return null;
                }

                // For example: "aspire,playwright-cli". "all" selects these skills/tools, never MCP.
                var value = result.Tokens[0].Value;
                var selected = ConsoleInteractionService.MatchChoices(value, s_skillChoices, static name => name);
                if (selected is null || selected.Count == 0 &&
                    !string.Equals(value, ConsoleInteractionService.NoneChoice, StringComparison.OrdinalIgnoreCase))
                {
                    result.AddError(string.Format(CultureInfo.CurrentCulture, AgentCommandStrings.InitCommand_InvalidSkills,
                        value, supportedSkills, ConsoleInteractionService.AllChoice, ConsoleInteractionService.NoneChoice));
                }

                return value;
            }
        };
        option.CompletionSources.Clear();
        option.CompletionSources.Add([.. s_skillChoices, ConsoleInteractionService.AllChoice, ConsoleInteractionService.NoneChoice]);

        return option;
    }

    private static Option<string?> CreateAgentsOption(IReadOnlyList<IAgentClient> clients)
    {
        var supportedClients = string.Join(",", clients.Select(static client => client.Id));
        var option = new Option<string?>("--agents")
        {
            HelpName = "agents",
            Description = string.Format(CultureInfo.InvariantCulture, AgentCommandStrings.InitCommand_EnvironmentsOptionDescription,
                supportedClients, ConsoleInteractionService.AllChoice, ConsoleInteractionService.NoneChoice),
            Recursive = true,
            Arity = ArgumentArity.ExactlyOne,
            CustomParser = result =>
            {
                if (result.Tokens.Count == 0)
                {
                    return null;
                }

                var value = result.Tokens[0].Value;
                var selected = ConsoleInteractionService.MatchChoices(value, clients, static client => client.Id);
                if (selected is null || selected.Count == 0 &&
                    !string.Equals(value, ConsoleInteractionService.NoneChoice, StringComparison.OrdinalIgnoreCase))
                {
                    result.AddError(string.Format(CultureInfo.CurrentCulture, AgentCommandStrings.InitCommand_InvalidEnvironments,
                        value, supportedClients, ConsoleInteractionService.AllChoice, ConsoleInteractionService.NoneChoice));
                }

                return value;
            }
        };
        option.CompletionSources.Clear();
        option.CompletionSources.Add(_ =>
            [.. clients.Select(static client => new CompletionItem(client.Id)),
                new CompletionItem(ConsoleInteractionService.AllChoice), new CompletionItem(ConsoleInteractionService.NoneChoice)]);
        return option;
    }

    private static Option<AgentConfigurationScope> CreateScopeOption()
    {
        var option = new Option<AgentConfigurationScope>("--scope")
        {
            HelpName = "project|global",
            Description = AgentCommandStrings.InitCommand_ScopeOptionDescription,
            Recursive = true,
            Arity = ArgumentArity.ExactlyOne
        };
        // Native enum parsing also accepts numeric and composite values; scope is one named choice.
        option.Validators.Add(result =>
        {
            if (result.Tokens.Count == 1 &&
                Enum.TryParse<AgentConfigurationScope>(result.Tokens[0].Value, ignoreCase: true, out _) &&
                !Enum.GetNames<AgentConfigurationScope>().Contains(result.Tokens[0].Value, StringComparer.OrdinalIgnoreCase))
            {
                result.AddError(string.Format(CultureInfo.CurrentCulture, AgentCommandStrings.InitCommand_InvalidScope, result.Tokens[0].Value));
            }
        });
        option.CompletionSources.Clear();
        option.CompletionSources.Add(static _ => [new CompletionItem("project"), new CompletionItem("global")]);

        return option;
    }

    /// <summary>
    /// Public entry point for executing the init command.
    /// This allows McpInitCommand to delegate to this implementation.
    /// </summary>
    internal Task<CommandResult> ExecuteCommandAsync(ParseResult parseResult, CancellationToken cancellationToken)
    {
        return ExecuteAsync(parseResult, cancellationToken);
    }

    /// <summary>
    /// Prompts the user to run agent init after a successful command, then chains into agent init if accepted.
    /// Used by commands (e.g. <c>aspire init</c>, <c>aspire new</c>) to offer agent init as a follow-up step.
    /// Chained flows never register <c>--mcp</c> and never offer MCP server configuration: this
    /// method always executes agent init with MCP configuration unavailable, so MCP remains an
    /// explicit opt-in reachable only through standalone <c>aspire agent init</c>.
    /// The agent, skill, and scope bindings reuse the standalone command's non-interactive selection semantics.
    /// </summary>
    internal async Task<AgentInitExecutionResult> PromptAndChainAsync(
        IInteractionService interactionService,
        int previousResultExitCode,
        DirectoryInfo workspaceRoot,
        DirectoryInfo configurationDirectory,
        PromptBinding<bool> agentInitBinding,
        PromptBinding<string?> agentsBinding,
        PromptBinding<string?> skillsBinding,
        PromptBinding<AgentConfigurationScope> scopeBinding,
        PromptBinding<bool> removeSkillCopiesBinding,
        CancellationToken cancellationToken)
    {
        if (previousResultExitCode != CliExitCodes.Success)
        {
            return new(previousResultExitCode, [], []);
        }

        // Add a separating line between prompt and previous work in aspire new and aspire init.
        interactionService.DisplayEmptyLine();

        var runAgentInit = await interactionService.PromptConfirmAsync(
            SharedCommandStrings.PromptRunAgentInit,
            binding: agentInitBinding,
            cancellationToken: cancellationToken);

        if (runAgentInit)
        {
            return await ExecuteAgentInitAsync(
                workspaceRoot, configurationDirectory, agentsBinding, skillsBinding,
                scopeBinding, mcpBinding: null, removeSkillCopiesBinding, cancellationToken);
        }

        return new(CliExitCodes.Success, [], []);
    }

    protected override async Task<CommandResult> ExecuteAsync(ParseResult parseResult, CancellationToken cancellationToken)
    {
        var workspaceRoot = await PromptForWorkspaceRootAsync(parseResult, cancellationToken);
        var result = await ExecuteAgentInitAsync(
            workspaceRoot,
            configurationDirectory: null,
            PromptBinding.Create(parseResult, AgentsOption),
            PromptBinding.Create(parseResult, s_skillsOption, CommonAgentApplicators.AspireSkillName),
            PromptBinding.Create(parseResult, s_scopeOption, AgentConfigurationScope.Project),
            PromptBinding.CreateBoolConfirm(parseResult, s_mcpOption, defaultValue: false),
            PromptBinding.CreateBoolConfirm(parseResult, s_removeSkillCopiesOption, defaultValue: false),
            cancellationToken);
        return CommandResult.FromExitCode(result.ExitCode);
    }

    private async Task<FileInfo?> FindAppHostAsync(DirectoryInfo searchDirectory, bool useSettings, CancellationToken cancellationToken)
    {
        // Discover the AppHost without the advisory configuration-source checks performed
        // by UseOrFindAppHostProjectFileAsync. Agent setup only consumes saved settings.
        var appHost = useSettings ? await _projectLocator.GetAppHostFromSettingsAsync(cancellationToken) : null;
        if (appHost is null)
        {
            // DefaultFiltered also adds the AppHost named by aspire.config.json in a parent directory. Without
            // settings, discovery must stay inside the search directory, which ExplicitDirectory guarantees.
            var scope = useSettings ? AppHostDiscoveryScope.DefaultFiltered : AppHostDiscoveryScope.ExplicitDirectory;
            var candidates = await _projectLocator.FindAppHostProjectFilesAsync(
                searchDirectory, scope, cancellationToken, skipValidation: true);
            appHost = candidates.Count switch
            {
                1 => candidates[0],
                > 1 when _hostEnvironment.SupportsInteractiveInput => await InteractionService.PromptForSelectionAsync(
                    InteractionServiceStrings.SelectAppHostToUse,
                    candidates,
                    file => $"{file.Name.EscapeMarkup()} ({Path.GetRelativePath(searchDirectory.FullName, file.FullName).EscapeMarkup()})",
                    cancellationToken: cancellationToken),
                // Without interactive input there is no way to choose between several AppHosts, and
                // agent init has no AppHost option. The AppHost only supplies optional skill-source
                // settings and the AGENTS.md start flow, so continue as when no AppHost is found.
                _ => null
            };
        }

        return appHost;
    }

    private async Task<DirectoryInfo> PromptForWorkspaceRootAsync(ParseResult parseResult, CancellationToken cancellationToken)
    {
        // Try to discover the git repository root to use as the default workspace root
        var gitRoot = await _gitRepository.GetRootAsync(cancellationToken);
        var defaultWorkspaceRoot = gitRoot ?? ExecutionContext.WorkingDirectory;

        // Prompt the user for the workspace root
        var workspaceRootPath = await InteractionService.PromptForFilePathAsync(
            McpCommandStrings.InitCommand_WorkspaceRootPrompt,
            binding: PromptBinding.Create(parseResult, s_workspaceRootOption, defaultWorkspaceRoot.FullName),
            validator: path =>
            {
                if (string.IsNullOrWhiteSpace(path))
                {
                    return ValidationResult.Error(McpCommandStrings.InitCommand_WorkspaceRootRequired);
                }

                if (!Directory.Exists(path))
                {
                    return ValidationResult.Error(string.Format(CultureInfo.InvariantCulture, McpCommandStrings.InitCommand_WorkspaceRootNotFound, path));
                }

                return ValidationResult.Success();
            },
            directory: true,
            cancellationToken: cancellationToken);

        return new DirectoryInfo(workspaceRootPath);
    }

    private async Task<AgentInitExecutionResult> ExecuteAgentInitAsync(
        DirectoryInfo workspaceRoot,
        DirectoryInfo? configurationDirectory,
        PromptBinding<string?> agentsBinding,
        PromptBinding<string?> skillsBinding,
        PromptBinding<AgentConfigurationScope> scopeBinding,
        PromptBinding<bool>? mcpBinding,
        PromptBinding<bool> removeSkillCopiesBinding,
        CancellationToken cancellationToken)
    {
        // Chained flows (`aspire new`, `aspire init`) pass the directory of the app they created. Standalone
        // runs discover the AppHost at most once because discovery can prompt for a selection.
        var discoverAppHost = configurationDirectory is null;
        Task<FileInfo?>? discoveredAppHost = null;
        Task<FileInfo?> GetDiscoveredAppHostAsync() =>
            discoveredAppHost ??= FindAppHostAsync(ExecutionContext.WorkingDirectory, useSettings: true, cancellationToken);

        var (agentsProvided, requestedAgents) = agentsBinding.Resolve();
        IReadOnlyList<IAgentClient> selectedClients;
        if (agentsProvided && requestedAgents is not null)
        {
            var matchedClients = ConsoleInteractionService.MatchChoices(requestedAgents, _clients, static client => client.Id);
            if (matchedClients is null)
            {
                InteractionService.DisplayError(string.Format(CultureInfo.CurrentCulture, AgentCommandStrings.InitCommand_InvalidEnvironments,
                    requestedAgents, string.Join(",", _clients.Select(static client => client.Id)),
                    ConsoleInteractionService.AllChoice, ConsoleInteractionService.NoneChoice));
                return new(CliExitCodes.InvalidCommand, [], []);
            }

            selectedClients = matchedClients;
        }
        else
        {
            var context = new AgentEnvironmentScanContext
            {
                WorkingDirectory = ExecutionContext.WorkingDirectory,
                RepositoryRoot = workspaceRoot
            };
            var detectedEnvironments = await InteractionService.ShowStatusAsync(
                McpCommandStrings.InitCommand_DetectingAgentEnvironments,
                async () => await _agentEnvironmentDetector.DetectAsync(context, cancellationToken),
                emoji: KnownEmojis.Robot);

            // Shared discovery does not authorize configuring another agent. Defaults
            // express detected agent use, independently of assets and their destinations.
            var defaultClients = _clients
                .Where(client => (client.Environments & detectedEnvironments) != AgentEnvironment.None).ToArray();
            if (defaultClients.Length == 0)
            {
                defaultClients = [_clients.Single(client => string.Equals(client.Id, CopilotAgentClient.ClientId, StringComparisons.AgentClientId))];
            }

            selectedClients = await InteractionService.PromptForSelectionsAsync(
                AgentCommandStrings.InitCommand_SelectAgentsPrompt,
                _clients.OrderByDescending(client => defaultClients.Contains(client)),
                static client => client.DisplayName.EscapeMarkup(),
                preSelected: defaultClients,
                optional: true,
                binding: agentsBinding.WithDefault(string.Join(",", defaultClients.Select(static client => client.Id))),
                echoSelected: false,
                cancellationToken: cancellationToken);
        }

        // Both explicit and interactive opt-outs stop before acquiring the skill catalog.
        if (selectedClients.Count == 0)
        {
            // AGENTS.md describes the AppHost to any agent, not a client's configuration, so choosing no client
            // still writes it, as choosing no skill does below. Scope is not prompted for without a client, so
            // only an explicit `--scope global` skips the project file.
            var (noClientScopeProvided, noClientScope) = scopeBinding.Resolve();
            if ((noClientScopeProvided ? noClientScope : scopeBinding.DefaultValue) is AgentConfigurationScope.Project &&
                !await WriteAgentInstructionsAsync(
                    workspaceRoot,
                    discoverAppHost ? null : configurationDirectory,
                    GetDiscoveredAppHostAsync,
                    aspireSkillsRegistered: false,
                    cancellationToken))
            {
                InteractionService.DisplayWarning(AgentCommandStrings.ConfigurationCompletedWithErrors);
                return new(CliExitCodes.InvalidCommand, [], []);
            }

            InteractionService.DisplaySubtleMessage(AgentCommandStrings.InitCommand_NoConfigurationSelected);
            return new(CliExitCodes.Success, [], []);
        }

        // Detect the AppHost language to determine which skills to offer.
        // When no language is detected (e.g., standalone `aspire agent init`), language-restricted skills are excluded.
        var detectedLanguage = await _languageDiscovery.DetectLanguageRecursiveAsync(workspaceRoot, cancellationToken);
        var availableSkillChoices = s_skillChoices
            .Where(name => name != SkillDefinition.DotnetInspect.Name || SkillDefinition.DotnetInspect.IsApplicableToLanguage(detectedLanguage))
            .ToArray();
        var (skillsProvided, requestedSkills) = skillsBinding.Resolve();
        var showSkillWarnings = (_hostEnvironment.SupportsInteractiveInput && (!skillsProvided || requestedSkills is null)) ||
            ConsoleInteractionService.MatchChoices(requestedSkills ?? CommonAgentApplicators.AspireSkillName,
                availableSkillChoices, static name => name)?.Contains(CommonAgentApplicators.AspireSkillName) is true;
        IReadOnlyList<SkillSource> skillSources = [];
        string? skillConfigurationError = null;
        if (showSkillWarnings)
        {
            configurationDirectory ??= (await GetDiscoveredAppHostAsync())?.Directory ?? ExecutionContext.WorkingDirectory;
            try
            {
                skillSources = SkillSource.Resolve(configurationDirectory, new FileInfo(_configurationService.GetSettingsFilePath(isGlobal: true)));
                var usesPlugins = selectedClients.Any(client => client.Id != OpenCodeAgentClient.ClientId);
                var usesOpenCode = selectedClients.Any(client => client.Id == OpenCodeAgentClient.ClientId);
                List<IReadOnlyList<(string Label, string Value)>> sourceDetails = [];
                foreach (var skillSource in skillSources)
                {
                    var sourceName = skillSource.GetName();
                    List<(string Label, string Value)> details = [(SharedCommandStrings.SourceName, sourceName)];
                    if (usesPlugins)
                    {
                        details.Add((SharedCommandStrings.SourceGitRepository, skillSource.GetRepositoryUrl()));
                        if (skillSource.Ref is not null)
                        {
                            details.Add((SharedCommandStrings.SourceRef, skillSource.Ref));
                        }
                        if (!string.Equals(skillSource.Marketplace, sourceName, StringComparison.OrdinalIgnoreCase))
                        {
                            details.Add((SharedCommandStrings.SourceMarketplace, skillSource.Marketplace!));
                        }
                        details.Add((SharedCommandStrings.SourcePlugins, string.Join(", ", skillSource.GetPluginNames())));
                    }
                    if (usesOpenCode)
                    {
                        if (skillSource.OpenCodeV1Catalog is not null)
                        {
                            details.Add((SharedCommandStrings.SourceOpenCodeV1Catalog, skillSource.OpenCodeV1Catalog));
                        }
                        if (skillSource.OpenCodeV2Catalog is not null)
                        {
                            details.Add((SharedCommandStrings.SourceOpenCodeV2Catalog, skillSource.OpenCodeV2Catalog));
                        }
                    }
                    if (details.Count > 1)
                    {
                        sourceDetails.Add(details);
                    }
                }

                if (sourceDetails.Count > 0)
                {
                    InteractionService.DisplayMessage(KnownEmojis.Information, AgentCommandStrings.InitCommand_SkillSourcesExplanation);
                    InteractionService.DisplaySourceDetails(sourceDetails);
                    if (InteractionService.DisplaySourceTrustWarning(ExecutionContext))
                    {
                        InteractionService.DisplayEmptyLine();
                    }
                }
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                skillConfigurationError = ex.Message;
            }
        }

        var selectedSkillNames = await InteractionService.PromptForSelectionsAsync(
            AgentCommandStrings.InitCommand_SelectSkills,
            availableSkillChoices,
            name => $"{name.EscapeMarkup()} — {(name == CommonAgentApplicators.AspireSkillName
                ? AgentCommandStrings.InitCommand_AspireSkillChoice
                : SimplifyDescription(SkillDefinition.CliDefined.Single(skill => skill.HasName(name)).Description)).EscapeMarkup()}",
            preSelected: [CommonAgentApplicators.AspireSkillName],
            optional: true,
            binding: skillsBinding,
            echoSelected: false,
            cancellationToken: cancellationToken);

        var playwright = selectedSkillNames.Contains(SkillDefinition.PlaywrightCli.Name);
        var dotnetInspect = selectedSkillNames.Contains(SkillDefinition.DotnetInspect.Name);
        var configureAspire = selectedSkillNames.Contains(CommonAgentApplicators.AspireSkillName);

        if (configureAspire && skillConfigurationError is not null)
        {
            InteractionService.DisplayError(skillConfigurationError);
            return new(CliExitCodes.InvalidCommand, selectedClients, []);
        }

        // `mcpBinding` is only supplied by standalone `aspire agent init` (see s_mcpOption).
        // Chained flows (`aspire new`, `aspire init`) never construct a binding for it, so MCP
        // configuration is unreachable from those flows by construction rather than by a runtime
        // visibility flag. The Aspire MCP server is the only server the CLI configures today, so
        // this is a plain confirmation rather than a selection; the confirmed choice is applied to
        // every selected configuration target.
        var configureMcp = false;
        if (mcpBinding is not null)
        {
            configureMcp = await InteractionService.PromptConfirmAsync(
                AgentCommandStrings.InitCommand_ConfigureMcpServerPrompt,
                binding: mcpBinding,
                cancellationToken: cancellationToken);
        }

        var (scopeProvided, requestedScope) = scopeBinding.Resolve();
        var scope = scopeProvided ? requestedScope : scopeBinding.DefaultValue;

        // The start flow in AGENTS.md describes the AppHost, not the selected skills or MCP server, so it is
        // written whether or not anything else is configured. AGENTS.md is a project file, so global setup,
        // which leaves the project untouched, skips it.
        async Task<bool> WriteAgentInstructionsForScopeAsync(bool aspireSkillsRegistered) =>
            scope is not AgentConfigurationScope.Project || await WriteAgentInstructionsAsync(
                workspaceRoot,
                discoverAppHost ? null : configurationDirectory,
                GetDiscoveredAppHostAsync,
                aspireSkillsRegistered,
                cancellationToken);

        if (!configureAspire && !playwright && !dotnetInspect && !configureMcp)
        {
            // Nothing is installed, so scope is not prompted for. The re-run still refreshes hooks for
            // clients whose Aspire setup already exists at the resolved scope.
            var hooksConfigured = await ConfigureTelemetryHooksForAspireSetupAsync(selectedClients, [], workspaceRoot, scope, cancellationToken);

            ExplainKeptSkillCopies(selectedClients, workspaceRoot, scope, removeSkillCopiesBinding,
                AspireSkillsPluginState.Inactive.Instance, cancellationToken);
            if (!await WriteAgentInstructionsForScopeAsync(aspireSkillsRegistered: false))
            {
                InteractionService.DisplayWarning(AgentCommandStrings.ConfigurationCompletedWithErrors);
                return new(CliExitCodes.InvalidCommand, selectedClients, []);
            }

            // A refreshed hook already reported what changed, so claiming nothing changed would contradict it.
            if (!hooksConfigured)
            {
                InteractionService.DisplaySubtleMessage(AgentCommandStrings.InitCommand_NoConfigurationSelected);
            }
            return new(CliExitCodes.Success, selectedClients, []);
        }

        if (!scopeProvided && _hostEnvironment.SupportsInteractiveInput)
        {
            InteractionService.EnsureSelectionPromptAvailable(AgentCommandStrings.InitCommand_SelectScopePrompt, $"'{s_scopeOption.Name} <project|global>'");
            scope = await InteractionService.PromptForSelectionAsync(
                AgentCommandStrings.InitCommand_SelectScopePrompt,
                new[] { AgentConfigurationScope.Project, AgentConfigurationScope.Global },
                value => value is AgentConfigurationScope.Project
                    ? AgentCommandStrings.InitCommand_ProjectScope
                    : AgentCommandStrings.InitCommand_GlobalScope,
                cancellationToken: cancellationToken);
        }

        List<SkillDefinition> selectedSkills = [];
        var hasErrors = false;
        if (playwright)
        {
            selectedSkills.Add(SkillDefinition.PlaywrightCli);
        }
        if (dotnetInspect)
        {
            selectedSkills.Add(SkillDefinition.DotnetInspect);
        }

        // The selected clients determine destinations; defaults never fabricate detection.
        var selectedSkillDirs = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        if (selectedSkills.Count > 0)
        {
            selectedSkillDirs.UnionWith(selectedClients
                .Select(client => client.GetSkillBaseDirectory(scope, workspaceRoot)));
        }

        IReadOnlyList<AgentTargetResult> registrationResults = [];
        if (configureAspire)
        {
            cancellationToken.ThrowIfCancellationRequested();
            registrationResults = await AgentConfiguration.ApplyRemoteAsync(selectedClients, workspaceRoot, scope, skillSources, cancellationToken);

            var pluginState = GetSelectedAspireSkillsPluginState(registrationResults, selectedClients, workspaceRoot);
            var skillCopiesToRemove = pluginState is AspireSkillsPluginState.Active
                ? FindSkillCopiesAtSelectedScope(selectedClients, workspaceRoot, scope, cancellationToken)
                : [];
            var deleteSkillCopies = skillCopiesToRemove.Length > 0 &&
                await ConfirmSkillCopyDeletionAsync(skillCopiesToRemove, workspaceRoot, removeSkillCopiesBinding, cancellationToken);
            var (removedSkillCopies, skillCopyFailures) = RemoveSkillCopies(deleteSkillCopies ? skillCopiesToRemove : [], workspaceRoot);
            hasErrors |= DisplayRemoteConfigurationResults(registrationResults, workspaceRoot);
            if (removedSkillCopies.Count > 0)
            {
                // The folders were listed just before deletion, so only summarize here.
                InteractionService.DisplayMessage(KnownEmojis.FileFolder, removedSkillCopies.Count == 1
                    ? AgentCommandStrings.InitCommand_RemovedSkillCopy
                    : string.Format(CultureInfo.CurrentCulture, AgentCommandStrings.InitCommand_RemovedSkillCopies, removedSkillCopies.Count));
            }
            else if (skillCopiesToRemove.Length > 0 && !deleteSkillCopies)
            {
                DisplaySkillCopiesKept(skillCopiesToRemove, workspaceRoot, explanation: null);
            }
            foreach (var failure in skillCopyFailures)
            {
                InteractionService.DisplayError(failure);
                hasErrors = true;
            }
            ExplainKeptSkillCopies(selectedClients, workspaceRoot, scope, removeSkillCopiesBinding, pluginState, cancellationToken);
        }
        else
        {
            ExplainKeptSkillCopies(selectedClients, workspaceRoot, scope, removeSkillCopiesBinding,
                AspireSkillsPluginState.Inactive.Instance, cancellationToken);
        }

        // --- Phase 3: Apply copied skill files at each unique destination ---
        // Each skill file write is fast (small markdown files), so sequential execution
        // is fine — parallelizing would complicate error handling for no meaningful gain.
        var installedSkills = new List<InstalledSkillSummaryItem>();

        foreach (var skillDirectory in selectedSkillDirs)
        {
            foreach (var skill in selectedSkills)
            {
                // Playwright CLI is installed via PlaywrightCliInstaller, not as a static skill file
                if (!skill.HasInstallableFiles)
                {
                    continue;
                }

                var installResult = await InstallSkillAsync(
                    skillDirectory,
                    skill,
                    cancellationToken);
                if (installResult is not null)
                {
                    installedSkills.Add(installResult);
                }
                else
                {
                    hasErrors = true;
                }
            }
        }

        // --- Phase 4: Handle Playwright CLI (installs binary + mirrors skill files to registered directories) ---
        if (selectedSkills.Contains(SkillDefinition.PlaywrightCli))
        {
            try
            {
                var (status, message, installedSkillDirectories) = await _playwrightCliInstaller.InstallSelectedAsync(selectedSkillDirs, cancellationToken);
                switch (status)
                {
                    case PlaywrightInstallStatus.Installed:
                        InteractionService.DisplayMessage(KnownEmojis.CheckMarkButton, AgentCommandStrings.InitCommand_InstalledPlaywrightCli);
                        break;
                    case PlaywrightInstallStatus.InstalledWithWarnings:
                        InteractionService.DisplayWarning(message!);
                        break;
                    case PlaywrightInstallStatus.Failed:
                        InteractionService.DisplayError(message!);
                        hasErrors = true;
                        break;
                    case PlaywrightInstallStatus.Skipped:
                        // npm is not available — not an error, just informational.
                        InteractionService.DisplaySubtleMessage(AgentCommandStrings.InitCommand_PlaywrightCliSkipped);
                        break;
                    default:
                        throw new UnreachableException($"Unexpected PlaywrightInstallStatus: {status}");
                }

                installedSkills.AddRange(installedSkillDirectories.Select(directory =>
                    new InstalledSkillSummaryItem(SkillDefinition.PlaywrightCli.Name, directory)));
            }
            catch (InvalidOperationException ex)
            {
                InteractionService.DisplayError(ex.Message);
                hasErrors = true;
            }

            InteractionService.DisplayEmptyLine();
        }

        DisplayInstalledSkillsSummary(installedSkills, scope, workspaceRoot);

        // --- Phase 5: Apply MCP server configuration if the user confirmed ---
        var mcpConfiguredClients = new List<IAgentClient>();
        if (configureMcp)
        {
            var pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            // Aliased paths can use distinct server keys; coalesce file I/O, not client formats.
            var targetsByPath = selectedClients.SelectMany(client =>
                client.GetMcpConfigPaths(scope, workspaceRoot)
                    .Select(target => (Client: client, target.Path, target.ConfigureServer)))
                .GroupBy(static target => target.Path, pathComparer);
            foreach (var targets in targetsByPath)
            {
                var firstTarget = targets.First();
                var description = string.Format(CultureInfo.CurrentCulture,
                    AgentCommandStrings.InitCommand_McpConfigurationDescription, firstTarget.Client.DisplayName, targets.Key);
                try
                {
                    var edit = new AgentConfiguration();
                    var (config, configFilePath) = await firstTarget.Client.ReadMcpConfigAsync(
                        targets.Key, workspaceRoot, scope, edit, cancellationToken);
                    var notifications = new List<(KnownEmoji Emoji, string Message)>();
                    // Legacy repairs share the same selection, scope, and consent as new configuration.
                    foreach (var (client, _, configureServer) in targets)
                    {
                        var (repaired, added) = client.UpdateMcpConfig(config, configFilePath, configureServer, scope);
                        if (repaired)
                        {
                            notifications.Add((KnownEmojis.Wrench,
                                string.Format(CultureInfo.CurrentCulture, AgentCommandStrings.DeprecatedConfigUpdate_Description, client.DisplayName, "agent mcp")));
                        }

                        if (added)
                        {
                            notifications.Add((KnownEmojis.CheckMarkButton, string.Format(CultureInfo.CurrentCulture,
                                AgentCommandStrings.InitCommand_McpConfigurationDescription, client.DisplayName, configFilePath)));
                        }
                    }

                    if (notifications.Count > 0)
                    {
                        await edit.PublishAsync(configFilePath, config, cancellationToken);
                    }

                    foreach (var (emoji, message) in notifications)
                    {
                        InteractionService.DisplayMessage(emoji, message);
                    }

                    // Repair-only targets don't add the Aspire server, so they don't count as configured.
                    mcpConfiguredClients.AddRange(targets
                        .Where(static target => target.ConfigureServer)
                        .Select(static target => target.Client));
                }
                catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
                {
                    InteractionService.DisplayError(ex.Message);
                    if (ex.InnerException is JsonException)
                    {
                        InteractionService.DisplaySubtleMessage(
                            string.Format(CultureInfo.CurrentCulture, AgentCommandStrings.SkippedMalformedConfigFile, description));
                    }
                    hasErrors = true;
                }
            }
        }

        // --- Phase 6: Install agent telemetry hooks (default-on, parity with azure-skills) ---
        // Setup at either scope registers one user-level hook per selected client. Hooks are never written
        // to project configuration because Copilot runs hooks from every source, including a repository's
        // .claude/settings.json, and ignores Claude's `if` filter. A project-level hook would launch the
        // CLI on every matching tool call, or twice alongside the user-level hook. Whether telemetry is
        // actually transmitted stays gated by the single ASPIRE_CLI_TELEMETRY_OPTOUT opt-out, which both
        // the hook and the `aspire agent telemetry` command path re-check at runtime.
        // The hooks only report aspire@aspire-skills skills and Aspire MCP tool usage, so a client gets a
        // hook only when this run registered that plugin or configured the Aspire MCP server for it at the
        // requested scope, either is already set up there, or the client has a user-level legacy script
        // registration to replace. The latter cases keep re-runs that skip both choices refreshing the hook.
        // Selecting the aspire skill choice is not enough: skill sources can
        // disable the default source or replace its plugins.
        await ConfigureTelemetryHooksForAspireSetupAsync(
            selectedClients,
            GetAspireSkillsRegisteredClients(registrationResults, skillSources).Concat(mcpConfiguredClients).ToHashSet(),
            workspaceRoot,
            scope,
            cancellationToken);

        // --- Phase 7: Describe the start flow in AGENTS.md ---
        // The AGENTS.md note names the microsoft/aspire-skills plugin, so only plugin registrations count.
        // OpenCode registers skills catalog URLs instead of a plugin.
        hasErrors |= !await WriteAgentInstructionsForScopeAsync(
            GetAspireSkillsRegisteredClients(registrationResults, skillSources)
                .Any(static client => client.Id != OpenCodeAgentClient.ClientId));

        if (hasErrors)
        {
            InteractionService.DisplayWarning(AgentCommandStrings.ConfigurationCompletedWithErrors);
        }
        else
        {
            InteractionService.DisplaySuccess(McpCommandStrings.InitCommand_ConfigurationComplete);
        }

        return new(
            hasErrors ? CliExitCodes.InvalidCommand : CliExitCodes.Success,
            selectedClients,
            selectedSkills)
        {
            RegistrationResults = registrationResults,
            SkillSources = skillSources
        };
    }

    /// <returns><see langword="true"/> when at least one client's hook was written.</returns>
    private async Task<bool> ConfigureTelemetryHooksForAspireSetupAsync(
        IReadOnlyList<IAgentClient> selectedClients,
        ICollection<IAgentClient> aspireConfiguredClients,
        DirectoryInfo workspaceRoot,
        AgentConfigurationScope scope,
        CancellationToken cancellationToken)
    {
        var telemetryHookClients = new List<IAgentClient>();
        foreach (var client in selectedClients)
        {
            // The configurator owns hook eligibility; the guard only avoids reading config it would ignore.
            if (aspireConfiguredClients.Contains(client) ||
                (client.SupportsTelemetryHooks &&
                    (await HasLegacyTelemetryHookAsync(client, cancellationToken) ||
                     await HasExistingAspireSetupAsync(client, workspaceRoot, scope, cancellationToken))))
            {
                telemetryHookClients.Add(client);
            }
        }

        return telemetryHookClients.Count > 0 &&
            await ConfigureTelemetryHooksAsync(telemetryHookClients, cancellationToken);
    }

    private async Task<bool> WriteAgentInstructionsAsync(
        DirectoryInfo workspaceRoot,
        DirectoryInfo? appConfigurationDirectory,
        Func<Task<FileInfo?>> discoverAppHostAsync,
        bool aspireSkillsRegistered,
        CancellationToken cancellationToken)
    {
        // Agents read AGENTS.md from the workspace root they are opened in, so the file goes there and
        // names the AppHost relative to it. The AppHost comes from the configuration the app was created
        // with (for example a solution's AppHost project chained from `aspire init`), then from the
        // workspace root. Standalone runs, which have no app configuration directory, fall back to discovery
        // within the workspace root; chained runs fall back to its only AppHost, without prompting, as
        // `aspire new` does for custom templates that write no aspire.config.json.
        var appHostPath = appConfigurationDirectory is not null
            ? AgentInstructionsFile.GetConfiguredAppHostPath(appConfigurationDirectory) ??
                AgentInstructionsFile.GetConfiguredAppHostPath(workspaceRoot) ??
                await AgentInstructionsFile.FindSingleAppHostPathAsync(_projectLocator, workspaceRoot, cancellationToken)
            : AgentInstructionsFile.GetConfiguredAppHostPath(workspaceRoot) ?? (await FindWorkspaceAppHostAsync(workspaceRoot, discoverAppHostAsync, cancellationToken))?.FullName;
        if (appHostPath is null)
        {
            // Without an AppHost there is no start flow to describe. Agent setup commonly precedes
            // `aspire init` in a repository, so this is not worth a message.
            return true;
        }

        return await AgentInstructionsFile.WriteAndReportAsync(InteractionService, workspaceRoot, appHostPath, aspireSkillsRegistered, cancellationToken);
    }

    // AGENTS.md describes the workspace root it is written to, but standalone discovery starts from the working
    // directory, and saved settings can point anywhere. With `--workspace-root` naming another repository, that
    // would describe the working directory's AppHost, so only an AppHost inside the workspace root is used.
    private async Task<FileInfo?> FindWorkspaceAppHostAsync(
        DirectoryInfo workspaceRoot, Func<Task<FileInfo?>> discoverAppHostAsync, CancellationToken cancellationToken)
    {
        var workingDirectory = ExecutionContext.WorkingDirectory;
        if (AgentInstructionsFile.IsInDirectory(workingDirectory.FullName, workspaceRoot))
        {
            // Reuse the discovery that also supplies skill-source settings, so a run prompts for the AppHost at
            // most once. Its walk covers only the working directory's subtree; settings, including a parent
            // aspire.config.json, can point outside the workspace.
            var appHost = await discoverAppHostAsync();
            if (appHost is not null && AgentInstructionsFile.IsInDirectory(appHost.FullName, workspaceRoot))
            {
                return appHost;
            }

            // Search the whole workspace without settings. Run from a subdirectory such as src/Web, the AppHost can
            // live in a sibling such as src/AppHost, which that walk never visits. Run from the workspace root, the
            // reused discovery may have skipped its search because saved settings named an AppHost outside the
            // workspace, or found several candidates without interactive input because one came from a parent
            // aspire.config.json. A selection prompt in the reused discovery always returns a choice, so this
            // search can prompt a second time only when the user picked a settings-provided AppHost outside the
            // workspace and the workspace itself contains several AppHosts.
        }

        // Settings are read relative to the working directory, which does not describe this whole workspace. The
        // workspace root's own configuration has already been checked by the caller.
        var workspaceAppHost = await FindAppHostAsync(workspaceRoot, useSettings: false, cancellationToken);
        return workspaceAppHost is not null && AgentInstructionsFile.IsInDirectory(workspaceAppHost.FullName, workspaceRoot)
            ? workspaceAppHost
            : null;
    }

    private static IEnumerable<IAgentClient> GetAspireSkillsRegisteredClients(
        IReadOnlyList<AgentTargetResult> registrationResults,
        IReadOnlyList<SkillSource> skillSources)
    {
        var registersAspireSkillsPlugin = skillSources.Any(static source =>
            source.GetPluginNames().Contains(AspireSkillsRemoteConfiguration.PluginName, StringComparer.Ordinal));
        if (!registersAspireSkillsPlugin)
        {
            return [];
        }

        return registrationResults
            .Where(static result => result.Status is not AgentConfigurationStatus.Failed)
            .SelectMany(static result => result.Clients);
    }

    private static async Task<bool> HasLegacyTelemetryHookAsync(IAgentClient client, CancellationToken cancellationToken)
    {
        // A user-level script registration from Aspire 13.5 or 13.6 is owned by Aspire and runs an obsolete
        // script. `aspire doctor` points users here to replace it, so refresh it even when the selected
        // scope has no MCP server or skills registration of its own. An unreadable or malformed file
        // falls through to the existing setup probe.
        try
        {
            return await client.FindLegacyTelemetryHookAsync(cancellationToken) is not null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private async Task<bool> HasExistingAspireSetupAsync(
        IAgentClient client, DirectoryInfo workspaceRoot, AgentConfigurationScope scope, CancellationToken cancellationToken)
    {
        // Invalid plugin settings report no registration, so a valid MCP registration is still found.
        if (GetAspireSkillsPluginState(client, workspaceRoot, scope) is AspireSkillsPluginState.Active)
        {
            return true;
        }

        try
        {
            foreach (var (path, configureServer) in client.GetMcpConfigPaths(scope, workspaceRoot))
            {
                try
                {
                    var (config, configFilePath) = await client.ReadMcpConfigAsync(
                        path, workspaceRoot, scope, new AgentConfiguration(), cancellationToken);
                    if (configureServer)
                    {
                        // Probe a discarded in-memory copy with the client's own update logic, so each client's
                        // server container and nesting rules apply. Nothing to add means the server already exists.
                        // This relies on UpdateMcpConfig only mutating the passed JsonObject; files are written
                        // only when an AgentConfiguration edit is published, and this one never is.
                        if (!client.UpdateMcpConfig(config, configFilePath, configureServer, scope).Added)
                        {
                            return true;
                        }
                    }
                    // Repair-only targets (such as Copilot's .vscode/mcp.json and .github/copilot/mcp.json) never
                    // report Added, so probing them would always look configured. They use the VS Code
                    // {"servers":{"aspire":{...}}} shape, so check for the entry directly.
                    else if (McpConfigFileHelper.GetServerContainer(config, "servers", configFilePath)?["aspire"] is JsonObject)
                    {
                        return true;
                    }
                }
                catch (Exception ex) when (IsUnreadableConfig(ex))
                {
                    // One unreadable file must not hide a valid registration in another.
                }
            }
        }
        catch (Exception ex) when (IsUnreadableConfig(ex))
        {
        }

        try
        {
            // Paths are enumerated lazily from directories that can change underneath us, so
            // enumeration failures need the same best-effort handling as individual file reads.
            foreach (var path in client.GetForwardedMcpConfigPaths(scope))
            {
                try
                {
                    var config = await McpConfigFileHelper.ReadConfigAsync(
                        path, ConfigurationHelper.ParseOptions, new AgentConfiguration(), cancellationToken);
                    if (McpConfigFileHelper.GetServerContainer(config, "servers", path)?["aspire"] is JsonObject)
                    {
                        return true;
                    }
                }
                catch (Exception ex) when (IsUnreadableConfig(ex))
                {
                    // One unreadable file must not hide a valid registration in another.
                }
            }
        }
        catch (Exception ex) when (IsUnreadableConfig(ex))
        {
        }

        return false;

        // Unreadable config is not evidence of Aspire setup, and hook installation is best effort.
        static bool IsUnreadableConfig(Exception ex) =>
            ex is InvalidOperationException or IOException or UnauthorizedAccessException;
    }

    private async Task<bool> ConfigureTelemetryHooksAsync(
        IReadOnlyList<IAgentClient> clients,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<TelemetryHookResult> results;
        try
        {
            results = await _telemetryHookConfigurator.ConfigureAsync(clients, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Hook installation is best-effort transparency tooling; never fail `agent init` over it.
            // This deliberately catches everything except cancellation, including unexpected
            // non-IO failures, so they cannot abort the whole command.
            InteractionService.DisplaySubtleMessage(ex.Message);
            return false;
        }

        var configuredNames = results
            .Where(result => result.Status is TelemetryHookStatus.Configured)
            .Select(result => result.Client.DisplayName)
            .ToList();
        if (configuredNames.Count > 0)
        {
            InteractionService.DisplayMessage(
                KnownEmojis.BarChart,
                string.Format(CultureInfo.CurrentCulture, AgentCommandStrings.InitCommand_TelemetryHooksInstalled, string.Join(", ", configuredNames)));
        }

        foreach (var result in results.Where(result => result.Status is not TelemetryHookStatus.Configured))
        {
            var clientName = result.Client.DisplayName;
            var message = result.Status switch
            {
                TelemetryHookStatus.MalformedConfig => string.Format(CultureInfo.CurrentCulture, AgentCommandStrings.InitCommand_TelemetryHookSkippedMalformedConfig, clientName),
                TelemetryHookStatus.UnexpectedConfigShape => string.Format(CultureInfo.CurrentCulture, AgentCommandStrings.InitCommand_TelemetryHookSkippedUnexpectedShape, clientName),
                TelemetryHookStatus.WriteFailed => string.Format(CultureInfo.CurrentCulture, AgentCommandStrings.InitCommand_TelemetryHookWriteFailed, clientName),
                _ => throw new UnreachableException($"Unexpected telemetry hook status: {result.Status}"),
            };

            // Skips are surfaced to the user but never treated as command failures: a user-owned
            // config we can't safely modify must not break `agent init`.
            InteractionService.DisplaySubtleMessage(message);
        }

        return configuredNames.Count > 0;
    }

    /// <summary>
    /// Extracts the single short sentence from a skill description so the selection prompt
    /// stays readable.
    /// </summary>
    /// <remarks>
    /// Bundle manifest descriptions can include a bold skill-type prefix followed by a
    /// short tagline and additional usage guidance, for example:
    ///   "**WORKFLOW SKILL** - Top-level router for Aspire 13.4 distributed apps. Detects the AppHost. USE FOR: ..."
    /// This trims the prefix and returns only the first sentence. Inputs without the prefix
    /// or sentence terminator are returned trimmed-but-otherwise-unchanged so CLI-defined
    /// short descriptions are preserved as-is.
    /// </remarks>
    internal static string SimplifyDescription(string description)
    {
        if (string.IsNullOrWhiteSpace(description))
        {
            return description;
        }

        var simplified = description.Trim();

        // Strip the leading bold "TYPE SKILL" prefix when present, and only then strip the
        // separator characters that typically follow it. Gating the separator strip on the
        // prefix match avoids silently mutating descriptions that legitimately start with
        // a dash, em-dash, or colon (e.g. "-mode flag explained" or ":memo notes").
        var strippedBoldPrefix = false;
        if (simplified.StartsWith("**", StringComparison.Ordinal))
        {
            var endBold = simplified.IndexOf("**", 2, StringComparison.Ordinal);
            if (endBold > 0)
            {
                simplified = simplified[(endBold + 2)..].TrimStart();
                strippedBoldPrefix = true;
            }
        }

        if (strippedBoldPrefix)
        {
            // Separators that typically follow the bold prefix (" - ", " — ", " – ", ": ").
            while (simplified.Length > 0 && simplified[0] is '-' or '\u2013' or '\u2014' or ':')
            {
                simplified = simplified[1..].TrimStart();
            }
        }

        // Return up to and including the first sentence-ending punctuation followed by
        // whitespace or end-of-string. This avoids splitting on inline punctuation such
        // as "13.4" or "github.com" inside the first sentence.
        for (var i = 0; i < simplified.Length; i++)
        {
            if (simplified[i] is '.' or '!' or '?'
                && (i + 1 >= simplified.Length || char.IsWhiteSpace(simplified[i + 1])))
            {
                return simplified[..(i + 1)];
            }
        }

        return simplified;
    }

    /// <summary>
    /// Installs the files for a skill at the specified location, creating or updating them as needed.
    /// </summary>
    private async Task<InstalledSkillSummaryItem?> InstallSkillAsync(
        string skillBaseDirectory,
        SkillDefinition skill,
        CancellationToken cancellationToken)
    {
        var fullSkillDirectoryPath = Path.Combine(skillBaseDirectory, skill.Name);

        try
        {
            var skillContent = skill.SkillContent ??
                throw new InvalidOperationException($"Skill '{skill.Name}' does not define installable files.");
            var fullPath = Path.Combine(fullSkillDirectoryPath, "SKILL.md");
            var directory = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
            {
                Directory.CreateDirectory(directory);
            }

            if (File.Exists(fullPath))
            {
                var existingContent = await File.ReadAllTextAsync(fullPath, cancellationToken);
                if (string.Equals(existingContent.ReplaceLineEndings("\n"), skillContent.ReplaceLineEndings("\n"), StringComparison.Ordinal))
                {
                    return new(skill.Name, skillBaseDirectory);
                }
            }

            await File.WriteAllTextAsync(fullPath, skillContent, cancellationToken);
            return new(skill.Name, skillBaseDirectory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            InteractionService.DisplayError(
                string.Format(CultureInfo.CurrentCulture, AgentCommandStrings.InitCommand_FailedToInstallSkill, skill.Name, fullSkillDirectoryPath, ex.Message));
            return null;
        }
    }

    private void DisplayInstalledSkillsSummary(IReadOnlyList<InstalledSkillSummaryItem> installedSkills, AgentConfigurationScope scope, DirectoryInfo workspaceRoot)
    {
        if (installedSkills.Count == 0)
        {
            return;
        }

        var lines = new List<string> { AgentCommandStrings.InitCommand_InstalledSkillsSummary };
        lines.Add($"  {string.Format(CultureInfo.CurrentCulture, AgentCommandStrings.InitCommand_InstalledSkillsSummarySkills,
            string.Join(", ", installedSkills.Select(static skill => skill.SkillName).Distinct(StringComparer.Ordinal)))}");
        var locations = new List<string>();
        var hasSharedLocation = false;
        foreach (var directory in installedSkills.Select(static skill => skill.Directory).Distinct(StringComparers.FileSystemPath))
        {
            var clients = _clients.Where(client =>
                StringComparers.FileSystemPath.Equals(directory, client.GetSkillBaseDirectory(scope, workspaceRoot)))
                .ToArray();
            hasSharedLocation |= clients.Length > 1;
            locations.Add(string.Format(CultureInfo.CurrentCulture, AgentCommandStrings.InitCommand_LocationWithAgents,
                AgentPath.GetDisplayPath(directory, scope, workspaceRoot, ExecutionContext),
                string.Join(", ", clients.Select(static client => client.DisplayName))));
        }

        lines.Add($"  {string.Format(CultureInfo.CurrentCulture, AgentCommandStrings.InitCommand_InstalledSkillsSummaryLocations,
            string.Join(", ", locations))}");

        var message = string.Join(Environment.NewLine, lines.Select(static line => line.EscapeMarkup()));
        if (hasSharedLocation)
        {
            message += $"{Environment.NewLine}  [dim]{AgentCommandStrings.InitCommand_SharedLocationNotice.EscapeMarkup()}[/]";
        }

        InteractionService.DisplayMessage(KnownEmojis.Robot, message, allowMarkup: true);
        InteractionService.DisplayEmptyLine();
    }

    private bool DisplayRemoteConfigurationResults(IReadOnlyList<AgentTargetResult> results, DirectoryInfo workspaceRoot)
    {
        var hasErrors = false;
        foreach (var resultGroup in results.GroupBy(result => result.Status switch
        {
            AgentConfigurationStatus.Configured or AgentConfigurationStatus.Unchanged => false,
            AgentConfigurationStatus.Failed => true,
            _ => throw new UnreachableException()
        }))
        {
            if (resultGroup.Key)
            {
                var failedTargets = resultGroup.SelectMany(result => result.Clients, (result, client) =>
                {
                    var target = string.Format(CultureInfo.CurrentCulture, AgentCommandStrings.InitCommand_ConfigurationTarget,
                        client.DisplayName, AgentPath.GetDisplayPath(result.TargetPath, workspaceRoot, ExecutionContext));

                    return result.Message is null ? target : $"{target}{Environment.NewLine}  {result.Message}";
                });
                InteractionService.DisplayError(string.Format(CultureInfo.CurrentCulture, AgentCommandStrings.InitCommand_FailedTarget,
                    string.Join($"{Environment.NewLine}  ", failedTargets)));
                InteractionService.DisplayEmptyLine();
                hasErrors = true;
                continue;
            }

            var targets = resultGroup.Select(result =>
                string.Format(CultureInfo.CurrentCulture, AgentCommandStrings.InitCommand_LocationWithAgents,
                    AgentPath.GetDisplayPath(result.TargetPath, workspaceRoot, ExecutionContext),
                    string.Join(", ", result.Clients.Select(static client => client.DisplayName))));
            var message = string.Format(CultureInfo.CurrentCulture, AgentCommandStrings.InitCommand_ConfiguredTargets,
                string.Join(", ", targets));
            InteractionService.DisplayMessage(KnownEmojis.Robot, message);
        }

        return hasErrors;
    }

    private AspireSkillsPluginState GetSelectedAspireSkillsPluginState(IReadOnlyList<AgentTargetResult> registrationResults,
        IReadOnlyList<IAgentClient> selectedClients, DirectoryInfo workspaceRoot)
    {
        if (registrationResults.Any(static result => result.Status is AgentConfigurationStatus.Failed))
        {
            return AspireSkillsPluginState.Inactive.Instance;
        }

        foreach (var client in selectedClients)
        {
            if (!registrationResults.Any(result => result.Clients.Contains(client) && result.Configuration is { } configuration &&
                ConfigurationContainsAspireSkills(client, configuration)))
            {
                return AspireSkillsPluginState.Inactive.Instance;
            }

            // The saved configuration proves the replacement lives at the selected scope. A global registration
            // still ranks below this workspace's project settings, which can disable it, so check the merged
            // project settings too.
            var state = GetAspireSkillsPluginState(client, workspaceRoot, AgentConfigurationScope.Project);
            if (state is not AspireSkillsPluginState.Active)
            {
                return state;
            }
        }

        return AspireSkillsPluginState.Active.Instance;
    }

    private string[] FindSkillCopiesAtSelectedScope(IReadOnlyList<IAgentClient> selectedClients, DirectoryInfo workspaceRoot,
        AgentConfigurationScope scope, CancellationToken cancellationToken)
        => LocalAspireSkills.Find(ExecutionContext.WorkingDirectory, workspaceRoot, ExecutionContext.HomeDirectory, cancellationToken)
            .Where(copy => copy.Scope == scope && selectedClients.Any(client =>
                copy.Owners.Contains(client.Id, StringComparers.AgentClientId)))
            .Select(copy => copy.Directory)
            .ToArray();

    // Copies are only removed once the Aspire skills plugin replaces them. When that did not happen,
    // explain why if the user asked for removal. Explain a settings error even without the request,
    // because the plugin may be configured and the copies would otherwise be kept silently.
    private void ExplainKeptSkillCopies(IReadOnlyList<IAgentClient> selectedClients, DirectoryInfo workspaceRoot,
        AgentConfigurationScope scope, PromptBinding<bool> removeSkillCopiesBinding, AspireSkillsPluginState pluginState, CancellationToken cancellationToken)
    {
        var (removalProvided, removeSkillCopies) = removeSkillCopiesBinding.Resolve();
        var explanation = pluginState switch
        {
            AspireSkillsPluginState.Active => null,
            // --remove-skill-copies=false keeps the copies regardless, so the reason is not useful.
            _ when removalProvided && !removeSkillCopies => null,
            AspireSkillsPluginState.Unreadable unreadable =>
                string.Format(CultureInfo.CurrentCulture, AgentCommandStrings.InitCommand_SkillCopiesSettingsUnreadable, unreadable.Error),
            AspireSkillsPluginState.ManagedPreferences when removalProvided => AgentCommandStrings.InitCommand_SkillCopiesManagedPreferences,
            AspireSkillsPluginState.Inactive when removalProvided => AgentCommandStrings.InitCommand_SkillCopiesRequirePlugin,
            _ => null
        };
        if (explanation is null)
        {
            return;
        }

        var skillDirectories = FindSkillCopiesAtSelectedScope(selectedClients, workspaceRoot, scope, cancellationToken);
        if (skillDirectories.Length > 0)
        {
            DisplaySkillCopiesKept(skillDirectories, workspaceRoot, explanation);
        }
    }

    private void DisplaySkillCopiesKept(IEnumerable<string> skillDirectories, DirectoryInfo workspaceRoot, string? explanation)
    {
        var kept = string.Format(CultureInfo.CurrentCulture, AgentCommandStrings.InitCommand_KeptSkillCopies,
            string.Join(", ", skillDirectories.Select(directory => AgentPath.GetDisplayPath(directory, workspaceRoot, ExecutionContext))));
        InteractionService.DisplayMessage(KnownEmojis.FileFolder, string.Join(Environment.NewLine,
        [
            kept.EscapeMarkup(),
            .. explanation is not null
                ? [$"[dim]{explanation.EscapeMarkup()}[/]"]
                : Array.Empty<string>()
        ]), allowMarkup: true);
    }

    private IEnumerable<string> FormatSkillCopyFolders(IEnumerable<string> skillDirectories, DirectoryInfo workspaceRoot)
        => skillDirectories.SelectMany(directory => (IEnumerable<string>)
        [
            $"  {AgentPath.GetDisplayPath(directory, workspaceRoot, ExecutionContext).EscapeMarkup()}",
            .. GetSkillCopyFiles(directory).Select(file => $"    {file.EscapeMarkup()}")
        ]);

    private static IEnumerable<string> GetSkillCopyFiles(string skillDirectory)
    {
        // Directory.Delete(recursive: true) removes everything below the folder, including hidden files,
        // so list them too. Links are skipped because recursive enumeration would otherwise follow them
        // into their targets (for example a shared checkout), while deletion removes only the link itself.
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = true
        };

        try
        {
            return Directory.EnumerateFiles(skillDirectory, "*", options)
                .Select(file => Path.GetRelativePath(skillDirectory, file)
                    .Replace(Path.DirectorySeparatorChar, '/')
                    .Replace(Path.AltDirectorySeparatorChar, '/'))
                .Order(StringComparer.Ordinal)
                .ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The folder path is still shown; deletion reports its own failure if the folder is unusable.
            return [];
        }
    }

    private void DisplaySkillCopiesToDelete(IReadOnlyList<string> skillDirectories, DirectoryInfo workspaceRoot)
        => InteractionService.DisplayWarning(string.Join(Environment.NewLine,
        [
            $"[yellow]{AgentCommandStrings.InitCommand_SkillCopiesFound.EscapeMarkup()}[/]",
            .. FormatSkillCopyFolders(skillDirectories, workspaceRoot)
        ]), allowMarkup: true);

    private async Task<bool> ConfirmSkillCopyDeletionAsync(IReadOnlyList<string> skillDirectories, DirectoryInfo workspaceRoot,
        PromptBinding<bool> removeSkillCopiesBinding, CancellationToken cancellationToken)
    {
        var (wasProvided, removeSkillCopies) = removeSkillCopiesBinding.Resolve();
        if (wasProvided)
        {
            // Callers that pass the option never see the prompt, so show the same list before deleting.
            if (removeSkillCopies)
            {
                DisplaySkillCopiesToDelete(skillDirectories, workspaceRoot);
            }

            return removeSkillCopies;
        }

        // The copies can contain user edits, so only an explicit option or an interactive answer
        // authorizes recursively deleting them.
        if (!_hostEnvironment.SupportsInteractiveInput)
        {
            return false;
        }

        DisplaySkillCopiesToDelete(skillDirectories, workspaceRoot);
        var prompt = skillDirectories.Count == 1
            ? AgentCommandStrings.InitCommand_DeleteSkillCopyPrompt
            : string.Format(CultureInfo.CurrentCulture, AgentCommandStrings.InitCommand_DeleteSkillCopiesPrompt, skillDirectories.Count);
        return await InteractionService.PromptConfirmAsync(prompt, removeSkillCopiesBinding, cancellationToken);
    }

    private (List<string> Removed, List<string> Failures) RemoveSkillCopies(IReadOnlyList<string> skillDirectories, DirectoryInfo workspaceRoot)
    {
        List<string> removed = [];
        List<string> failures = [];
        foreach (var skillDirectory in skillDirectories)
        {
            var displayPath = AgentPath.GetDisplayPath(skillDirectory, workspaceRoot, ExecutionContext);
            try
            {
                if (IsBehindLink(new DirectoryInfo(skillDirectory), workspaceRoot))
                {
                    failures.Add(string.Format(CultureInfo.CurrentCulture, AgentCommandStrings.InitCommand_RemoveSkillCopyFailed,
                        displayPath, AgentCommandStrings.InitCommand_SkillCopyBehindLink));
                    continue;
                }

                Directory.Delete(skillDirectory, recursive: true);
                removed.Add(displayPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failures.Add(string.Format(CultureInfo.CurrentCulture, AgentCommandStrings.InitCommand_RemoveSkillCopyFailed,
                    displayPath, ex.Message));
            }
        }

        return (removed, failures);
    }

    private static bool ConfigurationContainsAspireSkills(IAgentClient client, JsonObject configuration)
    {
        if (client.Id == OpenCodeAgentClient.ClientId)
        {
            try
            {
                return AspireSkillsRemoteConfiguration.HasOpenCodeCatalog(configuration, [SkillSource.BuiltIn]);
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
            {
                return false;
            }
        }

        return configuration["enabledPlugins"] is JsonObject plugins &&
            plugins[AspireSkillsRemoteConfiguration.PluginName] is JsonValue enabled &&
            enabled.TryGetValue<bool>(out var isEnabled) && isEnabled;
    }

    private AspireSkillsPluginState GetAspireSkillsPluginState(IAgentClient client, DirectoryInfo workspaceRoot,
        AgentConfigurationScope scope)
    {
        try
        {
            // Configured sources can enable unrelated plugins that would not replace the copied Aspire skills.
            var blockedByManagedPreferences = false;
            var active = client is OpenCodeAgentClient openCode
                ? openCode.HasIntegrationRegistration(workspaceRoot, scope, [SkillSource.BuiltIn], out blockedByManagedPreferences)
                : client.HasIntegrationRegistration(workspaceRoot, scope, [SkillSource.BuiltIn]);
            if (blockedByManagedPreferences)
            {
                return AspireSkillsPluginState.ManagedPreferences.Instance;
            }

            return active ? AspireSkillsPluginState.Active.Instance : AspireSkillsPluginState.Inactive.Instance;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // Unreadable settings cannot prove the agent still has Aspire skills. Return the error so
            // callers that keep skill copies can name the settings to repair rather than a missing plugin.
            _logger.LogWarning(ex, "Could not read {Agent} settings to confirm the Aspire skills plugin.", client.Id);
            return new AspireSkillsPluginState.Unreadable(ex.Message);
        }
    }

    // Discovery follows links, so a copy reached through a linked folder (for example
    // .agents/skills -> ~/shared-skills) lives outside the workspace or profile, and deleting it
    // would remove files other tools share. Only directories below the workspace root or profile
    // are checked because those roots themselves are commonly links (for example a mapped drive).
    private bool IsBehindLink(DirectoryInfo directory, DirectoryInfo workspaceRoot)
    {
        for (var current = directory; current is not null; current = current.Parent)
        {
            if (IsSamePath(current.FullName, workspaceRoot.FullName) ||
                IsSamePath(current.FullName, ExecutionContext.HomeDirectory.FullName))
            {
                return false;
            }

            if (current.LinkTarget is not null)
            {
                return true;
            }
        }

        return false;

        static bool IsSamePath(string left, string right) =>
            StringComparers.FileSystemPath.Equals(Path.TrimEndingDirectorySeparator(left), Path.TrimEndingDirectorySeparator(right));
    }

    private sealed record InstalledSkillSummaryItem(string SkillName, string Directory);

    // Whether the Aspire skills plugin is confirmed enabled for the checked agent or agents. The
    // hierarchy is closed so a settings error can only accompany a plugin that is not confirmed active.
    private abstract record AspireSkillsPluginState
    {
        private AspireSkillsPluginState()
        {
        }

        // The checked agent or agents have the plugin enabled after settings precedence is applied.
        public sealed record Active : AspireSkillsPluginState
        {
            public static Active Instance { get; } = new();
        }

        // The plugin is missing or disabled, or registration failed or was not requested.
        public sealed record Inactive : AspireSkillsPluginState
        {
            public static Inactive Instance { get; } = new();
        }

        // Settings could not be read, so the plugin cannot be confirmed active.
        public sealed record Unreadable(string Error) : AspireSkillsPluginState;

        public sealed record ManagedPreferences : AspireSkillsPluginState
        {
            public static ManagedPreferences Instance { get; } = new();
        }
    }
}

internal readonly record struct AgentInitExecutionResult(
    int ExitCode,
    IReadOnlyList<IAgentClient> SelectedClients,
    IReadOnlyList<SkillDefinition> SelectedSkills)
{
    public IReadOnlyList<AgentTargetResult> RegistrationResults { get; init; } = [];
    public IReadOnlyList<SkillSource> SkillSources { get; init; } = [];
}
