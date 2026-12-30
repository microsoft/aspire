// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Aspire.Shared.Model.Serialization;
#if !CLI
using Aspire.Dashboard.Otlp.Model.Serialization;
#endif

namespace Aspire.Otlp.Serialization;

/// <summary>
/// Source-generated JSON serializer context for OTLP and resource types.
/// Provides AOT-compatible serialization for all shared OTLP JSON types.
/// The CLI define is used to conditionally include project-specific types.
/// </summary>
/// <remarks>
/// Number handling follows the <see href="https://protobuf.dev/programming-guides/json/">ProtoJSON format</see>.
/// Integers use <see cref="ProtoJsonIntegerConverter{T}"/>. Doubles can be read from strings, and non-finite doubles
/// are represented as the strings "NaN", "Infinity" and "-Infinity".
/// </remarks>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true,
    NumberHandling = JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.AllowNamedFloatingPointLiterals,
    Converters =
    [
        typeof(ProtoJsonIntegerConverter<int>),
        typeof(ProtoJsonIntegerConverter<uint>),
        typeof(ProtoJsonIntegerConverter<long>),
        typeof(ProtoJsonIntegerConverter<ulong>)
    ])]
// Common types
[JsonSerializable(typeof(OtlpAnyValueJson))]
[JsonSerializable(typeof(OtlpArrayValueJson))]
[JsonSerializable(typeof(OtlpKeyValueListJson))]
[JsonSerializable(typeof(OtlpKeyValueJson))]
[JsonSerializable(typeof(OtlpInstrumentationScopeJson))]
[JsonSerializable(typeof(OtlpEntityRefJson))]
[JsonSerializable(typeof(OtlpResourceJson))]
[JsonSerializable(typeof(JsonNode))]
[JsonSerializable(typeof(Dictionary<string, JsonNode?>))]
[JsonSerializable(typeof(OtlpTelemetryDataJson))]
// Trace types
[JsonSerializable(typeof(OtlpResourceSpansJson))]
[JsonSerializable(typeof(OtlpScopeSpansJson))]
[JsonSerializable(typeof(OtlpSpanJson))]
[JsonSerializable(typeof(OtlpSpanEventJson))]
[JsonSerializable(typeof(OtlpSpanLinkJson))]
[JsonSerializable(typeof(OtlpSpanStatusJson))]
[JsonSerializable(typeof(OtlpExportTraceServiceRequestJson))]
// Log types
[JsonSerializable(typeof(OtlpResourceLogsJson))]
[JsonSerializable(typeof(OtlpScopeLogsJson))]
[JsonSerializable(typeof(OtlpLogRecordJson))]
[JsonSerializable(typeof(OtlpExportLogsServiceRequestJson))]
// Metric types
[JsonSerializable(typeof(OtlpResourceMetricsJson))]
[JsonSerializable(typeof(OtlpScopeMetricsJson))]
[JsonSerializable(typeof(OtlpMetricJson))]
[JsonSerializable(typeof(OtlpGaugeJson))]
[JsonSerializable(typeof(OtlpSumJson))]
[JsonSerializable(typeof(OtlpHistogramJson))]
[JsonSerializable(typeof(OtlpExponentialHistogramJson))]
[JsonSerializable(typeof(OtlpSummaryJson))]
[JsonSerializable(typeof(OtlpNumberDataPointJson))]
[JsonSerializable(typeof(OtlpHistogramDataPointJson))]
[JsonSerializable(typeof(OtlpExponentialHistogramDataPointJson))]
[JsonSerializable(typeof(OtlpExponentialHistogramBucketsJson))]
[JsonSerializable(typeof(OtlpSummaryDataPointJson))]
[JsonSerializable(typeof(OtlpValueAtQuantileJson))]
[JsonSerializable(typeof(OtlpExemplarJson))]
// Resource model types
[JsonSerializable(typeof(ResourceJson))]
// Telemetry API types
[JsonSerializable(typeof(TelemetryApiResponse))]
[JsonSerializable(typeof(TelemetryValidateTokenRequest))]
[JsonSerializable(typeof(TelemetryValidateTokenResponse))]
[JsonSerializable(typeof(ResourceInfoJson))]
[JsonSerializable(typeof(ResourceInfoJson[]))]
#if !CLI
// Dashboard-specific types
[JsonSerializable(typeof(OtlpExportTraceServiceResponseJson))]
[JsonSerializable(typeof(OtlpExportTracePartialSuccessJson))]
[JsonSerializable(typeof(OtlpExportLogsServiceResponseJson))]
[JsonSerializable(typeof(OtlpExportLogsPartialSuccessJson))]
[JsonSerializable(typeof(OtlpExportMetricsServiceRequestJson))]
[JsonSerializable(typeof(OtlpExportMetricsServiceResponseJson))]
[JsonSerializable(typeof(OtlpExportMetricsPartialSuccessJson))]
#endif
internal sealed partial class OtlpJsonSerializerContext : JsonSerializerContext
{
    // Initialize these in a static constructor so they run after the source-generated initializer for Default.
    // The order of static initializers in different files of a partial class isn't defined.
    static OtlpJsonSerializerContext()
    {
        DefaultOptions = CreateOptions(writeIndented: false);
        IndentedOptions = CreateOptions(writeIndented: true);
        DefaultContext = new(DefaultOptions);
        IndentedContext = new(IndentedOptions);
    }

    /// <summary>
    /// Gets the default serializer options for OTLP JSON serialization.
    /// </summary>
    public static JsonSerializerOptions DefaultOptions { get; }

    /// <summary>
    /// Gets the serializer options for OTLP JSON serialization with indented output.
    /// </summary>
    public static JsonSerializerOptions IndentedOptions { get; }

    /// <summary>
    /// Gets source-generated metadata bound to <see cref="DefaultOptions"/>.
    /// </summary>
    public static OtlpJsonSerializerContext DefaultContext { get; }

    /// <summary>
    /// Gets source-generated metadata bound to <see cref="IndentedOptions"/>.
    /// </summary>
    public static OtlpJsonSerializerContext IndentedContext { get; }

    // Copy the source-generated options because converters and number handling come from the options instance.
    // Options without them write int64 values as numbers and throw for non-finite doubles.
    private static JsonSerializerOptions CreateOptions(bool writeIndented) => new(Default.Options)
    {
        WriteIndented = writeIndented,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
}
