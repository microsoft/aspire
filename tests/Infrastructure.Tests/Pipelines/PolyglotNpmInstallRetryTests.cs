// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.TestUtilities;
using Xunit;

namespace Infrastructure.Tests;

public sealed class PolyglotNpmInstallRetryTests(ITestOutputHelper output)
{
    private const string ConnectionReset = "npm error code ECONNRESET\nnpm error network Invalid response body while trying to fetch https://example.test/npm: read ECONNRESET";
    private const string NotFound = "npm error code E404\nnpm error 404 Not Found - GET https://example.test/npm";
    private const string LongerCode = "npm error code ECONNRESETTED";
    private const string QuotedCode = "npm error code 23\nnpm error npm error code ECONNRESET";

    [Theory]
    [InlineData(1, ConnectionReset, 0, new[] { 10 })]
    [InlineData(2, ConnectionReset, 0, new[] { 10, 30 })]
    [InlineData(3, ConnectionReset, 23, new[] { 10, 30 })]
    [InlineData(1, NotFound, 23, new int[0])]
    [InlineData(1, LongerCode, 23, new int[0])]
    [InlineData(1, QuotedCode, 23, new int[0])]
    [RequiresTools(["bash"])]
    public async Task NpmInstallRetriesOnlyConnectionReset(
        int failures, string error, int expectedStatus, int[] expectedDelays)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Production npm wrapper runs in a Linux container.");
        using var workspace = TemporaryWorkspace.Create(output);
        var bin = workspace.CreateDirectory("commands").FullName;
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, "attempt"), "0\n");
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, "delays"), "");
        foreach (var name in new[] { "npm", "sleep" })
        {
            var stub = Path.Combine(bin, name);
            await ExecutableFile.WriteAsync(stub, """
                #!/usr/bin/env bash
                set -euo pipefail
                if [[ "${0##*/}" == sleep ]]; then
                    printf '%s\n' "$1" >> "$NPM_TEST_ROOT/delays"
                    exit 0
                fi
                if [[ "$*" != "install --global --registry https://example.test/npm/ left-pad@1.3.0" ]]; then
                    printf 'Unexpected npm arguments: %s\n' "$*"
                    exit 64
                fi
                read -r attempt < "$NPM_TEST_ROOT/attempt"
                attempt=$((attempt + 1))
                printf '%s\n' "$attempt" > "$NPM_TEST_ROOT/attempt"
                if [[ "$attempt" -le "$NPM_TEST_FAILURES" ]]; then
                    printf '%b\n' "$NPM_TEST_ERROR" >&2
                    exit 23
                fi
                printf 'added 1 package\n'
                """);
        }

        var result = await TestProcessRunner.RunAsync(
            output,
            "bash",
            [
                Path.Combine(RepoRoot.Path, ".github", "workflows", "polyglot-validation", "npm-install-with-retry.sh"),
                "--global", "--registry", "https://example.test/npm/", "left-pad@1.3.0"
            ],
            workspace.Path,
            new Dictionary<string, string>
            {
                ["PATH"] = bin + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH"),
                ["NPM_TEST_ROOT"] = workspace.Path,
                ["NPM_TEST_FAILURES"] = failures.ToString(),
                ["NPM_TEST_ERROR"] = error,
                ["TMPDIR"] = workspace.Path
            });

        Assert.Equal(expectedStatus, result.ExitCode);
        Assert.Equal(expectedDelays.Length + 1, int.Parse(await File.ReadAllTextAsync(Path.Combine(workspace.Path, "attempt"))));
        Assert.Equal(expectedDelays, (await File.ReadAllLinesAsync(Path.Combine(workspace.Path, "delays"))).Select(int.Parse));
    }
}
