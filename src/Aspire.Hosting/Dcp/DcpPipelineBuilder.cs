// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Net;
using k8s;
using k8s.Autorest;
using Microsoft.Extensions.Logging;
using Polly;
using Polly.Retry;
using Polly.Timeout;

namespace Aspire.Hosting.Dcp;

internal static class DcpPipelineBuilder
{
    /// <summary>Waits for a Windows executable to reach a terminal state after a stop request.</summary>
    public static ResiliencePipeline<bool> BuildWindowsExecutableStopRetryPipeline(ILogger logger, TimeProvider timeProvider)
    {
        // DCP can spend 26 seconds stopping a monitored Windows process, before reconciling its final state.
        // https://github.com/microsoft/dcp/blob/v0.27.4/pkg/process/process_context.go#L13-L28
        return new ResiliencePipelineBuilder<bool> { TimeProvider = timeProvider }
            // Bound API calls as well as retry delays so a stalled DCP cannot hold up later commands.
            .AddTimeout(TimeSpan.FromSeconds(35))
            .AddRetry(new RetryStrategyOptions<bool>
            {
                BackoffType = DelayBackoffType.Exponential,
                Delay = TimeSpan.FromMilliseconds(200),
                MaxDelay = TimeSpan.FromSeconds(3),
                MaxRetryAttempts = 13, // 3 seconds of ramp-up and nine 3-second delays.
                ShouldHandle = new PredicateBuilder<bool>()
                    .HandleResult(stopped => !stopped)
                    // Retry per-call timeouts; the outer timeout still bounds the entire stop operation.
                    .Handle<TimeoutRejectedException>()
                    // Match DCP creation's transient HTTP statuses, which the inner PATCH/GET policies do not retry.
                    .Handle<HttpOperationException>(ex => ex.Response?.StatusCode is
                        HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or
                        HttpStatusCode.GatewayTimeout or HttpStatusCode.TooManyRequests),
                OnRetry = retry =>
                {
                    logger.LogDebug(retry.Outcome.Exception, "Retrying check for stopped executable. Attempt: {Attempt}.", retry.AttemptNumber);
                    return ValueTask.CompletedTask;
                }
            })
            .Build();
    }

    public static ResiliencePipeline<bool> BuildDeleteRetryPipeline(ILogger logger)
    {
        var ensureDeleteRetryStrategy = new RetryStrategyOptions<bool>()
        {
            BackoffType = DelayBackoffType.Exponential,
            Delay = TimeSpan.FromMilliseconds(200),
            UseJitter = true,
            MaxRetryAttempts = 10, // Cumulative time for all attempts amounts to about 15 seconds
            MaxDelay = TimeSpan.FromSeconds(3),
            ShouldHandle = args => ValueTask.FromResult(!args.Outcome.Result),
            OnRetry = (retry) =>
            {
                logger.LogDebug("Retrying check for deleted resource. Attempt: {Attempt}. Error message: {ErrorMessage}", retry.AttemptNumber, retry.Outcome.Exception?.Message);
                return ValueTask.CompletedTask;
            }
        };

        var execution = new ResiliencePipelineBuilder<bool>().AddRetry(ensureDeleteRetryStrategy).Build();
        return execution;
    }

    public static ResiliencePipeline BuildObjectWatchRetryPipeline(DcpOptions dcpOptions, ILogger logger, TimeSpan? timeout = null)
    {
        var withTimeout = new TimeoutStrategyOptions()
        {
            Timeout = timeout ?? dcpOptions.ServiceStartupWatchTimeout
        };

        var tryTwice = new RetryStrategyOptions()
        {
            BackoffType = DelayBackoffType.Constant,
            MaxDelay = TimeSpan.FromSeconds(1),
            UseJitter = true,
            MaxRetryAttempts = 1,
            ShouldHandle = new PredicateBuilder().Handle<Exception>(),
            OnRetry = (retry) =>
            {
                logger.LogDebug(
                    retry.Outcome.Exception,
                    "Watching for service port allocation ended with an error after {WatchDurationMs} (iteration {Iteration})",
                    retry.Duration.TotalMilliseconds,
                    retry.AttemptNumber
                );
                return ValueTask.CompletedTask;
            }
        };

        var execution = new ResiliencePipelineBuilder().AddRetry(tryTwice).AddTimeout(withTimeout).Build();
        return execution;
    }

    public static ResiliencePipeline BuildWatchResourcePipeline(ILogger logger)
    {
        var retryUntilCancelled = new RetryStrategyOptions()
        {
            ShouldHandle = new PredicateBuilder()
                .HandleInner<EndOfStreamException>()
                .HandleInner<KubernetesException>(ex => IsRetryableWatchStatusCode(ex.Status.Code))
                .HandleInner<HttpOperationException>(ex => IsRetryableWatchStatusCode((int)ex.Response.StatusCode)),
            BackoffType = DelayBackoffType.Exponential,
            MaxRetryAttempts = int.MaxValue,
            UseJitter = true,
            MaxDelay = TimeSpan.FromSeconds(30),
            OnRetry = (retry) =>
            {
                logger.LogDebug(
                    retry.Outcome.Exception,
                    "Long poll watch operation was ended by server after {LongPollDurationInMs} milliseconds (iteration {Iteration}).",
                    retry.Duration.TotalMilliseconds,
                    retry.AttemptNumber
                    );
                return ValueTask.CompletedTask;
            }
        };

        var pipeline = new ResiliencePipelineBuilder().AddRetry(retryUntilCancelled).Build();
        return pipeline;
    }

    private static bool IsRetryableWatchStatusCode(int? statusCode) => statusCode is
        (int)HttpStatusCode.Gone or
        (int)HttpStatusCode.RequestTimeout or
        (int)HttpStatusCode.TooManyRequests or
        (int)HttpStatusCode.InternalServerError or
        (int)HttpStatusCode.BadGateway or
        (int)HttpStatusCode.ServiceUnavailable or
        (int)HttpStatusCode.GatewayTimeout;
}
