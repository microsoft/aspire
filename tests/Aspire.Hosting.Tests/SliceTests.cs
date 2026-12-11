// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIRESLICES001 // Tests the experimental slice APIs.

using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Aspire.Dashboard.Model;
using Aspire.Hosting.Backchannel;
using Aspire.Hosting.Orchestrator;
using Aspire.Hosting.Pipelines;
using Aspire.Hosting.Utils;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Aspire.Hosting.Tests;

[Trait("Partition", "2")]
public class SliceTests(ITestOutputHelper outputHelper)
{
    [Fact]
    public void PublicSliceApisUseSharedExperimentalDiagnostic()
    {
        var types = new[] { typeof(SliceExtensions), typeof(SliceAnnotation), typeof(SliceHandle), typeof(ExcludeFromSliceSelectionAnnotation) };
        var methods = typeof(SliceExtensions).GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly);
        Assert.Equal(
            [
                nameof(SliceExtensions.AddSlice),
                nameof(SliceExtensions.WithOptionalSliceReference),
                nameof(SliceExtensions.WithSlices),
                nameof(SliceExtensions.WithSlices)
            ],
            methods.Select(method => method.Name).Order(StringComparer.Ordinal));

        foreach (var member in types.Cast<MemberInfo>().Concat(methods))
        {
            var attribute = Assert.Single(member.GetCustomAttributes<ExperimentalAttribute>());
            Assert.Equal("ASPIRESLICES001", attribute.DiagnosticId);
            Assert.Equal("https://aka.ms/aspire/diagnostics/{0}", attribute.UrlFormat);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("CATALOG")]
    [InlineData("basket")]
    public async Task AppSettingsDefinitionsEnableSlicesWithoutBuilderApis(string? selection)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var settings = JsonSerializer.Serialize(new
        {
            Aspire = new
            {
                Slices = new[] { "catalog", "basket" },
                Slice = selection
            }
        });
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, "appsettings.json"),
            settings, TestContext.Current.CancellationToken);
        var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions
        {
            ContentRootPath = workspace.Path,
            DisableDashboard = true
        });
        var catalog = builder.AddExecutable("catalog", "unused", ".")
            .WithAnnotation(new SliceAnnotation("catalog"));
        var basket = builder.AddExecutable("basket", "unused", ".")
            .WithAnnotation(new SliceAnnotation("basket"));
        var ungrouped = builder.AddExecutable("ungrouped", "unused", ".");
        var explicitResource = builder.AddExecutable("explicit", "unused", ".").WithExplicitStart();
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        Assert.Single(app.Services.GetServices<SliceService>());
        Assert.Equal(selection == "basket", catalog.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.Equal(selection == "CATALOG", basket.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.Equal(selection is not null, ungrouped.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.True(explicitResource.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
    }

    [Fact]
    public async Task ConfigurationDefinitionsAddedAfterBuilderCreationEnableSlices()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var resource = builder.AddExecutable("worker", "unused", ".")
            .WithAnnotation(new SliceAnnotation("background"));
        builder.Configuration["Aspire:Slices:0"] = "background";
        builder.Configuration["Aspire:Slices:1"] = "empty";
        builder.Configuration["Aspire:Slice"] = "empty";
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        Assert.True(resource.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
    }

    [Theory]
    [InlineData("backend", false)]
    [InlineData("frontend", true)]
    public async Task LegacyProjectRespectsSliceSelection(string selectedSlice, bool explicitStart)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration["Aspire:Slice"] = selectedSlice;
#pragma warning disable CS0618 // Exercise the legacy ProjectResource path.
        var legacy = builder.AddProject<Projects.ServiceA>("legacy").WithSlices("backend");
#pragma warning restore CS0618
        builder.AddExecutable("frontend", "unused", ".").WithSlices("frontend");
        var rebuilder = Assert.Single(builder.Resources.OfType<ProjectRebuilderResource>());
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        Assert.Equal(explicitStart, legacy.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.Same(legacy.Resource, rebuilder.Parent);
        Assert.True(rebuilder.HasAnnotationOfType<ExplicitStartupAnnotation>());
    }

    [Fact]
    public async Task BeforeStartMembershipsAreIncludedInSelectionAndMetadata()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration["Aspire:Slice"] = "frontend";
        var frontend = builder.AddExecutable("frontend", "unused", ".").WithSlices("frontend");
        var early = builder.AddExecutable("early", "unused", ".");
        var other = builder.AddExecutable("other", "unused", ".");
        builder.OnBeforeStart((_, _) =>
        {
            frontend.WithSlices("late-group");
            early.WithSlices("frontend");
            other.WithSlices("late-group");
            return Task.CompletedTask;
        });
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var info = app.Services.GetRequiredService<SliceMetadataService>().GetInformation();
        var frontendInfo = Assert.Single(info.Resources, resource => resource.Name == "frontend");
        var earlyInfo = Assert.Single(info.Resources, resource => resource.Name == "early");
        var otherInfo = Assert.Single(info.Resources, resource => resource.Name == "other");
        Assert.Multiple(
            () => Assert.Equal(["frontend", "late-group"], info.Slices),
            () => Assert.Equal(["frontend", "late-group"], frontendInfo.Slices),
            () => Assert.Equal(["frontend"], earlyInfo.Slices),
            () => Assert.Equal(SliceExclusionReason.None, earlyInfo.ExclusionReason),
            () => Assert.False(early.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>()),
            () => Assert.Equal(["late-group"], otherInfo.Slices),
            () => Assert.Equal(SliceExclusionReason.NotInSelectedSlice, otherInfo.ExclusionReason),
            () => Assert.True(other.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>()));
    }

    [Fact]
    public async Task LateRegistrationsKeepSelectionAndMetadataConsistent()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration["Aspire:Slice"] = "frontend";
        var frontend = builder.AddExecutable("frontend", "unused", ".").WithSlices("frontend");
        var early = builder.AddExecutable("early", "unused", ".");
        var late = new ExecutableResource("late", "unused", ".");
        late.Annotations.Add(new SliceAnnotation("late-group"));
        builder.Pipeline.WithFinalAction(WellKnownPipelineSteps.BeforeStart, context =>
        {
            frontend.WithSlices("late-group");
            early.WithSlices("frontend");
            context.Model.Resources.Add(late);
            return Task.CompletedTask;
        });
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var info = app.Services.GetRequiredService<SliceMetadataService>().GetInformation();
        var frontendInfo = Assert.Single(info.Resources, resource => resource.Name == "frontend");
        var earlyInfo = Assert.Single(info.Resources, resource => resource.Name == "early");
        var lateInfo = Assert.Single(info.Resources, resource => resource.Name == "late");
        Assert.Multiple(
            () => Assert.Equal(["frontend", "late-group"], info.Slices),
            () => Assert.Equal(["frontend", "late-group"], frontendInfo.Slices),
            () => Assert.Equal(["frontend"], earlyInfo.Slices),
            () => Assert.Equal(SliceExclusionReason.None, earlyInfo.ExclusionReason),
            () => Assert.False(early.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>()),
            () => Assert.Equal(["late-group"], lateInfo.Slices),
            () => Assert.Equal(SliceExclusionReason.NotInSelectedSlice, lateInfo.ExclusionReason),
            () => Assert.True(late.HasAnnotationOfType<ExplicitStartupAnnotation>()));
    }

    [Fact]
    public async Task SelectedSliceCanBeInferredFromFinalActionMembership()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration["Aspire:Slice"] = "frontend";
        var frontend = builder.AddExecutable("frontend", "unused", ".");
        var other = builder.AddExecutable("other", "unused", ".");
        builder.Pipeline.WithFinalAction(WellKnownPipelineSteps.BeforeStart, _ =>
        {
            frontend.WithSlices("frontend");
            return Task.CompletedTask;
        });
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var info = app.Services.GetRequiredService<SliceMetadataService>().GetInformation();
        var frontendInfo = Assert.Single(info.Resources, resource => resource.Name == "frontend");
        var otherInfo = Assert.Single(info.Resources, resource => resource.Name == "other");
        Assert.Multiple(
            () => Assert.Equal("frontend", info.SelectedSlice),
            () => Assert.Equal(["frontend"], info.Slices),
            () => Assert.Equal(["frontend"], frontendInfo.Slices),
            () => Assert.Equal(SliceExclusionReason.None, frontendInfo.ExclusionReason),
            () => Assert.False(frontend.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>()),
            () => Assert.Equal(SliceExclusionReason.NotInSelectedSlice, otherInfo.ExclusionReason),
            () => Assert.True(other.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>()));
    }

    [Fact]
    public async Task FinalActionRequiredDependencyAddsWaitWithoutEvaluatingCallbacks()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration["Aspire:Slice"] = "frontend";
        var frontend = builder.AddExecutable("frontend", "unused", ".").WithSlices("frontend");
        var backend = builder.AddExecutable("backend", "unused", ".").WithSlices("backend");
        var argumentCallbacks = 0;
        var environmentCallbacks = 0;
        var finalActionRan = false;
        frontend.WithArgs(_ => Interlocked.Increment(ref argumentCallbacks))
            .WithEnvironment(_ => Interlocked.Increment(ref environmentCallbacks));
        builder.Pipeline.WithFinalAction(WellKnownPipelineSteps.BeforeStart, _ =>
        {
            finalActionRan = true;
            frontend.WithReferenceRelationship(backend);
            return Task.CompletedTask;
        });
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        Assert.Multiple(
            () => Assert.True(finalActionRan),
            () => Assert.Same(backend.Resource, Assert.Single(frontend.Resource.Annotations.OfType<WaitAnnotation>()).Resource),
            () => Assert.True(backend.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>()),
            () => Assert.Equal(0, argumentCallbacks),
            () => Assert.Equal(0, environmentCallbacks));
    }

    [Fact]
    public async Task MemberWaitsUntilAnExcludedDependencyStarts()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration["Aspire:Slice"] = "frontend";
        var backend = builder.AddExecutable("backend", "unused", ".").WithSlices("backend");
        var frontend = builder.AddExecutable("frontend", "unused", ".")
            .WithSlices("frontend").WithReferenceRelationship(backend);
        await using var app = builder.Build();
        using var timeout = AsyncTestHelpers.CreateDefaultTimeoutTokenSource();
        await app.ExecuteBeforeStartHooksAsync(timeout.Token);

        var notifications = app.ResourceNotifications;
        var dependencies = notifications.WaitForDependenciesAsync(frontend.Resource, timeout.Token);
        var waiting = await notifications.WaitForResourceAsync(frontend.Resource.Name,
            resourceEvent => resourceEvent.Snapshot.State?.Text == KnownResourceStates.Waiting, timeout.Token);
        Assert.False(dependencies.IsCompleted);
        Assert.Equal(["backend"], GetValues(waiting.Snapshot, KnownProperties.Resource.SliceBlockedBy));
        Assert.Equal(["not-in-slice"], GetValues(waiting.Snapshot, KnownProperties.Resource.SliceBlockedByReason));
        Assert.Equal(["frontend --reference--> backend"], GetValues(waiting.Snapshot, KnownProperties.Resource.SliceBlockedByPath));

        await notifications.PublishUpdateAsync(backend.Resource, snapshot => snapshot with { State = KnownResourceStates.Running });
        await dependencies;

        await notifications.WaitForResourceAsync(frontend.Resource.Name, resourceEvent =>
            !resourceEvent.Snapshot.Properties.Any(property =>
                property.Name is KnownProperties.Resource.SliceBlockedBy or KnownProperties.Resource.SliceBlockedByReason or KnownProperties.Resource.SliceBlockedByPath),
            timeout.Token);

        static string[] GetValues(CustomResourceSnapshot snapshot, string name) =>
            Assert.IsType<string[]>(Assert.Single(snapshot.Properties, property => property.Name == name).Value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StartingExcludedDependencyResumesSelectedResource(bool selectByTag)
    {
        using var builder = TestDistributedApplicationBuilder.Create(outputHelper);
        builder.Configuration[selectByTag ? "Aspire:SliceTag" : "Aspire:Slice"] = "frontend";
        var backend = AddLongRunningExecutable("backend").WithSlices("backend");
        var frontend = AddLongRunningExecutable("frontend")
            .WithReferenceRelationship(backend);
        builder.AddSlice("frontend", frontend).WithTags("frontend");

        await using var app = builder.Build();
        using var timeout = AsyncTestHelpers.CreateDefaultTimeoutTokenSource(TestConstants.LongTimeoutDuration);
        var startTask = app.StartAsync(timeout.Token);

        await app.ResourceNotifications.WaitForResourceAsync(frontend.Resource.Name, KnownResourceStates.Waiting, timeout.Token);
        await app.ResourceNotifications.WaitForResourceAsync(backend.Resource.Name, KnownResourceStates.NotStarted, timeout.Token);

        var result = await app.ResourceCommands.ExecuteCommandAsync(backend.Resource, KnownResourceCommands.StartCommand, timeout.Token);
        Assert.True(result.Success, result.Message);
        await startTask;
        await app.ResourceNotifications.WaitForResourceAsync(frontend.Resource.Name, KnownResourceStates.Running, timeout.Token);

        IResourceBuilder<ExecutableResource> AddLongRunningExecutable(string name) =>
            OperatingSystem.IsWindows()
                ? builder.AddExecutable(name, "ping.exe", ".", "-n", "120", "127.0.0.1")
                : builder.AddExecutable(name, "/bin/sleep", ".", "120");
    }

    [Fact]
    public async Task SliceTagStartsOnlyResourcesInTaggedSlices()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration["Aspire:Slice"] = "unrelated";
        builder.Configuration["Aspire:SliceTag"] = "profile-default";
        builder.Configuration["Aspire:CliSliceTag"] = "backend";
        var catalog = builder.AddExecutable("catalog", "unused", ".");
        var checkout = builder.AddExecutable("checkout", "unused", ".");
        var frontend = builder.AddExecutable("frontend", "unused", ".");
        builder.AddSlice("catalog", catalog).WithTags("backend");
        builder.AddSlice("checkout", checkout).WithTags("backend");
        builder.AddSlice("frontend", frontend);
        checkout.WithReferenceRelationship(frontend);
        frontend.WithParentRelationship(catalog);

        await using var app = builder.Build();
        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var metadata = app.Services.GetRequiredService<SliceMetadataService>().GetInformation();
        Assert.Equal("backend", metadata.SelectedTag);
        Assert.Equal(SliceExclusionReason.NotInSelectedSlice, Assert.Single(metadata.Resources, resource => resource.Name == "frontend").ExclusionReason);
        Assert.False(catalog.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.False(checkout.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.True(frontend.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.Same(frontend.Resource, Assert.Single(checkout.Resource.Annotations.OfType<WaitAnnotation>()).Resource);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FinalActionExplicitStartIsPreservedForPreviouslyExcludedResource(bool becomesSelected)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration["Aspire:Slice"] = "frontend";
        builder.AddExecutable("frontend", "unused", ".").WithSlices("frontend");
        var backend = builder.AddExecutable("backend", "unused", ".").WithSlices("backend");
        var explicitStart = new ExplicitStartupAnnotation();
        builder.Pipeline.WithFinalAction(WellKnownPipelineSteps.BeforeStart, _ =>
        {
            backend.WithAnnotation(explicitStart);
            if (becomesSelected)
            {
                backend.WithSlices("frontend");
            }
            return Task.CompletedTask;
        });
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var info = app.Services.GetRequiredService<SliceMetadataService>().GetInformation();
        var backendInfo = Assert.Single(info.Resources, resource => resource.Name == "backend");
        Assert.Multiple(
            () => Assert.Equal(becomesSelected ? new[] { "backend", "frontend" } : ["backend"], backendInfo.Slices),
            () => Assert.Equal(!becomesSelected ? SliceExclusionReason.NotInSelectedSlice : SliceExclusionReason.None, backendInfo.ExclusionReason),
            () => Assert.True(backendInfo.ExplicitStart),
            () => Assert.Contains(explicitStart, backend.Resource.Annotations));
    }

    [Fact]
    public async Task RepeatedBeforeStartRefreshesSelectionAndPreservesUserExplicitStart()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration["Aspire:Slice"] = "frontend";
        builder.AddExecutable("frontend", "unused", ".").WithSlices("frontend");
        var promoted = builder.AddExecutable("promoted", "unused", ".").WithSlices("backend");
        var manual = builder.AddExecutable("manual", "unused", ".").WithSlices("backend");
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);
        var explicitStart = new ExplicitStartupAnnotation();
        promoted.WithSlices("frontend");
        manual.WithSlices("frontend").WithAnnotation(explicitStart);
        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var information = app.Services.GetRequiredService<SliceMetadataService>().GetInformation();
        var promotedInfo = Assert.Single(information.Resources, resource => resource.Name == "promoted");
        var manualInfo = Assert.Single(information.Resources, resource => resource.Name == "manual");
        Assert.Multiple(
            () => Assert.False(promoted.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>()),
            () => Assert.Equal(SliceExclusionReason.None, promotedInfo.ExclusionReason),
            () => Assert.False(promotedInfo.ExplicitStart),
            () => Assert.Same(explicitStart, Assert.Single(manual.Resource.Annotations.OfType<ExplicitStartupAnnotation>())),
            () => Assert.Equal(SliceExclusionReason.None, manualInfo.ExclusionReason),
            () => Assert.True(manualInfo.ExplicitStart));
    }

    [Fact]
    public async Task FailedRepeatedBeforeStartPreservesSelectionAndMetadata()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration["Aspire:Slice"] = "frontend";
        var frontend = builder.AddExecutable("frontend", "unused", ".").WithSlices("frontend");
        var backend = builder.AddExecutable("backend", "unused", ".").WithSlices("backend");
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);
        var metadata = app.Services.GetRequiredService<SliceMetadataService>();
        var originalInformation = metadata.GetInformation();
        var originalAnnotation = Assert.Single(backend.Resource.Annotations.OfType<ExplicitStartupAnnotation>());
        builder.Configuration["Aspire:Slice"] = "undefined";

        var exception = await Assert.ThrowsAsync<DistributedApplicationException>(
            () => app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken));

        Assert.Contains("undefined", exception.Message);
        Assert.Same(originalInformation, metadata.GetInformation());
        Assert.Same(originalAnnotation, Assert.Single(backend.Resource.Annotations.OfType<ExplicitStartupAnnotation>()));
        Assert.False(frontend.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
    }

    [Fact]
    public async Task ClearingSelectionRemovesOnlySyntheticExplicitStart()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration["Aspire:Slice"] = "frontend";
        builder.AddExecutable("frontend", "unused", ".").WithSlices("frontend");
        var automatic = builder.AddExecutable("automatic", "unused", ".").WithSlices("backend");
        var manual = builder.AddExecutable("manual", "unused", ".").WithSlices("backend");
        var explicitStart = new ExplicitStartupAnnotation();
        manual.WithAnnotation(explicitStart);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);
        builder.Configuration["Aspire:Slice"] = null;
        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var information = app.Services.GetRequiredService<SliceMetadataService>().GetInformation();
        var automaticInfo = Assert.Single(information.Resources, resource => resource.Name == "automatic");
        var manualInfo = Assert.Single(information.Resources, resource => resource.Name == "manual");
        Assert.Multiple(
            () => Assert.Null(information.SelectedSlice),
            () => Assert.False(automatic.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>()),
            () => Assert.Equal(SliceExclusionReason.None, automaticInfo.ExclusionReason),
            () => Assert.False(automaticInfo.ExplicitStart),
            () => Assert.Same(explicitStart, Assert.Single(manual.Resource.Annotations.OfType<ExplicitStartupAnnotation>())),
            () => Assert.True(manualInfo.ExplicitStart));
    }

    [Fact]
    public async Task ConfigurationOnlyInvalidSelectionFailsBeforeStarting()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration["Aspire:Slices:0"] = "local";
        builder.Configuration["Aspire:Slice"] = "missing";
        await using var app = builder.Build();

        var exception = await Assert.ThrowsAsync<DistributedApplicationException>(
            () => app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken));

        Assert.Equal("Slice 'missing' is invalid. Select one of: local.", exception.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SelectionWithoutDefinitionsOrMembershipsFailsBeforeStarting(bool commandLine)
    {
        using var builder = TestDistributedApplicationBuilder.Create(
            commandLine ? ["--Aspire:Slice=catalog"] : []);
        if (!commandLine)
        {
            builder.Configuration["Aspire:Slice"] = "catalog";
        }
        var resource = builder.AddExecutable("worker", "unused", ".");
        await using var app = builder.Build();

        var exception = await Assert.ThrowsAsync<DistributedApplicationException>(
            () => app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken));

        Assert.Equal("Slice 'catalog' is invalid. No slices have been defined.", exception.Message);
        Assert.False(resource.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task NoSelectionWithoutDefinitionsPreservesFullRun(string? selection)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration["Aspire:Slice"] = selection;
        var resource = builder.AddExecutable("worker", "unused", ".");
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var information = app.Services.GetRequiredService<SliceMetadataService>().GetInformation();
        Assert.Null(information.SelectedSlice);
        Assert.Empty(information.Slices);
        Assert.False(resource.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
    }

    [Theory]
    [InlineData("[\"catalog\", \"basket\"]", null, false)]
    [InlineData("[\"catalog\", \"basket\"]", null, true)]
    [InlineData("{\"name\": \"catalog\"}", null, false)]
    [InlineData("{\"name\": \"catalog\"}", null, true)]
    [InlineData("[\"catalog\", \"basket\"]", "catalog", false)]
    [InlineData("[\"catalog\", \"basket\"]", "catalog", true)]
    [InlineData("{\"name\": \"catalog\"}", "catalog", false)]
    [InlineData("{\"name\": \"catalog\"}", "catalog", true)]
    public async Task NonScalarSelectionsFailBeforeStarting(string selection, string? scalarValue, bool useMembershipApi)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        using var json = new MemoryStream(Encoding.UTF8.GetBytes(
            $$$"""{"Aspire": {"Slice": {{{selection}}}}}"""));
        builder.Configuration.AddJsonStream(json);
        if (scalarValue is not null)
        {
            builder.Configuration["Aspire:Slice"] = scalarValue;
        }
        var resource = builder.AddExecutable("catalog", "unused", ".");
        if (useMembershipApi)
        {
            resource.WithSlices("catalog");
        }
        await using var app = builder.Build();

        var exception = await Assert.ThrowsAsync<DistributedApplicationException>(
            () => app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken));

        Assert.Equal("Aspire:Slice must be a single slice name.", exception.Message);
        Assert.Single(app.Services.GetServices<SliceService>());
        Assert.False(resource.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublishingIgnoresNonScalarSelection(bool useMembershipApi)
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        builder.Configuration["Aspire:Slice:0"] = "catalog";
        var resource = builder.AddExecutable("catalog", "unused", ".");
        if (useMembershipApi)
        {
            resource.WithSlices("catalog");
        }
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        Assert.Null(app.Services.GetRequiredService<SliceMetadataService>().GetInformationOrDefault());
        Assert.False(resource.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
    }

    [Theory]
    [InlineData("\"local\"")]
    [InlineData("[null]")]
    [InlineData("[[\"local\"]]")]
    [InlineData("{\"name\":\"local\"}")]
    public async Task InvalidConfigurationDefinitionsFailBeforeStarting(string definitions)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        using var json = new MemoryStream(Encoding.UTF8.GetBytes(
            $$$"""{"Aspire": {"Slices": {{{definitions}}}}}"""));
        builder.Configuration.AddJsonStream(json);
        await using var app = builder.Build();

        await Assert.ThrowsAsync<DistributedApplicationException>(
            () => app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublishingIgnoresConfigurationOnlySlices(bool defineGroups)
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        if (defineGroups)
        {
            builder.Configuration["Aspire:Slices:0"] = "local";
        }
        builder.Configuration["Aspire:Slice"] = "missing";
        var resource = builder.AddExecutable("worker", "unused", ".");
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        Assert.Null(app.Services.GetRequiredService<SliceMetadataService>().GetInformationOrDefault());
        Assert.False(resource.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingReferencedResourcesAddWaitWithoutEvaluatingCallbacks(bool expression)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration["Aspire:Slices:0"] = "frontend";
        builder.Configuration["Aspire:Slices:1"] = "backend";
        builder.Configuration["Aspire:Slice"] = "frontend";
        var dependency = builder.AddExecutable("backend", "unused", ".")
            .WithHttpEndpoint().WithSlices("backend");
        var endpoint = dependency.GetEndpoint("http");
        object argument = expression ? ReferenceExpression.Create($"--server={endpoint}") : endpoint;
        var frontend = builder.AddExecutable("frontend", "unused", ".", new object[] { argument }).WithSlices("frontend");
        var callbacks = 0;
        frontend.WithArgs(context => { Interlocked.Increment(ref callbacks); });
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        Assert.Same(dependency.Resource, Assert.Single(frontend.Resource.Annotations.OfType<WaitAnnotation>()).Resource);
        Assert.True(dependency.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.False(frontend.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.Equal(0, callbacks);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task CallbackOnlyReferencesCanBeDeclaredWithoutEvaluatingCallbacks(bool argumentCallback, bool declareRelationship)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration["Aspire:Slice"] = "frontend";
        var backend = builder.AddExecutable("backend", "unused", ".")
            .WithHttpEndpoint().WithSlices("backend");
        var frontend = builder.AddExecutable("frontend", "unused", ".").WithSlices("frontend");
        var callbacks = 0;
        if (argumentCallback)
        {
            frontend.WithArgs(context =>
            {
                Interlocked.Increment(ref callbacks);
                context.Args.Add(backend.GetEndpoint("http"));
            });
        }
        else
        {
            frontend.WithEnvironment(context =>
            {
                Interlocked.Increment(ref callbacks);
                context.EnvironmentVariables["BACKEND"] = backend.GetEndpoint("http");
            });
        }
        if (declareRelationship)
        {
            frontend.WithReferenceRelationship(backend);
        }
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);
        if (declareRelationship)
        {
            Assert.Same(backend.Resource, Assert.Single(frontend.Resource.Annotations.OfType<WaitAnnotation>()).Resource);
        }
        else
        {
            Assert.Empty(frontend.Resource.Annotations.OfType<WaitAnnotation>());
        }
        Assert.False(frontend.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.True(backend.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.Equal(0, callbacks);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SelectedReferencesDoNotAddReadinessWaits(bool expression)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration["Aspire:Slice"] = "frontend";
        var backend = builder.AddExecutable("backend", "unused", ".")
            .WithHttpEndpoint().WithSlices("frontend");
        var endpoint = backend.GetEndpoint("http");
        object argument = expression ? ReferenceExpression.Create($"--server={endpoint}") : endpoint;
        var frontend = builder.AddExecutable("frontend", "unused", ".", new object[] { argument }).WithSlices("frontend");
        var callbacks = 0;
        frontend.WithArgs(context => Interlocked.Increment(ref callbacks));
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var relationship = Assert.Single(frontend.Resource.Annotations.OfType<ResourceRelationshipAnnotation>());
        Assert.Same(backend.Resource, relationship.Resource);
        Assert.Equal(KnownRelationshipTypes.Reference, relationship.Type);
        Assert.Empty(frontend.Resource.Annotations.OfType<WaitAnnotation>());
        Assert.False(frontend.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.False(backend.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.Equal(0, callbacks);
    }

    [Fact]
    public async Task OptionalExecutionDependencyCanBeExcludedFromInitialSelection()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration["Aspire:Slice"] = "frontend";
        var backend = builder.AddExecutable("backend", "unused", ".").WithSlices("backend");
        var frontend = builder.AddExecutable("frontend", "unused", ".")
            .WithSlices("frontend")
            .WithOptionalSliceReference(backend);
        var callbacks = 0;
        frontend.WithArgs(_ => Interlocked.Increment(ref callbacks));
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        Assert.False(frontend.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.True(backend.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.Contains(
            frontend.Resource.Annotations.OfType<ResourceRelationshipAnnotation>(),
            annotation => ReferenceEquals(annotation.Resource, backend.Resource) &&
                annotation.Type == KnownRelationshipTypes.Reference);
        Assert.Equal(0, callbacks);
    }

    [Fact]
    public async Task SelectedResourceWaitsForExplicitlyStartedDependencyEvenWhenBothAreMembers()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration["Aspire:Slice"] = "frontend";
        var backend = builder.AddExecutable("backend", "unused", ".")
            .WithSlices("frontend").WithExplicitStart();
        var frontend = builder.AddExecutable("frontend", "unused", ".")
            .WithSlices("frontend").WithReferenceRelationship(backend);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var blocker = Assert.Single(Assert.Single(frontend.Resource.Annotations.OfType<SliceBlockAnnotation>()).Blockers);
        Assert.Same(backend.Resource, blocker.Resource);
        Assert.False(blocker.Excluded);
        Assert.True(backend.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.False(frontend.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
    }

    [Theory]
    [InlineData(WaitType.WaitUntilHealthy)]
    [InlineData(WaitType.WaitUntilStarted)]
    [InlineData(WaitType.WaitForCompletion)]
    public async Task SelectedResourcePreservesAuthoredWaitForExcludedDependency(WaitType waitType)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration["Aspire:Slice"] = "frontend";
        var backend = builder.AddExecutable("backend", "unused", ".").WithSlices("backend");
        var frontend = builder.AddExecutable("frontend", "unused", ".").WithSlices("frontend");
        switch (waitType)
        {
            case WaitType.WaitUntilHealthy:
                frontend.WaitFor(backend, WaitBehavior.StopOnResourceUnavailable);
                break;
            case WaitType.WaitUntilStarted:
                frontend.WaitForStart(backend);
                break;
            case WaitType.WaitForCompletion:
                frontend.WaitForCompletion(backend, exitCode: 42);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(waitType));
        }
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        var wait = Assert.Single(frontend.Resource.Annotations.OfType<WaitAnnotation>());
        Assert.Same(backend.Resource, wait.Resource);
        Assert.Equal(waitType, wait.WaitType);
    }

    [Fact]
    public async Task ConnectionStringReferencesAreValidatedTransitively()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration["Aspire:Slice"] = "frontend";
        var database = builder.AddContainer("database", "image").WithSlices("backend")
            .WithEndpoint(name: "tcp", scheme: "tcp", targetPort: 1234);
        var connection = builder.AddConnectionString("connection", ReferenceExpression.Create($"{database.GetEndpoint("tcp")}"));
        var frontend = builder.AddExecutable("frontend", "unused", ".")
            .WithSlices("frontend").WithReference(connection, optional: true);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        Assert.Same(database.Resource, Assert.Single(frontend.Resource.Annotations.OfType<WaitAnnotation>()).Resource);
        Assert.False(frontend.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.True(database.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("catalog")]
    [InlineData("CATALOG")]
    [InlineData("basket")]
    public async Task SelectionStartsOnlyDirectMembersAndPreservesFullRuns(string? selection)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration["Aspire:Slice"] = selection;
        var catalog = builder.AddContainer("catalog", "image").WithSlices("catalog");
        var basket = builder.AddExecutable("basket", "unused", ".").WithSlices("basket");
        var shared = builder.AddExecutable("shared", "unused", ".").WithSlices("basket", "catalog");
        var ungrouped = builder.AddExecutable("ungrouped", "unused", ".");
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        Assert.Equal(selection == "basket", catalog.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.Equal(selection is "catalog" or "CATALOG", basket.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.False(shared.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.Equal(!string.IsNullOrEmpty(selection), ungrouped.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
    }

    [Fact]
    public async Task SelectionDoesNotModifyOptedOutResources()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration["Aspire:Slice"] = "catalog";
        builder.AddExecutable("catalog", "unused", ".").WithSlices("catalog");
        var automatic = builder.AddExecutable("automatic", "unused", ".")
            .WithAnnotation(new ExcludeFromSliceSelectionAnnotation());
        var manual = builder.AddExecutable("manual", "unused", ".").WithExplicitStart()
            .WithAnnotation(new ExcludeFromSliceSelectionAnnotation());
        var differentGroup = builder.AddExecutable("different-group", "unused", ".").WithSlices("basket")
            .WithAnnotation(new ExcludeFromSliceSelectionAnnotation());
        var ungrouped = builder.AddExecutable("ungrouped", "unused", ".");
        await using var app = builder.Build();
        var originalAnnotations = new[] { automatic.Resource, manual.Resource, differentGroup.Resource }
            .ToDictionary(resource => resource, resource => resource.Annotations.ToArray());

        app.Services.GetRequiredService<SliceService>()
            .Configure(app.Services.GetRequiredService<DistributedApplicationModel>());

        foreach (var (resource, annotations) in originalAnnotations)
        {
            Assert.Equal(annotations, resource.Annotations);
        }
        Assert.True(ungrouped.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
    }

    [Fact]
    public async Task MembershipIsAdditiveAndImplicitlyDeclaresNames()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration["Aspire:Slice"] = "second";
        var resource = builder.AddExecutable("worker", "unused", ".")
            .WithSlices("first")
            .WithSlices("FIRST", "second");
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["first", "second"], resource.Resource.Annotations.OfType<SliceAnnotation>().Select(annotation => annotation.SliceName));
        Assert.False(resource.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GroupNamesUseOrdinalIgnoreCaseUnderTurkishCulture(bool declared)
    {
        var originalCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("tr-TR");
            using var builder = TestDistributedApplicationBuilder.Create();
            builder.Configuration["Aspire:Slice"] = "FILE";
            if (declared)
            {
                builder.Configuration["Aspire:Slices:0"] = "file";
                builder.Configuration["Aspire:Slices:1"] = "fıle";
            }
            var selected = builder.AddExecutable("selected", "unused", ".").WithSlices("file", "FILE");
            var other = builder.AddExecutable("other", "unused", ".").WithSlices("fıle");
            await using var app = builder.Build();

            await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

            Assert.False(selected.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
            Assert.True(other.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
            Assert.Equal(["file"], selected.Resource.Annotations.OfType<SliceAnnotation>().Select(annotation => annotation.SliceName));
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
        }
    }

    [Fact]
    public async Task SelectionWaitsForTheFirstExcludedDependencyOnAPath()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration["Aspire:Slice"] = "frontend";
        var database = builder.AddContainer("database", "image").WithSlices("backend");
        var child = builder.AddConnectionString("connection", ReferenceExpression.Create($"{database.GetEndpoint("tcp")}"));
        database.WithEndpoint(name: "tcp", scheme: "tcp", targetPort: 1234);
        var migration = builder.AddExecutable("migration", "unused", ".")
            .WithSlices("backend").WaitFor(database);
        var api = builder.AddExecutable("api", "unused", ".")
            .WithSlices("backend").WaitForCompletion(migration).WithReference(child);
        var frontend = builder.AddExecutable("frontend", "unused", ".")
            .WithSlices("frontend").WithReferenceRelationship(api);
        var unrelated = builder.AddContainer("unrelated", "image").WithSlices("backend");
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        foreach (var resource in new IResource[] { database.Resource, child.Resource, migration.Resource, api.Resource, unrelated.Resource })
        {
            Assert.True(resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        }
        Assert.False(frontend.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.Same(api.Resource, Assert.Single(frontend.Resource.Annotations.OfType<WaitAnnotation>()).Resource);
    }

    [Theory]
    [InlineData("catalog")]
    [InlineData("basket")]
    public async Task DisplayAndReferenceRelationshipsDoNotInheritMembershipOrSelectParents(string parentGroup)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration["Aspire:Slice"] = "catalog";
        var parent = builder.AddContainer("cache", "image").WithSlices(parentGroup);
        var child = builder.AddExecutable("admin", "unused", ".").WithParentRelationship(parent);
        var overrideChild = builder.AddExecutable("other-admin", "unused", ".")
            .WithParentRelationship(parent).WithSlices("catalog");
        var reference = builder.AddExecutable("reference", "unused", ".").WithReferenceRelationship(parent);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        Assert.True(child.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.True(reference.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.False(overrideChild.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.Equal(parentGroup != "catalog", parent.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
    }

    [Fact]
    public async Task ExplicitStartIsPreservedAndDoesNotSelectItsDependencies()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration["Aspire:Slice"] = "catalog";
        builder.Configuration["Aspire:Slices:0"] = "catalog";
        builder.Configuration["Aspire:Slices:1"] = "basket";
        var dependency = builder.AddContainer("cache", "image").WithSlices("basket");
        var explicitResource = builder.AddExecutable("explicit", "unused", ".")
            .WithSlices("catalog").WithExplicitStart().WaitFor(dependency);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        Assert.True(explicitResource.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.True(dependency.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
    }

    [Fact]
    public async Task ConfigurationDefinitionsAllowGroupsWithoutMembers()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration["Aspire:Slices:0"] = "catalog";
        builder.Configuration["Aspire:Slice"] = "BASKET";
        builder.Configuration["Aspire:Slices:1"] = "basket";
        var resource = builder.AddExecutable("catalog", "unused", ".").WithSlices("catalog");
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        Assert.True(resource.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("catalog,basket")]
    [InlineData("catalog;basket")]
    [InlineData(" catalog ")]
    public async Task InvalidSelectionsFailBeforeStarting(string selection)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration["Aspire:Slice"] = selection;
        builder.Configuration["Aspire:Slices:0"] = "catalog";
        builder.Configuration["Aspire:Slices:1"] = "basket";
        var resource = builder.AddExecutable("catalog", "unused", ".").WithSlices("catalog");
        await using var app = builder.Build();

        await Assert.ThrowsAsync<DistributedApplicationException>(
            () => app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken));

        Assert.False(resource.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
    }

    [Fact]
    public async Task UndefinedMembershipFailsEvenWithoutSelection()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration["Aspire:Slices:0"] = "catalog";
        builder.AddExecutable("basket", "unused", ".").WithSlices("basket");
        await using var app = builder.Build();

        await Assert.ThrowsAsync<DistributedApplicationException>(
            () => app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData(" catalog")]
    [InlineData("catalog ")]
    [InlineData("catalog,basket")]
    [InlineData("catalog;basket")]
    public void InvalidNamesAreRejectedWithPublicParameterNames(string? name)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var resource = builder.AddExecutable("worker", "unused", ".");

        var annotationException = Assert.ThrowsAny<ArgumentException>(() => new SliceAnnotation(name!));
        var singleGroupException = Assert.ThrowsAny<ArgumentException>(() => resource.WithSlices([name!]));
        var multipleGroupsException = Assert.ThrowsAny<ArgumentException>(() => resource.WithSlices("valid", name!));

        Assert.Equal("sliceName", annotationException.ParamName);
        Assert.Equal("sliceNames", singleGroupException.ParamName);
        Assert.Equal("sliceNames", multipleGroupsException.ParamName);
        Assert.All(new[] { annotationException, singleGroupException, multipleGroupsException },
            exception => Assert.Equal(name is null ? typeof(ArgumentNullException) : typeof(ArgumentException), exception.GetType()));
        Assert.Empty(resource.Resource.Annotations.OfType<SliceAnnotation>());
    }

    [Fact]
    public async Task PublishingIgnoresSliceSelection()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        builder.Configuration["Aspire:Slice"] = "invalid";
        var resource = builder.AddContainer("catalog", "image").WithSlices("catalog");
        await using var app = builder.Build();

        app.Services.GetRequiredService<SliceService>().Configure(app.Services.GetRequiredService<DistributedApplicationModel>());

        Assert.False(resource.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
    }

    [Fact]
    public async Task ReferenceCycleWaitsForExcludedMember()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration["Aspire:Slice"] = "selected";
        var first = builder.AddExecutable("first", "unused", ".").WithSlices("selected");
        var second = builder.AddExecutable("second", "unused", ".");
        first.WithReferenceRelationship(second);
        second.WithReferenceRelationship(first);

        await using var app = builder.Build();
        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        Assert.Same(second.Resource, Assert.Single(first.Resource.Annotations.OfType<WaitAnnotation>()).Resource);
        Assert.False(first.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.True(second.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
    }

    [Fact]
    public async Task ReferenceCycleWithSelectedMembersSucceeds()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration["Aspire:Slice"] = "selected";
        var first = builder.AddExecutable("first", "unused", ".").WithSlices("selected");
        var second = builder.AddExecutable("second", "unused", ".").WithSlices("selected");
        first.WithReferenceRelationship(second);
        second.WithReferenceRelationship(first);
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        Assert.False(first.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.False(second.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
    }

    [Theory]
    [InlineData("NotStarted")]
    [InlineData("Exited")]
    [InlineData("Running")]
    public async Task StartingExcludedResourceDoesNotStartDependenciesOrPrepareSnapshots(string dependencyState)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration["Aspire:Slice"] = "catalog";
        builder.Configuration["Aspire:Slices:0"] = "catalog";
        builder.Configuration["Aspire:Slices:1"] = "basket";
        var started = new ConcurrentQueue<string>();
        var dependency = builder.AddExecutable("dependency", "unused", ".").WithSlices("basket");
        var resource = builder.AddExecutable("worker", "unused", ".").WithSlices("basket").WaitFor(dependency);
        foreach (var member in new[] { dependency, resource })
        {
            member.WithCommand(KnownResourceCommands.StartCommand, "Start", _ =>
            {
                started.Enqueue(member.Resource.Name);
                return Task.FromResult(CommandResults.Success());
            });
        }
        await using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken);

        await app.ResourceNotifications.PublishUpdateAsync(dependency.Resource, snapshot => snapshot with { State = dependencyState });
        await app.ResourceNotifications.PublishUpdateAsync(resource.Resource, snapshot => snapshot with { State = KnownResourceStates.NotStarted });
        Assert.True(app.ResourceNotifications.TryGetCurrentState(dependency.Resource.Name, out var dependencyBefore));
        Assert.True(app.ResourceNotifications.TryGetCurrentState(resource.Resource.Name, out var resourceBefore));

        var result = await app.ResourceCommands.ExecuteCommandAsync(resource.Resource, KnownResourceCommands.StartCommand, TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Message);
        Assert.Equal(["worker"], started);
        Assert.True(app.ResourceNotifications.TryGetCurrentState(dependency.Resource.Name, out var dependencyAfter));
        Assert.True(app.ResourceNotifications.TryGetCurrentState(resource.Resource.Name, out var resourceAfter));
        Assert.Same(dependencyBefore.Snapshot, dependencyAfter.Snapshot);
        Assert.Same(resourceBefore.Snapshot, resourceAfter.Snapshot);
    }
}
