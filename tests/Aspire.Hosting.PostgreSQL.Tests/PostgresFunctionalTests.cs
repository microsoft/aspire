// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Data;
using System.Net;
using Aspire.TestUtilities;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Postgres;
using Aspire.Hosting.Testing;
using Aspire.Hosting.Tests.Utils;
using Aspire.Hosting.Utils;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Polly;

namespace Aspire.Hosting.PostgreSQL.Tests;

public class PostgresFunctionalTests(ITestOutputHelper testOutputHelper)
{
    [Fact]
    [RequiresFeature(TestFeature.ContainerRuntime)]
    public async Task VerifyWaitForOnPostgresServerBlocksDependentResources()
    {
        using var builder = TestDistributedApplicationBuilder.CreateWithTestContainerRegistry(testOutputHelper);

        // We use the following check added to the Postgres resource to block
        // dependent reosurces from starting. This means we'll have two checks
        // associated with the postgres resource ... the built in one and the
        // one that we add here. We'll manipulate the TCS to allow us to check
        // states at various stages of the execution.
        var healthCheckTcs = new TaskCompletionSource<HealthCheckResult>();
        builder.Services.AddHealthChecks().AddAsyncCheck("blocking_check", () =>
        {
            return healthCheckTcs.Task;
        });

        var postgres = builder.AddPostgres("postgres")
                              .WithHealthCheck("blocking_check");

        var dependentResource = builder.AddPostgres("dependentresource")
                                       .WaitFor(postgres); // Just using another postgres instance as a dependent resource.

        using var app = builder.Build();

        var pendingStart = app.StartAsync();

        // What for the postgres server to start.
        await app.ResourceNotifications.WaitForResourceAsync(postgres.Resource.Name, KnownResourceStates.Running).DefaultTimeout(TestConstants.LongTimeoutTimeSpan);

        // Wait for the dependent resource to be in the Waiting state.
        await app.ResourceNotifications.WaitForResourceAsync(dependentResource.Resource.Name, KnownResourceStates.Waiting).DefaultTimeout(TestConstants.LongTimeoutTimeSpan);

        // Now unblock the health check.
        healthCheckTcs.SetResult(HealthCheckResult.Healthy());

        // ... and wait for the resource as a whole to move into the health state.
        await app.ResourceNotifications.WaitForResourceHealthyAsync(postgres.Resource.Name).DefaultTimeout(TestConstants.LongTimeoutTimeSpan);

        // ... then the dependent resource should be able to move into a running state.
        await app.ResourceNotifications.WaitForResourceAsync(dependentResource.Resource.Name, KnownResourceStates.Running).DefaultTimeout(TestConstants.LongTimeoutTimeSpan);

        await pendingStart.DefaultTimeout(TestConstants.LongTimeoutTimeSpan); // Startup should now complete.

        // ... but we'll shut everything down immediately because we are done.
        await app.StopAsync().DefaultTimeout(TestConstants.LongTimeoutTimeSpan);
    }

    [Fact]
    [RequiresFeature(TestFeature.ContainerRuntime)]
    public async Task FreshVolume_CreatesAllDatabasesWithoutErrors()
    {
        // Covers https://github.com/microsoft/aspire/issues/18540.
        // On a fresh data volume the Postgres image runs initdb on a temporary server and then restarts
        // to the real listener. The temporary server has TCP disabled (listen_addresses=''), so the
        // server health check, and with it native database creation, can only succeed against the
        // final server. Creation must not log errors, and WaitFor dependents must be released.
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));

        using var builder = TestDistributedApplicationBuilder.CreateWithTestContainerRegistry(testOutputHelper);

        // No data volume => a fresh PGDATA (and therefore an initdb restart) on every start.
        var postgres = builder.AddPostgres("pg");
        var db1 = postgres.AddDatabase("db1");
        var db2 = postgres.AddDatabase("db2");
        var db3 = postgres.AddDatabase("db3");

        // A dependent that must be released once db1 is healthy.
        var dependent = builder.AddPostgres("dependent").WaitFor(db1);

        using var app = builder.Build();
        var startTask = app.StartAsync();
        await app.ResourceNotifications.WaitForResourceAsync(postgres.Resource.Name, KnownResourceStates.Running, cts.Token);

        var creationMessagesTask = WatchFreshCreationMessagesAsync(
            app.Services.GetRequiredService<ResourceLoggerService>(), postgres.Resource, cts.Token);

        await startTask.DefaultTimeout(TestConstants.LongTimeoutTimeSpan);

        // Every declared database must be created and become healthy: proof creation survived the restart.
        await app.ResourceNotifications.WaitForResourceHealthyAsync(db1.Resource.Name, cts.Token);
        await app.ResourceNotifications.WaitForResourceHealthyAsync(db2.Resource.Name, cts.Token);
        await app.ResourceNotifications.WaitForResourceHealthyAsync(db3.Resource.Name, cts.Token);

        await app.ResourceNotifications.WaitForResourceAsync(dependent.Resource.Name, KnownResourceStates.Running).DefaultTimeout(TestConstants.LongTimeoutTimeSpan);

        var creationMessages = await creationMessagesTask;
        Assert.Equal(3, creationMessages.Count);
        foreach (var name in new[] { "db1", "db2", "db3" })
        {
            var message = Assert.Single(creationMessages, line => line.Content.Contains($"'{name}'", StringComparison.Ordinal));
            Assert.EndsWith($"Database '{name}' created successfully", message.Content);
            Assert.False(message.IsErrorMessage);
        }

        // Once dependents are released the server is past the initdb restart, so each database must
        // accept a connection on the first attempt. No retry here: a retry would hide a restart.
        foreach (var db in new[] { db1, db2, db3 })
        {
            var connectionString = await db.Resource.ConnectionStringExpression.GetValueAsync(cts.Token);

            using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(cts.Token);
            Assert.Equal(ConnectionState.Open, connection.State);
        }

        await app.StopAsync().DefaultTimeout(TestConstants.LongTimeoutTimeSpan);
    }

    [Fact]
    [RequiresFeature(TestFeature.ContainerRuntime)]
    public async Task ConcurrentDatabaseCreation_AlreadyExistsWithoutErrorAndBecomesHealthy()
    {
        using var builder = TestDistributedApplicationBuilder.CreateWithTestContainerRegistry(testOutputHelper);

        var healthCheckTcs = new TaskCompletionSource<HealthCheckResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        builder.Services.AddHealthChecks().AddAsyncCheck("creation_gate", () => healthCheckTcs.Task);

        var postgres = builder.AddPostgres("pg")
            .WithArgs("-c", "log_error_verbosity=verbose")
            .WithHealthCheck("creation_gate");
        var db = postgres.AddDatabase("collision-db", "collision_db");
        var dependent = builder.AddPostgres("dependent").WaitFor(db);

        using var app = builder.Build();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var cancellationToken = timeout.Token;
        var startTask = app.StartAsync(cancellationToken);

        try
        {
            await app.ResourceNotifications.WaitForResourceAsync(postgres.Resource.Name, KnownResourceStates.Running, cancellationToken);
            var creationMessagesTask = WatchCreationMessagesAsync(app.Services.GetRequiredService<ResourceLoggerService>(), postgres.Resource, cancellationToken);

            var connectionString = new NpgsqlConnectionStringBuilder(
                await postgres.Resource.ConnectionStringExpression.GetValueAsync(cancellationToken))
            {
                Database = "postgres",
                Pooling = false
            }.ConnectionString;

            // The container can be running before its final TCP listener is ready.
            var connectPipeline = new ResiliencePipelineBuilder()
                .AddRetry(new() { MaxRetryAttempts = 60, Delay = TimeSpan.FromSeconds(1), ShouldHandle = new PredicateBuilder().Handle<NpgsqlException>() })
                .Build();

            await using var gateConnection = new NpgsqlConnection(connectionString);
            await connectPipeline.ExecuteAsync(async ct => await gateConnection.OpenAsync(ct), cancellationToken);
            await using var winnerConnection = new NpgsqlConnection(connectionString);
            await winnerConnection.OpenAsync(cancellationToken);
            await using var observerConnection = new NpgsqlConnection(connectionString);
            await observerConnection.OpenAsync(cancellationToken);

            await using var transaction = await gateConnection.BeginTransactionAsync(cancellationToken);
            await using (var lockCommand = new NpgsqlCommand("LOCK TABLE pg_catalog.pg_shdepend IN SHARE MODE", gateConnection, transaction))
            {
                await lockCommand.ExecuteNonQueryAsync(cancellationToken);
            }

            // PostgreSQL inserts into pg_database before writing pg_shdepend. Holding this lock
            // pauses the real competing CREATE after its uncommitted name has been indexed.
            // Aspire's CREATE then passes the name lookup but waits on that transaction's unique
            // index entry. Releasing the lock commits the winner and produces a real 23505 for
            // Aspire, independent of scheduler timing.
            // https://github.com/postgres/postgres/blob/REL_18_STABLE/src/backend/commands/dbcommands.c
            await using var winnerCommand = new NpgsqlCommand("CREATE DATABASE collision_db", winnerConnection);
            var winnerTask = winnerCommand.ExecuteNonQueryAsync(cancellationToken);

            await WaitForPostgresLockAsync(observerConnection, """
                SELECT EXISTS (
                    SELECT FROM pg_stat_activity a
                    JOIN pg_locks l ON l.pid = a.pid
                    WHERE a.pid = @winner AND l.relation = 'pg_catalog.pg_shdepend'::regclass
                        AND NOT l.granted AND @gate = ANY(pg_blocking_pids(a.pid))
                )
                """, winnerConnection.ProcessID, gateConnection.ProcessID, cancellationToken);

            healthCheckTcs.SetResult(HealthCheckResult.Healthy());

            await WaitForPostgresLockAsync(observerConnection, """
                SELECT EXISTS (
                    SELECT FROM pg_stat_activity a
                    WHERE a.query = 'CREATE DATABASE "collision_db"'
                        AND a.wait_event = 'transactionid'
                        AND @winner = ANY(pg_blocking_pids(a.pid))
                )
                """, winnerConnection.ProcessID, gateConnection.ProcessID, cancellationToken);

            await transaction.CommitAsync(cancellationToken);
            await winnerTask;
            await startTask;

            await app.ResourceNotifications.WaitForResourceHealthyAsync(db.Resource.Name, cancellationToken);
            await app.ResourceNotifications.WaitForResourceAsync(dependent.Resource.Name, KnownResourceStates.Running, cancellationToken);

            await using var dbConnection = new NpgsqlConnection(await db.Resource.ConnectionStringExpression.GetValueAsync(cancellationToken));
            await dbConnection.OpenAsync(cancellationToken);
            await using var command = new NpgsqlCommand("SELECT 1", dbConnection);
            Assert.Equal(1, await command.ExecuteScalarAsync(cancellationToken));

            var creationMessages = await creationMessagesTask;
            Assert.Collection(creationMessages,
                line => Assert.EndsWith("Creating database 'collision_db'", line.Content),
                line =>
                {
                    Assert.EndsWith("Database 'collision_db' already exists", line.Content);
                    Assert.False(line.IsErrorMessage);
                });

            await app.StopAsync(cancellationToken);
        }
        finally
        {
            healthCheckTcs.TrySetResult(HealthCheckResult.Healthy());
            timeout.Cancel();
        }
    }

    private static async Task<List<LogLine>> WatchFreshCreationMessagesAsync(ResourceLoggerService loggerService, IResource resource, CancellationToken cancellationToken)
    {
        var messages = new List<LogLine>();
        await foreach (var batch in loggerService.WatchAsync(resource).WithCancellation(cancellationToken))
        {
            messages.AddRange(batch.Where(line =>
                (line.Content.Contains("Database 'db", StringComparison.Ordinal) &&
                    (line.Content.Contains("created successfully", StringComparison.Ordinal) ||
                     line.Content.Contains("already exists", StringComparison.Ordinal))) ||
                line.Content.Contains("Failed to create database 'db", StringComparison.Ordinal)));

            if (messages.Count >= 3 || messages.Any(line => line.Content.Contains("Failed to create database", StringComparison.Ordinal)))
            {
                return messages;
            }
        }

        throw new InvalidOperationException("The PostgreSQL log stream ended before database creation completed.");
    }

    private static async Task<List<LogLine>> WatchCreationMessagesAsync(ResourceLoggerService loggerService, IResource resource, CancellationToken cancellationToken)
    {
        var creationMessages = new List<LogLine>();
        var observedUniqueViolation = false;
        await foreach (var batch in loggerService.WatchAsync(resource).WithCancellation(cancellationToken))
        {
            foreach (var line in batch)
            {
                if (line.Content.Contains("Creating database 'collision_db'", StringComparison.Ordinal) ||
                    line.Content.Contains("Database 'collision_db' already exists", StringComparison.Ordinal) ||
                    line.Content.Contains("Failed to create database 'collision_db'", StringComparison.Ordinal))
                {
                    creationMessages.Add(line);
                }

                observedUniqueViolation |= line.Content.Contains("23505: duplicate key value violates unique constraint \"pg_database_datname_index\"", StringComparison.Ordinal);
            }

            // Return on an Aspire error as well, so the unfixed implementation fails promptly.
            if (creationMessages.Any(line => line.Content.Contains("Failed to create", StringComparison.Ordinal)) ||
                (observedUniqueViolation && creationMessages.Any(line => line.Content.Contains("already exists", StringComparison.Ordinal))))
            {
                return creationMessages;
            }
        }

        throw new InvalidOperationException("The PostgreSQL log stream ended before database creation completed.");
    }

    private static async Task WaitForPostgresLockAsync(NpgsqlConnection connection, string query, int winnerPid, int gatePid, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(query, connection);
        command.Parameters.AddWithValue("winner", winnerPid);
        command.Parameters.AddWithValue("gate", gatePid);

        while (!(bool)(await command.ExecuteScalarAsync(cancellationToken))!)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken);
        }
    }

    [Fact]
    [RequiresFeature(TestFeature.ContainerRuntime)]
    public async Task VerifyPgAdminResource()
    {
        using var builder = TestDistributedApplicationBuilder.CreateWithTestContainerRegistry(testOutputHelper);

        IResourceBuilder<PgAdminContainerResource>? adminBuilder = null;
        var redis = builder.AddPostgres("postgres").WithPgAdmin(c => adminBuilder = c);
        Assert.NotNull(adminBuilder);

        using var app = builder.Build();

        await app.StartAsync();

        await app.WaitForTextAsync("Listening at", resourceName: adminBuilder.Resource.Name);

        var client = app.CreateHttpClient(adminBuilder.Resource.Name, "http");

        var path = $"/";
        var response = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    [RequiresFeature(TestFeature.ContainerRuntime)]
    public async Task VerifyPostgresResource()
    {
        var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var pipeline = new ResiliencePipelineBuilder()
            .AddRetry(new() { MaxRetryAttempts = 10, Delay = TimeSpan.FromSeconds(1), ShouldHandle = new PredicateBuilder().Handle<NpgsqlException>() })
            .Build();

        using var builder = TestDistributedApplicationBuilder.CreateWithTestContainerRegistry(testOutputHelper);

        var postgresDbName = "db1";

        var postgres = builder.AddPostgres("pg");
        var db = postgres.AddDatabase(postgresDbName);

        using var app = builder.Build();

        await app.StartAsync();

        var hb = Host.CreateApplicationBuilder();

        hb.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"ConnectionStrings:{db.Resource.Name}"] = await db.Resource.ConnectionStringExpression.GetValueAsync(default)
        });

        hb.AddNpgsqlDataSource(db.Resource.Name);

        using var host = hb.Build();

        await host.StartAsync();

        await app.ResourceNotifications.WaitForResourceHealthyAsync(postgres.Resource.Name, cts.Token);

        await pipeline.ExecuteAsync(async token =>
        {
            using var connection = host.Services.GetRequiredService<NpgsqlConnection>();
            await connection.OpenAsync(token);

            using var command = connection.CreateCommand();
            command.CommandText = $"SELECT 1";
            using var results = await command.ExecuteReaderAsync(token);

            Assert.True(results.HasRows);
        }, cts.Token);
    }

    [Fact]
    [RequiresFeature(TestFeature.ContainerRuntime)]
    public async Task VerifyWithPgWeb()
    {
        using var builder = TestDistributedApplicationBuilder.CreateWithTestContainerRegistry(testOutputHelper);

        IResourceBuilder<PgWebContainerResource>? pgWebBuilder = null;
        var dbName = "postgres";
        var pg = builder.AddPostgres("pg1");
        var db = pg.AddDatabase(dbName);
        pg.WithPgWeb(c =>
        {
            c.WaitFor(pg);
            pgWebBuilder = c;
        });

        Assert.NotNull(pgWebBuilder);

        using var app = builder.Build();

        await app.StartAsync();

        var client = app.CreateHttpClient(pgWebBuilder.Resource.Name, "http");

        await app.ResourceNotifications.WaitForResourceHealthyAsync(pgWebBuilder.Resource.Name).DefaultTimeout(TestConstants.LongTimeoutTimeSpan);

        var httpContent = new MultipartFormDataContent
        {
            { new StringContent(dbName), "bookmark_id" }
        };

        client.DefaultRequestHeaders.Add("x-session-id", Guid.NewGuid().ToString());

        var response = await client.PostAsync("/api/connect", httpContent);
        var d = await response.Content.ReadAsStringAsync();

        testOutputHelper.WriteLine("RESPONSE: \r\n" + d);

        response.EnsureSuccessStatusCode();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [RequiresFeature(TestFeature.ContainerRuntime)]
    public async Task WithDataShouldPersistStateBetweenUsages(bool useVolume)
    {
        var postgresDbName = "tempdb";

        string? volumeName = null;
        string? bindMountPath = null;

        var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var pipeline = new ResiliencePipelineBuilder()
            .AddRetry(new() { MaxRetryAttempts = 10, Delay = TimeSpan.FromSeconds(1), ShouldHandle = new PredicateBuilder().Handle<NpgsqlException>() })
            .Build();

        try
        {
            using var builder1 = TestDistributedApplicationBuilder.CreateWithTestContainerRegistry(testOutputHelper);

            var username = "postgres";
            var password = "p@ssw0rd1";

            var usernameParameter = builder1.AddParameter("user", username);
            var passwordParameter = builder1.AddParameter("pwd", password, secret: true);
            var postgres1 = builder1.AddPostgres("pg", usernameParameter, passwordParameter);

            var db1 = postgres1.AddDatabase(postgresDbName);

            if (useVolume)
            {
                // Use a deterministic volume name to prevent them from exhausting the machines if deletion fails
                volumeName = VolumeNameGenerator.Generate(postgres1, nameof(WithDataShouldPersistStateBetweenUsages));

                // If the volume already exists (because of a crashing previous run), delete it
                DockerUtils.AttemptDeleteDockerVolume(volumeName, throwOnFailure: true);
                postgres1.WithDataVolume(volumeName);
            }
            else
            {
                bindMountPath = Path.Combine(Directory.CreateTempSubdirectory().FullName, "data");

                postgres1.WithDataBindMount(bindMountPath);
            }

            using (var app = builder1.Build())
            {
                await app.StartAsync();

                await app.ResourceNotifications.WaitForResourceHealthyAsync(db1.Resource.Name, cts.Token);

                try
                {
                    var hb = Host.CreateApplicationBuilder();
                    hb.AddTestLogging(testOutputHelper);

                    hb.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        [$"ConnectionStrings:{db1.Resource.Name}"] = await db1.Resource.ConnectionStringExpression.GetValueAsync(default)
                    });

                    hb.AddNpgsqlDataSource(db1.Resource.Name);

                    using (var host = hb.Build())
                    {
                        await host.StartAsync();

                        await pipeline.ExecuteAsync(async token =>
                        {
                            using var connection = host.Services.GetRequiredService<NpgsqlConnection>();
                            await connection.OpenAsync(token);

                            using var command = connection.CreateCommand();
                            command.CommandText = """
                                CREATE TABLE cars (brand VARCHAR(255));
                                INSERT INTO cars (brand) VALUES ('BatMobile');
                                SELECT * FROM cars;
                            """;

                            using var results = await command.ExecuteReaderAsync(token);

                            Assert.True(results.HasRows);
                        }, cts.Token);
                    }
                }
                finally
                {
                    // Stops the container, or the Volume/mount would still be in use
                    await app.StopAsync();
                }
            }

            using var builder2 = TestDistributedApplicationBuilder.CreateWithTestContainerRegistry(testOutputHelper);
            usernameParameter = builder2.AddParameter("user", username);
            passwordParameter = builder2.AddParameter("pwd", password, secret: true);

            var postgres2 = builder2.AddPostgres("pg", usernameParameter, passwordParameter);
            var db2 = postgres2.AddDatabase(postgresDbName);

            if (useVolume)
            {
                postgres2.WithDataVolume(volumeName);
            }
            else
            {
                postgres2.WithDataBindMount(bindMountPath!);
            }

            using (var app = builder2.Build())
            {
                await app.StartAsync();

                await app.ResourceNotifications.WaitForResourceHealthyAsync(db2.Resource.Name, cts.Token);

                try
                {
                    var hb = Host.CreateApplicationBuilder();
                    hb.AddTestLogging(testOutputHelper);

                    hb.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        [$"ConnectionStrings:{db2.Resource.Name}"] = await db2.Resource.ConnectionStringExpression.GetValueAsync(default)
                    });

                    hb.AddNpgsqlDataSource(db2.Resource.Name);

                    using (var host = hb.Build())
                    {
                        await host.StartAsync();

                        await pipeline.ExecuteAsync(async token =>
                        {
                            using var connection = host.Services.GetRequiredService<NpgsqlConnection>();
                            await connection.OpenAsync(token);

                            using var command = connection.CreateCommand();
                            command.CommandText = $"SELECT * FROM cars;";
                            using var results = await command.ExecuteReaderAsync(token);

                            Assert.True(await results.ReadAsync(token));
                            Assert.Equal("BatMobile", results.GetString("brand"));
                            Assert.False(await results.ReadAsync(token));
                        }, cts.Token);
                    }
                }
                finally
                {
                    // Stops the container, or the Volume/mount would still be in use
                    await app.StopAsync();
                }
            }

        }
        finally
        {
            if (volumeName is not null)
            {
                DockerUtils.AttemptDeleteDockerVolume(volumeName);
            }

            if (bindMountPath is not null)
            {
                try
                {
                    Directory.Delete(Path.GetDirectoryName(bindMountPath)!, recursive: true);
                }
                catch
                {
                    // Don't fail test if we can't clean the temporary folder
                }
            }
        }
    }

    [Fact]
    [RequiresFeature(TestFeature.ContainerRuntime)]
    public async Task VerifyWithInitBindMount()
    {
        // Creates a script that should be executed when the container is initialized.

        var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var pipeline = new ResiliencePipelineBuilder()
            .AddRetry(new() { MaxRetryAttempts = 3, Delay = TimeSpan.FromSeconds(2) })
            .Build();

        var bindMountPath = Directory.CreateTempSubdirectory().FullName;

        if (!OperatingSystem.IsWindows())
        {
            const UnixFileMode BindMountPermissions =
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherExecute;

            File.SetUnixFileMode(bindMountPath, BindMountPermissions);
        }

        try
        {
            File.WriteAllText(Path.Combine(bindMountPath, "init.sql"), """
                CREATE TABLE "Cars" (brand VARCHAR(255));
                INSERT INTO "Cars" (brand) VALUES ('BatMobile');
                """);

            using var builder = TestDistributedApplicationBuilder
                .CreateWithTestContainerRegistry(testOutputHelper);

            var postgresDbName = "db1";
            var postgres = builder.AddPostgres("pg").WithEnvironment("POSTGRES_DB", postgresDbName);

            var db = postgres.AddDatabase(postgresDbName);

#pragma warning disable CS0618 // Type or member is obsolete
            postgres.WithInitBindMount(bindMountPath);
#pragma warning restore CS0618 // Type or member is obsolete

            using var app = builder.Build();

            await app.StartAsync();

            var hb = Host.CreateApplicationBuilder();

            hb.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                [$"ConnectionStrings:{db.Resource.Name}"] = await db.Resource.ConnectionStringExpression.GetValueAsync(default)
            });

            hb.AddNpgsqlDataSource(db.Resource.Name);

            using var host = hb.Build();

            await host.StartAsync();

            await app.ResourceNotifications.WaitForResourceHealthyAsync(db.Resource.Name, cts.Token);

            // Wait until the database is available
            await pipeline.ExecuteAsync(async token =>
            {
                using var connection = host.Services.GetRequiredService<NpgsqlConnection>();
                await connection.OpenAsync(token);
                Assert.Equal(ConnectionState.Open, connection.State);
            }, cts.Token);

            await pipeline.ExecuteAsync(async token =>
            {
                using var connection = host.Services.GetRequiredService<NpgsqlConnection>();
                await connection.OpenAsync(token);

                using var command = connection.CreateCommand();
                command.CommandText = $"SELECT * FROM \"Cars\";";
                using var results = await command.ExecuteReaderAsync(token);

                Assert.True(await results.ReadAsync(token));
                Assert.Equal("BatMobile", results.GetString("brand"));
                Assert.False(await results.ReadAsync(token));
            }, cts.Token);
        }
        finally
        {
            try
            {
                Directory.Delete(bindMountPath, true);
            }
            catch
            {
                // Don't fail test if we can't clean the temporary folder
            }
        }
    }

    [Fact]
    [RequiresFeature(TestFeature.ContainerRuntime)]
    public async Task VerifyWithInitFiles()
    {
        // Creates a script that should be executed when the container is initialized.

        var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var pipeline = new ResiliencePipelineBuilder()
            .AddRetry(new() { MaxRetryAttempts = 3, Delay = TimeSpan.FromSeconds(2) })
            .Build();

        var initFilesPath = Directory.CreateTempSubdirectory().FullName;

        try
        {
            File.WriteAllText(Path.Combine(initFilesPath, "init.sql"), """
                CREATE TABLE "Cars" (brand VARCHAR(255));
                INSERT INTO "Cars" (brand) VALUES ('BatMobile');
                """);

            using var builder = TestDistributedApplicationBuilder
                .CreateWithTestContainerRegistry(testOutputHelper);

            var postgresDbName = "db1";
            var postgres = builder.AddPostgres("pg")
                                  .WithEnvironment("POSTGRES_DB", postgresDbName)
                                  .WithInitFiles(initFilesPath);

            var db = postgres.AddDatabase(postgresDbName);

            using var app = builder.Build();

            await app.StartAsync();

            var hb = Host.CreateApplicationBuilder();

            hb.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                [$"ConnectionStrings:{db.Resource.Name}"] = await db.Resource.ConnectionStringExpression.GetValueAsync(default)
            });

            hb.AddNpgsqlDataSource(db.Resource.Name);

            using var host = hb.Build();

            await host.StartAsync();

            await app.ResourceNotifications.WaitForResourceHealthyAsync(db.Resource.Name, cts.Token);

            // Wait until the database is available
            await pipeline.ExecuteAsync(async token =>
            {
                using var connection = host.Services.GetRequiredService<NpgsqlConnection>();
                await connection.OpenAsync(token);
                Assert.Equal(ConnectionState.Open, connection.State);
            }, cts.Token);

            await pipeline.ExecuteAsync(async token =>
            {
                using var connection = host.Services.GetRequiredService<NpgsqlConnection>();
                await connection.OpenAsync(token);

                using var command = connection.CreateCommand();
                command.CommandText = $"SELECT * FROM \"Cars\";";
                using var results = await command.ExecuteReaderAsync(token);

                Assert.True(await results.ReadAsync(token));
                Assert.Equal("BatMobile", results.GetString("brand"));
                Assert.False(await results.ReadAsync(token));
            }, cts.Token);
        }
        finally
        {
            try
            {
                Directory.Delete(initFilesPath, true);
            }
            catch
            {
                // Don't fail test if we can't clean the temporary folder
            }
        }
    }

    [Fact]
    [RequiresFeature(TestFeature.ContainerRuntime)]
    public async Task Postgres_WithPersistentLifetime_ReusesContainers()
    {
        var cts = new CancellationTokenSource(TimeSpan.FromMinutes(10));

        // Use the same path for both runs
        using var workspace = TemporaryWorkspace.Create(testOutputHelper);

        var before = await RunContainersAsync();
        var after = await RunContainersAsync();

        Assert.All(before, Assert.NotNull);
        Assert.All(after, Assert.NotNull);
        Assert.Equal(before, after);

        async Task<string?[]> RunContainersAsync()
        {
            using var builder = TestDistributedApplicationBuilder.CreateWithTestContainerRegistry(testOutputHelper)
                .WithTempAspireStore(workspace.Path)
                .WithResourceCleanUp(false);

            var passwordParameter = builder.AddParameter("pwd", "p@ssword1", secret: true);
            builder
                .AddPostgres("resource", password: passwordParameter).WithPersistentLifetime()
                .WithPgWeb(c => c.WithPersistentLifetime())
                .WithPgAdmin(c => c.WithPersistentLifetime())
                .AddDatabase("mydb");

            var app = builder.Build();
            await app.StartAsync(cts.Token);

            var rns = app.Services.GetRequiredService<ResourceNotificationService>();

            var postgresId = await GetContainerIdAsync(rns, "resource", cts.Token);

            var pgWebId = await GetContainerIdAsync(rns, "pgweb", cts.Token);

            var pgadminId = await GetContainerIdAsync(rns, "pgadmin", cts.Token);

            await app.StopAsync(cts.Token).WaitAsync(TimeSpan.FromMinutes(1), cts.Token);

            return [postgresId, pgWebId, pgadminId];
        }

        static async Task<string?> GetContainerIdAsync(ResourceNotificationService rns, string resourceName, CancellationToken cancellationToken)
        {
            await rns.WaitForResourceHealthyAsync(resourceName, cancellationToken);
            var resourceEvent = await rns.WaitForResourceAsync(resourceName, (evt) =>
            {
                return evt.Snapshot.Properties.FirstOrDefault(x => x.Name == "container.id")?.Value != null;
            }, cancellationToken);

            return resourceEvent.Snapshot.Properties.FirstOrDefault(x => x.Name == "container.id")?.Value?.ToString();
        }
    }

    [Fact]
    [RequiresFeature(TestFeature.ContainerRuntime)]
    public async Task AddDatabaseCreatesDatabaseWithCustomScript()
    {
        const string databaseName = "newdb";

        var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));

        using var builder = TestDistributedApplicationBuilder.CreateWithTestContainerRegistry(testOutputHelper);

        var postgres = builder.AddPostgres("pg1");

        var newDb = postgres.AddDatabase(databaseName)
            .WithCreationScript($$"""
                CREATE DATABASE {{databaseName}}
                    ENCODING = 'UTF8';
                """);

        using var app = builder.Build();

        await app.StartAsync(cts.Token);

        var hb = Host.CreateApplicationBuilder();
        hb.AddTestLogging(testOutputHelper);

        hb.Configuration[$"ConnectionStrings:{newDb.Resource.Name}"] = await newDb.Resource.ConnectionStringExpression.GetValueAsync(default);

        hb.AddNpgsqlDataSource(newDb.Resource.Name);

        using var host = hb.Build();

        await host.StartAsync();

        await app.ResourceNotifications.WaitForResourceHealthyAsync(newDb.Resource.Name, cts.Token);

        // Verify that the resource logger emitted feedback about the custom creation script.
        // Logs are attributed to the parent server resource, not the database resource.
        await app.WaitForAllTextAsync(
            ["Executing custom creation script for database", "Completed custom creation script for database"],
            resourceName: postgres.Resource.Name,
            cts.Token);

        var conn = host.Services.GetRequiredService<NpgsqlConnection>();

        if (conn.State != ConnectionState.Open)
        {
            await conn.OpenAsync(cts.Token);
        }

        Assert.Equal(ConnectionState.Open, conn.State);
    }

    [Fact]
    [RequiresFeature(TestFeature.ContainerRuntime)]
    public async Task AddDatabaseCreatesDatabaseWithSpecialNames()
    {
        const string databaseName = "!']`'[\"";
        const string resourceName = "db";

        var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));

        using var builder = TestDistributedApplicationBuilder.CreateWithTestContainerRegistry(testOutputHelper);

        var postgres = builder.AddPostgres("pg1");

        var newDb = postgres.AddDatabase(resourceName, databaseName);

        using var app = builder.Build();

        await app.StartAsync(cts.Token);

        var hb = Host.CreateApplicationBuilder();
        hb.AddTestLogging(testOutputHelper);

        hb.Configuration[$"ConnectionStrings:{newDb.Resource.Name}"] = await newDb.Resource.ConnectionStringExpression.GetValueAsync(default);

        hb.AddNpgsqlDataSource(newDb.Resource.Name);

        using var host = hb.Build();

        await host.StartAsync();

        await app.ResourceNotifications.WaitForResourceHealthyAsync(newDb.Resource.Name, cts.Token);

        var conn = host.Services.GetRequiredService<NpgsqlConnection>();

        if (conn.State != ConnectionState.Open)
        {
            await conn.OpenAsync(cts.Token);
        }

        Assert.Equal(ConnectionState.Open, conn.State);
    }

    [Fact]
    [RequiresFeature(TestFeature.ContainerRuntime)]
    public async Task AddDatabaseCreatesDatabaseResiliently()
    {
        // Creating the database multiple times should not fail

        const string databaseName = "db1";
        const string resourceName = "db";

        string? volumeName = null;

        var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var pipeline = new ResiliencePipelineBuilder()
            .AddRetry(new() { MaxRetryAttempts = 3, BackoffType = DelayBackoffType.Linear, Delay = TimeSpan.FromSeconds(2) })
            .Build();

        var username = "postgres";
        var password = "p@ssw0rd1";

        try
        {
            for (var i = 0; i < 2; i++)
            {
                using var builder = TestDistributedApplicationBuilder.CreateWithTestContainerRegistry(testOutputHelper);

                var usernameParameter = builder.AddParameter("user", username);
                var passwordParameter = builder.AddParameter("pwd", password, secret: true);

                var postgres = builder.AddPostgres("pg1", usernameParameter, passwordParameter);

                // Use a deterministic volume name to prevent them from exhausting the machines if deletion fails
                volumeName = VolumeNameGenerator.Generate(postgres, nameof(AddDatabaseCreatesDatabaseResiliently));

                if (i == 0)
                {
                    // If the volume already exists (because of a crashing previous run), delete it
                    DockerUtils.AttemptDeleteDockerVolume(volumeName);
                }

                postgres.WithDataVolume(volumeName);

                var newDb = postgres.AddDatabase(resourceName, databaseName);

                using var app = builder.Build();

                await app.StartAsync(cts.Token);

                var hb = Host.CreateApplicationBuilder();
                hb.AddTestLogging(testOutputHelper);

                hb.Configuration[$"ConnectionStrings:{newDb.Resource.Name}"] = await newDb.Resource.ConnectionStringExpression.GetValueAsync(default);

                hb.AddNpgsqlDataSource(newDb.Resource.Name);

                using var host = hb.Build();

                await host.StartAsync();

                await app.ResourceNotifications.WaitForResourceHealthyAsync(postgres.Resource.Name, cts.Token);

                // Test connection
                await pipeline.ExecuteAsync(async token =>
                {
                    var conn = host.Services.GetRequiredService<NpgsqlConnection>();

                    if (conn.State != ConnectionState.Open)
                    {
                        await conn.OpenAsync(token);
                    }

                    Assert.Equal(ConnectionState.Open, conn.State);
                }, cts.Token);

                await app.StopAsync(cts.Token);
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

    [Fact]
    [RequiresFeature(TestFeature.ContainerRuntime)]
    public async Task AddDatabaseCreatesMultipleDatabases()
    {
        var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));

        using var builder = TestDistributedApplicationBuilder.CreateWithTestContainerRegistry(testOutputHelper);

        var postgres = builder.AddPostgres("pg1");

        var db1 = postgres.AddDatabase("db1");
        var db2 = postgres.AddDatabase("db2");
        var db3 = postgres.AddDatabase("db3");

        var dbs = new[] { db1, db2, db3 };

        using var app = builder.Build();

        await app.StartAsync(cts.Token);

        var hb = Host.CreateApplicationBuilder();
        hb.AddTestLogging(testOutputHelper);

        foreach (var db in dbs)
        {
            hb.Configuration[$"ConnectionStrings:{db.Resource.Name}"] = await db.Resource.ConnectionStringExpression.GetValueAsync(default);
            hb.AddKeyedNpgsqlDataSource(db.Resource.Name);
        }

        using var host = hb.Build();

        await host.StartAsync();

        foreach (var db in dbs)
        {
            await app.ResourceNotifications.WaitForResourceHealthyAsync(db.Resource.Name, cts.Token);

            var conn = host.Services.GetRequiredKeyedService<NpgsqlConnection>(db.Resource.Name);

            if (conn.State != ConnectionState.Open)
            {
                await conn.OpenAsync(cts.Token);
            }

            Assert.Equal(ConnectionState.Open, conn.State);
        }
    }
    [Fact]
    [RequiresFeature(TestFeature.ContainerRuntime)]
    public Task Postgres_WithPersistentLifetime_ReusesContainerWithDefaults()
    {
        return PersistentContainerTestHelpers.AssertResourceReusesContainerAsync(
            testOutputHelper,
            builder => builder.AddPostgres("resource").WithPersistentLifetime(),
            "resource",
            useTestContainerRegistry: true);
    }

}
