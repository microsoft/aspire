// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIREAZURESQL001 // Azure SQL Database preview container.

using System.Net.Sockets;
using System.Runtime.CompilerServices;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Tests.Utils;
using Aspire.Hosting.Utils;
using Aspire.TestUtilities;
using Microsoft.Data.SqlClient;

namespace Aspire.Hosting.Azure.Tests;

public class AzureSqlExtensionsTests(ITestOutputHelper testOutputHelper)
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RunAsEmulatorUsesAzureSqlImageAndLocalDatabase(bool addDatabaseBefore)
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);
        var sql = builder.AddAzureSqlServer("sql");
        var password = builder.AddParameter("password", "test-password", secret: true);
        var database = addDatabaseBefore ? sql.AddDatabase("db", "appdb") : null;

        var result = sql.RunAsEmulator(container =>
        {
            Assert.Equal("mssql/azure-sql-db-server", container.Resource.Annotations.OfType<ContainerImageAnnotation>().Single().Image);
            container.WithPassword(password)
                .WithDataVolume("azure-sql-data")
                .WithEndpoint("tcp", endpoint => endpoint.AllocatedEndpoint = new AllocatedEndpoint(endpoint, "localhost", 12455));
        });

        database ??= sql.AddDatabase("db", "appdb");

        Assert.Same(sql, result);
        var server = Assert.IsType<SqlServerServerResource>(builder.Resources.Single(resource => resource.Name == "sql"));
        var innerDatabase = Assert.IsType<SqlServerDatabaseResource>(builder.Resources.Single(resource => resource.Name == "db"));
        Assert.Same(server, innerDatabase.Parent);
        Assert.Same(server, sql.Resource.InnerResource);
        Assert.Same(innerDatabase, database.Resource.InnerResource);
        Assert.Single(server.Annotations.OfType<EmulatorResourceAnnotation>());
        var image = Assert.Single(server.Annotations.OfType<ContainerImageAnnotation>());
        Assert.Equal("mcr.microsoft.com", image.Registry);
        Assert.Equal("mssql/azure-sql-db-server", image.Image);
        Assert.Equal("latest", image.Tag);
        Assert.Equal(1433, Assert.Single(server.Annotations.OfType<EndpointAnnotation>()).TargetPort);
        var mount = Assert.Single(server.Annotations.OfType<ContainerMountAnnotation>());
        Assert.Equal("/var/opt/mssql", mount.Target);
        Assert.Equal("azure-sql-data", mount.Source);
        Assert.Single(server.Annotations.OfType<HealthCheckAnnotation>());

        var environment = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(server, DistributedApplicationOperation.Run, TestServiceProvider.Instance);
        Assert.Equal("Y", environment["ACCEPT_EULA"]);
        Assert.Equal("test-password", environment["MSSQL_SA_PASSWORD"]);
        Assert.Equal("Server=127.0.0.1,12455;User ID=sa;Password=test-password;TrustServerCertificate=true;Database=appdb",
            await database.Resource.ConnectionStringExpression.GetValueAsync(default));
    }

    [Fact]
    public void RunAsEmulatorDoesNotChangePublishModel()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper);
        var sql = builder.AddAzureSqlServer("sql");
        var database = sql.AddDatabase("db");
        var originalResources = builder.Resources.ToArray();

        var result = sql.RunAsEmulator(_ => Assert.Fail("The container callback must not run when publishing."));

        Assert.Same(sql, result);
        Assert.Equal(originalResources, builder.Resources.ToArray());
        Assert.False(sql.Resource.IsContainer);
        Assert.Null(database.Resource.InnerResource);
        Assert.Equal("Server=tcp:{sql.outputs.sqlServerFqdn},1433;Encrypt=True;Authentication=\"Active Directory Default\"",
            sql.Resource.ConnectionStringExpression.ValueExpression);
    }

    [Fact]
    public void RunAsEmulatorAllowsImageCustomization()
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);
        var sql = builder.AddAzureSqlServer("sql").RunAsEmulator(container => container.WithImage("custom-azure-sql", "test"));

        var image = Assert.Single(sql.Resource.Annotations.OfType<ContainerImageAnnotation>());
        Assert.Equal("custom-azure-sql", image.Image);
        Assert.Equal("test", image.Tag);
    }

    [Fact]
    public void RunAsEmulatorRejectsNullBuilder()
    {
        IResourceBuilder<AzureSqlServerResource> builder = null!;

        Assert.Throws<ArgumentNullException>(() => builder.RunAsEmulator());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [RequiresFeature(TestFeature.ContainerRuntime)]
    public async Task RunAsEmulatorCreatesDatabasesOnAzureSqlEngine(bool addDatabaseBefore)
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);
        var sql = builder.AddAzureSqlServer("sql");
        var database = addDatabaseBefore ? sql.AddDatabase("db", "app-db]quoted") : null;
        sql.RunAsEmulator();
        database ??= sql.AddDatabase("db", "app-db]quoted");
        var secondDatabase = sql.AddDatabase("second-db");

        await using var app = builder.Build();
        using var startupTimeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        await app.StartAsync(startupTimeout.Token);

        using var queryTimeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        foreach (var db in new[] { database, secondDatabase })
        {
            await app.ResourceNotifications.WaitForResourceHealthyAsync(db.Resource.Name, queryTimeout.Token);
            await using var connection = new SqlConnection(await db.Resource.ConnectionStringExpression.GetValueAsync(queryTimeout.Token));
            await connection.OpenAsync(queryTimeout.Token);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT DB_NAME(), CAST(SERVERPROPERTY('EngineEdition') AS int)";
            await using var reader = await command.ExecuteReaderAsync(queryTimeout.Token);
            Assert.True(await reader.ReadAsync(queryTimeout.Token));
            Assert.Equal(db.Resource.DatabaseName, reader.GetString(0));
            Assert.Equal(5, reader.GetInt32(1));
        }
    }

    [Fact]
    [RequiresFeature(TestFeature.ContainerRuntime)]
    public async Task RunAsEmulatorWithDataVolumePersistsStateBetweenContainerRecreations()
    {
        const string databaseName = "persisted-db";
        const string password = "Test-Passw0rd!";
        const string persistedValue = "survives-recreation";

        string? volumeName = null;

        try
        {
            using var builder1 = TestDistributedApplicationBuilder.Create(testOutputHelper);
            var sql1 = builder1.AddAzureSqlServer("sql");
            var generatedVolumeName = VolumeNameGenerator.Generate(sql1, nameof(RunAsEmulatorWithDataVolumePersistsStateBetweenContainerRecreations));
            volumeName = generatedVolumeName;
            DockerUtils.AttemptDeleteDockerVolume(generatedVolumeName, throwOnFailure: true);

            var password1 = builder1.AddParameter("password", password, secret: true);
            sql1.RunAsEmulator(container => container.WithPassword(password1).WithDataVolume(generatedVolumeName));
            var database1 = sql1.AddDatabase("db", databaseName);

            using (var app1 = builder1.Build())
            {
                using var startupTimeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
                await app1.StartAsync(startupTimeout.Token);

                using var databaseTimeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
                await app1.ResourceNotifications.WaitForResourceHealthyAsync(database1.Resource.Name, databaseTimeout.Token);

                await using var connection = new SqlConnection(await database1.Resource.ConnectionStringExpression.GetValueAsync(databaseTimeout.Token));
                await connection.OpenAsync(databaseTimeout.Token);
                await using var command = connection.CreateCommand();
                command.CommandText = """
                    CREATE TABLE [PersistenceCheck] ([Value] nvarchar(100) NOT NULL);
                    INSERT INTO [PersistenceCheck] ([Value]) VALUES (@value);
                    """;
                command.Parameters.AddWithValue("@value", persistedValue);
                await command.ExecuteNonQueryAsync(databaseTimeout.Token);

                await app1.StopAsync();
            }

            using var builder2 = TestDistributedApplicationBuilder.Create(testOutputHelper);
            var sql2 = builder2.AddAzureSqlServer("sql");
            var password2 = builder2.AddParameter("password", password, secret: true);
            sql2.RunAsEmulator(container => container.WithPassword(password2).WithDataVolume(generatedVolumeName));
            var database2 = sql2.AddDatabase("db", databaseName);

            using (var app2 = builder2.Build())
            {
                using var startupTimeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
                await app2.StartAsync(startupTimeout.Token);

                using var databaseTimeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
                await app2.ResourceNotifications.WaitForResourceHealthyAsync(database2.Resource.Name, databaseTimeout.Token);

                await using var connection = new SqlConnection(await database2.Resource.ConnectionStringExpression.GetValueAsync(databaseTimeout.Token));
                await connection.OpenAsync(databaseTimeout.Token);
                await using var command = connection.CreateCommand();
                command.CommandText = "SELECT [Value] FROM [PersistenceCheck]";
                Assert.Equal(persistedValue, await command.ExecuteScalarAsync(databaseTimeout.Token));

                await app2.StopAsync();
            }
        }
        finally
        {
            if (volumeName is not null)
            {
                DockerUtils.AttemptDeleteDockerVolume(volumeName);
            }
        }
    }

    [Theory]
    // [InlineData(true, true)] this scenario is covered in RoleAssignmentTests.SqlSupport. The output doesn't match the pattern here because the role assignment isn't generated
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task AddAzureSqlServer(bool publishMode, bool useAcaInfrastructure)
    {
        using var builder = TestDistributedApplicationBuilder.Create(publishMode ? DistributedApplicationOperation.Publish : DistributedApplicationOperation.Run, testOutputHelper);

        var sql = builder.AddAzureSqlServer("sql");

        // database name same as the aspire resource name, free tier 
        sql.AddDatabase("db1");

        // set the database name, free tier 
        sql.AddDatabase("db2", "db2Name");

        // do not set any sku, use whatever is the default for Azure at that time
        sql.AddDatabase("db3", "db3Name").WithDefaultAzureSku();

        if (useAcaInfrastructure)
        {
            builder.AddAzureContainerAppEnvironment("env");

            // on ACA infrastructure, if there are no references to the resource,
            // then there won't be any roles created. So add a reference here.
            builder.AddContainer("api", "myimage")
                .WithReference(sql);
        }

        using var app = builder.Build();
        await ExecuteBeforeStartHooksAsync(app, default);

        var manifest = await AzureManifestUtils.GetManifestWithBicep(sql.Resource, skipPreparer: true);

        var expectedManifest = $$"""
            {
              "type": "azure.bicep.v0",
              "connectionString": "Server=tcp:{sql.outputs.sqlServerFqdn},1433;Encrypt=True;Authentication=\u0022Active Directory Default\u0022",
              "path": "sql.module.bicep"
            }
            """;
        Assert.Equal(expectedManifest, manifest.ManifestNode.ToString(), ignoreLineEndingDifferences: true);

        await Verify(manifest.BicepText, extension: "bicep");
            
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AddAzureSqlServerRunAsContainerProducesCorrectConnectionString(bool addDbBeforeRunAsContainer)
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);

        var sql = builder.AddAzureSqlServer("sql");

        IResourceBuilder<AzureSqlDatabaseResource> db1 = null!;
        IResourceBuilder<AzureSqlDatabaseResource> db2 = null!;
        IResourceBuilder<AzureSqlDatabaseResource> db3 = null!;

        if (addDbBeforeRunAsContainer)
        {
            db1 = sql.AddDatabase("db1");
            db2 = sql.AddDatabase("db2", "db2Name");
            db3 = sql.AddDatabase("db3", "db3Name").WithDefaultAzureSku();
        }
        sql.RunAsContainer(c =>
        {
            c.WithEndpoint("tcp", e => e.AllocatedEndpoint = new AllocatedEndpoint(e, "localhost", 12455));
        });

        if (!addDbBeforeRunAsContainer)
        {
            db1 = sql.AddDatabase("db1");
            db2 = sql.AddDatabase("db2", "db2Name");
            db3 = sql.AddDatabase("db3", "db3Name").WithDefaultAzureSku();
        }

        Assert.True(sql.Resource.IsContainer(), "The resource should now be a container resource.");
        var serverConnectionString = await sql.Resource.ConnectionStringExpression.GetValueAsync(CancellationToken.None);
        Assert.StartsWith("Server=127.0.0.1,12455;User ID=sa;Password=", serverConnectionString);
        Assert.EndsWith(";TrustServerCertificate=true", serverConnectionString);

        var db1ConnectionString = await db1.Resource.ConnectionStringExpression.GetValueAsync(CancellationToken.None);
        Assert.StartsWith("Server=127.0.0.1,12455;User ID=sa;Password=", db1ConnectionString);
        Assert.EndsWith(";TrustServerCertificate=true;Database=db1", db1ConnectionString);

        var db2ConnectionString = await db2.Resource.ConnectionStringExpression.GetValueAsync(CancellationToken.None);
        Assert.StartsWith("Server=127.0.0.1,12455;User ID=sa;Password=", db2ConnectionString);
        Assert.EndsWith(";TrustServerCertificate=true;Database=db2Name", db2ConnectionString);

        var db3ConnectionString = await db3.Resource.ConnectionStringExpression.GetValueAsync(CancellationToken.None);
        Assert.StartsWith("Server=127.0.0.1,12455;User ID=sa;Password=", db3ConnectionString);
        Assert.EndsWith(";TrustServerCertificate=true;Database=db3Name", db3ConnectionString);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AddAzureSqlServerRunAsContainerProducesCorrectPasswordAndPort(bool addDbBeforeRunAsContainer)
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);

        var sql = builder.AddAzureSqlServer("sql");
        var pass = builder.AddParameter("pass", "p@ssw0rd1");

        IResourceBuilder<AzureSqlDatabaseResource> db1 = null!;
        IResourceBuilder<AzureSqlDatabaseResource> db2 = null!;
        IResourceBuilder<AzureSqlDatabaseResource> db3 = null!;

        if (addDbBeforeRunAsContainer)
        {
            db1 = sql.AddDatabase("db1");
            db2 = sql.AddDatabase("db2", "db2Name");
            db3 = sql.AddDatabase("db3", "db3Name").WithDefaultAzureSku();
        }

        IResourceBuilder<SqlServerServerResource>? innerSql = null;
        sql.RunAsContainer(configureContainer: c =>
        {
            c.WithEndpoint("tcp", e => e.AllocatedEndpoint = new AllocatedEndpoint(e, "localhost", 12455))
                .WithHostPort(12455)
                .WithPassword(pass);
            innerSql = c;
        });

        Assert.NotNull(innerSql);

        if (!addDbBeforeRunAsContainer)
        {
            db1 = sql.AddDatabase("db1");
            db2 = sql.AddDatabase("db2", "db2Name");
            db3 = sql.AddDatabase("db3", "db3Name").WithDefaultAzureSku();
        }

        var endpoint = Assert.Single(innerSql.Resource.Annotations.OfType<EndpointAnnotation>());
        Assert.Equal(1433, endpoint.TargetPort);
        Assert.False(endpoint.IsExternal);
        Assert.Equal("tcp", endpoint.Name);
        Assert.Equal(12455, endpoint.Port);
        Assert.Equal(ProtocolType.Tcp, endpoint.Protocol);
        Assert.Equal("tcp", endpoint.Transport);
        Assert.Equal("tcp", endpoint.UriScheme);

        Assert.True(sql.Resource.IsContainer(), "The resource should now be a container resource.");
        var serverConnectionString = await sql.Resource.ConnectionStringExpression.GetValueAsync(CancellationToken.None);
        Assert.Equal("Server=127.0.0.1,12455;User ID=sa;Password=p@ssw0rd1;TrustServerCertificate=true", serverConnectionString);

        var db1ConnectionString = await db1.Resource.ConnectionStringExpression.GetValueAsync(CancellationToken.None);
        Assert.StartsWith("Server=127.0.0.1,12455;User ID=sa;Password=p@ssw0rd1;TrustServerCertificate=true;Database=db1", db1ConnectionString);

        var db2ConnectionString = await db2.Resource.ConnectionStringExpression.GetValueAsync(CancellationToken.None);
        Assert.StartsWith("Server=127.0.0.1,12455;User ID=sa;Password=p@ssw0rd1;TrustServerCertificate=true;Database=db2Name", db2ConnectionString);

        var db3ConnectionString = await db3.Resource.ConnectionStringExpression.GetValueAsync(CancellationToken.None);
        Assert.StartsWith("Server=127.0.0.1,12455;User ID=sa;Password=p@ssw0rd1;TrustServerCertificate=true;Database=db3Name", db3ConnectionString);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void RunAsContainerAppliesAnnotationsCorrectly(bool annotationsBefore, bool addDatabaseBefore)
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);

        var sql = builder.AddAzureSqlServer("sql");
        IResourceBuilder<AzureSqlDatabaseResource>? db = null;

        if (addDatabaseBefore)
        {
            db = sql.AddDatabase("db1");
        }

        if (annotationsBefore)
        {
            sql.WithAnnotation(new Dummy1Annotation());
            db?.WithAnnotation(new Dummy1Annotation());
        }

        sql.RunAsContainer(c =>
        {
            c.WithAnnotation(new Dummy2Annotation());
        });

        if (!addDatabaseBefore)
        {
            db = sql.AddDatabase("db1");

            if (annotationsBefore)
            {
                // need to add the annotation here in this case becuase it has to be added after the DB is created
                db!.WithAnnotation(new Dummy1Annotation());
            }
        }

        if (!annotationsBefore)
        {
            sql.WithAnnotation(new Dummy1Annotation());
            db!.WithAnnotation(new Dummy1Annotation());
        }

        var sqlResourceInModel = builder.Resources.Single(r => r.Name == "sql");
        var dbResourceInModel = builder.Resources.Single(r => r.Name == "db1");

        Assert.True(sqlResourceInModel.TryGetAnnotationsOfType<Dummy1Annotation>(out var sqlAnnotations1));
        Assert.Single(sqlAnnotations1);

        Assert.True(sqlResourceInModel.TryGetAnnotationsOfType<Dummy2Annotation>(out var sqlAnnotations2));
        Assert.Single(sqlAnnotations2);

        Assert.True(dbResourceInModel.TryGetAnnotationsOfType<Dummy1Annotation>(out var dbAnnotations));
        Assert.Single(dbAnnotations);
    }   

    private sealed class Dummy1Annotation : IResourceAnnotation
    {
    }

    private sealed class Dummy2Annotation : IResourceAnnotation
    {
    }
    
    [Fact]
    public async Task AsAzureSqlDatabaseViaRunMode()
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);

#pragma warning disable CS0618 // Type or member is obsolete
        var sql = builder.AddSqlServer("sql").AsAzureSqlDatabase();
#pragma warning restore CS0618 // Type or member is obsolete
        sql.AddDatabase("db", "dbName");

        var manifest = await AzureManifestUtils.GetManifestWithBicep(sql.Resource);

        Assert.True(sql.Resource.TryGetLastAnnotation<ConnectionStringRedirectAnnotation>(out var connectionStringAnnotation));
        var azureSql = (AzureSqlServerResource)connectionStringAnnotation.Resource;
        azureSql.Outputs["sqlServerFqdn"] = "myserver";

        Assert.Equal("Server=tcp:myserver,1433;Encrypt=True;Authentication=\"Active Directory Default\"", await sql.Resource.GetConnectionStringAsync(default));
        Assert.Equal("Server=tcp:{sql.outputs.sqlServerFqdn},1433;Encrypt=True;Authentication=\"Active Directory Default\"", sql.Resource.ConnectionStringExpression.ValueExpression);

        var expectedManifest = """
            {
              "type": "azure.bicep.v0",
              "connectionString": "Server=tcp:{sql.outputs.sqlServerFqdn},1433;Encrypt=True;Authentication=\u0022Active Directory Default\u0022",
              "path": "sql.module.bicep"
            }
            """;
        Assert.Equal(expectedManifest, manifest.ManifestNode.ToString());

        await Verify(manifest.BicepText, extension: "bicep");
    }

    [Fact]
    public async Task AsAzureSqlDatabaseViaPublishMode()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish, testOutputHelper);

#pragma warning disable CS0618 // Type or member is obsolete
        var sql = builder.AddSqlServer("sql").AsAzureSqlDatabase();
#pragma warning restore CS0618 // Type or member is obsolete
        sql.AddDatabase("db", "dbName");

        var manifest = await AzureManifestUtils.GetManifestWithBicep(sql.Resource);

        Assert.True(sql.Resource.TryGetLastAnnotation<ConnectionStringRedirectAnnotation>(out var connectionStringAnnotation));
        var azureSql = (AzureSqlServerResource)connectionStringAnnotation.Resource;
        azureSql.Outputs["sqlServerFqdn"] = "myserver";

        Assert.Equal("Server=tcp:myserver,1433;Encrypt=True;Authentication=\"Active Directory Default\"", await sql.Resource.GetConnectionStringAsync(default));
        Assert.Equal("Server=tcp:{sql.outputs.sqlServerFqdn},1433;Encrypt=True;Authentication=\"Active Directory Default\"", sql.Resource.ConnectionStringExpression.ValueExpression);

        var expectedManifest = """
            {
              "type": "azure.bicep.v0",
              "connectionString": "Server=tcp:{sql.outputs.sqlServerFqdn},1433;Encrypt=True;Authentication=\u0022Active Directory Default\u0022",
              "path": "sql.module.bicep"
            }
            """;
        Assert.Equal(expectedManifest, manifest.ManifestNode.ToString());

        await Verify(manifest.BicepText, extension: "bicep");
    }

    [Fact]
    public void AddAsExistingResource_ShouldBeIdempotent_ForAzureSqlServerResource()
    {
        // Arrange
        var sqlResource = new AzureSqlServerResource("test-sql", _ => { });
        var infrastructure = new AzureResourceInfrastructure(sqlResource, "test-sql");

        // Act - Call AddAsExistingResource twice
        var firstResult = sqlResource.AddAsExistingResource(infrastructure);
        var secondResult = sqlResource.AddAsExistingResource(infrastructure);

        // Assert - Both calls should return the same resource instance, not duplicates
        Assert.Same(firstResult, secondResult);
    }

    [Fact]
    public async Task AddAsExistingResource_RespectsExistingAzureResourceAnnotation_ForAzureSqlServerResource()
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);
        var existingName = builder.AddParameter("existing-sql-name");
        var existingResourceGroup = builder.AddParameter("existing-sql-rg");

        var sql = builder.AddAzureSqlServer("test-sql")
            .AsExisting(existingName, existingResourceGroup);

        var module = builder.AddAzureInfrastructure("mymodule", infra =>
        {
            _ = sql.Resource.AddAsExistingResource(infra);
        });

        var (manifest, bicep) = await AzureManifestUtils.GetManifestWithBicep(module.Resource, skipPreparer: true);

        await Verify(manifest.ToString(), "json")
             .AppendContentAsFile(bicep, "bicep");
    }
    
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "ExecuteBeforeStartHooksAsync")]
    private static extern Task ExecuteBeforeStartHooksAsync(DistributedApplication app, CancellationToken cancellationToken);
}