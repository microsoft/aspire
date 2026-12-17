// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.RegularExpressions;
using Xunit;

namespace Infrastructure.Tests;

/// <summary>
/// Runs eng/ResxTranslatorNotes/ResxTranslatorNotes.targets against a small RESX tree. Builds stay
/// green if the check silently stops reporting, so this is the only coverage that catches it.
/// </summary>
public sealed class ResxTranslatorNotesTests(ITestOutputHelper output)
{
    [Fact]
    public async Task ReportsStringsWithoutUsableNotesAtTheirEntries()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        await AssertReportsFindingsAsync(workspace, workspace.Path);
    }

    // A checkout reached through a symlink (for example macOS /tmp -> /private/tmp) can give
    // $(RepoRoot) and the RESX item paths different spellings of the same directory. The check
    // must still find every RESX file.
    [Fact]
    [SkipOnPlatform(TestPlatforms.Windows, "Creating symlinks on Windows needs elevation or developer mode.")]
    public async Task ReportsFindingsWhenRepoRootIsSpelledThroughASymlink()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        var linkedRoot = Path.Combine(workspace.Path, "linked-root");
        Directory.CreateSymbolicLink(linkedRoot, workspace.Path);
        await AssertReportsFindingsAsync(workspace, linkedRoot);
    }

    private async Task AssertReportsFindingsAsync(TemporaryWorkspace workspace, string repoRoot)
    {
        var targets = Path.Combine(RepoRoot.Path, "eng", "ResxTranslatorNotes", "ResxTranslatorNotes.targets");
        Write(workspace, "check.proj", $"""
            <Project>
              <PropertyGroup>
                <RepoRoot>{repoRoot}/</RepoRoot>
                <IntermediateOutputPath>obj/</IntermediateOutputPath>
                <ResxTranslatorNotesBaseline>$(MSBuildThisFileDirectory)baseline.txt</ResxTranslatorNotesBaseline>
              </PropertyGroup>
              <ItemGroup>
                <EmbeddedResource Include="src/**/*.resx" />
              </ItemGroup>
              <Import Project="{targets}" />
            </Project>
            """);

        // 61ca78afa5b436c9 is the 64-bit FNV-1a hash of the UTF-8 text "Old text".
        Write(workspace, "baseline.txt", """
            # Existing strings without notes.
            src/App/Resources/Old.resx:Baselined:61ca78afa5b436c9
            src/App/Resources/Old.resx:Changed:61ca78afa5b436c9
            """);

        Write(workspace, "src/App/Resources/Strings.Designer.cs", "");
        Write(workspace, "src/App/Resources/Strings.resx", """
            <?xml version="1.0" encoding="utf-8"?>
            <root>
              <data name="Missing" xml:space="preserve">
                <value>Start</value>
              </data>
              <data name="SkipsPlaceholder" xml:space="preserve">
                <value>Copy {0} to {1:N2}</value>
                <comment>Status line. {0} is the source path.</comment>
              </data>
              <data name="Valid" xml:space="preserve">
                <value>Hello {0}, {{1}} is literal</value>
                <comment>Greeting. {0} is the user name.</comment>
              </data>
              <data name="Baselined" xml:space="preserve">
                <value>Old text</value>
              </data>
              <data name="Changed" xml:space="preserve">
                <value>New text</value>
              </data>
              <data name="Icon" type="System.Byte[], mscorlib" mimetype="application/x-microsoft.net.object.bytearray.base64">
                <value>AAAA</value>
              </data>
            </root>
            """);

        // Culture-specific RESX files have no designer and aren't checked.
        Write(workspace, "src/App/Resources/Strings.fr.resx", """
            <?xml version="1.0" encoding="utf-8"?>
            <root>
              <data name="Missing" xml:space="preserve">
                <value>Démarrer</value>
              </data>
            </root>
            """);

        var dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
        var result = await TestProcessRunner.RunAsync(output, dotnet, ["msbuild", "check.proj", "-t:CheckResxTranslatorNotes", "-nologo", "-v:q"], workspace.Path);

        // MSBuild formats errors as
        //   /path/src/App/Resources/Strings.resx(3,4): error RESXNOTE001: <message> [/path/check.proj]
        // and can repeat them in its summary, so compare the distinct findings.
        var findings = Regex.Matches(result.Output, @"([\w.]+\.resx)\((\d+),(\d+)\): error RESXNOTE001: (.*?) \[")
            .Select(match => $"{match.Groups[1].Value}({match.Groups[2].Value},{match.Groups[3].Value}): {match.Groups[4].Value}")
            .Distinct()
            .ToArray();

        Assert.NotEqual(0, result.ExitCode);
        Assert.Equal(
            [
                "Strings.resx(3,4): 'Missing' needs a translator note. Add a non-empty <comment> that says where the text appears and what each placeholder contains.",
                "Strings.resx(6,4): The translator note for 'SkipsPlaceholder' doesn't mention {1}. Say what each placeholder contains.",
                "Strings.resx(17,4): 'Changed' needs a translator note. Add a non-empty <comment> that says where the text appears and what each placeholder contains.",
            ],
            findings);
    }

    private static void Write(TemporaryWorkspace workspace, string path, string contents)
    {
        var file = Path.Combine(workspace.Path, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, contents);
    }
}
