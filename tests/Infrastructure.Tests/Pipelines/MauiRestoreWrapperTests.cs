// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Xml.Linq;
using Aspire.TestUtilities;
using Xunit;

namespace Infrastructure.Tests;

public sealed class MauiRestoreWrapperTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [RequiresTools(["pwsh"])]
    public async Task RestoreRunsMauiHookOnlyWhenRequested(bool restoreMaui)
    {
        using var workspace = TemporaryWorkspace.Create(output);
        var root = workspace.CreateDirectory("repository with spaces").FullName;
        var eng = Directory.CreateDirectory(Path.Combine(root, "eng")).FullName;
        var common = Directory.CreateDirectory(Path.Combine(eng, "common")).FullName;
        foreach (var path in new[] { "restore.cmd", "eng/build.ps1", "eng/common/build.ps1", "eng/restore-toolset.ps1" })
        {
            File.Copy(Path.Combine(RepoRoot.Path, path), Path.Combine(root, path));
        }

        await File.WriteAllTextAsync(Path.Combine(root, "Aspire.slnx"), "<Solution />");
        if (OperatingSystem.IsWindows())
        {
            await File.WriteAllTextAsync(Path.Combine(root, "dotnet.cmd"), "@>>\"%~dp0workload-invocations\" echo %*\r\n@exit /b 0\r\n");
        }
        else if (OperatingSystem.IsMacOS())
        {
            var dotnet = Path.Combine(root, "dotnet.sh");
            await File.WriteAllTextAsync(dotnet, """
                #!/bin/sh
                printf '%s\n' "$*" >> "$(dirname "$0")/workload-invocations"
                """);
            File.SetUnixFileMode(dotnet, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        // Keep Arcade's restore hook and argument binding; replace toolset acquisition and MSBuild.
        await File.WriteAllTextAsync(Path.Combine(common, "tools.ps1"), """
            $EngRoot = Split-Path $PSScriptRoot -Parent
            $RepoRoot = Split-Path $EngRoot -Parent
            function InitializeNativeTools {}
            function InitializeToolset { 'Toolset.proj' }
            function MSBuild {
              if ($args -contains '-restoreMaui' -or $args -notcontains '/p:Restore=True') {
                throw "Unexpected MSBuild arguments: $args"
              }
              New-Item -ItemType File -Path (Join-Path $RepoRoot 'restore-executed') | Out-Null
            }
            function Write-PipelineTelemetryError($Category, $Message) { Write-Host $Message }
            function ExitWithExitCode($Code) { exit $Code }
            """);

        var flag = restoreMaui ? "-mauirestore" : "";
        var result = OperatingSystem.IsWindows()
            ? await TestProcessRunner.RunAsync(output, "cmd.exe", ["/d", "/s", "/c", $"restore.cmd {flag} -warnAsError false"], root)
            : await TestProcessRunner.RunAsync(output, "pwsh", ["-NoProfile", "-Command", $"& ./eng/build.ps1 -restore {flag} -warnAsError false; exit $LASTEXITCODE"], root);

        Assert.True(result.ExitCode == 0, result.Output);
        Assert.True(File.Exists(Path.Combine(root, "restore-executed")), result.Output);
        var invocations = Path.Combine(root, "workload-invocations");
        if (restoreMaui && (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()))
        {
            Assert.Equal(["workload install maui"], await File.ReadAllLinesAsync(invocations));
        }
        else
        {
            Assert.False(File.Exists(invocations));
        }

        var solution = Path.Combine(root, "playground", "AspireWithMaui", "AspireWithMaui.slnx");
        Assert.Equal(restoreMaui, File.Exists(solution));
        if (restoreMaui)
        {
            Assert.Contains(XDocument.Load(solution).Descendants("Project"),
                project => ((string?)project.Attribute("Path"))?.EndsWith("/AspireWithMaui.MauiClient.csproj", StringComparison.Ordinal) == true);
        }
    }
}
