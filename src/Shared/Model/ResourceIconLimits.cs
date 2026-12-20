// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Dashboard.Model;

/// <summary>
/// Limits on custom resource icons, shared by the AppHost, which sends them, and the dashboard, which renders them.
/// </summary>
internal static class ResourceIconLimits
{
    /// <summary>
    /// The largest custom SVG icon, in UTF-8 bytes.
    /// </summary>
    /// <remarks>
    /// Icons are displayed at 16 to 48 pixels, where typical icon SVGs are a few KB. The markup of every distinct
    /// icon is sent to each dashboard connection, so a small limit keeps resource updates small.
    /// </remarks>
    public const int MaxSvgBytes = 64 * 1024;
}
