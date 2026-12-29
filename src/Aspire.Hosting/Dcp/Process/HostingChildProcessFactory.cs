// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using Aspire.Hosting.Internal;
using Aspire.Shared;
using Microsoft.Extensions.Logging;

namespace Aspire.Hosting.Dcp.Process;

/// <summary>
/// Applies Aspire.Hosting's launch policy before creating processes with the shared factory.
/// </summary>
internal sealed class HostingChildProcessFactory(
    ILogger<HostingChildProcessFactory> logger,
    ITemporaryStorage temporaryStorage) : IChildProcessFactory
{
    private readonly ChildProcessFactory _factory = new(logger, temporaryStorage, OperatingSystem.IsWindows());

    /// <inheritdoc />
    public IChildProcess Create(ProcessStartInfo startInfo, ChildProcessOptions options)
    {
        // ProcessSupervisor reenters Environment.ProcessPath expecting Main to dispatch supervisor mode.
        // An AppHost's entry point belongs to the user, so launching OwnedTree (directly or via
        // KillOnParentExit) would re-execute the AppHost itself instead of supervising the child.
        if (options.Lifetime != ChildProcessLifetime.CallerManaged || options.KillOnParentExit)
        {
            throw new NotSupportedException(
                $"Aspire.Hosting child processes must use {nameof(ChildProcessLifetime)}.{nameof(ChildProcessLifetime.CallerManaged)} without {nameof(ChildProcessOptions.KillOnParentExit)} because AppHost entry points do not host {nameof(ProcessSupervisor)}.");
        }

        return _factory.Create(startInfo, options);
    }
}
