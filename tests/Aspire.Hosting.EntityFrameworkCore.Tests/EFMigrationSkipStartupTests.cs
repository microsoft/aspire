// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIREDOTNETTOOL, ASPIREEXTENSION001, ASPIREPROJECTS001

using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Dotnet;
using Aspire.Hosting.EntityFrameworkCore.Tests.TestServices;
using Aspire.Hosting.Utils;
using Microsoft.Extensions.DependencyInjection;

namespace Aspire.Hosting.EntityFrameworkCore.Tests;

public class EFMigrationSkipStartupTests
{
    [Fact]
    public async Task RunDatabaseUpdateOnStart_DefaultAlwaysInvokesDotnetEf()
    {
        using var workspace = new MigrationWorkspace("MyApp.AppDbContext", "20250101_Initial");
        using var builder = TestDistributedApplicationBuilder.Create();
        var db = builder.AddResource(new TestProviderDatabaseResource("db", "Server=localhost;Database=app", uri: "mssql://sa:pass@localhost:1433/app"));
        var project = AddProjectWithTarget(builder, "api", workspace.ProjectPath, workspace.DllPath);
        var migrations = project.AddEFMigrations("migrations", "MyApp.AppDbContext")
            .WithReference(db)
            .RunDatabaseUpdateOnStart();

        var tool = new TestEfTool();
        migrations.Resource.ToolResource = tool.Resource;
        using var app = builder.Build();
        var token = TestContext.Current.CancellationToken;

        await builder.Eventing.PublishAsync(
            new BeforeStartEvent(app.Services, app.Services.GetRequiredService<DistributedApplicationModel>()), token);
        await app.ResourceNotifications.WaitForResourceAsync(migrations.Resource.Name, KnownResourceStates.Finished, token);

        Assert.Single(tool.Invocations);
    }

    [Fact]
    public async Task RunDatabaseUpdateOnStart_SkipsDotnetEfWhenAllCompiledMigrationsAreApplied()
    {
        using var workspace = new MigrationWorkspace("MyApp.AppDbContext", "20250101_Initial", "20250201_AddOrders");
        using var builder = TestDistributedApplicationBuilder.Create();
        var db = builder.AddResource(new TestProviderDatabaseResource("db", "Server=localhost;Database=app", uri: "mssql://sa:pass@localhost:1433/app"));
        var project = AddProjectWithTarget(builder, "api", workspace.ProjectPath, workspace.DllPath);

        var fakeConnection = new FakeDbConnection
        {
            // Include case variation and an extra migration from another branch; all compiled IDs are present.
            AppliedMigrationIds = ["20250101_initial", "20250201_AddOrders", "20250301_FeatureBranch"]
        };

        var migrations = project.AddEFMigrations("migrations", "MyApp.AppDbContext")
            .WithReference(db)
            .RunDatabaseUpdateOnStart(options =>
            {
                options.SkipIfNoPendingMigrations = true;
                options.ConnectionFactory = (_, _) => fakeConnection;
            });

        // Dependent resources waiting for completion must unblock when startup skips dotnet-ef.
        project.WaitForCompletion(migrations);

        var tool = new TestEfTool();
        migrations.Resource.ToolResource = tool.Resource;
        using var app = builder.Build();
        var token = TestContext.Current.CancellationToken;

        await builder.Eventing.PublishAsync(
            new BeforeStartEvent(app.Services, app.Services.GetRequiredService<DistributedApplicationModel>()), token);
        await app.ResourceNotifications.WaitForResourceAsync(migrations.Resource.Name, KnownResourceStates.Finished, token);
        await app.ResourceNotifications.WaitForDependenciesAsync(project.Resource, token);

        Assert.Empty(tool.Invocations);
        Assert.False(migrations.Resource.IsExecutingCommand);
        Assert.Equal(
            ["SELECT [MigrationId] FROM [__EFMigrationsHistory]"],
            fakeConnection.ExecutedCommands);
    }

    [Fact]
    public async Task RunDatabaseUpdateOnStart_InvokesDotnetEfWhenMigrationIsPending()
    {
        using var workspace = new MigrationWorkspace("MyApp.AppDbContext", "20250101_Initial", "20250201_AddOrders");
        using var builder = TestDistributedApplicationBuilder.Create();
        var db = builder.AddResource(new TestProviderDatabaseResource("db", "Host=localhost;Database=app", uri: "postgresql://postgres:pass@localhost:5432/app"));
        var project = AddProjectWithTarget(builder, "api", workspace.ProjectPath, workspace.DllPath);

        var fakeConnection = new FakeDbConnection
        {
            AppliedMigrationIds = ["20250101_Initial"]
        };

        var migrations = project.AddEFMigrations("migrations", "MyApp.AppDbContext")
            .WithReference(db)
            .RunDatabaseUpdateOnStart(options =>
            {
                options.SkipIfNoPendingMigrations = true;
                options.MigrationsHistoryTableName = "__CustomHistory";
                options.MigrationsHistoryTableSchema = "app";
                options.ConnectionFactory = (_, _) => fakeConnection;
            });

        var tool = new TestEfTool();
        migrations.Resource.ToolResource = tool.Resource;
        using var app = builder.Build();
        var token = TestContext.Current.CancellationToken;

        await builder.Eventing.PublishAsync(
            new BeforeStartEvent(app.Services, app.Services.GetRequiredService<DistributedApplicationModel>()), token);
        await app.ResourceNotifications.WaitForResourceAsync(migrations.Resource.Name, KnownResourceStates.Finished, token);

        Assert.Single(tool.Invocations);
        Assert.Equal(
            ["SELECT \"MigrationId\" FROM \"app\".\"__CustomHistory\""],
            fakeConnection.ExecutedCommands);
    }

    [Fact]
    public async Task RunDatabaseUpdateOnStart_FallsBackToDotnetEfWhenHistoryTableDoesNotExist()
    {
        using var workspace = new MigrationWorkspace("MyApp.AppDbContext", "20250101_Initial");
        using var builder = TestDistributedApplicationBuilder.Create();
        var db = builder.AddResource(new TestProviderDatabaseResource("db", "Server=localhost;Database=app", uri: "mssql://sa:pass@localhost:1433/app"));
        var project = AddProjectWithTarget(builder, "api", workspace.ProjectPath, workspace.DllPath);

        var fakeConnection = new FakeDbConnection
        {
            ExceptionOnExecute = new FakeDbException("Invalid object name '__EFMigrationsHistory'.")
        };

        var migrations = project.AddEFMigrations("migrations", "MyApp.AppDbContext")
            .WithReference(db)
            .RunDatabaseUpdateOnStart(options =>
            {
                options.SkipIfNoPendingMigrations = true;
                options.ConnectionFactory = (_, _) => fakeConnection;
            });

        var tool = new TestEfTool();
        migrations.Resource.ToolResource = tool.Resource;
        using var app = builder.Build();
        var token = TestContext.Current.CancellationToken;

        await builder.Eventing.PublishAsync(
            new BeforeStartEvent(app.Services, app.Services.GetRequiredService<DistributedApplicationModel>()), token);
        await app.ResourceNotifications.WaitForResourceAsync(migrations.Resource.Name, KnownResourceStates.Finished, token);

        Assert.Single(tool.Invocations);
    }

    [Fact]
    public async Task ManualUpdateDatabaseCommand_AlwaysInvokesDotnetEfEvenWhenSkipConfigured()
    {
        using var workspace = new MigrationWorkspace("MyApp.AppDbContext", "20250101_Initial");
        using var builder = TestDistributedApplicationBuilder.Create();
        var db = builder.AddResource(new TestProviderDatabaseResource("db", "Server=localhost;Database=app", uri: "mssql://sa:pass@localhost:1433/app"));
        var project = AddProjectWithTarget(builder, "api", workspace.ProjectPath, workspace.DllPath);

        var migrations = project.AddEFMigrations("migrations", "MyApp.AppDbContext")
            .WithReference(db)
            .RunDatabaseUpdateOnStart(options =>
            {
                options.SkipIfNoPendingMigrations = true;
                options.ConnectionFactory = (_, _) => new FakeDbConnection { AppliedMigrationIds = ["20250101_Initial"] };
            });

        var tool = new TestEfTool();
        migrations.Resource.ToolResource = tool.Resource;
        using var app = builder.Build();
        var token = TestContext.Current.CancellationToken;

        // Startup skips dotnet-ef because the database is up to date.
        await builder.Eventing.PublishAsync(
            new BeforeStartEvent(app.Services, app.Services.GetRequiredService<DistributedApplicationModel>()), token);
        await app.ResourceNotifications.WaitForResourceAsync(migrations.Resource.Name, KnownResourceStates.Finished, token);
        Assert.Empty(tool.Invocations);

        // Manual dashboard Update Database command still invokes dotnet-ef unconditionally.
        var commandResult = await app.Services.GetRequiredService<ResourceCommandService>()
            .ExecuteCommandAsync(migrations.Resource, "ef-database-update", token);

        Assert.True(commandResult.Success, commandResult.Message);
        Assert.Single(tool.Invocations);
    }

    [Fact]
    public async Task RunDatabaseUpdateOnStart_CustomCallbackPopulatesContextAndSkipsWhenFalse()
    {
        using var workspace = new MigrationWorkspace("MyApp.AppDbContext", "20250101_Initial", "20250201_V2");
        using var builder = TestDistributedApplicationBuilder.Create();
        var db = builder.AddResource(new TestProviderDatabaseResource("db", "Data Source=app.db"));
        var project = AddProjectWithTarget(builder, "api", workspace.ProjectPath, workspace.DllPath);

        EFMigrationCheckContext? capturedContext = null;
        var migrations = project.AddEFMigrations("migrations", "MyApp.AppDbContext")
            .WithReference(db)
            .RunDatabaseUpdateOnStart(options =>
            {
                // Setting HasPendingMigrationsAsync automatically enables the pending check.
                options.MigrationsHistoryTableName = "__CustomHistory";
                options.MigrationsHistoryTableSchema = "custom";
                options.HasPendingMigrationsAsync = (ctx, _) =>
                {
                    capturedContext = ctx;
                    return ValueTask.FromResult(false);
                };
            });

        var tool = new TestEfTool();
        migrations.Resource.ToolResource = tool.Resource;
        using var app = builder.Build();
        var token = TestContext.Current.CancellationToken;

        await builder.Eventing.PublishAsync(
            new BeforeStartEvent(app.Services, app.Services.GetRequiredService<DistributedApplicationModel>()), token);
        await app.ResourceNotifications.WaitForResourceAsync(migrations.Resource.Name, KnownResourceStates.Finished, token);

        Assert.Empty(tool.Invocations);
        Assert.NotNull(capturedContext);
        Assert.Same(migrations.Resource, capturedContext.Resource);
        Assert.Same(app.Services, capturedContext.Services);
        Assert.NotNull(capturedContext.Logger);
        Assert.Equal("Data Source=app.db", capturedContext.ConnectionString);
        Assert.Equal("__CustomHistory", capturedContext.MigrationsHistoryTableName);
        Assert.Equal("custom", capturedContext.MigrationsHistoryTableSchema);
        Assert.Equal(["20250101_Initial", "20250201_V2"], capturedContext.CompiledMigrationIds);
    }

    [Fact]
    public async Task RunDatabaseUpdateOnStart_CustomCallbackExceptionMarksResourceFailedToStart()
    {
        using var workspace = new MigrationWorkspace("MyApp.AppDbContext", "20250101_Initial");
        using var builder = TestDistributedApplicationBuilder.Create();
        var project = AddProjectWithTarget(builder, "api", workspace.ProjectPath, workspace.DllPath);
        var migrations = project.AddEFMigrations("migrations", "MyApp.AppDbContext")
            .RunDatabaseUpdateOnStart(options =>
            {
                options.HasPendingMigrationsAsync = (_, _) =>
                    ValueTask.FromException<bool>(new InvalidOperationException("Custom check exploded"));
            });

        var tool = new TestEfTool();
        migrations.Resource.ToolResource = tool.Resource;
        using var app = builder.Build();
        var token = TestContext.Current.CancellationToken;

        await builder.Eventing.PublishAsync(
            new BeforeStartEvent(app.Services, app.Services.GetRequiredService<DistributedApplicationModel>()), token);
        await app.ResourceNotifications.WaitForResourceAsync(migrations.Resource.Name, KnownResourceStates.FailedToStart, token);

        Assert.Empty(tool.Invocations);
        Assert.False(migrations.Resource.IsExecutingCommand);
    }

    [Fact]
    public async Task RunDatabaseUpdateOnStart_CustomCallbackInternalCancellationMarksFailedToStart()
    {
        using var workspace = new MigrationWorkspace("MyApp.AppDbContext", "20250101_Initial");
        using var builder = TestDistributedApplicationBuilder.Create();
        var project = AddProjectWithTarget(builder, "api", workspace.ProjectPath, workspace.DllPath);
        var migrations = project.AddEFMigrations("migrations", "MyApp.AppDbContext")
            .RunDatabaseUpdateOnStart(options =>
            {
                // Simulate an internal HTTP or DB timeout (TaskCanceledException) while startup itself is NOT canceled.
                options.HasPendingMigrationsAsync = (_, _) =>
                    ValueTask.FromException<bool>(new TaskCanceledException("Internal timeout"));
            });
        project.WaitForCompletion(migrations);

        var tool = new TestEfTool();
        migrations.Resource.ToolResource = tool.Resource;
        using var app = builder.Build();
        var token = TestContext.Current.CancellationToken;

        await builder.Eventing.PublishAsync(
            new BeforeStartEvent(app.Services, app.Services.GetRequiredService<DistributedApplicationModel>()), token);
        await app.ResourceNotifications.WaitForResourceAsync(migrations.Resource.Name, KnownResourceStates.FailedToStart, token);

        Assert.Empty(tool.Invocations);
        Assert.False(migrations.Resource.IsExecutingCommand);
        await Assert.ThrowsAsync<DistributedApplicationException>(
            () => app.ResourceNotifications.WaitForDependenciesAsync(project.Resource, token));
    }

    [Fact]
    public async Task RunDatabaseUpdateOnStart_SkipsWithoutBuildTargetByProbingBinLayoutAndDisablesPooling()
    {
        var tempDir = Directory.CreateTempSubdirectory();
        try
        {
            var projectPath = Path.Combine(tempDir.FullName, "Api.csproj");
            File.WriteAllText(projectPath, "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            var binDll = Path.Combine(tempDir.FullName, "bin", "Debug", "net10.0", "Api.dll");
            TestMigrationAssemblyBuilder.CreateAssembly(
                binDll,
                "Api",
                new MigrationSpec("Api.Migrations.Initial", "20250101_Initial", "Api.AppDbContext"));

            using var builder = TestDistributedApplicationBuilder.Create();
            var db = builder.AddResource(new TestProviderDatabaseResource("db", "Host=localhost;Database=app", uri: "postgresql://postgres:pass@localhost:5432/app"));
            // BuildTarget is null (matching the real runtime state when api waits on migrations before api starts).
            var project = builder.AddResource(new DotnetProjectResource("api", tempDir.FullName))
                .WithAnnotation(new TargetProjectMetadata(projectPath, targetDllPath: null));

            string? capturedConnectionString = null;
            var migrations = project.AddEFMigrations("migrations", "Api.AppDbContext")
                .WithReference(db)
                .RunDatabaseUpdateOnStart(options =>
                {
                    options.SkipIfNoPendingMigrations = true;
                    options.ConnectionFactory = (_, cs) =>
                    {
                        capturedConnectionString = cs;
                        return new FakeDbConnection { AppliedMigrationIds = ["20250101_Initial"] };
                    };
                });
            project.WaitFor(migrations);

            var tool = new TestEfTool();
            migrations.Resource.ToolResource = tool.Resource;
            using var app = builder.Build();
            var token = TestContext.Current.CancellationToken;

            await builder.Eventing.PublishAsync(
                new BeforeStartEvent(app.Services, app.Services.GetRequiredService<DistributedApplicationModel>()), token);
            await app.ResourceNotifications.WaitForResourceAsync(migrations.Resource.Name, KnownResourceStates.Finished, token);

            Assert.Empty(tool.Invocations);
            Assert.NotNull(capturedConnectionString);
            Assert.Contains("pooling=False", capturedConnectionString, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RunDatabaseUpdateOnStart_WaitsForCoordinatedBuildBeforePendingCheck()
    {
        using var workspace = new MigrationWorkspace("MyApp.AppDbContext", "20250101_Initial");
        using var builder = TestDistributedApplicationBuilder.Create();
        var buildEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var buildCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var checkInvoked = false;

        var project = AddProjectWithTarget(builder, "api", workspace.ProjectPath, workspace.DllPath)
            .WithAnnotation(new DotnetProgramBuildCompletionAnnotation((_, ct) =>
            {
                buildEntered.TrySetResult();
                return buildCompleted.Task.WaitAsync(ct);
            }));

        var migrations = project.AddEFMigrations("migrations", "MyApp.AppDbContext")
            .RunDatabaseUpdateOnStart(options =>
            {
                options.HasPendingMigrationsAsync = (_, _) =>
                {
                    checkInvoked = true;
                    return ValueTask.FromResult(false);
                };
            });

        var tool = new TestEfTool();
        migrations.Resource.ToolResource = tool.Resource;
        using var app = builder.Build();
        var token = TestContext.Current.CancellationToken;

        await builder.Eventing.PublishAsync(
            new BeforeStartEvent(app.Services, app.Services.GetRequiredService<DistributedApplicationModel>()), token);

        await buildEntered.Task.WaitAsync(token);
        Assert.False(checkInvoked);
        Assert.Empty(tool.Invocations);

        buildCompleted.SetResult();
        await app.ResourceNotifications.WaitForResourceAsync(migrations.Resource.Name, KnownResourceStates.Finished, token);

        Assert.True(checkInvoked);
        Assert.Empty(tool.Invocations);
    }

    [Fact]
    public async Task RunDatabaseUpdateOnStart_CalledMultipleTimesUsesLastWinsAndRunsOnce()
    {
        using var workspace = new MigrationWorkspace("MyApp.AppDbContext", "20250101_Initial");
        using var builder = TestDistributedApplicationBuilder.Create();
        var project = AddProjectWithTarget(builder, "api", workspace.ProjectPath, workspace.DllPath);
        var checkCalls = 0;

        var migrations = project.AddEFMigrations("migrations", "MyApp.AppDbContext")
            .RunDatabaseUpdateOnStart()
            .RunDatabaseUpdateOnStart(options =>
            {
                options.HasPendingMigrationsAsync = (_, _) =>
                {
                    Interlocked.Increment(ref checkCalls);
                    return ValueTask.FromResult(false);
                };
            });

        var tool = new TestEfTool();
        migrations.Resource.ToolResource = tool.Resource;
        using var app = builder.Build();
        var token = TestContext.Current.CancellationToken;

        await builder.Eventing.PublishAsync(
            new BeforeStartEvent(app.Services, app.Services.GetRequiredService<DistributedApplicationModel>()), token);
        await app.ResourceNotifications.WaitForResourceAsync(migrations.Resource.Name, KnownResourceStates.Finished, token);

        Assert.Equal(1, checkCalls);
        Assert.Empty(tool.Invocations);
    }

    [Fact]
    public async Task RunDatabaseUpdateOnStart_ResolvesConnectionStringFromStartupProjectReference()
    {
        using var workspace = new MigrationWorkspace("MyApp.AppDbContext", "20250101_Initial");
        using var builder = TestDistributedApplicationBuilder.Create();
        var db = builder.AddResource(new TestProviderDatabaseResource("db", "Server=localhost;Database=app", uri: "mssql://sa:pass@localhost:1433/app"));
        var project = AddProjectWithTarget(builder, "api", workspace.ProjectPath, workspace.DllPath)
            .WithReference(db);

        // Reference is on the startup project rather than on migrations directly.
        var migrations = project.AddEFMigrations("migrations", "MyApp.AppDbContext")
            .RunDatabaseUpdateOnStart(options =>
            {
                options.SkipIfNoPendingMigrations = true;
                options.ConnectionFactory = (_, _) => new FakeDbConnection { AppliedMigrationIds = ["20250101_Initial"] };
            });

        var tool = new TestEfTool();
        migrations.Resource.ToolResource = tool.Resource;
        using var app = builder.Build();
        var token = TestContext.Current.CancellationToken;

        await builder.Eventing.PublishAsync(
            new BeforeStartEvent(app.Services, app.Services.GetRequiredService<DistributedApplicationModel>()), token);
        await app.ResourceNotifications.WaitForResourceAsync(migrations.Resource.Name, KnownResourceStates.Finished, token);

        Assert.Empty(tool.Invocations);
    }

    [Fact]
    public async Task RunDatabaseUpdateOnStart_InvokesDotnetEfWhenMigrationReferencesAreAmbiguous()
    {
        using var workspace = new MigrationWorkspace("MyApp.AppDbContext", "20250101_Initial");
        using var builder = TestDistributedApplicationBuilder.Create();
        var migrated = builder.AddResource(new TestProviderDatabaseResource("migrated", "Host=localhost;Database=migrated", uri: "postgresql://localhost/migrated"));
        var other = builder.AddResource(new TestProviderDatabaseResource("other", "Host=localhost;Database=other", uri: "postgresql://localhost/other"));

        // The startup project's single reference must not be used to pick one of the two migration references.
        var migrations = AddProjectWithTarget(builder, "api", workspace.ProjectPath, workspace.DllPath)
            .WithReference(migrated)
            .AddEFMigrations("migrations", "MyApp.AppDbContext")
            .WithReference(migrated)
            .WithReference(other)
            .RunDatabaseUpdateOnStart(options =>
            {
                options.SkipIfNoPendingMigrations = true;
                options.ConnectionFactory = (_, _) => new FakeDbConnection { AppliedMigrationIds = ["20250101_Initial"] };
            });

        var tool = new TestEfTool();
        migrations.Resource.ToolResource = tool.Resource;
        using var app = builder.Build();
        var token = TestContext.Current.CancellationToken;

        await builder.Eventing.PublishAsync(
            new BeforeStartEvent(app.Services, app.Services.GetRequiredService<DistributedApplicationModel>()), token);
        await app.ResourceNotifications.WaitForResourceAsync(migrations.Resource.Name, KnownResourceStates.Finished, token);

        Assert.Single(tool.Invocations);
    }

    [Fact]
    public async Task RunDatabaseUpdateOnStart_DoesNotSkipWhenRequiresRebuildIsTrue()
    {
        using var workspace = new MigrationWorkspace("MyApp.AppDbContext", "20250101_Initial");
        using var builder = TestDistributedApplicationBuilder.Create();
        var db = builder.AddResource(new TestProviderDatabaseResource("db", "Server=localhost;Database=app", uri: "mssql://sa:pass@localhost:1433/app"));
        var project = AddProjectWithTarget(builder, "api", workspace.ProjectPath, workspace.DllPath);
        var migrations = project.AddEFMigrations("migrations", "MyApp.AppDbContext")
            .WithReference(db)
            .RunDatabaseUpdateOnStart(options =>
            {
                options.SkipIfNoPendingMigrations = true;
                options.ConnectionFactory = (_, _) => new FakeDbConnection { AppliedMigrationIds = ["20250101_Initial"] };
            });

        migrations.Resource.RequiresRebuild = true;

        var tool = new TestEfTool();
        migrations.Resource.ToolResource = tool.Resource;
        using var app = builder.Build();
        var token = TestContext.Current.CancellationToken;

        await builder.Eventing.PublishAsync(
            new BeforeStartEvent(app.Services, app.Services.GetRequiredService<DistributedApplicationModel>()), token);
        await app.ResourceNotifications.WaitForResourceAsync(migrations.Resource.Name, KnownResourceStates.Finished, token);

        Assert.Single(tool.Invocations);
    }

    [Fact]
    public async Task RunDatabaseUpdateOnStart_FindsSeparateMigrationsProjectAssemblyInStartupOutput()
    {
        var tempDir = Directory.CreateTempSubdirectory();
        try
        {
            var startupProjectPath = Path.Combine(tempDir.FullName, "Api", "Api.csproj");
            var migrationsProjectPath = Path.Combine(tempDir.FullName, "Data", "Data.csproj");
            Directory.CreateDirectory(Path.GetDirectoryName(startupProjectPath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(migrationsProjectPath)!);
            File.WriteAllText(startupProjectPath, "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            File.WriteAllText(migrationsProjectPath, "<Project Sdk=\"Microsoft.NET.Sdk\" />");

            var startupOutDir = Path.Combine(tempDir.FullName, "out");
            var startupDll = Path.Combine(startupOutDir, "Api.dll");
            var migrationsDll = Path.Combine(startupOutDir, "Data.dll");
            TestMigrationAssemblyBuilder.CreateAssembly(startupDll, "Api");
            TestMigrationAssemblyBuilder.CreateAssembly(
                migrationsDll,
                "Data",
                new MigrationSpec("Data.Migrations.Initial", "20250101_Initial", "Data.AppDbContext"));

            using var builder = TestDistributedApplicationBuilder.Create();
            var db = builder.AddResource(new TestProviderDatabaseResource("db", "Host=localhost;Database=app", uri: "postgresql://postgres:pass@localhost:5432/app"));
            var project = AddProjectWithTarget(builder, "api", startupProjectPath, startupDll);
            var migrations = project.AddEFMigrations("migrations", "Data.AppDbContext")
                .WithMigrationsProject(migrationsProjectPath)
                .WithReference(db)
                .RunDatabaseUpdateOnStart(options =>
                {
                    options.SkipIfNoPendingMigrations = true;
                    options.ConnectionFactory = (_, _) => new FakeDbConnection { AppliedMigrationIds = ["20250101_Initial"] };
                });

            var tool = new TestEfTool();
            migrations.Resource.ToolResource = tool.Resource;
            using var app = builder.Build();
            var token = TestContext.Current.CancellationToken;

            await builder.Eventing.PublishAsync(
                new BeforeStartEvent(app.Services, app.Services.GetRequiredService<DistributedApplicationModel>()), token);
            await app.ResourceNotifications.WaitForResourceAsync(migrations.Resource.Name, KnownResourceStates.Finished, token);

            Assert.Empty(tool.Invocations);
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [Fact]
    public void EFDatabaseUpdateOptions_ValidatesPropertiesAndExplicitDisableOverridesCallback()
    {
        var options = new EFDatabaseUpdateOptions();
        Assert.False(options.SkipIfNoPendingMigrations);
        Assert.Equal("__EFMigrationsHistory", options.MigrationsHistoryTableName);
        Assert.Null(options.MigrationsHistoryTableSchema);

        options.HasPendingMigrationsAsync = (_, _) => ValueTask.FromResult(false);
        Assert.True(options.SkipIfNoPendingMigrations);

        options.SkipIfNoPendingMigrations = false;
        Assert.False(options.SkipIfNoPendingMigrations);

        Assert.Throws<ArgumentNullException>(() => options.MigrationsHistoryTableName = null!);
        Assert.Throws<ArgumentException>(() => options.MigrationsHistoryTableName = "   ");
        Assert.Throws<ArgumentException>(() => options.MigrationsHistoryTableSchema = "");
        Assert.Throws<ArgumentException>(() => options.MigrationsHistoryTableSchema = "  ");

        options.MigrationsHistoryTableSchema = null;
        Assert.Null(options.MigrationsHistoryTableSchema);
    }

    [Fact]
    public void RunDatabaseUpdateOnStartForPolyglot_AppliesDtoOptions()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var project = builder.AddDotnetProject("api", new Projects.ServiceA().ProjectPath, o => o.ExcludeLaunchProfile = true);
        var migrations = project.AddEFMigrations("migrations");

        EFMigrationResourceBuilderExtensions.RunDatabaseUpdateOnStartForPolyglot(
            migrations,
            new RunDatabaseUpdateOnStartOptions
            {
                SkipIfNoPendingMigrations = true,
                MigrationsHistoryTableName = "__PolyglotHistory",
                MigrationsHistoryTableSchema = "ef"
            });

        Assert.True(migrations.Resource.TryGetLastAnnotation<EFMigrationStartupUpdateAnnotation>(out var annotation));
        Assert.True(annotation.Options.SkipIfNoPendingMigrations);
        Assert.Equal("__PolyglotHistory", annotation.Options.MigrationsHistoryTableName);
        Assert.Equal("ef", annotation.Options.MigrationsHistoryTableSchema);

        // Blank/whitespace DTO values normalize back to defaults rather than throwing.
        EFMigrationResourceBuilderExtensions.RunDatabaseUpdateOnStartForPolyglot(
            migrations,
            new RunDatabaseUpdateOnStartOptions
            {
                SkipIfNoPendingMigrations = true,
                MigrationsHistoryTableName = "   ",
                MigrationsHistoryTableSchema = ""
            });

        Assert.True(migrations.Resource.TryGetLastAnnotation<EFMigrationStartupUpdateAnnotation>(out var normalizedAnnotation));
        Assert.Equal(EFDatabaseUpdateOptions.DefaultMigrationsHistoryTableName, normalizedAnnotation.Options.MigrationsHistoryTableName);
        Assert.Null(normalizedAnnotation.Options.MigrationsHistoryTableSchema);
    }

    private static IResourceBuilder<DotnetProjectResource> AddProjectWithTarget(
        IDistributedApplicationBuilder builder,
        string name,
        string projectPath,
        string targetDllPath)
    {
        return builder.AddResource(new DotnetProjectResource(name, Path.GetDirectoryName(projectPath)!))
            .WithAnnotation(new TargetProjectMetadata(projectPath, targetDllPath));
    }

    private sealed class TargetProjectMetadata(string projectPath, string? targetDllPath) : IProjectMetadata
    {
        public string ProjectPath => projectPath;
        public ProjectBuildTarget? BuildTarget { get; } = targetDllPath is not null ? new(targetDllPath, useAppHost: false) : null;
    }

    private sealed class MigrationWorkspace : IDisposable
    {
        private readonly DirectoryInfo _dir;

        public string ProjectPath { get; }
        public string DllPath { get; }

        public MigrationWorkspace(string dbContextTypeName, params string[] migrationIds)
        {
            _dir = Directory.CreateTempSubdirectory();
            ProjectPath = Path.Combine(_dir.FullName, "TestApp.csproj");
            File.WriteAllText(ProjectPath, "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            DllPath = Path.Combine(_dir.FullName, "TestApp.dll");

            var specs = migrationIds
                .Select((id, idx) => new MigrationSpec($"TestApp.Migrations.Migration{idx}", id, dbContextTypeName))
                .ToArray();
            TestMigrationAssemblyBuilder.CreateAssembly(DllPath, "TestApp", specs);
        }

        public void Dispose() => _dir.Delete(recursive: true);
    }
}
