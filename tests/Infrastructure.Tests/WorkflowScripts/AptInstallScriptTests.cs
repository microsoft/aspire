// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.TestUtilities;
using Xunit;

namespace Infrastructure.Tests;

public sealed class AptInstallScriptTests(ITestOutputHelper output)
{
    private const string SizeMismatch = "E: Failed to fetch http://archive.ubuntu.com/ubuntu/dists/noble-updates/main/binary-amd64/Packages.gz  File has unexpected size (1915025 != 1915045). Mirror sync in progress?";
    private const string PackageNotFound = "Failed to fetch http://security.ubuntu.com/ubuntu/pool/main/libh/libheif/libheif1_1.17.6-1ubuntu4.11_amd64.deb  404  Not Found";
    private const string HashMismatch = "Failed to fetch http://archive.ubuntu.com/ubuntu/dists/noble/main/binary-amd64/Packages.gz  Hash Sum mismatch";
    private const string Forbidden = "Failed to fetch http://security.ubuntu.com/ubuntu/pool/main/libh/libheif/libheif1_1.17.6-1ubuntu4.11_amd64.deb  403  Forbidden";
    private const string PackageNotFoundOtherWording = "Failed to fetch http://security.ubuntu.com/ubuntu/pool/main/libh/libheif/libheif1_1.17.6-1ubuntu4.11_amd64.deb  404  File not found";
    private const string ForbiddenWithHashMismatch = Forbidden + "\nE: " + HashMismatch;
    private const string IndexNotFound = "Failed to fetch http://archive.ubuntu.com/ubuntu/dists/noble/main/binary-amd64/Packages.gz  404  Not Found";
    private const string HashMismatchWithHookFailure = HashMismatch + "\nE: Problem executing scripts APT::Update::Post-Invoke 'exit 1'";
    private const string HashMismatchWithSummary = HashMismatch + "\nE: Some index files failed to download. They have been ignored, or old ones used instead.";
    private const string UnknownPackage = "Unable to locate package no-such-package";
    private const string UpdateFetchWarning = "W: Failed to fetch http://archive.ubuntu.com/ubuntu/dists/noble-updates/InRelease  503  Service Unavailable";
    private const string UpdateSyncErrorThatSucceeded = "E: " + HashMismatch;
    private const string UnableToFetchArchives = "Unable to fetch some archives, maybe run apt-get update or try with --fix-missing?";

    private static readonly string s_scriptPath = Path.Combine(
        RepoRoot.Path,
        ".github",
        "workflows",
        "polyglot-validation",
        "apt-install.sh");

    [Theory]
    [InlineData(0, 0, "", 0, 1, 1, new int[0], "")]
    [InlineData(1, 0, "", 0, 2, 1, new[] { 15 }, "")]
    [InlineData(2, 0, "", 0, 3, 1, new[] { 15, 15 }, "")]
    [InlineData(1, 1, PackageNotFound, 0, 3, 2, new[] { 15, 15 }, "")]
    [InlineData(0, 1, HashMismatch, 0, 2, 2, new[] { 15 }, "")]
    [InlineData(0, 3, Forbidden, 100, 1, 1, new int[0], "")]
    [InlineData(0, 1, PackageNotFoundOtherWording, 0, 2, 2, new[] { 15 }, "")]
    [InlineData(0, 3, ForbiddenWithHashMismatch, 100, 1, 1, new int[0], "")]
    [InlineData(0, 3, IndexNotFound, 100, 1, 1, new int[0], "")]
    [InlineData(0, 3, HashMismatchWithHookFailure, 100, 1, 1, new int[0], "")]
    [InlineData(0, 1, HashMismatchWithSummary, 0, 2, 2, new[] { 15 }, "")]
    [InlineData(3, 0, "", 100, 3, 0, new[] { 15, 15 }, "")]
    [InlineData(0, 3, UnknownPackage, 100, 1, 1, new int[0], "")]
    [InlineData(0, 3, UnknownPackage, 100, 1, 1, new int[0], UpdateFetchWarning)]
    [InlineData(0, 3, UnableToFetchArchives, 100, 1, 1, new int[0], UpdateSyncErrorThatSucceeded)]
    [RequiresTools(["bash"])]
    public async Task AptInstallRetriesOnlyMirrorSyncFailures(
        int updateFailures,
        int installFailures,
        string installError,
        int expectedStatus,
        int expectedUpdates,
        int expectedInstalls,
        int[] expectedDelays,
        string updateNotice)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The apt install script uses Unix commands.");
        using var workspace = TemporaryWorkspace.Create(output);
        var bin = workspace.CreateDirectory("commands").FullName;
        var lists = workspace.CreateDirectory("lists").FullName;
        await File.WriteAllTextAsync(Path.Combine(lists, "stale-index"), "partial download");
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, "updates"), "0\n");
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, "installs"), "0\n");
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, "delays"), "");
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, "install-args"), "");

        await ExecutableFile.WriteAsync(Path.Combine(bin, "sleep"), """
            #!/usr/bin/env bash
            printf '%s\n' "$1" >> "$APT_TEST_ROOT/delays"
            """);
        await ExecutableFile.WriteAsync(Path.Combine(bin, "apt-get"), """
            #!/usr/bin/env bash
            set -euo pipefail
            case "$1" in
                update)
                    counter="$APT_TEST_ROOT/updates"
                    read -r count < "$counter"
                    count=$((count + 1))
                    printf '%s\n' "$count" > "$counter"
                    # A retry must start from an empty package index, not the one left by the previous attempt,
                    # whether that attempt failed in update or in install.
                    if [[ "$count" -gt 1 && -e "$APT_TEST_LISTS/index" ]]; then
                        printf 'stale\n' >> "$APT_TEST_ROOT/stale-index-seen"
                    fi
                    printf 'index\n' > "$APT_TEST_LISTS/index"
                    # Output of an update that still succeeds; it must not influence the retry decision for install.
                    if [[ "$count" -gt "$APT_TEST_UPDATE_FAILURES" && -n "$APT_TEST_UPDATE_NOTICE" ]]; then
                        printf '%s\n' "$APT_TEST_UPDATE_NOTICE" >&2
                    fi
                    if [[ "$count" -le "$APT_TEST_UPDATE_FAILURES" ]]; then
                        printf '%s\n' "$APT_TEST_UPDATE_ERROR" >&2
                        exit 100
                    fi
                    ;;
                install)
                    counter="$APT_TEST_ROOT/installs"
                    read -r count < "$counter"
                    count=$((count + 1))
                    printf '%s\n' "$count" > "$counter"
                    printf '%s\n' "$*" >> "$APT_TEST_ROOT/install-args"
                    if [[ "$count" -le "$APT_TEST_INSTALL_FAILURES" ]]; then
                        printf 'E: %s\n' "$APT_TEST_INSTALL_ERROR" >&2
                        exit 100
                    fi
                    ;;
                *)
                    exit 64
                    ;;
            esac
            """);

        var result = await TestProcessRunner.RunAsync(
            output,
            "bash",
            [s_scriptPath, "--no-install-recommends", "wget", "jq"],
            workspace.Path,
            new Dictionary<string, string>
            {
                ["PATH"] = bin + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH"),
                ["TMPDIR"] = workspace.Path,
                ["APT_LISTS_DIR"] = lists,
                // The retry bounds are fixed; a stray environment value must neither unbound nor shorten them.
                ["APT_INSTALL_MAX_ATTEMPTS"] = "not-a-number",
                ["APT_INSTALL_RETRY_DELAY_SECONDS"] = "0",
                ["APT_TEST_LISTS"] = lists,
                ["APT_TEST_ROOT"] = workspace.Path,
                ["APT_TEST_UPDATE_FAILURES"] = updateFailures.ToString(),
                ["APT_TEST_UPDATE_ERROR"] = SizeMismatch,
                ["APT_TEST_UPDATE_NOTICE"] = updateNotice,
                ["APT_TEST_INSTALL_FAILURES"] = installFailures.ToString(),
                ["APT_TEST_INSTALL_ERROR"] = installError
            });

        Assert.Equal(expectedStatus, result.ExitCode);
        Assert.Equal(expectedUpdates, int.Parse(await File.ReadAllTextAsync(Path.Combine(workspace.Path, "updates"))));
        Assert.Equal(expectedInstalls, int.Parse(await File.ReadAllTextAsync(Path.Combine(workspace.Path, "installs"))));
        Assert.Equal(expectedDelays, (await File.ReadAllLinesAsync(Path.Combine(workspace.Path, "delays"))).Select(int.Parse));
        Assert.False(File.Exists(Path.Combine(workspace.Path, "stale-index-seen")));

        if (expectedStatus == 0)
        {
            Assert.All(
                await File.ReadAllLinesAsync(Path.Combine(workspace.Path, "install-args")),
                line => Assert.Equal("install -y --no-install-recommends wget jq", line));
            Assert.Empty(Directory.EnumerateFileSystemEntries(lists));
        }
    }

    [Theory]
    [InlineData(false, 2, "Usage:")]
    [InlineData(true, 1, "Could not create a temporary apt log")]
    [RequiresTools(["bash"])]
    public async Task AptInstallStopsBeforeRunningAptWhenSetupFails(bool logCreationFails, int expectedStatus, string expectedMessage)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The apt install script uses Unix commands.");
        using var workspace = TemporaryWorkspace.Create(output);
        var bin = workspace.CreateDirectory("commands").FullName;
        await ExecutableFile.WriteAsync(Path.Combine(bin, "apt-get"), """
            #!/usr/bin/env bash
            touch apt-invoked
            exit 42
            """);

        var result = await TestProcessRunner.RunAsync(
            output,
            "bash",
            logCreationFails ? [s_scriptPath, "wget"] : [s_scriptPath],
            workspace.Path,
            new Dictionary<string, string>
            {
                ["PATH"] = bin + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH"),
                ["TMPDIR"] = logCreationFails ? Path.Combine(workspace.Path, "missing") : workspace.Path,
                ["APT_LISTS_DIR"] = workspace.CreateDirectory("lists").FullName
            });

        Assert.False(File.Exists(Path.Combine(workspace.Path, "apt-invoked")));
        Assert.Equal(expectedStatus, result.ExitCode);
        Assert.Contains(expectedMessage, result.Output);
    }
}
