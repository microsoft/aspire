// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics.CodeAnalysis;
using Azure.Core;
using Azure.Provisioning;
using Azure.Provisioning.CognitiveServices;
using Azure.Provisioning.Primitives;

namespace Aspire.Hosting.Foundry;

/// <summary>
/// Azure.Provisioning model for the <c>Microsoft.CognitiveServices/accounts/managedComputeDeployments</c> resource.
/// </summary>
/// <remarks>
/// <c>Azure.Provisioning.CognitiveServices</c> doesn't provide a typed class for this resource yet, so this type
/// follows the shape of the generated classes in that package. It can be removed once the SDK adds one.
/// </remarks>
[Experimental(FoundryManagedComputeDiagnostics.ExperimentalId, UrlFormat = FoundryManagedComputeDiagnostics.UrlFormat)]
public class CognitiveServicesManagedComputeDeployment : ProvisionableResource
{
    /// <summary>
    /// The ARM resource type.
    /// </summary>
    public static readonly ResourceType ManagedComputeDeploymentResourceType = "Microsoft.CognitiveServices/accounts/managedComputeDeployments";

    /// <summary>
    /// The default ARM API version.
    /// </summary>
    public const string DefaultResourceVersion = "2026-11-01";

    private BicepValue<string>? _name;
    private CognitiveServicesSku? _sku;
    private ManagedComputeDeploymentProperties? _properties;
    private BicepValue<ResourceIdentifier>? _id;
    private ResourceReference<CognitiveServicesAccount>? _parent;

    /// <summary>
    /// Initializes a new instance of the <see cref="CognitiveServicesManagedComputeDeployment"/> class.
    /// </summary>
    /// <param name="bicepIdentifier">The Bicep identifier of the resource.</param>
    /// <param name="resourceVersion">The ARM API version. Defaults to <see cref="DefaultResourceVersion"/>.</param>
    public CognitiveServicesManagedComputeDeployment(string bicepIdentifier, string? resourceVersion = default)
        : base(bicepIdentifier, ManagedComputeDeploymentResourceType, resourceVersion ?? DefaultResourceVersion)
    {
    }

    /// <summary>
    /// Gets or sets the deployment name.
    /// </summary>
    public BicepValue<string> Name
    {
        get { Initialize(); return _name!; }
        set { Initialize(); _name!.Assign(value); }
    }

    /// <summary>
    /// Gets or sets the SKU. The SKU name is <c>GlobalManagedCompute</c> and the capacity is the number of model instances.
    /// </summary>
    public CognitiveServicesSku Sku
    {
        get { Initialize(); return _sku!; }
        set { Initialize(); AssignOrReplace(ref _sku, value); }
    }

    /// <summary>
    /// Gets or sets the deployment properties.
    /// </summary>
    public ManagedComputeDeploymentProperties Properties
    {
        get { Initialize(); return _properties!; }
        set { Initialize(); AssignOrReplace(ref _properties, value); }
    }

    /// <summary>
    /// Gets the resource ID.
    /// </summary>
    public BicepValue<ResourceIdentifier> Id
    {
        get { Initialize(); return _id!; }
    }

    /// <summary>
    /// Gets or sets the parent Microsoft Foundry (Cognitive Services) account.
    /// </summary>
    public CognitiveServicesAccount? Parent
    {
        get { Initialize(); return _parent!.Value; }
        set { Initialize(); _parent!.Value = value; }
    }

    /// <inheritdoc />
    protected override void DefineProvisionableProperties()
    {
        base.DefineProvisionableProperties();
        _name = DefineProperty<string>(nameof(Name), ["name"], isRequired: true);
        _sku = DefineModelProperty<CognitiveServicesSku>(nameof(Sku), ["sku"]);
        _properties = DefineModelProperty<ManagedComputeDeploymentProperties>(nameof(Properties), ["properties"]);
        _id = DefineProperty<ResourceIdentifier>(nameof(Id), ["id"], isOutput: true);
        _parent = DefineResource<CognitiveServicesAccount>(nameof(Parent), ["parent"], isRequired: true);
    }

    /// <summary>
    /// Creates a reference to an existing managed compute deployment.
    /// </summary>
    /// <param name="bicepIdentifier">The Bicep identifier of the resource.</param>
    /// <param name="resourceVersion">The ARM API version.</param>
    /// <returns>The existing managed compute deployment.</returns>
    public static CognitiveServicesManagedComputeDeployment FromExisting(string bicepIdentifier, string? resourceVersion = default)
        => new(bicepIdentifier, resourceVersion) { IsExistingResource = true };
}

/// <summary>
/// The <c>properties</c> of a <c>Microsoft.CognitiveServices/accounts/managedComputeDeployments</c> resource.
/// </summary>
[Experimental(FoundryManagedComputeDiagnostics.ExperimentalId, UrlFormat = FoundryManagedComputeDiagnostics.UrlFormat)]
public class ManagedComputeDeploymentProperties : ProvisionableConstruct
{
    private BicepValue<string>? _model;
    private BicepValue<string>? _deploymentTemplate;
    private BicepValue<string>? _acceleratorType;
    private BicepValue<string>? _versionUpgradeOption;
    private BicepValue<string>? _provisioningState;

    /// <summary>
    /// Gets or sets the registry model asset ID, for example <c>azureml://registries/azure-huggingface/models/{name}/versions/{version}</c>.
    /// </summary>
    public BicepValue<string> Model
    {
        get { Initialize(); return _model!; }
        set { Initialize(); _model!.Assign(value); }
    }

    /// <summary>
    /// Gets or sets the deployment template asset ID, for example <c>azureml://registries/azure-huggingface/deploymenttemplates/{template}/labels/latest</c>.
    /// </summary>
    public BicepValue<string> DeploymentTemplate
    {
        get { Initialize(); return _deploymentTemplate!; }
        set { Initialize(); _deploymentTemplate!.Assign(value); }
    }

    /// <summary>
    /// Gets or sets the accelerator type, for example <c>A100_80GB</c>. It must match the deployment template.
    /// </summary>
    public BicepValue<string> AcceleratorType
    {
        get { Initialize(); return _acceleratorType!; }
        set { Initialize(); _acceleratorType!.Assign(value); }
    }

    /// <summary>
    /// Gets or sets the version upgrade option, for example <c>OnceNewDefaultVersionAvailable</c>.
    /// </summary>
    public BicepValue<string> VersionUpgradeOption
    {
        get { Initialize(); return _versionUpgradeOption!; }
        set { Initialize(); _versionUpgradeOption!.Assign(value); }
    }

    /// <summary>
    /// Gets the provisioning state.
    /// </summary>
    public BicepValue<string> ProvisioningState
    {
        get { Initialize(); return _provisioningState!; }
    }

    /// <inheritdoc />
    protected override void DefineProvisionableProperties()
    {
        base.DefineProvisionableProperties();
        _model = DefineProperty<string>(nameof(Model), ["model"]);
        _deploymentTemplate = DefineProperty<string>(nameof(DeploymentTemplate), ["deploymentTemplate"]);
        _acceleratorType = DefineProperty<string>(nameof(AcceleratorType), ["acceleratorType"]);
        _versionUpgradeOption = DefineProperty<string>(nameof(VersionUpgradeOption), ["versionUpgradeOption"]);
        _provisioningState = DefineProperty<string>(nameof(ProvisioningState), ["provisioningState"], isOutput: true);
    }
}
