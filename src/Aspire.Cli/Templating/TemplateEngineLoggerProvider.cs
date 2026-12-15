// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Aspire.Cli.Templating;

internal sealed class TemplateEngineLoggerProvider : ILoggerProvider
{
    // This category reports the template config path and parser exception. Other engine categories can log
    // resolved environment-bound values, so their messages must not enter the CLI logs.
    internal const string RunnableProjectGeneratorCategory = "Microsoft.TemplateEngine.Orchestrator.RunnableProjects.RunnableProjectGenerator";

    private readonly ConcurrentQueue<string> _errors = new();

    public string[] Errors => _errors.ToArray();

    // The engine formats the parser exception with its stack trace, for example:
    //   Failed to load template from C:\t\.template.config/template.json. Details: System.Text.Json.JsonReaderException: '{' is invalid ... LineNumber: 0 | BytePositionInLine: 2.
    //      at System.Text.Json.ThrowHelper.ThrowJsonReaderException(...)
    //   --- End of inner exception stack trace ---
    // The full text goes to the CLI log; console errors keep only the non-frame lines.
    public static string RemoveStackTraces(string diagnostic) => string.Join(Environment.NewLine,
        diagnostic.Split(["\r\n", "\n"], StringSplitOptions.None).Where(static line =>
        {
            var trimmed = line.TrimStart();
            return !trimmed.StartsWith("at ", StringComparison.Ordinal) &&
                !trimmed.StartsWith("--- ", StringComparison.Ordinal) &&
                trimmed.Length > 0;
        }));

    public ILogger CreateLogger(string categoryName) => new TemplateEngineLogger(this, categoryName);

    public void Dispose()
    {
    }

    private void AddError(string message) => _errors.Enqueue(message);

    private sealed class TemplateEngineLogger(TemplateEngineLoggerProvider provider, string categoryName) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) =>
            categoryName == RunnableProjectGeneratorCategory && logLevel >= LogLevel.Error;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
            {
                var message = formatter(state, exception);
                provider.AddError(exception is null ? message : $"{message}{Environment.NewLine}{exception.Message}");
            }
        }
    }
}
