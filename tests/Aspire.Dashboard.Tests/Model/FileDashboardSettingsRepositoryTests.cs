// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json;
using Aspire.Dashboard.Model.BrowserStorage;
using Aspire.Dashboard.Utils;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Aspire.Dashboard.Tests.Model;

public sealed class FileDashboardSettingsRepositoryTests(ITestOutputHelper output)
{
    [Fact]
    public async Task SettingsPersistForTheSameAppAndAreIsolatedFromOtherApps()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        var path = FileDashboardSettingsRepository.GetSettingsPath(workspace.Path, "my app");
        var otherPath = FileDashboardSettingsRepository.GetSettingsPath(workspace.Path, "my-app");
        var writer = CreateRepository(path);
        var otherApp = CreateRepository(otherPath);

        Assert.False((await writer.GetAsync<string>("preference")).Success);
        Assert.False(File.Exists(path));
        await writer.SetAsync("preference", "first");
        await otherApp.SetAsync("preference", "second");

        var reopened = CreateRepository(path);
        Assert.Equal("first", (await reopened.GetAsync<string>("preference")).Value);
        Assert.Equal("second", (await otherApp.GetAsync<string>("preference")).Value);

        var relativePath = Path.GetRelativePath(workspace.Path, path).Split(Path.DirectorySeparatorChar);
        Assert.Collection(relativePath,
            part => Assert.Equal("dashboard", part),
            part => Assert.Equal("settings", part),
            part => Assert.Matches("^my-app-[a-f0-9]{16}$", part),
            part => Assert.Equal("settings.json", part));
        using var json = JsonDocument.Parse(await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken));
        Assert.Equal("first", json.RootElement.GetProperty("preference").GetString());
    }

    [Fact]
    public async Task SaveReplacesSettingsWhileAReaderHasTheOldFileOpen()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        var path = FileDashboardSettingsRepository.GetSettingsPath(workspace.Path, "test");
        var repository = CreateRepository(path);
        await repository.SetUnprotectedAsync("preference", "old");

        using var reader = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        await repository.SetUnprotectedAsync("preference", "new");

        using var oldSettings = await JsonDocument.ParseAsync(reader, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("old", oldSettings.RootElement.GetProperty("preference").GetString());
        Assert.Equal("new", (await CreateRepository(path).GetUnprotectedAsync<string>("preference")).Value);
    }

    [Fact]
    public async Task ConcurrentUpdatesRetainChangesToTheSameAndDifferentSettings()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        var path = FileDashboardSettingsRepository.GetSettingsPath(workspace.Path, "test");
        var repositories = Enumerable.Range(0, 12).Select(_ => CreateRepository(path)).ToArray();

        await Task.WhenAll(repositories.SelectMany((repository, index) => new[]
        {
            Task.Run(() => repository.UpdateAsync<List<string>>("items", protect: true, stored => (true, [.. stored.Value ?? [], $"item{index}"]))),
            Task.Run(() => repository.SetUnprotectedAsync($"key{index}", index.ToString(System.Globalization.CultureInfo.InvariantCulture)))
        }));

        var keys = repositories.Select((_, index) => $"key{index}").ToArray();
        var snapshot = await CreateRepository(path).ReadSnapshotAsync(["items", .. keys]);
        Assert.Equal(repositories.Select((_, index) => $"item{index}").Order(StringComparer.Ordinal),
            snapshot.Get<List<string>>("items").Value!.Order(StringComparer.Ordinal));
        Assert.Equal(repositories.Select((_, index) => index.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            keys.Select(key => snapshot.GetUnprotected<string>(key).Value));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CorruptSettingsCauseWritesToThrowAndLeaveFileUnchanged(bool update)
    {
        using var workspace = TemporaryWorkspace.Create(output);
        var path = FileDashboardSettingsRepository.GetSettingsPath(workspace.Path, "test");
        var repository = CreateRepository(path);
        await repository.SetUnprotectedAsync(BrowserStorageKeys.TerminalPalette, "light");

        const string brokenJson = "{\"unrelated\":";
        await File.WriteAllTextAsync(path, brokenJson, TestContext.Current.CancellationToken);

        Assert.True((await repository.GetUnprotectedAsync<string>(BrowserStorageKeys.TerminalPalette)).ReadFailed);
        var error = await Assert.ThrowsAsync<DashboardSettingsWriteException>(() => update
            ? repository.UpdateAsync<string>(BrowserStorageKeys.TerminalPalette, protect: false, _ => (true, "dark"))
            : repository.SetUnprotectedAsync(BrowserStorageKeys.TerminalPalette, "dark"));
        Assert.IsAssignableFrom<JsonException>(error.InnerException);
        Assert.Equal(brokenJson, await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken));
    }

    private static FileDashboardSettingsRepository CreateRepository(string path) =>
        new(path, NullLogger<FileDashboardSettingsRepository>.Instance);
}
