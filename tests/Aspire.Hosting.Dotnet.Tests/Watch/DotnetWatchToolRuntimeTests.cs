// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Hosting.Dotnet.Watch;
using Aspire.Shared.DotnetWatch;
using Semver;

namespace Aspire.Hosting.Dotnet.Tests.Watch;

public class DotnetWatchToolRuntimeTests(ITestOutputHelper outputHelper)
{
    private const string NetCore = "Microsoft.NETCore.App";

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

        var missing = DotnetWatchPayload.FindMissingFrameworks(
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

        var missing = DotnetWatchPayload.FindMissingFrameworks(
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
                new("Microsoft.AspNetCore.App", ParseVersion("10.0.0"), RollForward: null, ApplyPatches: null),
            ],
            RollForward: null,
            ApplyPatches: null);

        // Framework names are case-sensitive, as in the host.
        var missing = DotnetWatchPayload.FindMissingFrameworks(
            runtimeConfig,
            [CreateInstalled("10.0.16"), new("microsoft.aspnetcore.app", ParseVersion("10.0.16"), "/dotnet/shared/microsoft.aspnetcore.app")],
            environmentRollForward: null,
            commandLineRollForward: DotnetRollForward.Minor);

        Assert.Equal([runtimeConfig.Frameworks[1]], missing);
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

        var missing = DotnetWatchPayload.FindMissingFrameworks(runtimeConfig, [CreateInstalled(installed)], environmentRollForward: null, commandLineRollForward: null);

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
        var satisfiable = WriteRuntimeConfig(workspace.Path, "satisfiable", "11.0.0");
        var unsatisfiable = WriteRuntimeConfig(workspace.Path, "unsatisfiable", "99.0.0");
        var resolver = new DotnetWatchToolResolver(
            new DotnetWatchShippedPayloads(new Dictionary<int, SemVersion>(), Packed: true),
            hostingAssemblyPath: null,
            new Dictionary<string, string>(),
            workspace.Path,
            toolPathOverride: null,
            new DotnetWatchRuntimeInventory());

        var found = await resolver.CheckRuntimeAsync(CreateTarget(workspace.Path, satisfiable), sdk.DotnetExecutablePath, CancellationToken.None);
        var missing = await resolver.CheckRuntimeAsync(CreateTarget(workspace.Path, unsatisfiable), sdk.DotnetExecutablePath, CancellationToken.None);

        Assert.Null(found);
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

    private static string WriteRuntimeConfig(string directory, string name, string version)
    {
        DotnetWatchTestPayloads.WriteRuntimeConfig(Path.Combine(directory, $"{name}.runtimeconfig.json"), (NetCore, version));
        return name;
    }

    private static DotnetRuntimeConfig CreateRuntimeConfig(string requiredVersion) =>
        new("test.runtimeconfig.json", [new(NetCore, ParseVersion(requiredVersion), RollForward: null, ApplyPatches: null)], RollForward: null, ApplyPatches: null);

    private static DotnetInstalledFramework CreateInstalled(string version) =>
        new(NetCore, ParseVersion(version), "/dotnet/shared/Microsoft.NETCore.App");

    private static SemVersion ParseVersion(string version) => SemVersion.Parse(version, SemVersionStyles.Strict);
}
