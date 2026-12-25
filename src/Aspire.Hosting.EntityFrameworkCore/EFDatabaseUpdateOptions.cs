// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Data.Common;

namespace Aspire.Hosting.EntityFrameworkCore;

/// <summary>
/// Options for configuring automatic EF Core database updates on AppHost startup.
/// </summary>
/// <remarks>
/// Use with <see cref="EFMigrationResourceBuilderExtensions.RunDatabaseUpdateOnStart(ApplicationModel.IResourceBuilder{EFMigrationResource}, Action{EFDatabaseUpdateOptions})"/>
/// to customize startup database update behavior, such as skipping <c>dotnet-ef</c> when no migrations are pending.
/// </remarks>
/// <example>
/// Skip invoking <c>dotnet-ef</c> on startup when all compiled migrations are already applied:
/// <code lang="csharp">
/// var apiMigrations = api.AddEFMigrations("api-migrations", "MyApp.Data.MyDbContext")
///     .WithReference(db)
///     .WaitFor(db)
///     .RunDatabaseUpdateOnStart(options =>
///     {
///         options.SkipIfNoPendingMigrations = true;
///     });
/// </code>
/// </example>
public sealed class EFDatabaseUpdateOptions
{
    /// <summary>
    /// The default name of the EF Core migrations history table.
    /// </summary>
    public const string DefaultMigrationsHistoryTableName = "__EFMigrationsHistory";

    private bool? _skipIfNoPendingMigrations;
    private string _migrationsHistoryTableName = DefaultMigrationsHistoryTableName;
    private string? _migrationsHistoryTableSchema;

    /// <summary>
    /// Gets or sets a value indicating whether to skip invoking <c>dotnet-ef database update</c>
    /// on startup when the database already has all compiled migrations applied.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Defaults to <see langword="false"/> unless <see cref="HasPendingMigrationsAsync"/> is set.
    /// </para>
    /// <para>
    /// When enabled, Aspire inspects the compiled migrations assembly and queries the migrations history
    /// table before invoking <c>dotnet-ef</c>. If all compiled migrations are already applied, startup
    /// skips <c>dotnet-ef</c> and marks the migration resource as finished. If the check cannot confirm
    /// that the database is up to date (for example, the database or history table does not exist yet,
    /// the migrations assembly cannot be located, or no ADO.NET driver is available in the AppHost),
    /// Aspire falls back to running <c>dotnet-ef database update</c>.
    /// </para>
    /// <para>
    /// The check queries the database resource referenced by the migration resource (or by its startup project
    /// when the migration resource references none), whereas <c>dotnet-ef</c> uses the connection configured by
    /// the design-time <c>DbContext</c>. Do not enable this option if they can differ, for example when an
    /// <c>IDesignTimeDbContextFactory&lt;TContext&gt;</c> supplies its own connection string. Otherwise, pending
    /// migrations can be skipped.
    /// </para>
    /// <para>
    /// Do not enable this option if your application relies on <c>dotnet-ef database update</c> running
    /// on every startup for EF Core <c>UseSeeding</c>/<c>UseAsyncSeeding</c> or pending model change
    /// validation. The manual <b>Update Database</b> dashboard command always invokes <c>dotnet-ef</c>
    /// regardless of this setting.
    /// </para>
    /// </remarks>
    public bool SkipIfNoPendingMigrations
    {
        get => _skipIfNoPendingMigrations ?? (HasPendingMigrationsAsync is not null);
        set => _skipIfNoPendingMigrations = value;
    }

    /// <summary>
    /// Gets or sets the name of the EF Core migrations history table.
    /// Defaults to <c>__EFMigrationsHistory</c>.
    /// </summary>
    /// <exception cref="ArgumentException">Thrown when set to <see langword="null"/>, empty, or whitespace.</exception>
    public string MigrationsHistoryTableName
    {
        get => _migrationsHistoryTableName;
        set
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(value);
            _migrationsHistoryTableName = value;
        }
    }

    /// <summary>
    /// Gets or sets the optional schema name of the EF Core migrations history table.
    /// When <see langword="null"/>, the database's default schema is used.
    /// </summary>
    /// <exception cref="ArgumentException">Thrown when set to an empty or whitespace string.</exception>
    public string? MigrationsHistoryTableSchema
    {
        get => _migrationsHistoryTableSchema;
        set
        {
            if (value is not null)
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(value);
            }

            _migrationsHistoryTableSchema = value;
        }
    }

    /// <summary>
    /// Gets or sets an optional callback to determine whether pending migrations exist before invoking
    /// <c>dotnet-ef database update</c> on startup.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Return <see langword="true"/> to run <c>dotnet-ef database update</c>, or <see langword="false"/>
    /// to skip it and mark the migration resource as finished. When set, this callback replaces the
    /// built-in migrations history table check.
    /// </para>
    /// <para>
    /// Unhandled exceptions thrown by the callback mark the migration resource as <c>FailedToStart</c>
    /// without invoking <c>dotnet-ef</c>. Catch expected errors and return <see langword="true"/> to
    /// fall back to <c>dotnet-ef database update</c>.
    /// </para>
    /// </remarks>
    public Func<EFMigrationCheckContext, CancellationToken, ValueTask<bool>>? HasPendingMigrationsAsync { get; set; }

    /// <summary>
    /// Internal test seam allowing unit tests to supply a fake <see cref="DbConnection"/> without global static state.
    /// </summary>
    internal Func<EFDatabaseProviderKind, string, DbConnection?>? ConnectionFactory { get; set; }

    internal EFDatabaseUpdateOptions Clone() => new()
    {
        _skipIfNoPendingMigrations = _skipIfNoPendingMigrations,
        _migrationsHistoryTableName = _migrationsHistoryTableName,
        _migrationsHistoryTableSchema = _migrationsHistoryTableSchema,
        HasPendingMigrationsAsync = HasPendingMigrationsAsync,
        ConnectionFactory = ConnectionFactory
    };
}
