// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics.CodeAnalysis;

namespace Aspire.Hosting.ApplicationModel;

/// <summary>
/// Marks a compute environment that supports deployment of individual slices.
/// </summary>
/// <remarks>
/// Opt in only when the environment can deploy individual targets without redeploying
/// other compute resources and can enforce the scoped deployment policy for dependencies.
/// </remarks>
/// <example>
/// <code>
/// environment.Annotations.Add(new SliceDeploymentSupportAnnotation(
///     [$"prepare-{environment.Name}"], [$"provision-{environment.Name}"]));
/// </code>
/// </example>
[Experimental("ASPIRESLICES001", UrlFormat = "https://aka.ms/aspire/diagnostics/{0}")]
public sealed class SliceDeploymentSupportAnnotation : IResourceAnnotation
{
    /// <summary>
    /// Opts in the environment and identifies the environment-owned steps safe to run for a slice.
    /// </summary>
    /// <param name="preparationSteps">Step names allowed during AppHost startup.</param>
    /// <param name="deploymentSteps">Step names allowed during deployment.</param>
    public SliceDeploymentSupportAnnotation(IEnumerable<string> preparationSteps, IEnumerable<string> deploymentSteps)
    {
        PreparationSteps = preparationSteps.ToHashSet(StringComparer.Ordinal);
        DeploymentSteps = deploymentSteps.ToHashSet(StringComparer.Ordinal);
    }

    internal HashSet<string> PreparationSteps { get; }
    internal HashSet<string> DeploymentSteps { get; }
}
