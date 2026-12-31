// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Immutable;
using Aspire.Dashboard.Components.Controls;
using Aspire.Dashboard.Components.Dialogs;
using Aspire.Dashboard.Components.Resize;
using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Model.BrowserStorage;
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
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.FluentUI.AspNetCore.Components;
using Microsoft.JSInterop;
using Xunit;

namespace Aspire.Dashboard.Components.Tests.Controls;

public class TextVisualizerDialogTests : DashboardTestContext
{
    [Theory]
    [MemberData(nameof(DashboardLocalizationTestHelpers.DashboardCultures), MemberType = typeof(DashboardLocalizationTestHelpers))]
    public Task Render_CopyButton_SuppliesLocalizedClipboardFeedback(string cultureName) =>
        DashboardLocalizationTestHelpers.WithCultureAsync(cultureName, async () =>
        {
            var getCut = SetUpDialog(out var dialogService);
            await dialogService.ShowDialogAsync<TextVisualizerDialog>(
                new TextVisualizerDialogViewModel("text", "Title", ContainsSecret: false), new DialogParameters());

            var button = getCut().Find(".text-visualizer-copy");
            Assert.Equal(Resources.ControlsStrings.GridValueCopyToClipboard, button.GetAttribute("data-precopy"));
            Assert.Equal(Resources.ControlsStrings.GridValueCopied, button.GetAttribute("data-postcopy"));
            Assert.Equal(Resources.ControlsStrings.GridValueCopyFailed, button.GetAttribute("data-copyfailed"));
        });

    [Fact]
    public async Task Render_CopyButton_ReadsClipboardFeedbackFromDashboardResources()
    {
        // GridValueCopyFailed is untranslated for now, so a sentinel localizer shows the attribute isn't hardcoded English.
        Services.AddSingleton<IStringLocalizer<Resources.ControlsStrings>>(new TestStringLocalizer<Resources.ControlsStrings>());
        var getCut = SetUpDialog(out var dialogService);
        await dialogService.ShowDialogAsync<TextVisualizerDialog>(
            new TextVisualizerDialogViewModel("text", "Title", ContainsSecret: false), new DialogParameters());

        var button = getCut().Find(".text-visualizer-copy");
        Assert.Equal("Localized:GridValueCopied", button.GetAttribute("data-postcopy"));
        Assert.Equal("Localized:GridValueCopyFailed", button.GetAttribute("data-copyfailed"));
    }

    [Theory]
    [InlineData(DashboardUIHelpers.PlaintextFormat)]
    [InlineData(DashboardUIHelpers.JsonFormat)]
    [InlineData(DashboardUIHelpers.SqlFormat)]
    public async Task Render_TextVisualizerDialog_WordWrapTogglePreservesContentAndFormatAsync(string format)
    {
        const string text = """{"query":"SELECT 1"}""";
        var getCut = SetUpDialog(out var dialogService);
        var content = new TextVisualizerDialogViewModel(text, "Text", false, FixedFormat: format);
        await dialogService.ShowDialogAsync<TextVisualizerDialog>(content, new DialogParameters());
        var cut = getCut();
        var formattedText = cut.FindComponent<TextVisualizer>().Instance.ViewModel.FormattedText;
        Assert.False(cut.FindComponent<TextVisualizer>().Instance.NoWrap);
        var wrapButton = cut.Find(".text-visualizer-word-wrap");
        Assert.Equal(Aspire.Dashboard.Resources.Dialogs.TextVisualizerWordWrapOff, wrapButton.GetAttribute("aria-label"));
        Assert.Equal("false", wrapButton.GetAttribute("aria-pressed"));

        cut.Find(".text-visualizer-word-wrap").Click();
        Assert.True(cut.FindComponent<TextVisualizer>().Instance.NoWrap);
        Assert.Equal("true", cut.Find(".text-visualizer-word-wrap").GetAttribute("aria-pressed"));
        Assert.Single(cut.FindAll(".log-container.text-visualizer-no-wrap"));
        Assert.Equal(formattedText.ReplaceLineEndings("\n"), cut.Find("[data-copybutton='true']").GetAttribute("data-text"));
        Assert.Equal(Aspire.Dashboard.Resources.ControlsStrings.GridValueCopyFailed, cut.Find("[data-copybutton='true']").GetAttribute("data-copyfailed"));

        cut.FindComponent<TextVisualizerDialog>().Render(parameters => parameters.Add(p => p.Content, content));
        Assert.True(cut.FindComponent<TextVisualizer>().Instance.NoWrap);
        Assert.Equal(format, cut.FindComponent<TextVisualizer>().Instance.ViewModel.FormatKind);

        cut.Find(".text-visualizer-word-wrap").Click();
        Assert.False(cut.FindComponent<TextVisualizer>().Instance.NoWrap);
        Assert.Equal("false", cut.Find(".text-visualizer-word-wrap").GetAttribute("aria-pressed"));
        Assert.Equal(formattedText, cut.FindComponent<TextVisualizer>().Instance.ViewModel.FormattedText);
    }

    [Fact]
    public async Task Render_TextVisualizerDialog_WordWrapCanBeDisabledBeforeRevealingSecretAsync()
    {
        var getCut = SetUpDialog(out var dialogService);
        await dialogService.ShowDialogAsync<TextVisualizerDialog>(
            new TextVisualizerDialogViewModel("Text", "Text", ContainsSecret: true), new DialogParameters());
        var cut = getCut();

        var wrapButton = cut.Find(".text-visualizer-word-wrap");
        Assert.Equal("false", wrapButton.GetAttribute("aria-pressed"));

        wrapButton.Click();

        Assert.Equal("true", cut.Find(".text-visualizer-word-wrap").GetAttribute("aria-pressed"));
        Assert.Single(cut.FindAll(".block-warning"));
        Assert.False(cut.HasComponent<TextVisualizer>());

        cut.Find(".text-visualizer-unmask-content").Click();

        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(".log-container.text-visualizer-no-wrap")));
    }

    [Fact]
    public async Task Render_TextVisualizerDialog_MarkdownSupportsWordWrapAsync()
    {
        const string markdown = "**Markdown** with a long paragraph.";
        var getCut = SetUpDialog(out var dialogService);
        await dialogService.ShowDialogAsync<TextVisualizerDialog>(
            new TextVisualizerDialogViewModel(markdown, "Text", false, FixedFormat: DashboardUIHelpers.MarkdownFormat), new DialogParameters());
        var cut = getCut();

        Assert.Equal("false", cut.Find(".text-visualizer-word-wrap").GetAttribute("aria-pressed"));
        Assert.Equal(["markdown-content"], cut.Find(".markdown-content").ClassList);
        cut.Find(".text-visualizer-word-wrap").Click();
        Assert.Equal("true", cut.Find(".text-visualizer-word-wrap").GetAttribute("aria-pressed"));
        Assert.Single(cut.FindAll(".markdown-content.markdown-content-no-wrap"));
        Assert.Equal("Markdown", cut.Find(".markdown-content strong").TextContent);
        Assert.Equal(markdown, cut.Find(".text-visualizer-copy").GetAttribute("data-text"));

        cut.Find(".text-visualizer-word-wrap").Click();
        Assert.Equal("false", cut.Find(".text-visualizer-word-wrap").GetAttribute("aria-pressed"));
        Assert.Equal(["markdown-content"], cut.Find(".markdown-content").ClassList);
    }

    [Fact]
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
        Assert.Empty(cut.FindAll(".text-visualizer-description"));

        var content = dialog.Instance.Content with { MarkdownDescription = string.Empty };
        dialog.Render(parameters => parameters.Add(p => p.Content, content));
        Assert.Empty(cut.FindAll(".text-visualizer-description"));

        content = content with { MarkdownDescription = "Mermaid defines **diagrams**. [Learn more](https://aka.ms/aspire/about-mermaid)." };
        dialog.Render(parameters => parameters.Add(p => p.Content, content));

        Assert.Equal("diagrams", cut.Find(".text-visualizer-description strong").TextContent);
        Assert.Equal("https://aka.ms/aspire/about-mermaid", cut.Find(".text-visualizer-description a").GetAttribute("href"));
        Assert.Equal("text-visualizer-description", cut.Find(".text-visualizer-container").FirstElementChild?.ClassName);
        Assert.Equal(text, cut.FindComponent<TextVisualizer>().Instance.ViewModel.FormattedText);
        Assert.Equal(text, cut.Find("[data-copybutton='true']").GetAttribute("data-text"));

        content = content with { Text = "**Content**", FixedFormat = DashboardUIHelpers.MarkdownFormat };
        dialog.Render(parameters => parameters.Add(p => p.Content, content));

        Assert.Equal("diagrams", cut.Find(".text-visualizer-description strong").TextContent);
        Assert.Equal("Content", cut.Find(".markdown-content strong").TextContent);
        Assert.Equal("text-visualizer-description", cut.Find(".text-visualizer-container").FirstElementChild?.ClassName);
    }

    [Fact]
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

        Assert.Equal(expectedJson, instance.TextVisualizerViewModel.FormattedText);
        Assert.Equal(DashboardUIHelpers.JsonFormat, instance.TextVisualizerViewModel.FormatKind);
        Assert.Equal([DashboardUIHelpers.JsonFormat, DashboardUIHelpers.PlaintextFormat], instance.EnabledOptions.ToImmutableSortedSet());
        Assert.Single(cut.FindAll("fluent-dialog-body [slot='title']"));
        Assert.Single(cut.FindAll("fluent-dialog-body [slot='title'] .dialog-title-grid > svg"));
        Assert.Single(cut.FindAll("fluent-dialog-body [slot='title'] .dialog-format"));
        var toolbar = cut.Find("fluent-dialog-body [slot='title'] .dialog-format");
        Assert.Equal(["text-visualizer-format", "text-visualizer-word-wrap"],
            toolbar.Children.Select(element => element.ClassList.Single(name => name.StartsWith("text-visualizer-", StringComparison.Ordinal))));
        var copyButton = cut.Find("fluent-dialog-body [slot='action'] .button-container-right > .text-visualizer-copy");
        Assert.Equal(Aspire.Dashboard.Resources.ControlsStrings.GridValueCopyToClipboard, copyButton.TextContent.Trim());
        Assert.Equal("2000", copyButton.GetAttribute("data-copy-duration"));
        Assert.Single(copyButton.QuerySelectorAll(".copy-icon"));
        Assert.Single(copyButton.QuerySelectorAll(".checkmark-icon"));
        Assert.Empty(cut.FindAll(".text-visualizer-container .button-container"));
        Assert.Empty(cut.FindAll("header"));
    }

    [Fact]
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
        cut.WaitForAssertion(() => Assert.True(cut.HasComponent<TextVisualizerDialog>()));

        var instance = cut.FindComponent<TextVisualizerDialog>().Instance;

        Assert.Equal(DashboardUIHelpers.XmlFormat, instance.TextVisualizerViewModel.FormatKind);
        Assert.Equal(expectedXml, instance.TextVisualizerViewModel.FormattedText);
        Assert.Equal([DashboardUIHelpers.PlaintextFormat, DashboardUIHelpers.XmlFormat], instance.EnabledOptions.ToImmutableSortedSet());

        instance.ChangeFormat(DashboardUIHelpers.PlaintextFormat);

        Assert.Equal(DashboardUIHelpers.PlaintextFormat, instance.TextVisualizerViewModel.FormatKind);
        Assert.Equal(rawXml, instance.TextVisualizerViewModel.FormattedText);
    }

    [Fact]
    public async Task Render_TextVisualizerDialog_FormatPicker_UsesFluentSelectAndPreservesSelectionAfterParentRerenderAsync()
    {
        const string rawXml = """<parent><child>text<!-- comment --></child></parent>""";

        var content = new TextVisualizerDialogViewModel(rawXml, string.Empty, false);
        var getCut = SetUpDialog(out var dialogService);
        await dialogService.ShowDialogAsync<TextVisualizerDialog>(content, new DialogParameters());
        var cut = getCut();
        cut.WaitForAssertion(() => Assert.True(cut.HasComponent<TextVisualizerDialog>()));

        var formatSelect = Assert.Single(cut.FindComponents<FluentSelect<SelectViewModel<string>, SelectViewModel<string>>>());
        Assert.NotNull(formatSelect.Find("fluent-dropdown"));

        Assert.Equal(Aspire.Dashboard.Resources.Dialogs.TextVisualizerSelectFormatType, formatSelect.Instance.AriaLabel);
        Assert.Equal(DashboardUIHelpers.XmlFormat, formatSelect.Instance.Value?.Id);
        Assert.Null(formatSelect.Instance.OptionText!(null));
        Assert.False(formatSelect.Instance.OptionDisabled!(null));

        var formatOptions = formatSelect.Instance.Items ?? throw new InvalidOperationException("Expected format options.");
        var plaintextOption = formatOptions.Single(o => o.Id == DashboardUIHelpers.PlaintextFormat);
        await formatSelect.InvokeAsync(() => formatSelect.Instance.ValueChanged.InvokeAsync(plaintextOption));

        cut.WaitForAssertion(() =>
        {
            var dialog = cut.FindComponent<TextVisualizerDialog>().Instance;
            Assert.Equal(DashboardUIHelpers.PlaintextFormat, dialog.TextVisualizerViewModel.FormatKind);
            Assert.Equal(rawXml, dialog.TextVisualizerViewModel.FormattedText);
            Assert.Equal(DashboardUIHelpers.PlaintextFormat, cut.FindComponent<FluentSelect<SelectViewModel<string>, SelectViewModel<string>>>().Instance.Value?.Id);
            Assert.Single(cut.FindAll(".text-visualizer-unformatted"));
        });

        cut.FindComponent<TextVisualizerDialog>().Render(parameters => parameters.Add(p => p.Content, content));

        cut.WaitForAssertion(() =>
        {
            var dialog = cut.FindComponent<TextVisualizerDialog>().Instance;
            Assert.Equal(DashboardUIHelpers.PlaintextFormat, dialog.TextVisualizerViewModel.FormatKind);
            Assert.Equal(rawXml, dialog.TextVisualizerViewModel.FormattedText);
            Assert.Equal(DashboardUIHelpers.PlaintextFormat, cut.FindComponent<FluentSelect<SelectViewModel<string>, SelectViewModel<string>>>().Instance.Value?.Id);
        });
    }

    [Fact]
    public void Render_TextVisualizer_DisplayUnformatted_AddsUnformattedClass()
    {
        SetUpDialog(out _);

        var cut = Render<TextVisualizer>(parameters => parameters
            .Add(p => p.ViewModel, new TextVisualizerViewModel("""{"value":1}""", indentText: false))
            .Add(p => p.DisplayUnformatted, true)
            .Add(p => p.Virtualize, false));

        Assert.Single(cut.FindAll(".text-visualizer-unformatted"));
    }

    [Fact]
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
        cut.WaitForAssertion(() => Assert.True(cut.HasComponent<TextVisualizerDialog>()));

        var instance = cut.FindComponent<TextVisualizerDialog>().Instance;

        Assert.Equal(DashboardUIHelpers.XmlFormat, instance.TextVisualizerViewModel.FormatKind);
        Assert.Equal(expectedXml, instance.TextVisualizerViewModel.FormattedText);
        Assert.Equal([DashboardUIHelpers.PlaintextFormat, DashboardUIHelpers.XmlFormat], instance.EnabledOptions.ToImmutableSortedSet());
    }

    [Fact]
    public async Task Render_TextVisualizerDialog_WithInvalidJson_FormatsPlaintextAsync()
    {
        const string rawText = """{{{{{{"test": 4}""";

        var getCut = SetUpDialog(out var dialogService);
        await dialogService.ShowDialogAsync<TextVisualizerDialog>(new TextVisualizerDialogViewModel(rawText, string.Empty, false), new DialogParameters());
        var cut = getCut();
        cut.WaitForAssertion(() => Assert.True(cut.HasComponent<TextVisualizerDialog>()));

        var instance = cut.FindComponent<TextVisualizerDialog>().Instance;

        Assert.Equal(DashboardUIHelpers.PlaintextFormat, instance.TextVisualizerViewModel.FormatKind);
        Assert.Equal(rawText, instance.TextVisualizerViewModel.FormattedText);
        Assert.Equal([DashboardUIHelpers.MarkdownFormat, DashboardUIHelpers.PlaintextFormat, DashboardUIHelpers.SqlFormat], instance.EnabledOptions.ToImmutableSortedSet());
    }

    [Fact]
    public async Task Render_TextVisualizerDialog_WithPlaintextUrl_RendersClickableLinkAsync()
    {
        const string rawText = "See https://aka.ms/aspire/container-runtime-unhealthy for more information.";

        var getCut = SetUpDialog(out var dialogService);
        await dialogService.ShowDialogAsync<TextVisualizerDialog>(new TextVisualizerDialogViewModel(rawText, string.Empty, false), new DialogParameters());
        var cut = getCut();
        cut.WaitForAssertion(() => Assert.True(cut.HasComponent<TextVisualizerDialog>()));

        var link = cut.Find("a[href='https://aka.ms/aspire/container-runtime-unhealthy']");
        Assert.Equal("_blank", link.GetAttribute("target"));
    }

    [Fact]
    public async Task Render_TextVisualizerDialog_WithDifferentThemes_LineClassesChange()
    {
        var xml = @"<hello><!-- world --></hello>";
        var themeManager = new ThemeManager(new TestThemeResolver { EffectiveTheme = "Light" });
        var getCut = SetUpDialog(out var dialogService, themeManager: themeManager);
        themeManager.EffectiveTheme = "Light";
        await dialogService.ShowDialogAsync<TextVisualizerDialog>(new TextVisualizerDialogViewModel(xml, string.Empty, false), new DialogParameters());
        var cut = getCut();
        cut.WaitForAssertion(() => Assert.True(cut.HasComponent<TextVisualizerDialog>()));

        Assert.NotEmpty(cut.FindAll(".theme-a11y-light-min"));

        themeManager.EffectiveTheme = "Dark";
        var instance = cut.FindComponent<TextVisualizerDialog>();
        instance.Render();

        Assert.NotEmpty(cut.FindAll(".theme-a11y-dark-min"));
    }

    [Fact]
    public async Task Render_TextVisualizerDialog_ResolveTheme_LineClassesChange()
    {
        var xml = @"<hello><!-- world --></hello>";

        var getCut = SetUpDialog(out var dialogService);
        await dialogService.ShowDialogAsync<TextVisualizerDialog>(new TextVisualizerDialogViewModel(xml, string.Empty, false), new DialogParameters());
        var cut = getCut();
        cut.WaitForAssertion(() => Assert.True(cut.HasComponent<TextVisualizerDialog>()));

        Assert.NotEmpty(cut.FindAll(".theme-a11y-dark-min"));
    }

    [Fact]
    public async Task Render_TextVisualizerDialog_WithSecret_ShowsWarningFirstOpenAsync()
    {
        const string rawText = """my text with a secret""";

        var getCut = SetUpDialog(out var dialogService, useFileSettings: true);
        await dialogService.ShowDialogAsync<TextVisualizerDialog>(new TextVisualizerDialogViewModel(rawText, string.Empty, ContainsSecret: true), new DialogParameters());
        var cut = getCut();
        cut.WaitForAssertion(() => Assert.True(cut.HasComponent<TextVisualizerDialog>()));

        Assert.Single(cut.FindAll(".block-warning"));
        Assert.False(cut.HasComponent<Virtualize<StringLogLine>>());

        cut.Find(".text-visualizer-unmask-content").Click();

        // Wait for the markup, not ShowSecretsWarning. The warning is rendered by a child component, and bUnit can check the wait
        // after the dialog has rendered but before the child's markup is updated.
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".block-warning")));
        Assert.True(cut.HasComponent<Virtualize<StringLogLine>>());
        var settings = Services.GetRequiredService<IDashboardSettingsRepository>();
        var stored = await settings.GetUnprotectedAsync<TextVisualizerDialog.TextVisualizerDialogSettings>(BrowserStorageKeys.TextVisualizerDialogSettings);
        Assert.Equal(new TextVisualizerDialog.TextVisualizerDialogSettings(SecretsWarningAcknowledged: true), stored.Value);

        await dialogService.ShowDialogAsync<TextVisualizerDialog>(new TextVisualizerDialogViewModel(rawText, string.Empty, ContainsSecret: true), new DialogParameters());
        var reopened = getCut();
        reopened.WaitForAssertion(() => Assert.True(reopened.HasComponent<Virtualize<StringLogLine>>()));
    }

    [Fact]
    public async Task Render_TextVisualizerDialog_WithSecret_DoesNotShowWarningIfSetLocallyFirstOpenAsync()
    {
        const string rawText = """my text with a secret""";

        var localStorage = new TestLocalStorage();
        localStorage.OnGetUnprotectedAsync = _ => new ValueTuple<bool, object>(true, new TextVisualizerDialog.TextVisualizerDialogSettings(SecretsWarningAcknowledged: true));
        var getCut = SetUpDialog(out var dialogService, localStorage: localStorage);
        await dialogService.ShowDialogAsync<TextVisualizerDialog>(new TextVisualizerDialogViewModel(rawText, string.Empty, ContainsSecret: true), new DialogParameters());
        var cut = getCut();
        cut.WaitForAssertion(() => Assert.False(cut.FindComponent<TextVisualizerDialog>().Instance.ShowSecretsWarning));

        cut.WaitForAssertion(() => Assert.False(cut.FindComponent<TextVisualizerDialog>().Instance.ShowSecretsWarning));
        Assert.False(cut.HasComponent<FluentMessageBar>());
        Assert.True(cut.HasComponent<Virtualize<StringLogLine>>());
    }

    [Fact]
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

        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(".button-container")));
    }

    [Fact]
    public async Task Render_TextVisualizerDialog_WithFixedFormat_UsesFixedFormatAndHidesDropdownAsync()
    {
        const string rawText = """export VAR=value""";

        var getCut = SetUpDialog(out var dialogService);
        await dialogService.ShowDialogAsync<TextVisualizerDialog>(new TextVisualizerDialogViewModel(rawText, string.Empty, ContainsSecret: false, FixedFormat: DashboardUIHelpers.PropertiesFormat), new DialogParameters());
        var cut = getCut();
        cut.WaitForAssertion(() => Assert.True(cut.HasComponent<TextVisualizerDialog>()));

        var instance = cut.FindComponent<TextVisualizerDialog>().Instance;

        // Verify the fixed format is used
        Assert.Equal(DashboardUIHelpers.PropertiesFormat, instance.TextVisualizerViewModel.FormatKind);
        Assert.True(instance.HasFixedFormat);

        // Verify the format dropdown is not rendered
        Assert.Empty(cut.FindComponents<FluentSelect<SelectViewModel<string>, SelectViewModel<string>>>());
    }

    [Fact]
    public async Task Render_TextVisualizerDialog_WithFixedJsonFormat_UsesJsonFormatAsync()
    {
        const string rawText = """{"key": "value"}""";

        var getCut = SetUpDialog(out var dialogService);
        await dialogService.ShowDialogAsync<TextVisualizerDialog>(new TextVisualizerDialogViewModel(rawText, string.Empty, ContainsSecret: false, FixedFormat: DashboardUIHelpers.JsonFormat, InitialFormat: DashboardUIHelpers.SqlFormat), new DialogParameters());
        var cut = getCut();
        cut.WaitForAssertion(() => Assert.True(cut.HasComponent<TextVisualizerDialog>()));

        var instance = cut.FindComponent<TextVisualizerDialog>().Instance;

        // Verify the fixed format is used
        Assert.Equal(DashboardUIHelpers.JsonFormat, instance.TextVisualizerViewModel.FormatKind);
        Assert.Equal(
            """
            {
              "key": "value"
            }
            """,
            instance.TextVisualizerViewModel.FormattedText);
        Assert.True(instance.HasFixedFormat);
    }

    [Fact]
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
        cut.WaitForAssertion(() => Assert.True(cut.HasComponent<TextVisualizerDialog>()));

        Assert.Equal(mermaid, cut.FindComponent<TextVisualizer>().Instance.ViewModel.FormattedText);
        Assert.Empty(cut.FindComponents<FluentSelect<SelectViewModel<string>, SelectViewModel<string>>>());
        var footer = cut.Find("fluent-dialog-body [slot='action'] .button-container-right");
        Assert.Collection(footer.Children,
            button => Assert.Equal(Aspire.Dashboard.Resources.ControlsStrings.Download, button.TextContent.Trim()),
            button => Assert.Equal(mermaid, button.GetAttribute("data-text")));

        string? downloadedText = null;
        var download = JSInterop.SetupVoid("downloadStreamAsFile", invocation =>
        {
            var stream = Assert.IsType<DotNetStreamReference>(invocation.Arguments[1]);
            using var reader = new StreamReader(stream.Stream, leaveOpen: true);
            downloadedText = reader.ReadToEnd();
            return true;
        });
        download.SetVoidResult();

        var downloadButton = Assert.Single(cut.FindComponents<FluentButton>(),
            button => button.Find("fluent-button").GetAttribute("data-tooltip") == Aspire.Dashboard.Resources.ControlsStrings.Download);
        await downloadButton.InvokeAsync(downloadButton.Instance.OnClick.InvokeAsync);

        Assert.Equal("resources.mmd", Assert.Single(download.Invocations).Arguments[0]);
        Assert.Equal(mermaid, downloadedText);
    }

    [Theory]
    [InlineData(null, DashboardUIHelpers.PlaintextFormat)]
    [InlineData(DashboardUIHelpers.SqlFormat, DashboardUIHelpers.SqlFormat)]
    public async Task Render_TextVisualizerDialog_SqlOption_CanSelectAndPreservesSelectionAsync(string? initialFormat, string expectedFormat)
    {
        const string query = "SELECT * FROM Products WHERE Id = @id";
        var getCut = SetUpDialog(out var dialogService);
        var content = new TextVisualizerDialogViewModel(query, "commandText", false, InitialFormat: initialFormat);
        await dialogService.ShowDialogAsync<TextVisualizerDialog>(content, new DialogParameters());
        var cut = getCut();
        var dialog = cut.FindComponent<TextVisualizerDialog>();
        var select = cut.FindComponent<FluentSelect<SelectViewModel<string>, SelectViewModel<string>>>();

        Assert.Equal(expectedFormat, dialog.Instance.TextVisualizerViewModel.FormatKind);
        Assert.Equal(query, dialog.Instance.TextVisualizerViewModel.FormattedText);
        var options = select.Instance.Items ?? throw new InvalidOperationException("Expected format options.");
        var sqlOption = options.Single(o => o.Id == DashboardUIHelpers.SqlFormat);
        var markdownOption = options.Single(o => o.Id == DashboardUIHelpers.MarkdownFormat);
        Assert.Equal("SQL", sqlOption.Name);
        Assert.False(select.Instance.OptionDisabled!(sqlOption));
        Assert.False(select.Instance.OptionDisabled!(markdownOption));

        await select.InvokeAsync(() => select.Instance.ValueChanged.InvokeAsync(sqlOption));
        dialog.Render(parameters => parameters.Add(p => p.Content, content));

        Assert.Equal(DashboardUIHelpers.SqlFormat, dialog.Instance.TextVisualizerViewModel.FormatKind);
        Assert.Equal(DashboardUIHelpers.SqlFormat, select.Instance.Value?.Id);
        Assert.Equal(query, dialog.Instance.TextVisualizerViewModel.FormattedText);

        var plaintextOption = options.Single(o => o.Id == DashboardUIHelpers.PlaintextFormat);
        await select.InvokeAsync(() => select.Instance.ValueChanged.InvokeAsync(plaintextOption));
        Assert.Equal(DashboardUIHelpers.PlaintextFormat, dialog.Instance.TextVisualizerViewModel.FormatKind);
        Assert.Equal(query, dialog.Instance.TextVisualizerViewModel.FormattedText);
    }

    [Theory]
    [InlineData("""{"query":"SELECT 1"}""", null, DashboardUIHelpers.JsonFormat)]
    [InlineData("<query>SELECT 1</query>", null, DashboardUIHelpers.XmlFormat)]
    [InlineData("""{"query":"SELECT 1"}""", DashboardUIHelpers.SqlFormat, DashboardUIHelpers.SqlFormat)]
    [InlineData("<query>SELECT 1</query>", DashboardUIHelpers.SqlFormat, DashboardUIHelpers.SqlFormat)]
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

        Assert.Equal(expectedFormat, dialog.TextVisualizerViewModel.FormatKind);
        Assert.False(dialog.HasFixedFormat);
        Assert.Equal(initialFormat is null, select.Instance.OptionDisabled!(options.Single(o => o.Id == DashboardUIHelpers.SqlFormat)));
        Assert.Equal(initialFormat is null, select.Instance.OptionDisabled!(options.Single(o => o.Id == DashboardUIHelpers.MarkdownFormat)));
        if (initialFormat is not null)
        {
            Assert.Equal(text, dialog.TextVisualizerViewModel.FormattedText);
        }
    }

    [Theory]
    [InlineData("SELECT 1")]
    [InlineData("""{"query":"SELECT 1"}""")]
    [InlineData("<query>SELECT 1</query>")]
    public async Task Render_GridValue_SqlFormat_ReachesVisualizerAsync(string text)
    {
        var getCut = SetUpDialog(out var dialogService);

        var gridValue = Render<GridValue>(parameters => parameters
            .Add(p => p.Value, text)
            .Add(p => p.ValueDescription, "commandText")
            .Add(p => p.TextVisualizerFormat, DashboardUIHelpers.SqlFormat));
        await gridValue.FindComponent<FluentButton>().InvokeAsync(() => gridValue.FindComponent<FluentButton>().Instance.OnClick.InvokeAsync());

        Assert.Equal(DashboardUIHelpers.SqlFormat, getCut().FindComponent<TextVisualizerDialog>().Instance.TextVisualizerViewModel.FormatKind);
    }

    [Fact]
    public void Render_TextVisualizer_Sql_EmitsHighlightLanguageAndEncodedContent()
    {
        SetUpDialog(out _);
        var cut = Render<TextVisualizer>(parameters => parameters
            .Add(p => p.ViewModel, new TextVisualizerViewModel("SELECT '<script>'", indentText: true, knownFormat: DashboardUIHelpers.SqlFormat))
            .Add(p => p.Virtualize, false));

        var line = Assert.Single(cut.FindAll(".highlight-line.language-sql"));
        Assert.Equal("sql", line.GetAttribute("data-language"));
        Assert.Equal("SELECT '<script>'", line.GetAttribute("data-content"));
        Assert.Equal("SELECT '<script>'", line.TextContent.Trim());
        Assert.Empty(line.QuerySelectorAll("script"));
    }

    [Theory]
    [InlineData("Microsoft.EntityFrameworkCore.Database.Command", DashboardUIHelpers.SqlFormat, false)]
    [InlineData("Microsoft.EntityFrameworkCore.Database.Command", DashboardUIHelpers.SqlFormat, true)]
    [InlineData("Npgsql.Command", DashboardUIHelpers.SqlFormat, false)]
    [InlineData("Npgsql.Command", DashboardUIHelpers.SqlFormat, true)]
    [InlineData("MySqlConnector.MySqlCommand", DashboardUIHelpers.SqlFormat, false)]
    [InlineData("MySqlConnector.MySqlCommand", DashboardUIHelpers.SqlFormat, true)]
    [InlineData("NHibernate.SQL", DashboardUIHelpers.SqlFormat, false)]
    [InlineData("NHibernate.SQL", DashboardUIHelpers.SqlFormat, true)]
    [InlineData("Microsoft.EntityFrameworkCore.Query", DashboardUIHelpers.PlaintextFormat, false)]
    [InlineData("Microsoft.EntityFrameworkCore.Query", DashboardUIHelpers.PlaintextFormat, true)]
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

        var messageItem = Assert.Single(menuItems, item => item.Text == Aspire.Dashboard.Resources.StructuredLogs.ActionLogMessageText);
        Assert.NotNull(messageItem.OnClick);
        await Renderer.Dispatcher.InvokeAsync(messageItem.OnClick);

        var dialog = getCut().FindComponent<TextVisualizerDialog>();
        Assert.Equal(expectedFormat, dialog.Instance.TextVisualizerViewModel.FormatKind);
        Assert.Equal(message, dialog.Instance.TextVisualizerViewModel.FormattedText);
        Assert.False(dialog.Instance.HasFixedFormat);
    }

    private Func<IRenderedComponent<IComponent>> SetUpDialog(out DashboardDialogService dialogService, ThemeManager? themeManager = null, TestLocalStorage? localStorage = null, bool useFileSettings = false)
    {
        FluentUISetupHelpers.SetupDialogInfrastructure(this, themeManager: themeManager, localStorage: localStorage);
        if (useFileSettings)
        {
            FluentUISetupHelpers.AddFileDashboardSettings(Services);
        }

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
                    childBuilder.Add(p => p.Content, Assert.IsType<TextVisualizerDialogViewModel>(content));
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
            new DashboardFluentLocalizer(new TestStringLocalizer<Aspire.Dashboard.Resources.FluentComponents>()),
            services.GetRequiredService<DimensionManager>()));
        dialogService = Services.GetRequiredService<DashboardDialogService>();
        return () => cut ?? throw new InvalidOperationException("The dialog was not rendered.");
    }
}
