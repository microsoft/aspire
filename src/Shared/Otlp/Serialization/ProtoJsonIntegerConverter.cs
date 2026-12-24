// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Aspire.Otlp.Serialization;

/// <summary>
/// Reads and writes integers using the <see href="https://protobuf.dev/programming-guides/json/">ProtoJSON format</see>.
/// </summary>
/// <remarks>
/// ProtoJSON accepts every integer type as either a number or a string, and allows exponents and zero fractions
/// when the value is integral. For example, <c>100</c>, <c>"100"</c>, <c>1e2</c>, <c>"1e2"</c> and <c>100.0</c>
/// are all the same value. 64-bit integers are written as strings and 32-bit integers as numbers.
/// </remarks>
internal sealed class ProtoJsonIntegerConverter<T> : JsonConverter<T>
    where T : struct, IBinaryInteger<T>, IMinMaxValue<T>
{
    public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType is not (JsonTokenType.Number or JsonTokenType.String))
        {
            throw CreateException();
        }

        // Telemetry contains many timestamps and counts, almost always in plain integer form,
        // so parse those from the UTF-8 payload without allocating.
        if (!reader.HasValueSequence &&
            !reader.ValueIsEscaped &&
            T.TryParse(reader.ValueSpan, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value))
        {
            return value;
        }

        // Decimal represents every 64-bit integer exactly, unlike double.
        //
        // Known issue: decimal rounds before the integer check below, so some invalid values are accepted instead of
        // rejected. Fractions smaller than its 28 decimal places are read as zero, such as 1e-29, and an extremely long
        // fraction such as 1.000...0001 is read as 1. This is unlikely because OTLP exporters don't write fractions for
        // integer fields, and the impact is low because the result is only off by the tiny fraction that was dropped.
        // It isn't worth the complexity of checking the original digits and exponent.
        const NumberStyles DecimalStyles = NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent;
        var isDecimal = reader.TokenType == JsonTokenType.Number
            ? reader.TryGetDecimal(out var decimalValue)
            : decimal.TryParse(reader.GetString(), DecimalStyles, CultureInfo.InvariantCulture, out decimalValue);

        if (!isDecimal || !decimal.IsInteger(decimalValue))
        {
            throw CreateException();
        }

        try
        {
            return T.CreateChecked(decimalValue);
        }
        catch (OverflowException)
        {
            throw CreateException();
        }
    }

    public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options)
    {
        if (typeof(T) == typeof(long) || typeof(T) == typeof(ulong))
        {
            // 20 characters fits both long.MinValue and ulong.MaxValue.
            Span<byte> buffer = stackalloc byte[20];
            value.TryFormat(buffer, out var bytesWritten, default, CultureInfo.InvariantCulture);
            writer.WriteStringValue(buffer[..bytesWritten]);
        }
        else
        {
            writer.WriteNumberValue(long.CreateChecked(value));
        }
    }

    // The serializer adds the JSON path to the message of a JsonException thrown without one,
    // but not to a custom message, so leave the message unset to keep errors locatable.
    private static JsonException CreateException() => new();
}
