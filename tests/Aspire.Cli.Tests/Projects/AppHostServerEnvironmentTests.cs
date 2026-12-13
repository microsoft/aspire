// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using Aspire.Cli.DotNet;
using Aspire.Cli.Layout;
using Aspire.Cli.NuGet;
using Aspire.Cli.Projects;
using Aspire.Cli.Tests.Mcp;
using Aspire.Cli.Tests.TestServices;
using Aspire.Cli.Tests.Utils;
using Aspire.Cli.Utils;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aspire.Cli.Tests.Projects;

public class AppHostServerEnvironmentTests(ITestOutputHelper outputHelper)
{
    [Theory]
    [InlineData("Aspire__Slice")]
    [InlineData("ASPIRE__SLICE")]
    [InlineData("aspire__slice")]
    [InlineData("Aspire:Slice")]
    [InlineData("ASPIRE:SLICE")]
    [InlineData("aspire:slice")]
    public void Apply_RemovesInheritedSliceSpellings(string inheritedName)
    {
        // Model Unix's case-sensitive environment even when this test runs on Windows.
        var environment = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [inheritedName] = "basket",
            ["Aspire__Slice"] = "another-group",
            ["UNRELATED"] = "upper",
            ["unrelated"] = "lower",
            ["Aspire__SliceOther"] = "preserved",
            ["Aspire:SliceOther"] = "also-preserved"
        };

        AppHostServerEnvironment.Apply(environment, new Dictionary<string, string>
        {
            ["Aspire__Slice"] = "catalog"
        });

        Assert.Equal(
            new Dictionary<string, string?>
            {
                ["UNRELATED"] = "upper",
                ["unrelated"] = "lower",
                ["Aspire__SliceOther"] = "preserved",
                ["Aspire:SliceOther"] = "also-preserved",
                ["Aspire__Slice"] = "catalog"
            },
            environment);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Apply_WithoutSliceOverride_PreservesInheritedSelection(bool hasOtherOverrides)
    {
        var environment = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["ASPIRE__SLICE"] = "basket"
        };

        AppHostServerEnvironment.Apply(environment, hasOtherOverrides
            ? new Dictionary<string, string> { ["OTHER"] = "value" }
            : null);

        var expected = new Dictionary<string, string?> { ["ASPIRE__SLICE"] = "basket" };
        if (hasOtherOverrides)
        {
            expected["OTHER"] = "value";
        }
        Assert.Equal(expected, environment);
    }

    [Theory]
    [InlineData("Aspire__Slice", "ASPIRE__SLICE")]
    [InlineData("ASPIRE__SLICE", "Aspire__Slice")]
    [InlineData("Aspire__Slice", "ASPIRE:SLICE")]
    [InlineData("Aspire:Slice", "ASPIRE__SLICE")]
    [InlineData("ASPIRE:SLICE", "Aspire:Slice")]
    public void Apply_ProfileSelectionOverridesInheritedSelection(string profileName, string inheritedName)
    {
        var environment = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [inheritedName] = "inherited"
        };

        AppHostServerEnvironment.Apply(environment, new Dictionary<string, string> { [profileName] = "basket" });

        Assert.Equal(new KeyValuePair<string, string?>(profileName, "basket"), Assert.Single(environment));
    }

    [Theory]
    [InlineData("Aspire__Slice__0")]
    [InlineData("ASPIRE:SLICE:1")]
    [InlineData("aspire__slice__2")]
    public void Apply_RemovesInheritedSliceArrayEntries(string inheritedName)
    {
        var environment = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [inheritedName] = "basket",
            ["Aspire__SliceOther"] = "preserved"
        };

        AppHostServerEnvironment.Apply(environment, new Dictionary<string, string> { ["Aspire__Slice"] = "catalog orders" });

        Assert.Equal(new Dictionary<string, string?>
        {
            ["Aspire__SliceOther"] = "preserved",
            ["Aspire__Slice"] = "catalog orders"
        }, environment);
    }

    [Fact]
    public void Apply_ReplacesInheritedCliSelection()
    {
        var environment = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["ASPIRE__CLISLICE"] = "inherited-slice",
            ["Aspire:CliSlice"] = "inherited-slice",
            ["Aspire:CliSlice:0"] = "inherited-slice",
            ["Aspire__CliSliceOther"] = "preserved"
        };

        AppHostServerEnvironment.Apply(environment, new Dictionary<string, string>
        {
            ["Aspire__CliSlice"] = "catalog basket"
        });

        Assert.Equal(new Dictionary<string, string?>
        {
            ["Aspire__CliSliceOther"] = "preserved",
            ["Aspire__CliSlice"] = "catalog basket"
        }, environment);
    }

    [Fact]
    public void ApplyExplicitSlice_ReplacesEveryScalarSpellingAndKeepsIndexedEntries()
    {
        var environment = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["ASPIRE:SLICE"] = "profile",
            ["Aspire__Slice__0"] = "profile",
            ["aspire:clislice:1"] = "profile",
            ["Aspire__SliceOther"] = "preserved"
        };

        AppHostServerEnvironment.ApplyExplicitSlice(environment, CreateContext("catalog", "basket"));

        Assert.Equal(new Dictionary<string, string>
        {
            ["Aspire__Slice__0"] = "profile",
            ["aspire:clislice:1"] = "profile",
            ["Aspire__SliceOther"] = "preserved",
            ["Aspire__Slice"] = "catalog basket",
            ["Aspire__CliSlice"] = "catalog basket"
        }, environment);
    }

    [Fact]
    public void GetSdkRunSliceOverrides_OverridesOnlyProfileScalars()
    {
        var overrides = AppHostServerEnvironment.GetSdkRunSliceOverrides(CreateContext("catalog", "basket"), new Dictionary<string, string>
        {
            ["ASPIRE:CLISLICE"] = "profile",
            ["Aspire__Slice__0"] = "profile",
            ["aspire:clislice:1"] = "profile",
            ["Aspire__SliceOther"] = "preserved"
        });

        Assert.Equal(new Dictionary<string, string>
        {
            ["Aspire__Slice"] = "catalog basket",
            ["Aspire__CliSlice"] = "catalog basket",
            ["ASPIRE:CLISLICE"] = "catalog basket"
        }, overrides);
    }

    private static AppHostProjectContext CreateContext(params string[] slices) => new()
    {
        AppHostFile = new FileInfo("apphost.cs"),
        WorkingDirectory = new DirectoryInfo("."),
        Slices = slices
    };

    [Theory]
    [InlineData("", null)]
    [InlineData(" ", null)]
    [InlineData("catalog basket", "--slice")]
    public void GetSliceOption_OnlyAValueWithNamesSetsTheSelector(string value, string? expected)
    {
        var actual = AppHostServerEnvironment.GetSliceOption(new Dictionary<string, string>
        {
            ["Aspire__Slice"] = value,
        }, new TestEnvironment());

        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData("Aspire__Slice__0", "catalog")]
    [InlineData("ASPIRE:SLICE:1", "")]
    [InlineData("aspire__clislice__0", " ")]
    public void GetSliceOption_AnyIndexedEntryIsASelector(string name, string value)
    {
        Assert.Equal("--slice", AppHostServerEnvironment.GetSliceOption(
            new Dictionary<string, string> { [name] = value }, new TestEnvironment()));
        Assert.Equal("--slice", AppHostServerEnvironment.GetSliceOption(
            new Dictionary<string, string>(), new TestEnvironment(new Dictionary<string, string?> { [name] = value })));
    }

    [Fact]
    public void GetSliceOption_LaunchSelectionReplacesInheritedIndexedEntries()
    {
        // AppHost server launches remove every inherited spelling once the launch sets the key.
        var inherited = new TestEnvironment(new Dictionary<string, string?> { ["Aspire__Slice__0"] = "catalog" });

        Assert.Null(AppHostServerEnvironment.GetSliceOption(new Dictionary<string, string> { ["Aspire__Slice"] = "" }, inherited));
    }

    [Theory]
    [InlineData("Aspire__Slice__0", "catalog", "Aspire__Slice", "", "--slice")]
    [InlineData("ASPIRE:SLICE:0", "catalog", "Aspire__Slice", "", "--slice")]
    [InlineData("Aspire__CliSlice__0", "", "Aspire__CliSlice", "", "--slice")]
    [InlineData("Aspire__Slice", "catalog", "Aspire__Slice", "", null)]
    [InlineData("Aspire__Slice", "", "Aspire__Slice", "catalog", "--slice")]
    [InlineData("Aspire__Slice__0", "catalog", "Aspire__Slice__0", "", "--slice")]
    public void GetOverlaidSliceOption_KeepsInheritedVariablesTheProfileDoesNotSet(
        string inheritedName, string inheritedValue, string profileName, string profileValue, string? expected)
    {
        var inherited = TestEnvironment.CreateLinux(new Dictionary<string, string?> { [inheritedName] = inheritedValue });

        Assert.Equal(expected, AppHostServerEnvironment.GetOverlaidSliceOption(
            inherited, new Dictionary<string, string> { [profileName] = profileValue }, null));
    }

    [Theory]
    [InlineData(new[] { "--Aspire:Slice=catalog" }, "--slice")]
    [InlineData(new[] { "/aspire:slice", "catalog" }, "--slice")]
    [InlineData(new[] { "Aspire:CliSlice=catalog" }, "--slice")]
    [InlineData(new[] { "--Aspire:Slice:0=" }, "--slice")]
    [InlineData(new[] { "--Aspire:Slice=" }, null)]
    [InlineData(new[] { "--other", "--Aspire:Slice=catalog" }, null)]
    [InlineData(new[] { "Aspire:Slice", "catalog" }, null)]
    [InlineData(new[] { "--environment", "Development" }, null)]
    public void GetArgumentSliceOption_DetectsCommandLineConfigurationSelectors(string[] arguments, string? expected)
    {
        Assert.Equal(expected, AppHostServerEnvironment.GetArgumentSliceOption(arguments));
    }

    [Theory]
    [InlineData(new[] { "--Aspire:CliSlice=basket" }, true)]
    [InlineData(new[] { "/ASPIRE:CLISLICE", "" }, true)]
    [InlineData(new[] { "Aspire:CliSlice:0=basket" }, true)]
    [InlineData(new[] { "--Aspire:Slice=basket" }, false)]
    [InlineData(new[] { "--other", "--Aspire:CliSlice=basket" }, false)]
    public void SetsCliSlice_DetectsAnyCliSliceArgument(string[] arguments, bool expected)
    {
        Assert.Equal(expected, AppHostServerEnvironment.SetsCliSlice(arguments));
    }

    [Theory]
    [InlineData(false, "--slice")]
    [InlineData(true, null)]
    public void GetOverlaidSliceOption_MatchesNamesWithThePlatformCasing(bool windows, string? expected)
    {
        var variables = new Dictionary<string, string?> { ["ASPIRE__SLICE"] = "catalog" };
        var inherited = windows ? TestEnvironment.CreateWindows(variables) : TestEnvironment.CreateLinux(variables);

        Assert.Equal(expected, AppHostServerEnvironment.GetOverlaidSliceOption(
            inherited, new Dictionary<string, string> { ["Aspire__Slice"] = "" }));
    }

    [Theory]
    [InlineData("development", false, "ASPIRE__SLICE")]
    [InlineData("development", true, "ASPIRE__SLICE")]
    [InlineData("prebuilt", false, "ASPIRE__SLICE")]
    [InlineData("prebuilt", true, "ASPIRE__SLICE")]
    [InlineData("native", false, "ASPIRE__SLICE")]
    [InlineData("native", true, "ASPIRE__SLICE")]
    [InlineData("development", false, "ASPIRE:SLICE")]
    [InlineData("development", true, "ASPIRE:SLICE")]
    [InlineData("prebuilt", false, "ASPIRE:SLICE")]
    [InlineData("prebuilt", true, "ASPIRE:SLICE")]
    [InlineData("native", false, "ASPIRE:SLICE")]
    [InlineData("native", true, "ASPIRE:SLICE")]
    public async Task ServerSession_ChildProcessReceivesOnlyOneSliceSelection(string serverKind, bool isolateConsole, string inheritedName)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var layout = new LayoutConfiguration
        {
            LayoutPath = workspace.Path,
            Components = new LayoutComponents { Managed = "." }
        };
        var executable = layout.GetManagedPath()!;
        await File.WriteAllTextAsync(executable, string.Empty);
        var environment = new TestEnvironment();
        var realProcesses = new ProcessExecutionFactory(environment, new Aspire.Shared.TemporaryStorage(), NullLogger<ProcessExecutionFactory>.Instance);
        var processes = new TestProcessExecutionFactory
        {
            CreateExecutionFromStartInfoCallback = (startInfo, options) =>
            {
                // Keep the production server's complete child environment and lifetime options;
                // only substitute a short-lived executable that reports what the child received.
                startInfo.Arguments = string.Empty;
                startInfo.ArgumentList.Clear();
                if (OperatingSystem.IsWindows())
                {
                    startInfo.FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
                    foreach (var argument in new[] { "/D", "/C", "set Aspire__Slice & set Aspire:Slice 2>nul & exit /b 0" })
                    {
                        startInfo.ArgumentList.Add(argument);
                    }
                }
                else
                {
                    startInfo.FileName = "/bin/sh";
                    startInfo.ArgumentList.Add("-c");
                    startInfo.ArgumentList.Add("env | grep -Ei '^Aspire(__|:)Slice='");
                }

                return realProcesses.CreateExecution(startInfo, options);
            }
        };
        var runner = new TestDotNetCliRunner();
        var packaging = MockPackagingServiceFactory.Create();
        IAppHostServerProject project = serverKind switch
        {
            "development" => new DotNetBasedAppHostServerProject(
                workspace.Path, "test.sock", workspace.Path, runner, packaging, processes, environment,
                NullLogger<DotNetBasedAppHostServerProject>.Instance),
            "prebuilt" => new PrebuiltAppHostServer(
                workspace.Path, "test.sock", layout,
                new BundleNuGetService(NullLogger<BundleNuGetService>.Instance, new FakeNuGetClient(), new TestConfigurationService(), new Aspire.Shared.TemporaryStorage()),
                runner, new TestDotNetSdkInstaller(), packaging, TestExecutionContextFactory.CreateTestContext(),
                processes, environment, NullLogger.Instance),
            "native" => new NativeAppHostServerProject(workspace.Path, executable, processes, new Aspire.Shared.TemporaryStorage(), NullLogger.Instance),
            _ => throw new UnreachableException()
        };
        await using var session = new AppHostServerSession(
            project,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [inheritedName] = "basket",
                ["Aspire__Slice"] = "catalog"
            },
            debug: false, environment, NullLogger.Instance, profilingTelemetry: null,
            gracefulShutdownSignaler: null, shutdownService: null, isolateConsole,
            ownsProject: true, TestContext.Current.CancellationToken);

        await session.StartAsync();
        Assert.Equal(0, await session.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.NotNull(session.Output);
        var sliceLines = session.Output.GetLines()
            .Where(line => line.Line.StartsWith("Aspire__Slice=", StringComparison.OrdinalIgnoreCase)
                || line.Line.StartsWith("Aspire:Slice=", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(
            [(OutputLineStream.StdOut, "Aspire__Slice=catalog")],
            sliceLines);
    }
}
