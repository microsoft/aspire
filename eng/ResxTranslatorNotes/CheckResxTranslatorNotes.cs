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

// Reports neutral RESX strings that are waiting for translation but have no usable translator note.
//
// A string is waiting for translation when any language's XLF file is missing its trans-unit, has a
// target state other than translated or final, or has a <source> that no longer matches the RESX
// value. Arcade's UpdateXlfOnBuild marks new and changed strings this way in local builds, and CI
// builds fail earlier when XLF files are out of date, so the <source> comparison only matters when
// the check runs without either. This is the same signal OneLoc uses, so the check needs no Git
// history or target branch. Translated strings are never reported, and OneLoc handbacks only move strings to
// translated, so a handback can't add findings.
//
// Compiled by RoslynCodeTaskFactory from ResxTranslatorNotes.targets.
public class CheckResxTranslatorNotes : Task
{
    private static readonly XNamespace s_xliff = "urn:oasis:names:tc:xliff:document:1.2";

    // Match .NET composite format items such as {0,-8:N2}. Consume escaped opening braces first:
    // {{0}} is literal, while {{{1:D}}} contains an item for index 1. Keep in sync with
    // eng/scripts/check-resx-translator-notes.cs.
    // https://learn.microsoft.com/dotnet/standard/base-types/composite-formatting
    private static readonly Regex s_formatItem = new Regex(@"\{\{|\{([0-9]+) *(?:, *-?[0-9]+ *)?(?::[^{}]*)?\}");

    [Required]
    public ITaskItem[] Resources { get; set; } = Array.Empty<ITaskItem>();

    [Required]
    public string Languages { get; set; } = "";

    [Required]
    public string RepositoryRoot { get; set; } = "";

    public string BaselineFile { get; set; } = "";

    public override bool Execute()
    {
        var baseline = ReadBaseline();
        var languages = Languages.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries).Select(language => language.Trim()).ToArray();
        var checkedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var resource in Resources)
        {
            var path = resource.GetMetadata("FullPath");
            // Only neutral RESX files have a checked-in designer (see Directory.Build.targets).
            // Culture-specific RESX files and resources without XLF files aren't sent to OneLoc.
            if (!checkedPaths.Add(path) || !File.Exists(Path.ChangeExtension(path, ".Designer.cs")))
            {
                continue;
            }

            var xlfDirectory = Path.Combine(Path.GetDirectoryName(path), "xlf");
            var name = Path.GetFileNameWithoutExtension(path);
            var catalogs = languages.Select(language => ReadXlf(Path.Combine(xlfDirectory, name + "." + language + ".xlf"))).ToList();
            if (catalogs.All(catalog => catalog is null))
            {
                continue;
            }

            var relativePath = GetRelativePath(path);
            foreach (var entry in ReadStrings(path))
            {
                if (!catalogs.Any(catalog => IsWaitingForTranslation(catalog, entry.Key, entry.Value)) ||
                    baseline.Contains(relativePath + ":" + entry.Key))
                {
                    continue;
                }

                var message = GetFinding(entry.Key, entry.Value, entry.Note);
                if (message is not null)
                {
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

    private static bool IsWaitingForTranslation(Dictionary<string, (string Source, string? State)>? catalog, string key, string value)
    {
        if (catalog is null || !catalog.TryGetValue(key, out var unit))
        {
            return true;
        }

        return unit.Source != value || unit.State is not ("translated" or "final");
    }

    private HashSet<string> ReadBaseline()
    {
        var entries = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(BaselineFile) || !File.Exists(BaselineFile))
        {
            return entries;
        }

        // Each line is "<repo-relative RESX path>:<key>", for example
        //   src/Aspire.Cli/Resources/AddCommandStrings.resx:Description
        // Lines that start with # are comments. Entries for strings that are translated or have a
        // note are ignored, so OneLoc handbacks and note backfills never need a baseline edit.
        foreach (var line in File.ReadAllLines(BaselineFile))
        {
            var entry = line.Trim();
            if (entry.Length > 0 && !entry.StartsWith("#", StringComparison.Ordinal))
            {
                entries.Add(entry);
            }
        }

        return entries;
    }

    private string GetRelativePath(string path)
    {
        var root = Path.GetFullPath(RepositoryRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var relative = path.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? path.Substring(root.Length) : path;
        return relative.Replace('\\', '/');
    }

    private static Dictionary<string, (string Source, string? State)>? ReadXlf(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        // XliffTasks writes trans-units such as:
        //   <trans-unit id="Key">
        //     <source>English text</source>
        //     <target state="translated">Translated text</target>
        //     <note>Translator note</note>
        //   </trans-unit>
        // New strings use state="new"; strings whose English changed use
        // state="needs-review-translation".
        var units = new Dictionary<string, (string Source, string? State)>(StringComparer.Ordinal);
        foreach (var unit in Load(path).Descendants(s_xliff + "trans-unit"))
        {
            var id = (string?)unit.Attribute("id");
            if (id is not null)
            {
                units[id] = ((string?)unit.Element(s_xliff + "source") ?? "", (string?)unit.Element(s_xliff + "target")?.Attribute("state"));
            }
        }

        return units;
    }

    private static List<(string Key, string Value, string Note, int Line, int Column)> ReadStrings(string path)
    {
        var strings = new List<(string Key, string Value, string Note, int Line, int Column)>();
        var root = Load(path).Root;
        if (root is null)
        {
            return strings;
        }

        foreach (var entry in root.Elements("data"))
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

    private static XDocument Load(string path)
    {
        // Preserve whitespace: RESX values use xml:space="preserve", and XLF <source> must match them exactly.
        using var reader = XmlReader.Create(path, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        return XDocument.Load(reader, LoadOptions.PreserveWhitespace | LoadOptions.SetLineInfo);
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
