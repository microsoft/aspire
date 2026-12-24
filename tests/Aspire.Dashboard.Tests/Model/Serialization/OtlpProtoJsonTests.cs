// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json;
using Aspire.Dashboard.Otlp.Http;
using Aspire.Dashboard.Otlp.Model.Serialization;
using Aspire.Otlp.Serialization;
using OpenTelemetry.Proto.Collector.Logs.V1;
using OpenTelemetry.Proto.Collector.Metrics.V1;
using Xunit;

namespace Aspire.Dashboard.Tests.Model.Serialization;

/// <summary>
/// Tests that OTLP JSON follows the ProtoJSON format. See https://protobuf.dev/programming-guides/json/.
/// </summary>
public class OtlpProtoJsonTests
{
    [Theory]
    [InlineData("100", 100)]
    [InlineData("\"100\"", 100)]
    [InlineData("100.0", 100)]
    [InlineData("1e2", 100)]
    [InlineData("\"1E+2\"", 100)]
    [InlineData("\"1\\u0030\"", 10)]
    [InlineData("-9223372036854775808", long.MinValue)]
    [InlineData("\"9223372036854775807\"", long.MaxValue)]
    [InlineData("9223372036854775807.0", long.MaxValue)]
    public void Deserialize_Int64_ReadsIntegralForms(string value, long expected)
    {
        var result = JsonSerializer.Deserialize($$"""{"intValue":{{value}}}""", OtlpJsonSerializerContext.Default.OtlpAnyValueJson);

        Assert.Equal(expected, result!.IntValue);
    }

    [Theory]
    [InlineData("1.5")]
    [InlineData("\"1.5\"")]
    [InlineData("1e-1")]
    [InlineData("\"1e-1\"")]
    [InlineData("9223372036854775808")]
    [InlineData("\"9223372036854775808\"")]
    [InlineData("-9223372036854775809")]
    [InlineData("\"-9223372036854775809\"")]
    [InlineData("1e99999")]
    [InlineData("\"1e99999\"")]
    [InlineData("1e")]
    [InlineData("\"1e\"")]
    [InlineData("\"1e+\"")]
    [InlineData("\"e2\"")]
    [InlineData("\"\"")]
    [InlineData("\" 1\"")]
    [InlineData("\"NaN\"")]
    [InlineData("true")]
    public void Deserialize_Int64_InvalidValue_Throws(string value)
    {
        Assert.Throws<JsonException>(() =>
            JsonSerializer.Deserialize($$"""{"intValue":{{value}}}""", OtlpJsonSerializerContext.Default.OtlpAnyValueJson));
    }

    [Theory]
    [InlineData("-2147483648", int.MinValue)]
    [InlineData("\"2147483647\"", int.MaxValue)]
    [InlineData("2.147483647e9", int.MaxValue)]
    public void Deserialize_Int32_ReadsBoundaryValues(string value, int expected)
    {
        var result = JsonSerializer.Deserialize($$"""{"severityNumber":{{value}}}""", OtlpJsonSerializerContext.Default.OtlpLogRecordJson);

        Assert.Equal(expected, result!.SeverityNumber);
    }

    [Theory]
    [InlineData("2147483648")]
    [InlineData("\"2147483648\"")]
    [InlineData("-2147483649")]
    [InlineData("\"-2147483649\"")]
    public void Deserialize_Int32_OutOfRange_Throws(string value)
    {
        Assert.Throws<JsonException>(() =>
            JsonSerializer.Deserialize($$"""{"severityNumber":{{value}}}""", OtlpJsonSerializerContext.Default.OtlpLogRecordJson));
    }

    [Theory]
    [InlineData("4294967295", uint.MaxValue)]
    [InlineData("\"1e2\"", 100u)]
    [InlineData("null", null)]
    public void Deserialize_UInt32_ReadsValue(string value, uint? expected)
    {
        var result = JsonSerializer.Deserialize($$"""{"flags":{{value}}}""", OtlpJsonSerializerContext.Default.OtlpSpanJson);

        Assert.Equal(expected, result!.Flags);
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("\"-1\"")]
    [InlineData("4294967296")]
    [InlineData("\"4294967296\"")]
    public void Deserialize_UInt32_OutOfRange_Throws(string value)
    {
        Assert.Throws<JsonException>(() =>
            JsonSerializer.Deserialize($$"""{"flags":{{value}}}""", OtlpJsonSerializerContext.Default.OtlpSpanJson));
    }

    [Fact]
    public void Deserialize_UInt64Array_ReadsMixedForms()
    {
        var result = JsonSerializer.Deserialize(
            """{"bucketCounts":[1,"2",3e0,"4e1",18446744073709551615]}""",
            OtlpJsonSerializerContext.Default.OtlpHistogramDataPointJson);

        Assert.Equal([1UL, 2UL, 3UL, 40UL, ulong.MaxValue], result!.BucketCounts!);
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("\"-1\"")]
    [InlineData("18446744073709551616")]
    [InlineData("\"18446744073709551616\"")]
    public void Deserialize_UInt64_OutOfRange_Throws(string value)
    {
        Assert.Throws<JsonException>(() =>
            JsonSerializer.Deserialize($$"""{"count":{{value}}}""", OtlpJsonSerializerContext.Default.OtlpHistogramDataPointJson));
    }

    [Fact]
    public void Deserialize_UInt64Array_NullElement_Throws()
    {
        // ProtoJSON allows null for a field, but not for an element of a repeated field.
        Assert.Throws<JsonException>(() =>
            JsonSerializer.Deserialize("""{"bucketCounts":[null]}""", OtlpJsonSerializerContext.Default.OtlpHistogramDataPointJson));
    }

    [Fact]
    public void DeserializeJson_NullMetricScalars_UsesProtobufDefaults()
    {
        var request = OtlpJsonConverters.DeserializeJson<ExportMetricsServiceRequest>("""
            {
              "resourceMetrics": [
                {
                  "resource": { "droppedAttributesCount": null },
                  "scopeMetrics": [
                    {
                      "scope": { "droppedAttributesCount": null },
                      "metrics": [
                        { "sum": { "isMonotonic": null, "aggregationTemporality": null, "dataPoints": [{ "asInt": "1", "flags": null }] } },
                        { "exponentialHistogram": { "dataPoints": [{ "scale": null, "zeroThreshold": null, "flags": null, "positive": { "offset": null, "bucketCounts": null } }] } },
                        { "summary": { "dataPoints": [{ "sum": null, "flags": null, "quantileValues": [{ "quantile": null, "value": null }] }] } }
                      ]
                    }
                  ]
                }
              ]
            }
            """);

        var metrics = Assert.Single(Assert.Single(request!.ResourceMetrics).ScopeMetrics).Metrics;
        Assert.Collection(metrics,
            metric =>
            {
                Assert.False(metric.Sum.IsMonotonic);
                Assert.Equal(1, Assert.Single(metric.Sum.DataPoints).AsInt);
            },
            metric =>
            {
                var dataPoint = Assert.Single(metric.ExponentialHistogram.DataPoints);
                Assert.Equal(0, dataPoint.Scale);
                Assert.Equal(0, dataPoint.ZeroThreshold);
                Assert.Equal(0, dataPoint.Positive.Offset);
            },
            metric =>
            {
                var dataPoint = Assert.Single(metric.Summary.DataPoints);
                Assert.Equal(0, dataPoint.Sum);
                var quantileValue = Assert.Single(dataPoint.QuantileValues);
                Assert.Equal(0, quantileValue.Quantile);
                Assert.Equal(0, quantileValue.Value);
            });
    }

    [Theory]
    [InlineData("+/8=", new byte[] { 0xfb, 0xff })]
    [InlineData("+/8", new byte[] { 0xfb, 0xff })]
    [InlineData("-_8=", new byte[] { 0xfb, 0xff })]
    [InlineData("-_8", new byte[] { 0xfb, 0xff })]
    [InlineData("AQID\\n", new byte[] { 0x01, 0x02, 0x03 })]
    [InlineData("", new byte[0])]
    public void DeserializeJson_BytesValue_ReadsBase64Variants(string value, byte[] expected)
    {
        var request = OtlpJsonConverters.DeserializeJson<ExportLogsServiceRequest>(CreateBytesLogJson(value));

        var logRecord = Assert.Single(Assert.Single(Assert.Single(request!.ResourceLogs).ScopeLogs).LogRecords);
        Assert.Equal(expected, logRecord.Body.BytesValue.ToByteArray());
    }

    [Theory]
    [InlineData("A")]
    [InlineData("A!==")]
    public void DeserializeJson_BytesValue_InvalidBase64_Throws(string value)
    {
        Assert.Throws<FormatException>(() => OtlpJsonConverters.DeserializeJson<ExportLogsServiceRequest>(CreateBytesLogJson(value)));
    }

    [Fact]
    public void Serialize_AllContexts_WriteProtoJsonNumbers()
    {
        var dataPoint = new OtlpNumberDataPointJson
        {
            TimeUnixNano = ulong.MaxValue,
            AsInt = long.MinValue,
            AsDouble = double.NaN,
            Flags = 1
        };
        const string Expected = """{"timeUnixNano":"18446744073709551615","asDouble":"NaN","asInt":"-9223372036854775808","flags":1}""";

        Assert.Equal(Expected, JsonSerializer.Serialize(dataPoint, OtlpJsonSerializerContext.Default.OtlpNumberDataPointJson));
        Assert.Equal(Expected, JsonSerializer.Serialize(dataPoint, OtlpJsonSerializerContext.DefaultContext.OtlpNumberDataPointJson));
        Assert.Equal(
            """
            {
              "timeUnixNano": "18446744073709551615",
              "asDouble": "NaN",
              "asInt": "-9223372036854775808",
              "flags": 1
            }
            """,
            JsonSerializer.Serialize(dataPoint, OtlpJsonSerializerContext.IndentedContext.OtlpNumberDataPointJson),
            ignoreLineEndingDifferences: true);
    }

    [Fact]
    public void Serialize_RejectedCount_WritesString()
    {
        var json = JsonSerializer.Serialize(
            new OtlpExportTracePartialSuccessJson { RejectedSpans = 3 },
            OtlpJsonSerializerContext.Default.OtlpExportTracePartialSuccessJson);

        Assert.Equal("""{"rejectedSpans":"3"}""", json);
    }

    private static string CreateBytesLogJson(string value) =>
        $$$"""{"resourceLogs":[{"scopeLogs":[{"logRecords":[{"body":{"bytesValue":"{{{value}}}"}}]}]}]}""";
}
