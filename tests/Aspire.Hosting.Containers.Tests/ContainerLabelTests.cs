// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Utils;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aspire.Hosting.Containers.Tests;

public class ContainerLabelTests
{
    [Fact]
    public async Task WithLabelAndCallbacksSetLabels()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var container = builder.AddContainer("app", "image")
            .WithLabel("com.example.service", "app")
            .WithLabels(new Dictionary<string, string>
            {
                ["com.example.owner"] = "team-xyz",
                ["com.example.environment"] = "staging"
            })
            .WithLabel(context => context.Labels["com.example.resource"] = context.Resource.Name)
            .WithLabel(async context =>
            {
                await Task.Yield();
                context.Labels["com.example.mode"] = context.ExecutionContext.IsPublishMode ? "publish" : "run";
            });

        var labels = await GetLabelsAsync(container.Resource);

        Assert.Equal(new Dictionary<string, string>
        {
            ["com.example.service"] = "app",
            ["com.example.owner"] = "team-xyz",
            ["com.example.environment"] = "staging",
            ["com.example.resource"] = "app",
            ["com.example.mode"] = "run"
        }, labels);
    }

    [Fact]
    public async Task WithLabelReplacesEarlierValue()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var container = builder.AddContainer("app", "image")
            .WithLabel("com.example.a", "first")
            .WithLabel("com.example.b", "first")
            .WithLabel(context => context.Labels["com.example.a"] = "second")
            .WithLabel("com.example.b", "second");

        var labels = await GetLabelsAsync(container.Resource);

        Assert.Equal(new Dictionary<string, string>
        {
            ["com.example.a"] = "second",
            ["com.example.b"] = "second"
        }, labels);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SuppressLabelRemovesLabelWhateverTheCallOrder(bool suppressFirst)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var container = builder.AddContainer("app", "image");

        if (suppressFirst)
        {
            container.SuppressLabel("com.docker.compose.project");
        }

        container
            .WithLabel("com.docker.compose.project", "my-app")
            .WithLabel(context => context.Labels["com.docker.compose.project"] = "from-callback")
            .WithLabel("com.example.kept", "yes");

        if (!suppressFirst)
        {
            container.SuppressLabel("com.docker.compose.project");
        }

        var labels = await GetLabelsAsync(container.Resource);

        Assert.Equal(new Dictionary<string, string> { ["com.example.kept"] = "yes" }, labels);
    }

    [Fact]
    public void LabelMethodsValidateArguments()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var container = builder.AddContainer("app", "image");

        Assert.Throws<ArgumentNullException>(() => container.WithLabel(null!, "value"));
        Assert.Throws<ArgumentException>(() => container.WithLabel(" ", "value"));
        Assert.Throws<ArgumentNullException>(() => container.WithLabel("key", (string)null!));
        Assert.Throws<ArgumentException>(() => container.WithLabel("key", ""));
        Assert.Throws<ArgumentNullException>(() => container.WithLabel((Action<ContainerLabelCallbackContext>)null!));
        Assert.Throws<ArgumentNullException>(() => container.WithLabels(null!));
        Assert.Throws<ArgumentException>(() => container.SuppressLabel(""));

        // An invalid entry rejects the whole dictionary, so none of its labels are added.
        Assert.Throws<ArgumentException>(() => container.WithLabels(new Dictionary<string, string> { ["valid"] = "value", ["empty"] = "" }));

        Assert.Empty(container.Resource.Annotations.OfType<ContainerLabelCallbackAnnotation>());
    }

    private static Task<Dictionary<string, string>> GetLabelsAsync(IResource resource) =>
        resource.GetContainerLabelsAsync(new DistributedApplicationExecutionContext(DistributedApplicationOperation.Run), NullLogger.Instance);
}
