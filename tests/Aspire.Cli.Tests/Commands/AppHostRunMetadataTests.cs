// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Cli.Backchannel;
using Aspire.Cli.Commands;
using Aspire.Hosting;
using Aspire.Hosting.Utils;
using Microsoft.DotNet.RemoteExecutor;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aspire.Cli.Tests.Commands;

public class AppHostRunMetadataTests(ITestOutputHelper outputHelper)
{
    [Fact]
    public void StartupFailure_PreservesHostingDiagnosticWhenRunIdWasNotRequested()
    {
        var state = new DashboardUrlsState
        {
            DataDirectory = Path.GetFullPath("dashboard-root"),
            RunErrorCode = "run_id_already_exists",
            RunErrorMessage = "Dashboard run ID 'profile-id' already exists. Choose another run ID."
        };

        Assert.Equal("Error [run_id_already_exists]: Dashboard run ID 'profile-id' already exists. Choose another run ID.",
            AppHostRunMetadata.GetStartupFailureMessage(state, requestedRunId: null));
    }

    [Fact]
    public void StartupFailure_DuplicateRequestedRunIdUsesLocalizedMessage()
    {
        var dataDirectory = Path.GetFullPath("dashboard-root");
        var state = new DashboardUrlsState
        {
            DataDirectory = dataDirectory,
            RunErrorCode = "run_id_already_exists",
            RunErrorMessage = "Hosting message."
        };

        Assert.Equal($"Error [run_id_already_exists]: Run ID 'incident-42' already exists or is reserved in '{dataDirectory}'. Choose another --run-id or omit --run-id to generate a new ID.",
            AppHostRunMetadata.GetStartupFailureMessage(state, "incident-42"));
    }

    [Fact]
    public async Task PrepareEnvironment_ForwardsConfiguredMetadataWithoutCapturingMissingEntries()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var repository = workspace.CreateDirectory("repository");
        await RunGitAsync(repository, ["init", "--initial-branch=main"]);
        var appHostFile = new FileInfo(Path.Combine(repository.FullName, "AppHost.cs"));
        var configuration = CreateConfiguration(
            ("DASHBOARD__RUN__METADATA__gItCoMmIt", "OriginalCommit"),
            ("DASHBOARD__RUN__METADATA__customKey", "OriginalValue"));

        var environment = AppHostRunMetadata.PrepareEnvironment(configuration, appHostFile, "incident-42");

        Assert.Equal(["DASHBOARD__RUN__METADATA__customKey", "DASHBOARD__RUN__METADATA__gItCoMmIt",
            DashboardConfigNames.DashboardAppHostPathName.EnvVarName, DashboardConfigNames.DashboardRunIdName.EnvVarName], environment.Keys);
        Assert.Equal("OriginalCommit", environment["DASHBOARD__RUN__METADATA__gItCoMmIt"]);
        Assert.Equal("OriginalValue", environment["DASHBOARD__RUN__METADATA__customKey"]);
        Assert.Equal(PathNormalizer.ResolveToFilesystemPath(appHostFile.FullName), environment[DashboardConfigNames.DashboardAppHostPathName.EnvVarName]);
        Assert.Equal("incident-42", environment[DashboardConfigNames.DashboardRunIdName.EnvVarName]);
    }

    [Fact]
    public async Task CaptureAsync_DoesNotMutateStartupEnvironment()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var appHostFile = new FileInfo(Path.Combine(workspace.Path, "AppHost.cs"));
        var environment = AppHostRunMetadata.PrepareEnvironment(new ConfigurationBuilder().Build(), appHostFile, null);

        var captured = await AppHostRunMetadata.CaptureAsync(environment, appHostFile, NullLogger.Instance, CancellationToken.None);

        Assert.NotSame(environment, captured);
        Assert.Equal([DashboardConfigNames.DashboardAppHostPathName.EnvVarName], environment.Keys);
        Assert.Equal(string.Empty, captured[DashboardConfigNames.DashboardGitCommitName.EnvVarName]);
        Assert.Equal(string.Empty, captured[DashboardConfigNames.DashboardGitIsDirtyName.EnvVarName]);
        Assert.Equal(string.Empty, captured[DashboardConfigNames.DashboardGitRepositoryName.EnvVarName]);
        Assert.Equal(string.Empty, captured[DashboardConfigNames.DashboardGitBranchName.EnvVarName]);
    }

    [Fact]
    public async Task PrepareAsync_LeavesDuplicateDetectionToDashboard()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var root = workspace.CreateDirectory("dashboard-data");
        var runDirectory = root.CreateSubdirectory(Path.Combine("runs", "existing-run"));
        var marker = Path.Combine(runDirectory.FullName, "existing-data");
        await File.WriteAllTextAsync(marker, "unchanged");
        var configuration = CreateConfiguration((DashboardConfigNames.DashboardDataDirectoryName.EnvVarName, root.FullName));
        var appHostFile = new FileInfo(Path.Combine(workspace.Path, "AppHost.cs"));

        var environment = await AppHostRunMetadata.PrepareAsync(configuration, appHostFile,
            "existing-run", NullLogger.Instance, CancellationToken.None);

        Assert.Equal("existing-run", environment[DashboardConfigNames.DashboardRunIdName.EnvVarName]);
        Assert.Equal("unchanged", await File.ReadAllTextAsync(marker));
    }

    [Theory]
    [InlineData("../escape")]
    [InlineData("")]
    [InlineData("bad.id")]
    public async Task PrepareAsync_RejectsInvalidRunId(string runId)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            AppHostRunMetadata.PrepareAsync(new ConfigurationBuilder().Build(),
                new FileInfo(Path.Combine(workspace.Path, "AppHost.cs")), runId, NullLogger.Instance, CancellationToken.None));
    }

    [Theory]
    [InlineData("con")]
    [InlineData("COM1")]
    [InlineData("LPT9")]
    public void PrepareEnvironment_AcceptsDeviceNameRunIds(string runId)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        var environment = AppHostRunMetadata.PrepareEnvironment(new ConfigurationBuilder().Build(),
            new FileInfo(Path.Combine(workspace.Path, "AppHost.cs")), runId);

        Assert.Equal(runId, environment[DashboardConfigNames.DashboardRunIdName.EnvVarName]);
    }

    [Theory]
    [InlineData("appsettings.json")]
    [InlineData("appsettings.Development.json")]
    [InlineData("Properties\\launchSettings.json")]
    [InlineData("AppHost.run.json")]
    public async Task PrepareAsync_DoesNotReadAppHostConfiguration(string relativePath)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var path = Path.Combine(workspace.Path, relativePath.Replace('\\', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, "not-json");
        var configuration = new ConfigurationBuilder().Build();

        var environment = await AppHostRunMetadata.PrepareAsync(configuration,
            new FileInfo(Path.Combine(workspace.Path, "AppHost.csproj")), "new-run", NullLogger.Instance, CancellationToken.None);

        Assert.Equal("new-run", environment[DashboardConfigNames.DashboardRunIdName.EnvVarName]);
    }

    [Theory]
    [InlineData("DASHBOARD__RUN__RUNID")]
    [InlineData("Dashboard:Run:RunId")]
    public async Task PrepareAsync_DoesNotPinConfiguredRunId(string configurationKey)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var configuration = CreateConfiguration((configurationKey, "configured-run"));

        var environment = await AppHostRunMetadata.PrepareAsync(configuration,
            new FileInfo(Path.Combine(workspace.Path, "AppHost.csproj")), null, NullLogger.Instance, CancellationToken.None);

        Assert.Null(environment.GetValueOrDefault(DashboardConfigNames.DashboardRunIdName.EnvVarName));
    }

    [Fact]
    public async Task PrepareAsync_DoesNotCreateMissingDataRoot()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var root = Path.Combine(workspace.Path, "missing-history");
        var configuration = CreateConfiguration((DashboardConfigNames.DashboardDataDirectoryName.EnvVarName, root));

        var environment = await AppHostRunMetadata.PrepareAsync(configuration,
            new FileInfo(Path.Combine(workspace.Path, "AppHost.cs")), "new-run", NullLogger.Instance, CancellationToken.None);

        Assert.False(Directory.Exists(root));
        Assert.Equal("new-run", environment[DashboardConfigNames.DashboardRunIdName.EnvVarName]);
    }

    [Theory]
    [InlineData("", "", "", "")]
    [InlineData("0123456789012345678901234567890123456789", "True", "https://example.invalid/Original.git", "original-branch")]
    public async Task PrepareAsync_DetachedChildPreservesOriginalSnapshot(string commit, string dirty, string repositoryUrl, string branch)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var repository = workspace.CreateDirectory("repository");
        await RunGitAsync(repository, ["init", "--initial-branch=main"]);
        await RunGitAsync(repository, ["remote", "add", "origin", "https://example.invalid/Changed.git"]);
        var appHostFile = new FileInfo(Path.Combine(repository.FullName, "AppHost.cs"));
        await File.WriteAllTextAsync(appHostFile.FullName, "// test apphost");
        var configuration = CreateConfiguration(
            (DashboardConfigNames.DashboardGitCommitName.EnvVarName, commit),
            (DashboardConfigNames.DashboardGitIsDirtyName.EnvVarName, dirty),
            (DashboardConfigNames.DashboardGitRepositoryName.EnvVarName, repositoryUrl),
            (DashboardConfigNames.DashboardGitBranchName.EnvVarName, branch));

        var environment = await AppHostRunMetadata.PrepareAsync(configuration,
            appHostFile, null, NullLogger.Instance, CancellationToken.None);

        Assert.Equal(commit, environment.GetValueOrDefault(DashboardConfigNames.DashboardGitCommitName.EnvVarName));
        Assert.Equal(dirty, environment.GetValueOrDefault(DashboardConfigNames.DashboardGitIsDirtyName.EnvVarName));
        Assert.Equal(repositoryUrl, environment[DashboardConfigNames.DashboardGitRepositoryName.EnvVarName]);
        Assert.Equal(branch, environment[DashboardConfigNames.DashboardGitBranchName.EnvVarName]);
        Assert.Equal(PathNormalizer.ResolveToFilesystemPath(appHostFile.FullName), environment[DashboardConfigNames.DashboardAppHostPathName.EnvVarName]);
    }

    [Fact]
    public async Task PrepareAsync_DetachedChildPreservesCustomMetadataAndKeyCase()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var appHostFile = new FileInfo(Path.Combine(workspace.Path, "AppHost.cs"));
        var configuration = CreateConfiguration(
            ("DASHBOARD__RUN__METADATA__ApPhOsTpAtH", Path.Combine(workspace.Path, "old.cs")),
            ("DASHBOARD__RUN__METADATA__gItCoMmIt", "OriginalCommit"),
            ("DASHBOARD__RUN__METADATA__gItIsDiRtY", ""),
            ("DASHBOARD__RUN__METADATA__gItRePoSiToRy", "https://example.invalid/Original.git"),
            ("DASHBOARD__RUN__METADATA__gItBrAnCh", "Feature/MiXeD"),
            ("DASHBOARD__RUN__METADATA__CUSTOMkey", "MiXeD value"));

        var environment = await AppHostRunMetadata.PrepareAsync(configuration,
            appHostFile, null, NullLogger.Instance, CancellationToken.None);

        Assert.Equal(["DASHBOARD__RUN__METADATA__ApPhOsTpAtH", "DASHBOARD__RUN__METADATA__CUSTOMkey",
            "DASHBOARD__RUN__METADATA__gItBrAnCh", "DASHBOARD__RUN__METADATA__gItCoMmIt",
            "DASHBOARD__RUN__METADATA__gItIsDiRtY", "DASHBOARD__RUN__METADATA__gItRePoSiToRy"], environment.Keys);
        Assert.Equal(PathNormalizer.ResolveToFilesystemPath(appHostFile.FullName), environment["DASHBOARD__RUN__METADATA__ApPhOsTpAtH"]);
        Assert.Equal("OriginalCommit", environment["DASHBOARD__RUN__METADATA__gItCoMmIt"]);
        Assert.Equal("", environment["DASHBOARD__RUN__METADATA__gItIsDiRtY"]);
        Assert.Equal("https://example.invalid/Original.git", environment["DASHBOARD__RUN__METADATA__gItRePoSiToRy"]);
        Assert.Equal("Feature/MiXeD", environment["DASHBOARD__RUN__METADATA__gItBrAnCh"]);
        Assert.Equal("MiXeD value", environment["DASHBOARD__RUN__METADATA__CUSTOMkey"]);
    }

    [Theory]
    [InlineData(null, null, null, null)]
    [InlineData("ConfiguredCommit", null, null, null)]
    [InlineData(null, "ConfiguredDirty", null, null)]
    [InlineData(null, null, "https://example.invalid/Configured.git", null)]
    [InlineData(null, null, null, "ConfiguredBranch")]
    public async Task PrepareAsync_CapturesMissingRepositoryProvenanceAndPreservesConfiguredValues(string? configuredCommit, string? configuredDirty, string? configuredRepository, string? configuredBranch)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var repository = workspace.CreateDirectory("repository");
        await RunGitAsync(repository, ["init", "--initial-branch=main"]);
        const string repositoryUrl = "https://example.invalid/Owner/MiXeD.git";
        await RunGitAsync(repository, ["remote", "add", "origin", repositoryUrl]);
        var appHostFile = new FileInfo(Path.Combine(repository.FullName, "AppHost.cs"));
        await File.WriteAllTextAsync(appHostFile.FullName, "// test apphost");
        await RunGitAsync(repository, ["add", "AppHost.cs"]);
        await RunGitAsync(repository, ["-c", "user.name=Test", "-c", "user.email=test@example.com", "commit", "-m", "Initial"]);
        var commit = (await File.ReadAllTextAsync(Path.Combine(repository.FullName, ".git", "refs", "heads", "main"))).Trim();
        var configuration = CreateConfiguration(
            (DashboardConfigNames.DashboardGitCommitName.EnvVarName, configuredCommit),
            (DashboardConfigNames.DashboardGitIsDirtyName.EnvVarName, configuredDirty),
            (DashboardConfigNames.DashboardGitRepositoryName.EnvVarName, configuredRepository),
            (DashboardConfigNames.DashboardGitBranchName.EnvVarName, configuredBranch));

        var clean = await AppHostRunMetadata.PrepareAsync(configuration, appHostFile, null, NullLogger.Instance, CancellationToken.None);
        Assert.Equal(configuredCommit ?? commit, clean[DashboardConfigNames.DashboardGitCommitName.EnvVarName]);
        Assert.Equal(configuredDirty ?? "False", clean[DashboardConfigNames.DashboardGitIsDirtyName.EnvVarName]);
        Assert.Equal(configuredRepository ?? repositoryUrl, clean[DashboardConfigNames.DashboardGitRepositoryName.EnvVarName]);
        Assert.Equal(configuredBranch ?? "main", clean[DashboardConfigNames.DashboardGitBranchName.EnvVarName]);

        await File.WriteAllTextAsync(Path.Combine(repository.FullName, "untracked.txt"), "new file");
        await RunGitAsync(repository, ["checkout", "-b", "Feature/MiXeD"]);
        await RunGitAsync(repository, ["remote", "set-url", "origin", "https://example.invalid/Changed.git"]);
        var dirty = await AppHostRunMetadata.PrepareAsync(configuration, appHostFile, null, NullLogger.Instance, CancellationToken.None);
        Assert.Equal(configuredCommit ?? commit, dirty[DashboardConfigNames.DashboardGitCommitName.EnvVarName]);
        Assert.Equal(configuredDirty ?? "True", dirty[DashboardConfigNames.DashboardGitIsDirtyName.EnvVarName]);
        Assert.Equal(configuredRepository ?? "https://example.invalid/Changed.git", dirty[DashboardConfigNames.DashboardGitRepositoryName.EnvVarName]);
        Assert.Equal(configuredBranch ?? "Feature/MiXeD", dirty[DashboardConfigNames.DashboardGitBranchName.EnvVarName]);

        var childConfiguration = CreateConfiguration(clean.Select(entry => (entry.Key, (string?)entry.Value)).ToArray());
        var child = await AppHostRunMetadata.PrepareAsync(childConfiguration, appHostFile, null, NullLogger.Instance, CancellationToken.None);
        Assert.Equal(clean[DashboardConfigNames.DashboardGitCommitName.EnvVarName], child[DashboardConfigNames.DashboardGitCommitName.EnvVarName]);
        Assert.Equal(clean[DashboardConfigNames.DashboardGitIsDirtyName.EnvVarName], child[DashboardConfigNames.DashboardGitIsDirtyName.EnvVarName]);
        Assert.Equal(clean[DashboardConfigNames.DashboardGitRepositoryName.EnvVarName], child[DashboardConfigNames.DashboardGitRepositoryName.EnvVarName]);
        Assert.Equal(clean[DashboardConfigNames.DashboardGitBranchName.EnvVarName], child[DashboardConfigNames.DashboardGitBranchName.EnvVarName]);
    }

    [Fact]
    public async Task PrepareAsync_StagedRenameIsDirty()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var repository = workspace.CreateDirectory("repository");
        await RunGitAsync(repository, ["init", "--initial-branch=main"]);
        var appHostFile = new FileInfo(Path.Combine(repository.FullName, "AppHost.cs"));
        await File.WriteAllTextAsync(appHostFile.FullName, "// test apphost");
        await File.WriteAllTextAsync(Path.Combine(repository.FullName, "tracked.txt"), "tracked file");
        await RunGitAsync(repository, ["add", "AppHost.cs", "tracked.txt"]);
        await RunGitAsync(repository, ["-c", "user.name=Test", "-c", "user.email=test@example.com", "commit", "-m", "Initial"]);
        await RunGitAsync(repository, ["mv", "tracked.txt", "renamed.txt"]);

        var environment = await AppHostRunMetadata.PrepareAsync(new ConfigurationBuilder().Build(),
            appHostFile, null, NullLogger.Instance, CancellationToken.None);

        Assert.Equal("True", environment[DashboardConfigNames.DashboardGitIsDirtyName.EnvVarName]);
    }

    [Theory]
    [InlineData("https://example.invalid/Owner/MiXeD.git", "https://example.invalid/Owner/MiXeD.git")]
    [InlineData("https://user:fake-token@example.invalid/Owner/repo.git?token=fake-token#fragment", "https://example.invalid/Owner/repo.git")]
    [InlineData("ssh://git:fake-token@example.invalid:2222/Owner/repo.git", "ssh://example.invalid:2222/Owner/repo.git")]
    [InlineData("git@example.invalid:Owner/repo.git", "git@example.invalid:Owner/repo.git")]
    [InlineData("https://user:fake-token@[invalid/repo.git", "")]
    public async Task PrepareAsync_CapturesOriginWithoutUrlCredentials(string origin, string expected)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var repository = workspace.CreateDirectory("repository");
        await RunGitAsync(repository, ["init", "--initial-branch=main"]);
        await RunGitAsync(repository, ["remote", "add", "origin", origin]);

        var environment = await AppHostRunMetadata.PrepareAsync(new ConfigurationBuilder().Build(),
            new FileInfo(Path.Combine(repository.FullName, "AppHost.cs")), null, NullLogger.Instance, CancellationToken.None);

        Assert.Equal(expected, environment[DashboardConfigNames.DashboardGitRepositoryName.EnvVarName]);
        Assert.Equal("main", environment[DashboardConfigNames.DashboardGitBranchName.EnvVarName]);
    }

    [Fact]
    public async Task PrepareAsync_UnbornRepositoryDoesNotInventCommitOrDirtyStatus()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var repository = workspace.CreateDirectory("repository");
        await RunGitAsync(repository, ["init", "--initial-branch=main"]);
        await RunGitAsync(repository, ["remote", "add", "upstream", "https://example.invalid/NotOrigin.git"]);
        var environment = await AppHostRunMetadata.PrepareAsync(new ConfigurationBuilder().Build(),
            new FileInfo(Path.Combine(repository.FullName, "AppHost.cs")), null, NullLogger.Instance, CancellationToken.None);

        Assert.Equal(string.Empty, environment[DashboardConfigNames.DashboardGitCommitName.EnvVarName]);
        Assert.Equal("False", environment[DashboardConfigNames.DashboardGitIsDirtyName.EnvVarName]);
        Assert.Equal(string.Empty, environment[DashboardConfigNames.DashboardGitRepositoryName.EnvVarName]);
        Assert.Equal("main", environment[DashboardConfigNames.DashboardGitBranchName.EnvVarName]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PrepareAsync_CapturesWorktreeProvenance(bool detached)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var repository = workspace.CreateDirectory("repository");
        await RunGitAsync(repository, ["init", "--initial-branch=main"]);
        const string repositoryUrl = "git@example.invalid:Owner/repo.git";
        await RunGitAsync(repository, ["remote", "add", "origin", repositoryUrl]);
        await File.WriteAllTextAsync(Path.Combine(repository.FullName, "AppHost.cs"), "// test apphost");
        await RunGitAsync(repository, ["add", "AppHost.cs"]);
        await RunGitAsync(repository, ["-c", "user.name=Test", "-c", "user.email=test@example.com", "commit", "-m", "Initial"]);
        var commit = (await File.ReadAllTextAsync(Path.Combine(repository.FullName, ".git", "refs", "heads", "main"))).Trim();
        var worktreePath = Path.Combine(workspace.Path, "worktree");
        await RunGitAsync(repository, detached
            ? ["worktree", "add", "--detach", worktreePath]
            : ["worktree", "add", "-b", "Feature/Worktree", worktreePath]);

        var environment = await AppHostRunMetadata.PrepareAsync(new ConfigurationBuilder().Build(),
            new FileInfo(Path.Combine(worktreePath, "AppHost.cs")), null, NullLogger.Instance, CancellationToken.None);

        Assert.Equal(commit, environment[DashboardConfigNames.DashboardGitCommitName.EnvVarName]);
        Assert.Equal("False", environment[DashboardConfigNames.DashboardGitIsDirtyName.EnvVarName]);
        Assert.Equal(repositoryUrl, environment[DashboardConfigNames.DashboardGitRepositoryName.EnvVarName]);
        Assert.Equal(detached ? string.Empty : "Feature/Worktree", environment[DashboardConfigNames.DashboardGitBranchName.EnvVarName]);
    }

    [Fact]
    public async Task PrepareAsync_IgnoresInheritedGitRepositoryEnvironment()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var repository = workspace.CreateDirectory("repository");
        await RunGitAsync(repository, ["init", "--initial-branch=main"]);
        await RunGitAsync(repository, ["remote", "add", "origin", "https://example.invalid/Owner/AppHost.git"]);
        var other = workspace.CreateDirectory("other");
        await RunGitAsync(other, ["init", "--initial-branch=other"]);
        await RunGitAsync(other, ["remote", "add", "origin", "https://example.invalid/Owner/Other.git"]);

        // Git hooks and wrapper scripts export these variables. Provenance must still describe the AppHost repository.
        var options = new RemoteInvokeOptions();
        options.StartInfo.Environment["GIT_DIR"] = Path.Combine(other.FullName, ".git");
        options.StartInfo.Environment["GIT_WORK_TREE"] = other.FullName;
        options.StartInfo.Environment["GIT_INDEX_FILE"] = Path.Combine(other.FullName, ".git", "index");

        using var remote = RemoteExecutor.Invoke(static async repositoryPath =>
        {
            var environment = await AppHostRunMetadata.PrepareAsync(new ConfigurationBuilder().Build(),
                new FileInfo(Path.Combine(repositoryPath, "AppHost.cs")), null, NullLogger.Instance, CancellationToken.None);

            Assert.Equal("https://example.invalid/Owner/AppHost.git", environment[DashboardConfigNames.DashboardGitRepositoryName.EnvVarName]);
            Assert.Equal("main", environment[DashboardConfigNames.DashboardGitBranchName.EnvVarName]);
        }, repository.FullName, options);
    }

    private static IConfiguration CreateConfiguration(params (string Key, string? Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.Select(value =>
            new KeyValuePair<string, string?>(value.Key.Replace("__", ":", StringComparison.Ordinal), value.Value))).Build();

    private Task RunGitAsync(DirectoryInfo directory, string[] arguments) =>
        TemporaryWorkspaceGitExtensions.RunGitAsync(directory.FullName, outputHelper, arguments, TestContext.Current.CancellationToken);
}
