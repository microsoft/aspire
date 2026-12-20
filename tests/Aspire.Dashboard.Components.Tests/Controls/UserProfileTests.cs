// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Security.Claims;
using Aspire.Dashboard.Components.Controls;
using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Configuration;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.FluentUI.AspNetCore.Components;

namespace Aspire.Dashboard.Components.Tests.Controls;

[TestClass]
[UseCulture("en-US")]
public class UserProfileTests : DashboardTestContext
{
    [TestMethod]
    public void AuthenticatedUser_RendersAnchoredProfilePopover()
    {
        Services.AddLogging();
        Services.AddLocalization();
        Services.AddOptions();
        Services.AddFluentUIComponents();
        Services.Configure<DashboardOptions>(options =>
        {
            options.Frontend.AuthMode = FrontendAuthMode.OpenIdConnect;
            Assert.IsTrue(options.Frontend.OpenIdConnect.TryParseOptions(out _));
        });
        FluentUISetupHelpers.SetupFluentButton(this);

        var authorizationContext = this.AddAuthorization();
        authorizationContext.SetAuthorized("Ada Lovelace");
        authorizationContext.SetClaims(
            new Claim("name", "Ada Lovelace"),
            new Claim("preferred_username", "ada@example.com"));

        var cut = Render<UserProfile>();

        var button = cut.Find(".profile-menu-button");
        var popover = cut.Find("fluent-popover-b");
        Assert.AreEqual("Ada Lovelace", button.GetAttribute("aria-label"));
        Assert.AreEqual("false", button.GetAttribute("aria-expanded"));
        Assert.AreEqual(button.Id, popover.GetAttribute("anchor-id"));
        Assert.AreEqual("false", popover.GetAttribute("opened"));

        button.Click();

        Assert.AreEqual("true", button.GetAttribute("aria-expanded"));
        Assert.AreEqual("true", popover.GetAttribute("opened"));
        Assert.AreEqual("Logged in as:", cut.Find(".profile-popover-header > span").TextContent);
        Assert.AreEqual("Ada Lovelace", cut.Find(".full-name").TextContent);
        Assert.AreEqual("ada@example.com", cut.Find(".user-id").TextContent);
        Assert.AreEqual("authentication/logout", cut.Find(".sign-out-form").GetAttribute("action"));
        Assert.AreEqual("Sign out", cut.Find(".sign-out-form fluent-button").TextContent.Trim());
    }
}