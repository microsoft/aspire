// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Data.Common;
using Aspire.Hosting.ApplicationModel;

namespace Aspire.Hosting.EntityFrameworkCore;

internal enum EFDatabaseProviderKind
{
    Unknown,
    SqlServer,
    PostgreSql,
    MySql,
    Sqlite,
    Oracle
}

/// <summary>
/// Queries the EF Core migrations history table directly via an ADO.NET <see cref="DbConnection"/>
/// already present in the AppHost, avoiding hard package dependencies on individual database drivers.
/// </summary>
internal static class EFMigrationHistoryReader
{
    // Keep the fast-path check bounded across both connection open and query execution so an
    // unresponsive database never stalls startup longer than falling back to dotnet-ef would.
    internal static TimeSpan DefaultFastPathTimeout { get; } = TimeSpan.FromSeconds(5);
    private const string MigrationIdColumnName = "MigrationId";

    public static async ValueTask<EFDatabaseProviderKind> DetectProviderAsync(
        IResourceWithConnectionString? resource,
        string connectionString,
        CancellationToken cancellationToken)
    {
        if (resource is not null)
        {
            // Tier 1: Authoritative connection properties exposed by Aspire database integrations
            // (e.g., mssql://, postgresql://, mysql://, oracle://, sqlite://, or JDBC equivalents).
            foreach (var (key, expression) in resource.GetConnectionProperties())
            {
                if (!string.Equals(key, "Uri", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(key, "JdbcConnectionString", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string? value;
                try
                {
                    value = await expression.GetValueAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception) when (!cancellationToken.IsCancellationRequested)
                {
                    continue;
                }

                var fromProperty = DetectProviderFromUriOrJdbc(value);
                if (fromProperty != EFDatabaseProviderKind.Unknown)
                {
                    return fromProperty;
                }
            }

            // Tier 2: Resource CLR type name (for integrations that don't expose Uri/JdbcConnectionString).
            var fromTypeName = DetectProviderFromResourceTypeName(resource.GetType().FullName);
            if (fromTypeName != EFDatabaseProviderKind.Unknown)
            {
                return fromTypeName;
            }
        }

        // Tier 3: Conservative connection string heuristics (primarily for AddConnectionString resources).
        return DetectProviderFromConnectionString(connectionString);
    }

    internal static EFDatabaseProviderKind DetectProviderFromUriOrJdbc(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return EFDatabaseProviderKind.Unknown;
        }

        var trimmed = value.Trim();

        if (trimmed.StartsWith("mssql://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("sqlserver://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("jdbc:sqlserver:", StringComparison.OrdinalIgnoreCase))
        {
            return EFDatabaseProviderKind.SqlServer;
        }

        if (trimmed.StartsWith("postgresql://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("postgres://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("jdbc:postgresql:", StringComparison.OrdinalIgnoreCase))
        {
            return EFDatabaseProviderKind.PostgreSql;
        }

        if (trimmed.StartsWith("mysql://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("mariadb://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("jdbc:mysql:", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("jdbc:mariadb:", StringComparison.OrdinalIgnoreCase))
        {
            return EFDatabaseProviderKind.MySql;
        }

        if (trimmed.StartsWith("sqlite://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("jdbc:sqlite:", StringComparison.OrdinalIgnoreCase))
        {
            return EFDatabaseProviderKind.Sqlite;
        }

        if (trimmed.StartsWith("oracle://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("jdbc:oracle:", StringComparison.OrdinalIgnoreCase))
        {
            return EFDatabaseProviderKind.Oracle;
        }

        return EFDatabaseProviderKind.Unknown;
    }

    internal static EFDatabaseProviderKind DetectProviderFromResourceTypeName(string? fullTypeName)
    {
        if (string.IsNullOrEmpty(fullTypeName))
        {
            return EFDatabaseProviderKind.Unknown;
        }

        // Check MySql/MariaDb before SqlServer because "MySqlServerResource" contains "SqlServer".
        if (fullTypeName.Contains("MySql", StringComparison.OrdinalIgnoreCase) ||
            fullTypeName.Contains("MariaDb", StringComparison.OrdinalIgnoreCase))
        {
            return EFDatabaseProviderKind.MySql;
        }

        if (fullTypeName.Contains("SqlServer", StringComparison.OrdinalIgnoreCase) ||
            fullTypeName.Contains("AzureSql", StringComparison.OrdinalIgnoreCase))
        {
            return EFDatabaseProviderKind.SqlServer;
        }

        if (fullTypeName.Contains("Postgres", StringComparison.OrdinalIgnoreCase) ||
            fullTypeName.Contains("Npgsql", StringComparison.OrdinalIgnoreCase))
        {
            return EFDatabaseProviderKind.PostgreSql;
        }

        if (fullTypeName.Contains("Sqlite", StringComparison.OrdinalIgnoreCase))
        {
            return EFDatabaseProviderKind.Sqlite;
        }

        if (fullTypeName.Contains("Oracle", StringComparison.OrdinalIgnoreCase))
        {
            return EFDatabaseProviderKind.Oracle;
        }

        return EFDatabaseProviderKind.Unknown;
    }

    internal static EFDatabaseProviderKind DetectProviderFromConnectionString(string connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return EFDatabaseProviderKind.Unknown;
        }

        var fromUri = DetectProviderFromUriOrJdbc(connectionString);
        if (fromUri != EFDatabaseProviderKind.Unknown)
        {
            return fromUri;
        }

        DbConnectionStringBuilder csb;
        try
        {
            csb = new DbConnectionStringBuilder { ConnectionString = connectionString };
        }
        catch (ArgumentException)
        {
            return EFDatabaseProviderKind.Unknown;
        }

        bool HasKey(string key) => csb.ContainsKey(key);
        string? GetValue(string key) => csb.TryGetValue(key, out var val) ? val?.ToString() : null;

        // Oracle TNS descriptors or TNS_ADMIN
        var dataSource = GetValue("Data Source");
        if (HasKey("TNS_ADMIN") ||
            (dataSource is not null && dataSource.Contains("(DESCRIPTION=", StringComparison.OrdinalIgnoreCase)))
        {
            return EFDatabaseProviderKind.Oracle;
        }

        // SQLite: Data Source / Filename without server-oriented keywords
        var hasServerOrHost = HasKey("Server") || HasKey("Host") || HasKey("Addr") || HasKey("Address") || HasKey("Network Address");
        var hasAuthOrCatalog = HasKey("Initial Catalog") || HasKey("User Id") || HasKey("Uid") || HasKey("Username") || HasKey("User");
        var sqliteSource = dataSource ?? GetValue("Filename");
        if (!hasServerOrHost && !hasAuthOrCatalog && !string.IsNullOrWhiteSpace(sqliteSource))
        {
            if (string.Equals(sqliteSource, ":memory:", StringComparison.OrdinalIgnoreCase) ||
                sqliteSource.EndsWith(".db", StringComparison.OrdinalIgnoreCase) ||
                sqliteSource.EndsWith(".sqlite", StringComparison.OrdinalIgnoreCase) ||
                sqliteSource.EndsWith(".sqlite3", StringComparison.OrdinalIgnoreCase) ||
                HasKey("Filename") ||
                HasKey("Mode") ||
                HasKey("Cache"))
            {
                return EFDatabaseProviderKind.Sqlite;
            }
        }

        // SQL Server distinctive keywords
        if (HasKey("Initial Catalog") ||
            HasKey("TrustServerCertificate") ||
            HasKey("Trust Server Certificate") ||
            HasKey("MultipleActiveResultSets") ||
            HasKey("Integrated Security") ||
            HasKey("ApplicationIntent") ||
            HasKey("AttachDbFilename"))
        {
            return EFDatabaseProviderKind.SqlServer;
        }

        // PostgreSQL distinctive keywords
        if (HasKey("Username") ||
            HasKey("Search Path") ||
            HasKey("Include Error Detail") ||
            (HasKey("Host") && string.Equals(GetValue("Port"), "5432", StringComparison.Ordinal)))
        {
            return EFDatabaseProviderKind.PostgreSql;
        }

        // MySQL distinctive keywords
        if (HasKey("Uid") ||
            HasKey("AllowUserVariables") ||
            HasKey("Convert Zero Datetime") ||
            (HasKey("Server") && string.Equals(GetValue("Port"), "3306", StringComparison.Ordinal)))
        {
            return EFDatabaseProviderKind.MySql;
        }

        return EFDatabaseProviderKind.Unknown;
    }

    internal static string BuildSelectMigrationIdsQuery(
        EFDatabaseProviderKind provider,
        string tableName,
        string? schemaName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);

        var quotedColumn = QuoteIdentifier(provider, MigrationIdColumnName);
        var quotedTable = QuoteIdentifier(provider, tableName);

        if (!string.IsNullOrWhiteSpace(schemaName))
        {
            var quotedSchema = QuoteIdentifier(provider, schemaName);
            return $"SELECT {quotedColumn} FROM {quotedSchema}.{quotedTable}";
        }

        return $"SELECT {quotedColumn} FROM {quotedTable}";
    }

    internal static string QuoteIdentifier(EFDatabaseProviderKind provider, string identifier) => provider switch
    {
        EFDatabaseProviderKind.SqlServer => $"[{identifier.Replace("]", "]]", StringComparison.Ordinal)}]",
        EFDatabaseProviderKind.MySql => $"`{identifier.Replace("`", "``", StringComparison.Ordinal)}`",
        EFDatabaseProviderKind.PostgreSql or EFDatabaseProviderKind.Sqlite or EFDatabaseProviderKind.Oracle =>
            $"\"{identifier.Replace("\"", "\"\"", StringComparison.Ordinal)}\"",
        _ => throw new ArgumentOutOfRangeException(nameof(provider), provider, "Unsupported database provider.")
    };

    /// <summary>
    /// Prepares a connection string for the read-only fast-path check:
    /// disables ADO.NET connection pooling so the AppHost never holds an idle session or file lock
    /// that would break dashboard Drop/Reset Database commands, and for SQLite requires an existing
    /// rooted file path opened with <c>Mode=ReadOnly</c> so the check cannot create a stray file or
    /// read a different relative path than <c>dotnet-ef</c>.
    /// </summary>
    internal static bool TryPrepareFastPathConnectionString(
        EFDatabaseProviderKind provider,
        string connectionString,
        out string preparedConnectionString,
        out string? failureReason)
    {
        preparedConnectionString = connectionString;
        failureReason = null;

        if (provider == EFDatabaseProviderKind.Sqlite)
        {
            DbConnectionStringBuilder csb;
            try
            {
                csb = new DbConnectionStringBuilder { ConnectionString = connectionString };
            }
            catch (ArgumentException ex)
            {
                failureReason = $"Could not parse SQLite connection string: {ex.Message}";
                return false;
            }

            var dataSource = csb.TryGetValue("Data Source", out var ds) ? ds?.ToString()
                : csb.TryGetValue("Filename", out var fn) ? fn?.ToString()
                : null;

            // Relative SQLite paths resolve against the AppHost working directory here, whereas
            // dotnet-ef runs in the startup project directory. Also never open an in-memory or
            // missing file, because SQLite defaults to Mode=ReadWriteCreate.
            if (string.IsNullOrWhiteSpace(dataSource) ||
                string.Equals(dataSource, ":memory:", StringComparison.OrdinalIgnoreCase) ||
                !Path.IsPathRooted(dataSource))
            {
                failureReason = "SQLite fast-path check requires a rooted file path in Data Source.";
                return false;
            }

            if (!File.Exists(dataSource))
            {
                failureReason = $"SQLite database file '{dataSource}' does not exist yet.";
                return false;
            }

            csb["Mode"] = "ReadOnly";
            csb["Pooling"] = "False";
            preparedConnectionString = csb.ConnectionString;
            return true;
        }

        // Disable ADO.NET pooling so closing the fast-path connection immediately releases the
        // physical server session (preventing DROP DATABASE failures in PostgreSQL/etc.).
        if (Uri.TryCreate(connectionString, UriKind.Absolute, out var uri) &&
            (uri.Scheme.Equals("postgres", StringComparison.OrdinalIgnoreCase) ||
             uri.Scheme.Equals("postgresql", StringComparison.OrdinalIgnoreCase) ||
             uri.Scheme.Equals("mysql", StringComparison.OrdinalIgnoreCase) ||
             uri.Scheme.Equals("mariadb", StringComparison.OrdinalIgnoreCase)))
        {
            var separator = connectionString.Contains('?', StringComparison.Ordinal) ? "&" : "?";
            preparedConnectionString = connectionString.Contains("pooling=", StringComparison.OrdinalIgnoreCase)
                ? connectionString
                : $"{connectionString}{separator}pooling=false";
            return true;
        }

        try
        {
            var csb = new DbConnectionStringBuilder { ConnectionString = connectionString };
            csb["Pooling"] = "False";
            preparedConnectionString = csb.ConnectionString;
            return true;
        }
        catch (ArgumentException)
        {
            // Keep the original connection string if the provider uses non-standard syntax.
            preparedConnectionString = connectionString;
            return true;
        }
    }

    public static Task<(bool Success, HashSet<string>? AppliedMigrationIds, string? FailureReason)> TryReadAppliedMigrationIdsAsync(
        EFDatabaseProviderKind provider,
        string connectionString,
        string tableName,
        string? schemaName,
        Func<EFDatabaseProviderKind, string, DbConnection?>? connectionFactory,
        CancellationToken cancellationToken) =>
        TryReadAppliedMigrationIdsAsync(
            provider,
            connectionString,
            tableName,
            schemaName,
            connectionFactory,
            DefaultFastPathTimeout,
            cancellationToken);

    internal static async Task<(bool Success, HashSet<string>? AppliedMigrationIds, string? FailureReason)> TryReadAppliedMigrationIdsAsync(
        EFDatabaseProviderKind provider,
        string connectionString,
        string tableName,
        string? schemaName,
        Func<EFDatabaseProviderKind, string, DbConnection?>? connectionFactory,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        if (provider == EFDatabaseProviderKind.Unknown)
        {
            return (false, null, "Could not determine the database provider.");
        }

        if (!TryPrepareFastPathConnectionString(provider, connectionString, out var preparedConnectionString, out var prepareFailureReason))
        {
            return (false, null, prepareFailureReason);
        }

        DbConnection? connection;
        try
        {
            connection = connectionFactory is not null
                ? connectionFactory(provider, preparedConnectionString)
                : TryCreateConnection(provider, preparedConnectionString);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, null, $"Failed to create ADO.NET connection for provider '{provider}': {ex.Message}");
        }

        if (connection is null)
        {
            return (false, null, $"No ADO.NET driver for provider '{provider}' is available in the AppHost.");
        }

        // Bound both OpenAsync and query execution with a linked timeout token so slow network/auth
        // handshakes fall back cleanly instead of stalling startup for the driver's default connect timeout.
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);
        var effectiveToken = timeoutCts.Token;

        try
        {
            await using (connection.ConfigureAwait(false))
            {
                await connection.OpenAsync(effectiveToken).ConfigureAwait(false);

                var command = connection.CreateCommand();
                await using (command.ConfigureAwait(false))
                {
                    command.CommandText = BuildSelectMigrationIdsQuery(provider, tableName, schemaName);
                    command.CommandTimeout = Math.Max(1, (int)Math.Ceiling(timeout.TotalSeconds));

                    var applied = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var reader = await command.ExecuteReaderAsync(effectiveToken).ConfigureAwait(false);
                    await using (reader.ConfigureAwait(false))
                    {
                        while (await reader.ReadAsync(effectiveToken).ConfigureAwait(false))
                        {
                            if (!reader.IsDBNull(0))
                            {
                                var migrationId = reader.GetString(0);
                                if (!string.IsNullOrEmpty(migrationId))
                                {
                                    applied.Add(migrationId);
                                }
                            }
                        }
                    }

                    return (true, applied, null);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return (false, null, $"Timed out after {timeout.TotalSeconds:0.#}s while querying migrations history table '{tableName}'.");
        }
        catch (Exception ex)
        {
            // Missing database, missing __EFMigrationsHistory table (fresh DB), custom column names,
            // or transient connectivity errors all fall back cleanly to dotnet-ef.
            return (false, null, $"Failed to query migrations history table '{tableName}': {ex.Message}");
        }
    }

    internal static DbConnection? TryCreateConnection(EFDatabaseProviderKind provider, string connectionString)
    {
        ReadOnlySpan<(string TypeName, string AssemblyName)> candidates = provider switch
        {
            EFDatabaseProviderKind.SqlServer =>
            [
                ("Microsoft.Data.SqlClient.SqlConnection", "Microsoft.Data.SqlClient"),
                ("System.Data.SqlClient.SqlConnection", "System.Data.SqlClient")
            ],
            EFDatabaseProviderKind.PostgreSql =>
            [
                ("Npgsql.NpgsqlConnection", "Npgsql")
            ],
            EFDatabaseProviderKind.MySql =>
            [
                ("MySqlConnector.MySqlConnection", "MySqlConnector"),
                ("MySql.Data.MySqlClient.MySqlConnection", "MySql.Data")
            ],
            EFDatabaseProviderKind.Sqlite =>
            [
                ("Microsoft.Data.Sqlite.SqliteConnection", "Microsoft.Data.Sqlite"),
                ("System.Data.SQLite.SQLiteConnection", "System.Data.SQLite")
            ],
            EFDatabaseProviderKind.Oracle =>
            [
                ("Oracle.ManagedDataAccess.Client.OracleConnection", "Oracle.ManagedDataAccess")
            ],
            _ => []
        };

        foreach (var (typeName, assemblyName) in candidates)
        {
            var connectionType = ResolveConnectionType(typeName, assemblyName);
            if (connectionType is null || !typeof(DbConnection).IsAssignableFrom(connectionType))
            {
                continue;
            }

            if (connectionType.GetConstructor([typeof(string)]) is not null &&
                Activator.CreateInstance(connectionType, connectionString) is DbConnection connection)
            {
                return connection;
            }

            if (connectionType.GetConstructor(Type.EmptyTypes) is not null &&
                Activator.CreateInstance(connectionType) is DbConnection parameterlessConnection)
            {
                parameterlessConnection.ConnectionString = connectionString;
                return parameterlessConnection;
            }
        }

        return null;
    }

    private static Type? ResolveConnectionType(string typeName, string assemblyName)
    {
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (string.Equals(assembly.GetName().Name, assemblyName, StringComparison.OrdinalIgnoreCase))
            {
                var found = assembly.GetType(typeName, throwOnError: false);
                if (found is not null)
                {
                    return found;
                }
            }
        }

        return Type.GetType($"{typeName}, {assemblyName}", throwOnError: false);
    }
}
