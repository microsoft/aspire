// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Hosting.EntityFrameworkCore.Tests.TestServices;

namespace Aspire.Hosting.EntityFrameworkCore.Tests;

public class EFMigrationHistoryReaderTests
{
    [Theory]
    [InlineData("mssql://sa:pass@localhost:1433/appdb", nameof(EFDatabaseProviderKind.SqlServer))]
    [InlineData("jdbc:sqlserver://localhost:1433;databaseName=appdb", nameof(EFDatabaseProviderKind.SqlServer))]
    [InlineData("postgresql://postgres:pass@localhost:5432/appdb", nameof(EFDatabaseProviderKind.PostgreSql))]
    [InlineData("postgres://postgres:pass@localhost:5432/appdb", nameof(EFDatabaseProviderKind.PostgreSql))]
    [InlineData("jdbc:postgresql://localhost:5432/appdb", nameof(EFDatabaseProviderKind.PostgreSql))]
    [InlineData("mysql://root:pass@localhost:3306/appdb", nameof(EFDatabaseProviderKind.MySql))]
    [InlineData("jdbc:mysql://localhost:3306/appdb", nameof(EFDatabaseProviderKind.MySql))]
    [InlineData("sqlite:///tmp/app.db", nameof(EFDatabaseProviderKind.Sqlite))]
    [InlineData("jdbc:sqlite:/tmp/app.db", nameof(EFDatabaseProviderKind.Sqlite))]
    [InlineData("oracle://sys:pass@localhost:1521/orcl", nameof(EFDatabaseProviderKind.Oracle))]
    [InlineData("jdbc:oracle:thin:@//localhost:1521/orcl", nameof(EFDatabaseProviderKind.Oracle))]
    [InlineData("redis://localhost:6379", nameof(EFDatabaseProviderKind.Unknown))]
    public async Task DetectProviderAsync_DetectsFromConnectionPropertiesUri(string uri, string expectedProvider)
    {
        var expected = Enum.Parse<EFDatabaseProviderKind>(expectedProvider);
        var resource = new TestProviderDatabaseResource("db", "Server=localhost", uri: uri);

        var detected = await EFMigrationHistoryReader.DetectProviderAsync(
            resource,
            "Server=localhost",
            TestContext.Current.CancellationToken);

        Assert.Equal(expected, detected);
    }

    [Theory]
    [InlineData("Server=localhost,1433;Initial Catalog=appdb;User Id=sa;Password=pass;TrustServerCertificate=True", nameof(EFDatabaseProviderKind.SqlServer))]
    [InlineData("Host=localhost;Port=5432;Database=appdb;Username=postgres;Password=pass", nameof(EFDatabaseProviderKind.PostgreSql))]
    [InlineData("Server=localhost;Port=3306;Database=appdb;Uid=root;Pwd=pass", nameof(EFDatabaseProviderKind.MySql))]
    [InlineData("Data Source=app.db", nameof(EFDatabaseProviderKind.Sqlite))]
    [InlineData("Data Source=:memory:", nameof(EFDatabaseProviderKind.Sqlite))]
    [InlineData("Data Source=(DESCRIPTION=(ADDRESS=(PROTOCOL=TCP)(HOST=localhost)(PORT=1521)));User Id=sys;Password=pass", nameof(EFDatabaseProviderKind.Oracle))]
    [InlineData("localhost:6379,password=secret", nameof(EFDatabaseProviderKind.Unknown))]
    public void DetectProviderFromConnectionString_IdentifiesExpectedDialect(string connectionString, string expectedProvider)
    {
        var expected = Enum.Parse<EFDatabaseProviderKind>(expectedProvider);
        Assert.Equal(expected, EFMigrationHistoryReader.DetectProviderFromConnectionString(connectionString));
    }

    [Theory]
    [InlineData(nameof(EFDatabaseProviderKind.SqlServer), "__EFMigrationsHistory", null, "SELECT [MigrationId] FROM [__EFMigrationsHistory]")]
    [InlineData(nameof(EFDatabaseProviderKind.SqlServer), "__EFMigrationsHistory", "app", "SELECT [MigrationId] FROM [app].[__EFMigrationsHistory]")]
    [InlineData(nameof(EFDatabaseProviderKind.SqlServer), "my]table", "my]schema", "SELECT [MigrationId] FROM [my]]schema].[my]]table]")]
    [InlineData(nameof(EFDatabaseProviderKind.PostgreSql), "__EFMigrationsHistory", null, "SELECT \"MigrationId\" FROM \"__EFMigrationsHistory\"")]
    [InlineData(nameof(EFDatabaseProviderKind.PostgreSql), "__EFMigrationsHistory", "app", "SELECT \"MigrationId\" FROM \"app\".\"__EFMigrationsHistory\"")]
    [InlineData(nameof(EFDatabaseProviderKind.PostgreSql), "my\"table", "my\"schema", "SELECT \"MigrationId\" FROM \"my\"\"schema\".\"my\"\"table\"")]
    [InlineData(nameof(EFDatabaseProviderKind.MySql), "__EFMigrationsHistory", null, "SELECT `MigrationId` FROM `__EFMigrationsHistory`")]
    [InlineData(nameof(EFDatabaseProviderKind.MySql), "__EFMigrationsHistory", "app", "SELECT `MigrationId` FROM `app`.`__EFMigrationsHistory`")]
    [InlineData(nameof(EFDatabaseProviderKind.MySql), "my`table", "my`schema", "SELECT `MigrationId` FROM `my``schema`.`my``table`")]
    [InlineData(nameof(EFDatabaseProviderKind.Sqlite), "__EFMigrationsHistory", null, "SELECT \"MigrationId\" FROM \"__EFMigrationsHistory\"")]
    [InlineData(nameof(EFDatabaseProviderKind.Oracle), "__EFMigrationsHistory", "APP", "SELECT \"MigrationId\" FROM \"APP\".\"__EFMigrationsHistory\"")]
    public void BuildSelectMigrationIdsQuery_QuotesAndEscapesPerProvider(
        string providerName,
        string tableName,
        string? schemaName,
        string expectedSql)
    {
        var provider = Enum.Parse<EFDatabaseProviderKind>(providerName);
        var sql = EFMigrationHistoryReader.BuildSelectMigrationIdsQuery(provider, tableName, schemaName);

        Assert.Equal(expectedSql, sql);
    }

    [Fact]
    public async Task TryReadAppliedMigrationIdsAsync_ReturnsAppliedIdsAndSetsTimeout()
    {
        var connection = new FakeDbConnection
        {
            AppliedMigrationIds = ["20250101_Initial", "20250201_AddOrders"]
        };

        var (success, applied, failureReason) = await EFMigrationHistoryReader.TryReadAppliedMigrationIdsAsync(
            EFDatabaseProviderKind.PostgreSql,
            "Host=localhost;Database=appdb",
            EFDatabaseUpdateOptions.DefaultMigrationsHistoryTableName,
            schemaName: "custom",
            (_, _) => connection,
            TestContext.Current.CancellationToken);

        Assert.True(success, failureReason);
        Assert.NotNull(applied);
        Assert.Contains("20250101_initial", applied); // case-insensitive lookup
        Assert.Contains("20250201_AddOrders", applied);
        Assert.Equal(
            ["SELECT \"MigrationId\" FROM \"custom\".\"__EFMigrationsHistory\""],
            connection.ExecutedCommands);
        Assert.Equal(5, connection.LastCommandTimeout);
    }

    [Fact]
    public async Task TryReadAppliedMigrationIdsAsync_ReturnsFalseWhenHistoryTableMissing()
    {
        var connection = new FakeDbConnection
        {
            ExceptionOnExecute = new FakeDbException("Invalid object name '__EFMigrationsHistory'.")
        };

        var (success, applied, failureReason) = await EFMigrationHistoryReader.TryReadAppliedMigrationIdsAsync(
            EFDatabaseProviderKind.SqlServer,
            "Server=localhost;Database=appdb",
            EFDatabaseUpdateOptions.DefaultMigrationsHistoryTableName,
            schemaName: null,
            (_, _) => connection,
            TestContext.Current.CancellationToken);

        Assert.False(success);
        Assert.Null(applied);
        Assert.Contains("__EFMigrationsHistory", failureReason);
    }

    [Fact]
    public async Task TryReadAppliedMigrationIdsAsync_PropagatesCancellation()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var connection = new FakeDbConnection();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            EFMigrationHistoryReader.TryReadAppliedMigrationIdsAsync(
                EFDatabaseProviderKind.PostgreSql,
                "Host=localhost;Database=appdb",
                EFDatabaseUpdateOptions.DefaultMigrationsHistoryTableName,
                schemaName: null,
                (_, _) => connection,
                cts.Token));
    }

    [Fact]
    public async Task TryReadAppliedMigrationIdsAsync_DisablesPoolingInConnectionString()
    {
        string? capturedConnectionString = null;
        var connection = new FakeDbConnection
        {
            AppliedMigrationIds = ["20250101_Initial"]
        };

        var (success, _, failureReason) = await EFMigrationHistoryReader.TryReadAppliedMigrationIdsAsync(
            EFDatabaseProviderKind.PostgreSql,
            "Host=localhost;Database=appdb",
            EFDatabaseUpdateOptions.DefaultMigrationsHistoryTableName,
            schemaName: null,
            (_, cs) =>
            {
                capturedConnectionString = cs;
                return connection;
            },
            TestContext.Current.CancellationToken);

        Assert.True(success, failureReason);
        Assert.NotNull(capturedConnectionString);
        Assert.Contains("pooling=False", capturedConnectionString, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TryPrepareFastPathConnectionString_DisablesPoolingOnUriConnectionStrings()
    {
        var ok = EFMigrationHistoryReader.TryPrepareFastPathConnectionString(
            EFDatabaseProviderKind.PostgreSql,
            "postgresql://postgres:pass@localhost:5432/appdb",
            out var prepared,
            out var reason);

        Assert.True(ok, reason);
        Assert.Equal("postgresql://postgres:pass@localhost:5432/appdb?pooling=false", prepared);
    }

    [Fact]
    public void TryPrepareFastPathConnectionString_SqliteRequiresExistingRootedFileAndForcesReadOnlyNoPooling()
    {
        Assert.False(EFMigrationHistoryReader.TryPrepareFastPathConnectionString(
            EFDatabaseProviderKind.Sqlite,
            "Data Source=app.db",
            out _,
            out _));

        Assert.False(EFMigrationHistoryReader.TryPrepareFastPathConnectionString(
            EFDatabaseProviderKind.Sqlite,
            "Data Source=:memory:",
            out _,
            out _));

        var tempDir = Directory.CreateTempSubdirectory();
        try
        {
            var missingDb = Path.Combine(tempDir.FullName, "missing.db");
            Assert.False(EFMigrationHistoryReader.TryPrepareFastPathConnectionString(
                EFDatabaseProviderKind.Sqlite,
                $"Data Source={missingDb}",
                out _,
                out _));

            var existingDb = Path.Combine(tempDir.FullName, "existing.db");
            File.WriteAllBytes(existingDb, []);

            var ok = EFMigrationHistoryReader.TryPrepareFastPathConnectionString(
                EFDatabaseProviderKind.Sqlite,
                $"Data Source={existingDb}",
                out var prepared,
                out var reason);

            Assert.True(ok, reason);
            Assert.Contains("mode=ReadOnly", prepared, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("pooling=False", prepared, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task TryReadAppliedMigrationIdsAsync_BoundsConnectionOpenWithTimeoutAndReturnsInconclusive()
    {
        var connection = new FakeDbConnection
        {
            OpenDelay = TimeSpan.FromSeconds(30)
        };

        var (success, applied, failureReason) = await EFMigrationHistoryReader.TryReadAppliedMigrationIdsAsync(
            EFDatabaseProviderKind.SqlServer,
            "Server=localhost;Database=appdb",
            EFDatabaseUpdateOptions.DefaultMigrationsHistoryTableName,
            schemaName: null,
            (_, _) => connection,
            timeout: TimeSpan.FromMilliseconds(50),
            TestContext.Current.CancellationToken);

        Assert.False(success);
        Assert.Null(applied);
        Assert.Contains("Timed out", failureReason);
    }

    [Theory]
    [InlineData("Aspire.Hosting.ApplicationModel.MySqlServerResource", nameof(EFDatabaseProviderKind.MySql))]
    [InlineData("Aspire.Hosting.ApplicationModel.MySqlDatabaseResource", nameof(EFDatabaseProviderKind.MySql))]
    [InlineData("Aspire.Hosting.ApplicationModel.SqlServerDatabaseResource", nameof(EFDatabaseProviderKind.SqlServer))]
    [InlineData("Aspire.Hosting.Azure.AzureSqlDatabaseResource", nameof(EFDatabaseProviderKind.SqlServer))]
    [InlineData("Aspire.Hosting.ApplicationModel.PostgresDatabaseResource", nameof(EFDatabaseProviderKind.PostgreSql))]
    [InlineData("CommunityToolkit.Aspire.Hosting.Sqlite.SqliteResource", nameof(EFDatabaseProviderKind.Sqlite))]
    [InlineData("Aspire.Hosting.ApplicationModel.OracleDatabaseResource", nameof(EFDatabaseProviderKind.Oracle))]
    public void DetectProviderFromResourceTypeName_MatchesMySqlBeforeSqlServer(string typeName, string expectedProvider)
    {
        var expected = Enum.Parse<EFDatabaseProviderKind>(expectedProvider);
        Assert.Equal(expected, EFMigrationHistoryReader.DetectProviderFromResourceTypeName(typeName));
    }
}
