// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Azure;
using Aspire.Hosting.Foundry;
using Azure.Provisioning;
using Azure.Provisioning.CognitiveServices;

namespace Aspire.Hosting;

/// <summary>
/// Provides extension methods for adding Microsoft Foundry managed compute deployments to the application model.
/// </summary>
[Experimental(FoundryManagedComputeDiagnostics.ExperimentalId, UrlFormat = FoundryManagedComputeDiagnostics.UrlFormat)]
public static partial class FoundryManagedComputeExtensions
{
    private const string PolyglotReason = "Experimental managed compute API; polyglot support will follow once the API stabilizes.";

    internal const string LocalNotSupportedMessage =
        "Microsoft Foundry managed compute deployments are not supported when the parent Foundry resource is configured with RunAsFoundryLocal().";

    /// <summary>
    /// Adds a Microsoft Foundry managed compute deployment that serves an open-weight model on dedicated GPUs.
    /// </summary>
    /// <param name="builder">The Microsoft Foundry resource builder.</param>
    /// <param name="name">The name of the resource. It's also the default deployment name.</param>
    /// <param name="model">The model to deploy.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    /// <remarks>
    /// <para>
    /// Managed compute deployments bill per GPU hour from the moment they're created until they're deleted, including
    /// when they're idle. In run mode, the deployment is provisioned when the app host starts and is not deleted when it
    /// stops. GPU quota for the deployment template's accelerator is required in the target subscription and region.
    /// </para>
    /// <para>
    /// The deployment is emitted as its own Bicep module that references the parent account, so provisioning it doesn't
    /// block the account or its serverless deployments. Resources that reference the deployment receive the account's
    /// default role assignments.
    /// </para>
    /// <example>
    /// <code lang="csharp">
    /// var foundry = builder.AddFoundry("foundry");
    /// var gemma = foundry.AddManagedComputeDeployment("gemma", new FoundryManagedComputeModel
    /// {
    ///     Name = "google--gemma-4-26b-a4b-it",
    ///     Version = "1",
    ///     DeploymentTemplates = [FoundryManagedComputeDeploymentTemplate.FromName("google--gemma-4-26b-a4b-it--256k-nvidia-a100")!],
    ///     DefaultDeploymentTemplate = "google--gemma-4-26b-a4b-it--256k-nvidia-a100",
    /// });
    ///
    /// builder.AddProject&lt;Projects.Api&gt;("api")
    ///     .WithReference(gemma)
    ///     .WaitFor(gemma);
    /// </code>
    /// </example>
    /// </remarks>
    /// <exception cref="InvalidOperationException">The Foundry resource runs as Foundry Local, or the model's default template can't be resolved.</exception>
    [AspireExportIgnore(Reason = PolyglotReason)]
    public static IResourceBuilder<FoundryManagedComputeDeploymentResource> AddManagedComputeDeployment(
        this IResourceBuilder<FoundryResource> builder,
        [ResourceName] string name,
        FoundryManagedComputeModel model)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(model);
        ArgumentException.ThrowIfNullOrEmpty(model.Name);
        ArgumentException.ThrowIfNullOrEmpty(model.Version);

        if (builder.Resource.IsEmulator)
        {
            throw new InvalidOperationException(LocalNotSupportedMessage);
        }

        ValidateDeploymentName(name, nameof(name));

        var resource = new FoundryManagedComputeDeploymentResource(name, model, builder.Resource, ConfigureInfrastructure);

        // Fail fast when the model declares a default template that doesn't exist. Models with several templates and no
        // default are valid here because the caller can still chain WithDeploymentTemplate(); ConfigureInfrastructure
        // resolves the template again and reports the available templates if none was chosen.
        if (model.DefaultDeploymentTemplate is not null)
        {
            resource.ResolveDeploymentTemplate();
        }

        // No role annotation is needed here. The connection string references the parent account, so the account is a
        // direct dependency of every resource that references this deployment, and AzureResourcePreparer applies the
        // account's default roles (or the consumer's WithRoleAssignments, or nothing after ClearDefaultRoleAssignments).
        return builder.ApplicationBuilder.AddResource(resource)
            .WithIconName("BoxMultiple")
            .WithParentRelationship(builder);
    }

    /// <summary>
    /// Adds a Microsoft Foundry managed compute deployment for a model identified by its Hugging Face Hub ID.
    /// </summary>
    /// <param name="builder">The Microsoft Foundry resource builder.</param>
    /// <param name="name">The name of the resource. It's also the default deployment name.</param>
    /// <param name="huggingFaceId">The Hugging Face Hub ID, for example <c>google/gemma-4-26B-A4B-it</c>.</param>
    /// <param name="version">The registry model version.</param>
    /// <param name="deploymentTemplate">The full deployment template name, for example <c>google--gemma-4-26b-a4b-it--256k-nvidia-a100</c>.</param>
    /// <param name="acceleratorType">
    /// The accelerator type, for example <c>A100_80GB</c>. Required only when it can't be inferred from <paramref name="deploymentTemplate"/>.
    /// </param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    /// <remarks>
    /// Managed compute deployments bill per GPU hour from the moment they're created until they're deleted. See
    /// <see cref="AddManagedComputeDeployment(IResourceBuilder{FoundryResource}, string, FoundryManagedComputeModel)"/>.
    /// </remarks>
    [AspireExportIgnore(Reason = PolyglotReason)]
    public static IResourceBuilder<FoundryManagedComputeDeploymentResource> AddManagedComputeDeployment(
        this IResourceBuilder<FoundryResource> builder,
        [ResourceName] string name,
        string huggingFaceId,
        string version,
        string deploymentTemplate,
        string? acceleratorType = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(huggingFaceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        ArgumentException.ThrowIfNullOrWhiteSpace(deploymentTemplate);

        var template = FoundryManagedComputeDeploymentTemplate.FromName(deploymentTemplate);
        if (template is null)
        {
            if (string.IsNullOrWhiteSpace(acceleratorType))
            {
                throw new ArgumentException(
                    $"The accelerator type can't be inferred from deployment template '{deploymentTemplate}'. Specify it explicitly, for example 'A100_80GB'.",
                    nameof(acceleratorType));
            }

            template = new FoundryManagedComputeDeploymentTemplate(deploymentTemplate, acceleratorType);
        }
        else if (!string.IsNullOrWhiteSpace(acceleratorType))
        {
            template = template with { AcceleratorType = acceleratorType };
        }

        var model = new FoundryManagedComputeModel
        {
            Name = FoundryManagedComputeModel.GetRegistryModelName(huggingFaceId),
            Version = version,
            HuggingFaceId = huggingFaceId,
            DeploymentTemplates = [template],
            DefaultDeploymentTemplate = template.Name,
        };

        return builder.AddManagedComputeDeployment(name, model);
    }

    /// <summary>
    /// Selects the deployment template, by full name or suffix, for example <c>256k-nvidia-a100</c>.
    /// </summary>
    /// <param name="builder">The managed compute deployment resource builder.</param>
    /// <param name="nameOrSuffix">The template name or suffix. It must match exactly one of the model's templates.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    /// <exception cref="InvalidOperationException">No template, or more than one template, matches.</exception>
    [AspireExportIgnore(Reason = PolyglotReason)]
    public static IResourceBuilder<FoundryManagedComputeDeploymentResource> WithDeploymentTemplate(
        this IResourceBuilder<FoundryManagedComputeDeploymentResource> builder,
        string nameOrSuffix)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(nameOrSuffix);

        var template = builder.Resource.Model.ResolveDeploymentTemplate(nameOrSuffix);
        builder.Resource.DeploymentTemplate = template.Name;

        return builder;
    }

    /// <summary>
    /// Sets the number of model instances. Each instance bills the GPUs of its deployment template.
    /// </summary>
    /// <param name="builder">The managed compute deployment resource builder.</param>
    /// <param name="instances">The number of instances. Must be at least 1.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    [AspireExportIgnore(Reason = PolyglotReason)]
    public static IResourceBuilder<FoundryManagedComputeDeploymentResource> WithInstances(
        this IResourceBuilder<FoundryManagedComputeDeploymentResource> builder,
        int instances)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentOutOfRangeException.ThrowIfLessThan(instances, 1);

        builder.Resource.Instances = instances;

        return builder;
    }

    /// <summary>
    /// Sets the deployment name in Azure. Clients pass this value as the <c>model</c> in <c>/openai/v1</c> requests.
    /// </summary>
    /// <param name="builder">The managed compute deployment resource builder.</param>
    /// <param name="deploymentName">The deployment name: 2-64 letters, digits, '-', or '_'.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    [AspireExportIgnore(Reason = PolyglotReason)]
    public static IResourceBuilder<FoundryManagedComputeDeploymentResource> WithDeploymentName(
        this IResourceBuilder<FoundryManagedComputeDeploymentResource> builder,
        string deploymentName)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ValidateDeploymentName(deploymentName, nameof(deploymentName));

        builder.Resource.DeploymentName = deploymentName;

        return builder;
    }

    /// <summary>
    /// Allows setting the properties of a Microsoft Foundry managed compute deployment.
    /// </summary>
    /// <param name="builder">The managed compute deployment resource builder.</param>
    /// <param name="configure">A method that customizes the <see cref="FoundryManagedComputeDeploymentResource"/>.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    [AspireExportIgnore(Reason = PolyglotReason)]
    public static IResourceBuilder<FoundryManagedComputeDeploymentResource> WithProperties(
        this IResourceBuilder<FoundryManagedComputeDeploymentResource> builder,
        Action<FoundryManagedComputeDeploymentResource> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);

        configure(builder.Resource);

        ValidateDeploymentName(builder.Resource.DeploymentName, nameof(FoundryManagedComputeDeploymentResource.DeploymentName));
        if (builder.Resource.Instances < 1)
        {
            throw new InvalidOperationException($"{nameof(FoundryManagedComputeDeploymentResource.Instances)} must be at least 1.");
        }

        return builder;
    }

    private static void ValidateDeploymentName(string name, string paramName)
    {
        if (string.IsNullOrEmpty(name) || !DeploymentNameRegex().IsMatch(name))
        {
            throw new ArgumentException(
                $"Managed compute deployment name '{name}' is invalid. It must be 2-64 characters of letters, digits, '-', or '_'.",
                paramName);
        }
    }

    [GeneratedRegex("^[A-Za-z0-9_-]{2,64}$")]
    private static partial Regex DeploymentNameRegex();

    private static void ConfigureInfrastructure(AzureResourceInfrastructure infra)
    {
        var resource = (FoundryManagedComputeDeploymentResource)infra.AspireResource;
        var account = resource.Parent.AddAsExistingResource(infra);

        var deployment = AzureProvisioningResource.CreateExistingOrNewProvisionableResource(
            infra,
            (identifier, name) =>
            {
                var existing = resource.FromExisting(identifier);
                existing.Parent = account;
                existing.Name = name;
                return existing;
            },
            infra =>
            {
                // Only a deployment Aspire creates needs a template; existing deployments already have one.
                var template = resource.ResolveDeploymentTemplate();
                return new CognitiveServicesManagedComputeDeployment(infra.AspireResource.GetBicepIdentifier())
                {
                    Parent = account,
                    Name = resource.DeploymentName,
                    Sku = new CognitiveServicesSku
                    {
                        Name = FoundryManagedComputeDeploymentResource.SkuName,
                        Capacity = resource.Instances,
                    },
                    Properties = new ManagedComputeDeploymentProperties
                    {
                        Model = resource.Model.ModelUri,
                        DeploymentTemplate = template.Uri,
                        AcceleratorType = resource.AcceleratorType ?? template.AcceleratorType,
                        VersionUpgradeOption = resource.VersionUpgradeOption,
                    },
                };
            });

        // Not named "id": in run mode the provisioner probes a cached "id" output with GenericResource.GetAsync, which
        // can't resolve an api-version for this child resource type and fails provisioning on every run after the first.
        // See https://github.com/microsoft/aspire/issues/22887.
        infra.Add(new ProvisioningOutput("resourceId", typeof(string)) { Value = deployment.Id });
        infra.Add(new ProvisioningOutput("name", typeof(string)) { Value = deployment.Name });
    }
}
