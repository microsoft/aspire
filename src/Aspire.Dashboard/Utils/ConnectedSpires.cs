// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.RegularExpressions;

namespace Aspire.Dashboard.Utils;

/// <summary>
/// Decides which apps get the Connected Spires logo cycling on the dashboard's Home page.
/// </summary>
internal static partial class ConnectedSpires
{
    public static bool IsEnabled(IDashboardClient dashboardClient) =>
        dashboardClient.IsEnabled && IsEnabledForApplicationName(dashboardClient.ApplicationName);

    // Apps that picked a name with "spire" in it opt in. The template defaults contain "spire" too, so they're
    // excluded: otherwise almost every new app would get it and it would stop being a surprise. Visual Studio
    // numbers the default name (AspireApp1, AspireApp2), and the dashboard name drops the ".AppHost" suffix.
    public static bool IsEnabledForApplicationName(string applicationName) =>
        applicationName.Contains("spire", StringComparison.OrdinalIgnoreCase)
        && !TemplateDefaultNameRegex().IsMatch(applicationName);

    [GeneratedRegex(@"^(?:(?:AspireApp|AspireStarter)\d*|AspireSingleFileHost)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TemplateDefaultNameRegex();
}
