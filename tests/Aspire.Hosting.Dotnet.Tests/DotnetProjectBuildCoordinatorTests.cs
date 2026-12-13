// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

extern alias HostingDotnet;
extern alias HostingCore;

#pragma warning disable ASPIREEXTENSION001, ASPIREPROJECTS001
#pragma warning disable ASPIRESLICES001 // Verifies slice selection scopes coordinated builds.
#pragma warning disable ASPIREPERSISTENCE001 // Covers eager builds for persistent .NET resources.

using System.IO.Compression;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Backchannel;
using Aspire.Hosting.Dcp;
using Aspire.Hosting.Dcp.Model;
using Aspire.Hosting.Dcp.Process;
using Aspire.Hosting.Eventing;
using Aspire.Hosting.Lifecycle;
using Aspire.Hosting.Orchestrator;
using Aspire.Hosting.Pipelines;
using Aspire.Hosting.Tests.Helpers;
using Aspire.Hosting.Tests.Dcp;
using Aspire.Hosting.Tests.Utils;
using Aspire.Hosting.Utils;
using Aspire.Shared.ConsoleLogs;
using Aspire.TestUtilities;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Testing;
using KnownProperties = HostingCore::Aspire.Dashboard.Model.KnownProperties;
using PathNormalizer = HostingDotnet::Aspire.Hosting.Utils.PathNormalizer;
using ProcessResult = HostingCore::Aspire.Hosting.Dcp.Process.ProcessResult;
using ProcessSpec = HostingCore::Aspire.Hosting.Dcp.Process.ProcessSpec;
using ProcessUtil = HostingCore::Aspire.Hosting.Dcp.Process.ProcessUtil;

namespace Aspire.Hosting.Dotnet.Tests;

public class DotnetProjectBuildCoordinatorTests(ITestOutputHelper outputHelper)
{
    private static string CoordinatedProjectBuildMode => OperatingSystem.IsWindows() ? "-mt:false" : "-mt";

    static DotnetProjectBuildCoordinatorTests()
    {
        EmptyFiles.FileExtensions.AddTextExtension("proj");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DuplicateFileAppsShareOneBuildResource(bool initiallySelected)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var selectedSlice = builder.AddSlice("selected");
        builder.Configuration["Aspire:Slice"] = "selected";
        builder.AddParameter("selected").WithSlices(selectedSlice);
        var filePath = Path.Combine(workspace.Path, "worker.cs");
        File.WriteAllText(filePath, "System.Console.WriteLine(\"Started\");");
        var first = builder.AddDotnetProject("first", filePath, options => options.ExcludeLaunchProfile = true);
        var second = builder.AddDotnetProject("second", filePath, options => options.ExcludeLaunchProfile = true);
        if (initiallySelected)
        {
            first.WithSlices(selectedSlice);
        }

        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var build = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        Assert.Equal([NormalizeProjectPath(filePath)], build.ProjectPaths);
        Assert.Equal(!initiallySelected, build.HasAnnotationOfType<ExplicitStartupAnnotation>());
        AssertBuildDependency(first.Resource, build);
        AssertBuildDependency(second.Resource, build);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SliceMetadataReportsActualCoordinatedBuildDecisions(bool selectFromCli)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var sink = new TestSink();
        builder.Services.AddSingleton<ILogger<SliceMetadataService>>(
            new TestLogger<SliceMetadataService>(new Microsoft.Extensions.Logging.Testing.TestLoggerFactory(sink, enabled: true)));
        var otherSlice = builder.AddSlice("other");
        builder.Configuration[selectFromCli ? "Aspire:CliSlice" : "Aspire:Slice"] = "selected";
        var sharedPath = CreateProject(workspace.Path, "Shared", "Shared.csproj");
        var deferredPath = CreateProject(workspace.Path, "Deferred", "Deferred.csproj");
        var persistentPath = CreateProject(workspace.Path, "Persistent", "Persistent.csproj");
        var selected = builder.AddDotnetProject("selected", sharedPath, options => options.ExcludeLaunchProfile = true);
        builder.AddSlice("selected", selected);
        builder.AddDotnetProject("shared", sharedPath, options => options.ExcludeLaunchProfile = true)
            .WithSlices(otherSlice);
        builder.AddDotnetProject("deferred", deferredPath, options => options.ExcludeLaunchProfile = true)
            .WithSlices(otherSlice);
        builder.AddDotnetProject("persistent", persistentPath, options => options.ExcludeLaunchProfile = true)
            .WithSlices(otherSlice)
            .WithPersistentLifetime()
            .WithExplicitStart();
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);
        var resources = app.Services.GetRequiredService<SliceMetadataService>().GetInformation().Resources;

        Assert.Equal(SliceBuildType.AtStartup, Assert.Single(resources, resource => resource.Name == "selected").BuildType);
        Assert.All(
            resources.Where(resource => resource.Name.StartsWith(DotnetProjectBuildCoordinator.BuildResourceName, StringComparison.Ordinal)),
            resource => Assert.True(resource.Hidden));
        Assert.Contains(resources, resource => resource.Name.StartsWith(DotnetProjectBuildCoordinator.BuildResourceName, StringComparison.Ordinal));
        Assert.False(Assert.Single(resources, resource => resource.Name == "selected").Hidden);
        var shared = Assert.Single(resources, resource => resource.Name == "shared");
        Assert.Equal(SliceBuildType.AtStartupShared, shared.BuildType);
        Assert.Equal("selected", shared.BuildSharedWith);
        Assert.Equal(SliceBuildType.OnFirstStart, Assert.Single(resources, resource => resource.Name == "deferred").BuildType);
        var persistent = Assert.Single(resources, resource => resource.Name == "persistent");
        Assert.Equal(SliceBuildType.AtStartupPersistent, persistent.BuildType);
        Assert.Null(persistent.BuildSharedWith);
        Assert.True(persistent.ExplicitStart);
        Assert.Equal(SliceExclusionReason.NotInSelectedSlice, persistent.ExclusionReason);
        Assert.Contains(
            "Project builds: at startup: selected; at startup (persistent): persistent; at startup (shared build): shared; on first start: deferred.",
            sink.Writes.Select(write => write.Message));

        var model = app.Services.GetRequiredService<DistributedApplicationModel>();
        Assert.Collection(
            GetBuildProperties(model, "selected"),
            property => Assert.Equal((KnownProperties.Resource.SliceBuild, (object?)"at-startup"), property));
        Assert.Collection(
            GetBuildProperties(model, "shared"),
            property => Assert.Equal((KnownProperties.Resource.SliceBuild, (object?)"at-startup-shared"), property),
            property => Assert.Equal((KnownProperties.Resource.SliceBuildSharedWith, (object?)"selected"), property));
        Assert.Collection(
            GetBuildProperties(model, "deferred"),
            property => Assert.Equal((KnownProperties.Resource.SliceBuild, (object?)"on-first-start"), property));
        Assert.Collection(
            GetBuildProperties(model, "persistent"),
            property => Assert.Equal((KnownProperties.Resource.SliceBuild, (object?)"at-startup-persistent"), property));

        static IEnumerable<(string Name, object? Value)> GetBuildProperties(DistributedApplicationModel model, string resourceName) =>
            SliceSnapshotProperties.AddSliceProperties(model.Resources.Single(resource => resource.Name == resourceName), [])
                .Where(property => property.Name is KnownProperties.Resource.SliceBuild or KnownProperties.Resource.SliceBuildSharedWith)
                .Select(property => (property.Name, property.Value));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeferredBuildHelperMetadataDoesNotReportCoordinatorExplicitStart(bool hasInitialProject)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var selectedSlice = builder.AddSlice("selected");
        var otherSlice = builder.AddSlice("other");
        builder.Configuration["Aspire:Slice"] = "selected";
        builder.AddParameter("anchor", "value").WithSlices(selectedSlice);
        if (hasInitialProject)
        {
            var selectedPath = CreateProject(workspace.Path, "Selected", "Selected.csproj");
            builder.AddDotnetProject("selected", selectedPath, options => options.ExcludeLaunchProfile = true)
                .WithSlices(selectedSlice);
        }
        var deferredPath = CreateProject(workspace.Path, "Deferred", "Deferred.csproj");
        builder.AddDotnetProject("deferred", deferredPath, options => options.ExcludeLaunchProfile = true)
            .WithSlices(otherSlice);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var build = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>(),
            resource => resource.ProjectPaths.SequenceEqual([NormalizeProjectPath(deferredPath)]));
        Assert.True(build.HasAnnotationOfType<ExplicitStartupAnnotation>());
        var metadata = app.Services.GetRequiredService<SliceMetadataService>();
        var initialInfo = Assert.Single(metadata.GetInformation().Resources, resource => resource.Name == build.Name);
        Assert.Equal(SliceBuildType.OnFirstStart, initialInfo.BuildType);
        Assert.False(initialInfo.ExplicitStart);

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var repeatedInfo = Assert.Single(metadata.GetInformation().Resources, resource => resource.Name == build.Name);
        Assert.True(build.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.Equal(SliceBuildType.OnFirstStart, repeatedInfo.BuildType);
        Assert.False(repeatedInfo.ExplicitStart);
    }

    [Fact]
    public async Task FileAppSymlinkAliasKeepsItsOwnBuildAndCachePath()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var selectedSlice = builder.AddSlice("selected");
        builder.Configuration["Aspire:Slice"] = "selected";
        var directory = Directory.CreateDirectory(Path.Combine(workspace.Path, "worker")).FullName;
        var filePath = Path.Combine(directory, "worker.cs");
        File.WriteAllText(filePath, "System.Console.WriteLine(\"Started\");");
        var aliasPath = CreateFileAppPathAlias(filePath, "symlink");
        var selected = builder.AddDotnetProject("selected", filePath, options => options.ExcludeLaunchProfile = true)
            .WithSlices(selectedSlice);
        var deferred = builder.AddDotnetProject("deferred", aliasPath, options => options.ExcludeLaunchProfile = true);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var builds = builder.Resources.OfType<DotnetProjectBuildResource>().ToArray();
        Assert.Equal(2, builds.Length);
        var selectedBuild = Assert.Single(builds, build => build.ProjectPaths.SequenceEqual([filePath]));
        var deferredBuild = Assert.Single(builds, build => build.ProjectPaths.SequenceEqual([aliasPath]));
        Assert.False(selectedBuild.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.True(deferredBuild.HasAnnotationOfType<ExplicitStartupAnnotation>());
        AssertBuildDependency(selected.Resource, selectedBuild);
        AssertBuildDependency(deferred.Resource, deferredBuild);
        Assert.Contains(filePath, await ArgumentEvaluator.GetArgumentListAsync(selected.Resource, app.Services));
        Assert.Contains(aliasPath, await ArgumentEvaluator.GetArgumentListAsync(deferred.Resource, app.Services));
    }

    [Fact]
    public async Task DifferentConfigurationsOfOneProjectRemainIndependentForLaunchSelection()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var selectedSlice = builder.AddSlice("selected");
        builder.Configuration["Aspire:Slice"] = "selected";
        var projectPath = CreateProject(workspace.Path, "Worker", "Worker.csproj");
        builder.Configuration["AppHost:BuildConfiguration"] = "Debug";
        var selected = builder.AddDotnetProject("selected", projectPath, options => options.ExcludeLaunchProfile = true)
            .WithSlices(selectedSlice);
        builder.Configuration["AppHost:BuildConfiguration"] = "Release";
        var deferred = builder.AddDotnetProject("deferred", projectPath, options => options.ExcludeLaunchProfile = true);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var builds = builder.Resources.OfType<DotnetProjectBuildResource>().ToArray();
        Assert.Equal(2, builds.Length);
        var selectedBuild = Assert.Single(builds, build => build.BuildConfiguration == "Debug");
        var deferredBuild = Assert.Single(builds, build => build.BuildConfiguration == "Release");
        Assert.False(selectedBuild.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.True(deferredBuild.HasAnnotationOfType<ExplicitStartupAnnotation>());
        AssertBuildDependency(selected.Resource, selectedBuild);
        AssertBuildDependency(deferred.Resource, deferredBuild);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SelectedAndExcludedDuplicateProjectsRejectProjectSpecificBuildEnvironment(bool selectedHasBuildEnvironment)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var selectedSlice = builder.AddSlice("selected");
        var otherSlice = builder.AddSlice("other");
        builder.Configuration["Aspire:Slice"] = "selected";
        var projectPath = CreateProject(workspace.Path, "Worker", "Worker.csproj");
        var selected = builder.AddDotnetProject("selected", projectPath, options => options.ExcludeLaunchProfile = true)
            .WithSlices(selectedSlice);
        var excluded = builder.AddDotnetProject("excluded", projectPath, options => options.ExcludeLaunchProfile = true)
            .WithSlices(otherSlice);
        (selectedHasBuildEnvironment ? selected : excluded).WithBuildEnvironment("BUILD_FLAVOR", "custom");
        await using var app = builder.Build();

        var exception = await Assert.ThrowsAsync<DistributedApplicationException>(
            () => app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken));

        Assert.Contains("registered multiple times", exception.Message, StringComparison.Ordinal);
        Assert.Contains("'selected'", exception.Message, StringComparison.Ordinal);
        Assert.Contains("'excluded'", exception.Message, StringComparison.Ordinal);
        Assert.Contains("project-specific build environment", exception.Message, StringComparison.Ordinal);
        Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
    }

    [Theory]
    [InlineData("other", "selected", true)]
    [InlineData("selected", "other", false)]
    public async Task BeforeStartFinalActionMembershipDeterminesProjectAndBuildSelection(
        string initialGroup,
        string finalGroup,
        bool selected)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var selectedSlice = builder.AddSlice("selected");
        var otherSlice = builder.AddSlice("other");
        builder.Configuration["Aspire:Slice"] = "selected";
        builder.AddParameter("anchor", "value").WithSlices(selectedSlice);
        var projectPath = CreateProject(workspace.Path, "Worker", "Worker.csproj");
        var project = builder.AddDotnetProject("worker", projectPath, options => options.ExcludeLaunchProfile = true)
            .WithSlices(initialGroup == "selected" ? selectedSlice : otherSlice);
        builder.Pipeline.WithFinalAction(
            WellKnownPipelineSteps.BeforeStart,
            _ =>
            {
                var previous = Assert.Single(project.Resource.Annotations.OfType<SliceMembershipAnnotation>());
                project.Resource.Annotations.Remove(previous);
                project.WithSlices(finalGroup == "selected" ? selectedSlice : otherSlice);
                return Task.CompletedTask;
            });
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        Assert.Equal(!selected, project.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        var build = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        Assert.Equal(!selected, build.HasAnnotationOfType<ExplicitStartupAnnotation>());
        AssertBuildDependency(project.Resource, build);
        var information = app.Services.GetRequiredService<SliceMetadataService>().GetInformation().Resources;
        var projectInfo = Assert.Single(information, resource => resource.Name == "worker");
        Assert.Equal(selected ? SliceBuildType.AtStartup : SliceBuildType.OnFirstStart, projectInfo.BuildType);
        Assert.Equal(!selected ? SliceExclusionReason.NotInSelectedSlice : SliceExclusionReason.None, projectInfo.ExclusionReason);
    }

    [Theory]
    [InlineData("selected", "other", false, false)]
    [InlineData("other", "selected", false, false)]
    [InlineData("selected", "selected", false, true)]
    [InlineData("selected", "selected", true, false)]
    public async Task RepeatedFinalizationRejectsChangedProjectClassificationAndPreservesPlan(
        string initialGroup,
        string finalGroup,
        bool initiallyExplicit,
        bool finallyExplicit)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var selectedSlice = builder.AddSlice("selected");
        var otherSlice = builder.AddSlice("other");
        builder.Configuration["Aspire:Slice"] = "selected";
        builder.AddParameter("anchor", "value").WithSlices(selectedSlice);
        var projectPath = CreateProject(workspace.Path, "Worker", "Worker.csproj");
        var project = builder.AddDotnetProject("worker", projectPath, options => options.ExcludeLaunchProfile = true)
            .WithSlices(initialGroup == "selected" ? selectedSlice : otherSlice);
        if (initiallyExplicit)
        {
            project.WithExplicitStart();
        }
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var build = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        var metadata = app.Services.GetRequiredService<SliceMetadataService>();
        var initialInfo = Assert.Single(metadata.GetInformation().Resources, resource => resource.Name == "worker");
        var initiallyExcluded = initialGroup != "selected";
        var initialDisposition = initiallyExcluded || initiallyExplicit
            ? SliceBuildType.OnFirstStart
            : SliceBuildType.AtStartup;
        Assert.Equal([initialGroup], initialInfo.Slices);
        Assert.Equal(initiallyExcluded ? SliceExclusionReason.NotInSelectedSlice : SliceExclusionReason.None, initialInfo.ExclusionReason);
        Assert.Equal(initiallyExplicit, initialInfo.ExplicitStart);
        Assert.Equal(initialDisposition, initialInfo.BuildType);
        Assert.Equal(initialDisposition == SliceBuildType.OnFirstStart, build.HasAnnotationOfType<ExplicitStartupAnnotation>());
        AssertBuildDependency(project.Resource, build);

        if (initialGroup != finalGroup)
        {
            var membership = Assert.Single(project.Resource.Annotations.OfType<SliceMembershipAnnotation>());
            project.Resource.Annotations.Remove(membership);
            project.WithSlices(finalGroup == "selected" ? selectedSlice : otherSlice);
        }
        if (initiallyExplicit != finallyExplicit)
        {
            if (finallyExplicit)
            {
                project.WithExplicitStart();
            }
            else
            {
                var explicitStart = Assert.Single(project.Resource.Annotations.OfType<ExplicitStartupAnnotation>());
                project.Resource.Annotations.Remove(explicitStart);
            }
        }
        var memberships = project.Resource.Annotations.OfType<SliceMembershipAnnotation>().ToArray();
        var projectStarts = project.Resource.Annotations.OfType<ExplicitStartupAnnotation>().ToArray();
        var buildStarts = build.Annotations.OfType<ExplicitStartupAnnotation>().ToArray();

        var exception = await Assert.ThrowsAsync<DistributedApplicationException>(
            () => app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken));

        Assert.Contains("worker", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("build plan", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(memberships, project.Resource.Annotations.OfType<SliceMembershipAnnotation>());
        Assert.Equal(projectStarts, project.Resource.Annotations.OfType<ExplicitStartupAnnotation>());
        Assert.Equal(buildStarts, build.Annotations.OfType<ExplicitStartupAnnotation>());
        Assert.Same(build, Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>()));
        AssertBuildDependency(project.Resource, build);
        var retainedInfo = Assert.Single(metadata.GetInformation().Resources, resource => resource.Name == "worker");
        Assert.Equal([initialGroup], retainedInfo.Slices);
        Assert.Equal(initiallyExcluded ? SliceExclusionReason.NotInSelectedSlice : SliceExclusionReason.None, retainedInfo.ExclusionReason);
        Assert.Equal(initiallyExplicit, retainedInfo.ExplicitStart);
        Assert.Equal(initialDisposition, retainedInfo.BuildType);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedPartialBuildPlanAllowsSelectionOrMembershipChangeBeforeRetry(bool changeSelection)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var firstSlice = builder.AddSlice("first");
        var secondSlice = builder.AddSlice("second");
        builder.Configuration["Aspire:Slice"] = "first";
        var firstPath = CreateProject(workspace.Path, "First", "First.csproj");
        var secondPath = CreateProject(workspace.Path, "Second", "Second.csproj");
        var first = builder.AddDotnetProject("first", firstPath, options => options.ExcludeLaunchProfile = true)
            .WithSlices(firstSlice);
        var second = builder.AddDotnetProject("second", secondPath, options => options.ExcludeLaunchProfile = true)
            .WithSlices(secondSlice);
        var conflict = new ParameterResource($"{DotnetProjectBuildCoordinator.BuildResourceName}-2", _ => "conflict");
        conflict.Annotations.Add(NameValidationPolicyAnnotation.None);
        builder.AddResource(conflict);
        await using var app = builder.Build();

        var exception = await Assert.ThrowsAsync<DistributedApplicationException>(
            () => app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken));

        Assert.Contains(conflict.Name, exception.Message, StringComparison.Ordinal);
        Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        Assert.True(builder.Resources.Remove(conflict));
        if (changeSelection)
        {
            builder.Configuration["Aspire:Slice"] = "second";
        }
        else
        {
            first.Resource.Annotations.Remove(Assert.Single(first.Resource.Annotations.OfType<SliceMembershipAnnotation>()));
            second.Resource.Annotations.Remove(Assert.Single(second.Resource.Annotations.OfType<SliceMembershipAnnotation>()));
            first.WithSlices(secondSlice);
            second.WithSlices(firstSlice);
        }

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var builds = builder.Resources.OfType<DotnetProjectBuildResource>().ToArray();
        Assert.Equal(2, builds.Length);
        var firstBuild = Assert.Single(builds, build => build.ProjectPaths.SequenceEqual([NormalizeProjectPath(firstPath)]));
        var secondBuild = Assert.Single(builds, build => build.ProjectPaths.SequenceEqual([NormalizeProjectPath(secondPath)]));
        Assert.True(first.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.True(firstBuild.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.False(second.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.False(secondBuild.HasAnnotationOfType<ExplicitStartupAnnotation>());
        AssertBuildDependency(first.Resource, firstBuild);
        AssertBuildDependency(second.Resource, secondBuild);
        var information = app.Services.GetRequiredService<SliceMetadataService>().GetInformation();
        Assert.Equal([changeSelection ? "second" : "first"], information.SelectedSlices);
        var firstInfo = Assert.Single(information.Resources, resource => resource.Name == "first");
        var secondInfo = Assert.Single(information.Resources, resource => resource.Name == "second");
        Assert.Equal(SliceBuildType.OnFirstStart, firstInfo.BuildType);
        Assert.Equal(SliceExclusionReason.NotInSelectedSlice, firstInfo.ExclusionReason);
        Assert.Equal(SliceBuildType.AtStartup, secondInfo.BuildType);
        Assert.Equal(SliceExclusionReason.None, secondInfo.ExclusionReason);
    }

    [Fact]
    public async Task SelectingSliceAfterNoGroupBuildPlanMaterializationFailsClearly()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var selectedSlice = builder.AddSlice("selected");
        var otherSlice = builder.AddSlice("other");
        builder.Configuration["Aspire:Slice"] = null;
        var selectedPath = CreateProject(workspace.Path, "Selected", "Selected.csproj");
        var otherPath = CreateProject(workspace.Path, "Other", "Other.csproj");
        builder.AddDotnetProject("selected", selectedPath, options => options.ExcludeLaunchProfile = true)
            .WithSlices(selectedSlice);
        builder.AddDotnetProject("other", otherPath, options => options.ExcludeLaunchProfile = true)
            .WithSlices(otherSlice);
        var selectionChangedAfterMaterialization = false;
        builder.Pipeline.WithFinalAction(
            WellKnownPipelineSteps.BeforeStart,
            async context =>
            {
                var coordinator = context.Services.GetRequiredService<DotnetProjectBuildCoordinator.CoordinatorState>();
                await coordinator.MaterializeBuildPlan(context.Model, context.Services);
                var build = Assert.Single(context.Model.Resources.OfType<DotnetProjectBuildResource>());
                Assert.Equal([NormalizeProjectPath(selectedPath), NormalizeProjectPath(otherPath)], build.ProjectPaths);
                builder.Configuration["Aspire:Slice"] = "selected";
                selectionChangedAfterMaterialization = true;
            });
        await using var app = builder.Build();

        var exception = await Assert.ThrowsAsync<DistributedApplicationException>(
            () => app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken));

        Assert.True(selectionChangedAfterMaterialization);
        Assert.Contains("slice", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("build plan", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    [RequiresTools(["dotnet"])]
    public async Task ColdStartOfSymlinkedFileAppBuildsItsOwnCache()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var sharedProject = CreateSharedProject(workspace.Path);
        var filePath = CreateFileApp(workspace.Path, "Worker", sharedProject);
        var aliasPath = CreateFileAppPathAlias(filePath, "symlink");
        var selectedSentinel = Path.Combine(workspace.Path, "selected-ran.txt");
        var deferredSentinel = Path.Combine(workspace.Path, "deferred-ran.txt");
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper).WithResourceCleanUp(true);
        var selectedSlice = builder.AddSlice("selected");
        builder.Configuration["Aspire:Slice"] = "selected";
        builder.AddDotnetProject("selected", filePath, options => options.ExcludeLaunchProfile = true)
            .WithArgs(selectedSentinel)
            .WithSlices(selectedSlice);
        builder.AddDotnetProject("deferred", aliasPath, options => options.ExcludeLaunchProfile = true)
            .WithArgs(deferredSentinel);
        await using var app = builder.Build();

        using var timeout = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan);
        await app.StartAsync(timeout.Token);
        await app.ResourceNotifications.WaitForResourceAsync("selected", KnownResourceStates.Finished, timeout.Token);
        Assert.Equal("shared", File.ReadAllText(selectedSentinel));
        Assert.False(File.Exists(deferredSentinel));

        var orchestrator = app.Services.GetRequiredService<ApplicationOrchestratorProxy>();
        await StartColdAsync(app, orchestrator, builder, "deferred", timeout.Token);

        Assert.Equal("shared", File.ReadAllText(deferredSentinel));
        Assert.Equal(["build", "build"], File.ReadAllLines(GetBuildCountPath(sharedProject)));
        await app.StopAsync(timeout.Token);
    }

    [Fact]
    [RequiresTools(["dotnet"])]
    public async Task ColdStartOfDifferentConfigurationBuildsItsOwnOutput()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var sharedProject = CreateSharedProject(workspace.Path);
        var projectPath = CreateConsoleProject(workspace.Path, "Worker", sharedProject);
        var selectedSentinel = Path.Combine(workspace.Path, "selected-ran.txt");
        var deferredSentinel = Path.Combine(workspace.Path, "deferred-ran.txt");
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper).WithResourceCleanUp(true);
        var selectedSlice = builder.AddSlice("selected");
        builder.Configuration["Aspire:Slice"] = "selected";
        builder.Configuration["AppHost:BuildConfiguration"] = "Debug";
        builder.AddDotnetProject("selected", projectPath, options => options.ExcludeLaunchProfile = true)
            .WithArgs(selectedSentinel)
            .WithSlices(selectedSlice);
        builder.Configuration["AppHost:BuildConfiguration"] = "Release";
        builder.AddDotnetProject("deferred", projectPath, options => options.ExcludeLaunchProfile = true)
            .WithArgs(deferredSentinel);
        await using var app = builder.Build();

        using var timeout = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan);
        await app.StartAsync(timeout.Token);
        await app.ResourceNotifications.WaitForResourceAsync("selected", KnownResourceStates.Finished, timeout.Token);
        Assert.Equal("shared", File.ReadAllText(selectedSentinel));
        Assert.False(File.Exists(deferredSentinel));
        Assert.Single(File.ReadAllLines(GetBuildCountPath(projectPath)));

        var orchestrator = app.Services.GetRequiredService<ApplicationOrchestratorProxy>();
        await StartColdAsync(app, orchestrator, builder, "deferred", timeout.Token);

        Assert.Equal("shared", File.ReadAllText(deferredSentinel));
        Assert.Equal(["build", "build"], File.ReadAllLines(GetBuildCountPath(projectPath)));
        Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(projectPath)!, "bin", "Debug", "net10.0", "Worker.dll")));
        Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(projectPath)!, "bin", "Release", "net10.0", "Worker.dll")));
        await app.StopAsync(timeout.Token);
    }

    [Fact]
    [RequiresTools(["dotnet"])]
    public async Task CompletionRequestedBeforeStartupBuildsDeferredResourceWithoutStartingIt()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var sharedProject = CreateSharedProject(workspace.Path);
        var projectPath = CreateConsoleProject(workspace.Path, "Worker", sharedProject);
        var sentinel = Path.Combine(workspace.Path, "worker-ran.txt");
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper).WithResourceCleanUp(true);
        var selectedSlice = builder.AddSlice("selected");
        builder.Configuration["Aspire:Slice"] = "selected";
        builder.AddParameter("selected", "value").WithSlices(selectedSlice);
        var worker = builder.AddDotnetProject("worker", projectPath, options => options.ExcludeLaunchProfile = true)
            .WithArgs(sentinel);
        await using var app = builder.Build();

        using var timeout = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan);
        var completion = Assert.Single(worker.Resource.Annotations.OfType<DotnetProgramBuildCompletionAnnotation>());
        var wait = completion.Callback(app.Services, timeout.Token);
        Assert.False(wait.IsCompleted);

        await app.StartAsync(timeout.Token);
        await wait;

        Assert.Single(File.ReadAllLines(GetBuildCountPath(projectPath)));
        Assert.False(File.Exists(sentinel));
        await app.StopAsync(timeout.Token);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [RequiresTools(["dotnet"])]
    public async Task SliceSelectionPreservesAutomaticCoordinatedBuild(bool separateBuildEnvironment)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var sharedProject = CreateSharedProject(workspace.Path);
        var apiProject = CreateConsoleProject(workspace.Path, "Api", sharedProject);
        var workerProject = CreateConsoleProject(workspace.Path, "Worker", sharedProject);
        var apiSentinel = Path.Combine(workspace.Path, "api-ran.txt");
        var workerSentinel = Path.Combine(workspace.Path, "worker-ran.txt");
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path, outputHelper).WithResourceCleanUp(true);
        var catalogSlice = builder.AddSlice("catalog");
        var basketSlice = builder.AddSlice("basket");
        builder.Configuration["Aspire:Slice"] = "catalog";
        var api = builder.AddDotnetProject("api", apiProject, options => options.ExcludeLaunchProfile = true)
            .WithArgs(apiSentinel).WithSlices(catalogSlice);
        var worker = builder.AddDotnetProject("worker", workerProject, options => options.ExcludeLaunchProfile = true)
            .WithArgs(workerSentinel).WithSlices(basketSlice);
        if (separateBuildEnvironment)
        {
            worker.WithBuildEnvironment("BUILD_FLAVOR", "worker");
        }
        await using var app = builder.Build();

        using (var startup = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan))
        {
            await app.StartAsync(startup.Token);
        }
        var builds = builder.Resources.OfType<DotnetProjectBuildResource>().ToArray();
        Assert.Equal(["__dotnet-project-build", "__dotnet-project-build-2"], builds.Select(build => build.Name));
        Assert.All(builds, build =>
        {
            Assert.True(build.HasAnnotationOfType<ExcludeFromSliceSelectionAnnotation>());
        });
        var apiBuild = Assert.Single(builds, build =>
            build.ProjectPaths.SequenceEqual([NormalizeProjectPath(apiProject)]));
        var workerBuild = Assert.Single(builds, build =>
            build.ProjectPaths.SequenceEqual([NormalizeProjectPath(workerProject)]));
        Assert.False(apiBuild.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.True(workerBuild.HasAnnotationOfType<ExplicitStartupAnnotation>());
        AssertBuildDependency(api.Resource, apiBuild);
        AssertBuildDependency(worker.Resource, workerBuild);
        Assert.False(api.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.True(worker.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.All(builder.Resources.Where(resource => resource is not DotnetProjectBuildResource),
            resource => Assert.False(resource.HasAnnotationOfType<ExcludeFromSliceSelectionAnnotation>()));
        using (var completion = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan))
        {
            await app.ResourceNotifications.WaitForResourceAsync("api", KnownResourceStates.Finished, completion.Token);
        }
        using (var shutdown = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan))
        {
            await app.StopAsync(shutdown.Token);
        }

        Assert.Equal("shared", File.ReadAllText(apiSentinel));
        Assert.False(File.Exists(workerSentinel));
        Assert.Single(File.ReadAllLines(GetBuildCountPath(sharedProject)));
        Assert.Single(File.ReadAllLines(GetBuildCountPath(apiProject)));
        Assert.False(File.Exists(GetBuildCountPath(workerProject)));
    }

    [Fact]
    [RequiresTools(["dotnet"])]
    public async Task ColdStartOfExcludedProjectBuildsBeforeRunning()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var sharedProject = CreateSharedProject(workspace.Path);
        var apiProject = CreateConsoleProject(workspace.Path, "Api", sharedProject);
        var workerProject = CreateConsoleProject(workspace.Path, "Worker", sharedProject);
        var apiSentinel = Path.Combine(workspace.Path, "api-ran.txt");
        var workerSentinel = Path.Combine(workspace.Path, "worker-ran.txt");
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper).WithResourceCleanUp(true);
        var catalogSlice = builder.AddSlice("catalog");
        var basketSlice = builder.AddSlice("basket");
        builder.Configuration["Aspire:Slice"] = "catalog";
        builder.AddDotnetProject("api", apiProject, options => options.ExcludeLaunchProfile = true)
            .WithArgs(apiSentinel)
            .WithSlices(catalogSlice);
        builder.AddDotnetProject("worker", workerProject, options => options.ExcludeLaunchProfile = true)
            .WithArgs(workerSentinel)
            .WithSlices(basketSlice);
        await using var app = builder.Build();

        using (var startup = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan))
        {
            await app.StartAsync(startup.Token);
        }
        using (var apiCompletion = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan))
        {
            await app.ResourceNotifications.WaitForResourceAsync("api", KnownResourceStates.Finished, apiCompletion.Token);
        }

        Assert.True(File.Exists(apiSentinel));
        Assert.False(File.Exists(workerSentinel));
        Assert.False(File.Exists(GetBuildCountPath(workerProject)));

        using (var coldStart = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan))
        {
            var orchestrator = app.Services.GetRequiredService<ApplicationOrchestratorProxy>();
            var worker = builder.Resources.Single(resource => resource.Name == "worker");
            Assert.True(worker.TryGetInstances(out var workerInstances));
            await orchestrator.StartResourceAsync(workerInstances[0].Name, coldStart.Token);
            await app.ResourceNotifications.WaitForResourceAsync("worker", KnownResourceStates.Finished, coldStart.Token);
        }

        Assert.True(File.Exists(workerSentinel));
        Assert.Single(File.ReadAllLines(GetBuildCountPath(workerProject)));

        using var shutdown = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan);
        await app.StopAsync(shutdown.Token);
    }

    [Fact]
    [RequiresTools(["dotnet"])]
    public async Task ConcurrentColdStartsOfDuplicateRegistrationsShareOneBuild()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var sharedProject = CreateSharedProject(workspace.Path);
        var apiProject = CreateConsoleProject(workspace.Path, "Api", sharedProject);
        var workerProject = CreateConsoleProject(workspace.Path, "Worker", sharedProject);
        var apiSentinel = Path.Combine(workspace.Path, "api-ran.txt");
        var firstSentinel = Path.Combine(workspace.Path, "worker1-ran.txt");
        var secondSentinel = Path.Combine(workspace.Path, "worker2-ran.txt");
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper).WithResourceCleanUp(true);
        var catalogSlice = builder.AddSlice("catalog");
        var basketSlice = builder.AddSlice("basket");
        builder.Configuration["Aspire:Slice"] = "catalog";
        builder.AddDotnetProject("api", apiProject, options => options.ExcludeLaunchProfile = true)
            .WithArgs(apiSentinel)
            .WithSlices(catalogSlice);
        builder.AddDotnetProject("worker1", workerProject, options => options.ExcludeLaunchProfile = true)
            .WithArgs(firstSentinel)
            .WithSlices(basketSlice);
        builder.AddDotnetProject("worker2", workerProject, options => options.ExcludeLaunchProfile = true)
            .WithArgs(secondSentinel)
            .WithSlices(basketSlice);
        await using var app = builder.Build();

        using var timeout = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan);
        await app.StartAsync(timeout.Token);
        await app.ResourceNotifications.WaitForResourceAsync("api", KnownResourceStates.Finished, timeout.Token);
        Assert.False(File.Exists(GetBuildCountPath(workerProject)));

        var orchestrator = app.Services.GetRequiredService<ApplicationOrchestratorProxy>();
        await Task.WhenAll(
            StartColdAsync(app, orchestrator, builder, "worker1", timeout.Token),
            StartColdAsync(app, orchestrator, builder, "worker2", timeout.Token));

        Assert.Equal("shared", File.ReadAllText(firstSentinel));
        Assert.Equal("shared", File.ReadAllText(secondSentinel));
        Assert.Single(File.ReadAllLines(GetBuildCountPath(workerProject)));

        await app.StopAsync(timeout.Token);
    }

    [Fact]
    public async Task ConcurrentColdStartHandlersShareFailureAndOneSuccessfulRetry()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var selectedSlice = builder.AddSlice("selected");
        var otherSlice = builder.AddSlice("other");
        builder.Configuration["Aspire:Slice"] = "selected";
        builder.AddParameter("selected", "value").WithSlices(selectedSlice);
        var projectPath = CreateProject(workspace.Path, "Worker", "Worker.csproj");
        var first = builder.AddDotnetProject("first", projectPath, options => options.ExcludeLaunchProfile = true)
            .WithSlices(otherSlice);
        var second = builder.AddDotnetProject("second", projectPath, options => options.ExcludeLaunchProfile = true)
            .WithSlices(otherSlice);
        TaskCompletionSource[] started =
        [
            new(TaskCreationOptions.RunContinuationsAsynchronously),
            new(TaskCreationOptions.RunContinuationsAsynchronously)
        ];
        TaskCompletionSource[] release =
        [
            new(TaskCreationOptions.RunContinuationsAsynchronously),
            new(TaskCreationOptions.RunContinuationsAsynchronously)
        ];
        var startCount = 0;
        builder.Services.AddKeyedSingleton<Func<IResource, CancellationToken, Task>>(
            DistributedApplicationBuilder.ResourceStarterServiceKey,
            (services, _) => async (resource, cancellationToken) =>
            {
                var attempt = Interlocked.Increment(ref startCount);
                Assert.InRange(attempt, 1, 2);
                var notifications = services.GetRequiredService<ResourceNotificationService>();
                await notifications.PublishUpdateAsync(resource, snapshot => snapshot with
                {
                    State = KnownResourceStates.Starting,
                    ExitCode = null
                });
                await builder.Eventing.PublishAsync(new BeforeResourceStartedEvent(resource, services), cancellationToken);
                started[attempt - 1].TrySetResult();
                await release[attempt - 1].Task.WaitAsync(cancellationToken);
                await notifications.PublishUpdateAsync(resource, snapshot => snapshot with
                {
                    State = KnownResourceStates.Running,
                    ExitCode = null
                });
            });
        await using var app = builder.Build();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TestConstants.DefaultTimeoutTimeSpan);
        await app.ExecuteBeforeStartHooksAsync(timeout.Token);
        var build = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        Assert.True(build.HasAnnotationOfType<ExplicitStartupAnnotation>());
        AssertBuildDependency(first.Resource, build);
        AssertBuildDependency(second.Resource, build);
        await app.ResourceNotifications.PublishUpdateAsync(first.Resource, snapshot => snapshot with { State = KnownResourceStates.Starting });
        await app.ResourceNotifications.PublishUpdateAsync(second.Resource, snapshot => snapshot with { State = KnownResourceStates.Starting });
        const string compilerError = "Worker.cs(1,1): error CS0103: Build failed.";
        var getReadCount = UseBuildOutput(app, build, compilerError);

        try
        {
            var firstStart = builder.Eventing.PublishAsync(new BeforeResourceStartedEvent(first.Resource, app.Services), timeout.Token);
            var secondStart = builder.Eventing.PublishAsync(new BeforeResourceStartedEvent(second.Resource, app.Services), timeout.Token);
            await started[0].Task.WaitAsync(timeout.Token);
            Assert.False(firstStart.IsCompleted);
            Assert.False(secondStart.IsCompleted);
            Assert.Equal(1, Volatile.Read(ref startCount));
            Assert.True(app.ResourceNotifications.TryGetCurrentState(first.Resource.Name, out var firstState));
            Assert.Equal(KnownResourceStates.Starting, firstState.Snapshot.State?.Text);
            Assert.True(app.ResourceNotifications.TryGetCurrentState(second.Resource.Name, out var secondState));
            Assert.Equal(KnownResourceStates.Starting, secondState.Snapshot.State?.Text);

            release[0].SetResult();
            await app.ResourceNotifications.WaitForResourceAsync(build.Name, KnownResourceStates.Running, timeout.Token);
            await app.ResourceNotifications.PublishUpdateAsync(build, snapshot => snapshot with
            {
                State = KnownResourceStates.Finished,
                ExitCode = 1
            });
            var failures = await Task.WhenAll(
                Assert.ThrowsAsync<DistributedApplicationException>(() => firstStart),
                Assert.ThrowsAsync<DistributedApplicationException>(() => secondStart));
            Assert.Equal(failures[0].Message, failures[1].Message);
            Assert.Contains(compilerError, failures[0].Message, StringComparison.Ordinal);
            Assert.Equal(1, getReadCount());
            Assert.Equal(1, Volatile.Read(ref startCount));
            Assert.True(app.ResourceNotifications.TryGetCurrentState(first.Resource.Name, out var firstRestored));
            Assert.Equal(KnownResourceStates.Starting, firstRestored.Snapshot.State?.Text);
            Assert.True(app.ResourceNotifications.TryGetCurrentState(second.Resource.Name, out var secondRestored));
            Assert.Equal(KnownResourceStates.Starting, secondRestored.Snapshot.State?.Text);

            var firstRetry = builder.Eventing.PublishAsync(new BeforeResourceStartedEvent(first.Resource, app.Services), timeout.Token);
            var secondRetry = builder.Eventing.PublishAsync(new BeforeResourceStartedEvent(second.Resource, app.Services), timeout.Token);
            await started[1].Task.WaitAsync(timeout.Token);
            Assert.False(firstRetry.IsCompleted);
            Assert.False(secondRetry.IsCompleted);
            Assert.Equal(2, Volatile.Read(ref startCount));

            release[1].SetResult();
            await app.ResourceNotifications.WaitForResourceAsync(build.Name, KnownResourceStates.Running, timeout.Token);
            await app.ResourceNotifications.PublishUpdateAsync(build, snapshot => snapshot with
            {
                State = KnownResourceStates.Finished,
                ExitCode = 0
            });
            await Task.WhenAll(firstRetry, secondRetry).WaitAsync(timeout.Token);
            Assert.Equal(2, Volatile.Read(ref startCount));
            Assert.Equal(1, getReadCount());
        }
        finally
        {
            foreach (var gate in release)
            {
                gate.TrySetResult();
            }
        }
    }

    [Fact]
    public async Task CancelingOneColdStartKeepsTheSharedBuildAndOtherWaiterActive()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var selectedSlice = builder.AddSlice("selected");
        var otherSlice = builder.AddSlice("other");
        builder.Configuration["Aspire:Slice"] = "selected";
        builder.AddParameter("selected", "value").WithSlices(selectedSlice);
        var projectPath = CreateProject(workspace.Path, "Worker", "Worker.csproj");
        var first = builder.AddDotnetProject("first", projectPath, options => options.ExcludeLaunchProfile = true)
            .WithSlices(otherSlice);
        var second = builder.AddDotnetProject("second", projectPath, options => options.ExcludeLaunchProfile = true)
            .WithSlices(otherSlice);
        var buildStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseBuild = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var starts = 0;
        builder.Services.AddKeyedSingleton<Func<IResource, CancellationToken, Task>>(
            DistributedApplicationBuilder.ResourceStarterServiceKey,
            (services, _) => async (resource, cancellationToken) =>
            {
                Interlocked.Increment(ref starts);
                var notifications = services.GetRequiredService<ResourceNotificationService>();
                await notifications.PublishUpdateAsync(resource, snapshot => snapshot with
                {
                    State = KnownResourceStates.Starting,
                    ExitCode = null
                });
                await builder.Eventing.PublishAsync(new BeforeResourceStartedEvent(resource, services), cancellationToken);
                buildStarted.TrySetResult();
                await releaseBuild.Task.WaitAsync(cancellationToken);
                await notifications.PublishUpdateAsync(resource, snapshot => snapshot with
                {
                    State = KnownResourceStates.Finished,
                    ExitCode = 0
                });
            });
        await using var app = builder.Build();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TestConstants.DefaultTimeoutTimeSpan);
        await app.ExecuteBeforeStartHooksAsync(timeout.Token);
        await app.ResourceNotifications.PublishUpdateAsync(first.Resource, snapshot => snapshot with { State = KnownResourceStates.Starting });
        await app.ResourceNotifications.PublishUpdateAsync(second.Resource, snapshot => snapshot with { State = KnownResourceStates.Starting });
        using var firstCancellation = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);

        try
        {
            var firstStart = builder.Eventing.PublishAsync(new BeforeResourceStartedEvent(first.Resource, app.Services), firstCancellation.Token);
            var secondStart = builder.Eventing.PublishAsync(new BeforeResourceStartedEvent(second.Resource, app.Services), timeout.Token);
            await buildStarted.Task.WaitAsync(timeout.Token);
            firstCancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => firstStart);
            Assert.False(secondStart.IsCompleted);
            Assert.Equal(1, Volatile.Read(ref starts));
            Assert.True(app.ResourceNotifications.TryGetCurrentState(first.Resource.Name, out var firstState));
            Assert.Equal(KnownResourceStates.Starting, firstState.Snapshot.State?.Text);
            Assert.True(app.ResourceNotifications.TryGetCurrentState(second.Resource.Name, out var secondState));
            Assert.Equal(KnownResourceStates.Starting, secondState.Snapshot.State?.Text);
            releaseBuild.TrySetResult();
            await secondStart.WaitAsync(timeout.Token);
            Assert.Equal(1, Volatile.Read(ref starts));
        }
        finally
        {
            releaseBuild.TrySetResult();
        }
    }

    [Fact]
    [RequiresTools(["dotnet"])]
    public async Task ConcurrentColdStartsOfDuplicateFileAppsShareOneBuild()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var sharedProject = CreateSharedProject(workspace.Path);
        var apiProject = CreateConsoleProject(workspace.Path, "Api", sharedProject);
        var filePath = CreateFileApp(workspace.Path, "Worker", sharedProject);
        var apiSentinel = Path.Combine(workspace.Path, "api-ran.txt");
        var firstSentinel = Path.Combine(workspace.Path, "worker1-ran.txt");
        var secondSentinel = Path.Combine(workspace.Path, "worker2-ran.txt");
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper).WithResourceCleanUp(true);
        var catalogSlice = builder.AddSlice("catalog");
        builder.Configuration["Aspire:Slice"] = "catalog";
        builder.AddDotnetProject("api", apiProject, options => options.ExcludeLaunchProfile = true)
            .WithArgs(apiSentinel)
            .WithSlices(catalogSlice);
        builder.AddDotnetProject("worker1", filePath, options => options.ExcludeLaunchProfile = true)
            .WithArgs(firstSentinel);
        builder.AddDotnetProject("worker2", filePath, options => options.ExcludeLaunchProfile = true)
            .WithArgs(secondSentinel);
        await using var app = builder.Build();

        using var timeout = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan);
        await app.StartAsync(timeout.Token);
        await app.ResourceNotifications.WaitForResourceAsync("api", KnownResourceStates.Finished, timeout.Token);

        var orchestrator = app.Services.GetRequiredService<ApplicationOrchestratorProxy>();
        await Task.WhenAll(
            StartColdAsync(app, orchestrator, builder, "worker1", timeout.Token),
            StartColdAsync(app, orchestrator, builder, "worker2", timeout.Token));

        Assert.Equal("shared", File.ReadAllText(firstSentinel));
        Assert.Equal("shared", File.ReadAllText(secondSentinel));
        Assert.Equal(["build", "build"], File.ReadAllLines(GetBuildCountPath(sharedProject)));
        await app.StopAsync(timeout.Token);
    }

    [Fact]
    [RequiresTools(["dotnet"])]
    public async Task ConcurrentColdStartsOfRootsSharingACompileDependencyAreSerialized()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var sharedProject = CreateSharedProject(workspace.Path);
        var apiProject = CreateConsoleProject(workspace.Path, "Api", sharedProject);
        var basketProject = CreateConsoleProject(workspace.Path, "Basket", sharedProject);
        var ordersProject = CreateConsoleProject(workspace.Path, "Orders", sharedProject);
        var apiSentinel = Path.Combine(workspace.Path, "api-ran.txt");
        var basketSentinel = Path.Combine(workspace.Path, "basket-ran.txt");
        var ordersSentinel = Path.Combine(workspace.Path, "orders-ran.txt");
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper).WithResourceCleanUp(true);
        var catalogSlice = builder.AddSlice("catalog");
        var basketSlice = builder.AddSlice("basket");
        var ordersSlice = builder.AddSlice("orders");
        builder.Configuration["Aspire:Slice"] = "catalog";
        builder.AddDotnetProject("api", apiProject, options => options.ExcludeLaunchProfile = true)
            .WithArgs(apiSentinel)
            .WithSlices(catalogSlice);
        builder.AddDotnetProject("basket", basketProject, options => options.ExcludeLaunchProfile = true)
            .WithArgs(basketSentinel)
            .WithSlices(basketSlice);
        builder.AddDotnetProject("orders", ordersProject, options => options.ExcludeLaunchProfile = true)
            .WithArgs(ordersSentinel)
            .WithSlices(ordersSlice);
        await using var app = builder.Build();

        using var timeout = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan);
        await app.StartAsync(timeout.Token);
        await app.ResourceNotifications.WaitForResourceAsync("api", KnownResourceStates.Finished, timeout.Token);

        var orchestrator = app.Services.GetRequiredService<ApplicationOrchestratorProxy>();
        await Task.WhenAll(
            StartColdAsync(app, orchestrator, builder, "basket", timeout.Token),
            StartColdAsync(app, orchestrator, builder, "orders", timeout.Token));

        Assert.Equal("shared", File.ReadAllText(basketSentinel));
        Assert.Equal("shared", File.ReadAllText(ordersSentinel));
        Assert.Single(File.ReadAllLines(GetBuildCountPath(basketProject)));
        Assert.Single(File.ReadAllLines(GetBuildCountPath(ordersProject)));

        await app.StopAsync(timeout.Token);
    }

    [Theory]
    [InlineData(false, nameof(KnownResourceStates.FailedToStart))]
    [InlineData(true, nameof(KnownResourceStates.FailedToStart))]
    [InlineData(false, ExecutableState.Terminated)]
    [InlineData(true, ExecutableState.Terminated)]
    public async Task RebuildAndDeferredBuildWritersWaitForEachOtherAndPermitRetry(bool rebuildFirst, string finalState)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var sharedProject = CreateSharedProject(workspace.Path);
        var selectedProject = CreateConsoleProject(workspace.Path, "Selected", sharedProject);
        var deferredProject = CreateConsoleProject(workspace.Path, "Deferred", sharedProject);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var selectedSlice = builder.AddSlice("selected");
        var otherSlice = builder.AddSlice("other");
        builder.Configuration["Aspire:Slice"] = "selected";
        var selected = builder.AddDotnetProject("selected", selectedProject, options => options.ExcludeLaunchProfile = true)
            .WithSlices(selectedSlice);
        builder.AddDotnetProject("deferred", deferredProject, options => options.ExcludeLaunchProfile = true)
            .WithSlices(otherSlice);
        await using var app = builder.Build();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TestConstants.DefaultTimeoutTimeSpan);
        await app.ExecuteBeforeStartHooksAsync(timeout.Token);

        var rebuilder = Assert.Single(builder.Resources.OfType<ProjectRebuilderResource>(),
            resource => ReferenceEquals(resource.Parent, selected.Resource));
        var deferredBuild = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>(),
            resource => resource.ProjectPaths.SequenceEqual([NormalizeProjectPath(deferredProject)]));
        IResource firstWriter = rebuildFirst ? rebuilder : deferredBuild;
        IResource secondWriter = rebuildFirst ? deferredBuild : rebuilder;
        await SetStartingAsync(firstWriter);
        await SetStartingAsync(secondWriter);
        await StartWriterAsync(firstWriter);
        var secondStart = StartWriterAsync(secondWriter);
        Assert.False(secondStart.IsCompleted);

        await app.ResourceNotifications.PublishUpdateAsync(firstWriter, snapshot => snapshot with
        {
            State = finalState,
            ExitCode = finalState == ExecutableState.Terminated ? null : 1,
        });
        await secondStart.WaitAsync(timeout.Token);

        await SetStartingAsync(firstWriter);
        var retry = StartWriterAsync(firstWriter);
        Assert.False(retry.IsCompleted);
        await SetFinishedAsync(secondWriter);
        await retry.WaitAsync(timeout.Token);
        await SetFinishedAsync(firstWriter);

        Task StartWriterAsync(IResource resource) =>
            builder.Eventing.PublishAsync(new BeforeResourceStartedEvent(resource, app.Services), timeout.Token);

        Task SetStartingAsync(IResource resource) =>
            app.ResourceNotifications.PublishUpdateAsync(resource, snapshot => snapshot with
            {
                State = KnownResourceStates.Starting,
                ExitCode = null,
            });

        Task SetFinishedAsync(IResource resource) =>
            app.ResourceNotifications.PublishUpdateAsync(resource, snapshot => snapshot with
            {
                State = KnownResourceStates.Finished,
                ExitCode = 0,
            });
    }

    [Fact]
    public async Task DeferredStartRetriesAfterCompatibleRebuildOverwritesSuccessfulBuild()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var selectedSlice = builder.AddSlice("selected");
        var otherSlice = builder.AddSlice("other");
        builder.Configuration["Aspire:Slice"] = "selected";
        builder.AddParameter("selected", "value").WithSlices(selectedSlice);
        var projectPath = CreateProject(workspace.Path, "Worker", "Worker.csproj");
        var worker = builder.AddDotnetProject("worker", projectPath, options => options.ExcludeLaunchProfile = true)
            .WithSlices(otherSlice);
        var sibling = builder.AddDotnetProject("sibling", projectPath, options => options.ExcludeLaunchProfile = true)
            .WithSlices(otherSlice);
        var starts = 0;
        builder.Services.AddKeyedSingleton<Func<IResource, CancellationToken, Task>>(
            DistributedApplicationBuilder.ResourceStarterServiceKey,
            (services, _) => async (resource, cancellationToken) =>
            {
                var notifications = services.GetRequiredService<ResourceNotificationService>();
                Interlocked.Increment(ref starts);
                await notifications.PublishUpdateAsync(resource, snapshot => snapshot with
                {
                    State = KnownResourceStates.Starting,
                    ExitCode = null
                });
                await builder.Eventing.PublishAsync(new BeforeResourceStartedEvent(resource, services), cancellationToken);
                await notifications.PublishUpdateAsync(resource, snapshot => snapshot with
                {
                    State = KnownResourceStates.Finished,
                    ExitCode = 0
                });
            });
        await using var app = builder.Build();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TestConstants.DefaultTimeoutTimeSpan);
        await app.ExecuteBeforeStartHooksAsync(timeout.Token);

        var rebuilder = Assert.Single(builder.Resources.OfType<ProjectRebuilderResource>(),
            resource => ReferenceEquals(resource.Parent, worker.Resource));
        var firstCompletion = Assert.Single(worker.Resource.Annotations.OfType<DotnetProgramBuildCompletionAnnotation>());
        var siblingCompletion = Assert.Single(sibling.Resource.Annotations.OfType<DotnetProgramBuildCompletionAnnotation>());
        await firstCompletion.Callback(app.Services, timeout.Token);
        Assert.Equal(1, Volatile.Read(ref starts));

        await app.ResourceNotifications.PublishUpdateAsync(rebuilder, snapshot => snapshot with
        {
            State = KnownResourceStates.Starting,
            ExitCode = null
        });
        await builder.Eventing.PublishAsync(new BeforeResourceStartedEvent(rebuilder, app.Services), timeout.Token);
        await app.ResourceNotifications.PublishUpdateAsync(rebuilder, snapshot => snapshot with
        {
            State = KnownResourceStates.Finished,
            ExitCode = 1
        });

        await siblingCompletion.Callback(app.Services, timeout.Token);
        Assert.Equal(2, Volatile.Read(ref starts));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task StartOfDuplicateProjectWaitsForActiveRebuild(int exitCode)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var selectedSlice = builder.AddSlice("selected");
        var otherSlice = builder.AddSlice("other");
        builder.Configuration["Aspire:Slice"] = "selected";
        var projectPath = CreateProject(workspace.Path, "Worker", "Worker.csproj");
        var selected = builder.AddDotnetProject("selected", projectPath, options => options.ExcludeLaunchProfile = true)
            .WithSlices(selectedSlice);
        var duplicate = builder.AddDotnetProject("duplicate", projectPath, options => options.ExcludeLaunchProfile = true)
            .WithSlices(otherSlice);
        await using var app = builder.Build();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TestConstants.DefaultTimeoutTimeSpan);
        await app.ExecuteBeforeStartHooksAsync(timeout.Token);

        var build = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        var rebuilder = Assert.Single(builder.Resources.OfType<ProjectRebuilderResource>(),
            resource => ReferenceEquals(resource.Parent, selected.Resource));
        AssertBuildDependency(duplicate.Resource, build);
        await app.ResourceNotifications.PublishUpdateAsync(build, snapshot => snapshot with
        {
            State = KnownResourceStates.Finished,
            ExitCode = 0,
        });
        await app.ResourceNotifications.PublishUpdateAsync(rebuilder, snapshot => snapshot with
        {
            State = KnownResourceStates.Starting,
            ExitCode = null,
        });
        await builder.Eventing.PublishAsync(new BeforeResourceStartedEvent(rebuilder, app.Services), timeout.Token);

        var duplicateStart = builder.Eventing.PublishAsync(
            new BeforeResourceStartedEvent(duplicate.Resource, app.Services), timeout.Token);
        var completion = Assert.Single(duplicate.Resource.Annotations.OfType<DotnetProgramBuildCompletionAnnotation>());
        var outputConsumer = completion.Callback(app.Services, timeout.Token);
        using var canceledConsumer = new CancellationTokenSource();
        var canceledWait = completion.Callback(app.Services, canceledConsumer.Token);
        try
        {
            Assert.False(duplicateStart.IsCompleted);
            Assert.False(outputConsumer.IsCompleted);
            canceledConsumer.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceledWait);
            Assert.False(duplicateStart.IsCompleted);
            Assert.False(outputConsumer.IsCompleted);
        }
        finally
        {
            await app.ResourceNotifications.PublishUpdateAsync(rebuilder, snapshot => snapshot with
            {
                State = KnownResourceStates.Finished,
                ExitCode = exitCode,
            });
        }

        if (exitCode == 0)
        {
            await Task.WhenAll(duplicateStart, outputConsumer).WaitAsync(timeout.Token);
        }
        else
        {
            var failure = await Assert.ThrowsAsync<DistributedApplicationException>(() => duplicateStart.WaitAsync(timeout.Token));
            Assert.Contains("exit code 1", failure.Message, StringComparison.Ordinal);
            var consumerFailure = await Assert.ThrowsAsync<DistributedApplicationException>(() => outputConsumer.WaitAsync(timeout.Token));
            Assert.Equal(failure.Message, consumerFailure.Message);
        }
    }

    [Theory]
    [InlineData(nameof(KnownResourceStates.Finished), 0)]
    [InlineData(nameof(KnownResourceStates.Finished), 1)]
    [InlineData(nameof(KnownResourceStates.Finished), -1)]
    [InlineData(nameof(KnownResourceStates.Finished), null)]
    [InlineData(ExecutableState.Terminated, 0)]
    [InlineData(ExecutableState.Terminated, null)]
    public async Task ColdStartAndBuildConsumerJoinActiveCompatibleRebuild(string finalState, int? exitCode)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var selectedSlice = builder.AddSlice("selected");
        var otherSlice = builder.AddSlice("other");
        builder.Configuration["Aspire:Slice"] = "selected";
        builder.AddParameter("selected", "value").WithSlices(selectedSlice);
        var projectPath = CreateProject(workspace.Path, "Worker", "Worker.csproj");
        var first = builder.AddDotnetProject("first", projectPath, options => options.ExcludeLaunchProfile = true)
            .WithSlices(otherSlice);
        var second = builder.AddDotnetProject("second", projectPath, options => options.ExcludeLaunchProfile = true)
            .WithSlices(otherSlice);
        var startCount = 0;
        builder.Services.AddKeyedSingleton<Func<IResource, CancellationToken, Task>>(
            DistributedApplicationBuilder.ResourceStarterServiceKey,
            (services, _) => async (resource, cancellationToken) =>
            {
                Interlocked.Increment(ref startCount);
                var notifications = services.GetRequiredService<ResourceNotificationService>();
                await notifications.PublishUpdateAsync(resource, snapshot => snapshot with
                {
                    State = KnownResourceStates.Starting,
                    ExitCode = null,
                });
                await builder.Eventing.PublishAsync(new BeforeResourceStartedEvent(resource, services), cancellationToken);
                await notifications.PublishUpdateAsync(resource, snapshot => snapshot with
                {
                    State = KnownResourceStates.Finished,
                    ExitCode = 0,
                });
            });
        await using var app = builder.Build();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TestConstants.DefaultTimeoutTimeSpan);
        await app.ExecuteBeforeStartHooksAsync(timeout.Token);

        var build = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        var rebuilder = Assert.Single(builder.Resources.OfType<ProjectRebuilderResource>(),
            resource => ReferenceEquals(resource.Parent, first.Resource));
        Assert.True(build.HasAnnotationOfType<ExplicitStartupAnnotation>());
        UseBuildOutput(app, rebuilder, "Worker.cs(1,1): error CS0103: Build failed.");
        await app.ResourceNotifications.PublishUpdateAsync(rebuilder, snapshot => snapshot with
        {
            State = KnownResourceStates.Starting,
            ExitCode = null,
        });
        await builder.Eventing.PublishAsync(new BeforeResourceStartedEvent(rebuilder, app.Services), timeout.Token);

        await app.ResourceNotifications.PublishUpdateAsync(second.Resource, snapshot => snapshot with { State = KnownResourceStates.Starting });
        var start = builder.Eventing.PublishAsync(new BeforeResourceStartedEvent(second.Resource, app.Services), timeout.Token);
        var completion = Assert.Single(second.Resource.Annotations.OfType<DotnetProgramBuildCompletionAnnotation>());
        var consumer = completion.Callback(app.Services, timeout.Token);
        using var canceledConsumer = new CancellationTokenSource();
        var canceledWait = completion.Callback(app.Services, canceledConsumer.Token);
        Assert.False(start.IsCompleted);
        Assert.False(consumer.IsCompleted);
        canceledConsumer.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceledWait);
        Assert.False(consumer.IsCompleted);
        Assert.True(app.ResourceNotifications.TryGetCurrentState(second.Resource.Name, out var secondState));
        Assert.Equal(KnownResourceStates.Starting, secondState.Snapshot.State?.Text);
        await app.ResourceNotifications.PublishUpdateAsync(rebuilder, snapshot => snapshot with
        {
            State = finalState,
            ExitCode = exitCode,
        });

        if (finalState == KnownResourceStates.Finished && exitCode == 0)
        {
            await Task.WhenAll(start, consumer).WaitAsync(timeout.Token);
            await builder.Eventing.PublishAsync(new BeforeResourceStartedEvent(second.Resource, app.Services), timeout.Token);
            await completion.Callback(app.Services, timeout.Token);
            Assert.Equal(0, Volatile.Read(ref startCount));
        }
        else
        {
            var failure = await Assert.ThrowsAsync<DistributedApplicationException>(() => start.WaitAsync(timeout.Token));
            var consumerFailure = await Assert.ThrowsAsync<DistributedApplicationException>(() => consumer.WaitAsync(timeout.Token));
            Assert.Contains($"exit code {exitCode?.ToString() ?? "unavailable"}", failure.Message, StringComparison.Ordinal);
            Assert.Contains("Worker.cs(1,1): error CS0103: Build failed.", failure.Message, StringComparison.Ordinal);
            Assert.Equal(failure.Message, consumerFailure.Message);
            Assert.Equal(0, Volatile.Read(ref startCount));

            await builder.Eventing.PublishAsync(new BeforeResourceStartedEvent(second.Resource, app.Services), timeout.Token);
            Assert.Equal(1, Volatile.Read(ref startCount));
        }
    }

    [Theory]
    [InlineData(nameof(KnownResourceStates.Finished), 1)]
    [InlineData(ExecutableState.Terminated, 0)]
    public async Task DuplicateProjectStartUsesLatestSuccessfulSharedWriter(string finalState, int exitCode)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var selectedSlice = builder.AddSlice("selected");
        var otherSlice = builder.AddSlice("other");
        builder.Configuration["Aspire:Slice"] = "selected";
        var projectPath = CreateProject(workspace.Path, "Worker", "Worker.csproj");
        var selected = builder.AddDotnetProject("selected", projectPath, options => options.ExcludeLaunchProfile = true)
            .WithSlices(selectedSlice);
        var duplicate = builder.AddDotnetProject("duplicate", projectPath, options => options.ExcludeLaunchProfile = true)
            .WithSlices(otherSlice);
        await using var app = builder.Build();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TestConstants.DefaultTimeoutTimeSpan);
        await app.ExecuteBeforeStartHooksAsync(timeout.Token);

        var build = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        var firstRebuilder = Assert.Single(builder.Resources.OfType<ProjectRebuilderResource>(),
            resource => ReferenceEquals(resource.Parent, selected.Resource));
        var secondRebuilder = Assert.Single(builder.Resources.OfType<ProjectRebuilderResource>(),
            resource => ReferenceEquals(resource.Parent, duplicate.Resource));
        UseBuildOutput(app, firstRebuilder, "Worker.cs(1,1): error CS0103: Build failed.");
        await app.ResourceNotifications.PublishUpdateAsync(build, snapshot => snapshot with
        {
            State = KnownResourceStates.Finished,
            ExitCode = 0,
        });

        await RunRebuilderAsync(firstRebuilder, finalState, exitCode);
        var failure = await Assert.ThrowsAsync<DistributedApplicationException>(() => StartAsync(duplicate.Resource));
        Assert.Contains($"exit code {exitCode}", failure.Message, StringComparison.Ordinal);

        await RunRebuilderAsync(secondRebuilder, KnownResourceStates.Finished, exitCode: 0);
        await Task.WhenAll(StartAsync(selected.Resource), StartAsync(duplicate.Resource)).WaitAsync(timeout.Token);

        Task StartAsync(IResource resource) =>
            builder.Eventing.PublishAsync(new BeforeResourceStartedEvent(resource, app.Services), timeout.Token);

        async Task RunRebuilderAsync(IResource rebuilder, string state, int exitCode)
        {
            await app.ResourceNotifications.PublishUpdateAsync(rebuilder, snapshot => snapshot with
            {
                State = KnownResourceStates.Starting,
                ExitCode = null,
            });
            await StartAsync(rebuilder);
            await app.ResourceNotifications.PublishUpdateAsync(rebuilder, snapshot => snapshot with
            {
                State = state,
                ExitCode = exitCode,
            });
        }
    }

    [Fact]
    [RequiresTools(["dotnet"])]
    public async Task DuplicateProjectColdStartRunsRebuiltOutput()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var projectPath = CreateConsoleProject(workspace.Path, "Worker", CreateSharedProject(workspace.Path));
        var selectedSentinel = Path.Combine(workspace.Path, "selected-ran.txt");
        var duplicateSentinel = Path.Combine(workspace.Path, "duplicate-ran.txt");
        var duplicateAttempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var duplicatePassed = new TaskCompletionSource<(string? State, int? ExitCode)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var rebuildStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRebuild = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        WriteProgram("initial");

        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper).WithResourceCleanUp(true);
        var selectedSlice = builder.AddSlice("selected");
        var otherSlice = builder.AddSlice("other");
        builder.Configuration["Aspire:Slice"] = "selected";
        builder.Eventing.Subscribe<BeforeResourceStartedEvent>((@event, _) =>
        {
            if (@event.Resource.Name == "duplicate")
            {
                duplicateAttempted.TrySetResult();
            }

            return Task.CompletedTask;
        });
        var selected = builder.AddDotnetProject("selected", projectPath, options => options.ExcludeLaunchProfile = true)
            .WithArgs(selectedSentinel)
            .WithSlices(selectedSlice);
        var duplicate = builder.AddDotnetProject("duplicate", projectPath, options => options.ExcludeLaunchProfile = true)
            .WithArgs(duplicateSentinel)
            .WithSlices(otherSlice);
        await using var app = builder.Build();

        try
        {
            using (var startup = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken))
            {
                startup.CancelAfter(TestConstants.LongTimeoutTimeSpan);
                await app.StartAsync(startup.Token);
                await app.ResourceNotifications.WaitForResourceAsync("selected", KnownResourceStates.Running, startup.Token);
            }

            await AsyncTestHelpers.AssertIsTrueRetryAsync(
                () => MarkerHasValue(selectedSentinel, "initial"),
                "The selected project should run its initial output.",
                retries: 20);
            Assert.False(File.Exists(duplicateSentinel));

            var rebuilder = Assert.Single(builder.Resources.OfType<ProjectRebuilderResource>(),
                resource => ReferenceEquals(resource.Parent, selected.Resource));
            builder.Eventing.Subscribe<BeforeResourceStartedEvent>(rebuilder, async (_, cancellationToken) =>
            {
                rebuildStarted.TrySetResult();
                await releaseRebuild.Task.WaitAsync(cancellationToken);
            });
            builder.Eventing.Subscribe<BeforeResourceStartedEvent>(duplicate.Resource, (_, _) =>
            {
                Assert.True(app.ResourceNotifications.TryGetCurrentState(rebuilder.Name, out var current));
                duplicatePassed.TrySetResult((current.Snapshot.State?.Text, current.Snapshot.ExitCode));
                return Task.CompletedTask;
            });
            WriteProgram("rebuilt");

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            timeout.CancelAfter(TestConstants.LongTimeoutTimeSpan);
            var rebuild = app.ResourceCommands.ExecuteCommandAsync(
                selected.Resource, KnownResourceCommands.RebuildCommand, timeout.Token);
            await rebuildStarted.Task.WaitAsync(timeout.Token);
            var orchestrator = app.Services.GetRequiredService<ApplicationOrchestratorProxy>();
            Assert.True(duplicate.Resource.TryGetInstances(out var instances));
            var duplicateStart = orchestrator.StartResourceAsync(instances[0].Name, timeout.Token);
            await duplicateAttempted.Task.WaitAsync(timeout.Token);
            Assert.False(duplicateStart.IsCompleted);
            Assert.False(duplicatePassed.Task.IsCompleted);
            Assert.False(File.Exists(duplicateSentinel));

            releaseRebuild.TrySetResult();
            await duplicateStart.WaitAsync(timeout.Token);
            Assert.Equal((KnownResourceStates.Finished, (int?)0), await duplicatePassed.Task.WaitAsync(timeout.Token));
            Assert.True((await rebuild.WaitAsync(timeout.Token)).Success);
            await app.ResourceNotifications.WaitForResourceAsync("duplicate", KnownResourceStates.Running, timeout.Token);
            await AsyncTestHelpers.AssertIsTrueRetryAsync(
                () => MarkerHasValue(duplicateSentinel, "rebuilt"),
                "The duplicate project should run the rebuilt output.",
                retries: 20);
            Assert.Equal(["build", "build"], File.ReadAllLines(GetBuildCountPath(projectPath)));
        }
        finally
        {
            releaseRebuild.TrySetResult();
            using var shutdown = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan);
            await app.StopAsync(shutdown.Token);
        }

        void WriteProgram(string marker)
        {
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(projectPath)!, "Program.cs"), $$"""
                File.WriteAllText(args[0], "{{marker}}");
                await Task.Delay(Timeout.InfiniteTimeSpan);
                """);
        }
    }

    [Fact]
    [RequiresTools(["dotnet"])]
    public async Task InitiallyDeferredDuplicatesUseRebuiltOutputOnColdStart()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var projectPath = CreateConsoleProject(workspace.Path, "Worker", CreateSharedProject(workspace.Path));
        var firstSentinel = Path.Combine(workspace.Path, "first-ran.txt");
        var secondSentinel = Path.Combine(workspace.Path, "second-ran.txt");
        var rebuildStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRebuild = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondAttempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deferredBuildStarts = 0;
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper).WithResourceCleanUp(true);
        var selectedSlice = builder.AddSlice("selected");
        var otherSlice = builder.AddSlice("other");
        builder.Configuration["Aspire:Slice"] = "selected";
        builder.AddParameter("selected", "value").WithSlices(selectedSlice);
        builder.Eventing.Subscribe<BeforeResourceStartedEvent>((@event, _) =>
        {
            if (@event.Resource is DotnetProjectBuildResource)
            {
                Interlocked.Increment(ref deferredBuildStarts);
            }
            else if (@event.Resource.Name == "second")
            {
                secondAttempted.TrySetResult();
            }

            return Task.CompletedTask;
        });
        var first = builder.AddDotnetProject("first", projectPath, options => options.ExcludeLaunchProfile = true)
            .WithArgs(firstSentinel)
            .WithSlices(otherSlice);
        var second = builder.AddDotnetProject("second", projectPath, options => options.ExcludeLaunchProfile = true)
            .WithArgs(secondSentinel)
            .WithSlices(otherSlice);
        await using var app = builder.Build();

        try
        {
            using (var startup = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken))
            {
                startup.CancelAfter(TestConstants.LongTimeoutTimeSpan);
                await app.StartAsync(startup.Token);
            }

            Assert.False(File.Exists(GetBuildCountPath(projectPath)));
            var orchestrator = app.Services.GetRequiredService<ApplicationOrchestratorProxy>();
            Assert.True(first.Resource.TryGetInstances(out var firstInstances));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            timeout.CancelAfter(TestConstants.LongTimeoutTimeSpan);
            await orchestrator.StartResourceAsync(firstInstances[0].Name, timeout.Token);
            await app.ResourceNotifications.WaitForResourceAsync("first", KnownResourceStates.Finished, timeout.Token);
            Assert.Equal("shared", File.ReadAllText(firstSentinel));
            Assert.Single(File.ReadAllLines(GetBuildCountPath(projectPath)));
            Assert.Equal(1, Volatile.Read(ref deferredBuildStarts));
            File.WriteAllText(Path.Combine(workspace.Path, "Shared", "SharedValue.cs"), """
                namespace Shared;
                public static class SharedValue
                {
                    public static string Value => "rebuilt";
                }
                """);

            var rebuilder = Assert.Single(builder.Resources.OfType<ProjectRebuilderResource>(),
                resource => ReferenceEquals(resource.Parent, first.Resource));
            builder.Eventing.Subscribe<BeforeResourceStartedEvent>(rebuilder, async (_, cancellationToken) =>
            {
                rebuildStarted.TrySetResult();
                await releaseRebuild.Task.WaitAsync(cancellationToken);
            });

            var rebuild = app.ResourceCommands.ExecuteCommandAsync(
                first.Resource, KnownResourceCommands.RebuildCommand, timeout.Token);
            await rebuildStarted.Task.WaitAsync(timeout.Token);
            Assert.True(second.Resource.TryGetInstances(out var instances));
            var secondStart = orchestrator.StartResourceAsync(instances[0].Name, timeout.Token);
            await secondAttempted.Task.WaitAsync(timeout.Token);
            Assert.False(secondStart.IsCompleted);
            Assert.Equal(1, Volatile.Read(ref deferredBuildStarts));
            Assert.False(File.Exists(secondSentinel));

            releaseRebuild.TrySetResult();
            await secondStart.WaitAsync(timeout.Token);
            Assert.True((await rebuild.WaitAsync(timeout.Token)).Success);
            await app.ResourceNotifications.WaitForResourceAsync("second", KnownResourceStates.Finished, timeout.Token);

            Assert.Equal("rebuilt", File.ReadAllText(secondSentinel));
            Assert.Equal("shared", File.ReadAllText(firstSentinel));
            Assert.Equal(1, Volatile.Read(ref deferredBuildStarts));
            Assert.Equal(2, File.ReadAllLines(GetBuildCountPath(projectPath)).Length);
        }
        finally
        {
            releaseRebuild.TrySetResult();
            using var shutdown = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan);
            await app.StopAsync(shutdown.Token);
        }
    }

    [Fact]
    [RequiresTools(["dotnet"])]
    public async Task RebuildAndColdStartOfProjectsWithSharedOutputsAreSerialized()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var sharedProject = CreateSharedProject(workspace.Path);
        var selectedProject = CreateConsoleProject(workspace.Path, "Selected", sharedProject);
        var deferredProject = CreateConsoleProject(workspace.Path, "Deferred", sharedProject);
        var selectedSentinel = Path.Combine(workspace.Path, "selected-ran.txt");
        var deferredSentinel = Path.Combine(workspace.Path, "deferred-ran.txt");
        var rebuildStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRebuild = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deferredBuildAttempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deferredBuildPassedGate = new TaskCompletionSource<(string? State, int? ExitCode)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var blockRebuild = 0;
        WriteSelectedProgram("initial");

        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper).WithResourceCleanUp(true);
        var selectedSlice = builder.AddSlice("selected");
        var otherSlice = builder.AddSlice("other");
        builder.Configuration["Aspire:Slice"] = "selected";
        var selected = builder.AddDotnetProject("selected", selectedProject, options => options.ExcludeLaunchProfile = true)
            .WithArgs(selectedSentinel)
            .WithSlices(selectedSlice)
            .WithBuildEnvironment(async context =>
            {
                if (Volatile.Read(ref blockRebuild) != 0)
                {
                    rebuildStarted.TrySetResult();
                    await releaseRebuild.Task.WaitAsync(context.CancellationToken);
                }

                context.EnvironmentVariables["BUILD_FLAVOR"] = "test";
            });
        builder.AddDotnetProject("deferred", deferredProject, options => options.ExcludeLaunchProfile = true)
            .WithArgs(deferredSentinel)
            .WithSlices(otherSlice);
        builder.Eventing.Subscribe<BeforeResourceStartedEvent>((@event, _) =>
        {
            if (@event.Resource is DotnetProjectBuildResource build &&
                build.ProjectPaths.Contains(NormalizeProjectPath(deferredProject), StringComparer.Ordinal))
            {
                deferredBuildAttempted.TrySetResult();
            }

            return Task.CompletedTask;
        });
        await using var app = builder.Build();

        using (var startup = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan))
        {
            await app.StartAsync(startup.Token);
        }
        using (var readiness = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan))
        {
            await app.ResourceNotifications.WaitForResourceAsync("selected", KnownResourceStates.Running, readiness.Token);
        }
        await AsyncTestHelpers.AssertIsTrueRetryAsync(
            () => MarkerHasValue(selectedSentinel, "shared:initial"),
            "The selected project should run its initial build.",
            retries: 20);

        var rebuilder = Assert.Single(builder.Resources.OfType<ProjectRebuilderResource>(),
            resource => ReferenceEquals(resource.Parent, selected.Resource));
        var deferredBuild = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>(),
            resource => resource.ProjectPaths.SequenceEqual([NormalizeProjectPath(deferredProject)]));
        builder.Eventing.Subscribe<BeforeResourceStartedEvent>(deferredBuild, (_, _) =>
        {
            Assert.True(app.ResourceNotifications.TryGetCurrentState(rebuilder.Name, out var current));
            deferredBuildPassedGate.TrySetResult((current.Snapshot.State?.Text, current.Snapshot.ExitCode));
            return Task.CompletedTask;
        });
        WriteSelectedProgram("rebuilt");
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(sharedProject)!, "SharedValue.cs"), """
            namespace Shared;

            public static class SharedValue
            {
                public static string Value => "updated";
            }
            """);
        Interlocked.Exchange(ref blockRebuild, 1);

        using var overlap = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        overlap.CancelAfter(TestConstants.LongTimeoutTimeSpan);
        try
        {
            var rebuild = app.ResourceCommands.ExecuteCommandAsync(
                selected.Resource, KnownResourceCommands.RebuildCommand, overlap.Token);
            await rebuildStarted.Task.WaitAsync(overlap.Token);

            var orchestrator = app.Services.GetRequiredService<ApplicationOrchestratorProxy>();
            var coldStart = StartColdAsync(app, orchestrator, builder, "deferred", overlap.Token);
            await deferredBuildAttempted.Task.WaitAsync(overlap.Token);
            Assert.False(rebuild.IsCompleted);
            Assert.False(coldStart.IsCompleted);
            Assert.False(deferredBuildPassedGate.Task.IsCompleted);
            Assert.False(File.Exists(deferredSentinel));
            Assert.False(File.Exists(GetBuildCountPath(deferredProject)));

            releaseRebuild.TrySetResult();
            await Task.WhenAll(rebuild, coldStart).WaitAsync(overlap.Token);
            Assert.True((await rebuild).Success);
            Assert.Equal((KnownResourceStates.Finished, (int?)0), await deferredBuildPassedGate.Task.WaitAsync(overlap.Token));
            await AsyncTestHelpers.AssertIsTrueRetryAsync(
                () => MarkerHasValue(selectedSentinel, "updated:rebuilt"),
                "The rebuilt project should restart from the updated outputs.",
                retries: 20);
            Assert.Equal("updated", File.ReadAllText(deferredSentinel));
            Assert.Equal(["build", "build"], File.ReadAllLines(GetBuildCountPath(selectedProject)));
            Assert.Single(File.ReadAllLines(GetBuildCountPath(deferredProject)));
            Assert.Equal(["build", "build", "build"], File.ReadAllLines(GetBuildCountPath(sharedProject)));
        }
        finally
        {
            releaseRebuild.TrySetResult();
        }

        using var shutdown = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan);
        await app.StopAsync(shutdown.Token);

        void WriteSelectedProgram(string marker)
        {
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(selectedProject)!, "Program.cs"), $$"""
                using Shared;

                File.WriteAllText(args[0], $"{SharedValue.Value}:{{marker}}");
                await Task.Delay(Timeout.InfiniteTimeSpan);
                """);
        }
    }

    [Fact]
    [RequiresTools(["dotnet"])]
    public async Task ColdStartBuildFailureBlocksLaunchUntilRepaired()
    {
        const string configurationFailureMarker = "RETRY_BUILD_CONFIGURATION_FAILURE";
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var sharedProject = CreateSharedProject(workspace.Path);
        var apiProject = CreateConsoleProject(workspace.Path, "Api", sharedProject);
        var workerProject = CreateConsoleProject(workspace.Path, "Worker", sharedProject);
        var workerProgram = Path.Combine(Path.GetDirectoryName(workerProject)!, "Program.cs");
        var workingProgram = File.ReadAllText(workerProgram);
        File.WriteAllText(workerProgram, "this does not compile");
        var apiSentinel = Path.Combine(workspace.Path, "api-ran.txt");
        var workerSentinel = Path.Combine(workspace.Path, "worker-ran.txt");
        var buildEvaluations = 0;
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper).WithResourceCleanUp(true);
        var catalogSlice = builder.AddSlice("catalog");
        var basketSlice = builder.AddSlice("basket");
        builder.Configuration["Aspire:Slice"] = "catalog";
        builder.AddDotnetProject("api", apiProject, options => options.ExcludeLaunchProfile = true)
            .WithArgs(apiSentinel)
            .WithSlices(catalogSlice);
        builder.AddDotnetProject("worker", workerProject, options => options.ExcludeLaunchProfile = true)
            .WithArgs(workerSentinel)
            .WithSlices(basketSlice)
            .WithBuildEnvironment(context =>
            {
                if (Interlocked.Increment(ref buildEvaluations) == 2)
                {
                    context.Logger.LogError(configurationFailureMarker);
                    throw new InvalidOperationException(configurationFailureMarker);
                }
            });
        await using var app = builder.Build();

        using var timeout = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan);
        await app.StartAsync(timeout.Token);
        await app.ResourceNotifications.WaitForResourceAsync("api", KnownResourceStates.Finished, timeout.Token);

        var orchestrator = app.Services.GetRequiredService<ApplicationOrchestratorProxy>();
        var worker = builder.Resources.Single(resource => resource.Name == "worker");
        Assert.True(worker.TryGetInstances(out var workerInstances));
        var failure = await Assert.ThrowsAsync<DistributedApplicationException>(
            () => orchestrator.StartResourceAsync(workerInstances[0].Name, timeout.Token));
        Assert.Contains("coordinated .NET build failed with exit code 1", failure.Message);
        Assert.Contains("error CS", failure.Message, StringComparison.Ordinal);
        var failedEvent = await app.ResourceNotifications.WaitForResourceAsync(
            "worker",
            resourceEvent => resourceEvent.Snapshot.State?.Text == KnownResourceStates.FailedToStart &&
                resourceEvent.Snapshot.Properties.Any(property => property.Name == KnownProperties.Resource.SliceBuildFailedIn),
            timeout.Token);
        var buildFailedIn = Assert.IsType<string>(
            failedEvent.Snapshot.Properties.Single(property => property.Name == KnownProperties.Resource.SliceBuildFailedIn).Value);
        Assert.Contains($"See resource '{buildFailedIn}' for build output.", failure.Message, StringComparison.Ordinal);
        var workerLogs = new List<LogLine>();
        await foreach (var batch in app.Services.GetRequiredService<ResourceLoggerService>().WatchAsync(workerInstances[0].Name).WithCancellation(timeout.Token))
        {
            workerLogs.AddRange(batch);
            if (workerLogs.Any(line => line.Content.Contains("error CS", StringComparison.Ordinal)))
            {
                break;
            }
        }
        Assert.Contains(workerLogs, line => line.Content.Contains($"Build failed. See {buildFailedIn} for compiler output:", StringComparison.Ordinal));
        Assert.False(File.Exists(workerSentinel));

        // A retry can fail before creating a replacement DCP resource.
        var configurationFailure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => orchestrator.StartResourceAsync(workerInstances[0].Name, timeout.Token));
        Assert.Contains(configurationFailureMarker, configurationFailure.ToString(), StringComparison.Ordinal);
        Assert.False(File.Exists(workerSentinel));

        File.WriteAllText(workerProgram, workingProgram);
        await StartColdAsync(app, orchestrator, builder, "worker", timeout.Token);

        Assert.Equal("shared", File.ReadAllText(workerSentinel));
        Assert.Equal(2, File.ReadAllLines(GetBuildCountPath(workerProject)).Length);
        Assert.True(app.ResourceNotifications.TryGetCurrentState("worker", out var repairedEvent));
        Assert.Null(repairedEvent.Snapshot.Properties.SingleOrDefault(property => property.Name == KnownProperties.Resource.SliceBuildFailedIn));

        await app.StopAsync(timeout.Token);
    }

    [Fact]
    [RequiresTools(["dotnet"])]
    public async Task ColdStartRetriesAfterBuildConfigurationFailsBeforeProcessLaunch()
    {
        const string failureMarker = "TRANSIENT_BUILD_CONFIGURATION_FAILURE";
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var sharedProject = CreateSharedProject(workspace.Path);
        var apiProject = CreateConsoleProject(workspace.Path, "Api", sharedProject);
        var workerProject = CreateConsoleProject(workspace.Path, "Worker", sharedProject);
        var workerSentinel = Path.Combine(workspace.Path, "worker-ran.txt");
        var evaluations = 0;
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper).WithResourceCleanUp(true);
        var catalogSlice = builder.AddSlice("catalog");
        var basketSlice = builder.AddSlice("basket");
        builder.Configuration["Aspire:Slice"] = "catalog";
        builder.AddDotnetProject("api", apiProject, options => options.ExcludeLaunchProfile = true)
            .WithArgs(Path.Combine(workspace.Path, "api-ran.txt"))
            .WithSlices(catalogSlice);
        builder.AddDotnetProject("worker", workerProject, options => options.ExcludeLaunchProfile = true)
            .WithArgs(workerSentinel)
            .WithSlices(basketSlice)
            .WithBuildEnvironment(context =>
            {
                if (Interlocked.Increment(ref evaluations) == 1)
                {
                    context.Logger.LogError(failureMarker);
                    throw new InvalidOperationException(failureMarker);
                }
            });
        await using var app = builder.Build();

        using var timeout = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan);
        await app.StartAsync(timeout.Token);
        await app.ResourceNotifications.WaitForResourceAsync("api", KnownResourceStates.Finished, timeout.Token);

        var orchestrator = app.Services.GetRequiredService<ApplicationOrchestratorProxy>();
        var worker = builder.Resources.Single(resource => resource.Name == "worker");
        Assert.True(worker.TryGetInstances(out var instances));
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => orchestrator.StartResourceAsync(instances[0].Name, timeout.Token));
        Assert.Contains(failureMarker, failure.ToString(), StringComparison.Ordinal);
        Assert.False(File.Exists(workerSentinel));
        Assert.False(File.Exists(GetBuildCountPath(workerProject)));

        await StartColdAsync(app, orchestrator, builder, "worker", timeout.Token);

        Assert.Equal("shared", File.ReadAllText(workerSentinel));
        Assert.Single(File.ReadAllLines(GetBuildCountPath(workerProject)));

        await app.StopAsync(timeout.Token);
    }

    [Fact]
    [RequiresTools(["dotnet"])]
    public async Task RepeatedStartOfColdBuiltProjectReusesSuccessfulBuild()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var sharedProject = CreateSharedProject(workspace.Path);
        var apiProject = CreateConsoleProject(workspace.Path, "Api", sharedProject);
        var workerProject = CreateConsoleProject(workspace.Path, "Worker", sharedProject);
        var workerSentinel = Path.Combine(workspace.Path, "worker-ran.txt");
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper).WithResourceCleanUp(true);
        var catalogSlice = builder.AddSlice("catalog");
        var basketSlice = builder.AddSlice("basket");
        builder.Configuration["Aspire:Slice"] = "catalog";
        builder.AddDotnetProject("api", apiProject, options => options.ExcludeLaunchProfile = true)
            .WithArgs(Path.Combine(workspace.Path, "api-ran.txt"))
            .WithSlices(catalogSlice);
        builder.AddDotnetProject("worker", workerProject, options => options.ExcludeLaunchProfile = true)
            .WithArgs(workerSentinel)
            .WithSlices(basketSlice);
        await using var app = builder.Build();

        using var timeout = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan);
        await app.StartAsync(timeout.Token);
        await app.ResourceNotifications.WaitForResourceAsync("api", KnownResourceStates.Finished, timeout.Token);

        var orchestrator = app.Services.GetRequiredService<ApplicationOrchestratorProxy>();
        await StartColdAsync(app, orchestrator, builder, "worker", timeout.Token);
        File.Delete(workerSentinel);
        await StartColdAsync(app, orchestrator, builder, "worker", timeout.Token);

        Assert.Equal("shared", File.ReadAllText(workerSentinel));
        Assert.Single(File.ReadAllLines(GetBuildCountPath(workerProject)));

        await app.StopAsync(timeout.Token);
    }

    [Fact]
    [RequiresTools(["dotnet"])]
    public async Task SliceInitialClassificationSurvivesLifecycleAndDeferredColdStart()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        // The workspace can be inside the repository when TMPDIR is redirected; keep the sample
        // projects from inheriting the repository's build and analyzer configuration.
        File.WriteAllText(Path.Combine(workspace.Path, "Directory.Build.props"), "<Project />");
        File.WriteAllText(Path.Combine(workspace.Path, "Directory.Build.targets"), "<Project />");
        File.WriteAllText(Path.Combine(workspace.Path, ".editorconfig"), "root = true\n");
        var sharedProject = CreateSharedProject(workspace.Path);
        var selectedProject = CreateConsoleProject(workspace.Path, "Selected", sharedProject);
        var deferredProject = CreateConsoleProject(workspace.Path, "Deferred", sharedProject);
        var unrelatedProject = CreateConsoleProject(workspace.Path, "Unrelated", sharedProject);
        foreach (var projectPath in new[] { selectedProject, deferredProject })
        {
            // Keep the processes running so the lifecycle commands have a resource to stop and restart.
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(projectPath)!, "Program.cs"), """
                using Shared;

                Console.WriteLine(SharedValue.Value);
                await new TaskCompletionSource().Task;
                """);
        }

        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper).WithResourceCleanUp(true);
        var selectedSlice = builder.AddSlice("selected");
        var otherSlice = builder.AddSlice("other");
        builder.Configuration["Aspire:Slice"] = "selected";
        var selected = builder.AddDotnetProject("selected", selectedProject, options => options.ExcludeLaunchProfile = true)
            .WithSlices(selectedSlice);
        var deferred = builder.AddDotnetProject("deferred", deferredProject, options => options.ExcludeLaunchProfile = true)
            .WithSlices(otherSlice);
        builder.AddDotnetProject("unrelated", unrelatedProject, options => options.ExcludeLaunchProfile = true)
            .WithSlices(otherSlice);
        await using var app = builder.Build();

        using (var startup = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan))
        {
            await app.StartAsync(startup.Token);
        }
        using (var readiness = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan))
        {
            var ready = await app.ResourceNotifications.WaitForResourceAsync(
                "selected",
                resourceEvent => resourceEvent.Snapshot.State?.Text == KnownResourceStates.FailedToStart ||
                    (resourceEvent.Snapshot.State?.Text == KnownResourceStates.Running && GetProcessId(resourceEvent) is not null),
                readiness.Token);
            Assert.Equal(KnownResourceStates.Running, ready.Snapshot.State?.Text);
        }

        AssertSelectionState(selectedBuilds: 1, deferredBuilds: 0);
        AssertSelectionState(selectedBuilds: 1, deferredBuilds: 0);
        Assert.Single(File.ReadAllLines(GetBuildCountPath(sharedProject)));
        using (var coldStart = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan))
        {
            var start = await app.ResourceCommands.ExecuteCommandAsync(deferred.Resource, KnownResourceCommands.StartCommand, coldStart.Token);
            Assert.True(start.Success, start.Message);
            var ready = await app.ResourceNotifications.WaitForResourceAsync(
                "deferred",
                resourceEvent => resourceEvent.Snapshot.State?.Text == KnownResourceStates.FailedToStart ||
                    (resourceEvent.Snapshot.State?.Text == KnownResourceStates.Running && GetProcessId(resourceEvent) is not null),
                coldStart.Token);
            Assert.Equal(KnownResourceStates.Running, ready.Snapshot.State?.Text);
        }
        AssertSelectionState(selectedBuilds: 1, deferredBuilds: 1);
        Assert.Equal(["build", "build"], File.ReadAllLines(GetBuildCountPath(sharedProject)));

        for (var i = 0; i < 2; i++)
        {
            await RunSelectedCommandAsync(KnownResourceCommands.StopCommand, expectRunning: false);
            AssertSelectionState(selectedBuilds: 1, deferredBuilds: 1);
            await RunSelectedCommandAsync(KnownResourceCommands.StartCommand, expectRunning: true);
            AssertSelectionState(selectedBuilds: 1, deferredBuilds: 1);
        }
        await RunSelectedCommandAsync(KnownResourceCommands.RestartCommand, expectRunning: true);
        AssertSelectionState(selectedBuilds: 1, deferredBuilds: 1);
        await RunSelectedCommandAsync(KnownResourceCommands.RebuildCommand, expectRunning: true);
        AssertSelectionState(selectedBuilds: 2, deferredBuilds: 1);
        AssertSelectionState(selectedBuilds: 2, deferredBuilds: 1);

        using var shutdown = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan);
        await app.StopAsync(shutdown.Token);

        void AssertSelectionState(int selectedBuilds, int deferredBuilds)
        {
            var resources = app.Services.GetRequiredService<SliceMetadataService>().GetInformation().Resources;
            Assert.Equal(SliceBuildType.AtStartup, Assert.Single(resources, resource => resource.Name == "selected").BuildType);
            var deferredInfo = Assert.Single(resources, resource => resource.Name == "deferred");
            Assert.Equal(SliceBuildType.OnFirstStart, deferredInfo.BuildType);
            Assert.Equal(SliceExclusionReason.NotInSelectedSlice, deferredInfo.ExclusionReason);
            var unrelatedInfo = Assert.Single(resources, resource => resource.Name == "unrelated");
            Assert.Equal(SliceBuildType.OnFirstStart, unrelatedInfo.BuildType);
            Assert.Equal(SliceExclusionReason.NotInSelectedSlice, unrelatedInfo.ExclusionReason);
            Assert.Equal(selectedBuilds, File.ReadAllLines(GetBuildCountPath(selectedProject)).Length);
            Assert.Equal(deferredBuilds, File.Exists(GetBuildCountPath(deferredProject))
                ? File.ReadAllLines(GetBuildCountPath(deferredProject)).Length
                : 0);
            Assert.False(File.Exists(GetBuildCountPath(unrelatedProject)));
            Assert.True(app.ResourceNotifications.TryGetCurrentState("unrelated", out var unrelatedEvent));
            Assert.Equal(KnownResourceStates.NotStarted, unrelatedEvent.Snapshot.State?.Text);
        }

        async Task RunSelectedCommandAsync(string commandName, bool expectRunning)
        {
            using var timeout = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan);
            Assert.True(app.ResourceNotifications.TryGetCurrentState("selected", out var previous));
            var previousProcessId = GetProcessId(previous);
            var result = await app.ResourceCommands.ExecuteCommandAsync(selected.Resource, commandName, timeout.Token);
            Assert.True(result.Success, result.Message);
            var updated = await app.ResourceNotifications.WaitForResourceAsync(
                "selected",
                resourceEvent => expectRunning
                    ? resourceEvent.Snapshot.State?.Text == KnownResourceStates.FailedToStart ||
                        (resourceEvent.Snapshot.State?.Text == KnownResourceStates.Running &&
                         GetProcessId(resourceEvent) is int processId && processId != previousProcessId)
                    : KnownResourceStates.TerminalStates.Contains(resourceEvent.Snapshot.State?.Text),
                timeout.Token);
            if (expectRunning)
            {
                Assert.Equal(KnownResourceStates.Running, updated.Snapshot.State?.Text);
            }
        }

        static int? GetProcessId(ResourceEvent resourceEvent) =>
            resourceEvent.Snapshot.Properties.SingleOrDefault(property => property.Name == "executable.pid")?.Value is int processId
                ? processId
                : null;
    }

    [Fact]
    [RequiresTools(["dotnet"])]
    public async Task CanceledBuildCompletionWaiterDoesNotCancelSharedDeferredBuild()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var sharedProject = CreateSharedProject(workspace.Path);
        var apiProject = CreateConsoleProject(workspace.Path, "Api", sharedProject);
        var workerProject = CreateConsoleProject(workspace.Path, "Worker", sharedProject);
        var workerSentinel = Path.Combine(workspace.Path, "worker-ran.txt");
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper).WithResourceCleanUp(true);
        var catalogSlice = builder.AddSlice("catalog");
        var basketSlice = builder.AddSlice("basket");
        builder.Configuration["Aspire:Slice"] = "catalog";
        builder.AddDotnetProject("api", apiProject, options => options.ExcludeLaunchProfile = true)
            .WithArgs(Path.Combine(workspace.Path, "api-ran.txt"))
            .WithSlices(catalogSlice);
        var worker = builder.AddDotnetProject("worker", workerProject, options => options.ExcludeLaunchProfile = true)
            .WithArgs(workerSentinel)
            .WithSlices(basketSlice);
        await using var app = builder.Build();

        using var timeout = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan);
        await app.StartAsync(timeout.Token);
        await app.ResourceNotifications.WaitForResourceAsync("api", KnownResourceStates.Finished, timeout.Token);
        Assert.False(File.Exists(GetBuildCountPath(workerProject)));

        // Build-completion consumers such as EF commands need output without starting the runtime resource.
        var completion = Assert.Single(worker.Resource.Annotations.OfType<DotnetProgramBuildCompletionAnnotation>());
        using var abandoned = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var abandonedWait = completion.Callback(app.Services, abandoned.Token);
        var retainedWait = completion.Callback(app.Services, timeout.Token);
        abandoned.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandonedWait);
        await retainedWait;

        Assert.Single(File.ReadAllLines(GetBuildCountPath(workerProject)));
        Assert.False(File.Exists(workerSentinel));
        Assert.True(app.ResourceNotifications.TryGetCurrentState("worker", out var workerEvent));
        Assert.Equal(KnownResourceStates.NotStarted, workerEvent.Snapshot.State?.Text);

        await app.StopAsync(timeout.Token);
    }

    private static async Task StartColdAsync(
        DistributedApplication app,
        ApplicationOrchestratorProxy orchestrator,
        IDistributedApplicationBuilder builder,
        string resourceName,
        CancellationToken cancellationToken)
    {
        var resource = builder.Resources.Single(resource => resource.Name == resourceName);
        Assert.True(resource.TryGetInstances(out var instances));
        await orchestrator.StartResourceAsync(instances[0].Name, cancellationToken);
        await app.ResourceNotifications.WaitForResourceAsync(resourceName, KnownResourceStates.Finished, cancellationToken);
    }

    [Fact]
    [RequiresTools(["dotnet"])]
    public async Task SliceWithoutAutomaticDotnetRootRetainsDeferredBuildRegistration()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var catalogSlice = builder.AddSlice("catalog");
        builder.Configuration["Aspire:Slice"] = "catalog";
        builder.AddParameter("selected").WithSlices(catalogSlice);
        var projectPath = CreateProject(workspace.Path, "Worker", "Worker.csproj");
        var project = builder.AddDotnetProject("worker", projectPath, options => options.ExcludeLaunchProfile = true);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        Assert.True(buildResource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.True(project.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.Equal([NormalizeProjectPath(projectPath)], buildResource.ProjectPaths);
        AssertBuildDependency(project.Resource, buildResource);
        Assert.Contains(project.Resource, builder.Resources);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeferredBuildVisibilityFollowsBuildState(bool hasInitialProject)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var catalogSlice = builder.AddSlice("catalog");
        builder.Configuration["Aspire:Slice"] = "catalog";
        builder.AddParameter("selected").WithSlices(catalogSlice);
        if (hasInitialProject)
        {
            var initialPath = CreateProject(workspace.Path, "Catalog", "Catalog.csproj");
            builder.AddDotnetProject("catalog", initialPath, options => options.ExcludeLaunchProfile = true)
                .WithSlices(catalogSlice);
        }

        var projectPath = CreateProject(workspace.Path, "Worker", "Worker.csproj");
        var project = builder.AddDotnetProject("worker", projectPath, options => options.ExcludeLaunchProfile = true);
        await using var app = builder.Build();
        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var build = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>(),
            resource => resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        (string? State, int? ExitCode, bool IsHidden)[] transitions =
        [
            (null, null, true),
            (KnownResourceStates.NotStarted, null, true),
            (KnownResourceStates.Starting, null, false),
            (KnownResourceStates.Building, null, false),
            (KnownResourceStates.Running, null, false),
            (KnownResourceStates.Exited, null, false),
            (KnownResourceStates.Finished, 1, false),
            (KnownResourceStates.FailedToStart, null, false),
            (KnownResourceStates.Finished, 0, true),
            (KnownResourceStates.Starting, 0, false),
            (KnownResourceStates.Exited, 0, true)
        ];
        foreach (var (state, exitCode, isHidden) in transitions)
        {
            await app.ResourceNotifications.PublishUpdateAsync(build, snapshot => snapshot with
            {
                State = state is null ? null : new ResourceStateSnapshot(state, null),
                ExitCode = exitCode
            });
            Assert.True(app.ResourceNotifications.TryGetCurrentState(build.Name, out var resourceEvent));
            Assert.Equal(isHidden, resourceEvent.Snapshot.IsHidden);
        }

        await app.ResourceNotifications.PublishUpdateAsync(project.Resource, snapshot => snapshot with
        {
            State = KnownResourceStates.NotStarted
        });
        Assert.True(app.ResourceNotifications.TryGetCurrentState(project.Resource.Name, out var projectEvent));
        Assert.False(projectEvent.Snapshot.IsHidden);
    }

    [Theory]
    [InlineData(PersistenceMode.Persistent)]
    [InlineData(PersistenceMode.ParentProcess)]
    [InlineData(PersistenceMode.Resource)]
    [RequiresTools(["dotnet"])]
    public async Task PersistentExplicitStartProjectBuildsEagerlyForSelectedSlice(PersistenceMode persistenceMode)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var catalogSlice = builder.AddSlice("catalog");
        builder.Configuration["Aspire:Slice"] = "catalog";
        builder.AddParameter("selected").WithSlices(catalogSlice);
        var projectPath = CreateProject(workspace.Path, "Worker", "Worker.csproj");
        var project = builder.AddDotnetProject("worker", projectPath, options => options.ExcludeLaunchProfile = true)
            .WithExplicitStart();

        switch (persistenceMode)
        {
            case PersistenceMode.Persistent:
                project.WithPersistentLifetime();
                break;
            case PersistenceMode.ParentProcess:
                project.WithParentProcessLifetime(Environment.ProcessId);
                break;
            case PersistenceMode.Resource:
                var source = builder.AddContainer("source", "image").WithPersistentLifetime();
                project.WithLifetimeOf(source);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(persistenceMode), persistenceMode, null);
        }

        await using var app = builder.Build();
        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        Assert.False(buildResource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.True(project.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        AssertBuildDependency(project.Resource, buildResource);
    }

    [Fact]
    public async Task MultipleProjectsCreateOneCoordinatedBuild()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var versionProvider = UseDotnetSdkVersion(builder, "11.0.100-rc.2.26504.105");
        var apiPath = Path.Combine(builder.AppHostDirectory, "Api", "Api.csproj");
        var workerPath = Path.Combine(builder.AppHostDirectory, "Worker", "Worker.csproj");

        var api = builder.AddDotnetProject("api", apiPath, options => options.ExcludeLaunchProfile = true);
        var worker = builder.AddDotnetProjectForPolyglot(
            "worker",
            workerPath,
            new DotnetProjectOptions { ExcludeLaunchProfile = true });

        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        using var buildResourceScope = buildResource;
        Assert.Equal([NormalizeProjectPath(apiPath), NormalizeProjectPath(workerPath)], buildResource.ProjectPaths);
        AssertBuildDependency(api.Resource, buildResource);
        AssertBuildDependency(worker.Resource, buildResource);
        Assert.Equal(
            KnownLaunchConfigurationTypes.ProjectWithExternalBuild,
            Assert.Single(api.Resource.Annotations.OfType<SupportsDebuggingAnnotation>()).LaunchConfigurationType);
        Assert.Equal(
            KnownLaunchConfigurationTypes.ProjectWithExternalBuild,
            Assert.Single(worker.Resource.Annotations.OfType<SupportsDebuggingAnnotation>()).LaunchConfigurationType);
        Assert.Empty(buildResource.Annotations.OfType<ExplicitStartupAnnotation>());
        var hidden = Assert.Single(buildResource.Annotations.OfType<HiddenAnnotation>());
        Assert.Equal(HiddenBehavior.OnCompletion, hidden.Behavior);
        Assert.Equal([0], hidden.SuccessfulExitCodes);
        Assert.Same(
            ManifestPublishingCallbackAnnotation.Ignore,
            Assert.Single(buildResource.Annotations.OfType<ManifestPublishingCallbackAnnotation>()));

        using var app = builder.Build();
        await EventingTestHelpers.SubscribeEventingSubscribersAsync(
            app,
            TestContext.Current.CancellationToken);
        await builder.Eventing.PublishAsync(
            new BeforeResourceStartedEvent(buildResource, app.Services),
            TestContext.Current.CancellationToken);
        var args = await ArgumentEvaluator.GetArgumentListAsync(buildResource, app.Services);
        var buildProjectPath = Assert.IsType<string>(args[1]);
        Assert.Equal(
            Path.Combine(builder.Configuration["Aspire:Store:Path"]!, ".aspire", "build"),
            buildResource.BuildDirectory);
        Assert.StartsWith(buildResource.BuildDirectory, buildProjectPath, StringComparison.Ordinal);
        Assert.True(File.Exists(buildProjectPath));

        var expected = new List<string> { "build", buildProjectPath, CoordinatedProjectBuildMode };
        AddExpectedConfiguration(builder, expected);
        AddExpectedBuildLog(builder, buildResource, expected);
        Assert.Equal(expected, args);
        Assert.Equal(1, versionProvider.CallCount);
        Assert.Equal(buildResource.WorkingDirectory, Assert.Single(versionProvider.WorkingDirectories));
    }

    [Fact]
    public async Task CoordinatedBuildWaitsForBuildStillRunningInSameBuildDirectory()
    {
        // `aspire stop` returns once the AppHost exits, but its coordinated `dotnet build` keeps running.
        // A following `aspire start` must not build the same projects concurrently.
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        UseDotnetSdkVersion(builder, null);
        var projectPath = CreateProject(workspace.Path, "Api", "Api.csproj");
        builder.AddDotnetProject("api", projectPath, options => options.ExcludeLaunchProfile = true);
        await using var app = builder.Build();
        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        await EventingTestHelpers.SubscribeEventingSubscribersAsync(
            app,
            TestContext.Current.CancellationToken);

        Assert.Equal(GetExpectedBuildLogPath(builder, buildResource), buildResource.BuildLogPath);
        var logsDirectory = Directory.CreateDirectory(Path.Combine(buildResource.BuildDirectory, "logs")).FullName;
        var finishedBuildLogPath = Path.Combine(logsDirectory, "1.__dotnet-project-build.log");
        File.WriteAllText(finishedBuildLogPath, "finished");

        // Hold the log the same way MSBuild's file logger does for the previous AppHost's build.
        var runningBuildLog = OpenBuildLogLikeMSBuild(Path.Combine(logsDirectory, "2.__dotnet-project-build.log"));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(TestConstants.LongTimeoutTimeSpan);
        var instanceId = buildResource.GetResolvedResourceName();
        Task startTask;
        try
        {
            startTask = StartCoordinatedBuildAsync(app, buildResource, instanceId, cts.Token);
            var logs = await ReadLogsAsync(app.Services.GetRequiredService<ResourceLoggerService>(), instanceId, 1, cts.Token);
            Assert.Contains("Waiting for a coordinated build", Assert.Single(logs).Content, StringComparison.Ordinal);
            Assert.False(startTask.IsCompleted);
        }
        finally
        {
            runningBuildLog.Dispose();
        }

        await startTask.WaitAsync(cts.Token);
        var arguments = await ArgumentEvaluator.GetArgumentListAsync(buildResource, app.Services);
        var expected = new List<string> { "build", arguments[1] };
        AddExpectedConfiguration(builder, expected);
        AddExpectedBuildLog(builder, buildResource, expected);
        Assert.Equal(expected, arguments);
        Assert.False(File.Exists(finishedBuildLogPath));
        await app.ResourceNotifications.PublishUpdateAsync(buildResource, instanceId, s => s with { State = KnownResourceStates.Finished, ExitCode = 0 });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CoordinatedBuildReservesDirectoryUntilMsBuildOpensItsLogOrFailsToStart(bool opensLog)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var firstBuilder = TestDistributedApplicationBuilder.Create(options => options.ProjectDirectory = workspace.Path, outputHelper);
        using var secondBuilder = TestDistributedApplicationBuilder.Create(options => options.ProjectDirectory = workspace.Path, outputHelper);
        secondBuilder.Configuration["Aspire:Store:Path"] = firstBuilder.Configuration["Aspire:Store:Path"];
        UseDotnetSdkVersion(firstBuilder, null);
        UseDotnetSdkVersion(secondBuilder, null);
        var projectPath = CreateProject(workspace.Path, "Api", "Api.csproj");
        firstBuilder.AddDotnetProject("api", projectPath, options => options.ExcludeLaunchProfile = true);
        secondBuilder.AddDotnetProject("api", projectPath, options => options.ExcludeLaunchProfile = true);
        await using var firstApp = firstBuilder.Build();
        await using var secondApp = secondBuilder.Build();
        await firstApp.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);
        await secondApp.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);
        var firstBuild = Assert.Single(firstBuilder.Resources.OfType<DotnetProjectBuildResource>());
        var secondBuild = Assert.Single(secondBuilder.Resources.OfType<DotnetProjectBuildResource>());
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(TestConstants.LongTimeoutTimeSpan);
        await EventingTestHelpers.SubscribeEventingSubscribersAsync(firstApp, cts.Token);
        await EventingTestHelpers.SubscribeEventingSubscribersAsync(secondApp, cts.Token);

        var firstInstanceId = firstBuild.GetResolvedResourceName();
        var secondInstanceId = secondBuild.GetResolvedResourceName();
        await StartCoordinatedBuildAsync(firstApp, firstBuild, firstInstanceId, cts.Token);
        Assert.False(File.Exists(firstBuild.BuildLogPath));

        var secondStart = StartCoordinatedBuildAsync(secondApp, secondBuild, secondInstanceId, cts.Token);
        var logs = await ReadLogsAsync(secondApp.Services.GetRequiredService<ResourceLoggerService>(), secondInstanceId, 1, cts.Token);
        Assert.Contains("Waiting for a coordinated build", Assert.Single(logs).Content, StringComparison.Ordinal);
        Assert.False(secondStart.IsCompleted);

        if (opensLog)
        {
            var logPath = Assert.IsType<string>(firstBuild.BuildLogPath);
            Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
            using (var log = OpenBuildLogLikeMSBuild(logPath))
            {
                log.WriteByte(1);
                log.Flush();
                var waitingLogs = await ReadLogsAsync(secondApp.Services.GetRequiredService<ResourceLoggerService>(), secondInstanceId, 2, cts.Token);
                Assert.All(waitingLogs, line => Assert.Contains("Waiting for a coordinated build", line.Content, StringComparison.Ordinal));
                Assert.False(secondStart.IsCompleted);
            }

            // Handoff to the log did not depend on DCP reporting the first build's completion.
            await secondStart.WaitAsync(cts.Token);
        }

        await firstApp.ResourceNotifications.PublishUpdateAsync(firstBuild, firstInstanceId, s => s with { State = KnownResourceStates.FailedToStart });
        await secondStart.WaitAsync(cts.Token);
        await secondApp.ResourceNotifications.PublishUpdateAsync(secondBuild, secondInstanceId, s => s with { State = KnownResourceStates.Finished, ExitCode = 0 });
    }

    [Fact]
    public async Task LaterCoordinatedBuildGroupWaitsForItsPredecessorBeforeReservingDirectory()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(options => options.ProjectDirectory = workspace.Path, outputHelper);
        UseDotnetSdkVersion(builder, null);
        builder.AddDotnetProject("api", CreateProject(workspace.Path, "Api", "Api.csproj"), options => options.ExcludeLaunchProfile = true);
        builder.AddDotnetProject("worker", CreateProject(workspace.Path, "Worker", "Worker.csproj"), options => options.ExcludeLaunchProfile = true)
            .WithBuildEnvironment("BUILD_FLAVOR", "custom");
        await using var app = builder.Build();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(TestConstants.LongTimeoutTimeSpan);
        await app.ExecuteBeforeStartHooksAsync(cts.Token);
        var firstBuild = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>(), resource => resource.Name == DotnetProjectBuildCoordinator.BuildResourceName);
        var secondBuild = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>(), resource => !ReferenceEquals(resource, firstBuild));

        var secondStart = StartCoordinatedBuildAsync(app, secondBuild, secondBuild.GetResolvedResourceName(), cts.Token);
        Assert.False(secondStart.IsCompleted);
        await StartCoordinatedBuildAsync(app, firstBuild, firstBuild.GetResolvedResourceName(), cts.Token);
        await app.ResourceNotifications.PublishUpdateAsync(firstBuild, s => s with { State = KnownResourceStates.Finished, ExitCode = 0 });
        await secondStart.WaitAsync(cts.Token);
        await app.ResourceNotifications.PublishUpdateAsync(secondBuild, s => s with { State = KnownResourceStates.Finished, ExitCode = 0 });
    }

    [Fact]
    public async Task CoordinatedBuildUsesItsOwnFileLogWhenRunningBuildOutlastsWait()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        UseDotnetSdkVersion(builder, null);
        var projectPath = CreateProject(workspace.Path, "Api", "Api.csproj");
        builder.AddDotnetProject("api", projectPath, options => options.ExcludeLaunchProfile = true);
        await using var app = builder.Build();
        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        buildResource.RunningBuildWaitTimeout = TimeSpan.Zero;
        await EventingTestHelpers.SubscribeEventingSubscribersAsync(
            app,
            TestContext.Current.CancellationToken);
        var logsDirectory = Directory.CreateDirectory(Path.Combine(buildResource.BuildDirectory, "logs")).FullName;
        using var runningBuildLog = OpenBuildLogLikeMSBuild(Path.Combine(logsDirectory, "1.__dotnet-project-build.log"));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(TestConstants.LongTimeoutTimeSpan);
        var instanceId = buildResource.GetResolvedResourceName();
        await StartCoordinatedBuildAsync(app, buildResource, instanceId, cts.Token);
        var logs = await ReadLogsAsync(app.Services.GetRequiredService<ResourceLoggerService>(), instanceId, 2, cts.Token);
        Assert.Collection(
            logs,
            log => Assert.Contains("Waiting for a coordinated build", log.Content, StringComparison.Ordinal),
            log => Assert.Contains("Building anyway.", log.Content, StringComparison.Ordinal));

        var arguments = await ArgumentEvaluator.GetArgumentListAsync(buildResource, app.Services);
        var expected = new List<string> { "build", arguments[1] };
        AddExpectedConfiguration(builder, expected);
        AddExpectedBuildLog(builder, buildResource, expected);
        Assert.Equal(expected, arguments);

        // Building anyway must not fail logger initialization on the log the still-running build holds.
        using var buildLog = OpenBuildLogLikeMSBuild(Assert.IsType<string>(buildResource.BuildLogPath));
        await app.ResourceNotifications.PublishUpdateAsync(buildResource, instanceId, s => s with { State = KnownResourceStates.Finished, ExitCode = 0 });
    }

    [Theory]
    [InlineData("a;b")]
    [InlineData("a=b")]
    public void CoordinatedBuildOmitsFileLogWhenBuildDirectoryCannotBeALoggerParameter(string directoryName)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var buildResource = new DotnetProjectBuildResource(
            "build",
            workspace.Path,
            Path.Combine(workspace.Path, directoryName, ".aspire", "build"),
            TimeProvider.System);

        Assert.Null(buildResource.BuildLogPath);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("10.0.999")]
    [InlineData("11.0.100-preview.7.25380.108")]
    [InlineData("11.0.100-rc.0.1")]
    public async Task CoordinatedBuildOmitsMultiThreadedSwitchWhenUnsupported(string? version)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        UseDotnetSdkVersion(builder, version);
        var projectPath = CreateProject(workspace.Path, "Api", "Api.csproj");
        builder.AddDotnetProject("api", projectPath, options => options.ExcludeLaunchProfile = true);
        await using var app = builder.Build();

        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        await EventingTestHelpers.SubscribeEventingSubscribersAsync(
            app,
            TestContext.Current.CancellationToken);
        await builder.Eventing.PublishAsync(
            new BeforeResourceStartedEvent(buildResource, app.Services),
            TestContext.Current.CancellationToken);
        var args = await ArgumentEvaluator.GetArgumentListAsync(buildResource, app.Services);

        var expected = new List<string> { "build", Assert.IsType<string>(args[1]) };
        AddExpectedConfiguration(builder, expected);
        AddExpectedBuildLog(builder, buildResource, expected);
        Assert.Equal(expected, args);
    }

    [Theory]
    [InlineData(".csproj", false, "11.0.100-rc.1", true)]
    [InlineData(".csproj", true, "11.0.100-rc.1", true)]
    [InlineData(".csproj", false, "10.0.999", false)]
    [InlineData(".csproj", false, null, false)]
    [InlineData(".cs", false, "11.0.100-rtm.26473.104", true)]
    [InlineData(".cs", false, "11.0.100-rc.1", false)]
    public async Task DisablingMultithreadedBuildAppliesToBuildAndRebuild(
        string extension,
        bool customizedBuild,
        string? sdkVersion,
        bool supportsSwitch)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        builder.Configuration["Aspire:Dotnet:DisableMultithreadedBuild"] = "true";
        UseDotnetSdkVersion(builder, sdkVersion);
        var path = extension == ".cs"
            ? Path.Combine(workspace.Path, "worker.cs")
            : CreateProject(workspace.Path, "Worker", "Worker.csproj");
        if (extension == ".cs")
        {
            File.WriteAllText(path, "System.Console.WriteLine(\"Hello\");");
        }

        var project = builder.AddDotnetProject("worker", path, options => options.ExcludeLaunchProfile = true);
        if (customizedBuild)
        {
            project.WithBuildEnvironment("BUILD_FLAVOR", "custom");
        }

        await using var app = builder.Build();
        await EventingTestHelpers.SubscribeEventingSubscribersAsync(app, TestContext.Current.CancellationToken);
        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);
        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        var rebuilder = Assert.Single(builder.Resources.OfType<ProjectRebuilderResource>());

        await builder.Eventing.PublishAsync(
            new BeforeResourceStartedEvent(buildResource, app.Services),
            TestContext.Current.CancellationToken);
        var buildArgs = await ArgumentEvaluator.GetArgumentListAsync(buildResource, app.Services);
        var expectedBuildArgs = new List<string> { "build", buildArgs[1] };
        if (supportsSwitch)
        {
            expectedBuildArgs.Add("-mt:false");
        }
        AddExpectedConfiguration(builder, expectedBuildArgs);
        if (extension == ".csproj")
        {
            AddExpectedBuildLog(builder, buildResource, expectedBuildArgs);
        }
        Assert.Equal(expectedBuildArgs, buildArgs.Where(argument => !argument.StartsWith('@')));

        await app.ResourceNotifications.PublishUpdateAsync(
            buildResource,
            snapshot => snapshot with { State = KnownResourceStates.Finished, ExitCode = 0 });
        await builder.Eventing.PublishAsync(
            new BeforeResourceStartedEvent(rebuilder, app.Services),
            TestContext.Current.CancellationToken);
        var rebuildArgs = await ArgumentEvaluator.GetArgumentListAsync(rebuilder, app.Services);
        var expectedRebuildArgs = new List<string> { "build", NormalizeProjectPath(path) };
        if (supportsSwitch)
        {
            expectedRebuildArgs.Add("-mt:false");
        }
        AddExpectedConfiguration(builder, expectedRebuildArgs);
        Assert.Equal(expectedRebuildArgs, rebuildArgs.Where(argument => !argument.StartsWith('@')));
    }

    [Fact]
    public async Task MultithreadedBuildSettingIsReevaluatedOnRestart()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        UseDotnetSdkVersion(builder, "11.0.100-rc.1");
        var projectPath = CreateProject(workspace.Path, "Api", "Api.csproj");
        builder.AddDotnetProject("api", projectPath, options => options.ExcludeLaunchProfile = true);
        builder.Configuration["Aspire:Dotnet:DisableMultithreadedBuild"] = "true";
        await using var app = builder.Build();
        await EventingTestHelpers.SubscribeEventingSubscribersAsync(app, TestContext.Current.CancellationToken);

        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        await builder.Eventing.PublishAsync(
            new BeforeResourceStartedEvent(buildResource, app.Services),
            TestContext.Current.CancellationToken);
        var firstArgs = await ArgumentEvaluator.GetArgumentListAsync(buildResource, app.Services);
        var firstExpected = new List<string> { "build", firstArgs[1], "-mt:false" };
        AddExpectedConfiguration(builder, firstExpected);
        AddExpectedBuildLog(builder, buildResource, firstExpected);
        Assert.Equal(firstExpected, firstArgs);

        builder.Configuration["Aspire:Dotnet:DisableMultithreadedBuild"] = "false";
        ForgetCachedCallbackResults(buildResource);
        await builder.Eventing.PublishAsync(
            new BeforeResourceStartedEvent(buildResource, app.Services),
            TestContext.Current.CancellationToken);
        var secondArgs = await ArgumentEvaluator.GetArgumentListAsync(buildResource, app.Services);
        var secondExpected = new List<string> { "build", secondArgs[1], CoordinatedProjectBuildMode };
        AddExpectedConfiguration(builder, secondExpected);
        AddExpectedBuildLog(builder, buildResource, secondExpected);
        Assert.Equal(secondExpected, secondArgs);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("true", true)]
    [InlineData("false", false)]
    [InlineData("0", false)]
    [InlineData("1", true)]
    [InlineData("2", true)]
    [InlineData("-1", true)]
    [InlineData("", false)]
    [InlineData("invalid", false)]
    public async Task MultithreadedBuildSettingUsesSharedBooleanParsing(string? value, bool disableMultithreadedBuild)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        UseDotnetSdkVersion(builder, "11.0.100-rc.1");
        var projectPath = CreateProject(workspace.Path, "Api", "Api.csproj");
        builder.AddDotnetProject("api", projectPath, options => options.ExcludeLaunchProfile = true);
        builder.Configuration["Aspire:Dotnet:DisableMultithreadedBuild"] = value;
        await using var app = builder.Build();
        await EventingTestHelpers.SubscribeEventingSubscribersAsync(app, TestContext.Current.CancellationToken);
        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);
        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        await app.ResourceNotifications.PublishUpdateAsync(
            buildResource,
            snapshot => snapshot with { State = KnownResourceStates.Finished, ExitCode = 0 });
        var rebuilder = Assert.Single(builder.Resources.OfType<ProjectRebuilderResource>());
        await builder.Eventing.PublishAsync(
            new BeforeResourceStartedEvent(rebuilder, app.Services),
            TestContext.Current.CancellationToken);

        // Traversal builds already use -mt:false on Windows, so inspect the project rebuilder to expose false defaults.
        var args = await ArgumentEvaluator.GetArgumentListAsync(rebuilder, app.Services);
        var expected = new List<string> { "build", NormalizeProjectPath(projectPath), disableMultithreadedBuild ? "-mt:false" : "-mt" };
        AddExpectedConfiguration(builder, expected);
        Assert.Equal(expected, args);
    }

    [Theory]
    [InlineData("11.0.100-rc.1", "10.0.999", true, false)]
    [InlineData("10.0.999", "11.0.100-rc.1", false, true)]
    public async Task CoordinatedBuildReevaluatesMultiThreadedSwitchWhenGlobalJsonChanges(
        string firstVersion,
        string secondVersion,
        bool firstSupportsMultiThreadedBuild,
        bool secondSupportsMultiThreadedBuild)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var globalJsonPath = Path.Combine(workspace.Path, "global.json");
        File.WriteAllText(
            globalJsonPath,
            JsonSerializer.Serialize(new { sdk = new { version = firstVersion } }));
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var processRunner = new TestProcessRunner();
        processRunner.EnqueueResult(output: [firstVersion]);
        processRunner.EnqueueResult(output: [secondVersion]);
        var versionProvider = new DotnetSdkVersionProvider(
            processRunner,
            NullLogger<DotnetSdkVersionProvider>.Instance,
            CancellationToken.None);
        var projectPath = CreateProject(workspace.Path, "Api", "Api.csproj");
        builder.AddDotnetProject("api", projectPath, options => options.ExcludeLaunchProfile = true);
        await using var app = builder.Build();

        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        var eventing = new DistributedApplicationEventing();
        await new DotnetBuildCommandEventingSubscriber(versionProvider).SubscribeAsync(
            eventing,
            app.Services.GetRequiredService<DistributedApplicationExecutionContext>(),
            TestContext.Current.CancellationToken);
        await eventing.PublishAsync(
            new BeforeResourceStartedEvent(buildResource, app.Services),
            TestContext.Current.CancellationToken);
        var firstArgs = await ArgumentEvaluator.GetArgumentListAsync(buildResource, app.Services);
        var firstExpected = new List<string> { "build", Assert.IsType<string>(firstArgs[1]) };
        if (firstSupportsMultiThreadedBuild)
        {
            firstExpected.Add(CoordinatedProjectBuildMode);
        }

        AddExpectedConfiguration(builder, firstExpected);
        AddExpectedBuildLog(builder, buildResource, firstExpected);
        Assert.Equal(firstExpected, firstArgs);

        File.WriteAllText(
            globalJsonPath,
            JsonSerializer.Serialize(new { sdk = new { version = secondVersion } }));
        ForgetCachedCallbackResults(buildResource);
        await eventing.PublishAsync(
            new BeforeResourceStartedEvent(buildResource, app.Services),
            TestContext.Current.CancellationToken);
        var secondArgs = await ArgumentEvaluator.GetArgumentListAsync(buildResource, app.Services);
        var secondExpected = new List<string> { "build", Assert.IsType<string>(secondArgs[1]) };
        if (secondSupportsMultiThreadedBuild)
        {
            secondExpected.Add(CoordinatedProjectBuildMode);
        }

        AddExpectedConfiguration(builder, secondExpected);
        AddExpectedBuildLog(builder, buildResource, secondExpected);
        Assert.Equal(secondExpected, secondArgs);
        Assert.Equal(2, processRunner.ProcessSpecs.Count);
    }

    [Fact]
    public async Task DirectBuildAndRebuilderProbeSdkUsingCurrentBuildEnvironment()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var processRunner = new TestProcessRunner();
        processRunner.EnqueueResult(output: ["11.0.100-rc.1"]);
        processRunner.EnqueueResult(output: ["10.0.999"]);
        builder.Services.AddSingleton<IDotnetSdkVersionProvider>(
            new DotnetSdkVersionProvider(
                processRunner,
                NullLogger<DotnetSdkVersionProvider>.Instance,
                CancellationToken.None));
        var projectPath = CreateProject(workspace.Path, "Worker", "Worker.csproj");
        var firstDotnetPath = Path.Combine(workspace.Path, "first-sdk");
        var secondDotnetPath = Path.Combine(workspace.Path, "second-sdk");
        var dotnetPath = firstDotnetPath;
        builder.AddDotnetProject("worker", projectPath, options => options.ExcludeLaunchProfile = true)
            .WithBuildEnvironment(context => context.EnvironmentVariables["PATH"] = dotnetPath);
        await using var app = builder.Build();

        await EventingTestHelpers.SubscribeEventingSubscribersAsync(
            app,
            TestContext.Current.CancellationToken);
        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        var rebuilder = Assert.Single(builder.Resources.OfType<ProjectRebuilderResource>());
        await builder.Eventing.PublishAsync(
            new BeforeResourceStartedEvent(buildResource, app.Services),
            TestContext.Current.CancellationToken);
        var buildArguments = await ArgumentEvaluator.GetArgumentListAsync(
            buildResource,
            app.Services);
        var expectedBuildArguments = new List<string> { "build", projectPath, "-mt" };
        AddExpectedConfiguration(builder, expectedBuildArguments);
        AddExpectedBuildLog(builder, buildResource, expectedBuildArguments);
        Assert.Equal(expectedBuildArguments, buildArguments.Where(argument => !argument.StartsWith('@')));
        await app.ResourceNotifications.PublishUpdateAsync(
            buildResource,
            snapshot => snapshot with
            {
                State = KnownResourceStates.Finished,
                ExitCode = 0,
            });

        dotnetPath = secondDotnetPath;
        ForgetCachedCallbackResults(rebuilder);
        await builder.Eventing.PublishAsync(
            new BeforeResourceStartedEvent(rebuilder, app.Services),
            TestContext.Current.CancellationToken);
        var rebuildArguments = await ArgumentEvaluator.GetArgumentListAsync(
            rebuilder,
            app.Services);
        var expectedRebuildArguments = new List<string> { "build", projectPath };
        AddExpectedConfiguration(builder, expectedRebuildArguments);
        Assert.Equal(expectedRebuildArguments, rebuildArguments.Where(argument => !argument.StartsWith('@')));
        await app.ResourceNotifications.PublishUpdateAsync(
            rebuilder,
            snapshot => snapshot with
            {
                State = KnownResourceStates.Finished,
                ExitCode = 0,
            });

        Assert.Collection(
            processRunner.ProcessSpecs,
            processSpec => Assert.Equal(firstDotnetPath, processSpec.EnvironmentVariables["PATH"]),
            processSpec => Assert.Equal(secondDotnetPath, processSpec.EnvironmentVariables["PATH"]));
    }

    [Fact]
    public void LegacyVisualStudioProjectDebugSessionCreatesBuildWithoutSuppressingIdeBuild()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        builder.Configuration["DEBUG_SESSION_PORT"] = "localhost:12345";

        var projectPath = CreateProject(workspace.Path, "Api", "Api.csproj");
        var project = builder.AddDotnetProject("api", projectPath, options => options.ExcludeLaunchProfile = true);

        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        AssertBuildDependency(project.Resource, buildResource);
        Assert.Single(project.Resource.Annotations.OfType<DotnetProgramBuildCompletionAnnotation>());
        Assert.False(Assert.Single(project.Resource.Annotations.OfType<DotnetProjectMetadata>()).SuppressBuild);
        Assert.Equal(
            KnownLaunchConfigurationTypes.Project,
            Assert.Single(project.Resource.Annotations.OfType<SupportsDebuggingAnnotation>()).LaunchConfigurationType);
        Assert.True(project.Resource.SupportsDebugging(builder.Configuration, out _));
    }

    [Fact]
    [RequiresTools(["dotnet"])]
    public async Task LegacyVisualStudioBuildProducesProjectOutputBeforeIdeLaunch()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var sharedProject = CreateSharedProject(workspace.Path);
        var projectPath = CreateConsoleProject(workspace.Path, "Api", sharedProject);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        builder.Configuration["DEBUG_SESSION_PORT"] = "localhost:12345";
        var project = builder.AddDotnetProject("api", projectPath, options => options.ExcludeLaunchProfile = true);
        await using var app = builder.Build();

        await EventingTestHelpers.SubscribeEventingSubscribersAsync(
            app,
            TestContext.Current.CancellationToken);
        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        await builder.Eventing.PublishAsync(
            new BeforeResourceStartedEvent(buildResource, app.Services),
            TestContext.Current.CancellationToken);
        var buildArguments = await ArgumentEvaluator.GetArgumentListAsync(buildResource, app.Services);
        var buildEnvironment = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(
            buildResource,
            serviceProvider: app.Services);
        var buildResult = await new DefaultProcessRunner().RunAndCaptureTextAsync(
            buildResource.Command,
            buildArguments,
            buildResource.WorkingDirectory,
            buildEnvironment,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(
            buildResult.ExitCode == 0,
            $"{buildResult.StandardOutput}{Environment.NewLine}{buildResult.StandardError}");
        Assert.True(File.Exists(Path.Combine(
            Path.GetDirectoryName(projectPath)!,
            "bin",
            string.IsNullOrEmpty(buildResource.BuildConfiguration) ? "Debug" : buildResource.BuildConfiguration,
            "net10.0",
            "Api.dll")));

        var launchConfiguration = Assert.IsType<ProjectLaunchConfiguration>(
            await project.Resource.CreateLaunchConfigurationAsync(
                LaunchConfigurationTestHelpers.CreateCallbackContext(
                    project.Resource,
                    ExecutableLaunchMode.Debug)));
        Assert.Equal(KnownLaunchConfigurationTypes.Project, launchConfiguration.Type);
        Assert.False(launchConfiguration.SuppressBuild);
        Assert.Null(launchConfiguration.BuildEnvironment);
        Assert.Null(launchConfiguration.BuildWorkingDirectory);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LegacyIdeProjectWithBuildEnvironmentFailsBeforeBuild(bool advertisesProjectCapability)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        builder.Configuration["DEBUG_SESSION_PORT"] = "localhost:12345";
        if (advertisesProjectCapability)
        {
            builder.Configuration[KnownConfigNames.DebugSessionInfo] = JsonSerializer.Serialize(new RunSessionInfo
            {
                ProtocolsSupported = ["test"],
                SupportedLaunchConfigurations = [KnownLaunchConfigurationTypes.Project]
            });
        }

        var projectPath = CreateProject(workspace.Path, "Api", "Api.csproj");
        builder.AddDotnetProject("api", projectPath, options => options.ExcludeLaunchProfile = true)
            .WithBuildEnvironment("OutputPath", "bin/custom/");
        await using var app = builder.Build();

        var exception = await Assert.ThrowsAsync<DistributedApplicationException>(
            () => app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken));

        Assert.Equal(
            $"The .NET project resource 'api' uses WithBuildEnvironment, but Aspire can use only the legacy " +
            $"'{KnownLaunchConfigurationTypes.Project}' launch contract for the active IDE session and cannot reliably " +
            $"launch output produced with project-specific build settings. Use an IDE that advertises " +
            $"'{KnownLaunchConfigurationTypes.ProjectWithExternalBuild}', run the application outside this IDE, or " +
            "remove the build customization.",
            exception.Message);
    }

    [Fact]
    public async Task LegacyIdeWithAppWideBuildEnvironmentFailsBeforeBuild()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        builder.Configuration["DEBUG_SESSION_PORT"] = "localhost:12345";
        builder.WithDotnetBuildEnvironment("BUILD_FLAVOR", "custom");
        var projectPath = CreateProject(workspace.Path, "Api", "Api.csproj");
        builder.AddDotnetProject("api", projectPath, options => options.ExcludeLaunchProfile = true);
        await using var app = builder.Build();

        var exception = await Assert.ThrowsAsync<DistributedApplicationException>(
            () => app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken));

        Assert.Equal(
            $"The AppHost uses WithDotnetBuildEnvironment, but Aspire can use only the legacy " +
            $"'{KnownLaunchConfigurationTypes.Project}' launch contract for the active IDE session and cannot " +
            "reliably launch output produced with app-wide build settings. Use an IDE that advertises " +
            $"'{KnownLaunchConfigurationTypes.ProjectWithExternalBuild}', run the application outside this IDE, or " +
            "remove the build customization.",
            exception.Message);
    }

    [Fact]
    public async Task AppWideBuildEnvironmentAppliesToTraversalAndProjectBuilds()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        builder.WithDotnetBuildEnvironment("BUILD_FLAVOR", "global");
        var apiPath = CreateProject(workspace.Path, "Api", "Api.csproj");
        var workerPath = CreateProject(workspace.Path, "Worker", "Worker.csproj");
        var api = builder.AddDotnetProject("api", apiPath, options => options.ExcludeLaunchProfile = true);
        builder.AddDotnetProject("worker", workerPath, options => options.ExcludeLaunchProfile = true)
            .WithBuildEnvironment("BUILD_FLAVOR", "resource");
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var buildResources = builder.Resources.OfType<DotnetProjectBuildResource>().ToArray();
        Assert.Collection(
            buildResources,
            traversalBuild => Assert.Equal([NormalizeProjectPath(apiPath)], traversalBuild.ProjectPaths),
            directBuild => Assert.Equal([NormalizeProjectPath(workerPath)], directBuild.ProjectPaths));

        var traversalEnvironment = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(
            buildResources[0],
            serviceProvider: app.Services);
        var traversalArguments = await ArgumentEvaluator.GetArgumentListAsync(buildResources[0], app.Services);
        var traversalResponseFile = Assert.Single(traversalArguments, argument => argument.StartsWith('@'));
        var traversalResponseFileContents = File.ReadAllLines(traversalResponseFile[1..]);

        var directEnvironment = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(
            buildResources[1],
            serviceProvider: app.Services);
        var directArguments = await ArgumentEvaluator.GetArgumentListAsync(buildResources[1], app.Services);
        var directResponseFile = Assert.Single(directArguments, argument => argument.StartsWith('@'));
        var directResponseFileContents = File.ReadAllLines(directResponseFile[1..]);

        Assert.Equal("global", traversalEnvironment["BUILD_FLAVOR"]);
        Assert.Equal(["\"--property:BUILD_FLAVOR=global\""], traversalResponseFileContents);
        Assert.Equal("resource", directEnvironment["BUILD_FLAVOR"]);
        Assert.Equal(["\"--property:BUILD_FLAVOR=resource\""], directResponseFileContents);
        Assert.Equal(
            "global",
            api.Resource.Annotations.OfType<DotnetProjectMetadata>().Single().BuildEnvironment["BUILD_FLAVOR"]);
        Assert.Equal(
            "resource",
            builder.Resources
                .OfType<DotnetProjectResource>()
                .Single(resource => resource.Name == "worker")
                .Annotations.OfType<DotnetProjectMetadata>()
                .Single()
                .BuildEnvironment["BUILD_FLAVOR"]);
    }

    [Fact]
    public void ProjectCapabilityWithoutExternalBuildCreatesBuildWithoutSuppressingIdeBuild()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        builder.Configuration["DEBUG_SESSION_PORT"] = "localhost:12345";
        builder.Configuration[KnownConfigNames.DebugSessionInfo] = JsonSerializer.Serialize(new RunSessionInfo
        {
            ProtocolsSupported = ["test"],
            SupportedLaunchConfigurations = [KnownLaunchConfigurationTypes.Project]
        });

        var projectPath = CreateProject(workspace.Path, "Api", "Api.csproj");
        var project = builder.AddDotnetProject("api", projectPath, options => options.ExcludeLaunchProfile = true);

        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        AssertBuildDependency(project.Resource, buildResource);
        Assert.Single(project.Resource.Annotations.OfType<DotnetProgramBuildCompletionAnnotation>());
        Assert.False(Assert.Single(project.Resource.Annotations.OfType<DotnetProjectMetadata>()).SuppressBuild);
        Assert.Equal(
            KnownLaunchConfigurationTypes.Project,
            Assert.Single(project.Resource.Annotations.OfType<SupportsDebuggingAnnotation>()).LaunchConfigurationType);
        Assert.True(project.Resource.SupportsDebugging(builder.Configuration, out _));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task LegacyIdeFileAppWaitsForFinalProjectBuild(
        bool advertisesProjectCapability,
        bool fileFirst)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        builder.Configuration["DEBUG_SESSION_PORT"] = "localhost:12345";
        if (advertisesProjectCapability)
        {
            builder.Configuration[KnownConfigNames.DebugSessionInfo] = JsonSerializer.Serialize(new RunSessionInfo
            {
                ProtocolsSupported = ["test"],
                SupportedLaunchConfigurations = [KnownLaunchConfigurationTypes.Project]
            });
        }

        var sharedProject = CreateSharedProject(workspace.Path);
        var projectPath = CreateConsoleProject(workspace.Path, "Api", sharedProject);
        var filePath = CreateFileApp(workspace.Path, "Worker", sharedProject);
        IResourceBuilder<DotnetProjectResource> project;
        IResourceBuilder<DotnetProjectResource> fileApp;
        if (fileFirst)
        {
            fileApp = builder.AddDotnetProject("worker", filePath, options => options.ExcludeLaunchProfile = true);
            project = builder.AddDotnetProject("api", projectPath, options => options.ExcludeLaunchProfile = true);
        }
        else
        {
            project = builder.AddDotnetProject("api", projectPath, options => options.ExcludeLaunchProfile = true);
            fileApp = builder.AddDotnetProject("worker", filePath, options => options.ExcludeLaunchProfile = true);
        }

        await using var app = builder.Build();
        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        Assert.Equal([NormalizeProjectPath(projectPath)], buildResource.ProjectPaths);
        AssertBuildDependency(project.Resource, buildResource);
        AssertBuildDependency(fileApp.Resource, buildResource);
        Assert.False(Assert.Single(fileApp.Resource.Annotations.OfType<DotnetProjectMetadata>()).SuppressBuild);

        var fileArgs = await ArgumentEvaluator.GetArgumentListAsync(fileApp.Resource, app.Services);
        if (advertisesProjectCapability)
        {
            Assert.Empty(fileArgs);
        }
        else
        {
            var expectedFileArgs = new List<string> { "run", "--file", filePath, "--no-cache" };
            AddExpectedConfiguration(builder, expectedFileArgs);
            expectedFileArgs.Add("--no-launch-profile");
            Assert.Equal(expectedFileArgs, fileArgs);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LegacyIdeFileAppOnlyWaitsForInitialProjectBuild(bool projectSelected)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var selectedSlice = builder.AddSlice("selected");
        var otherSlice = builder.AddSlice("other");
        builder.Configuration["DEBUG_SESSION_PORT"] = "localhost:12345";
        builder.Configuration["Aspire:Slice"] = "selected";

        var sharedProject = CreateSharedProject(workspace.Path);
        var projectPath = CreateConsoleProject(workspace.Path, "Api", sharedProject);
        var filePath = CreateFileApp(workspace.Path, "Worker", sharedProject);
        var project = builder.AddDotnetProject("api", projectPath, options => options.ExcludeLaunchProfile = true)
            .WithSlices(projectSelected ? selectedSlice : otherSlice);
        var fileApp = builder.AddDotnetProject("worker", filePath, options => options.ExcludeLaunchProfile = true)
            .WithSlices(selectedSlice);

        await using var app = builder.Build();
        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        AssertBuildDependency(project.Resource, buildResource);
        Assert.Equal(!projectSelected, buildResource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        if (projectSelected)
        {
            AssertBuildDependency(fileApp.Resource, buildResource);
        }
        else
        {
            Assert.Empty(fileApp.Resource.Annotations.OfType<WaitAnnotation>());
        }
    }

    [Fact]
    public void ExternalBuildDebugSessionCreatesCoordinatedBuild()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        builder.Configuration["DEBUG_SESSION_PORT"] = "localhost:12345";
        builder.Configuration[KnownConfigNames.DebugSessionInfo] = JsonSerializer.Serialize(new RunSessionInfo
        {
            ProtocolsSupported = ["test"],
            SupportedLaunchConfigurations = [KnownLaunchConfigurationTypes.ProjectWithExternalBuild]
        });

        var projectPath = CreateProject(workspace.Path, "Api", "Api.csproj");
        var project = builder.AddDotnetProject("api", projectPath, options => options.ExcludeLaunchProfile = true);

        Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        Assert.True(Assert.Single(project.Resource.Annotations.OfType<DotnetProjectMetadata>()).SuppressBuild);
        Assert.Equal(
            KnownLaunchConfigurationTypes.ProjectWithExternalBuild,
            Assert.Single(project.Resource.Annotations.OfType<SupportsDebuggingAnnotation>()).LaunchConfigurationType);
    }

    [Theory]
    [InlineData("")]
    [InlineData("node,browser")]
    public void DebugSessionWithoutProjectCapabilityCoordinatesBuildForProcessLaunches(string supportedLaunchConfigurations)
    {
        // VS Code without the C# extension advertises an explicit capability list without "project". DCP then runs
        // project resources as processes, so they need the same single coordinated build as outside an IDE. Otherwise
        // resources that share a project each run an implicit, concurrent `dotnet run` build of it, and one can exit
        // on files the other holds open in obj/.
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        builder.Configuration["DEBUG_SESSION_PORT"] = "localhost:12345";
        builder.Configuration[KnownConfigNames.DebugSessionInfo] = JsonSerializer.Serialize(new RunSessionInfo
        {
            ProtocolsSupported = ["test"],
            SupportedLaunchConfigurations = supportedLaunchConfigurations.Split(',', StringSplitOptions.RemoveEmptyEntries)
        });

        var projectPath = CreateProject(workspace.Path, "Worker", "Worker.csproj");
        var worker = builder.AddDotnetProject("worker", projectPath, options => options.ExcludeLaunchProfile = true);
        var terminal = builder.AddDotnetProject("terminal", projectPath, options => options.ExcludeLaunchProfile = true);

        Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        Assert.All(
            new[] { worker, terminal },
            project =>
            {
                Assert.True(Assert.Single(project.Resource.Annotations.OfType<DotnetProjectMetadata>()).SuppressBuild);
                Assert.Single(project.Resource.Annotations.OfType<DotnetProgramBuildCompletionAnnotation>());
                Assert.False(project.Resource.SupportsDebugging(builder.Configuration, out _));
            });
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("42")]
    public void DebugSessionWithoutAnObjectCapabilityPayloadUsesLegacyProjectLaunch(string debugSessionInfo)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        builder.Configuration["DEBUG_SESSION_PORT"] = "localhost:12345";
        builder.Configuration[KnownConfigNames.DebugSessionInfo] = debugSessionInfo;

        var projectPath = CreateProject(workspace.Path, "Api", "Api.csproj");
        var project = builder.AddDotnetProject("api", projectPath, options => options.ExcludeLaunchProfile = true);

        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        AssertBuildDependency(project.Resource, buildResource);
        Assert.Single(project.Resource.Annotations.OfType<DotnetProgramBuildCompletionAnnotation>());
        Assert.False(Assert.Single(project.Resource.Annotations.OfType<DotnetProjectMetadata>()).SuppressBuild);
        Assert.Equal(
            KnownLaunchConfigurationTypes.Project,
            Assert.Single(project.Resource.Annotations.OfType<SupportsDebuggingAnnotation>()).LaunchConfigurationType);
    }

    [Fact]
    public void MalformedExternalBuildCapabilityUsesLegacyProjectLaunchConsistently()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        builder.Configuration["DEBUG_SESSION_PORT"] = "localhost:12345";
        builder.Configuration[KnownConfigNames.DebugSessionInfo] = $$"""
            {
              "supported_launch_configurations": ["{{KnownLaunchConfigurationTypes.ProjectWithExternalBuild}}"]
            }
            """;

        var projectPath = CreateProject(workspace.Path, "Api", "Api.csproj");
        var project = builder.AddDotnetProject("api", projectPath, options => options.ExcludeLaunchProfile = true);

        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        AssertBuildDependency(project.Resource, buildResource);
        Assert.Single(project.Resource.Annotations.OfType<DotnetProgramBuildCompletionAnnotation>());
        Assert.False(Assert.Single(project.Resource.Annotations.OfType<DotnetProjectMetadata>()).SuppressBuild);
        Assert.Equal(
            KnownLaunchConfigurationTypes.Project,
            Assert.Single(project.Resource.Annotations.OfType<SupportsDebuggingAnnotation>()).LaunchConfigurationType);
        Assert.True(project.Resource.SupportsDebugging(builder.Configuration, out _));
    }

    [Fact]
    public async Task ApplicationServiceProviderDisposesMaterializedBuildResource()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var projectPath = CreateProject(workspace.Path, "Api", "Api.csproj");
        builder.AddDotnetProject("api", projectPath, options => options.ExcludeLaunchProfile = true);
        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);
        var buildProjectPath = await buildResource.WriteBuildProjectAsync(
            NullLogger.Instance,
            TestContext.Current.CancellationToken);
        var hash = Path.GetFileNameWithoutExtension(buildProjectPath)["projects.".Length..];
        Assert.True(buildResource.IsBuildProjectLeaseActive(hash));

        await app.DisposeAsync();

        Assert.False(buildResource.IsBuildProjectLeaseActive(hash));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CoordinatedBuildIsIndependentOfWatchMode(bool watchEnabled)
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Run);
        builder.Configuration["AppHost:Run:WatchEnabled"] = watchEnabled.ToString();

        var project = builder.AddDotnetProject("api", "Api.csproj", options => options.ExcludeLaunchProfile = true)
            .WithReplicas(2);

        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        AssertBuildDependency(project.Resource, buildResource);
    }

    [Theory]
    [InlineData("case")]
    [InlineData("normalization")]
    [InlineData("case-and-normalization")]
    public async Task FileAppCreatedAfterRegistrationUsesFinalPathSpellingForLaunchAndRebuild(string pathAlias)
    {
        Assert.SkipUnless(
            OperatingSystem.IsWindows() || OperatingSystem.IsMacOS(),
            "Path spelling resolution is only supported on Windows and macOS.");
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var workspaceRoot = PathNormalizer.ResolvePathCasing(workspace.Path);
        var appDirectory = Directory.CreateDirectory(Path.Combine(workspaceRoot, "worker")).FullName;
        var filePath = Path.Combine(appDirectory, "Caf\u00e9.cs");
        var suppliedPath = Path.Combine(appDirectory, pathAlias switch
        {
            "case" => "CAF\u00c9.cs",
            "normalization" => "Cafe\u0301.cs",
            _ => "CAFE\u0301.cs",
        });
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspaceRoot,
            outputHelper);
        var file = builder.AddDotnetProject("worker", suppliedPath, options => options.ExcludeLaunchProfile = true);
        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        var rebuilder = Assert.Single(builder.Resources.OfType<ProjectRebuilderResource>());
        var metadata = Assert.Single(file.Resource.Annotations.OfType<DotnetProjectMetadata>());
        Assert.Equal(suppliedPath, metadata.ProjectPath);

        File.WriteAllText(filePath, "System.Console.WriteLine(\"Hello\");");
        Assert.SkipUnless(File.Exists(suppliedPath), $"The filesystem does not support the '{pathAlias}' file-app alias.");
        await using var app = builder.Build();
        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var expectedPath = PathNormalizer.ResolvePathCasing(suppliedPath);
        Assert.NotEqual(suppliedPath, expectedPath);
        Assert.Equal([expectedPath], buildResource.ProjectPaths);
        Assert.Equal(expectedPath, metadata.ProjectPath);
        Assert.Equal(appDirectory, file.Resource.WorkingDirectory);
        Assert.Equal(appDirectory, rebuilder.WorkingDirectory);
        var launchArgs = await ArgumentEvaluator.GetArgumentListAsync(file.Resource, app.Services);
        Assert.Contains(expectedPath, launchArgs);
        var rebuildArgs = await ArgumentEvaluator.GetArgumentListAsync(rebuilder, app.Services);
        Assert.Equal(expectedPath, rebuildArgs[1]);
    }

    [Theory]
    [InlineData("11.0.100-rc.2.26504.105", false, "original")]
    [InlineData("11.0.100-rc.2.26504.105", false, "case")]
    [InlineData("11.0.100-rc.2.26504.105", false, "normalization")]
    [InlineData("11.0.100-rc.2.26504.105", false, "case-and-normalization")]
    [InlineData("11.0.100-rc.2.26504.105", false, "symlink")]
    [InlineData("11.0.100-rtm.26473.104", true, "original")]
    [InlineData("11.0.100-rtm.26473.104", true, "case")]
    [InlineData("11.0.100-rtm.26473.104", true, "normalization")]
    [InlineData("11.0.100-rtm.26473.104", true, "case-and-normalization")]
    [InlineData("11.0.100-rtm.26473.104", true, "symlink")]
    public async Task FileOnlyModelCreatesDirectCoordinatedBuild(
        string sdkVersion,
        bool supportsFileBasedMultiThreadedBuild,
        string pathAlias)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var workspaceRoot = PathNormalizer.ResolvePathCasing(workspace.Path);
        var appDirectory = Directory.CreateDirectory(Path.Combine(workspaceRoot, "Caf\u00e9")).FullName;
        var filePath = Path.Combine(appDirectory, "worker.cs");
        File.WriteAllText(filePath, "System.Console.WriteLine(\"Hello\");");
        var suppliedPath = CreateFileAppPathAlias(filePath, pathAlias);
        var expectedPath = PathNormalizer.ResolvePathCasing(suppliedPath);
        if (pathAlias == "case-and-normalization")
        {
            // Neither a case-only nor a normalization-only comparison matches this alias.
            Assert.Equal(filePath, expectedPath);
        }

        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspaceRoot,
            outputHelper);
        UseDotnetSdkVersion(builder, sdkVersion);

        var file = builder.AddDotnetProject("worker", suppliedPath, options => options.ExcludeLaunchProfile = true);
        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        var rebuilder = Assert.Single(builder.Resources.OfType<ProjectRebuilderResource>());
        AssertBuildDependency(file.Resource, buildResource);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        Assert.Equal([expectedPath], buildResource.ProjectPaths);
        Assert.Equal(expectedPath, Assert.Single(file.Resource.Annotations.OfType<DotnetProjectMetadata>()).ProjectPath);
        Assert.Equal(Path.GetDirectoryName(expectedPath), file.Resource.WorkingDirectory);
        Assert.Equal(Path.GetDirectoryName(expectedPath), rebuilder.WorkingDirectory);
        Assert.Equal(
            expectedPath,
            await buildResource.GetBuildTargetPathAsync(
                NullLogger.Instance,
                TestContext.Current.CancellationToken));
        await EventingTestHelpers.SubscribeEventingSubscribersAsync(
            app,
            TestContext.Current.CancellationToken);
        await builder.Eventing.PublishAsync(
            new BeforeResourceStartedEvent(buildResource, app.Services),
            TestContext.Current.CancellationToken);
        var buildArgs = await ArgumentEvaluator.GetArgumentListAsync(buildResource, app.Services);
        var expectedBuildArgs = new List<string> { "build", expectedPath };
        if (supportsFileBasedMultiThreadedBuild)
        {
            expectedBuildArgs.Add("-mt");
        }

        AddExpectedConfiguration(builder, expectedBuildArgs);
        Assert.Equal(expectedBuildArgs, buildArgs);
        await app.ResourceNotifications.PublishUpdateAsync(
            buildResource,
            snapshot => snapshot with
            {
                State = KnownResourceStates.Finished,
                ExitCode = 0,
            });

        await builder.Eventing.PublishAsync(
            new BeforeResourceStartedEvent(rebuilder, app.Services),
            TestContext.Current.CancellationToken);
        var rebuildArgs = await ArgumentEvaluator.GetArgumentListAsync(rebuilder, app.Services);
        var expectedRebuildArgs = new List<string> { "build", expectedPath };
        if (supportsFileBasedMultiThreadedBuild)
        {
            expectedRebuildArgs.Add("-mt");
        }

        AddExpectedConfiguration(builder, expectedRebuildArgs);
        Assert.Equal(expectedRebuildArgs, rebuildArgs);

        var fileArgs = await ArgumentEvaluator.GetArgumentListAsync(file.Resource, app.Services);
        var expectedFileArgs = new List<string> { "run", "--file", expectedPath, "--no-build" };
        AddExpectedConfiguration(builder, expectedFileArgs);
        expectedFileArgs.Add("--no-launch-profile");
        Assert.Equal(expectedFileArgs, fileArgs);
    }

    [Fact]
    public async Task RebuilderDoesNotForwardAppHostGlobalArtifactsPath()
    {
        // The AppHost's global artifacts path is only forwarded to legacy ProjectResource launches
        // (https://github.com/microsoft/aspire/issues/6887). The coordinated build and launch of
        // AddDotnetProject don't use it, so the rebuild must keep writing to the same output.
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        UseDotnetSdkVersion(builder, "11.0.100-rc.2.26504.105");
        var filePath = Path.Combine(workspace.Path, "worker.cs");
        File.WriteAllText(filePath, "System.Console.WriteLine(\"Hello\");");

        builder.AddDotnetProject("worker", filePath, options => options.ExcludeLaunchProfile = true);
        var rebuilder = Assert.Single(builder.Resources.OfType<ProjectRebuilderResource>());
        await using var app = builder.Build();
        app.Services.GetRequiredService<DistributedApplicationOptions>().GlobalArtifactsPath =
            Path.Combine(workspace.Path, "artifacts");

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);
        await EventingTestHelpers.SubscribeEventingSubscribersAsync(
            app,
            TestContext.Current.CancellationToken);
        await builder.Eventing.PublishAsync(
            new BeforeResourceStartedEvent(rebuilder, app.Services),
            TestContext.Current.CancellationToken);
        var rebuildArgs = await ArgumentEvaluator.GetArgumentListAsync(rebuilder, app.Services);

        var expectedRebuildArgs = new List<string> { "build", filePath };
        AddExpectedConfiguration(builder, expectedRebuildArgs);
        Assert.Equal(expectedRebuildArgs, rebuildArgs);
    }

    [Theory]
    [InlineData(DistributedApplicationOperation.Run)]
    [InlineData(DistributedApplicationOperation.Publish)]
    public void FileAppMetadataPreservesInputPathWithoutCoordination(DistributedApplicationOperation operation)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var workspaceRoot = PathNormalizer.ResolvePathCasing(workspace.Path);
        var appDirectory = Directory.CreateDirectory(Path.Combine(workspaceRoot, "Caf\u00e9")).FullName;
        var filePath = Path.Combine(appDirectory, "worker.cs");
        File.WriteAllText(filePath, "System.Console.WriteLine(\"Hello\");");
        var suppliedPath = CreateFileAppPathAlias(filePath, "case");
        using var builder = TestDistributedApplicationBuilder.Create(operation, outputHelper);
        if (operation == DistributedApplicationOperation.Run)
        {
            builder.Configuration["DEBUG_SESSION_PORT"] = "localhost:12345";
        }

        var file = builder.AddDotnetProject("worker", suppliedPath, options => options.ExcludeLaunchProfile = true);
        var metadata = Assert.Single(file.Resource.Annotations.OfType<DotnetProjectMetadata>());

        Assert.Equal(suppliedPath, metadata.ProjectPath);
        Assert.Equal(Path.GetDirectoryName(suppliedPath), file.Resource.WorkingDirectory);
        Assert.False(metadata.SuppressBuild);
        Assert.Empty(builder.Resources.OfType<DotnetProjectBuildResource>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MixedModelSerializesProjectAndFileBuilds(bool fileFirst)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var versionProvider = UseDotnetSdkVersion(builder, "11.0.100-rtm.26473.104");
        var projectPath = CreateProject(workspace.Path, "Api", "Api.csproj");
        var fileDirectory = Directory.CreateDirectory(Path.Combine(workspace.Path, "worker"));
        var filePath = Path.Combine(fileDirectory.FullName, "worker.cs");
        File.WriteAllText(filePath, "System.Console.WriteLine(\"Hello\");");

        IResourceBuilder<DotnetProjectResource> project;
        IResourceBuilder<DotnetProjectResource> file;
        if (fileFirst)
        {
            file = builder.AddDotnetProject("worker", filePath, options => options.ExcludeLaunchProfile = true);
            project = builder.AddDotnetProject("api", projectPath, options => options.ExcludeLaunchProfile = true);
        }
        else
        {
            project = builder.AddDotnetProject("api", projectPath, options => options.ExcludeLaunchProfile = true);
            file = builder.AddDotnetProject("worker", filePath, options => options.ExcludeLaunchProfile = true);
        }

        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var buildResources = builder.Resources.OfType<DotnetProjectBuildResource>().ToArray();
        var projectBuild = Assert.Single(
            buildResources,
            build => build.ProjectPaths.SequenceEqual([NormalizeProjectPath(projectPath)]));
        var fileBuild = Assert.Single(
            buildResources,
            build => build.ProjectPaths.SequenceEqual([NormalizeProjectPath(filePath)]));
        Assert.Equal(
            fileFirst ? "__dotnet-project-build-2" : "__dotnet-project-build",
            projectBuild.Name);
        Assert.Equal(
            fileFirst ? "__dotnet-project-build" : "__dotnet-project-build-2",
            fileBuild.Name);
        var projectBuildTarget = await projectBuild.GetBuildTargetPathAsync(
            NullLogger.Instance,
            TestContext.Current.CancellationToken);
        var fileBuildTarget = await fileBuild.GetBuildTargetPathAsync(
            NullLogger.Instance,
            TestContext.Current.CancellationToken);
        Assert.EndsWith(
            ".proj",
            projectBuildTarget,
            StringComparison.Ordinal);
        Assert.Equal(filePath, fileBuildTarget);
        AssertBuildDependency(
            fileFirst ? projectBuild : fileBuild,
            fileFirst ? fileBuild : projectBuild);
        var finalBuild = buildResources[^1];
        AssertBuildDependency(project.Resource, finalBuild);
        AssertBuildDependency(file.Resource, finalBuild);

        var eventing = new DistributedApplicationEventing();
        await new DotnetBuildCommandEventingSubscriber(versionProvider).SubscribeAsync(
            eventing,
            app.Services.GetRequiredService<DistributedApplicationExecutionContext>(),
            TestContext.Current.CancellationToken);
        await eventing.PublishAsync(
            new BeforeResourceStartedEvent(projectBuild, app.Services),
            TestContext.Current.CancellationToken);
        await eventing.PublishAsync(
            new BeforeResourceStartedEvent(fileBuild, app.Services),
            TestContext.Current.CancellationToken);
        var projectBuildArgs = await ArgumentEvaluator.GetArgumentListAsync(projectBuild, app.Services);
        var expectedProjectBuildArgs = new List<string> { "build", projectBuildTarget, CoordinatedProjectBuildMode };
        AddExpectedConfiguration(builder, expectedProjectBuildArgs);
        AddExpectedBuildLog(builder, projectBuild, expectedProjectBuildArgs);
        Assert.Equal(expectedProjectBuildArgs, projectBuildArgs);
        var fileBuildArgs = await ArgumentEvaluator.GetArgumentListAsync(fileBuild, app.Services);
        var expectedFileBuildArgs = new List<string> { "build", fileBuildTarget, "-mt" };
        AddExpectedConfiguration(builder, expectedFileBuildArgs);
        Assert.Equal(expectedFileBuildArgs, fileBuildArgs);

        var fileArgs = await ArgumentEvaluator.GetArgumentListAsync(file.Resource, app.Services);
        var expectedFileArgs = new List<string> { "run", "--file", filePath, "--no-build" };
        AddExpectedConfiguration(builder, expectedFileArgs);
        expectedFileArgs.Add("--no-launch-profile");
        Assert.Equal(expectedFileArgs, fileArgs);
    }

    [Fact]
    [RequiresTools(["dotnet"])]
    public async Task FileAppsWithSharedProjectReferenceUseSerializedDirectBuilds()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper).WithResourceCleanUp(true);
        var sharedProject = CreateSharedProject(workspace.Path);
        var firstPath = CreateFileApp(workspace.Path, "First", sharedProject);
        var secondPath = CreateFileApp(workspace.Path, "Second", sharedProject);
        var firstSentinel = Path.Combine(workspace.Path, "first-ran.txt");
        var secondSentinel = Path.Combine(workspace.Path, "second-ran.txt");
        var first = builder.AddDotnetProject("first", firstPath, options => options.ExcludeLaunchProfile = true)
            .WithArgs(firstSentinel);
        var second = builder.AddDotnetProject("second", secondPath, options => options.ExcludeLaunchProfile = true)
            .WithArgs(secondSentinel);
        await using var app = builder.Build();

        using (var startCts = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan))
        {
            await app.StartAsync(startCts.Token);
        }

        using (var completionCts = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan))
        {
            var completionEvents = await Task.WhenAll(
                app.ResourceNotifications.WaitForResourceAsync(
                    "first",
                    resourceEvent =>
                        resourceEvent.Snapshot.State?.Text == KnownResourceStates.Finished &&
                        resourceEvent.Snapshot.ExitCode is not null,
                    completionCts.Token),
                app.ResourceNotifications.WaitForResourceAsync(
                    "second",
                    resourceEvent =>
                        resourceEvent.Snapshot.State?.Text == KnownResourceStates.Finished &&
                        resourceEvent.Snapshot.ExitCode is not null,
                    completionCts.Token));
            Assert.All(completionEvents, resourceEvent => Assert.Equal(0, resourceEvent.Snapshot.ExitCode));
        }

        var buildResources = builder.Resources.OfType<DotnetProjectBuildResource>().ToArray();
        Assert.Collection(
            buildResources,
            build => Assert.Equal([NormalizeProjectPath(firstPath)], build.ProjectPaths),
            build => Assert.Equal([NormalizeProjectPath(secondPath)], build.ProjectPaths));
        var buildTargets = await Task.WhenAll(buildResources.Select(build =>
            build.GetBuildTargetPathAsync(NullLogger.Instance, TestContext.Current.CancellationToken)));
        Assert.Equal([firstPath, secondPath], buildTargets);
        AssertBuildDependency(buildResources[1], buildResources[0]);
        AssertBuildDependency(first.Resource, buildResources[1]);
        AssertBuildDependency(second.Resource, buildResources[1]);

        foreach (var (resource, path) in new[] { (first.Resource, firstPath), (second.Resource, secondPath) })
        {
            var args = await ArgumentEvaluator.GetArgumentListAsync(resource, app.Services);
            var expected = new List<string> { "run", "--file", path, "--no-build" };
            AddExpectedConfiguration(builder, expected);
            expected.Add("--no-launch-profile");
            expected.Add(resource == first.Resource ? firstSentinel : secondSentinel);
            Assert.Equal(expected, args);
        }

        using var stopCts = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan);
        await app.StopAsync(stopCts.Token);

        Assert.Equal("shared", File.ReadAllText(firstSentinel));
        Assert.Equal("shared", File.ReadAllText(secondSentinel));
        Assert.Equal(2, File.ReadAllLines(GetBuildCountPath(sharedProject)).Length);
    }

    [Theory]
    [InlineData("original")]
    [InlineData("case")]
    [InlineData("normalization")]
    [InlineData("symlink")]
    [RequiresTools(["dotnet"])]
    public async Task FileAppRebuildCommandBuildsEditedSourceAndRestartsResource(string pathAlias)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var workspaceRoot = PathNormalizer.ResolvePathCasing(workspace.Path);
        var appDirectory = Directory.CreateDirectory(Path.Combine(workspaceRoot, "Caf\u00e9")).FullName;
        var appPath = Path.Combine(appDirectory, "worker.cs");
        var sentinelPath = Path.Combine(workspaceRoot, "worker-ran.txt");
        WriteFileApp("initial");
        var suppliedPath = CreateFileAppPathAlias(appPath, pathAlias);

        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspaceRoot,
            outputHelper).WithResourceCleanUp(true);
        var resource = builder.AddDotnetProject(
                "worker",
                suppliedPath,
                options => options.ExcludeLaunchProfile = true)
            .WithEnvironment("SENTINEL_PATH", sentinelPath);
        await using var app = builder.Build();

        using (var startCts = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan))
        {
            await app.StartAsync(startCts.Token);
        }

        await AsyncTestHelpers.AssertIsTrueRetryAsync(
            () => MarkerHasValue(sentinelPath, "initial"),
            "The initial file app should write its source-version marker.",
            retries: 20);

        WriteFileApp("updated");
        var rebuildResult = await app.ResourceCommands.ExecuteCommandAsync(
            resource.Resource,
            KnownResourceCommands.RebuildCommand,
            TestContext.Current.CancellationToken);

        Assert.True(rebuildResult.Success);
        await AsyncTestHelpers.AssertIsTrueRetryAsync(
            () => MarkerHasValue(sentinelPath, "updated"),
            "The rebuilt file app should restart from the edited source.",
            retries: 20);

        using var stopCts = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan);
        await app.StopAsync(stopCts.Token);

        void WriteFileApp(string marker)
        {
            File.WriteAllText(appPath, $$"""
                var sentinelPath = Environment.GetEnvironmentVariable("SENTINEL_PATH")!;
                await File.WriteAllTextAsync(sentinelPath, "{{marker}}");
                await Task.Delay(Timeout.InfiniteTimeSpan);
                """);
        }
    }

    [Fact]
    public void DuplicateProjectPathsProduceOneBuildEntryAndOneWait()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Run);
        var projectPath = Path.Combine(builder.AppHostDirectory, "Api", "Api.csproj");

        var first = builder.AddDotnetProject("api", projectPath, options => options.ExcludeLaunchProfile = true);
        var second = builder.AddDotnetProject("api-copy", projectPath, options => options.ExcludeLaunchProfile = true);

        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        Assert.Equal([NormalizeProjectPath(projectPath)], buildResource.ProjectPaths);
        AssertBuildDependency(first.Resource, buildResource);
        AssertBuildDependency(second.Resource, buildResource);
    }

    [Fact]
    public async Task PublishModeDoesNotCreateCoordinatedBuildOrSuppressProjectBuild()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);

        var project = builder.AddDotnetProject("api", "Api.csproj", options => options.ExcludeLaunchProfile = true)
            .WithBuildEnvironment(MsBuildNodeReuseIsolation.HandshakeSaltEnvironmentVariable, "configured");

        Assert.Empty(builder.Resources.OfType<DotnetProjectBuildResource>());
        var metadata = Assert.Single(project.Resource.Annotations.OfType<DotnetProjectMetadata>());
        Assert.False(metadata.SuppressBuild);
        Assert.Empty(project.Resource.Annotations.OfType<WaitAnnotation>());
        var callback = Assert.Single(project.Resource.Annotations.OfType<DotnetProgramBuildEnvironmentCallbackAnnotation>());
        var environment = new Dictionary<string, object>();
        await callback.ApplyAsync(new EnvironmentCallbackContext(
            new DistributedApplicationExecutionContext(DistributedApplicationOperation.Publish),
            project.Resource,
            environment,
            TestContext.Current.CancellationToken));
        Assert.Collection(environment, variable =>
        {
            Assert.Equal(MsBuildNodeReuseIsolation.HandshakeSaltEnvironmentVariable, variable.Key);
            Assert.Equal("configured", variable.Value);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GeneratedTraversalProjectContainsOnlyUniqueProjectsInModelOrder(bool restoreProjectsIndividually)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var firstProject = CreateProject(workspace.Path, "First's Project", "First.csproj");
        var secondProject = CreateProject(workspace.Path, "Second", "Second.csproj");
        builder.AddDotnetProject("first", firstProject, options => options.ExcludeLaunchProfile = true);
        builder.AddDotnetProject("second", secondProject, options => options.ExcludeLaunchProfile = true);
        builder.AddDotnetProject("first-copy", firstProject, options => options.ExcludeLaunchProfile = true);
        builder.Configuration["Aspire:Dotnet:RestoreProjectsIndividually"] = restoreProjectsIndividually.ToString();
        await using var app = builder.Build();
        await PublishBeforeStartAsync(builder, app);
        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        using var buildResourceScope = buildResource;

        var buildProjectPath = await buildResource.WriteBuildProjectAsync(NullLogger.Instance, TestContext.Current.CancellationToken);
        var contents = await File.ReadAllTextAsync(buildProjectPath, TestContext.Current.CancellationToken);
        contents = contents.Replace(
            NormalizeBuildProjectPath(Path.GetRelativePath(buildResource.BuildDirectory, firstProject)).Replace("'", "%27", StringComparison.Ordinal),
            "First%27s Project/First.csproj",
            StringComparison.Ordinal);
        contents = contents.Replace(
            NormalizeBuildProjectPath(Path.GetRelativePath(buildResource.BuildDirectory, secondProject)),
            "Second/Second.csproj",
            StringComparison.Ordinal);

        await Verify(contents, "proj").UseParameters(restoreProjectsIndividually);
    }

    [Fact]
    [RequiresTools(["dotnet"])]
    public async Task GeneratedTraversalProjectHonorsNuGetRestoreTargetsOverride()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var projectPath = CreateProject(workspace.Path, "Service", "Service.csproj");
        var customTargetsPath = Path.Combine(workspace.Path, "CustomNuGet.targets");
        File.WriteAllText(customTargetsPath, """
            <Project>
              <Target Name="VerifyCustomNuGetRestoreTargets">
                <Message Importance="high" Text="Custom NuGet restore targets imported." />
              </Target>
            </Project>
            """);
        using var buildResource = new DotnetProjectBuildResource(
            "build",
            workspace.Path,
            Path.Combine(workspace.Path, "obj", ".aspire", "build"),
            TimeProvider.System);
        buildResource.ConfigureTraversalBuild(
            [projectPath],
            workspace.Path,
            buildConfiguration: null,
            restoreProjectsIndividually: false);
        var buildProjectPath = await buildResource.WriteBuildProjectAsync(
            NullLogger.Instance,
            TestContext.Current.CancellationToken);
        var (completion, process) = ProcessUtil.Run(new ProcessSpec("dotnet")
        {
            WorkingDirectory = workspace.Path,
            ArgumentList =
            [
                "msbuild", buildProjectPath,
                "--nologo",
                "-target:VerifyCustomNuGetRestoreTargets",
                $"-property:NuGetRestoreTargets={customTargetsPath}",
            ],
            OnOutputData = outputHelper.WriteLine,
            OnErrorData = outputHelper.WriteLine,
            ThrowOnNonZeroReturnCode = false,
            RetainedOutputLineCount = ProcessSpec.DefaultRetainedOutputLineCount,
        });
        await using (process)
        {
            var result = await completion.WaitAsync(
                TestConstants.LongTimeoutTimeSpan,
                TestContext.Current.CancellationToken);

            Assert.Equal(0, result.ExitCode);
            Assert.Contains(
                result.ProcessOutput,
                line => line.Contains("Custom NuGet restore targets imported.", StringComparison.Ordinal));
        }
    }

    [Fact]
    [RequiresTools(["dotnet"])]
    public async Task GeneratedTraversalProjectFallsBackWhenNuGetRestoreTargetsAreUnavailable()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var projectPath = CreateProjectFile(workspace.Path, "Service", """
            <Project>
              <Target Name="Restore">
                <WriteLinesToFile File="$(MSBuildProjectDirectory)/restore-ran.txt" Lines="restore" Overwrite="true" />
              </Target>
            </Project>
            """);
        using var buildResource = new DotnetProjectBuildResource(
            "build",
            workspace.Path,
            Path.Combine(workspace.Path, "obj", ".aspire", "build"),
            TimeProvider.System);
        buildResource.ConfigureTraversalBuild(
            [projectPath],
            workspace.Path,
            buildConfiguration: null,
            restoreProjectsIndividually: false);
        var buildProjectPath = await buildResource.WriteBuildProjectAsync(
            NullLogger.Instance,
            TestContext.Current.CancellationToken);
        var missingTargetsPath = Path.Combine(workspace.Path, "missing", "NuGet.targets");
        var (completion, process) = ProcessUtil.Run(new ProcessSpec("dotnet")
        {
            WorkingDirectory = workspace.Path,
            ArgumentList =
            [
                "msbuild", buildProjectPath,
                "--nologo",
                "-target:Restore",
                $"-property:NuGetRestoreTargets={missingTargetsPath}",
            ],
            OnOutputData = outputHelper.WriteLine,
            OnErrorData = outputHelper.WriteLine,
            ThrowOnNonZeroReturnCode = false,
            RetainedOutputLineCount = ProcessSpec.DefaultRetainedOutputLineCount,
        });
        await using (process)
        {
            var result = await completion.WaitAsync(
                TestConstants.LongTimeoutTimeSpan,
                TestContext.Current.CancellationToken);

            Assert.Equal(0, result.ExitCode);
            Assert.Contains(
                result.ProcessOutput,
                line => line.Contains(
                    "Restoring projects individually because the selected NuGet restore targets are unavailable.",
                    StringComparison.Ordinal));
            Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(projectPath)!, "restore-ran.txt")));
        }
    }

    [Fact]
    public async Task GeneratedTraversalProjectUsesConfiguredAspireStoreBuildDirectory()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(options => options.ProjectDirectory = workspace.Path, outputHelper);
        var aspireStoreRoot = Path.Combine(workspace.Path, "custom-obj");
        builder.Configuration["Aspire:Store:Path"] = aspireStoreRoot;
        var projectPath = CreateProject(workspace.Path, "Api", "Api.csproj");
        builder.AddDotnetProject("api", projectPath, options => options.ExcludeLaunchProfile = true);
        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        using var buildResourceScope = buildResource;

        var buildProjectPath = await buildResource.WriteBuildProjectAsync(NullLogger.Instance, TestContext.Current.CancellationToken);

        Assert.Equal(Path.Combine(aspireStoreRoot, ".aspire", "build"), buildResource.BuildDirectory);
        Assert.StartsWith(buildResource.BuildDirectory, buildProjectPath, StringComparison.Ordinal);
        Assert.True(File.Exists(buildProjectPath));
    }

    [Fact]
    public async Task RestoreStrategyChangesBuildArtifactIdentity()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var projectPath = CreateProject(workspace.Path, "Service", "Service.csproj");
        var buildDirectory = Path.Combine(workspace.Path, "obj", ".aspire", "build");
        using var unified = new DotnetProjectBuildResource("unified", workspace.Path, buildDirectory, TimeProvider.System);
        using var individual = new DotnetProjectBuildResource("individual", workspace.Path, buildDirectory, TimeProvider.System);
        unified.ConfigureTraversalBuild([projectPath], workspace.Path, buildConfiguration: null, restoreProjectsIndividually: false);
        individual.ConfigureTraversalBuild([projectPath], workspace.Path, buildConfiguration: null, restoreProjectsIndividually: true);

        var unifiedPath = await unified.WriteBuildProjectAsync(NullLogger.Instance, TestContext.Current.CancellationToken);
        var individualPath = await individual.WriteBuildProjectAsync(NullLogger.Instance, TestContext.Current.CancellationToken);

        Assert.NotEqual(unifiedPath, individualPath);
        Assert.True(File.Exists(unifiedPath));
        Assert.True(File.Exists(individualPath));
    }

    [Theory]
    [InlineData("")]
    [InlineData("invalid")]
    [InlineData("1")]
    public async Task InvalidRestoreConfigurationDoesNotMaterializeBuildPlanAndCanBeRetried(string value)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var projectPath = CreateProject(workspace.Path, "Service", "Service.csproj");
        var project = builder.AddDotnetProject("service", projectPath, options => options.ExcludeLaunchProfile = true);
        builder.Configuration["Aspire:Dotnet:RestoreProjectsIndividually"] = value;
        await using var app = builder.Build();
        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => PublishBeforeStartAsync(builder, app));

        Assert.Contains("Aspire:Dotnet:RestoreProjectsIndividually", exception.Message, StringComparison.Ordinal);
        Assert.False(buildResource.RestoreProjectsIndividually);
        Assert.Null(Assert.Single(project.Resource.Annotations.OfType<DotnetProjectMetadata>()).BuildWorkingDirectory);

        builder.Configuration["Aspire:Dotnet:RestoreProjectsIndividually"] = "true";
        await PublishBeforeStartAsync(builder, app);

        Assert.True(buildResource.RestoreProjectsIndividually);
        Assert.Equal(Path.GetDirectoryName(projectPath), buildResource.WorkingDirectory);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [RequiresTools(["dotnet"])]
    public async Task TraversalRestoreUsesProjectNuGetConfigAndHandlesColdPackagesChangedImportsAndLockedMode(
        bool restoreProjectsIndividually)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);

        // NuGet locks packages by path. macOS /var and /private/var aliases must not
        // let different projects extract concurrently into the same cold package cache.
        var workspaceRoot = PathNormalizer.ResolveToFilesystemPath(workspace.Path);
        var projectRoot = Directory.CreateDirectory(Path.Combine(workspaceRoot, "projects")).FullName;
        // A local build-only package exercises restored imports without network access or targeting packs.
        var feed = Directory.CreateDirectory(Path.Combine(projectRoot, "feed")).FullName;
        CreateRestoreTestPackage(feed, "1.0.0");
        CreateRestoreTestPackage(feed, "2.0.0");
        var feedSource = new Uri(feed + Path.DirectorySeparatorChar).AbsoluteUri;
        // The generated traversal lives outside this directory, so successful restore requires NuGet to
        // discover configuration from the entry projects instead of the traversal's location.
        File.WriteAllText(Path.Combine(projectRoot, "nuget.config"), $$"""
            <configuration>
              <packageSources>
                <clear />
                <add key="local" value="{{feedSource}}" />
              </packageSources>
            </configuration>
            """);
        File.WriteAllText(Path.Combine(projectRoot, "Directory.Build.props"), """
            <Project>
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <DisableImplicitFrameworkReferences>true</DisableImplicitFrameworkReferences>
                <RestorePackagesPath>$(MSBuildThisFileDirectory)packages</RestorePackagesPath>
                <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
                <RestorePackagesWithLockFile>true</RestorePackagesWithLockFile>
                <NuGetAudit>false</NuGetAudit>
              </PropertyGroup>
            </Project>
            """);
        var versionsPath = Path.Combine(projectRoot, "Directory.Packages.props");
        const string versions = """
            <Project>
              <ItemGroup>
                <PackageVersion Include="Aspire.RestoreTest" Version="1.0.0" />
              </ItemGroup>
            </Project>
            """;
        File.WriteAllText(versionsPath, versions);
        var sharedProject = CreateProjectFile(projectRoot, "Shared", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework />
                <TargetFrameworks>net10.0;net11.0</TargetFrameworks>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Aspire.RestoreTest" />
              </ItemGroup>
            </Project>
            """);
        const string projectContents = """
            <Project>
              <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />
              <ItemGroup>
                <PackageReference Include="Aspire.RestoreTest" />
                <ProjectReference Include="../Shared/Shared.csproj" />
              </ItemGroup>
              <Import Project="Sdk.targets" Sdk="Microsoft.NET.Sdk" />
              <Target Name="Build">
                <Error Condition="'$(RestoreTestPackageVersion)' == ''" Text="The restored package props must be imported before Build." />
                <Error Condition="'$(Configuration)' != 'DebugLocal'" Text="The custom configuration must reach each project." />
                <WriteLinesToFile File="$(MSBuildProjectDirectory)/package-version.txt" Lines="$(RestoreTestPackageVersion)" Overwrite="true" />
              </Target>
            </Project>
            """;
        var firstProject = CreateProjectFile(projectRoot, "First", projectContents);
        var secondProject = CreateProjectFile(projectRoot, "Second", projectContents);
        var escapedDirectory = Path.Combine(projectRoot, "First's Project;100% (test)");
        Directory.Move(Path.GetDirectoryName(firstProject)!, escapedDirectory);
        firstProject = Path.Combine(escapedDirectory, Path.GetFileName(firstProject));
        using var buildResource = new DotnetProjectBuildResource(
            "build",
            workspaceRoot,
            Path.Combine(workspaceRoot, "obj", ".aspire", "build"),
            TimeProvider.System);
        buildResource.ConfigureTraversalBuild(
            [firstProject, secondProject],
            workspaceRoot,
            "DebugLocal",
            restoreProjectsIndividually);

        var coldBuild = await BuildTraversalAsync(buildResource, restoreLockedMode: false);
        Assert.Equal(0, coldBuild.ExitCode);

        foreach (var project in new[] { firstProject, secondProject })
        {
            Assert.Equal("1.0.0" + Environment.NewLine,
                File.ReadAllText(Path.Combine(Path.GetDirectoryName(project)!, "package-version.txt")));
            Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(project)!, "packages.lock.json")));
        }
        using (var assets = JsonDocument.Parse(File.ReadAllText(
            Path.Combine(Path.GetDirectoryName(sharedProject)!, "obj", "project.assets.json"))))
        {
            Assert.Equal(
                ["net10.0", "net11.0"],
                assets.RootElement.GetProperty("project").GetProperty("frameworks")
                    .EnumerateObject().Select(framework => framework.Name).Order(StringComparer.Ordinal));
        }

        File.WriteAllText(versionsPath, versions.Replace("1.0.0", "2.0.0", StringComparison.Ordinal));
        var lockedBuild = await BuildTraversalAsync(buildResource, restoreLockedMode: true);
        Assert.NotEqual(0, lockedBuild.ExitCode);
        Assert.Contains(lockedBuild.ProcessOutput, line => line.Contains("NU1004", StringComparison.Ordinal));
        foreach (var project in new[] { firstProject, secondProject })
        {
            Assert.Equal("1.0.0" + Environment.NewLine,
                File.ReadAllText(Path.Combine(Path.GetDirectoryName(project)!, "package-version.txt")));
        }

        var changedBuild = await BuildTraversalAsync(buildResource, restoreLockedMode: false);
        Assert.Equal(0, changedBuild.ExitCode);
        foreach (var project in new[] { firstProject, secondProject })
        {
            Assert.Equal("2.0.0" + Environment.NewLine,
                File.ReadAllText(Path.Combine(Path.GetDirectoryName(project)!, "package-version.txt")));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CaseVariantProjectPathsFollowFilesystemIdentity(bool addCaseVariantFirst)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var workspaceRoot = PathNormalizer.ResolvePathCasing(workspace.Path);
        using var buildResource = new DotnetProjectBuildResource(
            DotnetProjectBuildCoordinator.BuildResourceName,
            workspaceRoot,
            Path.Combine(workspaceRoot, "obj", ".aspire", "build"),
            TimeProvider.System);
        var projectPath = CreateProject(workspaceRoot, "Service", "App.csproj");
        var caseVariantPath = Path.Combine(workspaceRoot, "service", "app.CSPROJ");
        var caseInsensitive = File.Exists(caseVariantPath);
        if (!caseInsensitive)
        {
            CreateProject(workspaceRoot, "service", "app.CSPROJ");
        }

        var firstPath = addCaseVariantFirst ? caseVariantPath : projectPath;
        var secondPath = addCaseVariantFirst ? projectPath : caseVariantPath;
        buildResource.AddProject(firstPath);
        buildResource.AddProject(secondPath);

        if (caseInsensitive)
        {
            // Both spellings are the same project, and the build only sees its on-disk spelling (#21621).
            Assert.Equal([NormalizeProjectPath(projectPath)], buildResource.ProjectPaths);
        }
        else
        {
            Assert.Equal([NormalizeProjectPath(firstPath), NormalizeProjectPath(secondPath)], buildResource.ProjectPaths);
        }
    }

    [Fact]
    public async Task ProjectWithBuildEnvironmentUsesSerializedDirectBuild()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        // Expected build paths use on-disk spelling, even when the temp root does not (for example c:\ on Windows).
        var workspaceRoot = PathNormalizer.ResolvePathCasing(workspace.Path);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspaceRoot,
            outputHelper);
        var aspireStoreRoot = Path.Combine(workspaceRoot, "custom-obj");
        builder.Configuration["Aspire:Store:Path"] = aspireStoreRoot;
        var apiPath = CreateProject(workspaceRoot, "Api", "Api.csproj");
        var workerPath = CreateProject(workspaceRoot, "Worker", "Worker.csproj");
        var api = builder.AddDotnetProject("api", apiPath, options => options.ExcludeLaunchProfile = true)
            .WithHttpEndpoint();
        var worker = builder.AddDotnetProject("worker", workerPath, options => options.ExcludeLaunchProfile = true)
            .WithBuildEnvironment("BUILD_FLAVOR", "custom")
            .WithReference(api);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var buildResources = builder.Resources.OfType<DotnetProjectBuildResource>().ToArray();
        Assert.All(
            buildResources,
            buildResource => Assert.Equal(
                Path.Combine(aspireStoreRoot, ".aspire", "build"),
                buildResource.BuildDirectory));
        var buildTargets = await Task.WhenAll(buildResources.Select(buildResource =>
            buildResource.GetBuildTargetPathAsync(NullLogger.Instance, TestContext.Current.CancellationToken)));
        Assert.Collection(
            buildResources,
            traversalBuild =>
            {
                Assert.Equal([NormalizeProjectPath(apiPath)], traversalBuild.ProjectPaths);
                Assert.EndsWith(".proj", buildTargets[0], StringComparison.Ordinal);
            },
            directBuild =>
            {
                Assert.Equal([NormalizeProjectPath(workerPath)], directBuild.ProjectPaths);
                Assert.Equal(Path.GetDirectoryName(workerPath), directBuild.WorkingDirectory);
                Assert.Equal(workerPath, buildTargets[1]);
                AssertBuildDependency(directBuild, traversalBuild: buildResources[0]);
            });

        var directBuildEnvironment = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(
            buildResources[1],
            serviceProvider: app.Services);
        Assert.Collection(
            directBuildEnvironment,
            variable =>
            {
                Assert.Equal("BUILD_FLAVOR", variable.Key);
                Assert.Equal("custom", variable.Value);
            });
        AssertBuildDependency(api.Resource, buildResources[1]);
        AssertBuildDependency(worker.Resource, buildResources[1]);
    }

    [Fact]
    public async Task HandshakeSaltIsolationDoesNotChangeBuildPropertiesOrProjectMetadata()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var saltName = MsBuildNodeReuseIsolation.HandshakeSaltEnvironmentVariable;
        var projectPath = CreateProject(workspace.Path, "Worker", "Worker.csproj");
        var project = builder.AddDotnetProject("worker", projectPath, options => options.ExcludeLaunchProfile = true)
            .WithBuildEnvironment(saltName, "configured")
            .WithEnvironment(saltName, "runtime");
        var metadata = Assert.Single(project.Resource.Annotations.OfType<DotnetProjectMetadata>());
        IReadOnlyDictionary<string, string>? resolverEnvironment = null;
        metadata.RunPropertiesResolver = (_, _, environment, _, _, _, _) =>
        {
            resolverEnvironment = environment;
            return Task.FromResult(new DotnetProjectRunProperties(
                "resolved-command",
                "--from-resolver",
                WorkingDirectory: null,
                Path.Combine(Path.GetDirectoryName(projectPath)!, "bin", "Worker.dll"),
                UseAppHost: false));
        };
        await using var app = builder.Build();
        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        var rebuilder = Assert.Single(builder.Resources.OfType<ProjectRebuilderResource>());
        await builder.Eventing.PublishAsync(
            new BeforeResourceStartedEvent(buildResource, app.Services),
            TestContext.Current.CancellationToken);
        var executionConfiguration = await ExecutionConfigurationBuilder.Create(buildResource)
            .WithArgumentsConfig()
            .WithEnvironmentVariablesConfig()
            .BuildAsync(
                app.Services.GetRequiredService<DistributedApplicationExecutionContext>(),
                NullLogger.Instance,
                TestContext.Current.CancellationToken);
        Assert.Null(executionConfiguration.Exception);
        var responseFile = Assert.Single(executionConfiguration.Arguments, argument => argument.Value.StartsWith('@')).Value[1..];
        Assert.Equal($"\"--property:{saltName}=configured\"{Environment.NewLine}", File.ReadAllText(responseFile));

        var isolation = new MsBuildNodeReuseIsolation();
        isolation.StartDcpRun([new(saltName, "inherited")]);
        var history = new SecretRedactionHistory();
        var buildExecutable = await RenderBuildAsync(buildResource, executionConfiguration);
        var rebuildConfiguration = await EvaluateEnvironmentAsync(rebuilder, app.Services, TestContext.Current.CancellationToken);
        var rebuildExecutable = await RenderBuildAsync(rebuilder, rebuildConfiguration);
        var effectiveSalt = Assert.Single(buildExecutable.Spec.Env!, variable => variable.Name == saltName).Value!;
        Assert.StartsWith("configured:", effectiveSalt, StringComparison.Ordinal);
        Assert.Equal(effectiveSalt, Assert.Single(rebuildExecutable.Spec.Env!, variable => variable.Name == saltName).Value);
        Assert.Equal("configured", Assert.Single(executionConfiguration.EnvironmentVariables, variable => variable.Key == saltName).Value);
        Assert.Equal("configured", metadata.BuildEnvironment[saltName]);

        var runtimeEnvironment = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(project.Resource, serviceProvider: app.Services);
        Assert.Equal("runtime", runtimeEnvironment[saltName]);
        var launchConfiguration = Assert.IsType<ProjectLaunchConfiguration>(
            await project.Resource.CreateLaunchConfigurationAsync(
                LaunchConfigurationTestHelpers.CreateCallbackContext(project.Resource, ExecutableLaunchMode.Debug)));
        Assert.NotNull(launchConfiguration.BuildEnvironment);
        Assert.Equal("configured", launchConfiguration.BuildEnvironment[saltName]);

        await app.ResourceNotifications.PublishUpdateAsync(
            buildResource,
            snapshot => snapshot with { State = KnownResourceStates.Finished, ExitCode = 0 });
        await ArgumentEvaluator.GetArgumentListAsync(project.Resource, app.Services);
        Assert.NotNull(resolverEnvironment);
        Assert.Equal("configured", resolverEnvironment[saltName]);

        async Task<Executable> RenderBuildAsync(ExecutableResource resource, IExecutionConfigurationResult configuration)
        {
            Assert.Null(configuration.Exception);
            var plan = await ExecutableCreator.ResolveLaunchPlanAsync(
                resource,
                configuration,
                builder.Configuration,
                app.Services.GetRequiredService<DistributedApplicationOptions>(),
                new ExecutableLaunchPolicy(builder.Configuration),
                NullLogger.Instance,
                TestContext.Current.CancellationToken);
            var executable = Executable.Create(resource.Name, resource.Command);
            var rendered = new RenderedModelResource<Executable>(resource, executable);
            ExecutableCreator.Render(rendered, plan, null, isolation, history, NullLogger<ExecutableCreator>.Instance);
            return executable;
        }
    }

    [Fact]
    public async Task ProjectsWithServiceDiscoveryReferenceShareTraversalBuild()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var apiPath = CreateProject(workspace.Path, "Api", "Api.csproj");
        var workerPath = CreateProject(workspace.Path, "Worker", "Worker.csproj");
        var api = builder.AddDotnetProject("api", apiPath, options => options.ExcludeLaunchProfile = true)
            .WithHttpEndpoint();
        builder.AddDotnetProject("worker", workerPath, options => options.ExcludeLaunchProfile = true)
            .WithReference(api);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        Assert.Equal(
            [NormalizeProjectPath(apiPath), NormalizeProjectPath(workerPath)],
            buildResource.ProjectPaths);
    }

    [Fact]
    public async Task ProjectsWithConnectionStringReferenceShareTraversalBuild()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var apiPath = CreateProject(workspace.Path, "Api", "Api.csproj");
        var workerPath = CreateProject(workspace.Path, "Worker", "Worker.csproj");
        var connectionString = builder.AddConnectionString("database");
        builder.AddDotnetProject("api", apiPath, options => options.ExcludeLaunchProfile = true);
        builder.AddDotnetProject("worker", workerPath, options => options.ExcludeLaunchProfile = true)
            .WithReference(connectionString);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        Assert.Equal(
            [NormalizeProjectPath(apiPath), NormalizeProjectPath(workerPath)],
            buildResource.ProjectPaths);
    }

    [Fact]
    public async Task ProjectsWithResourceValuedEnvironmentReferencesShareTraversalBuild()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var apiPath = CreateProject(workspace.Path, "Api", "Api.csproj");
        var workerPath = CreateProject(workspace.Path, "Worker", "Worker.csproj");
        var api = builder.AddDotnetProject("api", apiPath, options => options.ExcludeLaunchProfile = true)
            .WithHttpEndpoint();
        var parameter = builder.AddParameter("setting");
        var connectionString = builder.AddConnectionString("database");
        var externalService = builder.AddExternalService("external", "https://example.com/");
        builder.AddDotnetProject("worker", workerPath, options => options.ExcludeLaunchProfile = true)
            .WithEnvironment("API_ENDPOINT", api.GetEndpoint("http"))
            .WithEnvironment("SETTING", parameter)
            .WithEnvironment("DATABASE", connectionString)
            .WithEnvironment("EXTERNAL_URL", externalService);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        Assert.Equal(
            [NormalizeProjectPath(apiPath), NormalizeProjectPath(workerPath)],
            buildResource.ProjectPaths);
    }

    [Fact]
    public async Task ProjectWithCustomRuntimeEnvironmentSharesTraversalBuild()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var apiPath = CreateProject(workspace.Path, "Api", "Api.csproj");
        var workerPath = CreateProject(workspace.Path, "Worker", "Worker.csproj");
        builder.AddDotnetProject("api", apiPath, options => options.ExcludeLaunchProfile = true);
        builder.AddDotnetProject("worker", workerPath, options => options.ExcludeLaunchProfile = true)
            .WithEnvironment(context => context.EnvironmentVariables["RUNTIME_ONLY"] = "value");
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        Assert.Equal(
            [NormalizeProjectPath(apiPath), NormalizeProjectPath(workerPath)],
            buildResource.ProjectPaths);
    }

    [Fact]
    public async Task ProjectWithOrleansReferenceSharesTraversalBuild()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var apiPath = CreateProject(workspace.Path, "Api", "Api.csproj");
        var workerPath = CreateProject(workspace.Path, "Worker", "Worker.csproj");
        var orleans = builder.AddOrleans("orleans")
            .WithDevelopmentClustering();
        builder.AddDotnetProject("api", apiPath, options => options.ExcludeLaunchProfile = true);
        builder.AddDotnetProject("worker", workerPath, options => options.ExcludeLaunchProfile = true)
            .WithReference(orleans);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        Assert.Equal(
            [NormalizeProjectPath(apiPath), NormalizeProjectPath(workerPath)],
            buildResource.ProjectPaths);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CoordinatedBuildCoexistsWithUserBeforeStartFinalAction(bool registerFinalActionFirst)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var finalActionExecuted = false;

        void RegisterFinalAction() =>
            builder.Pipeline.WithFinalAction(
                WellKnownPipelineSteps.BeforeStart,
                _ =>
                {
                    finalActionExecuted = true;
                    return Task.CompletedTask;
                });

        if (registerFinalActionFirst)
        {
            RegisterFinalAction();
        }

        var projectPath = CreateProject(workspace.Path, "Worker", "Worker.csproj");
        builder.AddDotnetProject("worker", projectPath, options => options.ExcludeLaunchProfile = true);

        if (!registerFinalActionFirst)
        {
            RegisterFinalAction();
        }

        await using var app = builder.Build();
        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        Assert.True(finalActionExecuted);
        Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
    }

    [Fact]
    public async Task BuildEnvironmentAddedByLaterBeforeStartFinalActionFailsBuildEvaluation()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var projectPath = CreateProject(workspace.Path, "Worker", "Worker.csproj");
        var project = builder.AddDotnetProject("worker", projectPath, options => options.ExcludeLaunchProfile = true);
        builder.Pipeline.WithFinalAction(
            WellKnownPipelineSteps.BeforeStart,
            _ =>
            {
                project.WithBuildEnvironment("LATE_BUILD_FLAVOR", "custom");
                return Task.CompletedTask;
            });
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        var exception = await Assert.ThrowsAsync<DistributedApplicationException>(async () =>
            await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(
                buildResource,
                serviceProvider: app.Services));
        Assert.Contains("resource 'worker' changed after the coordinated build plan was materialized", exception.Message);
        Assert.Contains("do not add or remove them after materialization", exception.Message);
    }

    [Fact]
    public async Task FailedCoordinatedBuildReportsBuildErrorsToDependentsAndAppHostLogOnce()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        builder.Services.AddLogging(logging => logging.AddFakeLogging());
        var apiPath = CreateProject(workspace.Path, "Api", "Api.csproj");
        var workerPath = CreateProject(workspace.Path, "Worker", "Worker.csproj");
        var api = builder.AddDotnetProject("api", apiPath, options => options.ExcludeLaunchProfile = true);
        var worker = builder.AddDotnetProject("worker", workerPath, options => options.ExcludeLaunchProfile = true);
        await using var app = builder.Build();
        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        const string compilerError = "/src/Api/Program.cs(3,1): error CS1002: ; expected [/src/Api/Api.csproj]";
        const string fileInUseError = "C:\\sdk\\Microsoft.NET.Sdk.Razor.StaticWebAssets.targets(1,1): error MSB3026: Could not copy file. The process cannot access the file because it is being used by another process. [/src/Worker/Worker.csproj]";
        var getReadCount = UseBuildOutput(
            app,
            buildResource,
            "Restore complete (0.5s)",
            compilerError,
            fileInUseError,
            $"2026-01-01T00:00:00.0000000Z {compilerError}",
            "Build failed with 2 error(s) and 0 warning(s)");
        await app.ResourceNotifications.PublishUpdateAsync(
            buildResource,
            snapshot => snapshot with
            {
                State = KnownResourceStates.Finished,
                ExitCode = 1,
            });

        foreach (var dependent in new IResource[] { api.Resource, worker.Resource })
        {
            var exception = await Assert.ThrowsAsync<DistributedApplicationException>(() =>
                builder.Eventing.PublishAsync(
                    new BeforeResourceStartedEvent(dependent, app.Services),
                    TestContext.Current.CancellationToken));
            Assert.Contains("The coordinated .NET build failed with exit code 1.", exception.Message);
            Assert.Contains(compilerError, exception.Message);
            Assert.Contains(fileInUseError, exception.Message);
            Assert.DoesNotContain("Restore complete", exception.Message);
            Assert.Single(exception.Message.Split(Environment.NewLine), line => line == compilerError);

            await app.ResourceNotifications.PublishUpdateAsync(
                buildResource,
                snapshot => snapshot with { ResourceReadyEvent = new(Task.FromResult(new object())) });
        }

        Assert.Equal(1, getReadCount());
        var appHostError = Assert.Single(
            app.Services.GetFakeLogCollector().GetSnapshot(),
            record => record.Level == LogLevel.Error && record.Message.Contains("The coordinated .NET build failed", StringComparison.Ordinal));
        Assert.Contains(compilerError, appHostError.Message);
        Assert.Contains(fileInUseError, appHostError.Message);
    }

    [Fact]
    public async Task FailedCoordinatedBuildWithoutErrorLinesReportsBuildOutputTail()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var projectPath = CreateProject(workspace.Path, "Worker", "Worker.csproj");
        var project = builder.AddDotnetProject("worker", projectPath, options => options.ExcludeLaunchProfile = true);
        await using var app = builder.Build();
        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        UseBuildOutput(
            app,
            buildResource,
            [.. Enumerable.Range(0, 25).Select(i => $"build output line {i:D2}")]);

        await app.ResourceNotifications.PublishUpdateAsync(
            buildResource,
            snapshot => snapshot with
            {
                State = KnownResourceStates.Finished,
                ExitCode = -1073741510,
            });

        var exception = await Assert.ThrowsAsync<DistributedApplicationException>(() =>
            builder.Eventing.PublishAsync(
                new BeforeResourceStartedEvent(project.Resource, app.Services),
                TestContext.Current.CancellationToken));
        Assert.Contains("exit code -1073741510", exception.Message);
        Assert.DoesNotContain("build output line 04", exception.Message);
        Assert.Contains("build output line 05", exception.Message);
        Assert.Contains("build output line 24", exception.Message);
    }

    [Fact]
    public async Task FailedCoordinatedBuildReportsNewestOutputTailByTimestamp()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var projectPath = CreateProject(workspace.Path, "Worker", "Worker.csproj");
        var project = builder.AddDotnetProject("worker", projectPath, options => options.ExcludeLaunchProfile = true);
        await using var app = builder.Build();
        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        // Concurrently drained streams deliver the newest stdout lines before older stderr lines.
        string[] lines =
        [
            .. Enumerable.Range(5, 20).Select(i => $"{start.AddSeconds(i):O} build output line {i:D2}"),
            .. Enumerable.Range(0, 5).Select(i => $"{start.AddSeconds(i):O} build output line {i:D2}"),
        ];
        UseBuildOutput(app, buildResource, lines);

        await app.ResourceNotifications.PublishUpdateAsync(
            buildResource,
            snapshot => snapshot with
            {
                State = KnownResourceStates.Finished,
                ExitCode = 1,
            });

        var exception = await Assert.ThrowsAsync<DistributedApplicationException>(() =>
            builder.Eventing.PublishAsync(
                new BeforeResourceStartedEvent(project.Resource, app.Services),
                TestContext.Current.CancellationToken));
        Assert.Equal(
            [.. Enumerable.Range(5, 20).Select(i => $"build output line {i:D2}")],
            exception.Message.Split(Environment.NewLine).Skip(1));
    }

    [Fact]
    public async Task FailedBuildForExplicitStartProjectReportsToAppHostLogWithoutDependentWait()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        builder.Services.AddLogging(logging => logging.AddFakeLogging());
        var projectPath = CreateProject(workspace.Path, "Worker", "Worker.csproj");
        var project = builder.AddDotnetProject("worker", projectPath, options => options.ExcludeLaunchProfile = true)
            .WithExplicitStart();
        await using var app = builder.Build();
        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        Assert.False(buildResource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        const string compilerError = "/src/Worker/Program.cs(3,1): error CS1002: ; expected [/src/Worker/Worker.csproj]";
        var getReadCount = UseBuildOutput(app, buildResource, compilerError);
        await builder.Eventing.PublishAsync(
            new BeforeResourceStartedEvent(buildResource, app.Services),
            TestContext.Current.CancellationToken);
        await app.ResourceNotifications.PublishUpdateAsync(
            buildResource,
            snapshot => snapshot with
            {
                State = KnownResourceStates.Finished,
                ExitCode = 1,
            });
        Assert.True(app.ResourceNotifications.TryGetCurrentState(buildResource.Name, out var stoppedEvent));

        await builder.Eventing.PublishAsync(
            new ResourceStoppedEvent(buildResource, app.Services, stoppedEvent),
            TestContext.Current.CancellationToken);
        var logCollector = app.Services.GetFakeLogCollector();
        using var reportTimeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        reportTimeout.CancelAfter(TimeSpan.FromSeconds(30));
        while (!logCollector.GetSnapshot().Any(record => record.Level == LogLevel.Error))
        {
            await Task.Delay(10, reportTimeout.Token);
        }

        var exception = await Assert.ThrowsAsync<DistributedApplicationException>(() =>
            builder.Eventing.PublishAsync(
                new BeforeResourceStartedEvent(project.Resource, app.Services),
                TestContext.Current.CancellationToken));
        Assert.Contains(compilerError, exception.Message);
        Assert.Equal(1, getReadCount());
        var appHostError = Assert.Single(logCollector.GetSnapshot(), record => record.Level == LogLevel.Error);
        Assert.Contains("The coordinated .NET build failed with exit code 1.", appHostError.Message);
        Assert.Contains(compilerError, appHostError.Message);
    }

    [Fact]
    public async Task BuildRestartedByEarlierStoppedHandlerReportsOnlyTheNewAttemptFailure()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        builder.Services.AddLogging(logging => logging.AddFakeLogging());
        var projectPath = CreateProject(workspace.Path, "Worker", "Worker.csproj");
        var project = builder.AddDotnetProject("worker", projectPath, options => options.ExcludeLaunchProfile = true)
            .WithExplicitStart();
        await using var app = builder.Build();
        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        UseBuildOutput(app, buildResource, "/src/Worker/Program.cs(3,1): error CS1002: ; expected [/src/Worker/Worker.csproj]");
        await builder.Eventing.PublishAsync(
            new BeforeResourceStartedEvent(buildResource, app.Services),
            TestContext.Current.CancellationToken);
        await app.ResourceNotifications.PublishUpdateAsync(
            buildResource,
            snapshot => snapshot with
            {
                State = KnownResourceStates.Finished,
                ExitCode = 1,
            });
        Assert.True(app.ResourceNotifications.TryGetCurrentState(buildResource.Name, out var firstStoppedEvent));

        // Simulate an earlier ResourceStoppedEvent handler restarting the build before the coordinator's handler runs.
        await app.ResourceNotifications.PublishUpdateAsync(
            buildResource,
            snapshot => snapshot with
            {
                State = KnownResourceStates.Starting,
                ExitCode = null,
            });
        await builder.Eventing.PublishAsync(
            new BeforeResourceStartedEvent(buildResource, app.Services),
            TestContext.Current.CancellationToken);
        await builder.Eventing.PublishAsync(
            new ResourceStoppedEvent(buildResource, app.Services, firstStoppedEvent),
            TestContext.Current.CancellationToken);

        await app.ResourceNotifications.PublishUpdateAsync(
            buildResource,
            snapshot => snapshot with
            {
                State = KnownResourceStates.Finished,
                ExitCode = 2,
            });
        Assert.True(app.ResourceNotifications.TryGetCurrentState(buildResource.Name, out var secondStoppedEvent));
        await builder.Eventing.PublishAsync(
            new ResourceStoppedEvent(buildResource, app.Services, secondStoppedEvent),
            TestContext.Current.CancellationToken);

        var exception = await Assert.ThrowsAsync<DistributedApplicationException>(() =>
            builder.Eventing.PublishAsync(
                new BeforeResourceStartedEvent(project.Resource, app.Services),
                TestContext.Current.CancellationToken));
        Assert.Contains("The coordinated .NET build failed with exit code 2.", exception.Message);
        var appHostError = Assert.Single(
            app.Services.GetFakeLogCollector().GetSnapshot(),
            record => record.Level == LogLevel.Error);
        Assert.Contains("The coordinated .NET build failed with exit code 2.", appHostError.Message);
    }

    [Fact]
    public async Task CoordinatedBuildPathsUseOnDiskCasing()
    {
        // VS Code can launch the AppHost from a lowercase drive letter on Windows. Blazor WebAssembly builds fail when
        // MSBuild sees that spelling alongside the on-disk spelling (https://github.com/microsoft/aspire/issues/21621).
        Assert.SkipUnless(
            OperatingSystem.IsWindows() || OperatingSystem.IsMacOS(),
            "Path casing resolution is only supported on Windows and macOS.");
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var workspaceRoot = PathNormalizer.ResolvePathCasing(workspace.Path);
        var appHostDirectory = Directory.CreateDirectory(Path.Combine(workspaceRoot, "AppHost")).FullName;
        var projectPath = CreateProject(workspaceRoot, "Api", "Api.csproj");
        var buildDirectory = Path.Combine(appHostDirectory, "obj", ".aspire", "build");
        var caseVariantAppHostDirectory = ChangeCasing(appHostDirectory);
        var caseVariantProjectPath = ChangeCasing(projectPath);
        Assert.SkipUnless(
            Directory.Exists(caseVariantAppHostDirectory) && File.Exists(caseVariantProjectPath),
            "The test requires case-insensitive lookup of the AppHost directory and project file.");

        using var buildResource = new DotnetProjectBuildResource(
            "build",
            caseVariantAppHostDirectory,
            ChangeCasing(buildDirectory),
            TimeProvider.System);
        Assert.Equal(appHostDirectory, buildResource.WorkingDirectory);
        Assert.Equal(buildDirectory, buildResource.BuildDirectory);

        buildResource.ConfigureTraversalBuild(
            [caseVariantProjectPath],
            caseVariantAppHostDirectory,
            buildConfiguration: null,
            restoreProjectsIndividually: false);
        Assert.Equal(projectPath, Assert.Single(buildResource.ProjectPaths));
        Assert.Equal(appHostDirectory, buildResource.WorkingDirectory);

        var buildProjectPath = await buildResource.WriteBuildProjectAsync(
            NullLogger.Instance,
            TestContext.Current.CancellationToken);
        Assert.StartsWith(buildDirectory + Path.DirectorySeparatorChar, buildProjectPath, StringComparison.Ordinal);

        string ChangeCasing(string path)
        {
            var relativePath = Path.GetRelativePath(workspaceRoot, path)
                .Replace("AppHost", "aPPhOST", StringComparison.Ordinal)
                .Replace("Api", "aPI", StringComparison.Ordinal);
            var changedPath = Path.Combine(workspaceRoot, relativePath);
            return OperatingSystem.IsWindows()
                ? char.ToLowerInvariant(changedPath[0]) + changedPath[1..]
                : changedPath;
        }
    }

    [Fact]
    public async Task SuccessfulCoordinatedBuildDoesNotSubscribeToOrReadOutput()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var projectPath = CreateProject(workspace.Path, "Worker", "Worker.csproj");
        var project = builder.AddDotnetProject("worker", projectPath, options => options.ExcludeLaunchProfile = true);
        await using var app = builder.Build();
        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        var buildLogName = Assert.Single(buildResource.GetResolvedResourceNames());
        var loggerService = app.Services.GetRequiredService<ResourceLoggerService>();
        var getReadCount = UseBuildOutput(app, buildResource, "Build succeeded.");
        Assert.False(loggerService.HasActiveSubscribers(buildLogName));

        await builder.Eventing.PublishAsync(
            new BeforeResourceStartedEvent(buildResource, app.Services),
            TestContext.Current.CancellationToken);
        Assert.False(loggerService.HasActiveSubscribers(buildLogName));

        await app.ResourceNotifications.PublishUpdateAsync(
            buildResource,
            snapshot => snapshot with { State = KnownResourceStates.Running });
        Assert.False(loggerService.HasActiveSubscribers(buildLogName));

        await app.ResourceNotifications.PublishUpdateAsync(
            buildResource,
            snapshot => snapshot with
            {
                State = KnownResourceStates.Finished,
                ExitCode = 0,
            });

        var completion = Assert.Single(project.Resource.Annotations.OfType<DotnetProgramBuildCompletionAnnotation>());
        await completion.Callback(app.Services, TestContext.Current.CancellationToken);
        Assert.False(loggerService.HasActiveSubscribers(buildLogName));
        Assert.Equal(0, getReadCount());
    }

    [Theory]
    [InlineData(false, nameof(KnownResourceStates.Finished), 1)]
    [InlineData(true, nameof(KnownResourceStates.Exited), 1)]
    [InlineData(false, nameof(KnownResourceStates.Finished), null)]
    [InlineData(true, nameof(KnownResourceStates.Exited), null)]
    [InlineData(false, nameof(KnownResourceStates.FailedToStart), null)]
    [InlineData(true, nameof(KnownResourceStates.FailedToStart), null)]
    public async Task FailedBuildDiagnosticsAreSharedPerAttempt(bool useRebuilder, string finalState, int? exitCode)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        builder.Services.AddLogging(logging => logging.AddFakeLogging());
        var projectPath = CreateProject(workspace.Path, "Worker", "Worker.csproj");
        var project = builder.AddDotnetProject("worker", projectPath, options => options.ExcludeLaunchProfile = true);
        await using var app = builder.Build();
        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        var completion = Assert.Single(project.Resource.Annotations.OfType<DotnetProgramBuildCompletionAnnotation>());
        IResource target = buildResource;
        if (useRebuilder)
        {
            await app.ResourceNotifications.PublishUpdateAsync(
                buildResource,
                snapshot => snapshot with { State = KnownResourceStates.Finished, ExitCode = 0 });
            target = Assert.Single(builder.Resources.OfType<ProjectRebuilderResource>());
        }

        for (var attempt = 1; attempt <= 2; attempt++)
        {
            var error = $"Worker.cs(1,1): error CS0103: Build attempt {attempt} failed.";
            var getReadCount = UseBuildOutput(app, target, error);
            await app.ResourceNotifications.PublishUpdateAsync(
                target,
                snapshot => snapshot with { State = KnownResourceStates.Starting, ExitCode = null });
            await builder.Eventing.PublishAsync(
                new BeforeResourceStartedEvent(target, app.Services),
                TestContext.Current.CancellationToken);
            var wait = completion.Callback(app.Services, TestContext.Current.CancellationToken);
            Assert.False(wait.IsCompleted);

            await app.ResourceNotifications.PublishUpdateAsync(
                target,
                snapshot => snapshot with { State = finalState, ExitCode = exitCode });
            var first = await Assert.ThrowsAsync<DistributedApplicationException>(() => wait);
            await app.ResourceNotifications.PublishUpdateAsync(
                target,
                snapshot => snapshot with { ResourceReadyEvent = new(Task.FromResult(new object())) });
            var second = await Assert.ThrowsAsync<DistributedApplicationException>(() =>
                completion.Callback(app.Services, TestContext.Current.CancellationToken));

            Assert.Contains(error, first.Message);
            Assert.Equal(first.Message, second.Message);
            Assert.Equal(1, getReadCount());
        }

        Assert.Equal(2, app.Services.GetFakeLogCollector().GetSnapshot().Count(
            record => record.Level == LogLevel.Error && record.Message.Contains("The coordinated .NET build failed", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task CancelingOneDiagnosticWaitDoesNotCancelSharedRead()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        builder.Services.AddLogging(logging => logging.AddFakeLogging());
        var projectPath = CreateProject(workspace.Path, "Worker", "Worker.csproj");
        var project = builder.AddDotnetProject("worker", projectPath, options => options.ExcludeLaunchProfile = true);
        await using var app = builder.Build();
        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        var completion = Assert.Single(project.Resource.Annotations.OfType<DotnetProgramBuildCompletionAnnotation>());
        const string error = "Worker.cs(1,1): error CS0103: Shared build failure.";
        var output = Channel.CreateUnbounded<IReadOnlyList<LogEntry>>();
        output.Writer.TryWrite([LogEntry.Create(timestamp: null, error, isErrorMessage: false)]);
        var readStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var readCount = 0;
        app.Services.GetRequiredService<ResourceLoggerService>().SetConsoleLogsService(
            new TestConsoleLogsService(_ =>
            {
                Interlocked.Increment(ref readCount);
                readStarted.TrySetResult();
                return output;
            }));
        await app.ResourceNotifications.PublishUpdateAsync(
            buildResource,
            snapshot => snapshot with { State = KnownResourceStates.Finished, ExitCode = 1 });

        using var canceled = new CancellationTokenSource();
        try
        {
            var canceledWait = completion.Callback(app.Services, canceled.Token);
            await readStarted.Task.WaitAsync(TestConstants.LongTimeoutTimeSpan, TestContext.Current.CancellationToken);
            var firstWait = completion.Callback(app.Services, TestContext.Current.CancellationToken);
            var secondWait = completion.Callback(app.Services, TestContext.Current.CancellationToken);
            canceled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceledWait);
            Assert.False(firstWait.IsCompleted);
            Assert.False(secondWait.IsCompleted);

            output.Writer.Complete();
            var failures = await Task.WhenAll(
                Assert.ThrowsAsync<DistributedApplicationException>(() => firstWait),
                Assert.ThrowsAsync<DistributedApplicationException>(() => secondWait));
            Assert.All(failures, failure => Assert.Contains(error, failure.Message));
            Assert.Equal(1, Volatile.Read(ref readCount));
            Assert.Single(app.Services.GetFakeLogCollector().GetSnapshot(),
                record => record.Level == LogLevel.Error && record.Message.Contains("The coordinated .NET build failed", StringComparison.Ordinal));
        }
        finally
        {
            output.Writer.TryComplete();
        }
    }

    [Fact]
    public async Task RestartDoesNotReplaceAnInFlightDiagnosticResult()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        builder.Services.AddLogging(logging => logging.AddFakeLogging());
        var projectPath = CreateProject(workspace.Path, "Worker", "Worker.csproj");
        var project = builder.AddDotnetProject("worker", projectPath, options => options.ExcludeLaunchProfile = true);
        await using var app = builder.Build();
        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        var completion = Assert.Single(project.Resource.Annotations.OfType<DotnetProgramBuildCompletionAnnotation>());
        const string firstError = "Worker.cs(1,1): error CS0103: First attempt failed.";
        const string secondError = "Worker.cs(1,1): error CS0103: Second attempt failed.";
        var firstOutput = Channel.CreateUnbounded<IReadOnlyList<LogEntry>>();
        firstOutput.Writer.TryWrite([LogEntry.Create(timestamp: null, firstError, isErrorMessage: false)]);
        var firstReadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Services.GetRequiredService<ResourceLoggerService>().SetConsoleLogsService(
            new TestConsoleLogsService(_ =>
            {
                firstReadStarted.TrySetResult();
                return firstOutput;
            }));
        await app.ResourceNotifications.PublishUpdateAsync(
            buildResource,
            snapshot => snapshot with { State = KnownResourceStates.Finished, ExitCode = 1 });

        try
        {
            var firstWait = completion.Callback(app.Services, TestContext.Current.CancellationToken);
            await firstReadStarted.Task.WaitAsync(TestConstants.LongTimeoutTimeSpan, TestContext.Current.CancellationToken);
            await app.ResourceNotifications.PublishUpdateAsync(
                buildResource,
                snapshot => snapshot with { State = KnownResourceStates.Starting, ExitCode = null });
            await builder.Eventing.PublishAsync(
                new BeforeResourceStartedEvent(buildResource, app.Services),
                TestContext.Current.CancellationToken);
            var getReadCount = UseBuildOutput(app, buildResource, secondError);
            await app.ResourceNotifications.PublishUpdateAsync(
                buildResource,
                snapshot => snapshot with { State = KnownResourceStates.Finished, ExitCode = 1 });
            var second = await Assert.ThrowsAsync<DistributedApplicationException>(() =>
                completion.Callback(app.Services, TestContext.Current.CancellationToken));
            firstOutput.Writer.Complete();
            var first = await Assert.ThrowsAsync<DistributedApplicationException>(() => firstWait);

            Assert.EndsWith(firstError, first.Message);
            Assert.EndsWith(secondError, second.Message);
            Assert.Equal(1, getReadCount());
            Assert.Equal(2, app.Services.GetFakeLogCollector().GetSnapshot().Count(
                record => record.Level == LogLevel.Error && record.Message.Contains("The coordinated .NET build failed", StringComparison.Ordinal)));
        }
        finally
        {
            firstOutput.Writer.TryComplete();
        }
    }

    [Fact]
    [RequiresTools(["dotnet"])]
    public async Task FailedBuildReportsFinalErrorsWithoutLogSubscribers()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var projectPath = CreateBrokenProject(workspace.Path, "COORDINATED_BUILD_MARKER");
        const string errorMarker = "CoordinatedBuildFailureMarker";
        File.WriteAllText(
            Path.Combine(Path.GetDirectoryName(projectPath)!, "Program.cs"),
            $"System.Console.WriteLine({errorMarker});");
        using var builder = TestDistributedApplicationBuilder.Create(options =>
        {
            options.ProjectDirectory = workspace.Path;
            options.DisableDashboard = true;
            options.EnableResourceLogging = false;
        }).WithResourceCleanUp(true);
        builder.Services.AddLogging(logging => logging.AddFakeLogging());
        var project = builder.AddDotnetProject("broken", projectPath, options => options.ExcludeLaunchProfile = true);
        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        await using var app = builder.Build();

        using (var startCts = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan))
        {
            await app.StartAsync(startCts.Token);
        }

        using (var completionCts = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan))
        {
            var buildEvent = await app.ResourceNotifications.WaitForResourceAsync(
                buildResource.Name,
                resourceEvent => DotnetProjectBuildCoordinator.IsSettledBuildSnapshot(resourceEvent.Snapshot),
                completionCts.Token);
            Assert.NotEqual(0, buildEvent.Snapshot.ExitCode);
            var completion = Assert.Single(project.Resource.Annotations.OfType<DotnetProgramBuildCompletionAnnotation>());
            var failure = await Assert.ThrowsAsync<DistributedApplicationException>(() =>
                completion.Callback(app.Services, completionCts.Token));
            Assert.Contains("error CS0103", failure.Message);
            Assert.Contains(errorMarker, failure.Message);
            var loggers = app.Services.GetRequiredService<ResourceLoggerService>();
            Assert.False(loggers.HasActiveSubscribers(buildEvent.ResourceId));
        }

        Assert.Single(app.Services.GetFakeLogCollector().GetSnapshot(),
            record => record.Level == LogLevel.Error &&
                record.Message.Contains("The coordinated .NET build failed", StringComparison.Ordinal) &&
                record.Message.Contains(errorMarker, StringComparison.Ordinal));
        using var stopCts = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan);
        await app.StopAsync(stopCts.Token);
    }

    [Fact]
    public async Task FailedCoordinatedBuildStillFailsDependentWhenBuildOutputIsUnavailable()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var projectPath = CreateProject(workspace.Path, "Worker", "Worker.csproj");
        var project = builder.AddDotnetProject("worker", projectPath, options => options.ExcludeLaunchProfile = true);
        await using var app = builder.Build();
        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        app.Services.GetRequiredService<ResourceLoggerService>().SetConsoleLogsService(
            new TestConsoleLogsService(_ => throw new InvalidOperationException("Console logs are unavailable.")));
        await app.ResourceNotifications.PublishUpdateAsync(
            buildResource,
            snapshot => snapshot with
            {
                State = KnownResourceStates.Finished,
                ExitCode = 1,
            });

        var exception = await Assert.ThrowsAsync<DistributedApplicationException>(() =>
            builder.Eventing.PublishAsync(
                new BeforeResourceStartedEvent(project.Resource, app.Services),
                TestContext.Current.CancellationToken));
        Assert.Equal(
            $"The coordinated .NET build failed with exit code 1. See resource '{buildResource.Name}' for build output.",
            exception.Message);
    }

    private static Func<int> UseBuildOutput(DistributedApplication app, IResource buildResource, params string[] lines)
    {
        var buildResourceNames = buildResource.GetResolvedResourceNames();
        var readCount = 0;
        app.Services.GetRequiredService<ResourceLoggerService>().SetConsoleLogsService(
            new TestConsoleLogsService(resourceName =>
            {
                var channel = Channel.CreateUnbounded<IReadOnlyList<LogEntry>>();
                if (buildResourceNames.Contains(resourceName))
                {
                    Interlocked.Increment(ref readCount);
                    channel.Writer.TryWrite([.. lines.Select(line => LogEntry.Create(timestamp: null, line, isErrorMessage: false))]);
                }

                channel.Writer.Complete();
                return channel;
            }));
        return () => Volatile.Read(ref readCount);
    }

    [Fact]
    public async Task BuildEnvironmentAddedAfterInitialBuildFailsRebuildEvaluation()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var projectPath = CreateProject(workspace.Path, "Worker", "Worker.csproj");
        var project = builder.AddDotnetProject("worker", projectPath, options => options.ExcludeLaunchProfile = true)
            .WithBuildEnvironment("BUILD_FLAVOR", "initial");
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(
            buildResource,
            serviceProvider: app.Services);
        project.WithBuildEnvironment("LATE_BUILD_FLAVOR", "late");

        var rebuilder = Assert.Single(builder.Resources.OfType<ProjectRebuilderResource>());
        var rebuildException = await Assert.ThrowsAsync<DistributedApplicationException>(async () =>
            await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(
                rebuilder,
                serviceProvider: app.Services));
        var projectEnvironment = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(
            project.Resource,
            serviceProvider: app.Services);

        Assert.Contains("resource 'worker' changed after the coordinated build plan was materialized", rebuildException.Message);
        Assert.False(projectEnvironment.ContainsKey("BUILD_FLAVOR"));
        Assert.False(projectEnvironment.ContainsKey("LATE_BUILD_FLAVOR"));
    }

    [Fact]
    public async Task BuildEnvironmentCallbackIsEvaluatedOnceAndExcludedFromRuntimeEnvironment()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var projectPath = CreateProject(workspace.Path, "Worker", "Worker.csproj");
        var callbackCount = 0;
        IResource? callbackResource = null;
        var project = builder.AddDotnetProject("worker", projectPath, options => options.ExcludeLaunchProfile = true)
            .WithBuildEnvironment(context =>
            {
                callbackCount++;
                callbackResource = context.Resource;
                context.EnvironmentVariables["BUILD_FLAVOR"] = $"custom-{callbackCount}";
            })
            .WithEnvironment(context => context.EnvironmentVariables["RUNTIME_ONLY"] = "runtime")
            .WithEnvironment("RUNTIME_BUILD_FLAVOR", "runtime-value");
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        var buildEnvironment = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(
            buildResource,
            serviceProvider: app.Services);
        var projectEnvironment = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(
            project.Resource,
            serviceProvider: app.Services);

        Assert.Equal(1, callbackCount);
        Assert.Same(project.Resource, callbackResource);
        Assert.Equal(["BUILD_FLAVOR"], buildEnvironment.Keys);
        Assert.Equal("custom-1", buildEnvironment["BUILD_FLAVOR"]);
        Assert.False(projectEnvironment.ContainsKey("BUILD_FLAVOR"));
        Assert.Equal("runtime", projectEnvironment["RUNTIME_ONLY"]);
        Assert.Equal("runtime-value", projectEnvironment["RUNTIME_BUILD_FLAVOR"]);
    }

    [Fact]
    public async Task RestartedBuildResourceRefreshesTheCoordinatedBuildEnvironment()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var projectPath = CreateProject(workspace.Path, "Worker", "Worker.csproj");
        var buildFlavor = "initial";
        var callbackCount = 0;
        var project = builder.AddDotnetProject("worker", projectPath, options => options.ExcludeLaunchProfile = true)
            .WithBuildEnvironment(context =>
            {
                callbackCount++;
                context.EnvironmentVariables["BUILD_FLAVOR"] = buildFlavor;
            })
            .WithEnvironment(context => context.EnvironmentVariables["RUNTIME_ONLY"] = "runtime");
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        await builder.Eventing.PublishAsync(
            new BeforeResourceStartedEvent(buildResource, app.Services),
            TestContext.Current.CancellationToken);
        var initialBuildEnvironment = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(
            buildResource,
            serviceProvider: app.Services);
        await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(project.Resource, serviceProvider: app.Services);
        await app.ResourceNotifications.PublishUpdateAsync(
            buildResource,
            snapshot => snapshot with
            {
                State = KnownResourceStates.Finished,
                ExitCode = 1,
            });

        buildFlavor = "refreshed";
        ForgetCachedCallbackResults(buildResource);
        await builder.Eventing.PublishAsync(
            new BeforeResourceStartedEvent(buildResource, app.Services),
            TestContext.Current.CancellationToken);
        var rebuildEnvironment = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(
            buildResource,
            serviceProvider: app.Services);

        // A project-only restart must reuse the latest completed build generation instead of creating another one.
        ForgetCachedCallbackResults(project.Resource);
        var restartedProjectEnvironment = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(
            project.Resource,
            serviceProvider: app.Services);
        var callbackContext = LaunchConfigurationTestHelpers.CreateCallbackContext(
            project.Resource,
            ExecutableLaunchMode.Debug,
            restartedProjectEnvironment,
            TestContext.Current.CancellationToken);
        var launchConfiguration = Assert.IsType<ProjectLaunchConfiguration>(
            await project.Resource.CreateLaunchConfigurationAsync(callbackContext));

        Assert.Equal("initial", initialBuildEnvironment["BUILD_FLAVOR"]);
        Assert.Equal(2, callbackCount);
        Assert.False(restartedProjectEnvironment.ContainsKey("BUILD_FLAVOR"));
        Assert.Equal("runtime", restartedProjectEnvironment["RUNTIME_ONLY"]);
        Assert.Equal(["BUILD_FLAVOR"], rebuildEnvironment.Keys);
        Assert.Equal("refreshed", rebuildEnvironment["BUILD_FLAVOR"]);
        Assert.NotNull(launchConfiguration.BuildEnvironment);
        Assert.Equal("refreshed", launchConfiguration.BuildEnvironment["BUILD_FLAVOR"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReferenceAndRuntimeEnvironmentOrderingDoesNotAffectTraversalBuild(bool referenceFirst)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var apiPath = CreateProject(workspace.Path, "Api", "Api.csproj");
        var workerPath = CreateProject(workspace.Path, "Worker", "Worker.csproj");
        var api = builder.AddDotnetProject("api", apiPath, options => options.ExcludeLaunchProfile = true)
            .WithHttpEndpoint();
        var worker = builder.AddDotnetProject("worker", workerPath, options => options.ExcludeLaunchProfile = true);
        if (referenceFirst)
        {
            worker.WithReference(api)
                .WithEnvironment("SETTING", "value");
        }
        else
        {
            worker.WithEnvironment("SETTING", "value")
                .WithReference(api);
        }
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        Assert.Equal([NormalizeProjectPath(apiPath), NormalizeProjectPath(workerPath)], buildResource.ProjectPaths);
    }

    [Fact]
    public async Task BuildEnvironmentCallbacksPreserveRemovals()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var projectPath = CreateProject(workspace.Path, "Worker", "Worker.csproj");
        builder.AddDotnetProject("worker", projectPath, options => options.ExcludeLaunchProfile = true)
            .WithBuildEnvironment("TEMPORARY", "temporary")
            .WithBuildEnvironment(context => context.EnvironmentVariables.Remove("TEMPORARY"));
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        var buildEnvironment = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(
            buildResource,
            serviceProvider: app.Services);

        Assert.Equal(Array.Empty<string>(), buildEnvironment.Keys.Where(key => key == "TEMPORARY"));
    }

    [Fact]
    public async Task BuildEnvironmentRejectsNonStringValues()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var projectPath = CreateProject(workspace.Path, "Worker", "Worker.csproj");
        builder.AddDotnetProject("worker", projectPath, options => options.ExcludeLaunchProfile = true)
            .WithBuildEnvironment(context => context.EnvironmentVariables["INVALID"] = 42);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        var exception = await Assert.ThrowsAsync<DistributedApplicationException>(async () =>
            await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(
                buildResource,
                serviceProvider: app.Services));
        Assert.Contains("has unsupported value type 'Int32'", exception.Message);
    }

    [Fact]
    public async Task BuildPlanRejectsBuildEnvironmentAddedInternallyForFileBasedApps()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var appPath = Path.Combine(workspace.Path, "app.cs");
        File.WriteAllText(appPath, "System.Console.WriteLine(\"Hello\");");
        var resource = builder.AddDotnetProject("app", appPath, options => options.ExcludeLaunchProfile = true);
        resource.Resource.Annotations.Add(
            new DotnetProjectBuildEnvironmentCallbackAnnotation(_ => Task.CompletedTask));
        await using var app = builder.Build();

        var exception = await Assert.ThrowsAsync<DistributedApplicationException>(
            () => app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken));

        Assert.Contains("supported only for project files", exception.Message);
    }

    [Fact]
    public async Task FailedContextSpecificBuildEnvironmentEvaluationIsNotCachedAcrossResources()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var projectPath = CreateProject(workspace.Path, "Worker", "Worker.csproj");
        var callbackCount = 0;
        builder.AddDotnetProject("worker", projectPath, options => options.ExcludeLaunchProfile = true)
            .WithBuildEnvironment(context =>
            {
                callbackCount++;
                if (callbackCount == 1)
                {
                    throw new InvalidOperationException("Build environment callback failed.");
                }

                context.EnvironmentVariables["BUILD_FLAVOR"] = "custom";
            });
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(buildResource, serviceProvider: app.Services));

        // A failed evaluation belongs to the consumer that triggered it; the rebuilder must still be able to obtain
        // the build environment instead of inheriting the faulted result.
        var rebuilder = Assert.Single(builder.Resources.OfType<ProjectRebuilderResource>());
        var rebuildEnvironment = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(
            rebuilder,
            serviceProvider: app.Services);

        Assert.Equal("Build environment callback failed.", failure.Message);
        Assert.Equal(2, callbackCount);
        Assert.Equal(["BUILD_FLAVOR"], rebuildEnvironment.Keys);
        Assert.Equal("custom", rebuildEnvironment["BUILD_FLAVOR"]);
    }

    [Fact]
    public async Task ContextSpecificBuildEnvironmentIsSharedWithinEachBuildAttempt()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var projectPath = CreateProject(workspace.Path, "Worker", "Worker.csproj");
        var buildFlavor = "build;flavor%";
        var callbackCount = 0;
        var refreshedEvaluationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRefreshedEvaluation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blockRefreshedEvaluation = false;
        var project = builder.AddDotnetProject("worker", projectPath, options => options.ExcludeLaunchProfile = true)
            .WithBuildEnvironment(async context =>
            {
                Interlocked.Increment(ref callbackCount);
                if (blockRefreshedEvaluation)
                {
                    refreshedEvaluationStarted.TrySetResult();
                    await releaseRefreshedEvaluation.Task.WaitAsync(context.CancellationToken);
                }

                context.EnvironmentVariables["BUILD_FLAVOR"] = buildFlavor;
            })
            .WithEnvironment("BUILD_FLAVOR", "runtime")
            .WithEnvironment(context => context.EnvironmentVariables["RUNTIME_ONLY"] = "runtime");
        var metadata = Assert.Single(project.Resource.Annotations.OfType<DotnetProjectMetadata>());
        var resolverBuildEnvironment = string.Empty;
        metadata.RunPropertiesResolver = (_, _, buildEnvironment, _, _, _, _) =>
        {
            resolverBuildEnvironment = buildEnvironment["BUILD_FLAVOR"];
            return Task.FromResult(new DotnetProjectRunProperties(
                "resolved-command",
                "--from-resolver",
                WorkingDirectory: null,
                Path.Combine(Path.GetDirectoryName(projectPath)!, "bin", "Worker.dll"),
                UseAppHost: false));
        };
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        await builder.Eventing.PublishAsync(
            new BeforeResourceStartedEvent(buildResource, app.Services),
            TestContext.Current.CancellationToken);
        var runtimeEnvironment = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(
            project.Resource,
            serviceProvider: app.Services);
        var callbackContext = LaunchConfigurationTestHelpers.CreateCallbackContext(
            project.Resource,
            ExecutableLaunchMode.Debug,
            new Dictionary<string, string>
            {
                ["BUILD_FLAVOR"] = "runtime",
                ["RUNTIME_ONLY"] = "runtime",
            },
            TestContext.Current.CancellationToken);
        var launchConfiguration = Assert.IsType<ProjectLaunchConfiguration>(
            await project.Resource.CreateLaunchConfigurationAsync(callbackContext));
        var buildEnvironment = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(
            buildResource,
            serviceProvider: app.Services);
        var rebuilder = Assert.Single(builder.Resources.OfType<ProjectRebuilderResource>());
        var rebuildEnvironment = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(
            rebuilder,
            serviceProvider: app.Services);

        Assert.Equal(1, callbackCount);
        Assert.Equal("runtime", runtimeEnvironment["BUILD_FLAVOR"]);
        Assert.Equal("runtime", runtimeEnvironment["RUNTIME_ONLY"]);
        Assert.Equal(["BUILD_FLAVOR"], buildEnvironment.Keys);
        Assert.Equal("build;flavor%", buildEnvironment["BUILD_FLAVOR"]);
        Assert.Equal(["BUILD_FLAVOR"], rebuildEnvironment.Keys);
        Assert.Equal("build;flavor%", rebuildEnvironment["BUILD_FLAVOR"]);
        Assert.NotNull(launchConfiguration.BuildEnvironment);
        Assert.Equal("build;flavor%", launchConfiguration.BuildEnvironment["BUILD_FLAVOR"]);
        Assert.Equal(Path.GetDirectoryName(projectPath), launchConfiguration.BuildWorkingDirectory);
        Assert.Equal(KnownLaunchConfigurationTypes.ProjectWithExternalBuild, launchConfiguration.Type);

        await app.ResourceNotifications.PublishUpdateAsync(
            buildResource,
            snapshot => snapshot with
            {
                State = KnownResourceStates.Finished,
                ExitCode = 0,
            });
        buildFlavor = "rebuilt";
        blockRefreshedEvaluation = true;
        ForgetCachedCallbackResults(rebuilder);
        ForgetCachedCallbackResults(project.Resource);
        await builder.Eventing.PublishAsync(
            new BeforeResourceStartedEvent(rebuilder, app.Services),
            TestContext.Current.CancellationToken);

        var refreshedEnvironmentTask = EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(
            rebuilder,
            serviceProvider: app.Services).AsTask();
        Task<List<string>> refreshedArgumentsTask;
        Task<Dictionary<string, string>> restartedProjectEnvironmentTask;
        try
        {
            await refreshedEvaluationStarted.Task.WaitAsync(TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken);
            refreshedArgumentsTask = ArgumentEvaluator.GetArgumentListAsync(rebuilder, app.Services).AsTask();
            restartedProjectEnvironmentTask = EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(
                project.Resource,
                serviceProvider: app.Services).AsTask();
        }
        finally
        {
            releaseRefreshedEvaluation.TrySetResult();
        }

        var refreshedEnvironment = await refreshedEnvironmentTask.WaitAsync(TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken);
        var refreshedArguments = await refreshedArgumentsTask.WaitAsync(TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken);
        var restartedProjectEnvironment = await restartedProjectEnvironmentTask.WaitAsync(TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken);
        var responseFileArgument = Assert.Single(refreshedArguments, argument => argument.StartsWith('@'));
        var responseFileContents = File.ReadAllText(responseFileArgument[1..]);
        // Project launch arguments wait for the latest build writer, so the rebuild must finish first.
        await app.ResourceNotifications.PublishUpdateAsync(
            rebuilder,
            snapshot => snapshot with
            {
                State = KnownResourceStates.Finished,
                ExitCode = 0,
            });
        var projectArguments = await ArgumentEvaluator.GetArgumentListAsync(project.Resource, app.Services)
            .AsTask()
            .WaitAsync(TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken);
        var refreshedCallbackContext = LaunchConfigurationTestHelpers.CreateCallbackContext(
            project.Resource,
            ExecutableLaunchMode.Debug,
            restartedProjectEnvironment,
            TestContext.Current.CancellationToken);
        var refreshedLaunchConfiguration = Assert.IsType<ProjectLaunchConfiguration>(
            await project.Resource.CreateLaunchConfigurationAsync(refreshedCallbackContext));

        Assert.Equal(2, callbackCount);
        Assert.Equal("rebuilt", refreshedEnvironment["BUILD_FLAVOR"]);
        Assert.Contains("rebuilt", responseFileContents, StringComparison.Ordinal);
        Assert.Equal("runtime", restartedProjectEnvironment["BUILD_FLAVOR"]);
        Assert.Equal(["--from-resolver"], projectArguments);
        Assert.Equal("rebuilt", resolverBuildEnvironment);
        Assert.NotNull(refreshedLaunchConfiguration.BuildEnvironment);
        Assert.Equal("rebuilt", refreshedLaunchConfiguration.BuildEnvironment["BUILD_FLAVOR"]);
    }

    [Theory]
    [InlineData(nameof(KnownResourceStates.Finished), 1)]
    [InlineData(ExecutableState.Terminated, null)]
    public async Task OverlappingBuildAttemptsAreSerializedWithoutMixingGenerations(string firstFinalState, int? firstExitCode)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var projectPath = CreateProject(workspace.Path, "Worker", "Worker.csproj");
        var buildFlavor = "FIRST_BUILD_FLAVOR";
        var firstEvaluationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstEvaluation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackCount = 0;
        builder.AddDotnetProject("worker", projectPath, options => options.ExcludeLaunchProfile = true)
            .WithBuildEnvironment(async context =>
            {
                Interlocked.Increment(ref callbackCount);
                var capturedBuildFlavor = buildFlavor;
                if (capturedBuildFlavor == "FIRST_BUILD_FLAVOR")
                {
                    firstEvaluationStarted.TrySetResult();
                    await releaseFirstEvaluation.Task.WaitAsync(context.CancellationToken);
                }

                context.EnvironmentVariables[capturedBuildFlavor] = capturedBuildFlavor;
            });
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        var rebuilder = Assert.Single(builder.Resources.OfType<ProjectRebuilderResource>());
        await builder.Eventing.PublishAsync(
            new BeforeResourceStartedEvent(buildResource, app.Services),
            TestContext.Current.CancellationToken);
        var firstEnvironmentTask = EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(
            buildResource,
            serviceProvider: app.Services).AsTask();
        await firstEvaluationStarted.Task.WaitAsync(TestContext.Current.CancellationToken);

        buildFlavor = "SECOND_BUILD_FLAVOR";
        ForgetCachedCallbackResults(rebuilder);
        var secondStartTask = builder.Eventing.PublishAsync(
            new BeforeResourceStartedEvent(rebuilder, app.Services),
            TestContext.Current.CancellationToken);
        Assert.False(secondStartTask.IsCompleted);

        releaseFirstEvaluation.TrySetResult();
        var firstEnvironment = await firstEnvironmentTask;
        var firstArguments = await ArgumentEvaluator.GetArgumentListAsync(buildResource, app.Services);
        var firstResponseFileArgument = Assert.Single(firstArguments, argument => argument.StartsWith('@'));
        var firstResponseFileContents = File.ReadAllLines(firstResponseFileArgument[1..]);
        await app.ResourceNotifications.PublishUpdateAsync(
            buildResource,
            snapshot => snapshot with
            {
                State = firstFinalState,
                ExitCode = firstExitCode,
            });
        await secondStartTask;

        var secondEnvironment = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(
            rebuilder,
            serviceProvider: app.Services);
        var secondArguments = await ArgumentEvaluator.GetArgumentListAsync(rebuilder, app.Services);
        var secondResponseFileArgument = Assert.Single(secondArguments, argument => argument.StartsWith('@'));
        var secondResponseFileContents = File.ReadAllLines(secondResponseFileArgument[1..]);
        await app.ResourceNotifications.PublishUpdateAsync(
            rebuilder,
            snapshot => snapshot with
            {
                State = KnownResourceStates.Finished,
                ExitCode = 0,
            });

        Assert.Equal(2, callbackCount);
        Assert.Equal("FIRST_BUILD_FLAVOR", firstEnvironment["FIRST_BUILD_FLAVOR"]);
        Assert.Equal(["\"--property:FIRST_BUILD_FLAVOR=FIRST_BUILD_FLAVOR\""], firstResponseFileContents);
        Assert.Equal("SECOND_BUILD_FLAVOR", secondEnvironment["SECOND_BUILD_FLAVOR"]);
        Assert.Equal(["\"--property:SECOND_BUILD_FLAVOR=SECOND_BUILD_FLAVOR\""], secondResponseFileContents);
    }

    [Fact]
    public async Task CancelingFirstConsumerDoesNotCancelSharedBuildEnvironmentEvaluation()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var projectPath = CreateProject(workspace.Path, "Worker", "Worker.csproj");
        var callbackStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCallback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackCount = 0;
        builder.AddDotnetProject("worker", projectPath, options => options.ExcludeLaunchProfile = true)
            .WithBuildEnvironment(async context =>
            {
                Interlocked.Increment(ref callbackCount);
                callbackStarted.TrySetResult();
                await releaseCallback.Task.WaitAsync(context.CancellationToken);
                context.EnvironmentVariables["BUILD_FLAVOR"] = "custom";
            });
        await using var app = builder.Build();
        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);
        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        var rebuilder = Assert.Single(builder.Resources.OfType<ProjectRebuilderResource>());
        using var firstConsumerCts = new CancellationTokenSource();

        var firstEvaluation = EvaluateEnvironmentAsync(
            buildResource,
            app.Services,
            firstConsumerCts.Token);
        await callbackStarted.Task.WaitAsync(TestContext.Current.CancellationToken);
        var secondEvaluation = EvaluateEnvironmentAsync(
            rebuilder,
            app.Services,
            TestContext.Current.CancellationToken);
        firstConsumerCts.Cancel();

        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => firstEvaluation);
        }
        finally
        {
            releaseCallback.TrySetResult();
        }

        var secondResult = await secondEvaluation;
        var secondEnvironment = secondResult.EnvironmentVariables.ToDictionary();
        Assert.Equal(1, callbackCount);
        Assert.Equal("custom", secondEnvironment["BUILD_FLAVOR"]);
    }

    [Fact]
    public async Task CancelingSoleConsumerCancelsSharedBuildEnvironmentEvaluationAndAllowsRetry()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var projectPath = CreateProject(workspace.Path, "Worker", "Worker.csproj");
        var firstCallbackStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstCallbackCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackCount = 0;
        builder.AddDotnetProject("worker", projectPath, options => options.ExcludeLaunchProfile = true)
            .WithBuildEnvironment(async context =>
            {
                var attempt = Interlocked.Increment(ref callbackCount);
                if (attempt == 1)
                {
                    firstCallbackStarted.TrySetResult();
                    try
                    {
                        await Task.Delay(Timeout.InfiniteTimeSpan, context.CancellationToken);
                    }
                    catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
                    {
                        firstCallbackCanceled.TrySetResult();
                        throw;
                    }
                }

                context.EnvironmentVariables["BUILD_FLAVOR"] = $"custom-{attempt}";
            });
        await using var app = builder.Build();
        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);
        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        var rebuilder = Assert.Single(builder.Resources.OfType<ProjectRebuilderResource>());
        await builder.Eventing.PublishAsync(
            new BeforeResourceStartedEvent(buildResource, app.Services),
            TestContext.Current.CancellationToken);
        using var firstConsumerCts = new CancellationTokenSource();

        var firstEvaluation = EvaluateEnvironmentAsync(
            buildResource,
            app.Services,
            firstConsumerCts.Token);
        await firstCallbackStarted.Task.WaitAsync(TestContext.Current.CancellationToken);
        firstConsumerCts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => firstEvaluation);
        await firstCallbackCanceled.Task.WaitAsync(TestContext.Current.CancellationToken);
        await app.ResourceNotifications.PublishUpdateAsync(
            buildResource,
            snapshot => snapshot with
            {
                State = KnownResourceStates.Finished,
                ExitCode = 1,
            });

        ForgetCachedCallbackResults(rebuilder);
        await builder.Eventing.PublishAsync(
            new BeforeResourceStartedEvent(rebuilder, app.Services),
            TestContext.Current.CancellationToken);
        var retryResult = await EvaluateEnvironmentAsync(
            rebuilder,
            app.Services,
            TestContext.Current.CancellationToken);

        Assert.Equal(2, callbackCount);
        Assert.Equal("custom-2", retryResult.EnvironmentVariables.Single().Value);
    }

    [Fact]
    public async Task ApplicationStoppingCancelsSharedBuildEnvironmentEvaluation()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var projectPath = CreateProject(workspace.Path, "Worker", "Worker.csproj");
        var callbackStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        builder.AddDotnetProject("worker", projectPath, options => options.ExcludeLaunchProfile = true)
            .WithBuildEnvironment(async context =>
            {
                callbackStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, context.CancellationToken);
            });
        await using var app = builder.Build();
        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);
        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());

        var evaluation = EvaluateEnvironmentAsync(
            buildResource,
            app.Services,
            TestContext.Current.CancellationToken);
        await callbackStarted.Task.WaitAsync(TestContext.Current.CancellationToken);
        app.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => evaluation);
    }

    [Fact]
    public async Task LaunchProfileEnvironmentRemainsRuntimeOnlyAndProjectsShareTraversalBuild()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var apiPath = CreateProject(workspace.Path, "Api", "Api.csproj");
        var workerPath = CreateProject(workspace.Path, "Worker", "Worker.csproj");
        WriteLaunchSettings(apiPath, "api", """
            "PROFILE_VALUE": "api"
            """);
        WriteLaunchSettings(workerPath, "worker", """
            "PROFILE_VALUE": "worker"
            """);

        var api = builder.AddDotnetProject("api", apiPath);
        var worker = builder.AddDotnetProject("worker", workerPath);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        var buildEnvironment = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(
            buildResource,
            serviceProvider: app.Services);
        var apiEnvironment = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(
            api.Resource,
            serviceProvider: app.Services);
        var workerEnvironment = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(
            worker.Resource,
            serviceProvider: app.Services);

        Assert.Equal([NormalizeProjectPath(apiPath), NormalizeProjectPath(workerPath)], buildResource.ProjectPaths);
        Assert.Empty(buildEnvironment);
        Assert.Equal("api", apiEnvironment["PROFILE_VALUE"]);
        Assert.Equal("worker", workerEnvironment["PROFILE_VALUE"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CustomRuntimeWorkingDirectoryDoesNotChangeBuildWorkingDirectory(bool requiresContextSpecificBuild)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        // Expected build paths use on-disk spelling, even when the temp root does not (for example c:\ on Windows).
        var workspaceRoot = PathNormalizer.ResolvePathCasing(workspace.Path);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspaceRoot,
            outputHelper);
        var projectPath = CreateProject(workspaceRoot, "Worker", "Worker.csproj");
        var projectDirectory = Path.GetDirectoryName(projectPath)!;
        var runtimeWorkingDirectory = Directory.CreateDirectory(Path.Combine(workspaceRoot, "runtime")).FullName;
        var sdkWorkingDirectory = Directory.CreateDirectory(Path.Combine(workspaceRoot, "sdk-runtime")).FullName;
        var project = builder.AddDotnetProject("worker", projectPath, options => options.ExcludeLaunchProfile = true)
            .WithWorkingDirectory(runtimeWorkingDirectory);
        var metadata = Assert.Single(project.Resource.Annotations.OfType<DotnetProjectMetadata>());
        metadata.RunPropertiesResolver = (_, _, _, _, _, _, _) =>
            Task.FromResult(new DotnetProjectRunProperties(
                "resolved-command",
                "--from-resolver",
                sdkWorkingDirectory,
                Path.Combine(projectDirectory, "bin", "Worker.dll"),
                UseAppHost: false));
        if (requiresContextSpecificBuild)
        {
            project.WithBuildEnvironment("BUILD_FLAVOR", "custom");
        }
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        var callbackContext = LaunchConfigurationTestHelpers.CreateCallbackContext(
            project.Resource,
            ExecutableLaunchMode.Debug,
            new Dictionary<string, string>(),
            TestContext.Current.CancellationToken);
        var launchConfiguration = Assert.IsType<ProjectLaunchConfiguration>(
            await project.Resource.CreateLaunchConfigurationAsync(callbackContext));

        await app.ResourceNotifications.PublishUpdateAsync(
            buildResource,
            snapshot => snapshot with
            {
                State = KnownResourceStates.Finished,
                ExitCode = 0,
            });
        var arguments = await ArgumentEvaluator.GetArgumentListAsync(project.Resource, app.Services);

        Assert.Equal(["--from-resolver"], arguments);
        Assert.Equal("resolved-command", project.Resource.Command);
        Assert.Equal(runtimeWorkingDirectory, project.Resource.WorkingDirectory);
        Assert.Equal(projectDirectory, buildResource.WorkingDirectory);
        Assert.Equal(projectDirectory, launchConfiguration.BuildWorkingDirectory);
    }

    [Fact]
    public async Task SdkRunWorkingDirectoryAppliesUntilRuntimeWorkingDirectoryIsExplicitlySet()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var projectPath = CreateProject(workspace.Path, "Worker", "Worker.csproj");
        var projectDirectory = Path.GetDirectoryName(projectPath)!;
        var firstSdkWorkingDirectory = Directory.CreateDirectory(Path.Combine(workspace.Path, "sdk-runtime-1")).FullName;
        var secondSdkWorkingDirectory = Directory.CreateDirectory(Path.Combine(workspace.Path, "sdk-runtime-2")).FullName;
        var sdkWorkingDirectory = firstSdkWorkingDirectory;
        var project = builder.AddDotnetProject("worker", projectPath, options => options.ExcludeLaunchProfile = true);
        var metadata = Assert.Single(project.Resource.Annotations.OfType<DotnetProjectMetadata>());
        metadata.RunPropertiesResolver = (_, _, _, _, _, _, _) =>
            Task.FromResult(new DotnetProjectRunProperties(
                "resolved-command",
                "--from-resolver",
                sdkWorkingDirectory,
                Path.Combine(projectDirectory, "bin", "Worker.dll"),
                UseAppHost: false));
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        await app.ResourceNotifications.PublishUpdateAsync(
            buildResource,
            snapshot => snapshot with
            {
                State = KnownResourceStates.Finished,
                ExitCode = 0,
            });
        var launchTool = Assert.Single(project.Resource.Annotations.OfType<LaunchToolArgsCallbackAnnotation>());

        var firstArguments = await ArgumentEvaluator.GetArgumentListAsync(project.Resource, app.Services);

        Assert.Equal(["--from-resolver"], firstArguments);
        Assert.Equal(firstSdkWorkingDirectory, project.Resource.WorkingDirectory);

        project.WithWorkingDirectory(projectDirectory);
        sdkWorkingDirectory = secondSdkWorkingDirectory;
        launchTool.AsCallbackAnnotation().ForgetCachedResult();

        var secondArguments = await ArgumentEvaluator.GetArgumentListAsync(project.Resource, app.Services);

        Assert.Equal(["--from-resolver"], secondArguments);
        Assert.Equal(projectDirectory, project.Resource.WorkingDirectory);
    }

    [Fact]
    public async Task CustomRuntimeWorkingDirectoryDoesNotSplitProjectsUnderSharedGlobalJson()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var sourceRoot = Directory.CreateDirectory(Path.Combine(workspace.Path, "source")).FullName;
        File.WriteAllText(Path.Combine(sourceRoot, "global.json"), "{}");
        var apiPath = CreateProject(sourceRoot, "Api", "Api.csproj");
        var workerPath = CreateProject(sourceRoot, "Worker", "Worker.csproj");
        var runtimeWorkingDirectory = Directory.CreateDirectory(Path.Combine(workspace.Path, "runtime")).FullName;
        builder.AddDotnetProject("api", apiPath, options => options.ExcludeLaunchProfile = true);
        var worker = builder.AddDotnetProject("worker", workerPath, options => options.ExcludeLaunchProfile = true)
            .WithWorkingDirectory(runtimeWorkingDirectory);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        Assert.Equal([NormalizeProjectPath(apiPath), NormalizeProjectPath(workerPath)], buildResource.ProjectPaths);
        Assert.Equal(TestPathNormalizer.ResolveSymlinks(sourceRoot), buildResource.WorkingDirectory);
        Assert.Equal(runtimeWorkingDirectory, worker.Resource.WorkingDirectory);
    }

    [Fact]
    public async Task CustomRuntimeWorkingDirectoryDoesNotAdoptForeignGlobalJson()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var projectPath = CreateProject(
            Directory.CreateDirectory(Path.Combine(workspace.Path, "source")).FullName,
            "Worker",
            "Worker.csproj");
        var projectDirectory = Path.GetDirectoryName(projectPath)!;
        var foreignRoot = Directory.CreateDirectory(Path.Combine(workspace.Path, "foreign")).FullName;
        File.WriteAllText(Path.Combine(foreignRoot, "global.json"), "{}");
        var runtimeWorkingDirectory = Directory.CreateDirectory(Path.Combine(foreignRoot, "runtime")).FullName;
        var project = builder.AddDotnetProject("worker", projectPath, options => options.ExcludeLaunchProfile = true)
            .WithWorkingDirectory(runtimeWorkingDirectory);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        var callbackContext = LaunchConfigurationTestHelpers.CreateCallbackContext(
            project.Resource,
            ExecutableLaunchMode.Debug,
            new Dictionary<string, string>(),
            TestContext.Current.CancellationToken);
        var launchConfiguration = Assert.IsType<ProjectLaunchConfiguration>(
            await project.Resource.CreateLaunchConfigurationAsync(callbackContext));

        Assert.Equal(projectDirectory, buildResource.WorkingDirectory);
        Assert.Equal(projectDirectory, launchConfiguration.BuildWorkingDirectory);
        Assert.Equal(runtimeWorkingDirectory, project.Resource.WorkingDirectory);
    }

    [Fact]
    public async Task RemovedProjectIsExcludedFromMaterializedBuildPlan()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var activePath = CreateProject(workspace.Path, "Active", "Active.csproj");
        var removedPath = CreateProject(workspace.Path, "Removed", "Removed.csproj");
        builder.AddDotnetProject("active", activePath, options => options.ExcludeLaunchProfile = true);
        var removed = builder.AddDotnetProject("removed", removedPath, options => options.ExcludeLaunchProfile = true);
        builder.Eventing.Subscribe<BeforeStartEvent>((@event, _) =>
        {
            Assert.True(@event.Model.Resources.Remove(removed.Resource));
            return Task.CompletedTask;
        });
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        Assert.Equal([NormalizeProjectPath(activePath)], buildResource.ProjectPaths);
    }

    [Fact]
    public async Task ReplacedProjectIsExcludedFromMaterializedBuildPlan()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var activePath = CreateProject(workspace.Path, "Active", "Active.csproj");
        var replacedPath = CreateProject(workspace.Path, "Replaced", "Replaced.csproj");
        builder.AddDotnetProject("active", activePath, options => options.ExcludeLaunchProfile = true);
        var replaced = builder.AddDotnetProject("replaced", replacedPath, options => options.ExcludeLaunchProfile = true);
        builder.Eventing.Subscribe<BeforeStartEvent>((@event, _) =>
        {
            var index = @event.Model.Resources.IndexOf(replaced.Resource);
            Assert.True(index >= 0);
            @event.Model.Resources[index] = new ExecutableResource(replaced.Resource.Name, "dotnet", workspace.Path);
            return Task.CompletedTask;
        });
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        Assert.Equal([NormalizeProjectPath(activePath)], buildResource.ProjectPaths);
    }

    [Fact]
    public async Task RemovingEveryProjectKeepsFileAppCoordinatedBuild()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var projectPath = CreateProject(workspace.Path, "Project", "Project.csproj");
        var filePath = Path.Combine(workspace.Path, "worker.cs");
        File.WriteAllText(filePath, "System.Console.WriteLine(\"Hello\");");
        var project = builder.AddDotnetProject("project", projectPath, options => options.ExcludeLaunchProfile = true);
        var file = builder.AddDotnetProject("worker", filePath, options => options.ExcludeLaunchProfile = true);
        var initialBuildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        builder.Eventing.Subscribe<BeforeStartEvent>((@event, _) =>
        {
            Assert.True(@event.Model.Resources.Remove(project.Resource));
            return Task.CompletedTask;
        });
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        Assert.Same(initialBuildResource, buildResource);
        Assert.Equal([NormalizeProjectPath(filePath)], buildResource.ProjectPaths);
        Assert.Equal(
            filePath,
            await buildResource.GetBuildTargetPathAsync(
                NullLogger.Instance,
                TestContext.Current.CancellationToken));
        AssertBuildDependency(file.Resource, buildResource);
        Assert.Equal(
            Array.Empty<WaitAnnotation>(),
            project.Resource.Annotations
                .OfType<WaitAnnotation>()
                .Where(annotation => ReferenceEquals(annotation.Resource, initialBuildResource))
                .ToArray());
        Assert.Equal(
            Array.Empty<ResourceRelationshipAnnotation>(),
            project.Resource.Annotations
                .OfType<ResourceRelationshipAnnotation>()
                .Where(annotation => ReferenceEquals(annotation.Resource, initialBuildResource))
                .ToArray());
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("false", false)]
    [InlineData("true", true)]
    public async Task ProjectsWithDifferentGlobalJsonRootsUseSerializedTraversalBuilds(
        string? restoreProjectsIndividually,
        bool expectedIndividualRestore)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var firstPath = CreateProject(workspace.Path, "First", "First.csproj");
        var secondPath = CreateProject(workspace.Path, "Second", "Second.csproj");
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(firstPath)!, "global.json"), """
            {
              "sdk": {
                "version": "1.2.3",
                "rollForward": "disable"
              }
            }
            """);
        var first = builder.AddDotnetProject("first", firstPath, options => options.ExcludeLaunchProfile = true);
        var second = builder.AddDotnetProject("second", secondPath, options => options.ExcludeLaunchProfile = true);
        builder.Configuration["Aspire:Dotnet:RestoreProjectsIndividually"] = restoreProjectsIndividually;
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var buildResources = builder.Resources.OfType<DotnetProjectBuildResource>().ToArray();
        Assert.All(buildResources, buildResource => Assert.Equal(expectedIndividualRestore, buildResource.RestoreProjectsIndividually));
        var buildTargets = await Task.WhenAll(buildResources.Select(buildResource =>
            buildResource.GetBuildTargetPathAsync(NullLogger.Instance, TestContext.Current.CancellationToken)));
        Assert.Collection(
            buildResources,
            firstBuild =>
            {
                Assert.Equal([NormalizeProjectPath(firstPath)], firstBuild.ProjectPaths);
                Assert.True(File.Exists(Path.Combine(firstBuild.WorkingDirectory, "global.json")));
                Assert.EndsWith(".proj", buildTargets[0], StringComparison.Ordinal);
            },
            secondBuild =>
            {
                Assert.Equal([NormalizeProjectPath(secondPath)], secondBuild.ProjectPaths);
                Assert.Equal(Path.GetDirectoryName(secondPath), secondBuild.WorkingDirectory);
                Assert.EndsWith(".proj", buildTargets[1], StringComparison.Ordinal);
                AssertBuildDependency(secondBuild, traversalBuild: buildResources[0]);
            });
        AssertBuildDependency(first.Resource, buildResources[1]);
        AssertBuildDependency(second.Resource, buildResources[1]);
    }

    [Fact]
    public async Task SymlinkedProjectUsesPhysicalGlobalJsonRootForBuildGrouping()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var physicalRoot = Directory.CreateDirectory(Path.Combine(workspace.Path, "Physical"));
        var linkedProjectPath = CreateProject(physicalRoot.FullName, "Service", "Service.csproj");
        File.WriteAllText(Path.Combine(physicalRoot.FullName, "global.json"), """
            {
              "sdk": {
                "version": "1.2.3",
                "rollForward": "disable"
              }
            }
            """);
        var linkPath = Path.Combine(workspace.Path, "Alias");
        try
        {
            Directory.CreateSymbolicLink(linkPath, physicalRoot.FullName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Assert.Skip($"Cannot create symbolic links in this environment: {ex.Message}");
        }

        var aliasProjectPath = Path.Combine(linkPath, "Service", Path.GetFileName(linkedProjectPath));
        var otherProjectPath = CreateProject(workspace.Path, "Other", "Other.csproj");
        builder.AddDotnetProject("linked", aliasProjectPath, options => options.ExcludeLaunchProfile = true);
        builder.AddDotnetProject("other", otherProjectPath, options => options.ExcludeLaunchProfile = true);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var buildResources = builder.Resources.OfType<DotnetProjectBuildResource>().ToArray();
        Assert.Collection(
            buildResources,
            linkedBuild =>
            {
                Assert.Equal([NormalizeProjectPath(aliasProjectPath)], linkedBuild.ProjectPaths);
                Assert.True(File.Exists(Path.Combine(linkedBuild.WorkingDirectory, "global.json")));
            },
            otherBuild =>
            {
                Assert.Equal([NormalizeProjectPath(otherProjectPath)], otherBuild.ProjectPaths);
                Assert.Equal(Path.GetDirectoryName(otherProjectPath), otherBuild.WorkingDirectory);
            });
    }

    [Fact]
    public async Task TraversalBuildPassesCustomAppHostConfigurationDirectlyToProjects()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var projectPath = CreateProject(workspace.Path, "Service", "Service.csproj");
        var metadata = new DotnetProjectMetadata(projectPath, "DebugLocal", "service");
        var coordinator = DotnetProjectBuildCoordinator.Prepare(builder, metadata);
        var resource = new DotnetProjectResource("service", Path.GetDirectoryName(projectPath)!);
        var resourceBuilder = builder.AddResource(resource).WithAnnotation(metadata);
        DotnetProjectBuildCoordinator.Configure(resourceBuilder, coordinator);
        await using var app = builder.Build();

        await PublishBeforeStartAsync(builder, app);

        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        var args = await ArgumentEvaluator.GetArgumentListAsync(buildResource, app.Services);
        Assert.Equal("build", args[0]);
        Assert.EndsWith(".proj", Assert.IsType<string>(args[1]), StringComparison.Ordinal);
        List<string> expectedTail = ["--configuration", "DebugLocal"];
        AddExpectedBuildLog(builder, buildResource, expectedTail);
        Assert.Equal(expectedTail, args[2..]);
    }

    [Fact]
    public async Task MaterializedPrimaryBuildUsesConfigurationFromFirstActiveStep()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var removedProjectPath = CreateProject(workspace.Path, "Removed", "Removed.csproj");
        var removedMetadata = new DotnetProjectMetadata(removedProjectPath, "RemovedConfiguration", "removed");
        var coordinator = DotnetProjectBuildCoordinator.Prepare(builder, removedMetadata);
        var removedResource = new DotnetProjectResource("removed", Path.GetDirectoryName(removedProjectPath)!);
        var removedBuilder = builder.AddResource(removedResource).WithAnnotation(removedMetadata);
        DotnetProjectBuildCoordinator.Configure(removedBuilder, coordinator);

        var activeProjectPath = CreateProject(workspace.Path, "Active", "Active.csproj");
        var activeMetadata = new DotnetProjectMetadata(activeProjectPath, "ActiveConfiguration", "active");
        coordinator = DotnetProjectBuildCoordinator.Prepare(builder, activeMetadata);
        var activeResource = new DotnetProjectResource("active", Path.GetDirectoryName(activeProjectPath)!);
        var activeBuilder = builder.AddResource(activeResource).WithAnnotation(activeMetadata);
        DotnetProjectBuildCoordinator.Configure(activeBuilder, coordinator);
        builder.Resources.Remove(removedResource);
        await using var app = builder.Build();

        await PublishBeforeStartAsync(builder, app);

        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        var args = await ArgumentEvaluator.GetArgumentListAsync(buildResource, app.Services);
        List<string> expectedTail = ["--configuration", "ActiveConfiguration"];
        AddExpectedBuildLog(builder, buildResource, expectedTail);
        Assert.Equal(expectedTail, args[2..]);
    }

    [Fact]
    public async Task BuildEnvironmentAddedByLaterBeforeStartCallbackUsesDirectBuild()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var projectPath = CreateProject(workspace.Path, "Service", "Service.csproj");
        var project = builder.AddDotnetProject("service", projectPath, options => options.ExcludeLaunchProfile = true);
        builder.Eventing.Subscribe<BeforeStartEvent>((_, _) =>
        {
            project.WithBuildEnvironment("LATE_BUILD_FLAVOR", "custom");
            return Task.CompletedTask;
        });
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        Assert.Equal(
            projectPath,
            await buildResource.GetBuildTargetPathAsync(
                NullLogger.Instance,
                TestContext.Current.CancellationToken));
        var environment = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(
            buildResource,
            serviceProvider: app.Services);
        Assert.Equal("custom", environment["LATE_BUILD_FLAVOR"]);
    }

    [Fact]
    public async Task BuildEnvironmentAddedByBeforeStartPipelineStepUsesDirectBuild()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var projectPath = CreateProject(workspace.Path, "Service", "Service.csproj");
        var project = builder.AddDotnetProject("service", projectPath, options => options.ExcludeLaunchProfile = true);
        builder.Pipeline.AddStep(
            "add-build-environment",
            _ =>
            {
                project.WithBuildEnvironment("PIPELINE_BUILD_FLAVOR", "custom");
                return Task.CompletedTask;
            },
            requiredBy: WellKnownPipelineSteps.BeforeStart);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        Assert.Equal(
            projectPath,
            await buildResource.GetBuildTargetPathAsync(
                NullLogger.Instance,
                TestContext.Current.CancellationToken));
        var environment = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(
            buildResource,
            serviceProvider: app.Services);
        Assert.Equal("custom", environment["PIPELINE_BUILD_FLAVOR"]);
    }

    [Fact]
    public async Task BuildEnvironmentAddedByLifecycleHookUsesDirectBuild()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var projectPath = CreateProject(workspace.Path, "Service", "Service.csproj");
        var project = builder.AddDotnetProject("service", projectPath, options => options.ExcludeLaunchProfile = true);
#pragma warning disable CS0618 // Lifecycle hooks remain supported and must run before the build-plan pipeline step.
        builder.Services.AddSingleton<IDistributedApplicationLifecycleHook>(
            new CallbackLifecycleHook((_, _) =>
            {
                project.WithBuildEnvironment("LIFECYCLE_BUILD_FLAVOR", "custom");
                return Task.CompletedTask;
            }));
#pragma warning restore CS0618
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        Assert.Equal(
            projectPath,
            await buildResource.GetBuildTargetPathAsync(
                NullLogger.Instance,
                TestContext.Current.CancellationToken));
        var environment = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(
            buildResource,
            serviceProvider: app.Services);
        Assert.Equal("custom", environment["LIFECYCLE_BUILD_FLAVOR"]);
    }

    [Fact]
    public async Task DuplicateProjectWithProjectSpecificEnvironmentIsRejected()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var projectPath = CreateProject(workspace.Path, "Service", "Service.csproj");
        builder.AddDotnetProject("service", projectPath, options => options.ExcludeLaunchProfile = true);
        builder.AddDotnetProject("service-copy", projectPath, options => options.ExcludeLaunchProfile = true)
            .WithBuildEnvironment("BUILD_FLAVOR", "custom");
        await using var app = builder.Build();

        var firstException = await Assert.ThrowsAsync<DistributedApplicationException>(
            () => PublishBeforeStartAsync(builder, app));
        var secondException = await Assert.ThrowsAsync<DistributedApplicationException>(
            () => PublishBeforeStartAsync(builder, app));

        Assert.Equal(firstException.Message, secondException.Message);
        Assert.Contains("registered multiple times", firstException.Message, StringComparison.Ordinal);
        Assert.Contains("'service'", firstException.Message, StringComparison.Ordinal);
        Assert.Contains("'service-copy'", firstException.Message, StringComparison.Ordinal);
        Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
    }

    [Fact]
    public async Task BuildPlanAnalysisFailureDoesNotMutateMissingOrInactiveResources()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var projectPath = CreateProject(workspace.Path, "Service", "Service.csproj");
        var removedPath = CreateProject(workspace.Path, "Removed", "Removed.csproj");
        var missingPath = Path.Combine(workspace.Path, "Missing", "Missing.csproj");
        builder.AddDotnetProject("service", projectPath, options => options.ExcludeLaunchProfile = true);
        builder.AddDotnetProject("service-copy", projectPath, options => options.ExcludeLaunchProfile = true)
            .WithBuildEnvironment("BUILD_FLAVOR", "custom");
        var missing = builder.AddDotnetProject("missing", missingPath, options => options.ExcludeLaunchProfile = true);
        var removed = builder.AddDotnetProject("removed", removedPath, options => options.ExcludeLaunchProfile = true);
        var primaryBuildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        Assert.True(builder.Resources.Remove(removed.Resource));
        await using var app = builder.Build();

        await Assert.ThrowsAsync<DistributedApplicationException>(
            () => PublishBeforeStartAsync(builder, app));

        Assert.True(Assert.Single(missing.Resource.Annotations.OfType<DotnetProjectMetadata>()).SuppressBuild);
        AssertBuildDependency(missing.Resource, primaryBuildResource);
        AssertBuildDependency(removed.Resource, primaryBuildResource);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task PartiallyMaterializedBuildPlanIsRolledBackBeforeRetry(bool appWideBuildEnvironment, bool existingBuildEnvironment)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var firstPath = CreateProject(workspace.Path, "First", "First.csproj");
        var secondPath = CreateProject(workspace.Path, "Second", "Second.csproj");
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(firstPath)!, "global.json"), """
            {
              "sdk": {
                "version": "1.2.3",
                "rollForward": "disable"
              }
            }
            """);
        builder.AddDotnetProject("first", firstPath, options => options.ExcludeLaunchProfile = true);
        builder.AddDotnetProject("second", secondPath, options => options.ExcludeLaunchProfile = true);
        if (appWideBuildEnvironment)
        {
            builder.WithDotnetBuildEnvironment("BUILD_FLAVOR", "global");
        }

        IReadOnlyDictionary<string, string> originalBuildEnvironment = existingBuildEnvironment
            ? new Dictionary<string, string> { ["BUILD_FLAVOR"] = "previous", ["UNCHANGED"] = "preserved" }
            : new Dictionary<string, string>();
        var projectMetadata = builder.Resources.OfType<DotnetProjectResource>()
            .Select(resource => resource.GetProjectMetadata())
            .Cast<DotnetProjectMetadata>()
            .ToArray();
        foreach (var metadata in projectMetadata)
        {
            metadata.SetBuildEnvironment(originalBuildEnvironment);
        }

        builder.Configuration["Aspire:Dotnet:RestoreProjectsIndividually"] = "true";
        var conflictingResource = new ParameterResource(
            $"{DotnetProjectBuildCoordinator.BuildResourceName}-2",
            _ => "conflict");
        conflictingResource.Annotations.Add(NameValidationPolicyAnnotation.None);
        builder.AddResource(conflictingResource);
        var primaryBuildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        var originalProjectPaths = primaryBuildResource.ProjectPaths;
        var originalWorkingDirectory = primaryBuildResource.WorkingDirectory;
        await using var app = builder.Build();

        var firstException = await Assert.ThrowsAsync<DistributedApplicationException>(
            () => PublishBeforeStartAsync(builder, app));
        Assert.All(projectMetadata, metadata => Assert.Equal(originalBuildEnvironment, metadata.BuildEnvironment));
        var secondException = await Assert.ThrowsAsync<DistributedApplicationException>(
            () => PublishBeforeStartAsync(builder, app));
        Assert.All(projectMetadata, metadata => Assert.Equal(originalBuildEnvironment, metadata.BuildEnvironment));

        Assert.Equal(firstException.Message, secondException.Message);
        Assert.Equal(originalProjectPaths, primaryBuildResource.ProjectPaths);
        Assert.Equal(originalWorkingDirectory, primaryBuildResource.WorkingDirectory);
        Assert.False(primaryBuildResource.RestoreProjectsIndividually);
        var executableAnnotation = Assert.Single(primaryBuildResource.Annotations.OfType<ExecutableAnnotation>());
        Assert.Equal("dotnet", executableAnnotation.Command);
        Assert.Equal(originalWorkingDirectory, executableAnnotation.WorkingDirectory);
        Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        Assert.Null(Assert.Single(
            builder.Resources.OfType<DotnetProjectResource>(),
            resource => resource.Name == "first")
            .Annotations.OfType<DotnetProjectMetadata>().Single().BuildWorkingDirectory);
        Assert.Null(Assert.Single(
            builder.Resources.OfType<DotnetProjectResource>(),
            resource => resource.Name == "second")
            .Annotations.OfType<DotnetProjectMetadata>().Single().BuildWorkingDirectory);

        Assert.True(builder.Resources.Remove(conflictingResource));
        await PublishBeforeStartAsync(builder, app);
        Assert.All(builder.Resources.OfType<DotnetProjectBuildResource>(), resource => Assert.True(resource.RestoreProjectsIndividually));
        IReadOnlyDictionary<string, string> expectedBuildEnvironment = appWideBuildEnvironment
            ? new Dictionary<string, string> { ["BUILD_FLAVOR"] = "global" }
            : originalBuildEnvironment;
        Assert.All(projectMetadata, metadata => Assert.Equal(expectedBuildEnvironment, metadata.BuildEnvironment));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SymlinkedProjectPathsFollowFilesystemIdentity(bool addAliasFirst)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var projectPath = CreateProject(workspace.Path, "Service", "App.csproj");
        var linkDirectory = Path.Combine(workspace.Path, "ServiceAlias");

        try
        {
            Directory.CreateSymbolicLink(linkDirectory, Path.GetDirectoryName(projectPath)!);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Assert.Skip($"Cannot create symbolic links in this environment: {ex.Message}");
        }

        var aliasPath = Path.Combine(linkDirectory, Path.GetFileName(projectPath));
        var firstPath = addAliasFirst ? aliasPath : projectPath;
        var secondPath = addAliasFirst ? projectPath : aliasPath;
        var first = builder.AddDotnetProject("first", firstPath, options => options.ExcludeLaunchProfile = true);
        var second = builder.AddDotnetProject("second", secondPath, options => options.ExcludeLaunchProfile = true);
        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        using var buildResourceScope = buildResource;
        var coordinatedProjectPath = NormalizeProjectPath(firstPath);

        Assert.Equal([coordinatedProjectPath], buildResource.ProjectPaths);
        Assert.Equal(
            coordinatedProjectPath,
            Assert.Single(first.Resource.Annotations.OfType<DotnetProjectMetadata>()).ProjectPath);
        Assert.Equal(
            coordinatedProjectPath,
            Assert.Single(second.Resource.Annotations.OfType<DotnetProjectMetadata>()).ProjectPath);
        Assert.Equal(Path.GetDirectoryName(coordinatedProjectPath), first.Resource.WorkingDirectory);
        Assert.Equal(Path.GetDirectoryName(coordinatedProjectPath), second.Resource.WorkingDirectory);
        Assert.Equal(coordinatedProjectPath, (await ArgumentEvaluator.GetArgumentListAsync(first.Resource))[2]);
        Assert.Equal(coordinatedProjectPath, (await ArgumentEvaluator.GetArgumentListAsync(second.Resource))[2]);
    }

    [Fact]
    public async Task CanceledBuildProjectGenerationCanBeRetried()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var buildResource = new DotnetProjectBuildResource(
            DotnetProjectBuildCoordinator.BuildResourceName,
            workspace.Path,
            Path.Combine(workspace.Path, "obj", ".aspire", "build"),
            TimeProvider.System);
        buildResource.AddProject(CreateProject(workspace.Path, "Api", "Api.csproj"));
        using var canceledCts = new CancellationTokenSource();
        canceledCts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => buildResource.WriteBuildProjectAsync(NullLogger.Instance, canceledCts.Token));

        var buildProjectPath = await buildResource.WriteBuildProjectAsync(NullLogger.Instance, TestContext.Current.CancellationToken);
        Assert.True(File.Exists(buildProjectPath));
    }

    [Theory]
    [InlineData(nameof(KnownResourceStates.Running), null, false)]
    [InlineData(ExecutableState.Unknown, null, false)]
    [InlineData(nameof(KnownResourceStates.Finished), null, true)]
    [InlineData(nameof(KnownResourceStates.Exited), null, true)]
    [InlineData(ExecutableState.Terminated, null, true)]
    [InlineData(ExecutableState.Terminated, 0, true)]
    [InlineData(nameof(KnownResourceStates.Finished), -1, true)]
    [InlineData(nameof(KnownResourceStates.Finished), 0, true)]
    [InlineData(nameof(KnownResourceStates.Finished), 1, true)]
    [InlineData(nameof(KnownResourceStates.FailedToStart), null, true)]
    public void BuildCompletionRecognizesTerminalSnapshots(string state, int? exitCode, bool expected)
    {
        var snapshot = new CustomResourceSnapshot
        {
            ResourceType = "Executable",
            State = state,
            ExitCode = exitCode,
            Properties = []
        };

        Assert.Equal(expected, DotnetProjectBuildCoordinator.IsSettledBuildSnapshot(snapshot));
    }

    [Theory]
    [InlineData(false, false, ".csproj", ".csproj")]
    [InlineData(true, false, ".csproj", ".csproj")]
    [InlineData(false, true, ".csproj", ".csproj")]
    [InlineData(true, true, ".csproj", ".csproj")]
    [InlineData(false, false, ".fsproj", ".vbproj")]
    [InlineData(true, true, ".fsproj", ".vbproj")]
    [InlineData(false, false, ".vbproj", ".csproj")]
    [InlineData(true, true, ".vbproj", ".csproj")]
    [RequiresTools(["dotnet"])]
    public async Task SharedProjectGraphBuildsOnceBeforeServicesRun(
        bool restoreProjectsIndividually,
        bool useStaticGraphEvaluation,
        string extension,
        string workerExtension)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var sharedProject = CreateSharedProject(workspace.Path);
        var apiProject = CreateConsoleProject(workspace.Path, "Api", sharedProject, extension);
        var workerProject = CreateConsoleProject(workspace.Path, "Worker", sharedProject, workerExtension);
        var escapedDirectory = Path.Combine(workspace.Path, "Api's Project 100% (test)");
        Directory.Move(Path.GetDirectoryName(apiProject)!, escapedDirectory);
        apiProject = Path.Combine(escapedDirectory, Path.GetFileName(apiProject));
        var apiSentinel = Path.Combine(workspace.Path, "api-ran.txt");
        var workerSentinel = Path.Combine(workspace.Path, "worker-ran.txt");

        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper).WithResourceCleanUp(true);
        builder.Configuration["Aspire:Dotnet:RestoreProjectsIndividually"] = restoreProjectsIndividually.ToString();
        builder.AddDotnetProject("api", apiProject, options => options.ExcludeLaunchProfile = true)
            .WithArgs(apiSentinel);
        builder.AddDotnetProject("worker", workerProject, options => options.ExcludeLaunchProfile = true)
            .WithArgs(workerSentinel);
        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        builder.CreateResourceBuilder(buildResource)
            .WithEnvironment("RestoreUseStaticGraphEvaluation", useStaticGraphEvaluation.ToString());

        await using var app = builder.Build();

        using (var startCts = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan))
        {
            await app.StartAsync(startCts.Token);
        }

        using (var completionCts = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan))
        {
            await Task.WhenAll(
                app.ResourceNotifications.WaitForResourceAsync("api", KnownResourceStates.Finished, completionCts.Token),
                app.ResourceNotifications.WaitForResourceAsync("worker", KnownResourceStates.Finished, completionCts.Token));
        }

        using (var stopCts = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan))
        {
            await app.StopAsync(stopCts.Token);
        }

        Assert.Equal("shared", File.ReadAllText(apiSentinel));
        Assert.Equal("shared", File.ReadAllText(workerSentinel));
        Assert.Single(File.ReadAllLines(GetBuildCountPath(sharedProject)));
        Assert.Single(File.ReadAllLines(GetBuildCountPath(apiProject)));
        Assert.Single(File.ReadAllLines(GetBuildCountPath(workerProject)));
        foreach (var project in new[] { apiProject, workerProject })
        {
            var restoreCountPath = Path.Combine(Path.GetDirectoryName(project)!, "restore-count.txt");
            Assert.Equal(restoreProjectsIndividually || useStaticGraphEvaluation, File.Exists(restoreCountPath));
            if (restoreProjectsIndividually || useStaticGraphEvaluation)
            {
                Assert.Equal(["restore"], File.ReadAllLines(restoreCountPath));
            }
        }
    }

    [Fact]
    [RequiresTools(["dotnet"])]
    public async Task ReplicasShareOneCoordinatedBuildAndLaunchDistinctProcesses()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var sharedProject = CreateSharedProject(workspace.Path);
        var projectPath = CreateConsoleProject(workspace.Path, "Api", sharedProject);
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(projectPath)!, "Program.cs"), """
            using Shared;

            File.WriteAllText(
                Path.Combine(args[0], $"{Environment.ProcessId}.txt"),
                SharedValue.Value);
            """);
        var sentinels = Directory.CreateDirectory(Path.Combine(workspace.Path, "instances")).FullName;
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper).WithResourceCleanUp(true);
        var resource = builder.AddDotnetProject("api", projectPath, options => options.ExcludeLaunchProfile = true)
            .WithReplicas(2)
            .WithArgs(sentinels);
        await using var app = builder.Build();

        using (var startCts = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan))
        {
            await app.StartAsync(startCts.Token);
        }

        var instances = resource.Resource.GetResolvedResourceNames();
        Assert.Equal(2, instances.Length);
        using (var completionCts = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan))
        {
            var completedResources = await Task.WhenAll(instances.Select(name =>
                app.ResourceNotifications.WaitForResourceAsync(
                    resource.Resource.Name,
                    resourceEvent => resourceEvent.ResourceId == name && resourceEvent.Snapshot.State?.Text == KnownResourceStates.Finished,
                    completionCts.Token)));
            foreach (var completedResource in completedResources)
            {
                var properties = completedResource.Snapshot.Properties;
                Assert.Equal("Project", completedResource.Snapshot.ResourceType);
                Assert.Equal(
                    resource.Resource.GetProjectMetadata().ProjectPath,
                    Assert.Single(properties, property => property.Name == "project.path").Value);
                Assert.Equal("direct", Assert.Single(properties, property => property.Name == "project.launchCommand").Value);
                Assert.Equal(
                    KnownLaunchConfigurationTypes.ProjectWithExternalBuild,
                    Assert.Single(properties, property => property.Name == "resource.launchConfigurationType").Value);
                var processId = Assert.IsType<int>(Assert.Single(properties, property => property.Name == "executable.pid").Value);
                Assert.True(File.Exists(Path.Combine(sentinels, $"{processId}.txt")));
            }
        }

        using (var stopCts = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan))
        {
            await app.StopAsync(stopCts.Token);
        }

        var files = Directory.GetFiles(sentinels, "*.txt");
        Assert.Equal(2, files.Length);
        Assert.All(files, path => Assert.Equal("shared", File.ReadAllText(path)));
        Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        Assert.Single(File.ReadAllLines(GetBuildCountPath(sharedProject)));
        Assert.Single(File.ReadAllLines(GetBuildCountPath(projectPath)));
    }

    [Fact]
    [RequiresTools(["dotnet"])]
    public async Task FailedCoordinatedBuildPreventsEveryReplicaFromStarting()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var projectPath = CreateBrokenProject(workspace.Path, "REPLICAS_BUILD_FAILED");
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper).WithResourceCleanUp(true);
        var resource = builder.AddDotnetProject("api", projectPath, options => options.ExcludeLaunchProfile = true)
            .WithReplicas(2);
        await using var app = builder.Build();

        using (var startCts = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan))
        {
            await app.StartAsync(startCts.Token);
        }

        var instances = resource.Resource.GetResolvedResourceNames();
        Assert.Equal(2, instances.Length);
        using (var failureCts = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan))
        {
            await Task.WhenAll(instances.Select(name =>
                app.ResourceNotifications.WaitForResourceAsync(
                    resource.Resource.Name,
                    resourceEvent => resourceEvent.ResourceId == name && resourceEvent.Snapshot.State?.Text == KnownResourceStates.FailedToStart,
                    failureCts.Token)));
        }

        Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        using var stopCts = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan);
        await app.StopAsync(stopCts.Token);
    }

    [Fact]
    [RequiresTools(["dotnet"])]
    public async Task MultipleBuildGroupsRunSeriallyBeforeServicesStart()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var firstProject = CreateSentinelProject(workspace.Path, "First", """
            <Target Name="RecordFirstBuild" BeforeTargets="CoreCompile">
              <WriteLinesToFile File="$(MSBuildProjectDirectory)/first-built.txt" Lines="built" Overwrite="true" />
            </Target>
            """);
        var secondProject = CreateSentinelProject(workspace.Path, "Second", """
            <Target Name="ValidateBuildOrder" BeforeTargets="CoreCompile">
              <Error Condition="!Exists('$(MSBuildProjectDirectory)/../First/first-built.txt')" Text="The first build group has not completed." />
              <Error Condition="'$(BUILD_FLAVOR)' != 'custom'" Text="The direct build environment was not applied." />
              <Error Condition="'$(MSBUILDNODEHANDSHAKESALT)' != 'configured'" Text="The configured build property was changed." />
              <WriteLinesToFile File="$(MSBuildProjectDirectory)/handshake-salt.txt" Lines="$([System.Environment]::GetEnvironmentVariable('MSBUILDNODEHANDSHAKESALT'))" Overwrite="true" />
            </Target>
            """);
        var firstSentinel = Path.Combine(workspace.Path, "first-ran.txt");
        var secondSentinel = Path.Combine(workspace.Path, "second-ran.txt");

        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper).WithResourceCleanUp(true);
        builder.AddDotnetProject("first", firstProject, options => options.ExcludeLaunchProfile = true)
            .WithArgs(firstSentinel);
        builder.AddDotnetProject("second", secondProject, options => options.ExcludeLaunchProfile = true)
            .WithBuildEnvironment("BUILD_FLAVOR", "custom")
            .WithBuildEnvironment(MsBuildNodeReuseIsolation.HandshakeSaltEnvironmentVariable, "configured")
            .WithArgs(secondSentinel);
        await using var app = builder.Build();

        using (var startCts = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan))
        {
            await app.StartAsync(startCts.Token);
        }

        using (var completionCts = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan))
        {
            var secondBuildEvent = await app.ResourceNotifications.WaitForResourceAsync(
                $"{DotnetProjectBuildCoordinator.BuildResourceName}-2",
                resourceEvent => DotnetProjectBuildCoordinator.IsSettledBuildSnapshot(resourceEvent.Snapshot),
                completionCts.Token);
            await Task.WhenAll(
                app.ResourceNotifications.WaitForResourceAsync("first", KnownResourceStates.Finished, completionCts.Token),
                app.ResourceNotifications.WaitForResourceAsync("second", KnownResourceStates.Finished, completionCts.Token));

            Assert.Equal(0, secondBuildEvent.Snapshot.ExitCode);
        }

        Assert.Equal(2, builder.Resources.OfType<DotnetProjectBuildResource>().Count());
        Assert.Equal("started", File.ReadAllText(firstSentinel));
        Assert.Equal("started", File.ReadAllText(secondSentinel));

        var executables = await app.Services.GetRequiredService<IKubernetesService>()
            .ListAsync<Executable>(cancellationToken: TestContext.Current.CancellationToken);
        var traversal = Assert.Single(executables, executable => executable.AppModelResourceName == DotnetProjectBuildCoordinator.BuildResourceName);
        var direct = Assert.Single(executables, executable => executable.AppModelResourceName == $"{DotnetProjectBuildCoordinator.BuildResourceName}-2");
        var saltName = MsBuildNodeReuseIsolation.HandshakeSaltEnvironmentVariable;
        var directSalt = Assert.Single(direct.Spec.Env!, variable => variable.Name == saltName).Value!;
        Assert.Equal(directSalt, File.ReadAllText(Path.Combine(Path.GetDirectoryName(secondProject)!, "handshake-salt.txt")).TrimEnd('\r', '\n'));
        if (OperatingSystem.IsWindows())
        {
            var traversalSalt = Assert.Single(traversal.Spec.Env!, variable => variable.Name == saltName).Value!;
            Assert.StartsWith("configured:", directSalt, StringComparison.Ordinal);
            Assert.EndsWith(directSalt["configured".Length..], traversalSalt, StringComparison.Ordinal);
        }
        else
        {
            Assert.Equal("configured", directSalt);
        }

        using var stopCts = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan);
        await app.StopAsync(stopCts.Token);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [RequiresTools(["dotnet"])]
    public async Task HandshakeSaltIsolationDoesNotChangeEvaluatedLaunchTargetPath(bool projectAssignsSalt)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        // The output path depends on the evaluated salt property. The build and the TargetPath query must evaluate it
        // to the same value, whether it comes from the environment (where the build sees the composed per-run salt) or
        // from the project itself. Otherwise the build writes to a different directory than the one the query
        // reports, and the launched project fails to start.
        var saltAssignment = projectAssignsSalt
            ? "<MSBUILDNODEHANDSHAKESALT>assigned-by-project</MSBUILDNODEHANDSHAKESALT>"
            : string.Empty;
        var project = CreateSentinelProject(workspace.Path, "Worker", $$"""
            <PropertyGroup>
              {{saltAssignment}}
              <OutputPath>bin/salt-length-$(MSBUILDNODEHANDSHAKESALT.Length)/</OutputPath>
            </PropertyGroup>
            """);
        var sentinel = Path.Combine(workspace.Path, "worker-ran.txt");

        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper).WithResourceCleanUp(true);
        builder.AddDotnetProject("worker", project, options => options.ExcludeLaunchProfile = true)
            .WithArgs(sentinel);
        await using var app = builder.Build();

        using (var startCts = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan))
        {
            await app.StartAsync(startCts.Token);
        }

        string workerState;
        using (var completionCts = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan))
        {
            workerState = await app.ResourceNotifications.WaitForResourceAsync(
                "worker",
                [KnownResourceStates.FailedToStart, KnownResourceStates.Exited, KnownResourceStates.Finished],
                completionCts.Token);
        }

        Assert.Equal(KnownResourceStates.Finished, workerState);
        Assert.Equal("started", File.ReadAllText(sentinel));

        using var stopCts = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan);
        await app.StopAsync(stopCts.Token);
    }

    [Fact]
    [RequiresTools(["dotnet"])]
    public async Task FailedFirstBuildGroupPreventsLaterGroupAndServicesFromStarting()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var brokenProject = CreateBrokenProject(workspace.Path, "FIRST_BUILD_FAILED");
        var secondBuildMarker = Path.Combine(workspace.Path, "second-built.txt");
        var secondProject = CreateSentinelProject(workspace.Path, "Second", $$"""
            <Target Name="RecordSecondBuild" BeforeTargets="CoreCompile">
              <WriteLinesToFile File="{{secondBuildMarker}}" Lines="built" Overwrite="true" />
            </Target>
            """);
        var secondSentinel = Path.Combine(workspace.Path, "second-ran.txt");

        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper).WithResourceCleanUp(true);
        builder.AddDotnetProject("broken", brokenProject, options => options.ExcludeLaunchProfile = true);
        builder.AddDotnetProject("second", secondProject, options => options.ExcludeLaunchProfile = true)
            .WithBuildEnvironment("BUILD_FLAVOR", "custom")
            .WithArgs(secondSentinel);
        await using var app = builder.Build();

        using (var startCts = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan))
        {
            await app.StartAsync(startCts.Token);
        }

        using (var failureCts = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan))
        {
            var firstBuildEvent = await app.ResourceNotifications.WaitForResourceAsync(
                DotnetProjectBuildCoordinator.BuildResourceName,
                resourceEvent => DotnetProjectBuildCoordinator.IsSettledBuildSnapshot(resourceEvent.Snapshot),
                failureCts.Token);
            var secondBuildEvent = await app.ResourceNotifications.WaitForResourceAsync(
                $"{DotnetProjectBuildCoordinator.BuildResourceName}-2",
                resourceEvent => DotnetProjectBuildCoordinator.IsSettledBuildSnapshot(resourceEvent.Snapshot),
                failureCts.Token);
            await app.ResourceNotifications.WaitForResourceAsync(
                "second",
                KnownResourceStates.FailedToStart,
                failureCts.Token);

            Assert.Equal(KnownResourceStates.Finished, firstBuildEvent.Snapshot.State?.Text);
            Assert.NotEqual(0, Assert.IsType<int>(firstBuildEvent.Snapshot.ExitCode));
            Assert.Equal(KnownResourceStates.FailedToStart, secondBuildEvent.Snapshot.State?.Text);
        }

        Assert.False(File.Exists(secondBuildMarker));
        Assert.False(File.Exists(secondSentinel));

        using var stopCts = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan);
        await app.StopAsync(stopCts.Token);
    }

    [Fact]
    [RequiresTools(["dotnet"])]
    public async Task MissingProjectFailsWithoutBlockingValidSibling()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var validProject = CreateProjectFile(workspace.Path, "Valid", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net10.0</TargetFramework>
              </PropertyGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(validProject)!, "Program.cs"), """
            System.IO.File.WriteAllText(args[0], "started");
            """);
        var sentinelPath = Path.Combine(workspace.Path, "valid-ran.txt");
        var missingProject = Path.Combine(workspace.Path, "Missing", "Missing.csproj");

        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper).WithResourceCleanUp(true);
        builder.AddDotnetProject("valid", validProject, options => options.ExcludeLaunchProfile = true)
            .WithArgs(sentinelPath);
        var missing = builder.AddDotnetProject("missing", missingProject, options => options.ExcludeLaunchProfile = true);
        await using var app = builder.Build();

        using (var startCts = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan))
        {
            await app.StartAsync(startCts.Token);
        }

        using (var completionCts = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan))
        {
            await Task.WhenAll(
                app.ResourceNotifications.WaitForResourceAsync("valid", KnownResourceStates.Finished, completionCts.Token),
                app.ResourceNotifications.WaitForResourceAsync("missing", KnownResourceStates.FailedToStart, completionCts.Token));
        }

        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        Assert.Equal([NormalizeProjectPath(validProject)], buildResource.ProjectPaths);
        Assert.False(missing.Resource.Annotations.OfType<DotnetProjectMetadata>().Single().SuppressBuild);
        Assert.DoesNotContain(
            missing.Resource.Annotations.OfType<SupportsDebuggingAnnotation>(),
            annotation => annotation.LaunchConfigurationType == KnownLaunchConfigurationTypes.ProjectWithExternalBuild);
        Assert.Equal("started", File.ReadAllText(sentinelPath));

        using var stopCts = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan);
        await app.StopAsync(stopCts.Token);
    }

    [Theory]
    [InlineData("csproj", "--project")]
    [InlineData("fsproj", "--project")]
    [InlineData("vbproj", "--project")]
    [InlineData("cs", "--file")]
    public async Task MissingPathInExternalBuildDebugSessionUsesProcessFallback(
        string extension,
        string pathOption)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        builder.Configuration["DEBUG_SESSION_PORT"] = "localhost:12345";
        builder.Configuration[KnownConfigNames.DebugSessionInfo] = JsonSerializer.Serialize(new RunSessionInfo
        {
            ProtocolsSupported = ["test"],
            SupportedLaunchConfigurations = [KnownLaunchConfigurationTypes.ProjectWithExternalBuild]
        });
        var missingPath = Path.Combine(workspace.Path, "Missing", $"Missing.{extension}");
        var missing = builder.AddDotnetProject(
            "missing",
            missingPath,
            options => options.ExcludeLaunchProfile = true);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        Assert.Empty(builder.Resources.OfType<DotnetProjectBuildResource>());
        Assert.False(Assert.Single(missing.Resource.Annotations.OfType<DotnetProjectMetadata>()).SuppressBuild);
        Assert.DoesNotContain(
            missing.Resource.Annotations.OfType<SupportsDebuggingAnnotation>(),
            annotation => annotation.LaunchConfigurationType == KnownLaunchConfigurationTypes.ProjectWithExternalBuild);
        Assert.False(missing.Resource.SupportsDebugging(builder.Configuration, out _));
        var args = await ArgumentEvaluator.GetArgumentListAsync(missing.Resource, app.Services);
        Assert.Equal(["run", pathOption, missingPath], args.Take(3));
        Assert.DoesNotContain("--no-build", args);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [RequiresTools(["dotnet"])]
    public async Task AppWideBuildEnvironmentBuildsAndLaunchesEveryTraversalProject(
        bool restoreProjectsIndividually,
        bool useStaticGraphEvaluation)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var projectPaths = new[] { "Api", "Worker" }.Select(name => CreateProjectFile(workspace.Path, name, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net10.0</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
                <UseAppHost>false</UseAppHost>
                <BUILD_FLAVOR>project-default</BUILD_FLAVOR>
                <OutputPath Condition="'$(BUILD_FLAVOR)' == 'custom&#x2003;flavor;value%'">bin/custom/</OutputPath>
                <OutputPath Condition="'$(RUNTIME_ONLY)' != ''">bin/wrong/</OutputPath>
              </PropertyGroup>
              <Target Name="ValidateBuildEnvironment" BeforeTargets="CoreCompile">
                <Error Condition="'$(BUILD_FLAVOR)' != 'custom&#x2003;flavor;value%'" Text="The app-wide property did not reach this traversal project." />
                <Error Condition="'$(Configuration)' != 'Release'" Text="The app-wide build configuration was not applied." />
                <WriteLinesToFile File="$(MSBuildProjectDirectory)/build-count.txt" Lines="build" Overwrite="false" />
              </Target>
              <Target Name="CustomizeRunCommand" AfterTargets="ComputeRunArguments">
                <PropertyGroup>
                  <RunCommand>&quot;dotnet&quot;</RunCommand>
                  <RunArguments>exec &quot;$(TargetPath)&quot;</RunArguments>
                  <RunWorkingDirectory></RunWorkingDirectory>
                </PropertyGroup>
              </Target>
            </Project>
            """)).ToArray();
        foreach (var projectPath in projectPaths)
        {
            WriteProgram(projectPath, "started");
        }

        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper).WithResourceCleanUp(true);
        builder.WithDotnetBuildEnvironment("BUILD_FLAVOR", "custom\u2003flavor;value%");
        builder.WithDotnetBuildEnvironment("Configuration", "Release");
        builder.WithDotnetBuildEnvironment("RestoreUseStaticGraphEvaluation", useStaticGraphEvaluation.ToString());
        builder.Configuration["Aspire:Dotnet:RestoreProjectsIndividually"] = restoreProjectsIndividually.ToString();
        var projects = projectPaths.Select(path => builder.AddDotnetProject(
            Path.GetFileNameWithoutExtension(path).ToLowerInvariant(),
            path,
            options => options.ExcludeLaunchProfile = true)
            .WithEnvironment("RUNTIME_ONLY", "runtime")
            .WithEnvironment("SENTINEL_PATH", path + ".started")).ToArray();
        await using var app = builder.Build();

        using (var startCts = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan))
        {
            await app.StartAsync(startCts.Token);
        }

        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        Assert.Equal(projectPaths.Select(NormalizeProjectPath), buildResource.ProjectPaths);
        await AsyncTestHelpers.AssertIsTrueRetryAsync(
            () => projectPaths.All(path => MarkerHasValue(path + ".started", "started")),
            "Both traversal projects should launch from their app-wide configured output.",
            retries: 20);
        foreach (var project in projects)
        {
            var projectPath = project.Resource.GetProjectMetadata().ProjectPath;
            var expectedTargetPath = Path.Combine(
                Path.GetDirectoryName(projectPath)!, "bin", "custom", "net10.0",
                Path.GetFileNameWithoutExtension(projectPath) + ".dll");
            Assert.True(File.Exists(expectedTargetPath));
            Assert.Equal(["exec", expectedTargetPath], await ArgumentEvaluator.GetArgumentListAsync(project.Resource, app.Services));
            Assert.Equal(expectedTargetPath, project.Resource.GetProjectMetadata().BuildTarget?.TargetPath);
            Assert.Equal(["build"], File.ReadAllLines(GetBuildCountPath(projectPath)));

            WriteProgram(projectPath, "rebuilt");
            var result = await app.ResourceCommands.ExecuteCommandAsync(
                project.Resource,
                KnownResourceCommands.RebuildCommand,
                TestContext.Current.CancellationToken);
            Assert.True(result.Success);
            await AsyncTestHelpers.AssertIsTrueRetryAsync(
                () => MarkerHasValue(projectPath + ".started", "rebuilt"),
                "Each rebuilt traversal project should restart using the same app-wide settings.",
                retries: 20);
            Assert.Equal(["build", "build"], File.ReadAllLines(GetBuildCountPath(projectPath)));
        }

        using var stopCts = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan);
        await app.StopAsync(stopCts.Token);

        static void WriteProgram(string projectPath, string marker)
        {
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(projectPath)!, "Program.cs"), $$"""
                if (Environment.GetEnvironmentVariable("BUILD_FLAVOR") is not null)
                {
                    throw new InvalidOperationException("App-wide build-only environment leaked into the launched process.");
                }

                File.WriteAllText(Environment.GetEnvironmentVariable("SENTINEL_PATH")!, "{{marker}}");
                Thread.Sleep(Timeout.Infinite);
                """);
        }
    }

    [Theory]
    [InlineData(".csproj")]
    [InlineData(".fsproj")]
    [InlineData(".vbproj")]
    [RequiresTools(["dotnet"])]
    public async Task BuildEnvironmentIsAppliedToContextSpecificBuild(string extension)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var projectPath = CreateProjectFile(workspace.Path, "EnvironmentBuild", $$"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net10.0</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
                <UseAppHost>false</UseAppHost>
                <BUILD_FLAVOR>project-default</BUILD_FLAVOR>
                <OutputPath Condition="'$(BUILD_FLAVOR)' == 'custom&#x2003;flavor;value%'">bin/custom/</OutputPath>
                <OutputPath Condition="'$(RUNTIME_ONLY)' != ''">bin/wrong/</OutputPath>
              </PropertyGroup>
              {{DotnetProjectTestHelpers.GetCompileItems(extension)}}
              <Target Name="ValidateBuildEnvironment" BeforeTargets="CoreCompile">
                <Error Condition="'$(BUILD_FLAVOR)' != 'custom&#x2003;flavor;value%'" Text="BUILD_FLAVOR was not applied to the project build." />
                <Error Condition="'$(Configuration)' != 'Release'" Text="The build configuration was not applied as a global property." />
                <WriteLinesToFile File="$(MSBuildProjectDirectory)/build-count.txt" Lines="build" Overwrite="false" />
              </Target>
              <Target Name="CustomizeRunCommand" AfterTargets="ComputeRunArguments">
                <PropertyGroup>
                  <RunCommand>&quot;dotnet&quot;</RunCommand>
                  <RunArguments>exec &quot;$(TargetPath)&quot;</RunArguments>
                  <RunWorkingDirectory></RunWorkingDirectory>
                </PropertyGroup>
              </Target>
            </Project>
            """, extension);
        var sentinelPath = Path.Combine(workspace.Path, "environment-build-ran.txt");
        // Rebuild restarts running replicas, so keep each service alive after writing its marker.
        WriteProgram("started");

        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper).WithResourceCleanUp(true);
        var project = builder.AddDotnetProject("environment-build", projectPath, options => options.ExcludeLaunchProfile = true)
            .WithBuildEnvironment("BUILD_FLAVOR", "custom\u2003flavor;value%")
            .WithBuildEnvironment("Configuration", "Release")
            .WithEnvironment("RUNTIME_ONLY", "runtime")
            .WithEnvironment("SENTINEL_PATH", sentinelPath);
        await using var app = builder.Build();

        using (var startCts = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan))
        {
            await app.StartAsync(startCts.Token);
        }

        await AsyncTestHelpers.AssertIsTrueRetryAsync(
            () => MarkerHasValue(sentinelPath, "started"),
            "The SDK project should start from the configured build output.",
            retries: 20);
        var expectedTargetPath = Path.Combine(Path.GetDirectoryName(projectPath)!, "bin", "custom", "net10.0", "EnvironmentBuild.dll");
        Assert.True(File.Exists(expectedTargetPath));
        Assert.Equal(["exec", expectedTargetPath], await ArgumentEvaluator.GetArgumentListAsync(project.Resource, app.Services));
        var metadata = project.Resource.GetProjectMetadata();
        Assert.False(metadata.IsFileBasedApp);
        Assert.True(metadata.SuppressBuild);
        Assert.Equal("Release", metadata.BuildEnvironment["Configuration"]);
        Assert.Equal(Path.GetDirectoryName(projectPath), metadata.BuildWorkingDirectory);
        var buildTarget = metadata.BuildTarget;
        Assert.NotNull(buildTarget);
        Assert.Equal(expectedTargetPath, buildTarget.TargetPath);
        Assert.False(buildTarget.UseAppHost);
        Assert.Single(File.ReadAllLines(GetBuildCountPath(projectPath)));

        WriteProgram("rebuilt");
        var rebuildResult = await app.ResourceCommands.ExecuteCommandAsync(
            project.Resource,
            KnownResourceCommands.RebuildCommand,
            TestContext.Current.CancellationToken);
        Assert.True(rebuildResult.Success);
        await AsyncTestHelpers.AssertIsTrueRetryAsync(
            () => MarkerHasValue(sentinelPath, "rebuilt"),
            "The rebuilt SDK project should restart from the edited source.",
            retries: 20);
        Assert.Equal(["build", "build"], File.ReadAllLines(GetBuildCountPath(projectPath)));

        using var stopCts = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan);
        await app.StopAsync(stopCts.Token);

        void WriteProgram(string marker)
        {
            DotnetProjectTestHelpers.WriteProgram(
                projectPath,
                $$"""
                if (Environment.GetEnvironmentVariable("BUILD_FLAVOR") is not null)
                {
                    throw new InvalidOperationException("Build-only environment leaked into the launched process.");
                }

                File.WriteAllText(Environment.GetEnvironmentVariable("SENTINEL_PATH")!, "{{marker}}");
                Thread.Sleep(Timeout.Infinite);
                """,
                $$"""
                open System
                open System.IO

                [<EntryPoint>]
                let main _ =
                    if not (isNull (Environment.GetEnvironmentVariable("BUILD_FLAVOR"))) then
                        failwith "Build-only environment leaked into the launched process."
                    File.WriteAllText(Environment.GetEnvironmentVariable("SENTINEL_PATH"), "{{marker}}")
                    System.Threading.Thread.Sleep(System.Threading.Timeout.Infinite)
                    0
                """,
                $$"""
                Module Program
                    Sub Main()
                        If System.Environment.GetEnvironmentVariable("BUILD_FLAVOR") IsNot Nothing Then
                            Throw New System.InvalidOperationException("Build-only environment leaked into the launched process.")
                        End If
                        System.IO.File.WriteAllText(System.Environment.GetEnvironmentVariable("SENTINEL_PATH"), "{{marker}}")
                        System.Threading.Thread.Sleep(System.Threading.Timeout.Infinite)
                    End Sub
                End Module
                """);
        }
    }

    [Fact]
    [RequiresTools(["dotnet"])]
    public async Task PersistentExplicitStartResolvesRunPropertiesAfterCoordinatedBuild()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var projectPath = CreateProjectWithBuildProducedRunPropertiesSentinel(workspace.Path);
        var sentinelPath = Path.Combine(Path.GetDirectoryName(projectPath)!, "build-sentinel.txt");
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper).WithResourceCleanUp(true);
        var project = builder.AddDotnetProject("persistent-project", projectPath, options => options.ExcludeLaunchProfile = true)
            .WithPersistentLifetime()
            .WithExplicitStart();
        var metadata = Assert.Single(project.Resource.Annotations.OfType<DotnetProjectMetadata>());
        var resolverCallCount = 0;
        metadata.RunPropertiesResolver = (_, _, _, _, _, _, _) =>
        {
            Interlocked.Increment(ref resolverCallCount);
            Assert.True(File.Exists(sentinelPath));
            return Task.FromResult(new DotnetProjectRunProperties(
                "dotnet",
                "exec PersistentProject.dll",
                WorkingDirectory: null,
                Path.Combine(Path.GetDirectoryName(projectPath)!, "PersistentProject.dll"),
                UseAppHost: false));
        };
        await using var app = builder.Build();
        await PublishBeforeStartAsync(builder, app);

        using var startCts = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan);
        var executionContext = new DistributedApplicationExecutionContext(
            new DistributedApplicationExecutionContextOptions(DistributedApplicationOperation.Run)
            {
                Services = app.Services,
            });
        var callbackContext = new CommandLineArgsCallbackContext([], project.Resource, startCts.Token)
        {
            ExecutionContext = executionContext,
            Logger = NullLogger.Instance,
        };
        var launchTool = Assert.Single(project.Resource.Annotations.OfType<LaunchToolArgsCallbackAnnotation>());
        var resolutionTask = launchTool.AsCallbackAnnotation().EvaluateOnceAsync(callbackContext);

        Assert.False(resolutionTask.IsCompleted);
        Assert.Equal(0, Volatile.Read(ref resolverCallCount));

        await app.StartAsync(startCts.Token);
        _ = await resolutionTask;

        Assert.Equal(1, Volatile.Read(ref resolverCallCount));
        Assert.True(File.Exists(sentinelPath));
        Assert.True(app.ResourceNotifications.TryGetCurrentState("persistent-project", out var projectEvent));
        Assert.Equal(KnownResourceStates.NotStarted, projectEvent.Snapshot.State?.Text);

        using (var stopCts = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan))
        {
            await app.StopAsync(stopCts.Token);
        }
    }

    [Fact]
    public async Task BuildCompletionCapabilityWaitsBeforeMaterializationForFinalBuild()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var projectPath = CreateProject(workspace.Path, "Api", "Api.csproj");
        var filePath = Path.Combine(workspace.Path, "worker.cs");
        File.WriteAllText(filePath, "System.Console.WriteLine(\"Started\");");
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path, outputHelper);
        var project = builder.AddDotnetProject("api", projectPath, options => options.ExcludeLaunchProfile = true);
        builder.AddDotnetProject("worker", filePath, options => options.ExcludeLaunchProfile = true);
        await using var app = builder.Build();
        var completion = Assert.Single(project.Resource.Annotations.OfType<DotnetProgramBuildCompletionAnnotation>());

        var wait = completion.Callback(app.Services, TestContext.Current.CancellationToken);
        Assert.False(wait.IsCompleted);
        await PublishBeforeStartAsync(builder, app);
        var builds = builder.Resources.OfType<DotnetProjectBuildResource>().ToArray();
        Assert.Equal(2, builds.Length);
        await app.ResourceNotifications.PublishUpdateAsync(builds[0], snapshot => snapshot with
        {
            State = KnownResourceStates.Finished,
            ExitCode = 1
        });
        await app.ResourceNotifications.PublishUpdateAsync(builds[1], snapshot => snapshot with
        {
            State = KnownResourceStates.Finished,
            ExitCode = 0
        });

        await wait.WaitAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ConcurrentBuildPlanMaterializationJoinsCurrentAttempt()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var projectPath = CreateProject(workspace.Path, "Api", "Api.csproj");
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path, outputHelper);
        builder.AddDotnetProject("api", projectPath, options => options.ExcludeLaunchProfile = true);
        await using var app = builder.Build();
        var coordinator = app.Services.GetRequiredService<DotnetProjectBuildCoordinator.CoordinatorState>();
        var model = app.Services.GetRequiredService<DistributedApplicationModel>();
        var firstMaterializationEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondInvocationFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseMaterialization = new ManualResetEventSlim();
        var applicationStoppedAccessCount = 0;
        var lifetime = new TestHostApplicationLifetime(() =>
        {
            Interlocked.Increment(ref applicationStoppedAccessCount);
            firstMaterializationEntered.TrySetResult();
            releaseMaterialization.Wait(TestContext.Current.CancellationToken);
            return default;
        });
        // Materialization resolves the slice selection and build reporter before it reaches the
        // lifetime barrier, so forward the app's real delegates into the isolated provider.
        const string buildPlanReporterKey = "Aspire.Hosting.Slices.BuildPlanReporter";
        const string hasSelectionKey = "Aspire.Hosting.Slices.HasSelection";
        var reportBuild = app.Services.GetRequiredKeyedService<Action<IResource, bool, bool, bool, string?>>(buildPlanReporterKey);
        var hasSelection = app.Services.GetRequiredKeyedService<Func<bool>>(hasSelectionKey);
        using var services = new ServiceCollection()
            .AddSingleton<IHostApplicationLifetime>(lifetime)
            .AddKeyedSingleton(buildPlanReporterKey, reportBuild)
            .AddKeyedSingleton(hasSelectionKey, hasSelection)
            .BuildServiceProvider();

        Task? firstAttempt = null;
        Task? secondAttempt = null;
        Exception? secondException = null;
        Task? secondInvocation = null;
        var firstInvocation = Task.Run(() =>
        {
            firstAttempt = coordinator.MaterializeBuildPlan(model, services);
        });

        try
        {
            // Surface a first-invocation fault instead of waiting forever for the barrier marker.
            var firstEntered = await Task.WhenAny(firstMaterializationEntered.Task, firstInvocation)
                .WaitAsync(TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken);
            if (firstEntered != firstMaterializationEntered.Task)
            {
                await firstInvocation;
                Assert.Fail("The first materialization completed without reaching the lifetime barrier.");
            }

            secondInvocation = Task.Run(() =>
            {
                try
                {
                    secondAttempt = coordinator.MaterializeBuildPlan(model, services);
                }
                catch (Exception ex)
                {
                    secondException = ex;
                }
                finally
                {
                    secondInvocationFinished.TrySetResult();
                }
            });

            await secondInvocationFinished.Task.WaitAsync(TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken);
            Assert.Null(secondException);
            Assert.NotNull(secondAttempt);
            Assert.False(secondAttempt.IsCompleted);
            Assert.Equal(1, Volatile.Read(ref applicationStoppedAccessCount));
        }
        finally
        {
            // Release the barrier on every path and observe launched work so a failed
            // assertion cannot leave a blocked or faulted invocation behind.
            releaseMaterialization.Set();
            Task[] launched = secondInvocation is null ? [firstInvocation] : [firstInvocation, secondInvocation];
            await Task.WhenAll(launched)
                .WaitAsync(TimeSpan.FromMinutes(1))
                .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        }

        await Task.WhenAll(firstInvocation, secondInvocation);
        Assert.NotNull(firstAttempt);
        await Task.WhenAll(firstAttempt, secondAttempt!);
        Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
    }

    [Theory]
    [InlineData(nameof(KnownResourceStates.Finished), 1)]
    [InlineData(nameof(KnownResourceStates.Finished), null)]
    [InlineData(nameof(KnownResourceStates.Finished), -1)]
    [InlineData(nameof(KnownResourceStates.FailedToStart), null)]
    [InlineData(ExecutableState.Terminated, null)]
    [InlineData(ExecutableState.Terminated, 0)]
    public async Task BuildCompletionCapabilityReportsFailedExitAndAllowsRetry(string finalState, int? exitCode)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var projectPath = CreateProject(workspace.Path, "Api", "Api.csproj");
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path, outputHelper);
        var project = builder.AddDotnetProject("api", projectPath, options => options.ExcludeLaunchProfile = true);
        await using var app = builder.Build();
        await PublishBeforeStartAsync(builder, app);
        var build = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        var completion = Assert.Single(project.Resource.Annotations.OfType<DotnetProgramBuildCompletionAnnotation>());
        await app.ResourceNotifications.PublishUpdateAsync(build, snapshot => snapshot with
        {
            State = KnownResourceStates.Running,
            ExitCode = null
        });

        var wait = completion.Callback(app.Services, TestContext.Current.CancellationToken);
        Assert.False(wait.IsCompleted);
        await app.ResourceNotifications.PublishUpdateAsync(build, snapshot => snapshot with
        {
            State = finalState,
            ExitCode = exitCode
        });
        var exception = await Assert.ThrowsAsync<DistributedApplicationException>(() => wait);
        Assert.Contains($"exit code {exitCode?.ToString() ?? "unavailable"}", exception.Message, StringComparison.Ordinal);
        if (finalState == ExecutableState.Terminated)
        {
            Assert.Contains("The build process was terminated.", exception.Message, StringComparison.Ordinal);
        }

        await app.ResourceNotifications.PublishUpdateAsync(build, snapshot => snapshot with
        {
            State = KnownResourceStates.Running,
            ExitCode = null
        });
        var retry = completion.Callback(app.Services, TestContext.Current.CancellationToken);
        Assert.False(retry.IsCompleted);
        await app.ResourceNotifications.PublishUpdateAsync(build, snapshot => snapshot with
        {
            State = KnownResourceStates.Finished,
            ExitCode = 0
        });
        await retry;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BuildCompletionCapabilityCancellationDoesNotCancelOtherConsumers(bool materializeFirst)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var projectPath = CreateProject(workspace.Path, "Api", "Api.csproj");
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path, outputHelper);
        var project = builder.AddDotnetProject("api", projectPath, options => options.ExcludeLaunchProfile = true);
        await using var app = builder.Build();
        if (materializeFirst)
        {
            await PublishBeforeStartAsync(builder, app);
        }
        var completion = Assert.Single(project.Resource.Annotations.OfType<DotnetProgramBuildCompletionAnnotation>());
        using var canceled = new CancellationTokenSource();
        var canceledWait = completion.Callback(app.Services, canceled.Token);
        var otherWait = completion.Callback(app.Services, TestContext.Current.CancellationToken);

        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceledWait);
        Assert.False(otherWait.IsCompleted);
        if (!materializeFirst)
        {
            await PublishBeforeStartAsync(builder, app);
        }
        var build = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        await app.ResourceNotifications.PublishUpdateAsync(build, snapshot => snapshot with
        {
            State = KnownResourceStates.Finished,
            ExitCode = 0
        });
        await otherWait;
        await completion.Callback(app.Services, TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task DeferredBuildWaitersHandleCancellationAndShutdownBeforeDcpPreparation(bool shutdown, bool hasInitialSnapshot)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var selectedSlice = builder.AddSlice("selected");
        var otherSlice = builder.AddSlice("other");
        builder.Configuration["Aspire:Slice"] = "selected";
        builder.AddParameter("selected", "value").WithSlices(selectedSlice);
        var projectPath = CreateProject(workspace.Path, "Worker", "Worker.csproj");
        var project = builder.AddDotnetProject("worker", projectPath, options => options.ExcludeLaunchProfile = true)
            .WithSlices(otherSlice);
        var dcpExecutor = new TestDcpExecutor();
        var starterEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var starterCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        builder.Services.AddSingleton<IDcpExecutor>(dcpExecutor);
        builder.Services.AddKeyedSingleton<Func<IResource, CancellationToken, Task>>(
            DistributedApplicationBuilder.ResourceStarterServiceKey,
            (services, _) => async (resource, cancellationToken) =>
            {
                var start = services.GetRequiredService<ApplicationOrchestrator>().StartResourceAsync(resource, cancellationToken);
                starterEntered.TrySetResult();
                try
                {
                    await start;
                }
                finally
                {
                    starterCompleted.TrySetResult();
                }
            });
        await using var app = builder.Build();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TestConstants.DefaultTimeoutTimeSpan);
        await app.ExecuteBeforeStartHooksAsync(timeout.Token);
        var build = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        var completion = Assert.Single(project.Resource.Annotations.OfType<DotnetProgramBuildCompletionAnnotation>());
        if (hasInitialSnapshot)
        {
            await app.ResourceNotifications.PublishUpdateAsync(build, snapshot => snapshot with { State = null });
        }

        using var cancellation = new CancellationTokenSource();
        var firstWait = completion.Callback(app.Services, cancellation.Token);
        var retainedWait = completion.Callback(app.Services, timeout.Token);
        await starterEntered.Task.WaitAsync(timeout.Token);
        Assert.False(firstWait.IsCompleted);
        Assert.False(retainedWait.IsCompleted);
        Assert.Empty(dcpExecutor.StartedResources);

        if (shutdown)
        {
            await app.Services.GetRequiredService<ApplicationOrchestrator>().StopAsync(timeout.Token);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => firstWait.WaitAsync(timeout.Token));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => retainedWait.WaitAsync(timeout.Token));
            Assert.False(timeout.IsCancellationRequested);
            Assert.Empty(dcpExecutor.StartedResources);
        }
        else
        {
            cancellation.Cancel();
            var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => firstWait.WaitAsync(timeout.Token));
            Assert.Equal(cancellation.Token, exception.CancellationToken);
            Assert.False(retainedWait.IsCompleted);
            Assert.Empty(dcpExecutor.StartedResources);

            dcpExecutor.AddResource(build, build.Name);
            await app.Services.GetRequiredService<DcpExecutorEvents>()
                .PublishAsync(new OnResourcesPreparedContext(timeout.Token));
            await starterCompleted.Task.WaitAsync(timeout.Token);
            Assert.Equal([build.Name], dcpExecutor.StartedResources);
            await app.ResourceNotifications.PublishUpdateAsync(build, snapshot => snapshot with
            {
                State = KnownResourceStates.Finished,
                ExitCode = 0
            });
            await retainedWait.WaitAsync(timeout.Token);
        }
    }

    [Fact]
    public async Task BuildCompletionCapabilityObservesRebuildGenerations()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var projectPath = CreateProject(workspace.Path, "Api", "Api.csproj");
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path, outputHelper);
        var project = builder.AddDotnetProject("api", projectPath, options => options.ExcludeLaunchProfile = true);
        await using var app = builder.Build();
        await PublishBeforeStartAsync(builder, app);
        var build = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        var rebuilder = Assert.Single(builder.Resources.OfType<ProjectRebuilderResource>());
        var completion = Assert.Single(project.Resource.Annotations.OfType<DotnetProgramBuildCompletionAnnotation>());
        await app.ResourceNotifications.PublishUpdateAsync(build, snapshot => snapshot with
        {
            State = KnownResourceStates.Finished,
            ExitCode = 0
        });
        await app.ResourceNotifications.PublishUpdateAsync(rebuilder, snapshot => snapshot with
        {
            State = KnownResourceStates.NotStarted
        });
        await completion.Callback(app.Services, TestContext.Current.CancellationToken);

        foreach (var exitCode in new[] { 1, 0 })
        {
            await app.ResourceNotifications.PublishUpdateAsync(rebuilder, snapshot => snapshot with
            {
                State = KnownResourceStates.Running,
                ExitCode = null
            });
            var wait = completion.Callback(app.Services, TestContext.Current.CancellationToken);
            Assert.False(wait.IsCompleted);
            await app.ResourceNotifications.PublishUpdateAsync(rebuilder, snapshot => snapshot with
            {
                State = KnownResourceStates.Exited,
                ExitCode = exitCode
            });
            if (exitCode == 0)
            {
                await wait;
            }
            else
            {
                await Assert.ThrowsAsync<DistributedApplicationException>(() => wait);
            }
        }
    }

    [Fact]
    public async Task BuildCompletionCapabilityObservesMaterializationFailureAndRetry()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var projectPath = CreateProject(workspace.Path, "Api", "Api.csproj");
        var filePath = Path.Combine(workspace.Path, "worker.cs");
        File.WriteAllText(filePath, "System.Console.WriteLine(\"Started\");");
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path, outputHelper);
        var project = builder.AddDotnetProject("api", projectPath, options => options.ExcludeLaunchProfile = true);
        builder.AddDotnetProject("worker", filePath, options => options.ExcludeLaunchProfile = true);
        var conflict = new ParameterResource($"{DotnetProjectBuildCoordinator.BuildResourceName}-2", _ => "conflict");
        conflict.Annotations.Add(NameValidationPolicyAnnotation.None);
        builder.AddResource(conflict);
        await using var app = builder.Build();
        var completion = Assert.Single(project.Resource.Annotations.OfType<DotnetProgramBuildCompletionAnnotation>());
        var wait = completion.Callback(app.Services, TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<DistributedApplicationException>(() => PublishBeforeStartAsync(builder, app));
        await Assert.ThrowsAsync<DistributedApplicationException>(() => wait);

        builder.Resources.Remove(conflict);
        var retry = completion.Callback(app.Services, TestContext.Current.CancellationToken);
        Assert.False(retry.IsCompleted);
        await PublishBeforeStartAsync(builder, app);
        var finalBuild = builder.Resources.OfType<DotnetProjectBuildResource>().Last();
        await app.ResourceNotifications.PublishUpdateAsync(finalBuild, snapshot => snapshot with
        {
            State = KnownResourceStates.Finished,
            ExitCode = 0
        });
        await retry;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BuildCompletionCapabilityObservesPreflightFailureAndRetry(bool materializeBeforeFailure)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path, outputHelper);
        var selectedSlice = builder.AddSlice("selected");
        builder.Configuration["Aspire:Slice"] = materializeBeforeFailure ? "selected" : "missing";
        var projectPath = CreateProject(workspace.Path, "Api", "Api.csproj");
        var project = builder.AddDotnetProject("api", projectPath, options => options.ExcludeLaunchProfile = true)
            .WithSlices(selectedSlice);
        var completion = Assert.Single(project.Resource.Annotations.OfType<DotnetProgramBuildCompletionAnnotation>());
        using var waitCancellation = new CancellationTokenSource();
        var waits = new List<Task>();
        builder.Eventing.Subscribe<BeforeStartEvent>((@event, _) =>
        {
            waits.Add(completion.Callback(@event.Services, waitCancellation.Token));
            return Task.CompletedTask;
        });

        var failFirstAttempt = true;
        if (materializeBeforeFailure)
        {
            builder.Pipeline.WithFinalAction(
                WellKnownPipelineSteps.BeforeStart,
                async context =>
                {
                    if (failFirstAttempt)
                    {
                        context.Services.GetRequiredService<SliceService>().Configure(context.Model);
                        var coordinator = context.Services.GetRequiredService<DotnetProjectBuildCoordinator.CoordinatorState>();
                        await coordinator.MaterializeBuildPlan(context.Model, context.Services);
                        var materializedWait = completion.Callback(context.Services, waitCancellation.Token);
                        Assert.False(materializedWait.IsCompleted);
                        waits.Add(materializedWait);
                        builder.Configuration["Aspire:Slice"] = "missing";
                    }
                });
        }

        await using var app = builder.Build();
        try
        {
            var failure = await Assert.ThrowsAsync<DistributedApplicationException>(
                () => app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken));
            Assert.Equal(materializeBeforeFailure ? 2 : 1, waits.Count);
            foreach (var wait in waits)
            {
                var observedFailure = await Assert.ThrowsAsync<DistributedApplicationException>(
                    () => wait.WaitAsync(TestConstants.DefaultTimeoutTimeSpan));
                Assert.Same(failure, observedFailure);
            }
            var lateWait = completion.Callback(app.Services, waitCancellation.Token);
            waits.Add(lateWait);
            var lateFailure = await Assert.ThrowsAsync<DistributedApplicationException>(
                () => lateWait.WaitAsync(TestConstants.DefaultTimeoutTimeSpan));
            Assert.Same(failure, lateFailure);

            failFirstAttempt = false;
            builder.Configuration["Aspire:Slice"] = "selected";
            await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);
            Assert.Equal(materializeBeforeFailure ? 4 : 3, waits.Count);
            var retry = waits[^1];
            Assert.False(retry.IsCompleted);

            var build = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
            await app.ResourceNotifications.PublishUpdateAsync(build, snapshot => snapshot with
            {
                State = KnownResourceStates.Finished,
                ExitCode = 0
            });
            await retry.WaitAsync(TestConstants.DefaultTimeoutTimeSpan);
        }
        finally
        {
            await waitCancellation.CancelAsync();
            await Task.WhenAll(waits).WaitAsync(TestConstants.DefaultTimeoutTimeSpan).ConfigureAwait(
                ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BeforeStartFailureCompletesConcurrentBuildWaiters(bool canceledStartup)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path, outputHelper);
        var projectPath = CreateProject(workspace.Path, "Api", "Api.csproj");
        var project = builder.AddDotnetProject("api", projectPath, options => options.ExcludeLaunchProfile = true);
        var completion = Assert.Single(project.Resource.Annotations.OfType<DotnetProgramBuildCompletionAnnotation>());
        using var waitCancellation = new CancellationTokenSource();
        using var canceledWait = new CancellationTokenSource();
        using var startupCancellation = new CancellationTokenSource();
        startupCancellation.Cancel();
        Exception expected = canceledStartup
            ? new OperationCanceledException(startupCancellation.Token)
            : new InvalidOperationException("Before-start failed.");
        var waits = new List<Task>();
        builder.Eventing.Subscribe<BeforeStartEvent>((@event, _) =>
        {
            waits.Add(completion.Callback(@event.Services, waitCancellation.Token));
            waits.Add(completion.Callback(@event.Services, waitCancellation.Token));
            waits.Add(completion.Callback(@event.Services, canceledWait.Token));
            canceledWait.Cancel();
            return Task.FromException(expected);
        });

        await using var app = builder.Build();
        try
        {
            var failure = await Record.ExceptionAsync(
                () => app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken));
            Assert.Same(expected, failure);
            Assert.Equal(3, waits.Count);
            var canceled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waits[2]);
            Assert.Equal(canceledWait.Token, canceled.CancellationToken);
            foreach (var wait in waits.Take(2))
            {
                var observedFailure = await Record.ExceptionAsync(() => wait.WaitAsync(TestConstants.DefaultTimeoutTimeSpan));
                Assert.Same(failure, observedFailure);
            }
        }
        finally
        {
            await waitCancellation.CancelAsync();
            await Task.WhenAll(waits).WaitAsync(TestConstants.DefaultTimeoutTimeSpan).ConfigureAwait(
                ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        }
    }

    [Fact]
    public async Task BeforeStartRetryDoesNotAffectWaitersFromSuccessfulAttempt()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path, outputHelper);
        var selectedSlice = builder.AddSlice("selected");
        builder.Configuration["Aspire:Slice"] = "selected";
        var projectPath = CreateProject(workspace.Path, "Api", "Api.csproj");
        var project = builder.AddDotnetProject("api", projectPath, options => options.ExcludeLaunchProfile = true)
            .WithSlices(selectedSlice);
        var completion = Assert.Single(project.Resource.Annotations.OfType<DotnetProgramBuildCompletionAnnotation>());
        using var waitCancellation = new CancellationTokenSource();
        var waits = new List<Task>();
        builder.Eventing.Subscribe<BeforeStartEvent>((@event, _) =>
        {
            waits.Add(completion.Callback(@event.Services, waitCancellation.Token));
            return Task.CompletedTask;
        });

        await using var app = builder.Build();
        try
        {
            await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);
            Assert.False(Assert.Single(waits).IsCompleted);

            builder.Configuration["Aspire:Slice"] = "missing";
            var failure = await Assert.ThrowsAsync<DistributedApplicationException>(
                () => app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken));
            Assert.Equal(2, waits.Count);
            var observedFailure = await Assert.ThrowsAsync<DistributedApplicationException>(
                () => waits[1].WaitAsync(TestConstants.DefaultTimeoutTimeSpan));
            Assert.Same(failure, observedFailure);
            Assert.False(waits[0].IsCompleted);

            builder.Configuration["Aspire:Slice"] = "selected";
            await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);
            Assert.Equal(3, waits.Count);
            Assert.False(waits[2].IsCompleted);
            var build = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
            await app.ResourceNotifications.PublishUpdateAsync(build, snapshot => snapshot with
            {
                State = KnownResourceStates.Finished,
                ExitCode = 0
            });
            await Task.WhenAll(waits[0], waits[2]).WaitAsync(TestConstants.DefaultTimeoutTimeSpan);
        }
        finally
        {
            await waitCancellation.CancelAsync();
            await Task.WhenAll(waits).WaitAsync(TestConstants.DefaultTimeoutTimeSpan).ConfigureAwait(
                ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        }
    }

    [Fact]
    public async Task RunPropertyResolutionWaitsForFinalCoordinatedBuild()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var projectPath = CreateProject(workspace.Path, "Api", "Api.csproj");
        var filePath = Path.Combine(workspace.Path, "worker.cs");
        File.WriteAllText(filePath, "System.Console.WriteLine(\"Started\");");
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper);
        var project = builder.AddDotnetProject("api", projectPath, options => options.ExcludeLaunchProfile = true);
        builder.AddDotnetProject("worker", filePath, options => options.ExcludeLaunchProfile = true);
        await using var app = builder.Build();
        await PublishBeforeStartAsync(builder, app);

        var coordinator = app.Services.GetRequiredService<DotnetProjectBuildCoordinator.CoordinatorState>();
        var buildResources = builder.Resources.OfType<DotnetProjectBuildResource>().ToArray();
        Assert.Equal(2, buildResources.Length);
        var primaryBuildResource = coordinator.PrimaryBuildResource;
        Assert.NotNull(primaryBuildResource);
        var finalBuildResource = Assert.Single(
            buildResources,
            buildResource => !ReferenceEquals(buildResource, primaryBuildResource));
        // Opposing results make resource selection observable without timing: waiting on the primary build fails,
        // while waiting on the final build allows run-property resolution to succeed.
        await app.ResourceNotifications.PublishUpdateAsync(
            primaryBuildResource,
            snapshot => snapshot with
            {
                State = KnownResourceStates.Finished,
                ExitCode = 1,
            });

        var resolverCalled = false;
        var expected = new DotnetProjectRunProperties(
            "dotnet",
            "exec Api.dll",
            WorkingDirectory: null,
            Path.Combine(Path.GetDirectoryName(projectPath)!, "Api.dll"),
            UseAppHost: false);
        var resolutionTask = DotnetProjectHostingExtensions.ResolveRunPropertiesAfterBuildAsync(
            coordinator,
            project.Resource,
            app.Services,
            _ =>
            {
                resolverCalled = true;
                return Task.FromResult(expected);
            },
            TestContext.Current.CancellationToken);

        await app.ResourceNotifications.PublishUpdateAsync(
            finalBuildResource,
            snapshot => snapshot with
            {
                State = KnownResourceStates.Finished,
                ExitCode = 0,
            });

        Assert.Equal(expected, await resolutionTask);
        Assert.True(resolverCalled);
    }

    [Fact]
    public async Task FailedBuildResourceStartDeletesResponseFile()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var projectPath = CreateProject(workspace.Path, "EnvironmentBuild", "EnvironmentBuild.csproj");
        var marker = $"FAILED_START_SECRET_{Guid.NewGuid():N}";
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper).WithResourceCleanUp(true);
        builder.AddDotnetProject("environment-build", projectPath, options => options.ExcludeLaunchProfile = true)
            .WithBuildEnvironment("BUILD_SECRET", marker);
        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());
        buildResource.Annotations.OfType<ExecutableAnnotation>().Single().Command =
            Path.Combine(workspace.Path, "missing-dotnet");
        await using var app = builder.Build();

        using (var startCts = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan))
        {
            await app.StartAsync(startCts.Token);
        }

        using (var completionCts = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan))
        {
            await app.ResourceNotifications.WaitForResourceAsync(
                DotnetProjectBuildCoordinator.BuildResourceName,
                KnownResourceStates.FailedToStart,
                completionCts.Token);
        }

        using var cleanupCts = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan);
        while (FindResponseFilesContaining(marker).Length > 0)
        {
            await Task.Delay(20, cleanupCts.Token);
        }

        Assert.Empty(FindResponseFilesContaining(marker));

        using var stopCts = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan);
        await app.StopAsync(stopCts.Token);
    }

    [Fact]
    [RequiresTools(["dotnet"])]
    public async Task FailedBuildStreamsLogsAndPreventsFileAppFromStarting()
    {
        const string buildLogMarker = "COORDINATED_BUILD_MARKER";

        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var brokenProject = CreateBrokenProject(workspace.Path, buildLogMarker);
        var fileApp = Path.Combine(workspace.Path, "worker.cs");
        var sentinel = Path.Combine(workspace.Path, "worker-ran.txt");
        File.WriteAllText(fileApp, """
            #!/usr/bin/env dotnet

            System.IO.File.WriteAllText(
                System.Environment.GetEnvironmentVariable("SENTINEL_PATH")!,
                "started");
            """);

        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper).WithResourceCleanUp(true);
        builder.AddDotnetProject("broken", brokenProject, options => options.ExcludeLaunchProfile = true);
        builder.AddDotnetProject("worker", fileApp, options => options.ExcludeLaunchProfile = true)
            .WithEnvironment("SENTINEL_PATH", sentinel);
        var buildResource = Assert.Single(builder.Resources.OfType<DotnetProjectBuildResource>());

        await using var app = builder.Build();

        using (var startCts = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan))
        {
            await app.StartAsync(startCts.Token);
        }

        ResourceEvent buildEvent;
        using (var completionCts = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan))
        {
            buildEvent = await app.ResourceNotifications.WaitForResourceAsync(
                DotnetProjectBuildCoordinator.BuildResourceName,
                resourceEvent =>
                    KnownResourceStates.TerminalStates.Contains(resourceEvent.Snapshot.State?.Text) &&
                    resourceEvent.Snapshot.ExitCode is not null,
                completionCts.Token);
            var workerState = await app.ResourceNotifications.WaitForResourceAsync(
                "worker",
                [KnownResourceStates.FailedToStart, KnownResourceStates.Exited, KnownResourceStates.Finished],
                completionCts.Token);

            Assert.NotEqual(0, buildEvent.Snapshot.ExitCode);
            Assert.Equal(KnownResourceStates.FailedToStart, workerState);
        }

        using var logsCts = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan);
        var buildLogs = await ReadLogsAsync(
            app.Services.GetRequiredService<ResourceLoggerService>(),
            buildEvent.ResourceId,
            minimumCount: 6,
            logsCts.Token);
        Assert.Contains(buildLogs, line => line.Content.Contains(buildLogMarker, StringComparison.Ordinal));

        Assert.False(File.Exists(sentinel));

        using var stopCts = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan);
        await app.StopAsync(stopCts.Token);
    }

    [Fact]
    [RequiresTools(["dotnet"])]
    public async Task FailedBuildPreventsForceStartedFileAppFromStarting()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var releaseBuild = Path.Combine(workspace.Path, "release-build");
        var brokenProject = CreateGatedBrokenProject(workspace.Path, releaseBuild);
        var fileApp = Path.Combine(workspace.Path, "worker.cs");
        var sentinel = Path.Combine(workspace.Path, "worker-ran.txt");
        File.WriteAllText(fileApp, """
            #!/usr/bin/env dotnet

            System.IO.File.WriteAllText(
                System.Environment.GetEnvironmentVariable("SENTINEL_PATH")!,
                "started");
            """);

        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.ProjectDirectory = workspace.Path,
            outputHelper).WithResourceCleanUp(true);
        builder.AddDotnetProject("broken", brokenProject, options => options.ExcludeLaunchProfile = true);
        var worker = builder.AddDotnetProject("worker", fileApp, options => options.ExcludeLaunchProfile = true)
            .WithEnvironment("SENTINEL_PATH", sentinel);

        await using var app = builder.Build();

        using var startingCts = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan);
        var workerStartingTask = app.ResourceNotifications.WaitForResourceAsync(
            "worker",
            resourceEvent => resourceEvent.Snapshot.State?.Text == KnownResourceStates.Starting,
            startingCts.Token);

        using var startCts = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan);
        var startTask = app.StartAsync(startCts.Token);
        var workerStartingEvent = await workerStartingTask;

        // The coordinator callback is intentionally registered in addition to the normal wait edge.
        // Put the instance in the state that the Start command force-releases so this test exercises
        // the callback even when the ordinary dependency wait is bypassed.
        await app.ResourceNotifications.PublishUpdateAsync(
            worker.Resource,
            workerStartingEvent.ResourceId,
            snapshot => snapshot with { State = KnownResourceStates.Waiting });

        using (var forceStartCts = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan))
        using (var forcedStartingCts = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan))
        {
            var orchestrator = app.Services.GetRequiredService<ApplicationOrchestratorProxy>();
            var forcedStartingTask = app.ResourceNotifications.WaitForResourceAsync(
                "worker",
                resourceEvent => resourceEvent.Snapshot.State?.Text == KnownResourceStates.Starting,
                forcedStartingCts.Token);
            var forceStartTask = orchestrator.StartResourceAsync(workerStartingEvent.ResourceId, forceStartCts.Token);
            try
            {
                await forcedStartingTask;
            }
            finally
            {
                File.WriteAllText(releaseBuild, string.Empty);
            }

            await forceStartTask;
        }

        await startTask;

        using (var buildCts = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan))
        {
            var buildEvent = await app.ResourceNotifications.WaitForResourceAsync(
                DotnetProjectBuildCoordinator.BuildResourceName,
                resourceEvent => DotnetProjectBuildCoordinator.IsSettledBuildSnapshot(resourceEvent.Snapshot),
                buildCts.Token);
            Assert.Equal(KnownResourceStates.Finished, buildEvent.Snapshot.State?.Text);
            Assert.NotEqual(0, Assert.IsType<int>(buildEvent.Snapshot.ExitCode));
        }

        using (var failureCts = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan))
        {
            var workerEvent = await app.ResourceNotifications.WaitForResourceAsync(
                "worker",
                resourceEvent => resourceEvent.Snapshot.State?.Text == KnownResourceStates.FailedToStart,
                failureCts.Token);
            Assert.Equal(KnownResourceStates.FailedToStart, workerEvent.Snapshot.State?.Text);
        }

        Assert.False(File.Exists(sentinel));

        using var stopCts = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan);
        await app.StopAsync(stopCts.Token);
    }

    private async Task<ProcessResult> BuildTraversalAsync(DotnetProjectBuildResource resource, bool restoreLockedMode)
    {
        var path = await resource.GetBuildTargetPathAsync(NullLogger.Instance, TestContext.Current.CancellationToken);
        var (completion, process) = ProcessUtil.Run(new ProcessSpec("dotnet")
        {
            WorkingDirectory = resource.WorkingDirectory,
            ArgumentList =
            [
                "build", path,
                "--configuration", resource.BuildConfiguration!,
                "--nologo",
                $"-property:RestoreLockedMode={restoreLockedMode}",
            ],
            OnOutputData = outputHelper.WriteLine,
            OnErrorData = outputHelper.WriteLine,
            ThrowOnNonZeroReturnCode = false,
            RetainedOutputLineCount = ProcessSpec.DefaultRetainedOutputLineCount,
        });
        await using (process)
        {
            return await completion.WaitAsync(TestConstants.LongTimeoutTimeSpan, TestContext.Current.CancellationToken);
        }
    }

    private static void CreateRestoreTestPackage(string feed, string version)
    {
        using var archive = ZipFile.Open(Path.Combine(feed, $"Aspire.RestoreTest.{version}.nupkg"), ZipArchiveMode.Create);
        using (var writer = new StreamWriter(archive.CreateEntry("Aspire.RestoreTest.nuspec").Open()))
        {
            writer.Write($$"""
                <package>
                  <metadata>
                    <id>Aspire.RestoreTest</id>
                    <version>{{version}}</version>
                    <authors>Aspire</authors>
                    <description>Build-only package for coordinated restore tests.</description>
                  </metadata>
                </package>
                """);
        }
        using (var writer = new StreamWriter(archive.CreateEntry("build/Aspire.RestoreTest.props").Open()))
        {
            writer.Write($$"""
                <Project>
                  <PropertyGroup>
                    <RestoreTestPackageVersion>{{version}}</RestoreTestPackageVersion>
                  </PropertyGroup>
                </Project>
                """);
        }
    }

    private static string CreateProject(string root, string directoryName, string projectFileName)
    {
        var directory = Directory.CreateDirectory(Path.Combine(root, directoryName));
        var path = Path.Combine(directory.FullName, projectFileName);
        File.WriteAllText(path, "<Project />");
        return path;
    }

    private static void WriteLaunchSettings(string projectPath, string profileName, string environmentVariables)
    {
        var propertiesDirectory = Directory.CreateDirectory(
            Path.Combine(Path.GetDirectoryName(projectPath)!, "Properties"));
        File.WriteAllText(Path.Combine(propertiesDirectory.FullName, "launchSettings.json"), $$"""
            {
              "profiles": {
                "{{profileName}}": {
                  "commandName": "Project",
                  "environmentVariables": {
                    {{environmentVariables}}
                  }
                }
              }
            }
            """);
    }

    private static string CreateSharedProject(string root)
    {
        var projectPath = CreateProjectFile(root, "Shared", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
              </PropertyGroup>
              <Target Name="ValidateSolutionIdentity" BeforeTargets="CoreCompile">
                <Error Condition="'$(BuildingSolutionFile)' == 'true'" Text="BuildingSolutionFile must match a direct project build." />
                <Error Condition="'$(CurrentSolutionConfigurationContents)' != ''" Text="CurrentSolutionConfigurationContents must match a direct project build." />
                <Error Condition="'$(SolutionDir)' != '*Undefined*'" Text="SolutionDir must match a direct project build." />
                <Error Condition="'$(SolutionExt)' != '*Undefined*'" Text="SolutionExt must match a direct project build." />
                <Error Condition="'$(SolutionFileName)' != '*Undefined*'" Text="SolutionFileName must match a direct project build." />
                <Error Condition="'$(SolutionName)' != '*Undefined*'" Text="SolutionName must match a direct project build." />
                <Error Condition="'$(SolutionPath)' != '*Undefined*'" Text="SolutionPath must match a direct project build." />
              </Target>
              <Target Name="RecordBuild" BeforeTargets="CoreCompile">
                <WriteLinesToFile File="$(MSBuildProjectDirectory)/build-count.txt" Lines="build" Overwrite="false" />
              </Target>
            </Project>
            """);
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(projectPath)!, "SharedValue.cs"), """
            namespace Shared;

            public static class SharedValue
            {
                public static string Value => "shared";
            }
            """);
        return projectPath;
    }

    private static string CreateConsoleProject(string root, string name, string sharedProject) =>
        CreateConsoleProject(root, name, sharedProject, ".csproj");

    private static string CreateConsoleProject(string root, string name, string sharedProject, string extension)
    {
        var directory = Directory.CreateDirectory(Path.Combine(root, name));
        var relativeSharedProject = Path.GetRelativePath(directory.FullName, sharedProject);
        var projectPath = Path.Combine(directory.FullName, $"{name}{extension}");
        File.WriteAllText(projectPath, $$"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net10.0</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
              </PropertyGroup>
              {{DotnetProjectTestHelpers.GetCompileItems(extension)}}
              <ItemGroup>
                <ProjectReference Include="{{relativeSharedProject}}" />
              </ItemGroup>
              <Target Name="RecordRestore" BeforeTargets="Restore">
                <WriteLinesToFile File="$(MSBuildProjectDirectory)/restore-count.txt" Lines="restore" Overwrite="false" />
              </Target>
              <Target Name="RecordBuild" BeforeTargets="CoreCompile">
                <WriteLinesToFile File="$(MSBuildProjectDirectory)/build-count.txt" Lines="build" Overwrite="false" />
              </Target>
            </Project>
            """);
        DotnetProjectTestHelpers.WriteProgram(projectPath, """
            using Shared;

            File.WriteAllText(
                args[0],
                SharedValue.Value);
            """,
            """
            [<EntryPoint>]
            let main args =
                System.IO.File.WriteAllText(args[0], Shared.SharedValue.Value)
                0
            """,
            """
            Module Program
                Sub Main(args As String())
                    System.IO.File.WriteAllText(args(0), Global.[Shared].SharedValue.Value)
                End Sub
            End Module
            """);
        return projectPath;
    }

    private static string CreateSentinelProject(string root, string name, string additionalTargets)
    {
        var projectPath = CreateProjectFile(root, name, $$"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net10.0</TargetFramework>
              </PropertyGroup>
              {{additionalTargets}}
            </Project>
            """);
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(projectPath)!, "Program.cs"), """
            System.IO.File.WriteAllText(args[0], "started");
            """);
        return projectPath;
    }

    private static string CreateGatedBrokenProject(string root, string releaseBuild)
    {
        var projectPath = CreateProjectFile(root, "Broken", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
              </PropertyGroup>
              <Target Name="WaitThenFailBuild" BeforeTargets="CoreCompile">
                <Exec Command="dotnet run --file &quot;$(MSBuildProjectDirectory)/BuildGate.cs&quot; --no-cache --no-launch-profile" />
              </Target>
            </Project>
            """);
        var releaseBuildBase64 = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(releaseBuild));
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(projectPath)!, "BuildGate.cs"), $$"""
            var releaseBuild = System.Text.Encoding.UTF8.GetString(
                System.Convert.FromBase64String("{{releaseBuildBase64}}"));
            while (!System.IO.File.Exists(releaseBuild))
            {
                await System.Threading.Tasks.Task.Delay(10);
            }

            return 1;
            """);
        return projectPath;
    }

    private static string CreateProjectWithBuildProducedRunPropertiesSentinel(string root)
    {
        var projectPath = CreateProjectFile(root, "PersistentProject", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net10.0</TargetFramework>
                <UseAppHost>false</UseAppHost>
              </PropertyGroup>
              <Target Name="WriteBuildSentinel" AfterTargets="Build">
                <WriteLinesToFile File="$(MSBuildProjectDirectory)/build-sentinel.txt" Lines="built" Overwrite="true" />
              </Target>
              <Target Name="RequireBuildSentinel" BeforeTargets="ComputeRunArguments">
                <Error Condition="!Exists('$(MSBuildProjectDirectory)/build-sentinel.txt')" Text="Run properties were evaluated before the coordinated build completed." />
              </Target>
            </Project>
            """);
        var projectDirectory = Path.GetDirectoryName(projectPath)!;
        File.WriteAllText(Path.Combine(projectDirectory, "Program.cs"), "System.Console.WriteLine(\"Started\");");
        return projectPath;
    }

    private static string CreateBrokenProject(string root, string buildLogMarker)
    {
        var projectPath = CreateProjectFile(root, "Broken", $$"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net10.0</TargetFramework>
              </PropertyGroup>
              <Target Name="EmitBuildMarker" BeforeTargets="CoreCompile">
                <Message Importance="high" Text="{{buildLogMarker}}" />
              </Target>
            </Project>
            """);
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(projectPath)!, "Program.cs"), "this does not compile");
        return projectPath;
    }

    private static string CreateProjectFile(string root, string name, string contents) =>
        CreateProjectFile(root, name, contents, ".csproj");

    private static string CreateProjectFile(string root, string name, string contents, string extension)
    {
        var directory = Directory.CreateDirectory(Path.Combine(root, name));
        var projectPath = Path.Combine(directory.FullName, $"{name}{extension}");
        File.WriteAllText(projectPath, contents);
        return projectPath;
    }

    private static string CreateFileApp(string root, string name, string sharedProject)
    {
        var directory = Directory.CreateDirectory(Path.Combine(root, name));
        var appPath = Path.Combine(directory.FullName, $"{name}.cs");
        var relativeSharedProject = Path.GetRelativePath(directory.FullName, sharedProject)
            .Replace(Path.DirectorySeparatorChar, '/');
        File.WriteAllText(appPath, $$"""
            #:project {{relativeSharedProject}}

            System.IO.File.WriteAllText(args[0], Shared.SharedValue.Value);
            """);
        return appPath;
    }

    private static string CreateFileAppPathAlias(string filePath, string pathAlias)
    {
        var directory = Path.GetDirectoryName(filePath)!;
        string aliasPath;
        if (pathAlias == "symlink")
        {
            var linkDirectory = Path.Combine(Path.GetDirectoryName(directory)!, "FileAppAlias");
            try
            {
                Directory.CreateSymbolicLink(linkDirectory, directory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Assert.Skip($"Cannot create symbolic links in this environment: {ex.Message}");
            }

            aliasPath = Path.Combine(linkDirectory, Path.GetFileName(filePath));
        }
        else
        {
            if (pathAlias is "case" or "normalization" or "case-and-normalization")
            {
                Assert.SkipUnless(
                    OperatingSystem.IsWindows() || OperatingSystem.IsMacOS(),
                    "Path spelling resolution is only supported on Windows and macOS.");
            }

            var composedPath = filePath.Normalize(NormalizationForm.FormC);
            aliasPath = pathAlias switch
            {
                "original" => filePath,
                "case" => Path.Combine(
                    Path.GetDirectoryName(directory)!,
                    Path.GetFileName(directory).ToUpperInvariant(),
                    Path.GetFileName(filePath)),
                "normalization" => composedPath.Equals(filePath, StringComparison.Ordinal)
                    ? filePath.Normalize(NormalizationForm.FormD)
                    : composedPath,
                "case-and-normalization" => Path.Combine(
                    Path.GetDirectoryName(directory)!,
                    Path.GetFileName(directory).ToUpperInvariant().Normalize(NormalizationForm.FormD),
                    Path.GetFileName(filePath)),
                _ => throw new ArgumentOutOfRangeException(nameof(pathAlias), pathAlias, "Unknown path alias."),
            };
        }

        Assert.SkipUnless(File.Exists(aliasPath), $"The filesystem does not support the '{pathAlias}' file-app alias.");
        return aliasPath;
    }

    private static string GetBuildCountPath(string projectPath) =>
        Path.Combine(Path.GetDirectoryName(projectPath)!, "build-count.txt");

    private static bool MarkerHasValue(string path, string expected)
    {
        try
        {
            // The child can still be writing the marker when the poll runs. Allow its write handle on
            // Windows and treat a transient open/read failure as "not ready" so the caller retries.
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd() == expected;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static string NormalizeBuildProjectPath(string path) =>
        path.Replace(Path.DirectorySeparatorChar, '/');

    private static string NormalizeProjectPath(string path) =>
        Path.GetFullPath(path);

    private static TestDotnetSdkVersionProvider UseDotnetSdkVersion(
        IDistributedApplicationBuilder builder,
        string? version)
    {
        var provider = new TestDotnetSdkVersionProvider(version);
        builder.Services.AddSingleton<IDotnetSdkVersionProvider>(provider);
        return provider;
    }

    /// <summary>
    /// Emulates what DCP does to a resource when it restarts it.
    /// </summary>
    private static void ForgetCachedCallbackResults(IResource resource)
    {
        if (resource.TryGetEnvironmentVariables(out var environmentCallbacks))
        {
            foreach (var environmentCallback in environmentCallbacks)
            {
                environmentCallback.AsCallbackAnnotation().ForgetCachedResult();
            }
        }

        if (resource.TryGetAnnotationsOfType<CommandLineArgsCallbackAnnotation>(out var argumentCallbacks))
        {
            foreach (var argumentCallback in argumentCallbacks)
            {
                argumentCallback.AsCallbackAnnotation().ForgetCachedResult();
            }
        }

        if (resource.TryGetAnnotationsOfType<LaunchToolArgsCallbackAnnotation>(out var launchToolArgumentCallbacks))
        {
            foreach (var launchToolArgumentCallback in launchToolArgumentCallbacks)
            {
                launchToolArgumentCallback.AsCallbackAnnotation().ForgetCachedResult();
            }
        }
    }

    private static async Task<IReadOnlyList<LogLine>> ReadLogsAsync(
        ResourceLoggerService loggerService,
        string resourceName,
        int minimumCount,
        CancellationToken cancellationToken)
    {
        var logs = new List<LogLine>();
        await foreach (var batch in loggerService.WatchAsync(resourceName).WithCancellation(cancellationToken))
        {
            logs.AddRange(batch);
            if (logs.Count >= minimumCount)
            {
                return logs;
            }
        }

        return logs;
    }

    private static void AssertBuildDependency(
        DotnetProjectResource resource,
        DotnetProjectBuildResource buildResource)
    {
        if (resource.Annotations.OfType<WaitAnnotation>()
            .SingleOrDefault(annotation => ReferenceEquals(annotation.Resource, buildResource)) is { } wait)
        {
            Assert.Equal(WaitType.WaitForCompletion, wait.WaitType);
            Assert.Equal(0, wait.ExitCode);

            Assert.Single(
                resource.Annotations.OfType<ResourceRelationshipAnnotation>(),
                annotation => ReferenceEquals(annotation.Resource, buildResource) &&
                              annotation.Type == "WaitFor");
        }
        else
        {
            Assert.Single(
                resource.Annotations.OfType<DotnetProjectBuildCoordinator.CoordinatedBuildDependencyAnnotation>(),
                annotation => ReferenceEquals(annotation.Resource, buildResource));
        }
    }

    private static void AssertBuildDependency(
        DotnetProjectBuildResource resource,
        DotnetProjectBuildResource traversalBuild)
    {
        var wait = Assert.Single(
                          resource.Annotations.OfType<WaitAnnotation>(),
                          annotation => ReferenceEquals(annotation.Resource, traversalBuild));
        Assert.Equal(WaitType.WaitForCompletion, wait.WaitType);
    }

    private static async Task PublishBeforeStartAsync(
        IDistributedApplicationBuilder builder,
        DistributedApplication app)
    {
        var coordinator = app.Services.GetRequiredService<DotnetProjectBuildCoordinator.CoordinatorState>();
        var model = app.Services.GetRequiredService<DistributedApplicationModel>();
        await builder.Eventing.PublishAsync(
                          new BeforeStartEvent(app.Services, model),
                          TestContext.Current.CancellationToken);
        await coordinator.MaterializeBuildPlan(model, app.Services);
    }

    private static async Task StartCoordinatedBuildAsync(
        DistributedApplication app,
        DotnetProjectBuildResource resource,
        string instanceId,
        CancellationToken cancellationToken)
    {
        await app.ResourceNotifications.PublishUpdateAsync(resource, instanceId, s => s with { State = KnownResourceStates.Starting });
        await app.Services.GetRequiredService<IDistributedApplicationEventing>().PublishAsync(
            new BeforeResourceStartedEvent(resource, app.Services),
            cancellationToken);
    }

    private static Task<IExecutionConfigurationResult> EvaluateEnvironmentAsync(
        IResource resource,
        IServiceProvider services,
        CancellationToken cancellationToken)
    {
        var executionContext = new DistributedApplicationExecutionContext(
            new DistributedApplicationExecutionContextOptions(DistributedApplicationOperation.Run)
            {
                Services = services,
            });

        return ExecutionConfigurationBuilder.Create(resource)
            .WithEnvironmentVariablesConfig()
            .BuildAsync(executionContext, NullLogger.Instance, cancellationToken);
    }

    private static string[] FindResponseFilesContaining(string value)
    {
        var matchingFiles = new List<string>();
        foreach (var directory in Directory.EnumerateDirectories(Path.GetTempPath(), "aspire-msbuild-*"))
        {
            var responseFilePath = Path.Combine(directory, "build-properties.rsp");
            try
            {
                if (File.Exists(responseFilePath) &&
                    File.ReadAllText(responseFilePath).Contains(value, StringComparison.Ordinal))
                {
                    matchingFiles.Add(responseFilePath);
                }
            }
            catch (Exception ex) when (ex is DirectoryNotFoundException or FileNotFoundException or IOException or UnauthorizedAccessException)
            {
                // The owning resource can remove the response file while this test is enumerating it.
            }
        }

        return [.. matchingFiles];
    }

    private static void AddExpectedBuildLog(IDistributedApplicationBuilder builder, IResource buildResource, List<string> expected)
    {
        expected.Add($"-flp9:LogFile={GetExpectedBuildLogPath(builder, buildResource)};Verbosity=minimal");
    }

    private static FileStream OpenBuildLogLikeMSBuild(string path) =>
        new(path, FileMode.Create, FileAccess.Write, FileShare.Read);

    private static string GetExpectedBuildLogPath(IDistributedApplicationBuilder builder, IResource buildResource) =>
        Path.Combine(
            builder.Configuration["Aspire:Store:Path"]!,
            ".aspire",
            "build",
            "logs",
            $"{Environment.ProcessId}.{buildResource.Name}.log");

    private static void AddExpectedConfiguration(IDistributedApplicationBuilder builder, List<string> expected)
    {
        if (builder.AppHostAssembly?.GetCustomAttribute<AssemblyConfigurationAttribute>()?.Configuration is { Length: > 0 } configuration)
        {
            expected.Add("--configuration");
            expected.Add(configuration);
        }
    }
}
