// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Dashboard.Components.Controls.Grid;

// Called on the grid's render dispatcher. Only live notifications wait; a user-driven refresh can still
// supersede a previous load, so track all outstanding provider calls.
internal sealed class GridLiveRefresh
{
    private int _activeLoads;
    private TaskCompletionSource? _loadsCompleted;
    private bool _refreshPending;

    public LoadScope BeginLoad()
    {
        _activeLoads++;
        return new(this);
    }

    public async Task RequestRefreshAsync(Func<Task> refreshAsync)
    {
        // The refresh that's already waiting will include this notification's data.
        if (_refreshPending)
        {
            return;
        }

        _refreshPending = true;
        while (_activeLoads > 0)
        {
            _loadsCompleted ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
            await _loadsCompleted.Task;

            // Give the virtualizer a turn to consume the provider result before starting a refresh.
            await Task.Yield();
        }
        _refreshPending = false;

        // Count the whole refresh as a load so the next notification waits for it.
        using var load = BeginLoad();
        await refreshAsync();
    }

    public readonly struct LoadScope(GridLiveRefresh owner) : IDisposable
    {
        public void Dispose()
        {
            if (--owner._activeLoads == 0 && owner._loadsCompleted is { } completed)
            {
                owner._loadsCompleted = null;
                completed.SetResult();
            }
        }
    }
}
