// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.TestUtilities;
using Xunit;

namespace Infrastructure.Tests;

[SkipOnPlatform(TestPlatforms.Windows, "The resolver runs only in Linux CLI E2E jobs, where Python is python3.")]
public sealed class ResolveCliE2EImagesScriptTests(ITestOutputHelper output) : IDisposable
{
    private static readonly string s_scriptPath = Path.Combine(RepoRoot.Path, "eng", "scripts", "resolve-cli-e2e-images.py");

    private readonly TemporaryWorkspace _workspace = TemporaryWorkspace.Create(output);

    public void Dispose() => _workspace.Dispose();

    [Fact]
    [RequiresTools(["python3"])]
    public async Task SkipsDotNetImageWhenEveryTerminalUsesAnExplicitPolyglotVariant()
    {
        WriteTestSource("GoPublishTests.cs", """
            public sealed class GoPublishTests
            {
                void A() => CliE2ETestHelpers.CreateDockerTestTerminal(repoRoot, strategy, output, variant: CliE2ETestHelpers.DockerfileVariant.PolyglotGo);
                // Not a call: nameof(CreateDockerTestTerminal) creates no terminal.
                string Name() => nameof(CliE2ETestHelpers.CreateDockerTestTerminal);
                void B() => CliE2ETestHelpers.CreateDockerTestTerminal
                (
                    repoRoot, strategy, output,
                    // A line break inside the variant reference must still select the Go image.
                    variant: DockerfileVariant
                        .PolyglotGo,
                    testName: "publish (go), \"quoted\"");
            }
            """);

        var images = await ResolveAsync("--filter-class \"Aspire.Cli.EndToEnd.Tests.GoPublishTests\"");

        Assert.Equal(Images(dotnet: false, polyglot: false, java: false, go: true), images);
    }

    [Theory]
    [InlineData("CliE2ETestHelpers.CreateDockerTestTerminal(repoRoot, strategy, output)")]
    [InlineData("CliE2ETestHelpers.CreateDockerTestTerminal\n        (repoRoot, strategy, output)")]
    [InlineData("CliE2ETestHelpers.CreateDockerTestTerminal (repoRoot, strategy, output)")]
    [InlineData("CliE2ETestHelpers.CreateDockerTestTerminal(repoRoot, strategy, output, variant: CliE2ETestHelpers.DockerfileVariant.DotNet)")]
    [InlineData("CliE2ETestHelpers.CreateDockerTestTerminal(repoRoot, strategy, output, variant: selectedVariant)")]
    [InlineData("CliE2ETestHelpers.CreateDockerTestTerminal(repoRoot, strategy, output, variant: useJava ? DockerfileVariant.PolyglotJava : DockerfileVariant.DotNet)")]
    [InlineData("CliE2ETestHelpers.CreateDockerTestTerminal(repoRoot, strategy, output, variant: useJava ? DockerfileVariant.PolyglotJava : DockerfileVariant.Polyglot)")]
    [InlineData("CliE2ETestHelpers.CreateDockerTestTerminal(repoRoot, strategy, output, DockerfileVariant.Polyglot)")]
    [InlineData("CliE2ETestHelpers.CreateDockerTestTerminal(repoRoot, strategy, output, workspace: (variant: DockerfileVariant.PolyglotGo, workspace).workspace)")]
    [InlineData("CliE2ETestHelpers.CreateDockerTestTerminal(repoRoot, strategy, output, variant: DockerfileVariant.Polyglot, variant: DockerfileVariant.Polyglot)")]
    [InlineData("CliE2ETestHelpers.CreateDockerTestTerminal(repoRoot, strategy, output, variant: DockerfileVariant.Polyglot")]
    [RequiresTools(["python3"])]
    public async Task KeepsDotNetImageWhenATerminalIsNotProvablyNonDotNet(string secondTerminal)
    {
        // The first call provably uses the polyglot image, so the result depends only on
        // whether the second call is recognized as a call that may use the DotNet image.
        WriteTestSource("TypeScriptPublishTests.cs", $$"""
            public sealed class TypeScriptPublishTests
            {
                void A() => CliE2ETestHelpers.CreateDockerTestTerminal(repoRoot, strategy, output, variant: CliE2ETestHelpers.DockerfileVariant.Polyglot);
                void B() => {{secondTerminal}};
            }
            """);

        var images = await ResolveAsync("--filter-class \"Aspire.Cli.EndToEnd.Tests.TypeScriptPublishTests\"");

        Assert.StartsWith("dotnet=true\npolyglot=true\n", images);
    }

    [Fact]
    [RequiresTools(["python3"])]
    public async Task CombinesPartialClassFilesAndIgnoresClassesWithTheSamePrefix()
    {
        WriteTestSource("JavaPolyglotTests.cs", """
            public sealed partial class JavaPolyglotTests
            {
                void A() => CliE2ETestHelpers.CreateDockerTestTerminal(repoRoot, strategy, output, variant: CliE2ETestHelpers.DockerfileVariant.PolyglotJava);
            }
            """);
        WriteTestSource("JavaPolyglotTests.Config.cs", """
            public sealed partial class JavaPolyglotTests
            {
                void B() => CliE2ETestHelpers.CreateDockerTestTerminal(repoRoot, strategy, output);
            }
            """);
        WriteTestSource("JavaPolyglotTestsExtra.cs", """
            public sealed class JavaPolyglotTestsExtra
            {
                void A() => CliE2ETestHelpers.CreateDockerTestTerminal(repoRoot, strategy, output, variant: CliE2ETestHelpers.DockerfileVariant.PolyglotGo);
            }
            """);

        var images = await ResolveAsync("--filter-class=Aspire.Cli.EndToEnd.Tests.JavaPolyglotTests");

        Assert.Equal(Images(dotnet: true, polyglot: false, java: true, go: false), images);
    }

    [Theory]
    [InlineData("")]
    [InlineData("void B() => CliE2ETestHelpers.CreateDockerTestTerminal(repoRoot, strategy, output, variant: CliE2ETestHelpers.DockerfileVariant.Polyglot);")]
    [RequiresTools(["python3"])]
    public async Task KeepsDotNetImageWhenTheClassUsesAHelperThatCreatesTerminals(string ownTerminal)
    {
        Directory.CreateDirectory(Path.Combine(_workspace.Path, "Helpers"));
        WriteTestSource(Path.Combine("Helpers", "ConfigSourceTestContext.cs"), """
            internal sealed class ConfigSourceTestContext
            {
                public void Run() => CliE2ETestHelpers.CreateDockerTestTerminal(repoRoot, strategy, output);
            }
            """);
        WriteTestSource("ConfigSourceTests.cs", $$"""
            public sealed class ConfigSourceTests
            {
                void A() => new ConfigSourceTestContext().Run();
                {{ownTerminal}}
            }
            """);

        var images = await ResolveAsync("--filter-class \"Aspire.Cli.EndToEnd.Tests.ConfigSourceTests\"");

        Assert.StartsWith("dotnet=true\n", images);
    }

    [Fact]
    [RequiresTools(["python3"])]
    public async Task IgnoresMentionsOfOtherTestClasses()
    {
        WriteTestSource("JavaPolyglotTests.cs", """
            public sealed class JavaPolyglotTests
            {
                [Fact]
                public void A() => CliE2ETestHelpers.CreateDockerTestTerminal(repoRoot, strategy, output);
            }
            """);
        WriteTestSource("JavaPolyglotApphostDirectoryTests.cs", """
            // Mirrors JavaPolyglotTests for an AppHost in a subdirectory.
            public sealed class JavaPolyglotApphostDirectoryTests
            {
                void A() => CliE2ETestHelpers.CreateDockerTestTerminal(repoRoot, strategy, output, variant: CliE2ETestHelpers.DockerfileVariant.PolyglotJava);
            }
            """);

        var images = await ResolveAsync("--filter-class \"Aspire.Cli.EndToEnd.Tests.JavaPolyglotApphostDirectoryTests\"");

        Assert.Equal(Images(dotnet: false, polyglot: false, java: true, go: false), images);
    }

    [Fact]
    [RequiresTools(["python3"])]
    public async Task SelectsNoImagesForAClassMarkedNoPrebuiltCliE2EImages()
    {
        WriteTestSource("CliInstallStrategyTests.cs", """
            [Collection(CliInstallEnvironmentCollection.Name)]
            [NoPrebuiltCliE2EImages]
            public class CliInstallStrategyTests
            {
                void A() => CliE2ETestHelpers.ConfigureDockerContainerSource(options, "/repo", CliE2ETestHelpers.DockerfileVariant.PolyglotJava);
                void B() => CliE2ETestHelpers.ConfigureDockerContainerSource(options, "/repo", CliE2ETestHelpers.DockerfileVariant.PolyglotGo);
            }
            """);

        var images = await ResolveAsync("--filter-class \"Aspire.Cli.EndToEnd.Tests.Helpers.CliInstallStrategyTests\"");

        Assert.Equal(Images(dotnet: false, polyglot: false, java: false, go: false), images);
    }

    [Theory]
    [InlineData("ConfigurationOnlyTests", false, false)]
    [InlineData("GoPublishTests", false, true)]
    [InlineData("SmokeTests", true, false)]
    [RequiresTools(["python3"])]
    public async Task UsesOnlyTheSelectedClassInAFileWithSeveralClasses(string className, bool dotnet, bool go)
    {
        // The opt-out, the Go call and the default (.NET) call each belong to a different class.
        WriteTestSource("SharedTests.cs", """
            [Collection(CliInstallEnvironmentCollection.Name)]
            [NoPrebuiltCliE2EImages]
            public sealed class ConfigurationOnlyTests
            {
                void A() => CliE2ETestHelpers.ConfigureDockerContainerSource(options, "/repo", CliE2ETestHelpers.DockerfileVariant.PolyglotJava);
            }

            [Collection(CliInstallEnvironmentCollection.Name)]
            public sealed class GoPublishTests(ITestOutputHelper output) : IDisposable
            {
                void A() => CliE2ETestHelpers.CreateDockerTestTerminal(repoRoot, strategy, output, variant: CliE2ETestHelpers.DockerfileVariant.PolyglotGo);
            }

            public sealed class SmokeTests
            {
                void A() => CliE2ETestHelpers.CreateDockerTestTerminal(repoRoot, strategy, output);
            }
            """);

        var images = await ResolveAsync($"--filter-class \"Aspire.Cli.EndToEnd.Tests.{className}\"");

        Assert.Equal(Images(dotnet: dotnet, polyglot: false, java: false, go: go), images);
    }

    [Fact]
    [RequiresTools(["python3"])]
    public async Task IgnoresTheOptOutAttributeInCommentsAndStrings()
    {
        WriteTestSource("GoConfigTests.cs", """
            // Not [NoPrebuiltCliE2EImages]: this class starts containers.
            public class GoConfigTests
            {
                const string Note = "[NoPrebuiltCliE2EImages]";
                void A() => CliE2ETestHelpers.CreateDockerTestTerminal(repoRoot, strategy, output, variant: CliE2ETestHelpers.DockerfileVariant.PolyglotGo);
            }
            """);

        var images = await ResolveAsync("--filter-class \"Aspire.Cli.EndToEnd.Tests.GoConfigTests\"");

        Assert.Equal(Images(dotnet: false, polyglot: false, java: false, go: true), images);
    }

    [Theory]
    [InlineData("--filter-not-trait \"quarantined=true\" --filter-not-trait \"outerloop=true\"")]
    [InlineData("--filter-class \"*.GoPublishTests\" --filter-class \"*.SmokeTests\"")]
    [InlineData("--filter-class Aspire.Cli.EndToEnd.Tests.GoPublishTests \"--filter-class\" \"Aspire.Cli.EndToEnd.Tests.SmokeTests\"")]
    [InlineData("--filter-class Aspire.Cli.EndToEnd.Tests.GoPublishTests --filter-class=Aspire.Cli.EndToEnd.Tests.SmokeTests")]
    [InlineData("--filter-class \"Aspire.Cli.EndToEnd.Tests.GoPublishTests")]
    [InlineData("--filter-class \"Aspire.Cli.EndToEnd.Tests.MissingTests\"")]
    [InlineData("--filter-class \"Aspire.Cli.EndToEnd.Tests.Go*\"")]
    [InlineData("")]
    [RequiresTools(["python3"])]
    public async Task RequiresEveryImageWhenTheJobDoesNotSelectOneKnownClass(string testArgs)
    {
        WriteTestSource("GoPublishTests.cs", """
            public sealed class GoPublishTests
            {
                void A() => CliE2ETestHelpers.CreateDockerTestTerminal(repoRoot, strategy, output, variant: CliE2ETestHelpers.DockerfileVariant.PolyglotGo);
            }
            """);

        var images = await ResolveAsync(testArgs);

        Assert.Equal(Images(dotnet: true, polyglot: true, java: true, go: true), images);
    }

    private void WriteTestSource(string fileName, string content)
    {
        File.WriteAllText(Path.Combine(_workspace.Path, fileName), content);
    }

    private async Task<string> ResolveAsync(string testArgs)
    {
        var result = await TestProcessRunner.RunAsync(
            output,
            "python3",
            // Attach the value the way run-tests.yml does: a value starting with "--" and
            // without spaces would otherwise be parsed as another option.
            [s_scriptPath, "--tests-dir", _workspace.Path, $"--test-args={testArgs}"],
            RepoRoot.Path);

        Assert.True(result.ExitCode == 0, result.Output);

        return result.StandardOutput.ReplaceLineEndings("\n");
    }

    private static string Images(bool dotnet, bool polyglot, bool java, bool go)
    {
        static string Format(bool value) => value ? "true" : "false";

        return $"dotnet={Format(dotnet)}\npolyglot={Format(polyglot)}\njava={Format(java)}\ngo={Format(go)}\n";
    }
}
