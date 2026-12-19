// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.CommandLine;
using System.Globalization;
using Aspire.Cli.Interaction;
using Aspire.Cli.Resources;
using Aspire.Shared.Recording;

namespace Aspire.Cli.Commands;

/// <summary>
/// Stops recordings started with <c>aspire otel record --detach</c>: <c>aspire otel record stop</c>.
/// </summary>
internal sealed class TelemetryRecordStopCommand : BaseCommand
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly TimeProvider _timeProvider;

    private static readonly Option<string?> s_outputOption = new("--output", "-o")
    {
        Description = TelemetryCommandStrings.RecordStopOutputOptionDescription
    };

    private static readonly Option<bool> s_allOption = new("--all")
    {
        Description = TelemetryCommandStrings.RecordStopAllOptionDescription
    };

    public TelemetryRecordStopCommand(IHttpClientFactory httpClientFactory, TimeProvider timeProvider, CommonCommandServices services)
        : base("stop", TelemetryCommandStrings.RecordStopDescription, services)
    {
        _httpClientFactory = httpClientFactory;
        _timeProvider = timeProvider;

        Options.Add(s_outputOption);
        Options.Add(s_allOption);
    }

    internal override HelpGroup HelpGroup => HelpGroup.Monitoring;

    protected override async Task<CommandResult> ExecuteAsync(ParseResult parseResult, CancellationToken cancellationToken)
    {
        var outputPath = parseResult.GetValue(s_outputOption) is { } output
            ? TelemetryRecordHelpers.NormalizeOutputPath(output, ExecutionContext.WorkingDirectory.FullName)
            : null;
        var all = parseResult.GetValue(s_allOption);

        var running = new List<(string StateFilePath, RecordingState State)>();
        foreach (var (stateFilePath, state) in TelemetryRecordHelpers.ListRecordings(TelemetryRecordHelpers.GetRecordingsDirectory(ExecutionContext.AspireHomeDirectory.FullName)))
        {
            if (state.Status == RecordingConstants.StatusRecording && TelemetryRecordHelpers.IsRecorderRunning(state))
            {
                running.Add((stateFilePath, state));
            }
            else if (!TelemetryRecordHelpers.IsOwnedByRunningLauncher(state))
            {
                // The recorder has finished, or it was killed before it could write its output, and no attached
                // `aspire otel record` is waiting to read its final status: the file is left over.
                TelemetryRecordHelpers.DeleteStateFile(stateFilePath);
            }
        }

        if (outputPath is not null)
        {
            // Windows and macOS file systems are case-insensitive by default.
            var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            // The recorder stores its output path without a trailing separator, and outputPath was normalized the same way.
            running = running.Where(r => string.Equals(r.State.OutputPath, outputPath, comparison)).ToList();
        }

        if (running.Count == 0)
        {
            InteractionService.DisplayMessage(KnownEmojis.Information, outputPath is null
                ? TelemetryCommandStrings.RecordStopNoneRunning
                : string.Format(CultureInfo.CurrentCulture, TelemetryCommandStrings.RecordStopNoneForOutput, outputPath));
            return CommandResult.Success();
        }

        if (running.Count > 1 && !all)
        {
            var list = string.Join(Environment.NewLine, running.Select(r => $"  {r.State.OutputPath}"));
            return CommandResult.Failure(CliExitCodes.InvalidCommand, string.Format(CultureInfo.CurrentCulture, TelemetryCommandStrings.RecordStopMultipleRunning, "--output", "--all", list));
        }

        using var httpClient = _httpClientFactory.CreateClient();
        var failed = false;
        foreach (var (stateFilePath, state) in running)
        {
            RecordingState? finalState;
            try
            {
                var stopRequest = await TelemetryRecordHelpers.RequestStopAsync(httpClient, state, cancellationToken).ConfigureAwait(false);
                if (stopRequest.Outcome == StopRequestOutcome.Rejected)
                {
                    // A refused request won't make the recorder stop, so waiting the full finalize time would only delay
                    // the error. An unreachable recorder is different: it's usually already stopping, so wait for it.
                    InteractionService.DisplayError(string.Format(
                        CultureInfo.CurrentCulture,
                        TelemetryCommandStrings.RecordStopRejected,
                        state.OutputPath,
                        stopRequest.StatusCode?.ToString(CultureInfo.InvariantCulture) ?? "-"));
                    failed = true;
                    continue;
                }

                finalState = await InteractionService.ShowStatusAsync(
                    string.Format(CultureInfo.CurrentCulture, TelemetryCommandStrings.RecordStopStopping, state.OutputPath),
                    () => TelemetryRecordHelpers.WaitForCompletionAsync(stateFilePath, state.ProcessId, TelemetryRecordHelpers.FinalizeTimeout, _timeProvider, cancellationToken)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                InteractionService.DisplayError(string.Format(CultureInfo.CurrentCulture, TelemetryCommandStrings.RecordStopTimedOut, state.OutputPath, state.ProcessId));
                failed = true;
                continue;
            }

            // A recording started attached in another terminal keeps its state file: that CLI reads the final status
            // after the recorder exits, then deletes it.
            if (!TelemetryRecordHelpers.IsOwnedByRunningLauncher(state))
            {
                TelemetryRecordHelpers.DeleteStateFile(stateFilePath);
            }

            if (!TelemetryRecordHelpers.DisplayResult(InteractionService, finalState, state.OutputPath, recordedCommand: null, out var errorMessage))
            {
                InteractionService.DisplayError(errorMessage);
                failed = true;
            }
        }

        return failed ? CommandResult.Failure(CliExitCodes.DashboardFailure) : CommandResult.Success();
    }
}
