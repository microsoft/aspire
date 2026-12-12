// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIRESLICES001 // Tests TestShop slice scenarios.

using System.Runtime.CompilerServices;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SamplesIntegrationTests;
using Xunit;

namespace Aspire.Playground.Tests;

public class SliceTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(null)]
    [InlineData("storefront.pfx")]
    public async Task TestShopCertificateIsOptionalWhenRunning(string? value)
    {
        var builder = await DistributedApplicationTestingBuilder.CreateAsync<Projects.TestShop_AppHost>();
        builder.Configuration["Parameters:storefront-certificate"] = value;
        var certificate = Assert.IsType<ParameterResource>(GetResource(builder, "storefront-certificate"));

        Assert.False(certificate.Required);
        Assert.Equal(value, await certificate.GetValueAsync(TestContext.Current.CancellationToken));

        var input = Assert.Single(certificate.Annotations.OfType<InputGeneratorAnnotation>()).InputGenerator(certificate);
        Assert.Equal(InputType.File, input.InputType);
        Assert.Equal(".pem,.pfx,.crt", input.FileFilter);

        await using var app = await builder.BuildAsync();
    }

    [Fact]
    public async Task TestShopCertificateRemainsCompatibleWithManifestPublishing()
    {
        var builder = await DistributedApplicationTestingBuilder.CreateAsync<Projects.TestShop_AppHost>(
            ["--publisher", "manifest"]);
        var certificate = Assert.IsType<ParameterResource>(GetResource(builder, "storefront-certificate"));

        Assert.True(certificate.Required);

        await using var app = await builder.BuildAsync();
    }

    [Fact]
    public async Task TestShopStructuralAndRelationshipResourcesUseExpectedSlices()
    {
        var builder = await DistributedApplicationTestFactory.CreateAsync(typeof(Projects.TestShop_AppHost), output);
        var postgres = Assert.Single(builder.Resources, resource => resource.Name == "postgres");
        AssertSlices(postgres, "catalog", "frontend");

        var database = Assert.Single(builder.Resources, resource => resource.Name == "catalogdb");
        Assert.Empty(GetSliceNames(database));
        Assert.Same(postgres, Assert.IsAssignableFrom<IResourceWithParent>(database).Parent);

        var pgAdmin = Assert.Single(builder.Resources, resource => resource.Name == "pgadmin");
        AssertSlices(pgAdmin, "catalog");
        Assert.IsNotAssignableFrom<IResourceWithParent>(pgAdmin);

        foreach (var name in GetDashboardDevelopmentResourceNames(builder.Resources))
        {
            AssertSlices(GetResource(builder, name), "basket");
        }

        await using var app = await builder.BuildAsync();
    }

    [Fact]
    public async Task TestShopSharedResourcesDeclareExpectedSlices()
    {
        var builder = await DistributedApplicationTestFactory.CreateAsync(typeof(Projects.TestShop_AppHost), output);
        AssertSlices(GetResource(builder, "catalogdbapp"), "catalog", "frontend");
        AssertSlices(GetResource(builder, "catalogservice"), "catalog", "frontend");
        AssertSlices(GetResource(builder, "basketcache"), "basket", "frontend");
        AssertSlices(GetResource(builder, "basketservice"), "basket", "frontend");
        AssertSlices(GetResource(builder, "messaging"), "basket", "orders", "frontend");
        AssertSlices(GetResource(builder, "frontend"), "frontend");
        AssertSlices(GetResource(builder, "apigateway"), "frontend");
        AssertSlices(GetResource(builder, "orderprocessor"), "orders", "order-worker");
        AssertSlices(GetResource(builder, "storefront-promotion"), "frontend");
        AssertSlices(GetResource(builder, "low-stock-threshold"), "catalog", "frontend");
        AssertSlices(GetResource(builder, "checkout-signing-key"), "basket", "frontend");

        await using var app = await builder.BuildAsync();
    }

    [Fact]
    public async Task TestShopExplicitStartResourceKeepsItsSliceMembership()
    {
        var builder = await DistributedApplicationTestFactory.CreateAsync(typeof(Projects.TestShop_AppHost), output);
        var activityGenerator = GetResource(builder, "activity-generator");

        AssertSlices(activityGenerator, "frontend");
        Assert.True(activityGenerator.HasAnnotationOfType<ExplicitStartupAnnotation>());

        await using var app = await builder.BuildAsync();
    }

    [Fact]
    public async Task TestShopSlicesCompletePreflightAndApplyExpectedDecisions()
    {
        await AssertSliceSelectionAsync(
            "catalog",
            ["catalogdb", "catalogservice"],
            ["basketservice", "orderprocessor"]);
        await AssertSliceSelectionAsync(
            "basket",
            ["rediscommander", "redisinsight", "basketservice", "messaging"],
            ["catalogservice", "orderprocessor"]);
        await AssertSliceSelectionAsync(
            "frontend",
            ["catalogdb", "basketservice", "frontend"],
            ["pgadmin", "orderprocessor"]);
        await AssertSliceSelectionAsync(
            "orders",
            ["messaging", "orderprocessor"],
            ["catalogservice", "frontend"]);
        await AssertSliceSelectionAsync(
            "order-worker",
            ["orderprocessor"],
            ["catalogservice", "frontend", "messaging"],
            verifyOrderWorkerWait: true);
    }

    private static async Task AssertSliceSelectionAsync(
        string slice,
        string[] selectedResourceNames,
        string[] excludedResourceNames,
        bool verifyOrderWorkerWait = false)
    {
        await using var factory = new PreflightOnlyDistributedApplicationFactory(
            typeof(Projects.TestShop_AppHost),
            slice);
        var startTask = factory.StartAsync(TestContext.Current.CancellationToken);
        var applicationTask = factory.Application;
        var completedTask = await Task.WhenAny(applicationTask, startTask)
            .WaitAsync(TestContext.Current.CancellationToken);
        if (ReferenceEquals(completedTask, startTask))
        {
            await startTask;
            throw new InvalidOperationException("The TestShop AppHost started before its application could be inspected.");
        }

        var app = await applicationTask;
        await ExecuteBeforeStartHooksAsync(app, TestContext.Current.CancellationToken);
        var model = app.Services.GetRequiredService<DistributedApplicationModel>();
        var omittedResourceNames = s_dashboardDevelopmentResourceNames
            .Except(GetDashboardDevelopmentResourceNames(model.Resources))
            .ToArray();
        selectedResourceNames = selectedResourceNames.Except(omittedResourceNames).ToArray();
        excludedResourceNames = excludedResourceNames.Except(omittedResourceNames).ToArray();

        Assert.Multiple(
            () => Assert.All(selectedResourceNames, name =>
                Assert.False(
                    GetResource(model, name).HasAnnotationOfType<ExplicitStartupAnnotation>(),
                    $"Resource '{name}' should be selected by slice '{slice}'.")),
            () => Assert.All(excludedResourceNames, name =>
                Assert.True(
                    GetResource(model, name).HasAnnotationOfType<ExplicitStartupAnnotation>(),
                    $"Resource '{name}' should be excluded by slice '{slice}'.")));

        if (verifyOrderWorkerWait)
        {
            var notifications = app.ResourceNotifications;
            var messaging = GetResource(model, "messaging");
            var worker = GetResource(model, "orderprocessor");
            await notifications.PublishUpdateAsync(messaging, snapshot => snapshot with { State = KnownResourceStates.NotStarted });
            using var waitCancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            waitCancellation.CancelAfter(TimeSpan.FromSeconds(15));
            var wait = notifications.WaitForDependenciesAsync(worker, waitCancellation.Token);
            try
            {
                var waiting = await notifications.WaitForResourceAsync(worker.Name,
                    e => e.Snapshot.State?.Text == KnownResourceStates.Waiting, waitCancellation.Token);
                var properties = waiting.Snapshot.Properties;
                Assert.Equal(["messaging"], Assert.IsType<string[]>(Assert.Single(properties, p => p.Name == "resource.sliceBlockedBy").Value));
                Assert.Equal(["not-in-slice"], Assert.IsType<string[]>(Assert.Single(properties, p => p.Name == "resource.sliceBlockedByReason").Value));
                Assert.Equal(["orderprocessor --health wait--> messaging"], Assert.IsType<string[]>(Assert.Single(properties, p => p.Name == "resource.sliceBlockedByPath").Value));
            }
            finally
            {
                await waitCancellation.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);
            }
        }
    }

    // TestShop adds the Redis tools inside `#if !SKIP_DASHBOARD_REFERENCE`. CI builds playground AppHosts with
    // SkipDashboardProjectReference=true (see playground/Directory.Build.targets), so they exist only in local builds.
    // Both tools come from the same block, so either both exist or neither does.
    private static readonly string[] s_dashboardDevelopmentResourceNames = ["rediscommander", "redisinsight"];

    private static string[] GetDashboardDevelopmentResourceNames(IEnumerable<IResource> resources)
    {
        var resourceList = resources.ToList();
        var presentNames = s_dashboardDevelopmentResourceNames
            .Where(name => resourceList.Any(resource => resource.Name == name))
            .ToArray();

        Assert.True(
            presentNames.Length is 0 || presentNames.Length == s_dashboardDevelopmentResourceNames.Length,
            $"Expected all or none of the dashboard-development resources, found: {string.Join(", ", presentNames)}.");
        return presentNames;
    }

    private static IResource GetResource(IDistributedApplicationTestingBuilder builder, string name) =>
        Assert.Single(builder.Resources, resource => resource.Name == name);

    private static IResource GetResource(DistributedApplicationModel model, string name) =>
        Assert.Single(model.Resources, resource => resource.Name == name);

    private static void AssertSlices(IResource resource, params string[] expected)
    {
        var actual = GetSliceNames(resource)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        Assert.Equal(expected.Order(StringComparer.OrdinalIgnoreCase).ToArray(), actual);
    }

    // Membership is stored in an internal annotation that wraps the public SliceHandle. This
    // project has no access to Aspire.Hosting internals, so read the handle by reflection.
    private static IEnumerable<string> GetSliceNames(IResource resource) =>
        resource.Annotations
            .Where(annotation => annotation.GetType().Name == "SliceMembershipAnnotation")
            .Select(annotation => Assert.IsType<SliceHandle>(annotation.GetType().GetProperty("Slice")!.GetValue(annotation)).Name);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "ExecuteBeforeStartHooksAsync")]
    private static extern Task ExecuteBeforeStartHooksAsync(DistributedApplication app, CancellationToken cancellationToken);

    private sealed class PreflightOnlyDistributedApplicationFactory(Type entryPoint, string slice)
        : DistributedApplicationFactory(entryPoint)
    {
        private readonly TaskCompletionSource<DistributedApplication> _application =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim _continueAfterBuild = new();
        private ConfigurationManager? _configuration;

        public Task<DistributedApplication> Application => _application.Task;

        protected override void OnBuilderCreated(DistributedApplicationBuilder applicationBuilder)
        {
            base.OnBuilderCreated(applicationBuilder);
            _configuration = applicationBuilder.Configuration;
            _configuration["Aspire:Slice"] = slice;
        }

        protected override void OnBuilt(DistributedApplication application)
        {
            base.OnBuilt(application);
            _application.TrySetResult(application);
            _continueAfterBuild.Wait();
        }

        public override async ValueTask DisposeAsync()
        {
            // The test invokes the before-start hooks directly while the entry point is paused after Build().
            // Switch to inspect mode before releasing it so the entry point does not run the hooks again.
            _configuration?["AppHost:Operation"] = "inspect";

            var disposeTask = default(ValueTask);
            try
            {
                // Base disposal cancels host startup before the entry point is allowed to continue to Run().
                disposeTask = base.DisposeAsync();
            }
            finally
            {
                _continueAfterBuild.Set();
            }

            await disposeTask.ConfigureAwait(false);
            _continueAfterBuild.Dispose();
        }
    }
}
