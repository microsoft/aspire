// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Components.Controls;
using Aspire.Dashboard.Components.Tests.Shared;
using Bunit;
using Microsoft.FluentUI.AspNetCore.Components;
using Microsoft.JSInterop;

namespace Aspire.Dashboard.Components.Tests.Controls;

[TestClass]
[UseCulture("en-US")]
public class TerminalTitleTests : DashboardTestContext
{
    public TerminalTitleTests()
    {
        FluentUISetupHelpers.AddCommonDashboardServices(this);
        FluentUISetupHelpers.SetupFluentButton(this);
        TerminalSetupHelpers.SetupTerminalTitle(this);
    }

    [TestMethod]
    public void Metadata_IsRenderedAsTextAndClearsToFallback()
    {
        var cut = Render<TerminalTitle>(builder => builder
            .Add(p => p.FallbackTitle, "shell")
            .Add(p => p.State, new TerminalToolbarState
            {
                Title = "<script>title</script>",
                WorkingDirectory = "/work/<app>",
                WorkingDirectoryUri = "file://remote/work/%3Capp%3E"
            }));

        Assert.AreEqual("<script>title</script>", cut.Find(".terminal-title").TextContent);
        var button = cut.Find(".terminal-directory");
        Assert.AreEqual("/work/<app>", cut.Find(".terminal-directory-measure").TextContent);
        Assert.AreEqual("/work/<app>", button.GetAttribute("data-text"));
        Assert.AreEqual("true", button.GetAttribute("data-copybutton"));
        Assert.AreEqual(Resources.ControlsStrings.GridValueCopyToClipboard, button.GetAttribute("data-precopy"));
        Assert.AreEqual(Resources.ControlsStrings.GridValueCopied, button.GetAttribute("data-postcopy"));
        Assert.AreEqual(Resources.TerminalStrings.TerminalCopyFailed, button.GetAttribute("data-copyfailed"));
        Assert.AreEqual("polite", cut.Find(".terminal-directory-container [role=status]").GetAttribute("aria-live"));
        Assert.IsFalse(button.HasAttribute("disabled"));
        Assert.AreEqual("Copy working directory: /work/<app>", button.GetAttribute("aria-label"));
        Assert.IsEmpty(cut.FindAll("fluent-tooltip"));
        Assert.IsFalse(button.HasAttribute("title"));
        Assert.ContainsSingle(cut.FindAll(".terminal-directory .copy-icon"));
        Assert.IsEmpty(cut.FindAll("script, a"));
        cut.Render(builder => builder.Add(p => p.State, new TerminalToolbarState
        {
            WorkingDirectory = "/a longer path/with spaces/and Unicode \u03bb",
        }));
        Assert.AreEqual("/a longer path/with spaces/and Unicode \u03bb", cut.Find(".terminal-directory").GetAttribute("data-text"));
        Assert.AreEqual("/a longer path/with spaces/and Unicode \u03bb", cut.Find(".terminal-directory-measure").TextContent);
        Assert.AreEqual("Copy working directory: /a longer path/with spaces/and Unicode \u03bb", cut.Find(".terminal-directory").GetAttribute("aria-label"));
        Assert.AreSequenceEqual(button.Id, cut.Find(".terminal-directory").Id);
        cut.Render(builder => builder.Add(p => p.State, new TerminalToolbarState()));
        Assert.AreEqual("shell", cut.Find(".terminal-title").TextContent);
        Assert.IsEmpty(cut.FindAll(".terminal-directory"));
    }

    [TestMethod]
    public void Title_CopiesFullLiveTitleAndFallbackWithIndependentFeedback()
    {
        var title = "build <worker> \u03bb with a long title";
        var cut = Render<TerminalTitle>(builder => builder
            .Add(p => p.FallbackTitle, "shell")
            .Add(p => p.State, new TerminalToolbarState
            {
                Title = title,
                WorkingDirectory = "/work/app"
            }));

        var button = cut.Find(".terminal-title-button");
        var id = button.Id;
        Assert.AreNotEqual(cut.Find(".terminal-directory").Id, id);
        Assert.AreEqual(title, cut.Find(".terminal-title").TextContent);
        Assert.AreEqual(title, button.GetAttribute("data-text"));
        Assert.AreEqual("true", button.GetAttribute("data-copybutton"));
        Assert.AreEqual($"Copy terminal title: {title}", button.GetAttribute("aria-label"));
        Assert.AreEqual(Resources.ControlsStrings.GridValueCopied, button.GetAttribute("data-postcopy"));
        Assert.AreEqual(Resources.TerminalStrings.TerminalCopyFailed, button.GetAttribute("data-copyfailed"));
        Assert.AreEqual("polite", cut.Find(".terminal-title-container [role=status]").GetAttribute("aria-live"));
        Assert.ContainsSingle(button.QuerySelectorAll(".copy-icon"));
        Assert.ContainsSingle(button.QuerySelectorAll(".checkmark-icon"));
        Assert.IsFalse(button.HasAttribute("title"));
        Assert.IsFalse(button.HasAttribute("disabled"));
        Assert.IsEmpty(cut.FindAll("fluent-tooltip"));

        cut.Render(builder => builder.Add(p => p.State, new TerminalToolbarState { Title = "updated" }));
        Assert.AreEqual("updated", cut.Find(".terminal-title-button").GetAttribute("data-text"));
        Assert.AreSequenceEqual(id, cut.Find(".terminal-title-button").Id);
        cut.Render(builder => builder.Add(p => p.State, new TerminalToolbarState()));
        Assert.AreEqual("shell", cut.Find(".terminal-title-button").GetAttribute("data-text"));
        Assert.AreEqual("Copy terminal title: shell", cut.Find(".terminal-title-button").GetAttribute("aria-label"));
        cut.Render(builder => builder.Add(p => p.FallbackTitle, ""));
        Assert.IsEmpty(cut.FindAll(".terminal-title-button"));
    }

    [TestMethod]
    public void PathObserverFailure_DoesNotPreventCopyControlsFromRendering()
    {
        var module = JSInterop.SetupModule("./Components/Controls/TerminalTitle.razor.js");
        module.SetupVoid("observePath", _ => true).SetException(new JSException("Canvas unavailable"));

        var cut = Render<TerminalTitle>(builder => builder.Add(p => p.State, new TerminalToolbarState
        {
            Title = "shell",
            WorkingDirectory = "/work/app"
        }));

        Assert.AreEqual("shell", cut.Find(".terminal-title").TextContent);
        Assert.AreEqual("/work/app", cut.Find(".terminal-directory").GetAttribute("data-text"));
        Assert.ContainsSingle(i => i.Identifier == "observePath", module.Invocations);
    }

    [TestMethod]
    [DataRow("/work/app")]
    [DataRow("C:\\src\\app")]
    [DataRow("ab\U0001F680cd")]
    [DataRow("abe\u0301cd")]
    [DataRow("/")]
    public void Directory_PreservesFullMeasurementAndCopyValue(string path)
    {
        var cut = Render<TerminalTitle>(builder => builder.Add(p => p.State, new TerminalToolbarState
        {
            WorkingDirectory = path
        }));

        Assert.AreEqual(path, cut.Find(".terminal-metadata").GetAttribute("data-directory"));
        Assert.AreEqual(path, cut.Find(".terminal-directory-measure").TextContent);
        Assert.IsEmpty(cut.Find(".terminal-directory-display").TextContent);
        Assert.AreEqual(path, cut.Find(".terminal-directory").GetAttribute("data-text"));
    }

    [TestMethod]
    [DataRow("normal", 0, "0", "0%", "TerminalProgress")]
    [DataRow("normal", 10, "10", "10%", "TerminalProgress")]
    [DataRow("normal", 100, "100", "100%", "TerminalProgress")]
    [DataRow("indeterminate", null, null, "", "TerminalProgress")]
    [DataRow("error", 25, "25", "25%", "TerminalProgressError")]
    [DataRow("warning", 75, "75", "75%", "TerminalProgressWarning")]
    public void Progress_ExposesAccessibleStateAndValue(string state, int? percentage, string? expectedValue, string expectedText, string label)
    {
        var cut = Render<TerminalTitle>(builder => builder.Add(p => p.State, new TerminalToolbarState
        {
            Title = "shell", Connected = true, ProgressState = state, ProgressPercentage = percentage
        }));
        var progress = cut.Find("[role=progressbar]");
        Assert.AreEqual(expectedValue, progress.GetAttribute("aria-valuenow"));
        Assert.AreEqual(Resources.TerminalStrings.ResourceManager.GetString(label), progress.GetAttribute("aria-label"));
        var indicator = cut.Find(".terminal-icon");
        Assert.AreEqual(state, indicator.GetAttribute("data-state"));
        Assert.AreEqual(expectedValue is null ? Resources.TerminalStrings.ResourceManager.GetString(label) : expectedText, indicator.GetAttribute("data-tooltip"));
        Assert.IsEmpty(indicator.TextContent.Trim());
        Assert.AreEqual("terminal-icon", cut.Find(".terminal-metadata").Children[0].ClassName);
        Assert.AreEqual("terminal-title-container", cut.Find(".terminal-metadata").Children[1].ClassName);
        Assert.ContainsSingle(indicator.Children);
    }

    [TestMethod]
    [DataRow(true, "none")]
    [DataRow(false, "normal")]
    [DataRow(false, "indeterminate")]
    public void InactiveProgress_ShowsTerminalIcon(bool connected, string state)
    {
        var cut = Render<TerminalTitle>(builder => builder.Add(p => p.State, new TerminalToolbarState
        {
            Connected = connected, ProgressState = state, ProgressPercentage = 42
        }));
        Assert.IsEmpty(cut.FindAll("[role=progressbar]"));
        Assert.AreEqual("none", cut.Find(".terminal-icon").GetAttribute("data-state"));
        Assert.IsExactInstanceOfType<Microsoft.FluentUI.AspNetCore.Components.Icons.Regular.Size20.WindowConsole>(cut.FindComponent<FluentIcon<Icon>>().Instance.Value);
    }

    [TestMethod]
    public void ResourceIcon_ReturnsAfterProgressAndDisconnect()
    {
        var icon = new Microsoft.FluentUI.AspNetCore.Components.Icons.Regular.Size16.Database();
        var cut = Render<TerminalTitle>(builder => builder.Add(p => p.IdleIcon, icon));
        Assert.AreSame(icon, cut.FindComponent<FluentIcon<Icon>>().Instance.Value);

        cut.Render(builder => builder.Add(p => p.State, new TerminalToolbarState
        {
            Connected = true, ProgressState = "normal", ProgressPercentage = 42
        }));
        Assert.ContainsSingle(cut.FindAll("[role=progressbar]"));
        Assert.AreEqual("42%", cut.Find(".terminal-icon").GetAttribute("data-tooltip"));
        Assert.IsEmpty(cut.FindComponents<FluentIcon<Icon>>());

        cut.Render(builder => builder.Add(p => p.State, new TerminalToolbarState { Connected = true, ProgressState = "none" }));
        Assert.AreSame(icon, cut.FindComponent<FluentIcon<Icon>>().Instance.Value);
        cut.Render(builder => builder.Add(p => p.State, new TerminalToolbarState { Connected = false, ProgressState = "normal", ProgressPercentage = 42 }));
        Assert.AreSame(icon, cut.FindComponent<FluentIcon<Icon>>().Instance.Value);
        Assert.IsNull(cut.Find(".terminal-icon").GetAttribute("data-tooltip"));
    }
}
