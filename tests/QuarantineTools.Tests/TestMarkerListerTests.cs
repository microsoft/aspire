// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Tests.Utils;
using VerifyXunit;
using Xunit;

namespace QuarantineTools.Tests;

public class TestMarkerListerTests(ITestOutputHelper output)
{
    private const string AllKindsSource = """
        using Aspire.TestUtilities;
        using Xunit;

        namespace N.Tests;

        public class MarkersTests
        {
            [Fact]
            [QuarantinedTest("https://github.com/microsoft/aspire/issues/1")]
            public void Quarantined() { }

            [Fact]
            [Xunit.ActiveIssue("https://github.com/microsoft/aspire/issues/2", typeof(PlatformDetection), nameof(PlatformDetection.IsRunningOnCI))]
            public void Disabled() { }

            [Fact(Skip = "Flaky in CI - https://github.com/microsoft/aspire/issues/3")]
            public void Skipped() { }

            [ConditionalTheory(Skip = SkipReasons.Flaky)]
            [InlineData(true)]
            [InlineData(false, Skip = "https://github.com/microsoft/aspire/issues/4")]
            public void SkippedWithConstantAndSkippedRow(bool value) { }

            [Fact]
            [Aspire.TestUtilities.OuterloopTestAttribute("Slow")]
            public void Outerloop() { }

            [Fact(Skip = "Requires Windows.", SkipUnless = nameof(IsWindows))]
            public void ConditionallySkipped() { }

            [Fact]
            public void Plain() { }
        }

        [ActiveIssueAttribute("https://github.com/microsoft/aspire/issues/5")]
        public class DisabledTypeTests
        {
            [Fact]
            public void M() { }
        }
        """;

    [Fact]
    public async Task ListJson_ReportsEachMarkerKindOnMethodsAndTypes()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        WriteFile(workspace, "tests/MarkersTests.cs", AllKindsSource);

        var (exitCode, stdout, stderr) = RunList(workspace, json: true);

        Assert.Equal(0, exitCode);
        Assert.Equal("", stderr);
        await Verifier.Verify(stdout, "json").UseDirectory("Snapshots");
    }

    [Fact]
    public void MethodsWithoutMarkers_AreNotReported()
    {
        var markers = List("""
            namespace N;
            public class C
            {
                [Fact]
                public void Plain() { }

                [Obsolete("QuarantinedTest https://github.com/microsoft/aspire/issues/1")]
                private static void Helper() { }
            }
            """);

        Assert.Empty(markers);
    }

    [Fact]
    public void PlatformOrConditionRestrictedMarkers_AreFlaggedConditional()
    {
        var markers = List("""
            namespace N;
            public class C
            {
                [ActiveIssue("https://github.com/microsoft/aspire/issues/1")]
                public void A_Always() { }

                [ActiveIssue("https://github.com/microsoft/aspire/issues/2", TestPlatforms.Windows)]
                public void B_OnWindows() { }

                [ActiveIssue("https://github.com/microsoft/aspire/issues/3", typeof(PlatformDetection), nameof(PlatformDetection.IsRunningOnCI))]
                public void C_OnCI() { }

                [Fact(Skip = "https://github.com/microsoft/aspire/issues/4")]
                public void D_SkipAlways() { }

                [Fact(Skip = "Requires Windows.", SkipUnless = nameof(IsWindows))]
                public void E_SkipUnless() { }

                [Fact(Skip = "Not on CI.", SkipWhen = nameof(IsCI))]
                public void F_SkipWhen() { }
            }
            """);

        Assert.Equal(
            [("N.C.A_Always", false), ("N.C.B_OnWindows", true), ("N.C.C_OnCI", true), ("N.C.D_SkipAlways", false), ("N.C.E_SkipUnless", true), ("N.C.F_SkipWhen", true)],
            markers.Select(m => (m.Method, m.Conditional)).ToArray());
    }

    [Fact]
    public void NestedTypes_AreJoinedWithPlus_LikeQuarantineModeInput()
    {
        var markers = List("""
            namespace N1.N2
            {
                public class Outer
                {
                    public class Inner
                    {
                        [QuarantinedTest("https://github.com/microsoft/aspire/issues/1")]
                        public void M() { }
                    }
                }
            }
            """);

        var marker = Assert.Single(markers);
        Assert.Equal("N1.N2.Outer+Inner.M", marker.Method);
    }

    [Fact]
    public void SameMethodNameInTwoTypes_IsReportedOncePerType()
    {
        var markers = List("""
            namespace N;
            public class A { [ActiveIssue("https://github.com/microsoft/aspire/issues/1")] public void M() { } }
            public class B { [ActiveIssue("https://github.com/microsoft/aspire/issues/2")] public void M() { } }
            """);

        Assert.Collection(markers,
            m => Assert.Equal(("N.A.M", "https://github.com/microsoft/aspire/issues/1"), (m.Method, m.Issue)),
            m => Assert.Equal(("N.B.M", "https://github.com/microsoft/aspire/issues/2"), (m.Method, m.Issue)));
    }

    [Fact]
    public void PartialClassSplitAcrossFiles_ReportsEachFilesMethodsUnderTheSameTypeName()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        WriteFile(workspace, "tests/P/C.cs", """
            namespace N;
            public partial class C { [QuarantinedTest("https://github.com/microsoft/aspire/issues/1")] public void First() { } }
            """);
        WriteFile(workspace, "tests/P/C.More.cs", """
            namespace N;
            public partial class C { [QuarantinedTest("https://github.com/microsoft/aspire/issues/2")] public void Second() { } }
            """);

        var result = TestMarkerLister.Scan(workspace.Path, Directory.GetFiles(Path.Combine(workspace.Path, "tests", "P")));

        Assert.Empty(result.Errors);
        Assert.Collection(result.Markers,
            m => Assert.Equal(("N.C.Second", "tests/P/C.More.cs"), (m.Method, m.File)),
            m => Assert.Equal(("N.C.First", "tests/P/C.cs"), (m.Method, m.File)));
    }

    [Fact]
    public void AttributeInIfBlock_IsReportedOnlyWhenActiveWithNoSymbolsDefined()
    {
        // Files are parsed without preprocessor symbols, the same way -q/-u read them, so the result does not
        // depend on build configuration or target framework.
        var markers = List("""
            namespace N;
            public class C
            {
            #if !SOME_SYMBOL
                [QuarantinedTest("https://github.com/microsoft/aspire/issues/1")]
            #endif
                public void ActiveBranch() { }

            #if SOME_SYMBOL
                [QuarantinedTest("https://github.com/microsoft/aspire/issues/2")]
            #endif
                public void InactiveBranch() { }
            }
            """);

        var marker = Assert.Single(markers);
        Assert.Equal(("N.C.ActiveBranch", 5), (marker.Method, marker.Line));
    }

    [Fact]
    public void CrlfFile_ProducesTheSameRecordsAsLfFile()
    {
        const string source = """
            namespace N;
            public class C
            {
                [ActiveIssue(
                    "https://github.com/microsoft/aspire/issues/1",
                    typeof(PlatformDetection),
                    nameof(PlatformDetection.IsWindows))]
                public void M() { }
            }
            """;
        var lf = source.ReplaceLineEndings("\n");
        var crlf = source.ReplaceLineEndings("\r\n");

        var lfMarkers = List(lf);
        var crlfMarkers = List(crlf);

        var marker = Assert.Single(lfMarkers);
        Assert.Equal("ActiveIssue( \"https://github.com/microsoft/aspire/issues/1\", typeof(PlatformDetection), nameof(PlatformDetection.IsWindows))", marker.Attribute);
        Assert.Equal(lfMarkers, crlfMarkers);
    }

    [Fact]
    public void UnparseableFile_IsReportedAsError_WhileOtherFilesAreStillListed()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        WriteFile(workspace, "tests/Good.cs", """
            namespace N;
            public class Good { [QuarantinedTest("https://github.com/microsoft/aspire/issues/1")] public void M() { } }
            """);
        WriteFile(workspace, "tests/Broken.cs", """
            namespace N;
            public class Broken { [QuarantinedTest("https://github.com/microsoft/aspire/issues/2")] public void M( { }
            """);

        var (exitCode, stdout, stderr) = RunList(workspace, json: false);

        Assert.Equal(TestMarkerLister.FileErrorExitCode, exitCode);
        Assert.Equal("QuarantinedTest\tmethod\tN.Good.M\thttps://github.com/microsoft/aspire/issues/1\ttests/Good.cs:2\n", stdout);
        Assert.StartsWith("[error] tests/Broken.cs: 2 syntax error(s); first at (2,", stderr);
    }

    [Fact]
    public void MissingFileInFilesList_IsReportedAsError()
    {
        using var workspace = TemporaryWorkspace.Create(output);

        var (exitCode, stdout, stderr) = RunList(workspace, json: false, files: ["tests/Missing.cs"]);

        Assert.Equal(TestMarkerLister.FileErrorExitCode, exitCode);
        Assert.Equal("", stdout);
        Assert.StartsWith("[error] tests/Missing.cs: Failed to read file:", stderr);
    }

    [Fact]
    public void FilesList_ScansOnlyTheGivenCsFiles_WhileRootScanCoversTheTestsFolder()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        WriteFile(workspace, "tests/A/ATests.cs", "namespace N; public class A { [QuarantinedTest(\"https://github.com/microsoft/aspire/issues/1\")] public void M() { } }");
        WriteFile(workspace, "tests/B/BTests.cs", "namespace N; public class B { [QuarantinedTest(\"https://github.com/microsoft/aspire/issues/2\")] public void M() { } }");
        WriteFile(workspace, "src/C.cs", "namespace N; public class C { [QuarantinedTest(\"https://github.com/microsoft/aspire/issues/3\")] public void M() { } }");
        WriteFile(workspace, "tests/A/notes.md", "[QuarantinedTest]");

        var filesRun = RunList(workspace, json: false, files: ["tests/A/ATests.cs", "tests/A/notes.md", "src/C.cs"]);
        var rootRun = RunList(workspace, json: false);

        Assert.Equal(0, filesRun.ExitCode);
        Assert.Equal(["N.C.M", "N.A.M"], MethodNames(filesRun.Stdout));
        Assert.Equal(0, rootRun.ExitCode);
        Assert.Equal(["N.A.M", "N.B.M"], MethodNames(rootRun.Stdout));
    }

    [Fact]
    public void Output_IsSortedByFileThenMethod_RegardlessOfInputOrder()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        WriteFile(workspace, "tests/b.cs", "namespace N; public class B { [QuarantinedTest(\"https://x/1\")] public void Z() { } [QuarantinedTest(\"https://x/2\")] public void A() { } }");
        WriteFile(workspace, "tests/a.cs", "namespace N; public class C { [QuarantinedTest(\"https://x/3\")] public void M() { } }");
        string[] files = ["tests/b.cs", "tests/a.cs"];

        var forward = RunList(workspace, json: true, files: files);
        var reversed = RunList(workspace, json: true, files: [.. files.Reverse()]);
        var result = TestMarkerLister.Scan(workspace.Path, files.Select(f => Path.Combine(workspace.Path, f)));

        Assert.Equal(forward.Stdout, reversed.Stdout);
        Assert.Equal(
            [("tests/a.cs", "N.C.M"), ("tests/b.cs", "N.B.A"), ("tests/b.cs", "N.B.Z")],
            result.Markers.Select(m => (m.File, m.Method)).ToArray());
    }

    private static IReadOnlyList<TestMarker> List(string source)
    {
        var (markers, error) = TestMarkerLister.ListMarkers(source, "tests/C.cs");
        Assert.Null(error);
        return markers;
    }

    private static (int ExitCode, string Stdout, string Stderr) RunList(TemporaryWorkspace workspace, bool json, string[]? files = null)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var exitCode = TestMarkerLister.Run(workspace.Path, scanRootOverride: null, files ?? [], json, stdout, stderr);
        return (exitCode, stdout.ToString(), stderr.ToString());
    }

    private static string[] MethodNames(string textOutput) =>
        textOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.Split('\t')[2]).ToArray();

    private static void WriteFile(TemporaryWorkspace workspace, string relativePath, string content)
    {
        var path = Path.Combine(workspace.Path, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }
}
