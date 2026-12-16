// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Hosting.ApplicationModel;

/// <summary>
/// Specifies how a <see cref="ConnectionStringReference"/> selects the resource view that provides the connection string.
/// </summary>
public enum ConnectionStringReferenceResolution
{
    /// <summary>
    /// Prefer the effective resource projection and fall back to the canonical owner.
    /// </summary>
    PreferEffectiveResource,

    /// <summary>
    /// Prefer the canonical owner object and fall back to the effective resource projection.
    /// </summary>
    /// <remarks>
    /// This selection does not suppress behavior that the owner's connection-string implementation intentionally
    /// forwards to its projection for compatibility.
    /// </remarks>
    PreferOwner
}

/// <summary>
/// Represents a reference to a connection string.
/// </summary>
public class ConnectionStringReference : IExpressionValue, IManifestExpressionProvider, IValueProvider, IValueWithReferences
{
    private readonly ReferenceExpression? _connectionStringExpression;

    internal ConnectionStringReference(
        IResourceWithConnectionString resource,
        bool optional,
        ConnectionStringEnvironmentVariableNames environmentVariableNames,
        string valueName,
        ReferenceExpression? connectionStringExpression) : this(resource, optional)
    {
        EnvironmentVariableNames = environmentVariableNames ?? throw new ArgumentNullException(nameof(environmentVariableNames));
        ValueName = valueName ?? throw new ArgumentNullException(nameof(valueName));
        _connectionStringExpression = connectionStringExpression;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="ConnectionStringReference"/> class.
    /// </summary>
    /// <param name="resource">The resource whose connection string is referenced.</param>
    /// <param name="optional"><see langword="true"/> to allow the connection string to be unavailable; otherwise, <see langword="false"/>.</param>
    public ConnectionStringReference(IResourceWithConnectionString resource, bool optional)
        : this(resource, optional, ConnectionStringReferenceResolution.PreferEffectiveResource)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="ConnectionStringReference"/> class.
    /// </summary>
    /// <param name="resource">The resource whose connection string is referenced.</param>
    /// <param name="optional"><see langword="true"/> to allow the connection string to be unavailable; otherwise, <see langword="false"/>.</param>
    /// <param name="resolution">The rule used to select the resource view that provides the connection string.</param>
    public ConnectionStringReference(
        IResourceWithConnectionString resource,
        bool optional,
        ConnectionStringReferenceResolution resolution)
    {
        Resource = resource ?? throw new ArgumentNullException(nameof(resource));
        Optional = optional;
        Resolution = resolution;
    }

    /// <summary>
    /// The resource that the connection string is referencing.
    /// </summary>
    public IResourceWithConnectionString Resource { get; }

    /// <summary>
    /// A flag indicating whether the connection string is optional.
    /// </summary>
    public bool Optional { get; }

    /// <summary>
    /// Gets the rule used to select the resource view that provides the connection string.
    /// </summary>
    public ConnectionStringReferenceResolution Resolution { get; }

    /// <summary>
    /// Gets the resource view that provides the connection string.
    /// </summary>
    /// <remarks>
    /// Provider selection is performed on each access so projections registered after this reference is created
    /// are still honored. Owner preference selects the canonical owner object first, but does not suppress behavior
    /// that the owner's implementation intentionally forwards to its projection for compatibility.
    /// </remarks>
    public IResourceWithConnectionString Provider =>
        Resource.GetEffectiveCapability<IResourceWithConnectionString>(
            preferOwner: Resolution is ConnectionStringReferenceResolution.PreferOwner) ??
        Resource;

    /// <summary>
    /// Gets the logical and physical environment-variable names when this reference represents
    /// a generated connection-string injection, or <see langword="null"/> for a standalone value reference.
    /// </summary>
    public ConnectionStringEnvironmentVariableNames? EnvironmentVariableNames { get; }

    /// <summary>
    /// Gets the expression for the referenced connection-string value.
    /// </summary>
    /// <remarks>
    /// Uses the connection-string expression of <see cref="Provider"/> unless the reference selects
    /// another connection-string value, such as an HTTP connection on a resource with multiple protocols.
    /// </remarks>
    public ReferenceExpression ConnectionStringExpression => _connectionStringExpression ?? Provider.ConnectionStringExpression;

    // Alias equivalence must not depend on mutable expression text or last-wins optionality.
    internal string ValueName { get; } = nameof(IResourceWithConnectionString.ConnectionStringExpression);

    // A resource can build a fresh expression on each read. Use the resource identity for its default
    // expression, except for a parameter whose expression intentionally reads the parameter itself.
    internal IValueProvider ResolutionIdentity =>
        _connectionStringExpression is null && Resource is not ConnectionStringParameterResource ? Resource : this;

    string IManifestExpressionProvider.ValueExpression => _connectionStringExpression?.ValueExpression ?? Resource.ValueExpression;

    // The referenced resource reports its selected provider's dependencies through its own references, so only an
    // explicitly selected expression needs to be listed here.
    IEnumerable<object> IValueWithReferences.References =>
        _connectionStringExpression is { } expression ? [Resource.GetOwnerOrSelf(), expression] : [Resource.GetOwnerOrSelf()];

    ValueTask<string?> IValueProvider.GetValueAsync(CancellationToken cancellationToken) =>
        _connectionStringExpression is { } expression
            ? expression.GetValueAsync(cancellationToken)
            : ((IValueProvider)Provider).GetValueAsync(cancellationToken);

    async ValueTask<string?> IValueProvider.GetValueAsync(ValueProviderContext context, CancellationToken cancellationToken)
    {
        var value = _connectionStringExpression is { } expression
            ? await expression.GetValueAsync(context, cancellationToken).ConfigureAwait(false)
            : await ((IValueProvider)Provider).GetValueAsync(context, cancellationToken).ConfigureAwait(false);
        EnsureValueAvailable(value);

        return value;
    }

    private void EnsureValueAvailable(string? value)
    {
        if (string.IsNullOrEmpty(value) && !Optional)
        {
            ThrowConnectionStringUnavailableException();
        }
    }

    internal void ThrowConnectionStringUnavailableException() => throw new DistributedApplicationException($"The connection string for the resource '{Resource.Name}' is not available.");
}
