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

internal sealed class DeployCommand : PipelineCommandBase
{
    internal override HelpGroup HelpGroup => HelpGroup.Deployment;

    private readonly Option<bool> _clearCacheOption;
    private readonly Option<string?> _sliceOption = new("--slice")
    {
        Description = DeployCommandStrings.SliceOptionDescription
    };
    private readonly Option<string?> _sliceTagOption = new("--slice-tag")
    {
        Description = DeployCommandStrings.SliceTagOptionDescription
    };
    private readonly Option<bool> _allowDependencyChangesOption = new("--allow-dependency-changes")
    {
        Description = DeployCommandStrings.AllowDependencyChangesOptionDescription
    };

    public DeployCommand(IDotNetCliRunner runner, IProjectLocator projectLocator, IFeatures features, ICliHostEnvironment hostEnvironment, IAppHostProjectFactory projectFactory, IConfiguration configuration, IEnvironment environment, AspireSecretsStoreResolver aspireSecretsStoreResolver, ILogger<DeployCommand> logger, IAnsiConsole ansiConsole,
        CommonCommandServices services)
        : base("deploy", DeployCommandStrings.Description, runner, projectLocator, features, hostEnvironment, projectFactory, configuration, environment, aspireSecretsStoreResolver, logger, ansiConsole, services)
    {
        _clearCacheOption = new Option<bool>("--clear-cache")
        {
            Description = DeployCommandStrings.ClearCacheOptionDescription
        };
        Options.Add(_clearCacheOption);
        Options.Add(_allowDependencyChangesOption);
        AppHostLauncher.AddSliceOptions(this, _sliceOption, _sliceTagOption);
        Validators.Add(result =>
        {
            var hasSelection = result.GetValue(_sliceOption) is not null || result.GetValue(_sliceTagOption) is not null;
            if (hasSelection && result.GetValue(_clearCacheOption))
            {
                result.AddError(DeployCommandStrings.SliceCannotClearCache);
            }
            if (hasSelection && result.GetValue(s_listStepsOption))
            {
                result.AddError(DeployCommandStrings.SliceCannotListSteps);
            }
            if (!hasSelection && result.GetValue(_allowDependencyChangesOption))
            {
                result.AddError(DeployCommandStrings.AllowDependencyChangesRequiresSlice);
            }
        });
    }

    protected override string OperationCompletedPrefix => DeployCommandStrings.OperationCompletedPrefix;
    protected override string OperationFailedPrefix => DeployCommandStrings.OperationFailedPrefix;
    protected override string GetOutputPathDescription() => DeployCommandStrings.OutputPathArgumentDescription;

    protected override Task<string[]> GetRunArgumentsAsync(string? fullyQualifiedOutputPath, string[] unmatchedTokens, string? targetStep, ParseResult parseResult, CancellationToken cancellationToken)
    {
        // The launched AppHost can differ from the artifact inspected by the capability check.
        // An older host must see an unknown step, not a request for a full deployment.
        var baseArgs = new List<string> { "--operation", "publish", "--step", RequiresSliceDeployment(parseResult) ? "deploy-slice" : "deploy" };

        if (fullyQualifiedOutputPath != null)
        {
            baseArgs.AddRange(["--output-path", fullyQualifiedOutputPath]);
        }

        var clearCache = parseResult.GetValue(_clearCacheOption);
        if (clearCache)
        {
            baseArgs.AddRange(["--clear-cache", "true"]);
        }

        baseArgs.AddRange(GetCommandArgs(parseResult));

        // Add --log-level and --envionment flags if specified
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

    protected override string CancellationMessage => DeployCommandStrings.DeploymentCanceled;

    protected override string? GetTargetStepName(ParseResult parseResult) => "deploy";

    protected override bool RequiresSliceDeployment(ParseResult parseResult) =>
        parseResult.GetValue(_sliceOption) is not null || parseResult.GetValue(_sliceTagOption) is not null;

    protected override string[] GetCommandArgs(ParseResult parseResult)
    {
        var args = new List<string>();
        if (parseResult.GetValue(_sliceOption) is { } slice)
        {
            args.AddRange(["--slice", slice]);
        }
        if (parseResult.GetValue(_sliceTagOption) is { } tag)
        {
            args.AddRange(["--slice-tag", tag]);
        }
        if (parseResult.GetValue(_allowDependencyChangesOption))
        {
            args.AddRange(["--allow-dependency-changes", "true"]);
        }

        return [.. args];
    }

    protected override string GetProgressMessage(ParseResult parseResult)
    {
        return "Executing step deploy";
    }
}
