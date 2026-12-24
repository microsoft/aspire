// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Hosting.ApplicationModel;

namespace Aspire.Hosting.Azure;

/// <summary>
/// Records a diagnostic setting that sends a resource's logs and metrics to a Log Analytics workspace.
/// </summary>
internal sealed class AzureDiagnosticSettingsAnnotation(
    string name,
    AzureLogAnalyticsWorkspaceResource workspace,
    IReadOnlyList<string> logCategoryGroups,
    IReadOnlyList<string> logCategories,
    IReadOnlyList<string> metricCategories,
    bool enableLogs,
    bool enableMetrics) : IResourceAnnotation
{
    public string Name { get; } = name;
    public AzureLogAnalyticsWorkspaceResource Workspace { get; } = workspace;
    public IReadOnlyList<string> LogCategoryGroups { get; } = logCategoryGroups;
    public IReadOnlyList<string> LogCategories { get; } = logCategories;
    public IReadOnlyList<string> MetricCategories { get; } = metricCategories;
    public bool EnableLogs { get; } = enableLogs;
    public bool EnableMetrics { get; } = enableMetrics;
}
