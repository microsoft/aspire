// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using Aspire.TestTools;
using Aspire.TestUtilities;
using Xunit;

namespace Infrastructure.Tests;

[SkipOnPlatform(TestPlatforms.Windows, "The script runs in the Linux validation image and uses a bash npm stub.")]
public sealed class SelectNpmReleaseCutoffScriptTests(ITestOutputHelper output) : IDisposable
{
    private static readonly string s_scriptPath = Path.Combine(
        RepoRoot.Path,
        ".github",
        "workflows",
        "polyglot-validation",
        "select-npm-release-cutoff.sh");

    private readonly TemporaryWorkspace _workspace = TemporaryWorkspace.Create(output);

    [Fact]
    [RequiresTools(["bash"])]
    public async Task SelectsOneDayOldCutoffWhenItResolves()
    {
        var project = CreateProject("web");
        var npm = await CreateNpmStubAsync(["ok"]);

        var result = await RunAsync(npm, [project]);

        Assert.Equal(0, result.ExitCode);
        var attempts = npm.ReadAttempts();
        Assert.Single(attempts);
        Assert.Equal(attempts[0], result.Stdout.Trim());
        AssertAge(attempts[0], TimeSpan.FromHours(24));
    }

    [Fact]
    [RequiresTools(["bash"])]
    public async Task KeepsInheritedCutoffUnchangedWhenItResolves()
    {
        var project = CreateProject("web");
        var npm = await CreateNpmStubAsync(["ok"]);

        var result = await RunAsync(npm, [project], inheritedCutoff: "2026-12-02T17:10:00Z");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(["2026-12-02T17:10:00Z"], npm.ReadAttempts());
        Assert.Equal("2026-12-02T17:10:00Z", result.Stdout.Trim());
    }

    [Fact]
    [RequiresTools(["bash"])]
    public async Task MovesToOlderCutoffWhenCutoffSplitsDependencyGraph()
    {
        var project = CreateProject("web");
        var npm = await CreateNpmStubAsync(["etarget", "etarget", "ok"]);

        var result = await RunAsync(npm, [project], inheritedCutoff: "2026-12-02T17:19:44Z");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(["2026-12-02T17:19:44Z", "2026-12-02T17:14:44Z", "2026-12-02T17:09:44Z"], npm.ReadAttempts());
        Assert.Equal("2026-12-02T17:09:44Z", result.Stdout.Trim());
        Assert.Contains("@babel/code-frame@^7.29.17", result.Stderr);
    }

    [Fact]
    [RequiresTools(["bash"])]
    public async Task FindsNarrowWorkingWindowBetweenPinnedPackageAndSplitDependency()
    {
        var project = CreateProject("web");
        var npm = await CreateNpmStubAsync(Enumerable.Repeat("window", 8).ToArray());

        var result = await RunAsync(npm, [project], inheritedCutoff: "2026-12-02T17:19:44Z");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("2026-12-02T17:09:44Z", result.Stdout.Trim());
    }

    [Fact]
    [RequiresTools(["bash"])]
    public async Task FindsWorkingCutoffJustBelowSplitWhenFirstRetriesWouldOvershootWindow()
    {
        var project = CreateProject("web");
        var npm = await CreateNpmStubAsync(Enumerable.Repeat("window", 14).ToArray());

        // The working window ends at 17:14:00Z and starts at 17:00:00Z; a 15-minute first retry from 17:14:44Z
        // would land at 16:59:44Z, before the window, and every later candidate would be older still.
        var result = await RunAsync(npm, [project], inheritedCutoff: "2026-12-02T17:14:44Z");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("2026-12-02T17:09:44Z", result.Stdout.Trim());
    }

    [Fact]
    [RequiresTools(["bash"])]
    public async Task StopsImmediatelyWhenResolutionFailsForAnotherReason()
    {
        var project = CreateProject("web");
        var npm = await CreateNpmStubAsync(["e401", "ok"]);

        var result = await RunAsync(npm, [project]);

        Assert.Equal(1, result.ExitCode);
        Assert.Single(npm.ReadAttempts());
        Assert.Equal(string.Empty, result.Stdout.Trim());
        Assert.Contains("npm error code E401", result.Stderr);
    }

    [Fact]
    [RequiresTools(["bash"])]
    public async Task StopsWithoutRunningNpmWhenProjectNpmrcCannotBeCopied()
    {
        var project = CreateProject("web");
        File.WriteAllText(Path.Combine(project, ".npmrc"), "registry=https://registry.example.test/");
        var npm = await CreateNpmStubAsync(["ok"]);
        await ExecutableFile.WriteAsync(Path.Combine(npm.BinDirectory, "cp"), """
            #!/usr/bin/env bash
            case "$1" in *.npmrc) echo "cp: cannot read $1" >&2; exit 1 ;; esac
            exec /bin/cp "$@"
            """);

        var result = await RunAsync(npm, [project]);

        Assert.Equal(1, result.ExitCode);
        Assert.Empty(npm.ReadAttempts());
        Assert.Equal(string.Empty, result.Stdout.Trim());
        Assert.Contains("cannot read", result.Stderr);
    }

    [Fact]
    [RequiresTools(["bash"])]
    public async Task CopiesProjectNpmrcIntoTheProbe()
    {
        var project = CreateProject("web");
        File.WriteAllText(Path.Combine(project, ".npmrc"), "registry=https://registry.example.test/");
        var npm = await CreateNpmStubAsync(["ok"]);

        var result = await RunAsync(npm, [project]);

        Assert.Equal(0, result.ExitCode);
        Assert.Single(npm.ReadAttempts());
        Assert.Contains("registry=https://registry.example.test/", File.ReadAllText(npm.AttemptsPath + ".npmrc"));
    }

    [Fact]
    [RequiresTools(["bash"])]
    public async Task FailsWhenNoCandidateCutoffResolves()
    {
        var project = CreateProject("web");
        var npm = await CreateNpmStubAsync(["etarget", "etarget", "etarget"]);

        var result = await RunAsync(npm, [project], offsetsMinutes: "0 60 120");

        Assert.Equal(1, result.ExitCode);
        Assert.Equal(3, npm.ReadAttempts().Count);
        Assert.Equal(string.Empty, result.Stdout.Trim());
        Assert.Contains("No npm release cutoff", result.Stderr);
    }

    [Theory]
    [InlineData("-5")]
    [InlineData("0 abc")]
    [InlineData("1.5")]
    [InlineData("1000000")]
    [InlineData("99999999999999999999")]
    [RequiresTools(["bash"])]
    public async Task RejectsInvalidCutoffOffsetsWithoutRunningNpm(string offsetsMinutes)
    {
        var project = CreateProject("web");
        var npm = await CreateNpmStubAsync(["ok"]);

        var result = await RunAsync(npm, [project], offsetsMinutes);

        Assert.Equal(2, result.ExitCode);
        Assert.Empty(npm.ReadAttempts());
        Assert.Equal(string.Empty, result.Stdout.Trim());
        Assert.Contains("Invalid cutoff offset", result.Stderr);
    }

    [Theory]
    [InlineData("010", "2026-12-02T17:09:44Z")]
    [InlineData("08", "2026-12-02T17:11:44Z")]
    [RequiresTools(["bash"])]
    public async Task ReadsOffsetsWithLeadingZerosAsDecimalMinutes(string offsetsMinutes, string expectedCutoff)
    {
        var project = CreateProject("web");
        var npm = await CreateNpmStubAsync(["ok"]);

        var result = await RunAsync(npm, [project], offsetsMinutes, inheritedCutoff: "2026-12-02T17:19:44Z");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal([expectedCutoff], npm.ReadAttempts());
        Assert.Equal(expectedCutoff, result.Stdout.Trim());
    }

    [Fact]
    [RequiresTools(["bash"])]
    public async Task RejectsInheritedCutoffThatIsNotAUtcTimestamp()
    {
        var project = CreateProject("web");
        var npm = await CreateNpmStubAsync(["ok"]);

        var result = await RunAsync(npm, [project], inheritedCutoff: "yesterday");

        Assert.Equal(2, result.ExitCode);
        Assert.Empty(npm.ReadAttempts());
        Assert.Contains("is not a UTC timestamp", result.Stderr);
    }

    [Fact]
    [RequiresTools(["bash"])]
    public async Task SelectedCutoffResolvesEveryProjectWithoutWritingIntoThem()
    {
        var first = CreateProject("first");
        var second = CreateProject("second");

        // The first project resolves at 24 hours; the second only resolves from the second candidate on,
        // so the first candidate must be rejected as a whole and the first project resolved again.
        var npm = await CreateNpmStubAsync(["ok", "etarget", "ok", "ok"]);

        var result = await RunAsync(npm, [first, second]);

        Assert.Equal(0, result.ExitCode);
        var attempts = npm.ReadAttempts();
        Assert.Equal(4, attempts.Count);
        Assert.Equal(attempts[3], result.Stdout.Trim());
        Assert.Equal(attempts[2], attempts[3]);
        Assert.NotEqual(attempts[0], attempts[2]);
        Assert.Empty(Directory.GetFiles(first, "package-lock.json"));
        Assert.Empty(Directory.GetFiles(second, "package-lock.json"));
    }

    [Fact]
    [RequiresTools(["bash"])]
    public async Task FailsWhenProjectHasNoPackageJson()
    {
        var npm = await CreateNpmStubAsync(["ok"]);
        var empty = Directory.CreateDirectory(Path.Combine(_workspace.Path, "empty")).FullName;

        var result = await RunAsync(npm, [empty]);

        Assert.Equal(2, result.ExitCode);
        Assert.Empty(npm.ReadAttempts());
    }

    private string CreateProject(string name)
    {
        var directory = Directory.CreateDirectory(Path.Combine(_workspace.Path, name)).FullName;
        File.WriteAllText(Path.Combine(directory, "package.json"), """{ "name": "fixture", "dependencies": { "nuxt": "4.5.2" } }""");
        return directory;
    }

    // Each entry is the outcome of one `npm install` call. The stub records the `--before` value it was given
    // and, like `--package-lock-only`, writes package-lock.json into its working directory on success.
    private async Task<NpmStub> CreateNpmStubAsync(IReadOnlyList<string> outcomes)
    {
        var directory = Directory.CreateDirectory(Path.Combine(_workspace.Path, "bin")).FullName;
        var stub = new NpmStub(directory, Path.Combine(_workspace.Path, "outcomes"), Path.Combine(_workspace.Path, "attempts"));
        File.WriteAllLines(stub.OutcomesPath, outcomes);
        await ExecutableFile.WriteAsync(Path.Combine(directory, "npm"), $$"""
            #!/usr/bin/env bash
            before=""
            for arg in "$@"; do
                case "$arg" in --before=*) before="${arg#--before=}" ;; esac
            done
            echo "$before" >> "{{stub.AttemptsPath}}"
            if [ -f .npmrc ]; then cat .npmrc >> "{{stub.AttemptsPath}}.npmrc"; fi
            call=$(wc -l < "{{stub.AttemptsPath}}" | tr -d ' ')
            outcome=$(sed -n "${call}p" "{{stub.OutcomesPath}}")
            case "$outcome" in
                ok) echo '{}' > package-lock.json; echo "up to date" ;;
                etarget)
                    echo "npm error code ETARGET"
                    echo "npm error notarget No matching version found for @babel/code-frame@^7.29.17 with a date before $before."
                    exit 1 ;;
                window)
                    # Resolves only between the publish of a pinned package (17:00) and the publish of the
                    # transitive dependency that splits the graph (17:14).
                    if [[ "$before" < "2026-12-02T17:00:00Z" ]]; then
                        echo "npm error code ETARGET"
                        echo "npm error notarget No matching version found for nuxt@4.5.2 with a date before $before."
                        exit 1
                    elif [[ "$before" > "2026-12-02T17:14:00Z" ]]; then
                        echo "npm error code ETARGET"
                        echo "npm error notarget No matching version found for @babel/code-frame@^7.29.17 with a date before $before."
                        exit 1
                    fi
                    echo '{}' > package-lock.json ;;
                e401) echo "npm error code E401"; exit 1 ;;
                *) echo "unexpected npm call $call" >&2; exit 99 ;;
            esac
            """);
        return stub;
    }

    private async Task<ScriptResult> RunAsync(NpmStub npm, IReadOnlyList<string> projects, string? offsetsMinutes = null, string? inheritedCutoff = null)
    {
        var environment = new Dictionary<string, string>
        {
            ["PATH"] = npm.BinDirectory + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH")
        };
        // An empty value means unset to the script and shields the tests from the host environment.
        environment["npm_config_before"] = inheritedCutoff ?? string.Empty;
        environment["NPM_RELEASE_CUTOFF_OFFSETS_MINUTES"] = offsetsMinutes ?? string.Empty;

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var execution = await ProcessRunner.RunAsync(
            "bash",
            [s_scriptPath, .. projects],
            _workspace.Path,
            environment,
            cancellationToken: timeout.Token);

        var result = new ScriptResult(execution.ExitCode, execution.Output, execution.Error);
        output.WriteLine($"exit={result.ExitCode}{Environment.NewLine}stdout={result.Stdout}{Environment.NewLine}stderr={result.Stderr}");
        return result;
    }

    private static DateTime Parse(string cutoff) =>
        DateTime.ParseExact(cutoff, "yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);

    private static void AssertAge(string cutoff, TimeSpan expectedAge)
    {
        var age = DateTime.UtcNow - Parse(cutoff);
        Assert.InRange(age, expectedAge - TimeSpan.FromMinutes(5), expectedAge + TimeSpan.FromMinutes(5));
    }

    public void Dispose() => _workspace.Dispose();

    private sealed record ScriptResult(int ExitCode, string Stdout, string Stderr);

    private sealed record NpmStub(string BinDirectory, string OutcomesPath, string AttemptsPath)
    {
        public IReadOnlyList<string> ReadAttempts() =>
            File.Exists(AttemptsPath) ? File.ReadAllLines(AttemptsPath) : [];
    }
}
