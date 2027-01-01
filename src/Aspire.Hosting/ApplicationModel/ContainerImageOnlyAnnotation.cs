// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIRECOMPUTE003 // Type is for evaluation purposes only and is subject to change or removal in future updates. Suppress this diagnostic to proceed.

namespace Aspire.Hosting.ApplicationModel;

/// <summary>
/// Marks a resource whose container image is built and pushed by a <see cref="ContainerImageResource"/> instead of
/// being run or deployed as a compute resource.
/// </summary>
internal sealed class ContainerImageOnlyAnnotation(ContainerImageResource image) : IResourceAnnotation
{
    public ContainerImageResource Image { get; } = image;
}
