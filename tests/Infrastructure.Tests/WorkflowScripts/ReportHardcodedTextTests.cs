// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json.Nodes;
using VerifyXunit;
using Xunit;

namespace Infrastructure.Tests;

/// <summary>
/// Runs eng/scripts/report-hardcoded-text.cs against synthetic SARIF logs.
/// </summary>
public sealed class ReportHardcodedTextTests : IDisposable
{
    private const string Sink = "Ui.Show(message)";

    private static readonly string[] s_analyzedFiles = ["src/App/X.cs", "src/App/Y.cs", "src/App/Z.cs"];

    private static readonly string s_appPath = Path.Combine(RepoRoot.Path, "eng", "scripts", "report-hardcoded-text.cs");

    private readonly TemporaryWorkspace _workspace;
    private readonly ITestOutputHelper _output;
    private readonly string _sarifDirectory;

    public ReportHardcodedTextTests(ITestOutputHelper output)
    {
        _output = output;
        _workspace = TemporaryWorkspace.Create(output);

        // The tool makes paths relative to the nearest directory with Aspire.slnx.
        File.WriteAllText(Path.Combine(_workspace.Path, "Aspire.slnx"), "<Solution />");
        _sarifDirectory = Path.Combine(_workspace.Path, "sarif");
        Directory.CreateDirectory(_sarifDirectory);

        // WriteSarif reports these files as analyzed, so the summary line's denominator is 3. Files that exist but
        // weren't analyzed matter to --write-baseline.
        foreach (var file in s_analyzedFiles.Append("src/Other/W.cs"))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(_workspace.Path, file))!);
            File.WriteAllText(Path.Combine(_workspace.Path, file), "");
        }
    }

    public void Dispose() => _workspace.Dispose();

    [Fact]
    public async Task ListsEveryFindingWithoutBaseline()
    {
        WriteSarif("App.net10.0.sarif",
            ("src/App/Y.cs", 5, "Say \"Bye\""),
            ("src/App/X.cs", 20, "Hello"),
            ("src/App/X.cs", 10, "Hello"));

        var result = await RunToolAsync(_sarifDirectory);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(
            [
                $"src/App/X.cs:10:1: {Sink}: \"Hello\"",
                $"src/App/X.cs:20:1: {Sink}: \"Hello\"",
                $"src/App/Y.cs:5:1: {Sink}: \"Say \\\"Bye\\\"\"",
                "3 candidate(s) in 2 of 3 C# file(s)."
            ],
            Lines(result.StandardOutput));
    }

    [Fact]
    public async Task SkipsOnlyAcceptedSuppressions()
    {
        WriteSarif("App.net10.0.sarif",
            ("src/App/X.cs", 10, "Accepted"),
            ("src/App/X.cs", 20, "Rejected"),
            ("src/App/X.cs", 30, "Under review"),
            ("src/App/X.cs", 40, "Plain"));
        var path = Path.Combine(_sarifDirectory, "App.net10.0.sarif");
        var root = JsonNode.Parse(File.ReadAllText(path))!;
        var results = root["runs"]![0]!["results"]!;
        // results[0] is the ASPIRELOC002 status.
        results[1]!["suppressions"] = new JsonArray((JsonNode)new JsonObject { ["kind"] = "inSource" });
        results[2]!["suppressions"] = new JsonArray((JsonNode)new JsonObject { ["kind"] = "inSource", ["status"] = "rejected" });
        results[3]!["suppressions"] = new JsonArray((JsonNode)new JsonObject { ["kind"] = "external", ["status"] = "underReview" });
        File.WriteAllText(path, root.ToJsonString());
        var baselinePath = Path.Combine(_workspace.Path, "baseline.json");
        WriteBaseline(baselinePath, ("src/App/X.cs", "Rejected", 1), ("src/App/X.cs", "Under review", 1), ("src/App/X.cs", "Plain", 1));

        var result = await RunToolAsync(_sarifDirectory, "--fail-on-new", "--baseline", baselinePath);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(
            [
                "3 candidate(s) in 1 of 3 C# file(s).",
                "0 not in the baseline; 0 baseline entries can be lowered or removed."
            ],
            Lines(result.StandardOutput));
    }

    [Fact]
    public async Task ComparesCountsWithBaselineAndRoundTrips()
    {
        // App.net10.0 and App.net8.0 both compile src/App/X.cs, so line 10 is reported twice but counts once.
        WriteSarif("App.net10.0.sarif",
            ("src/App/X.cs", 10, "Hello"),
            ("src/App/X.cs", 20, "Hello"),
            ("src/App/Y.cs", 5, "Bye"));
        WriteSarif("App.net8.0.sarif",
            ("src/App/X.cs", 10, "Hello"));

        var baselinePath = Path.Combine(_workspace.Path, "baseline.json");
        WriteBaseline(baselinePath,
            ("src/App/X.cs", "Hello", 1),
            ("src/App/Y.cs", "Bye", 2),
            ("src/App/Z.cs", "Gone", 1));

        var newBaselinePath = Path.Combine(_workspace.Path, "new-baseline.json");
        var result = await RunToolAsync(_sarifDirectory, "--baseline", baselinePath, "--write-baseline", newBaselinePath, "--fail-on-new");

        Assert.Equal(1, result.ExitCode);
        Assert.Equal(
            [
                $"src/App/X.cs:20:1: {Sink}: \"Hello\"",
                "3 candidate(s) in 2 of 3 C# file(s).",
                "1 not in the baseline; 2 baseline entries can be lowered or removed."
            ],
            Lines(result.StandardOutput));
        Assert.False(File.Exists(newBaselinePath));

        var refresh = await RunToolAsync(_sarifDirectory, "--baseline", baselinePath, "--write-baseline", newBaselinePath);
        Assert.Equal(0, refresh.ExitCode);
        Assert.Equal(
            """
            {
              "rule": "ASPIRELOC001",
              "entries": [
                {
                  "file": "src/App/X.cs",
                  "sink": "Ui.Show(message)",
                  "text": "Hello",
                  "count": 2
                },
                {
                  "file": "src/App/Y.cs",
                  "sink": "Ui.Show(message)",
                  "text": "Bye",
                  "count": 1
                }
              ]
            }

            """.ReplaceLineEndings("\n"),
            File.ReadAllText(newBaselinePath).ReplaceLineEndings("\n"));

        var roundTrip = await RunToolAsync(_sarifDirectory, "--baseline", newBaselinePath, "--fail-on-new");

        Assert.Equal(0, roundTrip.ExitCode);
        Assert.Equal(
            [
                "3 candidate(s) in 2 of 3 C# file(s).",
                "0 not in the baseline; 0 baseline entries can be lowered or removed."
            ],
            Lines(roundTrip.StandardOutput));
    }

    [Theory]
    [InlineData("ASPIRELOC002")]
    [InlineData(null)]
    public async Task InvalidBaselineRuleIsIncomplete(string? rule)
    {
        WriteSarif("App.net10.0.sarif", ("src/App/X.cs", 10, "Hello"));
        var baselinePath = Path.Combine(_workspace.Path, "baseline.json");
        var baseline = new JsonObject { ["entries"] = new JsonArray() };
        if (rule is not null)
        {
            baseline["rule"] = rule;
        }

        File.WriteAllText(baselinePath, baseline.ToJsonString());

        var result = await RunToolAsync(_sarifDirectory, "--baseline", baselinePath, "--fail-on-new");

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("expected \"rule\" to be \"ASPIRELOC001\".", result.StandardError, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("App.net10.0.sarif", 0, "")]
    [InlineData("Lib.net10.0.sarif", 2, "Missing: Lib.net10.0.sarif")]
    [InlineData(null, 2, "Unexpected: App.net10.0.sarif")]
    public async Task VerifiesTheBuildInventory(string? marker, int expectedExitCode, string diagnostic)
    {
        WriteSarif("App.net10.0.sarif");
        if (marker is not null)
        {
            File.WriteAllText(Path.Combine(_sarifDirectory, marker + ".expected"), marker);
        }

        var replacement = Path.Combine(_workspace.Path, "replacement.json");
        var result = await RunToolAsync(_sarifDirectory, "--require-build-inventory", "--write-baseline", replacement);

        Assert.Equal(expectedExitCode, result.ExitCode);
        Assert.Equal(expectedExitCode == 0, File.Exists(replacement));
        if (expectedExitCode == 0)
        {
            Assert.Equal("", result.StandardError);
        }
        else
        {
            Assert.Contains(diagnostic, result.StandardError, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("../Outside.cs", 0)]
    [InlineData("src/App/X.cs", 1)]
    public async Task OnlyFindingsWithinTheCheckoutAffectEnforcement(string file, int expectedExitCode)
    {
        WriteSarif("App.net10.0.sarif", (file, 10, "Hello"));
        var baselinePath = Path.Combine(_workspace.Path, "baseline.json");
        WriteBaseline(baselinePath);

        var result = await RunToolAsync(_sarifDirectory, "--baseline", baselinePath, "--fail-on-new");

        Assert.Equal(expectedExitCode, result.ExitCode);
        Assert.Equal($"{expectedExitCode} not in the baseline; 0 baseline entries can be lowered or removed.", Lines(result.StandardOutput)[^1]);
    }

    [Fact]
    public async Task EmptyDirectoryFailsWithoutOverwritingBaseline()
    {
        var baselinePath = Path.Combine(_workspace.Path, "baseline.json");
        WriteBaseline(baselinePath, ("src/App/X.cs", "Hello", 1));
        var original = File.ReadAllText(baselinePath);

        var result = await RunToolAsync(_sarifDirectory, "--write-baseline", baselinePath);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("no SARIF logs", result.StandardError, StringComparison.Ordinal);
        Assert.Equal(original, File.ReadAllText(baselinePath));
    }

    [Fact]
    public async Task OptionWithoutValueFailsWithoutWriting()
    {
        WriteSarif("App.net10.0.sarif", ("src/App/X.cs", 10, "Hello"));

        var result = await RunToolAsync(_sarifDirectory, "--write-baseline", "--summary", "summary.md");

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("Missing value for '--write-baseline'", result.StandardError, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(_workspace.Path, "--summary")));
        Assert.False(File.Exists(Path.Combine(_workspace.Path, "summary.md")));
    }

    [Fact]
    public async Task EmptyPathArgumentsFail()
    {
        WriteSarif("App.net10.0.sarif", ("src/App/X.cs", 10, "Hello"));

        var emptySummary = await RunToolAsync(_sarifDirectory, "--summary", "");
        var emptyDirectory = await RunToolAsync("");

        Assert.Equal(2, emptySummary.ExitCode);
        Assert.Contains("Missing value for '--summary'", emptySummary.StandardError, StringComparison.Ordinal);
        Assert.Equal(2, emptyDirectory.ExitCode);
    }

    [Fact]
    public async Task MissingOrInvalidBaselineFails()
    {
        WriteSarif("App.net10.0.sarif", ("src/App/X.cs", 10, "Hello"));
        var invalidBaseline = Path.Combine(_workspace.Path, "invalid.json");
        File.WriteAllText(invalidBaseline, "not json");

        var missing = await RunToolAsync(_sarifDirectory, "--baseline", Path.Combine(_workspace.Path, "missing.json"));
        var invalid = await RunToolAsync(_sarifDirectory, "--baseline", invalidBaseline);

        Assert.Equal(2, missing.ExitCode);
        Assert.Contains("doesn't exist", missing.StandardError, StringComparison.Ordinal);
        Assert.Equal(2, invalid.ExitCode);
        Assert.Contains("isn't a valid baseline", invalid.StandardError, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{}", "has no \"runs\" array")]
    [InlineData("""{"runs":[]}""", "has no \"runs\" array")]
    [InlineData("""{"runs":[{}]}""", "without a \"results\" array")]
    [InlineData("""{"runs":[null]}""", "without a \"results\" array")]
    [InlineData("""{"runs":[{"results":[{"ruleId":123}]}]}""", "without a string \"ruleId\"")]
    [InlineData("""{"runs":[{"results":[{"ruleId":"ASPIRELOC001"}]}]}""", "without a location")]
    [InlineData("""{"runs":[{"results":[{"ruleId":"ASPIRELOC001","locations":[]}]}]}""", "without a location")]
    [InlineData("""{"runs":[{"results":[{"ruleId":"ASPIRELOC001","locations":[{"physicalLocation":{"artifactLocation":{"uri":"file:///src/X.cs"},"region":{"startLine":"10","startColumn":1}}}],"properties":{"customProperties":{"Sink":"S","Text":"Hello"}}}]}]}""", "without a location")]
    public async Task IncompleteSarifLogFailsWithoutOverwritingBaseline(string sarif, string error)
    {
        File.WriteAllText(Path.Combine(_sarifDirectory, "App.net10.0.sarif"), sarif);
        var baselinePath = Path.Combine(_workspace.Path, "baseline.json");
        WriteBaseline(baselinePath, ("src/App/X.cs", "Hello", 1));
        var original = File.ReadAllText(baselinePath);

        var result = await RunToolAsync(_sarifDirectory, "--write-baseline", baselinePath);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains(error, result.StandardError, StringComparison.Ordinal);
        Assert.Equal(original, File.ReadAllText(baselinePath));
    }

    [Theory]
    [InlineData("file:///src/bad%00.cs")]
    [InlineData("https://example.com/src/X.cs")]
    public async Task InvalidFindingUriFailsWithoutOverwritingBaseline(string uri)
    {
        const string logName = "App.net10.0.sarif";
        WriteSarif(logName, ("src/App/X.cs", 10, "Hello"));
        var path = Path.Combine(_sarifDirectory, logName);
        var log = JsonNode.Parse(File.ReadAllText(path))!;
        log["runs"]![0]!["results"]![1]!["locations"]![0]!["physicalLocation"]!["artifactLocation"]!["uri"] = uri;
        File.WriteAllText(path, log.ToJsonString());

        var baselinePath = Path.Combine(_workspace.Path, "baseline.json");
        WriteBaseline(baselinePath, ("src/App/X.cs", "Hello", 1));
        var original = File.ReadAllText(baselinePath);

        var result = await RunToolAsync(_sarifDirectory, "--write-baseline", baselinePath);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains(logName, result.StandardError, StringComparison.Ordinal);
        Assert.Equal(original, File.ReadAllText(baselinePath));
    }

    [Fact]
    public async Task CrlfTextMatchesLfBaseline()
    {
        WriteSarif("App.net10.0.sarif", ("src/App/X.cs", 10, "First line\r\nSecond line"));
        var baselinePath = Path.Combine(_workspace.Path, "baseline.json");
        WriteBaseline(baselinePath, ("src/App/X.cs", "First line\nSecond line", 1));

        var result = await RunToolAsync(_sarifDirectory, "--baseline", baselinePath);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(
            [
                "1 candidate(s) in 1 of 3 C# file(s).",
                "0 not in the baseline; 0 baseline entries can be lowered or removed."
            ],
            Lines(result.StandardOutput));
    }

    [Fact]
    public async Task NonStringSuppressionStatusFails()
    {
        WriteSarif("App.net10.0.sarif", ("src/App/X.cs", 10, "Hello"));
        var path = Path.Combine(_sarifDirectory, "App.net10.0.sarif");
        var root = JsonNode.Parse(File.ReadAllText(path))!;
        root["runs"]![0]!["results"]![1]!["suppressions"] = new JsonArray((JsonNode)new JsonObject { ["kind"] = "inSource", ["status"] = false });
        File.WriteAllText(path, root.ToJsonString());

        var result = await RunToolAsync(_sarifDirectory);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("\"status\" that isn't a string", result.StandardError, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0, "counts must be positive")]
    [InlineData(-1, "counts must be positive")]
    [InlineData(1, "is listed more than once")]
    public async Task InvalidBaselineCountsFail(int count, string error)
    {
        WriteSarif("App.net10.0.sarif", ("src/App/X.cs", 10, "Hello"));
        var baselinePath = Path.Combine(_workspace.Path, "baseline.json");
        if (count > 0)
        {
            WriteBaseline(baselinePath, ("src/App/X.cs", "Hello", 1), ("src/App/X.cs", "Hello", count));
        }
        else
        {
            WriteBaseline(baselinePath, ("src/App/X.cs", "Hello", count));
        }

        var result = await RunToolAsync(_sarifDirectory, "--baseline", baselinePath);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains(error, result.StandardError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunWithoutStatusFails()
    {
        WriteSarif("App.net10.0.sarif", status: null, ("src/App/X.cs", 10, "Hello"));

        var result = await RunToolAsync(_sarifDirectory);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("without the ASPIRELOC002 report status", result.StandardError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnalyzerErrorsFail()
    {
        WriteSarif("App.net10.0.sarif", Status(errors: ["HardcodedTextSinks.txt(12): unknown option 'mark'."]), ("src/App/X.cs", 10, "Hello"));
        var baselinePath = Path.Combine(_workspace.Path, "baseline.json");
        WriteBaseline(baselinePath);

        var result = await RunToolAsync(_sarifDirectory, "--fail-on-new", "--baseline", baselinePath);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("unknown option 'mark'", result.StandardError, StringComparison.Ordinal);
        Assert.Empty(result.StandardOutput);
    }

    [Fact]
    public async Task EntryResolvedInNoProjectFails()
    {
        // Ui.Hide is unresolved in both logs. Ui.Show resolves in one, which is enough.
        WriteSarif("App.net10.0.sarif", Status(entries: [Sink, "Ui.Hide(message)"], resolvedEntries: []), ("src/App/X.cs", 10, "Hello"));
        WriteSarif("Lib.net10.0.sarif", Status(entries: [Sink, "Ui.Hide(message)"], resolvedEntries: [Sink]));

        var result = await RunToolAsync(_sarifDirectory);

        Assert.Equal(2, result.ExitCode);
        Assert.Equal(
            [
                "C# hardcoded text report is incomplete: these HardcodedTextSinks.txt entries match no API in any built project. Fix or remove them, or build every src project:",
                "  Ui.Hide(message)"
            ],
            Lines(result.StandardError));
    }

    [Fact]
    public async Task WriteBaselineRefusesWhenBaselinedFileWasNotAnalyzed()
    {
        // src/Other/W.cs exists but no log analyzed it, like a project that failed to build. src/Gone.cs doesn't
        // exist anymore, so its entry can be dropped.
        WriteSarif("App.net10.0.sarif", ("src/App/X.cs", 10, "Hello"));
        var baselinePath = Path.Combine(_workspace.Path, "baseline.json");
        WriteBaseline(baselinePath, ("src/App/X.cs", "Hello", 1), ("src/Other/W.cs", "Kept", 1), ("src/Gone.cs", "Gone", 1));
        var original = File.ReadAllText(baselinePath);

        var compare = await RunToolAsync(_sarifDirectory, "--baseline", baselinePath);
        var write = await RunToolAsync(_sarifDirectory, "--write-baseline", baselinePath);

        Assert.Equal(0, compare.ExitCode);
        Assert.Equal(
            [
                "1 candidate(s) in 1 of 3 C# file(s).",
                "0 not in the baseline; 1 baseline entries can be lowered or removed."
            ],
            Lines(compare.StandardOutput));
        Assert.Equal(2, write.ExitCode);
        Assert.Contains("1 baselined file(s) weren't analyzed", write.StandardError, StringComparison.Ordinal);
        Assert.Contains("  src/Other/W.cs", write.StandardError, StringComparison.Ordinal);
        Assert.Equal(original, File.ReadAllText(baselinePath));
    }

    [Fact]
    public async Task SummaryLeadsWithFindingsNotInBaseline()
    {
        WriteSarif("App.net10.0.sarif",
            ("src/App/X.cs", 10, "Hello"),
            ("src/App/X.cs", 20, "Hello"),
            ("src/App/Y.cs", 5, "Pipe | <none> and\nnewline"));
        var baselinePath = Path.Combine(_workspace.Path, "baseline.json");
        WriteBaseline(baselinePath, ("src/App/X.cs", "Hello", 1));
        var summaryPath = Path.Combine(_workspace.Path, "summary.md");

        var result = await RunToolAsync(_sarifDirectory, "--baseline", baselinePath, "--summary", summaryPath);

        Assert.Equal(0, result.ExitCode);
        await Verifier.Verify(File.ReadAllText(summaryPath), "md").UseDirectory("Snapshots");
    }

    [Fact]
    public async Task SummaryWithoutBaselineListsTotalsOnly()
    {
        WriteSarif("App.net10.0.sarif", ("src/App/X.cs", 10, "Hello"));
        var summaryPath = Path.Combine(_workspace.Path, "summary.md");

        var result = await RunToolAsync(_sarifDirectory, "--summary", summaryPath);

        Assert.Equal(0, result.ExitCode);
        await Verifier.Verify(File.ReadAllText(summaryPath), "md").UseDirectory("Snapshots");
    }

    private void WriteSarif(string fileName, params (string File, int Line, string Text)[] findings) =>
        WriteSarif(fileName, Status(), findings);

    private JsonObject Status(string[]? files = null, string[]? entries = null, string[]? resolvedEntries = null, string[]? errors = null) => new()
    {
        ["ruleId"] = "ASPIRELOC002",
        ["properties"] = new JsonObject
        {
            ["customProperties"] = new JsonObject
            {
                // The analyzer writes absolute paths. One outside the checkout, like a NuGet content file, isn't counted.
                ["Files"] = string.Join("\n", (files ?? s_analyzedFiles).Select(f => Path.Combine(_workspace.Path, f)).Append(Path.Combine(Path.GetTempPath(), "Outside.cs"))),
                ["Entries"] = string.Join("\n", entries ?? [Sink]),
                ["ResolvedEntries"] = string.Join("\n", resolvedEntries ?? [Sink]),
                ["Errors"] = string.Join("\n", errors ?? [])
            }
        }
    };

    private void WriteSarif(string fileName, JsonObject? status, params (string File, int Line, string Text)[] findings)
    {
        var results = new JsonArray();
        if (status is not null)
        {
            results.Add((JsonNode)status);
        }

        foreach (var (file, line, text) in findings)
        {
            results.Add((JsonNode)new JsonObject
            {
                ["ruleId"] = "ASPIRELOC001",
                ["locations"] = new JsonArray((JsonNode)new JsonObject
                {
                    ["physicalLocation"] = new JsonObject
                    {
                        ["artifactLocation"] = new JsonObject { ["uri"] = new Uri(Path.Combine(_workspace.Path, file)).AbsoluteUri },
                        ["region"] = new JsonObject { ["startLine"] = line, ["startColumn"] = 1 }
                    }
                }),
                ["properties"] = new JsonObject
                {
                    ["customProperties"] = new JsonObject { ["Sink"] = Sink, ["Text"] = text }
                }
            });
        }

        // Results from other rules in the same log are ignored.
        results.Add((JsonNode)new JsonObject { ["ruleId"] = "CA1000" });

        var root = new JsonObject { ["runs"] = new JsonArray((JsonNode)new JsonObject { ["results"] = results }) };
        File.WriteAllText(Path.Combine(_sarifDirectory, fileName), root.ToJsonString());
    }

    private static void WriteBaseline(string path, params (string File, string Text, int Count)[] entries)
    {
        var array = new JsonArray();
        foreach (var (file, text, count) in entries)
        {
            array.Add((JsonNode)new JsonObject { ["file"] = file, ["sink"] = Sink, ["text"] = text, ["count"] = count });
        }

        File.WriteAllText(path, new JsonObject { ["rule"] = "ASPIRELOC001", ["entries"] = array }.ToJsonString());
    }

    private static string[] Lines(string output) =>
        output.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);

    private Task<ProcessResult> RunToolAsync(params string[] args)
    {
        // Use the repository SDK that runs this test so the file-based app builds with the pinned SDK.
        var dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
        return TestProcessRunner.RunAsync(_output, dotnet, ["run", s_appPath, "--", .. args], _workspace.Path);
    }
}
