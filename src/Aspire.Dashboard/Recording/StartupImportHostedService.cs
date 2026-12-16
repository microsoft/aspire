// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Configuration;
using Aspire.Dashboard.Model;
using Microsoft.Extensions.Options;

namespace Aspire.Dashboard.Recording;

/// <summary>
/// Imports the telemetry passed to <c>aspire dashboard run --file</c> into the current run.
/// </summary>
/// <remarks>
/// <para>
/// The path is checked while the host starts, so a missing or unsupported file stops the dashboard with an error.
/// The telemetry itself is imported in the background: a recording of hundreds of megabytes takes longer to import
/// than launchers wait for the dashboard to listen, and the UI can show data as it arrives.
/// </para>
/// <para>
/// Must be registered after <see cref="DashboardDataSourceInitializer"/>: hosted services start in registration
/// order, and the current run's database schema has to exist before telemetry is written to it.
/// </para>
/// </remarks>
internal sealed class StartupImportHostedService(
    IServiceScopeFactory scopeFactory,
    IOptions<DashboardOptions> options,
    ILogger<StartupImportHostedService> logger) : IHostedService, IAsyncDisposable
{
    private readonly CancellationTokenSource _stoppingCts = new();
    private Task? _importTask;

    /// <summary>
    /// Gets the file extensions that can be imported, besides recording directories: OTLP JSON Lines files
    /// (<c>.jsonl</c>, as in a recording) and dashboard exports (<c>.zip</c> and <c>.json</c>).
    /// </summary>
    internal static IReadOnlyList<string> SupportedExtensions { get; } = [".jsonl", ".zip", ".json"];

    /// <summary>
    /// Gets the task that imports the telemetry, for tests.
    /// </summary>
    internal Task ImportTask => _importTask ?? Task.CompletedTask;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        var path = Path.GetFullPath(options.Value.Import.FilePath!);
        if (!Directory.Exists(path) && !SupportedExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"The telemetry file '{path}' can't be imported. Use a recording directory or a file with one of these extensions: {string.Join(", ", SupportedExtensions)}.");
        }

        _importTask = Task.Run(() => ImportAsync(path, _stoppingCts.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _stoppingCts.CancelAsync().ConfigureAwait(false);
        await ImportTask.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        await _stoppingCts.CancelAsync().ConfigureAwait(false);
        _stoppingCts.Dispose();
    }

    private async Task ImportAsync(string path, CancellationToken cancellationToken)
    {
        logger.LogInformation("Importing telemetry from {FilePath}.", path);
        try
        {
            // TelemetryImportService is scoped for browser circuits, but none of its dependencies are circuit state.
            using var scope = scopeFactory.CreateScope();
            var importService = scope.ServiceProvider.GetRequiredService<TelemetryImportService>();
            await importService.ImportFileAsync(path, cancellationToken).ConfigureAwait(false);

            logger.LogInformation("Imported telemetry from {FilePath}.", path);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            logger.LogInformation("Import of {FilePath} was canceled because the dashboard is stopping.", path);
        }
        catch (Exception ex)
        {
            // Nothing awaits this task while the dashboard runs, so report the failure here instead of losing it.
            logger.LogError(ex, "Failed to import telemetry from {FilePath}.", path);
        }
    }
}
