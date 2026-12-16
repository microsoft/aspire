// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Components.Dialogs;
using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Configuration;
using Aspire.Dashboard.Tests;
using Aspire.Dashboard.Tests.Shared;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Xunit;

namespace Aspire.Dashboard.Components.Tests.Dialogs;

[UseCulture("es-ES")]
public partial class AIAgentsHelpTests : DashboardTestContext
{
    [Fact]
    public void StandaloneHelp_ShowsRunnableCommandWithSpanishUICulture()
    {
        AssertSpanishStandaloneHelp<AIAgentsHelp>();
    }

    private void AssertSpanishStandaloneHelp<TComponent>() where TComponent : IComponent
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
        // Use a test-owned translation so the test keeps exercising the command rewrite even when OneLoc
        // changes the Spanish wording or resets it to English, whose command is already runnable.
        // The fixture reproduces a real translation that translated the command itself.
        const string introduction = "Introducción de prueba para agentes de IA.";
        Services.AddSingleton<IStringLocalizer<Resources.Dialogs>>(new TestStringLocalizer<Resources.Dialogs>
        {
            Overrides =
            {
                [nameof(Resources.Dialogs.AIAgentsDialogStandaloneDescription)] = $"{introduction}\n\n```bash\nregistros de aspire --dashboard-url {{0}}\n```\n\n[Más información]({{1}}) · [Instalar]({{2}})"
            }
        });

        var cut = Render<TComponent>();

        var markdown = cut.Find(".markdown-container");
        Assert.Contains(introduction, markdown.TextContent);
        var command = Assert.Single(markdown.QuerySelectorAll("pre code"));
        Assert.Equal("aspire otel logs --dashboard-url https://dashboard.example/login?t=test-token", command.TextContent.TrimEnd('\r', '\n'));
    }
}
