// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Hosting.ApplicationModel;

/// <summary>
/// Marks a compute environment that supports deployment of individual slices.
/// </summary>
/// <remarks>
/// Opt in only when the environment can deploy individual targets without redeploying
/// other compute resources and can enforce the scoped deployment policy for dependencies.
/// </remarks>
/// <param name="preparationSteps">Environment-owned step names allowed during AppHost startup.</param>
/// <param name="deploymentSteps">Environment-owned step names allowed during deployment.</param>
internal sealed class SliceDeploymentSupportAnnotation(IEnumerable<string> preparationSteps, IEnumerable<string> deploymentSteps) : IResourceAnnotation
{
    internal HashSet<string> PreparationSteps { get; } = preparationSteps.ToHashSet(StringComparer.Ordinal);
    internal HashSet<string> DeploymentSteps { get; } = deploymentSteps.ToHashSet(StringComparer.Ordinal);
}
