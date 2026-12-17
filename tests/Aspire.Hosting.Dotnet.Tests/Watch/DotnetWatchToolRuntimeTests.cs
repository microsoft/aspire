// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Hosting.Dotnet.Watch;
using Aspire.Shared.DotnetWatch;
using Semver;

namespace Aspire.Hosting.Dotnet.Tests.Watch;

public class DotnetWatchToolRuntimeTests(ITestOutputHelper outputHelper)
{
    private const string NetCore = "Microsoft.NETCore.App";
    private const string AspNetCore = "Microsoft.AspNetCore.App";

    [Fact]
    public void ParsesListRuntimesOutput()
    {
        var output =
            "Microsoft.AspNetCore.App 10.0.16 [/usr/local/share/dotnet/shared/Microsoft.AspNetCore.App]\r\n" +
            "\r\n" +
            "Microsoft.NETCore.App 11.0.0-rc.2.26504.105 [C:\\Program Files\\dotnet\\shared\\Microsoft.NETCore.App]\r\n" +
            "Microsoft.NETCore.App not-a-version [/usr/share/dotnet/shared/Microsoft.NETCore.App]\n" +
            "An unrelated line\n" +
            "Microsoft.WindowsDesktop.App 10.0.5 [C:\\Program Files\\dotnet\\shared\\Microsoft.WindowsDesktop.App]";

        var frameworks = DotnetWatchPayload.ParseListRuntimes(output);

        Assert.Equal(
            [
                new("Microsoft.AspNetCore.App", SemVersion.Parse("10.0.16", SemVersionStyles.Strict), "/usr/local/share/dotnet/shared/Microsoft.AspNetCore.App"),
                new(NetCore, SemVersion.Parse("11.0.0-rc.2.26504.105", SemVersionStyles.Strict), "C:\\Program Files\\dotnet\\shared\\Microsoft.NETCore.App"),
                new("Microsoft.WindowsDesktop.App", SemVersion.Parse("10.0.5", SemVersionStyles.Strict), "C:\\Program Files\\dotnet\\shared\\Microsoft.WindowsDesktop.App"),
            ],
            frameworks);
    }

    [Theory]
    // A prerelease never satisfies a newer prerelease or its release: the host never rolls back.
    [InlineData("11.0.0-rc.2", "11.0.0-rc.1", "Minor", false)]
    [InlineData("11.0.0", "11.0.0-rc.2", "Minor", false)]
    // A prerelease rolls forward to later prereleases and to releases.
    [InlineData("11.0.0-rc.2", "11.0.0-rc.3", "Minor", true)]
    [InlineData("11.0.0-rc.2", "11.0.1", "Minor", true)]
    [InlineData("11.0.0-rc.2", "11.0.0-rc.3", "Disable", false)]
    // A release rolls forward to a prerelease when no release qualifies.
    [InlineData("10.0.0", "10.0.1-preview.1", "Minor", true)]
    [InlineData("10.0.0", "10.0.0", "Disable", true)]
    [InlineData("10.0.0", "10.0.16", "Disable", false)]
    [InlineData("10.0.0", "10.0.16", "LatestPatch", true)]
    [InlineData("10.0.0", "10.1.0", "LatestPatch", false)]
    [InlineData("10.0.0", "10.1.0", "Minor", true)]
    [InlineData("10.0.0", "10.1.0", "LatestMinor", true)]
    [InlineData("10.0.0", "11.0.0", "Minor", false)]
    [InlineData("10.0.0", "11.0.0", "Major", true)]
    [InlineData("10.0.0", "11.0.0", "LatestMajor", true)]
    [InlineData("10.0.16", "10.0.14", "Major", false)]
    [InlineData("10.0.16", "9.0.10", "LatestMajor", false)]
    public void RuntimeIsFoundUnderTheRollForwardPolicy(string required, string installed, string rollForward, bool found)
    {
        var runtimeConfig = CreateRuntimeConfig(required);

        var missing = Resolve(
            runtimeConfig,
            [CreateInstalled(installed)],
            environmentRollForward: null,
            commandLineRollForward: DotnetWatchPayload.ParseRollForward(rollForward));

        Assert.Equal(found, missing.Count == 0);
    }

    [Theory]
    // The default policy is Minor.
    [InlineData(null, null, null, null, "10.1.0", true)]
    [InlineData(null, null, null, null, "11.0.0", false)]
    // A framework reference's own policy beats the file's.
    [InlineData("Disable", "Major", null, null, "11.0.0", true)]
    [InlineData("Major", "Disable", null, null, "10.0.16", false)]
    // DOTNET_ROLL_FORWARD beats the file and the framework reference.
    [InlineData("Major", "Major", "Disable", null, "10.0.16", false)]
    [InlineData("Disable", "Disable", "LatestMajor", null, "11.0.0", true)]
    // --roll-forward beats everything.
    [InlineData("Disable", "Disable", "Disable", "Minor", "10.0.16", true)]
    [InlineData(null, null, "LatestMajor", "Minor", "11.0.0", false)]
    public void RollForwardSettingsFollowTheHostPrecedence(
        string? fileRollForward,
        string? frameworkRollForward,
        string? environmentRollForward,
        string? commandLineRollForward,
        string installed,
        bool found)
    {
        var runtimeConfig = new DotnetRuntimeConfig(
            "test.runtimeconfig.json",
            [new(NetCore, ParseVersion("10.0.0"), DotnetWatchPayload.ParseRollForward(frameworkRollForward), ApplyPatches: null)],
            DotnetWatchPayload.ParseRollForward(fileRollForward),
            ApplyPatches: null);

        var missing = Resolve(
            runtimeConfig,
            [CreateInstalled(installed)],
            DotnetWatchPayload.ParseRollForward(environmentRollForward),
            DotnetWatchPayload.ParseRollForward(commandLineRollForward));

        Assert.Equal(found, missing.Count == 0);
    }

    [Fact]
    public void EveryFrameworkMustBeFoundByName()
    {
        var runtimeConfig = new DotnetRuntimeConfig(
            "test.runtimeconfig.json",
            [
                new(NetCore, ParseVersion("10.0.0"), RollForward: null, ApplyPatches: null),
                new(AspNetCore, ParseVersion("10.0.0"), RollForward: null, ApplyPatches: null),
            ],
            RollForward: null,
            ApplyPatches: null);

        // Framework names are case-sensitive, as in the host.
        var missing = Resolve(
            runtimeConfig,
            [CreateInstalled("10.0.16"), new("microsoft.aspnetcore.app", ParseVersion("10.0.16"), "/dotnet/shared/microsoft.aspnetcore.app")],
            environmentRollForward: null,
            commandLineRollForward: DotnetRollForward.Minor);

        Assert.Equal([new DotnetMissingFramework(AspNetCore, ParseVersion("10.0.0"), RequiredBy: null)], missing);
    }

    [Theory]
    // The watcher's runtime configuration references the .NET runtime first; the order makes no difference.
    [InlineData(false)]
    [InlineData(true)]
    public void AFrameworkThatTheSelectedAspNetCoreRequiresMustBeInstalled(bool aspNetCoreFirst)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);

        // The host rolls ASP.NET Core forward to its latest patch, 10.0.16, which requires the .NET runtime 10.0.16. It never
        // selects ASP.NET Core 10.0.2 instead, which the installed .NET runtime would satisfy.
        DotnetInstalledFramework[] installed =
        [
            InstallFramework(workspace.Path, NetCore, "10.0.2"),
            InstallAspNetCore(workspace.Path, "10.0.2"),
            InstallAspNetCore(workspace.Path, "10.0.16"),
        ];
        var runtimeConfig = CreateWatcherRuntimeConfig("10.0.0");
        if (aspNetCoreFirst)
        {
            runtimeConfig = runtimeConfig with { Frameworks = [.. runtimeConfig.Frameworks.Reverse()] };
        }

        var missing = Resolve(runtimeConfig, installed, environmentRollForward: null, commandLineRollForward: DotnetRollForward.Minor);

        Assert.Equal([new DotnetMissingFramework(NetCore, ParseVersion("10.0.16"), RequiredBy: installed[2])], missing);
    }

    [Theory]
    // Matching patches, and a newer .NET runtime than the selected ASP.NET Core requires.
    [InlineData("10.0.16", "10.0.2;10.0.16")]
    [InlineData("10.0.2;10.0.20", "10.0.16")]
    public void FrameworksThatTheSelectedFrameworksRequireAreResolved(string netCoreVersions, string aspNetCoreVersions)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        DotnetInstalledFramework[] installed =
        [
            .. netCoreVersions.Split(';').Select(version => InstallFramework(workspace.Path, NetCore, version)),
            .. aspNetCoreVersions.Split(';').Select(version => InstallAspNetCore(workspace.Path, version)),
        ];

        Assert.Empty(Resolve(CreateWatcherRuntimeConfig("10.0.0"), installed, environmentRollForward: null, commandLineRollForward: DotnetRollForward.Minor));
    }

    [Theory]
    // ASP.NET Core 10.0.16 references the .NET runtime 10.0.16 with LatestPatch in its own runtime configuration, but the
    // --roll-forward option applies to that reference too: with Major, the .NET runtime 11.0.0 satisfies it, and with Minor
    // nothing that is installed does.
    [InlineData("Major", null)]
    [InlineData("Minor", "10.0.16")]
    public void TheRollForwardOptionAppliesToTheReferencesOfTheSelectedFrameworks(string rollForward, string? missingNetCore)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        DotnetInstalledFramework[] installed =
        [
            InstallFramework(workspace.Path, NetCore, "10.0.2"),
            InstallFramework(workspace.Path, NetCore, "11.0.0"),
            InstallAspNetCore(workspace.Path, "10.0.16"),
        ];

        var missing = Resolve(CreateWatcherRuntimeConfig("10.0.0"), installed, environmentRollForward: null, DotnetWatchPayload.ParseRollForward(rollForward));

        DotnetMissingFramework[] expected = missingNetCore is null ? [] : [new(NetCore, ParseVersion(missingNetCore), RequiredBy: installed[2])];
        Assert.Equal(expected, missing);
    }

    [Fact]
    public void LatestMajorSelectsTheHighestFrameworksAndRequiresWhatTheyReference()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);

        // LatestMajor selects ASP.NET Core 11.0.1, which requires the .NET runtime 11.0.1; the installed 11.0.0 is older.
        DotnetInstalledFramework[] installed =
        [
            InstallFramework(workspace.Path, NetCore, "10.0.16"),
            InstallFramework(workspace.Path, NetCore, "11.0.0"),
            InstallAspNetCore(workspace.Path, "10.0.16"),
            InstallAspNetCore(workspace.Path, "11.0.1"),
        ];

        var missing = Resolve(CreateWatcherRuntimeConfig("10.0.0"), installed, environmentRollForward: null, DotnetRollForward.LatestMajor);

        Assert.Equal([new DotnetMissingFramework(NetCore, ParseVersion("11.0.1"), RequiredBy: installed[3])], missing);
    }

    [Theory]
    // The host reads the variable with C's atoi: the integer that the value starts with must be 1.
    [InlineData("1", true)]
    [InlineData(" 1", true)]
    [InlineData("+01", true)]
    [InlineData("1abc", true)]
    [InlineData("0", false)]
    [InlineData("-1", false)]
    [InlineData("10", false)]
    [InlineData("true", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void RollForwardToPrereleaseIsReadAsTheHostReadsIt(string? value, bool on)
    {
        Assert.Equal(on, DotnetWatchPayload.IsRollForwardToPrereleaseOn(value));
    }

    [Theory]
    // A release reference looks at releases first, so ASP.NET Core 10.0.2 is selected. With
    // DOTNET_ROLL_FORWARD_TO_PRERELEASE=1 the host also rolls forward to the 10.0.3 prerelease, which requires the .NET
    // runtime of that prerelease.
    [InlineData(false, null)]
    [InlineData(true, "10.0.3-preview.1")]
    public void RollingForwardToPrereleasesChangesTheFrameworksThatAreRequired(bool rollForwardToPrerelease, string? missingNetCore)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        DotnetInstalledFramework[] installed =
        [
            InstallFramework(workspace.Path, NetCore, "10.0.2"),
            InstallAspNetCore(workspace.Path, "10.0.2"),
            InstallAspNetCore(workspace.Path, "10.0.3-preview.1"),
        ];

        var missing = Resolve(CreateWatcherRuntimeConfig("10.0.0"), installed, environmentRollForward: null, DotnetRollForward.Minor, rollForwardToPrerelease);

        DotnetMissingFramework[] expected = missingNetCore is null ? [] : [new(NetCore, ParseVersion(missingNetCore), RequiredBy: installed[2])];
        Assert.Equal(expected, missing);
    }

    [Fact]
    public void AnInvalidRuntimeConfigOfASelectedFrameworkStopsTheResolution()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var aspNetCore = InstallAspNetCore(workspace.Path, "10.0.16");
        var aspNetCoreRuntimeConfig = Path.Combine(aspNetCore.Location, "10.0.16", $"{AspNetCore}.runtimeconfig.json");
        File.WriteAllText(aspNetCoreRuntimeConfig, """{ "runtimeOptions": { "framework": { "name": "Microsoft.NETCore.App" } } }""");

        var resolution = DotnetWatchPayload.ResolveFrameworks(
            CreateWatcherRuntimeConfig("10.0.0"),
            [InstallFramework(workspace.Path, NetCore, "10.0.16"), aspNetCore],
            environmentRollForward: null,
            commandLineRollForward: DotnetRollForward.Minor,
            rollForwardToPrerelease: false);

        Assert.Empty(resolution.Missing);
        Assert.NotNull(resolution.Problem);
        Assert.Contains(aspNetCoreRuntimeConfig, resolution.Problem);
    }

    [Fact]
    public void AReferenceThatCannotRollForwardToTheVersionThatASelectedFrameworkRequiresStopsTheResolution()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);

        // The program takes exactly the .NET runtime 10.0.0, while ASP.NET Core 10.0.16 requires 10.0.16.
        var runtimeConfig = new DotnetRuntimeConfig(
            "app.runtimeconfig.json",
            [
                new(NetCore, ParseVersion("10.0.0"), DotnetRollForward.Disable, ApplyPatches: null),
                new(AspNetCore, ParseVersion("10.0.0"), RollForward: null, ApplyPatches: null),
            ],
            RollForward: null,
            ApplyPatches: null);

        var resolution = DotnetWatchPayload.ResolveFrameworks(
            runtimeConfig,
            [InstallFramework(workspace.Path, NetCore, "10.0.0"), InstallFramework(workspace.Path, NetCore, "10.0.16"), InstallAspNetCore(workspace.Path, "10.0.16")],
            environmentRollForward: null,
            commandLineRollForward: null,
            rollForwardToPrerelease: false);

        Assert.Empty(resolution.Missing);
        Assert.Equal(
            "Microsoft.NETCore.App 10.0.0, which 'app.runtimeconfig.json' requires with the roll-forward policy Disable, does not roll forward to 10.0.16, which Microsoft.AspNetCore.App 10.0.16 requires.",
            resolution.Problem);
    }

    [Fact]
    public void ReadsFrameworksAndRollForwardSettings()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var path = Path.Combine(workspace.Path, "app.runtimeconfig.json");
        File.WriteAllText(path, """
            {
              // Comments and trailing commas are allowed, as in the host.
              "runtimeOptions": {
                "tfm": "net10.0",
                "rollForward": "latestminor",
                "framework": { "name": "Microsoft.NETCore.App", "version": "10.0.16" },
                "frameworks": [
                  { "name": "Microsoft.AspNetCore.App", "version": "10.0.16-rc.1", "rollForward": "Disable" },
                ],
                "configProperties": { "System.Reflection.Metadata.MetadataUpdater.IsSupported": false },
              },
            }
            """);

        var runtimeConfig = DotnetWatchPayload.ReadRuntimeConfig(path);

        Assert.Equal(path, runtimeConfig.Path);
        Assert.Equal(DotnetRollForward.LatestMinor, runtimeConfig.RollForward);
        Assert.Null(runtimeConfig.ApplyPatches);
        Assert.Equal(
            [
                new(NetCore, ParseVersion("10.0.16"), RollForward: null, ApplyPatches: null),
                new("Microsoft.AspNetCore.App", ParseVersion("10.0.16-rc.1"), DotnetRollForward.Disable, ApplyPatches: null),
            ],
            runtimeConfig.Frameworks);
    }

    [Theory]
    [InlineData(0, "LatestPatch")]
    [InlineData(1, "Minor")]
    [InlineData(2, "Major")]
    public void ReadsLegacyRollForwardSettings(int rollForwardOnNoCandidateFx, string expected)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var path = Path.Combine(workspace.Path, "app.runtimeconfig.json");
        File.WriteAllText(path, $$"""
            {
              "runtimeOptions": {
                "rollForwardOnNoCandidateFx": {{rollForwardOnNoCandidateFx}},
                "framework": { "name": "Microsoft.NETCore.App", "version": "10.0.0", "applyPatches": false }
              }
            }
            """);

        var runtimeConfig = DotnetWatchPayload.ReadRuntimeConfig(path);

        Assert.Equal(DotnetWatchPayload.ParseRollForward(expected), runtimeConfig.RollForward);
        Assert.Equal([new(NetCore, ParseVersion("10.0.0"), RollForward: null, ApplyPatches: false)], runtimeConfig.Frameworks);
    }

    [Theory]
    // Without patch roll-forward, the legacy settings allow no other patch, but still a newer prerelease or the release
    // of the same patch.
    [InlineData("10.0.0-rc.2", true)]
    [InlineData("10.0.0", true)]
    [InlineData("10.0.1", false)]
    [InlineData("10.0.0-rc.0", false)]
    public void LegacyApplyPatchesFalseAllowsNoPatchRollForward(string installed, bool found)
    {
        var runtimeConfig = new DotnetRuntimeConfig(
            "test.runtimeconfig.json",
            [new(NetCore, ParseVersion("10.0.0-rc.1"), RollForward: null, ApplyPatches: false)],
            DotnetRollForward.LatestPatch,
            ApplyPatches: null);

        var missing = Resolve(runtimeConfig, [CreateInstalled(installed)], environmentRollForward: null, commandLineRollForward: null);

        Assert.Equal(found, missing.Count == 0);
    }

    [Theory]
    [InlineData("""{ "runtimeOptions": { "rollForward": "Major", "applyPatches": true, "framework": { "name": "Microsoft.NETCore.App", "version": "10.0.0" } } }""", "uses both")]
    [InlineData("""{ "runtimeOptions": { "framework": { "name": "Microsoft.NETCore.App", "version": "10.0.0", "rollForwardOnNoCandidateFx": 1 }, "rollForward": "Minor" } }""", "uses both")]
    [InlineData("""{ "runtimeOptions": { "framework": { "name": "Microsoft.NETCore.App", "version": "10.0.0" }, "frameworks": [ { "name": "Microsoft.NETCore.App", "version": "10.0.1" } ] } }""", "more than once")]
    [InlineData("""{ "runtimeOptions": { "framework": { "name": "Microsoft.NETCore.App", "version": "10.0" } } }""", "valid name and version")]
    [InlineData("""{ "runtimeOptions": { "rollForward": "Sometimes", "framework": { "name": "Microsoft.NETCore.App", "version": "10.0.0" } } }""", "invalid 'rollForward'")]
    [InlineData("""{ "runtimeOptions": { "rollForwardOnNoCandidateFx": 3, "framework": { "name": "Microsoft.NETCore.App", "version": "10.0.0" } } }""", "invalid 'rollForwardOnNoCandidateFx'")]
    [InlineData("""{ "framework": { "name": "Microsoft.NETCore.App", "version": "10.0.0" } }""", "no 'runtimeOptions' object")]
    [InlineData("""{ "runtimeOptions": { """, "cannot be read")]
    public void RejectsInvalidRuntimeConfigs(string content, string expectedProblem)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var path = Path.Combine(workspace.Path, "app.runtimeconfig.json");
        File.WriteAllText(path, content);

        var exception = Assert.Throws<InvalidDataException>(() => DotnetWatchPayload.ReadRuntimeConfig(path));

        Assert.Contains(path, exception.Message);
        Assert.Contains(expectedProblem, exception.Message);
    }

    [Fact]
    public async Task ListRuntimesOfARealInstallationFindsItsRuntimeAndReportsAnUnsatisfiableOne()
    {
        var sdk = TestSdkLocator.Require(11);
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var satisfiable = WriteRuntimeConfig(workspace.Path, "satisfiable", (NetCore, "11.0.0"));

        // The check reads the runtime configuration of the installation's ASP.NET Core, which requires the .NET runtime of its
        // own patch; an SDK installs both.
        var web = WriteRuntimeConfig(workspace.Path, "web", (NetCore, "11.0.0"), (AspNetCore, "11.0.0"));
        var unsatisfiable = WriteRuntimeConfig(workspace.Path, "unsatisfiable", (NetCore, "99.0.0"));
        var resolver = new DotnetWatchToolResolver(
            new DotnetWatchShippedPayloads(new Dictionary<int, SemVersion>(), Packed: true),
            hostingAssemblyPath: null,
            new Dictionary<string, string>(),
            workspace.Path,
            toolPathOverride: null,
            new DotnetWatchRuntimeInventory());

        var found = await resolver.CheckRuntimeAsync(CreateTarget(workspace.Path, satisfiable), sdk.DotnetExecutablePath, CancellationToken.None);
        var foundWeb = await resolver.CheckRuntimeAsync(CreateTarget(workspace.Path, web), sdk.DotnetExecutablePath, CancellationToken.None);
        var missing = await resolver.CheckRuntimeAsync(CreateTarget(workspace.Path, unsatisfiable), sdk.DotnetExecutablePath, CancellationToken.None);

        Assert.Null(found);
        Assert.Null(foundWeb);
        Assert.NotNull(missing);
        Assert.Equal(DotnetWatchUnavailableReason.RuntimeMissing, missing.Reason);
        Assert.Contains($"{NetCore} 99.0.0", missing.Details);
        Assert.Contains(sdk.DotnetExecutablePath, missing.Details);

        static DotnetExecTarget CreateTarget(string directory, string name) =>
            new(
                Path.Combine(directory, $"{name}.dll"),
                DotnetWatchPayload.ReadRuntimeConfig(Path.Combine(directory, $"{name}.runtimeconfig.json")),
                Path.Combine(directory, $"{name}.deps.json"),
                DotnetRollForward.Minor);
    }

    private static string WriteRuntimeConfig(string directory, string name, params (string Name, string Version)[] frameworks)
    {
        DotnetWatchTestPayloads.WriteRuntimeConfig(Path.Combine(directory, $"{name}.runtimeconfig.json"), frameworks);
        return name;
    }

    private static IReadOnlyList<DotnetMissingFramework> Resolve(
        DotnetRuntimeConfig runtimeConfig,
        IReadOnlyList<DotnetInstalledFramework> installed,
        DotnetRollForward? environmentRollForward,
        DotnetRollForward? commandLineRollForward,
        bool rollForwardToPrerelease = false)
    {
        var resolution = DotnetWatchPayload.ResolveFrameworks(runtimeConfig, installed, environmentRollForward, commandLineRollForward, rollForwardToPrerelease);
        Assert.Null(resolution.Problem);
        return resolution.Missing;
    }

    // The references of the watcher's Aspire runtime configuration, both at the same version.
    private static DotnetRuntimeConfig CreateWatcherRuntimeConfig(string version) =>
        new(
            "watcher.runtimeconfig.json",
            [new(NetCore, ParseVersion(version), RollForward: null, ApplyPatches: null), new(AspNetCore, ParseVersion(version), RollForward: null, ApplyPatches: null)],
            RollForward: null,
            ApplyPatches: null);

    private static DotnetRuntimeConfig CreateRuntimeConfig(string requiredVersion) =>
        new("test.runtimeconfig.json", [new(NetCore, ParseVersion(requiredVersion), RollForward: null, ApplyPatches: null)], RollForward: null, ApplyPatches: null);

    private static DotnetInstalledFramework CreateInstalled(string version) =>
        new(NetCore, ParseVersion(version), "/dotnet/shared/Microsoft.NETCore.App");

    // ASP.NET Core references the .NET runtime of its own patch, as its runtime configuration in an installation says:
    //   { "runtimeOptions": { "tfm": "net10.0", "rollForward": "LatestPatch", "framework": { "name": "Microsoft.NETCore.App", "version": "10.0.16" } } }
    private static DotnetInstalledFramework InstallAspNetCore(string root, string version) =>
        InstallFramework(root, AspNetCore, version, $$"""
            , "rollForward": "LatestPatch", "framework": { "name": "{{NetCore}}", "version": "{{version}}" }
            """);

    // Lays out a framework version as an installation does, <root>/shared/<name>/<version>/, with a runtime configuration
    // (the .NET runtime's has only its target framework), and returns it as --list-runtimes reports it.
    private static DotnetInstalledFramework InstallFramework(string root, string name, string version, string references = "")
    {
        var location = Path.Combine(root, "shared", name);
        var directory = Directory.CreateDirectory(Path.Combine(location, version));
        File.WriteAllText(
            Path.Combine(directory.FullName, $"{name}.runtimeconfig.json"),
            $$"""{ "runtimeOptions": { "tfm": "net{{ParseVersion(version).Major}}.0"{{references}} } }""");
        return new(name, ParseVersion(version), location);
    }

    private static SemVersion ParseVersion(string version) => SemVersion.Parse(version, SemVersionStyles.Strict);
}
