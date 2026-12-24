// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Buffers;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Aspire.Otlp.Serialization;

/// <summary>
/// Represents any type of attribute value following the OTLP protojson format.
/// Only one value property should be set at a time (oneof semantics).
/// </summary>
internal sealed class OtlpAnyValueJson
{
    /// <summary>
    /// String value.
    /// </summary>
    [JsonPropertyName("stringValue")]
    public string? StringValue { get; set; }

    /// <summary>
    /// Boolean value.
    /// </summary>
    [JsonPropertyName("boolValue")]
    public bool? BoolValue { get; set; }

    /// <summary>
    /// Integer value. Serialized as string per protojson spec for int64.
    /// </summary>
    [JsonPropertyName("intValue")]
    [JsonConverter(typeof(ProtoJsonInt64Converter))]
    public long? IntValue { get; set; }

    /// <summary>
    /// Double value. <see href="https://protobuf.dev/programming-guides/json/#format">ProtoJSON</see>
    /// represents non-finite doubles as the strings "NaN", "Infinity", and "-Infinity".
    /// </summary>
    [JsonPropertyName("doubleValue")]
    [JsonNumberHandling(JsonNumberHandling.AllowNamedFloatingPointLiterals | JsonNumberHandling.AllowReadingFromString)]
    public double? DoubleValue { get; set; }

    /// <summary>
    /// Array value.
    /// </summary>
    [JsonPropertyName("arrayValue")]
    public OtlpArrayValueJson? ArrayValue { get; set; }

    /// <summary>
    /// Key-value list value.
    /// </summary>
    [JsonPropertyName("kvlistValue")]
    public OtlpKeyValueListJson? KvlistValue { get; set; }

    /// <summary>
    /// Bytes value. Serialized as base64 per protojson spec.
    /// </summary>
    [JsonPropertyName("bytesValue")]
    public string? BytesValue { get; set; }
}

/// <summary>
/// Reads ProtoJSON int64 values and writes them as strings.
/// </summary>
internal sealed class ProtoJsonInt64Converter : JsonConverter<long?>
{
    public override long? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return null;
        }

        if (!ProtoJsonIntegerParser.TryReadInteger(ref reader, out var value) ||
            value < long.MinValue ||
            value > long.MaxValue)
        {
            throw new JsonException("The value is outside the range of an int64 or is not an integer.");
        }

        return (long)value;
    }

    public override void Write(Utf8JsonWriter writer, long? value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(value!.Value.ToString(CultureInfo.InvariantCulture));
    }
}

/// <summary>
/// Reads ProtoJSON uint64 values and writes them as strings.
/// </summary>
internal sealed class ProtoJsonUInt64Converter : JsonConverter<ulong?>
{
    public override ulong? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return null;
        }

        if (!ProtoJsonIntegerParser.TryReadInteger(ref reader, out var value) ||
            value < BigInteger.Zero ||
            value > ulong.MaxValue)
        {
            throw new JsonException("The value is outside the range of a uint64 or is not an integer.");
        }

        return (ulong)value;
    }

    public override void Write(Utf8JsonWriter writer, ulong? value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(value!.Value.ToString(CultureInfo.InvariantCulture));
    }
}

/// <summary>
/// Reads and writes arrays of ProtoJSON uint64 values.
/// </summary>
internal sealed class ProtoJsonUInt64ArrayConverter : JsonConverter<ulong[]?>
{
    public override ulong[]? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return null;
        }

        if (reader.TokenType != JsonTokenType.StartArray)
        {
            throw new JsonException("Expected an array of uint64 values.");
        }

        var values = new List<ulong>();
        var converter = new ProtoJsonUInt64Converter();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            var value = converter.Read(ref reader, typeof(ulong?), options);
            if (value is null)
            {
                throw new JsonException("Array elements cannot be null.");
            }

            values.Add(value.Value);
        }

        if (reader.TokenType != JsonTokenType.EndArray)
        {
            throw new JsonException("Unexpected end of uint64 array.");
        }

        return [.. values];
    }

    public override void Write(Utf8JsonWriter writer, ulong[]? values, JsonSerializerOptions options)
    {
        if (values is null)
        {
            writer.WriteNullValue();
            return;
        }

        writer.WriteStartArray();
        foreach (var value in values)
        {
            writer.WriteStringValue(value.ToString(CultureInfo.InvariantCulture));
        }

        writer.WriteEndArray();
    }
}

/// <summary>
/// Reads ProtoJSON uint32 values.
/// </summary>
internal sealed class ProtoJsonUInt32Converter : JsonConverter<uint>
{
    public override bool HandleNull => true;

    public override uint Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return 0;
        }

        if (!ProtoJsonIntegerParser.TryReadInteger(ref reader, out var value) ||
            value < uint.MinValue ||
            value > uint.MaxValue)
        {
            throw new JsonException("The value is outside the range of a uint32 or is not an integer.");
        }

        return (uint)value;
    }

    public override void Write(Utf8JsonWriter writer, uint value, JsonSerializerOptions options)
    {
        writer.WriteNumberValue(value);
    }
}

/// <summary>
/// Reads nullable ProtoJSON uint32 values.
/// </summary>
internal sealed class ProtoJsonNullableUInt32Converter : JsonConverter<uint?>
{
    public override uint? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return null;
        }

        if (!ProtoJsonIntegerParser.TryReadInteger(ref reader, out var value) ||
            value < uint.MinValue ||
            value > uint.MaxValue)
        {
            throw new JsonException("The value is outside the range of a uint32 or is not an integer.");
        }

        return (uint)value;
    }

    public override void Write(Utf8JsonWriter writer, uint? value, JsonSerializerOptions options)
    {
        writer.WriteNumberValue(value!.Value);
    }
}

/// <summary>
/// Reads ProtoJSON int32 values.
/// </summary>
internal sealed class ProtoJsonInt32Converter : JsonConverter<int>
{
    public override bool HandleNull => true;

    public override int Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return 0;
        }

        if (!ProtoJsonIntegerParser.TryReadInteger(ref reader, out var value) ||
            value < int.MinValue ||
            value > int.MaxValue)
        {
            throw new JsonException("The value is outside the range of an int32 or is not an integer.");
        }

        return (int)value;
    }

    public override void Write(Utf8JsonWriter writer, int value, JsonSerializerOptions options)
    {
        writer.WriteNumberValue(value);
    }
}

/// <summary>
/// Reads nullable ProtoJSON int32 values.
/// </summary>
internal sealed class ProtoJsonNullableInt32Converter : JsonConverter<int?>
{
    public override int? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return null;
        }

        if (!ProtoJsonIntegerParser.TryReadInteger(ref reader, out var value) ||
            value < int.MinValue ||
            value > int.MaxValue)
        {
            throw new JsonException("The value is outside the range of an int32 or is not an integer.");
        }

        return (int)value;
    }

    public override void Write(Utf8JsonWriter writer, int? value, JsonSerializerOptions options)
    {
        writer.WriteNumberValue(value!.Value);
    }
}

/// <summary>
/// Parses integral ProtoJSON number and string forms.
/// </summary>
internal static class ProtoJsonIntegerParser
{
    public static bool TryReadInteger(ref Utf8JsonReader reader, out BigInteger value)
    {
        value = BigInteger.Zero;
        if (reader.TokenType is not (JsonTokenType.Number or JsonTokenType.String))
        {
            return false;
        }

        var text = reader.TokenType == JsonTokenType.String
            ? reader.GetString()
            : reader.HasValueSequence
                ? Encoding.UTF8.GetString(reader.ValueSequence.ToArray())
                : Encoding.UTF8.GetString(reader.ValueSpan);

        return text is not null && TryParseInteger(text, out value);
    }

    private static bool TryParseInteger(string text, out BigInteger value)
    {
        value = BigInteger.Zero;

        // ProtoJSON integer fields can be strings or numbers; numeric forms like 100.0 and 1e2
        // are valid when they represent an integer. See https://protobuf.dev/programming-guides/json/#representation-of-each-type.
        var index = 0;
        var negative = false;
        if (index < text.Length && text[index] is '+' or '-')
        {
            negative = text[index] == '-';
            index++;
        }

        var digits = new StringBuilder(text.Length);
        var fractionalDigits = 0;
        var hasDigits = false;
        while (index < text.Length && char.IsAsciiDigit(text[index]))
        {
            digits.Append(text[index++]);
            hasDigits = true;
        }

        if (index < text.Length && text[index] == '.')
        {
            index++;
            while (index < text.Length && char.IsAsciiDigit(text[index]))
            {
                digits.Append(text[index++]);
                fractionalDigits++;
                hasDigits = true;
            }
        }

        var exponent = 0;
        if (index < text.Length && text[index] is 'e' or 'E')
        {
            index++;
            var exponentStart = index;
            if (index < text.Length && text[index] is '+' or '-')
            {
                index++;
            }

            var exponentDigitsStart = index;
            while (index < text.Length && char.IsAsciiDigit(text[index]))
            {
                index++;
            }

            if (exponentDigitsStart == index ||
                !int.TryParse(text.AsSpan(exponentStart, index - exponentStart), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out exponent))
            {
                return false;
            }

        }

        if (!hasDigits || index != text.Length)
        {
            return false;
        }

        var digitText = digits.ToString().TrimStart('0');
        if (digitText.Length == 0)
        {
            return true;
        }

        var shift = (long)exponent - fractionalDigits;
        if (shift < 0)
        {
            var digitsToRemove = -shift;
            if (digitsToRemove > digitText.Length)
            {
                return false;
            }

            var digitsToRemoveCount = (int)digitsToRemove;
            for (var i = digitText.Length - digitsToRemoveCount; i < digitText.Length; i++)
            {
                if (digitText[i] != '0')
                {
                    return false;
                }
            }

            digitText = digitText[..^digitsToRemoveCount];
        }
        else if (digitText.Length + shift > 20)
        {
            return false;
        }

        if (digitText.Length > 20)
        {
            return false;
        }

        if (digitText.Length == 0)
        {
            return true;
        }

        if (!BigInteger.TryParse(digitText, NumberStyles.None, CultureInfo.InvariantCulture, out value))
        {
            return false;
        }

        if (shift > 0)
        {
            value *= BigInteger.Pow(10, (int)shift);
        }

        if (negative)
        {
            value = -value;
        }

        return true;
    }
}

/// <summary>
/// Represents an array of AnyValue messages.
/// </summary>
internal sealed class OtlpArrayValueJson
{
    /// <summary>
    /// Array of values.
    /// </summary>
    [JsonPropertyName("values")]
    public OtlpAnyValueJson[]? Values { get; set; }
}

/// <summary>
/// Represents a list of KeyValue messages.
/// </summary>
internal sealed class OtlpKeyValueListJson
{
    /// <summary>
    /// Collection of key/value pairs.
    /// </summary>
    [JsonPropertyName("values")]
    public OtlpKeyValueJson[]? Values { get; set; }
}

/// <summary>
/// Represents a key-value pair used to store attributes.
/// </summary>
internal sealed class OtlpKeyValueJson
{
    /// <summary>
    /// The key name of the pair.
    /// </summary>
    [JsonPropertyName("key")]
    public string? Key { get; set; }

    /// <summary>
    /// The value of the pair.
    /// </summary>
    [JsonPropertyName("value")]
    public OtlpAnyValueJson? Value { get; set; }
}

/// <summary>
/// Represents the combined telemetry data in OTLP JSON format.
/// This type can contain logs, traces, and/or metrics data.
/// </summary>
internal sealed class OtlpTelemetryDataJson
{
    /// <summary>
    /// An array of ResourceSpans.
    /// </summary>
    [JsonPropertyName("resourceSpans")]
    public OtlpResourceSpansJson[]? ResourceSpans { get; set; }

    /// <summary>
    /// An array of ResourceLogs.
    /// </summary>
    [JsonPropertyName("resourceLogs")]
    public OtlpResourceLogsJson[]? ResourceLogs { get; set; }

    /// <summary>
    /// An array of ResourceMetrics.
    /// </summary>
    [JsonPropertyName("resourceMetrics")]
    public OtlpResourceMetricsJson[]? ResourceMetrics { get; set; }
}

/// <summary>
/// Represents instrumentation scope information.
/// </summary>
internal sealed class OtlpInstrumentationScopeJson
{
    /// <summary>
    /// A name denoting the instrumentation scope.
    /// </summary>
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    /// <summary>
    /// The version of the instrumentation scope.
    /// </summary>
    [JsonPropertyName("version")]
    public string? Version { get; set; }

    /// <summary>
    /// Additional attributes that describe the scope.
    /// </summary>
    [JsonPropertyName("attributes")]
    public OtlpKeyValueJson[]? Attributes { get; set; }

    /// <summary>
    /// The number of attributes that were discarded.
    /// </summary>
    [JsonPropertyName("droppedAttributesCount")]
    [JsonConverter(typeof(ProtoJsonUInt32Converter))]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public uint DroppedAttributesCount { get; set; }
}

/// <summary>
/// Represents a reference to an entity.
/// </summary>
internal sealed class OtlpEntityRefJson
{
    /// <summary>
    /// The Schema URL, if known.
    /// </summary>
    [JsonPropertyName("schemaUrl")]
    public string? SchemaUrl { get; set; }

    /// <summary>
    /// Defines the type of the entity.
    /// </summary>
    [JsonPropertyName("type")]
    public string? Type { get; set; }

    /// <summary>
    /// Attribute keys that identify the entity.
    /// </summary>
    [JsonPropertyName("idKeys")]
    public string[]? IdKeys { get; set; }

    /// <summary>
    /// Descriptive (non-identifying) attribute keys of the entity.
    /// </summary>
    [JsonPropertyName("descriptionKeys")]
    public string[]? DescriptionKeys { get; set; }
}
