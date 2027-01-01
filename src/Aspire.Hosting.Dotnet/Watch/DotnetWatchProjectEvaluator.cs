// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Buffers.Binary;
using System.Collections;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO.Hashing;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Aspire.Hosting.Dcp.Process;
using Aspire.Hosting.Utils;
using Aspire.Shared.DotnetWatch;

namespace Aspire.Hosting.Dotnet.Watch;

/// <summary>
/// Evaluates project graphs with the MSBuild of the .NET SDK that <c>dotnet build</c> selects for them.
/// </summary>
internal interface IDotnetWatchProjectEvaluator
{
    /// <summary>
    /// Evaluates the graph of <paramref name="request"/>'s roots. Problems of single projects are issues of their nodes;
    /// to evaluate a project again with the values of an ordinary build, send the same request with the
    /// <see cref="DotnetWatchEvaluationContext.Ordinary"/> context.
    /// </summary>
    /// <exception cref="DotnetWatchEvaluationException">The request's roots cannot be evaluated at all.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    Task<DotnetWatchProjectGraphResult> EvaluateAsync(DotnetWatchEvaluationRequest request, CancellationToken cancellationToken);
}

/// <summary>
/// Evaluates project graphs in a separate process: the evaluation adapter, which ships next to the watch host and runs on
/// the selected SDK's runtime and MSBuild (see <see cref="DotnetWatchProjectEvaluationProtocol"/>).
/// </summary>
/// <remarks>
/// <para>
/// The watcher doesn't report the project graph that it evaluates (<see href="https://github.com/dotnet/sdk/issues/57572"/>),
/// and it takes build properties only from its environment (<see href="https://github.com/dotnet/sdk/issues/57535"/>), so
/// Aspire evaluates watched graphs itself, with the environment that the watcher gets, and checks the values it passes.
/// </para>
/// <para>
/// Each request starts at most two processes. A query from the request's <see cref="DotnetWatchEvaluationRequest.SdkSelectionDirectory"/>
/// asks <c>dotnet</c> which SDK and <c>dotnet</c> executable it selects there; its result is cached for the evaluator's
/// lifetime by the <c>dotnet</c> executable that runs the query, the content of the <c>global.json</c> that applies, and
/// the environment, and queried again when the selected SDK's files are gone. Then the adapter evaluates every root.
/// Both run with the caller's environment without <see cref="DotnetWatchEvaluationRequest.RemovedEnvironmentVariables"/>,
/// plus the passed properties, which is the environment that the watcher gets. Each has a timeout, after which its process
/// tree is killed.
/// </para>
/// <para>
/// Failure messages contain paths, names, SDK versions, MSBuild error codes, and the .NET host's own report when it cannot
/// select an SDK, never property values, which can be secrets.
/// </para>
/// </remarks>
internal sealed partial class DotnetWatchProjectEvaluator : IDotnetWatchProjectEvaluator
{
    private static readonly TimeSpan s_defaultSdkQueryTimeout = TimeSpan.FromSeconds(45);

    // An evaluation's duration grows with the graph; file-based apps add a .NET CLI process each.
    private static readonly TimeSpan s_defaultEvaluationTimeout = TimeSpan.FromMinutes(2);

    // The SDK query prints a few hundred characters; anything far larger is not its output.
    private const int MaxSdkQueryOutputChars = 64 * 1024;

    // The .NET host's report that it cannot select an SDK has about 15 lines (the requested version, the global.json file,
    // the installed SDKs).
    private const int MaxSdkQueryErrorLines = 32;

    // .NET CLI settings that keep the SDK query from printing banners, sending telemetry, or creating a development
    // certificate, as DotnetSdkVersionProbe does for its query. They are added only when the environment has no value.
    private static readonly KeyValuePair<string, string>[] s_quietCliEnvironment =
    [
        new("DOTNET_CLI_TELEMETRY_OPTOUT", "1"),
        new("DOTNET_NOLOGO", "1"),
        new("DOTNET_SKIP_FIRST_TIME_EXPERIENCE", "1"),
        new("DOTNET_GENERATE_ASPNET_CERTIFICATE", "false"),
    ];

    private readonly string? _watchHostDirectory;
    private readonly TimeSpan _sdkQueryTimeout;
    private readonly TimeSpan _evaluationTimeout;
    private readonly SharedQueryCache<DotnetWatchSdkSelection> _sdkSelections = new(StringComparer.Ordinal);

    /// <summary>
    /// Creates an evaluator that runs the adapter in <paramref name="watchHostDirectory"/>.
    /// </summary>
    /// <param name="watchHostDirectory">The folder of the watch host, which the adapter ships in, or
    /// <see langword="null"/> when the AppHost records none (every evaluation then fails with
    /// <see cref="DotnetWatchEvaluationFailureKind.AdapterMissing"/>).</param>
    public DotnetWatchProjectEvaluator(string? watchHostDirectory)
        : this(watchHostDirectory, s_defaultSdkQueryTimeout, s_defaultEvaluationTimeout)
    {
    }

    internal DotnetWatchProjectEvaluator(string? watchHostDirectory, TimeSpan sdkQueryTimeout, TimeSpan evaluationTimeout)
    {
        _watchHostDirectory = watchHostDirectory;
        _sdkQueryTimeout = sdkQueryTimeout;
        _evaluationTimeout = evaluationTimeout;
    }

    /// <summary>
    /// Creates the evaluator of an AppHost, whose assembly records where the Aspire.Hosting.Dotnet package's watch host is
    /// (<see cref="DotnetWatchToolResolver.GetWatchHostDirectory"/>).
    /// </summary>
    /// <remarks>
    /// <see cref="IDistributedApplicationBuilder.AppHostAssembly"/> is the AppHost even when the process's entry assembly
    /// is not, as in tests that run an AppHost in their own process with Aspire.Hosting.Testing.
    /// </remarks>
    public static DotnetWatchProjectEvaluator Create(IDistributedApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return new(DotnetWatchToolResolver.GetWatchHostDirectory(builder.AppHostAssembly));
    }

    /// <summary>
    /// Gets the folder in which the evaluator looks for the adapter.
    /// </summary>
    internal string? WatchHostDirectory => _watchHostDirectory;

    /// <summary>
    /// Gets the environment that the modeled build inherits before the request's changes, or <see langword="null"/> for
    /// the current process's environment. Tests set it to model variables, such as <c>Configuration</c>, that would
    /// otherwise have to be set for the whole test process.
    /// </summary>
    internal IDictionary? InheritedEnvironment { get; init; }

    /// <inheritdoc/>
    public async Task<DotnetWatchProjectGraphResult> EvaluateAsync(DotnetWatchEvaluationRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        request = ValidateRequest(request);
        var (adapterPath, sdkQueryPath) = LocateAdapter();
        var environment = CreateEnvironment(request, InheritedEnvironment ?? Environment.GetEnvironmentVariables());
        CheckPropertyNames(request, environment);

        var sdk = await GetSdkAsync(request, environment, sdkQueryPath, cancellationToken).ConfigureAwait(false);
        CheckSdk(sdk, environment);

        var output = await RunAdapterAsync(request, environment, sdk, adapterPath, cancellationToken).ConfigureAwait(false);
        var graph = DotnetWatchProjectGraph.NormalizeGraph(output, request.Roots, sdk);
        return AddResponseFileIssues(graph, request);
    }

    /// <summary>
    /// Creates the environment of the evaluation's processes: <paramref name="inheritedEnvironment"/> without the
    /// request's removed variables, with the passed properties and, in the watcher's context, the configuration.
    /// </summary>
    internal static Dictionary<string, string> CreateEnvironment(DotnetWatchEvaluationRequest request, IDictionary inheritedEnvironment)
    {
        var environment = new Dictionary<string, string>(StringComparers.CurrentOSEnvironmentVariableName);
        foreach (DictionaryEntry variable in inheritedEnvironment)
        {
            if (variable.Key is string name && variable.Value is string value)
            {
                environment[name] = value;
            }
        }

        foreach (var name in request.RemovedEnvironmentVariables)
        {
            environment.Remove(name);
        }

        // Aspire's ordinary builds pass the properties both as environment variables and as global properties
        // (DotnetProjectBuildCoordinator), and the watcher's builds get whatever they are passed, the configuration
        // included, as environment variables only, so the properties are environment variables in both contexts. Projects
        // see them wherever no global property of the same name applies, for example in a reference from which the common
        // targets remove one; the adapter adds the global properties of the ordinary context.
        foreach (var (name, value) in request.GetPassedEnvironmentVariables())
        {
            environment[name] = value;
        }

        return environment;
    }

    /// <summary>
    /// Reads the adapter's response: the last standard output line that is a JSON object.
    /// </summary>
    /// <exception cref="DotnetWatchEvaluationException">There is no valid response, or it reports an error.</exception>
    internal static DotnetWatchEvaluationOutput ReadOutput(IReadOnlyList<string> lines, int exitCode)
    {
        if (lines.LastOrDefault(static line => line.StartsWith('{')) is not { } line)
        {
            throw new DotnetWatchEvaluationException(
                DotnetWatchEvaluationFailureKind.AdapterFailed,
                $"The evaluation adapter exited with code {exitCode.ToString(CultureInfo.InvariantCulture)} without a response.");
        }

        if (Encoding.UTF8.GetByteCount(line) > DotnetWatchProjectEvaluationProtocol.MaxResponseBytes)
        {
            throw new DotnetWatchEvaluationException(
                DotnetWatchEvaluationFailureKind.LimitExceeded,
                $"The evaluation response exceeds {DotnetWatchProjectEvaluationProtocol.MaxResponseBytes} bytes.");
        }

        DotnetWatchEvaluationOutput? output;
        try
        {
            output = JsonSerializer.Deserialize(line, DotnetWatchProjectEvaluationJsonContext.Default.DotnetWatchEvaluationOutput);
        }
        catch (JsonException)
        {
            // The exception's message is not passed on: it can quote the response.
            throw new DotnetWatchEvaluationException(DotnetWatchEvaluationFailureKind.InvalidResponse, "The evaluation adapter returned a response that is not valid.");
        }

        if (output is null || output.Version != DotnetWatchProjectEvaluationProtocol.Version)
        {
            throw new DotnetWatchEvaluationException(
                DotnetWatchEvaluationFailureKind.ProtocolMismatch,
                $"The evaluation adapter speaks protocol version {output?.Version.ToString(CultureInfo.InvariantCulture) ?? "(none)"} instead of {DotnetWatchProjectEvaluationProtocol.Version}.");
        }

        if (output.Error is { } error)
        {
            throw error.Kind switch
            {
                DotnetWatchEvaluationOutputErrorKind.ProtocolMismatch => new DotnetWatchEvaluationException(
                    DotnetWatchEvaluationFailureKind.ProtocolMismatch,
                    $"The evaluation adapter could not read a protocol version {DotnetWatchProjectEvaluationProtocol.Version} request."),
                DotnetWatchEvaluationOutputErrorKind.RequestTooLarge or DotnetWatchEvaluationOutputErrorKind.ResponseTooLarge => new DotnetWatchEvaluationException(
                    DotnetWatchEvaluationFailureKind.LimitExceeded,
                    $"The evaluation {(error.Kind == DotnetWatchEvaluationOutputErrorKind.RequestTooLarge ? "request" : "response")} exceeds the protocol's size limit."),
                DotnetWatchEvaluationOutputErrorKind.TooManyProjects => new DotnetWatchEvaluationException(
                    DotnetWatchEvaluationFailureKind.LimitExceeded,
                    $"The evaluated graph has more than {DotnetWatchProjectEvaluationProtocol.MaxProjects} projects."),
                DotnetWatchEvaluationOutputErrorKind.TooManyImports => new DotnetWatchEvaluationException(
                    DotnetWatchEvaluationFailureKind.LimitExceeded,
                    $"The evaluated graph reads more than {DotnetWatchProjectEvaluationProtocol.MaxImports} files."),
                _ => new DotnetWatchEvaluationException(
                    DotnetWatchEvaluationFailureKind.AdapterFailed,
                    $"The evaluation adapter failed with {error.ExceptionType ?? "an unknown error"}."),
            };
        }

        return output;
    }

    /// <summary>
    /// Serializes the adapter's input.
    /// </summary>
    /// <exception cref="DotnetWatchEvaluationException">The input exceeds the protocol's limit.</exception>
    internal static string WriteInput(DotnetWatchEvaluationInput input)
    {
        var json = JsonSerializer.Serialize(input, DotnetWatchProjectEvaluationJsonContext.Default.DotnetWatchEvaluationInput);
        if (Encoding.UTF8.GetByteCount(json) > DotnetWatchProjectEvaluationProtocol.MaxRequestBytes)
        {
            throw new DotnetWatchEvaluationException(
                DotnetWatchEvaluationFailureKind.LimitExceeded,
                $"The evaluation request exceeds {DotnetWatchProjectEvaluationProtocol.MaxRequestBytes} bytes.");
        }

        return json;
    }

    private static DotnetWatchEvaluationRequest ValidateRequest(DotnetWatchEvaluationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Roots is not { Count: > 0 } || request.Roots.Any(static root => !Path.IsPathFullyQualified(root ?? string.Empty)))
        {
            throw new ArgumentException("An evaluation request needs at least one root, as a full path.", nameof(request));
        }

        if (string.IsNullOrEmpty(request.WorkingDirectory) || !Path.IsPathFullyQualified(request.WorkingDirectory) ||
            string.IsNullOrEmpty(request.SdkSelectionDirectory) || !Path.IsPathFullyQualified(request.SdkSelectionDirectory))
        {
            throw new ArgumentException("An evaluation request needs full paths for its working and SDK selection directories.", nameof(request));
        }

        var properties = request.Properties ?? new Dictionary<string, string>();
        if ((request.Configuration is not null && properties.Keys.Any(static name => name.Equals("Configuration", StringComparison.OrdinalIgnoreCase))) ||
            (request.TargetFramework is not null && properties.Keys.Any(static name => name.Equals("TargetFramework", StringComparison.OrdinalIgnoreCase))))
        {
            throw new ArgumentException("An evaluation request passes the configuration and target framework once, not also as properties.", nameof(request));
        }

        // Aspire's ordinary builds pass build environments to project files only, so there is no ordinary context in which
        // a file-based app gets properties.
        if (request.Context == DotnetWatchEvaluationContext.Ordinary &&
            properties.Count > 0 &&
            request.Roots.Any(static root => root.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)))
        {
            throw new ArgumentException("In the ordinary context, file-based apps take no properties.", nameof(request));
        }

        return request with
        {
            // The roots keep the caller's spelling, which is the path that the build uses. Spellings of one physical
            // project are one root, the first one, as in the coordinated build (DotnetProjectBuildResource.AddProject).
            Roots = [.. request.Roots.Select(DotnetWatchProjectGraph.GetBuildPath).DistinctBy(DotnetWatchProjectGraph.Normalize, DotnetWatchProjectGraph.PathComparer)],
            WorkingDirectory = DotnetWatchProjectGraph.Normalize(request.WorkingDirectory),
            SdkSelectionDirectory = DotnetWatchProjectGraph.Normalize(request.SdkSelectionDirectory),
            Properties = properties,
            RemovedEnvironmentVariables = request.RemovedEnvironmentVariables ?? [],
        };
    }

    private (string AdapterPath, string SdkQueryPath) LocateAdapter()
    {
        if (_watchHostDirectory is null)
        {
            throw new DotnetWatchEvaluationException(
                DotnetWatchEvaluationFailureKind.AdapterMissing,
                $"The AppHost does not record where the .NET watch host is ('{DotnetWatchToolResolver.WatchHostDirectoryMetadataKey}' metadata), so the evaluation adapter that ships with it cannot be found.");
        }

        var adapterPath = Path.Combine(_watchHostDirectory, DotnetWatchProjectEvaluationProtocol.AssemblyFileName);
        var sdkQueryPath = Path.Combine(_watchHostDirectory, DotnetWatchProjectEvaluationProtocol.SdkQueryProjectFileName);
        foreach (var path in new[] { adapterPath, sdkQueryPath })
        {
            if (!File.Exists(path))
            {
                throw new DotnetWatchEvaluationException(
                    DotnetWatchEvaluationFailureKind.AdapterMissing,
                    $"The evaluation adapter file '{path}' does not exist.",
                    path);
            }
        }

        return (adapterPath, sdkQueryPath);
    }

    // MSBuild property names are case-insensitive, while environment variable names are case-sensitive except on Windows.
    // A passed property that the environment also has in another casing reaches MSBuild twice, and which value MSBuild
    // takes is not defined, so the watcher's build context is unknown. Names that are not valid property names never
    // become properties (in the watcher's context) or fail the build (as global properties).
    private static void CheckPropertyNames(DotnetWatchEvaluationRequest request, Dictionary<string, string> environment)
    {
        var passedNames = request.GetPassedEnvironmentVariables().Select(static variable => variable.Key).ToList();

        if (passedNames.FirstOrDefault(static name => !PropertyNameRegex().IsMatch(name)) is { } invalid)
        {
            throw new DotnetWatchEvaluationException(
                DotnetWatchEvaluationFailureKind.UnsupportedBuildEnvironment,
                $"The build property name '{invalid}' is not a valid MSBuild property name.");
        }

        var ambiguous = passedNames
            .GroupBy(static name => name, StringComparer.OrdinalIgnoreCase)
            .Where(static group => group.Count() > 1)
            .SelectMany(static group => group)
            .ToList();
        if (request.Context == DotnetWatchEvaluationContext.Watcher && !OperatingSystem.IsWindows())
        {
            ambiguous.AddRange(passedNames.SelectMany(name => environment.Keys.Where(variable =>
                variable.Equals(name, StringComparison.OrdinalIgnoreCase) && !variable.Equals(name, StringComparison.Ordinal))));
        }

        if (ambiguous.Count > 0)
        {
            throw new DotnetWatchEvaluationException(
                DotnetWatchEvaluationFailureKind.UnsupportedBuildEnvironment,
                $"The build properties or environment variables {string.Join(", ", ambiguous.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Select(static name => $"'{name}'"))} differ only in case; MSBuild property names are case-insensitive.");
        }
    }

    private async Task<DotnetWatchSdkSelection> GetSdkAsync(
        DotnetWatchEvaluationRequest request,
        Dictionary<string, string> environment,
        string sdkQueryPath,
        CancellationToken cancellationToken)
    {
        var dotnetExecutablePath = request.DotnetExecutablePath is { Length: > 0 } path ? path : "dotnet";

        // Requests with the same key share one query, which has its own timeout, so a caller's cancellation stops only its
        // own wait. A failed query is not kept: the installation or global.json can be fixed while the AppHost runs.
        var key = CreateSdkSelectionKey(dotnetExecutablePath, request.SdkSelectionDirectory, environment);
        var sdk = await QueryAsync().ConfigureAwait(false);
        if (FindMissingSdkFile(sdk) is not null)
        {
            // An update can remove the SDK of a kept selection while the AppHost runs, and `dotnet` then selects another
            // one. CheckSdk reports the files that the second answer still lacks.
            _sdkSelections.Forget(key, sdk);
            sdk = await QueryAsync().ConfigureAwait(false);
        }

        return sdk;

        Task<DotnetWatchSdkSelection> QueryAsync() => _sdkSelections.GetAsync(
            key,
            () => QuerySdkAsync(dotnetExecutablePath, request.SdkSelectionDirectory, environment, sdkQueryPath),
            cancellationToken);
    }

    // `dotnet` selects the SDK from the nearest global.json above its working directory, and the environment can change
    // the selection (for example DOTNET_ROOT or the PATH that finds `dotnet`), so the key includes the global.json's path
    // and content and every variable, hashed, as in DotnetSdkVersionProbe.
    private static string CreateSdkSelectionKey(string dotnetExecutablePath, string sdkSelectionDirectory, Dictionary<string, string> environment)
    {
        var globalJson = "<none>";
        if (DotnetSdkVersionProbe.FindNearestGlobalJson(sdkSelectionDirectory) is { } globalJsonPath)
        {
            try
            {
                var content = XxHash3.HashToUInt64(File.ReadAllBytes(globalJsonPath));
                globalJson = $"{globalJsonPath}\0{content.ToString("X16", CultureInfo.InvariantCulture)}";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The query reports what `dotnet` makes of it; an unreadable file is not cached under a stale key.
                globalJson = $"{globalJsonPath}\0{Guid.NewGuid():N}";
            }
        }

        var hash = new XxHash3();
        Span<byte> length = stackalloc byte[sizeof(int)];
        foreach (var (name, value) in environment.OrderBy(static variable => variable.Key, StringComparer.Ordinal))
        {
            foreach (var text in new[] { name, value })
            {
                var bytes = Encoding.UTF8.GetBytes(text);
                BinaryPrimitives.WriteInt32LittleEndian(length, bytes.Length);
                hash.Append(length);
                hash.Append(bytes);
            }
        }

        return $"{dotnetExecutablePath}\0{globalJson}\0{Convert.ToHexString(hash.GetCurrentHash())}";
    }

    // `dotnet msbuild <project without content> -getProperty:...` prints, for example:
    //   {
    //     "Properties": {
    //       "MSBuildToolsPath": "/usr/local/share/dotnet/sdk/10.0.405",
    //       "DOTNET_HOST_PATH": "/usr/local/share/dotnet/dotnet"
    //     }
    //   }
    // MSBuildToolsPath is the folder of the MSBuild that the CLI runs, which is the selected SDK's, and the CLI always sets
    // DOTNET_HOST_PATH to the dotnet executable that runs it
    // (https://github.com/dotnet/dotnet/blob/d203efbcc95e6e682202de9bfe890a1bfd20a3f9/src/sdk/src/Cli/Microsoft.DotNet.Cli.Utils/MSBuildForwardingAppWithoutLogging.cs#L335-L343).
    // -noAutoResponse keeps response files near the query project out, and without the MSBuild server (which SDK 11 starts
    // by default) and node reuse the query leaves no process behind.
    //
    // The query reads nothing, so its standard input is not redirected, as for this package's other `dotnet` queries
    // (DotnetCliToolSdkVersionProvider, DotnetWatchRuntimeInventory): input written for it would race the exit of a `dotnet`
    // that fails at once (a global.json that pins a missing SDK fails within milliseconds), and the failed write would
    // replace the failure. Its standard error is passed on: it is the .NET host's and MSBuild's own report about selecting
    // the SDK and loading a project without content, for example:
    //   A compatible .NET SDK was not found.
    //   Requested SDK version: 99.0.100
    //   global.json file: /src/app/global.json
    private async Task<DotnetWatchSdkSelection> QuerySdkAsync(
        string dotnetExecutablePath,
        string sdkSelectionDirectory,
        Dictionary<string, string> environment,
        string sdkQueryPath)
    {
        var queryEnvironment = new Dictionary<string, string>(environment, environment.Comparer);
        foreach (var (name, value) in s_quietCliEnvironment)
        {
            queryEnvironment.TryAdd(name, value);
        }

        queryEnvironment["MSBUILDUSESERVER"] = "0";
        queryEnvironment["MSBUILDDISABLENODEREUSE"] = "1";

        var (exitCode, lines, errorLines) = await RunAsync(
            new ProcessSpec(dotnetExecutablePath)
            {
                WorkingDirectory = sdkSelectionDirectory,
                ArgumentList =
                [
                    "msbuild", sdkQueryPath, "-nologo", "-noAutoResponse", "-v:q",
                    "-getProperty:MSBuildToolsPath", "-getProperty:DOTNET_HOST_PATH",
                ],
                EnvironmentVariables = queryEnvironment,
                InheritEnv = false,
                ResolveExecutablePath = !Path.IsPathRooted(dotnetExecutablePath),
            },
            MaxSdkQueryOutputChars,
            MaxSdkQueryErrorLines,
            _sdkQueryTimeout,
            DotnetWatchEvaluationFailureKind.SdkResolutionFailed,
            "SDK query",
            CancellationToken.None).ConfigureAwait(false);

        var globalJson = DotnetSdkVersionProbe.FindNearestGlobalJson(sdkSelectionDirectory);
        var location = globalJson ?? sdkSelectionDirectory;
        var report = errorLines.Count > 0 ? Environment.NewLine + string.Join(Environment.NewLine, errorLines) : string.Empty;
        if (exitCode != 0)
        {
            throw new DotnetWatchEvaluationException(
                DotnetWatchEvaluationFailureKind.SdkResolutionFailed,
                $"'{dotnetExecutablePath}' could not select a .NET SDK in '{sdkSelectionDirectory}'{(globalJson is null ? string.Empty : $" (global.json '{globalJson}')")}; it exited with code {exitCode.ToString(CultureInfo.InvariantCulture)}.{report}",
                location);
        }

        try
        {
            using var document = MSBuildQueryOutput.Parse(string.Join('\n', lines));
            var properties = document.RootElement.GetProperty("Properties");
            var sdkDirectory = DotnetWatchProjectGraph.Normalize(properties.GetProperty("MSBuildToolsPath").GetString()!);
            var resolvedDotnetExecutablePath = DotnetWatchProjectGraph.Normalize(properties.GetProperty("DOTNET_HOST_PATH").GetString()!);
            return new(sdkDirectory, resolvedDotnetExecutablePath, Path.GetFileName(sdkDirectory));
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or ArgumentException or NullReferenceException)
        {
            throw new DotnetWatchEvaluationException(
                DotnetWatchEvaluationFailureKind.SdkResolutionFailed,
                $"'{dotnetExecutablePath}' did not report the .NET SDK that it selects in '{sdkSelectionDirectory}'.{report}",
                location);
        }
    }

    // Returns the first of the SDK's files that running the adapter on its MSBuild needs and that does not exist.
    private static string? FindMissingSdkFile(DotnetWatchSdkSelection sdk) =>
        new[] { "MSBuild.dll", "MSBuild.runtimeconfig.json", "MSBuild.deps.json", "Microsoft.Build.dll" }
            .FirstOrDefault(file => !File.Exists(Path.Combine(sdk.Directory, file)));

    private static void CheckSdk(DotnetWatchSdkSelection sdk, Dictionary<string, string> environment)
    {
        // The adapter targets the oldest SDK major whose watcher Aspire ships and runs on the SDK's runtime; on an older
        // runtime the .NET host fails before the adapter starts.
        var dot = sdk.Version.IndexOf('.');
        if (dot <= 0 || !int.TryParse(sdk.Version.AsSpan(0, dot), NumberStyles.None, CultureInfo.InvariantCulture, out var major))
        {
            throw new DotnetWatchEvaluationException(
                DotnetWatchEvaluationFailureKind.SdkResolutionFailed,
                $"The selected .NET SDK folder '{sdk.Directory}' is not named after an SDK version.",
                sdk.Directory);
        }

        if (major < MinimumSdkMajor)
        {
            throw new DotnetWatchEvaluationException(
                DotnetWatchEvaluationFailureKind.UnsupportedSdk,
                $"The projects select the .NET SDK {sdk.Version}, and Aspire evaluates projects for watching with .NET SDK {MinimumSdkMajor.ToString(CultureInfo.InvariantCulture)} or later.",
                sdk.Version);
        }

        if (FindMissingSdkFile(sdk) is { } missingFile)
        {
            throw new DotnetWatchEvaluationException(
                DotnetWatchEvaluationFailureKind.SdkResolutionFailed,
                $"The selected .NET SDK '{sdk.Directory}' has no '{missingFile}'.",
                sdk.Directory);
        }

        // MSBuild applies the SDK's MSBuild.rsp to every command-line build; evaluation in-process applies no response files.
        if (File.Exists(Path.Combine(sdk.Directory, "MSBuild.rsp")))
        {
            throw new DotnetWatchEvaluationException(
                DotnetWatchEvaluationFailureKind.UnsupportedBuildEnvironment,
                $"The selected .NET SDK has the response file '{Path.Combine(sdk.Directory, "MSBuild.rsp")}', which evaluation does not apply.",
                Path.Combine(sdk.Directory, "MSBuild.rsp"));
        }

        // The .NET CLI binds MSBuild to the SDK it runs from unless these variables point elsewhere: MSBuildSDKsPath and
        // MSBuildExtensionsPath are kept when they are set
        // (https://github.com/dotnet/dotnet/blob/d203efbcc95e6e682202de9bfe890a1bfd20a3f9/src/sdk/src/Cli/Microsoft.DotNet.Cli.Utils/MSBuildForwardingAppWithoutLogging.cs#L310-L322),
        // MSBuild finds its toolset through MSBUILD_EXE_PATH, and the .NET SDK resolver resolves Microsoft.NET.Sdk from the
        // DOTNET_MSBUILD_SDK_RESOLVER_* overrides. The adapter binds all of them to the selected SDK, so it can model a
        // build only where they already point there. The CLI always sets DOTNET_HOST_PATH itself.
        var sdksDirectory = Path.Combine(sdk.Directory, "Sdks");
        var expectedPaths = new (string Name, string Expected)[]
        {
            ("MSBUILD_EXE_PATH", Path.Combine(sdk.Directory, "MSBuild.dll")),
            ("MSBuildSDKsPath", sdksDirectory),
            ("MSBuildExtensionsPath", sdk.Directory),
            ("DOTNET_MSBUILD_SDK_RESOLVER_CLI_DIR", Path.GetDirectoryName(sdk.DotnetExecutablePath)!),
            ("DOTNET_MSBUILD_SDK_RESOLVER_SDKS_DIR", sdksDirectory),
        };
        foreach (var (name, expected) in expectedPaths)
        {
            if (environment.TryGetValue(name, out var value) && value.Length > 0 &&
                (!Path.IsPathFullyQualified(value) || !DotnetWatchProjectGraph.PathComparer.Equals(DotnetWatchProjectGraph.Normalize(value), DotnetWatchProjectGraph.Normalize(expected))))
            {
                throw RedirectedSdk(name, sdk);
            }
        }

        if (environment.TryGetValue("DOTNET_MSBUILD_SDK_RESOLVER_SDKS_VER", out var version) && version.Length > 0 && version != sdk.Version)
        {
            throw RedirectedSdk("DOTNET_MSBUILD_SDK_RESOLVER_SDKS_VER", sdk);
        }

        static DotnetWatchEvaluationException RedirectedSdk(string name, DotnetWatchSdkSelection sdk) =>
            new(
                DotnetWatchEvaluationFailureKind.UnsupportedBuildEnvironment,
                $"The environment variable '{name}' points MSBuild away from the selected .NET SDK '{sdk.Directory}'.",
                name);
    }

    private async Task<DotnetWatchEvaluationOutput> RunAdapterAsync(
        DotnetWatchEvaluationRequest request,
        Dictionary<string, string> environment,
        DotnetWatchSdkSelection sdk,
        string adapterPath,
        CancellationToken cancellationToken)
    {
        var input = WriteInput(new(DotnetWatchProjectEvaluationProtocol.Version, request, sdk));

        // The adapter reads its standard input to the end before it exits (EvaluationAdapter.ReadInput), so writing the
        // request cannot race its exit. Its standard error is dropped: it can contain property values.
        var (exitCode, lines, _) = await RunAsync(
            new ProcessSpec(sdk.DotnetExecutablePath)
            {
                WorkingDirectory = request.WorkingDirectory,
                ArgumentList =
                [
                    "exec",
                    "--runtimeconfig", Path.Combine(sdk.Directory, "MSBuild.runtimeconfig.json"),
                    "--depsfile", Path.Combine(sdk.Directory, "MSBuild.deps.json"),
                    adapterPath,
                ],
                EnvironmentVariables = environment,
                InheritEnv = false,
                StandardInputContent = input,
            },
            DotnetWatchProjectEvaluationProtocol.MaxResponseBytes,
            maxErrorLines: 0,
            _evaluationTimeout,
            DotnetWatchEvaluationFailureKind.AdapterFailed,
            "evaluation adapter",
            cancellationToken).ConfigureAwait(false);

        return ReadOutput(lines, exitCode);
    }

    // Runs a process to completion and returns its standard output lines and the first maxErrorLines non-empty lines of
    // its standard error (0 drops standard error). Output beyond maxOutputChars, the timeout, and cancellation end the
    // process tree.
    private static async Task<(int ExitCode, IReadOnlyList<string> Lines, IReadOnlyList<string> ErrorLines)> RunAsync(
        ProcessSpec spec,
        int maxOutputChars,
        int maxErrorLines,
        TimeSpan timeout,
        DotnetWatchEvaluationFailureKind failureKind,
        string description,
        CancellationToken cancellationToken)
    {
        // Each kept standard error line is cut to this length, so a few lines cannot make a long message.
        const int maxErrorLineLength = 512;
        var lines = new List<string>();
        var errorLines = new List<string>();
        var outputChars = 0;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var exceeded = false;
        Process? process = null;
        var runSpec = new ProcessSpec(spec.ExecutablePath)
        {
            WorkingDirectory = spec.WorkingDirectory,
            ArgumentList = spec.ArgumentList,
            EnvironmentVariables = spec.EnvironmentVariables,
            InheritEnv = spec.InheritEnv,
            ResolveExecutablePath = spec.ResolveExecutablePath,
            StandardInputContent = spec.StandardInputContent,
            ThrowOnNonZeroReturnCode = false,
            RetainedOutputLineCount = 0,
            KillEntireProcessTree = true,
            OnStart = processId =>
            {
                try
                {
                    process = Process.GetProcessById(processId);
                }
                catch (ArgumentException)
                {
                    // It already exited.
                }
            },
            OnOutputData = line =>
            {
                lock (lines)
                {
                    outputChars += line.Length;
                    if (outputChars > maxOutputChars)
                    {
                        exceeded = true;
                        stop.Cancel();
                        return;
                    }

                    lines.Add(line);
                }
            },
            OnErrorData = line =>
            {
                lock (errorLines)
                {
                    if (errorLines.Count < maxErrorLines && !string.IsNullOrWhiteSpace(line))
                    {
                        errorLines.Add(line.Length > maxErrorLineLength ? line[..maxErrorLineLength] : line);
                    }
                }
            },
        };

        Task<ProcessResult> result;
        IAsyncDisposable disposable;
        try
        {
            (result, disposable) = ProcessUtil.Run(runSpec);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or FileNotFoundException or DirectoryNotFoundException)
        {
            throw new DotnetWatchEvaluationException(failureKind, $"The {description} could not start '{spec.ExecutablePath}'.", spec.ExecutablePath, ex);
        }

        await using (disposable.ConfigureAwait(false))
        {
            using (process)
            {
                stop.CancelAfter(timeout);
                try
                {
                    var exitCode = (await result.WaitAsync(stop.Token).ConfigureAwait(false)).ExitCode;
                    lock (lines)
                    {
                        lock (errorLines)
                        {
                            return (exitCode, [.. lines], [.. errorLines]);
                        }
                    }
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                    KillProcessTree(process);
                    cancellationToken.ThrowIfCancellationRequested();
                    throw exceeded
                        ? new DotnetWatchEvaluationException(
                            DotnetWatchEvaluationFailureKind.LimitExceeded,
                            $"The {description} wrote more than {maxOutputChars.ToString(CultureInfo.InvariantCulture)} characters.")
                        : new DotnetWatchEvaluationException(
                            DotnetWatchEvaluationFailureKind.TimedOut,
                            $"The {description} did not finish within {timeout.TotalSeconds.ToString(CultureInfo.InvariantCulture)} seconds.");
                }
                catch (IOException ex)
                {
                    throw new DotnetWatchEvaluationException(failureKind, $"The {description} could not exchange its data.", inner: ex);
                }
            }
        }
    }

    // ProcessUtil's disposal interrupts the root process first; when the adapter is gone, a .NET CLI process that it
    // started for a file-based app would keep running, so the whole tree is killed right away.
    private static void KillProcessTree(Process? process)
    {
        try
        {
            if (process is not null && !process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            // It exited concurrently.
        }
    }

    // MSBuild applies the Directory.Build.rsp found from the directory of the project that a command line builds (or of
    // the solution), not of its references, and evaluation in-process applies none. The roots, at the paths that the
    // build uses, and the directory in which the build starts are checked.
    private static DotnetWatchProjectGraphResult AddResponseFileIssues(DotnetWatchProjectGraphResult graph, DotnetWatchEvaluationRequest request)
    {
        var workingDirectoryResponseFile = FindResponseFile(request.WorkingDirectory);
        var projects = new Dictionary<string, DotnetWatchProjectNode>(graph.Projects, DotnetWatchProjectGraph.PathComparer);
        foreach (var root in request.Roots)
        {
            var responseFiles = new[] { FindResponseFile(Path.GetDirectoryName(root)!), workingDirectoryResponseFile }
                .OfType<string>()
                .Distinct(DotnetWatchProjectGraph.PathComparer)
                .ToList();
            if (responseFiles.Count > 0)
            {
                var identity = DotnetWatchProjectGraph.Normalize(root);
                projects[identity] = projects[identity] with
                {
                    Issues = [.. projects[identity].Issues, .. responseFiles.Select(static file => new DotnetWatchProjectIssue(DotnetWatchProjectIssueKind.ResponseFile, File: file))],
                };
            }
        }

        return graph with { Projects = projects };

        static string? FindResponseFile(string directory)
        {
            for (var current = new DirectoryInfo(directory); current is not null; current = current.Parent)
            {
                var path = Path.Combine(current.FullName, "Directory.Build.rsp");
                if (File.Exists(path))
                {
                    return path;
                }
            }

            return null;
        }
    }

    /// <summary>
    /// The oldest SDK major whose projects the adapter can evaluate.
    /// </summary>
    internal const int MinimumSdkMajor = 10;

    // An MSBuild property name: a letter or underscore, then letters, digits, underscores, or hyphens.
    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_-]*$")]
    private static partial Regex PropertyNameRegex();
}

/// <summary>
/// Why a request's roots cannot be evaluated at all.
/// </summary>
internal enum DotnetWatchEvaluationFailureKind
{
    /// <summary>
    /// The evaluation adapter is not next to the watch host, or the AppHost records no watch host.
    /// </summary>
    AdapterMissing,

    /// <summary>
    /// <c>dotnet</c> could not select an SDK where the build starts, or did not say which one it selected.
    /// </summary>
    SdkResolutionFailed,

    /// <summary>
    /// The selected SDK is older than <see cref="DotnetWatchProjectEvaluator.MinimumSdkMajor"/>.
    /// </summary>
    UnsupportedSdk,

    /// <summary>
    /// The environment or SDK makes builds behave in a way that evaluation cannot model: build property names that
    /// differ only in case or are not valid, variables that point MSBuild at another SDK, or the SDK's <c>MSBuild.rsp</c>.
    /// </summary>
    UnsupportedBuildEnvironment,

    /// <summary>
    /// The evaluation adapter could not start, crashed, or ended without a response.
    /// </summary>
    AdapterFailed,

    /// <summary>
    /// The evaluation adapter speaks another protocol version.
    /// </summary>
    ProtocolMismatch,

    /// <summary>
    /// The request, the response, or the graph exceeds the protocol's limits.
    /// </summary>
    LimitExceeded,

    /// <summary>
    /// The SDK query or the evaluation did not finish in time.
    /// </summary>
    TimedOut,

    /// <summary>
    /// The adapter's response is not a complete graph of the request's roots.
    /// </summary>
    InvalidResponse,
}

/// <summary>
/// A request's roots cannot be evaluated at all. The message contains paths, names, SDK versions, and error codes, never
/// property values.
/// </summary>
internal sealed class DotnetWatchEvaluationException(
    DotnetWatchEvaluationFailureKind kind,
    string message,
    string? location = null,
    Exception? inner = null)
    : DistributedApplicationException(message, inner!)
{
    /// <summary>
    /// Gets why the roots cannot be evaluated.
    /// </summary>
    public DotnetWatchEvaluationFailureKind Kind { get; } = kind;

    /// <summary>
    /// Gets where the problem is, when there is one place: a file, a folder, an SDK version, or a variable name.
    /// </summary>
    public string? Location { get; } = location;
}
