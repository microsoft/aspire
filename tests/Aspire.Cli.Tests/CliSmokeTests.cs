// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using Aspire.Cli.Commands;
using Aspire.Cli.Configuration;
using Aspire.Cli.Diagnostics;
using Aspire.Cli.Resources;
using Aspire.Hosting;
using Aspire.Hosting.Utils;
using Aspire.Shared;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.DotNet.RemoteExecutor;

namespace Aspire.Cli.Tests;

public class CliSmokeTests(ITestOutputHelper outputHelper)
{
    // Every invocation of Program.Main runs in a child process with its own Aspire home. Running against the
    // developer's real home would write automatic logs there and run retention sweeps that prune their diagnostics.
    private static RemoteInvokeOptions CreateIsolatedCliOptions(string workingDirectory, string aspireHome)
    {
        var options = new RemoteInvokeOptions();
        options.StartInfo.RedirectStandardOutput = true;
        options.StartInfo.WorkingDirectory = workingDirectory;
        options.StartInfo.Environment[KnownConfigNames.AspireHome] = aspireHome;

        // A test started from an editor terminal would otherwise route the child's output through
        // the extension backchannel instead of the console.
        foreach (var name in options.StartInfo.Environment.Keys.Where(AppHostLauncher.IsExtensionEnvironmentVariable).ToList())
        {
            options.StartInfo.Environment.Remove(name);
        }

        // An inherited identity override, such as the ASPIRE_CLI_NUGET_SERVICE_INDEX that
        // .github/workflows/run-tests.yml sets for this project, makes the CLI print an emulation
        // warning, and a run that prints a warning keeps its automatic log.
        foreach (var name in AspireCliIdentityEnvVars.IdentityEnvVarNames)
        {
            options.StartInfo.Environment.Remove(name);
        }

        return options;
    }

    [Theory]
    [InlineData(new string[] { }, CliExitCodes.InvalidCommand)]
    [InlineData(new[] { "-d", "--help" }, CliExitCodes.Success)]
    [InlineData(new[] { "--help" }, CliExitCodes.Success)]
    [InlineData(new[] { "--version" }, CliExitCodes.Success)]
    public void MainReturnsExpectedExitCode(string[] args, int expectedExitCode)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var home = workspace.CreateDirectory("aspire-home");

        using var result = RemoteExecutor.Invoke(static async (argsValue, expectedExitCodeValue) =>
        {
            var exitCode = await Program.Main(argsValue.Split(' ', StringSplitOptions.RemoveEmptyEntries)).DefaultTimeout();
            Assert.Equal(int.Parse(expectedExitCodeValue, CultureInfo.InvariantCulture), exitCode);
        }, string.Join(' ', args), expectedExitCode.ToString(CultureInfo.InvariantCulture), options: CreateIsolatedCliOptions(workspace.Path, home.FullName));

        outputHelper.WriteLine(result.Process.StandardOutput.ReadToEnd());
    }

    [Theory]
    [InlineData("--log-file")]
    [InlineData("--log-file=")]
    [InlineData("--log-file:")]
    public void EmptyLogFileOptionDoesNotTruncateFollowingOption(string logFileOption)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var home = workspace.CreateDirectory("aspire-home");
        var optionPath = Path.Combine(workspace.Path, "--format=json");
        File.WriteAllText(optionPath, "preserve this file");

        using (var result = RemoteExecutor.Invoke(static async option =>
        {
            await Program.Main(["--version", option, "--format=json", "--nologo"]).DefaultTimeout();
        }, logFileOption, options: CreateIsolatedCliOptions(workspace.Path, home.FullName)))
        {
            outputHelper.WriteLine(result.Process.StandardOutput.ReadToEnd());
        }

        Assert.Equal("preserve this file", File.ReadAllText(optionPath));
    }

    [Theory]
    [InlineData("--log-file")]
    [InlineData("--log-file=")]
    [InlineData("--log-file:")]
    public void MissingLogFileValueDoesNotConsumeKnownOption(string option)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var home = workspace.CreateDirectory("aspire-home");
        var existingFile = Path.Combine(workspace.Path, "--nologo");
        File.WriteAllText(existingFile, "preserve this file");

        using (var result = RemoteExecutor.Invoke(static async logOption =>
        {
            var exitCode = await Program.Main(["ps", logOption, "--nologo", "--format=json"]).DefaultTimeout();
            Assert.Equal(CliExitCodes.InvalidCommand, exitCode);
        }, option, options: CreateIsolatedCliOptions(workspace.Path, home.FullName)))
        {
            outputHelper.WriteLine(result.Process.StandardOutput.ReadToEnd());
        }

        Assert.Equal("preserve this file", File.ReadAllText(existingFile));
    }

    [Theory]
    [InlineData("ps --log-file --version")]
    [InlineData("run --non-interactive --log-file --version -- --log-file=--version")]
    [InlineData("run --non-interactive --log-file --version @forwarded.rsp --log-file=--version")]
    public void SeparatedDashPrefixedLogFileDoesNotTruncateExistingFile(string arguments)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var home = workspace.CreateDirectory("aspire-home");
        var existingFile = Path.Combine(workspace.Path, "--version");
        File.WriteAllText(existingFile, "preserve this file");
        File.WriteAllText(Path.Combine(workspace.Path, "forwarded.rsp"), "--");

        using (var result = RemoteExecutor.Invoke(static async commandLine =>
        {
            var exitCode = await Program.Main(commandLine.Split(' ')).DefaultTimeout();
            Assert.Equal(CliExitCodes.InvalidCommand, exitCode);
        }, arguments, options: CreateIsolatedCliOptions(workspace.Path, home.FullName)))
        {
            outputHelper.WriteLine(result.Process.StandardOutput.ReadToEnd());
        }

        Assert.Equal("preserve this file", File.ReadAllText(existingFile));
        var logsDirectory = Path.Combine(home.FullName, "logs");
        var fallbackLog = Assert.Single(Directory.GetFiles(logsDirectory, "cli_*.log"));
        Assert.Contains(ErrorStrings.InvalidLogFileOption, File.ReadAllText(fallbackLog));
    }

    [Theory]
    [InlineData("--log-file={0}", "-diagnostics")]
    [InlineData("--log-file={0}", "-diagnostics=main.log")]
    [InlineData("--log-file={0}", "custom.log")]
    [InlineData("--log-file={0}", "--nologo")]
    [InlineData("--log-file:{0}", "--version")]
    [InlineData("--log-file {0}", "./--version")]
    [InlineData("--log-file: {0}", "custom.log")]
    public void BoundCustomLogFileIncludesStartupDiagnostics(string argumentFormat, string logFilePath)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var home = workspace.CreateDirectory("aspire-home");

        using (var result = RemoteExecutor.Invoke(static async options =>
        {
            var exitCode = await Program.Main(["config", "info", "--json", "--nologo", .. options.Split(' ')]).DefaultTimeout();
            Assert.Equal(CliExitCodes.Success, exitCode);
        }, string.Format(System.Globalization.CultureInfo.InvariantCulture, argumentFormat, logFilePath),
            options: CreateIsolatedCliOptions(workspace.Path, home.FullName)))
        {
            outputHelper.WriteLine(result.Process.StandardOutput.ReadToEnd());
        }

        var log = File.ReadAllText(Path.Combine(workspace.Path, logFilePath));
        Assert.Contains("Aspire CLI version:", log);
        Assert.Contains($"Log file: {logFilePath}", log);
        Assert.Empty(Directory.GetFiles(home.FullName, "cli_*.log", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData("ps --output --log-file existing.log")]
    [InlineData("ps --log-file --log-file existing.log")]
    [InlineData("ps --log-file unused.log --log-file existing.log")]
    [InlineData("ps --log-file existing.log --log-file unused.log")]
    [InlineData("ps -- --log-file existing.log")]
    [InlineData("[suggest] ps --log-file existing.log")]
    public void UnboundOrInvalidCustomLogFilePreservesExistingFile(string arguments)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var home = workspace.CreateDirectory("aspire-home");
        var logFile = Path.Combine(workspace.Path, "existing.log");
        File.WriteAllText(logFile, "preserve this file");

        using (var result = RemoteExecutor.Invoke(static async options =>
        {
            await Program.Main([.. options.Split(' '), "--nologo"]).DefaultTimeout();
        }, arguments, options: CreateIsolatedCliOptions(workspace.Path, home.FullName)))
        {
            outputHelper.WriteLine(result.Process.StandardOutput.ReadToEnd());
        }

        Assert.Equal("preserve this file", File.ReadAllText(logFile));
    }

    [Theory]
    [InlineData("invalid-locale", false)]
    [InlineData("", true)]
    [InlineData("en-US", true)]
    [InlineData("fr", true)]
    [InlineData("fr", true, "DOTNET_CLI_UI_LANGUAGE")]
    [InlineData("el", false)]
    public void LocaleOverrideReturnsExitCode(string locale, bool isValid, string environmentVariableName = "ASPIRE_LOCALE_OVERRIDE")
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var home = workspace.CreateDirectory("aspire-home");

        using var result = RemoteExecutor.Invoke(async (loc, validStr, envVar) =>
        {
            var valid = bool.Parse(validStr);
            await using var errorWriter = new StringWriter();
            var oldErrorOutput = Console.Error;
            Console.SetError(errorWriter);
            Environment.SetEnvironmentVariable(envVar, loc);
            // Suppress first-time use notice to avoid extra lines in stderr
            Environment.SetEnvironmentVariable(Aspire.Cli.CliConfigNames.NoLogo, "true");
            await Program.Main([]).DefaultTimeout();
            Environment.SetEnvironmentVariable(envVar, null);
            Environment.SetEnvironmentVariable(Aspire.Cli.CliConfigNames.NoLogo, null);
            Console.SetError(oldErrorOutput);

            var errorOutput = errorWriter.ToString();
            var lines = errorOutput.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);

            // Write to stdout so it can be captured by the test harness
            Console.WriteLine($"Error output: {errorOutput}");

            // Valid locales should not produce locale error messages
            if (valid)
            {
                Assert.DoesNotContain(lines, line => line.Contains("locale", StringComparison.OrdinalIgnoreCase));
            }
            else
            {
                Assert.Contains(lines, line => line.Contains("locale", StringComparison.OrdinalIgnoreCase));
            }
        }, locale, isValid.ToString(), environmentVariableName, options: CreateIsolatedCliOptions(workspace.Path, home.FullName));

        outputHelper.WriteLine(result.Process.StandardOutput.ReadToEnd());
    }

    [Fact]
    public void DebugOutputWritesToStderr()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var home = workspace.CreateDirectory("aspire-home");

        using var result = RemoteExecutor.Invoke(async () =>
        {
            await using var errorWriter = new StringWriter();
            var oldErrorOutput = Console.Error;
            Console.SetError(errorWriter);

            await Program.Main(["-d", "--help"]).DefaultTimeout();

            Console.SetError(oldErrorOutput);
            var errorOutput = errorWriter.ToString();

            // Write to stdout so it can be captured by the test harness
            Console.WriteLine($"Error output: {errorOutput}");

            // Debug mode should write log output to stderr (SpectreConsoleLogger uses [HH:mm:ss] [level] Category: message format)
            // The root logger category is "Aspire.Cli" which GetShortCategoryName shortens to "Cli".
            var lines = errorOutput.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
            Assert.Contains(lines, line => line.EndsWith("[dbug] Cli: Parsing arguments: -d --help"));
        }, options: CreateIsolatedCliOptions(workspace.Path, home.FullName));

        outputHelper.WriteLine(result.Process.StandardOutput.ReadToEnd());
    }

    [Fact]
    public void CredentialBearingSourceIsRedactedFromInvocationLog()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var home = workspace.CreateDirectory("aspire-home");
        var logFilePath = Path.Combine(workspace.WorkspaceRoot.FullName, "credential-source.log");
        var source = string.Concat(
            "https://",
            "credential-user:credential-password",
            "@source.example/v3/index.json?token=query-secret#fragment-secret");

        using var result = RemoteExecutor.Invoke(async (logPath, packageSource) =>
        {
            var exitCode = await Program.Main(
                [
                    "add",
                    "Aspire.Hosting.Redis",
                    "--source",
                    packageSource,
                    "--log-file",
                    logPath,
                    "--non-interactive",
                    "--nologo"
                ]).DefaultTimeout();

            Assert.Equal(CliExitCodes.InvalidCommand, exitCode);
            var logContents = await File.ReadAllTextAsync(logPath);
            Assert.Contains(
                "Command: aspire add Aspire.Hosting.Redis --source https://***@source.example/v3/index.json",
                logContents,
                StringComparison.Ordinal);
            Assert.Contains(
                "Parsing arguments: add Aspire.Hosting.Redis --source https://***@source.example/v3/index.json",
                logContents,
                StringComparison.Ordinal);
            Assert.False(logContents.Contains("credential-user", StringComparison.Ordinal), logContents);
            Assert.False(logContents.Contains("credential-password", StringComparison.Ordinal), logContents);
            Assert.False(logContents.Contains("query-secret", StringComparison.Ordinal), logContents);
            Assert.False(logContents.Contains("fragment-secret", StringComparison.Ordinal), logContents);
        }, logFilePath, source, options: CreateIsolatedCliOptions(workspace.Path, home.FullName));

        outputHelper.WriteLine(result.Process.StandardOutput.ReadToEnd());
    }

    [Fact]
    public void VersionFlagSuppressesBanner()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var home = workspace.CreateDirectory("aspire-home");

        using var result = RemoteExecutor.Invoke(async () =>
        {
            await using var outputWriter = new StringWriter();
            var oldOutput = Console.Out;
            Console.SetOut(outputWriter);

            await Program.Main(["--version"]).DefaultTimeout();

            Console.SetOut(oldOutput);
            var output = outputWriter.ToString();

            // Write to stdout so it can be captured by the test harness
            Console.WriteLine($"Output: {output}");

            // The output should only contain the version, not the animated banner
            // The banner contains "Welcome to the" and ASCII art
            Assert.DoesNotContain("Welcome to the", output);
            Assert.DoesNotContain("█████", output);
            
            // The output should contain a version number
            Assert.Contains(".", output); // Version should have at least one dot
        }, options: CreateIsolatedCliOptions(workspace.Path, home.FullName));

        outputHelper.WriteLine(result.Process.StandardOutput.ReadToEnd());
    }

    [Fact]
    public void FailedOneShotQueryKeepsAutomaticLog()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var home = workspace.CreateDirectory("aspire-home");

        // A `ps` snapshot without `--follow` is rejected before any AppHost is scanned, so this
        // failure never touches AppHosts running on the machine.
        using var result = RemoteExecutor.Invoke(async () =>
        {
            var exitCode = await Program.Main(["ps", "--output", "snapshot", "--non-interactive", "--nologo"]).DefaultTimeout();
            Assert.Equal(CliExitCodes.InvalidCommand, exitCode);
        }, options: CreateIsolatedCliOptions(workspace.Path, home.FullName));

        outputHelper.WriteLine(result.Process.StandardOutput.ReadToEnd());

        Assert.Single(Directory.GetFiles(Path.Combine(home.FullName, "logs"), "cli_*.log"));
    }

    [Fact]
    public void SuccessfulVersionQueryDeletesAutomaticLog()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var home = workspace.CreateDirectory("aspire-home");

        using var result = RemoteExecutor.Invoke(async () =>
        {
            var exitCode = await Program.Main(["--version"]).DefaultTimeout();
            Assert.Equal(CliExitCodes.Success, exitCode);
        }, options: CreateIsolatedCliOptions(workspace.Path, home.FullName));

        outputHelper.WriteLine(result.Process.StandardOutput.ReadToEnd());

        // The CLI creates the logs directory for its automatic log, so requiring it keeps this from passing
        // when the log was written somewhere else.
        var logsDirectory = Path.Combine(home.FullName, "logs");
        Assert.True(Directory.Exists(logsDirectory));
        Assert.Empty(Directory.GetFiles(logsDirectory, "cli_*.log"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void VersionQueryPrunesDuringInvocationOnlyWhenLogIsRetained(bool keepLog)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var home = workspace.CreateDirectory("aspire-home");
        var existingLogs = SeedOldAutomaticLogs(home, 1001);

        using (RemoteExecutor.Invoke(static async (oldestLog, keepLogValue) =>
        {
            var keepLog = bool.Parse(keepLogValue);
            string[] args = keepLog ? ["--version", "--debug"] : ["--version"];
            var originalOutput = Console.Out;
            using var output = new VersionOutputWriter(oldestLog, keepLog);
            Console.SetOut(output);
            try
            {
                var exitCode = await Program.Main(args).DefaultTimeout();
                Assert.Equal(CliExitCodes.Success, exitCode);
                Assert.True(output.WroteVersion);
            }
            finally
            {
                Console.SetOut(originalOutput);
            }
        }, existingLogs[0], keepLog.ToString(), options: CreateIsolatedCliOptions(workspace.Path, home.FullName)))
        {
        }

        if (keepLog)
        {
            Assert.False(File.Exists(existingLogs[0]));
            Assert.True(File.Exists(existingLogs[1]));
        }
        else
        {
            Assert.Equal(existingLogs.Order(), Directory.GetFiles(Path.Combine(home.FullName, "logs")).Order());
            Assert.False(Directory.Exists(AutomaticLogFiles.GetRetentionDirectory(Path.Combine(home.FullName, "logs"))));
        }
    }

    [Fact]
    public void StartupFailureFinalizesItsAutomaticLogWithoutOpeningTheCustomPath()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var home = workspace.CreateDirectory("aspire-home");
        File.WriteAllText(Path.Combine(workspace.Path, AspireConfigFile.FileName), "{invalid");
        var customLogPath = Path.Combine(workspace.Path, "custom.log");
        File.WriteAllText(customLogPath, "preserve this file");

        using (RemoteExecutor.Invoke(static async () =>
        {
            var exitCode = await Program.Main(["config", "info", "--log-file", "custom.log"]).DefaultTimeout();
            Assert.Equal(CliExitCodes.FailedToStartCli, exitCode);
        }, options: CreateIsolatedCliOptions(workspace.Path, home.FullName)))
        {
        }

        var logsDirectory = Path.Combine(home.FullName, "logs");
        Assert.Equal("preserve this file", File.ReadAllText(customLogPath));
        var retainedLog = Assert.Single(Directory.GetFiles(logsDirectory, "cli_*.log"));
        Assert.Contains("Failed to load configuration or start CLI.", File.ReadAllText(retainedLog));
        Assert.True(File.Exists(AutomaticLogFiles.GetCompletionMarkerPath(logsDirectory, retainedLog)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DetachedStartupFailureWritesToTheParentLogPath(bool invalidConfiguration)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var home = workspace.CreateDirectory("aspire-home");
        if (invalidConfiguration)
        {
            File.WriteAllText(Path.Combine(workspace.Path, AspireConfigFile.FileName), "{invalid");
        }

        var logsDirectory = Path.Combine(home.FullName, "logs");
        var logPath = AutomaticLogFiles.GenerateDetachedChildLogFilePath(logsDirectory, TimeProvider.System);
        var options = CreateIsolatedCliOptions(workspace.Path, home.FullName);
        options.StartInfo.Environment[AppHostLauncher.DetachedChildLogFileEnvironmentVariable] = logPath;
        options.StartInfo.Environment[KnownConfigNames.CliRunDetached] = "true";

        using (var result = RemoteExecutor.Invoke(static async (path, invalidConfig) =>
        {
            var hasInvalidConfig = bool.Parse(invalidConfig);
            string[] args = hasInvalidConfig
                ? ["run", "--non-interactive", "--log-file", path]
                : ["run", "--non-interactive", "--log-file", path, "--log-file"];
            var exitCode = await Program.Main(args).DefaultTimeout();
            Assert.Equal(hasInvalidConfig ? CliExitCodes.FailedToStartCli : CliExitCodes.InvalidCommand, exitCode);
        }, logPath, invalidConfiguration.ToString(), options: options))
        {
            outputHelper.WriteLine(result.Process.StandardOutput.ReadToEnd());
        }

        Assert.Equal(logPath, Assert.Single(Directory.GetFiles(logsDirectory, "cli_*.log")));
        Assert.Contains(invalidConfiguration ? "Failed to load configuration or start CLI." : $"Exit code: {CliExitCodes.InvalidCommand}", File.ReadAllText(logPath));
        Assert.True(File.Exists(AutomaticLogFiles.GetCompletionMarkerPath(logsDirectory, logPath)));
    }

    private static string[] SeedOldAutomaticLogs(DirectoryInfo home, int count)
    {
        var logsDirectory = Directory.CreateDirectory(Path.Combine(home.FullName, "logs")).FullName;
        var oldTime = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var paths = new string[count];
        for (var i = 0; i < count; i++)
        {
            paths[i] = Path.Combine(logsDirectory, $"cli_20000101T000000_{i:x8}.log");
            File.WriteAllText(paths[i], string.Empty);
            File.SetLastWriteTimeUtc(paths[i], oldTime);
        }

        return paths;
    }

    [Fact]
    public void SuccessfulToolingQueryDeletesAutomaticLog()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var home = workspace.CreateDirectory("aspire-home");

        // The VS Code extension runs this exact command line, so it exercises the full Main path for a polled query.
        using var result = RemoteExecutor.Invoke(async () =>
        {
            var exitCode = await Program.Main(["config", "info", "--json", "--nologo"]).DefaultTimeout();
            Assert.Equal(CliExitCodes.Success, exitCode);
        }, options: CreateIsolatedCliOptions(workspace.Path, home.FullName));

        outputHelper.WriteLine(result.Process.StandardOutput.ReadToEnd());

        var logsDirectory = Path.Combine(home.FullName, "logs");
        Assert.True(Directory.Exists(logsDirectory));
        Assert.Empty(Directory.GetFiles(logsDirectory, "cli_*.log"));
    }

    [Theory]
    [InlineData("logs")]
    [InlineData("cli")]
    public async Task ReservedCustomLogPathIsRejectedAndDiagnosticsGoToAutomaticLog(string directoryName)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var home = workspace.CreateDirectory("aspire-home");
        var reservedDirectory = Directory.CreateDirectory(Path.Combine(home.FullName, directoryName)).FullName;
        var logPath = Path.Combine(reservedDirectory, "debug.log");
        File.WriteAllText(logPath, "existing");
        var requestedPath = logPath.ToUpperInvariant();
        var expectedError = string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorStrings.ReservedLogFilePath, requestedPath);
        var options = CreateIsolatedCliOptions(workspace.Path, home.FullName);
        options.StartInfo.RedirectStandardError = true;

        using (var result = RemoteExecutor.Invoke(async path =>
        {
            var exitCode = await Program.Main(["config", "info", "--json", "--log-file", path, "--nologo"]).DefaultTimeout();
            Assert.Equal(CliExitCodes.InvalidCommand, exitCode);
        }, requestedPath, options: options))
        {
            var standardOutput = result.Process.StandardOutput.ReadToEndAsync();
            var standardError = result.Process.StandardError.ReadToEndAsync();
            Assert.Empty(await standardOutput.DefaultTimeout());
            Assert.Contains(expectedError, await standardError.DefaultTimeout());
        }

        Assert.Equal("existing", File.ReadAllText(logPath));
        var logsDirectory = Path.Combine(home.FullName, "logs");
        var fallbackLog = Assert.Single(Directory.GetFiles(logsDirectory, "cli_*.log"));
        Assert.True(AutomaticLogFiles.IsGeneratedLogFileName(Path.GetFileName(fallbackLog)));
        var log = File.ReadAllText(fallbackLog);
        Assert.Contains("Aspire CLI version:", log);
        Assert.Contains(expectedError, log);
        Assert.Contains($"Exit code: {CliExitCodes.InvalidCommand}", log);
        Assert.True(File.Exists(AutomaticLogFiles.GetCompletionMarkerPath(logsDirectory, fallbackLog)));
    }

    [Theory]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, true)]
    public void DetachedLogHandoff_RequiresTheHandedOffReservedPath(bool matchingPath, bool validHandoff, bool useRelativeHome)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var home = workspace.CreateDirectory("aspire-home");
        // On macOS a workspace under /var has a physical working directory under /private/var.
        // Use that same base for the handoff and the child's relative ASPIRE_HOME.
        var workingDirectory = PathNormalizer.ResolveToFilesystemPath(workspace.Path);
        var homePath = Path.Combine(workingDirectory, home.Name);
        var logsDirectory = Path.Combine(homePath, "logs");
        var childLogPath = AutomaticLogFiles.GenerateDetachedChildLogFilePath(logsDirectory, TimeProvider.System);
        var options = CreateIsolatedCliOptions(workingDirectory, useRelativeHome ? Path.Combine(".", home.Name) : homePath);
        var handedOffPath = matchingPath
            ? childLogPath
            : validHandoff
                ? AutomaticLogFiles.GenerateDetachedChildLogFilePath(logsDirectory, TimeProvider.System)
                : Path.Combine(logsDirectory, "another.log");
        options.StartInfo.Environment[AppHostLauncher.DetachedChildLogFileEnvironmentVariable] = handedOffPath;

        using var result = RemoteExecutor.Invoke(async (logPath, shouldMatch) =>
        {
            var exitCode = await Program.Main(["config", "info", "--log-file", logPath, "--nologo"]).DefaultTimeout();
            Assert.Equal(bool.Parse(shouldMatch) ? CliExitCodes.Success : CliExitCodes.InvalidCommand, exitCode);
            Assert.Null(Environment.GetEnvironmentVariable(AppHostLauncher.DetachedChildLogFileEnvironmentVariable));
        }, childLogPath, matchingPath.ToString(), options: options);
        outputHelper.WriteLine(result.Process.StandardOutput.ReadToEnd());

        var actualLogPath = Assert.Single(Directory.GetFiles(logsDirectory, "cli_*.log"));
        if (validHandoff)
        {
            Assert.Equal(handedOffPath, actualLogPath);
        }
        else
        {
            Assert.True(AutomaticLogFiles.IsGeneratedLogFileName(Path.GetFileName(actualLogPath)));
            Assert.False(AutomaticLogFiles.IsDetachedChildLogFileName(Path.GetFileName(actualLogPath)));
        }
        Assert.Equal(matchingPath, File.Exists(childLogPath));
        Assert.True(File.Exists(AutomaticLogFiles.GetCompletionMarkerPath(logsDirectory, actualLogPath)));
    }

#if DEBUG
    [Fact]
    public void RenderScenarioOutputsPublishSummaryStressCase()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var home = workspace.CreateDirectory("aspire-home");

        using var result = RemoteExecutor.Invoke((Func<Task>)(async () =>
        {
            await using var outputWriter = new StringWriter();
            await using var errorWriter = new StringWriter();
            var oldOut = Console.Out;
            var oldError = Console.Error;
            Console.SetOut(outputWriter);
            Console.SetError(errorWriter);

            Environment.SetEnvironmentVariable(CliConfigNames.NoLogo, "true");

            var exitCode = await Program.Main(["--non-interactive", "render", "--scenario", "publish-summary-duration-extremes", "--console-width", "80"]).DefaultTimeout();

            Environment.SetEnvironmentVariable(CliConfigNames.NoLogo, null);
            Console.SetOut(oldOut);
            Console.SetError(oldError);

            var combinedOutput = outputWriter.ToString() + errorWriter.ToString();

            Console.WriteLine(combinedOutput);

            Assert.Equal((int)CliExitCodes.Success, exitCode);
            Assert.Contains("=== Duration extremes ===", combinedOutput);
            Assert.Contains("Steps Summary:", combinedOutput);
            Assert.Contains("Tiny 0.2ms event", combinedOutput);
            Assert.Contains("Zero event", combinedOutput);
            Assert.Contains('╴', combinedOutput);
        }), options: CreateIsolatedCliOptions(workspace.Path, home.FullName));

        outputHelper.WriteLine(result.Process.StandardOutput.ReadToEnd());
    }
#endif

    private sealed class VersionOutputWriter(string oldestLog, bool expectPruning) : StringWriter
    {
        public bool WroteVersion { get; private set; }

        public override void WriteLine(string? value)
        {
            // Hold the invocation open until background pruning is observable, without relying on exit cleanup.
            if (expectPruning)
            {
                Assert.True(SpinWait.SpinUntil(() => !File.Exists(oldestLog), TimeSpan.FromSeconds(15)));
            }
            else
            {
                Assert.True(File.Exists(oldestLog));
            }

            WroteVersion = true;
            base.WriteLine(value);
        }
    }
}
