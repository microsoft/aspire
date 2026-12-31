// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Hosting.Testing.Tests;
using Aspire.Hosting.Tests.Helpers;
using Aspire.Hosting.Utils;
using Aspire.TestUtilities;
using Microsoft.AspNetCore.InternalTesting;

namespace Aspire.Hosting.Tests;

[Collection("SlimTestProgram")]
[Trait("Partition", "2")]
public class SlimTestProgramTests
{
    private readonly SlimTestProgramFixture _slimTestProgramFixture;

    public SlimTestProgramTests(SlimTestProgramFixture slimTestProgramFixture)
    {
        _slimTestProgramFixture = slimTestProgramFixture;
    }

    [Fact]
    [QuarantinedTest("https://github.com/microsoft/aspire/issues/9672")]
    public async Task TestProjectStartsAndStopsCleanly()
    {
        var testProgram = _slimTestProgramFixture.TestProgram;

        using var cts = AsyncTestHelpers.CreateDefaultTimeoutTokenSource(TestConstants.LongTimeoutDuration);

        // Make sure each service is running
        await EnsureServicesAreRunning(testProgram, cts.Token);
    }

    internal static async Task EnsureServicesAreRunning(TestProgram testProgram, CancellationToken cancellationToken)
    {
        var app = testProgram.App ?? throw new ArgumentException("TestProgram.App is null");
        using var clientA = app.CreateHttpClientWithResilience(testProgram.ServiceABuilder.Resource.Name, "http");
        await clientA.GetStringAsync("/", cancellationToken);

        using var clientB = app.CreateHttpClientWithResilience(testProgram.ServiceBBuilder.Resource.Name, "http");
        await clientB.GetStringAsync("/", cancellationToken);

        using var clientC = app.CreateHttpClientWithResilience(testProgram.ServiceCBuilder.Resource.Name, "http");
        await clientC.GetStringAsync("/", cancellationToken);
    }

    [Fact]
    [QuarantinedTest("https://github.com/microsoft/aspire/issues/9671")]
    public async Task TestPortOnEndpointAnnotationAndAllocatedEndpointAnnotationMatch()
    {
        var testProgram = _slimTestProgramFixture.TestProgram;

        using var cts = AsyncTestHelpers.CreateDefaultTimeoutTokenSource(TestConstants.LongTimeoutDuration);

        // Make sure each service is running
        await EnsureServicesAreRunning(testProgram, cts.Token);

        foreach (var projectBuilders in testProgram.ServiceProjectBuilders)
        {
            var endpoint = projectBuilders.Resource.Annotations.OfType<EndpointAnnotation>().Single();
            Assert.NotNull(endpoint.AllocatedEndpoint);
            Assert.Equal(endpoint.Port, endpoint.AllocatedEndpoint.Port);
        }
    }
}

// Keep fixed-port probing and binding separate from other AppHost tests in this test process.
[CollectionDefinition(nameof(SlimTestProgramReplicatedTests), DisableParallelization = true)]
public class SlimTestProgramReplicatedCollection;

[Collection(nameof(SlimTestProgramReplicatedTests))]
[Trait("Partition", "2")]
public class SlimTestProgramReplicatedTests(ITestOutputHelper testOutputHelper)
{
    [Fact]
    public async Task TestPortOnEndpointAnnotationAndAllocatedEndpointAnnotationMatchForReplicatedServices()
    {
        const int replicaCount = 2;
        using var testProgram = TestProgram.Create<DistributedApplicationTests>("replicated-ports", randomizePorts: false);
        testProgram.AppBuilder.WithTestAndResourceLogging(testOutputHelper);

        var projects = testProgram.ServiceProjectBuilders;
        HashSet<int> requestedPorts = [];
        foreach (var project in projects)
        {
            int port;
            do
            {
                // Stay outside DCP's default allocation range (10000-32767) because
                // the test needs to request fixed public ports.
                port = await Network.GetAvailablePortAsync(minPort: 8000, maxPort: 9999);
            }
            while (!requestedPorts.Add(port));

            project.WithReplicas(replicaCount).WithEndpoint("http", endpoint => endpoint.Port = port);
        }

        await using var app = testProgram.Build();
        using (var startupCts = AsyncTestHelpers.CreateDefaultTimeoutTokenSource(TestConstants.LongTimeoutDuration))
        {
            await app.StartAsync(startupCts.Token);
        }

        using var readyCts = AsyncTestHelpers.CreateDefaultTimeoutTokenSource(TestConstants.LongTimeoutDuration);
        await Task.WhenAll(projects.Select(async project =>
        {
            var replicaNames = project.Resource.GetResolvedResourceNames();
            Assert.Equal(replicaCount, replicaNames.Length);
            await Task.WhenAll(replicaNames.Select(replicaName => app.ResourceNotifications.WaitForResourceAsync(
                project.Resource.Name,
                e => e.ResourceId == replicaName && e.Snapshot.State?.Text == KnownResourceStates.Running,
                readyCts.Token)));
        }));

        using var httpCts = AsyncTestHelpers.CreateDefaultTimeoutTokenSource(TestConstants.LongTimeoutDuration);
        await SlimTestProgramTests.EnsureServicesAreRunning(testProgram, httpCts.Token);

        foreach (var project in projects)
        {
            var endpoint = project.Resource.Annotations.OfType<EndpointAnnotation>().Single();
            Assert.NotNull(endpoint.AllocatedEndpoint);
            Assert.Equal(endpoint.Port, endpoint.AllocatedEndpoint.Port);
        }
    }
}
