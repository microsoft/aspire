// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Xml.Linq;
using Aspire.Cli.Agents;
using Aspire.Cli.Agents.AspireSkills;
using Aspire.Cli.Agents.ClaudeCode;
using Aspire.Cli.Bundles;
using Aspire.Cli.Utils;
using Aspire.Cli.Commands;
using RootCommand = Aspire.Cli.Commands.RootCommand;
using Aspire.Cli.Configuration;
using Aspire.Cli.Diagnostics;
using Aspire.Cli.Interaction;
using Aspire.Cli.NuGet;
using Aspire.Cli.Packaging;
using Aspire.Cli.Projects;
using Aspire.Cli.Resources;
using Aspire.Cli.Scaffolding;
using Aspire.Cli.Templating;
using Aspire.Cli.Tests.TestServices;
using Aspire.Cli.Tests.Utils;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NuGet.Configuration;
using NuGetPackage = Aspire.Shared.NuGetPackageCli;

namespace Aspire.Cli.Tests.Commands;

[Collection(LocalizedResourceMutatingTestCollection.Name)]
public class NewCommandTests(ITestOutputHelper outputHelper)
{
    private const string LocalizedNoneTestFramework = "<localized None>";

    [Fact]
    public async Task NewCommandWithHelpArgumentReturnsZero()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CreateServiceCollection(workspace);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("new --help");

        var exitCode = await result.InvokeAsync().DefaultTimeout();
        Assert.Equal(CliExitCodes.Success, exitCode);
    }

    [Fact]
    public async Task NewCommand_ReportsAmbientFeedRefusalAsProjectCreationFailure()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        const string source = "https://selected.example/v3/index.json";
        var configPath = Path.Combine(workspace.Path, "nuget.config");
        const string original = """
            <configuration>
              <packageSources><clear /><add key="company" value="https://selected.example/v3/index.json" /></packageSources>
              <packageSourceMapping><packageSource key="company"><package pattern="Private.*" /></packageSource></packageSourceMapping>
            </configuration>
            """;
        await File.WriteAllTextAsync(configPath, original);
        using var provider = CreateServiceCollection(workspace, options =>
        {
            options.InteractionServiceFactory = _ => new TestInteractionService();
        }).BuildServiceProvider();
        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse(
            $"new {KnownTemplateId.CSharpEmptyAppHost} --language csharp --name TemplateOut --output ./TemplateOut --source {source} --version 13.4.0 --localhost-tld false");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.FailedToCreateNewProject, exitCode);
        var interaction = Assert.IsType<TestInteractionService>(provider.GetRequiredService<IInteractionService>());
        Assert.Equal([string.Format(CultureInfo.CurrentCulture,
            UpdateCommandStrings.ChannelFeedAlreadyConfiguredFormat,
            Path.Combine(workspace.Path, "TemplateOut", "nuget.config"), "company")], interaction.DisplayedErrors);
        Assert.Equal(original, await File.ReadAllTextAsync(configPath));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(workspace.Path, "TemplateOut")));
    }

    [Fact]
    public void NewCommandWithPolyglotEnabled_ExposesTemplateSubcommands()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CreateServiceCollection(workspace, options =>
        {
            options.FeatureFlagsFactory = _ =>
            {
                var features = new TestFeatures();
                features.SetFeature(KnownFeatures.ExperimentalPolyglotJava, true);
                features.SetFeature(KnownFeatures.ExperimentalPolyglotPython, true);
                features.SetFeature(KnownFeatures.ExperimentalPolyglotRust, true);
                return features;
            };

        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<NewCommand>();
        Assert.NotEmpty(command.Subcommands);
        Assert.Contains(command.Subcommands, subcommand => subcommand.Name == KnownTemplateId.CSharpEmptyAppHost && subcommand.Description == "Empty AppHost (Choose language...)");
        Assert.Contains(command.Subcommands, subcommand => subcommand.Name == KnownTemplateId.TypeScriptEmptyAppHost && subcommand.Description == "Empty (TypeScript AppHost)");
        Assert.Contains(command.Subcommands, subcommand => subcommand.Name == KnownTemplateId.PythonEmptyAppHost && subcommand.Description == "Empty (Python AppHost)");
        Assert.Contains(command.Subcommands, subcommand => subcommand.Name == KnownTemplateId.JavaEmptyAppHost && subcommand.Description == "Empty (Java AppHost)");
        Assert.Contains(command.Subcommands, subcommand => subcommand.Name == KnownTemplateId.GoEmptyAppHost && subcommand.Description == "Empty (Go AppHost)");
        Assert.Contains(command.Subcommands, subcommand => subcommand.Name == KnownTemplateId.RustEmptyAppHost && subcommand.Description == "Empty (Rust AppHost)");
    }

    [Fact]
    public void NewCommandWithPolyglotDisabled_ExposesTemplateSubcommands()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CreateServiceCollection(workspace);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<NewCommand>();
        Assert.NotEmpty(command.Subcommands);
        Assert.DoesNotContain(command.Options, option => option.Aliases.Contains("--language", StringComparer.OrdinalIgnoreCase));
    }

    [Fact]
    public void NewCommand_WhenIdentityChannelIsStaging_DescribesStagingChannelOption()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CreateServiceCollection(workspace, options =>
        {
            options.CliExecutionContextFactory = _ => workspace.CreateExecutionContext(identityChannel: PackageChannelNames.Staging);
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<NewCommand>();

        var channelOption = command.Options.Single(option => option.Name == "--channel");
        Assert.Equal(NewCommandStrings.ChannelOptionDescriptionWithStaging, channelOption.Description);
    }

    [Fact]
    public async Task NewCommand_CSharpEmptyTemplateUnderStagingIdentity_WritesStagingConfiguration()
    {
        const string stagingFeed = "https://example.com/staging/v3/index.json";

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        var configServices = CreateServiceCollection(workspace);
        using (var configProvider = configServices.BuildServiceProvider())
        {
            var configCommand = configProvider.GetRequiredService<RootCommand>();
            var configResult = configCommand.Parse($"config set -g overrideStagingFeed {stagingFeed}");

            var configExitCode = await configResult.InvokeAsync().DefaultTimeout();

            Assert.Equal(CliExitCodes.Success, configExitCode);
        }

        var cache = new FakeNuGetPackageCache
        {
            GetTemplatePackagesAsyncCallback = (_, _, _, _) =>
                Task.FromResult<IEnumerable<NuGetPackage>>(
                [
                    new NuGetPackage
                    {
                        Id = TemplateNuGetConfigService.TemplatesPackageName,
                        Source = stagingFeed,
                        Version = "13.4.0-preview.1.12345"
                    }
                ])
        };

        var services = CreateServiceCollection(workspace, options =>
        {
            options.CliExecutionContextFactory = _ => workspace.CreateExecutionContext(identityChannel: PackageChannelNames.Staging);
            options.NuGetPackageCacheFactory = _ => cache;
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse($"new {KnownTemplateId.CSharpEmptyAppHost} --language csharp --name TemplateOut --output ./TemplateOut --localhost-tld false");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        var outputDirectory = Path.Combine(workspace.WorkspaceRoot.FullName, "TemplateOut");
        var nugetConfigPath = Path.Combine(outputDirectory, "nuget.config");
        Assert.True(File.Exists(nugetConfigPath));

        var nugetConfig = await File.ReadAllTextAsync(nugetConfigPath);
        Assert.Contains(stagingFeed, nugetConfig);
        Assert.Null(XDocument.Load(nugetConfigPath).Root!.Element("packageSourceMapping"));

        var config = AspireConfigFile.Load(outputDirectory);
        Assert.NotNull(config);
        Assert.Equal(PackageChannelNames.Staging, config.Channel);
        Assert.Equal(VersionHelper.GetDefaultSdkVersion(), config.SdkVersion);
    }

    [Fact]
    public async Task NewCommand_CSharpEmptyTemplate_WritesAppHostSettingsWithProjectTemplateLogLevels()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CreateServiceCollection(workspace);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse($"new {KnownTemplateId.CSharpEmptyAppHost} --language csharp --name TemplateOut --output ./TemplateOut --localhost-tld false");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        // Single-file AppHosts read apphost.settings.json the same way project AppHosts read appsettings.json,
        // so it must quiet the resource server and DCP logs like the project templates do.
        var settingsPath = Path.Combine(workspace.WorkspaceRoot.FullName, "TemplateOut", "apphost.settings.json");
        Assert.True(File.Exists(settingsPath), $"Expected '{settingsPath}' to be created.");

        using var settings = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(settingsPath));
        var logLevels = settings.RootElement.GetProperty("Logging").GetProperty("LogLevel");
        Assert.Equal("Information", logLevels.GetProperty("Default").GetString());
        Assert.Equal("Warning", logLevels.GetProperty("Microsoft.AspNetCore").GetString());
        Assert.Equal("Warning", logLevels.GetProperty("Aspire.Hosting.Dcp").GetString());
    }

    [Fact]
    public async Task NewCommandInteractiveFlowSmokeTest()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CreateServiceCollection(workspace);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<NewCommand>();
        var result = command.Parse("new aspire-starter --use-redis-cache --test-framework None");

        var exitCode = await result.InvokeAsync().DefaultTimeout();
        Assert.Equal(CliExitCodes.Success, exitCode);
    }

    [Theory]
    [InlineData("None", null)]
    [InlineData(LocalizedNoneTestFramework, null)]
    [InlineData("MSTest", "MSTest")]
    public async Task NewCommandForwardsLocalizedTestFrameworkSelection(string testFramework, string? expectedTestFramework)
    {
        var originalCulture = TemplatingStrings.Culture;

        try
        {
            TemplatingStrings.Culture = CultureInfo.GetCultureInfo("es-ES");
            // Read the label from resources so OneLoc can change or reset the Spanish wording.
            if (testFramework == LocalizedNoneTestFramework)
            {
                testFramework = TemplatingStrings.None;
            }

            using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
            var runner = CreateTestRunnerWithStandardPackages();
            var services = CreateServiceCollection(workspace, options => options.DotNetCliRunnerFactory = _ => runner);
            using var provider = services.BuildServiceProvider();

            var command = provider.GetRequiredService<NewCommand>();
            // Pass tokens directly so a translated label with spaces or quotes stays one argument.
            var result = command.Parse(["new", "aspire-starter", "--use-redis-cache", "--test-framework", testFramework]);

            var exitCode = await result.InvokeAsync().DefaultTimeout();

            Assert.Equal(CliExitCodes.Success, exitCode);
            var extraArgs = Assert.IsType<string[]>(runner.LastNewProjectExtraArgs);
            var testFrameworkArgumentIndex = Array.IndexOf(extraArgs, "--test-framework");
            var forwardedTestFramework = testFrameworkArgumentIndex >= 0
                ? extraArgs[testFrameworkArgumentIndex + 1]
                : null;
            Assert.Equal(expectedTestFramework, forwardedTestFramework);
        }
        finally
        {
            TemplatingStrings.Culture = originalCulture;
        }
    }

    [CollectionDefinition(Name, DisableParallelization = true)]
    public sealed class LocalizedResourceMutatingTestCollection
    {
        public const string Name = nameof(LocalizedResourceMutatingTestCollection);
    }

    [Fact]
    // Quarantined due to flakiness. See linked issue for details.
    public async Task NewCommandDerivesProjectNameFromTemplateNameForStarterTemplate()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        string? capturedDefaultProjectName = null;
        string? capturedDefaultOutputPath = null;
        var services = CreateServiceCollection(workspace, options =>
        {
            options.NewCommandPrompterFactory = (sp) =>
            {
                var interactionService = sp.GetRequiredService<IInteractionService>();
                var prompter = new TestNewCommandPrompter(interactionService);

                prompter.PromptForProjectNameCallback = (defaultName) =>
                {
                    capturedDefaultProjectName = defaultName;
                    return "CustomName";
                };

                prompter.PromptForOutputPathCallback = (path) =>
                {
                    capturedDefaultOutputPath = path;
                    return path;
                };

                return prompter;
            };
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("new aspire-starter --use-redis-cache --test-framework None");

        var exitCode = await result.InvokeAsync().DefaultTimeout();
        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Equal("aspire-starter", capturedDefaultProjectName);
        Assert.Equal("./CustomName", capturedDefaultOutputPath);
    }

    [Fact]
    public async Task NewCommandDoesNotPromptForProjectNameIfSpecifiedOnCommandLine()
    {
        var promptedForName = false;

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CreateServiceCollection(workspace, options =>
        {
            options.NewCommandPrompterFactory = (sp) =>
            {
                var interactionService = sp.GetRequiredService<IInteractionService>();
                var prompter = new TestNewCommandPrompter(interactionService);

                prompter.PromptForProjectNameCallback = (defaultName) =>
                {
                    promptedForName = true;
                    throw new InvalidOperationException("This should not be called");
                };

                return prompter;
            };
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<NewCommand>();
        var result = command.Parse("new aspire-starter --name MyApp --output ./output --use-redis-cache --test-framework None");

        var exitCode = await result.InvokeAsync().DefaultTimeout();
        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.False(promptedForName);
    }

    [Fact]
    public async Task NewCommandDoesNotPromptForOutputPathIfSpecifiedOnCommandLine()
    {
        bool promptedForPath = false;

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CreateServiceCollection(workspace, options =>
        {
            options.NewCommandPrompterFactory = (sp) =>
            {
                var interactionService = sp.GetRequiredService<IInteractionService>();
                var prompter = new TestNewCommandPrompter(interactionService);

                prompter.PromptForOutputPathCallback = (path) =>
                {
                    promptedForPath = true;
                    throw new InvalidOperationException("This should not be called");
                };

                return prompter;
            };
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<NewCommand>();
        var result = command.Parse("new aspire-starter --output notsrc --use-redis-cache --test-framework None");

        var exitCode = await result.InvokeAsync().DefaultTimeout();
        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.False(promptedForPath);
    }

    [Fact]
    public async Task NewCommandWithChannelOptionUsesSpecifiedChannel()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        string? channelNameUsed = null;
        bool promptedForVersion = false;

        var services = CreateServiceCollection(workspace, options =>
        {
            options.NewCommandPrompterFactory = (sp) =>
            {
                var interactionService = sp.GetRequiredService<IInteractionService>();
                var prompter = new TestNewCommandPrompter(interactionService);

                prompter.PromptForTemplatesVersionCallback = (packages) =>
                {
                    promptedForVersion = true;
                    throw new InvalidOperationException("Should not prompt for version when --channel is specified");
                };

                return prompter;
            };

            options.PackagingServiceFactory = (sp) =>
            {
                var packagingService = new TestPackagingService();
                packagingService.GetChannelsAsyncCallback = (ct) =>
                {
                    var stableCache = new FakeNuGetPackageCache();
                    stableCache.GetTemplatePackagesAsyncCallback = (dir, prerelease, nugetConfig, ct) =>
                    {
                        channelNameUsed = "stable";
                        var package = new NuGetPackage { Id = "Aspire.ProjectTemplates", Source = "nuget", Version = "9.2.0" };
                        return Task.FromResult<IEnumerable<NuGetPackage>>([package]);
                    };

                    var dailyCache = new FakeNuGetPackageCache();
                    dailyCache.GetTemplatePackagesAsyncCallback = (dir, prerelease, nugetConfig, ct) =>
                    {
                        channelNameUsed = "daily";
                        var package = new NuGetPackage { Id = "Aspire.ProjectTemplates", Source = "nuget", Version = "10.0.0-dev" };
                        return Task.FromResult<IEnumerable<NuGetPackage>>([package]);
                    };

                    var stableChannel = PackageChannel.CreateExplicitChannel("stable", PackageChannelQuality.Both, [], stableCache, new TestFeatures(), NullLogger.Instance);
                    var dailyChannel = PackageChannel.CreateExplicitChannel("daily", PackageChannelQuality.Both, [], dailyCache, new TestFeatures(), NullLogger.Instance);

                    return Task.FromResult<IEnumerable<PackageChannel>>([stableChannel, dailyChannel]);
                };

                return packagingService;
            };

            options.DotNetCliRunnerFactory = (sp) =>
            {
                var runner = new TestDotNetCliRunner();
                runner.InstallTemplateAsyncCallback = (packageName, version, nugetConfigFile, nugetSource, force, invocationOptions, ct) =>
                {
                    return (0, version);
                };
                runner.NewProjectAsyncCallback = (templateName, projectName, outputPath, invocationOptions, ct) =>
                {
                    return 0;
                };
                return runner;
            };
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<NewCommand>();
        var result = command.Parse("new aspire-starter --channel stable --use-redis-cache --test-framework None");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        // Assert
        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Equal("stable", channelNameUsed); // Verify the stable channel was used
        Assert.False(promptedForVersion); // Should not prompt when --channel is specified
    }

    [Fact]
    public async Task NewCommandWithChannelOptionAutoSelectsHighestVersion()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        string? selectedVersion = null;
        bool promptedForVersion = false;

        var services = CreateServiceCollection(workspace, options =>
        {
            options.NewCommandPrompterFactory = (sp) =>
            {
                var interactionService = sp.GetRequiredService<IInteractionService>();
                var prompter = new TestNewCommandPrompter(interactionService);

                prompter.PromptForTemplatesVersionCallback = (packages) =>
                {
                    promptedForVersion = true;
                    throw new InvalidOperationException("Should not prompt for version when --channel is specified");
                };

                return prompter;
            };

            options.PackagingServiceFactory = (sp) =>
            {
                var packagingService = new TestPackagingService();
                packagingService.GetChannelsAsyncCallback = (ct) =>
                {
                    var fakeCache = new FakeNuGetPackageCache();
                    fakeCache.GetTemplatePackagesAsyncCallback = (dir, prerelease, nugetConfig, ct) =>
                    {
                        // Return multiple versions to test auto-selection of highest
                        var packages = new[]
                        {
                            new NuGetPackage { Id = "Aspire.ProjectTemplates", Source = "nuget", Version = "9.0.0" },
                            new NuGetPackage { Id = "Aspire.ProjectTemplates", Source = "nuget", Version = "9.2.0" },
                            new NuGetPackage { Id = "Aspire.ProjectTemplates", Source = "nuget", Version = "9.1.0" },
                        };
                        return Task.FromResult<IEnumerable<NuGetPackage>>(packages);
                    };

                    var stableChannel = PackageChannel.CreateExplicitChannel("stable", PackageChannelQuality.Both, [], fakeCache, new TestFeatures(), NullLogger.Instance);
                    return Task.FromResult<IEnumerable<PackageChannel>>([stableChannel]);
                };

                return packagingService;
            };

            options.DotNetCliRunnerFactory = (sp) =>
            {
                var runner = new TestDotNetCliRunner();
                runner.InstallTemplateAsyncCallback = (packageName, version, nugetConfigFile, nugetSource, force, invocationOptions, ct) =>
                {
                    selectedVersion = version;
                    return (0, version);
                };
                runner.NewProjectAsyncCallback = (templateName, projectName, outputPath, invocationOptions, ct) =>
                {
                    return 0; // Success
                };
                return runner;
            };
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<NewCommand>();
        var result = command.Parse("new aspire-starter --channel stable --use-redis-cache --test-framework None");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        // Assert
        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Equal("9.2.0", selectedVersion); // Should auto-select highest version (9.2.0)
        Assert.False(promptedForVersion); // Should not prompt when --channel is specified
    }

    [Fact]
    public async Task NewCommandWithPrChannelPrefersCurrentCliVersion()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        var cliVersion = VersionHelper.GetDefaultSdkVersion();
        string? selectedVersion = null;
        bool promptedForVersion = false;

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.NewCommandPrompterFactory = (sp) =>
            {
                var interactionService = sp.GetRequiredService<IInteractionService>();
                var prompter = new TestNewCommandPrompter(interactionService);

                prompter.PromptForTemplatesVersionCallback = (packages) =>
                {
                    promptedForVersion = true;
                    throw new InvalidOperationException("Should not prompt for version when a PR channel contains the current CLI version.");
                };

                return prompter;
            };

            options.PackagingServiceFactory = (sp) =>
            {
                var packagingService = new TestPackagingService();
                packagingService.GetChannelsAsyncCallback = (ct) =>
                {
                    var fakeCache = new FakeNuGetPackageCache();
                    fakeCache.GetTemplatePackagesAsyncCallback = (dir, prerelease, nugetConfig, ct) =>
                    {
                        var packages = new[]
                        {
                            new NuGetPackage { Id = "Aspire.ProjectTemplates", Source = "pr-hive", Version = cliVersion },
                            new NuGetPackage { Id = "Aspire.ProjectTemplates", Source = "pr-hive", Version = "99.0.0" },
                        };

                        return Task.FromResult<IEnumerable<NuGetPackage>>(packages);
                    };

                    var prChannel = PackageChannel.CreateExplicitChannel("pr-12345", PackageChannelQuality.Both, [], fakeCache, new TestFeatures(), NullLogger.Instance);
                    return Task.FromResult<IEnumerable<PackageChannel>>([prChannel]);
                };

                return packagingService;
            };

            options.DotNetCliRunnerFactory = (sp) =>
            {
                var runner = new TestDotNetCliRunner();
                runner.InstallTemplateAsyncCallback = (packageName, version, nugetConfigFile, nugetSource, force, invocationOptions, ct) =>
                {
                    selectedVersion = version;
                    return (0, version);
                };
                runner.NewProjectAsyncCallback = (templateName, projectName, outputPath, invocationOptions, ct) =>
                {
                    return 0;
                };
                return runner;
            };
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<NewCommand>();
        var result = command.Parse("new aspire-starter --channel pr-12345 --name TestApp --output ./output --use-redis-cache --test-framework None");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(0, exitCode);
        Assert.Equal(cliVersion, selectedVersion);
        Assert.False(promptedForVersion);
        var config = AspireConfigFile.Load(Path.Combine(workspace.WorkspaceRoot.FullName, "output"));
        Assert.NotNull(config);
        Assert.Equal("pr-12345", config.Channel);
        Assert.Equal(cliVersion, config.SdkVersion);
    }

    [Fact]
    // Quarantined due to flakiness. See linked issue for details.
    public async Task NewCommandDoesNotPromptForTemplateIfSpecifiedOnCommandLine()
    {
        bool promptedForTemplate = false;

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CreateServiceCollection(workspace, options =>
        {
            options.NewCommandPrompterFactory = (sp) =>
            {
                var interactionService = sp.GetRequiredService<IInteractionService>();
                var prompter = new TestNewCommandPrompter(interactionService);

                prompter.PromptForTemplateCallback = (path) =>
                {
                    promptedForTemplate = true;
                    throw new InvalidOperationException("This should not be called");
                };

                return prompter;
            };
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<NewCommand>();
        var result = command.Parse("new aspire-starter --name MyApp --output ./output --use-redis-cache --test-framework None");

        var exitCode = await result.InvokeAsync().DefaultTimeout();
        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.False(promptedForTemplate);
    }

    [Fact]
    public async Task NewCommandDoesNotPromptForTemplateVersionIfSpecifiedOnCommandLine()
    {
        bool promptedForTemplateVersion = false;

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CreateServiceCollection(workspace, options =>
        {
            options.NewCommandPrompterFactory = (sp) =>
            {
                var interactionService = sp.GetRequiredService<IInteractionService>();
                var prompter = new TestNewCommandPrompter(interactionService);

                prompter.PromptForTemplatesVersionCallback = (packages) =>
                {
                    promptedForTemplateVersion = true;
                    throw new InvalidOperationException("This should not be called");
                };

                return prompter;
            };
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<NewCommand>();
        var result = command.Parse("new aspire-starter --name MyApp --output ./output --use-redis-cache --test-framework None --version 9.2.0");

        var exitCode = await result.InvokeAsync().DefaultTimeout(TestConstants.LongTimeoutDuration);
        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.False(promptedForTemplateVersion);
    }

    [Fact]
    public async Task NewCommand_EmptyPackageList_DisplaysErrorMessage()
    {
        TestInteractionService? testInteractionService = null;

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CreateServiceCollection(workspace, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateInteractiveHostEnvironment();
            options.InteractionServiceFactory = (sp) =>
            {
                testInteractionService = new TestInteractionService();
                return testInteractionService;
            };

            options.DotNetCliRunnerFactory = (sp) =>
            {
                var runner = new TestDotNetCliRunner();
                runner.SearchPackagesAsyncCallback = (dir, query, exactMatch, prerelease, take, skip, nugetSource, useCache, options, cancellationToken) =>
                {
                    return (0, Array.Empty<NuGetPackage>());
                };
                return runner;
            };
        });

        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<NewCommand>();
        var result = command.Parse("new");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.FailedToCreateNewProject, exitCode);
        Assert.NotNull(testInteractionService);
        Assert.Contains(testInteractionService.DisplayedErrors, e => e.Contains(TemplatingStrings.NoTemplateVersionsFound));
    }

    [Fact]
    public async Task NewCommandWithExitCode73ShowsUserFriendlyError()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CreateServiceCollection(workspace, options =>
        {
            options.NewCommandPrompterFactory = (sp) =>
            {
                var interactionService = sp.GetRequiredService<IInteractionService>();
                return new TestNewCommandPrompter(interactionService);
            };

            options.DotNetCliRunnerFactory = (sp) =>
            {
                var runner = CreateTestRunnerWithStandardPackages();

                runner.InstallTemplateAsyncCallback = (packageName, version, nugetConfigFile, nugetSource, force, options, cancellationToken) =>
                {
                    return (0, version); // Success, return the template version
                };

                runner.NewProjectAsyncCallback = (templateName, name, outputPath, options, cancellationToken) =>
                {
                    return 73; // Simulate exit code 73 (directory already contains files)
                };

                return runner;
            };
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("new aspire-starter --use-redis-cache --test-framework None");

        var exitCode = await result.InvokeAsync().DefaultTimeout();
        Assert.Equal(CliExitCodes.FailedToCreateNewProject, exitCode);
    }

    private IServiceCollection CreateServiceCollection(
        TemporaryWorkspace workspace,
        Action<CliServiceCollectionTestOptions>? configure = null)
    {
        return CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.CliExecutionContextFactory = _ => workspace.CreateExecutionContext(identityChannel: PackageChannelNames.Stable);
            options.DotNetCliRunnerFactory = _ => CreateTestRunnerWithStandardPackages();
            options.NuGetClientFactory = _ => new FakeNuGetClient
            {
                GetSettingsCallback = NuGetTestHelper.CreateClient().GetSettings
            };
            configure?.Invoke(options);
        });
    }

    private static TestDotNetCliRunner CreateTestRunnerWithStandardPackages()
    {
        var runner = new TestDotNetCliRunner();
        runner.SearchPackagesAsyncCallback = (dir, query, exactMatch, prerelease, take, skip, nugetSource, useCache, options, cancellationToken) =>
        {
            var package = new NuGetPackage()
            {
                Id = "Aspire.ProjectTemplates",
                Source = "nuget",
                Version = "9.2.0"
            };

            return (0, new NuGetPackage[] { package });
        };
        return runner;
    }

    private static void AssertSourceOverrideNuGetConfig(string outputPath, string sourceOverride)
    {
        var doc = XDocument.Load(Path.Combine(outputPath, "nuget.config"));
        var packageSources = doc.Root!.Element("packageSources")!;

        var source = Assert.Single(packageSources.Elements("add"));
        Assert.Equal(sourceOverride, (string?)source.Attribute("value"));
        Assert.Null(doc.Root.Element("packageSourceMapping"));
        Assert.Equal(new[] { sourceOverride, PackageSources.NuGetOrg }.Order(StringComparer.Ordinal),
            NuGetTestHelper.GetEligiblePackageSources(outputPath, "Aspire.Hosting"));
    }

    [Fact]
    public async Task NewCommandPromptsForTemplateVersionBeforeTemplateOptions()
    {
        var operationOrder = new List<string>();

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CreateServiceCollection(workspace, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateInteractiveHostEnvironment();
            options.NewCommandPrompterFactory = (sp) =>
            {
                var interactionService = sp.GetRequiredService<IInteractionService>();
                var prompter = new TestNewCommandPrompter(interactionService);

                prompter.PromptForTemplatesVersionCallback = (packages) =>
                {
                    operationOrder.Add("TemplateVersion");
                    return packages.First();
                };

                return prompter;
            };

            options.InteractionServiceFactory = (sp) =>
            {
                var testInteractionService = new TestInteractionService();
                testInteractionService.PromptForSelectionCallback = (promptText, choices, formatter, ct) =>
                {
                    // Track template option prompts
                    if (promptText?.Contains("Redis") == true ||
                        promptText?.Contains("test framework") == true ||
                        promptText?.Contains("Create a test project") == true ||
                        promptText?.Contains("xUnit") == true)
                    {
                        operationOrder.Add("TemplateOption");
                    }

                    return choices.Cast<object>().First();
                };
                return testInteractionService;
            };
        });

        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<NewCommand>();
        var result = command.Parse("new aspire-starter --name TestApp --output ./output");

        var exitCode = await result.InvokeAsync().DefaultTimeout();
        Assert.Equal(CliExitCodes.Success, exitCode);

        // Verify that template version was prompted before template options
        Assert.Contains("TemplateVersion", operationOrder);

        // If template options were prompted, they should come after version selection
        var versionIndex = operationOrder.IndexOf("TemplateVersion");
        var optionIndex = operationOrder.IndexOf("TemplateOption");

        if (optionIndex >= 0)
        {
            Assert.True(versionIndex < optionIndex,
                $"Template version should be prompted before template options. Order: {string.Join(", ", operationOrder)}");
        }
    }

    [Fact]
    public async Task NewCommandEscapesMarkupInProjectNameAndOutputPath()
    {
        // This test validates that project names containing Spectre markup characters
        // (like '[' and ']') are properly escaped when displayed as default values in prompts.
        // This prevents crashes when the markup parser encounters malformed markup.

        var projectNameWithMarkup = "[27;5;13~";  // Example of input that could crash the markup parser
        var capturedProjectNameDefault = string.Empty;
        var capturedOutputPathDefault = string.Empty;

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CreateServiceCollection(workspace, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateInteractiveHostEnvironment();
            options.InteractionServiceFactory = _ => new TestInteractionService();
            options.NewCommandPrompterFactory = (sp) =>
            {
                var interactionService = sp.GetRequiredService<IInteractionService>();
                var prompter = new TestNewCommandPrompter(interactionService);

                // Simulate user entering a project name with markup characters
                prompter.PromptForProjectNameCallback = (defaultName) =>
                {
                    capturedProjectNameDefault = defaultName;
                    return projectNameWithMarkup;
                };

                // Capture what default value is passed for the output path
                // The path passed to this callback is the unescaped version
                prompter.PromptForOutputPathCallback = (path) =>
                {
                    capturedOutputPathDefault = path;
                    // Return a path with markup characters to verify it doesn't crash
                    return projectNameWithMarkup;
                };

                return prompter;
            };

        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse($"new aspire-starter --use-redis-cache --test-framework None");

        var exitCode = await result.InvokeAsync().DefaultTimeout();
        Assert.Equal(CliExitCodes.Success, exitCode);

        // Verify that the default output path is derived from the project name (which contains markup characters)
        var expectedPath = $"./{projectNameWithMarkup}";
        Assert.Equal(expectedPath, capturedOutputPathDefault);
    }

    [Fact]
    public async Task NewCommandWithoutTemplateCanCreateTypeScriptEmptyTemplate()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var scaffoldedLanguageId = string.Empty;
        (string Name, string Description)[]? promptedTemplates = null;

        var services = CreateServiceCollection(workspace, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateInteractiveHostEnvironment();
            options.FeatureFlagsFactory = _ =>
            {
                var features = new TestFeatures();
                features.SetFeature(KnownFeatures.ExperimentalPolyglotJava, true);
                return features;
            };
            options.InteractionServiceFactory = _ => new TestInteractionService
            {
                PromptForSelectionCallback = (promptText, choices, choiceFormatter, cancellationToken) =>
                    promptText == "Which language would you like to use?"
                        ? choices.Cast<object>().Single(choice => choiceFormatter(choice).Contains("TypeScript", StringComparison.Ordinal))
                        : choices.Cast<object>().First()
            };
            options.NewCommandPrompterFactory = (sp) =>
            {
                var interactionService = sp.GetRequiredService<IInteractionService>();
                var prompter = new TestNewCommandPrompter(interactionService);
                prompter.PromptForTemplateCallback = templates =>
                {
                    promptedTemplates = templates.Select(t => (t.Name, t.Description)).ToArray();
                    return templates.Single(t => t.Name.Equals(KnownTemplateId.CSharpEmptyAppHost, StringComparison.OrdinalIgnoreCase));
                };

                return prompter;
            };
        });

        services.AddSingleton<IScaffoldingService>(new TestScaffoldingService
        {
            ScaffoldAsyncCallback = (context, cancellationToken) =>
            {
                scaffoldedLanguageId = context.Language.LanguageId.Value;
                File.WriteAllText(Path.Combine(context.TargetDirectory.FullName, "apphost.mts"), "// test apphost");
                return Task.FromResult(true);
            }
        });

        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<NewCommand>();
        var result = command.Parse("new --name TestApp --output ./output");

        var exitCode = await result.InvokeAsync().DefaultTimeout();
        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Equal(KnownLanguageId.TypeScript, scaffoldedLanguageId);
        Assert.NotNull(promptedTemplates);
        Assert.Contains((KnownTemplateId.CSharpEmptyAppHost, "Empty AppHost (Choose language...)"), promptedTemplates);
        Assert.DoesNotContain((KnownTemplateId.TypeScriptEmptyAppHost, "Empty (TypeScript AppHost)"), promptedTemplates);
        Assert.DoesNotContain((KnownTemplateId.JavaEmptyAppHost, "Empty (Java AppHost)"), promptedTemplates);
        Assert.Contains((KnownTemplateId.TypeScriptStarter, "Starter App (Express/React, TypeScript AppHost)"), promptedTemplates);
        Assert.True(File.Exists(Path.Combine(workspace.WorkspaceRoot.FullName, "output", "apphost.mts")));
        Assert.False(File.Exists(Path.Combine(workspace.WorkspaceRoot.FullName, "output", "aspire.config.json")));
    }

    [Fact]
    public async Task NewCommandWithoutTemplateOffersGoWithoutFeatureFlags()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var scaffoldedLanguageId = string.Empty;
        (string Name, string Description)[]? promptedTemplates = null;

        var services = CreateServiceCollection(workspace, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateInteractiveHostEnvironment();
            options.InteractionServiceFactory = _ => new TestInteractionService
            {
                PromptForSelectionCallback = (promptText, choices, choiceFormatter, cancellationToken) =>
                    promptText == "Which language would you like to use?"
                        ? choices.Cast<object>().Single(choice => string.Equals(choiceFormatter(choice), KnownLanguageId.GoDisplayName, StringComparison.Ordinal))
                        : choices.Cast<object>().First()
            };
            options.NewCommandPrompterFactory = (sp) =>
            {
                var interactionService = sp.GetRequiredService<IInteractionService>();
                var prompter = new TestNewCommandPrompter(interactionService);
                prompter.PromptForTemplateCallback = templates =>
                {
                    promptedTemplates = templates.Select(t => (t.Name, t.Description)).ToArray();
                    return templates.Single(t => t.Name.Equals(KnownTemplateId.CSharpEmptyAppHost, StringComparison.OrdinalIgnoreCase));
                };

                return prompter;
            };
        });

        services.AddSingleton<IScaffoldingService>(new TestScaffoldingService
        {
            ScaffoldAsyncCallback = (context, cancellationToken) =>
            {
                scaffoldedLanguageId = context.Language.LanguageId.Value;
                File.WriteAllText(Path.Combine(context.TargetDirectory.FullName, "apphost.go"), "// test apphost");
                return Task.FromResult(true);
            }
        });

        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<NewCommand>();
        var result = command.Parse("new --name TestApp --output ./output");

        var exitCode = await result.InvokeAsync().DefaultTimeout();
        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Equal(KnownLanguageId.Go, scaffoldedLanguageId);
        Assert.NotNull(promptedTemplates);
        Assert.Contains((KnownTemplateId.GoStarter, "Starter App (Go API/React, Go AppHost)"), promptedTemplates);
        Assert.True(File.Exists(Path.Combine(workspace.WorkspaceRoot.FullName, "output", "apphost.go")));
    }

    [Fact]
    public void NewCommandTemplateSubcommandsListTechnicalNamesForNonInteractiveFlows()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CreateServiceCollection(workspace, options =>
        {
            options.FeatureFlagsFactory = _ => new TestFeatures().SetFeature(KnownFeatures.ShowAllTemplates, true);
        });

        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<NewCommand>();

        Assert.Contains(command.Subcommands, subcommand => subcommand.Name == "aspire-test");
        Assert.Contains(command.Subcommands, subcommand => subcommand.Name == KnownTemplateId.DotNetEmptyAppHost && subcommand.Description == "Empty (C# AppHost, dotnet template)");
        Assert.Contains(command.Subcommands, subcommand => subcommand.Name == KnownTemplateId.CSharpEmptyAppHost && subcommand.Description == "Empty AppHost (Choose language...)");
        Assert.Contains(command.Subcommands, subcommand => subcommand.Name == KnownTemplateId.TypeScriptEmptyAppHost && subcommand.Description == "Empty (TypeScript AppHost)");
    }

    [Fact]
    public async Task NewCommandWithoutTemplatePromptsWithSingleGenericEmptyTemplate()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        string[]? promptedTemplateDescriptions = null;

        var services = CreateServiceCollection(workspace, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateInteractiveHostEnvironment();
            options.FeatureFlagsFactory = _ =>
            {
                var features = new TestFeatures();
                features.SetFeature(KnownFeatures.ExperimentalPolyglotJava, true);
                features.SetFeature(KnownFeatures.ExperimentalPolyglotPython, true);
                features.SetFeature(KnownFeatures.ExperimentalPolyglotRust, true);
                return features;
            };
            options.InteractionServiceFactory = _ => new TestInteractionService();
            options.NewCommandPrompterFactory = (sp) =>
            {
                var interactionService = sp.GetRequiredService<IInteractionService>();
                var prompter = new TestNewCommandPrompter(interactionService);
                prompter.PromptForTemplateCallback = templates =>
                {
                    promptedTemplateDescriptions = templates
                        .Where(t => t.IsEmpty)
                        .Select(t => t.Description)
                        .ToArray();
                    return templates.Single(t => t.Name.Equals(KnownTemplateId.CSharpEmptyAppHost, StringComparison.OrdinalIgnoreCase));
                };

                return prompter;
            };
        });

        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<NewCommand>();
        var result = command.Parse("new --name TestApp --output ./output");

        var exitCode = await result.InvokeAsync().DefaultTimeout();
        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.NotNull(promptedTemplateDescriptions);
        Assert.Equal(["Empty AppHost (Choose language...)"], promptedTemplateDescriptions);
    }

    [Fact]
    public async Task NewCommandWithEmptyTemplateOmitsDisabledLanguagesFromLanguagePrompt()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        string[]? promptedLanguages = null;

        var services = CreateServiceCollection(workspace, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateInteractiveHostEnvironment();
            options.InteractionServiceFactory = _ => new TestInteractionService
            {
                PromptForSelectionCallback = (promptText, choices, choiceFormatter, cancellationToken) =>
                {
                    if (promptText == "Which language would you like to use?")
                    {
                        promptedLanguages = choices.Cast<object>()
                            .Select(choice => choiceFormatter(choice))
                            .ToArray();
                    }

                    return choices.Cast<object>().First();
                }
            };
        });

        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<NewCommand>();
        var result = command.Parse("new aspire-empty --name TestApp --output ./output");

        var exitCode = await result.InvokeAsync().DefaultTimeout();
        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.NotNull(promptedLanguages);
        Assert.Contains(KnownLanguageId.CSharpDisplayName, promptedLanguages);
        Assert.Contains("TypeScript (Node.js)", promptedLanguages);
        Assert.Contains(KnownLanguageId.GoDisplayName, promptedLanguages);
        Assert.DoesNotContain(KnownLanguageId.PythonDisplayName, promptedLanguages);
        Assert.DoesNotContain(KnownLanguageId.JavaDisplayName, promptedLanguages);
        Assert.DoesNotContain(KnownLanguageId.RustDisplayName, promptedLanguages);
    }

    [Fact]
    public async Task NewCommandWithEmptyTemplatePromptsForEnabledLanguages()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        string[]? promptedLanguages = null;
        string? scaffoldedLanguageId = null;

        var services = CreateServiceCollection(workspace, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateInteractiveHostEnvironment();
            options.FeatureFlagsFactory = _ =>
            {
                var features = new TestFeatures();
                features.SetFeature(KnownFeatures.ExperimentalPolyglotJava, true);
                features.SetFeature(KnownFeatures.ExperimentalPolyglotPython, true);
                return features;
            };
            options.InteractionServiceFactory = _ => new TestInteractionService
            {
                PromptForSelectionCallback = (promptText, choices, choiceFormatter, cancellationToken) =>
                {
                    var formattedChoices = choices.Cast<object>()
                        .Select(choice => choiceFormatter(choice))
                        .ToArray();

                    if (promptText == "Which language would you like to use?")
                    {
                        promptedLanguages = formattedChoices;
                        return choices.Cast<object>().Single(choice => string.Equals(choiceFormatter(choice), KnownLanguageId.JavaDisplayName, StringComparison.Ordinal));
                    }

                    return choices.Cast<object>().First();
                }
            };
        });

        services.AddSingleton<IScaffoldingService>(new TestScaffoldingService
        {
            ScaffoldAsyncCallback = (context, cancellationToken) =>
            {
                scaffoldedLanguageId = context.Language.LanguageId.Value;
                File.WriteAllText(Path.Combine(context.TargetDirectory.FullName, "AppHost.java"), "package aspire;");
                return Task.FromResult(true);
            }
        });

        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<NewCommand>();
        var result = command.Parse("new aspire-empty --name TestApp --output ./output");

        var exitCode = await result.InvokeAsync().DefaultTimeout();
        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Equal(KnownLanguageId.Java, scaffoldedLanguageId);
        Assert.NotNull(promptedLanguages);
        Assert.Contains(KnownLanguageId.CSharpDisplayName, promptedLanguages);
        Assert.Contains("TypeScript (Node.js)", promptedLanguages);
        Assert.Contains(KnownLanguageId.PythonDisplayName, promptedLanguages);
        Assert.Contains(KnownLanguageId.JavaDisplayName, promptedLanguages);
        Assert.Contains(KnownLanguageId.GoDisplayName, promptedLanguages);
        Assert.DoesNotContain(KnownLanguageId.RustDisplayName, promptedLanguages);
    }

    [Fact]
    public async Task NewCommandWithEmptyTemplateIgnoresConfiguredLanguage()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        File.WriteAllText(Path.Combine(workspace.WorkspaceRoot.FullName, "aspire.config.json"), """
            {
              "language": "typescript/nodejs"
            }
            """);

        var languagePrompted = false;
        string? scaffoldedLanguageId = null;

        var services = CreateServiceCollection(workspace, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateInteractiveHostEnvironment();
            options.FeatureFlagsFactory = _ =>
            {
                var features = new TestFeatures();
                features.SetFeature(KnownFeatures.ExperimentalPolyglotJava, true);
                return features;
            };
            options.InteractionServiceFactory = _ => new TestInteractionService
            {
                PromptForSelectionCallback = (promptText, choices, choiceFormatter, cancellationToken) =>
                {
                    if (promptText == "Which language would you like to use?")
                    {
                        languagePrompted = true;
                        return choices.Cast<object>().Single(choice => string.Equals(choiceFormatter(choice), KnownLanguageId.JavaDisplayName, StringComparison.Ordinal));
                    }

                    return choices.Cast<object>().First();
                }
            };
        });

        services.AddSingleton<IScaffoldingService>(new TestScaffoldingService
        {
            ScaffoldAsyncCallback = (context, cancellationToken) =>
            {
                scaffoldedLanguageId = context.Language.LanguageId.Value;
                File.WriteAllText(Path.Combine(context.TargetDirectory.FullName, "AppHost.java"), "package aspire;");
                return Task.FromResult(true);
            }
        });

        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<NewCommand>();
        var result = command.Parse("new aspire-empty --name TestApp --output ./output");

        var exitCode = await result.InvokeAsync().DefaultTimeout();
        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.True(languagePrompted);
        Assert.Equal(KnownLanguageId.Java, scaffoldedLanguageId);
    }

    [Fact]
    public async Task NewCommandWithEmptyTemplateAndUnavailableLanguagePromptShowsLanguageOption()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        string? scaffoldedLanguageId = null;
        var interaction = new TestInteractionService { SupportsSelectionPrompts = false };

        var services = CreateServiceCollection(workspace, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateInteractiveHostEnvironment();
            options.InteractionServiceFactory = _ => interaction;
        });

        services.AddSingleton<IScaffoldingService>(new TestScaffoldingService
        {
            ScaffoldAsyncCallback = (context, cancellationToken) =>
            {
                scaffoldedLanguageId = context.Language.LanguageId.Value;
                File.WriteAllText(Path.Combine(context.TargetDirectory.FullName, "apphost.mts"), "// test apphost");
                return Task.FromResult(true);
            }
        });

        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<NewCommand>();
        const string commandLine = "new aspire-empty --name TestApp --output ./output --localhost-tld false --suppress-agent-init";
        var exitCode = await command.Parse(commandLine).InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.MissingRequiredArgument, exitCode);
        Assert.Equal("Cannot show the selection prompt: Which language would you like to use?\nUse '--language <language>' or rerun in an interactive terminal with ANSI support.",
            Assert.Single(interaction.DisplayedErrors).ReplaceLineEndings("\n"));
        Assert.Null(scaffoldedLanguageId);

        var retryExitCode = await command.Parse($"{commandLine} --language typescript").InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, retryExitCode);
        Assert.Single(interaction.DisplayedErrors);
        Assert.Equal(KnownLanguageId.TypeScript, scaffoldedLanguageId);
        Assert.True(File.Exists(Path.Combine(workspace.WorkspaceRoot.FullName, "output", "apphost.mts")));
    }

    [Fact]
    public async Task NewCommandWithCSharpEmptyTemplateAndSourceOverrideUsesSourceForTemplateDiscovery()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        const string sourceOverride = "https://proxy.example/v3/index.json";
        var expectedSource = sourceOverride;

        string? discoveryAspireSource = null;
        string? discoveryFallbackSource = null;

        var cache = new FakeNuGetPackageCache
        {
            GetTemplatePackagesAsyncCallback = (_, _, nugetConfig, _) =>
            {
                Assert.NotNull(nugetConfig);

                var document = XDocument.Load(nugetConfig.FullName);
                var sourcesByKey = document.Root!
                    .Element("packageSources")!
                    .Elements("add")
                    .ToDictionary(
                        element => (string)element.Attribute("key")!,
                        element => (string)element.Attribute("value")!,
                        StringComparer.OrdinalIgnoreCase);
                var sourceMappings = document.Root!
                    .Element("packageSourceMapping")!
                    .Elements("packageSource");
                discoveryAspireSource = sourcesByKey[(string)sourceMappings
                    .Single(source => source
                        .Elements("package")
                        .Any(package => (string?)package.Attribute("pattern") == "Aspire*"))
                    .Attribute("key")!];
                discoveryFallbackSource = sourcesByKey[(string)sourceMappings
                    .Single(source => source
                        .Elements("package")
                        .Any(package => (string?)package.Attribute("pattern") == PackageMapping.AllPackages))
                    .Attribute("key")!];

                return Task.FromResult<IEnumerable<NuGetPackage>>(
                    [new NuGetPackage { Id = "Aspire.ProjectTemplates", Source = expectedSource, Version = "9.2.0" }]);
            }
        };
        var channel = PackageChannel.CreateExplicitChannel(
            PackageChannelNames.Staging,
            PackageChannelQuality.Stable,
            [
                new PackageMapping("Aspire*", "https://channel.example/v3/index.json"),
                new PackageMapping(PackageMapping.AllPackages, PackageSources.NuGetOrg)
            ],
            cache,
            new TestFeatures(),
            NullLogger.Instance);
        var services = CreateServiceCollection(workspace, options =>
        {
            options.PackagingServiceFactory = _ => new TestPackagingService
            {
                GetChannelsAsyncCallback = _ => Task.FromResult<IEnumerable<PackageChannel>>([channel])
            };
        });

        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<NewCommand>();
        var result = command.Parse($"new aspire-empty --name TestApp --output ./output --language csharp --localhost-tld false --suppress-agent-init --channel staging --source {sourceOverride}");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Equal(expectedSource, discoveryAspireSource);
        Assert.Equal(expectedSource, discoveryFallbackSource);
        AssertSourceOverrideNuGetConfig(Path.Combine(workspace.WorkspaceRoot.FullName, "output"), expectedSource);
    }

    [Fact]
    public async Task NewCommandWithCSharpEmptyTemplateAndRelativeLocalSourceOverrideDiscoversTemplatesFromResolvedDirectory()
    {
        // A local directory passed to --source is enumerated directly instead of going through
        // `dotnet package search`, which cannot see hierarchical local feeds. The relative path must
        // still be resolved against the invocation directory before it is used or persisted.
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var expectedSource = Path.Combine(workspace.WorkspaceRoot.FullName, "relative-feed");
        var nestedDirectory = Directory.CreateDirectory(Path.Combine(expectedSource, "aspire.projecttemplates", "9.2.0"));
        File.WriteAllText(Path.Combine(nestedDirectory.FullName, "Aspire.ProjectTemplates.9.2.0.nupkg"), string.Empty);

        var cache = new FakeNuGetPackageCache
        {
            GetTemplatePackagesAsyncCallback = (_, _, _, _) => throw new InvalidOperationException("Local package sources should be enumerated directly.")
        };
        var channel = PackageChannel.CreateExplicitChannel(
            PackageChannelNames.Staging,
            PackageChannelQuality.Stable,
            [
                new PackageMapping("Aspire*", "https://channel.example/v3/index.json"),
                new PackageMapping(PackageMapping.AllPackages, PackageSources.NuGetOrg)
            ],
            cache,
            new TestFeatures(),
            NullLogger.Instance);
        var services = CreateServiceCollection(workspace, options =>
        {
            options.PackagingServiceFactory = _ => new TestPackagingService
            {
                GetChannelsAsyncCallback = _ => Task.FromResult<IEnumerable<PackageChannel>>([channel])
            };
        });

        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<NewCommand>();
        var result = command.Parse("new aspire-empty --name TestApp --output ./output --language csharp --localhost-tld false --suppress-agent-init --channel staging --source relative-feed");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        AssertSourceOverrideNuGetConfig(Path.Combine(workspace.WorkspaceRoot.FullName, "output"), expectedSource);
    }

    [Theory]
    [InlineData("typescript", null, "apphost.mts")]
    [InlineData("java", "experimentalPolyglotJava", "AppHost.java")]
    [InlineData("python", "experimentalPolyglotPython", "apphost.py")]
    [InlineData("go", null, "apphost.go")]
    [InlineData("rust", "experimentalPolyglotRust", "apphost.rs")]
    public async Task NewCommandWithEmptyTemplateAndSourceOverridePersistsSourceForLaterRestore(string language, string? featureFlag, string scaffoldFileName)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var sourceOverride = Path.Combine(workspace.WorkspaceRoot.FullName, "source-feed");
        Directory.CreateDirectory(sourceOverride);
        File.WriteAllText(Path.Combine(sourceOverride, "Aspire.ProjectTemplates.9.2.0.nupkg"), string.Empty);
        string? capturedPackageSourceOverride = null;
        TestInteractionService? interactionService = null;

        var services = CreateServiceCollection(workspace, options =>
        {
            options.InteractionServiceFactory = _ => interactionService = new TestInteractionService();
            if (featureFlag is not null)
            {
                options.FeatureFlagsFactory = _ =>
                {
                    var features = new TestFeatures();
                    features.SetFeature(featureFlag, true);
                    return features;
                };
            }
        });

        services.AddSingleton<IScaffoldingService>(new TestScaffoldingService
        {
            ScaffoldAsyncCallback = (context, _) =>
            {
                Assert.NotNull(interactionService);
                var warning = Assert.Single(interactionService.DisplayedMessages,
                    message => message.Message == $"[yellow]{SharedCommandStrings.SourceTrustWarning}[/]");
                Assert.Equal(ConsoleOutput.Error, warning.ConsoleOverride);
                capturedPackageSourceOverride = context.PackageSourceOverride;
                File.WriteAllText(Path.Combine(context.TargetDirectory.FullName, scaffoldFileName), "// test apphost");
                return Task.FromResult(true);
            }
        });

        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<NewCommand>();
        var result = command.Parse($"new aspire-empty --name TestApp --output ./output --language {language} --localhost-tld false --suppress-agent-init --source \"{sourceOverride}\"");

        var exitCode = await result.InvokeAsync().DefaultTimeout();
        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Equal(sourceOverride, capturedPackageSourceOverride);
        AssertSourceOverrideNuGetConfig(Path.Combine(workspace.WorkspaceRoot.FullName, "output"), sourceOverride);
        Assert.NotNull(interactionService);
        Assert.Single(interactionService.DisplayedMessages,
            message => message.Message == $"[yellow]{SharedCommandStrings.SourceTrustWarning}[/]");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NewCommandWithCSharpEmptyTemplateAndSourceOverridePersistsSourceForLaterRestore(bool existingConfig)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var sourceOverride = Path.Combine(workspace.WorkspaceRoot.FullName, "source-feed");
        Directory.CreateDirectory(sourceOverride);
        File.WriteAllText(Path.Combine(sourceOverride, "Aspire.ProjectTemplates.9.2.0.nupkg"), string.Empty);
        if (existingConfig)
        {
            var output = workspace.CreateDirectory("output");
            await File.WriteAllTextAsync(Path.Combine(output.FullName, "nuget.config"), "<configuration />");
        }

        var services = CreateServiceCollection(workspace);

        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<NewCommand>();
        var consentOption = existingConfig ? " --allow-non-empty" : "";
        var result = command.Parse($"new aspire-empty --name TestApp --output ./output --language csharp --localhost-tld false --suppress-agent-init --source \"{sourceOverride}\"{consentOption}");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        AssertSourceOverrideNuGetConfig(Path.Combine(workspace.WorkspaceRoot.FullName, "output"), sourceOverride);
    }

    [Fact]
    public async Task NewCommandWritesAgentInstructionsBesideConfiguredAppHost()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        using var provider = CreateServiceCollection(workspace, options =>
        {
            options.CliHostEnvironmentFactory = sp => new CliHostEnvironment(sp.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>(), nonInteractive: true);
        }).BuildServiceProvider();
        var result = provider.GetRequiredService<NewCommand>().Parse(
            "new aspire-empty --name TestApp --output ./output --language csharp --localhost-tld false --agents none");

        Assert.Equal(CliExitCodes.Success, await result.InvokeAsync().DefaultTimeout());
        var newLine = Environment.NewLine;
        Assert.Equal(
            $"# Agent instructions{newLine}{newLine}{AgentInstructionsFile.CreateSection("apphost.cs", aspireSkillsPluginRegistered: false, newLine)}{newLine}",
            await File.ReadAllTextAsync(Path.Combine(workspace.WorkspaceRoot.FullName, "output", AgentInstructionsFile.FileName)));
    }

    [Fact]
    public async Task NewCommandWithSuppressAgentInit_DoesNotWriteAgentInstructions()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        using var provider = CreateServiceCollection(workspace).BuildServiceProvider();
        var result = provider.GetRequiredService<NewCommand>().Parse(
            "new aspire-empty --name TestApp --output ./output --language csharp --localhost-tld false --suppress-agent-init");

        Assert.Equal(CliExitCodes.Success, await result.InvokeAsync().DefaultTimeout());
        var outputDirectory = Path.Combine(workspace.WorkspaceRoot.FullName, "output");
        Assert.True(File.Exists(Path.Combine(outputDirectory, "aspire.config.json")));
        Assert.False(File.Exists(Path.Combine(outputDirectory, AgentInstructionsFile.FileName)));
    }

    [Theory]
    [InlineData("https://user:token@example.invalid/v3/index.json")]
    [InlineData("https://example.invalid/v3/index.json?sig=token")]
    [InlineData("https://example.invalid/v3/index.json#token")]
    public async Task NewCommandWithCredentialBearingHttpSourceFailsBeforeCreatingProject(string sourceOverride)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var scaffoldingInvoked = false;
        TestInteractionService? interactionService = null;

        var services = CreateServiceCollection(workspace, options =>
        {
            options.InteractionServiceFactory = _ => interactionService = new TestInteractionService();
        });

        services.AddSingleton<IScaffoldingService>(new TestScaffoldingService
        {
            ScaffoldAsyncCallback = (_, _) =>
            {
                scaffoldingInvoked = true;
                Directory.CreateDirectory(Path.Combine(workspace.WorkspaceRoot.FullName, "output"));
                return Task.FromResult(true);
            }
        });

        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<NewCommand>();
        var result = command.Parse($"new aspire-empty --name TestApp --output ./output --language typescript --localhost-tld false --suppress-agent-init --source {sourceOverride}");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.InvalidCommand, exitCode);
        Assert.False(scaffoldingInvoked);
        Assert.False(Directory.Exists(Path.Combine(workspace.WorkspaceRoot.FullName, "output")));
        Assert.NotNull(interactionService);
        Assert.Contains(NewCommandStrings.SourceWithCredentialsCannotBePersisted, interactionService!.DisplayedErrors);
    }

    [Fact]
    public async Task NewCommandWithMissingLocalSourceFailsBeforeCreatingProject()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var scaffoldingInvoked = false;
        TestInteractionService? interactionService = null;

        var services = CreateServiceCollection(workspace, options =>
        {
            options.InteractionServiceFactory = _ => interactionService = new TestInteractionService();
        });

        services.AddSingleton<IScaffoldingService>(new TestScaffoldingService
        {
            ScaffoldAsyncCallback = (_, _) =>
            {
                scaffoldingInvoked = true;
                return Task.FromResult(true);
            }
        });

        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<NewCommand>();
        var result = command.Parse("new aspire-empty --name TestApp --output ./output --language typescript --localhost-tld false --suppress-agent-init --source nuget.org");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        var expectedSource = Path.Combine(workspace.WorkspaceRoot.FullName, "nuget.org");
        Assert.Equal(CliExitCodes.InvalidCommand, exitCode);
        Assert.False(scaffoldingInvoked);
        Assert.False(Directory.Exists(Path.Combine(workspace.WorkspaceRoot.FullName, "output")));
        Assert.NotNull(interactionService);
        Assert.Contains(interactionService!.DisplayedErrors, error => error.Contains(expectedSource, StringComparison.Ordinal));
    }

    [Fact]
    public async Task NewCommandWithExplicitJavaEmptyTemplateCreatesJavaAppHost()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        string? scaffoldedLanguageId = null;

        var services = CreateServiceCollection(workspace, options =>
        {
            options.FeatureFlagsFactory = _ =>
            {
                var features = new TestFeatures();
                features.SetFeature(KnownFeatures.ExperimentalPolyglotJava, true);
                return features;
            };

        });

        services.AddSingleton<IScaffoldingService>(new TestScaffoldingService
        {
            ScaffoldAsyncCallback = (context, cancellationToken) =>
            {
                scaffoldedLanguageId = context.Language.LanguageId.Value;
                File.WriteAllText(Path.Combine(context.TargetDirectory.FullName, "AppHost.java"), "package aspire;");
                return Task.FromResult(true);
            }
        });

        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<NewCommand>();
        var result = command.Parse("new aspire-java-empty --name TestApp --output ./output --localhost-tld false");

        var exitCode = await result.InvokeAsync().DefaultTimeout();
        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Equal(KnownLanguageId.Java, scaffoldedLanguageId);
        Assert.True(File.Exists(Path.Combine(workspace.WorkspaceRoot.FullName, "output", "AppHost.java")));
    }

    [Fact]
    public async Task NewCommandWithExplicitPythonEmptyTemplateCreatesPythonAppHost()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        string? scaffoldedLanguageId = null;

        var services = CreateServiceCollection(workspace, options =>
        {
            options.FeatureFlagsFactory = _ =>
            {
                var features = new TestFeatures();
                features.SetFeature(KnownFeatures.ExperimentalPolyglotPython, true);
                return features;
            };
        });

        services.AddSingleton<IScaffoldingService>(new TestScaffoldingService
        {
            ScaffoldAsyncCallback = (context, cancellationToken) =>
            {
                scaffoldedLanguageId = context.Language.LanguageId.Value;
                File.WriteAllText(Path.Combine(context.TargetDirectory.FullName, "apphost.py"), "# test apphost");
                return Task.FromResult(true);
            }
        });

        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<NewCommand>();
        var result = command.Parse("new aspire-py-empty --name TestApp --output ./output --localhost-tld false");

        var exitCode = await result.InvokeAsync().DefaultTimeout();
        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Equal(KnownLanguageId.Python, scaffoldedLanguageId);
        Assert.True(File.Exists(Path.Combine(workspace.WorkspaceRoot.FullName, "output", "apphost.py")));
    }

    [Fact]
    public async Task NewCommandWithExplicitGoEmptyTemplateCreatesGoAppHost()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        string? scaffoldedLanguageId = null;

        var services = CreateServiceCollection(workspace);

        services.AddSingleton<IScaffoldingService>(new TestScaffoldingService
        {
            ScaffoldAsyncCallback = (context, cancellationToken) =>
            {
                scaffoldedLanguageId = context.Language.LanguageId.Value;
                File.WriteAllText(Path.Combine(context.TargetDirectory.FullName, "apphost.go"), "// test apphost");
                return Task.FromResult(true);
            }
        });

        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<NewCommand>();
        var result = command.Parse("new aspire-go-empty --name TestApp --output ./output --localhost-tld false");

        var exitCode = await result.InvokeAsync().DefaultTimeout();
        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Equal(KnownLanguageId.Go, scaffoldedLanguageId);
        Assert.True(File.Exists(Path.Combine(workspace.WorkspaceRoot.FullName, "output", "apphost.go")));
    }

    [Fact]
    public async Task NewCommandWithExplicitCSharpEmptyTemplateCreatesCSharpAppHost()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        var services = CreateServiceCollection(workspace);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<NewCommand>();
        var result = command.Parse("new aspire-empty --name TestApp --output ./output --localhost-tld false");

        var exitCode = await result.InvokeAsync().DefaultTimeout();
        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.True(File.Exists(Path.Combine(workspace.WorkspaceRoot.FullName, "output", "apphost.cs")));
    }

    [Fact]
    public async Task NewCommandCanRetryAfterBundleExtractionFails()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var output = workspace.CreateDirectory("output");
        var interaction = new TestInteractionService();
        var failure = new BundleExtractionException(BundleExtractionPhase.Promote, new UnauthorizedAccessException());
        var bundleService = new TestBundleService(isBundle: true)
        {
            EnsureExtractedAsyncCallback = _ => Task.FromException(failure)
        };
        var services = CreateServiceCollection(workspace, options =>
        {
            options.BundleServiceFactory = _ => bundleService;
            options.InteractionServiceFactory = _ => interaction;
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateNonInteractiveHostEnvironment();
        });
        const string args = "new aspire-empty --name TestApp --output ./output --localhost-tld false --suppress-agent-init";
        using (var provider = services.BuildServiceProvider())
        {
            var exitCode = await provider.GetRequiredService<RootCommand>().Parse(args).InvokeAsync().DefaultTimeout();
            Assert.Equal(CliExitCodes.InvalidCommand, exitCode);
            Assert.Equal(failure.Message, Assert.Single(interaction.DisplayedErrors));
            Assert.Empty(output.EnumerateFileSystemInfos());
        }

        bundleService.EnsureExtractedAsyncCallback = null;
        using var retryProvider = services.BuildServiceProvider();
        var retryExitCode = await retryProvider.GetRequiredService<RootCommand>().Parse(args).InvokeAsync().DefaultTimeout();
        Assert.Equal(CliExitCodes.Success, retryExitCode);
        Assert.True(File.Exists(Path.Combine(output.FullName, "apphost.cs")));
    }

    [Fact]
    public async Task NewCommandWaitsForBundleExtractionBeforeCreatingAppHost()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var extractionStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowExtraction = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bundleService = new TestBundleService(isBundle: true)
        {
            EnsureExtractedAsyncCallback = async cancellationToken =>
            {
                extractionStarted.SetResult();
                await allowExtraction.Task.WaitAsync(cancellationToken);
            }
        };

        var services = CreateServiceCollection(workspace, options =>
        {
            options.BundleServiceFactory = _ => bundleService;
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<NewCommand>();
        var result = command.Parse("new aspire-empty --name TestApp --output ./output --localhost-tld false --suppress-agent-init");
        var invocationTask = result.InvokeAsync();

        await extractionStarted.Task.DefaultTimeout();

        var appHostCreated = File.Exists(Path.Combine(workspace.WorkspaceRoot.FullName, "output", "apphost.cs"));
        var commandCompletedBeforeExtraction = invocationTask.IsCompleted;

        allowExtraction.SetResult();
        var exitCode = await invocationTask.DefaultTimeout();

        Assert.False(appHostCreated);
        Assert.False(commandCompletedBeforeExtraction);
        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.True(File.Exists(Path.Combine(workspace.WorkspaceRoot.FullName, "output", "apphost.cs")));
    }

    [Theory]
    [InlineData("13.6.1", false, true)]
    [InlineData("17.0.0-preview.1.26479.11", true, true)]
    [InlineData("17.0.0-preview.1.26552.6", true, true)]
    [InlineData("17.0.0-pr.21564", true, true)]
    [InlineData("17.0.0", true, false)]
    [InlineData("17.1.0-preview.1", true, false)]
    [InlineData("17.1.0-pr.21564", true, false)]
    public async Task NewCommandCSharpTemplateUsesVersionCompatibleDirectives(string version, bool packageOnly, bool explicitBundle)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var cache = new FakeNuGetPackageCache
        {
            GetTemplatePackagesAsyncCallback = (_, _, _, _) =>
                Task.FromResult<IEnumerable<NuGetPackage>>(
                [
                    new NuGetPackage { Id = TemplateNuGetConfigService.TemplatesPackageName, Source = "nuget", Version = version }
                ])
        };
        var services = CreateServiceCollection(workspace, options => options.NuGetPackageCacheFactory = _ => cache);
        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<NewCommand>();
        var result = command.Parse($"new aspire-empty --name TestApp --output ./output --version {version} --localhost-tld false --suppress-agent-init");

        Assert.Equal(CliExitCodes.Success, await result.InvokeAsync().DefaultTimeout());
        var content = await File.ReadAllTextAsync(Path.Combine(workspace.WorkspaceRoot.FullName, "output", "apphost.cs"));
        var directives = packageOnly
            ? $"""
                #:package Aspire.Hosting.AppHost@{version}
                #:package Aspire.Hosting.Dotnet@{version}
                """
            : $"#:sdk Aspire.AppHost.Sdk@{version}";
        if (explicitBundle)
        {
            directives += "\n#:property AspireUseCliBundle=true";
        }

        var expected = $$"""
            {{directives}}

            var builder = DistributedApplication.CreateBuilder(args);

            builder.Build().Run();
            """;
        Assert.Equal(expected.ReplaceLineEndings("\n"), content.ReplaceLineEndings("\n").TrimEnd('\n'));
    }

    [Fact]
    public async Task NewCommandWithCSharpEmptyTemplateEmitsAppHostRunJsonAndAspireConfigJsonWithoutDuplicateProfiles()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        var services = CreateServiceCollection(workspace);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<NewCommand>();
        var result = command.Parse("new aspire-empty --name TestApp --output ./output --localhost-tld false --suppress-agent-init");

        var exitCode = await result.InvokeAsync().DefaultTimeout();
        Assert.Equal(CliExitCodes.Success, exitCode);

        var outputDir = Path.Combine(workspace.WorkspaceRoot.FullName, "output");
        var aspireConfigPath = Path.Combine(outputDir, "aspire.config.json");
        var appHostRunJsonPath = Path.Combine(outputDir, "apphost.run.json");

        Assert.True(File.Exists(aspireConfigPath));
        Assert.True(File.Exists(appHostRunJsonPath), "apphost.run.json must be emitted alongside aspire.config.json so dotnet run picks up matching URLs.");

        var aspireConfig = await File.ReadAllTextAsync(aspireConfigPath);
        var appHostRunJson = await File.ReadAllTextAsync(appHostRunJsonPath);

        // Launch profile shape (applicationUrl / commandName / environmentVariables) must live in
        // apphost.run.json so that `dotnet run apphost.cs` and the C# Dev Kit can pick it up.
        Assert.Contains("://localhost:", appHostRunJson);
        Assert.Contains("\"commandName\": \"Project\"", appHostRunJson);

        // aspire.config.json must NOT carry a duplicated `profiles` block — that content belongs to
        // apphost.run.json only. See https://github.com/microsoft/aspire/issues/17660.
        AssertAspireConfigHasNoProfiles(aspireConfig);
    }

    [Fact]
    public async Task NewCommandWithCSharpEmptyTemplateAndLocalhostTldEmitsAppHostRunJsonWithDevLocalhostUrls()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        var services = CreateServiceCollection(workspace);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<NewCommand>();
        var result = command.Parse("new aspire-empty --name TestApp --output ./output --localhost-tld --suppress-agent-init");

        var exitCode = await result.InvokeAsync().DefaultTimeout();
        Assert.Equal(CliExitCodes.Success, exitCode);

        var outputDir = Path.Combine(workspace.WorkspaceRoot.FullName, "output");
        var aspireConfigPath = Path.Combine(outputDir, "aspire.config.json");
        var appHostRunJsonPath = Path.Combine(outputDir, "apphost.run.json");

        Assert.True(File.Exists(aspireConfigPath));
        Assert.True(File.Exists(appHostRunJsonPath), "apphost.run.json must be emitted alongside aspire.config.json so dotnet run picks up matching URLs.");

        var aspireConfig = await File.ReadAllTextAsync(aspireConfigPath);
        var appHostRunJson = await File.ReadAllTextAsync(appHostRunJsonPath);

        Assert.Contains("testapp.dev.localhost", appHostRunJson);
        Assert.DoesNotContain("://localhost", appHostRunJson);

        // aspire.config.json must NOT carry a duplicated `profiles` block — that content belongs to
        // apphost.run.json only. See https://github.com/microsoft/aspire/issues/17660.
        AssertAspireConfigHasNoProfiles(aspireConfig);
    }

    private static void AssertAspireConfigHasNoProfiles(string aspireConfigJson)
    {
        using var aspireDoc = System.Text.Json.JsonDocument.Parse(aspireConfigJson);
        Assert.False(
            aspireDoc.RootElement.TryGetProperty("profiles", out _),
            "aspire.config.json must not contain a 'profiles' block for the empty C# template; profiles live in apphost.run.json.");

        // Pin the expected minimal shape: aspire.config.json for the C# Empty template should only
        // identify the AppHost file. See https://github.com/microsoft/aspire/issues/17660.
        Assert.True(aspireDoc.RootElement.TryGetProperty("appHost", out var appHost), "aspire.config.json is missing the required 'appHost' object.");
        Assert.True(appHost.TryGetProperty("path", out var path), "aspire.config.json#appHost is missing the 'path' property.");
        Assert.Equal("apphost.cs", path.GetString());
    }

    [Fact]
    public async Task NewCommandWithEmptyTemplateAndCSharpPromptsForLocalhostTldAndUsesConfirmation()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var localhostPrompted = false;

        var services = CreateServiceCollection(workspace, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateInteractiveHostEnvironment();

            options.InteractionServiceFactory = _ => new TestInteractionService
            {
                ConfirmCallback = (promptText, defaultValue) =>
                {
                    if (string.Equals(promptText, TemplatingStrings.UseLocalhostTld_Prompt, StringComparison.Ordinal))
                    {
                        localhostPrompted = true;
                        Assert.False(defaultValue);
                        return true;
                    }

                    return false;
                }
            };
            options.NewCommandPrompterFactory = (sp) =>
            {
                var interactionService = sp.GetRequiredService<IInteractionService>();
                var prompter = new TestNewCommandPrompter(interactionService);
                prompter.PromptForTemplateCallback = templates =>
                    templates.Single(t => t.Name.Equals("aspire-empty", StringComparison.OrdinalIgnoreCase));

                return prompter;
            };
        });

        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<NewCommand>();
        var result = command.Parse("new aspire-empty --name TestApp --output ./output");

        var exitCode = await result.InvokeAsync().DefaultTimeout();
        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.True(localhostPrompted);

        var outputRoot = Path.Combine(workspace.WorkspaceRoot.FullName, "output");

        var aspireConfigPath = Path.Combine(outputRoot, "aspire.config.json");
        Assert.True(File.Exists(aspireConfigPath));
        var aspireConfig = await File.ReadAllTextAsync(aspireConfigPath);
        // aspire.config.json must NOT contain the localhost-TLD URLs — those belong in
        // apphost.run.json. See https://github.com/microsoft/aspire/issues/17660.
        Assert.DoesNotContain("testapp.dev.localhost", aspireConfig);

        var appHostRunJsonPath = Path.Combine(outputRoot, "apphost.run.json");
        Assert.True(File.Exists(appHostRunJsonPath));
        var appHostRunJson = await File.ReadAllTextAsync(appHostRunJsonPath);
        Assert.Contains("testapp.dev.localhost", appHostRunJson);
        Assert.DoesNotContain("://localhost", appHostRunJson);
    }

    [Fact]
    public async Task NewCommandWithTypeScriptEmptyTemplateUsesScaffolding()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var scaffoldingInvoked = false;

        var services = CreateServiceCollection(workspace);

        services.AddSingleton<IScaffoldingService>(new TestScaffoldingService
        {
            ScaffoldAsyncCallback = (context, cancellationToken) =>
            {
                scaffoldingInvoked = true;
                return Task.FromResult(true);
            }
        });

        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("new aspire-ts-empty --name TestApp --output ./output --localhost-tld false");

        var exitCode = await result.InvokeAsync().DefaultTimeout();
        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.True(scaffoldingInvoked);
    }

    [Fact]
    public async Task NewCommandWithTypeScriptEmptyTemplatePassesResolvedVersionAndChannelToScaffolding()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        string? scaffoldSdkVersion = null;
        string? scaffoldChannel = null;

        var services = CreateServiceCollection(workspace, options =>
        {
            options.PackagingServiceFactory = (sp) =>
            {
                var packagingService = new TestPackagingService();
                packagingService.GetChannelsAsyncCallback = (ct) =>
                {
                    var stableCache = new FakeNuGetPackageCache();
                    stableCache.GetTemplatePackagesAsyncCallback = (dir, prerelease, nugetConfig, ct) =>
                    {
                        var package = new NuGetPackage { Id = "Aspire.ProjectTemplates", Source = "nuget", Version = "9.2.0" };
                        return Task.FromResult<IEnumerable<NuGetPackage>>([package]);
                    };

                    var stableChannel = PackageChannel.CreateExplicitChannel("stable", PackageChannelQuality.Both, [], stableCache, new TestFeatures(), NullLogger.Instance);
                    return Task.FromResult<IEnumerable<PackageChannel>>([stableChannel]);
                };

                return packagingService;
            };
        });

        services.AddSingleton<IScaffoldingService>(new TestScaffoldingService
        {
            ScaffoldAsyncCallback = (context, cancellationToken) =>
            {
                scaffoldSdkVersion = context.SdkVersion;
                scaffoldChannel = context.Channel;
                return Task.FromResult(true);
            }
        });

        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("new aspire-ts-empty --name TestApp --output ./output --channel stable --localhost-tld false");

        var exitCode = await result.InvokeAsync().DefaultTimeout();
        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Equal("9.2.0", scaffoldSdkVersion);
        Assert.Equal("stable", scaffoldChannel);
    }

    [Fact]
    public async Task NewCommandWithEmptyTemplateNormalizesDefaultOutputPath()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        string? capturedTargetDirectory = null;

        var services = CreateServiceCollection(workspace, options =>
        {
            options.NewCommandPrompterFactory = (sp) =>
            {
                var interactionService = sp.GetRequiredService<IInteractionService>();
                var prompter = new TestNewCommandPrompter(interactionService);

                // Accept the default path from the prompt
                prompter.PromptForOutputPathCallback = (path) => path;

                return prompter;
            };

        });

        services.AddSingleton<IScaffoldingService>(new TestScaffoldingService
        {
            ScaffoldAsyncCallback = (context, cancellationToken) =>
            {
                capturedTargetDirectory = context.TargetDirectory.FullName;
                return Task.FromResult(true);
            }
        });

        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<RootCommand>();
        // Do not pass --output so the default project-name path is used via the prompter
        var result = command.Parse("new aspire-ts-empty --name TestApp --localhost-tld false");

        var exitCode = await result.InvokeAsync().DefaultTimeout();
        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.NotNull(capturedTargetDirectory);

        // The output path should be properly normalized without "./" segments
        Assert.DoesNotContain("./", capturedTargetDirectory);
        Assert.DoesNotContain(".\\", capturedTargetDirectory);

        var expectedPath = Path.Combine(workspace.WorkspaceRoot.FullName, "TestApp");
        Assert.Equal(expectedPath, capturedTargetDirectory);
    }

    [Fact]
    public async Task NewCommandWithEmptyTemplateAndTypeScriptPromptsForLocalhostTldAndUsesConfirmation()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var scaffoldingInvoked = false;
        var localhostPrompted = false;

        var services = CreateServiceCollection(workspace, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateInteractiveHostEnvironment();

            options.InteractionServiceFactory = _ => new TestInteractionService
            {
                ConfirmCallback = (promptText, defaultValue) =>
                {
                    if (string.Equals(promptText, TemplatingStrings.UseLocalhostTld_Prompt, StringComparison.Ordinal))
                    {
                        localhostPrompted = true;
                        Assert.False(defaultValue);
                        return true;
                    }

                    return false;
                }
            };
            options.NewCommandPrompterFactory = (sp) =>
            {
                var interactionService = sp.GetRequiredService<IInteractionService>();
                var prompter = new TestNewCommandPrompter(interactionService);
                prompter.PromptForTemplateCallback = templates =>
                    templates.Single(t => t.Name.Equals("aspire-ts-empty", StringComparison.OrdinalIgnoreCase));

                return prompter;
            };
        });

        services.AddSingleton<IScaffoldingService>(new TestScaffoldingService
        {
            ScaffoldAsyncCallback = async (context, cancellationToken) =>
            {
                scaffoldingInvoked = true;
                await File.WriteAllTextAsync(Path.Combine(context.TargetDirectory.FullName, "aspire.config.json"), """
                    {
                      "appHost": {
                        "path": "apphost.mts",
                        "language": "typescript/nodejs"
                      },
                      "profiles": {
                        "https": {
                          "applicationUrl": "https://localhost:1234;http://localhost:5678",
                          "environmentVariables": {
                            "ASPIRE_DASHBOARD_OTLP_ENDPOINT_URL": "https://localhost:8765",
                            "ASPIRE_RESOURCE_SERVICE_ENDPOINT_URL": "https://localhost:4321"
                          }
                        }
                      }
                    }
                    """, cancellationToken);
                return true;
            }
        });

        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<NewCommand>();
        var result = command.Parse("new aspire-ts-empty --name TestApp --output ./output");

        var exitCode = await result.InvokeAsync().DefaultTimeout();
        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.True(scaffoldingInvoked);
        Assert.True(localhostPrompted);

        var configPath = Path.Combine(workspace.WorkspaceRoot.FullName, "output", "aspire.config.json");
        var configContent = await File.ReadAllTextAsync(configPath);
        Assert.Contains("testapp.dev.localhost", configContent);
        Assert.DoesNotContain("://localhost", configContent);
    }

    [Fact]
    public async Task NewCommandWithTypeScriptStarterGeneratesSdkArtifacts()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        var buildAndGenerateCalled = false;
        string? channelSeenByProject = null;
        string? sdkVersionSeenByProject = null;

        var services = CreateServiceCollection(workspace, options =>
        {
            options.DotNetCliRunnerFactory = _ => new TestDotNetCliRunner
            {
                SearchPackagesAsyncCallback = (dir, query, exactMatch, prerelease, take, skip, nugetSource, useCache, runnerOptions, cancellationToken) =>
                {
                    var package = new NuGetPackage
                    {
                        Id = "Aspire.ProjectTemplates",
                        Source = "nuget",
                        Version = "9.2.0"
                    };

                    return (0, new NuGetPackage[] { package });
                }
            };

            options.PackagingServiceFactory = _ => new TestPackagingService
            {
                GetChannelsAsyncCallback = cancellationToken =>
                {
                    var dailyCache = new FakeNuGetPackageCache
                    {
                        GetTemplatePackagesAsyncCallback = (dir, prerelease, nugetConfig, ct) =>
                        {
                            var package = new NuGetPackage
                            {
                                Id = "Aspire.ProjectTemplates",
                                Source = "nuget",
                                Version = "9.2.0"
                            };

                            return Task.FromResult<IEnumerable<NuGetPackage>>([package]);
                        }
                    };

                    var dailyChannel = PackageChannel.CreateExplicitChannel("daily", PackageChannelQuality.Both, [], dailyCache, new TestFeatures(), NullLogger.Instance);
                    return Task.FromResult<IEnumerable<PackageChannel>>([dailyChannel]);
                }
            };
        });

        services.AddSingleton<IAppHostProjectFactory>(new TestTypeScriptStarterProjectFactory((directory, cancellationToken, _) =>
        {
            buildAndGenerateCalled = true;
            var config = AspireConfigFile.Load(directory.FullName);
            channelSeenByProject = config?.Channel;
            sdkVersionSeenByProject = config?.SdkVersion;

            var modulesDir = Directory.CreateDirectory(Path.Combine(directory.FullName, LanguageInfo.GeneratedFolderName));
            File.WriteAllText(Path.Combine(modulesDir.FullName, "aspire.mts"), "// generated sdk");

            return Task.FromResult(true);
        }));

        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("new aspire-ts-starter --name TestApp --output ./output --channel daily --localhost-tld false");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.True(buildAndGenerateCalled);
        Assert.Equal("daily", channelSeenByProject);
        Assert.Equal(VersionHelper.GetDefaultSdkVersion(), sdkVersionSeenByProject);
        Assert.True(File.Exists(Path.Combine(workspace.WorkspaceRoot.FullName, "output", LanguageInfo.GeneratedFolderName, "aspire.mts")));
    }

    [Fact]
    public async Task NewCommandWithTypeScriptStarterReturnsFailedToBuildArtifactsWhenSdkGenerationFails()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        var interactionService = new TestInteractionService();

        var services = CreateServiceCollection(workspace, options =>
        {
            options.DotNetCliRunnerFactory = _ => new TestDotNetCliRunner
            {
                SearchPackagesAsyncCallback = (dir, query, exactMatch, prerelease, take, skip, nugetSource, useCache, runnerOptions, cancellationToken) =>
                {
                    var package = new NuGetPackage
                    {
                        Id = "Aspire.ProjectTemplates",
                        Source = "nuget",
                        Version = "9.2.0"
                    };

                    return (0, new NuGetPackage[] { package });
                }
            };

            options.PackagingServiceFactory = _ => new TestPackagingService
            {
                GetChannelsAsyncCallback = cancellationToken =>
                {
                    var dailyCache = new FakeNuGetPackageCache
                    {
                        GetTemplatePackagesAsyncCallback = (dir, prerelease, nugetConfig, ct) =>
                        {
                            var package = new NuGetPackage
                            {
                                Id = "Aspire.ProjectTemplates",
                                Source = "nuget",
                                Version = "9.2.0"
                            };

                            return Task.FromResult<IEnumerable<NuGetPackage>>([package]);
                        }
                    };

                    var dailyChannel = PackageChannel.CreateExplicitChannel("daily", PackageChannelQuality.Both, [], dailyCache, new TestFeatures(), NullLogger.Instance);
                    return Task.FromResult<IEnumerable<PackageChannel>>([dailyChannel]);
                }
            };
        });

        services.AddSingleton<IInteractionService>(interactionService);
        services.AddSingleton<IAppHostProjectFactory>(new TestTypeScriptStarterProjectFactory((directory, cancellationToken, _) => Task.FromResult(false)));

        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("new aspire-ts-starter --name TestApp --output ./output --channel daily --localhost-tld false");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.FailedToBuildArtifacts, exitCode);
        Assert.Collection(interactionService.DisplayedErrors,
            error => Assert.Equal("Automatic 'aspire restore' failed for the new TypeScript starter project. Run 'aspire restore' in the project directory for more details.", error));
    }

    [Fact]
    public async Task NewCommandWithTypeScriptStarterAndSourceOverridePersistsSourceAndPlumbsOverride()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var sourceOverride = Path.Combine(workspace.WorkspaceRoot.FullName, "source-feed");
        Directory.CreateDirectory(sourceOverride);
        // A local --source directory is enumerated directly rather than searched, so the template
        // package has to exist on disk for version resolution to succeed.
        File.WriteAllText(Path.Combine(sourceOverride, "Aspire.ProjectTemplates.9.2.0.nupkg"), string.Empty);
        var services = CreateServiceCollection(workspace, options =>
        {
            options.DotNetCliRunnerFactory = _ => new TestDotNetCliRunner
            {
                SearchPackagesAsyncCallback = (dir, query, exactMatch, prerelease, take, skip, nugetSource, useCache, runnerOptions, cancellationToken) =>
                {
                    var package = new NuGetPackage { Id = "Aspire.ProjectTemplates", Source = "nuget", Version = "9.2.0" };
                    return (0, new NuGetPackage[] { package });
                }
            };

            options.PackagingServiceFactory = _ => new TestPackagingService
            {
                GetChannelsAsyncCallback = cancellationToken =>
                {
                    var dailyCache = new FakeNuGetPackageCache
                    {
                        GetTemplatePackagesAsyncCallback = (dir, prerelease, nugetConfig, ct) =>
                        {
                            var package = new NuGetPackage { Id = "Aspire.ProjectTemplates", Source = "nuget", Version = "9.2.0" };
                            return Task.FromResult<IEnumerable<NuGetPackage>>([package]);
                        }
                    };
                    var dailyChannel = PackageChannel.CreateExplicitChannel("daily", PackageChannelQuality.Both, [], dailyCache, new TestFeatures(), NullLogger.Instance);
                    return Task.FromResult<IEnumerable<PackageChannel>>([dailyChannel]);
                }
            };
        });

        var projectFactory = new TestTypeScriptStarterProjectFactory((directory, cancellationToken, _) =>
        {
            var modulesDir = Directory.CreateDirectory(Path.Combine(directory.FullName, ".aspire", "modules"));
            File.WriteAllText(Path.Combine(modulesDir.FullName, "aspire.ts"), "// generated sdk");
            return Task.FromResult(true);
        });
        services.AddSingleton<IAppHostProjectFactory>(projectFactory);

        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse($"new aspire-ts-starter --name TestApp --output ./output --channel daily --localhost-tld false --source \"{sourceOverride}\"");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Equal(sourceOverride, projectFactory.Project.LastPackageSourceOverride);
        AssertSourceOverrideNuGetConfig(Path.Combine(workspace.WorkspaceRoot.FullName, "output"), sourceOverride);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NewCommandWithDotNetTemplateAndSourceOverridePersistsSourceForLaterRestore(bool existingConfig)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        const string sourceOverride = "https://proxy.example/v3/index.json";
        if (existingConfig)
        {
            var output = workspace.CreateDirectory("output");
            await File.WriteAllTextAsync(Path.Combine(output.FullName, "nuget.config"), "<configuration />");
        }

        var services = CreateServiceCollection(workspace, options =>
        {
            options.NuGetClientFactory = _ => NuGetTestHelper.CreateClient();
            options.DotNetCliRunnerFactory = _ =>
            {
                var runner = new TestDotNetCliRunner
                {
                    SearchPackagesAsyncCallback = (_, _, _, _, _, _, _, _, _, _) =>
                        (0, [new NuGetPackage { Id = "Aspire.ProjectTemplates", Source = sourceOverride, Version = "9.2.0" }])
                };
                runner.InstallTemplateAsyncCallback = (packageName, version, nugetConfigFile, nugetSource, force, invocationOptions, cancellationToken) =>
                {
                    Assert.NotNull(nugetConfigFile);

                    var document = XDocument.Load(nugetConfigFile.FullName);
                    var settings = NuGetTestHelper.LoadSettings(nugetConfigFile.Directory!.FullName);
                    var installPackageSources = new PackageSourceProvider(settings)
                        .LoadPackageSources()
                        .Where(source => source.IsEnabled)
                        .Select(source => source.Source)
                        .ToArray();

                    Assert.Equal([sourceOverride], installPackageSources);
                    Assert.Null(document.Root!.Element("packageSources")?.Element("clear"));

                    return (0, version);
                };
                runner.NewProjectAsyncCallback = (templateName, projectName, outputPath, invocationOptions, cancellationToken) =>
                {
                    return 0;
                };
                return runner;
            };
        });

        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<RootCommand>();
        var consentOption = existingConfig ? " --allow-non-empty" : "";
        var result = command.Parse($"new aspire-starter --name TestApp --output ./output --source {sourceOverride} --use-redis-cache --test-framework None{consentOption}");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        AssertSourceOverrideNuGetConfig(Path.Combine(workspace.WorkspaceRoot.FullName, "output"), sourceOverride);
    }

    [Fact]
    public async Task NewCommandWithTypeScriptStarterAndSourceOverrideReportsFailedRestore()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var sourceOverride = Path.Combine(workspace.WorkspaceRoot.FullName, "source-feed");
        Directory.CreateDirectory(sourceOverride);
        // A local --source directory is enumerated directly rather than searched, so the template
        // package has to exist on disk for version resolution to succeed.
        File.WriteAllText(Path.Combine(sourceOverride, "Aspire.ProjectTemplates.9.2.0.nupkg"), string.Empty);

        TestInteractionService? interactionService = null;
        var services = CreateServiceCollection(workspace, options =>
        {
            options.InteractionServiceFactory = _ => interactionService = new TestInteractionService();
            options.DotNetCliRunnerFactory = _ => new TestDotNetCliRunner
            {
                SearchPackagesAsyncCallback = (dir, query, exactMatch, prerelease, take, skip, nugetSource, useCache, runnerOptions, cancellationToken) =>
                {
                    var package = new NuGetPackage { Id = "Aspire.ProjectTemplates", Source = "nuget", Version = "9.2.0" };
                    return (0, new NuGetPackage[] { package });
                }
            };

            options.PackagingServiceFactory = _ => new TestPackagingService
            {
                GetChannelsAsyncCallback = cancellationToken =>
                {
                    var dailyCache = new FakeNuGetPackageCache
                    {
                        GetTemplatePackagesAsyncCallback = (dir, prerelease, nugetConfig, ct) =>
                        {
                            var package = new NuGetPackage { Id = "Aspire.ProjectTemplates", Source = "nuget", Version = "9.2.0" };
                            return Task.FromResult<IEnumerable<NuGetPackage>>([package]);
                        }
                    };
                    var dailyChannel = PackageChannel.CreateExplicitChannel("daily", PackageChannelQuality.Both, [], dailyCache, new TestFeatures(), NullLogger.Instance);
                    return Task.FromResult<IEnumerable<PackageChannel>>([dailyChannel]);
                }
            };
        });

        services.AddSingleton<IAppHostProjectFactory>(new TestTypeScriptStarterProjectFactory((directory, cancellationToken, _) => Task.FromResult(false)));

        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse($"new aspire-ts-starter --name TestApp --output ./output --channel daily --localhost-tld false --source {sourceOverride}");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.FailedToBuildArtifacts, exitCode);
        Assert.NotNull(interactionService);
        Assert.Collection(interactionService!.DisplayedErrors,
            error => Assert.Equal("Automatic 'aspire restore' failed for the new TypeScript starter project. Run 'aspire restore' in the project directory for more details.", error));
    }

    [Fact]
    public async Task NewCommandNonInteractiveDoesNotPrompt()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CreateServiceCollection(workspace, options =>
        {
            // Configure non-interactive host environment
            options.CliHostEnvironmentFactory = (sp) =>
            {
                var configuration = sp.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>();
                return new CliHostEnvironment(configuration, nonInteractive: true);
            };

        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<NewCommand>();
        var result = command.Parse("new aspire-empty --name TestApp --output ./output");

        // Before the fix, this would throw InvalidOperationException with
        // "Interactive input is not supported in this environment" because
        // GetTemplates() did not pass the nonInteractive flag, causing
        // the template to try to prompt for options.
        var exitCode = await result.InvokeAsync().DefaultTimeout();
        Assert.Equal(CliExitCodes.Success, exitCode);
    }

    [Fact]
    public async Task NewCommandNonInteractive_WithAgentNone_DoesNotInstallAgentSkills()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CreateServiceCollection(workspace, options =>
        {
            options.CliHostEnvironmentFactory = (sp) =>
            {
                var configuration = sp.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>();
                return new CliHostEnvironment(configuration, nonInteractive: true);
            };
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<NewCommand>();
        var result = command.Parse("new aspire-empty --name TestApp --output ./output --agents none");

        var exitCode = await result.InvokeAsync().DefaultTimeout();
        Assert.Equal(CliExitCodes.Success, exitCode);

        var outputDir = Path.Combine(workspace.WorkspaceRoot.FullName, "output");
        var agentsDir = Path.Combine(outputDir, ".agents", "skills");
        Assert.False(Directory.Exists(agentsDir), $"Expected no agents/skills directory but found {agentsDir}");
    }

    [Fact]
    public async Task NewCommandNonInteractive_WithClient_RegistersAspireRemotely()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CreateServiceCollection(workspace, options =>
        {
            options.CliHostEnvironmentFactory = (sp) =>
            {
                var configuration = sp.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>();
                return new CliHostEnvironment(configuration, nonInteractive: true);
            };
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<NewCommand>();
        var result = command.Parse("new aspire-empty --name TestApp --output ./output --agents copilot --skills aspire");

        var exitCode = await result.InvokeAsync().DefaultTimeout();
        Assert.Equal(CliExitCodes.Success, exitCode);

        var outputDir = Path.Combine(workspace.WorkspaceRoot.FullName, "output");
        Assert.True(AspireSkillsRemoteConfiguration.HasPluginRegistration(
            [Path.Combine(outputDir, ".github", "copilot", "settings.json")], [SkillSource.BuiltIn]));
        Assert.False(Directory.Exists(Path.Combine(outputDir, ".agents", "skills")));
    }

    [Theory]
    [InlineData("", false)]
    [InlineData(" --remove-skill-copies", true)]
    [InlineData(" --remove-skill-copies=false", false)]
    public async Task NewCommandNonInteractive_RemovesSkillCopiesOnlyWhenRequested(string option, bool removed)
    {
        // This scenario creates a new output directory and exercises existing user-level copies.
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var homeDirectory = workspace.CreateDirectory("fake-home");
        var skillDirectory = Path.Combine(homeDirectory.FullName, ".agents", "skills", CommonAgentApplicators.AspireSkillName);
        Directory.CreateDirectory(skillDirectory);
        await File.WriteAllTextAsync(Path.Combine(skillDirectory, "SKILL.md"), "My customized Aspire instructions.");
        var services = CreateServiceCollection(workspace, options =>
        {
            options.CliExecutionContextFactory = _ => TestExecutionContextHelper.CreateExecutionContext(
                workspace.WorkspaceRoot, identityChannel: PackageChannelNames.Stable, homeDirectory: homeDirectory);
            options.CliHostEnvironmentFactory = (sp) =>
            {
                var configuration = sp.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>();
                return new CliHostEnvironment(configuration, nonInteractive: true);
            };
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<NewCommand>();
        var result = command.Parse($"new aspire-empty --name TestApp --output ./output --agents copilot --scope global --skills aspire{option}");

        var exitCode = await result.InvokeAsync().DefaultTimeout();
        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Equal(!removed, Directory.Exists(skillDirectory));
    }

    [Fact]
    public async Task NewCommandNonInteractiveWithoutTemplate_DisplaysErrorWithAvailableTemplates()
    {
        TestInteractionService? testInteractionService = null;
        string? availableTemplatesMessage = null;

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CreateServiceCollection(workspace, options =>
        {
            options.CliHostEnvironmentFactory = (sp) =>
            {
                var configuration = sp.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>();
                return new CliHostEnvironment(configuration, nonInteractive: true);
            };

            options.InteractionServiceFactory = (sp) =>
            {
                testInteractionService = new TestInteractionService
                {
                    DisplaySubtleMessageCallback = message => availableTemplatesMessage = message
                };
                return testInteractionService;
            };

            options.FeatureFlagsFactory = _ =>
            {
                var features = new TestFeatures();
                features.SetFeature(KnownFeatures.ExperimentalPolyglotJava, true);
                return features;
            };

        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<NewCommand>();
        var result = command.Parse("new");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.MissingRequiredArgument, exitCode);
        Assert.NotNull(testInteractionService);
        Assert.Contains(testInteractionService.DisplayedErrors,
            e => string.Equals(e, string.Format(CultureInfo.CurrentCulture, NewCommandStrings.NonInteractiveTemplateRequired, "aspire new <template>"), StringComparison.Ordinal));
        Assert.NotNull(availableTemplatesMessage);
        Assert.Contains(KnownTemplateId.TypeScriptEmptyAppHost, availableTemplatesMessage);
        Assert.Contains(KnownTemplateId.JavaEmptyAppHost, availableTemplatesMessage);
        Assert.Contains(KnownTemplateId.GoEmptyAppHost, availableTemplatesMessage);
        Assert.Contains(KnownTemplateId.GoStarter, availableTemplatesMessage);
    }

    [Fact]
    public async Task NewCommandNonInteractiveUsesDefaultNameWhenNotProvided()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        string? capturedProjectName = null;
        string? capturedOutputPath = null;

        var services = CreateServiceCollection(workspace, options =>
        {
            options.CliHostEnvironmentFactory = (sp) =>
            {
                var configuration = sp.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>();
                return new CliHostEnvironment(configuration, nonInteractive: true);
            };

            options.DotNetCliRunnerFactory = (sp) =>
            {
                var runner = CreateTestRunnerWithStandardPackages();

                runner.NewProjectAsyncCallback = (templateName, projectName, outputPath, invocationOptions, ct) =>
                {
                    capturedProjectName = projectName;
                    capturedOutputPath = outputPath;
                    return 0;
                };

                return runner;
            };
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<NewCommand>();
        // Neither --name nor --output is provided, so both use their defaults
        var result = command.Parse("new aspire-starter --use-redis-cache --test-framework None");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        // The default project name is derived from the template name
        Assert.Equal("aspire-starter", capturedProjectName);
        // The default output path is derived from the template name
        Assert.Equal(Path.Combine(workspace.WorkspaceRoot.FullName, "aspire-starter"), capturedOutputPath);
    }

    [Fact]
    public async Task NewCommandNonInteractiveWithAllOptions_Succeeds()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        string? capturedProjectName = null;
        string? capturedOutputPath = null;

        var services = CreateServiceCollection(workspace, options =>
        {
            options.AgentEnvironmentDetectorFactory = _ => new TestAgentEnvironmentDetector { DetectedEnvironments = AgentEnvironment.CopilotCli };
            options.CliHostEnvironmentFactory = (sp) =>
            {
                var configuration = sp.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>();
                return new CliHostEnvironment(configuration, nonInteractive: true);
            };

            options.DotNetCliRunnerFactory = (sp) =>
            {
                var runner = CreateTestRunnerWithStandardPackages();

                runner.NewProjectAsyncCallback = (templateName, projectName, outputPath, invocationOptions, ct) =>
                {
                    capturedProjectName = projectName;
                    capturedOutputPath = outputPath;
                    return 0;
                };

                return runner;
            };
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<NewCommand>();
        var result = command.Parse($"new aspire-starter --name MyProject --output {Path.Combine(workspace.WorkspaceRoot.FullName, "my-project")} --use-redis-cache --test-framework None");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Equal("MyProject", capturedProjectName);
        Assert.NotNull(capturedOutputPath);
        Assert.Contains("my-project", capturedOutputPath);

        Assert.True(AspireSkillsRemoteConfiguration.HasPluginRegistration(
            [Path.Combine(capturedOutputPath, ".github", "copilot", "settings.json")],
            [new SkillSource { Plugins = ["aspire"], Marketplace = "aspire-skills" }]));
        Assert.False(Directory.Exists(Path.Combine(capturedOutputPath, ".agents", "skills")));
    }

    [Fact]
    public async Task NewCommandNonInteractiveWithAllOptions_SuppressAgentInitTrue_SkipsAgentInit()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        var services = CreateServiceCollection(workspace, options =>
        {
            options.CliHostEnvironmentFactory = (sp) =>
            {
                var configuration = sp.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>();
                return new CliHostEnvironment(configuration, nonInteractive: true);
            };

            options.DotNetCliRunnerFactory = (sp) =>
            {
                var runner = CreateTestRunnerWithStandardPackages();

                runner.NewProjectAsyncCallback = (templateName, projectName, outputPath, invocationOptions, ct) =>
                {
                    return 0;
                };

                return runner;
            };
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<NewCommand>();
        var outputDir = Path.Combine(workspace.WorkspaceRoot.FullName, "output");
        var result = command.Parse($"new aspire-starter --name MyProject --output {outputDir} --use-redis-cache --test-framework None --suppress-agent-init");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        // Agent init should not have run — no skill files should exist
        var skillPath = Path.Combine(outputDir, ".agents", "skills", "aspire", "SKILL.md");
        Assert.False(File.Exists(skillPath));
    }

    [Fact]
    public async Task NewCommand_WhenCSharpTemplateApplyFails_DisplaysCreationErrorMessage()
    {
        TestInteractionService? testInteractionService = null;

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CreateServiceCollection(workspace, options =>
        {
            options.InteractionServiceFactory = (sp) =>
            {
                testInteractionService = new TestInteractionService();
                return testInteractionService;
            };

            options.NewCommandPrompterFactory = (sp) =>
            {
                var interactionService = sp.GetRequiredService<IInteractionService>();
                return new TestNewCommandPrompter(interactionService);
            };

            options.DotNetCliRunnerFactory = (sp) =>
            {
                var runner = CreateTestRunnerWithStandardPackages();

                runner.NewProjectAsyncCallback = (templateName, projectName, outputPath, invocationOptions, ct) =>
                {
                    return 1; // Simulate failure
                };

                return runner;
            };
        });

        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<NewCommand>();
        var result = command.Parse("new aspire-starter --use-redis-cache --test-framework None");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        var executionContext = provider.GetRequiredService<CliExecutionContext>();
        var expectedMessage = string.Format(CultureInfo.CurrentCulture, TemplatingStrings.ProjectCreationFailed, 1, executionContext.LogFilePath);

        Assert.NotEqual(0, exitCode);
        Assert.NotNull(testInteractionService);
        Assert.Contains(expectedMessage, testInteractionService.DisplayedErrors);
    }

    [Fact]
    public async Task NewCommand_WhenTypeScriptTemplateApplyFails_ReturnsNonZeroExitCode()
    {
        TestInteractionService? testInteractionService = null;

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CreateServiceCollection(workspace, options =>
        {
            options.InteractionServiceFactory = (sp) =>
            {
                testInteractionService = new TestInteractionService();
                return testInteractionService;
            };

        });

        services.AddSingleton<IScaffoldingService>(new TestScaffoldingService
        {
            ScaffoldAsyncCallback = (context, cancellationToken) =>
            {
                return Task.FromResult(false); // Simulate failure for TypeScript template
            }
        });

        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<NewCommand>();
        var result = command.Parse("new aspire-ts-empty --name TestApp --output ./output");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.NotEqual(0, exitCode);
        Assert.NotNull(testInteractionService);
    }

    [Fact]
    public async Task NewCommandInExtensionModeAppendsProjectNameToOutputPath()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        string? capturedOutputPath = null;

        var services = CreateServiceCollection(workspace, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateInteractiveHostEnvironment();
            options.InteractionServiceFactory = sp => new TestExtensionInteractionService(sp);
            options.ExtensionBackchannelFactory = _ => new TestExtensionBackchannel
            {
                HasCapabilityAsyncCallback = (c, _) => Task.FromResult(c is "baseline.v1"),
            };

            options.NewCommandPrompterFactory = (sp) =>
            {
                var interactionService = sp.GetRequiredService<IInteractionService>();
                var prompter = new TestNewCommandPrompter(interactionService);

                prompter.PromptForProjectNameCallback = (_) => "MyFirstApp";

                // Simulate the user picking a parent folder (not named after the project)
                prompter.PromptForOutputPathCallback = (_) =>
                    Path.Combine(workspace.WorkspaceRoot.FullName, "source");

                return prompter;
            };

            options.DotNetCliRunnerFactory = (sp) =>
            {
                var runner = CreateTestRunnerWithStandardPackages();
                runner.InstallTemplateAsyncCallback = (packageName, version, nugetConfigFile, nugetSource, force, invocationOptions, ct) =>
                {
                    return (0, version);
                };
                runner.NewProjectAsyncCallback = (templateName, projectName, outputPath, invocationOptions, ct) =>
                {
                    capturedOutputPath = outputPath;
                    return 0;
                };
                return runner;
            };
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("new aspire-starter --use-redis-cache --test-framework None --suppress-agent-init");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.NotNull(capturedOutputPath);

        // Output path should have the project name appended as a subdirectory
        var expectedPath = Path.Combine(workspace.WorkspaceRoot.FullName, "source", "MyFirstApp");
        Assert.Equal(expectedPath, capturedOutputPath);
    }

    [Fact]
    public async Task NewCommandInExtensionModeDoesNotDoubleAppendProjectName()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        string? capturedOutputPath = null;

        var services = CreateServiceCollection(workspace, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateInteractiveHostEnvironment();
            options.InteractionServiceFactory = sp => new TestExtensionInteractionService(sp);
            options.ExtensionBackchannelFactory = _ => new TestExtensionBackchannel
            {
                HasCapabilityAsyncCallback = (c, _) => Task.FromResult(c is "baseline.v1"),
            };

            options.NewCommandPrompterFactory = (sp) =>
            {
                var interactionService = sp.GetRequiredService<IInteractionService>();
                var prompter = new TestNewCommandPrompter(interactionService);

                prompter.PromptForProjectNameCallback = (_) => "MyFirstApp";

                // Simulate the user picking a folder already named after the project
                prompter.PromptForOutputPathCallback = (_) =>
                    Path.Combine(workspace.WorkspaceRoot.FullName, "source", "MyFirstApp");

                return prompter;
            };

            options.DotNetCliRunnerFactory = (sp) =>
            {
                var runner = CreateTestRunnerWithStandardPackages();
                runner.InstallTemplateAsyncCallback = (packageName, version, nugetConfigFile, nugetSource, force, invocationOptions, ct) =>
                {
                    return (0, version);
                };
                runner.NewProjectAsyncCallback = (templateName, projectName, outputPath, invocationOptions, ct) =>
                {
                    capturedOutputPath = outputPath;
                    return 0;
                };
                return runner;
            };
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("new aspire-starter --use-redis-cache --test-framework None --suppress-agent-init");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.NotNull(capturedOutputPath);

        // Output path should NOT have the project name double-appended
        var expectedPath = Path.Combine(workspace.WorkspaceRoot.FullName, "source", "MyFirstApp");
        Assert.Equal(expectedPath, capturedOutputPath);
    }

    [Fact]
    public async Task NewCommandInConsoleModeDoesNotAppendProjectName()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        string? capturedOutputPath = null;

        var services = CreateServiceCollection(workspace, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateInteractiveHostEnvironment();
            // Use TestInteractionService (not ExtensionInteractionService) to stay in console/non-extension mode
            options.InteractionServiceFactory = _ => new TestInteractionService();
            // Default InteractionServiceFactory creates ConsoleInteractionService (not extension mode)

            options.NewCommandPrompterFactory = (sp) =>
            {
                var interactionService = sp.GetRequiredService<IInteractionService>();
                var prompter = new TestNewCommandPrompter(interactionService);

                prompter.PromptForProjectNameCallback = (_) => "MyFirstApp";

                // Simulate user accepting default path or selecting parent folder
                prompter.PromptForOutputPathCallback = (_) =>
                    Path.Combine(workspace.WorkspaceRoot.FullName, "source");

                return prompter;
            };

            options.DotNetCliRunnerFactory = (sp) =>
            {
                var runner = CreateTestRunnerWithStandardPackages();
                runner.InstallTemplateAsyncCallback = (packageName, version, nugetConfigFile, nugetSource, force, invocationOptions, ct) =>
                {
                    return (0, version);
                };
                runner.NewProjectAsyncCallback = (templateName, projectName, outputPath, invocationOptions, ct) =>
                {
                    capturedOutputPath = outputPath;
                    return 0;
                };
                return runner;
            };
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("new aspire-starter --use-redis-cache --test-framework None");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.NotNull(capturedOutputPath);

        // In console mode, the output path should NOT have project name appended
        var expectedPath = Path.Combine(workspace.WorkspaceRoot.FullName, "source");
        Assert.Equal(expectedPath, capturedOutputPath);
    }

    [Fact]
    public async Task NewCommandInExtensionModeHandlesTrailingDirectorySeparator()
    {
        const string projectName = "MyFirstApp";

        async Task AssertOutputPathAsync(Func<string, string> selectedPathFactory, Func<string, string> expectedPathFactory)
        {
            using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
            string? capturedOutputPath = null;

            var services = CreateServiceCollection(workspace, options =>
            {
                options.CliHostEnvironmentFactory = _ => TestHelpers.CreateInteractiveHostEnvironment();
                options.InteractionServiceFactory = sp => new TestExtensionInteractionService(sp);
                options.ExtensionBackchannelFactory = _ => new TestExtensionBackchannel
                {
                    HasCapabilityAsyncCallback = (c, _) => Task.FromResult(c is "baseline.v1"),
                };

                options.NewCommandPrompterFactory = (sp) =>
                {
                    var interactionService = sp.GetRequiredService<IInteractionService>();
                    var prompter = new TestNewCommandPrompter(interactionService);

                    prompter.PromptForProjectNameCallback = (_) => projectName;

                    prompter.PromptForOutputPathCallback = (_) =>
                        selectedPathFactory(workspace.WorkspaceRoot.FullName);

                    return prompter;
                };

                options.DotNetCliRunnerFactory = (sp) =>
                {
                    var runner = CreateTestRunnerWithStandardPackages();
                    runner.InstallTemplateAsyncCallback = (packageName, version, nugetConfigFile, nugetSource, force, invocationOptions, ct) =>
                    {
                        return (0, version);
                    };
                    runner.NewProjectAsyncCallback = (templateName, pName, outputPath, invocationOptions, ct) =>
                    {
                        capturedOutputPath = outputPath;
                        return 0;
                    };
                    return runner;
                };
            });
            using var provider = services.BuildServiceProvider();

            var command = provider.GetRequiredService<RootCommand>();
            var result = command.Parse("new aspire-starter --use-redis-cache --test-framework None --suppress-agent-init");

            var exitCode = await result.InvokeAsync().DefaultTimeout();

            Assert.Equal(CliExitCodes.Success, exitCode);
            Assert.NotNull(capturedOutputPath);
            Assert.Equal(expectedPathFactory(workspace.WorkspaceRoot.FullName), capturedOutputPath);
        }

        // Trailing separator on a parent folder should still append the project name once.
        await AssertOutputPathAsync(
            workspaceRoot => Path.Combine(workspaceRoot, "source") + Path.DirectorySeparatorChar,
            workspaceRoot => Path.Combine(workspaceRoot, "source", projectName));

        // Trailing separator on a folder already named after the project should not double-append.
        await AssertOutputPathAsync(
            workspaceRoot => Path.Combine(workspaceRoot, projectName) + Path.DirectorySeparatorChar,
            workspaceRoot => Path.Combine(workspaceRoot, projectName));
    }

    [Fact]
    public async Task NewCommandInExtensionModeAppendsProjectNameToCliTemplateOutputPath()
    {
        const string projectName = "MyFirstApp";

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        DirectoryInfo? capturedTargetDirectory = null;

        var services = CreateServiceCollection(workspace, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateInteractiveHostEnvironment();
            options.InteractionServiceFactory = sp => new TestExtensionInteractionService(sp);
            options.ExtensionBackchannelFactory = _ => new TestExtensionBackchannel
            {
                HasCapabilityAsyncCallback = (c, _) => Task.FromResult(c is "baseline.v1"),
            };

            options.NewCommandPrompterFactory = (sp) =>
            {
                var interactionService = sp.GetRequiredService<IInteractionService>();
                var prompter = new TestNewCommandPrompter(interactionService);

                prompter.PromptForOutputPathCallback = (_) =>
                    Path.Combine(workspace.WorkspaceRoot.FullName, "source");

                return prompter;
            };
        });

        services.AddSingleton<IScaffoldingService>(new TestScaffoldingService
        {
            ScaffoldAsyncCallback = (context, cancellationToken) =>
            {
                capturedTargetDirectory = context.TargetDirectory;
                File.WriteAllText(Path.Combine(context.TargetDirectory.FullName, "apphost.ts"), "// test apphost");
                return Task.FromResult(true);
            }
        });

        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse($"new {KnownTemplateId.TypeScriptEmptyAppHost} --name {projectName} --version 9.2.0 --localhost-tld false --suppress-agent-init");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.NotNull(capturedTargetDirectory);
        var expectedPath = Path.Combine(workspace.WorkspaceRoot.FullName, "source", projectName);
        Assert.Equal(expectedPath, capturedTargetDirectory.FullName);
        Assert.True(File.Exists(Path.Combine(expectedPath, "apphost.ts")));
    }

    [Fact]
    public async Task NewCommandInExtensionModeValidatesAdjustedCliTemplateOutputPath()
    {
        const string projectName = "MyFirstApp";

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var selectedParent = workspace.CreateDirectory("source");
        File.WriteAllText(Path.Combine(selectedParent.FullName, "existing.txt"), "existing content");

        DirectoryInfo? capturedTargetDirectory = null;
        var selectedParentWasValidated = false;

        var services = CreateServiceCollection(workspace, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateInteractiveHostEnvironment();
            options.InteractionServiceFactory = sp => new TestExtensionInteractionService(sp);
            options.ExtensionBackchannelFactory = _ => new TestExtensionBackchannel
            {
                HasCapabilityAsyncCallback = (c, _) => Task.FromResult(c is "baseline.v1"),
            };

            options.NewCommandPrompterFactory = (sp) =>
            {
                var interactionService = sp.GetRequiredService<IInteractionService>();
                var prompter = new TestNewCommandPrompter(interactionService);

                prompter.PromptForOutputPathWithValidatorCallback = (_, validator) =>
                {
                    Assert.NotNull(validator);
                    var validationResult = validator(selectedParent.FullName);
                    selectedParentWasValidated = true;
                    Assert.True(validationResult.Successful, validationResult.Message);
                    return selectedParent.FullName;
                };

                return prompter;
            };
        });

        services.AddSingleton<IScaffoldingService>(new TestScaffoldingService
        {
            ScaffoldAsyncCallback = (context, cancellationToken) =>
            {
                capturedTargetDirectory = context.TargetDirectory;
                File.WriteAllText(Path.Combine(context.TargetDirectory.FullName, "apphost.ts"), "// test apphost");
                return Task.FromResult(true);
            }
        });

        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse($"new {KnownTemplateId.TypeScriptEmptyAppHost} --name {projectName} --version 9.2.0 --localhost-tld false --suppress-agent-init");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.True(selectedParentWasValidated);
        Assert.NotNull(capturedTargetDirectory);
        var expectedPath = Path.Combine(selectedParent.FullName, projectName);
        Assert.Equal(expectedPath, capturedTargetDirectory.FullName);
        Assert.True(File.Exists(Path.Combine(expectedPath, "apphost.ts")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NewCommandInExtensionModeConfirmsNonEmptyProjectSubdirectory(bool consoleInputEnabled)
    {
        const string projectName = "aspire-starter";

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var collidingParent = workspace.CreateDirectory("colliding-parent");
        var collidingProject = Directory.CreateDirectory(Path.Combine(collidingParent.FullName, projectName));
        File.WriteAllText(Path.Combine(collidingProject.FullName, "existing.txt"), "existing content");
        var displayedErrors = new List<string>();
        var promptCount = 0;
        var confirmationCount = 0;
        string? capturedOutputPath = null;

        var backchannel = new TestExtensionBackchannel
        {
            HasCapabilityAsyncCallback = (capability, _) => Task.FromResult(
                capability is KnownCapabilities.Baseline or KnownCapabilities.FilePickers),
            PromptForFilePathAsyncCallback = (_, _, _) =>
            {
                promptCount++;
                return Task.FromResult<string?>(collidingParent.FullName);
            },
            ConfirmAsyncCallback = (prompt, defaultValue) =>
            {
                Assert.Equal(NewCommandStrings.ConfirmNonEmptyOutput, prompt);
                Assert.False(defaultValue);
                confirmationCount++;
                return Task.FromResult(true);
            },
            DisplayErrorAsyncCallback = error =>
            {
                displayedErrors.Add(error);
                return Task.CompletedTask;
            }
        };

        var services = CreateServiceCollection(workspace, options =>
        {
            options.CliHostEnvironmentFactory = _ => consoleInputEnabled
                ? TestHelpers.CreateInteractiveHostEnvironment()
                : TestHelpers.CreateNonInteractiveHostEnvironment();
            options.ExtensionBackchannelFactory = _ => backchannel;
            options.InteractionServiceFactory = sp =>
            {
                var consoleInteractionService = new ConsoleInteractionService(
                    sp.GetRequiredService<ConsoleEnvironment>(),
                    sp.GetRequiredService<CliExecutionContext>(),
                    sp.GetRequiredService<ICliHostEnvironment>(),
                    sp.GetRequiredService<IProcessPathProvider>(),
                    NullLoggerFactory.Instance,
                    sp.GetRequiredService<ConsoleLogBufferContext>(),
                    sp.GetRequiredService<FileLoggerProvider>(),
                    TimeProvider.System);

                return new ExtensionInteractionService(
                    consoleInteractionService,
                    backchannel,
                    extensionPromptEnabled: true,
                    logger: NullLogger<ExtensionInteractionService>.Instance);
            };
            options.DotNetCliRunnerFactory = _ =>
            {
                var runner = CreateTestRunnerWithStandardPackages();
                runner.InstallTemplateAsyncCallback = (_, version, _, _, _, _, _) => (0, version);
                runner.NewProjectAsyncCallback = (_, _, outputPath, _, _) =>
                {
                    capturedOutputPath = outputPath;
                    return 0;
                };
                return runner;
            };
        });

        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse(
            $"new aspire-starter --name {projectName} --version 9.2.0 --use-redis-cache --test-framework None --localhost-tld false --suppress-agent-init");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.True(exitCode == CliExitCodes.Success, string.Join(Environment.NewLine, displayedErrors));
        Assert.Equal(1, promptCount);
        Assert.Equal(1, confirmationCount);
        Assert.NotNull(capturedOutputPath);
        Assert.NotEqual(collidingProject.FullName, capturedOutputPath);
        Assert.NotEqual(collidingProject.Parent!.FullName, Path.GetDirectoryName(capturedOutputPath));
        Assert.False(Directory.Exists(capturedOutputPath));
        Assert.Equal("existing content", File.ReadAllText(Path.Combine(collidingProject.FullName, "existing.txt")));
        Assert.Empty(displayedErrors);
    }

    [Fact]
    public async Task NewCommandInExtensionModePromptsBeforeFolderPickerForCliTemplateSubdirectory()
    {
        const string projectName = "MyFirstApp";

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var selectedParent = workspace.CreateDirectory("source");
        DirectoryInfo? capturedTargetDirectory = null;
        var selectionPrompted = false;
        const string expectedPrompt = "Where do you want the project to be created?";
        var expectedSubdirectoryChoice = $"In a subdirectory named '{projectName}' in the selected folder";
        const string expectedDirectChoice = "Directly in the selected folder";

        var services = CreateServiceCollection(workspace, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateInteractiveHostEnvironment();
            options.InteractionServiceFactory = sp => new TestExtensionInteractionService(sp)
            {
                ConfirmCallback = (_, defaultValue) => defaultValue,
                SelectionCallback = (promptText, choices) =>
                {
                    Assert.Equal(expectedPrompt, promptText);
                    Assert.Equal([expectedSubdirectoryChoice, expectedDirectChoice], choices);
                    selectionPrompted = true;
                    return expectedSubdirectoryChoice;
                }
            };
            options.ExtensionBackchannelFactory = _ => new TestExtensionBackchannel
            {
                HasCapabilityAsyncCallback = (c, _) => Task.FromResult(c is "baseline.v1"),
            };

            options.NewCommandPrompterFactory = (sp) =>
            {
                var interactionService = sp.GetRequiredService<IInteractionService>();
                var prompter = new TestNewCommandPrompter(interactionService);

                prompter.PromptForOutputPathCallback = (_) =>
                {
                    Assert.True(selectionPrompted);
                    return selectedParent.FullName;
                };

                return prompter;
            };
        });

        services.AddSingleton<IScaffoldingService>(new TestScaffoldingService
        {
            ScaffoldAsyncCallback = (context, cancellationToken) =>
            {
                capturedTargetDirectory = context.TargetDirectory;
                File.WriteAllText(Path.Combine(context.TargetDirectory.FullName, "apphost.ts"), "// test apphost");
                return Task.FromResult(true);
            }
        });

        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse($"new {KnownTemplateId.TypeScriptEmptyAppHost} --name {projectName} --version 9.2.0 --localhost-tld false --suppress-agent-init");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.True(selectionPrompted);
        Assert.NotNull(capturedTargetDirectory);
        var expectedPath = Path.Combine(selectedParent.FullName, projectName);
        Assert.Equal(expectedPath, capturedTargetDirectory.FullName);
        Assert.True(File.Exists(Path.Combine(expectedPath, "apphost.ts")));
    }

    [Fact]
    public async Task NewCommandInExtensionModeUsesSelectedCliTemplateOutputPathWhenSubdirectoryDeclined()
    {
        const string projectName = "MyFirstApp";

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var selectedOutputPath = workspace.CreateDirectory("source");
        DirectoryInfo? capturedTargetDirectory = null;
        var selectionPrompted = false;
        const string expectedPrompt = "Where do you want the project to be created?";
        var expectedSubdirectoryChoice = $"In a subdirectory named '{projectName}' in the selected folder";
        const string expectedDirectChoice = "Directly in the selected folder";

        var services = CreateServiceCollection(workspace, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateInteractiveHostEnvironment();
            options.InteractionServiceFactory = sp => new TestExtensionInteractionService(sp)
            {
                ConfirmCallback = (_, defaultValue) => defaultValue,
                SelectionCallback = (promptText, choices) =>
                {
                    Assert.Equal(expectedPrompt, promptText);
                    Assert.Equal([expectedSubdirectoryChoice, expectedDirectChoice], choices);
                    selectionPrompted = true;
                    return expectedDirectChoice;
                }
            };
            options.ExtensionBackchannelFactory = _ => new TestExtensionBackchannel
            {
                HasCapabilityAsyncCallback = (c, _) => Task.FromResult(c is "baseline.v1"),
            };

            options.NewCommandPrompterFactory = (sp) =>
            {
                var interactionService = sp.GetRequiredService<IInteractionService>();
                var prompter = new TestNewCommandPrompter(interactionService);

                prompter.PromptForOutputPathCallback = (_) =>
                    selectedOutputPath.FullName;

                return prompter;
            };
        });

        services.AddSingleton<IScaffoldingService>(new TestScaffoldingService
        {
            ScaffoldAsyncCallback = (context, cancellationToken) =>
            {
                capturedTargetDirectory = context.TargetDirectory;
                File.WriteAllText(Path.Combine(context.TargetDirectory.FullName, "apphost.ts"), "// test apphost");
                return Task.FromResult(true);
            }
        });

        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse($"new {KnownTemplateId.TypeScriptEmptyAppHost} --name {projectName} --version 9.2.0 --localhost-tld false --suppress-agent-init");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.True(selectionPrompted);
        Assert.NotNull(capturedTargetDirectory);
        Assert.Equal(selectedOutputPath.FullName, capturedTargetDirectory.FullName);
        Assert.True(File.Exists(Path.Combine(selectedOutputPath.FullName, "apphost.ts")));
        Assert.False(File.Exists(Path.Combine(selectedOutputPath.FullName, projectName, "apphost.ts")));
    }

    [Fact]
    public async Task NewCommandInExtensionModeDoesNotDoubleAppendProjectNameToCliTemplateOutputPath()
    {
        const string projectName = "MyFirstApp";

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        DirectoryInfo? capturedTargetDirectory = null;

        var services = CreateServiceCollection(workspace, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateInteractiveHostEnvironment();
            options.InteractionServiceFactory = sp => new TestExtensionInteractionService(sp);
            options.ExtensionBackchannelFactory = _ => new TestExtensionBackchannel
            {
                HasCapabilityAsyncCallback = (c, _) => Task.FromResult(c is "baseline.v1"),
            };

            options.NewCommandPrompterFactory = (sp) =>
            {
                var interactionService = sp.GetRequiredService<IInteractionService>();
                var prompter = new TestNewCommandPrompter(interactionService);

                prompter.PromptForOutputPathCallback = (_) =>
                    Path.Combine(workspace.WorkspaceRoot.FullName, "source", projectName);

                return prompter;
            };
        });

        services.AddSingleton<IScaffoldingService>(new TestScaffoldingService
        {
            ScaffoldAsyncCallback = (context, cancellationToken) =>
            {
                capturedTargetDirectory = context.TargetDirectory;
                File.WriteAllText(Path.Combine(context.TargetDirectory.FullName, "apphost.ts"), "// test apphost");
                return Task.FromResult(true);
            }
        });

        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse($"new {KnownTemplateId.TypeScriptEmptyAppHost} --name {projectName} --version 9.2.0 --localhost-tld false --suppress-agent-init");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.NotNull(capturedTargetDirectory);
        var expectedPath = Path.Combine(workspace.WorkspaceRoot.FullName, "source", projectName);
        Assert.Equal(expectedPath, capturedTargetDirectory.FullName);
        Assert.True(File.Exists(Path.Combine(expectedPath, "apphost.ts")));
    }

    [Fact]
    public async Task NewCommandAgentInit_RegistersRemoteAssetsAndDoesNotOfferMcpServer()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var interactionService = new TestInteractionService
        {
            ConfirmCallback = (_, defaultValue) => defaultValue,
        };
        interactionService.PromptForSelectionsCallback = (prompt, choices, _, _) =>
        {
            var items = choices.Cast<object>().ToList();
            if (prompt == AgentCommandStrings.InitCommand_SelectAgentsPrompt)
            {
                Assert.All(items, static item => Assert.IsAssignableFrom<IAgentClient>(item));
                return items.Cast<IAgentClient>().Where(client => string.Equals(client.Id, "copilot", StringComparisons.AgentClientId)).Cast<object>().ToArray();
            }
            Assert.Equal(AgentCommandStrings.InitCommand_SelectSkills, prompt);
            return [CommonAgentApplicators.AspireSkillName];
        };

        var services = CreateServiceCollection(workspace, options =>
        {
            options.InteractionServiceFactory = _ => interactionService;
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<NewCommand>();
        var result = command.Parse("new aspire-empty --name TestApp --output ./output --localhost-tld false");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Equal(
            [SharedCommandStrings.PromptRunAgentInit],
            interactionService.BooleanPromptCalls.Select(call => call.PromptText));
        var outputDirectory = Path.Combine(workspace.WorkspaceRoot.FullName, "output");
        Assert.True(AspireSkillsRemoteConfiguration.HasPluginRegistration(
            [Path.Combine(outputDirectory, ".github", "copilot", "settings.json")],
            [new SkillSource { Plugins = ["aspire"], Marketplace = "aspire-skills" }]));
        Assert.False(Directory.Exists(Path.Combine(outputDirectory, ".agents", "skills")));
    }

    [Fact]
    public async Task NewCommandNonInteractive_SuppressAgentInitTrue_SkipsAgentInit()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CreateServiceCollection(workspace, options =>
        {
            options.CliHostEnvironmentFactory = (sp) =>
            {
                var configuration = sp.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>();
                return new CliHostEnvironment(configuration, nonInteractive: true);
            };
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<NewCommand>();
        var result = command.Parse("new aspire-empty --name TestApp --output ./output --suppress-agent-init");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        // Agent init should not have run — no skill files should exist
        var skillPath = Path.Combine(workspace.WorkspaceRoot.FullName, "output", ".agents", "skills", CommonAgentApplicators.AspireSkillName, "SKILL.md");
        Assert.False(File.Exists(skillPath));
    }

    [Fact]
    public async Task NewCommandNonInteractive_SuppressAgentInitFalse_RunsAgentInit()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CreateServiceCollection(workspace, options =>
        {
            options.AgentEnvironmentDetectorFactory = _ => new TestAgentEnvironmentDetector { DetectedEnvironments = AgentEnvironment.CopilotCli };
            options.CliHostEnvironmentFactory = (sp) =>
            {
                var configuration = sp.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>();
                return new CliHostEnvironment(configuration, nonInteractive: true);
            };
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<NewCommand>();
        var result = command.Parse("new aspire-empty --name TestApp --output ./output --suppress-agent-init=false");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        var outputDirectory = Path.Combine(workspace.WorkspaceRoot.FullName, "output");
        Assert.True(AspireSkillsRemoteConfiguration.HasPluginRegistration(
            [Path.Combine(outputDirectory, ".github", "copilot", "settings.json")],
            [new SkillSource { Plugins = ["aspire"], Marketplace = "aspire-skills" }]));
        Assert.False(Directory.Exists(Path.Combine(outputDirectory, ".agents", "skills")));
    }

    [Fact]
    public async Task NewCommandNonInteractive_NoSuppressAgentInitOption_DefaultsToRunAgentInit()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CreateServiceCollection(workspace, options =>
        {
            options.AgentEnvironmentDetectorFactory = _ => new TestAgentEnvironmentDetector { DetectedEnvironments = AgentEnvironment.CopilotCli };
            options.CliHostEnvironmentFactory = (sp) =>
            {
                var configuration = sp.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>();
                return new CliHostEnvironment(configuration, nonInteractive: true);
            };
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<NewCommand>();
        var result = command.Parse("new aspire-empty --name TestApp --output ./output");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        var outputDirectory = Path.Combine(workspace.WorkspaceRoot.FullName, "output");
        Assert.True(AspireSkillsRemoteConfiguration.HasPluginRegistration(
            [Path.Combine(outputDirectory, ".github", "copilot", "settings.json")],
            [new SkillSource { Plugins = ["aspire"], Marketplace = "aspire-skills" }]));
        Assert.False(Directory.Exists(Path.Combine(outputDirectory, ".agents", "skills")));
    }

    [Fact]
    public async Task NewCommand_ExplicitUndetectedClientAndGlobalScope_RegistersAspireWithoutMcp()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var homeDirectory = workspace.CreateDirectory("fake-home");
        var hooks = new TestTelemetryHookConfigurator();
        var services = CreateServiceCollection(workspace, options =>
        {
            options.CliExecutionContextFactory = _ => TestExecutionContextHelper.CreateExecutionContext(
                workspace.WorkspaceRoot, identityChannel: PackageChannelNames.Stable, homeDirectory: homeDirectory);
            options.TelemetryHookConfiguratorFactory = _ => hooks;
        });
        using var provider = services.BuildServiceProvider();

        var result = provider.GetRequiredService<NewCommand>().Parse(
            "new aspire-empty --name TestApp --output ./output --agents claude --scope global --skills aspire");
        Assert.Equal(CliExitCodes.Success, await result.InvokeAsync().DefaultTimeout());
        var configurationPath = Path.Combine(homeDirectory.FullName, ".claude", "settings.json");
        Assert.True(AspireSkillsRemoteConfiguration.HasPluginRegistration(
            [configurationPath], [SkillSource.BuiltIn]));
        Assert.Equal([configurationPath], Directory.EnumerateFiles(homeDirectory.FullName, "*", SearchOption.AllDirectories));
        Assert.Equal([ClaudeCodeAgentClient.ClientId], hooks.SelectedClientIds);
        var outputDirectory = Path.Combine(workspace.WorkspaceRoot.FullName, "output");
        Assert.False(Directory.Exists(Path.Combine(outputDirectory, ".claude", "skills")));
        Assert.False(Directory.Exists(Path.Combine(outputDirectory, ".agents", "skills")));
        Assert.False(File.Exists(Path.Combine(outputDirectory, ".mcp.json")));
        Assert.False(File.Exists(Path.Combine(outputDirectory, ".vscode", "mcp.json")));
    }

    [Fact]
    public async Task NewCommandRejectsExplicitOutputToNonEmptyDirectory()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        // Create a non-empty directory at the output path
        var existingDir = workspace.CreateDirectory("existing-output");
        File.WriteAllText(Path.Combine(existingDir.FullName, "file.txt"), "content");

        TestInteractionService? testInteractionService = null;
        var services = CreateServiceCollection(workspace, options =>
        {
            options.InteractionServiceFactory = (sp) =>
            {
                testInteractionService = new TestInteractionService();
                return testInteractionService;
            };
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<NewCommand>();
        var result = command.Parse($"new aspire-starter --name TestApp --output {existingDir.FullName} --use-redis-cache --test-framework None");

        var exitCode = await result.InvokeAsync().DefaultTimeout();
        Assert.Equal(CliExitCodes.MissingRequiredArgument, exitCode);
        Assert.NotNull(testInteractionService);
        var expectedError = string.Format(CultureInfo.CurrentCulture, NewCommandStrings.NonEmptyOutputRequiresConsent, existingDir.FullName, "--allow-non-empty", "--output");
        var e = Assert.Single(testInteractionService.DisplayedErrors);
        Assert.Equal(expectedError, e);
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public async Task NewCommandNonEmptyOutputRequiresConsent(bool interactive, bool allowNonEmpty, bool accept)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var output = workspace.CreateDirectory("output");
        var existingFile = Path.Combine(output.FullName, "existing.txt");
        await File.WriteAllTextAsync(existingFile, "Keep me");
        var appHostFile = Path.Combine(output.FullName, "apphost.cs");
        await File.WriteAllTextAsync(appHostFile, "Original AppHost");
        var interaction = new TestInteractionService
        {
            ConfirmCallback = (_, defaultValue) =>
            {
                Assert.False(defaultValue);
                return accept;
            }
        };
        using var provider = CreateServiceCollection(workspace, options =>
        {
            options.CliHostEnvironmentFactory = _ => interactive
                ? TestHelpers.CreateInteractiveHostEnvironment()
                : TestHelpers.CreateNonInteractiveHostEnvironment();
            options.InteractionServiceFactory = _ => interaction;
        }).BuildServiceProvider();

        var consentOption = allowNonEmpty ? " --allow-non-empty" : "";
        var exitCode = await provider.GetRequiredService<RootCommand>()
            .Parse($"new aspire-empty --language csharp --name Demo --output output --localhost-tld false --suppress-agent-init{consentOption}")
            .InvokeAsync().DefaultTimeout();

        var success = allowNonEmpty || (interactive && accept);
        Assert.Equal(success ? CliExitCodes.Success : interactive ? CliExitCodes.FailedToCreateNewProject : CliExitCodes.MissingRequiredArgument, exitCode);
        Assert.Equal("Keep me", await File.ReadAllTextAsync(existingFile));
        Assert.Equal(success, await File.ReadAllTextAsync(appHostFile) != "Original AppHost");
        Assert.Equal(interactive && !allowNonEmpty ? 1 : 0, interaction.BooleanPromptCalls.Count);
        if (!success)
        {
            Assert.Equal(["apphost.cs", "existing.txt"], Directory.GetFileSystemEntries(output.FullName).Select(Path.GetFileName).Order());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NewCommandConsentOverwritesEmbeddedTemplateFiles(bool allowNonEmpty)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var output = workspace.CreateDirectory("output");
        var existingFile = Path.Combine(output.FullName, "apphost.cs");
        await File.WriteAllTextAsync(existingFile, "Keep my AppHost");
        await File.WriteAllTextAsync(Path.Combine(output.FullName, "existing.txt"), "Keep me");
        var interaction = new TestInteractionService { ConfirmCallback = (_, _) => true };
        using var provider = CreateServiceCollection(workspace, options =>
        {
            options.CliHostEnvironmentFactory = _ => allowNonEmpty
                ? TestHelpers.CreateNonInteractiveHostEnvironment()
                : TestHelpers.CreateInteractiveHostEnvironment();
            options.InteractionServiceFactory = _ => interaction;
        }).BuildServiceProvider();

        var consentOption = allowNonEmpty ? " --allow-non-empty" : "";
        var exitCode = await provider.GetRequiredService<RootCommand>()
            .Parse($"new aspire-empty --language csharp --name Demo --output output --localhost-tld false --suppress-agent-init{consentOption}")
            .InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Equal("Keep me", await File.ReadAllTextAsync(Path.Combine(output.FullName, "existing.txt")));
        Assert.Empty(interaction.DisplayedErrors);
        await Verify(await File.ReadAllTextAsync(existingFile)).UseParameters(allowNonEmpty);
    }

    [Fact]
    public async Task NewCommandPreflightsEmbeddedFilesBeforeUpdatingRetainedNuGetConfig()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var output = workspace.CreateDirectory("output");
        Directory.CreateDirectory(Path.Combine(output.FullName, "apphost.cs"));
        var configPath = Path.Combine(output.FullName, "nuget.config");
        const string original = """<configuration><packageSources><clear /></packageSources></configuration>""";
        await File.WriteAllTextAsync(configPath, original);
        var source = workspace.CreateDirectory("source-feed");
        await File.WriteAllTextAsync(Path.Combine(source.FullName, "Aspire.ProjectTemplates.9.2.0.nupkg"), string.Empty);
        using var provider = CreateServiceCollection(workspace).BuildServiceProvider();

        var exitCode = await provider.GetRequiredService<RootCommand>()
            .Parse($"new aspire-empty --language csharp --name Demo --output output --localhost-tld false --suppress-agent-init --allow-non-empty --source \"{source.FullName}\"")
            .InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.FailedToCreateNewProject, exitCode);
        Assert.Equal(original, await File.ReadAllTextAsync(configPath));
        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(output.FullName, "apphost.cs")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NewCommandConsentAllowsGuestLanguageScaffoldOverwrites(bool allowNonEmpty)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var output = workspace.CreateDirectory("output");
        await File.WriteAllTextAsync(Path.Combine(output.FullName, "apphost.ts"), "Existing AppHost");
        var interaction = new TestInteractionService { ConfirmCallback = (_, _) => true };
        var services = CreateServiceCollection(workspace, options =>
        {
            options.CliHostEnvironmentFactory = _ => allowNonEmpty
                ? TestHelpers.CreateNonInteractiveHostEnvironment()
                : TestHelpers.CreateInteractiveHostEnvironment();
            options.InteractionServiceFactory = _ => interaction;
        });
        var scaffoldCalls = 0;
        services.AddSingleton<IScaffoldingService>(new TestScaffoldingService
        {
            ScaffoldAsyncCallback = (context, _) =>
            {
                Assert.True(context.OverwriteExistingFiles);
                Assert.Equal(output.FullName, context.TargetDirectory.FullName);
                scaffoldCalls++;
                return Task.FromResult(true);
            }
        });
        using var provider = services.BuildServiceProvider();

        var consentOption = allowNonEmpty ? " --allow-non-empty" : "";
        var exitCode = await provider.GetRequiredService<RootCommand>()
            .Parse($"new aspire-empty --language typescript --name Demo --output output --localhost-tld false --suppress-agent-init{consentOption}")
            .InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Equal(1, scaffoldCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NewCommandConsentStagesDotNetTemplateOverwrites(bool allowNonEmpty)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var output = workspace.CreateDirectory("output");
        var existingFile = Path.Combine(output.FullName, "existing.txt");
        await File.WriteAllTextAsync(existingFile, "Keep me");
        var interaction = new TestInteractionService { ConfirmCallback = (_, _) => true };
        var runner = CreateTestRunnerWithStandardPackages();
        runner.InstallTemplateAsyncCallback = (_, version, _, _, _, _, _) => (0, version);
        var generationCount = 0;
        runner.NewProjectAsyncCallback = (_, _, outputPath, _, _) =>
        {
            Assert.NotEqual(output.FullName, outputPath);
            File.WriteAllText(Path.Combine(outputPath, "apphost.cs"), "Generated AppHost");
            generationCount++;
            return 0;
        };
        using var provider = CreateServiceCollection(workspace, options =>
        {
            options.DotNetCliRunnerFactory = _ => runner;
            options.InteractionServiceFactory = _ => interaction;
            options.CliHostEnvironmentFactory = _ => allowNonEmpty
                ? TestHelpers.CreateNonInteractiveHostEnvironment()
                : TestHelpers.CreateInteractiveHostEnvironment();
        }).BuildServiceProvider();

        var consentOption = allowNonEmpty ? " --allow-non-empty" : "";
        var exitCode = await provider.GetRequiredService<RootCommand>()
            .Parse($"new aspire-starter --name Demo --output output --use-redis-cache false --test-framework None --localhost-tld false --suppress-agent-init{consentOption}")
            .InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Equal(1, generationCount);
        Assert.Equal(["--force", "--no-restore"], Assert.IsType<string[]>(runner.LastNewProjectExtraArgs));
        Assert.Equal("Generated AppHost", await File.ReadAllTextAsync(Path.Combine(output.FullName, "apphost.cs")));
        Assert.Equal("Keep me", await File.ReadAllTextAsync(existingFile));
        Assert.Equal(allowNonEmpty ? 0 : 1, interaction.BooleanPromptCalls.Count);
    }

    [Fact]
    [SkipOnPlatform(TestPlatforms.Windows, "Unix directory permissions are required.")]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task NewCommandNativeStagingDoesNotRequireWritableOutputParent()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var parent = workspace.CreateDirectory("mount");
        var output = workspace.CreateDirectory("mount/output");
        await File.WriteAllTextAsync(Path.Combine(output.FullName, "keep.txt"), "Keep me");
        var tempHome = workspace.CreateDirectory("temp-home");
        using var temporaryStorage = new Aspire.Shared.PrivateTemporaryStorage(tempHome.FullName, new ConfigurationBuilder().Build());
        var runner = CreateTestRunnerWithStandardPackages();
        runner.InstallTemplateAsyncCallback = (_, version, _, _, _, _, _) => (0, version);
        string? stagedPath = null;
        runner.NewProjectAsyncCallback = (_, _, path, _, _) =>
        {
            stagedPath = path;
            Assert.Equal(Path.TrimEndingDirectorySeparator(temporaryStorage.GetTempPath()), Path.GetDirectoryName(path));
            File.WriteAllText(Path.Combine(path, "Program.cs"), "Generated AppHost");
            return 0;
        };
        var services = CreateServiceCollection(workspace, options =>
        {
            options.DotNetCliRunnerFactory = _ => runner;
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateNonInteractiveHostEnvironment();
        });
        services.AddSingleton<Aspire.Shared.ITemporaryStorage>(temporaryStorage);
        using var provider = services.BuildServiceProvider();
        var originalMode = File.GetUnixFileMode(parent.FullName);
        try
        {
            File.SetUnixFileMode(parent.FullName, UnixFileMode.UserRead | UnixFileMode.UserExecute);

            var exitCode = await provider.GetRequiredService<RootCommand>()
                .Parse("new aspire-starter --name Demo --output mount/output --use-redis-cache false --test-framework None --localhost-tld false --suppress-agent-init --allow-non-empty")
                .InvokeAsync().DefaultTimeout();

            Assert.Equal(CliExitCodes.Success, exitCode);
            Assert.Equal("Generated AppHost", await File.ReadAllTextAsync(Path.Combine(output.FullName, "Program.cs")));
            Assert.Equal("Keep me", await File.ReadAllTextAsync(Path.Combine(output.FullName, "keep.txt")));
            Assert.NotNull(stagedPath);
            Assert.False(Directory.Exists(stagedPath));
            Assert.False(File.Exists(stagedPath + ".lock"));
        }
        finally
        {
            File.SetUnixFileMode(parent.FullName, originalMode);
        }
    }

    [Theory]
    [InlineData(".slnx", 0)]
    [InlineData(".sln", 0)]
    [InlineData(".csproj", 0)]
    [InlineData(".fsproj", 0)]
    [InlineData(".vbproj", 0)]
    [InlineData(".slnx", 19)]
    public async Task NewCommandNativeRestoreUsesPublishedSelectedPolicy(string targetExtension, int restoreExitCode)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var output = workspace.CreateDirectory("output");
        var source = workspace.CreateDirectory("source-feed");
        await File.WriteAllTextAsync(Path.Combine(source.FullName, "Aspire.ProjectTemplates.9.2.0-dev.nupkg"), string.Empty);
        var configPath = Path.Combine(output.FullName, "NuGet.Config");
        await File.WriteAllTextAsync(configPath, """
            <configuration>
              <config><add key="globalPackagesFolder" value="project-packages" /></config>
              <packageSources><clear /><add key="existing" value="https://existing.example/v3/index.json" /></packageSources>
              <packageSourceMapping><clear /><packageSource key="existing"><package pattern="Project.*" /></packageSource></packageSourceMapping>
            </configuration>
            """);
        await File.WriteAllTextAsync(Path.Combine(output.FullName, "Program.cs"), "Original AppHost");
        await File.WriteAllTextAsync(Path.Combine(output.FullName, "unrelated.slnx"), "Keep this solution");
        var interaction = new TestInteractionService();
        var runner = CreateTestRunnerWithStandardPackages();
        runner.InstallTemplateAsyncCallback = (_, version, _, _, _, _, _) => (0, version);
        string? stagedPath = null;
        var target = "Demo" + targetExtension;
        runner.NewProjectAsyncCallback = (_, _, path, _, _) =>
        {
            stagedPath = path;
            Assert.NotEqual(output.FullName, path);
            Assert.Equal(["--force", "--no-restore"], Assert.IsType<string[]>(runner.LastNewProjectExtraArgs));
            Assert.Equal("Original AppHost", File.ReadAllText(Path.Combine(output.FullName, "Program.cs")));
            File.WriteAllText(Path.Combine(path, "Program.cs"), "Generated AppHost");
            File.WriteAllText(Path.Combine(path, target), "<Project />");
            if (targetExtension is ".sln" or ".slnx")
            {
                File.WriteAllText(Path.Combine(path, "Demo.csproj"), "<Project />");
            }
            return 0;
        };
        var restoreCalls = 0;
        runner.RestoreAsyncCallback = (project, _, _) =>
        {
            restoreCalls++;
            Assert.Equal(Path.Combine(output.FullName, target), project.FullName);
            Assert.Equal("Generated AppHost", File.ReadAllText(Path.Combine(output.FullName, "Program.cs")));
            Assert.Equal([source.FullName], NuGetTestHelper.GetEligiblePackageSources(output.FullName, "Aspire.Hosting"));
            Assert.Equal(["https://existing.example/v3/index.json"], NuGetTestHelper.GetEligiblePackageSources(output.FullName, "Project.Example"));
            Assert.Equal("daily", AspireConfigFile.Load(output.FullName)!.Channel);
            return restoreExitCode;
        };
        using var provider = CreateServiceCollection(workspace, options =>
        {
            options.DotNetCliRunnerFactory = _ => runner;
            options.InteractionServiceFactory = _ => interaction;
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateNonInteractiveHostEnvironment();
        }).BuildServiceProvider();

        var exitCode = await provider.GetRequiredService<RootCommand>()
            .Parse($"new aspire-starter --name Demo --output output --use-redis-cache false --test-framework None --localhost-tld false --suppress-agent-init --allow-non-empty --channel daily --version 9.2.0-dev --source \"{source.FullName}\"")
            .InvokeAsync().DefaultTimeout();

        Assert.Equal(restoreExitCode == 0 ? CliExitCodes.Success : CliExitCodes.FailedToCreateNewProject, exitCode);
        Assert.Equal(1, restoreCalls);
        Assert.NotNull(stagedPath);
        Assert.False(Directory.Exists(stagedPath));
        Assert.False(File.Exists(stagedPath + ".lock"));
        Assert.Equal("Keep this solution", await File.ReadAllTextAsync(Path.Combine(output.FullName, "unrelated.slnx")));
        if (restoreExitCode != 0)
        {
            Assert.Equal(string.Format(CultureInfo.CurrentCulture, TemplatingStrings.TemplateRestoreFailed, restoreExitCode), Assert.Single(interaction.DisplayedErrors));
        }
    }

    [Theory]
    [InlineData("file")]
    [InlineData("parent")]
    [InlineData("config")]
    [InlineData("nuget")]
    [InlineData("directory")]
    [InlineData("staged-link")]
    [SkipOnPlatform(TestPlatforms.Windows, "Unprivileged symbolic link creation is not reliably available on Windows.")]
    public async Task NewCommandNativePublicationRejectsRedirectedDestinations(string linkKind)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var output = workspace.CreateDirectory("output");
        var outside = workspace.CreateDirectory("outside");
        var source = workspace.CreateDirectory("source-feed");
        await File.WriteAllTextAsync(Path.Combine(source.FullName, "Aspire.ProjectTemplates.9.2.0-dev.nupkg"), string.Empty);
        var outsideFile = Path.Combine(outside.FullName, "Program.cs");
        await File.WriteAllTextAsync(outsideFile, "External original");
        await File.WriteAllTextAsync(Path.Combine(output.FullName, "keep.txt"), "Keep me");
        if (linkKind == "parent")
        {
            Directory.CreateSymbolicLink(Path.Combine(output.FullName, "AppHost"), outside.FullName);
        }
        else if (linkKind == "directory")
        {
            Directory.CreateDirectory(Path.Combine(output.FullName, "Program.cs"));
        }
        else if (linkKind == "staged-link")
        {
            await File.WriteAllTextAsync(Path.Combine(output.FullName, "Program.cs"), "Original AppHost");
        }
        else
        {
            var file = linkKind switch
            {
                "config" => AspireConfigFile.FileName,
                "nuget" => "NuGet.Config",
                _ => "Program.cs"
            };
            File.CreateSymbolicLink(Path.Combine(output.FullName, file), outsideFile);
        }
        var runner = CreateTestRunnerWithStandardPackages();
        runner.InstallTemplateAsyncCallback = (_, version, _, _, _, _, _) => (0, version);
        string? stagedPath = null;
        runner.NewProjectAsyncCallback = (_, _, path, _, _) =>
        {
            stagedPath = path;
            var projectDirectory = linkKind == "parent" ? Directory.CreateDirectory(Path.Combine(path, "AppHost")).FullName : path;
            if (linkKind == "staged-link")
            {
                File.CreateSymbolicLink(Path.Combine(projectDirectory, "Program.cs"), outsideFile);
            }
            else
            {
                File.WriteAllText(Path.Combine(projectDirectory, "Program.cs"), "Generated AppHost");
            }
            File.WriteAllText(Path.Combine(path, "Demo.slnx"), "<Solution />");
            return 0;
        };
        var restoreCalls = 0;
        runner.RestoreAsyncCallback = (_, _, _) => { restoreCalls++; return 0; };
        using var provider = CreateServiceCollection(workspace, options =>
        {
            options.DotNetCliRunnerFactory = _ => runner;
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateNonInteractiveHostEnvironment();
        }).BuildServiceProvider();

        var exitCode = await provider.GetRequiredService<RootCommand>()
            .Parse($"new aspire-starter --name Demo --output output --use-redis-cache false --test-framework None --localhost-tld false --suppress-agent-init --allow-non-empty --channel daily --version 9.2.0-dev --source \"{source.FullName}\"")
            .InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.FailedToCreateNewProject, exitCode);
        Assert.Equal(0, restoreCalls);
        Assert.Equal("External original", await File.ReadAllTextAsync(outsideFile));
        Assert.Equal("Keep me", await File.ReadAllTextAsync(Path.Combine(output.FullName, "keep.txt")));
        Assert.False(File.Exists(Path.Combine(output.FullName, "Demo.slnx")));
        if (linkKind == "staged-link")
        {
            Assert.Equal("Original AppHost", await File.ReadAllTextAsync(Path.Combine(output.FullName, "Program.cs")));
        }
        Assert.NotNull(stagedPath);
        Assert.False(Directory.Exists(stagedPath));
        Assert.False(File.Exists(stagedPath + ".lock"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NewCommandNativeGenerationFailureDoesNotPublishStagedFiles(bool cancelled)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var output = workspace.CreateDirectory("output");
        var originalPath = Path.Combine(output.FullName, "Program.cs");
        await File.WriteAllTextAsync(originalPath, "Original AppHost");
        var runner = CreateTestRunnerWithStandardPackages();
        runner.InstallTemplateAsyncCallback = (_, version, _, _, _, _, _) => (0, version);
        string? stagedPath = null;
        runner.NewProjectAsyncCallback = (_, _, path, _, _) =>
        {
            stagedPath = path;
            File.WriteAllText(Path.Combine(path, "Program.cs"), "Partial generation");
            if (cancelled)
            {
                throw new OperationCanceledException();
            }
            return 1;
        };
        using var provider = CreateServiceCollection(workspace, options =>
        {
            options.DotNetCliRunnerFactory = _ => runner;
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateNonInteractiveHostEnvironment();
        }).BuildServiceProvider();

        var exitCode = await provider.GetRequiredService<RootCommand>()
            .Parse("new aspire-starter --name Demo --output output --use-redis-cache false --test-framework None --localhost-tld false --suppress-agent-init --allow-non-empty")
            .InvokeAsync().DefaultTimeout();

        Assert.Equal(cancelled ? CliExitCodes.Cancelled : CliExitCodes.FailedToCreateNewProject, exitCode);
        Assert.Equal("Original AppHost", await File.ReadAllTextAsync(originalPath));
        Assert.Equal(["Program.cs"], Directory.GetFileSystemEntries(output.FullName).Select(Path.GetFileName));
        Assert.NotNull(stagedPath);
        Assert.False(Directory.Exists(stagedPath));
        Assert.False(File.Exists(stagedPath + ".lock"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NewCommandDoesNotInferDotNetOverwriteConsentFromLaterFiles(bool allowNonEmpty)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var output = workspace.CreateDirectory("output");
        var existingFile = Path.Combine(output.FullName, "apphost.cs");
        var interaction = new TestInteractionService
        {
            ConfirmCallback = (prompt, _) =>
            {
                Assert.Equal(TemplatingStrings.UseLocalhostTld_Prompt, prompt);
                File.WriteAllText(existingFile, "Concurrent user content");
                return false;
            }
        };
        var runner = CreateTestRunnerWithStandardPackages();
        runner.InstallTemplateAsyncCallback = (_, version, _, _, _, _, _) => (0, version);
        runner.NewProjectAsyncCallback = (_, _, outputPath, _, _) =>
        {
            var extraArgs = Assert.IsType<string[]>(runner.LastNewProjectExtraArgs);
            Assert.Equal(allowNonEmpty ? ["--force", "--no-restore"] : Array.Empty<string>(), extraArgs);
            if (!allowNonEmpty)
            {
                return 1;
            }

            File.WriteAllText(Path.Combine(outputPath, "apphost.cs"), "Generated AppHost");
            return 0;
        };
        using var provider = CreateServiceCollection(workspace, options =>
        {
            options.DotNetCliRunnerFactory = _ => runner;
            options.InteractionServiceFactory = _ => interaction;
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateInteractiveHostEnvironment();
        }).BuildServiceProvider();

        var consentOption = allowNonEmpty ? " --allow-non-empty" : "";
        var exitCode = await provider.GetRequiredService<RootCommand>()
            .Parse($"new aspire-starter --name Demo --output output --use-redis-cache false --test-framework None --suppress-agent-init{consentOption}")
            .InvokeAsync().DefaultTimeout();

        Assert.Equal(allowNonEmpty ? CliExitCodes.Success : CliExitCodes.FailedToCreateNewProject, exitCode);
        Assert.Equal(allowNonEmpty ? "Generated AppHost" : "Concurrent user content", await File.ReadAllTextAsync(existingFile));
        Assert.Single(interaction.BooleanPromptCalls);
    }

    [Theory]
    [InlineData("csharp")]
    [InlineData("typescript")]
    public async Task NewCommandRejectsFilesAddedDuringEmptyAppHostPromptsWithoutConsent(string language)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var output = workspace.CreateDirectory("output");
        var existingFile = Path.Combine(output.FullName, "apphost.cs");
        var interaction = new TestInteractionService
        {
            ConfirmCallback = (prompt, _) =>
            {
                Assert.Equal(TemplatingStrings.UseLocalhostTld_Prompt, prompt);
                File.WriteAllText(existingFile, "Concurrent user content");
                return false;
            }
        };
        var services = CreateServiceCollection(workspace, options =>
        {
            options.InteractionServiceFactory = _ => interaction;
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateInteractiveHostEnvironment();
        });
        services.AddSingleton<IScaffoldingService>(new TestScaffoldingService
        {
            ScaffoldAsyncCallback = (_, _) => throw new InvalidOperationException("Scaffolding must not run without consent.")
        });
        using var provider = services.BuildServiceProvider();

        var exitCode = await provider.GetRequiredService<RootCommand>()
            .Parse($"new aspire-empty --language {language} --name Demo --output output --suppress-agent-init")
            .InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.FailedToCreateNewProject, exitCode);
        Assert.Equal("Concurrent user content", await File.ReadAllTextAsync(existingFile));
        Assert.Equal(["apphost.cs"], output.EnumerateFileSystemInfos().Select(entry => entry.Name));
        Assert.Single(interaction.DisplayedErrors);
    }

    [Theory]
    [InlineData(KnownTemplateId.TypeScriptStarter)]
    [InlineData(KnownTemplateId.PythonStarter)]
    [InlineData(KnownTemplateId.GoStarter)]
    [InlineData(KnownTemplateId.JavaStarter)]
    public async Task NewCommandRejectsFilesAddedDuringStarterPromptsWithoutConsent(string template)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var output = workspace.CreateDirectory("output");
        var existingFile = Path.Combine(output.FullName, "existing.txt");
        var interaction = new TestInteractionService
        {
            ConfirmCallback = (_, _) =>
            {
                File.WriteAllText(existingFile, "Concurrent user content");
                return false;
            }
        };
        using var provider = CreateServiceCollection(workspace, options =>
        {
            options.InteractionServiceFactory = _ => interaction;
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateInteractiveHostEnvironment();
            options.FeatureFlagsFactory = _ =>
            {
                var features = new TestFeatures();
                features.SetFeature(KnownFeatures.ExperimentalPolyglotJava, true);
                return features;
            };
        }).BuildServiceProvider();

        var exitCode = await provider.GetRequiredService<RootCommand>()
            .Parse($"new {template} --name Demo --output output --suppress-agent-init")
            .InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.FailedToCreateNewProject, exitCode);
        Assert.Equal("Concurrent user content", await File.ReadAllTextAsync(existingFile));
        Assert.Equal(["existing.txt"], output.EnumerateFileSystemInfos().Select(entry => entry.Name));
        Assert.Single(interaction.DisplayedErrors);
    }

    [Fact]
    public async Task NewCommandRejectsExplicitOutputBeforeBundleExtraction()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        var invalidOutputPath = Path.Combine(workspace.Path, "invalid\0output");

        var extractionAttempts = 0;
        var bundleService = new TestBundleService(isBundle: true)
        {
            EnsureExtractedAsyncCallback = _ =>
            {
                extractionAttempts++;
                throw new IOException("Bundle extraction failed.");
            }
        };

        TestInteractionService? testInteractionService = null;
        var services = CreateServiceCollection(workspace, options =>
        {
            options.BundleServiceFactory = _ => bundleService;
            options.InteractionServiceFactory = _ =>
            {
                testInteractionService = new TestInteractionService();
                return testInteractionService;
            };
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<NewCommand>();
        var result = command.Parse($"new aspire-empty --name TestApp --output {invalidOutputPath} --localhost-tld false --suppress-agent-init");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.FailedToCreateNewProject, exitCode);
        Assert.Equal(0, extractionAttempts);
        Assert.NotNull(testInteractionService);
        var expectedError = string.Format(CultureInfo.CurrentCulture, NewCommandStrings.OutputPathContainsInvalidCharacters, invalidOutputPath);
        Assert.Equal(expectedError, Assert.Single(testInteractionService.DisplayedErrors));
    }

    [Fact]
    public async Task NewCommandAllowsExplicitOutputToEmptyDirectory()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        // Create an empty directory at the output path
        var emptyDir = workspace.CreateDirectory("empty-output");

        var services = CreateServiceCollection(workspace);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<NewCommand>();
        var result = command.Parse($"new aspire-starter --name TestApp --output {emptyDir.FullName} --use-redis-cache --test-framework None");

        var exitCode = await result.InvokeAsync().DefaultTimeout();
        Assert.Equal(CliExitCodes.Success, exitCode);
    }

    [Fact]
    public async Task NewCommandDefaultOutputPathUsesUniqueProjectNameWhenDirectoryExists()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        // Create a non-empty directory matching the default project name (template name)
        var existingDir = workspace.CreateDirectory("aspire-starter");
        File.WriteAllText(Path.Combine(existingDir.FullName, "file.txt"), "content");

        string? capturedDefaultPath = null;
        var services = CreateServiceCollection(workspace, options =>
        {
            options.NewCommandPrompterFactory = (sp) =>
            {
                var interactionService = sp.GetRequiredService<IInteractionService>();
                var prompter = new TestNewCommandPrompter(interactionService);

                prompter.PromptForOutputPathCallback = (path) =>
                {
                    capturedDefaultPath = path;
                    return path;
                };

                return prompter;
            };
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("new aspire-starter --use-redis-cache --test-framework None");

        var exitCode = await result.InvokeAsync().DefaultTimeout();
        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Equal("./aspire-starter-2", capturedDefaultPath);
    }

    [Fact]
    public async Task NewCommandRejectsExplicitOutputWithInvalidPathCharacters()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        TestInteractionService? testInteractionService = null;
        var services = CreateServiceCollection(workspace, options =>
        {
            options.InteractionServiceFactory = (sp) =>
            {
                testInteractionService = new TestInteractionService();
                return testInteractionService;
            };
        });
        using var provider = services.BuildServiceProvider();

        var invalidPath = "output\0path";
        var command = provider.GetRequiredService<NewCommand>();
        var result = command.Parse($"new aspire-starter --name TestApp --output {invalidPath} --use-redis-cache --test-framework None");

        var exitCode = await result.InvokeAsync().DefaultTimeout();
        Assert.Equal(CliExitCodes.FailedToCreateNewProject, exitCode);
        Assert.NotNull(testInteractionService);
        var expectedError = string.Format(CultureInfo.CurrentCulture, NewCommandStrings.OutputPathContainsInvalidCharacters, invalidPath);
        var e = Assert.Single(testInteractionService.DisplayedErrors);
        Assert.Equal(expectedError, e);
    }

    [Fact]
    public async Task NewCommandCreatesProjectInCurrentDirectoryWithOutputDot()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        // Create an empty subdirectory to use as the CLI working directory.
        // Keep options.WorkingDirectory as the workspace root so test infra
        // (.aspire/logs, settings files) doesn't pollute the project dir.
        var projectDir = workspace.CreateDirectory("my-project");
        string? capturedOutputPath = null;

        var services = CreateServiceCollection(workspace, options =>
        {
            options.CliExecutionContextFactory = _ =>
            {
                // Use projectDir as the working directory but root the .aspire/*
                // directories under the workspace so test infra doesn't pollute the project dir.
                return TestExecutionContextHelper.CreateExecutionContext(
                    projectDir,
                    identityChannel: PackageChannelNames.Stable);
            };

            options.DotNetCliRunnerFactory = _ =>
            {
                var runner = CreateTestRunnerWithStandardPackages();
                runner.NewProjectAsyncCallback = (templateName, projectName, outputPath, invocationOptions, ct) =>
                {
                    capturedOutputPath = outputPath;
                    return 0;
                };
                return runner;
            };
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<NewCommand>();
        var result = command.Parse("new aspire-starter --name TestApp --output . --use-redis-cache --test-framework None");

        var exitCode = await result.InvokeAsync().DefaultTimeout();
        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Equal(projectDir.FullName, capturedOutputPath);
    }

    [Fact]
    public void OutputPathValidatorRejectsPathWithInvalidCharacters()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var validator = OutputPathHelper.CreateOutputPathValidator(workspace.WorkspaceRoot.FullName);

        var invalidPath = "output\0path";
        var validationResult = validator(invalidPath);

        var expectedMessage = string.Format(CultureInfo.CurrentCulture, NewCommandStrings.OutputPathContainsInvalidCharacters, invalidPath);
        Assert.Equal(expectedMessage, validationResult.Message);
    }

    [Fact]
    public async Task NewCommandWhenChannelTemplateSearchFailsDisplaysFriendlyError()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        var interactionService = new TestInteractionService();

        var services = CreateServiceCollection(workspace, options =>
        {
            options.InteractionServiceFactory = _ => interactionService;

            // Fake cache throws NuGetPackageCacheException to simulate offline / inaccessible feed.
            options.PackagingServiceFactory = _ =>
            {
                var fakeCache = new FakeNuGetPackageCache
                {
                    GetTemplatePackagesAsyncCallback = (_, _, _, _) =>
                        throw new NuGetPackageCacheException("Package search failed: simulated network failure")
                };
                var implicitChannel = PackageChannel.CreateImplicitChannel(fakeCache, new TestFeatures(), NullLogger.Instance);
                return new TestPackagingService
                {
                    GetChannelsAsyncCallback = _ => Task.FromResult<IEnumerable<PackageChannel>>([implicitChannel])
                };
            };

            options.DotNetCliRunnerFactory = _ =>
            {
                var runner = new TestDotNetCliRunner();
                runner.InstallTemplateAsyncCallback = (_, _, _, _, _, _, _) =>
                {
                    throw new InvalidOperationException("InstallTemplateAsync should not run when channel search fails.");
                };
                return runner;
            };
        });

        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("new aspire-starter");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.FailedToCreateNewProject, exitCode);
        Assert.Contains(interactionService.DisplayedErrors, e => e.Contains("simulated network failure", StringComparison.Ordinal));
    }
}
