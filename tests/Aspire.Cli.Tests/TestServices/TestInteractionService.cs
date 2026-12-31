// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections;
using Aspire.Cli.Backchannel;
using Aspire.Cli.Interaction;
using Aspire.Cli.Utils;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace Aspire.Cli.Tests.TestServices;

internal sealed class TestInteractionService : IInteractionService
{
    private readonly object _displayLock = new();
    private readonly Queue<(string Response, ResponseType Type)> _responses = new();
    private bool _shouldCancel;

    public ConsoleOutput Console { get; set; }

    public bool SupportsLinks { get; set; }
    public bool SupportsConfirmationPrompts => true;
    public bool SupportsSelectionPrompts { get; set; } = true;

    // Callback hooks
    public Action<string>? DisplaySubtleMessageCallback { get; set; }
    public Action<string>? DisplayConsoleWriteLineMessage { get; set; }
    public Func<string, bool, bool>? ConfirmCallback { get; set; }
    public Action<string>? ShowStatusCallback { get; set; }
    public Action<string>? ShowStatusCompletedCallback { get; set; }

    /// <summary>
    /// Optional asynchronous gate awaited before a status action runs, so tests can control the order in which
    /// concurrent operations proceed.
    /// </summary>
    public Func<string, Task>? ShowStatusGateAsync { get; set; }
    public Action<string>? ShowDynamicStatusCallback { get; set; }
    public Action<KnownEmoji, string, ConsoleOutput?>? DisplayMessageCallback { get; set; }
    public Action<string>? DisplayErrorCallback { get; set; }
    public Action<string?, ConsoleOutput?>? DisplayCancellationMessageCallback { get; set; }
    public Action<string>? DisplayVersionUpdateNotificationCallback { get; set; }
    public string? LastVersionUpdateCommand { get; private set; }

    /// <summary>
    /// Callback for capturing selection prompts in tests. Uses non-generic IEnumerable and object
    /// to work with the generic PromptForSelectionAsync&lt;T&gt; method regardless of T's type.
    /// This allows tests to inspect what choices are presented without knowing the generic type at compile time.
    /// </summary>
    public Func<string, IEnumerable, Func<object, string>, CancellationToken, object>? PromptForSelectionCallback { get; set; }

    /// <summary>
    /// Callback for capturing multi-selection prompts in tests without compile-time knowledge of T.
    /// </summary>
    public Func<string, IEnumerable, Func<object, string>, CancellationToken, IReadOnlyList<object>>? PromptForSelectionsCallback { get; set; }

    // Call tracking
    public List<StringPromptCall> StringPromptCalls { get; } = [];
    public List<bool> StringPromptLogResponses { get; } = [];
    public List<FilePathPromptCall> FilePathPromptCalls { get; } = [];
    public List<BooleanPromptCall> BooleanPromptCalls { get; } = [];
    public List<(string PromptText, string? DefaultValue, IReadOnlyList<object> PreSelected, bool Optional)> MultiSelectionPromptCalls { get; } = [];
    public List<IReadOnlyList<(string Label, SelectionChoiceGroup? Group, string DisplayLabel)>> GroupedSelectionPromptCalls { get; } = [];
    public List<string> DisplayedErrors { get; } = [];
    public List<string> ValidationFailures { get; } = [];
    public List<(KnownEmoji Emoji, string Message, ConsoleOutput? ConsoleOverride)> DisplayedMessages { get; } = [];
    public List<(KnownEmoji Emoji, string Message, bool AllowMarkup, ConsoleOutput? ConsoleOverride)> DisplayMessageCalls { get; } = [];
    public List<(OutputLineStream Stream, string Line)> DisplayedLines { get; } = [];
    public List<string> DisplayedPlainText { get; } = [];
    public List<(string Text, ConsoleOutput? ConsoleOverride)> DisplayedRawText { get; } = [];
    public List<IRenderable> DisplayedRenderables { get; } = [];
    public List<IRenderable> DisplayedLiveRenderables { get; } = [];
    public List<string> DisplayedSuccess { get; } = [];
    public List<string> ShownStatuses { get; } = [];
    public int DisplayEmptyLineCount { get; private set; }
    public List<(string? Message, ConsoleOutput? ConsoleOverride)> DisplayedCancellations { get; } = [];

    // Response queue setup methods
    public void SetupStringPromptResponse(string response) => _responses.Enqueue((response, ResponseType.String));
    public void SetupSelectionResponse(string response) => _responses.Enqueue((response, ResponseType.Selection));
    public void SetupBooleanResponse(bool response) => _responses.Enqueue((response.ToString().ToLowerInvariant(), ResponseType.Boolean));
    public void SetupCancellationResponse() => _shouldCancel = true;

    public void SetupSequentialResponses(params (string Response, ResponseType Type)[] responses)
    {
        foreach (var (response, type) in responses)
        {
            _responses.Enqueue((response, type));
        }
    }

    public async Task<T> ShowStatusAsync<T>(string statusText, Func<Task<T>> action, KnownEmoji? emoji = null, bool allowMarkup = false, bool showElapsedTime = false)
    {
        lock (_displayLock)
        {
            ShownStatuses.Add(statusText);
        }

        ShowStatusCallback?.Invoke(statusText);
        try
        {
            if (ShowStatusGateAsync is { } gate)
            {
                await gate(statusText).ConfigureAwait(false);
            }

            return await action().ConfigureAwait(false);
        }
        finally
        {
            ShowStatusCompletedCallback?.Invoke(statusText);
        }
    }

    public List<string> DynamicStatusTexts { get; } = [];

    public bool SupportsStyledStatus { get; init; }

    public Task<T> ShowDynamicStatusAsync<T>(string initialStatusText, Func<UpdateStatus, bool, Task<T>> action, KnownEmoji? emoji = null, bool showElapsedTime = false)
    {
        AddDynamicStatusText(initialStatusText);

        return action((text, _) => AddDynamicStatusText(text), SupportsStyledStatus);

        void AddDynamicStatusText(string text)
        {
            lock (_displayLock)
            {
                DynamicStatusTexts.Add(text);
            }

            ShowDynamicStatusCallback?.Invoke(text);
        }
    }

    public void ShowStatus(string statusText, Action action, KnownEmoji? emoji = null, bool allowMarkup = false)
    {
        lock (_displayLock)
        {
            ShownStatuses.Add(statusText);
        }

        try
        {
            action();
        }
        finally
        {
            ShowStatusCompletedCallback?.Invoke(statusText);
        }
    }

    public Task<string> PromptForStringAsync(string promptText, Func<string, ValidationResult>? validator = null, bool isSecret = false, bool required = false, PromptBinding<string?>? binding = null, bool logResponse = true, CancellationToken cancellationToken = default)
    {
        var (wasProvided, value, _) = PromptBinding.Resolve(binding);
        if (wasProvided && value is not null)
        {
            return Task.FromResult(value);
        }

        StringPromptCalls.Add(new StringPromptCall(promptText, binding?.DefaultValue, isSecret, required));
        StringPromptLogResponses.Add(logResponse);

        return PromptForResponseAsync(validator, binding, cancellationToken);
    }

    public Task<string> PromptForFilePathAsync(string promptText, Func<string, ValidationResult>? validator = null, bool directory = false, bool required = false, PromptBinding<string?>? binding = null, bool retryOnValidationFailure = false, CancellationToken cancellationToken = default)
    {
        var (wasProvided, value, _) = PromptBinding.Resolve(binding);
        if (wasProvided && value is not null)
        {
            return Task.FromResult(value);
        }

        FilePathPromptCalls.Add(new FilePathPromptCall(promptText, binding?.DefaultValue, directory));

        return PromptForResponseAsync(validator, binding, cancellationToken);
    }

    private Task<string> PromptForResponseAsync(Func<string, ValidationResult>? validator, PromptBinding<string?>? binding, CancellationToken cancellationToken)
    {
        if (_shouldCancel || cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException();
        }

        while (_responses.TryDequeue(out var response))
        {
            if (validator is not null)
            {
                var validationResult = validator(response.Response);
                if (!validationResult.Successful)
                {
                    ValidationFailures.Add(validationResult.Message ?? string.Empty);
                    continue;
                }
            }

            return Task.FromResult(response.Response);
        }

        return Task.FromResult(binding?.DefaultValue ?? string.Empty);
    }

    public Task<T> PromptForSelectionAsync<T>(string promptText, IEnumerable<T> choices, Func<T, string> choiceFormatter, Func<T, SelectionChoiceGroup?> choiceGroup, Func<T, string> groupedChoiceFormatter, PromptBinding<string?>? binding = null, bool echoSelected = true, CancellationToken cancellationToken = default) where T : notnull
    {
        var choicesList = choices.ToArray();
        GroupedSelectionPromptCalls.Add(choicesList.Select(choice => (choiceFormatter(choice), choiceGroup(choice), groupedChoiceFormatter(choice))).ToArray());
        return PromptForSelectionAsync(promptText, choicesList, choiceFormatter, binding, echoSelected, cancellationToken);
    }

    public Task<T> PromptForSelectionAsync<T>(string promptText, IEnumerable<T> choices, Func<T, string> choiceFormatter, PromptBinding<string?>? binding = null, bool echoSelected = true, CancellationToken cancellationToken = default) where T : notnull
    {
        var (wasProvided, value, _) = PromptBinding.Resolve(binding);
        if (wasProvided && value is not null)
        {
            var match = choices.FirstOrDefault(c => string.Equals(choiceFormatter(c), value, StringComparison.OrdinalIgnoreCase))
                ?? choices.FirstOrDefault(c => string.Equals(c.ToString(), value, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                return Task.FromResult(match);
            }
        }

        if (_shouldCancel || cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException();
        }

        if (!choices.Any())
        {
            throw new EmptyChoicesException($"No items available for selection: {promptText}");
        }

        if (PromptForSelectionCallback is not null)
        {
            var result = PromptForSelectionCallback(promptText, choices, o => choiceFormatter((T)o), cancellationToken);
            return Task.FromResult((T)result);
        }

        if (_responses.TryDequeue(out var response))
        {
            var matchingChoice = choices.FirstOrDefault(c => choiceFormatter(c) == response.Response || c.ToString() == response.Response);
            if (matchingChoice is not null)
            {
                return Task.FromResult(matchingChoice);
            }
        }

        return Task.FromResult(choices.First());
    }

    public Task<IReadOnlyList<T>> PromptForSelectionsAsync<T>(string promptText, IEnumerable<T> choices, Func<T, string> choiceFormatter, IEnumerable<T>? preSelected = null, bool optional = false, PromptBinding<string?>? binding = null, bool echoSelected = true, IEnumerable<T>? bindingChoices = null, CancellationToken cancellationToken = default) where T : notnull
    {
        var (wasProvided, value, _) = PromptBinding.Resolve(binding);
        if (wasProvided && value is not null)
        {
            var matched = ConsoleInteractionService.MatchChoices(value, (bindingChoices ?? choices).ToArray(), choiceFormatter)
                ?? throw new InvalidOperationException($"Invalid selection '{value}' for {promptText}");
            return Task.FromResult(matched);
        }

        lock (_displayLock)
        {
            MultiSelectionPromptCalls.Add((promptText, binding?.DefaultValue, preSelected?.Cast<object>().ToArray() ?? [], optional));
        }

        if (_shouldCancel || cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException();
        }

        if (!choices.Any())
        {
            throw new EmptyChoicesException($"No items available for selection: {promptText}");
        }

        if (PromptForSelectionsCallback is not null)
        {
            var result = PromptForSelectionsCallback(promptText, choices, o => choiceFormatter((T)o), cancellationToken);
            return Task.FromResult<IReadOnlyList<T>>(result.Cast<T>().ToList());
        }

        _ = _responses.TryDequeue(out _);

        // In tests, return pre-selected items if provided, otherwise all items
        if (preSelected is not null)
        {
            return Task.FromResult<IReadOnlyList<T>>(preSelected.ToList());
        }

        return Task.FromResult<IReadOnlyList<T>>(choices.ToList());
    }

    public int DisplayIncompatibleVersionError(AppHostIncompatibleException ex, string appHostHostingVersion)
    {
        return 0;
    }

    public void DisplayError(string errorMessage, bool allowMarkup = false)
    {
        lock (_displayLock)
        {
            DisplayedErrors.Add(errorMessage);
        }

        DisplayErrorCallback?.Invoke(errorMessage);
    }

    public void DisplayWarning(string message, bool allowMarkup = false, ConsoleOutput? consoleOverride = null)
        => DisplayMessage(KnownEmojis.PoliceCarLight, message, allowMarkup, consoleOverride);

    public void DisplayMessage(KnownEmoji emoji, string message, bool allowMarkup = false, ConsoleOutput? consoleOverride = null)
    {
        lock (_displayLock)
        {
            DisplayedMessages.Add((emoji, message, consoleOverride));
            DisplayMessageCalls.Add((emoji, message, allowMarkup, consoleOverride));
        }

        DisplayMessageCallback?.Invoke(emoji, message, consoleOverride);
    }

    public void DisplaySuccess(string message, bool allowMarkup = false)
    {
        lock (_displayLock)
        {
            DisplayedSuccess.Add(message);
        }
    }

    public void DisplayLines(IEnumerable<(OutputLineStream Stream, string Line)> lines)
    {
        lock (_displayLock)
        {
            DisplayedLines.AddRange(lines);
        }
    }

    public void DisplayCancellationMessage(string? message = null, ConsoleOutput? consoleOverride = null)
    {
        lock (_displayLock)
        {
            DisplayedCancellations.Add((message, consoleOverride));
        }

        DisplayCancellationMessageCallback?.Invoke(message, consoleOverride);
    }

    public Task<bool> PromptConfirmAsync(string promptText, PromptBinding<bool>? binding = null, CancellationToken cancellationToken = default)
    {
        var (wasProvided, value, _) = PromptBinding.Resolve(binding);
        if (wasProvided)
        {
            return Task.FromResult(value);
        }

        var defaultValue = binding?.DefaultValue ?? false;
        BooleanPromptCalls.Add(new BooleanPromptCall(promptText, defaultValue));

        if (_shouldCancel || cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException();
        }

        if (ConfirmCallback is not null)
        {
            return Task.FromResult(ConfirmCallback(promptText, defaultValue));
        }

        if (_responses.TryDequeue(out var response))
        {
            return Task.FromResult(bool.Parse(response.Response));
        }

        return Task.FromResult(defaultValue);
    }

    public void DisplaySubtleMessage(string message, bool allowMarkup = false)
    {
        DisplaySubtleMessageCallback?.Invoke(message);
    }

    public void DisplayEmptyLine()
    {
        lock (_displayLock)
        {
            DisplayEmptyLineCount++;
        }
    }

    public void DisplayPlainText(string text)
    {
        lock (_displayLock)
        {
            DisplayedPlainText.Add(text);
        }
    }

    public Action<string>? DisplayRawTextCallback { get; set; }

    public void DisplayRawText(string text, ConsoleOutput? consoleOverride = null)
    {
        lock (_displayLock)
        {
            DisplayedRawText.Add((text, consoleOverride));
        }

        DisplayRawTextCallback?.Invoke(text);
    }

    public void DisplayMarkdown(string markdown, ConsoleOutput? consoleOverride = null, int? maxWidth = null)
    {
    }

    public void DisplayMarkupLine(string markup, bool expandEmoji = true)
    {
    }

    public void WriteConsoleLog(string message, int? lineNumber = null, string? type = null, bool isErrorMessage = false)
    {
        var output = $"[{(isErrorMessage ? "Error" : type ?? "Info")}] {message} (Line: {lineNumber})";
        DisplayConsoleWriteLineMessage?.Invoke(output);
    }

    public void DisplayVersionUpdateNotification(string newerVersion, string? updateCommand = null)
    {
        LastVersionUpdateCommand = updateCommand;
        DisplayVersionUpdateNotificationCallback?.Invoke(newerVersion);
    }

    public void DisplayRenderable(IRenderable renderable)
    {
        lock (_displayLock)
        {
            DisplayedRenderables.Add(renderable);
        }
    }

    public Task DisplayLiveAsync(IRenderable initialRenderable, Func<Action<IRenderable>, Task> callback)
    {
        lock (_displayLock)
        {
            DisplayedLiveRenderables.Add(initialRenderable);
        }

        return callback(renderable =>
        {
            lock (_displayLock)
            {
                DisplayedLiveRenderables.Add(renderable);
            }
        });
    }
}

internal enum ResponseType
{
    String,
    Selection,
    Boolean
}

internal sealed record StringPromptCall(string PromptText, string? DefaultValue, bool IsSecret, bool Required);
internal sealed record FilePathPromptCall(string PromptText, string? DefaultValue, bool Directory);
internal sealed record SelectionPromptCall<T>(string PromptText, IEnumerable<T> Choices, Func<T, string> ChoiceFormatter);
internal sealed record BooleanPromptCall(string PromptText, bool DefaultValue);
