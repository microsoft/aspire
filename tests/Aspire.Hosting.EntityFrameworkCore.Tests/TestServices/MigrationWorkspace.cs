// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIREEXTENSION001

namespace Aspire.Hosting.EntityFrameworkCore.Tests.TestServices;

internal sealed class MigrationWorkspace : IDisposable
{
    private readonly DirectoryInfo _dir;

    public string ProjectPath { get; }
    public string DllPath { get; }

    public MigrationWorkspace(string dbContextTypeName, params string[] migrationIds)
    {
        _dir = Directory.CreateTempSubdirectory();
        ProjectPath = Path.Combine(_dir.FullName, "TestApp.csproj");
        File.WriteAllText(ProjectPath, "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        DllPath = Path.Combine(_dir.FullName, "TestApp.dll");

        var specs = migrationIds
            .Select((id, idx) => new MigrationSpec($"TestApp.Migrations.Migration{idx}", id, dbContextTypeName))
            .ToArray();
        TestMigrationAssemblyBuilder.CreateAssembly(DllPath, "TestApp", specs);
    }

    public void Dispose() => _dir.Delete(recursive: true);
}

internal sealed class TargetProjectMetadata(string projectPath, string? targetDllPath) : IProjectMetadata
{
    public string ProjectPath => projectPath;
    public ProjectBuildTarget? BuildTarget { get; } = targetDllPath is not null ? new(targetDllPath, useAppHost: false) : null;
}
