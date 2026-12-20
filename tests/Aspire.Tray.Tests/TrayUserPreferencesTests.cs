// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json;
using Aspire.Tray.Tests.Helpers;

namespace Aspire.Tray.Tests;

[TestClass]
public class TrayUserPreferencesTests
{
    [TestMethod]
    public void PreferencesAreSavedUnderTheUserProfile()
    {
        using var directory = new TestTrayStateDirectory();
        var store = FileTraySavedStateStore.CreateWithLegacyMigration(directory.UserStatePath, directory.LegacyDirectory);
        var host = directory.CreateAppHost("shop/apphost.cs");
        store.Save(TraySavedState.Empty.Remember(host).SetPinned(host, true));

        Assert.AreSequenceEqual([new SavedAppHost(host, true, true)], new FileTraySavedStateStore(directory.UserStatePath).Load().AppHosts);
    }

    [TestMethod]
    public void ExistingPreferencesAreImportedWithoutChangingTheOriginal()
    {
        using var directory = new TestTrayStateDirectory();
        var legacyPath = Path.Combine(directory.LegacyDirectory, "apphosts.json");
        var host = directory.CreateAppHost("shop/apphost.cs");
        var saved = new TraySavedState([new(host, true, true)]);
        new FileTraySavedStateStore(legacyPath).Save(saved);
        var original = File.ReadAllBytes(legacyPath);

        var loaded = FileTraySavedStateStore.CreateWithLegacyMigration(directory.UserStatePath, directory.LegacyDirectory).Load();

        Assert.AreSequenceEqual(saved.AppHosts, loaded.AppHosts);
        Assert.AreSequenceEqual(original, File.ReadAllBytes(legacyPath));
        Assert.AreSequenceEqual(saved.AppHosts, new FileTraySavedStateStore(directory.UserStatePath).Load().AppHosts);
    }

    [TestMethod]
    public void ExistingUserFileTakesPrecedenceOverLegacyPreferences()
    {
        using var directory = new TestTrayStateDirectory();
        var legacyHost = directory.CreateAppHost("legacy/apphost.cs");
        new FileTraySavedStateStore(Path.Combine(directory.LegacyDirectory, "apphosts.json"))
            .Save(TraySavedState.Empty.Remember(legacyHost));
        new FileTraySavedStateStore(directory.UserStatePath).Save(TraySavedState.Empty);

        var loaded = FileTraySavedStateStore.CreateWithLegacyMigration(directory.UserStatePath, directory.LegacyDirectory).Load();

        Assert.IsEmpty(loaded.AppHosts);
    }

    [TestMethod]
    public void InvalidLegacyPreferencesAreNotSilentlyReplaced()
    {
        using var directory = new TestTrayStateDirectory();
        Directory.CreateDirectory(directory.LegacyDirectory);
        var legacyPath = Path.Combine(directory.LegacyDirectory, "apphosts.json");
        File.WriteAllText(legacyPath, "invalid json");
        var store = FileTraySavedStateStore.CreateWithLegacyMigration(directory.UserStatePath, directory.LegacyDirectory);

        Assert.ThrowsExactly<JsonException>(store.Load);
        Assert.ThrowsExactly<InvalidDataException>(() => store.Save(TraySavedState.Empty));
        Assert.AreEqual("invalid json", File.ReadAllText(legacyPath));
        Assert.IsFalse(File.Exists(directory.UserStatePath));
    }
}
