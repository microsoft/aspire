// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIREDOTNETTOOL
#pragma warning disable ASPIREPROJECTS001
#pragma warning disable CS0618 // Retains legacy project overload and property compatibility alongside V2 coverage.

using System.Globalization;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Utils;
using Microsoft.Extensions.DependencyInjection;

namespace Aspire.Hosting.EntityFrameworkCore.Tests;

public class AddEFMigrationsTests
{
    [Fact]
    public void AddEFMigrationsCreatesResource()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var project = builder.AddProject<Projects.ServiceA>("myproject");
        var migrations = project.AddEFMigrations("mymigrations", typeof(TestDbContext).FullName!);

        Assert.NotNull(migrations);
        Assert.IsAssignableFrom<IResourceBuilder<EFMigrationResource>>(migrations);
        Assert.Equal("mymigrations", migrations.Resource.Name);
        Assert.Equal(project.Resource, migrations.Resource.StartupProjectResource);
        Assert.Equal(typeof(TestDbContext).FullName, migrations.Resource.DbContextTypeName);
    }

    [Fact]
    public void AddEFMigrationsWithoutContextTypeCreatesResource()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var project = builder.AddProject<Projects.ServiceA>("myproject");
        var migrations = project.AddEFMigrations("mymigrations");

        Assert.NotNull(migrations);
        Assert.IsAssignableFrom<IResourceBuilder<EFMigrationResource>>(migrations);
        Assert.Equal("mymigrations", migrations.Resource.Name);
        Assert.Equal(project.Resource, migrations.Resource.StartupProjectResource);
        Assert.Null(migrations.Resource.DbContextTypeName);
    }

    [Fact]
    public void AddEFMigrationsWithExplicitContextTypeNameCreatesResource()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var project = builder.AddProject<Projects.ServiceA>("myproject");
        var migrations = project.AddEFMigrations("mymigrations", typeof(TestDbContext).FullName!);

        Assert.NotNull(migrations);
        Assert.IsAssignableFrom<IResourceBuilder<EFMigrationResource>>(migrations);
        Assert.Equal("mymigrations", migrations.Resource.Name);
        Assert.Equal(project.Resource, migrations.Resource.StartupProjectResource);
        Assert.Equal(typeof(TestDbContext).FullName, migrations.Resource.DbContextTypeName);
    }

    [Fact]
    public void AddEFMigrationsWithContextTypeNameStringCreatesResource()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var project = builder.AddProject<Projects.ServiceA>("myproject");
        var contextTypeName = "MyApp.Data.ApplicationDbContext";
        var migrations = project.AddEFMigrations("mymigrations", contextTypeName);

        Assert.NotNull(migrations);
        Assert.IsAssignableFrom<IResourceBuilder<EFMigrationResource>>(migrations);
        Assert.Equal("mymigrations", migrations.Resource.Name);
        Assert.Equal(project.Resource, migrations.Resource.StartupProjectResource);
        Assert.Equal(contextTypeName, migrations.Resource.DbContextTypeName);
    }

    [Fact]
    public void AddEFMigrationsAddsResourceToAppModel()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var project = builder.AddProject<Projects.ServiceA>("myproject");
        project.AddEFMigrations("mymigrations", typeof(TestDbContext).FullName!);

        using var app = builder.Build();

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();

        var migrationResource = Assert.Single(appModel.Resources.OfType<EFMigrationResource>());
        Assert.Equal("mymigrations", migrationResource.Name);
    }

    [Fact]
    public void AddEFMigrationsFromDotnetProjectUsesGeneralizedStartupProject()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var project = builder.AddDotnetProject("myproject", "MyProject.csproj", options => options.ExcludeLaunchProfile = true);

        var migrations = project.AddEFMigrations("mymigrations");

        Assert.Same(project.Resource, migrations.Resource.StartupProjectResource);
        var exception = Assert.Throws<InvalidOperationException>(() =>
        {
            _ = migrations.Resource.ProjectResource;
        });
        Assert.Contains(nameof(EFMigrationResource.StartupProjectResource), exception.Message);
    }

    [Theory]
    [InlineData("en-US", false)]
    [InlineData("fr-FR", true)]
    [InlineData("nl-NL", false)]
    public void AddEFMigrationsFromFileBasedAppThrows(string cultureName, bool expectTranslation)
    {
        const string EnglishMessage = "EF Core migrations require a project file. Resource 'myproject' is a file-based app.";
        using var builder = TestDistributedApplicationBuilder.Create();
        var project = builder.AddDotnetProject("myproject", "app.cs", options => options.ExcludeLaunchProfile = true);

        var previousUICulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(cultureName);

            var exception = Assert.Throws<InvalidOperationException>(() =>
            {
                project.AddEFMigrations("mymigrations");
            });

            if (expectTranslation)
            {
                // Compare with the satellite resource instead of literal wording: OneLoc handbacks can
                // replace the provisional French target, including with the English source. Use a fresh
                // ResourceManager because the shared one caches the neutral fallback under "fr" after the
                // product lookup, which would hide a missing satellite even with tryParents: false.
                var resourceManager = new System.Resources.ResourceManager(
                    "Aspire.Hosting.EntityFrameworkCore.Resources.MessageStrings",
                    typeof(Aspire.Hosting.EntityFrameworkCore.Resources.MessageStrings).Assembly);
                var frenchResources = resourceManager.GetResourceSet(
                    CultureInfo.GetCultureInfo("fr"),
                    createIfNotExists: true,
                    tryParents: false);
                Assert.NotNull(frenchResources);
                var localizedFormat = frenchResources.GetString("MigrationsRequireProjectFile");
                Assert.NotNull(localizedFormat);
                Assert.Equal(string.Format(CultureInfo.CurrentCulture, localizedFormat, "myproject"), exception.Message);
            }
            else
            {
                Assert.Equal(EnglishMessage, exception.Message);
            }
        }
        finally
        {
            CultureInfo.CurrentUICulture = previousUICulture;
        }
    }

    [Fact]
    public void LegacyProjectResourcePropertyReturnsOriginalProject()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var project = builder.AddProject<Projects.ServiceA>("myproject");
        var migrations = project.AddEFMigrations("mymigrations");

        Assert.Same(project.Resource, migrations.Resource.ProjectResource);
    }

    [Fact]
    public void AddEFMigrationsForMultipleContextsSucceeds()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var project = builder.AddProject<Projects.ServiceA>("myproject");

        var migrations1 = project.AddEFMigrations("migrations1", typeof(TestDbContext).FullName!);
        var migrations2 = project.AddEFMigrations("migrations2", typeof(AnotherDbContext).FullName!);

        Assert.NotEqual(migrations1.Resource, migrations2.Resource);
        Assert.Equal(typeof(TestDbContext).FullName, migrations1.Resource.DbContextTypeName);
        Assert.Equal(typeof(AnotherDbContext).FullName, migrations2.Resource.DbContextTypeName);
    }

    [Fact]
    public void AddEFMigrationsForMultipleContextsWithStringNamesSucceeds()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var project = builder.AddProject<Projects.ServiceA>("myproject");

        var migrations1 = project.AddEFMigrations("migrations1", "MyApp.Data.AppDbContext");
        var migrations2 = project.AddEFMigrations("migrations2", "MyApp.Data.LoggingDbContext");

        Assert.NotEqual(migrations1.Resource, migrations2.Resource);
        Assert.Equal("MyApp.Data.AppDbContext", migrations1.Resource.DbContextTypeName);
        Assert.Equal("MyApp.Data.LoggingDbContext", migrations2.Resource.DbContextTypeName);
    }

    [Fact]
    public void AddEFMigrationsDuplicateContextTypeThrows()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var project = builder.AddProject<Projects.ServiceA>("myproject");

        project.AddEFMigrations("migrations1", typeof(TestDbContext).FullName!);

        var exception = Assert.Throws<InvalidOperationException>(() =>
        {
            project.AddEFMigrations("migrations2", typeof(TestDbContext).FullName!);
        });

        Assert.Contains("TestDbContext", exception.Message);
        Assert.Contains("already been registered", exception.Message);
    }

    [Fact]
    public void AddEFMigrationsDuplicateContextTypeNameStringThrows()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var project = builder.AddProject<Projects.ServiceA>("myproject");

        project.AddEFMigrations("migrations1", "MyApp.Data.AppDbContext");

        var exception = Assert.Throws<InvalidOperationException>(() =>
        {
            project.AddEFMigrations("migrations2", "MyApp.Data.AppDbContext");
        });

        Assert.Contains("AppDbContext", exception.Message);
        Assert.Contains("already been registered", exception.Message);
    }

    [Fact]
    public void AddEFMigrationsWithNullNameThrows()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var project = builder.AddProject<Projects.ServiceA>("myproject");

        Assert.Throws<ArgumentNullException>(() =>
        {
            project.AddEFMigrations(null!, typeof(TestDbContext).FullName!);
        });
    }

    [Fact]
    public void AddEFMigrationsWithEmptyNameThrows()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var project = builder.AddProject<Projects.ServiceA>("myproject");

        Assert.Throws<ArgumentException>(() =>
        {
            project.AddEFMigrations("", typeof(TestDbContext).FullName!);
        });
    }

    [Fact]
    public void AddEFMigrationsWithEmptyContextTypeNameThrows()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var project = builder.AddProject<Projects.ServiceA>("myproject");

        Assert.Throws<ArgumentException>(() =>
        {
            project.AddEFMigrations("mymigrations", "");
        });
    }

    [Fact]
    public void AddEFMigrationsHasResourceSnapshotAnnotation()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var project = builder.AddProject<Projects.ServiceA>("myproject");
        var migrations = project.AddEFMigrations("mymigrations", typeof(TestDbContext).FullName!);

        var snapshotAnnotation = migrations.Resource.Annotations.OfType<ResourceSnapshotAnnotation>().FirstOrDefault();
        Assert.NotNull(snapshotAnnotation);
        Assert.Equal("EFMigration", snapshotAnnotation.InitialSnapshot.ResourceType);
        Assert.Equal("NotStarted", snapshotAnnotation.InitialSnapshot.State?.Text);
    }

    [Fact]
    public void AddEFMigrationsHasDatabaseIcon()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var project = builder.AddProject<Projects.ServiceA>("myproject");
        var migrations = project.AddEFMigrations("mymigrations", typeof(TestDbContext).FullName!);

        var iconAnnotation = migrations.Resource.Annotations.OfType<ResourceIconAnnotation>().FirstOrDefault();
        Assert.NotNull(iconAnnotation);
        Assert.Equal("Database", iconAnnotation.IconName);
    }

    [Fact]
    public void EFMigrationResourceImplementsIResourceWithWaitSupport()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var project = builder.AddProject<Projects.ServiceA>("myproject");
        var migrations = project.AddEFMigrations("mymigrations", typeof(TestDbContext).FullName!);

        Assert.IsAssignableFrom<IResourceWithWaitSupport>(migrations.Resource);
    }

    [Fact]
    public void EFMigrationResourceHasOptionsProperty()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var project = builder.AddProject<Projects.ServiceA>("myproject");
        var migrations = project.AddEFMigrations("mymigrations", typeof(TestDbContext).FullName!);

        Assert.False(migrations.Resource.PublishAsMigrationScript);
        Assert.False(migrations.Resource.PublishAsMigrationBundle);
    }

    [Fact]
    public async Task ToolResourceInheritsConnectionStringFromMigrationReference()
    {
        // The connection string the user declares via .WithReference(<db>) lands on the migration
        // resource, not on the startup project. The dotnet-ef tool resource must inherit it so the
        // design-time DbContext can open the database. Regression test for the
        // "The ConnectionString property has not been initialized." failure.
        //
        // The forwarding under test is operation-mode agnostic, so this asserts in Publish mode where
        // references resolve to manifest expressions synchronously. Run mode is intentionally avoided
        // because the tool resource also eagerly inherits the startup project's endpoint references,
        // and resolving those in Run mode awaits runtime endpoint allocation (a TaskCompletionSource
        // only completed by DCP when the app is actually running) — which deadlocks a plain unit test.
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        var db = builder.AddResource(new TestDatabaseResource("db1"));
        var project = builder.AddProject<Projects.ServiceA>("myproject");
        project.AddEFMigrations("mymigrations", typeof(TestDbContext).FullName!)
            .WithReference(db);

        using var app = builder.Build();
        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();

        var toolResource = Assert.Single(appModel.Resources.OfType<DotnetToolResource>(), r => r.Name == "ef-tool-mymigrations");

        var env = await toolResource.GetEnvironmentVariableValuesAsync(DistributedApplicationOperation.Publish);

        Assert.Equal("{db1.connectionString}", Assert.Contains("ConnectionStrings__db1", env));
    }

    [Fact]
    public async Task ToolResourceReusesStartupProjectEnvironmentCallbackResult()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        var callbackInvocationCount = 0;
        var project = builder.AddProject<Projects.ServiceA>("myproject")
            .WithEnvironment("ConnectionStrings__db", () =>
            {
                callbackInvocationCount++;
                return $"Data Source={Guid.NewGuid():N}.db";
            });

        project.AddEFMigrations("mymigrations", typeof(TestDbContext).FullName!);

        using var app = builder.Build();
        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();
        var toolResource = Assert.Single(appModel.Resources.OfType<DotnetToolResource>(), r => r.Name == "ef-tool-mymigrations");

        var toolEnvironment = await toolResource.GetEnvironmentVariableValuesAsync(DistributedApplicationOperation.Publish);
        var projectEnvironment = await project.Resource.GetEnvironmentVariableValuesAsync(DistributedApplicationOperation.Publish);

        Assert.Equal(Assert.Contains("ConnectionStrings__db", projectEnvironment), Assert.Contains("ConnectionStrings__db", toolEnvironment));
        Assert.Equal(1, callbackInvocationCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StartupProjectAndToolResourceKeepFullEnvironmentRegardlessOfEvaluationOrder(bool evaluateToolFirst)
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);

        // Computed callback registered before AddEFMigrations, like the one WithReference adds.
        var project = builder.AddProject<Projects.ServiceA>("myproject")
            .WithEnvironment(context =>
            {
                context.EnvironmentVariables["EARLY_VALUE"] = "early";
                context.EnvironmentVariables["EARLY_RESOURCE"] = context.Resource.Name;
            });

        project.AddEFMigrations("mymigrations", typeof(TestDbContext).FullName!);

        project.WithEnvironment(context => context.EnvironmentVariables["LATE_RESOURCE"] = context.Resource.Name);

        using var app = builder.Build();
        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();
        var toolResource = Assert.Single(appModel.Resources.OfType<DotnetToolResource>(), r => r.Name == "ef-tool-mymigrations");

        Dictionary<string, string> toolEnvironment;
        Dictionary<string, string> projectEnvironment;
        if (evaluateToolFirst)
        {
            toolEnvironment = await toolResource.GetEnvironmentVariableValuesAsync(DistributedApplicationOperation.Publish);
            projectEnvironment = await project.Resource.GetEnvironmentVariableValuesAsync(DistributedApplicationOperation.Publish);
        }
        else
        {
            projectEnvironment = await project.Resource.GetEnvironmentVariableValuesAsync(DistributedApplicationOperation.Publish);
            toolEnvironment = await toolResource.GetEnvironmentVariableValuesAsync(DistributedApplicationOperation.Publish);
        }

        foreach (var environment in new[] { projectEnvironment, toolEnvironment })
        {
            Assert.Equal("early", Assert.Contains("EARLY_VALUE", environment));
            Assert.Equal("myproject", Assert.Contains("EARLY_RESOURCE", environment));
            Assert.Equal("myproject", Assert.Contains("LATE_RESOURCE", environment));
        }
    }

    [Fact]
    public async Task FailedToolEvaluationIsNotReusedByStartupProject()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        var callbackInvocationCount = 0;
        var project = builder.AddProject<Projects.ServiceA>("myproject")
            .WithEnvironment(context =>
            {
                if (++callbackInvocationCount == 1)
                {
                    throw new InvalidOperationException("First evaluation fails.");
                }

                context.EnvironmentVariables["PROJECT_VALUE"] = "value";
            });

        project.AddEFMigrations("mymigrations", typeof(TestDbContext).FullName!);

        using var app = builder.Build();
        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();
        var toolResource = Assert.Single(appModel.Resources.OfType<DotnetToolResource>(), r => r.Name == "ef-tool-mymigrations");

        await Assert.ThrowsAsync<InvalidOperationException>(() => toolResource.GetEnvironmentVariableValuesAsync(DistributedApplicationOperation.Publish).AsTask());
        var projectEnvironment = await project.Resource.GetEnvironmentVariableValuesAsync(DistributedApplicationOperation.Publish);

        Assert.Equal("value", Assert.Contains("PROJECT_VALUE", projectEnvironment));
        Assert.Equal(2, callbackInvocationCount);
    }

    [Fact]
    public async Task ToolResourceReusesMigrationResourceEnvironmentCallbackResult()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        var callbackInvocationCount = 0;
        var project = builder.AddProject<Projects.ServiceA>("myproject");
        var migrations = project.AddEFMigrations("mymigrations", typeof(TestDbContext).FullName!)
            .WithEnvironment(context =>
            {
                callbackInvocationCount++;
                context.EnvironmentVariables["MIGRATION_VALUE"] = $"{context.Resource.Name}-{Guid.NewGuid():N}";
            });

        using var app = builder.Build();
        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();
        var toolResource = Assert.Single(appModel.Resources.OfType<DotnetToolResource>(), r => r.Name == "ef-tool-mymigrations");

        var toolEnvironment = await toolResource.GetEnvironmentVariableValuesAsync(DistributedApplicationOperation.Publish);
        var migrationEnvironment = await migrations.Resource.GetEnvironmentVariableValuesAsync(DistributedApplicationOperation.Publish);

        Assert.Equal(Assert.Contains("MIGRATION_VALUE", migrationEnvironment), Assert.Contains("MIGRATION_VALUE", toolEnvironment));
        Assert.StartsWith($"{migrations.Resource.Name}-", Assert.Contains("MIGRATION_VALUE", toolEnvironment));
        Assert.Equal(1, callbackInvocationCount);
    }

    [Fact]
    public async Task ExplicitToolEnvironmentOverridesLateStartupProjectEnvironment()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        var project = builder.AddProject<Projects.ServiceA>("myproject");

        project.AddEFMigrations(
            "mymigrations",
            typeof(TestDbContext).FullName!,
            tool => tool.WithEnvironment("ConnectionStrings__db", "tool-credentials"));
        project.WithEnvironment("ConnectionStrings__db", "application-credentials");

        using var app = builder.Build();
        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();
        var toolResource = Assert.Single(appModel.Resources.OfType<DotnetToolResource>(), r => r.Name == "ef-tool-mymigrations");

        var toolEnvironment = await toolResource.GetEnvironmentVariableValuesAsync(DistributedApplicationOperation.Publish);

        Assert.Equal("tool-credentials", Assert.Contains("ConnectionStrings__db", toolEnvironment));
    }

    // Test classes for DbContext types
    private sealed class TestDbContext { }
    private sealed class AnotherDbContext { }

    /// <summary>
    /// A minimal test resource that implements IResourceWithConnectionString so it can be used as the
    /// target of <c>WithReference</c> on an EF migration resource.
    /// </summary>
    private sealed class TestDatabaseResource(string name) : Resource(name), IResourceWithConnectionString
    {
        public ReferenceExpression ConnectionStringExpression =>
            ReferenceExpression.Create($"Host=localhost;Database={Name}");
    }
}
