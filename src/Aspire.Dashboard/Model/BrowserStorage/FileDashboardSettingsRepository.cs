// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Aspire.Dashboard.Serialization;
using Aspire.Shared;

namespace Aspire.Dashboard.Model.BrowserStorage;

internal sealed class FileDashboardSettingsRepository(string path, ILogger<FileDashboardSettingsRepository> logger) : IDashboardSettingsRepository
{
    private static readonly DashboardJsonSerializerContext s_jsonContext = new(new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    });

    internal static string GetSettingsPath(string aspireHome, string applicationName) =>
        Path.Combine(aspireHome, "dashboard", "settings", DashboardRunStore.GetApplicationDirectoryName(applicationName), "settings.json");

    public async Task<StorageResult<TValue>> GetAsync<TValue>(string key) =>
        (await ReadSnapshotAsync([key]).ConfigureAwait(false)).Get<TValue>(key);

    public Task<StorageResult<TValue>> GetUnprotectedAsync<TValue>(string key) => GetAsync<TValue>(key);

    public async Task<ILocalStorageSnapshot> ReadSnapshotAsync(string[] keys)
    {
        try
        {
            return new Snapshot(keys, await ReadFileAsync().ConfigureAwait(false), logger);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            logger.LogWarning(ex, "Unable to read dashboard settings from '{Path}'.", path);
            return new Snapshot(keys, values: null, logger);
        }
    }

    public Task<bool> SetAsync<TValue>(string key, TValue value) =>
        UpdateFileAsync(key, _ => JsonSerializer.SerializeToElement(value, GetTypeInfo<TValue>()));

    public Task<bool> SetUnprotectedAsync<TValue>(string key, TValue value) => SetAsync(key, value);

    public Task<bool> UpdateAsync<TValue>(string key, bool protect, Func<StorageResult<TValue>, (bool Save, TValue Value)> update) =>
        UpdateFileAsync(key, values =>
        {
            var (save, value) = update(ReadValue<TValue>(values, key, logger));
            return save ? JsonSerializer.SerializeToElement(value, GetTypeInfo<TValue>()) : null;
        });

    private async Task<bool> UpdateFileAsync(string key, Func<Dictionary<string, JsonElement>, JsonElement?> update)
    {
        try
        {
            // Keep the lock file in place: deleting it can let Linux processes lock different inodes.
            using var fileLock = await FileLock.AcquireAsync(path + ".lock", timeout: TimeSpan.FromSeconds(10), deleteOnClose: false).ConfigureAwait(false);
            var values = await ReadFileAsync().ConfigureAwait(false);
            if (update(values) is { } value)
            {
                values[key] = value;
                await WriteFileAsync(values).ConfigureAwait(false);
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException or JsonException)
        {
            logger.LogWarning(ex, "Unable to save dashboard setting '{Key}' to '{Path}'.", key, path);
            return false;
        }
    }

    private async Task<Dictionary<string, JsonElement>> ReadFileAsync()
    {
        try
        {
            // Readers keep a snapshot of the old file without blocking replacement on Windows.
            var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, bufferSize: 4096, useAsync: true);
            await using var _ = stream.ConfigureAwait(false);
            return await JsonSerializer.DeserializeAsync(stream, s_jsonContext.DictionaryStringJsonElement).ConfigureAwait(false)
                ?? throw new JsonException("Dashboard settings must be a JSON object.");
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return [];
        }
    }

    private async Task WriteFileAsync(Dictionary<string, JsonElement> values)
    {
        // Write next to the destination so the replacement stays on the same filesystem.
        var temporaryPath = Path.Combine(Path.GetDirectoryName(path)!, Path.GetRandomFileName());
        var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 4096, useAsync: true);
        try
        {
            await using (stream.ConfigureAwait(false))
            {
                await JsonSerializer.SerializeAsync(stream, values, s_jsonContext.DictionaryStringJsonElement).ConfigureAwait(false);
            }

            FileReplacement.MoveIntoPlace(temporaryPath, path, overwrite: true, destinationExists: null);
        }
        finally
        {
            File.Delete(temporaryPath);
        }
    }

    private static JsonTypeInfo<TValue> GetTypeInfo<TValue>() => (JsonTypeInfo<TValue>)s_jsonContext.Options.GetTypeInfo(typeof(TValue));

    private static StorageResult<TValue> ReadValue<TValue>(Dictionary<string, JsonElement> values, string key, ILogger logger)
    {
        try
        {
            return values.TryGetValue(key, out var value)
                ? new(true, value.Deserialize(GetTypeInfo<TValue>()))
                : new(false, default);
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "Unable to read dashboard setting '{Key}' as {ValueType}.", key, typeof(TValue).Name);
            return new(false, default) { InvalidValue = true };
        }
    }

    private sealed class Snapshot(string[] keys, Dictionary<string, JsonElement>? values, ILogger logger) : ILocalStorageSnapshot
    {
        public StorageResult<TValue> Get<TValue>(string key)
        {
            if (!keys.Contains(key, StringComparer.Ordinal))
            {
                throw new ArgumentException("The key was not requested when loading the snapshot.", nameof(key));
            }

            return values is not null ? ReadValue<TValue>(values, key, logger) : new(false, default) { ReadFailed = true };
        }

        public StorageResult<TValue> GetUnprotected<TValue>(string key) => Get<TValue>(key);
    }
}
