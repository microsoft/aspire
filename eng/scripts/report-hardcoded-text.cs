// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Reports ASPIRELOC001 (hardcoded user-facing C# text) findings from the SARIF logs written by a build with
// /p:AspireHardcodedTextReportDir=<dir>, and compares them with a counted baseline.
//
// Usage (from the repository root):
//   dotnet run eng/scripts/report-hardcoded-text.cs -- [<sarif-dir>] [--require-build-inventory] [--baseline <file>] [--fail-on-new] [--write-baseline <file>] [--summary <file.md>]
//
// <sarif-dir>       Defaults to artifacts/hardcoded-text.
// --baseline        Lists only findings that aren't covered by the baseline, and counts entries that can be removed.
// --fail-on-new     Returns 1 if findings are not covered by the supplied baseline.
// --require-build-inventory  Rejects missing or unexpected logs compared with the build's inventory.
// --write-baseline  Writes findings as a new baseline only if the report exits successfully.
// --summary         Writes a markdown summary grouped by sink, top-level src directory and file.
//
// Exit code 2 means the report can't run: bad arguments, a missing or invalid baseline,
// unreadable SARIF logs or none at all, a log without the ASPIRELOC002 status, sink list errors or entries that match
// no API in any built project, an analyzer error, or --write-baseline after a build that skipped baselined files.
// See "Report hardcoded C# text" in docs/contributing.md.

using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

const string RuleId = "ASPIRELOC001";
const string StatusRuleId = "ASPIRELOC002";
const string Usage = "Usage (from the repository root): dotnet run eng/scripts/report-hardcoded-text.cs -- [<sarif-dir>] [--require-build-inventory] [--baseline <file>] [--fail-on-new] [--write-baseline <file>] [--summary <file.md>]";

string? sarifArgument = null;
string? baselinePath = null;
string? writeBaselinePath = null;
string? summaryPath = null;
var failOnNew = false;
var requireBuildInventory = false;

for (var i = 0; i < args.Length; i++)
{
    if (!args[i].StartsWith("--", StringComparison.Ordinal))
    {
        if (sarifArgument is not null || string.IsNullOrWhiteSpace(args[i]))
        {
            Console.Error.WriteLine(Usage);
            return 2;
        }

        sarifArgument = args[i];
        continue;
    }

    if (args[i] == "--fail-on-new")
    {
        failOnNew = true;
        continue;
    }

    if (args[i] == "--require-build-inventory")
    {
        requireBuildInventory = true;
        continue;
    }

    // "--baseline --summary out.md" would otherwise read "--summary" as the baseline path.
    // An empty value, like `--summary ''` from an unset shell variable, isn't a usable path either.
    if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(args[i + 1]))
    {
        Console.Error.WriteLine($"Missing value for '{args[i]}'.");
        Console.Error.WriteLine(Usage);
        return 2;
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
            Console.Error.WriteLine(Usage);
            return 2;
    }
}

if (failOnNew && baselinePath is null)
{
    Console.Error.WriteLine("--fail-on-new requires --baseline.");
    return 2;
}

var sarifDirectory = Path.GetFullPath(sarifArgument ?? Path.Combine("artifacts", "hardcoded-text"));
if (!Directory.Exists(sarifDirectory))
{
    Console.Error.WriteLine($"C# hardcoded text report could not run: '{sarifDirectory}' doesn't exist. Build with /p:AspireHardcodedTextReportDir=<dir> first.");
    return 2;
}

// Bad input means the report can't run: an unreadable directory, a SARIF log or baseline that isn't valid, or a
// summary path that can't be written. Return 2 for it, the same as missing SARIF logs, instead of crashing.
try
{
    // A reused directory keeps logs from projects or target frameworks that no longer build, and their findings
    // would leak into the report. Logs from one build are written within minutes of each other, so a wide spread
    // in write times means old logs are mixed in.
    var sarifPaths = Directory.GetFiles(sarifDirectory, "*.sarif");
    var sarifWriteTimes = sarifPaths.Select(File.GetLastWriteTimeUtc).ToList();

    // No logs means the build didn't run in report mode. Treating that as a clean scan would report every baseline
    // entry as removable, and --write-baseline would replace the baseline with an empty one.
    if (sarifWriteTimes.Count == 0)
    {
        Console.Error.WriteLine($"C# hardcoded text report could not run: no SARIF logs in '{sarifDirectory}'. Build with /p:AspireHardcodedTextReportDir=<dir> first.");
        return 2;
    }

    if (sarifWriteTimes.Max() - sarifWriteTimes.Min() > TimeSpan.FromHours(1))
    {
        Console.Error.WriteLine($"warning: SARIF logs in '{sarifDirectory}' were written more than an hour apart. Delete the directory and rebuild so old logs don't add stale findings.");
    }

    if (requireBuildInventory)
    {
        // Each report-enabled compilation writes a marker before CoreCompile, even if the analyzer emits no findings.
        // Checking baseline file coverage alone can't detect a missing compilation with no prior findings.
        var expected = Directory.GetFiles(sarifDirectory, "*.sarif.expected").Select(p => Path.GetFileNameWithoutExtension(p)!);
        var logs = sarifPaths.Select(p => Path.GetFileName(p)!);
        var missing = expected.Except(logs, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var unexpected = logs.Except(expected, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (missing.Length != 0 || unexpected.Length != 0)
        {
            Console.Error.WriteLine("C# hardcoded text report is incomplete: SARIF logs don't match the build inventory. Use a fresh report directory and rebuild.");
            foreach (var name in missing)
            {
                Console.Error.WriteLine($"  Missing: {name}");
            }

            foreach (var name in unexpected)
            {
                Console.Error.WriteLine($"  Unexpected: {name}");
            }

            return 2;
        }
    }

    var repoRoot = FindRepoRoot(sarifDirectory) ?? FindRepoRoot(Directory.GetCurrentDirectory()) ?? Directory.GetCurrentDirectory();
    var scan = ReadScan(sarifDirectory, repoRoot);
    var findings = scan.Findings;

    // The analyzer reports sink list problems and its own exceptions instead of failing the build. Either one means
    // some text wasn't checked, so the report is incomplete.
    if (scan.Errors.Count > 0)
    {
        Console.Error.WriteLine("C# hardcoded text report is incomplete:");
        foreach (var error in scan.Errors.Order(StringComparer.Ordinal))
        {
            Console.Error.WriteLine($"  {error}");
        }

        return 2;
    }

    // An entry that matches no API in any project silently checks nothing, usually after a rename or a typo.
    var unresolved = scan.Entries.Except(scan.ResolvedEntries).Order(StringComparer.Ordinal).ToList();
    if (unresolved.Count > 0)
    {
        Console.Error.WriteLine("C# hardcoded text report is incomplete: these HardcodedTextSinks.txt entries match no API in any built project. Fix or remove them, or build every src project:");
        foreach (var entry in unresolved)
        {
            Console.Error.WriteLine($"  {entry}");
        }

        return 2;
    }

    // Count findings per (file, sink, text) rather than per line. Line numbers shift with unrelated edits, while
    // a count still catches a second copy of the same text added to a file that already has a baselined one.
    var current = findings
        .GroupBy(f => new BaselineKey(f.File, f.Sink, f.Text))
        .ToDictionary(g => g.Key, g => g.OrderBy(f => f.Line).ThenBy(f => f.Column).ToList());

    // A baseline entry can only be judged when its file was analyzed. A file that still exists but no project
    // compiled in report mode (a failed or partial build) would otherwise look fixed. Deleted files are fixed.
    bool WasChecked(string file) => scan.Files.Contains(file) || !File.Exists(Path.Combine(repoRoot, file));

    var listed = findings;
    var removable = 0;
    Dictionary<BaselineKey, int>? baseline = null;
    if (baselinePath is not null)
    {
        baseline = ReadBaseline(baselinePath);
        listed = [];
        foreach (var (key, items) in current)
        {
            // The baseline can't tell which copies are old, so report the last ones in the file as new.
            listed.AddRange(items.Skip(baseline.GetValueOrDefault(key)));
        }

        removable = baseline.Count(b => WasChecked(b.Key.File) && b.Value > (current.TryGetValue(b.Key, out var items) ? items.Count : 0));
    }

    // Same shape as eng/scripts/report-dashboard-hardcoded-text.cs, so both reports read alike:
    //   src/Aspire.Cli/Commands/AddCommand.cs:84:41: IInteractionService.DisplayError(errorMessage): "No packages found."
    foreach (var finding in listed
        .OrderBy(f => f.File, StringComparer.Ordinal)
        .ThenBy(f => f.Line)
        .ThenBy(f => f.Column))
    {
        var encoded = JsonEncodedText.Encode(finding.Text, JavaScriptEncoder.UnsafeRelaxedJsonEscaping);
        Console.WriteLine($"{finding.File}:{finding.Line}:{finding.Column}: {finding.Sink}: \"{encoded}\"");
    }

    var fileCount = current.Keys.Select(k => k.File).Distinct().Count();
    Console.WriteLine($"{findings.Count} candidate(s) in {fileCount} of {scan.Files.Count} C# file(s).");

    if (baselinePath is not null)
    {
        Console.WriteLine($"{listed.Count} not in the baseline; {removable} baseline entries can be lowered or removed.");
    }

    if (summaryPath is not null)
    {
        File.WriteAllText(summaryPath, BuildSummary(findings, fileCount, scan.Files.Count, baselinePath is null ? null : (listed, removable)));
        Console.WriteLine($"Wrote summary to {summaryPath}.");
    }

    if (writeBaselinePath is not null)
    {
        // Writing from a partial build would drop the entries of every project that didn't build. Compare with
        // the baseline being replaced: --baseline, or the file being overwritten.
        var previous = baseline ?? (File.Exists(writeBaselinePath) ? ReadBaseline(writeBaselinePath) : []);
        var notAnalyzed = previous.Keys.Select(k => k.File).Where(f => !WasChecked(f)).Distinct().Order(StringComparer.Ordinal).ToList();
        if (notAnalyzed.Count > 0)
        {
            Console.Error.WriteLine($"C# hardcoded text report won't write the baseline: {notAnalyzed.Count} baselined file(s) weren't analyzed, so their entries would be dropped. Rebuild every src project in report mode. If a project was removed from the build, delete its entries by hand. For example:");
            foreach (var file in notAnalyzed.Take(10))
            {
                Console.Error.WriteLine($"  {file}");
            }

            return 2;
        }

        if (!failOnNew || listed.Count == 0)
        {
            WriteBaseline(writeBaselinePath, current.ToDictionary(c => c.Key, c => c.Value.Count));
            Console.WriteLine($"Wrote baseline to {writeBaselinePath}.");
        }
    }

    return failOnNew && listed.Count > 0 ? 1 : 0;
}
catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or InvalidOperationException or FormatException)
{
    Console.Error.WriteLine($"C# hardcoded text report could not run: {error.Message}");
    return 2;
}

static Scan ReadScan(string sarifDirectory, string repoRoot)
{
    // The same source file can be compiled by several projects (linked shared files) and target frameworks,
    // so identical locations are reported once.
    var unique = new HashSet<Finding>();
    var scan = new Scan([], new(StringComparer.Ordinal), new(StringComparer.Ordinal), new(StringComparer.Ordinal), new(StringComparer.Ordinal));

    foreach (var path in Directory.EnumerateFiles(sarifDirectory, "*.sarif"))
    {
        // Roslyn writes SARIF 2.1 results shaped like:
        //   { "ruleId": "ASPIRELOC001",
        //     "locations": [ { "physicalLocation": { "artifactLocation": { "uri": "file:///repo/src/X.cs" },
        //                                             "region": { "startLine": 64, "startColumn": 23 } } } ],
        //     "properties": { "customProperties": { "Sink": "Symbol.Description", "Text": "..." } } }
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(File.ReadAllText(path));
        }
        catch (JsonException error)
        {
            throw new InvalidDataException($"'{path}' isn't a valid SARIF log: {error.Message}", error);
        }

        // An empty or truncated log isn't a clean scan; treating it as one could empty the baseline. The compiler
        // always writes one run per compilation, so an empty "runs" array means no compilation was recorded.
        if (root?["runs"] is not JsonArray { Count: > 0 } runs)
        {
            throw new InvalidDataException($"'{path}' has no \"runs\" array, or it's empty.");
        }

        foreach (var run in runs)
        {
            // Roslyn writes a "results" array for every run, even a clean one, so a run without it is truncated:
            // https://github.com/dotnet/roslyn/blob/fb6933fd01f77433234d0a31f54a5b024186210b/src/Compilers/Core/Portable/CommandLine/SarifV2ErrorLogger.cs#L48-L54
            if (run?["results"] is not JsonArray results)
            {
                throw new InvalidDataException($"'{path}' has a run without a \"results\" array.");
            }

            var hasStatus = false;
            foreach (var result in results)
            {
                // Roslyn writes a string "ruleId" on every result. Skipping one without it could hide a finding
                // and shrink the baseline, so treat it as an incomplete log.
                var ruleId = StringValue(result?["ruleId"])
                    ?? throw new InvalidDataException($"'{path}' has a result without a string \"ruleId\".");
                if (ruleId == StatusRuleId)
                {
                    // One per compilation, with newline-separated lists:
                    //   { "ruleId": "ASPIRELOC002",
                    //     "properties": { "customProperties": {
                    //       "Files": "/repo/src/A.cs\n/repo/src/B.cs",
                    //       "Entries": "Aspire.Hosting.CommandOptions.Description\n...",
                    //       "ResolvedEntries": "Aspire.Hosting.CommandOptions.Description",
                    //       "Errors": "" } } }
                    hasStatus = true;
                    var status = result!["properties"]?["customProperties"];
                    foreach (var analyzedFile in Lines(status, "Files"))
                    {
                        if (GetSarifRelativePath(repoRoot, analyzedFile, path) is { } relative)
                        {
                            scan.Files.Add(relative);
                        }
                    }

                    scan.Entries.UnionWith(Lines(status, "Entries"));
                    scan.ResolvedEntries.UnionWith(Lines(status, "ResolvedEntries"));
                    scan.Errors.UnionWith(Lines(status, "Errors"));
                    continue;
                }

                if (ruleId != RuleId)
                {
                    continue;
                }

                // A finding silenced with #pragma or [SuppressMessage] stays in the log with a "suppressions"
                // entry. It was reviewed and accepted, so it isn't a candidate.
                if (IsSuppressed(result!))
                {
                    continue;
                }

                var physical = result!["locations"] is JsonArray { Count: > 0 } locations ? locations[0]?["physicalLocation"] : null;
                var uri = StringValue(physical?["artifactLocation"]?["uri"]);
                var properties = result["properties"]?["customProperties"];
                var sink = StringValue(properties?["Sink"]);
                var text = StringValue(properties?["Text"]);
                // Every ASPIRELOC001 diagnostic has a source location and both properties. Skipping an incomplete
                // result would undercount and could shrink the baseline.
                // Lines and columns keep two copies of the same text on different lines from collapsing into one
                // finding, so a missing or malformed one would undercount too.
                if (uri is null || sink is null || text is null ||
                    physical?["region"]?["startLine"] is not JsonValue lineValue || !lineValue.TryGetValue<int>(out var line) ||
                    physical["region"]?["startColumn"] is not JsonValue columnValue || !columnValue.TryGetValue<int>(out var column))
                {
                    throw new InvalidDataException($"'{path}' has an {RuleId} result without a location, \"Sink\" or \"Text\".");
                }

                if (!Uri.TryCreate(uri, UriKind.Absolute, out var fileUri) || !fileUri.IsFile)
                {
                    throw new InvalidDataException($"'{path}' has an {RuleId} result without a valid absolute file URI: '{uri}'.");
                }

                if (GetSarifRelativePath(repoRoot, fileUri.LocalPath, path) is not { } file)
                {
                    continue;
                }

                // Multiline raw strings keep the checkout's line endings, so normalize them to keep LF and CRLF
                // checkouts matching the same baseline entry.
                unique.Add(new Finding(file, line, column, sink, text.ReplaceLineEndings("\n")));
            }

            // Every compilation in report mode writes the status, so a run without it came from an older analyzer
            // or a build that stopped before the end of compilation.
            if (!hasStatus)
            {
                throw new InvalidDataException($"'{path}' has a run without the {StatusRuleId} report status. Delete the directory and rebuild in report mode.");
            }
        }
    }

    scan.Findings.AddRange(unique);
    return scan;

    static IEnumerable<string> Lines(JsonNode? status, string name) =>
        (StringValue(status?[name]) ?? throw new InvalidDataException($"an {StatusRuleId} result has no \"{name}\" property."))
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);
}

static string? GetSarifRelativePath(string repoRoot, string sourcePath, string logPath)
{
    try
    {
        var relative = Path.GetRelativePath(repoRoot, sourcePath).Replace('\\', '/');
        // Linked sources outside the checkout, such as NuGet content files, are not actionable in this repo.
        return relative == ".." || relative.StartsWith("../", StringComparison.Ordinal) || Path.IsPathRooted(relative) ? null : relative;
    }
    catch (ArgumentException error)
    {
        throw new InvalidDataException($"'{logPath}' has an invalid source path: {error.Message}", error);
    }
}

static Dictionary<BaselineKey, int> ReadBaseline(string path)
{
    // A missing baseline would make every finding look new, which usually means a mistyped path.
    if (!File.Exists(path))
    {
        throw new InvalidDataException($"baseline '{path}' doesn't exist.");
    }

    var baseline = new Dictionary<BaselineKey, int>();
    try
    {
        var root = JsonNode.Parse(File.ReadAllText(path));
        if (StringValue(root?["rule"]) != RuleId)
        {
            throw new InvalidDataException($"expected \"rule\" to be \"{RuleId}\".");
        }

        foreach (var entry in root?["entries"]?.AsArray() ?? throw new InvalidDataException("missing \"entries\" array."))
        {
            var key = new BaselineKey(
                entry?["file"]?.GetValue<string>() ?? throw new InvalidDataException("an entry has no \"file\"."),
                entry["sink"]?.GetValue<string>() ?? throw new InvalidDataException("an entry has no \"sink\"."),
                entry["text"]?.GetValue<string>().ReplaceLineEndings("\n") ?? throw new InvalidDataException("an entry has no \"text\"."));
            var count = entry["count"]?.GetValue<int>() ?? throw new InvalidDataException("an entry has no \"count\".");

            // A count of zero or less never matches anything, and a duplicate would silently replace the first
            // count. Both mean the file was edited by hand incorrectly.
            if (count <= 0)
            {
                throw new InvalidDataException($"the entry for {key.File} \"{key.Text}\" has count {count}; counts must be positive.");
            }

            if (!baseline.TryAdd(key, count))
            {
                throw new InvalidDataException($"{key.File} {key.Sink} \"{key.Text}\" is listed more than once.");
            }
        }
    }
    catch (Exception error) when (error is JsonException or InvalidDataException or InvalidOperationException)
    {
        throw new InvalidDataException($"'{path}' isn't a valid baseline: {error.Message}", error);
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

static string BuildSummary(List<Finding> findings, int fileCount, int analyzedFileCount, (List<Finding> Listed, int Removable)? comparison)
{
    var builder = new System.Text.StringBuilder();
    builder.AppendLine(CultureInfo.InvariantCulture, $"# {RuleId} hardcoded user-facing text");
    builder.AppendLine();
    builder.AppendLine(CultureInfo.InvariantCulture, $"{findings.Count} candidate(s) in {fileCount} of {analyzedFileCount} C# file(s).");

    // With a baseline, lead with what this change added, since that's what a reviewer acts on.
    if (comparison is var (listed, removable))
    {
        builder.AppendLine();
        builder.AppendLine(CultureInfo.InvariantCulture, $"{listed.Count} not in the baseline; {removable} baseline entries can be lowered or removed.");

        if (listed.Count > 0)
        {
            const int MaxListed = 50;
            builder.AppendLine();
            builder.AppendLine("## Not in the baseline");
            builder.AppendLine();
            builder.AppendLine("| Location | Sink | Text |");
            builder.AppendLine("|---|---|---|");
            foreach (var finding in listed.OrderBy(f => f.File, StringComparer.Ordinal).ThenBy(f => f.Line).ThenBy(f => f.Column).Take(MaxListed))
            {
                builder.AppendLine(CultureInfo.InvariantCulture, $"| `{finding.File}:{finding.Line}` | `{finding.Sink}` | {Cell(finding.Text)} |");
            }

            if (listed.Count > MaxListed)
            {
                builder.AppendLine();
                builder.AppendLine(CultureInfo.InvariantCulture, $"{listed.Count - MaxListed} more are in the step log.");
            }
        }
    }

    AppendTable(builder, "By sink", "Sink", findings.GroupBy(f => f.Sink));
    AppendTable(builder, "By directory", "Directory", findings.GroupBy(f => DirectoryOf(f.File)));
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

    // Markdown table cells can't hold raw pipes or newlines.
    // GitHub renders step summaries as Markdown with inline HTML, so "<none>" would disappear and "|" would split
    // the cell. Encode HTML, escape pipes and keep line breaks visible.
    static string Cell(string text) => System.Net.WebUtility.HtmlEncode(text).Replace("|", "\\|").ReplaceLineEndings("<br>");

    // "src/Aspire.Cli/Commands/InitCommand.cs" -> "src/Aspire.Cli"
    static string DirectoryOf(string file)
    {
        var parts = file.Split('/');
        return parts.Length > 2 && parts[0] == "src" ? $"{parts[0]}/{parts[1]}" : parts[0];
    }
}

// A result is suppressed when at least one suppression is accepted. No "status" means accepted. Rejected and
// under-review suppressions leave the result visible, as in Microsoft's SARIF viewer samples:
// https://github.com/microsoft/sarif-tutorials/blob/main/samples/Suppressions.sarif
//   "suppressions": [{ "kind": "inSource" }]                        -> suppressed (Roslyn writes this for #pragma)
//   "suppressions": [{ "kind": "inSource", "status": "rejected" }]  -> still a finding
static bool IsSuppressed(JsonNode result) =>
    result["suppressions"] is JsonArray suppressions &&
    suppressions.Any(suppression => suppression is not null && SuppressionStatus(suppression) == "accepted");

// A status that's present but not a string, like false or 123, is a malformed log, not an accepted suppression.
static string SuppressionStatus(JsonNode suppression) => suppression["status"] switch
{
    null => "accepted",
    var status => StringValue(status) ?? throw new InvalidDataException("a suppression has a \"status\" that isn't a string.")
};

// Returns null for a missing or non-string node, so a malformed log is reported as incomplete instead of throwing.
static string? StringValue(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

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

record Finding(string File, int Line, int Column, string Sink, string Text);

// Files, entries and errors are merged across every compilation's ASPIRELOC002 status.
record Scan(List<Finding> Findings, HashSet<string> Files, HashSet<string> Entries, HashSet<string> ResolvedEntries, HashSet<string> Errors);

record BaselineKey(string File, string Sink, string Text);
