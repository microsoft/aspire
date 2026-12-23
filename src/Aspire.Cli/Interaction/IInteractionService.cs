// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Cli.Backchannel;
using Aspire.Cli.Utils;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace Aspire.Cli.Interaction;

/// <summary>Updates the status text, optionally interpreting it as Spectre.Console markup.</summary>
internal delegate void UpdateStatus(string text, bool allowMarkup = false);

internal interface IInteractionService
{
    /// <summary>
    /// Shows a status indicator with a spinner while the action runs.
    /// </summary>
    /// <param name="statusText">The status text.</param>
    /// <param name="action">The work to run while the status is shown.</param>
    /// <param name="emoji">An optional emoji shown before the status text.</param>
    /// <param name="allowMarkup">Whether <paramref name="statusText"/> contains Spectre.Console markup.</param>
    /// <param name="showElapsedTime">
    /// Whether to append how long the status has been shown once it passes a few seconds. Opt in for
    /// steps that can be slow, such as AppHost startup, so a long wait doesn't look like a hang.
    /// </param>
    Task<T> ShowStatusAsync<T>(string statusText, Func<Task<T>> action, KnownEmoji? emoji = null, bool allowMarkup = false, bool showElapsedTime = false);
    void ShowStatus(string statusText, Action action, KnownEmoji? emoji = null, bool allowMarkup = false);

    /// <summary>
    /// Shows a status indicator with a spinner and text that can be updated by the action while it runs.
    /// The callback receives an updater and whether the destination can display a styled status.
    /// </summary>
    /// <remarks>
    /// Use this instead of <see cref="ShowStatusAsync{T}(string, Func{Task{T}}, KnownEmoji?, bool, bool)"/> when the
    /// status message must change while the action is running (for example, to report incremental progress).
    /// When <paramref name="showElapsedTime"/> is true, the elapsed time restarts each time the text changes.
    /// </remarks>
    Task<T> ShowDynamicStatusAsync<T>(string initialStatusText, Func<UpdateStatus, bool, Task<T>> action, KnownEmoji? emoji = null, bool showElapsedTime = false);
    Task<string> PromptForStringAsync(string promptText, Func<string, ValidationResult>? validator = null, bool isSecret = false, bool required = false, PromptBinding<string?>? binding = null, bool logResponse = true, CancellationToken cancellationToken = default);
    Task<string> PromptForFilePathAsync(string promptText, Func<string, ValidationResult>? validator = null, bool directory = false, bool required = false, PromptBinding<string?>? binding = null, bool retryOnValidationFailure = false, CancellationToken cancellationToken = default);
    public Task<bool> PromptConfirmAsync(string promptText, PromptBinding<bool>? binding = null, CancellationToken cancellationToken = default);
    Task<T> PromptForSelectionAsync<T>(string promptText, IEnumerable<T> choices, Func<T, string> choiceFormatter, PromptBinding<string?>? binding = null, bool echoSelected = true, CancellationToken cancellationToken = default) where T : notnull;
    // Groups are presentation only: renderers without grouping support use the same real
    // choices and globally unique flat labels. Group-capable renderers can use a shorter
    // label because the heading already conveys context such as a template's source.
    Task<T> PromptForSelectionAsync<T>(string promptText, IEnumerable<T> choices, Func<T, string> choiceFormatter, Func<T, SelectionChoiceGroup?> choiceGroup, Func<T, string> groupedChoiceFormatter, PromptBinding<string?>? binding = null, bool echoSelected = true, CancellationToken cancellationToken = default) where T : notnull
        => PromptForSelectionAsync(promptText, choices, choiceFormatter, binding, echoSelected, cancellationToken);
    Task<IReadOnlyList<T>> PromptForSelectionsAsync<T>(string promptText, IEnumerable<T> choices, Func<T, string> choiceFormatter, IEnumerable<T>? preSelected = null, bool optional = false, PromptBinding<string?>? binding = null, bool echoSelected = true, IEnumerable<T>? bindingChoices = null, CancellationToken cancellationToken = default) where T : notnull;
    int DisplayIncompatibleVersionError(AppHostIncompatibleException ex, string appHostHostingVersion);
    void DisplayError(string errorMessage, bool allowMarkup = false);
    void DisplayWarning(string message, bool allowMarkup = false, ConsoleOutput? consoleOverride = null);
    void DisplayMessage(KnownEmoji emoji, string message, bool allowMarkup = false, ConsoleOutput? consoleOverride = null);
    void DisplayPlainText(string text);
    void DisplayRawText(string text, ConsoleOutput? consoleOverride = null);
    void DisplayMarkdown(string markdown, ConsoleOutput? consoleOverride = null, int? maxWidth = null);
    void DisplayMarkupLine(string markup, bool expandEmoji = true);
    void DisplaySuccess(string message, bool allowMarkup = false);
    void DisplaySubtleMessage(string message, bool allowMarkup = false);
    void DisplayLines(IEnumerable<(OutputLineStream Stream, string Line)> lines);
    void DisplayRenderable(IRenderable renderable);
    Task DisplayLiveAsync(IRenderable initialRenderable, Func<Action<IRenderable>, Task> callback);
    void DisplayCancellationMessage(string? message = null, ConsoleOutput? consoleOverride = null);
    void DisplayEmptyLine();

    /// <summary>
    /// Gets or sets the default console output stream for human-readable messages.
    /// When set to <see cref="ConsoleOutput.Error"/>, display methods route output to stderr
    /// so that structured output (e.g., JSON) on stdout remains parseable.
    /// </summary>
    ConsoleOutput Console { get; set; }

    /// <summary>
    /// Gets a value indicating whether the current console supports clickable hyperlinks.
    /// </summary>
    bool SupportsLinks { get; }
    bool SupportsConfirmationPrompts { get; }
    bool SupportsSelectionPrompts { get; }

    void DisplayVersionUpdateNotification(string newerVersion, string? updateCommand = null);
    // The semantic type is stringly-typed because some values originate from backchannel payloads.
    // Use ConsoleLogTypes for CLI-defined values.
    void WriteConsoleLog(string message, int? lineNumber = null, string? type = null, bool isErrorMessage = false);
}
