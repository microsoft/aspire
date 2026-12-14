// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Net;
using System.Net.Sockets;
using System.Text;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Utils;
using Kusto.Data.Exceptions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Aspire.Hosting.Azure.Kusto.Tests;

public class AzureKustoHealthCheckTests
{
    [Theory]
    [InlineData("http://localhost:1234", "http://127.0.0.1:1234", null)]
    [InlineData("http://LocalHost:1234;Initial Catalog=TestDb", "http://127.0.0.1:1234", "TestDb")]
    [InlineData("http://127.0.0.1:1234", "http://127.0.0.1:1234", null)]
    [InlineData("http://kusto.example:1234", "http://kusto.example:1234", null)]
    public void GetConnectionStringBuilder_ForEmulator_UsesIPv4LoopbackForLocalhost(string connectionString, string expectedDataSource, string? expectedDatabase)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var kusto = builder.AddAzureKustoCluster("kusto").RunAsEmulator();

        var kcsb = AzureKustoBuilderExtensions.GetConnectionStringBuilder(kusto.Resource, connectionString);

        Assert.Equal(expectedDataSource, kcsb.DataSource);
        if (expectedDatabase is not null)
        {
            Assert.Equal(expectedDatabase, kcsb.InitialCatalog);
        }
    }

    [Fact]
    public async Task EmulatorHealthCheck_ReachesEndpointThatOnlyListensOnIPv4Loopback()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var kusto = builder.AddAzureKustoCluster("kusto").RunAsEmulator();

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        // Hold [::1]:port bound without listening so IPv6 loopback connections are refused. This mirrors an emulator
        // endpoint that is only reachable over IPv4 even though "localhost" also resolves to ::1.
        using var ipv6Blocker = TryBindIPv6Loopback(port);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var acceptTask = AcceptAndRespondAsync(listener, cts.Token);

        var kcsb = AzureKustoBuilderExtensions.GetConnectionStringBuilder(kusto.Resource, $"http://localhost:{port}");
        var healthCheck = new AzureKustoHealthCheck(kcsb, checkCluster: true);

        var result = await healthCheck.CheckHealthAsync(new HealthCheckContext(), cts.Token);

        // The request must reach the IPv4-only endpoint. If it never connects, the timeout cancels the accept and fails the test.
        await acceptTask;

        // The fake endpoint answers with 400, so the check is unhealthy.
        Assert.Equal(HealthStatus.Unhealthy, result.Status);
    }

    [Fact]
    public async Task EmulatorHealthCheck_IsUnhealthyWhenDefaultDatabaseIsNotReady()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var endpointBuilder = WebApplication.CreateSlimBuilder();
        endpointBuilder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var endpoint = endpointBuilder.Build();

        // The emulator can answer .show version before it can query its default database.
        endpoint.MapPost("/v1/rest/mgmt", () => Results.Text(
            """
            {"Tables":[{"TableName":"Table_0","Columns":[{"ColumnName":"BuildVersion","DataType":"String","ColumnType":"string"}],"Rows":[["1.0"]]}]}
            """, "application/json"));
        endpoint.MapPost("/v1/rest/query", () => Results.Text(
            """
            {"error":{"code":"BadRequest_EntityNotFound","message":"Request is invalid and cannot be executed.",
            "@type":"Kusto.Data.Exceptions.EntityNotFoundException",
            "@message":"Entity ID 'NetDefaultDB' of kind 'Database' was not found.","@failureCode":400}}
            """, "application/json", statusCode: 400));
        await endpoint.StartAsync(cancellationToken);
        var port = new Uri(Assert.Single(endpoint.Urls)).Port;

        using var builder = TestDistributedApplicationBuilder.Create();
        var kusto = builder.AddAzureKustoCluster("kusto").RunAsEmulator(container =>
        {
            container.WithEndpoint("http", e => e.AllocatedEndpoint = new(e, "localhost", port));
        });
        using var app = builder.Build();
        await builder.Eventing.PublishAsync(new ConnectionStringAvailableEvent(kusto.Resource, app.Services), cancellationToken);

        var healthCheckKey = Assert.Single(kusto.Resource.Annotations.OfType<HealthCheckAnnotation>()).Key;
        var healthChecks = app.Services.GetRequiredService<HealthCheckService>();
        var report = await healthChecks.CheckHealthAsync(registration => registration.Name == healthCheckKey, cancellationToken);

        var entry = Assert.Single(report.Entries).Value;
        Assert.Equal(HealthStatus.Unhealthy, entry.Status);
        Assert.IsType<EntityNotFoundException>(entry.Exception);
    }

    private static Socket? TryBindIPv6Loopback(int port)
    {
        if (!Socket.OSSupportsIPv6)
        {
            return null;
        }

        var socket = new Socket(AddressFamily.InterNetworkV6, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            socket.Bind(new IPEndPoint(IPAddress.IPv6Loopback, port));
            return socket;
        }
        catch (SocketException)
        {
            socket.Dispose();
            return null;
        }
    }

    private static async Task AcceptAndRespondAsync(TcpListener listener, CancellationToken cancellationToken)
    {
        using var client = await listener.AcceptTcpClientAsync(cancellationToken);
        var stream = client.GetStream();

        var buffer = new byte[4096];
        var request = new StringBuilder();
        while (!request.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
        {
            var read = await stream.ReadAsync(buffer, cancellationToken);
            if (read == 0)
            {
                break;
            }
            request.Append(Encoding.ASCII.GetString(buffer, 0, read));
        }

        var response = "HTTP/1.1 400 Bad Request\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray();
        await stream.WriteAsync(response, cancellationToken);
    }
}
