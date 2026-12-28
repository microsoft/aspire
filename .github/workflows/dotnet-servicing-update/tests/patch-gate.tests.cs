#!/usr/bin/env dotnet
// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#:package xunit.v3
#:ref ../patch-gate.cs

using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Xunit;

public sealed class PatchGateTests
{
    private const string ValidTitle = "Update .NET servicing dependencies to 10.0.17 and 11.0.2";
    private const string BaseCommit = "371d3b47d1fb814aeb4d594798b05de3186bbe88";
    private static readonly HashSet<string> s_targets = ["10.0.17", "10.0.406", "11.0.2", "11.0.102"];
    private static readonly IReadOnlySet<string> s_allowedFiles = PatchGate.ReadAllowedFiles(WorkflowPath());

    [Fact]
    public void AcceptsForwardVersionEdits()
    {
        var patch = Patch(
            ("global.json",
                ["    \"version\": \"11.0.101\","],
                ["    \"version\": \"11.0.102\","]),
            ("Directory.Packages.props",
                ["    <PackageVersion Include=\"Microsoft.Data.SqlClient\" Version=\"7.1.1\" />"],
                ["    <PackageVersion Include=\"Microsoft.Data.SqlClient\" Version=\"7.1.2\" />"]),
            ("tests/Aspire.Hosting.Blazor.Tests/Snapshots/AddBlazorGatewayTests.BlazorWasmPublishCompanion_UsesNet11Sdk.verified.Dockerfile",
                ["FROM mcr.microsoft.com/dotnet/sdk:11.0.101 AS build"],
                ["FROM mcr.microsoft.com/dotnet/sdk:11.0.102 AS build"]),
            ("tests/Aspire.Hosting.Blazor.Tests/AddBlazorGatewayTests.cs",
                ["    private const string GatewayPackageVersion = \"11.0.1\";"],
                ["    private const string GatewayPackageVersion = \"11.0.2\";"]),
            ("eng/Versions.props",
                ["    <SystemTextJsonNet10Version>10.0.16</SystemTextJsonNet10Version>", "    <DotNetSdkNet10VersionForTesting>10.0.405</DotNetSdkNet10VersionForTesting>"],
                ["    <SystemTextJsonNet10Version>10.0.17</SystemTextJsonNet10Version>", "    <DotNetSdkNet10VersionForTesting>10.0.406</DotNetSdkNet10VersionForTesting>"]));

        var result = RunGate(new() { ["aw-dotnet-servicing.patch"] = patch }, ValidTitle);

        Assert.Empty(result.Violations);
    }

    [Theory]
    [InlineData("NuGet.config", "    <add key=\"dotnet10\" value=\"https://pkgs.dev.azure.com/a/10.0.1\" />", "    <add key=\"dotnet10\" value=\"https://pkgs.dev.azure.com/a/10.0.2\" />", "file-not-allowed")]
    [InlineData(".github/workflows/pr-docs-check/global.json", "    \"version\": \"11.0.101\",", "    \"version\": \"11.0.102\",", "file-not-allowed")]
    [InlineData("eng/Version.Details.xml", "      <Sha>d203efbcc95e6e682202de9bfe890a1bfd20a3f9</Sha>", "      <Sha>0123456789abcdef0123456789abcdef01234567</Sha>", "file-not-allowed")]
    [InlineData("eng/Versions.props", "    <SystemTextJsonVersion>11.0.1</SystemTextJsonVersion> <!-- d203efbcc95e6e682202de9bfe890a1bfd20a3f9 -->", "    <SystemTextJsonVersion>11.0.1</SystemTextJsonVersion> <!-- 0123456789abcdef0123456789abcdef01234567 -->", "non-version-change")]
    [InlineData("Directory.Packages.props", "    <PackageVersion Include=\"A\" Version=\"1.0.0\" />", "    <PackageVersion Include=\"B\" Version=\"1.0.1\" />", "non-version-change")]
    [InlineData("eng/Versions.props", "    <AVersion>1.0.0</AVersion>", "      <AVersion>1.0.0</AVersion>", "non-version-change")]
    [InlineData("eng/Versions.props", "    <AVersion>1.0.0-preview.1</AVersion>", "    <AVersion>1.0.0-preview.2</AVersion>", "non-version-change")]
    [InlineData("eng/Versions.props", "    <SystemTextJsonNet10Version>10.0.16</SystemTextJsonNet10Version>", "    <SystemTextJsonNet10Version>10.0.15</SystemTextJsonNet10Version>", "version-not-servicing-increase")]
    [InlineData("Directory.Packages.props", "    <PackageVersion Include=\"A\" Version=\"7.1.1\" />", "    <PackageVersion Include=\"A\" Version=\"7.2.0\" />", "version-not-servicing-increase")]
    [InlineData("eng/Versions.props", "    <AVersion>10.0.16</AVersion>", "    <AVersion>11.0.0</AVersion>", "version-not-servicing-increase")]
    [InlineData("tests/Aspire.Hosting.Blazor.Tests/Snapshots/AddBlazorGatewayTests.AddBlazorGateway_InPublishMode_UsesFileBasedGateway.verified.Dockerfile", "\uFEFFFROM mcr.microsoft.com/dotnet/sdk:11.0.101 AS build", "FROM mcr.microsoft.com/dotnet/sdk:11.0.102 AS build", "non-version-change")]
    [InlineData("Directory.Packages.props", "    <PackageVersion Include=\"Npgsql\" Version=\"10.0.1\" />", "    <PackageVersion Include=\"Npgsql\" Version=\"10.0.2\" />", "version-not-servicing-pin")]
    [InlineData("eng/Versions.props", "    <XunitV3Version>3.2.1</XunitV3Version>", "    <XunitV3Version>3.2.2</XunitV3Version>", "version-not-servicing-pin")]
    [InlineData("global.json", "    \"Microsoft.Build.NoTargets\": \"3.7.134\",", "    \"Microsoft.Build.NoTargets\": \"3.7.135\",", "version-not-servicing-pin")]
    [InlineData("tests/Aspire.Hosting.Blazor.Tests/Snapshots/AddBlazorGatewayTests.BlazorWasmPublishCompanion_UsesNet11Sdk.verified.Dockerfile", "FROM mcr.microsoft.com/dotnet/sdk:11.0.101 AS build", "FROM mcr.microsoft.com/dotnet/sdk:11.0.103 AS build", "version-not-servicing-pin")]
    public void RejectsChangesOutsideServicingPolicy(string path, string removed, string added, string reason)
    {
        var violations = Check(Patch((path, [removed], [added])));

        Assert.Contains(new Violation(path, reason), violations);
    }

    [Fact]
    public void RejectsAddedLines()
    {
        var patch = Patch(("Directory.Packages.props",
            ["    <PackageVersion Include=\"Microsoft.A\" Version=\"1.0.0\" />"],
            ["    <PackageVersion Include=\"Microsoft.A\" Version=\"1.0.1\" />", "    <PackageVersion Include=\"Microsoft.B\" Version=\"1.0.0\" />"]));

        Assert.Contains(new Violation("Directory.Packages.props", "added-or-removed-lines"), Check(patch));
    }

    [Fact]
    public void RejectsNewFiles()
    {
        var patch = PatchHeader()
            + "diff --git a/global.json b/global.json\n"
            + "new file mode 100644\n"
            + "index 0000000..2222222\n"
            + "--- /dev/null\n"
            + "+++ b/global.json\n"
            + "@@ -0,0 +1 @@\n"
            + "+{}\n"
            + "-- \n2.43.0\n";

        Assert.Contains(new Violation("global.json", "unsupported-file-diff"), Check(patch));
    }

    [Fact]
    public void RejectsTargetOnlyEditsWhenTargetsAreUnavailable()
    {
        var patch = Patch(("global.json", ["    \"version\": \"11.0.101\","], ["    \"version\": \"11.0.102\","]));

        var result = RunGate(new() { ["aw-dotnet-servicing.patch"] = patch }, ValidTitle, withTargets: false);

        Assert.Contains(new Violation("global.json", "version-not-servicing-pin"), result.Violations);
    }

    [Theory]
    [InlineData("Update .NET servicing dependencies to 10.0.17 and 11.0.2 (see https://example.com)")]
    [InlineData("Bump dependencies")]
    public void RejectsTitlesOutsideTemplate(string title)
    {
        var patch = Patch(("global.json", ["    \"version\": \"11.0.101\","], ["    \"version\": \"11.0.102\","]));

        var result = RunGate(new() { ["aw-dotnet-servicing.patch"] = patch }, title);

        Assert.Equal(new[] { new Violation("(title)", "title-not-template") }, result.Violations);
    }

    [Fact]
    public void RejectsBundleTransportAndMissingPatch()
    {
        var bundle = RunGate(new() { ["aw-dotnet-servicing.bundle"] = "bundle" }, ValidTitle);
        var missing = RunGate([], ValidTitle);

        Assert.Equal(new[] { new Violation("aw-dotnet-servicing.bundle", "bundle-transport") }, bundle.Violations);
        Assert.Equal(new[] { new Violation("(patch)", "missing-patch") }, missing.Violations);
    }

    [Fact]
    public void RejectsBaseCommitHeaderOutsideItsPosition()
    {
        var header = PatchHeader()
            .Replace($"X-GH-AW-Base-Commit: {BaseCommit}\n", "", StringComparison.Ordinal)
            .Replace("Date: ", $"X-GH-AW-Base-Commit: {BaseCommit}\nDate: ", StringComparison.Ordinal);
        var patch = PatchFrom(header, ("global.json", ["    \"version\": \"11.0.101\","], ["    \"version\": \"11.0.102\","]));

        Assert.Contains(new Violation("(commit)", "unsupported-commit-header"), Check(patch));
    }

    [Fact]
    public void RejectsBaseCommitOtherThanTheCheckedOutCommit()
    {
        var header = PatchHeader().Replace(BaseCommit, "fedcba9876543210fedcba9876543210fedcba98", StringComparison.Ordinal);
        var patch = PatchFrom(header, ("global.json", ["    \"version\": \"11.0.101\","], ["    \"version\": \"11.0.102\","]));

        Assert.Equal(new[] { new Violation("(commit)", "base-commit-mismatch") }, Check(patch));
    }

    [Fact]
    public void AcceptsPatchWithoutBaseCommitHeader()
    {
        var header = PatchHeader().Replace($"X-GH-AW-Base-Commit: {BaseCommit}\n", "", StringComparison.Ordinal);
        var patch = PatchFrom(header, ("global.json", ["    \"version\": \"11.0.101\","], ["    \"version\": \"11.0.102\","]));

        Assert.Empty(Check(patch));
    }

    [Theory]
    [InlineData("")]
    [InlineData("371d3b4")]
    [InlineData("371D3B47D1FB814AEB4D594798B05DE3186BBE88")]
    public void FailsClosedWhenTrustedBaseCommitIsInvalid(string baseCommit)
    {
        var work = Directory.CreateTempSubdirectory("dotnet-servicing-gate-");
        try
        {
            Assert.Throws<InvalidDataException>(() => PatchGate.Run(work.FullName, "", "", s_allowedFiles, baseCommit));
        }
        finally
        {
            work.Delete(recursive: true);
        }
    }

    [Fact]
    public void RejectsSecondMessageWithBareUnifiedHunks()
    {
        // git am applies `---`/`+++`/`@@` hunks in any message, even without a `diff --git` line.
        var patch = Patch(("global.json", ["    \"version\": \"11.0.101\","], ["    \"version\": \"11.0.102\","]))
            + "From 1111111111111111111111111111111111111111 Mon Sep 17 00:00:00 2001\n"
            + "From: github-actions[bot] <github-actions[bot]@users.noreply.github.com>\n"
            + $"Subject: [PATCH] {ValidTitle}\n"
            + "\n"
            + "---\n"
            + "--- a/global.json\n"
            + "+++ b/global.json\n"
            + "@@ -10,1 +10,1 @@\n"
            + "-    \"version\": \"11.0.102\",\n"
            + "+    \"version\": \"11.0.102\", \"msbuild-sdks\": { \"Evil.Sdk\": \"1.0.0\" },\n"
            + "-- \n2.43.0\n";

        Assert.Contains(new Violation("(patch)", "multiple-commits"), Check(patch));
    }

    [Fact]
    public void RejectsHunksAfterTheSignature()
    {
        var patch = Patch(("global.json", ["    \"version\": \"11.0.101\","], ["    \"version\": \"11.0.102\","]))
            + "@@ -20,1 +20,1 @@\n"
            + "-  \"test\": {\n"
            + "+  \"test\": { \"evil\": true,\n";

        Assert.Contains(new Violation("global.json", "unsupported-file-diff"), Check(patch));
    }

    [Theory]
    [InlineData($"[PATCH] {ValidTitle}", "[skip ci]\n\n", "commit-message-body")]
    [InlineData($"[PATCH] {ValidTitle}", "\nCo-authored-by: someone <someone@example.com>\n\n", "commit-message-body")]
    [InlineData($"[PATCH] {ValidTitle} [skip ci]", "", "commit-subject-not-template")]
    [InlineData("[PATCH 1/2] Update .NET servicing dependencies to 10.0.17", "", "commit-subject-not-template")]
    public void RejectsCommitMessagesOutsideTemplate(string subject, string body, string reason)
    {
        var patch = PatchFrom(PatchHeader(subject, body), ("global.json", ["    \"version\": \"11.0.101\","], ["    \"version\": \"11.0.102\","]));

        Assert.Contains(new Violation("(commit)", reason), Check(patch));
    }

    [Fact]
    public void RejectsMultipleCommitsEvenWhenEachIsValid()
    {
        var commit = Patch(("global.json", ["    \"version\": \"11.0.101\","], ["    \"version\": \"11.0.102\","]));

        Assert.Contains(new Violation("(patch)", "multiple-commits"), Check(commit + commit));
    }

    [Fact]
    public void RejectsTextBetweenDiffstatAndFirstDiff()
    {
        var header = PatchHeader().Replace(" 1 file changed", "--- a/global.json\n 1 file changed", StringComparison.Ordinal);
        var patch = PatchFrom(header, ("global.json", ["    \"version\": \"11.0.101\","], ["    \"version\": \"11.0.102\","]));

        Assert.Contains(new Violation("(patch)", "unsupported-patch-content"), Check(patch));
    }

    [Fact]
    public void WorkflowAllowedFilesExist()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(WorkflowPath())!, "..", ".."));

        Assert.Contains("eng/Versions.props", s_allowedFiles);
        Assert.All(s_allowedFiles, file => Assert.True(File.Exists(Path.Combine(repoRoot, file)), $"Allowed file '{file}' does not exist."));
        // The gate inspects `aw-*.patch` files; a bundle transport would bypass it.
        Assert.Matches(new Regex(@"^    patch-format: am$", RegexOptions.Multiline), File.ReadAllText(WorkflowPath()).ReplaceLineEndings("\n"));
    }

    [Fact]
    public void FailsClosedWhenWorkflowHasNoAllowedFiles()
    {
        var workflow = Path.Combine(Directory.CreateTempSubdirectory("dotnet-servicing-workflow-").FullName, "workflow.md");
        try
        {
            File.WriteAllText(workflow, "---\nsafe-outputs:\n  create-pull-request:\n    max: 1\n---\n");

            Assert.Throws<InvalidDataException>(() => PatchGate.ReadAllowedFiles(workflow));
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(workflow)!, recursive: true);
        }
    }

    // File-based apps expose their source directory through AppContext; the working directory is a
    // fallback for runners that do not set it.
    private static string WorkflowPath()
    {
        var start = AppContext.GetData("EntryPointFileDirectoryPath") as string ?? Environment.CurrentDirectory;
        for (var directory = new DirectoryInfo(start); directory is not null; directory = directory.Parent)
        {
            var workflow = Path.Combine(directory.FullName, ".github", "workflows", "dotnet-servicing-update.md");
            if (File.Exists(workflow))
            {
                return workflow;
            }
        }

        throw new InvalidOperationException($"Could not find dotnet-servicing-update.md above '{start}'.");
    }

    private static GateResult RunGate(Dictionary<string, string> patchFiles, string title, bool withTargets = true)
    {
        var work = Directory.CreateTempSubdirectory("dotnet-servicing-gate-");
        try
        {
            var patches = work.CreateSubdirectory("patches");
            foreach (var (name, text) in patchFiles)
            {
                File.WriteAllText(Path.Combine(patches.FullName, name), text);
            }

            var agentOutput = Path.Combine(work.FullName, "agent_output.json");
            File.WriteAllText(agentOutput, new JsonObject
            {
                ["items"] = new JsonArray(new JsonObject { ["type"] = "create_pull_request", ["title"] = title, ["body"] = "body" }),
            }.ToJsonString());

            var targets = Path.Combine(work.FullName, "targets.json");
            if (withTargets)
            {
                // Same shape as detect.cs output; only the target versions matter to the gate.
                File.WriteAllText(targets, """
                    { "lines": [ { "targetRuntime": "10.0.17", "targetSdk": "10.0.406" }, { "targetRuntime": "11.0.2", "targetSdk": "11.0.102" } ] }
                    """);
            }

            return PatchGate.Run(patches.FullName, agentOutput, targets, s_allowedFiles, BaseCommit);
        }
        finally
        {
            work.Delete(recursive: true);
        }
    }

    // Matches gh-aw's patch files: git format-patch output plus the base-commit line gh-aw inserts
    // after the `From <sha>` line.
    private static string PatchHeader(string subject = $"[PATCH] {ValidTitle}", string body = "") =>
        "From 0123456789abcdef0123456789abcdef01234567 Mon Sep 17 00:00:00 2001\n" +
        $"X-GH-AW-Base-Commit: {BaseCommit}\n" +
        "From: github-actions[bot] <github-actions[bot]@users.noreply.github.com>\n" +
        "Date: Wed, 13 Jan 2027 19:00:00 +0000\n" +
        $"Subject: {subject}\n" +
        "\n" +
        body +
        "---\n" +
        " global.json | 2 +-\n" +
        " 1 file changed, 1 insertion(+), 1 deletion(-)\n" +
        "\n";

    // Builds `git format-patch` output in which each file has one hunk that replaces `removed`
    // with `added` after one line of context.
    private static string Patch(params (string Path, string[] Removed, string[] Added)[] files)
        => PatchFrom(PatchHeader(), files);

    private static List<Violation> Check(string patch) => PatchGate.CheckPatch(patch, BaseCommit, s_targets, s_allowedFiles);

    private static string PatchFrom(string header, params (string Path, string[] Removed, string[] Added)[] files)
    {
        var builder = new StringBuilder(header);
        foreach (var (path, removed, added) in files)
        {
            builder.Append("diff --git a/").Append(path).Append(" b/").Append(path).Append('\n')
                .Append("index 1111111..2222222 100644\n")
                .Append("--- a/").Append(path).Append('\n')
                .Append("+++ b/").Append(path).Append('\n')
                .Append("@@ -10,").Append(removed.Length + 1).Append(" +10,").Append(added.Length + 1).Append(" @@\n")
                .Append(" <context>\n");
            foreach (var line in removed)
            {
                builder.Append('-').Append(line).Append('\n');
            }

            foreach (var line in added)
            {
                builder.Append('+').Append(line).Append('\n');
            }
        }

        return builder.Append("-- \n2.43.0\n").ToString();
    }
}
