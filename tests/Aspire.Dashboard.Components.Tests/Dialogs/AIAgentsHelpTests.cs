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

namespace Aspire.Dashboard.Components.Tests.Dialogs;

[TestClass]
[UseCulture("es-ES")]
public partial class AIAgentsHelpTests : DashboardTestContext
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void Help_ShowsRunnableCommandWithSpanishUICulture(bool isAppHost)
    {
        AssertSpanishHelp<AIAgentsHelp>(isAppHost);
    }

    private void AssertSpanishHelp<TComponent>(bool isAppHost) where TComponent : IComponent
    {
        FluentUISetupHelpers.SetupDialogInfrastructure(this);
        JSInterop.SetupModule("/Components/Controls/MarkdownRenderer.razor.js").SetupVoid();
        Services.AddSingleton<IDashboardClient>(new TestDashboardClient(isEnabled: isAppHost));
        Services.AddOptions<DashboardOptions>().Configure(options =>
        {
            options.Frontend.EndpointUrls = "http://localhost:18888";
            options.Frontend.PublicUrl = "https://dashboard.example/";
            options.Frontend.AuthMode = FrontendAuthMode.BrowserToken;
            options.Frontend.BrowserToken = "test-token";
            options.Api.AuthMode = ApiAuthMode.ApiKey;
            Assert.IsTrue(options.Frontend.TryParseOptions(out _));
        });
        // Keep the command assertions independent of changes to the shipped Spanish translations.
        const string introduction = "Introducción de prueba para agentes de IA.";
        Services.AddSingleton<IStringLocalizer<Resources.Dialogs>>(new TestStringLocalizer<Resources.Dialogs>
        {
            Overrides =
            {
                [nameof(Resources.Dialogs.AIAgentsDialogAppHostDescription)] = $"{introduction}\n\n```bash\n{{2}}\n```\n\n[Más información]({{0}}) · [Instalar]({{1}})",
                [nameof(Resources.Dialogs.AIAgentsDialogStandaloneDescription)] = $"{introduction}\n\n```bash\n{{0}}\n```\n\n[Más información]({{1}}) · [Instalar]({{2}})"
            }
        });

        var cut = Render<TComponent>();

        var markdown = cut.Find(".markdown-container");
        Assert.Contains(introduction, markdown.TextContent);
        var command = Assert.ContainsSingle(markdown.QuerySelectorAll("pre code"));
        var expectedCommand = isAppHost
            ? "aspire agent init"
            : "aspire otel logs --dashboard-url https://dashboard.example/login?t=test-token";
        Assert.AreEqual(expectedCommand, command.TextContent.TrimEnd('\r', '\n'));
    }
}
