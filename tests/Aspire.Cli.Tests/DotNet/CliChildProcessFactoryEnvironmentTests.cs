// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using Aspire.Cli.Commands;
using Aspire.Cli.DotNet;
using Aspire.Cli.Tests.Acquisition;
using Aspire.Cli.Tests.TestServices;
using Aspire.Cli.Tests.Utils;
using Aspire.Hosting;
using Aspire.Shared;
using Aspire.TestUtilities;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Testing;

namespace Aspire.Cli.Tests.DotNet;

[Collection(EnvVarMutatingTestCollection.Name)]
public sealed class CliChildProcessFactoryEnvironmentTests(ITestOutputHelper outputHelper)
{
    private const string SelectionOrigin = "explicit-launch-configuration";
    private const string ControlEnvVarName = "ASPIRE_TEST_PROCESS_EXECUTION_FACTORY_CONTROL";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CreateExecution_LoggingSuppressionPreservesCallbacksWithoutRawTraceOutput(bool suppressLogging)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        const string diagnostic = "https://user:password@feed.example/index.json?sig=token";
        var script = ProcessTestHelpers.CreateScript(workspace.WorkspaceRoot, "diagnostics",
            $"printf '%s\\n' '{diagnostic}'\nprintf '%s\\n' '{diagnostic}' >&2",
            $"@echo off\r\necho {diagnostic}\r\n1>&2 echo {diagnostic}");
        var logger = new FakeLogger<CliChildProcessFactory>();
        Assert.True(logger.IsEnabled(LogLevel.Trace));
        var stdout = new List<string>();
        var stderr = new List<string>();
        var factory = new CliChildProcessFactory(new TestEnvironment(), new Aspire.Shared.TemporaryStorage(), logger);
        await using var execution = factory.Create(script, [], null, workspace.WorkspaceRoot, new ChildProcessOptions
        {
            Logger = suppressLogging ? NullLogger.Instance : null,
            StandardOutputCallback = stdout.Add,
            StandardErrorCallback = stderr.Add
        });

        Assert.True(await execution.StartAsync(TestContext.Current.CancellationToken));
        Assert.Equal(0, await execution.WaitForExitAsync(TestContext.Current.CancellationToken));
        Assert.Equal([diagnostic], stdout);
        Assert.Equal([diagnostic], stderr);
        var traceMessages = logger.Collector.GetSnapshot()
            .Where(record => record.Level == LogLevel.Trace && record.Message.Contains(diagnostic, StringComparison.Ordinal))
            .Select(record => record.Message);
        if (suppressLogging)
        {
            Assert.Empty(logger.Collector.GetSnapshot());
        }
        else
        {
            Assert.Equal(2, traceMessages.Count());
        }
    }

    [Fact]
    public async Task CreateExecution_FromStartInfo_PreservesRawArguments()
    {
        var output = new List<string>();
        var startInfo = new ProcessStartInfo("dotnet")
        {
            Arguments = "--version",
            WorkingDirectory = WorkingDirectory.FullName
        };
        await using var execution = CreateFactory().Create(startInfo, new ChildProcessOptions
        {
            StandardOutputCallback = output.Add
        });
        Assert.True(await execution.StartAsync(TestContext.Current.CancellationToken));
        Assert.Equal(0, await execution.WaitForExitAsync(TestContext.Current.CancellationToken));
        Assert.Matches(@"^\d+\.\d+\.\d+", Assert.Single(output));
    }

    [Fact]
    public void SetCommand_WindowsBatchShim_RepresentsEmptyArgumentsDirectly()
    {
        var startInfo = new ProcessStartInfo();

        ProcessStartInfoHelper.SetCommand(startInfo, @"C:\tools\npm.cmd", ["before", "", "after"], isWindows: true);

        Assert.Equal(
            "/D /V:OFF /S /C \"\"%ASPIRE_COMMAND_SHIM_PATH%\" \"%ASPIRE_COMMAND_SHIM_ARGUMENT_0%\" \"\" \"%ASPIRE_COMMAND_SHIM_ARGUMENT_2%\"\"",
            startInfo.Arguments);
        Assert.Empty(startInfo.ArgumentList);
    }

    [Fact]
    public void SetCommand_WindowsBatchShim_EncodesQuotesAndTrailingBackslashes()
    {
        var startInfo = new ProcessStartInfo();
        string[] arguments = ["a \"quoted\" value", "backslash\\\"quote", @"C:\tools\trailing\"];

        ProcessStartInfoHelper.SetCommand(startInfo, @"C:\tools\npm.cmd", arguments, isWindows: true);

        Assert.Equal(
            ["a \"\"quoted\"\" value", "backslash\\\\\"\"quote", @"C:\tools\trailing\\"],
            Enumerable.Range(0, arguments.Length).Select(index => startInfo.Environment[$"ASPIRE_COMMAND_SHIM_ARGUMENT_{index}"]));
    }

    [Fact]
    [RequiresTools(["node"])]
    public async Task CreateExecution_WindowsBatchShim_PreservesLiteralArgumentText()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows batch commands require cmd.exe.");
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var directory = workspace.WorkspaceRoot.CreateSubdirectory("literal %TEMP%! with spaces");
        await File.WriteAllTextAsync(Path.Combine(directory.FullName, "argv.cjs"),
            "for (const arg of process.argv.slice(2)) console.log(arg);");
        var shim = ProcessTestHelpers.CreateScript(directory, "npm", "exit 0",
            """
            @echo off
            node "%~dp0argv.cjs" %*
            """);
        string[] arguments =
        [
            "literal %PATH%! & value", "", "a^b|c",
            "a \"quoted\" value", "quoted \"& text\" remains literal",
            "backslash\\\"quote", @"C:\tools\trailing\"
        ];
        var startInfo = new ProcessStartInfo { WorkingDirectory = directory.FullName };
        ProcessStartInfoHelper.SetCommand(startInfo, shim, arguments, isWindows: true);
        var output = new List<string>();
        await using var execution = CreateFactory().Create(startInfo, new ChildProcessOptions
        {
            StandardOutputCallback = line =>
            {
                output.Add(line);
                outputHelper.WriteLine(line);
            },
            StandardErrorCallback = outputHelper.WriteLine
        });
        Assert.True(await execution.StartAsync(TestContext.Current.CancellationToken));
        Assert.Equal(0, await execution.WaitForExitAsync(TestContext.Current.CancellationToken));
        Assert.Equal(arguments, output);
    }

    [Fact]
    public async Task CreateExecution_LogsEnvironmentOverrideNamesWithoutValues()
    {
        const string secret = "launch-profile-secret-value";
        var logger = new FakeLogger<CliChildProcessFactory>();
        var factory = new CliChildProcessFactory(new TestEnvironment(), new Aspire.Shared.TemporaryStorage(), logger);

        await using var execution = factory.Create(
            "dotnet",
            ["build"],
            new Dictionary<string, string> { ["ASPIRE_TEST_SECRET"] = secret },
            WorkingDirectory,
            new ChildProcessOptions());

        var messages = logger.Collector.GetSnapshot().Select(record => record.Message).ToArray();
        Assert.Collection(messages,
            message => Assert.Equal($"Running dotnet in {WorkingDirectory} with args: build", message),
            message => Assert.Equal("dotnet env overrides: ASPIRE_TEST_SECRET", message));
    }

    [Fact]
    public void InvocationScopedEnvVarNames_ContainsExpectedVariables()
    {
        Assert.Equal(
            [KnownConfigNames.CliAppHostSelectionOrigin],
            CliChildProcessFactory.InvocationScopedEnvVarNames);
    }

    [Fact]
    public async Task CreateExecution_StripsAppHostSelectionOriginInheritedFromParentEnvironment()
    {
        using var selectionOrigin = new EnvVarOverride(KnownConfigNames.CliAppHostSelectionOrigin, SelectionOrigin);
        using var control = new EnvVarOverride(ControlEnvVarName, "inherited");

        await using var execution = CreateFactory().Create(
            "dotnet",
            ["build"],
            env: null,
            WorkingDirectory,
            new ChildProcessOptions());

        Assert.False(execution.EnvironmentVariables.ContainsKey(KnownConfigNames.CliAppHostSelectionOrigin));
        Assert.Equal("inherited", execution.EnvironmentVariables[ControlEnvVarName]);
    }

    [Fact]
    public async Task CreateExecution_FromStartInfoStripsAppHostSelectionOriginFromAppHostChild()
    {
        var startInfo = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = WorkingDirectory.FullName
        };
        startInfo.Environment[KnownConfigNames.CliAppHostSelectionOrigin] = SelectionOrigin;
        startInfo.Environment[ControlEnvVarName] = "inherited";

        await using var execution = CreateFactory().Create(startInfo, new ChildProcessOptions());

        Assert.False(execution.EnvironmentVariables.ContainsKey(KnownConfigNames.CliAppHostSelectionOrigin));
        Assert.Equal("inherited", execution.EnvironmentVariables[ControlEnvVarName]);
    }

    [Fact]
    public async Task CreateExecution_PreservesAppHostSelectionOriginForwardedToDetachedChildCli()
    {
        using var selectionOrigin = new EnvVarOverride(KnownConfigNames.CliAppHostSelectionOrigin, SelectionOrigin);

        await using var execution = CreateFactory().Create(
            "aspire",
            ["run"],
            AppHostLauncher.CreateDetachedChildEnvironment(activity: null, appHostSelectionOrigin: SelectionOrigin),
            WorkingDirectory,
            new ChildProcessOptions
            {
                Detached = true,
                IsolateConsole = true,
                EnvironmentVariableFilter = AppHostLauncher.IsExtensionEnvironmentVariable
            });

        Assert.Equal(SelectionOrigin, execution.EnvironmentVariables[KnownConfigNames.CliAppHostSelectionOrigin]);
        Assert.Equal("true", execution.EnvironmentVariables[KnownConfigNames.CliRunDetached]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CreateExecution_FiltersInheritedReaderSettingsAndPreservesExplicitSettings(bool lowerCase)
    {
        string[] inheritedNames =
        [
            "ASPIRE_DASHBOARD_FUTURE_SETTING",
            "ASPIRE_FUTURE_SETTING",
            "ASPIRE_HOME",
            "DASHBOARD__FUTURE__SETTING",
            "ASPIRE_RESOURCE_SERVICE_FUTURE_SETTING",
            "Logging__Console__FutureSetting",
            "Kestrel__Endpoints__Public__Url",
            "ASPNETCORE_Kestrel__Endpoints__Public__Url",
            "DOTNET_Kestrel__Endpoints__Public__Url",
            "ASPNETCORE_Dashboard__Api__AuthMode",
            "DOTNET_Dashboard__Data__PersistenceMode",
            "ASPNETCORE_ASPIRE_DASHBOARD_FUTURE_SETTING",
            "ASPNETCORE_Logging__LogLevel__Default",
            "ASPNETCORE_AllowedHosts",
            "ASPNETCORE_URLS",
            "DOTNET_URLS",
            "ASPNETCORE_HTTP_PORTS"
        ];
        var overrides = inheritedNames
            .Select(name => new EnvVarOverride(lowerCase ? name.ToLowerInvariant() : name, "inherited"))
            .ToArray();
        const string readerControlEnvVarName = "TEST_READER_PROCESS_ENVIRONMENT_CONTROL";
        using var control = new EnvVarOverride(readerControlEnvVarName, "preserved");
        var runtimeRootPath = Path.GetFullPath(Path.Combine(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", ".."));
        using var runtimeRoot = new EnvVarOverride("DOTNET_ROOT", runtimeRootPath);
        try
        {
            var explicitEnvironment = new Dictionary<string, string>
            {
                ["ASPIRE_DASHBOARD_DATA_DIRECTORY"] = "reader-data",
                [DashboardConfigNames.DashboardApiPrimaryApiKeyName.EnvVarName] = "reader-key",
                [DashboardConfigNames.DashboardFrontendBrowserTokenName.EnvVarName] = "reader-token",
                ["ASPIRE_CLI_BUNDLE_LEASE_DIRECTORY"] = "reader-lease",
                ["ASPNETCORE_URLS"] = "http://127.0.0.1:0"
            };
            await using var execution = CreateFactory().Create(
                new ProcessStartInfo("dotnet") { WorkingDirectory = WorkingDirectory.FullName },
                new ChildProcessOptions
                {
                    EnvironmentVariables = explicitEnvironment,
                    EnvironmentVariableFilter = DashboardHistoryReaderLauncher.IsReaderEnvironmentVariable
                });

            Assert.Equal(explicitEnvironment
                    .Select(e => new KeyValuePair<string, string?>(e.Key, e.Value))
                    .OrderBy(e => e.Key, StringComparer.Ordinal),
                execution.EnvironmentVariables
                    .Where(e => DashboardHistoryReaderLauncher.IsReaderEnvironmentVariable(e.Key))
                    .OrderBy(e => e.Key, StringComparer.Ordinal));
            Assert.Equal("preserved", execution.EnvironmentVariables[readerControlEnvVarName]);
            Assert.Equal(runtimeRootPath, execution.EnvironmentVariables["DOTNET_ROOT"]);
        }
        finally
        {
            foreach (var environmentOverride in overrides)
            {
                environmentOverride.Dispose();
            }
        }
    }

    private static DirectoryInfo WorkingDirectory => new(AppContext.BaseDirectory);

    private static CliChildProcessFactory CreateFactory()
        => new(new TestEnvironment(), new Aspire.Shared.TemporaryStorage(), NullLogger<CliChildProcessFactory>.Instance);
}
