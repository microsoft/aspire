// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Hosting.ApplicationModel;

/// <summary>
/// Preserves a resource's existing startup configuration when a slice is selected.
/// </summary>
/// <remarks>
/// Added by <see cref="SliceExtensions.ExcludeFromSlices{T}(IResourceBuilder{T})"/>. It does not remove an
/// existing <see cref="ExplicitStartupAnnotation"/>.
/// </remarks>
internal sealed class ExcludeFromSliceSelectionAnnotation : IResourceAnnotation
{
}
