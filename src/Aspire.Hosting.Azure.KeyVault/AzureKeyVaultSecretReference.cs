// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Hosting.ApplicationModel;

namespace Aspire.Hosting.Azure;

/// <summary>
/// Represents a reference to a secret in an Azure Key Vault resource.
/// </summary>
/// <param name="secretName">The name of the secret.</param>
/// <param name="azureKeyVaultResource">The Azure Key Vault resource.</param>
internal sealed class AzureKeyVaultSecretReference(string secretName, AzureKeyVaultResource azureKeyVaultResource) : IAzureKeyVaultSecretReference
{
    /// <summary>
    /// Gets the name of the secret.
    /// </summary>
    public string SecretName => secretName;

    /// <summary>
    /// Gets the Azure Key Vault resource.
    /// </summary>
    public IAzureKeyVaultResource Resource => azureKeyVaultResource;

    /// <summary>
    /// Gets or sets the resource that writes this secret to the Key Vault.
    /// </summary>
    public IResource? SecretOwner { get; set; }

    string IManifestExpressionProvider.ValueExpression => $"{{{azureKeyVaultResource.Name}.secrets.{SecretName}}}";

    ValueTask<string?> IValueProvider.GetValueAsync(CancellationToken cancellationToken) =>
        GetValueAsync(caller: null, cancellationToken);

    ValueTask<string?> IValueProvider.GetValueAsync(ValueProviderContext context, CancellationToken cancellationToken) =>
        GetValueAsync(context.Caller, cancellationToken);

    private async ValueTask<string?> GetValueAsync(IResource? caller, CancellationToken cancellationToken)
    {
        if (caller is IAzureResource { ProvisioningTaskCompletionSource.Task.IsCompleted: false } azureCaller &&
            (ReferenceEquals(azureCaller, azureKeyVaultResource) || ReferenceEquals(azureCaller, SecretOwner)))
        {
            throw new InvalidOperationException($"Cannot read secret '{SecretName}' from Key Vault '{azureKeyVaultResource.Name}' while provisioning '{azureCaller.Name}' because the read depends on that resource finishing provisioning. Use an independent value, such as a secret parameter, or read the secret after provisioning.");
        }

        // The secret resolver is configured when the vault finishes provisioning, and a secret written by
        // another resource only exists once that resource has been provisioned. Wait for both, like
        // BicepOutputReference does, so the read doesn't fail when it starts alongside other values that
        // are still waiting for provisioning.
        await WaitForProvisioningAsync(azureKeyVaultResource, cancellationToken).ConfigureAwait(false);
        if (SecretOwner is IAzureResource owner)
        {
            await WaitForProvisioningAsync(owner, cancellationToken).ConfigureAwait(false);
        }

        if (azureKeyVaultResource.SecretResolver is { } secretResolver)
        {
            return await secretResolver(this, cancellationToken).ConfigureAwait(false);
        }

        throw new InvalidOperationException($"Secret '{secretName}' not found in Key Vault '{azureKeyVaultResource.Name}'.");
    }

    private static async Task WaitForProvisioningAsync(IAzureResource resource, CancellationToken cancellationToken)
    {
        if (resource.ProvisioningTaskCompletionSource is { } provisioning)
        {
            await provisioning.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}
