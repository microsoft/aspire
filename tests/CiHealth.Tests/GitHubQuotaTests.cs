// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Net;
using Aspire.TestTools;
using Xunit;

namespace CiHealth.Tests;

public class GitHubQuotaTests
{
    [Fact]
    public async Task AQuotaResetBeyondRemainingDeadlineDoesNotWaitOrSend()
    {
        var clock = new TestClock();
        using var quota = new GitHubQuotaHandler(new QuotaResponse(clock), clock, TimeSpan.FromMinutes(2), TimeSpan.FromSeconds(10));
        using var client = new HttpMessageInvoker(quota, disposeHandler: false);
        using var first = new HttpRequestMessage(HttpMethod.Get, "https://api.github.com/repos/microsoft/aspire");
        using var response = await client.SendAsync(first, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        clock.Seconds = 9;
        await Assert.ThrowsAsync<GitHubApiException>(() => quota.WaitForResetAsync(TestContext.Current.CancellationToken));
        Assert.Equal(1, quota.Requests);
    }

    private sealed class TestClock : TimeProvider
    {
        public long Seconds { get; set; }
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Seconds;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddSeconds(Seconds);
    }

    private sealed class QuotaResponse(TimeProvider clock) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            response.Headers.Add("X-RateLimit-Remaining", "0");
            response.Headers.Add("X-RateLimit-Reset", clock.GetUtcNow().AddSeconds(10).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));
            return Task.FromResult(response);
        }
    }
}
