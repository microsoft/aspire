// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Concurrent;
using System.Reflection;
using Aspire.Components.Common.TestUtilities;
using Aspire.Hosting.RabbitMQ;
using Aspire.TestUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using RabbitMQ.Client;
using Testcontainers.RabbitMq;
using Xunit;

namespace Aspire.RabbitMQ.Client.Tests;

public class AspireRabbitMQLoggingTests
{
    /// <summary>
    /// Tests that the RabbitMQ client logs are forwarded to the M.E.Logging correctly in an end-to-end scenario.
    ///
    /// The easiest way to ensure a log is written is to start the RabbitMQ container, establish the connection,
    /// and then stop the container. This will cause the RabbitMQ client to log an error message.
    /// </summary>
    [Fact]
    [RequiresFeature(TestFeature.Testcontainers)]
    [ActiveIssue("https://github.com/microsoft/aspire/issues/11820", typeof(PlatformDetection), nameof(PlatformDetection.IsRunningFromAzdo))]
    public async Task EndToEndLoggingTest()
    {
        await using var rabbitMqContainer = new RabbitMqBuilder($"{ComponentTestConstants.AspireTestContainerRegistry}/{RabbitMQContainerImageTags.Image}:{RabbitMQContainerImageTags.Tag}")
            .Build();
        await rabbitMqContainer.StartAsync();

        var builder = Host.CreateEmptyApplicationBuilder(null);
        builder.Configuration.AddInMemoryCollection([
            new KeyValuePair<string, string?>("ConnectionStrings:messaging", rabbitMqContainer.GetConnectionString())
        ]);

        builder.AddRabbitMQClient("messaging");

        var logger = new TestLogger();
        builder.Services.AddSingleton<ILoggerProvider>(sp => new LoggerProvider(logger));

        using var host = builder.Build();
        using var connection = host.Services.GetRequiredService<IConnection>();

        // RabbitMQ logs the reconnect exception before raising this event. A count of two
        // can instead be satisfied by the disconnect error and the start of recovery.
        var recoveryFailed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.ConnectionRecoveryErrorAsync += (_, _) =>
        {
            recoveryFailed.TrySetResult();
            return Task.CompletedTask;
        };

        await rabbitMqContainer.StopAsync();
        await rabbitMqContainer.DisposeAsync();

        await recoveryFailed.Task.WaitAsync(TimeSpan.FromMinutes(1));

        var logs = logger.Logs.ToArray();
        Assert.Contains(logs, l => l.Level == LogLevel.Information && l.Message == "Performing automatic recovery");
        Assert.Contains(logs, l => l.Level == LogLevel.Error && l.Message == "Connection recovery exception.");
    }

    [Fact]
    public void TestInfoAndWarn()
    {
        var builder = Host.CreateEmptyApplicationBuilder(null);
        builder.Services.AddSingleton<RabbitMQEventSourceLogForwarder>();

        var logger = new TestLogger();
        builder.Services.AddSingleton<ILoggerProvider>(sp => new LoggerProvider(logger));

        using var host = builder.Build();
        host.Services.GetRequiredService<RabbitMQEventSourceLogForwarder>().Start();

        var infoMessage = "This is an informational message.";
        var warningMessage = "This is a warning message.";

        LogWarn("An unrelated RabbitMQ warning.");
        LogInfo(infoMessage);

        var infoLog = Assert.Single(logger.GetLogsForMessages(infoMessage, warningMessage));
        Assert.Equal(LogLevel.Information, infoLog.Level);
        Assert.Equal(infoMessage, infoLog.Message);

        LogWarn(warningMessage);

        Assert.Collection(logger.GetLogsForMessages(infoMessage, warningMessage),
            log => Assert.Equal(infoMessage, log.Message),
            log =>
            {
                Assert.Equal(LogLevel.Warning, log.Level);
                Assert.Equal(warningMessage, log.Message);
            });
    }

    [Fact]
    public void ForwardsEventIdWithoutLevelName()
    {
        var builder = Host.CreateEmptyApplicationBuilder(null);
        builder.Services.AddSingleton<RabbitMQEventSourceLogForwarder>();

        var logger = new TestLogger();
        builder.Services.AddSingleton<ILoggerProvider>(sp => new LoggerProvider(logger));

        using var host = builder.Build();
        host.Services.GetRequiredService<RabbitMQEventSourceLogForwarder>().Start();

        const string infoMessage = "Information event ID test.";
        const string warningMessage = "Warning event ID test.";
        const string errorMessage = "Error event ID test.";
        LogInfo(infoMessage);
        LogWarn(warningMessage);
        LogError(errorMessage, new InvalidOperationException("test"));

        var logs = logger.GetLogsForMessages(infoMessage, warningMessage, errorMessage);
        Assert.Equal(3, logs.Length);

        Assert.Equal(1, logs[0].EventId.Id);
        Assert.True(string.IsNullOrEmpty(logs[0].EventId.Name));

        Assert.Equal(2, logs[1].EventId.Id);
        Assert.True(string.IsNullOrEmpty(logs[1].EventId.Name));

        Assert.Equal(3, logs[2].EventId.Id);
        Assert.True(string.IsNullOrEmpty(logs[2].EventId.Name));
    }

    [Fact]
    public void TestExceptionWithoutInnerException()
    {
        var builder = Host.CreateEmptyApplicationBuilder(null);
        builder.Services.AddSingleton<RabbitMQEventSourceLogForwarder>();

        var logger = new TestLogger();
        builder.Services.AddSingleton<ILoggerProvider>(sp => new LoggerProvider(logger));

        using var host = builder.Build();
        host.Services.GetRequiredService<RabbitMQEventSourceLogForwarder>().Start();

        var exceptionMessage = "Test exception";
        Exception testException;
        try
        {
            throw new InvalidOperationException(exceptionMessage);
        }
        catch (Exception ex)
        {
            testException = ex;
        }

        Assert.NotNull(testException);
        var logMessage = "This is an error message.";
        LogError(logMessage, testException);

        var log = Assert.Single(logger.GetLogsForMessages(logMessage));
        Assert.Equal(LogLevel.Error, log.Level);

        var errorEvent = Assert.IsAssignableFrom<IReadOnlyList<KeyValuePair<string, object?>>>(log.State);
        Assert.Equal(3, errorEvent.Count);

        Assert.Equal("exception.type", errorEvent[0].Key);
        Assert.Equal("System.InvalidOperationException", errorEvent[0].Value);

        Assert.Equal("exception.message", errorEvent[1].Key);
        Assert.Equal(exceptionMessage, errorEvent[1].Value);

        Assert.Equal("exception.stacktrace", errorEvent[2].Key);
        Assert.Contains("AspireRabbitMQLoggingTests.TestException", errorEvent[2].Value?.ToString());
    }

    [Fact]
    public void TestExceptionWithInnerException()
    {
        var builder = Host.CreateEmptyApplicationBuilder(null);
        builder.Services.AddSingleton<RabbitMQEventSourceLogForwarder>();

        var logger = new TestLogger();
        builder.Services.AddSingleton<ILoggerProvider>(sp => new LoggerProvider(logger));

        using var host = builder.Build();
        host.Services.GetRequiredService<RabbitMQEventSourceLogForwarder>().Start();

        var exceptionMessage = "Test exception";
        Exception testException;
        InvalidOperationException innerException = new("Inner exception");
        try
        {
            throw new InvalidOperationException(exceptionMessage, innerException);
        }
        catch (Exception ex)
        {
            testException = ex;
        }

        Assert.NotNull(testException);
        var logMessage = "This is an error message with an inner exception.";
        LogError(logMessage, testException);

        var log = Assert.Single(logger.GetLogsForMessages(logMessage));
        Assert.Equal(LogLevel.Error, log.Level);

        var errorEvent = Assert.IsAssignableFrom<IReadOnlyList<KeyValuePair<string, object?>>>(log.State);
        Assert.Equal(4, errorEvent.Count);

        Assert.Equal("exception.type", errorEvent[0].Key);
        Assert.Equal("System.InvalidOperationException", errorEvent[0].Value);

        Assert.Equal("exception.message", errorEvent[1].Key);
        Assert.Equal(exceptionMessage, errorEvent[1].Value);

        Assert.Equal("exception.stacktrace", errorEvent[2].Key);
        Assert.Contains("AspireRabbitMQLoggingTests.TestException", errorEvent[2].Value?.ToString());

        Assert.Equal("exception.innerexception", errorEvent[3].Key);
        Assert.Equal($"{innerException.GetType()}: {innerException.Message}", errorEvent[3].Value?.ToString());
    }

    private static readonly object s_log =
        Type.GetType("RabbitMQ.Client.Logging.RabbitMqClientEventSource, RabbitMQ.Client")!
            .GetField("Log", BindingFlags.Static | BindingFlags.Public)!
            .GetValue(null)!;

    private static void LogInfo(string message)
    {
        s_log.GetType().GetMethod("Info")!.Invoke(s_log, new object[] { message });
    }
    private static void LogWarn(string message)
    {
        s_log.GetType().GetMethod("Warn")!.Invoke(s_log, new object[] { message });
    }
    private static void LogError(string message, Exception ex)
    {
        s_log.GetType().GetMethod("Error", [typeof(string), typeof(Exception)])!.Invoke(s_log, new object[] { message, ex });
    }

    private sealed class LoggerProvider(TestLogger logger) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => logger;

        public void Dispose() { }
    }

    private sealed class TestLogger : ILogger
    {
        public BlockingCollection<(LogLevel Level, string Message, object? State, EventId EventId)> Logs { get; } = new();

        public (LogLevel Level, string Message, object? State, EventId EventId)[] GetLogsForMessages(params string[] messages)
        {
            // RabbitMQ's process-wide EventSource also forwards events from other tests.
            return Logs.Where(log => messages.Contains(log.Message, StringComparer.Ordinal)).ToArray();
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull =>
            NullLogger.Instance.BeginScope(state);

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Logs.Add((logLevel, formatter(state, exception), state, eventId));
        }
    }
}
