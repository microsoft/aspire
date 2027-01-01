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
    public void NestedNamespacesAndTypes_UseFullNameLikeQuarantineModeInput()
    {
        var markers = List("""
            namespace N1
            {
                namespace N2.N3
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
            }
            """);

        var marker = Assert.Single(markers);
        Assert.Equal("N1.N2.N3.Outer+Inner.M", marker.Method);
    }

    [Theory]
    [InlineData("global::Aspire.TestUtilities.QuarantinedTest", "QuarantinedTest")]
    [InlineData("global :: Xunit.ActiveIssueAttribute", "ActiveIssue")]
    [InlineData("global::Aspire.TestUtilities.OuterloopTest", "OuterloopTest")]
    public void GloballyQualifiedMarkers_AreListed(string attribute, string kind)
    {
        var marker = Assert.Single(List($$"""
            class C
            {
                [{{attribute}}("https://github.com/microsoft/aspire/issues/1")]
                void M() { }
            }
            """));

        Assert.Equal((kind, "C.M", "https://github.com/microsoft/aspire/issues/1"), (marker.Kind, marker.Method, marker.Issue));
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
        Assert.Equal("ActiveIssue(\"https://github.com/microsoft/aspire/issues/1\", typeof(PlatformDetection), nameof(PlatformDetection.IsWindows))", marker.Attribute);
        Assert.Equal((4, 7), (marker.Line, marker.EndLine));
        Assert.Equal(lfMarkers, crlfMarkers);
    }

    [Fact]
    public void CrlfInsideMultilineReason_ProducesTheSameRecordsAsLf()
    {
        const string source = """
            class C
            {
                [Fact(Skip = @"First line
            second line")]
                void M() { }
            }
            """;

        var lfMarker = Assert.Single(List(source.ReplaceLineEndings("\n")));
        var crlfMarker = Assert.Single(List(source.ReplaceLineEndings("\r\n")));

        Assert.Equal(lfMarker, crlfMarker);
        Assert.Equal("Fact(Skip = @\"First line\nsecond line\")", lfMarker.Attribute);
    }

    [Fact]
    public void RespacedAttribute_HasTheSameAttributeText()
    {
        const string compact = """
            namespace N;
            public class C
            {
                [QuarantinedTest("https://github.com/microsoft/aspire/issues/1")]
                public void M() { }
            }
            """;
        const string respaced = """
            namespace N;
            public class C
            {
                [ QuarantinedTest (
                    "https://github.com/microsoft/aspire/issues/1" ) ]
                public void M() { }
            }
            """;

        var marker = Assert.Single(List(compact));
        Assert.Equal("QuarantinedTest(\"https://github.com/microsoft/aspire/issues/1\")", marker.Attribute);
        Assert.Equal(marker.Attribute, Assert.Single(List(respaced)).Attribute);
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
        Assert.Equal("[error] tests/Missing.cs: File not found.", stderr.TrimEnd());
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

    [Fact]
    public void FilesList_DirectoryOrNonFileArgument_IsReportedAsError()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        Directory.CreateDirectory(Path.Combine(workspace.Path, "tests", "A"));

        // "N.C.M" stands for a test name typed after --files, which takes every following argument as a path.
        var (exitCode, stdout, stderr) = RunList(workspace, json: false, files: ["tests/A", "N.C.M"]);

        Assert.Equal(TestMarkerLister.FileErrorExitCode, exitCode);
        Assert.Equal("", stdout);
        Assert.Equal(
            "[error] N.C.M: File not found.\n[error] tests/A: Path is a directory; --files takes files. Use -r/--root to scan a folder.",
            stderr.ReplaceLineEndings("\n").TrimEnd());
    }

    [Fact]
    public void FilesList_SameFileGivenTwice_IsListedOnce()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        WriteFile(workspace, "tests/A.cs", "namespace N; public class A { [QuarantinedTest(\"https://x/1\")] public void M() { } }");

        var (exitCode, stdout, _) = RunList(workspace, json: false, files: ["tests/A.cs", "./tests/A.cs", Path.Combine(workspace.Path, "tests", "A.cs")]);

        Assert.Equal(0, exitCode);
        Assert.Equal(["N.A.M"], MethodNames(stdout));
    }

    [Fact]
    public void MissingScanRoot_ExitsWithCode2()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        var exitCode = TestMarkerLister.Run(workspace.Path, scanRootOverride: "does-not-exist", [], json: false, stdout, stderr);

        Assert.Equal(2, exitCode);
        Assert.Equal($"Tests folder not found at: {Path.Combine(workspace.Path, "does-not-exist")}", stderr.ToString().TrimEnd());
    }

    [Fact]
    public void NullSkipIsOmitted_EmptySkipIsListed_AndTernarySkipIsConditional()
    {
        var markers = List("""
            namespace N;
            public class C
            {
                [Fact(Skip = null)]
                public void NullSkip() { }

                [Fact(Skip = "")]
                public void EmptySkip() { }

                [Fact(Skip = OperatingSystem.IsWindows() ? "https://github.com/microsoft/aspire/issues/1" : null)]
                public void TernarySkip() { }
            }
            """);

        Assert.Equal(
            [("N.C.EmptySkip", "Skip", false, null), ("N.C.TernarySkip", "Skip", true, "https://github.com/microsoft/aspire/issues/1")],
            markers.Select(marker => (marker.Method, marker.Kind, marker.Conditional, marker.Issue)).ToArray());
    }

    [Theory]
    [InlineData("default")]
    [InlineData("default(string)")]
    [InlineData("(null)")]
    [InlineData("false ? \"https://github.com/microsoft/aspire/issues/1\" : null")]
    public void SyntacticallyNullSkipReason_IsOmitted(string reason)
    {
        Assert.Empty(List($$"""
            class C
            {
                [Fact(Skip = {{reason}})]
                void M() { }
            }
            """));
    }

    [Fact]
    public void ConstantTernarySkipReason_ReportsOnlyTheSelectedReason()
    {
        var marker = Assert.Single(List("""
            class C
            {
                [Fact(Skip = true ? "https://github.com/microsoft/aspire/issues/1" : "https://github.com/microsoft/aspire/issues/2")]
                void M() { }
            }
            """));

        Assert.Equal(("https://github.com/microsoft/aspire/issues/1", false), (marker.Issue, marker.Conditional));
    }

    [Theory]
    [InlineData("See https://github.com/microsoft/aspire/issues/1.", "https://github.com/microsoft/aspire/issues/1")]
    [InlineData("Flaky (https://github.com/microsoft/aspire/issues/2), retry", "https://github.com/microsoft/aspire/issues/2")]
    [InlineData("Tracked in https://github.com/microsoft/aspire/issues/3; see also", "https://github.com/microsoft/aspire/issues/3")]
    [InlineData("No issue yet", null)]
    public void Issue_IsFirstUrlInReason_WithoutWrappingOrTrailingPunctuation(string reason, string? expectedIssue)
    {
        var markers = List($$"""
            namespace N;
            public class C
            {
                [Fact(Skip = "{{reason}}")]
                public void M() { }
            }
            """);

        Assert.Equal(expectedIssue, Assert.Single(markers).Issue);
    }

    [Fact]
    public void Sort_BreaksTiesByLineThenKind()
    {
        static TestMarker Marker(int line, string kind) => new("N.C.M", "tests/C.cs", line, line, kind, null, kind, "method", false);
        TestMarker[] unsorted = [Marker(9, "QuarantinedTest"), Marker(5, "Skip"), Marker(5, "ActiveIssue")];

        var sorted = TestMarkerLister.Sort(unsorted);

        Assert.Equal([(5, "ActiveIssue"), (5, "Skip"), (9, "QuarantinedTest")], sorted.Select(m => (m.Line, m.Kind)).ToArray());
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
