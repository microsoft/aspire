// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIREAZURE008 // Type is for evaluation purposes only and is subject to change or removal in future updates. Suppress this diagnostic to proceed.

using Azure.Provisioning;
using Azure.Provisioning.Cdn;

namespace Aspire.Hosting.Azure;

/// <summary>
/// Represents an Azure Front Door resource in the distributed application model.
/// </summary>
/// <remarks>
/// Azure Front Door is a global, scalable entry point that uses the Microsoft global edge network to create
/// fast, secure, and widely scalable web applications. It provides load balancing, SSL offloading,
/// and application acceleration for your web applications.
/// </remarks>
/// <param name="name">The name of the resource.</param>
/// <param name="configureInfrastructure">Callback to configure the Azure resources.</param>
public class AzureFrontDoorResource(string name, Action<AzureResourceInfrastructure> configureInfrastructure)
    : AzureProvisioningResource(name, configureInfrastructure), IAzureDiagnosticSettingsTarget
{
    /// <summary>
    /// Gets the "id" output reference for the Azure Front Door profile.
    /// </summary>
    /// <remarks>
    /// Use this reference to configure dependent Azure resources, such as diagnostic settings.
    /// <example>
    /// Pass the profile ID to another Bicep module:
    /// <code lang="C#">
    /// var frontDoor = builder.AddAzureFrontDoor("frontdoor");
    /// builder.AddAzureInfrastructure("consumer", infrastructure =&gt;
    /// {
    ///     infrastructure.Add(new ProvisioningOutput("frontDoorId", typeof(string))
    ///     {
    ///         Value = frontDoor.Resource.Id.AsProvisioningParameter(infrastructure)
    ///     });
    /// });
    /// </code>
    /// </example>
    /// </remarks>
    public BicepOutputReference Id => new("id", this);

    /// <summary>
    /// Gets the endpoint URL output reference for a specific origin by its resource name.
    /// </summary>
    /// <param name="originResourceName">The name of the origin resource (as specified in the Aspire application model).</param>
    /// <returns>A <see cref="BicepOutputReference"/> for the Front Door endpoint URL serving that origin.</returns>
    /// <remarks>
    /// The output name follows the pattern <c>{normalizedOriginName}_endpointUrl</c>.
    /// For example, if the origin resource is named "api", the output is <c>api_endpointUrl</c>.
    /// </remarks>
    public BicepOutputReference GetEndpointUrl(string originResourceName)
    {
        var normalizedName = Infrastructure.NormalizeBicepIdentifier(originResourceName);
        return new($"{normalizedName}_endpointUrl", this);
    }

    /// <summary>
    /// Gets the endpoint resource ID output reference for a specific origin by its resource name.
    /// </summary>
    /// <param name="originResourceName">The name of the origin resource (as specified in the Aspire application model).</param>
    /// <returns>A <see cref="BicepOutputReference"/> for the Front Door endpoint resource ID serving that origin.</returns>
    /// <remarks>
    /// The output name follows the pattern <c>{normalizedOriginName}_endpointId</c>.
    /// For example, if the origin resource is named "api", the output is <c>api_endpointId</c>.
    /// Use this reference when configuring resources that require an endpoint resource ID, such as Azure DNS alias records.
    /// </remarks>
    public BicepOutputReference GetEndpointId(string originResourceName)
    {
        var normalizedName = Infrastructure.NormalizeBicepIdentifier(originResourceName);
        return new($"{normalizedName}_endpointId", this);
    }

    // https://learn.microsoft.com/azure/frontdoor/monitor-front-door
    IEnumerable<AzureDiagnosticSettingsScope> IAzureDiagnosticSettingsTarget.GetDiagnosticSettingsScopes(AzureResourceInfrastructure infrastructure)
    {
        var bicepIdentifier = this.GetBicepIdentifier();
        var profile = infrastructure.GetProvisionableResources().OfType<CdnProfile>().Single(p => p.BicepIdentifier == bicepIdentifier);

        return [new(profile) { DefaultLogCategoryGroups = ["allLogs"], DefaultMetricCategories = ["AllMetrics"] }];
    }
}
