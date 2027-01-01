// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.IO.Hashing;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Aspire.Cli.Backchannel;
using Aspire.Cli.Configuration;
using Aspire.Cli.Diagnostics;
using Aspire.Cli.DotNet;
using Aspire.Cli.Exceptions;
using Aspire.Cli.Interaction;
using Aspire.Cli.Npm;
using Aspire.Cli.Packaging;
using Aspire.Cli.Processes;
using Aspire.Cli.Projects;
using Aspire.Cli.Resources;
using Aspire.Cli.Telemetry;
using Aspire.Cli.Tests.Acquisition;
using Aspire.Cli.Tests.TestServices;
using Aspire.Cli.Tests.Utils;
using Aspire.Cli.Utils;
using Aspire.Hosting;
using Aspire.Hosting.Backchannel;
using Aspire.Hosting.Utils;
using Aspire.Shared;
using Aspire.TypeSystem;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Semver;
using Spectre.Console;

namespace Aspire.Cli.Tests.Projects;

[Collection(EnvVarMutatingTestCollection.Name)]
public class GuestAppHostProjectTests : IDisposable
{
    private readonly TemporaryWorkspace _workspace;
    private readonly IConfiguration _configuration;
    private readonly ProfilingTelemetry _profilingTelemetry;
    private readonly ILoggerFactory _loggerFactory;
    private readonly List<FileLoggerProvider> _fileLoggerProviders = [];

    public GuestAppHostProjectTests(ITestOutputHelper outputHelper)
    {
        _workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        _configuration = new ConfigurationBuilder().Build();
        _profilingTelemetry = new ProfilingTelemetry(_configuration);
        _loggerFactory = LoggerFactory.Create(builder => builder.SetMinimumLevel(LogLevel.Trace).AddXunit(outputHelper));
    }

    public void Dispose()
    {
        foreach (var provider in _fileLoggerProviders)
        {
            provider.Dispose();
        }
        _profilingTelemetry.Dispose();
        _workspace.Dispose();
        _loggerFactory.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task BuildAndGenerateSdkAsync_V2BootstrapWithoutProvidersDoesNotStartWorkloads()
    {
        var root = _workspace.WorkspaceRoot;
        var executable = Path.Combine(root.FullName, "server");
        await File.WriteAllTextAsync(executable, "");
        new AspireConfigFile
        {
            Features = new() { [KnownFeatures.AppHostServerV2] = true }
        }.Save(root.FullName);
        var sessionFactory = new FakeAppHostServerSessionFactory();
        var project = CreateGuestAppHostProject(
            appHostServerProjectFactory: new TestAppHostServerProjectFactory
            {
                CreateAsyncCallback = (path, _) => Task.FromResult<IAppHostServerProject>(
                    new NativeAppHostServerProject(path, executable, new TestChildProcessFactory(), new Aspire.Shared.TemporaryStorage(), NullLogger.Instance))
            },
            serverSessionFactory: sessionFactory);

        Assert.True(await project.BuildAndGenerateSdkAsync(root, updateDependencies: false, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Collection(sessionFactory.CreatedSessionEnvironments,
            environment => Assert.Equal("true", environment![KnownConfigNames.IntegrationHostBootstrap]));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("false")]
    public async Task NpmIntegrationHosts_DisabledFeatureRejectsBeforeSdkPreparation(string? enabled)
    {
        var root = _workspace.WorkspaceRoot;
        await File.WriteAllTextAsync(Path.Combine(root.FullName, "apphost.mts"), "// test apphost");
        new AspireConfigFile
        {
            Packages = new Dictionary<string, PackageEntry>
            {
                ["@test/integration"] = PackageEntry.Npm("integration/host.mts")
            }
        }.Save(root.FullName);
        var project = CreateGuestAppHostProject(
            configuration: new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["features:experimentalHostingIntegrations"] = enabled
            }).Build(),
            appHostServerProjectFactory: new TestAppHostServerProjectFactory
            {
                CreateAsyncCallback = (_, _) => throw new InvalidOperationException("SDK preparation must not start.")
            });

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            project.BuildAndGenerateSdkAsync(root, updateDependencies: false, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorStrings.HostingIntegrationsFeatureNotEnabled, "aspire config set features.experimentalHostingIntegrations true"), exception.Message);
    }

    [Fact]
    public async Task NpmIntegrationHosts_ProjectOptInWorksOutsideCliConfigurationScope()
    {
        var root = _workspace.WorkspaceRoot;
        await File.WriteAllTextAsync(Path.Combine(root.FullName, "apphost.mts"), "// test apphost");
        new AspireConfigFile
        {
            Features = new Dictionary<string, bool>
            {
                [KnownFeatures.ExperimentalHostingIntegrations] = true
            },
            Packages = new Dictionary<string, PackageEntry>
            {
                ["@test/integration"] = PackageEntry.Npm("integration/host.mts")
            }
        }.Save(root.FullName);
        var project = CreateGuestAppHostProject(
            appHostServerProjectFactory: new TestAppHostServerProjectFactory
            {
                CreateAsyncCallback = (_, _) => throw new InvalidOperationException("Project opt-in accepted.")
            });

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            project.BuildAndGenerateSdkAsync(root, updateDependencies: false, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal("Project opt-in accepted.", exception.Message);
    }

    [Theory]
    [InlineData("restore", 0, 0)]
    [InlineData("restore", 4, 0)]
    [InlineData("restore", 0, 3)]
    [InlineData("run", 0, 0)]
    [InlineData("run", 4, 0)]
    [InlineData("run", 0, 3)]
    [InlineData("publish", 0, 0)]
    [InlineData("publish", 4, 0)]
    [InlineData("publish", 0, 3)]
    [InlineData("run-no-restore", 0, 0)]
    public async Task NpmIntegrationHosts_GenerateCoreSdkBeforeLifecycleScriptsAndFinalServer(string operation, int hostInstallExitCode, int guestInstallExitCode)
    {
        var root = _workspace.WorkspaceRoot;
        var appDirectory = root.CreateSubdirectory("app");
        var integrationDirectory = root.CreateSubdirectory("integration");
        var binDirectory = root.CreateSubdirectory("tools");
        var appHostFile = new FileInfo(Path.Combine(appDirectory.FullName, "apphost.mts"));
        await File.WriteAllTextAsync(appHostFile.FullName, "// test apphost");
        new AspireConfigFile
        {
            Packages = new Dictionary<string, PackageEntry>
            {
                ["@test/integration"] = PackageEntry.Npm("integration/host.mts")
            }
        }.Save(root.FullName);

        ProcessTestHelpers.CreateScript(
            binDirectory, "npm",
            $$"""
            test -f ../app/.aspire/modules/aspire.mts || exit 91
            printf installed > installed.txt
            exit {{hostInstallExitCode}}
            """,
            $$"""
            @echo off
            if not exist ..\app\.aspire\modules\aspire.mts exit /b 91
            > installed.txt echo installed
            exit /b {{hostInstallExitCode}}
            """);
        var guestInstaller = ProcessTestHelpers.CreateScript(
            binDirectory, "guest-install",
            $$"""
            test -f .aspire/modules/aspire.mts || exit 91
            printf installed > app-installed.txt
            exit {{guestInstallExitCode}}
            """,
            $$"""
            @echo off
            if not exist .aspire\modules\aspire.mts exit /b 91
            > app-installed.txt echo installed
            exit /b {{guestInstallExitCode}}
            """);
        using var pathOverride = new EnvVarOverride("PATH", binDirectory.FullName + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH"));
        using var pathExtensionsOverride = OperatingSystem.IsWindows() ? new EnvVarOverride("PATHEXT", ".CMD;.EXE;.BAT") : null;

        var sessionCount = 0;
        var generationCount = 0;
        var hostRestoredBeforeBootstrap = true;
        var bootstrapCompletedBeforeFinalServer = false;
        FakeAppHostServerSession? bootstrapSession = null;
        var rpcClient = new FakeAppHostRpcClient
        {
            RuntimeSpec = new RuntimeSpec
            {
                Language = "test/runtime",
                DisplayName = "Test",
                CodeGenLanguage = "TypeScript",
                DetectionPatterns = ["apphost.mts"],
                Execute = new CommandSpec { Command = guestInstaller, Args = [] },
                InstallDependencies = new CommandSpec { Command = guestInstaller, Args = [] }
            },
            GenerateCodeAsyncCallback = (_, _) =>
            {
                generationCount++;
                return Task.FromResult(new Dictionary<string, string> { ["aspire.mts"] = generationCount == 1 ? "core" : "combined" });
            }
        };
        var sessionFactory = new FakeAppHostServerSessionFactory
        {
            CreateCallback = () =>
            {
                sessionCount++;
                if (sessionCount == 1)
                {
                    bootstrapSession = new FakeAppHostServerSession(rpcClient)
                    {
                        StartAsyncCallback = () =>
                        {
                            hostRestoredBeforeBootstrap = File.Exists(Path.Combine(integrationDirectory.FullName, "installed.txt"));
                            return Task.CompletedTask;
                        }
                    };
                    return bootstrapSession;
                }

                bootstrapCompletedBeforeFinalServer = bootstrapSession?.HasServerExited == true
                    && File.Exists(Path.Combine(appDirectory.FullName, "app-installed.txt"))
                    && File.Exists(Path.Combine(integrationDirectory.FullName, "installed.txt"));
                return operation == "restore"
                    ? new FakeAppHostServerSession(rpcClient)
                    : new FakeAppHostServerSession
                    {
                        GetRpcClientAsyncCallback = _ => Task.FromException<IAppHostRpcClient>(
                            new InvalidOperationException("Stop after the final server starts."))
                    };
            }
        };
        var projectFactory = new TestAppHostServerProjectFactory
        {
            CreateAsyncCallback = (path, _) => Task.FromResult<IAppHostServerProject>(new FakeSucceedingAppHostServerProject(path))
        };
        var project = CreateGuestAppHostProject(
            appHostServerProjectFactory: projectFactory,
            serverSessionFactory: sessionFactory,
            configuration: new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["features:experimentalHostingIntegrations"] = "true"
            }).Build(),
            languageId: "test/runtime");
        var cancellationToken = TestContext.Current.CancellationToken;
        var buildCompletion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var backchannelCompletion = new TaskCompletionSource<IAppHostCliBackchannel>(TaskCreationOptions.RunContinuationsAsynchronously);
        int result;
        if (operation == "restore")
        {
            result = await project.BuildAndGenerateSdkAsync(appDirectory, updateDependencies: false, cancellationToken: cancellationToken).DefaultTimeout() ? 0 : 1;
        }
        else if (operation is "run" or "run-no-restore")
        {
            result = await project.RunAsync(new AppHostProjectContext
            {
                AppHostFile = appHostFile,
                WorkingDirectory = appDirectory,
                EnvironmentVariables = new Dictionary<string, string>(),
                NoRestore = operation == "run-no-restore",
                BuildCompletionSource = buildCompletion
            }, cancellationToken).DefaultTimeout();
            Assert.False(await buildCompletion.Task.DefaultTimeout());
        }
        else
        {
            result = await project.PublishAsync(new PublishContext
            {
                AppHostFile = appHostFile,
                WorkingDirectory = appDirectory,
                BackchannelCompletionSource = backchannelCompletion
            }, cancellationToken).DefaultTimeout();
            Assert.True(backchannelCompletion.Task.IsFaulted);
        }

        var shouldInstall = operation != "run-no-restore";
        var installsSucceeded = shouldInstall && hostInstallExitCode == 0 && guestInstallExitCode == 0;
        Assert.Equal(installsSucceeded || operation == "run-no-restore" ? 2 : 1, sessionCount);
        Assert.False(hostRestoredBeforeBootstrap);
        Assert.Equal(shouldInstall && guestInstallExitCode == 0, File.Exists(Path.Combine(integrationDirectory.FullName, "installed.txt")));
        Assert.Equal(shouldInstall, File.Exists(Path.Combine(appDirectory.FullName, "app-installed.txt")));
        Assert.Equal(installsSucceeded, bootstrapCompletedBeforeFinalServer);
        var environments = sessionFactory.CreatedSessionEnvironments.ToArray();
        Assert.Equal(sessionCount, environments.Length);
        if (environments.Length > 0)
        {
            Assert.Equal("true", environments[0]![KnownConfigNames.IntegrationHostBootstrap]);
        }
        if (environments.Length > 1)
        {
            Assert.False(environments[1]?.ContainsKey(KnownConfigNames.IntegrationHostBootstrap) ?? false);
        }

        if (operation == "restore" && installsSucceeded)
        {
            Assert.Equal(0, result);
            Assert.Equal(2, generationCount);
            Assert.Equal("combined", await File.ReadAllTextAsync(Path.Combine(appDirectory.FullName, ".aspire", "modules", "aspire.mts")));
        }
        else
        {
            Assert.NotEqual(0, result);
        }
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(3, false)]
    public async Task InstallIntegrationHostPackageAsync_ReportsExitCodeAndClosesInput(int exitCode, bool expectedSuccess)
    {
        var directory = _workspace.WorkspaceRoot.CreateSubdirectory("integration with spaces");
        var npmPath = ProcessTestHelpers.CreateScript(
            directory,
            "npm",
            $$"""
            printf '%s\n' "$@" > arguments.txt
            read line
            printf 'final stdout\n'
            printf 'final stderr\n' >&2
            exit {{exitCode}}
            """,
            $$"""
            @echo off
            > arguments.txt echo %~1
            set /p input=
            echo final stdout
            echo final stderr >&2
            exit /b {{exitCode}}
            """);

        var result = await CreateGuestAppHostProject().InstallIntegrationHostPackageAsync(
            "@test/integration", npmPath, directory.FullName, TestContext.Current.CancellationToken).DefaultTimeout();

        Assert.Equal(expectedSuccess, result);
        Assert.Equal(["install"], await File.ReadAllLinesAsync(Path.Combine(directory.FullName, "arguments.txt")));
    }

    [Fact]
    public async Task InstallIntegrationHostPackageAsync_CancellationStopsProcessTree()
    {
        var directory = _workspace.WorkspaceRoot.CreateSubdirectory("integration with spaces");
        var npmPath = ProcessTestHelpers.CreateScript(
            directory,
            "npm",
            """
            sleep 300 &
            echo $! > child.pid
            echo $$ > parent.pid
            wait
            """,
            """
            @echo off
            powershell.exe -NoLogo -NoProfile -NonInteractive -Command "$child = Start-Process -FilePath powershell.exe -NoNewWindow -ArgumentList '-NoProfile','-NonInteractive','-Command','Start-Sleep -Seconds 300' -PassThru; Set-Content child.pid $child.Id; Set-Content parent.pid $PID; Wait-Process -Id $child.Id"
            """);
        using var installCts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var installTask = CreateGuestAppHostProject().InstallIntegrationHostPackageAsync(
            "@test/integration", npmPath, directory.FullName, installCts.Token);
        int? parentPid = null;
        int? childPid = null;
        try
        {
            using var readinessCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            parentPid = await ProcessTestHelpers.WaitForProcessIdAsync(Path.Combine(directory.FullName, "parent.pid"), readinessCts.Token);
            childPid = await ProcessTestHelpers.WaitForProcessIdAsync(Path.Combine(directory.FullName, "child.pid"), readinessCts.Token);

            installCts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => installTask).DefaultTimeout();
            Assert.True(ProcessTestHelpers.WaitForProcessExit(parentPid.Value, TimeSpan.FromSeconds(5)));
            Assert.True(ProcessTestHelpers.WaitForProcessExit(childPid.Value, TimeSpan.FromSeconds(5)));
        }
        finally
        {
            installCts.Cancel();
            if (childPid is { } child)
            {
                ProcessTestHelpers.TryKillProcess(child);
            }
            if (parentPid is { } parent)
            {
                ProcessTestHelpers.TryKillProcess(parent);
            }
        }
    }

    [Fact]
    public async Task PruneObsoleteGeneratedFilesAsync_RemovesFilesTheGeneratorNoLongerProduces()
    {
        var outputPath = Path.Combine(_workspace.WorkspaceRoot.FullName, ".aspire", "modules");
        Directory.CreateDirectory(Path.Combine(outputPath, "aspire"));
        var kept = Path.Combine(outputPath, "aspire", "Kept.java");
        var obsolete = Path.Combine(outputPath, "aspire", "RemovedResource.java");
        await File.WriteAllTextAsync(kept, "class Kept { }");
        await File.WriteAllTextAsync(obsolete, "class RemovedResource { }");

        // The first generation records what it wrote.
        await GuestAppHostProject.PruneObsoleteGeneratedFilesAsync(
            outputPath,
            [Path.Combine("aspire", "Kept.java"), Path.Combine("aspire", "RemovedResource.java")],
            CancellationToken.None);

        // Dropping the package that produced RemovedResource.java means the generator stops emitting it.
        // javac compiles everything under the source root, so leaving it behind fails the build with a
        // reference to a type that no longer exists.
        await GuestAppHostProject.PruneObsoleteGeneratedFilesAsync(
            outputPath,
            [Path.Combine("aspire", "Kept.java")],
            CancellationToken.None);

        Assert.True(File.Exists(kept));
        Assert.False(File.Exists(obsolete));
    }

    [Fact]
    public async Task PruneObsoleteGeneratedFilesAsync_LeavesFilesTheGeneratorNeverWrote()
    {
        var outputPath = Path.Combine(_workspace.WorkspaceRoot.FullName, ".aspire", "modules");
        Directory.CreateDirectory(outputPath);
        var handWritten = Path.Combine(outputPath, "HandWritten.java");
        await File.WriteAllTextAsync(handWritten, "class HandWritten { }");

        // Only files a previous generation recorded are eligible, so nothing Aspire did not write is
        // ever deleted - including on the very first run, where there is no manifest at all.
        await GuestAppHostProject.PruneObsoleteGeneratedFilesAsync(outputPath, ["Generated.java"], CancellationToken.None);
        await GuestAppHostProject.PruneObsoleteGeneratedFilesAsync(outputPath, ["Generated.java"], CancellationToken.None);

        Assert.True(File.Exists(handWritten));
    }

    [Fact]
    public async Task WriteGeneratedFileAsync_WhenContentIsUnchanged_LeavesTimestampAlone()
    {
        var filePath = Path.Combine(_workspace.WorkspaceRoot.FullName, "Generated.java");
        await File.WriteAllTextAsync(filePath, "class Generated { }");
        var originalWriteTime = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(filePath, originalWriteTime);

        var written = await GuestAppHostProject.WriteGeneratedFileAsync(filePath, "class Generated { }", preserveUnchangedFiles: true, CancellationToken.None);

        Assert.False(written);
        // The timestamp is the contract: every downstream incremental build decides what to recompile
        // from it, so regenerating identical content must not look like a change.
        Assert.Equal(originalWriteTime, File.GetLastWriteTimeUtc(filePath));
    }

    [Fact]
    public async Task WriteGeneratedFileAsync_WhenContentDiffers_WritesFile()
    {
        var filePath = Path.Combine(_workspace.WorkspaceRoot.FullName, "Generated.java");
        await File.WriteAllTextAsync(filePath, "class Generated { }");
        File.SetLastWriteTimeUtc(filePath, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        var written = await GuestAppHostProject.WriteGeneratedFileAsync(filePath, "class Generated { int x; }", preserveUnchangedFiles: true, CancellationToken.None);

        Assert.True(written);
        Assert.Equal("class Generated { int x; }", await File.ReadAllTextAsync(filePath));
        Assert.True(File.GetLastWriteTimeUtc(filePath) > new DateTime(2020, 1, 2, 0, 0, 0, DateTimeKind.Utc));
    }

    [Fact]
    public async Task WriteGeneratedFileAsync_WhenFileIsMissing_WritesFile()
    {
        var filePath = Path.Combine(_workspace.WorkspaceRoot.FullName, "New.java");

        var written = await GuestAppHostProject.WriteGeneratedFileAsync(filePath, "class New { }", preserveUnchangedFiles: true, CancellationToken.None);

        Assert.True(written);
        Assert.Equal("class New { }", await File.ReadAllTextAsync(filePath));
    }

    [Fact]
    public async Task WriteGeneratedFileAsync_WhenNotPreservingUnchangedFiles_RewritesIdenticalContent()
    {
        var filePath = Path.Combine(_workspace.WorkspaceRoot.FullName, "aspire_app.py");
        await File.WriteAllTextAsync(filePath, "def add_redis(): ...");
        var originalWriteTime = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(filePath, originalWriteTime);

        var written = await GuestAppHostProject.WriteGeneratedFileAsync(filePath, "def add_redis(): ...", preserveUnchangedFiles: false, CancellationToken.None);

        // Languages that install the generated sources into an environment (uv/pip for Python)
        // rebuild off the source timestamp, so an unchanged file must still be rewritten or the
        // stale install is silently reused.
        Assert.True(written);
        Assert.True(File.GetLastWriteTimeUtc(filePath) > originalWriteTime);
    }

    [Fact]
    public void JavaIsTheOnlyLanguageThatPreservesUnchangedGeneratedFiles()
    {
        var languages = DefaultLanguageDiscovery.AllLanguages;

        Assert.Equal(
            ["Java"],
            languages.Where(language => language.PreserveUnchangedGeneratedFiles).Select(language => language.CodeGenerator));
    }

    [Fact]
    public void AspireJsonConfiguration_LoadOrCreate_SetsDefaultSdkVersion()
    {
        // Arrange
        var directory = _workspace.WorkspaceRoot.FullName;

        // Act
        var config = AspireJsonConfiguration.LoadOrCreate(directory, "13.1.0");

        // Assert
        Assert.Equal("13.1.0", config.SdkVersion);
    }

    [Fact]
    public void AspireJsonConfiguration_LoadOrCreate_PreservesExistingSdkVersion()
    {
        // Arrange - create settings.json with existing SDK version
        var settingsDir = _workspace.CreateDirectory(".aspire");
        var settingsPath = Path.Combine(settingsDir.FullName, "settings.json");
        File.WriteAllText(settingsPath, """
            {
                "sdkVersion": "12.0.0",
                "language": "typescript"
            }
            """);

        // Act
        var config = AspireJsonConfiguration.LoadOrCreate(_workspace.WorkspaceRoot.FullName, "13.1.0");

        // Assert - should preserve existing version, not override with default
        Assert.Equal("12.0.0", config.SdkVersion);
    }

    [Fact]
    public void AspireJsonConfiguration_Save_UpdatesSdkVersion()
    {
        // Arrange - create initial settings.json
        var settingsDir = _workspace.CreateDirectory(".aspire");
        var settingsPath = Path.Combine(settingsDir.FullName, "settings.json");
        File.WriteAllText(settingsPath, """
            {
                "sdkVersion": "12.0.0",
                "language": "typescript",
                "packages": {
                    "Aspire.Hosting.Redis": "12.0.0"
                }
            }
            """);

        // Act - load, update SDK version, and save
        var config = AspireJsonConfiguration.Load(_workspace.WorkspaceRoot.FullName);
        Assert.NotNull(config);
        config.SdkVersion = "13.1.0";
        config.Save(_workspace.WorkspaceRoot.FullName);

        // Assert - reload and verify
        var reloaded = AspireJsonConfiguration.Load(_workspace.WorkspaceRoot.FullName);
        Assert.NotNull(reloaded);
        Assert.Equal("13.1.0", reloaded.SdkVersion);
        Assert.Equal("typescript", reloaded.Language);
        Assert.NotNull(reloaded.Packages);
        Assert.Equal("12.0.0", reloaded.Packages["Aspire.Hosting.Redis"]);
    }

    [Fact]
    public void AspireJsonConfiguration_AddOrUpdatePackage_AddsNewPackage()
    {
        // Arrange
        var config = new AspireJsonConfiguration
        {
            SdkVersion = "13.1.0",
            Language = "typescript"
        };

        // Act
        config.AddOrUpdatePackage("Aspire.Hosting.Redis", "13.1.0");

        // Assert
        Assert.NotNull(config.Packages);
        Assert.Single(config.Packages);
        Assert.Equal("13.1.0", config.Packages["Aspire.Hosting.Redis"]);
    }

    [Fact]
    public void AspireJsonConfiguration_AddOrUpdatePackage_UpdatesExistingPackage()
    {
        // Arrange
        var config = new AspireJsonConfiguration
        {
            SdkVersion = "13.1.0",
            Language = "typescript",
            Packages = new Dictionary<string, string>
            {
                ["Aspire.Hosting.Redis"] = "12.0.0"
            }
        };

        // Act
        config.AddOrUpdatePackage("Aspire.Hosting.Redis", "13.1.0");

        // Assert
        Assert.NotNull(config.Packages);
        Assert.Single(config.Packages);
        Assert.Equal("13.1.0", config.Packages["Aspire.Hosting.Redis"]);
    }

    [Fact]
    public void AspireJsonConfiguration_GetIntegrationReferences_IncludesBasePackages()
    {
        // Arrange
        var config = new AspireJsonConfiguration
        {
            SdkVersion = "13.1.0",
            Language = "typescript",
            Packages = new Dictionary<string, string>
            {
                ["Aspire.Hosting.Redis"] = "13.1.0"
            }
        };

        // Act
        var refs = config.GetIntegrationReferences("13.1.0", "/tmp").ToList();

        // Assert - should include base package (Aspire.Hosting) plus explicit packages
        Assert.Contains(refs, r => r.Name == "Aspire.Hosting" && r.Version == "13.1.0" && r.Source != IntegrationSource.Project);
        Assert.Contains(refs, r => r.Name == "Aspire.Hosting.Redis" && r.Version == "13.1.0" && r.Source != IntegrationSource.Project);
        Assert.Equal(2, refs.Count);
    }

    [Fact]
    public void AspireJsonConfiguration_GetIntegrationReferences_WithNoExplicitPackages_ReturnsBasePackagesOnly()
    {
        // Arrange
        var config = new AspireJsonConfiguration
        {
            SdkVersion = "13.1.0",
            Language = "typescript"
        };

        // Act
        var refs = config.GetIntegrationReferences("13.1.0", "/tmp").ToList();

        // Assert - should include base package only (Aspire.Hosting)
        Assert.Single(refs);
        Assert.Contains(refs, r => r.Name == "Aspire.Hosting" && r.Version == "13.1.0");
    }

    [Fact]
    public void AspireJsonConfiguration_GetIntegrationReferences_WithEmptyVersion_UsesFallbackVersion()
    {
        // Arrange
        var config = new AspireJsonConfiguration
        {
            Language = "typescript",
            Packages = new Dictionary<string, string>
            {
                ["Aspire.Hosting.Redis"] = string.Empty
            }
        };

        // Act
        var refs = config.GetIntegrationReferences("13.1.0", "/tmp").ToList();

        // Assert
        Assert.Contains(refs, r => r.Name == "Aspire.Hosting" && r.Version == "13.1.0");
        Assert.Contains(refs, r => r.Name == "Aspire.Hosting.Redis" && r.Version == "13.1.0");
    }

    [Fact]
    public void AspireJsonConfiguration_GetIntegrationReferences_WithConfiguredSdkVersion_ReturnsConfiguredVersions()
    {
        // Arrange
        var config = new AspireJsonConfiguration
        {
            SdkVersion = "13.1.0",
            Language = "typescript",
            Channel = "daily",
            Packages = new Dictionary<string, string>
            {
                ["Aspire.Hosting.Redis"] = "13.1.0"
            }
        };

        // Act
        var refs = config.GetIntegrationReferences("13.1.0", "/tmp").ToList();

        // Assert
        Assert.Contains(refs, r => r.Name == "Aspire.Hosting" && r.Version == "13.1.0");
        Assert.Contains(refs, r => r.Name == "Aspire.Hosting.Redis" && r.Version == "13.1.0");
    }

    [Fact]
    public void AspireJsonConfiguration_GetIntegrationReferences_WithProjectReference_ReturnsProjectRef()
    {
        // Arrange
        var config = new AspireJsonConfiguration
        {
            SdkVersion = "13.1.0",
            Language = "typescript",
            Packages = new Dictionary<string, string>
            {
                ["Aspire.Hosting.Redis"] = "13.1.0",
                ["Aspire.Hosting.MyCustom"] = "../src/Aspire.Hosting.MyCustom/Aspire.Hosting.MyCustom.csproj"
            }
        };

        // Act
        var refs = config.GetIntegrationReferences("13.1.0", "/home/user/app").ToList();

        // Assert
        Assert.Contains(refs, r => r.Name == "Aspire.Hosting" && r.Source == IntegrationSource.Nuget);
        Assert.Contains(refs, r => r.Name == "Aspire.Hosting.Redis" && r.Source == IntegrationSource.Nuget);
        var projectRef = Assert.Single(refs, r => r.Source == IntegrationSource.Project);
        Assert.Equal("Aspire.Hosting.MyCustom", projectRef.Name);
        Assert.Null(projectRef.Version);
        Assert.NotNull(projectRef.Path);
        Assert.EndsWith(".csproj", projectRef.Path);
    }

    [Fact]
    public void AspireJsonConfiguration_Save_PreservesExtensionData()
    {
        // Arrange - create settings.json with extra properties
        var settingsDir = _workspace.CreateDirectory(".aspire");
        var settingsPath = Path.Combine(settingsDir.FullName, "settings.json");
        File.WriteAllText(settingsPath, """
            {
                "sdkVersion": "13.1.0",
                "language": "typescript",
                "features": {
                    "experimental": true
                },
                "customProperty": "customValue"
            }
            """);

        // Act - load, modify, and save
        var config = AspireJsonConfiguration.Load(_workspace.WorkspaceRoot.FullName);
        Assert.NotNull(config);
        config.SdkVersion = "13.2.0";
        config.Save(_workspace.WorkspaceRoot.FullName);

        // Assert - reload and verify extension data is preserved
        var json = File.ReadAllText(settingsPath);
        Assert.Contains("features", json);
        Assert.Contains("experimental", json);
        Assert.Contains("customProperty", json);
        Assert.Contains("customValue", json);
    }

    [Fact]
    public async Task AspireJsonConfiguration_MatchesSnapshot()
    {
        // Arrange - create a full settings.json
        var config = new AspireJsonConfiguration
        {
            Schema = "https://json.schemastore.org/aspire-settings.json",
            AppHostPath = "apphost.ts",
            Language = "typescript",
            SdkVersion = "13.1.0",
            Packages = new Dictionary<string, string>
            {
                ["Aspire.Hosting.Redis"] = "13.1.0",
                ["Aspire.Hosting.PostgreSQL"] = "13.1.0"
            }
        };

        // Act
        config.Save(_workspace.WorkspaceRoot.FullName);

        // Assert
        var settingsPath = AspireJsonConfiguration.GetFilePath(_workspace.WorkspaceRoot.FullName);
        var content = await File.ReadAllTextAsync(settingsPath);

        await Verify(content, extension: "json")
            .UseFileName("AspireJsonConfiguration_SettingsJson");
    }

    [Fact]
    public void GetServerEnvironmentVariables_ParsesLaunchSettingsWithComments()
    {
        var project = CreateGuestAppHostProject();

        var propertiesDir = _workspace.CreateDirectory("Properties");
        var launchSettingsPath = Path.Combine(propertiesDir.FullName, "launchSettings.json");
        File.WriteAllText(launchSettingsPath, """
            {
              "profiles": {
                "https": {
                  "commandName": "Project",
                  "applicationUrl": "https://localhost:16319;http://localhost:16320",
                  "environmentVariables": {
                    "ASPNETCORE_ENVIRONMENT": "Development",
                    "ASPIRE_DASHBOARD_OTLP_ENDPOINT_URL": "https://localhost:17269",
                    // This is a commented-out environment variable
                    //"ASPIRE_DASHBOARD_OTLP_HTTP_ENDPOINT_URL": "https://localhost:17269",
                    "ASPIRE_RESOURCE_SERVICE_ENDPOINT_URL": "https://localhost:17269"
                  }
                }
              }
            }
            """);

        var envVars = project.GetServerEnvironmentVariables(_workspace.WorkspaceRoot);

        Assert.Equal("https://localhost:16319;http://localhost:16320", envVars[KnownAspNetCoreConfigNames.Urls]);
        Assert.Equal("Development", envVars[KnownAspNetCoreConfigNames.Environment]);
        Assert.Equal("https://localhost:17269", envVars["ASPIRE_DASHBOARD_OTLP_ENDPOINT_URL"]);
        Assert.Equal("https://localhost:17269", envVars["ASPIRE_RESOURCE_SERVICE_ENDPOINT_URL"]);
        Assert.False(envVars.ContainsKey("ASPIRE_DASHBOARD_OTLP_HTTP_ENDPOINT_URL"));
    }

    [Theory]
    [InlineData(null, "http")]
    [InlineData("", "http")]
    [InlineData("https", "https")]
    [InlineData("HTTPS", "https")]
    [InlineData("core", "core")]
    [InlineData("missing", null)]
    public void SelectLaunchProfile_SelectsNamedProfileOrFirstProfile(string? requestedProfile, string? expectedProfile)
    {
        // dotnet run takes the first profile when none is named, not an https profile further down.
        Assert.Equal(expectedProfile, SelectLaunchProfile(Profiles("http", "https", "core"), requestedProfile)?.Name);
    }

    [Theory]
    [InlineData("Core")]
    [InlineData("CORE")]
    public void SelectLaunchProfile_RejectsNameThatMatchesSeveralProfiles(string requestedProfile)
    {
        // The guest AppHost refuses the profile even when one of the names matches exactly.
        Assert.Null(GuestAppHostProject.SelectLaunchProfile(Profiles("http", "core", "Core"), requestedProfile, "aspire.config.json", out var error));
        Assert.Equal(
            string.Format(CultureInfo.CurrentCulture, SharedCommandStrings.LaunchProfileAmbiguous, requestedProfile, "aspire.config.json", "core, Core"),
            error);
    }

    [Fact]
    public void ReadLaunchSettingsEnvironmentVariables_ExpandsEnvironmentVariableReferences()
    {
        File.WriteAllText(Path.Combine(_workspace.WorkspaceRoot.FullName, AspireConfigFile.FileName), """
            {
              "profiles": {
                "http": {
                  "environmentVariables": {
                    "DATA_PATH": "%ASPIRE_TEST_ROOT%/data",
                    "UNSET_REFERENCE": "%ASPIRE_TEST_UNSET_VARIABLE%",
                    "MIXED": "100%%ASPIRE_TEST_ROOT%%"
                  }
                }
              }
            }
            """);
        // References resolve against the CLI's environment, which need not be the process environment.
        var project = CreateGuestAppHostProject(
            environment: new TestEnvironment(new Dictionary<string, string?> { ["ASPIRE_TEST_ROOT"] = "/from-cli-environment" }));

        var envVars = project.ReadLaunchSettingsEnvironmentVariables(_workspace.WorkspaceRoot);

        Assert.NotNull(envVars);
        Assert.Equal("/from-cli-environment/data", envVars["DATA_PATH"]);
        Assert.Equal("%ASPIRE_TEST_UNSET_VARIABLE%", envVars["UNSET_REFERENCE"]);
        Assert.Equal("100%/from-cli-environment%", envVars["MIXED"]);
    }

    [Fact]
    public void GetAppHostArguments_ExpandsEnvironmentVariableReferencesFromCliEnvironment()
    {
        File.WriteAllText(Path.Combine(_workspace.WorkspaceRoot.FullName, AspireConfigFile.FileName), """
            { "profiles": { "args": { "commandLineArgs": "--root %ASPIRE_TEST_ROOT% --other %ASPIRE_TEST_UNSET_VARIABLE%" } } }
            """);
        var project = CreateGuestAppHostProject(
            environment: new TestEnvironment(new Dictionary<string, string?> { ["ASPIRE_TEST_ROOT"] = "/from-cli-environment" }));

        Assert.Equal(
            ["--root", "/from-cli-environment", "--other", "%ASPIRE_TEST_UNSET_VARIABLE%"],
            project.GetAppHostArguments(_workspace.WorkspaceRoot, null, []));
    }

    [Fact]
    public void GetLaunchProfileError_RejectsProfileListedTwice()
    {
        var apphostRunPath = Path.Combine(_workspace.WorkspaceRoot.FullName, "apphost.run.json");
        File.WriteAllText(apphostRunPath, """
            {
              "profiles": {
                "core": { "environmentVariables": { "SELECTED_PROFILE": "first" } },
                "core": { "environmentVariables": { "SELECTED_PROFILE": "second" } }
              }
            }
            """);
        var project = CreateGuestAppHostProject();

        Assert.Equal(
            string.Format(CultureInfo.CurrentCulture, SharedCommandStrings.LaunchProfileAmbiguous, "core", apphostRunPath, "core, core"),
            project.GetLaunchProfileError(_workspace.WorkspaceRoot, "core"));
        Assert.Null(project.ReadLaunchSettingsEnvironmentVariables(_workspace.WorkspaceRoot, "core"));
    }

    [Theory]
    [InlineData(null, "project")]
    [InlineData("executable", "executable")]
    [InlineData("none", "none")]
    [InlineData("iis", null)]
    public void SelectLaunchProfile_SkipsProfilesThatCannotRunTheAppHost(string? requestedProfile, string? expectedProfile)
    {
        // dotnet run skips IIS Express when no profile is named; the guest AppHost refuses it when it is named.
        GuestAppHostProject.LaunchProfileEntry[] profiles =
        [
            new("iis", new AspireConfigProfile { CommandName = "IISExpress" }),
            new("project", new AspireConfigProfile { CommandName = "Project" }),
            new("executable", new AspireConfigProfile { CommandName = "Executable" }),
            new("none", new AspireConfigProfile())
        ];

        Assert.Equal(expectedProfile, SelectLaunchProfile(profiles, requestedProfile)?.Name);
    }

    [Fact]
    public void SelectLaunchProfile_RefusesNamedUnsupportedProfileButRunsWithoutOneWhenNoneIsNamed()
    {
        GuestAppHostProject.LaunchProfileEntry[] profiles = [new("iis", new AspireConfigProfile { CommandName = "IISExpress" })];

        Assert.Null(GuestAppHostProject.SelectLaunchProfile(profiles, "iis", "launchSettings.json", out var namedError));
        Assert.Equal(
            string.Format(CultureInfo.CurrentCulture, SharedCommandStrings.LaunchProfileUnsupportedCommand, "iis", "launchSettings.json", "IISExpress"),
            namedError);

        // As with a C# AppHost, no usable profile is not an error when none is named.
        Assert.Null(GuestAppHostProject.SelectLaunchProfile(profiles, null, "launchSettings.json", out var defaultError));
        Assert.Null(defaultError);
    }

    [Fact]
    public void GetLaunchProfileError_RunsWithoutProfileWhenNoneIsNamedAndNoneCanRun()
    {
        var properties = _workspace.CreateDirectory("Properties");
        File.WriteAllText(Path.Combine(properties.FullName, "launchSettings.json"), """
            { "profiles": { "IIS Express": { "commandName": "IISExpress", "environmentVariables": { "SELECTED_PROFILE": "IIS Express" } } } }
            """);
        var project = CreateGuestAppHostProject();

        Assert.Null(project.GetLaunchProfileError(_workspace.WorkspaceRoot, null));
        Assert.Null(project.ReadLaunchSettingsEnvironmentVariables(_workspace.WorkspaceRoot));
        Assert.NotNull(project.GetLaunchProfileError(_workspace.WorkspaceRoot, "IIS Express"));
    }

    [Fact]
    public void ReadLaunchSettingsEnvironmentVariables_SkipsIisExpressProfileInLaunchSettings()
    {
        var properties = _workspace.CreateDirectory("Properties");
        File.WriteAllText(Path.Combine(properties.FullName, "launchSettings.json"), """
            {
              "profiles": {
                "IIS Express": { "commandName": "IISExpress", "environmentVariables": { "SELECTED_PROFILE": "IIS Express" } },
                "http": { "commandName": "Project", "applicationUrl": "http://localhost:16000", "environmentVariables": { "SELECTED_PROFILE": "http" } }
              }
            }
            """);
        var project = CreateGuestAppHostProject();

        Assert.Equal("http", project.ReadLaunchSettingsEnvironmentVariables(_workspace.WorkspaceRoot)?["SELECTED_PROFILE"]);
        Assert.Null(project.GetLaunchProfileError(_workspace.WorkspaceRoot, null));
        Assert.Equal(
            string.Format(
                CultureInfo.CurrentCulture,
                SharedCommandStrings.LaunchProfileUnsupportedCommand,
                "IIS Express",
                Path.Combine(properties.FullName, "launchSettings.json"),
                "IISExpress"),
            project.GetLaunchProfileError(_workspace.WorkspaceRoot, "IIS Express"));
    }

    private static GuestAppHostProject.LaunchProfileEntry[] Profiles(params string[] names)
        => [.. names.Select(name => new GuestAppHostProject.LaunchProfileEntry(name, new AspireConfigProfile()))];

    private static GuestAppHostProject.LaunchProfileEntry? SelectLaunchProfile(GuestAppHostProject.LaunchProfileEntry[] profiles, string? requestedProfile)
        => GuestAppHostProject.SelectLaunchProfile(profiles, requestedProfile, "aspire.config.json", out _);

    [Theory]
    [InlineData(null, "http")]
    [InlineData("https", "https")]
    [InlineData("core", "core")]
    public void ReadLaunchSettingsEnvironmentVariables_ReadsSelectedProfileFromAspireConfig(string? launchProfile, string expectedProfile)
    {
        WriteAspireConfigWithProfiles();
        var project = CreateGuestAppHostProject();

        var envVars = project.ReadLaunchSettingsEnvironmentVariables(_workspace.WorkspaceRoot, launchProfile);

        Assert.NotNull(envVars);
        Assert.Equal(expectedProfile, envVars["SELECTED_PROFILE"]);
        Assert.Equal(expectedProfile, envVars["DOTNET_LAUNCH_PROFILE"]);
        Assert.Equal(expectedProfile == "https" ? "https://localhost:15000" : "http://localhost:16000", envVars[KnownAspNetCoreConfigNames.Urls]);
    }

    [Theory]
    [InlineData("HTTPS", "HTTPS")]
    [InlineData(null, "http")]
    public void ReadLaunchSettingsEnvironmentVariables_NamesProfileAsItWasGiven(string? launchProfile, string expectedName)
    {
        // dotnet run sets DOTNET_LAUNCH_PROFILE to the name as given, and to the file's name when it picks the profile.
        WriteAspireConfigWithProfiles();
        var project = CreateGuestAppHostProject();

        var envVars = project.ReadLaunchSettingsEnvironmentVariables(_workspace.WorkspaceRoot, launchProfile);

        Assert.NotNull(envVars);
        Assert.Equal(expectedName, envVars["DOTNET_LAUNCH_PROFILE"]);
        Assert.Equal(expectedName.ToLowerInvariant(), envVars["SELECTED_PROFILE"]);
    }

    [Fact]
    public void ReadLaunchSettingsEnvironmentVariables_ReadsSelectedProfileFromApphostRunJson()
    {
        File.WriteAllText(Path.Combine(_workspace.WorkspaceRoot.FullName, "apphost.run.json"), """
            {
              "profiles": {
                "https": { "applicationUrl": "https://localhost:15000", "environmentVariables": { "SELECTED_PROFILE": "https" } },
                "core": { "applicationUrl": "http://localhost:16000", "environmentVariables": { "SELECTED_PROFILE": "core" } }
              }
            }
            """);
        var project = CreateGuestAppHostProject();

        Assert.Equal("https", project.ReadLaunchSettingsEnvironmentVariables(_workspace.WorkspaceRoot)?["SELECTED_PROFILE"]);
        Assert.Equal("core", project.ReadLaunchSettingsEnvironmentVariables(_workspace.WorkspaceRoot, "core")?["SELECTED_PROFILE"]);
    }

    [Fact]
    public void GetLaunchProfileError_ListsAvailableProfilesForUnknownProfile()
    {
        WriteAspireConfigWithProfiles();
        var project = CreateGuestAppHostProject();

        Assert.Null(project.GetLaunchProfileError(_workspace.WorkspaceRoot, null));
        Assert.Null(project.GetLaunchProfileError(_workspace.WorkspaceRoot, "core"));
        Assert.Equal(
            string.Format(
                CultureInfo.CurrentCulture,
                SharedCommandStrings.LaunchProfileNotFound,
                "missing",
                Path.Combine(_workspace.WorkspaceRoot.FullName, AspireConfigFile.FileName),
                "http, https, core"),
            project.GetLaunchProfileError(_workspace.WorkspaceRoot, "missing"));
    }

    [Theory]
    [InlineData(null, "missing", true)]
    [InlineData(null, "core", false)]
    [InlineData("core", "missing", false)]
    public void GetLaunchProfileError_ChecksInheritedLaunchProfileWhenNoneIsNamed(string? launchProfile, string inheritedProfile, bool expectError)
    {
        WriteAspireConfigWithProfiles();
        IAppHostProject project = CreateGuestAppHostProject(
            environment: new TestEnvironment(new Dictionary<string, string?> { ["DOTNET_LAUNCH_PROFILE"] = inheritedProfile }));
        var appHostFile = new FileInfo(Path.Combine(_workspace.WorkspaceRoot.FullName, "apphost.go"));

        var error = project.GetLaunchProfileError(appHostFile, launchProfile);

        Assert.Equal(expectError, error is not null);
    }

    [Fact]
    public void GetLaunchProfileError_ForAppHostFileChecksProfilesNextToIt()
    {
        WriteAspireConfigWithProfiles();
        IAppHostProject project = CreateGuestAppHostProject();
        var appHostFile = new FileInfo(Path.Combine(_workspace.WorkspaceRoot.FullName, "apphost.go"));

        Assert.Null(project.GetLaunchProfileError(appHostFile, "core"));
        Assert.NotNull(project.GetLaunchProfileError(appHostFile, "cor"));
    }

    [Fact]
    public void ReadLaunchSettingsEnvironmentVariables_NamesProfileWithoutEnvironment()
    {
        File.WriteAllText(Path.Combine(_workspace.WorkspaceRoot.FullName, AspireConfigFile.FileName), """
            {
              "profiles": {
                "plain": { }
              }
            }
            """);
        var project = CreateGuestAppHostProject();

        var envVars = project.ReadLaunchSettingsEnvironmentVariables(_workspace.WorkspaceRoot, "plain");

        Assert.NotNull(envVars);
        Assert.Equal("plain", Assert.Single(envVars).Value);
    }

    [Fact]
    public void LaunchProfiles_ReadMixedCasePropertiesFromAspireConfig()
    {
        // AspireConfigFile reads aspire.config.json with property names in any case, so the guest
        // reads its profiles the same way.
        File.WriteAllText(Path.Combine(_workspace.WorkspaceRoot.FullName, AspireConfigFile.FileName), """
            {
              "Profiles": {
                "IIS Express": { "CommandName": "IISExpress" },
                "app": {
                  "CommandName": "Project",
                  "CommandLineArgs": "--environment Staging",
                  "ApplicationUrl": "http://localhost:16000",
                  "EnvironmentVariables": { "SELECTED_PROFILE": "app" }
                }
              }
            }
            """);
        var appHostFile = new FileInfo(Path.Combine(_workspace.WorkspaceRoot.FullName, "apphost.go"));
        var project = CreateGuestAppHostProject();

        Assert.Null(((IAppHostProject)project).GetLaunchProfileError(appHostFile, "app"));
        Assert.Contains("IISExpress", ((IAppHostProject)project).GetLaunchProfileError(appHostFile, "IIS Express"));
        Assert.Equal(["--environment", "Staging"], project.GetAppHostArguments(_workspace.WorkspaceRoot, null, []));

        var envVars = project.GetServerEnvironmentVariables(_workspace.WorkspaceRoot);
        Assert.Equal("http://localhost:16000", envVars[KnownAspNetCoreConfigNames.Urls]);
        Assert.Equal("app", envVars["SELECTED_PROFILE"]);
        Assert.Equal("app", project.ReadLaunchSettingsEnvironmentVariables(_workspace.WorkspaceRoot, "app")?["DOTNET_LAUNCH_PROFILE"]);
    }

    [Fact]
    public void GetLaunchProfileError_AcceptsProfilesALegacyConfigurationWillMigrate()
    {
        // Legacy layout: .aspire/settings.json and apphost.run.json in the root, the AppHost in src/.
        var settingsDir = _workspace.CreateDirectory(AspireJsonConfiguration.SettingsFolder);
        File.WriteAllText(Path.Combine(settingsDir.FullName, AspireJsonConfiguration.FileName), """
            {
              "appHostPath": "../src/apphost.go",
              "language": "go"
            }
            """);
        File.WriteAllText(Path.Combine(_workspace.WorkspaceRoot.FullName, "apphost.run.json"), """
            {
              "profiles": {
                "http": { "applicationUrl": "http://localhost:16000", "environmentVariables": { "SELECTED_PROFILE": "http" } },
                "https": { "applicationUrl": "https://localhost:15000", "environmentVariables": { "SELECTED_PROFILE": "https" } }
              }
            }
            """);
        var srcDir = _workspace.CreateDirectory("src");
        var appHostFile = new FileInfo(Path.Combine(srcDir.FullName, "apphost.go"));
        IAppHostProject project = CreateGuestAppHostProject();

        Assert.Null(project.GetLaunchProfileError(appHostFile, "https"));
        Assert.Contains("http, https", project.GetLaunchProfileError(appHostFile, "missing"));
        Assert.Equal("https", ((GuestAppHostProject)project).ReadLaunchSettingsEnvironmentVariables(srcDir, "https")?["SELECTED_PROFILE"]);

        // Migration keeps the same profiles, so the answer does not change afterwards.
        AspireConfigFile.LoadOrCreate(_workspace.WorkspaceRoot.FullName);
        Assert.True(File.Exists(Path.Combine(_workspace.WorkspaceRoot.FullName, AspireConfigFile.FileName)));
        Assert.Null(project.GetLaunchProfileError(appHostFile, "https"));
        Assert.Equal("https", ((GuestAppHostProject)project).ReadLaunchSettingsEnvironmentVariables(srcDir, "https")?["SELECTED_PROFILE"]);
    }

    [Fact]
    public void LegacyProfileSelectionAndArgumentsStayTheSameAfterMigration()
    {
        // The AppHost cannot run the first profile, so the Project profile and its arguments are
        // chosen. Migration must keep both commandName and commandLineArgs for that to hold.
        var settingsDir = _workspace.CreateDirectory(AspireJsonConfiguration.SettingsFolder);
        File.WriteAllText(Path.Combine(settingsDir.FullName, AspireJsonConfiguration.FileName), """
            { "appHostPath": "../src/apphost.go", "language": "go" }
            """);
        File.WriteAllText(Path.Combine(_workspace.WorkspaceRoot.FullName, "apphost.run.json"), """
            {
              "profiles": {
                "IIS Express": { "commandName": "IISExpress", "environmentVariables": { "SELECTED_PROFILE": "iis" } },
                "app": { "commandName": "Project", "commandLineArgs": "--environment Staging", "environmentVariables": { "SELECTED_PROFILE": "app" } }
              }
            }
            """);
        var srcDir = _workspace.CreateDirectory("src");
        var project = CreateGuestAppHostProject();

        Assert.Equal("app", project.ReadLaunchSettingsEnvironmentVariables(srcDir)?["SELECTED_PROFILE"]);
        Assert.Equal(["--environment", "Staging"], project.GetAppHostArguments(srcDir, null, []));

        AspireConfigFile.LoadOrCreate(_workspace.WorkspaceRoot.FullName);
        Assert.True(File.Exists(Path.Combine(_workspace.WorkspaceRoot.FullName, AspireConfigFile.FileName)));

        Assert.Equal("app", project.ReadLaunchSettingsEnvironmentVariables(srcDir)?["SELECTED_PROFILE"]);
        Assert.Equal(["--environment", "Staging"], project.GetAppHostArguments(srcDir, null, []));
    }

    [Fact]
    public void ReadLaunchSettingsEnvironmentVariables_IgnoresStaleLegacyProfilesOnceAspireConfigExists()
    {
        // A migrated layout that kept its legacy files: aspire.config.json without profiles, the old
        // .aspire/settings.json and root apphost.run.json, and the current apphost.run.json in src/.
        var settingsDir = _workspace.CreateDirectory(AspireJsonConfiguration.SettingsFolder);
        File.WriteAllText(Path.Combine(settingsDir.FullName, AspireJsonConfiguration.FileName), """
            { "appHostPath": "../src/apphost.go", "language": "go" }
            """);
        File.WriteAllText(Path.Combine(_workspace.WorkspaceRoot.FullName, "apphost.run.json"), """
            { "profiles": { "stale": { "environmentVariables": { "SELECTED_PROFILE": "stale" } } } }
            """);
        File.WriteAllText(Path.Combine(_workspace.WorkspaceRoot.FullName, AspireConfigFile.FileName), """
            { "appHost": { "path": "src/apphost.go", "language": "go" } }
            """);
        var srcDir = _workspace.CreateDirectory("src");
        File.WriteAllText(Path.Combine(srcDir.FullName, "apphost.run.json"), """
            { "profiles": { "current": { "environmentVariables": { "SELECTED_PROFILE": "current" } } } }
            """);
        var appHostFile = new FileInfo(Path.Combine(srcDir.FullName, "apphost.go"));
        var project = CreateGuestAppHostProject();

        Assert.Null(project.GetLaunchProfileError(appHostFile, "current"));
        Assert.NotNull(project.GetLaunchProfileError(appHostFile, "stale"));
        Assert.Equal("current", project.ReadLaunchSettingsEnvironmentVariables(srcDir)?["SELECTED_PROFILE"]);
    }

    [Fact]
    public void GetLaunchProfileError_ReportsMissingProfiles()
    {
        var project = CreateGuestAppHostProject();

        Assert.Equal(
            string.Format(CultureInfo.CurrentCulture, SharedCommandStrings.LaunchProfileNoProfiles, "core", AspireConfigFile.FileName),
            project.GetLaunchProfileError(_workspace.WorkspaceRoot, "core"));
    }

    [Fact]
    public async Task RunAsync_RejectsUnknownLaunchProfileBeforePreparingServer()
    {
        WriteAspireConfigWithProfiles();
        var appHostPath = Path.Combine(_workspace.WorkspaceRoot.FullName, "apphost.ts");
        await File.WriteAllTextAsync(appHostPath, "// test apphost");
        var interactionService = new TestInteractionService();
        var project = CreateGuestAppHostProject(
            interactionService: interactionService,
            appHostServerProjectFactory: new TestAppHostServerProjectFactory
            {
                CreateAsyncCallback = (_, _) => throw new InvalidOperationException("The server must not be prepared for an unknown launch profile.")
            });
        var buildCompletion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var exitCode = await project.RunAsync(new AppHostProjectContext
        {
            AppHostFile = new FileInfo(appHostPath),
            WorkingDirectory = _workspace.WorkspaceRoot,
            LaunchProfile = "missing",
            EnvironmentVariables = new Dictionary<string, string>(),
            BuildCompletionSource = buildCompletion
        }, CancellationToken.None).DefaultTimeout();

        Assert.Equal(CliExitCodes.InvalidCommand, exitCode);
        Assert.False(await buildCompletion.Task.DefaultTimeout());
        var error = Assert.Single(interactionService.DisplayedErrors);
        Assert.Contains("'missing'", error);
    }

    [Fact]
    public async Task RunAsync_PassesSelectedLaunchProfileToAppHostServerEnvironment()
    {
        WriteAspireConfigWithProfiles();
        var appHostPath = Path.Combine(_workspace.WorkspaceRoot.FullName, "apphost.ts");
        await File.WriteAllTextAsync(appHostPath, "// test apphost");

        var serverSession = new FakeAppHostServerSession
        {
            GetRpcClientAsyncCallback = _ => Task.FromException<IAppHostRpcClient>(
                new InvalidOperationException("Stop after the server launch environment has been captured."))
        };
        var sessionFactory = new FakeAppHostServerSessionFactory
        {
            Session = serverSession
        };
        var project = CreateGuestAppHostProject(
            appHostServerProjectFactory: new TestAppHostServerProjectFactory
            {
                CreateAsyncCallback = (path, _) =>
                    Task.FromResult<IAppHostServerProject>(new FakeSucceedingAppHostServerProject(path))
            },
            serverSessionFactory: sessionFactory);

        await project.RunAsync(new AppHostProjectContext
        {
            AppHostFile = new FileInfo(appHostPath),
            WorkingDirectory = _workspace.WorkspaceRoot,
            LaunchProfile = "core",
            EnvironmentVariables = new Dictionary<string, string>()
        }, CancellationToken.None);

        Assert.NotNull(sessionFactory.CapturedEnvironmentVariables);
        Assert.Equal("core", sessionFactory.CapturedEnvironmentVariables["SELECTED_PROFILE"]);
        Assert.Equal("core", sessionFactory.CapturedEnvironmentVariables["DOTNET_LAUNCH_PROFILE"]);
        Assert.Equal("http://localhost:16000", sessionFactory.CapturedEnvironmentVariables[KnownAspNetCoreConfigNames.Urls]);
    }

    [Theory]
    [InlineData(null, "core")]
    [InlineData("https", "https")]
    public async Task RunAsync_UsesInheritedLaunchProfileUnlessOneIsNamed(string? launchProfile, string expectedProfile)
    {
        WriteAspireConfigWithProfiles();
        var appHostPath = Path.Combine(_workspace.WorkspaceRoot.FullName, "apphost.ts");
        await File.WriteAllTextAsync(appHostPath, "// test apphost");
        var sessionFactory = new FakeAppHostServerSessionFactory
        {
            Session = new FakeAppHostServerSession
            {
                GetRpcClientAsyncCallback = _ => Task.FromException<IAppHostRpcClient>(
                    new InvalidOperationException("Stop after the server launch environment has been captured."))
            }
        };
        var project = CreateGuestAppHostProject(
            appHostServerProjectFactory: new TestAppHostServerProjectFactory
            {
                CreateAsyncCallback = (path, _) =>
                    Task.FromResult<IAppHostServerProject>(new FakeSucceedingAppHostServerProject(path))
            },
            serverSessionFactory: sessionFactory);

        // The SDK's run hook passes the profile `dotnet run` selected in DOTNET_LAUNCH_PROFILE.
        await project.RunAsync(new AppHostProjectContext
        {
            AppHostFile = new FileInfo(appHostPath),
            WorkingDirectory = _workspace.WorkspaceRoot,
            LaunchProfile = launchProfile,
            EnvironmentVariables = new Dictionary<string, string> { ["DOTNET_LAUNCH_PROFILE"] = "core" }
        }, CancellationToken.None);

        Assert.NotNull(sessionFactory.CapturedEnvironmentVariables);
        Assert.Equal(expectedProfile, sessionFactory.CapturedEnvironmentVariables["SELECTED_PROFILE"]);
        Assert.Equal(expectedProfile, sessionFactory.CapturedEnvironmentVariables["DOTNET_LAUNCH_PROFILE"]);
    }

    [Fact]
    public void GetAppHostArguments_UsesProfileCommandLineArgsOnlyWithoutCliArguments()
    {
        File.WriteAllText(Path.Combine(_workspace.WorkspaceRoot.FullName, AspireConfigFile.FileName), """
            {
              "profiles": {
                "args": { "commandLineArgs": "--environment Staging --name \"two words\"" },
                "plain": { }
              }
            }
            """);
        var project = CreateGuestAppHostProject();

        Assert.Equal(["--environment", "Staging", "--name", "two words"], project.GetAppHostArguments(_workspace.WorkspaceRoot, null, []));
        Assert.Equal(["--given"], project.GetAppHostArguments(_workspace.WorkspaceRoot, null, ["--given"]));
        Assert.Empty(project.GetAppHostArguments(_workspace.WorkspaceRoot, "plain", []));
    }

    [Fact]
    public async Task RunAsync_RunsWithLaunchProfileCommandLineArgs()
    {
        File.WriteAllText(Path.Combine(_workspace.WorkspaceRoot.FullName, AspireConfigFile.FileName), """
            { "profiles": { "staging": { "commandLineArgs": "--environment Staging" } } }
            """);
        var appHostPath = Path.Combine(_workspace.WorkspaceRoot.FullName, "apphost.ts");
        await File.WriteAllTextAsync(appHostPath, "// test apphost");
        var sessionFactory = new FakeAppHostServerSessionFactory
        {
            Session = new FakeAppHostServerSession
            {
                GetRpcClientAsyncCallback = _ => Task.FromException<IAppHostRpcClient>(
                    new InvalidOperationException("Stop after the server launch environment has been captured."))
            }
        };
        var project = CreateGuestAppHostProject(
            appHostServerProjectFactory: new TestAppHostServerProjectFactory
            {
                CreateAsyncCallback = (path, _) =>
                    Task.FromResult<IAppHostServerProject>(new FakeSucceedingAppHostServerProject(path))
            },
            serverSessionFactory: sessionFactory);

        await project.RunAsync(new AppHostProjectContext
        {
            AppHostFile = new FileInfo(appHostPath),
            WorkingDirectory = _workspace.WorkspaceRoot,
            EnvironmentVariables = new Dictionary<string, string>()
        }, CancellationToken.None);

        Assert.NotNull(sessionFactory.CapturedEnvironmentVariables);
        Assert.Equal("Staging", sessionFactory.CapturedEnvironmentVariables[KnownAspNetCoreConfigNames.DotNetEnvironment]);
    }

    [Fact]
    public async Task RunAsync_RejectsUnknownInheritedLaunchProfile()
    {
        WriteAspireConfigWithProfiles();
        var appHostPath = Path.Combine(_workspace.WorkspaceRoot.FullName, "apphost.ts");
        await File.WriteAllTextAsync(appHostPath, "// test apphost");
        var interactionService = new TestInteractionService();
        var project = CreateGuestAppHostProject(
            interactionService: interactionService,
            appHostServerProjectFactory: new TestAppHostServerProjectFactory
            {
                CreateAsyncCallback = (_, _) => throw new InvalidOperationException("The server must not be prepared for an unknown launch profile.")
            });

        var exitCode = await project.RunAsync(new AppHostProjectContext
        {
            AppHostFile = new FileInfo(appHostPath),
            WorkingDirectory = _workspace.WorkspaceRoot,
            EnvironmentVariables = new Dictionary<string, string> { ["DOTNET_LAUNCH_PROFILE"] = "missing" }
        }, CancellationToken.None).DefaultTimeout();

        Assert.Equal(CliExitCodes.InvalidCommand, exitCode);
        Assert.Contains("'missing'", Assert.Single(interactionService.DisplayedErrors));
    }

    [Fact]
    public async Task PublishAsync_DoesNotNameLaunchProfileInAppHostServerOrGuestEnvironment()
    {
        WriteAspireConfigWithProfiles();
        var appHostPath = Path.Combine(_workspace.WorkspaceRoot.FullName, "apphost.ts");
        await File.WriteAllTextAsync(appHostPath, "// test apphost");
        var guestEnvironmentPath = Path.Combine(_workspace.WorkspaceRoot.FullName, "guest-environment.txt");

        // The guest records its environment and fails, so publish stops right after it.
        var runtimeSpec = new RuntimeSpec
        {
            Language = "typescript/nodejs",
            DisplayName = "Test",
            CodeGenLanguage = "TypeScript",
            DetectionPatterns = ["apphost.ts"],
            Execute = OperatingSystem.IsWindows()
                ? new CommandSpec { Command = "cmd.exe", Args = ["/c", $"set > \"{guestEnvironmentPath}\" & exit /b 3"] }
                : new CommandSpec { Command = "/bin/sh", Args = ["-c", $"env > '{guestEnvironmentPath}'; exit 3"] }
        };
        var sessionFactory = new FakeAppHostServerSessionFactory
        {
            Session = new FakeAppHostServerSession(new FakeAppHostRpcClient { RuntimeSpec = runtimeSpec })
        };
        var project = CreateGuestAppHostProject(
            appHostServerProjectFactory: new TestAppHostServerProjectFactory
            {
                CreateAsyncCallback = (path, _) =>
                    Task.FromResult<IAppHostServerProject>(new FakeSucceedingAppHostServerProject(path))
            },
            serverSessionFactory: sessionFactory);
        using var cancellationSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        var exitCode = await project.PublishAsync(new PublishContext
        {
            AppHostFile = new FileInfo(appHostPath),
            WorkingDirectory = _workspace.WorkspaceRoot,
            BackchannelCompletionSource = new TaskCompletionSource<IAppHostCliBackchannel>(TaskCreationOptions.RunContinuationsAsynchronously)
        }, cancellationSource.Token).DefaultTimeout();
        await cancellationSource.CancelAsync();

        Assert.Equal(3, exitCode);
        Assert.NotNull(sessionFactory.CapturedEnvironmentVariables);
        Assert.Equal("http", sessionFactory.CapturedEnvironmentVariables["SELECTED_PROFILE"]);
        Assert.False(sessionFactory.CapturedEnvironmentVariables.ContainsKey("DOTNET_LAUNCH_PROFILE"));

        var guestEnvironment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in await File.ReadAllLinesAsync(guestEnvironmentPath))
        {
            if (line.Split('=', 2) is [var name, var value])
            {
                guestEnvironment[name] = value;
            }
        }
        Assert.Equal("http", guestEnvironment["SELECTED_PROFILE"]);
        Assert.False(guestEnvironment.ContainsKey("DOTNET_LAUNCH_PROFILE"));
    }

    private void WriteAspireConfigWithProfiles()
    {
        File.WriteAllText(Path.Combine(_workspace.WorkspaceRoot.FullName, AspireConfigFile.FileName), """
            {
              "profiles": {
                "http": { "applicationUrl": "http://localhost:16000", "environmentVariables": { "SELECTED_PROFILE": "http" } },
                "https": { "applicationUrl": "https://localhost:15000", "environmentVariables": { "SELECTED_PROFILE": "https" } },
                "core": { "applicationUrl": "http://localhost:16000", "environmentVariables": { "SELECTED_PROFILE": "core" } }
              }
            }
            """);
    }

    [Fact]
    public void GetServerEnvironmentVariables_UsesRequestedDefaultEnvironment()
    {
        var envVars = GuestAppHostProject.GetServerEnvironmentVariables(
            launchProfileEnvironmentVariables: null,
            defaultEnvironment: AppHostEnvironmentDefaults.ProductionEnvironmentName,
            inheritedEnvironmentVariables: new Dictionary<string, string?>());

        Assert.Equal("Production", envVars[KnownAspNetCoreConfigNames.DotNetEnvironment]);
        Assert.False(envVars.ContainsKey(KnownAspNetCoreConfigNames.Environment));
    }

    [Fact]
    public void GetServerEnvironmentVariables_IgnoresLaunchProfileEnvironmentVariablesWhenRequested()
    {
        var envVars = GuestAppHostProject.GetServerEnvironmentVariables(
            launchProfileEnvironmentVariables: new Dictionary<string, string>
            {
                [KnownAspNetCoreConfigNames.Urls] = "https://localhost:16319;http://localhost:16320",
                [KnownAspNetCoreConfigNames.Environment] = "Development",
                [KnownAspNetCoreConfigNames.DotNetEnvironment] = "Development",
                ["ASPIRE_DASHBOARD_OTLP_ENDPOINT_URL"] = "https://localhost:17269",
                ["ASPIRE_RESOURCE_SERVICE_ENDPOINT_URL"] = "https://localhost:18269"
            },
            defaultEnvironment: AppHostEnvironmentDefaults.ProductionEnvironmentName,
            includeLaunchProfileEnvironmentVariables: false,
            inheritedEnvironmentVariables: new Dictionary<string, string?>());

        Assert.Equal("Production", envVars[KnownAspNetCoreConfigNames.DotNetEnvironment]);
        Assert.False(envVars.ContainsKey(KnownAspNetCoreConfigNames.Environment));
        Assert.Equal("https://localhost:16319;http://localhost:16320", envVars[KnownAspNetCoreConfigNames.Urls]);
        Assert.Equal("https://localhost:17269", envVars["ASPIRE_DASHBOARD_OTLP_ENDPOINT_URL"]);
        Assert.Equal("https://localhost:18269", envVars["ASPIRE_RESOURCE_SERVICE_ENDPOINT_URL"]);
        Assert.False(envVars.ContainsKey("ASPIRE_ENVIRONMENT"));
    }

    [Fact]
    public void GetServerEnvironmentVariables_EnvironmentArgumentTakesPrecedenceOverLaunchProfileEnvironmentVariables()
    {
        var envVars = GuestAppHostProject.GetServerEnvironmentVariables(
            launchProfileEnvironmentVariables: new Dictionary<string, string>
            {
                [KnownAspNetCoreConfigNames.Urls] = "https://localhost:16319;http://localhost:16320",
                ["ASPIRE_ENVIRONMENT"] = "Development",
                [KnownAspNetCoreConfigNames.Environment] = "Development",
                [KnownAspNetCoreConfigNames.DotNetEnvironment] = "Development",
            },
            defaultEnvironment: AppHostEnvironmentDefaults.ProductionEnvironmentName,
            inheritedEnvironmentVariables: new Dictionary<string, string?>(),
            args: ["--environment", "Staging"]);

        Assert.Equal("Staging", envVars[KnownAspNetCoreConfigNames.DotNetEnvironment]);
        Assert.Equal("Development", envVars[KnownAspNetCoreConfigNames.Environment]);
        Assert.Equal("Development", envVars["ASPIRE_ENVIRONMENT"]);
    }

    [Fact]
    public void CreateGuestEnvironmentVariables_MergesLaunchProfileContextAndAdditionalEnvironmentVariables()
    {
        var project = CreateGuestAppHostProject();

        var aspireConfigPath = Path.Combine(_workspace.WorkspaceRoot.FullName, AspireConfigFile.FileName);
        File.WriteAllText(aspireConfigPath, """
            {
              "profiles": {
                "https": {
                  "applicationUrl": "https://localhost:16319;http://localhost:16320",
                  "environmentVariables": {
                    "ASPIRE_ENVIRONMENT": "Staging",
                    "ASPIRE_DASHBOARD_OTLP_ENDPOINT_URL": "https://localhost:17269",
                    "ASPIRE_RESOURCE_SERVICE_ENDPOINT_URL": "https://localhost:18269"
                  }
                }
              }
            }
            """);

        var envVars = project.CreateGuestEnvironmentVariables(
            _workspace.WorkspaceRoot,
            new Dictionary<string, string>
            {
                ["CUSTOM_CONTEXT_VARIABLE"] = "context",
                [KnownAspNetCoreConfigNames.Urls] = "http://context"
            },
            new Dictionary<string, string>
            {
                ["SSL_CERT_DIR"] = "/tmp/certs"
            });

        Assert.Equal("context", envVars["CUSTOM_CONTEXT_VARIABLE"]);
        Assert.Equal("https://localhost:16319;http://localhost:16320", envVars[KnownAspNetCoreConfigNames.Urls]);
        Assert.Equal("Staging", envVars["ASPIRE_ENVIRONMENT"]);
        Assert.Equal("Staging", envVars[KnownAspNetCoreConfigNames.DotNetEnvironment]);
        Assert.False(envVars.ContainsKey(KnownAspNetCoreConfigNames.Environment));
        Assert.Equal("https://localhost:17269", envVars["ASPIRE_DASHBOARD_OTLP_ENDPOINT_URL"]);
        Assert.Equal("https://localhost:18269", envVars["ASPIRE_RESOURCE_SERVICE_ENDPOINT_URL"]);
        Assert.Equal("/tmp/certs", envVars["SSL_CERT_DIR"]);
    }

    [Fact]
    public void CreateGuestEnvironmentVariables_IgnoresLaunchProfileEnvironmentVariablesWhenRequested()
    {
        var envVars = GuestAppHostProject.CreateGuestEnvironmentVariables(
            contextEnvironmentVariables: new Dictionary<string, string>(),
            launchProfileEnvironmentVariables: new Dictionary<string, string>
            {
                [KnownAspNetCoreConfigNames.Urls] = "https://localhost:16319;http://localhost:16320",
                ["ASPIRE_ENVIRONMENT"] = "Development",
                [KnownAspNetCoreConfigNames.Environment] = "Development",
                [KnownAspNetCoreConfigNames.DotNetEnvironment] = "Development",
                ["ASPIRE_DASHBOARD_OTLP_ENDPOINT_URL"] = "https://localhost:17269",
                ["ASPIRE_RESOURCE_SERVICE_ENDPOINT_URL"] = "https://localhost:18269"
            },
            defaultEnvironment: AppHostEnvironmentDefaults.ProductionEnvironmentName,
            includeLaunchProfileEnvironmentVariables: false,
            inheritedEnvironmentVariables: new Dictionary<string, string?>());

        Assert.Equal("Production", envVars[KnownAspNetCoreConfigNames.DotNetEnvironment]);
        Assert.False(envVars.ContainsKey(KnownAspNetCoreConfigNames.Environment));
        Assert.Equal("https://localhost:16319;http://localhost:16320", envVars[KnownAspNetCoreConfigNames.Urls]);
        Assert.Equal("https://localhost:17269", envVars["ASPIRE_DASHBOARD_OTLP_ENDPOINT_URL"]);
        Assert.Equal("https://localhost:18269", envVars["ASPIRE_RESOURCE_SERVICE_ENDPOINT_URL"]);
        Assert.False(envVars.ContainsKey("ASPIRE_ENVIRONMENT"));
    }

    [Fact]
    public void CreateGuestEnvironmentVariables_ForwardsAppHostArgumentsForGuestsThatCannotReadArgv()
    {
        var envVars = GuestAppHostProject.CreateGuestEnvironmentVariables(
            contextEnvironmentVariables: new Dictionary<string, string>(),
            launchProfileEnvironmentVariables: null,
            inheritedEnvironmentVariables: new Dictionary<string, string?>(),
            args: ["--operation", "publish", "--step", "publish", "--output-path", "/tmp/out dir"]);

        Assert.Equal(
            "--operation\npublish\n--step\npublish\n--output-path\n/tmp/out dir",
            envVars["ASPIRE_APPHOST_ARGS"]);
    }

    [Fact]
    public void CreateGuestEnvironmentVariables_DoesNotForwardAppHostArgumentsWhenThereAreNone()
    {
        var envVars = GuestAppHostProject.CreateGuestEnvironmentVariables(
            contextEnvironmentVariables: new Dictionary<string, string>(),
            launchProfileEnvironmentVariables: null,
            inheritedEnvironmentVariables: new Dictionary<string, string?>(),
            args: []);

        Assert.False(envVars.ContainsKey("ASPIRE_APPHOST_ARGS"));
    }

    [Fact]
    public void CreateGuestEnvironmentVariables_EnvironmentArgumentTakesPrecedenceOverLaunchProfileEnvironmentVariables()
    {
        var envVars = GuestAppHostProject.CreateGuestEnvironmentVariables(
            contextEnvironmentVariables: new Dictionary<string, string>(),
            launchProfileEnvironmentVariables: new Dictionary<string, string>
            {
                ["ASPIRE_ENVIRONMENT"] = "Development",
                [KnownAspNetCoreConfigNames.Environment] = "Development",
                [KnownAspNetCoreConfigNames.DotNetEnvironment] = "Development",
            },
            defaultEnvironment: AppHostEnvironmentDefaults.ProductionEnvironmentName,
            inheritedEnvironmentVariables: new Dictionary<string, string?>(),
            args: ["--environment", "Staging"]);

        Assert.Equal("Staging", envVars[KnownAspNetCoreConfigNames.DotNetEnvironment]);
        Assert.Equal("Development", envVars[KnownAspNetCoreConfigNames.Environment]);
        Assert.Equal("Development", envVars["ASPIRE_ENVIRONMENT"]);
    }

    [Fact]
    public void CreateGuestEnvironmentVariables_InheritedAspireEnvironmentOverridesDefaultEnvironment()
    {
        var envVars = GuestAppHostProject.CreateGuestEnvironmentVariables(
            contextEnvironmentVariables: new Dictionary<string, string>(),
            launchProfileEnvironmentVariables: null,
            defaultEnvironment: AppHostEnvironmentDefaults.ProductionEnvironmentName,
            inheritedEnvironmentVariables: new Dictionary<string, string?>
            {
                [AppHostEnvironmentDefaults.AspireEnvironmentVariableName] = "Staging"
            });

        Assert.Equal("Staging", envVars[KnownAspNetCoreConfigNames.DotNetEnvironment]);
        Assert.False(envVars.ContainsKey(KnownAspNetCoreConfigNames.Environment));
    }

    [Fact]
    public void CreateGuestEnvironmentVariables_DotnetEnvironmentTakesPrecedenceOverAspireEnvironment()
    {
        var envVars = GuestAppHostProject.CreateGuestEnvironmentVariables(
            contextEnvironmentVariables: new Dictionary<string, string>
            {
                [KnownAspNetCoreConfigNames.DotNetEnvironment] = "Production",
                [AppHostEnvironmentDefaults.AspireEnvironmentVariableName] = "Staging"
            },
            launchProfileEnvironmentVariables: null,
            inheritedEnvironmentVariables: new Dictionary<string, string?>());

        Assert.Equal("Production", envVars[KnownAspNetCoreConfigNames.DotNetEnvironment]);
        Assert.False(envVars.ContainsKey(KnownAspNetCoreConfigNames.Environment));
        Assert.Equal("Staging", envVars["ASPIRE_ENVIRONMENT"]);
    }

    [Fact]
    public void CreateGuestEnvironmentVariables_AspireEnvironmentTakesPrecedenceOverAspNetCoreEnvironment()
    {
        var envVars = GuestAppHostProject.CreateGuestEnvironmentVariables(
            contextEnvironmentVariables: new Dictionary<string, string>
            {
                [AppHostEnvironmentDefaults.AspireEnvironmentVariableName] = "Testing",
                [KnownAspNetCoreConfigNames.Environment] = "Staging"
            },
            launchProfileEnvironmentVariables: null,
            inheritedEnvironmentVariables: new Dictionary<string, string?>());

        Assert.Equal("Testing", envVars[KnownAspNetCoreConfigNames.DotNetEnvironment]);
        Assert.Equal("Staging", envVars[KnownAspNetCoreConfigNames.Environment]);
        Assert.Equal("Testing", envVars["ASPIRE_ENVIRONMENT"]);
    }

    [Fact]
    public void ConvertGeneratedFilesForLegacyTypeScriptAppHost_UsesTsFilesAndJsSpecifiers()
    {
        var files = new Dictionary<string, string>
        {
            ["aspire.mts"] = "import { refExpr } from './base.mjs';\n// aspire.mts",
            ["base.mts"] = "export type { MarshalledHandle } from './transport.mjs';\n// base.mts",
            ["transport.mts"] = "// transport.mts"
        };

        var convertedFiles = GuestAppHostProject.ConvertGeneratedFilesForLegacyTypeScriptAppHost(files);

        Assert.Equal(["aspire.ts", "base.ts", "transport.ts"], convertedFiles.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("import { refExpr } from './base.js';\n// aspire.ts", convertedFiles["aspire.ts"]);
        Assert.Equal("export type { MarshalledHandle } from './transport.js';\n// base.ts", convertedFiles["base.ts"]);
        Assert.Equal("// transport.ts", convertedFiles["transport.ts"]);
    }

    [Fact]
    public async Task BuildAndGenerateSdkAsync_SelectedLegacyAppHost_UsesLegacyLayoutWhenModernSiblingExists()
    {
        var legacyAppHostPath = Path.Combine(_workspace.WorkspaceRoot.FullName, LegacyTypeScriptAppHost.LegacyAppHostFileName);
        await File.WriteAllTextAsync(legacyAppHostPath, "import { aspire } from './.modules/aspire.js';");
        await File.WriteAllTextAsync(
            Path.Combine(_workspace.WorkspaceRoot.FullName, LegacyTypeScriptAppHost.ModernAppHostFileName),
            "import { aspire } from './.aspire/modules/aspire.mjs';");

        var projectFactory = new TestAppHostServerProjectFactory
        {
            CreateAsyncCallback = (path, _) =>
                Task.FromResult<IAppHostServerProject>(new FakeSucceedingAppHostServerProject(path))
        };
        var interactionService = new TestInteractionService();
        var project = CreateGuestAppHostProject(
            interactionService: interactionService,
            appHostServerProjectFactory: projectFactory,
            serverSessionFactory: new FakeAppHostServerSessionFactory());

        var success = await project.BuildAndGenerateSdkAsync(
            new FileInfo(legacyAppHostPath),
            updateDependencies: false,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(success);
        Assert.Equal(legacyAppHostPath, projectFactory.AppHostFile?.FullName);
        Assert.True(Directory.Exists(Path.Combine(
            _workspace.WorkspaceRoot.FullName,
            LanguageInfo.LegacyGeneratedFolderName)));
        Assert.False(Directory.Exists(Path.Combine(
            _workspace.WorkspaceRoot.FullName,
            LanguageInfo.GeneratedFolderName)));
        Assert.Contains(
            interactionService.DisplayedMessages,
            message => Markup.Remove(message.Message) == ErrorStrings.LegacyTypeScriptAppHostWarning);
    }

    /// <summary>
    /// Regression test for issue #17077: <c>aspire update</c> must not leave
    /// <c>aspire.config.json</c> advanced to newer package versions when guest SDK
    /// regeneration fails.
    /// </summary>
    /// <remarks>
    /// The test drives <see cref="GuestAppHostProject.UpdatePackagesAsync"/> through the
    /// code path that detects updates, then expects the call to throw from
    /// <c>BuildAndGenerateSdkAsync</c> because <see cref="TestAppHostServerProjectFactory.CreateAsync(string, CancellationToken)"/>
    /// throws. The on-disk config should still contain the original versions.
    /// </remarks>
    [Fact]
    public async Task UpdatePackagesAsync_WhenRegenerationFails_DoesNotMutateConfig()
    {
        var configPath = Path.Combine(_workspace.WorkspaceRoot.FullName, AspireConfigFile.FileName);
        await File.WriteAllTextAsync(configPath, """
            {
              "sdk": { "version": "1.0.0" },
              "packages": { "Aspire.Hosting": "1.0.0" }
            }
            """);

        var appHostPath = Path.Combine(_workspace.WorkspaceRoot.FullName, "apphost.ts");
        await File.WriteAllTextAsync(appHostPath, "// test apphost");

        var fakeCache = new FakeNuGetPackageCache
        {
            GetPackagesAsyncCallback = (_, packageId, _, _, _, _, _) =>
                Task.FromResult<IEnumerable<Aspire.Shared.NuGetPackageCli>>(
                [
                    new Aspire.Shared.NuGetPackageCli { Id = packageId, Version = "2.0.0", Source = "test" }
                ])
        };

        var implicitChannel = PackageChannel.CreateImplicitChannel(fakeCache, new TestFeatures(), NullLogger.Instance);

        var interactionService = new TestInteractionService
        {
            ConfirmCallback = (_, _) => true
        };

        var project = CreateGuestAppHostProject(
            interactionService: interactionService,
            identityChannel: "pr-99999");

        var additionalStepApplied = false;
        var context = new UpdatePackagesContext
        {
            HasExplicitChannel = false,
            AppHostFile = new FileInfo(appHostPath),
            Channel = implicitChannel,
            ConfirmBinding = PromptBinding.CreateDefault<bool>(false),
            NuGetConfigDirBinding = PromptBinding.CreateDefault<string?>(null),
            AdditionalUpdateSteps =
            [
                CreateRepositoryToolUpdateStep(() =>
                {
                    additionalStepApplied = true;
                    return Task.CompletedTask;
                })
            ]
        };

        await Assert.ThrowsAnyAsync<Exception>(
            () => project.UpdatePackagesAsync(context, CancellationToken.None));

        var reloaded = AspireConfigFile.Load(_workspace.WorkspaceRoot.FullName);
        Assert.NotNull(reloaded);
        Assert.Equal("1.0.0", reloaded.SdkVersion);
        Assert.NotNull(reloaded.Packages);
        Assert.Equal(IntegrationSource.Nuget, reloaded.Packages["Aspire.Hosting"].Source);
        Assert.Equal("1.0.0", reloaded.Packages["Aspire.Hosting"].Version);
        Assert.Null(reloaded.Channel);
        Assert.False(additionalStepApplied);
    }

    [Fact]
    public async Task UpdatePackagesAsync_AppliesRepositoryToolStepAfterRegenerationAndConfigSave()
    {
        var configPath = Path.Combine(_workspace.WorkspaceRoot.FullName, AspireConfigFile.FileName);
        await File.WriteAllTextAsync(configPath, """
            {
              "sdk": { "version": "1.0.0" },
              "packages": { "Aspire.Hosting": "1.0.0" }
            }
            """);
        var originalConfig = await File.ReadAllBytesAsync(configPath);
        var appHostPath = Path.Combine(_workspace.WorkspaceRoot.FullName, "apphost.ts");
        await File.WriteAllTextAsync(appHostPath, "// test apphost");
        await File.WriteAllTextAsync(
            Path.Combine(_workspace.WorkspaceRoot.FullName, "apphost.mts"),
            "// another valid AppHost that must not replace the command target");
        var installScriptPath = Path.Combine(_workspace.WorkspaceRoot.FullName, OperatingSystem.IsWindows() ? "install.cmd" : "install.sh");
        await File.WriteAllTextAsync(installScriptPath, OperatingSystem.IsWindows()
            ? "@echo off\r\ncopy /y package.after-install.json package.json >nul\r\nif errorlevel 1 exit /b 1\r\necho installed> install.marker\r\n"
            : "cp package.after-install.json package.json && printf installed > install.marker\n");
        var installMarkerPath = Path.Combine(_workspace.WorkspaceRoot.FullName, "install.marker");
        var runtimeSpec = new RuntimeSpec
        {
            Language = "test/runtime",
            DisplayName = "Test runtime",
            CodeGenLanguage = "TypeScript",
            DetectionPatterns = ["apphost.mts", "apphost.ts"],
            Execute = new CommandSpec { Command = "unused", Args = [] },
            InstallDependencies = new CommandSpec
            {
                Command = OperatingSystem.IsWindows() ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : "/bin/sh",
                Args = OperatingSystem.IsWindows() ? ["/d", "/c", installScriptPath] : [installScriptPath]
            }
        };
        var events = new List<string>();
        var session = new FakeAppHostServerSession(new FakeAppHostRpcClient { RuntimeSpec = runtimeSpec })
        {
            StartAsyncCallback = async () =>
            {
                Assert.Equal(originalConfig, await File.ReadAllBytesAsync(configPath));
                events.Add("regenerate");
            }
        };
        var interaction = new TestInteractionService();
        _workspace.CreateDirectory(".git");
        var manifestPath = Path.Combine(_workspace.WorkspaceRoot.FullName, "package.json");
        const string originalManifest = """{"name":"app","devDependencies":{"@microsoft/aspire-cli":"1.0.0"},"scripts":{"start":"aspire run"}}""";
        const string installedManifest = """{"name":"app","devDependencies":{"@microsoft/aspire-cli":"1.0.0"},"scripts":{"start":"aspire run","build":"tsc"},"custom":"preserve install changes"}""";
        await File.WriteAllTextAsync(manifestPath, originalManifest);
        await File.WriteAllTextAsync(Path.Combine(_workspace.WorkspaceRoot.FullName, "package.after-install.json"), installedManifest);
        var npm = new FakeNpmRunner
        {
            ResolvePackageAsyncCallback = (_, _, _) => Task.FromResult<NpmPackageInfo?>(new() { Version = SemVersion.Parse("2.0.0") })
        };
        var repositoryUpdater = new RepositoryToolUpdater(npm, interaction, NullLogger<RepositoryToolUpdater>.Instance);
        var manifests = await repositoryUpdater.FindManifestsAsync(_workspace.WorkspaceRoot, CancellationToken.None);
        var channel = CreateGuestUpdateChannel("2.0.0", explicitChannel: false);
        var repositoryStep = await repositoryUpdater.GetUpdateStepAsync(manifests, channel, CancellationToken.None);
        Assert.NotNull(repositoryStep);
        interaction.ConfirmCallback = (_, _) =>
        {
            Assert.Equal(
                ["Aspire SDK 1.0.0 to 2.0.0", "Aspire.Hosting 1.0.0 to 2.0.0", Markup.Remove(repositoryStep.GetFormattedDisplayText())],
                interaction.DisplayedMessages.Select(message => Markup.Remove(message.Message)));
            events.Add("confirm");
            return true;
        };
        var factory = new TestAppHostServerProjectFactory
        {
            CreateAsyncCallback = (path, _) => Task.FromResult<IAppHostServerProject>(new FakeSucceedingAppHostServerProject(path))
        };
        var project = CreateGuestAppHostProject(
            interactionService: interaction,
            appHostServerProjectFactory: factory,
            serverSessionFactory: new FakeAppHostServerSessionFactory { Session = session },
            languageId: "test/runtime");
        var context = new UpdatePackagesContext
        {
            HasExplicitChannel = false,
            AppHostFile = new FileInfo(appHostPath),
            Channel = channel,
            ConfirmBinding = PromptBinding.CreateDefault(false),
            NuGetConfigDirBinding = PromptBinding.CreateDefault<string?>(null),
            AdditionalUpdateSteps =
            [
                repositoryStep with
                {
                    Callback = async () =>
                    {
                        Assert.Equal("installed", (await File.ReadAllTextAsync(installMarkerPath)).Trim());
                        Assert.Equal(0, session.TryGetServerExitCode());
                        var savedConfig = AspireConfigFile.Load(_workspace.WorkspaceRoot.FullName);
                        Assert.NotNull(savedConfig);
                        Assert.Equal("2.0.0", savedConfig.SdkVersion);
                        Assert.Equal(IntegrationSource.Nuget, savedConfig.Packages?["Aspire.Hosting"].Source);
                        Assert.Equal("2.0.0", savedConfig.Packages?["Aspire.Hosting"].Version);
                        Assert.Equal(installedManifest, await File.ReadAllTextAsync(manifestPath));
                        await repositoryStep.Callback();
                        events.Add("apply");
                    }
                }
            ]
        };

        var result = await project.UpdatePackagesAsync(context, CancellationToken.None);

        Assert.True(result.UpdatesApplied);
        Assert.Equal(appHostPath, factory.AppHostFile?.FullName);
        Assert.Equal(["confirm", "regenerate", "apply"], events);
        var updatedManifest = JsonNode.Parse(await File.ReadAllTextAsync(manifestPath))!;
        var expectedManifest = JsonNode.Parse(installedManifest)!;
        expectedManifest["devDependencies"]!["@microsoft/aspire-cli"] = "2.0.0";
        Assert.True(JsonNode.DeepEquals(expectedManifest, updatedManifest));
        Assert.Single(interaction.BooleanPromptCalls);
        Assert.Equal(
            [UpdateCommandStrings.RepositoryToolsUpdated, UpdateCommandStrings.UpdateSuccessfulMessage],
            interaction.DisplayedSuccess);
    }

    [Fact]
    public async Task UpdatePackagesAsync_UnsuccessfulRegenerationDoesNotApplyAdditionalSteps()
    {
        var configPath = Path.Combine(_workspace.WorkspaceRoot.FullName, AspireConfigFile.FileName);
        await File.WriteAllTextAsync(configPath, """
            {
              "sdk": { "version": "1.0.0" },
              "packages": { "Aspire.Hosting": "1.0.0" }
            }
            """);
        var originalConfig = await File.ReadAllBytesAsync(configPath);
        var appHostPath = Path.Combine(_workspace.WorkspaceRoot.FullName, "apphost.ts");
        await File.WriteAllTextAsync(appHostPath, "// test apphost");
        var interaction = new TestInteractionService { ConfirmCallback = (_, _) => true };
        var factory = new TestAppHostServerProjectFactory
        {
            CreateAsyncCallback = (path, _) => Task.FromResult<IAppHostServerProject>(new FakeFailingAppHostServerProject(path))
        };
        var project = CreateGuestAppHostProject(interactionService: interaction, appHostServerProjectFactory: factory);
        var additionalStepApplied = false;
        var context = new UpdatePackagesContext
        {
            HasExplicitChannel = false,
            AppHostFile = new FileInfo(appHostPath),
            Channel = CreateGuestUpdateChannel("2.0.0", explicitChannel: true),
            ConfirmBinding = PromptBinding.CreateDefault(false),
            NuGetConfigDirBinding = PromptBinding.CreateDefault<string?>(null),
            AdditionalUpdateSteps =
            [
                CreateRepositoryToolUpdateStep(() =>
                {
                    additionalStepApplied = true;
                    return Task.CompletedTask;
                })
            ]
        };

        var failure = await Assert.ThrowsAsync<ProjectUpdaterException>(() =>
            project.UpdatePackagesAsync(context, CancellationToken.None));

        Assert.Contains(appHostPath, failure.Message);
        Assert.False(additionalStepApplied);
        Assert.Equal(originalConfig, await File.ReadAllBytesAsync(configPath));
        Assert.Empty(interaction.DisplayedSuccess);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UpdatePackagesAsync_DecliningAdditionalStepsDoesNotMutateConfig(bool projectUpdate)
    {
        var configPath = Path.Combine(_workspace.WorkspaceRoot.FullName, AspireConfigFile.FileName);
        await File.WriteAllTextAsync(configPath, """
            {
              "sdk": { "version": "1.0.0" },
              "packages": { "Aspire.Hosting": "1.0.0" }
            }
            """);
        var originalConfig = await File.ReadAllBytesAsync(configPath);
        var appHostPath = Path.Combine(_workspace.WorkspaceRoot.FullName, "apphost.ts");
        await File.WriteAllTextAsync(appHostPath, "// test apphost");
        var interaction = new TestInteractionService { ConfirmCallback = (_, _) => false };
        var factory = new TestAppHostServerProjectFactory
        {
            CreateAsyncCallback = (_, _) => throw new InvalidOperationException("Declined updates must not regenerate or install dependencies.")
        };
        var project = CreateGuestAppHostProject(interactionService: interaction, appHostServerProjectFactory: factory);
        var additionalStepApplied = false;
        var context = new UpdatePackagesContext
        {
            HasExplicitChannel = false,
            AppHostFile = new FileInfo(appHostPath),
            Channel = CreateGuestUpdateChannel(projectUpdate ? "2.0.0" : "1.0.0", explicitChannel: true),
            ConfirmBinding = PromptBinding.CreateDefault(true),
            NuGetConfigDirBinding = PromptBinding.CreateDefault<string?>(null),
            AdditionalUpdateSteps =
            [
                CreateRepositoryToolUpdateStep(() =>
                {
                    additionalStepApplied = true;
                    return Task.CompletedTask;
                })
            ]
        };

        var result = await project.UpdatePackagesAsync(context, CancellationToken.None);

        Assert.False(result.UpdatesApplied);
        Assert.False(additionalStepApplied);
        Assert.Equal(originalConfig, await File.ReadAllBytesAsync(configPath));
        Assert.Single(interaction.BooleanPromptCalls);
        Assert.Empty(interaction.DisplayedSuccess);
    }

    [Fact]
    public async Task UpdatePackagesAsync_UpToDateProjectAppliesAdditionalStepsWithoutRegeneration()
    {
        var configPath = Path.Combine(_workspace.WorkspaceRoot.FullName, AspireConfigFile.FileName);
        await File.WriteAllTextAsync(configPath, """
            {
              "sdk": { "version": "1.0.0" },
              "packages": { "Aspire.Hosting": "1.0.0" }
            }
            """);
        var originalConfig = await File.ReadAllBytesAsync(configPath);
        var appHostPath = Path.Combine(_workspace.WorkspaceRoot.FullName, "apphost.ts");
        await File.WriteAllTextAsync(appHostPath, "// test apphost");
        var interaction = new TestInteractionService();
        interaction.ConfirmCallback = (_, _) =>
        {
            Assert.Equal("@microsoft/aspire-cli 1.0.0 to 2.0.0", Markup.Remove(Assert.Single(interaction.DisplayedMessages).Message));
            return true;
        };
        var factory = new TestAppHostServerProjectFactory
        {
            CreateAsyncCallback = (_, _) => throw new InvalidOperationException("Tool-only updates must not regenerate or install dependencies.")
        };
        var project = CreateGuestAppHostProject(interactionService: interaction, appHostServerProjectFactory: factory);
        var additionalStepCalls = 0;
        var context = new UpdatePackagesContext
        {
            HasExplicitChannel = false,
            AppHostFile = new FileInfo(appHostPath),
            Channel = CreateGuestUpdateChannel("1.0.0", explicitChannel: false),
            ConfirmBinding = PromptBinding.CreateDefault(false),
            NuGetConfigDirBinding = PromptBinding.CreateDefault<string?>(null),
            AdditionalUpdateSteps =
            [
                CreateRepositoryToolUpdateStep(async () =>
                {
                    Assert.Equal(originalConfig, await File.ReadAllBytesAsync(configPath));
                    additionalStepCalls++;
                })
            ]
        };

        var result = await project.UpdatePackagesAsync(context, CancellationToken.None);

        Assert.True(result.UpdatesApplied);
        Assert.Equal(1, additionalStepCalls);
        Assert.Equal(originalConfig, await File.ReadAllBytesAsync(configPath));
        Assert.Single(interaction.BooleanPromptCalls);
        Assert.Single(interaction.DisplayedMessages);
        Assert.Single(interaction.DisplayedSuccess);
    }

    [Fact]
    public async Task UpdatePackagesAsync_WhenPackageProgressReportingFails_PropagatesException()
    {
        var configPath = Path.Combine(_workspace.WorkspaceRoot.FullName, AspireConfigFile.FileName);
        await File.WriteAllTextAsync(configPath, """
            {
              "sdk": { "version": "1.0.0" },
              "packages": { "Aspire.Hosting": "1.0.0" }
            }
            """);
        var appHostPath = Path.Combine(_workspace.WorkspaceRoot.FullName, "apphost.ts");
        await File.WriteAllTextAsync(appHostPath, "// test apphost");
        var progressFailure = new InvalidOperationException("Package progress reporting failed.");
        var packageStatus = string.Format(System.Globalization.CultureInfo.CurrentCulture, UpdateCommandStrings.CheckingPackageFormat, "Aspire.Hosting");
        var interaction = new TestInteractionService
        {
            ShowDynamicStatusCallback = status =>
            {
                if (status == packageStatus)
                {
                    throw progressFailure;
                }
            }
        };
        var project = CreateGuestAppHostProject(interactionService: interaction);
        var context = new UpdatePackagesContext
        {
            HasExplicitChannel = false,
            AppHostFile = new FileInfo(appHostPath),
            Channel = CreateGuestUpdateChannel("1.0.0", explicitChannel: false),
            ConfirmBinding = PromptBinding.CreateDefault(false),
            NuGetConfigDirBinding = PromptBinding.CreateDefault<string?>(null),
        };

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => project.UpdatePackagesAsync(context, CancellationToken.None));

        Assert.Same(progressFailure, exception);
    }

    [Fact]
    public async Task AddPackageAsync_WhenRegenerationFails_DoesNotMutateConfig()
    {
        var configPath = Path.Combine(_workspace.WorkspaceRoot.FullName, AspireConfigFile.FileName);
        await File.WriteAllTextAsync(configPath, """
            {
              "sdk": { "version": "1.0.0" },
              "packages": { "Aspire.Hosting": "1.0.0" }
            }
            """);

        var appHostPath = Path.Combine(_workspace.WorkspaceRoot.FullName, "apphost.ts");
        await File.WriteAllTextAsync(appHostPath, "// test apphost");

        var factory = new TestAppHostServerProjectFactory
        {
            CreateAsyncCallback = (appPath, _) =>
                Task.FromResult<IAppHostServerProject>(new FakeFailingAppHostServerProject(appPath))
        };

        var project = CreateGuestAppHostProject(appHostServerProjectFactory: factory);

        var result = await project.AddPackageAsync(
            new AddPackageContext
            {
                AppHostFile = new FileInfo(appHostPath),
                PackageId = "Aspire.Hosting.Redis",
                PackageVersion = "2.0.0",
            },
            CancellationToken.None);

        Assert.False(result);

        var reloaded = AspireConfigFile.Load(_workspace.WorkspaceRoot.FullName);
        Assert.NotNull(reloaded);
        Assert.Equal("1.0.0", reloaded.SdkVersion);
        Assert.NotNull(reloaded.Packages);
        Assert.Equal(IntegrationSource.Nuget, reloaded.Packages["Aspire.Hosting"].Source);
        Assert.Equal("1.0.0", reloaded.Packages["Aspire.Hosting"].Version);
        Assert.False(reloaded.Packages.ContainsKey("Aspire.Hosting.Redis"));
    }

    [Fact]
    public async Task AddPackageAsync_PassesSelectedRestorePolicyToAppHostServer()
    {
        var configPath = Path.Combine(_workspace.WorkspaceRoot.FullName, AspireConfigFile.FileName);
        await File.WriteAllTextAsync(configPath, """
            {
              "channel": "staging",
              "sdk": { "version": "1.0.0" },
              "packages": { "Aspire.Hosting": "1.0.0" }
            }
            """);

        var appHostPath = Path.Combine(_workspace.WorkspaceRoot.FullName, "apphost.ts");
        await File.WriteAllTextAsync(appHostPath, "// test apphost");

        var serverProject = new FakeSucceedingAppHostServerProject(_workspace.WorkspaceRoot.FullName);
        var factory = new TestAppHostServerProjectFactory
        {
            CreateAsyncCallback = (_, _) => Task.FromResult<IAppHostServerProject>(serverProject)
        };
        var project = CreateGuestAppHostProject(
            appHostServerProjectFactory: factory,
            serverSessionFactory: new FakeAppHostServerSessionFactory());

        const string requestedChannel = "pr-12345";
        const string sourceOverride = "/tmp/aspire-pr-hive/packages";
        const string sourcePackagePattern = "Aspire.Hosting.Redis";
        var result = await project.AddPackageAsync(
            new AddPackageContext
            {
                AppHostFile = new FileInfo(appHostPath),
                PackageId = "Aspire.Hosting.Redis",
                PackageVersion = "2.0.0",
                RequestedChannel = requestedChannel,
                Source = sourceOverride,
                SourcePackagePattern = sourcePackagePattern
            },
            CancellationToken.None);

        Assert.True(result);
        Assert.Equal(requestedChannel, serverProject.RequestedChannel);
        Assert.Equal(sourceOverride, serverProject.PackageSourceOverride);
        Assert.Equal(sourcePackagePattern, serverProject.PackageSourceOverridePattern);

        var reloaded = AspireConfigFile.Load(_workspace.WorkspaceRoot.FullName);
        Assert.NotNull(reloaded);
        Assert.Equal(PackageChannelNames.Staging, reloaded.Channel);
        Assert.Equal("2.0.0", reloaded.Packages?["Aspire.Hosting.Redis"].Version);
    }

    [Fact]
    public async Task AddPackageAsync_ExactSourceOverrideUsesPersistedChannel()
    {
        var configPath = Path.Combine(_workspace.WorkspaceRoot.FullName, AspireConfigFile.FileName);
        await File.WriteAllTextAsync(configPath, """
            {
              "channel": "staging",
              "sdk": { "version": "1.0.0" },
              "packages": { "Aspire.Hosting": "1.0.0" }
            }
            """);

        var appHostPath = Path.Combine(_workspace.WorkspaceRoot.FullName, "apphost.ts");
        await File.WriteAllTextAsync(appHostPath, "// test apphost");

        var serverProject = new FakeSucceedingAppHostServerProject(_workspace.WorkspaceRoot.FullName);
        var factory = new TestAppHostServerProjectFactory
        {
            CreateAsyncCallback = (_, _) => Task.FromResult<IAppHostServerProject>(serverProject)
        };
        var project = CreateGuestAppHostProject(
            appHostServerProjectFactory: factory,
            serverSessionFactory: new FakeAppHostServerSessionFactory());

        const string packageId = "CommunityToolkit.Aspire.Hosting.Redis";
        const string sourceOverride = "https://example.invalid/community";
        var result = await project.AddPackageAsync(
            new AddPackageContext
            {
                AppHostFile = new FileInfo(appHostPath),
                PackageId = packageId,
                PackageVersion = "2.0.0",
                Source = sourceOverride,
                SourcePackagePattern = packageId
            },
            CancellationToken.None);

        Assert.True(result);
        Assert.Equal(PackageChannelNames.Staging, serverProject.RequestedChannel);
        Assert.Equal(sourceOverride, serverProject.PackageSourceOverride);
        Assert.Equal(packageId, serverProject.PackageSourceOverridePattern);
    }

    [Fact]
    public async Task FindAndStopRunningInstanceAsync_CleansUpDeadPidSocketAndReturnsNoRunningInstance()
    {
        var appHostPath = Path.Combine(_workspace.WorkspaceRoot.FullName, "apphost.ts");
        await File.WriteAllTextAsync(appHostPath, "// test apphost");

        var factory = new TestAppHostServerProjectFactory
        {
            CreateAsyncCallback = (_, _) =>
                throw new InvalidOperationException("Instance discovery must not acquire a server or bundle lease.")
        };

        var project = CreateGuestAppHostProject(appHostServerProjectFactory: factory);
        var socketPath = CreateMatchingSocketFile(_workspace.WorkspaceRoot.FullName, int.MaxValue - 1);

        var result = await project.FindAndStopRunningInstanceAsync(
            new FileInfo(appHostPath),
            _workspace.WorkspaceRoot,
            CancellationToken.None);

        Assert.Equal(RunningInstanceResult.NoRunningInstance, result);
        Assert.False(File.Exists(socketPath));
    }

    [Fact]
    public async Task FindAndStopRunningInstanceAsync_UsesFactoryIdentityWithoutCreatingAServer()
    {
        var appHostPath = Path.Combine(_workspace.WorkspaceRoot.FullName, "apphost.mts");
        await File.WriteAllTextAsync(appHostPath, "// test apphost");
        var identity = Path.Combine(_workspace.WorkspaceRoot.FullName, "server", "AppHostServer.csproj");
        var factory = new TestAppHostServerProjectFactory
        {
            GetInstanceIdentifierCallback = _ => identity,
            CreateAsyncCallback = (_, _) =>
                throw new InvalidOperationException("Instance discovery must not acquire a server or bundle lease.")
        };
        var project = CreateGuestAppHostProject(appHostServerProjectFactory: factory);
        var socketPath = CreateMatchingSocketFile(identity, int.MaxValue - 1);

        var result = await project.FindAndStopRunningInstanceAsync(
            new FileInfo(appHostPath), _workspace.WorkspaceRoot, TestContext.Current.CancellationToken);

        Assert.Equal(RunningInstanceResult.NoRunningInstance, result);
        Assert.False(File.Exists(socketPath));
    }

    [Fact]
    public async Task UpdatePackagesAsync_ExplicitStableChannel_WhenRegenerationFails_DoesNotMutateConfig()
    {
        var configPath = Path.Combine(_workspace.WorkspaceRoot.FullName, AspireConfigFile.FileName);
        await File.WriteAllTextAsync(configPath, """
            {
              "sdk": { "version": "1.0.0" },
              "channel": "staging",
              "packages": { "Aspire.Hosting": "1.0.0" }
            }
            """);

        var appHostPath = Path.Combine(_workspace.WorkspaceRoot.FullName, "apphost.ts");
        await File.WriteAllTextAsync(appHostPath, "// test apphost");

        var stableCache = new FakeNuGetPackageCache
        {
            GetPackagesAsyncCallback = (_, packageId, _, _, _, _, _) =>
                Task.FromResult<IEnumerable<Aspire.Shared.NuGetPackageCli>>(
                [
                    new Aspire.Shared.NuGetPackageCli { Id = packageId, Version = "2.0.0", Source = "stable" }
                ])
        };

        var stableChannel = PackageChannel.CreateExplicitChannel(
            PackageChannelNames.Stable,
            PackageChannelQuality.Both,
            [new PackageMapping("Aspire.*", "stable")],
            stableCache,
            features: new TestFeatures(), NullLogger.Instance);

        var interactionService = new TestInteractionService
        {
            ConfirmCallback = (_, _) => true
        };

        var serverProject = new FakeFailingAppHostServerProject(_workspace.WorkspaceRoot.FullName);
        var factory = new TestAppHostServerProjectFactory
        {
            CreateAsyncCallback = (_, _) => Task.FromResult<IAppHostServerProject>(serverProject)
        };
        var project = CreateGuestAppHostProject(
            interactionService: interactionService,
            appHostServerProjectFactory: factory);

        var context = new UpdatePackagesContext
        {
            HasExplicitChannel = false,
            AppHostFile = new FileInfo(appHostPath),
            Channel = stableChannel,
            ConfirmBinding = PromptBinding.CreateDefault<bool>(false),
            NuGetConfigDirBinding = PromptBinding.CreateDefault<string?>(null),
        };

        var failure = await Assert.ThrowsAsync<ProjectUpdaterException>(() =>
            project.UpdatePackagesAsync(context, CancellationToken.None));

        Assert.Contains(appHostPath, failure.Message);
        Assert.Equal(PackageChannelNames.Stable, serverProject.RequestedChannel);
        var reloaded = AspireConfigFile.Load(_workspace.WorkspaceRoot.FullName);
        Assert.NotNull(reloaded);
        Assert.Equal(PackageChannelNames.Staging, reloaded.Channel);
        Assert.Equal("1.0.0", reloaded.SdkVersion);
        Assert.Equal(IntegrationSource.Nuget, reloaded.Packages?["Aspire.Hosting"].Source);
        Assert.Equal("1.0.0", reloaded.Packages?["Aspire.Hosting"].Version);
    }

    [Fact]
    public async Task UpdatePackagesAsync_ExplicitStagingChannel_WhenRegenerationFails_DoesNotMutateConfig()
    {
        var configPath = Path.Combine(_workspace.WorkspaceRoot.FullName, AspireConfigFile.FileName);
        await File.WriteAllTextAsync(configPath, """
            {
              "sdk": { "version": "1.0.0" },
              "packages": { "Aspire.Hosting": "1.0.0" }
            }
            """);

        var appHostPath = Path.Combine(_workspace.WorkspaceRoot.FullName, "apphost.ts");
        await File.WriteAllTextAsync(appHostPath, "// test apphost");

        var stagingCache = new FakeNuGetPackageCache
        {
            GetPackagesAsyncCallback = (_, packageId, _, _, _, _, _) =>
                Task.FromResult<IEnumerable<Aspire.Shared.NuGetPackageCli>>(
                [
                    new Aspire.Shared.NuGetPackageCli { Id = packageId, Version = "2.0.0", Source = "staging" }
                ])
        };

        var stagingChannel = PackageChannel.CreateExplicitChannel(
            PackageChannelNames.Staging,
            PackageChannelQuality.Both,
            [new PackageMapping("Aspire*", "staging")],
            stagingCache,
            features: new TestFeatures(), NullLogger.Instance);

        var interactionService = new TestInteractionService
        {
            ConfirmCallback = (_, _) => true
        };

        var project = CreateGuestAppHostProject(interactionService: interactionService);

        var context = new UpdatePackagesContext
        {
            HasExplicitChannel = false,
            AppHostFile = new FileInfo(appHostPath),
            Channel = stagingChannel,
            ConfirmBinding = PromptBinding.CreateDefault<bool>(false),
            NuGetConfigDirBinding = PromptBinding.CreateDefault<string?>(null),
        };

        await Assert.ThrowsAnyAsync<Exception>(
            () => project.UpdatePackagesAsync(context, CancellationToken.None));

        var reloaded = AspireConfigFile.Load(_workspace.WorkspaceRoot.FullName);
        Assert.NotNull(reloaded);
        Assert.Null(reloaded.Channel);
        Assert.Equal("1.0.0", reloaded.SdkVersion);
        Assert.Equal(IntegrationSource.Nuget, reloaded.Packages?["Aspire.Hosting"].Source);
        Assert.Equal("1.0.0", reloaded.Packages?["Aspire.Hosting"].Version);
    }

    [Fact]
    public async Task UpdatePackagesAsync_ExplicitStableChannel_ClearsPreviousChannelWhenProjectIsUpToDate()
    {
        var configPath = Path.Combine(_workspace.WorkspaceRoot.FullName, AspireConfigFile.FileName);
        await File.WriteAllTextAsync(configPath, """
            {
              "sdk": { "version": "2.0.0" },
              "channel": "staging",
              "packages": { "Aspire.Hosting": "2.0.0" }
            }
            """);

        var appHostPath = Path.Combine(_workspace.WorkspaceRoot.FullName, "apphost.ts");
        await File.WriteAllTextAsync(appHostPath, "// test apphost");

        var stableCache = new FakeNuGetPackageCache
        {
            GetPackagesAsyncCallback = (_, packageId, _, _, _, _, _) =>
                Task.FromResult<IEnumerable<Aspire.Shared.NuGetPackageCli>>(
                [
                    new Aspire.Shared.NuGetPackageCli { Id = packageId, Version = "2.0.0", Source = "stable" }
                ])
        };

        var stableChannel = PackageChannel.CreateExplicitChannel(
            PackageChannelNames.Stable,
            PackageChannelQuality.Both,
            [new PackageMapping("Aspire.*", "stable")],
            stableCache,
            features: new TestFeatures(), NullLogger.Instance);

        var serverProject = new FakeSucceedingAppHostServerProject(_workspace.WorkspaceRoot.FullName);
        var factory = new TestAppHostServerProjectFactory
        {
            CreateAsyncCallback = (_, _) => Task.FromResult<IAppHostServerProject>(serverProject)
        };
        var project = CreateGuestAppHostProject(
            appHostServerProjectFactory: factory,
            serverSessionFactory: new FakeAppHostServerSessionFactory());

        var context = new UpdatePackagesContext
        {
            HasExplicitChannel = false,
            AppHostFile = new FileInfo(appHostPath),
            Channel = stableChannel,
            ConfirmBinding = PromptBinding.CreateDefault<bool>(false),
            NuGetConfigDirBinding = PromptBinding.CreateDefault<string?>(null),
        };

        var result = await project.UpdatePackagesAsync(context, CancellationToken.None);

        Assert.True(result.UpdatesApplied);
        Assert.Equal(PackageChannelNames.Stable, serverProject.RequestedChannel);
        var reloaded = AspireConfigFile.Load(_workspace.WorkspaceRoot.FullName);
        Assert.NotNull(reloaded);
        Assert.Null(reloaded.Channel);
        Assert.Equal("2.0.0", reloaded.SdkVersion);
        Assert.Equal("2.0.0", reloaded.Packages?["Aspire.Hosting"].Version);
    }

    [Fact]
    public async Task UpdatePackagesAsync_ExplicitStableChannel_WhenOnlyPolicyChangesAndRegenerationFails_DoesNotClearPreviousChannel()
    {
        var configPath = Path.Combine(_workspace.WorkspaceRoot.FullName, AspireConfigFile.FileName);
        await File.WriteAllTextAsync(configPath, """
            {
              "sdk": { "version": "2.0.0" },
              "channel": "staging",
              "packages": { "Aspire.Hosting": "2.0.0" }
            }
            """);

        var appHostPath = Path.Combine(_workspace.WorkspaceRoot.FullName, "apphost.ts");
        await File.WriteAllTextAsync(appHostPath, "// test apphost");

        var stableCache = new FakeNuGetPackageCache
        {
            GetPackagesAsyncCallback = (_, packageId, _, _, _, _, _) =>
                Task.FromResult<IEnumerable<Aspire.Shared.NuGetPackageCli>>(
                [
                    new Aspire.Shared.NuGetPackageCli { Id = packageId, Version = "2.0.0", Source = "stable" }
                ])
        };
        var stableChannel = PackageChannel.CreateExplicitChannel(
            PackageChannelNames.Stable,
            PackageChannelQuality.Both,
            [new PackageMapping("Aspire.*", "stable")],
            stableCache,
            features: new TestFeatures(),
            NullLogger.Instance);
        var serverProject = new FakeFailingAppHostServerProject(_workspace.WorkspaceRoot.FullName);
        var factory = new TestAppHostServerProjectFactory
        {
            CreateAsyncCallback = (_, _) => Task.FromResult<IAppHostServerProject>(serverProject)
        };
        var project = CreateGuestAppHostProject(appHostServerProjectFactory: factory);
        var context = new UpdatePackagesContext
        {
            HasExplicitChannel = false,
            AppHostFile = new FileInfo(appHostPath),
            Channel = stableChannel,
            ConfirmBinding = PromptBinding.CreateDefault<bool>(false),
            NuGetConfigDirBinding = PromptBinding.CreateDefault<string?>(null),
        };

        var failure = await Assert.ThrowsAsync<ProjectUpdaterException>(() =>
            project.UpdatePackagesAsync(context, CancellationToken.None));

        Assert.Contains(appHostPath, failure.Message);
        Assert.Equal(PackageChannelNames.Stable, serverProject.RequestedChannel);
        var reloaded = AspireConfigFile.Load(_workspace.WorkspaceRoot.FullName);
        Assert.NotNull(reloaded);
        Assert.Equal(PackageChannelNames.Staging, reloaded.Channel);
        Assert.Equal("2.0.0", reloaded.SdkVersion);
        Assert.Equal("2.0.0", reloaded.Packages?["Aspire.Hosting"].Version);
    }

    [Fact]
    public async Task UpdatePackagesAsync_ExplicitStableChannel_WhenVersionDiscoveryFails_DoesNotClearPreviousChannel()
    {
        var configPath = Path.Combine(_workspace.WorkspaceRoot.FullName, AspireConfigFile.FileName);
        await File.WriteAllTextAsync(configPath, """
            {
              "sdk": { "version": "2.0.0" },
              "channel": "staging",
              "packages": { "Aspire.Hosting": "2.0.0" }
            }
            """);

        var appHostPath = Path.Combine(_workspace.WorkspaceRoot.FullName, "apphost.ts");
        await File.WriteAllTextAsync(appHostPath, "// test apphost");

        var stableCache = new FakeNuGetPackageCache
        {
            GetPackagesAsyncCallback = (_, _, _, _, _, _, _) =>
                throw new InvalidOperationException("Version discovery failed.")
        };
        var stableChannel = PackageChannel.CreateExplicitChannel(
            PackageChannelNames.Stable,
            PackageChannelQuality.Both,
            [new PackageMapping("Aspire.*", "stable")],
            stableCache,
            features: new TestFeatures(),
            NullLogger.Instance);
        var project = CreateGuestAppHostProject();
        var context = new UpdatePackagesContext
        {
            HasExplicitChannel = false,
            AppHostFile = new FileInfo(appHostPath),
            Channel = stableChannel,
            ConfirmBinding = PromptBinding.CreateDefault<bool>(false),
            NuGetConfigDirBinding = PromptBinding.CreateDefault<string?>(null),
        };

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => project.UpdatePackagesAsync(context, CancellationToken.None));

        var reloaded = AspireConfigFile.Load(_workspace.WorkspaceRoot.FullName);
        Assert.NotNull(reloaded);
        Assert.Equal(PackageChannelNames.Staging, reloaded.Channel);
        Assert.Equal("2.0.0", reloaded.SdkVersion);
        Assert.Equal(IntegrationSource.Nuget, reloaded.Packages?["Aspire.Hosting"].Source);
        Assert.Equal("2.0.0", reloaded.Packages?["Aspire.Hosting"].Version);
    }

    /// <summary>
    /// Regression test for the v3 channel refactor: <c>aspire run</c> must be a pure read
    /// for <c>aspire.config.json#channel</c>. A no-op rewrite (same value) or a silent
    /// identity-channel pin (when unset) on every invocation is not useful work and
    /// hides intent — the seed write at <c>aspire init</c> / scaffolding time and the
    /// explicit channel resolution in <c>aspire update</c> are the only legitimate
    /// channel-write paths.
    /// </summary>
    /// <remarks>
    /// The test seeds <c>aspire.config.json</c> with a known channel value, drives
    /// <see cref="GuestAppHostProject.RunAsync"/> past the channel-write site (via a
    /// fake <see cref="IAppHostServerProject"/> that returns a failed prepare result so
    /// <c>RunAsync</c> takes the early <c>FailedToBuildArtifacts</c> return), and then
    /// reloads <c>aspire.config.json</c> from disk to assert the on-disk channel is
    /// unchanged. The identity channel is set to a distinctive value
    /// (<c>pr-99999</c>) so any accidental identity pin would be detectable.
    /// </remarks>
    [Theory]
    [InlineData("stable")]
    [InlineData(null)]
    public async Task RunAsync_DoesNotMutateConfigChannel(string? seededChannel)
    {
        var configPath = Path.Combine(_workspace.WorkspaceRoot.FullName, AspireConfigFile.FileName);
        var seededJson = seededChannel is null
            ? """
              {
                "sdk": { "version": "1.0.0" },
                "packages": { "Aspire.Hosting": "1.0.0" }
              }
              """
            : $$"""
              {
                "sdk": { "version": "1.0.0" },
                "channel": "{{seededChannel}}",
                "packages": { "Aspire.Hosting": "1.0.0" }
              }
              """;
        await File.WriteAllTextAsync(configPath, seededJson);

        var appHostPath = Path.Combine(_workspace.WorkspaceRoot.FullName, "apphost.ts");
        await File.WriteAllTextAsync(appHostPath, "// test apphost");

        // Drive RunAsync past the (now-removed) channel-write site by returning a fake
        // apphost server whose PrepareAsync reports failure. RunAsync takes the early
        // FailedToBuildArtifacts return without touching the network or starting a server.
        var factory = new TestAppHostServerProjectFactory
        {
            CreateAsyncCallback = (path, _) =>
                Task.FromResult<IAppHostServerProject>(new FakeFailingAppHostServerProject(path))
        };

        var project = CreateGuestAppHostProject(
            identityChannel: "pr-99999",
            appHostServerProjectFactory: factory);

        var context = new AppHostProjectContext
        {
            AppHostFile = new FileInfo(appHostPath),
            WorkingDirectory = _workspace.WorkspaceRoot,
        };

        var exitCode = await project.RunAsync(context, CancellationToken.None);
        Assert.Equal(CliExitCodes.FailedToBuildArtifacts, exitCode);

        var reloaded = AspireConfigFile.Load(_workspace.WorkspaceRoot.FullName);
        Assert.NotNull(reloaded);
        // Pre-fix, RunAsync would have written `seededChannel ?? "pr-99999"` here on every
        // invocation. Post-fix, RunAsync is a pure read for the channel.
        Assert.Equal(seededChannel, reloaded.Channel);
    }

    [Theory]
    [InlineData(CliExitCodes.Success, "The AppHost server process exited")]
    [InlineData(42, "The AppHost server process exited unexpectedly with exit code 42")]
    [InlineData(null, "The AppHost server process exited unexpectedly")]
    public async Task StartBackchannelConnectionAsync_WhenGuestServerExitsBeforeBackchannelConnects_ReportsExitCodeWhenKnown(
        int? serverExitCode,
        string expectedMessage)
    {
        var backchannel = new TestAppHostBackchannel
        {
            ConnectAsyncCallback = (_, _) => throw new SocketException((int)SocketError.ConnectionRefused)
        };
        var project = CreateGuestAppHostProject(backchannel: backchannel);
        var serverSession = new FakeAppHostServerSession
        {
            ServerHasExited = true,
            ServerExitCode = serverExitCode
        };
        serverSession.Complete(serverExitCode ?? CliExitCodes.Success);
        var backchannelCompletionSource = new TaskCompletionSource<IAppHostCliBackchannel>(TaskCreationOptions.RunContinuationsAsynchronously);

        await InvokeStartBackchannelConnectionAsync(project, serverSession, backchannelCompletionSource);

        var exception = await Assert.ThrowsAsync<FailedToConnectBackchannelConnection>(
            () => backchannelCompletionSource.Task).DefaultTimeout();
        Assert.Equal(expectedMessage, exception.Message);
    }

    [Fact]
    public async Task StartBackchannelConnectionAsync_UsesConfiguredBackchannelTimeout()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [KnownConfigNames.CliBackchannelConnectTimeoutSeconds] = "0"
            })
            .Build();
        var backchannel = new TestAppHostBackchannel
        {
            ConnectAsyncCallback = (_, _) => throw new SocketException((int)SocketError.ConnectionRefused)
        };
        var project = CreateGuestAppHostProject(backchannel: backchannel, configuration: configuration);
        var serverSession = new FakeAppHostServerSession();
        var backchannelCompletionSource = new TaskCompletionSource<IAppHostCliBackchannel>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellationSource = new CancellationTokenSource(TimeSpan.FromSeconds(1));

        try
        {
            await InvokeStartBackchannelConnectionAsync(
                project,
                serverSession,
                backchannelCompletionSource,
                cancellationSource.Token);
        }
        catch (OperationCanceledException) when (cancellationSource.IsCancellationRequested)
        {
        }

        Assert.True(backchannelCompletionSource.Task.IsFaulted, "The configured immediate timeout should fault the guest backchannel wait before test cancellation.");
        var exception = await Assert.ThrowsAsync<TimeoutException>(() => backchannelCompletionSource.Task);
        Assert.Contains("after 0 seconds", exception.Message);
    }

    [Fact]
    public async Task RunAsync_PassesWorkloadIdToAppHostServerEnvironment()
    {
        const string image = "example.com/aspire-tunnel:configured";

        var appHostPath = Path.Combine(_workspace.WorkspaceRoot.FullName, "apphost.ts");
        await File.WriteAllTextAsync(appHostPath, "// test apphost");
        var appHostFile = new FileInfo(appHostPath);
        var expectedWorkloadId = AppHostWorkloadId.Create(appHostFile);

        var projectFactory = new TestAppHostServerProjectFactory
        {
            CreateAsyncCallback = (path, _) =>
                Task.FromResult<IAppHostServerProject>(new FakeSucceedingAppHostServerProject(path))
        };

        var serverSession = new FakeAppHostServerSession
        {
            GetRpcClientAsyncCallback = _ => Task.FromException<IAppHostRpcClient>(
                new InvalidOperationException("Stop after the server launch environment has been captured."))
        };
        var sessionFactory = new FakeAppHostServerSessionFactory
        {
            Session = serverSession
        };
        var project = CreateGuestAppHostProject(
            appHostServerProjectFactory: projectFactory,
            serverSessionFactory: sessionFactory,
            configuration: new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    [AspireConfigContainerTunnel.BaseImageConfigPath] = image
                })
                .Build());

        var context = new AppHostProjectContext
        {
            AppHostFile = appHostFile,
            WorkingDirectory = _workspace.WorkspaceRoot,
            Isolated = true,
            EnvironmentVariables = new Dictionary<string, string>
            {
                [KnownConfigNames.InteractivityEnabled] = "false"
            }
        };

        var exitCode = await project.RunAsync(context, CancellationToken.None);

        Assert.Equal(CliExitCodes.FailedToDotnetRunAppHost, exitCode);
        Assert.True(serverSession.StartAsyncCalled);
        Assert.NotNull(sessionFactory.CapturedEnvironmentVariables);
        Assert.Equal(expectedWorkloadId, sessionFactory.CapturedEnvironmentVariables[KnownConfigNames.DcpWorkloadId]);
        Assert.Equal(image, sessionFactory.CapturedEnvironmentVariables[KnownConfigNames.ContainerTunnelBaseImage]);
        Assert.Equal("true", sessionFactory.CapturedEnvironmentVariables["DcpPublisher__RandomizePorts"]);
        Assert.Equal("false", sessionFactory.CapturedEnvironmentVariables[KnownConfigNames.InteractivityEnabled]);
        Assert.False(sessionFactory.CapturedEnvironmentVariables.ContainsKey(KnownConfigNames.PersistPortsInIsolatedMode));
    }

    [Fact]
    public async Task RunAsync_NoRestoreSkipsGuestDependencyInstallation()
    {
        var root = _workspace.WorkspaceRoot;
        var appHostFile = new FileInfo(Path.Combine(root.FullName, "apphost.ts"));
        await File.WriteAllTextAsync(appHostFile.FullName, "// test apphost");
        var toolsDirectory = root.CreateSubdirectory("tools");
        ProcessTestHelpers.CreateScript(
            toolsDirectory,
            "npm",
            "printf installed > install-invoked.txt",
            "@echo off\r\necho installed > install-invoked.txt");
        var guestPath = ProcessTestHelpers.CreateScript(
            toolsDirectory,
            "guest-run",
            "printf started > guest-started.txt\nexit 23",
            "@echo off\r\necho started > guest-started.txt\r\nexit /b 23");
        var runtimeSpec = new RuntimeSpec
        {
            Language = "test/runtime",
            DisplayName = "Test",
            CodeGenLanguage = "Test",
            DetectionPatterns = ["apphost.ts"],
            Execute = new CommandSpec { Command = guestPath, Args = [] },
            InstallDependencies = new CommandSpec { Command = "npm", Args = ["install"] }
        };
        var sessionFactory = new FakeAppHostServerSessionFactory
        {
            Session = new FakeAppHostServerSession(new FakeAppHostRpcClient { RuntimeSpec = runtimeSpec })
        };
        var project = CreateGuestAppHostProject(
            appHostServerProjectFactory: new TestAppHostServerProjectFactory
            {
                CreateAsyncCallback = (path, _) =>
                    Task.FromResult<IAppHostServerProject>(new FakeSucceedingAppHostServerProject(path))
            },
            serverSessionFactory: sessionFactory);

        var result = await project.RunAsync(new AppHostProjectContext
        {
            AppHostFile = appHostFile,
            WorkingDirectory = root,
            NoRestore = true,
            EnvironmentVariables = new Dictionary<string, string>
            {
                ["PATH"] = toolsDirectory.FullName + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH")
            }
        }, TestContext.Current.CancellationToken);

        Assert.False(File.Exists(Path.Combine(root.FullName, "install-invoked.txt")));
        Assert.True(File.Exists(Path.Combine(root.FullName, "guest-started.txt")));
        Assert.NotEqual(0, result);
    }

    [Theory]
    [InlineData(false, 0, true)]
    [InlineData(true, 0, true)]
    [InlineData(false, 23, false)]
    [InlineData(true, 23, false)]
    public async Task BuildAndGenerateSdkAsync_UsesInstallIntentAndPropagatesFailure(bool updateDependencies, int npmExitCode, bool expectedSuccess)
    {
        await File.WriteAllTextAsync(Path.Combine(_workspace.Path, "package-lock.json"), "{}");
        var toolsDirectory = _workspace.CreateDirectory("tools");
        var npmPath = Path.Combine(toolsDirectory.FullName, OperatingSystem.IsWindows() ? "npm.cmd" : "npm");
        var expectedCommand = updateDependencies ? "install" : "ci";
        var script = OperatingSystem.IsWindows()
            ? $"""
              @echo off
              echo npm %1
              if not "%1"=="{expectedCommand}" exit /b 99
              exit /b {npmExitCode}
              """
            : $"""
              #!/bin/sh
              echo "npm $1"
              [ "$1" = "{expectedCommand}" ] || exit 99
              exit {npmExitCode}
              """;
        await File.WriteAllTextAsync(npmPath, script);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(npmPath, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }

        var runtimeSpec = new RuntimeSpec
        {
            Language = KnownLanguageId.TypeScript,
            DisplayName = "TypeScript (Node.js)",
            CodeGenLanguage = "TypeScript",
            DetectionPatterns = ["apphost.ts"],
            Execute = new CommandSpec { Command = "node", Args = ["apphost.js"] },
            InstallDependencies = new CommandSpec
            {
                Command = "npm",
                Args = ["install"],
                EnvironmentVariables = new Dictionary<string, string> { ["PATH"] = toolsDirectory.FullName }
            }
        };
        var sessionFactory = new FakeAppHostServerSessionFactory
        {
            Session = new FakeAppHostServerSession(new FakeAppHostRpcClient { RuntimeSpec = runtimeSpec })
        };
        var projectFactory = new TestAppHostServerProjectFactory
        {
            CreateAsyncCallback = (path, _) =>
                Task.FromResult<IAppHostServerProject>(new FakeSucceedingAppHostServerProject(path))
        };
        var interactionService = new TestInteractionService();
        var project = CreateGuestAppHostProject(
            interactionService: interactionService,
            appHostServerProjectFactory: projectFactory,
            serverSessionFactory: sessionFactory);

        var success = await project.BuildAndGenerateSdkAsync(_workspace.WorkspaceRoot, updateDependencies, cancellationToken: CancellationToken.None);

        Assert.Equal(expectedSuccess, success);
        if (!expectedSuccess)
        {
            Assert.Equal(
                [(OutputLineStream.StdOut, $"npm {expectedCommand}"), (OutputLineStream.StdErr, ErrorStrings.NpmAuditRetryHint)],
                interactionService.DisplayedLines);
        }
    }

    [Fact]
    public async Task RunAsync_SignalsBuildCompletionAfterGuestAppHostLaunches()
    {
        var appHostPath = Path.Combine(_workspace.WorkspaceRoot.FullName, "apphost.ts");
        await File.WriteAllTextAsync(appHostPath, "// test apphost");
        var appHostFile = new FileInfo(appHostPath);
        var buildCompletionSource = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var launchStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowLaunchToComplete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var extensionBackchannel = new TestExtensionBackchannel
        {
            HasCapabilityAsyncCallback = (capability, _) => Task.FromResult(capability == "node")
        };
        using var extensionServices = new ServiceCollection()
            .AddSingleton<IExtensionBackchannel>(extensionBackchannel)
            .BuildServiceProvider();
        var interactionService = new TestExtensionInteractionService(extensionServices)
        {
            LaunchAppHostAsyncCallback = async () =>
            {
                launchStarted.TrySetResult();
                await allowLaunchToComplete.Task;
            }
        };

        // The extension is faked, but its launcher still resolves the runtime executable.
        // Use the test host so this lifecycle test does not require Node on PATH.
        var runtimeExecutable = Environment.ProcessPath;
        Assert.NotNull(runtimeExecutable);
        var runtimeSpec = new RuntimeSpec
        {
            Language = "typescript/nodejs",
            DisplayName = "TypeScript (Node.js)",
            CodeGenLanguage = "TypeScript",
            DetectionPatterns = ["apphost.ts"],
            Execute = new CommandSpec { Command = runtimeExecutable, Args = ["apphost.js"] },
            ExtensionLaunchCapability = "node"
        };
        var serverSession = new FakeAppHostServerSession(new FakeAppHostRpcClient { RuntimeSpec = runtimeSpec });
        var sessionFactory = new FakeAppHostServerSessionFactory { Session = serverSession };
        var projectFactory = new TestAppHostServerProjectFactory
        {
            CreateAsyncCallback = (path, _) =>
                Task.FromResult<IAppHostServerProject>(new FakeSucceedingAppHostServerProject(path))
        };
        var project = CreateGuestAppHostProject(
            interactionService: interactionService,
            appHostServerProjectFactory: projectFactory,
            serverSessionFactory: sessionFactory);
        var context = new AppHostProjectContext
        {
            AppHostFile = appHostFile,
            WorkingDirectory = _workspace.WorkspaceRoot,
            EnvironmentVariables = new Dictionary<string, string> { ["PATH"] = string.Empty },
            BuildCompletionSource = buildCompletionSource,
            BackchannelCompletionSource = new TaskCompletionSource<IAppHostCliBackchannel>(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        using var cancellationSource = new CancellationTokenSource();

        var runTask = project.RunAsync(context, cancellationSource.Token);
        try
        {
            Assert.Same(launchStarted.Task, await Task.WhenAny(launchStarted.Task, runTask).DefaultTimeout());
            await launchStarted.Task.DefaultTimeout();

            Assert.False(buildCompletionSource.Task.IsCompleted);

            allowLaunchToComplete.TrySetResult();
            Assert.True(await buildCompletionSource.Task.DefaultTimeout());
        }
        finally
        {
            allowLaunchToComplete.TrySetResult();
            await cancellationSource.CancelAsync();
            await runTask.DefaultTimeout();
        }
        Assert.Equal(CliExitCodes.Cancelled, await runTask);
    }

    [Theory]
    [InlineData(true, 0, CliExitCodes.Cancelled)]
    [InlineData(false, 37, 37)]
    public async Task RunAsync_ExtensionLaunchPreservesCancellationOrServerExitCode(bool cancel, int serverExitCode, int expectedExitCode)
    {
        var appHostFile = new FileInfo(Path.Combine(_workspace.WorkspaceRoot.FullName, "apphost.ts"));
        await File.WriteAllTextAsync(appHostFile.FullName, "// test apphost", TestContext.Current.CancellationToken);
        using var extensionServices = new ServiceCollection()
            .AddSingleton<IExtensionBackchannel>(new TestExtensionBackchannel
            {
                HasCapabilityAsyncCallback = (capability, _) => Task.FromResult(capability == "node")
            })
            .BuildServiceProvider();
        var extensionLaunched = false;
        var interactionService = new TestExtensionInteractionService(extensionServices)
        {
            LaunchAppHostCallback = () => extensionLaunched = true
        };
        // Resolve the test host executable so the fake extension launch does not require Node.
        var runtimeExecutable = Environment.ProcessPath;
        Assert.NotNull(runtimeExecutable);
        var serverSession = new FakeAppHostServerSession(new FakeAppHostRpcClient
        {
            RuntimeSpec = new RuntimeSpec
            {
                Language = "typescript/nodejs",
                DisplayName = "TypeScript (Node.js)",
                CodeGenLanguage = "TypeScript",
                DetectionPatterns = ["apphost.ts"],
                Execute = new CommandSpec { Command = runtimeExecutable, Args = ["apphost.js"] },
                ExtensionLaunchCapability = "node"
            }
        });
        var project = CreateGuestAppHostProject(
            interactionService: interactionService,
            appHostServerProjectFactory: new TestAppHostServerProjectFactory
            {
                CreateAsyncCallback = (path, _) =>
                    Task.FromResult<IAppHostServerProject>(new FakeSucceedingAppHostServerProject(path))
            },
            serverSessionFactory: new FakeAppHostServerSessionFactory { Session = serverSession });
        var buildCompletion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellationSource = new CancellationTokenSource();

        var runTask = project.RunAsync(new AppHostProjectContext
        {
            AppHostFile = appHostFile,
            WorkingDirectory = _workspace.WorkspaceRoot,
            EnvironmentVariables = new Dictionary<string, string> { ["PATH"] = string.Empty },
            BuildCompletionSource = buildCompletion
        }, cancellationSource.Token);

        try
        {
            // All launch dependencies finish synchronously, so RunAsync is now waiting for the server.
            Assert.True(extensionLaunched);
            Assert.True(buildCompletion.Task.IsCompletedSuccessfully);
            Assert.True(await buildCompletion.Task);
            Assert.False(runTask.IsCompleted);

            if (cancel)
            {
                // Cancellation runs callbacks in LIFO order. Complete the server wait while
                // cancellation is requested but before WaitAsync's cancellation callback runs.
                using var registration = cancellationSource.Token.Register(() => serverSession.Complete(serverExitCode));
                cancellationSource.Cancel();
            }
            else
            {
                serverSession.Complete(serverExitCode);
            }

            Assert.Equal(expectedExitCode, await runTask.DefaultTimeout());
        }
        finally
        {
            serverSession.Complete(serverExitCode);
            await runTask.DefaultTimeout();
        }
    }

    [Theory]
    [InlineData(0, 0, false, true)]
    [InlineData(0, 37, false, true)]
    [InlineData(0, -1, false, true)]
    [InlineData(0, 137, false, true)]
    [InlineData(7, 37, false, true)]
    [InlineData(0, 0, true, true)]
    [InlineData(0, 37, false, false)]
    public async Task RunAsync_NonWatchTestingDrainsServerWithoutChangingOrdinaryRun(int guestExitCode, int serverExitCode, bool cancelShutdown, bool isTestRun)
    {
        var appHostFile = new FileInfo(Path.Combine(_workspace.WorkspaceRoot.FullName, "apphost.ts"));
        await File.WriteAllTextAsync(appHostFile.FullName, "// test apphost");
        var properties = _workspace.CreateDirectory("Properties");
        await File.WriteAllTextAsync(Path.Combine(properties.FullName, "launchSettings.json"), """
            { "profiles": { "default": { "environmentVariables": { "ASPIRE_TEST_OUTPUT_PATH": "stale-run" } } } }
            """);
        var outputPath = _workspace.CreateDirectory("test results").FullName;
        var command = OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh";
        var runtime = new RuntimeSpec
        {
            Language = "typescript/nodejs",
            DisplayName = "Test",
            CodeGenLanguage = "TypeScript",
            DetectionPatterns = ["apphost.ts"],
            Execute = new CommandSpec
            {
                Command = command,
                Args = OperatingSystem.IsWindows() ? ["/c", $"exit /b {guestExitCode}"] : ["-c", $"exit {guestExitCode}"]
            },
            WatchExecute = new CommandSpec
            {
                Command = command,
                Args = OperatingSystem.IsWindows() ? ["/c", "exit /b 42"] : ["-c", "exit 42"]
            },
            ExtensionLaunchCapability = isTestRun ? "node" : null
        };
        using var extensionServices = new ServiceCollection()
            .AddSingleton<IExtensionBackchannel>(new TestExtensionBackchannel
            {
                HasCapabilityAsyncCallback = (_, _) => Task.FromResult(true)
            }).BuildServiceProvider();
        var interaction = new TestExtensionInteractionService(extensionServices)
        {
            LaunchAppHostCallback = () => throw new InvalidOperationException("Tests must not use the extension launcher.")
        };
        var stopRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var serverSession = new FakeAppHostServerSession(new FakeAppHostRpcClient { RuntimeSpec = runtime })
        {
            ShutdownExitCode = serverExitCode,
            StopRequestedCallback = () => stopRequested.TrySetResult()
        };
        var sessionFactory = new FakeAppHostServerSessionFactory
        {
            Session = serverSession
        };
        var project = CreateGuestAppHostProject(
            interactionService: interaction,
            configuration: new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                [$"features:{KnownFeatures.DefaultWatchEnabled}"] = isTestRun ? "true" : "false"
            }).Build(),
            appHostServerProjectFactory: new TestAppHostServerProjectFactory
            {
                CreateAsyncCallback = (path, _) =>
                    Task.FromResult<IAppHostServerProject>(new FakeSucceedingAppHostServerProject(path))
            },
            serverSessionFactory: sessionFactory);

        using var cancellationSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var run = project.RunAsync(new AppHostProjectContext
        {
            AppHostFile = appHostFile,
            WorkingDirectory = _workspace.WorkspaceRoot,
            IsTestRun = isTestRun,
            EnvironmentVariables = new Dictionary<string, string>
            {
                [KnownConfigNames.TestOutputPath] = outputPath
            }
        }, cancellationSource.Token);

        try
        {
            if (isTestRun && guestExitCode == 0)
            {
                Assert.Same(stopRequested.Task, await Task.WhenAny(stopRequested.Task, run).DefaultTimeout());
                await stopRequested.Task.DefaultTimeout();
                Assert.False(run.IsCompleted);
                if (cancelShutdown)
                {
                    await cancellationSource.CancelAsync();
                }
                else
                {
                    serverSession.Complete(serverExitCode);
                }
            }

            var expected = cancelShutdown ? CliExitCodes.Cancelled : guestExitCode != 0 ? guestExitCode : isTestRun ? serverExitCode : 0;
            Assert.Equal(expected, await run.DefaultTimeout());
        }
        finally
        {
            serverSession.Complete(serverExitCode);
            await cancellationSource.CancelAsync();
            await run.DefaultTimeout();
        }

        Assert.True(serverSession.Disposed);
        Assert.NotNull(sessionFactory.CapturedEnvironmentVariables);
        Assert.Equal(isTestRun ? outputPath : "stale-run", sessionFactory.CapturedEnvironmentVariables[KnownConfigNames.TestOutputPath]);
    }

    [Fact]
    public async Task RunAsync_WithNoBuildAndDefaultWatchEnabled_DoesNotUseWatchCommand()
    {
        var appHostFile = new FileInfo(Path.Combine(_workspace.WorkspaceRoot.FullName, "apphost.ts"));
        await File.WriteAllTextAsync(appHostFile.FullName, "// test apphost");
        var command = OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh";
        var runtime = new RuntimeSpec
        {
            Language = "typescript/nodejs",
            DisplayName = "Test",
            CodeGenLanguage = "TypeScript",
            DetectionPatterns = ["apphost.ts"],
            Execute = new CommandSpec
            {
                Command = command,
                Args = OperatingSystem.IsWindows() ? ["/c", "exit /b 0"] : ["-c", "exit 0"]
            },
            // A distinct exit code proves which command the run selected.
            WatchExecute = new CommandSpec
            {
                Command = command,
                Args = OperatingSystem.IsWindows() ? ["/c", "exit /b 42"] : ["-c", "exit 42"]
            }
        };
        using var extensionServices = new ServiceCollection()
            .AddSingleton<IExtensionBackchannel>(new TestExtensionBackchannel
            {
                HasCapabilityAsyncCallback = (_, _) => Task.FromResult(true)
            }).BuildServiceProvider();
        var interaction = new TestExtensionInteractionService(extensionServices)
        {
            LaunchAppHostCallback = () => throw new InvalidOperationException("Tests must not use the extension launcher.")
        };
        var serverSession = new FakeAppHostServerSession(new FakeAppHostRpcClient { RuntimeSpec = runtime });
        var project = CreateGuestAppHostProject(
            interactionService: interaction,
            configuration: new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                [$"features:{KnownFeatures.DefaultWatchEnabled}"] = "true"
            }).Build(),
            appHostServerProjectFactory: new TestAppHostServerProjectFactory
            {
                CreateAsyncCallback = (path, _) =>
                    Task.FromResult<IAppHostServerProject>(new FakeSucceedingAppHostServerProject(path))
            },
            serverSessionFactory: new FakeAppHostServerSessionFactory { Session = serverSession });

        using var cancellationSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var run = project.RunAsync(new AppHostProjectContext
        {
            AppHostFile = appHostFile,
            WorkingDirectory = _workspace.WorkspaceRoot,
            NoBuild = true
        }, cancellationSource.Token);

        try
        {
            Assert.Equal(0, await run.DefaultTimeout());
        }
        finally
        {
            serverSession.Complete(0);
            await cancellationSource.CancelAsync();
            await run.DefaultTimeout();
        }
    }

    [Fact]
    public async Task PublishAsync_ClassifiesGuestPreLaunchFailureAsBuild()
    {
        var appHostFile = new FileInfo(Path.Combine(_workspace.WorkspaceRoot.FullName, "apphost.ts"));
        await File.WriteAllTextAsync(appHostFile.FullName, "// test apphost");
        var runtimeExecutable = Environment.ProcessPath;
        Assert.NotNull(runtimeExecutable);
        var rpcClient = new FakeAppHostRpcClient
        {
            RuntimeSpec = new RuntimeSpec
            {
                Language = "typescript/nodejs",
                DisplayName = "TypeScript (Node.js)",
                CodeGenLanguage = "TypeScript",
                DetectionPatterns = ["apphost.ts"],
                PreExecute = [new CommandSpec { Command = runtimeExecutable, Args = ["--version"] }],
                Execute = new CommandSpec { Command = runtimeExecutable, Args = ["--version"] }
            }
        };
        var serverSession = new FakeAppHostServerSession(rpcClient);
        var childProcessFactory = new TestChildProcessFactory
        {
            AsyncAttemptCallback = (_, options, _) =>
            {
                options.StandardErrorCallback?.Invoke("tsc --noEmit failed");
                return Task.FromResult((1, (string?)null));
            }
        };
        var interaction = new TestInteractionService();
        var project = CreateGuestAppHostProject(
            interactionService: interaction,
            appHostServerProjectFactory: new TestAppHostServerProjectFactory
            {
                CreateAsyncCallback = (path, _) =>
                    Task.FromResult<IAppHostServerProject>(new FakeSucceedingAppHostServerProject(path))
            },
            serverSessionFactory: new FakeAppHostServerSessionFactory { Session = serverSession },
            childProcessFactory: childProcessFactory);
        var backchannelCompletion = new TaskCompletionSource<IAppHostCliBackchannel>(TaskCreationOptions.RunContinuationsAsynchronously);
        var context = new PublishContext
        {
            AppHostFile = appHostFile,
            WorkingDirectory = _workspace.WorkspaceRoot,
            BackchannelCompletionSource = backchannelCompletion
        };

        var exitCode = await project.PublishAsync(context, CancellationToken.None);
        var startupException = await Assert.ThrowsAsync<AppHostStartupException>(() => backchannelCompletion.Task);

        Assert.Equal(1, exitCode);
        Assert.Equal(AppHostStartupPhase.Build, startupException.Phase);
        Assert.Null(startupException.ExitCode);
        Assert.Equal("tsc --noEmit failed", Assert.Single(context.OutputCollector!.GetLines()).Line);
        Assert.Empty(interaction.DisplayedErrors);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublishAsync_TreatsGuestCancellationAsCancellationInsteadOfStartupFailure(bool duringDependencyInstall)
    {
        var appHostFile = new FileInfo(Path.Combine(_workspace.WorkspaceRoot.FullName, "apphost.ts"));
        await File.WriteAllTextAsync(appHostFile.FullName, "// test apphost");
        var runtimeExecutable = Environment.ProcessPath;
        Assert.NotNull(runtimeExecutable);
        using var cancellationSource = new CancellationTokenSource();
        var childProcessFactory = new TestChildProcessFactory
        {
            AsyncAttemptCallback = (_, _, _) =>
            {
                cancellationSource.Cancel();
                return Task.FromResult((137, (string?)null));
            }
        };
        var rpcClient = new FakeAppHostRpcClient
        {
            RuntimeSpec = new RuntimeSpec
            {
                Language = "typescript/nodejs",
                DisplayName = "TypeScript (Node.js)",
                CodeGenLanguage = "TypeScript",
                DetectionPatterns = ["apphost.ts"],
                InstallDependencies = duringDependencyInstall
                    ? new CommandSpec { Command = runtimeExecutable, Args = ["--version"] }
                    : null,
                Execute = new CommandSpec { Command = runtimeExecutable, Args = ["--version"] }
            }
        };
        var backchannel = new TestAppHostBackchannel
        {
            ConnectAsyncCallback = (_, _) =>
                Task.FromException(new SocketException((int)SocketError.ConnectionRefused))
        };
        var interaction = new TestInteractionService();
        var project = CreateGuestAppHostProject(
            interactionService: interaction,
            backchannel: backchannel,
            appHostServerProjectFactory: new TestAppHostServerProjectFactory
            {
                CreateAsyncCallback = (path, _) =>
                    Task.FromResult<IAppHostServerProject>(new FakeSucceedingAppHostServerProject(path))
            },
            serverSessionFactory: new FakeAppHostServerSessionFactory { Session = new FakeAppHostServerSession(rpcClient) },
            childProcessFactory: childProcessFactory);
        var backchannelCompletion = new TaskCompletionSource<IAppHostCliBackchannel>(TaskCreationOptions.RunContinuationsAsynchronously);
        var context = new PublishContext
        {
            AppHostFile = appHostFile,
            WorkingDirectory = _workspace.WorkspaceRoot,
            BackchannelCompletionSource = backchannelCompletion
        };

        var exitCode = await project.PublishAsync(context, cancellationSource.Token);

        Assert.Equal(CliExitCodes.Cancelled, exitCode);
        Assert.False(backchannelCompletion.Task.IsFaulted);
        Assert.Empty(interaction.DisplayedErrors);
    }

    [Fact]
    public async Task PublishAsync_ExposesGuestOutputWhileGuestIsStillRunning()
    {
        var appHostFile = new FileInfo(Path.Combine(_workspace.WorkspaceRoot.FullName, "apphost.ts"));
        await File.WriteAllTextAsync(appHostFile.FullName, "// test apphost");
        var runtimeExecutable = Environment.ProcessPath;
        Assert.NotNull(runtimeExecutable);
        var guestOutputWritten = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowGuestExit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var childProcessFactory = new TestChildProcessFactory
        {
            AsyncAttemptCallback = async (_, options, cancellationToken) =>
            {
                options.StandardOutputCallback?.Invoke("Waiting for guest startup to finish");
                guestOutputWritten.TrySetResult();
                await allowGuestExit.Task.WaitAsync(cancellationToken);
                return (0, (string?)null);
            }
        };
        var rpcClient = new FakeAppHostRpcClient
        {
            RuntimeSpec = new RuntimeSpec
            {
                Language = "typescript/nodejs",
                DisplayName = "TypeScript (Node.js)",
                CodeGenLanguage = "TypeScript",
                DetectionPatterns = ["apphost.ts"],
                Execute = new CommandSpec { Command = runtimeExecutable, Args = ["--version"] }
            }
        };
        var project = CreateGuestAppHostProject(
            appHostServerProjectFactory: new TestAppHostServerProjectFactory
            {
                CreateAsyncCallback = (path, _) =>
                    Task.FromResult<IAppHostServerProject>(new FakeSucceedingAppHostServerProject(path))
            },
            serverSessionFactory: new FakeAppHostServerSessionFactory { Session = new FakeAppHostServerSession(rpcClient) },
            childProcessFactory: childProcessFactory);
        var context = new PublishContext
        {
            AppHostFile = appHostFile,
            WorkingDirectory = _workspace.WorkspaceRoot,
            BackchannelCompletionSource = new TaskCompletionSource<IAppHostCliBackchannel>(TaskCreationOptions.RunContinuationsAsynchronously)
        };

        var publishTask = project.PublishAsync(context, CancellationToken.None);
        await guestOutputWritten.Task.DefaultTimeout();

        Assert.False(publishTask.IsCompleted);
        Assert.Equal("Waiting for guest startup to finish", Assert.Single(context.OutputCollector!.GetLines()).Line);

        allowGuestExit.TrySetResult();
        Assert.Equal(0, await publishTask.DefaultTimeout());
    }

    [Fact]
    public async Task PublishAsync_SelectsHelperOutputWhenHelperFailsAfterGuestLaunch()
    {
        var appHostFile = new FileInfo(Path.Combine(_workspace.WorkspaceRoot.FullName, "apphost.ts"));
        await File.WriteAllTextAsync(appHostFile.FullName, "// test apphost");
        var runtimeExecutable = Environment.ProcessPath;
        Assert.NotNull(runtimeExecutable);
        var guestOutputWritten = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowGuestExit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var backchannelAttempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var childProcessFactory = new TestChildProcessFactory
        {
            AsyncAttemptCallback = async (_, options, cancellationToken) =>
            {
                options.StandardOutputCallback?.Invoke("Guest output");
                guestOutputWritten.TrySetResult();
                await allowGuestExit.Task.WaitAsync(cancellationToken);
                return (0, (string?)null);
            }
        };
        var rpcClient = new FakeAppHostRpcClient
        {
            RuntimeSpec = new RuntimeSpec
            {
                Language = "typescript/nodejs",
                DisplayName = "TypeScript (Node.js)",
                CodeGenLanguage = "TypeScript",
                DetectionPatterns = ["apphost.ts"],
                Execute = new CommandSpec { Command = runtimeExecutable, Args = ["--version"] }
            }
        };
        var serverSession = new FakeAppHostServerSession(rpcClient)
        {
            ServerHasExited = true,
            ServerExitCode = 42
        };
        serverSession.Output!.AppendError("AppHost server failed before opening its backchannel");
        var backchannel = new TestAppHostBackchannel
        {
            ConnectAsyncCallback = (_, _) =>
            {
                backchannelAttempted.TrySetResult();
                return Task.FromException(new SocketException((int)SocketError.ConnectionRefused));
            }
        };
        var project = CreateGuestAppHostProject(
            backchannel: backchannel,
            appHostServerProjectFactory: new TestAppHostServerProjectFactory
            {
                CreateAsyncCallback = (path, _) =>
                    Task.FromResult<IAppHostServerProject>(new FakeSucceedingAppHostServerProject(path))
            },
            serverSessionFactory: new FakeAppHostServerSessionFactory { Session = serverSession },
            childProcessFactory: childProcessFactory);
        var backchannelCompletion = new TaskCompletionSource<IAppHostCliBackchannel>(TaskCreationOptions.RunContinuationsAsynchronously);
        var context = new PublishContext
        {
            AppHostFile = appHostFile,
            WorkingDirectory = _workspace.WorkspaceRoot,
            BackchannelCompletionSource = backchannelCompletion
        };

        var publishTask = project.PublishAsync(context, CancellationToken.None);
        await guestOutputWritten.Task.DefaultTimeout();
        await backchannelAttempted.Task.DefaultTimeout();
        Assert.False(backchannelCompletion.Task.IsCompleted);

        serverSession.Output.AppendError("Final helper diagnostic");
        serverSession.Complete(42);
        var connectionFailure = await Assert.ThrowsAsync<FailedToConnectBackchannelConnection>(() => backchannelCompletion.Task);

        Assert.Equal(42, connectionFailure.ExitCode);
        Assert.Same(serverSession.Output, context.OutputCollector);
        Assert.Collection(context.OutputCollector!.GetLines(),
            line => Assert.Equal("AppHost server failed before opening its backchannel", line.Line),
            line => Assert.Equal("Final helper diagnostic", line.Line));

        allowGuestExit.TrySetResult();
        Assert.Equal(0, await publishTask.DefaultTimeout());
    }

    [Fact]
    public async Task PublishAsync_WaitsForServerOutputDrainWhenHelperFailsDuringSetup()
    {
        var appHostFile = new FileInfo(Path.Combine(_workspace.WorkspaceRoot.FullName, "apphost.ts"));
        await File.WriteAllTextAsync(appHostFile.FullName, "// test apphost");
        var setupFailed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var serverSession = new FakeAppHostServerSession
        {
            ServerHasExited = true,
            ServerExitCode = 43,
            GetRpcClientAsyncCallback = _ =>
            {
                setupFailed.TrySetResult();
                return Task.FromException<IAppHostRpcClient>(new InvalidOperationException("Helper exited during setup."));
            }
        };
        serverSession.Output!.AppendError("AppHost server failed during setup");
        var project = CreateGuestAppHostProject(
            appHostServerProjectFactory: new TestAppHostServerProjectFactory
            {
                CreateAsyncCallback = (path, _) =>
                    Task.FromResult<IAppHostServerProject>(new FakeSucceedingAppHostServerProject(path))
            },
            serverSessionFactory: new FakeAppHostServerSessionFactory { Session = serverSession });
        var backchannelCompletion = new TaskCompletionSource<IAppHostCliBackchannel>(TaskCreationOptions.RunContinuationsAsynchronously);
        var context = new PublishContext
        {
            AppHostFile = appHostFile,
            WorkingDirectory = _workspace.WorkspaceRoot,
            BackchannelCompletionSource = backchannelCompletion
        };

        var publishTask = project.PublishAsync(context, CancellationToken.None);
        await setupFailed.Task.DefaultTimeout();
        Assert.False(publishTask.IsCompleted);

        serverSession.Output.AppendError("Final helper diagnostic");
        serverSession.Complete(43);
        Assert.Equal(CliExitCodes.FailedToDotnetRunAppHost, await publishTask.DefaultTimeout());
        var startupException = await Assert.ThrowsAsync<AppHostStartupException>(() => backchannelCompletion.Task);

        Assert.Equal(AppHostStartupPhase.ProcessExited, startupException.Phase);
        Assert.Equal(43, startupException.ExitCode);
        Assert.Same(serverSession.Output, context.OutputCollector);
        Assert.Collection(context.OutputCollector!.GetLines(),
            line => Assert.Equal("AppHost server failed during setup", line.Line),
            line => Assert.Equal("Final helper diagnostic", line.Line));
    }

    [Fact]
    public async Task PublishAsync_DoesNotReportEmptyDependencyFailureInPipeline()
    {
        var appHostFile = new FileInfo(Path.Combine(_workspace.WorkspaceRoot.FullName, "apphost.ts"));
        await File.WriteAllTextAsync(appHostFile.FullName, "// test apphost");
        var runtimeExecutable = Environment.ProcessPath;
        Assert.NotNull(runtimeExecutable);
        var childProcessFactory = new TestChildProcessFactory
        {
            AsyncAttemptCallback = (_, _, _) => Task.FromResult((1, (string?)null))
        };
        var interaction = new TestInteractionService();
        var rpcClient = new FakeAppHostRpcClient
        {
            RuntimeSpec = new RuntimeSpec
            {
                Language = "typescript/nodejs",
                DisplayName = "TypeScript (Node.js)",
                CodeGenLanguage = "TypeScript",
                DetectionPatterns = ["apphost.ts"],
                InstallDependencies = new CommandSpec { Command = runtimeExecutable, Args = ["--version"] },
                Execute = new CommandSpec { Command = runtimeExecutable, Args = ["--version"] }
            }
        };
        var project = CreateGuestAppHostProject(
            interactionService: interaction,
            appHostServerProjectFactory: new TestAppHostServerProjectFactory
            {
                CreateAsyncCallback = (path, _) =>
                    Task.FromResult<IAppHostServerProject>(new FakeSucceedingAppHostServerProject(path))
            },
            serverSessionFactory: new FakeAppHostServerSessionFactory { Session = new FakeAppHostServerSession(rpcClient) },
            childProcessFactory: childProcessFactory);
        var backchannelCompletion = new TaskCompletionSource<IAppHostCliBackchannel>(TaskCreationOptions.RunContinuationsAsynchronously);
        var context = new PublishContext
        {
            AppHostFile = appHostFile,
            WorkingDirectory = _workspace.WorkspaceRoot,
            BackchannelCompletionSource = backchannelCompletion
        };

        var exitCode = await project.PublishAsync(context, CancellationToken.None);
        var startupException = await Assert.ThrowsAsync<AppHostStartupException>(() => backchannelCompletion.Task);

        Assert.NotEqual(0, exitCode);
        Assert.Equal(AppHostStartupPhase.DependencyInstall, startupException.Phase);
        Assert.Empty(interaction.DisplayedErrors);
    }

    [Theory]
    [InlineData("publish", null, "publish")]
    [InlineData("deploy", null, "publish")]
    [InlineData("publish", "--operation", "inspect")]
    [InlineData("deploy", "--operation", "inspect")]
    [InlineData("publish", "--operation=inspect", "inspect")]
    [InlineData("publish", "--operation=run", "publish")]
    [InlineData("publish", "--operation=foo", "publish")]
    [InlineData("deploy", "--operation=run", "publish")]
    [InlineData("deploy", "--operation=foo", "publish")]
    [InlineData(null, null, "publish")]
    public async Task PublishAsync_V2ProjectsOperationIntoServerSession(string? step, string? inspectionArgument, string expectedOperation)
    {
        var root = _workspace.WorkspaceRoot;
        var appHostFile = new FileInfo(Path.Combine(root.FullName, "apphost.mts"));
        var executable = Path.Combine(root.FullName, "server");
        await File.WriteAllTextAsync(appHostFile.FullName, "// test apphost");
        await File.WriteAllTextAsync(executable, "");
        new AspireConfigFile
        {
            Features = new() { [KnownFeatures.AppHostServerV2] = true }
        }.Save(root.FullName);
        var session = new FakeAppHostServerSession
        {
            GetRpcClientAsyncCallback = _ => Task.FromException<IAppHostRpcClient>(
                new InvalidOperationException("Stop after capturing the native server session."))
        };
        var sessions = new FakeAppHostServerSessionFactory { Session = session };
        var project = CreateGuestAppHostProject(
            appHostServerProjectFactory: new TestAppHostServerProjectFactory
            {
                CreateAsyncCallback = (path, _) => Task.FromResult<IAppHostServerProject>(
                    new NativeAppHostServerProject(path, executable, new TestChildProcessFactory(), new Aspire.Shared.TemporaryStorage(), NullLogger.Instance))
            },
            serverSessionFactory: sessions);
        string[] arguments = step is null ? [] : ["--operation", "publish", "--step", step];
        if (inspectionArgument is not null)
        {
            arguments = inspectionArgument == "--operation"
                ? [.. arguments, "--operation", "inspect", "--list-steps", "true"]
                : [.. arguments, inspectionArgument, "--list-steps", "true"];
        }
        var context = new PublishContext
        {
            AppHostFile = appHostFile,
            WorkingDirectory = root,
            Arguments = arguments,
            EnvironmentVariables = new Dictionary<string, string>
            {
                [NativeAppHostServerProject.OperationEnvironmentVariable] = "run"
            }
        };

        var exitCode = await project.PublishAsync(context, TestContext.Current.CancellationToken);

        Assert.Equal(CliExitCodes.FailedToDotnetRunAppHost, exitCode);
        Assert.True(session.StartAsyncCalled);
        Assert.Collection(sessions.CreatedSessionEnvironments, environment =>
        {
            Assert.Equal(expectedOperation, environment![NativeAppHostServerProject.OperationEnvironmentVariable]);
            Assert.False(environment.ContainsKey(KnownConfigNames.IntegrationHostBootstrap));
            Assert.NotEmpty(environment[KnownConfigNames.UnixSocketPath]);
        });
        Assert.Equal("run", context.EnvironmentVariables[NativeAppHostServerProject.OperationEnvironmentVariable]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Staging.json")]
    public async Task PublishAsync_PassesResolvedAspireHomeAndSecretsFileToAppHostServerEnvironment(string? secretsFileName)
    {
        var appHostPath = Path.Combine(_workspace.WorkspaceRoot.FullName, "apphost.ts");
        await File.WriteAllTextAsync(appHostPath, "// test apphost");
        var appHostFile = new FileInfo(appHostPath);

        var projectFactory = new TestAppHostServerProjectFactory
        {
            CreateAsyncCallback = (path, _) =>
                Task.FromResult<IAppHostServerProject>(new FakeSucceedingAppHostServerProject(path))
        };
        var serverSession = new FakeAppHostServerSession
        {
            GetRpcClientAsyncCallback = _ => Task.FromException<IAppHostRpcClient>(
                new InvalidOperationException("Stop after the server launch environment has been captured."))
        };
        var sessionFactory = new FakeAppHostServerSessionFactory
        {
            Session = serverSession
        };
        var project = CreateGuestAppHostProject(
            appHostServerProjectFactory: projectFactory,
            serverSessionFactory: sessionFactory);
        var context = new PublishContext
        {
            AppHostFile = appHostFile,
            WorkingDirectory = _workspace.WorkspaceRoot,
            Arguments = ["--environment", "Staging"]
        };
        context.EnvironmentVariables[KnownConfigNames.InteractivityEnabled] = "false";
        var secretsFilePath = secretsFileName is null ? null : Path.Combine(_workspace.WorkspaceRoot.FullName, secretsFileName);
        if (secretsFilePath is not null)
        {
            await File.WriteAllTextAsync(secretsFilePath, """{"Parameters:api_key":"staging-secret"}""");
            context.EnvironmentVariables[KnownConfigNames.AspireSecretsFile] = secretsFilePath;
        }

        var exitCode = await project.PublishAsync(context, CancellationToken.None);

        Assert.Equal(CliExitCodes.FailedToDotnetRunAppHost, exitCode);
        Assert.True(serverSession.StartAsyncCalled);
        Assert.NotNull(sessionFactory.CapturedEnvironmentVariables);
        Assert.Equal(
            Path.Combine(AppContext.BaseDirectory, ".home", ".aspire"),
            sessionFactory.CapturedEnvironmentVariables[KnownConfigNames.AspireHome]);
        Assert.Equal("Staging", sessionFactory.CapturedEnvironmentVariables["DOTNET_ENVIRONMENT"]);
        Assert.Equal("false", sessionFactory.CapturedEnvironmentVariables[KnownConfigNames.InteractivityEnabled]);
        Assert.Equal(secretsFilePath is not null, sessionFactory.CapturedEnvironmentVariables.ContainsKey(KnownConfigNames.AspireSecretsFile));
        if (secretsFilePath is not null)
        {
            Assert.Equal(secretsFilePath, sessionFactory.CapturedEnvironmentVariables[KnownConfigNames.AspireSecretsFile]);
        }
    }

    [Fact]
    public void IsUsingProjectReferencesReturnsFalseWhenIdentityIsOverridden()
    {
        // When ASPIRE_CLI_* identity overrides (or the install sidecar) are active the CLI is
        // emulating an installed build, which is never resolving Aspire packages through in-repo
        // project references. This must hold even for a source (DEBUG) build run from inside the
        // Aspire repo, where AspireRepositoryDetector would otherwise match the repo's Aspire.slnx
        // (via its Environment.ProcessPath fallback) and force project-reference mode — which
        // short-circuits channel resolution so an emulated staging/daily apphost silently resolves
        // stable nuget.org packages instead of its pinned channel's feed.
        var project = CreateGuestAppHostProject(identityOverridden: true);

        var appHostPath = Path.Combine(_workspace.WorkspaceRoot.FullName, "apphost.ts");

        Assert.False(project.IsUsingProjectReferences(new FileInfo(appHostPath)));
    }

    private GuestAppHostProject CreateGuestAppHostProject()
        => CreateGuestAppHostProject(interactionService: null, identityChannel: "local");

    private PackageUpdateStep CreateRepositoryToolUpdateStep(Func<Task> callback)
        => new(
            "Update repository CLI reference",
            callback,
            "@microsoft/aspire-cli",
            "1.0.0",
            "2.0.0",
            new FileInfo(Path.Combine(_workspace.WorkspaceRoot.FullName, "package.json")));

    private static PackageChannel CreateGuestUpdateChannel(string version, bool explicitChannel)
    {
        var cache = new FakeNuGetPackageCache
        {
            GetPackagesAsyncCallback = (_, packageId, _, _, _, _, _) => Task.FromResult<IEnumerable<Aspire.Shared.NuGetPackageCli>>(
            [
                new() { Id = packageId, Version = version, Source = "test" }
            ])
        };
        return explicitChannel
            ? PackageChannel.CreateExplicitChannel(PackageChannelNames.Staging, PackageChannelQuality.Both, [], cache, new TestFeatures(), NullLogger.Instance)
            : PackageChannel.CreateImplicitChannel(cache, new TestFeatures(), NullLogger.Instance);
    }

    /// <summary>
    /// Regression test for https://github.com/microsoft/aspire/issues/18103:
    /// During <c>aspire update</c>, the on-disk SDK version is stale. Code generation
    /// should not warn when the target SDK is no newer than the CLI.
    /// </summary>
    /// <remarks>
    /// The test drives <see cref="GuestAppHostProject.UpdatePackagesAsync"/> to demonstrate
    /// the update scenario (stale on-disk SDK version, update available to match CLI). With
    /// <see cref="FakeSucceedingAppHostServerProject"/> and <see cref="FakeAppHostServerSession"/>
    /// (which returns empty results from <c>GenerateCodeAsync</c>), the full update flow
    /// succeeds. The assertion validates that the skew-warning method does not emit a spurious
    /// warning for the stale on-disk version when the update is aligning versions to the CLI.
    /// </remarks>
    [Theory]
    [InlineData("13.5.4", "13.5.4")]
    [InlineData("13.6.0", "13.5.4")]
    [InlineData("13.6.0-pr.19847.g8be64f3a", "13.5.4")]
    public async Task UpdatePackagesAsync_DoesNotEmitStaleVersionSkewWarningDuringUpdate(string cliVersion, string updateTargetVersion)
    {
        var staleVersion = "1.0.0";

        var configPath = Path.Combine(_workspace.WorkspaceRoot.FullName, AspireConfigFile.FileName);
        await File.WriteAllTextAsync(configPath, $$"""
            {
              "sdk": { "version": "{{staleVersion}}" },
              "packages": { "Aspire.Hosting": "{{staleVersion}}" }
            }
            """);

        var appHostPath = Path.Combine(_workspace.WorkspaceRoot.FullName, "apphost.ts");
        await File.WriteAllTextAsync(appHostPath, "// test apphost");

        var fakeCache = new FakeNuGetPackageCache
        {
            GetPackagesAsyncCallback = (_, packageId, _, _, _, _, _) =>
                Task.FromResult<IEnumerable<Aspire.Shared.NuGetPackageCli>>(
                [
                    new Aspire.Shared.NuGetPackageCli { Id = packageId, Version = updateTargetVersion, Source = "test" }
                ])
        };

        var implicitChannel = PackageChannel.CreateImplicitChannel(fakeCache, new TestFeatures(), NullLogger.Instance);

        var interactionService = new TestInteractionService
        {
            ConfirmCallback = (_, _) => true
        };

        var factory = new TestAppHostServerProjectFactory
        {
            CreateAsyncCallback = (appPath, _) =>
                Task.FromResult<IAppHostServerProject>(new FakeSucceedingAppHostServerProject(appPath))
        };

        IAppHostServerSessionFactory sessionFactory = new FakeAppHostServerSessionFactory();

        var project = CreateGuestAppHostProject(
            interactionService: interactionService,
            appHostServerProjectFactory: factory,
            serverSessionFactory: sessionFactory,
            identityVersion: cliVersion);

        var context = new UpdatePackagesContext
        {
            HasExplicitChannel = false,
            AppHostFile = new FileInfo(appHostPath),
            Channel = implicitChannel,
            ConfirmBinding = PromptBinding.CreateDefault<bool>(false),
            NuGetConfigDirBinding = PromptBinding.CreateDefault<string?>(null),
        };

        var result = await project.UpdatePackagesAsync(context, CancellationToken.None);

        Assert.True(result.UpdatesApplied);
        Assert.Contains(string.Format(System.Globalization.CultureInfo.CurrentCulture, UpdateCommandStrings.AnalyzeProjectFormat, "apphost.ts"), interactionService.DynamicStatusTexts);
        Assert.Contains(string.Format(System.Globalization.CultureInfo.CurrentCulture, UpdateCommandStrings.CheckingPackageFormat, "Aspire.Hosting"), interactionService.DynamicStatusTexts);
        Assert.Empty(interactionService.DisplayedErrors);
        Assert.Collection(interactionService.DisplayedMessages,
            m =>
            {
                Assert.Equal("package", m.Emoji.Name);
                Assert.Equal($"Aspire SDK {staleVersion} to {updateTargetVersion}", Markup.Remove(m.Message));
            },
            m =>
            {
                Assert.Equal("package", m.Emoji.Name);
                Assert.Equal($"Aspire.Hosting {staleVersion} to {updateTargetVersion}", Markup.Remove(m.Message));
            },
            m =>
            {
                Assert.Equal(KnownEmojis.PoliceCarLight.Name, m.Emoji.Name);
                Assert.Equal(ErrorStrings.LegacyTypeScriptAppHostWarning, Markup.Remove(m.Message));
            },
            m =>
            {
                Assert.Equal("package", m.Emoji.Name);
                Assert.Equal(UpdateCommandStrings.RegeneratedSdkCode, m.Message);
            });
    }

    /// <summary>
    /// Verifies that <c>WarnIfCliSdkVersionSkew</c> emits the
    /// <see cref="ErrorStrings.CodegenVersionSkewWarning"/> for an SDK update target
    /// newer than the CLI, even when the on-disk SDK is older than or equal to the CLI.
    /// </summary>
    [Theory]
    [InlineData("13.5.0", "13.4.0", "13.6.0")]
    [InlineData("13.5.0", "13.5.0", "13.6.0")]
    [InlineData("13.4.0", "13.5.0", "13.6.0")]
    [InlineData("13.6.0-pr.19847.g8be64f3a", "13.5.4", "13.6.0")]
    public async Task UpdatePackagesAsync_EmitsVersionSkewWarningWhenTargetIsNewerThanCli(
        string cliVersion, string staleVersion, string updateTargetVersion)
    {
        var configPath = Path.Combine(_workspace.WorkspaceRoot.FullName, AspireConfigFile.FileName);
        await File.WriteAllTextAsync(configPath, $$"""
            {
              "sdk": { "version": "{{staleVersion}}" },
              "packages": { "Aspire.Hosting": "{{staleVersion}}" }
            }
            """);

        var appHostPath = Path.Combine(_workspace.WorkspaceRoot.FullName, "apphost.ts");
        await File.WriteAllTextAsync(appHostPath, "// test apphost");

        var fakeCache = new FakeNuGetPackageCache
        {
            GetPackagesAsyncCallback = (_, packageId, _, _, _, _, _) =>
                Task.FromResult<IEnumerable<Aspire.Shared.NuGetPackageCli>>(
                [
                    new Aspire.Shared.NuGetPackageCli { Id = packageId, Version = updateTargetVersion, Source = "test" }
                ])
        };

        var implicitChannel = PackageChannel.CreateImplicitChannel(fakeCache, new TestFeatures(), NullLogger.Instance);

        var interactionService = new TestInteractionService
        {
            ConfirmCallback = (_, _) => true
        };

        var factory = new TestAppHostServerProjectFactory
        {
            CreateAsyncCallback = (appPath, _) =>
                Task.FromResult<IAppHostServerProject>(new FakeSucceedingAppHostServerProject(appPath))
        };

        IAppHostServerSessionFactory sessionFactory = new FakeAppHostServerSessionFactory();

        var project = CreateGuestAppHostProject(
            interactionService: interactionService,
            appHostServerProjectFactory: factory,
            serverSessionFactory: sessionFactory,
            identityVersion: cliVersion);

        var context = new UpdatePackagesContext
        {
            HasExplicitChannel = false,
            AppHostFile = new FileInfo(appHostPath),
            Channel = implicitChannel,
            ConfirmBinding = PromptBinding.CreateDefault<bool>(false),
            NuGetConfigDirBinding = PromptBinding.CreateDefault<string?>(null),
        };

        var result = await project.UpdatePackagesAsync(context, CancellationToken.None);

        var expectedWarning = string.Format(
            System.Globalization.CultureInfo.CurrentCulture,
            ErrorStrings.CodegenVersionSkewWarning,
            cliVersion,
            updateTargetVersion);

        Assert.True(result.UpdatesApplied);
        Assert.Empty(interactionService.DisplayedErrors);
        Assert.Collection(interactionService.DisplayedMessages,
            m =>
            {
                Assert.Equal("package", m.Emoji.Name);
                Assert.Equal($"Aspire SDK {staleVersion} to {updateTargetVersion}", Markup.Remove(m.Message));
            },
            m =>
            {
                Assert.Equal("package", m.Emoji.Name);
                Assert.Equal($"Aspire.Hosting {staleVersion} to {updateTargetVersion}", Markup.Remove(m.Message));
            },
            m =>
            {
                Assert.Equal(KnownEmojis.PoliceCarLight.Name, m.Emoji.Name);
                Assert.Equal(expectedWarning, Markup.Remove(m.Message));
            },
            m =>
            {
                Assert.Equal(KnownEmojis.PoliceCarLight.Name, m.Emoji.Name);
                Assert.Equal(ErrorStrings.LegacyTypeScriptAppHostWarning, Markup.Remove(m.Message));
            },
            m =>
            {
                Assert.Equal("package", m.Emoji.Name);
                Assert.Equal(UpdateCommandStrings.RegeneratedSdkCode, m.Message);
            });
    }

    private string CreateMatchingSocketFile(string appHostPath, int pid)
    {
        var backchannelsDir = Path.Combine(_workspace.WorkspaceRoot.FullName, ".aspire", "cli", "bch");
        Directory.CreateDirectory(backchannelsDir);

        var resolvedAppHostPath = PathNormalizer.ResolveSymlinks(appHostPath);
        var prefix = BackchannelConstants.ComputeSocketPrefix(resolvedAppHostPath, _workspace.WorkspaceRoot.FullName);
        var appHostId = Path.GetFileName(prefix);
        var socketPath = Path.Combine(
            backchannelsDir,
            $"{appHostId}a1b2C3d4.{pid.ToString(System.Globalization.CultureInfo.InvariantCulture)}");
        File.WriteAllText(socketPath, "");
        return socketPath;
    }

    private GuestAppHostProject CreateGuestAppHostProject(
        IInteractionService? interactionService = null,
        string identityChannel = "local",
        TestAppHostBackchannel? backchannel = null,
        TestAppHostServerProjectFactory? appHostServerProjectFactory = null,
        IAppHostServerSessionFactory? serverSessionFactory = null,
        bool identityOverridden = false,
        string languageId = "typescript/nodejs",
        IEnvironment? environment = null,
        DirectoryInfo? homeDirectory = null,
        IConfiguration? configuration = null,
        string? identityVersion = null,
        IChildProcessFactory? childProcessFactory = null)
    {
        var effectiveConfiguration = configuration ?? _configuration;
        var effectiveEnvironment = environment ?? new TestEnvironment();

        var language = new LanguageInfo(
            LanguageId: languageId,
            DisplayName: "TypeScript (Node.js)",
            PackageName: "Aspire.Hosting.CodeGeneration.TypeScript",
            DetectionPatterns: ["apphost.mts", "apphost.ts"],
            CodeGenerator: "TypeScript",
            AppHostFileName: "apphost.mts");

        var logFilePath = Path.Combine(_workspace.WorkspaceRoot.FullName, $"test-guest-{Guid.NewGuid()}.log");

        var executionContext = TestExecutionContextHelper.CreateExecutionContext(
            new DirectoryInfo(AppContext.BaseDirectory),
            identityChannel: identityChannel,
            logFilePath: logFilePath,
            identityVersion: identityVersion,
            identityOverridden: identityOverridden,
            homeDirectory: homeDirectory);

        // Construct a real graceful-shutdown window so the contract matches production:
        // GuestAppHostProject requires it even when a test exits the Run path early
        // (e.g. via FailedToBuildArtifacts) without exercising shutdown. The test fake stands in for
        // ConsoleCancellationManager so the fixture doesn't register process-global OS signal handlers;
        // none of the tests here drive the launcher or AppHostServerSession paths that would fire it.
        var shutdownWindow = new TestGracefulShutdownWindow();
        var configurationService = new TestConfigurationService
        {
            OnGetConfigurationFromDirectory = (key, _) => effectiveConfiguration[key.Replace('.', ':')]
        };
        var fileLoggerProvider = new FileLoggerProvider(logFilePath, new TestStartupErrorWriter());
        _fileLoggerProviders.Add(fileLoggerProvider);

        return new GuestAppHostProject(
            language: language,
            interactionService: interactionService ?? new TestInteractionService(),
            backchannel: backchannel ?? new TestAppHostBackchannel(),
            appHostServerProjectFactory: appHostServerProjectFactory ?? new TestAppHostServerProjectFactory(),
            certificateService: new TestCertificateService(),
            runner: new TestDotNetCliRunner(),
            childProcessFactory: childProcessFactory ?? TestChildProcessFactory.CreateForCliGuardian(
                effectiveEnvironment, _loggerFactory.CreateLogger<CliChildProcessFactory>()),
            packagingService: new TestPackagingService(),
            configuration: effectiveConfiguration,
            features: new Features(effectiveConfiguration, NullLogger<Features>.Instance),
            languageDiscovery: new TestLanguageDiscovery(),
            executionContext: executionContext,
            environment: effectiveEnvironment,
            appHostConfigurationProjector: new AppHostConfigurationProjector(
                configurationService,
                effectiveEnvironment),
            temporaryStorage: new Aspire.Shared.TemporaryStorage(),
            logger: NullLogger<GuestAppHostProject>.Instance,
            fileLoggerProvider: fileLoggerProvider,
            profilingTelemetry: _profilingTelemetry,
            gracefulShutdownSignaler: new NoOpGracefulSignaler(),
            shutdownService: shutdownWindow,
            serverSessionFactory: serverSessionFactory ?? new FakeAppHostServerSessionFactory(),
            timeProvider: TimeProvider.System);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public async Task ConfigureCertificateBundleEnvironmentAsync_SetsEnvironmentVariable_WhenExistingValueIsNotUsable(string? existingValue)
    {
        var project = CreateGuestAppHostProject();
        var envVars = new Dictionary<string, string>();
        if (existingValue is not null)
        {
            envVars["NODE_EXTRA_CA_CERTS"] = existingValue;
        }

        await project.ConfigureCertificateBundleEnvironmentAsync(
            envVars,
            _workspace.WorkspaceRoot,
            "/path/to/cert.pem",
            "NODE_EXTRA_CA_CERTS",
            "typescript-nodejs",
            TestContext.Current.CancellationToken);

        Assert.Equal("/path/to/cert.pem", envVars["NODE_EXTRA_CA_CERTS"]);
    }

    [Fact]
    public async Task ConfigureCertificateBundleEnvironmentAsync_ReusesDevCertificate_WhenAlreadyConfigured()
    {
        var devCertificatePath = Path.Combine(_workspace.WorkspaceRoot.FullName, "aspire-dev-cert.pem");
        var project = CreateGuestAppHostProject();
        var envVars = new Dictionary<string, string>
        {
            ["NODE_EXTRA_CA_CERTS"] = Path.GetFileName(devCertificatePath)
        };

        await project.ConfigureCertificateBundleEnvironmentAsync(
            envVars,
            _workspace.WorkspaceRoot,
            devCertificatePath,
            "NODE_EXTRA_CA_CERTS",
            "typescript-nodejs",
            TestContext.Current.CancellationToken);

        Assert.Equal(devCertificatePath, envVars["NODE_EXTRA_CA_CERTS"]);
        Assert.False(Directory.Exists(Path.Combine(_workspace.WorkspaceRoot.FullName, "bundles")));
    }

    [Fact]
    public async Task ConfigureCertificateBundleEnvironmentAsync_UsesCaseInsensitivePathComparisonOnWindows()
    {
        var devCertificatePath = Path.Combine(_workspace.WorkspaceRoot.FullName, "aspire-dev-cert.pem");
        var project = CreateGuestAppHostProject(environment: TestEnvironment.CreateWindows());
        var envVars = new Dictionary<string, string>
        {
            ["NODE_EXTRA_CA_CERTS"] = devCertificatePath.ToUpperInvariant()
        };

        await project.ConfigureCertificateBundleEnvironmentAsync(
            envVars,
            _workspace.WorkspaceRoot,
            devCertificatePath,
            "NODE_EXTRA_CA_CERTS",
            "typescript-nodejs",
            TestContext.Current.CancellationToken);

        Assert.Equal(devCertificatePath, envVars["NODE_EXTRA_CA_CERTS"]);
    }

    [Fact]
    public async Task ConfigureCertificateBundleEnvironmentAsync_DoesNotAssumeMacOSPathsAreCaseInsensitive()
    {
        var lowerCaseDirectory = Path.Combine(_workspace.WorkspaceRoot.FullName, "certificates");
        var upperCaseDirectory = Path.Combine(_workspace.WorkspaceRoot.FullName, "CERTIFICATES");
        Directory.CreateDirectory(lowerCaseDirectory);
        Directory.CreateDirectory(upperCaseDirectory);
        var devCertificatePath = Path.Combine(lowerCaseDirectory, "aspire.pem");
        var existingBundlePath = Path.Combine(upperCaseDirectory, "ASPIRE.PEM");
        await File.WriteAllTextAsync(existingBundlePath, "existing certificate", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(devCertificatePath, "development certificate", TestContext.Current.CancellationToken);
        var expectedDevCertificateContents = await File.ReadAllBytesAsync(devCertificatePath, TestContext.Current.CancellationToken);
        var expectedExistingBundleContents = await File.ReadAllBytesAsync(existingBundlePath, TestContext.Current.CancellationToken);
        byte[] expectedBundleContents = [.. expectedDevCertificateContents, (byte)'\n', .. expectedExistingBundleContents];
        var project = CreateGuestAppHostProject(environment: TestEnvironment.CreateMacOS());
        var envVars = new Dictionary<string, string>
        {
            ["NODE_EXTRA_CA_CERTS"] = existingBundlePath
        };

        await project.ConfigureCertificateBundleEnvironmentAsync(
            envVars,
            _workspace.WorkspaceRoot,
            devCertificatePath,
            "NODE_EXTRA_CA_CERTS",
            "typescript-nodejs",
            TestContext.Current.CancellationToken);

        Assert.NotEqual(devCertificatePath, envVars["NODE_EXTRA_CA_CERTS"]);
        Assert.Equal(
            expectedBundleContents,
            await File.ReadAllBytesAsync(envVars["NODE_EXTRA_CA_CERTS"], TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ConfigureCertificateBundleEnvironmentAsync_DoesNotSet_WhenPemPathIsNull()
    {
        var project = CreateGuestAppHostProject();
        var envVars = new Dictionary<string, string>();

        await project.ConfigureCertificateBundleEnvironmentAsync(
            envVars,
            _workspace.WorkspaceRoot,
            devCertPemPath: null,
            environmentVariableName: "NODE_EXTRA_CA_CERTS",
            cacheFilePrefix: "typescript-nodejs",
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(envVars.ContainsKey("NODE_EXTRA_CA_CERTS"));
    }

    [Fact]
    public async Task ConfigureCertificateBundleEnvironmentAsync_CreatesAndReusesCombinedBundle_WhenAlreadySet()
    {
        const string certificateBundleEnvironmentVariable = "NODE_EXTRA_CA_CERTS";
        const string configuredNodeExtraCaCertsKey = "Node_Extra_Ca_Certs";
        var homeDirectory = _workspace.CreateDirectory("bundle-home");
        var existingBundlePath = Path.Combine(_workspace.WorkspaceRoot.FullName, "existing-ca-certs.pem");
        var inheritedBundlePath = Path.Combine(_workspace.WorkspaceRoot.FullName, "inherited-ca-certs.pem");
        var devCertificateDirectory = Path.Combine(homeDirectory.FullName, ".aspire", "dev-certs");
        var devCertificatePath = Path.Combine(devCertificateDirectory, "aspire-dev-cert.pem");
        const string existingBundleContents = "-----BEGIN CERTIFICATE-----\nexisting\n-----END CERTIFICATE-----\n";
        const string inheritedBundleContents = "-----BEGIN CERTIFICATE-----\ninherited\n-----END CERTIFICATE-----\n";
        const string devCertificateContents = "-----BEGIN CERTIFICATE-----\ndev\n-----END CERTIFICATE-----";
        Directory.CreateDirectory(devCertificateDirectory);
        await File.WriteAllTextAsync(existingBundlePath, existingBundleContents, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(inheritedBundlePath, inheritedBundleContents, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(devCertificatePath, devCertificateContents, TestContext.Current.CancellationToken);

        var environment = TestEnvironment.CreateWindows(new Dictionary<string, string?>
        {
            [certificateBundleEnvironmentVariable] = inheritedBundlePath
        });
        var project = CreateGuestAppHostProject(environment: environment, homeDirectory: homeDirectory);
        var envVars = new Dictionary<string, string>
        {
            [certificateBundleEnvironmentVariable] = inheritedBundlePath,
            [configuredNodeExtraCaCertsKey] = Path.GetFileName(existingBundlePath)
        };
        var expectedBundleContents = Encoding.UTF8.GetBytes($"{devCertificateContents}\n{existingBundleContents}");
        var expectedHash = Convert.ToHexString(XxHash128.Hash(expectedBundleContents)).ToLowerInvariant();
        var expectedBundlePath = Path.Combine(
            homeDirectory.FullName,
            ".aspire",
            "dev-certs",
            "bundles",
            $"typescript-nodejs-{expectedHash}.pem");

        await project.ConfigureCertificateBundleEnvironmentAsync(
            envVars,
            _workspace.WorkspaceRoot,
            devCertificatePath,
            certificateBundleEnvironmentVariable,
            "typescript-nodejs",
            TestContext.Current.CancellationToken);

        Assert.Equal(expectedBundlePath, envVars[certificateBundleEnvironmentVariable]);
        Assert.DoesNotContain(configuredNodeExtraCaCertsKey, envVars.Keys);
        Assert.Equal(expectedBundleContents, await File.ReadAllBytesAsync(expectedBundlePath, TestContext.Current.CancellationToken));

        var cachedWriteTime = DateTime.UtcNow.AddDays(-1);
        File.SetLastWriteTimeUtc(expectedBundlePath, cachedWriteTime);
        cachedWriteTime = File.GetLastWriteTimeUtc(expectedBundlePath);
        envVars.Remove(certificateBundleEnvironmentVariable);
        envVars[configuredNodeExtraCaCertsKey] = Path.GetFileName(existingBundlePath);
        await project.ConfigureCertificateBundleEnvironmentAsync(
            envVars,
            _workspace.WorkspaceRoot,
            devCertificatePath,
            certificateBundleEnvironmentVariable,
            "typescript-nodejs",
            TestContext.Current.CancellationToken);

        Assert.Equal(cachedWriteTime, File.GetLastWriteTimeUtc(expectedBundlePath));
        Assert.DoesNotContain(configuredNodeExtraCaCertsKey, envVars.Keys);

        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                File.GetUnixFileMode(Path.GetDirectoryName(expectedBundlePath)!));
            Assert.Equal(
                UnixFileMode.UserRead | UnixFileMode.UserWrite,
                File.GetUnixFileMode(expectedBundlePath));
        }
    }

    [Fact]
    public async Task ConfigureCertificateBundleEnvironmentAsync_PreservesExistingBundle_WhenCombinationFails()
    {
        var interactionService = new TestInteractionService();
        var project = CreateGuestAppHostProject(interactionService: interactionService);
        var devCertificatePath = Path.Combine(_workspace.WorkspaceRoot.FullName, "aspire-dev-cert.pem");
        await File.WriteAllTextAsync(devCertificatePath, "dev certificate", TestContext.Current.CancellationToken);
        var envVars = new Dictionary<string, string>
        {
            ["NODE_EXTRA_CA_CERTS"] = "missing-ca-certs.pem"
        };

        await project.ConfigureCertificateBundleEnvironmentAsync(
            envVars,
            _workspace.WorkspaceRoot,
            devCertificatePath,
            "NODE_EXTRA_CA_CERTS",
            "typescript-nodejs",
            TestContext.Current.CancellationToken);

        Assert.Equal("missing-ca-certs.pem", envVars["NODE_EXTRA_CA_CERTS"]);
        Assert.Single(interactionService.DisplayedMessages);
        Assert.Contains("existing certificate bundle will be used unchanged", interactionService.DisplayedMessages[0].Message);
    }

    private static async Task InvokeStartBackchannelConnectionAsync(
        GuestAppHostProject project,
        IAppHostServerSession serverSession,
        TaskCompletionSource<IAppHostCliBackchannel> backchannelCompletionSource,
        CancellationToken cancellationToken = default)
    {
        var method = typeof(GuestAppHostProject).GetMethod(
            "StartBackchannelConnectionAsync",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(method);

        var task = Assert.IsAssignableFrom<Task>(method.Invoke(project, [
            serverSession,
            "fake.sock",
            backchannelCompletionSource,
            false,
            default(System.Diagnostics.ActivityContext),
            cancellationToken,
            null
        ]));
        await task.DefaultTimeout();
    }

    private sealed class NoOpGracefulSignaler : IProcessTreeGracefulShutdownSignaler
    {
        public Task<bool> RequestProcessTreeGracefulShutdownAsync(int pid, DateTimeOffset? startTime, bool includeStartTimeForDcp, CancellationToken cancellationToken)
            => Task.FromResult(true);
    }
}
