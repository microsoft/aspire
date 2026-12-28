// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Hosting.ApplicationModel;

namespace Aspire.Hosting;

internal sealed class ConnectionStringParameterResource : ParameterResource, IResourceWithConnectionString
{
    private readonly string? _environmentVariableName;

    public ConnectionStringParameterResource(string name, Func<ParameterDefault?, string> callback, string? environmentVariableName)
        : this(name, environmentVariableName, parameterDefault => new(callback(parameterDefault), null, new(KnownParameterValueSources.Code)))
    {
        ArgumentNullException.ThrowIfNull(callback);
    }

    public ConnectionStringParameterResource(string name, string? environmentVariableName, Func<ParameterDefault?, ParameterValueResult> callback) : base(name, secret: true, callback)
    {
        _environmentVariableName = environmentVariableName;

        IsConnectionString = true;
    }

    string IManifestExpressionProvider.ValueExpression => $"{{{Name}.connectionString}}";

    public string? ConnectionStringEnvironmentVariable => _environmentVariableName;

    ValueTask<string?> IResourceWithConnectionString.GetConnectionStringAsync(ValueProviderContext context, CancellationToken cancellationToken) =>
        GetValueAsync(context, cancellationToken);

    public ReferenceExpression ConnectionStringExpression =>
        ReferenceExpression.Create($"{this}");
}
