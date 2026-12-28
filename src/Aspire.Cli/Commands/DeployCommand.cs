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
    private readonly Option<bool> _yesOption;

    public DeployCommand(IDotNetCliRunner runner, IProjectLocator projectLocator, IFeatures features, ICliHostEnvironment hostEnvironment, IAppHostProjectFactory projectFactory, IConfiguration configuration, IEnvironment environment, AspireSecretsStoreResolver aspireSecretsStoreResolver, ILogger<DeployCommand> logger, IAnsiConsole ansiConsole,
        CommonCommandServices services)
        : base("deploy", DeployCommandStrings.Description, runner, projectLocator, features, hostEnvironment, projectFactory, configuration, environment, aspireSecretsStoreResolver, logger, ansiConsole, services)
    {
        _clearCacheOption = new Option<bool>("--clear-cache")
        {
            Description = DeployCommandStrings.ClearCacheOptionDescription
        };
        Options.Add(_clearCacheOption);

        _yesOption = new Option<bool>("--yes", "-y")
        {
            Description = DeployCommandStrings.YesOptionDescription
        };
        Options.Add(_yesOption);
    }

    protected override string OperationCompletedPrefix => DeployCommandStrings.OperationCompletedPrefix;
    protected override string OperationFailedPrefix => DeployCommandStrings.OperationFailedPrefix;
    protected override string GetOutputPathDescription() => DeployCommandStrings.OutputPathArgumentDescription;

    protected override string? GetMinimumHostingVersionRequired(ParseResult parseResult)
    {
        // This is a runtime capability check: identity overrides must not make an older
        // AppHost appear to support the newer state-consent behavior.
        return parseResult.GetValue(_clearCacheOption) &&
            !parseResult.GetValue(s_listStepsOption) &&
            !parseResult.GetValue(_yesOption) &&
            !SupportsInteractiveInput
                ? VersionHelper.GetDefaultTemplateVersion()
                : null;
    }

    protected override Task<string[]> GetRunArgumentsAsync(string? fullyQualifiedOutputPath, string[] unmatchedTokens, string? targetStep, ParseResult parseResult, CancellationToken cancellationToken)
    {
        var baseArgs = new List<string> { "--operation", "publish", "--step", "deploy" };

        if (fullyQualifiedOutputPath != null)
        {
            baseArgs.AddRange(["--output-path", fullyQualifiedOutputPath]);
        }

        var clearCache = parseResult.GetValue(_clearCacheOption);
        if (clearCache)
        {
            baseArgs.AddRange(["--clear-cache", "true"]);
        }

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

        var yes = parseResult.GetValue(_yesOption);
        if (clearCache || yes)
        {
            // A forwarded AppHost argument must not grant cache-clear consent, but ordinary deploys
            // should preserve existing forwarded confirmation options.
            baseArgs.AddRange(["--yes", yes ? "true" : "false"]);
        }

        return Task.FromResult<string[]>([.. baseArgs]);
    }

    protected override string CancellationMessage => DeployCommandStrings.DeploymentCanceled;

    protected override string? GetTargetStepName(ParseResult parseResult) => "deploy";

    protected override string GetProgressMessage(ParseResult parseResult)
    {
        return "Executing step deploy";
    }
}
