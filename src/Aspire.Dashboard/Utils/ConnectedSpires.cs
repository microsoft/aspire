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

    // Apps that picked a name with "spire" in it opt in. Default names contain "spire" too, so they're excluded:
    // otherwise almost every new app would get it and it would stop being a surprise. The defaults are:
    // - Visual Studio and `dotnet new`: AspireApp, numbered AspireApp1, AspireApp2, and AspireSingleFileHost.
    // - `aspire new`: the template name, for example aspire-starter, aspire-ts-cs-starter or aspire-py-empty.
    //   A "-2" style suffix can follow when the folder is taken.
    // - The dashboard: "Aspire" when no name is configured or the resource service hasn't replied yet.
    // The dashboard name drops the ".AppHost" suffix, so these match the name shown in the header.
    public static bool IsEnabledForApplicationName(string applicationName) =>
        applicationName.Contains("spire", StringComparison.OrdinalIgnoreCase)
        && !DefaultNameRegex().IsMatch(applicationName);

    [GeneratedRegex(
        @"^(?:(?:AspireApp|AspireStarter)\d*|AspireSingleFileHost|aspire(?:-(?:ts|py|go|java|rust|cs|empty|starter|apphost|servicedefaults|mstest|nunit|xunit|test))*(?:-\d+)?)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DefaultNameRegex();
}
