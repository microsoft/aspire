// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections;
using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.Versioning;
using System.Text.Json;
using Aspire.Hosting.Dotnet.Watch;
using Aspire.Hosting.Utils;
using Aspire.Shared.DotnetWatch;

#pragma warning disable ASPIRETESTING001 // AddMsTest is experimental.

namespace Aspire.Hosting.Dotnet.Tests.Watch;

/// <summary>
/// Evaluates fixture projects with real .NET SDKs 10 and 11 through the evaluation adapter of the .NET watch layout.
/// </summary>
public class DotnetWatchProjectGraphTests(ITestOutputHelper output)
{
    private const DotnetWatchEvaluationContext Ordinary = DotnetWatchEvaluationContext.Ordinary;
    private const DotnetWatchEvaluationContext Watcher = DotnetWatchEvaluationContext.Watcher;

    [Theory]
    [InlineData(10)]
    [InlineData(11)]
    public async Task EvaluatesActiveImportsAndReferencesWithoutBuilding(int sdkMajor)
    {
        using var fixture = DotnetWatchEvaluationFixture.Create(output, sdkMajor);
        var library = fixture.Project("Library");
        var ignored = fixture.Project("Ignored");
        var imported = fixture.Write("build/active.input", """
            <Project>
              <PropertyGroup><ReferenceDirectory>$(MSBuildThisFileDirectory)../Library</ReferenceDirectory></PropertyGroup>
              <ItemGroup><ProjectReference Include="$(ReferenceDirectory)/Library.csproj" /></ItemGroup>
            </Project>
            """);
        fixture.Write("build/inactive.input", """
            <Project><ItemGroup><ProjectReference Include="../Ignored/Ignored.csproj" /></ItemGroup></Project>
            """);
        var project = fixture.Project("App", """
            <Import Project="../build/active.input" Condition="'$(Configuration)' == 'Release'" />
            <Import Project="../build/inactive.input" Condition="'$(Configuration)' == 'Never'" />
            <Target Name="Build"><Error Text="Evaluation must not build fixture projects." /></Target>
            <Target Name="Restore"><Error Text="Evaluation must not restore fixture projects." /></Target>
            """);

        var graph = await fixture.EvaluateAsync(project, configuration: "Release");

        Assert.Equal([project, library], graph.Projects.Keys);
        Assert.Equal([project], graph.Roots);
        var node = graph.Projects[project];
        Assert.Equal([library], node.References);
        Assert.Equal(
            new[] { Path.Combine(fixture.Path, "Directory.Build.props"), Path.Combine(fixture.Path, "Directory.Build.targets"), Path.Combine(fixture.Path, "Directory.Packages.props"), imported, project }.Order(StringComparer.Ordinal),
            node.Imports.Where(path => path.StartsWith(fixture.Path, StringComparison.Ordinal)).Order(StringComparer.Ordinal));
        Assert.False(graph.Projects.ContainsKey(ignored));
        Assert.Equal("Release", node.Properties["Configuration"]);
        Assert.Equal("Release", graph.Projects[library].Properties["Configuration"]);
        Assert.Empty(node.Issues);
        Assert.Equal(fixture.SdkDirectory, graph.SdkDirectory);
        Assert.Equal(fixture.DotnetExecutablePath, graph.DotnetExecutablePath);
        Assert.Equal(fixture.Sdk.Version, graph.SdkVersion);
        Assert.False(Directory.Exists(Path.Combine(Path.GetDirectoryName(project)!, "bin")));
        Assert.False(Directory.Exists(Path.Combine(Path.GetDirectoryName(project)!, "obj")));
    }

    [Theory]
    [InlineData(10)]
    [InlineData(11)]
    public async Task PassedValuesAreGlobalPropertiesInOrdinaryBuildsAndEnvironmentVariablesForTheWatcher(int sdkMajor)
    {
        using var fixture = DotnetWatchEvaluationFixture.Create(output, sdkMajor);
        var library = fixture.Project("Library");
        var project = fixture.Project("App", """
            <PropertyGroup>
              <BuildFlavor>unconditional</BuildFlavor>
              <RunArguments>$(EscapedValue)</RunArguments>
            </PropertyGroup>
            <ItemGroup Condition="'$(BuildFlavor)' == 'requested'"><ProjectReference Include="../Library/Library.csproj" /></ItemGroup>
            """);
        var properties = new Dictionary<string, string>
        {
            ["BuildFlavor"] = "requested",
            ["EscapedValue"] = "one;two%3B$(Other),\"quoted\"",
        };

        var ordinary = await fixture.EvaluateAsync(project, Ordinary, "Debug", properties);
        var watcher = await fixture.EvaluateAsync(project, Watcher, "Debug", properties);

        // A global property wins over the project's assignment and stays literal.
        Assert.Equal([library], ordinary.Projects[project].References);
        Assert.Equal(properties["EscapedValue"], ordinary.Projects[project].Properties["RunArguments"]);

        // An environment variable loses to it, and MSBuild unescapes it once.
        Assert.Empty(watcher.Projects[project].References);
        Assert.Equal("one;two;$(Other),\"quoted\"", watcher.Projects[project].Properties["RunArguments"]);
        Assert.False(DotnetWatchProjectGraph.Compare(ordinary, watcher).IsEquivalent);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(11)]
    public async Task AReferenceThatSetsTheConfigurationFailsTheCheckAndEvaluatesAgainInTheOrdinaryContext(int sdkMajor)
    {
        using var fixture = DotnetWatchEvaluationFixture.Create(output, sdkMajor);
        var library = fixture.Project("Library", "<PropertyGroup><Configuration>Release</Configuration></PropertyGroup>");
        var project = fixture.Project("App", """<ItemGroup><ProjectReference Include="../Library/Library.csproj" /></ItemGroup>""");

        var watcher = await fixture.EvaluateAsync(project, Watcher);

        Assert.Equal(
            [new(DotnetWatchBuildContextProblemKind.ConfigurationNotDebug, library, "Configuration")],
            DotnetWatchProjectGraph.FindBuildContextProblems(watcher, project, requireAnyCpuPlatform: false));
        Assert.Equal("Debug", watcher.Projects[project].Properties["Configuration"]);
        Assert.Equal("Release", watcher.Projects[library].Properties["Configuration"]);
        Assert.Contains(DotnetWatchEvaluationFixture.InProjectDirectory(library, "bin/Release/net10.0"), watcher.Projects[library].Outputs);

        // An unwatched project builds with the AppHost's configuration as a global property, which the assignment cannot
        // change, so its outputs come from an ordinary evaluation.
        var ordinary = await fixture.EvaluateAsync(project, Ordinary, "Debug");

        Assert.Equal("Debug", ordinary.Projects[library].Properties["Configuration"]);
        Assert.Contains(DotnetWatchEvaluationFixture.InProjectDirectory(library, "bin/Debug/net10.0"), ordinary.Projects[library].Outputs);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(11)]
    public async Task OnlyAFinalConfigurationOtherThanDebugFailsTheCheck(int sdkMajor)
    {
        using var fixture = DotnetWatchEvaluationFixture.Create(output, sdkMajor);
        var release = fixture.Project("Release", "<PropertyGroup><Configuration>Release</Configuration></PropertyGroup>");
        var lowercase = fixture.Project("Lowercase", "<PropertyGroup><Configuration>debug</Configuration></PropertyGroup>");
        var restored = fixture.Project("Restored", """
            <PropertyGroup><Configuration>Release</Configuration></PropertyGroup>
            <PropertyGroup><Configuration>Debug</Configuration></PropertyGroup>
            """);

        var graph = await fixture.EvaluateAsync(fixture.CreateRequest(Watcher, [release, lowercase, restored], workingDirectory: fixture.Path, sdkSelectionDirectory: fixture.Path));

        Assert.Equal(
            [new(DotnetWatchBuildContextProblemKind.ConfigurationNotDebug, release, "Configuration")],
            DotnetWatchProjectGraph.FindBuildContextProblems(graph, release, requireAnyCpuPlatform: false));

        // MSBuild's conditions treat "debug" as Debug, but the output folders keep its casing, which a case-sensitive file
        // system tells apart from the folders of an ordinary Debug build.
        Assert.Contains(DotnetWatchEvaluationFixture.InProjectDirectory(lowercase, "bin/debug/net10.0"), graph.Projects[lowercase].Outputs);
        Assert.Equal(
            [new(DotnetWatchBuildContextProblemKind.ConfigurationNotDebug, lowercase, "Configuration")],
            DotnetWatchProjectGraph.FindBuildContextProblems(graph, lowercase, requireAnyCpuPlatform: false));

        // A configuration that a later assignment restores passes, although what the project derives from it in between
        // differs from the ordinary build.
        Assert.Empty(DotnetWatchProjectGraph.FindBuildContextProblems(graph, restored, requireAnyCpuPlatform: false));
    }

    [Theory]
    [InlineData(10)]
    [InlineData(11)]
    public async Task AnotherPlatformFailsTheCheckOnlyForTheTemporarySolution(int sdkMajor)
    {
        // The watcher builds several project files through a temporary solution, which passes Platform=AnyCPU to them.
        using var fixture = DotnetWatchEvaluationFixture.Create(output, sdkMajor);
        var project = fixture.Project("App", "<PropertyGroup><Platform>x64</Platform></PropertyGroup>");

        var graph = await fixture.EvaluateAsync(project, Watcher);

        Assert.Equal("x64", graph.Projects[project].Properties["Platform"]);
        Assert.Empty(DotnetWatchProjectGraph.FindBuildContextProblems(graph, project, requireAnyCpuPlatform: false));
        Assert.Equal(
            [new(DotnetWatchBuildContextProblemKind.PlatformNotAnyCpu, project, "Platform")],
            DotnetWatchProjectGraph.FindBuildContextProblems(graph, project, requireAnyCpuPlatform: true));
    }

    [Theory]
    [InlineData("AdditionalProperties=\"Configuration=Release\"", "AdditionalProperties", 10)]
    [InlineData("AdditionalProperties=\"Configuration=Release\"", "AdditionalProperties", 11)]
    [InlineData("SetConfiguration=\"Configuration=Release\"", "SetConfiguration", 10)]
    [InlineData("SetConfiguration=\"Configuration=Release\"", "SetConfiguration", 11)]
    [InlineData("SetPlatform=\"Platform=x64\"", "SetPlatform", 10)]
    [InlineData("SetPlatform=\"Platform=x64\"", "SetPlatform", 11)]
    [InlineData("Targets=\"Build\"", "Targets", 10)]
    [InlineData("Targets=\"Build\"", "Targets", 11)]
    [InlineData("GlobalPropertiesToRemove=\"Configuration\"", "GlobalPropertiesToRemove", 10)]
    [InlineData("GlobalPropertiesToRemove=\"Configuration\"", "GlobalPropertiesToRemove", 11)]
    [InlineData("Properties=\"Configuration=Release\"", "Properties", 10)]
    [InlineData("Properties=\"Configuration=Release\"", "Properties", 11)]
    [InlineData("UndefineProperties=\"Configuration\"", "UndefineProperties", 10)]
    [InlineData("UndefineProperties=\"Configuration\"", "UndefineProperties", 11)]
    [InlineData("SetTargetFramework=\"TargetFramework=net10.0;Flavor=Special\"", "SetTargetFramework", 10)]
    [InlineData("SetTargetFramework=\"TargetFramework=net10.0;Flavor=Special\"", "SetTargetFramework", 11)]
    public async Task ReferenceMetadataThatChangesGlobalPropertiesIsReported(string metadata, string name, int sdkMajor)
    {
        using var fixture = DotnetWatchEvaluationFixture.Create(output, sdkMajor);
        var library = fixture.Project("Library");
        var project = fixture.Project("App", $$"""
            <ItemGroup><ProjectReference Include="../Library/Library.csproj" {{metadata}} /></ItemGroup>
            <Target Name="Build"><Error Text="Evaluation must not build fixture projects." /></Target>
            """);

        var graph = await fixture.EvaluateAsync(project, Watcher);

        Assert.Equal([new(DotnetWatchProjectIssueKind.ReferenceChangesGlobalProperties, name, project, 6, 14)], graph.Projects[project].Issues);
        Assert.Equal([library], graph.Projects[project].References);
        Assert.Equal(
            [new(DotnetWatchBuildContextProblemKind.ReferenceChangesGlobalProperties, project, name, project, 6, 14)],
            DotnetWatchProjectGraph.FindBuildContextProblems(graph, project, requireAnyCpuPlatform: false));
    }

    [Theory]
    [InlineData("<PassOutputPathToReferencedProjects>false</PassOutputPathToReferencedProjects>", "PassOutputPathToReferencedProjects", 10)]
    [InlineData("<PassOutputPathToReferencedProjects>false</PassOutputPathToReferencedProjects>", "PassOutputPathToReferencedProjects", 11)]
    [InlineData("<_GlobalPropertiesToRemoveFromProjectReferences>OutputPath</_GlobalPropertiesToRemoveFromProjectReferences>", "_GlobalPropertiesToRemoveFromProjectReferences", 10)]
    [InlineData("<_GlobalPropertiesToRemoveFromProjectReferences>OutputPath</_GlobalPropertiesToRemoveFromProjectReferences>", "_GlobalPropertiesToRemoveFromProjectReferences", 11)]
    [InlineData("<ShouldUnsetParentConfigurationAndPlatform>true</ShouldUnsetParentConfigurationAndPlatform>", "ShouldUnsetParentConfigurationAndPlatform", 10)]
    [InlineData("<ShouldUnsetParentConfigurationAndPlatform>true</ShouldUnsetParentConfigurationAndPlatform>", "ShouldUnsetParentConfigurationAndPlatform", 11)]
    public async Task ProjectPropertiesThatChangeTheGlobalPropertiesOfReferencesAreReported(string property, string name, int sdkMajor)
    {
        using var fixture = DotnetWatchEvaluationFixture.Create(output, sdkMajor);
        fixture.Project("Library");
        var project = fixture.Project("App", $$"""
            <PropertyGroup>{{property}}</PropertyGroup>
            <ItemGroup><ProjectReference Include="../Library/Library.csproj" /></ItemGroup>
            """);

        var graph = await fixture.EvaluateAsync(project, Watcher, "Debug");

        Assert.Equal([new(DotnetWatchProjectIssueKind.ReferenceChangesGlobalProperties, name, project, 6, 18)], graph.Projects[project].Issues);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(11)]
    public async Task ASetTargetFrameworkThatOnlySelectsAFrameworkIsFollowed(int sdkMajor)
    {
        using var fixture = DotnetWatchEvaluationFixture.Create(output, sdkMajor);
        var multi = fixture.Project("Multi", targetFramework: "<TargetFrameworks>netstandard2.0;net8.0</TargetFrameworks>");
        var app = fixture.Project("App", """
            <ItemGroup><ProjectReference Include="../Multi/Multi.csproj" SetTargetFramework="TargetFramework=net8.0;" /></ItemGroup>
            """);

        var graph = await fixture.EvaluateAsync(app, Watcher, "Debug");

        Assert.Equal(["net8.0"], graph.Projects[multi].TargetFrameworks);
        Assert.Empty(graph.Projects.Values.SelectMany(static node => node.Issues));
    }

    [Theory]
    [InlineData(10)]
    [InlineData(11)]
    public async Task EachCasingOfASelectedFrameworkIsAnEvaluationOfItsOwn(int sdkMajor)
    {
        using var fixture = DotnetWatchEvaluationFixture.Create(output, sdkMajor);

        // MSBuild builds the library once per casing of the framework, and String.StartsWith compares case-sensitively,
        // so only the NET10.0 build ends with the Release configuration.
        var library = fixture.Project("Library", """<PropertyGroup><Configuration Condition="$(TargetFramework.StartsWith('NET'))">Release</Configuration></PropertyGroup>""");
        var lower = fixture.Project("Lower", """<ItemGroup><ProjectReference Include="../Library/Library.csproj" SetTargetFramework="TargetFramework=net10.0" /></ItemGroup>""");
        var upper = fixture.Project("Upper", """<ItemGroup><ProjectReference Include="../Library/Library.csproj" SetTargetFramework="TargetFramework=NET10.0" /></ItemGroup>""");

        var graph = await fixture.EvaluateAsync(fixture.CreateRequest(Watcher, [lower, upper], workingDirectory: fixture.Path, sdkSelectionDirectory: fixture.Path));

        Assert.Equal(
            [("net10.0", "Debug"), ("NET10.0", "Release")],
            graph.Projects[library].Evaluations.Select(static evaluation => (evaluation.SelectedTargetFramework, evaluation.Properties["Configuration"])));
        Assert.Equal(
            [new(DotnetWatchBuildContextProblemKind.ConfigurationNotDebug, library, "Configuration")],
            DotnetWatchProjectGraph.FindBuildContextProblems(graph, upper, requireAnyCpuPlatform: false));
    }

    [Theory]
    [InlineData("", true, 10)]
    [InlineData("", true, 11)]
    [InlineData("profile.pubxml", false, 10)]
    [InlineData("profile.pubxml", false, 11)]
    public async Task TheWebSdkPublishProfileRemovalIsAllowedOnlyWithoutAProfile(string profile, bool allowed, int sdkMajor)
    {
        using var fixture = DotnetWatchEvaluationFixture.Create(output, sdkMajor);
        var library = fixture.Project("Library");
        var project = fixture.Project("App", $$"""
            <PropertyGroup><WebPublishProfileFile>{{profile}}</WebPublishProfileFile></PropertyGroup>
            <ItemGroup><ProjectReference Include="../Library/Library.csproj" GlobalPropertiesToRemove=";WebPublishProfileFile" /></ItemGroup>
            """);

        var graph = await fixture.EvaluateAsync(project, Watcher, "Debug");

        Assert.Equal([library], graph.Projects[project].References);
        Assert.Equal(allowed, graph.Projects[project].Issues.Count == 0);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(11)]
    public async Task CustomRunTargetsAreReportedWithoutRunningThem(int sdkMajor)
    {
        using var fixture = DotnetWatchEvaluationFixture.Create(output, sdkMajor);
        var marker = Path.Combine(fixture.Path, "target-ran");
        var hooked = fixture.Project("Hooked", $$"""
            <Target Name="CustomRunArguments" BeforeTargets="ComputeRunArguments">
              <WriteLinesToFile File="{{marker}}" Lines="executed" />
            </Target>
            """);
        var ordinary = fixture.Project("Ordinary");

        // A project target that replaces the SDK's validation-only _CheckRunCommandSupported (declared after the SDK's
        // targets, so it wins) can change the launch.
        var replaced = fixture.Write(Path.Combine("Replaced", "Replaced.csproj"), """
            <Project>
              <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <OutputType>Exe</OutputType>
              </PropertyGroup>
              <Import Project="Sdk.targets" Sdk="Microsoft.NET.Sdk" />
              <Target Name="_CheckRunCommandSupported" AfterTargets="ComputeRunArguments">
                <PropertyGroup><RunArguments>--changed</RunArguments></PropertyGroup>
              </Target>
            </Project>
            """);

        var graph = await fixture.EvaluateAsync(fixture.CreateRequest(Ordinary, [hooked, ordinary, replaced], workingDirectory: fixture.Path, sdkSelectionDirectory: fixture.Path));

        Assert.Equal([new(DotnetWatchProjectIssueKind.CustomRunTarget, "CustomRunArguments", hooked, 6, 3)], graph.Projects[hooked].Issues);
        Assert.Empty(graph.Projects[ordinary].Issues);
        Assert.Equal([new(DotnetWatchProjectIssueKind.CustomRunTarget, "_CheckRunCommandSupported", replaced, 8, 3)], graph.Projects[replaced].Issues);
        Assert.False(File.Exists(marker));
    }

    [Theory]
    [InlineData(10)]
    [InlineData(11)]
    public async Task TargetsThatChangeReferencesAreReportedWithoutRunningThem(int sdkMajor)
    {
        using var fixture = DotnetWatchEvaluationFixture.Create(output, sdkMajor);
        var marker = Path.Combine(fixture.Path, "target-ran");
        fixture.Project("Library");
        var adds = fixture.Project("Adds", $$"""
            <Target Name="AddGeneratedReference" BeforeTargets="PrepareForBuild">
              <WriteLinesToFile File="{{marker}}" Lines="executed" />
              <ItemGroup>
                <ProjectReference Include="../Library/Library.csproj" />
              </ItemGroup>
            </Target>
            """);

        // A task output counts as well, also in a file that the project imports, and so do an escaped item name and item
        // names with expressions, which MSBuild expands only when the task runs.
        var referenceTargets = fixture.Write(Path.Combine("Shared", "References.targets"), """
            <Project>
              <Target Name="CreateGeneratedReference" BeforeTargets="AssignProjectConfiguration">
                <CreateItem Include="$(MSBuildThisFileDirectory)../Library/Library.csproj">
                  <Output TaskParameter="Include" ItemName="ProjectReference" />
                  <Output TaskParameter="Include" ItemName="Project%52eference" />
                  <Output TaskParameter="Include" ItemName="$(GeneratedItemType)" />
                  <Output TaskParameter="Include" ItemName="%(Generated.ItemType)" />
                  <Output TaskParameter="Include" ItemName="FileWrites" />
                </CreateItem>
              </Target>
            </Project>
            """);
        var outputs = fixture.Project("Outputs", """<Import Project="../Shared/References.targets" />""");

        // In the targets of NuGet packages, item names with expressions give each item an item type of its own (XliffTasks
        // has ItemName="%(Xlf.XlfOutputItem)") and do not count, but ProjectReference outputs do.
        var packageRoot = Path.Combine(fixture.Path, "packages") + Path.DirectorySeparatorChar;
        var packageTargets = fixture.Write(Path.Combine("packages", "generated.tasks", "1.0.0", "build", "Generated.Tasks.targets"), """
            <Project>
              <Target Name="TranslateGeneratedFiles" BeforeTargets="PrepareForBuild">
                <CreateItem Include="@(Generated)">
                  <Output TaskParameter="Include" ItemName="%(Generated.ItemType)" />
                </CreateItem>
              </Target>
              <Target Name="CreatePackageReference" BeforeTargets="AssignProjectConfiguration">
                <CreateItem Include="$(MSBuildProjectDirectory)/../Library/Library.csproj">
                  <Output TaskParameter="Include" ItemName="ProjectReference" />
                </CreateItem>
              </Target>
            </Project>
            """);
        var packaged = fixture.Project("Packaged", $"""
            <PropertyGroup><NuGetPackageRoot>{packageRoot}</NuGetPackageRoot></PropertyGroup>
            <Import Project="{packageTargets}" />
            """);

        // Updates that change the build context of existing references: their configuration, and, by removing
        // SetTargetFramework, their framework.
        var changes = fixture.Project("Changes", """
            <ItemGroup><ProjectReference Include="../Library/Library.csproj" /></ItemGroup>
            <Target Name="BuildReferencesInRelease" BeforeTargets="AssignProjectConfiguration">
              <ItemGroup>
                <ProjectReference>
                  <SetConfiguration>Configuration=Release</SetConfiguration>
                  <Private>false</Private>
                </ProjectReference>
                <ProjectReference RemoveMetadata="SetTargetFramework" />
              </ItemGroup>
            </Target>
            """);

        // Other metadata leaves the build context alone, and a removal only makes evaluation report more references.
        var harmless = fixture.Project("Harmless", """
            <ItemGroup><ProjectReference Include="../Library/Library.csproj" /></ItemGroup>
            <Target Name="KeepReferencesPrivate" BeforeTargets="AssignProjectConfiguration">
              <ItemGroup>
                <ProjectReference><Private>false</Private></ProjectReference>
                <ProjectReference Remove="@(ProjectReference)" Condition="'$(SkipReferences)' == 'true'" />
              </ItemGroup>
            </Target>
            """);

        // The SDK's own targets add and update references too (IncludeTransitiveProjectReferences,
        // IgnoreJavaScriptOutputAssembly), and the .NET installation is trusted.
        var ordinary = fixture.Project("Ordinary");

        var graph = await fixture.EvaluateAsync(fixture.CreateRequest(Ordinary, [adds, outputs, packaged, changes, harmless, ordinary], workingDirectory: fixture.Path, sdkSelectionDirectory: fixture.Path));

        Assert.Equal([new(DotnetWatchProjectIssueKind.TargetAddsReferences, "AddGeneratedReference", adds, 9, 5)], graph.Projects[adds].Issues);

        // The reference that the target adds is not in the graph, which is why the issue is reported.
        Assert.Empty(graph.Projects[adds].References);
        Assert.Equal(
            [
                new(DotnetWatchProjectIssueKind.TargetAddsReferences, "CreateGeneratedReference", referenceTargets, 4, 7),
                new(DotnetWatchProjectIssueKind.TargetAddsReferences, "CreateGeneratedReference", referenceTargets, 5, 7),
                new(DotnetWatchProjectIssueKind.TargetAddsReferences, "CreateGeneratedReference", referenceTargets, 6, 7),
                new(DotnetWatchProjectIssueKind.TargetAddsReferences, "CreateGeneratedReference", referenceTargets, 7, 7),
            ],
            graph.Projects[outputs].Issues);
        Assert.Equal([new(DotnetWatchProjectIssueKind.TargetAddsReferences, "CreatePackageReference", packageTargets, 9, 7)], graph.Projects[packaged].Issues);
        Assert.Equal(
            [
                new(DotnetWatchProjectIssueKind.ReferenceChangesGlobalProperties, "SetConfiguration", changes, 10, 7),
                new(DotnetWatchProjectIssueKind.ReferenceChangesGlobalProperties, "RemoveMetadata", changes, 13, 5),
            ],
            graph.Projects[changes].Issues);
        Assert.Empty(graph.Projects[harmless].Issues);
        Assert.Empty(graph.Projects[ordinary].Issues);
        Assert.False(File.Exists(marker));
    }

    [Theory]
    [InlineData(10)]
    [InlineData(11)]
    public async Task TheProjectScopeSelectsTheSdkWhereverTheBuildStarts(int sdkMajor)
    {
        using var fixture = DotnetWatchEvaluationFixture.Create(output, sdkMajor);
        var project = fixture.Project("App");
        var startup = Path.Combine(fixture.Path, "different-startup");
        DotnetWatchEvaluationFixture.PinSdk(startup, "99.0.100");
        var loadedBefore = LoadedMSBuildAssemblies();

        var projectScope = await fixture.EvaluateAsync(project);
        var otherStartup = await fixture.EvaluateAsync(project, workingDirectory: DotnetWatchProjectGraph.Normalize(startup));

        Assert.Equal(fixture.SdkDirectory, otherStartup.SdkDirectory);
        Assert.Equal(fixture.DotnetExecutablePath, otherStartup.DotnetExecutablePath);
        Assert.Equal(DotnetWatchProjectGraph.Normalize(startup), DotnetWatchProjectGraph.Normalize(otherStartup.Projects[project].Properties["MSBuildStartupDirectory"]));
        Assert.True(DotnetWatchProjectGraph.Compare(projectScope, otherStartup).IsEquivalent);

        // The AppHost never loads MSBuild: the adapter evaluates in its own process.
        Assert.Equal(loadedBefore, LoadedMSBuildAssemblies());

        static string[] LoadedMSBuildAssemblies() =>
            [.. AppDomain.CurrentDomain.GetAssemblies().Select(static assembly => assembly.GetName().Name!).Where(static name => name.StartsWith("Microsoft.Build", StringComparison.Ordinal)).Order(StringComparer.Ordinal)];
    }

    [Fact]
    public async Task TheTemporarySolutionFolderOfTheWatcherSelectsTheSdkOfItsScope()
    {
        // With several roots, the watcher builds a temporary solution in a private "dotnet-watch-<random>" folder of its
        // temporary directory, so that folder's global.json scope selects the SDK
        // (https://github.com/dotnet/dotnet/blob/d203efbcc95e6e682202de9bfe890a1bfd20a3f9/src/sdk/src/Dotnet.Watch/Watch/Utilities/TemporaryFileManager.cs#L44-L51,
        // the same in https://github.com/dotnet/dotnet/blob/13555f31c663b9fca05fc48a172e8be68c334d5c/src/sdk/src/Dotnet.Watch/Watch/Utilities/TemporaryFileManager.cs#L44-L51).
        using var fixture = DotnetWatchEvaluationFixture.Create(output, 10);
        var sdk11 = TestSdkLocator.Require(11);
        var project = fixture.Project("App");
        using var temporaryRoot = TemporaryWorkspace.Create(output);
        var solutionFolder = Directory.CreateDirectory(Path.Combine(temporaryRoot.Path, "dotnet-watch-" + Path.GetRandomFileName())).FullName;
        DotnetWatchEvaluationFixture.PinSdk(temporaryRoot.Path, sdk11.Version, sdk11.DotnetRoot);

        var projectScope = await fixture.EvaluateAsync(project, Watcher, "Debug");
        var solutionScope = await fixture.EvaluateAsync(fixture.CreateRequest(
            Watcher,
            [project],
            configuration: "Debug",
            workingDirectory: solutionFolder,
            sdkSelectionDirectory: solutionFolder));

        Assert.Equal(fixture.SdkDirectory, projectScope.SdkDirectory);
        Assert.Equal(DotnetWatchProjectGraph.Normalize(sdk11.SdkDirectory), solutionScope.SdkDirectory);
        Assert.Equal(sdk11.Version, solutionScope.SdkVersion);
        var comparison = DotnetWatchProjectGraph.Compare(projectScope, solutionScope);
        Assert.False(comparison.IsEquivalent);
        Assert.StartsWith("The SDK differs", comparison.Differences[0], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(11)]
    public async Task OutputsThatDependOnTheStartupDirectoryDiffer(int sdkMajor)
    {
        using var fixture = DotnetWatchEvaluationFixture.Create(output, sdkMajor);
        var project = fixture.Project("App", "<PropertyGroup><OutputPath>$(MSBuildStartupDirectory)/outputs/</OutputPath></PropertyGroup>");
        var startup = Directory.CreateDirectory(Path.Combine(fixture.Path, "different-startup")).FullName;

        var projectScope = await fixture.EvaluateAsync(project);
        var otherStartup = await fixture.EvaluateAsync(project, workingDirectory: startup);

        Assert.False(DotnetWatchProjectGraph.Compare(projectScope, otherStartup).IsEquivalent);
        Assert.NotEqual(projectScope.Projects[project].Outputs, otherStartup.Projects[project].Outputs);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(11)]
    public async Task EveryEvaluationReportsItsPropertiesAndIsCompared(int sdkMajor)
    {
        using var fixture = DotnetWatchEvaluationFixture.Create(output, sdkMajor);
        var library = fixture.Project(
            "Library",
            """
            <PropertyGroup Condition="'$(TargetFramework)' == 'net8.0'">
              <DefineConstants>$(DefineConstants);STARTED_IN_$([System.IO.Path]::GetFileName('$(MSBuildStartupDirectory)'))</DefineConstants>
            </PropertyGroup>
            """,
            targetFramework: "<TargetFrameworks>netstandard2.0;net8.0</TargetFrameworks>");
        var app = fixture.Project("App", """<ItemGroup><ProjectReference Include="../Library/Library.csproj" /></ItemGroup>""");
        var startup = Directory.CreateDirectory(Path.Combine(fixture.Path, "Elsewhere")).FullName;

        var projectScope = await fixture.EvaluateAsync(app);
        var otherStartup = await fixture.EvaluateAsync(app, workingDirectory: startup);

        // The outer build first, then each framework that the outer build lists.
        var evaluations = projectScope.Projects[library].Evaluations;
        Assert.Equal(["", "netstandard2.0", "net8.0"], evaluations.Select(static evaluation => evaluation.SelectedTargetFramework));
        Assert.Contains("STARTED_IN_App", evaluations[2].Properties["DefineConstants"], StringComparison.Ordinal);
        Assert.Equal(
            [$"The property 'DefineConstants' of '{library}' differs in its net8.0 evaluation."],
            DotnetWatchProjectGraph.Compare(projectScope, otherStartup).Differences);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(11)]
    public async Task AResponseFileBesideTheProjectIsReportedFromAnyWorkingDirectory(int sdkMajor)
    {
        using var fixture = DotnetWatchEvaluationFixture.Create(output, sdkMajor);
        var project = fixture.Project("App");
        var responseFile = fixture.Write(Path.Combine("App", "Directory.Build.rsp"), "-property:Configuration=Release");
        var sibling = Directory.CreateDirectory(Path.Combine(fixture.Path, "Sibling")).FullName;

        var graph = await fixture.EvaluateAsync(project, Watcher, "Debug", workingDirectory: sibling);

        Assert.Equal([new(DotnetWatchProjectIssueKind.ResponseFile, File: responseFile)], graph.Projects[project].Issues);
        Assert.Equal("Debug", graph.Projects[project].Properties["Configuration"]);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(11)]
    public async Task RemovedEnvironmentVariablesNeverReachEvaluation(int sdkMajor)
    {
        using var fixture = DotnetWatchEvaluationFixture.Create(output, sdkMajor);
        using var variable = new TestEnvironmentVariable("ASPIRE_DOTNET_WATCH_TEST_PRIVATE", "private");
        var project = fixture.Project("App", $"<PropertyGroup><RunArguments>$({variable.Name})</RunArguments></PropertyGroup>");
        var request = fixture.CreateRequest(Watcher, [project], "Debug");

        var inherited = await fixture.EvaluateAsync(request);
        var removed = await fixture.EvaluateAsync(request with { RemovedEnvironmentVariables = [.. request.RemovedEnvironmentVariables, variable.Name] });

        Assert.Equal("private", inherited.Projects[project].Properties["RunArguments"]);
        Assert.Equal("", removed.Projects[project].Properties["RunArguments"]);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(11)]
    public async Task PassedValuesWinOverRemovedEnvironmentVariables(int sdkMajor)
    {
        using var fixture = DotnetWatchEvaluationFixture.Create(output, sdkMajor);
        var project = fixture.Project("App", "<PropertyGroup><RunArguments>$(BuildFlavor)</RunArguments></PropertyGroup>");
        var request = fixture.CreateRequest(Watcher, [project], "Release", new Dictionary<string, string> { ["BuildFlavor"] = "passed" });

        // Removing a name drops only the value inherited from the caller, not the value that the request passes.
        var graph = await fixture.EvaluateAsync(request with { RemovedEnvironmentVariables = [.. request.RemovedEnvironmentVariables, "Configuration", "BuildFlavor"] });

        Assert.Equal("Release", graph.Projects[project].Properties["Configuration"]);
        Assert.Equal("passed", graph.Projects[project].Properties["RunArguments"]);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(11)]
    public async Task OutputsAreAnchoredAtTheProjectDirectoryWhateverTheSeparators(int sdkMajor)
    {
        using var fixture = DotnetWatchEvaluationFixture.Create(output, sdkMajor);
        var project = fixture.Project("App", """
            <PropertyGroup>
              <OutputPath>..\shared\bin\</OutputPath>
              <BaseIntermediateOutputPath>..\shared\obj\</BaseIntermediateOutputPath>
              <IntermediateOutputPath>..\shared\obj\custom\</IntermediateOutputPath>
              <MSBuildProjectExtensionsPath>..\shared\extensions\</MSBuildProjectExtensionsPath>
            </PropertyGroup>
            """);

        var graph = await fixture.EvaluateAsync(project, workingDirectory: Directory.CreateDirectory(Path.Combine(fixture.Path, "elsewhere")).FullName);

        Assert.Equal(
            new[]
            {
                Path.Combine(fixture.Path, "shared", "bin", "net10.0"),
                Path.Combine(fixture.Path, "shared", "obj"),
                Path.Combine(fixture.Path, "shared", "obj", "custom", "net10.0"),
                Path.Combine(fixture.Path, "shared", "extensions"),
                Path.Combine(fixture.Path, "shared", "bin", "net10.0", "App.dll"),
            }.Order(StringComparer.Ordinal),
            graph.Projects[project].Outputs.Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(10)]
    [InlineData(11)]
    public async Task SharedProjectsAndOverlappingOutputsShareBuilds(int sdkMajor)
    {
        using var fixture = DotnetWatchEvaluationFixture.Create(output, sdkMajor);
        var shared = fixture.Project("Shared");
        var left = fixture.Project("Left", """<ItemGroup><ProjectReference Include="../Shared/Shared.csproj" /></ItemGroup>""");
        var right = fixture.Project("Right", """<ItemGroup><ProjectReference Include="../Shared/Shared.csproj" /></ItemGroup>""");
        var independent = fixture.Project("Independent");
        var sharedOutput = fixture.Project("SharedOutput", """<PropertyGroup><OutputPath>../Left/bin/$(Configuration)/</OutputPath></PropertyGroup>""");

        var leftGraph = await fixture.EvaluateAsync(left);
        var rightGraph = await fixture.EvaluateAsync(right);
        var independentGraph = await fixture.EvaluateAsync(independent);
        var outputGraph = await fixture.EvaluateAsync(sharedOutput);

        Assert.True(DotnetWatchProjectGraph.SharesOutputs(leftGraph, rightGraph));
        Assert.Equal([shared], DotnetWatchProjectGraph.SharedProjects(leftGraph, rightGraph));
        Assert.True(DotnetWatchProjectGraph.SharesOutputs(leftGraph, outputGraph));
        Assert.Empty(DotnetWatchProjectGraph.SharedProjects(leftGraph, outputGraph));
        Assert.False(DotnetWatchProjectGraph.SharesOutputs(leftGraph, independentGraph));
    }

    [Theory]
    [InlineData(10)]
    [InlineData(11)]
    public async Task ProjectsEvaluateAtThePathThatTheBuildUsesAndAreIdentifiedByTheirPhysicalPath(int sdkMajor)
    {
        // MSBuild builds a project at the path that it is given. Through a symbolic link, the project gets the
        // Directory.Build.props and Directory.Build.rsp above the link, and its relative references resolve from there.
        using var fixture = DotnetWatchEvaluationFixture.Create(output, sdkMajor);
        var lexicalProps = fixture.Write("Lexical/Directory.Build.props", "<Project><PropertyGroup><LangVersion>preview</LangVersion></PropertyGroup></Project>");
        fixture.Write("Physical/Directory.Build.props", "<Project><PropertyGroup><LangVersion>latest</LangVersion></PropertyGroup></Project>");
        var lexicalResponseFile = fixture.Write("Lexical/Directory.Build.rsp", "-nologo");
        fixture.Write("Physical/Directory.Build.rsp", "-nologo");
        var library = fixture.Write("Physical/real/Library/Library.csproj", """
            <Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>
            """);
        var app = fixture.Write("Physical/real/App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework><OutputType>Exe</OutputType></PropertyGroup>
              <ItemGroup><ProjectReference Include="../Library/Library.csproj" /></ItemGroup>
            </Project>
            """);
        var link = Path.Combine(fixture.Path, "Lexical", "link");
        CreateDirectoryLinkOrSkip(link, Path.Combine(fixture.Path, "Physical", "real"));

        var graph = await fixture.EvaluateAsync(fixture.CreateRequest(
            Ordinary,
            [Path.Combine(link, "App", "App.csproj")],
            "Debug",
            workingDirectory: fixture.Path,
            sdkSelectionDirectory: fixture.Path));

        Assert.Equal([app], graph.Roots);
        Assert.Equal([app, library], graph.Projects.Keys);
        Assert.Equal([library], graph.Projects[app].References);
        foreach (var (project, directory) in new[] { (app, Path.Combine(link, "App")), (library, Path.Combine(link, "Library")) })
        {
            var node = graph.Projects[project];
            Assert.Equal("preview", node.Properties["LangVersion"]);
            Assert.Equal(directory, node.Properties["MSBuildProjectDirectory"]);
            Assert.Equal([lexicalProps], node.Imports.Where(static import => Path.GetFileName(import) == "Directory.Build.props"));
        }

        Assert.Equal([new(DotnetWatchProjectIssueKind.ResponseFile, File: lexicalResponseFile)], graph.Projects[app].Issues);
        Assert.Empty(graph.Projects[library].Issues);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(11)]
    public async Task FileBasedAppsEvaluateAtThePathThatTheBuildUses(int sdkMajor)
    {
        using var fixture = DotnetWatchEvaluationFixture.Create(output, sdkMajor);
        var lexicalProps = fixture.Write("Lexical/Directory.Build.props", "<Project><PropertyGroup><LangVersion>preview</LangVersion></PropertyGroup></Project>");
        fixture.Write("Physical/Directory.Build.props", "<Project><PropertyGroup><LangVersion>latest</LangVersion></PropertyGroup></Project>");
        var app = fixture.Write("Physical/real/app.cs", """
            Console.WriteLine("File-based app");
            """);
        var link = Path.Combine(fixture.Path, "Lexical", "link");
        CreateDirectoryLinkOrSkip(link, Path.Combine(fixture.Path, "Physical", "real"));

        var graph = await fixture.EvaluateAsync(Path.Combine(link, "app.cs"), Ordinary, "Debug");

        Assert.Equal([app], graph.Roots);
        var node = graph.Projects[app];
        Assert.Equal("preview", node.Properties["LangVersion"]);
        Assert.Equal(link, node.Properties["MSBuildProjectDirectory"]);
        Assert.Equal(app, node.Imports[0]);
        Assert.Equal([lexicalProps], node.Imports.Where(static import => Path.GetFileName(import) == "Directory.Build.props"));
        Assert.Empty(node.Issues);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(11)]
    public async Task AProjectThatTheGraphReachesThroughTwoPathsIsReported(int sdkMajor)
    {
        // MSBuild builds the project once per path, and both builds write the same outputs.
        using var fixture = DotnetWatchEvaluationFixture.Create(output, sdkMajor);
        var library = fixture.Write("Physical/Library/Library.csproj", """
            <Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>
            """);
        var link = Path.Combine(fixture.Path, "Lexical");
        CreateDirectoryLinkOrSkip(link, Path.Combine(fixture.Path, "Physical"));
        var app = fixture.Project("App", """
            <ItemGroup>
              <ProjectReference Include="../Physical/Library/Library.csproj" />
              <ProjectReference Include="../Lexical/Library/Library.csproj" />
            </ItemGroup>
            """);

        var graph = await fixture.EvaluateAsync(app, Ordinary, "Debug");

        Assert.Equal([app, library], graph.Projects.Keys);
        Assert.Equal([library], graph.Projects[app].References);
        Assert.Equal(
            [new(DotnetWatchProjectIssueKind.AliasedProject, Path.Combine(link, "Library", "Library.csproj"), library)],
            graph.Projects[library].Issues);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(11)]
    [SkipOnPlatform(TestPlatforms.Windows | TestPlatforms.OSX, "The file system ignores case.")]
    public async Task ProjectsWhosePathsDifferOnlyInCaseAreBothReported(int sdkMajor)
    {
        // Two files on a case-sensitive file system, but one project to MSBuild, which compares project paths without case.
        using var fixture = DotnetWatchEvaluationFixture.Create(output, sdkMajor);
        var library = fixture.Project("Library");
        var lowerCaseLibrary = fixture.Write("library/Library.csproj", File.ReadAllText(library));
        var other = fixture.Project("Other", """<ItemGroup><ProjectReference Include="../library/Library.csproj" /></ItemGroup>""");
        var app = fixture.Project("App", """
            <ItemGroup>
              <ProjectReference Include="../Library/Library.csproj" />
              <ProjectReference Include="../Other/Other.csproj" />
            </ItemGroup>
            """);

        var graph = await fixture.EvaluateAsync(app, Ordinary, "Debug");

        Assert.Equal([library, other], graph.Projects[app].References);
        Assert.Equal([lowerCaseLibrary], graph.Projects[other].References);
        Assert.Empty(graph.Projects[library].Issues);
        Assert.Single(graph.Projects[library].Evaluations);
        Assert.Equal([new(DotnetWatchProjectIssueKind.AliasedProject, lowerCaseLibrary, library)], graph.Projects[lowerCaseLibrary].Issues);
        Assert.Empty(graph.Projects[lowerCaseLibrary].Evaluations);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(11)]
    public async Task OutputsOfALinkedProjectFileAreInTheDirectoryOfTheLink(int sdkMajor)
    {
        // MSBuild resolves relative outputs against the directory of the path that it builds a project at, and the
        // physical project is in another directory when the project file itself is a symbolic link.
        using var fixture = DotnetWatchEvaluationFixture.Create(output, sdkMajor);
        var project = fixture.Write("Shared/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework><OutputType>Exe</OutputType></PropertyGroup></Project>
            """);
        var link = Path.Combine(Directory.CreateDirectory(Path.Combine(fixture.Path, "App")).FullName, "App.csproj");
        CreateFileLinkOrSkip(link, project);

        var graph = await fixture.EvaluateAsync(link, Ordinary, "Debug");

        Assert.Equal([project], graph.Roots);
        Assert.Equal(
            new[]
            {
                Path.Combine(fixture.Path, "App", "bin", "Debug", "net10.0"),
                Path.Combine(fixture.Path, "App", "bin", "Debug", "net10.0", "App.dll"),
                Path.Combine(fixture.Path, "App", "obj"),
                Path.Combine(fixture.Path, "App", "obj", "Debug", "net10.0"),
            }.Order(StringComparer.Ordinal),
            graph.Projects[project].Outputs.Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("MSBuildSDKsPath", 10)]
    [InlineData("MSBuildSDKsPath", 11)]
    [InlineData("MSBuildExtensionsPath", 10)]
    [InlineData("MSBuildExtensionsPath", 11)]
    [InlineData("DOTNET_MSBUILD_SDK_RESOLVER_SDKS_DIR", 10)]
    [InlineData("DOTNET_MSBUILD_SDK_RESOLVER_SDKS_DIR", 11)]
    public async Task VariablesThatPointMSBuildAtAnotherSdkAreReported(string name, int sdkMajor)
    {
        using var fixture = DotnetWatchEvaluationFixture.Create(output, sdkMajor);
        var project = fixture.Project("App");
        var foreign = Directory.CreateDirectory(Path.Combine(fixture.Path, "foreign-sdk")).FullName;

        var exception = await Assert.ThrowsAsync<DotnetWatchEvaluationException>(() =>
            fixture.EvaluateAsync(project, Watcher, "Debug", new Dictionary<string, string> { [name] = foreign }));

        Assert.Equal(DotnetWatchEvaluationFailureKind.UnsupportedBuildEnvironment, exception.Kind);
        Assert.Equal(name, exception.Location);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(11)]
    public async Task ReferencesDoNotInheritTheTargetFrameworkAndMultiTargetedOnesEvaluateEveryFramework(int sdkMajor)
    {
        using var fixture = DotnetWatchEvaluationFixture.Create(output, sdkMajor);
        var single = fixture.Project("Single", targetFramework: "<TargetFramework>netstandard2.0</TargetFramework>");
        var multi = fixture.Project("Multi", targetFramework: "<TargetFrameworks>netstandard2.0;net8.0</TargetFrameworks>");
        var app = fixture.Project("App", """
            <ItemGroup>
              <ProjectReference Include="../Single/Single.csproj" />
              <ProjectReference Include="../Multi/Multi.csproj" />
            </ItemGroup>
            """);

        var graph = await fixture.EvaluateAsync(app, Ordinary, "Debug", targetFramework: "net10.0");

        Assert.Equal(["net10.0"], graph.Projects[app].TargetFrameworks);
        Assert.Equal(["netstandard2.0"], graph.Projects[single].TargetFrameworks);
        Assert.Equal(["netstandard2.0", "net8.0"], graph.Projects[multi].TargetFrameworks);
        Assert.Contains(DotnetWatchEvaluationFixture.InProjectDirectory(single, "bin/Debug/netstandard2.0"), graph.Projects[single].Outputs);
        Assert.Contains(DotnetWatchEvaluationFixture.InProjectDirectory(multi, "bin/Debug/netstandard2.0"), graph.Projects[multi].Outputs);
        Assert.Contains(DotnetWatchEvaluationFixture.InProjectDirectory(multi, "bin/Debug/net8.0"), graph.Projects[multi].Outputs);
        Assert.Empty(graph.Projects.Values.SelectMany(static node => node.Issues));
    }

    [Theory]
    [InlineData(10)]
    [InlineData(11)]
    public async Task PassedRuntimeIdentifiersFlowToReferencesThatAreNotRidAgnostic(int sdkMajor)
    {
        // Aspire's build passes a build property as an environment variable and a global property. The common targets
        // keep a global RuntimeIdentifier for a reference that is not RID-agnostic, which the environment's value makes
        // every SDK-style project unless it says otherwise, so it overrides the reference's own value.
        using var fixture = DotnetWatchEvaluationFixture.Create(output, sdkMajor);
        var plain = fixture.Project("Plain", "<PropertyGroup><OutputType>Library</OutputType></PropertyGroup>");
        var own = fixture.Project("Own", "<PropertyGroup><OutputType>Library</OutputType><RuntimeIdentifier>win-x64</RuntimeIdentifier></PropertyGroup>");
        var agnostic = fixture.Project("Agnostic", "<PropertyGroup><OutputType>Library</OutputType><IsRidAgnostic>true</IsRidAgnostic><RuntimeIdentifier>win-x64</RuntimeIdentifier></PropertyGroup>");
        var app = fixture.Project("App", """
            <ItemGroup>
              <ProjectReference Include="../Plain/Plain.csproj" />
              <ProjectReference Include="../Own/Own.csproj" />
              <ProjectReference Include="../Agnostic/Agnostic.csproj" />
            </ItemGroup>
            """);
        var properties = new Dictionary<string, string> { ["RuntimeIdentifier"] = "linux-arm64" };

        var ordinary = await fixture.EvaluateAsync(app, Ordinary, "Debug", properties);

        foreach (var (project, runtimeIdentifier) in new[] { (app, "linux-arm64"), (plain, "linux-arm64"), (own, "linux-arm64"), (agnostic, "win-x64") })
        {
            Assert.Equal(runtimeIdentifier, ordinary.Projects[project].Properties["RuntimeIdentifier"]);
            Assert.Contains(DotnetWatchEvaluationFixture.InProjectDirectory(project, $"bin/Debug/net10.0/{runtimeIdentifier}"), ordinary.Projects[project].Outputs);
        }

        Assert.Empty(ordinary.Projects.Values.SelectMany(static node => node.Issues));
    }

    [Theory]
    [InlineData(10)]
    [InlineData(11)]
    public async Task ARootThatAnotherRootReferencesIsAlsoEvaluatedWithoutAPassedTargetFramework(int sdkMajor)
    {
        // A passed TargetFramework is a global property of every root, which references do not inherit: Aspire's build of
        // both roots builds Service once with it and once, as App's reference, with its own framework, whose conditional
        // reference only that build has.
        using var fixture = DotnetWatchEvaluationFixture.Create(output, sdkMajor);
        var conditional = fixture.Project("Conditional", targetFramework: "<TargetFramework>net8.0</TargetFramework>");
        var service = fixture.Project(
            "Service",
            """<ItemGroup><ProjectReference Include="../Conditional/Conditional.csproj" Condition="'$(TargetFramework)' == 'net8.0'" /></ItemGroup>""",
            targetFramework: "<TargetFramework>net8.0</TargetFramework>");
        var app = fixture.Project("App", """<ItemGroup><ProjectReference Include="../Service/Service.csproj" /></ItemGroup>""");

        var graph = await fixture.EvaluateAsync(fixture.CreateRequest(
            Ordinary,
            [app, service],
            "Debug",
            new Dictionary<string, string> { ["TargetFramework"] = "net10.0" },
            workingDirectory: fixture.Path,
            sdkSelectionDirectory: fixture.Path));

        var node = graph.Projects[service];
        Assert.Equal(["net10.0", ""], node.Evaluations.Select(static evaluation => evaluation.SelectedTargetFramework));
        Assert.Equal(["net10.0", "net8.0"], node.TargetFrameworks);
        Assert.Equal([conditional], node.References);
        Assert.Contains(DotnetWatchEvaluationFixture.InProjectDirectory(service, "bin/Debug/net10.0"), node.Outputs);
        Assert.Contains(DotnetWatchEvaluationFixture.InProjectDirectory(service, "bin/Debug/net8.0"), node.Outputs);
        Assert.Equal([app, service, conditional], DotnetWatchProjectGraph.GetClosure(graph, app));
        Assert.Empty(graph.Projects.Values.SelectMany(static node => node.Issues));
    }

    [Theory]
    [InlineData(10)]
    [InlineData(11)]
    public async Task ARootThatARidAgnosticReferenceReachesIsAlsoEvaluatedWithoutThePassedRuntimeIdentifier(int sdkMajor)
    {
        // A root has a passed RuntimeIdentifier as a global property, which a RID-agnostic reference does not get and so
        // cannot pass on: Aspire's build of both roots builds Service once with the passed value and once, through
        // Agnostic, with its own.
        using var fixture = DotnetWatchEvaluationFixture.Create(output, sdkMajor);
        var service = fixture.Project("Service", "<PropertyGroup><RuntimeIdentifier>win-x64</RuntimeIdentifier></PropertyGroup>");
        var agnostic = fixture.Project("Agnostic", """
            <PropertyGroup><OutputType>Library</OutputType><IsRidAgnostic>true</IsRidAgnostic></PropertyGroup>
            <ItemGroup><ProjectReference Include="../Service/Service.csproj" /></ItemGroup>
            """);
        var app = fixture.Project("App", """<ItemGroup><ProjectReference Include="../Agnostic/Agnostic.csproj" /></ItemGroup>""");

        var graph = await fixture.EvaluateAsync(fixture.CreateRequest(
            Ordinary,
            [app, service],
            "Debug",
            new Dictionary<string, string> { ["RuntimeIdentifier"] = "linux-arm64" },
            workingDirectory: fixture.Path,
            sdkSelectionDirectory: fixture.Path));

        var node = graph.Projects[service];
        Assert.Equal([true, false], node.Evaluations.Select(static evaluation => evaluation.HasRuntimeGlobalProperties));
        Assert.Equal(["linux-arm64", "win-x64"], node.Evaluations.Select(static evaluation => evaluation.Properties["RuntimeIdentifier"]));
        Assert.Contains(DotnetWatchEvaluationFixture.InProjectDirectory(service, "bin/Debug/net10.0/linux-arm64"), node.Outputs);
        Assert.Contains(DotnetWatchEvaluationFixture.InProjectDirectory(service, "bin/Debug/net10.0/win-x64"), node.Outputs);
        Assert.Equal([agnostic], graph.Projects[app].References);
        Assert.Empty(graph.Projects.Values.SelectMany(static node => node.Issues));
    }

    [Theory]
    [InlineData(10)]
    [InlineData(11)]
    public async Task AMultiTargetedRootWithoutASelectedFrameworkIsReported(int sdkMajor)
    {
        using var fixture = DotnetWatchEvaluationFixture.Create(output, sdkMajor);
        var project = fixture.Project("Multi", targetFramework: "<TargetFrameworks>net8.0;net10.0</TargetFrameworks>");

        var unselected = await fixture.EvaluateAsync(project, Watcher, "Debug");
        var selected = await fixture.EvaluateAsync(project, Watcher, "Debug", targetFramework: "net10.0");

        Assert.Equal([new(DotnetWatchProjectIssueKind.MultiTargetedRoot, File: project)], unselected.Projects[project].Issues);
        Assert.Equal(["net8.0", "net10.0"], unselected.Projects[project].TargetFrameworks);
        Assert.Empty(selected.Projects[project].Issues);
        Assert.Equal(["net10.0"], selected.Projects[project].TargetFrameworks);
        Assert.Equal("net10.0", selected.Projects[project].Properties["TargetFramework"]);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(11)]
    public async Task AddMsTestProjectsEvaluateWithTheConfigurationAndFrameworkThatTheyLaunchWith(int sdkMajor)
    {
        using var fixture = DotnetWatchEvaluationFixture.Create(output, sdkMajor);
        var single = fixture.Project("Single", targetFramework: "<TargetFramework>netstandard2.0</TargetFramework>");
        var multi = fixture.Project("Multi", targetFramework: "<TargetFrameworks>netstandard2.0;net8.0</TargetFrameworks>");
        var tests = fixture.Project("Tests", """
            <ItemGroup>
              <ProjectReference Include="../Single/Single.csproj" />
              <ProjectReference Include="../Multi/Multi.csproj" />
            </ItemGroup>
            """, targetFramework: "<TargetFrameworks>net8.0;net10.0</TargetFrameworks>");
        using var builder = TestDistributedApplicationBuilder.Create(options => options.ProjectDirectory = fixture.Path, output);
        var resource = builder.AddMsTest("tests", tests, new MsTestOptions { Configuration = "Release", TargetFramework = "net10.0" });
        var annotation = Assert.Single(resource.Resource.Annotations.OfType<MsTestProjectAnnotation>());

        var graph = await fixture.EvaluateAsync(fixture.CreateRequest(
            Ordinary,
            [annotation.ProjectPath],
            annotation.Configuration,
            targetFramework: annotation.TargetFramework));

        Assert.Equal([tests], graph.Roots);
        Assert.Equal(["net10.0"], graph.Projects[tests].TargetFrameworks);
        Assert.Equal(["netstandard2.0"], graph.Projects[single].TargetFrameworks);
        Assert.Equal(["netstandard2.0", "net8.0"], graph.Projects[multi].TargetFrameworks);

        // The .NET CLI evaluates each project as `dotnet run --configuration Release --framework net10.0` builds it: the
        // test project with that framework, and each reference with its own (net8.0 is Multi's nearest framework).
        string[] outputNames = ["OutputPath", "IntermediateOutputPath", "TargetPath"];
        foreach (var (project, targetFramework) in new[] { (tests, "net10.0"), (single, null), (multi, "net8.0") })
        {
            var expected = await fixture.QueryPropertiesAsync(project, [.. outputNames, "Configuration"], "Release", targetFramework);
            Assert.Equal("Release", graph.Projects[project].Properties["Configuration"]);
            foreach (var name in outputNames)
            {
                Assert.Contains(DotnetWatchEvaluationFixture.InProjectDirectory(project, expected[name]), graph.Projects[project].Outputs);
            }
        }
    }

    [Theory]
    [InlineData(10, "Release", "Debug")]
    [InlineData(11, "Release", "Release")]
    [InlineData(11, " ", "Debug")]
    public async Task ABuildThatPassesNoConfigurationTakesAnInheritedOneAsItsSdkDoes(int sdkMajor, string inheritedConfiguration, string expectedConfiguration)
    {
        using var fixture = DotnetWatchEvaluationFixture.Create(output, sdkMajor);
        var library = fixture.Project("Library", "<PropertyGroup><Configuration>Debug</Configuration></PropertyGroup>");
        var tests = fixture.Project("Tests", """
            <PropertyGroup><Configuration>Debug</Configuration></PropertyGroup>
            <ItemGroup><ProjectReference Include="../Library/Library.csproj" /></ItemGroup>
            """);
        using var builder = TestDistributedApplicationBuilder.Create(options => options.ProjectDirectory = fixture.Path, output);
        var annotation = Assert.Single(builder.AddMsTest("tests", tests).Resource.Annotations.OfType<MsTestProjectAnnotation>());

        // An evaluator of its own models the variable, which other tests' evaluations and builds must not inherit.
        var inherited = new Dictionary<string, string> { ["Configuration"] = inheritedConfiguration };
        var evaluator = new DotnetWatchProjectEvaluator(fixture.Evaluator.WatchHostDirectory)
        {
            InheritedEnvironment = new Hashtable(Environment.GetEnvironmentVariables()) { ["Configuration"] = inheritedConfiguration },
        };

        var graph = await evaluator.EvaluateAsync(fixture.CreateRequest(Ordinary, [annotation.ProjectPath], annotation.Configuration), TestContext.Current.CancellationToken);

        // On SDK 11, `dotnet run` without --configuration passes an inherited configuration that isn't empty or white space
        // as a global property, which neither the project's own assignment nor its reference's can change; on SDK 10 the
        // assignments override it. The evaluation follows the .NET CLI either way.
        var expected = await fixture.QueryPropertiesAsync(tests, ["Configuration", "OutputPath"], environment: inherited);
        Assert.Equal(expectedConfiguration, expected["Configuration"]);
        Assert.Equal(expectedConfiguration, graph.Projects[tests].Properties["Configuration"]);
        Assert.Contains(DotnetWatchEvaluationFixture.InProjectDirectory(tests, expected["OutputPath"]), graph.Projects[tests].Outputs);
        Assert.Equal(expectedConfiguration, graph.Projects[library].Properties["Configuration"]);

        // A configuration that the build passes wins over the inherited one.
        var passed = await evaluator.EvaluateAsync(fixture.CreateRequest(Ordinary, [tests], "Debug"), TestContext.Current.CancellationToken);

        Assert.Equal("Debug", passed.Projects[tests].Properties["Configuration"]);
        Assert.Equal("Debug", passed.Projects[library].Properties["Configuration"]);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(11)]
    public async Task ProjectsThatUseAnMSBuildSdkFromNuGetEvaluate(int sdkMajor)
    {
        // The NuGet SDK resolver restores an MSBuild SDK that the global packages folder lacks from the configured feeds,
        // then resolves it from that folder. The test builds the SDK package into a folder feed and gives the evaluation a
        // global packages folder of its own (NuGet.config's globalPackagesFolder; NUGET_PACKAGES would take precedence, so
        // the evaluation doesn't inherit it). It therefore needs no network access and no packages that other projects
        // restored: CI test jobs restore only this test project's packages.
        const string SdkId = "Aspire.Tests.MSBuildSdk";
        const string SdkVersion = "1.0.0";
        using var fixture = DotnetWatchEvaluationFixture.Create(output, sdkMajor);
        var feed = Directory.CreateDirectory(Path.Combine(fixture.Path, "feed")).FullName;
        var packages = Path.Combine(fixture.Path, "packages");
        CreateMSBuildSdkPackage(feed, SdkId, SdkVersion);
        fixture.Write("NuGet.config", $"""
            <?xml version="1.0" encoding="utf-8"?>
            <configuration>
              <config>
                <add key="globalPackagesFolder" value="{packages}" />
              </config>
              <packageSources>
                <clear />
                <add key="local" value="{feed}" />
              </packageSources>
            </configuration>
            """);
        var project = fixture.Project("UsesNuGetSdk", sdk: $"{SdkId}/{SdkVersion}");
        var request = fixture.CreateRequest(Watcher, [project], "Debug") with
        {
            RemovedEnvironmentVariables = [.. DotnetWatchEvaluationFixture.RemovedEnvironmentVariables, "NUGET_PACKAGES"],
        };
        // NuGet extracts the package into <global packages folder>/<lowercase id>/<lowercase version>/.
        var sdkDirectory = Path.Combine(packages, SdkId.ToLowerInvariant(), SdkVersion, "Sdk");

        var restored = await fixture.EvaluateAsync(request);

        Assert.Empty(restored.Projects[project].Issues);
        Assert.Equal(
            [Path.Combine(sdkDirectory, "Sdk.props"), Path.Combine(sdkDirectory, "Sdk.targets")],
            restored.Projects[project].Imports.Where(path => path.StartsWith(packages, StringComparison.Ordinal)));
        Assert.Contains(DotnetWatchEvaluationFixture.InProjectDirectory(project, "obj"), restored.Projects[project].Outputs);

        // Without the feed, the SDK resolves from the global packages folder.
        Directory.Delete(feed, recursive: true);

        var cached = await fixture.EvaluateAsync(request);

        Assert.Empty(cached.Projects[project].Issues);
        Assert.Equal(restored.Projects[project].Imports, cached.Projects[project].Imports);

        // The project was never restored, so no property names the global packages folder, but the SDK is a NuGet package
        // all the same: item names with expressions in its targets don't count as references. In the project they do.
        File.WriteAllText(Path.Combine(sdkDirectory, "Sdk.targets"), """
            <Project>
              <Import Project="Sdk.targets" Sdk="Microsoft.NET.Sdk" />
              <Target Name="TranslateGeneratedFiles" BeforeTargets="PrepareForBuild">
                <CreateItem Include="@(Generated)"><Output TaskParameter="Include" ItemName="%(Generated.ItemType)" /></CreateItem>
              </Target>
            </Project>
            """);

        var packaged = await fixture.EvaluateAsync(request);

        Assert.Empty(packaged.Projects[project].Issues);

        fixture.Project("UsesNuGetSdk", """
            <Target Name="TranslateOwnFiles" BeforeTargets="PrepareForBuild">
              <CreateItem Include="@(Generated)"><Output TaskParameter="Include" ItemName="%(Generated.ItemType)" /></CreateItem>
            </Target>
            """, sdk: $"{SdkId}/{SdkVersion}");

        var own = await fixture.EvaluateAsync(request);

        var issue = Assert.Single(own.Projects[project].Issues);
        Assert.Equal((DotnetWatchProjectIssueKind.TargetAddsReferences, "TranslateOwnFiles", project), (issue.Kind, issue.Name, issue.File));
    }

    [Theory]
    [InlineData(10, "true", "true", "", "")]
    [InlineData(11, "true", "true", "true", "Microsoft.NET.Sdk.BlazorWeb.HotReload")]
    public async Task WebProjectsReportTheirBrowserToolsSettings(int sdkMajor, string staticWebAssets, string jsModules, string hotReloadInDevFile, string browserToolsPrefix)
    {
        using var fixture = DotnetWatchEvaluationFixture.Create(output, sdkMajor);
        var web = fixture.Project("Web", sdk: "Microsoft.NET.Sdk.Web");
        var noStaticWebAssets = fixture.Project("NoStaticWebAssets", "<PropertyGroup><StaticWebAssetsEnabled>false</StaticWebAssetsEnabled></PropertyGroup>", sdk: "Microsoft.NET.Sdk.Web");

        var graph = await fixture.EvaluateAsync(fixture.CreateRequest(Watcher, [web, noStaticWebAssets], "Debug", workingDirectory: fixture.Path, sdkSelectionDirectory: fixture.Path));

        var properties = graph.Projects[web].Properties;
        Assert.Equal(
            [staticWebAssets, jsModules, hotReloadInDevFile, browserToolsPrefix],
            [properties["StaticWebAssetsEnabled"], properties["JSModulesEnabled"], properties["EnableHotReloadInRuntimeConfigDevFile"], properties["HotReloadBrowserToolsAssetPrefix"]]);
        Assert.Equal(["AspNetCore"], graph.Projects[web].Capabilities);
        Assert.Equal("false", graph.Projects[noStaticWebAssets].Properties["StaticWebAssetsEnabled"]);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(11)]
    public async Task FileBasedAppsEvaluateThroughTheCliAndKeepOnlyTheirOwnAdaptations(int sdkMajor)
    {
        using var fixture = DotnetWatchEvaluationFixture.Create(output, sdkMajor);
        var library = fixture.Project("Library", "<PropertyGroup><StartupHookSupport>false</StartupHookSupport></PropertyGroup>");
        var app = fixture.Write("app.cs", """
            #:project Library
            #:property Flavor=directive
            Console.WriteLine("File-based app");
            """);
        var properties = new Dictionary<string, string> { ["StartupHookSupport"] = "true", ["MetadataUpdaterSupport"] = "true" };

        var graph = await fixture.EvaluateAsync(app, Watcher, properties: properties);

        var node = graph.Projects[app];
        Assert.Equal([app, library], graph.Projects.Keys);
        Assert.Equal([library], node.References);
        Assert.Equal("true", node.Properties["FileBasedProgram"]);
        Assert.Equal("Debug", node.Properties["Configuration"]);
        Assert.Equal($"net{sdkMajor}.0", node.Properties["TargetFramework"]);
        Assert.Equal(app, node.Imports[0]);
        Assert.Empty(node.Issues);
        Assert.False(File.Exists(app + ".csproj"));

        // The library turns a prerequisite off, which matters only for the app that the runtime launches.
        Assert.Equal("false", graph.Projects[library].Properties["StartupHookSupport"]);
        Assert.Empty(DotnetWatchProjectGraph.FindBuildContextProblems(graph, app, requireAnyCpuPlatform: false));

        var expected = await fixture.QueryPropertiesAsync(app, ["Configuration", "TargetPath", "OutputPath", "IntermediateOutputPath", "RunCommand"], environment: properties);
        foreach (var (name, value) in expected)
        {
            Assert.Equal(value, node.Properties[name]);
        }
    }

    [Theory]
    [InlineData(10)]
    [InlineData(11)]
    public async Task AFileBasedAppThatChangesAnAdaptationFailsTheCheck(int sdkMajor)
    {
        using var fixture = DotnetWatchEvaluationFixture.Create(output, sdkMajor);
        var app = fixture.Write("app.cs", """
            #:property StartupHookSupport=false
            Console.WriteLine("File-based app");
            """);

        var graph = await fixture.EvaluateAsync(app, Watcher, properties: new Dictionary<string, string> { ["StartupHookSupport"] = "true", ["MetadataUpdaterSupport"] = "true" });

        Assert.Equal(
            [new(DotnetWatchBuildContextProblemKind.HotReloadPrerequisiteOff, app, "StartupHookSupport")],
            DotnetWatchProjectGraph.FindBuildContextProblems(graph, app, requireAnyCpuPlatform: false));
    }

    [Theory]
    [InlineData(10)]
    [InlineData(11)]
    public async Task AFileBasedAppThatEndsWithAnotherConfigurationFailsTheCheck(int sdkMajor)
    {
        // The .NET CLI passes a file-based app no configuration unless it is given one, so Directory.Build.props decides.
        using var fixture = DotnetWatchEvaluationFixture.Create(output, sdkMajor);
        fixture.Write("Directory.Build.props", "<Project><PropertyGroup><Configuration>Release</Configuration></PropertyGroup></Project>");
        var app = fixture.Write("app.cs", """
            Console.WriteLine("File-based app");
            """);

        var graph = await fixture.EvaluateAsync(app, Watcher, properties: new Dictionary<string, string> { ["StartupHookSupport"] = "true", ["MetadataUpdaterSupport"] = "true" });

        Assert.Equal("Release", graph.Projects[app].Properties["Configuration"]);
        Assert.Equal(
            [new(DotnetWatchBuildContextProblemKind.ConfigurationNotDebug, app, "Configuration")],
            DotnetWatchProjectGraph.FindBuildContextProblems(graph, app, requireAnyCpuPlatform: false));
    }

    [Theory]
    [InlineData(10)]
    [InlineData(11)]
    public async Task AFileBasedAppReferenceWhoseSetTargetFrameworkAssignsMoreIsReported(int sdkMajor)
    {
        using var fixture = DotnetWatchEvaluationFixture.Create(output, sdkMajor);
        var library = fixture.Project("Library");

        // Directives cannot set reference metadata, but Directory.Build.* files can.
        fixture.Write("Directory.Build.props", """
            <Project>
              <ItemDefinitionGroup>
                <ProjectReference><SetTargetFramework>TargetFramework=net10.0;Flavor=Special</SetTargetFramework></ProjectReference>
              </ItemDefinitionGroup>
            </Project>
            """);
        var app = fixture.Write("app.cs", """
            #:project Library
            Console.WriteLine("File-based app");
            """);

        var graph = await fixture.EvaluateAsync(app, Watcher, "Debug", new Dictionary<string, string> { ["StartupHookSupport"] = "true", ["MetadataUpdaterSupport"] = "true" });

        Assert.Equal([new(DotnetWatchProjectIssueKind.ReferenceChangesGlobalProperties, "SetTargetFramework", app)], graph.Projects[app].Issues);
        Assert.Equal([library], graph.Projects[app].References);
        Assert.Equal(["net10.0"], graph.Projects[library].TargetFrameworks);
    }

    [Fact]
    public async Task FileBasedAppsEvaluateOnSdk10FeatureBandsBefore300()
    {
        // These bands keep the SDK's file-based app builder internal; the .NET CLI's property queries work on them.
        var sdk = TestSdkLocator.FindAll(10).FirstOrDefault(static sdk => GetFeatureBand(sdk.Version) < 300);
        Assert.SkipWhen(sdk is null, "No .NET SDK 10.0.1xx or 10.0.2xx is installed.");
        using var fixture = DotnetWatchEvaluationFixture.Create(output, sdk);
        var library = fixture.Project("Library");
        var app = fixture.Write("app.cs", """
            #:project Library
            Console.WriteLine("File-based app");
            """);

        var graph = await fixture.EvaluateAsync(app, Watcher, "Debug", new Dictionary<string, string> { ["StartupHookSupport"] = "true" });

        Assert.Equal(sdk.Version, graph.SdkVersion);
        Assert.Equal([library], graph.Projects[app].References);
        Assert.Empty(graph.Projects[app].Issues);

        static int GetFeatureBand(string version) => int.Parse(version.Split('.')[2].Split('-')[0], System.Globalization.CultureInfo.InvariantCulture);
    }

    [Fact]
    public async Task Sdk9IsUnsupportedForEvaluation()
    {
        var sdk = TestSdkLocator.FindAll(9) is [var newest, ..] ? newest : null;
        Assert.SkipWhen(sdk is null, "No .NET SDK 9 is installed.");
        using var fixture = DotnetWatchEvaluationFixture.Create(output, sdk);
        var project = fixture.Project("App", targetFramework: "<TargetFramework>net9.0</TargetFramework>");

        var exception = await Assert.ThrowsAsync<DotnetWatchEvaluationException>(() => fixture.EvaluateAsync(project));

        Assert.Equal(DotnetWatchEvaluationFailureKind.UnsupportedSdk, exception.Kind);
        Assert.Equal(sdk.Version, exception.Location);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(11)]
    public async Task ProblemsOfSingleProjectsAreIssuesOfTheirNodes(int sdkMajor)
    {
        using var fixture = DotnetWatchEvaluationFixture.Create(output, sdkMajor);
        var invalid = fixture.Write(Path.Combine("Invalid", "Invalid.csproj"), "<Project>\n  <PropertyGroup>\n</Project>");
        var cyclic = fixture.Project("First", """<ItemGroup><ProjectReference Include="../Second/Second.csproj" /></ItemGroup>""");
        var second = fixture.Project("Second", """<ItemGroup><ProjectReference Include="../First/First.csproj" /></ItemGroup>""");
        var app = fixture.Project("App", """
            <ItemGroup>
              <ProjectReference Include="../Invalid/Invalid.csproj" />
              <ProjectReference Include="../Missing/Missing.csproj" />
              <ProjectReference Include="../First/First.csproj" />
            </ItemGroup>
            """);
        var directiveError = fixture.Write(Path.Combine("FileApp", "app.cs"), "#:property MissingValue\nConsole.WriteLine();");
        var missingRoot = Path.Combine(fixture.Path, "Gone", "Gone.csproj");

        var graph = await fixture.EvaluateAsync(fixture.CreateRequest(Ordinary, [app, directiveError, missingRoot], "Debug", workingDirectory: fixture.Path, sdkSelectionDirectory: fixture.Path));

        Assert.Equal([invalid, cyclic], graph.Projects[app].References);
        Assert.Equal(
            [new(DotnetWatchProjectIssueKind.ReferenceNotFound, Path.Combine(fixture.Path, "Missing", "Missing.csproj"), app, 8, 3)],
            graph.Projects[app].Issues);
        var invalidIssue = Assert.Single(graph.Projects[invalid].Issues);
        Assert.Equal((DotnetWatchProjectIssueKind.EvaluationFailed, invalid, "MSB4025"), (invalidIssue.Kind, invalidIssue.File, invalidIssue.Code));
        Assert.Equal([new(DotnetWatchProjectIssueKind.ReferenceCycle, File: cyclic)], graph.Projects[cyclic].Issues);
        Assert.Equal([new(DotnetWatchProjectIssueKind.ReferenceCycle, File: second)], graph.Projects[second].Issues);
        Assert.Equal([new(DotnetWatchProjectIssueKind.EvaluationFailed, File: directiveError, Line: 1)], graph.Projects[directiveError].Issues);
        Assert.Equal([new(DotnetWatchProjectIssueKind.ProjectNotFound, File: missingRoot)], graph.Projects[missingRoot].Issues);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(11)]
    public async Task TheAdapterRejectsAnotherProtocolVersion(int sdkMajor)
    {
        using var fixture = DotnetWatchEvaluationFixture.Create(output, sdkMajor);
        var adapter = Path.Combine(fixture.Evaluator.WatchHostDirectory!, DotnetWatchProjectEvaluationProtocol.AssemblyFileName);
        var startInfo = new ProcessStartInfo(fixture.Sdk.DotnetExecutablePath)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in new[] { "exec", "--runtimeconfig", Path.Combine(fixture.Sdk.SdkDirectory, "MSBuild.runtimeconfig.json"), "--depsfile", Path.Combine(fixture.Sdk.SdkDirectory, "MSBuild.deps.json"), adapter })
        {
            startInfo.ArgumentList.Add(argument);
        }

        fixture.Sdk.ApplyTo(startInfo.Environment);
        using var process = Process.Start(startInfo)!;
        await process.StandardInput.WriteAsync(JsonSerializer.Serialize(new { Version = DotnetWatchProjectEvaluationProtocol.Version + 1 }));
        process.StandardInput.Close();
        var response = await process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);

        var exception = Assert.Throws<DotnetWatchEvaluationException>(() => DotnetWatchProjectEvaluator.ReadOutput(response.Split('\n'), process.ExitCode));
        Assert.Equal(DotnetWatchEvaluationFailureKind.ProtocolMismatch, exception.Kind);
        Assert.Equal(0, process.ExitCode);
    }

    [Fact]
    public async Task BuildPropertyNamesThatDifferOnlyInCaseAreReported()
    {
        var evaluator = new DotnetWatchProjectEvaluator(DotnetWatchToolResolver.GetWatchHostDirectory(typeof(DotnetWatchProjectGraphTests).Assembly));
        var root = Path.Combine(AppContext.BaseDirectory, "App.csproj");
        var request = new DotnetWatchEvaluationRequest
        {
            Context = Watcher,
            Roots = [root],
            WorkingDirectory = AppContext.BaseDirectory,
            SdkSelectionDirectory = AppContext.BaseDirectory,
            Properties = new Dictionary<string, string>(StringComparer.Ordinal) { ["BuildFlavor"] = "one", ["BUILDFLAVOR"] = "two" },
        };

        var passed = await Assert.ThrowsAsync<DotnetWatchEvaluationException>(() => evaluator.EvaluateAsync(request, TestContext.Current.CancellationToken));

        Assert.Equal(DotnetWatchEvaluationFailureKind.UnsupportedBuildEnvironment, passed.Kind);
        Assert.Contains("'BUILDFLAVOR', 'BuildFlavor'", passed.Message, StringComparison.Ordinal);

        if (!OperatingSystem.IsWindows())
        {
            // An inherited variable in another casing reaches the watcher's MSBuild next to the passed one.
            using var variable = new TestEnvironmentVariable("ASPIRE_TEST_BUILD_FLAVOR", "inherited");
            var inherited = await Assert.ThrowsAsync<DotnetWatchEvaluationException>(() => evaluator.EvaluateAsync(
                request with { Properties = new Dictionary<string, string> { [variable.Name.ToLowerInvariant()] = "passed" } },
                TestContext.Current.CancellationToken));

            Assert.Equal(DotnetWatchEvaluationFailureKind.UnsupportedBuildEnvironment, inherited.Kind);
            Assert.Contains($"'{variable.Name}'", inherited.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task CancellationIsReportedAsCancellation()
    {
        var evaluator = new DotnetWatchProjectEvaluator(DotnetWatchToolResolver.GetWatchHostDirectory(typeof(DotnetWatchProjectGraphTests).Assembly));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var request = new DotnetWatchEvaluationRequest
        {
            Context = Ordinary,
            Roots = [Path.Combine(AppContext.BaseDirectory, "App.csproj")],
            WorkingDirectory = AppContext.BaseDirectory,
            SdkSelectionDirectory = AppContext.BaseDirectory,
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => evaluator.EvaluateAsync(request, cancellation.Token));
    }

    [Fact]
    public async Task AnSdkThatWasRemovedAfterItWasSelectedIsSelectedAgain()
    {
        using var fixture = DotnetWatchEvaluationFixture.Create(output, 11);
        var project = fixture.Project("App");

        // Stands in for the dotnet executable that answers the SDK query: it prints the current answer. The adapter runs
        // with the real dotnet executable, which the answer names.
        var dotnetExecutable = OperatingSystem.IsWindows()
            ? fixture.Write("fake-dotnet/dotnet.cmd", """@type "%~dp0answer.json" """)
            : fixture.Write("fake-dotnet/dotnet", "#!/bin/sh\ncat \"$(dirname \"$0\")/answer.json\"\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(dotnetExecutable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var removedSdkDirectory = Path.Combine(fixture.Path, "removed", "sdk", "11.0.1");
        foreach (var file in new[] { "MSBuild.dll", "MSBuild.runtimeconfig.json", "MSBuild.deps.json", "Microsoft.Build.dll" })
        {
            fixture.Write(Path.Combine(removedSdkDirectory, file), "");
        }

        var request = fixture.CreateRequest(Ordinary, [project]) with { DotnetExecutablePath = dotnetExecutable };
        Answer(removedSdkDirectory);

        // The selected SDK's files exist, so it is kept, but they are empty and cannot run the adapter.
        var exception = await Assert.ThrowsAsync<DotnetWatchEvaluationException>(() => fixture.EvaluateAsync(request));
        Assert.Equal(DotnetWatchEvaluationFailureKind.AdapterFailed, exception.Kind);

        Directory.Delete(removedSdkDirectory, recursive: true);

        // Nothing else to select: the missing file is reported, and the answer is not trusted the next time either.
        exception = await Assert.ThrowsAsync<DotnetWatchEvaluationException>(() => fixture.EvaluateAsync(request));
        Assert.Equal(DotnetWatchEvaluationFailureKind.SdkResolutionFailed, exception.Kind);

        Answer(fixture.SdkDirectory);

        var graph = await fixture.EvaluateAsync(request);

        Assert.Equal([project], graph.Projects.Keys);

        void Answer(string sdkDirectory) => fixture.Write("fake-dotnet/answer.json", JsonSerializer.Serialize(new
        {
            Properties = new { MSBuildToolsPath = sdkDirectory, DOTNET_HOST_PATH = fixture.DotnetExecutablePath },
        }));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [SkipOnPlatform(TestPlatforms.Windows, "The stand-in for dotnet is a shell script.")]
    [UnsupportedOSPlatform("windows")]
    public async Task CanceledAndTimedOutEvaluationsStopTheirWholeProcessTree(bool cancel)
    {
        using var fixture = DotnetWatchEvaluationFixture.Create(output, 11);
        var project = fixture.Project("App");
        var childPidFile = Path.Combine(fixture.Path, "child.pid");

        // Stands in for dotnet (POSIX sh, for dash and macOS alike): it answers the SDK query with the real SDK and itself as
        // the dotnet executable and exits at once, as a real query can; then, started as the adapter, it reads the request
        // as the adapter does, starts a child process, and waits for it. printf, unlike dash's echo, keeps backslashes.
        var dotnetExecutable = fixture.Write("fake-dotnet/dotnet", $$$"""
            #!/bin/sh
            if [ "$1" = "msbuild" ]; then
              printf '%s\n' '{"Properties":{"MSBuildToolsPath":"{{{fixture.SdkDirectory}}}","DOTNET_HOST_PATH":"{{{Path.Combine(fixture.Path, "fake-dotnet", "dotnet")}}}"}}'
              exit 0
            fi
            cat > /dev/null
            sleep 600 &
            printf '%s\n' "$!" > '{{{childPidFile}}}'
            wait
            """);
        File.SetUnixFileMode(dotnetExecutable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var evaluator = new DotnetWatchProjectEvaluator(
            fixture.Evaluator.WatchHostDirectory,
            sdkQueryTimeout: TimeSpan.FromMinutes(1),
            // Long enough for the stand-in to start its child on a busy machine: the test needs the child's process ID.
            evaluationTimeout: cancel ? TimeSpan.FromMinutes(1) : TimeSpan.FromSeconds(15));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        var evaluation = evaluator.EvaluateAsync(fixture.CreateRequest(Ordinary, [project]) with { DotnetExecutablePath = dotnetExecutable }, cancellation.Token);
        var childPid = await WaitForChildAsync();
        if (cancel)
        {
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => evaluation);
        }
        else
        {
            var exception = await Assert.ThrowsAsync<DotnetWatchEvaluationException>(() => evaluation);
            Assert.Equal(DotnetWatchEvaluationFailureKind.TimedOut, exception.Kind);
        }

        var stopwatch = Stopwatch.StartNew();
        while (IsRunning(childPid))
        {
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(30), "The evaluation's child process is still running.");
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }

        async Task<int> WaitForChildAsync()
        {
            while (true)
            {
                if (File.Exists(childPidFile) && int.TryParse(await File.ReadAllTextAsync(childPidFile, TestContext.Current.CancellationToken), out var pid))
                {
                    return pid;
                }

                if (evaluation.IsCompleted)
                {
                    await evaluation;
                    Assert.Fail("The evaluation ended before the stand-in started its child process.");
                }

                await Task.Delay(50, TestContext.Current.CancellationToken);
            }
        }

        static bool IsRunning(int pid)
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                return !process.HasExited;
            }
            catch (ArgumentException)
            {
                return false;
            }
        }
    }

    // Creating symbolic links can need developer mode or elevation on Windows.
    private static void CreateDirectoryLinkOrSkip(string link, string target) =>
        CreateLinkOrSkip(() => Directory.CreateSymbolicLink(link, target));

    private static void CreateFileLinkOrSkip(string link, string target) =>
        CreateLinkOrSkip(() => File.CreateSymbolicLink(link, target));

    private static void CreateLinkOrSkip(Func<FileSystemInfo> create)
    {
        try
        {
            create();
        }
        catch (Exception ex) when (OperatingSystem.IsWindows() && ex is UnauthorizedAccessException or IOException)
        {
            Assert.Skip($"This test needs a symbolic link, which could not be created: {ex.Message}");
        }
    }

    // Writes <feed>/<id>.<version>.nupkg, an MSBuild SDK that wraps Microsoft.NET.Sdk. The NuGet SDK resolver resolves an
    // SDK reference with a version (https://learn.microsoft.com/visualstudio/msbuild/how-to-use-project-sdk) to the Sdk
    // folder of the package, from which MSBuild imports Sdk.props and Sdk.targets.
    private static void CreateMSBuildSdkPackage(string feed, string id, string version)
    {
        using var archive = ZipFile.Open(Path.Combine(feed, $"{id}.{version}.nupkg"), ZipArchiveMode.Create);
        Add($"{id}.nuspec", $$"""
            <?xml version="1.0" encoding="utf-8"?>
            <package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd">
              <metadata>
                <id>{{id}}</id>
                <version>{{version}}</version>
                <authors>Aspire</authors>
                <description>MSBuild SDK for project evaluation tests.</description>
                <packageTypes>
                  <packageType name="MSBuildSdk" />
                </packageTypes>
              </metadata>
            </package>
            """);
        Add("Sdk/Sdk.props", """<Project><Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" /></Project>""");
        Add("Sdk/Sdk.targets", """<Project><Import Project="Sdk.targets" Sdk="Microsoft.NET.Sdk" /></Project>""");

        void Add(string name, string content)
        {
            using var writer = new StreamWriter(archive.CreateEntry(name).Open());
            writer.Write(content);
        }
    }
}
