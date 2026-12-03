// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Model.Interaction;
using Aspire.Dashboard.Model.Markdown;
using Aspire.Dashboard.Resources;
using Aspire.Dashboard.Utils;
using Aspire.DashboardService.Proto.V1;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.Localization;
using Microsoft.FluentUI.AspNetCore.Components;
using Microsoft.JSInterop;
using Icons = Microsoft.FluentUI.AspNetCore.Components.Icons;

namespace Aspire.Dashboard.Components.Dialogs;

public partial class InteractionsInputDialog : IAsyncDisposable
{
    [Parameter]
    public InteractionsInputsDialogViewModel Content { get; set; } = default!;

    [CascadingParameter]
    public IDialogInstance Dialog { get; set; } = default!;

    [Inject]
    public required IStringLocalizer<ControlsStrings> ControlsStringsLoc { get; init; }

    [Inject]
    public required IStringLocalizer<Resources.Dialogs> Loc { get; init; }

    [Inject]
    public required IJSRuntime JS { get; init; }

    [Inject]
    public required ILogger<InteractionsInputDialog> Logger { get; init; }

    private readonly CancellationTokenSource _disposalCts = new();
    private readonly SemaphoreSlim _fileInputChangeSemaphore = new(1, 1);
    private InteractionsInputsDialogViewModel? _content;
    private EditContext _editContext = default!;
    private ValidationMessageStore _validationMessages = default!;
    private List<InputViewModel> _inputDialogInputViewModels = default!;
    private Dictionary<InputViewModel, IFluentComponentBase?> _elementRefs = default!;
    private readonly HashSet<InputViewModel> _initializedSecretTextInputs = [];
    private MarkdownProcessor _markdownProcessor = default!;
    private IJSObjectReference? _jsModule;
    private int _pendingFileInputChanges;
    private bool _inputUpdateDeferred;

    protected override void OnInitialized()
    {
        _editContext = new EditContext(Content);
        _validationMessages = new ValidationMessageStore(_editContext);

        _editContext.OnValidationRequested += (s, e) => ValidateModel();
        _editContext.OnFieldChanged += (s, e) => InputValueChanged(e.FieldIdentifier);

        _elementRefs = new();
        _markdownProcessor = InteractionMarkdownHelper.CreateProcessor(ControlsStringsLoc);
    }

    protected override void OnParametersSet()
    {
        if (_content != Content)
        {
            _content = Content;
            _inputDialogInputViewModels = Content.Inputs.Select(input => new InputViewModel(input)).ToList();
            _initializedSecretTextInputs.Clear();

            // Initialize keys for @ref binding.
            // Do this in case Blazor tries to get the element from the dictionary.
            // If the input view model isn't in the dictionary then it will throw a KeyNotFoundException.
            _elementRefs.Clear();
            foreach (var inputVM in _inputDialogInputViewModels)
            {
                _elementRefs[inputVM] = null;
            }

            AddValidationErrorsFromModel();

            Content.OnInteractionUpdated = async () =>
            {
                AddValidationErrorsFromModel();

                await InvokeAsync(StateHasChanged);
            };
        }
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        _jsModule ??= await JS.InvokeAsync<IJSObjectReference>("import", $"./{Assets["Components/Dialogs/InteractionsInputDialog.razor.js"]}");

        var initializedSecretTextInput = false;
        foreach (var inputViewModel in _inputDialogInputViewModels.Where(vm => vm.Input.InputType == InputType.SecretText && !_initializedSecretTextInputs.Contains(vm)))
        {
            if (_elementRefs.TryGetValue(inputViewModel, out var element) && element is not null)
            {
                try
                {
                    await _jsModule.InvokeVoidAsync("suppressNativePasswordReveal", element.Id);
                }
                catch (JSException ex)
                {
                    // Hiding Edge's native reveal control is cosmetic. Don't let a failure fault the
                    // circuit or permanently hide Aspire's accessible reveal button.
                    Logger.LogWarning(ex, "Failed to suppress the native password reveal control for input '{InputName}'.", inputViewModel.Input.Name);
                }

                initializedSecretTextInput |= _initializedSecretTextInputs.Add(inputViewModel);
            }
        }

        // Render Aspire's accessible reveal button only after Edge's native password reveal control
        // is hidden. Otherwise both controls are briefly visible while the dialog initializes.
        if (initializedSecretTextInput)
        {
            StateHasChanged();
        }
    }

    // The dialog focuses its first [autofocus] element when it opens. Fluent inputs only get their
    // inner control in a queued update, so focusing them from .NET on first render can run too early.
    private bool IsFirstInput(InputViewModel inputViewModel) =>
        _inputDialogInputViewModels.Count > 0 && _inputDialogInputViewModels[0] == inputViewModel;

    private void AddValidationErrorsFromModel()
    {
        for (var i = 0; i < Content.Inputs.Count; i++)
        {
            var inputModel = Content.Inputs[i];
            var inputViewModel = _inputDialogInputViewModels[i];

            inputViewModel.SetInput(inputModel);

            var field = GetFieldIdentifier(inputViewModel);
            foreach (var validationError in inputModel.ValidationErrors)
            {
                _validationMessages.Add(field, validationError);
            }
        }
    }

    private void ValidateModel()
    {
        _validationMessages.Clear();

        foreach (var inputModel in _inputDialogInputViewModels)
        {
            ValidateInput(inputModel);
        }

        _editContext.NotifyValidationStateChanged();
    }

    private void ValidateInput(InputViewModel inputModel)
    {
        var field = GetFieldIdentifier(inputModel);
        _validationMessages.Clear(field);

        if (IsMissingRequiredValue(inputModel))
        {
            _validationMessages.Add(field, $"{inputModel.Input.Label} is required.");
        }
        foreach (var erroredFile in inputModel.FileReferences.Where(f => f.ErrorMessage is not null))
        {
            _validationMessages.Add(field, $"{erroredFile.Name}: {erroredFile.ErrorMessage}");
        }
    }

    private void InputValueChanged(FieldIdentifier field)
    {
        if (field.Model is InputViewModel inputModel)
        {
            ValidateInput(inputModel);

            if (inputModel.Input.UpdateStateOnChange)
            {
                if (_pendingFileInputChanges > 0)
                {
                    _inputUpdateDeferred = true;
                }
                else
                {
                    _ = Content.OnSubmitCallback(Content.Interaction, true);
                }
            }
        }
        else
        {
            _validationMessages.Clear(field);
        }

        _editContext.NotifyValidationStateChanged();
    }

    private static FieldIdentifier GetFieldIdentifier(InputViewModel inputModel)
    {
        var fieldName = inputModel.Input.InputType switch
        {
            InputType.Boolean => nameof(inputModel.IsChecked),
            InputType.Number => nameof(inputModel.NumberValue),
            _ => nameof(inputModel.Value)
        };
        return new FieldIdentifier(inputModel, fieldName);
    }

    private static bool IsMissingRequiredValue(InputViewModel inputModel)
    {
        return inputModel.Input.Required &&
            inputModel.Input.InputType != InputType.Boolean &&
            string.IsNullOrWhiteSpace(inputModel.Value);
    }

    private void OnChoiceTextChanged(InputViewModel inputModel, string? text)
    {
        // Fluent also reports the display label after selection. Don't replace the submitted key
        // with that label (for example, selecting "Blue" must keep the value "blue").
        if (inputModel.SelectedOption?.Name == text)
        {
            return;
        }

        // Fluent restores the selected option's text on blur. Represent custom text with a
        // standalone option so losing focus doesn't restore an earlier selection.
        text ??= string.Empty;
        inputModel.SelectedOption = inputModel.SelectOptions.FirstOrDefault(option => option.Name == text)
            ?? new SelectViewModel<string> { Id = text, Name = text };
        UpdateChoiceValueState(inputModel);
    }

    private void OnChoiceSelectionChanged(InputViewModel inputModel, IEnumerable<SelectViewModel<string>> options)
    {
        inputModel.SelectedOption = options.FirstOrDefault();
        UpdateChoiceValueState(inputModel);
    }

    private void UpdateChoiceValueState(InputViewModel inputModel)
    {
        // An unmatched native selection isn't a request to clear the typed value.
        inputModel.SelectedOption ??= inputModel.SelectOptions.FirstOrDefault(option => option.Id == inputModel.Value)
            ?? new SelectViewModel<string> { Id = inputModel.Value, Name = inputModel.Value };

        if (inputModel.Value != inputModel.SelectedOption.Id)
        {
            inputModel.Value = inputModel.SelectedOption.Id;
            _editContext.NotifyFieldChanged(GetFieldIdentifier(inputModel));
        }
    }

    private async Task SubmitAsync()
    {
        if (_pendingFileInputChanges > 0)
        {
            return;
        }

        // The workflow is:
        // 1. Validate the model that required fields are present.
        // 2. Run submit callback. Sends input values to the server.
        // 3. If validation on the server passes, a completion dialog is send back to the client which closes the dialog.
        // 4. If validation fails, the server sends back validation errors which are displayed in the dialog.
        if (await _editContext.ValidateAsync())
        {
            await Content.OnSubmitCallback(Content.Interaction, false);
        }
    }

    private async Task CancelAsync()
    {
        await Dialog.CancelAsync();
    }

    private static long GetMaxFileSize(InputViewModel inputModel) =>
        inputModel.Input.MaxFileSize > 0 ? inputModel.Input.MaxFileSize : InputViewModel.DefaultMaxUploadedFileBytes;

    private string GetFileButtonText(InputViewModel inputModel)
    {
        if (!string.IsNullOrEmpty(inputModel.Input.Placeholder))
        {
            return inputModel.Input.Placeholder;
        }

        return inputModel.Input.AllowMultipleFiles
            ? Loc[nameof(Resources.Dialogs.InteractionFilePlaceholderMultiple)]
            : Loc[nameof(Resources.Dialogs.InteractionFilePlaceholder)];
    }

    private async Task OnInputFileChangeAsync(InputViewModel inputModel, InputFileChangeEventArgs args)
    {
        Interlocked.Increment(ref _pendingFileInputChanges);
        var semaphoreEntered = false;
        try
        {
            await InvokeAsync(StateHasChanged);
            await _fileInputChangeSemaphore.WaitAsync(_disposalCts.Token);
            semaphoreEntered = true;

            var files = args.GetMultipleFiles(InteractionHelpers.MaxFileCount);
            var fileReferences = new List<FileReferenceViewModel>();
            if (inputModel.FileReferences.Any(file => file.Id is not null))
            {
                try
                {
                    await Content.DashboardClient.ClearInputFilesAsync(
                        Content.Interaction.InteractionId,
                        inputModel.Input.Name,
                        _disposalCts.Token);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Logger.LogWarning(ex, "Failed to replace uploaded files for interaction input {InputName}.", inputModel.Input.Name);
                    fileReferences.AddRange(inputModel.FileReferences.Where(file => file.Id is not null));
                    fileReferences.AddRange(files.Select(file => new FileReferenceViewModel
                    {
                        Name = file.Name,
                        ErrorMessage = Loc[nameof(Resources.Dialogs.InteractionFileUploadFailed)]
                    }));
                    UpdateFileReferences(inputModel, fileReferences);
                    return;
                }
            }

            var maxFileSize = GetMaxFileSize(inputModel);

            foreach (var file in files)
            {
                if (file.Size > maxFileSize)
                {
                    fileReferences.Add(new FileReferenceViewModel { Name = file.Name, ErrorMessage = string.Format(CultureInfo.CurrentCulture, Loc[nameof(Resources.Dialogs.InteractionFileExceedsMaxSize)], FormatHelpers.FormatFileSize(maxFileSize)) });
                    continue;
                }

                try
                {
                    using var stream = file.OpenReadStream(maxFileSize);
                    var fileId = await Content.DashboardClient.UploadFileAsync(stream, file.Name, file.Size, Content.Interaction.InteractionId, inputModel.Input.Name, _disposalCts.Token);
                    fileReferences.Add(new FileReferenceViewModel { Id = fileId, Name = file.Name });
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    fileReferences.Add(new FileReferenceViewModel { Name = file.Name, ErrorMessage = Loc[nameof(Resources.Dialogs.InteractionFileUploadFailed)] });
                }
            }

            UpdateFileReferences(inputModel, fileReferences);
        }
        finally
        {
            if (semaphoreEntered)
            {
                _fileInputChangeSemaphore.Release();
            }

            // A dependency update sends the whole form, including file IDs. Wait until all selections are current.
            if (Interlocked.Decrement(ref _pendingFileInputChanges) == 0 && _inputUpdateDeferred)
            {
                _inputUpdateDeferred = false;
                if (!_disposalCts.IsCancellationRequested)
                {
                    _ = Content.OnSubmitCallback(Content.Interaction, true);
                }
            }
            await InvokeAsync(StateHasChanged);
        }
    }

    private void UpdateFileReferences(InputViewModel inputModel, List<FileReferenceViewModel> fileReferences)
    {
        inputModel.SetFileReferences(fileReferences);

        var field = GetFieldIdentifier(inputModel);
        _validationMessages.Clear(field);

        foreach (var erroredFile in fileReferences.Where(file => file.ErrorMessage is not null))
        {
            _validationMessages.Add(field, $"{erroredFile.Name}: {erroredFile.ErrorMessage}");
        }

        _editContext.NotifyValidationStateChanged();
    }

    private async Task ToggleSecretTextVisibilityAsync(InputViewModel inputModel)
    {
        inputModel.IsSecretTextVisible = !inputModel.IsSecretTextVisible;

        if (_jsModule != null && _elementRefs.TryGetValue(inputModel, out var element) && element != null)
        {
            await _jsModule.InvokeVoidAsync("togglePasswordVisibility", element.Id);
        }
    }

    private static Icon GetSecretTextIcon(InputViewModel inputModel)
    {
        return inputModel.IsSecretTextVisible
            ? new Icons.Regular.Size16.EyeOff()
            : new Icons.Regular.Size16.Eye();
    }

    public async ValueTask DisposeAsync()
    {
        _disposalCts.Cancel();
        _disposalCts.Dispose();
        await JSInteropHelpers.SafeDisposeAsync(_jsModule);
    }
}
