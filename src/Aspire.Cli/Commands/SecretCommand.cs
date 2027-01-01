// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.CommandLine;
using Aspire.Cli.Projects;
using Aspire.Cli.Resources;
using Aspire.Shared.UserSecrets;

namespace Aspire.Cli.Commands;

/// <summary>
/// Manages AppHost user secrets (set, get, list, delete).
/// </summary>
internal sealed class SecretCommand : ParentCommand
{
    internal static readonly OptionWithLegacy<FileInfo?> s_appHostOption = new("--apphost", "--project", SharedCommandStrings.AppHostOptionDescription);
    internal static readonly Option<string?> s_environmentOption = new("--environment", "-e")
    {
        Description = SecretCommandStrings.EnvironmentOptionDescription,
        Validators =
        {
            result =>
            {
                if (!AspireSecretsPathHelper.IsValidEnvironmentName(result.GetValueOrDefault<string>()))
                {
                    result.AddError(SecretCommandStrings.InvalidEnvironmentName);
                }
            }
        }
    };

    internal override HelpGroup HelpGroup => HelpGroup.ToolsAndConfiguration;

    public SecretCommand(
        SecretSetCommand setCommand,
        SecretGetCommand getCommand,
        SecretListCommand listCommand,
        SecretPathCommand pathCommand,
        SecretDeleteCommand deleteCommand,
        CommonCommandServices services)
        : base("secret", SecretCommandStrings.Description, services)
    {
        Subcommands.Add(getCommand);
        Subcommands.Add(setCommand);
        Subcommands.Add(listCommand);
        Subcommands.Add(pathCommand);
        Subcommands.Add(deleteCommand);
    }

    internal static CommandResult? GetExplicitDirectoryFailure(ProjectLocatorException ex)
    {
        if (!ex.WasProjectOptionSpecifiedAsDirectory ||
            ex.FailureReason is not (ProjectLocatorFailureReason.NoProjectFileFoundInDirectory or
                ProjectLocatorFailureReason.ProjectFileDoesntExist or ProjectLocatorFailureReason.ProjectFileNotAppHostProject))
        {
            return null;
        }

        var (exitCode, errorMessage) = ProjectLocatorErrorHelper.GetExitCodeAndMessage(ex, projectOptionSpecifiedAsDirectory: true);
        return CommandResult.Failure(exitCode, errorMessage);
    }
}
