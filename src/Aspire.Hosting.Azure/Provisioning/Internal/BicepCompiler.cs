// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using System.Text;
using Aspire.Hosting.Dcp.Process;
using Microsoft.Extensions.Logging;

namespace Aspire.Hosting.Azure.Provisioning.Internal;

/// <summary>
/// Default implementation of <see cref="IBicepCompiler"/>.
/// </summary>
internal sealed class BicepCliCompiler : IBicepCompiler
{
    private readonly ILogger<BicepCliCompiler> _logger;
    private readonly IProcessRunner _processRunner;
    private readonly Func<string, string?> _findFullPath;

    public BicepCliCompiler(ILogger<BicepCliCompiler> logger, IProcessRunner processRunner)
        : this(logger, processRunner, PathLookupHelper.FindFullPathFromPath)
    {
    }

    internal BicepCliCompiler(ILogger<BicepCliCompiler> logger, IProcessRunner processRunner, Func<string, string?> findFullPath)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
        _findFullPath = findFullPath ?? throw new ArgumentNullException(nameof(findFullPath));
    }

    public async Task<string> CompileBicepToArmAsync(string bicepFilePath, CancellationToken cancellationToken = default)
    {
        // Try bicep command first for better performance
        var bicepPath = _findFullPath("bicep");
        string commandPath;
        string arguments;

        if (bicepPath is not null)
        {
            commandPath = bicepPath;
            arguments = $"build \"{bicepFilePath}\" --stdout";
        }
        else
        {
            // Fall back to az bicep if bicep command is not available
            var azPath = _findFullPath("az");
            if (azPath is null)
            {
                throw new AzureCliNotOnPathException();
            }
            commandPath = azPath;
            arguments = $"bicep build --file \"{bicepFilePath}\" --stdout";
        }

        var armTemplateContents = new StringBuilder();
        var errorContents = new StringBuilder();
        var templateSpec = new ProcessSpec(commandPath)
        {
            Arguments = arguments,
            OnOutputData = data =>
            {
                _logger.LogDebug("{CommandPath} (stdout): {Output}", commandPath, data);
                armTemplateContents.AppendLine(data);
            },
            OnErrorData = data =>
            {
                _logger.LogDebug("{CommandPath} (stderr): {Error}", commandPath, data);
                errorContents.AppendLine(data);
            },
        };

        if (bicepPath is null)
        {
            // Disable the upgrade check for this invocation without suppressing compiler warnings.
            // https://learn.microsoft.com/cli/azure/azure-cli-configuration#cli-configuration-values-and-environment-variables
            templateSpec.EnvironmentVariables["AZURE_BICEP_CHECK_VERSION"] = "false";
        }

        _logger.LogDebug("Running {CommandPath} with arguments: {Arguments}", commandPath, arguments);

        int exitCode;
        try
        {
            exitCode = await ExecuteCommand(templateSpec).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            var errorMessage = errorContents.ToString().Trim();
            throw new InvalidOperationException(
                string.IsNullOrEmpty(errorMessage)
                    ? $"Failed to compile bicep file: {bicepFilePath}"
                    : $"Failed to compile bicep file: {bicepFilePath}{Environment.NewLine}{errorMessage}",
                ex);
        }

        if (exitCode != 0)
        {
            _logger.LogError("Bicep compilation for {BicepFilePath} failed with exit code {ExitCode}.", bicepFilePath, exitCode);
            var errorMessage = errorContents.ToString().Trim();
            throw new InvalidOperationException(
                string.IsNullOrEmpty(errorMessage)
                    ? $"Failed to compile bicep file: {bicepFilePath}"
                    : $"Failed to compile bicep file: {bicepFilePath}{Environment.NewLine}{errorMessage}");
        }

        // On failure, stderr is already included in the exception.
        var diagnostics = errorContents.ToString().Trim();
        if (!string.IsNullOrEmpty(diagnostics))
        {
            _logger.LogWarning("Bicep compilation for {BicepFilePath} succeeded with diagnostics:{NewLine}{Diagnostics}", bicepFilePath, Environment.NewLine, diagnostics);
        }

        _logger.LogDebug("Bicep compilation for {BicepFilePath} succeeded.", bicepFilePath);

        return armTemplateContents.ToString();
    }

    private async Task<int> ExecuteCommand(ProcessSpec processSpec)
    {
        var sw = Stopwatch.StartNew();
        var (task, disposable) = _processRunner.Run(processSpec);

        try
        {
            var result = await task.ConfigureAwait(false);
            sw.Stop();

            return result.ExitCode;
        }
        finally
        {
            await disposable.DisposeAsync().ConfigureAwait(false);
        }
    }
}
