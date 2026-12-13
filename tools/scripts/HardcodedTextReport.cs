// Summarizes ASPIRELOC001 (hardcoded user-facing text) findings from the SARIF logs written by a build with
// /p:AspireHardcodedTextReportDir=<dir>, and compares them with a counted baseline.
//
// Usage:
//   dotnet run tools/scripts/HardcodedTextReport.cs -- <sarif-dir> [--baseline <file>] [--write-baseline <file>] [--summary <file.md>]
//
// --baseline        Lists findings that aren't covered by the baseline, and baseline entries that can be removed.
// --write-baseline  Writes the current findings as a new baseline.
// --summary         Writes a markdown summary grouped by sink, project and file.
//
// The check is report-only: it always exits 0 unless the arguments are invalid or there are no SARIF logs.
// See docs/localization/hardcoded-text-analyzer.md.

using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

const string RuleId = "ASPIRELOC001";

if (args.Length == 0 || args[0].StartsWith("--", StringComparison.Ordinal))
{
    Console.Error.WriteLine("Usage: dotnet run tools/scripts/HardcodedTextReport.cs -- <sarif-dir> [--baseline <file>] [--write-baseline <file>] [--summary <file.md>]");
    return 1;
}

var sarifDirectory = Path.GetFullPath(args[0]);
string? baselinePath = null;
string? writeBaselinePath = null;
string? summaryPath = null;

for (var i = 1; i < args.Length; i++)
{
    if (i + 1 >= args.Length)
    {
        Console.Error.WriteLine($"Missing value for '{args[i]}'.");
        return 1;
    }

    switch (args[i])
    {
        case "--baseline":
            baselinePath = args[++i];
            break;
        case "--write-baseline":
            writeBaselinePath = args[++i];
            break;
        case "--summary":
            summaryPath = args[++i];
            break;
        default:
            Console.Error.WriteLine($"Unknown option '{args[i]}'.");
            return 1;
    }
}

if (!Directory.Exists(sarifDirectory))
{
    Console.Error.WriteLine($"SARIF directory '{sarifDirectory}' doesn't exist. Build with /p:AspireHardcodedTextReportDir=<dir> first.");
    return 1;
}

// A reused directory keeps logs from projects or target frameworks that no longer build, and their findings
// would leak into the report. Logs from one build are written within minutes of each other, so a wide spread
// in write times means old logs are mixed in.
var sarifWriteTimes = Directory.EnumerateFiles(sarifDirectory, "*.sarif").Select(File.GetLastWriteTimeUtc).ToList();

// No logs means the build didn't run in report mode. Treating that as a clean scan would report every baseline
// entry as removable, and --write-baseline would replace the baseline with an empty one.
if (sarifWriteTimes.Count == 0)
{
    Console.Error.WriteLine($"No SARIF logs found in '{sarifDirectory}'. Build with /p:AspireHardcodedTextReportDir=<dir> first.");
    return 1;
}

if (sarifWriteTimes.Max() - sarifWriteTimes.Min() > TimeSpan.FromHours(1))
{
    Console.Error.WriteLine($"warning: SARIF logs in '{sarifDirectory}' were written more than an hour apart. Delete the directory and rebuild so old logs don't add stale findings.");
}

var repoRoot = FindRepoRoot(sarifDirectory) ?? FindRepoRoot(Directory.GetCurrentDirectory()) ?? Directory.GetCurrentDirectory();
var findings = ReadFindings(sarifDirectory, repoRoot);

// Count findings per (file, sink, text) rather than per line. Line numbers shift with unrelated edits, while
// a count still catches a second copy of the same text added to a file that already has a baselined one.
var current = findings
    .GroupBy(f => new BaselineKey(f.File, f.Sink, f.Text))
    .ToDictionary(g => g.Key, g => g.OrderBy(f => f.Line).ToList());

Console.WriteLine($"{RuleId}: {findings.Count} hardcoded user-facing strings in {current.Keys.Select(k => k.File).Distinct().Count()} files.");

if (baselinePath is not null)
{
    var baseline = ReadBaseline(baselinePath);
    var newFindings = new List<Finding>();
    foreach (var (key, items) in current)
    {
        var allowed = baseline.GetValueOrDefault(key);
        if (items.Count > allowed)
        {
            // The baseline can't tell which copies are old, so report the last ones in the file as new.
            newFindings.AddRange(items.Skip(allowed));
        }
    }

    var removable = baseline
        .Where(b => b.Value > (current.TryGetValue(b.Key, out var items) ? items.Count : 0))
        .Select(b => b.Key)
        .ToList();

    Console.WriteLine($"{newFindings.Count} not in the baseline; {removable.Count} baseline entries can be lowered or removed.");
    foreach (var finding in newFindings.OrderBy(f => f.File, StringComparer.Ordinal).ThenBy(f => f.Line))
    {
        Console.WriteLine($"  {finding.File}({finding.Line},{finding.Column}): \"{Shorten(finding.Text)}\" -> {finding.Sink}");
    }
}

if (writeBaselinePath is not null)
{
    WriteBaseline(writeBaselinePath, current.ToDictionary(c => c.Key, c => c.Value.Count));
    Console.WriteLine($"Wrote baseline to {writeBaselinePath}.");
}

if (summaryPath is not null)
{
    File.WriteAllText(summaryPath, BuildSummary(findings));
    Console.WriteLine($"Wrote summary to {summaryPath}.");
}

return 0;

static List<Finding> ReadFindings(string sarifDirectory, string repoRoot)
{
    // The same source file can be compiled by several projects (linked shared files) and target frameworks,
    // so identical locations are reported once.
    var unique = new HashSet<Finding>();

    foreach (var path in Directory.EnumerateFiles(sarifDirectory, "*.sarif"))
    {
        // Roslyn writes SARIF 2.1 results shaped like:
        //   { "ruleId": "ASPIRELOC001",
        //     "locations": [ { "physicalLocation": { "artifactLocation": { "uri": "file:///repo/src/X.cs" },
        //                                             "region": { "startLine": 64, "startColumn": 23 } } } ],
        //     "properties": { "customProperties": { "Sink": "Symbol.Description", "Text": "..." } } }
        var root = JsonNode.Parse(File.ReadAllText(path));
        foreach (var run in root?["runs"]?.AsArray() ?? [])
        {
            foreach (var result in run?["results"]?.AsArray() ?? [])
            {
                if (result?["ruleId"]?.GetValue<string>() != RuleId)
                {
                    continue;
                }

                var physical = result["locations"]?[0]?["physicalLocation"];
                var uri = physical?["artifactLocation"]?["uri"]?.GetValue<string>();
                var properties = result["properties"]?["customProperties"];
                var sink = properties?["Sink"]?.GetValue<string>();
                var text = properties?["Text"]?.GetValue<string>();
                if (uri is null || sink is null || text is null)
                {
                    continue;
                }

                var file = Path.GetRelativePath(repoRoot, new Uri(uri).LocalPath).Replace('\\', '/');
                var line = physical?["region"]?["startLine"]?.GetValue<int>() ?? 0;
                var column = physical?["region"]?["startColumn"]?.GetValue<int>() ?? 0;
                unique.Add(new Finding(file, line, column, sink, text));
            }
        }
    }

    return [.. unique];
}

static Dictionary<BaselineKey, int> ReadBaseline(string path)
{
    var baseline = new Dictionary<BaselineKey, int>();
    if (!File.Exists(path))
    {
        return baseline;
    }

    var root = JsonNode.Parse(File.ReadAllText(path));
    foreach (var entry in root?["entries"]?.AsArray() ?? [])
    {
        var key = new BaselineKey(
            entry!["file"]!.GetValue<string>(),
            entry["sink"]!.GetValue<string>(),
            entry["text"]!.GetValue<string>());
        baseline[key] = entry["count"]!.GetValue<int>();
    }

    return baseline;
}

static void WriteBaseline(string path, Dictionary<BaselineKey, int> counts)
{
    var entries = new JsonArray();
    foreach (var (key, count) in counts
        .OrderBy(c => c.Key.File, StringComparer.Ordinal)
        .ThenBy(c => c.Key.Sink, StringComparer.Ordinal)
        .ThenBy(c => c.Key.Text, StringComparer.Ordinal))
    {
        entries.Add((JsonNode)new JsonObject
        {
            ["file"] = key.File,
            ["sink"] = key.Sink,
            ["text"] = key.Text,
            ["count"] = count
        });
    }

    var root = new JsonObject
    {
        ["rule"] = RuleId,
        ["entries"] = entries
    };

    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
    File.WriteAllText(path, root.ToJsonString(new JsonSerializerOptions
    {
        WriteIndented = true,
        // Keep quotes and backticks readable in baseline diffs. The file is never embedded in HTML.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    }) + "\n");
}

static string BuildSummary(List<Finding> findings)
{
    var builder = new System.Text.StringBuilder();
    builder.AppendLine(CultureInfo.InvariantCulture, $"# {RuleId} hardcoded user-facing text");
    builder.AppendLine();
    builder.AppendLine(CultureInfo.InvariantCulture, $"{findings.Count} findings in {findings.Select(f => f.File).Distinct().Count()} files.");

    AppendTable(builder, "By sink", "Sink", findings.GroupBy(f => f.Sink));
    AppendTable(builder, "By project", "Project", findings.GroupBy(f => ProjectOf(f.File)));
    AppendTable(builder, "Top files", "File", findings.GroupBy(f => f.File), limit: 25);

    return builder.ToString();

    static void AppendTable(System.Text.StringBuilder builder, string title, string column, IEnumerable<IGrouping<string, Finding>> groups, int? limit = null)
    {
        builder.AppendLine();
        builder.AppendLine(CultureInfo.InvariantCulture, $"## {title}");
        builder.AppendLine();
        builder.AppendLine(CultureInfo.InvariantCulture, $"| {column} | Findings |");
        builder.AppendLine("|---|---|");

        var ordered = groups.OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal);
        foreach (var group in limit is { } max ? ordered.Take(max) : ordered)
        {
            builder.AppendLine(CultureInfo.InvariantCulture, $"| `{group.Key}` | {group.Count()} |");
        }
    }

    // "src/Aspire.Cli/Commands/InitCommand.cs" -> "src/Aspire.Cli"
    static string ProjectOf(string file)
    {
        var parts = file.Split('/');
        return parts.Length > 2 && parts[0] == "src" ? $"{parts[0]}/{parts[1]}" : parts[0];
    }
}

static string? FindRepoRoot(string start)
{
    for (var directory = new DirectoryInfo(start); directory is not null; directory = directory.Parent)
    {
        if (File.Exists(Path.Combine(directory.FullName, "Aspire.slnx")))
        {
            return directory.FullName;
        }
    }

    return null;
}

static string Shorten(string text)
{
    var singleLine = text.Replace("\r", "\\r").Replace("\n", "\\n");
    return singleLine.Length <= 80 ? singleLine : singleLine[..77] + "...";
}

record Finding(string File, int Line, int Column, string Sink, string Text);

record BaselineKey(string File, string Sink, string Text);
