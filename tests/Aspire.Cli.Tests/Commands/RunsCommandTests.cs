// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json;
using Aspire.Cli.Commands;
using Aspire.Cli.Interaction;
using Aspire.Cli.Tests.TestServices;
using Aspire.Cli.Tests.Utils;
using Aspire.Shared;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;

namespace Aspire.Cli.Tests.Commands;

public class RunsCommandTests(ITestOutputHelper outputHelper)
{
    [Fact]
    public async Task RunsCommand_DefaultTableShowsSummaryColumns()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var root = workspace.CreateDirectory("dashboard-data");
        var metadata = new DashboardRunMetadata
        {
            RunId = "first-run",
            ApplicationName = "Shop",
            StartedAtUtc = new DateTimeOffset(2026, 1, 1, 1, 0, 0, TimeSpan.Zero),
            EndedAtUtc = new DateTimeOffset(2026, 1, 1, 2, 0, 0, TimeSpan.Zero),
            IsPinned = true,
            SchemaVersion = DashboardRunHistory.SchemaVersion,
            DatabaseFileName = "dashboard.db"
        };
        var directory = root.CreateSubdirectory(Path.Combine("runs", metadata.RunId));
        await File.WriteAllTextAsync(Path.Combine(directory.FullName, "run.json"),
            JsonSerializer.Serialize(metadata, DashboardRunHistoryJsonContext.Default.DashboardRunMetadata));
        var interaction = new TestInteractionService();
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.InteractionServiceFactory = _ => interaction;
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>().Parse(["runs", "--data-directory", root.FullName]);
        Assert.Equal(CliExitCodes.Success, await command.InvokeAsync().DefaultTimeout());

        var table = Assert.IsType<Table>(Assert.Single(interaction.DisplayedRenderables));
        using var output = new StringWriter();
        var console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Interactive = InteractionSupport.No,
            Out = new AnsiConsoleOutput(output),
            Enrichment = new ProfileEnrichment { UseDefaultEnrichers = false }
        });
        console.Profile.Width = 120;
        console.Write(table);
        await Verify(output.ToString()).UseDirectory("Snapshots");
    }

    [Fact]
    public async Task RunsCommand_MissingRootReturnsEmptyArrayWithoutCreatingRoot()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var dataDirectory = Path.Combine(workspace.Path, "missing-data");
        var interaction = new TestInteractionService();
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.InteractionServiceFactory = _ => interaction;
        });
        using var provider = services.BuildServiceProvider();

        var result = provider.GetRequiredService<RootCommand>().Parse(["runs", "--data-directory", dataDirectory, "--format", "json"]);
        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        var (text, output) = Assert.Single(interaction.DisplayedRawText);
        Assert.Equal(ConsoleOutput.Standard, output);
        using var document = JsonDocument.Parse(text);
        Assert.Equal(JsonValueKind.Array, document.RootElement.ValueKind);
        Assert.Empty(document.RootElement.EnumerateArray());
        Assert.False(Directory.Exists(dataDirectory));
    }

    [Fact]
    public async Task RunsCommand_ListsAllHostsAndFiltersDeletedAppHost()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var root = workspace.CreateDirectory("dashboard-data");
        var appHostPath = Path.Combine(workspace.Path, "deleted", "AppHost.cs");
        var metadata = new DashboardRunMetadata
        {
            RunId = "first-run",
            ApplicationName = "Shop",
            StartedAtUtc = new DateTime(2026, 1, 1, 1, 0, 0, DateTimeKind.Utc),
            SchemaVersion = DashboardRunHistory.SchemaVersion,
            DatabaseFileName = "dashboard.db",
            Metadata = new()
            {
                ["appHostPath"] = appHostPath,
                ["gitCommit"] = "0123456789012345678901234567890123456789",
                ["gitIsDirty"] = "true"
            }
        };
        var runDirectory = root.CreateSubdirectory(Path.Combine("runs", metadata.RunId));
        await File.WriteAllTextAsync(Path.Combine(runDirectory.FullName, "run.json"),
            JsonSerializer.Serialize(metadata, DashboardRunHistoryJsonContext.Default.DashboardRunMetadata));
        var interaction = new TestInteractionService();
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.InteractionServiceFactory = _ => interaction;
        });
        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<RootCommand>();
        var snapshots = new List<string>();

        foreach (var arguments in new[]
        {
            new[] { "runs", "--data-directory", root.FullName, "--format", "json" },
            new[] { "runs", "--data-directory", root.FullName, "--format", "json", "--apphost", appHostPath }
        })
        {
            interaction.DisplayedRawText.Clear();
            Assert.Equal(CliExitCodes.Success, await command.Parse(arguments).InvokeAsync().DefaultTimeout());
            var text = Assert.Single(interaction.DisplayedRawText).Text;
            snapshots.Add(text);
            using var document = JsonDocument.Parse(text);
            var run = Assert.Single(document.RootElement.EnumerateArray());
            Assert.Equal(appHostPath, run.GetProperty("metadata").GetProperty("appHostPath").GetString());
        }

        Assert.Equal(snapshots[0], snapshots[1]);
        await Verify(snapshots[0].Replace(JsonSerializer.Serialize(appHostPath), "\"APPHOST_PATH\"", StringComparison.Ordinal), "json")
            .UseDirectory("Snapshots");
    }
}
