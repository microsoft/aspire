// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Runtime.CompilerServices;
using Aspire.Cli.Backchannel;
using Aspire.Cli.Commands;
using Aspire.Cli.Configuration;
using Aspire.Cli.Resources;
using Aspire.Cli.Telemetry;
using Aspire.Cli.Tests.Telemetry;
using Aspire.Cli.Tests.TestServices;
using Aspire.Cli.Tests.Utils;
using Aspire.Cli.Utils;
using Aspire.Dashboard.Model;
using Aspire.Hosting.ApplicationModel;
using Aspire.Otlp.Serialization;
using Aspire.Shared.Model.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.Logging.Testing;
using Spectre.Console;
using Microsoft.Extensions.Time.Testing;

namespace Aspire.Cli.Tests.Commands;

public class DescribeCommandTests(ITestOutputHelper outputHelper)
{
    [Theory]
    [InlineData("Finished", 1, "[red]Finished (exit code: 1)[/]")]
    [InlineData("Finished", -532462766, "[red]Finished (exit code: -532462766)[/]")]
    [InlineData("Exited", 1, "[red]Exited (exit code: 1)[/]")]
    [InlineData("Exited", -532462766, "[red]Exited (exit code: -532462766)[/]")]
    [InlineData("Finished", 0, "[grey]Finished (exit code: 0)[/]")]
    [InlineData("Exited", 0, "[grey]Exited (exit code: 0)[/]")]
    [InlineData("Finished", null, "[grey]Finished[/]")]
    [InlineData("Exited", null, "[grey]Exited[/]")]
    [InlineData("finished", 1, "[red]finished (exit code: 1)[/]")]
    [InlineData("EXITED", 1, "[red]EXITED (exit code: 1)[/]")]
    [InlineData("Running", 1, "[green]Running[/]")]
    [InlineData("FailedToStart", null, "[red]FailedToStart[/]")]
    [InlineData("custom[state]", 1, "custom[[state]]")]
    [InlineData(null, 1, "Unknown")]
    public void GetSnapshotStateMarkup_FormatsExitCodes(string? state, int? exitCode, string expectedMarkup)
    {
        var snapshot = new ResourceSnapshot { Name = "resource", State = state, ExitCode = exitCode };

        Assert.Equal(expectedMarkup, DescribeCommand.GetSnapshotStateMarkup(snapshot));
    }

    [Theory]
    [InlineData("FailedToStart", "[red]FailedToStart (build failed, see __dotnet-project-build)[/]")]
    [InlineData("Running", "[green]Running[/]")]
    public void GetSnapshotStateMarkup_NamesFailedBuild(string state, string expectedMarkup)
    {
        var snapshot = new ResourceSnapshot
        {
            Name = "worker",
            State = state,
            Properties = new() { [KnownProperties.Resource.SliceBuildFailedIn] = JsonValue.Create("__dotnet-project-build") }
        };

        Assert.Equal(expectedMarkup, DescribeCommand.GetSnapshotStateMarkup(snapshot));
    }

    [Theory]
    [InlineData("describe")]
    [InlineData("describe finished-negative")]
    public async Task DescribeCommand_DefaultTable_IncludesExitCodes(string commandLine)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        using var provider = CreateDescribeTestServices(workspace, outputWriter,
        [
            new() { Name = "running", ResourceType = "Project", State = "Running", HealthStatus = "Healthy" },
            new() { Name = "finished-positive", ResourceType = "Project", State = "Finished", ExitCode = 1 },
            new() { Name = "finished-negative", ResourceType = "Project", State = "Finished", ExitCode = -532462766 },
            new() { Name = "finished-zero", ResourceType = "Project", State = "Finished", ExitCode = 0 },
            new() { Name = "finished-unknown", ResourceType = "Project", State = "Finished" },
            new() { Name = "exited-positive", ResourceType = "Container", State = "Exited", ExitCode = 1 },
            new() { Name = "exited-negative", ResourceType = "Container", State = "Exited", ExitCode = -532462766 },
            new() { Name = "exited-zero", ResourceType = "Container", State = "Exited", ExitCode = 0 },
            new() { Name = "exited-unknown", ResourceType = "Container", State = "Exited" }
        ], disableAnsi: true);

        var exitCode = await provider.GetRequiredService<RootCommand>().Parse(commandLine).InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        await Verify(string.Join("", outputWriter.Logs), "txt").UseParameters(commandLine);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DescribeCommand_JsonFormat_PreservesExitCodeAndState(bool follow)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        using var provider = CreateDescribeTestServices(workspace, outputWriter,
        [
            new() { Name = "api", ResourceType = "Project", State = "Finished", ExitCode = -532462766 }
        ], configureConnection: connection =>
        {
            connection.WatchResourceSnapshotsHandler = (_, cancellationToken) => EmptyResourceSnapshots(cancellationToken);
        });

        var commandLine = follow ? "describe --format json --follow" : "describe --format json";
        var exitCode = await provider.GetRequiredService<RootCommand>().Parse(commandLine).InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        using var document = JsonDocument.Parse(string.Join("", outputWriter.Logs));
        var resource = follow
            ? document.RootElement
            : Assert.Single(document.RootElement.GetProperty("resources").EnumerateArray());
        Assert.Equal("Finished", resource.GetProperty("state").GetString());
        Assert.Equal(-532462766, resource.GetProperty("exitCode").GetInt32());
    }

    [Fact]
    public async Task DescribeCommand_IncludesSliceBlockerReasonAndPath()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        using var provider = CreateDescribeTestServices(workspace, outputWriter,
        [
            new()
            {
                Name = "web",
                State = KnownResourceStates.Waiting,
                WaitingFor = ["api", "cache"],
                Properties = new()
                {
                    [KnownProperties.Resource.SliceBlockedBy] = new JsonArray("api", "cache"),
                    [KnownProperties.Resource.SliceBlockedByReason] = new JsonArray("not-in-slice", "explicit-start"),
                    [KnownProperties.Resource.SliceBlockedByPath] = new JsonArray("web --wait--> api", "web --health wait--> cache")
                }
            }
        ], disableAnsi: true);

        var root = provider.GetRequiredService<RootCommand>();
        Assert.Equal(CliExitCodes.Success, await root.Parse("describe").InvokeAsync().DefaultTimeout());
        var table = string.Join("", outputWriter.Logs);
        Assert.Contains("Blocked by", table);
        Assert.Contains("not-in-slice", table);
        Assert.Contains("explicit-start", table);

        outputWriter.Logs.Clear();
        Assert.Equal(CliExitCodes.Success, await root.Parse("describe --format json").InvokeAsync().DefaultTimeout());
        using var document = JsonDocument.Parse(string.Join("", outputWriter.Logs));
        var resource = Assert.Single(document.RootElement.GetProperty("resources").EnumerateArray());
        var blockers = resource.GetProperty("blockers");
        Assert.Equal("api", resource.GetProperty("blockedBy").GetProperty("resource").GetString());
        Assert.Equal("not-in-slice", blockers[0].GetProperty("reason").GetString());
        Assert.Equal("web --wait--> api", blockers[0].GetProperty("path").GetString());
        Assert.Equal("explicit-start", blockers[1].GetProperty("reason").GetString());
        Assert.Equal("web --health wait--> cache", blockers[1].GetProperty("path").GetString());
    }

    [Fact]
    public async Task DescribeCommand_Follow_TableFormat_PreservesStateOnlyDisplay()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        using var provider = CreateDescribeTestServices(workspace, outputWriter,
        [
            new() { Name = "api", ResourceType = "Project", State = "Finished", ExitCode = -532462766 }
        ], disableAnsi: true, configureConnection: connection =>
        {
            connection.WatchResourceSnapshotsHandler = (_, cancellationToken) => EmptyResourceSnapshots(cancellationToken);
        });

        var exitCode = await provider.GetRequiredService<RootCommand>().Parse("describe --follow").InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Equal(["[api] Finished"], outputWriter.Logs.Where(line => line.StartsWith("[api]", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task DescribeCommand_DefaultTable_UsesResourceTypeDisplayNamesAndFallbacks()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        using var provider = CreateDescribeTestServices(workspace, outputWriter,
        [
            new ResourceSnapshot { Name = "cache", ResourceType = "Container", ResourceTypeDisplayName = "Redis", State = "Running" },
            new ResourceSnapshot { Name = "postgres", ResourceType = "Container", ResourceTypeDisplayName = "PostgreSQL Server", State = "Running" },
            new ResourceSnapshot { Name = "orders", ResourceType = "Project", ResourceTypeDisplayName = "ASP.NET Core", State = "Running" },
            new ResourceSnapshot { Name = "generic", ResourceType = "Container", State = "Running" }
        ], disableAnsi: true);

        var exitCode = await provider.GetRequiredService<RootCommand>().Parse("describe").InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        await Verify(string.Join("", outputWriter.Logs), "txt");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DescribeCommand_DefaultTable_DropsBordersAndDashboardLinksWhenOutputIsNotInteractive(bool interactiveOutput)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        using var provider = CreateDescribeTestServices(workspace, outputWriter,
        [
            new ResourceSnapshot
            {
                Name = "api",
                ResourceType = "Project",
                State = "Running",
                HealthStatus = "Healthy",
                Urls =
                [
                    new() { Name = "https", Url = "https://localhost:7001", IsInternal = false },
                    new() { Name = "internal", Url = "http://localhost:5001", IsInternal = true }
                ]
            },
            new ResourceSnapshot { Name = "cache", ResourceType = "Container", ResourceTypeDisplayName = "Redis", State = "Running" }
        ], disableAnsi: true,
        dashboardUrlsState: new DashboardUrlsState { BaseUrlWithLoginToken = "http://localhost:18888/login?t=abcd1234" },
        hostEnvironment: interactiveOutput ? TestHelpers.CreateInteractiveHostEnvironment() : TestHelpers.CreateNonInteractiveHostEnvironment());

        var exitCode = await provider.GetRequiredService<RootCommand>().Parse("describe").InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        await Verify(string.Join("\n", outputWriter.Logs), "txt").UseParameters(interactiveOutput);
    }

    [Fact]
    public async Task DescribeCommand_Help_Works()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("describe --help");
        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
    }

    [Fact]
    public async Task DescribeCommand_WhenNoAppHostRunning_ReturnsSuccess()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("describe");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        // Should succeed - no running AppHost is not an error (like Unix ps with no processes)
        Assert.Equal(CliExitCodes.Success, exitCode);
    }

    [Theory]
    [InlineData("describe --apphost-pid 42")]
    [InlineData("describe --apphost missing.csproj --apphost-pid 0")]
    [InlineData("describe --apphost missing.csproj --apphost-pid -1")]
    public async Task DescribeCommand_AppHostPid_RejectsUnboundOrInvalidValues(string commandLine)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse(commandLine);

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.NotEqual(CliExitCodes.Success, exitCode);
    }

    [Theory]
    [InlineData("json")]
    [InlineData("Json")]
    [InlineData("JSON")]
    public async Task DescribeCommand_FormatOption_IsCaseInsensitive(string format)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse($"describe --format {format} --help");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
    }

    [Theory]
    [InlineData("table")]
    [InlineData("Table")]
    [InlineData("TABLE")]
    public async Task DescribeCommand_FormatOption_AcceptsTable(string format)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse($"describe --format {format} --help");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
    }

    [Fact]
    public async Task DescribeCommand_FormatOption_RejectsInvalidValue()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("describe --format invalid");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.NotEqual(CliExitCodes.Success, exitCode);
    }

    [Fact]
    public async Task DescribeCommand_FollowOption_CanBeParsed()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("describe --follow --help");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
    }

    [Fact]
    public async Task DescribeCommand_LegacyWatchOption_StillWorks()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("describe --watch --help");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
    }

    [Fact]
    public async Task DescribeCommand_LegacyResourcesAlias_StillWorks()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("resources --help");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
    }

    [Fact]
    public async Task DescribeCommand_FollowAndFormat_CanBeCombined()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("describe --follow --format json --help");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
    }

    [Fact]
    public async Task DescribeCommand_ResourceNameArgument_CanBeParsed()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("describe myresource --help");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
    }

    [Fact]
    public async Task DescribeCommand_AllOptions_CanBeCombined()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("describe myresource --follow --format json --help");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
    }

    [Fact]
    public void DescribeCommand_NdjsonFormat_OutputsOneObjectPerLine()
    {
        // Arrange - create resource JSON objects
        var resources = new[]
        {
            new ResourceJson { Name = "frontend", DisplayName = "frontend", ResourceType = "Project", State = "Running" },
            new ResourceJson { Name = "postgres", DisplayName = "postgres", ResourceType = "Container", State = "Running" },
            new ResourceJson { Name = "redis", DisplayName = "redis", ResourceType = "Container", State = "Starting" }
        };

        // Act - serialize each resource separately (simulating NDJSON streaming output for --follow)
        var ndjsonLines = resources
            .Select(r => JsonSerializer.Serialize(r, ResourcesCommandJsonContext.Ndjson.ResourceJson))
            .ToList();

        // Assert - each line is a complete, valid JSON object with no internal newlines
        foreach (var line in ndjsonLines)
        {
            // Verify no newlines within the JSON (compact format)
            Assert.DoesNotContain('\n', line);
            Assert.DoesNotContain('\r', line);

            // Verify it's valid JSON that can be deserialized
            var deserialized = JsonSerializer.Deserialize(line, ResourcesCommandJsonContext.Ndjson.ResourceJson);
            Assert.NotNull(deserialized);
        }

        // Verify NDJSON format: joining with newlines creates parseable multi-line output
        var ndjsonOutput = string.Join('\n', ndjsonLines);
        var parsedLines = ndjsonOutput.Split('\n')
            .Select(line => JsonSerializer.Deserialize(line, ResourcesCommandJsonContext.Ndjson.ResourceJson))
            .ToList();

        Assert.Equal(3, parsedLines.Count);
        Assert.Equal("frontend", parsedLines[0]!.Name);
        Assert.Equal("postgres", parsedLines[1]!.Name);
        Assert.Equal("Starting", parsedLines[2]!.State);
    }

    [Fact]
    public void DescribeCommand_SnapshotFormat_OutputsWrappedJsonArray()
    {
        // Arrange - resources output for snapshot
        var resourcesOutput = new ResourcesOutput
        {
            Resources =
            [
                new ResourceJson { Name = "frontend", DisplayName = "frontend", ResourceType = "Project", State = "Running" },
                new ResourceJson { Name = "postgres", DisplayName = "postgres", ResourceType = "Container", State = "Running" }
            ]
        };

        // Act - serialize as snapshot (wrapped JSON)
        var json = JsonSerializer.Serialize(resourcesOutput, ResourcesCommandJsonContext.RelaxedEscaping.ResourcesOutput);

        // Assert - it's a single JSON object with "resources" array
        Assert.Contains("\"resources\"", json);
        Assert.StartsWith("{", json.TrimStart());
        Assert.EndsWith("}", json.TrimEnd());

        // Verify it can be deserialized back
        var deserialized = JsonSerializer.Deserialize(json, ResourcesCommandJsonContext.RelaxedEscaping.ResourcesOutput);
        Assert.NotNull(deserialized);
        Assert.Equal(2, deserialized.Resources.Length);
        Assert.Equal("frontend", deserialized.Resources[0].Name);
    }

    [Fact]
    public void DescribeCommand_SnapshotFormat_IncludesDebugPropertiesForParentedProjectAndMauiResources()
    {
        var resourcesOutput = new ResourcesOutput
        {
            Resources =
            [
                new ResourceJson
                {
                    Name = "api-grouped",
                    DisplayName = "API",
                    ResourceType = "Project",
                    State = "Running",
                    Source = "Api.csproj",
                    Properties = new Dictionary<string, JsonNode?>
                    {
                        [KnownProperties.Executable.Args] = null,
                        [KnownProperties.Executable.Path] = JsonValue.Create("dotnet"),
                        [KnownProperties.Project.Configuration] = JsonValue.Create("Release"),
                        [KnownProperties.Project.LaunchCommand] = JsonValue.Create("watch"),
                        [KnownProperties.Project.LaunchProfile] = JsonValue.Create("https"),
                        [KnownProperties.Project.Path] = JsonValue.Create("/repo/api/Api.csproj"),
                        [KnownProperties.Project.TargetFramework] = JsonValue.Create("net10.0"),
                        [KnownProperties.Resource.LaunchConfigurationType] = JsonValue.Create("project"),
                        [KnownProperties.Resource.ParentName] = JsonValue.Create("group"),
                    }
                },
                new ResourceJson
                {
                    Name = "mauiapp-android-emulator",
                    DisplayName = "MAUI",
                    ResourceType = "Project",
                    State = "Running",
                    Source = "MauiApp.csproj",
                    Properties = new Dictionary<string, JsonNode?>
                    {
                        [KnownProperties.Executable.Args] = null,
                        [KnownProperties.Executable.Path] = JsonValue.Create("dotnet"),
                        [KnownProperties.Executable.Pid] = JsonValue.Create(1234),
                        [KnownProperties.Project.LaunchProfile] = JsonValue.Create("AndroidEmulator"),
                        [KnownProperties.Project.Path] = JsonValue.Create("/repo/maui/MauiApp.csproj"),
                        [KnownProperties.Resource.LaunchConfigurationType] = JsonValue.Create("maui"),
                        [KnownProperties.Resource.ParentName] = JsonValue.Create("mauiapp"),
                    }
                }
            ]
        };

        var json = JsonSerializer.Serialize(resourcesOutput, ResourcesCommandJsonContext.RelaxedEscaping.ResourcesOutput);

        Assert.Equal("""
            {
              "resources": [
                {
                  "name": "api-grouped",
                  "displayName": "API",
                  "resourceType": "Project",
                  "state": "Running",
                  "source": "Api.csproj",
                  "properties": {
                    "executable.args": null,
                    "executable.path": "dotnet",
                    "project.configuration": "Release",
                    "project.launchCommand": "watch",
                    "project.launchProfile": "https",
                    "project.path": "/repo/api/Api.csproj",
                    "project.targetFramework": "net10.0",
                    "resource.launchConfigurationType": "project",
                    "resource.parentName": "group"
                  }
                },
                {
                  "name": "mauiapp-android-emulator",
                  "displayName": "MAUI",
                  "resourceType": "Project",
                  "state": "Running",
                  "source": "MauiApp.csproj",
                  "properties": {
                    "executable.args": null,
                    "executable.path": "dotnet",
                    "executable.pid": 1234,
                    "project.launchProfile": "AndroidEmulator",
                    "project.path": "/repo/maui/MauiApp.csproj",
                    "resource.launchConfigurationType": "maui",
                    "resource.parentName": "mauiapp"
                  }
                }
              ]
            }
            """, json);
    }

    [Fact]
    public async Task DescribeCommand_Follow_JsonFormat_DeduplicatesIdenticalSnapshots()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var initialSnapshotDisplayed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var outputWriter = new TestOutputTextWriter(outputHelper, line =>
        {
            if (line.Contains("\"state\":\"Running\"", StringComparison.Ordinal))
            {
                initialSnapshotDisplayed.TrySetResult();
            }
        });
        using var provider = CreateDescribeTestServices(
            workspace,
            outputWriter,
            [
                new ResourceSnapshot { Name = "redis", DisplayName = "redis", ResourceType = "Container", State = "Running" },
            ],
            configureConnection: connection =>
            {
                connection.WatchResourceSnapshotsHandler = (_, cancellationToken) => YieldResourceSnapshotsAfter(
                    initialSnapshotDisplayed.Task,
                    [
                        // Duplicate of the initial snapshot - should be suppressed
                        new ResourceSnapshot { Name = "redis", DisplayName = "redis", ResourceType = "Container", State = "Running" },
                        // Changed state - should be emitted
                        new ResourceSnapshot { Name = "redis", DisplayName = "redis", ResourceType = "Container", State = "Stopping" },
                        // Duplicate of the changed state - should be suppressed
                        new ResourceSnapshot { Name = "redis", DisplayName = "redis", ResourceType = "Container", State = "Stopping" },
                    ],
                    cancellationToken);
            });

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("describe --follow --format json");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        // Parse all JSON lines from output
        var jsonLines = outputWriter.Logs
            .Where(l => l.TrimStart().StartsWith("{", StringComparison.Ordinal))
            .ToList();

        // Should only have 2 lines: the initial "Running" snapshot and the "Stopping" change.
        // The duplicate "Running" and duplicate "Stopping" snapshots should be suppressed.
        Assert.Equal(2, jsonLines.Count);

        var first = JsonSerializer.Deserialize(jsonLines[0], ResourcesCommandJsonContext.Ndjson.ResourceJson);
        Assert.NotNull(first);
        Assert.Equal("redis", first.Name);
        Assert.Equal("Container", first.ResourceType);
        Assert.Equal("Running", first.State);

        var second = JsonSerializer.Deserialize(jsonLines[1], ResourcesCommandJsonContext.Ndjson.ResourceJson);
        Assert.NotNull(second);
        Assert.Equal("redis", second.Name);
        Assert.Equal("Container", second.ResourceType);
        Assert.Equal("Stopping", second.State);
    }

    [Fact]
    public async Task DescribeCommand_Follow_JsonFormat_ResyncEmitsOnlyChangedSnapshots()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var resourceCount = ResourceSnapshotWatcher.UpdateBufferCapacity + 1;
        var initialSnapshots = Enumerable.Range(0, resourceCount)
            .Select(index => new ResourceSnapshot
            {
                Name = $"resource-{index}",
                DisplayName = $"resource-{index}",
                ResourceType = "Container",
                State = "Starting"
            })
            .ToList();
        var changedSnapshots = new[]
        {
            new ResourceSnapshot
            {
                Name = initialSnapshots[0].Name,
                DisplayName = initialSnapshots[0].DisplayName,
                ResourceType = "Container",
                State = "Running"
            },
            new ResourceSnapshot
            {
                Name = initialSnapshots[^1].Name,
                DisplayName = initialSnapshots[^1].DisplayName,
                ResourceType = "Container",
                State = "Running"
            }
        };
        var initialSnapshotsDisplayed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var displayedSnapshotCount = 0;
        var outputWriter = new TestOutputTextWriter(outputHelper, line =>
        {
            if (line.TrimStart().StartsWith("{", StringComparison.Ordinal) &&
                Interlocked.Increment(ref displayedSnapshotCount) == resourceCount)
            {
                initialSnapshotsDisplayed.TrySetResult();
            }
        });
        using var provider = CreateDescribeTestServices(
            workspace,
            outputWriter,
            initialSnapshots,
            configureConnection: connection =>
            {
                connection.WatchResourceSnapshotsHandler = (_, cancellationToken) =>
                    YieldResourceSnapshotsImmediatelyAfter(
                        initialSnapshotsDisplayed.Task,
                        initialSnapshots.Concat(changedSnapshots),
                        cancellationToken);
            });

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("describe --follow --format json");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        var resourcesByName = outputWriter.Logs
            .Where(line => line.TrimStart().StartsWith("{", StringComparison.Ordinal))
            .Select(line => JsonSerializer.Deserialize(line, ResourcesCommandJsonContext.Ndjson.ResourceJson))
            .OfType<ResourceJson>()
            .GroupBy(resource => resource.Name!, StringComparers.ResourceName)
            .ToDictionary(group => group.Key, group => group.Select(resource => resource.State).ToList(), StringComparers.ResourceName);

        Assert.Equal(resourceCount, resourcesByName.Count);
        foreach (var snapshot in initialSnapshots)
        {
            var expectedStates = changedSnapshots.Any(changed => StringComparers.ResourceName.Equals(changed.Name, snapshot.Name))
                ? new[] { "Starting", "Running" }
                : ["Starting"];
            Assert.Equal(expectedStates, resourcesByName[snapshot.Name]);
        }
    }

    [Fact]
    public async Task DescribeCommand_Follow_JsonFormat_EmitsInitialSnapshotWithoutResourceChanges()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        using var provider = CreateDescribeTestServices(
            workspace,
            outputWriter,
            [
                new ResourceSnapshot { Name = "redis", DisplayName = "redis", ResourceType = "Container", State = "Running" },
            ],
            configureConnection: connection =>
            {
                connection.WatchResourceSnapshotsHandler = (_, cancellationToken) => EmptyResourceSnapshots(cancellationToken);
            });

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("describe --follow --format json");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        var jsonLine = Assert.Single(outputWriter.Logs, l => l.TrimStart().StartsWith("{", StringComparison.Ordinal));
        var resource = JsonSerializer.Deserialize(jsonLine, ResourcesCommandJsonContext.Ndjson.ResourceJson);
        Assert.NotNull(resource);
        Assert.Equal("redis", resource.Name);
        Assert.Equal("Running", resource.State);
    }

    [Fact]
    public async Task DescribeCommand_Follow_StopsInitialEmissionWhenCanceled()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        using var cts = new CancellationTokenSource();
        var outputWriter = new TestOutputTextWriter(outputHelper, line =>
        {
            if (line.TrimStart().StartsWith("{", StringComparison.Ordinal))
            {
                cts.Cancel();
            }
        });
        using var provider = CreateDescribeTestServices(
            workspace,
            outputWriter,
            [
                new ResourceSnapshot { Name = "redis", DisplayName = "redis", ResourceType = "Container", State = "Running" },
                new ResourceSnapshot { Name = "postgres", DisplayName = "postgres", ResourceType = "Container", State = "Running" },
                new ResourceSnapshot { Name = "frontend", DisplayName = "frontend", ResourceType = "Project", State = "Running" },
            ],
            configureConnection: connection =>
            {
                connection.WatchResourceSnapshotsHandler = (_, cancellationToken) => EmptyResourceSnapshots(cancellationToken);
            });

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("describe --follow --format json");

        var exitCode = await result.InvokeAsync(cancellationToken: cts.Token).DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Single(outputWriter.Logs, l => l.TrimStart().StartsWith("{", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DescribeCommand_Follow_JsonFormat_IncludesDisabledCommandsWhenRequested()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        using var provider = CreateDescribeTestServices(
            workspace,
            outputWriter,
            [
                new ResourceSnapshot
                {
                    Name = "redis",
                    DisplayName = "redis",
                    ResourceType = "Container",
                    State = "Running",
                    Commands =
                    [
                        new ResourceSnapshotCommand
                        {
                            Name = "restart",
                            DisplayName = "Restart",
                            State = KnownCommandState.Enabled,
                            Visibility = KnownCommandVisibility.UI,
                        },
                        new ResourceSnapshotCommand
                        {
                            Name = "repair",
                            DisplayName = "Repair",
                            State = KnownCommandState.Disabled,
                            Visibility = KnownCommandVisibility.UI,
                        },
                    ],
                },
            ],
            configureConnection: connection =>
            {
                connection.WatchResourceSnapshotsHandler = (_, cancellationToken) => EmptyResourceSnapshots(cancellationToken);
            });

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("describe --follow --format json --include-disabled-commands");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        var jsonLine = Assert.Single(outputWriter.Logs, l => l.TrimStart().StartsWith("{", StringComparison.Ordinal));
        var resource = JsonSerializer.Deserialize(jsonLine, ResourcesCommandJsonContext.Ndjson.ResourceJson);
        Assert.NotNull(resource);
        Assert.Equal(["repair", "restart"], resource.Commands!.Keys);
        Assert.Equal(KnownCommandState.Disabled, resource.Commands["repair"].State);
    }

    [Fact]
    public async Task DescribeCommand_Follow_JsonFormat_DoesNotMissResourceCreatedDuringInitialLoad()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        var watchStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var watchUpdateConsumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var watchCallCount = 0;
        using var provider = CreateDescribeTestServices(
            workspace,
            outputWriter,
            [],
            configureConnection: connection =>
            {
                connection.SupportsResourceSnapshotVersionsV1 = true;
                connection.GetResourceSnapshotsHandler = async cancellationToken =>
                {
                    await watchStarted.Task.WaitAsync(cancellationToken);
                    await watchUpdateConsumed.Task.WaitAsync(cancellationToken);
                    // The watch has already published Running by the time this stale
                    // initial snapshot completes. The live change must win.
                    return
                    [
                        new ResourceSnapshot { Name = "redis", Version = 1, DisplayName = "redis", ResourceType = "Container", State = "Starting" },
                    ];
                };
                connection.WatchResourceSnapshotsHandler = (_, cancellationToken) =>
                    Interlocked.Increment(ref watchCallCount) == 1
                        ? YieldResourceAfterSignaling(watchStarted, watchUpdateConsumed, cancellationToken)
                        : EmptyResourceSnapshots(cancellationToken);
            });

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("describe --follow --format json");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Equal(1, watchCallCount);
        var jsonLine = Assert.Single(outputWriter.Logs, l => l.TrimStart().StartsWith("{", StringComparison.Ordinal));
        var resource = JsonSerializer.Deserialize(jsonLine, ResourcesCommandJsonContext.Ndjson.ResourceJson);
        Assert.NotNull(resource);
        Assert.Equal("redis", resource.Name);
        Assert.Equal("Running", resource.State);
    }

    [Fact]
    public async Task DescribeCommand_Follow_TableFormat_DeduplicatesIdenticalSnapshots()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var initialSnapshotDisplayed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var outputWriter = new TestOutputTextWriter(outputHelper, line =>
        {
            if (line.Equals("[redis] Running", StringComparison.Ordinal))
            {
                initialSnapshotDisplayed.TrySetResult();
            }
        });
        using var provider = CreateDescribeTestServices(
            workspace,
            outputWriter,
            [
                new ResourceSnapshot { Name = "redis", DisplayName = "redis", ResourceType = "Container", State = "Running" },
            ],
            disableAnsi: true,
            configureConnection: connection =>
            {
                connection.WatchResourceSnapshotsHandler = (_, cancellationToken) => YieldResourceSnapshotsAfter(
                    initialSnapshotDisplayed.Task,
                    [
                        // Duplicate of the initial snapshot - should be suppressed
                        new ResourceSnapshot { Name = "redis", DisplayName = "redis", ResourceType = "Container", State = "Running" },
                        // Changed state - should be emitted
                        new ResourceSnapshot { Name = "redis", DisplayName = "redis", ResourceType = "Container", State = "Stopping" },
                        // Duplicate of the changed state - should be suppressed
                        new ResourceSnapshot { Name = "redis", DisplayName = "redis", ResourceType = "Container", State = "Stopping" },
                    ],
                    cancellationToken);
            });

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("describe --follow");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        // Filter to lines containing the resource name indicator
        var resourceLines = outputWriter.Logs
            .Where(l => l.StartsWith("[redis]", StringComparison.Ordinal))
            .ToList();

        // Should only have 2 lines: one for "Running" and one for "Stopping".
        // Duplicate snapshots with the same state should be suppressed.
        Assert.Equal(2, resourceLines.Count);
        Assert.Equal("[redis] Running", resourceLines[0]);
        Assert.Equal("[redis] Stopping", resourceLines[1]);
    }

    [Fact]
    public async Task DescribeCommand_Follow_WhenBackchannelIsDisposed_ExitsSuccessfully()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        using var errorWriter = new StringWriter();
        using var provider = CreateDescribeTestServices(workspace, outputWriter, [
            new ResourceSnapshot { Name = "redis", DisplayName = "redis", ResourceType = "Container", State = "Running" },
        ], configureConnection: connection =>
        {
            connection.AppHostInfo = CreateAppHostInfo(workspace, Environment.ProcessId);
            connection.WatchResourceSnapshotsHandler = static (_, cancellationToken) => ThrowObjectDisposedAfterSnapshot(cancellationToken);
        }, errorTextWriter: errorWriter);

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("describe --follow --format json");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        var jsonLines = outputWriter.Logs
            .Where(l => l.TrimStart().StartsWith("{", StringComparison.Ordinal))
            .ToList();

        Assert.Single(jsonLines);
        Assert.DoesNotContain(outputWriter.Logs, l => l.Contains("unexpected error occurred", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(InteractionServiceStrings.AppHostConnectionLostGeneric, errorWriter.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task DescribeCommand_Follow_WhenAppHostHasExited_WritesShutdownMessageToStderr()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        using var errorWriter = new StringWriter();
        using var provider = CreateDescribeTestServices(workspace, outputWriter, [
            new ResourceSnapshot { Name = "redis", DisplayName = "redis", ResourceType = "Container", State = "Running" },
        ], configureConnection: connection =>
        {
            connection.AppHostInfo = CreateAppHostInfo(workspace, int.MaxValue);
            connection.WatchResourceSnapshotsHandler = static (_, cancellationToken) => ThrowObjectDisposedAfterSnapshot(cancellationToken);
        }, errorTextWriter: errorWriter);

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("describe --follow --format json");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Single(outputWriter.Logs, l => l.TrimStart().StartsWith("{", StringComparison.Ordinal));
        Assert.Contains(InteractionServiceStrings.AppHostShutDown, errorWriter.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task DescribeCommand_Follow_WhenCanceledAndBackchannelIsDisposed_DoesNotWriteStatusToStderr()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        using var errorWriter = new StringWriter();
        using var provider = CreateDescribeTestServices(workspace, outputWriter, [
            new ResourceSnapshot { Name = "redis", DisplayName = "redis", ResourceType = "Container", State = "Running" },
        ], configureConnection: connection =>
        {
            connection.AppHostInfo = CreateAppHostInfo(workspace, Environment.ProcessId);
            connection.WatchResourceSnapshotsHandler = static (_, cancellationToken) => ThrowObjectDisposedAfterCancellationAsync(cancellationToken);
        }, errorTextWriter: errorWriter);

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("describe --follow --format json");

        using var cts = new CancellationTokenSource();
        var pendingRun = result.InvokeAsync(cancellationToken: cts.Token);
        await Task.Yield();
        cts.Cancel();

        var exitCode = await pendingRun.DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.DoesNotContain(InteractionServiceStrings.AppHostConnectionLostGeneric, errorWriter.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(InteractionServiceStrings.AppHostShutDown, errorWriter.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task DescribeCommand_JsonFormat_StripsLoginPathFromDashboardUrl()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        using var provider = CreateDescribeTestServices(workspace, outputWriter, [
            new ResourceSnapshot { Name = "redis", DisplayName = "redis", ResourceType = "Container", State = "Running" },
        ], dashboardUrlsState: new DashboardUrlsState
        {
            BaseUrlWithLoginToken = "http://localhost:18888/login?t=abcd1234"
        });

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("describe --format json");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        var jsonOutput = string.Join("", outputWriter.Logs);
        var deserialized = JsonSerializer.Deserialize(jsonOutput, ResourcesCommandJsonContext.RelaxedEscaping.ResourcesOutput);

        Assert.NotNull(deserialized);
        Assert.Single(deserialized.Resources);

        Assert.Equal("http://localhost:18888/?resource=redis", deserialized.Resources[0].DashboardUrl);
    }

    [Fact]
    public async Task DescribeCommand_JsonFormat_PreservesObjectProperties()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        using var provider = CreateDescribeTestServices(workspace, outputWriter, [
            new ResourceSnapshot
            {
                Name = "postgres",
                DisplayName = "postgres",
                ResourceType = "Container",
                State = "Running",
                Properties = new Dictionary<string, JsonNode?>
                {
                    [KnownProperties.Resource.ConnectionProperties] = new JsonObject
                    {
                        ["Host"] = "localhost",
                        ["DatabaseName"] = "catalogdb"
                    }
                }
            },
        ]);

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("describe --format json");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        var jsonOutput = string.Join("", outputWriter.Logs);
        using var document = JsonDocument.Parse(jsonOutput);
        var connectionProperties = document.RootElement
            .GetProperty("resources")[0]
            .GetProperty("properties")
            .GetProperty(KnownProperties.Resource.ConnectionProperties);

        Assert.Equal(JsonValueKind.Object, connectionProperties.ValueKind);
        Assert.Equal("localhost", connectionProperties.GetProperty("Host").GetString());
        Assert.Equal("catalogdb", connectionProperties.GetProperty("DatabaseName").GetString());
    }

    [Fact]
    public async Task DescribeCommand_Follow_JsonFormat_StripsLoginPathFromDashboardUrl()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        using var provider = CreateDescribeTestServices(workspace, outputWriter, [
            new ResourceSnapshot { Name = "redis", DisplayName = "redis", ResourceType = "Container", State = "Running" },
        ], dashboardUrlsState: new DashboardUrlsState
        {
            BaseUrlWithLoginToken = "http://localhost:18888/login?t=abcd1234"
        });

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("describe --follow --format json");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        var jsonLines = outputWriter.Logs
            .Where(l => l.TrimStart().StartsWith("{", StringComparison.Ordinal))
            .ToList();

        Assert.NotEmpty(jsonLines);

        var resource = JsonSerializer.Deserialize(jsonLines[0], ResourcesCommandJsonContext.Ndjson.ResourceJson);
        Assert.NotNull(resource);

        Assert.Equal("http://localhost:18888/?resource=redis", resource.DashboardUrl);
    }

    [Fact]
    public async Task DescribeCommand_HiddenResources_AreExcludedByDefault()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        using var provider = CreateDescribeTestServices(workspace, outputWriter, [
            new ResourceSnapshot { Name = "redis", DisplayName = "redis", ResourceType = "Container", State = "Running" },
            new ResourceSnapshot { Name = "aspire-dashboard", DisplayName = "aspire-dashboard", ResourceType = "Executable", State = "Hidden" },
            new ResourceSnapshot { Name = "hidden-svc", DisplayName = "hidden-svc", ResourceType = "Project", State = "Running", IsHidden = true },
        ]);

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("describe --format json");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        var jsonOutput = string.Join("", outputWriter.Logs);
        var deserialized = JsonSerializer.Deserialize(jsonOutput, ResourcesCommandJsonContext.RelaxedEscaping.ResourcesOutput);

        Assert.NotNull(deserialized);
        Assert.Single(deserialized.Resources);
        Assert.Equal("redis", deserialized.Resources[0].Name);
    }

    [Fact]
    public async Task DescribeCommand_IncludeHidden_ShowsHiddenResources()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        using var provider = CreateDescribeTestServices(workspace, outputWriter, [
            new ResourceSnapshot { Name = "redis", DisplayName = "redis", ResourceType = "Container", State = "Running" },
            new ResourceSnapshot { Name = "aspire-dashboard", DisplayName = "aspire-dashboard", ResourceType = "Executable", State = "Hidden" },
            new ResourceSnapshot { Name = "hidden-svc", DisplayName = "hidden-svc", ResourceType = "Project", State = "Running", IsHidden = true },
        ]);

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("describe --format json --include-hidden");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        var jsonOutput = string.Join("", outputWriter.Logs);
        var deserialized = JsonSerializer.Deserialize(jsonOutput, ResourcesCommandJsonContext.RelaxedEscaping.ResourcesOutput);

        Assert.NotNull(deserialized);
        Assert.Equal(3, deserialized.Resources.Length);
        Assert.Contains(deserialized.Resources, r => r.Name == "redis");
        Assert.Contains(deserialized.Resources, r => r.Name == "aspire-dashboard");
        Assert.Contains(deserialized.Resources, r => r.Name == "hidden-svc");
    }

    [Fact]
    public async Task DescribeCommand_SpecificResource_IncludesHiddenWithoutFlag()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        using var provider = CreateDescribeTestServices(workspace, outputWriter, [
            new ResourceSnapshot { Name = "redis", DisplayName = "redis", ResourceType = "Container", State = "Running" },
            new ResourceSnapshot { Name = "aspire-dashboard", DisplayName = "aspire-dashboard", ResourceType = "Executable", State = "Hidden" },
        ]);

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("describe aspire-dashboard --format json");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        var jsonOutput = string.Join("", outputWriter.Logs);
        var deserialized = JsonSerializer.Deserialize(jsonOutput, ResourcesCommandJsonContext.RelaxedEscaping.ResourcesOutput);

        Assert.NotNull(deserialized);
        Assert.Single(deserialized.Resources);
        Assert.Equal("aspire-dashboard", deserialized.Resources[0].Name);
    }

    [Fact]
    public async Task DescribeCommand_Follow_HiddenResources_AreExcludedByDefault()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        using var provider = CreateDescribeTestServices(workspace, outputWriter, [
            new ResourceSnapshot { Name = "redis", DisplayName = "redis", ResourceType = "Container", State = "Running" },
            new ResourceSnapshot { Name = "aspire-dashboard", DisplayName = "aspire-dashboard", ResourceType = "Executable", State = "Hidden" },
        ]);

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("describe --follow --format json");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        var jsonLines = outputWriter.Logs
            .Where(l => l.TrimStart().StartsWith("{", StringComparison.Ordinal))
            .ToList();

        Assert.Single(jsonLines);

        var resource = JsonSerializer.Deserialize(jsonLines[0], ResourcesCommandJsonContext.Ndjson.ResourceJson);
        Assert.NotNull(resource);
        Assert.Equal("redis", resource.Name);
    }

    [Fact]
    public async Task DescribeCommand_Follow_IncludeHidden_ShowsHiddenResources()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        using var provider = CreateDescribeTestServices(workspace, outputWriter, [
            new ResourceSnapshot { Name = "redis", DisplayName = "redis", ResourceType = "Container", State = "Running" },
            new ResourceSnapshot { Name = "aspire-dashboard", DisplayName = "aspire-dashboard", ResourceType = "Executable", State = "Hidden" },
        ]);

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("describe --follow --format json --include-hidden");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        var jsonLines = outputWriter.Logs
            .Where(l => l.TrimStart().StartsWith("{", StringComparison.Ordinal))
            .ToList();

        Assert.Equal(2, jsonLines.Count);
        Assert.Contains(jsonLines, l => l.Contains("redis"));
        Assert.Contains(jsonLines, l => l.Contains("aspire-dashboard"));
    }

    [Fact]
    public async Task DescribeCommand_Slices_TableOutput_IsDeterministic()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        TestAppHostAuxiliaryBackchannel? connection = null;
        using var provider = CreateDescribeTestServices(
            workspace,
            outputWriter,
            [],
            disableAnsi: true,
            configureConnection: c =>
            {
                connection = c;
                c.SupportsSlicesV1 = true;
                c.SlicesResponse = CreateSlicesResponse();
            });

        var exitCode = await provider.GetRequiredService<RootCommand>()
            .Parse("describe --slices --format table --non-interactive")
            .InvokeAsync()
            .DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.NotNull(connection);
        Assert.Equal(1, connection.GetSlicesCallCount);
        Assert.Equal(0, connection.GetDashboardUrlsCallCount);
        Assert.Equal(0, connection.GetResourceSnapshotsCallCount);

        await Verify(string.Join("\n", outputWriter.Logs.Skip(1)), "txt");
    }

    [Fact]
    public async Task DescribeCommand_Slices_JsonOutput_IsDeterministic()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        using var provider = CreateDescribeTestServices(
            workspace,
            outputWriter,
            [],
            configureConnection: connection =>
            {
                connection.SupportsSlicesV1 = true;
                connection.SlicesResponse = CreateSlicesResponse();
            });

        var exitCode = await provider.GetRequiredService<RootCommand>()
            .Parse("describe --slices --format json --non-interactive")
            .InvokeAsync()
            .DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        var jsonOutput = string.Join("", outputWriter.Logs);
        using var document = JsonDocument.Parse(jsonOutput);
        Assert.Equal(JsonValueKind.String, document.RootElement.GetProperty("resources")[0].GetProperty("buildType").ValueKind);

        await Verify(jsonOutput, "json");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DescribeCommand_Slices_ListsHiddenResourcesOnlyWithIncludeHidden(bool includeHidden)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        using var provider = CreateDescribeTestServices(
            workspace,
            outputWriter,
            [],
            configureConnection: connection =>
            {
                connection.SupportsSlicesV1 = true;
                connection.SlicesResponse = CreateSlicesResponse();
            });

        var exitCode = await provider.GetRequiredService<RootCommand>()
            .Parse($"describe --slices --format json --non-interactive{(includeHidden ? " --include-hidden" : "")}")
            .InvokeAsync()
            .DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        using var document = JsonDocument.Parse(string.Join("", outputWriter.Logs));
        var resources = document.RootElement.GetProperty("resources").EnumerateArray()
            .Select(resource => (Name: resource.GetProperty("name").GetString(), Hidden: resource.TryGetProperty("hidden", out var hidden) && hidden.GetBoolean()))
            .ToArray();
        Assert.Equal(
            includeHidden
                ? [("api", false), ("api-rebuilder", true), ("cache", false), ("database", false), ("helper", false), ("migration", false), ("worker", false)]
                : [("api", false), ("cache", false), ("database", false), ("helper", false), ("migration", false), ("worker", false)],
            resources);
    }

    [Fact]
    public async Task DescribeCommand_Slices_SupportedEmptyResponse_ProducesEmptyJson()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        TestAppHostAuxiliaryBackchannel? connection = null;
        using var provider = CreateDescribeTestServices(
            workspace,
            outputWriter,
            [],
            configureConnection: c =>
            {
                connection = c;
                c.SupportsSlicesV1 = true;
                c.SlicesResponse = new GetSlicesResponse
                {
                    Slices = [],
                    Resources = []
                };
            });

        var exitCode = await provider.GetRequiredService<RootCommand>()
            .Parse("describe --slices --format json --non-interactive")
            .InvokeAsync()
            .DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.NotNull(connection);
        Assert.Equal(1, connection.GetSlicesCallCount);
        Assert.Equal(0, connection.GetDashboardUrlsCallCount);
        Assert.Equal(0, connection.GetResourceSnapshotsCallCount);

        await Verify(string.Join("", outputWriter.Logs), "json");
    }

    [Fact]
    public async Task DescribeCommand_Slices_NoSelectedSlice_WithConfiguredEmptyGroup_ProducesTable()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        using var provider = CreateDescribeTestServices(
            workspace,
            outputWriter,
            [],
            disableAnsi: true,
            configureConnection: connection =>
            {
                connection.SupportsSlicesV1 = true;
                connection.SlicesResponse = new GetSlicesResponse
                {
                    Slices = ["empty"],
                    Resources = []
                };
            });

        var exitCode = await provider.GetRequiredService<RootCommand>()
            .Parse("describe --slices --format table --non-interactive")
            .InvokeAsync()
            .DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        await Verify(string.Join("\n", outputWriter.Logs.Skip(1)), "txt");
    }

    [Fact]
    public async Task DescribeCommand_Slices_UnsupportedAppHost_DoesNotFallBackToResources()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        using var errorWriter = new StringWriter();
        TestAppHostAuxiliaryBackchannel? connection = null;
        using var provider = CreateDescribeTestServices(
            workspace,
            outputWriter,
            [],
            configureConnection: c =>
            {
                connection = c;
                c.SupportsSlicesV1 = false;
                c.SlicesResponse = CreateSlicesResponse();
            },
            errorTextWriter: errorWriter);

        var exitCode = await provider.GetRequiredService<RootCommand>()
            .Parse("describe --slices --format json --non-interactive")
            .InvokeAsync()
            .DefaultTimeout();

        Assert.Equal(CliExitCodes.AppHostIncompatible, exitCode);
        Assert.NotNull(connection);
        Assert.Equal(0, connection.GetSlicesCallCount);
        Assert.Equal(0, connection.GetDashboardUrlsCallCount);
        Assert.Equal(0, connection.GetResourceSnapshotsCallCount);
        Assert.Empty(outputWriter.Logs);
        Assert.Contains("does not support slice inspection", errorWriter.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task DescribeCommand_Slices_MissingResponse_ReturnsIncompatibleWithoutFallback()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        using var errorWriter = new StringWriter();
        TestAppHostAuxiliaryBackchannel? connection = null;
        using var provider = CreateDescribeTestServices(
            workspace,
            outputWriter,
            [],
            configureConnection: c =>
            {
                connection = c;
                c.SupportsSlicesV1 = true;
                c.SlicesResponse = null;
            },
            errorTextWriter: errorWriter);

        var exitCode = await provider.GetRequiredService<RootCommand>()
            .Parse("describe --slices --format json --non-interactive")
            .InvokeAsync()
            .DefaultTimeout();

        Assert.Equal(CliExitCodes.AppHostIncompatible, exitCode);
        Assert.NotNull(connection);
        Assert.Equal(1, connection.GetSlicesCallCount);
        Assert.Equal(0, connection.GetDashboardUrlsCallCount);
        Assert.Equal(0, connection.GetResourceSnapshotsCallCount);
        Assert.Empty(outputWriter.Logs);
        Assert.Contains("does not support slice inspection", errorWriter.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task DescribeCommand_Slices_NoRunningAppHost_ReturnsSuccess()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var exitCode = await provider.GetRequiredService<RootCommand>()
            .Parse("describe --slices")
            .InvokeAsync()
            .DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
    }

    [Fact]
    public async Task DescribeCommand_Slices_NoRunningAppHost_KeepsJsonOutputEmpty()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.OutputTextWriter = outputWriter;
        });
        using var provider = services.BuildServiceProvider();

        var exitCode = await provider.GetRequiredService<RootCommand>()
            .Parse("describe --slices --format json")
            .InvokeAsync()
            .DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Empty(outputWriter.Logs);
    }

    [Theory]
    [InlineData("describe api --slices")]
    [InlineData("describe --slices --follow")]
    [InlineData("describe --slices --format mermaid")]
    [InlineData("describe --slices --include-disabled-commands")]
    public async Task DescribeCommand_Slices_RejectsIncompatibleOptions(string commandLine)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        TestAppHostAuxiliaryBackchannel? connection = null;
        using var provider = CreateDescribeTestServices(
            workspace,
            outputWriter,
            [],
            configureConnection: c =>
            {
                connection = c;
                c.SupportsSlicesV1 = true;
                c.SlicesResponse = CreateSlicesResponse();
            });

        var exitCode = await provider.GetRequiredService<RootCommand>()
            .Parse(commandLine)
            .InvokeAsync()
            .DefaultTimeout();

        Assert.NotEqual(CliExitCodes.Success, exitCode);
        Assert.NotNull(connection);
        Assert.Equal(0, connection.GetSlicesCallCount);
        Assert.Empty(outputWriter.Logs);
    }

    [Theory]
    [InlineData("resources --format mermaid", false)]
    [InlineData("describe --format=Mermaid", false)]
    [InlineData("resources --format MERMAID --include-hidden", true)]
    public async Task DescribeCommand_MermaidFormat_ExportsTopology(string args, bool includeHidden)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        using var errorWriter = new StringWriter();
        using var provider = CreateDescribeTestServices(workspace, outputWriter, [
            new ResourceSnapshot
            {
                Name = "frontend", DisplayName = "frontend", ResourceType = "Project", State = "Running",
                Relationships =
                [
                    new() { ResourceName = "API", Type = "Reference" },
                    new() { ResourceName = "api", Type = "WaitFor" },
                    new() { ResourceName = "frontend", Type = "Reference" },
                    new() { ResourceName = "Frontend", Type = "Reference" },
                    new() { ResourceName = "FRONTEND", Type = "WaitFor" },
                    new() { ResourceName = "cache", Type = "Reference" },
                    new() { ResourceName = "connection", Type = "Reference" },
                    new() { ResourceName = "missing", Type = "Reference" }
                ]
            },
            new ResourceSnapshot { Name = "api-2", DisplayName = "api", ResourceType = "Project", State = "Running" },
            new ResourceSnapshot { Name = "api-1", DisplayName = "api", ResourceType = "Project", State = "Running" },
            new ResourceSnapshot { Name = "cache", DisplayName = "cache", ResourceType = "Container", State = "Running", IsHidden = true },
            new ResourceSnapshot { Name = "connection", DisplayName = "connection", ResourceType = "Parameter", State = "Running" }
        ], disableAnsi: true, errorTextWriter: errorWriter);

        var result = provider.GetRequiredService<RootCommand>().Parse(args);
        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        await Verify(string.Join("", outputWriter.Logs), "mmd")
            .UseParameters(args.StartsWith("resources", StringComparison.Ordinal) ? "resources" : "describe", includeHidden);
    }

    [Fact]
    public async Task DescribeCommand_MermaidFormat_EscapesLabels()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        using var provider = CreateDescribeTestServices(workspace, outputWriter, [
            new ResourceSnapshot
            {
                Name = "end", DisplayName = "api\" # & <b> \\ `\nnext", ResourceType = "Project", State = "Running",
                EnvironmentVariables = [new() { Name = "SECRET", Value = "do-not-export", IsFromSpec = true }],
                Urls = [new() { Name = "http", Url = "http://private.example.test", IsInternal = false }]
            }
        ], disableAnsi: true);

        var exitCode = await provider.GetRequiredService<RootCommand>().Parse("resources --format mermaid").InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        await Verify(string.Join("", outputWriter.Logs), "mmd");
    }

    [Theory]
    [InlineData("api-1")]
    [InlineData("API-2")]
    public async Task DescribeCommand_MermaidFormat_PreservesSelectedReplicaNames(string resource)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        using var provider = CreateDescribeTestServices(workspace, outputWriter, [
            new ResourceSnapshot
            {
                Name = "frontend", DisplayName = "frontend", ResourceType = "Project", State = "Running",
                Relationships = [new() { ResourceName = "api", Type = "Reference" }]
            },
            new ResourceSnapshot { Name = "api-2", DisplayName = "api", ResourceType = "Project", State = "Running" },
            new ResourceSnapshot { Name = "api-1", DisplayName = "api", ResourceType = "Project", State = "Running" }
        ], disableAnsi: true);

        var exitCode = await provider.GetRequiredService<RootCommand>().Parse($"resources {resource} --format mermaid").InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        await Verify(string.Join("", outputWriter.Logs), "mmd").UseParameters(resource);
    }

    [Theory]
    [InlineData("")]
    [InlineData("cache")]
    public async Task DescribeCommand_MermaidFormat_FiltersResources(string resource)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        using var provider = CreateDescribeTestServices(workspace, outputWriter, [
            new ResourceSnapshot { Name = "cache", DisplayName = "cache", ResourceType = "Container", State = "Hidden" },
            new ResourceSnapshot { Name = "connection", DisplayName = "connection", ResourceType = "Parameter", State = "Running" }
        ], disableAnsi: true);

        var exitCode = await provider.GetRequiredService<RootCommand>().Parse($"resources {resource} --format mermaid").InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        await Verify(string.Join("", outputWriter.Logs), "mmd").UseParameters(resource.Length == 0 ? "empty" : resource);
    }

    [Fact]
    public async Task DescribeCommand_MermaidFormat_RejectsFollow()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        using var errorWriter = new StringWriter();
        using var provider = CreateDescribeTestServices(workspace, outputWriter, [], disableAnsi: true, errorTextWriter: errorWriter);

        var exitCode = await provider.GetRequiredService<RootCommand>().Parse("resources --format mermaid --follow").InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.InvalidCommand, exitCode);
        Assert.Equal("", string.Join("", outputWriter.Logs));
        Assert.Contains(DescribeCommandStrings.MermaidFollowNotSupported, errorWriter.ToString());
    }

    [Fact]
    public async Task DescribeCommand_MermaidFormat_MissingResourceKeepsStandardOutputEmpty()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        using var errorWriter = new StringWriter();
        using var provider = CreateDescribeTestServices(workspace, outputWriter, [
            new ResourceSnapshot { Name = "cache", DisplayName = "cache", ResourceType = "Container", State = "Running" }
        ], disableAnsi: true, errorTextWriter: errorWriter);

        var exitCode = await provider.GetRequiredService<RootCommand>().Parse("resources missing --format mermaid").InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.FailedToFindProject, exitCode);
        Assert.Equal("", string.Join("", outputWriter.Logs));
        Assert.Contains("Resource 'missing' not found.", errorWriter.ToString());
    }

    [Fact]
    public async Task DescribeCommand_MermaidFormat_NoAppHostKeepsStandardOutputEmpty()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        using var errorWriter = new StringWriter();
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.OutputTextWriter = outputWriter;
            options.ErrorTextWriter = errorWriter;
            options.DisableAnsi = true;
        });
        using var provider = services.BuildServiceProvider();

        var exitCode = await provider.GetRequiredService<RootCommand>().Parse("resources --format mermaid").InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Equal("", string.Join("", outputWriter.Logs));
        Assert.NotEmpty(errorWriter.ToString());
    }

    [Fact]
    public async Task DescribeCommand_Follow_ExitsWhenLauncherDiesDuringInitialSnapshotLoad()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        var errorWriter = new StringWriter();
        var loadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var launcher = new TestLauncher();
        var launcherExited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var provider = CreateDescribeTestServices(workspace, outputWriter, [],
            disableAnsi: true,
            errorTextWriter: errorWriter,
            environment: TestLauncher.CreateEnvironment(launcher.Id),
            configureConnection: connection =>
            {
                // The AppHost stops answering while the follower is still loading its initial snapshot,
                // which is exactly where a force-killed launcher used to leave the CLI orphaned.
                connection.GetResourceSnapshotsHandler = async cancellationToken =>
                {
                    loadStarted.TrySetResult();
                    try
                    {
                        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                    }
                    catch (OperationCanceledException)
                    {
                        launcherExited.TrySetResult();
                        throw;
                    }

                    return [];
                };
            });

        var invocation = provider.GetRequiredService<RootCommand>().Parse("describe --follow --format json").InvokeAsync();

        // Kill the launcher only once the command is stalled where this test means it to be.
        await loadStarted.Task.DefaultTimeout(TestConstants.LongTimeoutDuration);
        launcher.Kill();
        var exitCode = await invocation.DefaultTimeout(TestConstants.LongTimeoutDuration);

        Assert.Equal(CliExitCodes.Success, exitCode);
        // Awaited because the watcher stops waiting on the same cancellation, so the command can return
        // before the stalled load has run its own cancellation handler.
        await launcherExited.Task.DefaultTimeout();
        Assert.Equal("", string.Join("", outputWriter.Logs));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task DescribeCommand_Follow_ExitsWhenLauncherIsKilledWhileStreamIsIdle(bool stampStartTime, bool stampStableStartTime)
    {
        // The launcher-death tests above arm the watchdog against a PID that was already gone, so they
        // only prove the immediate pre-tick probe. This one starts with a live launcher, lets the
        // follower reach its idle wait, and only then kills the launcher: the exit must come from the
        // periodic poll noticing the parent disappeared, which is the real orphaned-launcher condition.
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        var monitor = new TestAuxiliaryBackchannelMonitor();
        var connection = new TestAppHostAuxiliaryBackchannel
        {
            IsInScope = true,
            AppHostInfo = CreateAppHostInfo(workspace, 1234),
            ResourceSnapshots = [],
            // The initial load completes empty, then the live watch never yields and never completes:
            // the follower prints nothing further and parks in its idle wait, which is where a
            // force-killed launcher used to strand it.
            GetResourceSnapshotsHandler = _ => Task.FromResult(new List<ResourceSnapshot>()),
            WatchResourceSnapshotsHandler = (_, cancellationToken) => IdleResourceSnapshots(cancellationToken),
        };
        monitor.AddConnection("socket.hash1", connection);

        var timeProvider = new FakeTimeProvider();

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.AuxiliaryBackchannelMonitorFactory = _ => monitor;
            options.OutputTextWriter = outputWriter;
            options.DisableAnsi = true;
            options.TimeProvider = timeProvider;
        });
        using var launcher = new TestLauncher();
        // A correctly stamped identity must keep the follower alive while the launcher lives.
        services.AddSingleton<IEnvironment>(TestLauncher.CreateEnvironment(
            launcher.Id,
            startTimeUnixSeconds: stampStartTime ? launcher.StartTimeUnixSeconds : null,
            stableStartTimeMilliseconds: stampStableStartTime ? launcher.StableStartTimeMilliseconds : null));
        using var provider = services.BuildServiceProvider();

        var invocation = provider.GetRequiredService<RootCommand>()
            .Parse("describe --follow --format json")
            .InvokeAsync();

        // Run several polls against the live launcher while the follower settles into its idle wait.
        for (var poll = 0; poll < 20; poll++)
        {
            timeProvider.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(TimeSpan.FromMilliseconds(50));
        }

        Assert.False(invocation.IsCompleted, "describe --follow should still be streaming while its launcher is alive.");

        launcher.Kill();
        await TestLauncher.AdvanceUntilCompletedAsync(timeProvider, invocation);

        var exitCode = await invocation.DefaultTimeout();
        Assert.Equal(CliExitCodes.Success, exitCode);
    }

    [Fact]
    public async Task DescribeCommand_Follow_ExitsWhenLauncherStartTimeDoesNotMatchLiveProcess()
    {
        // Guards the PID-reuse check that ASPIRE_CLI_PARENT_STARTED feeds. The launcher PID is alive, but
        // its stamped start time is wrong, which is exactly what a recycled PID looks like - and exactly
        // what a start time derived from Date.now()/process.uptime() looks like after a Linux suspend.
        // The follower must treat the launcher as gone instead of streaming forever at a stranger.
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        var monitor = new TestAuxiliaryBackchannelMonitor();
        var connection = new TestAppHostAuxiliaryBackchannel
        {
            IsInScope = true,
            AppHostInfo = CreateAppHostInfo(workspace, 1234),
            ResourceSnapshots = [],
            GetResourceSnapshotsHandler = _ => Task.FromResult(new List<ResourceSnapshot>()),
            WatchResourceSnapshotsHandler = (_, cancellationToken) => IdleResourceSnapshots(cancellationToken),
        };
        monitor.AddConnection("socket.hash1", connection);

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.AuxiliaryBackchannelMonitorFactory = _ => monitor;
            options.OutputTextWriter = outputWriter;
            options.DisableAnsi = true;
        });
        using var launcher = new TestLauncher();
        // Far enough from the real start time that the one-second identity tolerance cannot absorb it.
        services.AddSingleton<IEnvironment>(TestLauncher.CreateEnvironment(launcher.Id, startTimeUnixSeconds: launcher.StartTimeUnixSeconds - 10));
        using var provider = services.BuildServiceProvider();

        var exitCode = await provider.GetRequiredService<RootCommand>()
            .Parse("describe --follow --format json")
            .InvokeAsync()
            .DefaultTimeout(TestConstants.LongTimeoutDuration);

        Assert.Equal(CliExitCodes.Success, exitCode);
    }

    [Fact]
    public async Task DescribeCommand_Follow_ArmsLauncherWatchdogBeforeConnectionResolution()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        var scanStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scanCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var monitor = new TestAuxiliaryBackchannelMonitor
        {
            // Connection resolution is the first await in the command. If the watchdog were armed after
            // it, this stall would never be cancelled and the follower would be orphaned here.
            ScanAsyncCallback = async cancellationToken =>
            {
                scanStarted.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    scanCancelled.TrySetResult();
                    throw;
                }
            }
        };

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.AuxiliaryBackchannelMonitorFactory = _ => monitor;
            options.OutputTextWriter = outputWriter;
            options.DisableAnsi = true;
        });
        using var launcher = new TestLauncher();
        services.AddSingleton<IEnvironment>(TestLauncher.CreateEnvironment(launcher.Id));
        using var provider = services.BuildServiceProvider();

        var invocation = provider.GetRequiredService<RootCommand>().Parse("describe --follow --format json").InvokeAsync();

        await scanStarted.Task.DefaultTimeout(TestConstants.LongTimeoutDuration);
        launcher.Kill();
        var exitCode = await invocation.DefaultTimeout(TestConstants.LongTimeoutDuration);

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.True(scanStarted.Task.IsCompleted, "describe --follow should have started scanning for AppHosts.");
        Assert.True(scanCancelled.Task.IsCompleted, "Connection resolution should be cancelled by the launcher watchdog, not run unwatched.");
    }

    [Fact]
    public async Task DescribeCommand_Follow_LauncherLossWithSlowCleanupDisplaysNoCancellationMessage()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        var interactionService = new TestInteractionService();
        var scanStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var monitor = new TestAuxiliaryBackchannelMonitor
        {
            ScanAsyncCallback = async cancellationToken =>
            {
                scanStarted.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    // Unwind for well over the 200 ms after which BaseCommand reports a slow cancellation.
                    await Task.Delay(TimeSpan.FromSeconds(1), CancellationToken.None);
                    throw;
                }
            }
        };

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.AuxiliaryBackchannelMonitorFactory = _ => monitor;
            options.InteractionServiceFactory = _ => interactionService;
            options.OutputTextWriter = outputWriter;
            options.DisableAnsi = true;
        });
        using var launcher = new TestLauncher();
        services.AddSingleton<IEnvironment>(TestLauncher.CreateEnvironment(launcher.Id));
        using var provider = services.BuildServiceProvider();

        var invocation = provider.GetRequiredService<RootCommand>().Parse("describe --follow --format json").InvokeAsync();

        await scanStarted.Task.DefaultTimeout(TestConstants.LongTimeoutDuration);
        launcher.Kill();

        Assert.Equal(CliExitCodes.Success, await invocation.DefaultTimeout(TestConstants.LongTimeoutDuration));
        Assert.Empty(interactionService.DisplayedCancellations);
    }

    [Fact]
    public async Task DescribeCommand_Follow_CallerCancellationDuringSetupIsNotReportedAsLauncherLoss()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        var scanStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var monitor = new TestAuxiliaryBackchannelMonitor
        {
            ScanAsyncCallback = async cancellationToken =>
            {
                scanStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
        };

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.AuxiliaryBackchannelMonitorFactory = _ => monitor;
            options.OutputTextWriter = outputWriter;
            options.DisableAnsi = true;
        });
        using var launcher = new TestLauncher();
        services.AddSingleton<IEnvironment>(TestLauncher.CreateEnvironment(launcher.Id));
        using var provider = services.BuildServiceProvider();
        using var cts = new CancellationTokenSource();

        var invocation = provider.GetRequiredService<RootCommand>()
            .Parse("describe --follow --format json")
            .InvokeAsync(new System.CommandLine.InvocationConfiguration(), cts.Token);

        await scanStarted.Task.DefaultTimeout();
        await cts.CancelAsync();

        // The launcher is still alive, so this is the user's own cancellation and must be reported as one.
        Assert.Equal(CliExitCodes.Cancelled, await invocation.DefaultTimeout());
    }

    [Fact]
    public async Task DescribeCommand_WithoutFollow_DoesNotArmLauncherWatchdog()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        var scanCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var monitor = new TestAuxiliaryBackchannelMonitor
        {
            ScanAsyncCallback = async cancellationToken =>
            {
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    scanCancelled.TrySetResult();
                    throw;
                }
            }
        };

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.AuxiliaryBackchannelMonitorFactory = _ => monitor;
            options.OutputTextWriter = outputWriter;
            options.DisableAnsi = true;
        });
        // A launcher that has already exited: the watchdog probes it immediately.
        services.AddSingleton<IEnvironment>(TestLauncher.CreateExitedEnvironment());
        using var provider = services.BuildServiceProvider();
        using var cts = new CancellationTokenSource();

        var invocation = provider.GetRequiredService<RootCommand>()
            .Parse("describe --format json")
            .InvokeAsync(new System.CommandLine.InvocationConfiguration(), cts.Token);

        // A one-shot describe is not a stream a host can orphan, so the watchdog must stay disarmed:
        // only the caller's own cancellation ends it.
        await Task.Delay(TimeSpan.FromSeconds(1));
        Assert.False(scanCancelled.Task.IsCompleted, "The launcher watchdog must not be armed for a one-shot describe.");

        cts.Cancel();
        await invocation.DefaultTimeout();
        Assert.True(scanCancelled.Task.IsCompleted);
    }

    [Fact]
    public async Task DescribeCommand_WhenCanceledAtAppHostSelectionPrompt_DoesNotDisplayStoppingAspire()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        using var cts = new CancellationTokenSource();
        var prompted = false;
        var interactionService = new TestInteractionService
        {
            // Simulate the user pressing CTRL+C while the AppHost selection prompt is shown.
            PromptForSelectionCallback = (_, _, _, cancellationToken) =>
            {
                prompted = true;
                cts.Cancel();
                throw new OperationCanceledException(cancellationToken);
            }
        };

        var monitor = new TestAuxiliaryBackchannelMonitor();
        monitor.AddConnection("socket.hash1", new TestAppHostAuxiliaryBackchannel
        {
            IsInScope = false,
            AppHostInfo = new AppHostInformation
            {
                AppHostPath = Path.Combine(workspace.WorkspaceRoot.FullName, "OtherAppHost", "OtherAppHost.csproj"),
                ProcessId = 1234
            }
        });

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.AuxiliaryBackchannelMonitorFactory = _ => monitor;
            options.InteractionServiceFactory = _ => interactionService;
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateInteractiveHostEnvironment();
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("describe");

        var exitCode = await result.InvokeAsync(new System.CommandLine.InvocationConfiguration(), cts.Token).DefaultTimeout();

        Assert.True(prompted);
        Assert.Equal(CliExitCodes.Cancelled, exitCode);
        // "Stopping Aspire." implies the AppHost is being stopped, but describe never owns the AppHost.
        var cancellation = Assert.Single(interactionService.DisplayedCancellations);
        Assert.Null(cancellation.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DescribeCommand_JsonFormat_WhenAppHostPickerIsUnavailable_ReturnsActionableError(bool inScope)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var monitor = new TestAuxiliaryBackchannelMonitor();
        foreach (var pid in new[] { 1234, 5678 })
        {
            monitor.AddConnection($"socket-{pid}", new TestAppHostAuxiliaryBackchannel
            {
                IsInScope = inScope,
                AppHostInfo = new AppHostInformation
                {
                    AppHostPath = Path.Combine(workspace.Path, $"AppHost-{pid}", "apphost.cs"),
                    ProcessId = pid
                }
            });
        }

        var telemetryLogger = new FakeLogger<AspireCliTelemetry>();
        using var telemetry = new TelemetryFixture(logger: telemetryLogger, executionContext: workspace.CreateExecutionContext());
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.AuxiliaryBackchannelMonitorFactory = _ => monitor;
            options.CliHostEnvironmentFactory = _ => TestHelpers.CreateInteractiveHostEnvironment();
            options.TelemetryFactory = _ => telemetry.Telemetry;
        });

        var errorConsole = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.Yes,
            Interactive = InteractionSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Out = new AnsiConsoleOutput(stderr),
            Enrichment = new ProfileEnrichment { UseDefaultEnrichers = false }
        });
        errorConsole.Profile.Width = int.MaxValue;
        services.AddSingleton(new ConsoleEnvironment(CliServiceCollectionTestOptions.CreateAnsiConsole(stdout), errorConsole, TextReader.Null));
        using var provider = services.BuildServiceProvider();

        var exitCode = await provider.GetRequiredService<RootCommand>().Parse("describe --format json").InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.MissingRequiredArgument, exitCode);
        Assert.Empty(stdout.ToString());
        Assert.Contains(SharedCommandStrings.RunningAppHostSelectionUnavailable, stderr.ToString());
        Assert.DoesNotContain(telemetryLogger.Collector.GetSnapshot(), record => record.Id.Name == TelemetryConstants.Events.Error);
    }

    [Fact]
    public async Task DescribeCommand_FromSiblingDirectory_UsesAppHostConfiguredInAspireConfig()
    {
        // `aspire start` from repo/sibling resolves repo/aspire.config.json's AppHost, so a follow-up
        // `aspire describe` from the same directory must find that running AppHost.
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        Directory.CreateDirectory(Path.Combine(workspace.WorkspaceRoot.FullName, ".git"));
        var appHostDirectory = workspace.WorkspaceRoot.CreateSubdirectory(Path.Combine("src", "MyApp.AppHost"));
        var appHostPath = Path.Combine(appHostDirectory.FullName, "MyApp.AppHost.csproj");
        await File.WriteAllTextAsync(appHostPath, "<Project />");
        await File.WriteAllTextAsync(
            Path.Combine(workspace.WorkspaceRoot.FullName, AspireConfigFile.FileName),
            """{"appHost":{"path":"src/MyApp.AppHost/MyApp.AppHost.csproj"}}""");
        var siblingDirectory = workspace.WorkspaceRoot.CreateSubdirectory("sibling");

        var monitor = new TestAuxiliaryBackchannelMonitor();
        monitor.AddConnection("socket.configured", new TestAppHostAuxiliaryBackchannel
        {
            IsInScope = false,
            AppHostInfo = new AppHostInformation
            {
                AppHostPath = appHostPath,
                ProcessId = 1234
            },
            ResourceSnapshots =
            [
                new ResourceSnapshot { Name = "redis", DisplayName = "redis", ResourceType = "Container", State = "Running" },
            ]
        });

        var outputWriter = new TestOutputTextWriter(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.WorkingDirectory = siblingDirectory;
            options.AuxiliaryBackchannelMonitorFactory = _ => monitor;
            options.OutputTextWriter = outputWriter;
        });
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("describe --format json");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        var json = string.Join("", outputWriter.Logs);
        var output = JsonSerializer.Deserialize(json, ResourcesCommandJsonContext.RelaxedEscaping.ResourcesOutput);
        Assert.NotNull(output);
        var resource = Assert.Single(output.Resources);
        Assert.Equal("redis", resource.Name);
    }

    [Fact]
    public async Task DescribeCommand_JsonFormat_ReportsWhetherOtlpConfiguredResourcesSentTelemetry()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        using var handler = CreateTelemetryResourcesHandler(
            new ResourceInfoJson { Name = "api", InstanceId = "abc", HasTraces = true },
            new ResourceInfoJson { Name = "worker", HasLogs = true },
            // Persistent resources report their full runtime name as service.instance.id.
            new ResourceInfoJson { Name = "persistent", InstanceId = "persistent-12345678", HasTraces = true },
            new ResourceInfoJson { Name = "custom-service", InstanceId = "custom-instance", HasTraces = true });
        TestAppHostAuxiliaryBackchannel? connection = null;
        using var provider = CreateDescribeTestServices(workspace, outputWriter,
        [
            CreateOtlpResource("api-abc", "api"),
            CreateOtlpResource("frontend-xyz", "frontend"),
            CreateOtlpResource("worker-def", "worker"),
            CreateOtlpResource("persistent-12345678", "persistent", serviceName: "persistent", resourceAttributes: "service.instance.id=persistent-12345678"),
            CreateOtlpResource("renamed-1a2b", "renamed", serviceName: "custom-service", resourceAttributes: "deployment.environment=dev,service.instance.id=custom-instance"),
            CreateOtlpResource("pending-9z8y", "pending", serviceName: "{{- index .Annotations \"otel-service-name\" -}}", resourceAttributes: "service.instance.id={{- index .Annotations \"otel-service-instance-id\" -}}"),
            new() { Name = "cache", DisplayName = "cache", ResourceType = "Container", State = "Running" }
        ], configureConnection: c => ConfigureDashboardApi(connection = c), httpClientFactory: new MockHttpClientFactory(handler));

        var exitCode = await provider.GetRequiredService<RootCommand>().Parse("describe --format json").InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        var output = JsonSerializer.Deserialize(string.Join("", outputWriter.Logs), ResourcesCommandJsonContext.RelaxedEscaping.ResourcesOutput);
        Assert.NotNull(output);
        Assert.Equal(
            new (string, bool?)[]
            {
                ("api-abc", true),
                ("cache", null),
                ("frontend-xyz", false),
                ("pending-9z8y", false),
                ("persistent-12345678", true),
                ("renamed-1a2b", true),
                ("worker-def", true)
            },
            output.Resources.Select(r => (r.Name!, r.TelemetryReceived)).OrderBy(r => r.Item1, StringComparer.Ordinal));
        // The dashboard links and the telemetry lookup share one dashboard info read.
        Assert.Equal(1, connection?.DashboardInfoRequestCount);
    }

    [Fact]
    public async Task DescribeCommand_JsonFormat_DoesNotMatchCollidingCompositeTelemetryIdentity()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        using var handler = CreateTelemetryResourcesHandler(
            new ResourceInfoJson { Name = "worker-batch", InstanceId = "blue", HasTraces = true });
        using var provider = CreateDescribeTestServices(workspace, outputWriter,
        [
            CreateOtlpResource("worker-batch-blue", "worker-batch-blue", serviceName: "worker", resourceAttributes: "service.instance.id=batch-blue")
        ], configureConnection: ConfigureDashboardApi, httpClientFactory: new MockHttpClientFactory(handler));

        var exitCode = await provider.GetRequiredService<RootCommand>().Parse("describe --format json").InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        var output = JsonSerializer.Deserialize(string.Join("", outputWriter.Logs), ResourcesCommandJsonContext.RelaxedEscaping.ResourcesOutput);
        Assert.NotNull(output);
        Assert.False(Assert.Single(output.Resources).TelemetryReceived);
    }

    [Fact]
    public async Task DescribeCommand_JsonFormat_LeavesTelemetryUnknownWhenFilteredReplicaHasAmbiguousNameOnlyTelemetry()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        using var handler = CreateTelemetryResourcesHandler(new ResourceInfoJson { Name = "worker", HasTraces = true });
        using var provider = CreateDescribeTestServices(workspace, outputWriter,
        [
            CreateOtlpResource("worker-1", "worker", serviceName: "worker", resourceAttributes: "service.instance.id=worker-1"),
            CreateOtlpResource("worker-2", "worker", serviceName: "worker", resourceAttributes: "service.instance.id=worker-2")
        ], configureConnection: ConfigureDashboardApi, httpClientFactory: new MockHttpClientFactory(handler));

        var exitCode = await provider.GetRequiredService<RootCommand>().Parse("describe worker-1 --format json").InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        var output = JsonSerializer.Deserialize(string.Join("", outputWriter.Logs), ResourcesCommandJsonContext.RelaxedEscaping.ResourcesOutput);
        Assert.NotNull(output);
        var resource = Assert.Single(output.Resources);
        Assert.Null(resource.TelemetryReceived);
    }

    [Fact]
    public async Task DescribeCommand_JsonFormat_MatchesNameOnlyTelemetryForSingleWorkloadWithConfiguredInstanceId()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        using var handler = CreateTelemetryResourcesHandler(new ResourceInfoJson { Name = "worker", HasTraces = true });
        using var provider = CreateDescribeTestServices(workspace, outputWriter,
        [
            CreateOtlpResource("worker-1", "worker", serviceName: "worker", resourceAttributes: "service.instance.id=worker-1")
        ], configureConnection: ConfigureDashboardApi, httpClientFactory: new MockHttpClientFactory(handler));

        var exitCode = await provider.GetRequiredService<RootCommand>().Parse("describe --format json").InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        var output = JsonSerializer.Deserialize(string.Join("", outputWriter.Logs), ResourcesCommandJsonContext.RelaxedEscaping.ResourcesOutput);
        Assert.NotNull(output);
        Assert.True(Assert.Single(output.Resources).TelemetryReceived);
    }

    [Fact]
    public async Task DescribeCommand_JsonFormat_AttributesTelemetryWithOtherInstanceIdOnlyToSingleWorkload()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        // The app's SDK replaced the configured instance ID (for example with a generated GUID).
        using var handler = CreateTelemetryResourcesHandler(
            new ResourceInfoJson { Name = "api", InstanceId = "0f8fad5b-d9cb-469f-a165-70867728950e", HasTraces = true },
            new ResourceInfoJson { Name = "worker", InstanceId = "worker-1", HasTraces = true });
        using var provider = CreateDescribeTestServices(workspace, outputWriter,
        [
            CreateOtlpResource("api-abc", "api", serviceName: "api", resourceAttributes: "service.instance.id=api-abc"),
            CreateOtlpResource("worker-1", "worker", serviceName: "worker", resourceAttributes: "service.instance.id=worker-1"),
            CreateOtlpResource("worker-2", "worker", serviceName: "worker", resourceAttributes: "service.instance.id=worker-2")
        ], configureConnection: ConfigureDashboardApi, httpClientFactory: new MockHttpClientFactory(handler));

        var exitCode = await provider.GetRequiredService<RootCommand>().Parse("describe --format json").InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        var output = JsonSerializer.Deserialize(string.Join("", outputWriter.Logs), ResourcesCommandJsonContext.RelaxedEscaping.ResourcesOutput);
        Assert.NotNull(output);
        Assert.Equal(
            new (string, bool?)[] { ("api-abc", true), ("worker-1", true), ("worker-2", false) },
            output.Resources.Select(r => (r.Name!, r.TelemetryReceived)).OrderBy(r => r.Item1, StringComparer.Ordinal));
    }

    [Fact]
    public async Task DescribeCommand_JsonFormat_LeavesTelemetryUnknownWhenReplicasReportUnconfiguredInstanceIds()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        // Both replicas' SDKs replaced the configured instance IDs, so neither entry can be attributed to a replica.
        using var handler = CreateTelemetryResourcesHandler(
            new ResourceInfoJson { Name = "worker", InstanceId = "0f8fad5b-d9cb-469f-a165-70867728950e", HasTraces = true },
            new ResourceInfoJson { Name = "worker", InstanceId = "7c9e6679-7425-40de-944b-e07fc1f90ae7", HasTraces = true });
        using var provider = CreateDescribeTestServices(workspace, outputWriter,
        [
            CreateOtlpResource("worker-1", "worker", serviceName: "worker", resourceAttributes: "service.instance.id=worker-1"),
            CreateOtlpResource("worker-2", "worker", serviceName: "worker", resourceAttributes: "service.instance.id=worker-2")
        ], configureConnection: ConfigureDashboardApi, httpClientFactory: new MockHttpClientFactory(handler));

        var exitCode = await provider.GetRequiredService<RootCommand>().Parse("describe --format json").InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        var output = JsonSerializer.Deserialize(string.Join("", outputWriter.Logs), ResourcesCommandJsonContext.RelaxedEscaping.ResourcesOutput);
        Assert.NotNull(output);
        Assert.Equal(
            new (string, bool?)[] { ("worker-1", null), ("worker-2", null) },
            output.Resources.Select(r => (r.Name!, r.TelemetryReceived)).OrderBy(r => r.Item1, StringComparer.Ordinal));
    }

    [Theory]
    // The OpenTelemetry .NET SDK reports the configured value as written; spec-following SDKs percent-decode it.
    [InlineData("worker%2F1")]
    [InlineData("worker/1")]
    public async Task DescribeCommand_JsonFormat_MatchesPercentEncodedReplicaInstanceIdsAsWrittenOrDecoded(string reportedInstanceId)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        using var handler = CreateTelemetryResourcesHandler(
            new ResourceInfoJson { Name = "worker", InstanceId = reportedInstanceId, HasTraces = true });
        using var provider = CreateDescribeTestServices(workspace, outputWriter,
        [
            CreateOtlpResource("worker-1", "worker", serviceName: "worker", resourceAttributes: "service.instance.id=worker%2F1"),
            CreateOtlpResource("worker-2", "worker", serviceName: "worker", resourceAttributes: "service.instance.id=worker%2F2")
        ], configureConnection: ConfigureDashboardApi, httpClientFactory: new MockHttpClientFactory(handler));

        var exitCode = await provider.GetRequiredService<RootCommand>().Parse("describe --format json").InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        var output = JsonSerializer.Deserialize(string.Join("", outputWriter.Logs), ResourcesCommandJsonContext.RelaxedEscaping.ResourcesOutput);
        Assert.NotNull(output);
        Assert.Equal(
            new (string, bool?)[] { ("worker-1", true), ("worker-2", false) },
            output.Resources.Select(r => (r.Name!, r.TelemetryReceived)).OrderBy(r => r.Item1, StringComparer.Ordinal));
    }

    [Fact]
    public async Task DescribeCommand_JsonFormat_LeavesTelemetryUnknownWhenDecodedInstanceIdMatchesAnotherReplica()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        // worker/1 is worker-2's configured ID and also worker-1's ID after decoding, so either replica may have sent it.
        using var handler = CreateTelemetryResourcesHandler(
            new ResourceInfoJson { Name = "worker", InstanceId = "worker/1", HasTraces = true });
        using var provider = CreateDescribeTestServices(workspace, outputWriter,
        [
            CreateOtlpResource("worker-1", "worker", serviceName: "worker", resourceAttributes: "service.instance.id=worker%2F1"),
            CreateOtlpResource("worker-2", "worker", serviceName: "worker", resourceAttributes: "service.instance.id=worker/1")
        ], configureConnection: ConfigureDashboardApi, httpClientFactory: new MockHttpClientFactory(handler));

        var exitCode = await provider.GetRequiredService<RootCommand>().Parse("describe --format json").InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        var output = JsonSerializer.Deserialize(string.Join("", outputWriter.Logs), ResourcesCommandJsonContext.RelaxedEscaping.ResourcesOutput);
        Assert.NotNull(output);
        Assert.Equal(
            new (string, bool?)[] { ("worker-1", null), ("worker-2", null) },
            output.Resources.Select(r => (r.Name!, r.TelemetryReceived)).OrderBy(r => r.Item1, StringComparer.Ordinal));
    }

    [Fact]
    public async Task DescribeCommand_JsonFormat_CountsHiddenReplicasWhenAttributingTelemetry()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        using var handler = CreateTelemetryResourcesHandler(
            new ResourceInfoJson { Name = "worker", InstanceId = "worker-2", HasTraces = true });
        using var provider = CreateDescribeTestServices(workspace, outputWriter,
        [
            CreateOtlpResource("worker-1", "worker", serviceName: "worker", resourceAttributes: "service.instance.id=worker-1"),
            CreateOtlpResource("worker-2", "worker", serviceName: "worker", resourceAttributes: "service.instance.id=worker-2", isHidden: true)
        ], configureConnection: ConfigureDashboardApi, httpClientFactory: new MockHttpClientFactory(handler));

        var exitCode = await provider.GetRequiredService<RootCommand>().Parse("describe --format json").InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        var output = JsonSerializer.Deserialize(string.Join("", outputWriter.Logs), ResourcesCommandJsonContext.RelaxedEscaping.ResourcesOutput);
        Assert.NotNull(output);
        var resource = Assert.Single(output.Resources);
        Assert.Equal("worker-1", resource.Name);
        Assert.False(resource.TelemetryReceived);
    }

    [Fact]
    public async Task DescribeCommand_JsonFormat_ReadsTelemetryApiWithoutApiToken()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        var requestValidated = false;
        using var handler = new MockHttpMessageHandler(
            request =>
            {
                Assert.Equal("/api/telemetry/resources", request.RequestUri?.AbsolutePath);
                Assert.False(request.Headers.Contains(TelemetryCommandHelpers.ApiKeyHeaderName));
                requestValidated = true;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        JsonSerializer.Serialize(
                            new[] { new ResourceInfoJson { Name = "api", HasTraces = true } },
                            OtlpJsonSerializerContext.Default.ResourceInfoJsonArray),
                        System.Text.Encoding.UTF8,
                        "application/json")
                };
            });
        using var provider = CreateDescribeTestServices(workspace, outputWriter,
        [
            CreateOtlpResource("api", "api")
        ], configureConnection: connection => connection.DashboardInfoResponse = new GetDashboardInfoResponse
        {
            ApiBaseUrl = "http://localhost:5000",
            ApiToken = null,
            DashboardUrls = ["http://localhost:18888"]
        }, httpClientFactory: new MockHttpClientFactory(handler));

        var exitCode = await provider.GetRequiredService<RootCommand>().Parse("describe --format json").InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.True(requestValidated);
        var output = JsonSerializer.Deserialize(string.Join("", outputWriter.Logs), ResourcesCommandJsonContext.RelaxedEscaping.ResourcesOutput);
        Assert.NotNull(output);
        Assert.True(Assert.Single(output.Resources).TelemetryReceived);
    }

    [Fact]
    public async Task DescribeCommand_DefaultTable_ListsRunningResourcesThatSentNoTelemetry()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        using var handler = CreateTelemetryResourcesHandler(
            new ResourceInfoJson { Name = "api", InstanceId = "abc", DisplayName = "api-abc", HasTraces = true });
        TestAppHostAuxiliaryBackchannel? connection = null;
        using var provider = CreateDescribeTestServices(workspace, outputWriter,
        [
            CreateOtlpResource("api-abc", "api"),
            CreateOtlpResource("frontend-xyz", "frontend"),
            CreateOtlpResource("worker-def", "worker", state: "Finished"),
            new() { Name = "cache", DisplayName = "cache", ResourceType = "Container", State = "Running" }
        ], disableAnsi: true, configureConnection: c => ConfigureDashboardApi(connection = c), httpClientFactory: new MockHttpClientFactory(handler));

        var exitCode = await provider.GetRequiredService<RootCommand>().Parse("describe").InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        var notice = Assert.Single(outputWriter.Logs, line => line.Contains("no telemetry has been received", StringComparison.Ordinal));
        Assert.EndsWith(string.Format(DescribeCommandStrings.NoTelemetryReceived, "frontend"), notice.TrimEnd());
        Assert.Single(outputWriter.Logs, line => line.Contains(DescribeCommandStrings.NoTelemetryReceivedHint, StringComparison.Ordinal));
        Assert.Equal(1, connection?.DashboardInfoRequestCount);
    }

    [Fact]
    public async Task DescribeCommand_SpecificResourceWithoutOtlp_DoesNotQueryDashboard()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        var requestCount = 0;
        using var handler = new MockHttpMessageHandler(_ =>
        {
            Interlocked.Increment(ref requestCount);
            return new HttpResponseMessage(HttpStatusCode.InternalServerError);
        });
        using var provider = CreateDescribeTestServices(workspace, outputWriter,
        [
            CreateOtlpResource("frontend-xyz", "frontend"),
            new() { Name = "cache", DisplayName = "cache", ResourceType = "Container", State = "Running" }
        ], configureConnection: ConfigureDashboardApi, httpClientFactory: new MockHttpClientFactory(handler));

        var exitCode = await provider.GetRequiredService<RootCommand>().Parse("describe cache --format json").InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Equal(0, requestCount);
    }

    [Fact]
    public async Task DescribeCommand_JsonFormat_IgnoresOtlpEndpointNotSetByAppHost()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        var requestCount = 0;
        using var handler = new MockHttpMessageHandler(_ =>
        {
            Interlocked.Increment(ref requestCount);
            return new HttpResponseMessage(HttpStatusCode.InternalServerError);
        });
        // The effective environment of an executable includes variables inherited from the AppHost process, and a
        // container's includes ENV from its image. Those entries are not from the spec, so OTLP isn't configured.
        using var provider = CreateDescribeTestServices(workspace, outputWriter,
        [
            new()
            {
                Name = "script",
                DisplayName = "script",
                ResourceType = "Executable",
                State = "Running",
                EnvironmentVariables = [new() { Name = "OTEL_EXPORTER_OTLP_ENDPOINT", Value = "http://localhost:4317", IsFromSpec = false }]
            }
        ], configureConnection: ConfigureDashboardApi, httpClientFactory: new MockHttpClientFactory(handler));

        var exitCode = await provider.GetRequiredService<RootCommand>().Parse("describe --format json").InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Equal(0, requestCount);
        var output = JsonSerializer.Deserialize(string.Join("", outputWriter.Logs), ResourcesCommandJsonContext.RelaxedEscaping.ResourcesOutput);
        Assert.NotNull(output);
        var resource = Assert.Single(output.Resources);
        Assert.Null(resource.TelemetryReceived);
    }

    [Fact]
    public async Task DescribeCommand_JsonFormat_OmitsTelemetryStatusWhenDashboardApiFails()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        using var handler = new MockHttpMessageHandler(new HttpRequestException("Connection refused"));
        using var provider = CreateDescribeTestServices(workspace, outputWriter,
        [
            CreateOtlpResource("frontend-xyz", "frontend")
        ], configureConnection: ConfigureDashboardApi, httpClientFactory: new MockHttpClientFactory(handler));

        var exitCode = await provider.GetRequiredService<RootCommand>().Parse("describe --format json").InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        var output = JsonSerializer.Deserialize(string.Join("", outputWriter.Logs), ResourcesCommandJsonContext.RelaxedEscaping.ResourcesOutput);
        Assert.NotNull(output);
        var resource = Assert.Single(output.Resources);
        Assert.Equal("Running", resource.State);
        Assert.Null(resource.TelemetryReceived);
    }

    private static ResourceSnapshot CreateOtlpResource(string name, string displayName, string state = "Running", string? serviceName = null, string? resourceAttributes = null, bool isHidden = false) => new()
    {
        Name = name,
        DisplayName = displayName,
        ResourceType = "Executable",
        State = state,
        IsHidden = isHidden,
        EnvironmentVariables =
        [
            new() { Name = "OTEL_EXPORTER_OTLP_ENDPOINT", Value = "http://localhost:4318", IsFromSpec = true },
            .. serviceName is null ? Array.Empty<ResourceSnapshotEnvironmentVariable>() : [new() { Name = "OTEL_SERVICE_NAME", Value = serviceName, IsFromSpec = true }],
            .. resourceAttributes is null ? Array.Empty<ResourceSnapshotEnvironmentVariable>() : [new() { Name = "OTEL_RESOURCE_ATTRIBUTES", Value = resourceAttributes, IsFromSpec = true }]
        ]
    };

    private static void ConfigureDashboardApi(TestAppHostAuxiliaryBackchannel connection)
    {
        connection.DashboardInfoResponse = new GetDashboardInfoResponse
        {
            ApiBaseUrl = "http://localhost:5000",
            ApiToken = "test-token",
            DashboardUrls = ["http://localhost:18888"]
        };
    }

    private static MockHttpMessageHandler CreateTelemetryResourcesHandler(params ResourceInfoJson[] resources)
    {
        var json = JsonSerializer.Serialize(resources, OtlpJsonSerializerContext.Default.ResourceInfoJsonArray);
        return new MockHttpMessageHandler(request =>
        {
            Assert.Equal("/api/telemetry/resources", request.RequestUri?.AbsolutePath);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
            };
        });
    }

    private ServiceProvider CreateDescribeTestServices(
        TemporaryWorkspace workspace,
        TestOutputTextWriter outputWriter,
        List<ResourceSnapshot> resourceSnapshots,
        bool disableAnsi = false,
        DashboardUrlsState? dashboardUrlsState = null,
        Action<TestAppHostAuxiliaryBackchannel>? configureConnection = null,
        StringWriter? errorTextWriter = null,
        ICliHostEnvironment? hostEnvironment = null,
        IHttpClientFactory? httpClientFactory = null,
        IEnvironment? environment = null)
    {
        var monitor = new TestAuxiliaryBackchannelMonitor();
        var connection = new TestAppHostAuxiliaryBackchannel
        {
            IsInScope = true,
            AppHostInfo = new AppHostInformation
            {
                AppHostPath = Path.Combine(workspace.WorkspaceRoot.FullName, "TestAppHost", "TestAppHost.csproj"),
                ProcessId = 1234
            },
            ResourceSnapshots = resourceSnapshots,
            DashboardUrlsState = dashboardUrlsState
        };
        configureConnection?.Invoke(connection);
        monitor.AddConnection("socket.hash1", connection);

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.AuxiliaryBackchannelMonitorFactory = _ => monitor;
            options.OutputTextWriter = outputWriter;
            options.ErrorTextWriter = errorTextWriter;
            options.DisableAnsi = disableAnsi;
            if (hostEnvironment is not null)
            {
                options.CliHostEnvironmentFactory = _ => hostEnvironment;
            }
        });
        if (httpClientFactory is not null)
        {
            services.AddSingleton(httpClientFactory);
        }
        if (environment is not null)
        {
            services.AddSingleton(environment);
        }

        return services.BuildServiceProvider();
    }

    private static GetSlicesResponse CreateSlicesResponse()
    {
        return new GetSlicesResponse
        {
            SelectedSlices = ["catalog"],
            Slices = ["shared", "empty", "catalog"],
            Resources =
            [
                new SliceResourceInfo
                {
                    Name = "worker",
                    Slices = ["shared"],
                    ExplicitStart = false,
                    ExclusionReason = SliceExclusionReason.None,
                    BuildType = SliceBuildType.OnFirstStart
                },
                new SliceResourceInfo
                {
                    Name = "api",
                    Slices = ["shared", "catalog"],
                    InheritedFrom = "frontend",
                    ExplicitStart = false,
                    ExclusionReason = SliceExclusionReason.None,
                    BuildType = SliceBuildType.AtStartup
                },
                new SliceResourceInfo
                {
                    Name = "cache",
                    Slices = ["catalog"],
                    ExplicitStart = true,
                    ExclusionReason = SliceExclusionReason.NotInSelectedSlice,
                    BuildType = SliceBuildType.AtStartupPersistent
                },
                new SliceResourceInfo
                {
                    Name = "helper",
                    Slices = [],
                    ExplicitStart = false,
                    ExclusionReason = SliceExclusionReason.ExemptFromSelection,
                    BuildType = SliceBuildType.NotCoordinated
                },
                new SliceResourceInfo
                {
                    Name = "database",
                    Slices = ["shared"],
                    ExplicitStart = false,
                    ExclusionReason = SliceExclusionReason.NotInSelectedSlice,
                    BuildType = SliceBuildType.AtStartupShared,
                    BuildSharedWith = "api"
                },
                new SliceResourceInfo
                {
                    Name = "migration",
                    Slices = ["catalog"],
                    ExplicitStart = true,
                    ExclusionReason = SliceExclusionReason.ExemptFromSelection,
                    BuildType = SliceBuildType.AtStartupShared
                },
                new SliceResourceInfo
                {
                    Name = "api-rebuilder",
                    Slices = ["shared", "catalog"],
                    InheritedFrom = "api",
                    ExplicitStart = true,
                    ExclusionReason = SliceExclusionReason.None,
                    Hidden = true
                }
            ]
        };
    }

    private static AppHostInformation CreateAppHostInfo(TemporaryWorkspace workspace, int processId)
    {
        return new AppHostInformation
        {
            AppHostPath = Path.Combine(workspace.WorkspaceRoot.FullName, "TestAppHost", "TestAppHost.csproj"),
            ProcessId = processId
        };
    }

    private static async IAsyncEnumerable<ResourceSnapshot> ThrowObjectDisposedAfterSnapshot([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        yield return new ResourceSnapshot
        {
            Name = "redis",
            DisplayName = "redis",
            ResourceType = "Container",
            State = "Running"
        };

        await Task.Yield();
        cancellationToken.ThrowIfCancellationRequested();

        throw new ObjectDisposedException("StreamJsonRpc.JsonRpc");
    }

    private static async IAsyncEnumerable<ResourceSnapshot> EmptyResourceSnapshots([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        cancellationToken.ThrowIfCancellationRequested();
        yield break;
    }

    // An empty stream that never completes, so a follower stays parked in its idle wait instead of
    // finishing on its own. Only cancellation (from the launcher watchdog or the caller) ends it.
    private static async IAsyncEnumerable<ResourceSnapshot> IdleResourceSnapshots([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        yield break;
    }

    private static async IAsyncEnumerable<ResourceSnapshot> YieldResourceSnapshots(
        IEnumerable<ResourceSnapshot> snapshots,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        foreach (var snapshot in snapshots)
        {
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            yield return snapshot;
        }
    }

    private static async IAsyncEnumerable<ResourceSnapshot> YieldResourceSnapshotsAfter(
        Task prerequisite,
        IEnumerable<ResourceSnapshot> snapshots,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await prerequisite.WaitAsync(cancellationToken);
        await foreach (var snapshot in YieldResourceSnapshots(snapshots, cancellationToken))
        {
            yield return snapshot;
        }
    }

    private static async IAsyncEnumerable<ResourceSnapshot> YieldResourceSnapshotsImmediatelyAfter(
        Task prerequisite,
        IEnumerable<ResourceSnapshot> snapshots,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await prerequisite.WaitAsync(cancellationToken);
        foreach (var snapshot in snapshots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return snapshot;
        }
    }

    private static async IAsyncEnumerable<ResourceSnapshot> YieldResourceAfterSignaling(
        TaskCompletionSource watchStarted,
        TaskCompletionSource watchUpdateConsumed,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        watchStarted.TrySetResult();
        await Task.Yield();
        cancellationToken.ThrowIfCancellationRequested();
        yield return new ResourceSnapshot
        {
            Name = "redis",
            DisplayName = "redis",
            ResourceType = "Container",
            State = "Running",
            Version = 2,
        };
        watchUpdateConsumed.TrySetResult();
    }

    private static async IAsyncEnumerable<ResourceSnapshot> ThrowObjectDisposedAfterCancellationAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        yield return new ResourceSnapshot
        {
            Name = "redis",
            DisplayName = "redis",
            ResourceType = "Container",
            State = "Running"
        };

        var waitForCancellation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = cancellationToken.Register(() => waitForCancellation.TrySetResult());
        await waitForCancellation.Task;

        throw new ObjectDisposedException("StreamJsonRpc.JsonRpc");
    }
}
