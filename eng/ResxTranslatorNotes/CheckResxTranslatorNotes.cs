// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;

// Reports neutral RESX strings without a usable translator note: a non-empty <comment> that
// mentions every {N} placeholder. It runs in every project build, locally and in CI, so
// contributors see findings before they push and CI enforces them.
//
// The check doesn't read XLF files, so OneLoc handbacks, which only change XLF files, can't affect it.
//
// Compiled by RoslynCodeTaskFactory from ResxTranslatorNotes.targets.
public class CheckResxTranslatorNotes : Task
{
    // Match .NET composite format items such as {0,-8:N2}. Consume escaped opening braces first:
    // {{0}} is literal, while {{{1:D}}} contains an item for index 1.
    // https://learn.microsoft.com/dotnet/standard/base-types/composite-formatting
    private static readonly Regex s_formatItem = new Regex(@"\{\{|\{([0-9]+) *(?:, *-?[0-9]+ *)?(?::[^{}]*)?\}");

    [Required]
    public ITaskItem[] Resources { get; set; } = Array.Empty<ITaskItem>();

    public override bool Execute()
    {
        var checkedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var resource in Resources)
        {
            var path = resource.GetMetadata("FullPath");
            // Neutral RESX files are the ones with a checked-in designer. Culture-specific RESX
            // files have none. src/Directory.Build.targets imports this check, so only src/
            // projects run it.
            if (!checkedPaths.Add(path) ||
                !File.Exists(Path.ChangeExtension(path, ".Designer.cs")))
            {
                continue;
            }

            foreach (var entry in ReadStrings(path))
            {
                var message = GetFinding(entry.Key, entry.Value, entry.Note);
                if (message is null)
                {
                    continue;
                }

                Log.LogError(
                    subcategory: null,
                    errorCode: "RESXNOTE001",
                    helpKeyword: null,
                    helpLink: "https://github.com/microsoft/aspire/blob/main/docs/contributing.md#translator-notes",
                    file: path,
                    lineNumber: entry.Line,
                    columnNumber: entry.Column,
                    endLineNumber: 0,
                    endColumnNumber: 0,
                    message: message);
            }
        }

        return !Log.HasLoggedErrors;
    }

    private static string? GetFinding(string key, string value, string note)
    {
        if (note.Length == 0)
        {
            return $"'{key}' needs a translator note. Add a non-empty <comment> that says where the text appears and what each placeholder contains.";
        }

        var missing = PlaceholderIndices(value);
        missing.ExceptWith(PlaceholderIndices(note));
        if (missing.Count == 0)
        {
            return null;
        }

        var placeholders = string.Join(", ", missing.OrderBy(index => index.Length).ThenBy(index => index, StringComparer.Ordinal).Select(index => "{" + index + "}"));
        return $"The translator note for '{key}' doesn't mention {placeholders}. Say what each placeholder contains.";
    }

    private static List<(string Key, string Value, string Note, int Line, int Column)> ReadStrings(string path)
    {
        var strings = new List<(string Key, string Value, string Note, int Line, int Column)>();

        // Preserve whitespace in values marked with xml:space="preserve".
        XDocument document;
        using (var reader = XmlReader.Create(path, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null }))
        {
            document = XDocument.Load(reader, LoadOptions.PreserveWhitespace | LoadOptions.SetLineInfo);
        }

        if (document.Root is null)
        {
            return strings;
        }

        foreach (var entry in document.Root.Elements("data"))
        {
            // Only plain strings are translated.
            var resourceType = ((string?)entry.Attribute("type") ?? "System.String").Split(',')[0];
            var key = (string?)entry.Attribute("name");
            var value = (string?)entry.Element("value");
            if (resourceType != "System.String" || entry.Attribute("mimetype") is not null || key is null || key.Length == 0 || value is null)
            {
                continue;
            }

            var lineInfo = (IXmlLineInfo)entry;
            strings.Add((key, value, ((string?)entry.Element("comment") ?? "").Trim(), lineInfo.LineNumber, lineInfo.LinePosition));
        }

        return strings;
    }

    private static HashSet<string> PlaceholderIndices(string text)
    {
        var indices = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match match in s_formatItem.Matches(text))
        {
            if (match.Groups[1].Success)
            {
                var index = match.Groups[1].Value.TrimStart('0');
                indices.Add(index.Length == 0 ? "0" : index);
            }
        }

        return indices;
    }
}
