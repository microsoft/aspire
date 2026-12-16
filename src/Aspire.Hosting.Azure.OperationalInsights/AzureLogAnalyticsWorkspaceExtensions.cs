// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIREAZURE008 // Type is for evaluation purposes only and is subject to change or removal in future updates. Suppress this diagnostic to proceed.

using System.Diagnostics.CodeAnalysis;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Azure;
using Azure.Provisioning;
using Azure.Provisioning.Monitor;
using Azure.Provisioning.OperationalInsights;
using Azure.Provisioning.Primitives;

namespace Aspire.Hosting;

/// <summary>
/// Provides extension methods for adding the Azure Log Analytics Workspace resources to the application model.
/// </summary>
public static class AzureLogAnalyticsWorkspaceExtensions
{
    /// <summary>
    /// Adds an Azure Log Analytics Workspace resource to the application model.
    /// </summary>
    /// <param name="builder">The <see cref="IDistributedApplicationBuilder"/>.</param>
    /// <param name="name">The name of the resource. This name will be used as the connection string name when referenced in a dependency.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    [AspireExport]
    public static IResourceBuilder<AzureLogAnalyticsWorkspaceResource> AddAzureLogAnalyticsWorkspace(this IDistributedApplicationBuilder builder, [ResourceName] string name)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(name);

        builder.AddAzureProvisioning();

        var configureInfrastructure = (AzureResourceInfrastructure infrastructure) =>
        {
            var workspace = AzureProvisioningResource.CreateExistingOrNewProvisionableResource(infrastructure,
                (identifier, name) =>
                {
                    var resource = OperationalInsightsWorkspace.FromExisting(identifier);
                    resource.Name = name;
                    return resource;
                },
                (infrastructure) => new OperationalInsightsWorkspace(infrastructure.AspireResource.GetBicepIdentifier())
                {
                    Sku = new OperationalInsightsWorkspaceSku()
                    {
                        Name = OperationalInsightsWorkspaceSkuName.PerGB2018
                    },
                    Tags = { { "aspire-resource-name", name } }
                });

            infrastructure.Add(new ProvisioningOutput("logAnalyticsWorkspaceId", typeof(string))
            {
                Value = workspace.Id.ToBicepExpression()
            });
            
            // Add name output for the resource to externalize role assignments
            infrastructure.Add(new ProvisioningOutput("name", typeof(string))
            {
                Value = workspace.Name.ToBicepExpression()
            });
        };

        var resource = new AzureLogAnalyticsWorkspaceResource(name, configureInfrastructure);
        return builder.AddResource(resource)
            .WithIconName("ChartMultiple");
    }

    /// <summary>
    /// Sends the resource logs and platform metrics of an Azure resource to a Log Analytics workspace by
    /// adding an Azure Monitor diagnostic setting (<c>Microsoft.Insights/diagnosticSettings</c>).
    /// </summary>
    /// <typeparam name="T">The type of the Azure resource.</typeparam>
    /// <param name="builder">The builder for the Azure resource whose logs and metrics are collected.</param>
    /// <param name="workspace">The Log Analytics workspace that receives the logs and metrics.</param>
    /// <param name="options">Optional settings that customize the name, log categories, and metrics of the diagnostic setting.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/> for chaining.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <remarks>
    /// <para>
    /// Each Azure resource decides which of its provisioned Azure resources receive a diagnostic setting and which logs
    /// and metrics are collected by default, typically the <c>allLogs</c> category group and available metrics. For
    /// example, Azure Storage applies diagnostic settings to its blob, queue, table, and file services as well as
    /// to the storage account.
    /// </para>
    /// <para>
    /// The workspace can be created by the AppHost or reference an existing workspace with <c>AsExisting</c>.
    /// Call this method once for each workspace. Calling it again with the same diagnostic setting name replaces
    /// the earlier setting. Azure allows up to five diagnostic settings for each Azure resource.
    /// </para>
    /// </remarks>
    /// <example>
    /// Send Azure Key Vault and Azure Storage logs to a Log Analytics workspace:
    /// <code lang="C#">
    /// var logs = builder.AddAzureLogAnalyticsWorkspace("logs");
    ///
    /// builder.AddAzureKeyVault("kv")
    ///     .WithDiagnosticSettings(logs);
    ///
    /// builder.AddAzureStorage("storage")
    ///     .WithDiagnosticSettings(logs, new AzureDiagnosticSettingsOptions
    ///     {
    ///         LogCategories = { "StorageWrite", "StorageDelete" },
    ///         EnableMetrics = false
    ///     });
    /// </code>
    /// </example>
    [AspireExport("withLogAnalyticsWorkspaceDiagnosticSettings", MethodName = "withDiagnosticSettings")]
    [Experimental("ASPIREAZURE008", UrlFormat = "https://aka.ms/aspire/diagnostics/{0}")]
    public static IResourceBuilder<T> WithDiagnosticSettings<T>(
        this IResourceBuilder<T> builder,
        IResourceBuilder<AzureLogAnalyticsWorkspaceResource> workspace,
        AzureDiagnosticSettingsOptions? options = null)
        where T : IAzureDiagnosticSettingsTarget
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(workspace);

        // The constraint is the interface alone so polyglot AppHosts only expose this method on resources that
        // support diagnostic settings (ATS maps a generic resource builder to its first constraint).
        if (builder.Resource is not AzureProvisioningResource provisioningResource)
        {
            throw new ArgumentException(
                $"Resource '{builder.Resource.Name}' must be an {nameof(AzureProvisioningResource)} to configure diagnostic settings.",
                nameof(builder));
        }

        var settingName = options?.Name ?? $"{workspace.Resource.Name}-diagnostics";
        if (string.IsNullOrWhiteSpace(settingName))
        {
            throw new ArgumentException("The diagnostic setting name can't be empty.", nameof(options));
        }

        var resource = builder.Resource;
        var isFirstSetting = !resource.HasAnnotationOfType<AzureDiagnosticSettingsAnnotation>();

        // Diagnostic setting names are unique per Azure resource, so a repeated name replaces the earlier setting.
        foreach (var existing in resource.Annotations.OfType<AzureDiagnosticSettingsAnnotation>()
            .Where(a => string.Equals(a.Name, settingName, StringComparison.OrdinalIgnoreCase))
            .ToList())
        {
            resource.Annotations.Remove(existing);
        }

        // Copy the option lists so later changes to the options instance don't affect this setting.
        resource.Annotations.Add(new AzureDiagnosticSettingsAnnotation(
            settingName,
            workspace.Resource,
            [.. options?.LogCategoryGroups ?? []],
            [.. options?.LogCategories ?? []],
            [.. options?.MetricCategories ?? []],
            options?.EnableLogs ?? true,
            options?.EnableMetrics ?? true));

        if (isFirstSetting)
        {
            // Registered once and appended after the resource's own callback, so the scopes the resource returns
            // refer to the Azure resources it has already added to the infrastructure.
            builder.ApplicationBuilder.CreateResourceBuilder(provisioningResource).ConfigureInfrastructure(AddDiagnosticSettings);
        }

        return builder;
    }

    private static void AddDiagnosticSettings(AzureResourceInfrastructure infrastructure)
    {
        var settings = infrastructure.AspireResource.Annotations.OfType<AzureDiagnosticSettingsAnnotation>().ToList();
        if (settings.Count == 0 || infrastructure.AspireResource is not IAzureDiagnosticSettingsTarget target)
        {
            return;
        }

        var scopes = target.GetDiagnosticSettingsScopes(infrastructure).ToList();
        var usedIdentifiers = new HashSet<string>(
            infrastructure.GetProvisionableResources().OfType<NamedProvisionableConstruct>().Select(r => r.BicepIdentifier),
            StringComparer.OrdinalIgnoreCase);

        foreach (var setting in settings)
        {
            var workspaceId = setting.Workspace.Id.AsProvisioningParameter(infrastructure);

            foreach (var scope in scopes)
            {
                var diagnosticSettings = new DiagnosticSettings { WorkspaceId = workspaceId };

                // Overrides only apply where the scope emits that kind of telemetry; an empty default list means the
                // Azure resource type doesn't support it, and Azure rejects categories it doesn't define.
                if (setting.EnableLogs && scope.DefaultLogCategoryGroups.Count > 0)
                {
                    var hasLogOverrides = setting.LogCategoryGroups.Count > 0 || setting.LogCategories.Count > 0;
                    foreach (var group in hasLogOverrides ? setting.LogCategoryGroups : scope.DefaultLogCategoryGroups)
                    {
                        diagnosticSettings.Logs.Add(new DiagnosticsLogSettings { CategoryGroup = group, Enabled = true });
                    }

                    if (hasLogOverrides)
                    {
                        foreach (var category in setting.LogCategories)
                        {
                            diagnosticSettings.Logs.Add(new DiagnosticsLogSettings { Category = category, Enabled = true });
                        }
                    }
                }

                if (setting.EnableMetrics && scope.DefaultMetricCategories.Count > 0)
                {
                    foreach (var category in setting.MetricCategories.Count > 0 ? setting.MetricCategories : scope.DefaultMetricCategories)
                    {
                        diagnosticSettings.Metrics.Add(new DiagnosticsMetricSettings { Category = category, Enabled = true });
                    }
                }

                // Azure rejects a diagnostic setting that collects neither logs nor metrics.
                if (diagnosticSettings.Logs.Count == 0 && diagnosticSettings.Metrics.Count == 0)
                {
                    continue;
                }

                var identifier = GetUniqueBicepIdentifier($"{scope.Resource.BicepIdentifier}_{setting.Name}", usedIdentifiers);
                infrastructure.Add(new DiagnosticSettingsResource(identifier)
                {
                    Name = setting.Name,
                    Scope = scope.Resource,
                    Properties = diagnosticSettings
                });
            }
        }
    }

    private static string GetUniqueBicepIdentifier(string candidate, HashSet<string> usedIdentifiers)
    {
        var baseIdentifier = Infrastructure.NormalizeBicepIdentifier(candidate);
        var identifier = baseIdentifier;
        for (var i = 2; !usedIdentifiers.Add(identifier); i++)
        {
            identifier = $"{baseIdentifier}{i}";
        }

        return identifier;
    }
}
