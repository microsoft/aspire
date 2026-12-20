// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Components.Dialogs;
using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Extensions;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Model.Interaction;
using Aspire.Dashboard.Tests.Shared;
using Aspire.DashboardService.Proto.V1;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.FluentUI.AspNetCore.Components;

namespace Aspire.Dashboard.Components.Tests.Dialogs;

[TestClass]
[UseCulture("en-US")]
public sealed class InteractionsInputDialogTests : DashboardTestContext
{
    [TestMethod]
    [DataRow(InputType.Text, false)]
    [DataRow(InputType.SecretText, false)]
    [DataRow(InputType.Choice, false)]
    [DataRow(InputType.Choice, true)]
    [DataRow(InputType.Boolean, false)]
    [DataRow(InputType.Number, false)]
    [DataRow(InputType.File, false)]
    public async Task Render_FieldIds_AreAssociatedUniqueAndStable(InputType inputType, bool allowCustomChoice)
    {
        var getCut = SetUpDialog(out var dialogService);
        var interaction = new WatchInteractionsResponseUpdate
        {
            InteractionId = 1,
            InputsDialog = new InteractionInputsDialog()
        };
        foreach (var name in new[] { "first", "second" })
        {
            interaction.InputsDialog.InputItems.Add(new InteractionInput
            {
                Name = name,
                Label = name,
                Description = $"Description for {name}.",
                InputType = inputType,
                AllowCustomChoice = allowCustomChoice,
                Required = true
            });
        }
        var viewModel = new InteractionsInputsDialogViewModel
        {
            Interaction = interaction,
            Message = string.Empty,
            DashboardClient = new TestDashboardClient(),
            OnSubmitCallback = (_, _) => Task.CompletedTask
        };

        await dialogService.ShowDialogAsync<InteractionsInputDialog>(viewModel, new DialogParameters { Title = "Inputs" });
        var cut = getCut();
        var fields = cut.FindComponents<InteractionInputField>();
        Assert.AreEqual(2, fields.Count);

        foreach (var field in fields)
        {
            var fieldId = field.Instance.ForId;
            Assert.IsFalse(string.IsNullOrEmpty(fieldId));
            var target = Assert.ContainsSingle(field.FindAll($"[id='{fieldId}']"));
            var description = field.Find(".input-description");
            Assert.AreEqual($"{fieldId}-description", description.Id);
            Assert.Contains(description.Id, target.GetAttribute("aria-describedby")!.Split(' '));

            if (inputType != InputType.Boolean)
            {
                Assert.AreEqual(fieldId, field.Find("label.interaction-input-label").GetAttribute("for"));
                Assert.AreEqual($"{fieldId}-required", field.Find(".input-label-required").Id);
            }
            if (inputType == InputType.File)
            {
                Assert.AreEqual(fieldId, field.FindComponent<FluentInputFile>().Instance.AnchorId);
            }
        }

        var initialIds = cut.FindAll(".interaction-input [id]").Select(element => element.Id).ToArray();
        Assert.AreEqual(initialIds.Length, initialIds.Distinct(StringComparer.Ordinal).Count());

        await cut.InvokeAsync(() => viewModel.OnInteractionUpdated!());

        Assert.AreSequenceEqual(initialIds, cut.FindAll(".interaction-input [id]").Select(element => element.Id).ToArray());
    }

    [TestMethod]
    [DataRow(InputType.Text, false, "fluent-text-input")]
    [DataRow(InputType.SecretText, false, "fluent-text-input")]
    [DataRow(InputType.Choice, false, "fluent-dropdown")]
    [DataRow(InputType.Choice, true, "fluent-dropdown")]
    [DataRow(InputType.Boolean, false, "fluent-checkbox")]
    [DataRow(InputType.Number, false, "fluent-text-input")]
    [DataRow(InputType.File, false, "fluent-button")]
    public async Task Render_OnlyFirstInputHasAutofocus(InputType inputType, bool allowCustomChoice, string expectedElement)
    {
        var getCut = SetUpDialog(out var dialogService);
        var interaction = new WatchInteractionsResponseUpdate
        {
            InteractionId = 1,
            InputsDialog = new InteractionInputsDialog()
        };
        foreach (var name in new[] { "first", "second" })
        {
            interaction.InputsDialog.InputItems.Add(new InteractionInput
            {
                Name = name,
                Label = name,
                InputType = inputType,
                AllowCustomChoice = allowCustomChoice
            });
        }
        var viewModel = new InteractionsInputsDialogViewModel
        {
            Interaction = interaction,
            Message = string.Empty,
            DashboardClient = new TestDashboardClient(),
            OnSubmitCallback = (_, _) => Task.CompletedTask
        };

        await dialogService.ShowDialogAsync<InteractionsInputDialog>(viewModel, new DialogParameters { Title = "Inputs" });
        var cut = getCut();
        var fields = cut.FindComponents<InteractionInputField>();

        var autofocused = Assert.ContainsSingle(fields[0].FindAll("[autofocus]"));
        Assert.AreEqual(expectedElement, autofocused.LocalName);
        Assert.IsEmpty(fields[1].FindAll("[autofocus]"));
        Assert.DoesNotContain(i => i.Identifier == "Blazor._internal.domWrapper.focus", JSInterop.Invocations);
    }

    [TestMethod]
    [DataRow(InputType.Text, true)]
    [DataRow(InputType.Text, false)]
    [DataRow(InputType.File, true)]
    [DataRow(InputType.File, false)]
    public async Task Render_RequiredField_ExposesAccessibleIndicator(InputType inputType, bool required)
    {
        var getCut = SetUpDialog(out var dialogService);
        var interaction = new WatchInteractionsResponseUpdate
        {
            InteractionId = 1,
            InputsDialog = new InteractionInputsDialog()
        };
        interaction.InputsDialog.InputItems.Add(new InteractionInput
        {
            Name = "artifact",
            Label = "Artifact",
            Description = "Choose an artifact.",
            InputType = inputType,
            Required = required
        });
        var viewModel = new InteractionsInputsDialogViewModel
        {
            Interaction = interaction,
            Message = string.Empty,
            DashboardClient = new TestDashboardClient(),
            OnSubmitCallback = (_, _) => Task.CompletedTask
        };

        await dialogService.ShowDialogAsync<InteractionsInputDialog>(viewModel, new DialogParameters { Title = "Artifact" });
        var cut = getCut();

        cut.WaitForAssertion(() =>
        {
            var indicators = cut.FindAll(".input-label-required");
            if (required)
            {
                var indicator = Assert.ContainsSingle(indicators);
                Assert.AreEqual("img", indicator.GetAttribute("role"));
                Assert.AreEqual("A value is required.", indicator.GetAttribute("aria-label"));
                Assert.IsNull(indicator.GetAttribute("aria-hidden"));
            }
            else
            {
                Assert.IsEmpty(indicators);
            }

            if (inputType == InputType.File)
            {
                var browseButton = cut.Find("fluent-button[aria-label='Artifact']");
                var description = cut.Find(".input-description");
                var expectedDescriptionIds = required ? $"{indicators[0].Id} {description.Id}" : description.Id;
                Assert.AreEqual(expectedDescriptionIds, browseButton.GetAttribute("aria-describedby"));
            }
        });
    }

    [TestMethod]
    [DataRow(InputType.Text, false)]
    [DataRow(InputType.SecretText, false)]
    [DataRow(InputType.Choice, false)]
    [DataRow(InputType.Choice, true)]
    [DataRow(InputType.Number, false)]
    [DataRow(InputType.File, false)]
    public async Task Render_RequiredInput_ShowsSingleErrorBeforeDescription(InputType inputType, bool allowCustomChoice)
    {
        var getCut = SetUpDialog(out var dialogService);
        var interaction = new WatchInteractionsResponseUpdate
        {
            InteractionId = 1,
            InputsDialog = new InteractionInputsDialog()
        };
        foreach (var disabled in new[] { false, true })
        {
            interaction.InputsDialog.InputItems.Add(new InteractionInput
            {
                Name = disabled ? "disabled" : "enabled",
                Label = disabled ? "Disabled input" : "Enabled input",
                Description = "Input description",
                InputType = inputType,
                AllowCustomChoice = allowCustomChoice,
                Placeholder = "Enter a value",
                Required = true,
                Disabled = disabled
            });
        }
        var submitCount = 0;
        var viewModel = new InteractionsInputsDialogViewModel
        {
            Interaction = interaction,
            Message = string.Empty,
            DashboardClient = new TestDashboardClient(),
            OnSubmitCallback = (_, _) =>
            {
                submitCount++;
                return Task.CompletedTask;
            }
        };

        await dialogService.ShowDialogAsync<InteractionsInputDialog>(viewModel, new DialogParameters { Title = "Required inputs" });
        var cut = getCut();
        await cut.Find("form").SubmitAsync();

        Assert.AreEqual(0, submitCount);
        Assert.AreEqual(2, cut.FindComponent<EditForm>().Instance.EditContext!.GetValidationMessages().Count());
        var fields = cut.FindComponents<InteractionInputField>();
        Assert.AreEqual(2, fields.Count);
        foreach (var field in fields)
        {
            AssertEx.Collection(field.FindAll(".validation-message, .fluent-validation-message, .input-description"),
                message => Assert.AreEqual($"{field.Instance.InputViewModel.Input.Label} is required.", message.TextContent.Trim()),
                description => Assert.AreEqual("Input description", description.TextContent.Trim()));
            if (inputType != InputType.File)
            {
                var fluentField = Assert.ContainsSingle(field.FindAll("fluent-field"));
                Assert.Contains("invalid", fluentField.ClassList);
                Assert.AreEqual(field.Instance.ForId, field.Find("fluent-field > [slot='input']").Id);
            }
        }
    }

    [TestMethod]
    [DataRow(InputType.Text)]
    [DataRow(InputType.SecretText)]
    public async Task Render_RequiredTextInput_ValidatesOnEditsAndSubmit(InputType inputType)
    {
        var getCut = SetUpDialog(out var dialogService);
        var interaction = new WatchInteractionsResponseUpdate
        {
            InteractionId = 1,
            InputsDialog = new InteractionInputsDialog()
        };
        interaction.InputsDialog.InputItems.Add(new InteractionInput
        {
            Name = "name",
            Label = "Name",
            Description = "Enter your name.",
            InputType = inputType,
            Required = true,
            UpdateStateOnChange = true
        });
        var submitCount = 0;
        var viewModel = new InteractionsInputsDialogViewModel
        {
            Interaction = interaction,
            Message = string.Empty,
            DashboardClient = new TestDashboardClient(),
            OnSubmitCallback = (_, _) =>
            {
                submitCount++;
                return Task.CompletedTask;
            }
        };

        await dialogService.ShowDialogAsync<InteractionsInputDialog>(viewModel, new DialogParameters { Title = "Required input" });
        var cut = getCut();
        Assert.IsEmpty(cut.FindAll(".fluent-validation-message"));

        await cut.Find("fluent-text-input").FocusInAsync(new());
        await cut.Find("fluent-text-input").FocusOutAsync(new());
        Assert.IsEmpty(cut.FindAll(".fluent-validation-message"));
        Assert.IsEmpty(cut.FindAll("fluent-field.invalid"));
        Assert.AreEqual(string.Empty, cut.Find("fluent-field").TextContent.Trim());
        Assert.AreEqual(0, submitCount);

        await cut.Find("form").SubmitAsync();
        AssertValidationError();
        Assert.AreEqual(0, submitCount);

        await cut.Find("fluent-text-input").FocusInAsync(new());
        await cut.Find("fluent-text-input").TriggerEventAsync("ontextimmediate", new ChangeEventArgs { Value = "Alex" });
        await cut.Find("fluent-text-input").FocusOutAsync(new());
        Assert.IsEmpty(cut.FindAll(".fluent-validation-message"));
        Assert.IsEmpty(cut.FindAll("fluent-field.invalid"));
        Assert.AreEqual(1, submitCount);

        var update = viewModel.Interaction.Clone();
        update.InputsDialog.InputItems[0].ValidationErrors.Add("This name is unavailable.");
        await cut.InvokeAsync(() => viewModel.UpdateInteractionAsync(update));
        await cut.Find("fluent-text-input").FocusInAsync(new());
        await cut.Find("fluent-text-input").FocusOutAsync(new());
        Assert.AreEqual("This name is unavailable.", Assert.ContainsSingle(cut.FindAll(".fluent-validation-message")).TextContent.Trim());
        Assert.ContainsSingle(cut.FindAll("fluent-field.invalid"));
        Assert.AreEqual(1, submitCount);

        await cut.Find("fluent-text-input").FocusInAsync(new());
        await cut.Find("fluent-text-input").TriggerEventAsync("ontextimmediate", new ChangeEventArgs { Value = "" });
        AssertValidationError();
        Assert.AreEqual(2, submitCount);

        void AssertValidationError()
        {
            Assert.AreEqual("Name is required.", Assert.ContainsSingle(cut.FindAll(".fluent-validation-message")).TextContent.Trim());
            var field = Assert.ContainsSingle(cut.FindAll("fluent-field.invalid"));
            Assert.AreEqual("Name is required.", field.TextContent.Trim());
        }
    }

    [TestMethod]
    public async Task Render_FileUsesFallbackPlaceholderAndScopedBrowseLabel()
    {
        var getCut = SetUpDialog(out var dialogService);
        var interaction = new WatchInteractionsResponseUpdate
        {
            InteractionId = 1,
            InputsDialog = new InteractionInputsDialog()
        };
        interaction.InputsDialog.InputItems.Add(new InteractionInput
        {
            Name = "artifact",
            Label = "Artifact",
            InputType = InputType.File,
            Placeholder = string.Empty
        });
        var viewModel = new InteractionsInputsDialogViewModel
        {
            Interaction = interaction,
            Message = string.Empty,
            DashboardClient = new TestDashboardClient(),
            OnSubmitCallback = (_, _) => Task.CompletedTask
        };

        await dialogService.ShowDialogAsync<InteractionsInputDialog>(viewModel, new DialogParameters
        {
            Title = "Upload"
        });
        var cut = getCut();

        cut.WaitForAssertion(() =>
        {
            var browseButton = cut.Find("fluent-button[aria-label='Artifact']");
            Assert.IsNotNull(browseButton.Id);
            Assert.EndsWith("-FileUploadButton", browseButton.Id);
        });
    }

    [TestMethod]
    public async Task Render_SecretRevealButton_IsKeyboardFocusable()
    {
        var getCut = SetUpDialog(out var dialogService);

        await dialogService.ShowDialogAsync<InteractionsInputDialog>(CreateSecretTextViewModel(), new DialogParameters
        {
            Title = "Credentials"
        });
        var cut = getCut();

        cut.WaitForAssertion(() =>
        {
            var revealButton = cut.Find(".secret-text-toggle-button");
            Assert.IsNull(revealButton.GetAttribute("tabindex"));
            Assert.Contains("aspire-icon-button", revealButton.ClassList);
            Assert.Contains("aspire-input", cut.Find("fluent-field").ClassList);
        });
    }

    [TestMethod]
    [DataRow(InputType.SecretText, true, false)]
    [DataRow(InputType.SecretText, false, true)]
    [DataRow(InputType.SecretText, true, true)]
    [DataRow(InputType.File, true, false)]
    [DataRow(InputType.File, false, true)]
    [DataRow(InputType.File, true, true)]
    public async Task Render_DisabledInput_UpdatesAuxiliaryControls(InputType inputType, bool disabled, bool loading)
    {
        var getCut = SetUpDialog(out var dialogService);
        var interaction = new WatchInteractionsResponseUpdate
        {
            InteractionId = 1,
            InputsDialog = new InteractionInputsDialog()
        };
        interaction.InputsDialog.InputItems.Add(new InteractionInput
        {
            Name = "input",
            Label = "Input",
            InputType = inputType
        });
        var viewModel = new InteractionsInputsDialogViewModel
        {
            Interaction = interaction,
            Message = string.Empty,
            DashboardClient = new TestDashboardClient(),
            OnSubmitCallback = (_, _) => Task.CompletedTask
        };

        await dialogService.ShowDialogAsync<InteractionsInputDialog>(viewModel, new DialogParameters { Title = "Input state" });
        var cut = getCut();
        AssertInputState(expectedDisabled: false);

        var update = viewModel.Interaction.Clone();
        update.InputsDialog.InputItems[0].Disabled = disabled;
        update.InputsDialog.InputItems[0].Loading = loading;
        await cut.InvokeAsync(() => viewModel.UpdateInteractionAsync(update));
        AssertInputState(expectedDisabled: true);

        update = viewModel.Interaction.Clone();
        update.InputsDialog.InputItems[0].Disabled = false;
        update.InputsDialog.InputItems[0].Loading = false;
        await cut.InvokeAsync(() => viewModel.UpdateInteractionAsync(update));
        AssertInputState(expectedDisabled: false);

        void AssertInputState(bool expectedDisabled)
        {
            if (inputType == InputType.SecretText)
            {
                Assert.AreEqual(expectedDisabled, cut.Find("fluent-text-input").HasAttribute("disabled"));
                Assert.AreEqual(expectedDisabled ? 0 : 1, cut.FindAll(".secret-text-toggle-button").Count);
                Assert.AreEqual(!expectedDisabled, cut.Find("fluent-text-input").HasAttribute("data-aspire-secret-input"));
            }
            else
            {
                Assert.AreEqual(expectedDisabled, cut.FindComponent<FluentInputFile>().Instance.Disabled);
                Assert.AreEqual(expectedDisabled, cut.Find("input[type='file']").HasAttribute("disabled"));
                Assert.AreEqual(expectedDisabled, cut.Find("fluent-button[aria-label='Input']").HasAttribute("disabled"));
            }
        }
    }

    [TestMethod]
    public async Task Render_ActionButtons_DisplaySpecifiedText()
    {
        var getCut = SetUpDialog(out var dialogService);

        await dialogService.ShowDialogAsync<InteractionsInputDialog>(CreateSecretTextViewModel(), new DialogParameters
        {
            Title = "Credentials",
            PrimaryAction = "Continue",
            SecondaryAction = "Go back",
            UseCustomFooter = true
        });
        var cut = getCut();

        cut.WaitForAssertion(() =>
        {
            var buttons = cut.FindAll("fluent-dialog-body [slot='action'] footer fluent-button");
            AssertEx.Collection(
                buttons,
                button =>
                {
                    Assert.AreEqual("Continue", button.TextContent.Trim());
                    Assert.Contains("aspire-button", button.ClassList);
                },
                button =>
                {
                    Assert.AreEqual("Go back", button.TextContent.Trim());
                    Assert.Contains("aspire-button", button.ClassList);
                });

            Assert.IsEmpty(cut.FindAll("fluent-dialog-body + footer"));
        });
    }

    [TestMethod]
    public async Task Render_CustomChoiceTypingFiltersAndHighlightsOptions()
    {
        var getCut = SetUpDialog(out var dialogService);
        var viewModel = CreateChoiceViewModel(allowCustomChoice: true);

        await dialogService.ShowDialogAsync<InteractionsInputDialog>(viewModel, new DialogParameters
        {
            Title = "Choose a color"
        });
        var cut = getCut();
        var combobox = cut.Find("fluent-dropdown[type='combobox']");

        await combobox.TriggerEventAsync("ontextimmediate", new ChangeEventArgs { Value = "blu" });

        Assert.AreEqual("blu", viewModel.Inputs[0].Value);
        var option = Assert.ContainsSingle(combobox.QuerySelectorAll("fluent-option:not([freeform])"));
        Assert.AreEqual("Blue", option.GetAttribute("text"));
        Assert.AreEqual("Blu", Assert.ContainsSingle(option.QuerySelectorAll("mark")).TextContent);

        var component = Assert.ContainsSingle(cut.FindComponents<FluentCombobox<SelectViewModel<string>, string>>());
        Assert.IsTrue(component.Instance.Immediate);
        Assert.AreEqual(FluentUIExtensions.InputDelay, component.Instance.ImmediateDelay);
        Assert.IsNull(component.Instance.OptionText!(null));
        await component.InvokeAsync(() => component.Instance.SelectedItemsChanged.InvokeAsync([]));
        Assert.AreEqual("blu", viewModel.Inputs[0].Value);
    }

    [TestMethod]
    [DataRow("", "custom value")]
    [DataRow("blue", "blu")]
    [DataRow("blue", "")]
    public async Task Render_CustomChoiceTypingThenLosingFocus_PreservesValue(string initialValue, string typedValue)
    {
        var getCut = SetUpDialog(out var dialogService);
        var viewModel = CreateChoiceViewModel(allowCustomChoice: true, initialValue);

        await dialogService.ShowDialogAsync<InteractionsInputDialog>(viewModel, new DialogParameters { Title = "Choose a color" });
        var cut = getCut();

        Assert.ContainsSingle(cut.FindAll("fluent-dropdown[type='combobox'] fluent-option[freeform] output"));
        await cut.Find("fluent-dropdown[type='combobox']").FocusInAsync(new());
        await cut.Find("fluent-dropdown[type='combobox']").TriggerEventAsync("ontextimmediate", new ChangeEventArgs { Value = typedValue });
        await cut.Find("fluent-dropdown[type='combobox']").TriggerEventAsync("ondropdownchange", new DropdownEventArgs { SelectedOptions = "", FreeformValue = typedValue });
        await cut.Find("fluent-dropdown[type='combobox']").FocusOutAsync(new());

        Assert.AreEqual(typedValue, viewModel.Inputs[0].Value);
        var component = cut.FindComponent<FluentCombobox<SelectViewModel<string>, string>>();
        Assert.AreEqual(typedValue, component.Instance.ImmediateText);
        Assert.AreEqual(typedValue, Assert.ContainsSingle(component.Instance.SelectedItems).Name);
    }

    [TestMethod]
    public async Task Render_CustomChoiceSelectingOption_PreservesKeyAndNotifiesOnce()
    {
        var getCut = SetUpDialog(out var dialogService);
        var updates = new List<(string Value, bool UpdateState)>();
        var viewModel = CreateChoiceViewModel(allowCustomChoice: true, onSubmit: (interaction, updateState) =>
        {
            updates.Add((interaction.InputsDialog.InputItems[0].Value, updateState));
            return Task.CompletedTask;
        });
        viewModel.Inputs[0].UpdateStateOnChange = true;

        await dialogService.ShowDialogAsync<InteractionsInputDialog>(viewModel, new DialogParameters { Title = "Choose a color" });
        var cut = getCut();
        var optionId = cut.Find("fluent-option[text='Blue']").Id;

        await cut.Find("fluent-dropdown[type='combobox']").FocusInAsync(new());
        await cut.Find("fluent-dropdown[type='combobox']").TriggerEventAsync("ondropdownchange", new DropdownEventArgs { SelectedOptions = optionId });
        await cut.Find("fluent-dropdown[type='combobox']").FocusOutAsync(new());

        Assert.AreEqual("blue", viewModel.Inputs[0].Value);
        Assert.AreEqual("Blue", cut.FindComponent<FluentCombobox<SelectViewModel<string>, string>>().Instance.ImmediateText);
        Assert.AreEqual(("blue", true), Assert.ContainsSingle(updates));
    }

    [TestMethod]
    public async Task Render_CustomChoiceTyping_ValidatesAndSubmitsValue()
    {
        var getCut = SetUpDialog(out var dialogService);
        var updates = new List<(string Value, bool UpdateState)>();
        var viewModel = CreateChoiceViewModel(allowCustomChoice: true, onSubmit: (interaction, updateState) =>
        {
            updates.Add((interaction.InputsDialog.InputItems[0].Value, updateState));
            return Task.CompletedTask;
        });
        viewModel.Inputs[0].Required = true;
        viewModel.Inputs[0].UpdateStateOnChange = true;

        await dialogService.ShowDialogAsync<InteractionsInputDialog>(viewModel, new DialogParameters { Title = "Choose a color" });
        var cut = getCut();
        var editContext = cut.FindComponent<EditForm>().Instance.EditContext!;

        await cut.Find("form").SubmitAsync();
        Assert.AreEqual("Color is required.", Assert.ContainsSingle(editContext.GetValidationMessages()));
        Assert.AreEqual("Color is required.", Assert.ContainsSingle(cut.FindAll(".validation-message, .fluent-validation-message")).TextContent.Trim());
        Assert.ContainsSingle(cut.FindAll("fluent-field.invalid"));
        Assert.IsEmpty(updates);

        await cut.Find("fluent-dropdown[type='combobox']").FocusInAsync(new());
        await cut.Find("fluent-dropdown[type='combobox']").TriggerEventAsync("ontextimmediate", new ChangeEventArgs { Value = "purple" });
        await cut.Find("fluent-dropdown[type='combobox']").TriggerEventAsync("ondropdownchange", new DropdownEventArgs { SelectedOptions = "" });
        await cut.Find("fluent-dropdown[type='combobox']").FocusOutAsync(new());

        Assert.IsEmpty(editContext.GetValidationMessages());
        Assert.IsEmpty(cut.FindAll(".validation-message, .fluent-validation-message"));
        Assert.IsEmpty(cut.FindAll("fluent-field.invalid"));
        Assert.AreEqual(("purple", true), Assert.ContainsSingle(updates));

        await cut.Find("form").SubmitAsync();

        Assert.AreSequenceEqual(new[] { ("purple", true), ("purple", false) }, updates);

        await cut.Find("fluent-dropdown[type='combobox']").TriggerEventAsync("ontextimmediate", new ChangeEventArgs { Value = "" });
        await cut.Find("form").SubmitAsync();

        Assert.AreEqual("Color is required.", Assert.ContainsSingle(editContext.GetValidationMessages()));
        Assert.AreEqual("Color is required.", Assert.ContainsSingle(cut.FindAll(".validation-message, .fluent-validation-message")).TextContent.Trim());
        Assert.ContainsSingle(cut.FindAll("fluent-field.invalid"));
        Assert.AreSequenceEqual(new[] { ("purple", true), ("purple", false), ("", true) }, updates);
    }

    [TestMethod]
    public async Task Render_CustomChoiceServerUpdate_PreservesKeyAndValidationErrors()
    {
        var getCut = SetUpDialog(out var dialogService);
        var updates = new List<string>();
        var viewModel = CreateChoiceViewModel(allowCustomChoice: true, "red", onSubmit: (interaction, _) =>
        {
            updates.Add(interaction.InputsDialog.InputItems[0].Value);
            return Task.CompletedTask;
        });
        viewModel.Inputs[0].UpdateStateOnChange = true;
        viewModel.Inputs[0].Loading = true;

        await dialogService.ShowDialogAsync<InteractionsInputDialog>(viewModel, new DialogParameters { Title = "Choose a color" });
        var cut = getCut();

        var update = viewModel.Interaction.Clone();
        update.InputsDialog.InputItems[0].Loading = false;
        update.InputsDialog.InputItems[0].Value = "blue";
        update.InputsDialog.InputItems[0].ValidationErrors.Add("Choose another color.");
        await cut.InvokeAsync(() => viewModel.UpdateInteractionAsync(update));

        var component = cut.FindComponent<FluentCombobox<SelectViewModel<string>, string>>();
        Assert.AreEqual("blue", viewModel.Inputs[0].Value);
        Assert.AreEqual("blue", Assert.ContainsSingle(component.Instance.SelectedItems).Id);
        Assert.AreEqual("Blue", component.Instance.ImmediateText);
        Assert.AreEqual("Choose another color.", Assert.ContainsSingle(cut.FindComponent<EditForm>().Instance.EditContext!.GetValidationMessages()));
        Assert.IsEmpty(updates);
    }

    [TestMethod]
    [DataRow("blue", "Blue")]
    [DataRow("purple", "purple")]
    public async Task Render_CustomChoiceExistingValueInitializesText(string value, string expectedText)
    {
        var getCut = SetUpDialog(out var dialogService);
        var viewModel = CreateChoiceViewModel(allowCustomChoice: true, value);

        await dialogService.ShowDialogAsync<InteractionsInputDialog>(viewModel, new DialogParameters
        {
            Title = "Choose a color"
        });
        var cut = getCut();

        var component = Assert.ContainsSingle(cut.FindComponents<FluentCombobox<SelectViewModel<string>, string>>());
        Assert.AreEqual(value, Assert.ContainsSingle(component.Instance.SelectedItems).Id);
        Assert.AreEqual(value, viewModel.Inputs[0].Value);
        Assert.AreEqual(expectedText, component.Instance.ImmediateText);
        Assert.Contains(invocation =>
            invocation.Identifier == "Microsoft.FluentUI.Blazor.Components.Select.Initialize" &&
            invocation.Arguments.Count == 2 &&
            Equals(invocation.Arguments[1], expectedText), JSInterop.Invocations);
    }

    [TestMethod]
    public async Task Render_ChoiceCallbacksAcceptNullOption()
    {
        var getCut = SetUpDialog(out var dialogService);

        var viewModel = CreateChoiceViewModel(allowCustomChoice: false);
        await dialogService.ShowDialogAsync<InteractionsInputDialog>(viewModel, new DialogParameters
        {
            Title = "Choose a color"
        });
        var cut = getCut();

        var component = Assert.ContainsSingle(cut.FindComponents<FluentSelect<SelectViewModel<string>, string>>());
        Assert.IsNull(component.Instance.OptionValue!(null));
        Assert.IsNull(component.Instance.OptionText!(null));
        await component.InvokeAsync(() => component.Instance.ValueChanged.InvokeAsync(null));
        Assert.AreEqual(string.Empty, viewModel.Inputs[0].Value);
    }

    // https://github.com/microsoft/aspire/issues/18663
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Render_FileInputAfterUpload_BrowseButtonRemainsAvailableToReplaceFiles(bool allowMultipleFiles)
    {
        var getCut = SetUpDialog(out var dialogService);
        var dashboardClient = new TestDashboardClient();
        var interaction = new WatchInteractionsResponseUpdate
        {
            InteractionId = 1,
            InputsDialog = new InteractionInputsDialog()
        };
        interaction.InputsDialog.InputItems.Add(new InteractionInput
        {
            Name = "artifact",
            Label = "Artifact",
            InputType = InputType.File,
            AllowMultipleFiles = allowMultipleFiles,
            Placeholder = "Browse files"
        });
        var viewModel = new InteractionsInputsDialogViewModel
        {
            Interaction = interaction,
            Message = string.Empty,
            DashboardClient = dashboardClient,
            OnSubmitCallback = (_, _) => Task.CompletedTask
        };
        await dialogService.ShowDialogAsync<InteractionsInputDialog>(viewModel, new DialogParameters
        {
            Title = "Upload"
        });
        var cut = getCut();
        var inputFile = cut.FindComponent<FluentInputFile>();

        await cut.InvokeAsync(() => inputFile.Instance.OnInputFileChange.InvokeAsync(new InputFileChangeEventArgs([new TestBrowserFile("first.txt")])));

        cut.WaitForAssertion(() =>
        {
            var uploadedFile = Assert.ContainsSingle(cut.FindAll(".uploaded-file-container"));
            Assert.Contains("first.txt", uploadedFile.TextContent, StringComparison.Ordinal);

            // FluentInputFile opens the file picker from its anchor, so the anchor must stay rendered after an upload.
            var browseButton = cut.Find("fluent-button[aria-label='Artifact']");
            Assert.AreEqual(inputFile.Instance.AnchorId, browseButton.Id);
            Assert.Contains("Browse files", browseButton.TextContent, StringComparison.Ordinal);
            Assert.IsEmpty(dashboardClient.ClearedFileInputs);
        });

        await cut.InvokeAsync(() => inputFile.Instance.OnInputFileChange.InvokeAsync(new InputFileChangeEventArgs([new TestBrowserFile("second.txt")])));

        cut.WaitForAssertion(() =>
        {
            var uploadedFile = Assert.ContainsSingle(cut.FindAll(".uploaded-file-container"));
            Assert.Contains("second.txt", uploadedFile.TextContent, StringComparison.Ordinal);
            Assert.ContainsSingle(cut.FindAll("fluent-button[aria-label='Artifact']"));
            AssertEx.Collection(
                dashboardClient.ClearedFileInputs,
                clearedInput => Assert.AreEqual((1, "artifact"), clearedInput));
        });
    }

    [TestMethod]
    public async Task Render_ControllingChoiceChangedDuringFileReplacement_SendsUpdateWithReplacementId()
    {
        var getCut = SetUpDialog(out var dialogService);
        var replacementStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var replacement = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dashboardClient = new TestDashboardClient
        {
            OnUploadFileAsync = name =>
            {
                if (name == "first.txt")
                {
                    return Task.FromResult("first-id");
                }

                replacementStarted.SetResult();
                return replacement.Task;
            }
        };
        var updates = new List<(string Choice, string File, bool UpdateState)>();
        var interaction = CreateChoiceViewModel(allowCustomChoice: true).Interaction;
        interaction.InputsDialog.InputItems[0].UpdateStateOnChange = true;
        interaction.InputsDialog.InputItems.Add(new InteractionInput { Name = "file", Label = "File", InputType = InputType.File });
        await dialogService.ShowDialogAsync<InteractionsInputDialog>(new InteractionsInputsDialogViewModel
        {
            Interaction = interaction,
            Message = string.Empty,
            DashboardClient = dashboardClient,
            OnSubmitCallback = (request, update) =>
            {
                var inputs = request.InputsDialog.InputItems;
                updates.Add((inputs[0].Value, inputs[1].Value, update));
                return Task.CompletedTask;
            }
        }, new DialogParameters { Title = "Upload" });
        var cut = getCut();
        var fileInput = cut.FindComponent<FluentInputFile>().Instance;
        await cut.InvokeAsync(() => fileInput.OnInputFileChange.InvokeAsync(new InputFileChangeEventArgs([new TestBrowserFile("first.txt")])));
        var upload = cut.InvokeAsync(() => fileInput.OnInputFileChange.InvokeAsync(new InputFileChangeEventArgs([new TestBrowserFile("replacement.txt")])));

        try
        {
            await replacementStarted.Task.WaitAsync(DefaultWaitTimeout);
            Assert.AreEqual((1, "file"), Assert.ContainsSingle(dashboardClient.ClearedFileInputs));
            var optionId = cut.Find("fluent-option[text='Blue']").Id;
            await cut.Find("fluent-dropdown[type='combobox']").FocusInAsync(new());
            await cut.Find("fluent-dropdown[type='combobox']").TriggerEventAsync("ondropdownchange", new DropdownEventArgs { SelectedOptions = optionId });
            await cut.Find("fluent-dropdown[type='combobox']").FocusOutAsync(new());
            Assert.IsEmpty(updates);
        }
        finally
        {
            replacement.SetResult("replacement-id");
        }
        await upload;

        Assert.AreEqual(("blue", """[{"Id":"replacement-id","Name":"replacement.txt"}]""", true), Assert.ContainsSingle(updates));
    }

    [TestMethod]
    [DataRow(InteractionHelpers.MaxFileCount, true)]
    [DataRow(InteractionHelpers.MaxFileCount + 1, false)]
    public async Task Render_MultipleFileSelection_ValidatesMaximumFileCount(int fileCount, bool expectedAccepted)
    {
        var getCut = SetUpDialog(out var dialogService);
        var interaction = new WatchInteractionsResponseUpdate
        {
            InteractionId = 1,
            InputsDialog = new InteractionInputsDialog()
        };
        interaction.InputsDialog.InputItems.Add(new InteractionInput
        {
            Name = "artifacts",
            Label = "Artifacts",
            InputType = InputType.File,
            AllowMultipleFiles = true
        });
        var viewModel = new InteractionsInputsDialogViewModel
        {
            Interaction = interaction,
            Message = string.Empty,
            DashboardClient = new TestDashboardClient(),
            OnSubmitCallback = (_, _) => Task.CompletedTask
        };
        await dialogService.ShowDialogAsync<InteractionsInputDialog>(viewModel, new DialogParameters
        {
            Title = "Upload"
        });
        var cut = getCut();
        var files = Enumerable.Range(0, fileCount)
            .Select(i => (IBrowserFile)new TestBrowserFile($"file-{i}.txt"))
            .ToArray();
        var inputFile = cut.FindComponent<FluentInputFile>();
        var args = new InputFileChangeEventArgs(files);

        if (expectedAccepted)
        {
            await cut.InvokeAsync(() => inputFile.Instance.OnInputFileChange.InvokeAsync(args));

            cut.WaitForAssertion(() => Assert.AreEqual(fileCount, cut.FindAll(".uploaded-file-container").Count));
        }
        else
        {
            var exception = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                () => cut.InvokeAsync(() => inputFile.Instance.OnInputFileChange.InvokeAsync(args)));

            Assert.Contains(InteractionHelpers.MaxFileCount.ToString(), exception.Message, StringComparison.Ordinal);
        }
    }

    private Func<IRenderedComponent<IComponent>> SetUpDialog(out DashboardDialogService dialogService)
    {
        FluentUISetupHelpers.SetupFluentInputLabel(this);
        FluentUISetupHelpers.SetupFluentTextField(this);
        FluentUISetupHelpers.SetupFluentInputFile(this);
        FluentUISetupHelpers.SetupFluentList(this);
        FluentUISetupHelpers.SetupFluentCombobox(this);

        var module = JSInterop.SetupModule("./Components/Dialogs/InteractionsInputDialog.razor.js");
        module.SetupVoid("togglePasswordVisibility", _ => true);

        return InteractionsSetupHelpers.SetupDialog<InteractionsInputDialog, InteractionsInputsDialogViewModel>(this, p => p.Content, out dialogService);
    }

    private static InteractionsInputsDialogViewModel CreateSecretTextViewModel()
    {
        var interaction = new WatchInteractionsResponseUpdate
        {
            InteractionId = 1,
            InputsDialog = new InteractionInputsDialog()
        };
        interaction.InputsDialog.InputItems.Add(new InteractionInput
        {
            Name = "password",
            Label = "Password",
            InputType = InputType.SecretText
        });

        return new InteractionsInputsDialogViewModel
        {
            Interaction = interaction,
            Message = string.Empty,
            DashboardClient = new TestDashboardClient(),
            OnSubmitCallback = (_, _) => Task.CompletedTask
        };
    }

    private static InteractionsInputsDialogViewModel CreateChoiceViewModel(bool allowCustomChoice, string value = "", Func<WatchInteractionsResponseUpdate, bool, Task>? onSubmit = null)
    {
        var interaction = new WatchInteractionsResponseUpdate
        {
            InteractionId = 1,
            InputsDialog = new InteractionInputsDialog()
        };
        var input = new InteractionInput
        {
            Name = "color",
            Label = "Color",
            InputType = InputType.Choice,
            AllowCustomChoice = allowCustomChoice,
            Value = value
        };
        input.Options.Add("red", "Red");
        input.Options.Add("blue", "Blue");
        interaction.InputsDialog.InputItems.Add(input);

        return new InteractionsInputsDialogViewModel
        {
            Interaction = interaction,
            Message = string.Empty,
            DashboardClient = new TestDashboardClient(),
            OnSubmitCallback = onSubmit ?? ((_, _) => Task.CompletedTask)
        };
    }
}
