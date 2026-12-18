// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Hosting.Dcp;
using Aspire.Hosting.Dashboard;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Aspire.Hosting.Orchestrator;

internal sealed class OrchestratorHostService : IHostedLifecycleService, IAsyncDisposable
{
    private readonly ApplicationOrchestrator _appOrchestrator;
    private readonly DcpHost _dcpHost;
    private readonly ILogger _logger;
    private readonly DistributedApplicationExecutionContext _executionContext;
    private IAsyncDisposable? _dcpRunDisposable;

    public OrchestratorHostService(
        ILoggerFactory loggerFactory,
        DistributedApplicationExecutionContext executionContext,
        ApplicationOrchestrator appOrchestrator,
        DcpHost dcpHost)
    {
        _logger = loggerFactory.CreateLogger<OrchestratorHostService>();
        _executionContext = executionContext;
        _appOrchestrator = appOrchestrator;
        _dcpHost = dcpHost;
    }

    private bool IsSupported => !_executionContext.IsPublishMode;

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (!IsSupported)
        {
            return;
        }

        await _dcpHost.StartAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            await _appOrchestrator.RunApplicationAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (ex is DashboardRunStartupException { ErrorCode: "run_id_already_exists" })
            {
                Environment.ExitCode = Aspire.Cli.CliExitCodes.RunIdAlreadyExists;
            }

            // Startup did not complete, so the host may not invoke our StopAsync, and AppHosts commonly
            // call builder.Build().Run() without disposing the application. Stop here, with a separate
            // cleanup budget, for every failure: once the Dashboard run is reserved, a later failure such
            // as an AfterResourcesCreatedEvent subscriber throwing would otherwise leave the unpublished
            // run directory behind and reject a retry with the same run ID. Stopping is idempotent.
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                await _appOrchestrator.StopAsync(cleanup.Token).ConfigureAwait(false);
            }
            catch (Exception cleanupException)
            {
                _logger.LogError(cleanupException, "Failed to clean up after the application failed to start.");
            }
            throw;
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        await _appOrchestrator.StopAsync(cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (_dcpRunDisposable is { } disposable)
        {
            _dcpRunDisposable = null;

            try
            {
                await disposable.DisposeAsync().AsTask().ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Shutdown requested.
            }
            catch (Exception ex)
            {
                _logger.LogCritical(ex, "One or more monitoring tasks terminated with an error.");
            }
        }
    }

    public Task StartedAsync(CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }

    public Task StartingAsync(CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }

    public Task StoppedAsync(CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }

    public Task StoppingAsync(CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }
}
