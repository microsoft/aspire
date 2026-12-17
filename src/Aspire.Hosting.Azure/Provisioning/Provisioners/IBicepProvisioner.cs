// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Hosting.Azure.Provisioning;

/// <summary>
/// Provides functionality for provisioning Azure Bicep resources.
/// </summary>
internal interface IBicepProvisioner
{
    /// <summary>
    /// Configures an Azure Bicep resource from persisted deployment state.
    /// </summary>
    /// <param name="resource">The Azure Bicep resource to configure.</param>
    /// <param name="scopedDeploymentLocation">The inferred location when validating reuse for a scoped deployment; otherwise null.</param>
    /// <param name="cancellationToken">A cancellation token to cancel the operation.</param>
    /// <returns>A task that represents the asynchronous operation. The task result contains a value indicating whether the resource was successfully configured.</returns>
    Task<bool> ConfigureResourceAsync(AzureBicepResource resource, string? scopedDeploymentLocation, CancellationToken cancellationToken);

    /// <summary>
    /// Reconciles persisted deployment state with the current ARM deployment state.
    /// </summary>
    /// <param name="resource">The Azure Bicep resource to reconcile.</param>
    /// <param name="context">The provisioning context containing Azure subscription, resource group, and other deployment details.</param>
    /// <param name="cancellationToken">A cancellation token to cancel the operation.</param>
    /// <returns>A task that represents the asynchronous operation. The task result contains a value indicating whether the resource was successfully configured from the reconciled state.</returns>
    Task<bool> ReconcileDeploymentStateAsync(AzureBicepResource resource, ProvisioningContext context, CancellationToken cancellationToken);

    /// <summary>
    /// Gets an existing resource or creates a new Azure Bicep resource.
    /// </summary>
    /// <param name="resource">The Azure Bicep resource to get or create.</param>
    /// <param name="context">The provisioning context containing Azure subscription, resource group, and other deployment details.</param>
    /// <param name="cancellationToken">A cancellation token to cancel the operation.</param>
    /// <returns>A task that represents the asynchronous operation.</returns>
    Task GetOrCreateResourceAsync(AzureBicepResource resource, ProvisioningContext context, CancellationToken cancellationToken);
}
