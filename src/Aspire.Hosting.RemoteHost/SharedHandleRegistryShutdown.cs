// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Hosting.RemoteHost.Ats;
using Aspire.Hosting.RemoteHost.Language;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Aspire.Hosting.RemoteHost;

/// <summary>
/// Shuts down the hosts in the handle registry that the guest and the integration hosts share, when the server starts to
/// shut down.
/// </summary>
/// <remarks>
/// <para>
/// Integration hosts can own callbacks in the application that the guest runs, and the server stops them, and closes every
/// connection, when it stops its hosted services. The server's host calls <see cref="StoppingAsync"/> before any hosted
/// service's StopAsync, whatever their registration order, so the application shuts down while its integration hosts run
/// and its guest is connected. Without integration hosts, each connection owns its registry, and the server shuts the
/// registry's hosts down when it closes the connection.
/// </para>
/// <para>
/// When an integration host failure stops the session, the hosts are left to the registry's disposal instead, after the
/// server stops the integration hosts and closes the connections, so that the guest's run fails rather than completing as
/// if the session stopped normally.
/// </para>
/// </remarks>
internal sealed class SharedHandleRegistryShutdown(
    HandleRegistry handles,
    IntegrationHostLauncher integrationHosts,
    ILogger<SharedHandleRegistryShutdown> logger) : IHostedLifecycleService
{
    public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task StoppingAsync(CancellationToken cancellationToken)
    {
        if (integrationHosts.HasFailed)
        {
            // A guest exits normally once its run returns successfully, and the CLI then reports success for a plain run
            // without checking the server's exit code. Shutting the application down here, while the guest is still
            // connected, would return that successful result. Leave the shutdown to the registry's disposal instead: the
            // server first closes the guest's connection, so the run fails and the guest and the CLI report the failure.
            // Callbacks that the surviving integration hosts own can't run during that shutdown, which is acceptable once
            // the session has failed; the failed host's callbacks couldn't run anyway.
            logger.LogDebug("An integration host failure stopped the session, so the applications shut down after the integration hosts stop and the connections close.");
            return;
        }

        try
        {
            // An application whose shutdown outlasts its host's shutdown timeout counts as shut down here, because its
            // DisposeAsync returns then, so the integration hosts can be stopped while it still shuts down.
            await handles.ShutDownHostsAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The server's shutdown timeout bounds its stop. The hosts' shutdown goes on, and the registry waits for it
            // when the server disposes the registry.
            logger.LogWarning("The applications didn't shut down within the server's shutdown timeout, so the integration hosts are stopped while the applications still shut down.");
        }
        catch (Exception ex)
        {
            // The registry reports the failure when the server disposes it, with the failures of its disposal.
            logger.LogDebug(ex, "The applications failed to shut down before the integration hosts were stopped.");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
