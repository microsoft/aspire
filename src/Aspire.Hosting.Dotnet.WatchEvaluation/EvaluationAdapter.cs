// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.ObjectModel;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Aspire.Shared.DotnetWatch;

namespace Aspire.Hosting.Dotnet.WatchEvaluation;

/// <summary>
/// Reads the request, binds the selected SDK's MSBuild, evaluates, and writes the response.
/// </summary>
internal static class EvaluationAdapter
{
    /// <summary>
    /// The environment variables through which the adapter binds MSBuild, its SDK resolvers, and the SDK resolver of the
    /// .NET SDK to the selected SDK, as the .NET CLI does for the MSBuild it runs.
    /// </summary>
    /// <remarks>
    /// The CLI sets <c>MSBuildExtensionsPath</c>, <c>MSBuildSDKsPath</c>, and <c>DOTNET_HOST_PATH</c>
    /// (<see href="https://github.com/dotnet/dotnet/blob/d203efbcc95e6e682202de9bfe890a1bfd20a3f9/src/sdk/src/Cli/Microsoft.DotNet.Cli.Utils/MSBuildForwardingAppWithoutLogging.cs#L326-L343"/>);
    /// <c>MSBUILD_EXE_PATH</c> is where MSBuild looks for its toolset when it runs in a process that is not MSBuild, and the
    /// <c>DOTNET_MSBUILD_SDK_RESOLVER_*</c> variables make the .NET SDK resolver resolve <c>Microsoft.NET.Sdk</c> from the
    /// selected SDK instead of looking for one from each project's directory
    /// (<see href="https://github.com/dotnet/dotnet/blob/d203efbcc95e6e682202de9bfe890a1bfd20a3f9/src/sdk/src/Resolvers/Microsoft.DotNet.MSBuildSdkResolver/MSBuildSdkResolver.cs#L186-L199"/>).
    /// The .NET CLI processes that evaluate file-based apps run without them, so the CLI sets its own.
    /// </remarks>
    public static IReadOnlyList<string> SdkBindingVariables { get; } =
    [
        "MSBUILD_EXE_PATH", "MSBuildSDKsPath", "MSBuildExtensionsPath", "DOTNET_HOST_PATH",
        "DOTNET_MSBUILD_SDK_RESOLVER_CLI_DIR", "DOTNET_MSBUILD_SDK_RESOLVER_SDKS_DIR", "DOTNET_MSBUILD_SDK_RESOLVER_SDKS_VER",
    ];

    /// <summary>
    /// Evaluates the request read from <paramref name="input"/>, or returns why it cannot.
    /// </summary>
    public static DotnetWatchEvaluationOutput Run(Stream input)
    {
        DotnetWatchEvaluationInput? request;
        try
        {
            if (ReadInput(input) is not { } bytes)
            {
                return Error(DotnetWatchEvaluationOutputErrorKind.RequestTooLarge);
            }

            request = JsonSerializer.Deserialize(bytes, DotnetWatchProjectEvaluationJsonContext.Default.DotnetWatchEvaluationInput);
        }
        catch (JsonException)
        {
            return Error(DotnetWatchEvaluationOutputErrorKind.ProtocolMismatch);
        }

        if (Validate(request) is not { } validated)
        {
            return Error(DotnetWatchEvaluationOutputErrorKind.ProtocolMismatch);
        }

        try
        {
            BindSdk(validated);
            return Evaluate(validated);
        }
        catch (ProtocolLimitException ex)
        {
            return Error(ex.Kind);
        }
        catch (Exception ex)
        {
            // Only the type: messages of MSBuild and SDK exceptions can contain property values.
            return Error(DotnetWatchEvaluationOutputErrorKind.UnexpectedException, ex.GetType().FullName);
        }
    }

    /// <summary>
    /// Writes <paramref name="output"/> as one line, or a <see cref="DotnetWatchEvaluationOutputErrorKind.ResponseTooLarge"/>
    /// error when it exceeds the protocol's limit.
    /// </summary>
    public static void WriteOutput(Stream stream, DotnetWatchEvaluationOutput output)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(output, DotnetWatchProjectEvaluationJsonContext.Default.DotnetWatchEvaluationOutput);
        if (bytes.Length > DotnetWatchProjectEvaluationProtocol.MaxResponseBytes)
        {
            bytes = JsonSerializer.SerializeToUtf8Bytes(
                Error(DotnetWatchEvaluationOutputErrorKind.ResponseTooLarge),
                DotnetWatchProjectEvaluationJsonContext.Default.DotnetWatchEvaluationOutput);
        }

        stream.Write(bytes);
        stream.WriteByte((byte)'\n');
        stream.Flush();
    }

    // Returns null for a request of another version or without the values that every request has. The JSON source
    // generator sets init-only properties that the JSON omits to null instead of their initializers, so the optional
    // collections get their defaults here.
    private static DotnetWatchEvaluationInput? Validate(DotnetWatchEvaluationInput? input)
    {
        if (input is not { Version: DotnetWatchProjectEvaluationProtocol.Version, Request: { } request, Sdk: { } sdk } ||
            request.Roots is not { Count: > 0 } roots ||
            roots.Any(static root => !Path.IsPathFullyQualified(root ?? string.Empty)) ||
            string.IsNullOrEmpty(request.WorkingDirectory) ||
            string.IsNullOrEmpty(sdk.Directory) ||
            string.IsNullOrEmpty(sdk.DotnetExecutablePath) ||
            string.IsNullOrEmpty(sdk.Version))
        {
            return null;
        }

        return input with
        {
            Request = request with
            {
                Properties = request.Properties ?? ReadOnlyDictionary<string, string>.Empty,
                RemovedEnvironmentVariables = request.RemovedEnvironmentVariables ?? [],
            },
        };
    }

    // Returns null when the request exceeds the protocol's limit. The input is read to its end even then: a client that is
    // still writing when this process exits gets a broken pipe instead of the response that explains the failure. The
    // request is followed by a line terminator, which the limit does not count. A UTF-8 byte order mark is skipped: a
    // client's stream writer can emit one, and the JSON reader rejects it.
    private static byte[]? ReadInput(Stream input)
    {
        const int maxLineTerminatorBytes = 2;
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        var tooLarge = false;
        int count;
        while ((count = input.Read(chunk)) > 0)
        {
            tooLarge |= buffer.Length + count > DotnetWatchProjectEvaluationProtocol.MaxRequestBytes + maxLineTerminatorBytes;
            if (!tooLarge)
            {
                buffer.Write(chunk, 0, count);
            }
        }

        var bytes = buffer.ToArray();
        var length = bytes.Length;
        while (length > 0 && bytes[length - 1] is (byte)'\n' or (byte)'\r')
        {
            length--;
        }

        if (tooLarge || length > DotnetWatchProjectEvaluationProtocol.MaxRequestBytes)
        {
            return null;
        }

        return bytes is [0xEF, 0xBB, 0xBF, ..] ? bytes[3..length] : bytes[..length];
    }

    // MSBuild reads these when it first locates its toolset and SDK resolvers, so they are set before any MSBuild type is
    // used (Evaluate is a separate method for that reason). The caller's removed variables are removed here too, so the
    // evaluation cannot see them even if a client forgot to remove them from this process's environment. Removal applies
    // only to inherited values: the passed values are then set again, as in the client's environment, so a name that is
    // both removed and passed (for example Configuration) keeps its passed value.
    private static void BindSdk(DotnetWatchEvaluationInput input)
    {
        foreach (var name in input.Request.RemovedEnvironmentVariables)
        {
            Environment.SetEnvironmentVariable(name, null);
        }

        foreach (var (name, value) in input.Request.GetPassedEnvironmentVariables())
        {
            Environment.SetEnvironmentVariable(name, value);
        }

        var sdkDirectory = Path.TrimEndingDirectorySeparator(input.Sdk.Directory);
        var sdksDirectory = Path.Combine(sdkDirectory, "Sdks");
        Environment.SetEnvironmentVariable("MSBUILD_EXE_PATH", Path.Combine(sdkDirectory, "MSBuild.dll"));
        Environment.SetEnvironmentVariable("MSBuildSDKsPath", sdksDirectory);
        Environment.SetEnvironmentVariable("MSBuildExtensionsPath", sdkDirectory);
        Environment.SetEnvironmentVariable("DOTNET_HOST_PATH", input.Sdk.DotnetExecutablePath);
        Environment.SetEnvironmentVariable("DOTNET_MSBUILD_SDK_RESOLVER_CLI_DIR", Path.GetDirectoryName(input.Sdk.DotnetExecutablePath));
        Environment.SetEnvironmentVariable("DOTNET_MSBUILD_SDK_RESOLVER_SDKS_DIR", sdksDirectory);
        Environment.SetEnvironmentVariable("DOTNET_MSBUILD_SDK_RESOLVER_SDKS_VER", input.Sdk.Version);

        // Evaluation starts no MSBuild nodes, but the .NET CLI processes that evaluate file-based apps must not leave
        // reusable nodes behind either.
        Environment.SetEnvironmentVariable("MSBUILDDISABLENODEREUSE", "1");

        // The NuGet SDK resolver stays enabled, as in `dotnet build`: projects that use MSBuild SDKs from NuGet packages
        // (for example MSTest.Sdk or Microsoft.Build.NoTargets) cannot be evaluated without it. It resolves a cached
        // package from the global packages folder and downloads one that is not cached
        // (https://github.com/dotnet/dotnet/blob/d203efbcc95e6e682202de9bfe890a1bfd20a3f9/src/nuget-client/src/NuGet.Core/Microsoft.Build.NuGetSdkResolver/NuGetSdkResolver.cs#L191-L212).
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static DotnetWatchEvaluationOutput Evaluate(DotnetWatchEvaluationInput input) =>
        new ProjectGraphEvaluator(input).Evaluate();

    private static DotnetWatchEvaluationOutput Error(DotnetWatchEvaluationOutputErrorKind kind, string? exceptionType = null) =>
        new(DotnetWatchProjectEvaluationProtocol.Version, Sdk: null, Imports: null, Projects: null, new(kind, exceptionType));
}

/// <summary>
/// The graph exceeds a limit of the protocol: it has too many projects, or its evaluations read too many files.
/// </summary>
internal sealed class ProtocolLimitException(DotnetWatchEvaluationOutputErrorKind kind) : Exception
{
    /// <summary>
    /// Gets the error that the response reports.
    /// </summary>
    public DotnetWatchEvaluationOutputErrorKind Kind { get; } = kind;
}
