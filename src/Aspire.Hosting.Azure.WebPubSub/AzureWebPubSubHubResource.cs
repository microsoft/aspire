// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using Aspire.Hosting.Azure;
using Azure.Provisioning.WebPubSub;

namespace Aspire.Hosting.ApplicationModel;

/// <summary>
/// Represents an Azure Web PubSub hub.
/// </summary>
/// <remarks>
/// A hub is provisioned by its own Bicep module that declares the hub as a child of the existing
/// Web PubSub service. Resources that reference the hub receive the service endpoint and hub name and
/// depend only on the service, so hub event handlers can call back into those resources:
/// the service is provisioned first, then the resources that reference the hub, then the hub.
/// </remarks>
[DebuggerDisplay("Type = {GetType().Name,nq}, Name = {Name}, Hub = {HubName}")]
public class AzureWebPubSubHubResource : AzureProvisioningResource,
    IResourceWithParent<AzureWebPubSubResource>, IResourceWithConnectionString
{
    /// <summary>
    /// Initializes a new instance of the <see cref="AzureWebPubSubHubResource"/> class.
    /// </summary>
    /// <param name="name">The name of the resource. This is also used as the name of the Azure Web PubSub hub.</param>
    /// <param name="webpubsub">The <see cref="AzureWebPubSubResource"/> that the resource belongs to.</param>
    public AzureWebPubSubHubResource(string name, AzureWebPubSubResource webpubsub) : this(name, name, webpubsub)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="AzureWebPubSubHubResource"/> class.
    /// </summary>
    /// <param name="name">The name of the resource.</param>
    /// <param name="hubName">The name of the Azure Web PubSub hub.</param>
    /// <param name="webpubsub">The <see cref="AzureWebPubSubResource"/> that the resource belongs to.</param>
    public AzureWebPubSubHubResource(string name, string hubName, AzureWebPubSubResource webpubsub)
        : base(name, AzureWebPubSubExtensions.ConfigureHubInfrastructure)
    {
        HubName = hubName ?? throw new ArgumentNullException(nameof(hubName));
        Parent = webpubsub ?? throw new ArgumentNullException(nameof(webpubsub));
    }

    /// <inheritdoc/>
    public override string ResourceTypeDisplayName => "Azure Web PubSub Hub";

    /// <summary>
    /// Gets the parent <see cref="AzureWebPubSubResource"/> of this hub.
    /// </summary>
    public AzureWebPubSubResource Parent { get; }

    /// <summary>
    /// Gets or sets the name of the Azure Web PubSub hub.
    /// </summary>
    public string HubName { get; set; }

    /// <summary>
    /// Gets the connection string template for the manifest for Azure Web PubSub.
    /// </summary>
    public ReferenceExpression ConnectionStringExpression => ReferenceExpression.Create($"{Parent.ServiceConnectionStringExpression};Hub={HubNameExpression}");

    // An existing hub can have a different name in Azure than HubName. The emulator is configured
    // with HubName, so the existing name only applies to the Azure service.
    private ReferenceExpression HubNameExpression =>
        !Parent.IsEmulator && this.TryGetLastAnnotation<ExistingAzureResourceAnnotation>(out var existing)
            ? existing.Name switch
            {
                ParameterResource parameter => ReferenceExpression.Create($"{parameter}"),
                // Read an output-backed name from this hub's module instead of the module that produced it.
                // Referencing the producer's output would make every consumer depend on that resource and
                // receive its default role assignments. An existing hub can't have event handlers, so
                // consumers can depend on the hub module without creating a deployment cycle. A hub that's
                // excluded from publishing has no module to read from, so it keeps the producer's output.
                BicepOutputReference output => this.IsExcludedFromPublish()
                    ? ReferenceExpression.Create($"{output}")
                    : ReferenceExpression.Create($"{new BicepOutputReference("name", this)}"),
                _ => ReferenceExpression.Create($"{(string)existing.Name}")
            }
            : ReferenceExpression.Create($"{HubName}");

    // Event handler URLs that reference deployed compute endpoints are resolved to the deployed
    // addresses only when publishing.
    internal bool IsPublishMode { get; set; }

    internal List<(ReferenceExpression url, string userEvents, string[]? systemEvents, UpstreamAuthSettings? auth)> EventHandlers { get; } = new();

    IEnumerable<KeyValuePair<string, ReferenceExpression>> IResourceWithConnectionString.GetConnectionProperties() =>
        Parent.CombineProperties([
            new("HubName", HubNameExpression),
        ]);
}
