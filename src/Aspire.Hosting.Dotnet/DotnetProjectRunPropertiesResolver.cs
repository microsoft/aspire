// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using Aspire.Shared;
using Microsoft.Extensions.Logging;

namespace Aspire.Hosting.Dotnet;

internal sealed record DotnetProjectRunProperties(
    string Command,
    string Arguments,
    string? WorkingDirectory,
    string TargetPath,
    bool UseAppHost);

internal delegate Task<DotnetProjectRunProperties> DotnetProjectRunPropertiesResolverCallback(
    string projectPath,
    string? buildConfiguration,
    IReadOnlyDictionary<string, string> buildEnvironment,
    bool removeInheritedMsBuildPaths,
    string workingDirectory,
    ITempFileSystemService temporaryFileSystem,
    ILogger logger,
    CancellationToken cancellationToken);

internal static class DotnetProjectRunPropertiesResolver
{
    public static async Task<DotnetProjectRunProperties> ResolveAsync(
        string projectPath,
        string? buildConfiguration,
        IReadOnlyDictionary<string, string> buildEnvironment,
        bool removeInheritedMsBuildPaths,
        string workingDirectory,
        ITempFileSystemService temporaryFileSystem,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        using var responseFile = await DotnetProjectBuildEnvironment.CreateResponseFileAsync(
            buildEnvironment,
            temporaryFileSystem,
            cancellationToken).ConfigureAwait(false);
        using var resultDirectory = temporaryFileSystem.CreateTempSubdirectory("aspire-msbuild-result-");
        var resultOutputPath = Path.Combine(resultDirectory.Path, "run-properties.json");

        var startInfo = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        startInfo.ArgumentList.Add("msbuild");
        startInfo.ArgumentList.Add(projectPath);
        startInfo.ArgumentList.Add("-nologo");
        startInfo.ArgumentList.Add("-target:ComputeRunArguments");
        startInfo.ArgumentList.Add("-getProperty:RunCommand,RunArguments,RunWorkingDirectory,TargetPath,UseAppHost");
        startInfo.ArgumentList.Add($"-getResultOutputFile:{resultOutputPath}");
        startInfo.ArgumentList.Add("-v:q");
        if (!string.IsNullOrEmpty(buildConfiguration))
        {
            startInfo.ArgumentList.Add($"-property:Configuration={buildConfiguration}");
        }

        // The tools that start an AppHost, such as `dotnet run` and `dotnet watch`, export MSBuild path variables for
        // their own SDK. When DCP-launched builds don't inherit them (see
        // MsBuildPathEnvironmentVariables.ShouldRemoveInherited), remove them here too, so this query evaluates the
        // project with the SDK its `dotnet` resolves, as the build did. Explicit build environment values below still
        // apply.
        if (removeInheritedMsBuildPaths)
        {
            foreach (var name in MsBuildPathEnvironmentVariables.Names)
            {
                startInfo.Environment.Remove(name);
            }
        }
        foreach (var (name, value) in buildEnvironment)
        {
            startInfo.Environment[name] = value;
        }
        if (responseFile is not null)
        {
            startInfo.ArgumentList.Add(responseFile.Argument);
        }
        if (MsBuildNodeHandshakeSalt.IsPerRunIsolationEnabled)
        {
            // Aspire-managed builds run with a per-run salt in their environment and receive the original salt as a
            // global property (see MsBuildNodeReuseIsolation in Aspire.Hosting). A global property also overrides a
            // value assigned by the project or its imports, so apply the same original value here. Otherwise such a
            // project would evaluate differently and report a TargetPath outside the directory the build wrote to.
            startInfo.Environment.TryGetValue(MsBuildNodeHandshakeSalt.EnvironmentVariableName, out var originalSalt);
            startInfo.ArgumentList.Add(MsBuildNodeHandshakeSalt.CreateOriginalValuePropertyArgument(originalSalt));
        }
        startInfo.ArgumentList.Add("-property:GenerateFullPaths=true");

        using var process = new Process { StartInfo = startInfo };
        try
        {
            process.Start();
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            throw new DistributedApplicationException(
                $"Failed to start dotnet to resolve the run command for project '{projectPath}'.",
                ex);
        }

        // Read both streams concurrently to avoid deadlock when a pipe buffer fills.
        var standardOutputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var standardErrorTask = process.StandardError.ReadToEndAsync(cancellationToken);
        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
            {
                // The process can exit between HasExited and Kill, and termination itself can fail. Neither cleanup
                // outcome should replace the cancellation that caused this path.
            }

            await ((Task)Task.WhenAll(standardOutputTask, standardErrorTask))
                .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            throw;
        }

        var standardOutput = await standardOutputTask.ConfigureAwait(false);
        var standardError = await standardErrorTask.ConfigureAwait(false);
        if (process.ExitCode != 0)
        {
            logger.LogDebug(
                "dotnet msbuild failed while resolving the run command for project {ProjectPath}. Standard output: {StandardOutput} Standard error: {StandardError}",
                projectPath,
                standardOutput,
                standardError);

            // Surface MSBuild's own errors in the exception, as the coordinated build does when it fails.
            // Only error lines are included; the complete output is in the debug log above.
            var message = $"dotnet msbuild failed with exit code {process.ExitCode} while resolving the run command for project '{projectPath}'.";
            var errors = GetMsBuildErrorLines(standardOutput, standardError);
            if (errors.Count > 0)
            {
                message += Environment.NewLine + string.Join(Environment.NewLine, errors);
            }

            throw new DistributedApplicationException(message);
        }

        try
        {
            // Multiple -getProperty values produce:
            //   { "Properties": { "RunCommand": "...", "RunArguments": "...", "RunWorkingDirectory": "...",
            //                     "TargetPath": "/repo/bin/Release/net10.0/Api.dll", "UseAppHost": "true" } }
            // Keep the machine-readable result separate so SDK diagnostics on stdout cannot corrupt it.
            var resultOutput = await File.ReadAllTextAsync(resultOutputPath, cancellationToken).ConfigureAwait(false);
            using var document = JsonDocument.Parse(resultOutput);
            var properties = document.RootElement.GetProperty("Properties");
            var command = properties.GetProperty("RunCommand").GetString();
            var arguments = properties.GetProperty("RunArguments").GetString() ?? string.Empty;
            var runWorkingDirectory = properties.GetProperty("RunWorkingDirectory").GetString();
            var targetPath = properties.GetProperty("TargetPath").GetString();
            var useAppHost = properties.GetProperty("UseAppHost").GetString();
            var normalizedCommand = command?.Trim().Trim('"');
            var normalizedWorkingDirectory = string.IsNullOrEmpty(runWorkingDirectory)
                ? null
                : Path.GetFullPath(runWorkingDirectory, Path.GetDirectoryName(Path.GetFullPath(projectPath))!);
            if (string.IsNullOrWhiteSpace(normalizedCommand))
            {
                throw new DistributedApplicationException(
                    $"dotnet msbuild returned an empty run command for project '{projectPath}'.");
            }

            if (string.IsNullOrWhiteSpace(targetPath))
            {
                throw new DistributedApplicationException(
                    $"dotnet msbuild returned an empty target path for project '{projectPath}'.");
            }

            var normalizedTargetPath = Path.GetFullPath(
                targetPath.Trim(),
                Path.GetDirectoryName(Path.GetFullPath(projectPath))!);
            return new(
                normalizedCommand,
                arguments,
                normalizedWorkingDirectory,
                normalizedTargetPath,
                string.Equals(useAppHost, bool.TrueString, StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is ArgumentException or JsonException or InvalidOperationException or KeyNotFoundException or IOException or UnauthorizedAccessException)
        {
            throw new DistributedApplicationException(
                $"dotnet msbuild returned an invalid run-command response for project '{projectPath}'.",
                ex);
        }
    }

    private static List<string> GetMsBuildErrorLines(string standardOutput, string standardError)
    {
        var errors = new List<string>();
        // MSBuild's console logger can repeat errors in its summary, so keep only the first occurrence of each line.
        foreach (var line in $"{standardOutput}\n{standardError}".Split('\n'))
        {
            var content = line.Trim();
            if (content.Length == 0 || !DotnetProjectBuildCoordinator.MsBuildErrorRegex().IsMatch(content))
            {
                continue;
            }

            if (content.Length > DotnetProjectBuildCoordinator.MaxReportedBuildOutputLineLength)
            {
                content = content[..DotnetProjectBuildCoordinator.MaxReportedBuildOutputLineLength];
            }

            if (!errors.Contains(content, StringComparer.Ordinal))
            {
                errors.Add(content);
                if (errors.Count == DotnetProjectBuildCoordinator.MaxReportedBuildOutputLines)
                {
                    break;
                }
            }
        }

        return errors;
    }
}
