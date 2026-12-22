// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Shared;

namespace Aspire.Dashboard.Api;

internal sealed class TelemetryRunSelection(DashboardRunStore store, DashboardDataSourcePool pool)
{
    private DashboardDataSourcePool.Lease? _lease;
    public ITelemetryRepository TelemetryRepository => (_lease ?? pool.Current).TelemetryRepository;
    public IResourceRepository ResourceRepository => (_lease ?? pool.Current).ResourceRepository;

    public IResult? Select(HttpContext context)
    {
        var query = context.Request.Query;
        if (!query.TryGetValue("runId", out var ids))
        {
            return null;
        }
        var id = ids.ToString();
        try
        {
            DashboardRunHistory.ValidateRunId(id);
        }
        catch (ArgumentException ex)
        {
            return Problem(400, "invalid_run_id", ex.Message);
        }
        if (bool.TryParse(query["follow"], out var follow) && follow)
        {
            return Problem(400, "historical_streaming_not_supported", "Run-scoped requests are finite snapshots.");
        }
        var run = store.FindApiRun(id);
        if (run is null)
        {
            return Problem(404, "run_not_found", $"Run '{id}' was not found.");
        }
        if (!run.IsCompatible)
        {
            return Problem(409, "run_schema_incompatible", $"Run '{id}' has an incompatible schema.");
        }
        _lease = pool.TryAcquire(run, apiRequest: true);
        if (_lease is null)
        {
            return DashboardRunHistory.ReadRun(store.DataDirectory, id, null) is null
                ? Problem(404, "run_not_found", $"Run '{id}' was pruned.")
                : Problem(409, "run_in_use", $"Run '{id}' is owned by another Dashboard.");
        }

        return null;
    }

    public IResult HoldLease(IResult result) => new LeasedResult(result, Interlocked.Exchange(ref _lease, null));
    public void Release() => Interlocked.Exchange(ref _lease, null)?.Dispose();

    internal static IResult Problem(int status, string code, string detail) =>
        Results.Problem(statusCode: status, title: code, detail: detail, extensions: new Dictionary<string, object?> { ["code"] = code });

    private sealed class LeasedResult(IResult result, IDisposable? lease) : IResult
    {
        public async Task ExecuteAsync(HttpContext httpContext)
        {
            // Minimal API handlers return before response serialization. Keep the repository
            // and pruning lock alive until writing completes, including disconnects and failures.
            using (lease)
            {
                await result.ExecuteAsync(httpContext).ConfigureAwait(false);
            }
        }
    }

}
