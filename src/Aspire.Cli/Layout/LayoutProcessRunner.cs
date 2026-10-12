// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using System.Text;
using Aspire.Shared;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aspire.Cli.Layout;

/// <summary>
/// Runs processes using layout tools via an <see cref="IChildProcessFactory"/>.
/// </summary>
internal sealed class LayoutProcessRunner(IChildProcessFactory childProcessFactory)
{
    /// <inheritdoc />
    public async Task<(int ExitCode, string Output, string Error)> RunAsync(
        string toolPath,
        IEnumerable<string> arguments,
        string? workingDirectory = null,
        IDictionary<string, string>? environmentVariables = null,
        bool killOnParentExit = false,
        CancellationToken ct = default)
    {
        var outputBuilder = new StringBuilder();
        var errorBuilder = new StringBuilder();

        var options = new ChildProcessOptions
        {
            Logger = NullLogger.Instance,
            StandardOutputCallback = line => outputBuilder.AppendLine(line),
            StandardErrorCallback = line => errorBuilder.AppendLine(line),
            KillOnParentExit = killOnParentExit,
            Lifetime = ChildProcessLifetime.OwnedTree,
        };

        // Parent-death protection belongs to the shared guardian, not the helper's
        // event loop. In particular, a stopped or blocked helper cannot run a watchdog.
        await using var execution = childProcessFactory.Create(
            CreateStartInfo(toolPath, arguments, workingDirectory),
            options with { EnvironmentVariables = MergeEnvironment(baseEnvironment: null, environmentVariables) });

        if (!await execution.StartAsync(ct).ConfigureAwait(false))
        {
            throw new InvalidOperationException($"Failed to start process: {toolPath}");
        }

        var exitCode = await execution.WaitForExitAsync(ct).ConfigureAwait(false);

        return (exitCode, outputBuilder.ToString(), errorBuilder.ToString());
    }

    /// <inheritdoc />
    public async Task<IChildProcess> StartAsync(
        string toolPath,
        IEnumerable<string> arguments,
        string? workingDirectory = null,
        IDictionary<string, string>? environmentVariables = null,
        ChildProcessOptions? options = null,
        bool killOnParentExit = false)
    {
        var effectiveOptions = options ?? new ChildProcessOptions();
        effectiveOptions = effectiveOptions with
        {
            KillOnParentExit = effectiveOptions.KillOnParentExit || killOnParentExit,
            Lifetime = !effectiveOptions.Detached && effectiveOptions.Lifetime != ChildProcessLifetime.AppHost
                ? ChildProcessLifetime.OwnedTree
                : effectiveOptions.Lifetime,
            EnvironmentVariables = MergeEnvironment(effectiveOptions.EnvironmentVariables, environmentVariables)
        };

        var execution = childProcessFactory.Create(CreateStartInfo(toolPath, arguments, workingDirectory), effectiveOptions);

        // StartAsync returns a background execution handle. Its caller owns the lifetime and must
        // explicitly wait, kill, or dispose it; cancellation here would only abort launch setup,
        // not define how the background process should be stopped after it starts.
        try
        {
            if (!await execution.StartAsync(CancellationToken.None).ConfigureAwait(false))
            {
                throw new InvalidOperationException($"Failed to start process: {toolPath}");
            }
        }
        catch (Exception operationFailure)
        {
            // Launch can fail after allocating containment/pipes. Ownership has not been
            // handed to the caller yet, so the runner must clean up that partial execution.
            try
            {
                await execution.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception cleanupFailure)
            {
                throw new AggregateException(operationFailure, cleanupFailure);
            }
            throw;
        }

        return execution;
    }

    private static ProcessStartInfo CreateStartInfo(string toolPath, IEnumerable<string> arguments, string? workingDirectory)
        => new(toolPath, arguments) { WorkingDirectory = workingDirectory ?? Directory.GetCurrentDirectory() };

    private static Dictionary<string, string> MergeEnvironment(
        IReadOnlyDictionary<string, string>? baseEnvironment,
        IDictionary<string, string>? overrides)
    {
        var merged = baseEnvironment is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(baseEnvironment, StringComparer.Ordinal);
        if (overrides is not null)
        {
            foreach (var (name, value) in overrides)
            {
                merged[name] = value;
            }
        }

        return merged;
    }
}
