// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Model.Interaction;
using Aspire.DashboardService.Proto.V1;

namespace Aspire.Dashboard.Model;

/// <summary>
/// Coordinates the AppHost's unresolved parameters interactions with the inline parameter forms
/// (<c>MissingParametersPanel</c>) of the current circuit.
/// </summary>
/// <remarks>
/// The AppHost first shows a notification, and prompts for the values with an inputs interaction once the
/// notification is accepted. A form accepts the notification only after the user clicks its primary action and
/// the form can show every related parameter. The inputs interaction is shown inline only while a mounted form
/// shows all of its parameters; otherwise the interaction is shown as the usual dialog.
/// All members are called from the circuit's renderer dispatcher.
/// </remarks>
public sealed class ParameterInteractionState
{
    // The inputs interaction adds this input to save the values. It isn't a parameter.
    internal const string SaveToUserSecretsInputName = "SaveToUserSecrets";

    private readonly List<PanelRegistration> _panels = [];
    private PendingNotification? _notification;
    private DialogInteraction? _dialogInteraction;

    /// <summary>
    /// Gets the inputs interaction shown inline, if any.
    /// </summary>
    public InteractionsInputsDialogViewModel? Current { get; private set; }

    /// <summary>
    /// Raised when <see cref="Current"/> or its inputs change.
    /// </summary>
    public event Action? Changed;

    /// <summary>
    /// Raised when no mounted form can show <see cref="Current"/> anymore, for example after navigating away from it.
    /// <see cref="Current"/> is cleared first, and the handler shows the interaction another way.
    /// </summary>
    public event Action<InteractionsInputsDialogViewModel>? Released;

    /// <summary>
    /// Registers a mounted form. Dispose the registration when the form is removed.
    /// </summary>
    public PanelRegistration RegisterPanel()
    {
        var panel = new PanelRegistration(this);
        _panels.Add(panel);
        return panel;
    }

    /// <summary>
    /// Records the unresolved parameters notification, and how to accept it.
    /// </summary>
    public void SetNotification(int interactionId, IReadOnlyCollection<string> parameterNames, Func<Task> accept)
    {
        _notification = new PendingNotification(interactionId, parameterNames, accept);
    }

    public bool TryRequestPrompt(int interactionId)
    {
        if (_notification is not { } notification || notification.InteractionId != interactionId)
        {
            return false;
        }

        if (!notification.PromptRequested)
        {
            notification.PromptRequested = true;
            Changed?.Invoke();
        }

        return true;
    }

    /// <summary>
    /// Accepts the unresolved parameters notification after its primary action was clicked and only if the given form
    /// can show all of the notification's parameters.
    /// </summary>
    public async Task BeginInteractionAsync(PanelRegistration panel)
    {
        if (Current is not null || _notification is not { PromptRequested: true, AcceptSent: false } notification || !panel.Shows(notification.ParameterNames))
        {
            return;
        }

        notification.AcceptSent = true;
        await notification.Accept().ConfigureAwait(false);
    }

    /// <summary>
    /// Shows the inputs interaction inline when a mounted form shows all of its inputs.
    /// </summary>
    /// <returns><c>true</c> when the interaction is shown inline, otherwise <c>false</c>.</returns>
    public bool TrySetCurrent(InteractionsInputsDialogViewModel current)
    {
        // Only one prompt is shown inline. Another one, which the AppHost doesn't send for parameters, gets a dialog.
        if (Current is not null && Current.Interaction.InteractionId != current.Interaction.InteractionId)
        {
            return false;
        }

        if (GetParameterNames(current) is not { Count: > 0 } parameterNames || !_panels.Any(panel => panel.Shows(parameterNames)))
        {
            return false;
        }

        Current = current;
        current.OnInteractionUpdated = () =>
        {
            Changed?.Invoke();
            return Task.CompletedTask;
        };
        Changed?.Invoke();
        return true;
    }

    /// <summary>
    /// Records an inputs interaction that's shown in a dialog because no mounted form could show it. A form that can
    /// show it takes it from the dialog when it's mounted: after reloading the page on the form, the AppHost's prompt
    /// is replayed before the form is rendered, and the form is where the user went to enter the values.
    /// </summary>
    /// <param name="interaction">The interaction shown in the dialog.</param>
    /// <param name="closeDialog">Closes the dialog without answering the interaction.</param>
    public void SetDialogInteraction(InteractionsInputsDialogViewModel interaction, Func<Task> closeDialog)
    {
        _dialogInteraction = new DialogInteraction(interaction, closeDialog);
        TryTakeDialogInteraction();
    }

    /// <summary>
    /// Forgets the interaction shown in a dialog after the dialog closed.
    /// </summary>
    public void ClearDialogInteraction(int interactionId)
    {
        if (_dialogInteraction?.Interaction.Interaction.InteractionId == interactionId)
        {
            _dialogInteraction = null;
        }
    }

    /// <summary>
    /// Forgets the given interaction, which the AppHost completed.
    /// </summary>
    public void Clear(int interactionId)
    {
        ClearDialogInteraction(interactionId);

        var changed = false;
        if (_notification?.InteractionId == interactionId)
        {
            // Accepting or dismissing the notification completes it. A form mounted later must not accept it again.
            _notification = null;
            changed = true;
        }

        if (Current?.Interaction.InteractionId == interactionId)
        {
            Current.OnInteractionUpdated = null;
            Current = null;
            changed = true;
        }

        if (changed)
        {
            Changed?.Invoke();
        }
    }

    /// <summary>
    /// Gets the parameter each input of the interaction is for, keyed by the parameter's name.
    /// </summary>
    /// <returns>
    /// The inputs by parameter name, or <c>null</c> when an input other than the save-values checkbox doesn't name a
    /// parameter, so the interaction can't be shown in a form.
    /// </returns>
    /// <remarks>
    /// Inputs are matched by the parameter the AppHost says they're for, not by their names. An input keeps the name
    /// its generator chose when another input's load callback may read it, and that name can be the name of a different
    /// parameter: matching by name would show that parameter's editor in place of the input the prompt is waiting for.
    /// </remarks>
    internal static Dictionary<string, InteractionInput>? GetParameterInputs(InteractionsInputsDialogViewModel interaction)
    {
        var inputs = new Dictionary<string, InteractionInput>(StringComparers.ResourceName);
        foreach (var input in interaction.Inputs)
        {
            if (!string.IsNullOrEmpty(input.RelatedResourceName))
            {
                if (!inputs.TryAdd(input.RelatedResourceName, input))
                {
                    return null;
                }
            }
            else if (!IsSaveToUserSecretsInput(input))
            {
                return null;
            }
        }

        return inputs;
    }

    /// <summary>
    /// Gets a value indicating whether the input is the save-values checkbox the AppHost adds to the prompt. A parameter
    /// can share its name, but the parameter's input names the parameter it's for.
    /// </summary>
    internal static bool IsSaveToUserSecretsInput(InteractionInput input) =>
        string.IsNullOrEmpty(input.RelatedResourceName) &&
        string.Equals(input.Name, SaveToUserSecretsInputName, StringComparisons.InteractionInputName);

    private static IReadOnlyCollection<string>? GetParameterNames(InteractionsInputsDialogViewModel interaction) =>
        GetParameterInputs(interaction)?.Keys;

    private void OnPanelsChanged()
    {
        if (Current is not { } current)
        {
            TryTakeDialogInteraction();
            return;
        }

        if (GetParameterNames(current) is { } parameterNames && _panels.Any(panel => panel.Shows(parameterNames)))
        {
            return;
        }

        current.OnInteractionUpdated = null;
        Current = null;
        Changed?.Invoke();
        Released?.Invoke(current);
    }

    private void TryTakeDialogInteraction()
    {
        if (Current is not null || _dialogInteraction is not { } dialogInteraction || !TrySetCurrent(dialogInteraction.Interaction))
        {
            return;
        }

        _dialogInteraction = null;
        _ = dialogInteraction.CloseDialog();
    }

    /// <summary>
    /// A mounted form, and the parameters it shows.
    /// </summary>
    public sealed class PanelRegistration : IDisposable
    {
        private readonly ParameterInteractionState _owner;
        private HashSet<string> _parameterNames = new(StringComparers.ResourceName);
        private bool _disposed;

        internal PanelRegistration(ParameterInteractionState owner)
        {
            _owner = owner;
        }

        /// <summary>
        /// Sets the names of the parameters the form has an editor for.
        /// </summary>
        public void SetParameterNames(IEnumerable<string> parameterNames)
        {
            var names = parameterNames.ToHashSet(StringComparers.ResourceName);
            if (_disposed || names.SetEquals(_parameterNames))
            {
                return;
            }

            _parameterNames = names;
            _owner.OnPanelsChanged();
        }

        internal bool Shows(IEnumerable<string> parameterNames) => parameterNames.All(_parameterNames.Contains);

        /// <summary>
        /// Gets a value indicating whether the form shows every input of the given interaction.
        /// </summary>
        public bool Shows(InteractionsInputsDialogViewModel interaction) => GetParameterNames(interaction) is { } parameterNames && Shows(parameterNames);

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _owner._panels.Remove(this);
            _owner.OnPanelsChanged();
        }
    }

    private sealed record DialogInteraction(InteractionsInputsDialogViewModel Interaction, Func<Task> CloseDialog);

    private sealed class PendingNotification(int interactionId, IReadOnlyCollection<string> parameterNames, Func<Task> accept)
    {
        public int InteractionId { get; } = interactionId;
        public IReadOnlyCollection<string> ParameterNames { get; } = parameterNames;
        public Func<Task> Accept { get; } = accept;
        public bool PromptRequested { get; set; }
        public bool AcceptSent { get; set; }
    }
}
