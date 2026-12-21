// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Dashboard.Model;

using System.Text;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.FluentUI.AspNetCore.Components;
using Icons = Microsoft.FluentUI.AspNetCore.Components.Icons;

internal static class ResourceIconHelpers
{
    /// <summary>
    /// Maps a resource to an icon, checking for custom icons first, then falling back to default icons.
    /// </summary>
    public static Icon GetIconForResource(IconResolver iconResolver, ResourceViewModel resource, IconSize desiredSize, IconVariant desiredVariant = IconVariant.Filled)
    {
        if (resource.IconSvgImageMarkup is { } imageMarkup)
        {
            // Renders as <img>, so the SVG can't run script. See CreateSvgDataUri.
            return new Icon(string.Empty, desiredVariant, desiredSize, imageMarkup);
        }

        // Check if the resource has a custom icon specified
        if (!string.IsNullOrWhiteSpace(resource.IconName))
        {
            var customIcon = iconResolver.ResolveIconName(resource.IconName, desiredSize, resource.IconVariant ?? IconVariant.Filled);
            if (customIcon != null)
            {
                return customIcon;
            }
        }

        // Fall back to default icons based on resource type
        var icon = resource.ResourceType switch
        {
            KnownResourceTypes.Executable => iconResolver.ResolveIconName("Apps", desiredSize, desiredVariant),
            KnownResourceTypes.Project => ResolveProjectIcon(iconResolver, resource, desiredSize, desiredVariant),
            KnownResourceTypes.Container => iconResolver.ResolveIconName("Box", desiredSize, desiredVariant),
            KnownResourceTypes.Parameter => iconResolver.ResolveIconName("Key", desiredSize, desiredVariant),
            KnownResourceTypes.ConnectionString => iconResolver.ResolveIconName("PlugConnectedSettings", desiredSize, desiredVariant),
            KnownResourceTypes.ExternalService => iconResolver.ResolveIconName("GlobeArrowForward", desiredSize, desiredVariant),
            string t when t.Contains("database", StringComparison.OrdinalIgnoreCase) => iconResolver.ResolveIconName("Database", desiredSize, desiredVariant),
            _ => iconResolver.ResolveIconName("SettingsCogMultiple", desiredSize, desiredVariant),
        };

        if (icon == null)
        {
            throw new InvalidOperationException($"Couldn't resolve resource icon for {resource.Name}.");
        }

        return icon;

        static Icon? ResolveProjectIcon(IconResolver iconResolver, ResourceViewModel resource, IconSize desiredSize, IconVariant desiredVariant = IconVariant.Filled)
        {
            if (resource.TryGetProjectPath(out var projectPath) && !string.IsNullOrEmpty(projectPath))
            {
                var extension = Path.GetExtension(projectPath);
                return extension?.ToLowerInvariant() switch
                {
                    ".csproj" or ".cs" => iconResolver.ResolveIconName("CodeCsRectangle", desiredSize, desiredVariant),
                    ".fsproj" => iconResolver.ResolveIconName("CodeFsRectangle", desiredSize, desiredVariant),
                    ".vbproj" => iconResolver.ResolveIconName("CodeVbRectangle", desiredSize, desiredVariant),
                    _ => iconResolver.ResolveIconName("CodeCircle", desiredSize, desiredVariant)
                };
            }

            return iconResolver.ResolveIconName("CodeCircle", desiredSize, desiredVariant);
        }
    }

    /// <summary>
    /// Converts custom icon SVG markup into a data URI that is safe to use as an image source, e.g.
    /// <c>&lt;svg xmlns="http://www.w3.org/2000/svg"/&gt;</c> becomes <c>data:image/svg+xml;base64,PHN2ZyB4bWxucz0i...</c>.
    /// </summary>
    /// <returns>The data URI, or <see langword="null"/> when there is no markup or it is too large.</returns>
    /// <remarks>
    /// The markup comes from resource metadata and is untrusted, so it is never inserted into the page. It is only
    /// rendered as an image (<c>&lt;img&gt;</c> or SVG <c>&lt;image&gt;</c>), which browsers process in secure
    /// animated mode: scripts don't run, and external resources such as other images or fonts don't load.
    /// See https://www.w3.org/TR/SVG2/conform.html#secure-animated-mode. Base64 encoding means the markup can't
    /// break out of the attribute that holds the URI, whatever characters it contains.
    /// </remarks>
    public static string? CreateSvgDataUri(string? svg)
    {
        // The AppHost already drops icons over the limit. This guards against other resource servers, and compares
        // UTF-16 chars, which are never more than UTF-8 bytes, so it never drops an icon the AppHost accepted.
        if (string.IsNullOrWhiteSpace(svg) || svg.Length > ResourceIconLimits.MaxSvgBytes)
        {
            return null;
        }

        return "data:image/svg+xml;base64," + Convert.ToBase64String(Encoding.UTF8.GetBytes(svg));
    }

    /// <summary>
    /// Creates the image markup for a custom icon's data URI, which must come from <see cref="CreateSvgDataUri"/>.
    /// </summary>
    /// <remarks>
    /// Used instead of <see cref="Icon.FromImageUrl"/>, which only sets the image's width. The height would follow the
    /// SVG's aspect ratio, so a tall icon would overflow its row. The square box here scales the icon to fit, as the
    /// resource graph does. The empty alt text marks the icon as decorative, because the resource's name is next to it.
    /// </remarks>
    public static string? CreateIconImageMarkup(string? svgDataUri)
    {
        return svgDataUri is null
            ? null
            : $"""<img src="{svgDataUri}" alt="" style="display: block; width: 100%; aspect-ratio: 1; object-fit: contain;" />""";
    }

    public static (Icon? icon, Color color) GetHealthStatusIcon(HealthStatus? healthStatus)
    {
        return healthStatus switch
        {
            HealthStatus.Healthy => (new Icons.Filled.Size16.Heart(), Color.Success),
            HealthStatus.Degraded => (new Icons.Filled.Size16.HeartBroken(), Color.Warning),
            HealthStatus.Unhealthy => (new Icons.Filled.Size16.HeartBroken(), Color.Error),
            _ => (new Icons.Regular.Size16.CircleHint(), Color.Info)
        };
    }
}
