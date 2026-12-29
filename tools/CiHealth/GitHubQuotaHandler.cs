// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Net;

namespace CiHealth;

// The collector is sequential. Track actual requests here, underneath the
// shared client, so pagination, redirects and built-in retries are counted.
internal sealed class GitHubQuotaHandler(HttpMessageHandler inner, TimeProvider clock, TimeSpan waitBudget, TimeSpan deadline)
    : DelegatingHandler(inner)
{
    private readonly long _started = clock.GetTimestamp();
    private TimeSpan _waited;
    private DateTimeOffset? _reset;
    private bool _minimumBackoffPending;

    public int Requests { get; private set; }
    public int ApiRequests { get; private set; }
    public bool ResetPending => _reset is not null;

    public async Task WaitForResetAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var now = clock.GetUtcNow();
        if (_reset is { } reset)
        {
            var delay = reset - now;
            if (_minimumBackoffPending && delay < TimeSpan.FromSeconds(1))
            {
                // A stale primary reset must consume budget even if the caller was delayed.
                delay = TimeSpan.FromSeconds(1);
            }
            if (delay > TimeSpan.Zero)
            {
                if (delay > waitBudget - _waited || delay >= deadline - clock.GetElapsedTime(_started))
                {
                    throw new Aspire.TestTools.GitHubApiException("GitHub quota reset exceeds the wait or collection budget.",
                        HttpStatusCode.TooManyRequests);
                }
                Console.Error.WriteLine(FormattableString.Invariant($"Waiting {delay.TotalSeconds:F0}s for GitHub quota reset."));
                var started = clock.GetTimestamp();
                try
                {
                    await Task.Delay(delay, clock, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    // An artifact deadline can interrupt a wait without ending the collection.
                    _waited += clock.GetElapsedTime(started);
                }
            }
        }
        _reset = null;
        _minimumBackoffPending = false;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var api = request.RequestUri?.Host == "api.github.com";
        if (api && _reset > clock.GetUtcNow())
        {
            // Pagination and built-in retries run under the shared client's
            // socket timeout. Return to the outer caller before sleeping; a
            // deliberate rebuild can wait much longer than a single request.
            throw new Aspire.TestTools.GitHubApiException("GitHub quota reset is pending.", HttpStatusCode.TooManyRequests);
        }
        Requests++;
        if (api)
        {
            ApiRequests++;
        }
        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var throttled = api && response.StatusCode is (HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests);
        var primaryLimit = false;
        if (api && long.TryParse(Header(response, "X-RateLimit-Remaining"), NumberStyles.None, CultureInfo.InvariantCulture, out var remaining) &&
            remaining == 0 &&
            long.TryParse(Header(response, "X-RateLimit-Reset"), NumberStyles.None, CultureInfo.InvariantCulture, out var unix) &&
            unix is >= 0 and < 253402300799)
        {
            // Header timestamps have one-second resolution; don't retry just
            // before the server's clock enters the next quota window.
            _reset = DateTimeOffset.FromUnixTimeSeconds(unix + 1);
            primaryLimit = throttled;
            // Clock skew or a stale reset must not cause an unbudgeted hot loop.
            _minimumBackoffPending = primaryLimit && _reset <= clock.GetUtcNow();
        }
        var retryAfterLimit = false;
        if (throttled &&
            response.Headers.RetryAfter is { } retry &&
            (retry.Delta ?? retry.Date - clock.GetUtcNow()) is { } delay)
        {
            // Retry-After identifies throttling even while primary quota remains.
            // A zero/past header still needs a bounded delay to avoid a hot retry loop.
            var now = clock.GetUtcNow();
            delay = delay < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : delay;
            var retryAt = delay >= DateTimeOffset.MaxValue - now ? DateTimeOffset.MaxValue : now + delay;
            if (_reset is null || retryAt > _reset)
            {
                _reset = retryAt;
            }
            retryAfterLimit = true;
        }
        if (primaryLimit || retryAfterLimit)
        {
            // Prevent the shared client's internal retry sleeps from bypassing the quota budget.
            response.Dispose();
            throw new Aspire.TestTools.GitHubApiException("GitHub quota reset is pending.", HttpStatusCode.TooManyRequests);
        }
        return response;
    }

    private static string? Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;
}
