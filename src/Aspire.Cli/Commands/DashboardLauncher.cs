// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Cli.Bundles;
using Aspire.Cli.DotNet;
using Aspire.Cli.Layout;
using Aspire.Cli.Resources;

namespace Aspire.Cli.Commands;

internal sealed class DashboardLauncher : IAsyncDisposable
{
    private readonly BundleLayoutLease _layoutLease;
    private readonly LayoutProcessRunner _processRunner;
    private IProcessExecution? _process;
    private int _disposed;

    private DashboardLauncher(string dashboardPath, BundleLayoutLease layoutLease, LayoutProcessRunner processRunner)
    {
        DashboardPath = dashboardPath;
        _layoutLease = layoutLease;
        _processRunner = processRunner;
    }

    internal string DashboardPath { get; }

    internal static async Task<DashboardLauncher?> CreateAsync(
        IBundleService bundleService, LayoutProcessRunner processRunner, CancellationToken cancellationToken)
    {
        var layoutLease = await bundleService.EnsureExtractedAndAcquireLayoutAsync("cli", "dashboard", cancellationToken).ConfigureAwait(false);
        if (layoutLease is null)
        {
            return null;
        }

        try
        {
            var dashboardPath = layoutLease.Layout.GetDashboardPath();
            if (dashboardPath is null || !File.Exists(dashboardPath))
            {
                throw new DashboardExecutableNotFoundException();
            }

            return new DashboardLauncher(dashboardPath, layoutLease, processRunner);
        }
        catch
        {
            layoutLease.Dispose();
            throw;
        }
    }

    internal async Task<IProcessExecution> StartAsync(
        IEnumerable<string> arguments, IDictionary<string, string> environmentVariables,
        ProcessInvocationOptions options, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _layoutLease.AddEnvironment(environmentVariables);
        // Both foreground and history Dashboards belong to this CLI. Keep parent-death
        // protection and bundle ownership identical without coupling their output/readiness policies.
        _process = await _processRunner.StartAsync(DashboardPath, arguments,
            environmentVariables: environmentVariables, options: options, killOnParentExit: true).ConfigureAwait(false);

        return _process;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            if (_process is not null)
            {
                await _process.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            _layoutLease.Dispose();
        }
    }
}

internal sealed class DashboardExecutableNotFoundException() : InvalidOperationException(DashboardCommandStrings.ManagedBinaryNotFound)
{
}
