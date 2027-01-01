// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics.CodeAnalysis;
using Azure.Provisioning.Primitives;

namespace Aspire.Hosting.Azure;

/// <summary>
/// Describes an Azure resource that a diagnostic setting is applied to, and the logs and metrics it collects by default.
/// </summary>
/// <remarks>
/// Log category groups (such as <c>allLogs</c> or <c>audit</c>) and metric categories (such as <c>AllMetrics</c>
/// or <c>Transaction</c>) are defined by each Azure resource type. See
/// <see href="https://learn.microsoft.com/azure/azure-monitor/reference/logs-index">supported resource logs</see> and
/// <see href="https://learn.microsoft.com/azure/azure-monitor/reference/metrics-index">supported metrics</see>.
/// </remarks>
/// <param name="resource">The Azure resource that the diagnostic setting is scoped to.</param>
[Experimental("ASPIREAZURE008", UrlFormat = "https://aka.ms/aspire/diagnostics/{0}")]
public sealed class AzureDiagnosticSettingsScope(ProvisionableResource resource)
{
    /// <summary>
    /// Gets the Azure resource that the diagnostic setting is scoped to.
    /// </summary>
    public ProvisionableResource Resource { get; } = resource ?? throw new ArgumentNullException(nameof(resource));

    /// <summary>
    /// Gets the log category groups collected by default, such as <c>allLogs</c>.
    /// </summary>
    /// <remarks>
    /// An empty list means the scope doesn't emit resource logs, so log overrides aren't applied to it.
    /// </remarks>
    public IReadOnlyList<string> DefaultLogCategoryGroups { get; init; } = [];

    /// <summary>
    /// Gets the metric categories collected by default, such as <c>AllMetrics</c>.
    /// </summary>
    /// <remarks>
    /// An empty list means the scope doesn't emit platform metrics, so metric overrides aren't applied to it.
    /// </remarks>
    public IReadOnlyList<string> DefaultMetricCategories { get; init; } = [];
}
