// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Threading.Channels;
using Aspire.Dashboard.Components.Controls;
using Aspire.Dashboard.Components.Resize;
using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Tests.Shared;
using Aspire.Dashboard.Utils;
using Aspire.DashboardService.Proto.V1;
using Aspire.Tests.Shared.DashboardModel;
using Aspire.Tests.Shared;
using Bunit;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.FluentUI.AspNetCore.Components;
using Xunit;
using Value = Google.Protobuf.WellKnownTypes.Value;
using IconVariant = Microsoft.FluentUI.AspNetCore.Components.IconVariant;

namespace Aspire.Dashboard.Components.Tests.Controls;

[UseCulture("en-US")]
public class ParameterOverviewTests : DashboardTestContext
{
    [Fact]
    public async Task SetValue_OpensInReadModeWithMaskedValueAndDelete()
    {
        var executed = new List<string>();
        var cut = RenderOverview(CreateParameter("secret-value"), (_, command) =>
        {
            executed.Add(command.Name);
            return Task.FromResult(true);
        });

        Assert.Empty(cut.FindComponents<FluentTextInput>());
        Assert.Equal(DashboardUIHelpers.GetMaskingText(8).Text, cut.Find(".parameter-value-display .grid-value.masked").TextContent.Trim());
        Assert.Single(cut.FindAll(".parameter-value-display fluent-button[aria-label='Open in text visualizer']"));
        Assert.Equal(["Edit value", "Delete value"], cut.FindAll(".parameter-value-actions fluent-button").Select(button => button.TextContent.Trim()));

        await cut.Find(".parameter-value-display .grid-value-mask-button").ClickAsync(new());
        Assert.Equal("secret-value", cut.Find(".parameter-value-display .grid-value").TextContent.Trim());

        await FindButton(cut, "Delete value").ClickAsync(new());
        Assert.Equal([CommandViewModel.DeleteParameterCommand], executed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EditThenSave_ReturnsToReadModeOnlyWhenSaveSucceeds(bool succeeded)
    {
        var savedValues = new List<string>();
        var cut = RenderOverview(CreateParameter("original"), executeWithOptions: (_, _, options) =>
        {
            savedValues.Add(options.Arguments!["Value"].StringValue);
            return Task.FromResult(succeeded);
        });

        await FindButton(cut, "Edit value").ClickAsync(new());
        var input = cut.FindComponent<FluentTextInput>();
        Assert.Equal("original", input.Instance.Value);
        Assert.Equal(["Set", "Cancel"], cut.FindAll(".parameter-value-actions fluent-button").Select(button => button.TextContent.Trim()));

        await cut.InvokeAsync(() => input.Instance.ValueChanged.InvokeAsync("updated"));
        await FindButton(cut, "Set").ClickAsync(new());

        Assert.Equal(["updated"], savedValues);
        Assert.Equal(succeeded, cut.FindComponents<FluentTextInput>().Count == 0);
    }

    [Fact]
    public async Task CancelEdit_ReturnsToReadModeAndDiscardsDraft()
    {
        var cut = RenderOverview(CreateParameter("original"));

        await FindButton(cut, "Edit value").ClickAsync(new());
        await cut.InvokeAsync(() => cut.FindComponent<FluentTextInput>().Instance.ValueChanged.InvokeAsync("draft"));
        await FindButton(cut, "Cancel").ClickAsync(new());

        Assert.Empty(cut.FindComponents<FluentTextInput>());

        await FindButton(cut, "Edit value").ClickAsync(new());
        Assert.Equal("original", cut.FindComponent<FluentTextInput>().Instance.Value);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EditThenSave_DefaultsSaveToUserSecretsToSavedState(bool savedToUserSecrets)
    {
        Value? saveArgument = null;
        var cut = RenderOverview(CreateParameter("original", savedToUserSecrets), executeWithOptions: (_, _, options) =>
        {
            saveArgument = options.Arguments!["SaveToUserSecrets"];
            return Task.FromResult(true);
        });

        await FindButton(cut, "Edit value").ClickAsync(new());
        await FindButton(cut, "Set").ClickAsync(new());

        Assert.NotNull(saveArgument);
        Assert.Equal(savedToUserSecrets, saveArgument.BoolValue);
    }

    [Theory]
    [InlineData("configuration-file", "appsettings.json", "/app/config/appsettings.json", "Custom:Setting")]
    [InlineData("configuration-file", "appsettings.Development.json", @"C:\app\config\appsettings.Development.json", "Custom:Setting")]
    [InlineData("configuration-file", "Configuration file", null, "Custom:Setting")]
    [InlineData("code", "Code", null, null)]
    public async Task StatusCard_ShowsSourceDetailsInTooltipAndVisualizer(string valueSource, string expectedLabel, string? valueSourcePath, string? configurationKey)
    {
        var dialogService = new TestDialogService();
        var cut = RenderOverview(CreateParameter("original", valueSource: valueSource,
            startTimeStamp: new DateTime(2026, 5, 10, 18, 34, 22, DateTimeKind.Utc), configurationKey: configurationKey,
            valueSourcePath: valueSourcePath), dialogService: dialogService);

        var rows = cut.FindAll(".overview-status-grid tr");
        Assert.Equal(["Display name", "State", "Type", "Start time", "Source"],
            rows.Select(row => row.QuerySelector("td")!.TextContent.Trim()));
        var sourceCell = rows[^1].QuerySelector(".valueColumn")!;
        Assert.Equal(expectedLabel, sourceCell.QuerySelector(".overview-status-source")!.TextContent.Trim());
        Assert.Equal(valueSourcePath ?? expectedLabel, sourceCell.QuerySelector(".grid-value")!.GetAttribute("data-tooltip"));

        await sourceCell.QuerySelector("fluent-button[aria-label='Open in text visualizer']")!.ClickAsync(new());
        var dialog = Assert.IsAssignableFrom<IDialogInstance>(dialogService.LastInstance);
        var content = Assert.IsType<TextVisualizerDialogViewModel>(dialog.Options.Parameters["Content"]);
        Assert.Equal(valueSourcePath ?? expectedLabel, content.Text);
        Assert.False(content.ContainsSecret);
        await dialog.CloseAsync();
    }

    [Fact]
    public async Task FileValue_ShowsFileNames()
    {
        var cut = RenderOverview(CreateParameter("""[{"Id":"0c7a2f1e","Name":"cert.pfx"},{"Id":"91be44d0","Name":"key.pem"}]""", inputType: InputType.File));

        await cut.Find(".parameter-value-display .grid-value-mask-button").ClickAsync(new());
        Assert.Equal("cert.pfx, key.pem", cut.Find(".parameter-value-display .grid-value").TextContent.Trim());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OpenTextVisualizer_ContainsSecretOnlyWhenSensitive(bool isSensitive)
    {
        var dialogService = new TestDialogService();
        var cut = RenderOverview(CreateParameter("value", isSensitive: isSensitive), dialogService: dialogService);

        await cut.Find(".parameter-value-display fluent-button[aria-label='Open in text visualizer']").ClickAsync(new());

        var instance = Assert.IsAssignableFrom<IDialogInstance>(dialogService.LastInstance);
        var dialog = Assert.IsType<TextVisualizerDialogViewModel>(instance.Options.Parameters["Content"]);
        Assert.Equal(isSensitive, dialog.ContainsSecret);
        Assert.Equal("value", dialog.Text);
        await instance.CloseAsync();
    }

    [Fact]
    public async Task FileValue_ReadModeAndVisualizerShowFileNames()
    {
        const string fileReferences = """[{"Id":"0c7a2f1e","Name":"cert.pfx"},{"Id":"91be44d0","Name":"key.pem"}]""";
        const string fileNames = "cert.pfx, key.pem";
        var dialogService = new TestDialogService();
        var cut = RenderOverview(CreateParameter(fileReferences, isSensitive: false, inputType: InputType.File), dialogService: dialogService);

        Assert.Equal(fileNames, cut.Find(".parameter-value-display .grid-value").TextContent.Trim());

        await cut.Find(".parameter-value-display fluent-button[aria-label='Open in text visualizer']").ClickAsync(new());
        var instance = Assert.IsAssignableFrom<IDialogInstance>(dialogService.LastInstance);
        var dialog = Assert.IsType<TextVisualizerDialogViewModel>(instance.Options.Parameters["Content"]);
        Assert.Equal(fileNames, dialog.Text);
        await instance.CloseAsync();
    }

    [Fact]
    public async Task ActionsMenu_CommandRunFromAnotherPlace_UpdatesTheOpenMenu()
    {
        var response = new TaskCompletionSource<ResourceCommandResponseViewModel>(TaskCreationOptions.RunContinuationsAsynchronously);
        var parameter = CreateParameter("value");
        var cut = RenderOverview(parameter, executeResourceCommand: response.Task);
        Render<FluentToastProvider>();
        var menu = cut.FindComponent<AspireMenuButton>();
        await menu.Find("fluent-button").ClickAsync(new());
        Assert.False(GetDeleteItem().IsDisabled);

        var executor = Services.GetRequiredService<DashboardCommandExecutor>();
        var deleteCommand = parameter.Commands.Single(command => command.Name == CommandViewModel.DeleteParameterCommand);
        var running = cut.InvokeAsync(() => executor.ExecuteAsync(parameter, deleteCommand, resource => resource.Name));
        cut.WaitForAssertion(() => Assert.True(GetDeleteItem().IsDisabled));

        response.SetResult(new ResourceCommandResponseViewModel { Kind = Aspire.Dashboard.Model.ResourceCommandResponseKind.Succeeded });
        await running.DefaultTimeout();
        cut.WaitForAssertion(() => Assert.False(GetDeleteItem().IsDisabled));

        MenuButtonItem GetDeleteItem() => Assert.Single(menu.Instance.Items, item => item.Text == "Delete");
    }

    private static AngleSharp.Dom.IElement FindButton(IRenderedComponent<ParameterOverview> cut, string text) =>
        Assert.Single(cut.FindAll(".parameter-value-actions fluent-button"), button => button.TextContent.Trim() == text);

    private static ResourceViewModel CreateParameter(string value, bool? savedToUserSecrets = null, bool isSensitive = true,
        InputType inputType = InputType.Text, string? valueSource = null, DateTime? startTimeStamp = null,
        string? configurationKey = null, string? valueSourcePath = null)
    {
        List<InteractionInput> setInputs = [new InteractionInput { Name = "Value", Label = "Value", InputType = inputType }];
        if (savedToUserSecrets is not null)
        {
            setInputs.Add(new InteractionInput { Name = "SaveToUserSecrets", Label = "Save", InputType = InputType.Boolean });
        }
        var setCommand = new CommandViewModel(CommandViewModel.SetParameterCommand, CommandViewModelState.Enabled, "Set", string.Empty, string.Empty,
            [.. setInputs],
            isHighlighted: false, iconName: string.Empty, iconVariant: IconVariant.Regular);
        var deleteCommand = new CommandViewModel(CommandViewModel.DeleteParameterCommand, CommandViewModelState.Enabled, "Delete", string.Empty, string.Empty,
            [], isHighlighted: false, iconName: string.Empty, iconVariant: IconVariant.Regular);
        var properties = new Dictionary<string, ResourcePropertyViewModel>
        {
            [KnownProperties.Parameter.Value] = new(KnownProperties.Parameter.Value, Value.ForString(value), isValueSensitive: isSensitive, null, 0, null, false)
        };
        if (savedToUserSecrets is { } isSaved)
        {
            // Hosts send boolean properties as strings.
            properties[KnownProperties.Parameter.SavedToUserSecrets] = new(KnownProperties.Parameter.SavedToUserSecrets, Value.ForString(isSaved.ToString()), isValueSensitive: false, null, 1, null, false);
        }
        if (valueSource is not null)
        {
            properties[KnownProperties.Parameter.ValueSource] = new(KnownProperties.Parameter.ValueSource, Value.ForString(valueSource), isValueSensitive: false, null, 2, null, false);
        }
        if (configurationKey is not null)
        {
            properties[KnownProperties.Resource.Source] = new(KnownProperties.Resource.Source, Value.ForString(configurationKey), isValueSensitive: false, null, 0, "Configuration key", false);
        }
        if (valueSourcePath is not null)
        {
            properties[KnownProperties.Parameter.ValueSourcePath] = new(KnownProperties.Parameter.ValueSourcePath, Value.ForString(valueSourcePath), isValueSensitive: false, null, 0, null, false);
        }

        return ModelTestHelpers.CreateResource("param", resourceType: KnownResourceTypes.Parameter, state: KnownResourceState.Running,
            properties: properties, commands: [setCommand, deleteCommand], startTimeStamp: startTimeStamp);
    }

    private IRenderedComponent<ParameterOverview> RenderOverview(
        ResourceViewModel parameter,
        Func<ResourceViewModel, CommandViewModel, Task<bool>>? execute = null,
        Func<ResourceViewModel, CommandViewModel, ExecuteResourceCommandOptions, Task<bool>>? executeWithOptions = null,
        TestDialogService? dialogService = null,
        Task<ResourceCommandResponseViewModel>? executeResourceCommand = null)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        ResourceSetupHelpers.SetupResourceOverview(this, viewport, new TestDashboardClient(isEnabled: true,
            initialResources: [parameter],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>,
            executeResourceCommand: executeResourceCommand is null ? null : (_, _, _, _, _) => executeResourceCommand),
            configureServices: dialogService is null ? null : services => services.AddSingleton<IDialogService>(dialogService));

        return Render<ParameterOverview>(builder =>
        {
            builder.Add(p => p.Resource, parameter);
            builder.Add(p => p.ResourceByName, new Dictionary<string, ResourceViewModel> { [parameter.Name] = parameter });
            builder.Add(p => p.OnExecuteCommandAsync, execute ?? ((_, _) => Task.FromResult(true)));
            builder.Add(p => p.OnExecuteCommandWithOptionsAsync, executeWithOptions ?? ((_, _, _) => Task.FromResult(true)));
            builder.Add(p => p.IsCommandExecuting, (_, _) => false);
        });
    }
}
