// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json.Nodes;
using Xunit;

namespace Infrastructure.Tests;

/// <summary>
/// Runs eng/scripts/report-hardcoded-text.cs against synthetic SARIF logs.
/// </summary>
public sealed class ReportHardcodedTextTests : IDisposable
{
    private const string Sink = "Ui.Show(message)";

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

        // The summary line counts C# files under src/; bin/ and obj/ are skipped.
        foreach (var file in new[] { "src/App/X.cs", "src/App/Y.cs", "src/App/Z.cs", "src/App/obj/Generated.cs" })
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
        results[0]!["suppressions"] = new JsonArray((JsonNode)new JsonObject { ["kind"] = "inSource" });
        results[1]!["suppressions"] = new JsonArray((JsonNode)new JsonObject { ["kind"] = "inSource", ["status"] = "rejected" });
        results[2]!["suppressions"] = new JsonArray((JsonNode)new JsonObject { ["kind"] = "external", ["status"] = "underReview" });
        File.WriteAllText(path, root.ToJsonString());

        var result = await RunToolAsync(_sarifDirectory);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(
            [
                $"src/App/X.cs:20:1: {Sink}: \"Rejected\"",
                $"src/App/X.cs:30:1: {Sink}: \"Under review\"",
                $"src/App/X.cs:40:1: {Sink}: \"Plain\"",
                "3 candidate(s) in 1 of 3 C# file(s)."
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
        var result = await RunToolAsync(_sarifDirectory, "--baseline", baselinePath, "--write-baseline", newBaselinePath);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(
            [
                $"src/App/X.cs:20:1: {Sink}: \"Hello\"",
                "3 candidate(s) in 2 of 3 C# file(s).",
                "1 not in the baseline; 2 baseline entries can be lowered or removed.",
                $"Wrote baseline to {newBaselinePath}."
            ],
            Lines(result.StandardOutput));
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

        var roundTrip = await RunToolAsync(_sarifDirectory, "--baseline", newBaselinePath);

        Assert.Equal(0, roundTrip.ExitCode);
        Assert.Equal(
            [
                "3 candidate(s) in 2 of 3 C# file(s).",
                "0 not in the baseline; 0 baseline entries can be lowered or removed."
            ],
            Lines(roundTrip.StandardOutput));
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

    private void WriteSarif(string fileName, params (string File, int Line, string Text)[] findings)
    {
        var results = new JsonArray();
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
