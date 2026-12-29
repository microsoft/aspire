// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;

namespace Aspire.Hosting.ApplicationModel;

/// <summary>
/// Marks a container label as suppressed: it is removed after every <see cref="ContainerLabelCallbackAnnotation"/> has run.
/// </summary>
/// <remarks>
/// Kept separate from <see cref="ContainerLabelCallbackAnnotation"/> so suppression does not depend on call order: a callback
/// cannot see or undo it, and a label set after <c>SuppressContainerLabel</c> is still removed.
/// </remarks>
[DebuggerDisplay("Type = {GetType().Name,nq}, Name = {Name}")]
internal sealed class ContainerLabelSuppressionAnnotation(string name) : IResourceAnnotation
{
    public string Name { get; } = name;
}
