// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text;
using Aspire.Dashboard.Api;
using Aspire.Dashboard.Model.Otlp;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Otlp.Storage;
using Aspire.Dashboard.Tests.Shared;
using Aspire.Otlp.Serialization;
using Google.Protobuf.Collections;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.Logging;
using OpenTelemetry.Proto.Logs.V1;
using OpenTelemetry.Proto.Trace.V1;
using Xunit;
using static Aspire.Tests.Shared.Telemetry.TelemetryTestHelpers;

namespace Aspire.Dashboard.Tests;

public class TelemetryApiServiceTests
{
    private static readonly DateTime s_testTime = new(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task FollowSpansAsync_StreamsAllSpans()
    {
        using var repositoryContext = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository(subscriptionMinExecuteInterval: TimeSpan.Zero);
        var repository = repositoryContext.Repository;
        await AddSpans(repository, count: 5);

        var service = CreateService(repository);

        var receivedItems = new List<string>();
        await foreach (var item in service.FollowSpansAsync(null, null, null, null).DefaultTimeout())
        {
            receivedItems.Add(item);
            if (receivedItems.Count >= 5)
            {
                break;
            }
        }

        Assert.Equal(5, receivedItems.Count);
    }

    [Fact]
    public async Task FollowLogsAsync_StreamsAllLogs()
    {
        using var repositoryContext = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository(subscriptionMinExecuteInterval: TimeSpan.Zero);
        var repository = repositoryContext.Repository;
        await AddLogs(repository, ["résumé", "log2", "log3", "log4", "log5"]);

        var service = CreateService(repository);

        var receivedItems = new List<string>();
        await foreach (var item in service.FollowLogsAsync(null, null, null, null, default).DefaultTimeout())
        {
            receivedItems.Add(item);
            if (receivedItems.Count >= 5)
            {
                break;
            }
        }

        Assert.Equal(5, receivedItems.Count);
        Assert.Contains("résumé", receivedItems[0]);
    }

    [Fact]
    public async Task FollowLogsAsync_WithSeverity_ExcludesUnspecifiedFromSnapshotAndLiveUpdates()
    {
        using var repositoryContext = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository(subscriptionMinExecuteInterval: TimeSpan.Zero);
        var repository = repositoryContext.Repository;
        await AddLogsToRepository(repository, [
            CreateLogRecord(time: s_testTime.AddSeconds(1), message: "snapshot-unspecified", severity: SeverityNumber.Unspecified),
            CreateLogRecord(time: s_testTime.AddSeconds(2), message: "snapshot-error", severity: SeverityNumber.Error)
        ]);

        var service = CreateService(repository);
        using var cancellation = new CancellationTokenSource();
        await using var enumerator = service.FollowLogsAsync(null, null, LogLevel.Error, null, cancellation.Token).GetAsyncEnumerator();
        Assert.True(await enumerator.MoveNextAsync().DefaultTimeout());
        Assert.Contains("snapshot-error", enumerator.Current);

        await AddLogsToRepository(repository, [
            CreateLogRecord(time: s_testTime.AddSeconds(3), message: "live-unspecified", severity: SeverityNumber.Unspecified),
            CreateLogRecord(time: s_testTime.AddSeconds(4), message: "live-critical", severity: SeverityNumber.Fatal)
        ]);

        try
        {
            Assert.True(await enumerator.MoveNextAsync().DefaultTimeout());
            Assert.Contains("live-critical", enumerator.Current);
        }
        finally
        {
            await cancellation.CancelAsync();
        }
    }

    [Theory]
    [InlineData("severity:Warnng", "The search filter 'severity:Warnng' is not valid: 'Warnng' doesn't match any severity. Valid values are: Trace, Debug, Information, Warning, Error, Critical.")]
    [InlineData("-severity:Warnng", "The search filter '-severity:Warnng' is not valid: 'Warnng' doesn't match any severity. Valid values are: Trace, Debug, Information, Warning, Error, Critical.")]
    [InlineData("level:>=warn", "The search filter 'level:>=warn' is not valid: comparisons need a full severity name. Valid values are: Trace, Debug, Information, Warning, Error, Critical.")]
    [InlineData("severity:>=None", "The search filter 'severity:>=None' is not valid: comparisons need a full severity name. Valid values are: Trace, Debug, Information, Warning, Error, Critical.")]
    [InlineData("timestamp:2026-01-15", "The search filter 'timestamp:2026-01-15' is not valid: timestamp needs a comparison operator (>, >=, < or <=), for example timestamp:>=2026-01-15.")]
    [InlineData("message:>error", "The search filter 'message:>error' is not valid: comparison operators are only supported for severity and timestamp.")]
    [InlineData("@user.id:<=5", "The search filter '@user.id:<=5' is not valid: comparison operators are only supported for severity and timestamp.")]
    [InlineData("severity:>=", "The search filter 'severity:>=' is not valid: a comparison needs a value after the operator, for example severity:>=Warning.")]
    [InlineData("error -timestamp:<", "The search filter '-timestamp:<' is not valid: a comparison needs a value after the operator, for example severity:>=Warning.")]
    public async Task GetLogsAsync_InvalidSearch_Throws(string search, string expectedMessage)
    {
        using var repositoryContext = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
        var service = CreateService(repositoryContext.Repository);

        var exception = await Assert.ThrowsAsync<InvalidTelemetrySearchException>(
            () => service.GetLogsAsync(resourceNames: null, traceId: null, minimumSeverity: null, limit: null, cancellationToken: CancellationToken.None, search: search));

        Assert.Equal(expectedMessage, exception.Message);
    }

    [Theory]
    [InlineData("duration:>abc", "The search filter 'duration:>abc' is not valid: 'abc' isn't a number of milliseconds, for example duration:>100.")]
    [InlineData("duration:100", "The search filter 'duration:100' is not valid: duration needs a comparison operator (>, >=, < or <=), for example duration:>100.")]
    [InlineData("-timestamp:<yesterday", "The search filter '-timestamp:<yesterday' is not valid: 'yesterday' isn't a date or a date and time, for example timestamp:>=2026-01-15T09:30:00Z.")]
    [InlineData("status:Okay", "The search filter 'status:Okay' is not valid: 'Okay' doesn't match any status. Valid values are: Unset, Ok, Error.")]
    [InlineData("kind:Sever", "The search filter 'kind:Sever' is not valid: 'Sever' doesn't match any kind. Valid values are: Unspecified, Internal, Server, Client, Producer, Consumer.")]
    [InlineData("status:>Ok", "The search filter 'status:>Ok' is not valid: comparison operators are only supported for duration and timestamp.")]
    [InlineData("@http.status_code:>=500", "The search filter '@http.status_code:>=500' is not valid: comparison operators are only supported for duration and timestamp.")]
    [InlineData("duration:>", "The search filter 'duration:>' is not valid: a comparison needs a value after the operator, for example duration:>100.")]
    public async Task GetSpansAndTracesAsync_InvalidSearch_Throws(string search, string expectedMessage)
    {
        using var repositoryContext = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
        var service = CreateService(repositoryContext.Repository);

        var spansException = await Assert.ThrowsAsync<InvalidTelemetrySearchException>(
            () => service.GetSpansAsync(resourceNames: null, traceId: null, hasError: null, limit: null, cancellationToken: CancellationToken.None, search: search));
        var tracesException = await Assert.ThrowsAsync<InvalidTelemetrySearchException>(
            () => service.GetTracesAsync(resourceNames: null, hasError: null, limit: null, cancellationToken: CancellationToken.None, search: search));

        Assert.Equal(expectedMessage, spansException.Message);
        Assert.Equal(expectedMessage, tracesException.Message);
    }

    [Fact]
    public void FollowAsync_InvalidSearch_ThrowsBeforeEnumeration()
    {
        // The endpoints rely on this: an invalid search must be reported before the NDJSON response starts.
        using var repositoryContext = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
        var service = CreateService(repositoryContext.Repository);

        Assert.Throws<InvalidTelemetrySearchException>(() => service.FollowLogsAsync(["service1"], null, null, "severity:Warnng", CancellationToken.None));
        Assert.Throws<InvalidTelemetrySearchException>(() => service.FollowSpansAsync(["service1"], null, null, "duration:>abc", CancellationToken.None));
        Assert.Throws<InvalidTelemetrySearchException>(() => service.FollowLogsAsync(["service1"], null, null, "severity:>=", CancellationToken.None));
        Assert.Throws<InvalidTelemetrySearchException>(() => service.FollowSpansAsync(["service1"], null, null, "duration:>", CancellationToken.None));
    }

    [Theory]
    [InlineData("severity:warn")]
    [InlineData("severity:None -level:err")]
    [InlineData("timestamp:>=2026-01-15 timestamp:<2026-01-16T09:30:00Z")]
    // "kind" isn't a log field, so it is searched as text.
    [InlineData("kind:Sever")]
    // A quoted filter is text, as is a URL's scheme.
    [InlineData("@http.method:GET http://localhost:5000 \"severity:Warnng\"")]
    // Without an operator, an empty value is text. So is a quoted comparison, and an unknown key.
    [InlineData("severity:")]
    [InlineData("\"severity:>=\" size:>")]
    public async Task GetLogsAsync_ValidSearch_DoesNotThrow(string search)
    {
        using var repositoryContext = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
        var service = CreateService(repositoryContext.Repository);

        var result = await service.GetLogsAsync(resourceNames: null, traceId: null, minimumSeverity: null, limit: null, cancellationToken: CancellationToken.None, search: search);

        Assert.NotNull(result);
    }

    [Theory]
    [InlineData("kind:serv -status:err")]
    [InlineData("duration:>=50.5 duration:<1e3")]
    [InlineData("timestamp:>2026-01-15")]
    // "severity" isn't a span field, so it is searched as text.
    [InlineData("severity:Warnng")]
    public async Task GetSpansAsync_ValidSearch_DoesNotThrow(string search)
    {
        using var repositoryContext = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
        var service = CreateService(repositoryContext.Repository);

        var result = await service.GetSpansAsync(resourceNames: null, traceId: null, hasError: null, limit: null, cancellationToken: CancellationToken.None, search: search);

        Assert.NotNull(result);
    }

    [Theory]
    [InlineData("severity:Warning", "Warn")]
    [InlineData("severity:warn", "Warn")]
    [InlineData("severity:None", "Unspecified")]
    [InlineData("-severity:Warning", "Unspecified,Trace,Debug,Info,Error,Fatal")]
    [InlineData("severity:>=Warning", "Warn,Error,Fatal")]
    [InlineData("level:>=warning", "Warn,Error,Fatal")]
    [InlineData("severity:>Warning", "Error,Fatal")]
    [InlineData("severity:<=Warning", "Trace,Debug,Info,Warn")]
    [InlineData("severity:<Warning", "Trace,Debug,Info")]
    [InlineData("severity:>=Debug severity:<Error", "Debug,Info,Warn")]
    // Comparisons never match unspecified severity, including when negated.
    [InlineData("-severity:>=Warning", "Trace,Debug,Info")]
    [InlineData("-severity:<Warning", "Warn,Error,Fatal")]
    public async Task GetLogsAsync_SeverityQualifier_ReturnsExpectedLogs(string search, string expectedMessages)
    {
        using var repositoryContext = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
        var repository = repositoryContext.Repository;
        SeverityNumber[] severities = [SeverityNumber.Unspecified, SeverityNumber.Trace, SeverityNumber.Debug, SeverityNumber.Info, SeverityNumber.Warn, SeverityNumber.Error, SeverityNumber.Fatal];
        await AddLogsToRepository(repository, [.. severities.Select((severity, i) => CreateLogRecord(time: s_testTime.AddSeconds(i), message: severity.ToString(), severity: severity))]);

        var service = CreateService(repository);
        var result = await service.GetLogsAsync(resourceNames: null, traceId: null, minimumSeverity: null, limit: null, cancellationToken: CancellationToken.None, search: search);

        Assert.NotNull(result);
        var messages = (result.Data?.ResourceLogs ?? [])
            .SelectMany(rl => rl.ScopeLogs ?? [])
            .SelectMany(sl => sl.LogRecords ?? [])
            .Select(lr => lr.Body?.StringValue);
        Assert.Equal(expectedMessages, string.Join(",", messages));
    }

    [Fact]
    public async Task FollowLogsAsync_WithSeverityComparisonQualifier_FiltersSnapshotAndLiveUpdates()
    {
        using var repositoryContext = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository(subscriptionMinExecuteInterval: TimeSpan.Zero);
        var repository = repositoryContext.Repository;
        await AddLogsToRepository(repository, [
            CreateLogRecord(time: s_testTime.AddSeconds(1), message: "snapshot-info", severity: SeverityNumber.Info),
            CreateLogRecord(time: s_testTime.AddSeconds(2), message: "snapshot-error", severity: SeverityNumber.Error)
        ]);

        var service = CreateService(repository);
        using var cancellation = new CancellationTokenSource();
        await using var enumerator = service.FollowLogsAsync(null, null, null, "severity:>=Warning", cancellation.Token).GetAsyncEnumerator();
        Assert.True(await enumerator.MoveNextAsync().DefaultTimeout());
        Assert.Contains("snapshot-error", enumerator.Current);

        await AddLogsToRepository(repository, [
            CreateLogRecord(time: s_testTime.AddSeconds(3), message: "live-unspecified", severity: SeverityNumber.Unspecified),
            CreateLogRecord(time: s_testTime.AddSeconds(4), message: "live-info", severity: SeverityNumber.Info),
            CreateLogRecord(time: s_testTime.AddSeconds(5), message: "live-warning", severity: SeverityNumber.Warn)
        ]);

        try
        {
            Assert.True(await enumerator.MoveNextAsync().DefaultTimeout());
            Assert.Contains("live-warning", enumerator.Current);
        }
        finally
        {
            await cancellation.CancelAsync();
        }
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    [InlineData(null, 2)]
    public async Task GetTraces_HasErrorFilter_ReturnsExpectedTraces(bool? hasError, int expectedCount)
    {
        using var repositoryContext = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
        var repository = repositoryContext.Repository;
        await AddTracesWithStatus(repository);

        var service = CreateService(repository);

        var result = await service.GetTracesAsync(resourceNames: null, hasError: hasError, limit: null, cancellationToken: CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(expectedCount, result.ReturnedCount);
    }

    [Fact]
    public async Task FollowSpansAsync_WithUnknownResourceName_WaitsUntilCanceled()
    {
        using var repositoryContext = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
        var repository = repositoryContext.Repository;
        await AddSpans(repository, count: 1);

        var service = CreateService(repository);

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        await using var enumerator = service.FollowSpansAsync(["nonexistent-service"], null, null, null, cancellation.Token).GetAsyncEnumerator();
        var next = enumerator.MoveNextAsync().AsTask();
        Assert.False(next.IsCompleted);
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => next).DefaultTimeout();
    }

    [Fact]
    public async Task FollowLogsAsync_WithUnknownResourceName_WaitsUntilCanceled()
    {
        using var repositoryContext = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
        var repository = repositoryContext.Repository;
        await AddLogs(repository, ["log1"]);

        var service = CreateService(repository);

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        await using var enumerator = service.FollowLogsAsync(["nonexistent-service"], null, null, null, cancellation.Token).GetAsyncEnumerator();
        var next = enumerator.MoveNextAsync().AsTask();
        Assert.False(next.IsCompleted);
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => next).DefaultTimeout();
    }

    [Theory]
    [InlineData("747261636531", true)] // full hex trace ID
    [InlineData("7472616", true)] // shortened (7 char) prefix
    [InlineData("747261", false)] // too short
    [InlineData("nonexistent", false)]
    public async Task GetTrace_VariousTraceIds_ReturnsExpectedResult(string lookupId, bool expectFound)
    {
        using var repositoryContext = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
        var repository = repositoryContext.Repository;
        var traceId = Encoding.UTF8.GetString(Convert.FromHexString("747261636531"));

        await AddSpansToRepository(repository, [
            CreateSpan(traceId: traceId, spanId: "span1", startTime: s_testTime, endTime: s_testTime.AddMinutes(1))
        ]);

        var service = CreateService(repository);

        var result = service.GetTrace(lookupId);

        if (expectFound)
        {
            Assert.NotNull(result);
            Assert.Equal(1, result.ReturnedCount);
        }
        else
        {
            Assert.Null(result);
        }
    }

    [Fact]
    public async Task FollowSpansAsync_WithTraceIdFilter_MatchesShortenedIds()
    {
        using var repositoryContext = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
        var repository = repositoryContext.Repository;
        var traceId = Encoding.UTF8.GetString(Convert.FromHexString("747261636531"));

        await AddSpansToRepository(repository, [
            CreateSpan(traceId: traceId, spanId: "matching-span", startTime: s_testTime, endTime: s_testTime.AddMinutes(1)),
            CreateSpan(traceId: "other-trace", spanId: "other-span", startTime: s_testTime.AddMinutes(2), endTime: s_testTime.AddMinutes(3))
        ]);

        var service = CreateService(repository);

        var receivedItems = new List<string>();
        await foreach (var streamedItem in service.FollowSpansAsync(null, "7472616", null, null).DefaultTimeout())
        {
            receivedItems.Add(streamedItem);
            break;
        }

        var receivedItem = Assert.Single(receivedItems);
        Assert.Contains("matching-span", receivedItem);
        Assert.DoesNotContain("other-span", receivedItem);
    }

    [Fact]
    public async Task GetTrace_ReturnsAllSpansForTrace()
    {
        using var repositoryContext = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
        var repository = repositoryContext.Repository;
        var traceId = Encoding.UTF8.GetString(Convert.FromHexString("747261636531"));

        await AddSpansToRepository(repository, [
            CreateSpan(traceId: traceId, spanId: "short-span", startTime: s_testTime, endTime: s_testTime.AddMilliseconds(49)),
            CreateSpan(traceId: traceId, spanId: "long-span", startTime: s_testTime.AddSeconds(1), endTime: s_testTime.AddSeconds(1).AddMilliseconds(50))
        ]);

        var service = CreateService(repository);

        var result = service.GetTrace("747261636531");

        Assert.NotNull(result);
        Assert.Equal(2, result.TotalCount);
        Assert.Equal(2, result.ReturnedCount);
    }

    [Fact]
    public async Task GetTraces_WithLimit_ReturnsMostRecentTraces()
    {
        using var repositoryContext = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
        var repository = repositoryContext.Repository;
        await AddSpans(repository, count: 3, startMinuteSpacing: 10);

        var service = CreateService(repository);

        var result = await service.GetTracesAsync(resourceNames: null, hasError: null, limit: 2, cancellationToken: CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(3, result.TotalCount);
        Assert.Equal(2, result.ReturnedCount);

        var json = System.Text.Json.JsonSerializer.Serialize(result.Data);
        Assert.DoesNotContain("span1", json);
        Assert.Contains("span2", json);
        Assert.Contains("span3", json);
    }

    [Fact]
    public async Task GetTraces_WithResourceFilterAndLimit_ReturnsMostRecentTracesOfThoseResources()
    {
        // The CLI MCP tools leave resources that are excluded from MCP out of the query. The newer traces of a
        // resource left out of the query must not fill the limit, and the total counts only the matching traces.
        using var repositoryContext = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
        var repository = repositoryContext.Repository;
        for (var i = 1; i <= 3; i++)
        {
            await AddSpansToRepository(repository, "service1", [
                CreateSpan(traceId: $"trace{i}", spanId: $"span{i}", startTime: s_testTime.AddMinutes(i), endTime: s_testTime.AddMinutes(i).AddSeconds(1))
            ]);
        }
        for (var i = 4; i <= 6; i++)
        {
            await AddSpansToRepository(repository, "excluded", [
                CreateSpan(traceId: $"trace{i}", spanId: $"span{i}", startTime: s_testTime.AddMinutes(i), endTime: s_testTime.AddMinutes(i).AddSeconds(1))
            ]);
        }

        var service = CreateService(repository);

        var result = await service.GetTracesAsync(resourceNames: ["service1-inst1"], hasError: null, limit: 2, cancellationToken: CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(3, result.TotalCount);
        Assert.Equal(2, result.ReturnedCount);
        Assert.Equal(["span2", "span3"], GetAllSpans(result).Select(s => DecodeSpanId(s.SpanId)).Order());
    }

    [Fact]
    public async Task GetTraces_WithLimitAndDurationSearchFilter_ReturnsMostRecentMatchingTraces()
    {
        using var repositoryContext = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
        var repository = repositoryContext.Repository;
        await AddSpans(repository, count: 3, startMinuteSpacing: 10);

        var service = CreateService(repository);

        var result = await service.GetTracesAsync(resourceNames: null, hasError: null, limit: 2, cancellationToken: CancellationToken.None, search: "duration:>=50");

        Assert.NotNull(result);
        Assert.Equal(3, result.TotalCount);
        Assert.Equal(2, result.ReturnedCount);

        var spanIds = GetAllSpans(result).Select(s => DecodeSpanId(s.SpanId)).ToList();
        Assert.Equal(2, spanIds.Count);
        Assert.Contains("span2", spanIds);
        Assert.Contains("span3", spanIds);
        Assert.DoesNotContain("span1", spanIds);
    }

    [Fact]
    public async Task GetTraces_WithDurationSearchFilter_FiltersShortSpans()
    {
        using var repositoryContext = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
        var repository = repositoryContext.Repository;
        await AddSpansToRepository(repository, [
            CreateSpan(traceId: "short-trace", spanId: "short-trace-span", startTime: s_testTime, endTime: s_testTime.AddMilliseconds(49))
        ]);
        await AddSpansToRepository(repository, [
            CreateSpan(traceId: "mixed-trace", spanId: "mixed-short-span", startTime: s_testTime.AddSeconds(1), endTime: s_testTime.AddSeconds(1).AddMilliseconds(49)),
            CreateSpan(traceId: "mixed-trace", spanId: "mixed-long-span", startTime: s_testTime.AddSeconds(2), endTime: s_testTime.AddSeconds(2).AddMilliseconds(50))
        ]);

        var service = CreateService(repository);

        var result = await service.GetTracesAsync(resourceNames: null, hasError: null, limit: null, cancellationToken: CancellationToken.None, search: "duration:>=50");

        Assert.NotNull(result);
        // The trace with short-trace-span (49ms) is excluded because no span matches the filter.
        // The mixed-trace is included because mixed-long-span (50ms) matches, and all its spans are returned.
        Assert.Equal(1, result.TotalCount);
        Assert.Equal(1, result.ReturnedCount);

        var spans = GetAllSpans(result);
        Assert.Equal(2, spans.Count);
        Assert.Contains(spans, s => DecodeSpanId(s.SpanId) == "mixed-short-span");
        Assert.Contains(spans, s => DecodeSpanId(s.SpanId) == "mixed-long-span");
    }

    [Fact]
    public async Task GetTraces_WithHasErrorAndDurationSearchFilter_ReturnsAllSpansFromMatchingTraces()
    {
        using var repositoryContext = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
        var repository = repositoryContext.Repository;
        await AddSpansToRepository(repository, [
            CreateSpan(
                traceId: "mixed-trace",
                spanId: "short-error-span",
                startTime: s_testTime,
                endTime: s_testTime.AddMilliseconds(49),
                status: new Status { Code = Status.Types.StatusCode.Error }),
            CreateSpan(
                traceId: "mixed-trace",
                spanId: "long-ok-span",
                startTime: s_testTime.AddSeconds(1),
                endTime: s_testTime.AddSeconds(1).AddMilliseconds(50),
                status: new Status { Code = Status.Types.StatusCode.Ok })
        ]);

        var service = CreateService(repository);

        var result = await service.GetTracesAsync(resourceNames: null, hasError: true, limit: null, cancellationToken: CancellationToken.None, search: "duration:>=50");

        Assert.NotNull(result);
        // The trace matches hasError because it has an error span.
        // The duration filter selects the trace because long-ok-span (50ms) matches.
        // All spans from the matching trace are returned.
        Assert.Equal(1, result.TotalCount);
        Assert.Equal(1, result.ReturnedCount);

        var spans = GetAllSpans(result);
        Assert.Equal(2, spans.Count);
        Assert.Contains(spans, s => DecodeSpanId(s.SpanId) == "short-error-span");
        Assert.Contains(spans, s => DecodeSpanId(s.SpanId) == "long-ok-span");
    }

    [Theory]
    [InlineData(3, new[] { "span1b", "span2a", "span2b" })]
    [InlineData(10, new[] { "span1a", "span1b", "span2a", "span2b" })]
    [InlineData(0, new string[0])]
    public async Task GetSpans_WithLimit_ReturnsMostRecentSpansAcrossTraces(int limit, string[] expectedSpanIds)
    {
        using var repositoryContext = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
        var repository = repositoryContext.Repository;
        await AddSpansToRepository(repository, [
            CreateSpan(traceId: "trace1", spanId: "span1a", startTime: s_testTime, endTime: s_testTime.AddSeconds(1)),
            CreateSpan(traceId: "trace1", spanId: "span1b", startTime: s_testTime.AddSeconds(1), endTime: s_testTime.AddSeconds(2))
        ]);
        await AddSpansToRepository(repository, [
            CreateSpan(traceId: "trace2", spanId: "span2a", startTime: s_testTime.AddMinutes(1), endTime: s_testTime.AddMinutes(1).AddSeconds(1)),
            CreateSpan(traceId: "trace2", spanId: "span2b", startTime: s_testTime.AddMinutes(1).AddSeconds(1), endTime: s_testTime.AddMinutes(1).AddSeconds(2))
        ]);

        var service = CreateService(repository);

        var result = await service.GetSpansAsync(resourceNames: null, traceId: null, hasError: null, limit: limit, cancellationToken: CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(4, result.TotalCount);
        Assert.Equal(expectedSpanIds.Length, result.ReturnedCount);
        Assert.Equal(expectedSpanIds, GetAllSpans(result).Select(s => DecodeSpanId(s.SpanId)));
    }

    [Fact]
    public async Task GetLogs_WithLimit_ReturnsMostRecentLogs()
    {
        using var repositoryContext = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
        var repository = repositoryContext.Repository;
        await AddLogs(repository, ["old-log", "mid-log", "new-log"]);

        var service = CreateService(repository);

        var result = await service.GetLogsAsync(resourceNames: null, traceId: null, minimumSeverity: null, limit: 2, cancellationToken: CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(3, result.TotalCount);
        Assert.Equal(2, result.ReturnedCount);

        var json = System.Text.Json.JsonSerializer.Serialize(result.Data);
        Assert.DoesNotContain("old-log", json);
        Assert.Contains("mid-log", json);
        Assert.Contains("new-log", json);
    }

    [Fact]
    public async Task GetLogs_WithResourceFilterAndLimit_ReturnsMostRecentLogsOfThoseResources()
    {
        // The CLI MCP tools leave resources that are excluded from MCP out of the query. The newer logs of a
        // resource left out of the query must not fill the limit, and the total counts only the matching logs.
        using var repositoryContext = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
        var repository = repositoryContext.Repository;
        await AddLogsToRepository(repository, "service1", new RepeatedField<LogRecord>
        {
            CreateLogRecord(time: s_testTime.AddMinutes(1), message: "old-log"),
            CreateLogRecord(time: s_testTime.AddMinutes(2), message: "mid-log"),
            CreateLogRecord(time: s_testTime.AddMinutes(3), message: "new-log")
        });
        await AddLogsToRepository(repository, "excluded", new RepeatedField<LogRecord>
        {
            CreateLogRecord(time: s_testTime.AddMinutes(4), message: "excluded-log-1"),
            CreateLogRecord(time: s_testTime.AddMinutes(5), message: "excluded-log-2"),
            CreateLogRecord(time: s_testTime.AddMinutes(6), message: "excluded-log-3")
        });

        var service = CreateService(repository);

        var result = await service.GetLogsAsync(resourceNames: ["service1-inst1"], traceId: null, minimumSeverity: null, limit: 2, cancellationToken: CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(3, result.TotalCount);
        Assert.Equal(2, result.ReturnedCount);
        var messages = result.Data?.ResourceLogs?
            .SelectMany(rl => rl.ScopeLogs ?? [])
            .SelectMany(sl => sl.LogRecords ?? [])
            .Select(lr => lr.Body?.StringValue)
            .ToList();
        Assert.Equal(["mid-log", "new-log"], messages);
    }

    [Fact]
    public async Task GetLogs_LargeLimit_ReturnsAllLogs()
    {
        const int totalLogs = 20_000;
        using var repositoryContext = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository(maxLogCount: totalLogs);
        var repository = repositoryContext.Repository;

        var logRecords = new RepeatedField<LogRecord>();
        for (var i = 0; i < totalLogs; i++)
        {
            logRecords.Add(CreateLogRecord(time: s_testTime.AddMilliseconds(i), message: $"log{i}", severity: SeverityNumber.Info));
        }

        await AddLogsToRepository(repository, logRecords);

        var service = CreateService(repository);

        var result = await service.GetLogsAsync(resourceNames: null, traceId: null, minimumSeverity: null, limit: 100_000, cancellationToken: CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(totalLogs, result.TotalCount);
        Assert.Equal(totalLogs, result.ReturnedCount);
    }

    [Theory]
    [InlineData("Connection", 2)]
    [InlineData("nonexistent", 0)]
    public async Task GetLogs_WithSearch_FiltersLogsByMessage(string search, int expectedCount)
    {
        using var repositoryContext = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
        var repository = repositoryContext.Repository;
        await AddLogs(repository, ["Connection established", "Request received", "Connection closed"]);

        var service = CreateService(repository);

        var result = await service.GetLogsAsync(resourceNames: null, traceId: null, minimumSeverity: null, limit: null, cancellationToken: CancellationToken.None, search: search);

        Assert.NotNull(result);
        Assert.Equal(expectedCount, result.ReturnedCount);
    }

    [Fact]
    public async Task GetLogs_WithSearch_IsCaseInsensitive()
    {
        using var repositoryContext = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
        var repository = repositoryContext.Repository;
        await AddLogs(repository, ["UPPERCASE warning detected"]);
        await AddLogs(repository, ["Normal log"]);

        var service = CreateService(repository);

        var result = await service.GetLogsAsync(resourceNames: null, traceId: null, minimumSeverity: null, limit: null, cancellationToken: CancellationToken.None, search: "uppercase warning");

        Assert.NotNull(result);
        Assert.Equal(1, result.ReturnedCount);
    }

    [Fact]
    public async Task GetLogs_WithSearch_MatchesAttributes()
    {
        using var repositoryContext = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
        var repository = repositoryContext.Repository;
        await AddLogsToRepository(repository, [
            CreateLogRecord(time: s_testTime, message: "log1", severity: SeverityNumber.Info,
                attributes: [new KeyValuePair<string, string>("http.url", "/api/products")]),
            CreateLogRecord(time: s_testTime.AddMinutes(1), message: "log2", severity: SeverityNumber.Info,
                attributes: [new KeyValuePair<string, string>("http.url", "/api/orders")])
        ]);

        var service = CreateService(repository);

        var result = await service.GetLogsAsync(resourceNames: null, traceId: null, minimumSeverity: null, limit: null, cancellationToken: CancellationToken.None, search: "products");

        Assert.NotNull(result);
        Assert.Equal(1, result.ReturnedCount);
    }

    [Theory]
    // Span field names aren't log fields, so in a log search they are ordinary attribute names.
    [InlineData("@trace.status:Okay")]
    [InlineData("@trace.kind:custom")]
    [InlineData("@trace.duration:100")]
    [InlineData("@trace.timestamp:yesterday")]
    public async Task GetLogs_WithSpanFieldAttributeSearch_MatchesAttribute(string search)
    {
        using var repositoryContext = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
        var repository = repositoryContext.Repository;
        await AddLogsToRepository(repository, [
            CreateLogRecord(time: s_testTime, message: "log1", severity: SeverityNumber.Info,
                attributes: [
                    new KeyValuePair<string, string>("trace.status", "Okay"),
                    new KeyValuePair<string, string>("trace.kind", "custom"),
                    new KeyValuePair<string, string>("trace.duration", "100"),
                    new KeyValuePair<string, string>("trace.timestamp", "yesterday")
                ]),
            CreateLogRecord(time: s_testTime.AddMinutes(1), message: "log2", severity: SeverityNumber.Info)
        ]);

        var service = CreateService(repository);

        var result = await service.GetLogsAsync(resourceNames: null, traceId: null, minimumSeverity: null, limit: null, cancellationToken: CancellationToken.None, search: search);

        Assert.NotNull(result);
        Assert.Equal(1, result.ReturnedCount);
    }

    [Theory]
    // Log field names aren't span fields, so in a span search they are ordinary attribute names.
    [InlineData("@log.level:custom")]
    [InlineData("@log.timestamp:yesterday")]
    public async Task GetSpans_WithLogFieldAttributeSearch_MatchesAttribute(string search)
    {
        using var repositoryContext = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
        var repository = repositoryContext.Repository;
        await AddSpansToRepository(repository, [
            CreateSpan(traceId: "trace1", spanId: "span1", startTime: s_testTime, endTime: s_testTime.AddMinutes(1),
                attributes: [
                    new KeyValuePair<string, string>("log.level", "custom"),
                    new KeyValuePair<string, string>("log.timestamp", "yesterday")
                ]),
            CreateSpan(traceId: "trace1", spanId: "span2", startTime: s_testTime.AddMinutes(2), endTime: s_testTime.AddMinutes(3))
        ]);

        var service = CreateService(repository);

        var result = await service.GetSpansAsync(resourceNames: null, traceId: null, hasError: null, limit: null, cancellationToken: CancellationToken.None, search: search);

        Assert.NotNull(result);
        var spans = GetAllSpans(result);
        Assert.Equal("span1", DecodeSpanId(Assert.Single(spans).SpanId));
    }

    [Theory]
    [InlineData("span1", 1)]
    [InlineData("nonexistent-xyz", 0)]
    public async Task GetTraces_WithSearch_FiltersTraces(string search, int expectedCount)
    {
        using var repositoryContext = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
        var repository = repositoryContext.Repository;

        // Each trace needs a separate AddTraces call to get distinct trace IDs in the repository
        await AddSpansToRepository(repository, [
            CreateSpan(traceId: "trace1", spanId: "span1", startTime: s_testTime, endTime: s_testTime.AddMinutes(1))
        ]);
        await AddSpansToRepository(repository, [
            CreateSpan(traceId: "trace2", spanId: "span2", startTime: s_testTime.AddMinutes(10), endTime: s_testTime.AddMinutes(11))
        ]);

        var service = CreateService(repository);

        var result = await service.GetTracesAsync(resourceNames: null, hasError: null, limit: null, cancellationToken: CancellationToken.None, search: search);

        Assert.NotNull(result);
        Assert.Equal(expectedCount, result.ReturnedCount);

        if (expectedCount > 0)
        {
            var allResult = await service.GetTracesAsync(resourceNames: null, hasError: null, limit: null, cancellationToken: CancellationToken.None);
            Assert.NotNull(allResult);
            Assert.Equal(2, allResult.ReturnedCount);
        }
    }

    [Fact]
    public async Task GetSpans_WithAttributeFilter_FiltersSpans()
    {
        using var repositoryContext = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
        var repository = repositoryContext.Repository;
        await AddSpansToRepository(repository, [
            CreateSpan(traceId: "trace1", spanId: "span1", startTime: s_testTime, endTime: s_testTime.AddMinutes(1),
                attributes: [new KeyValuePair<string, string>("http.method", "GET")]),
            CreateSpan(traceId: "trace1", spanId: "span2", startTime: s_testTime.AddMinutes(2), endTime: s_testTime.AddMinutes(3),
                attributes: [new KeyValuePair<string, string>("http.method", "POST")])
        ]);

        var service = CreateService(repository);

        var result = await service.GetSpansAsync(resourceNames: null, traceId: null, hasError: null, limit: null, cancellationToken: CancellationToken.None, search: "@http.method:GET");

        Assert.NotNull(result);
        Assert.Equal(1, result.ReturnedCount);

        var spans = GetAllSpans(result);
        Assert.Single(spans);
        Assert.Equal("span1", DecodeSpanId(spans[0].SpanId));
    }

    [Fact]
    public async Task GetTraces_WithAttributeFilter_FiltersTraces()
    {
        using var repositoryContext = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
        var repository = repositoryContext.Repository;
        await AddSpansToRepository(repository, [
            CreateSpan(traceId: "trace1", spanId: "span1", startTime: s_testTime, endTime: s_testTime.AddMinutes(1),
                attributes: [new KeyValuePair<string, string>("http.method", "GET")])
        ]);
        await AddSpansToRepository(repository, [
            CreateSpan(traceId: "trace2", spanId: "span2", startTime: s_testTime.AddMinutes(10), endTime: s_testTime.AddMinutes(11),
                attributes: [new KeyValuePair<string, string>("http.method", "POST")])
        ]);

        var service = CreateService(repository);

        var result = await service.GetTracesAsync(resourceNames: null, hasError: null, limit: null, cancellationToken: CancellationToken.None, search: "@http.method:POST");

        Assert.NotNull(result);
        Assert.Equal(1, result.ReturnedCount);

        var spanIds = GetAllSpans(result).Select(s => DecodeSpanId(s.SpanId)).ToList();
        Assert.Contains("span2", spanIds);
        Assert.DoesNotContain("span1", spanIds);
    }

    [Fact]
    public async Task GetLogs_WithAttributeFilter_FiltersLogs()
    {
        using var repositoryContext = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
        var repository = repositoryContext.Repository;
        await AddLogsToRepository(repository, [
            CreateLogRecord(time: s_testTime, message: "log1", severity: SeverityNumber.Info,
                attributes: [new KeyValuePair<string, string>("http.method", "GET")]),
            CreateLogRecord(time: s_testTime.AddMinutes(1), message: "log2", severity: SeverityNumber.Info,
                attributes: [new KeyValuePair<string, string>("http.method", "POST")])
        ]);

        var service = CreateService(repository);

        var result = await service.GetLogsAsync(resourceNames: null, traceId: null, minimumSeverity: null, limit: null, cancellationToken: CancellationToken.None, search: "@http.method:GET");

        Assert.NotNull(result);
        Assert.Equal(1, result.ReturnedCount);
    }

    [Fact]
    public async Task GetSpans_WithDurationRangeFilter_ReturnsSpansInRange()
    {
        using var repositoryContext = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
        var repository = repositoryContext.Repository;
        await AddSpansToRepository(repository, [
            CreateSpan(traceId: "trace1", spanId: "short-span", startTime: s_testTime, endTime: s_testTime.AddMilliseconds(30)),
            CreateSpan(traceId: "trace1", spanId: "mid-span", startTime: s_testTime.AddSeconds(1), endTime: s_testTime.AddSeconds(1).AddMilliseconds(75)),
            CreateSpan(traceId: "trace1", spanId: "long-span", startTime: s_testTime.AddSeconds(2), endTime: s_testTime.AddSeconds(2).AddMilliseconds(200))
        ]);

        var service = CreateService(repository);

        // Filter for spans with duration > 50ms AND < 100ms (only mid-span at 75ms matches)
        var result = await service.GetSpansAsync(resourceNames: null, traceId: null, hasError: null, limit: null, cancellationToken: CancellationToken.None, search: "duration:>50 duration:<100");

        Assert.NotNull(result);
        Assert.Equal(1, result.ReturnedCount);

        var spans = GetAllSpans(result);
        Assert.Single(spans);
        Assert.Equal("mid-span", DecodeSpanId(spans[0].SpanId));
    }

    [Fact]
    public async Task GetLogs_WithUrlSearch_MatchesExactScheme()
    {
        using var repositoryContext = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
        var repository = repositoryContext.Repository;
        await AddLogs(repository, [
            "Request to http://www.contoso.com/api completed",
            "Request to https://www.contoso.com/api completed",
            "No URL in this message"
        ]);

        var service = CreateService(repository);

        // The entire URL should be treated as a text fragment, not parsed as a qualifier
        var result = await service.GetLogsAsync(resourceNames: null, traceId: null, minimumSeverity: null, limit: null, cancellationToken: CancellationToken.None, search: "http://www.contoso.com");

        Assert.NotNull(result);
        Assert.Equal(1, result.ReturnedCount);
    }

    [Fact]
    public async Task GetSpans_WithTimestampGreaterThan_FiltersCorrectly()
    {
        using var repositoryContext = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
        var repository = repositoryContext.Repository;
        // Spans at s_testTime+1min, +2min, +3min
        await AddSpans(repository, count: 3);

        var service = CreateService(repository);

        // Filter for spans after s_testTime+1.5min (should return spans at +2min and +3min)
        var cutoff = s_testTime.AddMinutes(1).AddSeconds(30).ToString("O");
        var result = await service.GetSpansAsync(resourceNames: null, traceId: null, hasError: null, limit: null, cancellationToken: CancellationToken.None, search: $"timestamp:>{cutoff}");

        Assert.NotNull(result);
        Assert.Equal(2, result.ReturnedCount);
    }

    [Fact]
    public async Task GetSpans_WithTimestampLessThan_FiltersCorrectly()
    {
        using var repositoryContext = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
        var repository = repositoryContext.Repository;
        // Spans at s_testTime+1min, +2min, +3min
        await AddSpans(repository, count: 3);

        var service = CreateService(repository);

        // Filter for spans before s_testTime+2.5min (should return spans at +1min and +2min)
        var cutoff = s_testTime.AddMinutes(2).AddSeconds(30).ToString("O");
        var result = await service.GetSpansAsync(resourceNames: null, traceId: null, hasError: null, limit: null, cancellationToken: CancellationToken.None, search: $"timestamp:<{cutoff}");

        Assert.NotNull(result);
        Assert.Equal(2, result.ReturnedCount);
    }

    [Fact]
    public async Task GetSpans_WithTimestampGreaterThanOrEqual_FiltersCorrectly()
    {
        using var repositoryContext = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
        var repository = repositoryContext.Repository;
        // Spans at s_testTime+1min, +2min, +3min
        await AddSpans(repository, count: 3);

        var service = CreateService(repository);

        // Filter for spans at or after exactly s_testTime+2min (should return spans at +2min and +3min)
        var cutoff = s_testTime.AddMinutes(2).ToString("O");
        var result = await service.GetSpansAsync(resourceNames: null, traceId: null, hasError: null, limit: null, cancellationToken: CancellationToken.None, search: $"timestamp:>={cutoff}");

        Assert.NotNull(result);
        Assert.Equal(2, result.ReturnedCount);
    }

    [Fact]
    public async Task GetLogs_WithTimestampGreaterThan_FiltersCorrectly()
    {
        using var repositoryContext = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
        var repository = repositoryContext.Repository;
        // Logs at s_testTime, +1min, +2min
        await AddLogs(repository, ["log1", "log2", "log3"]);

        var service = CreateService(repository);

        // Filter for logs after s_testTime+0.5min (should return logs at +1min and +2min)
        var cutoff = s_testTime.AddSeconds(30).ToString("O");
        var result = await service.GetLogsAsync(resourceNames: null, traceId: null, minimumSeverity: null, limit: null, cancellationToken: CancellationToken.None, search: $"timestamp:>{cutoff}");

        Assert.NotNull(result);
        Assert.Equal(2, result.ReturnedCount);
    }

    [Fact]
    public async Task GetSpans_WithTimestampInvalidDate_Throws()
    {
        using var repositoryContext = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
        var repository = repositoryContext.Repository;
        await AddSpans(repository, count: 3);

        var service = CreateService(repository);

        var exception = await Assert.ThrowsAsync<InvalidTelemetrySearchException>(
            () => service.GetSpansAsync(resourceNames: null, traceId: null, hasError: null, limit: null, cancellationToken: CancellationToken.None, search: "timestamp:>not-a-date"));

        Assert.Equal("The search filter 'timestamp:>not-a-date' is not valid: 'not-a-date' isn't a date or a date and time, for example timestamp:>=2026-01-15T09:30:00Z.", exception.Message);
    }

    [Fact]
    public async Task RepositoryGetSpans_WithTimestampInvalidDateFilter_ReturnsNoResults()
    {
        // The Dashboard UI's filters, which can come from a page URL, go straight to the repository. An unparsable
        // value must match nothing there rather than fail the page; only the telemetry API reports it as an error.
        using var repositoryContext = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
        var repository = repositoryContext.Repository;
        await AddSpans(repository, count: 3);

        var result = await repository.GetSpansAsync(new GetSpansRequest
        {
            ResourceKeys = [],
            StartIndex = 0,
            Count = 10,
            Filters = [new FieldTelemetryFilter { Field = KnownTraceFields.TimestampField, Condition = FilterCondition.GreaterThan, Value = "not-a-date" }]
        }, CancellationToken.None);

        Assert.Equal(0, result.PagedResult.TotalItemCount);
    }

    [Fact]
    public async Task GetSpans_WithTimestampUtcSuffix_TreatedAsUtc()
    {
        using var repositoryContext = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
        var repository = repositoryContext.Repository;
        // Spans at s_testTime+1min, +2min, +3min (s_testTime is 1970-01-01T00:00:00Z)
        await AddSpans(repository, count: 3);

        var service = CreateService(repository);

        // A timestamp ending in Z is UTC and should not be adjusted.
        // s_testTime+1.5min = 1970-01-01T00:01:30Z — should match spans at +2min and +3min
        var result = await service.GetSpansAsync(resourceNames: null, traceId: null, hasError: null, limit: null, cancellationToken: CancellationToken.None, search: "timestamp:>1970-01-01T00:01:30Z");

        Assert.NotNull(result);
        Assert.Equal(2, result.ReturnedCount);
    }

    [Fact]
    public async Task GetSpans_WithTimestampNoTimezone_TreatedAsLocalTime()
    {
        using var repositoryContext = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
        var repository = repositoryContext.Repository;
        // Spans at s_testTime+1min, +2min, +3min (s_testTime is 1970-01-01T00:00:00Z)
        await AddSpans(repository, count: 3);

        var service = CreateService(repository);

        // A timestamp without Z or offset is treated as local time and converted to UTC.
        // Compute what local time corresponds to s_testTime+1.5min UTC so the filter matches the same spans.
        var utcCutoff = s_testTime.AddMinutes(1).AddSeconds(30);
        var localCutoff = utcCutoff.ToLocalTime();
        var localString = localCutoff.ToString("yyyy-MM-dd'T'HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);

        var result = await service.GetSpansAsync(resourceNames: null, traceId: null, hasError: null, limit: null, cancellationToken: CancellationToken.None, search: $"timestamp:>{localString}");

        Assert.NotNull(result);
        Assert.Equal(2, result.ReturnedCount);
    }

    [Fact]
    public async Task GetSpans_WithTimestampOffset_AdjustedToUtc()
    {
        using var repositoryContext = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
        var repository = repositoryContext.Repository;
        // Spans at s_testTime+1min, +2min, +3min (s_testTime is 1970-01-01T00:00:00Z)
        await AddSpans(repository, count: 3);

        var service = CreateService(repository);

        // A timestamp with an explicit offset is adjusted to UTC.
        // 1970-01-01T01:01:30+01:00 = 1970-01-01T00:01:30Z — should match spans at +2min and +3min
        var result = await service.GetSpansAsync(resourceNames: null, traceId: null, hasError: null, limit: null, cancellationToken: CancellationToken.None, search: "timestamp:>1970-01-01T01:01:30+01:00");

        Assert.NotNull(result);
        Assert.Equal(2, result.ReturnedCount);
    }

    [Fact]
    public async Task GetSpans_WithTimestampDateOnly_FiltersCorrectly()
    {
        using var repositoryContext = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
        var repository = repositoryContext.Repository;
        // Create spans on two different days: 1970-01-01 and 1970-01-02
        await AddSpansToRepository(repository, [
            CreateSpan(traceId: "trace1", spanId: "span1", startTime: new DateTime(1970, 1, 1, 12, 0, 0, DateTimeKind.Utc), endTime: new DateTime(1970, 1, 1, 12, 1, 0, DateTimeKind.Utc))
        ]);
        await AddSpansToRepository(repository, [
            CreateSpan(traceId: "trace2", spanId: "span2", startTime: new DateTime(1970, 1, 2, 12, 0, 0, DateTimeKind.Utc), endTime: new DateTime(1970, 1, 2, 12, 1, 0, DateTimeKind.Utc))
        ]);

        var service = CreateService(repository);

        // A date-only string (no time component) should be parsed as midnight UTC and filter correctly.
        // "1970-01-02" = midnight 1970-01-02 UTC — only the span on 1970-01-02 has a start time >= that.
        var result = await service.GetSpansAsync(resourceNames: null, traceId: null, hasError: null, limit: null, cancellationToken: CancellationToken.None, search: "timestamp:>=1970-01-02");

        Assert.NotNull(result);
        Assert.Equal(1, result.ReturnedCount);
    }

    /// <summary>
    /// Adds spans with sequential trace/span IDs to the repository. Each span is added in a separate
    /// AddTraces call so that it gets its own trace entry.
    /// </summary>
    private static async Task AddSpans(SqliteTelemetryRepository repository, int count, int startMinuteSpacing = 1)
    {
        for (var i = 1; i <= count; i++)
        {
            await AddSpansToRepository(repository, [
                CreateSpan(traceId: $"trace{i}", spanId: $"span{i}", startTime: s_testTime.AddMinutes(i * startMinuteSpacing), endTime: s_testTime.AddMinutes(i * startMinuteSpacing + 1))
            ]);
        }
    }

    /// <summary>
    /// Adds a batch of spans (as raw Span objects) to the repository under a single resource.
    /// </summary>
    private static Task AddSpansToRepository(SqliteTelemetryRepository repository, IEnumerable<Span> spans)
    {
        return AddSpansToRepository(repository, "service1", spans);
    }

    /// <summary>
    /// Adds a batch of spans (as raw Span objects) to the repository under the named resource, with instance ID "inst1".
    /// </summary>
    private static async Task AddSpansToRepository(SqliteTelemetryRepository repository, string resourceName, IEnumerable<Span> spans)
    {
        await repository.AddTracesAsync(new AddContext(), new RepeatedField<ResourceSpans>
        {
            new ResourceSpans
            {
                Resource = CreateResource(name: resourceName, instanceId: "inst1"),
                ScopeSpans =
                {
                    new ScopeSpans
                    {
                        Scope = CreateScope(),
                        Spans = { spans }
                    }
                }
            }
        });
    }

    /// <summary>
    /// Adds two traces (separate trace IDs) with OK and Error status for hasError filter tests.
    /// </summary>
    private static async Task AddTracesWithStatus(SqliteTelemetryRepository repository)
    {
        await AddSpansToRepository(repository, [
            CreateSpan(traceId: "ok-trace", spanId: "span1", startTime: s_testTime, endTime: s_testTime.AddMinutes(1), status: new Status { Code = Status.Types.StatusCode.Ok })
        ]);
        await AddSpansToRepository(repository, [
            CreateSpan(traceId: "error-trace", spanId: "span2", startTime: s_testTime.AddMinutes(2), endTime: s_testTime.AddMinutes(3), status: new Status { Code = Status.Types.StatusCode.Error })
        ]);
    }

    /// <summary>
    /// Adds log entries with the specified messages to the repository.
    /// </summary>
    private static async Task AddLogs(SqliteTelemetryRepository repository, string[] messages, SeverityNumber severity = SeverityNumber.Info)
    {
        var logRecords = new RepeatedField<LogRecord>();
        for (var i = 0; i < messages.Length; i++)
        {
            logRecords.Add(CreateLogRecord(time: s_testTime.AddMinutes(i), message: messages[i], severity: severity));
        }

        await AddLogsToRepository(repository, logRecords);
    }

    /// <summary>
    /// Adds a batch of raw LogRecord objects to the repository under a single resource.
    /// </summary>
    private static Task AddLogsToRepository(SqliteTelemetryRepository repository, RepeatedField<LogRecord> logRecords)
    {
        return AddLogsToRepository(repository, "service1", logRecords);
    }

    /// <summary>
    /// Adds a batch of raw LogRecord objects to the repository under the named resource, with instance ID "inst1".
    /// </summary>
    private static async Task AddLogsToRepository(SqliteTelemetryRepository repository, string resourceName, RepeatedField<LogRecord> logRecords)
    {
        await repository.AddLogsAsync(new AddContext(), new RepeatedField<ResourceLogs>
        {
            new ResourceLogs
            {
                Resource = CreateResource(name: resourceName, instanceId: "inst1"),
                ScopeLogs =
                {
                    new ScopeLogs
                    {
                        Scope = CreateScope("TestLogger"),
                        LogRecords = { logRecords }
                    }
                }
            }
        });
    }

    private static TelemetryApiService CreateService(SqliteTelemetryRepository repository)
    {
        return new TelemetryApiService(repository);
    }

    private static List<OtlpSpanJson> GetAllSpans(TelemetryApiResponse result)
    {
        // These tests care about which OTLP spans are returned, not the complete JSON
        // serialization shape. Assert over the structured response model so a formatting
        // change can't hide a filtering regression or create snapshot churn.
        return result.Data?.ResourceSpans?
            .SelectMany(rs => rs.ScopeSpans ?? [])
            .SelectMany(ss => ss.Spans ?? [])
            .ToList() ?? [];
    }

    [Fact]
    public async Task FollowSpansAsync_WaitsForResourceToAppear_ThenStreams()
    {
        using var repositoryContext = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
        var repository = repositoryContext.Repository;
        var service = CreateService(repository);

        // Start enumerating - MoveNextAsync will block until data arrives.
        var enumerator = service.FollowSpansAsync(["service1"], null, null, null).GetAsyncEnumerator();
        var moveNextTask = enumerator.MoveNextAsync();

        // The task should not complete yet because the resource doesn't exist.
        Assert.False(moveNextTask.IsCompleted);

        // Now add spans for the resource - this should unblock the stream.
        await AddSpans(repository, count: 1);

        Assert.True(await moveNextTask.DefaultTimeout());
        Assert.NotNull(enumerator.Current);

        await enumerator.DisposeAsync();
    }

    [Fact]
    public async Task FollowLogsAsync_WaitsForResourceToAppear_ThenStreams()
    {
        using var repositoryContext = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
        var repository = repositoryContext.Repository;
        var service = CreateService(repository);

        // Start enumerating - MoveNextAsync will block until data arrives.
        var enumerator = service.FollowLogsAsync(["service1"], null, null, null, default).GetAsyncEnumerator();
        var moveNextTask = enumerator.MoveNextAsync();

        // The task should not complete yet because the resource doesn't exist.
        Assert.False(moveNextTask.IsCompleted);

        // Now add logs for the resource - this should unblock the stream.
        await AddLogs(repository, ["hello"]);

        Assert.True(await moveNextTask.DefaultTimeout());
        Assert.NotNull(enumerator.Current);

        await enumerator.DisposeAsync();
    }

    // SpanId is serialized as lowercase hex per the OTLP/JSON spec
    // (see https://opentelemetry.io/docs/specs/otlp/#json-protobuf-encoding), and our
    // CreateSpan test helper stores the friendly identifier as the raw UTF-8 bytes of
    // the SpanId. Decode the hex back to text so assertions can compare against the
    // original identifier the test supplied.
    private static string DecodeSpanId(string? hexSpanId)
    {
        Assert.NotNull(hexSpanId);
        return Encoding.UTF8.GetString(Convert.FromHexString(hexSpanId));
    }

    [Fact]
    public async Task GetSpans_WithReplicatedResourceName_DoesNotThrow()
    {
        // When multiple replicas share the same base ResourceName, the resource resolver
        // must not throw InvalidOperationException from SingleOrDefault. It should treat
        // the ambiguous base name as unresolved and return no spans.
        using var repositoryContext = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
        var repository = repositoryContext.Repository;

        // Add two replicas of the same service with different instance IDs.
        await repository.AddTracesAsync(new AddContext(), new RepeatedField<ResourceSpans>
        {
            new ResourceSpans
            {
                Resource = CreateResource(name: "myapp", instanceId: "replica-1"),
                ScopeSpans = { new ScopeSpans { Scope = CreateScope(), Spans = { CreateSpan(traceId: "t1", spanId: "s1", startTime: s_testTime, endTime: s_testTime.AddMinutes(1)) } } }
            }
        });
        await repository.AddTracesAsync(new AddContext(), new RepeatedField<ResourceSpans>
        {
            new ResourceSpans
            {
                Resource = CreateResource(name: "myapp", instanceId: "replica-2"),
                ScopeSpans = { new ScopeSpans { Scope = CreateScope(), Spans = { CreateSpan(traceId: "t2", spanId: "s2", startTime: s_testTime.AddMinutes(2), endTime: s_testTime.AddMinutes(3)) } } }
            }
        });

        var service = CreateService(repository);

        // Querying by the base name "myapp" should not throw — it returns null (unresolved).
        var result = await service.GetSpansAsync(resourceNames: ["myapp"], traceId: null, hasError: null, limit: null, cancellationToken: CancellationToken.None);
        Assert.Null(result);
    }

    [Fact]
    public async Task GetSpans_WithCompositeResourceKey_ResolvesReplica()
    {
        // When the caller uses the composite ResourceKey string (e.g. "myapp-replica-1"),
        // the resolver should find the exact replica.
        using var repositoryContext = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
        var repository = repositoryContext.Repository;

        await repository.AddTracesAsync(new AddContext(), new RepeatedField<ResourceSpans>
        {
            new ResourceSpans
            {
                Resource = CreateResource(name: "myapp", instanceId: "replica-1"),
                ScopeSpans = { new ScopeSpans { Scope = CreateScope(), Spans = { CreateSpan(traceId: "t1", spanId: "s1", startTime: s_testTime, endTime: s_testTime.AddMinutes(1)) } } }
            }
        });
        await repository.AddTracesAsync(new AddContext(), new RepeatedField<ResourceSpans>
        {
            new ResourceSpans
            {
                Resource = CreateResource(name: "myapp", instanceId: "replica-2"),
                ScopeSpans = { new ScopeSpans { Scope = CreateScope(), Spans = { CreateSpan(traceId: "t2", spanId: "s2", startTime: s_testTime.AddMinutes(2), endTime: s_testTime.AddMinutes(3)) } } }
            }
        });

        var service = CreateService(repository);

        // The ResourceKey for the first replica. OtlpResource composes it as "name-instanceId".
        var resources = repository.GetResources();
        var replica1Key = resources.First(r => r.ResourceKey.InstanceId == "replica-1").ResourceKey.ToString();

        var result = await service.GetSpansAsync(resourceNames: [replica1Key], traceId: null, hasError: null, limit: null, cancellationToken: CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(1, result.ReturnedCount);
    }

    [Fact]
    public async Task GetSpans_WithResourceNameMatchingCompositeResourceKey_ReturnsNull()
    {
        using var repositoryContext = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
        var repository = repositoryContext.Repository;

        await repository.AddTracesAsync(new AddContext(), new RepeatedField<ResourceSpans>
        {
            new ResourceSpans
            {
                Resource = CreateResource(name: "api-1", instanceId: "standalone"),
                ScopeSpans = { new ScopeSpans { Scope = CreateScope(), Spans = { CreateSpan(traceId: "t1", spanId: "standalone", startTime: s_testTime, endTime: s_testTime.AddMinutes(1)) } } }
            },
            new ResourceSpans
            {
                Resource = CreateResource(name: "api", instanceId: "1"),
                ScopeSpans = { new ScopeSpans { Scope = CreateScope(), Spans = { CreateSpan(traceId: "t2", spanId: "replica", startTime: s_testTime.AddMinutes(2), endTime: s_testTime.AddMinutes(3)) } } }
            }
        });

        var service = CreateService(repository);

        var result = await service.GetSpansAsync(resourceNames: ["api-1"], traceId: null, hasError: null, limit: null, cancellationToken: CancellationToken.None);

        Assert.Null(result);
    }

    [Fact]
    public async Task GetSpans_WithAmbiguousCompositeResourceKey_ReturnsNull()
    {
        using var repositoryContext = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
        var repository = repositoryContext.Repository;

        await repository.AddTracesAsync(new AddContext(), new RepeatedField<ResourceSpans>
        {
            new ResourceSpans
            {
                Resource = CreateResource(name: "api-a", instanceId: "1"),
                ScopeSpans = { new ScopeSpans { Scope = CreateScope(), Spans = { CreateSpan(traceId: "t1", spanId: "first", startTime: s_testTime, endTime: s_testTime.AddMinutes(1)) } } }
            },
            new ResourceSpans
            {
                Resource = CreateResource(name: "api", instanceId: "a-1"),
                ScopeSpans = { new ScopeSpans { Scope = CreateScope(), Spans = { CreateSpan(traceId: "t2", spanId: "second", startTime: s_testTime.AddMinutes(2), endTime: s_testTime.AddMinutes(3)) } } }
            }
        });

        var service = CreateService(repository);

        var result = await service.GetSpansAsync(resourceNames: ["api-a-1"], traceId: null, hasError: null, limit: null, cancellationToken: CancellationToken.None);

        Assert.Null(result);
    }

    [Fact]
    public async Task GetSpans_WithBaseResourceNameAndMixedInstanceIds_ReturnsNull()
    {
        using var repositoryContext = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
        var repository = repositoryContext.Repository;

        await repository.AddTracesAsync(new AddContext(), new RepeatedField<ResourceSpans>
        {
            new ResourceSpans
            {
                Resource = CreateResource(name: "api", instanceId: null),
                ScopeSpans = { new ScopeSpans { Scope = CreateScope(), Spans = { CreateSpan(traceId: "t1", spanId: "singleton", startTime: s_testTime, endTime: s_testTime.AddMinutes(1)) } } }
            },
            new ResourceSpans
            {
                Resource = CreateResource(name: "api", instanceId: "1"),
                ScopeSpans = { new ScopeSpans { Scope = CreateScope(), Spans = { CreateSpan(traceId: "t2", spanId: "replica", startTime: s_testTime.AddMinutes(2), endTime: s_testTime.AddMinutes(3)) } } }
            }
        });

        var service = CreateService(repository);

        var result = await service.GetSpansAsync(resourceNames: ["api"], traceId: null, hasError: null, limit: null, cancellationToken: CancellationToken.None);

        Assert.Null(result);
    }

    [Fact]
    public async Task GetSpans_WithUniqueResourceName_ResolvesDirectly()
    {
        // When only one resource matches the base name, it should resolve directly.
        using var repositoryContext = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
        var repository = repositoryContext.Repository;

        await repository.AddTracesAsync(new AddContext(), new RepeatedField<ResourceSpans>
        {
            new ResourceSpans
            {
                Resource = CreateResource(name: "unique-service", instanceId: "inst1"),
                ScopeSpans = { new ScopeSpans { Scope = CreateScope(), Spans = { CreateSpan(traceId: "t1", spanId: "s1", startTime: s_testTime, endTime: s_testTime.AddMinutes(1)) } } }
            }
        });

        var service = CreateService(repository);

        var result = await service.GetSpansAsync(resourceNames: ["unique-service"], traceId: null, hasError: null, limit: null, cancellationToken: CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(1, result.ReturnedCount);
    }

    [Fact]
    public async Task GetSpans_WithDifferentCaseResourceName_ResolvesCaseInsensitively()
    {
        // Resource names are case-insensitive throughout the dashboard.
        using var repositoryContext = SqliteRepositoryTestHelpers.CreateTemporaryTelemetryRepository();
        var repository = repositoryContext.Repository;

        await repository.AddTracesAsync(new AddContext(), new RepeatedField<ResourceSpans>
        {
            new ResourceSpans
            {
                Resource = CreateResource(name: "myapp", instanceId: "inst1"),
                ScopeSpans = { new ScopeSpans { Scope = CreateScope(), Spans = { CreateSpan(traceId: "t1", spanId: "s1", startTime: s_testTime, endTime: s_testTime.AddMinutes(1)) } } }
            }
        });

        var service = CreateService(repository);

        var result = await service.GetSpansAsync(resourceNames: ["MYAPP"], traceId: null, hasError: null, limit: null, cancellationToken: CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(1, result.ReturnedCount);
    }
}
