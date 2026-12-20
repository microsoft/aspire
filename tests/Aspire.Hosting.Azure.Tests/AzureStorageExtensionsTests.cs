// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Tests.Utils;
using Aspire.Hosting.Utils;
using Azure.Provisioning.Storage;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using static Aspire.Hosting.Utils.AzureManifestUtils;

namespace Aspire.Hosting.Azure.Tests;

public class AzureStorageExtensionsTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(null)]
    [InlineData(true)]
    [InlineData(false)]
    public void AzureStorageUseEmulatorCallbackWithWithDataBindMountResultsInBindMountAnnotationWithDefaultPath(bool? isReadOnly)
    {
        using var builder = TestDistributedApplicationBuilder.Create(output);
        var storage = builder.AddAzureStorage("storage").RunAsEmulator(configureContainer: builder =>
        {
            if (isReadOnly.HasValue)
            {
                builder.WithDataBindMount(isReadOnly: isReadOnly.Value);
            }
            else
            {
                builder.WithDataBindMount();
            }
        });

        var volumeAnnotation = storage.Resource.Annotations.OfType<ContainerMountAnnotation>().Single();
        Assert.Equal(Path.Combine(builder.AppHostDirectory, ".azurite", "storage"), volumeAnnotation.Source);
        Assert.Equal("/data", volumeAnnotation.Target);
        Assert.Equal(ContainerMountType.BindMount, volumeAnnotation.Type);
        Assert.Equal(isReadOnly ?? false, volumeAnnotation.IsReadOnly);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(true)]
    [InlineData(false)]
    public void AzureStorageUseEmulatorCallbackWithWithDataBindMountResultsInBindMountAnnotation(bool? isReadOnly)
    {
        using var builder = TestDistributedApplicationBuilder.Create(output);
        var storage = builder.AddAzureStorage("storage").RunAsEmulator(configureContainer: builder =>
        {
            if (isReadOnly.HasValue)
            {
                builder.WithDataBindMount("mydata", isReadOnly: isReadOnly.Value);
            }
            else
            {
                builder.WithDataBindMount("mydata");
            }
        });

        var volumeAnnotation = storage.Resource.Annotations.OfType<ContainerMountAnnotation>().Single();
        Assert.Equal(Path.Combine(builder.AppHostDirectory, "mydata"), volumeAnnotation.Source);
        Assert.Equal("/data", volumeAnnotation.Target);
        Assert.Equal(ContainerMountType.BindMount, volumeAnnotation.Type);
        Assert.Equal(isReadOnly ?? false, volumeAnnotation.IsReadOnly);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(true)]
    [InlineData(false)]
    public void AzureStorageUseEmulatorCallbackWithWithDataVolumeResultsInVolumeAnnotationWithDefaultName(bool? isReadOnly)
    {
        using var builder = TestDistributedApplicationBuilder.Create(output);
        var storage = builder.AddAzureStorage("storage").RunAsEmulator(configureContainer: builder =>
        {
            if (isReadOnly.HasValue)
            {
                builder.WithDataVolume(isReadOnly: isReadOnly.Value);
            }
            else
            {
                builder.WithDataVolume();
            }
        });

        var volumeAnnotation = storage.Resource.Annotations.OfType<ContainerMountAnnotation>().Single();
        Assert.Equal($"{builder.GetVolumePrefix()}-storage-data", volumeAnnotation.Source);
        Assert.Equal("/data", volumeAnnotation.Target);
        Assert.Equal(ContainerMountType.Volume, volumeAnnotation.Type);
        Assert.Equal(isReadOnly ?? false, volumeAnnotation.IsReadOnly);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(true)]
    [InlineData(false)]
    public void AzureStorageUseEmulatorCallbackWithWithDataVolumeResultsInVolumeAnnotation(bool? isReadOnly)
    {
        using var builder = TestDistributedApplicationBuilder.Create(output);
        var storage = builder.AddAzureStorage("storage").RunAsEmulator(configureContainer: builder =>
        {
            if (isReadOnly.HasValue)
            {
                builder.WithDataVolume("mydata", isReadOnly: isReadOnly.Value);
            }
            else
            {
                builder.WithDataVolume("mydata");
            }
        });

        var volumeAnnotation = storage.Resource.Annotations.OfType<ContainerMountAnnotation>().Single();
        Assert.Equal("mydata", volumeAnnotation.Source);
        Assert.Equal("/data", volumeAnnotation.Target);
        Assert.Equal(ContainerMountType.Volume, volumeAnnotation.Type);
        Assert.Equal(isReadOnly ?? false, volumeAnnotation.IsReadOnly);
    }

    [Fact]
    public void AzureStorageUserEmulatorUseBlobQueueTablePortMethodsMutateEndpoints()
    {
        using var builder = TestDistributedApplicationBuilder.Create(output);
        var storage = builder.AddAzureStorage("storage").RunAsEmulator(configureContainer: builder =>
        {
            builder.WithBlobPort(9001);
            builder.WithQueuePort(9002);
            builder.WithTablePort(9003);
        });

        Assert.Collection(
            storage.Resource.Annotations.OfType<EndpointAnnotation>(),
            e => Assert.Equal(9001, e.Port),
            e => Assert.Equal(9002, e.Port),
            e => Assert.Equal(9003, e.Port));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AddAzureStorage_WithApiVersionCheck_ShouldSetSkipApiVersionCheck(bool enableApiVersionCheck)
    {
        using var builder = TestDistributedApplicationBuilder.Create(output);
        var storage = builder.AddAzureStorage("storage").RunAsEmulator(x => x.WithApiVersionCheck(enableApiVersionCheck));

        var args = await ArgumentEvaluator.GetArgumentListAsync(storage.Resource);

        Assert.All(["azurite", "-l", "/data", "--blobHost", "0.0.0.0", "--queueHost", "0.0.0.0", "--tableHost", "0.0.0.0", "--disableProductStyleUrl"], x => args.Contains(x));

        if (enableApiVersionCheck)
        {
            Assert.Contains("--skipApiVersionCheck", args);
        }
        else
        {
            Assert.DoesNotContain("--skipApiVersionCheck", args);
        }
    }

    [Fact]
    public async Task AddAzureStorage_RunAsEmulator_SetSkipApiVersionCheck()
    {
        using var builder = TestDistributedApplicationBuilder.Create(output);
        var storage = builder.AddAzureStorage("storage").RunAsEmulator();

        var args = await ArgumentEvaluator.GetArgumentListAsync(storage.Resource);

        Assert.Contains("--skipApiVersionCheck", args);
        Assert.Contains("--disableProductStyleUrl", args);
    }

    [Fact]
    public async Task AddBlobs_ConnectionString_resolved_expected_RunAsEmulator()
    {
        const string expected = "DefaultEndpointsProtocol=http;AccountName=devstoreaccount1;AccountKey=Eby8vdM02xNOcqFlqUwJPLlmEtlCDXJ1OUzFT50uSRZ6IFsuFq2UVErCz4I6tq/K1SZFPTOtr/KBHBeksoGMGw==;BlobEndpoint=http://127.0.0.1:10000/devstoreaccount1;";

        using var builder = TestDistributedApplicationBuilder.Create(output);

        var storage = builder.AddAzureStorage("storage").RunAsEmulator(e =>
        {
            e.WithEndpoint("blob", e => e.AllocatedEndpoint = new(e, "localhost", 10000));
            e.WithEndpoint("queue", e => e.AllocatedEndpoint = new(e, "localhost", 10001));
            e.WithEndpoint("table", e => e.AllocatedEndpoint = new(e, "localhost", 10002));
        });

        Assert.True(storage.Resource.IsContainer());

        var blobs = storage.AddBlobs("blob");

        Assert.Equal(expected, await ((IResourceWithConnectionString)blobs.Resource).ConnectionStringExpression.GetValueAsync(default));
    }

    [Fact]
    public async Task RunAsEmulator_HealthCheckDoesNotDependOnBeforeResourceStartedEvent()
    {
        // A persistent emulator container that is already running can be adopted by DCP without this AppHost
        // publishing BeforeResourceStartedEvent for it. The storage health check must still be able to create its
        // client and run in that case. See https://github.com/microsoft/aspire/issues/23315.
        // A loopback listener stands in for Azurite's blob service so the check runs without a container runtime.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var blobPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        var serverTask = RespondToListContainersAsync(listener);

        using var builder = TestDistributedApplicationBuilder.Create(output);

        var storage = builder.AddAzureStorage("storage").RunAsEmulator(e =>
        {
            e.WithEndpoint("blob", e => e.AllocatedEndpoint = new(e, "127.0.0.1", blobPort));
            e.WithEndpoint("queue", e => e.AllocatedEndpoint = new(e, "localhost", 10001));
            e.WithEndpoint("table", e => e.AllocatedEndpoint = new(e, "localhost", 10002));
        });

        using var app = builder.Build();

        var healthCheckKey = Assert.Single(storage.Resource.Annotations.OfType<HealthCheckAnnotation>()).Key;
        var healthCheckOptions = app.Services.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value;
        var registration = Assert.Single(healthCheckOptions.Registrations, r => r.Name == healthCheckKey);
        var healthCheck = registration.Factory(app.Services);

        var result = await healthCheck.CheckHealthAsync(new HealthCheckContext { Registration = registration }).DefaultTimeout();

        Assert.Equal(HealthStatus.Healthy, result.Status);

        // The request is checked here rather than inside the responder: failing inside it would drop the connection
        // and leave the SDK retrying against a listener that no longer accepts, which shows up as a timeout instead.
        var requestLine = await serverTask.DefaultTimeout();
        Assert.StartsWith("GET /devstoreaccount1", requestLine, StringComparison.Ordinal);
        Assert.Contains("comp=list", requestLine, StringComparison.Ordinal);

        // The blob health check lists at most one container. Reply to that single request with an empty list:
        //   GET /devstoreaccount1?comp=list&maxresults=1 HTTP/1.1
        //   -> 200 OK, <EnumerationResults><Containers /></EnumerationResults>
        // Returns the request line so the caller can verify it.
        static async Task<string> RespondToListContainersAsync(TcpListener listener)
        {
            using var client = await listener.AcceptTcpClientAsync();
            using var stream = client.GetStream();

            // Read until the end of the request headers. A GET request has no body.
            var buffer = new byte[8192];
            var request = new StringBuilder();
            while (!request.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
            {
                var read = await stream.ReadAsync(buffer);
                if (read == 0)
                {
                    break;
                }

                request.Append(Encoding.ASCII.GetString(buffer, 0, read));
            }

            var body = """<?xml version="1.0" encoding="utf-8"?><EnumerationResults ServiceEndpoint="http://127.0.0.1/devstoreaccount1"><Containers /><NextMarker /></EnumerationResults>""";
            var response =
                "HTTP/1.1 200 OK\r\n" +
                "Content-Type: application/xml\r\n" +
                $"Content-Length: {Encoding.UTF8.GetByteCount(body)}\r\n" +
                "Connection: close\r\n" +
                "\r\n" +
                body;
            await stream.WriteAsync(Encoding.UTF8.GetBytes(response));

            return request.ToString().Split("\r\n")[0];
        }
    }

    [Fact]
    public async Task AddBlobs_ConnectionString_resolved_expected()
    {
        const string blobsConnectionString = "https://myblob";

        using var builder = TestDistributedApplicationBuilder.Create(output);

        var storagesku = builder.AddParameter("storagesku");
        var storage = builder.AddAzureStorage("storage");
        storage.Resource.Outputs["blobEndpoint"] = blobsConnectionString;

        var blobs = storage.AddBlobs("blob");

        Assert.Equal(blobsConnectionString, await ((IResourceWithConnectionString)blobs.Resource).ConnectionStringExpression.GetValueAsync(default));
    }

    [Fact]
    public void AddBlobs_ConnectionString_unresolved_expected()
    {
        using var builder = TestDistributedApplicationBuilder.Create(output);

        var storage = builder.AddAzureStorage("storage");
        var blobs = storage.AddBlobs("blob");

        Assert.Equal("{storage.outputs.blobEndpoint}", blobs.Resource.ConnectionStringExpression.ValueExpression);
    }

    [Fact]
    public async Task AddBlobContainer_ConnectionString_resolved_expected_RunAsEmulator()
    {
        const string blobContainerName = "my-blob-container";

        using var builder = TestDistributedApplicationBuilder.Create(output);

        var storage = builder.AddAzureStorage("storage").RunAsEmulator(e =>
        {
            e.WithEndpoint("blob", e => e.AllocatedEndpoint = new(e, "localhost", 10000));
            e.WithEndpoint("queue", e => e.AllocatedEndpoint = new(e, "localhost", 10001));
            e.WithEndpoint("table", e => e.AllocatedEndpoint = new(e, "localhost", 10002));
        });

        Assert.True(storage.Resource.IsContainer());

        var blobs = storage.AddBlobs("blob");
        var blobContainer = storage.AddBlobContainer(name: "myContainer", blobContainerName);

        string? blobConnectionString = await ((IResourceWithConnectionString)blobs.Resource).ConnectionStringExpression.GetValueAsync(default);
        string? blobContainerConnectionString = await ((IResourceWithConnectionString)blobContainer.Resource).ConnectionStringExpression.GetValueAsync(default);

        Assert.NotNull(blobConnectionString);
        Assert.Contains(blobConnectionString, blobContainerConnectionString);
        Assert.Contains($"ContainerName={blobContainerName}", blobContainerConnectionString);
    }

    [Fact]
    public async Task AddBlobContainer_ConnectionString_resolved_expected()
    {
        const string blobContainerName = "my-blob-container";

        using var builder = TestDistributedApplicationBuilder.Create(output);

        var storagesku = builder.AddParameter("storagesku");
        var storage = builder.AddAzureStorage("storage");
        storage.Resource.Outputs["blobEndpoint"] = "https://myblob";

        var blobs = storage.AddBlobs("blob");
        var blobContainer = storage.AddBlobContainer(name: "myContainer", blobContainerName);

        string? blobsConnectionString = await ((IResourceWithConnectionString)blobs.Resource).ConnectionStringExpression.GetValueAsync(default);
        string expected = $"Endpoint={blobsConnectionString};ContainerName={blobContainerName}";

        Assert.Equal(expected, await ((IResourceWithConnectionString)blobContainer.Resource).ConnectionStringExpression.GetValueAsync(default));
    }

    [Fact]
    public void AddBlobContainer_ConnectionString_unresolved_expected()
    {
        using var builder = TestDistributedApplicationBuilder.Create(output);

        var storage = builder.AddAzureStorage("storage");
        var blobContainer = storage.AddBlobContainer(name: "myContainer");

        Assert.Equal("Endpoint={storage.outputs.blobEndpoint};ContainerName=myContainer", blobContainer.Resource.ConnectionStringExpression.ValueExpression);
    }

    [Fact]
    public async Task AddQueues_ConnectionString_resolved_expected_RunAsEmulator()
    {
        const string expected = "DefaultEndpointsProtocol=http;AccountName=devstoreaccount1;AccountKey=Eby8vdM02xNOcqFlqUwJPLlmEtlCDXJ1OUzFT50uSRZ6IFsuFq2UVErCz4I6tq/K1SZFPTOtr/KBHBeksoGMGw==;QueueEndpoint=http://127.0.0.1:10001/devstoreaccount1;";

        using var builder = TestDistributedApplicationBuilder.Create(output);

        var storage = builder.AddAzureStorage("storage").RunAsEmulator(e =>
        {
            e.WithEndpoint("blob", e => e.AllocatedEndpoint = new(e, "localhost", 10000));
            e.WithEndpoint("queue", e => e.AllocatedEndpoint = new(e, "localhost", 10001));
            e.WithEndpoint("table", e => e.AllocatedEndpoint = new(e, "localhost", 10002));
        });

        Assert.True(storage.Resource.IsContainer());

        var queues = storage.AddQueues("queues");

        Assert.Equal(expected, await ((IResourceWithConnectionString)queues.Resource).GetConnectionStringAsync());
    }

    [Fact]
    public async Task AddQueues_ConnectionString_resolved_expected()
    {
        const string connectionString = "https://myblob";

        using var builder = TestDistributedApplicationBuilder.Create(output);

        var storagesku = builder.AddParameter("storagesku");
        var storage = builder.AddAzureStorage("storage");
        storage.Resource.Outputs["queueEndpoint"] = connectionString;

        var queues = storage.AddQueues("queues");

        Assert.Equal(connectionString, await ((IResourceWithConnectionString)queues.Resource).GetConnectionStringAsync());
    }

    [Fact]
    public void AddQueues_ConnectionString_unresolved_expected()
    {
        using var builder = TestDistributedApplicationBuilder.Create(output);

        var storage = builder.AddAzureStorage("storage");
        var queues = storage.AddQueues("queues");

        Assert.Equal("{storage.outputs.queueEndpoint}", queues.Resource.ConnectionStringExpression.ValueExpression);
    }

    [Fact]
    public async Task AddQueue_ConnectionString_resolved_expected_RunAsEmulator()
    {
        const string queueName = "my-queue";

        using var builder = TestDistributedApplicationBuilder.Create(output);

        var storage = builder.AddAzureStorage("storage").RunAsEmulator(e =>
        {
            e.WithEndpoint("blob", e => e.AllocatedEndpoint = new(e, "localhost", 10000));
            e.WithEndpoint("queue", e => e.AllocatedEndpoint = new(e, "localhost", 10001));
            e.WithEndpoint("table", e => e.AllocatedEndpoint = new(e, "localhost", 10002));
        });

        Assert.True(storage.Resource.IsContainer());

        var queues = storage.AddQueues("queues");
        var queue = storage.AddQueue(name: "myqueue", queueName);

        string? connectionString = await ((IResourceWithConnectionString)queues.Resource).GetConnectionStringAsync();
        string expected = $"{connectionString};QueueName={queueName}";

        Assert.Equal(expected, await ((IResourceWithConnectionString)queue.Resource).GetConnectionStringAsync());
    }

    [Fact]
    public async Task AddQueue_ConnectionString_resolved_expected()
    {
        const string queueName = "my-queue";

        using var builder = TestDistributedApplicationBuilder.Create(output);

        var storagesku = builder.AddParameter("storagesku");
        var storage = builder.AddAzureStorage("storage");
        storage.Resource.Outputs["queueEndpoint"] = "https://myqueue";

        var queues = storage.AddQueues("queues");
        var queue = storage.AddQueue(name: "myqueue", queueName);

        string? connectionString = await ((IResourceWithConnectionString)queues.Resource).GetConnectionStringAsync();
        string expected = $"Endpoint={connectionString};QueueName={queueName}";

        Assert.Equal(expected, await ((IResourceWithConnectionString)queue.Resource).GetConnectionStringAsync());
    }

    [Fact]
    public void AddQueue_ConnectionString_unresolved_expected()
    {
        using var builder = TestDistributedApplicationBuilder.Create(output);

        var storage = builder.AddAzureStorage("storage");
        var queues = storage.AddQueues("queues");
        var queue = storage.AddQueue(name: "myqueue");

        Assert.Equal("Endpoint={storage.outputs.queueEndpoint};QueueName=myqueue", queue.Resource.ConnectionStringExpression.ValueExpression);
    }

    [Fact]
    public async Task ResourceNamesBicepValid()
    {
        using var builder = TestDistributedApplicationBuilder.Create(output);
        var storage = builder.AddAzureStorage("storage");

        var blobs = storage.AddBlobs("myblobs");
        var blob = storage.AddBlobContainer(name: "myContainer", blobContainerName: "my-blob-container");
        var queues = storage.AddQueues("myqueues");
        var queue = storage.AddQueue(name: "myqueue", queueName: "my-queue");
        var tables = storage.AddTables("mytables");

        var manifest = await AzureManifestUtils.GetManifestWithBicep(storage.Resource);

        await Verify(manifest.BicepText, extension: "bicep");
    }

    [Fact]
    public async Task ResourceNamesMatchingServiceIdentifiersBicepValid()
    {
        using var builder = TestDistributedApplicationBuilder.Create(output);
        var storage = builder.AddAzureStorage("queues");

        var blob = storage.AddBlobContainer(name: "blobs", blobContainerName: "plantdata");
        var queue = storage.AddQueue(name: "myqueue", queueName: "my-queue");

        var manifest = await AzureManifestUtils.GetManifestWithBicep(storage.Resource);

        await Verify(manifest.BicepText, extension: "bicep");
    }

    [Fact]
    public async Task AddAzureStorageEmulator()
    {
        using var builder = TestDistributedApplicationBuilder.Create(output);

        var storage = builder.AddAzureStorage("storage").RunAsEmulator(e =>
        {
            e.WithEndpoint("blob", e => e.AllocatedEndpoint = new(e, "localhost", 10000));
            e.WithEndpoint("queue", e => e.AllocatedEndpoint = new(e, "localhost", 10001));
            e.WithEndpoint("table", e => e.AllocatedEndpoint = new(e, "localhost", 10002));
        });

        Assert.True(storage.Resource.IsContainer());

        var blob = storage.AddBlobs("blob");
        var queue = storage.AddQueues("queue");
        var table = storage.AddTables("table");

        EndpointReference GetEndpointReference(string name, int port)
            => new(storage.Resource, new EndpointAnnotation(ProtocolType.Tcp, name: name, targetPort: port));

        var blobqs = AzureStorageEmulatorConnectionString.Create(blobEndpoint: GetEndpointReference("blob", 10000)).ValueExpression;
        var queueqs = AzureStorageEmulatorConnectionString.Create(queueEndpoint: GetEndpointReference("queue", 10001)).ValueExpression;
        var tableqs = AzureStorageEmulatorConnectionString.Create(tableEndpoint: GetEndpointReference("table", 10002)).ValueExpression;

        Assert.Equal(blobqs, blob.Resource.ConnectionStringExpression.ValueExpression);
        Assert.Equal(queueqs, queue.Resource.ConnectionStringExpression.ValueExpression);
        Assert.Equal(tableqs, table.Resource.ConnectionStringExpression.ValueExpression);

        string Resolve(string? qs, string name, int port) =>
            qs!.Replace("{storage.bindings." + name + ".host}", "127.0.0.1")
               .Replace("{storage.bindings." + name + ".scheme}", "http")
               .Replace("{storage.bindings." + name + ".port}", port.ToString());

        Assert.Equal(Resolve(blobqs, "blob", 10000), await ((IResourceWithConnectionString)blob.Resource).GetConnectionStringAsync());
        Assert.Equal(Resolve(queueqs, "queue", 10001), await ((IResourceWithConnectionString)queue.Resource).GetConnectionStringAsync());
        Assert.Equal(Resolve(tableqs, "table", 10002), await ((IResourceWithConnectionString)table.Resource).GetConnectionStringAsync());
    }

    [Fact]
    public async Task AddAzureStorageViaRunMode()
    {
        using var builder = TestDistributedApplicationBuilder.Create(output);

        var storagesku = builder.AddParameter("storagesku");
        var storage = builder.AddAzureStorage("storage")
            .ConfigureInfrastructure(infrastructure =>
            {
                var sa = infrastructure.GetProvisionableResources().OfType<StorageAccount>().Single();
                sa.Sku = new StorageSku()
                {
                    Name = storagesku.AsProvisioningParameter(infrastructure)
                };
            });

        storage.Resource.Outputs["blobEndpoint"] = "https://myblob";
        storage.Resource.Outputs["queueEndpoint"] = "https://myqueue";
        storage.Resource.Outputs["tableEndpoint"] = "https://mytable";

        // Check storage resource.
        Assert.Equal("storage", storage.Resource.Name);

        var storageManifest = await AzureManifestUtils.GetManifestWithBicep(storage.Resource);

        var expectedStorageManifest = """
            {
              "type": "azure.bicep.v0",
              "path": "storage.module.bicep",
              "params": {
                "storagesku": "{storagesku.value}"
              }
            }
            """;
        Assert.Equal(expectedStorageManifest, storageManifest.ManifestNode.ToString());

        await Verify(storageManifest.BicepText, extension: "bicep");

        // Check blob resource.
        var blob = storage.AddBlobs("blob");

        var connectionStringBlobResource = (IResourceWithConnectionString)blob.Resource;

        Assert.Equal("https://myblob", await connectionStringBlobResource.GetConnectionStringAsync());
        var expectedBlobManifest = """
            {
              "type": "value.v0",
              "connectionString": "{storage.outputs.blobEndpoint}"
            }
            """;
        var blobManifest = await ManifestUtils.GetManifest(blob.Resource);
        Assert.Equal(expectedBlobManifest, blobManifest.ToString());

        // Check queue resource.
        var queue = storage.AddQueues("queue");

        var connectionStringQueueResource = (IResourceWithConnectionString)queue.Resource;

        Assert.Equal("https://myqueue", await connectionStringQueueResource.GetConnectionStringAsync());
        var expectedQueueManifest = """
            {
              "type": "value.v0",
              "connectionString": "{storage.outputs.queueEndpoint}"
            }
            """;
        var queueManifest = await ManifestUtils.GetManifest(queue.Resource);
        Assert.Equal(expectedQueueManifest, queueManifest.ToString());

        // Check table resource.
        var table = storage.AddTables("table");

        var connectionStringTableResource = (IResourceWithConnectionString)table.Resource;

        Assert.Equal("https://mytable", await connectionStringTableResource.GetConnectionStringAsync());
        var expectedTableManifest = """
            {
              "type": "value.v0",
              "connectionString": "{storage.outputs.tableEndpoint}"
            }
            """;
        var tableManifest = await ManifestUtils.GetManifest(table.Resource);
        Assert.Equal(expectedTableManifest, tableManifest.ToString());
    }

    [Fact]
    public async Task AddAzureStorageViaRunModeAllowSharedKeyAccessOverridesDefaultFalse()
    {
        using var builder = TestDistributedApplicationBuilder.Create(output);

        var storagesku = builder.AddParameter("storagesku");
        var storage = builder.AddAzureStorage("storage")
            .ConfigureInfrastructure(infrastructure =>
            {
                var sa = infrastructure.GetProvisionableResources().OfType<StorageAccount>().Single();
                sa.Sku = new StorageSku()
                {
                    Name = storagesku.AsProvisioningParameter(infrastructure)
                };
                sa.AllowSharedKeyAccess = true;
            });

        storage.Resource.Outputs["blobEndpoint"] = "https://myblob";
        storage.Resource.Outputs["queueEndpoint"] = "https://myqueue";
        storage.Resource.Outputs["tableEndpoint"] = "https://mytable";

        // Check storage resource.
        Assert.Equal("storage", storage.Resource.Name);

        var storageManifest = await AzureManifestUtils.GetManifestWithBicep(storage.Resource);

        var expectedStorageManifest = """
            {
              "type": "azure.bicep.v0",
              "path": "storage.module.bicep",
              "params": {
                "storagesku": "{storagesku.value}"
              }
            }
            """;
        Assert.Equal(expectedStorageManifest, storageManifest.ManifestNode.ToString());

        await Verify(storageManifest.BicepText, extension: "bicep");

        // Check blob resource.
        var blob = storage.AddBlobs("blob");

        var connectionStringBlobResource = (IResourceWithConnectionString)blob.Resource;

        Assert.Equal("https://myblob", await connectionStringBlobResource.GetConnectionStringAsync());
        var expectedBlobManifest = """
            {
              "type": "value.v0",
              "connectionString": "{storage.outputs.blobEndpoint}"
            }
            """;
        var blobManifest = await ManifestUtils.GetManifest(blob.Resource);
        Assert.Equal(expectedBlobManifest, blobManifest.ToString());

        // Check queue resource.
        var queue = storage.AddQueues("queue");

        var connectionStringQueueResource = (IResourceWithConnectionString)queue.Resource;

        Assert.Equal("https://myqueue", await connectionStringQueueResource.GetConnectionStringAsync());
        var expectedQueueManifest = """
            {
              "type": "value.v0",
              "connectionString": "{storage.outputs.queueEndpoint}"
            }
            """;
        var queueManifest = await ManifestUtils.GetManifest(queue.Resource);
        Assert.Equal(expectedQueueManifest, queueManifest.ToString());

        // Check table resource.
        var table = storage.AddTables("table");

        var connectionStringTableResource = (IResourceWithConnectionString)table.Resource;

        Assert.Equal("https://mytable", await connectionStringTableResource.GetConnectionStringAsync());
        var expectedTableManifest = """
            {
              "type": "value.v0",
              "connectionString": "{storage.outputs.tableEndpoint}"
            }
            """;
        var tableManifest = await ManifestUtils.GetManifest(table.Resource);
        Assert.Equal(expectedTableManifest, tableManifest.ToString());
    }

    [Fact]
    public async Task AddAzureStorageViaPublishMode()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, output);

        var storagesku = builder.AddParameter("storagesku");
        var storage = builder.AddAzureStorage("storage")
            .ConfigureInfrastructure(infrastructure =>
            {
                var sa = infrastructure.GetProvisionableResources().OfType<StorageAccount>().Single();
                sa.Sku = new StorageSku()
                {
                    Name = storagesku.AsProvisioningParameter(infrastructure)
                };
            });

        var blob = storage.AddBlobs("blob");
        var queue = storage.AddQueues("queue");
        var table = storage.AddTables("table");

        storage.Resource.Outputs["blobEndpoint"] = "https://myblob";
        storage.Resource.Outputs["queueEndpoint"] = "https://myqueue";
        storage.Resource.Outputs["tableEndpoint"] = "https://mytable";

        // Check storage resource.
        Assert.Equal("storage", storage.Resource.Name);

        using var app = builder.Build();
        var model = app.Services.GetRequiredService<DistributedApplicationModel>();
        var storageManifest = await GetManifestWithBicep(model, storage.Resource);

        var expectedStorageManifest = """
            {
              "type": "azure.bicep.v0",
              "path": "storage.module.bicep",
              "params": {
                "storagesku": "{storagesku.value}"
              }
            }
            """;
        Assert.Equal(expectedStorageManifest, storageManifest.ManifestNode.ToString());

        await Verify(storageManifest.BicepText, extension: "bicep");

        var storageRoles = Assert.Single(model.Resources.OfType<AzureProvisioningResource>(), r => r.Name == "storage-roles");
        var storageRolesManifest = await GetManifestWithBicep(storageRoles, skipPreparer: true);
        var expectedBicep = """
            @description('The location for the resource(s) to be deployed.')
            param location string = resourceGroup().location

            param storage_outputs_name string

            param principalType string

            param principalId string

            resource storage 'Microsoft.Storage/storageAccounts@2026-06-01' existing = {
              name: storage_outputs_name
            }

            resource storage_StorageBlobDataContributor 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
              name: guid(storage.id, principalId, subscriptionResourceId('Microsoft.Authorization/roleDefinitions', 'ba92f5b4-2d11-453d-a403-e96b0029c9fe'))
              properties: {
                principalId: principalId
                roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', 'ba92f5b4-2d11-453d-a403-e96b0029c9fe')
                principalType: principalType
              }
              scope: storage
            }

            resource storage_StorageTableDataContributor 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
              name: guid(storage.id, principalId, subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '0a9a7e1f-b9d0-4cc4-a60d-0319b160aaa3'))
              properties: {
                principalId: principalId
                roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '0a9a7e1f-b9d0-4cc4-a60d-0319b160aaa3')
                principalType: principalType
              }
              scope: storage
            }

            resource storage_StorageQueueDataContributor 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
              name: guid(storage.id, principalId, subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '974c5e8b-45b9-4653-ba55-5f855dd0fb88'))
              properties: {
                principalId: principalId
                roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '974c5e8b-45b9-4653-ba55-5f855dd0fb88')
                principalType: principalType
              }
              scope: storage
            }
            """;
        output.WriteLine(storageRolesManifest.BicepText);
        Assert.Equal(expectedBicep, storageRolesManifest.BicepText);

        // Check blob resource.

        var connectionStringBlobResource = (IResourceWithConnectionString)blob.Resource;

        Assert.Equal("https://myblob", await connectionStringBlobResource.GetConnectionStringAsync());
        var expectedBlobManifest = """
            {
              "type": "value.v0",
              "connectionString": "{storage.outputs.blobEndpoint}"
            }
            """;
        var blobManifest = await ManifestUtils.GetManifest(blob.Resource);
        Assert.Equal(expectedBlobManifest, blobManifest.ToString());

        // Check queue resource.
        var connectionStringQueueResource = (IResourceWithConnectionString)queue.Resource;

        Assert.Equal("https://myqueue", await connectionStringQueueResource.GetConnectionStringAsync());
        var expectedQueueManifest = """
            {
              "type": "value.v0",
              "connectionString": "{storage.outputs.queueEndpoint}"
            }
            """;
        var queueManifest = await ManifestUtils.GetManifest(queue.Resource);
        Assert.Equal(expectedQueueManifest, queueManifest.ToString());

        // Check table resource.
        var connectionStringTableResource = (IResourceWithConnectionString)table.Resource;

        Assert.Equal("https://mytable", await connectionStringTableResource.GetConnectionStringAsync());
        var expectedTableManifest = """
            {
              "type": "value.v0",
              "connectionString": "{storage.outputs.tableEndpoint}"
            }
            """;
        var tableManifest = await ManifestUtils.GetManifest(table.Resource);
        Assert.Equal(expectedTableManifest, tableManifest.ToString());
    }

    [Fact]
    public async Task AddAzureStorageViaPublishModeEnableAllowSharedKeyAccessOverridesDefaultFalse()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, output);

        var storagesku = builder.AddParameter("storagesku");
        var storage = builder.AddAzureStorage("storage")
            .ConfigureInfrastructure(infrastructure =>
            {
                var sa = infrastructure.GetProvisionableResources().OfType<StorageAccount>().Single();
                sa.Sku = new StorageSku()
                {
                    Name = storagesku.AsProvisioningParameter(infrastructure)
                };
                sa.AllowSharedKeyAccess = true;
            });

        storage.Resource.Outputs["blobEndpoint"] = "https://myblob";
        storage.Resource.Outputs["queueEndpoint"] = "https://myqueue";
        storage.Resource.Outputs["tableEndpoint"] = "https://mytable";

        // Check storage resource.
        Assert.Equal("storage", storage.Resource.Name);

        var storageManifest = await AzureManifestUtils.GetManifestWithBicep(storage.Resource);

        var expectedStorageManifest = """
            {
              "type": "azure.bicep.v0",
              "path": "storage.module.bicep",
              "params": {
                "storagesku": "{storagesku.value}"
              }
            }
            """;

        Assert.Equal(expectedStorageManifest, storageManifest.ManifestNode.ToString());

        await Verify(storageManifest.BicepText, extension: "bicep");

        // Check blob resource.
        var blob = storage.AddBlobs("blob");

        var connectionStringBlobResource = (IResourceWithConnectionString)blob.Resource;

        Assert.Equal("https://myblob", await connectionStringBlobResource.GetConnectionStringAsync());
        var expectedBlobManifest = """
            {
              "type": "value.v0",
              "connectionString": "{storage.outputs.blobEndpoint}"
            }
            """;
        var blobManifest = await ManifestUtils.GetManifest(blob.Resource);
        Assert.Equal(expectedBlobManifest, blobManifest.ToString());

        // Check queue resource.
        var queue = storage.AddQueues("queue");

        var connectionStringQueueResource = (IResourceWithConnectionString)queue.Resource;

        Assert.Equal("https://myqueue", await connectionStringQueueResource.GetConnectionStringAsync());
        var expectedQueueManifest = """
            {
              "type": "value.v0",
              "connectionString": "{storage.outputs.queueEndpoint}"
            }
            """;
        var queueManifest = await ManifestUtils.GetManifest(queue.Resource);
        Assert.Equal(expectedQueueManifest, queueManifest.ToString());

        // Check table resource.
        var table = storage.AddTables("table");

        var connectionStringTableResource = (IResourceWithConnectionString)table.Resource;

        Assert.Equal("https://mytable", await connectionStringTableResource.GetConnectionStringAsync());
        var expectedTableManifest = """
            {
              "type": "value.v0",
              "connectionString": "{storage.outputs.tableEndpoint}"
            }
            """;
        var tableManifest = await ManifestUtils.GetManifest(table.Resource);
        Assert.Equal(expectedTableManifest, tableManifest.ToString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AddBlobsReturnsExistingResourceWhenNamesMatch(bool addContainerFirst)
    {
        using var builder = TestDistributedApplicationBuilder.Create(output);
        var storage = builder.AddAzureStorage("storage");

        if (addContainerFirst)
        {
            storage.AddBlobContainer("blobcontainer");
        }

        var blobService = storage.AddBlobs("storage-blobs");

        if (!addContainerFirst)
        {
            storage.AddBlobContainer("blobcontainer");
        }

        var blobStorageResource = builder.Resources.OfType<AzureBlobStorageResource>().Single();

        Assert.NotNull(blobStorageResource);
        Assert.Equal("storage-blobs", blobService.Resource.Name);
        Assert.Equal(blobService.Resource, blobStorageResource);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AddQueuesServiceReturnsExistingResourceWhenNamesMatch(bool addQueueFirst)
    {
        using var builder = TestDistributedApplicationBuilder.Create(output);
        var storage = builder.AddAzureStorage("storage");

        if (addQueueFirst)
        {
            storage.AddQueue("queue");
        }

        var queueService = storage.AddQueues("storage-queues");

        if (!addQueueFirst)
        {
            storage.AddQueue("queue");
        }

        var queueStorageResource = builder.Resources.OfType<AzureQueueStorageResource>().Single();

        Assert.NotNull(queueStorageResource);
        Assert.Equal("storage-queues", queueService.Resource.Name);
        Assert.Equal(queueService.Resource, queueStorageResource);
    }

    [Fact]
    public void AddBlobContainerReusesCustomNamedBlobService()
    {
        // Repro for https://github.com/microsoft/aspire/issues/12493
        using var builder = TestDistributedApplicationBuilder.Create(output);
        var storage = builder.AddAzureStorage("storage");
        var blobs = storage.AddBlobs("blobs");

        var container1 = storage.AddBlobContainer("originals");
        var container2 = storage.AddBlobContainer("thumbnails");

        var blobServices = builder.Resources.OfType<AzureBlobStorageResource>().ToList();
        Assert.Single(blobServices);
        Assert.Equal("blobs", blobServices[0].Name);
        Assert.Same(blobs.Resource, container1.Resource.Parent);
        Assert.Same(blobs.Resource, container2.Resource.Parent);
    }

    [Fact]
    public void AddQueueReusesCustomNamedQueueService()
    {
        using var builder = TestDistributedApplicationBuilder.Create(output);
        var storage = builder.AddAzureStorage("storage");
        var queues = storage.AddQueues("queues");

        var q1 = storage.AddQueue("q1");
        var q2 = storage.AddQueue("q2");

        var queueServices = builder.Resources.OfType<AzureQueueStorageResource>().ToList();
        Assert.Single(queueServices);
        Assert.Equal("queues", queueServices[0].Name);
        Assert.Same(queues.Resource, q1.Resource.Parent);
        Assert.Same(queues.Resource, q2.Resource.Parent);
    }

    [Fact]
    public void AddDataLakeFileSystemReusesCustomNamedDataLakeService()
    {
        using var builder = TestDistributedApplicationBuilder.Create(output);
        var storage = builder.AddAzureStorage("storage");
        var dataLake = storage.AddDataLake("datalake");

        var fs1 = storage.AddDataLakeFileSystem("fs1");
        var fs2 = storage.AddDataLakeFileSystem("fs2");

        var dataLakeServices = builder.Resources.OfType<AzureDataLakeStorageResource>().ToList();
        Assert.Single(dataLakeServices);
        Assert.Equal("datalake", dataLakeServices[0].Name);
        Assert.Same(dataLake.Resource, fs1.Resource.Parent);
        Assert.Same(dataLake.Resource, fs2.Resource.Parent);
    }

    [Fact]
    public void AddBlobContainerFirstThenCustomAddBlobsCreatesBoth()
    {
        // Documents order-matters: when AddBlobContainer is called before any AddBlobs,
        // the implicit default-named service is auto-created. A later custom-named
        // AddBlobs creates an additional resource — same behavior as the existing
        // default-name test pre-PR #10635. Also pins that subsequent AddBlobContainer
        // calls continue to attach to the implicit default-named service rather than
        // re-parenting to the later custom-named service.
        using var builder = TestDistributedApplicationBuilder.Create(output);
        var storage = builder.AddAzureStorage("storage");

        var originals = storage.AddBlobContainer("originals");
        var customBlobs = storage.AddBlobs("blobs");
        var derived = storage.AddBlobContainer("derived");

        var blobServices = builder.Resources.OfType<AzureBlobStorageResource>().ToList();
        Assert.Equal(2, blobServices.Count);

        var defaultBlobService = Assert.Single(blobServices, r => r.Name == "storage-blobs");
        var customBlobService = Assert.Single(blobServices, r => r.Name == "blobs");

        Assert.Equal("blobs", customBlobs.Resource.Name);
        Assert.Same(customBlobService, customBlobs.Resource);

        Assert.Same(defaultBlobService, originals.Resource.Parent);
        Assert.Same(defaultBlobService, derived.Resource.Parent);
    }

    [Fact]
    public void AddBlobsCustomThenAddBlobsDefaultCreatesBoth()
    {
        // Pins GetBlobService semantics: adding a custom-named blob service first does
        // not cause a later AddBlobs("{storage}-blobs") to return the custom one.
        using var builder = TestDistributedApplicationBuilder.Create(output);
        var storage = builder.AddAzureStorage("storage");

        var customBlobs = storage.AddBlobs("blobs");
        var defaultBlobs = storage.AddBlobs("storage-blobs");

        var blobServices = builder.Resources.OfType<AzureBlobStorageResource>().ToList();
        Assert.Equal(2, blobServices.Count);
        Assert.NotSame(customBlobs.Resource, defaultBlobs.Resource);
        Assert.Equal("blobs", customBlobs.Resource.Name);
        Assert.Equal("storage-blobs", defaultBlobs.Resource.Name);
    }

    [Fact]
    public void AddBlobsFirstCustomWinsAsImplicitParent()
    {
        // When multiple custom-named blob services are added, AddBlobContainer parents
        // to the first one added (first-wins for implicit parenting).
        using var builder = TestDistributedApplicationBuilder.Create(output);
        var storage = builder.AddAzureStorage("storage");

        var first = storage.AddBlobs("a");
        storage.AddBlobs("b");
        var container = storage.AddBlobContainer("c");

        Assert.Same(first.Resource, container.Resource.Parent);
    }

    [Fact]
    public void RunAsEmulatorAppliesEmulatorResourceAnnotation()
    {
        using var builder = TestDistributedApplicationBuilder.Create(output);
        var storage = builder.AddAzureStorage("storage")
                            .RunAsEmulator();

        // Verify that the EmulatorResourceAnnotation is applied
        Assert.True(storage.Resource.IsEmulator());
        Assert.Contains(storage.Resource.Annotations, a => a is EmulatorResourceAnnotation);
    }

    [Fact]
    public void AddAsExistingResource_ShouldBeIdempotent_ForAzureStorageResource()
    {
        // Arrange
        var storageResource = new AzureStorageResource("test-storage", _ => { });
        var infrastructure = new AzureResourceInfrastructure(storageResource, "test-storage");

        // Act - Call AddAsExistingResource twice
        var firstResult = storageResource.AddAsExistingResource(infrastructure);
        var secondResult = storageResource.AddAsExistingResource(infrastructure);

        // Assert - Both calls should return the same resource instance, not duplicates
        Assert.Same(firstResult, secondResult);
    }

    [Fact]
    public async Task AddAsExistingResource_RespectsExistingAzureResourceAnnotation_ForAzureStorageResource()
    {
        using var builder = TestDistributedApplicationBuilder.Create(output);
        var existingName = builder.AddParameter("existing-storage-name");
        var existingResourceGroup = builder.AddParameter("existing-storage-rg");

        var storage = builder.AddAzureStorage("test-storage")
            .AsExisting(existingName, existingResourceGroup);

        var module = builder.AddAzureInfrastructure("mymodule", infra =>
        {
            _ = storage.Resource.AddAsExistingResource(infra);
        });

        var (manifest, bicep) = await AzureManifestUtils.GetManifestWithBicep(module.Resource, skipPreparer: true);

        await Verify(manifest.ToString(), "json")
             .AppendContentAsFile(bicep, "bicep");
    }

    [Fact]
    public void WithRoleAssignments_EmptyRoles_DoesNotThrow()
    {
        using var builder = TestDistributedApplicationBuilder.Create(output);

        var storage = builder.AddAzureStorage("storage");
        var container = builder.AddContainer("myContainer", "nginx");

        var exception = Record.Exception(() =>
            container.WithRoleAssignments(storage, Array.Empty<StorageBuiltInRole>()));

        Assert.Null(exception);
    }

    [Fact]
    public void WithRoleAssignments_NullRoles_DoesNotThrow()
    {
        using var builder = TestDistributedApplicationBuilder.Create(output);

        var storage = builder.AddAzureStorage("storage");
        var container = builder.AddContainer("myContainer", "nginx");

        var exception = Record.Exception(() =>
            container.WithRoleAssignments(storage, (StorageBuiltInRole[]?)null!));

        Assert.Null(exception);
    }

    [Fact]
    public void WithRoleAssignments_EnumOverload_DoesNotThrow()
    {
        using var builder = TestDistributedApplicationBuilder.Create(output);

        var storage = builder.AddAzureStorage("storage");
        var container = builder.AddContainer("myContainer", "nginx");
        var method = typeof(AzureStorageExtensions)
            .GetMethods(BindingFlags.NonPublic | BindingFlags.Static)
            .Single(m =>
                m.Name == nameof(AzureStorageExtensions.WithRoleAssignments) &&
                m.IsGenericMethodDefinition &&
                m.GetParameters().Length == 3 &&
                m.GetParameters()[2].ParameterType.IsArray &&
                m.GetParameters()[2].ParameterType.GetElementType()?.Name == "AzureStorageRole")
            .MakeGenericMethod(typeof(ContainerResource));

        var roleType = method.GetParameters()[2].ParameterType.GetElementType()!;
        var roles = Array.CreateInstance(roleType, 1);
        roles.SetValue(Enum.Parse(roleType, "StorageBlobDataContributor"), 0);

        var exception = Record.Exception(() =>
            method.Invoke(null, [container, storage, roles]));

        Assert.Null(exception);
    }
}
