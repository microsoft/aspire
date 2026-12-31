// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using Aspire.Dashboard.Components;
using Aspire.Dashboard.Components.Resize;
using Aspire.Dashboard.Resources;
using Aspire.Dashboard.Utils;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Aspire.Dashboard.Components.Tests.Shared;

internal static class DashboardLocalizationTestHelpers
{
    public static IEnumerable<TheoryDataRow<string>> DashboardCultures =>
        GlobalizationHelpers.OrderedLocalizedCultures.Select(culture => new TheoryDataRow<string>(culture.Name));

    public static IEnumerable<TheoryDataRow<string, bool, bool>> ScrollPageCases =>
        from culture in GlobalizationHelpers.OrderedLocalizedCultures
        from legacy in DashboardExperienceComponents.IsLegacyAvailable ? new[] { false, true } : [false]
        from scoped in new[] { false, true }
        select new TheoryDataRow<string, bool, bool>(culture.Name, legacy, scoped);

    public static void AssertScrollToBottomLabel(BunitContext context, Type page, string path, bool legacy, bool scoped)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        context.Services.GetRequiredService<DimensionManager>().InvokeOnViewportInformationChanged(viewport);
        if (legacy)
        {
            page = page.Assembly.GetType($"Aspire.Dashboard.Components.Legacy.Pages.{page.Name}", throwOnError: true)!;
        }

        var basePath = legacy ? $"/legacy{path}" : path;
        context.Services.GetRequiredService<NavigationManager>().NavigateTo(scoped ? $"{basePath}/resource/api" : basePath);
        var cut = context.Render<DynamicComponent>(parameters => parameters
            .AddCascadingValue(viewport)
            .Add(p => p.Type, page)
            .Add(p => p.Parameters, scoped ? new Dictionary<string, object> { [nameof(Components.Pages.ConsoleLogs.ResourceName)] = "api" } : null));

        cut.WaitForAssertion(() => Assert.Equal(ControlsStrings.ScrollToBottom,
            cut.Find("aspire-scroll-to-bottom").GetAttribute("data-scroll-to-bottom-label")));
    }

    public static async Task WithCultureAsync(string cultureName, Func<Task> action)
    {
        var previousCulture = CultureInfo.CurrentCulture;
        var previousUICulture = CultureInfo.CurrentUICulture;
        var culture = CultureInfo.GetCultureInfo(cultureName);
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = culture;
            await action();
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
            CultureInfo.CurrentUICulture = previousUICulture;
        }
    }
}
