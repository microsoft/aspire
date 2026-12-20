// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Components.Controls;
using Aspire.Dashboard.Components.Layout;
using Aspire.Dashboard.Components.Pages;
using Aspire.Dashboard.Components.Resize;
using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Configuration;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Aspire.Dashboard.Components.Tests;

[TestClass]
[UseCulture("en-US")]
public class RoutesTests : DashboardTestContext
{
    public RoutesTests()
    {
        FluentUISetupHelpers.AddCommonDashboardServices(this);
        FluentUISetupHelpers.SetupFluentAnchor(this);
        FluentUISetupHelpers.SetupFluentTextField(this);
        JSInterop.SetupModule("/Components/Pages/Login.razor.js");
        JSInterop.Setup<ViewportSize>("window.initializeWindowDimensions", _ => true).SetResult(new ViewportSize(1440, 1000));
    }

    [TestMethod]
    [DataRow("/")]
    [DataRow("/error/404")]
    [DataRow("/terminal-window/apphost/shell")]
    [DataRow("/owned-missing")]
    [DataRow("/legacy")]
    [DataRow("/legacy/owned-missing")]
    public void UnauthenticatedBrowserToken_RedirectsWithoutProtectedLayout(string route)
    {
        this.AddAuthorization().SetNotAuthorized();
        Services.GetRequiredService<IOptions<DashboardOptions>>().Value.Frontend.AuthMode = FrontendAuthMode.BrowserToken;
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo(route);

        var cut = Render<Routes>();

        cut.WaitForAssertion(() =>
        {
            var uri = new Uri(navigation.Uri);
            Assert.AreEqual("/login", uri.AbsolutePath);
            Assert.AreEqual(route, (string?)QueryHelpers.ParseQuery(uri.Query)["returnUrl"]);
            Assert.ContainsSingle(cut.FindComponents<Login>());
            Assert.IsEmpty(cut.FindComponents<MainLayout>());
            Assert.IsEmpty(cut.FindComponents<WindowLayout>());
            Assert.IsEmpty(cut.FindComponents<DashboardDialogProvider>());
        });
    }

    [TestMethod]
    [DataRow(FrontendAuthMode.OpenIdConnect)]
    [DataRow(FrontendAuthMode.Unsecured)]
    [DataRow(null)]
    public void UnauthenticatedNonBrowserToken_UsesEmptyLayoutAndLocalizedMessage(FrontendAuthMode? authMode)
    {
        this.AddAuthorization().SetNotAuthorized();
        Services.GetRequiredService<IOptions<DashboardOptions>>().Value.Frontend.AuthMode = authMode;

        var cut = Render<Routes>();

        cut.WaitForAssertion(() =>
        {
            Assert.ContainsSingle(cut.FindComponents<EmptyLayout>());
            Assert.IsEmpty(cut.FindComponents<MainLayout>());
            Assert.ContainsSingle(cut.FindComponents<DashboardNotAuthorized>());
            Assert.AreEqual("Not authorized", string.Concat(cut.FindComponent<EmptyLayout>().Nodes.Select(node => node.TextContent)).Trim());
        });
    }

    [TestMethod]
    [DataRow(FrontendAuthMode.OpenIdConnect)]
    [DataRow(FrontendAuthMode.Unsecured)]
    [DataRow(null)]
    public void UnauthenticatedNonBrowserToken_MissingRouteShowsLocalizedMessageWithoutProtectedLayout(FrontendAuthMode? authMode)
    {
        this.AddAuthorization().SetNotAuthorized();
        Services.GetRequiredService<IOptions<DashboardOptions>>().Value.Frontend.AuthMode = authMode;
        Services.GetRequiredService<NavigationManager>().NavigateTo("/owned-missing");

        var cut = Render<Routes>();

        cut.WaitForAssertion(() =>
        {
            Assert.AreEqual("Not authorized", cut.FindComponent<DashboardNotAuthorized>().Markup);
            Assert.IsEmpty(cut.FindComponents<MainLayout>());
            Assert.IsEmpty(cut.FindComponents<DashboardDialogProvider>());
        });
    }

    [TestMethod]
    public void AuthenticatedUserWithoutFrontendPolicy_DoesNotUseMainLayout()
    {
        this.AddAuthorization().SetAuthorized("test-user");
        Services.GetRequiredService<IOptions<DashboardOptions>>().Value.Frontend.AuthMode = FrontendAuthMode.OpenIdConnect;

        var cut = Render<Routes>();

        cut.WaitForAssertion(() =>
        {
            Assert.AreEqual(typeof(EmptyLayout), cut.FindComponent<AuthorizeRouteView>().Instance.DefaultLayout);
            Assert.ContainsSingle(cut.FindComponents<EmptyLayout>());
            Assert.IsEmpty(cut.FindComponents<MainLayout>());
            Assert.IsEmpty(cut.FindComponents<DashboardDialogProvider>());
        });
    }

    [TestMethod]
    [DataRow(FrontendAuthMode.BrowserToken)]
    [DataRow(FrontendAuthMode.OpenIdConnect)]
    public void PendingAuthorization_DoesNotRenderPageOrProtectedLayout(FrontendAuthMode authMode)
    {
        this.AddAuthorization().SetAuthorizing();
        Services.GetRequiredService<IOptions<DashboardOptions>>().Value.Frontend.AuthMode = authMode;

        var cut = Render<Routes>();

        cut.WaitForAssertion(() =>
        {
            Assert.ContainsSingle(cut.FindComponents<AuthorizeView>());
            Assert.IsEmpty(cut.FindComponents<AuthorizeRouteView>());
            Assert.IsEmpty(cut.FindComponents<MainLayout>());
            Assert.IsEmpty(cut.FindComponents<WindowLayout>());
        });
    }

    [TestMethod]
    public void UnauthenticatedErrorPage_UsesEmptyLayout()
    {
        this.AddAuthorization().SetNotAuthorized();
        Services.GetRequiredService<IOptions<DashboardOptions>>().Value.Frontend.AuthMode = FrontendAuthMode.BrowserToken;
        Services.GetRequiredService<NavigationManager>().NavigateTo("/error");

        var cut = Render<Routes>();

        cut.WaitForAssertion(() =>
        {
            Assert.ContainsSingle(cut.FindComponents<Error>());
            Assert.ContainsSingle(cut.FindComponents<EmptyLayout>());
            Assert.IsEmpty(cut.FindComponents<MainLayout>());
            Assert.IsEmpty(cut.FindComponents<DashboardNotAuthorized>());
        });
    }

    [TestMethod]
    public void AuthenticatedUser_UsesMainLayoutByDefaultAndPreservesAnonymousPageLayout()
    {
        var authorization = this.AddAuthorization();
        authorization.SetAuthorized("test-user");
        authorization.SetPolicies(FrontendAuthorizationDefaults.PolicyName);
        Services.GetRequiredService<IOptions<DashboardOptions>>().Value.Frontend.AuthMode = FrontendAuthMode.BrowserToken;
        Services.GetRequiredService<NavigationManager>().NavigateTo("/error");

        var cut = Render<Routes>();

        cut.WaitForAssertion(() =>
        {
            Assert.AreEqual(typeof(MainLayout), cut.FindComponent<AuthorizeRouteView>().Instance.DefaultLayout);
            Assert.ContainsSingle(cut.FindComponents<Error>());
            Assert.ContainsSingle(cut.FindComponents<EmptyLayout>());
            Assert.IsEmpty(cut.FindComponents<MainLayout>());
        });
    }
}
