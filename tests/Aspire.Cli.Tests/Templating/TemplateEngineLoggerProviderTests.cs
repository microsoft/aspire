// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Cli.Templating;
using Microsoft.Extensions.Logging;

namespace Aspire.Cli.Tests.Templating;

public class TemplateEngineLoggerProviderTests
{
    [Fact]
    public void CapturesOnlyTemplateConfigLoadErrors()
    {
        using var provider = new TemplateEngineLoggerProvider();
        var parserLogger = provider.CreateLogger(TemplateEngineLoggerProvider.RunnableProjectGeneratorCategory);
        parserLogger.LogDebug("Resolved bind value {Value}", "synthetic-secret");
        parserLogger.LogError("Failed to load {Path}: {Diagnostic}", "template.json", "Invalid JSON at line 2.");

        var bindingLogger = provider.CreateLogger("Microsoft.TemplateEngine.Orchestrator.RunnableProjects.BindSymbolEvaluator");
        bindingLogger.LogDebug("Resolved bind value {Value}", "synthetic-secret");
        bindingLogger.LogError("Resolved bind value {Value}", "synthetic-secret");

        Assert.Equal(["Failed to load template.json: Invalid JSON at line 2."], provider.Errors);
    }

    [Fact]
    public void RemoveStackTracesKeepsOnlyDiagnosticLines()
    {
        var diagnostic = string.Join(Environment.NewLine,
            "Failed to load template.json. Details: System.Text.Json.JsonReaderException: Invalid JSON. LineNumber: 0 | BytePositionInLine: 2.",
            "   at System.Text.Json.ThrowHelper.ThrowJsonReaderException(Utf8JsonReader& json)",
            "--- End of inner exception stack trace ---",
            "   at Microsoft.TemplateEngine.Load()",
            "Invalid JSON.");

        Assert.Equal(
            "Failed to load template.json. Details: System.Text.Json.JsonReaderException: Invalid JSON. LineNumber: 0 | BytePositionInLine: 2." + Environment.NewLine + "Invalid JSON.",
            TemplateEngineLoggerProvider.RemoveStackTraces(diagnostic));
    }
}
