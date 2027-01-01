// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics.CodeAnalysis;

namespace Aspire.Hosting.Azure;

/// <summary>
/// Options that customize an Azure Monitor diagnostic setting created by <c>WithDiagnosticSettings</c>.
/// </summary>
/// <remarks>
/// <para>
/// Each Azure resource supplies default log category groups and metric categories for every Azure resource the
/// diagnostic setting is applied to. Setting <see cref="LogCategoryGroups"/> or <see cref="LogCategories"/> replaces the
/// default logs, and setting <see cref="MetricCategories"/> replaces the default metrics. Overrides are only applied
/// to Azure resources that emit that kind of telemetry. For example, an Azure Storage account emits metrics but no
/// resource logs, so log overrides only apply to its blob, queue, table, and file services.
/// </para>
/// <para>
/// Valid categories depend on the Azure resource type. See
/// <see href="https://learn.microsoft.com/azure/azure-monitor/reference/logs-index">supported resource logs</see> and
/// <see href="https://learn.microsoft.com/azure/azure-monitor/reference/metrics-index">supported metrics</see>.
/// </para>
/// </remarks>
[AspireDto]
[Experimental("ASPIREAZURE008", UrlFormat = "https://aka.ms/aspire/diagnostics/{0}")]
public sealed class AzureDiagnosticSettingsOptions
{
    /// <summary>
    /// Gets or sets the name of the diagnostic setting.
    /// </summary>
    /// <remarks>
    /// Defaults to <c>{workspaceName}-diagnostics</c>, where <c>workspaceName</c> is the name of the Log Analytics
    /// workspace resource. Calling <c>WithDiagnosticSettings</c> again with the same name replaces the earlier setting.
    /// </remarks>
    public string? Name { get; set; }

    /// <summary>
    /// Gets or initializes the log category groups to collect, such as <c>allLogs</c> or <c>audit</c>.
    /// </summary>
    public List<string> LogCategoryGroups { get; init; } = [];

    /// <summary>
    /// Gets or initializes the individual log categories to collect, such as <c>StorageRead</c>.
    /// </summary>
    public List<string> LogCategories { get; init; } = [];

    /// <summary>
    /// Gets or initializes the metric categories to collect, such as <c>AllMetrics</c> or <c>Transaction</c>.
    /// </summary>
    public List<string> MetricCategories { get; init; } = [];

    /// <summary>
    /// Gets or sets a value indicating whether resource logs are sent to the workspace. Defaults to <see langword="true"/>.
    /// </summary>
    public bool EnableLogs { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether platform metrics are sent to the workspace. Defaults to <see langword="true"/>.
    /// </summary>
    public bool EnableMetrics { get; set; } = true;
}
