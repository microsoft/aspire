// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Text.RegularExpressions;
using Aspire.Dashboard.Configuration;
using Aspire.Dashboard.Model.Markdown;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;

using DialogsLoc = Aspire.Dashboard.Resources.Dialogs;

namespace Aspire.Dashboard.Components.Dialogs;

/// <summary>
/// How AI coding agents can use the dashboard's telemetry. Shown in a tab of <see cref="HelpDialog"/>.
/// </summary>
public partial class AIAgentsHelp
{
    private MarkdownProcessor? _markdownProcessor;

    [Inject]
    public required IStringLocalizer<DialogsLoc> Loc { get; init; }

    [Inject]
    public required IStringLocalizer<Resources.ControlsStrings> ControlsStringsLoc { get; init; }

    [Inject]
    public required IDashboardClient DashboardClient { get; init; }

    [Inject]
    public required IOptionsMonitor<DashboardOptions> Options { get; init; }

    private const string AppHostLearnMoreUrl = "https://aka.ms/aspire/ai-agents-apphost";
    private const string StandaloneLearnMoreUrl = "https://aka.ms/aspire/dashboard-ai-standalone";
    private const string InstallCliUrl = "https://aka.ms/aspire/install-cli";

    private string Description => DashboardClient.IsEnabled
        ? string.Format(CultureInfo.CurrentCulture, Loc[nameof(DialogsLoc.AIAgentsDialogAppHostDescription)], AppHostLearnMoreUrl, InstallCliUrl)
        : FormatStandaloneDescription(Loc, GetDashboardUrl());

    internal static string FormatStandaloneDescription(IStringLocalizer<DialogsLoc> loc, string dashboardUrl)
    {
        var description = string.Format(CultureInfo.CurrentCulture, loc[nameof(DialogsLoc.AIAgentsDialogStandaloneDescription)], dashboardUrl, StandaloneLearnMoreUrl, InstallCliUrl);

        // The command in the bash block must stay runnable, but translators sometimes translate it.
        // For example, the Spanish resource renders:
        //   ```bash
        //   registros de aspire --dashboard-url http://localhost:18888
        //   ```
        // Replace only the command line so the surrounding localized prose is kept.
        var command = $"aspire otel logs --dashboard-url {dashboardUrl}";
        return StandaloneCommandLine().Replace(description, _ => command, count: 1);
    }

    [GeneratedRegex(@"(?<=^```bash\r?\n)[^\r\n]*(?=\r?\n```)", RegexOptions.Multiline)]
    private static partial Regex StandaloneCommandLine();

    private string GetDashboardUrl()
    {
        var options = Options.CurrentValue;
        var frontendEndpoints = options.Frontend.GetEndpointAddresses();
        var baseUrl = options.Frontend.PublicUrl
            ?? frontendEndpoints.FirstOrDefault(e => string.Equals(e.Scheme, "https", StringComparison.Ordinal))?.ToString()
            ?? frontendEndpoints.FirstOrDefault(e => string.Equals(e.Scheme, "http", StringComparison.Ordinal))?.ToString();

        if (baseUrl is null)
        {
            return "http://localhost:18888";
        }

        // Trim trailing slash for consistent URL building.
        baseUrl = baseUrl.TrimEnd('/');

        if (options.Api.AuthMode is ApiAuthMode.ApiKey &&
            options.Frontend.AuthMode is FrontendAuthMode.BrowserToken &&
            options.Frontend.BrowserToken is { } token)
        {
            return $"{baseUrl}/login?t={token}";
        }

        return baseUrl;
    }

    private MarkdownProcessor GetMarkdownProcessor()
    {
        return _markdownProcessor ??= new MarkdownProcessor(ControlsStringsLoc, safeUrlSchemes: MarkdownHelpers.SafeUrlSchemes, extensions: []);
    }
}
