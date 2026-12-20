// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Tests.Shared;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Microsoft.FluentUI.AspNetCore.Components;

namespace Aspire.Dashboard.Components.Tests.Pages;

[TestClass]
[UseCulture("en-US")]
public partial class LoginTests : DashboardTestContext
{
    private readonly TestContext _testOutputHelper;

    public LoginTests(TestContext testOutputHelper)
    {
        _testOutputHelper = testOutputHelper;
    }

    [TestMethod]
    public void Initialize_LongRunningAuthStateFunc_EditContextSet()
    {
        // Arrange
        SetupLoginServices();

        // This represents a long running auth state task.
        var tcs = new TaskCompletionSource<AuthenticationState>(TaskCreationOptions.RunContinuationsAsynchronously);

        // Act
        var cut = Render(builder =>
        {
            builder.OpenComponent<FluentTooltipProvider>(0);
            builder.CloseComponent();
            builder.OpenComponent<CascadingValue<Task<AuthenticationState>>>(1);
            builder.AddAttribute(2, nameof(CascadingValue<Task<AuthenticationState>>.Value), tcs.Task);
            builder.AddAttribute(3, nameof(CascadingValue<Task<AuthenticationState>>.ChildContent), (RenderFragment)(childBuilder =>
            {
                childBuilder.OpenComponent<Components.Pages.Login>(0);
                childBuilder.CloseComponent();
            }));
            builder.CloseComponent();
        });

        var instance = cut.FindComponent<Components.Pages.Login>().Instance;
        var logger = Services.GetRequiredService<ILogger<ConsoleLogsTests>>();
        var loc = Services.GetRequiredService<IStringLocalizer<Resources.ConsoleLogs>>();

        cut.WaitForState(() => instance.EditContext != null);

        var tokenInput = cut.FindComponent<FluentTextInput>();
        Assert.AreEqual(TextInputType.Password, tokenInput.Instance.TextInputType);
        Assert.AreEqual("password", tokenInput.Find("#token-text-field").GetAttribute("type"));
        Assert.IsFalse(tokenInput.Find("fluent-text-input").HasAttribute("data-aspire-secret-input"));
    }

    [TestMethod]
    public void Submit_EmptyToken_RendersSingleValidationMessage()
    {
        SetupLoginServices();

        var cut = Render(builder =>
        {
            builder.OpenComponent<FluentTooltipProvider>(0);
            builder.CloseComponent();
            builder.OpenComponent<Components.Pages.Login>(1);
            builder.CloseComponent();
        });

        cut.Find("form").Submit();

        var validationMessage = Assert.ContainsSingle(cut.FindAll(".fluent-validation-message"));
        Assert.AreEqual("Token is required", validationMessage.TextContent.Trim());
        var tokenField = Assert.ContainsSingle(cut.FindAll("#token-field"));
        Assert.Contains("invalid", tokenField.ClassList);
    }

    private void SetupLoginServices()
    {
        JSInterop.SetupModule("/Components/Pages/Login.razor.js");

        FluentUISetupHelpers.SetupFluentAnchor(this);
        FluentUISetupHelpers.SetupFluentTextField(this);

        var loggerFactory = IntegrationTestHelpers.CreateLoggerFactory(_testOutputHelper);

        FluentUISetupHelpers.AddCommonDashboardServices(this);
        Services.AddSingleton<ILoggerFactory>(loggerFactory);
        Services.AddSingleton<IDashboardClient>(new TestDashboardClient());
    }
}
