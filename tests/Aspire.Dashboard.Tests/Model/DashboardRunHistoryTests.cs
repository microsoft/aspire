// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json;
using Aspire.Dashboard.Configuration;
using Aspire.Shared;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using VerifyXunit;
using Xunit;

namespace Aspire.Dashboard.Tests.Model;

public sealed class DashboardRunHistoryTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("../run")]
    [InlineData("run.name")]
    [InlineData("run/name")]
    [InlineData("run\\name")]
    [InlineData("-run")]
    [InlineData("run_")]
    [InlineData("é")]
    public void InvalidIdsAreRejected(string id) => Assert.Throws<ArgumentException>(() => DashboardRunHistory.ValidateRunId(id));

    [Theory]
    [InlineData("a")]
    [InlineData("20261012T041314628Z")]
    [InlineData("incident_42-before")]
    [InlineData("CON")]
    [InlineData("prn")]
    [InlineData("AUX")]
    [InlineData("nul")]
    [InlineData("COM1")]
    [InlineData("lpt9")]
    [InlineData("COM10")]
    public void ValidIdsAreAccepted(string id) => DashboardRunHistory.ValidateRunId(id);

    [Fact]
    public void DashboardOutputDeclaresHostReservedRun()
    {
        // AppHosts read the capabilities file next to the Dashboard executable before reserving a run for it.
        var dashboardDirectory = Path.GetDirectoryName(typeof(DashboardWebApplication).Assembly.Location)!;

        var capabilities = DashboardCapabilities.Read(dashboardDirectory);

        Assert.Contains(DashboardCapabilities.HostReservedRun, capabilities);
    }

    [Fact]
    public void IdLengthAndCaseInsensitiveLockIdentity()
    {
        DashboardRunHistory.ValidateRunId(new string('a', 64));
        Assert.Throws<ArgumentException>(() => DashboardRunHistory.ValidateRunId(new string('a', 65)));
        using var workspace = TemporaryWorkspace.Create(output);
        Assert.Equal(DashboardRunHistory.GetRunLockPath(Path.Combine(workspace.Path, "RunA")),
            DashboardRunHistory.GetRunLockPath(Path.Combine(workspace.Path, "runa")));
    }

    [Fact]
    public void CatalogSpansApplicationsAndFiltersDeletedCanonicalEntryPoints()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        var pathA = Path.Combine(workspace.Path, "deleted", "apphost.cs");
        var pathB = Path.Combine(workspace.Path, "other", "apphost.cs");
        Publish(workspace.Path, Metadata("RunA", pathA));
        Publish(workspace.Path, Metadata("RunB", pathB) with { IsPinned = true, SchemaVersion = 1 });
        Publish(workspace.Path, Metadata("Legacy", null));
        Directory.CreateDirectory(Path.Combine(workspace.Path, "runs", "Unpublished"));
        Assert.Equal(["Legacy", "RunA", "RunB"], DashboardRunHistory.ReadRuns(workspace.Path, null).Select(r => r.RunId));
        var filtered = Assert.Single(DashboardRunHistory.ReadRuns(workspace.Path, Path.Combine(workspace.Path, "deleted", "..", "deleted", "apphost.cs")));
        Assert.Equal("RunA", filtered.RunId);
        var incompatible = DashboardRunHistory.ReadRuns(workspace.Path, null).Single(r => r.RunId == "RunB");
        Assert.True(incompatible.IsPinned);
        Assert.False(incompatible.IsCompatible);
        Assert.Throws<ArgumentException>(() => DashboardRunHistory.ReadRuns(workspace.Path, "apphost.cs"));
        Assert.Null(DashboardRunHistory.ReadRun(workspace.Path, "RunA", pathB));
        Assert.Equal("RunA", DashboardRunHistory.ReadRun(workspace.Path, "runa", null)!.RunId);
    }

    [Fact]
    public void MissingRootDoesNotCreateStorage()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        var missing = Path.Combine(workspace.Path, "missing");
        Assert.Empty(DashboardRunHistory.ReadRuns(missing, null));
        Assert.False(Directory.Exists(missing));
    }

    [Fact]
    public void PublishedMalformedMetadataFailsExplicitly()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        var directory = Path.Combine(workspace.Path, "runs", "bad");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "run.json"), "{");
        Assert.Throws<InvalidDataException>(() => DashboardRunHistory.ReadRuns(workspace.Path, null));
        Assert.Throws<InvalidDataException>(() => DashboardRunHistory.ReadRun(workspace.Path, "bad", null));
        Publish(workspace.Path, Metadata("Traversal", null) with { DatabaseFileName = "..\\data.db" });
        Assert.Throws<InvalidDataException>(() => DashboardRunHistory.ReadRun(workspace.Path, "Traversal", null));
    }

    [Fact]
    public void ReservationRejectsActiveAndCompletedCaseVariantsAcrossApplications()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        var options = Options.Create(new DashboardOptions { ApplicationName = "A", Data = new() { Directory = workspace.Path, PersistenceMode = DashboardPersistenceMode.Run } });
        options.Value.Run.RunId = "RunA";
        using (var store = new DashboardRunStore(options, NullLogger<DashboardRunStore>.Instance, TimeProvider.System, new Aspire.Shared.TemporaryStorage()))
        {
            options.Value.ApplicationName = "B";
            options.Value.Run.RunId = "runa";
            var error = Assert.Throws<DashboardRunIdAlreadyExistsException>(() =>
                new DashboardRunStore(options, NullLogger<DashboardRunStore>.Instance, TimeProvider.System, new Aspire.Shared.TemporaryStorage()));
            Assert.Equal("runa", error.RunId);
            Assert.Equal(workspace.Path, error.DataDirectory);
            store.PublishRun();
        }
        options.Value.Run.RunId = "RUNA";
        var completedError = Assert.Throws<DashboardRunIdAlreadyExistsException>(() =>
            new DashboardRunStore(options, NullLogger<DashboardRunStore>.Instance, TimeProvider.System, new Aspire.Shared.TemporaryStorage()));
        Assert.Equal("RUNA", completedError.RunId);
        Assert.Equal(workspace.Path, completedError.DataDirectory);
        Assert.Single(Directory.EnumerateDirectories(Path.Combine(workspace.Path, "runs")));
    }

    [Fact]
    public void ActiveReservationWithoutRunDirectoryIsDuplicate()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        using var reservation = FileLock.Acquire(DashboardRunHistory.GetRunLockPath(Path.Combine(workspace.Path, "runs", "reserved")));
        var options = Options.Create(new DashboardOptions { Data = new() { Directory = workspace.Path, PersistenceMode = DashboardPersistenceMode.Run } });
        options.Value.Run.RunId = "RESERVED";
        var error = Assert.Throws<DashboardRunIdAlreadyExistsException>(() =>
            new DashboardRunStore(options, NullLogger<DashboardRunStore>.Instance, TimeProvider.System, new Aspire.Shared.TemporaryStorage()));
        Assert.Equal("RESERVED", error.RunId);
        Assert.Equal(workspace.Path, error.DataDirectory);
        Assert.Empty(Directory.EnumerateDirectories(Path.Combine(workspace.Path, "runs")));
    }

    [Fact]
    public async Task HostReservedRun_OpensRunLockedByHostAndResumesAfterRestart()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        using var hostReservation = DashboardRunHistory.ReserveRun(workspace.Path, "reserved");
        var runDirectory = Path.Combine(workspace.Path, "runs", "reserved");
        var options = CreateHostReservedOptions(workspace.Path, "reserved");
        DashboardRunMetadata firstMetadata;

        using (var store = CreateStore(options))
        {
            Assert.Equal(runDirectory, store.CurrentWorkingDirectory);
            using var database = new DashboardSqliteDatabase(store.DatabasePath);
            await database.InitializeSchemaAsync(cancellationToken: CancellationToken.None);
            store.PublishRun();
            firstMetadata = DashboardRunHistory.ReadMetadata(runDirectory)!;
        }

        Assert.True(Directory.Exists(runDirectory));
        using var restarted = CreateStore(options);
        restarted.PublishRun();

        var metadata = DashboardRunHistory.ReadMetadata(runDirectory)!;
        Assert.Equal("reserved", metadata.RunId);
        Assert.Equal(firstMetadata.StartedAtUtc, metadata.StartedAtUtc);
        Assert.Null(metadata.EndedAtUtc);
        Assert.True(DashboardSqliteDatabase.IsCompatible(restarted.DatabasePath));
    }

    [Fact]
    public void HostReservedRun_UnpublishedRunStartsFromEmptyDatabase()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        using var hostReservation = DashboardRunHistory.ReserveRun(workspace.Path, "reserved");
        var databasePath = Path.Combine(workspace.Path, "runs", "reserved", DashboardRunStore.DatabaseFileName);
        File.WriteAllText(databasePath, "partial");

        using var store = CreateStore(CreateHostReservedOptions(workspace.Path, "reserved"));

        Assert.Equal(databasePath, store.DatabasePath);
        Assert.False(File.Exists(databasePath));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("RESERVED")]
    public void HostReservedRun_RequiresDirectoryReservedWithExactId(string? reservedDirectoryName)
    {
        using var workspace = TemporaryWorkspace.Create(output);
        if (reservedDirectoryName is not null)
        {
            Directory.CreateDirectory(Path.Combine(workspace.Path, "runs", reservedDirectoryName));
        }

        var exception = Assert.Throws<InvalidOperationException>(() => CreateStore(CreateHostReservedOptions(workspace.Path, "reserved")));

        Assert.Equal($"Dashboard run 'reserved' has not been reserved in '{workspace.Path}'.", exception.Message);
    }

    [Theory]
    [InlineData(null, DashboardPersistenceMode.Run)]
    [InlineData("reserved", DashboardPersistenceMode.Resume)]
    public void HostReservedRun_RequiresRunIdAndRunPersistence(string? runId, DashboardPersistenceMode persistenceMode)
    {
        using var workspace = TemporaryWorkspace.Create(output);
        var options = CreateHostReservedOptions(workspace.Path, runId);
        options.Value.Data.PersistenceMode = persistenceMode;

        var exception = Assert.Throws<InvalidOperationException>(() => CreateStore(options));

        Assert.Equal("A Dashboard run reserved by its host requires a run ID and Run persistence.", exception.Message);
    }

    private static IOptions<DashboardOptions> CreateHostReservedOptions(string dataDirectory, string? runId)
    {
        var options = Options.Create(new DashboardOptions { Data = new() { Directory = dataDirectory, PersistenceMode = DashboardPersistenceMode.Run } });
        options.Value.Run.RunId = runId;
        options.Value.Run.ReservedByHost = true;
        return options;
    }

    private static DashboardRunStore CreateStore(IOptions<DashboardOptions> options) =>
        new(options, NullLogger<DashboardRunStore>.Instance, TimeProvider.System, new Aspire.Shared.TemporaryStorage());

    [Fact]
    public void ResumeRejectsActiveAndMissingRuns()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        var options = Options.Create(new DashboardOptions { Data = new() { Directory = workspace.Path, PersistenceMode = DashboardPersistenceMode.Run } });
        options.Value.Run.RunId = "retained";
        using (var store = CreateStore())
        {
            store.PublishRun();
            options.Value.Data.PersistenceMode = DashboardPersistenceMode.Resume;
            options.Value.Run.RunId = "RETAINED";
            var inUse = Assert.Throws<InvalidOperationException>(CreateStore);
            Assert.Contains("already in use", inUse.Message);
        }

        var missingDatabase = Assert.Throws<InvalidOperationException>(CreateStore);
        Assert.Contains("missing or incompatible database", missingDatabase.Message);
        var retained = Assert.Single(DashboardRunHistory.ReadRuns(workspace.Path, null));
        Assert.Equal("retained", retained.RunId);
        Assert.True(retained.CleanShutdown);

        options.Value.Run.RunId = "unknown";
        var missingRun = Assert.Throws<InvalidOperationException>(CreateStore);
        Assert.Contains("is missing", missingRun.Message);
        Assert.Single(DashboardRunHistory.ReadRuns(workspace.Path, null));

        DashboardRunStore CreateStore() =>
            new(options, NullLogger<DashboardRunStore>.Instance, TimeProvider.System, new Aspire.Shared.TemporaryStorage());
    }

    [Fact]
    public async Task ProvenanceSurvivesPinningAndShutdown()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        var options = Options.Create(new DashboardOptions { Data = new() { Directory = workspace.Path, PersistenceMode = DashboardPersistenceMode.Run } });
        options.Value.Run = new DashboardRunOptions
        {
            RunId = "provenance",
            Metadata = new()
            {
                ["gitCommit"] = "commit",
                ["gitIsDirty"] = "true",
                ["gitRepository"] = "https://example.invalid/Owner/repo.git",
                ["gitBranch"] = "Feature/Initial",
                ["customKey"] = "initial-value"
            }
        };
        using (var store = new DashboardRunStore(options, NullLogger<DashboardRunStore>.Instance, TimeProvider.System, new Aspire.Shared.TemporaryStorage()))
        {
            options.Value.Run.Metadata["gitCommit"] = "watch-update";
            options.Value.Run.Metadata["gitRepository"] = "https://example.invalid/Changed.git";
            options.Value.Run.Metadata["gitBranch"] = "Feature/Updated";
            options.Value.Run.Metadata["customKey"] = "updated-value";
            store.PublishRun();
            store.SetRunPinned(store.GetCurrentRun(), true);
        }
        var metadata = DashboardRunHistory.ReadRun(workspace.Path, "provenance", null)!;
        Assert.Equal("commit", metadata.Metadata["gitCommit"]);
        Assert.Equal("true", metadata.Metadata["gitIsDirty"]);
        Assert.Equal("https://example.invalid/Owner/repo.git", metadata.Metadata["gitRepository"]);
        Assert.Equal("Feature/Initial", metadata.Metadata["gitBranch"]);
        Assert.Equal("initial-value", metadata.Metadata["customKey"]);
        Assert.True(metadata.IsPinned);
        Assert.True(metadata.CleanShutdown);
        var catalog = Assert.Single(DashboardRunHistory.ReadRuns(workspace.Path, null));
        Assert.Equal(metadata.Metadata, catalog.Metadata);
        var json = await File.ReadAllTextAsync(Path.Combine(workspace.Path, "runs", "provenance", "run.json"));
        await Verifier.Verify(json, "json")
            .AddScrubber(builder => builder
                .Replace(JsonSerializer.Serialize(metadata.StartedAtUtc), "\"TIMESTAMP\"")
                .Replace(JsonSerializer.Serialize(metadata.EndedAtUtc), "\"TIMESTAMP\""))
            .UseDirectory("Snapshots");
    }

    [Fact]
    public async Task EnvironmentMetadata_PreservesKeyAndValueCaseInRunJson()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        // A unique provider prefix isolates real environment variables from parallel tests.
        var prefix = $"ASPIRE_RUN_METADATA_TEST_{Guid.NewGuid():N}_";
        var appHostPath = Path.Combine(workspace.Path, "AppHost.cs");
        var environment = new Dictionary<string, string>
        {
            [prefix + "DASHBOARD__RUN__RUNID"] = "environment-case",
            [prefix + "DASHBOARD__RUN__METADATA__appHostPath"] = appHostPath,
            [prefix + "DASHBOARD__RUN__METADATA__gItCoMmIt"] = "AbCdEf",
            [prefix + "DASHBOARD__RUN__METADATA__gItRePoSiToRy"] = "https://example.invalid/Owner/MiXeD.git",
            [prefix + "DASHBOARD__RUN__METADATA__gItBrAnCh"] = "Feature/MiXeD",
            [prefix + "DASHBOARD__RUN__METADATA__CUSTOMkey"] = "MiXeD value",
            [prefix + "DASHBOARD__RUN__METADATA__emptyValue"] = string.Empty
        };
        try
        {
            foreach (var (key, value) in environment)
            {
                Environment.SetEnvironmentVariable(key, value);
            }
            var configuration = new ConfigurationBuilder().AddEnvironmentVariables(prefix).Build();
            var dashboardOptions = new DashboardOptions { Data = new() { Directory = workspace.Path, PersistenceMode = DashboardPersistenceMode.Run } };
            configuration.GetSection("Dashboard").Bind(dashboardOptions);
            using (var store = new DashboardRunStore(Options.Create(dashboardOptions), NullLogger<DashboardRunStore>.Instance, TimeProvider.System, new Aspire.Shared.TemporaryStorage()))
            {
                store.PublishRun();
            }

            var run = DashboardRunHistory.ReadRun(workspace.Path, "environment-case", appHostPath)!;
            Assert.Equal("AbCdEf", run.Metadata["GITCOMMIT"]);
            using var json = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(workspace.Path, "runs", "environment-case", "run.json")));
            await Verifier.Verify(json.RootElement.GetProperty("metadata").GetRawText()
                .Replace(JsonSerializer.Serialize(appHostPath), "\"APPHOST_PATH\"", StringComparison.Ordinal), "json")
                .UseDirectory("Snapshots");
        }
        finally
        {
            foreach (var key in environment.Keys)
            {
                Environment.SetEnvironmentVariable(key, null);
            }
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void LegacyProvenance_IsImportedWithoutReplacingNestedMetadata(bool hasNestedMetadata, bool pascalCase)
    {
        using var workspace = TemporaryWorkspace.Create(output);
        var legacyPath = Path.Combine(workspace.Path, "legacy", "AppHost.cs");
        var nestedPath = Path.Combine(workspace.Path, "nested", "AppHost.cs");
        var metadata = Metadata("legacy", null) with
        {
            Metadata = hasNestedMetadata
                ? new() { ["ApPhOsTpAtH"] = nestedPath, ["gItCoMmIt"] = "nested-commit" }
                : new(),
            ExtensionData = new()
            {
                ["AppHostPath"] = JsonSerializer.SerializeToElement(legacyPath),
                ["GitCommit"] = JsonSerializer.SerializeToElement("legacy-commit"),
                ["GitIsDirty"] = JsonSerializer.SerializeToElement(true)
            }
        };
        Publish(workspace.Path, metadata);
        if (pascalCase)
        {
            File.WriteAllText(Path.Combine(workspace.Path, "runs", "legacy", "run.json"),
                JsonSerializer.Serialize(metadata, DashboardRunHistoryJsonContext.Default.DashboardRunMetadata));
        }

        var catalog = Assert.Single(DashboardRunHistory.ReadRuns(workspace.Path, hasNestedMetadata ? nestedPath : legacyPath));
        Assert.Equal(hasNestedMetadata ? "nested-commit" : "legacy-commit", catalog.Metadata["gitCommit"]);
        Assert.Equal("true", catalog.Metadata["gitIsDirty"]);
        string[] expectedKeys = hasNestedMetadata ? ["ApPhOsTpAtH", "gItCoMmIt", "gitIsDirty"] : ["appHostPath", "gitCommit", "gitIsDirty"];
        Assert.Equal(expectedKeys, catalog.Metadata.Keys);
    }

    [Fact]
    public void NonPersistentDashboardHasTemporaryCurrentDatabaseWithoutRetainedPublication()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        var missing = Path.Combine(workspace.Path, "missing");
        var options = Options.Create(new DashboardOptions { Data = new() { Directory = missing, PersistenceMode = DashboardPersistenceMode.None } });
        string temporaryDirectory;
        using (var store = new DashboardRunStore(options, NullLogger<DashboardRunStore>.Instance, TimeProvider.System, new Aspire.Shared.TemporaryStorage()))
        {
            temporaryDirectory = store.CurrentWorkingDirectory;
            store.PublishRun();
            store.PruneExpiredRuns();
            Assert.True(Directory.Exists(temporaryDirectory));
            Assert.Equal(Path.Combine(temporaryDirectory, DashboardRunStore.DatabaseFileName), store.DatabasePath);
            Assert.True(Assert.Single(store.GetRuns()).IsCurrent);
            Assert.Empty(DashboardRunHistory.ReadRuns(missing, null));
            Assert.False(Directory.Exists(missing));
        }
        Assert.False(Directory.Exists(temporaryDirectory));
        Assert.False(Directory.Exists(missing));
    }

    internal static DashboardRunMetadata Metadata(string id, string? appHostPath) => new()
    {
        RunId = id, SchemaVersion = DashboardRunHistory.SchemaVersion, StartedAtUtc = new DateTimeOffset(2026, 10, 12, 4, 0, 0, TimeSpan.Zero),
        ApplicationName = "Same name", DatabaseFileName = "dashboard.db",
        Metadata = appHostPath is null ? new() : new() { ["appHostPath"] = appHostPath }
    };

    internal static void Publish(string root, DashboardRunMetadata metadata)
    {
        var directory = Path.Combine(root, "runs", metadata.RunId);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "run.json"), JsonSerializer.Serialize(metadata, DashboardRunHistory.MetadataJson.DashboardRunMetadata));
    }
}
