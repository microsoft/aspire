// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;

namespace Aspire.Hosting.ApplicationModel;

/// <summary>
/// Specifies the icon to use when displaying a resource in the dashboard.
/// </summary>
/// <param name="iconName">The name of the FluentUI icon to use.</param>
/// <param name="iconVariant">The variant of the icon (Regular or Filled).</param>
[DebuggerDisplay("Type = {GetType().Name,nq}, IconName = {IconName}, IconVariant = {IconVariant}")]
public sealed class ResourceIconAnnotation(string iconName, IconVariant iconVariant = IconVariant.Filled) : IResourceAnnotation
{
    /// <summary>
    /// Gets the name of the FluentUI icon to use for the resource.
    /// </summary>
    /// <remarks>
    /// The icon name should be a valid FluentUI icon name. 
    /// See https://aka.ms/fluentui-system-icons for available icons.
    /// </remarks>
    public string IconName { get; } = iconName ?? throw new ArgumentNullException(nameof(iconName));

    /// <summary>
    /// Gets the variant of the icon (Regular or Filled).
    /// </summary>
    public IconVariant IconVariant { get; } = iconVariant;

    /// <summary>
    /// The largest custom SVG icon file that <see cref="ResourceBuilderExtensions.WithResourceIcon{T}(IResourceBuilder{T}, string)"/> accepts, in bytes.
    /// </summary>
    /// <remarks>
    /// Icons are displayed at 16 to 48 pixels, where typical icon SVGs are a few KB. The markup of every distinct
    /// icon is sent to each dashboard connection, so a small limit keeps resource updates small.
    /// </remarks>
    internal const int MaxIconSvgBytes = 64 * 1024;

    /// <summary>
    /// Gets the custom icon as SVG markup, for example <c>&lt;svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 16 16"&gt;...&lt;/svg&gt;</c>.
    /// When set, it takes precedence over <see cref="IconName"/>.
    /// </summary>
    /// <remarks>
    /// The dashboard renders the markup as an image, so scripts, animations, and external references in it don't run.
    /// </remarks>
    public string? IconSvg { get; init; }
}