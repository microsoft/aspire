// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text;
using System.Text.Json;

namespace Aspire.Shared.DotnetWatch;

/// <summary>
/// Reads the JSON that MSBuild's <c>-getProperty</c> and <c>-getItem</c> queries print to standard output.
/// </summary>
internal static class MSBuildQueryOutput
{
    /// <summary>
    /// Finds and parses the query's JSON object in <paramref name="output"/>. Throws a <see cref="JsonException"/> when
    /// there is none.
    /// </summary>
    public static JsonDocument Parse(string output)
    {
        // The .NET CLI can print other text, such as notices, before and after the object, for example:
        //   A notice that can mention {braces}.
        //   {
        //     "Properties": {
        //       "MSBuildToolsPath": "/usr/local/share/dotnet/sdk/10.0.405"
        //     }
        //   }
        //   Another notice.
        // So the result is the first object that can be read and has "Properties" or "Items", which the objects nested in it
        // don't have. -getResultOutputFile would avoid the search, but it writes property values, which can be secrets, to
        // disk.
        var bytes = Encoding.UTF8.GetBytes(output);
        for (var start = 0; start < bytes.Length; start++)
        {
            var offset = bytes.AsSpan(start).IndexOf((byte)'{');
            if (offset < 0)
            {
                break;
            }

            start += offset;
            JsonDocument document;
            try
            {
                // Unlike JsonDocument.Parse, ParseValue reads one value and leaves what follows it alone.
                var reader = new Utf8JsonReader(bytes.AsSpan(start));
                document = JsonDocument.ParseValue(ref reader);
            }
            catch (JsonException)
            {
                // A brace in other text.
                continue;
            }

            if (document.RootElement.TryGetProperty("Properties", out _) || document.RootElement.TryGetProperty("Items", out _))
            {
                return document;
            }

            document.Dispose();
        }

        throw new JsonException("The output has no MSBuild query result.");
    }
}
