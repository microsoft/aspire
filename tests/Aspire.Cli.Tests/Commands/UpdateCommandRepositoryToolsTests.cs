// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Aspire.Cli.Commands;
using Aspire.Cli.Npm;
using Aspire.Cli.Packaging;
using Aspire.Cli.Projects;
using Aspire.Cli.Resources;
using Aspire.Cli.Tests.Telemetry;
using Aspire.Cli.Tests.TestServices;
using Aspire.Cli.Tests.Utils;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Testing;
using Semver;
using Spectre.Console;

namespace Aspire.Cli.Tests.Commands;

public class UpdateCommandRepositoryToolsTests(ITestOutputHelper outputHelper)
{
    [Fact]
    public async Task Update_DryRunDoesNotOfferCliSelfUpdate()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var appHost = new FileInfo(Path.Combine(workspace.Path, "AppHost.csproj"));
        await File.WriteAllTextAsync(appHost.FullName, "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        var interaction = new TestInteractionService
        {
            ConfirmCallback = (_, _) => throw new InvalidOperationException("Dry runs must not prompt to update.")
        };
        var validated = false;
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            ConfigureUpdates(options, interaction);
            options.ProjectLocatorFactory = _ => new TestProjectLocator
            {
                FindAppHostProjectFilesAsyncCallback = (_, _, _, skipValidation) =>
                {
                    Assert.True(skipValidation);
                    return Task.FromResult(new List<FileInfo> { appHost });
                },
                UseOrFindAppHostProjectFileAsyncCallback = (_, _, _) => throw new InvalidOperationException("Dry runs must not validate through the locator.")
            };
            options.ProjectUpdaterFactory = _ => new TestProjectUpdater
            {
                UpdateProjectAsyncCallback = (context, _) =>
                {
                    Assert.True(context.DryRun);
                    Assert.Empty(context.AdditionalUpdateSteps);
                    validated = true;
                    return Task.FromResult(new ProjectUpdateResult { UpdatedApplied = false });
                }
            };
        });
        using var provider = services.BuildServiceProvider();

        var result = await provider.GetRequiredService<RootCommand>()
            .Parse("update --channel stable --dry-run --non-interactive").InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, result);
        Assert.True(validated);
        Assert.Empty(interaction.BooleanPromptCalls);
    }

    [Theory]
    [InlineData("tr-TR", false)]
    [InlineData("ru-RU", true)]
    public async Task Update_LocalizedRepositoryToolPlanReachesConfirmation(string cultureName, bool approve)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var directory = workspace.CreateDirectory("repo [tools]");
        var (dotnetManifest, npmManifest) = await CreateManifestsAsync(directory);
        var originalDotnet = await File.ReadAllBytesAsync(dotnetManifest);
        var originalNpm = await File.ReadAllBytesAsync(npmManifest);
        using var output = new StringWriter();
        using var errors = new StringWriter();
        using var input = new StringReader(approve ? "y" : "n");
        var console = TestHelpers.CreateConsoleEnvironment(output, errors);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            ConfigureUpdates(options);
            options.WorkingDirectory = directory;
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateInteractiveHostEnvironment();
            options.ProjectLocatorFactory = _ => new TestProjectLocator
            {
                UseOrFindAppHostProjectFileAsyncCallback = (_, _, _) =>
                    throw new ProjectLocatorException(ErrorStrings.NoProjectFileFound, ProjectLocatorFailureReason.NoProjectFileFound)
            };
        });
        services.AddSingleton(new ConsoleEnvironment(new TestAnsiConsoleWithInput(console.Out, input), console.Error, input));
        using var provider = services.BuildServiceProvider();

        var previousCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(cultureName);
            var result = await provider.GetRequiredService<RootCommand>()
                .Parse("update --channel stable").InvokeAsync().DefaultTimeout();

            var transcript = output.ToString();
            var prompt = UpdateCommandStrings.PerformUpdatesPrompt;
            Assert.NotEqual(UpdateCommandStrings.ResourceManager.GetString(nameof(UpdateCommandStrings.PerformUpdatesPrompt), CultureInfo.InvariantCulture), prompt);
            Assert.Contains(prompt, transcript);
            Assert.Equal(CliExitCodes.Success, result);
            Assert.Contains(dotnetManifest, transcript);
            Assert.Contains(npmManifest, transcript);
            Assert.Contains("13.4.0", transcript);
            Assert.Contains("13.5.4", transcript);

            if (approve)
            {
                Assert.Contains("dotnet tool restore", transcript);
                Assert.Contains("npm install", transcript);
                Assert.Equal("13.5.4", JsonNode.Parse(await File.ReadAllTextAsync(dotnetManifest))!["tools"]!["aspire.cli"]!["version"]!.GetValue<string>());
                Assert.Equal("^13.5.4", JsonNode.Parse(await File.ReadAllTextAsync(npmManifest))!["devDependencies"]![RepositoryToolUpdater.NpmPackageId]!.GetValue<string>());
            }
            else
            {
                Assert.Equal(originalDotnet, await File.ReadAllBytesAsync(dotnetManifest));
                Assert.Equal(originalNpm, await File.ReadAllBytesAsync(npmManifest));
            }
        }
        finally
        {
            CultureInfo.CurrentUICulture = previousCulture;
            outputHelper.WriteLine(output.ToString());
            outputHelper.WriteLine(errors.ToString());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Update_UpdatesBothManifestsWithoutReplacingExecutable(bool hasAppHost)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var directory = workspace.WorkspaceRoot;
        var (dotnetManifest, npmManifest) = await CreateManifestsAsync(directory);
        var appHost = new FileInfo(Path.Combine(directory.FullName, "AppHost.csproj"));
        if (hasAppHost)
        {
            await File.WriteAllTextAsync(appHost.FullName, "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        }

        var projectUpdated = false;
        var interaction = new TestInteractionService();
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            ConfigureUpdates(options, interaction);
            options.ProjectLocatorFactory = _ => new TestProjectLocator
            {
                UseOrFindAppHostProjectFileAsyncCallback = (_, _, _) => hasAppHost
                    ? Task.FromResult<FileInfo?>(appHost)
                    : throw new ProjectLocatorException(ErrorStrings.NoProjectFileFound, ProjectLocatorFailureReason.NoProjectFileFound)
            };
            options.ProjectUpdaterFactory = _ => new TestProjectUpdater
            {
                UpdateProjectAsyncCallback = async (context, cancellationToken) =>
                {
                    projectUpdated = true;
                    var packageJson = JsonNode.Parse(await File.ReadAllTextAsync(npmManifest, cancellationToken))!;
                    Assert.Equal("^13.4.0", packageJson["devDependencies"]![RepositoryToolUpdater.NpmPackageId]!.GetValue<string>());
                    await Assert.Single(context.AdditionalUpdateSteps).Callback();
                    return new ProjectUpdateResult { UpdatedApplied = true };
                }
            };
        });
        using var provider = services.BuildServiceProvider();

        var result = await provider.GetRequiredService<RootCommand>()
            .Parse("update --channel stable --yes --non-interactive").InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, result);
        Assert.Equal(hasAppHost, projectUpdated);
        Assert.Equal("13.5.4", JsonNode.Parse(await File.ReadAllTextAsync(dotnetManifest))!["tools"]!["aspire.cli"]!["version"]!.GetValue<string>());
        Assert.Equal("^13.5.4", JsonNode.Parse(await File.ReadAllTextAsync(npmManifest))!["devDependencies"]![RepositoryToolUpdater.NpmPackageId]!.GetValue<string>());
        Assert.Contains(UpdateCommandStrings.RepositoryToolsUpdated, interaction.DisplayedSuccess);
        Assert.Empty(interaction.BooleanPromptCalls);
    }

    [Theory]
    [InlineData(true, true, false, "both")]
    [InlineData(false, true, false, "both")]
    [InlineData(true, false, false, "both")]
    [InlineData(false, false, false, "both")]
    [InlineData(false, false, true, "both")]
    [InlineData(false, false, true, "dotnet")]
    [InlineData(false, false, true, "npm")]
    public async Task Update_NewerGuestSdkRequiresRestoringRepositoryToolWithoutReplacingExecutable(bool hasDownloadUrl, bool hasDownloader, bool pinsAlreadyCurrent, string manifestKind)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var (dotnetManifest, npmManifest) = await CreateManifestsAsync(workspace.WorkspaceRoot);
        if (pinsAlreadyCurrent)
        {
            var dotnet = JsonNode.Parse(await File.ReadAllTextAsync(dotnetManifest))!;
            dotnet["tools"]!["aspire.cli"]!["version"] = "99.0.0";
            await File.WriteAllTextAsync(dotnetManifest, dotnet.ToJsonString());
            var npm = JsonNode.Parse(await File.ReadAllTextAsync(npmManifest))!;
            npm["devDependencies"]![RepositoryToolUpdater.NpmPackageId] = "^99.0.0";
            await File.WriteAllTextAsync(npmManifest, npm.ToJsonString());
        }
        var dotnetGuidance = string.Format(CultureInfo.CurrentCulture, UpdateCommandStrings.RestoreRepositoryDotNetToolFormat, "dotnet tool restore");
        var npmGuidance = string.Format(CultureInfo.CurrentCulture, UpdateCommandStrings.RestoreRepositoryNpmToolFormat, "npm install");
        var expectedGuidance = new List<string>();
        if (manifestKind is "both" or "dotnet")
        {
            expectedGuidance.Add(dotnetGuidance);
        }
        else
        {
            File.Delete(dotnetManifest);
        }
        if (manifestKind is "both" or "npm")
        {
            expectedGuidance.Add(npmGuidance);
        }
        else
        {
            File.Delete(npmManifest);
        }
        var originals = new Dictionary<string, byte[]>();
        foreach (var path in new[] { dotnetManifest, npmManifest }.Where(File.Exists))
        {
            originals.Add(path, await File.ReadAllBytesAsync(path));
        }
        var appHost = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "apphost.ts"));
        await File.WriteAllTextAsync(appHost.FullName, "// test apphost");
        var projectUpdated = false;
        var interaction = new TestInteractionService();
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            ConfigureUpdates(options, interaction);
            if (!hasDownloader)
            {
                options.CliDownloaderFactory = _ => null!;
            }
            options.NpmRunnerFactory = _ => new FakeNpmRunner
            {
                ResolvePackageAsyncCallback = (_, _, _) => Task.FromResult<NpmPackageInfo?>(new() { Version = SemVersion.Parse("99.0.0") })
            };
            options.ProjectLocatorFactory = _ => new TestProjectLocator
            {
                UseOrFindAppHostProjectFileAsyncCallback = (_, _, _) => Task.FromResult<FileInfo?>(appHost)
            };
            options.AppHostProjectFactory = _ => new TestAppHostProjectFactory
            {
                CanHandleCallback = _ => true,
                LanguageId = "typescript/nodejs",
                DisplayName = "TypeScript (Node.js)",
                DetectionPatterns = ["apphost.ts"],
                UpdatePackagesAsyncCallback = (_, _) =>
                {
                    projectUpdated = true;
                    return Task.FromResult(new UpdatePackagesResult { UpdatesApplied = true });
                }
            };
            options.PackagingServiceFactory = _ => new TestPackagingService
            {
                GetChannelsAsyncCallback = _ => Task.FromResult<IEnumerable<PackageChannel>>(
                [
                    new PackageChannel(PackageChannelNames.Stable, PackageChannelQuality.Stable, [],
                        new FakeNuGetPackageCache(), new TestFeatures(), NullLogger.Instance,
                        cliDownloadBaseUrl: hasDownloadUrl ? "https://example.invalid/cli" : null, pinnedVersion: "99.0.0")
                ])
            };
        });
        using var provider = services.BuildServiceProvider();

        var result = await provider.GetRequiredService<RootCommand>()
            .Parse("update --channel stable --yes --non-interactive").InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, result);
        Assert.False(projectUpdated);
        if (pinsAlreadyCurrent)
        {
            foreach (var (path, original) in originals)
            {
                Assert.Equal(original, await File.ReadAllBytesAsync(path));
            }
            Assert.Empty(interaction.DisplayedSuccess);
        }
        else
        {
            Assert.Equal("99.0.0", JsonNode.Parse(await File.ReadAllTextAsync(dotnetManifest))!["tools"]!["aspire.cli"]!["version"]!.GetValue<string>());
            Assert.Equal("^99.0.0", JsonNode.Parse(await File.ReadAllTextAsync(npmManifest))!["devDependencies"]![RepositoryToolUpdater.NpmPackageId]!.GetValue<string>());
            Assert.Equal(UpdateCommandStrings.RepositoryToolsUpdated, Assert.Single(interaction.DisplayedSuccess));
        }
        Assert.Equal(expectedGuidance, interaction.DisplayedMessages
            .Where(message => message.Message == dotnetGuidance || message.Message == npmGuidance)
            .Select(message => message.Message));
        Assert.Contains(interaction.DisplayedMessages, message => message.Message == UpdateCommandStrings.ProjectUpdateSkippedAfterCliUpdateMessage);
        Assert.Empty(interaction.BooleanPromptCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Update_UnsupportedProjectsAreNotTreatedAsMissingAppHost(bool hasRepositoryTools)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var originals = new Dictionary<string, byte[]>();
        if (hasRepositoryTools)
        {
            var (dotnetManifest, npmManifest) = await CreateManifestsAsync(workspace.WorkspaceRoot);
            originals.Add(dotnetManifest, await File.ReadAllBytesAsync(dotnetManifest));
            originals.Add(npmManifest, await File.ReadAllBytesAsync(npmManifest));
        }
        var interaction = new TestInteractionService();
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            ConfigureUpdates(options, interaction);
            options.ProjectLocatorFactory = _ => new TestProjectLocator
            {
                UseOrFindAppHostProjectFileAsyncCallback = (_, _, _) =>
                    throw new ProjectLocatorException(ErrorStrings.NoProjectFileFound, ProjectLocatorFailureReason.UnsupportedProjects)
            };
        });
        using var provider = services.BuildServiceProvider();

        var result = await provider.GetRequiredService<RootCommand>()
            .Parse("update --channel stable --yes --non-interactive").InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.SdkNotInstalled, result);
        Assert.Contains(InteractionServiceStrings.NoSupportedAppHostsFound, interaction.DisplayedErrors);
        Assert.Empty(interaction.BooleanPromptCalls);
        Assert.Empty(interaction.DisplayedSuccess);
        foreach (var (path, original) in originals)
        {
            Assert.Equal(original, await File.ReadAllBytesAsync(path));
        }
    }

    [Fact]
    public async Task Update_DecliningGuestRepositoryToolUpdateContinuesProjectUpdateWithoutChangingPins()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var (dotnetManifest, npmManifest) = await CreateManifestsAsync(workspace.WorkspaceRoot);
        var originalDotnet = await File.ReadAllBytesAsync(dotnetManifest);
        var originalNpm = await File.ReadAllBytesAsync(npmManifest);
        var appHost = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "apphost.ts"));
        await File.WriteAllTextAsync(appHost.FullName, "// test apphost");
        var confirmations = 0;
        var interaction = new TestInteractionService
        {
            ConfirmCallback = (prompt, _) =>
            {
                Assert.Equal(UpdateCommandStrings.PerformUpdatesPrompt, prompt);
                return ++confirmations > 1;
            }
        };
        var projectUpdated = false;
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            ConfigureUpdates(options, interaction);
            options.ProjectLocatorFactory = _ => new TestProjectLocator
            {
                UseOrFindAppHostProjectFileAsyncCallback = (_, _, _) => Task.FromResult<FileInfo?>(appHost)
            };
            options.AppHostProjectFactory = _ => new TestAppHostProjectFactory
            {
                CanHandleCallback = _ => true,
                LanguageId = "typescript/nodejs",
                DisplayName = "TypeScript (Node.js)",
                DetectionPatterns = ["apphost.ts"],
                UpdatePackagesAsyncCallback = async (context, cancellationToken) =>
                {
                    Assert.Empty(context.AdditionalUpdateSteps);
                    projectUpdated = await interaction.PromptConfirmAsync(
                        UpdateCommandStrings.PerformUpdatesPrompt, context.ConfirmBinding, cancellationToken: cancellationToken);
                    return new UpdatePackagesResult { UpdatesApplied = projectUpdated };
                }
            };
            options.PackagingServiceFactory = _ => new TestPackagingService
            {
                GetChannelsAsyncCallback = _ => Task.FromResult<IEnumerable<PackageChannel>>(
                [
                    new PackageChannel(PackageChannelNames.Stable, PackageChannelQuality.Stable, [],
                        new FakeNuGetPackageCache(), new TestFeatures(), NullLogger.Instance,
                        cliDownloadBaseUrl: "https://example.invalid/cli", pinnedVersion: "99.0.0")
                ])
            };
        });
        using var provider = services.BuildServiceProvider();

        var result = await provider.GetRequiredService<RootCommand>()
            .Parse("update --channel stable").InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, result);
        Assert.True(projectUpdated);
        Assert.Equal(2, confirmations);
        Assert.Equal(originalDotnet, await File.ReadAllBytesAsync(dotnetManifest));
        Assert.Equal(originalNpm, await File.ReadAllBytesAsync(npmManifest));
        Assert.Empty(interaction.DisplayedSuccess);
    }

    [Fact]
    public async Task Update_ExplicitAppHostOnlyUpdatesItsRepository()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var (cwdManifest, _) = await CreateManifestsAsync(workspace.WorkspaceRoot);
        var originalCwdManifest = await File.ReadAllTextAsync(cwdManifest);
        var selectedDirectory = Directory.CreateDirectory(Path.Combine(workspace.WorkspaceRoot.FullName, "selected"));
        var (selectedManifest, _) = await CreateManifestsAsync(selectedDirectory);
        var appHost = Path.Combine(selectedDirectory.FullName, "AppHost.csproj");
        await File.WriteAllTextAsync(appHost, "<Project Sdk=\"Microsoft.NET.Sdk\" />");

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            ConfigureUpdates(options, new TestInteractionService());
            options.ProjectLocatorFactory = _ => new TestProjectLocator
            {
                UseOrFindAppHostProjectFileAsyncCallback = (file, _, _) => Task.FromResult(file)
            };
            options.ProjectUpdaterFactory = _ => new TestProjectUpdater
            {
                UpdateProjectAsyncCallback = async (context, _) =>
                {
                    await Assert.Single(context.AdditionalUpdateSteps).Callback();
                    return new ProjectUpdateResult { UpdatedApplied = true };
                }
            };
        });
        using var provider = services.BuildServiceProvider();

        var result = await provider.GetRequiredService<RootCommand>()
            .Parse(["update", "--apphost", appHost, "--channel", "stable", "--yes", "--non-interactive"])
            .InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, result);
        Assert.Equal(originalCwdManifest, await File.ReadAllTextAsync(cwdManifest));
        Assert.Equal("13.5.4", JsonNode.Parse(await File.ReadAllTextAsync(selectedManifest))!["tools"]!["aspire.cli"]!["version"]!.GetValue<string>());
    }

    [Fact]
    public async Task Update_SelfDoesNotReadOrChangeRepositoryManifests()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var (dotnetManifest, npmManifest) = await CreateManifestsAsync(workspace.WorkspaceRoot);
        await File.WriteAllTextAsync(npmManifest, "invalid JSON");
        var originalDotNetManifest = await File.ReadAllTextAsync(dotnetManifest);

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            ConfigureUpdates(options, new TestInteractionService());
            options.ProcessPathProviderFactory = _ => new TestProcessPathProvider("/home/test/.dotnet/tools/aspire");
        });
        using var provider = services.BuildServiceProvider();

        var result = await provider.GetRequiredService<RootCommand>()
            .Parse("update --self --yes --non-interactive").InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, result);
        Assert.Equal(originalDotNetManifest, await File.ReadAllTextAsync(dotnetManifest));
        Assert.Equal("invalid JSON", await File.ReadAllTextAsync(npmManifest));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Update_ResolutionFailureDoesNotChangeEitherManifest(bool hasAppHost)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var (dotnetManifest, npmManifest) = await CreateManifestsAsync(workspace.WorkspaceRoot);
        var originalDotNetManifest = await File.ReadAllTextAsync(dotnetManifest);
        var originalNpmManifest = await File.ReadAllTextAsync(npmManifest);
        var appHost = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "AppHost.csproj"));
        if (hasAppHost)
        {
            await File.WriteAllTextAsync(appHost.FullName, "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        }
        var interaction = new TestInteractionService();

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            ConfigureUpdates(options, interaction);
            options.NpmRunnerFactory = _ => new FakeNpmRunner();
            options.ProjectLocatorFactory = _ => new TestProjectLocator
            {
                UseOrFindAppHostProjectFileAsyncCallback = (_, _, _) => Task.FromResult(hasAppHost ? appHost : null)
            };
            options.ProjectUpdaterFactory = _ => new TestProjectUpdater
            {
                UpdateProjectAsyncCallback = (_, _) => throw new InvalidOperationException("Project updates must not run if tool version resolution fails.")
            };
        });
        using var provider = services.BuildServiceProvider();

        var result = await provider.GetRequiredService<RootCommand>()
            .Parse("update --channel stable --yes --non-interactive").InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.FailedToUpgradeProject, result);
        Assert.Equal(originalDotNetManifest, await File.ReadAllTextAsync(dotnetManifest));
        Assert.Equal(originalNpmManifest, await File.ReadAllTextAsync(npmManifest));
        Assert.Contains(interaction.DisplayedErrors, message => message.Contains("@microsoft/aspire-cli@latest", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Update_ChannelWithoutCliPackageNamesManifestAndChannelAndLeavesPinUnchanged()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var directory = workspace.WorkspaceRoot;
        Directory.CreateDirectory(Path.Combine(directory.FullName, ".git"));
        var config = Directory.CreateDirectory(Path.Combine(directory.FullName, ".config"));
        var manifest = Path.Combine(config.FullName, "dotnet-tools.json");
        await File.WriteAllTextAsync(manifest, """
            {
              "version": 1,
              "isRoot": true,
              "tools": {
                "aspire.cli": { "version": "13.4.0", "commands": ["aspire"], "rollForward": true }
              }
            }
            """);
        var originalManifest = await File.ReadAllBytesAsync(manifest);

        var selectedChannelQueried = false;
        var stableChannelLookups = 0;
        var interaction = new TestInteractionService();
        var telemetrySink = new TestSink();
        var commandLogSink = new TestSink();
        using var commandLoggerFactory = new TestLoggerFactory(commandLogSink, enabled: true);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            ConfigureUpdates(options, interaction);
            options.TelemetryFactory = _ => TestTelemetryHelper.CreateInitializedTelemetry(telemetrySink);
            options.ProjectLocatorFactory = _ => new TestProjectLocator
            {
                UseOrFindAppHostProjectFileAsyncCallback = (_, _, _) =>
                    throw new ProjectLocatorException(ErrorStrings.NoProjectFileFound, ProjectLocatorFailureReason.NoProjectFileFound)
            };
            // A stable version is available so the test catches a fallback after the selected lookup fails.
            options.PackagingServiceFactory = _ => new TestPackagingService
            {
                GetChannelsAsyncCallback = _ => Task.FromResult<IEnumerable<PackageChannel>>(
                [
                    new PackageChannel("repro-empty", PackageChannelQuality.Both,
                        [new PackageMapping("Aspire*", "https://example.invalid/empty/v3/index.json")],
                        new FakeNuGetPackageCache
                        {
                            GetPackagesAsyncCallback = (_, _, _, _, _, _, _) =>
                            {
                                selectedChannelQueried = true;
                                return Task.FromResult<IEnumerable<Aspire.Shared.NuGetPackageCli>>([]);
                            }
                        }, new TestFeatures(), NullLogger.Instance),
                    new PackageChannel(PackageChannelNames.Stable, PackageChannelQuality.Stable,
                        [new PackageMapping("Aspire*", "https://api.nuget.org/v3/index.json")],
                        new FakeNuGetPackageCache
                        {
                            GetPackagesAsyncCallback = (_, packageId, _, _, _, _, _) =>
                            {
                                stableChannelLookups++;
                                return Task.FromResult<IEnumerable<Aspire.Shared.NuGetPackageCli>>(
                                    [new() { Id = packageId, Version = "13.5.4", Source = "https://api.nuget.org/v3/index.json" }]);
                            }
                        }, new TestFeatures(), NullLogger.Instance)
                ])
            };
        });
        services.Replace(ServiceDescriptor.Singleton<ILogger<UpdateCommand>>(
            new TestLogger<UpdateCommand>(commandLoggerFactory)));
        using var provider = services.BuildServiceProvider();

        var result = await provider.GetRequiredService<RootCommand>()
            .Parse("update --channel repro-empty --yes --non-interactive").InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.FailedToUpgradeProject, result);
        Assert.True(selectedChannelQueried);
        Assert.Equal(0, stableChannelLookups);
        Assert.Equal(originalManifest, await File.ReadAllBytesAsync(manifest));
        var error = Assert.Single(interaction.DisplayedErrors);
        Assert.Contains($"tool manifest '{Markup.Escape(manifest)}'", error);
        Assert.Contains("channel 'repro-empty'", error);
        Assert.Empty(interaction.DisplayedSuccess);
        Assert.Contains(commandLogSink.Writes, write =>
            write.LogLevel == LogLevel.Error && write.Message?.Contains("channel 'repro-empty'", StringComparison.Ordinal) == true);
        Assert.Empty(TestTelemetryHelper.GetRecordedErrors(telemetrySink));
    }

    [Theory]
    [InlineData(true, true, true, 0, false)]
    [InlineData(true, true, true, 1, true)]
    [InlineData(true, false, true, 0, false)]
    [InlineData(true, false, true, 1, true)]
    [InlineData(true, true, false, 0, false)]
    [InlineData(true, false, false, 0, false)]
    [InlineData(false, true, true, 0, false)]
    [InlineData(false, false, true, 0, false)]
    [InlineData(true, true, true, 0, true)]
    [InlineData(true, false, true, 0, true)]
    [InlineData(false, true, false, 0, true)]
    public async Task Update_ChannelUpdatesToolsOnlyInApplyMode(
        bool confirmUpdates, bool projectNeedsUpdates, bool confirmConfiguration, int restoreExitCode, bool dryRun)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var directory = workspace.WorkspaceRoot;
        var (dotnetManifest, npmManifest) = await CreateManifestsAsync(directory);
        const string targetVersion = "13.6.0-pr.20295.test";
        const string targetSource = "https://example.invalid/daily/v3/index.json";
        var projectVersion = projectNeedsUpdates ? "13.4.0" : targetVersion;
        var appHostDirectory = workspace.CreateDirectory(Path.Combine("src", "AppHost"));
        var appHost = new FileInfo(Path.Combine(appHostDirectory.FullName, "AppHost.csproj"));
        await File.WriteAllTextAsync(appHost.FullName, $"""
            <Project Sdk="Aspire.AppHost.Sdk/{projectVersion}">
              <ItemGroup>
                <PackageReference Include="Aspire.Hosting.Redis" />
              </ItemGroup>
            </Project>
            """);
        var packagesPath = Path.Combine(directory.FullName, "Directory.Packages.props");
        await File.WriteAllTextAsync(packagesPath, $"""
            <Project>
              <PropertyGroup>
                <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
              </PropertyGroup>
              <ItemGroup>
                <PackageVersion Include="Aspire.Hosting.Redis" Version="{projectVersion}" />
                <PackageVersion Include="Unrelated.Package" Version="1.0.0" />
              </ItemGroup>
            </Project>
            """);
        var configPath = Path.Combine(directory.FullName, "aspire.config.json");
        await File.WriteAllTextAsync(configPath, $$"""
            {
              "appHost": { "path": "src/AppHost/AppHost.csproj" },
              "channel": "{{(projectNeedsUpdates ? "stable" : "daily")}}",
              "sdk": { "version": "{{projectVersion}}" }
            }
            """);
        var nugetPath = Path.Combine(directory.FullName, "NuGet.config");
        await File.WriteAllTextAsync(nugetPath, """
            <configuration>
              <packageSources>
                <clear />
                <add key="Existing" value="https://example.invalid/existing/v3/index.json" />
              </packageSources>
              <packageSourceMapping>
                <clear />
                <packageSource key="Existing">
                  <package pattern="*" />
                </packageSource>
              </packageSourceMapping>
            </configuration>
            """);
        var lockPath = Path.Combine(directory.FullName, "package-lock.json");
        await File.WriteAllTextAsync(lockPath, """{"lockfileVersion":3}""");
        var originals = new Dictionary<string, byte[]>();
        foreach (var path in new[] { dotnetManifest, npmManifest, appHost.FullName, packagesPath, configPath, nugetPath, lockPath })
        {
            originals.Add(path, await File.ReadAllBytesAsync(path));
        }

        var restoreCalls = 0;
        var interaction = new TestInteractionService();
        interaction.ConfirmCallback = (prompt, _) =>
        {
            AssertFilesUnchanged([.. originals.Keys]);
            if (prompt != UpdateCommandStrings.PerformUpdatesPrompt)
            {
                Assert.Equal(UpdateCommandStrings.ApplyChangesToNuGetConfig, prompt);
                return confirmConfiguration;
            }

            Assert.Contains(interaction.DisplayedMessages, message =>
                message.Message.Contains(RepositoryToolUpdater.DotNetPackageId, StringComparison.Ordinal) &&
                message.Message.Contains(RepositoryToolUpdater.NpmPackageId, StringComparison.Ordinal));
            if (projectNeedsUpdates)
            {
                Assert.Contains(interaction.DisplayedMessages, message => message.Message.Contains("Aspire.Hosting.Redis", StringComparison.Ordinal));
                Assert.Contains(interaction.DisplayedMessages, message => message.Message.Contains("aspire.config.json#sdk.version", StringComparison.Ordinal));
            }
            return confirmUpdates;
        };
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            ConfigureUpdates(options, interaction);
            options.NuGetClientFactory = _ => new FakeNuGetClient
            {
                GetSettingsCallback = NuGetTestHelper.CreateClient().GetSettings
            };
            options.ProjectLocatorFactory = _ => new TestProjectLocator
            {
                GetAppHostFromSettingsAsyncCallback = _ => Task.FromResult<FileInfo?>(appHost),
                UseOrFindAppHostProjectFileAsyncCallback = (_, _, _) => Task.FromResult<FileInfo?>(appHost)
            };
            options.PackagingServiceFactory = _ => new TestPackagingService
            {
                GetChannelsAsyncCallback = _ => Task.FromResult<IEnumerable<PackageChannel>>(
                [
                    new PackageChannel(PackageChannelNames.Daily, PackageChannelQuality.Both,
                        [new PackageMapping("Aspire*", targetSource)],
                        new FakeNuGetPackageCache(), new TestFeatures(), NullLogger.Instance,
                        pinnedVersion: targetVersion)
                ])
            };
            options.NpmRunnerFactory = _ => new FakeNpmRunner
            {
                ResolvePackageAsyncCallback = (_, _, _) => Task.FromResult<NpmPackageInfo?>(new() { Version = SemVersion.Parse(targetVersion) })
            };
            options.DotNetCliRunnerFactory = _ => new TestDotNetCliRunner
            {
                GetProjectItemsAndPropertiesAsyncCallback = (_, _, _, _, _) => (0, JsonDocument.Parse($$"""
                    {
                      "Properties": {
                        "AspireHostingSDKVersion": "{{projectVersion}}",
                        "ManagePackageVersionsCentrally": "true"
                      },
                      "Items": {
                        "PackageReference": [{ "Identity": "Aspire.Hosting.Redis", "Version": "{{projectVersion}}" }]
                      }
                    }
                    """)),
                GetNuGetConfigPathsAsyncCallback = (_, _, _) => (0, [nugetPath]),
                RestoreAsyncCallback = (file, options, _) =>
                {
                    restoreCalls++;
                    Assert.Equal(appHost.FullName, file.FullName);
                    AssertProjectPackagesUpdated();
                    AssertFilesUnchanged(dotnetManifest, npmManifest, configPath, nugetPath, lockPath);
                    Assert.NotNull(options.NuGetRestoreTargetsFile);
                    Assert.Equal([targetSource], NuGetTestHelper.GetEligiblePackageSources(
                        options.NuGetRestoreTargetsFile.DirectoryName!, "Aspire.AppHost.Sdk"));
                    Assert.Equal([targetSource], NuGetTestHelper.GetEligiblePackageSources(
                        options.NuGetRestoreTargetsFile.DirectoryName!, "Aspire.Hosting.Redis"));
                    return restoreExitCode;
                }
            };
        });
        using var provider = services.BuildServiceProvider();

        // The real multi-file update transaction needs headroom for filesystem contention in full-suite runs.
        var result = await provider.GetRequiredService<RootCommand>()
            .Parse(dryRun ? "update --channel daily --dry-run --non-interactive" : "update --channel daily")
            .InvokeAsync().DefaultTimeout(TestConstants.LongTimeoutDuration);

        var updatesApplied = !dryRun && confirmUpdates && confirmConfiguration;
        Assert.Equal(dryRun && restoreExitCode != 0 ? CliExitCodes.FailedToUpgradeProject : CliExitCodes.Success, result);
        Assert.Equal(dryRun ? 0 : confirmUpdates ? 2 : 1, interaction.BooleanPromptCalls.Count);
        Assert.Equal(dryRun ? 1 : 0, restoreCalls);
        if (updatesApplied)
        {
            AssertProjectPackagesUpdated();
            Assert.Equal(targetVersion, JsonNode.Parse(await File.ReadAllTextAsync(dotnetManifest))!["tools"]!["aspire.cli"]!["version"]!.GetValue<string>());
            Assert.Equal("^" + targetVersion, JsonNode.Parse(await File.ReadAllTextAsync(npmManifest))!["devDependencies"]![RepositoryToolUpdater.NpmPackageId]!.GetValue<string>());
            var config = JsonNode.Parse(await File.ReadAllTextAsync(configPath))!;
            Assert.Equal(targetVersion, config["sdk"]!["version"]!.GetValue<string>());
            Assert.Equal("daily", config["channel"]!.GetValue<string>());
            Assert.Equal([targetSource], NuGetTestHelper.GetEligiblePackageSources(directory.FullName, "Aspire.AppHost.Sdk"));
            Assert.Equal([targetSource], NuGetTestHelper.GetEligiblePackageSources(directory.FullName, "Aspire.Hosting.Redis"));
            Assert.Equal(["https://example.invalid/existing/v3/index.json"], NuGetTestHelper.GetEligiblePackageSources(directory.FullName, "Unrelated.Package"));
            Assert.Contains(UpdateCommandStrings.RepositoryToolsUpdated, interaction.DisplayedSuccess);
        }
        else
        {
            AssertFilesUnchanged([.. originals.Keys]);
            Assert.Equal(dryRun && restoreExitCode == 0 ? [UpdateCommandStrings.DryRunSuccessful] : Array.Empty<string>(),
                interaction.DisplayedSuccess);
        }
        Assert.Equal(originals[lockPath], await File.ReadAllBytesAsync(lockPath));

        void AssertFilesUnchanged(params string[] paths)
        {
            foreach (var path in paths)
            {
                Assert.Equal(originals[path], File.ReadAllBytes(path));
            }
        }

        void AssertProjectPackagesUpdated()
        {
            Assert.Equal("Aspire.AppHost.Sdk/" + targetVersion, XDocument.Load(appHost.FullName).Root!.Attribute("Sdk")!.Value);
            var packages = XDocument.Load(packagesPath).Descendants("PackageVersion").ToArray();
            Assert.Equal(targetVersion, packages.Single(package => package.Attribute("Include")!.Value == "Aspire.Hosting.Redis").Attribute("Version")!.Value);
            Assert.Equal("1.0.0", packages.Single(package => package.Attribute("Include")!.Value == "Unrelated.Package").Attribute("Version")!.Value);
        }
    }

    private static void ConfigureUpdates(CliServiceCollectionTestOptions options, TestInteractionService interaction)
    {
        options.InteractionServiceFactory = _ => interaction;
        ConfigureUpdates(options);
    }

    private static void ConfigureUpdates(CliServiceCollectionTestOptions options)
    {
        options.PackagingServiceFactory = _ => new TestPackagingService
        {
            GetChannelsAsyncCallback = _ => Task.FromResult<IEnumerable<PackageChannel>>(
            [
                new PackageChannel(PackageChannelNames.Stable, PackageChannelQuality.Stable,
                    [new PackageMapping("Aspire*", "https://api.nuget.org/v3/index.json")],
                    new FakeNuGetPackageCache
                    {
                        GetPackagesAsyncCallback = (_, packageId, _, _, _, _, _) =>
                            Task.FromResult<IEnumerable<Aspire.Shared.NuGetPackageCli>>(
                            [
                                new() { Id = packageId, Version = "13.5.4", Source = "https://api.nuget.org/v3/index.json" }
                            ])
                    }, new TestFeatures(), NullLogger.Instance, cliDownloadBaseUrl: "https://example.invalid/cli")
            ])
        };
        options.NpmRunnerFactory = _ => new FakeNpmRunner
        {
            ResolvePackageAsyncCallback = (_, _, _) => Task.FromResult<NpmPackageInfo?>(new() { Version = SemVersion.Parse("13.5.4") })
        };
        options.CliDownloaderFactory = sp => new TestCliDownloader(sp.GetRequiredService<CliExecutionContext>().WorkingDirectory)
        {
            DownloadLatestCliAsyncCallback = (_, _) => throw new InvalidOperationException("Repository updates must not replace the CLI executable.")
        };
        options.CliUpdateNotifierFactory = _ => new TestCliUpdateNotifier { IsUpdateAvailableCallback = () => true };
    }

    private static async Task<(string DotnetManifest, string NpmManifest)> CreateManifestsAsync(DirectoryInfo directory)
    {
        Directory.CreateDirectory(Path.Combine(directory.FullName, ".git"));
        var config = Directory.CreateDirectory(Path.Combine(directory.FullName, ".config"));
        var dotnetManifest = Path.Combine(config.FullName, "dotnet-tools.json");
        await File.WriteAllTextAsync(dotnetManifest, """
            {
              "version": 1,
              "isRoot": true,
              "tools": {
                "aspire.cli": { "version": "13.4.0", "commands": ["aspire"], "rollForward": true }
              }
            }
            """);
        var npmManifest = Path.Combine(directory.FullName, "package.json");
        await File.WriteAllTextAsync(npmManifest, """
            {
              "name": "test-app",
              "devDependencies": { "@microsoft/aspire-cli": "^13.4.0" }
            }
            """);
        return (dotnetManifest, npmManifest);
    }
}
