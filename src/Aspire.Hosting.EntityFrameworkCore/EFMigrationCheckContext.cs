// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Microsoft.Extensions.Logging;

namespace Aspire.Hosting.EntityFrameworkCore;

/// <summary>
/// Provides context for checking whether an EF Core migration resource has pending migrations on startup.
/// </summary>
public sealed class EFMigrationCheckContext
{
    internal EFMigrationCheckContext(
        EFMigrationResource resource,
        IServiceProvider services,
        ILogger logger,
        string? connectionString,
        string migrationsHistoryTableName,
        string? migrationsHistoryTableSchema,
        IReadOnlyList<string>? compiledMigrationIds)
    {
        Resource = resource;
        Services = services;
        Logger = logger;
        ConnectionString = connectionString;
        MigrationsHistoryTableName = migrationsHistoryTableName;
        MigrationsHistoryTableSchema = migrationsHistoryTableSchema;
        CompiledMigrationIds = compiledMigrationIds;
    }

    /// <summary>
    /// Gets the EF migration resource being checked.
    /// </summary>
    public EFMigrationResource Resource { get; }

    /// <summary>
    /// Gets the application service provider.
    /// </summary>
    public IServiceProvider Services { get; }

    /// <summary>
    /// Gets the logger for the migration resource.
    /// </summary>
    public ILogger Logger { get; }

    /// <summary>
    /// Gets the resolved connection string for the target database resource, or <see langword="null"/>
    /// if a single target database resource could not be resolved.
    /// </summary>
    public string? ConnectionString { get; }

    /// <summary>
    /// Gets the configured EF Core migrations history table name.
    /// </summary>
    public string MigrationsHistoryTableName { get; }

    /// <summary>
    /// Gets the configured EF Core migrations history table schema, or <see langword="null"/> if none was specified.
    /// </summary>
    public string? MigrationsHistoryTableSchema { get; }

    /// <summary>
    /// Gets the migration IDs discovered from the compiled migrations assembly for the configured DbContext,
    /// or <see langword="null"/> if the compiled migrations could not be determined.
    /// </summary>
    public IReadOnlyList<string>? CompiledMigrationIds { get; }
}
