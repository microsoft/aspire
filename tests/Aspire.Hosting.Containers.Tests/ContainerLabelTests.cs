// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Utils;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aspire.Hosting.Containers.Tests;

public class ContainerLabelTests
{
    [Fact]
    public async Task WithContainerLabelAndCallbacksSetLabels()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var container = builder.AddContainer("app", "image")
            .WithContainerLabel("com.example.service", "app")
            .WithContainerLabels(new Dictionary<string, string>
            {
                ["com.example.owner"] = "team-xyz",
                ["com.example.environment"] = "staging"
            })
            .WithContainerLabel(context => context.Labels["com.example.resource"] = context.Resource.Name)
            .WithContainerLabel(async context =>
            {
                await Task.Yield();
                context.Labels["com.example.mode"] = context.ExecutionContext.IsPublishMode ? "publish" : "run";
            });

        var labels = await GetLabelsAsync(container.Resource);

        Assert.Equal(new Dictionary<string, object>
        {
            ["com.example.service"] = "app",
            ["com.example.owner"] = "team-xyz",
            ["com.example.environment"] = "staging",
            ["com.example.resource"] = "app",
            ["com.example.mode"] = "run"
        }, labels);
    }

    [Fact]
    public async Task WithContainerLabelReplacesEarlierValue()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var container = builder.AddContainer("app", "image")
            .WithContainerLabel("com.example.a", "first")
            .WithContainerLabel("com.example.b", "first")
            .WithContainerLabel(context => context.Labels["com.example.a"] = "second")
            .WithContainerLabel("com.example.b", "second");

        var labels = await GetLabelsAsync(container.Resource);

        Assert.Equal(new Dictionary<string, object>
        {
            ["com.example.a"] = "second",
            ["com.example.b"] = "second"
        }, labels);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SuppressContainerLabelRemovesLabelWhateverTheCallOrder(bool suppressFirst)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var container = builder.AddContainer("app", "image");

        if (suppressFirst)
        {
            container.SuppressContainerLabel("com.docker.compose.project");
        }

        container
            .WithContainerLabel("com.docker.compose.project", "my-app")
            .WithContainerLabel(context => context.Labels["com.docker.compose.project"] = "from-callback")
            .WithContainerLabel("com.example.kept", "yes");

        if (!suppressFirst)
        {
            container.SuppressContainerLabel("com.docker.compose.project");
        }

        var labels = await GetLabelsAsync(container.Resource);

        Assert.Equal(new Dictionary<string, object> { ["com.example.kept"] = "yes" }, labels);
    }

    [Fact]
    public async Task GetContainerLabelsAsyncReturnsExpressionsAfterApplyingCallbacksAndSuppression()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var parameter = builder.AddParameter("label-value", "configured-value");
        var expression = ReferenceExpression.Create($"{parameter.Resource}");
        var container = builder.AddContainer("app", "image")
            .SuppressContainerLabel("com.example.suppressed")
            .WithContainerLabel(context =>
            {
                context.Labels["com.example.suppressed"] = null!;
                context.Labels["com.example.expression"] = null!;
            })
            .WithContainerLabel(context => context.Labels["com.example.expression"] = expression);

        var label = Assert.Single(await GetLabelsAsync(container.Resource));
        Assert.Equal("com.example.expression", label.Key);
        Assert.Same(expression, label.Value);
    }

    [Fact]
    public async Task GetContainerLabelsAsyncRejectsEmptyCallbackValue()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var container = builder.AddContainer("app", "image")
            .WithContainerLabel(context => context.Labels["com.example.team"] = "");

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => GetLabelsAsync(container.Resource));

        Assert.Equal("Container label 'com.example.team' on resource 'app' must have a non-empty value.", exception.Message);
    }

    [Fact]
    public async Task WithContainerLabelInterpolatedStringKeepsReferences()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var web = builder.AddContainer("web", "image").WithHttpEndpoint(targetPort: 8080);
        var container = builder.AddContainer("app", "image")
            .WithContainerLabel("com.example.health", $"{web.GetEndpoint("http")}/health");

        var label = Assert.Single(await GetLabelsAsync(container.Resource));
        var expression = Assert.IsType<ReferenceExpression>(label.Value);
        Assert.Equal("{web.bindings.http.url}/health", expression.ValueExpression);
        Assert.Contains(container.Resource.Annotations.OfType<ResourceRelationshipAnnotation>(), r => r.Resource == web.Resource);
    }

    [Fact]
    public void LabelMethodsValidateArguments()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var container = builder.AddContainer("app", "image");

        Assert.Throws<ArgumentNullException>(() => container.WithContainerLabel(null!, "value"));
        Assert.Throws<ArgumentException>(() => container.WithContainerLabel(" ", "value"));
        Assert.Throws<ArgumentNullException>(() => container.WithContainerLabel("key", (string)null!));
        Assert.Throws<ArgumentException>(() => container.WithContainerLabel("key", ""));
        Assert.Throws<ArgumentException>(() => container.WithContainerLabel(" ", $"{container.Resource.Name}"));
        Assert.Throws<ArgumentNullException>(() => container.WithContainerLabel((Action<ContainerLabelCallbackContext>)null!));
        Assert.Throws<ArgumentNullException>(() => container.WithContainerLabels(null!));
        Assert.Throws<ArgumentException>(() => container.SuppressContainerLabel(""));

        // An invalid entry rejects the whole dictionary, so none of its labels are added.
        Assert.Throws<ArgumentException>(() => container.WithContainerLabels(new Dictionary<string, string> { ["valid"] = "value", ["empty"] = "" }));

        Assert.Empty(container.Resource.Annotations.OfType<ContainerLabelCallbackAnnotation>());
    }

    private static Task<Dictionary<string, object>> GetLabelsAsync(IResource resource) =>
        resource.GetContainerLabelsAsync(new DistributedApplicationExecutionContext(DistributedApplicationOperation.Run), NullLogger.Instance);
}
