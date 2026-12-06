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
        var description = loc[nameof(DialogsLoc.AIAgentsDialogStandaloneDescription)].Value;

        // Existing translations can still have a translated command in the bash block, e.g. "registros de aspire --dashboard-url {0}".
        // Discard that prefix so the localized prose can be used with the runnable command.
        description = LegacyStandaloneCommandPrefix().Replace(description, "$1");

        return string.Format(CultureInfo.CurrentCulture, description, $"aspire otel logs --dashboard-url {dashboardUrl}", StandaloneLearnMoreUrl, InstallCliUrl);
    }

    [GeneratedRegex(@"(?m)^(```bash\r?\n)[^\r\n]+(?=\{0\}\r?$)")]
    private static partial Regex LegacyStandaloneCommandPrefix();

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
