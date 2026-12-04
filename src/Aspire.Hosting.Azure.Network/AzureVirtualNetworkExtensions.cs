// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Azure;
using Azure.Provisioning;
using Azure.Provisioning.Network;
using Azure.Provisioning.Primitives;

namespace Aspire.Hosting;

/// <summary>
/// Provides extension methods for adding Azure Virtual Network resources to the application model.
/// </summary>
public static class AzureVirtualNetworkExtensions
{
    private const int MaxSecurityRuleNameLength = 80;

    /// <summary>
    /// Adds an Azure Virtual Network resource to the application model.
    /// </summary>
    /// <param name="builder">The builder for the distributed application.</param>
    /// <param name="name">The name of the Azure Virtual Network resource.</param>
    /// <param name="addressPrefix">The address prefix for the virtual network (e.g., "10.0.0.0/16"). If null, defaults to "10.0.0.0/16".</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{AzureVirtualNetworkResource}"/>.</returns>
    /// <example>
    /// This example creates a virtual network with a subnet for private endpoints:
    /// <code>
    /// var vnet = builder.AddAzureVirtualNetwork("vnet");
    /// var subnet = vnet.AddSubnet("pe-subnet", "10.0.1.0/24");
    /// </code>
    /// </example>
    [AspireExportIgnore(Reason = "Polyglot AppHosts use the internal addAzureVirtualNetwork dispatcher export.")]
    public static IResourceBuilder<AzureVirtualNetworkResource> AddAzureVirtualNetwork(
        this IDistributedApplicationBuilder builder,
        [ResourceName] string name,
        string? addressPrefix = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(name);

        builder.AddAzureProvisioning();

        AzureVirtualNetworkResource resource = new(name, ConfigureVirtualNetwork, addressPrefix);

        return AddAzureVirtualNetworkCore(builder, resource);
    }

    /// <summary>
    /// Adds an Azure Virtual Network resource to the application model with a parameterized address prefix.
    /// </summary>
    /// <param name="builder">The builder for the distributed application.</param>
    /// <param name="name">The name of the Azure Virtual Network resource.</param>
    /// <param name="addressPrefix">The parameter resource containing the address prefix for the virtual network (e.g., "10.0.0.0/16").</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{AzureVirtualNetworkResource}"/>.</returns>
    /// <example>
    /// This example creates a virtual network with a parameterized address prefix:
    /// <code>
    /// var vnetPrefix = builder.AddParameter("vnetPrefix");
    /// var vnet = builder.AddAzureVirtualNetwork("vnet", vnetPrefix);
    /// var subnet = vnet.AddSubnet("pe-subnet", "10.0.1.0/24");
    /// </code>
    /// </example>
    [AspireExportIgnore(Reason = "Polyglot AppHosts use the internal addAzureVirtualNetwork dispatcher export.")]
    public static IResourceBuilder<AzureVirtualNetworkResource> AddAzureVirtualNetwork(
        this IDistributedApplicationBuilder builder,
        [ResourceName] string name,
        IResourceBuilder<ParameterResource> addressPrefix)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(addressPrefix);

        builder.AddAzureProvisioning();

        AzureVirtualNetworkResource resource = new(name, ConfigureVirtualNetwork, addressPrefix.Resource);

        return AddAzureVirtualNetworkCore(builder, resource);
    }

    /// <summary>
    /// Adds an Azure Virtual Network resource to the application model.
    /// </summary>
    [AspireExport("addAzureVirtualNetwork")]
    internal static IResourceBuilder<AzureVirtualNetworkResource> AddAzureVirtualNetworkForPolyglot(
        this IDistributedApplicationBuilder builder,
        [ResourceName] string name,
        [AspireUnion(typeof(string), typeof(IResourceBuilder<ParameterResource>))] object? addressPrefix = null)
    {
        return addressPrefix switch
        {
            null => AddAzureVirtualNetwork(builder, name),
            string addressPrefixValue => AddAzureVirtualNetwork(builder, name, addressPrefixValue),
            IResourceBuilder<ParameterResource> addressPrefixParameter => AddAzureVirtualNetwork(builder, name, addressPrefixParameter),
            _ => throw new ArgumentException(
                "Address prefix must be omitted, a string, or a parameter resource builder.",
                nameof(addressPrefix))
        };
    }

    private static IResourceBuilder<AzureVirtualNetworkResource> AddAzureVirtualNetworkCore(
        IDistributedApplicationBuilder builder,
        AzureVirtualNetworkResource resource)
    {
        if (builder.ExecutionContext.IsRunMode)
        {
            // In run mode, we don't want to add the resource to the builder.
            return builder.CreateResourceBuilder(resource);
        }

        return builder.AddResource(resource)
            .WithIconName("Router");
    }

    private static void ConfigureVirtualNetwork(AzureResourceInfrastructure infra)
    {
        var azureResource = (AzureVirtualNetworkResource)infra.AspireResource;

        var vnet = AzureProvisioningResource.CreateExistingOrNewProvisionableResource(infra,
            (identifier, name) =>
            {
                var resource = VirtualNetwork.FromExisting(identifier);
                resource.Name = name;
                return resource;
            },
            (infrastructure) =>
            {
                var vnet = new VirtualNetwork(infrastructure.AspireResource.GetBicepIdentifier())
                {
                    Tags = { { "aspire-resource-name", infrastructure.AspireResource.Name } }
                };

                // Set the address prefix from either the literal string or the parameter
                if (azureResource.AddressPrefix is { } addressPrefix)
                {
                    vnet.AddressSpace = new VirtualNetworkAddressSpace()
                    {
                        AddressPrefixes = { addressPrefix }
                    };
                }
                else if (azureResource.AddressPrefixParameter is { } addressPrefixParameter)
                {
                    vnet.AddressSpace = new VirtualNetworkAddressSpace()
                    {
                        AddressPrefixes = { addressPrefixParameter.AsProvisioningParameter(infrastructure) }
                    };
                }

                return vnet;
            });

        // Add subnets
        if (azureResource.Subnets.Count > 0)
        {
            // Chain subnet provisioning to ensure deployment doesn't fail
            // due to parallel creation of subnets within the VNet.
            ProvisionableResource? dependsOn = null;
            var subnets = new List<(AzureSubnetResource Resource, SubnetResource ProvisioningResource)>();
            foreach (var subnet in azureResource.Subnets)
            {
                var cdkSubnet = subnet.ToProvisioningEntity(infra, dependsOn);
                cdkSubnet.Parent = vnet;
                infra.Add(cdkSubnet);
                subnets.Add((subnet, cdkSubnet));

                dependsOn = cdkSubnet;
            }

            // Name bindings must not replace address-prefix or referenced-resource
            // parameters that another subnet registers later in the module.
            foreach (var (subnet, cdkSubnet) in subnets)
            {
                subnet.SetProvisioningName(infra, cdkSubnet, "subnetName");
            }
        }

        // Output the VNet ID for references
        infra.Add(new ProvisioningOutput("id", typeof(string))
        {
            Value = vnet.Id
        });

        // We need to output name so it can be referenced by others.
        infra.Add(new ProvisioningOutput("name", typeof(string)) { Value = vnet.Name });
    }

    /// <summary>
    /// Adds an Azure Subnet to the Virtual Network.
    /// </summary>
    /// <param name="builder">The Virtual Network resource builder.</param>
    /// <param name="name">The name of the subnet resource.</param>
    /// <param name="addressPrefix">The address prefix for the subnet (e.g., "10.0.1.0/24").</param>
    /// <param name="subnetName">The subnet name in Azure. If null, the resource name is used.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{AzureSubnetResource}"/>.</returns>
    /// <example>
    /// This example adds a subnet to a virtual network:
    /// <code>
    /// var vnet = builder.AddAzureVirtualNetwork("vnet");
    /// var subnet = vnet.AddSubnet("my-subnet", "10.0.1.0/24");
    /// </code>
    /// </example>
    [AspireExportIgnore(Reason = "Polyglot AppHosts use the internal addSubnet dispatcher export.")]
    public static IResourceBuilder<AzureSubnetResource> AddSubnet(
        this IResourceBuilder<AzureVirtualNetworkResource> builder,
        [ResourceName] string name,
        string addressPrefix,
        string? subnetName = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentException.ThrowIfNullOrEmpty(addressPrefix);

        subnetName ??= name;

        var subnet = new AzureSubnetResource(name, subnetName, addressPrefix, builder.Resource);

        return AddSubnetCore(builder, subnet);
    }

    /// <summary>
    /// Adds an Azure Subnet to the Virtual Network with a parameterized address prefix.
    /// </summary>
    /// <param name="builder">The Virtual Network resource builder.</param>
    /// <param name="name">The name of the subnet resource.</param>
    /// <param name="addressPrefix">The parameter resource containing the address prefix for the subnet (e.g., "10.0.1.0/24").</param>
    /// <param name="subnetName">The subnet name in Azure. If null, the resource name is used.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{AzureSubnetResource}"/>.</returns>
    /// <example>
    /// This example adds a subnet with a parameterized address prefix:
    /// <code>
    /// var subnetPrefix = builder.AddParameter("subnetPrefix");
    /// var vnet = builder.AddAzureVirtualNetwork("vnet");
    /// var subnet = vnet.AddSubnet("my-subnet", subnetPrefix);
    /// </code>
    /// </example>
    [AspireExportIgnore(Reason = "Polyglot AppHosts use the internal addSubnet dispatcher export.")]
    public static IResourceBuilder<AzureSubnetResource> AddSubnet(
        this IResourceBuilder<AzureVirtualNetworkResource> builder,
        [ResourceName] string name,
        IResourceBuilder<ParameterResource> addressPrefix,
        string? subnetName = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(addressPrefix);

        subnetName ??= name;

        var subnet = new AzureSubnetResource(name, subnetName, addressPrefix.Resource, builder.Resource);

        return AddSubnetCore(builder, subnet);
    }

    /// <summary>
    /// Adds an Azure Subnet to the Virtual Network with parameterized address prefix and subnet name.
    /// </summary>
    /// <param name="builder">The Virtual Network resource builder.</param>
    /// <param name="name">The name of the subnet resource.</param>
    /// <param name="addressPrefix">The parameter resource containing the address prefix for the subnet (e.g., "10.0.1.0/24").</param>
    /// <param name="subnetName">The parameter resource containing the subnet name in Azure.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{AzureSubnetResource}"/>.</returns>
    /// <example>
    /// This example adds a subnet with parameterized address prefix and subnet name:
    /// <code>
    /// var subnetName = builder.AddParameter("subnetName");
    /// var subnetPrefix = builder.AddParameter("subnetPrefix");
    /// var vnet = builder.AddAzureVirtualNetwork("vnet");
    /// var subnet = vnet.AddSubnet("my-subnet", subnetPrefix, subnetName);
    /// </code>
    /// </example>
    [AspireExportIgnore(Reason = "Polyglot app hosts use the internal addSubnet dispatcher export.")]
    public static IResourceBuilder<AzureSubnetResource> AddSubnet(
        this IResourceBuilder<AzureVirtualNetworkResource> builder,
        [ResourceName] string name,
        IResourceBuilder<ParameterResource> addressPrefix,
        IResourceBuilder<ParameterResource> subnetName)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(addressPrefix);
        ArgumentNullException.ThrowIfNull(subnetName);

        var subnet = new AzureSubnetResource(name, subnetName.Resource, addressPrefix.Resource, builder.Resource);

        return AddSubnetCore(builder, subnet);
    }

    /// <summary>
    /// Adds an Azure subnet resource to an Azure Virtual Network resource.
    /// </summary>
    [AspireExport("addSubnet")]
    internal static IResourceBuilder<AzureSubnetResource> AddSubnetForPolyglot(
        this IResourceBuilder<AzureVirtualNetworkResource> builder,
        [ResourceName] string name,
        [AspireUnion(typeof(string), typeof(IResourceBuilder<ParameterResource>))] object addressPrefix,
        [AspireUnion(typeof(string), typeof(IResourceBuilder<ParameterResource>))] object? subnetName = null)
    {
        ArgumentNullException.ThrowIfNull(addressPrefix);

        return (addressPrefix, subnetName) switch
        {
            (string prefix, null or string) => AddSubnet(builder, name, prefix, (string?)subnetName),
            (IResourceBuilder<ParameterResource> prefix, null or string) => AddSubnet(builder, name, prefix, (string?)subnetName),
            (IResourceBuilder<ParameterResource> prefix, IResourceBuilder<ParameterResource> subnetNameParameter) => AddSubnet(builder, name, prefix, subnetNameParameter),
            (string prefix, IResourceBuilder<ParameterResource> subnetNameParameter) => AddSubnetWithParameterizedName(builder, name, prefix, subnetNameParameter),
            (_, not null and not string and not IResourceBuilder<ParameterResource>) => throw new ArgumentException(
                "Subnet name must be a string or a parameter resource builder.",
                nameof(subnetName)),
            _ => throw new ArgumentException(
                "Address prefix must be a string or a parameter resource builder.",
                nameof(addressPrefix))
        };
    }

    private static IResourceBuilder<AzureSubnetResource> AddSubnetWithParameterizedName(
        IResourceBuilder<AzureVirtualNetworkResource> builder,
        string name,
        string addressPrefix,
        IResourceBuilder<ParameterResource> subnetName)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentException.ThrowIfNullOrEmpty(addressPrefix);

        return AddSubnetCore(builder, new AzureSubnetResource(name, subnetName.Resource, addressPrefix, builder.Resource));
    }

    private static IResourceBuilder<AzureSubnetResource> AddSubnetCore(
        IResourceBuilder<AzureVirtualNetworkResource> builder,
        AzureSubnetResource subnet)
    {
        builder.Resource.Subnets.Add(subnet);

        if (builder.ApplicationBuilder.ExecutionContext.IsRunMode)
        {
            // In run mode, we don't want to add the resource to the builder.
            return builder.ApplicationBuilder.CreateResourceBuilder(subnet);
        }

        return builder.ApplicationBuilder.AddResource(subnet)
            .WithIconName("Router")
            .ExcludeFromManifest();
    }

    /// <summary>
    /// Configures the resource to use the specified subnet with appropriate service delegation.
    /// </summary>
    /// <typeparam name="T">The type of resource that supports subnet delegation.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="subnet">The subnet to associate with the resource.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    /// <exception cref="InvalidOperationException">Thrown when the resource is already associated with a different delegated subnet or the subnet is delegated to a different service.</exception>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <remarks>
    /// This method automatically configures the subnet with the appropriate service delegation
    /// for the target resource type (for example, "Microsoft.App/environments" for Azure Container Apps
    /// and "Microsoft.Web/serverFarms" for Azure App Service).
    /// A resource can only be associated with one delegated subnet. Repeating the call with the same subnet is idempotent.
    /// </remarks>
    /// <example>
    /// This example configures an Azure Container App Environment to use a subnet:
    /// <code>
    /// var vnet = builder.AddAzureVirtualNetwork("vnet");
    /// var subnet = vnet.AddSubnet("aca-subnet", "10.0.0.0/23");
    ///
    /// var env = builder.AddAzureContainerAppEnvironment("env")
    ///     .WithDelegatedSubnet(subnet);
    /// </code>
    /// </example>
    [AspireExport("withSubnetDelegatedSubnet", MethodName = "withDelegatedSubnet")]
    public static IResourceBuilder<T> WithDelegatedSubnet<T>(
        this IResourceBuilder<T> builder,
        IResourceBuilder<AzureSubnetResource> subnet)
        where T : IAzureDelegatedSubnetResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(subnet);

        var target = builder.Resource;

        var subnetId = ReferenceExpression.Create($"{subnet.Resource.Id}");
        if (target.TryGetLastAnnotation<DelegatedSubnetAnnotation>(out var previousAnnotation) &&
            previousAnnotation.SubnetId.ValueExpression != subnetId.ValueExpression)
        {
            throw new InvalidOperationException(
                $"The resource '{target.Name}' is already associated with a different delegated subnet. A resource can use only one delegated subnet.");
        }

        // AzureSubnetResource emits only the last service-delegation annotation. Older annotations may
        // still be present when callers appended the public annotation directly, so only that effective
        // delegation can conflict with the target. Azure service identifiers are case-insensitive.
        var existingDelegation = subnet.Resource.Annotations
            .OfType<AzureSubnetServiceDelegationAnnotation>()
            .LastOrDefault();
        if (existingDelegation is not null
            && !string.Equals(
                existingDelegation.ServiceName,
                target.DelegatedSubnetServiceName,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"The subnet '{subnet.Resource.Name}' is already delegated to '{existingDelegation.ServiceName}' and cannot also be delegated to '{target.DelegatedSubnetServiceName}'.");
        }

        builder.WithAnnotation(
            new DelegatedSubnetAnnotation(subnetId),
            ResourceAnnotationMutationBehavior.Replace);

        // Delegate the subnet to the target's service. Routed through WithServiceDelegation so every
        // service-delegation producer shares the same last-write-wins behavior and duplicate
        // normalization, ensuring the subnet retains a single delegation annotation.
        subnet.WithServiceDelegation(target.DelegatedSubnetServiceName);

        return builder;
    }

    /// <summary>
    /// Delegates the subnet to the specified Azure service.
    /// </summary>
    /// <param name="builder">The subnet resource builder.</param>
    /// <param name="serviceName">The service name to delegate the subnet to (e.g., "Microsoft.App/environments"). See <see cref="AzureSubnetServiceDelegations"/> for well-known values.</param>
    /// <param name="name">The name of the service delegation. If not specified, defaults to <paramref name="serviceName"/>.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{AzureSubnetResource}"/> for chaining.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <remarks>
    /// Service delegation grants the specified Azure service permission to create service-specific
    /// resources in the subnet. Azure subnets can carry more than one delegation, but Aspire models a
    /// subnet with a single delegation and emits only the most recent one. Calling this multiple times,
    /// or combining it with <see cref="WithDelegatedSubnet{T}"/>, therefore replaces any previously
    /// configured delegation with the latest value (last-write-wins).
    /// </remarks>
    /// <example>
    /// This example delegates a subnet to Azure Container Instances using a well-known value from
    /// <see cref="AzureSubnetServiceDelegations"/>:
    /// <code>
    /// var vnet = builder.AddAzureVirtualNetwork("vnet");
    /// var subnet = vnet.AddSubnet("aci-subnet", "10.0.0.0/23")
    ///     .WithServiceDelegation(AzureSubnetServiceDelegations.ContainerInstances);
    /// </code>
    /// </example>
    [AspireExport]
    public static IResourceBuilder<AzureSubnetResource> WithServiceDelegation(
        this IResourceBuilder<AzureSubnetResource> builder,
        string serviceName,
        string? name = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(serviceName);

        // The delegation name defaults to the service name so callers don't have to repeat the
        // value. Validate after defaulting so an explicitly empty name is rejected here rather
        // than surfacing as an invalid (empty) delegation name at deployment time.
        name ??= serviceName;
        ArgumentException.ThrowIfNullOrEmpty(name);

        // AzureSubnetServiceDelegationAnnotation is public, so a subnet may already carry one or more
        // delegation annotations that were appended directly (for example, before this helper existed,
        // or via another producer). ResourceAnnotationMutationBehavior.Replace relies on SingleOrDefault
        // internally and throws when more than one annotation is present, so a plain Replace can't be
        // used here. Collapse any pre-existing delegations first, then append the replacement so the
        // subnet ends with exactly one delegation (last-write-wins), matching AzureSubnetResource, which
        // emits only the last delegation.
        foreach (var existing in builder.Resource.Annotations.OfType<AzureSubnetServiceDelegationAnnotation>().ToArray())
        {
            builder.Resource.Annotations.Remove(existing);
        }

        return builder.WithAnnotation(new AzureSubnetServiceDelegationAnnotation(name, serviceName));
    }

    /// <summary>
    /// Associates a NAT Gateway with the subnet.
    /// </summary>
    /// <param name="builder">The subnet resource builder.</param>
    /// <param name="natGateway">The NAT Gateway to associate with the subnet.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{AzureSubnetResource}"/> for chaining.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <remarks>
    /// A NAT Gateway provides outbound internet connectivity for resources in the subnet.
    /// A subnet can have at most one NAT Gateway.
    /// </remarks>
    /// <example>
    /// This example creates a subnet with an associated NAT Gateway:
    /// <code>
    /// var natGateway = builder.AddNatGateway("nat");
    /// var vnet = builder.AddAzureVirtualNetwork("vnet");
    /// var subnet = vnet.AddSubnet("aca-subnet", "10.0.0.0/23")
    ///     .WithNatGateway(natGateway);
    /// </code>
    /// </example>
    [AspireExport]
    public static IResourceBuilder<AzureSubnetResource> WithNatGateway(
        this IResourceBuilder<AzureSubnetResource> builder,
        IResourceBuilder<AzureNatGatewayResource> natGateway)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(natGateway);

        builder.Resource.NatGateway = natGateway.Resource;
        return builder;
    }

    /// <summary>
    /// Associates a Network Security Group with the subnet.
    /// </summary>
    /// <param name="builder">The subnet resource builder.</param>
    /// <param name="nsg">The Network Security Group to associate with the subnet.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{AzureSubnetResource}"/> for chaining.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <example>
    /// This example creates a subnet with an associated Network Security Group:
    /// <code>
    /// var nsg = builder.AddNetworkSecurityGroup("web-nsg");
    /// var vnet = builder.AddAzureVirtualNetwork("vnet");
    /// var subnet = vnet.AddSubnet("web-subnet", "10.0.1.0/24")
    ///     .WithNetworkSecurityGroup(nsg);
    /// </code>
    /// </example>
    /// <exception cref="InvalidOperationException">
    /// Thrown when the subnet already has security rules added via shorthand methods
    /// (<see cref="AllowInbound"/>, <see cref="DenyInbound"/>, <see cref="AllowOutbound"/>, <see cref="DenyOutbound"/>).
    /// Use either shorthand methods or an explicit NSG, not both.
    /// </exception>
    [AspireExport]
    public static IResourceBuilder<AzureSubnetResource> WithNetworkSecurityGroup(
        this IResourceBuilder<AzureSubnetResource> builder,
        IResourceBuilder<AzureNetworkSecurityGroupResource> nsg)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(nsg);

        if (builder.Resource.NetworkSecurityGroup is { IsImplicitlyCreated: true })
        {
            throw new InvalidOperationException(
                $"The subnet '{builder.Resource.Name}' already has an NSG created via shorthand methods. " +
                $"Calling WithNetworkSecurityGroup would replace the existing NSG and discard those rules. " +
                $"Use either shorthand methods (AllowInbound, DenyInbound, etc.) or an explicit NSG, not both.");
        }

        builder.Resource.NetworkSecurityGroup = nsg.Resource;
        return builder;
    }

    /// <summary>
    /// Adds an inbound allow rule to the subnet's Network Security Group.
    /// </summary>
    /// <param name="builder">The subnet resource builder.</param>
    /// <param name="port">The destination port range (e.g., "443", "80-443"). Defaults to "*" (any).</param>
    /// <param name="from">The source address prefix (e.g., "AzureLoadBalancer", "Internet", "10.0.0.0/8"). Defaults to "*" (any).</param>
    /// <param name="to">The destination address prefix. Defaults to "*" (any).</param>
    /// <param name="protocol">The network protocol. Defaults to <see cref="SecurityRuleProtocol.Asterisk"/> (any).</param>
    /// <param name="priority">The rule priority (100-4096). If not specified, auto-increments from 100 by 100.</param>
    /// <param name="name">The rule name. If not specified, auto-generated from parameters.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{AzureSubnetResource}"/> for chaining.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <remarks>
    /// If no Network Security Group has been associated with the subnet, one is automatically created.
    /// </remarks>
    /// <example>
    /// This example allows HTTPS traffic from the Azure Load Balancer:
    /// <code>
    /// var subnet = vnet.AddSubnet("web", "10.0.1.0/24")
    ///     .AllowInbound(port: "443", from: AzureServiceTags.AzureLoadBalancer, protocol: SecurityRuleProtocol.Tcp)
    ///     .DenyInbound(from: AzureServiceTags.Internet);
    /// </code>
    /// </example>
    [AspireExport]
    public static IResourceBuilder<AzureSubnetResource> AllowInbound(
        this IResourceBuilder<AzureSubnetResource> builder,
        string? port = null,
        string? from = null,
        string? to = null,
        SecurityRuleProtocol? protocol = null,
        int? priority = null,
        string? name = null)
    {
        return AddSecurityRuleShorthand(builder, SecurityRuleAccess.Allow, SecurityRuleDirection.Inbound, port, from, to, protocol, priority, name);
    }

    /// <summary>
    /// Adds an inbound deny rule to the subnet's Network Security Group.
    /// </summary>
    /// <param name="builder">The subnet resource builder.</param>
    /// <param name="port">The destination port range (e.g., "443", "80-443"). Defaults to "*" (any).</param>
    /// <param name="from">The source address prefix (e.g., "Internet", "VirtualNetwork", "10.0.0.0/8"). Defaults to "*" (any).</param>
    /// <param name="to">The destination address prefix. Defaults to "*" (any).</param>
    /// <param name="protocol">The network protocol. Defaults to <see cref="SecurityRuleProtocol.Asterisk"/> (any).</param>
    /// <param name="priority">The rule priority (100-4096). If not specified, auto-increments from 100 by 100.</param>
    /// <param name="name">The rule name. If not specified, auto-generated from parameters.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{AzureSubnetResource}"/> for chaining.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <remarks>
    /// If no Network Security Group has been associated with the subnet, one is automatically created.
    /// </remarks>
    [AspireExport]
    public static IResourceBuilder<AzureSubnetResource> DenyInbound(
        this IResourceBuilder<AzureSubnetResource> builder,
        string? port = null,
        string? from = null,
        string? to = null,
        SecurityRuleProtocol? protocol = null,
        int? priority = null,
        string? name = null)
    {
        return AddSecurityRuleShorthand(builder, SecurityRuleAccess.Deny, SecurityRuleDirection.Inbound, port, from, to, protocol, priority, name);
    }

    /// <summary>
    /// Adds an outbound allow rule to the subnet's Network Security Group.
    /// </summary>
    /// <param name="builder">The subnet resource builder.</param>
    /// <param name="port">The destination port range (e.g., "443", "80-443"). Defaults to "*" (any).</param>
    /// <param name="from">The source address prefix. Defaults to "*" (any).</param>
    /// <param name="to">The destination address prefix (e.g., "Internet", "VirtualNetwork"). Defaults to "*" (any).</param>
    /// <param name="protocol">The network protocol. Defaults to <see cref="SecurityRuleProtocol.Asterisk"/> (any).</param>
    /// <param name="priority">The rule priority (100-4096). If not specified, auto-increments from 100 by 100.</param>
    /// <param name="name">The rule name. If not specified, auto-generated from parameters.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{AzureSubnetResource}"/> for chaining.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <remarks>
    /// If no Network Security Group has been associated with the subnet, one is automatically created.
    /// </remarks>
    [AspireExport]
    public static IResourceBuilder<AzureSubnetResource> AllowOutbound(
        this IResourceBuilder<AzureSubnetResource> builder,
        string? port = null,
        string? from = null,
        string? to = null,
        SecurityRuleProtocol? protocol = null,
        int? priority = null,
        string? name = null)
    {
        return AddSecurityRuleShorthand(builder, SecurityRuleAccess.Allow, SecurityRuleDirection.Outbound, port, from, to, protocol, priority, name);
    }

    /// <summary>
    /// Adds an outbound deny rule to the subnet's Network Security Group.
    /// </summary>
    /// <param name="builder">The subnet resource builder.</param>
    /// <param name="port">The destination port range (e.g., "443", "80-443"). Defaults to "*" (any).</param>
    /// <param name="from">The source address prefix. Defaults to "*" (any).</param>
    /// <param name="to">The destination address prefix (e.g., "Internet", "VirtualNetwork"). Defaults to "*" (any).</param>
    /// <param name="protocol">The network protocol. Defaults to <see cref="SecurityRuleProtocol.Asterisk"/> (any).</param>
    /// <param name="priority">The rule priority (100-4096). If not specified, auto-increments from 100 by 100.</param>
    /// <param name="name">The rule name. If not specified, auto-generated from parameters.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{AzureSubnetResource}"/> for chaining.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <remarks>
    /// If no Network Security Group has been associated with the subnet, one is automatically created.
    /// </remarks>
    [AspireExport]
    public static IResourceBuilder<AzureSubnetResource> DenyOutbound(
        this IResourceBuilder<AzureSubnetResource> builder,
        string? port = null,
        string? from = null,
        string? to = null,
        SecurityRuleProtocol? protocol = null,
        int? priority = null,
        string? name = null)
    {
        return AddSecurityRuleShorthand(builder, SecurityRuleAccess.Deny, SecurityRuleDirection.Outbound, port, from, to, protocol, priority, name);
    }

    private static IResourceBuilder<AzureSubnetResource> AddSecurityRuleShorthand(
        IResourceBuilder<AzureSubnetResource> builder,
        SecurityRuleAccess access,
        SecurityRuleDirection direction,
        string? port,
        string? from,
        string? to,
        SecurityRuleProtocol? protocol,
        int? priority,
        string? name)
    {
        ArgumentNullException.ThrowIfNull(builder);

        var subnet = builder.Resource;

        // Auto-create NSG if one doesn't exist
        if (subnet.NetworkSecurityGroup is null)
        {
            var nsgName = $"{subnet.Name}-nsg";
            var nsgBuilder = builder.ApplicationBuilder.AddNetworkSecurityGroup(nsgName);
            nsgBuilder.Resource.IsImplicitlyCreated = true;
            subnet.NetworkSecurityGroup = nsgBuilder.Resource;
        }

        var nsgResource = subnet.NetworkSecurityGroup;

        // Auto-increment priority
        var resolvedPriority = priority ?? (nsgResource.SecurityRules.Count == 0
            ? 100
            : nsgResource.SecurityRules.Max(r => r.Priority) + 100);

        // Auto-generate name
        var accessStr = access == SecurityRuleAccess.Allow ? "allow" : "deny";
        var directionStr = direction == SecurityRuleDirection.Inbound ? "inbound" : "outbound";
        var resolvedName = name ?? GenerateUniqueRuleName(nsgResource, accessStr, directionStr, port, from, to);

        var rule = new AzureSecurityRule
        {
            Name = resolvedName,
            Priority = resolvedPriority,
            Direction = direction,
            Access = access,
            Protocol = protocol ?? SecurityRuleProtocol.Asterisk,
            DestinationPortRange = port ?? "*",
        };

        if (from is not null)
        {
            rule.SourceAddressPrefix = from;
        }

        if (to is not null)
        {
            rule.DestinationAddressPrefix = to;
        }

        nsgResource.Rules.Add(rule);

        return builder;
    }

    private static string GenerateUniqueRuleName(AzureNetworkSecurityGroupResource nsgResource, string access, string direction, string? port, string? from, string? to)
    {
        var baseName = GenerateRuleName(access, direction, port, from, to);

        // Check for conflicts and append an index if needed
        var candidateName = baseName;
        var index = 2;
        while (nsgResource.SecurityRules.Any(r => string.Equals(r.Name, candidateName, StringComparison.OrdinalIgnoreCase)))
        {
            if (index == 100)
            {
                throw new InvalidOperationException($"Could not generate a unique name for security rule '{baseName}'");
            }
            var suffix = $"-{index}";
            candidateName = $"{baseName[..Math.Min(baseName.Length, MaxSecurityRuleNameLength - suffix.Length)]}{suffix}";
            index++;
        }

        return candidateName;
    }

    private static string GenerateRuleName(string access, string direction, string? port, string? from, string? to)
    {
        var parts = new List<string> { access, direction };

        if (port is not null)
        {
            parts.Add(port);
        }

        if (from is not null)
        {
            parts.Add(from);
        }

        if (to is not null)
        {
            parts.Add(to);
        }

        // ARM rule names allow ASCII alphanumerics, '_', '.', and '-', but cannot end in '.' or '-'.
        // Keep CIDRs such as "10.1.1.0/24" and "2001:db8::/64" unchanged in the address properties.
        // https://learn.microsoft.com/azure/azure-resource-manager/management/resource-name-rules#microsoftnetwork
        var normalizedName = new string(string.Join("-", parts)
            .Take(MaxSecurityRuleNameLength)
            .Select(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '-' ? c : '-')
            .ToArray());

        return normalizedName.TrimEnd('.', '-');
    }
}
