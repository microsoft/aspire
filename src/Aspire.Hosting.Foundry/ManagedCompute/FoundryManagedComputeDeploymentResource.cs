// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics.CodeAnalysis;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Azure;
using Azure.Provisioning;

namespace Aspire.Hosting.Foundry;

/// <summary>
/// Represents a Microsoft Foundry managed compute deployment: an open-weight model (for example, from the Hugging Face Hub)
/// served on dedicated GPUs in a Microsoft Foundry account and exposed through the account's OpenAI-compatible
/// <c>/openai/v1</c> endpoint.
/// </summary>
/// <remarks>
/// Unlike <see cref="FoundryDeploymentResource"/>, which is a serverless deployment emitted in the account's Bicep module,
/// a managed compute deployment bills per GPU hour for as long as it exists and is emitted as its own Bicep module that
/// references the parent account.
/// </remarks>
[Experimental(FoundryManagedComputeDiagnostics.ExperimentalId, UrlFormat = FoundryManagedComputeDiagnostics.UrlFormat)]
public class FoundryManagedComputeDeploymentResource
    : AzureProvisionableAspireResource<CognitiveServicesManagedComputeDeployment>, IResourceWithConnectionString
{
    /// <summary>
    /// The SKU name used for managed compute deployments.
    /// </summary>
    public const string SkuName = "GlobalManagedCompute";

    /// <summary>
    /// The model format reported in the connection properties.
    /// </summary>
    public const string ModelFormat = "HuggingFace";

    /// <summary>
    /// Initializes a new instance of the <see cref="FoundryManagedComputeDeploymentResource"/> class.
    /// </summary>
    /// <param name="name">The name of the resource. It's also the default deployment name.</param>
    /// <param name="model">The model to deploy.</param>
    /// <param name="parent">The parent Microsoft Foundry resource.</param>
    /// <param name="configureInfrastructure">Configures the underlying Azure resource using Azure.Provisioning.</param>
    public FoundryManagedComputeDeploymentResource(
        string name,
        FoundryManagedComputeModel model,
        FoundryResource parent,
        Action<AzureResourceInfrastructure> configureInfrastructure)
        : base(name, configureInfrastructure)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(parent);

        Parent = parent;
        Model = model;
        DeploymentName = name;
    }

    /// <summary>
    /// Gets the parent Microsoft Foundry resource.
    /// </summary>
    /// <remarks>
    /// This resource deliberately doesn't implement <see cref="IResourceWithParent"/>. In run mode, the Azure provisioner
    /// copies a parent's state to every <see cref="IResourceWithParent"/> descendant, so <c>WaitFor</c> on this deployment
    /// would be released when the account finishes provisioning, minutes before this separately deployed module and its
    /// GPUs are ready. See https://github.com/microsoft/aspire/issues/22886. The dashboard still nests the deployment under
    /// the account through a parent relationship annotation.
    /// </remarks>
    public FoundryResource Parent { get; }

    /// <inheritdoc />
    public override string ResourceTypeDisplayName => "Microsoft Foundry Managed Compute Deployment";

    /// <summary>
    /// Gets or sets the model to deploy.
    /// </summary>
    public FoundryManagedComputeModel Model { get; set; }

    /// <summary>
    /// Gets or sets the deployment name in Azure. Clients pass this value as the <c>model</c> in <c>/openai/v1</c> requests.
    /// Defaults to the resource name.
    /// </summary>
    public string DeploymentName { get; set; }

    /// <summary>
    /// Gets or sets the deployment template name or suffix, for example <c>256k-nvidia-a100</c>. When <see langword="null"/>,
    /// the model's default template is used.
    /// </summary>
    public string? DeploymentTemplate { get; set; }

    /// <summary>
    /// Gets or sets the accelerator type, for example <c>A100_80GB</c>. When <see langword="null"/>, the accelerator type
    /// of the deployment template is used.
    /// </summary>
    public string? AcceleratorType { get; set; }

    /// <summary>
    /// Gets or sets the number of model instances (the SKU capacity). Each instance bills the GPUs of its deployment template.
    /// </summary>
    public int Instances { get; set; } = 1;

    /// <summary>
    /// Gets or sets the ARM <c>versionUpgradeOption</c>. Defaults to <c>OnceNewDefaultVersionAvailable</c>.
    /// </summary>
    public string VersionUpgradeOption { get; set; } = "OnceNewDefaultVersionAvailable";

    /// <summary>
    /// Gets the connection string expression: the parent account's connection string followed by
    /// <c>Deployment={name}</c>, where the name is <see cref="DeploymentName"/>, or the existing deployment's name when the
    /// resource is configured with <c>PublishAsExisting</c> or <c>RunAsExisting</c>. This matches
    /// <see cref="FoundryDeploymentResource"/>, so existing Aspire client integrations work unchanged.
    /// </summary>
    public ReferenceExpression ConnectionStringExpression
    {
        get
        {
            var builder = new ReferenceExpressionBuilder();
            builder.Append($"{Parent};Deployment=");
            AppendEffectiveDeploymentName(builder);
            return builder.Build();
        }
    }

    /// <summary>
    /// Gets the OpenAI-compatible base URI of the parent account, for example <c>https://{account}.services.ai.azure.com/openai/v1</c>.
    /// </summary>
    public ReferenceExpression OpenAIBaseUri =>
        ReferenceExpression.Create($"{Parent.AIFoundryApiEndpoint}openai/v1");

    /// <summary>
    /// Resolves the deployment template that will be deployed.
    /// </summary>
    /// <returns>The deployment template.</returns>
    public FoundryManagedComputeDeploymentTemplate ResolveDeploymentTemplate() => Model.ResolveDeploymentTemplate(DeploymentTemplate);

    IEnumerable<KeyValuePair<string, ReferenceExpression>> IResourceWithConnectionString.GetConnectionProperties()
    {
        var deploymentName = new ReferenceExpressionBuilder();
        AppendEffectiveDeploymentName(deploymentName);
        var deploymentNameExpression = deploymentName.Build();

        return Parent.CombineProperties([
            new("ModelName", deploymentNameExpression),
            new("Format", ReferenceExpression.Create($"{ModelFormat}")),
            new("Version", ReferenceExpression.Create($"{Model.Version}")),
            new("Deployment", deploymentNameExpression),
            new("OpenAIBaseUri", OpenAIBaseUri),
        ]);
    }

    // PublishAsExisting/RunAsExisting can point at a deployment whose Azure name differs from DeploymentName. The annotation
    // is added only for the matching execution mode, so it's read lazily here. Its name is a string, a ParameterResource or
    // a BicepOutputReference; static values stay static so consumers don't wait on this module's outputs.
    private void AppendEffectiveDeploymentName(ReferenceExpressionBuilder builder)
    {
        if (!this.TryGetLastAnnotation<ExistingAzureResourceAnnotation>(out var existing))
        {
            builder.AppendFormatted(DeploymentName);
            return;
        }

        switch (existing.Name)
        {
            case string name:
                builder.AppendFormatted(name);
                break;
            case ParameterResource parameter:
                builder.AppendFormatted(parameter);
                break;
            case BicepOutputReference output:
                builder.AppendFormatted(output);
                break;
            default:
                throw new NotSupportedException($"Unsupported existing resource name type '{existing.Name.GetType().Name}'.");
        }
    }

    /// <inheritdoc />
    public override CognitiveServicesManagedComputeDeployment FromExisting(string bicepIdentifier)
        => CognitiveServicesManagedComputeDeployment.FromExisting(bicepIdentifier);

    /// <inheritdoc />
    public override void SetName(CognitiveServicesManagedComputeDeployment provisionableResource, BicepValue<string> name)
        => provisionableResource.Name = name;
}
