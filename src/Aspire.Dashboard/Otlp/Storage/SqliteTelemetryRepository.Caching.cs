// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Data;
using System.Globalization;
using System.Text;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Utils;
using Dapper;
using Google.Protobuf.Collections;
using Microsoft.Data.Sqlite;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Metrics.V1;

namespace Aspire.Dashboard.Otlp.Storage;

public sealed partial class SqliteTelemetryRepository
{
    private const int MaxInstrumentBatchSize = 100;
    private const int MaxMetadataAttributeBatchSize = 200;

    private readonly object _cacheLock = new();
    private readonly Dictionary<ResourceKey, CachedResource> _cachedResourcesByKey = [];
    private readonly Dictionary<long, CachedResource> _cachedResourcesById = [];
    private readonly Dictionary<string, CachedScope> _cachedScopesByName = new(StringComparer.Ordinal);
    private readonly Dictionary<long, CachedScope> _cachedScopesById = [];
    private bool _cachePopulated;

    private CachedResource GetOrAddCachedResource(
        SqliteConnection connection,
        IDbTransaction transaction,
        ResourceKey resourceKey,
        bool uninstrumentedPeer = false)
    {
        lock (_cacheLock)
        {
            CachedResource cachedResource;
            if (_cachedResourcesByKey.TryGetValue(resourceKey, out var existingResource))
            {
                cachedResource = existingResource;
                if (cachedResource.Resource.UninstrumentedPeer && !uninstrumentedPeer)
                {
                    connection.Execute(
                        "UPDATE telemetry_resources SET uninstrumented_peer = 0 WHERE resource_id = @ResourceId;",
                        new { cachedResource.ResourceId },
                        transaction);
                }
                cachedResource.Resource.SetUninstrumentedPeer(uninstrumentedPeer);
            }
            else
            {
                var record = connection.QuerySingleOrDefault<CachedResourceRecord>("""
                    SELECT
                        resource_id AS ResourceId,
                        resource_name AS ResourceName,
                        instance_id AS InstanceId,
                        uninstrumented_peer AS UninstrumentedPeer,
                        has_logs AS HasLogs,
                        has_traces AS HasTraces,
                        has_metrics AS HasMetrics
                    FROM telemetry_resources
                    WHERE resource_name = @ResourceName
                      AND instance_id IS @InstanceId;
                    """, new { ResourceName = resourceKey.Name, resourceKey.InstanceId }, transaction);
                if (record is not null)
                {
                    cachedResource = GetOrAddCachedResource(record);
                    // Instruments and spans stored for this resource refer to its stored views. Load them, because this
                    // path runs before EnsureCachePopulated after a restart.
                    LoadCachedResourceViews(connection, transaction, cachedResource);
                    if (cachedResource.Resource.UninstrumentedPeer && !uninstrumentedPeer)
                    {
                        connection.Execute(
                            "UPDATE telemetry_resources SET uninstrumented_peer = 0 WHERE resource_id = @ResourceId;",
                            new { cachedResource.ResourceId },
                            transaction);
                    }
                    cachedResource.Resource.SetUninstrumentedPeer(uninstrumentedPeer);
                }
                else
                {
                    var resourceCount = connection.QuerySingle<int>("SELECT COUNT(*) FROM telemetry_resources;", transaction: transaction);
                    if (resourceCount >= _otlpContext.Options.MaxResourceCount)
                    {
                        throw new InvalidOperationException($"Resource limit of {_otlpContext.Options.MaxResourceCount} reached. Resource '{resourceKey}' will not be added.");
                    }

                    var resourceId = connection.QuerySingle<long>("""
                        INSERT INTO telemetry_resources (resource_name, instance_id)
                        VALUES (@ResourceName, @InstanceId)
                        RETURNING resource_id;
                        """, new { ResourceName = resourceKey.Name, resourceKey.InstanceId }, transaction);
                    cachedResource = CreateCachedResource(resourceId, resourceKey, uninstrumentedPeer);
                }
            }

            GetOrAddCachedResourceView(connection, transaction, cachedResource, []);
            return cachedResource;
        }
    }

    private CachedResourceView GetOrAddCachedResourceView(
        SqliteConnection connection,
        IDbTransaction transaction,
        CachedResource resource,
        RepeatedField<KeyValue> attributes)
    {
        var incomingView = new OtlpResourceView(resource.Resource, attributes);
        lock (_cacheLock)
        {
            if (resource.ViewsByProperties.TryGetValue(incomingView.Properties, out var cachedView))
            {
                return cachedView;
            }

            var parameters = new DynamicParameters();
            parameters.Add("ResourceId", resource.ResourceId);
            parameters.Add("PropertyCount", incomingView.Properties.Length);
            var sql = new StringBuilder("""
                SELECT v.resource_view_id
                FROM telemetry_resource_views v
                WHERE v.resource_id = @ResourceId
                  AND (SELECT COUNT(*) FROM telemetry_resource_view_attributes a WHERE a.resource_view_id = v.resource_view_id) = @PropertyCount
                """);
            for (var index = 0; index < incomingView.Properties.Length; index++)
            {
                parameters.Add($"PropertyKey{index}", incomingView.Properties[index].Key);
                parameters.Add($"PropertyValue{index}", incomingView.Properties[index].Value);
                sql.Append(CultureInfo.InvariantCulture, $"""

                      AND EXISTS (
                          SELECT 1
                          FROM telemetry_resource_view_attributes a
                          WHERE a.resource_view_id = v.resource_view_id
                            AND a.ordinal = {index}
                            AND a.attribute_key = @PropertyKey{index}
                            AND a.attribute_value = @PropertyValue{index}
                      )
                    """);
            }
            sql.Append(" LIMIT 1;");

            var resourceViewId = connection.QuerySingleOrDefault<long?>(sql.ToString(), parameters, transaction);
            if (resourceViewId is null)
            {
                var resourceViewCount = connection.QuerySingle<int>(
                    "SELECT COUNT(*) FROM telemetry_resource_views WHERE resource_id = @ResourceId;",
                    new { resource.ResourceId },
                    transaction);
                if (resourceViewCount >= TelemetryRepositoryLimits.MaxResourceViewCount)
                {
                    throw new InvalidOperationException($"Resource view limit of {TelemetryRepositoryLimits.MaxResourceViewCount} reached.");
                }

                resourceViewId = connection.QuerySingle<long>("""
                    INSERT INTO telemetry_resource_views (resource_id)
                    VALUES (@ResourceId)
                    RETURNING resource_view_id;
                    """, new { resource.ResourceId }, transaction);
                var properties = incomingView.Properties
                    .Select((property, ordinal) => (Ordinal: ordinal, property.Key, property.Value))
                    .ToArray();
                SqliteBatchInsert.BatchInsertRows(
                    connection,
                    transaction,
                    properties,
                    MaxMetadataAttributeBatchSize,
                    "telemetry_resource_view_attributes",
                    ["resource_view_id", "ordinal", "attribute_key", "attribute_value"],
                    (property, parameters) =>
                    {
                        parameters[0].Value = resourceViewId.Value;
                        parameters[1].Value = property.Ordinal;
                        parameters[2].Value = property.Key;
                        parameters[3].Value = property.Value;
                    });
            }

            return AddCachedResourceView(resource, resourceViewId.Value, incomingView.Properties);
        }
    }

    private CachedResourceScope GetOrAddCachedScope(
        SqliteConnection connection,
        IDbTransaction transaction,
        CachedResource resource,
        InstrumentationScope? instrumentationScope,
        CachedTelemetryType telemetryType)
    {
        var incomingScope = instrumentationScope is null
            ? OtlpScope.Empty
            : new OtlpScope(
                instrumentationScope.Name,
                instrumentationScope.Version,
                instrumentationScope.Attributes.ToKeyValuePairs(_otlpContext));
        lock (_cacheLock)
        {
            if (resource.Scopes.TryGetValue(incomingScope.Name, out var resourceScope))
            {
                resourceScope.TelemetryTypes |= telemetryType;
                return resourceScope;
            }

            if (!_cachedScopesByName.TryGetValue(incomingScope.Name, out var cachedScope))
            {
                var existingRecords = connection.Query<CachedScopeRecord>("""
                    SELECT
                        s.scope_id AS ScopeId,
                        s.scope_name AS ScopeName,
                        s.scope_version AS ScopeVersion,
                        a.attribute_key AS AttributeKey,
                        a.attribute_value AS AttributeValue
                    FROM telemetry_scopes s
                    LEFT JOIN telemetry_scope_attributes a ON a.scope_id = s.scope_id
                    WHERE s.scope_name = @ScopeName
                    ORDER BY a.ordinal;
                    """, new { ScopeName = incomingScope.Name }, transaction);
                if (existingRecords.FirstOrDefault() is { } existing)
                {
                    var attributes = existingRecords
                        .Where(record => record.AttributeKey is not null)
                        .Select(record => KeyValuePair.Create(record.AttributeKey!, record.AttributeValue!))
                        .ToArray();
                    cachedScope = GetOrAddCachedScope(existing.ScopeId, existing.ScopeName, existing.ScopeVersion, attributes);
                }
                else
                {
                    var scopeCount = connection.QuerySingle<int>("SELECT COUNT(*) FROM telemetry_scopes;", transaction: transaction);
                    if (scopeCount >= TelemetryRepositoryLimits.MaxScopeCount)
                    {
                        throw new InvalidOperationException($"Scope limit of {TelemetryRepositoryLimits.MaxScopeCount} reached. Scope '{incomingScope.Name}' will not be added.");
                    }

                    var scopeId = connection.QuerySingle<long>("""
                        INSERT INTO telemetry_scopes (scope_name, scope_version)
                        VALUES (@ScopeName, @ScopeVersion)
                        RETURNING scope_id;
                        """, new { ScopeName = incomingScope.Name, ScopeVersion = incomingScope.Version }, transaction);
                    var attributes = incomingScope.Attributes
                        .Select((attribute, ordinal) => (Ordinal: ordinal, attribute.Key, attribute.Value))
                        .ToArray();
                    SqliteBatchInsert.BatchInsertRows(
                        connection,
                        transaction,
                        attributes,
                        MaxMetadataAttributeBatchSize,
                        "telemetry_scope_attributes",
                        ["scope_id", "ordinal", "attribute_key", "attribute_value"],
                        (attribute, parameters) =>
                        {
                            parameters[0].Value = scopeId;
                            parameters[1].Value = attribute.Ordinal;
                            parameters[2].Value = attribute.Key;
                            parameters[3].Value = attribute.Value;
                        });
                    cachedScope = GetOrAddCachedScope(scopeId, incomingScope.Name, incomingScope.Version, incomingScope.Attributes);
                }
            }

            return AddCachedScope(resource, cachedScope, telemetryType);
        }
    }

    private CachedInstrument GetOrAddCachedInstrument(
        SqliteConnection connection,
        IDbTransaction transaction,
        CachedResource resource,
        CachedResourceView resourceView,
        CachedResourceScope resourceScope,
        Metric metric)
    {
        if (string.IsNullOrEmpty(metric.Name))
        {
            throw new InvalidOperationException("Instrument name is required.");
        }

        lock (_cacheLock)
        {
            if (resourceScope.Instruments.TryGetValue(metric.Name, out var instrument))
            {
                return instrument;
            }

            EnsureCachedInstrumentsLoaded(connection, transaction, resource, resourceScope);
            if (resourceScope.Instruments.TryGetValue(metric.Name, out instrument))
            {
                return instrument;
            }

            var instrumentCount = resource.InstrumentCount ??= connection.QuerySingle<int>(
                    "SELECT COUNT(*) FROM telemetry_metric_instruments WHERE resource_id = @ResourceId;",
                    new { resource.ResourceId },
                    transaction);
            if (instrumentCount >= TelemetryRepositoryLimits.MaxInstrumentCount)
            {
                throw new InvalidOperationException($"Instrument limit of {TelemetryRepositoryLimits.MaxInstrumentCount} reached. Instrument '{metric.Name}' will not be added.");
            }

            var instrumentId = connection.QuerySingle<long>("""
                INSERT INTO telemetry_metric_instruments (
                    resource_id, resource_view_id, scope_id, instrument_name, description, unit, instrument_type,
                    aggregation_temporality, is_monotonic)
                VALUES (
                    @ResourceId, @ResourceViewId, @ScopeId, @InstrumentName, @Description, @Unit, @InstrumentType,
                    @AggregationTemporality, @IsMonotonic)
                RETURNING instrument_id;
                """, new
            {
                resource.ResourceId,
                resourceView.ResourceViewId,
                ScopeId = resourceScope.Scope.ScopeId,
                InstrumentName = metric.Name,
                metric.Description,
                metric.Unit,
                InstrumentType = (int)MapMetricType(metric.DataCase),
                AggregationTemporality = (int)MapAggregationTemporality(metric),
                IsMonotonic = metric.DataCase == Metric.DataOneofCase.Sum && metric.Sum.IsMonotonic
            }, transaction);
            var record = new CachedInstrumentRecord
            {
                InstrumentId = instrumentId,
                ResourceId = resource.ResourceId,
                ResourceViewId = resourceView.ResourceViewId,
                ScopeId = resourceScope.Scope.ScopeId,
                InstrumentName = metric.Name,
                Description = metric.Description,
                Unit = metric.Unit,
                InstrumentType = (int)MapMetricType(metric.DataCase),
                AggregationTemporality = (int)MapAggregationTemporality(metric),
                IsMonotonic = metric.DataCase == Metric.DataOneofCase.Sum && metric.Sum.IsMonotonic
            };
            resource.InstrumentCount++;
            _metricIngestionState.LoadedDimensionInstruments.Add(instrumentId);
            _metricIngestionState.DimensionCounts[instrumentId] = 0;
            _metricIngestionState.KnownAttributeValues[instrumentId] = new KnownAttributeValuesState();
            return AddCachedInstrument(resource, resourceScope, record);
        }
    }

    private void EnsureCachedInstruments(
        SqliteConnection connection,
        IDbTransaction transaction,
        CachedResource resource,
        CachedResourceView resourceView,
        CachedResourceScope resourceScope,
        IEnumerable<Metric> metrics)
    {
        lock (_cacheLock)
        {
            EnsureCachedInstrumentsLoaded(connection, transaction, resource, resourceScope);

            var pendingMetrics = metrics
                .Where(metric => !string.IsNullOrEmpty(metric.Name) && metric.DataCase is
                    Metric.DataOneofCase.Gauge or Metric.DataOneofCase.Sum or Metric.DataOneofCase.Histogram)
                .DistinctBy(metric => metric.Name, StringComparer.Ordinal)
                .Where(metric => !resourceScope.Instruments.ContainsKey(metric.Name))
                .ToList();
            if (pendingMetrics.Count == 0)
            {
                return;
            }

            var instrumentCount = resource.InstrumentCount ??= connection.QuerySingle<int>(
                "SELECT COUNT(*) FROM telemetry_metric_instruments WHERE resource_id = @ResourceId;",
                new { resource.ResourceId },
                transaction);
            var availableCount = Math.Max(0, TelemetryRepositoryLimits.MaxInstrumentCount - instrumentCount);
            foreach (var batch in pendingMetrics.Take(availableCount).Chunk(MaxInstrumentBatchSize))
            {
                var sql = new StringBuilder("""
                    INSERT INTO telemetry_metric_instruments (
                        resource_id, resource_view_id, scope_id, instrument_name, description, unit, instrument_type,
                        aggregation_temporality, is_monotonic)
                    VALUES
                    """);
                var parameters = new DynamicParameters();
                parameters.Add("ResourceId", resource.ResourceId);
                parameters.Add("ResourceViewId", resourceView.ResourceViewId);
                parameters.Add("ScopeId", resourceScope.Scope.ScopeId);
                for (var index = 0; index < batch.Length; index++)
                {
                    if (index > 0)
                    {
                        sql.AppendLine(",");
                    }
                    sql.Append(CultureInfo.InvariantCulture, $"    (@ResourceId, @ResourceViewId, @ScopeId, @InstrumentName{index}, @Description{index}, @Unit{index}, @InstrumentType{index}, @AggregationTemporality{index}, @IsMonotonic{index})");
                    parameters.Add($"InstrumentName{index}", batch[index].Name);
                    parameters.Add($"Description{index}", batch[index].Description);
                    parameters.Add($"Unit{index}", batch[index].Unit);
                    parameters.Add($"InstrumentType{index}", (int)MapMetricType(batch[index].DataCase));
                    parameters.Add($"AggregationTemporality{index}", (int)MapAggregationTemporality(batch[index]));
                    parameters.Add($"IsMonotonic{index}", batch[index].DataCase == Metric.DataOneofCase.Sum && batch[index].Sum.IsMonotonic);
                }
                sql.Append("""

                    RETURNING instrument_id AS InstrumentId, instrument_name AS InstrumentName;
                    """);

                var metricsByName = batch.ToDictionary(metric => metric.Name, StringComparer.Ordinal);
                var insertedRecords = connection.Query<InsertedInstrumentRecord>(sql.ToString(), parameters, transaction).AsList();

                foreach (var insertedRecord in insertedRecords)
                {
                    var metric = metricsByName[insertedRecord.InstrumentName];
                    AddCachedInstrument(resource, resourceScope, new CachedInstrumentRecord
                    {
                        InstrumentId = insertedRecord.InstrumentId,
                        ResourceId = resource.ResourceId,
                        ResourceViewId = resourceView.ResourceViewId,
                        ScopeId = resourceScope.Scope.ScopeId,
                        InstrumentName = metric.Name,
                        Description = metric.Description,
                        Unit = metric.Unit,
                        InstrumentType = (int)MapMetricType(metric.DataCase),
                        AggregationTemporality = (int)MapAggregationTemporality(metric),
                        IsMonotonic = metric.DataCase == Metric.DataOneofCase.Sum && metric.Sum.IsMonotonic
                    });
                    _metricIngestionState.LoadedDimensionInstruments.Add(insertedRecord.InstrumentId);
                    _metricIngestionState.DimensionCounts[insertedRecord.InstrumentId] = 0;
                    _metricIngestionState.KnownAttributeValues[insertedRecord.InstrumentId] = new KnownAttributeValuesState();
                }
                resource.InstrumentCount += insertedRecords.Count;
            }
        }
    }

    private static void EnsureCachedInstrumentsLoaded(
        SqliteConnection connection,
        IDbTransaction transaction,
        CachedResource resource,
        CachedResourceScope resourceScope)
    {
        if (resourceScope.InstrumentsLoaded)
        {
            return;
        }

        var records = connection.Query<CachedInstrumentRecord>("""
            SELECT instrument_id AS InstrumentId,
                resource_id AS ResourceId,
                resource_view_id AS ResourceViewId,
                scope_id AS ScopeId,
                instrument_name AS InstrumentName,
                description AS Description,
                unit AS Unit,
                instrument_type AS InstrumentType,
                aggregation_temporality AS AggregationTemporality,
                is_monotonic AS IsMonotonic
            FROM telemetry_metric_instruments
            WHERE resource_id = @ResourceId AND scope_id = @ScopeId;
            """, new
        {
            resource.ResourceId,
            ScopeId = resourceScope.Scope.ScopeId
        }, transaction);
        foreach (var loadedRecord in records)
        {
            AddCachedInstrument(resource, resourceScope, loadedRecord);
        }
        resourceScope.InstrumentsLoaded = true;
    }

    private void ClearIngestionCaches()
    {
        ClearMetadataCache();
        _metricIngestionState.Clear();
    }

    private void EnsureCachePopulated()
    {
        lock (_cacheLock)
        {
            if (_cachePopulated)
            {
                return;
            }
        }

        // Writers update the database and metadata caches as one operation. Wait for any active write to
        // finish so the cache is populated from committed data instead of a partially updated state.
        using (_database.WriteLock.Lock())
        {
            lock (_cacheLock)
            {
                if (_cachePopulated)
                {
                    return;
                }

                using var connection = _database.OpenConnection();
                var resources = connection.Query<CachedResourceRecord>("""
                    SELECT
                        resource_id AS ResourceId,
                        resource_name AS ResourceName,
                        instance_id AS InstanceId,
                        uninstrumented_peer AS UninstrumentedPeer,
                        has_logs AS HasLogs,
                        has_traces AS HasTraces,
                        has_metrics AS HasMetrics
                    FROM telemetry_resources;
                    """).AsList();
                var resourceViews = connection.Query<CachedResourceViewRecord>("""
                    SELECT
                        v.resource_view_id AS ResourceViewId,
                        v.resource_id AS ResourceId,
                        a.attribute_key AS AttributeKey,
                        a.attribute_value AS AttributeValue
                    FROM telemetry_resource_views v
                    LEFT JOIN telemetry_resource_view_attributes a ON a.resource_view_id = v.resource_view_id
                    ORDER BY v.resource_view_id, a.ordinal;
                    """).AsList();
                var scopeUsages = connection.Query<CachedScopeUsageRecord>("""
                    SELECT DISTINCT
                        u.resource_id AS ResourceId,
                        u.scope_id AS ScopeId,
                        u.telemetry_type AS TelemetryType,
                        s.scope_name AS ScopeName,
                        s.scope_version AS ScopeVersion
                    FROM (
                        SELECT resource_id, scope_id, 1 AS telemetry_type FROM telemetry_logs
                        UNION ALL
                        SELECT resource_id, scope_id, 2 AS telemetry_type FROM telemetry_spans
                        UNION ALL
                        SELECT resource_id, scope_id, 4 AS telemetry_type FROM telemetry_metric_instruments
                    ) u
                    JOIN telemetry_scopes s ON s.scope_id = u.scope_id;
                    """).AsList();
                var scopeAttributes = connection.Query<CachedScopeAttributeRecord>("""
                    SELECT
                        scope_id AS ScopeId,
                        attribute_key AS AttributeKey,
                        attribute_value AS AttributeValue
                    FROM telemetry_scope_attributes
                    ORDER BY scope_id, ordinal;
                    """).ToLookup(record => record.ScopeId);
                var instruments = connection.Query<CachedInstrumentRecord>("""
                    SELECT
                        instrument_id AS InstrumentId,
                        resource_id AS ResourceId,
                        resource_view_id AS ResourceViewId,
                        scope_id AS ScopeId,
                        instrument_name AS InstrumentName,
                        description AS Description,
                        unit AS Unit,
                        instrument_type AS InstrumentType,
                        aggregation_temporality AS AggregationTemporality,
                        is_monotonic AS IsMonotonic
                    FROM telemetry_metric_instruments
                    ORDER BY instrument_id;
                    """).AsList();

                foreach (var record in resources)
                {
                    GetOrAddCachedResource(record);
                }

                foreach (var group in resourceViews.GroupBy(record => (record.ResourceId, record.ResourceViewId)))
                {
                    if (_cachedResourcesById.TryGetValue(group.Key.ResourceId, out var resource))
                    {
                        var properties = group
                            .Where(record => record.AttributeKey is not null)
                            .Select(record => KeyValuePair.Create(record.AttributeKey!, record.AttributeValue!))
                            .ToArray();
                        AddCachedResourceView(resource, group.Key.ResourceViewId, properties);
                    }
                }

                foreach (var record in scopeUsages)
                {
                    if (_cachedResourcesById.TryGetValue(record.ResourceId, out var resource))
                    {
                        var scope = GetOrAddCachedScope(
                            record.ScopeId,
                            record.ScopeName,
                            record.ScopeVersion,
                            scopeAttributes[record.ScopeId]
                                .Select(attribute => KeyValuePair.Create(attribute.AttributeKey, attribute.AttributeValue))
                                .ToArray());
                        AddCachedScope(resource, scope, (CachedTelemetryType)record.TelemetryType);
                    }
                }

                foreach (var record in instruments)
                {
                    if (_cachedResourcesById.TryGetValue(record.ResourceId, out var resource) &&
                        _cachedScopesById.TryGetValue(record.ScopeId, out var scope))
                    {
                        var resourceScope = AddCachedScope(resource, scope, CachedTelemetryType.Metrics);
                        AddCachedInstrument(resource, resourceScope, record);
                    }
                }

                foreach (var resource in _cachedResourcesById.Values)
                {
                    resource.InstrumentCount = resource.Scopes.Values.Sum(scope => scope.Instruments.Count);
                    foreach (var resourceScope in resource.Scopes.Values.Where(scope => scope.TelemetryTypes.HasFlag(CachedTelemetryType.Metrics)))
                    {
                        resourceScope.InstrumentsLoaded = true;
                    }
                }

                _cachePopulated = true;
            }
        }
    }

    private CachedResource GetOrAddCachedResource(CachedResourceRecord record)
    {
        var key = new ResourceKey(record.ResourceName, record.InstanceId);
        if (!_cachedResourcesByKey.TryGetValue(key, out var cachedResource))
        {
            cachedResource = CreateCachedResource(record.ResourceId, key, record.UninstrumentedPeer);
        }

        cachedResource.Resource.SetUninstrumentedPeer(record.UninstrumentedPeer);
        cachedResource.Resource.HasLogs = record.HasLogs;
        cachedResource.Resource.HasTraces = record.HasTraces;
        cachedResource.Resource.HasMetrics = record.HasMetrics;
        return cachedResource;
    }

    private CachedResource CreateCachedResource(long resourceId, ResourceKey key, bool uninstrumentedPeer)
    {
        var resource = new OtlpResource(key.Name, key.InstanceId, uninstrumentedPeer, _otlpContext);
        var cachedResource = new CachedResource(resourceId, resource);
        _cachedResourcesByKey.Add(key, cachedResource);
        _cachedResourcesById.Add(resourceId, cachedResource);
        return cachedResource;
    }

    private static void LoadCachedResourceViews(SqliteConnection connection, IDbTransaction transaction, CachedResource resource)
    {
        var records = connection.Query<CachedResourceViewRecord>("""
            SELECT
                v.resource_view_id AS ResourceViewId,
                v.resource_id AS ResourceId,
                a.attribute_key AS AttributeKey,
                a.attribute_value AS AttributeValue
            FROM telemetry_resource_views v
            LEFT JOIN telemetry_resource_view_attributes a ON a.resource_view_id = v.resource_view_id
            WHERE v.resource_id = @ResourceId
            ORDER BY v.resource_view_id, a.ordinal;
            """, new { resource.ResourceId }, transaction);

        foreach (var group in records.GroupBy(record => record.ResourceViewId))
        {
            var properties = group
                .Where(record => record.AttributeKey is not null)
                .Select(record => KeyValuePair.Create(record.AttributeKey!, record.AttributeValue!))
                .ToArray();
            AddCachedResourceView(resource, group.Key, properties);
        }
    }

    private static CachedResourceView AddCachedResourceView(CachedResource resource, long resourceViewId, KeyValuePair<string, string>[] properties)
    {
        if (resource.ViewsById.TryGetValue(resourceViewId, out var cachedView))
        {
            return cachedView;
        }

        var view = resource.Resource.GetViewFromProperties(properties);
        cachedView = new CachedResourceView(resourceViewId, view);
        resource.ViewsById.Add(resourceViewId, cachedView);
        resource.ViewsByProperties[view.Properties] = cachedView;
        return cachedView;
    }

    private CachedScope GetOrAddCachedScope(long scopeId, string scopeName, string scopeVersion, KeyValuePair<string, string>[] attributes)
    {
        if (_cachedScopesById.TryGetValue(scopeId, out var cachedScope))
        {
            return cachedScope;
        }

        var scope = CreateScope(scopeName, scopeVersion, attributes);
        cachedScope = new CachedScope(scopeId, scope);
        _cachedScopesById.Add(scopeId, cachedScope);
        _cachedScopesByName[scope.Name] = cachedScope;
        return cachedScope;
    }

    private static CachedResourceScope AddCachedScope(CachedResource resource, CachedScope scope, CachedTelemetryType telemetryType)
    {
        if (!resource.Scopes.TryGetValue(scope.Scope.Name, out var resourceScope))
        {
            resourceScope = new CachedResourceScope(scope);
            resource.Scopes.Add(scope.Scope.Name, resourceScope);
        }
        resourceScope.TelemetryTypes |= telemetryType;
        return resourceScope;
    }

    private static CachedInstrument AddCachedInstrument(CachedResource resource, CachedResourceScope resourceScope, CachedInstrumentRecord record)
    {
        if (!resourceScope.Instruments.TryGetValue(record.InstrumentName, out var instrument))
        {
            instrument = new CachedInstrument(
                record.InstrumentId,
                new OtlpInstrumentSummary
                {
                    Name = record.InstrumentName,
                    Description = record.Description,
                    Unit = record.Unit,
                    Type = (OtlpInstrumentType)record.InstrumentType,
                    AggregationTemporality = (OtlpAggregationTemporality)record.AggregationTemporality,
                    IsMonotonic = record.IsMonotonic,
                    Parent = resourceScope.Scope.Scope,
                    ResourceView = resource.ViewsById[record.ResourceViewId].View
                });
            resourceScope.Instruments.Add(record.InstrumentName, instrument);
        }
        return instrument;
    }

    private List<OtlpInstrumentSummary> GetCachedInstrumentSummaries(ResourceKey key)
    {
        return ReadCache(() => GetCachedResources(key)
            .SelectMany(resource => resource.Scopes.Values)
            .SelectMany(scope => scope.Instruments.Values)
            .Select(instrument => instrument.Summary)
            .DistinctBy(summary => summary.GetKey())
            .ToList());
    }

    private List<CachedInstrument> GetCachedInstruments(ResourceKey resourceKey, string meterName, string instrumentName)
    {
        return ReadCache(() => GetCachedResources(resourceKey)
            .SelectMany(resource => resource.Scopes.Values)
            .Where(scope => string.Equals(scope.Scope.Scope.Name, meterName, StringComparison.Ordinal))
            .SelectMany(scope => scope.Instruments.Values)
            .Where(instrument => string.Equals(instrument.Summary.Name, instrumentName, StringComparison.Ordinal))
            .ToList());
    }

    /// <summary>
    /// Gets the cached metadata for a telemetry row. Returns <see langword="null"/> when the resource, view or scope no
    /// longer exists, e.g. the row was read before its resource was deleted. Callers should skip the row.
    /// </summary>
    private (OtlpResource Resource, OtlpResourceView View, OtlpScope Scope)? GetCachedTelemetryMetadata(
        long resourceId,
        long resourceViewId,
        long scopeId,
        CachedTelemetryType telemetryType)
    {
        return ReadCache<(OtlpResource, OtlpResourceView, OtlpScope)?>(() =>
        {
            if (!_cachedResourcesById.TryGetValue(resourceId, out var resource) ||
                !resource.ViewsById.TryGetValue(resourceViewId, out var view) ||
                !_cachedScopesById.TryGetValue(scopeId, out var scope))
            {
                return null;
            }

            AddCachedScope(resource, scope, telemetryType);
            return (resource.Resource, view.View, scope.Scope);
        });
    }

    private OtlpResource? GetCachedResource(long resourceId)
    {
        return ReadCache(() => _cachedResourcesById.TryGetValue(resourceId, out var resource) ? resource.Resource : null);
    }

    /// <summary>
    /// Runs <paramref name="read"/> while holding <see cref="_cacheLock"/>, with the cache populated.
    /// </summary>
    private T ReadCache<T>(Func<T> read)
    {
        while (true)
        {
            EnsureCachePopulated();
            lock (_cacheLock)
            {
                // A writer can clear the cache between EnsureCachePopulated returning and this lock being acquired,
                // e.g. after clearing another resource's telemetry. Reading the empty cache would make resources that
                // still have telemetry look missing, so populate it again.
                // EnsureCachePopulated can't be called while holding _cacheLock: populating takes the database write
                // lock and then _cacheLock, the same order writers use, so waiting on the write lock here could deadlock
                // with a writer waiting on _cacheLock. Release _cacheLock and retry instead.
                if (_cachePopulated)
                {
                    return read();
                }
            }
        }
    }

    private IEnumerable<CachedResource> GetCachedResources(ResourceKey key)
    {
        return key.InstanceId is null
            ? _cachedResourcesByKey.Values.Where(resource => string.Equals(resource.Resource.ResourceName, key.Name, StringComparisons.ResourceName))
            : _cachedResourcesByKey.TryGetValue(key, out var resource) ? [resource] : [];
    }

    /// <summary>
    /// Formats the database IDs of the resources matching <paramref name="resourceKeys"/> as a SQL list, e.g. <c>(3,7,12)</c>.
    /// Returns <see langword="null"/> when there are no keys, which means the query isn't filtered by resource.
    /// </summary>
    /// <remarks>
    /// Resource filters can contain one key per telemetry source (up to <see cref="Configuration.TelemetryLimitOptions.MaxResourceCount"/>).
    /// A predicate per key exceeds SQLite's expression depth limit at around 1,000 keys, and binding each value as a parameter
    /// is capped by SQLite's bound parameter limit. The IDs are integers read from the cache, so writing them into the SQL
    /// is safe and has neither limit.
    /// IDs are resolved for each query rather than once per request: a resource row can be deleted and recreated with a new ID
    /// while a watch request is open, and a key without an instance ID must also match instances that arrive later.
    /// </remarks>
    private string? GetResourceIdSqlList(IReadOnlyList<ResourceKey> resourceKeys)
    {
        if (resourceKeys.Count == 0)
        {
            return null;
        }

        // Match names and instance IDs case-insensitively, consistent with other resource name comparisons.
        // A null instance set means the key has no instance ID, so every instance with the name matches.
        var instancesByName = new Dictionary<string, HashSet<string>?>(StringComparers.ResourceName);
        foreach (var key in resourceKeys)
        {
            if (key.InstanceId is null)
            {
                instancesByName[key.Name] = null;
            }
            else if (!instancesByName.TryGetValue(key.Name, out var instances))
            {
                instancesByName[key.Name] = new HashSet<string>(StringComparers.ResourceName) { key.InstanceId };
            }
            else
            {
                instances?.Add(key.InstanceId);
            }
        }

        return ReadCache(() =>
        {
            var sql = new StringBuilder("(");
            var first = true;
            foreach (var cachedResource in _cachedResourcesById.Values)
            {
                var resource = cachedResource.Resource;
                if (instancesByName.TryGetValue(resource.ResourceName, out var instances) &&
                    (instances is null || (resource.InstanceId is not null && instances.Contains(resource.InstanceId))))
                {
                    if (!first)
                    {
                        sql.Append(',');
                    }
                    sql.Append(cachedResource.ResourceId.ToString(CultureInfo.InvariantCulture));
                    first = false;
                }
            }

            // SQLite accepts an empty list, e.g. "resource_id IN ()", which matches no rows.
            // https://www.sqlite.org/lang_expr.html#the_in_and_not_in_operators
            return sql.Append(')').ToString();
        });
    }

    private void ClearMetadataCache()
    {
        lock (_cacheLock)
        {
            _cachedResourcesByKey.Clear();
            _cachedResourcesById.Clear();
            _cachedScopesByName.Clear();
            _cachedScopesById.Clear();
            _cachePopulated = false;
        }
    }

    private sealed class CachedResource(long resourceId, OtlpResource resource)
    {
        public long ResourceId { get; } = resourceId;
        public OtlpResource Resource { get; } = resource;
        public Dictionary<long, CachedResourceView> ViewsById { get; } = [];
        public Dictionary<KeyValuePair<string, string>[], CachedResourceView> ViewsByProperties { get; } = new(ResourceViewPropertiesComparer.Instance);
        public Dictionary<string, CachedResourceScope> Scopes { get; } = new(StringComparer.Ordinal);
        public int? InstrumentCount { get; set; }
    }

    private sealed record CachedResourceView(long ResourceViewId, OtlpResourceView View);
    private sealed record CachedScope(long ScopeId, OtlpScope Scope);

    private sealed class CachedResourceScope(CachedScope scope)
    {
        public CachedScope Scope { get; } = scope;
        public CachedTelemetryType TelemetryTypes { get; set; }
        public Dictionary<string, CachedInstrument> Instruments { get; } = new(StringComparer.Ordinal);
        public bool InstrumentsLoaded { get; set; }
    }

    private sealed class CachedInstrument(long instrumentId, OtlpInstrumentSummary summary)
    {
        public long InstrumentId { get; } = instrumentId;
        public OtlpInstrumentSummary Summary { get; } = summary;
    }

    [Flags]
    private enum CachedTelemetryType
    {
        Logs = 1,
        Traces = 2,
        Metrics = 4
    }

    internal sealed class CachedResourceRecord
    {
        public required long ResourceId { get; init; }
        public required string ResourceName { get; init; }
        public string? InstanceId { get; init; }
        public required bool UninstrumentedPeer { get; init; }
        public required bool HasLogs { get; init; }
        public required bool HasTraces { get; init; }
        public required bool HasMetrics { get; init; }
    }

    internal sealed class CachedResourceViewRecord
    {
        public required long ResourceViewId { get; init; }
        public required long ResourceId { get; init; }
        public string? AttributeKey { get; init; }
        public string? AttributeValue { get; init; }
    }

    internal sealed class CachedScopeUsageRecord
    {
        public required long ResourceId { get; init; }
        public required long ScopeId { get; init; }
        public required int TelemetryType { get; init; }
        public required string ScopeName { get; init; }
        public required string ScopeVersion { get; init; }
    }

    internal sealed class CachedScopeRecord
    {
        public required long ScopeId { get; init; }
        public required string ScopeName { get; init; }
        public required string ScopeVersion { get; init; }
        public string? AttributeKey { get; init; }
        public string? AttributeValue { get; init; }
    }

    internal sealed class CachedScopeAttributeRecord
    {
        public required long ScopeId { get; init; }
        public required string AttributeKey { get; init; }
        public required string AttributeValue { get; init; }
    }

    internal sealed class CachedInstrumentRecord
    {
        public required long InstrumentId { get; init; }
        public required long ResourceId { get; init; }
        public required long ResourceViewId { get; init; }
        public required long ScopeId { get; init; }
        public required string InstrumentName { get; init; }
        public required string Description { get; init; }
        public required string Unit { get; init; }
        public required int InstrumentType { get; init; }
        public required int AggregationTemporality { get; init; }
        public required bool IsMonotonic { get; init; }
    }

    internal sealed class InsertedInstrumentRecord
    {
        public required long InstrumentId { get; init; }
        public required string InstrumentName { get; init; }
    }
}
