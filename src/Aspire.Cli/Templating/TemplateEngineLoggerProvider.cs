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
