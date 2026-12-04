// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Hosting.ApplicationModel;
using Azure.Provisioning.Network;

namespace Aspire.Hosting.Azure;

/// <summary>
/// Represents an access rule configuration for an Azure Network Security Perimeter.
/// </summary>
/// <remarks>
/// Access rules control how traffic flows into and out of the network security perimeter.
/// Inbound rules specify which external sources (IP ranges, subscriptions, or service tags) can access
/// resources within the perimeter. Outbound rules specify which external destinations (FQDNs)
/// resources within the perimeter can communicate with.
/// </remarks>
[AspireDto]
public sealed class AzureNspAccessRule
{
    /// <summary>
    /// Gets or sets the name of the access rule. This name must be unique within the perimeter profile.
    /// </summary>
    public required string Name { get; set; }

    /// <summary>
    /// Gets or sets the direction of the rule.
    /// </summary>
    public required NetworkSecurityPerimeterAccessRuleDirection Direction { get; set; }

    // The list setters below coalesce null to an empty list. Polyglot SDKs (for example, Java) serialize
    // unset DTO lists as JSON null, and ATS deserialization assigns that null over the property initializer,
    // so without this an unset list would surface as a NullReferenceException during Bicep generation.

    /// <summary>
    /// Gets or initializes the list of inbound address prefixes (CIDR ranges) allowed by this rule.
    /// </summary>
    /// <remarks>
    /// Only applicable for <see cref="NetworkSecurityPerimeterAccessRuleDirection.Inbound"/> rules.
    /// </remarks>
    public List<string> AddressPrefixes { get; init => field = value ?? []; } = [];

    /// <summary>
    /// Gets or initializes the list of inbound address prefixes (CIDR ranges) <see cref="ReferenceExpression"/> values allowed by this rule.
    /// </summary>
    /// <remarks>
    /// Only applicable for <see cref="NetworkSecurityPerimeterAccessRuleDirection.Inbound"/> rules.
    /// Values are resolved at deploy time and combined with <see cref="AddressPrefixes"/>.
    /// </remarks>
    public List<ReferenceExpression> AddressPrefixReferences { get; init => field = value ?? []; } = [];

    /// <summary>
    /// Gets or initializes the list of subscription IDs allowed by this rule.
    /// </summary>
    /// <remarks>
    /// Only applicable for <see cref="NetworkSecurityPerimeterAccessRuleDirection.Inbound"/> rules.
    /// Subscription IDs should be in the format of a resource ID: <c>/subscriptions/{subscriptionId}</c>.
    /// </remarks>
    public List<string> Subscriptions { get; init => field = value ?? []; } = [];

    /// <summary>
    /// Gets or initializes the subscription resource ID <see cref="ReferenceExpression"/> values allowed by this rule.
    /// </summary>
    /// <remarks>
    /// Only applicable for <see cref="NetworkSecurityPerimeterAccessRuleDirection.Inbound"/> rules.
    /// Values are resolved at deploy time and combined with <see cref="Subscriptions"/>.
    /// </remarks>
    public List<ReferenceExpression> SubscriptionReferences { get; init => field = value ?? []; } = [];

    /// <summary>
    /// Gets or initializes the list of Azure service tags allowed by this rule.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Only applicable for <see cref="NetworkSecurityPerimeterAccessRuleDirection.Inbound"/> rules.
    /// Use the constants in <see cref="AzureServiceTags"/> (for example, <see cref="AzureServiceTags.AzureMonitor"/>)
    /// or any other service tag name supported by Network Security Perimeter inbound access rules.
    /// </para>
    /// <para>
    /// Not all service tags or associated resource types support service tag inbound rules. Azure Storage generally
    /// doesn't support them; the documented exception is Azure Storage used by Azure Databricks serverless compute.
    /// See <see href="https://learn.microsoft.com/azure/private-link/configure-network-security-perimeter-service-tag"/>
    /// for the current limitations.
    /// </para>
    /// </remarks>
    public List<string> ServiceTags { get; init => field = value ?? []; } = [];

    /// <summary>
    /// Gets or initializes the Azure service tag <see cref="ReferenceExpression"/> values allowed by this rule.
    /// </summary>
    /// <remarks>
    /// Only applicable for <see cref="NetworkSecurityPerimeterAccessRuleDirection.Inbound"/> rules.
    /// Values are resolved at deploy time and combined with <see cref="ServiceTags"/>.
    /// </remarks>
    public List<ReferenceExpression> ServiceTagReferences { get; init => field = value ?? []; } = [];

    /// <summary>
    /// Gets or initializes the list of fully qualified domain names (FQDNs) allowed by this rule.
    /// </summary>
    /// <remarks>
    /// Only applicable for <see cref="NetworkSecurityPerimeterAccessRuleDirection.Outbound"/> rules.
    /// </remarks>
    public List<string> FullyQualifiedDomainNames { get; init => field = value ?? []; } = [];

    /// <summary>
    /// Gets or initializes the fully qualified domain name <see cref="ReferenceExpression"/> values allowed by this rule.
    /// </summary>
    /// <remarks>
    /// Only applicable for <see cref="NetworkSecurityPerimeterAccessRuleDirection.Outbound"/> rules.
    /// Values are resolved at deploy time and combined with <see cref="FullyQualifiedDomainNames"/>.
    /// </remarks>
    public List<ReferenceExpression> FullyQualifiedDomainNameReferences { get; init => field = value ?? []; } = [];
}
