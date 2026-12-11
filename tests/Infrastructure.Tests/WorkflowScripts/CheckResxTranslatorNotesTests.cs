// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.TestUtilities;
using Xunit;

namespace Infrastructure.Tests;

/// <summary>
/// Tests for eng/scripts/check-resx-translator-notes.cs against real Git diffs.
/// </summary>
public sealed class CheckResxTranslatorNotesTests : IDisposable
{
    private const string ResourceDir = "src/Aspire.Sample/Resources";
    private const string Catalog = $"{ResourceDir}/Messages.resx";
    private const string Designer = $"{ResourceDir}/Messages.Designer.cs";

    private static readonly string s_appPath = Path.Combine(RepoRoot.Path, "eng", "scripts", "check-resx-translator-notes.cs");

    private readonly TemporaryWorkspace _workspace;
    private readonly ITestOutputHelper _output;

    public CheckResxTranslatorNotesTests(ITestOutputHelper output)
    {
        _output = output;
        _workspace = TemporaryWorkspace.Create(output);
        Git("init", "--quiet");
        Git("config", "user.name", "RESX tests");
        Git("config", "user.email", "resx@example.invalid");
        Git("config", "commit.gpgSign", "false");
        Write(Designer, "");
    }

    public void Dispose() => _workspace.Dispose();

    [Fact]
    [RequiresTools(["git"])]
    public async Task ReportsMissingContextAndPlaceholderIndicesOnChangedText()
    {
        Write(Catalog, """
            <root>
              <data name="Result"><value>Started {0}.</value></data>
              <data name="Untouched"><value>Existing text</value></data>
            </root>
            """);
        var baseCommit = Commit();
        Write(Catalog, """
            <root>
              <data name="Result">
                <value>Started {0} using port {1:D} ({1}).</value>
                <comment>CLI startup message. {0} is the resource name, for example api.</comment>
              </data>
              <data name="Untouched"><value>Existing text</value></data>
              <data name="NewLabel"><value>Start</value><comment> </comment></data>
            </root>
            """);
        var head = Commit();

        var result = await RunAsync("--base", baseCommit, "--head", head);

        Assert.Equal(1, result.ExitCode);
        Assert.Equal(
            [
                $"{Catalog}:Result: translator note does not mention {{1}}.",
                $"{Catalog}:NewLabel: missing translator context; add a non-empty <comment>.",
            ],
            Lines(result.StandardError));
    }

    [Fact]
    [RequiresTools(["git"])]
    public async Task IgnoresXmlFormattingNoteOnlyEditsDeletionsAndLogsSkippedNonSources()
    {
        Write(Catalog, """
            <root>
              <data name="Deleted"><value>Old label</value></data>
              <data name="Same"><value>Ports &amp; sockets</value></data>
              <data name="NoteOnly"><value>Listening at {0}</value></data>
            </root>
            """);
        var baseCommit = Commit();
        Write(Catalog, """
            <root>
              <data name="NoteOnly">
                <comment>CLI status message.</comment>
                <value>Listening at {0}</value>
              </data>
              <data xml:space="preserve" name="Same"><value><![CDATA[Ports & sockets]]></value></data>
              <data name="Count" type="System.Int32, mscorlib"><value>5</value></data>
            </root>
            """);
        Write($"{ResourceDir}/Messages.fr.resx", """<root><data name="Same"><value>Ports</value></data></root>""");

        var result = await RunAsync("--base", baseCommit, "--head", Commit());

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("", result.StandardError);
        Assert.Equal(
            [$"Skipped {ResourceDir}/Messages.fr.resx: no {ResourceDir}/Messages.fr.Designer.cs, so it isn't a neutral source RESX."],
            Lines(result.StandardOutput));
    }

    [Fact]
    [RequiresTools(["git"])]
    public async Task ChecksNewDottedSourceInWorkingTreeAndIgnoresEscapedPlaceholders()
    {
        var baseCommit = Commit();
        var path = $"{ResourceDir}/Errors.Validation.resx";
        Write($"{ResourceDir}/Errors.Validation.Designer.cs", "");
        Write(path, """
            <root>
              <data name="Error">
                <value>Exit code: {{{1, -8:D2}}}. Keep {{0}}.</value>
                <comment>CLI failure hint.</comment>
              </data>
              <data name="Success">
                <value>Exit code: {1:D2}. Keep {{0}}.</value>
                <comment>CLI success hint. {1} is the exit code, for example 10.</comment>
              </data>
              <data name="NewTitle"><value>Cannot run</value></data>
            </root>
            """);

        var result = await RunAsync("--base", baseCommit);

        Assert.Equal(1, result.ExitCode);
        Assert.Equal(
            [
                $"{path}:Error: translator note does not mention {{1}}.",
                $"{path}:NewTitle: missing translator context; add a non-empty <comment>.",
            ],
            Lines(result.StandardError));
    }

    [Fact]
    [RequiresTools(["git"])]
    public async Task RenamedSourceReportsOnlyChangedEntriesAtItsNewPath()
    {
        Write(Catalog, """
            <root>
              <data name="Title"><value>Start {0}</value></data>
              <data name="Subtitle"><value>Stop {0}</value></data>
              <data name="Footer"><value>Ready</value></data>
            </root>
            """);
        var baseCommit = Commit();
        var renamed = $"{ResourceDir}/Renamed.resx";
        Git("mv", Catalog, renamed);
        Git("mv", Designer, $"{ResourceDir}/Renamed.Designer.cs");
        Write(renamed, """
            <root>
              <data name="Title"><value>Start {0}</value></data>
              <data name="Subtitle"><value>Stop {0} now</value></data>
              <data name="Footer"><value>Ready</value></data>
            </root>
            """);

        var result = await RunAsync("--base", baseCommit, "--head", Commit());

        Assert.Equal(1, result.ExitCode);
        Assert.Equal([$"{renamed}:Subtitle: missing translator context; add a non-empty <comment>."], Lines(result.StandardError));
    }

    [Fact]
    [RequiresTools(["git"])]
    public async Task HeadIsCheckedInsteadOfTheWorkingTree()
    {
        var baseCommit = Commit();
        Write(Catalog, """<root><data name="Title"><value>Start {0}</value></data></root>""");
        var head = Commit();
        Write(Catalog, """<root><data name="Title"><value>Start {0}</value><comment>Button. {0} is the resource name, for example api.</comment></data></root>""");

        var pinned = await RunAsync("--base", baseCommit, "--head", head);
        var workingTree = await RunAsync("--base", baseCommit);

        Assert.Equal(1, pinned.ExitCode);
        Assert.Equal([$"{Catalog}:Title: missing translator context; add a non-empty <comment>."], Lines(pinned.StandardError));
        Assert.Equal(0, workingTree.ExitCode);
    }

    [Fact]
    [RequiresTools(["git"])]
    public async Task RecreatedSourceIsComparedWithTheSamePathInTheBase()
    {
        const string Contents = """<root><data name="Title"><value>Start {0}</value></data></root>""";
        Write(Catalog, Contents);
        var baseCommit = Commit();
        Git("rm", "--quiet", Catalog);
        Write(Catalog, Contents);

        var result = await RunAsync("--base", baseCommit);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("", result.StandardError);
    }

    [Theory]
    [InlineData("<root><data>")]
    [InlineData("""<?xml version="1.0" encoding="madeup"?><root />""")]
    [RequiresTools(["git"])]
    public async Task InvalidSourceFailsWithItsPath(string contents)
    {
        var baseCommit = Commit();
        Write(Catalog, contents);

        var result = await RunAsync("--base", baseCommit);

        Assert.Equal(2, result.ExitCode);
        Assert.StartsWith($"RESX translator note check could not run: {Catalog}:", result.StandardError);
    }

    private string Git(params string[] args) => GitCli.Run(_workspace.Path, args);

    private void Write(string path, string contents)
    {
        var file = Path.Combine(_workspace.Path, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, contents);
    }

    private string Commit()
    {
        Git("add", "--all");
        Git("commit", "--quiet", "--allow-empty", "-m", "Test snapshot");
        return Git("rev-parse", "HEAD");
    }

    private Task<ProcessResult> RunAsync(params string[] arguments)
    {
        // Use the repository SDK that runs this test so the file-based app builds with the pinned SDK.
        var dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
        return TestProcessRunner.RunAsync(_output, dotnet, ["run", s_appPath, "--", .. arguments], _workspace.Path);
    }

    private static string[] Lines(string text) =>
        text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
}
