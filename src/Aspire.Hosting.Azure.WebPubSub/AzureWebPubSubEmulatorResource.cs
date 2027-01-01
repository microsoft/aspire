// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIREPROJECTIONS001 // Type is for evaluation purposes only and is subject to change or removal in future updates. Suppress this diagnostic to proceed.

using Aspire.Hosting.ApplicationModel;

namespace Aspire.Hosting.Azure;

/// <summary>
/// Wraps an <see cref="AzureWebPubSubResource"/> in a type that exposes container extension methods.
/// </summary>
/// <param name="innerResource">The inner resource used to store annotations.</param>
public class AzureWebPubSubEmulatorResource(AzureWebPubSubResource innerResource)
    : ContainerResource((innerResource ?? throw new ArgumentNullException(nameof(innerResource))).Name), IResource, IResourceWithConnectionString, IContainerProjection<AzureWebPubSubResource, AzureWebPubSubEmulatorResource>
{
    /// <inheritdoc/>
    public override string ResourceTypeDisplayName => "Azure Web PubSub Emulator";

    private readonly AzureWebPubSubResource _innerResource = innerResource;

    /// <inheritdoc/>
    public override ResourceAnnotationCollection Annotations => _innerResource.Annotations;

    ReferenceExpression IResourceWithConnectionString.ConnectionStringExpression => CreateConnectionString(_innerResource);

    internal static ReferenceExpression CreateUriExpression(AzureWebPubSubResource owner) =>
        ReferenceExpression.Create($"{owner.EmulatorEndpoint.Property(EndpointProperty.Url)}");

    internal static ReferenceExpression CreateConnectionString(AzureWebPubSubResource owner) =>
        ReferenceExpression.Create($"Endpoint={CreateUriExpression(owner)};AccessKey={AzureWebPubSubResource.EmulatorAccessKey};Version=1.0");

    internal static IEnumerable<KeyValuePair<string, ReferenceExpression>> GetConnectionProperties(AzureWebPubSubResource owner)
    {
        yield return new("Uri", CreateUriExpression(owner));
    }

    IEnumerable<KeyValuePair<string, ReferenceExpression>> IResourceWithConnectionString.GetConnectionProperties() =>
        GetConnectionProperties(_innerResource);

    /// <inheritdoc/>
    public static AzureWebPubSubEmulatorResource CreateProjection(AzureWebPubSubResource owner) => new(owner);
}
