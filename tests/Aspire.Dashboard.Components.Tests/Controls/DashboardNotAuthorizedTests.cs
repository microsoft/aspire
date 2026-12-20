// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Components.Controls;
using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Configuration;
using Aspire.Dashboard.Utils;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Aspire.Dashboard.Components.Tests.Controls;

[TestClass]
[UseCulture("en-US")]
public class DashboardNotAuthorizedTests : DashboardTestContext
{
    public DashboardNotAuthorizedTests()
    {
        Services.AddLocalization();
    }

    [TestMethod]
    [DataRow("http://localhost/", "owned-missing?value=1", "/login", "/owned-missing?value=1")]
    [DataRow("http://localhost/aspire/nested/", "owned-missing?value=1", "/aspire/nested/login", "/aspire/nested/owned-missing?value=1")]
    [DataRow("http://localhost/aspire/nested/", "owned%20missing?value=a%2Fb&other=x%26y#details", "/aspire/nested/login", "/aspire/nested/owned%20missing?value=a%2Fb&other=x%26y#details")]
    public void Render_BrowserToken_RedirectsToLogin(string baseUri, string missingPath, string expectedLoginPath, string expectedReturnUrl)
    {
        Services.AddSingleton<IOptions<DashboardOptions>>(Options.Create(CreateDashboardOptions(FrontendAuthMode.BrowserToken)));
        var navigationManager = new TestNavigationManager(baseUri);
        Services.AddSingleton<NavigationManager>(navigationManager);
        navigationManager.NavigateTo(missingPath);

        var cut = Render<DashboardNotAuthorized>();

        Assert.AreEqual(string.Empty, cut.Markup);
        var redirectedUri = navigationManager.ToAbsoluteUri(navigationManager.Uri);
        Assert.AreEqual(new Uri(baseUri).Authority, redirectedUri.Authority);
        Assert.AreEqual(expectedLoginPath, redirectedUri.AbsolutePath);
        var returnUrl = QueryHelpers.ParseQuery(redirectedUri.Query)["returnUrl"].ToString();
        Assert.AreEqual(expectedReturnUrl, returnUrl);
        Assert.IsTrue(UrlValidationHelper.IsSafeRedirectUrl(returnUrl));
        Assert.IsTrue(navigationManager.LastNavigationOptions is { ReplaceHistoryEntry: true });
    }

    [TestMethod]
    [DataRow(FrontendAuthMode.OpenIdConnect)]
    [DataRow(FrontendAuthMode.Unsecured)]
    [DataRow(null)]
    public void Render_OtherAuthMode_ShowsNotAuthorizedWithoutRedirect(FrontendAuthMode? authMode)
    {
        Services.AddSingleton<IOptions<DashboardOptions>>(Options.Create(CreateDashboardOptions(authMode)));
        var navigationManager = Services.GetRequiredService<NavigationManager>();
        navigationManager.NavigateTo("/owned-missing");

        var cut = Render<DashboardNotAuthorized>();

        Assert.AreEqual("http://localhost/owned-missing", navigationManager.Uri);
        Assert.AreEqual("Not authorized", cut.Markup);
    }

    private static DashboardOptions CreateDashboardOptions(FrontendAuthMode? authMode)
    {
        var options = new DashboardOptions();
        options.Frontend.AuthMode = authMode;

        return options;
    }
}
