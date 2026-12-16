// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

/// <summary>
/// A changelog entry the agent wrote to <c>memory/&lt;milestone&gt;/changes/*.json</c>.
/// </summary>
internal sealed record ChangeEntry(
    string Id,
    string Area,
    string AreaEmoji,
    string ChangeType,
    string Emoji,
    string Name,
    string Description,
    string Owner,
    long[] Prs,
    long[] DocsPrs,
    bool Breaking,
    bool DocsRequired,
    string[] CommunityContributors,
    DateTimeOffset LastMergedAt);

internal readonly record struct TrackerCounts(int Included, int Excluded, int Total)
{
    public int Unprocessed => Math.Max(0, Total - Included - Excluded);
}

internal readonly record struct TrackedPullRequest(long Number, DateTimeOffset MergedAt);

/// <summary>
/// The memory directory as read for batching and rendering. <see cref="SkippedFiles"/> lists change and tracker files
/// that were ignored because they are invalid, or because they mark a PR as included without any valid
/// change entry listing it.
/// </summary>
internal sealed record ChangelogMemory(
    IReadOnlyList<ChangeEntry> Entries,
    IReadOnlyList<(string Status, TrackedPullRequest Pr)> PrTrackers,
    IReadOnlyList<(string Status, TrackedPullRequest Pr)> DocsPrTrackers,
    TrackedPullRequest? AnalyzedThrough,
    IReadOnlyList<string> SkippedFiles);

internal sealed record ChangelogPageData(
    string Repository,
    string DocsRepository,
    string Milestone,
    string ReleaseNotesUrl,
    IReadOnlyList<ChangeEntry> Entries,
    TrackerCounts Prs,
    TrackerCounts DocsPrs,
    TrackedPullRequest? AnalyzedThrough);

/// <summary>
/// Renders the milestone changelog wiki page from the agent's memory files.
/// </summary>
internal static class ChangelogPage
{
    internal static readonly string[] ChangeTypes = ["New features", "Improvements", "Bug fixes"];

    private const int WhatsNewCount = 10;

    // JsonNode accepts duplicate properties at parse time but throws ArgumentException when the object
    // is first read. Rejecting them while parsing raises a JsonException instead, which callers already
    // handle by skipping the malformed agent-written file rather than aborting publication.
    private static readonly JsonDocumentOptions s_jsonOptions = new() { AllowDuplicateProperties = false };

    // Area headings are the TOC anchor targets, so their emoji stays fixed even if an entry disagrees.
    private static readonly Dictionary<string, string> s_areaEmoji = new(StringComparer.Ordinal)
    {
        ["AppHost"] = "\U0001F3E0",
        ["CLI"] = "\U0001F4BB",
        ["Dashboard"] = "\U0001F4CA",
        ["Engineering"] = "\U0001F527",
        ["Extensions"] = "\U0001F9E9",
        ["Integrations"] = "\U0001F50C",
        ["Service Discovery"] = "\U0001F50D",
        ["Templates"] = "\U0001F4C4",
        ["Testing"] = "\U0001F9EA",
        ["Other"] = "\U0001F4E6",
    };

    /// <summary>
    /// Reads change files and trackers from a milestone's memory directory. Invalid files are skipped
    /// with a warning rather than suppressing retries or being counted on the wiki page.
    /// </summary>
    public static ChangelogMemory Load(string memoryDirectory, Action<string> warn)
    {
        var skipped = new List<string>();
        void Skip(string file, string message)
        {
            skipped.Add(file);
            warn(message);
        }

        var entries = new List<ChangeEntry>();
        foreach (var (file, json) in ReadJsonFiles(Path.Combine(memoryDirectory, "changes"), Skip))
        {
            if (TryReadEntry(Path.GetFileNameWithoutExtension(file), json, out var entry, out var reason))
            {
                entries.Add(entry);
            }
            else
            {
                Skip(file, $"Skipping change file {Path.GetFileName(file)}: {reason}");
            }
        }

        // An included tracker is only trusted when a valid entry lists its PR. Otherwise the PR would be
        // counted as included, and never retried, while appearing nowhere on the page.
        var prTrackers = ReadTrackers(Path.Combine(memoryDirectory, "prs"), entries.SelectMany(e => e.Prs).ToHashSet(), Skip);
        var docsTrackers = ReadTrackers(Path.Combine(memoryDirectory, "prs-docs"), entries.SelectMany(e => e.DocsPrs).ToHashSet(), Skip);
        TrackedPullRequest? analyzedThrough = prTrackers.Count == 0
            ? null
            : prTrackers.MaxBy(t => (t.Pr.MergedAt, t.Pr.Number)).Pr;

        return new ChangelogMemory(entries, prTrackers, docsTrackers, analyzedThrough, skipped);
    }

    internal static (TrackerCounts Prs, TrackerCounts DocsPrs) ReadCounts(ChangelogMemory memory, string dataDirectory) =>
        (Count(memory.PrTrackers, CountRows(Path.Combine(dataDirectory, "all-milestone-prs.json"))),
         Count(memory.DocsPrTrackers, CountRows(Path.Combine(dataDirectory, "all-docs-prs.json"))));

    public static string Render(ChangelogPageData data)
    {
        var areas = data.Entries
            .GroupBy(e => e.Area, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g => (Name: g.Key, Emoji: AreaEmoji(g), Entries: g.ToArray()))
            .ToArray();
        var sections = areas
            .Select(area => (
                area.Name,
                area.Emoji,
                Entries: area.Entries,
                ChangeTypes: ChangeTypes
                    .Select(type => (Name: type, Entries: NewestFirst(area.Entries.Where(e => e.ChangeType == type)).ToArray()))
                    .Where(type => type.Entries.Length > 0)
                    .ToArray()))
            .ToArray();

        // Assign anchors by walking every heading in page order, because GitHub de-duplicates repeated
        // heading slugs (e.g. "Bug fixes" under each area) by appending -1, -2, ... in document order.
        var slugger = new HeadingSlugger();
        slugger.Next("Table of Contents");
        slugger.Next("What's New");
        var areaAnchors = new Dictionary<string, string>(StringComparer.Ordinal);
        var entryAnchors = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var section in sections)
        {
            areaAnchors[section.Name] = "#" + slugger.Next($"{section.Emoji} {section.Name}");
            foreach (var changeType in section.ChangeTypes)
            {
                slugger.Next(changeType.Name);
                foreach (var entry in changeType.Entries)
                {
                    entryAnchors[entry.Id] = "#" + slugger.Next(Title(entry));
                }
            }
        }

        var page = new StringBuilder();
        page.Append("## Table of Contents\n\n");
        if (areas.Length > 0)
        {
            page.Append(Summary(data.Entries)).Append("\n\n");
            foreach (var area in areas)
            {
                page.Append(CultureInfo.InvariantCulture, $"- [{area.Emoji} {area.Name}]({areaAnchors[area.Name]})\n");
            }
            page.Append('\n');
        }

        page.Append("> \u2139\uFE0F This changelog is automatically generated from merged pull requests and may\n");
        page.Append("> contain inaccuracies. For official release notes, see\n");
        page.Append(CultureInfo.InvariantCulture, $"> [{data.ReleaseNotesUrl}]({data.ReleaseNotesUrl}).\n\n");

        page.Append("## What's New\n\n");
        var recent = NewestFirst(data.Entries).Take(WhatsNewCount).ToArray();
        foreach (var entry in recent)
        {
            page.Append(CultureInfo.InvariantCulture, $"- [{FormatDate(entry.LastMergedAt)} \u2014 {Title(entry)}]({entryAnchors[entry.Id]})\n");
        }
        if (recent.Length > 0)
        {
            page.Append('\n');
        }

        var endsWithRule = false;
        foreach (var section in sections)
        {
            page.Append(CultureInfo.InvariantCulture, $"## {section.Emoji} {section.Name}\n\n");
            page.Append(Summary(section.Entries)).Append("\n\n");
            endsWithRule = false;
            foreach (var changeType in section.ChangeTypes)
            {
                page.Append(CultureInfo.InvariantCulture, $"### {changeType.Name}\n\n");
                foreach (var entry in changeType.Entries)
                {
                    AppendEntry(page, entry, data);
                    page.Append('\n');
                }
                page.Append("---\n\n");
                endsWithRule = true;
            }
        }

        var repoUrl = $"https://github.com/{data.Repository}";
        var memoryUrl = $"{repoUrl}/blob/memory/milestone-changelog/{data.Milestone}";
        // The last change-type section already ends with a rule that separates it from the footer.
        if (!endsWithRule)
        {
            page.Append("---\n\n");
        }
        page.Append(CultureInfo.InvariantCulture, $"**PRs processed:** {Counts(data.Prs)} total merged in milestone\n");
        page.Append(CultureInfo.InvariantCulture, $"([View full PR tracker]({memoryUrl}/prs/))\n");
        page.Append(CultureInfo.InvariantCulture, $"**Docs PRs:** {Counts(data.DocsPrs)} total from [{data.DocsRepository}](https://github.com/{data.DocsRepository})\n");
        page.Append(CultureInfo.InvariantCulture, $"([View docs PR tracker]({memoryUrl}/prs-docs/))");
        if (data.AnalyzedThrough is { } last)
        {
            page.Append(CultureInfo.InvariantCulture, $"\n**PRs analyzed through:** {PrLink(data.Repository, last.Number)} merged {FormatDate(last.MergedAt)} UTC");
        }

        return page.ToString();
    }

    /// <summary>
    /// Formats JSON the way <c>jq --sort-keys '.'</c> does, so memory files written by either tool stay
    /// byte-identical: two-space indentation, ordinal key order, and non-ASCII characters left unescaped.
    /// </summary>
    public static string NormalizeJson(string json)
    {
        var node = ParseJson(json);
        var builder = new StringBuilder();
        WriteNormalized(builder, node, indent: 0);
        return builder.Append('\n').ToString();
    }

    internal static string Slug(string heading)
    {
        // Mirrors GitHub's heading anchors: lowercase, drop punctuation and emoji, spaces become hyphens.
        // For example "🏠 AppHost" becomes "-apphost". Combining marks are kept, including the emoji
        // variation selector U+FE0F, so "🏷️ Tags" becomes "\uFE0F-tags". See https://github.com/Flet/github-slugger.
        var slug = new StringBuilder();
        Span<char> buffer = stackalloc char[2];
        foreach (var rune in heading.ToLowerInvariant().EnumerateRunes())
        {
            if (rune.Value == ' ')
            {
                slug.Append('-');
            }
            else if (rune.Value is '-' or '_' || Rune.IsLetterOrDigit(rune) ||
                Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark)
            {
                slug.Append(buffer[..rune.EncodeToUtf16(buffer)]);
            }
        }
        return slug.ToString();
    }

    private static void AppendEntry(StringBuilder page, ChangeEntry entry, ChangelogPageData data)
    {
        // Each entry is a heading so it gets a linkable anchor. Headings can't live inside list items,
        // so the description is its own paragraph followed by a metadata list.
        page.Append(CultureInfo.InvariantCulture, $"#### {Title(entry)}\n\n");
        page.Append(CultureInfo.InvariantCulture, $"{entry.Description}\n\n");

        var details = new List<string>
        {
            $"Owner: {UserLink(entry.Owner)}",
            $"Changes: {string.Join(", ", entry.Prs.Select(pr => PrLink(data.Repository, pr)))}",
        };
        if (entry.DocsPrs.Length > 0)
        {
            var docs = entry.DocsPrs.Select(pr => $"[{data.DocsRepository}#{pr.ToString(CultureInfo.InvariantCulture)}](https://github.com/{data.DocsRepository}/pull/{pr.ToString(CultureInfo.InvariantCulture)})");
            details.Add($"Docs: {string.Join(", ", docs)}");
        }
        if (entry.Breaking)
        {
            details.Add("\u26A0\uFE0F **Breaking change**");
        }
        if (entry.DocsRequired)
        {
            details.Add("\U0001F4DD **Documentation required**");
        }
        if (entry.CommunityContributors.Length > 0)
        {
            details.Add($"\U0001F30D **Community contribution** by {string.Join(", ", entry.CommunityContributors.Select(UserLink))}");
        }

        foreach (var detail in details)
        {
            page.Append("- ").Append(detail).Append('\n');
        }
    }

    private static IEnumerable<ChangeEntry> NewestFirst(IEnumerable<ChangeEntry> entries) =>
        entries.OrderByDescending(e => e.LastMergedAt).ThenByDescending(e => e.Id, StringComparer.Ordinal);

    private static string Title(ChangeEntry entry) => entry.Emoji.Length > 0 ? $"{entry.Emoji} {entry.Name}" : entry.Name;

    private static string AreaEmoji(IEnumerable<ChangeEntry> entries)
    {
        var area = entries.First().Area;
        return s_areaEmoji.TryGetValue(area, out var emoji)
            ? emoji
            : entries.GroupBy(e => e.AreaEmoji).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).First().Key;
    }

    private static string Summary(IEnumerable<ChangeEntry> entries)
    {
        var counts = entries.CountBy(e => e.ChangeType).ToDictionary();
        return string.Join(", ", new[]
        {
            Plural(counts.GetValueOrDefault("New features"), "new feature", "new features"),
            Plural(counts.GetValueOrDefault("Improvements"), "improvement", "improvements"),
            Plural(counts.GetValueOrDefault("Bug fixes"), "bug fix", "bug fixes"),
        }.OfType<string>());

        static string? Plural(int count, string singular, string plural) =>
            count == 0 ? null : $"{count.ToString(CultureInfo.InvariantCulture)} {(count == 1 ? singular : plural)}";
    }

    private static string Counts(TrackerCounts counts) =>
        string.Create(CultureInfo.InvariantCulture,
            $"\u2705 {counts.Included} included \u00B7 \u274C {counts.Excluded} excluded \u00B7 \u23F3 {counts.Unprocessed} unprocessed \u00B7 {counts.Total}");

    private static string FormatDate(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    private static string PrLink(string repository, long number) =>
        string.Create(CultureInfo.InvariantCulture, $"[#{number}](https://github.com/{repository}/pull/{number})");

    private static string UserLink(string user)
    {
        var login = user.TrimStart('@');
        return $"[@{login}](https://github.com/{login})";
    }

    private static bool TryReadEntry(string id, JsonNode json, out ChangeEntry entry, out string reason)
    {
        entry = null!;
        if (json is not JsonObject obj)
        {
            reason = "expected a JSON object";
            return false;
        }

        string? Text(string name) => obj[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
        // A missing flag means false. Any other non-boolean value (for example the string "true") is
        // malformed and returns null, so the entry is skipped instead of silently losing its marker.
        bool? Flag(string name) => obj[name] switch
        {
            null => false,
            JsonValue value when value.TryGetValue<bool>(out var flag) => flag,
            _ => null,
        };
        long[]? Numbers(string name) => obj[name] switch
        {
            null => [],
            JsonArray array when array.All(n => n is JsonValue v && v.TryGetValue<long>(out _)) => array.Select(n => n!.GetValue<long>()).ToArray(),
            _ => null,
        };

        var area = Text("area");
        var changeType = Text("changeType");
        var name = Text("name");
        var owner = Text("owner");
        var prs = Numbers("prs");
        var docsPrs = Numbers("docsPrs");
        string[]? contributors = obj["communityContributors"] switch
        {
            null => [],
            JsonArray array when array.All(n => n is JsonValue v && v.TryGetValue<string>(out _)) => array.Select(n => n!.GetValue<string>()).ToArray(),
            _ => null,
        };

        reason = (area, changeType, name, owner, prs, docsPrs, contributors) switch
        {
            ({ Length: 0 } or null, _, _, _, _, _, _) => "missing area",
            (_, var type, _, _, _, _, _) when !ChangeTypes.Contains(type) => $"unknown changeType '{type}'",
            (_, _, { Length: 0 } or null, _, _, _, _) => "missing name",
            (_, _, _, { Length: 0 } or null, _, _, _) => "missing owner",
            (_, _, _, _, null or { Length: 0 }, _, _) => "prs must be a non-empty array of PR numbers",
            (_, _, _, _, _, null, _) => "docsPrs must be an array of PR numbers",
            (_, _, _, _, _, _, null) => "communityContributors must be an array of user names",
            _ => "",
        };
        if (reason.Length > 0)
        {
            return false;
        }

        if (!DateTimeOffset.TryParse(Text("lastMergedAt"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var lastMergedAt))
        {
            reason = "lastMergedAt must be an ISO 8601 timestamp";
            return false;
        }

        if (Flag("breaking") is not { } breaking)
        {
            reason = "breaking must be true or false";
            return false;
        }

        if (Flag("docsRequired") is not { } docsRequired)
        {
            reason = "docsRequired must be true or false";
            return false;
        }

        entry = new ChangeEntry(
            id, area!, Text("areaEmoji") ?? "", changeType!, Text("emoji") ?? "", name!, Text("description") ?? "", owner!,
            prs!, docsPrs!, breaking, docsRequired, contributors!, lastMergedAt);
        return true;
    }

    private static List<(string Status, TrackedPullRequest Pr)> ReadTrackers(string directory, HashSet<long> listedPrs, Action<string, string> skip)
    {
        var trackers = new List<(string, TrackedPullRequest)>();
        foreach (var (file, json) in ReadJsonFiles(directory, skip))
        {
            if (json is JsonObject obj &&
                obj["status"] is JsonValue status && status.TryGetValue<string>(out var statusText) &&
                statusText is "included" or "excluded" &&
                obj["number"] is JsonValue number && number.TryGetValue<long>(out var numberValue) &&
                obj["mergedAt"] is JsonValue mergedAt && mergedAt.TryGetValue<string>(out var mergedAtText) &&
                DateTimeOffset.TryParse(mergedAtText, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var mergedAtValue))
            {
                // The filename (e.g. 20261105T0030-42.json) and the JSON must identify the same PR.
                var stem = Path.GetFileNameWithoutExtension(file);
                var separator = stem.LastIndexOf('-');
                if (separator < 0 ||
                    !long.TryParse(stem.AsSpan(separator + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var filenameNumber) ||
                    filenameNumber != numberValue)
                {
                    skip(file, string.Create(CultureInfo.InvariantCulture,
                        $"Skipping tracker file {Path.GetFileName(file)}: the filename PR number must match the JSON number ({numberValue})."));
                }
                else if (statusText == "included" && !listedPrs.Contains(numberValue))
                {
                    skip(file, string.Create(CultureInfo.InvariantCulture,
                        $"Skipping tracker file {Path.GetFileName(file)}: PR #{numberValue} is included but no valid change entry lists it."));
                }
                else
                {
                    trackers.Add((statusText, new TrackedPullRequest(numberValue, mergedAtValue)));
                }
            }
            else
            {
                skip(file, $"Skipping tracker file {Path.GetFileName(file)}: expected status (included or excluded), number, and mergedAt.");
            }
        }
        return trackers;
    }

    private static TrackerCounts Count(IReadOnlyList<(string Status, TrackedPullRequest Pr)> trackers, int total) =>
        new(trackers.Count(t => t.Status == "included"), trackers.Count(t => t.Status == "excluded"), total);

    private static int CountRows(string path) =>
        ParseJson(File.ReadAllText(path)) is JsonArray rows
            ? rows.Count
            : throw new JsonException($"Expected a JSON array in {path}.");

    private static JsonNode? ParseJson(string json)
    {
        var node = JsonNode.Parse(json, documentOptions: s_jsonOptions);

        // JsonNode unescapes strings lazily, so an escaped unpaired surrogate such as "\ud800" parses but
        // throws InvalidOperationException when the value is read. Read every string now so callers see it
        // as a JsonException and skip the file, rather than aborting publication.
        var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(json));
        try
        {
            while (reader.Read())
            {
                if (reader.TokenType is JsonTokenType.String or JsonTokenType.PropertyName)
                {
                    _ = reader.GetString();
                }
            }
        }
        catch (InvalidOperationException error)
        {
            throw new JsonException(error.Message, error);
        }
        return node;
    }

    private static IEnumerable<(string File, JsonNode Json)> ReadJsonFiles(string directory, Action<string, string> skip)
    {
        if (!Directory.Exists(directory))
        {
            yield break;
        }

        foreach (var file in Directory.EnumerateFiles(directory, "*.json").Order(StringComparer.Ordinal))
        {
            JsonNode? json = null;
            try
            {
                json = ParseJson(File.ReadAllText(file));
                if (json is null)
                {
                    skip(file, $"Skipping {Path.GetFileName(file)}: expected a JSON object, found null.");
                }
            }
            catch (JsonException error)
            {
                skip(file, $"Skipping {Path.GetFileName(file)}: {error.Message}");
            }
            if (json is not null)
            {
                yield return (file, json);
            }
        }
    }

    private static void WriteNormalized(StringBuilder builder, JsonNode? node, int indent)
    {
        switch (node)
        {
            case JsonObject obj when obj.Count == 0:
                builder.Append("{}");
                break;
            case JsonObject obj:
                builder.Append("{\n");
                var first = true;
                foreach (var (key, value) in obj.OrderBy(p => p.Key, StringComparer.Ordinal))
                {
                    if (!first)
                    {
                        builder.Append(",\n");
                    }
                    first = false;
                    builder.Append(' ', indent + 2);
                    WriteString(builder, key);
                    builder.Append(": ");
                    WriteNormalized(builder, value, indent + 2);
                }
                builder.Append('\n').Append(' ', indent).Append('}');
                break;
            case JsonArray array when array.Count == 0:
                builder.Append("[]");
                break;
            case JsonArray array:
                builder.Append("[\n");
                for (var i = 0; i < array.Count; i++)
                {
                    if (i > 0)
                    {
                        builder.Append(",\n");
                    }
                    builder.Append(' ', indent + 2);
                    WriteNormalized(builder, array[i], indent + 2);
                }
                builder.Append('\n').Append(' ', indent).Append(']');
                break;
            case JsonValue value when value.GetValueKind() == JsonValueKind.String:
                WriteString(builder, value.GetValue<string>());
                break;
            case null:
                builder.Append("null");
                break;
            default:
                // Numbers and booleans keep their original literal text.
                builder.Append(node.ToJsonString());
                break;
        }
    }

    private static void WriteString(StringBuilder builder, string text)
    {
        // jq escapes only quotes, backslashes, control characters, and DEL; everything else is written raw.
        builder.Append('"');
        foreach (var c in text)
        {
            switch (c)
            {
                case '"': builder.Append("\\\""); break;
                case '\\': builder.Append("\\\\"); break;
                case '\n': builder.Append("\\n"); break;
                case '\r': builder.Append("\\r"); break;
                case '\t': builder.Append("\\t"); break;
                case '\b': builder.Append("\\b"); break;
                case '\f': builder.Append("\\f"); break;
                case < ' ' or '\u007F': builder.Append(CultureInfo.InvariantCulture, $"\\u{(int)c:x4}"); break;
                default: builder.Append(c); break;
            }
        }
        builder.Append('"');
    }

    /// <summary>
    /// Produces unique heading anchors the way GitHub does: a repeated slug gets "-1", "-2", ... appended,
    /// skipping any suffixed slug already taken. See https://github.com/Flet/github-slugger.
    /// </summary>
    private sealed class HeadingSlugger
    {
        private readonly Dictionary<string, int> _occurrences = new(StringComparer.Ordinal);

        public string Next(string heading)
        {
            var original = Slug(heading);
            var result = original;
            while (_occurrences.ContainsKey(result))
            {
                var count = ++_occurrences[original];
                result = $"{original}-{count.ToString(CultureInfo.InvariantCulture)}";
            }
            _occurrences[result] = 0;
            return result;
        }
    }
}
