// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using System.Text.Json.Nodes;
using Xunit;

namespace Infrastructure.Tests;

/// <summary>
/// Runs tools/scripts/HardcodedTextReport.cs against synthetic SARIF logs.
/// </summary>
public sealed class HardcodedTextReportToolTests : IDisposable
{
    private const string Sink = "Ui.Show(message)";

    private readonly TemporaryWorkspace _workspace;
    private readonly ITestOutputHelper _output;
    private readonly string _sarifDirectory;

    public HardcodedTextReportToolTests(ITestOutputHelper output)
    {
        _output = output;
        _workspace = TemporaryWorkspace.Create(output);

        // The tool makes paths relative to the nearest directory with Aspire.slnx.
        File.WriteAllText(Path.Combine(_workspace.Path, "Aspire.slnx"), "<Solution />");
        _sarifDirectory = Path.Combine(_workspace.Path, "sarif");
        Directory.CreateDirectory(_sarifDirectory);
    }

    public void Dispose() => _workspace.Dispose();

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
                "ASPIRELOC001: 3 hardcoded user-facing strings in 2 files.",
                "1 not in the baseline; 2 baseline entries can be lowered or removed.",
                $"  src/App/X.cs(20,1): \"Hello\" -> {Sink}",
                $"Wrote baseline to {newBaselinePath}."
            ],
            Lines(result.Output));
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
                "ASPIRELOC001: 3 hardcoded user-facing strings in 2 files.",
                "0 not in the baseline; 0 baseline entries can be lowered or removed."
            ],
            Lines(roundTrip.Output));
    }

    [Fact]
    public async Task EmptyDirectoryFailsWithoutOverwritingBaseline()
    {
        var baselinePath = Path.Combine(_workspace.Path, "baseline.json");
        WriteBaseline(baselinePath, ("src/App/X.cs", "Hello", 1));
        var original = File.ReadAllText(baselinePath);

        var result = await RunToolAsync(_sarifDirectory, "--write-baseline", baselinePath);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("No SARIF logs found", result.Error, StringComparison.Ordinal);
        Assert.Equal(original, File.ReadAllText(baselinePath));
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

    private async Task<ReportResult> RunToolAsync(params string[] args)
    {
        ProcessStartInfo processStartInfo = new()
        {
            FileName = Path.Combine(RepoRoot.Path, OperatingSystem.IsWindows() ? "dotnet.cmd" : "dotnet.sh"),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = _workspace.Path
        };

        processStartInfo.ArgumentList.Add("run");
        processStartInfo.ArgumentList.Add(Path.Combine(RepoRoot.Path, "tools", "scripts", "HardcodedTextReport.cs"));
        processStartInfo.ArgumentList.Add("--");
        foreach (var arg in args)
        {
            processStartInfo.ArgumentList.Add(arg);
        }

        using var process = new Process { StartInfo = processStartInfo };
        process.Start();

        // Read both streams concurrently so a full pipe buffer can't deadlock the tool.
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();

        // The first run compiles the file-based app, which can take a while on a cold machine.
        using var cancellationTokenSource = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        try
        {
            await process.WaitForExitAsync(cancellationTokenSource.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }

        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);
        _output.WriteLine(stdout);
        _output.WriteLine(stderr);

        return new ReportResult(process.ExitCode, stdout, stderr);
    }

    private sealed record ReportResult(int ExitCode, string Output, string Error);
}
