// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text;
using System.Xml.Linq;
using Aspire.TestUtilities;
using Xunit;

namespace Infrastructure.Tests;

public sealed class MauiRestoreWrapperTests(ITestOutputHelper output)
{
    private const string ExistingSolution = """
        <Solution>
          <Configurations>
            <Platform Name="x86" />
          </Configurations>
        </Solution>
        """;

    [Theory]
    [InlineData(null, false, true, false, false)]
    [InlineData(null, true, true, false, false)]
    [InlineData("-build", true, true, true, false)]
    [InlineData("-build -res", true, true, true, false)]
    [InlineData("-build -rest", true, true, true, false)]
    [InlineData("-build -resto", true, true, true, false)]
    [InlineData("-build -restor", true, true, true, false)]
    [InlineData("-build -restore", true, true, true, false)]
    [InlineData("-b", false, false, true, false)]
    [InlineData("-b", true, true, true, false)]
    [InlineData("-b -r", true, true, true, false)]
    [InlineData("-r", true, true, false, false)]
    [InlineData("-bu", true, true, true, true)]
    [InlineData("-bundle", true, true, true, true)]
    [RequiresTools(["pwsh"])]
    public Task RestoreRunsMauiHookOnlyWhenRequested(string? buildArguments, bool restoreMaui, bool restore, bool build, bool bundle) =>
        VerifyWrapperAsync(buildArguments, restoreMaui, restore, build, bundle, splat: false, workloadExitCode: 0);

    [Theory]
    [InlineData("-b -r -mauirestore", true, true)]
    [InlineData("-bui -res -maui", true, true)]
    [InlineData("-build -restore -mauirestore", true, true)]
    [InlineData("-r -mauirestore", true, false)]
    [InlineData("-r", false, false)]
    [RequiresTools(["pwsh"])]
    public Task RestoreForwardsOnlyTheRequestedActions(string buildArguments, bool restoreMaui, bool build) =>
        VerifyWrapperAsync(buildArguments, restoreMaui, restore: true, build, bundle: false, splat: true, workloadExitCode: 0);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [RequiresTools(["pwsh"])]
    public Task RestoreContinuesAfterMauiWorkloadInstallFails(bool nativeCommandErrors) =>
        VerifyWrapperAsync(null, restoreMaui: true, restore: true, build: false, bundle: false, splat: false, workloadExitCode: 1, nativeCommandErrors);

    [Theory]
    [InlineData("restore.cmd -mauirestore -restore")]
    [InlineData("build.cmd -mauirestore -restore -r")]
    public async Task WindowsLauncherFailsWhenPowerShellRejectsArguments(string command)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "The batch launchers require Windows.");

        using var workspace = TemporaryWorkspace.Create(output);
        var root = workspace.CreateDirectory("repository with spaces").FullName;
        Directory.CreateDirectory(Path.Combine(root, "eng"));
        foreach (var path in new[] { "restore.cmd", "build.cmd", "eng/build.ps1" })
        {
            File.Copy(Path.Combine(RepoRoot.Path, path), Path.Combine(root, path));
        }

        var result = await TestProcessRunner.RunAsync(output, "cmd.exe", ["/d", "/s", "/c", command], root);

        Assert.Contains("ParameterAlreadyBound", result.Output);
        Assert.True(result.ExitCode == 1, result.Output);
    }

    [Fact]
    public Task WindowsPlaygroundRestorePreservesTheExistingSolution()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "The batch launcher requires Windows.");

        return VerifyWrapperAsync(null, restoreMaui: true, restore: true, build: false, bundle: false, splat: false, workloadExitCode: 0, playgroundLauncher: true);
    }

    [Theory]
    [InlineData("\r\n")]
    [InlineData("\n")]
    [RequiresTools(["bash", "python3"])]
    public async Task BashPlaygroundRestorePreservesTheExistingSolution(string newline)
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("The Bash launcher requires a Unix host.");
            return;
        }

        using var workspace = TemporaryWorkspace.Create(output);
        var root = workspace.CreateDirectory("repository with spaces").FullName;
        var common = Directory.CreateDirectory(Path.Combine(root, "eng", "common")).FullName;
        var playground = await CreatePlaygroundAsync(root);
        await File.WriteAllTextAsync(Path.Combine(root, "Aspire.slnx"), $"<Solution>{newline}</Solution>{newline}");
        foreach (var path in new[] { "playground/AspireWithMaui/restore.sh", "restore.sh", "eng/build.sh", "eng/common/build.sh", "eng/restore-toolset.sh" })
        {
            File.Copy(Path.Combine(RepoRoot.Path, path), Path.Combine(root, path));
        }

        // Keep Arcade's restore hook and argument binding; replace toolset acquisition and MSBuild.
        await File.WriteAllTextAsync(Path.Combine(common, "tools.sh"), """
            eng_root="$(cd "$scriptroot/.." && pwd)"
            repo_root="$(cd "$eng_root/.." && pwd)"
            function InitializeNativeTools { :; }
            function InitializeToolset { _InitializeToolset=Toolset.proj; }
            function MSBuild {
              for arg in "$@"; do
                if [[ "$arg" == /p:Restore=true ]]; then
                  touch "$repo_root/restore-executed"
                fi
              done
            }
            function ExitWithExitCode { exit "$1"; }
            """);
        var dotnet = Path.Combine(root, "dotnet.sh");
        await File.WriteAllTextAsync(dotnet, "#!/bin/sh\nexit 0\n");
        File.SetUnixFileMode(dotnet, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var result = await TestProcessRunner.RunAsync(output, "bash", [Path.Combine(playground, "restore.sh")], root,
            new Dictionary<string, string> { ["TreatWarningsAsErrors"] = "false", ["restore_maui"] = "false" });

        Assert.True(result.ExitCode == 0, result.Output);
        Assert.True(File.Exists(Path.Combine(root, "restore-executed")), result.Output);
        await VerifySolutionAsync(playground, restoreMaui: true);
    }

    private async Task VerifyWrapperAsync(string? buildArguments, bool restoreMaui, bool restore, bool build, bool bundle, bool splat, int workloadExitCode, bool nativeCommandErrors = false, bool playgroundLauncher = false)
    {
        using var workspace = TemporaryWorkspace.Create(output);
        var root = workspace.CreateDirectory("repository with spaces").FullName;
        var eng = Directory.CreateDirectory(Path.Combine(root, "eng")).FullName;
        var common = Directory.CreateDirectory(Path.Combine(eng, "common")).FullName;
        foreach (var path in new[] { "restore.cmd", "build.cmd", "dotnet.cmd", "eng/build.ps1", "eng/common/build.ps1", "eng/restore-toolset.ps1" })
        {
            File.Copy(Path.Combine(RepoRoot.Path, path), Path.Combine(root, path));
        }

        var playground = await CreatePlaygroundAsync(root);
        if (playgroundLauncher)
        {
            File.Copy(Path.Combine(RepoRoot.Path, "playground", "AspireWithMaui", "restore.cmd"), Path.Combine(playground, "restore.cmd"));
        }

        await File.WriteAllTextAsync(Path.Combine(root, "Aspire.slnx"), "<Solution />");
        await File.WriteAllTextAsync(Path.Combine(eng, "Bundle.proj"), """
            <Project DefaultTargets="Build">
              <Target Name="Build">
                <Touch Files="$(MSBuildProjectDirectory)/../bundle-executed" AlwaysCreate="true" />
              </Target>
            </Project>
            """);
        if (OperatingSystem.IsMacOS())
        {
            var dotnet = Path.Combine(root, "dotnet.sh");
            await File.WriteAllTextAsync(dotnet, """
                #!/bin/sh
                printf '%s\n' "$*" >> "$(dirname "$0")/workload-invocations"
                printf '%s\n' "Workload diagnostic" >&2
                exit "$ASPIRE_TEST_WORKLOAD_EXIT_CODE"
                """);
            File.SetUnixFileMode(dotnet, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        // Keep Arcade's restore hook and argument binding; replace toolset acquisition and MSBuild.
        await File.WriteAllTextAsync(Path.Combine(common, "tools.ps1"), """
            $EngRoot = Split-Path $PSScriptRoot -Parent
            $RepoRoot = Split-Path $EngRoot -Parent
            function InitializeDotNetCli {
              $sdk = New-Item -ItemType Directory -Path (Join-Path $RepoRoot 'stub sdk') -Force
              $toolset = New-Item -ItemType Directory -Path (Join-Path $RepoRoot 'artifacts/toolset') -Force
              $dotnet = Join-Path $sdk.FullName 'dotnet.exe'
              if (-not (Test-Path $dotnet)) {
                Add-Type -OutputAssembly $dotnet -OutputType ConsoleApplication -TypeDefinition @'
            using System;
            using System.IO;

            public static class StubSdk
            {
                public static int Main(string[] args)
                {
                    File.AppendAllLines("workload-invocations", new[] { string.Join(" ", args) });
                    Console.Error.WriteLine("Workload diagnostic");
                    return int.Parse(Environment.GetEnvironmentVariable("ASPIRE_TEST_WORKLOAD_EXIT_CODE"));
                }
            }
            '@
              }
              Set-Content -Path (Join-Path $toolset.FullName 'sdk.txt') -Value $sdk.FullName
            }
            function InitializeNativeTools {}
            function InitializeToolset { 'Toolset.proj' }
            function MSBuild {
              if ($args -contains '-restoreMaui' -or $args -match '^-mau') {
                throw "Unexpected MSBuild arguments: $args"
              }
              if ($args -contains '/p:Restore=True') {
                New-Item -ItemType File -Path (Join-Path $RepoRoot 'restore-executed') | Out-Null
              }
              if ($args -contains '/p:Build=True') {
                New-Item -ItemType File -Path (Join-Path $RepoRoot 'build-executed') | Out-Null
              }
            }
            function Write-PipelineTelemetryError($Category, $Message) { Write-Host $Message }
            function ExitWithExitCode($Code) { exit $Code }
            """);

        var flag = restoreMaui && !splat ? "-mauirestore" : "";
        var launcher = buildArguments is null ? "restore.cmd" : $"build.cmd {buildArguments}";
        var action = buildArguments ?? "-restore";
        // The bundle target uses dotnet from PATH, not the SDK stub used for the workload.
        var environment = new Dictionary<string, string>
        {
            ["PATH"] = $"{Path.Combine(RepoRoot.Path, ".dotnet")}{Path.PathSeparator}{Environment.GetEnvironmentVariable("PATH")}",
            ["ASPIRE_TEST_WORKLOAD_EXIT_CODE"] = workloadExitCode.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };
        ProcessResult result;
        if (playgroundLauncher)
        {
            environment["TreatWarningsAsErrors"] = "false";
            result = await TestProcessRunner.RunAsync(output, "cmd.exe", ["/d", "/s", "/c", @"playground\AspireWithMaui\restore.cmd"], root, environment);
        }
        else if (splat || nativeCommandErrors)
        {
            environment["ASPIRE_TEST_FORWARDED_ACTIONS"] = action;
            var script = $$"""
                $PSNativeCommandUseErrorActionPreference = {{(nativeCommandErrors ? "$true" : "$false")}}
                $actions = $env:ASPIRE_TEST_FORWARDED_ACTIONS.Split(' ')
                & ./eng/build.ps1 {{flag}} -warnAsError false @actions
                exit $LASTEXITCODE
                """;
            result = OperatingSystem.IsWindows() && !nativeCommandErrors
                ? await TestProcessRunner.RunAsync(output, "powershell", ["-ExecutionPolicy", "Bypass", "-NoProfile", "-Command", script], root, environment)
                : await TestProcessRunner.RunAsync(output, "pwsh", ["-NoProfile", "-Command", script], root, environment);
        }
        else
        {
            result = OperatingSystem.IsWindows()
                ? await TestProcessRunner.RunAsync(output, "cmd.exe", ["/d", "/s", "/c", $"{launcher} {flag} -warnAsError false"], root, environment)
                : await TestProcessRunner.RunAsync(output, "pwsh", ["-NoProfile", "-Command", $"& ./eng/build.ps1 {action} {flag} -warnAsError false; exit $LASTEXITCODE"], root, environment);
        }

        Assert.True(result.ExitCode == 0, result.Output);
        Assert.Equal(restore, File.Exists(Path.Combine(root, "restore-executed")));
        Assert.Equal(build, File.Exists(Path.Combine(root, "build-executed")));
        Assert.Equal(bundle, File.Exists(Path.Combine(root, "bundle-executed")));
        var invocations = Path.Combine(root, "workload-invocations");
        if (restoreMaui && (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()))
        {
            Assert.Equal(["workload install maui"], await File.ReadAllLinesAsync(invocations));
            Assert.Contains("Workload diagnostic", result.Output);
            Assert.Contains(workloadExitCode == 0 ? "MAUI workload installed successfully." : "Failed to install MAUI workload.", result.Output);
        }
        else
        {
            Assert.False(File.Exists(invocations));
        }

        await VerifySolutionAsync(playground, restoreMaui);
    }

    private static async Task<string> CreatePlaygroundAsync(string root)
    {
        var playground = Directory.CreateDirectory(Path.Combine(root, "playground", "AspireWithMaui")).FullName;
        await File.WriteAllTextAsync(Path.Combine(playground, "AspireWithMaui.slnx"), ExistingSolution);
        return playground;
    }

    private static async Task VerifySolutionAsync(string playground, bool restoreMaui)
    {
        Assert.Equal(Encoding.UTF8.GetBytes(ExistingSolution), await File.ReadAllBytesAsync(Path.Combine(playground, "AspireWithMaui.slnx")));
        Assert.Equal(["AspireWithMaui.slnx"], Directory.GetFiles(playground, "*.slnx").Select(Path.GetFileName));
        var solution = Path.Combine(playground, ".generated", "AspireWithMaui.slnx");
        Assert.Equal(restoreMaui, File.Exists(solution));
        if (restoreMaui)
        {
            var clientProjectPath = Assert.Single(XDocument.Load(solution).Descendants("Project")
                .Select(project => (string?)project.Attribute("Path")),
                path => path?.EndsWith("/AspireWithMaui.MauiClient.csproj", StringComparison.Ordinal) == true);
            Assert.Equal("../AspireWithMaui.MauiClient/AspireWithMaui.MauiClient.csproj", clientProjectPath);
        }
    }
}
