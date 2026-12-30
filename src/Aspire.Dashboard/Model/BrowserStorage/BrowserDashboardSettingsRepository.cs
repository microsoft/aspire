// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Microsoft.JSInterop;

namespace Aspire.Dashboard.Model.BrowserStorage;

internal sealed class BrowserDashboardSettingsRepository(ILocalStorage storage, LocalStorageLocks locks, ILogger<BrowserDashboardSettingsRepository> logger)
    : IDashboardSettingsRepository
{
    public Task<StorageResult<TValue>> GetAsync<TValue>(string key) => storage.GetAsync<TValue>(key);
    public Task<StorageResult<TValue>> GetUnprotectedAsync<TValue>(string key) => storage.GetUnprotectedAsync<TValue>(key);
    public Task<ILocalStorageSnapshot> ReadSnapshotAsync(string[] keys) => storage.ReadSnapshotAsync(keys);

    public async Task<bool> SetAsync<TValue>(string key, TValue value)
    {
        await storage.SetAsync(key, value).ConfigureAwait(false);
        return true;
    }

    public async Task<bool> SetUnprotectedAsync<TValue>(string key, TValue value)
    {
        await storage.SetUnprotectedAsync(key, value).ConfigureAwait(false);
        return true;
    }

    public async Task<bool> UpdateAsync<TValue>(string key, bool protect, Func<StorageResult<TValue>, (bool Save, TValue Value)> update)
    {
        var saveLock = locks.GetLock(key);
        if (!await saveLock.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false))
        {
            logger.LogWarning("Unable to save '{Key}' because the browser storage lock timed out.", key);
            return false;
        }

        try
        {
            var stored = await (protect ? GetAsync<TValue>(key) : GetUnprotectedAsync<TValue>(key)).ConfigureAwait(false);
            if (stored.ReadFailed)
            {
                logger.LogWarning("Unable to save '{Key}' because browser local storage could not be read.", key);
                return false;
            }

            var (save, value) = update(stored);
            if (save)
            {
                await (protect ? SetAsync(key, value) : SetUnprotectedAsync(key, value)).ConfigureAwait(false);
            }

            return true;
        }
        catch (Exception ex) when (ex is JSDisconnectedException or JSException or OperationCanceledException)
        {
            logger.LogWarning(ex, "Unable to save '{Key}' to browser local storage.", key);
            return false;
        }
        finally
        {
            saveLock.Release();
        }
    }
}
