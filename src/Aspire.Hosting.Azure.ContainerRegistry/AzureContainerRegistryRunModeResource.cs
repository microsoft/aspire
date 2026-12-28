// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Hosting.ApplicationModel;

#pragma warning disable ASPIRECOMPUTE003 // Type is for evaluation purposes only and is subject to change or removal in future updates. Suppress this diagnostic to proceed.

namespace Aspire.Hosting;

internal sealed class AzureContainerRegistryRunModeResource(string name, string endpoint)
    : ContainerRegistryResource(name, ReferenceExpression.Create($"{endpoint}"))
{
    public override string ResourceTypeDisplayName => "Azure Container Registry";
}
