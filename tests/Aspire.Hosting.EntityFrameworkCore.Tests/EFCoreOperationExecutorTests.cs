// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable CS0618 // Retains legacy project operation compatibility.

#pragma warning disable ASPIREDOTNETTOOL
#pragma warning disable CS0618 // EF operations retain their original tool resource.

using System.Text;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Utils;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Testing;

namespace Aspire.Hosting.EntityFrameworkCore.Tests;

public class EFCoreOperationExecutorTests
{
    [Fact]
    public async Task CaptureLogsAsync_ErrorPrefixedLinesLoggedAsError()
    {
        var sink = new TestSink();
        var logger = new TestLogger(nameof(EFCoreOperationExecutor), sink, enabled: true);
        var dataBuilder = new StringBuilder();

        var logs = CreateLogEntries(new LogLine(1, "error:   Unhandled exception: Unable to load the service index for source", false));

        using var cts = new CancellationTokenSource();
        await EFCoreOperationExecutor.CaptureLogsAsync(logs, logger, dataBuilder, cts.Token);

        var entry = Assert.Single(sink.Writes);
        Assert.Equal(LogLevel.Error, entry.LogLevel);
        Assert.Contains("Unhandled exception", entry.Message);
        Assert.Empty(dataBuilder.ToString());
    }

    [Fact]
    public async Task CaptureLogsAsync_InfoPrefixedLinesLoggedAsInformation()
    {
        var sink = new TestSink();
        var logger = new TestLogger(nameof(EFCoreOperationExecutor), sink, enabled: true);
        var dataBuilder = new StringBuilder();

        var logs = CreateLogEntries(new LogLine(1, "info:    Migration applied successfully.", false));

        using var cts = new CancellationTokenSource();
        await EFCoreOperationExecutor.CaptureLogsAsync(logs, logger, dataBuilder, cts.Token);

        var entry = Assert.Single(sink.Writes);
        Assert.Equal(LogLevel.Information, entry.LogLevel);
        Assert.Contains("Migration applied successfully", entry.Message);
        Assert.Empty(dataBuilder.ToString());
    }

    [Fact]
    public async Task CaptureLogsAsync_DataPrefixedLinesGoToDataBuilder()
    {
        var sink = new TestSink();
        var logger = new TestLogger(nameof(EFCoreOperationExecutor), sink, enabled: true);
        var dataBuilder = new StringBuilder();

        var logs = CreateLogEntries(new LogLine(1, "data:    [{\"id\":\"20240101\",\"name\":\"Init\"}]", false));

        using var cts = new CancellationTokenSource();
        await EFCoreOperationExecutor.CaptureLogsAsync(logs, logger, dataBuilder, cts.Token);

        Assert.NotEmpty(dataBuilder.ToString());
        Assert.Empty(sink.Writes);
    }

    [Fact]
    public async Task CaptureLogsAsync_StderrLinesLoggedAsError()
    {
        var sink = new TestSink();
        var logger = new TestLogger(nameof(EFCoreOperationExecutor), sink, enabled: true);
        var dataBuilder = new StringBuilder();

        var logs = CreateLogEntries(new LogLine(1, "Something failed", true));

        using var cts = new CancellationTokenSource();
        await EFCoreOperationExecutor.CaptureLogsAsync(logs, logger, dataBuilder, cts.Token);

        var entry = Assert.Single(sink.Writes);
        Assert.Equal(LogLevel.Error, entry.LogLevel);
        Assert.Contains("Something failed", entry.Message);
    }

    [Fact]
    public async Task CaptureLogsAsync_MixedOutputRoutesCorrectly()
    {
        var sink = new TestSink();
        var logger = new TestLogger(nameof(EFCoreOperationExecutor), sink, enabled: true);
        var dataBuilder = new StringBuilder();

        var logs = CreateLogEntries(
            new LogLine(1, "info:    Starting migration...", false),
            new LogLine(2, "error:   NuGet restore failed", false),
            new LogLine(3, "data:    {}", false),
            new LogLine(4, "warn:    Deprecated warning", false));

        using var cts = new CancellationTokenSource();
        await EFCoreOperationExecutor.CaptureLogsAsync(logs, logger, dataBuilder, cts.Token);

        Assert.Contains(sink.Writes, e => e.LogLevel == LogLevel.Information && e.Message?.Contains("Starting migration") is true);
        Assert.Contains(sink.Writes, e => e.LogLevel == LogLevel.Error && e.Message?.Contains("NuGet restore failed") is true);
        Assert.Contains(sink.Writes, e => e.LogLevel == LogLevel.Warning && e.Message?.Contains("Deprecated warning") is true);
        Assert.NotEmpty(dataBuilder.ToString());
    }

    [Fact]
    public async Task CaptureLogsAsync_VerbosePrefixedLinesLoggedAsDebug()
    {
        var sink = new TestSink();
        var logger = new TestLogger(nameof(EFCoreOperationExecutor), sink, enabled: true);
        var dataBuilder = new StringBuilder();

        var logs = CreateLogEntries(new LogLine(1, "verbose: Loaded assembly from cache", false));

        using var cts = new CancellationTokenSource();
        await EFCoreOperationExecutor.CaptureLogsAsync(logs, logger, dataBuilder, cts.Token);

        var entry = Assert.Single(sink.Writes);
        Assert.Contains("Loaded assembly from cache", entry.Message);
        Assert.NotEqual(LogLevel.Error, entry.LogLevel);
    }

    [Fact]
    public async Task CaptureLogsAsync_NoErrorsProducesNoErrorLogEntries()
    {
        var sink = new TestSink();
        var logger = new TestLogger(nameof(EFCoreOperationExecutor), sink, enabled: true);
        var dataBuilder = new StringBuilder();

        var logs = CreateLogEntries(
            new LogLine(1, "info:    Applying migration '20240101_Init'...", false),
            new LogLine(2, "info:    Done.", false));

        using var cts = new CancellationTokenSource();
        await EFCoreOperationExecutor.CaptureLogsAsync(logs, logger, dataBuilder, cts.Token);

        Assert.DoesNotContain(sink.Writes, e => e.LogLevel >= LogLevel.Error);
        Assert.NotEmpty(sink.Writes);
    }

    [Fact]
    public async Task UpdateDatabaseAsync_ReturnsFailureWhenStartCommandFails()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var project = builder.AddProject<Projects.ServiceA>("myproject");
        using var app = builder.Build();
        var toolResource = CreateToolResource(_ => Task.FromResult(CommandResults.Failure("tool startup failed")));

        using var executor = new EFCoreOperationExecutor(
            new EFMigrationResource("migrations", project.Resource, dbContextTypeName: null),
            NullLogger.Instance,
            CancellationToken.None,
            app.Services,
            toolResource);

        var result = await executor.UpdateDatabaseAsync();

        Assert.False(result.Success);
        Assert.Equal("tool startup failed", result.ErrorMessage);
    }

    [Fact]
    public async Task UpdateDatabaseAsync_ReturnsFailureWhenStartCommandIsCanceled()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var project = builder.AddProject<Projects.ServiceA>("myproject");
        using var app = builder.Build();
        var toolResource = CreateToolResource(_ => Task.FromResult(CommandResults.Canceled()));

        using var executor = new EFCoreOperationExecutor(
            new EFMigrationResource("migrations", project.Resource, dbContextTypeName: null),
            NullLogger.Instance,
            CancellationToken.None,
            app.Services,
            toolResource);

        var result = await executor.UpdateDatabaseAsync();

        Assert.False(result.Success);
        Assert.Equal("dotnet-ef command was canceled.", result.ErrorMessage);
    }

    [Fact]
    public async Task GatherToolArgumentsAsync_ReplaysLaunchAndOrdinaryCallbacksForSequentialCommands()
    {
        var builder = DistributedApplication.CreateBuilder();
        var tool = builder.AddDotnetTool("ef-tool", "dotnet-ef")
            .WithArgs("persistent");
        using var app = builder.Build();
        var executionContext = new DistributedApplicationExecutionContext(DistributedApplicationOperation.Run);

        var firstCommand = new CommandLineArgsCallbackAnnotation(args => args.Add("first"));
        tool.Resource.Annotations.Add(firstCommand);

        var firstArguments = await EFResourceBuilderExtensions.GatherToolArgumentsAsync(
            tool.Resource,
            executionContext,
            NullLogger.Instance,
            CancellationToken.None);

        tool.Resource.Annotations.Remove(firstCommand);
        tool.Resource.Annotations.Add(new CommandLineArgsCallbackAnnotation(args => args.Add("second")));

        var secondArguments = await EFResourceBuilderExtensions.GatherToolArgumentsAsync(
            tool.Resource,
            executionContext,
            NullLogger.Instance,
            CancellationToken.None);

        Assert.Equal(
            new[] { "tool", "exec", "dotnet-ef", "--yes", "--", "persistent", "first" },
            firstArguments.Cast<string>());
        Assert.Equal(
            new[] { "tool", "exec", "dotnet-ef", "--yes", "--", "persistent", "second" },
            secondArguments.Cast<string>());
    }

    private static DotnetToolResource CreateToolResource(Func<ExecuteCommandContext, Task<ExecuteCommandResult>> executeCommand)
    {
        var toolResource = new DotnetToolResource("ef-tool", "dotnet-ef");
        toolResource.Annotations.Add(new ResourceCommandAnnotation(
            KnownResourceCommands.StartCommand,
            "Start",
            _ => ResourceCommandState.Enabled,
            executeCommand,
            displayDescription: null,
            arguments: null,
            confirmationMessage: null,
            iconName: null,
            iconVariant: null,
            isHighlighted: false));

        return toolResource;
    }

    private static async IAsyncEnumerable<IReadOnlyList<LogLine>> CreateLogEntries(params LogLine[] lines)
    {
        yield return lines;
        await Task.CompletedTask;
    }
}
