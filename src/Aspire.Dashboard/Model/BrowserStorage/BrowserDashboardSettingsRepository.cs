// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Microsoft.JSInterop;

namespace Aspire.Dashboard.Model.BrowserStorage;

internal sealed class BrowserDashboardSettingsRepository(ILocalStorage storage, LocalStorageLocks locks)
    : IDashboardSettingsRepository
{
    public Task<StorageResult<TValue>> GetAsync<TValue>(string key) => storage.GetAsync<TValue>(key);
    public Task<StorageResult<TValue>> GetUnprotectedAsync<TValue>(string key) => storage.GetUnprotectedAsync<TValue>(key);
    public Task<ILocalStorageSnapshot> ReadSnapshotAsync(string[] keys) => storage.ReadSnapshotAsync(keys);

    public Task SetAsync<TValue>(string key, TValue value) => SaveAsync(key, () => storage.SetAsync(key, value));

    public Task SetUnprotectedAsync<TValue>(string key, TValue value) => SaveAsync(key, () => storage.SetUnprotectedAsync(key, value));

    public async Task UpdateAsync<TValue>(string key, bool protect, Func<StorageResult<TValue>, (bool Save, TValue Value)> update)
    {
        var saveLock = locks.GetLock(key);
        if (!await saveLock.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false))
        {
            throw new DashboardSettingsWriteException($"Unable to save dashboard setting '{key}': the browser storage lock timed out.");
        }

        try
        {
            var stored = await (protect ? GetAsync<TValue>(key) : GetUnprotectedAsync<TValue>(key)).ConfigureAwait(false);
            if (stored.ReadFailed)
            {
                throw new DashboardSettingsWriteException($"Unable to save dashboard setting '{key}': browser local storage could not be read.");
            }

            var (save, value) = update(stored);
            if (save)
            {
                await (protect ? SetAsync(key, value) : SetUnprotectedAsync(key, value)).ConfigureAwait(false);
            }
        }
        finally
        {
            saveLock.Release();
        }
    }

    private static async Task SaveAsync(string key, Func<Task> save)
    {
        try
        {
            await save().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is (JSException or OperationCanceledException) and not JSDisconnectedException)
        {
            throw new DashboardSettingsWriteException($"Unable to write dashboard setting '{key}' to browser local storage.", ex);
        }
    }
}
