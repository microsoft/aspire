// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Extensions;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Model.Interaction;
using Aspire.Dashboard.Model.Markdown;
using Aspire.Dashboard.Utils;
using Aspire.DashboardService.Proto.V1;
using Google.Protobuf.WellKnownTypes;
using Microsoft.AspNetCore.Components;

namespace Aspire.Dashboard.Components.Controls;

public partial class ParameterOverview : ComponentBase
{
    private const string SaveToUserSecretsName = "SaveToUserSecrets";

    private string? _resourceName;
    private MarkdownProcessor _markdownProcessor = null!;

    [Inject]
    public required IDashboardClient DashboardClient { get; init; }

    [Parameter, EditorRequired]
    public required ResourceViewModel Resource { get; set; }

    /// <summary>
    /// All resources by their unique name, used to resolve the parameter's current state and its name.
    /// </summary>
    [Parameter, EditorRequired]
    public required IDictionary<string, ResourceViewModel> ResourceByName { get; set; }

    /// <summary>Runs a command through its regular prompt path. Returns true only when the command succeeds.</summary>
    [Parameter, EditorRequired]
    public required Func<ResourceViewModel, CommandViewModel, Task<bool>> OnExecuteCommandAsync { get; set; }

    /// <summary>Runs a command with supplied options. Returns true only when the command succeeds.</summary>
    [Parameter, EditorRequired]
    public required Func<ResourceViewModel, CommandViewModel, ExecuteResourceCommandOptions, Task<bool>> OnExecuteCommandWithOptionsAsync { get; set; }

    [Parameter, EditorRequired]
    public required Func<ResourceViewModel, CommandViewModel, bool> IsCommandExecuting { get; set; }

    private string? ParameterValue { get; set; }
    private bool IsEditing { get; set; }
    private bool IsValueMasked { get; set; } = true;
    // A parameter with a value opens read-only until the user chooses to edit it. Without a value there is nothing
    // to read, so the editor is shown directly.
    private string? ReadModeValue => !IsEditing && ParameterValue is { } value
        ? ParameterValueHelpers.GetDisplayValue(Resource, value)
        : null;
    private bool CanEdit => SetCommand is not null && ValueInputViewModel is not null;
    private bool IsSensitive { get; set; }
    private bool? IsSavedToUserSecrets { get; set; }
    private bool IsUnresolved { get; set; }
    private CommandViewModel? SetCommand { get; set; }
    private CommandViewModel? DeleteCommand { get; set; }
    private InputViewModel? ValueInputViewModel { get; set; }
    private InputViewModel? SaveInputViewModel { get; set; }
    private bool IsSetCommandDisabled => DashboardClient.IsReadOnly ||
        SetCommand is null ||
        SetCommand.State == CommandViewModelState.Disabled ||
        IsCommandExecuting(Resource, SetCommand);
    private bool IsDeleteCommandDisabled => DashboardClient.IsReadOnly ||
        DeleteCommand is null ||
        DeleteCommand.State == CommandViewModelState.Disabled ||
        IsCommandExecuting(Resource, DeleteCommand);
    private bool IsValueSubmitDisabled => IsSetCommandDisabled ||
        ValueInputViewModel is null ||
        (ValueInputViewModel.Input.Required &&
            ValueInputViewModel.Input.InputType != InputType.Boolean &&
            string.IsNullOrWhiteSpace(ValueInputViewModel.Value));

    protected override void OnInitialized()
    {
        _markdownProcessor = InteractionMarkdownHelper.CreateProcessor(ControlsStringsLoc);
    }

    protected override void OnParametersSet()
    {
        var resourceChanged = !string.Equals(_resourceName, Resource.Name, StringComparison.Ordinal);
        _resourceName = Resource.Name;

        IsUnresolved = Resource.HasMissingParameterValueState();
        ParameterValue = null;
        IsSensitive = false;
        SetCommand = Resource.Commands.FirstOrDefault(command =>
            string.Equals(command.Name, CommandViewModel.SetParameterCommand, StringComparisons.CommandName) &&
            command.State != CommandViewModelState.Hidden);
        // The host only shows the delete command while the parameter has a value.
        DeleteCommand = Resource.Commands.FirstOrDefault(command =>
            string.Equals(command.Name, CommandViewModel.DeleteParameterCommand, StringComparisons.CommandName) &&
            command.State != CommandViewModelState.Hidden);
        // The command's inputs are resource metadata shared with every other tab showing this resource, and the view
        // models write the user's draft to the input they wrap. Each editor gets its own copy, on every update, so
        // another tab can't overwrite this editor's value.
        var valueInput = SetCommand?.ArgumentInputs.FirstOrDefault(input =>
            !string.Equals(input.Name, SaveToUserSecretsName, StringComparisons.InteractionInputName))?.Clone();
        var saveInput = SetCommand?.ArgumentInputs.FirstOrDefault(input =>
            string.Equals(input.Name, SaveToUserSecretsName, StringComparisons.InteractionInputName))?.Clone();

        if (Resource.Properties.TryGetValue(KnownProperties.Parameter.Value, out var property))
        {
            IsSensitive = property.IsValueSensitive;
            if (!IsUnresolved && property.Value.HasStringValue)
            {
                ParameterValue = property.Value.StringValue;
            }
        }

        // Older hosts don't publish this property. Leave the checkbox as the host sent it in that case.
        IsSavedToUserSecrets = Resource.Properties.TryGetValue(KnownProperties.Parameter.SavedToUserSecrets, out var savedProperty) &&
            savedProperty.Value.TryConvertToBool(out var isSaved)
                ? isSaved
                : null;

        if (resourceChanged)
        {
            IsEditing = false;
            IsValueMasked = true;
            ValueInputViewModel = valueInput is null ? null : new InputViewModel(valueInput);
            SaveInputViewModel = saveInput is null ? null : new InputViewModel(saveInput);
            if (ValueInputViewModel is not null && ParameterValue is not null)
            {
                ValueInputViewModel.Value = ParameterValue;
            }
            ResetSaveToUserSecrets();
        }
        else
        {
            if (valueInput is not null)
            {
                ValueInputViewModel?.SetInput(valueInput);
            }
            if (saveInput is not null)
            {
                SaveInputViewModel?.SetInput(saveInput);
            }
        }
    }

    private void StartEdit()
    {
        if (ValueInputViewModel is not { } input || IsSetCommandDisabled)
        {
            return;
        }

        // Start from the current value rather than an earlier, abandoned draft. The value may also have changed in
        // another tab or on the host since this page loaded.
        input.Value = ParameterValue ?? string.Empty;
        input.IsSecretTextVisible = false;
        if (input.Input.InputType == InputType.Choice)
        {
            input.SelectedOption = null;
            UpdateChoiceValueState();
        }
        ResetSaveToUserSecrets();

        IsEditing = true;
    }

    // Default to saving when the value is already saved, so an edit updates the saved value instead of leaving the old
    // one in user secrets to be loaded again on the next AppHost start.
    private void ResetSaveToUserSecrets()
    {
        if (SaveInputViewModel is { Input.Disabled: false } saveInput && IsSavedToUserSecrets is { } isSaved)
        {
            saveInput.IsChecked = isSaved;
        }
    }

    private void CancelEdit()
    {
        IsEditing = false;
    }

    private async Task SetValueAsync()
    {
        if (SetCommand is null || ValueInputViewModel is null)
        {
            return;
        }

        if (ValueInputViewModel.Input.InputType == InputType.File)
        {
            if (await OnExecuteCommandAsync(Resource, SetCommand))
            {
                IsEditing = false;
            }
            return;
        }

        if (IsValueSubmitDisabled)
        {
            return;
        }

        var arguments = new Dictionary<string, Value>
        {
            [ValueInputViewModel.Input.Name] = GetArgumentValue(ValueInputViewModel)
        };
        if (SaveInputViewModel is not null)
        {
            arguments[SaveInputViewModel.Input.Name] = Value.ForBool(SaveInputViewModel.IsChecked);
        }

        // A failed or canceled save stays in edit mode so the user can correct the value or try again.
        if (await OnExecuteCommandWithOptionsAsync(Resource, SetCommand, new ExecuteResourceCommandOptions
        {
            Arguments = arguments,
            NonInteractive = true
        }))
        {
            IsEditing = false;
        }
    }

    private async Task DeleteValueAsync()
    {
        if (DeleteCommand is null || IsDeleteCommandDisabled)
        {
            return;
        }

        // The delete command asks whether to also remove the value from user secrets, so it runs through the
        // regular command path, which prompts for its arguments.
        await OnExecuteCommandAsync(Resource, DeleteCommand);
    }

    private static Value GetArgumentValue(InputViewModel input)
    {
        return input.Input.InputType switch
        {
            InputType.Boolean => Value.ForBool(input.IsChecked),
            InputType.Number when input.NumberValue is { } number => Value.ForNumber(number),
            _ => Value.ForString(input.Value)
        };
    }

    private void OnChoiceTextChanged(string? text)
    {
        if (ValueInputViewModel is not { } input || input.SelectedOption?.Name == text)
        {
            return;
        }

        text ??= string.Empty;
        input.SelectedOption = input.SelectOptions.FirstOrDefault(option => option.Name == text)
            ?? new SelectViewModel<string> { Id = text, Name = text };
        UpdateChoiceValueState();
    }

    private void OnChoiceSelectionChanged(IEnumerable<SelectViewModel<string>> options)
    {
        if (ValueInputViewModel is { } input)
        {
            input.SelectedOption = options.FirstOrDefault();
            UpdateChoiceValueState();
        }
    }

    private void UpdateChoiceValueState()
    {
        if (ValueInputViewModel is not { } input)
        {
            return;
        }

        input.SelectedOption ??= input.SelectOptions.FirstOrDefault(option => option.Id == input.Value)
            ?? new SelectViewModel<string> { Id = input.Value, Name = input.Value };
        input.Value = input.SelectedOption.Id;
    }
}
