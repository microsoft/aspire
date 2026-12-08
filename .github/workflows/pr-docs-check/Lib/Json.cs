// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Aspire.PrDocsCheck;

/// <summary>
/// Loosely typed JSON helpers. The workflow consumes raw GitHub API and gh-aw payloads whose
/// shapes are not guaranteed, so every accessor tolerates missing keys and unexpected types
/// instead of throwing.
/// </summary>
internal static class Json
{
    private static readonly JsonSerializerOptions s_indented = new()
    {
        WriteIndented = true,
        NewLine = "\n",
        // The output is read by jq and the agent, not embedded in HTML, so keep it readable.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly JsonSerializerOptions s_compact = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static JsonNode? Get(this JsonNode? node, string key)
        => node is JsonObject obj && obj.TryGetPropertyValue(key, out var value) ? value : null;

    public static bool Has(this JsonNode? node, string key)
        => node is JsonObject obj && obj.ContainsKey(key);

    /// <summary>Returns the value when it is a JSON string, otherwise <see langword="null"/>.</summary>
    public static string? AsString(this JsonNode? node)
        => node is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;

    /// <summary>Returns the string value, or "" when it is missing, empty, or not a string.</summary>
    public static string GetString(this JsonNode? node, string key) => node.Get(key).AsString() ?? "";

    public static IReadOnlyList<JsonNode?> Items(this JsonNode? node)
        => node is JsonArray array ? [.. array] : [];

    public static IReadOnlyList<JsonNode?> GetArray(this JsonNode? node, string key) => node.Get(key).Items();

    /// <summary>
    /// Returns <see langword="true"/> only for a JSON integer literal such as <c>42</c>. Booleans,
    /// strings, and numbers written with a fraction or exponent (<c>42.0</c>, <c>4.2e1</c>) are
    /// rejected so a model cannot satisfy an integer contract with an integral float.
    /// </summary>
    public static bool TryGetInteger(this JsonNode? node, out long value)
    {
        value = 0;
        if (node is not JsonValue jsonValue || jsonValue.GetValueKind() != JsonValueKind.Number)
        {
            return false;
        }

        var raw = jsonValue.ToJsonString();
        return raw.IndexOfAny(['.', 'e', 'E']) < 0
            && long.TryParse(raw, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);
    }

    /// <summary>
    /// Renders a value for a diagnostic message. Strings are shown verbatim, a missing value
    /// as <c>None</c>, booleans as <c>True</c>/<c>False</c>, and everything else as JSON.
    /// </summary>
    public static string Describe(JsonNode? node) => node switch
    {
        null => "None",
        JsonValue value when value.GetValueKind() == JsonValueKind.String => value.GetValue<string>(),
        JsonValue value when value.GetValueKind() == JsonValueKind.True => "True",
        JsonValue value when value.GetValueKind() == JsonValueKind.False => "False",
        _ => node.ToJsonString(s_compact),
    };

    /// <summary>
    /// Converts a value to display text the way a free-form agent field is read: missing, false,
    /// zero, and empty values become "", strings are returned verbatim, and other values are
    /// rendered with <see cref="Describe"/>.
    /// </summary>
    public static string ToText(JsonNode? node) => IsTruthy(node) ? Describe(node) : "";

    public static bool IsTruthy(JsonNode? node) => node switch
    {
        null => false,
        JsonArray array => array.Count > 0,
        JsonObject obj => obj.Count > 0,
        JsonValue value => value.GetValueKind() switch
        {
            JsonValueKind.String => value.GetValue<string>().Length > 0,
            JsonValueKind.False or JsonValueKind.Null => false,
            JsonValueKind.Number => value.GetValue<double>() != 0,
            _ => true,
        },
        _ => true,
    };

    public static JsonNode? ParseFile(string path) => JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8));

    public static string Serialize(JsonNode? node, bool indented = true)
        => node is null ? "null" : node.ToJsonString(indented ? s_indented : s_compact);

    /// <summary>Writes indented JSON followed by a trailing newline.</summary>
    public static void WriteFile(string path, JsonNode? node)
        => File.WriteAllText(path, Serialize(node) + "\n", new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

    /// <summary>Returns a deep copy with object keys sorted ordinally at every level.</summary>
    public static JsonNode? SortKeys(JsonNode? node) => node switch
    {
        JsonObject obj => new JsonObject(obj
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => KeyValuePair.Create(pair.Key, SortKeys(pair.Value)))),
        JsonArray array => new JsonArray([.. array.Select(SortKeys)]),
        _ => node?.DeepClone(),
    };
}

/// <summary>Text helpers shared by the commands.</summary>
internal static class Text
{
    /// <summary>
    /// Splits text into lines on every line boundary recognized by Unicode-aware line splitters
    /// (\n, \r, \r\n, \v, \f, \x1c-\x1e, \x85, \u2028, \u2029), without returning a trailing empty
    /// line. GitHub patches and gh-aw JSONL payloads are scanned line by line, so a stray separator
    /// must not merge two lines.
    /// </summary>
    public static List<string> SplitLines(string text)
    {
        var lines = new List<string>();
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c is '\n' or '\r' or '\v' or '\f' or '\x1c' or '\x1d' or '\x1e' or '\x85' or '\u2028' or '\u2029')
            {
                lines.Add(text[start..i]);
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                {
                    i++;
                }

                start = i + 1;
            }
        }

        if (start < text.Length)
        {
            lines.Add(text[start..]);
        }

        return lines;
    }

    /// <summary>Takes <c>text[start..end]</c> without splitting a surrogate pair.</summary>
    public static string Slice(string text, int start, int end)
    {
        start = Math.Clamp(start, 0, text.Length);
        end = Math.Clamp(end, start, text.Length);
        if (start > 0 && start < text.Length && char.IsLowSurrogate(text[start]))
        {
            start--;
        }

        if (end > 0 && end < text.Length && char.IsLowSurrogate(text[end]))
        {
            end++;
        }

        return text[start..end];
    }

    /// <summary>Upper-cases the first character and lower-cases the rest.</summary>
    public static string Capitalize(string text)
        => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..].ToLowerInvariant();

    /// <summary>Reads a text file and normalizes CRLF and CR line endings to LF.</summary>
    public static string ReadNormalized(string path)
        => File.ReadAllText(path, Encoding.UTF8).Replace("\r\n", "\n").Replace('\r', '\n');

    public static void WriteUtf8(string path, string contents)
        => File.WriteAllText(path, contents, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

    /// <summary>Writes a line terminated with LF on every platform; workflow shells read app output line by line.</summary>
    public static void WriteLine(TextWriter writer, string value) => writer.Write(value + "\n");
}
