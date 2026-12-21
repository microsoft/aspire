// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIREDOTNETTOOL, ASPIREPROJECTS001

using Aspire.Hosting.Dotnet;
using Aspire.Hosting.EntityFrameworkCore.Tests.TestServices;
using Aspire.Hosting.Utils;
using Aspire.TestUtilities;
using Npgsql;

namespace Aspire.Hosting.EntityFrameworkCore.Tests;

public class EFMigrationSkipStartupFunctionalTests(ITestOutputHelper testOutputHelper)
{
    [Fact]
    [RequiresFeature(TestFeature.ContainerRuntime)]
    public async Task StartupDatabaseUpdate_SkipsDotnetEfOnlyWhenPostgresHistoryContainsAllMigrations()
    {
        using var startupCts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        startupCts.CancelAfter(TimeSpan.FromMinutes(5));

        using var workspace = new MigrationWorkspace("Api.AppDbContext", "20250101_Initial", "20250202_Second");
        using var builder = TestDistributedApplicationBuilder.CreateWithTestContainerRegistry(testOutputHelper);
        var db = builder.AddPostgres("pg").AddDatabase("appdb");

        // Only the project's metadata is needed, so never launch it.
        var migrations = builder.AddResource(new DotnetProjectResource("api", Path.GetDirectoryName(workspace.ProjectPath)!))
            .WithAnnotation(new TargetProjectMetadata(workspace.ProjectPath, workspace.DllPath))
            .WithExplicitStart()
            .AddEFMigrations("migrations", "Api.AppDbContext")
            .WithReference(db)
            .WaitFor(db);

        // Fake only dotnet-ef. Leaving ConnectionFactory unset exercises provider detection, driver discovery
        // and the history query against the real database.
        var tool = new TestEfTool();
        migrations.Resource.ToolResource = tool.Resource;
        var options = new EFDatabaseUpdateOptions { SkipIfNoPendingMigrations = true };

        using var app = builder.Build();
        await app.StartAsync(startupCts.Token);
        await app.ResourceNotifications.WaitForResourceHealthyAsync(db.Resource.Name, startupCts.Token);

        using var testCts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        testCts.CancelAfter(TimeSpan.FromMinutes(2));
        var token = testCts.Token;

        await using var connection = new NpgsqlConnection(await db.Resource.ConnectionStringExpression.GetValueAsync(token));
        await connection.OpenAsync(token);

        // A new database has no history table.
        await RunStartupUpdateAsync(expectedInvocations: 1);

        // Matches the table that Npgsql.EntityFrameworkCore.PostgreSQL creates.
        await ExecuteSqlAsync("""
            CREATE TABLE "__EFMigrationsHistory" (
                "MigrationId" character varying(150) NOT NULL,
                "ProductVersion" character varying(32) NOT NULL,
                CONSTRAINT "PK___EFMigrationsHistory" PRIMARY KEY ("MigrationId")
            );
            INSERT INTO "__EFMigrationsHistory" VALUES ('20250101_Initial', '10.0.0');
            """);
        await RunStartupUpdateAsync(expectedInvocations: 2);

        await ExecuteSqlAsync("""INSERT INTO "__EFMigrationsHistory" VALUES ('20250202_Second', '10.0.0');""");
        await RunStartupUpdateAsync(expectedInvocations: 2);

        await app.StopAsync(token);

        async Task RunStartupUpdateAsync(int expectedInvocations)
        {
            var result = await EFResourceBuilderExtensions.ExecuteStartupDatabaseUpdateAsync(
                app.Services,
                migrations.Resource,
                options,
                token);

            Assert.True(result.Success, result.Message);
            Assert.Equal(expectedInvocations, tool.Invocations.Count);
        }

        async Task ExecuteSqlAsync(string sql)
        {
            await using var command = new NpgsqlCommand(sql, connection);
            await command.ExecuteNonQueryAsync(token);
        }
    }
}
