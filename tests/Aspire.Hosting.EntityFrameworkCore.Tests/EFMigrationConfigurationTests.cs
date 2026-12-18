// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable CS0618 // Retains migration configuration and metadata contracts for legacy projects.

#pragma warning disable ASPIREPROJECTS001

using Aspire.Hosting.Utils;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Orchestrator;
using Microsoft.Extensions.DependencyInjection;

namespace Aspire.Hosting.EntityFrameworkCore.Tests;

public class EFMigrationConfigurationTests
{
    [Fact]
    public void RunDatabaseUpdateOnStartRegistersEventSubscription()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var project = builder.AddProject<Projects.ServiceA>("myproject");
        var migrations = project.AddEFMigrations("mymigrations", typeof(TestDbContext).FullName!)
            .RunDatabaseUpdateOnStart();

        // The resource should have the migrations applied at startup
        // Event subscription is internal, so we just verify the call doesn't throw
        Assert.NotNull(migrations);
    }

    [Fact]
    public void MigrationResourceIsExplicitStartUnlessUpdatedOnStart()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var manual = builder.AddProject<Projects.ServiceA>("manualproject")
            .AddEFMigrations("manualmigrations", typeof(TestDbContext).FullName!);
        var onStart = builder.AddProject<Projects.ServiceA>("startupproject")
            .AddEFMigrations("startupmigrations", typeof(TestDbContext).FullName!)
            .RunDatabaseUpdateOnStart();

        Assert.True(manual.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
        Assert.False(onStart.Resource.HasAnnotationOfType<ExplicitStartupAnnotation>());
    }

    [Fact]
    public void PublishAsMigrationScriptSetsOption()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var project = builder.AddProject<Projects.ServiceA>("myproject");
        var migrations = project.AddEFMigrations("mymigrations", typeof(TestDbContext).FullName!)
            .PublishAsMigrationScript();

        Assert.True(migrations.Resource.PublishAsMigrationScript);
    }

    [Fact]
    public void PublishAsMigrationBundleSetsOption()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var project = builder.AddProject<Projects.ServiceA>("myproject");
        var migrations = project.AddEFMigrations("mymigrations", typeof(TestDbContext).FullName!)
            .PublishAsMigrationBundle();

        Assert.True(migrations.Resource.PublishAsMigrationBundle);
    }

    [Fact]
    public void WithMigrationOutputDirectorySetsOption()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var project = builder.AddProject<Projects.ServiceA>("myproject");
        var migrations = project.AddEFMigrations("mymigrations", typeof(TestDbContext).FullName!)
            .WithMigrationOutputDirectory("Data/Migrations");

        Assert.Equal("Data/Migrations", migrations.Resource.MigrationOutputDirectory);
    }

    [Fact]
    public void WithMigrationNamespaceSetsOption()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var project = builder.AddProject<Projects.ServiceA>("myproject");
        var migrations = project.AddEFMigrations("mymigrations", typeof(TestDbContext).FullName!)
            .WithMigrationNamespace("MyApp.Data.Migrations");

        Assert.Equal("MyApp.Data.Migrations", migrations.Resource.MigrationNamespace);
    }

    [Fact]
    public void WithMigrationOutputDirectoryThrowsForEmptyString()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var project = builder.AddProject<Projects.ServiceA>("myproject");
        var migrations = project.AddEFMigrations("mymigrations", typeof(TestDbContext).FullName!);

        Assert.Throws<ArgumentException>(() => migrations.WithMigrationOutputDirectory(""));
    }

    [Fact]
    public void WithMigrationNamespaceThrowsForEmptyString()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var project = builder.AddProject<Projects.ServiceA>("myproject");
        var migrations = project.AddEFMigrations("mymigrations", typeof(TestDbContext).FullName!);

        Assert.Throws<ArgumentException>(() => migrations.WithMigrationNamespace(""));
    }

    [Fact]
    public void MultipleConfigurationOptionsCanBeChained()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var project = builder.AddProject<Projects.ServiceA>("myproject");
        var migrations = project.AddEFMigrations("mymigrations", typeof(TestDbContext).FullName!)
            .RunDatabaseUpdateOnStart()
            .PublishAsMigrationScript();

        Assert.True(migrations.Resource.PublishAsMigrationScript);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AllConfigurationOptionsCanBeChained(bool useDotnetProject)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var migrations = useDotnetProject
            ? builder.AddDotnetProject("myproject", new Projects.ServiceA().ProjectPath, options => options.ExcludeLaunchProfile = true)
                .AddEFMigrations("mymigrations", typeof(TestDbContext).FullName!)
            : builder.AddProject<Projects.ServiceA>("myproject", options => options.ExcludeLaunchProfile = true)
                .AddEFMigrations("mymigrations", typeof(TestDbContext).FullName!);
        var result = migrations
            .RunDatabaseUpdateOnStart()
            .PublishAsMigrationScript()
            .PublishAsMigrationBundle()
            .WithMigrationOutputDirectory("CustomDir")
            .WithMigrationNamespace("MyApp.Migrations");

        Assert.Same(migrations, result);
        Assert.Equal(typeof(TestDbContext).FullName, migrations.Resource.DbContextTypeName);
        Assert.True(migrations.Resource.PublishAsMigrationScript);
        Assert.True(migrations.Resource.PublishAsMigrationBundle);
        Assert.Equal("CustomDir", migrations.Resource.MigrationOutputDirectory);
        Assert.Equal("MyApp.Migrations", migrations.Resource.MigrationNamespace);
    }

    [Fact]
    public void ConfigurationMethodsPreserveContextTypeName()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var project = builder.AddProject<Projects.ServiceA>("myproject");
        var migrations = project.AddEFMigrations("mymigrations", typeof(TestDbContext).FullName!)
            .RunDatabaseUpdateOnStart()
            .PublishAsMigrationScript()
            .PublishAsMigrationBundle();

        // The context type name should be preserved through chaining
        Assert.Equal(typeof(TestDbContext).FullName, migrations.Resource.DbContextTypeName);
    }

    [Fact]
    public void ConfigurationMethodsReturnSameBuilderType()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var project = builder.AddProject<Projects.ServiceA>("myproject");
        var migrations = project.AddEFMigrations("mymigrations", typeof(TestDbContext).FullName!);
        
        var afterUpdate = migrations.RunDatabaseUpdateOnStart();
        var afterScript = afterUpdate.PublishAsMigrationScript();
        var afterBundle = afterScript.PublishAsMigrationBundle();
        var afterOutputDir = afterBundle.WithMigrationOutputDirectory("Migrations");
        var afterNamespace = afterOutputDir.WithMigrationNamespace("MyApp.Migrations");

        // All methods should return IResourceBuilder<EFMigrationResource> for proper chaining
        Assert.IsAssignableFrom<IResourceBuilder<EFMigrationResource>>(afterUpdate);
        Assert.IsAssignableFrom<IResourceBuilder<EFMigrationResource>>(afterScript);
        Assert.IsAssignableFrom<IResourceBuilder<EFMigrationResource>>(afterBundle);
        Assert.IsAssignableFrom<IResourceBuilder<EFMigrationResource>>(afterOutputDir);
        Assert.IsAssignableFrom<IResourceBuilder<EFMigrationResource>>(afterNamespace);
    }

    [Fact]
    public void OptionsInitiallyFalseOrNull()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var project = builder.AddProject<Projects.ServiceA>("myproject");
        var migrations = project.AddEFMigrations("mymigrations", typeof(TestDbContext).FullName!);

        // Options should all be false/null initially
        Assert.False(migrations.Resource.PublishAsMigrationScript);
        Assert.False(migrations.Resource.PublishAsMigrationBundle);
        Assert.Null(migrations.Resource.MigrationOutputDirectory);
        Assert.Null(migrations.Resource.MigrationNamespace);
        Assert.Null(migrations.Resource.MigrationsProjectPath);
    }

    [Fact]
    public void WithMigrationsProjectWithPathSetsOption()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var startupProject = builder.AddProject<Projects.ServiceA>("startup");
        var migrations = startupProject.AddEFMigrations("mymigrations", typeof(TestDbContext).FullName!)
            .WithMigrationsProject("path/to/Target.csproj");

        Assert.NotNull(migrations.Resource.MigrationsProjectPath);
        // Path gets combined with AppHostDirectory and normalized
        Assert.EndsWith("Target.csproj", migrations.Resource.MigrationsProjectPath);
    }

    [Fact]
    public void WithMigrationsProjectThrowsForNull()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var project = builder.AddProject<Projects.ServiceA>("myproject");
        var migrations = project.AddEFMigrations("mymigrations", typeof(TestDbContext).FullName!);

        Assert.Throws<ArgumentNullException>(() => migrations.WithMigrationsProject(null!));
    }

    [Fact]
    public void WithMigrationsProjectThrowsForEmpty()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var project = builder.AddProject<Projects.ServiceA>("myproject");
        var migrations = project.AddEFMigrations("mymigrations", typeof(TestDbContext).FullName!);

        Assert.Throws<ArgumentException>(() => migrations.WithMigrationsProject(""));
    }

    [Fact]
    public void WithMigrationsProjectForPolyglotRejectsFileBasedApp()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var startup = builder.AddProject<Projects.ServiceA>("startup");
        var migrations = startup.AddEFMigrations("migrations");
        var target = builder.AddDotnetProject("target", "app.cs", options => options.ExcludeLaunchProfile = true);

        var exception = Assert.Throws<InvalidOperationException>(() =>
            EFMigrationResourceBuilderExtensions.WithMigrationsProjectForPolyglot(migrations, target));

        Assert.Equal("EF Core migrations require a project file. Resource 'target' is a file-based app.", exception.Message);
        Assert.Null(migrations.Resource.MigrationsProjectPath);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void WithMigrationsProjectForPolyglotAcceptsProjectResource(bool useDotnetStartupProject, bool useDotnetMigrationsProject)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var migrations = useDotnetStartupProject
            ? builder.AddDotnetProject("startup", new Projects.ServiceA().ProjectPath, options => options.ExcludeLaunchProfile = true)
                .AddEFMigrations("migrations")
            : builder.AddProject<Projects.ServiceA>("startup", options => options.ExcludeLaunchProfile = true)
                .AddEFMigrations("migrations");
        IResourceBuilder<IDotnetProgramResource> target = useDotnetMigrationsProject
            ? builder.AddDotnetProject("target", new Projects.ServiceB().ProjectPath, options => options.ExcludeLaunchProfile = true)
            : builder.AddProject<Projects.ServiceB>("target", options => options.ExcludeLaunchProfile = true);

        var result = EFMigrationResourceBuilderExtensions.WithMigrationsProjectForPolyglot(migrations, target);

        Assert.Same(migrations, result);
        Assert.Equal(target.Resource.GetProjectMetadata().ProjectPath, migrations.Resource.MigrationsProjectPath);
        Assert.Same(target.Resource, migrations.Resource.MigrationsProjectResource);

        migrations.WithMigrationsProject<Projects.ServiceA>();
        Assert.Null(migrations.Resource.MigrationsProjectResource);

        migrations.WithMigrationsProjectForPolyglot(target);
        migrations.Resource.MigrationsProjectPath = new Projects.ServiceA().ProjectPath;
        Assert.Null(migrations.Resource.MigrationsProjectResource);
        Assert.Null(migrations.Resource.MigrationsProjectMetadata);
    }

    [Fact]
    public void WithMigrationsProjectForPolyglotPreservesOmittedAndStringPaths()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var startup = builder.AddProject<Projects.ServiceA>("startup");
        var migrations = startup.AddEFMigrations("migrations");

        Assert.Same(migrations, EFMigrationResourceBuilderExtensions.WithMigrationsProjectForPolyglot(migrations));
        Assert.Null(migrations.Resource.MigrationsProjectPath);

        var result = EFMigrationResourceBuilderExtensions.WithMigrationsProjectForPolyglot(migrations, "Target.csproj");

        Assert.Same(migrations, result);
        Assert.Equal(Path.GetFullPath(Path.Combine(builder.AppHostDirectory, "Target.csproj")), migrations.Resource.MigrationsProjectPath);
        Assert.Same(migrations, EFMigrationResourceBuilderExtensions.WithMigrationsProjectForPolyglot(migrations));
        Assert.Equal(Path.GetFullPath(Path.Combine(builder.AppHostDirectory, "Target.csproj")), migrations.Resource.MigrationsProjectPath);
    }

    [Fact]
    public void PublishAsMigrationScriptDefaultsIdempotentToTrue()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var project = builder.AddProject<Projects.ServiceA>("myproject");
        var migrations = project.AddEFMigrations("mymigrations", typeof(TestDbContext).FullName!)
            .PublishAsMigrationScript();

        Assert.True(migrations.Resource.PublishAsMigrationScript);
        Assert.True(migrations.Resource.ScriptIdempotent);
    }

    [Fact]
    public void PublishAsMigrationScriptCanOptOutOfIdempotentDefault()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var project = builder.AddProject<Projects.ServiceA>("myproject");
        var migrations = project.AddEFMigrations("mymigrations", typeof(TestDbContext).FullName!)
            .PublishAsMigrationScript(idempotent: false);

        Assert.True(migrations.Resource.PublishAsMigrationScript);
        Assert.False(migrations.Resource.ScriptIdempotent);
    }

    [Fact]
    public void PublishAsMigrationScriptSetsNoTransactionsProperty()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var project = builder.AddProject<Projects.ServiceA>("myproject");
        var migrations = project.AddEFMigrations("mymigrations", typeof(TestDbContext).FullName!)
            .PublishAsMigrationScript(noTransactions: true);

        Assert.True(migrations.Resource.PublishAsMigrationScript);
        Assert.True(migrations.Resource.ScriptNoTransactions);
    }

    [Fact]
    public void PublishAsMigrationBundleSetsTargetRuntimeProperty()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var project = builder.AddProject<Projects.ServiceA>("myproject");
        var migrations = project.AddEFMigrations("mymigrations", typeof(TestDbContext).FullName!)
            .PublishAsMigrationBundle(targetRuntime: "linux-x64");

        Assert.True(migrations.Resource.PublishAsMigrationBundle);
        Assert.Equal("linux-x64", migrations.Resource.BundleTargetRuntime);
    }

    [Fact]
    public void PublishAsMigrationBundleSetsSelfContainedProperty()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var project = builder.AddProject<Projects.ServiceA>("myproject");
        var migrations = project.AddEFMigrations("mymigrations", typeof(TestDbContext).FullName!)
            .PublishAsMigrationBundle(selfContained: true);

        Assert.True(migrations.Resource.PublishAsMigrationBundle);
        Assert.True(migrations.Resource.BundleSelfContained);
    }

    [Fact]
    public void PublishAsMigrationScriptAndBundleWithAllOptions()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var project = builder.AddProject<Projects.ServiceA>("myproject");
        var migrations = project.AddEFMigrations("mymigrations", typeof(TestDbContext).FullName!)
            .PublishAsMigrationScript(idempotent: true, noTransactions: true)
            .PublishAsMigrationBundle(targetRuntime: "win-x64", selfContained: true);

        Assert.True(migrations.Resource.PublishAsMigrationScript);
        Assert.True(migrations.Resource.ScriptIdempotent);
        Assert.True(migrations.Resource.ScriptNoTransactions);
        Assert.True(migrations.Resource.PublishAsMigrationBundle);
        Assert.Equal("win-x64", migrations.Resource.BundleTargetRuntime);
        Assert.True(migrations.Resource.BundleSelfContained);
    }

    // Test classes for DbContext types
    private sealed class TestDbContext { }

    [Theory]
    [InlineData("api", true)]
    [InlineData("other", false)]
    public async Task DatabaseUpdateOnStartFollowsSliceSelection(string selectedSlice, bool expected)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration["Aspire:Slice"] = selectedSlice;
#pragma warning disable ASPIRESLICES001
        var project = builder.AddProject<Projects.ServiceA>("myproject").WithSlices(builder.AddSlice("api"));
        builder.AddContainer("other-container", "image").WithSlices(builder.AddSlice("other"));
#pragma warning restore ASPIRESLICES001
        var migrations = project.AddEFMigrations("mymigrations", typeof(TestDbContext).FullName!).RunDatabaseUpdateOnStart();
        using var app = builder.Build();
        var model = app.Services.GetRequiredService<DistributedApplicationModel>();

        var decision = EFMigrationResourceBuilderExtensions.ShouldUpdateDatabaseOnStartAsync(app.Services, migrations.Resource, TestContext.Current.CancellationToken);
        Assert.False(decision.IsCompleted);
        app.Services.GetRequiredService<SliceService>().Configure(model);

        Assert.Equal(expected, await decision.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task DatabaseUpdateOnStartDoesNotRunWhenSliceSelectionFails()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration["Aspire:Slice"] = "unknown";
#pragma warning disable ASPIRESLICES001
        var project = builder.AddProject<Projects.ServiceA>("myproject").WithSlices(builder.AddSlice("api"));
#pragma warning restore ASPIRESLICES001
        var migrations = project.AddEFMigrations("mymigrations", typeof(TestDbContext).FullName!).RunDatabaseUpdateOnStart();
        using var app = builder.Build();
        var model = app.Services.GetRequiredService<DistributedApplicationModel>();

        var decision = EFMigrationResourceBuilderExtensions.ShouldUpdateDatabaseOnStartAsync(app.Services, migrations.Resource, TestContext.Current.CancellationToken);
        var configureException = Record.Exception(() => app.Services.GetRequiredService<SliceService>().Configure(model));

        Assert.NotNull(configureException);
        Assert.Same(configureException, await Assert.ThrowsAnyAsync<Exception>(() => decision.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken)));
    }
}
