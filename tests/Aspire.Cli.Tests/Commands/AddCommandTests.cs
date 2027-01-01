// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;
using Aspire.Cli.Commands;
using Aspire.Cli.Configuration;
using Aspire.Cli.Interaction;
using Aspire.Cli.NuGet;
using Aspire.Cli.Packaging;
using Aspire.Cli.Projects;
using Aspire.Cli.Resources;
using Aspire.Cli.Tests.TestServices;
using Aspire.Cli.Tests.Telemetry;
using Aspire.Cli.Tests.Utils;
using Aspire.Cli.Utils;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Testing;
using NuGet.Configuration;
using NuGetPackage = Aspire.Shared.NuGetPackageCli;

namespace Aspire.Cli.Tests.Commands;

public class AddCommandTests(ITestOutputHelper outputHelper)
{
    [Theory]
    [InlineData(null, "2.0.0", false)]
    [InlineData("1.0.0", "1.0.0", false)]
    [InlineData(null, "2.0.0", true)]
    [InlineData("1.0.0", "1.0.0", true)]
    public async Task AddCommand_SourceSelectionKeepsVersionLookupAndRestoreInSelectedFeed(string? requestedVersion, string expectedVersion, bool sdkSourceNames)
    {
        const string selectedSource = "https://example.test/second";
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var appHostFile = new FileInfo(Path.Combine(workspace.Path, "apphost.ts"));
        File.WriteAllText(appHostFile.FullName, string.Empty);
        var packageSources = sdkSourceNames ? """
                    <add key="first" value="https://example.test/first" />
                    <add key="second" value="https://example.test/second" />
            """ : $"""
                    <add key="public" value="{PackageSources.NuGetOrg}" />
            """;
        var sourceMapping = sdkSourceNames ? """
                    <packageSource key="first"><package pattern="Acme.Hosting.*" /></packageSource>
            """ : """
                    <packageSource key="public"><package pattern="*" /></packageSource>
            """;
        File.WriteAllText(Path.Combine(workspace.Path, "nuget.config"), $$"""
                <configuration>
                  <packageSources>
                    <clear />
                {{packageSources}}
                  </packageSources>
                  <packageSourceMapping>
                    <clear />
                {{sourceMapping}}
                  </packageSourceMapping>
                </configuration>
                """);
        File.WriteAllText(Path.Combine(workspace.Path, AspireConfigFile.FileName), """
            {
              "integrationSources": {
                "default": {"enabled": false},
                "first": {"source": "https://example.test/first", "patterns": ["Acme.Hosting.*"]},
                "second": {"source": "https://example.test/second", "patterns": ["Acme.Hosting.*"]}
              }
            }
            """);
        var interaction = new TestInteractionService
        {
            PromptForSelectionCallback = (prompt, choices, _, _) =>
            {
                Assert.Equal(AddCommandStrings.SelectAnIntegrationToAdd, prompt);
                return choices.Cast<(string FriendlyName, NuGetPackage Package, PackageChannel Channel)>()
                    .Single(package => package.Channel.IntegrationSource!.Name == "second");
            }
        };
        var cache = new FakeNuGetPackageCache
        {
            GetPackagesAsyncCallback = (_, _, _, _, config, _, _) =>
            {
                var source = Assert.Single(XDocument.Load(config!.FullName).Root!.Element("packageSources")!.Elements("add"))
                    .Attribute("value")!.Value;
                return Task.FromResult<IEnumerable<NuGetPackage>>(
                    [new() { Id = "Acme.Hosting.Redis", Version = source == selectedSource ? "2.0.0" : "1.0.0", Source = source }]);
            },
            GetPackageVersionsAsyncCallback = (_, id, _, config, _, _) =>
            {
                Assert.Equal(selectedSource, Assert.Single(XDocument.Load(config!.FullName).Root!.Element("packageSources")!.Elements("add"))
                    .Attribute("value")!.Value);
                return Task.FromResult<IEnumerable<NuGetPackage>>(
                    [new() { Id = id, Version = "1.0.0", Source = selectedSource }]);
            }
        };
        AddPackageContext? added = null;
        var factory = new TestTypeScriptStarterProjectFactory((_, _, _) => Task.FromResult(true));
        factory.Project.AddPackageAsyncCallback = (context, _) =>
        {
            added = context;
            return Task.FromResult(true);
        };
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateInteractiveHostEnvironment();
            options.InteractionServiceFactory = _ => interaction;
            options.NuGetClientFactory = _ => NuGetTestHelper.CreateClient();
            options.AddCommandPrompterFactory = provider => new AddCommandPrompter(provider.GetRequiredService<IInteractionService>(), provider.GetRequiredService<CliExecutionContext>());
            options.DotNetCliExecutionFactoryFactory = _ => new TestChildProcessFactory
            {
                AssertionCallback = (args, _, workingDirectory, invocationOptions) =>
                {
                    var settings = NuGetTestHelper.LoadSettings(workingDirectory.FullName);
                    if (args is ["nuget", "config", "paths"])
                    {
                        foreach (var path in settings.GetConfigFilePaths())
                        {
                            invocationOptions.StandardOutputCallback?.Invoke(path);
                        }
                        return;
                    }
                    var configIndex = Array.IndexOf(args, "--configfile");
                    if (configIndex >= 0)
                    {
                        var config = new FileInfo(args[configIndex + 1]);
                        settings = Settings.LoadSpecificSettings(config.Directory!.FullName, config.Name);
                    }
                    var feed = Assert.Single(new PackageSourceProvider(settings).LoadPackageSources(), source => source.IsEnabled);
                    var exactMatch = args.Contains("--exact-match");
                    if (exactMatch)
                    {
                        Assert.Equal(selectedSource, feed.Source);
                    }
                    invocationOptions.StandardOutputCallback?.Invoke(JsonSerializer.Serialize(new
                    {
                        version = 2,
                        searchResult = new[]
                        {
                            new
                            {
                                sourceName = feed.Name,
                                packages = new[]
                                {
                                    new
                                    {
                                        id = "Acme.Hosting.Redis",
                                        latestVersion = exactMatch || feed.Source != selectedSource ? "1.0.0" : "2.0.0"
                                    }
                                }
                            }
                        }
                    }));
                }
            };
        });
        if (!sdkSourceNames)
        {
            services.AddSingleton<INuGetPackageCache>(cache);
        }
        services.AddSingleton<IAppHostProjectFactory>(factory);
        using var provider = services.BuildServiceProvider();
        var versionOption = requestedVersion is null ? string.Empty : $" --version {requestedVersion}";

        var exitCode = await provider.GetRequiredService<RootCommand>()
            .Parse($"add --apphost \"{appHostFile.FullName}\"{versionOption}")
            .InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.NotNull(added);
        Assert.Equal(expectedVersion, added.PackageVersion);
        Assert.Equal(selectedSource, added.Source);
        Assert.Equal("Acme.Hosting.Redis", added.SourcePackagePattern);
        Assert.Equal([selectedSource],
            NuGetTestHelper.GetEligiblePackageSources(workspace.Path, added.PackageId));
        Assert.Equal(["first", "second"],
            Assert.Single(interaction.GroupedSelectionPromptCalls).Select(choice => choice.Group!.Label).Order());
        Assert.Equal(2, interaction.DisplayedRenderables.Count);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AddCommandPrompter_ConfiguredSourcesExplainBeforeSelectionDespiteAmbientDuplicates(bool versions, bool ambientFirst)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var cache = new FakeNuGetPackageCache();
        var implicitChannel = PackageChannel.CreateImplicitChannel(cache, new TestFeatures(), NullLogger.Instance);
        var configuredChannel = new PackageChannel("integration:team", PackageChannelQuality.Both,
            [new PackageMapping("Aspire.Hosting.*", PackageSources.NuGetOrg)], cache, new TestFeatures(), NullLogger.Instance)
        {
            IntegrationSource = new IntegrationSourceConfiguration
            {
                Name = "team",
                Source = PackageSources.NuGetOrg,
                Patterns = ["Aspire.Hosting.*"]
            }
        };
        (string FriendlyName, NuGetPackage Package, PackageChannel Channel)[] packages =
        [
            ("redis", new() { Id = "Aspire.Hosting.Redis", Version = "1.0.0", Source = PackageSources.NuGetOrg }, implicitChannel),
            ("redis", new() { Id = "Aspire.Hosting.Redis", Version = "1.0.0", Source = PackageSources.NuGetOrg }, configuredChannel),
            ("redis", new() { Id = "Aspire.Hosting.Redis", Version = "2.0.0", Source = "https://example.test/ambient" }, implicitChannel)
        ];
        if (!ambientFirst)
        {
            (packages[0], packages[1]) = (packages[1], packages[0]);
        }
        var interaction = new TestInteractionService();
        interaction.PromptForSelectionCallback = (_, choices, _, _) =>
        {
            Assert.Single(interaction.DisplayedRenderables);
            Assert.Collection(interaction.DisplayedMessages,
                message =>
                {
                    Assert.Equal(KnownEmojis.Information, message.Emoji);
                    Assert.Equal(AddCommandStrings.IntegrationSourceExplanation, message.Message);
                },
                message =>
                {
                    Assert.Equal(KnownEmojis.PoliceCarLight, message.Emoji);
                    Assert.Equal($"[yellow]{SharedCommandStrings.SourceTrustWarning}[/]", message.Message);
                });
            Assert.Equal(PackageSources.NuGetOrg,
                choices.Cast<(string FriendlyName, NuGetPackage Package, PackageChannel Channel)>().First().Package.Source);
            var selected = Assert.Single(
                choices.Cast<(string FriendlyName, NuGetPackage Package, PackageChannel Channel)>(),
                package => package.Package.Source == PackageSources.NuGetOrg);
            Assert.Same(configuredChannel, selected.Channel);
            var configuredChoice = Assert.Single(Assert.Single(interaction.GroupedSelectionPromptCalls),
                choice => choice.Group?.Id == AddCommandPrompter.GetSourceIdentity(selected));
            Assert.Equal("team", configuredChoice.Group!.Label);
            return selected;
        };
        var prompter = new AddCommandPrompter(interaction, workspace.CreateExecutionContext());

        if (versions)
        {
            await prompter.PromptForIntegrationVersionAsync(packages, null, TestContext.Current.CancellationToken);
        }
        else
        {
            await prompter.PromptForIntegrationAsync(packages, TestContext.Current.CancellationToken);
        }
    }

    [Theory]
    [InlineData(false, false, true, true)]
    [InlineData(true, false, true, true)]
    [InlineData(false, true, true, true)]
    [InlineData(true, true, true, true)]
    [InlineData(false, true, false, true)]
    [InlineData(true, true, false, true)]
    [InlineData(false, false, true, false)]
    [InlineData(true, false, true, false)]
    [InlineData(false, true, true, false)]
    [InlineData(true, true, true, false)]
    public async Task AddCommand_NativeSourceSelectionPreservesAmbientPolicy(bool versions, bool mappingEnabled, bool installSucceeds, bool configuredSources)
    {
        const string packageId = "Acme.Hosting.Redis";
        const string selectedSource = "https://example.test/second";
        const string sdkSource = "https://example.test/sdk";
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var appHostFile = new FileInfo(Path.Combine(workspace.Path, "AppHost.csproj"));
        File.WriteAllText(appHostFile.FullName, "<Project />");
        File.WriteAllText(Path.Combine(workspace.Path, AspireConfigFile.FileName), configuredSources ? """
            {
              "integrationSources": {
                "default": {"enabled": false},
                "first": {"source": "https://example.test/first", "patterns": ["Acme.Hosting.*"]},
                "second": {"source": "https://example.test/second", "patterns": ["Acme.Hosting.*"]}
              }
            }
            """ : "{}");
        var configPath = Path.Combine(workspace.Path, "nuget.config");
        var ambientSources = configuredSources ? string.Empty : """
                <add key="first" value="https://example.test/first" />
                <add key="second" value="https://example.test/second" />
            """;
        var ambientMappings = configuredSources ? string.Empty : """
                <packageSource key="first"><package pattern="Acme.Hosting.*" /></packageSource>
                <packageSource key="second"><package pattern="Acme.Hosting.*" /></packageSource>
            """;
        var mappings = mappingEnabled ? $$"""
              <packageSourceMapping>
                <clear />
                <packageSource key="sdk"><package pattern="Aspire*" /></packageSource>
                <packageSource key="public"><package pattern="*" /></packageSource>
            {{ambientMappings}}
              </packageSourceMapping>
            """ : string.Empty;
        File.WriteAllText(configPath, $$"""
            <configuration>
              <packageSources>
                <clear />
                <add key="sdk" value="{{sdkSource}}" />
                <add key="public" value="{{PackageSources.NuGetOrg}}" />
            {{ambientSources}}
              </packageSources>
            {{mappings}}
            </configuration>
            """);
        var originalContent = File.ReadAllBytes(configPath);
        string[] expectedSources = configuredSources
            ? [sdkSource, PackageSources.NuGetOrg, selectedSource]
            : [sdkSource, PackageSources.NuGetOrg, "https://example.test/first", selectedSource];
        var interaction = new TestInteractionService
        {
            PromptForSelectionCallback = (prompt, choices, _, _) =>
            {
                Assert.Equal(versions
                    ? string.Format(CultureInfo.CurrentCulture, AddCommandStrings.SelectAVersionOfPackage, packageId)
                    : AddCommandStrings.SelectAnIntegrationToAdd, prompt);
                return choices.Cast<(string FriendlyName, NuGetPackage Package, PackageChannel Channel)>()
                    .Single(package => package.Package.Source == selectedSource);
            }
        };
        Task<IEnumerable<NuGetPackage>> GetPackages(FileInfo? config)
        {
            var sources = XDocument.Load(config?.FullName ?? configPath).Root!.Element("packageSources")!.Elements("add")
                .Select(element => element.Attribute("value")!.Value)
                .Where(source => source is "https://example.test/first" or selectedSource);
            return Task.FromResult<IEnumerable<NuGetPackage>>(
                sources.Select(source => new NuGetPackage { Id = packageId, Version = source == selectedSource ? "2.0.0" : "1.0.0", Source = source }).ToArray());
        }
        var cache = new FakeNuGetPackageCache
        {
            GetPackagesAsyncCallback = (_, _, _, _, config, _, _) => GetPackages(config),
            GetIntegrationPackagesAsyncCallback = (_, _, config, _) => GetPackages(config)
        };
        AddPackageContext? added = null;
        var policyValidated = false;
        var factory = new TestAppHostProjectFactory
        {
            LanguageId = KnownLanguageId.CSharp,
            AddPackageAsyncCallback = (context, _) =>
            {
                added = context;
                Assert.Null(context.Source);
                Assert.Null(context.SourcePackagePattern);
                var settings = NuGetTestHelper.LoadSettings(workspace.Path);
                var sources = new PackageSourceProvider(settings).LoadPackageSources().Where(source => source.IsEnabled).ToArray();
                Assert.Equal(expectedSources, sources.Select(source => source.Source));
                Assert.Equal(configuredSources ? "aspire-integration-second" : "second",
                    Assert.Single(sources, source => source.Source == selectedSource).Name);
                if (mappingEnabled)
                {
                    string[] eligibleSources = configuredSources ? [selectedSource] : ["https://example.test/first", selectedSource];
                    Assert.Equal(eligibleSources, NuGetTestHelper.GetEligiblePackageSources(workspace.Path, packageId));
                    Assert.Equal([sdkSource], NuGetTestHelper.GetEligiblePackageSources(workspace.Path, "Aspire.AppHost.Sdk"));
                    Assert.Equal([PackageSources.NuGetOrg], NuGetTestHelper.GetEligiblePackageSources(workspace.Path, "Newtonsoft.Json"));
                }
                else
                {
                    Assert.Empty(new PackageSourceMappingProvider(settings).GetPackageSourceMappingItems());
                }
                policyValidated = true;
                return Task.FromResult(installSucceeds);
            }
        };
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateInteractiveHostEnvironment();
            options.InteractionServiceFactory = _ => interaction;
            options.NuGetClientFactory = _ => NuGetTestHelper.CreateClient();
            options.AddCommandPrompterFactory = provider => new AddCommandPrompter(provider.GetRequiredService<IInteractionService>(), provider.GetRequiredService<CliExecutionContext>());
        });
        services.AddSingleton<INuGetPackageCache>(cache);
        services.AddSingleton<IAppHostProjectFactory>(factory);
        using var provider = services.BuildServiceProvider();
        var integrationArgument = versions ? packageId : string.Empty;

        var exitCode = await provider.GetRequiredService<RootCommand>()
            .Parse($"add {integrationArgument} --apphost \"{appHostFile.FullName}\"").InvokeAsync().DefaultTimeout();

        if (installSucceeds)
        {
            Assert.True(interaction.DisplayedErrors.Count == 0, string.Join(Environment.NewLine, interaction.DisplayedErrors));
        }
        Assert.Equal(installSucceeds ? CliExitCodes.Success : CliExitCodes.FailedToAddPackage, exitCode);
        Assert.NotNull(added);
        Assert.True(policyValidated);
        Assert.Equal(packageId, added.PackageId);
        Assert.Equal("2.0.0", added.PackageVersion);
        if (installSucceeds && configuredSources)
        {
            Assert.Equal(expectedSources,
                new PackageSourceProvider(NuGetTestHelper.LoadSettings(workspace.Path)).LoadPackageSources()
                    .Where(source => source.IsEnabled).Select(source => source.Source));
        }
        else
        {
            Assert.Equal(originalContent, await File.ReadAllBytesAsync(configPath));
        }
    }

    [Theory]
    [InlineData(false, "'aspire add <package-id> --source <source>'")]
    [InlineData(true, "'aspire add Aspire.Hosting.Redis --version <version> --source <source>'")]
    public async Task AddCommandPrompter_WhenPickerIsUnavailable_ShowsHowToSelectFromMultipleSources(bool versions, string expectedInvocation)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var cache = new FakeNuGetPackageCache();
        var firstChannel = PackageChannel.CreateExplicitChannel("first", PackageChannelQuality.Both,
            [new PackageMapping("Aspire*", "https://example.test/first")], cache, new TestFeatures(), NullLogger.Instance);
        var secondChannel = PackageChannel.CreateExplicitChannel("second", PackageChannelQuality.Both,
            [new PackageMapping("Aspire*", "https://example.test/second")], cache, new TestFeatures(), NullLogger.Instance);
        (string FriendlyName, NuGetPackage Package, PackageChannel Channel)[] packages =
        [
            ("redis", new() { Id = "Aspire.Hosting.Redis", Version = "1.0.0", Source = "https://example.test/first" }, firstChannel),
            ("redis", new() { Id = "Aspire.Hosting.Redis", Version = "1.0.0", Source = "https://example.test/second" }, secondChannel)
        ];
        var interaction = new TestInteractionService { SupportsSelectionPrompts = false };
        var prompter = new AddCommandPrompter(interaction, workspace.CreateExecutionContext());
        var cancellationToken = TestContext.Current.CancellationToken;

        await Assert.ThrowsAsync<NonInteractiveException>(() => versions
            ? prompter.PromptForIntegrationVersionAsync(packages, null, cancellationToken)
            : prompter.PromptForIntegrationAsync(packages, cancellationToken));

        var prompt = versions ? "Select a version of Aspire.Hosting.Redis:" : "Select an integration to add:";
        Assert.Equal($"Cannot show the selection prompt: {prompt}\nUse {expectedInvocation} or rerun in an interactive terminal with ANSI support.",
            Assert.Single(interaction.DisplayedErrors).ReplaceLineEndings("\n"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AddCommandPrompter_DuplicateSourceNamesRemainSelectableInFlatClients(bool versions)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var cache = new FakeNuGetPackageCache();
        var firstChannel = PackageChannel.CreateExplicitChannel("team", PackageChannelQuality.Both,
            [new PackageMapping("Aspire*", "https://example.test/first")], cache, new TestFeatures(), NullLogger.Instance);
        var secondChannel = PackageChannel.CreateExplicitChannel("team", PackageChannelQuality.Both,
            [new PackageMapping("Aspire*", "https://example.test/second")], cache, new TestFeatures(), NullLogger.Instance);
        (string FriendlyName, NuGetPackage Package, PackageChannel Channel)[] packages =
        [
            ("redis", new() { Id = "Aspire.Hosting.Redis", Version = "1.0.0", Source = "https://example.test/first" }, firstChannel),
            ("redis", new() { Id = "Aspire.Hosting.Redis", Version = "1.0.0", Source = "https://example.test/second" }, secondChannel)
        ];
        var interaction = new TestInteractionService
        {
            PromptForSelectionCallback = (_, choices, formatter, _) =>
            {
                var byLabel = choices.Cast<object>().ToDictionary(choice => formatter(choice));
                return byLabel.Last().Value;
            }
        };
        var prompter = new AddCommandPrompter(interaction, workspace.CreateExecutionContext());

        var selected = versions
            ? await prompter.PromptForIntegrationVersionAsync(packages, null, CancellationToken.None)
            : await prompter.PromptForIntegrationAsync(packages, CancellationToken.None);

        Assert.Same(secondChannel, selected.Channel);
        Assert.Equal(packages.Select(AddCommandPrompter.GetSourceIdentity),
            Assert.Single(interaction.GroupedSelectionPromptCalls).Select(choice => choice.Group!.Id));
        Assert.All(Assert.Single(interaction.GroupedSelectionPromptCalls), choice => Assert.Equal("team", choice.Group!.Label));
    }

    [Theory]
    [InlineData("integration list --format Json", false)]
    [InlineData("integration list --format Json", true)]
    [InlineData("integration search redis --format Json", false)]
    [InlineData("integration search redis --format Json", true)]
    [InlineData("add Acme.Hosting.Redis --version 1.0.0", false)]
    [InlineData("add Acme.Hosting.Redis --version 1.0.0", true)]
    public async Task IntegrationCommandsPreserveHealthyResultsWhenLocalSourceIsUnavailable(string commandLine, bool filterPolyglot)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var appHostFile = new FileInfo(Path.Combine(workspace.Path, "apphost.ts"));
        File.WriteAllText(appHostFile.FullName, string.Empty);
        File.WriteAllText(Path.Combine(workspace.Path, AspireConfigFile.FileName), $$"""
            {
              "integrationSources": {
                "default": {"enabled": false},
                "team": {"source": "https://example.test/team", "patterns": ["Acme.Hosting.*"]},
                "missing": {
                  "source": {{JsonSerializer.Serialize(Path.Combine(workspace.Path, "missing"))}},
                  "patterns": ["Other.Hosting.*"]
                }
              }
            }
            """);
        var rawJson = string.Empty;
        var interactionService = new TestInteractionService();
        interactionService.DisplayRawTextCallback = text =>
        {
            Assert.Single(interactionService.DisplayedMessages);
            rawJson = text;
        };
        var cache = new FakeNuGetPackageCache
        {
            GetPackagesAsyncCallback = (_, _, _, _, _, _, _) => Task.FromResult<IEnumerable<NuGetPackage>>(
                [new() { Id = "Acme.Hosting.Redis", Version = "1.0.0", Source = "https://example.test/team" }])
        };
        AddPackageContext? added = null;
        var factory = new TestTypeScriptStarterProjectFactory((_, _, _) => Task.FromResult(true));
        factory.Project.AddPackageAsyncCallback = (context, _) =>
        {
            added = context;
            return Task.FromResult(true);
        };
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateNonInteractiveHostEnvironment();
            options.InteractionServiceFactory = _ => interactionService;
            options.NuGetClientFactory = _ => NuGetTestHelper.CreateClient();
            options.EnabledFeatures = filterPolyglot ? [KnownFeatures.PolyglotIntegrationFilterEnabled] : [];
        });
        services.AddSingleton<INuGetPackageCache>(cache);
        services.AddSingleton<IAppHostProjectFactory>(factory);
        using var provider = services.BuildServiceProvider();

        var exitCode = await provider.GetRequiredService<RootCommand>()
            .Parse($"{commandLine} --apphost \"{appHostFile.FullName}\"")
            .InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Empty(interactionService.DisplayedErrors);
        var warning = Assert.Single(interactionService.DisplayedMessages, message =>
            message.Message == "[yellow]Failed to search NuGet source 'missing'. Some integrations may be missing. Check the source configuration and authentication. See the CLI logs for details.[/]");
        Assert.Equal(ConsoleOutput.Error, warning.ConsoleOverride);
        if (commandLine.StartsWith("add ", StringComparison.Ordinal))
        {
            Assert.NotNull(added);
            Assert.Equal("Acme.Hosting.Redis", added.PackageId);
            Assert.Equal("1.0.0", added.PackageVersion);
            Assert.Empty(rawJson);
        }
        else
        {
            Assert.Null(added);
            Assert.Equal([("acme-hosting-redis", "Acme.Hosting.Redis", "1.0.0")], ReadIntegrationResults(rawJson));
        }
    }

    [Theory]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public async Task AddCommandWarnsAboutFailedFeedsBeforeSelection(bool filterPolyglot, bool hasPackages, bool cancelSelection)
    {
        const string warningText = "[yellow]Failed to search NuGet source 'private[[feed]]'. Some integrations may be missing. Check the source configuration and authentication. See the CLI logs for details.[/]";
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var appHostFile = new FileInfo(Path.Combine(workspace.Path, "apphost.ts"));
        File.WriteAllText(appHostFile.FullName, string.Empty);
        File.WriteAllText(Path.Combine(workspace.Path, AspireConfigFile.FileName), """
            {
              "integrationSources": {
                "default": {"enabled": false},
                "public": {"source": "https://example.test/public", "patterns": ["Acme.Hosting.*"]},
                "private": {"source": "https://example.test/private", "patterns": ["Other.Hosting.*"]}
              }
            }
            """);
        var interactionService = new TestInteractionService();
        var telemetrySink = new TestSink();
        var prompted = false;
        var added = false;
        var cache = new FakeNuGetPackageCache
        {
            SearchFailedSources = ["private[feed]", "private[feed]"],
            GetPackagesAsyncCallback = (_, query, _, _, _, _, _) =>
            {
                Assert.Equal(0, interactionService.DisplayedMessages.Count(message => message.Message == warningText));
                return Task.FromResult<IEnumerable<NuGetPackage>>(hasPackages && (query == "Acme.Hosting." || query == "tags:polyglot")
                    ? [new() { Id = "Acme.Hosting.Redis", Version = "1.0.0", Source = "https://example.test/public" }]
                    : []);
            }
        };
        var factory = new TestTypeScriptStarterProjectFactory((_, _, _) => Task.FromResult(true));
        factory.Project.AddPackageAsyncCallback = (_, _) =>
        {
            Assert.True(prompted);
            added = true;
            return Task.FromResult(true);
        };
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateInteractiveHostEnvironment();
            options.InteractionServiceFactory = _ => interactionService;
            options.NuGetClientFactory = _ => NuGetTestHelper.CreateClient();
            options.TelemetryFactory = _ => TestTelemetryHelper.CreateInitializedTelemetry(telemetrySink);
            options.EnabledFeatures = filterPolyglot ? [KnownFeatures.PolyglotIntegrationFilterEnabled] : [];
            options.AddCommandPrompterFactory = sp => new TestAddCommandPrompter(sp.GetRequiredService<IInteractionService>(), sp.GetRequiredService<CliExecutionContext>())
            {
                PromptForIntegrationCallback = packages =>
                {
                    var warning = Assert.Single(interactionService.DisplayedMessages, message => message.Message == warningText);
                    Assert.Equal(warningText, warning.Message);
                    Assert.Equal(ConsoleOutput.Error, warning.ConsoleOverride);
                    prompted = true;
                    if (cancelSelection)
                    {
                        throw new OperationCanceledException();
                    }

                    return Assert.Single(packages);
                }
            };
        });
        services.AddSingleton<INuGetPackageCache>(cache);
        services.AddSingleton<IAppHostProjectFactory>(factory);
        using var provider = services.BuildServiceProvider();

        var exitCode = await provider.GetRequiredService<AddCommand>()
            .Parse($"add --apphost \"{appHostFile.FullName}\"").InvokeAsync().DefaultTimeout();

        Assert.Equal(
            !hasPackages ? CliExitCodes.FailedToAddPackage : cancelSelection ? CliExitCodes.Cancelled : CliExitCodes.Success,
            exitCode);
        Assert.Equal(hasPackages, prompted);
        Assert.Equal(hasPackages && !cancelSelection, added);
        var warning = Assert.Single(interactionService.DisplayedMessages, message => message.Message == warningText);
        Assert.Equal(ConsoleOutput.Error, warning.ConsoleOverride);
        Assert.Equal(hasPackages ? [] : [AddCommandStrings.IntegrationSearchIncomplete], interactionService.DisplayedErrors);
        Assert.Equal(hasPackages ? [] : [AddCommandStrings.IntegrationSearchIncomplete], TestTelemetryHelper.GetRecordedErrors(telemetrySink));
    }

    [Theory]
    [InlineData("add")]
    [InlineData("add --version 1.0.0")]
    public async Task AddCommandNonInteractiveRequiresIntegrationName(string commandLine)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var interactionService = new TestInteractionService();
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateNonInteractiveHostEnvironment();
            options.InteractionServiceFactory = _ => interactionService;
            options.ProjectLocatorFactory = _ => new TestProjectLocator
            {
                UseOrFindAppHostProjectFileWithBehaviorAsyncCallback = (_, _, _, _) =>
                    throw new InvalidOperationException("An unnamed non-interactive add must fail before locating or modifying a project.")
            };
        });
        using var provider = services.BuildServiceProvider();

        var exitCode = await provider.GetRequiredService<AddCommand>().Parse(commandLine).InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.InvalidCommand, exitCode);
        Assert.Equal([AddCommandStrings.NonInteractiveRequiresIntegrationName], interactionService.DisplayedErrors);
    }

    [Theory]
    [InlineData("integration list", false)]
    [InlineData("integration search redis", false)]
    [InlineData("integration list --format Json", false)]
    [InlineData("integration search redis --format Json", false)]
    [InlineData("integration list", true)]
    [InlineData("integration search redis", true)]
    [InlineData("integration list --format Json", true)]
    [InlineData("integration search redis --format Json", true)]
    public async Task IntegrationDiscoveryDisplaysWarningAfterSearchCompletes(string commandLine, bool sourceFailed)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        File.WriteAllText(Path.Combine(workspace.Path, AspireConfigFile.FileName), """
            {"integrationSources":{"default":{"enabled":false},"team":{"source":"https://example.test/team","patterns":["Acme.Hosting.*"]}}}
            """);
        var interactionService = new TestInteractionService();
        interactionService.DisplayRawTextCallback = _ => Assert.Single(interactionService.DisplayedMessages);
        var cache = new FakeNuGetPackageCache
        {
            SearchLimitReached = !sourceFailed,
            SearchFailedSources = sourceFailed ? ["private-feed"] : [],
            GetPackagesAsyncCallback = (_, _, _, _, _, _, _) =>
            {
                Assert.Empty(interactionService.DisplayedMessages);
                return Task.FromResult<IEnumerable<NuGetPackage>>(
                    [new() { Id = "Acme.Hosting.Redis", Version = "1.0.0", Source = "https://example.test/team" }]);
            }
        };
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.InteractionServiceFactory = _ => interactionService;
        });
        services.AddSingleton<Aspire.Cli.NuGet.INuGetPackageCache>(cache);
        using var provider = services.BuildServiceProvider();

        var exitCode = await provider.GetRequiredService<RootCommand>()
            .Parse(commandLine).InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        var warning = Assert.Single(interactionService.DisplayedMessages);
        Assert.Equal(ConsoleOutput.Error, warning.ConsoleOverride);
        Assert.Equal(
            sourceFailed
                ? "[yellow]Failed to search NuGet source 'private-feed'. Some integrations may be missing. Check the source configuration and authentication. See the CLI logs for details.[/]"
                : "[yellow]NuGet search results may be incomplete because the limit of 4000 packages per feed was reached. Use narrower integration source patterns.[/]",
            warning.Message);
    }

    [Theory]
    [InlineData("Contoso.*", false)]
    [InlineData("*", false)]
    [InlineData("Existing.*", false)]
    [InlineData("*", true)]
    public async Task AddCommandReusesExistingAuthenticatedIntegrationAlias(string existingPattern, bool useNuGetOrg)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var source = useNuGetOrg ? PackageSources.NuGetOrg : "https://example.com/team";
        var sourceKey = useNuGetOrg ? "nuget.org" : "company-feed";
        var appHostFile = new FileInfo(Path.Combine(workspace.Path, "apphost.ts"));
        File.WriteAllText(appHostFile.FullName, string.Empty);
        File.WriteAllText(Path.Combine(workspace.Path, AspireConfigFile.FileName), $$"""
            {
              "integrationSources": {
                "default": {"enabled": false},
                "team": {"source": "{{source}}", "patterns": ["Contoso.Hosting.*"]}
              }
            }
            """);
        var configPath = Path.Combine(workspace.Path, "nuget.config");
        File.WriteAllText(configPath, $$"""
            <configuration>
              <packageSources>
                <clear />
                <add key="{{sourceKey}}" value="{{source}}" />
                <add key="sdk" value="https://example.com/sdk" />
              </packageSources>
              <packageSourceCredentials>
                <{{sourceKey}}><add key="Username" value="user" /><add key="ClearTextPassword" value="test-password" /></{{sourceKey}}>
              </packageSourceCredentials>
              <packageSourceMapping>
                <clear />
                <packageSource key="{{sourceKey}}"><package pattern="{{existingPattern}}" /></packageSource>
                <packageSource key="sdk"><package pattern="Aspire*" /></packageSource>
              </packageSourceMapping>
            </configuration>
            """);
        var original = await File.ReadAllBytesAsync(configPath);
        var cache = new FakeNuGetPackageCache
        {
            GetPackagesAsyncCallback = (_, _, _, _, _, _, _) => Task.FromResult<IEnumerable<NuGetPackage>>(
                [new() { Id = "Contoso.Hosting.One", Version = "1.0.0", Source = source }])
        };
        AddPackageContext? added = null;
        var factory = new TestTypeScriptStarterProjectFactory((_, _, _) => Task.FromResult(true));
        factory.Project.AddPackageAsyncCallback = (context, _) =>
        {
            added = context;
            return Task.FromResult(true);
        };
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateNonInteractiveHostEnvironment();
            options.NuGetClientFactory = _ => NuGetTestHelper.CreateClient();
        });
        services.AddSingleton<Aspire.Cli.NuGet.INuGetPackageCache>(cache);
        services.AddSingleton<IAppHostProjectFactory>(factory);
        using var provider = services.BuildServiceProvider();

        var exitCode = await provider.GetRequiredService<AddCommand>()
            .Parse($"add Contoso.Hosting.One --apphost \"{appHostFile.FullName}\" --version 1.0.0").InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.NotNull(added);
        Assert.Equal("Contoso.Hosting.One", added.PackageId);
        Assert.Equal([source], NuGetTestHelper.GetEligiblePackageSources(workspace.Path, added.PackageId));
        Assert.Equal([source], NuGetTestHelper.GetEligiblePackageSources(workspace.Path, existingPattern.TrimEnd('*') + "Dependency"));
        Assert.Equal(["https://example.com/sdk"], NuGetTestHelper.GetEligiblePackageSources(workspace.Path, "Aspire.Hosting.Redis"));
        var settings = NuGetTestHelper.LoadSettings(workspace.Path);
        var configuredSources = new PackageSourceProvider(settings).LoadPackageSources().ToArray();
        Assert.Equal([sourceKey, "sdk"], configuredSources.Select(static configuredSource => configuredSource.Name));
        var configuredSource = Assert.Single(configuredSources, configuredSource => configuredSource.Name == sourceKey);
        Assert.NotNull(configuredSource.Credentials);
        Assert.Equal("user", configuredSource.Credentials.Username);
        Assert.Equal("test-password", configuredSource.Credentials.PasswordText);
        var mapping = Assert.Single(new PackageSourceMappingProvider(settings).GetPackageSourceMappingItems(),
            mapping => mapping.Key == sourceKey);
        Assert.Equal(existingPattern == "Existing.*" ? [existingPattern, added.PackageId] : [existingPattern],
            mapping.Patterns.Select(static pattern => pattern.Pattern));
        if (existingPattern != "Existing.*")
        {
            Assert.Equal(original, await File.ReadAllBytesAsync(configPath));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AddCommandPreservesConfiguredFeedsAcrossSequentialIntegrationAdds(bool hasMappings)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var appHostFile = new FileInfo(Path.Combine(workspace.Path, "apphost.ts"));
        File.WriteAllText(appHostFile.FullName, string.Empty);
        File.WriteAllText(Path.Combine(workspace.Path, AspireConfigFile.FileName), """
            {"integrationSources":{
              "default":{"enabled":false},
              "team":{"source":"https://example.com/team","patterns":["Contoso.*"]},
              "other":{"source":"https://example.com/other","patterns":["Fabrikam.*"]}
            }}
            """);
        File.WriteAllText(Path.Combine(workspace.Path, "nuget.config"), $$"""
            <configuration>
              <packageSources>
                <clear />
                <add key="sdk" value="https://example.com/sdk" />
                <add key="public" value="https://example.com/public" />
              </packageSources>
              {{(hasMappings ? """
              <packageSourceMapping>
                <clear />
                <packageSource key="sdk"><package pattern="Aspire*" /></packageSource>
                <packageSource key="public"><package pattern="*" /></packageSource>
              </packageSourceMapping>
              """ : "")}}
            </configuration>
            """);
        var cache = new FakeNuGetPackageCache
        {
            GetPackagesAsyncCallback = (_, query, filter, _, _, _, _) =>
            {
                var (id, source) = query switch
                {
                    "Contoso." => ("Contoso.Hosting.One", "https://example.com/team"),
                    "Fabrikam." => ("Fabrikam.Hosting.Two", "https://example.com/other"),
                    _ => throw new InvalidOperationException($"Unexpected integration query: {query}")
                };
                Assert.True(filter!(id));
                return Task.FromResult<IEnumerable<NuGetPackage>>(query == "Contoso."
                    ? [new() { Id = id, Version = "1.0.0", Source = source },
                       new() { Id = "Contoso.Hosting.Three", Version = "1.0.0", Source = source }]
                    : [new() { Id = id, Version = "1.0.0", Source = source }]);
            }
        };
        var added = new List<string>();
        var factory = new TestTypeScriptStarterProjectFactory((_, _, _) => Task.FromResult(true));
        factory.Project.AddPackageAsyncCallback = (context, _) =>
        {
            added.Add(context.PackageId);
            return Task.FromResult(true);
        };
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateNonInteractiveHostEnvironment();
            options.NuGetClientFactory = _ => NuGetTestHelper.CreateClient();
        });
        services.AddSingleton<Aspire.Cli.NuGet.INuGetPackageCache>(cache);
        services.AddSingleton<IAppHostProjectFactory>(factory);
        using var provider = services.BuildServiceProvider();
        var configurations = new XElement("configurations");

        foreach (var id in new[] { "Contoso.Hosting.One", "Fabrikam.Hosting.Two", "Contoso.Hosting.Three" })
        {
            var exitCode = await provider.GetRequiredService<AddCommand>()
                .Parse($"add {id} --apphost \"{appHostFile.FullName}\" --version 1.0.0").InvokeAsync().DefaultTimeout();

            Assert.Equal(CliExitCodes.Success, exitCode);
            var expectedSources = new List<string> { "https://example.com/sdk", "https://example.com/public", "https://example.com/team" };
            if (added.Count >= 2)
            {
                expectedSources.Add("https://example.com/other");
            }
            foreach (var packageId in added)
            {
                Assert.Equal(hasMappings
                        ? [packageId.StartsWith("Contoso.", StringComparison.Ordinal) ? "https://example.com/team" : "https://example.com/other"]
                        : expectedSources.Order(StringComparer.Ordinal).ToArray(),
                    NuGetTestHelper.GetEligiblePackageSources(workspace.Path, packageId));
            }
            configurations.Add(new XElement(id, XDocument.Load(Path.Combine(workspace.Path, "nuget.config")).Root));
        }

        Assert.Equal(["Contoso.Hosting.One", "Fabrikam.Hosting.Two", "Contoso.Hosting.Three"], added);
        await Verify(configurations.ToString(), "xml").UseParameters(hasMappings);
    }

    [Theory]
    [InlineData("aspire-integration-team")]
    [InlineData("ASPIRE-INTEGRATION-TEAM")]
    public async Task AddCommandRejectsIntegrationSourceKeyCollisionsWithoutChangingNuGetConfig(string existingKey)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var appHostFile = new FileInfo(Path.Combine(workspace.Path, "apphost.ts"));
        File.WriteAllText(appHostFile.FullName, string.Empty);
        File.WriteAllText(Path.Combine(workspace.Path, AspireConfigFile.FileName), """
            {"integrationSources":{"default":{"enabled":false},"team":{"source":"https://example.com/team","patterns":["Acme.*"]}}}
            """);
        var configPath = Path.Combine(workspace.Path, "nuget.config");
        var original = $$"""
            <configuration>
              <packageSources>
                <clear />
                <add key="{{existingKey}}" value="https://example.com/different" />
              </packageSources>
            </configuration>
            """;
        File.WriteAllText(configPath, original);
        var cache = new FakeNuGetPackageCache
        {
            GetPackagesAsyncCallback = (_, _, _, _, _, _, _) =>
                Task.FromResult<IEnumerable<NuGetPackage>>(
                    [new() { Id = "Acme.Hosting.Redis", Version = "1.0.0", Source = "https://example.com/team" }])
        };
        var added = false;
        var factory = new TestTypeScriptStarterProjectFactory((_, _, _) => Task.FromResult(true));
        factory.Project.AddPackageAsyncCallback = (_, _) =>
        {
            added = true;
            return Task.FromResult(true);
        };
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateNonInteractiveHostEnvironment();
            options.NuGetClientFactory = _ => NuGetTestHelper.CreateClient();
        });
        services.AddSingleton<Aspire.Cli.NuGet.INuGetPackageCache>(cache);
        services.AddSingleton<IAppHostProjectFactory>(factory);
        using var provider = services.BuildServiceProvider();

        var exitCode = await provider.GetRequiredService<AddCommand>()
            .Parse($"add Acme.Hosting.Redis --apphost \"{appHostFile.FullName}\" --version 1.0.0").InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.FailedToAddPackage, exitCode);
        Assert.False(added);
        Assert.Equal(original, File.ReadAllText(configPath));
    }

    [Fact]
    public async Task AddCommandUsesNamedLocalIntegrationSourceWithoutCreatingHiveConfig()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var appDirectory = workspace.CreateDirectory("AppHost");
        var appHostFile = new FileInfo(Path.Combine(appDirectory.FullName, "AppHost.csproj"));
        File.WriteAllText(appHostFile.FullName, "<Project />");
        var feed = workspace.CreateDirectory("team-packages");
        NuGetTestHelper.CreatePackage(feed, "Aspire.Hosting.Redis", "1.0.0", new Dictionary<string, string>());
        File.WriteAllText(Path.Combine(appDirectory.FullName, AspireConfigFile.FileName), $$"""
            {
              "integrationSources": {
                "default": {"enabled": false},
                "team": {
                  "source": {{JsonSerializer.Serialize(feed.FullName)}},
                  "patterns": ["Aspire.Hosting.*"]
                }
              }
            }
            """);
        var configPath = Path.Combine(workspace.Path, "nuget.config");
        File.WriteAllText(configPath, """
            <configuration>
              <packageSources>
                <clear />
                <add key="sdk" value="https://example.com/sdk" />
                <add key="public" value="https://api.nuget.org/v3/index.json" />
              </packageSources>
              <packageSourceMapping>
                <clear />
                <packageSource key="sdk"><package pattern="Aspire*" /></packageSource>
                <packageSource key="public"><package pattern="*" /></packageSource>
              </packageSourceMapping>
            </configuration>
            """);

        AddPackageContext? added = null;
        var factory = new TestAppHostProjectFactory
        {
            LanguageId = KnownLanguageId.CSharp,
            AddPackageAsyncCallback = (context, _) =>
            {
                added = context;
                return Task.FromResult(true);
            }
        };
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateNonInteractiveHostEnvironment();
            options.NuGetClientFactory = _ => NuGetTestHelper.CreateClient();
        });
        services.AddSingleton<IAppHostProjectFactory>(factory);
        using var provider = services.BuildServiceProvider();
        Assert.True(provider.GetRequiredService<Aspire.Cli.NuGet.BundleNuGetService>()
            .IsPackageSourceMappingEnabled(appDirectory, TestContext.Current.CancellationToken));

        var exitCode = await provider.GetRequiredService<AddCommand>()
            .Parse($"add Aspire.Hosting.Redis --apphost \"{appHostFile.FullName}\" --version 1.0.0")
            .InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.NotNull(added);
        Assert.Equal("Aspire.Hosting.Redis", added.PackageId);
        Assert.Equal("1.0.0", added.PackageVersion);
        Assert.Null(added.Source);
        Assert.Null(added.RequestedChannel);
        Assert.Equal(
            new[] { "AppHost.csproj", AspireConfigFile.FileName }.Order(StringComparer.Ordinal),
            appDirectory.EnumerateFiles().Select(file => file.Name).Order(StringComparer.Ordinal));
        Assert.Equal([feed.FullName], NuGetTestHelper.GetEligiblePackageSources(appDirectory.FullName, added.PackageId));
        Assert.Equal(["https://example.com/sdk"],
            NuGetTestHelper.GetEligiblePackageSources(appDirectory.FullName, "Aspire.Hosting.SqlServer"));
        Assert.Equal(["https://example.com/sdk"],
            NuGetTestHelper.GetEligiblePackageSources(appDirectory.FullName, "Aspire.AppHost.Sdk"));
        Assert.Equal([PackageSources.NuGetOrg],
            NuGetTestHelper.GetEligiblePackageSources(appDirectory.FullName, "Newtonsoft.Json"));
        await Verify(await File.ReadAllTextAsync(configPath), "xml")
            .AddScrubber(builder => builder.Replace(workspace.Path, "<workspace>").Replace('\\', '/'));
    }

    [Theory]
    [InlineData(false, KnownLanguageId.CSharp, "success")]
    [InlineData(true, KnownLanguageId.CSharp, "success")]
    [InlineData(false, KnownLanguageId.TypeScript, "success")]
    [InlineData(true, KnownLanguageId.TypeScript, "success")]
    [InlineData(false, KnownLanguageId.CSharp, "stop-failed")]
    [InlineData(true, KnownLanguageId.CSharp, "stop-failed")]
    [InlineData(false, KnownLanguageId.TypeScript, "stop-failed")]
    [InlineData(true, KnownLanguageId.TypeScript, "stop-failed")]
    [InlineData(false, KnownLanguageId.CSharp, "install-failed")]
    [InlineData(true, KnownLanguageId.CSharp, "install-failed")]
    [InlineData(false, KnownLanguageId.TypeScript, "install-failed")]
    [InlineData(true, KnownLanguageId.TypeScript, "install-failed")]
    [InlineData(false, KnownLanguageId.CSharp, "install-exception")]
    [InlineData(true, KnownLanguageId.CSharp, "install-exception")]
    [InlineData(false, KnownLanguageId.TypeScript, "install-exception")]
    [InlineData(true, KnownLanguageId.TypeScript, "install-exception")]
    [InlineData(false, KnownLanguageId.CSharp, "cancelled")]
    [InlineData(true, KnownLanguageId.CSharp, "cancelled")]
    [InlineData(false, KnownLanguageId.TypeScript, "cancelled")]
    [InlineData(true, KnownLanguageId.TypeScript, "cancelled")]
    [InlineData(false, KnownLanguageId.CSharp, "stop-conflict")]
    [InlineData(true, KnownLanguageId.CSharp, "stop-conflict")]
    [InlineData(false, KnownLanguageId.TypeScript, "stop-conflict")]
    [InlineData(true, KnownLanguageId.TypeScript, "stop-conflict")]
    [InlineData(false, KnownLanguageId.CSharp, "rollback-conflict")]
    [InlineData(true, KnownLanguageId.CSharp, "rollback-conflict")]
    [InlineData(false, KnownLanguageId.TypeScript, "rollback-conflict")]
    [InlineData(true, KnownLanguageId.TypeScript, "rollback-conflict")]
    [InlineData(false, KnownLanguageId.CSharp, "rollback-exception")]
    [InlineData(true, KnownLanguageId.CSharp, "rollback-exception")]
    [InlineData(false, KnownLanguageId.TypeScript, "rollback-exception")]
    [InlineData(true, KnownLanguageId.TypeScript, "rollback-exception")]
    public async Task AddCommandStagesNamedIntegrationSourceUntilInstallationSucceeds(bool existingConfiguration, string languageId, string outcome)
    {
        const string packageId = "Contoso.Hosting.One";
        const string teamSource = "https://example.test/team";
        const string oldSource = "https://example.test/old";
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var appDirectory = workspace.CreateDirectory("AppHost");
        var appHostFile = new FileInfo(Path.Combine(appDirectory.FullName,
            languageId == KnownLanguageId.CSharp ? "AppHost.csproj" : "apphost.ts"));
        File.WriteAllText(appHostFile.FullName, languageId == KnownLanguageId.CSharp ? "<Project />" : string.Empty);
        File.WriteAllText(Path.Combine(appDirectory.FullName, AspireConfigFile.FileName), $$"""
            {
              "integrationSources": {
                "default": {"enabled": false},
                "old": {"source": "{{oldSource}}", "enabled": false},
                "team": {"source": "{{teamSource}}", "patterns": ["Contoso.Hosting.*"]}
              }
            }
            """);
        var configPath = Path.Combine(appDirectory.FullName, "nuget.config");
        if (existingConfiguration)
        {
            File.WriteAllText(configPath, $$"""
                <configuration>
                  <packageSources>
                    <clear />
                    <add key="sdk" value="https://example.test/sdk" />
                    <add key="aspire-integration-old" value="{{oldSource}}" />
                  </packageSources>
                  <packageSourceMapping>
                    <clear />
                    <packageSource key="sdk"><package pattern="Aspire*" /></packageSource>
                    <packageSource key="aspire-integration-old">
                      <package pattern="{{packageId}}" />
                      <package pattern="Contoso.Hosting.Unrelated" />
                    </packageSource>
                  </packageSourceMapping>
                </configuration>
                """);
        }
        var originalContent = existingConfiguration ? await File.ReadAllBytesAsync(configPath) : null;
        byte[]? concurrentContent = null;
        var stopAttempted = false;
        var addAttempted = false;
        var interactionService = new TestInteractionService();
        var factory = new TestAppHostProjectFactory
        {
            LanguageId = languageId,
            CanHandleCallback = file => file.FullName == appHostFile.FullName,
            FindAndStopRunningInstanceAsyncCallback = async (_, _, cancellationToken) =>
            {
                stopAttempted = true;
                if (originalContent is null)
                {
                    Assert.False(File.Exists(configPath));
                }
                else
                {
                    Assert.Equal(originalContent, await File.ReadAllBytesAsync(configPath, cancellationToken));
                }
                if (outcome == "stop-conflict")
                {
                    await File.WriteAllTextAsync(configPath, "<configuration />\n<!-- Concurrent edit. -->", cancellationToken);
                    concurrentContent = await File.ReadAllBytesAsync(configPath, cancellationToken);
                }
                return outcome == "stop-failed" ? RunningInstanceResult.StopFailed : RunningInstanceResult.NoRunningInstance;
            },
            AddPackageAsyncCallback = async (context, cancellationToken) =>
            {
                addAttempted = true;
                Assert.True(stopAttempted);
                Assert.Equal(packageId, context.PackageId);
                Assert.Null(context.Source);
                var eligibleSources = NuGetTestHelper.GetEligiblePackageSources(appDirectory.FullName, packageId);
                Assert.Contains(teamSource, eligibleSources);
                if (existingConfiguration)
                {
                    Assert.Equal([teamSource], eligibleSources);
                    Assert.Equal([oldSource],
                        NuGetTestHelper.GetEligiblePackageSources(appDirectory.FullName, "Contoso.Hosting.Unrelated"));
                    Assert.Equal(["https://example.test/sdk"],
                        NuGetTestHelper.GetEligiblePackageSources(appDirectory.FullName, "Aspire.AppHost.Sdk"));
                }
                if (outcome is "rollback-conflict" or "rollback-exception")
                {
                    var proposedContent = await File.ReadAllTextAsync(configPath, cancellationToken);
                    await File.WriteAllTextAsync(configPath, proposedContent + "\n<!-- Concurrent edit. -->", cancellationToken);
                    concurrentContent = await File.ReadAllBytesAsync(configPath, cancellationToken);
                }
                return outcome switch
                {
                    "success" => true,
                    "install-failed" or "rollback-conflict" => false,
                    "install-exception" or "rollback-exception" => throw new InvalidOperationException("Simulated package installation failure."),
                    "cancelled" => throw new OperationCanceledException(cancellationToken),
                    _ => throw new InvalidOperationException($"Unexpected installation outcome: {outcome}")
                };
            }
        };
        var cache = new FakeNuGetPackageCache
        {
            GetPackagesAsyncCallback = (_, _, _, _, _, _, _) => Task.FromResult<IEnumerable<NuGetPackage>>(
                [new() { Id = packageId, Version = "1.0.0", Source = teamSource }])
        };
        // Without a local config, the shared fixture's synthetic user config would make the
        // recommended destination point at the test binaries rather than this workspace.
        var nuGetClient = new NuGetClient(new TestFeatures(), new TestEnvironment(), new Aspire.Shared.TemporaryStorage(), NullLogger<NuGetClient>.Instance)
        {
            AmbientSettingsLoader = (directory, _) => File.Exists(Path.Combine(directory, "nuget.config"))
                ? Settings.LoadSpecificSettings(directory, "nuget.config")
                : NullSettings.Instance,
            MachineWideSettingsFactory = () => new TestMachineWideSettings(NullSettings.Instance)
        };
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateNonInteractiveHostEnvironment();
            options.InteractionServiceFactory = _ => interactionService;
            options.NuGetClientFactory = _ => nuGetClient;
        });
        services.AddSingleton<Aspire.Cli.NuGet.INuGetPackageCache>(cache);
        services.AddSingleton<IAppHostProjectFactory>(factory);
        using var provider = services.BuildServiceProvider();

        var exitCode = await provider.GetRequiredService<AddCommand>()
            .Parse($"add {packageId} --apphost \"{appHostFile.FullName}\" --version 1.0.0")
            .InvokeAsync().DefaultTimeout();

        Assert.Equal(outcome switch
        {
            "success" => CliExitCodes.Success,
            "cancelled" => CliExitCodes.Cancelled,
            _ => CliExitCodes.FailedToAddPackage
        }, exitCode);
        Assert.True(stopAttempted);
        Assert.Equal(outcome is not ("stop-failed" or "stop-conflict"), addAttempted);
        if (outcome == "success")
        {
            Assert.Contains(teamSource, NuGetTestHelper.GetEligiblePackageSources(appDirectory.FullName, packageId));
        }
        else if (concurrentContent is not null)
        {
            Assert.Equal(concurrentContent, await File.ReadAllBytesAsync(configPath));
            if (outcome is "rollback-conflict" or "rollback-exception")
            {
                var error = Assert.Single(interactionService.DisplayedErrors);
                Assert.Contains(outcome == "rollback-conflict"
                    ? string.Format(AddCommandStrings.PackageInstallationFailed, CliExitCodes.FailedToAddPackage)
                    : "Simulated package installation failure.", error);
                Assert.Contains("could not be restored", error);
            }
        }
        else if (originalContent is not null)
        {
            Assert.Equal(originalContent, await File.ReadAllBytesAsync(configPath));
            Assert.Equal([oldSource], NuGetTestHelper.GetEligiblePackageSources(appDirectory.FullName, packageId));
        }
        else
        {
            Assert.False(File.Exists(configPath));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AddCommandUsesConfiguredIntegrationSourceForDiscoveryVersionsAndRestore(bool specifyVersion)
    {
        const string warningText = "[yellow]NuGet search results may be incomplete because the limit of 4000 packages per feed was reached. Use narrower integration source patterns.[/]";
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var limitWarningCount = 0;
        var interactionService = new TestInteractionService
        {
            DisplayMessageCallback = (_, message, _) =>
            {
                if (message == warningText)
                {
                    Interlocked.Increment(ref limitWarningCount);
                }
            }
        };
        var appDirectory = workspace.CreateDirectory("selected");
        var appHostFile = new FileInfo(Path.Combine(appDirectory.FullName, "apphost.ts"));
        File.WriteAllText(appHostFile.FullName, string.Empty);
        File.WriteAllText(Path.Combine(appDirectory.FullName, AspireConfigFile.FileName), """
            {"integrationSources":{"default":{"enabled":false},"team":{"source":"https://example.com/team","patterns":["Acme.Hosting.*"]}}}
            """);
        File.WriteAllText(Path.Combine(workspace.Path, AspireConfigFile.FileName), """
            {"integrationSources":{"default":{"enabled":false},"old":{"source":"https://example.com/old","patterns":["Old.*"]}}}
            """);
        File.WriteAllText(Path.Combine(workspace.Path, "nuget.config"), """
            <configuration>
              <packageSources><clear /><add key="sdk" value="https://example.com/sdk" /><add key="public" value="https://api.nuget.org/v3/index.json" /></packageSources>
              <packageSourceMapping><clear /><packageSource key="sdk"><package pattern="Aspire*" /></packageSource><packageSource key="public"><package pattern="*" /></packageSource></packageSourceMapping>
            </configuration>
            """);
        var cache = new FakeNuGetPackageCache
        {
            SearchLimitReached = true,
            GetPackagesAsyncCallback = (_, query, filter, _, config, _, _) =>
            {
                Assert.Equal(0, Volatile.Read(ref limitWarningCount));
                Assert.Equal("Acme.Hosting.", query);
                Assert.True(filter!("Acme.Hosting.Redis"));
                Assert.False(filter("Unapproved.Package"));
                Assert.Equal("https://example.com/team",
                    Assert.Single(XDocument.Load(config!.FullName).Root!.Element("packageSources")!.Elements("add")).Attribute("value")!.Value);
                return Task.FromResult<IEnumerable<NuGetPackage>>(
                    [new() { Id = "Acme.Hosting.Redis", Version = "2.0.0", Source = "https://example.com/team" }]);
            },
            GetPackageVersionsAsyncCallback = (_, id, _, config, _, _) =>
            {
                Assert.Equal("Acme.Hosting.Redis", id);
                Assert.Equal("https://example.com/team",
                    Assert.Single(XDocument.Load(config!.FullName).Root!.Element("packageSources")!.Elements("add")).Attribute("value")!.Value);
                return Task.FromResult<IEnumerable<NuGetPackage>>(
                    [new() { Id = id, Version = "1.0.0", Source = "https://example.com/team" }]);
            }
        };
        AddPackageContext? added = null;
        var factory = new TestTypeScriptStarterProjectFactory((_, _, _) => Task.FromResult(true));
        factory.Project.AddPackageAsyncCallback = (context, _) =>
        {
            Assert.Equal(1, Volatile.Read(ref limitWarningCount));
            var warning = Assert.Single(interactionService.DisplayedMessages, message => message.Message == warningText);
            Assert.Equal(ConsoleOutput.Error, warning.ConsoleOverride);
            added = context;
            return Task.FromResult(true);
        };
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.InteractionServiceFactory = _ => interactionService;
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateNonInteractiveHostEnvironment();
            options.NuGetClientFactory = _ => NuGetTestHelper.CreateClient();
        });
        services.AddSingleton<Aspire.Cli.NuGet.INuGetPackageCache>(cache);
        services.AddSingleton<IAppHostProjectFactory>(factory);
        using var provider = services.BuildServiceProvider();
        var versionArgument = specifyVersion ? " --version 1.0.0" : "";

        var exitCode = await provider.GetRequiredService<AddCommand>()
            .Parse($"add Acme.Hosting.Redis --apphost \"{appHostFile.FullName}\"{versionArgument}").InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.NotNull(added);
        Assert.Equal("Acme.Hosting.Redis", added.PackageId);
        Assert.Equal(specifyVersion ? "1.0.0" : "2.0.0", added.PackageVersion);
        Assert.Null(added.Source);
        Assert.Null(added.SourcePackagePattern);
        Assert.Null(added.RequestedChannel);
        Assert.Equal(
            ["apphost.ts", AspireConfigFile.FileName],
            appDirectory.EnumerateFiles().Select(file => file.Name).Order(StringComparer.Ordinal));
        await Verify(await File.ReadAllTextAsync(Path.Combine(workspace.Path, "nuget.config")), "xml").UseParameters(specifyVersion);
    }

    [Fact]
    public async Task AddCommandWithHelpArgumentReturnsZero()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("add --help");

        var exitCode = await result.InvokeAsync().DefaultTimeout();
        Assert.Equal(0, exitCode);
    }

    [Fact]
    public async Task IntegrationAddCommandWithHelpArgumentReturnsZero()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("integration add --help");

        var exitCode = await result.InvokeAsync().DefaultTimeout();
        Assert.Equal(0, exitCode);
    }

    [Fact]
    public async Task IntegrationSearchCommandWithJsonOptionDoesNotEmitDiscoveryJson()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var rawJson = string.Empty;
        var testInteractionService = new TestInteractionService
        {
            DisplayRawTextCallback = text => rawJson = text
        };

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.InteractionServiceFactory = _ => testInteractionService;
            options.DotNetCliRunnerFactory = _ =>
            {
                var runner = new TestDotNetCliRunner();
                runner.SearchPackagesAsyncCallback = (_, _, _, _, _, _, _, _, _, _) => throw new InvalidOperationException("Should not search packages for the removed --json alias.");
                return runner;
            };
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("integration search redis --json");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.InvalidCommand, exitCode);
        Assert.Empty(rawJson);
    }

    [Fact]
    public async Task IntegrationSearchCommandRequiresQuery()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var rawJson = string.Empty;
        var testInteractionService = new TestInteractionService
        {
            DisplayRawTextCallback = text => rawJson = text
        };

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.InteractionServiceFactory = _ => testInteractionService;
            options.DotNetCliRunnerFactory = _ =>
            {
                var runner = new TestDotNetCliRunner();
                runner.SearchPackagesAsyncCallback = (_, _, _, _, _, _, _, _, _, _) => throw new InvalidOperationException("Should not search packages when the required search query is missing.");
                return runner;
            };
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("integration search --format json");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.InvalidCommand, exitCode);
        Assert.Empty(rawJson);
    }

    [Fact]
    public async Task IntegrationListCommandFormatJsonReturnsAvailableIntegrationsWithoutPromptingOrAddingPackage()
    {
        var addPackageWasCalled = false;
        var projectLocatorWasCalled = false;
        var promptedForIntegration = false;
        var promptedForVersion = false;
        var rawJson = string.Empty;
        var testInteractionService = new TestInteractionService
        {
            DisplayRawTextCallback = text => rawJson = text
        };

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateNonInteractiveHostEnvironment();
            options.InteractionServiceFactory = _ => testInteractionService;
            options.ProjectLocatorFactory = _ => new TestProjectLocator
            {
                UseOrFindAppHostProjectFileWithBehaviorAsyncCallback = (_, _, _, _) =>
                {
                    projectLocatorWasCalled = true;
                    return Task.FromResult(new AppHostProjectSearchResult(null, []));
                }
            };

            options.AddCommandPrompterFactory = (sp) =>
            {
                var interactionService = sp.GetRequiredService<IInteractionService>();
                var prompter = new TestAddCommandPrompter(interactionService, sp.GetRequiredService<CliExecutionContext>());
                prompter.PromptForIntegrationCallback = (_) =>
                {
                    promptedForIntegration = true;
                    throw new InvalidOperationException("Should not prompt for integration when listing integrations.");
                };
                prompter.PromptForIntegrationVersionCallback = (_) =>
                {
                    promptedForVersion = true;
                    throw new InvalidOperationException("Should not prompt for version when listing integrations.");
                };
                return prompter;
            };

            options.DotNetCliRunnerFactory = (sp) =>
            {
                var runner = new TestDotNetCliRunner();
                runner.SearchPackagesAsyncCallback = (_, _, _, _, _, _, _, _, _, _) =>
                {
                    return (0, new[]
                    {
                        CreatePackage("CommunityToolkit.Aspire.Hosting.Aardvark", "9.2.0"),
                        CreatePackage("Aspire.Hosting.Docker", "9.2.0"),
                        CreatePackage("Aspire.Hosting.Redis", "9.2.0"),
                        CreatePackage("Aspire.Hosting.Redis", "9.3.0"),
                        CreatePackage("Aspire.Hosting.Azure.Redis", "9.2.0"),
                        CreatePackage("Aspire.Hosting.CommunityToolkit.Redis", "9.2.0")
                    });
                };
                runner.AddPackageAsyncCallback = (_, _, _, _, _, _, _) =>
                {
                    addPackageWasCalled = true;
                    return 0;
                };
                return runner;
            };
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("integration list --format json");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.False(projectLocatorWasCalled);
        Assert.False(promptedForIntegration);
        Assert.False(promptedForVersion);
        Assert.False(addPackageWasCalled);

        var integrations = ReadIntegrationResults(rawJson);
        Assert.Equal(
            [
                ("azure-redis", "Aspire.Hosting.Azure.Redis", "9.2.0"),
                ("communitytoolkit-redis", "Aspire.Hosting.CommunityToolkit.Redis", "9.2.0"),
                ("docker", "Aspire.Hosting.Docker", "9.2.0"),
                ("redis", "Aspire.Hosting.Redis", "9.3.0"),
                ("communitytoolkit-aardvark", "CommunityToolkit.Aspire.Hosting.Aardvark", "9.2.0")
            ],
            integrations);
    }

    [Theory]
    [InlineData("integration list --format json")]
    [InlineData("integration search redis --format json")]
    public async Task IntegrationDiscoveryCommandFormatJsonReturnsEmptyArrayWhenNoIntegrationsAreAvailable(string commandLine)
    {
        var rawJson = string.Empty;
        var testInteractionService = new TestInteractionService
        {
            DisplayRawTextCallback = text => rawJson = text
        };

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateNonInteractiveHostEnvironment();
            options.InteractionServiceFactory = _ => testInteractionService;
            options.DotNetCliRunnerFactory = _ =>
            {
                var runner = new TestDotNetCliRunner();
                runner.SearchPackagesAsyncCallback = (_, _, _, _, _, _, _, _, _, _) => (0, []);
                return runner;
            };
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse(commandLine);

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Empty(ReadIntegrationResults(rawJson));
    }

    [Fact]
    public async Task IntegrationDiscoveryCommandReturnsSearchFailureExitCodeWhenPackageDiscoveryFails()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateNonInteractiveHostEnvironment();
            options.DotNetCliRunnerFactory = _ =>
            {
                var runner = new TestDotNetCliRunner();
                runner.SearchPackagesAsyncCallback = (_, _, _, _, _, _, _, _, _, _) => throw new InvalidOperationException("Search failed.");
                return runner;
            };
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("integration list");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.FailedToSearchIntegrations, exitCode);
    }

    [Fact]
    public async Task IntegrationSearchCommandFormatJsonFiltersAvailableIntegrationsWithoutAddingPackage()
    {
        var addPackageWasCalled = false;
        var rawJson = string.Empty;
        var testInteractionService = new TestInteractionService
        {
            DisplayRawTextCallback = text => rawJson = text
        };

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateNonInteractiveHostEnvironment();
            options.InteractionServiceFactory = _ => testInteractionService;
            options.ProjectLocatorFactory = _ => new TestProjectLocator
            {
                UseOrFindAppHostProjectFileWithBehaviorAsyncCallback = (_, _, _, _) => throw new InvalidOperationException("Should not locate an AppHost when searching integrations.")
            };

            options.DotNetCliRunnerFactory = (sp) =>
            {
                var runner = new TestDotNetCliRunner();
                runner.SearchPackagesAsyncCallback = (_, _, _, _, _, _, _, _, _, _) =>
                {
                    return (0, new[]
                    {
                        CreatePackage("Aspire.Hosting.Docker", "9.2.0"),
                        CreatePackage("Aspire.Hosting.Redis", "9.2.0"),
                        CreatePackage("Aspire.Hosting.Azure.Redis", "9.2.0")
                    });
                };
                runner.AddPackageAsyncCallback = (_, _, _, _, _, _, _) =>
                {
                    addPackageWasCalled = true;
                    return 0;
                };
                return runner;
            };
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("integration search redis --format json");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.False(addPackageWasCalled);

        var integrations = ReadIntegrationResults(rawJson);
        Assert.Equal(2, integrations.Length);
        Assert.Contains(integrations, i => i.Package == "Aspire.Hosting.Redis");
        Assert.Contains(integrations, i => i.Package == "Aspire.Hosting.Azure.Redis");
        Assert.DoesNotContain(integrations, i => i.Package == "Aspire.Hosting.Docker");
    }

    [Fact]
    public async Task IntegrationSearchCommandFormatJsonUsesFuzzyIntegrationMatching()
    {
        var rawJson = string.Empty;
        var testInteractionService = new TestInteractionService
        {
            DisplayRawTextCallback = text => rawJson = text
        };

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateNonInteractiveHostEnvironment();
            options.InteractionServiceFactory = _ => testInteractionService;
            options.DotNetCliRunnerFactory = (sp) =>
            {
                var runner = new TestDotNetCliRunner();
                runner.SearchPackagesAsyncCallback = (_, _, _, _, _, _, _, _, _, _) =>
                {
                    return (0, new[]
                    {
                        CreatePackage("Aspire.Hosting.Docker", "9.2.0"),
                        CreatePackage("Aspire.Hosting.Redis", "9.2.0"),
                        CreatePackage("Aspire.Hosting.RabbitMQ", "9.2.0")
                    });
                };
                return runner;
            };
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("integration search rdis --format json");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        var integrations = ReadIntegrationResults(rawJson);
        var integration = Assert.Single(integrations);
        Assert.Equal("redis", integration.Name);
        Assert.Equal("Aspire.Hosting.Redis", integration.Package);
    }

    [Fact]
    public async Task IntegrationSearchCommandFormatJsonWithTypeScriptAppHostPinnedToChannelAlsoSearchesImplicitChannel()
    {
        // Regression for https://github.com/microsoft/aspire/issues/17724 + https://github.com/microsoft/aspire/issues/17725.
        //
        // Layer 1 (latent bug, born 2026-01-13 in PR #13705): IntegrationPackageSearchService used to
        //   narrow the channel set to whatever `configuredChannel` resolved to whenever the apphost was
        //   non-C#. This dropped the implicit channel and any other channels from discovery.
        // Layer 2 (PR #17452, 2026-05-26): `aspire init` started writing `"channel": "<identity>"` into
        //   the scaffolded aspire.config.json for polyglot apphosts. This activated the Layer 1 bug for
        //   every newly-initialized TS apphost in 13.4.
        //
        // Fix: IntegrationPackageSearchService no longer narrows. The full channel set (implicit +
        //   pinned channel + any hives) is searched.
        //
        // This test pins the TS apphost to the "daily" channel via aspire.config.json. Pre-fix only the
        // daily channel was searched and Redis 2.0.0 (daily) was the only result. Post-fix the implicit
        // channel is ALSO searched, and SelectPreferredIntegrationPackage prefers the implicit channel
        // when versions collide on Id, so Redis 1.0.0 (implicit) wins the dedupe.
        //
        // The structural guarantee asserted below — both `implicitHits` AND `dailyHits` being > 0 — is
        // what defends against a regression that drops either channel from the search. Asserting only
        // on the resulting Redis version is insufficient because implicit-only and daily-only searches
        // both happen to produce a single result.
        var rawJson = string.Empty;
        var testInteractionService = new TestInteractionService
        {
            DisplayRawTextCallback = text => rawJson = text
        };

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var appHostFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "apphost.ts"));
        File.WriteAllText(appHostFile.FullName, string.Empty);
        File.WriteAllText(Path.Combine(workspace.WorkspaceRoot.FullName, AspireConfigFile.FileName), """
            {
              "channel": "daily"
            }
            """);

        // Track per-channel invocation. IntegrationPackageSearchService walks channels via
        // Parallel.ForEachAsync, so callbacks may run concurrently; Interlocked guards that.
        var implicitHits = 0;
        var dailyHits = 0;
        var implicitCache = new FakeNuGetPackageCache
        {
            GetIntegrationPackagesAsyncCallback = (_, _, _, _) =>
            {
                Interlocked.Increment(ref implicitHits);
                return Task.FromResult<IEnumerable<NuGetPackage>>([CreatePackage("Aspire.Hosting.Redis", "1.0.0")]);
            }
        };
        var dailyCache = new FakeNuGetPackageCache
        {
            GetIntegrationPackagesAsyncCallback = (_, _, _, _) =>
            {
                Interlocked.Increment(ref dailyHits);
                return Task.FromResult<IEnumerable<NuGetPackage>>([CreatePackage("Aspire.Hosting.Redis", "2.0.0")]);
            }
        };

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.InteractionServiceFactory = _ => testInteractionService;
            options.PackagingServiceFactory = _ => new TestPackagingService
            {
                GetChannelsAsyncCallback = _ => Task.FromResult<IEnumerable<PackageChannel>>([
                    PackageChannel.CreateImplicitChannel(implicitCache, new TestFeatures(), NullLogger.Instance),
                    PackageChannel.CreateExplicitChannel("daily", PackageChannelQuality.Both, [new PackageMapping("Aspire*", "daily")], dailyCache, new TestFeatures(), NullLogger.Instance)
                ])
            };
        });
        services.AddSingleton<IAppHostProjectFactory>(new TestTypeScriptStarterProjectFactory((_, _, _) => Task.FromResult(true)));
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse($"integration search redis --apphost \"{appHostFile.FullName}\" --format json");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        // Structural regression signal: BOTH channels must have been searched.
        Assert.True(implicitHits > 0, "Implicit channel was not queried — discovery is dropping it.");
        Assert.True(dailyHits > 0, "Daily channel was not queried — pinned channel is being dropped from discovery.");

        // Implicit channel result wins the dedupe (SelectPreferredIntegrationPackage prefers implicit).
        var integration = Assert.Single(ReadIntegrationResults(rawJson));
        Assert.Equal("Aspire.Hosting.Redis", integration.Package);
        Assert.Equal("1.0.0", integration.Version);
    }

    [Fact]
    public async Task IntegrationSearchCommandFormatJsonWithTypeScriptAppHostPinnedToStagingChannelAlsoSearchesImplicitChannel()
    {
        // See companion test above for the full Layer 1 / Layer 2 regression story.
        // This variant covers the staging-channel pin: a stable-shaped CLI dogfooder whose apphost
        // was init'd by PR #17452 and now has `"channel": "staging"` written into aspire.config.json.
        var rawJson = string.Empty;
        var testInteractionService = new TestInteractionService
        {
            DisplayRawTextCallback = text => rawJson = text
        };

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var appHostFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "apphost.ts"));
        File.WriteAllText(appHostFile.FullName, string.Empty);
        File.WriteAllText(Path.Combine(workspace.WorkspaceRoot.FullName, AspireConfigFile.FileName), """
            {
              "channel": "staging"
            }
            """);

        var implicitHits = 0;
        var stagingHits = 0;
        var implicitCache = new FakeNuGetPackageCache
        {
            GetIntegrationPackagesAsyncCallback = (_, _, _, _) =>
            {
                Interlocked.Increment(ref implicitHits);
                return Task.FromResult<IEnumerable<NuGetPackage>>([CreatePackage("Aspire.Hosting.Redis", "1.0.0")]);
            }
        };
        var stagingCache = new FakeNuGetPackageCache
        {
            GetIntegrationPackagesAsyncCallback = (_, _, _, _) =>
            {
                Interlocked.Increment(ref stagingHits);
                return Task.FromResult<IEnumerable<NuGetPackage>>([CreatePackage("Aspire.Hosting.Redis", "2.0.0")]);
            }
        };

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.CliExecutionContextFactory = _ => CreateExecutionContext(workspace, PackageChannelNames.Stable);
            options.InteractionServiceFactory = _ => testInteractionService;
            options.PackagingServiceFactory = _ => new TestPackagingService
            {
                GetChannelsAsyncCallback = _ => Task.FromResult<IEnumerable<PackageChannel>>([
                    PackageChannel.CreateImplicitChannel(implicitCache, new TestFeatures(), NullLogger.Instance),
                    PackageChannel.CreateExplicitChannel(PackageChannelNames.Staging, PackageChannelQuality.Both, [new PackageMapping("Aspire*", "staging")], stagingCache, new TestFeatures(), NullLogger.Instance)
                ])
            };
        });
        services.AddSingleton<IAppHostProjectFactory>(new TestTypeScriptStarterProjectFactory((_, _, _) => Task.FromResult(true)));
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse($"integration search redis --apphost \"{appHostFile.FullName}\" --format json");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        Assert.True(implicitHits > 0, "Implicit channel was not queried — discovery is dropping it.");
        Assert.True(stagingHits > 0, "Staging channel was not queried — pinned channel is being dropped from discovery.");

        var integration = Assert.Single(ReadIntegrationResults(rawJson));
        Assert.Equal("Aspire.Hosting.Redis", integration.Package);
        Assert.Equal("1.0.0", integration.Version);
    }

    [Fact]
    public async Task IntegrationSearchCommandFormatJsonWithTypeScriptAppHostPinnedToStableChannelStillSurfacesPrereleaseOnlyPackages()
    {
        // Regression for https://github.com/microsoft/aspire/issues/17725 specifically.
        //
        // Aspire.Hosting.Foundry has never shipped a stable version — it only exists as prerelease.
        // Pre-fix, a TS apphost with `"channel": "stable"` in aspire.config.json got narrowed to the
        // stable channel only. That channel is Quality.Stable, so only `prerelease: false` queries
        // were issued, and Foundry never appeared in the result set. Users dogfooding the staging CLI
        // (which writes `"channel": "stable"` for a stable-shaped build) could not discover Foundry.
        //
        // Post-fix the implicit channel (Quality.Both) is also searched, which DOES issue
        // `prerelease: true` queries, and Foundry surfaces.
        //
        // The fake here respects the `prerelease` arg passed to GetIntegrationPackagesAsync so the
        // stable channel sees Redis only, while the implicit channel sees Redis + Foundry. The
        // existence of Foundry in the result is the regression signal.
        var rawJson = string.Empty;
        var testInteractionService = new TestInteractionService
        {
            DisplayRawTextCallback = text => rawJson = text
        };

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var appHostFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "apphost.ts"));
        File.WriteAllText(appHostFile.FullName, string.Empty);
        File.WriteAllText(Path.Combine(workspace.WorkspaceRoot.FullName, AspireConfigFile.FileName), """
            {
              "channel": "stable"
            }
            """);

        // Implicit channel: Quality.Both. Returns Redis when prerelease=false, Redis+Foundry when prerelease=true.
        var implicitHits = 0;
        var implicitCache = new FakeNuGetPackageCache
        {
            GetIntegrationPackagesAsyncCallback = (_, prerelease, _, _) =>
            {
                Interlocked.Increment(ref implicitHits);
                return Task.FromResult<IEnumerable<NuGetPackage>>(
                    prerelease
                        ? [CreatePackage("Aspire.Hosting.Redis", "1.0.0"), CreatePackage("Aspire.Hosting.Foundry", "1.0.0-preview.1")]
                        : [CreatePackage("Aspire.Hosting.Redis", "1.0.0")]);
            }
        };
        // Stable channel: Quality.Stable. PackageChannel only issues prerelease=false queries against it,
        // so Foundry (prerelease-only) never appears regardless of what the cache could return.
        var stableHits = 0;
        var stableCache = new FakeNuGetPackageCache
        {
            GetIntegrationPackagesAsyncCallback = (_, _, _, _) =>
            {
                Interlocked.Increment(ref stableHits);
                return Task.FromResult<IEnumerable<NuGetPackage>>([CreatePackage("Aspire.Hosting.Redis", "1.0.0")]);
            }
        };

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.CliExecutionContextFactory = _ => CreateExecutionContext(workspace, PackageChannelNames.Stable);
            options.InteractionServiceFactory = _ => testInteractionService;
            options.PackagingServiceFactory = _ => new TestPackagingService
            {
                GetChannelsAsyncCallback = _ => Task.FromResult<IEnumerable<PackageChannel>>([
                    PackageChannel.CreateImplicitChannel(implicitCache, new TestFeatures(), NullLogger.Instance),
                    PackageChannel.CreateExplicitChannel(PackageChannelNames.Stable, PackageChannelQuality.Stable, [new PackageMapping("Aspire*", "stable")], stableCache, new TestFeatures(), NullLogger.Instance)
                ])
            };
        });
        services.AddSingleton<IAppHostProjectFactory>(new TestTypeScriptStarterProjectFactory((_, _, _) => Task.FromResult(true)));
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse($"integration search foundry --apphost \"{appHostFile.FullName}\" --format json");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        // Both channels must be queried. The implicit channel is what surfaces Foundry (via
        // prerelease=true), but the stable channel must also be searched so users who pinned to
        // it don't lose stable-only packages.
        Assert.True(implicitHits > 0, "Implicit channel was not queried — Foundry would not be discoverable.");
        Assert.True(stableHits > 0, "Stable channel was not queried — pinned channel is being dropped from discovery.");

        var integration = Assert.Single(ReadIntegrationResults(rawJson));
        Assert.Equal("Aspire.Hosting.Foundry", integration.Package);
        Assert.Equal("1.0.0-preview.1", integration.Version);
    }

    [Theory]
    [InlineData(null, false)]          // No persisted channel — only implicit is searched, the explicit channel is excluded.
    [InlineData("\"daily\"", true)]    // Persisted daily channel — implicit AND daily are searched.
    [InlineData("\"staging\"", true)]  // Persisted staging channel — implicit AND staging are searched. Proves the gate is channel-name-opaque,
                                       // so the post-fix behavior verified for "daily" applies equally to a staging-stamped release where
                                       // `aspire new` would write `"channel": "staging"` into the polyglot apphost's aspire.config.json.
                                       // (See IntegrationPackageSearchService.GetIntegrationPackagesWithChannelsAsync: the gate is
                                       //  `hasHives || !string.IsNullOrEmpty(configuredChannel)` — it never inspects the channel name.)
    public async Task IntegrationSearchCommandTypeScriptAppHostPersistedChannelExpandsDiscoveryWithoutChangingPreferredResult(string? configFileChannelJson, bool expectExplicitChannelHit)
    {
        // Durable regression guard against re-introducing the Layer-1 narrowing bug.
        //
        // Pre-fix: aspire.config.json with `"channel"` set caused IntegrationPackageSearchService to
        //   narrow the channel set to that single channel, so the with-channel arm would have returned
        //   ONLY the daily channel's Redis (2.0.0) while the without-channel arm returned Redis 1.0.0.
        // Post-fix two things hold simultaneously:
        //   (a) Both arms yield the SAME preferred Redis to the user (1.0.0, the implicit channel
        //       wins via SelectPreferredIntegrationPackage) — because the pin no longer overrides
        //       what the user sees as the top-ranked result.
        //   (b) The with-channel arm ALSO queries the pinned (daily) channel; the without-channel arm
        //       does not — because the explicit channel set is gated on `hasHives || !empty(configuredChannel)`.
        //
        // Both halves matter. (a) alone would pass for an implementation that incorrectly narrowed
        // to implicit-only when a channel was pinned (a different regression than the original bug
        // but still wrong — it would mean users who pin to `daily` lose access to packages that only
        // exist on the daily feed). (b) is the new structural guarantee on top of (a).
        var rawJson = string.Empty;
        var testInteractionService = new TestInteractionService
        {
            DisplayRawTextCallback = text => rawJson = text
        };

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var appHostFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "apphost.ts"));
        File.WriteAllText(appHostFile.FullName, string.Empty);
        if (configFileChannelJson is not null)
        {
            File.WriteAllText(Path.Combine(workspace.WorkspaceRoot.FullName, AspireConfigFile.FileName), $$"""
                {
                  "channel": {{configFileChannelJson}}
                }
                """);
        }

        var implicitHits = 0;
        var dailyHits = 0;
        var implicitCache = new FakeNuGetPackageCache
        {
            GetIntegrationPackagesAsyncCallback = (_, _, _, _) =>
            {
                Interlocked.Increment(ref implicitHits);
                return Task.FromResult<IEnumerable<NuGetPackage>>([CreatePackage("Aspire.Hosting.Redis", "1.0.0")]);
            }
        };
        var dailyCache = new FakeNuGetPackageCache
        {
            GetIntegrationPackagesAsyncCallback = (_, _, _, _) =>
            {
                Interlocked.Increment(ref dailyHits);
                return Task.FromResult<IEnumerable<NuGetPackage>>([CreatePackage("Aspire.Hosting.Redis", "2.0.0")]);
            }
        };

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.InteractionServiceFactory = _ => testInteractionService;
            options.PackagingServiceFactory = _ => new TestPackagingService
            {
                GetChannelsAsyncCallback = _ => Task.FromResult<IEnumerable<PackageChannel>>([
                    PackageChannel.CreateImplicitChannel(implicitCache, new TestFeatures(), NullLogger.Instance),
                    PackageChannel.CreateExplicitChannel("daily", PackageChannelQuality.Both, [new PackageMapping("Aspire*", "daily")], dailyCache, new TestFeatures(), NullLogger.Instance)
                ])
            };
        });
        services.AddSingleton<IAppHostProjectFactory>(new TestTypeScriptStarterProjectFactory((_, _, _) => Task.FromResult(true)));
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse($"integration search redis --apphost \"{appHostFile.FullName}\" --format json");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        // (a) User-visible result is identical across arms: implicit Redis 1.0.0 wins.
        var integration = Assert.Single(ReadIntegrationResults(rawJson));
        Assert.Equal("Aspire.Hosting.Redis", integration.Package);
        Assert.Equal("1.0.0", integration.Version);

        // (b) Per-channel search invocation differs based on whether a channel was pinned.
        Assert.True(implicitHits > 0, "Implicit channel must always be searched.");
        if (expectExplicitChannelHit)
        {
            // The explicit (daily) channel registered in the fake PackagingService gets searched
            // regardless of what channel NAME the apphost pinned (the gate is channel-name-opaque —
            // it only checks `!string.IsNullOrEmpty(configuredChannel)`). That's how a real CLI
            // built with `AspireCliChannel=staging` (writing `"channel": "staging"` into apphosts
            // via `aspire new`) will exercise the same gate path as a CLI that pinned `"daily"`.
            Assert.True(dailyHits > 0, $"With-channel arm: explicit channel must also be searched when apphost pin is non-empty (configured: {configFileChannelJson}).");
        }
        else
        {
            Assert.Equal(0, dailyHits);
        }
    }

    [Theory]
    [InlineData("integration search redis")]
    [InlineData("integration list")]
    public async Task IntegrationDiscoveryWithAppHostOutsideLaunchDirectoryUsesAppHostNuGetHierarchy(string commandText)
    {
        var rawJson = string.Empty;
        var testInteractionService = new TestInteractionService
        {
            DisplayRawTextCallback = text => rawJson = text
        };

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var invocationDirectory = workspace.CreateDirectory("invocation");
        var projectDirectory = workspace.CreateDirectory("elsewhere");
        var appHostFile = new FileInfo(Path.Combine(projectDirectory.FullName, "apphost.ts"));
        File.WriteAllText(appHostFile.FullName, string.Empty);
        File.WriteAllText(Path.Combine(projectDirectory.FullName, AspireConfigFile.FileName), """
            {
              "channel": "staging"
            }
            """);
        File.WriteAllText(Path.Combine(invocationDirectory.FullName, "nuget.config"), """
            <configuration>
              <packageSources><clear /><add key="invocation" value="https://invocation.example/v3/index.json" /></packageSources>
            </configuration>
            """);
        File.WriteAllText(Path.Combine(projectDirectory.FullName, "nuget.config"), """
            <configuration>
              <packageSources><clear /><add key="apphost" value="https://apphost.example/v3/index.json" /></packageSources>
            </configuration>
            """);

        var cache = new FakeNuGetPackageCache
        {
            GetIntegrationPackagesAsyncCallback = (directory, _, configFile, _) =>
            {
                Assert.Equal(projectDirectory.FullName, directory.FullName);
                Assert.Equal(["https://apphost.example/v3/index.json"],
                    NuGetTestHelper.GetEligiblePackageSources(configFile?.DirectoryName ?? directory.FullName, "Company.Dependency"));
                return Task.FromResult<IEnumerable<NuGetPackage>>([CreatePackage("Aspire.Hosting.Redis", "2.0.0")]);
            }
        };

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.CliExecutionContextFactory = _ => TestExecutionContextHelper.CreateExecutionContext(
                invocationDirectory, identityChannel: PackageChannelNames.Stable);
            options.InteractionServiceFactory = _ => testInteractionService;
            options.NuGetPackageCacheFactory = _ => cache;
        });
        services.AddSingleton<IAppHostProjectFactory>(new TestTypeScriptStarterProjectFactory((_, _, _) => Task.FromResult(true)));
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse($"{commandText} --apphost \"{appHostFile.FullName}\" --format json");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        var integration = Assert.Single(ReadIntegrationResults(rawJson));
        Assert.Equal("Aspire.Hosting.Redis", integration.Package);
        Assert.Equal("2.0.0", integration.Version);
    }

    [Fact]
    public async Task IntegrationSearchCommandFormatJsonWithUnpinnedAppHostUsesImplicitChannelUnderStagingCli()
    {
        var rawJson = string.Empty;
        var testInteractionService = new TestInteractionService
        {
            DisplayRawTextCallback = text => rawJson = text
        };

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var appHostFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "apphost.ts"));
        File.WriteAllText(appHostFile.FullName, string.Empty);

        var implicitCache = new FakeNuGetPackageCache
        {
            GetIntegrationPackagesAsyncCallback = (_, _, _, _) => Task.FromResult<IEnumerable<NuGetPackage>>([CreatePackage("Aspire.Hosting.Redis", "1.0.0")])
        };
        var stagingCache = new FakeNuGetPackageCache
        {
            GetIntegrationPackagesAsyncCallback = (_, _, _, _) => Task.FromResult<IEnumerable<NuGetPackage>>([CreatePackage("Aspire.Hosting.Redis", "2.0.0")])
        };

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.CliExecutionContextFactory = _ => CreateExecutionContext(workspace, PackageChannelNames.Staging);
            options.InteractionServiceFactory = _ => testInteractionService;
            options.PackagingServiceFactory = _ => new TestPackagingService
            {
                GetChannelsAsyncCallback = _ => Task.FromResult<IEnumerable<PackageChannel>>([
                    PackageChannel.CreateImplicitChannel(implicitCache, new TestFeatures(), NullLogger.Instance),
                    PackageChannel.CreateExplicitChannel(PackageChannelNames.Staging, PackageChannelQuality.Both, [new PackageMapping("Aspire*", "staging")], stagingCache, new TestFeatures(), NullLogger.Instance)
                ])
            };
        });
        services.AddSingleton<IAppHostProjectFactory>(new TestTypeScriptStarterProjectFactory((_, _, _) => Task.FromResult(true)));
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse($"integration search redis --apphost \"{appHostFile.FullName}\" --format json");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        var integration = Assert.Single(ReadIntegrationResults(rawJson));
        Assert.Equal("Aspire.Hosting.Redis", integration.Package);
        Assert.Equal("1.0.0", integration.Version);
    }

    [Fact]
    public async Task IntegrationSearchCommandStagingStampedCliWithPinnedStagingApphostQueriesBothImplicitAndStagingChannelsAndSurfacesPrereleaseOnlyPackages()
    {
        // High-confidence shipping-shape regression guard for #17724 and #17725.
        //
        // This test simulates EXACTLY what a real CLI built and shipped as staging will do when
        // the user runs `aspire add <name>` against a polyglot apphost that `aspire new` created:
        //
        //   * The CLI binary is stamped `AspireCliChannel=staging` -> `IdentityChannel == "staging"`.
        //     This triggers the real PackagingService.GetChannelsAsync to synthesize a real staging
        //     channel alongside implicit + stable (no fake TestPackagingService is used here).
        //   * `aspire new` writes `"channel": "staging"` into aspire.config.json (see
        //     CliTemplateFactory.TypeScriptStarterTemplate). We mirror that here.
        //   * There are NO PR hives. This is a real shipped install, not a dogfood/PR build.
        //
        // Pre-fix (the regression introduced before 13.4): the gate narrowed the search to ONLY the
        // pinned staging channel. Implicit was excluded. Prerelease-only integrations (e.g.,
        // Aspire.Hosting.Foundry) were invisible because the only feed queried was the staging
        // feed, which doesn't surface them. The `aspire add kubernetes` regression had the same
        // root cause: kubernetes was reachable via implicit (nuget.org) but invisible under the
        // narrowed staging-only search.
        //
        // Post-fix invariants verified here:
        //   (i)  BOTH implicit AND the synthesized staging channel are queried (cache call count
        //        is >= 2). Pre-fix this would have been exactly 1.
        //   (ii) A prerelease-only package returned by the cache only when prerelease=true (which
        //        is what Quality.Both channels request) is reachable to the user.
        var rawJson = string.Empty;
        var testInteractionService = new TestInteractionService
        {
            DisplayRawTextCallback = text => rawJson = text
        };

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var appHostFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "apphost.ts"));
        File.WriteAllText(appHostFile.FullName, string.Empty);
        File.WriteAllText(Path.Combine(workspace.WorkspaceRoot.FullName, AspireConfigFile.FileName), """
            {
              "channel": "staging"
            }
            """);

        var totalCacheCalls = 0;
        var prereleaseRequested = 0;
        var cache = new FakeNuGetPackageCache
        {
            GetIntegrationPackagesAsyncCallback = (_, prerelease, _, _) =>
            {
                Interlocked.Increment(ref totalCacheCalls);
                if (prerelease)
                {
                    Interlocked.Increment(ref prereleaseRequested);
                    return Task.FromResult<IEnumerable<NuGetPackage>>([CreatePackage("Aspire.Hosting.Foundry", "13.4.0-rc.1")]);
                }
                return Task.FromResult<IEnumerable<NuGetPackage>>([]);
            }
        };

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            // Stamp the running CLI as the staging release identity. The real PackagingService
            // (left un-overridden here) reads this from CliExecutionContext.IdentityChannel and
            // synthesizes the staging channel automatically (see PackagingService.GetChannelsAsync
            // -> stagingIdentityChannel branch).
            options.CliExecutionContextFactory = _ => CreateExecutionContext(workspace, PackageChannelNames.Staging);
            options.InteractionServiceFactory = _ => testInteractionService;
            options.NuGetPackageCacheFactory = _ => cache;
        });
        services.AddSingleton<IAppHostProjectFactory>(new TestTypeScriptStarterProjectFactory((_, _, _) => Task.FromResult(true)));
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse($"integration search foundry --apphost \"{appHostFile.FullName}\" --format json");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        // (ii) The prerelease-only package is reachable to the user.
        var integration = Assert.Single(ReadIntegrationResults(rawJson));
        Assert.Equal("Aspire.Hosting.Foundry", integration.Package);
        Assert.Equal("13.4.0-rc.1", integration.Version);

        // (i) Both implicit AND staging were queried. Pre-fix narrowing would have produced exactly 1 call.
        // Real PackagingService.GetChannelsAsync under IdentityChannel=Staging returns at least
        // [implicit, stable, staging]; the IPSS gate now lets all of them through (hasHives=false,
        // configuredChannel="staging" -> not empty -> gate evaluates true). At minimum the implicit
        // and staging channels must have run, so we require >= 2 calls. Using `>= 2` rather than
        // `== N` keeps the test robust to PackagingService adding additional explicit channels
        // (e.g., stable) without weakening the regression guard.
        Assert.True(totalCacheCalls >= 2, $"Expected >= 2 cache calls (both implicit and staging channels), got {totalCacheCalls}. Pre-fix narrowing would have produced 1 call.");
        Assert.True(prereleaseRequested >= 1, $"Expected at least one channel to request prerelease=true (Quality.Both channels do); got {prereleaseRequested}.");
    }

    [Fact]
    public async Task IntegrationListCommandFormatJsonPrefersImplicitChannelWhenMultipleChannelsContainSameIntegration()
    {
        var rawJson = string.Empty;
        var testInteractionService = new TestInteractionService
        {
            DisplayRawTextCallback = text => rawJson = text
        };

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        Directory.CreateDirectory(Path.Combine(workspace.WorkspaceRoot.FullName, ".aspire", "hives", "test-hive"));

        var implicitCache = new FakeNuGetPackageCache
        {
            GetIntegrationPackagesAsyncCallback = (_, _, _, _) => Task.FromResult<IEnumerable<NuGetPackage>>([CreatePackage("Aspire.Hosting.Redis", "1.0.0")])
        };
        var explicitCache = new FakeNuGetPackageCache
        {
            GetIntegrationPackagesAsyncCallback = (_, _, _, _) => Task.FromResult<IEnumerable<NuGetPackage>>([CreatePackage("Aspire.Hosting.Redis", "2.0.0")])
        };

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.InteractionServiceFactory = _ => testInteractionService;
            options.ProjectLocatorFactory = _ => new TestProjectLocator();
            options.PackagingServiceFactory = _ => new TestPackagingService
            {
                GetChannelsAsyncCallback = _ => Task.FromResult<IEnumerable<PackageChannel>>([
                    PackageChannel.CreateImplicitChannel(implicitCache, new TestFeatures(), NullLogger.Instance),
                    PackageChannel.CreateExplicitChannel("test-hive", PackageChannelQuality.Both, [new PackageMapping("Aspire*", "test-hive")], explicitCache, new TestFeatures(), NullLogger.Instance)
                ])
            };
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("integration list --format json");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        var integration = Assert.Single(ReadIntegrationResults(rawJson));
        Assert.Equal("Aspire.Hosting.Redis", integration.Package);
        Assert.Equal("1.0.0", integration.Version);
    }

    [Fact]
    public async Task IntegrationSearchCommandFormatJsonReturnsEmptyArrayWhenNoIntegrationsMatch()
    {
        var addPackageWasCalled = false;
        var rawJson = string.Empty;
        var testInteractionService = new TestInteractionService
        {
            DisplayRawTextCallback = text => rawJson = text
        };

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateNonInteractiveHostEnvironment();
            options.InteractionServiceFactory = _ => testInteractionService;
            options.ProjectLocatorFactory = _ => new TestProjectLocator
            {
                UseOrFindAppHostProjectFileWithBehaviorAsyncCallback = (_, _, _, _) => throw new InvalidOperationException("Should not locate an AppHost when searching integrations.")
            };

            options.DotNetCliRunnerFactory = (sp) =>
            {
                var runner = new TestDotNetCliRunner();
                runner.SearchPackagesAsyncCallback = (_, _, _, _, _, _, _, _, _, _) =>
                {
                    return (0, new[]
                    {
                        CreatePackage("Aspire.Hosting.Docker", "9.2.0"),
                        CreatePackage("Aspire.Hosting.Redis", "9.2.0")
                    });
                };
                runner.AddPackageAsyncCallback = (_, _, _, _, _, _, _) =>
                {
                    addPackageWasCalled = true;
                    return 0;
                };
                return runner;
            };
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("integration search azure --format json");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.False(addPackageWasCalled);

        var integrations = ReadIntegrationResults(rawJson);
        Assert.Empty(integrations);
    }

    [Fact]
    public async Task AddCommandInteractiveFlowSmokeTest()
    {
        var promptedPackages = Array.Empty<string>();
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateInteractiveHostEnvironment();
            options.AddCommandPrompterFactory = (sp) =>
            {
                var interactionService = sp.GetRequiredService<IInteractionService>();
                var prompter = new TestAddCommandPrompter(interactionService, sp.GetRequiredService<CliExecutionContext>());
                prompter.PromptForIntegrationCallback = packages =>
                {
                    promptedPackages = packages.Select(p => p.Package.Id).ToArray();
                    return packages.First();
                };
                return prompter;
            };

            options.ProjectLocatorFactory = _ => new TestProjectLocator();

            options.DotNetCliRunnerFactory = (sp) =>
            {
                var runner = new TestDotNetCliRunner();
                runner.SearchPackagesAsyncCallback = (dir, query, exactMatch, prerelease, take, skip, nugetSource, useCache, options, cancellationToken) =>
                {
                    var dockerPackage = new NuGetPackage()
                    {
                        Id = "Aspire.Hosting.Docker",
                        Source = "nuget",
                        Version = "9.2.0"
                    };

                    var redisPackage = new NuGetPackage()
                    {
                        Id = "Aspire.Hosting.Redis",
                        Source = "nuget",
                        Version = "9.2.0"
                    };

                    var azureRedisPackage = new NuGetPackage()
                    {
                        Id = "Aspire.Hosting.Azure.Redis",
                        Source = "nuget",
                        Version = "9.2.0"
                    };

                    return (
                        0, // Exit code.
                        new NuGetPackage[]
                        {
                            CreatePackage("CommunityToolkit.Aspire.Hosting.Aardvark", "9.2.0"),
                            dockerPackage,
                            redisPackage,
                            azureRedisPackage,
                            CreatePackage("Aspire.Hosting.CommunityToolkit.Redis", "9.2.0")
                        }
                        );
                };

                runner.AddPackageAsyncCallback = (projectFilePath, packageName, packageVersion, nugetSource, noRestore, options, cancellationToken) =>
                {
                    // Simulate adding the package.
                    return 0; // Success.
                };

                return runner;
            };
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<AddCommand>();
        var result = command.Parse("add");

        var exitCode = await result.InvokeAsync().DefaultTimeout();
        Assert.Equal(0, exitCode);
        Assert.Equal(
            ["Aspire.Hosting.Azure.Redis", "Aspire.Hosting.CommunityToolkit.Redis", "Aspire.Hosting.Docker", "Aspire.Hosting.Redis", "CommunityToolkit.Aspire.Hosting.Aardvark"],
            promptedPackages);
    }

    [Fact]
    public async Task AddCommandDoesNotPromptForIntegrationArgumentIfSpecifiedOnCommandLine()
    {
        var promptedForIntegrationPackages = false;

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {

            options.AddCommandPrompterFactory = (sp) =>
            {
                var interactionService = sp.GetRequiredService<IInteractionService>();
                var prompter = new TestAddCommandPrompter(interactionService, sp.GetRequiredService<CliExecutionContext>());

                prompter.PromptForIntegrationCallback = (packages) =>
                {
                    promptedForIntegrationPackages = true;
                    throw new InvalidOperationException("Should not have been prompted for integration packages.");
                };

                return prompter;
            };

            options.ProjectLocatorFactory = _ => new TestProjectLocator();

            options.DotNetCliRunnerFactory = (sp) =>
            {
                var runner = new TestDotNetCliRunner();
                runner.SearchPackagesAsyncCallback = (dir, query, exactMatch, prerelease, take, skip, nugetSource, useCache, options, cancellationToken) =>
                {
                    var dockerPackage = new NuGetPackage()
                    {
                        Id = "Aspire.Hosting.Docker",
                        Source = "nuget",
                        Version = "9.2.0"
                    };

                    var redisPackage = new NuGetPackage()
                    {
                        Id = "Aspire.Hosting.Redis",
                        Source = "nuget",
                        Version = "9.2.0"
                    };

                    var azureRedisPackage = new NuGetPackage()
                    {
                        Id = "Aspire.Hosting.Azure.Redis",
                        Source = "nuget",
                        Version = "9.2.0"
                    };

                    return (
                        0, // Exit code.
                        new NuGetPackage[] { dockerPackage, redisPackage, azureRedisPackage } //
                        );
                };

                runner.AddPackageAsyncCallback = (projectFilePath, packageName, packageVersion, nugetSource, noRestore, options, cancellationToken) =>
                {
                    // Simulate adding the package.
                    return 0; // Success.
                };

                return runner;
            };
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<AddCommand>();
        var result = command.Parse("add docker");

        var exitCode = await result.InvokeAsync().DefaultTimeout();
        Assert.Equal(0, exitCode);
        Assert.False(promptedForIntegrationPackages);
    }

    [Fact]
    public async Task AddCommandDoesNotPromptForVersionIfSpecifiedOnCommandLine()
    {
        var promptedForIntegrationPackages = false;
        var promptedForVersion = false;

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {

            options.AddCommandPrompterFactory = (sp) =>
            {
                var interactionService = sp.GetRequiredService<IInteractionService>();
                var prompter = new TestAddCommandPrompter(interactionService, sp.GetRequiredService<CliExecutionContext>());

                prompter.PromptForIntegrationCallback = (packages) =>
                {
                    promptedForIntegrationPackages = true;
                    throw new InvalidOperationException("Should not have been prompted for integration packages.");
                };

                prompter.PromptForIntegrationVersionCallback = (packages) =>
                {
                    promptedForVersion = true;
                    throw new InvalidOperationException("Should not have been prompted for integration version.");
                };

                return prompter;
            };

            options.ProjectLocatorFactory = _ => new TestProjectLocator();

            options.DotNetCliRunnerFactory = (sp) =>
            {
                var runner = new TestDotNetCliRunner();
                runner.SearchPackagesAsyncCallback = (dir, query, exactMatch, prerelease, take, skip, nugetSource, useCache, options, cancellationToken) =>
                {
                    var dockerPackage = new NuGetPackage()
                    {
                        Id = "Aspire.Hosting.Docker",
                        Source = "nuget",
                        Version = "9.2.0"
                    };

                    var redisPackage = new NuGetPackage()
                    {
                        Id = "Aspire.Hosting.Redis",
                        Source = "nuget",
                        Version = "9.2.0"
                    };

                    var azureRedisPackage = new NuGetPackage()
                    {
                        Id = "Aspire.Hosting.Azure.Redis",
                        Source = "nuget",
                        Version = "9.2.0"
                    };

                    return (
                        0, // Exit code.
                        new NuGetPackage[] { dockerPackage, redisPackage, azureRedisPackage } //
                        );
                };

                runner.AddPackageAsyncCallback = (projectFilePath, packageName, packageVersion, nugetSource, noRestore, options, cancellationToken) =>
                {
                    // Simulate adding the package.
                    return 0; // Success.
                };

                return runner;
            };
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<AddCommand>();
        var result = command.Parse("add docker --version 9.2.0");

        var exitCode = await result.InvokeAsync().DefaultTimeout();
        Assert.Equal(0, exitCode);
        Assert.False(promptedForIntegrationPackages);
        Assert.False(promptedForVersion);
    }

    [Fact]
    public async Task AddCommandInteractiveDoesNotPromptForVersionIfSpecifiedOnCommandLine()
    {
        var promptedForIntegrationPackages = false;
        var promptedForVersion = false;

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateInteractiveHostEnvironment();
            options.AddCommandPrompterFactory = (sp) =>
            {
                var interactionService = sp.GetRequiredService<IInteractionService>();
                var prompter = new TestAddCommandPrompter(interactionService, sp.GetRequiredService<CliExecutionContext>());

                prompter.PromptForIntegrationCallback = (packages) =>
                {
                    promptedForIntegrationPackages = true;
                    throw new InvalidOperationException("Should not have been prompted for integration packages.");
                };

                prompter.PromptForIntegrationVersionCallback = (packages) =>
                {
                    promptedForVersion = true;
                    throw new InvalidOperationException("Should not have been prompted for integration version.");
                };

                return prompter;
            };

            options.ProjectLocatorFactory = _ => new TestProjectLocator();

            options.DotNetCliRunnerFactory = (sp) =>
            {
                var runner = new TestDotNetCliRunner();
                runner.SearchPackagesAsyncCallback = (dir, query, exactMatch, prerelease, take, skip, nugetSource, useCache, options, cancellationToken) =>
                {
                    var dockerPackage = new NuGetPackage()
                    {
                        Id = "Aspire.Hosting.Docker",
                        Source = "nuget",
                        Version = "9.2.0"
                    };

                    var redisPackage = new NuGetPackage()
                    {
                        Id = "Aspire.Hosting.Redis",
                        Source = "nuget",
                        Version = "9.2.0"
                    };

                    var azureRedisPackage = new NuGetPackage()
                    {
                        Id = "Aspire.Hosting.Azure.Redis",
                        Source = "nuget",
                        Version = "9.2.0"
                    };

                    return (
                        0,
                        new NuGetPackage[] { dockerPackage, redisPackage, azureRedisPackage }
                    );
                };

                runner.AddPackageAsyncCallback = (projectFilePath, packageName, packageVersion, nugetSource, noRestore, options, cancellationToken) => 0;

                return runner;
            };
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<AddCommand>();
        var result = command.Parse("add docker --version 9.2.0");

        var exitCode = await result.InvokeAsync().DefaultTimeout();
        Assert.Equal(0, exitCode);
        Assert.False(promptedForIntegrationPackages);
        Assert.False(promptedForVersion);
    }

    [Fact]
    public async Task AddCommandDoesNotPromptForVersionWhenSpecifiedVersionIsFoundViaExactMatchSearch()
    {
        var promptedForVersion = false;
        var selectedPackageVersion = string.Empty;
        var exactMatchQueries = new List<string>();

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.AddCommandPrompterFactory = (sp) =>
            {
                var interactionService = sp.GetRequiredService<IInteractionService>();
                var prompter = new TestAddCommandPrompter(interactionService, sp.GetRequiredService<CliExecutionContext>());
                prompter.PromptForIntegrationVersionCallback = (packages) =>
                {
                    promptedForVersion = true;
                    throw new InvalidOperationException("Should not have been prompted for integration version.");
                };

                return prompter;
            };

            options.ProjectLocatorFactory = _ => new TestProjectLocator();

            options.DotNetCliRunnerFactory = (sp) =>
            {
                var runner = new TestDotNetCliRunner();
                runner.SearchPackagesAsyncCallback = (dir, query, exactMatch, prerelease, take, skip, nugetSource, useCache, invocationOptions, cancellationToken) =>
                {
                    if (!exactMatch)
                    {
                        return (0, [
                            new NuGetPackage
                            {
                                Id = "Aspire.Hosting.Redis",
                                Source = "nuget",
                                Version = "13.3.0"
                            }
                        ]);
                    }

                    exactMatchQueries.Add(query);

                    return query switch
                    {
                        "Aspire.Hosting.Redis" => (0, [
                            new NuGetPackage { Id = "Aspire.Hosting.Redis", Source = "nuget", Version = "13.3.0" },
                            new NuGetPackage { Id = "Aspire.Hosting.Redis", Source = "nuget", Version = "13.2.0" }
                        ]),
                        _ => (0, Array.Empty<NuGetPackage>())
                    };
                };

                runner.AddPackageAsyncCallback = (projectFilePath, packageName, packageVersion, nugetSource, noRestore, invocationOptions, cancellationToken) =>
                {
                    selectedPackageVersion = packageVersion;
                    return 0;
                };

                return runner;
            };
        });

        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<AddCommand>();
        var result = command.Parse("add redis --version 13.2.0");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(0, exitCode);
        Assert.False(promptedForVersion);
        Assert.Equal("13.2.0", selectedPackageVersion);
        Assert.Equal(2, exactMatchQueries.Count);
        Assert.All(exactMatchQueries, query => Assert.Equal("Aspire.Hosting.Redis", query));
    }

    [Fact]
    public async Task AddCommandUsesChannelMappingsWhenSearchingForSpecifiedVersion()
    {
        const string source = "https://packages.example.com/v3/index.json";
        var selectedPackageVersion = string.Empty;
        string? exactVersionNuGetConfig = null;
        var cache = new FakeNuGetPackageCache
        {
            GetIntegrationPackagesAsyncCallback = (_, _, _, _) =>
                Task.FromResult<IEnumerable<NuGetPackage>>(
                    [CreatePackage("Aspire.Hosting.Redis", "13.3.0")]),
            GetPackageVersionsAsyncCallback = (_, _, _, nugetConfigFile, _, _) =>
            {
                exactVersionNuGetConfig = nugetConfigFile is null
                    ? null
                    : File.ReadAllText(nugetConfigFile.FullName);
                return Task.FromResult<IEnumerable<NuGetPackage>>(
                    [CreatePackage("Aspire.Hosting.Redis", "13.2.0")]);
            }
        };
        var channel = PackageChannel.CreateExplicitChannel(
            "daily",
            PackageChannelQuality.Stable,
            [new PackageMapping("Aspire*", source)],
            cache,
            new TestFeatures(),
            NullLogger.Instance);

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var appHostFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "apphost.ts"));
        File.WriteAllText(appHostFile.FullName, string.Empty);
        File.WriteAllText(Path.Combine(workspace.WorkspaceRoot.FullName, AspireConfigFile.FileName), """
            {
              "channel": "daily"
            }
            """);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.ProjectLocatorFactory = _ => new TestProjectLocator
            {
                UseOrFindAppHostProjectFileWithBehaviorAsyncCallback = (_, _, _, _) =>
                    Task.FromResult(new AppHostProjectSearchResult(appHostFile, [appHostFile]))
            };
            options.PackagingServiceFactory = _ => new TestPackagingService
            {
                GetChannelsAsyncCallback = _ => Task.FromResult<IEnumerable<PackageChannel>>([channel])
            };
        });
        var tsFactory = new TestTypeScriptStarterProjectFactory((_, _, _) => Task.FromResult(true));
        tsFactory.Project.AddPackageAsyncCallback = (context, _) =>
        {
            selectedPackageVersion = context.PackageVersion;
            return Task.FromResult(true);
        };
        services.AddSingleton<IAppHostProjectFactory>(tsFactory);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<AddCommand>();
        var result = command.Parse("add redis --version 13.2.0");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Equal("13.2.0", selectedPackageVersion);
        Assert.NotNull(exactVersionNuGetConfig);
        var config = XDocument.Parse(exactVersionNuGetConfig);
        var selectedSource = Assert.Single(config.Descendants("packageSources").Elements("add"),
            element => element.Attribute("value")?.Value == source);
        var sourceKey = selectedSource.Attribute("key")?.Value;
        Assert.NotNull(sourceKey);
        var selectedMapping = Assert.Single(config.Descendants("packageSourceMapping").Elements("packageSource"),
            element => element.Attribute("key")?.Value == sourceKey);
        Assert.Equal(["Aspire*"], selectedMapping.Elements("package").Select(element => element.Attribute("pattern")?.Value));
    }

    [Fact]
    public async Task AddCommandInteractiveDoesNotPromptForVersionWhenSpecifiedVersionIsFoundViaExactMatchSearch()
    {
        var promptedForIntegration = false;
        var promptedForVersion = false;
        var selectedPackageVersion = string.Empty;
        var exactMatchQueries = new List<string>();

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateInteractiveHostEnvironment();
            options.AddCommandPrompterFactory = (sp) =>
            {
                var interactionService = sp.GetRequiredService<IInteractionService>();
                var prompter = new TestAddCommandPrompter(interactionService, sp.GetRequiredService<CliExecutionContext>());
                prompter.PromptForIntegrationCallback = (packages) =>
                {
                    promptedForIntegration = true;
                    throw new InvalidOperationException("Should not have been prompted for integration selection.");
                };
                prompter.PromptForIntegrationVersionCallback = (packages) =>
                {
                    promptedForVersion = true;
                    throw new InvalidOperationException("Should not have been prompted for integration version.");
                };

                return prompter;
            };

            options.ProjectLocatorFactory = _ => new TestProjectLocator();

            options.DotNetCliRunnerFactory = (sp) =>
            {
                var runner = new TestDotNetCliRunner();
                runner.SearchPackagesAsyncCallback = (dir, query, exactMatch, prerelease, take, skip, nugetSource, useCache, invocationOptions, cancellationToken) =>
                {
                    if (!exactMatch)
                    {
                        return (0, [
                            new NuGetPackage
                            {
                                Id = "Aspire.Hosting.Redis",
                                Source = "nuget",
                                Version = "13.3.0"
                            }
                        ]);
                    }

                    exactMatchQueries.Add(query);

                    return query switch
                    {
                        "Aspire.Hosting.Redis" => (0, [
                            new NuGetPackage { Id = "Aspire.Hosting.Redis", Source = "nuget", Version = "13.3.0" },
                            new NuGetPackage { Id = "Aspire.Hosting.Redis", Source = "nuget", Version = "13.2.0" }
                        ]),
                        _ => (0, Array.Empty<NuGetPackage>())
                    };
                };

                runner.AddPackageAsyncCallback = (projectFilePath, packageName, packageVersion, nugetSource, noRestore, invocationOptions, cancellationToken) =>
                {
                    selectedPackageVersion = packageVersion;
                    return 0;
                };

                return runner;
            };
        });

        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<AddCommand>();
        var result = command.Parse("add redis --version 13.2.0");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(0, exitCode);
        Assert.False(promptedForIntegration);
        Assert.False(promptedForVersion);
        Assert.Equal("13.2.0", selectedPackageVersion);
        Assert.Equal(2, exactMatchQueries.Count);
        Assert.All(exactMatchQueries, query => Assert.Equal("Aspire.Hosting.Redis", query));
    }

    [Theory]
    [InlineData("redis")]
    [InlineData("Aspire.Hosting.Redis")]
    public async Task AddCommandInteractiveDoesNotPromptForIntegrationWhenExactMatchIsFound(string integrationName)
    {
        var promptedForIntegration = false;
        var promptedForVersion = false;
        var selectedPackageName = string.Empty;
        var selectedPackageVersion = string.Empty;

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateInteractiveHostEnvironment();
            options.AddCommandPrompterFactory = (sp) =>
            {
                var interactionService = sp.GetRequiredService<IInteractionService>();
                var prompter = new TestAddCommandPrompter(interactionService, sp.GetRequiredService<CliExecutionContext>());
                prompter.PromptForIntegrationCallback = (packages) =>
                {
                    promptedForIntegration = true;
                    throw new InvalidOperationException("Should not have been prompted for integration selection.");
                };
                prompter.PromptForIntegrationVersionCallback = (packages) =>
                {
                    promptedForVersion = true;
                    return packages.Single(package => package.Package.Version == "13.2.0");
                };

                return prompter;
            };

            options.ProjectLocatorFactory = _ => new TestProjectLocator();

            options.DotNetCliRunnerFactory = (sp) =>
            {
                var runner = new TestDotNetCliRunner();
                runner.SearchPackagesAsyncCallback = (dir, query, exactMatch, prerelease, take, skip, nugetSource, useCache, invocationOptions, cancellationToken) =>
                {
                    return (0, [
                        new NuGetPackage { Id = "Aspire.Hosting.Redis", Source = "nuget", Version = "13.3.0" },
                        new NuGetPackage { Id = "Aspire.Hosting.Redis", Source = "nuget", Version = "13.2.0" }
                    ]);
                };

                runner.AddPackageAsyncCallback = (projectFilePath, packageName, packageVersion, nugetSource, noRestore, invocationOptions, cancellationToken) =>
                {
                    selectedPackageName = packageName;
                    selectedPackageVersion = packageVersion;
                    return 0;
                };

                return runner;
            };
        });

        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<AddCommand>();
        var result = command.Parse($"add {integrationName}");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(0, exitCode);
        Assert.False(promptedForIntegration);
        Assert.True(promptedForVersion);
        Assert.Equal("Aspire.Hosting.Redis", selectedPackageName);
        Assert.Equal("13.2.0", selectedPackageVersion);
    }

    [Fact]
    public async Task AddCommandSearchesEachPackageIdOnceWhenExactMatchFallsBackAcrossSharedChannel()
    {
        var promptedForVersion = false;
        var selectedPackageVersion = string.Empty;
        var exactMatchQueryCounts = new Dictionary<string, int>(StringComparer.Ordinal);

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.AddCommandPrompterFactory = (sp) =>
            {
                var interactionService = sp.GetRequiredService<IInteractionService>();
                var prompter = new TestAddCommandPrompter(interactionService, sp.GetRequiredService<CliExecutionContext>());
                prompter.PromptForIntegrationVersionCallback = (packages) =>
                {
                    promptedForVersion = true;
                    throw new InvalidOperationException("Should not have been prompted for integration version.");
                };

                return prompter;
            };

            options.ProjectLocatorFactory = _ => new TestProjectLocator();

            options.DotNetCliRunnerFactory = (sp) =>
            {
                var runner = new TestDotNetCliRunner();
                runner.SearchPackagesAsyncCallback = (dir, query, exactMatch, prerelease, take, skip, nugetSource, useCache, invocationOptions, cancellationToken) =>
                {
                    if (!exactMatch)
                    {
                        return (0, [
                            new NuGetPackage { Id = "Aspire.Hosting.Redis", Source = "implicit", Version = "13.3.0" },
                            new NuGetPackage { Id = "Aspire.Hosting.Redis", Source = "implicit", Version = "13.3.1" }
                        ]);
                    }

                    exactMatchQueryCounts[query] = exactMatchQueryCounts.GetValueOrDefault(query) + 1;

                    return query switch
                    {
                        "Aspire.Hosting.Redis" => (0, [
                            new NuGetPackage { Id = "Aspire.Hosting.Redis", Source = "implicit", Version = "13.3.0" },
                            new NuGetPackage { Id = "Aspire.Hosting.Redis", Source = "implicit", Version = "13.2.0" }
                        ]),
                        _ => (0, Array.Empty<NuGetPackage>())
                    };
                };

                runner.AddPackageAsyncCallback = (projectFilePath, packageName, packageVersion, nugetSource, noRestore, invocationOptions, cancellationToken) =>
                {
                    selectedPackageVersion = packageVersion;
                    return 0;
                };

                return runner;
            };
        });

        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<AddCommand>();
        var result = command.Parse("add redis --version 13.2.0");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(0, exitCode);
        Assert.False(promptedForVersion);
        Assert.Equal("13.2.0", selectedPackageVersion);
        Assert.Equal(2, exactMatchQueryCounts["Aspire.Hosting.Redis"]);
    }

    [Fact]
    public async Task AddCommandWithoutIntegrationNameDoesNotPromptForVersionWhenSpecifiedVersionIsFoundViaExactMatchSearch()
    {
        var promptedForVersion = false;
        var selectedPackageVersion = string.Empty;

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateInteractiveHostEnvironment();
            options.AddCommandPrompterFactory = (sp) =>
            {
                var interactionService = sp.GetRequiredService<IInteractionService>();
                var prompter = new TestAddCommandPrompter(interactionService, sp.GetRequiredService<CliExecutionContext>());
                prompter.PromptForIntegrationCallback = (packages) => packages.Single(package => package.Package.Id == "Aspire.Hosting.Redis");
                prompter.PromptForIntegrationVersionCallback = (packages) =>
                {
                    promptedForVersion = true;
                    throw new InvalidOperationException("Should not have been prompted for integration version.");
                };

                return prompter;
            };

            options.ProjectLocatorFactory = _ => new TestProjectLocator();

            options.DotNetCliRunnerFactory = (sp) =>
            {
                var runner = new TestDotNetCliRunner();
                runner.SearchPackagesAsyncCallback = (dir, query, exactMatch, prerelease, take, skip, nugetSource, useCache, invocationOptions, cancellationToken) =>
                {
                    if (!exactMatch)
                    {
                        return (0, [
                            new NuGetPackage { Id = "Aspire.Hosting.Redis", Source = "nuget", Version = "13.3.0" },
                            new NuGetPackage { Id = "Aspire.Hosting.Docker", Source = "nuget", Version = "13.3.0" }
                        ]);
                    }

                    return query switch
                    {
                        "Aspire.Hosting.Redis" => (0, [
                            new NuGetPackage { Id = "Aspire.Hosting.Redis", Source = "nuget", Version = "13.3.0" },
                            new NuGetPackage { Id = "Aspire.Hosting.Redis", Source = "nuget", Version = "13.2.0" }
                        ]),
                        "Aspire.Hosting.Docker" => (0, [
                            new NuGetPackage { Id = "Aspire.Hosting.Docker", Source = "nuget", Version = "13.3.0" }
                        ]),
                        _ => (0, Array.Empty<NuGetPackage>())
                    };
                };

                runner.AddPackageAsyncCallback = (projectFilePath, packageName, packageVersion, nugetSource, noRestore, invocationOptions, cancellationToken) =>
                {
                    selectedPackageVersion = packageVersion;
                    return 0;
                };

                return runner;
            };
        });

        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<AddCommand>();
        var result = command.Parse("add --version 13.2.0");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(0, exitCode);
        Assert.False(promptedForVersion);
        Assert.Equal("13.2.0", selectedPackageVersion);
    }

    [Fact]
    public async Task AddCommandShowsStatusWhenSearchingForSpecifiedVersionAfterPackageSelection()
    {
        var statusMessages = new List<string>();

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var testInteractionService = new TestInteractionService
        {
            ShowStatusCallback = statusMessages.Add
        };
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateInteractiveHostEnvironment();
            options.InteractionServiceFactory = _ => testInteractionService;
            options.AddCommandPrompterFactory = (sp) =>
            {
                var interactionService = sp.GetRequiredService<IInteractionService>();
                var prompter = new TestAddCommandPrompter(interactionService, sp.GetRequiredService<CliExecutionContext>());
                prompter.PromptForIntegrationCallback = (packages) => packages.Single(package => package.Package.Id == "Aspire.Hosting.Redis");
                prompter.PromptForIntegrationVersionCallback = (packages) =>
                    throw new InvalidOperationException("Should not have been prompted for integration version.");

                return prompter;
            };

            options.ProjectLocatorFactory = _ => new TestProjectLocator();

            options.DotNetCliRunnerFactory = (sp) =>
            {
                var runner = new TestDotNetCliRunner();
                runner.SearchPackagesAsyncCallback = (dir, query, exactMatch, prerelease, take, skip, nugetSource, useCache, invocationOptions, cancellationToken) =>
                {
                    if (!exactMatch)
                    {
                        return (0, [
                            new NuGetPackage { Id = "Aspire.Hosting.Redis", Source = "nuget", Version = "13.3.0" },
                            new NuGetPackage { Id = "Aspire.Hosting.Docker", Source = "nuget", Version = "13.3.0" }
                        ]);
                    }

                    return query switch
                    {
                        "Aspire.Hosting.Redis" => (0, [
                            new NuGetPackage { Id = "Aspire.Hosting.Redis", Source = "nuget", Version = "13.3.0" },
                            new NuGetPackage { Id = "Aspire.Hosting.Redis", Source = "nuget", Version = "13.2.0" }
                        ]),
                        "Aspire.Hosting.Docker" => (0, [
                            new NuGetPackage { Id = "Aspire.Hosting.Docker", Source = "nuget", Version = "13.3.0" }
                        ]),
                        _ => (0, Array.Empty<NuGetPackage>())
                    };
                };

                runner.AddPackageAsyncCallback = (projectFilePath, packageName, packageVersion, nugetSource, noRestore, invocationOptions, cancellationToken) => 0;

                return runner;
            };
        });

        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<AddCommand>();
        var result = command.Parse("add --version 13.2.0");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(0, exitCode);
        Assert.Contains(AddCommandStrings.SearchingForAspirePackages, statusMessages);
        Assert.Contains(string.Format(AddCommandStrings.SearchingForSpecifiedPackageVersion, "Aspire.Hosting.Redis", "13.2.0"), statusMessages);
    }

    [Fact]
    public async Task AddCommandFailsWhenSpecifiedVersionDoesNotExist()
    {
        var promptedForVersion = false;
        var addPackageWasCalled = false;
        var testInteractionService = new TestInteractionService();

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateNonInteractiveHostEnvironment();
            options.InteractionServiceFactory = _ => testInteractionService;
            options.AddCommandPrompterFactory = (sp) =>
            {
                var interactionService = sp.GetRequiredService<IInteractionService>();
                var prompter = new TestAddCommandPrompter(interactionService, sp.GetRequiredService<CliExecutionContext>());
                prompter.PromptForIntegrationVersionCallback = (packages) =>
                {
                    promptedForVersion = true;
                    throw new InvalidOperationException("Should not have been prompted for integration version.");
                };

                return prompter;
            };

            options.ProjectLocatorFactory = _ => new TestProjectLocator();

            options.DotNetCliRunnerFactory = (sp) =>
            {
                var runner = new TestDotNetCliRunner();
                runner.SearchPackagesAsyncCallback = (dir, query, exactMatch, prerelease, take, skip, nugetSource, useCache, invocationOptions, cancellationToken) =>
                {
                    if (!exactMatch)
                    {
                        return (0, [
                            new NuGetPackage { Id = "Aspire.Hosting.Redis", Source = "nuget", Version = "13.3.0" }
                        ]);
                    }

                    return query switch
                    {
                        "Aspire.Hosting.Redis" => (0, [
                            new NuGetPackage { Id = "Aspire.Hosting.Redis", Source = "nuget", Version = "13.3.0" }
                        ]),
                        _ => (0, Array.Empty<NuGetPackage>())
                    };
                };

                runner.AddPackageAsyncCallback = (projectFilePath, packageName, packageVersion, nugetSource, noRestore, invocationOptions, cancellationToken) =>
                {
                    addPackageWasCalled = true;
                    return 0;
                };

                return runner;
            };
        });

        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<AddCommand>();
        var result = command.Parse("add redis --version 13.2.0");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.FailedToAddPackage, exitCode);
        Assert.False(promptedForVersion);
        Assert.False(addPackageWasCalled);
        Assert.Contains(testInteractionService.DisplayedErrors, error => error.Contains("13.2.0") && error.Contains("Aspire.Hosting.Redis"));
    }

    [Fact]
    public async Task AddCommandInteractiveFailsWhenSpecifiedVersionDoesNotExist()
    {
        var promptedForIntegration = false;
        var promptedForVersion = false;
        var addPackageWasCalled = false;
        var testInteractionService = new TestInteractionService();

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateInteractiveHostEnvironment();
            options.InteractionServiceFactory = _ => testInteractionService;
            options.AddCommandPrompterFactory = (sp) =>
            {
                var interactionService = sp.GetRequiredService<IInteractionService>();
                var prompter = new TestAddCommandPrompter(interactionService, sp.GetRequiredService<CliExecutionContext>());
                prompter.PromptForIntegrationCallback = (packages) =>
                {
                    promptedForIntegration = true;
                    throw new InvalidOperationException("Should not have been prompted for integration selection.");
                };
                prompter.PromptForIntegrationVersionCallback = (packages) =>
                {
                    promptedForVersion = true;
                    throw new InvalidOperationException("Should not have been prompted for integration version.");
                };

                return prompter;
            };

            options.ProjectLocatorFactory = _ => new TestProjectLocator();

            options.DotNetCliRunnerFactory = (sp) =>
            {
                var runner = new TestDotNetCliRunner();
                runner.SearchPackagesAsyncCallback = (dir, query, exactMatch, prerelease, take, skip, nugetSource, useCache, invocationOptions, cancellationToken) =>
                {
                    if (!exactMatch)
                    {
                        return (0, [
                            new NuGetPackage { Id = "Aspire.Hosting.Redis", Source = "nuget", Version = "13.3.0" }
                        ]);
                    }

                    return query switch
                    {
                        "Aspire.Hosting.Redis" => (0, [
                            new NuGetPackage { Id = "Aspire.Hosting.Redis", Source = "nuget", Version = "13.3.0" }
                        ]),
                        _ => (0, Array.Empty<NuGetPackage>())
                    };
                };

                runner.AddPackageAsyncCallback = (projectFilePath, packageName, packageVersion, nugetSource, noRestore, invocationOptions, cancellationToken) =>
                {
                    addPackageWasCalled = true;
                    return 0;
                };

                return runner;
            };
        });

        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<AddCommand>();
        var result = command.Parse("add redis --version 13.2.0");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.FailedToAddPackage, exitCode);
        Assert.False(promptedForIntegration);
        Assert.False(promptedForVersion);
        Assert.False(addPackageWasCalled);
        Assert.Contains(testInteractionService.DisplayedErrors, error => error.Contains("13.2.0") && error.Contains("Aspire.Hosting.Redis"));
    }

    [Fact]
    public async Task AddCommandPromptsForDisambiguation()
    {
        IEnumerable<(string FriendlyName, NuGetPackage Package, PackageChannel Channel)>? promptedPackages = null;
        string? addedPackageName = null;
        string? addedPackageVersion = null;

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateInteractiveHostEnvironment();

            options.AddCommandPrompterFactory = (sp) =>
            {
                var interactionService = sp.GetRequiredService<IInteractionService>();
                var prompter = new TestAddCommandPrompter(interactionService, sp.GetRequiredService<CliExecutionContext>());

                prompter.PromptForIntegrationCallback = (packages) =>
                {
                    promptedPackages = packages;
                    return packages.Single(p => p.Package.Id == "Aspire.Hosting.Redis");
                };

                return prompter;
            };

            options.ProjectLocatorFactory = _ => new TestProjectLocator();

            options.DotNetCliRunnerFactory = (sp) =>
            {
                var runner = new TestDotNetCliRunner();
                runner.SearchPackagesAsyncCallback = (dir, query, exactMatch, prerelease, take, skip, nugetSource, useCache, options, cancellationToken) =>
                {
                    var dockerPackage = new NuGetPackage()
                    {
                        Id = "Aspire.Hosting.Docker",
                        Source = "nuget",
                        Version = "9.2.0"
                    };

                    var redisPackage = new NuGetPackage()
                    {
                        Id = "Aspire.Hosting.Redis",
                        Source = "nuget",
                        Version = "9.2.0"
                    };

                    var azureRedisPackage = new NuGetPackage()
                    {
                        Id = "Aspire.Hosting.Azure.Redis",
                        Source = "nuget",
                        Version = "9.2.0"
                    };

                    return (
                        0, // Exit code.
                        new NuGetPackage[] { dockerPackage, redisPackage, azureRedisPackage } //
                        );
                };

                runner.AddPackageAsyncCallback = (projectFilePath, packageName, packageVersion, nugetSource, noRestore, options, cancellationToken) =>
                {
                    addedPackageName = packageName;
                    addedPackageVersion = packageVersion;
                    return 0; // Success.
                };

                return runner;
            };
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<AddCommand>();
        var result = command.Parse("add red");

        var exitCode = await result.InvokeAsync().DefaultTimeout();
        Assert.Equal(0, exitCode);
        Assert.Collection(
            promptedPackages!,
            p => Assert.Equal("Aspire.Hosting.Redis", p.Package.Id),
            p => Assert.Equal("Aspire.Hosting.Azure.Redis", p.Package.Id)
            );
        Assert.Equal("Aspire.Hosting.Redis", addedPackageName);
        Assert.Equal("9.2.0", addedPackageVersion);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task AddCommandUsesSourceForDiscoveryAndPackageRestore(bool mappingEnabled, bool installSucceeds)
    {
        string? restoreDirectory = null;
        string[] integrationSources = [];
        string[] dependencySources = [];
        string[] sdkSources = [];
        var interaction = new TestInteractionService();
        var searchSources = new ConcurrentBag<string[]>();
        const string expectedSource = "https://custom-nuget-source.test/v3/index.json";
        const string dependencySource = "https://dependencies.test/v3/index.json";
        const string sdkSource = "https://sdk.test/v3/index.json";

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var appHostDirectory = workspace.CreateDirectory("AppHost");
        var appHostFile = new FileInfo(Path.Combine(appHostDirectory.FullName, "AppHost.csproj"));
        File.WriteAllText(appHostFile.FullName, "<Project />");
        var configPath = Path.Combine(appHostDirectory.FullName, "NuGet.Config");
        var sdkFeed = mappingEnabled ? $"""<add key="sdk" value="{sdkSource}" />""" : "";
        var mapping = mappingEnabled ? """
              <packageSourceMapping>
                <clear />
                <packageSource key="dependencies"><package pattern="*" /></packageSource>
                <packageSource key="sdk">
                  <package pattern="Aspire*" />
                  <package pattern="Aspire.Hosting.Redis" />
                </packageSource>
              </packageSourceMapping>
            """ : "";
        File.WriteAllText(configPath, $$"""
            <configuration>
              <packageSources>
                <clear />
                <add key="dependencies" value="{{dependencySource}}" />
                {{sdkFeed}}
              </packageSources>
            {{mapping}}
            </configuration>
            """);
        var originalConfig = File.ReadAllBytes(configPath);
        File.WriteAllText(Path.Combine(workspace.WorkspaceRoot.FullName, AspireConfigFile.FileName), """
            {
              "channel": "unavailable-channel"
            }
            """);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.InteractionServiceFactory = _ => interaction;
            options.NuGetClientFactory = _ => NuGetTestHelper.CreateClient();
            // Makes it easier to isolate behavior in test case by disabling one
            // of the concurrent calls to the NuGetCache from the prefetcher.
            options.DisabledFeatures = [KnownFeatures.UpdateNotificationsEnabled];

            options.AddCommandPrompterFactory = (sp) =>
            {
                var interactionService = sp.GetRequiredService<IInteractionService>();
                return new TestAddCommandPrompter(interactionService, sp.GetRequiredService<CliExecutionContext>());
            };

            options.ProjectLocatorFactory = _ => new TestProjectLocator();

            options.DotNetCliRunnerFactory = (sp) =>
            {
                var runner = new TestDotNetCliRunner();
                runner.SearchPackagesAsyncCallback = (dir, query, exactMatch, prerelease, take, skip, nugetConfigFile, useCache, options, cancellationToken) =>
                {
                    var warning = Assert.Single(interaction.DisplayedMessages,
                        message => message.Message == $"[yellow]{SharedCommandStrings.SourceTrustWarning}[/]");
                    Assert.Equal(ConsoleOutput.Error, warning.ConsoleOverride);
                    Assert.Null(nugetConfigFile);
                    Assert.True(File.Exists(Path.Combine(dir.FullName, "NuGet.Config")));
                    var settings = NuGetTestHelper.LoadSettings(dir.FullName);
                    searchSources.Add(new PackageSourceProvider(settings)
                        .LoadPackageSources()
                        .Where(source => source.IsEnabled)
                        .Select(source => source.Source)
                        .ToArray());

                    var redisPackage = new NuGetPackage()
                    {
                        Id = "Aspire.Hosting.Redis",
                        Source = expectedSource,
                        Version = "9.2.0"
                    };

                    return (
                        0, // Exit code.
                        new NuGetPackage[] { redisPackage } //
                        );
                };

                runner.AddPackageAsyncCallback = (projectFilePath, packageName, packageVersion, nugetSource, noRestore, options, cancellationToken) =>
                {
                    Assert.Null(nugetSource);
                    Assert.False(noRestore);
                    Assert.NotNull(options.EnvironmentVariables);
                    restoreDirectory = options.EnvironmentVariables["RestoreRootConfigDirectory"];
                    var settings = NuGetTestHelper.LoadSettings(restoreDirectory);
                    integrationSources = NuGetTestHelper.GetEligiblePackageSources(settings, "Aspire.Hosting.Redis");
                    dependencySources = NuGetTestHelper.GetEligiblePackageSources(settings, "StackExchange.Redis");
                    sdkSources = NuGetTestHelper.GetEligiblePackageSources(settings, "Aspire.AppHost.Sdk");
                    return installSucceeds ? 0 : 1;
                };

                return runner;
            };
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<AddCommand>();
        var result = command.Parse($"add redis --source {expectedSource} --apphost \"{appHostFile.FullName}\"");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(installSucceeds ? CliExitCodes.Success : CliExitCodes.FailedToAddPackage, exitCode);
        Assert.NotNull(restoreDirectory);
        Assert.Equal([expectedSource], integrationSources);
        string[] unmappedSources = [expectedSource, dependencySource];
        Assert.Equal(mappingEnabled ? [dependencySource] : unmappedSources, dependencySources);
        Assert.Equal(mappingEnabled ? [sdkSource] : unmappedSources, sdkSources);
        Assert.False(Directory.Exists(restoreDirectory));
        Assert.Equal(originalConfig, File.ReadAllBytes(configPath));
        Assert.NotEmpty(searchSources);
        Assert.All(searchSources, sources => Assert.Equal([expectedSource], sources));
        Assert.Single(interaction.DisplayedMessages,
            message => message.Message == $"[yellow]{SharedCommandStrings.SourceTrustWarning}[/]");
    }

    [Fact]
    public async Task AddCommandRejectsCredentialBearingSourceBeforeDiscovery()
    {
        const string source = "https://user:secret@custom-nuget-source.test/v3/index.json";
        var testInteractionService = new TestInteractionService();

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.InteractionServiceFactory = _ => testInteractionService;
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<AddCommand>();
        var result = command.Parse($"add redis --source {source}");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.InvalidCommand, exitCode);
        Assert.Contains(AddCommandStrings.SourceWithCredentialsNotSupported, testInteractionService.DisplayedErrors);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AddCommand_EmptyPackageList_IsRecordedOnlyWhenSearchIsIncomplete(bool limitReached)
    {
        var testInteractionService = new TestInteractionService();
        var telemetrySink = new TestSink();

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateInteractiveHostEnvironment();
            options.InteractionServiceFactory = _ => testInteractionService;
            options.TelemetryFactory = _ => TestTelemetryHelper.CreateInitializedTelemetry(telemetrySink);
            options.ProjectLocatorFactory = _ => new TestProjectLocator();
        });
        services.AddSingleton<INuGetPackageCache>(new FakeNuGetPackageCache { SearchLimitReached = limitReached });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<AddCommand>();
        var result = command.Parse("add");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.FailedToAddPackage, exitCode);
        var expectedError = limitReached ? AddCommandStrings.IntegrationSearchIncomplete : AddCommandStrings.NoIntegrationPackagesFound;
        Assert.Equal([expectedError], testInteractionService.DisplayedErrors);
        Assert.Equal(limitReached ? [expectedError] : [], TestTelemetryHelper.GetRecordedErrors(telemetrySink));

        var warnings = testInteractionService.DisplayedMessages.Where(message => message.Emoji.Equals(KnownEmojis.PoliceCarLight));
        if (limitReached)
        {
            var warning = Assert.Single(warnings);
            var limitWarning = string.Format(CultureInfo.CurrentCulture, SharedCommandStrings.NuGetSearchLimitWarning, NuGetSearchLimits.MaxResults);
            Assert.Equal($"[yellow]{limitWarning}[/]", warning.Message);
            Assert.Equal(ConsoleOutput.Error, warning.ConsoleOverride);
        }
        else
        {
            Assert.Empty(warnings);
        }
    }

    [Fact]
    public async Task AddCommand_NoMatchingPackages_DisplaysNoMatchesMessage()
    {
        string? displayedSubtleMessage = null;
        bool promptedForIntegration = false;

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateInteractiveHostEnvironment();

            options.InteractionServiceFactory = (sp) =>
            {
                var testInteractionService = new TestInteractionService();
                testInteractionService.DisplaySubtleMessageCallback = (message) =>
                {
                    displayedSubtleMessage = message;
                };
                return testInteractionService;
            };

            options.AddCommandPrompterFactory = (sp) =>
            {
                var interactionService = sp.GetRequiredService<IInteractionService>();
                var prompter = new TestAddCommandPrompter(interactionService, sp.GetRequiredService<CliExecutionContext>());
                prompter.PromptForIntegrationCallback = (packages) =>
                {
                    promptedForIntegration = true;
                    return packages.First();
                };
                return prompter;
            };

            options.ProjectLocatorFactory = _ => new TestProjectLocator();

            options.DotNetCliRunnerFactory = (sp) =>
            {
                var runner = new TestDotNetCliRunner();
                runner.SearchPackagesAsyncCallback = (dir, query, exactMatch, prerelease, take, skip, nugetSource, useCache, options, cancellationToken) =>
                {
                    var dockerPackage = new NuGetPackage()
                    {
                        Id = "Aspire.Hosting.Docker",
                        Source = "nuget",
                        Version = "9.2.0"
                    };

                    var redisPackage = new NuGetPackage()
                    {
                        Id = "Aspire.Hosting.Redis",
                        Source = "nuget",
                        Version = "9.2.0"
                    };

                    return (0, new NuGetPackage[] { dockerPackage, redisPackage });
                };

                runner.AddPackageAsyncCallback = (projectFilePath, packageName, packageVersion, nugetSource, noRestore, options, cancellationToken) =>
                {
                    return 0; // Success.
                };

                return runner;
            };
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<AddCommand>();
        var result = command.Parse("add nonexistentpackage");

        var exitCode = await result.InvokeAsync().DefaultTimeout();
        Assert.Equal(0, exitCode);
        Assert.True(promptedForIntegration);
        Assert.Equal(string.Format(AddCommandStrings.NoPackagesMatchedSearchTerm, "nonexistentpackage"), displayedSubtleMessage);
    }

    [Theory]
    [InlineData("Aspire.Hosting.Azure.Redis", "azure-redis")]
    [InlineData("CommunityToolkit.Aspire.Hosting.Cosmos", "communitytoolkit-cosmos")]
    [InlineData("Aspire.Hosting.Postgres", "postgres")]
    [InlineData("Acme.Aspire.Hosting.Foo.Bar", "acme-foo-bar")]
    [InlineData("Aspire.Hosting.Docker", "docker")]
    [InlineData("SomeOther.Package.Name", "someother-package-name")]
    public void GenerateFriendlyName_ProducesExpectedResults(string packageId, string expectedFriendlyName)
    {
        // Arrange
        var package = new NuGetPackage { Id = packageId, Version = "1.0.0", Source = "test" };

        // Act
        var result = IntegrationPackageSearchService.GenerateFriendlyName((package, null!)); // Null is OK for this test.

        // Assert
        Assert.Equal(expectedFriendlyName, result.FriendlyName);
        Assert.Equal(package, result.Package);
    }

    [Fact]
    public async Task AddCommandPrompter_WarnsOnceAcrossPackageAndVersionSelection()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var executionContext = workspace.CreateExecutionContext();
        var interaction = new TestInteractionService
        {
            PromptForSelectionCallback = (_, choices, _, _) => choices.Cast<object>().First()
        };
        var cache = new FakeNuGetPackageCache();
        var implicitChannel = PackageChannel.CreateImplicitChannel(cache, new TestFeatures(), NullLogger.Instance);
        const string feed = "https://example.test/team";
        var configuredChannel = new PackageChannel("integration:team", PackageChannelQuality.Both,
            [new PackageMapping("Aspire.Hosting.*", feed)], cache, new TestFeatures(), NullLogger.Instance)
        {
            IntegrationSource = new IntegrationSourceConfiguration { Name = "team", Source = feed }
        };
        (string FriendlyName, NuGetPackage Package, PackageChannel Channel)[] packages =
        [
            ("redis", new() { Id = "Aspire.Hosting.Redis", Version = "1.0.0", Source = feed }, configuredChannel),
            ("redis", new() { Id = "Aspire.Hosting.Redis", Version = "2.0.0", Source = PackageSources.NuGetOrg }, implicitChannel)
        ];
        var prompter = new AddCommandPrompter(interaction, executionContext);

        await prompter.PromptForIntegrationAsync(packages, CancellationToken.None);
        await prompter.PromptForIntegrationVersionAsync(packages, null, CancellationToken.None);

        var warning = Assert.Single(interaction.DisplayedMessages,
            message => message.Message == $"[yellow]{SharedCommandStrings.SourceTrustWarning}[/]");
        Assert.Equal(ConsoleOutput.Error, warning.ConsoleOverride);
        Assert.Equal(2, interaction.DisplayedRenderables.Count);
        Assert.Equal(2, interaction.GroupedSelectionPromptCalls.Count);
        Assert.Equal(2, interaction.DisplayedMessages.Count(
            message => message.Message == AddCommandStrings.IntegrationSourceExplanation));
    }

    [Fact]
    public async Task AddCommandPrompter_FiltersToHighestVersionPerPackageId()
    {
        // Arrange
        List<(string FriendlyName, NuGetPackage Package, PackageChannel Channel)>? displayedPackages = null;

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.InteractionServiceFactory = (sp) =>
            {
                var mockInteraction = new TestInteractionService();
                mockInteraction.PromptForSelectionCallback = (message, choices, formatter, ct) =>
                {
                    // Capture what the prompter passes to the interaction service
                    var choicesList = choices.Cast<(string FriendlyName, NuGetPackage Package, PackageChannel Channel)>().ToList();
                    displayedPackages = choicesList;
                    return choicesList.First();
                };
                return mockInteraction;
            };
        });
        using var provider = services.BuildServiceProvider();
        var interactionService = provider.GetRequiredService<IInteractionService>();

        var prompter = new AddCommandPrompter(interactionService, provider.GetRequiredService<CliExecutionContext>());

        // Create a fake channel
        var fakeCache = new FakeNuGetPackageCache();
        var channel = PackageChannel.CreateImplicitChannel(fakeCache, new TestFeatures(), NullLogger.Instance);

        // Create multiple versions of the same package
        var packages = new[]
        {
            ("redis", new NuGetPackage { Id = "Aspire.Hosting.Redis", Version = "9.0.0", Source = "nuget" }, channel),
            ("redis", new NuGetPackage { Id = "Aspire.Hosting.Redis", Version = "9.2.0", Source = "nuget" }, channel),
            ("redis", new NuGetPackage { Id = "Aspire.Hosting.Redis", Version = "9.1.0", Source = "nuget" }, channel),
        };

        // Act
        await prompter.PromptForIntegrationAsync(packages, CancellationToken.None).DefaultTimeout();

        // Assert - should only show highest version (9.2.0) for the package ID
        Assert.NotNull(displayedPackages);
        Assert.Single(displayedPackages!);
        Assert.Equal("9.2.0", displayedPackages!.First().Package.Version);
    }

    [Fact]
    public async Task AddCommandPrompter_FiltersToHighestVersionPerChannel()
    {
        // Arrange
        List<object>? displayedChoices = null;

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.InteractionServiceFactory = (sp) =>
            {
                var mockInteraction = new TestInteractionService();
                mockInteraction.PromptForSelectionCallback = (message, choices, formatter, ct) =>
                {
                    // Capture what the prompter passes to the interaction service
                    var choicesList = choices.Cast<object>().ToList();
                    displayedChoices = choicesList;
                    return choicesList.First();
                };
                return mockInteraction;
            };
        });
        using var provider = services.BuildServiceProvider();
        var interactionService = provider.GetRequiredService<IInteractionService>();

        var prompter = new AddCommandPrompter(interactionService, provider.GetRequiredService<CliExecutionContext>());

        // Create a fake channel
        var fakeCache = new FakeNuGetPackageCache();
        var channel = PackageChannel.CreateImplicitChannel(fakeCache, new TestFeatures(), NullLogger.Instance);

        // Create multiple versions of the same package from same channel
        var packages = new[]
        {
            ("redis", new NuGetPackage { Id = "Aspire.Hosting.Redis", Version = "9.0.0", Source = "nuget" }, channel),
            ("redis", new NuGetPackage { Id = "Aspire.Hosting.Redis", Version = "9.2.0", Source = "nuget" }, channel),
            ("redis", new NuGetPackage { Id = "Aspire.Hosting.Redis", Version = "9.1.0", Source = "nuget" }, channel),
            ("redis", new NuGetPackage { Id = "Aspire.Hosting.Redis", Version = "9.0.1-preview.1", Source = "nuget" }, channel),
        };

        // Act
        var result = await prompter.PromptForIntegrationVersionAsync(packages, configuredChannel: null, CancellationToken.None).DefaultTimeout();

        // Assert - For implicit channel with no explicit channels, should automatically select highest version without prompting
        Assert.Null(displayedChoices); // No prompt should be shown
        Assert.Equal("9.2.0", result.Package.Version); // Should return highest version
    }

    [Fact]
    public async Task AddCommandPrompter_ShowsHighestVersionPerChannelWhenMultipleChannels()
    {
        // Arrange
        List<object>? displayedChoices = null;

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.InteractionServiceFactory = (sp) =>
            {
                var mockInteraction = new TestInteractionService();
                mockInteraction.PromptForSelectionCallback = (message, choices, formatter, ct) =>
                {
                    // Capture what the prompter passes to the interaction service
                    var choicesList = choices.Cast<object>().ToList();
                    displayedChoices = choicesList;
                    return choicesList.First();
                };
                return mockInteraction;
            };
        });
        using var provider = services.BuildServiceProvider();
        var interactionService = provider.GetRequiredService<IInteractionService>();

        var prompter = new AddCommandPrompter(interactionService, provider.GetRequiredService<CliExecutionContext>());

        // Create two different channels
        var fakeCache = new FakeNuGetPackageCache();
        var implicitChannel = PackageChannel.CreateImplicitChannel(fakeCache, new TestFeatures(), NullLogger.Instance);

        var mappings = new[] { new PackageMapping("Aspire*", "https://preview-feed") };
        var explicitChannel = PackageChannel.CreateExplicitChannel("preview", PackageChannelQuality.Prerelease, mappings, fakeCache, new TestFeatures(), NullLogger.Instance);

        // Create packages from different channels with different versions
        var packages = new[]
        {
            ("redis", new NuGetPackage { Id = "Aspire.Hosting.Redis", Version = "9.0.0", Source = "nuget" }, implicitChannel),
            ("redis", new NuGetPackage { Id = "Aspire.Hosting.Redis", Version = "9.1.0", Source = "nuget" }, implicitChannel),
            ("redis", new NuGetPackage { Id = "Aspire.Hosting.Redis", Version = "9.2.0", Source = "nuget" }, implicitChannel),
            ("redis", new NuGetPackage { Id = "Aspire.Hosting.Redis", Version = "10.0.0-preview.1", Source = "preview-feed" }, explicitChannel),
            ("redis", new NuGetPackage { Id = "Aspire.Hosting.Redis", Version = "10.0.0-preview.2", Source = "preview-feed" }, explicitChannel),
        };

        // Act
        await prompter.PromptForIntegrationVersionAsync(packages, configuredChannel: null, CancellationToken.None).DefaultTimeout();

        // Assert - should show 2 root choices: one for implicit channel, one submenu for explicit channel
        Assert.NotNull(displayedChoices);
        Assert.Equal(2, displayedChoices!.Count);
    }

    [Fact]
    public async Task AddCommandPrompter_ShowsConfiguredChannelAsFirstChoiceWhenChannelPinned()
    {
        // Regression for https://github.com/microsoft/aspire/issues/18114.
        //
        // When the apphost pins a channel (e.g. a polyglot apphost that persists `"channel": "daily"`
        // in aspire.config.json), `aspire add` must surface that channel's package as the FIRST/default
        // menu option. Pre-fix the implicit/ambient channel was always rendered first, so the default
        // selection was the stable nuget.org version (e.g. 13.4.3) even though the project can only
        // restore from the pinned daily feed — producing a confusing default and a failed restore.
        List<string>? displayedLabels = null;

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.InteractionServiceFactory = (sp) =>
            {
                var mockInteraction = new TestInteractionService();
                mockInteraction.PromptForSelectionCallback = (message, choices, formatter, ct) =>
                {
                    var choicesList = choices.Cast<object>().ToList();
                    displayedLabels = choicesList.Select(formatter).ToList();
                    return choicesList.First();
                };
                return mockInteraction;
            };
        });
        using var provider = services.BuildServiceProvider();
        var interactionService = provider.GetRequiredService<IInteractionService>();

        var prompter = new AddCommandPrompter(interactionService, provider.GetRequiredService<CliExecutionContext>());

        var fakeCache = new FakeNuGetPackageCache();
        var implicitChannel = PackageChannel.CreateImplicitChannel(fakeCache, new TestFeatures(), NullLogger.Instance);
        var dailyChannel = PackageChannel.CreateExplicitChannel("daily", PackageChannelQuality.Both, [new PackageMapping("Aspire*", "daily")], fakeCache, new TestFeatures(), NullLogger.Instance);

        // The implicit (ambient) channel surfaces a higher-precedence STABLE version; the pinned daily
        // channel surfaces a PRERELEASE version. Pre-fix the higher stable version was always the default.
        var packages = new[]
        {
            ("storage", new NuGetPackage { Id = "Aspire.Hosting.Azure.Storage", Version = "13.4.3", Source = "nuget" }, implicitChannel),
            ("storage", new NuGetPackage { Id = "Aspire.Hosting.Azure.Storage", Version = "13.5.0-preview.1", Source = "daily" }, dailyChannel),
        };

        var result = await prompter.PromptForIntegrationVersionAsync(packages, configuredChannel: "daily", CancellationToken.None).DefaultTimeout();

        Assert.NotNull(displayedLabels);
        // The pinned (daily) channel is the first/default choice; the implicit channel follows.
        Assert.Equal("13.5.0-preview.1 (daily)", displayedLabels![0]);
        // Selecting the default (first) choice resolves to the daily channel's prerelease package.
        Assert.Equal("13.5.0-preview.1", result.Package.Version);
        Assert.Same(dailyChannel, result.Channel);
    }

    [Fact]
    public async Task AddCommandPrompter_StagingChannelPreservesAllChannelChoices()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        List<string>? displayedLabels = null;
        var interactionService = new TestInteractionService
        {
            PromptForSelectionCallback = (_, choices, formatter, _) =>
            {
                var choicesList = choices.Cast<object>().ToList();
                displayedLabels = choicesList.Select(formatter).ToList();
                return choicesList.First();
            }
        };
        var prompter = new AddCommandPrompter(interactionService, workspace.CreateExecutionContext());
        var cache = new FakeNuGetPackageCache();
        var implicitChannel = PackageChannel.CreateImplicitChannel(cache, new TestFeatures(), NullLogger.Instance);
        var stagingChannel = PackageChannel.CreateExplicitChannel(PackageChannelNames.Staging, PackageChannelQuality.Both, [new PackageMapping("Aspire*", "staging")], cache, new TestFeatures(), NullLogger.Instance);
        var dailyChannel = PackageChannel.CreateExplicitChannel(PackageChannelNames.Daily, PackageChannelQuality.Prerelease, [new PackageMapping("Aspire*", "daily")], cache, new TestFeatures(), NullLogger.Instance);
        var prChannel = PackageChannel.CreateExplicitChannel("pr-19404", PackageChannelQuality.Both, [new PackageMapping("Aspire*", "pr-19404")], cache, new TestFeatures(), NullLogger.Instance);
        var packages = new[]
        {
            ("azure-kubernetes", CreatePackage("Aspire.Hosting.Azure.Kubernetes", "13.5.0-preview.1.26415.2"), stagingChannel),
            ("azure-kubernetes", CreatePackage("Aspire.Hosting.Azure.Kubernetes", "13.4.3"), implicitChannel),
            ("azure-kubernetes", CreatePackage("Aspire.Hosting.Azure.Kubernetes", "13.6.0-preview.1.26415.1"), dailyChannel),
            ("azure-kubernetes", CreatePackage("Aspire.Hosting.Azure.Kubernetes", "13.6.0-pr.19404.gf51e8e1d"), prChannel)
        };

        var result = await prompter.PromptForIntegrationVersionAsync(packages, PackageChannelNames.Staging, CancellationToken.None).DefaultTimeout();

        Assert.Equal(
            ["13.5.0-preview.1.26415.2 (staging)", "13.4.3 (nuget)", "13.6.0-preview.1.26415.1 (daily)", "13.6.0-pr.19404.gf51e8e1d (pr-19404)"],
            Assert.IsType<List<string>>(displayedLabels));
        Assert.Equal("13.5.0-preview.1.26415.2", result.Package.Version);
        Assert.Same(stagingChannel, result.Channel);
    }

    [Theory]
    // The staging channel can see the current SHA package alongside an older NuGet.org fallback.
    // A same-line stable package outranks its preview, while a current-line preview-only integration
    // outranks a stable package from the previous release.
    [InlineData("13.5.0", "13.5.0-preview.1.26415.2", "13.5.0")]
    [InlineData("13.4.6", "13.5.0-preview.1.26415.2", "13.5.0-preview.1.26415.2")]
    public async Task AddCommandPrompter_StagingChannelSelectsHighestVersionAcrossPackageQualities(
        string stableVersion,
        string prereleaseVersion,
        string expectedVersion)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var cache = new FakeNuGetPackageCache
        {
            GetIntegrationPackagesAsyncCallback = (_, prerelease, _, _) =>
                Task.FromResult<IEnumerable<NuGetPackage>>(
                [CreatePackage("Aspire.Hosting.Redis", prerelease ? prereleaseVersion : stableVersion)])
        };
        var stagingChannel = PackageChannel.CreateExplicitChannel(
            PackageChannelNames.Staging,
            PackageChannelQuality.Both,
            [new PackageMapping("Aspire*", "staging")],
            cache,
            new TestFeatures(),
            NullLogger.Instance);
        var packages = (await stagingChannel.GetIntegrationPackagesAsync(workspace.WorkspaceRoot, CancellationToken.None).DefaultTimeout())
            .Packages.Select(package => ("redis", package, stagingChannel))
            .ToArray();
        var interactionService = new TestInteractionService
        {
            PromptForSelectionCallback = (_, choices, _, _) => choices.Cast<object>().First()
        };
        var prompter = new AddCommandPrompter(interactionService, workspace.CreateExecutionContext());

        var result = await prompter.PromptForIntegrationVersionAsync(packages, PackageChannelNames.Staging, CancellationToken.None).DefaultTimeout();

        Assert.Equal(expectedVersion, result.Package.Version);
        Assert.Same(stagingChannel, result.Channel);
    }

    [Theory]
    [InlineData(KnownLanguageId.CSharp, PackageChannelNames.Staging, "13.5.0", "13.5.0-preview.1.26415.2")]
    [InlineData(KnownLanguageId.TypeScript, PackageChannelNames.Staging, "13.5.0", "13.5.0-preview.1.26415.2")]
    [InlineData(KnownLanguageId.CSharp, PackageChannelNames.Daily, "13.6.0-preview.1.26415.1", "13.6.0-preview.1.26415.1")]
    [InlineData(KnownLanguageId.TypeScript, PackageChannelNames.Daily, "13.6.0-preview.1.26415.1", "13.6.0-preview.1.26415.1")]
    [InlineData(KnownLanguageId.CSharp, "pr-19404", "13.6.0-pr.19404.gf51e8e1d", "13.6.0-pr.19404.gf51e8e1d")]
    [InlineData(KnownLanguageId.TypeScript, "pr-19404", "13.6.0-pr.19404.gf51e8e1d", "13.6.0-pr.19404.gf51e8e1d")]
    public async Task AddCommandNonInteractiveSelectsExpectedVersionAcrossLanguageAndChannelMatrix(
        string languageId,
        string targetChannel,
        string cliVersion,
        string expectedPackageVersion)
    {
        const string packageId = "Aspire.Hosting.Azure.Kubernetes";
        const string stagingVersion = "13.5.0-preview.1.26415.2";
        const string dailyVersion = "13.6.0-preview.1.26415.1";
        const string prVersion = "13.6.0-pr.19404.gf51e8e1d";

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var isTypeScript = string.Equals(languageId, KnownLanguageId.TypeScript, StringComparison.Ordinal);
        var appHostFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, isTypeScript ? "apphost.ts" : "AppHost.csproj"));
        File.WriteAllText(appHostFile.FullName, isTypeScript ? string.Empty : "<Project />");

        if (isTypeScript)
        {
            File.WriteAllText(Path.Combine(workspace.WorkspaceRoot.FullName, AspireConfigFile.FileName), $$"""
                {
                  "channel": "{{targetChannel}}"
                }
                """);
        }

        // Force every channel into discovery so each matrix cell proves precedence against
        // competing implicit, staging, daily, and PR candidates.
        var hivesDirectory = new DirectoryInfo(Path.Combine(workspace.WorkspaceRoot.FullName, ".aspire", "hives"));
        hivesDirectory.Create();
        hivesDirectory.CreateSubdirectory("pr-19404");

        var addedPackageId = string.Empty;
        var addedPackageVersion = string.Empty;
        var promptedForVersion = false;
        var projectFactory = new TestAppHostProjectFactory
        {
            LanguageId = languageId,
            DisplayName = isTypeScript ? "TypeScript (Node.js)" : "C# (.NET)",
            CanHandleCallback = file => string.Equals(file.FullName, appHostFile.FullName, StringComparison.Ordinal),
            AddPackageAsyncCallback = (context, _) =>
            {
                addedPackageId = context.PackageId;
                addedPackageVersion = context.PackageVersion;
                return Task.FromResult(true);
            }
        };

        // C# resolves its configured feed through the implicit NuGet.config channel. TypeScript
        // keeps nuget.org implicit and persists the selected explicit channel in aspire.config.json.
        var implicitVersion = !isTypeScript && !string.Equals(targetChannel, "pr-19404", StringComparison.Ordinal)
            ? expectedPackageVersion
            : "13.4.3";
        var implicitCache = CreateIntegrationPackageCache(packageId, implicitVersion);
        var stagingCache = CreateIntegrationPackageCache(packageId, stagingVersion);
        var dailyCache = CreateIntegrationPackageCache(packageId, dailyVersion);
        var prCache = CreateIntegrationPackageCache(packageId, prVersion);

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.CliExecutionContextFactory = _ => TestExecutionContextHelper.CreateExecutionContext(
                workspace.WorkspaceRoot,
                identityChannel: targetChannel,
                identityVersion: cliVersion);
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateNonInteractiveHostEnvironment();
            options.ProjectLocatorFactory = _ => new TestProjectLocator();
            options.AppHostProjectFactory = _ => projectFactory;
            options.AddCommandPrompterFactory = sp =>
            {
                var prompter = new TestAddCommandPrompter(sp.GetRequiredService<IInteractionService>(), sp.GetRequiredService<CliExecutionContext>());
                prompter.PromptForIntegrationVersionCallback = _ =>
                {
                    promptedForVersion = true;
                    throw new InvalidOperationException("The channel matrix must resolve deterministically without prompting.");
                };
                return prompter;
            };
            options.PackagingServiceFactory = _ => new TestPackagingService
            {
                GetChannelsAsyncCallback = _ => Task.FromResult<IEnumerable<PackageChannel>>(
                [
                    PackageChannel.CreateImplicitChannel(implicitCache, new TestFeatures(), NullLogger.Instance, currentCliVersion: cliVersion),
                    // Official staging feeds contain stable packages alongside integrations that
                    // deliberately remain prerelease, so staging discovery always uses Both.
                    PackageChannel.CreateExplicitChannel(PackageChannelNames.Staging, PackageChannelQuality.Both, [new PackageMapping("Aspire*", "staging")], stagingCache, new TestFeatures(), NullLogger.Instance, currentCliVersion: cliVersion),
                    PackageChannel.CreateExplicitChannel(PackageChannelNames.Daily, PackageChannelQuality.Prerelease, [new PackageMapping("Aspire*", "daily")], dailyCache, new TestFeatures(), NullLogger.Instance, currentCliVersion: cliVersion),
                    PackageChannel.CreateExplicitChannel("pr-19404", PackageChannelQuality.Both, [new PackageMapping("Aspire*", "pr-19404")], prCache, new TestFeatures(), NullLogger.Instance, currentCliVersion: cliVersion)
                ])
            };
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<AddCommand>();
        var result = command.Parse($"add {packageId} --apphost \"{appHostFile.FullName}\"");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.False(promptedForVersion);
        Assert.Equal(packageId, addedPackageId);
        Assert.Equal(expectedPackageVersion, addedPackageVersion);
    }

    [Theory]
    [InlineData("add")]
    [InlineData("add valkey")]
    [InlineData("add Aspire.Hosting.Valkey")]
    public async Task AddCommand_InteractiveTypeScriptAppHostPrefersPinnedSourceBeforePackageSelection(string commandLine)
    {
        const string stagingSource = "https://example.test/staging";
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var appHostFile = new FileInfo(Path.Combine(workspace.Path, "apphost.ts"));
        File.WriteAllText(appHostFile.FullName, string.Empty);
        File.WriteAllText(Path.Combine(workspace.Path, AspireConfigFile.FileName), """{"channel":"staging"}""");
        var implicitCache = new FakeNuGetPackageCache
        {
            GetIntegrationPackagesAsyncCallback = (_, _, _, _) => Task.FromResult<IEnumerable<NuGetPackage>>(
            [
                new() { Id = "Aspire.Hosting.Redis", Version = "13.6.4", Source = PackageSources.NuGetOrg },
                new() { Id = "Aspire.Hosting.Valkey", Version = "13.6.4", Source = PackageSources.NuGetOrg }
            ])
        };
        var stagingCache = new FakeNuGetPackageCache
        {
            GetIntegrationPackagesAsyncCallback = (_, _, _, _) => Task.FromResult<IEnumerable<NuGetPackage>>(
            [
                new() { Id = "Aspire.Hosting.Redis", Version = "13.6.5", Source = stagingSource },
                new() { Id = "Aspire.Hosting.Valkey", Version = "13.6.5", Source = stagingSource }
            ])
        };
        var interaction = new TestInteractionService
        {
            PromptForSelectionCallback = (_, choices, _, _) =>
                choices.Cast<(string FriendlyName, NuGetPackage Package, PackageChannel Channel)>()
                    .First(package => package.Package.Id == "Aspire.Hosting.Valkey")
        };
        AddPackageContext? added = null;
        var factory = new TestTypeScriptStarterProjectFactory((_, _, _) => Task.FromResult(true));
        factory.Project.AddPackageAsyncCallback = (context, _) =>
        {
            added = context;
            return Task.FromResult(true);
        };
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateInteractiveHostEnvironment();
            options.InteractionServiceFactory = _ => interaction;
            options.AddCommandPrompterFactory = provider => new AddCommandPrompter(provider.GetRequiredService<IInteractionService>(), provider.GetRequiredService<CliExecutionContext>());
            options.PackagingServiceFactory = _ => new TestPackagingService
            {
                GetChannelsAsyncCallback = _ => Task.FromResult<IEnumerable<PackageChannel>>(
                [
                    PackageChannel.CreateImplicitChannel(implicitCache, new TestFeatures(), NullLogger.Instance),
                    PackageChannel.CreateExplicitChannel(PackageChannelNames.Staging, PackageChannelQuality.Both,
                        [new PackageMapping("Aspire*", stagingSource)], stagingCache, new TestFeatures(), NullLogger.Instance)
                ])
            };
        });
        services.AddSingleton<IAppHostProjectFactory>(factory);
        using var provider = services.BuildServiceProvider();

        var exitCode = await provider.GetRequiredService<RootCommand>()
            .Parse($"{commandLine} --apphost \"{appHostFile.FullName}\"")
            .InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.NotNull(added);
        Assert.Equal("Aspire.Hosting.Valkey", added.PackageId);
        Assert.Equal("13.6.5", added.PackageVersion);
        Assert.Equal(stagingSource, added.Source);
    }

    [Fact]
    public async Task AddCommandNonInteractiveTypeScriptAppHostPinnedToDailyPrefersDailyChannelOverImplicitStable()
    {
        // Regression for https://github.com/microsoft/aspire/issues/18114.
        //
        // Repro: a polyglot (TypeScript) apphost created by a daily CLI persists `"channel": "daily"`
        // in aspire.config.json, and its NuGet.config maps Aspire* to the daily (dotnet9) feed only.
        // `aspire add azure-storage --non-interactive` discovers BOTH the implicit channel (ambient
        // nuget.org -> stable 13.4.3) and the pinned daily channel (dotnet9 -> 13.5.0-preview.1).
        //
        // Pre-fix: GetPackageByInteractiveFlow ranked the implicit channel first, so the non-interactive
        // path auto-selected the stable 13.4.3 — which the project then could NOT restore from the daily
        // feed (the dotnet9 feed has no stable 13.4.3), surfacing as a hard restore failure.
        //
        // Post-fix: a pinned channel outranks the implicit channel, so the daily 13.5.0-preview.1 package
        // is selected and restore from the pinned feed succeeds.
        var addedPackageId = string.Empty;
        var addedPackageVersion = string.Empty;

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var appHostFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "apphost.ts"));
        File.WriteAllText(appHostFile.FullName, string.Empty);
        File.WriteAllText(Path.Combine(workspace.WorkspaceRoot.FullName, AspireConfigFile.FileName), """
            {
              "channel": "daily"
            }
            """);

        var implicitCache = new FakeNuGetPackageCache
        {
            GetIntegrationPackagesAsyncCallback = (_, _, _, _) => Task.FromResult<IEnumerable<NuGetPackage>>([CreatePackage("Aspire.Hosting.Azure.Storage", "13.4.3")])
        };
        var dailyCache = new FakeNuGetPackageCache
        {
            GetIntegrationPackagesAsyncCallback = (_, _, _, _) => Task.FromResult<IEnumerable<NuGetPackage>>([CreatePackage("Aspire.Hosting.Azure.Storage", "13.5.0-preview.1")])
        };

        var tsFactory = new TestTypeScriptStarterProjectFactory((_, _, _) => Task.FromResult(true));
        tsFactory.Project.AddPackageAsyncCallback = (context, _) =>
        {
            addedPackageId = context.PackageId;
            addedPackageVersion = context.PackageVersion;
            return Task.FromResult(true);
        };

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateNonInteractiveHostEnvironment();
            options.InteractionServiceFactory = _ => new TestInteractionService();
            options.PackagingServiceFactory = _ => new TestPackagingService
            {
                GetChannelsAsyncCallback = _ => Task.FromResult<IEnumerable<PackageChannel>>([
                    PackageChannel.CreateImplicitChannel(implicitCache, new TestFeatures(), NullLogger.Instance),
                    PackageChannel.CreateExplicitChannel("daily", PackageChannelQuality.Both, [new PackageMapping("Aspire*", "daily")], dailyCache, new TestFeatures(), NullLogger.Instance)
                ])
            };
        });
        services.AddSingleton<IAppHostProjectFactory>(tsFactory);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<AddCommand>();
        // Use the fully-qualified package id so it is an exact match (no fuzzy fallback) in non-interactive mode.
        var result = command.Parse($"add Aspire.Hosting.Azure.Storage --apphost \"{appHostFile.FullName}\"");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(0, exitCode);
        Assert.Equal("Aspire.Hosting.Azure.Storage", addedPackageId);
        Assert.Equal("13.5.0-preview.1", addedPackageVersion);
    }

    [Fact]
    public async Task AddCommand_WithoutHives_UsesImplicitChannelWithoutPrompting()
    {
        // Arrange
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        var selectedPackageId = string.Empty;

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.ProjectLocatorFactory = _ => new TestProjectLocator();

            options.InteractionServiceFactory = _ => new TestInteractionService()
            {
                PromptForSelectionCallback = (message, choices, formatter, ct) =>
                {
                    return choices.Cast<object>().First();
                }
            };

            options.DotNetCliRunnerFactory = (sp) =>
            {
                var runner = new TestDotNetCliRunner();
                runner.SearchPackagesAsyncCallback = (dir, query, exactMatch, prerelease, take, skip, nugetSource, useCache, options, cancellationToken) =>
                {
                    var redisPackage = new NuGetPackage()
                    {
                        Id = "Aspire.Hosting.Redis",
                        Source = "nuget",
                        Version = "9.2.0"
                    };

                    return (0, new NuGetPackage[] { redisPackage });
                };

                runner.AddPackageAsyncCallback = (projectFilePath, packageName, packageVersion, nugetSource, noRestore, options, cancellationToken) =>
                {
                    selectedPackageId = packageName;
                    return 0;
                };

                return runner;
            };
        });

        using var provider = services.BuildServiceProvider();

        // Act - without hives, should automatically select from implicit channel without prompting
        var command = provider.GetRequiredService<AddCommand>();
        var result = command.Parse("add redis");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        // Assert
        Assert.Equal(0, exitCode);
        Assert.Equal("Aspire.Hosting.Redis", selectedPackageId);
    }

    [Fact]
    public async Task AddCommand_WithHives_PrefersImplicitChannelVersionInNonInteractiveMode()
    {
        // Arrange
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        var hivesDir = new DirectoryInfo(Path.Combine(workspace.WorkspaceRoot.FullName, ".aspire", "hives"));
        hivesDir.Create();
        hivesDir.CreateSubdirectory("pr-12345");

        var selectedPackageVersion = string.Empty;

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.ProjectLocatorFactory = _ => new TestProjectLocator();

            options.InteractionServiceFactory = _ => new TestInteractionService()
            {
                PromptForSelectionCallback = (message, choices, formatter, ct) => choices.Cast<object>().First()
            };

            options.DotNetCliRunnerFactory = (sp) =>
            {
                var runner = new TestDotNetCliRunner();
                runner.SearchPackagesAsyncCallback = (dir, query, exactMatch, prerelease, take, skip, nugetSource, useCache, invocationOptions, cancellationToken) =>
                {
                    var implicitPackage = new NuGetPackage
                    {
                        Id = "Aspire.Hosting.Redis",
                        Source = "implicit",
                        Version = "13.2.0-pr.12345.gabc"
                    };

                    var explicitPackage = new NuGetPackage
                    {
                        Id = "Aspire.Hosting.Redis",
                        Source = "explicit",
                        Version = "13.3.0-preview.1.1"
                    };

                    return nugetSource is null
                        ? (0, new[] { implicitPackage })
                        : (0, new[] { explicitPackage });
                };

                runner.AddPackageAsyncCallback = (projectFilePath, packageName, packageVersion, nugetSource, noRestore, invocationOptions, cancellationToken) =>
                {
                    selectedPackageVersion = packageVersion;
                    return 0;
                };

                return runner;
            };
        });

        using var provider = services.BuildServiceProvider();

        // Act
        var command = provider.GetRequiredService<AddCommand>();
        var result = command.Parse("add redis");
        var exitCode = await result.InvokeAsync().DefaultTimeout();

        // Assert
        Assert.Equal(0, exitCode);
        Assert.Equal("13.2.0-pr.12345.gabc", selectedPackageVersion);
    }

    [Fact]
    public async Task AddCommand_WithPrHive_PrefersCurrentCliVersion()
    {
        // PR hive discovery enumerates on-disk packages; feed search only offers a stale version.
        var cliVersion = VersionHelper.GetDefaultSdkVersion();

        var (exitCode, selectedVersion, prompted) = await RunAddRedisWithHiveScenarioAsync(
            configureHives: workspace =>
            {
                var packagesDir = workspace.CreateDirectory(Path.Combine(".aspire", "hives", "pr-12345", "packages"));
                File.WriteAllText(Path.Combine(packagesDir.FullName, $"Aspire.Hosting.{cliVersion}.nupkg"), string.Empty);
                File.WriteAllText(Path.Combine(packagesDir.FullName, $"Aspire.Hosting.Redis.{cliVersion}.nupkg"), string.Empty);
            },
            searchCallback: (_, _) => [new NuGetPackage { Id = "Aspire.Hosting.Redis", Source = "implicit", Version = "13.2.2" }],
            promptFailureMessage: "Should not prompt when the current CLI version is available in a PR hive.");

        Assert.Equal(0, exitCode);
        Assert.False(prompted);
        Assert.Equal(cliVersion, selectedVersion);
    }

    [Fact]
    public void AddCommand_WithInheritedPrHiveSource_WritesMatchingLocalSourceMapping()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var projectDirectory = workspace.CreateDirectory("AppHost");
        var localSource = workspace.CreateDirectory(Path.Combine(".aspire", "hives", "pr-12345", "packages")).FullName;
        var parentConfigPath = Path.Combine(workspace.WorkspaceRoot.FullName, "NuGet.Config");
        File.WriteAllText(
            parentConfigPath,
            $"""
            <configuration>
              <packageSources>
                <clear />
                <add key="aspire-0" value="{localSource}" />
                <add key="aspire-1" value="https://api.nuget.org/v3/index.json" />
              </packageSources>
              <packageSourceMapping>
                <packageSource key="aspire-0">
                  <package pattern="Aspire*" />
                </packageSource>
                <packageSource key="aspire-1">
                  <package pattern="*" />
                </packageSource>
              </packageSourceMapping>
            </configuration>
            """);
        var nuGetService = NuGetTestHelper.CreateService();

        Assert.True(nuGetService.IsPackageSourceMappingEnabled(
            projectDirectory,
            CancellationToken.None));

        AddCommand.CreateAdditiveLocalSourceNuGetConfig(
            projectDirectory,
            [
                new PackageMapping("Aspire*", localSource),
                new PackageMapping(PackageMapping.AllPackages, "https://api.nuget.org/v3/index.json")
            ],
            packageSourceMappingEnabled: true);

        var config = XDocument.Load(Path.Combine(projectDirectory.FullName, "nuget.config"));
        var localSourceElement = Assert.Single(config
            .Descendants("packageSources")
            .Elements("add"));
        Assert.Equal(localSource, localSourceElement.Attribute("key")?.Value);
        Assert.Equal(localSource, localSourceElement.Attribute("value")?.Value);

        var localSourceMapping = Assert.Single(
            config.Descendants("packageSourceMapping").Elements("packageSource"));
        Assert.Equal(localSource, localSourceMapping.Attribute("key")?.Value);
        var packagePattern = Assert.Single(localSourceMapping.Elements("package"));
        Assert.Equal("Aspire*", packagePattern.Attribute("pattern")?.Value);

        var projectWithMappingDisabled = projectDirectory.CreateSubdirectory("MappingDisabled");
        var higherPrecedenceConfigPath = Path.Combine(projectWithMappingDisabled.FullName, "nuget.config");
        File.WriteAllText(
            higherPrecedenceConfigPath,
            """
            <configuration>
              <packageSourceMapping>
                <clear />
              </packageSourceMapping>
            </configuration>
            """);

        Assert.False(nuGetService.IsPackageSourceMappingEnabled(
            projectWithMappingDisabled,
            CancellationToken.None));

        var projectWithoutInheritedMapping = workspace.CreateDirectory("AppHostWithoutInheritedMapping");
        AddCommand.CreateAdditiveLocalSourceNuGetConfig(
            projectWithoutInheritedMapping,
            [new PackageMapping("Aspire*", localSource)],
            packageSourceMappingEnabled: false);

        var configWithoutInheritedMapping = XDocument.Load(
            Path.Combine(projectWithoutInheritedMapping.FullName, "nuget.config"));
        Assert.Empty(configWithoutInheritedMapping.Descendants("packageSourceMapping"));
    }

    [Fact]
    public async Task AddCommand_WithLocalHive_PrefersCurrentCliVersion()
    {
        // The local channel enumerates .nupkg files directly from disk and does not call
        // package search — only the implicit channel goes through SearchPackagesAsync,
        // which here returns a stale version that must lose to the on-disk CLI-version match.
        var cliVersion = VersionHelper.GetDefaultSdkVersion();

        var (exitCode, selectedVersion, prompted) = await RunAddRedisWithHiveScenarioAsync(
            configureHives: workspace =>
            {
                var localPackagesDir = new DirectoryInfo(Path.Combine(workspace.WorkspaceRoot.FullName, ".aspire", "hives", PackageChannelNames.Local, "packages"));
                localPackagesDir.Create();
                // Aspire.Hosting drives GetLocalHivePinnedVersion; Aspire.Hosting.Redis is the integration we add.
                File.WriteAllText(Path.Combine(localPackagesDir.FullName, $"Aspire.Hosting.{cliVersion}.nupkg"), string.Empty);
                File.WriteAllText(Path.Combine(localPackagesDir.FullName, $"Aspire.Hosting.Redis.{cliVersion}.nupkg"), string.Empty);
            },
            searchCallback: (_, _) => [new NuGetPackage { Id = "Aspire.Hosting.Redis", Source = "implicit", Version = "13.2.2" }],
            promptFailureMessage: "Should not prompt when the current CLI version is available in the local hive.");

        Assert.Equal(0, exitCode);
        Assert.False(prompted);
        Assert.Equal(cliVersion, selectedVersion);
    }

    [Fact]
    public async Task AddCommand_WithLocalAndPrHives_PrefersHiveMatchingCurrentCliVersion()
    {
        // F (cross-channel mixing precedence): both `local` and `pr-12345` hives are populated.
        // The local hive is pinned to the current CLI version; pr-12345 is pinned to a stale version.
        // AddCommand routes through VersionHelper.TryGetCurrentCliVersionMatch, which iterates
        // candidates from local-build channels (`IsLocalBuildChannel` = local | pr-* | run-*) and
        // returns the first version that exactly matches GetDefaultSdkVersion(). Only the local
        // hive's package matches, so it wins regardless of which channel ran first.
        //
        // NOTE on undocumented contract: when BOTH hives contain a CLI-version-exact match,
        // selection falls through to enumeration order of GetChannelsAsync's
        // HivesDirectory.GetDirectories() (filesystem-dependent, typically alphabetical),
        // combined with Parallel.ForEachAsync ordering in IntegrationPackageSearchService.
        // No deterministic precedence is currently defined for that case. Flagged for policy.
        var cliVersion = VersionHelper.GetDefaultSdkVersion();
        const string staleVersion = "13.0.0-pr.99999.gstale01";

        var (exitCode, selectedVersion, prompted) = await RunAddRedisWithHiveScenarioAsync(
            configureHives: workspace =>
            {
                var hivesRoot = new DirectoryInfo(Path.Combine(workspace.WorkspaceRoot.FullName, ".aspire", "hives"));
                var localPackagesDir = new DirectoryInfo(Path.Combine(hivesRoot.FullName, PackageChannelNames.Local, "packages"));
                var prPackagesDir = new DirectoryInfo(Path.Combine(hivesRoot.FullName, "pr-12345", "packages"));
                localPackagesDir.Create();
                prPackagesDir.Create();

                File.WriteAllText(Path.Combine(localPackagesDir.FullName, $"Aspire.Hosting.{cliVersion}.nupkg"), string.Empty);
                File.WriteAllText(Path.Combine(localPackagesDir.FullName, $"Aspire.Hosting.Redis.{cliVersion}.nupkg"), string.Empty);

                File.WriteAllText(Path.Combine(prPackagesDir.FullName, $"Aspire.Hosting.{staleVersion}.nupkg"), string.Empty);
                File.WriteAllText(Path.Combine(prPackagesDir.FullName, $"Aspire.Hosting.Redis.{staleVersion}.nupkg"), string.Empty);
            },
            searchCallback: (_, _) => [new NuGetPackage { Id = "Aspire.Hosting.Redis", Source = "implicit", Version = "13.2.2" }],
            promptFailureMessage: "Should not prompt; CLI-version match in local hive should win.");

        Assert.Equal(0, exitCode);
        Assert.False(prompted);
        Assert.Equal(cliVersion, selectedVersion);
        Assert.NotEqual(staleVersion, selectedVersion);
    }

    [Fact]
    public async Task AddCommand_WithIdentityPackagesOverrideEmulatingStable_PrefersCurrentCliVersion()
    {
        // Emulating a released build via ASPIRE_CLI_PACKAGES / the sidecar `packages` field: the
        // synthesized channel is NAMED after the emulated identity ("stable", a non-local-build
        // name) yet resolves Aspire.* from a local directory. `aspire add` must still treat it as a
        // CLI-version-pinned local source so the exact-CLI-version package wins over the implicit
        // channel's stale version — i.e. the IsBackedByLocalPackageDirectory recognition, not the
        // channel name, drives selection. Regression guard for the identity-sidecar emulation bug
        // where a stable/daily/staging emulated name excluded the local channel from add resolution.
        var cliVersion = VersionHelper.GetDefaultSdkVersion();

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var appHostDirectory = workspace.CreateDirectory("AppHost");
        var appHostFile = new FileInfo(Path.Combine(appHostDirectory.FullName, "AppHost.csproj"));
        File.WriteAllText(appHostFile.FullName, "<Project />");
        var identityPackagesDir = workspace.CreateDirectory("identity-packages");
        // Aspire.Hosting drives GetLocalHivePinnedVersion; Aspire.Hosting.Redis is the integration we add.
        File.WriteAllText(Path.Combine(identityPackagesDir.FullName, $"Aspire.Hosting.{cliVersion}.nupkg"), string.Empty);
        File.WriteAllText(Path.Combine(identityPackagesDir.FullName, $"Aspire.Hosting.Redis.{cliVersion}.nupkg"), string.Empty);

        var selectedPackageVersion = string.Empty;
        var promptedForVersion = false;

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.CliExecutionContextFactory = _ => TestExecutionContextHelper.CreateExecutionContext(
                workspace.WorkspaceRoot,
                identityChannel: PackageChannelNames.Stable,
                identityVersion: cliVersion,
                identityOverridden: true,
                identityPackagesDirectory: identityPackagesDir);

            options.AddCommandPrompterFactory = (sp) =>
            {
                var interactionService = sp.GetRequiredService<IInteractionService>();
                var prompter = new TestAddCommandPrompter(interactionService, sp.GetRequiredService<CliExecutionContext>());
                prompter.PromptForIntegrationVersionCallback = (packages) =>
                {
                    promptedForVersion = true;
                    throw new InvalidOperationException("Should not prompt when the current CLI version is available in the local package override.");
                };
                return prompter;
            };

            options.ProjectLocatorFactory = _ => new TestProjectLocator
            {
                UseOrFindAppHostProjectFileAsyncCallback = (_, _, _) => Task.FromResult<FileInfo?>(appHostFile)
            };

            options.DotNetCliRunnerFactory = (sp) =>
            {
                var runner = new TestDotNetCliRunner();
                // Only the implicit channel goes through package search; it returns a stale version
                // that must lose to the on-disk CLI-version match from the emulated-stable local source.
                runner.SearchPackagesAsyncCallback = (dir, query, exactMatch, prerelease, take, skip, nugetSource, useCache, invocationOptions, cancellationToken) =>
                    (0, new[] { new NuGetPackage { Id = "Aspire.Hosting.Redis", Source = "implicit", Version = "13.2.2" } });

                runner.AddPackageAsyncCallback = (projectFilePath, packageName, packageVersion, nugetSource, noRestore, invocationOptions, cancellationToken) =>
                {
                    selectedPackageVersion = packageVersion;
                    return 0;
                };

                return runner;
            };
        });

        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<AddCommand>();
        var result = command.Parse("add redis");
        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(0, exitCode);
        Assert.False(promptedForVersion);
        Assert.Equal(cliVersion, selectedPackageVersion);
    }

    /// <summary>
    /// Shared scaffolding for "aspire add redis" + hive precedence tests. The three tests
    /// (PR-hive / local-hive / both-hives) differ only in (a) how the hive directory is
    /// laid out on disk and (b) what the package-search mock returns. Everything else
    /// — workspace, prompter that fails on prompt, project locator, AddPackage capture —
    /// is identical.
    /// </summary>
    private async Task<(int ExitCode, string SelectedVersion, bool PromptInvoked)> RunAddRedisWithHiveScenarioAsync(
        Action<TemporaryWorkspace> configureHives,
        Func<DirectoryInfo, FileInfo?, NuGetPackage[]> searchCallback,
        string promptFailureMessage)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        configureHives(workspace);
        var appHostDirectory = workspace.CreateDirectory("AppHost");
        var appHostFile = new FileInfo(Path.Combine(appHostDirectory.FullName, "AppHost.csproj"));
        File.WriteAllText(appHostFile.FullName, "<Project />");

        var selectedPackageVersion = string.Empty;
        var promptedForVersion = false;

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.AddCommandPrompterFactory = (sp) =>
            {
                var interactionService = sp.GetRequiredService<IInteractionService>();
                var prompter = new TestAddCommandPrompter(interactionService, sp.GetRequiredService<CliExecutionContext>());
                prompter.PromptForIntegrationVersionCallback = (packages) =>
                {
                    promptedForVersion = true;
                    throw new InvalidOperationException(promptFailureMessage);
                };
                return prompter;
            };

            options.ProjectLocatorFactory = _ => new TestProjectLocator
            {
                UseOrFindAppHostProjectFileAsyncCallback = (_, _, _) => Task.FromResult<FileInfo?>(appHostFile)
            };

            options.DotNetCliRunnerFactory = (sp) =>
            {
                var runner = new TestDotNetCliRunner();
                runner.SearchPackagesAsyncCallback = (dir, query, exactMatch, prerelease, take, skip, nugetSource, useCache, invocationOptions, cancellationToken) =>
                {
                    return (0, searchCallback(dir, nugetSource));
                };

                runner.AddPackageAsyncCallback = (projectFilePath, packageName, packageVersion, nugetSource, noRestore, invocationOptions, cancellationToken) =>
                {
                    selectedPackageVersion = packageVersion;
                    return 0;
                };

                return runner;
            };
        });

        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<AddCommand>();
        var result = command.Parse("add redis");
        var exitCode = await result.InvokeAsync().DefaultTimeout();

        return (exitCode, selectedPackageVersion, promptedForVersion);
    }

    [Fact]
    public async Task AddCommandPolyglotAppHostRejectsNamedNonPolyglotIntegration()
    {
        // A non-C# AppHost can only consume integrations with ATS export coverage (the `polyglot` tag).
        // Naming a discoverable-but-incompatible integration must fail with a precise error rather than
        // installing a package that produces nothing in the target language.
        var addedPackageId = string.Empty;

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var appHostFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "apphost.ts"));
        File.WriteAllText(appHostFile.FullName, string.Empty);

        var implicitCache = new FakeNuGetPackageCache
        {
            GetIntegrationPackagesAsyncCallback = (_, _, _, _) => Task.FromResult<IEnumerable<NuGetPackage>>(
                [CreatePackage("Aspire.Hosting.Redis", "1.0.0"), CreatePackage("Aspire.Hosting.Foo", "1.0.0")]),
            GetPackagesAsyncCallback = (_, query, _, _, _, _, _) => Task.FromResult<IEnumerable<NuGetPackage>>(
                query == "tags:polyglot" ? [CreatePackage("Aspire.Hosting.Redis", "1.0.0")] : [])
        };

        var tsFactory = new TestTypeScriptStarterProjectFactory((_, _, _) => Task.FromResult(true));
        tsFactory.Project.AddPackageAsyncCallback = (context, _) =>
        {
            addedPackageId = context.PackageId;
            return Task.FromResult(true);
        };

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            // The polyglot filter is opt-in (off by default); enable it so this test exercises the filtering path.
            options.EnabledFeatures = [KnownFeatures.PolyglotIntegrationFilterEnabled];
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateNonInteractiveHostEnvironment();
            options.InteractionServiceFactory = _ => new TestInteractionService();
            options.PackagingServiceFactory = _ => new TestPackagingService
            {
                GetChannelsAsyncCallback = _ => Task.FromResult<IEnumerable<PackageChannel>>([
                    PackageChannel.CreateImplicitChannel(implicitCache, new TestFeatures(), NullLogger.Instance)
                ])
            };
        });
        services.AddSingleton<IAppHostProjectFactory>(tsFactory);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<AddCommand>();
        var result = command.Parse($"add Aspire.Hosting.Foo --apphost \"{appHostFile.FullName}\"");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.FailedToAddPackage, exitCode);
        Assert.Equal(string.Empty, addedPackageId);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task AddCommand_PackageIdMatchTakesPrecedenceOverFriendlyNameMatch(bool filterPolyglot, bool packageIdMatchIsPolyglotCompatible)
    {
        // 'Redis' is the full ID of one package and, case-insensitively, the friendly name of
        // Aspire.Hosting.Redis. The package ID match must win, even though official packages sort first.
        string? addedPackageId = null;
        var testInteractionService = new TestInteractionService();

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var appHostFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "apphost.ts"));
        File.WriteAllText(appHostFile.FullName, string.Empty);

        var implicitCache = new FakeNuGetPackageCache
        {
            GetIntegrationPackagesAsyncCallback = (_, _, _, _) => Task.FromResult<IEnumerable<NuGetPackage>>(
                [CreatePackage("Aspire.Hosting.Redis", "1.0.0"), CreatePackage("Redis", "1.0.0")]),
            GetPackagesAsyncCallback = (_, query, _, _, _, _, _) => Task.FromResult<IEnumerable<NuGetPackage>>(
                query == "tags:polyglot"
                    ? [CreatePackage("Aspire.Hosting.Redis", "1.0.0"), .. packageIdMatchIsPolyglotCompatible ? [CreatePackage("Redis", "1.0.0")] : Array.Empty<NuGetPackage>()]
                    : [])
        };

        var tsFactory = new TestTypeScriptStarterProjectFactory((_, _, _) => Task.FromResult(true));
        tsFactory.Project.AddPackageAsyncCallback = (context, _) =>
        {
            addedPackageId = context.PackageId;
            return Task.FromResult(true);
        };

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.EnabledFeatures = filterPolyglot ? [KnownFeatures.PolyglotIntegrationFilterEnabled] : [];
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateNonInteractiveHostEnvironment();
            options.InteractionServiceFactory = _ => testInteractionService;
            options.PackagingServiceFactory = _ => new TestPackagingService
            {
                GetChannelsAsyncCallback = _ => Task.FromResult<IEnumerable<PackageChannel>>([
                    PackageChannel.CreateImplicitChannel(implicitCache, new TestFeatures(), NullLogger.Instance)
                ])
            };
        });
        services.AddSingleton<IAppHostProjectFactory>(tsFactory);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<AddCommand>();
        var result = command.Parse($"add Redis --apphost \"{appHostFile.FullName}\"");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        if (packageIdMatchIsPolyglotCompatible)
        {
            Assert.Equal(0, exitCode);
            Assert.Equal("Redis", addedPackageId);
        }
        else
        {
            Assert.Equal(CliExitCodes.FailedToAddPackage, exitCode);
            Assert.Null(addedPackageId);
            Assert.Equal(
                [string.Format(CultureInfo.CurrentCulture, AddCommandStrings.IntegrationNotPolyglotCompatible, "Redis", KnownLanguageId.TypeScript)],
                testInteractionService.DisplayedErrors);
        }
    }

    [Theory]
    [InlineData("redis", "Aspire.Hosting.Redis", "Aspire.Hosting.Redis", null, true)]
    [InlineData("Aspire.Hosting.Redis", "Aspire.Hosting.Redis", "Aspire.Hosting.Redis", null, true)]
    [InlineData("CommunityToolkit.Aspire.Hosting.Redis", "CommunityToolkit.Aspire.Hosting.Redis", "CommunityToolkit.Aspire.Hosting.Redis", null, true)]
    [InlineData("CommunityToolkit.Aspire.Hosting.Redis", "CommunityToolkit.Aspire.Hosting.Redis", null, null, false)]
    public async Task AddCommandPolyglotAppHostPassesSelectedRestorePolicy(
        string integrationName,
        string packageId,
        string? expectedSourcePackagePattern,
        string? expectedRequestedChannel,
        bool includeSource = true)
    {
        AddPackageContext? addPackageContext = null;
        const string sourceOverride = "https://example.invalid/aspire";

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var appHostFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "apphost.ts"));
        File.WriteAllText(appHostFile.FullName, string.Empty);

        var implicitCache = new FakeNuGetPackageCache
        {
            GetIntegrationPackagesAsyncCallback = (_, _, _, _) => Task.FromResult<IEnumerable<NuGetPackage>>(
                [CreatePackage(packageId, "1.0.0")]),
            GetPackagesAsyncCallback = (_, query, _, _, _, _, _) => Task.FromResult<IEnumerable<NuGetPackage>>(
                query == "tags:polyglot" ? [CreatePackage(packageId, "1.0.0")] : [])
        };

        var tsFactory = new TestTypeScriptStarterProjectFactory((_, _, _) => Task.FromResult(true));
        tsFactory.Project.AddPackageAsyncCallback = (context, _) =>
        {
            addPackageContext = context;
            return Task.FromResult(true);
        };

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            // The polyglot filter is opt-in (off by default); enable it so this test exercises the filtering path.
            options.EnabledFeatures = [KnownFeatures.PolyglotIntegrationFilterEnabled];
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateNonInteractiveHostEnvironment();
            options.InteractionServiceFactory = _ => new TestInteractionService();
            options.PackagingServiceFactory = _ => new TestPackagingService
            {
                GetChannelsAsyncCallback = _ => Task.FromResult<IEnumerable<PackageChannel>>([
                    PackageChannel.CreateImplicitChannel(implicitCache, new TestFeatures(), NullLogger.Instance)
                ])
            };
        });
        services.AddSingleton<IAppHostProjectFactory>(tsFactory);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<AddCommand>();
        var sourceArgument = includeSource ? $" --source {sourceOverride}" : string.Empty;
        var result = command.Parse($"add {integrationName} --apphost \"{appHostFile.FullName}\"{sourceArgument}");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(0, exitCode);
        Assert.NotNull(addPackageContext);
        Assert.Equal(packageId, addPackageContext.PackageId);
        Assert.Equal(expectedRequestedChannel, addPackageContext.RequestedChannel);
        Assert.Equal(includeSource ? sourceOverride : null, addPackageContext.Source);
        Assert.Equal(expectedSourcePackagePattern, addPackageContext.SourcePackagePattern);
    }

    [Fact]
    public async Task AddCommandPolyglotAppHostResolvesRelativeSourceAgainstInvocationDirectory()
    {
        AddPackageContext? addPackageContext = null;

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var appHostDirectory = workspace.CreateDirectory("src");
        var appHostFile = new FileInfo(Path.Combine(appHostDirectory.FullName, "apphost.ts"));
        File.WriteAllText(appHostFile.FullName, string.Empty);
        var sourceDirectory = workspace.CreateDirectory("feed");
        File.WriteAllText(
            Path.Combine(sourceDirectory.FullName, "Aspire.Hosting.Redis.1.0.0.nupkg"),
            string.Empty);

        var implicitCache = new FakeNuGetPackageCache();

        var tsFactory = new TestTypeScriptStarterProjectFactory((_, _, _) => Task.FromResult(true));
        tsFactory.Project.AddPackageAsyncCallback = (context, _) =>
        {
            addPackageContext = context;
            return Task.FromResult(true);
        };

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateNonInteractiveHostEnvironment();
            options.InteractionServiceFactory = _ => new TestInteractionService();
            options.PackagingServiceFactory = _ => new TestPackagingService
            {
                GetChannelsAsyncCallback = _ => Task.FromResult<IEnumerable<PackageChannel>>([
                    PackageChannel.CreateImplicitChannel(implicitCache, new TestFeatures(), NullLogger.Instance)
                ])
            };
        });
        services.AddSingleton<IAppHostProjectFactory>(tsFactory);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<AddCommand>();
        var result = command.Parse($"add redis --apphost \"{appHostFile.FullName}\" --source ./feed");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.NotNull(addPackageContext);
        Assert.Equal(sourceDirectory.FullName, addPackageContext.Source);
    }

    [Fact]
    public async Task AddCommandPolyglotAppHostWithLocalChannelDoesNotWriteNuGetConfig()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var appHostFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "apphost.ts"));
        File.WriteAllText(appHostFile.FullName, string.Empty);

        const string channelName = "pr-12345";
        const string packageVersion = "13.2.0-pr.12345.gabc";
        workspace.CreateDirectory(Path.Combine(".aspire", "hives", channelName));
        var localSource = workspace.CreateDirectory("packages");
        File.WriteAllText(
            Path.Combine(localSource.FullName, $"Aspire.Hosting.Redis.{packageVersion}.nupkg"),
            string.Empty);

        var localChannel = PackageChannel.CreateExplicitChannel(
            channelName,
            PackageChannelQuality.Both,
            [
                new PackageMapping("Aspire*", localSource.FullName),
                new PackageMapping(PackageMapping.AllPackages, "https://api.nuget.org/v3/index.json")
            ],
            new FakeNuGetPackageCache(),
            new TestFeatures(),
            NullLogger.Instance,
            pinnedVersion: packageVersion);

        AddPackageContext? addPackageContext = null;
        var tsFactory = new TestTypeScriptStarterProjectFactory((_, _, _) => Task.FromResult(true));
        tsFactory.Project.AddPackageAsyncCallback = (context, _) =>
        {
            addPackageContext = context;
            return Task.FromResult(true);
        };

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateNonInteractiveHostEnvironment();
            options.InteractionServiceFactory = _ => new TestInteractionService();
            options.PackagingServiceFactory = _ => new TestPackagingService
            {
                GetChannelsAsyncCallback = _ => Task.FromResult<IEnumerable<PackageChannel>>([localChannel])
            };
            options.DotNetCliRunnerFactory = _ => new TestDotNetCliRunner
            {
                GetNuGetConfigPathsAsyncCallback = (_, _, _) => (0, [])
            };
        });
        services.AddSingleton<IAppHostProjectFactory>(tsFactory);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<AddCommand>();
        var result = command.Parse($"add Aspire.Hosting.Redis --apphost \"{appHostFile.FullName}\"");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.NotNull(addPackageContext);
        Assert.Equal(channelName, addPackageContext.RequestedChannel);
        Assert.False(File.Exists(Path.Combine(workspace.WorkspaceRoot.FullName, "nuget.config")));
    }

    [Fact]
    public async Task AddCommandPolyglotAppHostWithAllOptionAddsNonPolyglotIntegration()
    {
        // --all bypasses the polyglot filter so a not-yet-marked integration can still be added.
        var addedPackageId = string.Empty;

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var appHostFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "apphost.ts"));
        File.WriteAllText(appHostFile.FullName, string.Empty);

        var implicitCache = new FakeNuGetPackageCache
        {
            GetIntegrationPackagesAsyncCallback = (_, _, _, _) => Task.FromResult<IEnumerable<NuGetPackage>>(
                [CreatePackage("Aspire.Hosting.Redis", "1.0.0"), CreatePackage("Aspire.Hosting.Foo", "1.0.0")]),
            // --all must not consult the polyglot tag at all; fail loudly if it does.
            GetPackagesAsyncCallback = (_, _, _, _, _, _, _) => throw new InvalidOperationException("Polyglot filtering must be skipped when --all is passed.")
        };

        var tsFactory = new TestTypeScriptStarterProjectFactory((_, _, _) => Task.FromResult(true));
        tsFactory.Project.AddPackageAsyncCallback = (context, _) =>
        {
            addedPackageId = context.PackageId;
            return Task.FromResult(true);
        };

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            // The polyglot filter is opt-in (off by default); enable it so this test exercises the filtering path.
            options.EnabledFeatures = [KnownFeatures.PolyglotIntegrationFilterEnabled];
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateNonInteractiveHostEnvironment();
            options.InteractionServiceFactory = _ => new TestInteractionService();
            options.PackagingServiceFactory = _ => new TestPackagingService
            {
                GetChannelsAsyncCallback = _ => Task.FromResult<IEnumerable<PackageChannel>>([
                    PackageChannel.CreateImplicitChannel(implicitCache, new TestFeatures(), NullLogger.Instance)
                ])
            };
        });
        services.AddSingleton<IAppHostProjectFactory>(tsFactory);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<AddCommand>();
        var result = command.Parse($"add Aspire.Hosting.Foo --all --apphost \"{appHostFile.FullName}\"");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(0, exitCode);
        Assert.Equal("Aspire.Hosting.Foo", addedPackageId);
    }

    [Fact]
    public async Task IntegrationListPolyglotAppHostListsOnlyPolyglotIntegrations()
    {
        // `aspire integration list` mirrors `aspire add`: a polyglot AppHost only sees compatible integrations.
        var rawJson = string.Empty;
        var testInteractionService = new TestInteractionService
        {
            DisplayRawTextCallback = text => rawJson = text
        };

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var appHostFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "apphost.ts"));
        File.WriteAllText(appHostFile.FullName, string.Empty);

        var implicitCache = new FakeNuGetPackageCache
        {
            GetIntegrationPackagesAsyncCallback = (_, _, _, _) => Task.FromResult<IEnumerable<NuGetPackage>>(
                [CreatePackage("Aspire.Hosting.Redis", "1.0.0"), CreatePackage("Aspire.Hosting.Foo", "1.0.0")]),
            GetPackagesAsyncCallback = (_, query, _, _, _, _, _) => Task.FromResult<IEnumerable<NuGetPackage>>(
                query == "tags:polyglot" ? [CreatePackage("Aspire.Hosting.Redis", "1.0.0")] : [])
        };

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            // The polyglot filter is opt-in (off by default); enable it so this test exercises the filtering path.
            options.EnabledFeatures = [KnownFeatures.PolyglotIntegrationFilterEnabled];
            options.InteractionServiceFactory = _ => testInteractionService;
            options.PackagingServiceFactory = _ => new TestPackagingService
            {
                GetChannelsAsyncCallback = _ => Task.FromResult<IEnumerable<PackageChannel>>([
                    PackageChannel.CreateImplicitChannel(implicitCache, new TestFeatures(), NullLogger.Instance)
                ])
            };
        });
        services.AddSingleton<IAppHostProjectFactory>(new TestTypeScriptStarterProjectFactory((_, _, _) => Task.FromResult(true)));
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse($"integration list --apphost \"{appHostFile.FullName}\" --format json");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        var integration = Assert.Single(ReadIntegrationResults(rawJson));
        Assert.Equal("Aspire.Hosting.Redis", integration.Package);
    }

    [Fact]
    public async Task IntegrationListPolyglotAppHostShowsHiddenIntegrationCountMessage()
    {
        // When the polyglot filter removes integrations, list/search tells the user how many were
        // hidden and that --all reveals them, matching `aspire add`.
        string? displayedSubtleMessage = null;
        var testInteractionService = new TestInteractionService
        {
            DisplaySubtleMessageCallback = message => displayedSubtleMessage = message
        };

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var appHostFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "apphost.ts"));
        File.WriteAllText(appHostFile.FullName, string.Empty);

        var implicitCache = new FakeNuGetPackageCache
        {
            GetIntegrationPackagesAsyncCallback = (_, _, _, _) => Task.FromResult<IEnumerable<NuGetPackage>>(
                [CreatePackage("Aspire.Hosting.Redis", "1.0.0"), CreatePackage("Aspire.Hosting.Foo", "1.0.0")]),
            GetPackagesAsyncCallback = (_, query, _, _, _, _, _) => Task.FromResult<IEnumerable<NuGetPackage>>(
                query == "tags:polyglot" ? [CreatePackage("Aspire.Hosting.Redis", "1.0.0")] : [])
        };

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            // The polyglot filter is opt-in (off by default); enable it so this test exercises the filtering path.
            options.EnabledFeatures = [KnownFeatures.PolyglotIntegrationFilterEnabled];
            options.InteractionServiceFactory = _ => testInteractionService;
            options.PackagingServiceFactory = _ => new TestPackagingService
            {
                GetChannelsAsyncCallback = _ => Task.FromResult<IEnumerable<PackageChannel>>([
                    PackageChannel.CreateImplicitChannel(implicitCache, new TestFeatures(), NullLogger.Instance)
                ])
            };
        });
        services.AddSingleton<IAppHostProjectFactory>(new TestTypeScriptStarterProjectFactory((_, _, _) => Task.FromResult(true)));
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse($"integration list --apphost \"{appHostFile.FullName}\"");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Equal(string.Format(AddCommandStrings.PolyglotIntegrationsHidden, 1), displayedSubtleMessage);
    }

    [Fact]
    public async Task IntegrationListPolyglotAppHostWithNoCompatibleIntegrationsShowsAllHint()
    {
        // When every integration is filtered out, the user gets the polyglot-specific "use --all"
        // error instead of a generic "no packages found", and the hidden-count subtle message is
        // suppressed so the user does not see a redundant pair of --all hints (matching `aspire add`).
        string? displayedSubtleMessage = null;
        var testInteractionService = new TestInteractionService
        {
            DisplaySubtleMessageCallback = message => displayedSubtleMessage = message
        };

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var appHostFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "apphost.ts"));
        File.WriteAllText(appHostFile.FullName, string.Empty);

        var implicitCache = new FakeNuGetPackageCache
        {
            GetIntegrationPackagesAsyncCallback = (_, _, _, _) => Task.FromResult<IEnumerable<NuGetPackage>>(
                [CreatePackage("Aspire.Hosting.Redis", "1.0.0"), CreatePackage("Aspire.Hosting.Foo", "1.0.0")]),
            GetPackagesAsyncCallback = (_, _, _, _, _, _, _) => Task.FromResult<IEnumerable<NuGetPackage>>([])
        };

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            // The polyglot filter is opt-in (off by default); enable it so this test exercises the filtering path.
            options.EnabledFeatures = [KnownFeatures.PolyglotIntegrationFilterEnabled];
            options.InteractionServiceFactory = _ => testInteractionService;
            options.PackagingServiceFactory = _ => new TestPackagingService
            {
                GetChannelsAsyncCallback = _ => Task.FromResult<IEnumerable<PackageChannel>>([
                    PackageChannel.CreateImplicitChannel(implicitCache, new TestFeatures(), NullLogger.Instance)
                ])
            };
        });
        services.AddSingleton<IAppHostProjectFactory>(new TestTypeScriptStarterProjectFactory((_, _, _) => Task.FromResult(true)));
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse($"integration list --apphost \"{appHostFile.FullName}\"");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Contains(AddCommandStrings.NoPolyglotCompatibleIntegrationsFound, testInteractionService.DisplayedErrors);
        Assert.Null(displayedSubtleMessage);
    }

    [Fact]
    public async Task IntegrationSearchPolyglotAppHostWithSearchTermMismatchReportsSearchTermError()
    {
        // A polyglot AppHost where compatible integrations exist but none match the search term must
        // report NoIntegrationPackagesMatchedSearchTerm, not the false NoPolyglotCompatibleIntegrationsFound.
        // The polyglot filter did not empty the list (Redis is compatible); the search term did.
        string? displayedSubtleMessage = null;
        var testInteractionService = new TestInteractionService
        {
            DisplaySubtleMessageCallback = message => displayedSubtleMessage = message
        };

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var appHostFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "apphost.ts"));
        File.WriteAllText(appHostFile.FullName, string.Empty);

        var implicitCache = new FakeNuGetPackageCache
        {
            GetIntegrationPackagesAsyncCallback = (_, _, _, _) => Task.FromResult<IEnumerable<NuGetPackage>>(
                [CreatePackage("Aspire.Hosting.Redis", "1.0.0"), CreatePackage("Aspire.Hosting.Foo", "1.0.0")]),
            GetPackagesAsyncCallback = (_, query, _, _, _, _, _) => Task.FromResult<IEnumerable<NuGetPackage>>(
                query == "tags:polyglot" ? [CreatePackage("Aspire.Hosting.Redis", "1.0.0")] : [])
        };

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            // The polyglot filter is opt-in (off by default); enable it so this test exercises the filtering path.
            options.EnabledFeatures = [KnownFeatures.PolyglotIntegrationFilterEnabled];
            options.InteractionServiceFactory = _ => testInteractionService;
            options.PackagingServiceFactory = _ => new TestPackagingService
            {
                GetChannelsAsyncCallback = _ => Task.FromResult<IEnumerable<PackageChannel>>([
                    PackageChannel.CreateImplicitChannel(implicitCache, new TestFeatures(), NullLogger.Instance)
                ])
            };
        });
        services.AddSingleton<IAppHostProjectFactory>(new TestTypeScriptStarterProjectFactory((_, _, _) => Task.FromResult(true)));
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse($"integration search zzznomatch --apphost \"{appHostFile.FullName}\"");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Contains(string.Format(AddCommandStrings.NoIntegrationPackagesMatchedSearchTerm, "zzznomatch"), testInteractionService.DisplayedErrors);
        // The polyglot filter hid Foo, so the hidden-count hint still appears alongside the search-term error.
        Assert.Equal(string.Format(AddCommandStrings.PolyglotIntegrationsHidden, 1), displayedSubtleMessage);
    }

    [Fact]
    public async Task AddCommandPolyglotAppHostWithFilterDisabledOffersAllIntegrations()
    {
        // Regression test for https://github.com/microsoft/aspire/issues/19161. The polyglot filter is
        // off by default because package sources that ignore `tags:` scoping (Azure DevOps Artifacts
        // feeds) resolve an empty allow-list, and the filter fails closed. With the filter disabled a
        // TypeScript AppHost must still be able to add an integration that carries no polyglot tag.
        var addedPackageId = string.Empty;
        string? displayedSubtleMessage = null;
        var testInteractionService = new TestInteractionService
        {
            DisplaySubtleMessageCallback = message => displayedSubtleMessage = message
        };

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var appHostFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "apphost.ts"));
        File.WriteAllText(appHostFile.FullName, string.Empty);

        var implicitCache = new FakeNuGetPackageCache
        {
            GetIntegrationPackagesAsyncCallback = (_, _, _, _) => Task.FromResult<IEnumerable<NuGetPackage>>(
                [CreatePackage("Aspire.Hosting.Redis", "1.0.0"), CreatePackage("Aspire.Hosting.Foo", "1.0.0")]),
            // Model a feed that cannot answer a tag query, which is what makes the filter hide everything.
            GetPackagesAsyncCallback = (_, _, _, _, _, _, _) => Task.FromResult<IEnumerable<NuGetPackage>>([])
        };

        var tsFactory = new TestTypeScriptStarterProjectFactory((_, _, _) => Task.FromResult(true));
        tsFactory.Project.AddPackageAsyncCallback = (context, _) =>
        {
            addedPackageId = context.PackageId;
            return Task.FromResult(true);
        };

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateNonInteractiveHostEnvironment();
            options.InteractionServiceFactory = _ => testInteractionService;
            options.PackagingServiceFactory = _ => new TestPackagingService
            {
                GetChannelsAsyncCallback = _ => Task.FromResult<IEnumerable<PackageChannel>>([
                    PackageChannel.CreateImplicitChannel(implicitCache, new TestFeatures(), NullLogger.Instance)
                ])
            };
        });
        services.AddSingleton<IAppHostProjectFactory>(tsFactory);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<AddCommand>();
        var result = command.Parse($"add Aspire.Hosting.Foo --apphost \"{appHostFile.FullName}\"");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(0, exitCode);
        Assert.Equal("Aspire.Hosting.Foo", addedPackageId);
        Assert.Empty(testInteractionService.DisplayedErrors);
        Assert.Null(displayedSubtleMessage);
    }

    [Fact]
    public async Task AddCommandPolyglotAppHostWithFilterDisabledDoesNotIssuePolyglotTagSearch()
    {
        // With the filter off there is no reason to resolve the polyglot allow-list, so the second
        // discovery pass must be skipped entirely rather than issuing a wasted `tags:polyglot` search.
        var queries = new List<string>();

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var appHostFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "apphost.ts"));
        File.WriteAllText(appHostFile.FullName, string.Empty);

        var implicitCache = new FakeNuGetPackageCache
        {
            GetIntegrationPackagesAsyncCallback = (_, _, _, _) => Task.FromResult<IEnumerable<NuGetPackage>>(
                [CreatePackage("Aspire.Hosting.Redis", "1.0.0"), CreatePackage("Aspire.Hosting.Foo", "1.0.0")]),
            GetPackagesAsyncCallback = (_, query, _, _, _, _, _) =>
            {
                lock (queries)
                {
                    queries.Add(query);
                }

                return Task.FromResult<IEnumerable<NuGetPackage>>([]);
            }
        };

        var tsFactory = new TestTypeScriptStarterProjectFactory((_, _, _) => Task.FromResult(true));
        tsFactory.Project.AddPackageAsyncCallback = (_, _) => Task.FromResult(true);

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateNonInteractiveHostEnvironment();
            options.InteractionServiceFactory = _ => new TestInteractionService();
            options.PackagingServiceFactory = _ => new TestPackagingService
            {
                GetChannelsAsyncCallback = _ => Task.FromResult<IEnumerable<PackageChannel>>([
                    PackageChannel.CreateImplicitChannel(implicitCache, new TestFeatures(), NullLogger.Instance)
                ])
            };
        });
        services.AddSingleton<IAppHostProjectFactory>(tsFactory);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<AddCommand>();
        var result = command.Parse($"add Aspire.Hosting.Redis --apphost \"{appHostFile.FullName}\"");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(0, exitCode);
        Assert.Empty(queries);
    }

    [Fact]
    public async Task IntegrationListPolyglotAppHostWithFilterDisabledListsAllIntegrations()
    {
        // `aspire integration list` mirrors `aspire add`: with the filter off, a TypeScript AppHost sees
        // every discovered integration instead of NoPolyglotCompatibleIntegrationsFound (issue #19161).
        var rawJson = string.Empty;
        string? displayedSubtleMessage = null;
        var testInteractionService = new TestInteractionService
        {
            DisplayRawTextCallback = text => rawJson = text,
            DisplaySubtleMessageCallback = message => displayedSubtleMessage = message
        };

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var appHostFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "apphost.ts"));
        File.WriteAllText(appHostFile.FullName, string.Empty);

        var implicitCache = new FakeNuGetPackageCache
        {
            GetIntegrationPackagesAsyncCallback = (_, _, _, _) => Task.FromResult<IEnumerable<NuGetPackage>>(
                [CreatePackage("Aspire.Hosting.Redis", "1.0.0"), CreatePackage("Aspire.Hosting.Foo", "1.0.0")]),
            GetPackagesAsyncCallback = (_, _, _, _, _, _, _) => Task.FromResult<IEnumerable<NuGetPackage>>([])
        };

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.InteractionServiceFactory = _ => testInteractionService;
            options.PackagingServiceFactory = _ => new TestPackagingService
            {
                GetChannelsAsyncCallback = _ => Task.FromResult<IEnumerable<PackageChannel>>([
                    PackageChannel.CreateImplicitChannel(implicitCache, new TestFeatures(), NullLogger.Instance)
                ])
            };
        });
        services.AddSingleton<IAppHostProjectFactory>(new TestTypeScriptStarterProjectFactory((_, _, _) => Task.FromResult(true)));
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse($"integration list --apphost \"{appHostFile.FullName}\" --format json");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Equal(
            ["Aspire.Hosting.Foo", "Aspire.Hosting.Redis"],
            ReadIntegrationResults(rawJson).Select(i => i.Package).Order());
        Assert.Empty(testInteractionService.DisplayedErrors);
        Assert.Null(displayedSubtleMessage);
    }

    private static NuGetPackage CreatePackage(string id, string version)
    {
        return new NuGetPackage
        {
            Id = id,
            Source = "nuget",
            Version = version
        };
    }

    private static FakeNuGetPackageCache CreateIntegrationPackageCache(string packageId, string version)
    {
        var package = CreatePackage(packageId, version);
        var isPrerelease = version.Contains('-', StringComparison.Ordinal);

        return new FakeNuGetPackageCache
        {
            GetIntegrationPackagesAsyncCallback = (_, prerelease, _, _) =>
                Task.FromResult<IEnumerable<NuGetPackage>>(prerelease || !isPrerelease ? [package] : [])
        };
    }

    private static (string? Name, string? Package, string? Version)[] ReadIntegrationResults(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.EnumerateArray()
            .Select(element => (
                Name: element.GetProperty("name").GetString(),
                Package: element.GetProperty("package").GetString(),
                Version: element.GetProperty("version").GetString()))
            .ToArray();
    }

    private static CliExecutionContext CreateExecutionContext(TemporaryWorkspace workspace, string identityChannel)
    {
        var aspireDirectory = workspace.CreateDirectory(".aspire");
        var hivesDirectory = new DirectoryInfo(Path.Combine(aspireDirectory.FullName, "hives"));
        var cacheDirectory = new DirectoryInfo(Path.Combine(aspireDirectory.FullName, "cache"));
        var sdksDirectory = new DirectoryInfo(Path.Combine(aspireDirectory.FullName, "sdks"));
        var logsDirectory = new DirectoryInfo(Path.Combine(aspireDirectory.FullName, "logs"));

        return new CliExecutionContext(
            workspace.WorkspaceRoot,
            hivesDirectory,
            cacheDirectory,
            sdksDirectory,
            logsDirectory,
            Path.Combine(logsDirectory.FullName, "test.log"),
            identityChannel: identityChannel);
    }
}

internal sealed class TestAddCommandPrompter(IInteractionService interactionService, CliExecutionContext executionContext) : AddCommandPrompter(interactionService, executionContext)
{
    public Func<IEnumerable<(string FriendlyName, NuGetPackage Package, PackageChannel Channel)>, (string FriendlyName, NuGetPackage Package, PackageChannel Channel)>? PromptForIntegrationCallback { get; set; }
    public Func<IEnumerable<(string FriendlyName, NuGetPackage Package, PackageChannel Channel)>, (string FriendlyName, NuGetPackage Package, PackageChannel Channel)>? PromptForIntegrationVersionCallback { get; set; }

    public override Task<(string FriendlyName, NuGetPackage Package, PackageChannel Channel)> PromptForIntegrationAsync(IEnumerable<(string FriendlyName, NuGetPackage Package, PackageChannel Channel)> packages, CancellationToken cancellationToken)
    {
        return PromptForIntegrationCallback switch
        {
            { } callback => Task.FromResult(callback(packages)),
            _ => Task.FromResult(packages.First()) // If no callback is provided just accept the first package.
        };
    }

    public override Task<(string FriendlyName, NuGetPackage Package, PackageChannel Channel)> PromptForIntegrationVersionAsync(IEnumerable<(string FriendlyName, NuGetPackage Package, PackageChannel Channel)> packages, string? configuredChannel, CancellationToken cancellationToken)
    {
        return PromptForIntegrationVersionCallback switch
        {
            { } callback => Task.FromResult(callback(packages)),
            _ => Task.FromResult(packages.First()) // If no callback is provided just accept the first package.
        };
    }
}

public class AddCommandFuzzySearchTests(ITestOutputHelper outputHelper)
{
    [Fact]
    public async Task AddCommand_WithStartsWith_FindsMatchUsingFuzzySearch()
    {
        var promptedPackages = new List<(string FriendlyName, NuGetPackage Package, PackageChannel Channel)>();
        var addedPackage = string.Empty;

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.AddCommandPrompterFactory = (sp) =>
            {
                var interactionService = sp.GetRequiredService<IInteractionService>();
                var prompter = new TestAddCommandPrompter(interactionService, sp.GetRequiredService<CliExecutionContext>());

                prompter.PromptForIntegrationCallback = (packages) =>
                {
                    promptedPackages.AddRange(packages);
                    return packages.First();
                };

                return prompter;
            };

            // Fuzzy fallback only fires in interactive mode after the Layer-3 fix for #17724.
            // The default test host environment is non-interactive (mirroring CI), so opt this
            // fixture into the interactive path explicitly: the test asserts that an interactive
            // user can still discover PostgreSQL by typing "postgre".
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateInteractiveHostEnvironment();

            options.ProjectLocatorFactory = _ => new TestProjectLocator();

            options.DotNetCliRunnerFactory = (sp) =>
            {
                var runner = new TestDotNetCliRunner();
                runner.SearchPackagesAsyncCallback = (dir, query, exactMatch, prerelease, take, skip, nugetSource, useCache, options, cancellationToken) =>
                {
                    var postgresPackage = new NuGetPackage()
                    {
                        Id = "Aspire.Hosting.PostgreSQL",
                        Source = "nuget",
                        Version = "9.2.0"
                    };

                    var redisPackage = new NuGetPackage()
                    {
                        Id = "Aspire.Hosting.Redis",
                        Source = "nuget",
                        Version = "9.2.0"
                    };

                    var rabbitMQPackage = new NuGetPackage()
                    {
                        Id = "Aspire.Hosting.RabbitMQ",
                        Source = "nuget",
                        Version = "9.2.0"
                    };

                    return (
                        0, // Exit code.
                        new NuGetPackage[] { postgresPackage, redisPackage, rabbitMQPackage }
                    );
                };

                runner.AddPackageAsyncCallback = (projectFilePath, packageName, packageVersion, nugetSource, noRestore, options, cancellationToken) =>
                {
                    addedPackage = packageName;
                    return 0; // Success.
                };

                return runner;
            };
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<AddCommand>();
        // Use "postgre" instead of "postgresql" - should still find it via fuzzy search
        var result = command.Parse("add postgre");

        var exitCode = await result.InvokeAsync().DefaultTimeout();
        Assert.Equal(0, exitCode);
        // Verify that PostgreSQL package was added through fuzzy matching
        Assert.Equal("Aspire.Hosting.PostgreSQL", addedPackage);
    }

    [Fact]
    public async Task AddCommand_NonInteractive_NoExactMatchWithoutVersion_FailsInsteadOfFuzzyAutoPick_Regression17724()
    {
        // Regression for https://github.com/microsoft/aspire/issues/17724.
        //
        // Pre-fix: `aspire add kube --non-interactive` had no exact match for "kube" (none of the
        //   packages are literally named "kube"), so AddCommand fell back to fuzzy search. The fuzzy
        //   candidate list was then passed to GetPackageByInteractiveFlow, which in non-interactive
        //   mode auto-selected `distinctPackages.First()` (AddCommand.cs:368-369) and silently added
        //   the wrong package. In the user's report this was Aspire.Hosting.Azure because the
        //   companion Layer-1 bug (#17725 / IntegrationPackageSearchService narrowing) had filtered
        //   prerelease packages out, leaving Azure as the only fuzzy candidate.
        //
        // Fix: AddCommand now refuses to fall back to fuzzy search whenever the host is non-interactive
        //   and no exact match was found, regardless of whether --version was supplied. The error
        //   surfaces the new NonInteractiveRequiresExactPackageMatch resource so the user/script
        //   knows to supply the full package id or friendly name.
        //
        // This test uses the simpler C# project flow (TestDotNetCliRunner stub) because the bug is
        // in AddCommand's non-interactive handling, not in package discovery — the discovery path is
        // covered by the cross-language parity test above. The Aspire.Hosting.Azure and
        // Aspire.Hosting.Kubernetes packages both fuzzy-match "kube"; pre-fix the first one
        // (Aspire.Hosting.Azure, alphabetical) would have been silently picked.
        var addPackageWasCalled = false;
        var testInteractionService = new TestInteractionService();
        var telemetrySink = new TestSink();

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateNonInteractiveHostEnvironment();
            options.InteractionServiceFactory = _ => testInteractionService;
            options.ProjectLocatorFactory = _ => new TestProjectLocator();
            options.TelemetryFactory = _ => TestTelemetryHelper.CreateInitializedTelemetry(telemetrySink);

            options.DotNetCliRunnerFactory = (sp) =>
            {
                var runner = new TestDotNetCliRunner();
                runner.SearchPackagesAsyncCallback = (dir, query, exactMatch, prerelease, take, skip, nugetSource, useCache, options, cancellationToken) =>
                {
                    return (
                        0,
                        new NuGetPackage[]
                        {
                            new() { Id = "Aspire.Hosting.Azure", Source = "nuget", Version = "9.2.0" },
                            new() { Id = "Aspire.Hosting.Kubernetes", Source = "nuget", Version = "9.2.0" }
                        });
                };

                runner.AddPackageAsyncCallback = (projectFilePath, packageName, packageVersion, nugetSource, noRestore, options, cancellationToken) =>
                {
                    addPackageWasCalled = true;
                    return 0;
                };

                return runner;
            };
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<AddCommand>();
        var result = command.Parse("add kube");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.FailedToAddPackage, exitCode);
        Assert.False(addPackageWasCalled, "AddPackageAsync must not be called when there is no exact match in non-interactive mode.");
        Assert.Contains(string.Format(AddCommandStrings.NonInteractiveRequiresExactPackageMatch, "kube"), testInteractionService.DisplayedErrors);
        // A selector that doesn't match a complete search is invalid user input, not a product failure.
        Assert.Empty(TestTelemetryHelper.GetRecordedErrors(telemetrySink));
    }

    [Theory]
    [InlineData("kubernetes")]
    [InlineData("Kubernetes")]
    [InlineData("aspire.hosting.kubernetes")]
    public async Task AddCommand_NonInteractive_ExactMatchWithoutVersion_StillSucceeds(string integrationName)
    {
        // Companion regression guard for #17724: ensures the new non-interactive guard ONLY fires
        // when there is no exact match. An exact match by package id (or friendly name) must still
        // install successfully — this is the documented happy path for CI/scripted usage.
        var addedPackage = string.Empty;
        var testInteractionService = new TestInteractionService();

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateNonInteractiveHostEnvironment();
            options.InteractionServiceFactory = _ => testInteractionService;
            options.ProjectLocatorFactory = _ => new TestProjectLocator();

            options.DotNetCliRunnerFactory = (sp) =>
            {
                var runner = new TestDotNetCliRunner();
                runner.SearchPackagesAsyncCallback = (dir, query, exactMatch, prerelease, take, skip, nugetSource, useCache, options, cancellationToken) =>
                {
                    return (
                        0,
                        new NuGetPackage[]
                        {
                            new() { Id = "Aspire.Hosting.Azure", Source = "nuget", Version = "9.2.0" },
                            new() { Id = "Aspire.Hosting.Kubernetes", Source = "nuget", Version = "9.2.0" }
                        });
                };

                runner.AddPackageAsyncCallback = (projectFilePath, packageName, packageVersion, nugetSource, noRestore, options, cancellationToken) =>
                {
                    addedPackage = packageName;
                    return 0;
                };

                return runner;
            };
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<AddCommand>();
        // "kubernetes" is the friendly name (Aspire.Hosting.Kubernetes → friendlyName "kubernetes"),
        // so this is an exact match and must succeed. Friendly names and package IDs match case-insensitively.
        var result = command.Parse($"add {integrationName}");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(0, exitCode);
        Assert.Equal("Aspire.Hosting.Kubernetes", addedPackage);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AddCommand_NonInteractive_NoExactMatch_IsRecordedOnlyWhenSearchIsIncomplete(bool sourceFailed)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var cache = new FakeNuGetPackageCache
        {
            SearchFailedSources = sourceFailed ? ["private-feed"] : [],
            GetPackagesAsyncCallback = (_, _, _, _, _, _, _) => Task.FromResult<IEnumerable<NuGetPackage>>(
                [new() { Id = "Acme.Hosting.Redis", Version = "1.0.0", Source = "https://example.test/team" }])
        };
        var (exitCode, interactionService, telemetrySink) = await RunNonInteractiveIntegrationSourceAddAsync(workspace, cache, "acme-redis");

        var expectedError = string.Format(
            CultureInfo.CurrentCulture,
            sourceFailed ? AddCommandStrings.ExactPackageMatchSearchIncomplete : AddCommandStrings.NonInteractiveRequiresExactPackageMatch,
            "acme-redis");
        Assert.Equal(CliExitCodes.FailedToAddPackage, exitCode);
        Assert.Equal([expectedError], interactionService.DisplayedErrors);
        Assert.Equal(sourceFailed ? [expectedError] : [], TestTelemetryHelper.GetRecordedErrors(telemetrySink));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    // Discovery failed on one feed, but the version lookup only queries the channel that returned the package
    // and reports a complete search. The version may still exist on the feed that failed during discovery.
    [InlineData(true, false)]
    public async Task AddCommand_NonInteractive_RequestedVersionNotFound_IsRecordedOnlyWhenSearchIsIncomplete(bool discoveryFailed, bool versionLookupFailed)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var cache = new FakeNuGetPackageCache
        {
            SearchFailedSources = discoveryFailed ? ["discovery-feed"] : [],
            VersionSearchFailedSources = versionLookupFailed ? ["private-feed"] : [],
            GetPackagesAsyncCallback = (_, _, _, _, _, _, _) => Task.FromResult<IEnumerable<NuGetPackage>>(
                [new() { Id = "Acme.Hosting.Redis", Version = "1.0.0", Source = "https://example.test/team" }]),
            GetPackageVersionsAsyncCallback = (_, id, _, _, _, _) => Task.FromResult<IEnumerable<NuGetPackage>>(
                [new() { Id = id, Version = "1.0.0", Source = "https://example.test/team" }])
        };
        var (exitCode, interactionService, telemetrySink) = await RunNonInteractiveIntegrationSourceAddAsync(workspace, cache, "Acme.Hosting.Redis --version 9.9.9");

        var searchIncomplete = discoveryFailed || versionLookupFailed;
        var expectedError = string.Format(
            CultureInfo.CurrentCulture,
            searchIncomplete ? AddCommandStrings.SpecifiedVersionSearchIncomplete : AddCommandStrings.SpecifiedVersionNotFoundForPackage,
            "Acme.Hosting.Redis",
            "9.9.9");
        Assert.Equal(CliExitCodes.FailedToAddPackage, exitCode);
        Assert.Equal([expectedError], interactionService.DisplayedErrors);
        Assert.Equal(searchIncomplete ? [expectedError] : [], TestTelemetryHelper.GetRecordedErrors(telemetrySink));
        // Each failed source is explained once so the user knows the version might exist there.
        string[] expectedFailedSources = [.. discoveryFailed ? ["discovery-feed"] : Array.Empty<string>(), .. versionLookupFailed ? ["private-feed"] : Array.Empty<string>()];
        Assert.Equal(
            expectedFailedSources.Select(feed => $"[yellow]Failed to search NuGet source '{feed}'. Some integrations may be missing. Check the source configuration and authentication. See the CLI logs for details.[/]"),
            interactionService.DisplayedMessages.Select(message => message.Message).Where(message => message.Contains("Failed to search NuGet source", StringComparison.Ordinal)));
    }

    private async Task<(int ExitCode, TestInteractionService InteractionService, TestSink TelemetrySink)> RunNonInteractiveIntegrationSourceAddAsync(
        TemporaryWorkspace workspace,
        FakeNuGetPackageCache cache,
        string arguments)
    {
        var appHostFile = new FileInfo(Path.Combine(workspace.Path, "apphost.ts"));
        File.WriteAllText(appHostFile.FullName, string.Empty);
        File.WriteAllText(Path.Combine(workspace.Path, AspireConfigFile.FileName), """
            {"integrationSources":{"default":{"enabled":false},"team":{"source":"https://example.test/team","patterns":["Acme.Hosting.*"]}}}
            """);
        var interactionService = new TestInteractionService();
        var telemetrySink = new TestSink();
        var factory = new TestTypeScriptStarterProjectFactory((_, _, _) => Task.FromResult(true));
        factory.Project.AddPackageAsyncCallback = (_, _) => throw new InvalidOperationException("The package must not be added when the selection is invalid.");
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateNonInteractiveHostEnvironment();
            options.InteractionServiceFactory = _ => interactionService;
            options.NuGetClientFactory = _ => NuGetTestHelper.CreateClient();
            options.TelemetryFactory = _ => TestTelemetryHelper.CreateInitializedTelemetry(telemetrySink);
        });
        services.AddSingleton<INuGetPackageCache>(cache);
        services.AddSingleton<IAppHostProjectFactory>(factory);
        using var provider = services.BuildServiceProvider();

        var exitCode = await provider.GetRequiredService<AddCommand>()
            .Parse($"add {arguments} --apphost \"{appHostFile.FullName}\"").InvokeAsync().DefaultTimeout();

        return (exitCode, interactionService, telemetrySink);
    }

    [Fact]
    public async Task AddCommand_Interactive_SingleFuzzyMatchPromptsBeforeAdding_Regression17724()
    {
        var promptedPackages = new List<(string FriendlyName, NuGetPackage Package, PackageChannel Channel)>();
        var addedPackage = string.Empty;

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateInteractiveHostEnvironment();
            options.AddCommandPrompterFactory = (sp) =>
            {
                var interactionService = sp.GetRequiredService<IInteractionService>();
                var prompter = new TestAddCommandPrompter(interactionService, sp.GetRequiredService<CliExecutionContext>());
                prompter.PromptForIntegrationCallback = (packages) =>
                {
                    promptedPackages.AddRange(packages);
                    return packages.Single();
                };

                return prompter;
            };
            options.ProjectLocatorFactory = _ => new TestProjectLocator();

            options.DotNetCliRunnerFactory = (sp) =>
            {
                var runner = new TestDotNetCliRunner();
                runner.SearchPackagesAsyncCallback = (dir, query, exactMatch, prerelease, take, skip, nugetSource, useCache, options, cancellationToken) =>
                {
                    return (
                        0,
                        new NuGetPackage[]
                        {
                            new() { Id = "Aspire.Hosting.Azure", Source = "nuget", Version = "9.2.0" }
                        });
                };

                runner.AddPackageAsyncCallback = (projectFilePath, packageName, packageVersion, nugetSource, noRestore, options, cancellationToken) =>
                {
                    addedPackage = packageName;
                    return 0;
                };

                return runner;
            };
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<AddCommand>();
        var result = command.Parse("add kube");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        var promptedPackage = Assert.Single(promptedPackages);
        Assert.Equal(0, exitCode);
        Assert.Equal("Aspire.Hosting.Azure", promptedPackage.Package.Id);
        Assert.Equal("Aspire.Hosting.Azure", addedPackage);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("zzzzzzzzzz", true)]
    [InlineData("redis", false)]
    [InlineData("Aspire.Hosting.Redis", false)]
    public async Task AddCommand_Interactive_SinglePackagePromptsUnlessNamedExactly(string? integrationName, bool expectPrompt)
    {
        var promptedPackages = new List<(string FriendlyName, NuGetPackage Package, PackageChannel Channel)>();
        var displayedSubtleMessage = string.Empty;
        var addedPackage = string.Empty;
        var testInteractionService = new TestInteractionService
        {
            DisplaySubtleMessageCallback = message => displayedSubtleMessage = message
        };

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateInteractiveHostEnvironment();
            options.InteractionServiceFactory = _ => testInteractionService;
            options.AddCommandPrompterFactory = (sp) =>
            {
                var interactionService = sp.GetRequiredService<IInteractionService>();
                var prompter = new TestAddCommandPrompter(interactionService, sp.GetRequiredService<CliExecutionContext>());
                prompter.PromptForIntegrationCallback = (packages) =>
                {
                    promptedPackages.AddRange(packages);
                    return packages.Single();
                };

                return prompter;
            };
            options.ProjectLocatorFactory = _ => new TestProjectLocator();

            options.DotNetCliRunnerFactory = (sp) =>
            {
                var runner = new TestDotNetCliRunner();
                runner.SearchPackagesAsyncCallback = (dir, query, exactMatch, prerelease, take, skip, nugetSource, useCache, options, cancellationToken) =>
                {
                    return (
                        0,
                        new NuGetPackage[]
                        {
                            new() { Id = "Aspire.Hosting.Redis", Source = "nuget", Version = "9.2.0" }
                        });
                };

                runner.AddPackageAsyncCallback = (projectFilePath, packageName, packageVersion, nugetSource, noRestore, options, cancellationToken) =>
                {
                    addedPackage = packageName;
                    return 0;
                };

                return runner;
            };
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<AddCommand>();
        var result = command.Parse(integrationName is null ? "add" : $"add {integrationName}");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(0, exitCode);
        Assert.Equal(
            integrationName == "zzzzzzzzzz" ? string.Format(AddCommandStrings.NoPackagesMatchedSearchTerm, integrationName) : string.Empty,
            displayedSubtleMessage);
        Assert.Equal(expectPrompt ? ["Aspire.Hosting.Redis"] : [], promptedPackages.Select(package => package.Package.Id));
        Assert.Equal("Aspire.Hosting.Redis", addedPackage);
    }

    [Fact]
    public async Task AddCommand_WithVersionAndNonExactPackageName_FailsInsteadOfUsingFuzzySearch()
    {
        var addPackageWasCalled = false;
        var testInteractionService = new TestInteractionService();

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateNonInteractiveHostEnvironment();
            options.InteractionServiceFactory = _ => testInteractionService;
            options.ProjectLocatorFactory = _ => new TestProjectLocator();

            options.DotNetCliRunnerFactory = (sp) =>
            {
                var runner = new TestDotNetCliRunner();
                runner.SearchPackagesAsyncCallback = (dir, query, exactMatch, prerelease, take, skip, nugetSource, useCache, options, cancellationToken) =>
                {
                    var postgresPackage = new NuGetPackage()
                    {
                        Id = "Aspire.Hosting.PostgreSQL",
                        Source = "nuget",
                        Version = "9.2.0"
                    };

                    return (
                        0,
                        new NuGetPackage[] { postgresPackage }
                    );
                };

                runner.AddPackageAsyncCallback = (projectFilePath, packageName, packageVersion, nugetSource, noRestore, options, cancellationToken) =>
                {
                    addPackageWasCalled = true;
                    return 0;
                };

                return runner;
            };
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<AddCommand>();
        var result = command.Parse("add postgre --version 9.2.0");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.FailedToAddPackage, exitCode);
        Assert.False(addPackageWasCalled);
        Assert.Contains(string.Format(AddCommandStrings.SpecifiedVersionRequiresExactPackageMatch, "postgre"), testInteractionService.DisplayedErrors);
    }

    [Fact]
    public async Task AddCommand_WithVersionAndNoMatchingPackageName_FailsInNonInteractiveMode()
    {
        var addPackageWasCalled = false;
        var testInteractionService = new TestInteractionService();

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateNonInteractiveHostEnvironment();
            options.InteractionServiceFactory = _ => testInteractionService;
            options.ProjectLocatorFactory = _ => new TestProjectLocator();

            options.DotNetCliRunnerFactory = (sp) =>
            {
                var runner = new TestDotNetCliRunner();
                runner.SearchPackagesAsyncCallback = (dir, query, exactMatch, prerelease, take, skip, nugetSource, useCache, options, cancellationToken) =>
                {
                    var postgresPackage = new NuGetPackage()
                    {
                        Id = "Aspire.Hosting.PostgreSQL",
                        Source = "nuget",
                        Version = "9.2.0"
                    };

                    return (
                        0,
                        new NuGetPackage[] { postgresPackage }
                    );
                };

                runner.AddPackageAsyncCallback = (projectFilePath, packageName, packageVersion, nugetSource, noRestore, options, cancellationToken) =>
                {
                    addPackageWasCalled = true;
                    return 0;
                };

                return runner;
            };
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<AddCommand>();
        var result = command.Parse("add nonexistentpackage --version 9.2.0");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.FailedToAddPackage, exitCode);
        Assert.False(addPackageWasCalled);
        Assert.Contains(string.Format(AddCommandStrings.SpecifiedVersionRequiresExactPackageMatch, "nonexistentpackage"), testInteractionService.DisplayedErrors);
    }

    [Fact]
    public async Task AddCommand_WithPartialMatch_FiltersUsingFuzzySearch()
    {
        var promptedPackages = new List<(string FriendlyName, NuGetPackage Package, PackageChannel Channel)>();

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateInteractiveHostEnvironment();

            options.AddCommandPrompterFactory = (sp) =>
            {
                var interactionService = sp.GetRequiredService<IInteractionService>();
                var prompter = new TestAddCommandPrompter(interactionService, sp.GetRequiredService<CliExecutionContext>());

                prompter.PromptForIntegrationCallback = (packages) =>
                {
                    promptedPackages.AddRange(packages);
                    return packages.First();
                };

                return prompter;
            };

            options.ProjectLocatorFactory = _ => new TestProjectLocator();

            options.DotNetCliRunnerFactory = (sp) =>
            {
                var runner = new TestDotNetCliRunner();
                runner.SearchPackagesAsyncCallback = (dir, query, exactMatch, prerelease, take, skip, nugetSource, useCache, options, cancellationToken) =>
                {
                    var postgresPackage = new NuGetPackage()
                    {
                        Id = "Aspire.Hosting.PostgreSQL",
                        Source = "nuget",
                        Version = "9.2.0"
                    };

                    var redisPackage = new NuGetPackage()
                    {
                        Id = "Aspire.Hosting.Redis",
                        Source = "nuget",
                        Version = "9.2.0"
                    };

                    var rabbitMQPackage = new NuGetPackage()
                    {
                        Id = "Aspire.Hosting.RabbitMQ",
                        Source = "nuget",
                        Version = "9.2.0"
                    };

                    var mysqlPackage = new NuGetPackage()
                    {
                        Id = "Aspire.Hosting.MySql",
                        Source = "nuget",
                        Version = "9.2.0"
                    };

                    return (
                        0, // Exit code.
                        new NuGetPackage[] { postgresPackage, redisPackage, rabbitMQPackage, mysqlPackage }
                    );
                };

                runner.AddPackageAsyncCallback = (projectFilePath, packageName, packageVersion, nugetSource, noRestore, options, cancellationToken) =>
                {
                    return 0; // Success.
                };

                return runner;
            };
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<AddCommand>();
        // Use "sql" - should match both PostgreSQL and MySql, but not Redis or RabbitMQ
        var result = command.Parse("add sql");

        var exitCode = await result.InvokeAsync().DefaultTimeout();
        Assert.Equal(0, exitCode);
        // Should have prompted with packages that fuzzy match "sql"
        Assert.True(promptedPackages.Count > 0);
        Assert.Contains(promptedPackages, p => p.Package.Id.Contains("SQL", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task AddCommand_WithVersionAndNonExactPackageName_Interactive_UsesFuzzySearch()
    {
        var promptedForIntegration = false;
        var promptedForVersion = false;
        var addedPackageName = string.Empty;
        var addedPackageVersion = string.Empty;

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateInteractiveHostEnvironment();
            options.AddCommandPrompterFactory = (sp) =>
            {
                var interactionService = sp.GetRequiredService<IInteractionService>();
                var prompter = new TestAddCommandPrompter(interactionService, sp.GetRequiredService<CliExecutionContext>());
                prompter.PromptForIntegrationCallback = (packages) =>
                {
                    promptedForIntegration = true;
                    return packages.Single(package => package.Package.Id == "Aspire.Hosting.PostgreSQL");
                };
                prompter.PromptForIntegrationVersionCallback = (packages) =>
                {
                    promptedForVersion = true;
                    throw new InvalidOperationException("Should not have been prompted for integration version.");
                };

                return prompter;
            };

            options.ProjectLocatorFactory = _ => new TestProjectLocator();

            options.DotNetCliRunnerFactory = (sp) =>
            {
                var runner = new TestDotNetCliRunner();
                runner.SearchPackagesAsyncCallback = (dir, query, exactMatch, prerelease, take, skip, nugetSource, useCache, invocationOptions, cancellationToken) =>
                {
                    if (!exactMatch)
                    {
                        return (0, [
                            new NuGetPackage { Id = "Aspire.Hosting.PostgreSQL", Source = "nuget", Version = "13.3.0" },
                            new NuGetPackage { Id = "Aspire.Hosting.MySql", Source = "nuget", Version = "13.3.0" },
                            new NuGetPackage { Id = "Aspire.Hosting.Redis", Source = "nuget", Version = "13.3.0" }
                        ]);
                    }

                    return query switch
                    {
                        "Aspire.Hosting.PostgreSQL" => (0, [
                            new NuGetPackage { Id = "Aspire.Hosting.PostgreSQL", Source = "nuget", Version = "13.3.0" },
                            new NuGetPackage { Id = "Aspire.Hosting.PostgreSQL", Source = "nuget", Version = "13.2.0" }
                        ]),
                        "Aspire.Hosting.MySql" => (0, [
                            new NuGetPackage { Id = "Aspire.Hosting.MySql", Source = "nuget", Version = "13.3.0" }
                        ]),
                        _ => (0, Array.Empty<NuGetPackage>())
                    };
                };

                runner.AddPackageAsyncCallback = (projectFilePath, packageName, packageVersion, nugetSource, noRestore, invocationOptions, cancellationToken) =>
                {
                    addedPackageName = packageName;
                    addedPackageVersion = packageVersion;
                    return 0;
                };

                return runner;
            };
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<AddCommand>();
        var result = command.Parse("add sql --version 13.2.0");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(0, exitCode);
        Assert.True(promptedForIntegration);
        Assert.False(promptedForVersion);
        Assert.Equal("Aspire.Hosting.PostgreSQL", addedPackageName);
        Assert.Equal("13.2.0", addedPackageVersion);
    }

    [Fact]
    public async Task AddCommand_WithVersionAndNonExactPackageName_Interactive_FailsWhenSelectedPackageDoesNotContainVersion()
    {
        var promptedForIntegration = false;
        var promptedForVersion = false;
        var addPackageWasCalled = false;
        var testInteractionService = new TestInteractionService();

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateInteractiveHostEnvironment();
            options.InteractionServiceFactory = _ => testInteractionService;
            options.AddCommandPrompterFactory = (sp) =>
            {
                var interactionService = sp.GetRequiredService<IInteractionService>();
                var prompter = new TestAddCommandPrompter(interactionService, sp.GetRequiredService<CliExecutionContext>());
                prompter.PromptForIntegrationCallback = (packages) =>
                {
                    promptedForIntegration = true;
                    return packages.Single(package => package.Package.Id == "Aspire.Hosting.MySql");
                };
                prompter.PromptForIntegrationVersionCallback = (packages) =>
                {
                    promptedForVersion = true;
                    throw new InvalidOperationException("Should not have been prompted for integration version.");
                };

                return prompter;
            };

            options.ProjectLocatorFactory = _ => new TestProjectLocator();

            options.DotNetCliRunnerFactory = (sp) =>
            {
                var runner = new TestDotNetCliRunner();
                runner.SearchPackagesAsyncCallback = (dir, query, exactMatch, prerelease, take, skip, nugetSource, useCache, invocationOptions, cancellationToken) =>
                {
                    if (!exactMatch)
                    {
                        return (0, [
                            new NuGetPackage { Id = "Aspire.Hosting.PostgreSQL", Source = "nuget", Version = "13.3.0" },
                            new NuGetPackage { Id = "Aspire.Hosting.MySql", Source = "nuget", Version = "13.3.0" },
                            new NuGetPackage { Id = "Aspire.Hosting.Redis", Source = "nuget", Version = "13.3.0" }
                        ]);
                    }

                    return query switch
                    {
                        "Aspire.Hosting.PostgreSQL" => (0, [
                            new NuGetPackage { Id = "Aspire.Hosting.PostgreSQL", Source = "nuget", Version = "13.3.0" },
                            new NuGetPackage { Id = "Aspire.Hosting.PostgreSQL", Source = "nuget", Version = "13.2.0" }
                        ]),
                        "Aspire.Hosting.MySql" => (0, [
                            new NuGetPackage { Id = "Aspire.Hosting.MySql", Source = "nuget", Version = "13.3.0" }
                        ]),
                        _ => (0, Array.Empty<NuGetPackage>())
                    };
                };

                runner.AddPackageAsyncCallback = (projectFilePath, packageName, packageVersion, nugetSource, noRestore, invocationOptions, cancellationToken) =>
                {
                    addPackageWasCalled = true;
                    return 0;
                };

                return runner;
            };
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<AddCommand>();
        var result = command.Parse("add sql --version 13.2.0");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.FailedToAddPackage, exitCode);
        Assert.True(promptedForIntegration);
        Assert.False(promptedForVersion);
        Assert.False(addPackageWasCalled);
        Assert.Contains(testInteractionService.DisplayedErrors, error => error.Contains("13.2.0") && error.Contains("Aspire.Hosting.MySql"));
    }

    [Fact]
    public async Task AddCommand_WithVersionAndNoMatches_Interactive_PromptsAllPackagesAndPreservesVersion()
    {
        var promptedForIntegration = false;
        var promptedForVersion = false;
        var displayedSubtleMessage = string.Empty;
        var addedPackageName = string.Empty;
        var addedPackageVersion = string.Empty;
        var testInteractionService = new TestInteractionService
        {
            DisplaySubtleMessageCallback = message => displayedSubtleMessage = message
        };

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateInteractiveHostEnvironment();
            options.InteractionServiceFactory = _ => testInteractionService;
            options.AddCommandPrompterFactory = (sp) =>
            {
                var interactionService = sp.GetRequiredService<IInteractionService>();
                var prompter = new TestAddCommandPrompter(interactionService, sp.GetRequiredService<CliExecutionContext>());
                prompter.PromptForIntegrationCallback = (packages) =>
                {
                    promptedForIntegration = true;
                    return packages.Single(package => package.Package.Id == "Aspire.Hosting.Redis");
                };
                prompter.PromptForIntegrationVersionCallback = (packages) =>
                {
                    promptedForVersion = true;
                    throw new InvalidOperationException("Should not have been prompted for integration version.");
                };

                return prompter;
            };

            options.ProjectLocatorFactory = _ => new TestProjectLocator();

            options.DotNetCliRunnerFactory = (sp) =>
            {
                var runner = new TestDotNetCliRunner();
                runner.SearchPackagesAsyncCallback = (dir, query, exactMatch, prerelease, take, skip, nugetSource, useCache, invocationOptions, cancellationToken) =>
                {
                    if (!exactMatch)
                    {
                        return (0, [
                            new NuGetPackage { Id = "Aspire.Hosting.Docker", Source = "nuget", Version = "13.3.0" },
                            new NuGetPackage { Id = "Aspire.Hosting.Redis", Source = "nuget", Version = "13.3.0" }
                        ]);
                    }

                    return query switch
                    {
                        "Aspire.Hosting.Redis" => (0, [
                            new NuGetPackage { Id = "Aspire.Hosting.Redis", Source = "nuget", Version = "13.3.0" },
                            new NuGetPackage { Id = "Aspire.Hosting.Redis", Source = "nuget", Version = "13.2.0" }
                        ]),
                        "Aspire.Hosting.Docker" => (0, [
                            new NuGetPackage { Id = "Aspire.Hosting.Docker", Source = "nuget", Version = "13.3.0" }
                        ]),
                        _ => (0, Array.Empty<NuGetPackage>())
                    };
                };

                runner.AddPackageAsyncCallback = (projectFilePath, packageName, packageVersion, nugetSource, noRestore, invocationOptions, cancellationToken) =>
                {
                    addedPackageName = packageName;
                    addedPackageVersion = packageVersion;
                    return 0;
                };

                return runner;
            };
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<AddCommand>();
        var result = command.Parse("add nonexistentpackage --version 13.2.0");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(0, exitCode);
        Assert.True(promptedForIntegration);
        Assert.False(promptedForVersion);
        Assert.Equal(string.Format(AddCommandStrings.NoPackagesMatchedSearchTerm, "nonexistentpackage"), displayedSubtleMessage);
        Assert.Equal("Aspire.Hosting.Redis", addedPackageName);
        Assert.Equal("13.2.0", addedPackageVersion);
    }

    [Fact]
    public async Task AddCommand_WithVersionAndNoMatches_Interactive_FailsWhenSelectedPackageDoesNotContainVersion()
    {
        var promptedForIntegration = false;
        var promptedForVersion = false;
        var displayedSubtleMessage = string.Empty;
        var addPackageWasCalled = false;
        var testInteractionService = new TestInteractionService
        {
            DisplaySubtleMessageCallback = message => displayedSubtleMessage = message
        };

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateInteractiveHostEnvironment();
            options.InteractionServiceFactory = _ => testInteractionService;
            options.AddCommandPrompterFactory = (sp) =>
            {
                var interactionService = sp.GetRequiredService<IInteractionService>();
                var prompter = new TestAddCommandPrompter(interactionService, sp.GetRequiredService<CliExecutionContext>());
                prompter.PromptForIntegrationCallback = (packages) =>
                {
                    promptedForIntegration = true;
                    return packages.Single(package => package.Package.Id == "Aspire.Hosting.Docker");
                };
                prompter.PromptForIntegrationVersionCallback = (packages) =>
                {
                    promptedForVersion = true;
                    throw new InvalidOperationException("Should not have been prompted for integration version.");
                };

                return prompter;
            };

            options.ProjectLocatorFactory = _ => new TestProjectLocator();

            options.DotNetCliRunnerFactory = (sp) =>
            {
                var runner = new TestDotNetCliRunner();
                runner.SearchPackagesAsyncCallback = (dir, query, exactMatch, prerelease, take, skip, nugetSource, useCache, invocationOptions, cancellationToken) =>
                {
                    if (!exactMatch)
                    {
                        return (0, [
                            new NuGetPackage { Id = "Aspire.Hosting.Docker", Source = "nuget", Version = "13.3.0" },
                            new NuGetPackage { Id = "Aspire.Hosting.Redis", Source = "nuget", Version = "13.3.0" }
                        ]);
                    }

                    return query switch
                    {
                        "Aspire.Hosting.Redis" => (0, [
                            new NuGetPackage { Id = "Aspire.Hosting.Redis", Source = "nuget", Version = "13.3.0" },
                            new NuGetPackage { Id = "Aspire.Hosting.Redis", Source = "nuget", Version = "13.2.0" }
                        ]),
                        "Aspire.Hosting.Docker" => (0, [
                            new NuGetPackage { Id = "Aspire.Hosting.Docker", Source = "nuget", Version = "13.3.0" }
                        ]),
                        _ => (0, Array.Empty<NuGetPackage>())
                    };
                };

                runner.AddPackageAsyncCallback = (projectFilePath, packageName, packageVersion, nugetSource, noRestore, invocationOptions, cancellationToken) =>
                {
                    addPackageWasCalled = true;
                    return 0;
                };

                return runner;
            };
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<AddCommand>();
        var result = command.Parse("add nonexistentpackage --version 13.2.0");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.FailedToAddPackage, exitCode);
        Assert.True(promptedForIntegration);
        Assert.False(promptedForVersion);
        Assert.False(addPackageWasCalled);
        Assert.Equal(string.Format(AddCommandStrings.NoPackagesMatchedSearchTerm, "nonexistentpackage"), displayedSubtleMessage);
        Assert.Contains(testInteractionService.DisplayedErrors, error => error.Contains("13.2.0") && error.Contains("Aspire.Hosting.Docker"));
    }

    [Fact]
    public async Task AddCommand_WithTypo_FindsMatchUsingFuzzySearch()
    {
        var addedPackage = string.Empty;

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.AddCommandPrompterFactory = (sp) =>
            {
                var interactionService = sp.GetRequiredService<IInteractionService>();
                return new TestAddCommandPrompter(interactionService, sp.GetRequiredService<CliExecutionContext>());
            };

            // Fuzzy fallback only fires in interactive mode after the Layer-3 fix for #17724;
            // see companion comment on AddCommand_WithStartsWith_FindsMatchUsingFuzzySearch.
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateInteractiveHostEnvironment();

            options.ProjectLocatorFactory = _ => new TestProjectLocator();

            options.DotNetCliRunnerFactory = (sp) =>
            {
                var runner = new TestDotNetCliRunner();
                runner.SearchPackagesAsyncCallback = (dir, query, exactMatch, prerelease, take, skip, nugetSource, useCache, options, cancellationToken) =>
                {
                    var appContainersPackage = new NuGetPackage()
                    {
                        Id = "Aspire.Hosting.Azure.AppContainers",
                        Source = "nuget",
                        Version = "9.2.0"
                    };

                    var redisPackage = new NuGetPackage()
                    {
                        Id = "Aspire.Hosting.Redis",
                        Source = "nuget",
                        Version = "9.2.0"
                    };

                    var postgresPackage = new NuGetPackage()
                    {
                        Id = "Aspire.Hosting.PostgreSQL",
                        Source = "nuget",
                        Version = "9.2.0"
                    };

                    return (
                        0, // Exit code.
                        new NuGetPackage[] { appContainersPackage, redisPackage, postgresPackage }
                    );
                };

                runner.AddPackageAsyncCallback = (projectFilePath, packageName, packageVersion, nugetSource, noRestore, options, cancellationToken) =>
                {
                    addedPackage = packageName;
                    return 0; // Success.
                };

                return runner;
            };
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<AddCommand>();
        // Use "azureapp" (Azure AppContainers) - should find Azure.AppContainers via fuzzy search
        var result = command.Parse("add azureapp");

        var exitCode = await result.InvokeAsync().DefaultTimeout();
        Assert.Equal(0, exitCode);
        // Verify that Azure AppContainers package was found and added through fuzzy matching
        Assert.Equal("Aspire.Hosting.Azure.AppContainers", addedPackage);
    }
}
