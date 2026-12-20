// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Tests.Shared;
using Aspire.Dashboard.Utils;
using Aspire.Tests.Shared.DashboardModel;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.FluentUI.AspNetCore.Components;

namespace Aspire.Dashboard.Components.Tests.Model;

[TestClass]
public class DashboardCommandExecutorTests : DashboardTestContext
{
    [TestMethod]
    [DataRow("Playwright exited with code 1.\nExpected: <button>Retry</button>\nExpected: 1 > 0")]
    [DataRow("<div>Failure</div>")]
    [DataRow("<div>Failure</div><img src=\"x\" onerror=\"alert(1)\"><script>alert(1)</script>")]
    [DataRow("Already escaped: &lt;button&gt; & \"quoted\"")]
    [DataRow("Command failed")]
    [DataRow("Command failed \U0001F600")]
    [DataRow("")]
    [DataRow(null)]
    public async Task ExecuteAsyncCore_FailedCommand_RendersMessageAsPlainText(string? message)
    {
        await AssertFailureMessageAsync(message, message);
    }

    [TestMethod]
    [DataRow('&', 249)]
    [DataRow('&', 250)]
    [DataRow('&', 251)]
    [DataRow('&', 10000)]
    [DataRow('<', 249)]
    [DataRow('<', 250)]
    [DataRow('<', 251)]
    [DataRow('<', 10000)]
    public async Task ExecuteAsyncCore_FailedCommand_TruncatesPlainTextBeforeEncoding(char character, int messageLength)
    {
        var message = new string(character, messageLength);
        var expectedMessage = messageLength <= 250 ? message : message[..249] + FormatHelpers.Ellipsis;

        await AssertFailureMessageAsync(message, expectedMessage);
    }

    [TestMethod]
    [DataRow(247, true)]
    [DataRow(248, false)]
    [DataRow(249, false)]
    public async Task ExecuteAsyncCore_FailedCommand_TruncationPreservesSurrogatePairs(int prefixLength, bool includeEmoji)
    {
        var prefix = new string('a', prefixLength);
        var message = prefix + "\U0001F600" + " Additional diagnostic text";
        var expectedMessage = prefix + (includeEmoji ? "\U0001F600" : "") + FormatHelpers.Ellipsis;

        await AssertFailureMessageAsync(message, expectedMessage);
    }

    private async Task AssertFailureMessageAsync(string? message, string? expectedMessage)
    {
        var response = new ResourceCommandResponseViewModel
        {
            Kind = ResourceCommandResponseKind.Failed,
            Message = message
        };
        var dashboardClient = new TestDashboardClient(
            isEnabled: true,
            executeResourceCommand: (_, _, _, _, _) => Task.FromResult(response));
        FluentUISetupHelpers.AddCommonDashboardServices(this);
        FluentUISetupHelpers.SetupFluentUIComponents(this);
        Services.AddSingleton<IDashboardClient>(dashboardClient);
        Services.AddScoped<DashboardCommandExecutor>();

        var toasts = Render<FluentToastProvider>();
        var executor = Services.GetRequiredService<DashboardCommandExecutor>();
        var command = new CommandViewModel(
            name: "test",
            state: CommandViewModelState.Enabled,
            displayName: "Run tests",
            displayDescription: "Run tests",
            confirmationMessage: "",
            argumentInputs: [],
            isHighlighted: false,
            iconName: "",
            iconVariant: IconVariant.Regular);
        var resource = ModelTestHelpers.CreateResource(resourceName: "api", commands: [command]);

        await toasts.InvokeAsync(() => executor.ExecuteAsyncCore(resource, command, r => r.DisplayName))
            .WaitAsync(TimeSpan.FromSeconds(10));
        toasts.Render();

        var toast = Assert.ContainsSingle(toasts.FindComponents<FluentToast>());
        Assert.AreEqual(ToastIntent.Error, toast.Instance.Intent);
        if (string.IsNullOrEmpty(expectedMessage))
        {
            Assert.IsNull(toast.Instance.ChildContent);
        }
        else
        {
            var body = toast.Find($"[id=\"{toast.Instance.Id}-body\"]");
            Assert.AreEqual(expectedMessage, body.TextContent);
            Assert.IsEmpty(body.Children);
        }

        var notifications = Services.GetRequiredService<Aspire.Dashboard.Model.INotificationService>();
        Assert.AreEqual(message, Assert.ContainsSingle(notifications.GetNotifications()).Entry.Body);
        Assert.AreEqual(message, response.Message);
    }
}
