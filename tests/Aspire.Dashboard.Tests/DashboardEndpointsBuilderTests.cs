// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Net;
using Aspire.Dashboard.Tests.Integration;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace Aspire.Dashboard.Tests;

public class DashboardEndpointsBuilderTests(ITestOutputHelper testOutputHelper)
{
    [Theory]
    [InlineData("/api/telemetry/spans", "?limit=0")]
    [InlineData("/api/telemetry/spans", "?limit=-1")]
    [InlineData("/api/telemetry/spans", "?limit=-2147483648")]
    [InlineData("/api/telemetry/spans", "?limit=0&follow=true")]
    [InlineData("/api/telemetry/logs", "?limit=0")]
    [InlineData("/api/telemetry/logs", "?limit=-1")]
    [InlineData("/api/telemetry/logs", "?limit=0&follow=true")]
    [InlineData("/api/telemetry/traces", "?limit=0")]
    [InlineData("/api/telemetry/traces", "?limit=-1")]
    public async Task TelemetryEndpoint_NonPositiveLimit_ReturnsBadRequest(string path, string queryString)
    {
        await using var app = IntegrationTestHelpers.CreateDashboardWebApplication(testOutputHelper);
        await app.StartAsync().DefaultTimeout();
        using var client = IntegrationTestHelpers.CreateHttpClient($"http://{app.FrontendSingleEndPointAccessor().EndPoint}");
        using var response = await client.GetAsync(path + queryString).DefaultTimeout();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problemDetails = await response.Content.ReadFromJsonAsync<ProblemDetails>().DefaultTimeout();
        Assert.NotNull(problemDetails);
        Assert.Equal("Invalid limit", problemDetails.Title);
        Assert.Equal("The limit value must be greater than 0.", problemDetails.Detail);
    }
}
