// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Cli.EndToEnd.Tests.Helpers;
using Hex1b.Automation;
using Xunit;

namespace Aspire.Cli.EndToEnd.Tests;

public sealed class SliceTests(ITestOutputHelper output)
{
    [Fact]
    [CaptureWorkspaceOnFailure]
    public async Task SliceOptionSelectsResourcesAndOverridesConfiguration()
    {
        var repoRoot = CliE2ETestHelpers.GetRepoRoot();
        var strategy = CliInstallStrategy.Detect(output.WriteLine);
        var workspace = TemporaryWorkspace.Create(output);
        const string projectName = "Slices";
        using var terminal = CliE2ETestHelpers.CreateDockerTestTerminal(repoRoot, strategy, output, workspace: workspace);
        var counter = new SequenceCounter();
        var auto = new Hex1bTerminalAutomator(terminal, defaultTimeout: TimeSpan.FromSeconds(500));
        await using var terminalRun = CliE2ETestHelpers.StartRun(terminal, workspace, auto, counter, output, TestContext.Current.CancellationToken);

        await auto.PrepareDockerEnvironmentAsync(counter, workspace);
        await auto.InstallAspireCliAsync(strategy, counter);
        await auto.AspireNewCSharpEmptyAppHostAsync(projectName, counter);

        var directory = Path.Combine(workspace.WorkspaceRoot.FullName, projectName);
        var appHostPath = Path.Combine(directory, "apphost.cs");
        var source = await File.ReadAllTextAsync(appHostPath, TestContext.Current.CancellationToken);
        const string builderDeclaration = "var builder = DistributedApplication.CreateBuilder(args);";
        Assert.Contains(builderDeclaration, source);
        var resources = """
            #pragma warning disable ASPIRESLICES001
            var basketSlice = builder.AddSlice("basket");
            var catalogSlice = builder.AddSlice("catalog");
            var basket = builder.AddExecutable("basket", "sleep", ".", "600").WithSlices(basketSlice);
            builder.AddExecutable("catalog", "sleep", ".", "600").WithSlices(catalogSlice).WaitFor(basket);
            builder.AddExecutable("ungrouped", "sleep", ".", "600");
            """;
        await File.WriteAllTextAsync(appHostPath, source.Replace(builderDeclaration, $"{builderDeclaration}\n{resources}", StringComparison.Ordinal),
            TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(directory, "appsettings.json"), """{ "Aspire": { "Slice": "basket" } }""",
            TestContext.Current.CancellationToken);

        await auto.RunCommandAsync($"cd {projectName}", counter);
        await auto.RunCommandAsync("Aspire__Slice=basket aspire start --slice catalog --isolated --non-interactive", counter,
            TimeSpan.FromMinutes(3));
        await auto.RunCommandAsync(
            """
            for i in $(seq 1 30); do aspire describe --format json --non-interactive > resources.json &&
              jq -e 'any(.resources[]; .displayName == "catalog" and .state == "Waiting" and .blockedBy.resource == "basket")' resources.json > /dev/null && break;
              sleep 1;
            done;
            jq -e '.resources | map(select(.displayName == "catalog" or .displayName == "basket" or .displayName == "ungrouped") | {displayName, state, blockedBy}) | sort_by(.displayName) |
              . == [{displayName: "basket", state: "NotStarted", blockedBy: null},
                    {displayName: "catalog", state: "Waiting", blockedBy: {resource: "basket", reason: "not-in-slice", path: "catalog --health wait--> basket"}},
                    {displayName: "ungrouped", state: "NotStarted", blockedBy: null}]' resources.json
            """.ReplaceLineEndings(" "), counter, TimeSpan.FromMinutes(2));
        await auto.RunCommandAsync("aspire resource basket start --non-interactive", counter);
        await auto.RunCommandAsync("aspire wait basket catalog --status up --timeout 60 --non-interactive", counter);
        await auto.RunCommandAsync(
            """aspire describe --format json --non-interactive | jq -e 'any(.resources[]; .displayName == "catalog" and .state == "Running" and .blockedBy == null)'""",
            counter);
        await auto.AspireStopAsync(counter);
    }

    [Fact]
    [CaptureWorkspaceOnFailure]
    public async Task TypeScriptSliceOptionSelectsMultipleSlices()
    {
        var repoRoot = CliE2ETestHelpers.GetRepoRoot();
        var strategy = CliInstallStrategy.Detect(output.WriteLine);
        var workspace = TemporaryWorkspace.Create(output);
        const string projectName = "MultipleSlices";
        using var terminal = CliE2ETestHelpers.CreateDockerTestTerminal(repoRoot, strategy, output, workspace: workspace);
        var counter = new SequenceCounter();
        var auto = new Hex1bTerminalAutomator(terminal, defaultTimeout: TimeSpan.FromSeconds(500));
        await using var terminalRun = CliE2ETestHelpers.StartRun(terminal, workspace, auto, counter, output, TestContext.Current.CancellationToken);

        await auto.PrepareDockerEnvironmentAsync(counter, workspace);
        await auto.InstallAspireCliAsync(strategy, counter);
        await auto.AspireNewTypeScriptEmptyAppHostAsync(projectName, counter);

        var directory = Path.Combine(workspace.WorkspaceRoot.FullName, projectName);
        var appHostPath = Path.Combine(directory, "apphost.mts");
        var source = await File.ReadAllTextAsync(appHostPath, TestContext.Current.CancellationToken);
        const string builderDeclaration = "const builder = await createBuilder();";
        Assert.Contains(builderDeclaration, source);
        var resources = """
            const basketSlice = await builder.addSlice("basket");
            const catalogSlice = await builder.addSlice("catalog");
            const backend = await builder.addSlice("backend");
            await backend.withDisplayName("Backend services");
            await backend.withDescription("Services used by the backend.");
            if (await backend.name() !== "backend") {
                throw new Error("Unexpected slice name.");
            }
            await builder.addExecutable("basket", "sleep", ".", ["600"]).withSlices([basketSlice]);
            await builder.addExecutable("catalog", "sleep", ".", ["600"]).withSlices([catalogSlice]);
            await builder.addExecutable("shared", "sleep", ".", ["600"]).withSlices([backend]);
            await builder.addExecutable("infra", "sleep", ".", ["600"]).excludeFromSlices();
            """;
        await File.WriteAllTextAsync(
            appHostPath,
            source.Replace(builderDeclaration, $"{builderDeclaration}\n{resources}", StringComparison.Ordinal),
            TestContext.Current.CancellationToken);

        await auto.RunCommandAsync($"cd {projectName}", counter);
        await auto.RunCommandAsync("aspire start --slice catalog backend --isolated --non-interactive", counter, TimeSpan.FromMinutes(3));
        await auto.RunCommandAsync("aspire wait catalog shared infra --status up --timeout 60 --non-interactive", counter);
        await AssertResourceStatesAsync(auto, counter,
            ("basket", "NotStarted"), ("catalog", "Running"), ("infra", "Running"), ("shared", "Running"));
        await auto.AspireStopAsync(counter);
    }

    private static async Task AssertResourceStatesAsync(
        Hex1bTerminalAutomator auto,
        SequenceCounter counter,
        params (string Name, string State)[] expected)
    {
        var names = string.Join(" or ", expected.Select(e => $".displayName == \"{e.Name}\""));
        var states = string.Join(", ", expected.OrderBy(e => e.Name, StringComparer.Ordinal).Select(e => $"{{displayName: \"{e.Name}\", state: \"{e.State}\"}}"));
        await auto.RunCommandAsync(
            $"aspire describe --format json --non-interactive | jq -e '.resources | map(select({names}) | {{displayName, state}}) | sort_by(.displayName) | . == [{states}]'",
            counter);
    }
}
