// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Immutable;
using Aspire.Dashboard.Components.Controls;
using Aspire.Dashboard.Components.Dialogs;
using Aspire.Dashboard.Components.Resize;
using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Otlp.Storage;
using Aspire.Dashboard.Tests;
using Aspire.Dashboard.Utils;
using Aspire.Tests.Shared;
using Aspire.Tests.Shared.Telemetry;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web.Virtualization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.FluentUI.AspNetCore.Components;
using Microsoft.JSInterop;

namespace Aspire.Dashboard.Components.Tests.Controls;

[TestClass]
public class TextVisualizerDialogTests : DashboardTestContext
{
    [TestMethod]
    [DataRow(DashboardUIHelpers.PlaintextFormat)]
    [DataRow(DashboardUIHelpers.JsonFormat)]
    [DataRow(DashboardUIHelpers.SqlFormat)]
    public async Task Render_TextVisualizerDialog_WordWrapTogglePreservesContentAndFormatAsync(string format)
    {
        const string text = """{"query":"SELECT 1"}""";
        var getCut = SetUpDialog(out var dialogService);
        var content = new TextVisualizerDialogViewModel(text, "Text", false, FixedFormat: format);
        await dialogService.ShowDialogAsync<TextVisualizerDialog>(content, new DialogParameters());
        var cut = getCut();
        var formattedText = cut.FindComponent<TextVisualizer>().Instance.ViewModel.FormattedText;
        Assert.IsFalse(cut.FindComponent<TextVisualizer>().Instance.NoWrap);
        var wrapButton = cut.Find(".text-visualizer-word-wrap");
        Assert.AreEqual(Aspire.Dashboard.Resources.Dialogs.TextVisualizerWordWrapOff, wrapButton.GetAttribute("aria-label"));
        Assert.AreEqual("false", wrapButton.GetAttribute("aria-pressed"));

        cut.Find(".text-visualizer-word-wrap").Click();
        Assert.IsTrue(cut.FindComponent<TextVisualizer>().Instance.NoWrap);
        Assert.AreEqual("true", cut.Find(".text-visualizer-word-wrap").GetAttribute("aria-pressed"));
        Assert.ContainsSingle(cut.FindAll(".log-container.text-visualizer-no-wrap"));
        Assert.AreEqual(formattedText.ReplaceLineEndings("\n"), cut.Find("[data-copybutton='true']").GetAttribute("data-text"));

        cut.FindComponent<TextVisualizerDialog>().Render(parameters => parameters.Add(p => p.Content, content));
        Assert.IsTrue(cut.FindComponent<TextVisualizer>().Instance.NoWrap);
        Assert.AreEqual(format, cut.FindComponent<TextVisualizer>().Instance.ViewModel.FormatKind);

        cut.Find(".text-visualizer-word-wrap").Click();
        Assert.IsFalse(cut.FindComponent<TextVisualizer>().Instance.NoWrap);
        Assert.AreEqual("false", cut.Find(".text-visualizer-word-wrap").GetAttribute("aria-pressed"));
        Assert.AreEqual(formattedText, cut.FindComponent<TextVisualizer>().Instance.ViewModel.FormattedText);
    }

    [TestMethod]
    public async Task Render_TextVisualizerDialog_WordWrapCanBeDisabledBeforeRevealingSecretAsync()
    {
        var getCut = SetUpDialog(out var dialogService);
        await dialogService.ShowDialogAsync<TextVisualizerDialog>(
            new TextVisualizerDialogViewModel("Text", "Text", ContainsSecret: true), new DialogParameters());
        var cut = getCut();

        var wrapButton = cut.Find(".text-visualizer-word-wrap");
        Assert.AreEqual("false", wrapButton.GetAttribute("aria-pressed"));

        wrapButton.Click();

        Assert.AreEqual("true", cut.Find(".text-visualizer-word-wrap").GetAttribute("aria-pressed"));
        Assert.ContainsSingle(cut.FindAll(".block-warning"));
        Assert.IsFalse(cut.HasComponent<TextVisualizer>());

        cut.Find(".text-visualizer-unmask-content").Click();

        cut.WaitForAssertion(() => Assert.ContainsSingle(cut.FindAll(".log-container.text-visualizer-no-wrap")));
    }

    [TestMethod]
    public async Task Render_TextVisualizerDialog_MarkdownSupportsWordWrapAsync()
    {
        const string markdown = "**Markdown** with a long paragraph.";
        var getCut = SetUpDialog(out var dialogService);
        await dialogService.ShowDialogAsync<TextVisualizerDialog>(
            new TextVisualizerDialogViewModel(markdown, "Text", false, FixedFormat: DashboardUIHelpers.MarkdownFormat), new DialogParameters());
        var cut = getCut();

        Assert.AreEqual("false", cut.Find(".text-visualizer-word-wrap").GetAttribute("aria-pressed"));
        Assert.AreSequenceEqual(["markdown-content"], cut.Find(".markdown-content").ClassList);
        cut.Find(".text-visualizer-word-wrap").Click();
        Assert.AreEqual("true", cut.Find(".text-visualizer-word-wrap").GetAttribute("aria-pressed"));
        Assert.ContainsSingle(cut.FindAll(".markdown-content.markdown-content-no-wrap"));
        Assert.AreEqual("Markdown", cut.Find(".markdown-content strong").TextContent);
        Assert.AreEqual(markdown, cut.Find(".text-visualizer-copy").GetAttribute("data-text"));

        cut.Find(".text-visualizer-word-wrap").Click();
        Assert.AreEqual("false", cut.Find(".text-visualizer-word-wrap").GetAttribute("aria-pressed"));
        Assert.AreSequenceEqual(["markdown-content"], cut.Find(".markdown-content").ClassList);
    }

    [TestMethod]
    public async Task Render_TextVisualizerDialog_MarkdownDescription_IsOptionalAndDisplayedAboveContentAsync()
    {
        const string text = "flowchart LR";
        var getCut = SetUpDialog(out var dialogService);
        await TextVisualizerDialog.OpenDialogAsync(new OpenTextVisualizerDialogOptions
        {
            DialogService = dialogService,
            ValueDescription = "Export as Mermaid",
            Value = text,
            FixedFormat = DashboardUIHelpers.PlaintextFormat
        });
        var cut = getCut();
        var dialog = cut.FindComponent<TextVisualizerDialog>();
        Assert.IsEmpty(cut.FindAll(".text-visualizer-description"));

        var content = dialog.Instance.Content with { MarkdownDescription = string.Empty };
        dialog.Render(parameters => parameters.Add(p => p.Content, content));
        Assert.IsEmpty(cut.FindAll(".text-visualizer-description"));

        content = content with { MarkdownDescription = "Mermaid defines **diagrams**. [Learn more](https://aka.ms/aspire/about-mermaid)." };
        dialog.Render(parameters => parameters.Add(p => p.Content, content));

        Assert.AreEqual("diagrams", cut.Find(".text-visualizer-description strong").TextContent);
        Assert.AreEqual("https://aka.ms/aspire/about-mermaid", cut.Find(".text-visualizer-description a").GetAttribute("href"));
        Assert.AreEqual("text-visualizer-description", cut.Find(".text-visualizer-container").FirstElementChild?.ClassName);
        Assert.AreEqual(text, cut.FindComponent<TextVisualizer>().Instance.ViewModel.FormattedText);
        Assert.AreEqual(text, cut.Find("[data-copybutton='true']").GetAttribute("data-text"));

        content = content with { Text = "**Content**", FixedFormat = DashboardUIHelpers.MarkdownFormat };
        dialog.Render(parameters => parameters.Add(p => p.Content, content));

        Assert.AreEqual("diagrams", cut.Find(".text-visualizer-description strong").TextContent);
        Assert.AreEqual("Content", cut.Find(".markdown-content strong").TextContent);
        Assert.AreEqual("text-visualizer-description", cut.Find(".text-visualizer-container").FirstElementChild?.ClassName);
    }

    [TestMethod]
    public async Task Render_TextVisualizerDialog_WithValidJson_FormatsJsonAsync()
    {
        var rawJson = """
                      // line comment
                      [
                          /* block comment */
                          1,
                          { "test": {    "nested": "value" } }
                      ]
                      """;

        var expectedJson = """
                           /* line comment*/
                           [
                             /* block comment */
                             1,
                             {
                               "test": {
                                 "nested": "value"
                               }
                             }
                           ]
                           """;

        var getCut = SetUpDialog(out var dialogService);
        await dialogService.ShowDialogAsync<TextVisualizerDialog>(new TextVisualizerDialogViewModel(rawJson, string.Empty, false), new DialogParameters());
        var cut = getCut();

        var instance = cut.FindComponent<TextVisualizerDialog>().Instance;

        Assert.AreEqual(expectedJson, instance.TextVisualizerViewModel.FormattedText);
        Assert.AreEqual(DashboardUIHelpers.JsonFormat, instance.TextVisualizerViewModel.FormatKind);
        Assert.AreSequenceEqual([DashboardUIHelpers.JsonFormat, DashboardUIHelpers.PlaintextFormat], instance.EnabledOptions.ToImmutableSortedSet(),SequenceOrder.InAnyOrder);
        Assert.ContainsSingle(cut.FindAll("fluent-dialog-body [slot='title']"));
        Assert.ContainsSingle(cut.FindAll("fluent-dialog-body [slot='title'] .dialog-title-grid > svg"));
        Assert.ContainsSingle(cut.FindAll("fluent-dialog-body [slot='title'] .dialog-format"));
        var toolbar = cut.Find("fluent-dialog-body [slot='title'] .dialog-format");
        Assert.AreSequenceEqual(["text-visualizer-format", "text-visualizer-word-wrap"],
            toolbar.Children.Select(element => element.ClassList.Single(name => name.StartsWith("text-visualizer-", StringComparison.Ordinal))));
        var copyButton = cut.Find("fluent-dialog-body [slot='action'] .button-container-right > .text-visualizer-copy");
        Assert.AreEqual(Aspire.Dashboard.Resources.ControlsStrings.GridValueCopyToClipboard, copyButton.TextContent.Trim());
        Assert.AreEqual("2000", copyButton.GetAttribute("data-copy-duration"));
        Assert.ContainsSingle(copyButton.QuerySelectorAll(".copy-icon"));
        Assert.ContainsSingle(copyButton.QuerySelectorAll(".checkmark-icon"));
        Assert.IsEmpty(cut.FindAll(".text-visualizer-container .button-container"));
        Assert.IsEmpty(cut.FindAll("header"));
    }

    [TestMethod]
    public async Task Render_TextVisualizerDialog_WithValidXml_FormatsXml_CanChangeFormatAsync()
    {
        const string rawXml = """<parent><child>text<!-- comment --></child></parent>""";
        const string expectedXml =
            """
            <parent>
              <child>text<!-- comment --></child>
            </parent>
            """;

        var getCut = SetUpDialog(out var dialogService);
        await dialogService.ShowDialogAsync<TextVisualizerDialog>(new TextVisualizerDialogViewModel(rawXml, string.Empty, false), new DialogParameters());
        var cut = getCut();
        cut.WaitForAssertion(() => Assert.IsTrue(cut.HasComponent<TextVisualizerDialog>()));

        var instance = cut.FindComponent<TextVisualizerDialog>().Instance;

        Assert.AreEqual(DashboardUIHelpers.XmlFormat, instance.TextVisualizerViewModel.FormatKind);
        Assert.AreEqual(expectedXml, instance.TextVisualizerViewModel.FormattedText);
        Assert.AreSequenceEqual([DashboardUIHelpers.PlaintextFormat, DashboardUIHelpers.XmlFormat], instance.EnabledOptions.ToImmutableSortedSet(),SequenceOrder.InAnyOrder);

        instance.ChangeFormat(DashboardUIHelpers.PlaintextFormat);

        Assert.AreEqual(DashboardUIHelpers.PlaintextFormat, instance.TextVisualizerViewModel.FormatKind);
        Assert.AreEqual(rawXml, instance.TextVisualizerViewModel.FormattedText);
    }

    [TestMethod]
    public async Task Render_TextVisualizerDialog_FormatPicker_UsesFluentSelectAndPreservesSelectionAfterParentRerenderAsync()
    {
        const string rawXml = """<parent><child>text<!-- comment --></child></parent>""";

        var content = new TextVisualizerDialogViewModel(rawXml, string.Empty, false);
        var getCut = SetUpDialog(out var dialogService);
        await dialogService.ShowDialogAsync<TextVisualizerDialog>(content, new DialogParameters());
        var cut = getCut();
        cut.WaitForAssertion(() => Assert.IsTrue(cut.HasComponent<TextVisualizerDialog>()));

        var formatSelect = Assert.ContainsSingle(cut.FindComponents<FluentSelect<SelectViewModel<string>, SelectViewModel<string>>>());
        Assert.IsNotNull(formatSelect.Find("fluent-dropdown"));

        Assert.AreEqual(Aspire.Dashboard.Resources.Dialogs.TextVisualizerSelectFormatType, formatSelect.Instance.AriaLabel);
        Assert.AreEqual(DashboardUIHelpers.XmlFormat, formatSelect.Instance.Value?.Id);
        Assert.IsNull(formatSelect.Instance.OptionText!(null));
        Assert.IsFalse(formatSelect.Instance.OptionDisabled!(null));

        var formatOptions = formatSelect.Instance.Items ?? throw new InvalidOperationException("Expected format options.");
        var plaintextOption = formatOptions.Single(o => o.Id == DashboardUIHelpers.PlaintextFormat);
        await formatSelect.InvokeAsync(() => formatSelect.Instance.ValueChanged.InvokeAsync(plaintextOption));

        cut.WaitForAssertion(() =>
        {
            var dialog = cut.FindComponent<TextVisualizerDialog>().Instance;
            Assert.AreEqual(DashboardUIHelpers.PlaintextFormat, dialog.TextVisualizerViewModel.FormatKind);
            Assert.AreEqual(rawXml, dialog.TextVisualizerViewModel.FormattedText);
            Assert.AreEqual(DashboardUIHelpers.PlaintextFormat, cut.FindComponent<FluentSelect<SelectViewModel<string>, SelectViewModel<string>>>().Instance.Value?.Id);
            Assert.ContainsSingle(cut.FindAll(".text-visualizer-unformatted"));
        });

        cut.FindComponent<TextVisualizerDialog>().Render(parameters => parameters.Add(p => p.Content, content));

        cut.WaitForAssertion(() =>
        {
            var dialog = cut.FindComponent<TextVisualizerDialog>().Instance;
            Assert.AreEqual(DashboardUIHelpers.PlaintextFormat, dialog.TextVisualizerViewModel.FormatKind);
            Assert.AreEqual(rawXml, dialog.TextVisualizerViewModel.FormattedText);
            Assert.AreEqual(DashboardUIHelpers.PlaintextFormat, cut.FindComponent<FluentSelect<SelectViewModel<string>, SelectViewModel<string>>>().Instance.Value?.Id);
        });
    }

    [TestMethod]
    public void Render_TextVisualizer_DisplayUnformatted_AddsUnformattedClass()
    {
        SetUpDialog(out _);

        var cut = Render<TextVisualizer>(parameters => parameters
            .Add(p => p.ViewModel, new TextVisualizerViewModel("""{"value":1}""", indentText: false))
            .Add(p => p.DisplayUnformatted, true)
            .Add(p => p.Virtualize, false));

        Assert.ContainsSingle(cut.FindAll(".text-visualizer-unformatted"));
    }

    [TestMethod]
    public async Task Render_TextVisualizerDialog_WithValidXml_FormatsXmlWithDoctypeAsync()
    {
        const string rawXml = """<?xml version="1.0" encoding="utf-16"?><test>text content</test>""";
        const string expectedXml =
            """
            <?xml version="1.0" encoding="utf-16"?>
            <test>text content</test>
            """;

        var getCut = SetUpDialog(out var dialogService);
        await dialogService.ShowDialogAsync<TextVisualizerDialog>(new TextVisualizerDialogViewModel(rawXml, string.Empty, false), new DialogParameters());
        var cut = getCut();
        cut.WaitForAssertion(() => Assert.IsTrue(cut.HasComponent<TextVisualizerDialog>()));

        var instance = cut.FindComponent<TextVisualizerDialog>().Instance;

        Assert.AreEqual(DashboardUIHelpers.XmlFormat, instance.TextVisualizerViewModel.FormatKind);
        Assert.AreEqual(expectedXml, instance.TextVisualizerViewModel.FormattedText);
        Assert.AreSequenceEqual([DashboardUIHelpers.PlaintextFormat, DashboardUIHelpers.XmlFormat], instance.EnabledOptions.ToImmutableSortedSet(),SequenceOrder.InAnyOrder);
    }

    [TestMethod]
    public async Task Render_TextVisualizerDialog_WithInvalidJson_FormatsPlaintextAsync()
    {
        const string rawText = """{{{{{{"test": 4}""";

        var getCut = SetUpDialog(out var dialogService);
        await dialogService.ShowDialogAsync<TextVisualizerDialog>(new TextVisualizerDialogViewModel(rawText, string.Empty, false), new DialogParameters());
        var cut = getCut();
        cut.WaitForAssertion(() => Assert.IsTrue(cut.HasComponent<TextVisualizerDialog>()));

        var instance = cut.FindComponent<TextVisualizerDialog>().Instance;

        Assert.AreEqual(DashboardUIHelpers.PlaintextFormat, instance.TextVisualizerViewModel.FormatKind);
        Assert.AreEqual(rawText, instance.TextVisualizerViewModel.FormattedText);
        Assert.AreSequenceEqual([DashboardUIHelpers.MarkdownFormat, DashboardUIHelpers.PlaintextFormat, DashboardUIHelpers.SqlFormat], instance.EnabledOptions.ToImmutableSortedSet(),SequenceOrder.InAnyOrder);
    }

    [TestMethod]
    public async Task Render_TextVisualizerDialog_WithPlaintextUrl_RendersClickableLinkAsync()
    {
        const string rawText = "See https://aka.ms/aspire/container-runtime-unhealthy for more information.";

        var getCut = SetUpDialog(out var dialogService);
        await dialogService.ShowDialogAsync<TextVisualizerDialog>(new TextVisualizerDialogViewModel(rawText, string.Empty, false), new DialogParameters());
        var cut = getCut();
        cut.WaitForAssertion(() => Assert.IsTrue(cut.HasComponent<TextVisualizerDialog>()));

        var link = cut.Find("a[href='https://aka.ms/aspire/container-runtime-unhealthy']");
        Assert.AreEqual("_blank", link.GetAttribute("target"));
    }

    [TestMethod]
    public async Task Render_TextVisualizerDialog_WithDifferentThemes_LineClassesChange()
    {
        var xml = @"<hello><!-- world --></hello>";
        var themeManager = new ThemeManager(new TestThemeResolver { EffectiveTheme = "Light" });
        var getCut = SetUpDialog(out var dialogService, themeManager: themeManager);
        themeManager.EffectiveTheme = "Light";
        await dialogService.ShowDialogAsync<TextVisualizerDialog>(new TextVisualizerDialogViewModel(xml, string.Empty, false), new DialogParameters());
        var cut = getCut();
        cut.WaitForAssertion(() => Assert.IsTrue(cut.HasComponent<TextVisualizerDialog>()));

        Assert.IsNotEmpty(cut.FindAll(".theme-a11y-light-min"));

        themeManager.EffectiveTheme = "Dark";
        var instance = cut.FindComponent<TextVisualizerDialog>();
        instance.Render();

        Assert.IsNotEmpty(cut.FindAll(".theme-a11y-dark-min"));
    }

    [TestMethod]
    public async Task Render_TextVisualizerDialog_ResolveTheme_LineClassesChange()
    {
        var xml = @"<hello><!-- world --></hello>";

        var getCut = SetUpDialog(out var dialogService);
        await dialogService.ShowDialogAsync<TextVisualizerDialog>(new TextVisualizerDialogViewModel(xml, string.Empty, false), new DialogParameters());
        var cut = getCut();
        cut.WaitForAssertion(() => Assert.IsTrue(cut.HasComponent<TextVisualizerDialog>()));

        Assert.IsNotEmpty(cut.FindAll(".theme-a11y-dark-min"));
    }

    [TestMethod]
    public async Task Render_TextVisualizerDialog_WithSecret_ShowsWarningFirstOpenAsync()
    {
        const string rawText = """my text with a secret""";

        bool? secretsWarningAcknowledged = null;
        var localStorage = new TestLocalStorage { OnSetUnprotectedAsync = (_, o) =>
            {
                if (o is TextVisualizerDialog.TextVisualizerDialogSettings s)
                {
                    secretsWarningAcknowledged = s.SecretsWarningAcknowledged;
                }
            }
        };

        var getCut = SetUpDialog(out var dialogService, localStorage: localStorage);
        await dialogService.ShowDialogAsync<TextVisualizerDialog>(new TextVisualizerDialogViewModel(rawText, string.Empty, ContainsSecret: true), new DialogParameters());
        var cut = getCut();
        cut.WaitForAssertion(() => Assert.IsTrue(cut.HasComponent<TextVisualizerDialog>()));

        Assert.ContainsSingle(cut.FindAll(".block-warning"));
        Assert.IsFalse(cut.HasComponent<Virtualize<StringLogLine>>());

        cut.Find(".text-visualizer-unmask-content").Click();

        cut.WaitForAssertion(() => Assert.IsFalse(cut.FindComponent<TextVisualizerDialog>().Instance.ShowSecretsWarning));
        Assert.IsEmpty(cut.FindAll(".block-warning"));
        Assert.IsTrue(cut.HasComponent<Virtualize<StringLogLine>>());
        Assert.IsTrue(secretsWarningAcknowledged);
    }

    [TestMethod]
    public async Task Render_TextVisualizerDialog_WithSecret_DoesNotShowWarningIfSetLocallyFirstOpenAsync()
    {
        const string rawText = """my text with a secret""";

        var localStorage = new TestLocalStorage();
        localStorage.OnGetUnprotectedAsync = _ => new ValueTuple<bool, object>(true, new TextVisualizerDialog.TextVisualizerDialogSettings(SecretsWarningAcknowledged: true));
        var getCut = SetUpDialog(out var dialogService, localStorage: localStorage);
        await dialogService.ShowDialogAsync<TextVisualizerDialog>(new TextVisualizerDialogViewModel(rawText, string.Empty, ContainsSecret: true), new DialogParameters());
        var cut = getCut();
        cut.WaitForAssertion(() => Assert.IsFalse(cut.FindComponent<TextVisualizerDialog>().Instance.ShowSecretsWarning));

        cut.WaitForAssertion(() => Assert.IsFalse(cut.FindComponent<TextVisualizerDialog>().Instance.ShowSecretsWarning));
        Assert.IsFalse(cut.HasComponent<FluentMessageBar>());
        Assert.IsTrue(cut.HasComponent<Virtualize<StringLogLine>>());
    }

    [TestMethod]
    public async Task Render_TextVisualizerDialog_WithSecretAndAsyncSettingsLoad_RendersActionsAfterInitializationAsync()
    {
        const string rawText = """my text with a secret""";

        var localStorage = new TestLocalStorage
        {
            OnBeforeGetUnprotectedAsync = async _ => await Task.Yield()
        };
        var getCut = SetUpDialog(out var dialogService, localStorage: localStorage);

        await dialogService.ShowDialogAsync<TextVisualizerDialog>(new TextVisualizerDialogViewModel(rawText, string.Empty, ContainsSecret: true), new DialogParameters());
        var cut = getCut();

        cut.WaitForAssertion(() => Assert.ContainsSingle(cut.FindAll(".button-container")));
    }

    [TestMethod]
    public async Task Render_TextVisualizerDialog_WithFixedFormat_UsesFixedFormatAndHidesDropdownAsync()
    {
        const string rawText = """export VAR=value""";

        var getCut = SetUpDialog(out var dialogService);
        await dialogService.ShowDialogAsync<TextVisualizerDialog>(new TextVisualizerDialogViewModel(rawText, string.Empty, ContainsSecret: false, FixedFormat: DashboardUIHelpers.PropertiesFormat), new DialogParameters());
        var cut = getCut();
        cut.WaitForAssertion(() => Assert.IsTrue(cut.HasComponent<TextVisualizerDialog>()));

        var instance = cut.FindComponent<TextVisualizerDialog>().Instance;

        // Verify the fixed format is used
        Assert.AreEqual(DashboardUIHelpers.PropertiesFormat, instance.TextVisualizerViewModel.FormatKind);
        Assert.IsTrue(instance.HasFixedFormat);

        // Verify the format dropdown is not rendered
        Assert.IsEmpty(cut.FindComponents<FluentSelect<SelectViewModel<string>, SelectViewModel<string>>>());
    }

    [TestMethod]
    public async Task Render_TextVisualizerDialog_WithFixedJsonFormat_UsesJsonFormatAsync()
    {
        const string rawText = """{"key": "value"}""";

        var getCut = SetUpDialog(out var dialogService);
        await dialogService.ShowDialogAsync<TextVisualizerDialog>(new TextVisualizerDialogViewModel(rawText, string.Empty, ContainsSecret: false, FixedFormat: DashboardUIHelpers.JsonFormat, InitialFormat: DashboardUIHelpers.SqlFormat), new DialogParameters());
        var cut = getCut();
        cut.WaitForAssertion(() => Assert.IsTrue(cut.HasComponent<TextVisualizerDialog>()));

        var instance = cut.FindComponent<TextVisualizerDialog>().Instance;

        // Verify the fixed format is used
        Assert.AreEqual(DashboardUIHelpers.JsonFormat, instance.TextVisualizerViewModel.FormatKind);
        Assert.AreEqual(
            """
            {
              "key": "value"
            }
            """,
            instance.TextVisualizerViewModel.FormattedText);
        Assert.IsTrue(instance.HasFixedFormat);
    }

    [TestMethod]
    public async Task Render_TextVisualizerDialog_MermaidSource_CanCopyAndDownloadAsync()
    {
        const string mermaid = "flowchart LR\n    resource0[\"api\"]\n    resource1[\"cache\"]\n    resource0 --> resource1\n";
        var getCut = SetUpDialog(out var dialogService);
        await TextVisualizerDialog.OpenDialogAsync(new OpenTextVisualizerDialogOptions
        {
            DialogService = dialogService,
            ValueDescription = "Export as Mermaid",
            Value = mermaid,
            DownloadFileName = "resources.mmd",
            FixedFormat = DashboardUIHelpers.PlaintextFormat
        });
        var cut = getCut();
        cut.WaitForAssertion(() => Assert.IsTrue(cut.HasComponent<TextVisualizerDialog>()));

        Assert.AreEqual(mermaid, cut.FindComponent<TextVisualizer>().Instance.ViewModel.FormattedText);
        Assert.IsEmpty(cut.FindComponents<FluentSelect<SelectViewModel<string>, SelectViewModel<string>>>());
        var footer = cut.Find("fluent-dialog-body [slot='action'] .button-container-right");
        AssertEx.Collection(footer.Children,
            button => Assert.AreEqual(Aspire.Dashboard.Resources.ControlsStrings.Download, button.TextContent.Trim()),
            button => Assert.AreEqual(mermaid, button.GetAttribute("data-text")));

        string? downloadedText = null;
        var download = JSInterop.SetupVoid("downloadStreamAsFile", invocation =>
        {
            var stream = Assert.IsExactInstanceOfType<DotNetStreamReference>(invocation.Arguments[1]);
            using var reader = new StreamReader(stream.Stream, leaveOpen: true);
            downloadedText = reader.ReadToEnd();
            return true;
        });
        download.SetVoidResult();

        var downloadButton = Assert.ContainsSingle(button => button.Find("fluent-button").GetAttribute("data-tooltip") == Aspire.Dashboard.Resources.ControlsStrings.Download,
            cut.FindComponents<FluentButton>());
        await downloadButton.InvokeAsync(downloadButton.Instance.OnClick.InvokeAsync);

        Assert.AreEqual("resources.mmd", Assert.ContainsSingle(download.Invocations).Arguments[0]);
        Assert.AreEqual(mermaid, downloadedText);
    }

    [TestMethod]
    [DataRow(null, DashboardUIHelpers.PlaintextFormat)]
    [DataRow(DashboardUIHelpers.SqlFormat, DashboardUIHelpers.SqlFormat)]
    public async Task Render_TextVisualizerDialog_SqlOption_CanSelectAndPreservesSelectionAsync(string? initialFormat, string expectedFormat)
    {
        const string query = "SELECT * FROM Products WHERE Id = @id";
        var getCut = SetUpDialog(out var dialogService);
        var content = new TextVisualizerDialogViewModel(query, "commandText", false, InitialFormat: initialFormat);
        await dialogService.ShowDialogAsync<TextVisualizerDialog>(content, new DialogParameters());
        var cut = getCut();
        var dialog = cut.FindComponent<TextVisualizerDialog>();
        var select = cut.FindComponent<FluentSelect<SelectViewModel<string>, SelectViewModel<string>>>();

        Assert.AreEqual(expectedFormat, dialog.Instance.TextVisualizerViewModel.FormatKind);
        Assert.AreEqual(query, dialog.Instance.TextVisualizerViewModel.FormattedText);
        var options = select.Instance.Items ?? throw new InvalidOperationException("Expected format options.");
        var sqlOption = options.Single(o => o.Id == DashboardUIHelpers.SqlFormat);
        var markdownOption = options.Single(o => o.Id == DashboardUIHelpers.MarkdownFormat);
        Assert.AreEqual("SQL", sqlOption.Name);
        Assert.IsFalse(select.Instance.OptionDisabled!(sqlOption));
        Assert.IsFalse(select.Instance.OptionDisabled!(markdownOption));

        await select.InvokeAsync(() => select.Instance.ValueChanged.InvokeAsync(sqlOption));
        dialog.Render(parameters => parameters.Add(p => p.Content, content));

        Assert.AreEqual(DashboardUIHelpers.SqlFormat, dialog.Instance.TextVisualizerViewModel.FormatKind);
        Assert.AreEqual(DashboardUIHelpers.SqlFormat, select.Instance.Value?.Id);
        Assert.AreEqual(query, dialog.Instance.TextVisualizerViewModel.FormattedText);

        var plaintextOption = options.Single(o => o.Id == DashboardUIHelpers.PlaintextFormat);
        await select.InvokeAsync(() => select.Instance.ValueChanged.InvokeAsync(plaintextOption));
        Assert.AreEqual(DashboardUIHelpers.PlaintextFormat, dialog.Instance.TextVisualizerViewModel.FormatKind);
        Assert.AreEqual(query, dialog.Instance.TextVisualizerViewModel.FormattedText);
    }

    [TestMethod]
    [DataRow("""{"query":"SELECT 1"}""", null, DashboardUIHelpers.JsonFormat)]
    [DataRow("<query>SELECT 1</query>", null, DashboardUIHelpers.XmlFormat)]
    [DataRow("""{"query":"SELECT 1"}""", DashboardUIHelpers.SqlFormat, DashboardUIHelpers.SqlFormat)]
    [DataRow("<query>SELECT 1</query>", DashboardUIHelpers.SqlFormat, DashboardUIHelpers.SqlFormat)]
    public async Task Render_TextVisualizerDialog_InitialSqlFormat_TakesPriorityOverDetectionAsync(string text, string? initialFormat, string expectedFormat)
    {
        var getCut = SetUpDialog(out var dialogService);
        await TextVisualizerDialog.OpenDialogAsync(new OpenTextVisualizerDialogOptions
        {
            DialogService = dialogService,
            Value = text,
            ValueDescription = "commandText",
            InitialFormat = initialFormat
        });
        var cut = getCut();
        var dialog = cut.FindComponent<TextVisualizerDialog>().Instance;
        var select = cut.FindComponent<FluentSelect<SelectViewModel<string>, SelectViewModel<string>>>();
        var options = select.Instance.Items ?? throw new InvalidOperationException("Expected format options.");

        Assert.AreEqual(expectedFormat, dialog.TextVisualizerViewModel.FormatKind);
        Assert.IsFalse(dialog.HasFixedFormat);
        Assert.AreEqual(initialFormat is null, select.Instance.OptionDisabled!(options.Single(o => o.Id == DashboardUIHelpers.SqlFormat)));
        Assert.AreEqual(initialFormat is null, select.Instance.OptionDisabled!(options.Single(o => o.Id == DashboardUIHelpers.MarkdownFormat)));
        if (initialFormat is not null)
        {
            Assert.AreEqual(text, dialog.TextVisualizerViewModel.FormattedText);
        }
    }

    [TestMethod]
    [DataRow("SELECT 1")]
    [DataRow("""{"query":"SELECT 1"}""")]
    [DataRow("<query>SELECT 1</query>")]
    public async Task Render_GridValue_SqlFormat_ReachesVisualizerAsync(string text)
    {
        var getCut = SetUpDialog(out var dialogService);

        var gridValue = Render<GridValue>(parameters => parameters
            .Add(p => p.Value, text)
            .Add(p => p.ValueDescription, "commandText")
            .Add(p => p.TextVisualizerFormat, DashboardUIHelpers.SqlFormat));
        await gridValue.FindComponent<FluentButton>().InvokeAsync(() => gridValue.FindComponent<FluentButton>().Instance.OnClick.InvokeAsync());

        Assert.AreEqual(DashboardUIHelpers.SqlFormat, getCut().FindComponent<TextVisualizerDialog>().Instance.TextVisualizerViewModel.FormatKind);
    }

    [TestMethod]
    public void Render_TextVisualizer_Sql_EmitsHighlightLanguageAndEncodedContent()
    {
        SetUpDialog(out _);
        var cut = Render<TextVisualizer>(parameters => parameters
            .Add(p => p.ViewModel, new TextVisualizerViewModel("SELECT '<script>'", indentText: true, knownFormat: DashboardUIHelpers.SqlFormat))
            .Add(p => p.Virtualize, false));

        var line = Assert.ContainsSingle(cut.FindAll(".highlight-line.language-sql"));
        Assert.AreEqual("sql", line.GetAttribute("data-language"));
        Assert.AreEqual("SELECT '<script>'", line.GetAttribute("data-content"));
        Assert.AreEqual("SELECT '<script>'", line.TextContent.Trim());
        Assert.IsEmpty(line.QuerySelectorAll("script"));
    }

    [TestMethod]
    [DataRow("Microsoft.EntityFrameworkCore.Database.Command", DashboardUIHelpers.SqlFormat, false)]
    [DataRow("Microsoft.EntityFrameworkCore.Database.Command", DashboardUIHelpers.SqlFormat, true)]
    [DataRow("Npgsql.Command", DashboardUIHelpers.SqlFormat, false)]
    [DataRow("Npgsql.Command", DashboardUIHelpers.SqlFormat, true)]
    [DataRow("MySqlConnector.MySqlCommand", DashboardUIHelpers.SqlFormat, false)]
    [DataRow("MySqlConnector.MySqlCommand", DashboardUIHelpers.SqlFormat, true)]
    [DataRow("NHibernate.SQL", DashboardUIHelpers.SqlFormat, false)]
    [DataRow("NHibernate.SQL", DashboardUIHelpers.SqlFormat, true)]
    [DataRow("Microsoft.EntityFrameworkCore.Query", DashboardUIHelpers.PlaintextFormat, false)]
    [DataRow("Microsoft.EntityFrameworkCore.Query", DashboardUIHelpers.PlaintextFormat, true)]
    public async Task Render_StructuredLogMessage_CommandSource_UsesSqlFormatAsync(string source, string expectedFormat, bool useSummary)
    {
        const string message = "Executed DbCommand (5ms) [Parameters=[], CommandType='Text', CommandTimeout='30']\nSELECT 1";
        var getCut = SetUpDialog(out _);
        var menuBuilder = Services.GetRequiredService<StructuredLogMenuBuilder>();
        var context = new OtlpContext { Logger = NullLogger.Instance, Options = new() };
        var resource = new OtlpResource("app", "instance", uninstrumentedPeer: false, context);
        var logEntry = TelemetryTestHelpers.CreateOtlpLogEntry(
            record: TelemetryTestHelpers.CreateLogRecord(message: message),
            resourceView: resource.GetView([]),
            scope: TelemetryTestHelpers.CreateOtlpScope(context, name: source),
            context: context);
        var menuItems = new List<MenuButtonItem>();
        if (useSummary)
        {
            var summary = new LogSummary
            {
                InternalId = logEntry.InternalId,
                TimeStamp = logEntry.TimeStamp,
                Severity = logEntry.Severity,
                Message = logEntry.Message,
                SpanId = logEntry.SpanId,
                TraceId = logEntry.TraceId,
                ScopeName = logEntry.Scope.Name,
                Resource = resource,
                ExceptionText = null,
                HasGenAI = false
            };
            menuBuilder.AddMenuItems(menuItems, summary, EventCallback.Empty, showViewDetails: false);
        }
        else
        {
            menuBuilder.AddMenuItems(menuItems, logEntry, EventCallback.Empty, showViewDetails: false);
        }

        var messageItem = Assert.ContainsSingle(item => item.Text == Aspire.Dashboard.Resources.StructuredLogs.ActionLogMessageText, menuItems);
        Assert.IsNotNull(messageItem.OnClick);
        await Renderer.Dispatcher.InvokeAsync(messageItem.OnClick);

        var dialog = getCut().FindComponent<TextVisualizerDialog>();
        Assert.AreEqual(expectedFormat, dialog.Instance.TextVisualizerViewModel.FormatKind);
        Assert.AreEqual(message, dialog.Instance.TextVisualizerViewModel.FormattedText);
        Assert.IsFalse(dialog.Instance.HasFixedFormat);
    }

    private Func<IRenderedComponent<IComponent>> SetUpDialog(out DashboardDialogService dialogService, ThemeManager? themeManager = null, TestLocalStorage? localStorage = null)
    {
        FluentUISetupHelpers.SetupDialogInfrastructure(this, themeManager: themeManager, localStorage: localStorage);

        var module = JSInterop.SetupModule("/Components/Controls/TextVisualizer.razor.js");
        module.SetupVoid().SetVoidResult();
        JSInterop.SetupModule("/Components/Controls/MarkdownRenderer.razor.js")
            .SetupVoid("highlightCodeBlocks", _ => true).SetVoidResult();

        FluentUISetupHelpers.SetupFluentAnchoredRegion(this);
        FluentUISetupHelpers.SetupFluentInputLabel(this);
        FluentUISetupHelpers.SetupFluentList(this);
        FluentUISetupHelpers.SetupFluentMenu(this);

        IRenderedComponent<IComponent>? cut = null;
        TestDialogService? testDialogService = null;
        testDialogService = new TestDialogService((content, _) =>
        {
            cut = Render<CascadingValue<IDialogInstance>>(builder =>
            {
                builder.Add(p => p.Value, testDialogService!.LastInstance!);
                builder.AddChildContent<TextVisualizerDialog>(childBuilder =>
                {
                    childBuilder.Add(p => p.Content, Assert.IsExactInstanceOfType<TextVisualizerDialogViewModel>(content));
                });
            });
            return Task.CompletedTask;
        });
        Services.RemoveAll<IDialogService>();
        Services.AddSingleton<IDialogService>(testDialogService);

        Services.RemoveAll<DashboardDialogService>();
        Services.AddSingleton<DashboardDialogService>(services => new DashboardDialogService(
            testDialogService,
            new TestStringLocalizer<Aspire.Dashboard.Resources.Dialogs>(),
            services.GetRequiredService<DimensionManager>()));
        dialogService = Services.GetRequiredService<DashboardDialogService>();
        return () => cut ?? throw new InvalidOperationException("The dialog was not rendered.");
    }
}
