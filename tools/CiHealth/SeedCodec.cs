// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CiHealth;

internal static class SeedCodec
{
    internal const int MaxCompressedBytes = 16 * 1024 * 1024;
    private const int MaxJsonBytes = 64 * 1024 * 1024;

    public static JsonObject Read(Stream stream, string repository, DateTimeOffset now)
    {
        var envelope = ReadGzip(stream, out var json);
        ValidateEncoding(envelope, json.Span);
        if (JsonNode.DeepEquals(envelope["schema_version"], JsonValue.Create(2)) &&
            envelope["state"] is JsonObject state && JsonNode.DeepEquals(state["schema_version"], JsonValue.Create(5)) &&
            envelope["identity"] is JsonObject identity && JsonNode.DeepEquals(identity["repository"], JsonValue.Create(repository)))
        {
            throw new InvalidDataException("This CI health seed uses a retired schema. Dispatch the default-branch CI health workflow with rebuild enabled. Archive the current seed ref and gzip first if historical retention matters.");
        }
        SeedValidation.Validate(envelope, repository, now);
        return envelope;
    }

    internal static JsonObject ReadGzip(Stream stream, out ReadOnlyMemory<byte> payload)
    {
        using var compressed = ReadBounded(stream, MaxCompressedBytes);
        var bytes = compressed.GetBuffer().AsSpan(0, (int)compressed.Length);
        if (bytes.Length < 2)
        {
            throw new EndOfStreamException("Incomplete gzip header.");
        }
        if (bytes[0] != 0x1f || bytes[1] != 0x8b)
        {
            throw new InvalidDataException("Seed is not a gzip file.");
        }
        using var gzip = new GZipStream(compressed, CompressionMode.Decompress);
        using var json = ReadBounded(gzip, MaxJsonBytes);
        // GZipStream does not necessarily report premature EOF. Every seed is
        // one member, with an ISIZE footer holding its uncompressed length.
        if (bytes.Length < 18 || BinaryPrimitives.ReadUInt32LittleEndian(bytes[^4..]) != json.Length)
        {
            throw new EndOfStreamException("Incomplete gzip seed.");
        }

        var envelope = ParseObject(json);
        payload = json.GetBuffer().AsMemory(0, (int)json.Length);
        return envelope;
    }

    private static void ValidateEncoding(JsonObject envelope, ReadOnlySpan<byte> json)
    {
        try
        {
            var claimedDigest = envelope["sha256"]?.GetValueKind() == JsonValueKind.String
                ? envelope["sha256"]!.GetValue<string>()
                : null;
            if (!string.Equals(claimedDigest, Digest(envelope), StringComparison.Ordinal))
            {
                throw new InvalidDataException("Seed checksum mismatch.");
            }
            if (json.IsEmpty || json[^1] != (byte)'\n' || !json[..^1].SequenceEqual(Canonicalize(envelope)))
            {
                throw new InvalidDataException("Seed must contain canonical JSON with a final LF.");
            }
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException)
        {
            throw new InvalidDataException("Invalid seed JSON.", error);
        }
    }

    public static void Write(Stream stream, string repository, DateTimeOffset now, JsonObject envelope)
    {
        var snapshot = (JsonObject)envelope.DeepClone();
        snapshot["sha256"] = Digest(snapshot);
        SeedValidation.Validate(snapshot, repository, now);
        WriteGzip(stream, snapshot);
    }

    internal static void WriteGzip(Stream stream, JsonObject snapshot)
    {
        var json = Canonicalize(snapshot);
        if (json.Length >= MaxJsonBytes)
        {
            throw new InvalidDataException("Seed exceeds the expanded size limit.");
        }

        using var compressed = new MemoryStream();
        using (var gzip = new GZipStream(compressed, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            gzip.Write(json);
            gzip.WriteByte((byte)'\n');
        }
        if (compressed.Length > MaxCompressedBytes)
        {
            throw new InvalidDataException("Seed exceeds the compressed size limit.");
        }
        compressed.WriteTo(stream);
    }

    internal static byte[] Canonicalize(JsonNode? value, string? omitRootKey = null)
    {
        var buffer = new StringBuilder();
        AppendValue(buffer, value, omitRootKey);
        return Encoding.ASCII.GetBytes(buffer.ToString());
    }

    private static string Digest(JsonObject envelope) =>
        Convert.ToHexStringLower(SHA256.HashData(Canonicalize(envelope, "sha256")));

    private static JsonObject ParseObject(Stream stream)
    {
        try
        {
            return JsonNode.Parse(stream) as JsonObject ?? throw new InvalidDataException("Expected a JSON seed object.");
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("Invalid seed JSON.", error);
        }
    }

    internal static MemoryStream ReadBounded(Stream source, int limit)
    {
        var result = new MemoryStream();
        Span<byte> buffer = stackalloc byte[8192];
        int count;
        while ((count = source.Read(buffer)) != 0)
        {
            if (result.Length + count > limit)
            {
                result.Dispose();
                throw new InvalidDataException($"Seed exceeds the {limit}-byte read limit.");
            }
            result.Write(buffer[..count]);
        }
        result.Position = 0;
        return result;
    }

    private static void AppendValue(StringBuilder buffer, JsonNode? value, string? omitKey = null)
    {
        if (value is null)
        {
            buffer.Append("null");
            return;
        }

        switch (value.GetValueKind())
        {
            case JsonValueKind.Object:
                buffer.Append('{');
                // Valid seed object keys are ASCII, so ordinal matches Python's code-point sort.
                var keys = value.AsObject().Select(static pair => pair.Key)
                    .Where(key => key != omitKey)
                    .Order(StringComparer.Ordinal);
                var first = true;
                foreach (var key in keys)
                {
                    if (key.Any(static character => character > 0x7f))
                    {
                        throw new InvalidDataException("Non-ASCII seed key.");
                    }
                    if (!first)
                    {
                        buffer.Append(',');
                    }
                    first = false;
                    AppendString(buffer, key);
                    buffer.Append(':');
                    AppendValue(buffer, value[key]);
                }
                buffer.Append('}');
                break;
            case JsonValueKind.Array:
                buffer.Append('[');
                var array = value.AsArray();
                for (var i = 0; i < array.Count; i++)
                {
                    if (i > 0)
                    {
                        buffer.Append(',');
                    }
                    AppendValue(buffer, array[i]);
                }
                buffer.Append(']');
                break;
            case JsonValueKind.String:
                AppendString(buffer, value.GetValue<string>());
                break;
            case JsonValueKind.Number:
                if (!long.TryParse(value.ToJsonString(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number))
                {
                    throw new InvalidDataException("Seed numbers must be signed 64-bit integers.");
                }
                buffer.Append(number.ToString(CultureInfo.InvariantCulture));
                break;
            case JsonValueKind.True:
                buffer.Append("true");
                break;
            case JsonValueKind.False:
                buffer.Append("false");
                break;
            default:
                throw new InvalidDataException("Unsupported seed JSON value.");
        }
    }

    private static void AppendString(StringBuilder buffer, string value)
    {
        buffer.Append('"');
        // Match json.dumps(ensure_ascii=True): preserve printable ASCII other
        // than quotes and backslashes, and escape non-ASCII as lowercase UTF-16 units.
        foreach (var character in value)
        {
            switch (character)
            {
                case '"': buffer.Append("\\\""); break;
                case '\\': buffer.Append("\\\\"); break;
                case '\b': buffer.Append("\\b"); break;
                case '\f': buffer.Append("\\f"); break;
                case '\n': buffer.Append("\\n"); break;
                case '\r': buffer.Append("\\r"); break;
                case '\t': buffer.Append("\\t"); break;
                case < ' ' or > '~':
                    buffer.Append("\\u").Append(((int)character).ToString("x4", CultureInfo.InvariantCulture));
                    break;
                default:
                    buffer.Append(character);
                    break;
            }
        }
        buffer.Append('"');
    }
}
