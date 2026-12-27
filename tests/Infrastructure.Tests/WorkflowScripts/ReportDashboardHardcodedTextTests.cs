// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Xunit;

namespace Infrastructure.Tests;

public sealed class ReportDashboardHardcodedTextTests(ITestOutputHelper output)
{
    private const string Dashboard = "src/Aspire.Dashboard";
    private static readonly string s_appPath = Path.Combine(RepoRoot.Path, "eng", "scripts", "report-dashboard-hardcoded-text.cs");

    [Fact]
    public async Task ReportsVisibleTextAndAttributesWithoutFailing()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        Write(workspace, $"{Dashboard}/Components/Example.razor", """
            <h1>Site status</h1>
            <FluentButton
              Title="Start &amp; monitor"
              aria-label='Open status'>
              Start now
            </FluentButton>
            <img alt="Status icon" src="/status.svg">
            <PageTitle>Service health</PageTitle>
            @if (showSearch)
            {
                <FluentSearch Placeholder=Search AriaLabel="Search resources" />
            }
            <span title="Open @name">Welcome @name</span>
            <FluentButton Text="Retry connection" TooltipText="Show details" />
            <kbd title="Jump focus">F6</kbd>
            <FluentSearch title="Console logs filter" />
            <span>No logs found</span>
            <TotalItemsFooter PluralText="Showing 0 parameters" />
            <p>https://example.com/docs is unavailable</p>
            """);

        var result = await RunAsync(workspace);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("", result.StandardError);
        const string path = $"{Dashboard}/Components/Example.razor";
        Assert.Equal(
            [
                $"{path}:1:5: text: \"Site status\"",
                $"{path}:3:10: Title: \"Start & monitor\"",
                $"{path}:4:15: aria-label: \"Open status\"",
                $"{path}:5:3: text: \"Start now\"",
                $"{path}:7:11: alt: \"Status icon\"",
                $"{path}:8:12: text: \"Service health\"",
                $"{path}:11:31: Placeholder: \"Search\"",
                $"{path}:11:49: AriaLabel: \"Search resources\"",
                $"{path}:13:14: title: \"Open\"",
                $"{path}:13:26: text: \"Welcome\"",
                $"{path}:14:21: Text: \"Retry connection\"",
                $"{path}:14:52: TooltipText: \"Show details\"",
                $"{path}:15:13: title: \"Jump focus\"",
                $"{path}:16:22: title: \"Console logs filter\"",
                $"{path}:17:7: text: \"No logs found\"",
                $"{path}:18:31: PluralText: \"Showing 0 parameters\"",
                $"{path}:19:4: text: \"https://example.com/docs is unavailable\"",
                "17 candidate(s) in 1 of 1 Razor file(s).",
            ],
            result.StandardOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries));
    }

    [Fact]
    public async Task IgnoresLocalizedMarkupAndTechnicalValues()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        Write(workspace, $"{Dashboard}/Components/Example.razor", """
            @page "/example"
            @inject IStringLocalizer<Controls> Loc
            @* <FluentButton Text="Razor comment" /> *@
            <!-- <span title="HTML comment">Comment</span> -->
            <style>.badge::before { content: "stylesheet contents"; }</style>
            <script>console.log("script contents");</script>
            <FluentButton
              Id="button-id" Class="primary" Icon="Save"
              AriaLabel="@Loc[nameof(Controls.Save)]"
              Title="@(GetTitle("computed argument"))"
              data-tooltip-content="#tooltip-id" data-testid="Ignore data attributes">
                @Loc[nameof(Controls.Save)]
            </FluentButton>
            <FluentSearch title="@Loc[nameof(ConsoleLogs.ConsoleLogsTextFilter)]" />
            <span>@(NoLogsMessage ?? Loc[nameof(ConsoleLogs.ConsoleLogsNoLogsFound)])</span>
            <TotalItemsFooter PluralText="@Loc[nameof(Resources.TotalItemsFooterParametersPluralText)]" />
            <PauseWarning CaptureType="@Loc[nameof(ConsoleLogs.ConsoleLogsHeader)]" />
            <TotalItemsFooter PauseCaptureType="@Loc[nameof(Traces.TracesHeader)]" />
            <MarkdownRenderer Markdown="@Description" />
            <FluentIconSwitch CheckedTitle="@Loc[nameof(Layout.Pause)]" UncheckedTitle="@Loc[nameof(Layout.Resume)]" />
            <meta content="Not a label" />
            <a href="/example" aria-label="https://example.com/docs">@link</a>
            <span>stderr</span>
            <span>P50</span>
            <span>&nbsp; / 200</span>
            @code {
                private const string Message = "<p>Not markup</p>";
            }
            """);
        Write(workspace, $"{Dashboard}/obj/Generated.razor", "<b>Generated markup</b>");
        Write(workspace, $"{Dashboard}/Example.razor.cs", """var label = "C# source";""");
        Write(workspace, "src/Other/Example.razor", "<b>Other project</b>");

        var result = await RunAsync(workspace);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("", result.StandardError);
        Assert.Equal("0 candidate(s) in 0 of 1 Razor file(s).", result.StandardOutput.TrimEnd());
    }

    [Fact]
    public async Task ReportsTextPassedThroughDashboardComponentParameters()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        const string path = $"{Dashboard}/Components/Example.razor";
        Write(workspace, path, """
            <IconCheckbox AccessibleLabel="Select logs" />
            <AspirePageContentLayout MobileToolbarButtonText="View filters" />
            <TotalItemsFooter PartialText="Showing {0} of {1}" />
            <PropertyGrid NameColumnTitle="Name" ValueColumnTitle="Value" />
            <LogViewer NoLogsMessage="No logs found" />
            <DetailView DetailsTitle="Resource details" />
            <TerminalTitle FallbackTitle="Terminal unavailable" />
            <GridValue ValueDescription="Log value" TextVisualizerTitle="Full log" />
            <PauseWarning CaptureType="Console logs" />
            <TotalItemsFooter PauseCaptureType="Traces" />
            <MarkdownRenderer Markdown="Read the **docs**" />
            <FluentIconSwitch CheckedTitle="Pause" UncheckedTitle="Resume" />
            <span data-tooltip="Copy value" data-tooltip-content="#copy" data-tooltip-option="Text option"></span>
            <GridValue Value="Not available" ValueToVisualize="Full value" />
            <OverviewStatusCard TelemetrySourceName="Unknown source" />
            <TelemetrySourceOverview DisplayName="Unknown app" />
            <TerminalView ResourceName="Unnamed" WindowResourceName="Terminal" />
            <ExceptionDetails ExceptionText="Unknown error" />
            <FluentSelect Value="internal-value" DisplayName="internal-name" ResourceName="internal-resource" />
            """);

        var result = await RunAsync(workspace);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("", result.StandardError);
        Assert.Equal(
            [
                $"{path}:1:32: AccessibleLabel: \"Select logs\"",
                $"{path}:2:51: MobileToolbarButtonText: \"View filters\"",
                $"{path}:3:32: PartialText: \"Showing {{0}} of {{1}}\"",
                $"{path}:4:32: NameColumnTitle: \"Name\"",
                $"{path}:4:56: ValueColumnTitle: \"Value\"",
                $"{path}:5:27: NoLogsMessage: \"No logs found\"",
                $"{path}:6:27: DetailsTitle: \"Resource details\"",
                $"{path}:7:31: FallbackTitle: \"Terminal unavailable\"",
                $"{path}:8:30: ValueDescription: \"Log value\"",
                $"{path}:8:62: TextVisualizerTitle: \"Full log\"",
                $"{path}:9:28: CaptureType: \"Console logs\"",
                $"{path}:10:37: PauseCaptureType: \"Traces\"",
                $"{path}:11:29: Markdown: \"Read the **docs**\"",
                $"{path}:12:33: CheckedTitle: \"Pause\"",
                $"{path}:12:56: UncheckedTitle: \"Resume\"",
                $"{path}:13:21: data-tooltip: \"Copy value\"",
                $"{path}:13:83: data-tooltip-option: \"Text option\"",
                $"{path}:14:19: Value: \"Not available\"",
                $"{path}:14:52: ValueToVisualize: \"Full value\"",
                $"{path}:15:42: TelemetrySourceName: \"Unknown source\"",
                $"{path}:16:39: DisplayName: \"Unknown app\"",
                $"{path}:17:29: ResourceName: \"Unnamed\"",
                $"{path}:17:58: WindowResourceName: \"Terminal\"",
                $"{path}:18:34: ExceptionText: \"Unknown error\"",
                "24 candidate(s) in 1 of 1 Razor file(s).",
            ],
            result.StandardOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries));
    }

    [Fact]
    public async Task IgnoresRenderModeDirectiveButReportsTextOnNextLine()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        const string path = $"{Dashboard}/Example.razor";
        Write(workspace, path, """
            @rendermode RenderMode.InteractiveServer
            Continue to details
            """);

        var result = await RunAsync(workspace);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("", result.StandardError);
        Assert.Equal(
            [$"{path}:2:1: text: \"Continue to details\"", "1 candidate(s) in 1 of 1 Razor file(s)."],
            result.StandardOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries));
    }

    [Fact]
    public async Task FailsOnlyOnFindingsBeyondTheBaseline()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        Write(workspace, "baseline.json", """{"rule":"DashboardHardcodedText","entries":[]}""");
        Write(workspace, $"{Dashboard}/Example.razor", "<button>Save changes</button>\n<span>stderr</span>");

        var result = await RunAsync(workspace, "--fail-on-new", "--baseline", "baseline.json", "--write-baseline", "updated.json");

        Assert.Equal(1, result.ExitCode);
        Assert.Equal($"{Dashboard}/Example.razor:1:9: text: \"Save changes\"", result.StandardOutput.Split('\n')[0].TrimEnd());
        Assert.False(File.Exists(Path.Combine(workspace.Path, "updated.json")));

        var refresh = await RunAsync(workspace, "--write-baseline", "updated.json");
        Assert.Equal(0, refresh.ExitCode);
        var covered = await RunAsync(workspace, "--fail-on-new", "--baseline", "updated.json");

        Assert.Equal(0, covered.ExitCode);
        Assert.Equal("1 candidate(s) in 1 of 1 Razor file(s).\n0 not in the baseline.", covered.StandardOutput.TrimEnd().ReplaceLineEndings("\n"));
    }

    [Theory]
    [InlineData("class Dialog(IDialogService dialogs)", "", "", "dialogs", "null")]
    [InlineData("class Dialog", "[Inject] public IDialogService dialogs { get; set; }", "", "dialogs", "default")]
    [InlineData("class Dialog", "private Microsoft.FluentUI.AspNetCore.Components.IDialogService dialogs;", "", "this.dialogs", "default(string)")]
    [InlineData("class Dialog", "", "IDialogService dialogs", "dialogs", "(string?)null")]
    [InlineData("class Dialog", "public IDialogService? dialogs { get; set; }", "", "dialogs?", "(null)")]
    public async Task ReportsFluentDefaultsAndLiteralMessages(string declaration, string member, string parameters, string receiver, string title)
    {
        using var workspace = TemporaryWorkspace.Create(output);
        Write(workspace, $"{Dashboard}/Example.razor", "<div />");
        Write(workspace, $"{Dashboard}/Dialog.cs", $$"""
            using Microsoft.FluentUI.AspNetCore.Components;
            {{declaration}}
            {
                {{member}}
                void Open({{parameters}})
                {
                    {{receiver}}.ShowConfirmationAsync(("Delete resource?"), title: {{title}});
                    {{receiver}}.ShowConfirmationAsync(message, Loc["Confirmation"], Loc["Yes"], Loc["No"]);
                }
            }
            """);
        Write(workspace, $"{Dashboard}/wwwroot/js/app-example.js", """
            tooltip.innerText = labels.copyError || 'Copy failed';
            Plotly.register({ moduleType: 'locale', format: { shortMonths: ['Jan'] } });
            """);

        var result = await RunAsync(workspace);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(
            [
                "0 candidate(s) in 0 of 1 Razor file(s).",
                $"{Dashboard}/Dialog.cs:7:9: Fluent confirmation message: \"Delete resource?\"",
                $"{Dashboard}/Dialog.cs:7:9: Fluent confirmation title: \"Confirmation\"",
                $"{Dashboard}/Dialog.cs:7:9: Fluent confirmation primaryButton: \"Yes\"",
                $"{Dashboard}/Dialog.cs:7:9: Fluent confirmation secondaryButton: \"No\"",
                "4 candidate(s) from Fluent confirmation dialogs."
            ],
            result.StandardOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries));
    }

    [Theory]
    [InlineData("var dialogs = new OtherDialogService();", "")]
    [InlineData("", "OtherDialogService dialogs")]
    public async Task IgnoresNonFluentReceiversThatShadowFluentMembers(string statement, string parameters)
    {
        using var workspace = TemporaryWorkspace.Create(output);
        Write(workspace, $"{Dashboard}/Example.razor", "<div />");
        Write(workspace, $"{Dashboard}/Dialog.cs", $$"""
            class Dialog
            {
                public IDialogService dialogs { get; set; }
                void Open({{parameters}})
                {
                    {{statement}}
                    dialogs.ShowConfirmationAsync("Not a Fluent dialog");
                }
            }
            """);

        var result = await RunAsync(workspace);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("0 candidate(s) in 0 of 1 Razor file(s).", result.StandardOutput.TrimEnd());
    }

    [Fact]
    public async Task ReportsAnIncompleteScanWhenRazorIsMalformed()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        Write(workspace, "baseline.json", """{"rule":"DashboardHardcodedText","entries":[]}""");
        Write(workspace, $"{Dashboard}/Broken.razor", "<p>Incomplete file</p>\n@(true");
        const string validPath = $"{Dashboard}/Valid.razor";
        Write(workspace, validPath, "<p>Save changes</p>");

        var result = await RunAsync(workspace, "--fail-on-new", "--baseline", "baseline.json", "--write-baseline", "updated.json");

        Assert.Equal(2, result.ExitCode);
        Assert.False(File.Exists(Path.Combine(workspace.Path, "updated.json")));
        Assert.StartsWith($"{Dashboard}/Broken.razor(2,2): Error RZ1006:", result.StandardError);
        Assert.Equal(
            [
                $"{validPath}:1:4: text: \"Save changes\"",
                "Incomplete report: 1 candidate(s) in 1 of 1 successfully parsed Razor file(s); 1 skipped due to parse errors.",
            ],
            result.StandardOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries));
    }

    [Fact]
    public async Task MissingDashboardDoesNotLookLikeAnEmptyReport()
    {
        using var workspace = TemporaryWorkspace.Create(output);

        var result = await RunAsync(workspace);

        Assert.Equal(2, result.ExitCode);
        Assert.Equal("", result.StandardOutput);
        Assert.StartsWith($"Dashboard hardcoded text report could not run: expected {Dashboard}", result.StandardError);
    }

    private Task<ProcessResult> RunAsync(TemporaryWorkspace workspace, params string[] args)
    {
        var dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
        return TestProcessRunner.RunAsync(output, dotnet, ["run", s_appPath, "--", .. args], workspace.Path);
    }

    private static void Write(TemporaryWorkspace workspace, string path, string contents)
    {
        var file = Path.Combine(workspace.Path, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, contents);
    }
}
