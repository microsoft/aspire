// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using System.Text;
using Aspire.Cli.Utils;
using Aspire.Hosting;
using Aspire.Shared;
using Microsoft.Extensions.Logging;

namespace Aspire.Cli.DotNet;

/// <summary>
/// Applies the CLI's launch policy before creating processes with the shared factory.
/// </summary>
internal sealed class CliChildProcessFactory : IChildProcessFactory
{
    internal static IReadOnlyList<string> InvocationScopedEnvVarNames { get; } =
    [
        KnownConfigNames.CliAppHostSelectionOrigin
    ];

    // Strip ASPIRE_CLI_* identity overrides from every spawned process — both the isolated AppHost
    // run path and every non-isolated subprocess. These env vars are an in-process, parent-only test
    // affordance: a developer or test bench uses them to coerce the *current* CLI into pretending it
    // is a different channel/version/commit or to retarget its emitted nuget.config at a local proxy.
    // Letting them leak into child processes (apphost, dotnet, restore, peer probes) means any nested
    // `aspire` invocation inherits the parent's lie about its identity, which silently corrupts
    // `aspire doctor`, breaks peer probing, and undermines the "what is this binary actually" answer
    // we want callers to see on disk. See docs/specs/cli-identity-sidecar.md.
    //
    // Invocation-scoped values are stripped too so AppHost and build children cannot inherit them.
    // In both cases callers can still deliberately provide a value through
    // ChildProcessOptions.EnvironmentVariables (e.g. to a detached child CLI), which is applied after
    // filtering.
    //
    // Case-insensitive because ProcessStartInfo.Environment is case-sensitive on Unix, while the child
    // CLI reads these through case-insensitive configuration, so no differently-cased copy may survive.
    private static readonly HashSet<string> s_strippedEnvVarNames = new(
        [.. Acquisition.IdentityResolver.IdentityEnvVarNames, .. InvocationScopedEnvVarNames],
        StringComparer.OrdinalIgnoreCase);

    private readonly ChildProcessFactory _factory;
    private readonly ILogger<CliChildProcessFactory> _logger;

    public CliChildProcessFactory(IEnvironment environment, ITemporaryStorage temporaryStorage, ILogger<CliChildProcessFactory> logger)
    {
        _factory = new ChildProcessFactory(logger, temporaryStorage, environment.IsWindows());
        _logger = logger;
    }

    /// <inheritdoc />
    public IChildProcess Create(ProcessStartInfo startInfo, ChildProcessOptions options)
    {
        var logger = options.Logger ?? _logger;

        // `dotnet run --project AppHost.csproj -- <appHostArgs>` reaches this factory with the
        // forwarded AppHost arguments still attached, so redact past the separator before logging.
        // Direct AppHost launches have no separator at all and instead declare the boundary through
        // ChildProcessOptions.RedactedArgumentStartIndex. Batch shims carry cmd's command line in
        // Arguments, which has no reliable redaction boundary, so it is never logged verbatim.
        var loggableArgs = !string.IsNullOrEmpty(startInfo.Arguments)
            ? "[raw command arguments]"
            : options.RedactedArgumentStartIndex is { } redactedArgumentStartIndex
                ? AppHostArgumentRedactor.RedactFromToString(startInfo.ArgumentList, redactedArgumentStartIndex)
                : AppHostArgumentRedactor.RedactToString(startInfo.ArgumentList);
        logger.LogDebug("Running {FileName} in {WorkingDirectory} with args: {Args}", startInfo.FileName, startInfo.WorkingDirectory, loggableArgs);

        // Log only names: values can carry launch-profile secrets and tokens, and the CLI writes
        // Debug logs to disk by default even without --debug.
        if (options.EnvironmentVariables is { Count: > 0 } environmentVariables)
        {
            logger.LogDebug("{FileName} env overrides: {EnvKeys}", startInfo.FileName, string.Join(", ", environmentVariables.Keys));
        }

        // Every CLI child gets a hidden window and pinned output encodings, so decoding is stable
        // regardless of the ambient Console.OutputEncoding (e.g. on container hosts that leave it set
        // to ASCII). Console isolation and detachment then adjust the window in the shared factory.
        startInfo.CreateNoWindow = true;
        startInfo.StandardOutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);
        startInfo.StandardErrorEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

        var environmentVariableFilter = options.EnvironmentVariableFilter;
        return _factory.Create(startInfo, options with
        {
            Logger = logger,
            EnvironmentVariableFilter = name => s_strippedEnvVarNames.Contains(name) || environmentVariableFilter?.Invoke(name) == true
        });
    }
}
