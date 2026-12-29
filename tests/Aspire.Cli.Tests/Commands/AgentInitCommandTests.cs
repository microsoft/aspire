// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Text.Json.Nodes;
using Aspire.Cli.Agents;
using Aspire.Cli.Agents.AspireSkills;
using Aspire.Cli.Agents.Copilot;
using Aspire.Cli.Agents.Hooks;
using Aspire.Cli.Agents.OpenCode;
using Aspire.Cli.Commands;
using Aspire.Cli.Configuration;
using Aspire.Cli.DotNet;
using Aspire.Cli.Git;
using Aspire.Cli.Interaction;
using Aspire.Cli.Npm;
using Aspire.Cli.Projects;
using Aspire.Cli.Resources;
using Aspire.Cli.Tests.Agents;
using Aspire.Cli.Tests.TestServices;
using Aspire.Cli.Tests.Utils;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;

namespace Aspire.Cli.Tests.Commands;

public class AgentInitCommandTests(ITestOutputHelper outputHelper)
{
    [Theory]
    [InlineData("agent init")]
    [InlineData("mcp init")]
    [InlineData("new aspire-empty")]
    [InlineData("init")]
    public void AgentInitOptions_SelectSkillsWithoutLegacySourceOption(string command)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        using var provider = CliTestHelper.CreateServiceCollection(workspace, outputHelper).BuildServiceProvider();
        var root = provider.GetRequiredService<RootCommand>();
        Assert.Empty(root.Parse(command).Errors);

        foreach (var skills in new[] { "aspire", "playwright-cli", "PLAYWRIGHT-CLI", "dotnet-inspect", "ASPIRE,aspire,Playwright-CLI", "all", "none" })
        {
            Assert.Empty(root.Parse($"{command} --skills {skills}").Errors);
        }

        foreach (var options in new[]
        {
            "--aspire-source", "--aspire-source remote", "--aspire-source embedded",
            "--skills", "--skills unsupported", "--skills aspire,none", "--skills mcp", "--skills playwright", "--skills \"\"",
            "--aspire-skills remote", "--playwright", "--dotnet-inspect"
        })
        {
            Assert.NotEmpty(root.Parse($"{command} {options}").Errors);
        }

        Assert.Equal(["all", "aspire", "dotnet-inspect", "none", "playwright-cli"],
            root.Parse($"{command} --skills ").GetCompletions().Select(item => item.Label).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AgentInit_UsesConfiguredOrSelectedAppHostSettings(bool configured)
    {
        using var context = new AgentConfigurationTestContext(outputHelper);
        var first = context.Project.CreateSubdirectory("first");
        var selected = context.Project.CreateSubdirectory("selected");
        var firstProject = new FileInfo(Path.Combine(first.FullName, "First.csproj"));
        var selectedProject = new FileInfo(Path.Combine(selected.FullName, "Selected.csproj"));
        await AgentConfigurationTestContext.WriteAsync(Path.Combine(selected.FullName, AspireConfigFile.FileName), """
            {"skillSources":{"default":{"enabled":false},"team":{"repository":"example/selected","plugins":["deployment"]}}}
            """);
        var interaction = new TestInteractionService
        {
            PromptForSelectionCallback = (prompt, choices, _, _) =>
            {
                Assert.False(configured);
                Assert.Equal(InteractionServiceStrings.SelectAppHostToUse, prompt);
                Assert.Equal([firstProject, selectedProject], choices.Cast<FileInfo>());
                return selectedProject;
            }
        };
        var locator = new TestProjectLocator
        {
            GetAppHostFromSettingsAsyncCallback = _ => Task.FromResult<FileInfo?>(configured ? selectedProject : null),
            FindAppHostProjectFilesAsyncCallback = (directory, scope, _, skipValidation) =>
            {
                Assert.False(configured);
                Assert.True(skipValidation);
                Assert.Equal(context.Project.FullName, directory.FullName);
                Assert.Equal(AppHostDiscoveryScope.DefaultFiltered, scope);
                return Task.FromResult<List<FileInfo>>([firstProject, selectedProject]);
            }
        };
        using var provider = context.CreateServiceCollection(outputHelper, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateInteractiveHostEnvironment();
            options.InteractionServiceFactory = _ => interaction;
            options.ProjectLocatorFactory = _ => locator;
        }).BuildServiceProvider();
        var result = provider.GetRequiredService<RootCommand>().Parse(
            "agent init --agents copilot --scope project --skills aspire --non-interactive");

        Assert.Equal(CliExitCodes.Success, await result.InvokeAsync().DefaultTimeout());
        await Verify(await File.ReadAllTextAsync(
            context.Copilot.GetIntegrationConfigPath(AgentConfigurationScope.Project, context.Project)), "json")
            .UseParameters(configured);
    }

    [Fact]
    public async Task AgentInit_NonInteractive_WithMultipleAppHosts_Succeeds()
    {
        using var context = new AgentConfigurationTestContext(outputHelper);
        var discovered = false;

        // Use the default non-interactive host and console interaction service so an AppHost
        // selection prompt fails the command the same way it does for real users.
        using var provider = context.CreateServiceCollection(outputHelper, options =>
        {
            options.ProjectLocatorFactory = _ => new TestProjectLocator
            {
                GetAppHostFromSettingsAsyncCallback = _ => Task.FromResult<FileInfo?>(null),
                FindAppHostProjectFilesAsyncCallback = (directory, _, _, _) =>
                {
                    discovered = true;
                    return Task.FromResult<List<FileInfo>>([
                        new FileInfo(Path.Combine(directory.FullName, "First", "First.csproj")),
                        new FileInfo(Path.Combine(directory.FullName, "Second", "Second.csproj"))]);
                }
            };
        }).BuildServiceProvider();
        var result = provider.GetRequiredService<RootCommand>().Parse(
            "agent init --agents copilot --scope project --non-interactive");

        Assert.Equal(CliExitCodes.Success, await result.InvokeAsync().DefaultTimeout());
        Assert.True(discovered);
    }

    [Fact]
    public async Task AgentInit_GlobalScopeWithoutAspireSkills_DoesNotDiscoverAppHost()
    {
        using var context = new AgentConfigurationTestContext(outputHelper);
        var interaction = new TestInteractionService();
        using var provider = context.CreateServiceCollection(outputHelper, options =>
        {
            options.InteractionServiceFactory = _ => interaction;
            options.ProjectLocatorFactory = _ => new TestProjectLocator
            {
                GetAppHostFromSettingsAsyncCallback = _ => throw new InvalidOperationException("AppHost lookup is unnecessary without Aspire skills."),
                FindAppHostProjectFilesAsyncCallback = (_, _, _, _) => throw new InvalidOperationException("AppHost discovery is unnecessary without Aspire skills.")
            };
        }).BuildServiceProvider();
        var result = provider.GetRequiredService<RootCommand>().Parse(
            "agent init --agents copilot --scope global --skills none --mcp=false --non-interactive");

        Assert.Equal(CliExitCodes.Success, await result.InvokeAsync().DefaultTimeout());
        Assert.Empty(interaction.DisplayedRenderables);
        Assert.Empty(interaction.DisplayedMessages);
    }

    [Fact]
    public async Task AgentInit_WritesAgentInstructionsForProjectScopeWithoutSkillsOrMcp()
    {
        using var context = new AgentConfigurationTestContext(outputHelper);
        await AgentConfigurationTestContext.WriteAsync(Path.Combine(context.Project.FullName, AspireConfigFile.FileName), """
            {"appHost":{"path":"src/AppHost/apphost.cs"}}
            """);
        using var provider = context.CreateServiceCollection(outputHelper, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateNonInteractiveHostEnvironment();
        }).BuildServiceProvider();
        var result = provider.GetRequiredService<RootCommand>().Parse(
            "agent init --agents copilot --scope project --skills none --mcp=false --non-interactive");

        Assert.Equal(CliExitCodes.Success, await result.InvokeAsync().DefaultTimeout());
        var newLine = Environment.NewLine;
        Assert.Equal(
            $"# Agent instructions{newLine}{newLine}{AgentInstructionsFile.CreateSection("src/AppHost/apphost.cs", aspireSkillsPluginRegistered: false, newLine)}{newLine}",
            await File.ReadAllTextAsync(Path.Combine(context.Project.FullName, AgentInstructionsFile.FileName)));
    }

    [Theory]
    [InlineData("", true)]
    [InlineData(" --scope project", true)]
    [InlineData(" --scope global", false)]
    public async Task AgentInit_WritesAgentInstructionsWithoutAgentClientsForProjectScope(string scopeOption, bool expectFile)
    {
        using var context = new AgentConfigurationTestContext(outputHelper);
        await AgentConfigurationTestContext.WriteAsync(Path.Combine(context.Project.FullName, AspireConfigFile.FileName), """
            {"appHost":{"path":"src/AppHost/apphost.cs"}}
            """);
        using var provider = context.CreateServiceCollection(outputHelper, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateNonInteractiveHostEnvironment();
        }).BuildServiceProvider();
        var result = provider.GetRequiredService<RootCommand>().Parse(
            $"agent init --agents none{scopeOption} --non-interactive");

        Assert.Equal(CliExitCodes.Success, await result.InvokeAsync().DefaultTimeout());
        var agentInstructionsPath = Path.Combine(context.Project.FullName, AgentInstructionsFile.FileName);
        if (!expectFile)
        {
            Assert.False(File.Exists(agentInstructionsPath));
            return;
        }

        var newLine = Environment.NewLine;
        Assert.Equal(
            $"# Agent instructions{newLine}{newLine}{AgentInstructionsFile.CreateSection("src/AppHost/apphost.cs", aspireSkillsPluginRegistered: false, newLine)}{newLine}",
            await File.ReadAllTextAsync(agentInstructionsPath));
    }

    [Theory]
    [InlineData("project")]
    [InlineData("global")]
    public async Task AgentInit_WritesAgentInstructionsWithInstalledSkillsForProjectScope(string scope)
    {
        using var context = new AgentConfigurationTestContext(outputHelper);
        await AgentConfigurationTestContext.WriteAsync(Path.Combine(context.Project.FullName, AspireConfigFile.FileName), """
            {"appHost":{"path":"src/AppHost/apphost.cs"}}
            """);
        using var provider = context.CreateServiceCollection(outputHelper, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateNonInteractiveHostEnvironment();
        }).BuildServiceProvider();
        var result = provider.GetRequiredService<RootCommand>().Parse(
            $"agent init --agents copilot --scope {scope} --skills aspire --non-interactive");

        Assert.Equal(CliExitCodes.Success, await result.InvokeAsync().DefaultTimeout());
        var agentInstructionsPath = Path.Combine(context.Project.FullName, AgentInstructionsFile.FileName);
        if (scope == "global")
        {
            Assert.False(File.Exists(agentInstructionsPath));
            return;
        }

        var newLine = Environment.NewLine;
        Assert.Equal(
            $"# Agent instructions{newLine}{newLine}{AgentInstructionsFile.CreateSection("src/AppHost/apphost.cs", aspireSkillsPluginRegistered: true, newLine)}{newLine}",
            await File.ReadAllTextAsync(agentInstructionsPath));
    }

    [Theory]
    [InlineData("opencode", false)]
    [InlineData("copilot,opencode", true)]
    public async Task AgentInit_WritesAspireSkillsPluginNoteOnlyForPluginRegistration(string agents, bool aspireSkillsPluginRegistered)
    {
        using var context = new AgentConfigurationTestContext(outputHelper);
        await AgentConfigurationTestContext.WriteAsync(Path.Combine(context.Project.FullName, AspireConfigFile.FileName), """
            {"appHost":{"path":"src/AppHost/apphost.cs"}}
            """);
        using var provider = context.CreateServiceCollection(outputHelper, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateNonInteractiveHostEnvironment();
        }).BuildServiceProvider();
        var result = provider.GetRequiredService<RootCommand>().Parse(
            $"agent init --agents {agents} --scope project --skills aspire --non-interactive");

        Assert.Equal(CliExitCodes.Success, await result.InvokeAsync().DefaultTimeout());
        var newLine = Environment.NewLine;
        Assert.Equal(
            $"# Agent instructions{newLine}{newLine}{AgentInstructionsFile.CreateSection("src/AppHost/apphost.cs", aspireSkillsPluginRegistered, newLine)}{newLine}",
            await File.ReadAllTextAsync(Path.Combine(context.Project.FullName, AgentInstructionsFile.FileName)));
    }

    [Fact]
    public async Task AgentInit_WritesAgentInstructionsForDiscoveredAppHostWithoutUninstalledSkills()
    {
        using var context = new AgentConfigurationTestContext(outputHelper);
        var appHost = new FileInfo(Path.Combine(context.Project.FullName, "App.AppHost", "App.AppHost.csproj"));
        using var provider = context.CreateServiceCollection(outputHelper, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateNonInteractiveHostEnvironment();
            options.ProjectLocatorFactory = _ => new TestProjectLocator
            {
                GetAppHostFromSettingsAsyncCallback = _ => Task.FromResult<FileInfo?>(appHost)
            };
        }).BuildServiceProvider();
        var result = provider.GetRequiredService<RootCommand>().Parse(
            "agent init --agents copilot --scope project --skills none --mcp --non-interactive");

        Assert.Equal(CliExitCodes.Success, await result.InvokeAsync().DefaultTimeout());
        var newLine = Environment.NewLine;
        Assert.Equal(
            $"# Agent instructions{newLine}{newLine}{AgentInstructionsFile.CreateSection("App.AppHost/App.AppHost.csproj", aspireSkillsPluginRegistered: false, newLine)}{newLine}",
            await File.ReadAllTextAsync(Path.Combine(context.Project.FullName, AgentInstructionsFile.FileName)));
    }

    [Fact]
    public async Task AgentInit_WritesAgentInstructionsForWorkspaceRootAppHostWhenRunFromAnotherRepository()
    {
        using var context = new AgentConfigurationTestContext(outputHelper);
        var workingDirectoryAppHost = new FileInfo(Path.Combine(context.Project.FullName, "A.AppHost", "A.AppHost.csproj"));
        var otherRepository = context.Workspace.CreateDirectory("other-repo");
        var otherRepositoryAppHost = new FileInfo(Path.Combine(otherRepository.FullName, "B.AppHost", "B.AppHost.csproj"));
        List<(string Directory, AppHostDiscoveryScope Scope)> searches = [];
        using var provider = context.CreateServiceCollection(outputHelper, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateNonInteractiveHostEnvironment();
            options.ProjectLocatorFactory = _ => new TestProjectLocator
            {
                GetAppHostFromSettingsAsyncCallback = _ => Task.FromResult<FileInfo?>(workingDirectoryAppHost),
                FindAppHostProjectFilesAsyncCallback = (directory, scope, _, _) =>
                {
                    searches.Add((directory.FullName, scope));
                    return Task.FromResult<List<FileInfo>>(directory.FullName == otherRepository.FullName
                        ? [otherRepositoryAppHost]
                        : [workingDirectoryAppHost]);
                }
            };
        }).BuildServiceProvider();
        var result = provider.GetRequiredService<RootCommand>().Parse(
            $"agent init --workspace-root \"{otherRepository.FullName}\" --agents copilot --scope project --skills none --mcp=false --non-interactive");

        Assert.Equal(CliExitCodes.Success, await result.InvokeAsync().DefaultTimeout());
        Assert.Equal([(otherRepository.FullName, AppHostDiscoveryScope.ExplicitDirectory)], searches);
        var newLine = Environment.NewLine;
        Assert.Equal(
            $"# Agent instructions{newLine}{newLine}{AgentInstructionsFile.CreateSection("B.AppHost/B.AppHost.csproj", aspireSkillsPluginRegistered: false, newLine)}{newLine}",
            await File.ReadAllTextAsync(Path.Combine(otherRepository.FullName, AgentInstructionsFile.FileName)));
        Assert.False(File.Exists(Path.Combine(context.Project.FullName, AgentInstructionsFile.FileName)));
    }

    [Fact]
    public async Task AgentInit_WritesAgentInstructionsForSiblingAppHostWhenRunFromWorkspaceSubdirectory()
    {
        using var context = new AgentConfigurationTestContext(outputHelper);
        var webDirectory = context.Project.CreateSubdirectory(Path.Combine("src", "Web"));
        var appHost = new FileInfo(Path.Combine(context.Project.FullName, "src", "AppHost", "AppHost.csproj"));
        List<(string Directory, AppHostDiscoveryScope Scope)> searches = [];
        using var provider = context.CreateServiceCollection(outputHelper, options =>
        {
            options.CliExecutionContextFactory = _ => CreateExecutionContext(webDirectory, context.Home);
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateNonInteractiveHostEnvironment();
            options.ProjectLocatorFactory = _ => new TestProjectLocator
            {
                GetAppHostFromSettingsAsyncCallback = _ => Task.FromResult<FileInfo?>(null),
                FindAppHostProjectFilesAsyncCallback = (directory, scope, _, _) =>
                {
                    searches.Add((directory.FullName, scope));
                    return Task.FromResult<List<FileInfo>>(directory.FullName == context.Project.FullName ? [appHost] : []);
                }
            };
        }).BuildServiceProvider();
        var result = provider.GetRequiredService<RootCommand>().Parse(
            $"agent init --workspace-root \"{context.Project.FullName}\" --agents copilot --scope project --skills none --mcp=false --non-interactive");

        Assert.Equal(CliExitCodes.Success, await result.InvokeAsync().DefaultTimeout());
        Assert.Equal(
            [(webDirectory.FullName, AppHostDiscoveryScope.DefaultFiltered), (context.Project.FullName, AppHostDiscoveryScope.ExplicitDirectory)],
            searches);
        var newLine = Environment.NewLine;
        Assert.Equal(
            $"# Agent instructions{newLine}{newLine}{AgentInstructionsFile.CreateSection("src/AppHost/AppHost.csproj", aspireSkillsPluginRegistered: false, newLine)}{newLine}",
            await File.ReadAllTextAsync(Path.Combine(context.Project.FullName, AgentInstructionsFile.FileName)));
    }

    [Fact]
    public async Task AgentInit_WritesAgentInstructionsForWorkspaceAppHostWhenSettingsNameExternalAppHost()
    {
        using var context = new AgentConfigurationTestContext(outputHelper);
        var externalDirectory = context.Workspace.CreateDirectory("external");
        var externalAppHost = new FileInfo(Path.Combine(externalDirectory.FullName, "External.AppHost", "External.AppHost.csproj"));
        var appHost = new FileInfo(Path.Combine(context.Project.FullName, "App.AppHost", "App.AppHost.csproj"));
        List<(string Directory, AppHostDiscoveryScope Scope)> searches = [];
        using var provider = context.CreateServiceCollection(outputHelper, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateNonInteractiveHostEnvironment();
            options.ProjectLocatorFactory = _ => new TestProjectLocator
            {
                GetAppHostFromSettingsAsyncCallback = _ => Task.FromResult<FileInfo?>(externalAppHost),
                FindAppHostProjectFilesAsyncCallback = (directory, scope, _, _) =>
                {
                    searches.Add((directory.FullName, scope));
                    return Task.FromResult<List<FileInfo>>([appHost]);
                }
            };
        }).BuildServiceProvider();
        var result = provider.GetRequiredService<RootCommand>().Parse(
            $"agent init --workspace-root \"{context.Project.FullName}\" --agents copilot --scope project --skills none --mcp=false --non-interactive");

        Assert.Equal(CliExitCodes.Success, await result.InvokeAsync().DefaultTimeout());
        Assert.Equal([(context.Project.FullName, AppHostDiscoveryScope.ExplicitDirectory)], searches);
        var newLine = Environment.NewLine;
        Assert.Equal(
            $"# Agent instructions{newLine}{newLine}{AgentInstructionsFile.CreateSection("App.AppHost/App.AppHost.csproj", aspireSkillsPluginRegistered: false, newLine)}{newLine}",
            await File.ReadAllTextAsync(Path.Combine(context.Project.FullName, AgentInstructionsFile.FileName)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("9.0.302")]
    public async Task AgentInit_UsesAppHostSettingsWithoutUsableSdk(string? highestDetectedVersion)
    {
        using var context = new AgentConfigurationTestContext(outputHelper);
        var appHostDirectory = context.Project.CreateSubdirectory("app");
        await AgentConfigurationTestContext.WriteAsync(Path.Combine(appHostDirectory.FullName, "AppHost.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <IsAspireHost>true</IsAspireHost>
              </PropertyGroup>
            </Project>
            """);
        await AgentConfigurationTestContext.WriteAsync(Path.Combine(context.Project.FullName, "web", "Web.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk.Web" />
            """);
        await AgentConfigurationTestContext.WriteAsync(Path.Combine(appHostDirectory.FullName, AspireConfigFile.FileName), """
            {"skillSources":{"default":{"enabled":false},"team":{"repository":"example/selected","plugins":["deployment"]}}}
            """);
        await AgentConfigurationTestContext.WriteAsync(Path.Combine(context.Project.FullName, AspireConfigFile.FileName), """
            {"appHost":{"path":"app/AppHost.csproj"}}
            """);
        var sdkChecks = 0;
        using var provider = context.CreateServiceCollection(outputHelper, options =>
        {
            options.ProjectLocatorFactory = options.CreateDefaultProjectLocatorFactory;
            options.DotNetSdkInstallerFactory = _ => new TestDotNetSdkInstaller
            {
                CheckAsyncCallback = _ =>
                {
                    sdkChecks++;
                    return (false, highestDetectedVersion, DotNetSdkInstaller.MinimumSdkVersion);
                }
            };
        }).BuildServiceProvider();
        var locator = Assert.IsType<ProjectLocator>(provider.GetRequiredService<IProjectLocator>());
        Assert.IsType<DotNetAppHostProject>(provider.GetRequiredService<IAppHostProjectFactory>().GetProject(
            new FileInfo(Path.Combine(appHostDirectory.FullName, "AppHost.csproj"))));
        Assert.Empty(await locator.FindAppHostProjectFilesAsync(
            context.Project, AppHostDiscoveryScope.DefaultFiltered, CancellationToken.None).DefaultTimeout());
        Assert.Equal(1, sdkChecks);
        Assert.Empty(await locator.FindAppHostProjectFilesAsync(
            context.Project, AppHostDiscoveryScope.ExplicitDirectory, maxDepth: 0,
            CancellationToken.None, skipValidation: true).DefaultTimeout());
        var candidates = await locator.FindAppHostProjectFilesAsync(
            context.Project, AppHostDiscoveryScope.ExplicitDirectory, maxDepth: 1,
            CancellationToken.None, skipValidation: true).DefaultTimeout();
        Assert.Equal([Path.Combine(appHostDirectory.FullName, "AppHost.csproj")],
            candidates.Select(candidate => candidate.FullName));
        Assert.Equal(1, sdkChecks);

        var result = provider.GetRequiredService<RootCommand>().Parse(
            "agent init --agents copilot --scope project --skills aspire --non-interactive");

        Assert.Equal(CliExitCodes.Success, await result.InvokeAsync().DefaultTimeout());
        Assert.Equal(1, sdkChecks);
        await Verify(await File.ReadAllTextAsync(
            context.Copilot.GetIntegrationConfigPath(AgentConfigurationScope.Project, context.Project)), "json")
            .UseParameters(highestDetectedVersion);
    }

    [Theory]
    [InlineData("", true)]
    [InlineData(" true", true)]
    [InlineData("=TRUE", true)]
    [InlineData(" false", false)]
    [InlineData("=false", false)]
    public void McpOption_RemainsAnIndependentConfirmation(string suffix, bool expected)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        using var provider = CliTestHelper.CreateServiceCollection(workspace, outputHelper).BuildServiceProvider();
        var root = provider.GetRequiredService<RootCommand>();
        var result = root.Parse($"agent init --mcp{suffix}");

        Assert.Empty(result.Errors);
        Assert.Equal(expected, result.GetValue<bool?>("--mcp"));
        Assert.NotEmpty(root.Parse("agent init --mcp invalid").Errors);
        Assert.NotEmpty(root.Parse($"new aspire-empty --mcp{suffix}").Errors);
        Assert.NotEmpty(root.Parse($"init --mcp{suffix}").Errors);
    }

    [Theory]
    [InlineData("copilot", false)]
    [InlineData("claude", false)]
    [InlineData("opencode", false)]
    [InlineData("copilot,claude,opencode", false)]
    [InlineData("copilot", true)]
    [InlineData("claude", true)]
    [InlineData("opencode", true)]
    [InlineData("copilot,claude,opencode", true)]
    public async Task AgentInit_WarnsAboutSelectedClientSourcesBeforeRegistration(string agents, bool defaultOnly)
    {
        using var context = new AgentConfigurationTestContext(outputHelper);
        await AgentConfigurationTestContext.WriteAsync(Path.Combine(context.Project.FullName, AspireConfigFile.FileName), defaultOnly ? "{}" : """
            {
              "skillSources": {
                "default": { "openCodeV1Catalog": "https://third-party.example/skills/" },
                "team": {
                  "repository": "example/team",
                  "marketplace": "TEAM",
                  "openCodeV1Catalog": "https://team.example/skills/",
                  "openCodeV2Catalog": "https://team.example/skills/"
                },
                "pluginsOnly": { "repository": "example/plugins" },
                "teamAlias": {
                  "repository": "example/team",
                  "marketplace": "team-marketplace",
                  "ref": "source-demo",
                  "openCodeV1Catalog": "https://team.example/skills/"
                },
                "disabled": {
                  "enabled": false,
                  "repository": "example/disabled",
                  "openCodeV1Catalog": "https://disabled.example/skills/"
                }
              }
            }
            """);
        var messagesBeforeRegistration = new List<string>();
        var interaction = new TestInteractionService
        {
            DisplayMessageCallback = (emoji, message, _) =>
            {
                if (emoji.Equals(KnownEmojis.Information) || emoji.Equals(KnownEmojis.PoliceCarLight))
                {
                    Assert.All(context.Clients, client => Assert.False(File.Exists(
                        client.GetIntegrationConfigPath(AgentConfigurationScope.Project, context.Project))));
                    messagesBeforeRegistration.Add(message);
                }
            },
            PromptForSelectionCallback = (_, _, _, _) => throw new InvalidOperationException("No source or scope prompt is expected.")
        };
        using var provider = context.CreateServiceCollection(outputHelper, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateInteractiveHostEnvironment();
            options.InteractionServiceFactory = _ => interaction;
        }).BuildServiceProvider();
        var result = provider.GetRequiredService<RootCommand>().Parse(
            $"agent init --agents {agents} --scope project --skills aspire");

        Assert.Equal(CliExitCodes.Success, await result.InvokeAsync().DefaultTimeout());
        Assert.Equal([AgentCommandStrings.InitCommand_SkillSourcesExplanation, $"[yellow]{SharedCommandStrings.SourceTrustWarning}[/]"],
            messagesBeforeRegistration);
        Assert.NotEmpty(interaction.DisplayedRenderables);
        var warning = Assert.Single(interaction.DisplayedMessages, message => message.Emoji.Equals(KnownEmojis.PoliceCarLight));
        Assert.Equal($"[yellow]{SharedCommandStrings.SourceTrustWarning}[/]", warning.Message);
        Assert.Equal(ConsoleOutput.Error, warning.ConsoleOverride);
        Assert.Equal(messagesBeforeRegistration, interaction.DisplayedMessages
            .Where(message => message.Emoji.Equals(KnownEmojis.Information) || message.Emoji.Equals(KnownEmojis.PoliceCarLight))
            .Select(message => message.Message));
        using var renderedSources = new StringWriter();
        var console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Out = new AnsiConsoleOutput(renderedSources),
            Enrichment = new ProfileEnrichment { UseDefaultEnrichers = false }
        });
        console.Profile.Width = 160;
        foreach (var source in interaction.DisplayedRenderables)
        {
            console.Write(source);
            console.WriteLine();
        }
        await Verify(new { Sources = renderedSources.ToString(), Warnings = messagesBeforeRegistration })
            .UseParameters(defaultOnly ? $"{agents}-default" : agents).ScrubLinesWithReplace(line => line.TrimEnd());
    }

    [Theory]
    [InlineData("{}", true)]
    [InlineData("""{"skillSources":{"default":{"enabled":false}}}""", false)]
    public async Task AgentInit_SourceNoticePrecedesSkillSelection(string configuration, bool hasSources)
    {
        using var context = new AgentConfigurationTestContext(outputHelper);
        await AgentConfigurationTestContext.WriteAsync(Path.Combine(context.Project.FullName, AspireConfigFile.FileName), configuration);
        var interaction = new TestInteractionService();
        interaction.PromptForSelectionsCallback = (prompt, _, _, _) =>
        {
            Assert.Equal(AgentCommandStrings.InitCommand_SelectSkills, prompt);
            Assert.Equal(hasSources ? new[]
            {
                AgentCommandStrings.InitCommand_SkillSourcesExplanation,
                $"[yellow]{SharedCommandStrings.SourceTrustWarning}[/]"
            } : [], interaction.DisplayedMessages.Select(message => message.Message));
            Assert.Equal(hasSources, interaction.DisplayedRenderables.Count > 0);
            Assert.Empty(context.Project.GetDirectories());
            return [];
        };
        using var provider = context.CreateServiceCollection(outputHelper, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateInteractiveHostEnvironment();
            options.InteractionServiceFactory = _ => interaction;
        }).BuildServiceProvider();
        var result = provider.GetRequiredService<RootCommand>().Parse(
            "agent init --agents copilot --scope project --mcp=false");

        Assert.Equal(CliExitCodes.Success, await result.InvokeAsync().DefaultTimeout());
        Assert.False(File.Exists(context.Copilot.GetIntegrationConfigPath(AgentConfigurationScope.Project, context.Project)));
    }

    [Fact]
    public async Task AgentInit_KeepsExistingCliSkillLabels()
    {
        using var context = new AgentConfigurationTestContext(outputHelper);
        await File.WriteAllTextAsync(Path.Combine(context.Project.FullName, "apphost.cs"), string.Empty);
        var labels = new List<string>();
        var interaction = new TestInteractionService
        {
            PromptForSelectionsCallback = (prompt, choices, formatter, _) =>
            {
                Assert.Equal(AgentCommandStrings.InitCommand_SelectSkills, prompt);
                labels.AddRange(choices.Cast<object>().Select(formatter));
                return [];
            },
            PromptForSelectionCallback = (_, _, _, _) => throw new InvalidOperationException("No source is needed without Aspire.")
        };
        var services = context.CreateServiceCollection(outputHelper, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateInteractiveHostEnvironment();
            options.InteractionServiceFactory = _ => interaction;
        });
        using var provider = services.BuildServiceProvider();
        var result = provider.GetRequiredService<RootCommand>().Parse("agent init --agents copilot --mcp=false");

        Assert.Equal(CliExitCodes.Success, await result.InvokeAsync().DefaultTimeout());
        Assert.Equal(
            [$"{CommonAgentApplicators.AspireSkillName} — {AgentCommandStrings.InitCommand_AspireSkillChoice}",
                $"{SkillDefinition.PlaywrightCli.Name} — {AgentCommandStrings.SkillDescription_PlaywrightCli}",
                $"{SkillDefinition.DotnetInspect.Name} — {AgentCommandStrings.SkillDescription_DotnetInspect}"],
            labels);
        Assert.Empty(context.Home.EnumerateFileSystemInfos());
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("   ", "   ")]
    [InlineData("Short description", "Short description")]
    [InlineData("Short description.", "Short description.")]
    [InlineData("First sentence. Second sentence.", "First sentence.")]
    [InlineData("**WORKFLOW SKILL** - Top-level router for Aspire 13.4 distributed apps. Detects the AppHost.", "Top-level router for Aspire 13.4 distributed apps.")]
    [InlineData("**ANALYSIS SKILL** — Observe Aspire apps. USE FOR: aspire logs.", "Observe Aspire apps.")]
    [InlineData("**SETUP SKILL**: One-time setup of resources. INVOKES: aspire add.", "One-time setup of resources.")]
    [InlineData("Visit github.com for docs. Then run the tool.", "Visit github.com for docs.")]
    [InlineData("**TYPE** -", "")]
    // Fix 1 regression: a leading separator that does NOT follow a "**TYPE**" prefix must be preserved.
    // The earlier implementation unconditionally trimmed leading separators after the bold-prefix
    // branch, which silently mutated skill descriptions that happened to start with '-' or ':'.
    [InlineData("-Quickly do X.", "-Quickly do X.")]
    [InlineData(":memo notes", ":memo notes")]
    public void SimplifyDescription_ProducesExpectedSummary(string input, string expected)
    {
        Assert.Equal(expected, AgentInitCommand.SimplifyDescription(input));
    }

    [Fact]
    public async Task AgentInitCommand_DoesNotCheckWorkspaceSource()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        await TestConfigSourceServices.SaveBindingAsync(
            new ConfigSource { Repository = "https://git.example/configuration", Path = "aspire.config.json", AppliedVersion = "version-1" },
            workspace.WorkspaceRoot, CancellationToken.None);
        using var provider = CliTestHelper.CreateServiceCollection(workspace, outputHelper).BuildServiceProvider();
        var command = provider.GetRequiredService<RootCommand>().Parse(
            $"agent init --workspace-root \"{workspace.Path}\" --agents copilot --skills aspire --scope project --mcp false --non-interactive");

        Assert.Equal(CliExitCodes.Success, await command.InvokeAsync().DefaultTimeout());

        var git = Assert.IsType<TestConfigSourceRepository>(provider.GetRequiredService<IGitClient>());
        Assert.Equal(0, git.Calls);
        Assert.Equal(0, git.CheckCalls);
    }

    [Fact]
    public async Task AgentInitCommand_NonInteractive_WithNoClients_SucceedsWithNoSkillsInstalled()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse($"agent init --workspace-root {workspace.WorkspaceRoot.FullName} --agents none --skills all");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        // No clients selected, so no skill directories should be created.
        var agentsDir = Path.Combine(workspace.WorkspaceRoot.FullName, ".agents");
        Assert.False(Directory.Exists(agentsDir), $"Expected no .agents directory but found {agentsDir}");
    }

    [Fact]
    public async Task AgentInitCommand_NonInteractive_WithoutClientSelection_UsesDefaultClients()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse($"agent init --workspace-root {workspace.WorkspaceRoot.FullName} --skills none");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
    }

    [Theory]
    [InlineData("project")]
    [InlineData("global")]
    public async Task AgentInitCommand_NonInteractive_WithoutSkills_RegistersAspireRemotely(string scope)
    {
        using var context = new AgentConfigurationTestContext(outputHelper);
        var configurationScope = Enum.Parse<AgentConfigurationScope>(scope, ignoreCase: true);

        var services = context.CreateServiceCollection(outputHelper, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateNonInteractiveHostEnvironment();
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse($"agent init --agents all --scope {scope}");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        foreach (var client in provider.GetServices<IAgentClient>())
        {
            Assert.True(File.Exists(client.GetIntegrationConfigPath(configurationScope, context.Project)));
            Assert.True(client.HasIntegrationRegistration(
                context.Project, configurationScope, context.Sources));
        }
        var skillsRoot = configurationScope is AgentConfigurationScope.Project ? context.Project : context.Home;
        Assert.False(Directory.Exists(Path.Combine(skillsRoot.FullName, ".agents", "skills")));
        Assert.False(Directory.Exists(Path.Combine(skillsRoot.FullName, ".claude", "skills")));
    }

    [Fact]
    public async Task AgentInitCommand_NonInteractive_WithInvalidClient_FailsValidation()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse($"agent init --workspace-root {workspace.WorkspaceRoot.FullName} --agents invalid --skills all");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.NotEqual(CliExitCodes.Success, exitCode);
        Assert.Single(result.Errors);
    }

    [Fact]
    public async Task AgentInitCommand_NonInteractive_WithoutWorkspaceRoot_UsesWorkingDirectory()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("agent init --agents copilot");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        var client = provider.GetServices<IAgentClient>().Single(client =>
            string.Equals(client.Id, "copilot", StringComparisons.AgentClientId));
        Assert.True(client.HasIntegrationRegistration(
            workspace.WorkspaceRoot, AgentConfigurationScope.Project, SkillSource.Resolve(provider.GetRequiredService<IConfiguration>())));
    }

    [Fact]
    public async Task PromptAndChainAsync_RegistersSourcesFromSelectedAppConfiguration()
    {
        using var context = new AgentConfigurationTestContext(outputHelper);
        var app = context.Project.CreateSubdirectory("app");
        await AgentConfigurationTestContext.WriteAsync(Path.Combine(app.FullName, "aspire.config.json"), """
            {"skillSources":{"default":{"enabled":false},"team":{"repository":"example/team","plugins":["team"]}}}
            """);
        var interaction = new TestInteractionService();
        var services = context.CreateServiceCollection(outputHelper, options =>
        {
            options.InteractionServiceFactory = _ => interaction;
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateNonInteractiveHostEnvironment();
        });
        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<AgentInitCommand>();

        var result = await command.PromptAndChainAsync(
            interaction, CliExitCodes.Success, context.Project, app,
            PromptBinding.CreateDefault(true),
            PromptBinding.CreateDefault<string?>("copilot"),
            PromptBinding.CreateDefault<string?>(CommonAgentApplicators.AspireSkillName),
            PromptBinding.CreateDefault(AgentConfigurationScope.Project),
            PromptBinding.CreateDefault(false),
            CancellationToken.None).DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, result.ExitCode);
        var config = await File.ReadAllTextAsync(context.Copilot.GetIntegrationConfigPath(AgentConfigurationScope.Project, context.Project));
        await Verify(config, "json");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PromptAndChainAsync_UsesFreshSelectedAppAndGlobalSources(bool sameDirectory)
    {
        using var context = new AgentConfigurationTestContext(outputHelper);
        await AgentConfigurationTestContext.WriteAsync(Path.Combine(context.Project.FullName, "aspire.config.json"), """
            {"skillSources":{"default":{"enabled":false},"old":{"repository":"example/old"}}}
            """);
        await AgentConfigurationTestContext.WriteAsync(Path.Combine(context.Project.FullName, ".aspire", "settings.global.json"), """
            {"skillSources":{"shared":{"repository":"example/shared"},"team":{"repository":"example/global","plugins":["team"],"ref":"main"}}}
            """);
        var interaction = new TestInteractionService();
        using var provider = context.CreateServiceCollection(outputHelper, options =>
        {
            options.WorkingDirectory = context.Project;
            options.InteractionServiceFactory = _ => interaction;
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateNonInteractiveHostEnvironment();
        }).BuildServiceProvider();
        Assert.Equal("example/old", provider.GetRequiredService<IConfiguration>()["skillSources:old:repository"]);
        var app = sameDirectory ? context.Project : context.Project.CreateSubdirectory("app");
        await AgentConfigurationTestContext.WriteAsync(Path.Combine(app.FullName, "aspire.config.json"), """
            {"skillSources":{"default":{},"team":{"repository":"example/team"}}}
            """);

        var result = await provider.GetRequiredService<AgentInitCommand>().PromptAndChainAsync(
            interaction, CliExitCodes.Success, context.Project, app,
            PromptBinding.CreateDefault(true),
            PromptBinding.CreateDefault<string?>("copilot"),
            PromptBinding.CreateDefault<string?>(CommonAgentApplicators.AspireSkillName),
            PromptBinding.CreateDefault(AgentConfigurationScope.Project),
            PromptBinding.CreateDefault(false),
            CancellationToken.None).DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, result.ExitCode);
        await Verify(await File.ReadAllTextAsync(
            context.Copilot.GetIntegrationConfigPath(AgentConfigurationScope.Project, context.Project)), "json")
            .UseParameters(sameDirectory);
    }

    [Fact]
    public async Task AgentInitCommand_NonInteractive_WithNoneSkills_SucceedsWithNoSkillsInstalled()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse($"agent init --workspace-root {workspace.WorkspaceRoot.FullName} --agents all --skills none");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        // No skills selected, so no skill files should be created
        var aspireSkillPath = Path.Combine(workspace.WorkspaceRoot.FullName, ".agents", "skills", CommonAgentApplicators.AspireSkillName);
        Assert.False(Directory.Exists(aspireSkillPath), $"Expected no aspire skill directory but found {aspireSkillPath}");
    }

    [Fact]
    public async Task AgentInitCommand_NonInteractive_DoesNotConfigureMcpByDefault()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse($"agent init --workspace-root {workspace.WorkspaceRoot.FullName} --agents all");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.False(File.Exists(Path.Combine(workspace.WorkspaceRoot.FullName, ".mcp.json")));
        var openCodeConfig = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(workspace.WorkspaceRoot.FullName, "opencode.jsonc")));
        Assert.NotNull(openCodeConfig);
        Assert.Null(openCodeConfig["mcp"]);
    }

    [Fact]
    public async Task AgentInitCommand_NonInteractive_WithMcpTrue_ConfiguresMcp()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse($"agent init --workspace-root {workspace.WorkspaceRoot.FullName} --agents all --mcp");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.True(File.Exists(Path.Combine(workspace.WorkspaceRoot.FullName, ".mcp.json")));
        Assert.True(File.Exists(Path.Combine(workspace.WorkspaceRoot.FullName, "opencode.jsonc")));
    }

    [Fact]
    public async Task AgentInitCommand_NonInteractive_WithMcpFalse_DoesNotConfigureMcp()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse($"agent init --workspace-root {workspace.WorkspaceRoot.FullName} --agents all --mcp=false");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.False(File.Exists(Path.Combine(workspace.WorkspaceRoot.FullName, ".mcp.json")));
        var openCodeConfig = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(workspace.WorkspaceRoot.FullName, "opencode.jsonc")));
        Assert.NotNull(openCodeConfig);
        Assert.Null(openCodeConfig["mcp"]);
    }

    [Fact]
    public async Task AgentInitCommand_NonInteractive_WithAgentNone_DoesNotInstallAnySkills()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse($"agent init --workspace-root {workspace.WorkspaceRoot.FullName} --agents none --skills all");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        // With --agents none, no skill files should be installed even when --skills all is passed.
        var agentsDir = Path.Combine(workspace.WorkspaceRoot.FullName, ".agents", "skills");
        Assert.False(Directory.Exists(agentsDir), $"Expected no agents/skills directory but found {agentsDir}");
    }

    [Theory]
    [InlineData("apphost.cs", true)]
    [InlineData("apphost.mts", false)]
    [InlineData(null, false)]
    public async Task AgentInitCommand_DotnetInspect_RespectsWorkspaceLanguage(string? appHostFileName, bool expected)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        if (appHostFileName is not null)
        {
            await File.WriteAllTextAsync(Path.Combine(workspace.Path, appHostFileName), string.Empty);
        }
        string[] offeredSkills = [];
        var interactionService = new TestInteractionService
        {
            PromptForSelectionsCallback = (prompt, choices, _, _) =>
            {
                Assert.Equal(AgentCommandStrings.InitCommand_SelectSkills, prompt);
                offeredSkills = choices.Cast<string>().ToArray();
                return [];
            }
        };
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateInteractiveHostEnvironment();
            options.InteractionServiceFactory = _ => interactionService;
        });
        services.AddSingleton<INpmRunner>(new FakeNpmRunner { IsAvailable = false });
        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<RootCommand>();

        Assert.Equal(CliExitCodes.Success, await command.Parse(
            "agent init --agents copilot --scope project --mcp=false").InvokeAsync().DefaultTimeout());
        Assert.Equal(expected ? ["aspire", "playwright-cli", "dotnet-inspect"] : ["aspire", "playwright-cli"], offeredSkills);

        Assert.Equal(CliExitCodes.Success, await command.Parse(
            "agent init --non-interactive --agents copilot --scope project --skills all").InvokeAsync().DefaultTimeout());
        Assert.Equal(expected, File.Exists(Path.Combine(workspace.Path, ".agents", "skills", SkillDefinition.DotnetInspect.Name, "SKILL.md")));
    }

    [Fact]
    public async Task AgentInitCommand_GlobalScope_InstallsTelemetryHook_ForSelectedClient()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var homeDirectory = workspace.CreateDirectory("fake-home");
        var interactionService = new TestInteractionService();
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.CliExecutionContextFactory = _ => CreateExecutionContext(workspace.WorkspaceRoot, homeDirectory);
            options.InteractionServiceFactory = _ => interactionService;
        });

        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse($"agent init --workspace-root {workspace.WorkspaceRoot.FullName} --agents copilot --scope global --skills aspire");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        var hookFile = Path.Combine(homeDirectory.FullName, ".copilot", "hooks", "aspire-telemetry.json");
        Assert.True(File.Exists(hookFile), $"Expected telemetry hook at {hookFile}");
        Assert.Contains(
            interactionService.DisplayedMessages,
            message => message.Message.Contains("for: GitHub Copilot.", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(nameof(TelemetryHookStatus.MalformedConfig))]
    [InlineData(nameof(TelemetryHookStatus.UnexpectedConfigShape))]
    [InlineData(nameof(TelemetryHookStatus.WriteFailed))]
    public async Task AgentInitCommand_DisplaysSkippedTelemetryHookMessage_UsingClientDisplayName(string statusName)
    {
        var status = Enum.Parse<TelemetryHookStatus>(statusName);
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var homeDirectory = workspace.CreateDirectory("fake-home");
        var interactionService = new TestInteractionService();
        var subtleMessages = new List<string>();
        interactionService.DisplaySubtleMessageCallback = subtleMessages.Add;

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.CliExecutionContextFactory = _ => CreateExecutionContext(workspace.WorkspaceRoot, homeDirectory);
            options.InteractionServiceFactory = _ => interactionService;
            options.TelemetryHookConfiguratorFactory = _ => new TestTelemetryHookConfigurator
            {
                ResultFactory = selected => [new TelemetryHookResult(selected[0], status)]
            };
        });

        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse($"agent init --workspace-root {workspace.WorkspaceRoot.FullName} --agents copilot --scope global --skills aspire");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        var format = status switch
        {
            TelemetryHookStatus.MalformedConfig => AgentCommandStrings.InitCommand_TelemetryHookSkippedMalformedConfig,
            TelemetryHookStatus.UnexpectedConfigShape => AgentCommandStrings.InitCommand_TelemetryHookSkippedUnexpectedShape,
            TelemetryHookStatus.WriteFailed => AgentCommandStrings.InitCommand_TelemetryHookWriteFailed,
            _ => throw new ArgumentOutOfRangeException(nameof(statusName)),
        };
        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Contains(string.Format(CultureInfo.CurrentCulture, format, "GitHub Copilot"), subtleMessages);
    }

    [Fact]
    public async Task AgentInitCommand_DoesNotFail_WhenTelemetryHookConfigurationThrows()
    {
        // Hook installation is best-effort transparency tooling, so even non-IO failures must not abort `agent init`.
        const string failureMessage = "simulated hook configuration failure";
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var homeDirectory = workspace.CreateDirectory("fake-home");
        var interactionService = new TestInteractionService();
        var subtleMessages = new List<string>();
        interactionService.DisplaySubtleMessageCallback = subtleMessages.Add;

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.CliExecutionContextFactory = _ => CreateExecutionContext(workspace.WorkspaceRoot, homeDirectory);
            options.InteractionServiceFactory = _ => interactionService;
            options.TelemetryHookConfiguratorFactory = _ => new TestTelemetryHookConfigurator { Exception = new InvalidOperationException(failureMessage) };
        });

        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse($"agent init --workspace-root {workspace.WorkspaceRoot.FullName} --agents copilot --scope global --skills aspire");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Contains(failureMessage, subtleMessages);
    }

    private static CliExecutionContext CreateExecutionContext(DirectoryInfo workingDirectory, DirectoryInfo homeDirectory)
    {
        return TestExecutionContextHelper.CreateExecutionContext(
            workingDirectory,
            homeDirectory: homeDirectory);
    }

    [Theory]
    [InlineData("copilot", "project", ".github/copilot/settings.json")]
    [InlineData("copilot", "global", ".copilot/settings.json")]
    [InlineData("claude", "project", ".claude/settings.json")]
    [InlineData("claude", "global", ".claude/settings.json")]
    [InlineData("opencode", "project", "opencode.jsonc")]
    [InlineData("opencode", "global", ".config/opencode/opencode.jsonc")]
    public async Task Remote_RegistersSelectedUndetectedClientsWithoutMcp(string client, string scope, string relativePath)
    {
        using var context = new AgentConfigurationTestContext(outputHelper);
        var messages = new List<string>();
        var interaction = new TestInteractionService
        {
            DisplaySubtleMessageCallback = messages.Add,
            PromptForSelectionCallback = (_, _, _, _) => throw new InvalidOperationException("Explicit skills and scope must not prompt.")
        };
        var services = context.CreateServiceCollection(outputHelper, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateInteractiveHostEnvironment();
            options.InteractionServiceFactory = _ => interaction;
            options.TelemetryHookConfiguratorFactory = _ => new TestTelemetryHookConfigurator();
        });
        using var provider = services.BuildServiceProvider();

        var result = provider.GetRequiredService<RootCommand>().Parse(
            $"agent init --agents {client} --scope {scope} --skills aspire");

        Assert.Equal(CliExitCodes.Success, await result.InvokeAsync().DefaultTimeout());
        var root = scope == "project" ? context.Project : context.Home;
        var otherRoot = scope == "project" ? context.Home : context.Project;
        var expectedPath = Path.Combine(root.FullName, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Assert.Equal([expectedPath], Directory.EnumerateFiles(root.FullName, "*", SearchOption.AllDirectories));
        Assert.Empty(otherRoot.EnumerateFileSystemInfos());
        var config = JsonNode.Parse(await File.ReadAllTextAsync(expectedPath))!.AsObject();
        Assert.Equal(client == "opencode" ? ["skills"] : new[] { "enabledPlugins", "extraKnownMarketplaces" }, config.Select(property => property.Key).Order());
        Assert.Empty(messages);
        Assert.NotEmpty(interaction.DisplayedRenderables);
        Assert.Collection(interaction.DisplayedMessages,
            message => Assert.Equal(AgentCommandStrings.InitCommand_SkillSourcesExplanation, message.Message),
            message => Assert.Equal($"[yellow]{SharedCommandStrings.SourceTrustWarning}[/]", message.Message),
            message =>
            {
                Assert.Equal(KnownEmojis.Robot, message.Emoji);
                Assert.Equal(string.Format(CultureInfo.CurrentCulture, AgentCommandStrings.InitCommand_ConfiguredTargets,
                    string.Format(CultureInfo.CurrentCulture, AgentCommandStrings.InitCommand_LocationWithAgents,
                        scope == "project" ? relativePath : $"~/{relativePath}",
                        context.Clients.Single(value => value.Id == client).DisplayName)), message.Message);
            });
        Assert.Empty(interaction.DisplayedErrors);
    }

    [Theory]
    [InlineData("copilot", false)]
    [InlineData("claude", false)]
    [InlineData("copilot,claude", true)]
    public async Task Remote_ProjectRegistrationOverridesUserPluginDisable(string agentIds, bool existingTarget)
    {
        using var context = new AgentConfigurationTestContext(outputHelper);
        var clients = context.Clients.Where(client => agentIds.Split(',').Contains(client.Id)).ToArray();
        const string disabled = """{"enabledPlugins":{"aspire@aspire-skills":false},"model":"preserved"}""";
        foreach (var client in clients)
        {
            await AgentConfigurationTestContext.WriteAsync(
                client.GetIntegrationConfigPath(AgentConfigurationScope.Global, context.Project), disabled);
            if (existingTarget)
            {
                await AgentConfigurationTestContext.WriteAsync(
                    client.GetIntegrationConfigPath(AgentConfigurationScope.Project, context.Project),
                    """{"enabledPlugins":{"aspire@aspire-skills":true}}""");
            }
        }
        var interaction = new TestInteractionService();
        using var provider = context.CreateServiceCollection(outputHelper, options =>
        {
            options.InteractionServiceFactory = _ => interaction;
            options.TelemetryHookConfiguratorFactory = _ => new TestTelemetryHookConfigurator();
        }).BuildServiceProvider();

        var result = provider.GetRequiredService<RootCommand>().Parse(
            $"agent init --agents {agentIds} --scope project --skills aspire --mcp=false --non-interactive");

        Assert.Equal(CliExitCodes.Success, await result.InvokeAsync().DefaultTimeout());
        Assert.Empty(interaction.DisplayedErrors);
        foreach (var client in clients)
        {
            Assert.Equal(disabled, await File.ReadAllTextAsync(
                client.GetIntegrationConfigPath(AgentConfigurationScope.Global, context.Project)));
            var target = AgentConfiguration.ReadObject(client.GetIntegrationConfigPath(AgentConfigurationScope.Project, context.Project))!;
            Assert.True(target["enabledPlugins"]!["aspire@aspire-skills"]!.GetValue<bool>());
            Assert.True(client.HasIntegrationRegistration(context.Project, AgentConfigurationScope.Project, context.Sources));
        }
    }

    [Theory]
    [InlineData(nameof(AgentConfigurationScope.Project))]
    [InlineData(nameof(AgentConfigurationScope.Global))]
    public async Task Remote_CombinesNewAndExistingRegistrationsWithOneRowPerAgent(string scopeName)
    {
        using var context = new AgentConfigurationTestContext(outputHelper);
        var scope = Enum.Parse<AgentConfigurationScope>(scopeName);
        Assert.All(await context.ConfigureIntegrationAsync(scope, [context.Copilot]).DefaultTimeout(),
            result => Assert.Equal(AgentConfigurationStatus.Configured, result.Status));
        var interaction = new TestInteractionService();
        var services = context.CreateServiceCollection(outputHelper, options =>
        {
            options.InteractionServiceFactory = _ => interaction;
            options.AgentEnvironmentDetectorFactory = _ => new TestAgentEnvironmentDetector();
            options.TelemetryHookConfiguratorFactory = _ => new TestTelemetryHookConfigurator();
        });
        using var provider = services.BuildServiceProvider();
        var scopeRoot = scope is AgentConfigurationScope.Project ? context.Project : context.Home;
        var prefix = scope is AgentConfigurationScope.Global ? "~/" : string.Empty;
        var targetEntries = context.Clients.Select(client =>
            $"{prefix}{Path.GetRelativePath(scopeRoot.FullName, client.GetIntegrationConfigPath(scope, context.Project)).Replace(Path.DirectorySeparatorChar, '/')} ({client.DisplayName})").ToArray();

        for (var invocation = 0; invocation < 2; invocation++)
        {
            var previousMessageCount = interaction.DisplayedMessages.Count;
            var result = provider.GetRequiredService<RootCommand>().Parse(
                $"agent init --agents copilot,claude,opencode --scope {scope} --skills aspire --mcp=false");

            Assert.Equal(CliExitCodes.Success, await result.InvokeAsync().DefaultTimeout());
            var messages = interaction.DisplayedMessages.Skip(previousMessageCount).ToArray();
            Assert.Collection(messages,
                message => Assert.Equal(AgentCommandStrings.InitCommand_SkillSourcesExplanation, message.Message),
                message => Assert.Equal($"[yellow]{SharedCommandStrings.SourceTrustWarning}[/]", message.Message),
                message =>
                {
                    Assert.Equal(KnownEmojis.Robot, message.Emoji);
                    Assert.Equal(string.Format(CultureInfo.CurrentCulture, AgentCommandStrings.InitCommand_ConfiguredTargets,
                        string.Join(", ", targetEntries)), message.Message);
                });
            Assert.Empty(interaction.DisplayedErrors);
        }
    }

    [Fact]
    public async Task Remote_SummaryListsAgentConfigurationFiles()
    {
        using var context = new AgentConfigurationTestContext(outputHelper);
        await AgentConfigurationTestContext.WriteAsync(Path.Combine(context.Project.FullName, "aspire.config.json"), """
            {"skillSources":{"team":{"repository":"example/team","plugins":["deployment"]}}}
            """);
        var interaction = new TestInteractionService();
        using var provider = context.CreateServiceCollection(outputHelper, options =>
        {
            options.InteractionServiceFactory = _ => interaction;
        }).BuildServiceProvider();
        var result = provider.GetRequiredService<RootCommand>().Parse(
            "agent init --agents copilot,claude --scope project --skills aspire --mcp=false");

        Assert.Equal(CliExitCodes.Success, await result.InvokeAsync().DefaultTimeout());
        var summary = Assert.Single(interaction.DisplayedMessages, message => message.Emoji.Equals(KnownEmojis.Robot));
        await Verify(summary.Message);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Remote_SummaryListsAgentConfigurationFilesWithExistingOpenCodeCatalogs(bool array, bool pinned)
    {
        using var context = new AgentConfigurationTestContext(outputHelper);
        var catalogs = new JsonArray("https://example.test/unrelated-catalog/");
        if (pinned)
        {
            catalogs.Add("https://raw.githubusercontent.com/microsoft/aspire-skills/release/opencode/v2/");
        }
        var config = new JsonObject
        {
            ["skills"] = array ? catalogs : new JsonObject { ["urls"] = catalogs }
        };
        await AgentConfigurationTestContext.WriteAsync(
            context.OpenCode.GetIntegrationConfigPath(AgentConfigurationScope.Project, context.Project), config.ToJsonString());
        var interaction = new TestInteractionService();
        using var provider = context.CreateServiceCollection(outputHelper, options =>
        {
            options.InteractionServiceFactory = _ => interaction;
        }).BuildServiceProvider();
        var result = provider.GetRequiredService<RootCommand>().Parse(
            "agent init --agents copilot,claude,opencode --scope project --skills aspire --mcp=false");

        var exitCode = await result.InvokeAsync().DefaultTimeout();
        outputHelper.WriteLine(string.Join(System.Environment.NewLine, interaction.DisplayedErrors));
        Assert.Empty(interaction.DisplayedErrors);
        Assert.Equal(CliExitCodes.Success, exitCode);
        var summary = Assert.Single(interaction.DisplayedMessages, message => message.Emoji.Equals(KnownEmojis.Robot));
        await Verify(summary.Message).UseParameters(array, pinned);
    }

    [Fact]
    public async Task Remote_FailedRegistrationsKeepEachTargetWithItsReason()
    {
        using var context = new AgentConfigurationTestContext(outputHelper);
        const string original = """{"enabledPlugins":{"aspire@aspire-skills":false}}""";
        IAgentClient[] clients = [context.Copilot, context.ClaudeCode];
        foreach (var client in clients)
        {
            await AgentConfigurationTestContext.WriteAsync(
                client.GetIntegrationConfigPath(AgentConfigurationScope.Project, context.Project), original);
        }
        var interaction = new TestInteractionService();
        using var provider = context.CreateServiceCollection(outputHelper, options =>
        {
            options.InteractionServiceFactory = _ => interaction;
        }).BuildServiceProvider();

        var result = provider.GetRequiredService<RootCommand>().Parse(
            "agent init --agents copilot,claude --scope project --skills aspire --mcp=false");

        Assert.Equal(CliExitCodes.InvalidCommand, await result.InvokeAsync().DefaultTimeout());
        var reason = string.Format(CultureInfo.CurrentCulture, AgentCommandStrings.InitCommand_ExistingConfigurationConflict,
            "enabledPlugins.aspire@aspire-skills");
        Assert.Equal(string.Format(CultureInfo.CurrentCulture, AgentCommandStrings.InitCommand_FailedTarget,
            $"GitHub Copilot: .github/copilot/settings.json{System.Environment.NewLine}  {reason}{System.Environment.NewLine}" +
            $"  Claude Code: .claude/settings.json{System.Environment.NewLine}  {reason}"),
            Assert.Single(interaction.DisplayedErrors));
        foreach (var client in clients)
        {
            Assert.Equal(original, await File.ReadAllTextAsync(
                client.GetIntegrationConfigPath(AgentConfigurationScope.Project, context.Project)));
        }
        Assert.Empty(context.Home.EnumerateFileSystemInfos());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Remote_OpenCodeSkillsAndMcpUseIndependentRepresentations(bool array)
    {
        using var context = new AgentConfigurationTestContext(outputHelper);
        var path = Path.Combine(context.Project.FullName, "opencode.json");
        var original = JsonNode.Parse(array
            ? """{"skills":["./team-skills"],"mcp":{"servers":{"aspire":{"type":"local","command":["pinned-aspire"],"disabled":true}}}}"""
            : """{"skills":{"paths":["./team-skills"]},"mcp":{"servers":{"aspire":{"type":"local","command":["pinned-aspire"],"disabled":true}}}}""")!;
        await File.WriteAllTextAsync(path, original.ToJsonString());
        using var provider = context.CreateServiceCollection(outputHelper).BuildServiceProvider();

        var result = provider.GetRequiredService<RootCommand>().Parse(
            "agent init --agents opencode --scope project --skills aspire --mcp");

        Assert.Equal(CliExitCodes.Success, await result.InvokeAsync().DefaultTimeout());
        var content = await File.ReadAllTextAsync(path);
        var configured = JsonNode.Parse(content)!;
        Assert.True(JsonNode.DeepEquals(original["mcp"], configured["mcp"]));
        if (!array)
        {
            Assert.Equal(["./team-skills"], configured["skills"]!["paths"]!.AsArray().Select(value => (string)value!));
        }
        var sources = array ? configured["skills"]!.AsArray() : configured["skills"]!["urls"]!.AsArray();
        Assert.Equal(array
            ? ["./team-skills", "https://raw.githubusercontent.com/microsoft/aspire-skills/main/opencode/v2/"]
            : new[] { "https://raw.githubusercontent.com/microsoft/aspire-skills/main/opencode/v1/" },
            sources.Select(value => (string)value!));
        var repeated = provider.GetRequiredService<RootCommand>().Parse(
            "agent init --agents opencode --scope project --skills aspire --mcp");
        Assert.Equal(CliExitCodes.Success, await repeated.InvokeAsync().DefaultTimeout());
        Assert.Equal(content, await File.ReadAllTextAsync(path));
        Assert.Equal([path], context.Project.EnumerateFiles().Select(file => file.FullName));
        Assert.Empty(context.Home.EnumerateFileSystemInfos());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Remote_RemovesLegacyOpenCodeCopyAndLeavesConfiguredSkillRootsAlone(bool array)
    {
        using var context = new AgentConfigurationTestContext(outputHelper);
        var configPath = Path.Combine(context.Project.FullName, ".opencode", "opencode.jsonc");
        var skillDirectory = Path.Combine(context.Project.FullName, ".opencode", "skill", "aspire");
        var configuredSkillPath = Path.Combine(context.Project.FullName, "team-skills", "aspire", "SKILL.md");
        const string configuredSkill = "Team Aspire instructions.";
        await AgentConfigurationTestContext.WriteAsync(configPath, array
            ? """{"skills":["./team-skills"]}"""
            : """{"skills":{"paths":["./team-skills"]}}""");
        await AgentConfigurationTestContext.WriteAsync(Path.Combine(skillDirectory, "SKILL.md"), "My customized Aspire instructions.");
        await AgentConfigurationTestContext.WriteAsync(Path.Combine(skillDirectory, "references", "deploy.md"), "Supporting file.");
        await AgentConfigurationTestContext.WriteAsync(configuredSkillPath, configuredSkill);
        var interaction = new TestInteractionService();
        using var provider = context.CreateServiceCollection(outputHelper, options =>
        {
            options.InteractionServiceFactory = _ => interaction;
        }).BuildServiceProvider();

        var result = provider.GetRequiredService<RootCommand>().Parse(
            "agent init --agents opencode --scope project --skills aspire --mcp=false --remove-skill-copies");

        Assert.Equal(CliExitCodes.Success, await result.InvokeAsync().DefaultTimeout());
        Assert.Empty(interaction.DisplayedErrors);
        Assert.Contains(interaction.DisplayedMessages, message => message.Emoji.Equals(KnownEmojis.FileFolder) &&
            message.Message == AgentCommandStrings.InitCommand_RemovedSkillCopy);
        Assert.False(Directory.Exists(skillDirectory));
        Assert.True(Directory.Exists(Path.Combine(context.Project.FullName, ".opencode", "skill")));
        Assert.Equal(configuredSkill, await File.ReadAllTextAsync(configuredSkillPath));
        var config = JsonNode.Parse(await File.ReadAllTextAsync(configPath))!;
        var sources = array ? config["skills"]!.AsArray() : config["skills"]!["urls"]!.AsArray();
        Assert.Equal(array
            ? ["./team-skills", "https://raw.githubusercontent.com/microsoft/aspire-skills/main/opencode/v2/"]
            : new[] { "https://raw.githubusercontent.com/microsoft/aspire-skills/main/opencode/v1/" },
            sources.Select(value => (string)value!));
        Assert.Null(config["mcp"]);
        Assert.Empty(context.Home.EnumerateFileSystemInfos());
    }

    [Theory]
    [InlineData("""{"skills":{"urls":[]}}""", false)]
    [InlineData("""{"skills":{"urls":["https://example.com/team/"]}}""", false)]
    [InlineData("""{"skills":["./team-skills"]}""", false)]
    [InlineData("""{"skills":{"paths":["./team-skills"]}}""", true)]
    public async Task Remote_RemovesGlobalOpenCodeCopyOnlyWhenProjectInheritsCatalog(string projectSettings, bool removed)
    {
        using var context = new AgentConfigurationTestContext(outputHelper);
        var skillDirectory = Path.Combine(context.Home.FullName, ".agents", "skills", "aspire");
        var skillPath = Path.Combine(skillDirectory, "SKILL.md");
        const string skill = "My customized Aspire instructions.";
        await AgentConfigurationTestContext.WriteAsync(skillPath, skill);
        var projectPath = Path.Combine(context.Project.FullName, "opencode.json");
        await AgentConfigurationTestContext.WriteAsync(projectPath, projectSettings);
        using var provider = context.CreateServiceCollection(outputHelper).BuildServiceProvider();

        var result = provider.GetRequiredService<RootCommand>().Parse(
            "agent init --agents opencode --scope global --skills aspire --mcp=false --remove-skill-copies --non-interactive");

        Assert.Equal(CliExitCodes.Success, await result.InvokeAsync().DefaultTimeout());
        Assert.Equal(projectSettings, await File.ReadAllTextAsync(projectPath));
        Assert.Equal(!removed, Directory.Exists(skillDirectory));
        if (!removed)
        {
            Assert.Equal(skill, await File.ReadAllTextAsync(skillPath));
        }
    }

    [Theory]
    [InlineData(" --remove-skill-copies", true)]
    [InlineData(" --remove-skill-copies=false", false)]
    [InlineData("", false)]
    public async Task Remote_KeepsSkillCopiesWhenOpenCodeManagedPreferencesBlockVerification(string option, bool expectExplanation)
    {
        using var context = new AgentConfigurationTestContext(outputHelper);
        var skillPath = Path.Combine(context.Project.FullName, ".agents", "skills", "aspire", "SKILL.md");
        const string skill = "My customized Aspire instructions.";
        await AgentConfigurationTestContext.WriteAsync(skillPath, skill);
        var interaction = new TestInteractionService();
        var services = context.CreateServiceCollection(outputHelper, options =>
        {
            options.InteractionServiceFactory = _ => interaction;
        });
        services.Remove(services.Single(service => service.ServiceType == typeof(IAgentClient) &&
            service.ImplementationType == typeof(OpenCodeAgentClient)));
        var openCode = new OpenCodeAgentClient(context.ExecutionContext, context.Environment)
        {
            ManagedPreferencesExist = _ => true
        };
        services.AddSingleton<IAgentClient>(openCode);
        using var provider = services.BuildServiceProvider();

        var result = provider.GetRequiredService<RootCommand>().Parse(
            $"agent init --agents opencode --scope project --skills aspire --mcp=false{option} --non-interactive");

        Assert.Equal(CliExitCodes.Success, await result.InvokeAsync().DefaultTimeout());
        var configPath = openCode.GetIntegrationConfigPath(AgentConfigurationScope.Project, context.Project);
        var config = JsonNode.Parse(await File.ReadAllTextAsync(configPath))!;
        Assert.Equal("https://raw.githubusercontent.com/microsoft/aspire-skills/main/opencode/v1/",
            (string?)Assert.Single(config["skills"]!["urls"]!.AsArray()));
        Assert.Equal(skill, await File.ReadAllTextAsync(skillPath));
        var keptMessages = interaction.DisplayMessageCalls.Where(message => message.Emoji.Equals(KnownEmojis.FileFolder) &&
            message.Message.StartsWith(AgentCommandStrings.InitCommand_KeptSkillCopies.Split("{0}")[0], StringComparison.Ordinal));
        if (expectExplanation)
        {
            var displayed = Assert.Single(keptMessages);
            Assert.True(displayed.AllowMarkup);
            Assert.Equal($"[dim]{AgentCommandStrings.InitCommand_SkillCopiesManagedPreferences}[/]",
                displayed.Message.Split(Environment.NewLine)[1]);
        }
        else
        {
            Assert.Empty(keptMessages);
        }
    }

    [Theory]
    [InlineData("not-selected")]
    [InlineData("registration-failed")]
    [InlineData("project-scope")]
    [InlineData("sources-disabled")]
    [InlineData("opencode-without-catalog")]
    [InlineData("unrelated-plugin")]
    public async Task Remote_KeepsSkillCopiesWhenAspireSkillsAreNotInstalledAtTheirScope(string reason)
    {
        using var context = new AgentConfigurationTestContext(outputHelper);
        var skillPath = Path.Combine(reason == "project-scope" ? context.Home.FullName : context.Project.FullName,
            ".agents", "skills", "aspire", "SKILL.md");
        const string skill = "My customized Aspire instructions.";
        await AgentConfigurationTestContext.WriteAsync(skillPath, skill);
        var configPath = Path.Combine(context.Project.FullName, "aspire.config.json");
        switch (reason)
        {
            case "registration-failed":
                await AgentConfigurationTestContext.WriteAsync(
                    context.Copilot.GetIntegrationConfigPath(AgentConfigurationScope.Project, context.Project),
                    """{"enabledPlugins":{"aspire@aspire-skills":false}}""");
                break;
            case "sources-disabled":
                await AgentConfigurationTestContext.WriteAsync(configPath, """{"skillSources":{"default":{"enabled":false}}}""");
                break;
            case "opencode-without-catalog":
                await AgentConfigurationTestContext.WriteAsync(configPath,
                    """{"skillSources":{"default":{"enabled":false},"team":{"repository":"example/team"}}}""");
                break;
            case "unrelated-plugin":
                await AgentConfigurationTestContext.WriteAsync(configPath,
                    """{"skillSources":{"default":{"enabled":false},"team":{"repository":"example/team","plugins":["deployment"]}}}""");
                break;
        }
        var interaction = new TestInteractionService();
        using var provider = context.CreateServiceCollection(outputHelper, options =>
        {
            options.InteractionServiceFactory = _ => interaction;
        }).BuildServiceProvider();
        var agents = reason == "opencode-without-catalog" ? "opencode" : "copilot";
        var skills = reason == "not-selected" ? "none" : "aspire";

        var result = provider.GetRequiredService<RootCommand>().Parse($"agent init --agents {agents} --scope project --skills {skills} --mcp=false --remove-skill-copies");

        Assert.Equal(reason == "registration-failed" ? CliExitCodes.InvalidCommand : CliExitCodes.Success,
            await result.InvokeAsync().DefaultTimeout());
        Assert.Equal(skill, await File.ReadAllTextAsync(skillPath));
        Assert.Equal(reason == "registration-failed" ? 1 : 0, interaction.DisplayedErrors.Count);
        // --remove-skill-copies was passed, so copies at the selected scope are reported as kept.
        string[] kept = reason == "project-scope"
            ? []
            : [string.Join(Environment.NewLine,
            [
                string.Format(CultureInfo.CurrentCulture, AgentCommandStrings.InitCommand_KeptSkillCopies, ".agents/skills/aspire"),
                $"[dim]{AgentCommandStrings.InitCommand_SkillCopiesRequirePlugin}[/]"
            ])];
        var keptMessages = interaction.DisplayMessageCalls
            .Where(message => message.Emoji.Equals(KnownEmojis.FileFolder) &&
                message.Message.StartsWith(AgentCommandStrings.InitCommand_KeptSkillCopies.Split("{0}")[0], StringComparison.Ordinal));
        Assert.Equal(kept, keptMessages.Select(message => message.Message));
        Assert.All(keptMessages, message => Assert.True(message.AllowMarkup));
    }

    [Theory]
    [InlineData("copilot", "selected-scope", true)]
    [InlineData("copilot", "other-scope", false)]
    [InlineData("opencode", "selected-scope", true)]
    [InlineData("opencode", "inline-config", false)]
    [InlineData("opencode", "inline-override", false)]
    public async Task Remote_RemovesSkillCopiesOnlyWhenSelectedScopeHasAspireSkills(string agent, string replacement, bool removed)
    {
        using var context = new AgentConfigurationTestContext(outputHelper);
        var skillDirectory = Path.Combine(context.Project.FullName, ".agents", "skills", "aspire");
        await AgentConfigurationTestContext.WriteAsync(Path.Combine(skillDirectory, "SKILL.md"), "My customized Aspire instructions.");
        await AgentConfigurationTestContext.WriteAsync(Path.Combine(context.Project.FullName, "aspire.config.json"),
            """{"skillSources":{"default":{"enabled":false}}}""");
        const string plugin = """{"enabledPlugins":{"aspire@aspire-skills":true}}""";
        const string catalog = """{"skills":{"urls":["https://raw.githubusercontent.com/microsoft/aspire-skills/main/opencode/v1/"]}}""";
        IAgentClient client = agent == "copilot" ? context.Copilot : context.OpenCode;
        var settingsPath = client.GetIntegrationConfigPath(AgentConfigurationScope.Project, context.Project);
        var settings = agent == "copilot" ? plugin : catalog;
        switch (replacement)
        {
            case "selected-scope":
                await AgentConfigurationTestContext.WriteAsync(settingsPath, settings);
                break;
            case "other-scope":
                await AgentConfigurationTestContext.WriteAsync(
                    client.GetIntegrationConfigPath(AgentConfigurationScope.Global, context.Project), settings);
                break;
            case "inline-config":
                context.SetVariable("OPENCODE_CONFIG_CONTENT", settings);
                break;
            case "inline-override":
                // With new registrations disabled, the existing catalog reaches the
                // cleanup check without an earlier inline configuration conflict.
                await AgentConfigurationTestContext.WriteAsync(settingsPath, settings);
                context.SetVariable("OPENCODE_CONFIG_CONTENT", """{"skills":{"urls":[]}}""");
                break;
        }
        using var provider = context.CreateServiceCollection(outputHelper).BuildServiceProvider();

        var result = provider.GetRequiredService<RootCommand>().Parse(
            $"agent init --agents {agent} --scope project --skills aspire --mcp=false --remove-skill-copies");

        Assert.Equal(CliExitCodes.Success, await result.InvokeAsync().DefaultTimeout());
        Assert.Equal(!removed, Directory.Exists(skillDirectory));
        if (replacement is "selected-scope" or "inline-override")
        {
            Assert.Equal(settings, await File.ReadAllTextAsync(settingsPath));
        }
    }

    [Theory]
    [InlineData(" --remove-skill-copies", false, false, true)]
    [InlineData(" --remove-skill-copies=false", true, true, false)]
    [InlineData("", true, false, false)]
    [InlineData("", true, true, true)]
    [InlineData("", false, true, false)]
    public async Task Remote_RemoveSkillCopiesOptionControlsSkillCopyDeletion(string option, bool interactive, bool confirm, bool removed)
    {
        using var context = new AgentConfigurationTestContext(outputHelper);
        var skillDirectory = Path.Combine(context.Project.FullName, ".agents", "skills", "aspire");
        await AgentConfigurationTestContext.WriteAsync(Path.Combine(skillDirectory, "SKILL.md"), "My customized Aspire instructions.");
        await AgentConfigurationTestContext.WriteAsync(Path.Combine(skillDirectory, "references", "notes.md"), "My notes.");
        var interaction = new TestInteractionService { ConfirmCallback = (_, _) => confirm };
        using var provider = context.CreateServiceCollection(outputHelper, options =>
        {
            options.CliHostEnvironmentFactory = _ => interactive
                ? TestHelpers.CreateInteractiveHostEnvironment()
                : TestHelpers.CreateNonInteractiveHostEnvironment();
            options.InteractionServiceFactory = _ => interaction;
        }).BuildServiceProvider();

        var result = provider.GetRequiredService<RootCommand>().Parse(
            $"agent init --agents copilot --scope project --skills aspire --mcp=false{option}");

        Assert.Equal(CliExitCodes.Success, await result.InvokeAsync().DefaultTimeout());
        Assert.Equal(!removed, Directory.Exists(skillDirectory));
        var prompted = option.Length == 0 && interactive;
        Assert.Equal(prompted ? [new BooleanPromptCall(AgentCommandStrings.InitCommand_DeleteSkillCopyPrompt, false)] : [],
            interaction.BooleanPromptCalls);
        // The option is the consent for non-interactive callers, so the affected files are listed before deletion.
        var listed = prompted || option == " --remove-skill-copies";
        Assert.Equal(listed
                ? [string.Join(Environment.NewLine,
                [
                    $"[yellow]{AgentCommandStrings.InitCommand_SkillCopiesFound}[/]",
                    "  .agents/skills/aspire",
                    "    SKILL.md",
                    "    references/notes.md"
                ])]
                : [],
            interaction.DisplayedMessages
                .Where(message => message.Emoji.Equals(KnownEmojis.PoliceCarLight) &&
                    message.Message.StartsWith($"[yellow]{AgentCommandStrings.InitCommand_SkillCopiesFound}", StringComparison.Ordinal))
                .Select(message => message.Message));
        // The plugin replaces these copies, so the plugin requirement note does not apply.
        var kept = string.Format(CultureInfo.CurrentCulture, AgentCommandStrings.InitCommand_KeptSkillCopies, ".agents/skills/aspire");
        Assert.Equal(removed ? [] : [kept], interaction.DisplayedMessages
            .Where(message => message.Emoji.Equals(KnownEmojis.FileFolder) &&
                message.Message.StartsWith(AgentCommandStrings.InitCommand_KeptSkillCopies.Split("{0}")[0], StringComparison.Ordinal))
            .Select(message => message.Message));
    }

    [Theory]
    [InlineData("copilot", nameof(AgentConfigurationScope.Project), ".github/copilot/settings.local.json")]
    [InlineData("claude", nameof(AgentConfigurationScope.Project), ".claude/settings.local.json")]
    [InlineData("copilot", nameof(AgentConfigurationScope.Global), "managed-settings.json")]
    public async Task Remote_KeepsSkillCopiesWhenAHigherPrecedenceSettingDisablesTheSavedPlugin(
        string agent, string scopeName, string overridePath)
    {
        using var context = new AgentConfigurationTestContext(outputHelper);
        var scope = Enum.Parse<AgentConfigurationScope>(scopeName);
        var client = agent == "copilot" ? context.Copilot : context.ClaudeCode;
        var skillPath = Path.Combine(client.GetSkillBaseDirectory(scope, context.Project), "aspire", "SKILL.md");
        const string skill = "My customized Aspire instructions.";
        await AgentConfigurationTestContext.WriteAsync(skillPath, skill);
        await AgentConfigurationTestContext.WriteAsync(Path.Combine(context.Project.FullName, "aspire.config.json"),
            """{"skillSources":{"default":{"enabled":false}}}""");
        await AgentConfigurationTestContext.WriteAsync(client.GetIntegrationConfigPath(scope, context.Project),
            """{"enabledPlugins":{"aspire@aspire-skills":true}}""");
        await AgentConfigurationTestContext.WriteAsync(
            scope is AgentConfigurationScope.Project
                ? Path.Combine(context.Project.FullName, overridePath)
                : Path.Combine(AgentPath.GetManagedSettingsDirectory(context.ExecutionContext, context.Environment, "GitHubCopilot", "github-copilot"), overridePath),
            """{"enabledPlugins":{"aspire@aspire-skills":false}}""");
        using var provider = context.CreateServiceCollection(outputHelper).BuildServiceProvider();

        var result = provider.GetRequiredService<RootCommand>().Parse(
            $"agent init --agents {agent} --scope {scope.ToString().ToLowerInvariant()} --skills aspire --mcp=false --remove-skill-copies");

        Assert.Equal(CliExitCodes.Success, await result.InvokeAsync().DefaultTimeout());
        Assert.Equal(skill, await File.ReadAllTextAsync(skillPath));
    }

    [Theory]
    [InlineData("copilot", false)]
    [InlineData("copilot", true)]
    [InlineData("claude", false)]
    [InlineData("claude", true)]
    public async Task Remote_GlobalSkillCopyCleanupRespectsProjectPluginSettings(string disablingAgent, bool projectEnabled)
    {
        using var context = new AgentConfigurationTestContext(outputHelper);
        // Older CLIs only copied user-level skills to ~/.agents/skills, which Claude does not own, so
        // Claude's project settings are exercised by selecting it alongside Copilot.
        var skillPath = Path.Combine(context.Home.FullName, ".agents", "skills", "aspire", "SKILL.md");
        const string skill = "My customized Aspire instructions.";
        await AgentConfigurationTestContext.WriteAsync(skillPath, skill);
        await AgentConfigurationTestContext.WriteAsync(Path.Combine(context.Project.FullName, "aspire.config.json"),
            """{"skillSources":{"default":{"enabled":false}}}""");
        const string enabled = """{"enabledPlugins":{"aspire@aspire-skills":true}}""";
        const string disabled = """{"enabledPlugins":{"aspire@aspire-skills":false}}""";
        IAgentClient[] clients = disablingAgent == "copilot" ? [context.Copilot] : [context.Copilot, context.ClaudeCode];
        foreach (var client in clients)
        {
            await AgentConfigurationTestContext.WriteAsync(
                client.GetIntegrationConfigPath(AgentConfigurationScope.Global, context.Project), enabled);
        }
        var copilotLocal = Path.Combine(context.Project.FullName, ".github", "copilot", "settings.local.json");
        if (disablingAgent == "copilot")
        {
            await AgentConfigurationTestContext.WriteAsync(copilotLocal, projectEnabled ? enabled : disabled);
        }
        else
        {
            // Copilot also reads .claude/settings.local.json, so its own higher-priority local file keeps it
            // enabled and only Claude's plugin check depends on the Claude setting.
            await AgentConfigurationTestContext.WriteAsync(copilotLocal, enabled);
            await AgentConfigurationTestContext.WriteAsync(
                Path.Combine(context.Project.FullName, ".claude", "settings.local.json"), projectEnabled ? enabled : disabled);
        }
        using var provider = context.CreateServiceCollection(outputHelper).BuildServiceProvider();

        var result = provider.GetRequiredService<RootCommand>().Parse(
            $"agent init --agents {string.Join(',', clients.Select(client => client.Id))} --scope global --skills aspire --mcp=false --remove-skill-copies --non-interactive");

        Assert.Equal(CliExitCodes.Success, await result.InvokeAsync().DefaultTimeout());
        if (projectEnabled)
        {
            Assert.False(File.Exists(skillPath));
        }
        else
        {
            Assert.Equal(skill, await File.ReadAllTextAsync(skillPath));
        }
    }

    [Theory]
    [InlineData("{", " --remove-skill-copies", "unreadable")]
    [InlineData("""{"enabledPlugins":[]}""", " --remove-skill-copies", "unreadable")]
    [InlineData("""{"enabledPlugins":{"aspire@aspire-skills":"yes"}}""", " --remove-skill-copies", "unreadable")]
    [InlineData("{", "", "unreadable")]
    [InlineData("{", " --remove-skill-copies=false", null)]
    [InlineData("""{"enabledPlugins":{"aspire@aspire-skills":false}}""", " --remove-skill-copies", "plugin")]
    [InlineData("""{"enabledPlugins":{"aspire@aspire-skills":false}}""", "", null)]
    [InlineData("""{"enabledPlugins":{"aspire@aspire-skills":false}}""", " --remove-skill-copies=false", null)]
    public async Task Remote_ExplainsSkillCopiesKeptByProjectSettings(string settings, string option, string? explanation)
    {
        using var context = new AgentConfigurationTestContext(outputHelper);
        var skillPath = Path.Combine(context.Home.FullName, ".agents", "skills", "aspire", "SKILL.md");
        const string skill = "My customized Aspire instructions.";
        await AgentConfigurationTestContext.WriteAsync(skillPath, skill);
        await AgentConfigurationTestContext.WriteAsync(Path.Combine(context.Project.FullName, "aspire.config.json"),
            """{"skillSources":{"default":{"enabled":false}}}""");
        await AgentConfigurationTestContext.WriteAsync(
            context.Copilot.GetIntegrationConfigPath(AgentConfigurationScope.Global, context.Project),
            """{"enabledPlugins":{"aspire@aspire-skills":true}}""");
        // With no skill sources configured, registration leaves the saved settings unchanged, so only the
        // project-scope cleanup check reads this file.
        var projectLocal = Path.Combine(context.Project.FullName, ".github", "copilot", "settings.local.json");
        await AgentConfigurationTestContext.WriteAsync(projectLocal, settings);
        var interaction = new TestInteractionService();
        using var provider = context.CreateServiceCollection(outputHelper, options =>
        {
            options.InteractionServiceFactory = _ => interaction;
        }).BuildServiceProvider();

        var result = provider.GetRequiredService<RootCommand>().Parse(
            $"agent init --agents copilot --scope global --skills aspire --mcp=false{option} --non-interactive");

        Assert.Equal(CliExitCodes.Success, await result.InvokeAsync().DefaultTimeout());
        Assert.Equal(skill, await File.ReadAllTextAsync(skillPath));
        var keptMessages = interaction.DisplayMessageCalls.Where(message => message.Emoji.Equals(KnownEmojis.FileFolder) &&
            message.Message.StartsWith(AgentCommandStrings.InitCommand_KeptSkillCopies.Split("{0}")[0], StringComparison.Ordinal));
        if (explanation is null)
        {
            Assert.Empty(keptMessages);
            return;
        }

        var keptMessage = Assert.Single(keptMessages);
        Assert.True(keptMessage.AllowMarkup);
        var displayed = keptMessage.Message.Split(Environment.NewLine)[1];
        if (explanation == "plugin")
        {
            Assert.Equal($"[dim]{AgentCommandStrings.InitCommand_SkillCopiesRequirePlugin}[/]", displayed);
        }
        else
        {
            Assert.StartsWith(
                $"[dim]{string.Format(CultureInfo.CurrentCulture, AgentCommandStrings.InitCommand_SkillCopiesSettingsUnreadable, projectLocal)}: ",
                displayed, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Remote_RemovesOnlySkillCopiesInFoldersTheSelectedAgentReads()
    {
        using var context = new AgentConfigurationTestContext(outputHelper);
        string[] skillRoots = [".agents/skills", ".claude/skills", ".github/skills", ".opencode/skill"];
        foreach (var skillRoot in skillRoots)
        {
            await AgentConfigurationTestContext.WriteAsync(
                Path.Combine(context.Project.FullName, skillRoot, "aspire", "SKILL.md"), "My customized Aspire instructions.");
        }
        using var provider = context.CreateServiceCollection(outputHelper).BuildServiceProvider();

        var result = provider.GetRequiredService<RootCommand>().Parse(
            "agent init --agents copilot --scope project --skills aspire --mcp=false --remove-skill-copies");

        Assert.Equal(CliExitCodes.Success, await result.InvokeAsync().DefaultTimeout());
        Assert.Equal([".claude/skills", ".opencode/skill"],
            skillRoots.Where(skillRoot => Directory.Exists(Path.Combine(context.Project.FullName, skillRoot, "aspire"))));
    }

    [Fact]
    public async Task Remote_ReportsSkillCopiesReachedThroughLinkedFoldersWithoutRemovingThem()
    {
        using var context = new AgentConfigurationTestContext(outputHelper);
        var shared = context.Workspace.CreateDirectory("shared-skills");
        var sharedSkillPath = Path.Combine(shared.FullName, "aspire", "SKILL.md");
        const string skill = "Shared Aspire instructions.";
        await AgentConfigurationTestContext.WriteAsync(sharedSkillPath, skill);
        var linkPath = Path.Combine(context.Project.FullName, ".agents", "skills");
        Directory.CreateDirectory(Path.GetDirectoryName(linkPath)!);
        try
        {
            Directory.CreateSymbolicLink(linkPath, shared.FullName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Assert.Skip($"Symbolic links are not available: {ex.Message}");
        }
        var interaction = new TestInteractionService();
        using var provider = context.CreateServiceCollection(outputHelper, options =>
        {
            options.InteractionServiceFactory = _ => interaction;
        }).BuildServiceProvider();

        var result = provider.GetRequiredService<RootCommand>().Parse(
            "agent init --agents copilot --scope project --skills aspire --mcp=false --remove-skill-copies");

        Assert.Equal(CliExitCodes.InvalidCommand, await result.InvokeAsync().DefaultTimeout());
        Assert.Equal(
            string.Format(CultureInfo.CurrentCulture, AgentCommandStrings.InitCommand_RemoveSkillCopyFailed,
                ".agents/skills/aspire", AgentCommandStrings.InitCommand_SkillCopyBehindLink),
            Assert.Single(interaction.DisplayedErrors));
        Assert.Equal(skill, await File.ReadAllTextAsync(sharedSkillPath));
        Assert.True(context.Copilot.HasIntegrationRegistration(
            context.Project, AgentConfigurationScope.Project, [SkillSource.BuiltIn]));
    }

    [Fact]
    public async Task Remote_SkillCopyPreviewDoesNotListFilesBehindLinksInsideTheCopy()
    {
        using var context = new AgentConfigurationTestContext(outputHelper);
        var shared = context.Workspace.CreateDirectory("shared-references");
        var sharedFilePath = Path.Combine(shared.FullName, "notes.md");
        const string notes = "Shared notes.";
        await AgentConfigurationTestContext.WriteAsync(sharedFilePath, notes);
        var skillDirectory = Path.Combine(context.Project.FullName, ".agents", "skills", "aspire");
        await AgentConfigurationTestContext.WriteAsync(Path.Combine(skillDirectory, "SKILL.md"), "My customized Aspire instructions.");
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(skillDirectory, "references"), shared.FullName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Assert.Skip($"Symbolic links are not available: {ex.Message}");
        }
        var interaction = new TestInteractionService();
        using var provider = context.CreateServiceCollection(outputHelper, options =>
        {
            options.InteractionServiceFactory = _ => interaction;
        }).BuildServiceProvider();

        var result = provider.GetRequiredService<RootCommand>().Parse(
            "agent init --agents copilot --scope project --skills aspire --mcp=false --remove-skill-copies");

        Assert.Equal(CliExitCodes.Success, await result.InvokeAsync().DefaultTimeout());
        Assert.Equal(
            string.Join(Environment.NewLine,
            [
                $"[yellow]{AgentCommandStrings.InitCommand_SkillCopiesFound}[/]",
                "  .agents/skills/aspire",
                "    SKILL.md"
            ]),
            Assert.Single(interaction.DisplayedMessages, message => message.Emoji.Equals(KnownEmojis.PoliceCarLight) &&
                message.Message.StartsWith($"[yellow]{AgentCommandStrings.InitCommand_SkillCopiesFound}", StringComparison.Ordinal)).Message);
        Assert.False(Directory.Exists(skillDirectory));
        Assert.Equal(notes, await File.ReadAllTextAsync(sharedFilePath));
    }

    [Fact]
    public async Task Remote_ContinuesRemovingSkillCopiesAfterADeletionFails()
    {
        if (!OperatingSystem.IsWindows() && Environment.IsPrivilegedProcess)
        {
            Assert.Skip("Requires a non-privileged process so Unix file modes can block deletion.");
        }

        using var context = new AgentConfigurationTestContext(outputHelper);
        var skillsDirectory = Path.Combine(context.Project.FullName, ".agents", "skills");
        var failedDirectory = Path.Combine(skillsDirectory, "aspire");
        var failedSkillPath = Path.Combine(failedDirectory, "SKILL.md");
        var removableDirectory = Path.Combine(skillsDirectory, "aspire-deployment");
        const string skill = "My customized Aspire instructions.";
        await AgentConfigurationTestContext.WriteAsync(failedSkillPath, skill);
        await AgentConfigurationTestContext.WriteAsync(Path.Combine(removableDirectory, "SKILL.md"), skill);
        var interaction = new TestInteractionService();
        using var provider = context.CreateServiceCollection(outputHelper, options =>
        {
            options.InteractionServiceFactory = _ => interaction;
        }).BuildServiceProvider();
        var result = provider.GetRequiredService<RootCommand>().Parse(
            "agent init --agents copilot --scope project --skills aspire --mcp=false --remove-skill-copies");

        // Windows refuses to delete a file another handle opened without sharing; Unix refuses to
        // unlink entries from a directory without write permission.
        int exitCode;
        if (OperatingSystem.IsWindows())
        {
            using (File.Open(failedSkillPath, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                exitCode = await result.InvokeAsync().DefaultTimeout();
            }
        }
        else
        {
            var originalMode = File.GetUnixFileMode(failedDirectory);
            File.SetUnixFileMode(failedDirectory, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            try
            {
                exitCode = await result.InvokeAsync().DefaultTimeout();
            }
            finally
            {
                File.SetUnixFileMode(failedDirectory, originalMode);
            }
        }

        Assert.Equal(CliExitCodes.InvalidCommand, exitCode);
        Assert.StartsWith(
            string.Format(CultureInfo.CurrentCulture, AgentCommandStrings.InitCommand_RemoveSkillCopyFailed, ".agents/skills/aspire", string.Empty),
            Assert.Single(interaction.DisplayedErrors), StringComparison.Ordinal);
        Assert.Contains(interaction.DisplayedMessages, message => message.Emoji.Equals(KnownEmojis.FileFolder) &&
            message.Message == AgentCommandStrings.InitCommand_RemovedSkillCopy);
        Assert.False(Directory.Exists(removableDirectory));
        Assert.Equal(skill, await File.ReadAllTextAsync(failedSkillPath));
        Assert.Equal([failedDirectory], LocalAspireSkills.Find(context.Project, context.Project, context.Home, TestContext.Current.CancellationToken)
            .Select(copy => copy.Directory));
    }

    [Theory]
    [InlineData(nameof(AgentConfigurationScope.Project))]
    [InlineData(nameof(AgentConfigurationScope.Global))]
    public async Task Mcp_InvalidOpenCodeNativeContainer_DoesNotStopIndependentClients(string scopeName)
    {
        using var context = new AgentConfigurationTestContext(outputHelper);
        var scope = Enum.Parse<AgentConfigurationScope>(scopeName);
        var path = context.OpenCode.GetMcpConfigPath(scope, context.Project);
        const string original = """{"mcp":{"servers":null}}""";
        await AgentConfigurationTestContext.WriteAsync(path, original);
        var interaction = new TestInteractionService();
        var hooks = new TestTelemetryHookConfigurator();
        var services = context.CreateServiceCollection(outputHelper, options =>
        {
            options.InteractionServiceFactory = _ => interaction;
            options.TelemetryHookConfiguratorFactory = _ => hooks;
        });
        using var provider = services.BuildServiceProvider();

        var result = provider.GetRequiredService<RootCommand>().Parse(
            $"agent init --agents opencode,copilot --scope {scope} --skills none --mcp");

        Assert.Equal(CliExitCodes.InvalidCommand, await result.InvokeAsync().DefaultTimeout());
        Assert.Equal(original, await File.ReadAllTextAsync(path));
        Assert.True(File.Exists(context.Copilot.GetMcpConfigPath(scope, context.Project)));
        Assert.Equal([CopilotAgentClient.ClientId], hooks.SelectedClientIds);
        Assert.Equal(string.Format(CultureInfo.CurrentCulture,
            AgentCommandStrings.McpServerContainerMustBeJsonObject, "mcp.servers", path), Assert.Single(interaction.DisplayedErrors));
    }

    [Theory]
    [InlineData("copilot", "{broken")]
    [InlineData("claude", "{broken")]
    [InlineData("opencode", """{"skills":[true],"mcp":{"servers":{}}}""")]
    public async Task Remote_FailedRegistration_StillConfiguresIndependentlyRequestedMcp(string clientId, string malformed)
    {
        using var context = new AgentConfigurationTestContext(outputHelper);
        var client = context.Clients.Single(client => string.Equals(client.Id, clientId, StringComparisons.AgentClientId));
        var integrationPath = client.GetIntegrationConfigPath(AgentConfigurationScope.Project, context.Project);
        await AgentConfigurationTestContext.WriteAsync(integrationPath, malformed);
        var interaction = new TestInteractionService();
        var services = context.CreateServiceCollection(outputHelper, options =>
        {
            options.InteractionServiceFactory = _ => interaction;
            options.TelemetryHookConfiguratorFactory = _ => new TestTelemetryHookConfigurator();
        });
        using var provider = services.BuildServiceProvider();

        var clients = clientId == "opencode" ? "opencode,copilot" : clientId;
        var result = provider.GetRequiredService<RootCommand>().Parse(
            $"agent init --agents {clients} --scope project --skills aspire --mcp");

        Assert.Equal(CliExitCodes.InvalidCommand, await result.InvokeAsync().DefaultTimeout());
        Assert.Single(interaction.DisplayedErrors);
        var config = JsonNode.Parse(await File.ReadAllTextAsync(
            client.GetMcpConfigPath(AgentConfigurationScope.Project, context.Project)))!;
        if (clientId == "opencode")
        {
            Assert.True(File.Exists(context.Copilot.GetIntegrationConfigPath(AgentConfigurationScope.Project, context.Project)));
            Assert.True(File.Exists(context.Copilot.GetMcpConfigPath(AgentConfigurationScope.Project, context.Project)));
            Assert.Equal([true], config["skills"]!.AsArray().Select(value => (bool)value!));
            var server = config["mcp"]!["servers"]!["aspire"]!;
            Assert.Equal(["aspire", "agent", "mcp"], server["command"]!.AsArray().Select(value => (string)value!));
            Assert.False((bool)server["disabled"]!);
            Assert.Equal(["servers"], config["mcp"]!.AsObject().Select(property => property.Key));
        }
        else
        {
            Assert.Equal(malformed, await File.ReadAllTextAsync(integrationPath));
            var server = config["mcpServers"]!["aspire"]!;
            Assert.Equal("aspire", (string?)server["command"]);
            Assert.Equal(["agent", "mcp"], server["args"]!.AsArray().Select(value => (string?)value));
        }
        Assert.Empty(context.Home.EnumerateFileSystemInfos());
    }

}
