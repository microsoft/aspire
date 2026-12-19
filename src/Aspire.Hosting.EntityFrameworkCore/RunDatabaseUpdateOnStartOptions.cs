// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Hosting.ApplicationModel;

namespace Aspire.Hosting.EntityFrameworkCore;

/// <summary>
/// Options for configuring automatic EF Core database updates on AppHost startup in polyglot AppHosts.
/// </summary>
[AspireDto]
internal sealed class RunDatabaseUpdateOnStartOptions
{
    /// <summary>
    /// Gets whether to skip invoking <c>dotnet-ef database update</c> on startup when all compiled
    /// migrations are already applied to the database.
    /// </summary>
    public bool SkipIfNoPendingMigrations { get; init; }

    /// <summary>
    /// Gets the custom EF Core migrations history table name, or <see langword="null"/> to use
    /// <c>__EFMigrationsHistory</c>.
    /// </summary>
    public string? MigrationsHistoryTableName { get; init; }

    /// <summary>
    /// Gets the optional schema name of the EF Core migrations history table.
    /// </summary>
    public string? MigrationsHistoryTableSchema { get; init; }
}

/// <summary>
/// Stores the active startup database update options on an <see cref="EFMigrationResource"/>.
/// Replaced with last-wins semantics when <c>RunDatabaseUpdateOnStart</c> is called multiple times.
/// </summary>
internal sealed class EFMigrationStartupUpdateAnnotation(EFDatabaseUpdateOptions options) : IResourceAnnotation
{
    public EFDatabaseUpdateOptions Options { get; } = options;
}
