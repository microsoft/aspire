// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Runtime.CompilerServices;
using System.Text;
using Aspire.Cli.Backchannel;
using Aspire.Cli.Commands;
using Aspire.Cli.Interaction;
using Aspire.Cli.Projects;
using Aspire.Cli.Resources;
using Aspire.Cli.Secrets;
using Aspire.Cli.Telemetry;
using Aspire.Cli.Tests.Telemetry;
using Aspire.Cli.Tests.Utils;
using Aspire.Cli.Tests.TestServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Aspire.Cli.Utils;
using Aspire.Hosting;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using Spectre.Console;
using StreamJsonRpc;

namespace Aspire.Cli.Tests.Commands;

public class DeployCommandTests(ITestOutputHelper outputHelper)
{
    [Fact]
    public async Task DeployCommandWithHelpArgumentReturnsZero()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("deploy --help");

        var exitCode = await result.InvokeAsync().DefaultTimeout();
        Assert.Equal(0, exitCode);
    }

    [Fact]
    public async Task DeployCommandInExtensionForwardsResolvedAspireHome()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var expectedAspireHome = Path.Combine(workspace.WorkspaceRoot.FullName, ".home", ".aspire");
        DebugSessionOptions? capturedOptions = null;

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.ProjectLocatorFactory = _ => new TestProjectLocator();
            options.ExtensionBackchannelFactory = _ => new TestExtensionBackchannel();
            options.InteractionServiceFactory = sp =>
            {
                var interactionService = new TestExtensionInteractionService(sp);
                interactionService.StartDebugSessionCallback = (_, _, _, debugSessionOptions) =>
                {
                    capturedOptions = debugSessionOptions;
                };
                return interactionService;
            };
        });
        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<RootCommand>();

        var result = command.Parse("deploy");
        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(0, exitCode);
        Assert.NotNull(capturedOptions);
        Assert.Equal(
            new Dictionary<string, string>
            {
                [KnownConfigNames.AspireHome] = expectedAspireHome
            },
            capturedOptions.EnvironmentVariables);
    }

    [Fact]
    public async Task DeployCommandInExtensionForwardsClearCacheConsentArguments()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        DebugSessionOptions? capturedOptions = null;

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.ProjectLocatorFactory = _ => new TestProjectLocator();
            options.ExtensionBackchannelFactory = _ => new TestExtensionBackchannel();
            options.InteractionServiceFactory = sp =>
            {
                var interactionService = new TestExtensionInteractionService(sp);
                interactionService.StartDebugSessionCallback = (_, _, _, debugSessionOptions) =>
                {
                    capturedOptions = debugSessionOptions;
                };
                return interactionService;
            };
        });
        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<RootCommand>();

        var result = command.Parse("deploy --environment Staging --output-path output --clear-cache --yes -- --yes");
        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.NotNull(capturedOptions);
        var args = Assert.IsType<string[]>(capturedOptions.Args);
        Assert.Equal(
            [
                "--environment", "Staging", "--clear-cache", "--yes",
                "--output-path", Path.GetFullPath("output", workspace.WorkspaceRoot.FullName),
                "--", "--yes"
            ],
            args);
    }

    [Fact]
    public async Task DeployCommandInExtensionDoesNotDelegateWhenNonInteractive()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var appHostFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "AppHost.csproj"));
        await File.WriteAllTextAsync(appHostFile.FullName, "<Project />");
        DebugSessionOptions? capturedOptions = null;
        var buildInvoked = false;

        var projectLocator = new TestProjectLocator
        {
            UseOrFindAppHostProjectFileWithBehaviorAsyncCallback = (passedProjectFile, behavior, _, _) =>
            {
                Assert.Equal(MultipleAppHostProjectsFoundBehavior.Throw, behavior);
                var selectedProjectFile = passedProjectFile ?? appHostFile;
                return Task.FromResult(new AppHostProjectSearchResult(selectedProjectFile, [selectedProjectFile]));
            }
        };
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.ProjectLocatorFactory = _ => projectLocator;
            options.ExtensionBackchannelFactory = _ => new TestExtensionBackchannel();
            options.InteractionServiceFactory = sp =>
            {
                var interactionService = new TestExtensionInteractionService(sp);
                interactionService.StartDebugSessionCallback = (_, _, _, debugSessionOptions) =>
                {
                    capturedOptions = debugSessionOptions;
                };
                return interactionService;
            };
            options.DotNetCliRunnerFactory = _ => new TestDotNetCliRunner
            {
                BuildAsyncCallback = (_, _, _, _) =>
                {
                    buildInvoked = true;
                    return 1;
                }
            };
        });
        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<RootCommand>();

        var result = command.Parse($"deploy --non-interactive --apphost \"{appHostFile.FullName}\"");
        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Null(capturedOptions);
        Assert.True(buildInvoked);
        Assert.NotEqual(CliExitCodes.Success, exitCode);
    }

    [Theory]
    [InlineData("deploy", "deploy", null, false, "default-discovery")]
    [InlineData("deploy", "deploy", null, true, "explicit-cli")]
    [InlineData("publish", "publish", null, false, "default-discovery")]
    [InlineData("publish", "publish", null, true, "explicit-cli")]
    [InlineData("do", "do deploy", "deploy", false, "default-discovery")]
    [InlineData("do", "do deploy", "deploy", true, "explicit-cli")]
    public async Task PipelineCommands_WhenDelegatingToExtension_CarryAppHostSelectionOrigin(
        string commandName,
        string commandText,
        string? expectedCommandArg,
        bool explicitAppHost,
        string expectedOrigin)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var appHostFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "AppHost.csproj"));
        await File.WriteAllTextAsync(appHostFile.FullName, "<Project />");
        var expectedAspireHome = Path.Combine(workspace.WorkspaceRoot.FullName, ".home", ".aspire");

        string? workingDirectory = null;
        string? projectFile = null;
        bool? debug = null;
        DebugSessionOptions? capturedOptions = null;

        var projectLocator = new TestProjectLocator
        {
            UseOrFindAppHostProjectFileWithBehaviorAsyncCallback = (passedProjectFile, _, _, _) =>
            {
                var selectedProjectFile = passedProjectFile ?? appHostFile;
                return Task.FromResult(new AppHostProjectSearchResult(selectedProjectFile, [selectedProjectFile]));
            }
        };
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.ProjectLocatorFactory = _ => projectLocator;
            options.ExtensionBackchannelFactory = _ => new TestExtensionBackchannel();
            options.InteractionServiceFactory = sp =>
            {
                var interactionService = new TestExtensionInteractionService(sp);
                interactionService.StartDebugSessionCallback = (capturedWorkingDirectory, capturedProjectFile, capturedDebug, debugSessionOptions) =>
                {
                    workingDirectory = capturedWorkingDirectory;
                    projectFile = capturedProjectFile;
                    debug = capturedDebug;
                    capturedOptions = debugSessionOptions;
                };
                return interactionService;
            };
        });
        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<RootCommand>();
        var invocation = explicitAppHost ? $"{commandText} --apphost \"{appHostFile.FullName}\"" : commandText;

        var result = command.Parse(invocation);
        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Equal(workspace.WorkspaceRoot.FullName, workingDirectory);
        Assert.Equal(appHostFile.FullName, projectFile);
        Assert.True(debug);
        Assert.NotNull(capturedOptions);
        Assert.Equal(commandName, capturedOptions.Command);
        if (expectedCommandArg is null)
        {
            Assert.Null(capturedOptions.Args);
        }
        else
        {
            Assert.NotNull(capturedOptions.Args);
            Assert.Equal([expectedCommandArg], capturedOptions.Args);
        }
        Assert.Equal(
            new Dictionary<string, string>
            {
                [KnownConfigNames.AspireHome] = expectedAspireHome
            },
            capturedOptions.EnvironmentVariables);
        Assert.Equal(expectedOrigin, capturedOptions.AppHostSelectionOrigin);
    }

    [Fact]
    public async Task DeployCommandFailsWithInvalidProjectFile()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        // Arrange
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.DotNetCliRunnerFactory = (sp) =>
            {
                var runner = new TestDotNetCliRunner
                {
                    GetAppHostInformationAsyncCallback = (projectFile, options, cancellationToken) =>
                    {
                        return (1, false, null); // Simulate failure to retrieve app host information
                    }
                };
                return runner;
            };
        });

        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<RootCommand>();

        // Act
        var result = command.Parse("deploy --apphost invalid.csproj");
        var exitCode = await result.InvokeAsync().DefaultTimeout();

        // Assert
        Assert.Equal(CliExitCodes.FailedToFindProject, exitCode); // Ensure the command fails
    }

    [Fact]
    public async Task DeployCommandFailsWhenAppHostIsNotCompatible()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        // Arrange
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.ProjectLocatorFactory = (sp) => new TestProjectLocator();

            options.DotNetCliRunnerFactory = (sp) =>
            {
                var runner = new TestDotNetCliRunner
                {
                    GetAppHostInformationAsyncCallback = (projectFile, options, cancellationToken) =>
                    {
                        return (0, false, "9.0.0"); // Simulate an incompatible app host
                    }
                };
                return runner;
            };
        });

        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<RootCommand>();

        // Act
        var result = command.Parse("deploy --apphost valid.csproj");
        var exitCode = await result.InvokeAsync().DefaultTimeout();

        // Assert
        Assert.Equal(CliExitCodes.AppHostIncompatible, exitCode); // Ensure the command fails
    }

    [Fact]
    public async Task DeployCommandRequiresExplicitConsentForOlderAppHostWhenNonInteractive()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var appHostFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "AppHost.csproj"));
        await File.WriteAllTextAsync(appHostFile.FullName, "<Project />");
        var buildInvoked = false;

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.ProjectLocatorFactory = _ => new TestProjectLocator
            {
                UseOrFindAppHostProjectFileWithBehaviorAsyncCallback = (passedProjectFile, _, _, _) =>
                {
                    var selectedProjectFile = passedProjectFile ?? appHostFile;
                    return Task.FromResult(new AppHostProjectSearchResult(selectedProjectFile, [selectedProjectFile]));
                }
            };
            options.DotNetCliRunnerFactory = _ => new TestDotNetCliRunner
            {
                GetAppHostInformationAsyncCallback = (_, _, _) => (0, true, "0.0.0"),
                BuildAsyncCallback = (_, _, _, _) =>
                {
                    buildInvoked = true;
                    return 0;
                }
            };
        });

        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse($"deploy --clear-cache --non-interactive --apphost \"{appHostFile.FullName}\"");
        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.AppHostIncompatible, exitCode);
        Assert.False(buildInvoked);
    }

    [Fact]
    public async Task DeployCommandDoesNotRequireClearCacheCapabilityWhenListingSteps()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var appHostFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "AppHost.csproj"));
        await File.WriteAllTextAsync(appHostFile.FullName, "<Project />");
        var buildInvoked = false;

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.ProjectLocatorFactory = _ => new TestProjectLocator
            {
                UseOrFindAppHostProjectFileWithBehaviorAsyncCallback = (passedProjectFile, _, _, _) =>
                {
                    var selectedProjectFile = passedProjectFile ?? appHostFile;
                    return Task.FromResult(new AppHostProjectSearchResult(selectedProjectFile, [selectedProjectFile]));
                }
            };
            options.DotNetCliRunnerFactory = _ => new TestDotNetCliRunner
            {
                GetAppHostInformationAsyncCallback = (_, _, _) => (0, true, "17.0.0"),
                BuildAsyncCallback = (_, _, _, _) =>
                {
                    buildInvoked = true;
                    return 1;
                }
            };
        });

        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse($"deploy --clear-cache --non-interactive --list-steps --apphost \"{appHostFile.FullName}\"");
        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.True(buildInvoked);
        Assert.Equal(CliExitCodes.FailedToBuildArtifacts, exitCode);
    }

    [Fact]
    public async Task DeployCommandAllowsExplicitConsentWhenNonInteractive()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var appHostFile = new FileInfo(Path.Combine(workspace.WorkspaceRoot.FullName, "AppHost.csproj"));
        await File.WriteAllTextAsync(appHostFile.FullName, "<Project />");
        var buildInvoked = false;

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.ProjectLocatorFactory = _ => new TestProjectLocator
            {
                UseOrFindAppHostProjectFileWithBehaviorAsyncCallback = (passedProjectFile, _, _, _) =>
                {
                    var selectedProjectFile = passedProjectFile ?? appHostFile;
                    return Task.FromResult(new AppHostProjectSearchResult(selectedProjectFile, [selectedProjectFile]));
                }
            };
            options.DotNetCliRunnerFactory = _ => new TestDotNetCliRunner
            {
                GetAppHostInformationAsyncCallback = (_, _, _) => (0, true, VersionHelper.GetDefaultTemplateVersion()),
                BuildAsyncCallback = (_, _, _, _) =>
                {
                    buildInvoked = true;
                    return 1;
                }
            };
        });

        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse($"deploy --clear-cache --yes --non-interactive --apphost \"{appHostFile.FullName}\"");
        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.True(buildInvoked);
        Assert.Equal(CliExitCodes.FailedToBuildArtifacts, exitCode);
    }

    [Fact]
    public async Task DeployCommandFailsWhenAppHostBuildFails()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        // Arrange
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.ProjectLocatorFactory = (sp) => new TestProjectLocator();

            options.DotNetCliRunnerFactory = (sp) =>
            {
                var runner = new TestDotNetCliRunner
                {
                    BuildAsyncCallback = (projectFile, noRestore, options, cancellationToken) =>
                    {
                        return 1; // Simulate a build failure
                    }
                };
                return runner;
            };
        });

        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<RootCommand>();

        // Act
        var result = command.Parse("deploy --apphost valid.csproj");
        var exitCode = await result.InvokeAsync().DefaultTimeout();

        // Assert
        Assert.Equal(CliExitCodes.FailedToBuildArtifacts, exitCode); // Ensure the command fails
    }

    [Fact]
    public async Task DeployCommandSucceedsWithoutOutputPath()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        // Arrange
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.ProjectLocatorFactory = (sp) => new TestProjectLocator();

            options.DotNetCliRunnerFactory = (sp) =>
            {
                var runner = new TestDotNetCliRunner
                {
                    // Simulate a successful build
                    BuildAsyncCallback = (projectFile, noRestore, options, cancellationToken) => 0,

                    // Simulate a successful app host information retrieval
                    GetAppHostInformationAsyncCallback = (projectFile, options, cancellationToken) =>
                    {
                        return (0, true, VersionHelper.GetDefaultTemplateVersion()); // Compatible app host with backchannel support
                    },

                    // Simulate apphost running successfully and establishing a backchannel
                    RunAsyncCallback = async (projectFile, watch, noBuild, noRestore, args, env, backchannelCompletionSource, options, cancellationToken) =>
                    {
                        Assert.True(options.NoLaunchProfile);

                        // Verify that --output-path is NOT included when not specified
                        Assert.DoesNotContain("--output-path", args);

                        // Verify that --step deploy is passed by default
                        Assert.Contains("--step", args);
                        Assert.Contains("deploy", args);
                        Assert.Equal(["--yes", "false"], args.TakeLast(2));

                        var deployModeCompleted = new TaskCompletionSource();
                        var backchannel = new TestAppHostBackchannel
                        {
                            RequestStopAsyncCalled = deployModeCompleted
                        };
                        backchannelCompletionSource?.SetResult(backchannel);
                        await deployModeCompleted.Task.DefaultTimeout();
                        return 0; // Simulate successful run
                    }
                };

                return runner;
            };

            options.PublishCommandPrompterFactory = (sp) =>
            {
                var interactionService = sp.GetRequiredService<IInteractionService>();
                var prompter = new TestDeployCommandPrompter(interactionService);
                return prompter;
            };
        });

        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<RootCommand>();

        // Act
        var result = command.Parse("deploy --clear-cache --non-interactive -- --yes true");
        var exitCode = await result.InvokeAsync().DefaultTimeout();

        // Assert
        Assert.Equal(0, exitCode); // Ensure the command succeeds
    }

    [Fact]
    public async Task DeployCommandSucceedsEndToEnd()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var expectedAspireHome = Path.Combine(workspace.WorkspaceRoot.FullName, ".home", ".aspire");

        // Arrange
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.ProjectLocatorFactory = (sp) => new TestProjectLocator();

            options.DotNetCliRunnerFactory = (sp) =>
            {
                var runner = new TestDotNetCliRunner
                {
                    // Simulate a successful build
                    BuildAsyncCallback = (projectFile, noRestore, options, cancellationToken) => 0,

                    // Simulate a successful app host information retrieval
                    GetAppHostInformationAsyncCallback = (projectFile, options, cancellationToken) =>
                    {
                        return (0, true, VersionHelper.GetDefaultTemplateVersion()); // Compatible app host with backchannel support
                    },

                    // Simulate apphost running successfully and establishing a backchannel
                    RunAsyncCallback = async (projectFile, watch, noBuild, noRestore, args, env, backchannelCompletionSource, options, cancellationToken) =>
                    {
                        Assert.True(options.NoLaunchProfile);
                        Assert.NotNull(env);
                        Assert.Equal(expectedAspireHome, env[KnownConfigNames.AspireHome]);

                        // Verify the complete set of expected arguments for deploy command
                        Assert.Contains("--operation", args);
                        Assert.Contains("publish", args);

                        // Verify that --step deploy is passed by default
                        Assert.Contains("--step", args);
                        Assert.Contains("deploy", args);
                        Assert.Equal(["--yes", "true"], args.TakeLast(2));

                        var deployModeCompleted = new TaskCompletionSource();
                        var backchannel = new TestAppHostBackchannel
                        {
                            RequestStopAsyncCalled = deployModeCompleted
                        };
                        backchannelCompletionSource?.SetResult(backchannel);
                        await deployModeCompleted.Task.DefaultTimeout();
                        return 0; // Simulate successful run
                    }
                };

                return runner;
            };

            options.PublishCommandPrompterFactory = (sp) =>
            {
                var interactionService = sp.GetRequiredService<IInteractionService>();
                var prompter = new TestDeployCommandPrompter(interactionService);
                return prompter;
            };
        });

        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<RootCommand>();

        // Act
        var result = command.Parse("deploy -- --yes true");
        var exitCode = await result.InvokeAsync().DefaultTimeout();

        // Assert
        Assert.Equal(0, exitCode); // Ensure the command succeeds
    }

    [Theory]
    [InlineData("Production", false)]
    [InlineData("QA.EU", false)]
    [InlineData("Local Development", false)]
    [InlineData("QA.EU", true)]
    [InlineData("Production", true)]
    public async Task DeployCommandSelectsSecretsFileWithoutRestrictingHostEnvironment(string environment, bool explicitFile)
    {
        using var tempRepo = TemporaryWorkspace.Create(outputHelper);
        var appHostFile = new FileInfo(Path.Combine(tempRepo.WorkspaceRoot.FullName, "AppHost.csproj"));
        await File.WriteAllTextAsync(appHostFile.FullName, "<Project />");

        string? capturedSecretsFile = null;

        var services = CliTestHelper.CreateServiceCollection(tempRepo, outputHelper, options =>
        {
            options.ProjectLocatorFactory = _ => new TestProjectLocator();

            options.DotNetCliRunnerFactory = _ => new TestDotNetCliRunner
            {
                BuildAsyncCallback = (_, _, _, _) => 0,
                GetAppHostInformationAsyncCallback = (_, _, _) => (0, true, VersionHelper.GetDefaultTemplateVersion()),
                RunAsyncCallback = async (_, _, _, _, _, env, backchannelCompletionSource, _, _) =>
                {
                    Assert.NotNull(env);
                    env.TryGetValue(KnownConfigNames.AspireSecretsFile, out capturedSecretsFile);

                    var deployModeCompleted = new TaskCompletionSource();
                    backchannelCompletionSource?.SetResult(new TestAppHostBackchannel
                    {
                        RequestStopAsyncCalled = deployModeCompleted
                    });
                    await deployModeCompleted.Task.DefaultTimeout();
                    return 0;
                }
            };
        });

        var explicitPath = Path.Combine(tempRepo.WorkspaceRoot.FullName, "explicit.json");
        services.AddSingleton<IEnvironment>(new TestEnvironment(explicitFile
                ? new Dictionary<string, string?> { [KnownConfigNames.AspireSecretsFile] = explicitPath }
                : new Dictionary<string, string?>()));
        using var provider = services.BuildServiceProvider();
        var resolver = provider.GetRequiredService<AspireSecretsStoreResolver>();
        var project = provider.GetRequiredService<IAppHostProjectFactory>().GetProject(appHostFile);
        var secrets = await resolver.ResolveAsync(appHostFile, project, "Production", CancellationToken.None);
        Assert.NotNull(secrets);
        secrets.AspireStore.Set("Parameters:api_key", "prod-secret");
        secrets.AspireStore.Save();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse($"deploy --apphost \"{appHostFile.FullName}\" --environment \"{environment}\"");
        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Equal(explicitFile ? explicitPath : environment == "Production" ? secrets.AspireSecretsFilePath : null, capturedSecretsFile);
    }

    [Fact]
    public async Task DeployCommandPassesAspireSecretsFileWhenStoreIsMissing()
    {
        using var tempRepo = TemporaryWorkspace.Create(outputHelper);
        var appHostFile = new FileInfo(Path.Combine(tempRepo.WorkspaceRoot.FullName, "AppHost.csproj"));
        await File.WriteAllTextAsync(appHostFile.FullName, "<Project />");

        string? capturedSecretsFile = null;

        var services = CliTestHelper.CreateServiceCollection(tempRepo, outputHelper, options =>
        {
            options.ProjectLocatorFactory = _ => new TestProjectLocator();

            options.DotNetCliRunnerFactory = _ => new TestDotNetCliRunner
            {
                BuildAsyncCallback = (_, _, _, _) => 0,
                GetAppHostInformationAsyncCallback = (_, _, _) => (0, true, VersionHelper.GetDefaultTemplateVersion()),
                RunAsyncCallback = async (_, _, _, _, _, env, backchannelCompletionSource, _, _) =>
                {
                    Assert.NotNull(env);
                    Assert.True(env.TryGetValue(KnownConfigNames.AspireSecretsFile, out capturedSecretsFile));

                    var deployModeCompleted = new TaskCompletionSource();
                    backchannelCompletionSource?.SetResult(new TestAppHostBackchannel
                    {
                        RequestStopAsyncCalled = deployModeCompleted
                    });
                    await deployModeCompleted.Task.DefaultTimeout();
                    return 0;
                }
            };
        });

        using var provider = services.BuildServiceProvider();
        var resolver = provider.GetRequiredService<AspireSecretsStoreResolver>();
        var project = provider.GetRequiredService<IAppHostProjectFactory>().GetProject(appHostFile);
        var secrets = await resolver.ResolveAsync(appHostFile, project, "Production", CancellationToken.None);
        Assert.NotNull(secrets);
        Assert.False(File.Exists(secrets.AspireSecretsFilePath));

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse($"deploy --apphost \"{appHostFile.FullName}\" --environment Production");
        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Equal(secrets.AspireSecretsFilePath, capturedSecretsFile);
    }

    [Fact]
    public async Task DeployCommandIncludesDeploymentArguments()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        // Use a cross-platform path for testing
        var testOutputPath = Path.Combine(Path.GetTempPath(), "test");

        // Arrange
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.ProjectLocatorFactory = (sp) => new TestProjectLocator();

            options.DotNetCliRunnerFactory = (sp) =>
            {
                var runner = new TestDotNetCliRunner
                {
                    // Simulate a successful build
                    BuildAsyncCallback = (projectFile, noRestore, options, cancellationToken) => 0,

                    // Simulate a successful app host information retrieval
                    GetAppHostInformationAsyncCallback = (projectFile, options, cancellationToken) =>
                        {
                            return (0, true, VersionHelper.GetDefaultTemplateVersion());
                        },

                    // Simulate apphost running and verify --step deploy flag is passed
                    RunAsyncCallback = async (projectFile, watch, noBuild, noRestore, args, env, backchannelCompletionSource, options, cancellationToken) =>
                        {
                            Assert.Contains("--operation", args);
                            Assert.Contains("publish", args);
                            // When output path is explicitly provided, it should be included
                            Assert.Contains("--output-path", args);
                            Assert.Contains(testOutputPath, args);
                            // Verify that --step deploy is passed by default
                            Assert.Contains("--step", args);
                            Assert.Contains("deploy", args);
                            Assert.Contains("--clear-cache", args);
                            Assert.Equal("true", args[Array.IndexOf(args, "--clear-cache") + 1]);
                            Assert.Contains("--yes", args);
                            Assert.Equal("true", args[Array.IndexOf(args, "--yes") + 1]);

                            var deployModeCompleted = new TaskCompletionSource();
                            var backchannel = new TestAppHostBackchannel
                            {
                                RequestStopAsyncCalled = deployModeCompleted
                            };
                            backchannelCompletionSource?.SetResult(backchannel);
                            await deployModeCompleted.Task.DefaultTimeout();
                            return 0;
                        }
                };

                return runner;
            };

            options.PublishCommandPrompterFactory = (sp) =>
            {
                var interactionService = sp.GetRequiredService<IInteractionService>();
                var prompter = new TestDeployCommandPrompter(interactionService);
                return prompter;
            };
        });

        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<RootCommand>();

        // Act
        var result = command.Parse($"deploy --output-path {testOutputPath} --clear-cache --yes");
        var exitCode = await result.InvokeAsync().DefaultTimeout();

        // Assert
        Assert.Equal(0, exitCode);
    }

    [Theory]
    // 137 is the exit code of a SIGKILLed process, e.g. an OOM-killed AppHost.
    [InlineData(137, 137)]
    // A clean exit, e.g. after `aspire stop` signals the AppHost, still means the pipeline didn't finish.
    [InlineData(0, CliExitCodes.FailedToBuildArtifacts)]
    public async Task DeployCommand_WhenAppHostExitsAndConnectionIsLost_ReturnsExitCodeWithoutErrorTelemetry(int appHostExitCode, int expectedExitCode)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var interactionService = new TestInteractionService();
        var telemetryLogger = new FakeLogger<AspireCliTelemetry>();
        using var telemetry = new TelemetryFixture(logger: telemetryLogger);
        var connectionLost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.ProjectLocatorFactory = _ => new TestProjectLocator();
            options.InteractionServiceFactory = _ => interactionService;
            options.TelemetryFactory = _ => telemetry.Telemetry;
            options.DotNetCliRunnerFactory = _ => new TestDotNetCliRunner
            {
                BuildAsyncCallback = (projectFile, noRestore, options, cancellationToken) => 0,
                GetAppHostInformationAsyncCallback = (projectFile, options, cancellationToken) => (0, true, VersionHelper.GetDefaultTemplateVersion()),
                RunAsyncCallback = async (projectFile, watch, noBuild, noRestore, args, env, backchannelCompletionSource, options, cancellationToken) =>
                {
                    var backchannel = new TestAppHostBackchannel
                    {
                        GetPublishingActivitiesAsyncCallback = ct => LoseConnectionAsync(connectionLost, ct)
                    };
                    backchannelCompletionSource?.SetResult(backchannel);
                    await connectionLost.Task.WaitAsync(cancellationToken);
                    return appHostExitCode;
                }
            };
            options.PublishCommandPrompterFactory = sp => new TestDeployCommandPrompter(sp.GetRequiredService<IInteractionService>());
        });

        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<RootCommand>();
        var initialTelemetryLogCount = telemetryLogger.Collector.GetSnapshot().Count;

        var exitCode = await command.Parse("deploy").InvokeAsync().DefaultTimeout();

        Assert.Equal(expectedExitCode, exitCode);
        Assert.Single(interactionService.DisplayedErrors, error => error.StartsWith(
            InteractionServiceStrings.AppHostConnectionLost.Split("{0}")[0],
            StringComparison.Ordinal));
        Assert.DoesNotContain(telemetryLogger.Collector.GetSnapshot().Skip(initialTelemetryLogCount), log => log.Level >= LogLevel.Error);

        static async IAsyncEnumerable<PublishingActivity> LoseConnectionAsync(
            TaskCompletionSource connectionLost,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            yield return new PublishingActivity
            {
                Type = PublishingActivityTypes.Step,
                Data = new PublishingActivityData
                {
                    Id = "deploy-step",
                    StatusText = "Deploying Azure resources",
                    CompletionState = CompletionStates.InProgress,
                    StepId = null
                }
            };

            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            connectionLost.SetResult();
            throw new ConnectionLostException();
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task DeployCommand_WhenAppHostKeepsRunningAfterConnectionIsLost_RecordsErrorTelemetry(bool debug, bool cancelAfterClassification)
    {
        const int appHostExitCode = 137;
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var classificationWindow = TimeSpan.FromSeconds(5);
        var timeProvider = new SignalingFakeTimeProvider(classificationWindow);
        var errorDisplayed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var appHostStopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var launchCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var errorRecorded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var interactionService = new TestInteractionService
        {
            DisplayErrorCallback = _ => errorDisplayed.TrySetResult()
        };
        var telemetryLogger = new FakeLogger<AspireCliTelemetry>(message =>
        {
            if (message.Contains("Connection to AppHost was lost unexpectedly.", StringComparison.Ordinal))
            {
                errorRecorded.TrySetResult();
            }
        });
        using var telemetry = new TelemetryFixture(logger: telemetryLogger);

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.TimeProvider = timeProvider;
            options.ProjectLocatorFactory = _ => new TestProjectLocator();
            options.InteractionServiceFactory = _ => interactionService;
            options.TelemetryFactory = _ => telemetry.Telemetry;
            options.DotNetCliRunnerFactory = _ => new TestDotNetCliRunner
            {
                BuildAsyncCallback = (projectFile, noRestore, options, cancellationToken) => 0,
                GetAppHostInformationAsyncCallback = (projectFile, options, cancellationToken) => (0, true, VersionHelper.GetDefaultTemplateVersion()),
                RunAsyncCallback = async (projectFile, watch, noBuild, noRestore, args, env, backchannelCompletionSource, options, cancellationToken) =>
                {
                    backchannelCompletionSource?.SetResult(new TestAppHostBackchannel
                    {
                        GetPublishingActivitiesAsyncCallback = LoseConnectionAsync
                    });
                    try
                    {
                        await appHostStopped.Task.WaitAsync(cancellationToken);
                    }
                    catch (OperationCanceledException)
                    {
                        launchCancelled.TrySetResult();
                        throw;
                    }
                    return appHostExitCode;
                }
            };
            options.PublishCommandPrompterFactory = sp => new TestDeployCommandPrompter(sp.GetRequiredService<IInteractionService>());
        });

        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<RootCommand>();
        var initialTelemetryLogCount = telemetryLogger.Collector.GetSnapshot().Count;

        using var cts = new CancellationTokenSource();
        var invokeTask = command.Parse(debug ? "deploy --debug" : "deploy").InvokeAsync(cancellationToken: cts.Token);
        try
        {
            await errorDisplayed.Task.DefaultTimeout();
            await timeProvider.TimerCreated.Task.DefaultTimeout();
            timeProvider.Advance(classificationWindow - TimeSpan.FromMilliseconds(1));
            Assert.False(errorRecorded.Task.IsCompleted);

            timeProvider.Advance(TimeSpan.FromMilliseconds(1));
            await errorRecorded.Task.DefaultTimeout();

            if (debug)
            {
                Assert.False(invokeTask.IsCompleted);
                if (cancelAfterClassification)
                {
                    await cts.CancelAsync();
                }
                else
                {
                    appHostStopped.SetResult();
                }
            }

            var exitCode = await invokeTask.DefaultTimeout();
            Assert.Equal(debug && !cancelAfterClassification ? appHostExitCode : CliExitCodes.FailedToBuildArtifacts, exitCode);
            // No stop was requested, so the AppHost is left running for its orphan detector to shut it down
            // gracefully rather than being killed in the middle of the deployment.
            if (!cancelAfterClassification)
            {
                Assert.False(launchCancelled.Task.IsCompleted);
            }
            Assert.Single(interactionService.DisplayedErrors, error => error.StartsWith(
                InteractionServiceStrings.AppHostConnectionLost.Split("{0}")[0],
                StringComparison.Ordinal));
            Assert.Single(telemetryLogger.Collector.GetSnapshot().Skip(initialTelemetryLogCount), log => log.Level >= LogLevel.Error);
        }
        finally
        {
            appHostStopped.TrySetResult();
        }

        static async IAsyncEnumerable<PublishingActivity> LoseConnectionAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            yield return new PublishingActivity
            {
                Type = PublishingActivityTypes.Step,
                Data = new PublishingActivityData
                {
                    Id = "deploy-step",
                    StatusText = "Deploying Azure resources",
                    CompletionState = CompletionStates.InProgress,
                    StepId = null
                }
            };

            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            throw new ConnectionLostException();
        }
    }

    [Fact]
    public async Task DeployCommand_WhenRunTaskFaultsAndConnectionIsLost_RecordsErrorTelemetry()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var interactionService = new TestInteractionService();
        var telemetryLogger = new FakeLogger<AspireCliTelemetry>();
        using var telemetry = new TelemetryFixture(logger: telemetryLogger);
        var connectionLost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.ProjectLocatorFactory = _ => new TestProjectLocator();
            options.InteractionServiceFactory = _ => interactionService;
            options.TelemetryFactory = _ => telemetry.Telemetry;
            options.DotNetCliRunnerFactory = _ => new TestDotNetCliRunner
            {
                BuildAsyncCallback = (projectFile, noRestore, options, cancellationToken) => 0,
                GetAppHostInformationAsyncCallback = (projectFile, options, cancellationToken) => (0, true, VersionHelper.GetDefaultTemplateVersion()),
                RunAsyncCallback = async (projectFile, watch, noBuild, noRestore, args, env, backchannelCompletionSource, options, cancellationToken) =>
                {
                    backchannelCompletionSource?.SetResult(new TestAppHostBackchannel
                    {
                        GetPublishingActivitiesAsyncCallback = ct => LoseConnectionAsync(connectionLost, ct)
                    });
                    await connectionLost.Task.WaitAsync(cancellationToken);
                    throw new InvalidOperationException("Failed to monitor the AppHost process.");
                }
            };
            options.PublishCommandPrompterFactory = sp => new TestDeployCommandPrompter(sp.GetRequiredService<IInteractionService>());
        });

        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<RootCommand>();
        var initialTelemetryLogCount = telemetryLogger.Collector.GetSnapshot().Count;

        var exitCode = await command.Parse("deploy").InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.FailedToBuildArtifacts, exitCode);
        Assert.Single(interactionService.DisplayedErrors, error => error.StartsWith(
            InteractionServiceStrings.AppHostConnectionLost.Split("{0}")[0],
            StringComparison.Ordinal));
        Assert.Contains(telemetryLogger.Collector.GetSnapshot().Skip(initialTelemetryLogCount), log => log.Level >= LogLevel.Error);

        static async IAsyncEnumerable<PublishingActivity> LoseConnectionAsync(
            TaskCompletionSource connectionLost,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            yield return new PublishingActivity
            {
                Type = PublishingActivityTypes.Step,
                Data = new PublishingActivityData
                {
                    Id = "deploy-step",
                    StatusText = "Deploying Azure resources",
                    CompletionState = CompletionStates.InProgress,
                    StepId = null
                }
            };

            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            connectionLost.SetResult();
            throw new ConnectionLostException();
        }
    }

    [Fact]
    public async Task DeployCommand_InExtensionWhenCliLaunchedAppHostExits_ReturnsAppHostExitCodeWithoutErrorTelemetry()
    {
        // 137 is the exit code of a SIGKILLed process, e.g. an OOM-killed AppHost.
        const int killedExitCode = 137;
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var displayedErrors = new List<string>();
        var telemetryLogger = new FakeLogger<AspireCliTelemetry>();
        using var telemetry = new TelemetryFixture(logger: telemetryLogger);
        var connectionLost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.ProjectLocatorFactory = _ => new TestProjectLocator();
            options.ExtensionBackchannelFactory = _ => new TestExtensionBackchannel();
            options.InteractionServiceFactory = sp => new TestExtensionInteractionService(sp)
            {
                DisplayErrorCallback = displayedErrors.Add
            };
            options.ConfigurationCallback += config => config[KnownConfigNames.ExtensionDebugSessionId] = "test-session-id";
            options.TelemetryFactory = _ => telemetry.Telemetry;
            options.DotNetCliRunnerFactory = _ => new TestDotNetCliRunner
            {
                BuildAsyncCallback = (projectFile, noRestore, options, cancellationToken) => 0,
                GetAppHostInformationAsyncCallback = (projectFile, options, cancellationToken) => (0, true, VersionHelper.GetDefaultTemplateVersion()),
                // An extension that can't launch the AppHost leaves the launch to the CLI, so the run task
                // reports the AppHost's real exit code even though an extension is the host.
                RunAsyncCallback = async (projectFile, watch, noBuild, noRestore, args, env, backchannelCompletionSource, options, cancellationToken) =>
                {
                    backchannelCompletionSource?.SetResult(new TestAppHostBackchannel
                    {
                        GetPublishingActivitiesAsyncCallback = ct => LoseConnectionAsync(connectionLost, ct)
                    });
                    await connectionLost.Task.WaitAsync(cancellationToken);
                    return killedExitCode;
                }
            };
            options.PublishCommandPrompterFactory = sp => new TestDeployCommandPrompter(sp.GetRequiredService<IInteractionService>());
        });

        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<RootCommand>();
        var initialTelemetryLogCount = telemetryLogger.Collector.GetSnapshot().Count;

        var exitCode = await command.Parse("deploy").InvokeAsync().DefaultTimeout();

        Assert.Equal(killedExitCode, exitCode);
        Assert.Single(displayedErrors, error => error.StartsWith(
            InteractionServiceStrings.AppHostConnectionLost.Split("{0}")[0],
            StringComparison.Ordinal));
        Assert.DoesNotContain(telemetryLogger.Collector.GetSnapshot().Skip(initialTelemetryLogCount), log => log.Level >= LogLevel.Error);

        static async IAsyncEnumerable<PublishingActivity> LoseConnectionAsync(
            TaskCompletionSource connectionLost,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            yield return new PublishingActivity
            {
                Type = PublishingActivityTypes.Step,
                Data = new PublishingActivityData
                {
                    Id = "deploy-step",
                    StatusText = "Deploying Azure resources",
                    CompletionState = CompletionStates.InProgress,
                    StepId = null
                }
            };

            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            connectionLost.SetResult();
            throw new ConnectionLostException();
        }
    }

    [Fact]
    public async Task DeployCommand_WithDebugWhenConnectionIsLost_ReportsErrorBeforeWaitingForAppHost()
    {
        const int appHostExitCode = 137;
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var errorDisplayed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var interactionService = new TestInteractionService
        {
            DisplayErrorCallback = _ => errorDisplayed.TrySetResult()
        };

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.ProjectLocatorFactory = _ => new TestProjectLocator();
            options.InteractionServiceFactory = _ => interactionService;
            options.DotNetCliRunnerFactory = _ => new TestDotNetCliRunner
            {
                BuildAsyncCallback = (projectFile, noRestore, options, cancellationToken) => 0,
                GetAppHostInformationAsyncCallback = (projectFile, options, cancellationToken) => (0, true, VersionHelper.GetDefaultTemplateVersion()),
                // With --debug the command waits for the AppHost without a timeout. The AppHost only exits
                // after the error is displayed, so the command hangs if it waits before reporting the error.
                RunAsyncCallback = async (projectFile, watch, noBuild, noRestore, args, env, backchannelCompletionSource, options, cancellationToken) =>
                {
                    backchannelCompletionSource?.SetResult(new TestAppHostBackchannel
                    {
                        GetPublishingActivitiesAsyncCallback = LoseConnectionAsync
                    });
                    await errorDisplayed.Task.WaitAsync(cancellationToken);
                    return appHostExitCode;
                }
            };
            options.PublishCommandPrompterFactory = sp => new TestDeployCommandPrompter(sp.GetRequiredService<IInteractionService>());
        });

        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<RootCommand>();

        var exitCode = await command.Parse("deploy --debug").InvokeAsync().DefaultTimeout();

        Assert.Equal(appHostExitCode, exitCode);
        Assert.Single(interactionService.DisplayedErrors, error => error.StartsWith(
            InteractionServiceStrings.AppHostConnectionLost.Split("{0}")[0],
            StringComparison.Ordinal));

        static async IAsyncEnumerable<PublishingActivity> LoseConnectionAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            yield return new PublishingActivity
            {
                Type = PublishingActivityTypes.Step,
                Data = new PublishingActivityData
                {
                    Id = "deploy-step",
                    StatusText = "Deploying Azure resources",
                    CompletionState = CompletionStates.InProgress,
                    StepId = null
                }
            };

            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            throw new ConnectionLostException();
        }
    }

    [Fact]
    public async Task DeployCommand_InExtensionWhenConnectionIsLost_RecordsErrorTelemetry()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var displayedErrors = new List<string>();
        var telemetryLogger = new FakeLogger<AspireCliTelemetry>();
        using var telemetry = new TelemetryFixture(logger: telemetryLogger);
        var runReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.ProjectLocatorFactory = _ => new TestProjectLocator();
            options.ExtensionBackchannelFactory = _ => new TestExtensionBackchannel();
            options.InteractionServiceFactory = sp => new TestExtensionInteractionService(sp)
            {
                DisplayErrorCallback = displayedErrors.Add
            };
            options.ConfigurationCallback += config => config[KnownConfigNames.ExtensionDebugSessionId] = "test-session-id";
            options.TelemetryFactory = _ => telemetry.Telemetry;
            options.DotNetCliRunnerFactory = _ => new TestDotNetCliRunner
            {
                BuildAsyncCallback = (projectFile, noRestore, options, cancellationToken) => 0,
                GetAppHostInformationAsyncCallback = (projectFile, options, cancellationToken) => (0, true, VersionHelper.GetDefaultTemplateVersion()),
                // The extension owns the AppHost process, so the run returns success as soon as the launch is
                // delegated, while the AppHost is still running.
                RunAsyncCallback = (projectFile, watch, noBuild, noRestore, args, env, backchannelCompletionSource, options, cancellationToken) =>
                {
                    backchannelCompletionSource?.SetResult(new TestAppHostBackchannel
                    {
                        GetPublishingActivitiesAsyncCallback = ct => LoseConnectionAsync(runReturned.Task, ct)
                    });
                    runReturned.SetResult();
                    return Task.FromResult(CliExitCodes.Success);
                }
            };
            options.PublishCommandPrompterFactory = sp => new TestDeployCommandPrompter(sp.GetRequiredService<IInteractionService>());
        });

        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<RootCommand>();
        var initialTelemetryLogCount = telemetryLogger.Collector.GetSnapshot().Count;

        var exitCode = await command.Parse("deploy").InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.FailedToBuildArtifacts, exitCode);
        Assert.Single(displayedErrors, error => error.StartsWith(
            InteractionServiceStrings.AppHostConnectionLost.Split("{0}")[0],
            StringComparison.Ordinal));
        Assert.Contains(telemetryLogger.Collector.GetSnapshot().Skip(initialTelemetryLogCount), log => log.Level >= LogLevel.Error);

        static async IAsyncEnumerable<PublishingActivity> LoseConnectionAsync(
            Task runReturned,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await runReturned.WaitAsync(cancellationToken);
            yield return new PublishingActivity
            {
                Type = PublishingActivityTypes.Step,
                Data = new PublishingActivityData
                {
                    Id = "deploy-step",
                    StatusText = "Deploying Azure resources",
                    CompletionState = CompletionStates.InProgress,
                    StepId = null
                }
            };

            throw new ConnectionLostException();
        }
    }

    [Fact]
    public async Task DeployCommandReturnsNonZeroExitCodeWhenDeploymentFails()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        // Arrange
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.ProjectLocatorFactory = (sp) => new TestProjectLocator();

            options.DotNetCliRunnerFactory = (sp) =>
            {
                var runner = new TestDotNetCliRunner
                {
                    // Simulate a successful build
                    BuildAsyncCallback = (projectFile, noRestore, options, cancellationToken) => 0,

                    // Simulate a successful app host information retrieval
                    GetAppHostInformationAsyncCallback = (projectFile, options, cancellationToken) =>
                    {
                        return (0, true, VersionHelper.GetDefaultTemplateVersion()); // Compatible app host with backchannel support
                    },

                    // Simulate apphost running but deployment fails
                    RunAsyncCallback = async (projectFile, watch, noBuild, noRestore, args, env, backchannelCompletionSource, options, cancellationToken) =>
                    {
                        var deployModeCompleted = new TaskCompletionSource();
                        var backchannel = new TestAppHostBackchannel
                        {
                            RequestStopAsyncCalled = deployModeCompleted,
                            GetPublishingActivitiesAsyncCallback = GetFailedDeploymentActivities
                        };
                        backchannelCompletionSource?.SetResult(backchannel);
                        await deployModeCompleted.Task.DefaultTimeout();
                        return 0; // AppHost exits with 0 even though deployment failed
                    }
                };

                return runner;
            };

            options.PublishCommandPrompterFactory = (sp) =>
            {
                var interactionService = sp.GetRequiredService<IInteractionService>();
                var prompter = new TestDeployCommandPrompter(interactionService);
                return prompter;
            };
        });

        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<RootCommand>();

        // Act
        var result = command.Parse("deploy");
        var exitCode = await result.InvokeAsync().DefaultTimeout();

        // Assert
        Assert.Equal(CliExitCodes.FailedToBuildArtifacts, exitCode); // Ensure the command returns a non-zero exit code

        static async IAsyncEnumerable<PublishingActivity> GetFailedDeploymentActivities([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            // Simulate a deployment step starting
            yield return new PublishingActivity
            {
                Type = PublishingActivityTypes.Step,
                Data = new PublishingActivityData
                {
                    Id = "deploy-step",
                    StatusText = "Deploying Azure resources",
                    CompletionState = CompletionStates.InProgress,
                    StepId = null
                }
            };

            // Simulate a task that fails
            yield return new PublishingActivity
            {
                Type = PublishingActivityTypes.Task,
                Data = new PublishingActivityData
                {
                    Id = "deploy-postgres",
                    StatusText = "Deploying postgres: 0%",
                    CompletionState = CompletionStates.InProgress,
                    StepId = "deploy-step"
                }
            };

            yield return new PublishingActivity
            {
                Type = PublishingActivityTypes.Task,
                Data = new PublishingActivityData
                {
                    Id = "deploy-postgres",
                    StatusText = "Deploying postgres failed",
                    CompletionMessage = "Failed to deploy Azure resources",
                    CompletionState = CompletionStates.CompletedWithError,
                    StepId = "deploy-step"
                }
            };

            // Simulate the step completing with error
            yield return new PublishingActivity
            {
                Type = PublishingActivityTypes.Step,
                Data = new PublishingActivityData
                {
                    Id = "deploy-step",
                    StatusText = "Failed to deploy Azure resources",
                    CompletionState = CompletionStates.CompletedWithError,
                    StepId = null
                }
            };

            // Simulate publish complete with error
            yield return new PublishingActivity
            {
                Type = PublishingActivityTypes.PublishComplete,
                Data = new PublishingActivityData
                {
                    Id = "publish-complete",
                    StatusText = "Deployment completed with errors",
                    CompletionState = CompletionStates.CompletedWithError,
                    StepId = null
                }
            };
        }
    }

    [Fact]
    public async Task DeployCommandAppendsInProgressTaskStatusUpdatesWhenOutputIsNotInteractive()
    {
        var (succeeded, output) = await ProcessPublishingActivitiesAsync(interactive: false, GetTaskActivities(includeStatusUpdates: true));

        Assert.True(succeeded);

        // The repeated "(1s elapsed)" update does not produce a second line.
        Assert.Equal(
            [
                "(Deploy app) → Starting Deploy app...",
                "(Deploy app) → Starting long operation",
                "(Deploy app) → Operation in progress (1s elapsed)...",
                "(Deploy app) → Operation in progress (2s elapsed)...",
                "(Deploy app) ✓ Operation completed (<duration>)",
                "(Deploy app) ✓ Deploy app completed"
            ],
            GetStepRows(output));
    }

    [Fact]
    public async Task DeployCommandShowsInProgressTaskStatusUpdatesOnTheSpinnerRowWhenOutputIsInteractive()
    {
        var (succeeded, output) = await ProcessPublishingActivitiesAsync(interactive: true, GetTaskActivities(includeStatusUpdates: true));

        Assert.True(succeeded);

        // The status is drawn next to the spinner while the task is in progress...
        Assert.Contains("Operation in progress (1s elapsed)...", output);
        Assert.Contains("Operation in progress (2s elapsed)...", output);

        // ...but never ends up in the scrollback.
        Assert.Equal(
            [
                "(Deploy app) → Starting Deploy app...",
                "(Deploy app) → Starting long operation",
                "(Deploy app) ✓ Operation completed (<duration>)",
                "(Deploy app) ✓ Deploy app completed"
            ],
            GetStepRows(output));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeployCommandWithoutTaskStatusUpdatesOnlyWritesTaskStartAndCompletion(bool interactive)
    {
        var (succeeded, output) = await ProcessPublishingActivitiesAsync(interactive, GetTaskActivities(includeStatusUpdates: false));

        Assert.True(succeeded);

        // The completion activity carries different status text than the one that created the task,
        // which must not be reported as an in-progress update.
        Assert.Equal(
            [
                "(Deploy app) → Starting Deploy app...",
                "(Deploy app) → Starting long operation",
                "(Deploy app) ✓ Operation completed (<duration>)",
                "(Deploy app) ✓ Deploy app completed"
            ],
            GetStepRows(output));
    }

    private async Task<(bool Succeeded, string Output)> ProcessPublishingActivitiesAsync(bool interactive, IAsyncEnumerable<PublishingActivity> activities)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var output = new StringBuilder();
        var console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = interactive ? AnsiSupport.Yes : AnsiSupport.No,
            ColorSystem = interactive ? ColorSystemSupport.Standard : ColorSystemSupport.NoColors,
            Out = new AnsiConsoleOutput(new StringWriter(output)),
            Enrichment = new ProfileEnrichment { UseDefaultEnrichers = false },
        });
        console.Profile.Width = int.MaxValue;

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.CliHostEnvironmentFactory = _ => interactive
                ? TestHelpers.CreateInteractiveHostEnvironment()
                : TestHelpers.CreateNonInteractiveHostEnvironment();
        });
        services.RemoveAll<IAnsiConsole>();
        services.AddSingleton<IAnsiConsole>(console);

        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<DeployCommand>();

        var succeeded = await command.ProcessAndDisplayPublishingActivitiesAsync(activities, backchannel: null!, isDebugOrTraceLoggingEnabled: false, CancellationToken.None).DefaultTimeout();

        return (succeeded, output.ToString());
    }

    private static string[] GetStepRows(string output)
    {
        return TerminalScreen.GetActivityLogRows(output).Where(row => row.StartsWith("(Deploy app)", StringComparison.Ordinal)).ToArray();
    }

    private static async IAsyncEnumerable<PublishingActivity> GetTaskActivities(bool includeStatusUpdates)
    {
        await Task.CompletedTask;

        yield return new PublishingActivity
        {
            Type = PublishingActivityTypes.Step,
            Data = new PublishingActivityData
            {
                Id = "deploy-step",
                StatusText = "Deploy app",
                CompletionState = CompletionStates.InProgress,
                StepId = null
            }
        };

        yield return CreateTaskActivity("Starting long operation", CompletionStates.InProgress);

        if (includeStatusUpdates)
        {
            yield return CreateTaskActivity("Operation in progress (1s elapsed)...", CompletionStates.InProgress);
            yield return CreateTaskActivity("Operation in progress (1s elapsed)...", CompletionStates.InProgress);
            yield return CreateTaskActivity("Operation in progress (2s elapsed)...", CompletionStates.InProgress);
        }

        yield return CreateTaskActivity("Operation finished", CompletionStates.Completed, completionMessage: "Operation completed");

        yield return new PublishingActivity
        {
            Type = PublishingActivityTypes.Step,
            Data = new PublishingActivityData
            {
                Id = "deploy-step",
                StatusText = "Deploy app completed",
                CompletionState = CompletionStates.Completed,
                StepId = null
            }
        };

        yield return new PublishingActivity
        {
            Type = PublishingActivityTypes.PublishComplete,
            Data = new PublishingActivityData
            {
                Id = "publish-complete",
                StatusText = "Deployment completed",
                CompletionState = CompletionStates.Completed,
                StepId = null
            }
        };

        static PublishingActivity CreateTaskActivity(string statusText, string completionState, string? completionMessage = null)
        {
            return new PublishingActivity
            {
                Type = PublishingActivityTypes.Task,
                Data = new PublishingActivityData
                {
                    Id = "long-task",
                    StatusText = statusText,
                    CompletionState = completionState,
                    CompletionMessage = completionMessage,
                    StepId = "deploy-step"
                }
            };
        }
    }
}

internal sealed class TestDeployCommandPrompter(IInteractionService interactionService) : PublishCommandPrompter(interactionService)
{
    public Func<IEnumerable<string>, string>? PromptForPublisherCallback { get; set; }

    public override Task<string> PromptForPublisherAsync(IEnumerable<string> publishers, CancellationToken cancellationToken)
    {
        return PromptForPublisherCallback switch
        {
            { } callback => Task.FromResult(callback(publishers)),
            _ => Task.FromResult(publishers.First()) // Default to the first publisher if no callback is provided.
        };
    }
}
