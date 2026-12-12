// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Hosting.ApplicationModel;

/// <summary>Identifies resources that must be started manually before a slice member can start.</summary>
internal sealed record SliceBlockAnnotation(IReadOnlyList<SliceBlocker> Blockers) : IResourceAnnotation;

/// <summary>Describes a manually started dependency and how the slice member reaches it.</summary>
internal sealed record SliceBlocker(IResource Resource, bool Excluded, string Path, IResource FirstHop);
