// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Aspire.Dashboard.Model;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Tests.Dcp;
using Aspire.Hosting.Tests.Utils;
using Aspire.Hosting.Utils;
using Aspire.TestUtilities;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Polly.Timeout;

namespace Aspire.Hosting.Azure.Tests;

public class AzureSqlExtensionsTests(ITestOutputHelper testOutputHelper)
{
    private const string LsaFlushFailed = "** ERROR: Failed to flush deferred LSA registry changes; status=0xc0000001";
    private const string LsaLaunchFailed = "** ERROR: Failed to launch LSA; status=0xc0000001";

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
        // The Azure resources remain the model owners; the emulator is the effective SQL Server projection.
        var server = Assert.IsAssignableFrom<SqlServerServerResource>(builder.Resources.Single(resource => resource.Name == "sql"));
        var innerDatabase = Assert.IsAssignableFrom<SqlServerDatabaseResource>(builder.Resources.Single(resource => resource.Name == "db"));
        ProjectionTestHelpers.AssertProjection(sql, Assert.IsType<AzureSqlServerContainerResource>(server));
        Assert.Same(database.Resource, innerDatabase.GetOwnerOrSelf());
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
        // Pin the multi-platform image index so every attempt uses the same SQL build.
        const string imageSha256 = "2d19877a3d2e3fa1bc189a047513649490dde56e01072c41975c8522f1ae5601";

        string? volumeName = null;

        try
        {
            using var builder1 = TestDistributedApplicationBuilder.Create(testOutputHelper);
            var sql1 = builder1.AddAzureSqlServer("sql");
            var generatedVolumeName = VolumeNameGenerator.Generate(sql1, nameof(RunAsEmulatorWithDataVolumePersistsStateBetweenContainerRecreations));
            volumeName = generatedVolumeName;
            DockerUtils.AttemptDeleteDockerVolume(generatedVolumeName, throwOnFailure: true);

            var password1 = builder1.AddParameter("password", password, secret: true);
            sql1.RunAsEmulator(container => container.WithImageSHA256(imageSha256).WithPassword(password1).WithDataVolume(generatedVolumeName));
            var database1 = sql1.AddDatabase("db", databaseName);

            using (var app1 = builder1.Build())
            {
                using var startupTimeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
                await app1.StartAsync(startupTimeout.Token);

                using var databaseTimeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
                await app1.ResourceNotifications.WaitForResourceHealthyAsync(database1.Resource.Name, databaseTimeout.Token);

                await using (var connection = new SqlConnection(await database1.Resource.ConnectionStringExpression.GetValueAsync(databaseTimeout.Token)))
                {
                    await connection.OpenAsync(databaseTimeout.Token);
                    await using var command = connection.CreateCommand();
                    command.CommandText = """
                        CREATE TABLE [PersistenceCheck] ([Value] nvarchar(100) NOT NULL);
                        INSERT INTO [PersistenceCheck] ([Value]) VALUES (@value);
                        """;
                    command.Parameters.AddWithValue("@value", persistedValue);
                    await command.ExecuteNonQueryAsync(databaseTimeout.Token);
                }

                // DCP must release the writer's volume before the replacement starts, regardless of the container runtime.
                using var cleanupTimeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
                Assert.True(await app1.Services.GetRequiredService<ApplicationOrchestratorProxy>()
                    .StopAndWaitForResourceCleanupAsync(cleanupTimeout.Token), "DCP did not confirm cleanup of the initial SQL emulator.");
                await app1.StopAsync(cleanupTimeout.Token);
            }

            for (var replacementAttempt = 0; ; replacementAttempt++)
            {
                using var builder2 = TestDistributedApplicationBuilder.Create(testOutputHelper);
                var sql2 = builder2.AddAzureSqlServer("sql");
                var password2 = builder2.AddParameter("password", password, secret: true);
                sql2.RunAsEmulator(container => container.WithImageSHA256(imageSha256).WithPassword(password2).WithDataVolume(generatedVolumeName));
                var database2 = sql2.AddDatabase("db", databaseName);

                await using var app2 = builder2.Build();
                var replacementStartedAt = DateTimeOffset.UtcNow;
                using var startupTimeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
                await app2.StartAsync(startupTimeout.Token);

                using var databaseTimeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
                try
                {
                    await app2.ResourceNotifications.WaitForResourceHealthyAsync(database2.Resource.Name, databaseTimeout.Token);
                }
                catch (DistributedApplicationException) when (replacementAttempt == 0 && !databaseTimeout.IsCancellationRequested)
                {
                    if (!await TryCleanUpLsaStartupFailureAsync(app2, sql2.Resource.Name, replacementStartedAt, builder2.Configuration, databaseTimeout.Token) ||
                        databaseTimeout.IsCancellationRequested)
                    {
                        throw;
                    }

                    testOutputHelper.WriteLine("Retrying SQL emulator replacement once after LSA startup failure (exit 1).");
                    continue;
                }

                await using var connection = new SqlConnection(await database2.Resource.ConnectionStringExpression.GetValueAsync(databaseTimeout.Token));
                await connection.OpenAsync(databaseTimeout.Token);
                await using var command = connection.CreateCommand();
                command.CommandText = "SELECT [Value] FROM [PersistenceCheck]";
                Assert.Equal(persistedValue, await command.ExecuteScalarAsync(databaseTimeout.Token));

                await app2.StopAsync();
                break;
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

    private async Task<bool> TryCleanUpLsaStartupFailureAsync(DistributedApplication app, string serverName, DateTimeOffset since,
        IConfiguration configuration, CancellationToken databaseDeadline)
    {
        var runtime = configuration["DcpPublisher:ContainerRuntime"];
        if (string.IsNullOrEmpty(runtime))
        {
            runtime = configuration["ASPIRE_CONTAINER_RUNTIME"] ?? configuration["DOTNET_ASPIRE_CONTAINER_RUNTIME"];
        }

        if (!string.IsNullOrEmpty(runtime) && runtime != "docker")
        {
            testOutputHelper.WriteLine("Not retrying SQL emulator replacement: non-Docker runtime override.");
            return false;
        }

        try
        {
            using var notificationTimeout = CancellationTokenSource.CreateLinkedTokenSource(databaseDeadline);
            notificationTimeout.CancelAfter(TimeSpan.FromSeconds(10));
            // Ignore the model placeholder and wait briefly for the failed runtime instance.
            var server = await app.ResourceNotifications.WaitForResourceAsync(serverName,
                e => e.ResourceId != serverName &&
                    (e.Snapshot.State?.Text == KnownResourceStates.Exited && e.Snapshot.ExitCode is not null ||
                     e.Snapshot.HealthStatus == HealthStatus.Healthy),
                notificationTimeout.Token);
            if (server.Snapshot.State?.Text != KnownResourceStates.Exited || server.Snapshot.ExitCode != 1)
            {
                return false;
            }

            var containerId = server.Snapshot.Properties.FirstOrDefault(p => p.Name == KnownProperties.Container.Id)?.Value as string;
            if (containerId is not { Length: 64 } || !containerId.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'))
            {
                testOutputHelper.WriteLine("Not retrying SQL emulator replacement: missing full container ID.");
                return false;
            }

            var (components, _) = await RunDockerProbeAsync(["version", "--format", "{{json .Server.Components}}"], databaseDeadline);
            if (!HasDockerEngineComponent(components))
            {
                testOutputHelper.WriteLine("Not retrying SQL emulator replacement: Docker Engine identity was not confirmed.");
                return false;
            }

            if (!HasSqlContainerLifecycle(await ReadLifecycleAsync(databaseDeadline), containerId, since, requireDestroyed: false))
            {
                testOutputHelper.WriteLine("Not retrying SQL emulator replacement: uninterrupted Docker start and exit 1 were not proven.");
                return false;
            }

            var (logConfig, _) = await RunDockerProbeAsync(
                ["inspect", "--type", "container", "--format", "{{json .HostConfig.LogConfig}}", containerId], databaseDeadline);
            if (!HasLosslessDockerLogConfiguration(logConfig))
            {
                testOutputHelper.WriteLine("Not retrying SQL emulator replacement: Docker logging is not blocking, unrotated json-file.");
                return false;
            }

            // Read both streams in full after exit and before cleanup can remove the container.
            // https://github.com/docker/cli/blob/v29.5.2/cli/command/container/logs.go
            var (stdout, stderr) = await RunDockerProbeAsync(["logs", "--timestamps", containerId], databaseDeadline, stderrLimit: 65_536);
            if (!HasExactLsaStartupFailure(stdout, stderr))
            {
                testOutputHelper.WriteLine("Not retrying SQL emulator replacement: Docker logs did not prove the LSA startup failure.");
                return false;
            }
            databaseDeadline.ThrowIfCancellationRequested();

            // StopAsync can return before Docker removes the container. Use a separate cleanup budget
            // once shutdown begins, and don't reuse the volume without exact-ID destruction (issue #22919).
            using var cleanupTimeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
            await app.StopAsync(cleanupTimeout.Token);
            using var destroyDeadline = CancellationTokenSource.CreateLinkedTokenSource(databaseDeadline, cleanupTimeout.Token);
            await WaitForSqlContainerDestructionAsync(ReadLifecycleAsync, containerId, since, destroyDeadline.Token);
            return true;

            async Task<string> ReadLifecycleAsync(CancellationToken cancellationToken)
            {
                var (events, _) = await RunDockerProbeAsync(
                [
                    "events", "--since", since.ToString("O", CultureInfo.InvariantCulture),
                    "--until", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                    "--filter", "type=container", "--filter", $"container={containerId}",
                    "--format", "{{json .}}"
                ], cancellationToken);
                return events;
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or TimeoutRejectedException or
            IOException or Win32Exception or JsonException)
        {
            testOutputHelper.WriteLine($"Not retrying SQL emulator replacement: Docker evidence or cleanup unavailable ({ex.GetType().Name}: {ex.Message}).");
            return false;
        }
    }

    private static bool HasDockerEngineComponent(string components)
    {
        // Older CLIs can add an Engine component with a GitCommit to a Podman response.
        // https://github.com/docker/cli/blob/v28.5.2/cli/command/system/version.go
        using var version = JsonDocument.Parse(components);
        if (version.RootElement.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        var hasEngine = false;
        foreach (var component in version.RootElement.EnumerateArray())
        {
            if (component.ValueKind != JsonValueKind.Object ||
                !component.TryGetProperty("Name", out var name) || name.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            if (name.ValueEquals("Podman Engine"))
            {
                return false;
            }

            hasEngine |= name.ValueEquals("Engine") &&
                component.TryGetProperty("Details", out var details) && details.ValueKind == JsonValueKind.Object &&
                details.TryGetProperty("GitCommit", out var commit) && commit.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(commit.GetString());
        }

        return hasEngine;
    }

    private static bool HasLosslessDockerLogConfiguration(string logConfig)
    {
        // Inspect reports the per-container configuration after merging daemon defaults, e.g. {"Type":"json-file","Config":{}}.
        // Absent mode is blocking; absent max-size means no rotation.
        // https://github.com/moby/moby/blob/docker-v29.5.2/daemon/logs.go
        // https://docs.docker.com/engine/logging/configure/
        // https://docs.docker.com/engine/logging/drivers/json-file/
        using var document = JsonDocument.Parse(logConfig);
        var config = document.RootElement;
        return config.ValueKind == JsonValueKind.Object &&
            config.TryGetProperty("Type", out var type) && type.ValueKind == JsonValueKind.String && type.ValueEquals("json-file") &&
            config.TryGetProperty("Config", out var options) && options.ValueKind == JsonValueKind.Object &&
            !options.TryGetProperty("max-size", out _) &&
            (!options.TryGetProperty("mode", out var mode) || mode.ValueKind == JsonValueKind.String && mode.ValueEquals("blocking"));
    }

    private static bool HasExactLsaStartupFailure(string stdout, string stderr)
    {
        var flushFailures = 0;
        var launchFailures = 0;
        var lineCount = 0;
        return Scan(stdout) && Scan(stderr) && flushFailures == 1 && launchFailures == 1;

        bool Scan(string output)
        {
            ReadOnlySpan<char> remaining = output;
            while (!remaining.IsEmpty)
            {
                // Docker log records are timestamped: "2026-12-08T03:50:44.066000000Z ** ERROR: ...".
                // Split at LF; a container can include a bare CR inside a timestamped record.
                // An unstamped line may be a Docker CLI diagnostic rather than a container record.
                var newline = remaining.IndexOf('\n');
                var line = (newline < 0 ? remaining : remaining[..newline]).TrimEnd('\r');
                remaining = newline < 0 ? [] : remaining[(newline + 1)..];
                var separator = line.IndexOf(' ');
                if (++lineCount > 10_000 || separator < 0 ||
                    !DateTimeOffset.TryParse(line[..separator], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _) ||
                    line.Contains("SQL Server is now ready for client connections", StringComparison.Ordinal))
                {
                    return false;
                }

                var message = line[(separator + 1)..];
                if (message.SequenceEqual(LsaFlushFailed))
                {
                    flushFailures++;
                }
                else if (message.SequenceEqual(LsaLaunchFailed))
                {
                    launchFailures++;
                }
            }

            return true;
        }
    }

    private static async Task WaitForSqlContainerDestructionAsync(Func<CancellationToken, Task<string>> readLifecycle,
        string containerId, DateTimeOffset since, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var events = await readLifecycle(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (HasSqlContainerLifecycle(events, containerId, since, requireDestroyed: true))
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken);
        }
    }

    [Theory]
    [InlineData("""[{"Name":"Engine","Details":{"GitCommit":"568f755"}}]""", true)]
    [InlineData("""[{"Name":"Engine","Details":{"ApiVersion":"1.54","Os":"linux"}}]""", false)]
    [InlineData("""[{"Name":"Podman Engine","Details":{"GitCommit":"568f755"}}]""", false)]
    [InlineData("""[{"Name":"Engine","Details":{"GitCommit":"568f755"}},{"Name":"Podman Engine","Details":{"GitCommit":"568f755"}}]""", false)]
    public void SqlEmulatorRetryRequiresNativeDockerEngineComponent(string components, bool expected)
    {
        Assert.Equal(expected, HasDockerEngineComponent(components));
    }

    [Theory]
    [InlineData("""{"Type":"json-file","Config":{}}""", true)]
    [InlineData("""{"Type":"json-file","Config":{"mode":"blocking"}}""", true)]
    [InlineData("""{"Type":"json-file","Config":{"mode":"non-blocking"}}""", false)]
    [InlineData("""{"Type":"json-file","Config":{"mode":"blocking","max-size":"1m"}}""", false)]
    [InlineData("""{"Type":"local","Config":{}}""", false)]
    [InlineData("""{"Type":"json-file"}""", false)]
    public void SqlEmulatorRetryRequiresUnrotatedBlockingJsonFileLogs(string logConfig, bool expected)
    {
        Assert.Equal(expected, HasLosslessDockerLogConfiguration(logConfig));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("2026-12-08T03:50:45.000000000Z SQL Server is now ready for client connections.\n", false)]
    [InlineData("2026-12-08T03:50:45.000000000Z ** ERROR: Failed to launch LSA; status=0xc0000001\n", false)]
    [InlineData("Docker CLI diagnostic\n", false)]
    public void SqlEmulatorRetryRequiresExactLsaErrorsAndNoReadinessMarker(string? extraOutput, bool expected)
    {
        const string stdout = "2026-12-08T03:50:44.000000000Z \rStarting SQL Server\r\n" +
            "2026-12-08T03:50:44.066123456Z ** ERROR: Failed to flush deferred LSA registry changes; status=0xc0000001\r\n";
        const string stderr = "2026-12-08T03:50:44.067123456Z ** ERROR: Failed to launch LSA; status=0xc0000001\n";

        Assert.Equal(expected, HasExactLsaStartupFailure(stdout, stderr + extraOutput));
    }

    [Theory]
    [InlineData("0002")]
    [InlineData("0001 (additional text)")]
    public void SqlEmulatorRetryRejectsSimilarLsaMessages(string status)
    {
        const string stdout = "2026-12-08T03:50:44.066000000Z ** ERROR: Failed to flush deferred LSA registry changes; status=0xc0000001\n";
        var stderr = $"2026-12-08T03:50:44.067000000Z ** ERROR: Failed to launch LSA; status=0xc000{status}\n";

        Assert.False(HasExactLsaStartupFailure(stdout, stderr));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SqlEmulatorRetryWaitsForExactContainerDestruction(bool destroyed)
    {
        var id = new string('a', 64);
        var otherId = new string('b', 64);
        var exited = $"{DockerEvent(id, "start", 1)}\n{DockerEvent(id, "die", 2)}";
        var probes = 0;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var wait = WaitForSqlContainerDestructionAsync(_ =>
        {
            switch (++probes)
            {
                case 1:
                    return Task.FromResult(exited);
                case 2:
                    return Task.FromResult($"{exited}\n{DockerEvent(otherId, "destroy", 3)}");
                default:
                    if (!destroyed)
                    {
                        deadline.Cancel();
                        return Task.FromResult(exited);
                    }
                    return Task.FromResult($"{exited}\n{DockerEvent(id, "destroy", 4)}");
            }
        }, id, DateTimeOffset.UnixEpoch, deadline.Token);

        if (destroyed)
        {
            await wait;
        }
        else
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);
        }
        Assert.Equal(3, probes);
    }

    [Theory]
    [InlineData(null, "1", true, true)]
    [InlineData(null, "137", true, false)]
    [InlineData(null, "1", false, false)]
    [InlineData("kill", "1", true, false)]
    [InlineData("pause", "1", true, false)]
    [InlineData("unpause", "1", true, false)]
    public void SqlEmulatorRetryRequiresUninterruptedExitAndDestruction(string? intervention, string exitCode, bool destroyed, bool expected)
    {
        var id = new string('a', 64);
        var events = new List<string> { DockerEvent(id, "start", 1) };
        if (intervention is not null)
        {
            events.Add(DockerEvent(id, intervention, 2));
        }
        events.Add(DockerEvent(id, "die", 3, exitCode));
        if (destroyed)
        {
            events.Add(DockerEvent(id, "destroy", 4));
        }

        Assert.Equal(expected, HasSqlContainerLifecycle(string.Join('\n', events), id, DateTimeOffset.UnixEpoch, requireDestroyed: true));
    }

    private static string DockerEvent(string id, string action, int seconds, string exitCode = "1") => JsonSerializer.Serialize(new
    {
        Type = "container",
        Action = action,
        Actor = new { ID = id, Attributes = new { exitCode } },
        timeNano = seconds * 1_000_000_000L
    });

            private static bool HasSqlContainerLifecycle(string events, string containerId, DateTimeOffset since, bool requireDestroyed)
            {
                var started = false;
                var died = false;
                var destroyed = false;
                var previousTimestamp = (since.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) * 100;
                using var reader = new StringReader(events);
                while (reader.ReadLine() is { } line)
                {
                    // Docker emits one JSON object per line: {"Type":"container","Action":"die",
                    // "Actor":{"ID":"<full ID>","Attributes":{"exitCode":"1"}},"timeNano":1796701844066972859}.
                    using var document = JsonDocument.Parse(line);
                    var item = document.RootElement;
                    if (item.ValueKind != JsonValueKind.Object ||
                        !item.TryGetProperty("Type", out var type) || type.ValueKind != JsonValueKind.String || type.GetString() != "container" ||
                        !item.TryGetProperty("Action", out var action) || action.ValueKind != JsonValueKind.String ||
                        !item.TryGetProperty("Actor", out var actor) || actor.ValueKind != JsonValueKind.Object ||
                        !actor.TryGetProperty("ID", out var id) || id.ValueKind != JsonValueKind.String || id.GetString() != containerId ||
                        !item.TryGetProperty("timeNano", out var time) || time.ValueKind != JsonValueKind.Number ||
                        !time.TryGetInt64(out var timestamp) || timestamp < previousTimestamp)
                    {
                        return false;
                    }

                    previousTimestamp = timestamp;
                    switch (action.GetString())
                    {
                        case "kill" or "oom" or "restart":
                            return false;
                        case "pause" or "unpause" when started && !died:
                            return false;
                        case "start":
                            if (started || died)
                            {
                                return false;
                            }
                            started = true;
                            break;
                        case "die":
                            if (!started || died ||
                                !actor.TryGetProperty("Attributes", out var attributes) || attributes.ValueKind != JsonValueKind.Object ||
                                !attributes.TryGetProperty("exitCode", out var exitCode) || exitCode.ValueKind != JsonValueKind.String || exitCode.GetString() != "1")
                            {
                                return false;
                            }
                            died = true;
                            break;
                        case "destroy":
                            if (!died || destroyed)
                            {
                                return false;
                            }
                            destroyed = true;
                            break;
                    }
                }

                // Docker retains only the last 256 events; require start to rule out a truncated lifecycle.
                // https://docs.docker.com/reference/cli/docker/system/events/
                return started && died && (!requireDestroyed || destroyed);
            }

    private async Task<(string Stdout, string Stderr)> RunDockerProbeAsync(string[] arguments, CancellationToken cancellationToken, int stderrLimit = 4096)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        timeout.Token.ThrowIfCancellationRequested();
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo("docker")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            }
        };
        foreach (var argument in arguments)
        {
            process.StartInfo.ArgumentList.Add(argument);
        }

        if (!process.Start())
        {
            throw new IOException($"Docker {arguments[0]} probe could not start.");
        }

        using var stdoutReader = process.StandardOutput;
        using var stderrReader = process.StandardError;
        try
        {
            var stdout = ReadBoundedAsync(stdoutReader, 65_536);
            var stderr = ReadBoundedAsync(stderrReader, stderrLimit);
            await Task.WhenAll(stdout, stderr, process.WaitForExitAsync(timeout.Token)).WaitAsync(timeout.Token);
            timeout.Token.ThrowIfCancellationRequested();
            if (process.ExitCode != 0)
            {
                throw new IOException($"Docker {arguments[0]} probe exited with code {process.ExitCode}.");
            }

            return (await stdout, await stderr);
        }
        finally
        {
            // Request termination without waiting past the probe deadline.
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch (Exception ex) when (ex is AggregateException or InvalidOperationException or Win32Exception or NotSupportedException)
            {
                testOutputHelper.WriteLine($"Docker {arguments[0]} probe termination check or request failed ({ex.GetType().Name}: {ex.Message}).");
            }
        }

        async Task<string> ReadBoundedAsync(StreamReader reader, int limit)
        {
            var output = new StringBuilder();
            var buffer = new char[4096];
            while (await reader.ReadAsync(buffer, timeout.Token) is var length && length > 0)
            {
                if (output.Length + length > limit)
                {
                    throw new IOException($"Docker {arguments[0]} probe output exceeded its limit.");
                }

                output.Append(buffer, 0, length);
            }

            return output.ToString();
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
        SqlServerServerResource? projection = null;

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
            projection = c.Resource;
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

        Assert.Same(projection, sqlResourceInModel);
        Assert.Same(projection, Assert.Single(builder.Resources.OfType<SqlServerServerResource>()));
        Assert.Empty(builder.Resources.OfType<AzureSqlServerResource>());
        Assert.True(builder.Resources.Contains(sql.Resource));
        Assert.True(sqlResourceInModel.TryGetAnnotationsOfType<Dummy1Annotation>(out var sqlAnnotations1));
        Assert.Single(sqlAnnotations1);

        Assert.True(sqlResourceInModel.TryGetAnnotationsOfType<Dummy2Annotation>(out var sqlAnnotations2));
        Assert.Single(sqlAnnotations2);

        Assert.True(dbResourceInModel.TryGetAnnotationsOfType<Dummy1Annotation>(out var dbAnnotations));
        Assert.Single(dbAnnotations);
        Assert.Contains(db!.Resource.Annotations, annotation => annotation is HealthCheckAnnotation);
        ProjectionTestHelpers.AssertProjection(sql, Assert.IsType<AzureSqlServerContainerResource>(projection));
        Assert.IsAssignableFrom<SqlServerDatabaseResource>(dbResourceInModel);
        Assert.NotSame(db.Resource, dbResourceInModel);
        Assert.Same(db.Resource, dbResourceInModel.GetOwnerOrSelf());
        Assert.Same(
            db.Resource,
            Assert.Single(builder.Resources.GetResourceOwners(), resource => resource.Name == db.Resource.Name));
        Assert.Same(
            dbResourceInModel,
            Assert.Single(builder.Resources.GetEffectiveResources(), resource => resource.Name == db.Resource.Name));
    }

    [Fact]
    public void RunAsContainerInPublishModeKeepsAzureDatabaseAsEffectiveResource()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        var sql = builder.AddAzureSqlServer("sql")
            .RunAsContainer();
        var database = sql.AddDatabase("db1");

        Assert.Same(database.Resource, Assert.Single(builder.Resources, resource => resource.Name == "db1"));
        Assert.Same(
            database.Resource,
            Assert.Single(builder.Resources.GetResourceOwners(), resource => resource.Name == "db1"));
        Assert.Empty(builder.Resources.OfType<SqlServerDatabaseResource>());
    }

    [Fact]
    public async Task RunAsContainerReappliesContainerDefaults()
    {
        using var builder = TestDistributedApplicationBuilder.Create();

        var sql = builder.AddAzureSqlServer("sql").RunAsContainer();
        var container = Assert.IsAssignableFrom<SqlServerServerResource>(sql.Resource.AsContainer());
        Assert.True(container.TryGetContainerImageName(out var defaultImage));

        sql.RunAsContainer(container => container
            .WithImage("custom")
            .WithEnvironment("ACCEPT_EULA", "N")
            .WithEnvironment("MSSQL_SA_PASSWORD", "incorrect"));
        Assert.True(sql.Resource.AsContainer()!.TryGetContainerImageName(out var customImage));
        Assert.Equal("mcr.microsoft.com/custom:latest", customImage);

        sql.RunAsContainer();
        Assert.True(sql.Resource.AsContainer()!.TryGetContainerImageName(out var reappliedImage));
        Assert.Equal(defaultImage, reappliedImage);
        container = Assert.IsAssignableFrom<SqlServerServerResource>(sql.Resource.AsContainer());

        var environment = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(
            sql.Resource,
            DistributedApplicationOperation.Run,
            TestServiceProvider.Instance);
        Assert.Equal("Y", environment["ACCEPT_EULA"]);
        Assert.Equal(
            await container.PasswordParameter.GetValueAsync(CancellationToken.None),
            environment["MSSQL_SA_PASSWORD"]);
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

        Assert.Equal("Server=tcp:myserver,1433;Encrypt=True;Authentication=\"Active Directory Default\"", await sql.Resource.GetConnectionStringAsync());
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

        Assert.Equal("Server=tcp:myserver,1433;Encrypt=True;Authentication=\"Active Directory Default\"", await sql.Resource.GetConnectionStringAsync());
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