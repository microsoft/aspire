// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Utils;
using Aspire.TestUtilities;
using Azure.Storage.Blobs;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Azure.Storage.Queues;

namespace Aspire.Hosting.Azure.Tests;

public class AzureStorageEmulatorFunctionalTests(ITestOutputHelper testOutputHelper)
{
    // Resource snapshot property that carries the Docker container ID (KnownProperties.Container.Id is internal).
    private const string ContainerIdPropertyName = "container.id";

    [Fact]
    [RequiresFeature(TestFeature.ContainerRuntime)]
    public async Task VerifyWaitForOnAzureStorageEmulatorForBlobsBlocksDependentResources()
    {
        var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);

        var healthCheckTcs = new TaskCompletionSource<HealthCheckResult>();
        builder.Services.AddHealthChecks().AddAsyncCheck("blocking_check", () =>
        {
            return healthCheckTcs.Task;
        });

        var storage = builder.AddAzureStorage("resource")
                              .RunAsEmulator()
                              .WithHealthCheck("blocking_check");

        var blobs = storage.AddBlobs("blobs");
        var queues = storage.AddQueues("queues");
        var tables = storage.AddTables("tables");

        var dependentResource = builder.AddContainer("nginx", "mcr.microsoft.com/cbl-mariner/base/nginx", "1.22")
                                       .WaitFor(blobs)
                                       .WaitFor(queues)
                                       .WaitFor(tables);

        using var app = builder.Build();

        var pendingStart = app.StartAsync(cts.Token);

        var rns = app.Services.GetRequiredService<ResourceNotificationService>();

        await rns.WaitForResourceAsync(storage.Resource.Name, KnownResourceStates.Running, cts.Token);

        await rns.WaitForResourceAsync(dependentResource.Resource.Name, KnownResourceStates.Waiting, cts.Token);

        healthCheckTcs.SetResult(HealthCheckResult.Healthy());

        await rns.WaitForResourceHealthyAsync(blobs.Resource.Name, cts.Token);
        await rns.WaitForResourceHealthyAsync(queues.Resource.Name, cts.Token);
        await rns.WaitForResourceHealthyAsync(tables.Resource.Name, cts.Token);

        await rns.WaitForResourceAsync(dependentResource.Resource.Name, KnownResourceStates.Running, cts.Token);

        await pendingStart;

        await app.StopAsync().DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);
    }

    [Fact]
    [RequiresFeature(TestFeature.ContainerRuntime)]
    public async Task VerifyWaitForOnAzureStorageEmulatorForBlobContainersBlocksDependentResources()
    {
        var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);

        var healthCheckTcs = new TaskCompletionSource<HealthCheckResult>();
        builder.Services.AddHealthChecks().AddAsyncCheck("blocking_check", () =>
        {
            return healthCheckTcs.Task;
        });

        var storage = builder.AddAzureStorage("resource")
                              .RunAsEmulator()
                              .WithHealthCheck("blocking_check");

        var blobContainer = storage.AddBlobContainer("testblobcontainer");

        var dependentResource = builder.AddContainer("nginx", "mcr.microsoft.com/cbl-mariner/base/nginx", "1.22")
                                       .WaitFor(blobContainer);

        using var app = builder.Build();

        var pendingStart = app.StartAsync(cts.Token);

        var rns = app.Services.GetRequiredService<ResourceNotificationService>();

        await rns.WaitForResourceAsync(storage.Resource.Name, KnownResourceStates.Running, cts.Token);

        await rns.WaitForResourceAsync(dependentResource.Resource.Name, KnownResourceStates.Waiting, cts.Token);

        healthCheckTcs.SetResult(HealthCheckResult.Healthy());

        await rns.WaitForResourceHealthyAsync(blobContainer.Resource.Name, cts.Token);

        await rns.WaitForResourceAsync(dependentResource.Resource.Name, KnownResourceStates.Running, cts.Token);

        await pendingStart;

        await app.StopAsync().DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);
    }

    [Fact]
    [RequiresFeature(TestFeature.ContainerRuntime)]
    public async Task VerifyWaitForOnAzureStorageEmulatorForQueueBlocksDependentResources()
    {
        var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);

        var healthCheckTcs = new TaskCompletionSource<HealthCheckResult>();
        builder.Services.AddHealthChecks().AddAsyncCheck("blocking_check", () =>
        {
            return healthCheckTcs.Task;
        });

        var storage = builder.AddAzureStorage("resource")
                              .RunAsEmulator()
                              .WithHealthCheck("blocking_check");

        var testQueue = storage.AddQueue("testqueue");

        var dependentResource = builder.AddContainer("nginx", "mcr.microsoft.com/cbl-mariner/base/nginx", "1.22")
                                       .WaitFor(testQueue);

        using var app = builder.Build();

        var pendingStart = app.StartAsync(cts.Token);

        var rns = app.Services.GetRequiredService<ResourceNotificationService>();

        await rns.WaitForResourceAsync(storage.Resource.Name, KnownResourceStates.Running, cts.Token);

        await rns.WaitForResourceAsync(dependentResource.Resource.Name, KnownResourceStates.Waiting, cts.Token);

        healthCheckTcs.SetResult(HealthCheckResult.Healthy());

        await rns.WaitForResourceHealthyAsync(testQueue.Resource.Name, cts.Token);

        await rns.WaitForResourceAsync(dependentResource.Resource.Name, KnownResourceStates.Running, cts.Token);

        await pendingStart;

        await app.StopAsync().DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);
    }

    [Fact]
    [RequiresFeature(TestFeature.ContainerRuntime)]
    public async Task VerifyAzureStorageEmulatorResource()
    {
        var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));

        var blobsResourceName = "BlobConnection";
        var blobContainerName = "my-container";
        var queuesResourceName = "QueuesConnection";
        var queueName = "my-queue";

        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);
        var storage = builder.AddAzureStorage("storage").RunAsEmulator();
        var blobs = storage.AddBlobs(blobsResourceName);
        var container = storage.AddBlobContainer(blobContainerName);

        var queues = storage.AddQueues(queuesResourceName);
        var queue = storage.AddQueue(queueName);

        using var app = builder.Build();
        await app.StartAsync().DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);

        var hb = Host.CreateApplicationBuilder();
        hb.AddTestLogging(testOutputHelper);
        hb.Configuration[$"ConnectionStrings:{blobsResourceName}"] = await blobs.Resource.ConnectionStringExpression.GetValueAsync(CancellationToken.None);
        hb.Configuration[$"ConnectionStrings:{blobContainerName}"] = await container.Resource.ConnectionStringExpression.GetValueAsync(CancellationToken.None);
        hb.Configuration[$"ConnectionStrings:{queuesResourceName}"] = await queues.Resource.ConnectionStringExpression.GetValueAsync(CancellationToken.None);
        hb.Configuration[$"ConnectionStrings:{queueName}"] = await queue.Resource.ConnectionStringExpression.GetValueAsync(CancellationToken.None);

        hb.AddAzureBlobServiceClient(blobsResourceName);
        hb.AddAzureBlobContainerClient(blobContainerName);
        hb.AddAzureQueueServiceClient(queuesResourceName);
        hb.AddAzureQueue(queueName);

        using var host = hb.Build();
        await host.StartAsync().DefaultTimeout();

        var rns = app.Services.GetRequiredService<ResourceNotificationService>();

        await rns.WaitForResourceHealthyAsync(storage.Resource.Name, cts.Token);

        var blobContainerClient = host.Services.GetRequiredService<BlobContainerClient>();
        var blobClient = blobContainerClient.GetBlobClient("testKey");
        var queueClient = host.Services.GetRequiredService<QueueClient>();

        await blobClient.UploadAsync(BinaryData.FromString("testValue"));

        var downloadResult = (await blobClient.DownloadContentAsync()).Value;
        Assert.Equal("testValue", downloadResult.Content.ToString());

        await queueClient.SendMessageAsync("Hello, World!");
        var peekedMessages = await queueClient.PeekMessagesAsync(1);
        Assert.Single(peekedMessages.Value);
        Assert.Equal("Hello, World!", peekedMessages.Value[0].MessageText);
    }

    [Fact]
    [RequiresFeature(TestFeature.ContainerRuntime)]
    public async Task VerifyAzureStorageEmulator_blobcontainer_auto_created()
    {
        var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));

        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);
        var storage = builder.AddAzureStorage("storage").RunAsEmulator();
        var blobs = storage.AddBlobs("BlobConnection");
        var blobContainer = storage.AddBlobContainer("testblobcontainer");

        using var app = builder.Build();
        await app.StartAsync().DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);

        var rns = app.Services.GetRequiredService<ResourceNotificationService>();
        await rns.WaitForResourceHealthyAsync(blobContainer.Resource.Name, cancellationToken: cts.Token);

        var hb = Host.CreateApplicationBuilder();
        hb.AddTestLogging(testOutputHelper);
        hb.Configuration["ConnectionStrings:BlobConnection"] = await blobs.Resource.ConnectionStringExpression.GetValueAsync(CancellationToken.None);
        hb.AddAzureBlobServiceClient("BlobConnection");

        using var host = hb.Build();
        await host.StartAsync().DefaultTimeout();

        var serviceClient = host.Services.GetRequiredService<BlobServiceClient>();
        var blobContainerClient = serviceClient.GetBlobContainerClient("testblobcontainer");

        var exists = await blobContainerClient.ExistsAsync();
        Assert.True(exists, "Blob container should exist after starting the application.");

        var blobNameAndContent = Guid.NewGuid().ToString();
        var response = await blobContainerClient.UploadBlobAsync(blobNameAndContent, new BinaryData(blobNameAndContent));

        var blobClient = blobContainerClient.GetBlobClient(blobNameAndContent);

        var downloadResult = (await blobClient.DownloadContentAsync()).Value;
        Assert.Equal(blobNameAndContent, downloadResult.Content.ToString());
    }

    [Fact]
    [RequiresFeature(TestFeature.ContainerRuntime)]
    public async Task VerifyAzureStorageEmulator_queue_auto_created()
    {
        var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));

        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);
        var storage = builder.AddAzureStorage("storage").RunAsEmulator();
        var queues = storage.AddQueues("QueueConnection");
        var queue = storage.AddQueue("testqueue");

        using var app = builder.Build();
        await app.StartAsync().DefaultTimeout(TestConstants.DefaultOrchestratorTestLongTimeout);

        var rns = app.Services.GetRequiredService<ResourceNotificationService>();
        await rns.WaitForResourceHealthyAsync(queue.Resource.Name, cancellationToken: cts.Token);

        var hb = Host.CreateApplicationBuilder();
        hb.AddTestLogging(testOutputHelper);
        hb.Configuration["ConnectionStrings:QueueConnection"] = await queues.Resource.ConnectionStringExpression.GetValueAsync(CancellationToken.None);
        hb.AddAzureQueueServiceClient("QueueConnection");

        using var host = hb.Build();
        await host.StartAsync().DefaultTimeout();

        var serviceClient = host.Services.GetRequiredService<QueueServiceClient>();
        var queueClient = serviceClient.GetQueueClient("testqueue");

        var exists = await queueClient.ExistsAsync();
        Assert.True(exists, "Queue should exist after starting the application.");

        var blobNameAndContent = Guid.NewGuid().ToString();
        var response = await queueClient.SendMessageAsync(blobNameAndContent);

        var peekMessage = await queueClient.PeekMessageAsync();

        Assert.Equal(blobNameAndContent, peekMessage.Value.Body.ToString());
    }
    [Fact]
    [RequiresFeature(TestFeature.ContainerRuntime)]
    public Task AzureStorageEmulator_WithPersistentLifetime_ReusesContainersAndPorts()
    {
        return PersistentContainerTestHelpers.AssertResourcesReuseContainersAsync(
            testOutputHelper,
            builder =>
            {
                builder.AddAzureStorage("storage1").RunAsEmulator(container => container.WithPersistentLifetime());
                builder.AddAzureStorage("storage2").RunAsEmulator(container => container.WithPersistentLifetime());
            },
            ["storage1", "storage2"],
            compareUrls: true);
    }

    [Fact]
    [RequiresFeature(TestFeature.ContainerRuntime)]
    public async Task AzureStorageEmulator_WithPersistentLifetime_BecomesHealthyWhenAdoptedWithoutBeforeResourceStartedEvent()
    {
        // Regression test for https://github.com/microsoft/aspire/issues/23315. The first run starts a persistent emulator
        // container. The second run marks the emulator for explicit start, so DCP registers it without starting it and adopts
        // the container that is already running. BeforeResourceStartedEvent is not published for the emulator in that run,
        // but the resource still becomes Running, so its health check and ResourceReadyEvent handler must not depend on it.
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        using var workspace = TemporaryWorkspace.Create(testOutputHelper);
        var userSecretsId = Guid.NewGuid().ToString("N");

        // Unique names so the second run must create them, even when a previous test run left the persistent container behind.
        var blobContainerName = $"container-{Guid.NewGuid():N}";
        var queueName = $"queue-{Guid.NewGuid():N}";

        var firstContainerId = await RunAsync(explicitStart: false);
        var secondContainerId = await RunAsync(explicitStart: true);

        // The second run must adopt the container from the first run rather than start a new one.
        Assert.Equal(firstContainerId, secondContainerId);

        async Task<string> RunAsync(bool explicitStart)
        {
            using var builder = TestDistributedApplicationBuilder.Create(
                    testOutputHelper,
                    "--environment=Development",
                    $"ASPIRE_USER_SECRETS_ID={userSecretsId}",
                    "DcpPublisher:RandomizePorts=false")
                .WithTempAspireStore(workspace.WorkspaceRoot.FullName)
                .WithResourceCleanUp(false);

            var storage = builder.AddAzureStorage("storageadopted").RunAsEmulator(container =>
            {
                container.WithLifetime(ContainerLifetime.Persistent);
                if (explicitStart)
                {
                    container.WithExplicitStart();
                }
            });

            var beforeResourceStartedPublished = false;
            storage.OnBeforeResourceStarted((_, _, _) =>
            {
                beforeResourceStartedPublished = true;
                return Task.CompletedTask;
            });

            var blobs = storage.AddBlobs("adoptedblobs");
            var queues = storage.AddQueues("adoptedqueues");

            IResourceBuilder<AzureBlobStorageContainerResource>? blobContainer = null;
            IResourceBuilder<AzureQueueStorageQueueResource>? queue = null;
            if (explicitStart)
            {
                blobContainer = storage.AddBlobContainer("adoptedcontainer", blobContainerName);
                queue = storage.AddQueue("adoptedqueue", queueName);
            }

            using var app = builder.Build();
            await app.StartAsync(cts.Token);

            var rns = app.Services.GetRequiredService<ResourceNotificationService>();
            await rns.WaitForResourceHealthyAsync(storage.Resource.Name, cts.Token);

            // Guard the scenario itself: the explicit-start run must reach healthy without BeforeResourceStartedEvent.
            Assert.Equal(!explicitStart, beforeResourceStartedPublished);

            var resourceEvent = await rns.WaitForResourceAsync(
                storage.Resource.Name,
                e => e.Snapshot.Properties.Any(p => p.Name == ContainerIdPropertyName && p.Value is string { Length: > 0 }),
                cts.Token);
            var containerId = Assert.IsType<string>(resourceEvent.Snapshot.Properties.Single(p => p.Name == ContainerIdPropertyName).Value);

            if (blobContainer is not null && queue is not null)
            {
                // The blob container and queue health checks only pass once the storage ResourceReadyEvent handler has created them.
                await rns.WaitForResourceHealthyAsync(blobContainer.Resource.Name, cts.Token);
                await rns.WaitForResourceHealthyAsync(queue.Resource.Name, cts.Token);

                var blobServiceClient = new BlobServiceClient(await blobs.Resource.ConnectionStringExpression.GetValueAsync(cts.Token));
                Assert.True((await blobServiceClient.GetBlobContainerClient(blobContainerName).ExistsAsync(cts.Token)).Value);

                var queueServiceClient = new QueueServiceClient(await queues.Resource.ConnectionStringExpression.GetValueAsync(cts.Token));
                Assert.True((await queueServiceClient.GetQueueClient(queueName).ExistsAsync(cts.Token)).Value);
            }

            await app.StopAsync(cts.Token);

            return containerId;
        }
    }
}
