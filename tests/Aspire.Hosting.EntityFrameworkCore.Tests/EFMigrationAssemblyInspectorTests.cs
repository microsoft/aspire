// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIREEXTENSION001, ASPIREPROJECTS001

using Aspire.Hosting.Dotnet;
using Aspire.Hosting.EntityFrameworkCore.Tests.TestServices;
using Aspire.Hosting.Utils;

namespace Aspire.Hosting.EntityFrameworkCore.Tests;

public class EFMigrationAssemblyInspectorTests
{
    [Fact]
    public void TryReadCompiledMigrations_ReadsSingleDbContextMigrations()
    {
        var tempDir = Directory.CreateTempSubdirectory();
        try
        {
            var dllPath = Path.Combine(tempDir.FullName, "MyApp.dll");
            TestMigrationAssemblyBuilder.CreateAssembly(
                dllPath,
                "MyApp",
                new MigrationSpec("MyApp.Migrations.Second", "20250201_Second", "MyApp.Data.AppDbContext"),
                new MigrationSpec("MyApp.Migrations.First", "20250101_First", "MyApp.Data.AppDbContext"));

            var success = EFMigrationAssemblyInspector.TryReadCompiledMigrations(
                dllPath,
                dbContextTypeName: null,
                out var migrationIds,
                out var reason);

            Assert.True(success, reason);
            Assert.Equal(["20250101_First", "20250201_Second"], migrationIds);
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("MyApp.Data.OrdersDbContext")]
    [InlineData("OrdersDbContext")]
    [InlineData("MyApp.Data.OrdersDbContext, MyApp, Version=1.0.0.0")]
    public void TryReadCompiledMigrations_FiltersByDbContextTypeName(string requestedContext)
    {
        var tempDir = Directory.CreateTempSubdirectory();
        try
        {
            var dllPath = Path.Combine(tempDir.FullName, "MyApp.dll");
            TestMigrationAssemblyBuilder.CreateAssembly(
                dllPath,
                "MyApp",
                new MigrationSpec("MyApp.Migrations.UsersInit", "20250101_UsersInit", "MyApp.Data.UsersDbContext"),
                new MigrationSpec("MyApp.Migrations.OrdersInit", "20250102_OrdersInit", "MyApp.Data.OrdersDbContext"),
                new MigrationSpec("MyApp.Migrations.OrdersV2", "20250201_OrdersV2", "MyApp.Data.OrdersDbContext"));

            var success = EFMigrationAssemblyInspector.TryReadCompiledMigrations(
                dllPath,
                requestedContext,
                out var migrationIds,
                out var reason);

            Assert.True(success, reason);
            Assert.Equal(["20250102_OrdersInit", "20250201_OrdersV2"], migrationIds);
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("MyApp.Outer+NestedDbContext")]
    [InlineData("MyApp.Outer.NestedDbContext")]
    [InlineData("NestedDbContext")]
    public void TryReadCompiledMigrations_MatchesNestedDbContextTypes(string requestedContext)
    {
        var tempDir = Directory.CreateTempSubdirectory();
        try
        {
            var dllPath = Path.Combine(tempDir.FullName, "MyApp.dll");
            TestMigrationAssemblyBuilder.CreateAssembly(
                dllPath,
                "MyApp",
                new MigrationSpec("MyApp.Migrations.Init", "20250101_Init", "MyApp.Outer+NestedDbContext"));

            var success = EFMigrationAssemblyInspector.TryReadCompiledMigrations(
                dllPath,
                requestedContext,
                out var migrationIds,
                out var reason);

            Assert.True(success, reason);
            Assert.Equal(["20250101_Init"], migrationIds);
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [Fact]
    public void TryReadCompiledMigrations_IgnoresAbstractGenericAndUnattributedTypes()
    {
        var tempDir = Directory.CreateTempSubdirectory();
        try
        {
            var dllPath = Path.Combine(tempDir.FullName, "MyApp.dll");
            TestMigrationAssemblyBuilder.CreateAssembly(
                dllPath,
                "MyApp",
                new MigrationSpec("MyApp.Migrations.Valid", "20250101_Valid", "MyApp.AppDbContext"),
                new MigrationSpec("MyApp.Migrations.AbstractBase", "20250102_Abstract", "MyApp.AppDbContext", IsAbstract: true),
                new MigrationSpec("MyApp.Migrations.GenericBase", "20250103_Generic", "MyApp.AppDbContext", IsGeneric: true),
                new MigrationSpec("MyApp.Migrations.NoContext", "20250104_NoContext", DbContextTypeName: null));

            var success = EFMigrationAssemblyInspector.TryReadCompiledMigrations(
                dllPath,
                "MyApp.AppDbContext",
                out var migrationIds,
                out var reason);

            Assert.True(success, reason);
            Assert.Equal(["20250101_Valid"], migrationIds);
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [Fact]
    public void TryReadCompiledMigrations_ReturnsFalseWhenAssemblyHasNoMigrations()
    {
        var tempDir = Directory.CreateTempSubdirectory();
        try
        {
            var dllPath = Path.Combine(tempDir.FullName, "EmptyApp.dll");
            TestMigrationAssemblyBuilder.CreateAssembly(dllPath, "EmptyApp");

            var success = EFMigrationAssemblyInspector.TryReadCompiledMigrations(
                dllPath,
                dbContextTypeName: null,
                out var migrationIds,
                out var reason);

            Assert.False(success);
            Assert.Null(migrationIds);
            Assert.Contains("No EF Core migrations", reason);
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [Fact]
    public void TryReadCompiledMigrations_ReturnsFalseWhenMultipleDbContextsAndNoFilterSpecified()
    {
        var tempDir = Directory.CreateTempSubdirectory();
        try
        {
            var dllPath = Path.Combine(tempDir.FullName, "MultiApp.dll");
            TestMigrationAssemblyBuilder.CreateAssembly(
                dllPath,
                "MultiApp",
                new MigrationSpec("MyApp.M1", "20250101_M1", "MyApp.FirstDbContext"),
                new MigrationSpec("MyApp.M2", "20250102_M2", "MyApp.SecondDbContext"));

            var success = EFMigrationAssemblyInspector.TryReadCompiledMigrations(
                dllPath,
                dbContextTypeName: null,
                out var migrationIds,
                out var reason);

            Assert.False(success);
            Assert.Null(migrationIds);
            Assert.Contains("Multiple DbContext types", reason);
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [Fact]
    public void TryReadCompiledMigrations_ReturnsFalseWhenShortContextNameIsAmbiguous()
    {
        var tempDir = Directory.CreateTempSubdirectory();
        try
        {
            var dllPath = Path.Combine(tempDir.FullName, "AmbiguousApp.dll");
            TestMigrationAssemblyBuilder.CreateAssembly(
                dllPath,
                "AmbiguousApp",
                new MigrationSpec("MyApp.M1", "20250101_M1", "MyApp.ModuleA.AppDbContext"),
                new MigrationSpec("MyApp.M2", "20250102_M2", "MyApp.ModuleB.AppDbContext"));

            var success = EFMigrationAssemblyInspector.TryReadCompiledMigrations(
                dllPath,
                "AppDbContext",
                out var migrationIds,
                out var reason);

            Assert.False(success);
            Assert.Null(migrationIds);
            Assert.Contains("matched multiple DbContext types", reason);
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [Fact]
    public void TryReadCompiledMigrations_ReturnsFalseForMissingOrInvalidFile()
    {
        var tempDir = Directory.CreateTempSubdirectory();
        try
        {
            var missingPath = Path.Combine(tempDir.FullName, "DoesNotExist.dll");
            Assert.False(EFMigrationAssemblyInspector.TryReadCompiledMigrations(missingPath, null, out _, out _));

            var invalidPath = Path.Combine(tempDir.FullName, "Corrupt.dll");
            File.WriteAllText(invalidPath, "not a pe image");
            Assert.False(EFMigrationAssemblyInspector.TryReadCompiledMigrations(invalidPath, null, out _, out _));
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [Fact]
    public void ResolveMigrationsAssemblyPath_PrefersBuildTargetAndRespectsCustomAssemblyName()
    {
        var tempDir = Directory.CreateTempSubdirectory();
        try
        {
            var projectPath = Path.Combine(tempDir.FullName, "MyService.csproj");
            File.WriteAllText(projectPath, """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <AssemblyName>Custom.Migrations.Name</AssemblyName>
                  </PropertyGroup>
                </Project>
                """);

            var customTargetDll = Path.Combine(tempDir.FullName, "custom-out", "Custom.Migrations.Name.dll");
            TestMigrationAssemblyBuilder.CreateAssembly(
                customTargetDll,
                "Custom.Migrations.Name",
                new MigrationSpec("M1", "20250101_M1", "MyApp.AppDbContext"));

            using var builder = TestDistributedApplicationBuilder.Create();
            var startup = builder.AddResource(new DotnetProjectResource("api", tempDir.FullName))
                .WithAnnotation(new BuildTargetProjectMetadata(projectPath, customTargetDll));
            var migrations = startup.AddEFMigrations("migrations");

            var resolved = EFMigrationAssemblyInspector.ResolveMigrationsAssemblyPath(
                migrations.Resource,
                projectPath,
                projectPath,
                "Debug",
                "net10.0",
                hasBuildCustomizations: true,
                out _);

            Assert.Equal(customTargetDll, resolved);

            // Without BuildTarget, custom build customizations must bail out rather than probe default bin/.
            var standardBinDll = Path.Combine(tempDir.FullName, "bin", "Debug", "net10.0", "Custom.Migrations.Name.dll");
            TestMigrationAssemblyBuilder.CreateAssembly(
                standardBinDll,
                "Custom.Migrations.Name",
                new MigrationSpec("M1", "20250101_M1", "MyApp.AppDbContext"));

            var startupNoTarget = builder.AddResource(new DotnetProjectResource("api2", tempDir.FullName))
                .WithAnnotation(new BuildTargetProjectMetadata(projectPath, targetPath: null));
            var migrationsNoTarget = startupNoTarget.AddEFMigrations("migrations2");

            Assert.Null(EFMigrationAssemblyInspector.ResolveMigrationsAssemblyPath(
                migrationsNoTarget.Resource,
                projectPath,
                projectPath,
                "Debug",
                "net10.0",
                hasBuildCustomizations: true,
                out _));

            Assert.Equal(standardBinDll, EFMigrationAssemblyInspector.ResolveMigrationsAssemblyPath(
                migrationsNoTarget.Resource,
                projectPath,
                projectPath,
                "Debug",
                "net10.0",
                hasBuildCustomizations: false,
                out _));
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("debug", "net10.0")]
    [InlineData("debug_net10.0", "net10.0")]
    [InlineData("debug_net9.0", "net10.0")]
    [InlineData("debug_win-x64", "net10.0")]
    [InlineData("debug_net10.0_win-x64", "net10.0")]
    public void FindInArtifactsBin_FindsSdkUseArtifactsOutputPivotLayouts(string pivotFolder, string appHostFramework)
    {
        var tempDir = Directory.CreateTempSubdirectory();
        try
        {
            var entryLocation = Path.Combine(tempDir.FullName, "artifacts", "bin", "MyAppHost", "debug", "MyAppHost.dll");
            var projectPath = Path.Combine(tempDir.FullName, "src", "MyService", "MyService.csproj");
            var expectedDll = Path.Combine(tempDir.FullName, "artifacts", "bin", "MyService", pivotFolder, "MyService.dll");
            TestMigrationAssemblyBuilder.CreateAssembly(
                expectedDll,
                "MyService",
                new MigrationSpec("M1", "20250101_M1", "MyApp.AppDbContext"));

            var resolved = EFMigrationAssemblyInspector.FindInArtifactsBin(
                projectPath,
                "Debug",
                appHostFramework,
                "MyService.dll",
                entryLocation);

            Assert.Equal([expectedDll], resolved);
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [Fact]
    public void FindInArtifactsBin_FindsArcadeArtifactsLayout()
    {
        var tempDir = Directory.CreateTempSubdirectory();
        try
        {
            var entryLocation = Path.Combine(tempDir.FullName, "artifacts", "bin", "MyAppHost", "Debug", "net10.0", "MyAppHost.dll");
            var projectPath = Path.Combine(tempDir.FullName, "src", "MyService", "MyService.csproj");
            var expectedDll = Path.Combine(tempDir.FullName, "artifacts", "bin", "MyService", "Debug", "net10.0", "MyService.dll");
            TestMigrationAssemblyBuilder.CreateAssembly(
                expectedDll,
                "MyService",
                new MigrationSpec("M1", "20250101_M1", "MyApp.AppDbContext"));

            var resolved = EFMigrationAssemblyInspector.FindInArtifactsBin(
                projectPath,
                "Debug",
                "net10.0",
                "MyService.dll",
                entryLocation);

            Assert.Equal([expectedDll], resolved);
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [Fact]
    public void ResolveMigrationsAssemblyPath_UsesNewestOutputWhenPreviousLayoutLeftStaleAssembly()
    {
        var tempDir = Directory.CreateTempSubdirectory();
        try
        {
            var staleDll = Path.Combine(tempDir.FullName, "bin", "Debug", "net10.0", "Api.dll");
            var currentDll = Path.Combine(tempDir.FullName, "bin", "Debug", "net10.0", "win-x64", "Api.dll");
            CreateAssemblyWithWriteTime(staleDll, s_buildTime);
            CreateAssemblyWithWriteTime(currentDll, s_buildTime.AddHours(2));
            WriteSource(tempDir, Path.Combine("Migrations", "Second.cs"), "[Migration(\"20250202_Second\")]", s_buildTime.AddHours(1));

            Assert.Equal(currentDll, ResolveWithoutBuildTarget(tempDir, out var failureReason));
            Assert.Null(failureReason);
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [Fact]
    public void ResolveMigrationsAssemblyPath_ReturnsNullWhenMigrationSourceIsNewerThanOnlyAssembly()
    {
        var tempDir = Directory.CreateTempSubdirectory();
        try
        {
            // The project now builds to a location that isn't probed, such as a custom OutputPath.
            var staleDll = Path.Combine(tempDir.FullName, "bin", "Debug", "net10.0", "Api.dll");
            CreateAssemblyWithWriteTime(staleDll, s_buildTime);
            var source = WriteSource(tempDir, Path.Combine("Migrations", "Second.cs"), "[Migration(\"20250202_Second\")]", s_buildTime.AddHours(1));

            Assert.Null(ResolveWithoutBuildTarget(tempDir, out var failureReason));
            Assert.Equal($"Migration source '{source}' is newer than the compiled migrations assembly '{staleDll}'.", failureReason);
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [Fact]
    public void ResolveMigrationsAssemblyPath_IgnoresNewerSourcesThatAreNotMigrations()
    {
        var tempDir = Directory.CreateTempSubdirectory();
        try
        {
            var dll = Path.Combine(tempDir.FullName, "bin", "Debug", "net10.0", "Api.dll");
            CreateAssemblyWithWriteTime(dll, s_buildTime);
            WriteSource(tempDir, "Program.cs", "app.Run();", s_buildTime.AddHours(1));
            WriteSource(tempDir, Path.Combine("obj", "Generated.cs"), "// Migration", s_buildTime.AddHours(1));

            Assert.Equal(dll, ResolveWithoutBuildTarget(tempDir, out _));
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    private static readonly DateTime s_buildTime = new(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static void CreateAssemblyWithWriteTime(string path, DateTime writeTimeUtc)
    {
        TestMigrationAssemblyBuilder.CreateAssembly(path, "Api", new MigrationSpec("M1", "20250101_Initial", "Api.AppDbContext"));
        File.SetLastWriteTimeUtc(path, writeTimeUtc);
    }

    private static string WriteSource(DirectoryInfo projectDir, string relativePath, string content, DateTime writeTimeUtc)
    {
        var path = Path.Combine(projectDir.FullName, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        File.SetLastWriteTimeUtc(path, writeTimeUtc);
        return path;
    }

    private static string? ResolveWithoutBuildTarget(DirectoryInfo projectDir, out string? failureReason)
    {
        var projectPath = Path.Combine(projectDir.FullName, "Api.csproj");
        File.WriteAllText(projectPath, "<Project Sdk=\"Microsoft.NET.Sdk\" />");

        using var builder = TestDistributedApplicationBuilder.Create();
        var migrations = builder.AddResource(new DotnetProjectResource("api", projectDir.FullName))
            .WithAnnotation(new BuildTargetProjectMetadata(projectPath, targetPath: null))
            .AddEFMigrations("migrations");

        return EFMigrationAssemblyInspector.ResolveMigrationsAssemblyPath(
            migrations.Resource,
            projectPath,
            projectPath,
            "Debug",
            "net10.0",
            hasBuildCustomizations: false,
            out failureReason);
    }

    private sealed class BuildTargetProjectMetadata(string projectPath, string? targetPath) : IProjectMetadata
    {
        public string ProjectPath => projectPath;
        public ProjectBuildTarget? BuildTarget => targetPath is not null ? new ProjectBuildTarget(targetPath, useAppHost: false) : null;
    }
}
