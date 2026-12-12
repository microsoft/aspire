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
/// environment.Annotations.Add(new SliceDeploymentSupportAnnotation());
/// </code>
/// </example>
[Experimental("ASPIRESLICES001", UrlFormat = "https://aka.ms/aspire/diagnostics/{0}")]
public sealed class SliceDeploymentSupportAnnotation : IResourceAnnotation;
