// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json;
using Aspire.TestUtilities;
using Xunit;

namespace Infrastructure.Tests;

/// <summary>
/// Tests for eng/scripts/split-test-matrix-by-deps.ps1
/// </summary>
public class SplitTestMatrixByDepsTests : IDisposable
{
    private readonly TemporaryWorkspace _workspace;
    private readonly string _scriptPath;
    private readonly string _githubOutputFile;
    private readonly ITestOutputHelper _output;

    public SplitTestMatrixByDepsTests(ITestOutputHelper output)
    {
        _output = output;
        _workspace = TemporaryWorkspace.Create(output);
        _scriptPath = Path.Combine(RepoRoot.Path, "eng", "scripts", "split-test-matrix-by-deps.ps1");
        _githubOutputFile = Path.Combine(_workspace.Path, "github_output.txt");
        File.WriteAllText(_githubOutputFile, "");
    }

    public void Dispose() => _workspace.Dispose();

    [Fact]
    [RequiresTools(["pwsh"])]
    public async Task SplitsNoDepsTestsIntoNoNugetsBucket()
    {
        var matrixJson = BuildMatrixJson(
            new { name = "A", shortname = "a", runs_on = "ubuntu-latest" },
            new { name = "B", shortname = "b", runs_on = "ubuntu-latest" });

        var result = await RunScript(allTestsMatrix: matrixJson);

        result.EnsureSuccessful();

        var outputs = ParseGitHubOutputFile();
        Assert.Equal(2, outputs["tests_matrix_no_nugets"].Include.Length);
        Assert.Empty(outputs["tests_matrix_requires_nugets_linux"].Include);
        Assert.Empty(outputs["tests_matrix_requires_cli_archive"].Include);
    }

    [Fact]
    [RequiresTools(["pwsh"])]
    public async Task SplitsRequiresNugetsTestsIntoRequiresNugetsBucket()
    {
        var matrixJson = BuildMatrixJson(
            new { name = "Plain", shortname = "p", runs_on = "ubuntu-latest" },
            new { name = "NugetTest", shortname = "nt", runs_on = "ubuntu-latest", properties = new { requiresNugets = true } });

        var result = await RunScript(allTestsMatrix: matrixJson);

        result.EnsureSuccessful();

        var outputs = ParseGitHubOutputFile();
        Assert.Single(outputs["tests_matrix_no_nugets"].Include);
        Assert.Equal("Plain", outputs["tests_matrix_no_nugets"].Include[0].Name);
        Assert.Single(outputs["tests_matrix_requires_nugets_linux"].Include);
        Assert.Equal("NugetTest", outputs["tests_matrix_requires_nugets_linux"].Include[0].Name);
    }

    [Fact]
    [RequiresTools(["pwsh"])]
    public async Task SplitsRequiresNugetsByOs()
    {
        var matrixJson = BuildMatrixJson(
            new { name = "LinuxNuget", shortname = "ln", runs_on = "ubuntu-latest", properties = new { requiresNugets = true } },
            new { name = "WinNuget", shortname = "wn", runs_on = "windows-latest", properties = new { requiresNugets = true } },
            new { name = "MacNuget", shortname = "mn", runs_on = "macos-latest", properties = new { requiresNugets = true } });

        var result = await RunScript(allTestsMatrix: matrixJson);

        result.EnsureSuccessful();

        var outputs = ParseGitHubOutputFile();
        Assert.Single(outputs["tests_matrix_requires_nugets_linux"].Include);
        Assert.Equal("LinuxNuget", outputs["tests_matrix_requires_nugets_linux"].Include[0].Name);
        Assert.Single(outputs["tests_matrix_requires_nugets_windows"].Include);
        Assert.Equal("WinNuget", outputs["tests_matrix_requires_nugets_windows"].Include[0].Name);
        Assert.Single(outputs["tests_matrix_requires_nugets_macos"].Include);
        Assert.Equal("MacNuget", outputs["tests_matrix_requires_nugets_macos"].Include[0].Name);
    }

    [Fact]
    [RequiresTools(["pwsh"])]
    public async Task SplitsRequiresCliArchiveTestsIntoCliArchiveBucket()
    {
        var matrixJson = BuildMatrixJson(
            new { name = "Plain", shortname = "p", runs_on = "ubuntu-latest" },
            new { name = "CliTest", shortname = "ct", runs_on = "ubuntu-latest", properties = new { requiresCliArchive = true } });

        var result = await RunScript(allTestsMatrix: matrixJson);

        result.EnsureSuccessful();

        var outputs = ParseGitHubOutputFile();
        Assert.Single(outputs["tests_matrix_no_nugets"].Include);
        Assert.Single(outputs["tests_matrix_requires_cli_archive"].Include);
        Assert.Equal("CliTest", outputs["tests_matrix_requires_cli_archive"].Include[0].Name);
    }

    [Fact]
    [RequiresTools(["pwsh"])]
    public async Task CliArchiveTakesPriorityOverNugets()
    {
        var matrixJson = BuildMatrixJson(
            new { name = "Both", shortname = "b", runs_on = "ubuntu-latest", properties = new { requiresNugets = true, requiresCliArchive = true } });

        var result = await RunScript(allTestsMatrix: matrixJson);

        result.EnsureSuccessful();

        var outputs = ParseGitHubOutputFile();
        Assert.Single(outputs["tests_matrix_requires_cli_archive"].Include);
        Assert.Empty(outputs["tests_matrix_requires_nugets_linux"].Include);
    }

    [Fact]
    [RequiresTools(["pwsh"])]
    public async Task FailsWhenNoNugetsMatrixExceedsGitHubLimit()
    {
        var entries = Enumerable.Range(1, 257).Select(i =>
            (object)new { name = $"T{i}", shortname = $"t{i}", runs_on = "ubuntu-latest" }).ToArray();

        var matrixJson = BuildMatrixJson(entries);

        var result = await RunScript(allTestsMatrix: matrixJson);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("tests_matrix_no_nugets", result.Output, StringComparison.Ordinal);
        Assert.Contains("257 entries", result.Output, StringComparison.Ordinal);
        Assert.Contains("limit of 256", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    [RequiresTools(["pwsh"])]
    public async Task HandlesEmptyMatrix()
    {
        var matrixJson = BuildMatrixJson();

        var result = await RunScript(allTestsMatrix: matrixJson);

        result.EnsureSuccessful();

        var outputs = ParseGitHubOutputFile();
        Assert.Empty(outputs["tests_matrix_no_nugets"].Include);
        Assert.Empty(outputs["tests_matrix_requires_nugets_linux"].Include);
        Assert.Empty(outputs["tests_matrix_requires_nugets_windows"].Include);
        Assert.Empty(outputs["tests_matrix_requires_nugets_macos"].Include);
        Assert.Empty(outputs["tests_matrix_requires_cli_archive"].Include);
    }

    [Fact]
    [RequiresTools(["pwsh"])]
    public async Task AllOutputKeysAlwaysPresent()
    {
        var matrixJson = BuildMatrixJson(
            new { name = "T", shortname = "t", runs_on = "ubuntu-latest" });

        var result = await RunScript(allTestsMatrix: matrixJson);

        result.EnsureSuccessful();

        var outputs = ParseGitHubOutputFile();
        Assert.True(outputs.ContainsKey("tests_matrix_no_nugets"));
        Assert.True(outputs.ContainsKey("tests_matrix_requires_nugets_linux"));
        Assert.True(outputs.ContainsKey("tests_matrix_requires_nugets_windows"));
        Assert.True(outputs.ContainsKey("tests_matrix_requires_nugets_macos"));
        Assert.True(outputs.ContainsKey("tests_matrix_requires_cli_archive"));
    }

    [Fact]
    [RequiresTools(["pwsh"])]
    public async Task ReadsMatrixFromFile()
    {
        var matrixJson = BuildMatrixJson(
            new { name = "FromFile", shortname = "ff", runs_on = "ubuntu-latest" });

        var matrixFile = Path.Combine(_workspace.Path, "matrix.json");
        File.WriteAllText(matrixFile, matrixJson);

        var result = await RunScript(allTestsMatrixFile: matrixFile);

        result.EnsureSuccessful();

        var outputs = ParseGitHubOutputFile();
        Assert.Single(outputs["tests_matrix_no_nugets"].Include);
        Assert.Equal("FromFile", outputs["tests_matrix_no_nugets"].Include[0].Name);
    }

    [Fact]
    [RequiresTools(["pwsh"])]
    public async Task FailsWhenNoInputProvided()
    {
        using var cmd = new PowerShellCommand(_scriptPath, _output)
            .WithTimeout(TimeSpan.FromMinutes(2))
            .WithEnvironmentVariable("GITHUB_OUTPUT", _githubOutputFile);

        var result = await cmd.ExecuteAsync("-OutputToGitHubEnv");

        Assert.NotEqual(0, result.ExitCode);
    }

    [Fact]
    [RequiresTools(["pwsh"])]
    public async Task FailsWhenMatrixFileNotFound()
    {
        var nonExistentFile = Path.Combine(_workspace.Path, "nonexistent.json");

        using var cmd = new PowerShellCommand(_scriptPath, _output)
            .WithTimeout(TimeSpan.FromMinutes(2))
            .WithEnvironmentVariable("GITHUB_OUTPUT", _githubOutputFile);

        var result = await cmd.ExecuteAsync(
            "-AllTestsMatrixFile", $"\"{nonExistentFile}\"",
            "-OutputToGitHubEnv");

        Assert.NotEqual(0, result.ExitCode);
    }

    [Theory]
    [InlineData(false, 3, false, 3)]
    [InlineData(true, 3, false, 1)]
    [InlineData(true, 2, false, 1)]
    [InlineData(true, 1, false, 1)]
    [InlineData(true, 0, false, 0)]
    [InlineData(true, 3, true, 3)]
    [RequiresTools(["pwsh"])]
    public async Task ShortCliBatchPreservesSelectedRowsExactlyOnce(bool batch, int selectedCount, bool differentTimeout, int expectedJobs)
    {
        var classes = new[]
        {
            "Aspire.Cli.EndToEnd.Tests.Helpers.AppHostVersionTests",
            "Aspire.Cli.EndToEnd.Tests.Helpers.LocalDeploymentTestHelpersTests",
            "Aspire.Cli.EndToEnd.Tests.ViteTestHelpersTests"
        }.Take(selectedCount).ToArray();
        var rows = classes.Select(classname => new
        {
            type = "class",
            projectName = "Aspire.Cli.EndToEnd.Tests",
            name = $"Cli.EndToEnd-{classname.Split('.')[^1]}",
            shortname = $"Cli.EndToEnd-{classname.Split('.')[^1]}",
            classname,
            testProjectPath = "tests/Aspire.Cli.EndToEnd.Tests/Aspire.Cli.EndToEnd.Tests.csproj",
            runs_on = "ubuntu-latest",
            mtpBaseArgs = differentTimeout && classname == classes[0] ? "--timeout 15m" : "--timeout 30m",
            extraTestArgs = $"--filter-class \"{classname}\"",
            properties = new { requiresNugets = true, requiresCliArchive = true }
        }).ToArray();
        var matrixJson = BuildMatrixJson(rows.Cast<object>().Append(
            new { name = "Unrelated", shortname = "u", runs_on = "windows-latest" }).ToArray());

        var result = await RunScript(allTestsMatrix: matrixJson, batchShortCliE2EClasses: batch);
        result.EnsureSuccessful();

        var outputs = File.ReadAllLines(_githubOutputFile).ToDictionary(
            line => line[..line.IndexOf('=')], line => line[(line.IndexOf('=') + 1)..]);
        using var matrix = JsonDocument.Parse(outputs["tests_matrix_requires_cli_archive"]);
        var entries = matrix.RootElement.GetProperty("include").EnumerateArray().ToArray();
        Assert.Equal(expectedJobs, entries.Length);
        var expanded = entries.SelectMany(ExpandEntry).ToArray();
        Assert.Equal(classes, expanded.Select(row => row.GetProperty("classname").GetString()));
        Assert.Equal(rows.Select(row => row.extraTestArgs), expanded.Select(row => row.GetProperty("extraTestArgs").GetString()));
        Assert.Equal(rows.Select(row => row.mtpBaseArgs), expanded.Select(row => row.GetProperty("mtpBaseArgs").GetString()));
        Assert.All(expanded, row => Assert.Equal("ubuntu-latest", row.GetProperty("runs-on").GetString()));
        Assert.Equal("Unrelated", ParseGitHubOutputFile()["tests_matrix_no_nugets"].Include.Single().Name);
    }

    private static JsonElement[] ExpandEntry(JsonElement entry)
    {
        if (!entry.TryGetProperty("cliE2eBatch", out var members))
        {
            return [entry];
        }

        using var batch = JsonDocument.Parse(members.GetString()!);
        return batch.RootElement.EnumerateArray().Select(row => row.Clone()).ToArray();
    }

    [Theory]
    [InlineData(3, 15, false)]
    [InlineData(2, 2, false)]
    [InlineData(3, 15, true)]
    [RequiresTools(["pwsh"])]
    public async Task AbExperimentRetainsOriginalsAndAddsThreeMatchedReplicaSets(int selectedCount, int expectedJobs, bool reverseOrder)
    {
        var classes = new[]
        {
            "Aspire.Cli.EndToEnd.Tests.Helpers.AppHostVersionTests",
            "Aspire.Cli.EndToEnd.Tests.Helpers.LocalDeploymentTestHelpersTests",
            "Aspire.Cli.EndToEnd.Tests.ViteTestHelpersTests"
        }.Take(selectedCount).ToArray();
        var rows = classes.Select(classname => new
        {
            type = "class",
            projectName = "Aspire.Cli.EndToEnd.Tests",
            name = $"Cli.EndToEnd-{classname.Split('.')[^1]}",
            shortname = $"Cli.EndToEnd-{classname.Split('.')[^1]}",
            classname,
            testProjectPath = "tests/Aspire.Cli.EndToEnd.Tests/Aspire.Cli.EndToEnd.Tests.csproj",
            runs_on = "ubuntu-latest",
            mtpBaseArgs = "--timeout 30m",
            extraTestArgs = $"--filter-class \"{classname}\"",
            properties = new { requiresNugets = true, requiresCliArchive = true }
        }).ToArray();
        var inputRows = reverseOrder ? rows.Reverse().ToArray() : rows;
        var result = await RunScript(
            allTestsMatrix: BuildMatrixJson(inputRows.Cast<object>().Append(
                new { name = "Unrelated", shortname = "u", runs_on = "windows-latest" }).ToArray()),
            shortCliE2EAbExperiment: true);
        result.EnsureSuccessful();
        var line = File.ReadAllLines(_githubOutputFile).Single(line => line.StartsWith("tests_matrix_requires_cli_archive=", StringComparison.Ordinal));
        using var matrix = JsonDocument.Parse(line[(line.IndexOf('=') + 1)..]);
        var entries = matrix.RootElement.GetProperty("include").EnumerateArray().ToArray();
        Assert.Equal(expectedJobs, entries.Length);
        Assert.Equal(expectedJobs, entries.Select(row => row.GetProperty("shortname").GetString()).Distinct().Count());
        Assert.Equal(inputRows.Select(row => row.classname), entries.Take(selectedCount).Select(row => row.GetProperty("classname").GetString()));
        if (selectedCount == 3)
        {
            foreach (var observation in Enumerable.Range(1, 3))
            {
                var controls = entries.Where(row => row.GetProperty("shortname").GetString()!.EndsWith($"-AB-control-{observation}", StringComparison.Ordinal)).ToArray();
                var batch = Assert.Single(entries, row => row.GetProperty("shortname").GetString()!.EndsWith($"-AB-batch-{observation}", StringComparison.Ordinal));
                Assert.Equal(classes, controls.Select(row => row.GetProperty("classname").GetString()));
                Assert.Equal(classes, ExpandEntry(batch).Select(row => row.GetProperty("classname").GetString()));
                Assert.Equal($"-AB-batch-{observation}", batch.GetProperty("cliE2eResultSuffix").GetString());
                Assert.Equal(rows.Select(row => row.extraTestArgs), controls.Select(row => row.GetProperty("extraTestArgs").GetString()));
                Assert.Equal(rows.Select(row => row.extraTestArgs), ExpandEntry(batch).Select(row => row.GetProperty("extraTestArgs").GetString()));
                Assert.All(controls.Append(batch), row =>
                {
                    Assert.Equal("ubuntu-latest", row.GetProperty("runs-on").GetString());
                    Assert.Equal("--timeout 30m", row.GetProperty("mtpBaseArgs").GetString());
                    Assert.True(row.GetProperty("properties").GetProperty("requiresNugets").GetBoolean());
                });
            }
        }
        Assert.Equal("Unrelated", ParseGitHubOutputFile()["tests_matrix_no_nugets"].Include.Single().Name);
    }

    private async Task<CommandResult> RunScript(
        string? allTestsMatrix = null,
        string? allTestsMatrixFile = null,
        bool batchShortCliE2EClasses = false,
        bool shortCliE2EAbExperiment = false)
    {
        using var cmd = new PowerShellCommand(_scriptPath, _output)
            .WithTimeout(TimeSpan.FromMinutes(2))
            .WithEnvironmentVariable("GITHUB_OUTPUT", _githubOutputFile);

        var args = new List<string>();

        if (!string.IsNullOrEmpty(allTestsMatrix))
        {
            // Write JSON to a temp file to avoid command-line quoting issues
            var tempMatrixFile = Path.Combine(_workspace.Path, $"matrix_input_{Guid.NewGuid():N}.json");
            File.WriteAllText(tempMatrixFile, allTestsMatrix);
            args.Add("-AllTestsMatrixFile");
            args.Add($"\"{tempMatrixFile}\"");
        }

        if (!string.IsNullOrEmpty(allTestsMatrixFile))
        {
            args.Add("-AllTestsMatrixFile");
            args.Add($"\"{allTestsMatrixFile}\"");
        }

        args.Add("-OutputToGitHubEnv");
        if (batchShortCliE2EClasses)
        {
            args.Add("-BatchShortCliE2EClasses");
        }
        if (shortCliE2EAbExperiment)
        {
            args.Add("-ShortCliE2EAbExperiment");
        }

        return await cmd.ExecuteAsync(args.ToArray());
    }

    private static string BuildMatrixJson(params object[] entries)
    {
        // Use dictionaries to produce JSON with the exact property names the PS script expects.
        // In particular, 'runs-on' requires a hyphen which C# identifiers cannot express.
        var convertedEntries = new List<Dictionary<string, object>>();
        foreach (var entry in entries)
        {
            var dict = new Dictionary<string, object>();
            foreach (var prop in entry.GetType().GetProperties())
            {
                var key = prop.Name == "runs_on" ? "runs-on" : prop.Name;
                dict[key] = prop.GetValue(entry)!;
            }
            convertedEntries.Add(dict);
        }

        var matrix = new { include = convertedEntries };
        return JsonSerializer.Serialize(matrix);
    }

    private Dictionary<string, GitHubActionsMatrix> ParseGitHubOutputFile()
    {
        var results = new Dictionary<string, GitHubActionsMatrix>();
        foreach (var line in File.ReadAllLines(_githubOutputFile))
        {
            var eqIndex = line.IndexOf('=');
            if (eqIndex < 0)
            {
                continue;
            }

            var key = line[..eqIndex];
            var value = line[(eqIndex + 1)..];
            results[key] = ParseGitHubMatrixJson(value);
        }
        return results;
    }

    private static GitHubActionsMatrix ParseGitHubMatrixJson(string json)
    {
        var document = JsonDocument.Parse(json);
        var include = document.RootElement.GetProperty("include");

        ExpandedMatrixEntry[] entries;
        if (include.ValueKind == JsonValueKind.Array)
        {
            entries = JsonSerializer.Deserialize<ExpandedMatrixEntry[]>(include.GetRawText(), new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            }) ?? [];
        }
        else if (include.ValueKind == JsonValueKind.Object)
        {
            var singleEntry = JsonSerializer.Deserialize<ExpandedMatrixEntry>(include.GetRawText(), new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            });
            entries = singleEntry is not null ? [singleEntry] : [];
        }
        else
        {
            entries = [];
        }

        return new GitHubActionsMatrix { Include = entries };
    }
}