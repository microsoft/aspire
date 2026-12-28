// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Cli.Diagnostics;
using Aspire.Cli.Interaction;

namespace Aspire.Cli.Tests.TestServices;

internal sealed class TestStartupErrorWriter : IStartupErrorWriter
{
    public List<string> Lines { get; } = [];
    public List<string> MarkupLines { get; } = [];

    public bool HasOutput => Lines.Count > 0 || MarkupLines.Count > 0;

    public void WriteLine(string message, KnownEmoji? emoji = null) => Lines.Add(message);

    public void WriteMarkup(string markup, KnownEmoji? emoji = null) => MarkupLines.Add(markup);

    public bool IsDisposed { get; private set; }

    public void Dispose()
    {
        // Don't write the log file path to output in tests.
        IsDisposed = true;
    }
}
