// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Aspire.Cli.Backchannel;
using Aspire.Cli.Diagnostics;
using Aspire.Cli.Resources;
using Aspire.Cli.Utils;
using Aspire.Cli.Utils.Markdown;
using Microsoft.Extensions.Logging;
using Semver;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace Aspire.Cli.Interaction;

internal class ConsoleInteractionService : IInteractionService
{
    private static readonly Style s_exitCodeMessageStyle = new Style(foreground: Color.RoyalBlue1, background: null, decoration: Decoration.None);
    private static readonly Style s_infoMessageStyle = new Style(foreground: Color.Green, background: null, decoration: Decoration.None);
    private static readonly Style s_waitingMessageStyle = new Style(foreground: Color.Yellow, background: null, decoration: Decoration.None);
    private static readonly Style s_errorMessageStyle = new Style(foreground: Color.Red, background: null, decoration: Decoration.Bold);
    private static readonly Style s_searchHighlightStyle = new Style(foreground: Color.Black, background: Color.Cyan1, decoration: Decoration.None);

    internal const string AllChoice = "all";
    internal const string NoneChoice = "none";

    private readonly IAnsiConsole _outConsole;
    private readonly IAnsiConsole _errorConsole;
    private readonly CliExecutionContext _executionContext;
    private readonly ICliHostEnvironment _hostEnvironment;
    private readonly IProcessPathProvider _processPathProvider;
    private readonly ILogger _stdoutLogger;
    private readonly ILogger _stderrLogger;
    private readonly ConsoleLogBufferContext _logBufferContext;
    private readonly FileLoggerProvider _fileLoggerProvider;
    private readonly TimeProvider _timeProvider;
    private int _inStatus;

    /// <summary>
    /// Console used for human-readable messages; routes to stderr when <see cref="Console"/> is set to <see cref="ConsoleOutput.Error"/>.
    /// </summary>
    private IAnsiConsole MessageConsole => GetConsoleOutput(null);

    // Limit logging to prompts and messages. Don't log raw text output since it may contain sensitive information.
    private ILogger MessageLogger => GetLogger(null);

    private IAnsiConsole GetConsoleOutput(ConsoleOutput? consoleOverride) => (consoleOverride ?? Console) switch
    {
        ConsoleOutput.Error => _errorConsole,
        _ => _outConsole
    };

    private ILogger GetLogger(ConsoleOutput? consoleOverride) => (consoleOverride ?? Console) switch
    {
        ConsoleOutput.Error => _stderrLogger,
        _ => _stdoutLogger
    };

    public ConsoleOutput Console { get; set; }

    /// <summary>
    /// Optional observer of plain-text status updates. The detached <c>aspire start</c> child uses
    /// it to forward its progress to the foreground launcher, which has no other view of the
    /// child's console.
    /// </summary>
    public Action<string>? StatusTextChanged { get; init; }

    public bool SupportsLinks => MessageConsole.Profile.Capabilities.Links;

    internal bool AllowsInteractiveInput => _hostEnvironment.SupportsInteractiveInput;

    // Spectre.Console throws "Failed to read input in non-interactive mode" when its profile
    // isn't interactive. The host environment usually reports the same thing, but some paths
    // (extension console fallbacks, playground mode with redirected output, consoles without
    // valid handles) can still allow input while the console can't read keys.
    private bool CanReadConsoleInput => AllowsInteractiveInput && MessageConsole.Profile.Capabilities.Interactive;

    public bool SupportsConfirmationPrompts => CanReadConsoleInput;
    public bool SupportsSelectionPrompts => CanReadConsoleInput && MessageConsole.Profile.Capabilities.Ansi;

    private bool UsesConsoleLogging => _executionContext.ConsoleLogLevel is not null and not LogLevel.None;

    private bool ShouldShowInteractiveStatus(string statusText)
    {
        // Use atomic check-and-set to prevent nested Spectre.Console Status operations.
        // Spectre.Console throws if multiple interactive operations run concurrently.
        // If already in a status, or in debug/non-interactive/console logging mode, fall back without a spinner.
        // Also skip status display if statusText is empty (e.g., when outputting JSON).
        // IMPORTANT: CompareExchange must be evaluated last so that short-circuit evaluation
        // skips the swap when an earlier condition forces the fallback path. Otherwise the
        // swap would set _inStatus to 1 but the try/finally that resets it would never run,
        // permanently disabling interactive status for the lifetime of the service.
        if (_executionContext.DebugMode ||
            UsesConsoleLogging ||
            !_hostEnvironment.SupportsInteractiveOutput ||
            string.IsNullOrEmpty(statusText) ||
            Interlocked.CompareExchange(ref _inStatus, 1, 0) != 0)
        {
            return false;
        }

        return true;
    }

    public ConsoleInteractionService(ConsoleEnvironment consoleEnvironment, CliExecutionContext executionContext, ICliHostEnvironment hostEnvironment, IProcessPathProvider processPathProvider, ILoggerFactory loggerFactory, ConsoleLogBufferContext logBufferContext, FileLoggerProvider fileLoggerProvider, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(consoleEnvironment);
        ArgumentNullException.ThrowIfNull(executionContext);
        ArgumentNullException.ThrowIfNull(hostEnvironment);
        ArgumentNullException.ThrowIfNull(processPathProvider);
        ArgumentNullException.ThrowIfNull(loggerFactory);
        ArgumentNullException.ThrowIfNull(logBufferContext);
        ArgumentNullException.ThrowIfNull(fileLoggerProvider);
        ArgumentNullException.ThrowIfNull(timeProvider);
        _outConsole = consoleEnvironment.Out;
        _errorConsole = consoleEnvironment.Error;
        _executionContext = executionContext;
        _hostEnvironment = hostEnvironment;
        _processPathProvider = processPathProvider;
        _stdoutLogger = loggerFactory.CreateLogger($"Aspire.Cli.Console.{CliLogFormat.Categories.Stdout}");
        _stderrLogger = loggerFactory.CreateLogger($"Aspire.Cli.Console.{CliLogFormat.Categories.Stderr}");
        _logBufferContext = logBufferContext;
        _fileLoggerProvider = fileLoggerProvider;
        _timeProvider = timeProvider;
    }

    public async Task<T> ShowStatusAsync<T>(string statusText, Func<Task<T>> action, KnownEmoji? emoji = null, bool allowMarkup = false, bool showElapsedTime = false)
    {
        NotifyStatusTextChanged(statusText, allowMarkup);

        if (!allowMarkup)
        {
            statusText = statusText.EscapeMarkup();
        }

        if (emoji is { } e)
        {
            statusText = ConsoleHelpers.FormatEmojiPrefix(e, MessageConsole) + statusText;
        }

        if (!ShouldShowInteractiveStatus(statusText))
        {
            // Skip displaying if status text is empty (e.g., when outputting JSON)
            if (!string.IsNullOrEmpty(statusText))
            {
                // Text has already been escaped and emoji prepended, so pass as markup
                DisplaySubtleMessage(statusText, allowMarkup: true);
            }
            else
            {
                MessageLogger.LogInformation("Status: {StatusText}", statusText);
            }
            return await action();
        }

        try
        {
            return await RunInteractiveStatusAsync(MessageConsole, statusText, async update =>
            {
                using var elapsedTime = showElapsedTime ? new StatusElapsedTimeUpdater(update, statusText, _timeProvider) : null;
                return await action();
            });
        }
        finally
        {
            Interlocked.Exchange(ref _inStatus, 0);
        }
    }

    public async Task<T> ShowDynamicStatusAsync<T>(string initialStatusText, Func<UpdateStatus, bool, Task<T>> action, KnownEmoji? emoji = null, bool showElapsedTime = false)
    {
        var console = MessageConsole;
        var emojiPrefix = emoji is { } e ? ConsoleHelpers.FormatEmojiPrefix(e, console) : string.Empty;
        var initialDisplayText = emojiPrefix + initialStatusText.EscapeMarkup();

        NotifyStatusTextChanged(initialStatusText, allowMarkup: false);

        if (!ShouldShowInteractiveStatus(initialStatusText))
        {
            if (!string.IsNullOrEmpty(initialStatusText))
            {
                DisplaySubtleMessage(initialDisplayText, allowMarkup: true);
            }
            else
            {
                MessageLogger.LogInformation("Status: {StatusText}", initialStatusText);
            }

            return await action((text, allowMarkup) =>
            {
                var plainText = allowMarkup ? StringUtils.RemoveMarkup(text) : text;
                NotifyStatusTextChanged(plainText, allowMarkup: false);

                if (!string.IsNullOrEmpty(plainText))
                {
                    DisplaySubtleMessage(emojiPrefix + plainText.EscapeMarkup(), allowMarkup: true);
                }
            }, false);
        }

        try
        {
            var canRenderStyledStatus = console.Profile.Capabilities is { Interactive: true, Ansi: true } &&
                console.Profile.Supports(ColorSystem.EightBit);
            return await RunInteractiveStatusAsync(console, initialDisplayText, async update =>
            {
                using var elapsedTime = showElapsedTime ? new StatusElapsedTimeUpdater(update, initialDisplayText, _timeProvider) : null;
                return await action((text, allowMarkup) =>
                {
                    NotifyStatusTextChanged(text, allowMarkup);

                    var displayText = emojiPrefix + (allowMarkup ? text : text.EscapeMarkup());
                    if (elapsedTime is not null)
                    {
                        elapsedTime.SetText(displayText);
                    }
                    else
                    {
                        update(displayText);
                    }
                }, canRenderStyledStatus);
            });
        }
        finally
        {
            Interlocked.Exchange(ref _inStatus, 0);
        }
    }

    public void ShowStatus(string statusText, Action action, KnownEmoji? emoji = null, bool allowMarkup = false)
    {
        MessageLogger.LogInformation("Status: {StatusText}", statusText);
        NotifyStatusTextChanged(statusText, allowMarkup);

        if (!allowMarkup)
        {
            statusText = statusText.EscapeMarkup();
        }

        if (emoji is { } e)
        {
            statusText = ConsoleHelpers.FormatEmojiPrefix(e, MessageConsole) + statusText;
        }

        if (!ShouldShowInteractiveStatus(statusText))
        {
            if (!string.IsNullOrEmpty(statusText))
            {
                // Text has already been escaped and emoji prepended, so pass as markup
                DisplaySubtleMessage(statusText, allowMarkup: true);
            }
            action();
            return;
        }

        try
        {
            RunInteractiveStatusAsync(MessageConsole, statusText, _ =>
            {
                action();
                return Task.FromResult(true);
            }).GetAwaiter().GetResult();
        }
        finally
        {
            Interlocked.Exchange(ref _inStatus, 0);
        }
    }

    private static Task<T> RunInteractiveStatusAsync<T>(IAnsiConsole console, string statusText, Func<Action<string>, Task<T>> action)
    {
        if (!console.Profile.Capabilities.Interactive || !console.Profile.Capabilities.Ansi)
        {
            return console.Status()
                .Spinner(Spinner.Known.Dots3)
                .StartAsync(statusText, context => action(text => context.Status = text));
        }

        // Status uses Progress internally but doesn't expose its vertical padding option.
        return console.Progress()
            .AutoClear(true)
            .ExcludeVerticalPadding()
            .Columns(
                new SpinnerColumn(Spinner.Known.Dots3) { Style = Color.Yellow },
                new TaskDescriptionColumn { Wrap = true, Alignment = Justify.Left })
            .StartAsync(context =>
            {
                var task = context.AddTask(statusText);
                return action(text => task.Description = text);
            });
    }

    private void NotifyStatusTextChanged(string statusText, bool allowMarkup)
    {
        if (StatusTextChanged is not { } statusTextChanged || string.IsNullOrEmpty(statusText))
        {
            return;
        }

        statusTextChanged(allowMarkup ? StringUtils.RemoveMarkup(statusText) : statusText);
    }

    public async Task<string> PromptForStringAsync(string promptText, Func<string, ValidationResult>? validator = null, bool isSecret = false, bool required = false, PromptBinding<string?>? binding = null, bool logResponse = true, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(promptText, nameof(promptText));

        var (wasProvided, value, defaultValue) = PromptBinding.Resolve(binding);
        if (wasProvided && value is not null)
        {
            ValidateResolvedStringValue(value, required, validator, binding!.SymbolDisplayName, promptText);
            return value;
        }

        if (!CanReadConsoleInput)
        {
            if (binding?.NonInteractiveDefaultValue is { } nonInteractiveDefault)
            {
                ValidateResolvedStringValue(nonInteractiveDefault, required, validator, binding.SymbolDisplayName, promptText);
                return nonInteractiveDefault;
            }

            if (binding is { SymbolDisplayName.Length: > 0 })
            {
                ThrowNonInteractiveError(binding.SymbolDisplayName, promptText);
            }

            ThrowPromptUnavailable(promptText, NonInteractiveException.ForUnavailableTextPrompt);
        }

        // Buffer console logs while interactive prompts are active so
        // background debug output doesn't drown the prompt UI.
        using var promptScope = _logBufferContext.BeginInteractivePromptScope();

        MessageLogger.LogInformation("Prompt: {PromptText} (default: {DefaultValue}, secret: {IsSecret})", promptText, isSecret || !logResponse ? "****" : defaultValue ?? "(none)", isSecret);

        var displayDefaultValue = defaultValue?.EscapeMarkup();

        var prompt = new TextPrompt<string>(promptText)
        {
            IsSecret = isSecret,
            AllowEmpty = !required
        };

        if (displayDefaultValue != null)
        {
            prompt.DefaultValue(displayDefaultValue);
            prompt.ShowDefaultValue();
            prompt.DefaultValueStyle(new Style(Color.Fuchsia));
        }

        if (validator is not null)
        {
            prompt.Validate(validator);
        }

        var result = await ShowInlinePromptAsync(() => MessageConsole.PromptAsync(prompt, cancellationToken), cancellationToken);
        MessageLogger.LogInformation("Prompt result: {Result}", isSecret || !logResponse ? "****" : result);
        if (defaultValue is not null && string.Equals(result, displayDefaultValue, StringComparison.Ordinal))
        {
            return defaultValue;
        }

        return result;
    }

    public Task<string> PromptForFilePathAsync(string promptText, Func<string, ValidationResult>? validator = null, bool directory = false, bool required = false, PromptBinding<string?>? binding = null, bool retryOnValidationFailure = false, CancellationToken cancellationToken = default)
    {
        return PromptForStringAsync(promptText, validator, isSecret: false, required, binding, cancellationToken: cancellationToken);
    }

    public Task<T> PromptForSelectionAsync<T>(string promptText, IEnumerable<T> choices, Func<T, string> choiceFormatter, PromptBinding<string?>? binding = null, bool echoSelected = true, CancellationToken cancellationToken = default) where T : notnull
        => PromptForSelectionCoreAsync(promptText, choices, choiceFormatter, null, choiceFormatter, binding, echoSelected, cancellationToken);

    public Task<T> PromptForSelectionAsync<T>(string promptText, IEnumerable<T> choices, Func<T, string> choiceFormatter, Func<T, SelectionChoiceGroup?> choiceGroup, Func<T, string> groupedChoiceFormatter, PromptBinding<string?>? binding = null, bool echoSelected = true, CancellationToken cancellationToken = default) where T : notnull
        => PromptForSelectionCoreAsync(promptText, choices, choiceFormatter, choiceGroup, groupedChoiceFormatter, binding, echoSelected, cancellationToken);

    private async Task<T> PromptForSelectionCoreAsync<T>(string promptText, IEnumerable<T> choices, Func<T, string> choiceFormatter, Func<T, SelectionChoiceGroup?>? choiceGroup, Func<T, string> groupedChoiceFormatter, PromptBinding<string?>? binding, bool echoSelected, CancellationToken cancellationToken) where T : notnull
    {
        ArgumentNullException.ThrowIfNull(promptText, nameof(promptText));
        ArgumentNullException.ThrowIfNull(choices, nameof(choices));
        ArgumentNullException.ThrowIfNull(choiceFormatter, nameof(choiceFormatter));
        ArgumentNullException.ThrowIfNull(groupedChoiceFormatter, nameof(groupedChoiceFormatter));

        // Materialize once to avoid re-enumerating the choices enumerable.
        var choicesList = choices as IReadOnlyList<T> ?? choices.ToList();

        var (wasProvided, value, defaultValue) = PromptBinding.Resolve(binding);
        if (wasProvided && value is not null)
        {
            return MatchChoiceOrThrow(value, binding!, choicesList, choiceFormatter);
        }

        if (AllowsInteractiveInput && choicesList.Count == 0)
        {
            throw new EmptyChoicesException(string.Format(CultureInfo.CurrentCulture, InteractionServiceStrings.NoItemsAvailableForSelection, promptText));
        }

        if (!SupportsSelectionPrompts)
        {
            if (binding?.NonInteractiveDefaultValue is { } nonInteractiveDefault)
            {
                return MatchChoiceOrThrow(nonInteractiveDefault, binding, choicesList, choiceFormatter);
            }

            if (binding is not null)
            {
                ThrowNonInteractiveError(binding.SymbolDisplayName);
            }

            ThrowSelectionPromptUnavailable(promptText);
        }

        // Buffer console logs while interactive prompts are active so
        // background debug output doesn't drown the prompt UI.
        using var promptScope = _logBufferContext.BeginInteractivePromptScope();

        MessageLogger.LogInformation("Selection prompt: {PromptText}", promptText);

        T result;
        if (choiceGroup is null)
        {
            var prompt = new SelectionPrompt<T>()
                .Title(promptText)
                .UseConverter(choiceFormatter)
                .AddChoices(choicesList)
                .PageSize(10)
                .EnableSearch();
            prompt.SearchHighlightStyle = s_searchHighlightStyle;
            result = await ShowInlinePromptAsync(() => MessageConsole.PromptAsync(prompt, cancellationToken), cancellationToken);
        }
        else
        {
            var prompt = new SelectionPrompt<SelectionPromptItem>()
                .Title(promptText)
                // Spectre reserves a cell for the arrow, a space, right padding, and
                // two more cells for grouped children. Its converter also controls
                // search, so only the visible prefix remains searchable after cropping.
                // https://github.com/spectreconsole/spectre.console/blob/0.57.2/src/Spectre.Console/Prompts/SelectionPrompt.cs
                .UseConverter(item =>
                {
                    var label = FormatSelectionLabel(item.Label, MessageConsole.Profile.Width - item.Indent - 3);
                    // Apply the trusted presentation style after cropping and escaping the
                    // source label so source-provided markup cannot change its appearance.
                    return item is SelectionPromptGroup { Style: { } style }
                        ? $"[{style.ToMarkup()}]{label}[/]"
                        : label;
                })
                .PageSize(10)
                .EnableSearch();
            prompt.Mode = SelectionMode.Leaf;
            prompt.DisabledStyle = new Style(decoration: Decoration.Bold);
            prompt.SearchHighlightStyle = s_searchHighlightStyle;
            Dictionary<string, ISelectionItem<SelectionPromptItem>> groups = [];
            foreach (var choice in choicesList)
            {
                var group = choiceGroup(choice);
                var item = new SelectionPromptValue<T>(choice, groupedChoiceFormatter(choice), group is not null);
                // Spectre starts value-type prompts on default(T), if present (e.g. false
                // for a confirmation). Wrapping choices must not change that default.
                if (prompt.DefaultValue is null && default(T) is { } typeDefaultValue && EqualityComparer<T>.Default.Equals(choice, typeDefaultValue))
                {
                    prompt.DefaultValue = item;
                }
                if (group is not null)
                {
                    if (!groups.TryGetValue(group.Id, out var header))
                    {
                        // Only create headers for populated groups. An empty Spectre group is
                        // a leaf and would otherwise become a selectable value.
                        header = prompt.AddChoice(new SelectionPromptGroup(group.Label.EscapeMarkup(), group.Style));
                        groups.Add(group.Id, header);
                    }
                    header.AddChild(item);
                }
                else
                {
                    prompt.AddChoice(item);
                }
            }

            var selected = await ShowInlinePromptAsync(() => MessageConsole.PromptAsync(prompt, cancellationToken), cancellationToken);
            if (selected is not SelectionPromptValue<T> selectedValue)
            {
                throw new InvalidOperationException("A selection group cannot be selected.");
            }
            result = selectedValue.Value;
        }

        MessageLogger.LogInformation("Selection result: {Result}", choiceFormatter(result));

        // The SelectionPrompt clears its display after the user selects.
        // Echo the prompt text and selected value so the user can see what was chosen.
        if (echoSelected)
        {
            var message = $"{promptText} {groupedChoiceFormatter(result)}";
            MessageConsole.MarkupLine(choiceGroup is null ? message : FormatSelectionLabel(message, MessageConsole.Profile.Width));
        }

        return result;
    }

    internal static string FormatSelectionLabel(string markup, int maxWidth)
    {
        if (maxWidth <= 0)
        {
            return string.Empty;
        }

        // Measure decoded text, not markup escapes (e.g. "[[services]]"), and
        // normalize metadata such as "Frontend\r\n  and API" to a single line.
        var text = string.Join(' ', Emoji.Replace(markup.RemoveMarkup()).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        text = string.Concat(text.Where(ch => !char.IsControl(ch)));
        var segment = new Segment(text);
        // Spectre crops by terminal cells and grapheme clusters, preserving wide
        // characters and combining sequences instead of slicing UTF-16 code units.
        return Segment.SplitOverflow(segment, Overflow.Ellipsis, maxWidth)[0].Text.EscapeMarkup();
    }

    public async Task<IReadOnlyList<T>> PromptForSelectionsAsync<T>(string promptText, IEnumerable<T> choices, Func<T, string> choiceFormatter, IEnumerable<T>? preSelected = null, bool optional = false, PromptBinding<string?>? binding = null, bool echoSelected = true, IEnumerable<T>? bindingChoices = null, CancellationToken cancellationToken = default) where T : notnull
    {
        ArgumentNullException.ThrowIfNull(promptText, nameof(promptText));
        ArgumentNullException.ThrowIfNull(choices, nameof(choices));
        ArgumentNullException.ThrowIfNull(choiceFormatter, nameof(choiceFormatter));

        // Materialize once to avoid re-enumerating the choices enumerable.
        var choicesList = choices as IReadOnlyList<T> ?? choices.ToList();

        // The non-interactive validation set defaults to the visible choices, but callers
        // can pass a narrower bindingChoices subset when some visible items should never
        // be addressable from the command-line option (e.g., a UX-only "configure MCP
        // server" entry that lives in the same multi-select prompt as the real catalog).
        var bindingChoicesList = bindingChoices is null
            ? choicesList
            : bindingChoices as IReadOnlyList<T> ?? bindingChoices.ToList();

        var (wasProvided, value, defaultValue) = PromptBinding.Resolve(binding);
        if (wasProvided && value is not null)
        {
            return MatchChoicesOrThrow(value, binding!, bindingChoicesList, choiceFormatter);
        }

        if (AllowsInteractiveInput && choicesList.Count == 0)
        {
            throw new EmptyChoicesException(string.Format(CultureInfo.CurrentCulture, InteractionServiceStrings.NoItemsAvailableForSelection, promptText));
        }

        if (!SupportsSelectionPrompts)
        {
            if (binding?.NonInteractiveDefaultValue is { } nonInteractiveDefault)
            {
                return MatchChoicesOrThrow(nonInteractiveDefault, binding, bindingChoicesList, choiceFormatter);
            }

            if (binding is not null)
            {
                ThrowNonInteractiveError(binding.SymbolDisplayName);
            }

            ThrowSelectionPromptUnavailable(promptText);
        }

        // Buffer console logs while interactive prompts are active so
        // background debug output doesn't drown the prompt UI.
        using var promptScope = _logBufferContext.BeginInteractivePromptScope();

        var preSelectedSet = preSelected is not null ? new HashSet<T>(preSelected) : null;

        MessageLogger.LogInformation("Selection prompt: {PromptText}", promptText);

        var prompt = new MultiSelectionPrompt<T>()
            .Title(promptText)
            .UseConverter(choiceFormatter)
            .PageSize(10);

        prompt.Required = !optional;

        foreach (var choice in choicesList)
        {
            var item = prompt.AddChoice(choice);
            if (preSelectedSet?.Contains(choice) == true)
            {
                item.Select();
            }
        }

        var result = await ShowInlinePromptAsync(() => MessageConsole.PromptAsync(prompt, cancellationToken), cancellationToken);
        MessageLogger.LogInformation("Selection results: {Results}", string.Join(", ", result.Select(choiceFormatter)));

        // The MultiSelectionPrompt clears its display after the user selects.
        // Echo the prompt text and selected values so the user can see what was chosen.
        if (echoSelected)
        {
            if (result.Count == 0)
            {
                MessageConsole.MarkupLine($"{promptText} [dim](none)[/]");
            }
            else
            {
                MessageConsole.MarkupLine(promptText);
                foreach (var item in result)
                {
                    MessageConsole.MarkupLine($"  - {choiceFormatter(item)}");
                }
            }
        }

        return result;
    }

    public int DisplayIncompatibleVersionError(AppHostIncompatibleException ex, string appHostHostingVersion)
    {
        var cliInformationalVersion = _executionContext.IdentityVersion;

        // When both versions parse, tell the user which side is older and how to
        // update it rather than the ambiguous "upgrade the AppHost or Aspire CLI".
        var errorMessage = InteractionServiceStrings.AppHostNotCompatibleConsiderUpgrading;
        string? updateCommand = null;

        if (SemVersion.TryParse(appHostHostingVersion, SemVersionStyles.Any, out var hostingVersion) &&
            SemVersion.TryParse(cliInformationalVersion, SemVersionStyles.Any, out var cliVersion))
        {
            var comparison = SemVersion.ComparePrecedence(hostingVersion, cliVersion);
            if (comparison < 0)
            {
                errorMessage = InteractionServiceStrings.AppHostNotCompatibleUpdateAppHost;
                updateCommand = "aspire update";
            }
            else if (comparison > 0)
            {
                errorMessage = InteractionServiceStrings.AppHostNotCompatibleUpdateCli;
                updateCommand = DotNetToolDetection.GetDotNetToolUpdateCommand(_processPathProvider.ProcessPath)
                    ?? NpmInstallDetection.GetNpmUpdateCommand()
                    ?? "aspire update";
            }
        }

        DisplayError(errorMessage);
        MessageConsole.WriteLine();

        var grid = new Grid();
        grid.AddColumn(new GridColumn { Padding = new Padding(2, 0, 1, 0), NoWrap = true });
        grid.AddColumn(new GridColumn { Padding = new Padding(0) });
        grid.AddRow(
            new Markup($"[bold]{InteractionServiceStrings.AspireHostingSDKVersion.EscapeMarkup()}[/]"),
            new Markup(appHostHostingVersion.EscapeMarkup()));
        grid.AddRow(
            new Markup($"[bold]{InteractionServiceStrings.AspireCLIVersion.EscapeMarkup()}[/]"),
            new Markup(cliInformationalVersion.EscapeMarkup()));
        grid.AddRow(
            new Markup($"[bold]{InteractionServiceStrings.RequiredCapability.EscapeMarkup()}[/]"),
            new Markup(ex.RequiredCapability.EscapeMarkup()));
        MessageConsole.Write(grid);

        if (updateCommand is not null)
        {
            MessageConsole.WriteLine();
            MessageConsole.MarkupLine($"[dim]{string.Format(CultureInfo.CurrentCulture, InteractionServiceStrings.ToUpdateRunCommand.EscapeMarkup(), updateCommand.EscapeMarkup())}[/]");
        }

        MessageConsole.WriteLine();
        return CliExitCodes.AppHostIncompatible;
    }

    public void DisplayError(string errorMessage, bool allowMarkup = false)
        => DisplayError(errorMessage, allowMarkup, logMessage: true);

    internal void DisplayError(string errorMessage, bool allowMarkup, bool logMessage)
    {
        var formatted = allowMarkup ? errorMessage : errorMessage.EscapeMarkup();
        // Always write errors to stderr so callers can capture them separately from stdout.
        WriteDiagnostic(_errorConsole, _stderrLogger, KnownEmojis.CrossMark, $"[red bold]{formatted}[/]", allowMarkup: true, logMessage);
    }

    public void DisplayWarning(string message, bool allowMarkup = false, ConsoleOutput? consoleOverride = null)
        => DisplayWarning(message, allowMarkup, consoleOverride, logMessage: true);

    internal void DisplayWarning(string message, bool allowMarkup, ConsoleOutput? consoleOverride, bool logMessage)
        => WriteDiagnostic(GetConsoleOutput(consoleOverride), GetLogger(consoleOverride), KnownEmojis.PoliceCarLight, message, allowMarkup, logMessage);

    // Errors and warnings keep the log file. When logMessage is false, the caller already recorded the
    // diagnostic and retained the log with LogQueuedDiagnostic.
    private void WriteDiagnostic(IAnsiConsole target, ILogger logger, KnownEmoji emoji, string message, bool allowMarkup, bool logMessage)
    {
        if (logMessage)
        {
            _fileLoggerProvider.RetainLogFile();
        }

        WriteEmojiMessage(target, logger, emoji, message, allowMarkup, logMessage);
    }

    public void DisplayMessage(KnownEmoji emoji, string message, bool allowMarkup = false, ConsoleOutput? consoleOverride = null)
        => WriteEmojiMessage(GetConsoleOutput(consoleOverride), GetLogger(consoleOverride), emoji, message, allowMarkup, logMessage: true);

    private static void WriteEmojiMessage(IAnsiConsole target, ILogger logger, KnownEmoji emoji, string message, bool allowMarkup, bool logMessage)
    {
        if (logMessage)
        {
            LogEmojiMessage(target, logger, emoji, message, allowMarkup);
        }

        var displayMessage = allowMarkup ? message : message.EscapeMarkup();
        var grid = ConsoleHelpers.CreateEmojiGrid(emoji, target, new Markup(displayMessage));
        target.Write(grid);
    }

    private static void LogEmojiMessage(IAnsiConsole target, ILogger logger, KnownEmoji emoji, string message, bool allowMarkup)
    {
        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation("{Message}", FormatEmojiLogMessage(target, emoji, message, allowMarkup));
        }
    }

    // Plain text may include '[' that would be rejected by the markup parser.
    private static string FormatEmojiLogMessage(IAnsiConsole target, KnownEmoji emoji, string message, bool allowMarkup)
        => ConsoleHelpers.FormatEmojiPrefix(emoji, target, replaceEmoji: true)
            + (allowMarkup ? StringUtils.RemoveMarkup(message) : message);

    internal void LogQueuedDiagnostic(LogLevel level, KnownEmoji emoji, string message, bool allowMarkup, ConsoleOutput? consoleOverride)
    {
        _fileLoggerProvider.RetainLogFile();
        if (GetLogger(consoleOverride).IsEnabled(level))
        {
            // Only the file gets the eager diagnostic. The console still displays the message in
            // queue order, even when --log-level also enables a console logging provider.
            var target = GetConsoleOutput(consoleOverride);
            var category = target == _errorConsole ? CliLogFormat.Categories.Stderr : CliLogFormat.Categories.Stdout;
            _fileLoggerProvider.WriteLog(_timeProvider.GetUtcNow(), level, category, FormatEmojiLogMessage(target, emoji, message, allowMarkup));
        }
    }

    public void DisplayPlainText(string message)
    {
        // Write directly to avoid Spectre.Console line wrapping
        MessageConsole.Profile.Out.Writer.WriteLine(message);
    }

    public void DisplayRawText(string text, ConsoleOutput? consoleOverride = null)
    {
        var effectiveConsole = consoleOverride ?? Console;
        // Write raw text directly to avoid console wrapping.
        // When consoleOverride is null, respect the Console setting.
        var target = effectiveConsole == ConsoleOutput.Error ? _errorConsole : _outConsole;
        target.Profile.Out.Writer.WriteLine(text);
    }

    public void DisplayMarkdown(string markdown, ConsoleOutput? consoleOverride = null, int? maxWidth = null)
    {
        var effectiveConsole = consoleOverride ?? Console;
        if (ShouldDisplayMarkdownAsPlainText(effectiveConsole))
        {
            var plainText = MarkdownToSpectreConverter.ConvertToPlainText(markdown);
            DisplayRawText(plainText, effectiveConsole);
            return;
        }

        var target = effectiveConsole == ConsoleOutput.Error ? _errorConsole : _outConsole;
        var originalWidth = target.Profile.Width;
        if (maxWidth is not null)
        {
            target.Profile.Width = Math.Min(originalWidth, maxWidth.Value);
        }

        try
        {
            var renderable = MarkdownToSpectreConverter.ConvertToRenderable(markdown);
            target.Write(renderable);

            // A row automatically includes a newline, so we don't need to call WriteLine after writing the renderable.
            if (renderable is not Rows)
            {
                target.WriteLine();
            }
        }
        finally
        {
            if (maxWidth is not null)
            {
                target.Profile.Width = originalWidth;
            }
        }
    }

    private bool ShouldDisplayMarkdownAsPlainText(ConsoleOutput effectiveConsole)
    {
        if (!_hostEnvironment.SupportsInteractiveOutput)
        {
            return true;
        }

        return effectiveConsole == ConsoleOutput.Error
            ? System.Console.IsErrorRedirected
            : System.Console.IsOutputRedirected;
    }

    public void DisplayMarkupLine(string markup, bool expandEmoji = true)
    {
        if (expandEmoji)
        {
            MessageConsole.MarkupLine(markup);
            return;
        }

        // Spectre's Markup expands emoji after parsing and escaping brackets, so
        // ":rocket:rocket:" can still throw. Render the parsed segments directly.
        var line = new Paragraph();
        foreach (var segment in AnsiMarkup.Parse(markup + Environment.NewLine))
        {
            line.Append(segment.Text, segment.Style, segment.Link);
        }

        MessageConsole.Write(line);
    }

    public void WriteConsoleLog(string message, int? lineNumber = null, string? type = null, bool isErrorMessage = false)
    {
        var style = isErrorMessage ? s_errorMessageStyle
            : type switch
            {
                ConsoleLogTypes.Waiting => s_waitingMessageStyle,
                ConsoleLogTypes.Running => s_infoMessageStyle,
                ConsoleLogTypes.ExitCode => s_exitCodeMessageStyle,
                ConsoleLogTypes.FailedToStart => s_errorMessageStyle,
                _ => s_infoMessageStyle
            };

        var prefix = lineNumber.HasValue ? $"#{lineNumber.Value}: " : "";
        MessageConsole.WriteLine($"{prefix}{message}", style);
    }

    public void DisplaySuccess(string message, bool allowMarkup = false)
    {
        DisplayMessage(KnownEmojis.CheckMarkButton, message, allowMarkup);
    }

    public void DisplayLines(IEnumerable<(OutputLineStream Stream, string Line)> lines)
    {
        var linesArray = lines.ToArray();

        // Special case one stderr line to include error icon.
        if (linesArray.Length == 1 && linesArray[0].Stream == OutputLineStream.StdErr)
        {
            DisplayError(linesArray[0].Line);
            return;
        }

        foreach (var (stream, line) in linesArray)
        {
            if (stream == OutputLineStream.StdOut)
            {
                MessageConsole.MarkupLine(line.EscapeMarkup());
            }
            else
            {
                MessageConsole.MarkupLine($"[red]{line.EscapeMarkup()}[/]");
            }
        }
    }

    public void DisplayRenderable(IRenderable renderable)
    {
        MessageConsole.Write(renderable);
    }

    public async Task DisplayLiveAsync(IRenderable initialRenderable, Func<Action<IRenderable>, Task> callback)
    {
        if (!_hostEnvironment.SupportsInteractiveOutput)
        {
            // The callback supplies replacement snapshots, so appending them would duplicate prior
            // content. Callers must define incremental static output when a live region is unavailable.
            throw new InvalidOperationException("Live rendering requires interactive output.");
        }

        await MessageConsole.Live(initialRenderable)
            .AutoClear(false)
            .StartAsync(async ctx =>
            {
                await callback(renderable => ctx.UpdateTarget(renderable));
            });
    }

    public void DisplayCancellationMessage(string? message = null, ConsoleOutput? consoleOverride = null)
    {
        DisplayMessage(KnownEmojis.StopSign, $"[teal bold]{message ?? InteractionServiceStrings.OperationCancelled}[/]", allowMarkup: true, consoleOverride: consoleOverride);
    }

    public async Task<bool> PromptConfirmAsync(string promptText, PromptBinding<bool>? binding = null, CancellationToken cancellationToken = default)
    {
        var (wasProvided, value, defaultValue) = PromptBinding.Resolve(binding);
        if (wasProvided)
        {
            return value;
        }

        if (!SupportsConfirmationPrompts)
        {
            if (binding is { HasExplicitDefault: true })
            {
                return binding.NonInteractiveDefaultValue;
            }

            if (binding is { SymbolDisplayName.Length: > 0 })
            {
                ThrowNonInteractiveError(binding.SymbolDisplayName);
            }

            ThrowPromptUnavailable(promptText, NonInteractiveException.ForUnavailableConfirmationPrompt);
        }

        // Buffer console logs while interactive prompts are active so
        // background debug output doesn't drown the prompt UI.
        using var promptScope = _logBufferContext.BeginInteractivePromptScope();

        // When no binding is provided, default to true (matching the historical behavior
        // where the old ConfirmAsync signature had defaultValue = true).
        if (binding is null)
        {
            defaultValue = true;
        }

        MessageLogger.LogInformation("Confirm: {PromptText} (default: {DefaultValue})", promptText, defaultValue);

        var result = await ShowInlinePromptAsync(
            () => PromptConfirmWithSingleKeyAsync(promptText, InteractionServiceStrings.ConfirmationYesKey,
                InteractionServiceStrings.ConfirmationNoKey, CultureInfo.CurrentUICulture, defaultValue, cancellationToken), cancellationToken);
        MessageLogger.LogInformation("Confirm result: {Result}", result);
        return result;
    }

    private async Task<T> ShowInlinePromptAsync<T>(Func<Task<T>> showPrompt, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            return await showPrompt();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Inline prompts leave the cursor on the input line when reading is canceled.
            MessageConsole.WriteLine();
            throw;
        }
    }

    internal async Task<bool> PromptConfirmWithSingleKeyAsync(string promptText, string yesKey, string noKey, CultureInfo culture,
        bool defaultValue, CancellationToken cancellationToken)
    {
        char Fold(char key) => char.ToUpper(char.ToLower(key, culture), culture);

        var (yes, no) = ('y', 'n');
        if (yesKey is [var localizedYes] && noKey is [var localizedNo] &&
            char.IsLetter(localizedYes) && char.IsLetter(localizedNo) &&
            Fold(localizedYes) != Fold(localizedNo) &&
            Fold(localizedYes) != 'N' && Fold(localizedNo) != 'Y')
        {
            (yes, no) = (localizedYes, localizedNo);
        }
        else
        {
            MessageLogger.LogWarning("Invalid or conflicting confirmation keys in the {Culture} resources. Using Y/N.", culture.Name);
        }

        // The displayed default is uppercase, but both cases and the English aliases are accepted.
        var yesUpper = Fold(yes);
        var noUpper = Fold(no);
        var yesChoice = defaultValue ? yesUpper : char.ToLower(yesUpper, culture);
        var noChoice = defaultValue ? char.ToLower(noUpper, culture) : noUpper;
        MessageConsole.Markup(promptText);
        MessageConsole.Markup($" [blue][[{yesChoice}/{noChoice}]][/]: ");

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (await MessageConsole.Input.ReadKeyAsync(intercept: true, cancellationToken) is not { } key)
            {
                continue;
            }

            if (key.Key == ConsoleKey.Enter || key.KeyChar is '\r' or '\n')
            {
                MessageConsole.WriteLine((defaultValue ? yesChoice : noChoice).ToString()); // Echo the default choice
                return defaultValue;
            }

            var input = Fold(key.KeyChar);
            if (input == yesUpper || key.KeyChar is 'y' or 'Y')
            {
                MessageConsole.WriteLine(key.KeyChar.ToString());
                return true;
            }

            if (input == noUpper || key.KeyChar is 'n' or 'N')
            {
                MessageConsole.WriteLine(key.KeyChar.ToString());
                return false;
            }

        }
    }

    public void DisplaySubtleMessage(string message, bool allowMarkup = false)
    {
        MessageLogger.LogInformation("{Message}", message);
        var displayMessage = allowMarkup ? message : message.EscapeMarkup();
        MessageConsole.MarkupLine($"[dim]{displayMessage}[/]");
    }

    public void DisplayEmptyLine()
    {
        MessageConsole.WriteLine();
    }

    private const string UpdateUrl = "https://aka.ms/aspire/update";

    public void DisplayVersionUpdateNotification(string newerVersion, string? updateCommand = null)
    {
        // Write to stderr to avoid corrupting stdout when JSON output is used
        _errorConsole.WriteLine();
        _errorConsole.MarkupLine($"[yellow]{string.Format(CultureInfo.CurrentCulture, InteractionServiceStrings.NewCliVersionAvailable.EscapeMarkup(), newerVersion.EscapeMarkup())}[/]");

        if (!string.IsNullOrEmpty(updateCommand))
        {
            _errorConsole.MarkupLine($"[dim]{string.Format(CultureInfo.CurrentCulture, InteractionServiceStrings.ToUpdateRunCommand.EscapeMarkup(), updateCommand.EscapeMarkup())}[/]");
        }

        _errorConsole.MarkupLine($"[dim]{string.Format(CultureInfo.CurrentCulture, InteractionServiceStrings.MoreInfoNewCliVersion.EscapeMarkup(), MarkupHelpers.SafeLink(this, UpdateUrl))}[/]");
    }

    internal static T? MatchChoice<T>(string value, IEnumerable<T> choices, Func<T, string> choiceFormatter) where T : notnull
    {
        return choices.FirstOrDefault(c => string.Equals(choiceFormatter(c), value, StringComparison.OrdinalIgnoreCase))
            ?? choices.FirstOrDefault(c => string.Equals(c.ToString(), value, StringComparison.OrdinalIgnoreCase));
    }

    internal static IReadOnlyList<T>? MatchChoices<T>(string commaSeparatedValues, IReadOnlyList<T> choices, Func<T, string> choiceFormatter) where T : notnull
    {
        if (string.Equals(commaSeparatedValues, AllChoice, StringComparison.OrdinalIgnoreCase))
        {
            return choices;
        }

        if (string.Equals(commaSeparatedValues, NoneChoice, StringComparison.OrdinalIgnoreCase))
        {
            return [];
        }

        var values = commaSeparatedValues.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var matched = new List<T>();
        foreach (var val in values)
        {
            var match = MatchChoice(val, choices, choiceFormatter);
            if (match is null)
            {
                return null; // Signal that matching failed
            }
            // MatchChoice returns the instance from the choices list via FirstOrDefault,
            // so reference equality is correct here for deduplication.
            if (!matched.Contains(match))
            {
                matched.Add(match);
            }
        }
        return matched;
    }

    [DoesNotReturn]
    private void ThrowNonInteractiveError(string symbolDisplayName, string? promptText = null)
    {
        if (string.IsNullOrEmpty(symbolDisplayName) && promptText is not null)
        {
            // AppHost-provided inputs have no CLI option name, so identify the prompt instead.
            var inputName = StringUtils.RemoveMarkup(promptText).Trim();
            DisplayError(string.Format(CultureInfo.CurrentCulture, InteractionServiceStrings.NonInteractiveRequiredInputNotProvided, inputName));
            throw NonInteractiveException.ForRequiredInput(inputName);
        }

        DisplayError(string.Format(CultureInfo.CurrentCulture, InteractionServiceStrings.NonInteractiveOptionRequired, symbolDisplayName));
        throw NonInteractiveException.ForRequiredInput(symbolDisplayName);
    }

    [DoesNotReturn]
    private void ThrowSelectionPromptUnavailable(string promptText) =>
        ThrowPromptUnavailable(promptText, NonInteractiveException.ForUnavailableSelectionPrompt);

    [DoesNotReturn]
    private void ThrowPromptUnavailable(string promptText, Func<string, NonInteractiveException> createUnavailable)
    {
        // Explicit or configured non-interactive mode (--non-interactive, ASPIRE_NON_INTERACTIVE, CI)
        // blocks prompts even in a real terminal, so "rerun in an interactive terminal" wouldn't help.
        var exception = _hostEnvironment.SupportsInteractiveTerminalInput
            ? createUnavailable(promptText)
            : NonInteractiveException.ForPromptInNonInteractiveMode(promptText);
        DisplayError(exception.Message);
        throw exception;
    }

    internal void ValidateResolvedStringValue(string value, bool required, Func<string, ValidationResult>? validator, string symbolDisplayName, string? promptText = null)
    {
        if (required && string.IsNullOrEmpty(value))
        {
            ThrowNonInteractiveError(symbolDisplayName, promptText);
        }

        if (validator is not null)
        {
            var result = validator(value);
            if (!result.Successful)
            {
                var inputName = string.IsNullOrEmpty(symbolDisplayName) && promptText is not null
                    ? StringUtils.RemoveMarkup(promptText).Trim()
                    : symbolDisplayName;
                DisplayError(result.Message ?? string.Format(CultureInfo.CurrentCulture, InteractionServiceStrings.NonInteractiveInvalidValue, value, inputName));
                throw NonInteractiveException.ForRequiredInput(inputName);
            }
        }
    }

    [DoesNotReturn]
    internal void ThrowNonInteractiveInvalidValue<T>(string value, string symbolDisplayName, IEnumerable<T> choices, Func<T, string> choiceFormatter) where T : notnull
    {
        DisplayError(string.Format(CultureInfo.CurrentCulture, InteractionServiceStrings.NonInteractiveInvalidValue, value, symbolDisplayName));
        // Strip Spectre markup from each formatted choice so non-interactive callers see plain
        // text. Some choice formatters intentionally include [bold]/[dim]/etc. tokens for the
        // interactive multi-select renderer; those tokens would otherwise leak verbatim through
        // DisplaySubtleMessage and confuse anyone diagnosing a typoed --option value.
        var availableChoices = string.Join(", ", choices.Select(c => StringUtils.RemoveMarkup(choiceFormatter(c))));
        DisplaySubtleMessage(string.Format(CultureInfo.CurrentCulture, InteractionServiceStrings.NonInteractiveAvailableValues, availableChoices));
        throw NonInteractiveException.ForRequiredInput(symbolDisplayName);
    }

    internal T MatchChoiceOrThrow<T>(string value, PromptBinding<string?> binding, IEnumerable<T> choices, Func<T, string> choiceFormatter) where T : notnull
    {
        var match = MatchChoice(value, choices, choiceFormatter);
        if (match is not null)
        {
            return match;
        }

        ThrowNonInteractiveInvalidValue(value, binding.SymbolDisplayName, choices, choiceFormatter);
        return default; // unreachable
    }

    internal IReadOnlyList<T> MatchChoicesOrThrow<T>(string value, PromptBinding<string?> binding, IEnumerable<T> choices, Func<T, string> choiceFormatter) where T : notnull
    {
        var choicesList = choices.ToList();
        var matched = MatchChoices(value, choicesList, choiceFormatter);
        if (matched is not null)
        {
            return matched;
        }

        ThrowNonInteractiveInvalidValue(value, binding.SymbolDisplayName, choicesList, choiceFormatter);
        return default; // unreachable
    }

    private abstract record SelectionPromptItem(string Label, int Indent);
    private sealed record SelectionPromptValue<T>(T Value, string Text, bool Grouped) : SelectionPromptItem(Text, Grouped ? 2 : 0) where T : notnull;
    private sealed record SelectionPromptGroup(string Text, Style? Style) : SelectionPromptItem(Text, 0);
}
