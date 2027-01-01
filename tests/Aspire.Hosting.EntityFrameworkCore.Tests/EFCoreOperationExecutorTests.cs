// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable CS0618 // Retains legacy project operation compatibility.

#pragma warning disable ASPIREDOTNETTOOL
#pragma warning disable CS0618 // EF operations retain their original tool resource.

using System.Diagnostics;
using System.Text;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.EntityFrameworkCore.Tests.TestServices;
using Aspire.Hosting.Internal;
using Aspire.Hosting.Utils;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aspire.Hosting.EntityFrameworkCore.Tests;

public class EFCoreOperationExecutorTests
{
    [Fact]
    public async Task CaptureLogsAsync_ErrorPrefixedLinesLoggedAsError()
    {
        var logger = new CapturingLogger();
        var dataBuilder = new StringBuilder();

        var logs = CreateLogEntries(new LogLine(1, "error:   Unhandled exception: Unable to load the service index for source", false));

        using var cts = new CancellationTokenSource();
        await EFCoreOperationExecutor.CaptureLogsAsync(logs, logger, dataBuilder, cts.Token);

        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Error, entry.Level);
        Assert.Contains("Unhandled exception", entry.Message);
        Assert.Empty(dataBuilder.ToString());
    }

    [Fact]
    public async Task CaptureLogsAsync_InfoPrefixedLinesLoggedAsInformation()
    {
        var logger = new CapturingLogger();
        var dataBuilder = new StringBuilder();

        var logs = CreateLogEntries(new LogLine(1, "info:    Migration applied successfully.", false));

        using var cts = new CancellationTokenSource();
        await EFCoreOperationExecutor.CaptureLogsAsync(logs, logger, dataBuilder, cts.Token);

        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Information, entry.Level);
        Assert.Contains("Migration applied successfully", entry.Message);
        Assert.Empty(dataBuilder.ToString());
    }

    [Fact]
    public async Task CaptureLogsAsync_DataPrefixedLinesGoToDataBuilder()
    {
        var logger = new CapturingLogger();
        var dataBuilder = new StringBuilder();

        var logs = CreateLogEntries(new LogLine(1, "data:    [{\"id\":\"20240101\",\"name\":\"Init\"}]", false));

        using var cts = new CancellationTokenSource();
        await EFCoreOperationExecutor.CaptureLogsAsync(logs, logger, dataBuilder, cts.Token);

        Assert.NotEmpty(dataBuilder.ToString());
        Assert.Empty(logger.Entries);
    }

    [Fact]
    public async Task CaptureLogsAsync_StderrLinesLoggedAsError()
    {
        var logger = new CapturingLogger();
        var dataBuilder = new StringBuilder();

        var logs = CreateLogEntries(new LogLine(1, "Something failed", true));

        using var cts = new CancellationTokenSource();
        await EFCoreOperationExecutor.CaptureLogsAsync(logs, logger, dataBuilder, cts.Token);

        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Error, entry.Level);
        Assert.Contains("Something failed", entry.Message);
    }

    [Fact]
    public async Task CaptureLogsAsync_MixedOutputRoutesCorrectly()
    {
        var logger = new CapturingLogger();
        var dataBuilder = new StringBuilder();

        var logs = CreateLogEntries(
            new LogLine(1, "info:    Starting migration...", false),
            new LogLine(2, "error:   NuGet restore failed", false),
            new LogLine(3, "data:    {}", false),
            new LogLine(4, "warn:    Deprecated warning", false));

        using var cts = new CancellationTokenSource();
        await EFCoreOperationExecutor.CaptureLogsAsync(logs, logger, dataBuilder, cts.Token);

        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Information && e.Message.Contains("Starting migration"));
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("NuGet restore failed"));
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("Deprecated warning"));
        Assert.NotEmpty(dataBuilder.ToString());
    }

    [Fact]
    public async Task CaptureLogsAsync_VerbosePrefixedLinesLoggedAsDebug()
    {
        var logger = new CapturingLogger();
        var dataBuilder = new StringBuilder();

        var logs = CreateLogEntries(new LogLine(1, "verbose: Loaded assembly from cache", false));

        using var cts = new CancellationTokenSource();
        await EFCoreOperationExecutor.CaptureLogsAsync(logs, logger, dataBuilder, cts.Token);

        var entry = Assert.Single(logger.Entries);
        Assert.Contains("Loaded assembly from cache", entry.Message);
        Assert.NotEqual(LogLevel.Error, entry.Level);
    }

    [Fact]
    public async Task CaptureLogsAsync_NoErrorsProducesNoErrorLogEntries()
    {
        var logger = new CapturingLogger();
        var dataBuilder = new StringBuilder();

        var logs = CreateLogEntries(
            new LogLine(1, "info:    Applying migration '20240101_Init'...", false),
            new LogLine(2, "info:    Done.", false));

        using var cts = new CancellationTokenSource();
        await EFCoreOperationExecutor.CaptureLogsAsync(logs, logger, dataBuilder, cts.Token);

        Assert.DoesNotContain(logger.Entries, e => e.Level >= LogLevel.Error);
        Assert.NotEmpty(logger.Entries);
    }

    [Theory]
    [InlineData("net11.0", null, "net11.0", false)]
    [InlineData("net11.0", "net10.0", "net11.0", false)]
    [InlineData("net11.0;net10.0", null, "net11.0", true)]
    [InlineData("net11.0", "net10.0;net11.0", "net11.0", true)]
    [InlineData("net10.0;net11.0", "net11.0", "net11.0", true)]
    [InlineData("net10.0;net11.0", "net9.0", null, false)]
    public async Task UpdateDatabaseAsync_UsesProjectFrameworks(
        string startupFrameworks, string? migrationsFrameworks, string? expectedFramework, bool passFramework)
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        using var services = builder.Services.BuildServiceProvider();
        using var workspace = services.GetRequiredService<IFileSystemService>().TempDirectory.CreateTempSubdirectory();
        var startupPath = await WriteProjectAsync(workspace.Path, "Startup", startupFrameworks);
        var startup = builder.AddDotnetProject("api", startupPath, options => options.ExcludeLaunchProfile = true);
        var migrations = startup.AddEFMigrations("migrations");
        if (migrationsFrameworks is not null)
        {
            migrations.WithMigrationsProject(await WriteProjectAsync(workspace.Path, "Migrations", migrationsFrameworks));
        }

        using var app = builder.Build();
        var tool = new TestEfTool();
        using var executor = new EFCoreOperationExecutor(
            migrations.Resource, NullLogger.Instance, TestContext.Current.CancellationToken, app.Services, tool.Resource);

        var result = await executor.UpdateDatabaseAsync();

        Assert.True(result.Success, result.ErrorMessage);
        var arguments = Assert.Single(tool.Invocations);
        var frameworkOptions = arguments.Index()
            .Where(pair => pair.Item == "--framework" ||
                pair.Item.StartsWith("--framework=", StringComparison.Ordinal) ||
                pair.Item.StartsWith("--framework:", StringComparison.Ordinal));
        if (passFramework)
        {
            var (index, option) = Assert.Single(frameworkOptions);
            Assert.Equal("--framework", option);
            Assert.Equal(expectedFramework, arguments.ElementAtOrDefault(index + 1));
        }
        else
        {
            Assert.Empty(frameworkOptions);
        }
        Assert.Equal(expectedFramework, executor.ResolvedFramework);
    }

    [Fact]
    public async Task ResetDatabaseAsync_EvaluatesConfiguredArgumentsOncePerCommand()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        using var services = builder.Services.BuildServiceProvider();
        using var workspace = services.GetRequiredService<IFileSystemService>().TempDirectory.CreateTempSubdirectory();
        var path = await WriteProjectAsync(workspace.Path, "Startup", "net10.0;net11.0");
        var startup = builder.AddDotnetProject("api", path, options => options.ExcludeLaunchProfile = true);
        var migrations = startup.AddEFMigrations("migrations");
        var tool = new TestEfTool();
        var calls = 0;
        builder.CreateResourceBuilder(tool.Resource).WithArgs(context =>
        {
            context.Args.Add("--framework");
            context.Args.Add(++calls == 1 ? "net11.0" : "net10.0");
        });

        using var app = builder.Build();
        using var executor = new EFCoreOperationExecutor(
            migrations.Resource, NullLogger.Instance, TestContext.Current.CancellationToken, app.Services, tool.Resource);

        var result = await executor.ResetDatabaseAsync();

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(2, calls);
        Assert.Collection(tool.Invocations,
            drop => Assert.Equal(["--framework", "net11.0", "database", "drop"], drop.Take(4)),
            update => Assert.Equal(["--framework", "net10.0", "database", "update"], update.Take(4)));
        Assert.Equal("net10.0", executor.ResolvedFramework);
    }

    [Fact]
    public async Task UpdateDatabaseAsync_PropagatesCancellationDuringFrameworkProbe()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        builder.Services.AddSingleton<IChildProcessFactory>(new CancelingFrameworkProbeFactory(cts));
        using var services = builder.Services.BuildServiceProvider();
        using var workspace = services.GetRequiredService<IFileSystemService>().TempDirectory.CreateTempSubdirectory();
        var path = await WriteProjectAsync(workspace.Path, "Startup", "net10.0;net11.0");
        var startup = builder.AddDotnetProject("api", path, options => options.ExcludeLaunchProfile = true);
        var migrations = startup.AddEFMigrations("migrations");

        using var app = builder.Build();
        var tool = new TestEfTool();
        using var executor = new EFCoreOperationExecutor(
            migrations.Resource, NullLogger.Instance, cts.Token, app.Services, tool.Resource);

        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(executor.UpdateDatabaseAsync);
        Assert.Equal(cts.Token, exception.CancellationToken);
        Assert.Empty(tool.Invocations);
    }

    [Fact]
    public async Task UpdateDatabaseAsync_ReturnsFailureWhenConfiguredArgumentCallbackThrows()
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        using var services = builder.Services.BuildServiceProvider();
        using var workspace = services.GetRequiredService<IFileSystemService>().TempDirectory.CreateTempSubdirectory();
        var path = await WriteProjectAsync(workspace.Path, "Startup", "net11.0");
        var startup = builder.AddDotnetProject("api", path, options => options.ExcludeLaunchProfile = true);
        var migrations = startup.AddEFMigrations("migrations");
        var tool = new TestEfTool();
        var callbackInvoked = false;
        tool.Resource.Annotations.Add(new CommandLineArgsCallbackAnnotation(args => args.Add(GetConfiguredArgument())));

        using var app = builder.Build();
        using var executor = new EFCoreOperationExecutor(
            migrations.Resource, NullLogger.Instance, TestContext.Current.CancellationToken, app.Services, tool.Resource);

        var result = await executor.UpdateDatabaseAsync();

        Assert.True(callbackInvoked);
        Assert.False(result.Success);
        Assert.Empty(tool.Invocations);

        string GetConfiguredArgument()
        {
            callbackInvoked = true;
            throw new InvalidOperationException("Could not provide a configured tool argument.");
        }
    }

    [Theory]
    [InlineData("--framework", "net11.0")]
    [InlineData("--framework=net11.0")]
    [InlineData("--framework:net11.0")]
    public async Task GenerateMigrationBundleAsync_RespectsConfiguredFramework(params string[] configuredArgs)
    {
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        using var services = builder.Services.BuildServiceProvider();
        using var workspace = services.GetRequiredService<IFileSystemService>().TempDirectory.CreateTempSubdirectory();
        var path = await WriteProjectAsync(workspace.Path, "Startup", "net10.0;net11.0");
        var startup = builder.AddDotnetProject("api", path, options => options.ExcludeLaunchProfile = true);
        var migrations = startup.AddEFMigrations("migrations");
        var tool = new TestEfTool();
        builder.CreateResourceBuilder(tool.Resource).WithArgs(configuredArgs);
        using var app = builder.Build();
        using var executor = new EFCoreOperationExecutor(
            migrations.Resource, NullLogger.Instance, TestContext.Current.CancellationToken, app.Services, tool.Resource);

        var result = await executor.GenerateMigrationBundleAsync();

        Assert.True(result.Success, result.ErrorMessage);
        var arguments = Assert.Single(tool.Invocations);
        Assert.Equal(configuredArgs, arguments.Take(configuredArgs.Length));
        Assert.Single(arguments, argument => argument.StartsWith("--framework", StringComparison.Ordinal));
        Assert.Equal("net11.0", executor.ResolvedFramework);
    }

    private static async Task<string> WriteProjectAsync(string directory, string name, string frameworks)
    {
        var path = Path.Combine(directory, $"{name}.csproj");
        var property = frameworks.Contains(';') ? "TargetFrameworks" : "TargetFramework";
        await File.WriteAllTextAsync(path, $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <ProjectFrameworks>{frameworks}</ProjectFrameworks>
                <{property}>$(ProjectFrameworks)</{property}>
              </PropertyGroup>
            </Project>
            """, TestContext.Current.CancellationToken);

        return path;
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

    private sealed class CapturingLogger : ILogger
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = new();

        public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Entries.Add((logLevel, formatter(state, exception)));
        }

        private sealed class NullScope : IDisposable
        {
            public static readonly NullScope Instance = new();
            public void Dispose() { }
        }
    }

    private sealed class CancelingFrameworkProbeFactory(CancellationTokenSource cancellation) : IChildProcessFactory
    {
        public IChildProcess Create(ProcessStartInfo startInfo, ChildProcessOptions options)
        {
            cancellation.Cancel();
            throw new OperationCanceledException(cancellation.Token);
        }
    }
}
