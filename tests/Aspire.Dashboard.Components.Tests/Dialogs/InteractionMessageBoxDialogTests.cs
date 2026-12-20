// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Components.Dialogs;
using Aspire.Dashboard.Components.Resize;
using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Model.Interaction;
using Aspire.DashboardService.Proto.V1;
using Aspire.Dashboard.Tests;
using Aspire.Tests.Shared;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.FluentUI.AspNetCore.Components;
using Icons = Microsoft.FluentUI.AspNetCore.Components.Icons;

namespace Aspire.Dashboard.Components.Tests.Dialogs;

[TestClass]
public sealed class InteractionMessageBoxDialogTests : DashboardTestContext
{
    [TestMethod]
    [DataRow(0, false, null)]
    [DataRow(1, true, true)]
    public async Task ActionButton_ClosesWithExpectedResult(int buttonIndex, bool expectedCancelled, bool? expectedValue)
    {
        var getCut = SetUpDialog(out var dialogService);
        var reference = await dialogService.ShowDialogAsync<InteractionMessageBoxDialog>(
            new InteractionMessageBoxContent { MarkupMessage = "Message", Intent = MessageIntent.None },
            new DialogParameters
            {
                PrimaryAction = "Continue",
                SecondaryAction = "Cancel",
                UseCustomFooter = true
            });
        var cut = getCut();

        var buttons = cut.FindAll("fluent-dialog-body [slot='action'] footer fluent-button");
        AssertEx.Collection(
            buttons,
            button => Assert.AreEqual("Continue", button.TextContent.Trim()),
            button => Assert.AreEqual("Cancel", button.TextContent.Trim()));

        await buttons[buttonIndex].ClickAsync(new MouseEventArgs());
        var result = await reference.Result;

        Assert.AreEqual(expectedCancelled, result.Cancelled);
        Assert.AreEqual(expectedValue, result.Value);
    }

    [TestMethod]
    public async Task SecondaryActionWithoutPrimary_RendersSecondaryButton()
    {
        var getCut = SetUpDialog(out var dialogService);

        await dialogService.ShowDialogAsync<InteractionMessageBoxDialog>(
            new InteractionMessageBoxContent { MarkupMessage = "Waiting", Intent = MessageIntent.None },
            new DialogParameters
            {
                PrimaryAction = string.Empty,
                SecondaryAction = "Stop waiting",
                UseCustomFooter = true
            });
        var cut = getCut();

        var button = Assert.ContainsSingle(cut.FindAll("fluent-dialog-body [slot='action'] footer fluent-button"));
        Assert.AreEqual("Stop waiting", button.TextContent.Trim());
    }

    [TestMethod]
    [DataRow(MessageIntent.None, null, Color.Default)]
    [DataRow(MessageIntent.Success, typeof(Icons.Filled.Size24.CheckmarkCircle), Color.Success)]
    [DataRow(MessageIntent.Warning, typeof(Icons.Filled.Size24.Warning), Color.Warning)]
    [DataRow(MessageIntent.Error, typeof(Icons.Filled.Size24.DismissCircle), Color.Error)]
    [DataRow(MessageIntent.Information, typeof(Icons.Filled.Size24.Info), Color.Info)]
    [DataRow(MessageIntent.Confirmation, typeof(Icons.Filled.Size24.QuestionCircle), Color.Success)]
    public async Task Intent_RendersExpectedIcon(MessageIntent intent, Type? expectedIconType, Color expectedColor)
    {
        var getCut = SetUpDialog(out var dialogService);

        await dialogService.ShowDialogAsync<InteractionMessageBoxDialog>(
            new InteractionMessageBoxContent { MarkupMessage = "Message", Intent = intent },
            new DialogParameters { UseCustomFooter = true });
        var cut = getCut();

        var icons = cut.FindComponents<FluentIcon<Icon>>()
            .Where(component => component.Instance.Class == "interaction-message-box-icon")
            .ToList();
        if (expectedIconType is null)
        {
            Assert.IsEmpty(icons);
        }
        else
        {
            var icon = Assert.ContainsSingle(icons).Instance;
            Assert.IsNotNull(icon.Value);
            Assert.AreEqual(expectedIconType, icon.Value.GetType());
            Assert.AreEqual(expectedColor, icon.Color);
        }
    }

    [TestMethod]
    public async Task MarkdownMessage_CodeBlock_RenderedInsideMarkdownContainer()
    {
        var getCut = SetUpDialog(out var dialogService);
        var markdownProcessor = InteractionMarkdownHelper.CreateProcessor(new TestStringLocalizer<Aspire.Dashboard.Resources.ControlsStrings>());
        var message = InteractionMarkdownHelper.ToHtml(markdownProcessor, """
            Docker desktop failed to start.
            ```
            at Program.Main()
            ```
            """);

        await dialogService.ShowDialogAsync<InteractionMessageBoxDialog>(
            new InteractionMessageBoxContent { MarkupMessage = message, Intent = MessageIntent.Error },
            new DialogParameters { UseCustomFooter = true });
        var cut = getCut();

        // Code block styles in markdown.css are scoped to .markdown-container.
        Assert.IsNotNull(cut.Find(".interaction-message-box-message.markdown-container .code-block .code-title"));
    }

    private Func<IRenderedComponent<IComponent>> SetUpDialog(out DashboardDialogService dialogService)
    {
        FluentUISetupHelpers.SetupDialogInfrastructure(this);
        FluentUISetupHelpers.SetupFluentButton(this);

        IRenderedComponent<IComponent>? cut = null;
        TestDialogService? testDialogService = null;
        testDialogService = new TestDialogService((content, _) =>
        {
            cut = Render<CascadingValue<IDialogInstance>>(builder =>
            {
                builder.Add(component => component.Value, testDialogService!.LastInstance!);
                builder.AddChildContent<InteractionMessageBoxDialog>(childBuilder =>
                {
                    childBuilder.Add(component => component.Content, Assert.IsExactInstanceOfType<InteractionMessageBoxContent>(content));
                });
            });
            return Task.CompletedTask;
        });
        Services.RemoveAll<IDialogService>();
        Services.AddSingleton<IDialogService>(testDialogService);

        dialogService = new DashboardDialogService(
            testDialogService,
            new TestStringLocalizer<Aspire.Dashboard.Resources.Dialogs>(),
            Services.GetRequiredService<DimensionManager>());
        return () => cut ?? throw new InvalidOperationException("The dialog was not rendered.");
    }
}
