// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using Aspire.Cli.Backchannel;
using Aspire.Cli.Commands;
using Aspire.Cli.Resources;
using Aspire.Cli.Tests.TestServices;
using Aspire.Cli.Tests.Utils;
using Aspire.Shared.ConsoleLogs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.InternalTesting;

namespace Aspire.Cli.Tests.Commands;

public class LogsCommandTests(ITestOutputHelper outputHelper)
{
    [Fact]
    public async Task LogsCommand_Help_Works()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("logs --help");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        // Help should return success
        Assert.Equal(CliExitCodes.Success, exitCode);
    }

    [Fact]
    public void LogsCommand_JsonSerialization_PreservesNonAsciiCharacters()
    {
        // Arrange - test with Chinese, Japanese, and accented characters
        var logLine = new LogLineJson
        {
            ResourceName = "测试资源",  // Chinese: "test resource"
            Content = "日本語ログ émojis",  // Japanese log with accented characters
            IsError = false
        };

        // Act
        var json = JsonSerializer.Serialize(logLine, LogsCommandJsonContext.Ndjson.LogLineJson);

        // Assert - verify the non-ASCII characters are NOT escaped
        Assert.Contains("测试资源", json);  // Chinese should appear as-is
        Assert.Contains("日本語ログ", json);  // Japanese should appear as-is
        Assert.Contains("émojis", json);  // Accented characters should appear as-is

        // Verify it's still valid JSON that can be deserialized
        var deserialized = JsonSerializer.Deserialize(json, LogsCommandJsonContext.Ndjson.LogLineJson);
        Assert.NotNull(deserialized);
        Assert.Equal(logLine.ResourceName, deserialized.ResourceName);
        Assert.Equal(logLine.Content, deserialized.Content);
        Assert.Equal(logLine.IsError, deserialized.IsError);
    }

    [Fact]
    public void LogsCommand_JsonSerialization_DefaultContext_EscapesNonAsciiCharacters()
    {
        // This test demonstrates why we need RelaxedEscaping - the default escapes non-ASCII
        var logLine = new LogLineJson
        {
            ResourceName = "测试",  // Chinese
            Content = "Test",
            IsError = false
        };

        // Act - serialize with default context (no relaxed escaping)
        var json = JsonSerializer.Serialize(logLine, LogsCommandJsonContext.Default.LogLineJson);

        // Assert - the default context should escape non-ASCII characters
        Assert.Contains("\\u", json);  // Unicode escape sequences should be present
        Assert.DoesNotContain("测试", json);  // Chinese characters should be escaped
    }

    [Fact]
    public void LogsCommand_JsonSerialization_HandlesSpecialCharacters()
    {
        // Test special characters that need escaping in JSON
        var logLine = new LogLineJson
        {
            ResourceName = "test-resource",
            Content = "Line with \"quotes\" and \\ backslash and\ttab",
            IsError = true
        };

        var json = JsonSerializer.Serialize(logLine, LogsCommandJsonContext.Ndjson.LogLineJson);

        // Verify it's valid JSON by deserializing
        var deserialized = JsonSerializer.Deserialize(json, LogsCommandJsonContext.Ndjson.LogLineJson);
        Assert.NotNull(deserialized);
        Assert.Equal(logLine.Content, deserialized.Content);
        Assert.True(deserialized.IsError);
    }

    [Fact]
    public void LogsCommand_JsonSerialization_HandlesNewlines()
    {
        var logLine = new LogLineJson
        {
            ResourceName = "multiline",
            Content = "First line\nSecond line\r\nThird line",
            IsError = false
        };

        var json = JsonSerializer.Serialize(logLine, LogsCommandJsonContext.Ndjson.LogLineJson);
        var deserialized = JsonSerializer.Deserialize(json, LogsCommandJsonContext.Ndjson.LogLineJson);

        Assert.NotNull(deserialized);
        Assert.Equal(logLine.Content, deserialized.Content);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(-100)]
    public async Task LogsCommand_WithInvalidTailValue_ReturnsError(int tailValue)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse($"logs --tail {tailValue}");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        // Should fail validation
        Assert.NotEqual(CliExitCodes.Success, exitCode);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(10)]
    [InlineData(100)]
    [InlineData(1000)]
    public async Task LogsCommand_WithValidTailValue_PassesValidation(int tailValue)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        // Use --help to avoid needing a running AppHost
        var result = command.Parse($"logs --tail {tailValue} --help");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        // Help should succeed (validation passed)
        Assert.Equal(CliExitCodes.Success, exitCode);
    }

    [Fact]
    public async Task LogsCommand_WhenNoAppHostRunning_ReturnsSuccess()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        // Without --follow and no running AppHost, should succeed (like Unix ps with no processes)
        var result = command.Parse("logs myresource");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        // Should succeed - no running AppHost is not an error
        Assert.Equal(CliExitCodes.Success, exitCode);
    }

    [Theory]
    [InlineData("json")]
    [InlineData("Json")]
    [InlineData("JSON")]
    public async Task LogsCommand_FormatOption_IsCaseInsensitive(string format)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        // Use --help to verify the option is parsed correctly
        var result = command.Parse($"logs --format {format} --help");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
    }

    [Theory]
    [InlineData("table")]
    [InlineData("Table")]
    [InlineData("TABLE")]
    public async Task LogsCommand_FormatOption_AcceptsTable(string format)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse($"logs --format {format} --help");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
    }

    [Fact]
    public async Task LogsCommand_FormatOption_RejectsInvalidValue()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("logs --format invalid");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        // Invalid format should cause parsing error
        Assert.NotEqual(CliExitCodes.Success, exitCode);
    }

    [Fact]
    public async Task LogsCommand_FollowOption_CanBeCombinedWithTail()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("logs --follow --tail 50 --help");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
    }

    [Fact]
    public async Task LogsCommand_AllOptions_CanBeCombined()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("logs myresource --follow --tail 100 --format json --help");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
    }

    [Fact]
    public async Task LogsCommand_ShortFormOptions_Work()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper);
        using var provider = services.BuildServiceProvider();

        var command = provider.GetRequiredService<RootCommand>();
        // -f is short for --follow, -n is short for --tail
        var result = command.Parse("logs -f -n 10 --help");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
    }

    [Fact]
    public void LogsCommand_NdjsonFormat_OutputsOneObjectPerLine()
    {
        // Arrange - multiple log lines
        var logLines = new[]
        {
            new LogLineJson { ResourceName = "frontend", Content = "Starting...", IsError = false },
            new LogLineJson { ResourceName = "frontend", Content = "Ready", IsError = false },
            new LogLineJson { ResourceName = "backend", Content = "Error occurred", IsError = true }
        };

        // Act - serialize each line separately (simulating NDJSON streaming output)
        var ndjsonLines = logLines
            .Select(l => JsonSerializer.Serialize(l, LogsCommandJsonContext.Ndjson.LogLineJson))
            .ToList();

        // Assert - each line is a complete, valid JSON object
        foreach (var line in ndjsonLines)
        {
            // Verify no newlines within the JSON (compact format)
            Assert.DoesNotContain('\n', line);
            Assert.DoesNotContain('\r', line);

            // Verify it's valid JSON that can be deserialized
            var deserialized = JsonSerializer.Deserialize(line, LogsCommandJsonContext.Ndjson.LogLineJson);
            Assert.NotNull(deserialized);
        }

        // Verify NDJSON format: joining with newlines creates parseable multi-line output
        var ndjsonOutput = string.Join('\n', ndjsonLines);
        var parsedLines = ndjsonOutput.Split('\n')
            .Select(line => JsonSerializer.Deserialize(line, LogsCommandJsonContext.Ndjson.LogLineJson))
            .ToList();

        Assert.Equal(3, parsedLines.Count);
        Assert.Equal("frontend", parsedLines[0]!.ResourceName);
        Assert.Equal("backend", parsedLines[2]!.ResourceName);
        Assert.True(parsedLines[2]!.IsError);
    }

    [Fact]
    public void LogsCommand_SnapshotFormat_OutputsWrappedJsonArray()
    {
        // Arrange - multiple log lines for snapshot
        var logsOutput = new LogsOutput
        {
            Logs =
            [
                new LogLineJson { ResourceName = "frontend", Content = "Line 1", IsError = false },
                new LogLineJson { ResourceName = "frontend", Content = "Line 2", IsError = false },
                new LogLineJson { ResourceName = "backend", Content = "Error", IsError = true }
            ]
        };

        // Act - serialize as snapshot (wrapped JSON)
        var json = JsonSerializer.Serialize(logsOutput, LogsCommandJsonContext.Snapshot.LogsOutput);

        // Assert - it's a single JSON object with "logs" array
        Assert.Contains("\"logs\"", json);
        Assert.StartsWith("{", json.TrimStart());
        Assert.EndsWith("}", json.TrimEnd());

        // Verify it can be deserialized back
        var deserialized = JsonSerializer.Deserialize(json, LogsCommandJsonContext.Snapshot.LogsOutput);
        Assert.NotNull(deserialized);
        Assert.Equal(3, deserialized.Logs.Length);
        Assert.Equal("frontend", deserialized.Logs[0].ResourceName);
        Assert.True(deserialized.Logs[2].IsError);
    }

    [Fact]
    public void LogsCommand_NdjsonFormat_HandlesSpecialCharactersInContent()
    {
        // Arrange - log line with special characters that could break line-delimited parsing
        var logLine = new LogLineJson
        {
            ResourceName = "test",
            Content = "Line with\nnewline and\ttab and \"quotes\" and \\backslash",
            IsError = false
        };

        // Act
        var json = JsonSerializer.Serialize(logLine, LogsCommandJsonContext.Ndjson.LogLineJson);

        // Assert - the output should be a single line (newlines in content are escaped)
        Assert.DoesNotContain('\n', json);
        Assert.DoesNotContain('\r', json);

        // The escaped content should be present
        Assert.Contains("\\n", json);  // Escaped newline
        Assert.Contains("\\t", json);  // Escaped tab
        Assert.Contains("\\\"", json); // Escaped quotes

        // Verify round-trip works
        var deserialized = JsonSerializer.Deserialize(json, LogsCommandJsonContext.Ndjson.LogLineJson);
        Assert.NotNull(deserialized);
        Assert.Equal(logLine.Content, deserialized.Content);
    }

    [Fact]
    public async Task LogsCommand_JsonOutput_ResolvesResourceNames()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        using var provider = CreateLogsTestServices(workspace, outputWriter);

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("logs --format json");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        var jsonOutput = outputWriter.Logs.FirstOrDefault(l => l.Contains("\"logs\""));
        Assert.NotNull(jsonOutput);

        var logsOutput = JsonSerializer.Deserialize(jsonOutput, LogsCommandJsonContext.Snapshot.LogsOutput);
        Assert.NotNull(logsOutput);
        Assert.Equal(3, logsOutput.Logs.Length);

        // Logs are sorted by timestamp.
        // Unique display name should be used for the redis resource
        Assert.Equal("redis", logsOutput.Logs[0].ResourceName);

        // Replicas share the same DisplayName, so the unique Name should be used instead
        Assert.Equal("apiservice-abc123", logsOutput.Logs[1].ResourceName);
        Assert.Equal("apiservice-def456", logsOutput.Logs[2].ResourceName);
    }

    [Fact]
    public async Task LogsCommand_TextOutput_ResolvesResourceNames()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        using var provider = CreateLogsTestServices(workspace, outputWriter, disableAnsi: true);

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("logs");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        // Plain text output uses "[resourceName] content" format
        // Replicas share the same DisplayName, so the unique Name should be used instead
        Assert.Contains(outputWriter.Logs, l => l.Contains("[apiservice-abc123]"));
        Assert.Contains(outputWriter.Logs, l => l.Contains("[apiservice-def456]"));

        // Unique display name should be used for the redis resource
        Assert.Contains(outputWriter.Logs, l => l.Contains("[redis]"));
    }

    [Theory]
    [InlineData("nonexistent", true)]
    [InlineData("redis", false)]
    [InlineData("apiservice-abc123", false)]
    [InlineData("apiservice", false)]
    public async Task LogsCommand_WithResourceName_ValidatesAgainstNameAndDisplayName(string resourceName, bool expectError)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        using var provider = CreateLogsTestServices(workspace, outputWriter);

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse($"logs {resourceName} --format json");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        if (expectError)
        {
            Assert.Equal(CliExitCodes.InvalidCommand, exitCode);
        }
        else
        {
            Assert.Equal(CliExitCodes.Success, exitCode);
        }
    }

    [Fact]
    public async Task LogsCommand_JsonOutput_WithTimestamps_IncludesTimestampField()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        using var provider = CreateLogsTestServices(workspace, outputWriter);

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("logs --format json --timestamps");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        var jsonOutput = outputWriter.Logs.FirstOrDefault(l => l.Contains("\"logs\""));
        Assert.NotNull(jsonOutput);

        var logsOutput = JsonSerializer.Deserialize(jsonOutput, LogsCommandJsonContext.Snapshot.LogsOutput);
        Assert.NotNull(logsOutput);
        Assert.Equal(3, logsOutput.Logs.Length);

        // Logs are sorted by timestamp
        Assert.Equal("redis", logsOutput.Logs[0].ResourceName);
        Assert.Equal("2025-01-15T10:30:00.000Z", logsOutput.Logs[0].Timestamp);
        Assert.Equal("Ready to accept connections", logsOutput.Logs[0].Content);
        Assert.False(logsOutput.Logs[0].IsError);

        Assert.Equal("apiservice-abc123", logsOutput.Logs[1].ResourceName);
        Assert.Equal("2025-01-15T10:30:01.000Z", logsOutput.Logs[1].Timestamp);
        Assert.Equal("Hello from replica 1", logsOutput.Logs[1].Content);
        Assert.False(logsOutput.Logs[1].IsError);

        Assert.Equal("apiservice-def456", logsOutput.Logs[2].ResourceName);
        Assert.Equal("2025-01-15T10:30:02.000Z", logsOutput.Logs[2].Timestamp);
        Assert.Equal("Hello from replica 2", logsOutput.Logs[2].Content);
        Assert.False(logsOutput.Logs[2].IsError);
    }

    [Fact]
    public async Task LogsCommand_JsonOutput_WithoutTimestamps_OmitsTimestampField()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        using var provider = CreateLogsTestServices(workspace, outputWriter);

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("logs --format json");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        var jsonOutput = outputWriter.Logs.FirstOrDefault(l => l.Contains("\"logs\""));
        Assert.NotNull(jsonOutput);

        var logsOutput = JsonSerializer.Deserialize(jsonOutput, LogsCommandJsonContext.Snapshot.LogsOutput);
        Assert.NotNull(logsOutput);
        Assert.Equal(3, logsOutput.Logs.Length);

        // Timestamp should be null when --timestamps is not specified
        // Logs are sorted by timestamp
        Assert.Equal("redis", logsOutput.Logs[0].ResourceName);
        Assert.Null(logsOutput.Logs[0].Timestamp);
        Assert.Equal("Ready to accept connections", logsOutput.Logs[0].Content);
        Assert.False(logsOutput.Logs[0].IsError);

        Assert.Equal("apiservice-abc123", logsOutput.Logs[1].ResourceName);
        Assert.Null(logsOutput.Logs[1].Timestamp);
        Assert.Equal("Hello from replica 1", logsOutput.Logs[1].Content);
        Assert.False(logsOutput.Logs[1].IsError);

        Assert.Equal("apiservice-def456", logsOutput.Logs[2].ResourceName);
        Assert.Null(logsOutput.Logs[2].Timestamp);
        Assert.Equal("Hello from replica 2", logsOutput.Logs[2].Content);
        Assert.False(logsOutput.Logs[2].IsError);
    }

    [Fact]
    public async Task LogsCommand_TextOutput_WithTimestamps_IncludesTimestampPrefix()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        using var provider = CreateLogsTestServices(workspace, outputWriter, disableAnsi: true);

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("logs --timestamps");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        // Logs are sorted by timestamp, timestamp prefix is ISO 8601 round-trip format
        var logLines = outputWriter.Logs.Where(l => l.StartsWith("2025-", StringComparison.Ordinal)).ToList();
        Assert.Equal(3, logLines.Count);
        Assert.Equal("2025-01-15T10:30:00.000Z [redis] Ready to accept connections", logLines[0]);
        Assert.Equal("2025-01-15T10:30:01.000Z [apiservice-abc123] Hello from replica 1", logLines[1]);
        Assert.Equal("2025-01-15T10:30:02.000Z [apiservice-def456] Hello from replica 2", logLines[2]);
    }

    [Fact]
    public async Task LogsCommand_TextOutput_WithoutTimestamps_NoTimestampPrefix()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        using var provider = CreateLogsTestServices(workspace, outputWriter, disableAnsi: true);

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("logs");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        // Without --timestamps, log lines start with "[resourceName]" with no timestamp prefix
        // Logs are sorted by timestamp
        var logLines = outputWriter.Logs.Where(l => l.StartsWith("[", StringComparison.Ordinal)).ToList();
        Assert.Equal(3, logLines.Count);
        Assert.Equal("[redis] Ready to accept connections", logLines[0]);
        Assert.Equal("[apiservice-abc123] Hello from replica 1", logLines[1]);
        Assert.Equal("[apiservice-def456] Hello from replica 2", logLines[2]);
    }

    [Fact]
    public async Task LogsCommand_TextOutput_StripsAnsiControlSequences_WhenAnsiDisabled()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        using var provider = CreateLogsTestServices(
            workspace,
            outputWriter,
            disableAnsi: true,
            logLines:
            [
                new ResourceLogLine
                {
                    ResourceName = "redis",
                    LineNumber = 1,
                    Content = "2025-01-15T10:30:00Z \u001b[38;5;252mReady\u001b[0m to accept connections",
                    IsError = false
                }
            ]);

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("logs");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        var logLine = Assert.Single(outputWriter.Logs, l => l.StartsWith("[", StringComparison.Ordinal));
        Assert.Equal("[redis] Ready to accept connections", logLine);
        Assert.DoesNotContain("\u001b", logLine, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LogsCommand_TextOutput_PreservesLiteralEmojiShortcodes(bool disableAnsi)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        using var provider = CreateLogsTestServices(
            workspace,
            outputWriter,
            disableAnsi: disableAnsi,
            logLines:
            [
                new ResourceLogLine
                {
                    ResourceName = "redis",
                    LineNumber = 1,
                    Content = "2025-01-15T10:30:00Z [literal] :rocket:rocket:",
                    IsError = false
                }
            ]);

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("logs --timestamps");

        Assert.Equal(CliExitCodes.Success, await result.InvokeAsync().DefaultTimeout());

        var logLine = Assert.Single(outputWriter.Logs.Select(AnsiParser.StripControlSequences),
            line => line.StartsWith("2025-", StringComparison.Ordinal));
        Assert.Equal("2025-01-15T10:30:00.000Z [redis] [literal] :rocket:rocket:", logLine);
    }

    [Fact]
    public async Task LogsCommand_JsonOutput_PreservesAnsiControlSequences()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        using var provider = CreateLogsTestServices(
            workspace,
            outputWriter,
            disableAnsi: true,
            logLines:
            [
                new ResourceLogLine
                {
                    ResourceName = "redis",
                    LineNumber = 1,
                    Content = "2025-01-15T10:30:00Z \u001b[38;5;252mReady\u001b[0m to accept connections",
                    IsError = false
                }
            ]);

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("logs --format json");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        var jsonOutput = outputWriter.Logs.First(l => l.Contains("\"logs\"", StringComparison.Ordinal));
        var logsOutput = JsonSerializer.Deserialize(jsonOutput, LogsCommandJsonContext.Snapshot.LogsOutput);

        Assert.NotNull(logsOutput);
        var log = Assert.Single(logsOutput.Logs);
        Assert.Equal("\u001b[38;5;252mReady\u001b[0m to accept connections", log.Content);
    }

    [Fact]
    public async Task LogsCommand_HiddenResources_AreExcludedByDefault()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        using var provider = CreateLogsTestServicesWithHidden(workspace, outputWriter);

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("logs --format json");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        var jsonOutput = outputWriter.Logs.FirstOrDefault(l => l.Contains("\"logs\""));
        Assert.NotNull(jsonOutput);

        var logsOutput = JsonSerializer.Deserialize(jsonOutput, LogsCommandJsonContext.Snapshot.LogsOutput);
        Assert.NotNull(logsOutput);

        // Only visible resource logs should be present
        Assert.All(logsOutput.Logs, l => Assert.Equal("redis", l.ResourceName));
        Assert.DoesNotContain(logsOutput.Logs, l => l.ResourceName == "aspire-dashboard");
    }

    [Fact]
    public async Task LogsCommand_IncludeHidden_ShowsHiddenResourceLogs()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        using var provider = CreateLogsTestServicesWithHidden(workspace, outputWriter);

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("logs --format json --include-hidden");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        var jsonOutput = outputWriter.Logs.FirstOrDefault(l => l.Contains("\"logs\""));
        Assert.NotNull(jsonOutput);

        var logsOutput = JsonSerializer.Deserialize(jsonOutput, LogsCommandJsonContext.Snapshot.LogsOutput);
        Assert.NotNull(logsOutput);

        // Both visible and hidden resource logs should be present
        Assert.Contains(logsOutput.Logs, l => l.ResourceName == "redis");
        Assert.Contains(logsOutput.Logs, l => l.ResourceName == "aspire-dashboard");
    }

    [Fact]
    public async Task LogsCommand_SpecificHiddenResource_WorksWithoutFlag()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        using var provider = CreateLogsTestServicesWithHidden(workspace, outputWriter);

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("logs aspire-dashboard --format json");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        var jsonOutput = outputWriter.Logs.FirstOrDefault(l => l.Contains("\"logs\""));
        Assert.NotNull(jsonOutput);

        var logsOutput = JsonSerializer.Deserialize(jsonOutput, LogsCommandJsonContext.Snapshot.LogsOutput);
        Assert.NotNull(logsOutput);

        Assert.All(logsOutput.Logs, l => Assert.Equal("aspire-dashboard", l.ResourceName));
    }

    [Fact]
    public async Task LogsCommand_NewResourceAfterInitialSnapshot_LogsAreIncluded()
    {
        // Verifies that logs from a resource not present in the initial snapshot
        // (e.g. a resource that came online after streaming started) are still shown.
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);

        var monitor = new TestAuxiliaryBackchannelMonitor();
        var connection = new TestAppHostAuxiliaryBackchannel
        {
            IsInScope = true,
            AppHostInfo = new AppHostInformation
            {
                AppHostPath = Path.Combine(workspace.WorkspaceRoot.FullName, "TestAppHost", "TestAppHost.csproj"),
                ProcessId = 1234
            },
            ResourceSnapshots =
            [
                new ResourceSnapshot
                {
                    Name = "redis",
                    DisplayName = "redis",
                    ResourceType = "Container",
                    State = "Running"
                },
                new ResourceSnapshot
                {
                    Name = "aspire-dashboard",
                    DisplayName = "aspire-dashboard",
                    ResourceType = "Executable",
                    State = "Hidden"
                }
            ],
            LogLines =
            [
                new ResourceLogLine
                {
                    ResourceName = "redis",
                    LineNumber = 1,
                    Content = "2025-01-15T10:30:00Z Ready to accept connections",
                    IsError = false
                },
                new ResourceLogLine
                {
                    ResourceName = "aspire-dashboard",
                    LineNumber = 1,
                    Content = "2025-01-15T10:30:01Z Dashboard started",
                    IsError = false
                },
                new ResourceLogLine
                {
                    ResourceName = "webapi",
                    LineNumber = 1,
                    Content = "2025-01-15T10:30:02Z Webapi started",
                    IsError = false
                }
            ]
        };
        monitor.AddConnection("socket.hash1", connection);

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.AuxiliaryBackchannelMonitorFactory = _ => monitor;
            options.OutputTextWriter = outputWriter;
            options.DisableAnsi = false;
        });

        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("logs --format json");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        var jsonOutput = outputWriter.Logs.FirstOrDefault(l => l.Contains("\"logs\""));
        Assert.NotNull(jsonOutput);

        var logsOutput = JsonSerializer.Deserialize(jsonOutput, LogsCommandJsonContext.Snapshot.LogsOutput);
        Assert.NotNull(logsOutput);

        // redis logs should be present (visible resource in initial snapshot)
        Assert.Contains(logsOutput.Logs, l => l.ResourceName == "redis");
        // webapi logs should be present even though it was not in the initial snapshot
        Assert.Contains(logsOutput.Logs, l => l.ResourceName == "webapi");
        // aspire-dashboard logs should still be excluded (hidden)
        Assert.DoesNotContain(logsOutput.Logs, l => l.ResourceName == "aspire-dashboard");
    }

    [Fact]
    public async Task LogsCommand_HiddenResourceAfterInitialSnapshot_IsExcludedInFollowMode()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);

        var monitor = new TestAuxiliaryBackchannelMonitor();
        var snapshotsCallCount = 0;

        var connection = new TestAppHostAuxiliaryBackchannel
        {
            IsInScope = true,
            AppHostInfo = new AppHostInformation
            {
                AppHostPath = Path.Combine(workspace.WorkspaceRoot.FullName, "TestAppHost", "TestAppHost.csproj"),
                ProcessId = 1234
            },
            ResourceSnapshots =
            [
                new ResourceSnapshot
                {
                    Name = "redis",
                    DisplayName = "redis",
                    ResourceType = "Container",
                    State = "Running"
                }
            ],
            LogLines =
            [
                new ResourceLogLine
                {
                    ResourceName = "redis",
                    LineNumber = 1,
                    Content = "2025-01-15T10:30:00Z Ready to accept connections",
                    IsError = false
                },
                new ResourceLogLine
                {
                    ResourceName = "late-hidden",
                    LineNumber = 1,
                    Content = "2025-01-15T10:30:01Z Hidden resource log",
                    IsError = false
                }
            ],
            GetResourceSnapshotsHandler = _ =>
            {
                snapshotsCallCount++;
                return Task.FromResult(snapshotsCallCount == 1
                    ? new List<ResourceSnapshot>
                    {
                        new()
                        {
                            Name = "redis",
                            DisplayName = "redis",
                            ResourceType = "Container",
                            State = "Running"
                        }
                    }
                    : new List<ResourceSnapshot>
                    {
                        new()
                        {
                            Name = "redis",
                            DisplayName = "redis",
                            ResourceType = "Container",
                            State = "Running"
                        },
                        new()
                        {
                            Name = "late-hidden",
                            DisplayName = "late-hidden",
                            ResourceType = "Executable",
                            State = "Hidden"
                        }
                    });
            },
            WatchResourceSnapshotsHandler = (_, cancellationToken) => WatchWithLateHidden(cancellationToken)
        };
        monitor.AddConnection("socket.hash1", connection);

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.AuxiliaryBackchannelMonitorFactory = _ => monitor;
            options.OutputTextWriter = outputWriter;
            options.DisableAnsi = true;
        });

        using var provider = services.BuildServiceProvider();
        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("logs --follow");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Contains(outputWriter.Logs, l => l.Contains("[redis] Ready to accept connections", StringComparison.Ordinal));
        Assert.DoesNotContain(outputWriter.Logs, l => l.Contains("late-hidden", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LogsCommand_Follow_WhenBackchannelIsDisposed_ExitsSuccessfully()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        using var errorWriter = new StringWriter();
        using var provider = CreateLogsTestServices(workspace, outputWriter, configureConnection: connection =>
        {
            connection.AppHostInfo = CreateAppHostInfo(workspace, Environment.ProcessId);
            connection.GetResourceLogsHandler = static (_, _, cancellationToken) => ThrowObjectDisposedAfterLogAsync(cancellationToken);
        }, errorTextWriter: errorWriter);

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("logs --follow --format json");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Single(outputWriter.Logs, l => l.TrimStart().StartsWith("{", StringComparison.Ordinal));
        Assert.DoesNotContain(outputWriter.Logs, l => l.Contains("unexpected error occurred", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(InteractionServiceStrings.AppHostConnectionLostGeneric, errorWriter.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task LogsCommand_Follow_WhenAppHostHasExited_WritesShutdownMessageToStderr()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        using var errorWriter = new StringWriter();
        using var provider = CreateLogsTestServices(workspace, outputWriter, configureConnection: connection =>
        {
            connection.AppHostInfo = CreateAppHostInfo(workspace, int.MaxValue);
            connection.GetResourceLogsHandler = static (_, _, cancellationToken) => ThrowObjectDisposedAfterLogAsync(cancellationToken);
        }, errorTextWriter: errorWriter);

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("logs --follow --format json");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Single(outputWriter.Logs, l => l.TrimStart().StartsWith("{", StringComparison.Ordinal));
        Assert.Contains(InteractionServiceStrings.AppHostShutDown, errorWriter.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("", CliExitCodes.InvalidCommand)]
    [InlineData("--follow", CliExitCodes.Success)]
    public async Task LogsCommand_WhenBackchannelClosesDuringInitialLoad_WritesStatusToStderr(string arguments, int expectedExitCode)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        using var errorWriter = new StringWriter();
        using var provider = CreateLogsTestServices(workspace, outputWriter, configureConnection: connection =>
        {
            connection.AppHostInfo = CreateAppHostInfo(workspace, Environment.ProcessId);
            connection.GetResourceSnapshotsHandler = _ => Task.FromException<List<ResourceSnapshot>>(new StreamJsonRpc.ConnectionLostException());
        }, errorTextWriter: errorWriter);
        var command = provider.GetRequiredService<RootCommand>();

        var exitCode = await command.Parse($"logs --format json {arguments}").InvokeAsync().DefaultTimeout();

        Assert.Equal(expectedExitCode, exitCode);
        Assert.Empty(outputWriter.Logs);
        Assert.Contains(InteractionServiceStrings.AppHostConnectionLostGeneric, errorWriter.ToString().Split(Environment.NewLine));
    }

    [Theory]
    [InlineData("", null)]
    [InlineData("--head 2", "Head")]
    [InlineData("--tail 2", "Tail")]
    public async Task LogsCommand_WhenBackchannelClosesWhileReadingLogs_WritesStatusToStderrAndFails(
        string arguments, string? expectedDirection)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        using var errorWriter = new StringWriter();
        using var provider = CreateLogsTestServices(workspace, outputWriter, configureConnection: connection =>
        {
            connection.AppHostInfo = CreateAppHostInfo(workspace, Environment.ProcessId);
            if (expectedDirection is not null)
            {
                connection.SupportsV3 = true;
                connection.SupportsConsoleLogSnapshotsV1 = true;
                connection.GetConsoleLogBatchesHandler = (request, cancellationToken) =>
                {
                    Assert.NotNull(request.Snapshot);
                    Assert.Equal(expectedDirection, request.Snapshot.Direction.ToString());
                    return ThrowConnectionLostAsync(
                        new ResourceLogBatch { Lines = [CreateLogLine()] }, cancellationToken);
                };
            }
            else
            {
                connection.GetResourceLogsHandler = static (_, _, cancellationToken) =>
                    ThrowConnectionLostAsync(CreateLogLine(), cancellationToken);
            }
        }, errorTextWriter: errorWriter);

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse($"logs --format json {arguments}");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.InvalidCommand, exitCode);
        Assert.Empty(outputWriter.Logs);
        Assert.Contains(InteractionServiceStrings.AppHostConnectionLostGeneric, errorWriter.ToString().Split(Environment.NewLine));

        static ResourceLogLine CreateLogLine() =>
            new() { ResourceName = "redis", LineNumber = 1, Content = "Ready to accept connections", IsError = false };

        static async IAsyncEnumerable<T> ThrowConnectionLostAsync<T>(T entry, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            yield return entry;
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            throw new StreamJsonRpc.ConnectionLostException();
        }
    }

    [Theory]
    [InlineData("", CliExitCodes.Cancelled)]
    [InlineData("--follow", CliExitCodes.Success)]
    public async Task LogsCommand_WhenCanceledAndBackchannelIsDisposed_ReportsCancellation(
        string arguments, int expectedExitCode)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        using var errorWriter = new StringWriter();
        using var cts = new CancellationTokenSource();
        using var provider = CreateLogsTestServices(workspace, outputWriter, configureConnection: connection =>
        {
            connection.AppHostInfo = CreateAppHostInfo(workspace, Environment.ProcessId);
            connection.GetResourceLogsHandler = (_, _, _) => ThrowObjectDisposedAfterCancellationAsync(cts);
        }, errorTextWriter: errorWriter);

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse($"logs --format json {arguments}");

        var exitCode = await result.InvokeAsync(cancellationToken: cts.Token).DefaultTimeout();

        Assert.Equal(expectedExitCode, exitCode);
        Assert.DoesNotContain(InteractionServiceStrings.AppHostConnectionLostGeneric, errorWriter.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(InteractionServiceStrings.AppHostShutDown, errorWriter.ToString(), StringComparison.Ordinal);
    }

    private ServiceProvider CreateLogsTestServicesWithHidden(
        TemporaryWorkspace workspace,
        TestOutputTextWriter outputWriter,
        bool disableAnsi = false)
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
            ResourceSnapshots =
            [
                new ResourceSnapshot
                {
                    Name = "redis",
                    DisplayName = "redis",
                    ResourceType = "Container",
                    State = "Running"
                },
                new ResourceSnapshot
                {
                    Name = "aspire-dashboard",
                    DisplayName = "aspire-dashboard",
                    ResourceType = "Executable",
                    State = "Hidden"
                }
            ],
            LogLines =
            [
                new ResourceLogLine
                {
                    ResourceName = "redis",
                    LineNumber = 1,
                    Content = "2025-01-15T10:30:00Z Ready to accept connections",
                    IsError = false
                },
                new ResourceLogLine
                {
                    ResourceName = "aspire-dashboard",
                    LineNumber = 1,
                    Content = "2025-01-15T10:30:01Z Dashboard started",
                    IsError = false
                }
            ]
        };
        monitor.AddConnection("socket.hash1", connection);

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.AuxiliaryBackchannelMonitorFactory = _ => monitor;
            options.OutputTextWriter = outputWriter;
            options.DisableAnsi = disableAnsi;
        });

        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task LogsCommand_WithSearchOption_FiltersLogsByContent()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);

        using var provider = CreateLogsTestServices(workspace, outputWriter, disableAnsi: true,
            logLines:
            [
                new ResourceLogLine { ResourceName = "redis", LineNumber = 1, Content = "Ready to accept connections", IsError = false },
                new ResourceLogLine { ResourceName = "redis", LineNumber = 2, Content = "Connection timeout error", IsError = true },
                new ResourceLogLine { ResourceName = "redis", LineNumber = 3, Content = "Client connected from 127.0.0.1", IsError = false }
            ]);

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("logs redis --search timeout --format json");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        var jsonOutput = outputWriter.Logs.FirstOrDefault(l => l.Contains("\"logs\""));
        Assert.NotNull(jsonOutput);

        var logsOutput = JsonSerializer.Deserialize(jsonOutput, LogsCommandJsonContext.Snapshot.LogsOutput);
        Assert.NotNull(logsOutput);

        // Only the log containing "timeout" should be returned
        Assert.Single(logsOutput.Logs);
        Assert.Contains("timeout", logsOutput.Logs[0].Content, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task LogsCommand_WithSearchOption_MatchesAnsiStrippedContent()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);

        using var provider = CreateLogsTestServices(workspace, outputWriter, disableAnsi: true,
            logLines:
            [
                new ResourceLogLine { ResourceName = "redis", LineNumber = 1, Content = "Re\u001b[31mady", IsError = false },
                new ResourceLogLine { ResourceName = "redis", LineNumber = 2, Content = "haystack", IsError = false }
            ]);

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("logs redis --search Ready --format json");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        var jsonOutput = outputWriter.Logs.FirstOrDefault(l => l.Contains("\"logs\""));
        Assert.NotNull(jsonOutput);

        var logsOutput = JsonSerializer.Deserialize(jsonOutput, LogsCommandJsonContext.Snapshot.LogsOutput);
        Assert.NotNull(logsOutput);

        var log = Assert.Single(logsOutput.Logs);
        Assert.Equal("Re\u001b[31mady", log.Content);
    }

    [Fact]
    public async Task LogsCommand_WithSearchOption_NoMatch_ReturnsEmptyLogs()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);

        using var provider = CreateLogsTestServices(workspace, outputWriter, disableAnsi: true,
            logLines:
            [
                new ResourceLogLine { ResourceName = "redis", LineNumber = 1, Content = "Ready to accept connections", IsError = false }
            ]);

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("logs redis --search nonexistent --format json");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        var jsonOutput = outputWriter.Logs.FirstOrDefault(l => l.Contains("\"logs\""));
        Assert.NotNull(jsonOutput);

        var logsOutput = JsonSerializer.Deserialize(jsonOutput, LogsCommandJsonContext.Snapshot.LogsOutput);
        Assert.NotNull(logsOutput);
        Assert.Empty(logsOutput.Logs);
    }

    [Fact]
    public async Task LogsCommand_WithSearchOption_MultipleWords_MatchesEachFragmentSeparately()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);

        using var provider = CreateLogsTestServices(workspace, outputWriter, disableAnsi: true,
            logLines:
            [
                new ResourceLogLine { ResourceName = "redis", LineNumber = 1, Content = "Connection timeout error on port 6379", IsError = true },
                new ResourceLogLine { ResourceName = "redis", LineNumber = 2, Content = "Connection established successfully", IsError = false },
                new ResourceLogLine { ResourceName = "redis", LineNumber = 3, Content = "Timeout waiting for response", IsError = true },
                new ResourceLogLine { ResourceName = "redis", LineNumber = 4, Content = "Ready to accept connections", IsError = false }
            ]);

        var command = provider.GetRequiredService<RootCommand>();
        // Two words: both "Connection" AND "timeout" must appear in the same log line
        var result = command.Parse("logs redis --search \"Connection timeout\" --format json");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        var jsonOutput = outputWriter.Logs.FirstOrDefault(l => l.Contains("\"logs\""));
        Assert.NotNull(jsonOutput);

        var logsOutput = JsonSerializer.Deserialize(jsonOutput, LogsCommandJsonContext.Snapshot.LogsOutput);
        Assert.NotNull(logsOutput);

        // Only the line containing BOTH fragments should match
        Assert.Single(logsOutput.Logs);
        Assert.Contains("Connection timeout error", logsOutput.Logs[0].Content);
    }

    [Fact]
    public async Task LogsCommand_WithSearchOption_QualifierSyntaxTreatedAsFreeText()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);

        using var provider = CreateLogsTestServices(workspace, outputWriter, disableAnsi: true,
            logLines:
            [
                new ResourceLogLine { ResourceName = "redis", LineNumber = 1, Content = "level:error something failed", IsError = true },
                new ResourceLogLine { ResourceName = "redis", LineNumber = 2, Content = "Normal operation", IsError = false }
            ]);

        var command = provider.GetRequiredService<RootCommand>();
        // Qualifier-like syntax "level:error" should be treated as free text for logs
        var result = command.Parse("logs redis --search level:error --format json");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        var jsonOutput = outputWriter.Logs.FirstOrDefault(l => l.Contains("\"logs\""));
        Assert.NotNull(jsonOutput);

        var logsOutput = JsonSerializer.Deserialize(jsonOutput, LogsCommandJsonContext.Snapshot.LogsOutput);
        Assert.NotNull(logsOutput);

        // The qualifier value "error" is treated as a text fragment and matches
        Assert.Single(logsOutput.Logs);
        Assert.Contains("level:error", logsOutput.Logs[0].Content);
    }

    [Theory]
    [InlineData("--head 3", "Head", 3)]
    [InlineData("--tail 2", "Tail", 2)]
    public async Task LogsCommand_WithSnapshotCapability_RendersTheLinesTheAppHostSelected(string arguments, string expectedDirection, int expectedLimit)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        var requests = new List<GetConsoleLogsRequest>();

        using var provider = CreateLogsTestServices(workspace, outputWriter, disableAnsi: true,
            configureConnection: connection =>
            {
                connection.SupportsV3 = true;
                connection.SupportsConsoleLogSnapshotsV1 = true;
                connection.GetConsoleLogBatchesHandler = (request, cancellationToken) =>
                {
                    requests.Add(request);

                    // The order and the search are the AppHost's decision, so the CLI must keep lines it would have
                    // sorted or filtered differently itself.
                    return EnumerateLogBatchesAsync(
                    [
                        new ResourceLogBatch { Lines = [new ResourceLogLine { ResourceName = "apiservice-def456", LineNumber = 1, Content = "2025-01-15T10:30:05Z selected first", IsError = false }] },
                        new ResourceLogBatch { Lines = [new ResourceLogLine { ResourceName = "apiservice-abc123", LineNumber = 1, Content = "2025-01-15T10:30:01Z selected second", IsError = false }], TotalMatchCount = 10 }
                    ], cancellationToken);
                };
            });

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse($"logs apiservice {arguments} --search needle --format json");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        var request = Assert.Single(requests);
        Assert.Equal("apiservice", request.ResourceName);
        Assert.False(request.Follow);
        Assert.Equal("needle", request.Search);
        Assert.Null(request.Tail);
        Assert.True(request.IncludeHidden);

        Assert.NotNull(request.Snapshot);
        Assert.Equal(expectedDirection, request.Snapshot.Direction.ToString());
        Assert.Equal(expectedLimit, request.Snapshot.Limit);
        // The labels this client gives each line: redis is unique, and apiservice has two replicas, shown by id.
        Assert.NotNull(request.Snapshot.ResourceLabels);
        Assert.Equal(
            [
                KeyValuePair.Create("apiservice-abc123", "apiservice-abc123"),
                KeyValuePair.Create("apiservice-def456", "apiservice-def456"),
                KeyValuePair.Create("redis", "redis")
            ],
            request.Snapshot.ResourceLabels.OrderBy(pair => pair.Key, StringComparer.Ordinal));

        Assert.Equal(["selected first", "selected second"], ReadSnapshotContent(outputWriter));
    }

    [Fact]
    public async Task LogsCommand_WithSnapshotCapability_ShowsNoLinesWhenTheAppHostFoundNone()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        var requests = new List<GetConsoleLogsRequest>();

        using var provider = CreateLogsTestServices(workspace, outputWriter, disableAnsi: true,
            configureConnection: connection =>
            {
                connection.SupportsV3 = true;
                connection.SupportsConsoleLogSnapshotsV1 = true;
                connection.GetConsoleLogBatchesHandler = (request, cancellationToken) =>
                {
                    requests.Add(request);
                    return EnumerateLogBatchesAsync([new ResourceLogBatch { Lines = [], TotalMatchCount = 0 }], cancellationToken);
                };
            });

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("logs --head 5 --format json");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        // The count says that the AppHost answered, so the history isn't read as a fallback. Labels are only needed to
        // match a search.
        var request = Assert.Single(requests);
        Assert.NotNull(request.Snapshot);
        Assert.Null(request.Snapshot.ResourceLabels);
        Assert.Empty(ReadSnapshotContent(outputWriter));
    }

    [Fact]
    public async Task LogsCommand_WithSnapshotCapability_SelectsLinesItselfWhenTheSnapshotHasNoCount()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        var requests = new List<GetConsoleLogsRequest>();

        using var provider = CreateLogsTestServices(workspace, outputWriter, disableAnsi: true,
            logLines:
            [
                new ResourceLogLine { ResourceName = "redis", LineNumber = 1, Content = "2025-01-15T10:30:00Z first", IsError = false },
                new ResourceLogLine { ResourceName = "redis", LineNumber = 2, Content = "2025-01-15T10:30:01Z second", IsError = false },
                new ResourceLogLine { ResourceName = "redis", LineNumber = 3, Content = "2025-01-15T10:30:02Z third", IsError = false }
            ],
            configureConnection: connection =>
            {
                // The connection falls back to the line stream, which ignores Snapshot, when the batched RPC is missing.
                connection.SupportsV3 = false;
                connection.SupportsConsoleLogSnapshotsV1 = true;
                connection.GetConsoleLogsHandler = (request, cancellationToken) =>
                {
                    requests.Add(request);
                    return connection.GetResourceLogsAsync(request.ResourceName, request.Follow, cancellationToken);
                };
            });

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("logs redis --head 2 --format json");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Collection(requests,
            request => Assert.NotNull(request.Snapshot),
            request => Assert.Null(request.Snapshot));
        Assert.Equal(["first", "second"], ReadSnapshotContent(outputWriter));
    }

    [Theory]
    // The requests a released AppHost would truncate or filter: the selection needs the complete history.
    [InlineData("--tail 1", "command finished")]
    [InlineData("--tail 1 --search finished", "command finished")]
    [InlineData("--head 1", "container started")]
    public async Task LogsCommand_WithoutSnapshotCapability_SelectsFromTheCompleteHistory(string arguments, string expectedContent)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        var requests = new List<GetConsoleLogsRequest>();

        // ResourceLoggerService.GetAllAsync returns the lines logged in memory, such as a resource command's, before the
        // history it reads from DCP. So the newest line can be the first one read, and an AppHost that keeps the last line
        // read would drop it.
        ResourceLogLine[] logLines =
        [
            new ResourceLogLine { ResourceName = "redis", LineNumber = 1, Content = "2025-01-15T10:30:09Z command finished", IsError = false },
            new ResourceLogLine { ResourceName = "redis", LineNumber = 2, Content = "2025-01-15T10:30:00Z container started", IsError = false }
        ];

        using var provider = CreateLogsTestServices(workspace, outputWriter, disableAnsi: true, logLines: logLines,
            configureConnection: connection =>
            {
                connection.GetConsoleLogsHandler = (request, cancellationToken) =>
                {
                    requests.Add(request);

                    var lines = connection.GetResourceLogsAsync(request.ResourceName, request.Follow, cancellationToken);
                    return request.Tail is { } tail ? lines.TakeLast(tail) : lines;
                };
            });

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse($"logs redis {arguments} --format json");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        var request = Assert.Single(requests);
        Assert.Null(request.Search);
        Assert.Null(request.Tail);
        Assert.Null(request.Snapshot);
        Assert.Equal([expectedContent], ReadSnapshotContent(outputWriter));
    }

    [Fact]
    public async Task LogsCommand_TailWithSearch_WithoutSnapshotCapability_SelectsFromFullLog()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        var requests = new List<GetConsoleLogsRequest>();

        // The latest match is def456's stack frame, which has no timestamp and continues the 10:30:09 line. An AppHost
        // that filtered by Search would drop that line, and the frame would lose its place in the log.
        ResourceLogLine[] logLines =
        [
            new ResourceLogLine { ResourceName = "apiservice-def456", LineNumber = 1, Content = "2025-01-15T10:30:09.000Z def failing", IsError = true },
            new ResourceLogLine { ResourceName = "apiservice-def456", LineNumber = 2, Content = "   at def error frame", IsError = true },
            new ResourceLogLine { ResourceName = "apiservice-abc123", LineNumber = 1, Content = "2025-01-15T10:30:05.000Z abc error", IsError = true }
        ];

        using var provider = CreateLogsTestServices(workspace, outputWriter, disableAnsi: true, logLines: logLines,
            configureConnection: connection =>
            {
                connection.GetConsoleLogsHandler = (request, cancellationToken) =>
                {
                    requests.Add(request);

                    // Like an older AppHost, apply Search as one substring when it's sent.
                    var lines = connection.GetResourceLogsAsync(request.ResourceName, request.Follow, cancellationToken);
                    return request.Search is { } search
                        ? lines.Where(line => line.Content.Contains(search, StringComparison.OrdinalIgnoreCase))
                        : lines;
                };
            });

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("logs apiservice --tail 1 --search error --format json");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        var request = Assert.Single(requests);
        Assert.Null(request.Search);
        Assert.Null(request.Tail);

        var jsonOutput = outputWriter.Logs.FirstOrDefault(l => l.Contains("\"logs\"", StringComparison.Ordinal));
        Assert.NotNull(jsonOutput);
        var logsOutput = JsonSerializer.Deserialize(jsonOutput, LogsCommandJsonContext.Snapshot.LogsOutput);
        Assert.NotNull(logsOutput);
        Assert.Equal("   at def error frame", Assert.Single(logsOutput.Logs).Content);
    }

    [Theory]
    // A capable AppHost already left hidden resources out when it picked the bounded lines, so its decision stands even
    // when the CLI's own resource state says the resource is hidden by now.
    [InlineData(true, "redis ready")]
    // An older AppHost doesn't bound across resources, so the CLI drops the hidden resource's line and picks the latest
    // visible line itself.
    [InlineData(false, "api started")]
    public async Task LogsCommand_TailAcrossResources_UsesTheAppHostsVisibilityForBoundedSnapshots(bool supportsSnapshots, string expectedContent)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);

        ResourceLogLine[] fullLog =
        [
            new ResourceLogLine { ResourceName = "apiservice-abc123", LineNumber = 1, Content = "2025-01-15T10:30:01.000Z api started", IsError = false },
            new ResourceLogLine { ResourceName = "redis", LineNumber = 1, Content = "2025-01-15T10:30:02.000Z redis ready", IsError = false }
        ];

        using var provider = CreateLogsTestServices(workspace, outputWriter, disableAnsi: true, logLines: fullLog,
            configureConnection: connection =>
            {
                // redis became hidden after the AppHost picked its line as the latest visible one.
                connection.ResourceSnapshots =
                [
                    new ResourceSnapshot { Name = "redis", DisplayName = "redis", ResourceType = "Container", State = "Running", IsHidden = true },
                    .. connection.ResourceSnapshots.Where(snapshot => snapshot.Name != "redis")
                ];
                connection.SupportsV3 = true;
                connection.SupportsConsoleLogSnapshotsV1 = supportsSnapshots;
                connection.GetConsoleLogBatchesHandler = (request, cancellationToken) =>
                {
                    ResourceLogLine[] lines = supportsSnapshots ? [fullLog[1]] : fullLog;
                    return EnumerateLogBatchesAsync([new ResourceLogBatch { Lines = lines, TotalMatchCount = supportsSnapshots ? 2 : null }], cancellationToken);
                };
            });

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("logs --tail 1 --format json");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        var jsonOutput = outputWriter.Logs.FirstOrDefault(l => l.Contains("\"logs\"", StringComparison.Ordinal));
        Assert.NotNull(jsonOutput);
        var logsOutput = JsonSerializer.Deserialize(jsonOutput, LogsCommandJsonContext.Snapshot.LogsOutput);
        Assert.NotNull(logsOutput);
        Assert.Equal(expectedContent, Assert.Single(logsOutput.Logs).Content);
    }

    [Fact]
    public async Task LogsCommand_PrefersBatchedConsoleLogsWhenAvailable()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        var batchRequests = new List<GetConsoleLogsRequest>();
        var consoleRequests = new List<GetConsoleLogsRequest>();

        using var provider = CreateLogsTestServices(workspace, outputWriter, disableAnsi: true,
            configureConnection: connection =>
            {
                connection.SupportsV3 = true;
                connection.GetConsoleLogBatchesHandler = (request, cancellationToken) =>
                {
                    batchRequests.Add(request);
                    return EnumerateLogBatchesAsync(
                    [
                        new ResourceLogBatch
                        {
                            Lines =
                            [
                                new ResourceLogLine { ResourceName = "redis", LineNumber = 1, Content = "Ready to accept connections", IsError = false }
                            ]
                        }
                    ], cancellationToken);
                };
                connection.GetConsoleLogsHandler = (request, _) =>
                {
                    consoleRequests.Add(request);
                    throw new InvalidOperationException("The line-based console logs RPC should not be used when batched logs are available.");
                };
            });

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("logs redis --search Ready --tail 2 --format json");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Empty(consoleRequests);

        var request = Assert.Single(batchRequests);
        Assert.Equal("redis", request.ResourceName);
        Assert.False(request.Follow);
        Assert.Null(request.Snapshot);
        Assert.True(request.IncludeHidden);
    }

    [Fact]
    public async Task LogsCommand_WithOldAppHost_FallsBackToClientSideSearchAndTail()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);

        using var provider = CreateLogsTestServices(workspace, outputWriter, disableAnsi: true,
            logLines:
            [
                new ResourceLogLine { ResourceName = "redis", LineNumber = 1, Content = "2025-01-15T10:30:00Z Ready to accept connections", IsError = false },
                new ResourceLogLine { ResourceName = "redis", LineNumber = 2, Content = "2025-01-15T10:30:01Z First timeout error", IsError = true },
                new ResourceLogLine { ResourceName = "redis", LineNumber = 3, Content = "2025-01-15T10:30:02Z Client connected from 127.0.0.1", IsError = false },
                new ResourceLogLine { ResourceName = "redis", LineNumber = 4, Content = "2025-01-15T10:30:03Z Second timeout error", IsError = true }
            ],
            configureConnection: connection =>
            {
                connection.SupportsV2 = false;
                connection.GetConsoleLogsHandler = static (_, _) => throw new InvalidOperationException("Old AppHosts should use the legacy console log RPC.");
            });

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("logs redis --search timeout --tail 1 --format json");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        var jsonOutput = outputWriter.Logs.FirstOrDefault(l => l.Contains("\"logs\"", StringComparison.Ordinal));
        Assert.NotNull(jsonOutput);

        var logsOutput = JsonSerializer.Deserialize(jsonOutput, LogsCommandJsonContext.Snapshot.LogsOutput);
        Assert.NotNull(logsOutput);
        var log = Assert.Single(logsOutput.Logs);
        Assert.Equal("Second timeout error", log.Content);
    }

    [Fact]
    public async Task LogsCommand_Head_ReturnsFirstLinesOrderedAcrossReplicas()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        var requests = new List<GetConsoleLogsRequest>();

        // Two replicas log alternately, one line per second: abc123 on even seconds and def456 on odd seconds. Each
        // replica's history arrives in one block, so arrival order isn't log order.
        var logLines = new List<ResourceLogLine>();
        foreach (var (replica, firstSecond) in new[] { ("apiservice-def456", 1), ("apiservice-abc123", 0) })
        {
            for (var second = firstSecond; second < 30; second += 2)
            {
                logLines.Add(new ResourceLogLine
                {
                    ResourceName = replica,
                    LineNumber = second / 2 + 1,
                    Content = $"2025-01-15T10:30:{second:00}Z line {second}",
                    IsError = false
                });
            }
        }

        using var provider = CreateLogsTestServices(workspace, outputWriter, disableAnsi: true, logLines: logLines,
            configureConnection: connection =>
            {
                // An AppHost without console-log-snapshots.v1 returns the whole history, so the CLI has to pick the first
                // lines itself.
                connection.GetConsoleLogsHandler = (request, cancellationToken) =>
                {
                    requests.Add(request);
                    return connection.GetResourceLogsAsync(request.ResourceName, request.Follow, cancellationToken);
                };
            });

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("logs apiservice --head 20 --format json");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        var request = Assert.Single(requests);
        Assert.Equal("apiservice", request.ResourceName);
        Assert.Null(request.Snapshot);
        Assert.Null(request.Tail);

        var jsonOutput = outputWriter.Logs.FirstOrDefault(l => l.Contains("\"logs\"", StringComparison.Ordinal));
        Assert.NotNull(jsonOutput);
        var logsOutput = JsonSerializer.Deserialize(jsonOutput, LogsCommandJsonContext.Snapshot.LogsOutput);
        Assert.NotNull(logsOutput);
        Assert.Equal(
            Enumerable.Range(0, 20).Select(second => $"line {second}"),
            logsOutput.Logs.Select(log => log.Content));
    }

    [Fact]
    public async Task LogsCommand_HeadWithSearch_WithoutSnapshotCapability_MatchesEveryWord()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        var requests = new List<GetConsoleLogsRequest>();

        using var provider = CreateLogsTestServices(workspace, outputWriter, disableAnsi: true,
            configureConnection: connection =>
            {
                connection.SupportsV3 = true;
                connection.GetConsoleLogBatchesHandler = (request, cancellationToken) =>
                {
                    requests.Add(request);

                    ResourceLogLine[] lines =
                    [
                        new ResourceLogLine { ResourceName = "redis", LineNumber = 1, Content = "2025-01-15T10:30:00Z starting", IsError = false },
                        new ResourceLogLine { ResourceName = "redis", LineNumber = 2, Content = "2025-01-15T10:30:01Z failed to bind port", IsError = true }
                    ];

                    // An AppHost without console-log-snapshots.v1 matches Search as one substring, which drops the line
                    // that contains both words.
                    if (request.Search is { } search)
                    {
                        lines = [.. lines.Where(line => line.Content.Contains(search, StringComparison.OrdinalIgnoreCase))];
                    }

                    return EnumerateLogBatchesAsync([new ResourceLogBatch { Lines = lines }], cancellationToken);
                };
            });

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("logs redis --head 20 --search \"failed port\" --format json");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Null(Assert.Single(requests).Search);

        var jsonOutput = outputWriter.Logs.FirstOrDefault(l => l.Contains("\"logs\"", StringComparison.Ordinal));
        Assert.NotNull(jsonOutput);
        var logsOutput = JsonSerializer.Deserialize(jsonOutput, LogsCommandJsonContext.Snapshot.LogsOutput);
        Assert.NotNull(logsOutput);
        Assert.Equal("failed to bind port", Assert.Single(logsOutput.Logs).Content);
    }

    [Theory]
    // Both replicas log their first line in the same millisecond, and abc123 follows it with an untimestamped
    // continuation line. Ties break by replica name, and the continuation line stays with its replica, as on an AppHost
    // with console-log-snapshots.v1.
    [InlineData("--head 3", new[] { "abc first", "  at abc stack", "def first" })]
    [InlineData("--tail 2", new[] { "def first", "def second" })]
    public async Task LogsCommand_BoundedWithoutSnapshotCapability_OrdersTiedReplicasLikeTheAppHost(string arguments, string[] expectedContent)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);

        // def456's history arrives first, so arrival order puts it ahead of abc123 for the tied millisecond.
        ResourceLogLine[] logLines =
        [
            new ResourceLogLine { ResourceName = "apiservice-def456", LineNumber = 1, Content = "2025-01-15T10:30:00.000Z def first", IsError = false },
            new ResourceLogLine { ResourceName = "apiservice-def456", LineNumber = 2, Content = "2025-01-15T10:30:01.000Z def second", IsError = false },
            new ResourceLogLine { ResourceName = "apiservice-abc123", LineNumber = 1, Content = "2025-01-15T10:30:00.000Z abc first", IsError = false },
            new ResourceLogLine { ResourceName = "apiservice-abc123", LineNumber = 2, Content = "  at abc stack", IsError = false }
        ];

        using var provider = CreateLogsTestServices(workspace, outputWriter, disableAnsi: true, logLines: logLines,
            configureConnection: connection =>
            {
                // An AppHost without console-log-snapshots.v1 returns the whole history.
                connection.GetConsoleLogsHandler = (request, cancellationToken) => connection.GetResourceLogsAsync(request.ResourceName, request.Follow, cancellationToken);
            });

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse($"logs apiservice {arguments} --format json");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        var jsonOutput = outputWriter.Logs.FirstOrDefault(l => l.Contains("\"logs\"", StringComparison.Ordinal));
        Assert.NotNull(jsonOutput);
        var logsOutput = JsonSerializer.Deserialize(jsonOutput, LogsCommandJsonContext.Snapshot.LogsOutput);
        Assert.NotNull(logsOutput);
        Assert.Equal(expectedContent, logsOutput.Logs.Select(log => log.Content));
    }

    [Theory]
    [InlineData("--head 1", new[] { "job scheduled" })]
    [InlineData("--head 2", new[] { "job scheduled", "abc first" })]
    [InlineData("--tail 2", new[] { "abc first", "def last" })]
    [InlineData("--tail 1 --search first", new[] { "abc first" })]
    public async Task LogsCommand_WithOrderedStream_KeepsStreamOrder(string arguments, string[] expectedContent)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);

        // The native AppHost server sends every replica's lines in the order they were logged, with only the text the
        // application wrote. The first line starts with a timestamp of the application's own, which must not move it after
        // the plain lines that follow it.
        ResourceLogLine[] logLines =
        [
            new ResourceLogLine { ResourceName = "apiservice-def456", LineNumber = 1, Content = "2030-01-01T00:00:00Z job scheduled", IsError = false },
            new ResourceLogLine { ResourceName = "apiservice-abc123", LineNumber = 1, Content = "abc first", IsError = false },
            new ResourceLogLine { ResourceName = "apiservice-def456", LineNumber = 2, Content = "def last", IsError = false }
        ];

        using var provider = CreateLogsTestServices(workspace, outputWriter, disableAnsi: true, logLines: logLines,
            configureConnection: connection => connection.SendsConsoleLogsInOrder = true);

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse($"logs apiservice {arguments} --format json");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Equal(expectedContent, ReadSnapshotContent(outputWriter));
    }

    [Theory]
    [InlineData("--head 1", "2026-02-30T00:00:00Z invalid date received")]
    [InlineData("--tail 1", "ready")]
    public async Task LogsCommand_WithOrderedStream_TreatsMalformedTimestampsAsText(string arguments, string expectedContent)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        ResourceLogLine[] logLines =
        [
            new ResourceLogLine { ResourceName = "apiservice-abc123", LineNumber = 1, Content = "2026-02-30T00:00:00Z invalid date received", IsError = false },
            new ResourceLogLine { ResourceName = "apiservice-abc123", LineNumber = 2, Content = "ready", IsError = false }
        ];

        using var provider = CreateLogsTestServices(workspace, outputWriter, disableAnsi: true, logLines: logLines,
            configureConnection: connection => connection.SendsConsoleLogsInOrder = true);
        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse($"logs apiservice {arguments} --format json");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Equal(expectedContent, Assert.Single(ReadSnapshotContent(outputWriter)));
    }

    [Theory]
    [InlineData("logs apiservice --head 0", nameof(LogsCommandStrings.HeadMustBePositive))]
    [InlineData("logs apiservice --head 5 --tail 5", nameof(LogsCommandStrings.HeadAndTailCannotBeCombined))]
    [InlineData("logs apiservice --head 5 --follow", nameof(LogsCommandStrings.HeadCannotBeCombinedWithFollow))]
    public async Task LogsCommand_WithInvalidHead_ReturnsError(string commandLine, string expectedMessageName)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        using var errorWriter = new StringWriter();
        var logRequests = 0;
        using var provider = CreateLogsTestServices(workspace, outputWriter, disableAnsi: true,
            configureConnection: connection =>
            {
                connection.GetResourceLogsHandler = (resourceName, follow, cancellationToken) =>
                {
                    Interlocked.Increment(ref logRequests);
                    return EmptyLogsAsync(cancellationToken);
                };
            },
            errorTextWriter: errorWriter);

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse(commandLine);

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.InvalidCommand, exitCode);
        Assert.Contains(LogsCommandStrings.ResourceManager.GetString(expectedMessageName, CultureInfo.CurrentUICulture)!, errorWriter.ToString(), StringComparison.Ordinal);
        Assert.Equal(0, logRequests);
    }

    [Fact]
    public async Task LogsCommand_AllResourcesSnapshot_UsesLegacyLogsRpc()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        var legacyRequests = new List<(string? ResourceName, bool Follow)>();
        var consoleRequests = new List<GetConsoleLogsRequest>();
        var logLines = new[]
        {
            new ResourceLogLine { ResourceName = "redis", LineNumber = 1, Content = "2025-01-15T10:30:00Z Ready to accept connections", IsError = false },
            new ResourceLogLine { ResourceName = "apiservice-abc123", LineNumber = 1, Content = "2025-01-15T10:30:01Z First timeout error", IsError = true },
            new ResourceLogLine { ResourceName = "apiservice-def456", LineNumber = 1, Content = "2025-01-15T10:30:02Z Second timeout error", IsError = true }
        };

        using var provider = CreateLogsTestServices(workspace, outputWriter, disableAnsi: true,
            configureConnection: connection =>
            {
                connection.GetConsoleLogsHandler = (request, _) =>
                {
                    consoleRequests.Add(request);
                    throw new InvalidOperationException("All-resource logs should use the legacy logs RPC.");
                };
                connection.GetResourceLogsHandler = (resourceName, follow, cancellationToken) =>
                {
                    legacyRequests.Add((resourceName, follow));
                    return EnumerateLogLinesAsync(logLines, cancellationToken);
                };
            });

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("logs --search timeout --tail 1 --format json");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Empty(consoleRequests);

        var legacyRequest = Assert.Single(legacyRequests);
        Assert.Null(legacyRequest.ResourceName);
        Assert.False(legacyRequest.Follow);

        var jsonOutput = outputWriter.Logs.FirstOrDefault(l => l.Contains("\"logs\"", StringComparison.Ordinal));
        Assert.NotNull(jsonOutput);

        var logsOutput = JsonSerializer.Deserialize(jsonOutput, LogsCommandJsonContext.Snapshot.LogsOutput);
        Assert.NotNull(logsOutput);
        var log = Assert.Single(logsOutput.Logs);
        Assert.Equal("Second timeout error", log.Content);
    }

    [Fact]
    public async Task LogsCommand_AllResourcesFollow_UsesLegacyLogsRpc()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);
        var legacyRequests = new List<(string? ResourceName, bool Follow)>();
        var consoleRequests = new List<GetConsoleLogsRequest>();
        var logLines = new[]
        {
            new ResourceLogLine { ResourceName = "redis", LineNumber = 1, Content = "Ready to accept connections", IsError = false },
            new ResourceLogLine { ResourceName = "apiservice-abc123", LineNumber = 1, Content = "Connection timeout error", IsError = true }
        };

        using var provider = CreateLogsTestServices(workspace, outputWriter, disableAnsi: true,
            configureConnection: connection =>
            {
                connection.GetConsoleLogsHandler = (request, _) =>
                {
                    consoleRequests.Add(request);
                    throw new InvalidOperationException("All-resource logs should use the legacy logs RPC.");
                };
                connection.GetResourceLogsHandler = (resourceName, follow, cancellationToken) =>
                {
                    legacyRequests.Add((resourceName, follow));
                    return EnumerateLogLinesAsync(logLines, cancellationToken);
                };
            });

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("logs --follow --search timeout");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Empty(consoleRequests);

        var legacyRequest = Assert.Single(legacyRequests);
        Assert.Null(legacyRequest.ResourceName);
        Assert.True(legacyRequest.Follow);
        Assert.DoesNotContain(outputWriter.Logs, l => l.Contains("Ready to accept connections", StringComparison.Ordinal));
        Assert.Contains(outputWriter.Logs, l => l.Contains("Connection timeout error", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LogsCommand_FollowWithTailAndSearch_FiltersTailOutput()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var outputWriter = new TestOutputTextWriter(outputHelper);

        using var provider = CreateLogsTestServices(workspace, outputWriter, disableAnsi: true,
            configureConnection: connection =>
            {
                connection.AppHostInfo = CreateAppHostInfo(workspace, Environment.ProcessId);
                connection.GetResourceLogsHandler = (resourceName, follow, cancellationToken) =>
                    FollowTailSearchLogsAsync(follow, cancellationToken);
            });

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("logs redis --follow --tail 10 --search timeout");

        var exitCode = await result.InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.Success, exitCode);

        // The tail output should only contain lines matching the search
        Assert.DoesNotContain(outputWriter.Logs, l => l.Contains("Ready to accept connections", StringComparison.Ordinal));
        Assert.Contains(outputWriter.Logs, l => l.Contains("Connection timeout error", StringComparison.Ordinal));
        Assert.DoesNotContain(outputWriter.Logs, l => l.Contains("Client connected", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LogsCommand_FollowWithSearch_FiltersExistingAndStreamedLogs()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        var allowFollowLogsTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowExitTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var logLines = Channel.CreateUnbounded<string>();
        var outputWriter = new TestOutputTextWriter(outputHelper, line =>
        {
            if (line.StartsWith("[", StringComparison.Ordinal))
            {
                logLines.Writer.TryWrite(line);
            }
        });

        using var provider = CreateLogsTestServices(workspace, outputWriter, disableAnsi: true,
            configureConnection: connection =>
            {
                connection.AppHostInfo = CreateAppHostInfo(workspace, Environment.ProcessId);
                connection.GetResourceLogsHandler = (resourceName, follow, cancellationToken) =>
                {
                    if (!follow)
                    {
                        return InitialLogsForFollowSearchAsync(cancellationToken);
                    }

                    return StreamedLogsForFollowSearchAsync(allowFollowLogsTcs.Task, allowExitTcs.Task, cancellationToken);
                };
            });

        var command = provider.GetRequiredService<RootCommand>();
        var result = command.Parse("logs redis --follow --tail 10 --search timeout");

        var commandTask = result.InvokeAsync();

        // Read initial tail log from channel and assert
        var initialLog = await logLines.Reader.ReadAsync().AsTask().DefaultTimeout();
        Assert.Equal("[redis] Connection timeout error", initialLog);

        // Allow follow logs to flow
        allowFollowLogsTcs.SetResult();

        // Read streamed follow log from channel and assert
        var followLog = await logLines.Reader.ReadAsync().AsTask().DefaultTimeout();
        Assert.Equal("[redis] Another timeout occurred", followLog);

        // Allow the stream to exit
        allowExitTcs.SetResult();

        var exitCode = await commandTask.DefaultTimeout();
        Assert.Equal(CliExitCodes.Success, exitCode);

        logLines.Writer.Complete();

        // Verify no additional log lines were written
        await logLines.Reader.Completion.DefaultTimeout();
        Assert.False(logLines.Reader.TryRead(out _));
    }

    private static async IAsyncEnumerable<ResourceLogLine> InitialLogsForFollowSearchAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        yield return new ResourceLogLine { ResourceName = "redis", LineNumber = 1, Content = "Ready to accept connections", IsError = false };
        yield return new ResourceLogLine { ResourceName = "redis", LineNumber = 2, Content = "Connection timeout error", IsError = true };
        yield return new ResourceLogLine { ResourceName = "redis", LineNumber = 3, Content = "Client connected from 127.0.0.1", IsError = false };
        await Task.CompletedTask;
        cancellationToken.ThrowIfCancellationRequested();
    }

    private static async IAsyncEnumerable<ResourceLogLine> StreamedLogsForFollowSearchAsync(
        Task allowLogs,
        Task allowExit,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        // Wait until the test allows follow logs to flow
        await allowLogs.WaitAsync(cancellationToken);

        yield return new ResourceLogLine { ResourceName = "redis", LineNumber = 4, Content = "Processing request", IsError = false };
        yield return new ResourceLogLine { ResourceName = "redis", LineNumber = 5, Content = "Another timeout occurred", IsError = true };

        // Wait until the test allows the stream to terminate
        await allowExit.WaitAsync(cancellationToken);
        throw new ObjectDisposedException("StreamJsonRpc.JsonRpc");
    }

    private static async IAsyncEnumerable<ResourceLogLine> FollowTailSearchLogsAsync(
        bool follow,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (!follow)
        {
            // Non-follow: return the initial set of logs (used for --tail)
            yield return new ResourceLogLine { ResourceName = "redis", LineNumber = 1, Content = "Ready to accept connections", IsError = false };
            yield return new ResourceLogLine { ResourceName = "redis", LineNumber = 2, Content = "Connection timeout error", IsError = true };
            yield return new ResourceLogLine { ResourceName = "redis", LineNumber = 3, Content = "Client connected from 127.0.0.1", IsError = false };
            yield break;
        }

        // Follow: simulate the stream ending via disposal (no new logs)
        await Task.Yield();
        cancellationToken.ThrowIfCancellationRequested();
        throw new ObjectDisposedException("StreamJsonRpc.JsonRpc");
    }

    private static string[] ReadSnapshotContent(TestOutputTextWriter outputWriter)
    {
        var json = Assert.Single(outputWriter.Logs, line => line.Contains("\"logs\"", StringComparison.Ordinal));
        var logsOutput = JsonSerializer.Deserialize(json, LogsCommandJsonContext.Snapshot.LogsOutput);
        Assert.NotNull(logsOutput);
        return [.. logsOutput.Logs.Select(log => log.Content)];
    }

    private ServiceProvider CreateLogsTestServices(
        TemporaryWorkspace workspace,
        TestOutputTextWriter outputWriter,
        Action<Dictionary<string, string?>>? configureOptions = null,
        bool disableAnsi = false,
        IEnumerable<ResourceLogLine>? logLines = null,
        Action<TestAppHostAuxiliaryBackchannel>? configureConnection = null,
        StringWriter? errorTextWriter = null)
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
            ResourceSnapshots =
            [
                // Unique resource - DisplayName is unique across all resources
                new ResourceSnapshot
                {
                    Name = "redis",
                    DisplayName = "redis",
                    ResourceType = "Container",
                    State = "Running"
                },
                // Replicas - two resources share the same DisplayName
                new ResourceSnapshot
                {
                    Name = "apiservice-abc123",
                    DisplayName = "apiservice",
                    ResourceType = "Project",
                    State = "Running"
                },
                new ResourceSnapshot
                {
                    Name = "apiservice-def456",
                    DisplayName = "apiservice",
                    ResourceType = "Project",
                    State = "Running"
                }
            ],
            LogLines = logLines is not null ? [.. logLines] :
            [
                // Log lines are intentionally out of timestamp order to verify sorting
                new ResourceLogLine
                {
                    ResourceName = "apiservice-def456",
                    LineNumber = 1,
                    Content = "2025-01-15T10:30:02Z Hello from replica 2",
                    IsError = false
                },
                new ResourceLogLine
                {
                    ResourceName = "redis",
                    LineNumber = 1,
                    Content = "2025-01-15T10:30:00Z Ready to accept connections",
                    IsError = false
                },
                new ResourceLogLine
                {
                    ResourceName = "apiservice-abc123",
                    LineNumber = 1,
                    Content = "2025-01-15T10:30:01Z Hello from replica 1",
                    IsError = false
                }
            ]
        };
        configureConnection?.Invoke(connection);
        monitor.AddConnection("socket.hash1", connection);

        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.AuxiliaryBackchannelMonitorFactory = _ => monitor;
            options.OutputTextWriter = outputWriter;
            options.ErrorTextWriter = errorTextWriter;
            options.DisableAnsi = disableAnsi;

            if (configureOptions is not null)
            {
                options.ConfigurationCallback += configureOptions;
            }
        });

        return services.BuildServiceProvider();
    }

    private static AppHostInformation CreateAppHostInfo(TemporaryWorkspace workspace, int processId)
    {
        return new AppHostInformation
        {
            AppHostPath = Path.Combine(workspace.WorkspaceRoot.FullName, "TestAppHost", "TestAppHost.csproj"),
            ProcessId = processId
        };
    }

    private static async IAsyncEnumerable<ResourceSnapshot> WatchWithLateHidden([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        yield return new ResourceSnapshot
        {
            Name = "late-hidden",
            DisplayName = "late-hidden",
            ResourceType = "Executable",
            State = "Hidden"
        };

        // Keep the enumerable alive until cancelled so the watcher stays running.
        var tcs = new TaskCompletionSource();
        await using (cancellationToken.Register(() => tcs.TrySetResult()))
        {
            await tcs.Task.ConfigureAwait(false);
        }
    }

    private static async IAsyncEnumerable<ResourceLogLine> EnumerateLogLinesAsync(
        IEnumerable<ResourceLogLine> logLines,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        foreach (var logLine in logLines)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return logLine;
        }

        await Task.CompletedTask;
    }

    private static async IAsyncEnumerable<ResourceLogLine> EmptyLogsAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await Task.CompletedTask;
        cancellationToken.ThrowIfCancellationRequested();
        yield break;
    }

    private static async IAsyncEnumerable<ResourceLogBatch> EnumerateLogBatchesAsync(
        IEnumerable<ResourceLogBatch> logBatches,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        foreach (var logBatch in logBatches)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return logBatch;
        }

        await Task.CompletedTask;
    }

    private static async IAsyncEnumerable<ResourceLogLine> ThrowObjectDisposedAfterLogAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        yield return new ResourceLogLine
        {
            ResourceName = "redis",
            LineNumber = 1,
            Content = "2025-01-15T10:30:00Z Ready to accept connections",
            IsError = false
        };

        await Task.Yield();
        cancellationToken.ThrowIfCancellationRequested();

        throw new ObjectDisposedException("StreamJsonRpc.JsonRpc");
    }

    private static async IAsyncEnumerable<ResourceLogLine> ThrowObjectDisposedAfterCancellationAsync(CancellationTokenSource cts)
    {
        yield return new ResourceLogLine
        {
            ResourceName = "redis",
            LineNumber = 1,
            Content = "2025-01-15T10:30:00Z Ready to accept connections",
            IsError = false
        };

        await cts.CancelAsync();
        throw new ObjectDisposedException("StreamJsonRpc.JsonRpc");
    }
}
