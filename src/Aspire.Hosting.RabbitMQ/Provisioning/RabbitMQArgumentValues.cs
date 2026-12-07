// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json;

namespace Aspire.Hosting.RabbitMQ.Provisioning;

/// <summary>
/// Normalizes user-supplied argument values into CLR values that RabbitMQ.Client can encode.
/// </summary>
internal static class RabbitMQArgumentValues
{
    /// <summary>
    /// Converts <see cref="JsonElement"/> values (recursively) into plain CLR values; other values are returned unchanged.
    /// </summary>
    /// <remarks>
    /// Polyglot AppHosts edit <c>AdditionalArguments</c> through DTO callbacks whose changes are written back
    /// with <c>JsonElement.Deserialize</c>. For <c>Dictionary&lt;string, object?&gt;</c>, System.Text.Json
    /// materializes each value as a <see cref="JsonElement"/>. RabbitMQ.Client's AMQP field-table encoder only
    /// accepts primitives and CLR collections, so passing a <see cref="JsonElement"/> through would fail when
    /// the queue/exchange is declared. Normalizing here also lets drift detection compare by value.
    /// </remarks>
    public static object? Normalize(object? value) => value is JsonElement element ? FromJsonElement(element) : value;

    private static object? FromJsonElement(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => element.GetString(),
        // Prefer an integral representation so values like x-max-length are sent as AMQP integers.
        JsonValueKind.Number => element.TryGetInt64(out var l) ? (object)l : element.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Array => element.EnumerateArray().Select(FromJsonElement).ToList(),
        JsonValueKind.Object => element.EnumerateObject().ToDictionary(p => p.Name, p => FromJsonElement(p.Value), StringComparer.Ordinal),
        _ => null,
    };
}
