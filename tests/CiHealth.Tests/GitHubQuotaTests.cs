// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Net;
using Aspire.TestTools;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace CiHealth.Tests;

public class GitHubQuotaTests
{
    [Theory]
    [InlineData(HttpStatusCode.Forbidden, false)]
    [InlineData(HttpStatusCode.TooManyRequests, false)]
    [InlineData(HttpStatusCode.Forbidden, true)]
    public async Task SecondaryLimitWaitsForRetryAfterOrStopsOnCancellation(HttpStatusCode status, bool cancel)
    {
        var clock = new FakeTimeProvider();
        var endpoint = new SecondaryResponse(status, TimeSpan.FromMinutes(1));
        using var quota = new GitHubQuotaHandler(endpoint, clock, TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(3));
        using var http = new HttpClient(quota, disposeHandler: false);
        using var client = new GitHubApiClient(http, _ => Task.FromResult("fixture-token"), new Uri("https://api.github.com/"));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var source = new GitHubSource(client, quota);

        var listing = source.ListArtifactsAsync(1, cancellation.Token);
        Assert.False(listing.IsCompleted);
        Assert.Equal(1, quota.ApiRequests);
        if (cancel)
        {
            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => listing);
            Assert.Equal(1, quota.ApiRequests);
        }
        else
        {
            clock.Advance(TimeSpan.FromSeconds(59));
            Assert.False(listing.IsCompleted);
            clock.Advance(TimeSpan.FromSeconds(1));
            Assert.Empty(await listing);
            Assert.Equal(2, quota.ApiRequests);
        }
    }

    [Theory]
    [InlineData(null, HttpStatusCode.Forbidden)]
    [InlineData(121, HttpStatusCode.TooManyRequests)]
    public async Task PermissionFailureAndExcessiveRetryAfterDoNotWait(int? seconds, HttpStatusCode expected)
    {
        var clock = new FakeTimeProvider();
        using var quota = new GitHubQuotaHandler(new SecondaryResponse(HttpStatusCode.Forbidden,
            seconds is { } delay ? TimeSpan.FromSeconds(delay) : null), clock, TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(3));
        using var http = new HttpClient(quota, disposeHandler: false);
        using var client = new GitHubApiClient(http, _ => Task.FromResult("fixture-token"), new Uri("https://api.github.com/"));
        var source = new GitHubSource(client, quota);

        var error = await Assert.ThrowsAsync<GitHubApiException>(() => source.ListArtifactsAsync(1, TestContext.Current.CancellationToken));
        Assert.Equal(expected, error.StatusCode);
        Assert.Equal(1, quota.ApiRequests);
    }

    [Fact]
    public async Task CancelledWaitChargesOnlyElapsedTime()
    {
        var clock = new FakeTimeProvider();
        using var quota = new GitHubQuotaHandler(new SecondaryResponse(HttpStatusCode.TooManyRequests, TimeSpan.FromSeconds(100)),
            clock, TimeSpan.FromSeconds(120), TimeSpan.FromMinutes(3));
        using var http = new HttpClient(quota, disposeHandler: false);
        using var client = new GitHubApiClient(http, _ => Task.FromResult("fixture-token"), new Uri("https://api.github.com/"));
        using var interrupted = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var source = new GitHubSource(client, quota);
        var first = source.ListArtifactsAsync(1, interrupted.Token);
        clock.Advance(TimeSpan.FromSeconds(10));
        await interrupted.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);

        var next = source.ListArtifactsAsync(2, TestContext.Current.CancellationToken);
        Assert.False(next.IsCompleted);
        clock.Advance(TimeSpan.FromSeconds(90));
        Assert.Empty(await next);
        Assert.Equal(2, quota.ApiRequests);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, false)]
    [InlineData(HttpStatusCode.TooManyRequests, false)]
    [InlineData(HttpStatusCode.Forbidden, true)]
    [InlineData(HttpStatusCode.TooManyRequests, true)]
    public async Task ExpiredPrimaryResetWaitsAndChargesBudget(HttpStatusCode status, bool repeat)
    {
        var clock = new FakeTimeProvider();
        using var quota = new GitHubQuotaHandler(new PrimaryResponse(status, clock, TimeSpan.FromSeconds(-10), repeat ? 2 : 1, "0"),
            clock, TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(1));
        using var http = new HttpClient(quota, disposeHandler: false);
        using var client = new GitHubApiClient(http, _ => Task.FromResult("fixture-token"), new Uri("https://api.github.com/"));
        var source = new GitHubSource(client, quota);

        var listing = source.ListArtifactsAsync(1, TestContext.Current.CancellationToken);
        Assert.False(listing.IsCompleted);
        Assert.Equal(1, quota.ApiRequests);
        clock.Advance(TimeSpan.FromSeconds(1));

        if (repeat)
        {
            var error = await Assert.ThrowsAsync<GitHubApiException>(() => listing);
            Assert.Equal(HttpStatusCode.TooManyRequests, error.StatusCode);
        }
        else
        {
            Assert.Empty(await listing);
        }
        Assert.Equal(2, quota.ApiRequests);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "0")]
    [InlineData(HttpStatusCode.TooManyRequests, "0")]
    [InlineData(HttpStatusCode.Forbidden, "00")]
    public async Task PrimaryLimitWithoutRetryAfterHonorsZeroWaitBudget(HttpStatusCode status, string remaining)
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        using var quota = new GitHubQuotaHandler(new PrimaryResponse(status, clock, TimeSpan.FromSeconds(3), 1, remaining),
            clock, TimeSpan.Zero, TimeSpan.FromMinutes(1));
        using var http = new HttpClient(quota, disposeHandler: false);
        using var client = new GitHubApiClient(http, _ => Task.FromResult("fixture-token"), new Uri("https://api.github.com/"));
        var source = new GitHubSource(client, quota);

        var listing = source.ListArtifactsAsync(1, TestContext.Current.CancellationToken);
        Assert.True(listing.IsCompleted);
        var error = await Assert.ThrowsAsync<GitHubApiException>(() => listing);
        Assert.Equal(HttpStatusCode.TooManyRequests, error.StatusCode);
        Assert.Equal(1, quota.ApiRequests);
    }

    [Fact]
    public async Task ExpiredPrimaryResetStillWaitsWhenCallerIsDelayed()
    {
        var clock = new FakeTimeProvider();
        using var quota = new GitHubQuotaHandler(new PrimaryResponse(HttpStatusCode.Forbidden, clock, TimeSpan.FromSeconds(-10), 1, "0"),
            clock, TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(1));
        using var http = new HttpMessageInvoker(quota, disposeHandler: false);
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.github.com/repos/microsoft/aspire");
        await Assert.ThrowsAsync<GitHubApiException>(() => http.SendAsync(request, TestContext.Current.CancellationToken));

        clock.Advance(TimeSpan.FromSeconds(10));
        var wait = quota.WaitForResetAsync(TestContext.Current.CancellationToken);
        Assert.False(wait.IsCompleted);
        clock.Advance(TimeSpan.FromSeconds(1));
        await wait;
        Assert.False(quota.ResetPending);
    }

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

    private sealed class SecondaryResponse(HttpStatusCode status, TimeSpan? retryAfter) : HttpMessageHandler
    {
        private bool _sent;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = _sent
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"total_count":0,"artifacts":[]}""") }
                : new HttpResponseMessage(status);
            if (!_sent && retryAfter is { } delay)
            {
                response.Headers.RetryAfter = new(delay);
            }
            response.Headers.Add("X-RateLimit-Remaining", "100");
            _sent = true;
            return Task.FromResult(response);
        }
    }

    private sealed class PrimaryResponse(HttpStatusCode status, TimeProvider clock, TimeSpan resetOffset, int failures, string remaining) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var limited = failures-- > 0;
            var response = limited
                ? new HttpResponseMessage(status)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"total_count":0,"artifacts":[]}""") };
            response.Headers.Add("X-RateLimit-Remaining", limited ? remaining : "100");
            if (limited)
            {
                response.Headers.Add("X-RateLimit-Reset", clock.GetUtcNow().Add(resetOffset).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));
            }
            return Task.FromResult(response);
        }
    }
}
