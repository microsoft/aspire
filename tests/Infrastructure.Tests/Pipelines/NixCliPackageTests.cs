// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json.Nodes;
using Aspire.TestUtilities;
using Xunit;

namespace Infrastructure.Tests;

public sealed class NixCliPackageTests(ITestOutputHelper outputHelper) : IDisposable
{
    private static readonly Dictionary<string, string> s_expectedSystems = new(StringComparer.Ordinal)
    {
        ["aarch64-darwin"] = "osx-arm64",
        ["aarch64-linux"] = "linux-arm64",
        ["x86_64-darwin"] = "osx-x64",
        ["x86_64-linux"] = "linux-x64",
    };

    private readonly TemporaryWorkspace _workspace = TemporaryWorkspace.Create(outputHelper);

    public void Dispose() => _workspace.Dispose();

    [Theory]
    [InlineData("push", "17.1.0-ci", "17.1.0-ci", null)]
    [InlineData("push", "17.1.0-ci+01234567", "17.1.0-ci", null)]
    [InlineData("push", "17.1.0-ci+build.1", "17.1.0-ci", null)]
    [InlineData("pull_request", "17.1.0-pr.42.g01234567", "17.1.0-pr.42.g01234567", null)]
    [InlineData("pull_request", "17.1.0-pr.42.g01234567+89abcdef", "17.1.0-pr.42.g01234567", null)]
    [InlineData("push", "17.1.0-ci+89abcdef", "17.1.0-ci", "does not match checkout")]
    [InlineData("pull_request", "17.1.0-pr.42.g89abcdef", "17.1.0-pr.42.g89abcdef", "does not match checkout")]
    [InlineData("pull_request", "17.1.0-pr.42.g01234568", "17.1.0-pr.42.g01234568", "does not match checkout")]
    [InlineData("pull_request", "17.1.0-ci", "17.1.0-ci", "does not match checkout")]
    [InlineData("push", "17.1.0-ci", "17.0.0-ci", "No template package matching CLI version")]
    [InlineData("push", "17.1.0-pr.42.g01234567", "17.1.0-pr.42.g01234567", "must not use a PR CLI version")]
    [InlineData("workflow_dispatch", "17.1.0-ci", "17.1.0-ci", "Unsupported build event")]
    [RequiresTools(["bash"])]
    public async Task RuntimeSmokeValidatesTheCurrentCliAndTemplatePackage(
        string buildEvent, string cliVersion, string packageVersion, string? expectedError)
    {
        const string expectedCommit = "0123456789abcdef0123456789abcdef01234567";
        var packages = _workspace.CreateDirectory("packages").FullName;
        var fakeBin = _workspace.CreateDirectory("bin").FullName;
        var recordedArguments = Path.Combine(_workspace.Path, "new-arguments.txt");
        await File.WriteAllTextAsync(Path.Combine(packages, $"Aspire.ProjectTemplates.{packageVersion}.nupkg"), "");

        var commands = new Dictionary<string, string>
        {
            ["id"] = "#!/usr/bin/env bash\nprintf '1000\\n'\n",
            ["jq"] = "#!/usr/bin/env bash\nexit 0\n",
            ["dotnet"] = "#!/usr/bin/env bash\nexit 0\n",
            ["patchelf"] = "#!/usr/bin/env bash\nprintf '/aspire-test-loader-does-not-exist\\n'\n",
            ["aspire-unpatched-dcp"] = "#!/usr/bin/env bash\nexit 127\n",
            ["aspire"] = """
                #!/usr/bin/env bash
                if [[ "$1" == "--version" ]]; then
                    printf '%s\n' "$TEST_CLI_VERSION"
                elif [[ "$1" == "new" ]]; then
                    printf '%s\n' "$@" > "$TEST_ARGUMENTS"
                    exit 73
                else
                    exit 74
                fi
                """
        };
        foreach (var (name, contents) in commands)
        {
            await ExecutableFile.WriteAsync(Path.Combine(fakeBin, name), contents.Replace("\r\n", "\n"));
        }
        var launcher = Path.Combine(_workspace.Path, "launch.sh");
        await File.WriteAllTextAsync(launcher, """
            #!/usr/bin/env bash
            set -euo pipefail
            fake_bin="$(cd "$TEST_BIN" && pwd)"
            export PATH="$fake_bin:$PATH"
            unset NIX_LD NIX_LD_LIBRARY_PATH LD_LIBRARY_PATH
            exec bash "$@"
            """.Replace("\r\n", "\n"));

        // Stop at template creation after recording its arguments; the real
        // entry point still performs all preceding version and package checks.
        var result = await TestProcessRunner.RunAsync(outputHelper, "bash",
            [launcher, Path.Combine(RepoRoot.Path, "eng", "nix", "runtime-smoke", "run.sh"), expectedCommit, packages, buildEvent],
            _workspace.Path,
            new Dictionary<string, string>
            {
                ["PATH"] = fakeBin + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH"),
                ["NIX_ASPIRE_PACKAGE"] = Path.Combine(_workspace.Path, "readonly-package"),
                ["ASPIRE_HOME"] = Path.Combine(_workspace.Path, "aspire-home"),
                ["TEST_BIN"] = fakeBin,
                ["TEST_CLI_VERSION"] = cliVersion,
                ["TEST_ARGUMENTS"] = recordedArguments
            });

        if (expectedError is not null)
        {
            Assert.Equal(1, result.ExitCode);
            Assert.Contains(expectedError, result.Output, StringComparison.Ordinal);
            Assert.False(File.Exists(recordedArguments));
            return;
        }

        Assert.Equal(73, result.ExitCode);
        var arguments = await File.ReadAllLinesAsync(recordedArguments);
        var versionIndex = Array.IndexOf(arguments, "--version");
        Assert.True(versionIndex >= 0 && versionIndex + 1 < arguments.Length);
        Assert.Equal(packageVersion, arguments[versionIndex + 1]);
        var sourceIndex = Array.IndexOf(arguments, "--source");
        Assert.True(sourceIndex >= 0 && sourceIndex + 1 < arguments.Length);
        Assert.Equal(packages, arguments[sourceIndex + 1]);
    }

    [Fact]
    [RequiresTools(["bash", "base64", "xxd"])]
    public async Task UpdateVersionsParsesFirstHashTokenFromSha512CompanionFile()
    {
        var outputPath = Path.Combine(_workspace.Path, "versions.json");
        var fakeBinPath = Path.Combine(_workspace.Path, "bin");
        Directory.CreateDirectory(fakeBinPath);

        var curlPath = Path.Combine(fakeBinPath, "curl");
        await ExecutableFile.WriteAsync(curlPath, """
            #!/usr/bin/env bash
            set -euo pipefail
            url="${@: -1}"
            printf '%s  %s\n' 'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa' "${url##*/}"
            """,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
            UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
            UnixFileMode.OtherRead | UnixFileMode.OtherExecute);

        var result = await RunBashAsync(
            Path.Combine(RepoRoot.Path, "eng", "nix", "update-versions.sh"),
            ["--version", "13.4.0", "--output-path", outputPath],
            new Dictionary<string, string?>
            {
                ["PATH"] = fakeBinPath + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH")
            });

        Assert.True(result.ExitCode == 0, $"Expected update-versions.sh to succeed.{Environment.NewLine}{result.Output}");

        var manifest = await ReadJsonObjectAsync(outputPath);
        var systems = GetRequiredObject(manifest, "systems");
        var expectedHash = "sha512-" + Convert.ToBase64String(Convert.FromHexString(new string('a', 128)));

        foreach (var system in s_expectedSystems.Keys)
        {
            var entry = GetRequiredObject(systems, system);
            Assert.Equal(expectedHash, GetRequiredString(entry, "hash"));
        }
    }

    [Fact]
    [RequiresTools(["bash", "base64", "xxd"])]
    public async Task UpdateVersionsUsesSuppliedSha512OverridesWithoutReadingRelease()
    {
        var outputPath = Path.Combine(_workspace.Path, "versions.json");
        var fakeBinPath = Path.Combine(_workspace.Path, "bin");
        Directory.CreateDirectory(fakeBinPath);

        // A curl stub that always fails. Offline mode (--sha512 supplied) must
        // never invoke curl, so its presence here proves no network read happens.
        var curlPath = Path.Combine(fakeBinPath, "curl");
        await ExecutableFile.WriteAsync(curlPath, """
            #!/usr/bin/env bash
            echo 'curl should not be called in offline mode' >&2
            exit 1
            """,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
            UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
            UnixFileMode.OtherRead | UnixFileMode.OtherExecute);

        // Distinct digest per RID so a mismapped override would fail the assert.
        var hexByRid = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["osx-arm64"] = new string('a', 128),
            ["osx-x64"] = new string('b', 128),
            ["linux-arm64"] = new string('c', 128),
            ["linux-x64"] = new string('d', 128),
        };

        var arguments = new List<string> { "--version", "13.4.0", "--output-path", outputPath };
        foreach (var (rid, hex) in hexByRid)
        {
            arguments.Add("--sha512");
            arguments.Add($"{rid}={hex}");
        }

        var result = await RunBashAsync(
            Path.Combine(RepoRoot.Path, "eng", "nix", "update-versions.sh"),
            arguments.ToArray(),
            new Dictionary<string, string?>
            {
                ["PATH"] = fakeBinPath + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH")
            });

        Assert.True(result.ExitCode == 0, $"Expected update-versions.sh to succeed in offline mode.{Environment.NewLine}{result.Output}");

        var manifest = await ReadJsonObjectAsync(outputPath);
        var systems = GetRequiredObject(manifest, "systems");

        foreach (var (system, rid) in s_expectedSystems)
        {
            var entry = GetRequiredObject(systems, system);
            var expectedHash = "sha512-" + Convert.ToBase64String(Convert.FromHexString(hexByRid[rid]));
            Assert.Equal(expectedHash, GetRequiredString(entry, "hash"));
        }
    }

    [Fact]
    [RequiresTools(["bash", "base64", "xxd"])]
    public async Task UpdateVersionsRejectsPartialSha512Overrides()
    {
        var outputPath = Path.Combine(_workspace.Path, "versions.json");

        // Supply only one platform's digest. Offline mode requires all four, so
        // the script must fail rather than silently curl the missing three.
        var result = await RunBashAsync(
            Path.Combine(RepoRoot.Path, "eng", "nix", "update-versions.sh"),
            ["--version", "13.4.0", "--output-path", outputPath, "--sha512", $"osx-arm64={new string('a', 128)}"],
            new Dictionary<string, string?>
            {
                ["PATH"] = Environment.GetEnvironmentVariable("PATH")
            });

        Assert.False(result.ExitCode == 0, $"Expected update-versions.sh to fail with a partial override set.{Environment.NewLine}{result.Output}");
        Assert.Contains("no --sha512 override supplied for rid", result.Output, StringComparison.Ordinal);
        Assert.False(File.Exists(outputPath), "versions.json must not be written when the override set is incomplete.");
    }

    private static async Task<JsonObject> ReadJsonObjectAsync(string relativePath)
    {
        var contents = await ReadRepoFileAsync(relativePath);
        return JsonNode.Parse(contents)?.AsObject()
            ?? throw new InvalidOperationException($"Could not parse {relativePath} as a JSON object.");
    }

    private static async Task<CommandResult> RunBashAsync(string scriptPath, string[] arguments, Dictionary<string, string?> environment)
    {
        using var process = new System.Diagnostics.Process();
        process.StartInfo.FileName = "bash";
        process.StartInfo.ArgumentList.Add(scriptPath);

        foreach (var argument in arguments)
        {
            process.StartInfo.ArgumentList.Add(argument);
        }

        process.StartInfo.RedirectStandardError = true;
        process.StartInfo.RedirectStandardOutput = true;
        process.StartInfo.UseShellExecute = false;

        foreach (var (name, value) in environment)
        {
            process.StartInfo.Environment[name] = value;
        }

        process.Start();
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        using var cancellationTokenSource = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await process.WaitForExitAsync(cancellationTokenSource.Token);

        var output = await outputTask + await errorTask;

        return new CommandResult(process.ExitCode, output);
    }

    private static Task<string> ReadRepoFileAsync(string relativePath)
        => Path.IsPathRooted(relativePath)
            ? File.ReadAllTextAsync(relativePath)
            : File.ReadAllTextAsync(Path.Combine(RepoRoot.Path, relativePath));

    private static JsonObject GetRequiredObject(JsonObject obj, string propertyName)
    {
        Assert.True(obj.TryGetPropertyValue(propertyName, out var value), $"Expected property '{propertyName}'.");
        return Assert.IsType<JsonObject>(value);
    }

    private static string GetRequiredString(JsonObject obj, string propertyName)
    {
        Assert.True(obj.TryGetPropertyValue(propertyName, out var value), $"Expected property '{propertyName}'.");
        return Assert.IsAssignableFrom<JsonValue>(value).GetValue<string>();
    }

    private sealed record CommandResult(int ExitCode, string Output);
}