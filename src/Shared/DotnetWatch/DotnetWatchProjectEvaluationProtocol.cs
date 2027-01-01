// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.ObjectModel;
using System.Text.Json.Serialization;

namespace Aspire.Shared.DotnetWatch;

/// <summary>
/// Contract between Aspire's project evaluation clients and the evaluation adapter
/// (<c>Aspire.Hosting.Dotnet.WatchEvaluation.dll</c>), which evaluates a project graph with the MSBuild of the .NET SDK
/// that <c>dotnet build</c> selects for it, without restoring or building anything.
/// </summary>
/// <remarks>
/// <para>
/// A client first asks <c>dotnet</c> which SDK and <c>dotnet</c> executable it selects in the directory where the build
/// starts, by querying <see cref="SdkQueryProjectFileName"/> (a project without content) from there. It then starts the
/// adapter with that <c>dotnet</c> executable on the SDK's own runtime and MSBuild, so the adapter binds exactly one SDK
/// and the AppHost never loads MSBuild:
/// <c>&lt;dotnet&gt; exec --runtimeconfig &lt;sdk&gt;/MSBuild.runtimeconfig.json --depsfile &lt;sdk&gt;/MSBuild.deps.json Aspire.Hosting.Dotnet.WatchEvaluation.dll</c>.
/// The client writes one <see cref="DotnetWatchEvaluationInput"/> to the adapter's standard input, closes it, and reads one
/// <see cref="DotnetWatchEvaluationOutput"/> line from its standard output. Values travel only over these pipes, never
/// through files or command lines, because passed property values can be secrets.
/// </para>
/// <para>
/// Both messages are JSON written by <see cref="DotnetWatchProjectEvaluationJsonContext"/>, whose default encoder
/// escapes every non-ASCII character, so the console code page that <c>System.Diagnostics.Process</c> uses for redirected
/// streams on Windows cannot corrupt them. The adapter ships next to the watch host in the Aspire.Hosting.Dotnet package,
/// together with every client that speaks this contract, so the version check only guards against mixed files.
/// </para>
/// </remarks>
internal static class DotnetWatchProjectEvaluationProtocol
{
    /// <summary>
    /// Version of the messages, which both sides check.
    /// </summary>
    public const int Version = 1;

    /// <summary>
    /// File name of the adapter, next to the watch host.
    /// </summary>
    public const string AssemblyFileName = "Aspire.Hosting.Dotnet.WatchEvaluation.dll";

    /// <summary>
    /// File name of the project without content that the SDK query evaluates, next to the adapter.
    /// </summary>
    /// <remarks>
    /// <c>dotnet msbuild &lt;this file&gt; -getProperty:...</c>, started in a directory, reports the SDK and <c>dotnet</c>
    /// executable that <c>dotnet build</c> selects there (<c>dotnet</c> resolves <c>global.json</c> from its working
    /// directory, not from the project). The project imports nothing, so no project, <c>Directory.Build.*</c> file, or
    /// target can run.
    /// </remarks>
    public const string SdkQueryProjectFileName = "Aspire.Hosting.Dotnet.WatchEvaluation.proj";

    /// <summary>
    /// Largest request, in UTF-8 bytes.
    /// </summary>
    public const int MaxRequestBytes = 4 * 1024 * 1024;

    /// <summary>
    /// Largest response, in UTF-8 bytes.
    /// </summary>
    /// <remarks>
    /// Imports are listed once per response (<see cref="DotnetWatchEvaluationOutput.Imports"/>), so a project costs a few
    /// kilobytes per evaluation, mostly its reported property values (about 4 KB for SDK-style web and worker projects on
    /// SDK 11, where listing every import per project cost about 33 KB). This limit therefore allows about 3,500 such
    /// projects with one evaluation each, close to <see cref="MaxProjects"/> (a multi-targeted reference has one for its
    /// outer build and one per framework), and bounds what the client holds in memory while it reads the response.
    /// </remarks>
    public const int MaxResponseBytes = 16 * 1024 * 1024;

    /// <summary>
    /// Most projects in one evaluated graph.
    /// </summary>
    public const int MaxProjects = 4096;

    /// <summary>
    /// Most distinct files that the evaluations of one graph read (<see cref="DotnetWatchEvaluationOutput.Imports"/>).
    /// </summary>
    /// <remarks>
    /// The projects of a graph share most imports (the SDK's files and <c>Directory.Build.*</c> files), so the table grows
    /// by a few files per project; this allows <see cref="MaxProjects"/> projects that each read 16 files of their own.
    /// </remarks>
    public const int MaxImports = 16 * MaxProjects;

    /// <summary>
    /// The evaluated properties that each evaluation of a project reports.
    /// </summary>
    /// <remarks>
    /// The build context (configuration, platform, target framework, runtime), the launch values that
    /// <c>dotnet run --no-build</c> uses, the hot reload agent prerequisites, the output folders, and the browser tools
    /// settings of web projects. The watcher of SDK 11 fails to launch web projects whose browser tools are off
    /// (<see href="https://github.com/dotnet/sdk/issues/57358"/>), so callers need the last four.
    /// </remarks>
    public static IReadOnlyList<string> PropertyNames { get; } = Array.AsReadOnly(
    [
        "Configuration", "Platform", "TargetFramework", "TargetFrameworks", "TargetFrameworkIdentifier",
        "TargetFrameworkVersion", "TargetPlatformIdentifier", "TargetPlatformVersion", "RuntimeIdentifier",
        "RuntimeIdentifiers", "SelfContained", "OutputType", "AssemblyName", "TargetName", "TargetPath", "UseAppHost",
        "OutputPath", "OutDir", "BaseOutputPath", "BaseIntermediateOutputPath", "IntermediateOutputPath",
        "MSBuildProjectExtensionsPath", "ArtifactsPath", "UseArtifactsOutput", "RunCommand", "RunArguments",
        "RunWorkingDirectory", "Optimize", "DebugSymbols", "DebugType", "DefineConstants", "LangVersion", "Nullable",
        "AllowUnsafeBlocks", "CheckForOverflowUnderflow", "Deterministic", "EnablePreviewFeatures", "StartupHookSupport",
        "MetadataUpdaterSupport", "PublishAot", "PublishTrimmed", "WebPublishProfileFile", "FileBasedProgram",
        "EntryPointFilePath", "MSBuildProjectFullPath", "MSBuildProjectDirectory", "MSBuildStartupDirectory",
        "MSBuildToolsPath", "StaticWebAssetsEnabled", "JSModulesEnabled", "EnableHotReloadInRuntimeConfigDevFile",
        "HotReloadBrowserToolsAssetPrefix",
    ]);

    /// <summary>
    /// The properties whose values are the folders and files that a build of the project writes, relative to the project
    /// directory or absolute.
    /// </summary>
    public static IReadOnlyList<string> OutputPropertyNames { get; } = Array.AsReadOnly(
    [
        "OutputPath", "OutDir", "BaseIntermediateOutputPath", "IntermediateOutputPath", "MSBuildProjectExtensionsPath",
        "TargetPath",
    ]);

    /// <summary>
    /// The project capabilities that each project node reports when the project has them.
    /// </summary>
    /// <remarks>
    /// The watcher chooses how to apply changes to a project from these
    /// (<see href="https://github.com/dotnet/dotnet/blob/d203efbcc95e6e682202de9bfe890a1bfd20a3f9/src/sdk/src/Dotnet.Watch/Watch/AppModels/HotReloadAppModel.cs#L24-L53"/>).
    /// </remarks>
    public static IReadOnlyList<string> CapabilityNames { get; } = Array.AsReadOnly(["AspNetCore", "WebAssembly", "HotReloadWebSockets"]);

    /// <summary>
    /// The <c>ProjectReference</c> metadata through which a project gives a reference other global properties than its
    /// own, or other targets.
    /// </summary>
    /// <remarks>
    /// The common targets pass these to the <c>MSBuild</c> task that builds references (for example
    /// <see href="https://github.com/dotnet/dotnet/blob/d203efbcc95e6e682202de9bfe890a1bfd20a3f9/src/msbuild/src/Tasks/Microsoft.Common.CurrentVersion.targets#L2169-L2177"/>),
    /// and the task also reads <c>Properties</c>, <c>AdditionalProperties</c>, and <c>UndefineProperties</c> from each item
    /// (<see href="https://learn.microsoft.com/visualstudio/msbuild/msbuild-task"/>). Evaluation doesn't follow them, so the
    /// build context and the outputs of a reference that has any of them are unknown
    /// (<see cref="DotnetWatchProjectIssueKind.ReferenceChangesGlobalProperties"/>). <c>SetTargetFramework</c> is not listed:
    /// it selects which framework of a reference builds, and evaluation follows that framework. A value that also assigns
    /// anything else changes global properties of the reference too, and is reported under its own name.
    /// </remarks>
    public static IReadOnlyList<string> ReferenceGlobalPropertyMetadataNames { get; } = Array.AsReadOnly(
    [
        "AdditionalProperties", "SetConfiguration", "SetPlatform", "Targets", "GlobalPropertiesToRemove", "Properties",
        "UndefineProperties",
    ]);
}

/// <summary>
/// How the values that Aspire passes to a build reach MSBuild.
/// </summary>
internal enum DotnetWatchEvaluationContext
{
    /// <summary>
    /// As in Aspire's ordinary builds: <see cref="DotnetWatchEvaluationRequest.Configuration"/> and
    /// <see cref="DotnetWatchEvaluationRequest.Properties"/> are global properties (which project files cannot change), and
    /// the properties are also environment variables. When neither passes a configuration, a <c>Configuration</c>
    /// environment variable that isn't empty is a global property too on the SDKs whose CLI passes it as one (SDK 11 and
    /// later).
    /// </summary>
    Ordinary,

    /// <summary>
    /// As in the .NET watcher's builds, which take no build arguments: <see cref="DotnetWatchEvaluationRequest.Configuration"/>
    /// and <see cref="DotnetWatchEvaluationRequest.Properties"/> are environment variables, which assignments in project
    /// files override.
    /// </summary>
    Watcher,
}

/// <summary>
/// A request to evaluate one or more root projects that build with the same SDK and environment.
/// </summary>
internal sealed record DotnetWatchEvaluationRequest
{
    /// <summary>
    /// Gets how the passed values reach MSBuild.
    /// </summary>
    public required DotnetWatchEvaluationContext Context { get; init; }

    /// <summary>
    /// Gets the full paths of the root projects (project files, or the <c>.cs</c> files of file-based apps) as the build
    /// names them. Evaluation keeps symbolic links in these paths and in references, as MSBuild does, because the project
    /// directory, the <c>Directory.Build.*</c> files that apply, and relative references derive from them; projects are
    /// identified by their physical paths.
    /// </summary>
    public required IReadOnlyList<string> Roots { get; init; }

    /// <summary>
    /// Gets the directory in which the modeled build starts, which is <c>$(MSBuildStartupDirectory)</c>.
    /// </summary>
    public required string WorkingDirectory { get; init; }

    /// <summary>
    /// Gets the directory whose <c>global.json</c> scope selects the SDK, which is where the modeled
    /// <c>dotnet build</c> starts.
    /// </summary>
    public required string SdkSelectionDirectory { get; init; }

    /// <summary>
    /// Gets the build configuration that the build passes, or <see langword="null"/> when it passes none and each project
    /// uses its default. In the <see cref="DotnetWatchEvaluationContext.Ordinary"/> context, the CLI of SDK 11 and later
    /// passes the value of a <c>Configuration</c> environment variable that isn't empty instead
    /// (<see href="https://github.com/dotnet/sdk/pull/55431"/>), and evaluation does the same.
    /// </summary>
    public string? Configuration { get; init; }

    /// <summary>
    /// Gets the target framework that the build selects for the roots (as <c>--framework</c> does), or
    /// <see langword="null"/>. It is a global property of the roots in both contexts. References whose framework the common
    /// targets negotiate don't inherit it; references that skip the negotiation do, which evaluation doesn't follow.
    /// </summary>
    public string? TargetFramework { get; init; }

    /// <summary>
    /// Gets the MSBuild properties that the build passes, by name.
    /// </summary>
    public IReadOnlyDictionary<string, string> Properties { get; init; } = ReadOnlyDictionary<string, string>.Empty;

    /// <summary>
    /// Gets the names of environment variables of the caller that the modeled build does not inherit.
    /// </summary>
    public IReadOnlyList<string> RemovedEnvironmentVariables { get; init; } = [];

    /// <summary>
    /// Gets the full path of the <c>dotnet</c> executable of the .NET installation that runs the watcher, which starts the
    /// modeled build; empty means the <c>dotnet</c> that the environment's <c>PATH</c> finds.
    /// </summary>
    public string DotnetExecutablePath { get; init; } = string.Empty;

    /// <summary>
    /// Gets the environment variables that the modeled build sets after it drops <see cref="RemovedEnvironmentVariables"/>
    /// from the caller's environment: the <see cref="Properties"/> and, in the watcher's context, the
    /// <see cref="Configuration"/>. A name that is both removed and passed therefore keeps its passed value.
    /// </summary>
    public IEnumerable<KeyValuePair<string, string>> GetPassedEnvironmentVariables()
    {
        foreach (var property in Properties)
        {
            yield return property;
        }

        if (Context == DotnetWatchEvaluationContext.Watcher && Configuration is { } configuration)
        {
            yield return new("Configuration", configuration);
        }
    }
}

/// <summary>
/// The SDK that an evaluation runs on.
/// </summary>
/// <param name="Directory">The SDK folder, for example <c>/usr/local/share/dotnet/sdk/10.0.405</c>.</param>
/// <param name="DotnetExecutablePath">The full path of the <c>dotnet</c> executable of the .NET installation that the SDK
/// belongs to, which runs the watcher.</param>
/// <param name="Version">The SDK version, for example <c>10.0.405</c>.</param>
internal sealed record DotnetWatchSdkSelection(string Directory, string DotnetExecutablePath, string Version);

/// <summary>
/// The message that a client writes to the adapter's standard input.
/// </summary>
internal sealed record DotnetWatchEvaluationInput(int Version, DotnetWatchEvaluationRequest Request, DotnetWatchSdkSelection Sdk);

/// <summary>
/// The message that the adapter writes to its standard output: the SDK it ran on, the files that the evaluations read,
/// and the evaluated projects, or an error.
/// </summary>
/// <param name="Version">The protocol version.</param>
/// <param name="Sdk">The SDK whose MSBuild evaluated the projects.</param>
/// <param name="Imports">The full paths of the files that the evaluations read, each once. Most projects of a graph read
/// the same SDK files, so projects refer to these by position (<see cref="DotnetWatchEvaluatedProject.ImportIndices"/>)
/// instead of repeating them.</param>
/// <param name="Projects">The evaluated projects.</param>
/// <param name="Error">Why the adapter evaluated nothing, when it did not.</param>
internal sealed record DotnetWatchEvaluationOutput(
    int Version,
    DotnetWatchSdkSelection? Sdk,
    IReadOnlyList<string>? Imports,
    IReadOnlyList<DotnetWatchEvaluatedProject>? Projects,
    DotnetWatchEvaluationOutputError? Error);

/// <summary>
/// Why the adapter evaluated nothing. Never contains values.
/// </summary>
/// <param name="Kind">The kind of error.</param>
/// <param name="ExceptionType">For <see cref="DotnetWatchEvaluationOutputErrorKind.UnexpectedException"/>, the full name
/// of the exception type; exception messages can contain property values.</param>
internal sealed record DotnetWatchEvaluationOutputError(DotnetWatchEvaluationOutputErrorKind Kind, string? ExceptionType = null);

/// <summary>
/// Kinds of <see cref="DotnetWatchEvaluationOutputError"/>.
/// </summary>
internal enum DotnetWatchEvaluationOutputErrorKind
{
    /// <summary>
    /// The request has another <see cref="DotnetWatchProjectEvaluationProtocol.Version"/> or cannot be read.
    /// </summary>
    ProtocolMismatch,

    /// <summary>
    /// The request exceeds <see cref="DotnetWatchProjectEvaluationProtocol.MaxRequestBytes"/>.
    /// </summary>
    RequestTooLarge,

    /// <summary>
    /// The response would exceed <see cref="DotnetWatchProjectEvaluationProtocol.MaxResponseBytes"/>.
    /// </summary>
    ResponseTooLarge,

    /// <summary>
    /// The graph has more than <see cref="DotnetWatchProjectEvaluationProtocol.MaxProjects"/> projects.
    /// </summary>
    TooManyProjects,

    /// <summary>
    /// The evaluations read more than <see cref="DotnetWatchProjectEvaluationProtocol.MaxImports"/> distinct files.
    /// </summary>
    TooManyImports,

    /// <summary>
    /// The adapter failed for another reason.
    /// </summary>
    UnexpectedException,
}

/// <summary>
/// One physical project as the adapter reports it: a project file, or the <c>.cs</c> file of a file-based app.
/// </summary>
/// <remarks>
/// A project that the graph needs in several build contexts is evaluated once per context, for example a
/// multi-targeted project once per framework, one that a reference evaluates with another framework through
/// <c>SetTargetFramework</c> once with that framework, or a root that a reference reaches without the root's framework
/// or runtime global properties once as that reference. Its entry lists the properties of each evaluation and unites
/// everything else that they report. Clients turn it into a <see cref="DotnetWatchProjectNode"/>.
/// </remarks>
internal sealed record DotnetWatchEvaluatedProject
{
    /// <summary>
    /// Gets the physical path of the project file, or of the <c>.cs</c> file of a file-based app: symbolic links and the
    /// on-disk casing resolved. Its evaluations ran at the path that the build uses.
    /// </summary>
    public required string Path { get; init; }

    /// <summary>
    /// Gets the project's evaluations, one per build context, in the order in which they ran. The first is the project as
    /// a root, as a reference without a selected framework (for a multi-targeted project, the evaluation that lists its
    /// frameworks), or with the framework that a reference selects. A project that could not be evaluated has none.
    /// </summary>
    public IReadOnlyList<DotnetWatchProjectEvaluation> Evaluations { get; init; } = [];

    /// <summary>
    /// Gets the full paths of the projects that the project references.
    /// </summary>
    public IReadOnlyList<string> References { get; init; } = [];

    /// <summary>
    /// Gets the positions in <see cref="DotnetWatchEvaluationOutput.Imports"/> of the files whose content the evaluations
    /// read: the project file and every import. For a file-based app, only the <c>.cs</c> file and the
    /// <c>Directory.Build.props</c>, <c>Directory.Build.targets</c>, and <c>Directory.Packages.props</c> files that apply
    /// to it, without the files that those import, because the .NET CLI reports no import list for file-based apps.
    /// </summary>
    public IReadOnlyList<int> ImportIndices { get; init; } = [];

    /// <summary>
    /// Gets the values of <see cref="DotnetWatchProjectEvaluationProtocol.OutputPropertyNames"/> as full paths: MSBuild
    /// resolves a relative value against the directory of the path that it builds the project at.
    /// </summary>
    public IReadOnlyList<string> Outputs { get; init; } = [];

    /// <summary>
    /// Gets the <see cref="DotnetWatchProjectEvaluationProtocol.CapabilityNames"/> that the project has.
    /// </summary>
    public IReadOnlyList<string> Capabilities { get; init; } = [];

    /// <summary>
    /// Gets the target frameworks (<c>$(TargetFramework)</c> values) for which the project was evaluated, for example every
    /// framework of a multi-targeted project.
    /// </summary>
    public IReadOnlyList<string> TargetFrameworks { get; init; } = [];

    /// <summary>
    /// Gets what keeps the project from being evaluated or built as the request describes.
    /// </summary>
    public IReadOnlyList<DotnetWatchProjectIssue> Issues { get; init; } = [];
}

/// <summary>
/// One physical project of an evaluated graph (<see cref="DotnetWatchProjectGraphResult"/>): what the adapter reported
/// for it (<see cref="DotnetWatchEvaluatedProject"/>), with every path normalized and full.
/// </summary>
internal sealed record DotnetWatchProjectNode
{
    /// <summary>
    /// Gets the physical path of the project file, or of the <c>.cs</c> file of a file-based app.
    /// </summary>
    public required string Path { get; init; }

    /// <summary>
    /// Gets the project's evaluations, with property names that compare case-insensitively (see
    /// <see cref="DotnetWatchEvaluatedProject.Evaluations"/>).
    /// </summary>
    public IReadOnlyList<DotnetWatchProjectEvaluation> Evaluations { get; init; } = [];

    /// <summary>
    /// Gets the properties of the project's first evaluation, or none when it could not be evaluated.
    /// </summary>
    public IReadOnlyDictionary<string, string> Properties =>
        Evaluations is [var first, ..] ? first.Properties : ReadOnlyDictionary<string, string>.Empty;

    /// <summary>
    /// Gets the full paths of the projects that the project references.
    /// </summary>
    public IReadOnlyList<string> References { get; init; } = [];

    /// <summary>
    /// Gets the full paths of the files whose content the evaluations read (see
    /// <see cref="DotnetWatchEvaluatedProject.ImportIndices"/>).
    /// </summary>
    public IReadOnlyList<string> Imports { get; init; } = [];

    /// <summary>
    /// Gets the full paths of the folders and files that the builds of the project write.
    /// </summary>
    public IReadOnlyList<string> Outputs { get; init; } = [];

    /// <summary>
    /// Gets the <see cref="DotnetWatchProjectEvaluationProtocol.CapabilityNames"/> that the project has.
    /// </summary>
    public IReadOnlyList<string> Capabilities { get; init; } = [];

    /// <summary>
    /// Gets the target frameworks for which the project was evaluated.
    /// </summary>
    public IReadOnlyList<string> TargetFrameworks { get; init; } = [];

    /// <summary>
    /// Gets what keeps the project from being evaluated or built as the request describes, including reference cycles.
    /// </summary>
    public IReadOnlyList<DotnetWatchProjectIssue> Issues { get; init; } = [];
}

/// <summary>
/// One evaluation of a project: the build context in which the graph needs the project, and the values of
/// <see cref="DotnetWatchProjectEvaluationProtocol.PropertyNames"/> in it.
/// </summary>
internal sealed record DotnetWatchProjectEvaluation
{
    /// <summary>
    /// Gets the target framework that the evaluation had as a global property, or an empty string when it had none: a
    /// root without a requested framework (or, in the <see cref="DotnetWatchEvaluationContext.Ordinary"/> context, a
    /// passed <c>TargetFramework</c>), a reference with one framework, or the outer build of a multi-targeted reference.
    /// </summary>
    public string SelectedTargetFramework { get; init; } = string.Empty;

    /// <summary>
    /// Gets whether the evaluation had the request's <c>RuntimeIdentifier</c> or <c>SelfContained</c> as global
    /// properties: in the <see cref="DotnetWatchEvaluationContext.Ordinary"/> context, a root has them when the request
    /// passes them, and a reference that is not RID-agnostic gets them from the project that references it.
    /// </summary>
    public bool HasRuntimeGlobalProperties { get; init; }

    /// <summary>
    /// Gets the values of <see cref="DotnetWatchProjectEvaluationProtocol.PropertyNames"/>.
    /// </summary>
    public IReadOnlyDictionary<string, string> Properties { get; init; } = ReadOnlyDictionary<string, string>.Empty;

    /// <summary>
    /// Returns whether <paramref name="other"/> ran in the same build context: with the same runtime global properties,
    /// and with the same selected target framework in the same casing. MSBuild compares global property values
    /// ordinally, so it builds two casings of one framework separately, and string property functions compare
    /// case-sensitively (<c>$(TargetFramework.StartsWith('net'))</c> is false for <c>NET10.0</c>), so each casing can end
    /// with other properties. The casing alone does not separate their outputs: the SDK lowercases the framework in output
    /// paths
    /// (<see href="https://github.com/dotnet/dotnet/blob/d203efbcc95e6e682202de9bfe890a1bfd20a3f9/src/sdk/src/Tasks/Microsoft.NET.Build.Tasks/targets/Microsoft.NET.DefaultOutputPaths.targets#L139-L148"/>).
    /// </summary>
    public bool HasSameContext(DotnetWatchProjectEvaluation other) =>
        HasRuntimeGlobalProperties == other.HasRuntimeGlobalProperties &&
        string.Equals(SelectedTargetFramework, other.SelectedTargetFramework, StringComparison.Ordinal);
}

/// <summary>
/// Something that keeps a project from being evaluated or built as requested, with a location that contains no values.
/// </summary>
/// <param name="Kind">What the problem is.</param>
/// <param name="Name">The property, metadata, or project that the problem is about, when there is one.</param>
/// <param name="File">The file where the problem is, when known.</param>
/// <param name="Line">The line in <paramref name="File"/>, when known.</param>
/// <param name="Column">The column in <paramref name="File"/>, when known.</param>
/// <param name="Code">The MSBuild error code (for example <c>MSB4019</c>) or, when an unexpected exception stopped the
/// evaluation, its type.</param>
internal sealed record DotnetWatchProjectIssue(
    DotnetWatchProjectIssueKind Kind,
    string? Name = null,
    string? File = null,
    int? Line = null,
    int? Column = null,
    string? Code = null);

/// <summary>
/// Kinds of <see cref="DotnetWatchProjectIssue"/>.
/// </summary>
internal enum DotnetWatchProjectIssueKind
{
    /// <summary>
    /// The project file or file-based app does not exist.
    /// </summary>
    ProjectNotFound,

    /// <summary>
    /// MSBuild, or the .NET CLI for a file-based app, could not evaluate the project; its references are unknown.
    /// </summary>
    EvaluationFailed,

    /// <summary>
    /// A root targets several frameworks and the request selects none, so the framework that runs is unknown. Every
    /// framework is evaluated.
    /// </summary>
    MultiTargetedRoot,

    /// <summary>
    /// The project customizes the <c>ComputeRunArguments</c> target, which computes the launch values when
    /// <c>dotnet run</c> runs and evaluation cannot reproduce.
    /// </summary>
    CustomRunTarget,

    /// <summary>
    /// The project gives a reference other global properties or targets than its own (<see cref="DotnetWatchProjectIssue.Name"/>
    /// names the metadata or property, or the <c>RemoveMetadata</c> or <c>KeepMetadata</c> attribute of a target that
    /// updates references), so the build context and the outputs of the reference are unknown. The reference is evaluated
    /// with the inherited global properties anyway. A target that the .NET installation does not define reports it with
    /// the location of the element that changes the references.
    /// </summary>
    ReferenceChangesGlobalProperties,

    /// <summary>
    /// A referenced project does not exist (<see cref="DotnetWatchProjectIssue.Name"/> is its path).
    /// </summary>
    ReferenceNotFound,

    /// <summary>
    /// The project reports no output folder.
    /// </summary>
    NoOutputs,

    /// <summary>
    /// A file-based app's evaluation selected another SDK than the request's.
    /// </summary>
    SdkMismatch,

    /// <summary>
    /// A <c>Directory.Build.rsp</c> file applies to the build of the project, and in-process evaluation does not apply
    /// response files.
    /// </summary>
    ResponseFile,

    /// <summary>
    /// The project is part of a reference cycle.
    /// </summary>
    ReferenceCycle,

    /// <summary>
    /// The graph reaches the project through more than one path, for example through a symbolic link
    /// (<see cref="DotnetWatchProjectIssue.File"/> is the first path, <see cref="DotnetWatchProjectIssue.Name"/> another).
    /// MSBuild builds it once per path, possibly with other <c>Directory.Build.*</c> files, and the builds can write the
    /// same files. The node reports the outputs of every path and, in each build context, the properties of the path that
    /// was evaluated first. Two files whose paths differ only in case, on a case-sensitive file system, are one project to
    /// MSBuild as well; the node of the file that was reached second then has this issue and no evaluation.
    /// </summary>
    AliasedProject,

    /// <summary>
    /// A target that the .NET installation does not define adds, or may add, <c>ProjectReference</c> items, which the
    /// build follows but evaluation cannot see, so the projects that the build builds are unknown
    /// (<see cref="DotnetWatchProjectIssue.Name"/> is the target, and the location is the item or task output that adds
    /// them). A task output whose item name is an expression may add them, unless the target is in a NuGet package. The
    /// target is not run.
    /// </summary>
    TargetAddsReferences,
}

/// <summary>
/// An evaluated project graph: the SDK it was evaluated with, its roots, and its projects by full path.
/// </summary>
/// <param name="SdkDirectory">The SDK folder.</param>
/// <param name="DotnetExecutablePath">The full path of the <c>dotnet</c> executable of the .NET installation that the SDK
/// belongs to.</param>
/// <param name="SdkVersion">The SDK version.</param>
/// <param name="Roots">The physical paths of the roots.</param>
/// <param name="Projects">The projects by physical path.</param>
internal sealed record DotnetWatchProjectGraphResult(
    string SdkDirectory,
    string DotnetExecutablePath,
    string SdkVersion,
    IReadOnlyList<string> Roots,
    IReadOnlyDictionary<string, DotnetWatchProjectNode> Projects);

[JsonSourceGenerationOptions(UseStringEnumConverter = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(DotnetWatchEvaluationInput))]
[JsonSerializable(typeof(DotnetWatchEvaluationOutput))]
internal sealed partial class DotnetWatchProjectEvaluationJsonContext : JsonSerializerContext;
