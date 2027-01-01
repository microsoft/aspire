// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Tests.Utils;
using Xunit;

namespace QuarantineTools.Tests;

// These tests redirect the process-wide Console writers to capture what Program.Main prints, so they must
// not run in parallel with each other.
[CollectionDefinition(nameof(ListCommandLineTests), DisableParallelization = true)]
public sealed class ListCommandLineCollection;

[Collection(nameof(ListCommandLineTests))]
public class ListCommandLineTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData("--list -q", "-l/--list cannot be combined with -q/--quarantine or -u/--unquarantine.")]
    [InlineData("--list -u", "-l/--list cannot be combined with -q/--quarantine or -u/--unquarantine.")]
    [InlineData("--list -i https://github.com/microsoft/aspire/issues/1", "-i/--url, -a/--attribute and -m/--mode are only valid with -q/--quarantine or -u/--unquarantine.")]
    [InlineData("--list -a Some.Attribute", "-i/--url, -a/--attribute and -m/--mode are only valid with -q/--quarantine or -u/--unquarantine.")]
    [InlineData("--list -m activeissue", "-i/--url, -a/--attribute and -m/--mode are only valid with -q/--quarantine or -u/--unquarantine.")]
    [InlineData("--list N.C.M", "-l/--list does not take test names; it lists every marked test under the scan root or --files.")]
    [InlineData("--list -r tests --files tests/A.cs", "-r/--root and --files cannot be combined.")]
    [InlineData("--json", "--json and --files are only valid with -l/--list.")]
    [InlineData("-u N.C.M --files tests/A.cs", "--json and --files are only valid with -l/--list.")]
    public async Task InvalidListOptionCombinations_FailWithUsageError(string args, string expectedError)
    {
        var (exitCode, stdout, stderr) = await RunMainAsync(args.Split(' '));

        Assert.Equal(1, exitCode);
        Assert.Equal("", stdout);
        Assert.Equal(expectedError, stderr.TrimEnd());
    }

    [Fact]
    public async Task ListWithFilesButNoPaths_ReturnsUsageErrorWithoutScanning()
    {
        var (exitCode, stdout, stderr) = await RunMainAsync(["--list", "--json", "--files"]);

        Assert.Equal(1, exitCode);
        Assert.DoesNotContain("\"markers\"", stdout);
        Assert.Contains("--files", stderr);
    }

    [Theory]
    [InlineData("-m", "activeissue")]
    [InlineData("-a", "global::Xunit.ActiveIssueAttribute")]
    public async Task Unquarantine_RemovesGloballyQualifiedMarkerInNestedNamespace(string option, string value)
    {
        using var workspace = TemporaryWorkspace.Create(output);
        var file = Path.Combine(workspace.Path, "ATests.cs");
        File.WriteAllText(file, """
            namespace Outer
            {
                namespace Inner
                {
                    class A
                    {
                        [global::Xunit.ActiveIssue("https://github.com/microsoft/aspire/issues/1")]
                        void M() { }
                    }
                }
            }
            """);

        var (exitCode, _, stderr) = await RunMainAsync(["-u", option, value, "-r", workspace.Path, "Outer.Inner.A.M"]);

        Assert.Equal(0, exitCode);
        Assert.Equal("", stderr);
        Assert.DoesNotContain("ActiveIssue", File.ReadAllText(file));
    }

    [Fact]
    public async Task Unquarantine_ExplicitGlobalAttributePreservesRelativeAttribute()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        var file = Path.Combine(workspace.Path, "ATests.cs");
        File.WriteAllText(file, """
            namespace N;
            namespace Xunit
            {
                public class ActiveIssueAttribute(string reason) : System.Attribute;
            }

            class C
            {
                [global::Xunit.ActiveIssue("https://github.com/microsoft/aspire/issues/1")]
                [Xunit.ActiveIssue("Keep this attribute")]
                void M() { }
            }
            """);

        var (exitCode, _, stderr) = await RunMainAsync(["-u", "-a", "global::Xunit.ActiveIssueAttribute", "-r", workspace.Path, "N.C.M"]);

        Assert.Equal(0, exitCode);
        Assert.Equal("", stderr);
        var updated = File.ReadAllText(file);
        Assert.Contains("[Xunit.ActiveIssue(\"Keep this attribute\")]", updated);
        Assert.DoesNotContain("global::Xunit.ActiveIssue", updated);
    }

    [Fact]
    public async Task Quarantine_EscapedNamespaceIsPreservedInGeneratedUsing()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        var file = Path.Combine(workspace.Path, "ATests.cs");
        File.WriteAllText(file, "namespace N; class C { void M() { } }");

        var (exitCode, _, stderr) = await RunMainAsync([
            "-q", "-a", "global::@class.MarkerAttribute", "-i", "https://github.com/microsoft/aspire/issues/1",
            "-r", workspace.Path, "N.C.M"]);

        Assert.Equal(0, exitCode);
        Assert.Equal("", stderr);
        var updated = File.ReadAllText(file);
        Assert.Contains("using global::@class;", updated);
        Assert.Contains("[Marker(\"https://github.com/microsoft/aspire/issues/1\")]", updated);
    }

    [Fact]
    public async Task ListWithJsonAndFiles_WritesJsonForTheGivenFile()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        var file = Path.Combine(workspace.Path, "ATests.cs");
        File.WriteAllText(file, "namespace N; public class A { [QuarantinedTest(\"https://github.com/microsoft/aspire/issues/1\")] public void M() { } }");

        var (exitCode, stdout, stderr) = await RunMainAsync(["--list", "--json", "--files", file]);
        // Main resolves the repository root from the working directory, so the file is reported relative to it.
        var repoRoot = Program.FindRepoRoot(Directory.GetCurrentDirectory()) ?? Directory.GetCurrentDirectory();
        var expectedFile = Path.GetRelativePath(repoRoot, file).Replace('\\', '/');

        Assert.Equal(0, exitCode);
        Assert.Equal("", stderr);
        var expectedJson = $$"""
            {
              "markers": [
                {
                  "method": "N.A.M",
                  "file": "{{expectedFile}}",
                  "line": 1,
                  "endLine": 1,
                  "kind": "QuarantinedTest",
                  "issue": "https://github.com/microsoft/aspire/issues/1",
                  "attribute": "QuarantinedTest(\"https://github.com/microsoft/aspire/issues/1\")",
                  "scope": "method",
                  "conditional": false
                }
              ],
              "errors": []
            }

            """;
        Assert.Equal(expectedJson.ReplaceLineEndings("\n"), stdout);
    }

    [Fact]
    public void FindRepoRoot_AcceptsGitFileOfLinkedWorktree()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        File.WriteAllText(Path.Combine(workspace.Path, ".git"), "gitdir: /elsewhere/.git/worktrees/x");
        var nested = Directory.CreateDirectory(Path.Combine(workspace.Path, "tests", "A"));

        Assert.Equal(workspace.Path, Program.FindRepoRoot(nested.FullName));
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunMainAsync(string[] args)
    {
        var originalOut = Console.Out;
        var originalError = Console.Error;
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        Console.SetOut(stdout);
        Console.SetError(stderr);
        try
        {
            var exitCode = await Program.Main(args);
            return (exitCode, stdout.ToString(), stderr.ToString());
        }
        finally
        {
            Console.SetOut(originalOut);
            Console.SetError(originalError);
        }
    }
}
