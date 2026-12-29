// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Data;
using System.Globalization;
using System.Text;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Model.Otlp;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Utils;
using Dapper;
using Google.Protobuf.Collections;
using Microsoft.Data.Sqlite;
using OpenTelemetry.Proto.Logs.V1;

namespace Aspire.Dashboard.Otlp.Storage;

public sealed partial class SqliteTelemetryRepository
{
    private const int MaxLogBatchSize = 50;
    private const int MaxLogAttributeBatchSize = 200;
    private const int MaxLogAttributeReadBatchSize = 500;

    private async Task<List<OtlpLogEntry>> AddLogsToDatabaseAsync(AddContext context, RepeatedField<ResourceLogs> resourceLogs)
    {
        var addedLogs = new List<OtlpLogEntry>();
        using (await _database.WriteLock.LockAsync().ConfigureAwait(false))
        {
            using var connection = _database.OpenConnection();
            using var transaction = connection.BeginTransaction();
            var pendingLogs = new List<PendingLog>();
            var resourcesWithLogs = new HashSet<CachedResource>();

            foreach (var resourceLogsItem in resourceLogs)
            {
                CachedResource cachedResource;
                OtlpResourceView resourceView;
                long resourceViewId;
                try
                {
                    var resourceKey = resourceLogsItem.Resource.GetResourceKey();
                    cachedResource = GetOrAddCachedResource(connection, transaction, resourceKey);
                    var cachedView = GetOrAddCachedResourceView(connection, transaction, cachedResource, resourceLogsItem.Resource.Attributes);
                    resourceView = cachedView.View;
                    resourceViewId = cachedView.ResourceViewId;
                }
                catch (Exception exception)
                {
                    context.FailureCount += resourceLogsItem.ScopeLogs.Sum(scope => scope.LogRecords.Count);
                    _otlpContext.Logger.LogInformation(exception, "Error adding resource.");
                    continue;
                }
                resourcesWithLogs.Add(cachedResource);

                foreach (var scopeLogs in resourceLogsItem.ScopeLogs)
                {
                    OtlpScope scope;
                    long scopeId;
                    try
                    {
                        var cachedScope = GetOrAddCachedScope(connection, transaction, cachedResource, scopeLogs.Scope, CachedTelemetryType.Logs);
                        scopeId = cachedScope.Scope.ScopeId;
                        scope = cachedScope.Scope.Scope;
                    }
                    catch (Exception exception)
                    {
                        context.FailureCount += scopeLogs.LogRecords.Count;
                        _otlpContext.Logger.LogInformation(exception, "Error adding log scope.");
                        continue;
                    }

                    foreach (var record in scopeLogs.LogRecords)
                    {
                        try
                        {
                            pendingLogs.Add(new PendingLog(
                                cachedResource.ResourceId,
                                resourceViewId,
                                scopeId,
                                record,
                                resourceView,
                                scope,
                                _otlpContext));
                        }
                        catch (Exception exception)
                        {
                            context.FailureCount++;
                            _otlpContext.Logger.LogInformation(exception, "Error adding log entry.");
                        }
                    }
                }
            }

            InsertLogs(connection, transaction, pendingLogs, addedLogs);
            context.SuccessCount += pendingLogs.Count;
            MarkResourcesHaveLogs(connection, transaction, resourcesWithLogs);
            TrimLogsToCapacity(connection, transaction);
            transaction.Commit();
        }

        return addedLogs;
    }

    private static void InsertLogs(
        SqliteConnection connection,
        IDbTransaction transaction,
        List<PendingLog> logs,
        List<OtlpLogEntry> addedLogs)
    {
        var logIds = SqliteBatchInsert.BatchInsertRows(
            connection,
            transaction,
            logs,
            MaxLogBatchSize,
            "telemetry_logs",
            [
                "resource_id", "resource_view_id", "scope_id", "timestamp_ticks", "flags", "severity",
                "severity_name", "severity_number", "message", "span_id", "trace_id", "parent_id", "original_format", "event_name"
            ],
            "log_id",
            static (pendingLog, parameters) =>
            {
                parameters[0].Value = pendingLog.ResourceId;
                parameters[1].Value = pendingLog.ResourceViewId;
                parameters[2].Value = pendingLog.ScopeId;
                parameters[3].Value = pendingLog.TimeStamp.Ticks;
                parameters[4].Value = (long)pendingLog.Flags;
                parameters[5].Value = (int)pendingLog.Severity;
                parameters[6].Value = pendingLog.Severity.ToString();
                parameters[7].Value = pendingLog.SeverityNumber;
                parameters[8].Value = pendingLog.Message;
                parameters[9].Value = pendingLog.SpanId;
                parameters[10].Value = pendingLog.TraceId;
                parameters[11].Value = pendingLog.ParentId;
                parameters[12].Value = pendingLog.OriginalFormat ?? (object)DBNull.Value;
                parameters[13].Value = pendingLog.EventName ?? (object)DBNull.Value;
            });

        InsertLogAttributes(connection, transaction, logs, logIds);
        for (var i = 0; i < logs.Count; i++)
        {
            addedLogs.Add(logs[i].CreateLogEntry(logIds[i]));
        }
    }

    private static void InsertLogAttributes(SqliteConnection connection, IDbTransaction transaction, List<PendingLog> logs, List<long> logIds)
    {
        var attributes = logs
            .SelectMany((pendingLog, logIndex) => pendingLog.Attributes.Select((attribute, ordinal) => (LogId: logIds[logIndex], Ordinal: ordinal, Attribute: attribute)))
            .ToArray();
        SqliteBatchInsert.BatchInsertRows(
            connection,
            transaction,
            attributes,
            MaxLogAttributeBatchSize,
            "telemetry_log_attributes",
            ["log_id", "ordinal", "attribute_key", "attribute_value"],
            static (row, parameters) =>
            {
                parameters[0].Value = row.LogId;
                parameters[1].Value = row.Ordinal;
                parameters[2].Value = row.Attribute.Key;
                parameters[3].Value = row.Attribute.Value;
            });
    }

    private static void MarkResourcesHaveLogs(SqliteConnection connection, IDbTransaction transaction, HashSet<CachedResource> resources)
    {
        var resourcesToUpdate = resources.Where(resource => !resource.Resource.HasLogs).ToArray();
        foreach (var batch in resourcesToUpdate.Chunk(MaxLogAttributeBatchSize))
        {
            connection.Execute(
                "UPDATE telemetry_resources SET has_logs = 1 WHERE resource_id IN @ResourceIds;",
                new { ResourceIds = batch.Select(resource => resource.ResourceId).ToArray() },
                transaction);
        }
        foreach (var resource in resourcesToUpdate)
        {
            resource.Resource.HasLogs = true;
        }
    }

    private void TrimLogsToCapacity(SqliteConnection connection, IDbTransaction transaction)
    {
        connection.Execute("""
            DELETE FROM telemetry_logs
            WHERE log_id IN (
                SELECT log_id
                FROM telemetry_logs
                ORDER BY timestamp_ticks, log_id
                LIMIT MAX((SELECT COUNT(*) FROM telemetry_logs) - @MaxLogCount, 0)
            );
            """, new { _otlpContext.Options.MaxLogCount }, transaction);
    }

    private PagedResult<OtlpLogEntry> GetLogsFromDatabase(GetLogsContext context, CancellationToken cancellationToken)
    {
        using var connection = _database.OpenConnection();
        using var interrupt = connection.RegisterInterrupt(cancellationToken);
        // Read the selected logs and their attributes from one snapshot so trimming
        // cannot remove attributes after the page has been selected.
        using var transaction = connection.BeginTransaction(deferred: true);
        var query = BuildLogQuery(context);
        query.Parameters.Add("StartIndex", context.StartIndex);
        query.Parameters.Add("Count", context.Count);
        query.Parameters.Add("LatestItemCount", Math.Max(context.LatestItemCount ?? int.MaxValue, 0));
        var pageRecords = connection.Query<PageLogRecord>(
            $"""
            WITH
            filtered_logs AS (
                SELECT
                    l.*,
                    r.resource_name,
                    r.instance_id,
                    r.uninstrumented_peer,
                    r.has_logs,
                    r.has_traces,
                    r.has_metrics,
                    s.scope_name,
                    s.scope_version
                {query.FromAndWhere}
            ),
            log_aggregate AS (
                SELECT COUNT(*) AS TotalItemCount
                FROM filtered_logs
            ),
            paged_logs AS (
                SELECT *
                FROM filtered_logs
                ORDER BY timestamp_ticks, log_id DESC
                LIMIT @Count OFFSET @StartIndex + MAX((SELECT TotalItemCount FROM log_aggregate) - @LatestItemCount, 0)
            )
            SELECT
                a.TotalItemCount,
                pl.log_id AS LogId,
                pl.resource_id AS ResourceId,
                pl.resource_view_id AS ResourceViewId,
                pl.scope_id AS ScopeId,
                pl.timestamp_ticks AS TimestampTicks,
                pl.flags AS Flags,
                pl.severity AS Severity,
                pl.severity_number AS SeverityNumber,
                pl.message AS Message,
                pl.span_id AS SpanId,
                pl.trace_id AS TraceId,
                pl.parent_id AS ParentId,
                pl.original_format AS OriginalFormat,
                pl.event_name AS EventName,
                pl.resource_name AS ResourceName,
                pl.instance_id AS InstanceId,
                pl.uninstrumented_peer AS UninstrumentedPeer,
                pl.has_logs AS HasLogs,
                pl.has_traces AS HasTraces,
                pl.has_metrics AS HasMetrics,
                pl.scope_name AS ScopeName,
                pl.scope_version AS ScopeVersion
            FROM log_aggregate a
            LEFT JOIN paged_logs pl ON 1 = 1
            ORDER BY pl.timestamp_ticks, pl.log_id DESC;
            """,
            query.Parameters, transaction).AsList();

        var totalCount = checked((int)pageRecords[0].TotalItemCount);
        var records = pageRecords
            .Where(item => item.LogId is not null)
            .ToList();

        return new PagedResult<OtlpLogEntry>
        {
            TotalItemCount = totalCount,
            Items = MaterializeLogs(connection, records, transaction),
            IsFull = totalCount >= _otlpContext.Options.MaxLogCount
        };
    }

    private PagedResult<LogSummary> GetLogSummariesFromDatabase(GetLogsContext context, CancellationToken cancellationToken)
    {
        using var connection = _database.OpenConnection();
        using var interrupt = connection.RegisterInterrupt(cancellationToken);
        var query = BuildLogQuery(context);
        query.Parameters.Add("StartIndex", Math.Max(context.StartIndex, 0));
        query.Parameters.Add("Count", Math.Max(context.Count, 0));
        query.Parameters.Add("LatestItemCount", Math.Max(context.LatestItemCount ?? int.MaxValue, 0));
        query.Parameters.Add("MaxLogCount", _otlpContext.Options.MaxLogCount);

        // Return the aggregate and page display data together. CROSS JOIN keeps SQLite from
        // reordering the attribute lookup to scan the entire attribute index instead of probing by page log ID.
        // https://sqlite.org/lang_select.html#special_handling_of_cross_join
        var records = connection.Query<LogSummaryRecord>($"""
            WITH
            filtered_logs AS (
                SELECT
                    l.*,
                    r.resource_name,
                    r.instance_id,
                    r.uninstrumented_peer,
                    s.scope_name
                {query.FromAndWhere}
            ),
            log_aggregate AS (
                SELECT COUNT(*) AS TotalItemCount
                FROM filtered_logs
            ),
            paged_logs AS (
                SELECT *
                FROM filtered_logs
                ORDER BY timestamp_ticks, log_id DESC
                LIMIT @Count OFFSET @StartIndex + MAX((SELECT TotalItemCount FROM log_aggregate) - @LatestItemCount, 0)
            ),
            log_attribute_summaries AS (
                SELECT
                    a.log_id,
                    MAX(CASE WHEN a.attribute_key = 'exception.stacktrace' THEN a.attribute_value END) AS exception_stacktrace,
                    MAX(CASE WHEN a.attribute_key = 'exception.message' THEN a.attribute_value END) AS exception_message,
                    MAX(CASE WHEN a.attribute_key = 'exception.type' THEN a.attribute_value END) AS exception_type,
                    MAX(CASE WHEN a.attribute_key = 'gen_ai.system' THEN 1 ELSE 0 END) AS has_gen_ai_system,
                    MAX(CASE WHEN a.attribute_key = 'gen_ai.system' AND LENGTH(a.attribute_value) > 0 THEN 1 ELSE 0 END) AS has_non_empty_gen_ai_system,
                    MAX(CASE WHEN a.attribute_key = 'gen_ai.provider.name' AND LENGTH(a.attribute_value) > 0 THEN 1 ELSE 0 END) AS has_non_empty_gen_ai_provider
                FROM paged_logs pl
                CROSS JOIN telemetry_log_attributes a ON a.log_id = pl.log_id
                WHERE a.attribute_key IN (
                    'exception.stacktrace',
                    'exception.message',
                    'exception.type',
                    'gen_ai.system',
                    'gen_ai.provider.name')
                GROUP BY a.log_id
            )
            SELECT
                a.TotalItemCount,
                (SELECT COUNT(*) FROM telemetry_logs) >= @MaxLogCount AS IsFull,
                pl.log_id AS InternalId,
                pl.timestamp_ticks AS TimestampTicks,
                pl.severity AS Severity,
                pl.message AS Message,
                pl.span_id AS SpanId,
                pl.trace_id AS TraceId,
                pl.scope_name AS ScopeName,
                pl.event_name AS EventName,
                pl.resource_id AS ResourceId,
                pl.resource_name AS ResourceName,
                pl.instance_id AS InstanceId,
                pl.uninstrumented_peer AS UninstrumentedPeer,
                CASE
                    WHEN LENGTH(las.exception_stacktrace) > 0 THEN las.exception_stacktrace
                    WHEN LENGTH(las.exception_message) > 0 AND LENGTH(las.exception_type) > 0 THEN las.exception_type || ': ' || las.exception_message
                    WHEN LENGTH(las.exception_message) > 0 THEN las.exception_message
                END AS ExceptionText,
                                COALESCE(
                                        CASE WHEN las.has_gen_ai_system = 1
                                                THEN las.has_non_empty_gen_ai_system
                                                ELSE las.has_non_empty_gen_ai_provider
                                        END,
                                        0) = 1 OR
                                CASE WHEN EXISTS (
                                        SELECT 1
                                        FROM telemetry_span_attributes sa
                                        WHERE sa.trace_id = pl.trace_id
                                            AND sa.span_id = pl.span_id
                                            AND sa.attribute_key = 'gen_ai.system'
                                ) THEN EXISTS (
                                        SELECT 1
                                        FROM telemetry_span_attributes sa
                                        WHERE sa.trace_id = pl.trace_id
                                            AND sa.span_id = pl.span_id
                                            AND sa.attribute_key = 'gen_ai.system'
                                            AND LENGTH(sa.attribute_value) > 0
                                ) ELSE EXISTS (
                                        SELECT 1
                                        FROM telemetry_span_attributes sa
                                        WHERE sa.trace_id = pl.trace_id
                                            AND sa.span_id = pl.span_id
                                            AND sa.attribute_key = 'gen_ai.provider.name'
                                            AND LENGTH(sa.attribute_value) > 0
                                ) END AS HasGenAI
            FROM log_aggregate a
            LEFT JOIN paged_logs pl ON 1 = 1
            LEFT JOIN log_attribute_summaries las ON las.log_id = pl.log_id
            ORDER BY pl.timestamp_ticks, pl.log_id DESC;
            """, query.Parameters).AsList();

        var firstRecord = records[0];
        var items = new List<LogSummary>(records.Count);
        foreach (var record in records)
        {
            // A resource can be deleted after the rows are read, invalidating its cached metadata.
            if (record.InternalId is not { } internalId || GetCachedResource(record.ResourceId!.Value) is not { } resource)
            {
                continue;
            }

            items.Add(new LogSummary
            {
                InternalId = internalId,
                TimeStamp = new DateTime(record.TimestampTicks!.Value, DateTimeKind.Utc),
                Severity = (LogLevel)record.Severity!.Value,
                Message = record.Message!,
                SpanId = record.SpanId!,
                TraceId = record.TraceId!,
                ScopeName = record.ScopeName!,
                EventName = record.EventName,
                Resource = resource,
                ExceptionText = record.ExceptionText,
                HasGenAI = record.HasGenAI!.Value
            });
        }

        return new PagedResult<LogSummary>
        {
            Items = items,
            TotalItemCount = firstRecord.TotalItemCount,
            IsFull = firstRecord.IsFull
        };
    }

    private int? GetLogIndexFromDatabase(GetLogsContext context, long logId, CancellationToken cancellationToken)
    {
        using var connection = _database.OpenConnection();
        using var interrupt = connection.RegisterInterrupt(cancellationToken);
        var query = BuildLogQuery(context);
        query.Parameters.Add("LogId", logId);
        query.Parameters.Add("LatestItemCount", Math.Max(context.LatestItemCount ?? int.MaxValue, 0));

        // The comparison and offset must match the ordering and paging in GetLogSummariesFromDatabase:
        // ORDER BY timestamp_ticks, log_id DESC. Logs with the same timestamp are ordered newest ID first.
        var index = connection.QuerySingleOrDefault<long?>($"""
            WITH
            filtered_logs AS (
                SELECT l.log_id, l.timestamp_ticks
                {query.FromAndWhere}
            ),
            target_log AS (
                SELECT log_id, timestamp_ticks
                FROM filtered_logs
                WHERE log_id = @LogId
            )
            SELECT
                (
                    SELECT COUNT(*)
                    FROM filtered_logs f
                    WHERE f.timestamp_ticks < t.timestamp_ticks
                        OR (f.timestamp_ticks = t.timestamp_ticks AND f.log_id > t.log_id)
                ) - MAX((SELECT COUNT(*) FROM filtered_logs) - @LatestItemCount, 0)
            FROM target_log t;
            """, query.Parameters);

        return index >= 0 ? checked((int)index.Value) : null;
    }

    private OverviewLogs GetOverviewLogsFromDatabase(List<ResourceKey> resourceKeys, int recentCount, bool errorsOnly, CancellationToken cancellationToken) =>
        MaterializeOverviewLogs(ReadOverviewLogRows(resourceKeys, recentCount, errorsOnly, cancellationToken));

    internal List<OverviewLogRecord> ReadOverviewLogRows(List<ResourceKey> resourceKeys, int recentCount, bool errorsOnly, CancellationToken cancellationToken)
    {
        using var connection = _database.OpenConnection();
        using var interrupt = connection.RegisterInterrupt(cancellationToken);
        var parameters = new DynamicParameters();
        var resourcePredicate = BuildLogResourcePredicate(resourceKeys);
        const string from = "FROM telemetry_logs l";
        parameters.Add("Warning", (int)LogLevel.Warning);
        parameters.Add("Error", (int)LogLevel.Error);
        parameters.Add("Critical", (int)LogLevel.Critical);
        parameters.Add("RecentCount", recentCount);
        // Unspecified OTLP severities map to LogLevel.None, which sorts above Critical.
        var severityPredicate = errorsOnly
            ? "l.severity BETWEEN @Error AND @Critical"
            : "(SELECT WarningCount + ErrorCount FROM log_counts) = 0 OR l.severity BETWEEN @Warning AND @Critical";

        // Keep the aggregate and the preview in one statement so new or trimmed entries can't move the page.
        // The preview only needs the message and severity; don't join attributes or materialize structured logs.
        return connection.Query<OverviewLogRecord>($"""
            WITH log_counts AS (
                SELECT COUNT(*) AS TotalCount,
                    COUNT(*) FILTER (WHERE l.severity = @Warning) AS WarningCount,
                    COUNT(*) FILTER (WHERE l.severity BETWEEN @Error AND @Critical) AS ErrorCount
                {from}
                {(resourcePredicate is null ? "" : $"WHERE {resourcePredicate}")}
            ),
            recent_logs AS (
                SELECT l.log_id, l.timestamp_ticks, l.severity, l.message, l.resource_id
                {from}
                WHERE {(resourcePredicate is null ? "" : $"{resourcePredicate} AND ")}({severityPredicate})
                ORDER BY l.timestamp_ticks DESC, l.log_id
                LIMIT @RecentCount
            )
            SELECT c.TotalCount, c.WarningCount, c.ErrorCount,
                p.log_id AS InternalId, p.timestamp_ticks AS TimestampTicks, p.severity, p.message, p.resource_id AS ResourceId
            FROM log_counts c
            LEFT JOIN recent_logs p ON 1 = 1
            ORDER BY p.timestamp_ticks DESC, p.log_id;
            """, parameters).AsList();
    }

    internal OverviewLogs MaterializeOverviewLogs(List<OverviewLogRecord> rows)
    {
        var counts = rows[0];
        var recent = new List<OverviewLog>(rows.Count);
        foreach (var row in rows)
        {
            // A resource can be deleted after the rows are buffered, invalidating its cached metadata.
            if (row.InternalId is { } id && row.ResourceId is { } resourceId && GetCachedResource(resourceId) is { } resource)
            {
                recent.Add(new OverviewLog(id, new DateTime(row.TimestampTicks!.Value, DateTimeKind.Utc),
                    (LogLevel)row.Severity!.Value, row.Message!, resource));
            }
        }

        return new OverviewLogs(counts.TotalCount, counts.WarningCount, counts.ErrorCount, recent);
    }

    private OtlpLogEntry? GetLogFromDatabase(long logId)
    {
        using var connection = _database.OpenConnection();
        // Read the log and its attributes from one snapshot so trimming cannot
        // remove the attributes between queries.
        using var transaction = connection.BeginTransaction(deferred: true);
        var records = connection.Query<PageLogRecord>("""
            SELECT
                l.log_id AS LogId,
                l.resource_id AS ResourceId,
                l.resource_view_id AS ResourceViewId,
                l.scope_id AS ScopeId,
                l.timestamp_ticks AS TimestampTicks,
                l.flags AS Flags,
                l.severity AS Severity,
                l.severity_number AS SeverityNumber,
                l.message AS Message,
                l.span_id AS SpanId,
                l.trace_id AS TraceId,
                l.parent_id AS ParentId,
                l.original_format AS OriginalFormat,
                l.event_name AS EventName,
                r.resource_name AS ResourceName,
                r.instance_id AS InstanceId,
                r.uninstrumented_peer AS UninstrumentedPeer,
                r.has_logs AS HasLogs,
                r.has_traces AS HasTraces,
                r.has_metrics AS HasMetrics,
                s.scope_name AS ScopeName,
                s.scope_version AS ScopeVersion
            FROM telemetry_logs l
            JOIN telemetry_resources r ON r.resource_id = l.resource_id
            JOIN telemetry_scopes s ON s.scope_id = l.scope_id
            WHERE l.log_id = @LogId;
            """, new { LogId = logId }, transaction).AsList();
        // MaterializeLogs skips the row if its resource was deleted after the row was read.
        return records.Count == 0 ? null : MaterializeLogs(connection, records, transaction).FirstOrDefault();
    }

    private List<string> GetLogPropertyKeysFromDatabase(ResourceKey? resourceKey, CancellationToken cancellationToken)
    {
        using var connection = _database.OpenConnection();
        using var interrupt = connection.RegisterInterrupt(cancellationToken);
        var sql = new StringBuilder("""
            SELECT DISTINCT a.attribute_key
            FROM telemetry_log_attributes a
            JOIN telemetry_logs l ON l.log_id = a.log_id
            JOIN telemetry_resources r ON r.resource_id = l.resource_id
            """);
        var parameters = new DynamicParameters();
        if (resourceKey is not null)
        {
            sql.Append(" WHERE r.resource_name = @ResourceName COLLATE NOCASE");
            parameters.Add("ResourceName", resourceKey.Value.Name);
            if (resourceKey.Value.InstanceId is not null)
            {
                sql.Append(" AND r.instance_id = @InstanceId COLLATE NOCASE");
                parameters.Add("InstanceId", resourceKey.Value.InstanceId);
            }
        }
        sql.Append(" ORDER BY a.attribute_key;");
        var propertyKeys = connection.Query<string>(sql.ToString(), parameters);
        return propertyKeys.AsList();
    }

    private Dictionary<string, int> GetLogsFieldValuesFromDatabase(string attributeName, CancellationToken cancellationToken)
    {
        if (attributeName == KnownStructuredLogFields.TimestampField)
        {
            return new Dictionary<string, int>(StringComparers.OtlpAttribute);
        }

        using var connection = _database.OpenConnection();
        using var interrupt = connection.RegisterInterrupt(cancellationToken);
        var parameters = new DynamicParameters();
        var expression = GetLogFieldExpression(attributeName, parameters, "FieldValue", coalesceMissing: false);
        var values = connection.Query<FieldValueRecord>($"""
            WITH field_values AS (
                SELECT {expression} AS FieldValue
                FROM telemetry_logs l
                JOIN telemetry_resources r ON r.resource_id = l.resource_id
                JOIN telemetry_scopes s ON s.scope_id = l.scope_id
            )
            SELECT FieldValue, COUNT(*) AS ValueCount
            FROM field_values
            WHERE FieldValue IS NOT NULL
            GROUP BY FieldValue;
            """, parameters);
        return values.ToDictionary(record => record.FieldValue!, record => record.ValueCount, StringComparers.OtlpAttribute);
    }

    private Dictionary<LogLevel, int> GetLogLevelCountsFromDatabase(GetLogsContext context, CancellationToken cancellationToken)
    {
        using var connection = _database.OpenConnection();
        using var interrupt = connection.RegisterInterrupt(cancellationToken);
        var query = BuildLogQuery(context);
        return connection.Query<LogLevelCountRecord>(
            $"SELECT l.severity AS Severity, COUNT(*) AS ValueCount {query.FromAndWhere} GROUP BY l.severity;",
            query.Parameters).ToDictionary(record => (LogLevel)record.Severity, record => record.ValueCount);
    }

    private LogQuery BuildLogQuery(GetLogsContext context)
    {
        var parameters = new DynamicParameters();
        var predicates = new List<string>();
        if (context.LogIds is { Count: > 0 })
        {
            parameters.Add("LogIds", context.LogIds);
            predicates.Add("l.log_id IN @LogIds");
        }
        if (BuildLogResourcePredicate(context.ResourceKeys) is { } resourcePredicate)
        {
            predicates.Add(resourcePredicate);
        }

        var filterIndex = 0;
        foreach (var filter in context.Filters.Where(filter => filter.Enabled))
        {
            if (filter is not FieldTelemetryFilter fieldFilter)
            {
                throw new NotSupportedException($"Unsupported log filter type '{filter.GetType().Name}'.");
            }
            predicates.Add(BuildLogFilterPredicate(fieldFilter, parameters, filterIndex++));
        }

        if (context.TextFragments is { Length: > 0 })
        {
            for (var i = 0; i < context.TextFragments.Length; i++)
            {
                var parameterName = $"TextFragment{i}";
                parameters.Add(parameterName, CreateContainsLikePattern(context.TextFragments[i]));
                predicates.Add($$"""
                    (
                        l.message LIKE @{{parameterName}} ESCAPE '!'
                        OR s.scope_name LIKE @{{parameterName}} ESCAPE '!'
                        OR l.trace_id LIKE @{{parameterName}} ESCAPE '!'
                        OR l.span_id LIKE @{{parameterName}} ESCAPE '!'
                        OR l.severity_name LIKE @{{parameterName}} ESCAPE '!'
                        OR r.resource_name LIKE @{{parameterName}} ESCAPE '!'
                        OR COALESCE(l.event_name, '') LIKE @{{parameterName}} ESCAPE '!'
                        OR EXISTS (
                            SELECT 1
                            FROM telemetry_log_attributes text_attribute
                            WHERE text_attribute.log_id = l.log_id
                              AND (
                                  text_attribute.attribute_key LIKE @{{parameterName}} ESCAPE '!'
                                  OR text_attribute.attribute_value LIKE @{{parameterName}} ESCAPE '!'
                              )
                        )
                    )
                    """);
            }
        }

        var where = predicates.Count == 0 ? string.Empty : $" WHERE {string.Join(" AND ", predicates)}";
        return new LogQuery($"""
            FROM telemetry_logs l
            JOIN telemetry_resources r ON r.resource_id = l.resource_id
            JOIN telemetry_scopes s ON s.scope_id = l.scope_id
            {where}
            """, parameters);
    }

    private string? BuildLogResourcePredicate(IReadOnlyList<ResourceKey> resourceKeys) =>
        GetResourceIdSqlList(resourceKeys) is { } resourceIds ? $"l.resource_id IN {resourceIds}" : null;

    private HashSet<long> GetMatchingLogIdsFromDatabase(GetLogsContext context)
    {
        using var connection = _database.OpenConnection();
        var query = BuildLogQuery(context);
        return connection.Query<long>($"SELECT l.log_id {query.FromAndWhere};", query.Parameters).ToHashSet();
    }

    private static string BuildLogFilterPredicate(FieldTelemetryFilter filter, DynamicParameters parameters, int index)
    {
        var parameterName = $"FilterValue{index}";
        if (filter.Field == nameof(OtlpLogEntry.Severity))
        {
            if (!Enum.TryParse<LogLevel>(filter.Value, ignoreCase: true, out var severity))
            {
                return "1 = 1";
            }
            parameters.Add(parameterName, (int)severity);
            var predicate = BuildNumericPredicate("l.severity", filter.Condition, parameterName);
            // Unspecified severities are stored as None, which sorts above every actual log level.
            if (severity is >= LogLevel.Trace and <= LogLevel.Critical &&
                filter.Condition is FilterCondition.GreaterThan or FilterCondition.GreaterThanOrEqual)
            {
                return $"({predicate} AND l.severity <= {(int)LogLevel.Critical})";
            }

            return predicate;
        }

        if (filter.Field == nameof(OtlpLogEntry.TimeStamp))
        {
            var timestamp = DateTime.Parse(filter.Value, CultureInfo.InvariantCulture);
            parameters.Add(parameterName, timestamp.Ticks);
            return BuildNumericPredicate("l.timestamp_ticks", filter.Condition, parameterName);
        }

        if (filter.Field == KnownStructuredLogFields.TimestampField)
        {
            return BuildTimestampFilterPredicate("l.timestamp_ticks", filter.Condition, filter.Value, parameters, parameterName);
        }

        var expression = GetLogFieldExpression(filter.Field, parameters, $"AttributeName{index}");
        parameters.Add(
            parameterName,
            filter.Condition is FilterCondition.Contains or FilterCondition.NotContains
                ? CreateContainsLikePattern(filter.Value)
                : filter.Value);
        return BuildStringPredicate(expression, filter.Condition, parameterName);
    }

    private static string GetLogFieldExpression(string field, DynamicParameters parameters, string attributeParameterName, bool coalesceMissing = true)
    {
        return field switch
        {
            nameof(OtlpLogEntry.Message) or KnownStructuredLogFields.MessageField => "l.message",
            KnownStructuredLogFields.TraceIdField => "l.trace_id",
            KnownStructuredLogFields.SpanIdField => "l.span_id",
            KnownStructuredLogFields.OriginalFormatField => coalesceMissing ? "COALESCE(l.original_format, '')" : "l.original_format",
            KnownStructuredLogFields.CategoryField => "s.scope_name",
            KnownStructuredLogFields.EventNameField => coalesceMissing ? "COALESCE(l.event_name, '')" : "l.event_name",
            KnownStructuredLogFields.LevelField => "l.severity_name",
            KnownStructuredLogFields.TimestampField => $"CAST(l.timestamp_ticks / {TimeSpan.TicksPerMillisecond} AS TEXT)",
            KnownResourceFields.ServiceNameField => "r.resource_name",
            _ => GetAttributeExpression(field, parameters, attributeParameterName, coalesceMissing)
        };

        static string GetAttributeExpression(string field, DynamicParameters parameters, string parameterName, bool coalesceMissing)
        {
            parameters.Add(parameterName, field);
            var expression = $"""
                (
                    SELECT attribute.attribute_value
                    FROM telemetry_log_attributes attribute
                    WHERE attribute.log_id = l.log_id
                      AND attribute.attribute_key = @{parameterName}
                    LIMIT 1
                )
                """;
            return coalesceMissing ? $"COALESCE({expression}, '')" : expression;
        }
    }

    private static string BuildStringPredicate(string expression, FilterCondition condition, string parameterName)
    {
        return condition switch
        {
            FilterCondition.Equals => $"{expression} = @{parameterName} COLLATE NOCASE",
            FilterCondition.Contains => $"{expression} LIKE @{parameterName} ESCAPE '!'",
            FilterCondition.GreaterThan or FilterCondition.LessThan or FilterCondition.GreaterThanOrEqual or FilterCondition.LessThanOrEqual => "0 = 1",
            FilterCondition.NotEqual => $"{expression} <> @{parameterName} COLLATE NOCASE",
            FilterCondition.NotContains => $"{expression} NOT LIKE @{parameterName} ESCAPE '!'",
            _ => throw new ArgumentOutOfRangeException(nameof(condition), condition, null)
        };
    }

    private static string BuildTimestampFilterPredicate(string column, FilterCondition condition, string value, DynamicParameters parameters, string parameterName)
    {
        if (!TelemetryFilterValues.TryParseTimestamp(value, out var timestamp))
        {
            return "0 = 1";
        }

        var milliseconds = timestamp.Ticks / TimeSpan.TicksPerMillisecond;
        // Move the millisecond truncation to the bound so range comparisons can seek the tick index.
        // A strict lower bound or an inclusive upper bound moves to the start of the next millisecond.
        if (condition is FilterCondition.GreaterThan or FilterCondition.LessThanOrEqual)
        {
            milliseconds++;
            condition = condition == FilterCondition.GreaterThan ? FilterCondition.GreaterThanOrEqual : FilterCondition.LessThan;
        }

        if (condition is FilterCondition.GreaterThanOrEqual or FilterCondition.LessThan)
        {
            parameters.Add(parameterName, milliseconds * TimeSpan.TicksPerMillisecond);
            return BuildNumericPredicate(column, condition, parameterName);
        }

        parameters.Add(parameterName, milliseconds);
        return BuildNumericPredicate($"{column} / {TimeSpan.TicksPerMillisecond}", condition, parameterName);
    }

    private static string BuildNumericPredicate(string expression, FilterCondition condition, string parameterName)
    {
        var operation = condition switch
        {
            FilterCondition.Equals => "=",
            FilterCondition.GreaterThan => ">",
            FilterCondition.LessThan => "<",
            FilterCondition.GreaterThanOrEqual => ">=",
            FilterCondition.LessThanOrEqual => "<=",
            FilterCondition.NotEqual => "<>",
            FilterCondition.Contains or FilterCondition.NotContains => null,
            _ => throw new ArgumentOutOfRangeException(nameof(condition), condition, null)
        };
        return operation is null ? "0 = 1" : $"{expression} {operation} @{parameterName}";
    }

    private List<OtlpLogEntry> MaterializeLogs(SqliteConnection connection, List<PageLogRecord> records, SqliteTransaction transaction)
    {
        if (records.Count == 0)
        {
            return [];
        }

        var logIds = records.Select(record => record.LogId!.Value).Distinct().ToArray();
        var attributeRecords = new List<OwnedAttributeRecord>();
        foreach (var logIdBatch in logIds.Chunk(MaxLogAttributeReadBatchSize))
        {
            attributeRecords.AddRange(connection.Query<OwnedAttributeRecord>("""
                SELECT log_id AS OwnerId, attribute_key AS AttributeKey, attribute_value AS AttributeValue
                FROM telemetry_log_attributes
                WHERE log_id IN @Ids
                ORDER BY log_id, ordinal;
                """, new { Ids = logIdBatch }, transaction));
        }
        var logAttributes = attributeRecords.ToLookup(record => record.OwnerId);
        var results = new List<OtlpLogEntry>(records.Count);
        foreach (var record in records)
        {
            // A resource can be deleted after the rows are read, invalidating its cached metadata.
            if (GetCachedTelemetryMetadata(record.ResourceId!.Value, record.ResourceViewId!.Value, record.ScopeId!.Value, CachedTelemetryType.Logs) is not (_, var view, var scope))
            {
                continue;
            }

            results.Add(new OtlpLogEntry(
                record.LogId!.Value,
                new DateTime(record.TimestampTicks!.Value, DateTimeKind.Utc),
                checked((uint)record.Flags!.Value),
                (LogLevel)record.Severity!.Value,
                record.SeverityNumber!.Value,
                record.Message!,
                record.SpanId!,
                record.TraceId!,
                record.ParentId!,
                record.OriginalFormat,
                view,
                scope,
                ToPairs(logAttributes[record.LogId.Value]),
                record.EventName));
        }

        return results;

        static KeyValuePair<string, string>[] ToPairs(IEnumerable<OwnedAttributeRecord> attributes)
        {
            return attributes.Select(attribute => KeyValuePair.Create(attribute.AttributeKey, attribute.AttributeValue)).ToArray();
        }
    }

    private async Task ClearSelectedLogsFromDatabaseAsync(Dictionary<string, HashSet<AspireDataType>> selectedResources)
    {
        EnsureWritable();
        using var connection = _database.OpenConnection();
        var resources = connection.Query<TelemetryResourceRecord>("""
            SELECT resource_name AS ResourceName, instance_id AS InstanceId
            FROM telemetry_resources;
            """);
        foreach (var resource in resources)
        {
            var key = new ResourceKey(resource.ResourceName, resource.InstanceId);
            if (!selectedResources.TryGetValue(key.GetCompositeName(), out var dataTypes))
            {
                continue;
            }

            if (dataTypes.Contains(AspireDataType.Resource))
            {
                await DeleteTelemetryResourceFromDatabaseAsync(key).ConfigureAwait(false);
            }
            else if (dataTypes.Contains(AspireDataType.StructuredLogs))
            {
                await ClearStructuredLogsFromDatabaseAsync(key).ConfigureAwait(false);
            }
        }
    }

    private async Task ClearStructuredLogsFromDatabaseAsync(ResourceKey? resourceKey)
    {
        using (await _database.WriteLock.LockAsync().ConfigureAwait(false))
        {
            using var connection = _database.OpenConnection();
            using var transaction = connection.BeginTransaction();
            var parameters = new DynamicParameters();
            var where = string.Empty;
            if (resourceKey is not null)
            {
                where = " WHERE resource_name = @ResourceName COLLATE NOCASE";
                parameters.Add("ResourceName", resourceKey.Value.Name);
                if (resourceKey.Value.InstanceId is not null)
                {
                    where += " AND instance_id = @InstanceId COLLATE NOCASE";
                    parameters.Add("InstanceId", resourceKey.Value.InstanceId);
                }
            }

            connection.Execute($"""
                DELETE FROM telemetry_logs
                WHERE resource_id IN (SELECT resource_id FROM telemetry_resources{where});

                UPDATE telemetry_resources
                SET has_logs = EXISTS (SELECT 1 FROM telemetry_logs WHERE telemetry_logs.resource_id = telemetry_resources.resource_id);
                """, parameters, transaction);
            DeleteOrphanedScopes(connection, transaction);
            transaction.Commit();
            ClearMetadataCache();
        }
    }

    private sealed record LogQuery(string FromAndWhere, DynamicParameters Parameters);

    private sealed class PendingLog : OtlpLogEntryData
    {
        public PendingLog(
            long resourceId,
            long resourceViewId,
            long scopeId,
            OpenTelemetry.Proto.Logs.V1.LogRecord record,
            OtlpResourceView resourceView,
            OtlpScope scope,
            OtlpContext context) : base(record, resourceView, scope, context)
        {
            ResourceId = resourceId;
            ResourceViewId = resourceViewId;
            ScopeId = scopeId;
        }

        public long ResourceId { get; }
        public long ResourceViewId { get; }
        public long ScopeId { get; }
    }

    internal class AttributeRecord
    {
        public required string AttributeKey { get; init; }
        public required string AttributeValue { get; init; }
    }

    internal sealed class OwnedAttributeRecord : AttributeRecord
    {
        public required long OwnerId { get; init; }
    }

    internal sealed class PageLogRecord
    {
        public long TotalItemCount { get; init; }
        public long? LogId { get; init; }
        public long? ResourceId { get; init; }
        public long? ResourceViewId { get; init; }
        public long? ScopeId { get; init; }
        public long? TimestampTicks { get; init; }
        public long? Flags { get; init; }
        public int? Severity { get; init; }
        public int? SeverityNumber { get; init; }
        public string? Message { get; init; }
        public string? SpanId { get; init; }
        public string? TraceId { get; init; }
        public string? ParentId { get; init; }
        public string? OriginalFormat { get; init; }
        public string? EventName { get; init; }
        public string? ResourceName { get; init; }
        public string? InstanceId { get; init; }
        public bool? UninstrumentedPeer { get; init; }
        public bool? HasLogs { get; init; }
        public bool? HasTraces { get; init; }
        public bool? HasMetrics { get; init; }
        public string? ScopeName { get; init; }
        public string? ScopeVersion { get; init; }
    }

    internal sealed class OverviewLogRecord
    {
        public required int TotalCount { get; init; }
        public required int WarningCount { get; init; }
        public required int ErrorCount { get; init; }
        public long? InternalId { get; init; }
        public long? TimestampTicks { get; init; }
        public int? Severity { get; init; }
        public string? Message { get; init; }
        public long? ResourceId { get; init; }
    }

    internal sealed class LogSummaryRecord
    {
        public required int TotalItemCount { get; init; }
        public required bool IsFull { get; init; }
        public long? InternalId { get; init; }
        public long? TimestampTicks { get; init; }
        public int? Severity { get; init; }
        public string? Message { get; init; }
        public string? SpanId { get; init; }
        public string? TraceId { get; init; }
        public string? ScopeName { get; init; }
        public string? EventName { get; init; }
        public long? ResourceId { get; init; }
        public string? ResourceName { get; init; }
        public string? InstanceId { get; init; }
        public bool? UninstrumentedPeer { get; init; }
        public string? ExceptionText { get; init; }
        public bool? HasGenAI { get; init; }
    }

    internal sealed class FieldValueRecord
    {
        public string? FieldValue { get; init; }
        public required int ValueCount { get; init; }
    }

    internal sealed class LogLevelCountRecord
    {
        public required int Severity { get; init; }
        public required int ValueCount { get; init; }
    }

}
