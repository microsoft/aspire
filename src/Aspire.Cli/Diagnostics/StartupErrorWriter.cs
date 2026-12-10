// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using Aspire.Cli.Interaction;
using Aspire.Cli.Resources;
using Aspire.Cli.Utils;
using Spectre.Console;

namespace Aspire.Cli.Diagnostics;

/// <summary>
/// Writes startup error messages to the console before DI services are available.
/// On disposal, displays the log file path so the user can investigate.
/// </summary>
internal interface IStartupErrorWriter : IDisposable
{
    /// <summary>
    /// Writes a plain text line to stderr, optionally prefixed with an emoji.
    /// </summary>
    void WriteLine(string message, KnownEmoji? emoji = null);

    /// <summary>
    /// Writes a Spectre Console markup string to stderr, optionally prefixed with an emoji.
    /// </summary>
    void WriteMarkup(string markup, KnownEmoji? emoji = null);

    /// <summary>
    /// Gets a value indicating whether any message has been written.
    /// </summary>
    bool HasOutput { get; }
}

/// <summary>
/// Default implementation that writes to an <see cref="IAnsiConsole"/> targeting stderr.
/// </summary>
internal sealed class StartupErrorWriter : IStartupErrorWriter
{
    private readonly IAnsiConsole _errorConsole;
    private readonly Func<string> _getLogFilePath;
    private bool _hasOutput;

    public bool HasOutput => _hasOutput;

    public StartupErrorWriter(Func<string> getLogFilePath)
    {
        _getLogFilePath = getLogFilePath;
        _errorConsole = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Out = new AnsiConsoleOutput(Console.Error)
        });
    }

    public void WriteLine(string message, KnownEmoji? emoji = null)
    {
        WriteMarkup($"[red bold]{message.EscapeMarkup()}[/]", emoji ?? KnownEmojis.CrossMark);
    }

    public void WriteMarkup(string markup, KnownEmoji? emoji = null)
    {
        _hasOutput = true;
        var prefix = emoji is not null ? ConsoleHelpers.FormatEmojiPrefix(emoji.Value, _errorConsole) : string.Empty;
        _errorConsole.MarkupLine(prefix + markup);
    }

    public void Dispose()
    {
        if (!_hasOutput)
        {
            return;
        }

        var logFilePath = _getLogFilePath();
        if (!File.Exists(logFilePath))
        {
            return;
        }

        var prefix = ConsoleHelpers.FormatEmojiPrefix(KnownEmojis.PageFacingUp, _errorConsole);
        var supportsLinks = _errorConsole.Profile.Capabilities.Links;
        var message = string.Format(
            CultureInfo.CurrentCulture,
            InteractionServiceStrings.SeeLogsAt,
            MarkupHelpers.SafeFileLink(supportsLinks, logFilePath));
        _errorConsole.MarkupLine(prefix + message);
    }
}
