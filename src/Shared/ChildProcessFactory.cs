// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
#if ASPIRE_HOSTING_CORE
using Aspire.Shared;
#endif
using Microsoft.Extensions.Logging;

#if ASPIRE_HOSTING_CORE
namespace Aspire.Hosting.Internal;
#else
namespace Aspire.Shared;
#endif

/// <summary>
/// Creates configured child processes without starting them.
/// </summary>
internal interface IChildProcessFactory
{
    /// <summary>
    /// Creates a child process from a command and its launch options.
    /// </summary>
    /// <param name="startInfo">
    /// The command line, working directory, environment, console window, and output encodings to launch.
    /// The factory takes ownership; callers must not modify or reuse it.
    /// </param>
    /// <param name="options">The launch, output, input, and lifetime policy.</param>
    IChildProcess Create(ProcessStartInfo startInfo, ChildProcessOptions options);
}

/// <summary>
/// Creates the shared process implementation.
/// </summary>
internal sealed class ChildProcessFactory : IChildProcessFactory
{
    private readonly ILogger _logger;
    private readonly ITemporaryStorage _temporaryStorage;
    private readonly bool _isWindows;

    public ChildProcessFactory(ILogger<ChildProcessFactory> logger, ITemporaryStorage temporaryStorage)
        : this(logger, temporaryStorage, OperatingSystem.IsWindows())
    {
    }

    internal ChildProcessFactory(ILogger logger, ITemporaryStorage temporaryStorage, bool isWindows)
    {
        _logger = logger;
        _temporaryStorage = temporaryStorage;
        _isWindows = isWindows;
    }

    /// <inheritdoc />
    public IChildProcess Create(ProcessStartInfo startInfo, ChildProcessOptions options)
    {
        var launchStartInfo = CreateLaunchStartInfo(startInfo, options);
        var effectiveOptions = options with
        {
            Lifetime = options.KillOnParentExit && options.Lifetime != ChildProcessLifetime.AppHost
                ? ChildProcessLifetime.OwnedTree
                : options.Lifetime,
            TemporaryStorage = options.TemporaryStorage ?? _temporaryStorage
        };

        return new ChildProcess(launchStartInfo, options.Logger ?? _logger, effectiveOptions, _isWindows);
    }

    /// <summary>
    /// Copies the caller's command and environment, then applies launch mode from the options so
    /// every child is spawned the same way regardless of other start-info settings. Standard input
    /// is assigned by <see cref="ChildProcess.StartAsync"/> so an unstarted child holds no handles.
    /// </summary>
    internal static ProcessStartInfo CreateLaunchStartInfo(ProcessStartInfo startInfo, ChildProcessOptions options)
    {
        var launchStartInfo = new ProcessStartInfo(startInfo.FileName)
        {
            // Windows batch shims carry cmd's command line in Arguments rather than ArgumentList.
            Arguments = startInfo.Arguments,
            WorkingDirectory = startInfo.WorkingDirectory,
            CreateNoWindow = startInfo.CreateNoWindow,
            UseShellExecute = false
        };
        foreach (var argument in startInfo.ArgumentList)
        {
            launchStartInfo.ArgumentList.Add(argument);
        }

        // The caller's environment is authoritative, including variables it removed from the
        // parent-seeded block. A null value means "do not set this variable in the child".
        launchStartInfo.Environment.Clear();
        foreach (var (name, value) in startInfo.Environment)
        {
            if (value is not null && options.EnvironmentVariableFilter?.Invoke(name) != true)
            {
                launchStartInfo.Environment[name] = value;
            }
        }
        if (options.EnvironmentVariables is { } environmentVariables)
        {
            foreach (var (name, value) in environmentVariables)
            {
                launchStartInfo.Environment[name] = value;
            }
        }

        if (!options.Detached)
        {
            launchStartInfo.RedirectStandardOutput = true;
            launchStartInfo.RedirectStandardError = true;
            // Process.Start rejects output encodings for streams that are not redirected.
            launchStartInfo.StandardOutputEncoding = startInfo.StandardOutputEncoding;
            launchStartInfo.StandardErrorEncoding = startInfo.StandardErrorEncoding;
        }

#if NET11_0_OR_GREATER
        if (options.Detached && !OperatingSystem.IsWindows())
        {
            // setsid(): a new session and process group, so the child outlives cleanup of the
            // launcher's process group/session and terminal hangup (#18484). It stays a direct child,
            // so its exit code is observable while the launcher is alive. Not used on Windows, where it
            // means DETACHED_PROCESS: without a console, a CTRL+C could not be delivered to it.
            launchStartInfo.StartDetached = true;
        }

        if (OperatingSystem.IsWindows() && (options.IsolateConsole || options.KillOnParentExit || options.Detached))
        {
            // CreateNoWindow (CREATE_NO_WINDOW) still allocates a new console for the child, just
            // without a visible window; unlike DETACHED_PROCESS, the child is attached to a console.
            // That lets DCP stop-process-tree AttachConsole to it and send CTRL_C_EVENT without also
            // signalling the launcher. Children that only need parent-exit protection or detachment
            // keep sharing the launcher's console.
            launchStartInfo.CreateNoWindow = options.IsolateConsole;
            // KillOnParentExit assigns the child to a kill-on-close job atomically at creation. The
            // runtime's job also sets JOB_OBJECT_LIMIT_BREAKAWAY_OK, so DCP can outlive the launcher to
            // finish cleanup by spawning itself with CREATE_BREAKAWAY_FROM_JOB, provided no nested
            // job forbids breakaway. Ordinary owned children are wrapped in the shared guardian
            // instead, so this job only takes effect for AppHost lifetimes.
            launchStartInfo.KillOnParentExit = options.KillOnParentExit;
            // Long-lived children must not keep unrelated inheritable handles (sockets, other
            // children's pipes) open, so inherit only the standard handles.
            launchStartInfo.InheritedHandles = [];
        }
#else
        // net10 does not expose console isolation, kill-on-close job assignment, or inherited-handle
        // restriction. Owned trees still bind to their owner through the shared guardian.
        if (options.IsolateConsole)
        {
            throw new NotSupportedException("Console isolation requires .NET 11.");
        }
        if (options.KillOnParentExit && options.Lifetime == ChildProcessLifetime.AppHost && OperatingSystem.IsWindows())
        {
            throw new NotSupportedException("Binding an AppHost to its owner's lifetime on Windows requires .NET 11.");
        }
#endif

        return launchStartInfo;
    }
}
