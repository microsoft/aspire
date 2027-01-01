// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Net;
using System.Text.RegularExpressions;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Tests.Utils;
using Aspire.TestUtilities;
using Microsoft.AspNetCore.InternalTesting;
using SamplesIntegrationTests;
using SamplesIntegrationTests.Infrastructure;
using Xunit;
using Xunit.Sdk;

namespace Aspire.Playground.Tests;

[RequiresFeature(TestFeature.ContainerRuntime)]
public class ProjectSpecificTests(ITestOutputHelper _testOutput)
{
    [Fact]
    public async Task EventHubsTest()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var appHost = await DistributedApplicationTestFactory.CreateAsync(typeof(Projects.EventHubs_AppHost), _testOutput);
        await using var app = await appHost.BuildAsync(cancellationToken);

        var consumer = Assert.Single(appHost.Resources, resource => resource.Name == "consumer");
        Assert.Contains(consumer.Annotations.OfType<WaitAnnotation>(), wait =>
            wait.Resource.Name == "checkpoints" && wait.WaitType == WaitType.WaitUntilHealthy);

        await app.StartAsync(cancellationToken);

        using var readiness = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        readiness.CancelAfter(TimeSpan.FromMinutes(5));
        await Task.WhenAll(
            app.ResourceNotifications.WaitForResourceHealthyAsync("eventhubns", WaitBehavior.StopOnResourceUnavailable, readiness.Token),
            app.ResourceNotifications.WaitForResourceHealthyAsync("ehstorage", WaitBehavior.StopOnResourceUnavailable, readiness.Token));

        using var client = AppHostTests.CreateHttpClientWithResilience(app, "api");
        foreach (var path in new[] { "/alive", "/health" })
        {
            using var response = await client.GetAsync(path, cancellationToken);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        const string consumerMessage = "Hello, from /test sent via producerClient";
        var consumed = app.WaitForTextAsync(consumerMessage, "consumer", cancellationToken);
        using var sendResponse = await client.GetAsync("/test", cancellationToken);
        Assert.Equal(HttpStatusCode.OK, sendResponse.StatusCode);

        try
        {
            await consumed.WaitAsync(TimeSpan.FromMinutes(2), cancellationToken);
        }
        catch (TimeoutException exception)
        {
            throw new XunitException($"Timed out waiting for the consumer message to be logged: '{consumerMessage}'", exception);
        }

        app.EnsureNoErrorsLogged();
        await app.StopAsync(cancellationToken);
    }

    [Fact]
    [QuarantinedTest("https://github.com/microsoft/aspire/issues/9171")]
    public async Task WithDockerfileTest()
    {
        var appHost = await DistributedApplicationTestFactory.CreateAsync(typeof(Projects.WithDockerfile_AppHost), _testOutput);
        await using var app = await appHost.BuildAsync();

        await app.StartAsync();
        await app.WaitForResources().WaitAsync(TestConstants.ExtraLongTimeoutTimeSpan);

        await app.WaitForTextAsync($"I'm Batman. - Batman")
                .WaitAsync(TestConstants.ExtraLongTimeoutTimeSpan);

        app.EnsureNoErrorsLogged();
        await app.StopAsync();
    }

    [Fact]
    [QuarantinedTest("https://github.com/microsoft/aspire/issues/9083")]
    public async Task KafkaTest()
    {
        var appHost = await DistributedApplicationTestFactory.CreateAsync(typeof(Projects.KafkaBasic_AppHost), _testOutput);
        await using var app = await appHost.BuildAsync();

        await app.StartAsync();
        await app.WaitForResources().WaitAsync(TestConstants.ExtraLongTimeoutTimeSpan);

        // Wait for the producer to start sending messages
        await app.WaitForTextAsync("Hello, World!").WaitAsync(TestConstants.ExtraLongTimeoutTimeSpan);

        // Wait for the consumer to receive some messages
        await WaitForAllTextAsync(app,
            [
                "Hello, World! 343",
                "Received 1000 messages."
            ],
            timeoutSecs: 120);

        app.EnsureNoErrorsLogged();
        await app.StopAsync();
    }

    [Fact]
    [RequiresFeature(TestFeature.ContainerRuntime)]
    [RequiresTools(["func"])]
    [ActiveIssue("https://github.com/microsoft/aspire/issues/9243")]
    public async Task AzureFunctionsTest()
    {
        var appHost = await DistributedApplicationTestFactory.CreateAsync(typeof(Projects.AzureFunctionsEndToEnd_AppHost), _testOutput);
        await using var app = await appHost.BuildAsync();

        await app.StartAsync();
        await app.WaitForResources().WaitAsync(TestConstants.ExtraLongTimeoutTimeSpan);

        // Wait for the 'Job host started' message as an indication
        // that the Functions host has initialized correctly
        await WaitForAllTextAsync(app,
            [
                "Worker process started and initialized."
            ],
            resourceName: "funcapp",
            timeoutSecs: 160);

        // Assert that HTTP triggers work correctly
        var response = await AppHostTests.CreateHttpClientWithResilience(app, "funcapp").GetAsync("/api/injected-resources");

        // The output contains multiple text lines.
        // There are some URLs which contain port number, but the port numbers may vary, so we replace those for test validation.
        var output = await response.Content.ReadAsStringAsync();
        output = Regex.Replace(output, pattern: @"(?<=http:\/\/127\.0\.0\.1:)\d+", replacement: "*");

        _testOutput.WriteLine($"[DEBUG] Response:\r\n{output}");
        var expectedStrings = new string[]
        {
            "Aspire-injected EventHubProducerClient namespace: localhost",
            "Aspire-injected QueueServiceClient URI: http://127.0.0.1:*/devstoreaccount1",
            "Aspire-injected BlobServiceClient URI: http://127.0.0.1:*/devstoreaccount1",
            "Aspire-injected BlobContainerClient URI: http://127.0.0.1:*/devstoreaccount1/myblobcontainer"
        };
        foreach (string s in expectedStrings)
        {
            Assert.Contains(s, output);
        }

        await WaitForAllTextAsync(app,
            [
                "Executed 'Functions.injected-resources'"
            ],
            resourceName: "funcapp",
            timeoutSecs: 160);

        using var apiServiceClient = AppHostTests.CreateHttpClientWithResilience(app, "apiservice");
        // Assert that Azure Storage Queue triggers work correctly
        await apiServiceClient.GetAsync("/publish/asq");
        await WaitForAllTextAsync(app,
            [
                "Executed 'Functions.MyAzureQueueTrigger'"
            ],
            resourceName: "funcapp",
            timeoutSecs: 160);

        // Assert that Azure Storage Blob triggers work correctly
        await apiServiceClient.GetAsync("/publish/blob");
        await WaitForAllTextAsync(app,
            [
                "Executed 'Functions.MyAzureBlobTrigger'"
            ],
            resourceName: "funcapp",
            timeoutSecs: 160);

        // Assert that EventHubs triggers work correctly
        await apiServiceClient.GetAsync("/publish/eventhubs");
        await WaitForAllTextAsync(app,
            [
                "Executed 'Functions.MyEventHubTrigger'"
            ],
            resourceName: "funcapp",
            timeoutSecs: 160);

#if !SKIP_UNSTABLE_EMULATORS // https://github.com/microsoft/aspire/issues/7066
        // Assert that ServiceBus triggers work correctly
        await apiServiceClient.GetAsync("/publish/asb");
        await WaitForAllTextAsync(app,
            [
                "Executed 'Functions.MyServiceBusTrigger'"
            ],
            resourceName: "funcapp",
            timeoutSecs: 160);
#endif

        // TODO: The following line is commented out because the test fails due to an erroneous log in the Functions App
        // resource that happens after the Functions host has been built. The error log shows up after the Functions
        // worker extension has been built and before the host has launched.
        // app.EnsureNoErrorsLogged();
        await app.StopAsync();
    }

    internal static Task WaitForAllTextAsync(DistributedApplication app, IEnumerable<string> logTexts, string? resourceName = null, int timeoutSecs = -1)
    {
        CancellationTokenSource cts = new();
        if (timeoutSecs > 0)
        {
            cts.CancelAfter(TimeSpan.FromSeconds(timeoutSecs));
        }

        return app.WaitForAllTextAsync(logTexts, resourceName, cts.Token);
    }
}
