// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Hosting.ApplicationModel;

namespace Aspire.Hosting.Azure;

/// <summary>
/// Provides extension methods for working with Azure user‑assigned identities.
/// </summary>
public static class AzureUserAssignedIdentityExtensions
{
    /// <summary>
    /// Adds an Azure user‑assigned identity resource to the application model.
    /// </summary>
    /// <param name="builder">The builder for the distributed application.</param>
    /// <param name="name">The name of the resource.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="builder"/> is null.</exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="name"/> is null or empty.</exception>
    /// <remarks>
    /// This method adds an Azure user‑assigned identity resource to the application model. It configures the
    /// infrastructure for the resource and returns a builder for the resource.
    /// The resource is added to the infrastructure only if the application is not in run mode.
    /// </remarks>
    /// <returns>A reference to the <see cref="IResourceBuilder{AzureUserAssignedIdentityResource}"/> builder.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    [AspireExport]
    public static IResourceBuilder<AzureUserAssignedIdentityResource> AddAzureUserAssignedIdentity(
        this IDistributedApplicationBuilder builder,
        string name)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(name);

        builder.AddAzureProvisioning();

        var resource = new AzureUserAssignedIdentityResource(name);
        // Don't add the resource to the infrastructure if we're in run mode.
        if (builder.ExecutionContext.IsRunMode)
        {
            return builder.CreateResourceBuilder(resource);
        }

        return builder.AddResource(resource);
    }

    /// <summary>
    /// Adds a federated identity credential to a user-assigned managed identity.
    /// </summary>
    /// <param name="builder">The builder for the user-assigned managed identity.</param>
    /// <param name="name">The name of the federated identity credential.</param>
    /// <param name="issuer">The issuer URL of the external identity provider.</param>
    /// <param name="subject">The subject claim of the external workload.</param>
    /// <param name="audience">The audience accepted in the external token. If omitted, the token-exchange audience for the target Azure cloud is used.</param>
    /// <returns>The user-assigned managed identity builder.</returns>
    /// <remarks>
    /// Azure allows up to 20 credentials per identity. Azure validates
    /// those limits and the issuer, subject, and credential name when the resource is deployed. Credentials configured
    /// through this method are created sequentially to avoid concurrent-write conflicts. When the audience is omitted,
    /// Aspire selects the audience for Azure public, US Government, or China clouds. Specify an audience explicitly
    /// when deploying to another cloud.
    ///
    /// This method can also add a credential to an identity marked as existing. In that case Aspire creates the
    /// credential resource without creating or changing the existing identity.
    /// </remarks>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="builder"/>, <paramref name="issuer"/>, or <paramref name="subject"/> is null.</exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="name"/> is null or empty, or when <paramref name="audience"/> is empty.</exception>
    /// <example>
    /// <code>
    /// builder.AddAzureUserAssignedIdentity("mi")
    ///     .WithFederatedCredential(
    ///         "azure-devops",
    ///         "https://login.microsoftonline.com/tenant/v2.0",
    ///         "/eid1/c/pub/t/org/sc/service-connection");
    /// </code>
    /// </example>
    [AspireExportIgnore(Reason = "Polyglot AppHosts use the internal withFederatedCredential export that accepts string, ParameterResource, or ReferenceExpression values.")]
    public static IResourceBuilder<AzureUserAssignedIdentityResource> WithFederatedCredential(
        this IResourceBuilder<AzureUserAssignedIdentityResource> builder,
        string name,
        string issuer,
        string subject,
        string? audience = null)
    {
        ArgumentNullException.ThrowIfNull(issuer);
        ArgumentNullException.ThrowIfNull(subject);

        return WithFederatedCredentialCore(builder, name, issuer, subject, audience);
    }

    /// <summary>
    /// Adds a federated identity credential whose issuer and subject are resolved at deployment time.
    /// </summary>
    /// <param name="builder">The builder for the user-assigned managed identity.</param>
    /// <param name="name">The name of the federated identity credential.</param>
    /// <param name="issuer">An expression that produces the issuer URL of the external identity provider.</param>
    /// <param name="subject">An expression that produces the subject claim of the external workload.</param>
    /// <param name="audience">The audience accepted in the external token. If omitted, the token-exchange audience for the target Azure cloud is used.</param>
    /// <returns>The user-assigned managed identity builder.</returns>
    /// <remarks>
    /// Use this overload when the issuer or subject is composed from parameters or other deferred values. Each
    /// expression becomes a Bicep parameter whose name is derived from the expression. See the string overload for
    /// Azure limits, audience defaults, and existing-identity behavior.
    /// </remarks>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="builder"/>, <paramref name="issuer"/>, or <paramref name="subject"/> is null.</exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="name"/> is null or empty, or when <paramref name="audience"/> is empty.</exception>
    /// <example>
    /// <code>
    /// var subject = builder.AddParameter("github-subject");
    /// builder.AddAzureUserAssignedIdentity("mi")
    ///     .WithFederatedCredential(
    ///         "github",
    ///         ReferenceExpression.Create($"https://token.actions.githubusercontent.com"),
    ///         ReferenceExpression.Create($"repo:{subject}"));
    /// </code>
    /// </example>
    [AspireExportIgnore(Reason = "Polyglot AppHosts use the internal withFederatedCredential export that accepts string, ParameterResource, or ReferenceExpression values.")]
    public static IResourceBuilder<AzureUserAssignedIdentityResource> WithFederatedCredential(
        this IResourceBuilder<AzureUserAssignedIdentityResource> builder,
        string name,
        ReferenceExpression issuer,
        ReferenceExpression subject,
        string? audience = null)
    {
        ArgumentNullException.ThrowIfNull(issuer);
        ArgumentNullException.ThrowIfNull(subject);

        return WithFederatedCredentialCore(builder, name, issuer, subject, audience);
    }

    /// <summary>
    /// Adds a federated identity credential whose issuer and subject are supplied by AppHost parameters.
    /// </summary>
    /// <param name="builder">The builder for the user-assigned managed identity.</param>
    /// <param name="name">The name of the federated identity credential.</param>
    /// <param name="issuer">The parameter that provides the issuer URL of the external identity provider.</param>
    /// <param name="subject">The parameter that provides the subject claim of the external workload.</param>
    /// <param name="audience">The audience accepted in the external token. If omitted, the token-exchange audience for the target Azure cloud is used.</param>
    /// <returns>The user-assigned managed identity builder.</returns>
    /// <remarks>
    /// Each parameter becomes a Bicep parameter with the same name, and secret parameters are emitted as secure Bicep
    /// parameters. See the string overload for Azure limits, audience defaults, and existing-identity behavior.
    /// </remarks>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="builder"/>, <paramref name="issuer"/>, or <paramref name="subject"/> is null.</exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="name"/> is null or empty, or when <paramref name="audience"/> is empty.</exception>
    /// <example>
    /// <code>
    /// var issuer = builder.AddParameter("service-connection-issuer");
    /// var subject = builder.AddParameter("service-connection-subject");
    /// builder.AddAzureUserAssignedIdentity("mi")
    ///     .WithFederatedCredential("azure-devops", issuer, subject);
    /// </code>
    /// </example>
    [AspireExportIgnore(Reason = "Polyglot AppHosts use the internal withFederatedCredential export that accepts string, ParameterResource, or ReferenceExpression values.")]
    public static IResourceBuilder<AzureUserAssignedIdentityResource> WithFederatedCredential(
        this IResourceBuilder<AzureUserAssignedIdentityResource> builder,
        string name,
        IResourceBuilder<ParameterResource> issuer,
        IResourceBuilder<ParameterResource> subject,
        string? audience = null)
    {
        ArgumentNullException.ThrowIfNull(issuer);
        ArgumentNullException.ThrowIfNull(subject);

        return WithFederatedCredentialCore(builder, name, issuer.Resource, subject.Resource, audience);
    }

    /// <summary>
    /// Adds a federated identity credential to a user-assigned managed identity.
    /// </summary>
    /// <param name="builder">The builder for the user-assigned managed identity.</param>
    /// <param name="name">The name of the federated identity credential.</param>
    /// <param name="issuer">The issuer URL as a string, parameter, or reference expression.</param>
    /// <param name="subject">The subject claim as a string, parameter, or reference expression.</param>
    /// <param name="audience">The audience accepted in the external token. If omitted, the token-exchange audience for the target Azure cloud is used.</param>
    /// <returns>The user-assigned managed identity builder.</returns>
    [AspireExport("withFederatedCredentialAzureUserAssignedIdentity", MethodName = "withFederatedCredential")]
    internal static IResourceBuilder<AzureUserAssignedIdentityResource> WithFederatedCredentialForPolyglot(
        this IResourceBuilder<AzureUserAssignedIdentityResource> builder,
        string name,
        [AspireUnion(typeof(string), typeof(ParameterResource), typeof(ReferenceExpression))] object issuer,
        [AspireUnion(typeof(string), typeof(ParameterResource), typeof(ReferenceExpression))] object subject,
        string? audience = null)
    {
        ValidateFederatedCredentialValue(issuer, nameof(issuer));
        ValidateFederatedCredentialValue(subject, nameof(subject));

        return WithFederatedCredentialCore(builder, name, issuer, subject, audience);
    }

    private static IResourceBuilder<AzureUserAssignedIdentityResource> WithFederatedCredentialCore(
        IResourceBuilder<AzureUserAssignedIdentityResource> builder,
        string name,
        object issuer,
        object subject,
        string? audience)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (audience is not null)
        {
            ArgumentException.ThrowIfNullOrEmpty(audience);
        }

        builder.Resource.FederatedCredentials.Add(new AzureUserAssignedIdentityFederatedCredential(name, issuer, subject, audience));

        return builder;
    }

    /// <summary>
    /// Attaches an existing <see cref="AzureUserAssignedIdentityResource"/> to a compute resource, 
    /// setting it as the target identity for the builder.
    /// </summary>
    /// <ats-summary>Associates an Azure user-assigned identity with a compute resource</ats-summary>
    /// <param name="builder">The builder for the <see cref="IComputeResource"/> the identity will be associated with.</param>
    /// <param name="identityResourceBuilder">The builder for the <see cref="AzureUserAssignedIdentityResource"/>.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{IComputeResource}"/> builder.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <example>
    /// <code>
    /// var identity = builder.AddAzureUserAssignedIdentity("myIdentity");
    /// var app = builder.AddDotnetProject("myApp", "../MyApp/MyApp.csproj")
    ///     .WithAzureUserAssignedIdentity(identity);
    /// </code>
    /// </example>
    [AspireExport("withUserAssignedIdentityAzureUserAssignedIdentity", MethodName = "withAzureUserAssignedIdentity")]
    public static IResourceBuilder<T> WithAzureUserAssignedIdentity<T>(
        this IResourceBuilder<T> builder,
        IResourceBuilder<AzureUserAssignedIdentityResource> identityResourceBuilder)
        where T : IComputeResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(identityResourceBuilder);

        builder.WithAnnotation(new AppIdentityAnnotation(identityResourceBuilder.Resource));

        return builder;
    }

    private static void ValidateFederatedCredentialValue(object value, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(value, parameterName);

        if (value is not (string or ParameterResource or ReferenceExpression))
        {
            throw new ArgumentException("Value must be a string, parameter, or reference expression.", parameterName);
        }
    }
}
