// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.ComponentModel;
using System.Globalization;
using Aspire.Cli.Backchannel;
using Aspire.Cli.Git;
using Aspire.Hosting;
using Aspire.Hosting.Utils;
using Aspire.Shared;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Aspire.Cli.Commands;

internal static class AppHostRunMetadata
{
    private static readonly TimeSpan s_captureTimeout = TimeSpan.FromSeconds(3);

    internal static string GetDataDirectory(IConfiguration configuration) =>
        DashboardRunHistory.GetDataRoot(GetConfiguredValue(configuration,
            DashboardConfigNames.DashboardDataDirectoryName.EnvVarName, DashboardConfigNames.DashboardDataDirectoryName.ConfigKey));

    internal static Dictionary<string, string> PrepareEnvironment(
        IConfiguration configuration,
        FileInfo appHostFile,
        string? runId)
    {
        if (runId is not null)
        {
            DashboardRunHistory.ValidateRunId(runId);
        }

        var metadata = DashboardConfigNames.GetRunMetadata(configuration);
        metadata[DashboardRunHistory.AppHostPathMetadataKey] = PathNormalizer.ResolveToFilesystemPath(appHostFile.FullName);
        var environment = metadata.ToDictionary(
            entry => DashboardConfigNames.GetRunMetadataEnvironmentVariable(entry.Key),
            entry => entry.Value, StringComparer.OrdinalIgnoreCase);
        if (runId is not null)
        {
            environment[DashboardConfigNames.DashboardRunIdName.EnvVarName] = runId;
        }

        return environment;
    }

    internal static Task<Dictionary<string, string>> PrepareAsync(
        IConfiguration configuration,
        FileInfo appHostFile,
        string? runId,
        ILogger logger,
        CancellationToken cancellationToken) =>
        CaptureAsync(PrepareEnvironment(configuration, appHostFile, runId), appHostFile, logger, cancellationToken);

    internal static async Task<Dictionary<string, string>> CaptureAsync(
        IDictionary<string, string> initialEnvironment,
        FileInfo appHostFile,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        // Capture into a private dictionary: startup can safely use its environment while Git runs.
        var environment = new Dictionary<string, string>(initialEnvironment, StringComparer.OrdinalIgnoreCase);
        // Supplied values, including empty values for unknown provenance, survive detached launches.
        var captureCommit = environment.TryAdd(DashboardConfigNames.DashboardGitCommitName.EnvVarName, string.Empty);
        var captureDirty = environment.TryAdd(DashboardConfigNames.DashboardGitIsDirtyName.EnvVarName, string.Empty);
        var captureRepository = environment.TryAdd(DashboardConfigNames.DashboardGitRepositoryName.EnvVarName, string.Empty);
        var captureBranch = environment.TryAdd(DashboardConfigNames.DashboardGitBranchName.EnvVarName, string.Empty);
        if (!captureCommit && !captureDirty && !captureRepository && !captureBranch)
        {
            return environment;
        }

        var repositoryDirectory = FindRepositoryDirectory(appHostFile.Directory!);
        if (repositoryDirectory is null)
        {
            logger.LogDebug("No Git repository contains AppHost {AppHostPath}; code provenance is unavailable.", appHostFile.FullName);
            return environment;
        }

        using var timeout = new CancellationTokenSource(s_captureTimeout);
        using var capture = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        var commitTask = captureCommit
            ? RunGitAsync(repositoryDirectory, ["rev-parse", "--verify", "HEAD"], logger, capture.Token)
            : Task.FromResult<string?>(null);
        // Rename classification adds work without affecting whether the repository is dirty.
        var dirtyTask = captureDirty
            ? RunGitAsync(repositoryDirectory, ["status", "--porcelain=v1", "-z", "--untracked-files=normal", "--no-renames"], logger, capture.Token)
            : Task.FromResult<string?>(null);
        var repositoryTask = captureRepository
            ? RunGitAsync(repositoryDirectory, ["remote", "get-url", "origin"], logger, capture.Token)
            : Task.FromResult<string?>(null);
        var branchTask = captureBranch
            ? RunGitAsync(repositoryDirectory, ["symbolic-ref", "--quiet", "--short", "HEAD"], logger, capture.Token)
            : Task.FromResult<string?>(null);
        try
        {
            await Task.WhenAll(commitTask, dirtyTask, repositoryTask, branchTask).ConfigureAwait(false);
            if (captureCommit)
            {
                environment[DashboardConfigNames.DashboardGitCommitName.EnvVarName] = commitTask.Result?.Trim() ?? string.Empty;
            }
            if (dirtyTask.Result is { } status)
            {
                // `git status --porcelain=v1 -z` emits NUL-delimited records such as
                // " M src/AppHost.cs\0?? new-file.cs\0"; only emptiness is needed here.
                environment[DashboardConfigNames.DashboardGitIsDirtyName.EnvVarName] = (status.Length > 0).ToString(CultureInfo.InvariantCulture);
            }
            if (captureRepository)
            {
                environment[DashboardConfigNames.DashboardGitRepositoryName.EnvVarName] = SanitizeRepositoryUrl(repositoryTask.Result, logger);
            }
            if (captureBranch)
            {
                environment[DashboardConfigNames.DashboardGitBranchName.EnvVarName] = branchTask.Result?.Trim() ?? string.Empty;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Git provenance collection timed out for AppHost {AppHostPath}.", appHostFile.FullName);
        }

        return environment;
    }

    internal static string GetStartupFailureMessage(DashboardUrlsState dashboardUrls, string? requestedRunId)
    {
        if (dashboardUrls.RunErrorCode is null || dashboardUrls.RunErrorMessage is null)
        {
            return Resources.RunCommandStrings.RunIdNotConfirmed;
        }

        // Hosting reports an English message. When the duplicate ID came from --run-id, show the localized
        // message that names the option; an ID from another source (such as a launch profile) keeps Hosting's text.
        // Setting the run ID with both --run-id and a launch profile isn't supported and isn't guarded against:
        // the profile's value wins, so this message may name the requested ID rather than the rejected one.
        var message = dashboardUrls.RunErrorCode == RunIdAlreadyExistsErrorCode && requestedRunId is not null && dashboardUrls.DataDirectory is not null
            ? string.Format(CultureInfo.CurrentCulture, Resources.RunCommandStrings.RunIdAlreadyExists, requestedRunId, dashboardUrls.DataDirectory, AppHostLauncher.s_runIdOption.Name)
            : dashboardUrls.RunErrorMessage;

        return $"Error [{dashboardUrls.RunErrorCode}]: {message}";
    }

    internal const string RunIdAlreadyExistsErrorCode = "run_id_already_exists";

    private static string? GetConfiguredValue(IConfiguration configuration, string environmentKey, string configurationKey)
    {
        var value = configuration[environmentKey];
        if (string.IsNullOrWhiteSpace(value))
        {
            value = configuration[configurationKey];
        }

        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static DirectoryInfo? FindRepositoryDirectory(DirectoryInfo directory)
    {
        for (DirectoryInfo? current = directory; current is not null; current = current.Parent)
        {
            var gitPath = Path.Combine(current.FullName, ".git");
            if (Directory.Exists(gitPath) || File.Exists(gitPath))
            {
                return current;
            }
        }

        return null;
    }

    private static string SanitizeRepositoryUrl(string? output, ILogger logger)
    {
        var value = output?.Trim() ?? string.Empty;
        // Git accepts both URLs (https://user:token@host/org/repo.git?token=...) and
        // scp-style addresses (git@host:org/repo.git). Only URLs have URI credential fields.
        // https://git-scm.com/docs/git-clone#_git_urls
        if (!value.Contains("://", StringComparison.Ordinal))
        {
            return value;
        }

        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri))
        {
            logger.LogWarning("The Git origin URL could not be parsed; repository provenance is unavailable.");
            return string.Empty;
        }

        return new UriBuilder(uri)
        {
            UserName = string.Empty,
            Password = string.Empty,
            Query = string.Empty,
            Fragment = string.Empty
        }.Uri.AbsoluteUri;
    }

    private static async Task<string?> RunGitAsync(DirectoryInfo directory, string[] arguments, ILogger logger, CancellationToken cancellationToken)
    {
        try
        {
            var startInfo = GitProcess.CreateStartInfo(directory, arguments);
            var result = await GitProcess.RunAsync(startInfo, cancellationToken).ConfigureAwait(false);
            if (result.ExitStatus.ExitCode != 0)
            {
                logger.LogDebug("Git provenance command {Command} failed with exit code {ExitCode}: {Error}",
                    arguments[0], result.ExitStatus.ExitCode, result.StandardError.Trim());
                return null;
            }

            return result.StandardOutput;
        }
        catch (Exception exception) when (exception is Win32Exception or IOException or InvalidOperationException)
        {
            logger.LogWarning(exception, "Unable to collect Git provenance from {Directory}.", directory.FullName);
            return null;
        }
    }
}
