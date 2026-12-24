// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Runtime.Versioning;
using System.Text.Json;
using Aspire.Hosting.Dotnet.Watch;
using Aspire.Hosting.Utils;
using Aspire.Shared.DotnetWatch;

namespace Aspire.Hosting.Dotnet.Tests.Watch;

/// <summary>
/// Covers the evaluated-graph model and the evaluation protocol without a .NET SDK.
/// </summary>
public class DotnetWatchProjectGraphModelTests(ITestOutputHelper output)
{
    private static readonly string s_root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "model"));

    // HRESULT_FROM_WIN32(ERROR_PRIVILEGE_NOT_HELD), the HResult of the IOException that .NET throws for that error
    // (https://github.com/dotnet/runtime/blob/a268ae1458a33159602499e9490254383df152b8/src/libraries/Common/src/System/IO/Win32Marshal.cs#L66-L77).
    private const int ErrorPrivilegeNotHeld = unchecked((int)0x80070522);

    [Theory]
    [InlineData("output", "output/nested", true)]
    [InlineData("output", "output-neighbor", false)]
    [InlineData("output/left", "output/right", false)]
    [InlineData("output", "output", true)]
    public void SharesOutputsUsesDirectoryBoundaries(string firstOutput, string secondOutput, bool expected)
    {
        var left = Graph(Node("Left.csproj", outputs: [firstOutput]));
        var right = Graph(Node("Right.csproj", outputs: [secondOutput]));

        Assert.Equal(expected, DotnetWatchProjectGraph.SharesOutputs(left, right));
        Assert.Equal(expected, DotnetWatchProjectGraph.SharesOutputs(right, left));
        Assert.True(DotnetWatchProjectGraph.SharesOutputs(left, left));
    }

    [Fact]
    public void SharedProjectsAreTheProjectsOfBothGraphs()
    {
        var shared = Node("Shared.csproj", outputs: ["shared-output"]);
        var left = Graph(Node("Left.csproj", references: [shared.Path], outputs: ["left-output"]), shared);
        var right = Graph(Node("Right.csproj", references: [shared.Path], outputs: ["right-output"]), shared);

        Assert.Equal([shared.Path], DotnetWatchProjectGraph.SharedProjects(left, right));
        Assert.True(DotnetWatchProjectGraph.SharesOutputs(left, right));
    }

    [Fact]
    public void CompareReportsEveryKindOfDifferenceWithoutValues()
    {
        var library = Node("Library.csproj", outputs: ["library-output"]);
        var properties = new Dictionary<string, string>
        {
            ["Configuration"] = "Debug",
            ["DefineConstants"] = "SECRET_VALUE",
            ["MSBuildStartupDirectory"] = "/one",
        };
        var app = Node("App.csproj", references: [library.Path], outputs: ["app-output"]) with { Evaluations = [new() { Properties = properties }] };
        var expected = Graph(app, library);

        Assert.True(DotnetWatchProjectGraph.Compare(expected, expected with { Projects = new Dictionary<string, DotnetWatchProjectNode>(expected.Projects) }).IsEquivalent);
        Assert.True(DotnetWatchProjectGraph.Compare(expected, With(expected, app with { Evaluations = [new() { Properties = new Dictionary<string, string>(properties) { ["MSBuildStartupDirectory"] = "/two" } }] })).IsEquivalent);

        Assert.Equal(
            [$"The SDK differs: '{expected.SdkDirectory}' and '{Path.Combine(s_root, "other-sdk")}'."],
            DotnetWatchProjectGraph.Compare(expected, expected with { SdkDirectory = Path.Combine(s_root, "other-sdk") }).Differences);
        Assert.Equal(
            [$"The dotnet executable differs: '{expected.DotnetExecutablePath}' and '{Path.Combine(s_root, "other-dotnet")}'."],
            DotnetWatchProjectGraph.Compare(expected, expected with { DotnetExecutablePath = Path.Combine(s_root, "other-dotnet") }).Differences);
        Assert.Equal(
            [$"The property 'DefineConstants' of '{app.Path}' differs."],
            DotnetWatchProjectGraph.Compare(expected, With(expected, app with { Evaluations = [new() { Properties = new Dictionary<string, string>(properties) { ["DefineConstants"] = "OTHER_SECRET" } }] })).Differences);
        Assert.Equal(
            [$"The outputs of '{app.Path}' differ."],
            DotnetWatchProjectGraph.Compare(expected, With(expected, app with { Outputs = [Path.Combine(s_root, "elsewhere")] })).Differences);
        Assert.Equal(
            [$"The imports of '{app.Path}' differ."],
            DotnetWatchProjectGraph.Compare(expected, With(expected, app with { Imports = [Path.Combine(s_root, "new.props")] })).Differences);
        Assert.Equal(
            [$"The issues of '{app.Path}' differ."],
            DotnetWatchProjectGraph.Compare(expected, With(expected, app with { Issues = [new(DotnetWatchProjectIssueKind.NoOutputs)] })).Differences);
        Assert.Equal(
            [$"Only the first graph has the project '{library.Path}'.", $"The references of '{app.Path}' differ."],
            DotnetWatchProjectGraph.Compare(expected, Graph(app with { References = [] })).Differences.Order(StringComparer.Ordinal));

        // Each later evaluation, such as an inner build of a multi-targeted project, is compared in its build context.
        var inner = new DotnetWatchProjectEvaluation { SelectedTargetFramework = "net8.0", Properties = new Dictionary<string, string> { ["DefineConstants"] = "NET8_SECRET" } };
        var multiTargeted = Graph(app with { Evaluations = [.. app.Evaluations, inner] }, library);
        Assert.Equal(
            [$"The property 'DefineConstants' of '{app.Path}' differs in its net8.0 evaluation."],
            DotnetWatchProjectGraph.Compare(multiTargeted, With(multiTargeted, app with { Evaluations = [.. app.Evaluations, inner with { Properties = new Dictionary<string, string> { ["DefineConstants"] = "OTHER_SECRET" } }] })).Differences);
        Assert.Equal(
            [$"The evaluations of '{app.Path}' differ."],
            DotnetWatchProjectGraph.Compare(multiTargeted, With(multiTargeted, app with { Evaluations = [.. app.Evaluations, inner with { HasRuntimeGlobalProperties = true }] })).Differences);

        // MSBuild builds each casing of a selected framework separately, so another casing is another build context.
        Assert.Equal(
            [$"The evaluations of '{app.Path}' differ."],
            DotnetWatchProjectGraph.Compare(multiTargeted, With(multiTargeted, app with { Evaluations = [.. app.Evaluations, inner with { SelectedTargetFramework = "NET8.0" }] })).Differences);
    }

    [Fact]
    public void BuildContextProblemsComeFromTheClosureOfTheRootAndCheckThePrerequisitesOnTheRootOnly()
    {
        var unrelated = Node("Unrelated.csproj") with { Evaluations = [Evaluation(new() { ["Configuration"] = "Release" })] };

        // A project that could not be evaluated has no evaluations, and its issues say why.
        var failed = Node("Failed.csproj") with { Issues = [new(DotnetWatchProjectIssueKind.EvaluationFailed, File: "Failed.csproj")] };

        // Each problem is reported once, however many evaluations have it, and a reference needs no prerequisites.
        var library = Node("Library.csproj", references: [failed.Path]) with
        {
            Evaluations =
            [
                Evaluation(new() { ["Configuration"] = "Release", ["Platform"] = "x64", ["StartupHookSupport"] = "false" }),
                Evaluation(new() { ["Configuration"] = "Release", ["Platform"] = "x64" }, selectedTargetFramework: "net8.0"),
            ],
            Issues =
            [
                new(DotnetWatchProjectIssueKind.ReferenceChangesGlobalProperties, "SetConfiguration", "Library.csproj", 6, 5),
                new(DotnetWatchProjectIssueKind.TargetAddsReferences, "AddGeneratedReference", "Library.csproj", 9, 7),
                new(DotnetWatchProjectIssueKind.NoOutputs),
            ],
        };

        // The configuration must be Debug in that casing, because output folders keep it; the platform and the
        // prerequisites compare case-insensitively, as in MSBuild's conditions.
        var app = Node("app.cs", references: [library.Path]) with
        {
            Evaluations = [Evaluation(new() { ["Configuration"] = "debug", ["Platform"] = "anycpu", ["StartupHookSupport"] = "True", ["MetadataUpdaterSupport"] = "" })],
        };
        var graph = Graph([app.Path, unrelated.Path], app, library, failed, unrelated);

        Assert.Equal(
            [
                new(DotnetWatchBuildContextProblemKind.ConfigurationNotDebug, app.Path, "Configuration"),
                new(DotnetWatchBuildContextProblemKind.HotReloadPrerequisiteOff, app.Path, "MetadataUpdaterSupport"),
                new(DotnetWatchBuildContextProblemKind.ConfigurationNotDebug, library.Path, "Configuration"),
                new(DotnetWatchBuildContextProblemKind.ReferenceChangesGlobalProperties, library.Path, "SetConfiguration", "Library.csproj", 6, 5),
                new(DotnetWatchBuildContextProblemKind.TargetAddsReferences, library.Path, "AddGeneratedReference", "Library.csproj", 9, 7),
            ],
            DotnetWatchProjectGraph.FindBuildContextProblems(graph, app.Path, requireAnyCpuPlatform: false));
        Assert.Equal(
            [
                new(DotnetWatchBuildContextProblemKind.ConfigurationNotDebug, app.Path, "Configuration"),
                new(DotnetWatchBuildContextProblemKind.HotReloadPrerequisiteOff, app.Path, "MetadataUpdaterSupport"),
                new(DotnetWatchBuildContextProblemKind.ConfigurationNotDebug, library.Path, "Configuration"),
                new(DotnetWatchBuildContextProblemKind.PlatformNotAnyCpu, library.Path, "Platform"),
                new(DotnetWatchBuildContextProblemKind.ReferenceChangesGlobalProperties, library.Path, "SetConfiguration", "Library.csproj", 6, 5),
                new(DotnetWatchBuildContextProblemKind.TargetAddsReferences, library.Path, "AddGeneratedReference", "Library.csproj", 9, 7),
            ],
            DotnetWatchProjectGraph.FindBuildContextProblems(graph, app.Path, requireAnyCpuPlatform: true));
    }

    [Fact]
    public void NormalizeGraphNormalizesPathsAndReportsCycles()
    {
        var first = Path.Combine(s_root, "First", "First.csproj");
        var second = Path.Combine(s_root, "Second", "Second.csproj");
        var output = Output(
            new DotnetWatchEvaluatedProject
            {
                Path = first,
                References = [second, second.Replace(Path.DirectorySeparatorChar, '/')],
                Outputs = [Path.Combine(s_root, "First") + "/bin\\Debug/net10.0/", Path.Combine(s_root, "First", "obj") + Path.DirectorySeparatorChar],
                Evaluations = [new() { Properties = new Dictionary<string, string> { ["Configuration"] = "Debug" } }],
            },
            new DotnetWatchEvaluatedProject { Path = second, References = [first], Outputs = [Path.Combine(s_root, "Second") + "/../shared/"] });

        var graph = DotnetWatchProjectGraph.NormalizeGraph(output, [first], s_sdk);

        var firstNode = graph.Projects[first];
        Assert.Equal([second], firstNode.References);
        Assert.Equal([Path.Combine(s_root, "First", "bin", "Debug", "net10.0"), Path.Combine(s_root, "First", "obj")], firstNode.Outputs);
        Assert.Equal([Path.Combine(s_root, "shared")], graph.Projects[second].Outputs);
        Assert.Equal("Debug", firstNode.Properties["configuration"]);
        Assert.Equal([new(DotnetWatchProjectIssueKind.ReferenceCycle, File: first)], firstNode.Issues);
        Assert.Equal([new(DotnetWatchProjectIssueKind.ReferenceCycle, File: second)], graph.Projects[second].Issues);
    }

    [Fact]
    public void NormalizeGraphRejectsResponsesThatAreNotACompleteGraphOfTheRoots()
    {
        var app = Path.Combine(s_root, "App", "App.csproj");
        var missing = Path.Combine(s_root, "Missing", "Missing.csproj");

        AssertInvalid(Output(new DotnetWatchEvaluatedProject { Path = app, References = [missing] }), [app]);
        AssertInvalid(Output(new DotnetWatchEvaluatedProject { Path = app }), [missing]);
        AssertInvalid(Output(new DotnetWatchEvaluatedProject { Path = app }, new DotnetWatchEvaluatedProject { Path = app.Replace(Path.DirectorySeparatorChar, '/') }), [app]);
        AssertInvalid(Output(new DotnetWatchEvaluatedProject { Path = "App.csproj" }), [app]);
        AssertInvalid(Output(new DotnetWatchEvaluatedProject { Path = app, Outputs = ["bin/Debug/net10.0/"] }), [app]);
        AssertInvalid(Output(new DotnetWatchEvaluatedProject { Path = app }) with { Sdk = s_sdk with { Directory = Path.Combine(s_root, "other-sdk") } }, [app]);
        AssertInvalid(new DotnetWatchEvaluationOutput(DotnetWatchProjectEvaluationProtocol.Version, s_sdk, [], [], Error: null), [app]);

        // Compare matches evaluations by build context, so each context has at most one.
        AssertInvalid(Output(new DotnetWatchEvaluatedProject { Path = app, Evaluations = [new() { SelectedTargetFramework = "net8.0" }, new() { SelectedTargetFramework = "net8.0" }] }), [app]);
        AssertInvalid(Output(new DotnetWatchEvaluatedProject { Path = app, Evaluations = [null!] }), [app]);

        var tooMany = Enumerable.Range(0, DotnetWatchProjectEvaluationProtocol.MaxProjects + 1)
            .Select(index => new DotnetWatchEvaluatedProject { Path = Path.Combine(s_root, $"P{index}.csproj") })
            .ToArray();
        var exception = Assert.Throws<DotnetWatchEvaluationException>(() => DotnetWatchProjectGraph.NormalizeGraph(Output(tooMany), [tooMany[0].Path], s_sdk));
        Assert.Equal(DotnetWatchEvaluationFailureKind.LimitExceeded, exception.Kind);

        static void AssertInvalid(DotnetWatchEvaluationOutput output, IReadOnlyList<string> roots)
        {
            var exception = Assert.Throws<DotnetWatchEvaluationException>(() => DotnetWatchProjectGraph.NormalizeGraph(output, roots, s_sdk));
            Assert.Equal(DotnetWatchEvaluationFailureKind.InvalidResponse, exception.Kind);
        }
    }

    [Fact]
    public void NormalizeGraphResolvesImportsFromTheSharedTable()
    {
        var first = Path.Combine(s_root, "First", "First.csproj");
        var second = Path.Combine(s_root, "Second", "Second.csproj");
        var shared = Path.Combine(s_root, "sdk", "Sdk.props");
        string[] imports = [first, shared, second, Path.Combine(s_root, "sdk", ".", "Sdk.props")];
        var output = Output(
            imports,
            new DotnetWatchEvaluatedProject { Path = first, ImportIndices = [0, 1, 3] },
            new DotnetWatchEvaluatedProject { Path = second, ImportIndices = [2, 1] });

        var graph = DotnetWatchProjectGraph.NormalizeGraph(output, [first, second], s_sdk);

        // Two spellings of one file are one import.
        Assert.Equal([first, shared], graph.Projects[first].Imports);
        Assert.Equal([second, shared], graph.Projects[second].Imports);
    }

    [Fact]
    public void NormalizeGraphRejectsImportTablesThatAreInvalidOrTooLarge()
    {
        var app = Path.Combine(s_root, "App", "App.csproj");

        AssertFails(Output([app], new DotnetWatchEvaluatedProject { Path = app, ImportIndices = [1] }), DotnetWatchEvaluationFailureKind.InvalidResponse);
        AssertFails(Output([app], new DotnetWatchEvaluatedProject { Path = app, ImportIndices = [-1] }), DotnetWatchEvaluationFailureKind.InvalidResponse);
        AssertFails(Output(["App.csproj"], new DotnetWatchEvaluatedProject { Path = app, ImportIndices = [0] }), DotnetWatchEvaluationFailureKind.InvalidResponse);
        AssertFails(Output([""], new DotnetWatchEvaluatedProject { Path = app }), DotnetWatchEvaluationFailureKind.InvalidResponse);
        AssertFails(
            Output([.. Enumerable.Repeat(app, DotnetWatchProjectEvaluationProtocol.MaxImports + 1)], new DotnetWatchEvaluatedProject { Path = app }),
            DotnetWatchEvaluationFailureKind.LimitExceeded);

        static void AssertFails(DotnetWatchEvaluationOutput output, DotnetWatchEvaluationFailureKind kind)
        {
            var exception = Assert.Throws<DotnetWatchEvaluationException>(() => DotnetWatchProjectGraph.NormalizeGraph(output, [output.Projects![0].Path], s_sdk));
            Assert.Equal(kind, exception.Kind);
        }
    }

    [Fact]
    public void NormalizeResolvesSymbolicLinksAndFileSystemCasing()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        var physical = workspace.CreateDirectory("Physical").FullName;
        var project = Path.Combine(physical, "App.csproj");
        File.WriteAllText(project, "<Project />");
        var alias = Path.Combine(workspace.Path, "Alias");
        try
        {
            Directory.CreateSymbolicLink(alias, physical);
        }
        catch (Exception ex) when (OperatingSystem.IsWindows() && ex is UnauthorizedAccessException or IOException { HResult: ErrorPrivilegeNotHeld })
        {
            // Creating symbolic links can need developer mode or elevation on Windows; without them, .NET reports
            // ERROR_PRIVILEGE_NOT_HELD as an IOException. The casing check below still applies.
            alias = physical;
        }

        var normalized = DotnetWatchProjectGraph.Normalize(project);

        Assert.Equal(normalized, DotnetWatchProjectGraph.Normalize(Path.Combine(alias, "App.csproj")));
        Assert.Equal(normalized, DotnetWatchProjectGraph.Normalize(Path.Combine(alias, "App.csproj") + Path.DirectorySeparatorChar));
        if (OperatingSystem.IsMacOS() && workspace.Path.StartsWith("/var/", StringComparison.Ordinal))
        {
            // /var is a symbolic link to /private/var on macOS, where temporary folders live.
            Assert.StartsWith("/private/var/", normalized, StringComparison.Ordinal);
        }
        var otherCase = Path.Combine(physical, "APP.CSPROJ");
        if (File.Exists(otherCase))
        {
            Assert.Equal(normalized, DotnetWatchProjectGraph.Normalize(otherCase));
        }
    }

    [Fact]
    public void ContainsPathFoldsCaseWhereTheFileSystemDoesOrCannotTell()
    {
        var directory = Path.Combine(s_root, "Output");
        var otherCase = Path.Combine(s_root, "OUTPUT", "net10.0");

        Assert.True(DotnetWatchProjectGraph.ContainsPath(directory, Path.Combine(directory, "net10.0")));
        Assert.False(DotnetWatchProjectGraph.ContainsPath(directory, directory + "-neighbor"));

        // Neither path exists: on macOS their on-disk casing is unknown, so they may be one folder.
        Assert.Equal(OperatingSystem.IsWindows() || OperatingSystem.IsMacOS(), DotnetWatchProjectGraph.ContainsPath(directory, otherCase));
    }

    [Fact]
    public void AFileSystemRootContainsEveryPathOnItsVolume()
    {
        var root = Path.GetPathRoot(s_root)!;
        var nested = Path.Combine(root, "out", "App");

        Assert.True(DotnetWatchProjectGraph.ContainsPath(root, nested));
        Assert.True(DotnetWatchProjectGraph.ContainsPath(root, root));

        var rootOutput = Graph(Node("Root.csproj") with { Outputs = [root] });
        var nestedOutput = Graph(Node("Nested.csproj") with { Outputs = [nested] });
        Assert.True(DotnetWatchProjectGraph.SharesOutputs(rootOutput, nestedOutput));
        Assert.True(DotnetWatchProjectGraph.SharesOutputs(nestedOutput, rootOutput));
    }

    [Fact]
    public async Task RequestsAndResponsesAreAsciiJson()
    {
        // A response lists every import once; projects refer to them by position.
        var input = new DotnetWatchEvaluationInput(
            DotnetWatchProjectEvaluationProtocol.Version,
            new DotnetWatchEvaluationRequest
            {
                Context = DotnetWatchEvaluationContext.Watcher,
                Roots = ["/src/Café/Café.csproj"],
                WorkingDirectory = "/src/Café",
                SdkSelectionDirectory = "/src/Café",
                Configuration = "Debug",
                TargetFramework = "net10.0",
                Properties = new Dictionary<string, string> { ["Greeting"] = "héllo; wörld" },
                RemovedEnvironmentVariables = ["ASPIRE_PRIVATE"],
            },
            new("/dotnet/sdk/10.0.405", "/dotnet/dotnet", "10.0.405"));
        var output = new DotnetWatchEvaluationOutput(
            DotnetWatchProjectEvaluationProtocol.Version,
            input.Sdk,
            ["/src/Café/Café.csproj", "/dotnet/sdk/10.0.405/Sdks/Microsoft.NET.Sdk/Sdk/Sdk.props", "/src/Library/Library.csproj"],
            [
                new DotnetWatchEvaluatedProject
                {
                    Path = "/src/Café/Café.csproj",
                    Evaluations = [new() { SelectedTargetFramework = "net10.0", Properties = new Dictionary<string, string> { ["Configuration"] = "Debug" } }],
                    References = ["/src/Library/Library.csproj"],
                    ImportIndices = [0, 1],
                    Outputs = ["/src/Café/bin/Debug/net10.0/"],
                    TargetFrameworks = ["net10.0"],
                },
                new DotnetWatchEvaluatedProject { Path = "/src/Library/Library.csproj", ImportIndices = [2, 1] },
            ],
            Error: null);

        var request = DotnetWatchProjectEvaluator.WriteInput(input);
        var response = JsonSerializer.Serialize(output, DotnetWatchProjectEvaluationJsonContext.Default.DotnetWatchEvaluationOutput);

        // The console code page that redirected streams use on Windows cannot corrupt ASCII.
        Assert.All(request + response, static character => Assert.True(character < 128));
        await Verify($"[{request},{response}]", "json");
    }

    [Fact]
    public void RequestsBeyondTheLimitAreRejected()
    {
        var input = new DotnetWatchEvaluationInput(
            DotnetWatchProjectEvaluationProtocol.Version,
            new DotnetWatchEvaluationRequest
            {
                Context = DotnetWatchEvaluationContext.Ordinary,
                Roots = ["/src/App/App.csproj"],
                WorkingDirectory = "/src/App",
                SdkSelectionDirectory = "/src/App",
                Properties = new Dictionary<string, string> { ["Large"] = new('x', DotnetWatchProjectEvaluationProtocol.MaxRequestBytes) },
            },
            s_sdk);

        var exception = Assert.Throws<DotnetWatchEvaluationException>(() => DotnetWatchProjectEvaluator.WriteInput(input));

        Assert.Equal(DotnetWatchEvaluationFailureKind.LimitExceeded, exception.Kind);
    }

    // "CURRENT" stands for the current protocol version.
    [Theory]
    [InlineData("{\"Version\":0}", nameof(DotnetWatchEvaluationFailureKind.ProtocolMismatch))]
    [InlineData("{\"Version\":CURRENT,\"Error\":{\"Kind\":\"ProtocolMismatch\"}}", nameof(DotnetWatchEvaluationFailureKind.ProtocolMismatch))]
    [InlineData("{\"Version\":CURRENT,\"Error\":{\"Kind\":\"RequestTooLarge\"}}", nameof(DotnetWatchEvaluationFailureKind.LimitExceeded))]
    [InlineData("{\"Version\":CURRENT,\"Error\":{\"Kind\":\"ResponseTooLarge\"}}", nameof(DotnetWatchEvaluationFailureKind.LimitExceeded))]
    [InlineData("{\"Version\":CURRENT,\"Error\":{\"Kind\":\"TooManyProjects\"}}", nameof(DotnetWatchEvaluationFailureKind.LimitExceeded))]
    [InlineData("{\"Version\":CURRENT,\"Error\":{\"Kind\":\"TooManyImports\"}}", nameof(DotnetWatchEvaluationFailureKind.LimitExceeded))]
    [InlineData("{\"Version\":CURRENT,\"Error\":{\"Kind\":\"UnexpectedException\",\"ExceptionType\":\"System.IO.IOException\"}}", nameof(DotnetWatchEvaluationFailureKind.AdapterFailed))]
    [InlineData("{\"Version\":", nameof(DotnetWatchEvaluationFailureKind.InvalidResponse))]
    [InlineData("Unhandled exception.", nameof(DotnetWatchEvaluationFailureKind.AdapterFailed))]
    public void ResponsesThatAreErrorsOrOfAnotherVersionFail(string line, string kind)
    {
        var exception = Assert.Throws<DotnetWatchEvaluationException>(() => DotnetWatchProjectEvaluator.ReadOutput(["noise", WithCurrentVersion(line)], exitCode: 0));

        Assert.Equal(Enum.Parse<DotnetWatchEvaluationFailureKind>(kind), exception.Kind);
    }

    [Fact]
    public void AnUnexpectedAdapterFailureNamesOnlyTheExceptionType()
    {
        var exception = Assert.Throws<DotnetWatchEvaluationException>(() => DotnetWatchProjectEvaluator.ReadOutput(
            [WithCurrentVersion("{\"Version\":CURRENT,\"Error\":{\"Kind\":\"UnexpectedException\",\"ExceptionType\":\"System.IO.IOException\"}}")],
            exitCode: 0));

        Assert.Equal("The evaluation adapter failed with System.IO.IOException.", exception.Message);
    }

    [Fact]
    public void ResponsesBeyondTheLimitAreRejected()
    {
        var line = WithCurrentVersion("{\"Version\":CURRENT,\"Projects\":[],\"Padding\":\"") + new string('x', DotnetWatchProjectEvaluationProtocol.MaxResponseBytes) + "\"}";

        var exception = Assert.Throws<DotnetWatchEvaluationException>(() => DotnetWatchProjectEvaluator.ReadOutput([line], exitCode: 0));

        Assert.Equal(DotnetWatchEvaluationFailureKind.LimitExceeded, exception.Kind);
    }

    [Fact]
    public async Task TheEvaluatorLocatesTheAdapterFromTheAppHostAssemblyNotTheEntryAssembly()
    {
        // The test assembly is this process's entry assembly and records a watch host; Aspire.Hosting.Dotnet records none.
        var testAssembly = typeof(DotnetWatchProjectGraphModelTests).Assembly;
        Assert.NotNull(DotnetWatchToolResolver.GetWatchHostDirectory(testAssembly));
        using var testHost = TestDistributedApplicationBuilder.Create(options => options.AssemblyName = testAssembly.GetName().Name, output);
        using var otherHost = TestDistributedApplicationBuilder.Create(options => options.AssemblyName = typeof(DotnetWatchProjectEvaluator).Assembly.GetName().Name, output);

        var fromTestHost = DotnetWatchProjectEvaluator.Create(testHost);
        var fromOtherHost = DotnetWatchProjectEvaluator.Create(otherHost);

        Assert.Equal(DotnetWatchToolResolver.GetWatchHostDirectory(testAssembly), fromTestHost.WatchHostDirectory);
        Assert.Null(fromOtherHost.WatchHostDirectory);
        var exception = await Assert.ThrowsAsync<DotnetWatchEvaluationException>(() => fromOtherHost.EvaluateAsync(
            new DotnetWatchEvaluationRequest
            {
                Context = DotnetWatchEvaluationContext.Ordinary,
                Roots = [Path.Combine(s_root, "App.csproj")],
                WorkingDirectory = s_root,
                SdkSelectionDirectory = s_root,
            },
            TestContext.Current.CancellationToken));
        Assert.Equal(DotnetWatchEvaluationFailureKind.AdapterMissing, exception.Kind);
    }

    [Fact]
    [SkipOnPlatform(TestPlatforms.Windows, "The stand-in for dotnet is a shell script.")]
    [UnsupportedOSPlatform("windows")]
    public async Task ADotnetExecutableThatFailsAtOnceReportsItsExitCodeAndMessage()
    {
        // As dotnet does when global.json pins a missing SDK: it fails within milliseconds, before reading any input, and
        // explains why on standard error.
        using var workspace = TemporaryWorkspace.Create(output);
        var directory = DotnetWatchProjectGraph.Normalize(workspace.Path);
        var globalJson = Path.Combine(directory, "global.json");
        File.WriteAllText(globalJson, """{ "sdk": { "version": "99.0.100", "rollForward": "disable" } }""");
        var dotnetExecutable = Path.Combine(directory, "dotnet");
        File.WriteAllText(dotnetExecutable, """
            #!/bin/sh
            printf '%s\n' 'A compatible .NET SDK was not found.' '' 'Requested SDK version: 99.0.100' >&2
            exit 155
            """);
        File.SetUnixFileMode(dotnetExecutable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var evaluator = new DotnetWatchProjectEvaluator(DotnetWatchToolResolver.GetWatchHostDirectory(typeof(DotnetWatchProjectGraphModelTests).Assembly));
        var request = new DotnetWatchEvaluationRequest
        {
            Context = DotnetWatchEvaluationContext.Ordinary,
            Roots = [Path.Combine(directory, "App", "App.csproj")],
            WorkingDirectory = directory,
            SdkSelectionDirectory = directory,
            RemovedEnvironmentVariables = DotnetWatchEvaluationFixture.RemovedEnvironmentVariables,
            DotnetExecutablePath = dotnetExecutable,
        };

        var exception = await Assert.ThrowsAsync<DotnetWatchEvaluationException>(() => evaluator.EvaluateAsync(request, TestContext.Current.CancellationToken));

        Assert.Equal(DotnetWatchEvaluationFailureKind.SdkResolutionFailed, exception.Kind);
        Assert.Equal(globalJson, exception.Location);
        Assert.Equal(
            $"'{dotnetExecutable}' could not select a .NET SDK in '{directory}' (global.json '{globalJson}'); it exited with code 155."
                + $"{Environment.NewLine}A compatible .NET SDK was not found.{Environment.NewLine}Requested SDK version: 99.0.100",
            exception.Message);
    }

    [Fact]
    public void TheEvaluationEnvironmentRemovesVariablesAndAddsPassedValues()
    {
        using var removed = new TestEnvironmentVariable("ASPIRE_TEST_REMOVED", "removed");
        using var kept = new TestEnvironmentVariable("ASPIRE_TEST_KEPT", "kept");
        var request = new DotnetWatchEvaluationRequest
        {
            Context = DotnetWatchEvaluationContext.Watcher,
            Roots = [Path.Combine(s_root, "App.csproj")],
            WorkingDirectory = s_root,
            SdkSelectionDirectory = s_root,
            Configuration = "Debug",
            Properties = new Dictionary<string, string> { ["BuildFlavor"] = "passed" },
            RemovedEnvironmentVariables = [removed.Name],
        };

        var watcher = DotnetWatchProjectEvaluator.CreateEnvironment(request, Environment.GetEnvironmentVariables());
        var ordinary = DotnetWatchProjectEvaluator.CreateEnvironment(request with { Context = DotnetWatchEvaluationContext.Ordinary }, Environment.GetEnvironmentVariables());

        Assert.False(watcher.ContainsKey(removed.Name));
        Assert.Equal("kept", watcher[kept.Name]);
        Assert.Equal(("passed", "Debug"), (watcher["BuildFlavor"], watcher["Configuration"]));

        // Ordinary builds pass the configuration as a global property only.
        Assert.Equal("passed", ordinary["BuildFlavor"]);
        Assert.Equal(Environment.GetEnvironmentVariable("Configuration"), ordinary.GetValueOrDefault("Configuration"));
    }

    private static readonly DotnetWatchSdkSelection s_sdk = new(Path.Combine(s_root, "sdk", "10.0.405"), Path.Combine(s_root, "dotnet"), "10.0.405");

    private static DotnetWatchProjectNode Node(string name, IReadOnlyList<string>? references = null, IReadOnlyList<string>? outputs = null) =>
        new()
        {
            Path = Path.Combine(s_root, name),
            References = references ?? [],
            Outputs = [.. (outputs ?? []).Select(static output => Path.Combine(s_root, output.Replace('/', Path.DirectorySeparatorChar)))],
        };

    private static DotnetWatchProjectGraphResult Graph(params DotnetWatchProjectNode[] nodes) => Graph([nodes[0].Path], nodes);

    private static DotnetWatchProjectGraphResult Graph(IReadOnlyList<string> roots, params DotnetWatchProjectNode[] nodes) =>
        new(s_sdk.Directory, s_sdk.DotnetExecutablePath, s_sdk.Version, roots, nodes.ToDictionary(static node => node.Path, DotnetWatchProjectGraph.PathComparer));

    private static DotnetWatchProjectGraphResult With(DotnetWatchProjectGraphResult graph, DotnetWatchProjectNode node) =>
        graph with { Projects = new Dictionary<string, DotnetWatchProjectNode>(graph.Projects, DotnetWatchProjectGraph.PathComparer) { [node.Path] = node } };

    // An evaluation with the values that a watched project needs, except for the given ones.
    private static DotnetWatchProjectEvaluation Evaluation(Dictionary<string, string> values, string selectedTargetFramework = "")
    {
        var properties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Configuration"] = "Debug",
            ["Platform"] = "AnyCPU",
            ["StartupHookSupport"] = "true",
            ["MetadataUpdaterSupport"] = "true",
        };
        foreach (var (name, value) in values)
        {
            properties[name] = value;
        }

        return new() { SelectedTargetFramework = selectedTargetFramework, Properties = properties };
    }

    private static DotnetWatchEvaluationOutput Output(params DotnetWatchEvaluatedProject[] projects) => Output([], projects);

    private static DotnetWatchEvaluationOutput Output(IReadOnlyList<string> imports, params DotnetWatchEvaluatedProject[] projects) =>
        new(DotnetWatchProjectEvaluationProtocol.Version, s_sdk, imports, projects, Error: null);

    private static string WithCurrentVersion(string json) =>
        json.Replace("CURRENT", DotnetWatchProjectEvaluationProtocol.Version.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
}
