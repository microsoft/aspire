// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Aspire.Cli.Backchannel;
using Aspire.Cli.Commands;
using Aspire.Cli.Interaction;
using Aspire.Cli.Projects;
using Aspire.Cli.Resources;
using Aspire.Cli.Secrets;
using Aspire.Cli.Tests.Utils;
using Aspire.Cli.Tests.TestServices;
using Microsoft.Extensions.DependencyInjection;
using Aspire.Cli.Utils;
using Aspire.Hosting;
using Microsoft.AspNetCore.InternalTesting;

namespace Aspire.Cli.Tests.Commands;

public class DeployCommandTests(ITestOutputHelper outputHelper)
{
    [Theory]
    [InlineData("--slice catalog", "catalog", false)]
    [InlineData("--slice catalog orders --allow-dependency-changes", "catalog,orders", true)]
    [InlineData("--slice catalog,orders --slice Catalog", "catalog,orders", false)]
    public async Task ScopedDeployLaunchesVerifiedAssemblyWithoutExtensionHandoff(string arguments, string value, bool allowChanges)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var target = Path.Combine(workspace.WorkspaceRoot.FullName, "AppHost.dll");
        File.WriteAllBytes(target, []);
        WriteHostingAssembly(Path.Combine(workspace.WorkspaceRoot.FullName, AppHostSliceCapability.HostingFileName), "3");
        string[]? forwarded = null;
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.ProjectLocatorFactory = _ => new TestProjectLocator();
            options.DotNetCliRunnerFactory = _ => new TestDotNetCliRunner
            {
                GetProjectItemsAndPropertiesAsyncCallback = (_, _, _, _, _) => CreateAppHostInformation(target),
                BuildAsyncCallback = (_, _, _, _) => 0,
                RunAppHostCommandAsyncCallback = async (_, command, _, args, _, backchannelCompletionSource, options, _) =>
                {
                    Assert.Equal("dotnet", command);
                    Assert.True(options.DisableExtensionLaunch);
                    Assert.NotNull(backchannelCompletionSource);
                    forwarded = args;
                    var completed = new TaskCompletionSource();
                    backchannelCompletionSource.SetResult(new TestAppHostBackchannel { RequestStopAsyncCalled = completed });
                    await completed.Task.DefaultTimeout();
                    return 0;
                }
            };
        });
        using var provider = services.BuildServiceProvider();

        var exitCode = await provider.GetRequiredService<RootCommand>().Parse($"deploy {arguments}").InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Equal(allowChanges
            ? ["exec", target, "--operation", "publish", "--step", "deploy-slice", "--slice", value, "--allow-dependency-changes", "true"]
            : ["exec", target, "--operation", "publish", "--step", "deploy-slice", "--slice", value], forwarded);
    }

    [Theory]
    [InlineData("deploy --slice catalog;other", nameof(SharedCommandStrings.InvalidSliceName))]
    [InlineData("deploy --slice \",\"", nameof(SharedCommandStrings.InvalidSliceName))]
    [InlineData("deploy --slice catalog --clear-cache", nameof(DeployCommandStrings.SliceCannotClearCache))]
    [InlineData("deploy --allow-dependency-changes", nameof(DeployCommandStrings.AllowDependencyChangesRequiresSlice))]
    public void DeployRejectsInvalidSliceArguments(string arguments, string resourceName)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        using var provider = CliTestHelper.CreateServiceCollection(workspace, outputHelper).BuildServiceProvider();
        var expected = DeployCommandStrings.ResourceManager.GetString(resourceName) ?? SharedCommandStrings.ResourceManager.GetString(resourceName);

        var result = provider.GetRequiredService<RootCommand>().Parse(arguments);

        Assert.Contains(result.Errors, error => error.Message == expected);
    }

    [Theory]
    [InlineData("\u00A0")]
    [InlineData("\v")]
    public void DeployRejectsSlicesThatContainOnlyWhitespace(string slice)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        using var provider = CliTestHelper.CreateServiceCollection(workspace, outputHelper).BuildServiceProvider();

        // An explicit selection that normalizes to nothing must not fall back to a full deployment.
        var result = provider.GetRequiredService<RootCommand>().Parse(["deploy", "--slice", slice]);

        Assert.Contains(result.Errors, error => error.Message == SharedCommandStrings.InvalidSliceName);
    }

    [Theory]
    [InlineData("publish --slice catalog")]
    [InlineData("destroy --slice catalog orders")]
    [InlineData("deploy -- --slice catalog")]
    public async Task OtherPipelineCommandsRejectSliceArguments(string arguments)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        using var provider = CliTestHelper.CreateServiceCollection(workspace, outputHelper).BuildServiceProvider();

        var exitCode = await provider.GetRequiredService<RootCommand>().Parse(arguments).InvokeAsync().DefaultTimeout();

        Assert.NotEqual(CliExitCodes.Success, exitCode);
    }

    [Fact]
    public async Task ScopedDeployListStepsPreviewsTheSlicePlanWithoutDeploying()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var target = Path.Combine(workspace.WorkspaceRoot.FullName, "AppHost.dll");
        File.WriteAllBytes(target, []);
        WriteHostingAssembly(Path.Combine(workspace.WorkspaceRoot.FullName, AppHostSliceCapability.HostingFileName), "3");
        var interactionService = new TestInteractionService();
        string[]? forwarded = null;
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.InteractionServiceFactory = _ => interactionService;
            options.ProjectLocatorFactory = _ => new TestProjectLocator();
            options.DotNetCliRunnerFactory = _ => new TestDotNetCliRunner
            {
                GetProjectItemsAndPropertiesAsyncCallback = (_, _, _, _, _) => CreateAppHostInformation(target),
                BuildAsyncCallback = (_, _, _, _) => 0,
                RunAppHostCommandAsyncCallback = async (_, _, _, args, _, backchannelCompletionSource, _, _) =>
                {
                    forwarded = args;
                    var completed = new TaskCompletionSource();
                    backchannelCompletionSource!.SetResult(new TestAppHostBackchannel
                    {
                        RequestStopAsyncCalled = completed,
                        GetPipelineStepsAsyncCallback = (_, _) => Task.FromResult(new GetPipelineStepsResponse
                        {
                            Steps =
                            [
                                new PipelineStepInfo { Name = "provision-cache", ResourceName = "cache", SliceScope = PipelineStepInfo.SliceScopeDependency },
                                new PipelineStepInfo { Name = "deploy-catalog", ResourceName = "catalog", DependsOn = ["provision-cache"], SliceScope = PipelineStepInfo.SliceScopeSelected }
                            ]
                        })
                    });
                    await completed.Task.DefaultTimeout();
                    return 0;
                }
            };
        });
        using var provider = services.BuildServiceProvider();

        var exitCode = await provider.GetRequiredService<RootCommand>()
            .Parse("deploy --slice catalog orders --list-steps --format json").InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Equal(["exec", target, "--operation", "publish", "--step", "deploy-slice", "--slice", "catalog,orders", "--operation", "inspect", "--list-steps", "true"], forwarded!);
        using var json = JsonDocument.Parse(Assert.Single(interactionService.DisplayedRawText).Text);
        Assert.Collection(json.RootElement.EnumerateArray(),
            step => Assert.Equal(PipelineStepInfo.SliceScopeDependency, step.GetProperty("sliceScope").GetString()),
            step => Assert.Equal(PipelineStepInfo.SliceScopeSelected, step.GetProperty("sliceScope").GetString()));
    }

    [Fact]
    public async Task ScopedDeployListStepsNeverLaunchesAnAppHostWithoutTheRuntimeProtocol()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var target = Path.Combine(workspace.WorkspaceRoot.FullName, "AppHost.dll");
        File.WriteAllBytes(target, []);
        WriteHostingAssembly(Path.Combine(workspace.WorkspaceRoot.FullName, AppHostSliceCapability.HostingFileName), "2");
        var launched = false;
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.ProjectLocatorFactory = _ => new TestProjectLocator();
            options.DotNetCliRunnerFactory = _ => new TestDotNetCliRunner
            {
                GetProjectItemsAndPropertiesAsyncCallback = (_, _, _, _, _) => CreateAppHostInformation(target),
                BuildAsyncCallback = (_, _, _, _) => 0,
                RunAppHostCommandAsyncCallback = (_, _, _, _, _, _, _, _) =>
                {
                    launched = true;
                    return Task.FromResult(0);
                }
            };
        });
        using var provider = services.BuildServiceProvider();

        var exitCode = await provider.GetRequiredService<RootCommand>().Parse("deploy --slice catalog --list-steps").InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.AppHostIncompatible, exitCode);
        Assert.False(launched);
    }

    [Theory]
    [InlineData("--step deploy")]
    [InlineData("Pipeline:Step=deploy")]
    public async Task ScopedDeployRejectsAnAppHostStepOverride(string stepOverride)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        using var provider = CliTestHelper.CreateServiceCollection(workspace, outputHelper).BuildServiceProvider();

        var exitCode = await provider.GetRequiredService<RootCommand>()
            .Parse($"deploy --slice catalog -- {stepOverride}").InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.InvalidCommand, exitCode);
    }

    [Theory]
    [InlineData("1")]
    [InlineData("2")]
    public async Task ScopedDeployNeverLaunchesAnAppHostWithoutTheRuntimeProtocol(string version)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var target = Path.Combine(workspace.WorkspaceRoot.FullName, "AppHost.dll");
        File.WriteAllBytes(target, []);
        var assemblyPath = Path.Combine(workspace.WorkspaceRoot.FullName, AppHostSliceCapability.HostingFileName);
        WriteHostingAssembly(assemblyPath, version);
        Assert.True(AppHostSliceCapability.IsSupported(assemblyPath, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, AppHostSliceCapability.RunVersion));
        var launched = false;
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.ProjectLocatorFactory = _ => new TestProjectLocator();
            options.DotNetCliRunnerFactory = _ => new TestDotNetCliRunner
            {
                GetProjectItemsAndPropertiesAsyncCallback = (_, _, _, _, _) => CreateAppHostInformation(target),
                BuildAsyncCallback = (_, _, _, _) => 0,
                RunAsyncCallback = (_, _, _, _, _, _, _, _, _) =>
                {
                    launched = true;
                    return Task.FromResult(0);
                },
                RunAppHostCommandAsyncCallback = (_, _, _, _, _, _, _, _) =>
                {
                    launched = true;
                    return Task.FromResult(0);
                }
            };
        });
        using var provider = services.BuildServiceProvider();

        var exitCode = await provider.GetRequiredService<RootCommand>().Parse("deploy --slice catalog").InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.AppHostIncompatible, exitCode);
        Assert.False(launched);
    }

    private static (int, JsonDocument) CreateAppHostInformation(string targetPath) => (0, JsonDocument.Parse(JsonSerializer.Serialize(new
    {
        Properties = new
        {
            IsAspireHost = "true",
            AspireHostingSDKVersion = VersionHelper.GetDefaultTemplateVersion(),
            TargetPath = targetPath,
            RunCommand = "old-apphost",
            RunArguments = "--step deploy"
        },
        Items = new { }
    })));

    private static void WriteHostingAssembly(string path, string sliceCapabilityVersion)
    {
        var metadata = new MetadataBuilder();
        var module = metadata.AddModule(0, metadata.GetOrAddString(AppHostSliceCapability.HostingFileName), metadata.GetOrAddGuid(Guid.NewGuid()), default, default);
        var assembly = metadata.AddAssembly(metadata.GetOrAddString(AppHostSliceCapability.HostingAssemblyName), new Version(1, 0), default, default, 0, AssemblyHashAlgorithm.None);
        var attributeType = metadata.AddTypeReference(module, metadata.GetOrAddString("System.Reflection"), metadata.GetOrAddString("AssemblyMetadataAttribute"));
        // Instance constructor: void .ctor(string key, string value).
        var signature = metadata.GetOrAddBlob(new byte[] { 0x20, 2, 1, 0x0e, 0x0e });
        var constructor = metadata.AddMemberReference(attributeType, metadata.GetOrAddString(".ctor"), signature);
        var attribute = new BlobBuilder();
        attribute.WriteUInt16(1);
        attribute.WriteSerializedString("Aspire.Hosting.Slices");
        attribute.WriteSerializedString(sliceCapabilityVersion);
        attribute.WriteUInt16(0);
        metadata.AddCustomAttribute(assembly, constructor, metadata.GetOrAddBlob(attribute));
        var image = new BlobBuilder();
        new ManagedPEBuilder(new PEHeaderBuilder(), new MetadataRootBuilder(metadata), new BlobBuilder()).Serialize(image);
        File.WriteAllBytes(path, image.ToArray());
    }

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
        var result = command.Parse("deploy");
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
        var result = command.Parse("deploy");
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
    public async Task DeployCommandIncludesDeployFlagInArguments()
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
        var result = command.Parse($"deploy --output-path {testOutputPath}");
        var exitCode = await result.InvokeAsync().DefaultTimeout();

        // Assert
        Assert.Equal(0, exitCode);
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
