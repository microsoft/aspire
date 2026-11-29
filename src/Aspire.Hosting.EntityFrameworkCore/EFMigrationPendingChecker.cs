// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Microsoft.Extensions.Logging;

namespace Aspire.Hosting.EntityFrameworkCore;

internal enum EFMigrationPendingStatus
{
    UpToDate,
    Pending,
    Inconclusive
}

internal readonly record struct EFMigrationPendingCheckResult(
    EFMigrationPendingStatus Status,
    int CompiledCount = 0,
    int PendingCount = 0,
    string? Reason = null)
{
    public static EFMigrationPendingCheckResult UpToDate(int compiledCount) =>
        new(EFMigrationPendingStatus.UpToDate, CompiledCount: compiledCount, PendingCount: 0);

    public static EFMigrationPendingCheckResult Pending(int pendingCount, int compiledCount) =>
        new(EFMigrationPendingStatus.Pending, CompiledCount: compiledCount, PendingCount: pendingCount);

    public static EFMigrationPendingCheckResult Inconclusive(string reason) =>
        new(EFMigrationPendingStatus.Inconclusive, Reason: reason);
}

/// <summary>
/// Performs the startup fast-path check comparing compiled EF Core migrations against applied migrations
/// in the target database before invoking <c>dotnet-ef database update</c>.
/// </summary>
internal static class EFMigrationPendingChecker
{
    public static async Task<EFMigrationPendingCheckResult> CheckAsync(
        EFMigrationResource migrationResource,
        EFCoreOperationExecutor executor,
        EFDatabaseUpdateOptions options,
        IServiceProvider serviceProvider,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var (startupProjectPath, targetProjectPath, configuration, framework) = executor.GetResolvedBuildSettings();
        var hasBuildCustomizations = executor.HasParticipatingBuildCustomizations();

        var assemblyPath = EFMigrationAssemblyInspector.ResolveMigrationsAssemblyPath(
            migrationResource,
            startupProjectPath,
            targetProjectPath,
            configuration,
            framework,
            hasBuildCustomizations);

        IReadOnlyList<string>? compiledMigrationIds = null;
        string? assemblyFailureReason;

        if (assemblyPath is not null)
        {
            EFMigrationAssemblyInspector.TryReadCompiledMigrations(
                assemblyPath,
                migrationResource.DbContextTypeName,
                out compiledMigrationIds,
                out assemblyFailureReason);
        }
        else
        {
            assemblyFailureReason = "Could not locate the compiled migrations assembly.";
        }

        // Resolve the target database resource and connection string (best-effort for custom callbacks).
        var connectionStringResource = EFMigrationResourceBuilderExtensions.TryGetSingleConnectionStringResource(migrationResource);
        string? connectionString = null;
        if (connectionStringResource is not null)
        {
            try
            {
                connectionString = await connectionStringResource.GetConnectionStringAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (options.HasPendingMigrationsAsync is null)
                {
                    return EFMigrationPendingCheckResult.Inconclusive($"Failed to resolve connection string from '{connectionStringResource.Name}': {ex.Message}");
                }

                logger.LogDebug(
                    ex,
                    "Failed to resolve connection string from '{DatabaseResourceName}' for pending migration check on '{ResourceName}'. Proceeding with null ConnectionString.",
                    connectionStringResource.Name,
                    migrationResource.Name);
            }
        }

        // When the caller supplies a custom check callback, delegate the decision to it directly.
        if (options.HasPendingMigrationsAsync is not null)
        {
            var checkContext = new EFMigrationCheckContext(
                migrationResource,
                serviceProvider,
                logger,
                connectionString,
                options.MigrationsHistoryTableName,
                options.MigrationsHistoryTableSchema,
                compiledMigrationIds);

            bool hasPending;
            try
            {
                hasPending = await options.HasPendingMigrationsAsync(checkContext, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                // Do not let an internal callback cancellation (such as an HTTP or DB timeout) be
                // misclassified as startup shutdown (NotStarted), which would stall WaitFor dependents.
                throw new InvalidOperationException(
                    $"The pending EF Core migrations check for resource '{migrationResource.Name}' was canceled.",
                    ex);
            }

            return hasPending
                ? EFMigrationPendingCheckResult.Pending(pendingCount: 1, compiledCount: compiledMigrationIds?.Count ?? 0)
                : EFMigrationPendingCheckResult.UpToDate(compiledMigrationIds?.Count ?? 0);
        }

        if (compiledMigrationIds is null || compiledMigrationIds.Count == 0)
        {
            return EFMigrationPendingCheckResult.Inconclusive(assemblyFailureReason ?? "No compiled migrations were found.");
        }

        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return EFMigrationPendingCheckResult.Inconclusive(
                connectionStringResource is null
                    ? "Could not uniquely identify a target database resource via WithReference or WaitFor."
                    : $"Target database resource '{connectionStringResource.Name}' returned an empty connection string.");
        }

        var provider = await EFMigrationHistoryReader.DetectProviderAsync(
            connectionStringResource,
            connectionString,
            cancellationToken).ConfigureAwait(false);

        if (provider == EFDatabaseProviderKind.Unknown)
        {
            return EFMigrationPendingCheckResult.Inconclusive(
                $"Could not determine the database provider for resource '{connectionStringResource?.Name ?? "(unknown)"}'.");
        }

        var (readSuccess, appliedMigrationIds, readFailureReason) = await EFMigrationHistoryReader.TryReadAppliedMigrationIdsAsync(
            provider,
            connectionString,
            options.MigrationsHistoryTableName,
            options.MigrationsHistoryTableSchema,
            options.ConnectionFactory,
            cancellationToken).ConfigureAwait(false);

        if (!readSuccess || appliedMigrationIds is null)
        {
            return EFMigrationPendingCheckResult.Inconclusive(readFailureReason ?? "Could not read applied migrations.");
        }

        var pendingCount = 0;
        foreach (var migrationId in compiledMigrationIds)
        {
            if (!appliedMigrationIds.Contains(migrationId))
            {
                pendingCount++;
            }
        }

        return pendingCount == 0
            ? EFMigrationPendingCheckResult.UpToDate(compiledMigrationIds.Count)
            : EFMigrationPendingCheckResult.Pending(pendingCount, compiledMigrationIds.Count);
    }
}
