// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace Aspire.Cli.Backchannel;

/// <summary>
/// Reads and writes <see cref="EventId"/> values of AppHost log entries.
/// </summary>
/// <remarks>
/// <see cref="EventId"/> exposes its ID and name only through read-only properties, so the default deserializer leaves
/// the ID at 0. AppHosts send it in one of two shapes, depending on the serializer that the AppHost's backchannel uses:
/// <code>
/// {"Id":7190,"Name":"ResourceWatch.InvalidDefaultEnabled"}   // .NET AppHost (StreamJsonRpc's Newtonsoft.Json formatter)
/// {"id":7190,"name":"ResourceWatch.InvalidDefaultEnabled"}   // native AppHost server (camel case)
/// </code>
/// The name can be <c>null</c> or missing, and unknown properties are ignored.
/// </remarks>
internal sealed class EventIdJsonConverter : JsonConverter<EventId>
{
    public override EventId Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return default;
        }

        if (reader.TokenType != JsonTokenType.StartObject)
        {
            throw new JsonException($"Unexpected token type for EventId: {reader.TokenType}");
        }

        var id = 0;
        string? name = null;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                return new EventId(id, name);
            }

            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                throw new JsonException($"Unexpected token type in EventId: {reader.TokenType}");
            }

            var propertyName = reader.GetString();
            reader.Read();
            if (string.Equals(propertyName, "id", StringComparison.OrdinalIgnoreCase))
            {
                id = reader.GetInt32();
            }
            else if (string.Equals(propertyName, "name", StringComparison.OrdinalIgnoreCase))
            {
                name = reader.TokenType == JsonTokenType.Null ? null : reader.GetString();
            }
            else
            {
                reader.Skip();
            }
        }

        throw new JsonException("Incomplete EventId.");
    }

    public override void Write(Utf8JsonWriter writer, EventId value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        writer.WriteNumber(options.PropertyNamingPolicy?.ConvertName(nameof(EventId.Id)) ?? nameof(EventId.Id), value.Id);
        writer.WriteString(options.PropertyNamingPolicy?.ConvertName(nameof(EventId.Name)) ?? nameof(EventId.Name), value.Name);
        writer.WriteEndObject();
    }
}
