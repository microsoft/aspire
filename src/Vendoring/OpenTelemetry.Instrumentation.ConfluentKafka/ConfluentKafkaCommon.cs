// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using OpenTelemetry.Trace;

namespace OpenTelemetry.Instrumentation.ConfluentKafka;

/// <summary>
/// Contains common constants and static members used by the Confluent Kafka instrumentation.
/// </summary>
/// <remarks>
/// Follows the v1.45.0 messaging semantic conventions:
/// https://github.com/open-telemetry/semantic-conventions/tree/v1.45.0/docs/messaging.
/// </remarks>
internal static class ConfluentKafkaCommon
{
    internal const string KafkaMessagingSystem = "kafka";

    /// <summary>
    /// The maximum number of UTF-16 code units recorded in the <c>kafka.message.key</c> attribute.
    /// </summary>
    internal const int MaxMessageKeyLength = 256;

    // messaging.operation.name values (system-specific operation names).
    internal const string SendOperationName = "send";
    internal const string PollOperationName = "poll";
    internal const string ProcessOperationName = "process";

    // messaging.operation.type values.
    internal const string SendOperationType = "send";
    internal const string ReceiveOperationType = "receive";
    internal const string ProcessOperationType = "process";

    internal static readonly Version SemanticConventionsVersion = new(1, 45, 0);

    internal const string InstrumentationName = "OpenTelemetry.Instrumentation.ConfluentKafka";
    internal static readonly string InstrumentationVersion = new Version(0, 6, 0, 0).ToString();
    internal static readonly string SchemaUrl = $"https://opentelemetry.io/schemas/{SemanticConventionsVersion.ToString(3)}";
    internal static readonly ActivitySource ActivitySource = new(new ActivitySourceOptions(InstrumentationName)
    {
        Version = InstrumentationVersion,
        TelemetrySchemaUrl = SchemaUrl,
    });
    internal static readonly Meter Meter = new(new MeterOptions(InstrumentationName)
    {
        Version = InstrumentationVersion,
        TelemetrySchemaUrl = SchemaUrl,
    });

    internal static readonly Histogram<double> OperationDurationHistogram = Meter.CreateHistogram(
        SemanticConventions.MetricMessagingClientOperationDuration,
        unit: "s",
        description: "Duration of messaging operation initiated by a producer or consumer client.",
        advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = [0.005, 0.01, 0.025, 0.05, 0.075, 0.1, 0.25, 0.5, 0.75, 1, 2.5, 5, 7.5, 10] });

    internal static readonly Counter<long> SentMessagesCounter = Meter.CreateCounter<long>(
        SemanticConventions.MetricMessagingClientSentMessages,
        unit: "{message}",
        description: "Number of messages producer attempted to send to the broker.");

    internal static readonly Counter<long> ConsumedMessagesCounter = Meter.CreateCounter<long>(
        SemanticConventions.MetricMessagingClientConsumedMessages,
        unit: "{message}",
        description: "Number of messages that were delivered to the application.");

    internal static readonly ConcurrentDictionary<string, Task<string?>> ClusterIdCache = new();

    internal static async Task<string?> GetOrFetchClusterIdAsync(Handle handle, string? bootstrapServers)
    {
        if (bootstrapServers is not { Length: > 0 } key)
        {
            return await FetchClusterIdAsync(handle).ConfigureAwait(false);
        }

#if NET
        var task = ClusterIdCache.GetOrAdd(key, static (_, handle) => FetchClusterIdAsync(handle), handle);
#else
        var task = ClusterIdCache.GetOrAdd(key, _ => FetchClusterIdAsync(handle));
#endif

        var result = await task.ConfigureAwait(false);

        if (result is null)
        {
            // A stale waiter must not remove a newer discovery task for the same servers.
            ClusterIdCache.TryRemove(KeyValuePair.Create(key, task));
        }

        return result;
    }

    /// <summary>
    /// Normalizes a Kafka message key to the string representation required by the
    /// <see href="https://github.com/open-telemetry/semantic-conventions/blob/v1.45.0/docs/messaging/kafka.md"><c>kafka.message.key</c> semantic convention</see>.
    /// </summary>
    /// <param name="key">The message key, which may be <see langword="null"/>.</param>
    /// <remarks>
    /// String keys longer than <see cref="MaxMessageKeyLength"/> are truncated so that a span
    /// does not keep an arbitrarily large producer-supplied key in memory until export.
    /// </remarks>
    /// <returns>
    /// The canonical string representation of <paramref name="key"/>, or <see langword="null"/>
    /// when the key is absent or has no unambiguous, canonical string form (e.g. a
    /// <see cref="byte"/> array), in which case the attribute must be omitted.
    /// </returns>
    internal static string? FormatMessageKey(object? key) => key switch
    {
        string value => TruncateMessageKey(value),
        char value => value.ToString(),
        bool value => value.ToString(),
        byte value => value.ToString(CultureInfo.InvariantCulture),
        sbyte value => value.ToString(CultureInfo.InvariantCulture),
        short value => value.ToString(CultureInfo.InvariantCulture),
        ushort value => value.ToString(CultureInfo.InvariantCulture),
        int value => value.ToString(CultureInfo.InvariantCulture),
        uint value => value.ToString(CultureInfo.InvariantCulture),
        long value => value.ToString(CultureInfo.InvariantCulture),
        ulong value => value.ToString(CultureInfo.InvariantCulture),
        float value when !float.IsNaN(value) => value.ToString("R", CultureInfo.InvariantCulture),
        double value when !double.IsNaN(value) => value.ToString("R", CultureInfo.InvariantCulture),
        decimal value => value.ToString(CultureInfo.InvariantCulture),
        Guid value => value.ToString("D"),
        DateTime value => value.ToString("O", CultureInfo.InvariantCulture),
        DateTimeOffset value => value.ToString("O", CultureInfo.InvariantCulture),
        TimeSpan value => value.ToString("c", CultureInfo.InvariantCulture),
        _ => null,
    };

    private static string TruncateMessageKey(string value)
    {
        if (value.Length <= MaxMessageKeyLength)
        {
            return value;
        }

        var length = MaxMessageKeyLength;

        // Do not split a surrogate pair at the cut.
        if (char.IsHighSurrogate(value[length - 1]))
        {
            length--;
        }

        // Substring copies, so the span does not retain the original string.
        return value.Substring(0, length);
    }

    private static async Task<string?> FetchClusterIdAsync(Handle handle)
    {
        try
        {
            using var admin = new DependentAdminClientBuilder(handle).Build();
            var result = await admin.DescribeClusterAsync(new DescribeClusterOptions { RequestTimeout = TimeSpan.FromSeconds(5) }).ConfigureAwait(false);
            return result.ClusterId;
        }
        catch (Exception ex)
        {
            ConfluentKafkaInstrumentationEventSource.Log.FailedToFetchClusterId(ex);
            return null;
        }
    }
}
