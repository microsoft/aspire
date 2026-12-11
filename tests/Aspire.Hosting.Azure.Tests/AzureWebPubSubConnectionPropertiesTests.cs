// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Utils;

namespace Aspire.Hosting.Azure.Tests;

public class AzureWebPubSubConnectionPropertiesTests(ITestOutputHelper testOutputHelper)
{
    [Fact]
    public void AzureWebPubSubResourceGetConnectionPropertiesReturnsExpectedValues()
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);
        var webpubsub = builder.AddAzureWebPubSub("webpubsub");

        var resource = Assert.Single(builder.Resources.OfType<AzureWebPubSubResource>());
        var properties = ((IResourceWithConnectionString)resource).GetConnectionProperties().ToDictionary(x => x.Key, x => x.Value);

        Assert.Collection(
            properties,
            property =>
            {
                Assert.Equal("Uri", property.Key);
                Assert.Equal("{webpubsub.outputs.endpoint}", property.Value.ValueExpression);
            });
    }

    [Fact]
    public void AzureWebPubSubHubResourceGetConnectionPropertiesReturnsExpectedValues()
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);
        var webpubsub = builder.AddAzureWebPubSub("webpubsub");
        var hub = webpubsub.AddHub("chat");

        var properties = ((IResourceWithConnectionString)hub.Resource).GetConnectionProperties().ToDictionary(x => x.Key, x => x.Value);

        Assert.Collection(
            properties,
            property =>
            {
                Assert.Equal("Uri", property.Key);
                Assert.Equal("{webpubsub.outputs.endpoint}", property.Value.ValueExpression);
            },
            property =>
            {
                Assert.Equal("HubName", property.Key);
                Assert.Equal("chat", property.Value.ValueExpression);
            });
    }

    [Fact]
    public void AzureWebPubSubHubResourceGetConnectionPropertiesWithEmulatorReturnsExpectedValues()
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);
        var webpubsub = builder.AddAzureWebPubSub("webpubsub").RunAsEmulator();
        var hub = webpubsub.AddHub("chat");

        var properties = ((IResourceWithConnectionString)hub.Resource).GetConnectionProperties().ToDictionary(x => x.Key, x => x.Value);

        Assert.Collection(
            properties,
            property =>
            {
                Assert.Equal("Uri", property.Key);
                Assert.Equal("{webpubsub.bindings.emulator.url}", property.Value.ValueExpression);
            },
            property =>
            {
                Assert.Equal("HubName", property.Key);
                Assert.Equal("chat", property.Value.ValueExpression);
            });
    }

    [Theory]
    [InlineData(DistributedApplicationOperation.Publish, "string", "prod-chat")]
    [InlineData(DistributedApplicationOperation.Publish, "parameter", "{hubName.value}")]
    [InlineData(DistributedApplicationOperation.Publish, "output", "{names.outputs.hubName}")]
    [InlineData(DistributedApplicationOperation.Run, "string", "prod-chat")]
    [InlineData(DistributedApplicationOperation.Run, "parameter", "{hubName.value}")]
    public void ExistingAzureWebPubSubHubUsesExistingNameInConnectionValues(DistributedApplicationOperation operation, string nameKind, string expectedHubName)
    {
        using var builder = TestDistributedApplicationBuilder.Create(operation);
        var hub = builder.AddAzureWebPubSub("webpubsub").AddHub("chat");

        if (nameKind == "output")
        {
            var names = builder.AddBicepTemplateString("names", "output hubName string = 'prod-chat'");
            hub.WithAnnotation(new ExistingAzureResourceAnnotation(names.GetOutput("hubName")));
        }
        else if (operation == DistributedApplicationOperation.Publish)
        {
            _ = nameKind == "parameter"
                ? hub.PublishAsExisting(builder.AddParameter("hubName"), resourceGroupParameter: null)
                : hub.PublishAsExisting("prod-chat", resourceGroup: null);
        }
        else
        {
            _ = nameKind == "parameter"
                ? hub.RunAsExisting(builder.AddParameter("hubName"), resourceGroupParameter: null)
                : hub.RunAsExisting("prod-chat", resourceGroup: null);
        }

        var resource = (IResourceWithConnectionString)hub.Resource;
        var properties = resource.GetConnectionProperties().ToDictionary(x => x.Key, x => x.Value);

        Assert.Equal($"Endpoint={{webpubsub.outputs.endpoint}};Hub={expectedHubName}", resource.ConnectionStringExpression.ValueExpression);
        Assert.Equal(expectedHubName, properties["HubName"].ValueExpression);
    }

    [Fact]
    public void EmulatedAzureWebPubSubHubKeepsHubNameWhenMarkedExisting()
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);
        var hub = builder.AddAzureWebPubSub("webpubsub").RunAsEmulator()
            .AddHub("chat")
            .RunAsExisting("prod-chat", resourceGroup: null);

        var properties = ((IResourceWithConnectionString)hub.Resource).GetConnectionProperties().ToDictionary(x => x.Key, x => x.Value);

        Assert.Equal("chat", properties["HubName"].ValueExpression);
    }
}
