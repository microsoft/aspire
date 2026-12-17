// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIREEXTENSION001

using System.Text.Json;
using Aspire.Hosting.Backchannel;
using Aspire.Hosting.Dcp;
using Aspire.Hosting.Dcp.Model;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aspire.Hosting.Tests.Dcp;

[Trait("Partition", "4")]
public class ExecutableLaunchPlanTests
{
    private const string HandshakeSalt = MsBuildNodeReuseIsolation.HandshakeSaltEnvironmentVariable;

    [Fact]
    public async Task ManagedBuildsShareWorkersWithinDcpRunButNotAcrossRuns()
    {
        var isolation = new MsBuildNodeReuseIsolation();
        isolation.StartDcpRun([new(HandshakeSalt, "inherited")]);
        var history = new SecretRedactionHistory();
        var parent = new ExecutableResource("app", "dotnet", ".");
        ExecutableResource[] builds =
        [
            new("__dotnet-project-build", "dotnet", "."),
            new("__dotnet-project-build-1", "dotnet", "."),
            new ProjectRebuilderResource("rebuilder", parent, Path.Combine(".", "app.csproj")),
        ];

        var rendered = new List<(RenderedModelResource<Executable> Resource, ExecutableLaunchPlan Plan)>();
        foreach (var build in builds)
        {
            rendered.Add(await RenderExecutableAsync(build, isolation, history));
        }

        var firstSalt = GetHandshakeSalt(rendered[0].Resource.DcpResource);
        Assert.StartsWith("inherited:", firstSalt, StringComparison.Ordinal);
        Assert.All(rendered, build => Assert.Equal(firstSalt, GetHandshakeSalt(build.Resource.DcpResource)));
        Assert.All(rendered, build => Assert.Equal(
            [$"--property:{HandshakeSalt}=inherited"],
            build.Resource.DcpResource.Spec.Args!));

        var customizedBuild = new ExecutableResource("__dotnet-project-build-2", "dotnet", ".");
        customizedBuild.Annotations.Add(new EnvironmentCallbackAnnotation((EnvironmentCallbackContext context) =>
            context.EnvironmentVariables[HandshakeSalt] = "custom"));
        var customized = await RenderExecutableAsync(customizedBuild, isolation, history);
        var customizedSalt = GetHandshakeSalt(customized.Resource.DcpResource);
        Assert.StartsWith("custom:", customizedSalt, StringComparison.Ordinal);
        Assert.NotEqual(firstSalt, customizedSalt);

        var (resource, plan) = rendered[0];
        ExecutableCreator.Render(resource, plan, null, isolation, history, NullLogger<ExecutableCreator>.Instance);
        Assert.Equal(firstSalt, GetHandshakeSalt(resource.DcpResource));

        isolation.StartDcpRun([new(HandshakeSalt, "inherited")]);
        ExecutableCreator.Render(resource, plan, null, isolation, history, NullLogger<ExecutableCreator>.Instance);
        var nextSalt = GetHandshakeSalt(resource.DcpResource);
        Assert.StartsWith("inherited:", nextSalt, StringComparison.Ordinal);
        Assert.NotEqual(firstSalt, nextSalt);
        Assert.Equal([$"--property:{HandshakeSalt}=inherited"], resource.DcpResource.Spec.Args!);
    }

    [Fact]
    public async Task ManagedBuildPinsEmptySaltPropertyWhenNoSaltIsConfigured()
    {
        var isolation = new MsBuildNodeReuseIsolation();
        isolation.StartDcpRun([]);
        var history = new SecretRedactionHistory();

        var rendered = await RenderExecutableAsync(new ExecutableResource("__dotnet-project-build", "dotnet", "."), isolation, history);

        Assert.StartsWith(":", GetHandshakeSalt(rendered.Resource.DcpResource), StringComparison.Ordinal);
        Assert.Equal([$"--property:{HandshakeSalt}="], rendered.Resource.DcpResource.Spec.Args!);
        Assert.Equal([GetHandshakeSalt(rendered.Resource.DcpResource)], history.AddValuesAndSnapshot([]));
    }

    [Fact]
    public async Task MissingIsolationKeepsManagedBuildEnvironmentAndArguments()
    {
        var history = new SecretRedactionHistory();
        var configured = new ExecutableResource("__dotnet-project-build", "dotnet", ".");
        configured.Annotations.Add(new EnvironmentCallbackAnnotation((EnvironmentCallbackContext context) =>
            context.EnvironmentVariables[HandshakeSalt] = "configured"));

        var configuredResult = await RenderExecutableAsync(configured, null, history);
        var inheritedResult = await RenderExecutableAsync(new ExecutableResource("__dotnet-project-build-1", "dotnet", "."), null, history);

        Assert.Equal("configured", GetHandshakeSalt(configuredResult.Resource.DcpResource));
        Assert.Null(configuredResult.Resource.DcpResource.Spec.Args);
        Assert.Empty(inheritedResult.Resource.DcpResource.Spec.Env!);
        Assert.Null(inheritedResult.Resource.DcpResource.Spec.Args);
        Assert.Empty(history.AddValuesAndSnapshot([]));
    }

    [Theory]
    [InlineData("custom")]
    [InlineData("")]
    public async Task ResourceSaltOverridesInheritedSaltAfterCachedCallbacks(string configuredSalt)
    {
        var isolation = new MsBuildNodeReuseIsolation();
        isolation.StartDcpRun([new(HandshakeSalt, "inherited")]);
        var history = new SecretRedactionHistory();
        var resource = new ExecutableResource("__dotnet-project-build", "dotnet", ".");
        var firstCallbackCount = 0;
        var lastCallbackCount = 0;
        resource.Annotations.Add(new EnvironmentCallbackAnnotation((EnvironmentCallbackContext context) =>
        {
            firstCallbackCount++;
            context.EnvironmentVariables[HandshakeSalt] = "first";
        }));
        resource.Annotations.Add(new EnvironmentCallbackAnnotation((EnvironmentCallbackContext context) =>
        {
            lastCallbackCount++;
            context.EnvironmentVariables[HandshakeSalt] = configuredSalt;
        }));

        var first = await RenderExecutableAsync(resource, isolation, history);
        var second = await RenderExecutableAsync(resource, isolation, history);
        var effectiveSalt = GetHandshakeSalt(second.Resource.DcpResource);

        Assert.Equal(1, firstCallbackCount);
        Assert.Equal(1, lastCallbackCount);
        Assert.StartsWith($"{configuredSalt}:", effectiveSalt, StringComparison.Ordinal);
        Assert.Equal(GetHandshakeSalt(first.Resource.DcpResource), effectiveSalt);
        Assert.Equal(configuredSalt, Assert.Single(second.Plan.EnvironmentVariables).Value);
        Assert.Contains(effectiveSalt, history.AddValuesAndSnapshot([]));
    }

    [Fact]
    public async Task DeferredSensitiveSaltIsRedactedAfterComposition()
    {
        var isolation = new MsBuildNodeReuseIsolation();
        isolation.StartDcpRun([]);
        var history = new SecretRedactionHistory();
        var secret = new ParameterResource("secret", _ => "secret-value", secret: true);
        var resource = new ExecutableResource("__dotnet-project-build", "dotnet", ".");
        resource.Annotations.Add(new EnvironmentCallbackAnnotation((EnvironmentCallbackContext context) =>
            context.EnvironmentVariables[HandshakeSalt] = ReferenceExpression.Create($"prefix-{secret}")));

        var rendered = await RenderExecutableAsync(resource, isolation, history);
        var effectiveSalt = GetHandshakeSalt(rendered.Resource.DcpResource);

        Assert.Equal("prefix-secret-value", Assert.Single(rendered.Plan.EnvironmentVariables).Value);
        Assert.StartsWith("prefix-secret-value:", effectiveSalt, StringComparison.Ordinal);
        Assert.Contains(effectiveSalt, history.AddValuesAndSnapshot([]));
    }

    [Fact]
    public async Task SaltNameUsesPlatformEnvironmentCasing()
    {
        var isolation = new MsBuildNodeReuseIsolation();
        var lowerCaseName = HandshakeSalt.ToLowerInvariant();
        isolation.StartDcpRun([new(lowerCaseName, "inherited")]);
        var history = new SecretRedactionHistory();
        var traversal = new ExecutableResource("__dotnet-project-build", "dotnet", ".");
        var direct = new ExecutableResource("__dotnet-project-build-1", "dotnet", ".");
        direct.Annotations.Add(new EnvironmentCallbackAnnotation((EnvironmentCallbackContext context) =>
            context.EnvironmentVariables[lowerCaseName] = "resource"));

        var traversalResult = await RenderExecutableAsync(traversal, isolation, history);
        var directResult = await RenderExecutableAsync(direct, isolation, history);

        Assert.StartsWith(OperatingSystem.IsWindows() ? "inherited:" : ":", GetHandshakeSalt(traversalResult.Resource.DcpResource), StringComparison.Ordinal);
        Assert.StartsWith(OperatingSystem.IsWindows() ? "resource:" : ":", GetHandshakeSalt(directResult.Resource.DcpResource), StringComparison.Ordinal);
        var names = directResult.Resource.DcpResource.Spec.Env!.Select(variable => variable.Name);
        string[] expectedNames = OperatingSystem.IsWindows() ? [HandshakeSalt] : [lowerCaseName, HandshakeSalt];
        Assert.Equal(expectedNames, names);
    }

    [Theory]
    [InlineData("app", "dotnet")]
    [InlineData("__dotnet-project-build", "other")]
    [InlineData("__dotnet-project-builder", "dotnet")]
    public async Task UnrelatedExecutablesKeepTheirEnvironment(string name, string command)
    {
        var resource = new ExecutableResource(name, command, ".");
        resource.Annotations.Add(new EnvironmentCallbackAnnotation((EnvironmentCallbackContext context) =>
            context.EnvironmentVariables[HandshakeSalt] = "original"));
        var history = new SecretRedactionHistory();

        var rendered = await RenderExecutableAsync(resource, new MsBuildNodeReuseIsolation(), history);

        Assert.Equal("original", GetHandshakeSalt(rendered.Resource.DcpResource));
        Assert.Empty(history.AddValuesAndSnapshot([]));
    }

    [Fact]
    public async Task OwnedLaunchToolArgumentsAreSeparatedFromIdeArguments()
    {
        var resource = new ExecutableResource("app", "tool", "/tmp");
        resource.Annotations.Add(new LaunchToolArgsCallbackAnnotation(
            static _ => Task.CompletedTask,
            owningLaunchConfigurationType: "test",
            showInCommandLine: true));
        resource.Annotations.Add(SupportsDebuggingAnnotation.Create(
            resource.Name,
            "test",
            static _ => Task.FromResult(new ExecutableLaunchConfiguration("test"))));
        var configurationValues =
            new Dictionary<string, string?>
            {
                [DcpExecutor.DebugSessionPortVar] = "12345",
                [KnownConfigNames.DebugSessionInfo] = JsonSerializer.Serialize(new RunSessionInfo
                {
                    ProtocolsSupported = ["test"],
                    SupportedLaunchConfigurations = ["test"]
                })
            };
        var configuration = CreateExecutionConfiguration(
            [("run", false), ("app-arg", false)],
            launchToolArgumentCount: 1);

        var plan = await ResolveLaunchPlanAsync(resource, configuration, configurationValues);

        Assert.Equal(ExecutableLaunchMechanism.Ide, plan.Mechanism);
        Assert.Equal(["app-arg"], plan.Arguments);
        Assert.Collection(
            plan.DisplayArguments,
            argument =>
            {
                Assert.Equal("run", argument.Value);
                Assert.Equal(ExecutableLaunchArgumentRole.LaunchTool, argument.Role);
                Assert.Null(argument.EffectiveArgumentIndex);
            },
            argument =>
            {
                Assert.Equal("app-arg", argument.Value);
                Assert.Equal(ExecutableLaunchArgumentRole.Application, argument.Role);
                Assert.Equal(0, argument.EffectiveArgumentIndex);
            });
        Assert.Single(plan.LaunchConfigurations);
    }

    [Fact]
    public async Task UnsupportedIdeCapabilitySelectsCompleteProcessPlan()
    {
        var resource = new ExecutableResource("app", "tool", "/tmp");
        resource.Annotations.Add(new LaunchToolArgsCallbackAnnotation(
            static _ => Task.CompletedTask,
            owningLaunchConfigurationType: "test",
            showInCommandLine: true));
        resource.Annotations.Add(SupportsDebuggingAnnotation.Create(
            resource.Name,
            "test",
            static _ => Task.FromResult(new ExecutableLaunchConfiguration("test"))));
        var configurationValues =
            new Dictionary<string, string?>
            {
                [DcpExecutor.DebugSessionPortVar] = "12345",
                [KnownConfigNames.DebugSessionInfo] = JsonSerializer.Serialize(new RunSessionInfo
                {
                    ProtocolsSupported = ["test"],
                    SupportedLaunchConfigurations = ["other"]
                })
            };
        var configuration = CreateExecutionConfiguration(
            [("run", false), ("app-arg", false)],
            launchToolArgumentCount: 1);

        var plan = await ResolveLaunchPlanAsync(resource, configuration, configurationValues);

        Assert.Equal(ExecutableLaunchMechanism.Process, plan.Mechanism);
        Assert.Equal(["run", "app-arg"], plan.Arguments);
        Assert.Empty(plan.LaunchConfigurations);
    }

    [Fact]
    public async Task SubstitutedProjectWithoutMetadataUsesProcessInDebugSession()
    {
        var resource = new ProjectResource("app");
        resource.Annotations.Remove(Assert.Single(resource.Annotations.OfType<ExecutableLaunchRecipeAnnotation>()));
        resource.Annotations.Add(new ExecutableAnnotation { Command = "dotnet", WorkingDirectory = "." });
        resource.Annotations.Add(new ExecutableLaunchRecipeAnnotation(DirectExecutableLaunchRecipe.Instance));
        var configurationValues = new Dictionary<string, string?>
        {
            [DcpExecutor.DebugSessionPortVar] = "12345",
            [KnownConfigNames.DebugSessionInfo] = JsonSerializer.Serialize(new RunSessionInfo
            {
                ProtocolsSupported = ["test"],
                SupportedLaunchConfigurations = ["project"]
            })
        };

        var plan = await ResolveLaunchPlanAsync(
            resource,
            CreateExecutionConfiguration([("tool", false), ("exec", false), ("app", false)]),
            configurationValues);

        Assert.Equal(ExecutableLaunchMechanism.Process, plan.Mechanism);
        Assert.Equal("dotnet", plan.Command);
        Assert.Equal(["tool", "exec", "app"], plan.Arguments);
        Assert.Empty(plan.LaunchConfigurations);
    }

    [Fact]
    public async Task ExternalBuildLaunchConfigurationWithoutProjectMetadataReportsActualType()
    {
        var resource = new ExecutableResource("app", "tool", "/tmp");
        resource.Annotations.Add(SupportsDebuggingAnnotation.Create(
            resource.Name,
            KnownLaunchConfigurationTypes.ProjectWithExternalBuild,
            static _ => Task.FromResult(new ProjectLaunchConfiguration { ProjectPath = "/tmp/app.csproj" })));
        var configurationValues =
            new Dictionary<string, string?>
            {
                [DcpExecutor.DebugSessionPortVar] = "12345",
                [KnownConfigNames.DebugSessionInfo] = JsonSerializer.Serialize(new RunSessionInfo
                {
                    ProtocolsSupported = ["test"],
                    SupportedLaunchConfigurations = [KnownLaunchConfigurationTypes.ProjectWithExternalBuild]
                })
            };

        var exception = await Assert.ThrowsAsync<FailedToApplyEnvironmentException>(
            () => ResolveLaunchPlanAsync(
                resource,
                CreateExecutionConfiguration([]),
                configurationValues));

        Assert.Equal(
            $"Resource 'app' declares \"{KnownLaunchConfigurationTypes.ProjectWithExternalBuild}\" debug launch support (WithDebugSupport) but has no project metadata. " +
            $"The \"{KnownLaunchConfigurationTypes.ProjectWithExternalBuild}\" launch configuration type is reserved for .NET project resources; use a resource that carries IProjectMetadata or a different launch configuration type.",
            exception.Message);
    }

    [Fact]
    public async Task LegacyProjectRecipeProducesCompleteProcessInvocation()
    {
        var projectPath = Path.Combine("tmp", "project.csproj");
        var resource = new ProjectResource("project");
        resource.Annotations.Add(new TestProjectMetadata(projectPath));

        var plan = await ResolveLaunchPlanAsync(
            resource,
            CreateExecutionConfiguration([]),
            []);

        Assert.Equal(ExecutableLaunchMechanism.Process, plan.Mechanism);
        Assert.Equal("dotnet", plan.Command);
        Assert.Equal(Path.GetDirectoryName(projectPath), plan.WorkingDirectory);
        var expectedArguments = new List<string> { "run", "--project", projectPath };
        if (new DistributedApplicationOptions().Configuration is { } configuration)
        {
            expectedArguments.AddRange(["--configuration", configuration]);
        }
        expectedArguments.Add("--no-launch-profile");
        Assert.Equal(expectedArguments, plan.Arguments);
        Assert.Empty(plan.DisplayArguments);
    }

    [Fact]
    public async Task CompatibilityProjectLaunchDoesNotWithholdInactiveOwnedToolArguments()
    {
        var resource = new ProjectResource("project");
        resource.Annotations.Add(new TestProjectMetadata("/tmp/project.csproj"));
        resource.Annotations.Add(new LaunchToolArgsCallbackAnnotation(
            static _ => Task.CompletedTask,
            owningLaunchConfigurationType: KnownLaunchConfigurationTypes.Project,
            showInCommandLine: true));
        resource.Annotations.Add(SupportsDebuggingAnnotation.Create(
            resource.Name,
            "custom",
            static _ => Task.FromResult(new ExecutableLaunchConfiguration("custom"))));
        var configurationValues =
            new Dictionary<string, string?>
            {
                [DcpExecutor.DebugSessionPortVar] = "12345"
            };
        var configuration = CreateExecutionConfiguration(
            [("run", false), ("app-arg", false)],
            launchToolArgumentCount: 1);

        var plan = await ResolveLaunchPlanAsync(resource, configuration, configurationValues);

        Assert.Equal(ExecutableLaunchMechanism.Ide, plan.Mechanism);
        Assert.Equal(["run", "app-arg"], plan.Arguments);
        Assert.Single(plan.LaunchConfigurations);
    }

    [Fact]
    public async Task AzureFunctionsCompatibilityLaunchInspectionAgreesWithRetainedProjectOwnedToolArguments()
    {
        // An IDE that advertises "project" but not "azure-functions" gets a synthesized compatibility project launch.
        // That launch is not a declared producer, so the plan keeps "project"-owned launch-tool arguments and the
        // inspection helpers must report the same ownership decision to integrations.
        var resource = new ProjectResource("functions");
        resource.Annotations.Add(new TestProjectMetadata("/tmp/functions.csproj"));
        resource.Annotations.Add(new LaunchToolArgsCallbackAnnotation(
            static _ => Task.CompletedTask,
            owningLaunchConfigurationType: KnownLaunchConfigurationTypes.Project,
            showInCommandLine: true));
        resource.Annotations.Add(SupportsDebuggingAnnotation.Create(
            resource.Name,
            "azure-functions",
            static _ => Task.FromResult(new ExecutableLaunchConfiguration("azure-functions"))));
        var configurationValues =
            new Dictionary<string, string?>
            {
                [DcpExecutor.DebugSessionPortVar] = "12345",
                [KnownConfigNames.DebugSessionInfo] = JsonSerializer.Serialize(new RunSessionInfo
                {
                    ProtocolsSupported = ["test"],
                    SupportedLaunchConfigurations = [KnownLaunchConfigurationTypes.Project]
                })
            };
        var inspectionConfiguration = new ConfigurationBuilder()
            .AddInMemoryCollection(configurationValues)
            .Build();
        var configuration = CreateExecutionConfiguration(
            [("run", false), ("app-arg", false)],
            launchToolArgumentCount: 1);

        Assert.True(resource.SupportsDebugging(inspectionConfiguration, out var ideLaunchAnnotation));
        Assert.Equal(KnownLaunchConfigurationTypes.Project, ideLaunchAnnotation.LaunchConfigurationType);
        Assert.False(resource.HasLaunchToolArgsOwnedBy(ideLaunchAnnotation));

        var plan = await ResolveLaunchPlanAsync(resource, configuration, configurationValues);

        Assert.Equal(ExecutableLaunchMechanism.Ide, plan.Mechanism);
        Assert.Equal(["run", "app-arg"], plan.Arguments);
    }

    [Fact]
    public void ForcedProcessProjectRetainsProjectLaunchMode()
    {
        var resource = new ProjectResource("project");
        resource.Annotations.Add(new ForceProcessExecutionAnnotation());
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [KnownConfigNames.DebugSessionRunMode] = ExecutableLaunchMode.Debug
            })
            .Build();
        var policy = new ExecutableLaunchPolicy(configuration);

        var decision = policy.Decide(resource);

        Assert.Equal(ExecutableLaunchMechanism.Process, decision.Mechanism);
        Assert.Equal(ExecutableLaunchMode.NoDebug, decision.LaunchMode);
        Assert.Equal(ExecutableLaunchMode.Debug, decision.ProjectLaunchMode);
    }

    [Fact]
    public void RendererAppliesPlanWithoutRuntimeFallback()
    {
        var resource = new ExecutableResource("app", "tool", "/tmp");
        var executable = Executable.Create("app-12345678", "stale-tool");
        executable.Spec.ExecutionType = ExecutionType.IDE;
        executable.Spec.FallbackExecutionTypes = [ExecutionType.Process];
        executable.Spec.Args = ["stale"];
        var renderedResource = new RenderedModelResource<Executable>(resource, executable);
        var plan = new ExecutableLaunchPlan(
            "tool",
            "/tmp",
            ExecutableLaunchMechanism.Process,
            ["app-arg"],
            [new("ENV", "value")],
            [],
            [new ExecutableLaunchArgument(
                "app-arg",
                isSensitive: false,
                executable: true,
                display: true,
                effectiveArgumentIndex: 0,
                role: ExecutableLaunchArgumentRole.Application)]);
        ExecutableCreator.Render(
            renderedResource,
            plan,
            pemCertificates: null,
            new MsBuildNodeReuseIsolation(),
            new SecretRedactionHistory(),
            NullLogger<ExecutableCreator>.Instance);

        Assert.Equal(ExecutionType.Process, executable.Spec.ExecutionType);
        Assert.Null(executable.Spec.FallbackExecutionTypes);
        Assert.Equal(["app-arg"], executable.Spec.Args);
        Assert.False(executable.Metadata.Annotations?.ContainsKey(Executable.LaunchConfigurationsAnnotation) is true);
        Assert.Collection(
            executable.Spec.Env!,
            variable =>
            {
                Assert.Equal("ENV", variable.Name);
                Assert.Equal("value", variable.Value);
            });
    }

    [Fact]
    public void RendererPreservesSensitivityForHiddenEffectiveArguments()
    {
        var resource = new ExecutableResource("app", "dotnet", "/tmp");
        var executable = Executable.Create("app-12345678", "stale-tool");
        var renderedResource = new RenderedModelResource<Executable>(resource, executable);
        var plan = new ExecutableLaunchPlan(
            "dotnet",
            "/tmp",
            ExecutableLaunchMechanism.Process,
            ["run", "--configuration", "resolved-secret"],
            [],
            [],
            [
                new("run", isSensitive: false, executable: true, display: false, effectiveArgumentIndex: 0, role: ExecutableLaunchArgumentRole.LaunchTool),
                new("--configuration", isSensitive: false, executable: true, display: false, effectiveArgumentIndex: 1, role: ExecutableLaunchArgumentRole.LaunchTool),
                new("resolved-secret", isSensitive: true, executable: true, display: false, effectiveArgumentIndex: 2, role: ExecutableLaunchArgumentRole.LaunchTool),
            ]);

        ExecutableCreator.Render(
            renderedResource,
            plan,
            pemCertificates: null,
            new MsBuildNodeReuseIsolation(),
            new SecretRedactionHistory(),
            NullLogger<ExecutableCreator>.Instance);

        Assert.True(executable.TryGetAnnotationAsObjectList<int>(
            Executable.SensitiveEffectiveArgumentIndexesAnnotation,
            out var sensitiveEffectiveArgumentIndexes));
        Assert.Equal([2], sensitiveEffectiveArgumentIndexes);
        Assert.True(executable.TryGetAnnotationAsObjectList<AppLaunchArgumentAnnotation>(
            CustomResource.ResourceAppArgsAnnotation,
            out var displayedArguments));
        Assert.Empty(displayedArguments);
    }

    [Fact]
    public async Task ResolverRejectsMultipleLaunchRecipes()
    {
        var resource = new ExecutableResource("app", "tool", "/tmp");
        resource.Annotations.Add(new ExecutableLaunchRecipeAnnotation(DirectExecutableLaunchRecipe.Instance));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => ResolveLaunchPlanAsync(
                resource,
                CreateExecutionConfiguration([]),
                []));

        Assert.Equal(
            "Resource 'app' must have exactly one executable launch recipe, but 2 were found.",
            exception.Message);
    }

    private static Task<ExecutableLaunchPlan> ResolveLaunchPlanAsync(
        IResource resource,
        IExecutionConfigurationResult executionConfiguration,
        IEnumerable<KeyValuePair<string, string?>> configurationValues)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(configurationValues)
            .Build();

        return ExecutableCreator.ResolveLaunchPlanAsync(
            resource,
            executionConfiguration,
            configuration,
            new DistributedApplicationOptions(),
            new ExecutableLaunchPolicy(configuration),
            NullLogger.Instance,
            CancellationToken.None);
    }

    private static async Task<(RenderedModelResource<Executable> Resource, ExecutableLaunchPlan Plan)> RenderExecutableAsync(
        ExecutableResource resource,
        MsBuildNodeReuseIsolation? isolation,
        SecretRedactionHistory history)
    {
        var executionConfiguration = await ExecutionConfigurationBuilder.Create(resource)
            .WithEnvironmentVariablesConfig()
            .BuildAsync(
                new DistributedApplicationExecutionContext(DistributedApplicationOperation.Run),
                NullLogger.Instance,
                TestContext.Current.CancellationToken);
        Assert.Null(executionConfiguration.Exception);
        var plan = await ResolveLaunchPlanAsync(resource, executionConfiguration, []);
        var rendered = new RenderedModelResource<Executable>(resource, Executable.Create(resource.Name, resource.Command));
        ExecutableCreator.Render(rendered, plan, null, isolation, history, NullLogger<ExecutableCreator>.Instance);
        return (rendered, plan);
    }

    private static string GetHandshakeSalt(Executable executable)
    {
        return Assert.Single(executable.Spec.Env!, variable => variable.Name == HandshakeSalt).Value!;
    }

    private static ExecutionConfigurationResult CreateExecutionConfiguration(
        IReadOnlyList<(string Value, bool IsSensitive)> arguments,
        int launchToolArgumentCount = 0)
    {
        IExecutionConfigurationData[] additionalData = launchToolArgumentCount > 0
            ? [new LaunchToolArgumentsData(launchToolArgumentCount, ShowInCommandLine: true)]
            : [];
        return new()
        {
            References = [],
            ArgumentsWithUnprocessed = arguments.Select(static argument =>
                ((object)argument.Value, argument.Value, argument.IsSensitive)),
            EnvironmentVariablesWithUnprocessed = [],
            AdditionalConfigurationData = additionalData,
            Exception = null
        };
    }

    private sealed class TestProjectMetadata(string projectPath) : IProjectMetadata
    {
        public string ProjectPath { get; } = projectPath;

        public LaunchSettings LaunchSettings { get; } = new();
    }
}
