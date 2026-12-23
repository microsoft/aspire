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
    private static readonly string s_scriptsDirectory = Path.Combine(
        RepoRoot.Path,
        ".github",
        "workflows",
        "polyglot-validation");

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

    [Theory]
    [InlineData("2026-12-02T17:10:00Z")]
    [InlineData("2026-12-02T17:14:39.122Z")]
    [RequiresTools(["bash"])]
    public async Task KeepsInheritedCutoffUnchangedWhenItResolves(string inheritedCutoff)
    {
        var project = CreateProject("web");
        var npm = await CreateNpmStubAsync(["ok"]);

        var result = await RunAsync(npm, [project], inheritedCutoff: inheritedCutoff);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal([inheritedCutoff], npm.ReadAttempts());
        Assert.Equal(inheritedCutoff, result.Stdout.Trim());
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

    [Theory]
    [InlineData("release-boundary")]
    [InlineData("ancestor-boundary")]
    [InlineData("alias-boundary")]
    [RequiresTools(["bash", "node"])]
    public async Task FindsNarrowWorkingWindowBetweenPinnedPackageAndSplitDependency(string outcome)
    {
        var project = CreateProject("web");
        var npm = await CreateNpmStubAsync(Enumerable.Repeat(outcome, 14).ToArray());

        var result = await RunAsync(npm, [project], inheritedCutoff: "2026-12-02T17:19:44Z");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("2026-12-02T17:14:39.122Z", result.Stdout.Trim());
        Assert.Equal(result.Stdout.Trim(), npm.ReadAttempts()[^1]);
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
    [RequiresTools(["bash", "node", "tar"])]
    public async Task NuxtValidationAppliesOlderCutoffOnlyToWebInstaller()
    {
        const string baseCutoff = "2026-12-02T17:19:44Z";
        const string webCutoff = "2026-12-02T17:14:44Z";
        var bin = Directory.CreateDirectory(Path.Combine(_workspace.Path, "bin")).FullName;
        var appHost = Directory.CreateDirectory(Path.Combine(_workspace.Path, "playground", "NuxtApp")).FullName;
        var web = Directory.CreateDirectory(Path.Combine(appHost, "web")).FullName;
        Directory.CreateDirectory(Path.Combine(_workspace.Path, "src", "Aspire.Hosting.Nuxt"));
        File.Copy(Path.Combine(RepoRoot.Path, "playground", "NuxtApp", "apphost.mts"), Path.Combine(appHost, "apphost.mts"));
        File.WriteAllText(Path.Combine(appHost, "aspire.config.json"), """{"packages":{"@aspire/nuxt":{}}}""");
        File.WriteAllText(Path.Combine(web, "package.json"), "{}");
        File.WriteAllText(Path.Combine(appHost, "verify.mjs"), "");

        var sdk = Path.Combine(_workspace.Path, "aspire.mjs");
        File.WriteAllText(sdk, """
            import { appendFileSync } from 'node:fs';
            const resource = name => new Proxy({
                then: undefined,
                getEndpoint() {},
                withNpm({ installArgs }) {
                    appendFileSync(process.env.CALLS, `${name}: ${installArgs.join(' ')}\n`);
                }
            }, { get: (target, key) => key in target ? target[key] : () => resource(name) });
            export const createBuilder = () => ({
                addDockerComposeEnvironment() {},
                addJavaScriptApp: () => resource('api'),
                addNuxtApp: () => resource('web'),
                build: () => ({ run() {} })
            });
            """);

        const string toolStub = """
            #!/usr/bin/env bash
            set -eu
            case "${0##*/} $1" in
                'npm pack') echo '[{"filename":"nuxt.tgz"}]' ;;
                'npm install')
                    case " $* " in
                        *' --package-lock-only '*)
                            if [[ " $* " == *" --before=$npm_config_before "* ]]; then
                                echo 'npm error code ETARGET' >&2
                                exit 1
                            fi ;;
                        *) printf 'apphost install: %s\n' "$npm_config_before" >> "$CALLS" ;;
                    esac ;;
                'aspire restore') printf 'restore: %s\n' "$npm_config_before" >> "$CALLS" ;;
                'aspire start')
                    printf 'start: %s\n' "$npm_config_before" >> "$CALLS"
                    modules="$(dirname "$3")/.aspire/modules"
                    mkdir -p "$modules"
                    cp "$TEST_SDK" "$modules/aspire.mjs"
                    # This fixture uses JavaScript syntax. Run its unchanged contents on Node 20 too.
                    cp "$3" "${3%.mts}.mjs"
                    node "${3%.mts}.mjs" ;;
                'aspire publish')
                    if [[ -n "${ASPIRE_VALIDATION_NUXT_WEB_NPM_BEFORE:-}" ]]; then
                        echo 'Unexpected ASPIRE_VALIDATION_NUXT_WEB_NPM_BEFORE override during aspire publish' >&2
                        exit 1
                    fi
                    printf 'publish: %s\n' "$npm_config_before" >> "$CALLS"
                    mkdir -p "$5"
                    echo '  NUXT_API_BASE: "http://api:8000"' > "$5/docker-compose.yaml" ;;
                'aspire stop'|'npx --no-install') ;;
                'docker '*) [[ "$2" != inspect ]] ;;
                *) echo "Unexpected invocation: $0 $*" >&2; exit 99 ;;
            esac
            """;
        foreach (var tool in new[] { "npm", "npx", "aspire", "docker" })
        {
            await ExecutableFile.WriteAsync(Path.Combine(bin, tool), toolStub);
        }

        var calls = Path.Combine(_workspace.Path, "calls");
        var result = await RunBashAsync(
            [Path.Combine(s_scriptsDirectory, "test-nuxt-integration.sh"), _workspace.Path],
            new Dictionary<string, string>
            {
                ["PATH"] = bin + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH"),
                ["CALLS"] = calls,
                ["TEST_SDK"] = sdk,
                ["npm_config_before"] = baseCutoff,
                ["NPM_RELEASE_CUTOFF_OFFSETS_MINUTES"] = "0 5",
                ["ASPIRE_VALIDATION_NUXT_WEB_NPM_BEFORE"] = string.Empty
            });

        Assert.True(result.ExitCode == 0, result.Stderr);
        Assert.Equal(
            [$"restore: {baseCutoff}", $"apphost install: {baseCutoff}", $"restore: {baseCutoff}",
             $"start: {baseCutoff}", $"web: --before={webCutoff}", $"publish: {baseCutoff}"],
            File.ReadAllLines(calls));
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
            if [[ "$1" == view ]]; then
                case "$2" in
                    @babel/core@7.29.17)
                        if [[ "$(head -n 1 "{{stub.OutcomesPath}}")" != release-boundary ]]; then
                            echo '{"7.29.17":"2026-12-02T17:05:00.000Z"}'
                        else
                            echo '{"7.29.17":"2026-12-02T17:14:39.123Z"}'
                        fi ;;
                    @nuxt/kit@4.5.3) echo '{"4.5.3":"2026-12-02T17:14:39.123Z"}' ;;
                    nuxt@4.5.2) echo '{"4.5.2":"2026-12-02T17:12:00.000Z"}' ;;
                    *) echo "unexpected npm view $*" >&2; exit 99 ;;
                esac
                exit 0
            fi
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
                release-boundary|ancestor-boundary|alias-boundary)
                    # The neighboring default probes (17:14:44Z and 17:09:44Z) straddle the whole window.
                    stamp="$before"
                    if [[ "$stamp" != *.* ]]; then stamp="${stamp%Z}.000Z"; fi
                    if [[ "$stamp" < "2026-12-02T17:12:00.000Z" ]]; then
                        echo "npm error code ETARGET"
                        echo "npm error notarget No matching version found for nuxt@4.5.2 with a date before $before."
                        exit 1
                    elif [[ "$stamp" > "2026-12-02T17:14:39.122Z" ]]; then
                        if [[ "$outcome" == ancestor-boundary ]]; then
                            # An older broken parent only enters the graph after a newer release is selected.
                            echo "npm silly placeDep ROOT @nuxt/kit@4.5.3 OK for: nuxt@4.5.2 want: ^4.5.2"
                            echo "npm silly placeDep ROOT @babel/core@7.29.17 OK for: @nuxt/kit@4.5.3 want: ^7.29.17"
                        elif [[ "$outcome" == alias-boundary ]]; then
                            echo "npm silly placeDep ROOT kit@4.5.3 OK for: nuxt@4.5.2 want: npm:@nuxt/kit@^4.5.2"
                            echo "npm silly placeDep ROOT @babel/core@7.29.17 OK for: kit@4.5.3 want: ^7.29.17"
                        fi
                        if [[ "$outcome" == alias-boundary ]]; then
                            echo "npm silly placeDep node_modules/@babel/core shim@ OK for: @babel/core@7.29.17 want: npm:@babel/code-frame@^7.29.17"
                        else
                            echo "npm silly placeDep node_modules/@babel/core @babel/code-frame@ OK for: @babel/core@7.29.17 want: ^7.29.17"
                        fi
                        echo "npm silly placeDep node_modules/optional-parent optional-child@ OK for: optional-parent@1.0.0 want: ^1.0.0"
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

        return await RunBashAsync([Path.Combine(s_scriptsDirectory, "select-npm-release-cutoff.sh"), .. projects], environment);
    }

    private async Task<ScriptResult> RunBashAsync(IReadOnlyList<string> args, Dictionary<string, string> environment)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var execution = await ProcessRunner.RunAsync(
            "bash",
            args,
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
