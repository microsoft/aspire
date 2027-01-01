// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics.CodeAnalysis;
using Aspire.Hosting.ApplicationModel;

namespace Aspire.Hosting.Azure;

/// <summary>
/// Represents an Azure resource that supports Azure Monitor diagnostic settings
/// (<c>Microsoft.Insights/diagnosticSettings</c>), which route the resource's logs and metrics
/// to a destination such as a Log Analytics workspace.
/// </summary>
/// <remarks>
/// <para>
/// Implement this interface on Azure resources whose provisioned Azure resources can emit resource logs or
/// platform metrics. Each implementation decides which Azure resources receive a diagnostic setting and which
/// log category groups and metric categories are collected by default. For example, Azure Storage applies
/// diagnostic settings to its blob, queue, table, and file services rather than only to the storage account.
/// </para>
/// <para>
/// Diagnostic settings are configured with the <c>WithDiagnosticSettings</c> extension method in the
/// <c>Aspire.Hosting.Azure.OperationalInsights</c> package, which requires the resource to also derive from
/// <see cref="AzureProvisioningResource"/> so the diagnostic settings can be added to its infrastructure.
/// </para>
/// </remarks>
[AspireExport]
[Experimental("ASPIREAZURE008", UrlFormat = "https://aka.ms/aspire/diagnostics/{0}")]
public interface IAzureDiagnosticSettingsTarget : IAzureResource
{
    /// <summary>
    /// Gets the Azure resources that diagnostic settings should be applied to.
    /// </summary>
    /// <param name="infrastructure">
    /// The infrastructure of this resource's module, after the resource's provisioning callbacks have run.
    /// Implementations find the provisioned resources in it, adding <c>existing</c> references for resources
    /// that are not declared.
    /// </param>
    /// <returns>The scopes that diagnostic settings should be applied to.</returns>
    IEnumerable<AzureDiagnosticSettingsScope> GetDiagnosticSettingsScopes(AzureResourceInfrastructure infrastructure);
}
