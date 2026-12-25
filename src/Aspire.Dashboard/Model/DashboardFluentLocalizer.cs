// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Localization;
using Microsoft.FluentUI.AspNetCore.Components;

namespace Aspire.Dashboard.Model;

/// <summary>
/// Supplies text for Fluent UI's built-in component labels, such as dialog buttons, data grid empty
/// and loading content, and paginator labels. Fluent UI ships only English and resolves this text through
/// <see cref="IFluentLocalizer"/>, so the dashboard provides translations from its own resources.
/// </summary>
public sealed class DashboardFluentLocalizer(IStringLocalizer<Resources.FluentComponents> loc) : IFluentLocalizer
{
    public string this[string key, params object[] arguments]
    {
        get
        {
            var value = loc[key, arguments];

            // A Fluent UI upgrade can add keys before the dashboard resources include them.
            // Fall back to Fluent's English text instead of showing the key.
            return value.ResourceNotFound
                ? IFluentLocalizer.GetDefault(key, arguments)
                : value.Value;
        }
    }
}

public static class DashboardFluentServiceCollectionExtensions
{
    /// <summary>
    /// Adds Fluent UI services and replaces Fluent UI's English-only localizer with <see cref="DashboardFluentLocalizer"/>.
    /// </summary>
    public static IServiceCollection AddDashboardFluentUIComponents(this IServiceCollection services)
    {
        services.AddFluentUIComponents();
        services.AddLocalization();
        // Remove every registration, not just the first: calling this more than once adds Fluent's English localizer again.
        services.RemoveAll<IFluentLocalizer>();
        services.AddScoped<IFluentLocalizer, DashboardFluentLocalizer>();
        return services;
    }
}
