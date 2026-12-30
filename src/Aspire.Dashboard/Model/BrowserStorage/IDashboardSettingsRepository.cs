// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Dashboard.Model.BrowserStorage;

public interface IDashboardSettingsRepository
{
    Task<StorageResult<TValue>> GetAsync<TValue>(string key);
    Task<StorageResult<TValue>> GetUnprotectedAsync<TValue>(string key);
    Task<ILocalStorageSnapshot> ReadSnapshotAsync(string[] keys);
    Task<bool> SetAsync<TValue>(string key, TValue value);
    Task<bool> SetUnprotectedAsync<TValue>(string key, TValue value);
    Task<bool> UpdateAsync<TValue>(string key, bool protect, Func<StorageResult<TValue>, (bool Save, TValue Value)> update);
}
