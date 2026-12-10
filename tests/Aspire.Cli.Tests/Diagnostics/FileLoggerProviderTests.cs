// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using Aspire.Cli.Commands;
using Aspire.Cli.Diagnostics;
using Aspire.Cli.Interaction;
using Aspire.Cli.Tests.TestServices;
using Microsoft.DotNet.RemoteExecutor;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Aspire.Cli.Tests.Diagnostics;

public class FileLoggerProviderTests(ITestOutputHelper outputHelper)
{
    [Fact]
    public void Prune_RemovesOldestCompletedLogsBeyondRetentionLimit()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var logsDirectory = workspace.CreateDirectory("logs").FullName;
        var oldPaths = CreateOldLogFiles(logsDirectory, 1005);
        var unrelatedPath = Path.Combine(logsDirectory, "unrelated.log");
        File.WriteAllText(unrelatedPath, "unrelated");

        AutomaticLogFiles.Prune(logsDirectory);

        Assert.Equal(oldPaths.Skip(5).Order(), Directory.GetFiles(logsDirectory, "cli_*.log").Order());
        Assert.All(oldPaths.Take(5), path => Assert.False(File.Exists(AutomaticLogFiles.GetCompletionMarkerPath(logsDirectory, path))));
        Assert.True(File.Exists(unrelatedPath));
    }

    [Fact]
    public void Prune_RemovesOrphanedCompletionMarkers()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var logsDirectory = workspace.CreateDirectory("logs").FullName;
        var orphanedLogPath = AutomaticLogFiles.GenerateLogFilePath(logsDirectory, TimeProvider.System);
        AutomaticLogFiles.WriteCompletionMarker(logsDirectory, orphanedLogPath);

        AutomaticLogFiles.Prune(logsDirectory);

        Assert.False(File.Exists(AutomaticLogFiles.GetCompletionMarkerPath(logsDirectory, orphanedLogPath)));
    }

    [Fact]
    public void Prune_DoesNotDeleteUnrelatedLogsInCompletionDirectory()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var logsDirectory = workspace.CreateDirectory("logs").FullName;
        var completedDirectory = Directory.CreateDirectory(AutomaticLogFiles.GetCompletedDirectory(logsDirectory));
        var customLogPath = Path.Combine(completedDirectory.FullName, "debug.log");
        File.WriteAllText(customLogPath, "custom log");

        AutomaticLogFiles.Prune(logsDirectory);

        Assert.Equal("custom log", File.ReadAllText(customLogPath));
    }

    [Fact]
    public void IsEligibleForPruning_RefreshesUnmarkedFileTimestamp()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var logsDirectory = workspace.CreateDirectory("logs").FullName;
        var now = DateTimeOffset.UtcNow;
        var cutoff = now.UtcDateTime.AddDays(-7);
        var logPath = AutomaticLogFiles.GenerateLogFilePath(logsDirectory, new FakeTimeProvider(now.AddDays(-8)));
        File.WriteAllText(logPath, "old");
        File.SetLastWriteTimeUtc(logPath, cutoff.AddSeconds(-1));
        var file = new FileInfo(logPath);

        Assert.True(AutomaticLogFiles.IsEligibleForPruning(file, logsDirectory, cutoff));

        File.WriteAllText(logPath, "active again");
        File.SetLastWriteTimeUtc(logPath, DateTime.UtcNow);

        Assert.False(AutomaticLogFiles.IsEligibleForPruning(file, logsDirectory, cutoff));
    }

    [Fact]
    public void IsEligibleForPruning_ReturnsFalseWhenFileWasDeleted()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var logsDirectory = workspace.CreateDirectory("logs").FullName;
        var logPath = AutomaticLogFiles.GenerateLogFilePath(logsDirectory, TimeProvider.System);
        File.WriteAllText(logPath, "completed");
        var file = new FileInfo(logPath);
        File.Delete(logPath);

        Assert.False(AutomaticLogFiles.IsEligibleForPruning(file, logsDirectory, DateTime.UtcNow));
    }

    [Fact]
    public void IsReservedLogFilePath_ReservesGeneratedNamesInCompletionDirectory()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var logsDirectory = workspace.CreateDirectory("logs").FullName;
        var markerPath = AutomaticLogFiles.GenerateLogFilePath(AutomaticLogFiles.GetCompletedDirectory(logsDirectory), TimeProvider.System);

        Assert.True(AutomaticLogFiles.IsReservedLogFilePath(markerPath, logsDirectory));
    }

    [Fact]
    public void IsReservedLogFilePath_ReservesRetentionMetadataButNotNeighboringFiles()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var logsDirectory = Path.Combine(workspace.Path, "logs");
        var retentionDirectory = AutomaticLogFiles.GetRetentionDirectory(logsDirectory);
        var pruneLockPath = Path.Combine(retentionDirectory, AutomaticLogFiles.PruneLockFileName);

        Assert.True(AutomaticLogFiles.IsReservedLogFilePath(logsDirectory + Path.DirectorySeparatorChar, logsDirectory));
        Assert.True(AutomaticLogFiles.IsReservedLogFilePath(retentionDirectory, logsDirectory));
        Assert.True(AutomaticLogFiles.IsReservedLogFilePath(AutomaticLogFiles.GetCompletedDirectory(logsDirectory), logsDirectory));
        Assert.True(AutomaticLogFiles.IsReservedLogFilePath(pruneLockPath, logsDirectory));
        Assert.True(AutomaticLogFiles.IsReservedLogFilePath(Path.Combine(pruneLockPath, "child.log"), logsDirectory));
        Assert.False(AutomaticLogFiles.IsReservedLogFilePath(Path.Combine(retentionDirectory, "custom.log"), logsDirectory));
        Assert.False(AutomaticLogFiles.IsReservedLogFilePath(Path.Combine(workspace.Path, "other", "logs"), logsDirectory));
    }

    [Fact]
    public void IsReservedLogFilePath_ReservesAlternateDataStreamAliasOnWindows()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows alternate data stream paths are Windows-specific.");
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var logsDirectory = workspace.CreateDirectory("logs").FullName;
        var logPath = AutomaticLogFiles.GenerateLogFilePath(logsDirectory, TimeProvider.System);

        Assert.True(AutomaticLogFiles.IsReservedLogFilePath(logPath + "::$DATA", logsDirectory));
        Assert.True(AutomaticLogFiles.IsReservedLogFilePath(
            Path.Combine(logsDirectory + "::$INDEX_ALLOCATION", Path.GetFileName(logPath)),
            logsDirectory));
        var retentionDirectory = AutomaticLogFiles.GetRetentionDirectory(logsDirectory);
        Assert.True(AutomaticLogFiles.IsReservedLogFilePath(
            Path.Combine(retentionDirectory + "::$INDEX_ALLOCATION", AutomaticLogFiles.PruneLockFileName, "child.log"),
            logsDirectory));
    }

    [Theory]
    [InlineData(@"\\unused-server\share\aspire-home")]
    [InlineData(@"\\?\UNC\unused-server\share\aspire-home")]
    public void IsReservedLogFilePath_ReservesMetadataOnUncPaths(string aspireHome)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "UNC paths are Windows-specific.");
        const string logsDirectory = @"\\unused-server\share\aspire-home\logs";
        var lockPath = Path.Combine(aspireHome, "cli", "log-retention", AutomaticLogFiles.PruneLockFileName);

        Assert.True(AutomaticLogFiles.IsReservedLogFilePath(lockPath, logsDirectory));
        Assert.True(AutomaticLogFiles.IsReservedLogFilePath(Path.Combine(lockPath, "child.log"), logsDirectory));
    }

    [Fact]
    public void IsReservedLogFilePath_FailsClosedForUnresolvedDevicePathsOnWindows()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows device paths are specific to Windows.");
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var logsDirectory = workspace.CreateDirectory("logs").FullName;
        var devicePath = @"\\?\Volume{00000000-0000-0000-0000-000000000000}\unresolved\cli_20261207T112300_12345678.log";

        Assert.Equal(devicePath, AutomaticLogFiles.NormalizeWindowsPathNamespace(devicePath));
        Assert.True(AutomaticLogFiles.IsReservedLogFilePath(devicePath, logsDirectory));
        Assert.True(AutomaticLogFiles.IsReservedLogFilePath(devicePath.Replace('\\', '/'), logsDirectory));
        Assert.True(AutomaticLogFiles.IsReservedLogFilePath(
            @"\??\C:\unresolved\cli_20261207T112300_12345678.log",
            logsDirectory));
        Assert.True(AutomaticLogFiles.IsReservedLogFilePath(
            @"\??\C:\unresolved\cli\log-retention\prune.lock\child.log",
            logsDirectory));
    }

    [Fact]
    public void IsReservedLogFilePath_ResolvesShortDirectoryAliasesOnWindows()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows short paths are specific to Windows.");
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var logsDirectory = workspace.CreateDirectory("logs").FullName;
        using var process = Process.Start(new ProcessStartInfo(
            Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe",
            $"/d /c for %I in (\"{logsDirectory}\") do @echo %~sI")
        {
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true
        })!;
        var shortPath = process.StandardOutput.ReadToEnd().Trim();
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
        Assert.SkipWhen(string.IsNullOrEmpty(shortPath)
            || string.Equals(shortPath, logsDirectory, StringComparison.OrdinalIgnoreCase),
            "The filesystem does not provide a distinct short path for this directory.");
        var generatedName = Path.GetFileName(AutomaticLogFiles.GenerateLogFilePath(logsDirectory, TimeProvider.System));
        var aliasedLogPath = Path.Combine(shortPath, generatedName);

        Assert.True(AutomaticLogFiles.IsReservedLogFilePath(aliasedLogPath, logsDirectory));

        var existingLogPath = Path.Combine(logsDirectory, generatedName);
        File.WriteAllText(existingLogPath, "automatic log");
        var shortLogPath = GetWindowsShortPath(existingLogPath);
        Assert.SkipWhen(string.IsNullOrEmpty(shortLogPath)
            || string.Equals(shortLogPath, existingLogPath, StringComparison.OrdinalIgnoreCase),
            "The filesystem does not provide a distinct short file name for this log.");

        Assert.True(AutomaticLogFiles.IsReservedLogFilePath(shortLogPath, logsDirectory));
    }

    [Fact]
    public void Prune_LimitsDeletesPerSweep()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var logsDirectory = workspace.CreateDirectory("logs").FullName;
        var oldPaths = CreateOldLogFiles(logsDirectory, 2200);

        AutomaticLogFiles.Prune(logsDirectory);

        Assert.Equal(oldPaths.Skip(1000).Order(), Directory.GetFiles(logsDirectory, "cli_*.log").Order());
    }

    [Fact]
    public void Prune_ContinuesPastUndeletableOldestLog()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Open files can be unlinked on Unix.");
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var logsDirectory = workspace.CreateDirectory("logs").FullName;
        var oldPaths = CreateOldLogFiles(logsDirectory, 1001);
        using var lockedLog = new FileStream(oldPaths[0], FileMode.Open, FileAccess.Read, FileShare.Read);

        AutomaticLogFiles.Prune(logsDirectory);

        Assert.True(File.Exists(oldPaths[0]));
        Assert.False(File.Exists(oldPaths[1]));
        Assert.All(oldPaths.Skip(2), path => Assert.True(File.Exists(path)));
    }

    [Fact]
    public void Prune_DoesNotPagePastFullBatchOfUndeletableOldLogs()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "A read-only file can still be unlinked on Unix.");
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var logsDirectory = workspace.CreateDirectory("logs").FullName;
        var oldPaths = CreateOldLogFiles(logsDirectory, 3001);

        try
        {
            foreach (var path in oldPaths.Take(2000))
            {
                File.SetAttributes(path, FileAttributes.ReadOnly);
            }

            AutomaticLogFiles.Prune(logsDirectory);

            Assert.All(oldPaths.Take(2000), path => Assert.True(File.Exists(path)));
            Assert.All(oldPaths.Skip(2000), path => Assert.True(File.Exists(path)));
            Assert.Equal(oldPaths.Order(), Directory.GetFiles(logsDirectory, "cli_*.log").Order());
        }
        finally
        {
            foreach (var path in oldPaths.Take(2000))
            {
                File.SetAttributes(path, FileAttributes.Normal);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Prune_ProtectsRecentlyNamedUnmarkedLogsWithBackdatedLastWriteTime(bool detached)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var logsDirectory = workspace.CreateDirectory("logs").FullName;
        var oldPaths = CreateOldLogFiles(logsDirectory, 1000);
        var recentPath = detached
            ? AppHostLauncher.GenerateChildLogFilePath(logsDirectory, TimeProvider.System)
            : AutomaticLogFiles.GenerateLogFilePath(logsDirectory, TimeProvider.System);
        File.WriteAllText(recentPath, "still running");
        File.SetLastWriteTimeUtc(recentPath, new DateTime(1999, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        AutomaticLogFiles.Prune(logsDirectory);

        Assert.Equal(oldPaths.Append(recentPath).Order(), Directory.GetFiles(logsDirectory, "cli_*.log").Order());

        AutomaticLogFiles.WriteCompletionMarker(logsDirectory, recentPath);
        AutomaticLogFiles.Prune(logsDirectory);

        Assert.Equal(oldPaths.Order(), Directory.GetFiles(logsDirectory, "cli_*.log").Order());
    }

    [Fact]
    public void Prune_StopsWhenCancellationIsRequested()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var logsDirectory = workspace.CreateDirectory("logs").FullName;
        var oldPaths = CreateOldLogFiles(logsDirectory, 1001);
        using var cancellationSource = new CancellationTokenSource();
        cancellationSource.Cancel();

        AutomaticLogFiles.Prune(logsDirectory, cancellationSource.Token);

        Assert.Equal(oldPaths.Order(), Directory.GetFiles(logsDirectory, "cli_*.log").Order());
        Assert.False(File.Exists(Path.Combine(
            AutomaticLogFiles.GetRetentionDirectory(logsDirectory),
            AutomaticLogFiles.PruneLockFileName)));
    }

    [Fact]
    public void CustomLogFile_OutsideLogsDirectory_DoesNotPruneLogsDirectory()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var logsDirectory = workspace.CreateDirectory("logs").FullName;
        var oldPaths = CreateOldLogFiles(logsDirectory, 1005);
        var customPath = AutomaticLogFiles.GenerateLogFilePath(workspace.CreateDirectory("custom").FullName, TimeProvider.System);
        var errorWriter = new TestStartupErrorWriter();

        new FileLoggerProvider(customPath, logsDirectory, errorWriter, isAutomaticLog: false).Dispose();

        Assert.Equal(oldPaths.Order(), Directory.GetFiles(logsDirectory, "cli_*.log").Order());
        Assert.Empty(errorWriter.MarkupLines);
    }

    [Fact]
    public void CustomLogFile_InLogsDirectory_DoesNotReserveTrackedLogSlot()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var logsDirectory = workspace.CreateDirectory("logs").FullName;
        var oldPaths = CreateOldLogFiles(logsDirectory, 1000);
        var customPath = Path.Combine(logsDirectory, "custom.log");
        var errorWriter = new TestStartupErrorWriter();

        new FileLoggerProvider(customPath, logsDirectory, errorWriter, isAutomaticLog: false).Dispose();

        Assert.Equal(oldPaths.Order(), Directory.GetFiles(logsDirectory, "cli_*.log").Order());
        Assert.True(File.Exists(customPath));
        Assert.Empty(errorWriter.MarkupLines);
    }

    [Fact]
    public void Prune_UsesExactGeneratedNamesAndOneWeekCutoff()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var logsDirectory = workspace.CreateDirectory("logs").FullName;
        var oldestTime = new DateTimeOffset(1999, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var unmarkedPath = AutomaticLogFiles.GenerateLogFilePath(logsDirectory, new FakeTimeProvider(oldestTime));
        File.WriteAllText(unmarkedPath, "unmarked");
        File.SetLastWriteTimeUtc(unmarkedPath, oldestTime.UtcDateTime);
        var legacyPath = Path.Combine(logsDirectory, "cli_19990101T000000_12345678.log");
        File.WriteAllText(legacyPath, "legacy");
        File.SetLastWriteTimeUtc(legacyPath, oldestTime.AddSeconds(1).UtcDateTime);
        var detachChildTime = oldestTime.AddMinutes(1);
        var detachChildPath = AppHostLauncher.GenerateChildLogFilePath(logsDirectory, new FakeTimeProvider(detachChildTime));
        new FileLoggerProvider(detachChildPath, logsDirectory, new TestStartupErrorWriter(), isAutomaticLog: true).Dispose();
        File.SetLastWriteTimeUtc(detachChildPath, detachChildTime.UtcDateTime);
        var markedPaths = CreateOldLogFiles(logsDirectory, 999);
        var nonGeneratedPath = Path.Combine(logsDirectory, "cli_19990101T000000_12345678_custom.log");
        File.WriteAllText(nonGeneratedPath, "custom");
        File.SetLastWriteTimeUtc(nonGeneratedPath, oldestTime.UtcDateTime);

        AutomaticLogFiles.Prune(logsDirectory);

        Assert.False(File.Exists(unmarkedPath));
        Assert.False(File.Exists(legacyPath));
        Assert.True(File.Exists(detachChildPath));
        Assert.True(File.Exists(nonGeneratedPath));
        Assert.All(markedPaths, path => Assert.True(File.Exists(path)));
    }

    [Fact]
    public void Constructor_AutomaticLogDoesNotOverwriteExistingFile()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var path = AutomaticLogFiles.GenerateLogFilePath(workspace.Path, TimeProvider.System);
        File.WriteAllText(path, "custom");
        var errorWriter = new TestStartupErrorWriter();

        new FileLoggerProvider(path, workspace.Path, errorWriter, isAutomaticLog: true).Dispose();

        Assert.Equal("custom", File.ReadAllText(path));
        Assert.StartsWith("Could not create log file at ", Assert.Single(errorWriter.MarkupLines));
    }

    [Fact]
    public void Constructor_ClearsStaleCompletionMarkerForNewLog()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var logsDirectory = workspace.CreateDirectory("logs").FullName;
        var path = AutomaticLogFiles.GenerateLogFilePath(logsDirectory, TimeProvider.System);
        var markerPath = AutomaticLogFiles.GetCompletionMarkerPath(logsDirectory, path);
        Directory.CreateDirectory(Path.GetDirectoryName(markerPath)!);
        File.WriteAllText(markerPath, "stale");

        using var provider = new FileLoggerProvider(path, logsDirectory, new TestStartupErrorWriter(), isAutomaticLog: true);

        Assert.True(File.Exists(path));
        Assert.False(File.Exists(markerPath));
    }

    [Theory]
    [InlineData("Detach-Child")]
    [InlineData("detach_child")]
    [InlineData("detach.child")]
    [InlineData("detach/child")]
    [InlineData("detach-child\n")]
    [InlineData("other")]
    public void GenerateLogFilePath_RejectsUnsupportedSuffix(string suffix)
    {
        var exception = Assert.Throws<ArgumentException>(() => AutomaticLogFiles.GenerateLogFilePath("logs", TimeProvider.System, suffix));

        Assert.Equal("suffix", exception.ParamName);
    }

    [Fact]
    public void IsReservedLogFilePath_RecognizesDirectoryAndFileAliases()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var logsDirectory = workspace.CreateDirectory("logs").FullName;
        var generatedPath = AutomaticLogFiles.GenerateLogFilePath(logsDirectory, TimeProvider.System);
        var directoryLink = Path.Combine(workspace.Path, "logs-link");
        TestSymlinkHelper.TryCreateSymlink(directoryLink, logsDirectory, isDirectory: true);

        Assert.True(AutomaticLogFiles.IsReservedLogFilePath(Path.Combine(directoryLink, Path.GetFileName(generatedPath)), logsDirectory));

        File.WriteAllText(generatedPath, "existing");
        var fileLink = Path.Combine(workspace.Path, "custom.log");
        TestSymlinkHelper.TryCreateSymlink(fileLink, generatedPath, isDirectory: false);
        Assert.True(AutomaticLogFiles.IsReservedLogFilePath(fileLink, logsDirectory));
    }

    [Fact]
    public void IsReservedLogFilePath_ReservesNamesThroughSymlinkedLogsDirectory()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var homeDirectory = workspace.CreateDirectory("home").FullName;
        var logsDirectory = Path.Combine(homeDirectory, "logs");
        var actualLogsDirectory = workspace.CreateDirectory("actual-logs").FullName;
        TestSymlinkHelper.TryCreateSymlink(logsDirectory, actualLogsDirectory, isDirectory: true);
        var markerPath = AutomaticLogFiles.GenerateLogFilePath(AutomaticLogFiles.GetCompletedDirectory(logsDirectory), TimeProvider.System);

        Assert.True(AutomaticLogFiles.IsReservedLogFilePath(markerPath, logsDirectory));
    }

    [Fact]
    public void IsReservedLogFilePath_RespectsFilesystemCaseSensitivity()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var logsDirectory = workspace.CreateDirectory("logs").FullName;
        var generatedPath = AutomaticLogFiles.GenerateLogFilePath(logsDirectory, TimeProvider.System);
        File.WriteAllText(generatedPath, string.Empty);
        var caseVariantPath = generatedPath.ToUpperInvariant();

        Assert.Equal(
            File.Exists(caseVariantPath),
            AutomaticLogFiles.IsReservedLogFilePath(caseVariantPath, logsDirectory));
    }

    [Fact]
    public void IsReservedLogFilePath_RespectsFilesystemCaseSensitivityForMissingPaths()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var logsDirectory = workspace.CreateDirectory("logs").FullName;
        var caseProbePath = Path.Combine(logsDirectory, "caseprobe");
        File.WriteAllText(caseProbePath, string.Empty);
        var caseInsensitiveDirectory = File.Exists(Path.Combine(logsDirectory, "CASEPROBE"));
        var generatedPath = AutomaticLogFiles.GenerateLogFilePath(logsDirectory, TimeProvider.System).ToUpperInvariant();

        Assert.Equal(
            caseInsensitiveDirectory,
            AutomaticLogFiles.IsReservedLogFilePath(generatedPath, logsDirectory));
    }

    [Fact]
    public void IsReservedLogFilePath_ResolvesExistingUnicodeAliasWhenLogDoesNotExist()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "This checks macOS filesystem normalization.");
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var logs = workspace.CreateDirectory(Path.Combine("Cafe\u0301", "logs"));
        var pathAlias = Path.Combine(workspace.Path, "Caf\u00E9", "logs");
        Assert.SkipUnless(Directory.Exists(pathAlias), "The filesystem does not resolve normalization-equivalent paths.");
        var generatedPath = AutomaticLogFiles.GenerateLogFilePath(pathAlias, TimeProvider.System);

        Assert.True(AutomaticLogFiles.IsReservedLogFilePath(generatedPath, logs.FullName));
    }

    [Fact]
    public void IsReservedLogFilePath_RecognizesMetadataAliasBelowExecuteOnlyDirectory()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Skip("This checks Linux alias resolution without directory enumeration.");
            return;
        }

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var privateDirectory = workspace.CreateDirectory("traverse-only").FullName;
        var targetDirectory = Directory.CreateDirectory(Path.Combine(privateDirectory, "target"));
        var logsDirectory = Path.Combine(workspace.Path, "logs");
        var retentionDirectory = AutomaticLogFiles.GetRetentionDirectory(logsDirectory);
        Directory.CreateDirectory(Path.GetDirectoryName(retentionDirectory)!);
        TestSymlinkHelper.TryCreateSymlink(retentionDirectory, targetDirectory.FullName, isDirectory: true);
        var link = Path.Combine(workspace.Path, "metadata-alias");
        TestSymlinkHelper.TryCreateSymlink(link, targetDirectory.FullName, isDirectory: true);
        var mode = File.GetUnixFileMode(privateDirectory);
        try
        {
            File.SetUnixFileMode(privateDirectory, UnixFileMode.UserExecute);
            Assert.True(AutomaticLogFiles.IsReservedLogFilePath(link, logsDirectory));
            Assert.False(AutomaticLogFiles.IsReservedLogFilePath(Path.Combine(link, "custom.log"), logsDirectory));
        }
        finally
        {
            File.SetUnixFileMode(privateDirectory, mode);
        }
    }

    [Fact]
    public void NormalizeWindowsPathNamespace_NormalizesDeviceUncPaths()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows device paths are specific to Windows.");

        Assert.Equal(
            @"\\server\share\logs\cli_20261207T112300_12345678.log",
            AutomaticLogFiles.NormalizeWindowsPathNamespace(@"\\.\UNC\server\share\logs\cli_20261207T112300_12345678.log"));
    }

    [Fact]
    public void Prune_DoesNotFollowSymbolicLinks()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var logsDirectory = workspace.CreateDirectory("logs").FullName;
        var oldestTime = new DateTimeOffset(1999, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var linkPath = AutomaticLogFiles.GenerateLogFilePath(logsDirectory, new FakeTimeProvider(oldestTime));
        var targetPath = Path.Combine(workspace.Path, "outside.log");
        File.WriteAllText(targetPath, "sentinel");
        File.SetLastWriteTimeUtc(targetPath, oldestTime.UtcDateTime);
        TestSymlinkHelper.TryCreateSymlink(linkPath, targetPath, isDirectory: false);
        var oldPaths = CreateOldLogFiles(logsDirectory, 1000);

        AutomaticLogFiles.Prune(logsDirectory);

        Assert.Equal(oldPaths.Append(linkPath).Order(), Directory.GetFiles(logsDirectory, "cli_*.log").Order());
        Assert.True(File.Exists(linkPath));
        Assert.Equal("sentinel", File.ReadAllText(targetPath));
    }

    [Fact]
    public void Prune_SkipsWhileAnotherProcessHoldsTheDirectoryLock()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var logsDirectory = workspace.CreateDirectory("logs").FullName;
        var oldPaths = CreateOldLogFiles(logsDirectory, 1001);
        var readyPath = Path.Combine(workspace.Path, "ready");
        var releasePath = Path.Combine(workspace.Path, "release");
        var retentionDirectory = AutomaticLogFiles.GetRetentionDirectory(logsDirectory);
        Directory.CreateDirectory(retentionDirectory);
        var lockPath = Path.Combine(retentionDirectory, AutomaticLogFiles.PruneLockFileName);

        using (var result = RemoteExecutor.Invoke(static (directory, ready, release) =>
        {
            var retentionDirectory = AutomaticLogFiles.GetRetentionDirectory(directory);
            using var pruneLock = new FileStream(
                Path.Combine(retentionDirectory, AutomaticLogFiles.PruneLockFileName), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            File.WriteAllText(ready, string.Empty);
            if (!SpinWait.SpinUntil(() => File.Exists(release), TimeSpan.FromSeconds(30)))
            {
                throw new TimeoutException("Timed out waiting for the parent process to release the prune lock.");
            }
        }, logsDirectory, readyPath, releasePath))
        {
            try
            {
                Assert.True(
                    SpinWait.SpinUntil(() => File.Exists(readyPath), TimeSpan.FromSeconds(30)),
                    "Timed out waiting for the child process to acquire the prune lock.");

                AutomaticLogFiles.Prune(logsDirectory);

                Assert.Equal(oldPaths.Order(), Directory.GetFiles(logsDirectory, "cli_*.log").Order());
            }
            finally
            {
                File.WriteAllText(releasePath, string.Empty);
            }
        }

        AutomaticLogFiles.Prune(logsDirectory);
        Assert.Equal(oldPaths.Skip(1).Order(), Directory.GetFiles(logsDirectory, "cli_*.log").Order());
        Assert.True(File.Exists(lockPath));
    }

    [Fact]
    public void Constructor_AccessDenied_WarnsAndDisablesLogging()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var path = workspace.CreateDirectory("not-a-log-file").FullName;
        var errorWriter = new TestStartupErrorWriter();

        using (var provider = new FileLoggerProvider(path, errorWriter))
        {
            provider.WriteLog("Must not be persisted");
        }

        Assert.StartsWith("Could not create log file at ", Assert.Single(errorWriter.MarkupLines));
        Assert.Empty(Directory.GetFileSystemEntries(path));
    }

    [Fact]
    public void Constructor_UnwritableExistingFile_PreservesContentsAndWarns()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file permissions are not supported on Windows.");
        Assert.SkipWhen(Environment.UserName == "root", "Root bypasses Unix write permissions.");
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var path = Path.Combine(workspace.WorkspaceRoot.FullName, "test.log");
        const string contents = "Previous log contents";
        File.WriteAllText(path, contents);
        File.SetUnixFileMode(path, UnixFileMode.UserRead);
        try
        {
            var errorWriter = new TestStartupErrorWriter();
            using (var provider = new FileLoggerProvider(path, errorWriter))
            {
                provider.WriteLog("Must not be persisted");
            }

            Assert.StartsWith("Could not create log file at ", Assert.Single(errorWriter.MarkupLines));
            Assert.Equal(contents, File.ReadAllText(path));
            Assert.Equal(UnixFileMode.UserRead, File.GetUnixFileMode(path));
        }
        finally
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Constructor_CreatesPrivateLogFilesAndDirectories(bool explicitLogFilePath)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file permissions are not supported on Windows.");
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var logsDirectory = Path.Combine(workspace.WorkspaceRoot.FullName, "logs");
        var errorWriter = new TestStartupErrorWriter();
        using var provider = explicitLogFilePath
            ? new FileLoggerProvider(Path.Combine(logsDirectory, "test.log"), errorWriter)
            : new FileLoggerProvider(logsDirectory, TimeProvider.System, errorWriter);

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(logsDirectory));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(provider.LogFilePath));
        Assert.Empty(errorWriter.MarkupLines);
    }

    [Theory]
    [InlineData(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead)]
    [InlineData(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.OtherRead | UnixFileMode.OtherWrite)]
    [InlineData(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute)]
    public void Constructor_RestrictsExistingLogFileBeforeWriting(UnixFileMode existingMode)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file permissions are not supported on Windows.");
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var path = Path.Combine(workspace.WorkspaceRoot.FullName, "test.log");
        File.WriteAllText(path, "Previous log contents");
        File.SetUnixFileMode(path, existingMode);
        var errorWriter = new TestStartupErrorWriter();
        using (var provider = new FileLoggerProvider(path, errorWriter))
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
            provider.WriteLog("New log entry");
        }

        Assert.Equal("New log entry" + Environment.NewLine, File.ReadAllText(path));
        Assert.Empty(errorWriter.MarkupLines);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Constructor_RepairsOwnedDirectoryAndPreservesCustomDirectoryPermissions(bool explicitLogFilePath)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file permissions are not supported on Windows.");
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var logsDirectory = workspace.CreateDirectory("logs").FullName;
        var existingMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
            UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
        File.SetUnixFileMode(logsDirectory, existingMode);

        using var provider = explicitLogFilePath
            ? new FileLoggerProvider(Path.Combine(logsDirectory, "test.log"), new TestStartupErrorWriter())
            : new FileLoggerProvider(logsDirectory, TimeProvider.System, new TestStartupErrorWriter());

        var expectedMode = explicitLogFilePath
            ? existingMode
            : UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        Assert.Equal(expectedMode, File.GetUnixFileMode(logsDirectory));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(provider.LogFilePath));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CreateLoggerFactory_RepairsOnlyDedicatedLogDirectory(bool customDirectory)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file permissions are not supported on Windows.");
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var logsDirectory = Path.Combine(workspace.Path, "logs");
        var parentDirectory = workspace.CreateDirectory(customDirectory ? "custom" : "logs").FullName;
        var originalMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
            UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
        File.SetUnixFileMode(parentDirectory, originalMode);
        var logPath = Path.Combine(parentDirectory, "test.log");
        var options = new Program.CliLoggingOptions(null, false, logsDirectory, logPath, IsAutomaticLogFile: false);
        var errorWriter = new TestStartupErrorWriter();

        var (loggerFactory, provider) = Program.CreateLoggerFactory([], options, errorWriter, new ConsoleLogBufferContext());
        using (loggerFactory)
        using (provider)
        {
            var expectedMode = customDirectory
                ? originalMode
                : UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            Assert.Equal(expectedMode, File.GetUnixFileMode(parentDirectory));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(logPath));
            Assert.Empty(errorWriter.MarkupLines);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WriteLog_FlushesOnDispose(bool existingFile)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var logFilePath = Path.Combine(workspace.WorkspaceRoot.FullName, "test.log");
        if (existingFile)
        {
            File.WriteAllText(logFilePath, "Previous log contents");
        }

        var errorWriter = new TestStartupErrorWriter();
        using (var provider = new FileLoggerProvider(logFilePath, errorWriter))
        {
            provider.WriteLog("First log entry");
            provider.WriteLog("Second log entry");
        }

        Assert.Equal(["First log entry", "Second log entry"], File.ReadAllLines(logFilePath));
        Assert.Empty(errorWriter.MarkupLines);
    }

    [Theory]
    [InlineData(false, false, null, false, false, true)]
    [InlineData(true, false, null, false, false, false)]
    [InlineData(true, false, LogLevel.Information, false, false, false)]
    [InlineData(true, false, LogLevel.Warning, false, false, true)]
    [InlineData(true, false, LogLevel.Error, false, false, true)]
    [InlineData(true, false, LogLevel.Debug, true, false, true)]
    [InlineData(true, false, null, false, true, true)]
    [InlineData(true, true, null, false, false, true)]
    public void DeleteLogFileIfDiscardable_DeletesAutomaticLogOnlyWhenMarkedAndNotRetainedOrCanceled(bool markDiscardable, bool cancelAfterMarking, LogLevel? loggedLevel, bool logException, bool retain, bool expectedExists)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var logsDirectory = workspace.CreateDirectory("logs").FullName;
        var logFilePath = AutomaticLogFiles.GenerateLogFilePath(logsDirectory, TimeProvider.System);
        var errorWriter = new TestStartupErrorWriter();
        using var cts = new CancellationTokenSource();

        using (var provider = new FileLoggerProvider(logFilePath, logsDirectory, errorWriter, isAutomaticLog: true))
        {
            if (markDiscardable)
            {
                provider.MarkLogFileDiscardableUnlessRetained(cts.Token);
            }

            if (cancelAfterMarking)
            {
                cts.Cancel();
            }

            if (loggedLevel is { } level)
            {
                provider.CreateLogger("Test").Log(level, logException ? new InvalidOperationException("Handled") : null, "Log entry");
            }

            if (retain)
            {
                provider.RetainLogFile();
            }

            provider.DeleteLogFileIfDiscardable();
        }

        Assert.Equal(expectedExists, File.Exists(logFilePath));
        Assert.Equal(expectedExists, File.Exists(AutomaticLogFiles.GetCompletionMarkerPath(logsDirectory, logFilePath)));
        Assert.Empty(errorWriter.MarkupLines);
    }

    [Fact]
    public void Dispose_DoesNotDeleteMarkedAutomaticLog()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var logFilePath = AutomaticLogFiles.GenerateLogFilePath(workspace.CreateDirectory("logs").FullName, TimeProvider.System);
        var errorWriter = new TestStartupErrorWriter();

        using (var provider = new FileLoggerProvider(logFilePath, logsDirectory: null, errorWriter, isAutomaticLog: true))
        {
            provider.MarkLogFileDiscardableUnlessRetained(CancellationToken.None);
        }

        Assert.True(File.Exists(logFilePath));
        Assert.Empty(errorWriter.MarkupLines);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void StartupContextDispose_DeletesDiscardableLogOnlyAfterCleanTeardown(bool throwOnLoggerFactoryDispose, bool expectedExists)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var logsDirectory = workspace.CreateDirectory("logs").FullName;
        var logFilePath = AutomaticLogFiles.GenerateLogFilePath(logsDirectory, TimeProvider.System);
        var errorWriter = new TestStartupErrorWriter();
        var provider = new FileLoggerProvider(logFilePath, logsDirectory, errorWriter, isAutomaticLog: true);
        provider.MarkLogFileDiscardableUnlessRetained(CancellationToken.None);
        ILoggerFactory loggerFactory = throwOnLoggerFactoryDispose ? new ThrowingLoggerFactory() : new LoggerFactory();
        var loggingOptions = new Program.CliLoggingOptions(null, false, logsDirectory, logFilePath, true);
        using var cancellationManager = new ConsoleCancellationManager(finalDrainBudget: Timeout.InfiniteTimeSpan);
        var startupContext = new Program.CliStartupContext(loggingOptions, errorWriter, loggerFactory, provider, new ConsoleLogBufferContext(), loggerFactory.CreateLogger(Program.RootLoggerName), cancellationManager, new Aspire.Cli.Acquisition.IdentityChannelReader(typeof(Program).Assembly));

        if (throwOnLoggerFactoryDispose)
        {
            Assert.Throws<InvalidOperationException>(startupContext.Dispose);
        }
        else
        {
            startupContext.Dispose();
        }

        Assert.Equal(expectedExists, File.Exists(logFilePath));
        Assert.Equal(expectedExists, File.Exists(AutomaticLogFiles.GetCompletionMarkerPath(logsDirectory, logFilePath)));
        // The error writer is disposed even when an earlier teardown step throws.
        Assert.True(errorWriter.IsDisposed);
    }

    [Fact]
    public void StartupContextDispose_KeepsDiscardableLog_WhenStartupErrorWriterHasOutput()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var logsDirectory = workspace.CreateDirectory("logs").FullName;
        var logFilePath = AutomaticLogFiles.GenerateLogFilePath(logsDirectory, TimeProvider.System);
        var errorWriter = new TestStartupErrorWriter();
        var provider = new FileLoggerProvider(logFilePath, logsDirectory, errorWriter, isAutomaticLog: true);
        provider.MarkLogFileDiscardableUnlessRetained(CancellationToken.None);
        errorWriter.WriteMarkup("Startup warning");
        var loggerFactory = new LoggerFactory();
        var loggingOptions = new Program.CliLoggingOptions(null, false, logsDirectory, logFilePath, true);
        using var cancellationManager = new ConsoleCancellationManager(finalDrainBudget: Timeout.InfiniteTimeSpan);
        var startupContext = new Program.CliStartupContext(loggingOptions, errorWriter, loggerFactory, provider, new ConsoleLogBufferContext(), loggerFactory.CreateLogger(Program.RootLoggerName), cancellationManager, new Aspire.Cli.Acquisition.IdentityChannelReader(typeof(Program).Assembly));

        startupContext.Dispose();

        Assert.True(File.Exists(logFilePath));
        Assert.True(File.Exists(AutomaticLogFiles.GetCompletionMarkerPath(logsDirectory, logFilePath)));
    }

    [Fact]
    public void DeleteLogFileIfDiscardable_DoesNotDeleteCustomLogFile()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var logFilePath = Path.Combine(workspace.WorkspaceRoot.FullName, "test.log");
        var errorWriter = new TestStartupErrorWriter();

        using (var provider = new FileLoggerProvider(logFilePath, errorWriter))
        {
            provider.MarkLogFileDiscardableUnlessRetained(CancellationToken.None);
            provider.DeleteLogFileIfDiscardable();
        }

        Assert.True(File.Exists(logFilePath));
        Assert.Empty(errorWriter.MarkupLines);
    }

    [Fact]
    public void DeleteLogFileIfDiscardable_DoesNotDeleteAutomaticLogPathItFailedToCreate()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var logFilePath = AutomaticLogFiles.GenerateLogFilePath(workspace.CreateDirectory("logs").FullName, TimeProvider.System);
        File.WriteAllText(logFilePath, "Existing file");
        var errorWriter = new TestStartupErrorWriter();

        using (var provider = new FileLoggerProvider(logFilePath, logsDirectory: null, errorWriter, isAutomaticLog: true))
        {
            provider.MarkLogFileDiscardableUnlessRetained(CancellationToken.None);
            provider.DeleteLogFileIfDiscardable();
        }

        Assert.Equal("Existing file", File.ReadAllText(logFilePath));
        Assert.StartsWith("Could not create log file at ", Assert.Single(errorWriter.MarkupLines));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void StartupContextDispose_PrunesRetainedLogWhenStartupSweepWasNotScheduled(bool mayDiscardLog)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var logsDirectory = workspace.CreateDirectory("logs").FullName;
        var oldPaths = CreateOldLogFiles(logsDirectory, 1000);
        var logFilePath = AutomaticLogFiles.GenerateLogFilePath(logsDirectory, TimeProvider.System);
        var errorWriter = new TestStartupErrorWriter();
        var provider = new FileLoggerProvider(logFilePath, logsDirectory, errorWriter, isAutomaticLog: true);
        var loggerFactory = new LoggerFactory();
        using var cancellationManager = new ConsoleCancellationManager(finalDrainBudget: Timeout.InfiniteTimeSpan);

        using (var startupContext = new Program.CliStartupContext(
            new Program.CliLoggingOptions(null, false, logsDirectory, logFilePath, true),
            errorWriter,
            loggerFactory,
            provider,
            new ConsoleLogBufferContext(),
            loggerFactory.CreateLogger(Program.RootLoggerName),
            cancellationManager,
            new Aspire.Cli.Acquisition.IdentityChannelReader(typeof(Program).Assembly))
        {
            RetentionTimeProvider = new FakeTimeProvider()
        })
        {
            provider.MayDiscardLogOnSuccess = mayDiscardLog;
            if (mayDiscardLog)
            {
                provider.MarkLogFileDiscardableUnlessRetained(CancellationToken.None);
            }
            provider.RetainLogFile();
        }

        Assert.Equal(1000, Directory.GetFiles(logsDirectory, "cli_*.log").Length);
        Assert.Contains(oldPaths, path => !File.Exists(path));
        Assert.True(File.Exists(logFilePath));
        Assert.True(File.Exists(AutomaticLogFiles.GetCompletionMarkerPath(logsDirectory, logFilePath)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StartupContext_PrunesEvenWhenAutomaticLogCannotBeOpened(bool startSweep)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var logsDirectory = workspace.CreateDirectory("logs").FullName;
        var oldPaths = CreateOldLogFiles(logsDirectory, 1001);
        var logFilePath = AutomaticLogFiles.GenerateLogFilePath(logsDirectory, TimeProvider.System);
        Directory.CreateDirectory(logFilePath);
        var errorWriter = new TestStartupErrorWriter();
        var provider = new FileLoggerProvider(logFilePath, logsDirectory, errorWriter, isAutomaticLog: true);
        var loggerFactory = new LoggerFactory();
        using var cancellationManager = new ConsoleCancellationManager(finalDrainBudget: Timeout.InfiniteTimeSpan);
        using (var startupContext = new Program.CliStartupContext(
            new Program.CliLoggingOptions(null, false, logsDirectory, logFilePath, true), errorWriter, loggerFactory,
            provider, new ConsoleLogBufferContext(), loggerFactory.CreateLogger(Program.RootLoggerName),
            cancellationManager, new Aspire.Cli.Acquisition.IdentityChannelReader(typeof(Program).Assembly))
        {
            RetentionTimeProvider = new FakeTimeProvider()
        })
        {
            if (startSweep)
            {
                var sweep = startupContext.StartLogRetentionSweep(CancellationToken.None);
                Assert.NotNull(sweep);
                await sweep;
                Assert.False(File.Exists(oldPaths[0]));
            }
        }

        Assert.False(File.Exists(oldPaths[0]));
        Assert.True(Directory.Exists(logFilePath));
        Assert.False(File.Exists(AutomaticLogFiles.GetCompletionMarkerPath(logsDirectory, logFilePath)));
    }

    [Fact]
    public void Constructor_RemovesNewLogWhenClearingOldMarkerFails()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows enforces delete sharing on an open file.");
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var logsDirectory = workspace.CreateDirectory("logs").FullName;
        var logFilePath = AutomaticLogFiles.GenerateLogFilePath(logsDirectory, TimeProvider.System);
        AutomaticLogFiles.WriteCompletionMarker(logsDirectory, logFilePath);
        var markerPath = AutomaticLogFiles.GetCompletionMarkerPath(logsDirectory, logFilePath);
        using var marker = new FileStream(markerPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var errorWriter = new TestStartupErrorWriter();

        using var provider = new FileLoggerProvider(logFilePath, logsDirectory, errorWriter, isAutomaticLog: true);

        Assert.StartsWith("Could not create log file at ", Assert.Single(errorWriter.MarkupLines));
        Assert.True(File.Exists(markerPath));
        Assert.False(File.Exists(logFilePath));
    }

    [Fact]
    public void DeleteLogFileIfDiscardable_ReportsMarkerFailureWithoutThrowing()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var logsDirectory = workspace.CreateDirectory("logs").FullName;
        var logFilePath = AutomaticLogFiles.GenerateLogFilePath(logsDirectory, TimeProvider.System);
        var errorWriter = new TestStartupErrorWriter();
        using var provider = new FileLoggerProvider(logFilePath, logsDirectory, errorWriter, isAutomaticLog: true);
        var completedDirectory = AutomaticLogFiles.GetCompletedDirectory(logsDirectory);
        Directory.CreateDirectory(Path.GetDirectoryName(completedDirectory)!);
        File.WriteAllText(completedDirectory, "not a directory");

        provider.DeleteLogFileIfDiscardable();

        Assert.True(File.Exists(logFilePath));
        Assert.StartsWith("Could not write CLI log retention marker:", Assert.Single(errorWriter.Lines));
    }

    [Fact]
    public void DeleteLogFileIfDiscardable_DoesNotCreateRetentionDataWithoutLogsDirectory()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var logsDirectory = workspace.CreateDirectory("logs").FullName;
        var logFilePath = AutomaticLogFiles.GenerateLogFilePath(logsDirectory, TimeProvider.System);
        using var provider = new FileLoggerProvider(logFilePath, logsDirectory: null, new TestStartupErrorWriter(), isAutomaticLog: true);

        provider.DeleteLogFileIfDiscardable();

        Assert.True(File.Exists(logFilePath));
        Assert.False(Directory.Exists(AutomaticLogFiles.GetRetentionDirectory(logsDirectory)));
    }

    [Fact]
    public void DeleteLogFileIfDiscardable_MarksLogWhenDeletionFails()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows file sharing prevents deletion of an open file.");
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var logsDirectory = workspace.CreateDirectory("logs").FullName;
        var logFilePath = AutomaticLogFiles.GenerateLogFilePath(logsDirectory, TimeProvider.System);
        var errorWriter = new TestStartupErrorWriter();
        using var provider = new FileLoggerProvider(logFilePath, logsDirectory, errorWriter, isAutomaticLog: true);
        provider.MarkLogFileDiscardableUnlessRetained(CancellationToken.None);
        provider.Dispose();
        using var lockFile = new FileStream(logFilePath, FileMode.Open, FileAccess.Read, FileShare.Read);

        provider.DeleteLogFileIfDiscardable();

        Assert.True(File.Exists(logFilePath));
        Assert.True(File.Exists(AutomaticLogFiles.GetCompletionMarkerPath(logsDirectory, logFilePath)));
        Assert.StartsWith($"Could not discard CLI log file '{logFilePath}':", Assert.Single(errorWriter.Lines));
    }

    [Fact]
    public void StartupContextDispose_SkipsPruningAfterDiscardedOneShotLog()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var logsDirectory = workspace.CreateDirectory("logs").FullName;
        var oldPaths = CreateOldLogFiles(logsDirectory, 1001);
        var logFilePath = AutomaticLogFiles.GenerateLogFilePath(logsDirectory, TimeProvider.System);
        var errorWriter = new TestStartupErrorWriter();
        var provider = new FileLoggerProvider(logFilePath, logsDirectory, errorWriter, isAutomaticLog: true);
        var loggerFactory = new LoggerFactory();
        using var cancellationManager = new ConsoleCancellationManager(finalDrainBudget: Timeout.InfiniteTimeSpan);

        using (var startupContext = new Program.CliStartupContext(
            new Program.CliLoggingOptions(null, false, logsDirectory, logFilePath, true),
            errorWriter,
            loggerFactory,
            provider,
            new ConsoleLogBufferContext(),
            loggerFactory.CreateLogger(Program.RootLoggerName),
            cancellationManager,
            new Aspire.Cli.Acquisition.IdentityChannelReader(typeof(Program).Assembly)))
        {
            provider.MayDiscardLogOnSuccess = true;
            provider.MarkLogFileDiscardableUnlessRetained(CancellationToken.None);
        }

        Assert.False(File.Exists(logFilePath));
        Assert.Equal(oldPaths.Order(), Directory.GetFiles(logsDirectory, "cli_*.log").Order());
    }

    private static List<string> CreateOldLogFiles(string directory, int count)
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var paths = new List<string>(count);
        for (var index = 0; index < count; index++)
        {
            var path = AutomaticLogFiles.GenerateLogFilePath(directory, timeProvider);
            File.WriteAllText(path, string.Empty);
            AutomaticLogFiles.WriteCompletionMarker(directory, path);
            File.SetLastWriteTimeUtc(path, timeProvider.GetUtcNow().UtcDateTime);
            paths.Add(path);
            timeProvider.Advance(TimeSpan.FromMinutes(1));
        }

        return paths;
    }

    private static string GetWindowsShortPath(string path)
    {
        using var process = Process.Start(new ProcessStartInfo(
            Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe",
            $"/d /c for %I in (\"{path}\") do @echo %~sI")
        {
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true
        })!;
        var shortPath = process.StandardOutput.ReadToEnd().Trim();
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
        return shortPath;
    }

    private sealed class ThrowingLoggerFactory : ILoggerFactory
    {
        public void AddProvider(ILoggerProvider provider)
        {
        }

        public ILogger CreateLogger(string categoryName) => Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

        public void Dispose() => throw new InvalidOperationException("Logger factory disposal failed.");
    }
}
