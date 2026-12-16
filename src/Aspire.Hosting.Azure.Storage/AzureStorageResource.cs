// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIREAZURE003 // Type is for evaluation purposes only and is subject to change or removal in future updates. Suppress this diagnostic to proceed.
#pragma warning disable ASPIREAZURE008 // Type is for evaluation purposes only and is subject to change or removal in future updates. Suppress this diagnostic to proceed.

using Aspire.Hosting.ApplicationModel;
using Azure.Provisioning;
using Azure.Provisioning.Primitives;
using Azure.Provisioning.Storage;

namespace Aspire.Hosting.Azure;

/// <summary>
/// Represents an Azure Storage resource.
/// </summary>
/// <param name="name">The name of the resource.</param>
/// <param name="configureInfrastructure">Callback to configure the Azure resources.</param>
public class AzureStorageResource(string name, Action<AzureResourceInfrastructure> configureInfrastructure)
    : AzureProvisioningResource(name, configureInfrastructure), IResourceWithEndpoints, IResourceWithAzureFunctionsConfig, IAzureNspAssociationTarget, IAzureDiagnosticSettingsTarget
{
    /// <inheritdoc/>
    public override string ResourceTypeDisplayName => "Azure Storage";

    internal const string BlobsConnectionKeyPrefix = "Aspire__Azure__Storage__Blobs";
    internal const string QueuesConnectionKeyPrefix = "Aspire__Azure__Storage__Queues";
    internal const string TablesConnectionKeyPrefix = "Aspire__Azure__Data__Tables";
    internal const string DataLakeConnectionKeyPrefix = "Aspire__Azure__Storage__Files__DataLake";

    private EndpointReference EmulatorBlobEndpoint => new(this, "blob");
    private EndpointReference EmulatorQueueEndpoint => new(this, "queue");
    private EndpointReference EmulatorTableEndpoint => new(this, "table");

    internal IResourceBuilder<AzureBlobStorageResource>? BlobStorageBuilder { get; set; }
    internal IResourceBuilder<AzureQueueStorageResource>? QueueStorageBuilder { get; set; }
    internal IResourceBuilder<AzureTableStorageResource>? TableStorageBuilder { get; set; }
    internal IResourceBuilder<AzureDataLakeStorageResource>? DataLakeStorageBuilder { get; set; }

    // Implicit parent selection for child resources (containers, queues, file systems)
    // added without an explicit parent service. Set to the first blob/queue/data-lake
    // service created via AddBlobs/AddQueues/AddDataLake, regardless of whether the
    // user chose a custom name or the default. Used so that AddBlobContainer /
    // AddQueue / AddDataLakeFileSystem don't auto-create a duplicate default-named
    // service when the user has already added their own.
    internal IResourceBuilder<AzureBlobStorageResource>? ImplicitBlobService { get; set; }
    internal IResourceBuilder<AzureQueueStorageResource>? ImplicitQueueService { get; set; }
    internal IResourceBuilder<AzureDataLakeStorageResource>? ImplicitDataLakeService { get; set; }

    internal List<AzureBlobStorageContainerResource> BlobContainers { get; } = [];

    internal List<AzureDataLakeStorageFileSystemResource> DataLakeFileSystems { get; } = [];

    internal List<AzureQueueStorageQueueResource> Queues { get; } = [];

    internal bool IsHnsEnabled { get; set; }

    /// <summary>
    /// Gets the "blobEndpoint" output reference from the bicep template for the Azure Storage resource.
    /// </summary>
    public BicepOutputReference BlobEndpoint => new("blobEndpoint", this);

    /// <summary>
    /// Gets the "queueEndpoint" output reference from the bicep template for the Azure Storage resource.
    /// </summary>
    public BicepOutputReference QueueEndpoint => new("queueEndpoint", this);

    /// <summary>
    /// Gets the "tableEndpoint" output reference from the bicep template for the Azure Storage resource.
    /// </summary>
    public BicepOutputReference TableEndpoint => new("tableEndpoint", this);

    /// <summary>
    /// Gets the "dataLakeEndpoint" output reference from the bicep template for the Azure Storage resource.
    /// </summary>
    public BicepOutputReference DataLakeEndpoint => new("dataLakeEndpoint", this);

    /// <summary>
    /// Gets the "id" output reference for the resource.
    /// </summary>
    public BicepOutputReference Id => new("id", this);

    /// <summary>
    /// Gets the "name" output reference for the resource.
    /// </summary>
    public BicepOutputReference NameOutputReference => new("name", this);

    /// <summary>
    /// Gets a value indicating whether the Azure Storage resource is running in the local emulator.
    /// </summary>
    public bool IsEmulator => this.IsContainer();

    /// <summary>
    /// Gets the connection URI expression for the blob storage service.
    /// </summary>
    /// <remarks>
    /// Format: <c>https://{host}:{port}</c> for emulator or <c>{blobEndpoint}</c> for Azure.
    /// </remarks>
    public ReferenceExpression BlobUriExpression => IsEmulator
        ? ReferenceExpression.Create($"{EmulatorBlobEndpoint.Property(EndpointProperty.Url)}")
        : ReferenceExpression.Create($"{BlobEndpoint}");

    /// <summary>
    /// Gets the connection URI expression for the data lake storage service.
    /// </summary>
    /// <remarks>
    /// Format: <c>{blobEndpoint}</c> for Azure.
    /// </remarks>
    public ReferenceExpression DataLakeUriExpression => IsEmulator
        ? throw new InvalidOperationException("Emulator currently does not support data lake.")
        : ReferenceExpression.Create($"{DataLakeEndpoint}");

    /// <summary>
    /// Gets the connection URI expression for the queue storage service.
    /// </summary>
    /// <remarks>
    /// Format: <c>https://{host}:{port}</c> for emulator or <c>{queueEndpoint}</c> for Azure.
    /// </remarks>
    public ReferenceExpression QueueUriExpression => IsEmulator
        ? ReferenceExpression.Create($"{EmulatorQueueEndpoint.Property(EndpointProperty.Url)}")
        : ReferenceExpression.Create($"{QueueEndpoint}");

    /// <summary>
    /// Gets the connection URI expression for the table storage service.
    /// </summary>
    /// <remarks>
    /// Format: <c>https://{host}:{port}</c> for emulator or <c>{tableEndpoint}</c> for Azure.
    /// </remarks>
    public ReferenceExpression TableUriExpression => IsEmulator
        ? ReferenceExpression.Create($"{EmulatorTableEndpoint.Property(EndpointProperty.Url)}")
        : ReferenceExpression.Create($"{TableEndpoint}");

    /// <summary>
    /// Gets the connection string for the Azure Storage emulator.
    /// </summary>
    /// <returns>The connection string for the Azure Storage emulator.</returns>
    internal ReferenceExpression GetEmulatorConnectionString() => IsEmulator
       ? AzureStorageEmulatorConnectionString.Create(blobEndpoint: EmulatorBlobEndpoint, queueEndpoint: EmulatorQueueEndpoint, tableEndpoint: EmulatorTableEndpoint)
       : throw new InvalidOperationException("The Azure Storage resource is not running in the local emulator.");

    internal ReferenceExpression GetTableConnectionString() => IsEmulator
        ? AzureStorageEmulatorConnectionString.Create(tableEndpoint: EmulatorTableEndpoint)
        : ReferenceExpression.Create($"{TableEndpoint}");

    internal ReferenceExpression GetQueueConnectionString() => IsEmulator
        ? AzureStorageEmulatorConnectionString.Create(queueEndpoint: EmulatorQueueEndpoint)
        : ReferenceExpression.Create($"{QueueEndpoint}");

    internal ReferenceExpression GetBlobConnectionString() => IsEmulator
        ? AzureStorageEmulatorConnectionString.Create(blobEndpoint: EmulatorBlobEndpoint)
        : ReferenceExpression.Create($"{BlobEndpoint}");

    internal ReferenceExpression GetDataLakeConnectionString() => IsEmulator
        ? throw new InvalidOperationException("Emulator currently does not support data lake.")
        : ReferenceExpression.Create($"{DataLakeEndpoint}");

    void IResourceWithAzureFunctionsConfig.ApplyAzureFunctionsConfiguration(IDictionary<string, object> target, string connectionName)
    {
        if (IsEmulator)
        {
            // Injected to support Azure Functions listener initialization.
            var connectionString = GetEmulatorConnectionString();
            target[connectionName] = connectionString;
            // Injected to support Aspire client integration for Azure Storage.
            target[$"{BlobsConnectionKeyPrefix}__{connectionName}__ConnectionString"] = connectionString;
            target[$"{QueuesConnectionKeyPrefix}__{connectionName}__ConnectionString"] = connectionString;
            target[$"{TablesConnectionKeyPrefix}__{connectionName}__ConnectionString"] = connectionString;
        }
        else
        {
            // Injected to support Azure Functions listener initialization.
            target[$"{connectionName}__blobServiceUri"] = BlobEndpoint;
            target[$"{connectionName}__queueServiceUri"] = QueueEndpoint;
            target[$"{connectionName}__tableServiceUri"] = TableEndpoint;
            target[$"{connectionName}__dataLakeServiceUri"] = DataLakeEndpoint;
            // Injected to support Aspire client integration for Azure Storage.
            target[$"{BlobsConnectionKeyPrefix}__{connectionName}__ServiceUri"] = BlobEndpoint;
            target[$"{QueuesConnectionKeyPrefix}__{connectionName}__ServiceUri"] = QueueEndpoint;
            target[$"{TablesConnectionKeyPrefix}__{connectionName}__ServiceUri"] = TableEndpoint;
            target[$"{DataLakeConnectionKeyPrefix}__{connectionName}__ServiceUri"] = DataLakeEndpoint;
        }
    }

    /// <inheritdoc/>
    public override ProvisionableResource AddAsExistingResource(AzureResourceInfrastructure infra)
    {
        var bicepIdentifier = this.GetBicepIdentifier();
        var resources = infra.GetProvisionableResources();

        // Check if a StorageAccount with the same identifier already exists
        var existingAccount = resources.OfType<StorageAccount>().SingleOrDefault(account => account.BicepIdentifier == bicepIdentifier);

        if (existingAccount is not null)
        {
            return existingAccount;
        }

        // Create and add new resource if it doesn't exist
        var account = StorageAccount.FromExisting(bicepIdentifier);

        if (!TryApplyExistingResourceAnnotation(
            this,
            infra,
            account))
        {
            account.Name = NameOutputReference.AsProvisioningParameter(infra);
        }

        infra.Add(account);
        return account;
    }

    IEnumerable<AzureDiagnosticSettingsScope> IAzureDiagnosticSettingsTarget.GetDiagnosticSettingsScopes(AzureResourceInfrastructure infrastructure)
    {
        var account = (StorageAccount)AddAsExistingResource(infrastructure);
        var resources = infrastructure.GetProvisionableResources().ToList();
        var usedIdentifiers = new HashSet<string>(resources.OfType<NamedProvisionableConstruct>().Select(r => r.BicepIdentifier), StringComparer.OrdinalIgnoreCase);

        // Resource logs are emitted by each storage service, not by the account, which only emits metrics.
        // https://learn.microsoft.com/azure/storage/blobs/monitor-blob-storage
        IReadOnlyList<string> serviceLogs = ["allLogs"];
        IReadOnlyList<string> metrics = ["Transaction"];

        // Premium block blob (and legacy blob) accounts only have a blob service, and premium file share accounts
        // only have a file service; a diagnostic setting scoped to a missing service fails the deployment.
        // https://learn.microsoft.com/azure/storage/common/storage-account-overview#types-of-storage-accounts
        // The kind is only known when the module sets it as a literal, so existing accounts are assumed to be
        // general-purpose v2 accounts.
        var kind = ((IBicepValue)account.Kind).Kind == BicepValueKind.Literal ? account.Kind.Value : StorageKind.StorageV2;
        var (hasBlobService, hasQueueAndTableServices, hasFileService) = kind switch
        {
            StorageKind.BlockBlobStorage or StorageKind.BlobStorage => (true, false, false),
            StorageKind.FileStorage => (false, false, true),
            _ => (true, true, true)
        };

        List<AzureDiagnosticSettingsScope> scopes = [new(account) { DefaultMetricCategories = metrics }];

        // Services the module doesn't declare are referenced as existing, so the deployment doesn't PUT
        // (and reset the properties of) a service that only exists implicitly on the account.
        if (hasBlobService)
        {
            AddServiceScope(resources.OfType<BlobService>().FirstOrDefault(s => ReferenceEquals(s.Parent, account))
                ?? AddService(BlobService.FromExisting(AzureStorageExtensions.GetUniqueBicepIdentifier("blobs", usedIdentifiers)), s => s.Parent = account));
        }

        if (hasQueueAndTableServices)
        {
            AddServiceScope(resources.OfType<QueueService>().FirstOrDefault(s => ReferenceEquals(s.Parent, account))
                ?? AddService(QueueService.FromExisting(AzureStorageExtensions.GetUniqueBicepIdentifier("queues", usedIdentifiers)), s => s.Parent = account));
            AddServiceScope(resources.OfType<TableService>().FirstOrDefault(s => ReferenceEquals(s.Parent, account))
                ?? AddService(TableService.FromExisting(AzureStorageExtensions.GetUniqueBicepIdentifier("tables", usedIdentifiers)), s => s.Parent = account));
        }

        if (hasFileService)
        {
            AddServiceScope(resources.OfType<FileService>().FirstOrDefault(s => ReferenceEquals(s.Parent, account))
                ?? AddService(FileService.FromExisting(AzureStorageExtensions.GetUniqueBicepIdentifier("files", usedIdentifiers)), s => s.Parent = account));
        }

        return scopes;

        void AddServiceScope(ProvisionableResource service) =>
            scopes.Add(new(service) { DefaultLogCategoryGroups = serviceLogs, DefaultMetricCategories = metrics });

        T AddService<T>(T service, Action<T> setParent) where T : ProvisionableResource
        {
            setParent(service);
            infrastructure.Add(service);
            return service;
        }
    }
}
