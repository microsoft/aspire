// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using Aspire.Dashboard.Components.Dialogs;
using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Configuration;
using Aspire.Dashboard.Tests.Shared;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Xunit;
using DialogsLoc = Aspire.Dashboard.Resources.Dialogs;

namespace Aspire.Dashboard.Components.Tests.Dialogs;

[UseCulture("es-ES")]
public partial class AIAgentsHelpTests : DashboardTestContext
{
    [Fact]
    public void StandaloneHelp_ShowsRunnableCommandInSpanish()
    {
        AssertSpanishStandaloneCommand<AIAgentsHelp>();
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void FormatStandaloneDescription_DropsTranslatedCommandPrefix(string newline)
    {
        var loc = new TemplateStringLocalizer($"Ver registros:{newline}```bash{newline}registros de aspire --dashboard-url {{0}}{newline}```");

        var description = AIAgentsHelp.FormatStandaloneDescription(loc, "https://dashboard.example");

        Assert.Equal(
            $"Ver registros:{newline}```bash{newline}aspire otel logs --dashboard-url https://dashboard.example{newline}```",
            description);
    }

    private void AssertSpanishStandaloneCommand<TComponent>() where TComponent : IComponent
    {
        FluentUISetupHelpers.SetupDialogInfrastructure(this);
        JSInterop.SetupModule("/Components/Controls/MarkdownRenderer.razor.js").SetupVoid();
        Services.AddSingleton<IDashboardClient>(new TestDashboardClient(isEnabled: false));
        Services.AddOptions<DashboardOptions>().Configure(options =>
        {
            options.Frontend.EndpointUrls = "http://localhost:18888";
            options.Frontend.PublicUrl = "https://dashboard.example/";
            options.Frontend.AuthMode = FrontendAuthMode.BrowserToken;
            options.Frontend.BrowserToken = "test-token";
            options.Api.AuthMode = ApiAuthMode.ApiKey;
            Assert.True(options.Frontend.TryParseOptions(out _));
        });

        var cut = Render<TComponent>();

        var markdown = cut.Find(".markdown-container");
        // Assert only the command: the prose comes from translations that OneLoc can replace at any time.
        var command = Assert.Single(markdown.QuerySelectorAll("pre code"));
        Assert.Equal("aspire otel logs --dashboard-url https://dashboard.example/login?t=test-token", command.TextContent.TrimEnd('\r', '\n'));
    }

    private sealed class TemplateStringLocalizer(string value) : IStringLocalizer<DialogsLoc>
    {
        public LocalizedString this[string name] => new(name, value);
        public LocalizedString this[string name, params object[] arguments] => new(name, string.Format(CultureInfo.CurrentCulture, value, arguments));
        public IEnumerable<LocalizedString> GetAllStrings(bool includeParentCultures) => [];
    }
}
