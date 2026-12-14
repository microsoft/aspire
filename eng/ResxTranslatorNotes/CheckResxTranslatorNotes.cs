// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;

// Reports neutral RESX strings without a usable translator note: a non-empty <comment> that
// mentions every {N} placeholder. This is the same rule PR CI applies to changed strings with
// eng/scripts/check-resx-translator-notes.cs, but it runs in every build so contributors see it
// before they push.
//
// The build has no reliable Git history to diff against (shallow clones, source tarballs, unknown
// target branch), so existing strings without notes are listed in a baseline with a hash of their
// English value. A string is exempt only while its value still matches, so changing the English
// text of a baselined string requires a note, just like a new string. The check doesn't read XLF
// files, so OneLoc handbacks, which only change XLF files, can't affect it.
//
// Compiled by RoslynCodeTaskFactory from ResxTranslatorNotes.targets.
public class CheckResxTranslatorNotes : Task
{
    // Match .NET composite format items such as {0,-8:N2}. Consume escaped opening braces first:
    // {{0}} is literal, while {{{1:D}}} contains an item for index 1. Keep in sync with
    // eng/scripts/check-resx-translator-notes.cs.
    // https://learn.microsoft.com/dotnet/standard/base-types/composite-formatting
    private static readonly Regex s_formatItem = new Regex(@"\{\{|\{([0-9]+) *(?:, *-?[0-9]+ *)?(?::[^{}]*)?\}");

    [Required]
    public ITaskItem[] Resources { get; set; } = Array.Empty<ITaskItem>();

    [Required]
    public string RepositoryRoot { get; set; } = "";

    public string BaselineFile { get; set; } = "";

    public override bool Execute()
    {
        var baseline = ReadBaseline();
        var sourceRoot = Path.Combine(Path.GetFullPath(RepositoryRoot), "src") + Path.DirectorySeparatorChar;
        var checkedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var resource in Resources)
        {
            var path = resource.GetMetadata("FullPath");
            // Match the CI check: neutral RESX files under src/ are the ones with a checked-in
            // designer (see Directory.Build.targets). Culture-specific RESX files have none.
            if (!checkedPaths.Add(path) ||
                !path.StartsWith(sourceRoot, StringComparison.OrdinalIgnoreCase) ||
                !File.Exists(Path.ChangeExtension(path, ".Designer.cs")))
            {
                continue;
            }

            foreach (var entry in ReadStrings(path))
            {
                var message = GetFinding(entry.Key, entry.Value, entry.Note);
                if (message is null || baseline.Contains(GetBaselineKey(entry.Key, entry.Value)))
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

    // Baseline lines look like
    //   src/Aspire.Cli/Resources/AddCommandStrings.resx:Description:9f3c0c5e1a2b4d68
    // where the last field is the 64-bit FNV-1a hash of the UTF-8 English value, as 16 lowercase
    // hex digits. Matching uses only the key and hash, so renaming or moving a RESX file keeps
    // its exemptions, like the CI check, which compares a renamed file with its old path. The path
    // is kept to make the file readable and easy to clean up. FNV-1a is used because the hash only
    // detects edits, isn't security-related, and is small enough to inline in this task.
    // http://www.isthe.com/chongo/tech/comp/fnv/
    private static string GetBaselineKey(string key, string value)
    {
        var hash = 14695981039346656037UL;
        foreach (var b in Encoding.UTF8.GetBytes(value))
        {
            hash ^= b;
            hash *= 1099511628211UL;
        }

        return key + ":" + hash.ToString("x16");
    }

    private HashSet<string> ReadBaseline()
    {
        var entries = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(BaselineFile) || !File.Exists(BaselineFile))
        {
            return entries;
        }

        // Lines that start with # are comments. Entries that no longer match a string, because it
        // was removed, renamed, got a note, or its English changed, are ignored, so note backfills
        // and deletions never need a baseline edit.
        foreach (var line in File.ReadAllLines(BaselineFile))
        {
            var entry = line.Trim();
            if (entry.Length == 0 || entry.StartsWith("#", StringComparison.Ordinal))
            {
                continue;
            }

            // Drop the path, which ends at the first ".resx:".
            var pathEnd = entry.IndexOf(".resx:", StringComparison.OrdinalIgnoreCase);
            entries.Add(pathEnd < 0 ? entry : entry.Substring(pathEnd + ".resx:".Length));
        }

        return entries;
    }

    private static List<(string Key, string Value, string Note, int Line, int Column)> ReadStrings(string path)
    {
        var strings = new List<(string Key, string Value, string Note, int Line, int Column)>();

        // Preserve whitespace: RESX values use xml:space="preserve", and the baseline hashes them exactly.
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
            // Match the CI check: only plain strings are translated.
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
