// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using System.Text;
using Aspire.Cli.Backchannel;
using Aspire.Cli.Resources;
using Aspire.Cli.Tests.TestServices;
using Aspire.Cli.Utils;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace Aspire.Cli.Tests.Utils;

public class ConsoleActivityLoggerTests
{
    private static ConsoleActivityLogger CreateLogger(StringBuilder output, bool interactive = true, bool color = true, int? width = null)
    {
        var console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = color ? AnsiSupport.Yes : AnsiSupport.No,
            ColorSystem = color ? ColorSystemSupport.TrueColor : ColorSystemSupport.NoColors,
            Out = new AnsiConsoleOutput(new StringWriter(output)),
            Enrichment = new ProfileEnrichment { UseDefaultEnrichers = false },
        });
        console.Profile.Width = width ?? int.MaxValue;

        var hostEnvironment = interactive
            ? TestHelpers.CreateInteractiveHostEnvironment()
            : TestHelpers.CreateNonInteractiveHostEnvironment();

        return new ConsoleActivityLogger(console, hostEnvironment, forceColor: color);
    }

    [Fact]
    public void Info_WithAlreadyEscapedLiteralBrackets_PreservesContent()
    {
        var output = new StringBuilder();
        var logger = CreateLogger(output, interactive: true, color: true);

        logger.StartTask("step1", "Test Step");
        logger.Info("step1", "[[DBG]] already escaped");

        var result = output.ToString();

        Assert.Contains("[DBG] already escaped", result);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Info_WithAzureDevOpsLoggingCommandWiderThanConsole_WritesCommandOnOnePhysicalLine(bool dim, bool color)
    {
        var output = new StringBuilder();
        var logger = CreateLogger(output, interactive: false, color: color, width: 80);
        const string command = "##vso[task.setvariable variable=CHILD_PUBLISH_COMPLETED_MARKER_FOR_DOWNSTREAM_COLLECTION]true";

        logger.StartTask("publish", "Publish");
        // Pipeline log activities arrive escaped, the same way PipelineCommandBase forwards them.
        logger.Info("publish", $"[[DBG]] dotnet publish /agent/_work/1/s/src/Example.Web/Example.Web.csproj (stdout):   {command.EscapeMarkup()}", dim);

        var lines = output.ToString().Split(Environment.NewLine);

        var commandLine = Assert.Single(lines, line => line.Contains("##vso[", StringComparison.Ordinal));
        Assert.EndsWith($"(publish) i [DBG] dotnet publish /agent/_work/1/s/src/Example.Web/Example.Web.csproj (stdout):   {command}", commandLine);
    }

    [Fact]
    public void Info_WithLongMessageWithoutCiLoggingCommand_StillWrapsAtConsoleWidth()
    {
        var output = new StringBuilder();
        var logger = CreateLogger(output, interactive: false, color: false, width: 80);

        logger.StartTask("publish", "Publish");
        logger.Info("publish", "[[DBG]] " + string.Join(' ', Enumerable.Repeat("ordinary-output", 12)));

        var lines = output.ToString().Split(Environment.NewLine);

        Assert.All(lines, line => Assert.True(line.Length <= 80, $"Line exceeded the console width: '{line}'"));
        Assert.Contains(lines, line => line.StartsWith("ordinary-output", StringComparison.Ordinal));
    }

    [Fact]
    public void Info_WithValidSpectreMarkup_PreservesFormattingMarkup()
    {
        var output = new StringBuilder();
        var logger = CreateLogger(output, interactive: true, color: true);

        logger.StartTask("step1", "Test Step");
        logger.Info("step1", "[bold]important[/] [link=https://example.com]docs[/]");

        var result = output.ToString();

        Assert.Contains("important", result);
        Assert.Contains("docs", result);
        Assert.DoesNotContain("[bold]", result);
        Assert.DoesNotContain("[link=https://example.com]", result);
    }

    [Fact]
    public void WriteSummary_WithMarkdownLinkInPipelineSummary_RendersClickableLink()
    {
        var output = new StringBuilder();
        var logger = CreateLogger(output, interactive: true, color: true);

        var summary = new List<BackchannelPipelineSummaryItem>
        {
            new() { Key = "☁️ Target", Value = "Azure", EnableMarkdown = false },
            new() { Key = "📦 Resource Group", Value = "VNetTest5 [link](https://portal.azure.com/#/resource/subscriptions/sub-id/resourceGroups/VNetTest5/overview)", EnableMarkdown = true },
            new() { Key = "🔑 Subscription", Value = "sub-id", EnableMarkdown = false },
            new() { Key = "🌐 Location", Value = "eastus", EnableMarkdown = false },
        };

        logger.SetFinalResult(true, summary);
        logger.WriteSummary();

        var result = output.ToString();

        // Verify the markdown link was converted to a Spectre link
        Assert.Contains("VNetTest5", result);

        const string expectedUrl =
            @"https://portal\.azure\.com/#/resource/subscriptions/sub-id/resourceGroups/VNetTest5/overview";
        string hyperlinkPattern =
            $@"\u001b\]8;[^;]*;{expectedUrl}\u001b\\.*link.*\u001b\]8;;\u001b\\";
        Assert.Matches(hyperlinkPattern, result);
    }

    [Fact]
    public void WriteSummary_WithMarkdownLinkInPipelineSummary_NoColor_RendersPlainTextWithUrl()
    {
        var output = new StringBuilder();
        var logger = CreateLogger(output, interactive: false, color: false);

        var portalUrl = "https://portal.azure.com/";
        var summary = new List<BackchannelPipelineSummaryItem>
        {
            new() { Key = "📦 Resource Group", Value = $"VNetTest5 [link]({portalUrl})", EnableMarkdown = true },
        };

        logger.SetFinalResult(true, summary);
        logger.WriteSummary();

        var result = output.ToString();

        // When color is disabled, markdown links should be converted to plain text: text (url)
        Assert.Contains($"VNetTest5 link ({portalUrl})", result);
    }

    [Fact]
    public void WriteSummary_WithMarkdownLinkInPipelineSummary_ColorWithoutInteractive_RendersPlainUrl()
    {
        var output = new StringBuilder();
        var logger = CreateLogger(output, interactive: false, color: true);

        var portalUrl = "https://portal.azure.com/";
        var summary = new List<BackchannelPipelineSummaryItem>
        {
            new() { Key = "📦 Resource Group", Value = $"VNetTest5 [link]({portalUrl})", EnableMarkdown = true },
        };

        logger.SetFinalResult(true, summary);
        logger.WriteSummary();

        var result = output.ToString();

        // When color is enabled but interactive output is not supported,
        // HighlightMessage converts Spectre link markup to plain URLs
        Assert.Contains("VNetTest5", result);
        Assert.Contains(portalUrl, result);

        // Should NOT contain the OSC 8 hyperlink escape sequence since we're non-interactive
        Assert.DoesNotContain("\u001b]8;", result);
    }

    [Fact]
    public void WriteSummary_WithPlainTextPipelineSummary_RendersCorrectly()
    {
        var output = new StringBuilder();
        var logger = CreateLogger(output, interactive: true, color: true);

        var summary = new List<BackchannelPipelineSummaryItem>
        {
            new() { Key = "☁️ Target", Value = "Azure", EnableMarkdown = false },
            new() { Key = "🌐 Location", Value = "eastus", EnableMarkdown = false },
        };

        logger.SetFinalResult(true, summary);
        logger.WriteSummary();

        var result = output.ToString();

        Assert.Contains("Azure", result);
        Assert.Contains("eastus", result);
    }

    [Fact]
    public void WriteSummary_WithMarkupCharactersInContent_EscapesCorrectly()
    {
        var output = new StringBuilder();
        var logger = CreateLogger(output, interactive: true, color: true);

        // Pipeline summary with markup characters in key
        var summary = new List<BackchannelPipelineSummaryItem>
        {
            new() { Key = "Key [with] brackets", Value = "plain value", EnableMarkdown = false },
        };

        logger.SetFinalResult(true, summary);

        // Should not throw — markup characters in key must be escaped
        logger.WriteSummary();

        var result = output.ToString();

        // The literal bracket text in the key should appear in output (escaped, not interpreted as markup)
        Assert.Contains("[with]", result);
    }

    [Fact]
    public void WriteSummary_WithMarkupCharactersInContent_NoColor_EscapesCorrectly()
    {
        var output = new StringBuilder();
        var logger = CreateLogger(output, interactive: false, color: false);

        var summary = new List<BackchannelPipelineSummaryItem>
        {
            new() { Key = "Key [with] brackets", Value = "Value [bold]not bold[/]", EnableMarkdown = false },
        };

        logger.SetFinalResult(true, summary);

        // Should not throw — markup characters must be escaped in the non-color path
        logger.WriteSummary();

        var result = output.ToString();

        Assert.Contains("[with]", result);
        Assert.Contains("[bold]not bold[/]", result);
    }

    [Fact]
    public void WriteSummary_WithMarkupCharactersInFailureReason_RendersCorrectly()
    {
        var output = new StringBuilder();
        var logger = CreateLogger(output, interactive: true, color: true);

        logger.StartTask("step1", "Test Step");
        logger.Failure("step1", "Failed");

        // In the real code path, FailureReason values are pre-processed through
        // ConvertTextWithMarkdownFlag which escapes brackets. Simulate that here.
        var records = new[]
        {
            new ConsoleActivityLogger.StepDurationRecord("step1", "Test Step", ConsoleActivityLogger.ActivityState.Failure, TimeSpan.FromSeconds(1.5), "Error: Type[[T]] is invalid [[details]]")
        };
        logger.SetStepDurations(records);
        logger.SetFinalResult(false);

        // Should not throw — failure reason with pre-escaped brackets renders correctly
        logger.WriteSummary();

        var result = output.ToString();

        // The escaped brackets should render as literal brackets in output
        Assert.Contains("Type[T]", result);
    }

    [Fact]
    public void WriteSummary_WithSpectreMarkupInFailureReason_RendersMarkupCorrectly()
    {
        var output = new StringBuilder();
        var logger = CreateLogger(output, interactive: true, color: true);

        logger.StartTask("step1", "Test Step");
        logger.Failure("step1", "Failed");

        // Simulate what happens when ConvertTextWithMarkdownFlag converts
        // markdown like "Failed to provision **storage-roles**: Deployment failed"
        // into Spectre markup.
        var records = new[]
        {
            new ConsoleActivityLogger.StepDurationRecord("step1", "Test Step", ConsoleActivityLogger.ActivityState.Failure, TimeSpan.FromSeconds(1.5), "Failed to provision [bold]storage-roles[/]: Deployment failed")
        };
        logger.SetStepDurations(records);
        logger.SetFinalResult(false);

        logger.WriteSummary();

        var result = output.ToString();

        // The resource name should appear in the output without literal [bold] tags
        Assert.Contains("storage-roles", result);
        Assert.DoesNotContain("[bold]", result);
        Assert.DoesNotContain("[/]", result);
    }

    [Fact]
    public void WriteSummary_WithHierarchicalStepDurations_RendersIndentedTreeOrder()
    {
        var output = new StringBuilder();
        var logger = CreateLogger(output, interactive: false, color: false);

        var records = new[]
        {
            new ConsoleActivityLogger.StepDurationRecord("root", "Prepare", ConsoleActivityLogger.ActivityState.Success, TimeSpan.FromSeconds(10), null, null, 0, 1, TimeSpan.Zero, TimeSpan.FromSeconds(10)),
            new ConsoleActivityLogger.StepDurationRecord("child-a", "Build", ConsoleActivityLogger.ActivityState.Success, TimeSpan.FromSeconds(3), null, "root", 1, 2, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(4)),
            new ConsoleActivityLogger.StepDurationRecord("grandchild", "Package", ConsoleActivityLogger.ActivityState.Success, TimeSpan.FromSeconds(1), null, "child-a", 2, 3, TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(2.5)),
            new ConsoleActivityLogger.StepDurationRecord("child-b", "Publish", ConsoleActivityLogger.ActivityState.Success, TimeSpan.FromSeconds(2), null, "root", 1, 4, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(7)),
            new ConsoleActivityLogger.StepDurationRecord("finalize", "Finalize", ConsoleActivityLogger.ActivityState.Success, TimeSpan.FromSeconds(1), null, null, 0, 5, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(11)),
        };

        logger.SetStepDurations(records);
        logger.SetFinalResult(true);
        logger.WriteSummary();

        var result = output.ToString();

        var prepareIndex = result.IndexOf("Prepare", StringComparison.Ordinal);
        var buildIndex = result.IndexOf("  Build", StringComparison.Ordinal);
        var packageIndex = result.IndexOf("    Package", StringComparison.Ordinal);
        var publishIndex = result.IndexOf("  Publish", StringComparison.Ordinal);
        var finalizeIndex = result.IndexOf("Finalize", StringComparison.Ordinal);

        Assert.True(prepareIndex >= 0);
        Assert.True(buildIndex > prepareIndex);
        Assert.True(packageIndex > buildIndex);
        Assert.True(publishIndex > packageIndex);
        Assert.True(finalizeIndex > publishIndex);
    }

    [Fact]
    public void WriteSummary_WithStepDurations_RendersTimelineScaleAndBars()
    {
        var output = new StringBuilder();
        var logger = CreateLogger(output, interactive: false, color: false);

        var records = new[]
        {
            new ConsoleActivityLogger.StepDurationRecord("root", "Prepare", ConsoleActivityLogger.ActivityState.Success, TimeSpan.FromSeconds(8), null, null, 0, 1, TimeSpan.Zero, TimeSpan.FromSeconds(8)),
            new ConsoleActivityLogger.StepDurationRecord("child", "Publish", ConsoleActivityLogger.ActivityState.Warning, TimeSpan.FromSeconds(2), null, "root", 1, 2, TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(6)),
        };

        logger.SetStepDurations(records);
        logger.SetFinalResult(true);
        logger.WriteSummary();

        var lines = output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Contains(lines, line => line.Contains("Step timeline:", StringComparison.Ordinal));

        var scaleLine = Assert.Single(lines, line => line.Contains('┬'));
        var publishLine = Assert.Single(lines, line => line.Contains("Publish", StringComparison.Ordinal));

        Assert.Matches(@"│[─┬]+│", scaleLine);
        Assert.Contains('│', publishLine);
        Assert.True(publishLine.IndexOf('│') > publishLine.IndexOf("Publish", StringComparison.Ordinal));
        Assert.True(scaleLine.LastIndexOf('│') > scaleLine.IndexOf('│'));
        Assert.True(publishLine.Contains('╶') || publishLine.Contains('╴'));
    }

    [Fact]
    public void WriteSummary_WithMillisecondTimeline_UsesMillisecondStartLabel()
    {
        var output = new StringBuilder();
        var logger = CreateLogger(output, interactive: false, color: false);

        var records = new[]
        {
            new ConsoleActivityLogger.StepDurationRecord("root", "Prepare", ConsoleActivityLogger.ActivityState.Success, TimeSpan.FromMilliseconds(8), null, null, 0, 1, TimeSpan.Zero, TimeSpan.FromMilliseconds(8)),
            new ConsoleActivityLogger.StepDurationRecord("child", "Publish", ConsoleActivityLogger.ActivityState.Success, TimeSpan.FromMilliseconds(2), null, "root", 1, 2, TimeSpan.FromMilliseconds(4), TimeSpan.FromMilliseconds(6)),
        };

        logger.SetStepDurations(records);
        logger.SetFinalResult(true);
        logger.WriteSummary();

        var lines = output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        var timelineLabelLine = Assert.Single(lines, line => line.Contains(SharedCommandStrings.PipelineStepTimelineLabel, StringComparison.Ordinal));

        Assert.Contains("0ms", timelineLabelLine);
        Assert.DoesNotContain("0s", timelineLabelLine);
        Assert.Contains("8.00ms", timelineLabelLine);
    }

    [Fact]
    public void WriteSummary_WithSubColumnDuration_RendersPointMarker()
    {
        var output = new StringBuilder();
        var logger = CreateLogger(output, interactive: false, color: false);

        var records = new[]
        {
            new ConsoleActivityLogger.StepDurationRecord("root", "Prepare", ConsoleActivityLogger.ActivityState.Success, TimeSpan.FromMilliseconds(100), null, null, 0, 1, TimeSpan.Zero, TimeSpan.FromMilliseconds(100)),
            new ConsoleActivityLogger.StepDurationRecord("tiny", "Package", ConsoleActivityLogger.ActivityState.Success, TimeSpan.FromMilliseconds(0.1), null, "root", 1, 2, TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10.1)),
        };

        logger.SetStepDurations(records);
        logger.SetFinalResult(true);
        logger.WriteSummary();

        var lines = output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        var packageLine = Assert.Single(lines, line => line.Contains("Package", StringComparison.Ordinal));

        Assert.Contains('╴', packageLine);
    }

    [Fact]
    public void WriteSummary_WithZeroDuration_UsesTimelineStartUnit()
    {
        var output = new StringBuilder();
        var logger = CreateLogger(output, interactive: false, color: false);

        var records = new[]
        {
            new ConsoleActivityLogger.StepDurationRecord("root", "Prepare", ConsoleActivityLogger.ActivityState.Success, TimeSpan.FromSeconds(8), null, null, 0, 1, TimeSpan.Zero, TimeSpan.FromSeconds(8)),
            new ConsoleActivityLogger.StepDurationRecord("zero", "Zero event", ConsoleActivityLogger.ActivityState.Success, TimeSpan.Zero, null, "root", 1, 2, TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(4)),
        };

        logger.SetStepDurations(records);
        logger.SetFinalResult(true);
        logger.WriteSummary();

        var lines = output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        var zeroEventLine = Assert.Single(lines, line => line.Contains("Zero event", StringComparison.Ordinal));

        Assert.Contains("0s", zeroEventLine);
        Assert.DoesNotContain("μs", zeroEventLine);
    }

    [Fact]
    public void WriteSummary_WithoutDurationRecords_DoesNotRenderStepsSummary()
    {
        var output = new StringBuilder();
        var logger = CreateLogger(output, interactive: false, color: false);

        logger.SetStepDurations([]);
        logger.SetFinalResult(true);
        logger.WriteSummary();

        Assert.DoesNotContain(SharedCommandStrings.PipelineStepsSummaryTitle, output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void WriteSummary_WithDeepNesting_SkipsTimelineToPreserveStepNames()
    {
        var output = new StringBuilder();
        var logger = CreateLogger(output, interactive: false, color: false, width: 60);

        var records = new[]
        {
            new ConsoleActivityLogger.StepDurationRecord("root", "Prepare", ConsoleActivityLogger.ActivityState.Success, TimeSpan.FromSeconds(8), null, null, 0, 1, TimeSpan.Zero, TimeSpan.FromSeconds(8)),
            new ConsoleActivityLogger.StepDurationRecord("deep", "Publish", ConsoleActivityLogger.ActivityState.Success, TimeSpan.FromSeconds(2), null, "root", 12, 2, TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(6)),
        };

        logger.SetStepDurations(records);
        logger.SetFinalResult(true);
        logger.WriteSummary();

        var lines = output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        var deepPublishLine = Assert.Single(lines, line => line.Contains("Publish", StringComparison.Ordinal));

        Assert.DoesNotContain(lines, line => line.Contains(SharedCommandStrings.PipelineStepTimelineLabel, StringComparison.Ordinal));
        Assert.DoesNotContain(lines, line => line.Contains('┬'));
        Assert.DoesNotContain('│', deepPublishLine);
        Assert.Contains(new string(' ', 24) + "Publish", deepPublishLine);
    }

    [Fact]
    public void Info_WithDimAndBracketsInMessage_DoesNotThrow()
    {
        var output = new StringBuilder();
        var logger = CreateLogger(output, interactive: true, color: true);

        logger.StartTask("step1", "Test Step");

        // Simulates what PipelineCommandBase does for Debug/Trace log messages from EF tool output:
        // prefixedMessage = "[[DBG]] dotnet-ef output: Executing command 'ef-tool-start'."
        // which is then passed with dim: true
        var exception = Record.Exception(() =>
            logger.Info("step1", "[[DBG]] dotnet-ef output: Executing command 'ef-tool-start'.", dim: true));

        Assert.Null(exception);

        var result = output.ToString();
        Assert.Contains("[DBG]", result);
        Assert.Contains("ef-tool-start", result);
    }

    [Fact]
    public async Task Spinner_DoesNotPropagate_CursorMoveLeftFailureFromLegacyBackend()
    {
        // Regression test for the crash:
        //   "The value must be greater than or equal to zero and less than the
        //    console's buffer size in that dimension. (Parameter 'left')"
        // which surfaced from `aspire publish` when the spinner's MoveLeft raced
        // with concurrent WriteLine output and the cursor was at column 0.
        // Spectre's LegacyConsoleCursor (used whenever ANSI is disabled) does
        // an unguarded `Console.CursorLeft -= 1` that throws in that case.
        // The spinner must tolerate that failure rather than faulting the task.
        var output = new StringBuilder();
        var inner = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Out = new AnsiConsoleOutput(new StringWriter(output)),
            Enrichment = new ProfileEnrichment { UseDefaultEnrichers = false },
        });
        var console = new ThrowingCursorConsole(inner);
        var logger = new ConsoleActivityLogger(console, TestHelpers.CreateInteractiveHostEnvironment(), forceColor: false);

        logger.StartSpinner();

        // Poll for the spinner to actually run rather than waiting a fixed wall-clock
        // duration. Under thread-pool starvation the spinner task may not get scheduled
        // for a while, so a fixed Task.Delay would be timing-dependent and flaky.
        var sw = Stopwatch.StartNew();
        while (console.MoveLeftCallCount == 0 && sw.Elapsed < TimeSpan.FromSeconds(10))
        {
            await Task.Delay(50);
        }

        // StopSpinnerAsync awaits the spinner task, so any unhandled exception
        // inside the loop or the finally block would be observed and rethrown here.
        await logger.StopSpinnerAsync();

        Assert.True(console.MoveLeftCallCount > 0, "Expected the spinner to attempt at least one MoveLeft.");
        Assert.True(console.ShowHideCallCount >= 2, "Expected the spinner to attempt both Hide (at start) and Show (in finally).");
    }

    [Fact]
    public async Task Spinner_DoesNotCrash_WhenWriteLineRunsConcurrently()
    {
        // Belt-and-braces test that the spinner's draw and the activity WriteLine
        // calls do not produce an unhandled exception when interleaved on a console
        // whose cursor uses the legacy (non-ANSI) backend semantics.
        var output = new StringBuilder();
        var inner = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Out = new AnsiConsoleOutput(new StringWriter(output)),
            Enrichment = new ProfileEnrichment { UseDefaultEnrichers = false },
        });
        var console = new ThrowingCursorConsole(inner);
        var logger = new ConsoleActivityLogger(console, TestHelpers.CreateInteractiveHostEnvironment(), forceColor: false);

        logger.StartSpinner();

        // Hammer WriteLine from multiple threads while the spinner is ticking.
        var writers = Enumerable.Range(0, 4).Select(threadIndex => Task.Run(() =>
        {
            for (var i = 0; i < 50; i++)
            {
                logger.Progress($"step-{threadIndex}", $"working {i}");
            }
        })).ToArray();

        await Task.WhenAll(writers);
        await logger.StopSpinnerAsync();
    }

    [Fact]
    public async Task UpdateTaskStatus_WhenSpinnerRunning_ShowsStatusNextToSpinnerWithoutWritingItToScrollback()
    {
        const string Status = "Operation still in progress (00:00:05 elapsed)...";
        var output = new StringBuilder();
        var logger = CreateLogger(output, interactive: true, color: true);

        logger.StartTask("step1", "Test Step", "Starting");
        logger.StartSpinner();
        logger.UpdateTaskStatus("step1", "task1", Status);

        // The status is drawn on the spinner row immediately, but is longer than the line that replaces it.
        // That line must not inherit the tail of the status.
        logger.Success("step1", "Done");
        await logger.StopSpinnerAsync();

        var result = output.ToString();
        Assert.Contains(Status, result);
        Assert.Equal(
            [
                "(Test Step) → Starting",
                "(Test Step) ✓ Done"
            ],
            TerminalScreen.GetActivityLogRows(result));
    }

    [Fact]
    public async Task ClearTaskStatus_ShowsStatusOfPreviouslyUpdatedTask()
    {
        var output = new StringBuilder();
        var logger = CreateLogger(output, interactive: true, color: true);

        logger.StartSpinner();
        logger.UpdateTaskStatus("step1", "task-a", "first task status");
        logger.UpdateTaskStatus("step1", "task-b", "second task status");
        logger.ClearTaskStatus("task-b");
        await logger.StopSpinnerAsync();

        var result = output.ToString();
        Assert.True(
            result.LastIndexOf("first task status", StringComparison.Ordinal) > result.LastIndexOf("second task status", StringComparison.Ordinal),
            "Expected the status of the first task to be shown again after the second task was cleared.");
    }

    [Fact]
    public async Task UpdateTaskStatus_WhenSpinnerRunning_ShowsPlainTextOfMarkup()
    {
        var output = new StringBuilder();
        var logger = CreateLogger(output, interactive: true, color: true);

        logger.StartSpinner();
        logger.UpdateTaskStatus("step1", "task1", "Deploying [bold]web[/] [[ready]]");
        await logger.StopSpinnerAsync();

        Assert.Contains("Deploying web [ready]", output.ToString());
    }

    [Fact]
    public async Task UpdateTaskStatus_WhenSpinnerRunning_TruncatesStatusToConsoleWidth()
    {
        var output = new StringBuilder();
        var logger = CreateLogger(output, interactive: true, color: true, width: 30);

        logger.StartSpinner();
        logger.UpdateTaskStatus("step1", "task1", new string('x', 100));
        await logger.StopSpinnerAsync();

        // 30 columns, minus the last column, the spinner and its trailing space leaves 27 cells for the status.
        var result = output.ToString();
        Assert.Contains(new string('x', 24) + "...", result);
        Assert.DoesNotContain(new string('x', 25), result);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UpdateTaskStatus_WithoutSpinner_AppendsProgressLineForEachUpdate(bool interactive)
    {
        var output = new StringBuilder();
        var logger = CreateLogger(output, interactive, color: false);

        logger.StartTask("step1", "Test Step", "Starting");
        logger.UpdateTaskStatus("step1", "task1", "first status");
        logger.UpdateTaskStatus("step1", "task1", "second status");

        Assert.Equal(
            [
                "(Test Step) → Starting",
                "(Test Step) → first status",
                "(Test Step) → second status"
            ],
            TerminalScreen.GetActivityLogRows(output.ToString()));
    }

    [Fact]
    public async Task UpdateTaskStatus_DoesNotCrash_WhenRunningConcurrentlyWithWriteLine()
    {
        var output = new StringBuilder();
        var inner = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Out = new AnsiConsoleOutput(new StringWriter(output)),
            Enrichment = new ProfileEnrichment { UseDefaultEnrichers = false },
        });
        var console = new ThrowingCursorConsole(inner);
        var logger = new ConsoleActivityLogger(console, TestHelpers.CreateInteractiveHostEnvironment(), forceColor: false);

        logger.StartSpinner();

        var writers = Enumerable.Range(0, 4).Select(threadIndex => Task.Run(() =>
        {
            for (var i = 0; i < 50; i++)
            {
                logger.UpdateTaskStatus($"step-{threadIndex}", $"task-{threadIndex}", $"working {i}");
                logger.Progress($"step-{threadIndex}", $"progress {i}");
            }

            logger.ClearTaskStatus($"task-{threadIndex}");
        })).ToArray();

        await Task.WhenAll(writers);
        await logger.StopSpinnerAsync();
    }

    [Theory]
    [InlineData("short", 10, "short")]
    [InlineData("0123456789", 10, "0123456789")]
    [InlineData("0123456789", 8, "01234...")]
    [InlineData("0123456789", 3, null)]
    [InlineData("0123456789", 0, null)]
    // Each of these characters occupies two cells.
    [InlineData("日本語日本語", 12, "日本語日本語")]
    [InlineData("日本語日本語", 8, "日本...")]
    public void TruncateToCells_LimitsTextToTheNumberOfCells(string text, int maxCells, string? expected)
    {
        Assert.Equal(expected, ConsoleActivityLogger.TruncateToCells(text, maxCells));
    }

    [Fact]
    public void ToSingleLinePlainText_RemovesMarkupAndLineBreaks()
    {
        Assert.Equal("a  b c [d]", ConsoleActivityLogger.ToSingleLinePlainText("a\r\nb\t[bold]c[/] [[d]]"));
    }

    // Wraps a real IAnsiConsole but substitutes an IAnsiConsoleCursor whose Move(Left, _)
    // always throws ArgumentOutOfRangeException, mimicking Spectre's LegacyConsoleCursor
    // when System.Console.CursorLeft would be driven negative.
    private sealed class ThrowingCursorConsole : IAnsiConsole
    {
        private readonly IAnsiConsole _inner;
        private readonly ThrowingCursor _cursor = new();

        public ThrowingCursorConsole(IAnsiConsole inner)
        {
            _inner = inner;
        }

        public int MoveLeftCallCount => _cursor.MoveLeftCallCount;
        public int ShowHideCallCount => _cursor.ShowHideCallCount;

        public Profile Profile => _inner.Profile;
        public IAnsiConsoleCursor Cursor => _cursor;
        public IAnsiConsoleInput Input => _inner.Input;
        public IExclusivityMode ExclusivityMode => _inner.ExclusivityMode;
        public RenderPipeline Pipeline => _inner.Pipeline;

        public void Clear(bool home) => _inner.Clear(home);
        public void Write(IRenderable renderable) => _inner.Write(renderable);
        public void WriteAnsi(Action<AnsiWriter> action) => _inner.WriteAnsi(action);
    }

    private sealed class ThrowingCursor : IAnsiConsoleCursor
    {
        private int _moveLeftCallCount;

        public int MoveLeftCallCount => _moveLeftCallCount;
        public int ShowHideCallCount { get; private set; }

        public void Show(bool show)
        {
            ShowHideCallCount++;
            // Simulate Spectre's LegacyConsoleCursor.Show, which sets
            // System.Console.CursorVisible and can throw IOException when stdout is
            // redirected or attached to a non-tty.
            throw new IOException("Simulated legacy cursor visibility failure.");
        }

        public void Move(CursorDirection direction, int steps)
        {
            if (direction == CursorDirection.Left)
            {
                Interlocked.Increment(ref _moveLeftCallCount);
                // Simulate the worst-case legacy backend behavior: every MoveLeft fails
                // as if Console.CursorLeft were already 0. The production code must
                // swallow this so the spinner task does not fault. We intentionally use
                // the same "left" parameter name that System.Console.SetCursorPosition
                // throws with, to mirror the real-world exception users see.
#pragma warning disable CA2208 // Instantiate argument exceptions correctly
                throw new ArgumentOutOfRangeException("left", -1, "Simulated legacy cursor failure.");
#pragma warning restore CA2208
            }
        }

        public void SetPosition(int column, int line)
        {
        }
    }
}
