// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Cli.Commands;

/// <summary>
/// How <c>aspire otel traces</c> presents each trace. It is independent of <see cref="OutputFormat"/>:
/// both views can be printed as text or JSON.
/// </summary>
internal enum TracesView
{
    /// <summary>
    /// The full trace: every span as JSON, a row per trace in the list table, or the span tree for one trace (default).
    /// </summary>
    Full,

    /// <summary>
    /// One compact summary per trace with its root span, slowest span and first failed span.
    /// The same summary the MCP <c>list_traces</c> tool returns.
    /// </summary>
    Summary
}
