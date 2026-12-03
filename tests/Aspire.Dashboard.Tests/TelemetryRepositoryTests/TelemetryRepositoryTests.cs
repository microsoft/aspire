// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using System.Runtime.CompilerServices;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Model.Otlp;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Otlp.Storage;
using Google.Protobuf.Collections;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Testing;
using OpenTelemetry.Proto.Logs.V1;
using OpenTelemetry.Proto.Metrics.V1;
using OpenTelemetry.Proto.Trace.V1;
using Xunit;
using static Aspire.Tests.Shared.Telemetry.TelemetryTestHelpers;

namespace Aspire.Dashboard.Tests.TelemetryRepositoryTests;

public abstract class TelemetryRepositoryTests : TelemetryRepositoryTestBase
{
    private static readonly DateTime s_testTime = new(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task AddData_WhilePaused_IsDiscarded()
    {
        // Arrange
        var pauseManager = new PauseManager();
        using var repositoryContext = await CreateRepositoryAsync(pauseManager: pauseManager);
        using var subscription = repositoryContext.Repository.OnNewLogs(resourceKey: null, SubscriptionType.Other, () => Task.CompletedTask);

        // Act and assert
        pauseManager.SetStructuredLogsPaused(true);
        pauseManager.SetMetricsPaused(true);
        pauseManager.SetTracesPaused(true);
        await AddLog();
        await AddMetric();
        await AddTrace();

        var resourceKey = new ResourceKey("resource", "resource");
        Assert.Empty((await repositoryContext.Repository.GetLogsAsync(new GetLogsContext { ResourceKeys = [resourceKey], Count = 100, Filters = [], StartIndex = 0 }, cancellationToken: CancellationToken.None)).Items);
        Assert.Null(repositoryContext.Repository.GetResource(resourceKey));
        Assert.Empty((await repositoryContext.Repository.GetTracesAsync(new GetTracesRequest { ResourceKeys = [resourceKey], Count = 100, Filters = [], StartIndex = 0 }, cancellationToken: CancellationToken.None)).PagedResult.Items);

        pauseManager.SetStructuredLogsPaused(false);
        pauseManager.SetMetricsPaused(false);
        pauseManager.SetTracesPaused(false);

        await AddLog();
        await AddMetric();
        await AddTrace();
        Assert.Single((await repositoryContext.Repository.GetLogsAsync(new GetLogsContext { ResourceKeys = [resourceKey], Count = 100, Filters = [], StartIndex = 0 }, cancellationToken: CancellationToken.None)).Items);
        var resource = repositoryContext.Repository.GetResource(resourceKey);
        Assert.NotNull(resource);
        Assert.NotEmpty(repositoryContext.Repository.GetInstrumentSummaries(resource.ResourceKey));
        Assert.Single((await repositoryContext.Repository.GetTracesAsync(new GetTracesRequest { ResourceKeys = [resourceKey], Count = 100, Filters = [], StartIndex = 0 }, cancellationToken: CancellationToken.None)).PagedResult.Items);

        async Task AddLog()
        {
            var addContext = new AddContext();
            await repositoryContext.Repository.AsWriter().AddLogsAsync(addContext, new RepeatedField<ResourceLogs>()
            {
                new ResourceLogs
                {
                    Resource = CreateResource(name: "resource", instanceId: "resource"),
                    ScopeLogs =
                    {
                        new ScopeLogs
                        {
                            Scope = CreateScope("TestLogger"),
                            LogRecords =
                            {
                                CreateLogRecord(time: DateTime.Now, message: "1", severity: SeverityNumber.Error),
                            }
                        }
                    }
                }
            });
        }

        async Task AddMetric()
        {
            var addContext = new AddContext();
            await repositoryContext.Repository.AsWriter().AddMetricsAsync(addContext, new RepeatedField<ResourceMetrics>()
            {
                new ResourceMetrics
                {
                    Resource = CreateResource("resource", instanceId: "resource"),
                    ScopeMetrics =
                    {
                        new ScopeMetrics
                        {
                            Scope = CreateScope(name: "test-meter"),
                            Metrics =
                            {
                                CreateSumMetric(metricName: "test", startTime: DateTime.Now.AddMinutes(1)),
                                CreateSumMetric(metricName: "test", startTime: DateTime.Now.AddMinutes(2)),
                                CreateSumMetric(metricName: "test2", startTime: DateTime.Now.AddMinutes(1)),
                            }
                        },
                        new ScopeMetrics
                        {
                            Scope = CreateScope(name: "test-meter2"),
                            Metrics =
                            {
                                CreateSumMetric(metricName: "test", startTime: DateTime.Now.AddMinutes(1)),
                                CreateHistogramMetric(metricName: "test2", startTime: DateTime.Now.AddMinutes(1))
                            }
                        }
                    }
                }
            });
        }

        async Task AddTrace()
        {
            var addContext = new AddContext();
            await repositoryContext.Repository.AsWriter().AddTracesAsync(addContext, new RepeatedField<ResourceSpans>()
            {
                new ResourceSpans
                {
                    Resource = CreateResource("resource", instanceId: "resource"),
                    ScopeSpans =
                    {
                        new ScopeSpans
                        {
                            Scope = CreateScope(),
                            Spans =
                            {
                                CreateSpan(traceId: "1", spanId: "1-1", startTime: DateTime.Now.AddMinutes(1), endTime: DateTime.Now.AddMinutes(10)),
                                CreateSpan(traceId: "1", spanId: "1-2", startTime: DateTime.Now.AddMinutes(5), endTime: DateTime.Now.AddMinutes(10), parentSpanId: "1-1")
                            }
                        }
                    }
                }
            });
        }
    }

    [Fact]
    public void Subscription_MultipleDisposes_UnsubscribeOnce()
    {
        // Arrange
        var unsubscribeCallCount = 0;

        var subscription = new Subscription(
            name: "Test",
            resourceKey: null,
            subscriptionType: SubscriptionType.Read,
            callback: () => Task.CompletedTask,
            unsubscribe: () => unsubscribeCallCount++,
            executionContext: null,
            logger: NullLogger.Instance,
            minExecuteInterval: TimeSpan.FromMilliseconds(100));

        // Act
        subscription.Dispose();
        subscription.Dispose();

        // Assert
        Assert.Equal(1, unsubscribeCallCount);
    }

    [Fact]
    public async Task Subscription_ExecuteAfterDispose_LogWithNoExecute()
    {
        // Arrange
        var tcs = new TaskCompletionSource<WriteContext>(TaskCreationOptions.RunContinuationsAsynchronously);
        var testSink = new TestSink();
        testSink.MessageLogged += (write) =>
        {
            if (write.Message == "Callback 'Test' has been disposed.")
            {
                tcs.TrySetResult(write);
            }
        };
        var factory = LoggerFactory.Create(b =>
        {
            b.AddProvider(new TestLoggerProvider(testSink));
            b.SetMinimumLevel(LogLevel.Trace);
        });

        var subscription = new Subscription(
            name: "Test",
            resourceKey: null,
            subscriptionType: SubscriptionType.Read,
            callback: () => Task.CompletedTask,
            unsubscribe: () => { },
            executionContext: null,
            logger: factory.CreateLogger("Test"),
            minExecuteInterval: TimeSpan.FromMilliseconds(100));

        subscription.Dispose();

        // Act
        subscription.Execute();

        // Assert
        await tcs.Task.DefaultTimeout();
    }

    [Fact]
    public async Task ClearSelectedSignals_ClearsSelectedDataTypes_ForSpecificResources()
    {
        // Arrange
        using var repositoryContext = await CreateRepositoryAsync();

        await AddTestData(repositoryContext.Repository, "resource1", "123");
        await AddTestData(repositoryContext.Repository, "resource2", "456");

        // Verify unviewed error logs exist before clearing
        var unviewedBefore = repositoryContext.Repository.GetResourceUnviewedErrorLogsCount();
        Assert.True(unviewedBefore.TryGetValue(new ResourceKey("resource1", "123"), out var errorCount1));
        Assert.Equal(1, errorCount1);
        Assert.True(unviewedBefore.TryGetValue(new ResourceKey("resource2", "456"), out var errorCount2));
        Assert.Equal(1, errorCount2);

        // Act - Clear only structured logs for resource1
        var selectedResources = new Dictionary<string, HashSet<AspireDataType>>
        {
            ["resource1-123"] = [AspireDataType.StructuredLogs]
        };
        await repositoryContext.Repository.AsWriter().ClearSelectedSignalsAsync(selectedResources);

        // Assert - resource1 unviewed error logs cleared
        var unviewedAfter = repositoryContext.Repository.GetResourceUnviewedErrorLogsCount();
        Assert.False(unviewedAfter.TryGetValue(new ResourceKey("resource1", "123"), out _));
        Assert.True(unviewedAfter.TryGetValue(new ResourceKey("resource2", "456"), out errorCount2));
        Assert.Equal(1, errorCount2);

        // Assert - resource1 logs cleared, but traces and metrics remain
        var logs = await repositoryContext.Repository.GetLogsAsync(new GetLogsContext { ResourceKeys = [], StartIndex = 0, Count = 10, Filters = [] }, cancellationToken: CancellationToken.None);
        Assert.Single(logs.Items);
        Assert.Equal("log-resource2-456", logs.Items[0].Message);

        var traces = await repositoryContext.Repository.GetTracesAsync(new GetTracesRequest { ResourceKeys = [], StartIndex = 0, Count = 10, Filters = [] }, cancellationToken: CancellationToken.None);
        Assert.Equal(2, traces.PagedResult.TotalItemCount);

        var resource1Metrics = repositoryContext.Repository.GetInstrumentSummaries(new ResourceKey("resource1", "123"));
        Assert.Single(resource1Metrics);

        // Assert - resource2 data is unaffected
        var resource2Key = new ResourceKey("resource2", "456");
        var resource2Logs = await repositoryContext.Repository.GetLogsAsync(new GetLogsContext { ResourceKeys = [resource2Key], StartIndex = 0, Count = 10, Filters = [] }, cancellationToken: CancellationToken.None);
        Assert.Single(resource2Logs.Items);
        Assert.Equal("log-resource2-456", resource2Logs.Items[0].Message);

        var resource2Traces = await repositoryContext.Repository.GetTracesAsync(new GetTracesRequest { ResourceKeys = [resource2Key], StartIndex = 0, Count = 10, Filters = [] }, cancellationToken: CancellationToken.None);
        Assert.Single(resource2Traces.PagedResult.Items);

        var resource2Metrics = repositoryContext.Repository.GetInstrumentSummaries(new ResourceKey("resource2", "456"));
        Assert.Single(resource2Metrics);
    }

    [Fact]
    public async Task ClearSelectedSignals_OtherResourcesRemainUnaffected()
    {
        // Arrange
        using var repositoryContext = await CreateRepositoryAsync();

        await AddTestData(repositoryContext.Repository, "resource1", "111");
        await AddTestData(repositoryContext.Repository, "resource2", "222");
        await AddTestData(repositoryContext.Repository, "resource3", "333");

        // Act - Clear all data types for resource2 only
        var selectedResources = new Dictionary<string, HashSet<AspireDataType>>
        {
            ["resource2-222"] = [AspireDataType.StructuredLogs, AspireDataType.Traces, AspireDataType.Metrics, AspireDataType.Resource]
        };
        await repositoryContext.Repository.AsWriter().ClearSelectedSignalsAsync(selectedResources);

        // Assert - resource1 and resource3 data is unaffected
        var logs = await repositoryContext.Repository.GetLogsAsync(new GetLogsContext { ResourceKeys = [], StartIndex = 0, Count = 10, Filters = [] }, cancellationToken: CancellationToken.None);
        Assert.Equal(2, logs.TotalItemCount);
        Assert.Contains(logs.Items, l => l.Message == "log-resource1-111");
        Assert.Contains(logs.Items, l => l.Message == "log-resource3-333");
        Assert.DoesNotContain(logs.Items, l => l.Message == "log-resource2-222");

        var traces = await repositoryContext.Repository.GetTracesAsync(new GetTracesRequest { ResourceKeys = [], StartIndex = 0, Count = 10, Filters = [] }, cancellationToken: CancellationToken.None);
        Assert.Equal(2, traces.PagedResult.TotalItemCount);

        var resource1Metrics = repositoryContext.Repository.GetInstrumentSummaries(new ResourceKey("resource1", "111"));
        Assert.Single(resource1Metrics);

        var resource3Metrics = repositoryContext.Repository.GetInstrumentSummaries(new ResourceKey("resource3", "333"));
        Assert.Single(resource3Metrics);

        // Assert - resource2 is removed from the repository since all data types were cleared
        var resource2 = repositoryContext.Repository.GetResource(new ResourceKey("resource2", "222"));
        Assert.Null(resource2);
    }

    [Fact]
    public async Task ClearSelectedSignals_ResourceRemovedWhenAllDataTypesCleared()
    {
        // Arrange
        using var repositoryContext = await CreateRepositoryAsync();

        await AddTestData(repositoryContext.Repository, "resource1", "123");

        // Verify resource exists before clearing
        var resourceBefore = repositoryContext.Repository.GetResource(new ResourceKey("resource1", "123"));
        Assert.NotNull(resourceBefore);

        // Act - Clear all data types for resource1
        var selectedResources = new Dictionary<string, HashSet<AspireDataType>>
        {
            ["resource1-123"] = [AspireDataType.StructuredLogs, AspireDataType.Traces, AspireDataType.Metrics, AspireDataType.Resource]
        };
        await repositoryContext.Repository.AsWriter().ClearSelectedSignalsAsync(selectedResources);

        // Assert - Resource is removed from the repository
        var resourceAfter = repositoryContext.Repository.GetResource(new ResourceKey("resource1", "123"));
        Assert.Null(resourceAfter);

        // Assert - All telemetry data is cleared
        var logs = await repositoryContext.Repository.GetLogsAsync(new GetLogsContext { ResourceKeys = [], StartIndex = 0, Count = 10, Filters = [] }, cancellationToken: CancellationToken.None);
        Assert.Empty(logs.Items);

        var traces = await repositoryContext.Repository.GetTracesAsync(new GetTracesRequest { ResourceKeys = [], StartIndex = 0, Count = 10, Filters = [] }, cancellationToken: CancellationToken.None);
        Assert.Empty(traces.PagedResult.Items);

        // Assert - Resources list is empty
        var resources = repositoryContext.Repository.GetResources();
        Assert.Empty(resources);
    }

    [Fact]
    public async Task ClearSelectedSignals_PartialClear_ResourceNotRemoved()
    {
        // Arrange
        using var repositoryContext = await CreateRepositoryAsync();

        await AddTestData(repositoryContext.Repository, "resource1", "123");

        // Act - Clear only logs and traces for resource1 (not metrics)
        var selectedResources = new Dictionary<string, HashSet<AspireDataType>>
        {
            ["resource1-123"] = [AspireDataType.StructuredLogs, AspireDataType.Traces]
        };
        await repositoryContext.Repository.AsWriter().ClearSelectedSignalsAsync(selectedResources);

        // Assert - Resource still exists because not all data types were cleared
        var resourceAfter = repositoryContext.Repository.GetResource(new ResourceKey("resource1", "123"));
        Assert.NotNull(resourceAfter);

        // Assert - Logs and traces are cleared, but metrics remain
        var logs = await repositoryContext.Repository.GetLogsAsync(new GetLogsContext { ResourceKeys = [], StartIndex = 0, Count = 10, Filters = [] }, cancellationToken: CancellationToken.None);
        Assert.Empty(logs.Items);

        var traces = await repositoryContext.Repository.GetTracesAsync(new GetTracesRequest { ResourceKeys = [], StartIndex = 0, Count = 10, Filters = [] }, cancellationToken: CancellationToken.None);
        Assert.Empty(traces.PagedResult.Items);

        var metrics = repositoryContext.Repository.GetInstrumentSummaries(new ResourceKey("resource1", "123"));
        Assert.Single(metrics);
    }

    #region Watcher Tests

    [Fact]
    public async Task WatchSpansAsync_ReturnsExistingSpans_ThenNewSpans()
    {
        // Arrange
        using var repositoryContext = await CreateRepositoryAsync();

        // Add initial span
        await repositoryContext.Repository.AsWriter().AddTracesAsync(new AddContext(), new RepeatedField<ResourceSpans>
        {
            new ResourceSpans
            {
                Resource = CreateResource(name: "service1", instanceId: "inst1"),
                ScopeSpans =
                {
                    new ScopeSpans
                    {
                        Scope = CreateScope(),
                        Spans =
                        {
                            CreateSpan(traceId: "trace1", spanId: "span1", startTime: s_testTime, endTime: s_testTime.AddMinutes(1))
                        }
                    }
                }
            }
        });

        using var cts = AsyncTestHelpers.CreateDefaultTimeoutTokenSource(TestConstants.LongTimeoutDuration);
        var receivedSpans = new List<OtlpSpan>();
        var firstSpanReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // Act
        var watchTask = Task.Run(async () =>
        {
            await foreach (var span in repositoryContext.Repository.WatchSpansAsync(new WatchSpansRequest { ResourceKeys = [], Filters = [] }, cts.Token).ReadAllAsync(cts.Token))
            {
                receivedSpans.Add(span);
                if (receivedSpans.Count == 1)
                {
                    firstSpanReceived.TrySetResult();
                }
                if (receivedSpans.Count >= 2)
                {
                    break;
                }
            }
        });
        await using var watchCleanup = StopWatchOnDispose(cts, watchTask);

        // Wait for initial span to be received
        await WaitForWatchSignalAsync(firstSpanReceived.Task, watchTask);

        // Add another span while watching
        await repositoryContext.Repository.AsWriter().AddTracesAsync(new AddContext(), new RepeatedField<ResourceSpans>
        {
            new ResourceSpans
            {
                Resource = CreateResource(name: "service1", instanceId: "inst1"),
                ScopeSpans =
                {
                    new ScopeSpans
                    {
                        Scope = CreateScope(),
                        Spans =
                        {
                            CreateSpan(traceId: "trace2", spanId: "span2", startTime: s_testTime.AddMinutes(2), endTime: s_testTime.AddMinutes(3))
                        }
                    }
                }
            }
        });

        // Wait for task to complete
        await watchTask.DefaultTimeout();

        // Assert
        Assert.Equal(2, receivedSpans.Count);
        // SpanId is stored as UTF-8 bytes that get hex-encoded when read back
        Assert.Contains("span1", receivedSpans[0].Name);
        Assert.Contains("span2", receivedSpans[1].Name);
    }

    [Fact]
    public async Task WatchSpansAsync_CanBeCancelled()
    {
        // Arrange
        using var repositoryContext = await CreateRepositoryAsync();
        using var cts = new CancellationTokenSource();
        var watchStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // Act
        var watchTask = Task.Run(async () =>
        {
            var count = 0;
            watchStarted.TrySetResult();
            try
            {
                await foreach (var span in repositoryContext.Repository.WatchSpansAsync(new WatchSpansRequest { ResourceKeys = [], Filters = [] }, cts.Token).ReadAllAsync(cts.Token))
                {
                    count++;
                }
            }
            catch (OperationCanceledException)
            {
                // Expected when cancelled
            }
            return count;
        });

        // Wait for watcher to start
        await watchStarted.Task.DefaultTimeout();

        // Cancel the watch
        cts.Cancel();

        // Assert - task should complete
        await watchTask;
        Assert.True(watchTask.IsCompleted);
    }

    [Fact]
    public async Task WatchLogsAsync_ReturnsExistingLogs_ThenNewLogs()
    {
        // Arrange
        using var repositoryContext = await CreateRepositoryAsync();

        // Add initial log
        await repositoryContext.Repository.AsWriter().AddLogsAsync(new AddContext(), new RepeatedField<ResourceLogs>
        {
            new ResourceLogs
            {
                Resource = CreateResource(name: "service1", instanceId: "inst1"),
                ScopeLogs =
                {
                    new ScopeLogs
                    {
                        Scope = CreateScope("TestLogger"),
                        LogRecords =
                        {
                            CreateLogRecord(time: s_testTime, message: "log1", severity: SeverityNumber.Info)
                        }
                    }
                }
            }
        });

        using var cts = AsyncTestHelpers.CreateDefaultTimeoutTokenSource(TestConstants.LongTimeoutDuration);
        var receivedLogs = new List<OtlpLogEntry>();
        var firstLogReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // Act
        var watchTask = Task.Run(async () =>
        {
            await foreach (var log in repositoryContext.Repository.WatchLogsAsync(new WatchLogsRequest { ResourceKeys = [], Filters = [] }, cts.Token).ReadAllAsync(cts.Token))
            {
                receivedLogs.Add(log);
                if (receivedLogs.Count == 1)
                {
                    firstLogReceived.TrySetResult();
                }
                if (receivedLogs.Count >= 2)
                {
                    break;
                }
            }
        });
        await using var watchCleanup = StopWatchOnDispose(cts, watchTask);

        // Wait for initial log to be received
        await WaitForWatchSignalAsync(firstLogReceived.Task, watchTask);

        // Add another log while watching
        await repositoryContext.Repository.AsWriter().AddLogsAsync(new AddContext(), new RepeatedField<ResourceLogs>
        {
            new ResourceLogs
            {
                Resource = CreateResource(name: "service1", instanceId: "inst1"),
                ScopeLogs =
                {
                    new ScopeLogs
                    {
                        Scope = CreateScope("TestLogger"),
                        LogRecords =
                        {
                            CreateLogRecord(time: s_testTime.AddMinutes(1), message: "log2", severity: SeverityNumber.Info)
                        }
                    }
                }
            }
        });

        // Wait for task to complete
        await watchTask.DefaultTimeout();

        // Assert
        Assert.Equal(2, receivedLogs.Count);
        Assert.Equal("log1", receivedLogs[0].Message);
        Assert.Equal("log2", receivedLogs[1].Message);
    }

    [Fact]
    public async Task WatchLogsAsync_CanBeCancelled()
    {
        // Arrange
        using var repositoryContext = await CreateRepositoryAsync();
        using var cts = new CancellationTokenSource();
        var watchStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // Act
        var watchTask = Task.Run(async () =>
        {
            var count = 0;
            watchStarted.TrySetResult();
            try
            {
                await foreach (var log in repositoryContext.Repository.WatchLogsAsync(new WatchLogsRequest { ResourceKeys = [], Filters = [] }, cts.Token).ReadAllAsync(cts.Token))
                {
                    count++;
                }
            }
            catch (OperationCanceledException)
            {
                // Expected when cancelled
            }
            return count;
        });

        // Wait for watcher to start
        await watchStarted.Task.DefaultTimeout();

        // Cancel the watch
        cts.Cancel();

        // Assert - task should complete
        await watchTask;
        Assert.True(watchTask.IsCompleted);
    }

    [Fact]
    public async Task WatchSpansAsync_ReturnsExistingSpans_OrderedByStartTime()
    {
        // Arrange
        using var repositoryContext = await CreateRepositoryAsync();

        // Add spans with non-chronological start times across different traces
        await repositoryContext.Repository.AsWriter().AddTracesAsync(new AddContext(), new RepeatedField<ResourceSpans>
        {
            new ResourceSpans
            {
                Resource = CreateResource(name: "service1", instanceId: "inst1"),
                ScopeSpans =
                {
                    new ScopeSpans
                    {
                        Scope = CreateScope(),
                        Spans =
                        {
                            // Span with latest start time added first
                            CreateSpan(traceId: "trace1", spanId: "span-late", startTime: s_testTime.AddMinutes(10), endTime: s_testTime.AddMinutes(11))
                        }
                    }
                }
            },
            new ResourceSpans
            {
                Resource = CreateResource(name: "service1", instanceId: "inst1"),
                ScopeSpans =
                {
                    new ScopeSpans
                    {
                        Scope = CreateScope(),
                        Spans =
                        {
                            // Span with earliest start time added second
                            CreateSpan(traceId: "trace2", spanId: "span-early", startTime: s_testTime.AddMinutes(1), endTime: s_testTime.AddMinutes(2))
                        }
                    }
                }
            },
            new ResourceSpans
            {
                Resource = CreateResource(name: "service1", instanceId: "inst1"),
                ScopeSpans =
                {
                    new ScopeSpans
                    {
                        Scope = CreateScope(),
                        Spans =
                        {
                            // Span with middle start time added last
                            CreateSpan(traceId: "trace3", spanId: "span-mid", startTime: s_testTime.AddMinutes(5), endTime: s_testTime.AddMinutes(6))
                        }
                    }
                }
            }
        });

        const int expectedSpans = 3;

        using var cts = AsyncTestHelpers.CreateDefaultTimeoutTokenSource();
        using var doneCts = new CancellationTokenSource();
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token, doneCts.Token);
        var receivedSpans = new List<OtlpSpan>();

        // Act
        try
        {
            await foreach (var span in repositoryContext.Repository.WatchSpansAsync(new WatchSpansRequest { ResourceKeys = [], Filters = [] }, linkedCts.Token).ReadAllAsync(linkedCts.Token))
            {
                receivedSpans.Add(span);
                if (receivedSpans.Count == expectedSpans)
                {
                    doneCts.Cancel();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected when all spans received
        }

        // Assert - spans should be ordered by start time regardless of insertion order
        Assert.Equal(expectedSpans, receivedSpans.Count);
        Assert.Equal("Test span. Id: span-early", receivedSpans[0].Name);
        Assert.Equal("Test span. Id: span-mid", receivedSpans[1].Name);
        Assert.Equal("Test span. Id: span-late", receivedSpans[2].Name);
    }

    [Fact]
    public async Task WatchSpansAsync_ReturnsExistingSpans_OrderedByStartTime_AcrossTracesWithOverlappingTimes()
    {
        // Arrange
        using var repositoryContext = await CreateRepositoryAsync();

        // Add two traces with multiple spans that overlap in time.
        // Trace1 starts earlier but has a span that is later than Trace2's spans.
        // Without explicit sorting, iterating trace-by-trace would yield:
        //   T=1 (trace1), T=8 (trace1), then T=3 (trace2), T=5 (trace2)
        // Correct chronological order is: T=1, T=3, T=5, T=8
        await repositoryContext.Repository.AsWriter().AddTracesAsync(new AddContext(), new RepeatedField<ResourceSpans>
        {
            new ResourceSpans
            {
                Resource = CreateResource(name: "service1", instanceId: "inst1"),
                ScopeSpans =
                {
                    new ScopeSpans
                    {
                        Scope = CreateScope(),
                        Spans =
                        {
                            CreateSpan(traceId: "trace1", spanId: "span-t1-early", startTime: s_testTime.AddMinutes(1), endTime: s_testTime.AddMinutes(2)),
                            CreateSpan(traceId: "trace1", spanId: "span-t1-late", startTime: s_testTime.AddMinutes(8), endTime: s_testTime.AddMinutes(9), parentSpanId: "span-t1-early")
                        }
                    }
                }
            },
            new ResourceSpans
            {
                Resource = CreateResource(name: "service1", instanceId: "inst1"),
                ScopeSpans =
                {
                    new ScopeSpans
                    {
                        Scope = CreateScope(),
                        Spans =
                        {
                            CreateSpan(traceId: "trace2", spanId: "span-t2-mid1", startTime: s_testTime.AddMinutes(3), endTime: s_testTime.AddMinutes(4)),
                            CreateSpan(traceId: "trace2", spanId: "span-t2-mid2", startTime: s_testTime.AddMinutes(5), endTime: s_testTime.AddMinutes(6), parentSpanId: "span-t2-mid1")
                        }
                    }
                }
            }
        });

        const int expectedSpans = 4;

        using var cts = AsyncTestHelpers.CreateDefaultTimeoutTokenSource();
        using var doneCts = new CancellationTokenSource();
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token, doneCts.Token);
        var receivedSpans = new List<OtlpSpan>();

        // Act
        try
        {
            await foreach (var span in repositoryContext.Repository.WatchSpansAsync(new WatchSpansRequest { ResourceKeys = [], Filters = [] }, linkedCts.Token).ReadAllAsync(linkedCts.Token))
            {
                receivedSpans.Add(span);
                if (receivedSpans.Count == expectedSpans)
                {
                    doneCts.Cancel();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected when all spans received
        }

        // Assert - spans should be globally ordered by start time, not grouped by trace
        Assert.Collection(receivedSpans,
            span => Assert.Equal("Test span. Id: span-t1-early", span.Name),
            span => Assert.Equal("Test span. Id: span-t2-mid1", span.Name),
            span => Assert.Equal("Test span. Id: span-t2-mid2", span.Name),
            span => Assert.Equal("Test span. Id: span-t1-late", span.Name));
    }

    [Fact]
    public async Task WatchSpansAsync_FiltersById_WhenResourceKeyProvided()
    {
        // Arrange
        using var repositoryContext = await CreateRepositoryAsync();

        // Add spans for two different resources
        await repositoryContext.Repository.AsWriter().AddTracesAsync(new AddContext(), new RepeatedField<ResourceSpans>
        {
            new ResourceSpans
            {
                Resource = CreateResource(name: "service1", instanceId: "inst1"),
                ScopeSpans =
                {
                    new ScopeSpans
                    {
                        Scope = CreateScope(),
                        Spans =
                        {
                            CreateSpan(traceId: "trace1", spanId: "span1", startTime: s_testTime, endTime: s_testTime.AddMinutes(1))
                        }
                    }
                }
            },
            new ResourceSpans
            {
                Resource = CreateResource(name: "service2", instanceId: "inst2"),
                ScopeSpans =
                {
                    new ScopeSpans
                    {
                        Scope = CreateScope(),
                        Spans =
                        {
                            CreateSpan(traceId: "trace2", spanId: "span2", startTime: s_testTime.AddMinutes(2), endTime: s_testTime.AddMinutes(3))
                        }
                    }
                }
            }
        });

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var receivedSpans = new List<OtlpSpan>();

        // Act - Watch only service1
        try
        {
            await foreach (var span in repositoryContext.Repository.WatchSpansAsync(new WatchSpansRequest { ResourceKeys = [new ResourceKey("service1", "inst1")], Filters = [] }, cts.Token).ReadAllAsync(cts.Token))
            {
                receivedSpans.Add(span);
            }
        }
        catch (OperationCanceledException)
        {
            // Expected
        }

        // Assert - should only receive span from service1
        Assert.Single(receivedSpans);
        Assert.Contains("span1", receivedSpans[0].Name);
    }

    [Fact]
    public async Task GetTraces_MultipleResourceKeys_ReturnsMatchingTracesOnly()
    {
        using var repositoryContext = await CreateRepositoryAsync();

        await AddTestData(repositoryContext.Repository, "resource1", "inst1");
        await AddTestData(repositoryContext.Repository, "resource2", "inst2");
        await AddTestData(repositoryContext.Repository, "resource3", "inst3");

        var key1 = new ResourceKey("resource1", "inst1");
        var key2 = new ResourceKey("resource2", "inst2");

        // Act - query with two resource keys
        var traces = await repositoryContext.Repository.GetTracesAsync(new GetTracesRequest { ResourceKeys = [key1, key2], StartIndex = 0, Count = 10, Filters = [] }, cancellationToken: CancellationToken.None);

        // Assert - should return traces from both resource1 and resource2, but not resource3
        Assert.Collection(traces.PagedResult.Items,
            t => AssertId("resource1-inst1", t.TraceId),
            t => AssertId("resource2-inst2", t.TraceId));
    }

    [Fact]
    public async Task GetSpans_MultipleResourceKeys_ReturnsMatchingSpansOnly()
    {
        using var repositoryContext = await CreateRepositoryAsync();

        await AddTestData(repositoryContext.Repository, "service1", "inst1");
        await AddTestData(repositoryContext.Repository, "service2", "inst2");
        await AddTestData(repositoryContext.Repository, "service3", "inst3");

        // Act - query spans for service1 and service2 only
        var result = await repositoryContext.Repository.GetSpansAsync(new GetSpansRequest
        {
            ResourceKeys = [new ResourceKey("service1", "inst1"), new ResourceKey("service2", "inst2")],
            StartIndex = 0,
            Count = 10,
            Filters = []
        }, cancellationToken: CancellationToken.None);

        // Assert - should return spans from service1 and service2, not service3
        Assert.Collection(result.PagedResult.Items,
            s => Assert.Equal("Test span. Id: service1-inst1-1", s.Name),
            s => Assert.Equal("Test span. Id: service2-inst2-1", s.Name));
    }

    [Fact]
    public async Task WatchSpansAsync_MultipleResourceKeys_FiltersCorrectly()
    {
        using var repositoryContext = await CreateRepositoryAsync();

        await AddTestData(repositoryContext.Repository, "service1", "inst1");
        await AddTestData(repositoryContext.Repository, "service2", "inst2");
        await AddTestData(repositoryContext.Repository, "service3", "inst3");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var receivedSpans = new List<OtlpSpan>();

        // Act - Watch service1 and service2 (not service3)
        try
        {
            await foreach (var span in repositoryContext.Repository.WatchSpansAsync(new WatchSpansRequest { ResourceKeys = [new ResourceKey("service1", "inst1"), new ResourceKey("service2", "inst2")], Filters = [] }, cts.Token).ReadAllAsync(cts.Token))
            {
                receivedSpans.Add(span);
            }
        }
        catch (OperationCanceledException)
        {
            // Expected
        }

        // Assert - should receive spans from service1 and service2, not service3
        Assert.Collection(receivedSpans,
            s => Assert.Equal("Test span. Id: service1-inst1-1", s.Name),
            s => Assert.Equal("Test span. Id: service2-inst2-1", s.Name));
    }

    [Fact]
    public async Task WatchLogsAsync_MultipleResourceKeys_FiltersCorrectly()
    {
        using var repositoryContext = await CreateRepositoryAsync();

        await AddTestData(repositoryContext.Repository, "service1", "inst1");
        await AddTestData(repositoryContext.Repository, "service2", "inst2");
        await AddTestData(repositoryContext.Repository, "service3", "inst3");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var receivedLogs = new List<OtlpLogEntry>();

        // Act - Watch service1 and service2 (not service3)
        try
        {
            await foreach (var log in repositoryContext.Repository.WatchLogsAsync(new WatchLogsRequest { ResourceKeys = [new ResourceKey("service1", "inst1"), new ResourceKey("service2", "inst2")], Filters = [] }, cts.Token).ReadAllAsync(cts.Token))
            {
                receivedLogs.Add(log);
            }
        }
        catch (OperationCanceledException)
        {
            // Expected
        }

        // Assert - should receive logs from service1 and service2, not service3
        Assert.Collection(receivedLogs,
            l => Assert.Equal("log-service2-inst2", l.Message),
            l => Assert.Equal("log-service1-inst1", l.Message));
    }

    [Fact]
    public async Task WatchLogsAsync_FiltersAppliedWhenPushing()
    {
        // Arrange
        using var repositoryContext = await CreateRepositoryAsync();

        // Create a filter that matches only logs containing "match"
        var filters = new List<TelemetryFilter>
        {
            new FieldTelemetryFilter
            {
                Field = nameof(OtlpLogEntry.Message),
                Value = "match",
                Condition = FilterCondition.Contains
            }
        };

        // Add an initial matching log so we know when watcher is ready
        await repositoryContext.Repository.AsWriter().AddLogsAsync(new AddContext(), new RepeatedField<ResourceLogs>
        {
            new ResourceLogs
            {
                Resource = CreateResource(name: "service1", instanceId: "inst1"),
                ScopeLogs =
                {
                    new ScopeLogs
                    {
                        Scope = CreateScope("TestLogger"),
                        LogRecords =
                        {
                            CreateLogRecord(time: s_testTime, message: "initial match log", severity: SeverityNumber.Info)
                        }
                    }
                }
            }
        });

        using var cts = AsyncTestHelpers.CreateDefaultTimeoutTokenSource(TestConstants.LongTimeoutDuration);
        var receivedLogs = new List<OtlpLogEntry>();
        var firstLogReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // Start watching with filter
        var watchTask = Task.Run(async () =>
        {
            await foreach (var log in repositoryContext.Repository.WatchLogsAsync(new WatchLogsRequest { ResourceKeys = [], Filters = filters }, cts.Token).ReadAllAsync(cts.Token))
            {
                receivedLogs.Add(log);
                if (receivedLogs.Count == 1)
                {
                    firstLogReceived.TrySetResult();
                }
                // Stop after receiving 2 logs (initial + pushed matching log)
                if (receivedLogs.Count >= 2)
                {
                    break;
                }
            }
        });
        await using var watchCleanup = StopWatchOnDispose(cts, watchTask);

        // Wait for initial log to be received (proves watcher is registered)
        await WaitForWatchSignalAsync(firstLogReceived.Task, watchTask);

        // Add more logs - one matches filter, one doesn't
        await repositoryContext.Repository.AsWriter().AddLogsAsync(new AddContext(), new RepeatedField<ResourceLogs>
        {
            new ResourceLogs
            {
                Resource = CreateResource(name: "service1", instanceId: "inst1"),
                ScopeLogs =
                {
                    new ScopeLogs
                    {
                        Scope = CreateScope("TestLogger"),
                        LogRecords =
                        {
                            CreateLogRecord(time: s_testTime.AddSeconds(1), message: "this should match filter", severity: SeverityNumber.Info),
                            CreateLogRecord(time: s_testTime.AddSeconds(2), message: "this should not pass", severity: SeverityNumber.Info)
                        }
                    }
                }
            }
        });

        // Wait for task to complete
        await watchTask.DefaultTimeout();

        // Assert - only the matching logs should be received (initial + pushed match)
        Assert.Equal(2, receivedLogs.Count);
        Assert.All(receivedLogs, l => Assert.Contains("match", l.Message));
    }

    [Fact]
    public async Task WatchLogsAsync_SeverityFilterApplied()
    {
        // Arrange
        using var repositoryContext = await CreateRepositoryAsync();

        // Create a filter for Error and above
        var filters = new List<TelemetryFilter>
        {
            new FieldTelemetryFilter
            {
                Field = nameof(OtlpLogEntry.Severity),
                Value = LogLevel.Error.ToString(),
                Condition = FilterCondition.GreaterThanOrEqual
            }
        };

        // Add an initial error log so we know when watcher is ready
        await repositoryContext.Repository.AsWriter().AddLogsAsync(new AddContext(), new RepeatedField<ResourceLogs>
        {
            new ResourceLogs
            {
                Resource = CreateResource(name: "service1", instanceId: "inst1"),
                ScopeLogs =
                {
                    new ScopeLogs
                    {
                        Scope = CreateScope("TestLogger"),
                        LogRecords =
                        {
                            CreateLogRecord(time: s_testTime, message: "initial error", severity: SeverityNumber.Error)
                        }
                    }
                }
            }
        });

        using var cts = AsyncTestHelpers.CreateDefaultTimeoutTokenSource(TestConstants.LongTimeoutDuration);
        var receivedLogs = new List<OtlpLogEntry>();
        var firstLogReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // Start watching with severity filter
        var watchTask = Task.Run(async () =>
        {
            await foreach (var log in repositoryContext.Repository.WatchLogsAsync(new WatchLogsRequest { ResourceKeys = [], Filters = filters }, cts.Token).ReadAllAsync(cts.Token))
            {
                receivedLogs.Add(log);
                if (receivedLogs.Count == 1)
                {
                    firstLogReceived.TrySetResult();
                }
                // Stop after receiving 3 logs (initial + 2 pushed matching logs)
                if (receivedLogs.Count >= 3)
                {
                    break;
                }
            }
        });
        await using var watchCleanup = StopWatchOnDispose(cts, watchTask);

        // Wait for initial log to be received (proves watcher is registered)
        await WaitForWatchSignalAsync(firstLogReceived.Task, watchTask);

        // Add logs with different severity levels
        await repositoryContext.Repository.AsWriter().AddLogsAsync(new AddContext(), new RepeatedField<ResourceLogs>
        {
            new ResourceLogs
            {
                Resource = CreateResource(name: "service1", instanceId: "inst1"),
                ScopeLogs =
                {
                    new ScopeLogs
                    {
                        Scope = CreateScope("TestLogger"),
                        LogRecords =
                        {
                            CreateLogRecord(time: s_testTime.AddSeconds(1), message: "info log", severity: SeverityNumber.Info),
                            CreateLogRecord(time: s_testTime.AddSeconds(2), message: "error log", severity: SeverityNumber.Error),
                            CreateLogRecord(time: s_testTime.AddSeconds(3), message: "critical log", severity: SeverityNumber.Fatal)
                        }
                    }
                }
            }
        });

        // Wait for task to complete
        await watchTask.DefaultTimeout();

        // Assert - only Error and Critical logs should be received (initial + 2 pushed)
        Assert.Equal(3, receivedLogs.Count);
        Assert.Contains(receivedLogs, l => l.Message == "initial error");
        Assert.Contains(receivedLogs, l => l.Message == "error log");
        Assert.Contains(receivedLogs, l => l.Message == "critical log");
    }

    [Fact]
    public async Task WatchLogsAsync_TextFragmentsFilterApplied()
    {
        using var repositoryContext = await CreateRepositoryAsync();

        // Add initial logs — one matches text fragments, one doesn't
        await repositoryContext.Repository.AsWriter().AddLogsAsync(new AddContext(), new RepeatedField<ResourceLogs>
        {
            new ResourceLogs
            {
                Resource = CreateResource(name: "service1", instanceId: "inst1"),
                ScopeLogs =
                {
                    new ScopeLogs
                    {
                        Scope = CreateScope("TestLogger"),
                        LogRecords =
                        {
                            CreateLogRecord(time: s_testTime, message: "connection timeout error", severity: SeverityNumber.Error),
                            CreateLogRecord(time: s_testTime.AddSeconds(1), message: "request completed successfully", severity: SeverityNumber.Info)
                        }
                    }
                }
            }
        });

        using var cts = AsyncTestHelpers.CreateDefaultTimeoutTokenSource(TestConstants.LongTimeoutDuration);
        var receivedLogs = new List<OtlpLogEntry>();
        var firstLogReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // Watch with text fragments that should match "timeout" AND "error"
        var watchTask = Task.Run(async () =>
        {
            await foreach (var log in repositoryContext.Repository.WatchLogsAsync(new WatchLogsRequest
            {
                ResourceKeys = [],
                Filters = [],
                TextFragments = ["timeout", "error"]
            }, cts.Token).ReadAllAsync(cts.Token))
            {
                receivedLogs.Add(log);
                if (receivedLogs.Count == 1)
                {
                    firstLogReceived.TrySetResult();
                }
                if (receivedLogs.Count >= 2)
                {
                    break;
                }
            }
        });
        await using var watchCleanup = StopWatchOnDispose(cts, watchTask);

        // Wait for initial matching log to be received
        await WaitForWatchSignalAsync(firstLogReceived.Task, watchTask);

        // Add more logs — one matches both fragments, one matches only one
        await repositoryContext.Repository.AsWriter().AddLogsAsync(new AddContext(), new RepeatedField<ResourceLogs>
        {
            new ResourceLogs
            {
                Resource = CreateResource(name: "service1", instanceId: "inst1"),
                ScopeLogs =
                {
                    new ScopeLogs
                    {
                        Scope = CreateScope("TestLogger"),
                        LogRecords =
                        {
                            CreateLogRecord(time: s_testTime.AddSeconds(2), message: "timeout waiting for response", severity: SeverityNumber.Info),
                            CreateLogRecord(time: s_testTime.AddSeconds(3), message: "database timeout error occurred", severity: SeverityNumber.Error)
                        }
                    }
                }
            }
        });

        await watchTask.DefaultTimeout();

        // Assert — only logs containing BOTH "timeout" AND "error" should be received
        Assert.Equal(2, receivedLogs.Count);
        Assert.Equal("connection timeout error", receivedLogs[0].Message);
        Assert.Equal("database timeout error occurred", receivedLogs[1].Message);
    }

    [Fact]
    public async Task WatchLogsAsync_DisabledFiltersAreIgnored()
    {
        using var repositoryContext = await CreateRepositoryAsync();

        // Create two filters: one enabled (matches "match"), one disabled (excludes everything)
        var filters = new List<TelemetryFilter>
        {
            new FieldTelemetryFilter
            {
                Field = nameof(OtlpLogEntry.Message),
                Value = "match",
                Condition = FilterCondition.Contains,
                Enabled = true
            },
            new FieldTelemetryFilter
            {
                Field = nameof(OtlpLogEntry.Message),
                Value = "ZZZZZ_IMPOSSIBLE",
                Condition = FilterCondition.Contains,
                Enabled = false
            }
        };

        // Add a matching log
        await repositoryContext.Repository.AsWriter().AddLogsAsync(new AddContext(), new RepeatedField<ResourceLogs>
        {
            new ResourceLogs
            {
                Resource = CreateResource(name: "service1", instanceId: "inst1"),
                ScopeLogs =
                {
                    new ScopeLogs
                    {
                        Scope = CreateScope("TestLogger"),
                        LogRecords =
                        {
                            CreateLogRecord(time: s_testTime, message: "this should match", severity: SeverityNumber.Info),
                            CreateLogRecord(time: s_testTime.AddSeconds(1), message: "no keyword here", severity: SeverityNumber.Info)
                        }
                    }
                }
            }
        });

        using var cts = AsyncTestHelpers.CreateDefaultTimeoutTokenSource(TestConstants.LongTimeoutDuration);
        var receivedLogs = new List<OtlpLogEntry>();
        var firstLogReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var watchTask = Task.Run(async () =>
        {
            await foreach (var log in repositoryContext.Repository.WatchLogsAsync(new WatchLogsRequest { ResourceKeys = [], Filters = filters }, cts.Token).ReadAllAsync(cts.Token))
            {
                receivedLogs.Add(log);
                if (receivedLogs.Count == 1)
                {
                    firstLogReceived.TrySetResult();
                }
                if (receivedLogs.Count >= 2)
                {
                    break;
                }
            }
        });
        await using var watchCleanup = StopWatchOnDispose(cts, watchTask);

        await WaitForWatchSignalAsync(firstLogReceived.Task, watchTask);

        // Push a new matching log
        await repositoryContext.Repository.AsWriter().AddLogsAsync(new AddContext(), new RepeatedField<ResourceLogs>
        {
            new ResourceLogs
            {
                Resource = CreateResource(name: "service1", instanceId: "inst1"),
                ScopeLogs =
                {
                    new ScopeLogs
                    {
                        Scope = CreateScope("TestLogger"),
                        LogRecords =
                        {
                            CreateLogRecord(time: s_testTime.AddSeconds(2), message: "another match here", severity: SeverityNumber.Info),
                            CreateLogRecord(time: s_testTime.AddSeconds(3), message: "does not match enabled filter", severity: SeverityNumber.Info)
                        }
                    }
                }
            }
        });

        await watchTask.DefaultTimeout();

        // The disabled filter ("ZZZZZ_IMPOSSIBLE") should be ignored.
        // Only the enabled "match" filter applies.
        Assert.Equal(2, receivedLogs.Count);
        Assert.Equal("this should match", receivedLogs[0].Message);
        Assert.Equal("another match here", receivedLogs[1].Message);
    }

    [Fact]
    public async Task WatchSpansAsync_DisabledFiltersAreIgnored()
    {
        using var repositoryContext = await CreateRepositoryAsync();

        // Create two filters: one enabled (matches span name containing "span1"), one disabled
        var filters = new List<TelemetryFilter>
        {
            new FieldTelemetryFilter
            {
                Field = KnownTraceFields.NameField,
                Value = "span1",
                Condition = FilterCondition.Contains,
                Enabled = true
            },
            new FieldTelemetryFilter
            {
                Field = KnownTraceFields.NameField,
                Value = "ZZZZZ_IMPOSSIBLE",
                Condition = FilterCondition.Contains,
                Enabled = false
            }
        };

        // Add spans — one whose name contains "span1", one that doesn't
        await repositoryContext.Repository.AsWriter().AddTracesAsync(new AddContext(), new RepeatedField<ResourceSpans>
        {
            new ResourceSpans
            {
                Resource = CreateResource(name: "service1", instanceId: "inst1"),
                ScopeSpans =
                {
                    new ScopeSpans
                    {
                        Scope = CreateScope(),
                        Spans =
                        {
                            CreateSpan(traceId: "trace1", spanId: "span1", startTime: s_testTime, endTime: s_testTime.AddMinutes(1)),
                            CreateSpan(traceId: "trace1", spanId: "span2", startTime: s_testTime.AddMinutes(2), endTime: s_testTime.AddMinutes(3))
                        }
                    }
                }
            }
        });

        using var cts = AsyncTestHelpers.CreateDefaultTimeoutTokenSource(TestConstants.LongTimeoutDuration);
        var receivedSpans = new List<OtlpSpan>();
        var firstSpanReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var watchTask = Task.Run(async () =>
        {
            await foreach (var span in repositoryContext.Repository.WatchSpansAsync(new WatchSpansRequest { ResourceKeys = [], Filters = filters }, cts.Token).ReadAllAsync(cts.Token))
            {
                receivedSpans.Add(span);
                if (receivedSpans.Count == 1)
                {
                    firstSpanReceived.TrySetResult();
                }
                if (receivedSpans.Count >= 2)
                {
                    break;
                }
            }
        });
        await using var watchCleanup = StopWatchOnDispose(cts, watchTask);

        await WaitForWatchSignalAsync(firstSpanReceived.Task, watchTask);

        // Push a new span that matches the enabled filter
        await repositoryContext.Repository.AsWriter().AddTracesAsync(new AddContext(), new RepeatedField<ResourceSpans>
        {
            new ResourceSpans
            {
                Resource = CreateResource(name: "service1", instanceId: "inst1"),
                ScopeSpans =
                {
                    new ScopeSpans
                    {
                        Scope = CreateScope(),
                        Spans =
                        {
                            CreateSpan(traceId: "trace2", spanId: "span1b", startTime: s_testTime.AddMinutes(4), endTime: s_testTime.AddMinutes(5)),
                            CreateSpan(traceId: "trace2", spanId: "span3", startTime: s_testTime.AddMinutes(6), endTime: s_testTime.AddMinutes(7))
                        }
                    }
                }
            }
        });

        await watchTask.DefaultTimeout();

        // The disabled filter should be ignored — only the enabled "span1" name filter applies
        Assert.Equal(2, receivedSpans.Count);
        Assert.Contains("span1", receivedSpans[0].Name);
        Assert.Contains("span1b", receivedSpans[1].Name);
    }

    #endregion

    private static async Task AddTestData(ITelemetryRepository repository, string resourceName, string instanceId)
    {
        var compositeName = $"{resourceName}-{instanceId}";

        await repository.AsWriter().AddLogsAsync(new AddContext(), new RepeatedField<ResourceLogs>()
        {
            new ResourceLogs
            {
                Resource = CreateResource(name: resourceName, instanceId: instanceId),
                ScopeLogs =
                {
                    new ScopeLogs
                    {
                        Scope = CreateScope("TestLogger"),
                        LogRecords = { CreateLogRecord(time: s_testTime.AddMinutes(1), message: $"log-{compositeName}", severity: SeverityNumber.Error) }
                    }
                }
            }
        });

        await repository.AsWriter().AddTracesAsync(new AddContext(), new RepeatedField<ResourceSpans>()
        {
            new ResourceSpans
            {
                Resource = CreateResource(name: resourceName, instanceId: instanceId),
                ScopeSpans =
                {
                    new ScopeSpans
                    {
                        Scope = CreateScope(),
                        Spans =
                        {
                            CreateSpan(traceId: compositeName, spanId: $"{compositeName}-1", startTime: s_testTime.AddMinutes(1), endTime: s_testTime.AddMinutes(10))
                        }
                    }
                }
            }
        });

        await repository.AsWriter().AddMetricsAsync(new AddContext(), new RepeatedField<ResourceMetrics>()
        {
            new ResourceMetrics
            {
                Resource = CreateResource(name: resourceName, instanceId: instanceId),
                ScopeMetrics =
                {
                    new ScopeMetrics
                    {
                        Scope = CreateScope(name: "test-meter"),
                        Metrics =
                        {
                            CreateSumMetric(metricName: $"metric-{compositeName}", value: 1, startTime: s_testTime.AddMinutes(1))
                        }
                    }
                }
            }
        });
    }

    [Fact]
    public async Task ResourceKeys_MoreThanSqliteExpressionDepthLimit_ReturnsAllMatchingTelemetry()
    {
        // Arrange
        // A per-key predicate exceeds SQLite's expression depth limit of 1,000 with fewer keys than this.
        const int resourceCount = 1_100;
        using var repositoryContext = await CreateRepositoryAsync();
        var repository = repositoryContext.Repository;
        var cancellationToken = TestContext.Current.CancellationToken;
        var resourceLogs = new RepeatedField<ResourceLogs>();
        var resourceSpans = new RepeatedField<ResourceSpans>();
        for (var i = 0; i < resourceCount; i++)
        {
            var resource = CreateResource(name: $"service{i}", instanceId: "instance");
            resourceLogs.Add(new ResourceLogs
            {
                Resource = resource,
                ScopeLogs = { new ScopeLogs { Scope = CreateScope(), LogRecords = { CreateLogRecord(time: s_testTime.AddSeconds(i), message: $"log{i}", severity: SeverityNumber.Info) } } }
            });
            resourceSpans.Add(new ResourceSpans
            {
                Resource = resource,
                ScopeSpans = { new ScopeSpans { Scope = CreateScope(), Spans = { CreateSpan(traceId: $"trace{i}", spanId: $"span{i}", startTime: s_testTime.AddSeconds(i), endTime: s_testTime.AddSeconds(i + 1)) } } }
            });
        }
        await repository.AsWriter().AddLogsAsync(new AddContext(), resourceLogs);
        await repository.AsWriter().AddTracesAsync(new AddContext(), resourceSpans);
        var resourceKeys = repository.GetResources().Select(resource => resource.ResourceKey).ToList();
        Assert.Equal(resourceCount, resourceKeys.Count);

        // Act
        var logs = await repository.GetLogsAsync(new GetLogsContext { ResourceKeys = resourceKeys, StartIndex = 0, Count = 1, Filters = [] }, cancellationToken);
        var overviewLogs = await repository.GetOverviewLogsAsync(resourceKeys, recentCount: 1, errorsOnly: false, cancellationToken);
        var traceSummaries = await repository.GetTraceSummariesAsync(new GetTracesRequest { ResourceKeys = resourceKeys, StartIndex = 0, Count = 1, Filters = [] }, cancellationToken);
        var spans = await repository.GetSpansAsync(new GetSpansRequest { ResourceKeys = resourceKeys, StartIndex = 0, Count = 1, Filters = [] }, cancellationToken);

        // Assert
        Assert.Equal(resourceCount, logs.TotalItemCount);
        Assert.Equal(resourceCount, overviewLogs.TotalCount);
        Assert.Equal(resourceCount, traceSummaries.PagedResult.TotalItemCount);
        Assert.Equal(resourceCount, spans.PagedResult.TotalItemCount);
    }

    [Fact]
    public async Task WatchSpansAsync_SnapshotFailure_SurfacesWatchError()
    {
        // Arrange
        using var repositoryContext = await CreateRepositoryAsync();
        using var cts = AsyncTestHelpers.CreateDefaultTimeoutTokenSource(TestConstants.LongTimeoutDuration);
        var failSnapshotRead = new AsyncLocal<bool>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == TracingSqliteConnection.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStarted = _ =>
            {
                if (failSnapshotRead.Value)
                {
                    throw new InvalidOperationException("Injected snapshot failure.");
                }
            }
        };
        ActivitySource.AddActivityListener(listener);
        var firstSpanReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // Act
        // The flag flows into the watch's snapshot read only, so other tests' database commands are unaffected.
        failSnapshotRead.Value = true;
        var watchTask = Task.Run(async () =>
        {
            await foreach (var span in repositoryContext.Repository.WatchSpansAsync(new WatchSpansRequest { ResourceKeys = [], Filters = [] }, cts.Token).ReadAllAsync(cts.Token))
            {
                firstSpanReceived.TrySetResult();
            }
        });
        await using var watchCleanup = StopWatchOnDispose(cts, watchTask);
        failSnapshotRead.Value = false;

        // Assert
        // A watch that fails before signaling must report its own error rather than an unrelated wait timeout.
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => WaitForWatchSignalAsync(firstSpanReceived.Task, watchTask));
        Assert.Equal("Injected snapshot failure.", exception.Message);
    }

    // Watches outlive each bounded wait, so a slow initial snapshot on a loaded CI runner can't cancel the watch
    // before the test observes it. StopWatchOnDispose stops the watch when a test fails early.
    private static WatchCleanup StopWatchOnDispose(CancellationTokenSource cts, Task watchTask) => new(cts, watchTask);

    private sealed class WatchCleanup(CancellationTokenSource cts, Task watchTask) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            // Stop and drain the watch before the repository deletes its database. The outcome is ignored so that
            // cleanup can't replace the test's own failure; successful tests have already observed the watch.
            cts.Cancel();
            await watchTask.WaitAsync(TestConstants.DefaultTimeoutTimeSpan).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private static async Task WaitForWatchSignalAsync(
        Task signal,
        Task watchTask,
        [CallerFilePath] string? filePath = null,
        [CallerLineNumber] int lineNumber = default)
    {
        var completedTask = await Task.WhenAny(signal, watchTask).DefaultTimeout(filePath: filePath, lineNumber: lineNumber);
        if (completedTask != signal)
        {
            // Observe the watch so its fault or cancellation is reported instead of a wait timeout.
            await watchTask;
            Assert.Fail("The watch completed before it signaled.");
        }
    }
}

public sealed class SqliteTelemetryRepositoryTests : TelemetryRepositoryTests
{
}
