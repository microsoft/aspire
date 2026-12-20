// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Components.Controls;
using Aspire.Dashboard.Components.Dialogs;
using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Model.Otlp;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.FluentUI.AspNetCore.Components;

namespace Aspire.Dashboard.Components.Tests.Dialogs;

[TestClass]
public class FilterDialogTests : DashboardTestContext
{
    [TestMethod]
    [DataRow(1023, true)]
    [DataRow(1024, true)]
    [DataRow(1025, false)]
    public async Task Validate_StringFilter_EnforcesMaximumLength(int length, bool isValid)
    {
        SetupFilterDialogServices();

        var cut = Render<FilterDialog>(builder => builder.Add(component => component.Content,
            CreateContent(new FieldTelemetryFilter
            {
                Field = KnownTraceFields.NameField,
                Condition = FilterCondition.Contains,
                Value = new string('a', length)
            })));

        await cut.InvokeAsync(async () => Assert.AreEqual(isValid, await cut.Instance.EditContext.ValidateAsync()));
        var messages = cut.Instance.EditContext.GetValidationMessages();
        Assert.AreSequenceEqual(isValid ? [] : new[] { string.Format(System.Globalization.CultureInfo.CurrentCulture, Aspire.Dashboard.Resources.Dialogs.FieldTooLong, nameof(FilterDialogFormModel.Value), 1024) }, messages);
    }

    [TestMethod]
    public void Render_DurationFilter_UsesNumericInputAndNumericConditions()
    {
        SetupFilterDialogServices();

        var cut = Render<FilterDialog>(builder =>
        {
            builder.Add(p => p.Content, CreateContent(new FieldTelemetryFilter
            {
                Field = KnownTraceFields.DurationField,
                Condition = FilterCondition.GreaterThanOrEqual,
                Value = "50"
            }));
        });

        Assert.AreEqual("aspire-input", Assert.ContainsSingle(cut.FindComponents<FluentNumberInput<int?>>()).Instance.Class);
        Assert.DoesNotContain("fluent-combobox", cut.Markup);

        var conditionSelect = Assert.ContainsSingle(cut.FindComponents<FluentSelect<SelectViewModel<FilterCondition>, SelectViewModel<FilterCondition>>>());
        AssertEx.Collection(conditionSelect.Instance.Items!,
            item => Assert.AreEqual(FilterCondition.Equals, item.Id),
            item => Assert.AreEqual(FilterCondition.NotEqual, item.Id),
            item => Assert.AreEqual(FilterCondition.GreaterThanOrEqual, item.Id),
            item => Assert.AreEqual(FilterCondition.GreaterThan, item.Id),
            item => Assert.AreEqual(FilterCondition.LessThanOrEqual, item.Id),
            item => Assert.AreEqual(FilterCondition.LessThan, item.Id));
    }

    [TestMethod]
    [DataRow("50", 50)]
    [DataRow("50.5", null)]
    public void Render_DurationFilter_DisplaysOnlyIntegerValues(string value, int? expectedValue)
    {
        SetupFilterDialogServices();

        var cut = Render<FilterDialog>(builder =>
        {
            builder.Add(p => p.Content, CreateContent(new FieldTelemetryFilter
            {
                Field = KnownTraceFields.DurationField,
                Condition = FilterCondition.GreaterThanOrEqual,
                Value = value
            }));
        });

        Assert.AreEqual(expectedValue, Assert.ContainsSingle(cut.FindComponents<FluentNumberInput<int?>>()).Instance.Value);
    }

    [TestMethod]
    public void Render_StringFilter_UsesComboboxAndStringConditions()
    {
        SetupFilterDialogServices();

        var cut = Render<FilterDialog>(builder =>
        {
            builder.Add(p => p.Content, CreateContent(new FieldTelemetryFilter
            {
                Field = KnownTraceFields.NameField,
                Condition = FilterCondition.Contains,
                Value = "request"
            }));
        });

        Assert.IsEmpty(cut.FindComponents<FluentNumberInput<double?>>());
        Assert.Contains("fluent-dropdown", cut.Markup);
        Assert.AreEqual("request", Assert.IsExactInstanceOfType<FilterDialogFormModel>(cut.Instance.EditContext.Model).Value);

        var valueOption = cut.Find("fluent-option[text='request']");
        var countBadge = Assert.ContainsSingle(valueOption.QuerySelectorAll(":scope > fluent-badge[slot='description']"));
        Assert.AreSame(countBadge, valueOption.LastElementChild);
        Assert.ContainsSingle(countBadge.QuerySelectorAll("[data-filtercount='1']"));

        var parameterSelect = Assert.ContainsSingle(cut.FindComponents<FluentSelect<SelectViewModel<string>, SelectViewModel<string>>>());
        Assert.IsNull(parameterSelect.Instance.OptionText!(null));
        Assert.IsFalse(parameterSelect.Instance.OptionDisabled!(null));

        var conditionSelect = Assert.ContainsSingle(cut.FindComponents<FluentSelect<SelectViewModel<FilterCondition>, SelectViewModel<FilterCondition>>>());
        Assert.IsNull(conditionSelect.Instance.OptionText!(null));
        AssertEx.Collection(conditionSelect.Instance.Items!,
            item => Assert.AreEqual(FilterCondition.Equals, item.Id),
            item => Assert.AreEqual(FilterCondition.Contains, item.Id),
            item => Assert.AreEqual(FilterCondition.NotEqual, item.Id),
            item => Assert.AreEqual(FilterCondition.NotContains, item.Id));
    }

    [TestMethod]
    public void Render_StringFilter_EmptyFieldValueIsNotDisplayed()
    {
        SetupFilterDialogServices();
        var content = new FilterDialogViewModel
        {
            Filter = new FieldTelemetryFilter
            {
                Field = KnownTraceFields.TraceIdField,
                Condition = FilterCondition.Contains,
                Value = ""
            },
            KnownKeys = [KnownTraceFields.TraceIdField],
            GetPropertyKeysAsync = static _ => Task.FromResult<List<string>>([]),
            GetFieldValuesAsync = static (_, _) => Task.FromResult(new Dictionary<string, int>
            {
                [""] = 3,
                ["trace-id"] = 2
            })
        };

        var cut = Render<FilterDialog>(builder => builder.Add(p => p.Content, content));

        var option = Assert.ContainsSingle(cut.Find("fluent-dropdown[type='combobox']").QuerySelectorAll("fluent-option:not([freeform])"));
        Assert.AreEqual("trace-id", option.GetAttribute("text"));
        Assert.ContainsSingle(option.QuerySelectorAll("[data-filtercount='2']"));
    }

    [TestMethod]
    public async Task Render_PropertyKeysLoading_DisablesParameterSelectAndDisplaysProgressRing()
    {
        SetupFilterDialogServices();
        var loadingStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var propertyKeys = new TaskCompletionSource<List<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var content = CreateContent(new FieldTelemetryFilter
        {
            Field = KnownTraceFields.NameField,
            Condition = FilterCondition.Contains,
            Value = "request"
        });
        content = new FilterDialogViewModel
        {
            Filter = content.Filter,
            KnownKeys = content.KnownKeys,
            GetPropertyKeysAsync = _ =>
            {
                loadingStarted.SetResult();
                return propertyKeys.Task;
            },
            GetFieldValuesAsync = content.GetFieldValuesAsync
        };

        var cut = Render<FilterDialog>(builder => builder.Add(p => p.Content, content));
        await loadingStarted.Task.WaitAsync(DefaultWaitTimeout);

        Assert.IsTrue(cut.FindComponent<FluentSelect<SelectViewModel<string>, SelectViewModel<string>>>().Instance.Disabled);
        Assert.AreEqual("20px", Assert.ContainsSingle(cut.FindComponents<AspireProgressRing>()).Instance.Width);
        Assert.IsNotNull(cut.Find(".input-line-container .input-progress"));

        propertyKeys.SetResult(["custom.attribute"]);

        cut.WaitForAssertion(() =>
        {
            var parameterSelect = cut.FindComponent<FluentSelect<SelectViewModel<string>, SelectViewModel<string>>>();
            Assert.IsFalse(parameterSelect.Instance.Disabled);
            Assert.IsEmpty(cut.FindComponents<AspireProgressRing>());
            Assert.Contains(item => item.Id == "custom.attribute", parameterSelect.Instance.Items!);
        });
    }

    [TestMethod]
    public async Task Render_FieldValuesLoading_DisablesValueComboboxAndDisplaysProgressRing()
    {
        SetupFilterDialogServices();
        var loadingStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fieldValues = new TaskCompletionSource<Dictionary<string, int>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var content = CreateContent(new FieldTelemetryFilter
        {
            Field = KnownTraceFields.NameField,
            Condition = FilterCondition.Contains,
            Value = "request"
        });
        content = new FilterDialogViewModel
        {
            Filter = content.Filter,
            KnownKeys = content.KnownKeys,
            GetPropertyKeysAsync = content.GetPropertyKeysAsync,
            GetFieldValuesAsync = (_, _) =>
            {
                loadingStarted.SetResult();
                return fieldValues.Task;
            }
        };

        var cut = Render<FilterDialog>(builder => builder.Add(p => p.Content, content));
        await loadingStarted.Task.WaitAsync(DefaultWaitTimeout);

        var valueCombobox = cut.Find("fluent-dropdown[type='combobox']");
        Assert.IsTrue(valueCombobox.HasAttribute("disabled"));
        var progressRings = cut.FindComponents<AspireProgressRing>();
        Assert.IsNotEmpty(progressRings);
        AssertEx.All(progressRings, progressRing => Assert.AreEqual("20px", progressRing.Instance.Width));

        fieldValues.SetResult(new Dictionary<string, int> { ["request"] = 1 });

        cut.WaitForAssertion(() =>
        {
            var updatedValueCombobox = cut.Find("fluent-dropdown[type='combobox']");
            Assert.IsFalse(updatedValueCombobox.HasAttribute("disabled"));
            Assert.IsEmpty(cut.FindComponents<AspireProgressRing>());
        });
    }

    [TestMethod]
    public async Task Render_ChangingStringFieldAfterValuesLoad_LoadsNewValues()
    {
        SetupFilterDialogServices();
        var loadedFields = new List<string>();
        var content = new FilterDialogViewModel
        {
            Filter = new FieldTelemetryFilter
            {
                Field = KnownTraceFields.NameField,
                Condition = FilterCondition.Contains,
                Value = "request"
            },
            KnownKeys = [KnownTraceFields.NameField, KnownTraceFields.TraceIdField],
            GetPropertyKeysAsync = static _ => Task.FromResult<List<string>>([]),
            GetFieldValuesAsync = (field, _) =>
            {
                loadedFields.Add(field);
                return Task.FromResult<Dictionary<string, int>>([]);
            }
        };

        var cut = Render<FilterDialog>(builder => builder.Add(p => p.Content, content));
        var parameterSelect = cut.FindComponent<FluentSelect<SelectViewModel<string>, SelectViewModel<string>>>();
        var traceIdOption = parameterSelect.Instance.Items!.Single(item => item.Id == KnownTraceFields.TraceIdField);

        await parameterSelect.InvokeAsync(() => parameterSelect.Instance.ValueChanged.InvokeAsync(traceIdOption));

        AssertEx.Collection(loadedFields,
            field => Assert.AreEqual(KnownTraceFields.NameField, field),
            field => Assert.AreEqual(KnownTraceFields.TraceIdField, field));
        Assert.IsFalse(cut.Find("fluent-dropdown[type='combobox']").HasAttribute("disabled"));
    }

    [TestMethod]
    public async Task Render_FieldValueReadsCompleteOutOfOrder_LatestValuesDisplayed()
    {
        SetupFilterDialogServices();
        var firstLoadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondLoadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstFieldValues = new TaskCompletionSource<Dictionary<string, int>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondFieldValues = new TaskCompletionSource<Dictionary<string, int>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var content = new FilterDialogViewModel
        {
            Filter = new FieldTelemetryFilter
            {
                Field = KnownTraceFields.NameField,
                Condition = FilterCondition.Contains,
                Value = "request"
            },
            KnownKeys = [KnownTraceFields.NameField, KnownTraceFields.TraceIdField, KnownTraceFields.SpanIdField],
            GetPropertyKeysAsync = static _ => Task.FromResult<List<string>>([]),
            GetFieldValuesAsync = (field, _) => field switch
            {
                KnownTraceFields.NameField => Task.FromResult<Dictionary<string, int>>([]),
                KnownTraceFields.TraceIdField => StartLoad(firstLoadStarted, firstFieldValues),
                KnownTraceFields.SpanIdField => StartLoad(secondLoadStarted, secondFieldValues),
                _ => throw new InvalidOperationException($"Unexpected field '{field}'.")
            }
        };

        var cut = Render<FilterDialog>(builder => builder.Add(p => p.Content, content));
        var parameterSelect = cut.FindComponent<FluentSelect<SelectViewModel<string>, SelectViewModel<string>>>();
        var traceIdOption = parameterSelect.Instance.Items!.Single(item => item.Id == KnownTraceFields.TraceIdField);
        var spanIdOption = parameterSelect.Instance.Items!.Single(item => item.Id == KnownTraceFields.SpanIdField);

        var firstChangeTask = parameterSelect.InvokeAsync(() => parameterSelect.Instance.ValueChanged.InvokeAsync(traceIdOption));
        await firstLoadStarted.Task.WaitAsync(DefaultWaitTimeout);
        var secondChangeTask = parameterSelect.InvokeAsync(() => parameterSelect.Instance.ValueChanged.InvokeAsync(spanIdOption));
        await secondLoadStarted.Task.WaitAsync(DefaultWaitTimeout);

        secondFieldValues.SetResult(new Dictionary<string, int> { ["latest-value"] = 1 });
        await secondChangeTask;
        firstFieldValues.SetResult(new Dictionary<string, int> { ["stale-value"] = 1 });
        await firstChangeTask;

        cut.WaitForAssertion(() =>
        {
            var options = cut.Find("fluent-dropdown[type='combobox']").QuerySelectorAll("fluent-option:not([freeform])");
            var option = Assert.ContainsSingle(options);
            Assert.Contains("latest-value", option.TextContent, StringComparison.Ordinal);
        });

        static Task<Dictionary<string, int>> StartLoad(
            TaskCompletionSource loadStarted,
            TaskCompletionSource<Dictionary<string, int>> fieldValues)
        {
            loadStarted.SetResult();
            return fieldValues.Task;
        }
    }

    [TestMethod]
    public async Task Render_PropertyKeysReadFails_ClearsLoadingState()
    {
        SetupFilterDialogServices();
        var loadingStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var propertyKeys = new TaskCompletionSource<List<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var content = CreateContent(new FieldTelemetryFilter
        {
            Field = KnownTraceFields.NameField,
            Condition = FilterCondition.Contains,
            Value = "request"
        });
        content = new FilterDialogViewModel
        {
            Filter = content.Filter,
            KnownKeys = content.KnownKeys,
            GetPropertyKeysAsync = _ =>
            {
                loadingStarted.SetResult();
                return propertyKeys.Task;
            },
            GetFieldValuesAsync = content.GetFieldValuesAsync
        };

        var cut = Render<FilterDialog>(builder => builder.Add(p => p.Content, content));
        await loadingStarted.Task.WaitAsync(DefaultWaitTimeout);
        Assert.ContainsSingle(cut.FindComponents<AspireProgressRing>());

        propertyKeys.SetException(new InvalidOperationException("Database read failed."));

        // A failed read must still clear the loading state. Otherwise the parameter select stays disabled behind a
        // spinner for the life of the dialog and the user cannot pick a different field.
        cut.WaitForAssertion(() =>
        {
            Assert.IsFalse(cut.FindComponent<FluentSelect<SelectViewModel<string>, SelectViewModel<string>>>().Instance.Disabled);
            Assert.IsEmpty(cut.FindComponents<AspireProgressRing>());
        });
    }

    [TestMethod]
    public async Task Render_FieldValuesReadFails_ClearsLoadingState()
    {
        SetupFilterDialogServices();
        var loadingStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fieldValues = new TaskCompletionSource<Dictionary<string, int>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var content = CreateContent(new FieldTelemetryFilter
        {
            Field = KnownTraceFields.NameField,
            Condition = FilterCondition.Contains,
            Value = "request"
        });
        content = new FilterDialogViewModel
        {
            Filter = content.Filter,
            KnownKeys = content.KnownKeys,
            GetPropertyKeysAsync = content.GetPropertyKeysAsync,
            GetFieldValuesAsync = (_, _) =>
            {
                loadingStarted.SetResult();
                return fieldValues.Task;
            }
        };

        var cut = Render<FilterDialog>(builder => builder.Add(p => p.Content, content));
        await loadingStarted.Task.WaitAsync(DefaultWaitTimeout);
        Assert.IsTrue(cut.Find("fluent-dropdown[type='combobox']").HasAttribute("disabled"));

        fieldValues.SetException(new InvalidOperationException("Database read failed."));

        cut.WaitForAssertion(() =>
        {
            Assert.IsFalse(cut.Find("fluent-dropdown[type='combobox']").HasAttribute("disabled"));
            Assert.IsEmpty(cut.FindAll("fluent-dropdown[type='combobox'] + .aspire-progress-ring"));
        });
    }

    [TestMethod]
    public async Task DisposeAsync_InFlightRead_CancelsToken()
    {
        SetupFilterDialogServices();
        var loadingStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var propertyKeys = new TaskCompletionSource<List<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var readCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var content = CreateContent(new FieldTelemetryFilter
        {
            Field = KnownTraceFields.NameField,
            Condition = FilterCondition.Contains,
            Value = "request"
        });
        content = new FilterDialogViewModel
        {
            Filter = content.Filter,
            KnownKeys = content.KnownKeys,
            GetPropertyKeysAsync = cancellationToken =>
            {
                cancellationToken.Register(() => readCancelled.TrySetResult());
                loadingStarted.SetResult();
                return propertyKeys.Task;
            },
            GetFieldValuesAsync = content.GetFieldValuesAsync
        };

        var cut = Render<FilterDialog>(builder => builder.Add(p => p.Content, content));
        await loadingStarted.Task.WaitAsync(DefaultWaitTimeout);

        // Telemetry reads run against SQLite on the thread pool. Closing the dialog must cancel them so a scan
        // started for a dialog nobody is looking at does not keep running.
        await cut.Instance.DisposeAsync();

        await readCancelled.Task.WaitAsync(DefaultWaitTimeout);

        // Complete the read so the component's initialization task does not stay pending past the test.
        propertyKeys.SetResult([]);
    }

    [TestMethod]
    public async Task Render_StringFilter_TypingFiltersAndHighlightsOptions()
    {
        SetupFilterDialogServices();

        var cut = Render<FilterDialog>(builder =>
        {
            builder.Add(p => p.Content, CreateContent(new FieldTelemetryFilter
            {
                Field = KnownTraceFields.NameField,
                Condition = FilterCondition.Contains,
                Value = ""
            }));
        });

        await cut.Find("fluent-dropdown[type='combobox']").TriggerEventAsync("ontextimmediate", new ChangeEventArgs { Value = "response" });

        var valueCombobox = cut.Find("fluent-dropdown[type='combobox']");
        var valueOption = Assert.ContainsSingle(valueCombobox.QuerySelectorAll("fluent-option:not([freeform])"));
        Assert.AreEqual("response", valueOption.GetAttribute("text"));
        Assert.AreEqual("response", Assert.ContainsSingle(valueOption.QuerySelectorAll("mark")).TextContent);
    }

    [TestMethod]
    [DataRow("", "custom value")]
    [DataRow("request", "res")]
    [DataRow("request", "")]
    public async Task Render_StringFilter_TypingThenLosingFocus_PreservesValue(string initialValue, string typedValue)
    {
        SetupFilterDialogServices();

        var cut = Render<FilterDialog>(builder =>
        {
            builder.Add(p => p.Content, CreateContent(new FieldTelemetryFilter
            {
                Field = KnownTraceFields.NameField,
                Condition = FilterCondition.Contains,
                Value = initialValue
            }));
        });

        Assert.ContainsSingle(cut.FindAll("#filter-dialog-text-value fluent-option[freeform] output"));

        await cut.Find("#filter-dialog-text-value").FocusInAsync(new());
        await cut.Find("#filter-dialog-text-value").TriggerEventAsync("ontextimmediate", new ChangeEventArgs { Value = typedValue });
        await cut.Find("#filter-dialog-text-value").TriggerEventAsync("ondropdownchange", new DropdownEventArgs { SelectedOptions = "", FreeformValue = typedValue });
        await cut.Find("#filter-dialog-text-value").FocusOutAsync(new());

        Assert.AreEqual(typedValue, Assert.IsExactInstanceOfType<FilterDialogFormModel>(cut.Instance.EditContext.Model).Value);
    }

    [TestMethod]
    public void Render_DateFilterWithInvalidValue_DisplaysSingleValidationMessage()
    {
        SetupFilterDialogServices();

        var cut = Render<FilterDialog>(builder =>
        {
            builder.Add(p => p.Content, CreateContent(new FieldTelemetryFilter
            {
                Field = KnownTraceFields.TimestampField,
                Condition = FilterCondition.GreaterThanOrEqual,
                Value = "not-a-date"
            }));
        });

        Assert.AreEqual("off", Assert.ContainsSingle(cut.FindComponents<FluentTextInput>()).Instance.AutoComplete);

        cut.Find("form").Submit();

        var validationMessage = Assert.ContainsSingle(cut.FindAll(".validation-message, .fluent-validation-message"));
        Assert.AreEqual("Invalid date format", validationMessage.TextContent.Trim());
    }

    [TestMethod]
    public void Render_DateFilter_DisplaysDatePickerButton()
    {
        SetupFilterDialogServices();

        var cut = Render<FilterDialog>(builder =>
        {
            builder.Add(p => p.Content, CreateContent(new FieldTelemetryFilter
            {
                Field = KnownTraceFields.TimestampField,
                Condition = FilterCondition.GreaterThanOrEqual,
                Value = "2024-01-15T09:30:00"
            }));
        });

        var datePickerButton = Assert.ContainsSingle(button => button.Find("fluent-button").GetAttribute("data-tooltip") == "Pick date and time", cut.FindComponents<FluentButton>());
        Assert.IsTrue(datePickerButton.Instance.IconOnly);
        Assert.AreEqual(ButtonType.Button, datePickerButton.Instance.Type);
        Assert.Contains("aspire-icon-button", datePickerButton.Instance.Class!);
    }

    [TestMethod]
    public void Render_StringFilterWithoutValue_MarksValueFieldInvalid()
    {
        SetupFilterDialogServices();

        var cut = Render<FilterDialog>(builder =>
        {
            builder.Add(p => p.Content, CreateContent(new FieldTelemetryFilter
            {
                Field = KnownTraceFields.NameField,
                Condition = FilterCondition.Contains,
                Value = ""
            }));
        });

        cut.Find("form").Submit();

        var validationMessage = Assert.ContainsSingle(cut.FindAll(".fluent-validation-message"));
        Assert.AreEqual("A value is required.", validationMessage.TextContent.Trim());
        var valueField = Assert.ContainsSingle(cut.FindAll("#filter-dialog-text-value-field"));
        Assert.Contains("invalid", valueField.ClassList);
        Assert.AreEqual("filter-dialog-text-value", valueField.QuerySelector(":scope > [slot='input']")?.Id);
    }

    [TestMethod]
    public async Task Render_StringFilterWithValidationError_TypingValueClearsError()
    {
        SetupFilterDialogServices();

        var cut = Render<FilterDialog>(builder =>
        {
            builder.Add(p => p.Content, CreateContent(new FieldTelemetryFilter
            {
                Field = KnownTraceFields.NameField,
                Condition = FilterCondition.Contains,
                Value = ""
            }));
        });

        cut.Find("form").Submit();
        Assert.ContainsSingle(cut.FindAll(".fluent-validation-message"));

        await cut.Find("#filter-dialog-text-value").TriggerEventAsync("ontextimmediate", new ChangeEventArgs { Value = "response" });

        Assert.IsEmpty(cut.FindAll(".fluent-validation-message"));
        Assert.AreEqual("my-3-o aspire-input", Assert.ContainsSingle(cut.FindAll("#filter-dialog-text-value-field")).ClassName);
    }

    private void SetupFilterDialogServices()
    {
        FluentUISetupHelpers.AddCommonDashboardServices(this);
        FluentUISetupHelpers.SetupFluentUIComponents(this);
        FluentUISetupHelpers.SetupFluentInputLabel(this);
        FluentUISetupHelpers.SetupFluentTextField(this);
        FluentUISetupHelpers.SetupFluentButton(this);
        FluentUISetupHelpers.SetupFluentList(this);
        FluentUISetupHelpers.SetupFluentCombobox(this);
        JSInterop.SetupModule("./Components/Dialogs/FilterDialog.razor.js").SetupVoid("ensureComboboxControl", _ => true);
    }

    private static FilterDialogViewModel CreateContent(FieldTelemetryFilter filter)
    {
        return new FilterDialogViewModel
        {
            Filter = filter,
            KnownKeys = [KnownTraceFields.NameField, KnownTraceFields.DurationField],
            GetPropertyKeysAsync = static _ => Task.FromResult<List<string>>([]),
            GetFieldValuesAsync = static (field, _) => Task.FromResult(field == KnownTraceFields.NameField
                ? new Dictionary<string, int> { ["request"] = 1, ["response"] = 2 }
                : [])
        };
    }
}
