// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.CommandLine;
using Aspire.Cli.Configuration;
using Aspire.Cli.DotNet;
using Aspire.Cli.Projects;
using Aspire.Cli.Resources;
using Aspire.Cli.Secrets;
using Aspire.Cli.Utils;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Spectre.Console;

namespace Aspire.Cli.Commands;

internal sealed class DestroyCommand : PipelineCommandBase
{
    internal override HelpGroup HelpGroup => HelpGroup.Deployment;

    private readonly Option<bool> _yesOption;

    public DestroyCommand(IDotNetCliRunner runner, IProjectLocator projectLocator, IFeatures features, ICliHostEnvironment hostEnvironment, IAppHostProjectFactory projectFactory, IConfiguration configuration, IEnvironment environment, AspireSecretsStoreResolver aspireSecretsStoreResolver, ILogger<DestroyCommand> logger, IAnsiConsole ansiConsole,
        TimeProvider timeProvider, CommonCommandServices services)
        : base("destroy", DestroyCommandStrings.Description, runner, projectLocator, features, hostEnvironment, projectFactory, configuration, environment, aspireSecretsStoreResolver, logger, ansiConsole, timeProvider, services)
    {
        TreatUnmatchedTokensAsErrors = true;
        Options.Add(s_listStepsFormatOption);
        Validators.Add(result =>
        {
            if (result.GetResult(s_listStepsFormatOption) is not null && !result.GetValue(s_listStepsOption))
            {
                result.AddError(SharedCommandStrings.PipelineFormatRequiresListSteps);
            }
        });

        _yesOption = new Option<bool>("--yes", "-y")
        {
            Description = DestroyCommandStrings.YesOptionDescription
        };
        Options.Add(_yesOption);

        AddNonInteractiveRequiresYesValidator(this, _yesOption);
    }

    protected override string OperationCompletedPrefix => DestroyCommandStrings.OperationCompletedPrefix;
    protected override string OperationFailedPrefix => DestroyCommandStrings.OperationFailedPrefix;
    protected override string GetOutputPathDescription() => DestroyCommandStrings.OutputPathArgumentDescription;

    protected override Task<string[]> GetRunArgumentsAsync(string? fullyQualifiedOutputPath, string[] unmatchedTokens, string? targetStep, ParseResult parseResult, CancellationToken cancellationToken)
    {
        var baseArgs = new List<string> { "--operation", "publish", "--step", "destroy" };

        if (fullyQualifiedOutputPath != null)
        {
            baseArgs.AddRange(["--output-path", fullyQualifiedOutputPath]);
        }

        var yes = parseResult.GetValue(_yesOption);
        if (yes)
        {
            baseArgs.AddRange(["--yes", "true"]);
        }

        var logLevel = parseResult.GetValue(s_pipelineLogLevelOption);
        if (!string.IsNullOrEmpty(logLevel))
        {
            baseArgs.AddRange(["--log-level", logLevel!]);
        }

        var includeExceptionDetails = parseResult.GetValue(s_includeExceptionDetailsOption);
        if (includeExceptionDetails)
        {
            baseArgs.AddRange(["--include-exception-details", "true"]);
        }

        var environment = parseResult.GetValue(s_environmentOption);
        if (!string.IsNullOrEmpty(environment))
        {
            baseArgs.AddRange(["--environment", environment!]);
        }

        baseArgs.AddRange(unmatchedTokens);

        return Task.FromResult<string[]>([.. baseArgs]);
    }

    protected override string CancellationMessage => DestroyCommandStrings.DestroyCanceled;

    protected override string GetProgressMessage(ParseResult parseResult)
    {
        return "Executing step destroy";
    }
}
