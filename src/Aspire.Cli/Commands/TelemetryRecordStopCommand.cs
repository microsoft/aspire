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
            ? Path.GetFullPath(output, ExecutionContext.WorkingDirectory.FullName)
            : null;
        var all = parseResult.GetValue(s_allOption);

        var running = new List<(string StateFilePath, RecordingState State)>();
        foreach (var (stateFilePath, state) in TelemetryRecordHelpers.ListRecordings(TelemetryRecordHelpers.GetRecordingsDirectory(ExecutionContext.AspireHomeDirectory.FullName)))
        {
            if (state.Status == RecordingConstants.StatusRecording && TelemetryRecordHelpers.IsRecorderRunning(state))
            {
                running.Add((stateFilePath, state));
            }
            else
            {
                // The recorder has finished, or it was killed before it could write its output. An attached `aspire
                // otel record` deletes its own state file, so this is left over from a detached or interrupted one.
                TelemetryRecordHelpers.DeleteStateFile(stateFilePath);
            }
        }

        if (outputPath is not null)
        {
            // Windows and macOS file systems are case-insensitive by default.
            var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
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
                finalState = await InteractionService.ShowStatusAsync(
                    string.Format(CultureInfo.CurrentCulture, TelemetryCommandStrings.RecordStopStopping, state.OutputPath),
                    async () =>
                    {
                        await TelemetryRecordHelpers.RequestStopAsync(httpClient, state, cancellationToken).ConfigureAwait(false);
                        return await TelemetryRecordHelpers.WaitForCompletionAsync(stateFilePath, state.ProcessId, TelemetryRecordHelpers.FinalizeTimeout, _timeProvider, cancellationToken).ConfigureAwait(false);
                    }).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                InteractionService.DisplayError(string.Format(CultureInfo.CurrentCulture, TelemetryCommandStrings.RecordStopTimedOut, state.OutputPath, state.ProcessId));
                failed = true;
                continue;
            }

            TelemetryRecordHelpers.DeleteStateFile(stateFilePath);
            if (!TelemetryRecordHelpers.DisplayResult(InteractionService, finalState, state.OutputPath, recordedCommand: null, out var errorMessage))
            {
                InteractionService.DisplayError(errorMessage);
                failed = true;
            }
        }

        return failed ? CommandResult.Failure(CliExitCodes.DashboardFailure) : CommandResult.Success();
    }
}
