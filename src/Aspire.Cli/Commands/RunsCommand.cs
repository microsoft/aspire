// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.CommandLine;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Aspire.Cli.Interaction;
using Aspire.Cli.Resources;
using Aspire.Cli.Utils;
using Aspire.Hosting.Utils;
using Aspire.Shared;
using Microsoft.Extensions.Logging;
using Spectre.Console;

namespace Aspire.Cli.Commands;

internal sealed class RunsCommand : BaseCommand
{
    internal override HelpGroup HelpGroup => HelpGroup.Monitoring;

    private static readonly Option<string?> s_appHostOption = new("--apphost")
    {
        Description = SharedCommandStrings.AppHostOptionDescription
    };
    private static readonly Option<string?> s_dataDirectoryOption = new("--data-directory")
    {
        Description = RunCommandStrings.DataDirectoryOptionDescription
    };
    private static readonly Option<OutputFormat> s_formatOption = new("--format")
    {
        Description = SharedCommandStrings.FormatOptionDescription
    };

    private readonly IEnvironment _environment;
    private readonly ILogger<RunsCommand> _logger;

    public RunsCommand(CommonCommandServices services, IEnvironment environment, ILogger<RunsCommand> logger)
        : base("runs", RunCommandStrings.RunsDescription, services)
    {
        _environment = environment;
        _logger = logger;
        Options.Add(s_appHostOption);
        Options.Add(s_dataDirectoryOption);
        Options.Add(s_formatOption);
    }

    protected override Task<CommandResult> ExecuteAsync(ParseResult parseResult, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var workingDirectory = ExecutionContext.WorkingDirectory.FullName;
            var appHost = parseResult.GetValue(s_appHostOption);
            var appHostPath = appHost is null ? null : Path.GetFullPath(appHost, workingDirectory);
            var dataDirectory = DashboardHistoryResolver.ResolveDataDirectory(parseResult.GetValue(s_dataDirectoryOption), workingDirectory, _environment);
            var runs = DashboardRunHistory.ReadRuns(dataDirectory, appHostPath, PathNormalizer.ResolveToFilesystemPath).ToArray();
            if (parseResult.GetValue(s_formatOption) == OutputFormat.Json)
            {
                InteractionService.DisplayRawText(
                    JsonSerializer.Serialize(runs, RunsCommandJsonContext.Default.DashboardRunInfoArray),
                    ConsoleOutput.Standard);
            }
            else if (runs.Length == 0)
            {
                InteractionService.DisplayMessage(KnownEmojis.Information, RunCommandStrings.NoRunsFound);
            }
            else
            {
                var table = new Table();
                table.AddBoldColumn(RunCommandStrings.RunId);
                table.AddBoldColumn(RunCommandStrings.Application);
                table.AddBoldColumn(RunCommandStrings.AppHost);
                table.AddBoldColumn(RunCommandStrings.StartedUtc);
                table.AddBoldColumn(RunCommandStrings.Compatible);

                foreach (var run in runs)
                {
                    table.AddRow(
                        new Text(run.RunId),
                        new Text(run.ApplicationName ?? "-"),
                        new Text(DashboardRunHistory.GetAppHostPath(run.Metadata) ?? "-"),
                        new Text(run.StartedAtUtc.ToString("u", CultureInfo.InvariantCulture)),
                        new Text(run.IsCompatible ? RunCommandStrings.Yes : RunCommandStrings.No));
                }
                InteractionService.DisplayRenderable(table);
            }

            return Task.FromResult(CommandResult.Success());
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException)
        {
            _logger.LogDebug(exception, "Could not list retained Dashboard runs.");
            return Task.FromResult(CommandResult.Failure(CliExitCodes.InvalidCommand, RunCommandStrings.ListRunsFailed));
        }
    }
}

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(DashboardRunInfo[]))]
internal sealed partial class RunsCommandJsonContext : JsonSerializerContext;
