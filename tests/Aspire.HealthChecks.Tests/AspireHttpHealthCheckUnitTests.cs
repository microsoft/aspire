// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Net;
using System.Text;
using Aspire.Hosting.Health;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Aspire.HealthChecks.Tests;

public class AspireHttpHealthCheckUnitTests
{
    [Fact]
    public async Task CheckHealthAsync_ParsesAspireFormatJson()
    {
        var json = """
            {
                "status": "Unhealthy",
                "entries": {
                    "database": {
                        "status": "Healthy",
                        "description": "Database is responsive"
                    },
                    "storage": {
                        "status": "Degraded",
                        "description": "Storage is slow"
                    },
                    "external_api": {
                        "status": "Unhealthy",
                        "description": "External API is unavailable",
                        "exception": "Connection timeout"
                    }
                }
            }
            """;

        var result = await CheckAsync(new TestHttpMessageHandler(HttpStatusCode.ServiceUnavailable, json), expectedStatusCode: 200);

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        var entries = GetEntries(result);
        Assert.Equal(3, entries.Count);
        Assert.Equal(new AspireHealthCheckEntry(HealthStatus.Healthy, "Database is responsive", null), entries["database"]);
        Assert.Equal(new AspireHealthCheckEntry(HealthStatus.Degraded, "Storage is slow", null), entries["storage"]);
        Assert.Equal(new AspireHealthCheckEntry(HealthStatus.Unhealthy, "External API is unavailable", "Connection timeout"), entries["external_api"]);
    }

    [Fact]
    public async Task CheckHealthAsync_MalformedEntryDoesNotDiscardValidEntries()
    {
        var json = """
            {
                "status": 2,
                "entries": {
                    "numeric": { "status": 2, "description": 5 },
                    "unknown": { "status": "Sleeping" },
                    "notAnObject": "Healthy",
                    "healthy": { "status": "Healthy", "description": "ok" },
                    "failing": { "status": "Unhealthy", "exception": "boom" }
                }
            }
            """;

        var result = await CheckAsync(new TestHttpMessageHandler(HttpStatusCode.OK, json), expectedStatusCode: 200);

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        var entries = GetEntries(result);
        Assert.Equal(new AspireHealthCheckEntry(HealthStatus.Unhealthy, null, null), entries["numeric"]);
        Assert.Equal(new AspireHealthCheckEntry(HealthStatus.Unhealthy, null, null), entries["unknown"]);
        Assert.Equal(new AspireHealthCheckEntry(HealthStatus.Unhealthy, null, null), entries["notAnObject"]);
        Assert.Equal(new AspireHealthCheckEntry(HealthStatus.Healthy, "ok", null), entries["healthy"]);
        Assert.Equal(new AspireHealthCheckEntry(HealthStatus.Unhealthy, null, "boom"), entries["failing"]);
    }

    [Fact]
    public async Task CheckHealthAsync_AspireFormatJsonEnforcesExpectedStatusCode()
    {
        var json = """{ "status": "Healthy", "entries": { "database": { "status": "Healthy" } } }""";

        var result = await CheckAsync(new TestHttpMessageHandler(HttpStatusCode.OK, json), expectedStatusCode: 201);

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Equal("Request to http://test/health returned 200 OK", result.Description);
        Assert.Equal(HealthStatus.Healthy, GetEntries(result)["database"].Status);
    }

    [Fact]
    public async Task CheckHealthAsync_NonJsonResponseFallsBackToStatusCode()
    {
        var result = await CheckAsync(new TestHttpMessageHandler(HttpStatusCode.ServiceUnavailable, "{}", "text/plain"), expectedStatusCode: 200);

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Equal("Request to http://test/health returned 503 ServiceUnavailable", result.Description);
        Assert.Empty(result.Data);
    }

    [Fact]
    public async Task CheckHealthAsync_OversizedJsonBodyFallsBackToStatusCode()
    {
        var json = """{ "status": "Unhealthy", "entries": {} }""" + new string(' ', AspireHttpHealthCheck.MaxResponseBodyBytes);

        var result = await CheckAsync(new TestHttpMessageHandler(HttpStatusCode.OK, json), expectedStatusCode: 200);

        Assert.Equal(HealthStatus.Healthy, result.Status);
        Assert.Empty(result.Data);
    }

    [Fact]
    public async Task CheckHealthAsync_JsonBodyReadFailureFallsBackToStatusCode()
    {
        var handler = new TestHttpMessageHandler(HttpStatusCode.OK, new StreamContent(new ThrowingStream()));
        handler.Content.Headers.ContentType = new("application/json");

        var result = await CheckAsync(handler, expectedStatusCode: 200);

        Assert.Equal(HealthStatus.Healthy, result.Status);
        Assert.Empty(result.Data);
    }

    [Fact]
    public void MergeHealthReports_RemovesChildrenNoLongerReportedByParent()
    {
        var unhealthyChild = CreateReport(("parent", CreateParentEntry(("database", HealthStatus.Unhealthy))));
        var reports = ResourceHealthCheckService.MergeHealthReports([], unhealthyChild, DateTime.UtcNow);
        Assert.Contains(reports, r => r.Name == "parent/database" && r.Status == HealthStatus.Unhealthy);

        var plainHealthy = CreateReport(("parent", new HealthReportEntry(HealthStatus.Healthy, null, TimeSpan.Zero, null, null)));
        reports = ResourceHealthCheckService.MergeHealthReports(reports, plainHealthy, DateTime.UtcNow);

        var report = Assert.Single(reports);
        Assert.Equal("parent", report.Name);
        Assert.Equal(HealthStatus.Healthy, report.Status);
    }

    [Fact]
    public void MergeHealthReports_ScopesChildrenToParent()
    {
        var report = CreateReport(
            ("database", new HealthReportEntry(HealthStatus.Unhealthy, "top-level", TimeSpan.Zero, null, null)),
            ("parent", CreateParentEntry(("database", HealthStatus.Healthy))));

        var reports = ResourceHealthCheckService.MergeHealthReports([], report, DateTime.UtcNow);

        Assert.Collection(reports.OrderBy(r => r.Name, StringComparer.Ordinal),
            r => Assert.Equal(("database", HealthStatus.Unhealthy, "top-level"), (r.Name, r.Status, r.Description)),
            r => Assert.Equal(("parent", (HealthStatus?)HealthStatus.Healthy), (r.Name, r.Status)),
            r => Assert.Equal(("parent/database", (HealthStatus?)HealthStatus.Healthy), (r.Name, r.Status)));
    }

    private static async Task<HealthCheckResult> CheckAsync(TestHttpMessageHandler handler, int expectedStatusCode)
    {
        using var httpClient = new HttpClient(handler);
        return await AspireHttpHealthCheck.CheckUriAsync(new Uri("http://test/health"), expectedStatusCode, () => httpClient, CreateContext(), CancellationToken.None);
    }

    private static IReadOnlyDictionary<string, AspireHealthCheckEntry> GetEntries(HealthCheckResult result)
    {
        return Assert.IsAssignableFrom<IReadOnlyDictionary<string, AspireHealthCheckEntry>>(result.Data[HealthCheckConstants.DataKeys.Entries]);
    }

    private static HealthReportEntry CreateParentEntry(params (string Name, HealthStatus Status)[] children)
    {
        var entries = children.ToDictionary(c => c.Name, c => new AspireHealthCheckEntry(c.Status, null, null));
        var data = new Dictionary<string, object> { [HealthCheckConstants.DataKeys.Entries] = entries };
        return new HealthReportEntry(HealthStatus.Healthy, null, TimeSpan.Zero, null, data);
    }

    private static HealthReport CreateReport(params (string Name, HealthReportEntry Entry)[] entries)
    {
        return new HealthReport(entries.ToDictionary(e => e.Name, e => e.Entry), TimeSpan.Zero);
    }

    private static HealthCheckContext CreateContext() => new()
    {
        Registration = new HealthCheckRegistration("test-resource", _ => throw new NotSupportedException(), HealthStatus.Unhealthy, tags: null)
    };

    private sealed class TestHttpMessageHandler(HttpStatusCode statusCode, HttpContent content) : HttpMessageHandler
    {
        public TestHttpMessageHandler(HttpStatusCode statusCode, string content, string mediaType = "application/json")
            : this(statusCode, new StringContent(content, Encoding.UTF8, mediaType))
        {
        }

        public HttpContent Content { get; } = content;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(new HttpResponseMessage(statusCode) { Content = Content });
        }
    }

    private sealed class ThrowingStream : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => throw new IOException("Connection reset");

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => throw new IOException("Connection reset");
    }
}