// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Runtime.InteropServices;
using Aspire.Cli.DotNet;
using Aspire.Cli.Npm;
using Aspire.Cli.Telemetry;
using Aspire.Cli.Tests.Acquisition;
using Aspire.Cli.Tests.TestServices;
using Aspire.Cli.Tests.Utils;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aspire.Cli.Tests.Npm;

[Collection(EnvVarMutatingTestCollection.Name)]
public class NpmRunnerTests(ITestOutputHelper outputHelper)
{
    [Fact]
    public void PackageRegistry_UsesPublicNpmRegistry()
    {
        var registryConstants = typeof(NpmRunner)
            .GetFields(System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)
            .Where(field => field.IsLiteral && field.FieldType == typeof(string) && field.Name.Contains("Registry", StringComparison.Ordinal))
            .Select(field => (string?)field.GetRawConstantValue())
            .ToArray();

        Assert.Contains("https://registry.npmjs.org/", registryConstants);
        Assert.DoesNotContain(registryConstants, value => value?.Contains("pkgs.dev.azure.com", StringComparison.OrdinalIgnoreCase) is true);
    }

    [Fact]
    public void IsAvailable_UsesInjectedPath()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        WriteFakeNpm(workspace.WorkspaceRoot);
        using var pathOverride = new EnvVarOverride("PATH", string.Empty);
        var environment = new TestEnvironment(new Dictionary<string, string?>
        {
            ["PATH"] = workspace.WorkspaceRoot.FullName,
            ["PATHEXT"] = OperatingSystem.IsWindows() ? ".CMD" : null
        });
        using var profilingTelemetry = new ProfilingTelemetry(new ConfigurationBuilder().Build());
        var runner = new NpmRunner(
            environment,
            new Aspire.Shared.TemporaryStorage(),
            CreateProcessExecutionFactory(),
            NullLogger<NpmRunner>.Instance,
            profilingTelemetry);

        Assert.True(runner.IsAvailable);
    }

    [Fact]
    public void CreateNpmProcessStartInfo_SetsCommonProperties()
    {
        using var stdin = File.OpenNullHandle();
        var startInfo = NpmRunner.CreateNpmProcessStartInfo("/usr/bin/npm", ["view", "express", "version"], "/tmp/workdir", new TestEnvironment(), stdin);

        // npm must see EOF on stdin rather than the CLI's terminal (#16791).
        Assert.Same(stdin, startInfo.StandardInputHandle);
        Assert.False(startInfo.RedirectStandardInput);
        Assert.True(startInfo.RedirectStandardOutput);
        Assert.True(startInfo.RedirectStandardError);
        Assert.False(startInfo.UseShellExecute);
        Assert.True(startInfo.CreateNoWindow);
        Assert.Equal("/tmp/workdir", startInfo.WorkingDirectory);
    }

    [Fact]
    public void CreateNpmProcessStartInfo_OnWindows_WithCmdExtension_UsesCmdExe()
    {
        Assert.SkipUnless(RuntimeInformation.IsOSPlatform(OSPlatform.Windows), "Windows-only test.");

        using var stdin = File.OpenNullHandle();
        var startInfo = NpmRunner.CreateNpmProcessStartInfo(
            @"C:\Program Files\nodejs\npm.cmd",
            ["view", "@playwright/cli@0.1.1", "version", "--registry", "https://registry.npmjs.org/"],
            @"C:\temp\workdir", new TestEnvironment(), stdin);

        Assert.Equal(Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe", startInfo.FileName);
        Assert.Empty(startInfo.ArgumentList);
        Assert.Equal(@"C:\Program Files\nodejs\npm.cmd", startInfo.Environment["ASPIRE_COMMAND_SHIM_PATH"]);
        Assert.Equal(
            ["view", "@playwright/cli@0.1.1", "version", "--registry", "https://registry.npmjs.org/"],
            Enumerable.Range(0, 5).Select(index => startInfo.Environment[$"ASPIRE_COMMAND_SHIM_ARGUMENT_{index}"]));
        Assert.StartsWith("/D /V:OFF /S /C ", startInfo.Arguments);
        Assert.Equal(@"C:\temp\workdir", startInfo.WorkingDirectory);
    }

    [Fact]
    public void CreateNpmProcessStartInfo_OnWindows_WithCmdExtension_WrapsInOuterQuotes()
    {
        Assert.SkipUnless(RuntimeInformation.IsOSPlatform(OSPlatform.Windows), "Windows-only test.");

        using var stdin = File.OpenNullHandle();
        var startInfo = NpmRunner.CreateNpmProcessStartInfo(
            @"C:\Program Files\nodejs\npm.cmd",
            ["view", "express", "version"],
            @"C:\temp", new TestEnvironment(), stdin);

        var args = startInfo.Arguments;
        Assert.Equal(
            "/D /V:OFF /S /C \"\"%ASPIRE_COMMAND_SHIM_PATH%\" \"%ASPIRE_COMMAND_SHIM_ARGUMENT_0%\" \"%ASPIRE_COMMAND_SHIM_ARGUMENT_1%\" \"%ASPIRE_COMMAND_SHIM_ARGUMENT_2%\"\"",
            args);
    }

    [Fact]
    public void CreateNpmProcessStartInfo_OnWindows_WithExeExtension_DoesNotUseCmdExe()
    {
        Assert.SkipUnless(RuntimeInformation.IsOSPlatform(OSPlatform.Windows), "Windows-only test.");

        using var stdin = File.OpenNullHandle();
        var startInfo = NpmRunner.CreateNpmProcessStartInfo(
            @"C:\Program Files\nodejs\npm.exe",
            ["view", "express", "version"],
            @"C:\temp", new TestEnvironment(), stdin);

        Assert.Equal(@"C:\Program Files\nodejs\npm.exe", startInfo.FileName);
        Assert.Equal(["view", "express", "version"], startInfo.ArgumentList);
        Assert.Empty(startInfo.Arguments);
    }

    [Fact]
    public void CreateNpmProcessStartInfo_OnNonWindows_UsesDirectInvocation()
    {
        Assert.SkipUnless(!RuntimeInformation.IsOSPlatform(OSPlatform.Windows), "Non-Windows-only test.");

        using var stdin = File.OpenNullHandle();
        var startInfo = NpmRunner.CreateNpmProcessStartInfo(
            "/usr/local/bin/npm",
            ["view", "@playwright/cli@0.1.1", "version"],
            "/tmp/workdir", new TestEnvironment(), stdin);

        Assert.Equal("/usr/local/bin/npm", startInfo.FileName);
        Assert.Equal(["view", "@playwright/cli@0.1.1", "version"], startInfo.ArgumentList);
        Assert.Empty(startInfo.Arguments);
    }

    [Fact]
    public void CreateNpmProcessStartInfo_OnNonWindows_CmdExtensionIsIgnored()
    {
        Assert.SkipUnless(!RuntimeInformation.IsOSPlatform(OSPlatform.Windows), "Non-Windows-only test.");

        // On non-Windows, even a .cmd path is invoked directly (not via cmd.exe).
        using var stdin = File.OpenNullHandle();
        var startInfo = NpmRunner.CreateNpmProcessStartInfo(
            "/usr/local/bin/npm.cmd",
            ["view", "express", "version"],
            "/tmp", new TestEnvironment(), stdin);

        Assert.Equal("/usr/local/bin/npm.cmd", startInfo.FileName);
        Assert.Equal(["view", "express", "version"], startInfo.ArgumentList);
        Assert.Empty(startInfo.Arguments);
    }

    [Fact]
    public void CreateNpmProcessStartInfo_WithEmptyArgs_OnNonWindows_ProducesValidStartInfo()
    {
        Assert.SkipUnless(!RuntimeInformation.IsOSPlatform(OSPlatform.Windows), "Non-Windows-only test.");

        using var stdin = File.OpenNullHandle();
        var startInfo = NpmRunner.CreateNpmProcessStartInfo("/usr/bin/npm", [], "/tmp", new TestEnvironment(), stdin);

        Assert.Equal("/usr/bin/npm", startInfo.FileName);
        Assert.Empty(startInfo.ArgumentList);
    }

    [Fact]
    public void CreateNpmProcessStartInfo_WithEmptyArgs_OnWindows_ProducesValidStartInfo()
    {
        Assert.SkipUnless(RuntimeInformation.IsOSPlatform(OSPlatform.Windows), "Windows-only test.");

        using var stdin = File.OpenNullHandle();
        var startInfo = NpmRunner.CreateNpmProcessStartInfo(@"C:\Program Files\nodejs\npm.cmd", [], @"C:\temp", new TestEnvironment(), stdin);

        Assert.Equal(Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe", startInfo.FileName);
        Assert.Equal(@"C:\Program Files\nodejs\npm.cmd", startInfo.Environment["ASPIRE_COMMAND_SHIM_PATH"]);
        Assert.Equal("/D /V:OFF /S /C \"\"%ASPIRE_COMMAND_SHIM_PATH%\"\"", startInfo.Arguments);
        Assert.Equal(@"C:\temp", startInfo.WorkingDirectory);
    }

    [Fact]
    public async Task InstallGlobalAsync_UsesPublicRegistryForDependencies()
    {
        var tempDirectory = Directory.CreateTempSubdirectory("aspire-npm-%TEMP%! test-");

        try
        {
            WriteFakeNpm(tempDirectory);
            var argumentsPath = Path.Combine(tempDirectory.FullName, "arguments.txt");
            var existingPath = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            using var pathOverride = new EnvVarOverride("PATH", $"{tempDirectory.FullName}{Path.PathSeparator}{existingPath}");
            using var pathExtensionsOverride = OperatingSystem.IsWindows() ? new EnvVarOverride("PATHEXT", ".CMD") : null;
            using var argumentsPathOverride = new EnvVarOverride("NPM_ARGS_FILE", argumentsPath);
            using var profilingTelemetry = new ProfilingTelemetry(new ConfigurationBuilder().Build());
            var runner = new NpmRunner(CreateTestEnvironmentWithProcessPath(), new Aspire.Shared.TemporaryStorage(), CreateProcessExecutionFactory(), NullLogger<NpmRunner>.Instance, profilingTelemetry);
            var tarballPath = Path.Combine(tempDirectory.FullName, "playwright-%PATH%! cli.tgz");

            var result = await runner.InstallGlobalAsync(tarballPath, TestContext.Current.CancellationToken);

            Assert.True(result);
            Assert.Equal(
                [
                    "install",
                    "-g",
                    tarballPath,
                    "--ignore-scripts",
                    "--registry",
                    "https://registry.npmjs.org/"
                ],
                await File.ReadAllLinesAsync(argumentsPath, TestContext.Current.CancellationToken));
        }
        finally
        {
            tempDirectory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task GetLatestVersionAsync_UsesNpmGlobalModeFromNeutralDirectoryWithClosedStdin()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var tempDirectory = workspace.WorkspaceRoot;
        WriteFakeNpm(tempDirectory);
        var argumentsPath = Path.Combine(tempDirectory.FullName, "arguments.txt");
        var workingDirectoryPath = Path.Combine(tempDirectory.FullName, "working-directory.txt");
        var existingPath = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        using var pathOverride = new EnvVarOverride("PATH", $"{tempDirectory.FullName}{Path.PathSeparator}{existingPath}");
        using var pathExtensionsOverride = OperatingSystem.IsWindows() ? new EnvVarOverride("PATHEXT", ".CMD") : null;
        using var argumentsPathOverride = new EnvVarOverride("NPM_ARGS_FILE", argumentsPath);
        using var workingDirectoryPathOverride = new EnvVarOverride("NPM_CWD_FILE", workingDirectoryPath);
        using var readStdinOverride = new EnvVarOverride("NPM_READ_STDIN", "1");
        using var outputOverride = new EnvVarOverride("NPM_OUTPUT", "13.4.6");
        using var profilingTelemetry = new ProfilingTelemetry(new ConfigurationBuilder().Build());
        var runner = new NpmRunner(CreateTestEnvironmentWithProcessPath(), new Aspire.Shared.TemporaryStorage(), CreateGuardianProcessExecutionFactory(), NullLogger<NpmRunner>.Instance, profilingTelemetry);

        var result = await runner.GetLatestVersionAsync(
            "@microsoft/aspire-cli",
            TestContext.Current.CancellationToken);

        Assert.Equal("13.4.6", result.ToString());
        Assert.Equal(
            [
                "view",
                "@microsoft/aspire-cli@latest",
                "version",
                "--global",
                "--json=false",
                "--color=false",
                "--loglevel=error"
            ],
            await File.ReadAllLinesAsync(argumentsPath, TestContext.Current.CancellationToken));

        var workingDirectory = (await File.ReadAllTextAsync(
            workingDirectoryPath,
            TestContext.Current.CancellationToken)).Trim();
        Assert.StartsWith("npm-", new DirectoryInfo(workingDirectory).Name);
    }

    [Fact]
    public async Task GetLatestVersionAsync_ProcessFailureKeepsUnderlyingErrorOutOfDoctorMessage()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        WriteFakeNpm(workspace.WorkspaceRoot);
        var environment = new TestEnvironment(new Dictionary<string, string?>
        {
            ["PATH"] = workspace.Path,
            ["PATHEXT"] = ".CMD"
        });
        var processError = new IOException("Underlying process error.");
        var factory = new TestProcessExecutionFactory
        {
            CreateExecutionFromStartInfoCallback = (_, _) => throw processError
        };
        using var profilingTelemetry = new ProfilingTelemetry(new ConfigurationBuilder().Build());
        var runner = new NpmRunner(environment, new Aspire.Shared.TemporaryStorage(), factory, NullLogger<NpmRunner>.Instance, profilingTelemetry);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => runner.GetLatestVersionAsync("@microsoft/aspire-cli", TestContext.Current.CancellationToken));

        Assert.Equal("Could not run npm while resolving @microsoft/aspire-cli@latest.", error.Message);
        Assert.Same(processError, error.InnerException);
    }

    [Fact]
    public async Task GetLatestVersionAsync_TempDirectoryFailureKeepsUnderlyingErrorOutOfDoctorMessage()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        WriteFakeNpm(workspace.WorkspaceRoot);
        var environment = new TestEnvironment(new Dictionary<string, string?>
        {
            ["PATH"] = workspace.Path,
            ["PATHEXT"] = ".CMD"
        });
        var tempError = new UnauthorizedAccessException("Underlying temp directory error.");
        var factory = new TestProcessExecutionFactory
        {
            CreateExecutionFromStartInfoCallback = (_, _) => throw new InvalidOperationException("npm should not be started.")
        };
        using var profilingTelemetry = new ProfilingTelemetry(new ConfigurationBuilder().Build());
        var runner = new NpmRunner(environment, new ThrowingTemporaryStorage(tempError), factory, NullLogger<NpmRunner>.Instance, profilingTelemetry);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => runner.GetLatestVersionAsync("@microsoft/aspire-cli", TestContext.Current.CancellationToken));

        Assert.Equal("Could not run npm while resolving @microsoft/aspire-cli@latest.", error.Message);
        Assert.Same(tempError, error.InnerException);
    }

    [Fact]
    public async Task GetLatestVersionAsync_ReapsDescendantThatInheritsOutput()
    {
        await using var fakeNpm = FakeNpmScript.BuildExitThenHoldOutputOpen(outputHelper, "13.4.6");
        using var environmentScope = fakeNpm.UseEnvironment();
        using var profilingTelemetry = new ProfilingTelemetry(new ConfigurationBuilder().Build());
        var runner = new NpmRunner(CreateTestEnvironmentWithProcessPath(), new Aspire.Shared.TemporaryStorage(), CreateGuardianProcessExecutionFactory(), fakeNpm.Logger, profilingTelemetry);

        var version = await runner.GetLatestVersionAsync("@microsoft/aspire-cli", TestContext.Current.CancellationToken);

        Assert.Equal("13.4.6", version.ToString());
        await fakeNpm.WaitForHolderExitAsync(TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData(1024, true)]
    [InlineData(1025, false)]
    public async Task GetLatestVersionAsync_BoundsStdoutAndDrainsLargeStderr(int stdoutLength, bool fits)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        WriteFakeNpm(workspace.WorkspaceRoot);
        const string version = "13.4.6";
        var cancellationToken = TestContext.Current.CancellationToken;
        var stdoutFile = Path.Combine(workspace.Path, "stdout.txt");
        var stderrFile = Path.Combine(workspace.Path, "stderr.txt");
        await File.WriteAllTextAsync(stdoutFile, version.PadRight(stdoutLength), cancellationToken);
        await File.WriteAllTextAsync(stderrFile, new string('e', 64 * 1024), cancellationToken);
        using var argumentsFile = new EnvVarOverride("NPM_ARGS_FILE", Path.Combine(workspace.Path, "arguments.txt"));
        using var stdoutOverride = new EnvVarOverride("NPM_STDOUT_FILE", stdoutFile);
        using var stderrOverride = new EnvVarOverride("NPM_STDERR_FILE", stderrFile);
        var environment = new TestEnvironment(new Dictionary<string, string?>
        {
            ["PATH"] = workspace.Path,
            ["PATHEXT"] = ".CMD"
        });
        using var profilingTelemetry = new ProfilingTelemetry(new ConfigurationBuilder().Build());
        var runner = new NpmRunner(environment, new Aspire.Shared.TemporaryStorage(), CreateGuardianProcessExecutionFactory(), NullLogger<NpmRunner>.Instance, profilingTelemetry);

        var lookup = runner.GetLatestVersionAsync("@microsoft/aspire-cli", cancellationToken);

        if (fits)
        {
            Assert.Equal(version, (await lookup).ToString());
        }
        else
        {
            var exception = await Assert.ThrowsAsync<InvalidDataException>(() => lookup);
            Assert.Equal("npm returned incomplete or oversized output while resolving @microsoft/aspire-cli@latest (limit: 1024 characters).", exception.Message);
        }
    }

    [Theory]
    [InlineData(" 13.4.6\r\n", "13.4.6")]
    [InlineData("\n13.4.6-preview.1+build.2\n", "13.4.6-preview.1+build.2")]
    public void ParseLatestVersionOutput_ParsesSingleVersion(string output, string expectedVersion)
    {
        var lines = output.Split('\n').Where(static line => !string.IsNullOrWhiteSpace(line)).ToArray();
        var version = NpmRunner.ParseLatestVersionOutput(
            "@microsoft/aspire-cli@latest",
            lines[0],
            lines.Length);

        Assert.Equal(expectedVersion, version.ToString());
    }

    [Theory]
    [InlineData("", 0)]
    [InlineData("not-a-version '999.0.0' trailing-garbage", 1)]
    [InlineData("999.0.0\n999.1.0", 2)]
    [InlineData("'13.4.6'", 1)]
    [InlineData("13.4.6 trailing-garbage", 1)]
    public void ParseLatestVersionOutput_RejectsAmbiguousOutput(string output, int lineCount)
    {
        var lines = output.Split('\n').Where(static line => !string.IsNullOrWhiteSpace(line)).ToArray();
        var exception = Assert.Throws<InvalidDataException>(() =>
            NpmRunner.ParseLatestVersionOutput(
                "@microsoft/aspire-cli@latest",
                lines.FirstOrDefault(),
                lines.Length));

        Assert.Equal($"npm returned an invalid version while resolving @microsoft/aspire-cli@latest; expected one version line but received {lineCount}.", exception.Message);
    }
    [Fact]
    public void TryExtractLastVersion_SingleVersion_ReturnsTrimmedVersion()
    {
        var result = NpmRunner.TryExtractLastVersion("0.1.1\n", out var version);
        Assert.True(result);
        Assert.Equal("0.1.1", version);
    }

    [Fact]
    public void TryExtractLastVersion_MultipleVersions_ReturnsLastVersion()
    {
        var output = "@playwright/cli@0.1.1 '0.1.1'\n@playwright/cli@0.1.2 '0.1.2'\n@playwright/cli@0.1.3 '0.1.3'\n";
        var result = NpmRunner.TryExtractLastVersion(output, out var version);
        Assert.True(result);
        Assert.Equal("0.1.3", version);
    }

    [Fact]
    public void TryExtractLastVersion_MultipleVersions_WindowsLineEndings_ReturnsLastVersion()
    {
        var output = "@playwright/cli@0.1.1 '0.1.1'\r\n@playwright/cli@0.1.2 '0.1.2'\r\n@playwright/cli@0.1.3 '0.1.3'\r\n";
        var result = NpmRunner.TryExtractLastVersion(output, out var version);
        Assert.True(result);
        Assert.Equal("0.1.3", version);
    }

    [Fact]
    public void TryExtractLastVersion_EmptyString_ReturnsFalse()
    {
        var result = NpmRunner.TryExtractLastVersion("", out var version);
        Assert.False(result);
        Assert.Null(version);
    }

    [Fact]
    public void TryExtractLastVersion_WhitespaceOnly_ReturnsFalse()
    {
        var result = NpmRunner.TryExtractLastVersion("  \n  \n  ", out var version);
        Assert.False(result);
        Assert.Null(version);
    }

    [Fact]
    public void TryExtractLastVersion_SingleVersionNoNewline_ReturnsTrimmedVersion()
    {
        var result = NpmRunner.TryExtractLastVersion("1.2.3", out var version);
        Assert.True(result);
        Assert.Equal("1.2.3", version);
    }

    [Fact]
    public void TryExtractLastVersion_MultipleVersionsWithPrerelease_ReturnsLastVersion()
    {
        var output = "@scope/pkg@1.0.0-alpha '1.0.0-alpha'\n@scope/pkg@1.0.0 '1.0.0'\n";
        var result = NpmRunner.TryExtractLastVersion(output, out var version);
        Assert.True(result);
        Assert.Equal("1.0.0", version);
    }

    private static ProcessExecutionFactory CreateProcessExecutionFactory() =>
        new(new TestEnvironment(), new Aspire.Shared.TemporaryStorage(), NullLogger<ProcessExecutionFactory>.Instance);

    private static IProcessExecutionFactory CreateGuardianProcessExecutionFactory() =>
        TestProcessExecutionFactory.CreateForCliGuardian(new TestEnvironment(), NullLogger<ProcessExecutionFactory>.Instance);

    private static TestEnvironment CreateTestEnvironmentWithProcessPath() =>
        new(new Dictionary<string, string?>
        {
            ["PATH"] = Environment.GetEnvironmentVariable("PATH"),
            ["PATHEXT"] = Environment.GetEnvironmentVariable("PATHEXT")
        });

    private static void WriteFakeNpm(DirectoryInfo directory)
    {
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText(
                Path.Combine(directory.FullName, "npm.cmd"),
                """
                @echo off
                type nul > "%NPM_ARGS_FILE%"
                :loop
                if "%~1"=="" goto done
                >> "%NPM_ARGS_FILE%" echo %~1
                shift
                goto loop
                :done
                if defined NPM_READ_STDIN (
                  set /p "npm_input="
                  if not errorlevel 1 exit /b 2
                )
                if defined NPM_CWD_FILE cd > "%NPM_CWD_FILE%"
                if defined NPM_OUTPUT echo %NPM_OUTPUT%
                if defined NPM_STDOUT_FILE type "%NPM_STDOUT_FILE%"
                if defined NPM_STDERR_FILE type "%NPM_STDERR_FILE%" 1>&2
                exit /b 0
                """);
            return;
        }

        var npmPath = Path.Combine(directory.FullName, "npm");
        var script = """
            #!/bin/sh
            printf '%s\n' "$@" > "$NPM_ARGS_FILE"
            if [ -n "$NPM_READ_STDIN" ] && IFS= read -r npm_input; then
              exit 2
            fi
            if [ -n "$NPM_CWD_FILE" ]; then
              pwd > "$NPM_CWD_FILE"
            fi
            if [ -n "$NPM_OUTPUT" ]; then
              printf '%s\n' "$NPM_OUTPUT"
            fi
            if [ -n "$NPM_STDOUT_FILE" ]; then
              cat "$NPM_STDOUT_FILE"
            fi
            if [ -n "$NPM_STDERR_FILE" ]; then
              cat "$NPM_STDERR_FILE" >&2
            fi
            """;
        File.WriteAllText(npmPath, script.ReplaceLineEndings("\n"));
        File.SetUnixFileMode(
            npmPath,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
            UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
            UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
    }

    private sealed class ThrowingTemporaryStorage(Exception exception) : Aspire.Shared.ITemporaryStorage
    {
        public string GetTempPath() => throw exception;

        public string GetTempFileName() => throw exception;

        public DirectoryInfo CreateTempSubdirectory(string? prefix = null) => throw exception;
    }
}
