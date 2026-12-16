// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Dashboard.Recording;

/// <summary>
/// Writes the recording to its output file when the host stops.
/// </summary>
/// <remarks>
/// Hosted services stop in reverse registration order, so this runs before <c>DashboardDataSourceInitializer</c> and
/// while the telemetry store is still open. Ingestion may still be running when it starts, which is why
/// <see cref="RecordingSession.FinalizeAsync"/> closes ingestion before it reads the store.
/// </remarks>
internal sealed class RecordingHostedService(RecordingSession session) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    // Deliberately ignores the stop token. It fires after HostOptions.ShutdownTimeout, and abandoning the write then
    // would lose the whole recording. Recording mode raises the timeout instead; see DashboardWebApplication.
    public Task StopAsync(CancellationToken cancellationToken) => session.FinalizeAsync(CancellationToken.None);
}
