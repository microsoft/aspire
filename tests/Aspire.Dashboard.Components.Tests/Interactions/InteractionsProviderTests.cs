// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Threading.Channels;
using Aspire.Dashboard.Components.Resize;
using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Configuration;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Model.Interaction;
using Aspire.Dashboard.Telemetry;
using Aspire.Dashboard.Tests.Shared;
using Aspire.Dashboard.Utils;
using Aspire.DashboardService.Proto.V1;
using Aspire.Tests.Shared;
using Bunit;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.FluentUI.AspNetCore.Components;

namespace Aspire.Dashboard.Components.Tests.Interactions;

[TestClass]
[UseCulture("en-US")]
public partial class InteractionsProviderTests : DashboardTestContext
{
    private readonly TestContext _testOutputHelper;
    private IRenderedComponent<FluentMessageBarProvider>? _messageBarProvider;

    public InteractionsProviderTests(TestContext testOutputHelper)
    {
        _testOutputHelper = testOutputHelper;
    }

    [TestMethod]
    [DataRow(FrontendAuthMode.BrowserToken)]
    [DataRow(FrontendAuthMode.OpenIdConnect)]
    public void Initialize_SecuredModeUnauthenticatedUser_Throws(FrontendAuthMode authMode)
    {
        var authorizationContext = this.AddAuthorization();
        authorizationContext.SetNotAuthorized();
        SetupInteractionProviderServices(new TestDashboardClient(isEnabled: true));
        Services.GetRequiredService<IOptions<DashboardOptions>>().Value.Frontend.AuthMode = authMode;

        var exception = Assert.ThrowsExactly<InvalidOperationException>(() => Render<Components.Interactions.InteractionsProvider>());
        Assert.AreEqual("Dashboard authentication is required, but the current user is not authenticated.", exception.Message);
    }

    [TestMethod]
    [DataRow(FrontendAuthMode.BrowserToken)]
    [DataRow(FrontendAuthMode.OpenIdConnect)]
    public async Task Initialize_SecuredModeAuthenticatedUser_ProviderEnabledAsync(FrontendAuthMode authMode)
    {
        var authorizationContext = this.AddAuthorization();
        authorizationContext.SetAuthorized("test-user");
        var interactionsChannel = Channel.CreateUnbounded<WatchInteractionsResponseUpdate>();
        var dashboardClient = new TestDashboardClient(isEnabled: true, interactionChannelProvider: () => interactionsChannel);
        SetupInteractionProviderServices(dashboardClient);
        Services.GetRequiredService<IOptions<DashboardOptions>>().Value.Frontend.AuthMode = authMode;

        var cut = Render<Components.Interactions.InteractionsProvider>(builder => builder
            .Add(p => p.ViewportInformation, new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false)));

        cut.WaitForAssertion(() => Assert.IsTrue(cut.Instance._enabled));
        await cut.Instance.DisposeAsync().DefaultTimeout();
    }

    [TestMethod]
    public async Task Initialize_DashboardClientNotEnabled_ProviderDisabledAsync()
    {
        // Arrange
        var dashboardClient = new TestDashboardClient(isEnabled: false);

        SetupInteractionProviderServices(dashboardClient);

        // Act
        var cut = Render<Components.Interactions.InteractionsProvider>();

        var instance = cut.Instance;

        // Assert
        cut.WaitForAssertion(() =>
        {
            Assert.IsFalse(instance._enabled);
        });

        await instance.DisposeAsync().DefaultTimeout();
    }

    [TestMethod]
    public async Task Initialize_DashboardClientEnabled_ProviderEnabledAsync()
    {
        // Arrange
        var interactionsChannel = Channel.CreateUnbounded<WatchInteractionsResponseUpdate>();

        var dashboardClient = new TestDashboardClient(isEnabled: true, interactionChannelProvider: () => interactionsChannel);

        SetupInteractionProviderServices(dashboardClient);

        // Act
        var cut = Render<Components.Interactions.InteractionsProvider>(builder =>
        {
            builder.Add(p => p.ViewportInformation, new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false));
        });

        var instance = cut.Instance;

        // Assert
        cut.WaitForAssertion(() =>
        {
            Assert.IsTrue(instance._enabled);
        });

        await instance.DisposeAsync().DefaultTimeout();
    }

    [TestMethod]
    public async Task Initialize_InteractionsUseLiveDashboardClientAsync()
    {
        var liveInteractionsChannel = Channel.CreateUnbounded<WatchInteractionsResponseUpdate>();
        var liveRequestsChannel = Channel.CreateUnbounded<WatchInteractionsRequestUpdate>();
        var selectedInteractionsChannel = Channel.CreateUnbounded<WatchInteractionsResponseUpdate>();
        var selectedRequestsChannel = Channel.CreateUnbounded<WatchInteractionsRequestUpdate>();
        var liveSubscriptionStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var liveSubscriptionCount = 0;
        var selectedSubscriptionCount = 0;

        var liveDashboardClient = new TestDashboardClient(
            isEnabled: true,
            interactionChannelProvider: () =>
            {
                Interlocked.Increment(ref liveSubscriptionCount);
                liveSubscriptionStarted.TrySetResult();
                return liveInteractionsChannel;
            },
            sendInteractionUpdateChannel: liveRequestsChannel);
        var selectedDashboardClient = new TestDashboardClient(
            isEnabled: true,
            interactionChannelProvider: () =>
            {
                Interlocked.Increment(ref selectedSubscriptionCount);
                return selectedInteractionsChannel;
            },
            sendInteractionUpdateChannel: selectedRequestsChannel,
            isReadOnly: true);

        SetupInteractionProviderServices(liveDashboardClient, selectedDashboardClient: selectedDashboardClient);

        var cut = Render<Components.Interactions.InteractionsProvider>(builder =>
        {
            builder.Add(p => p.ViewportInformation, new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false));
        });

        Assert.AreSame(liveDashboardClient, cut.Instance.DashboardClient);
        await liveSubscriptionStarted.Task.DefaultTimeout();
        Assert.AreEqual(1, Volatile.Read(ref liveSubscriptionCount));
        Assert.AreEqual(0, Volatile.Read(ref selectedSubscriptionCount));

        var request = new WatchInteractionsRequestUpdate();
        await cut.Instance.DashboardClient.SendInteractionRequestAsync(request, CancellationToken.None);

        Assert.AreSame(request, await liveRequestsChannel.Reader.ReadAsync().AsTask().DefaultTimeout());
        Assert.IsFalse(selectedRequestsChannel.Reader.TryRead(out _));

        await cut.Instance.DisposeAsync().DefaultTimeout();
    }

    [TestMethod]
    public async Task ReceiveData_MessageBoxOpen_OpenDialog()
    {
        // Arrange
        var interactionsChannel = Channel.CreateUnbounded<WatchInteractionsResponseUpdate>();
        var sendInteractionUpdatesChannel = Channel.CreateUnbounded<WatchInteractionsRequestUpdate>();

        var dashboardClient = new TestDashboardClient(
            isEnabled: true,
            interactionChannelProvider: () => interactionsChannel,
            sendInteractionUpdateChannel: sendInteractionUpdatesChannel);
        object? dialogContent = null;
        DialogParameters? dialogParameters = null;
        var dialogService = new TestDialogService(onShowDialog: (data, parameters) =>
        {
            dialogContent = data;
            dialogParameters = parameters;
            return Task.CompletedTask;
        });

        SetupInteractionProviderServices(dashboardClient: dashboardClient, dialogService: dialogService);

        // Act 1
        var cut = Render<Components.Interactions.InteractionsProvider>(builder =>
        {
            builder.Add(p => p.ViewportInformation, new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false));
        });

        var instance = cut.Instance;

        await interactionsChannel.Writer.WriteAsync(new WatchInteractionsResponseUpdate
        {
            InteractionId = 1,
            Title = "Confirm <script>alert('title')</script>",
            MessageBox = new InteractionMessageBox { Intent = MessageIntent.Confirmation }
        });

        // Assert 1
        await AsyncTestHelpers.AssertIsTrueRetryAsync(() =>
        {
            var reference = instance._interactionDialogReference;
            if (reference == null)
            {
                return false;
            }

            return dialogService.LastInstance == reference.Dialog.Instance && reference.InteractionId == 1;
        }, "Wait for dialog reference created.");

        Assert.AreEqual("Confirm &lt;script&gt;alert(&#39;title&#39;)&lt;/script&gt;", dialogParameters!.Title);
        Assert.AreEqual(MessageIntent.Confirmation, Assert.IsExactInstanceOfType<InteractionMessageBoxContent>(dialogContent).Intent);

        // Act 2
        var dashboardDialogReference = instance._interactionDialogReference!.Dialog;
        await dialogService.LastInstance!.CloseAsync(DialogResult.Ok(true));
        await sendInteractionUpdatesChannel.Reader.ReadAsync();
        await dashboardDialogReference.Result.DefaultTimeout();

        // Assert 2
        await AsyncTestHelpers.AssertIsTrueRetryAsync(() => instance._interactionDialogReference == null, "Wait for dialog reference dismissed.");

        await instance.DisposeAsync().DefaultTimeout();
    }

    [TestMethod]
    public async Task ReceiveData_MessageBoxOpenAndCompletion_OpenAndCloseDialog()
    {
        // Arrange
        var interactionsChannel = Channel.CreateUnbounded<WatchInteractionsResponseUpdate>();

        var dashboardClient = new TestDashboardClient(isEnabled: true, interactionChannelProvider: () => interactionsChannel);
        var dialogService = new TestDialogService(onShowDialog: (data, parameters) => Task.CompletedTask);

        SetupInteractionProviderServices(dashboardClient: dashboardClient, dialogService: dialogService);

        // Act 1
        var cut = Render<Components.Interactions.InteractionsProvider>(builder =>
        {
            builder.Add(p => p.ViewportInformation, new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false));
        });

        var instance = cut.Instance;

        await interactionsChannel.Writer.WriteAsync(new WatchInteractionsResponseUpdate
        {
            InteractionId = 1,
            MessageBox = new InteractionMessageBox()
        });

        // Assert 1
        await AsyncTestHelpers.AssertIsTrueRetryAsync(() =>
        {
            var reference = instance._interactionDialogReference;
            if (reference == null)
            {
                return false;
            }

            return dialogService.LastInstance == reference.Dialog.Instance && reference.InteractionId == 1;
        }, "Wait for dialog reference created.");

        // Act 2
        await interactionsChannel.Writer.WriteAsync(new WatchInteractionsResponseUpdate
        {
            InteractionId = 1,
            Complete = new InteractionComplete()
        });

        // Assert 2
        await AsyncTestHelpers.AssertIsTrueRetryAsync(() => instance._interactionDialogReference == null, "Wait for dialog reference dismissed.");

        await instance.DisposeAsync().DefaultTimeout();
    }

    [TestMethod]
    public async Task ReceiveData_InputDialogOpenAndCancel_OpenDialogAndSendCompletion()
    {
        // Arrange
        var interactionsChannel = Channel.CreateUnbounded<WatchInteractionsResponseUpdate>();
        var sendInteractionUpdatesChannel = Channel.CreateUnbounded<WatchInteractionsRequestUpdate>();

        DialogParameters? dialogParameters = null;
        var dashboardClient = new TestDashboardClient(isEnabled: true,
            interactionChannelProvider: () => interactionsChannel,
            sendInteractionUpdateChannel: sendInteractionUpdatesChannel);
        var dialogService = new TestDialogService(onShowDialog: (data, parameters) =>
        {
            dialogParameters = parameters;
            return Task.CompletedTask;
        });

        SetupInteractionProviderServices(dashboardClient: dashboardClient, dialogService: dialogService);

        // Act 1
        var cut = Render<Components.Interactions.InteractionsProvider>(builder =>
        {
            builder.Add(p => p.ViewportInformation, new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false));
        });

        var instance = cut.Instance;

        await interactionsChannel.Writer.WriteAsync(new WatchInteractionsResponseUpdate
        {
            InteractionId = 1,
            InputsDialog = new InteractionInputsDialog()
        });

        // Assert 1
        await AsyncTestHelpers.AssertIsTrueRetryAsync(() =>
        {
            var reference = instance._interactionDialogReference;
            if (reference == null)
            {
                return false;
            }

            return dialogService.LastInstance == reference.Dialog.Instance && reference.InteractionId == 1;
        }, "Wait for dialog reference created.");

        // Act 2
        Assert.IsNotNull(dialogParameters);

        await cut.InvokeAsync(() => dialogParameters.OnDialogResult.InvokeAsync(DialogResult.Cancel())).DefaultTimeout();

        var update = await sendInteractionUpdatesChannel.Reader.ReadAsync();

        Assert.AreEqual(1, update.InteractionId);
        Assert.AreEqual(WatchInteractionsRequestUpdate.KindOneofCase.Complete, update.KindCase);

        await instance.DisposeAsync().DefaultTimeout();
    }

    [TestMethod]
    public async Task ReceiveData_InputDialogOpenAndSubmit_OpenDialogAndSendCompletion()
    {
        // Arrange
        var interactionsChannel = Channel.CreateUnbounded<WatchInteractionsResponseUpdate>();
        var sendInteractionUpdatesChannel = Channel.CreateUnbounded<WatchInteractionsRequestUpdate>();

        InteractionsInputsDialogViewModel? vm = null;
        DialogParameters? dialogParameters = null;
        var dashboardClient = new TestDashboardClient(isEnabled: true,
            interactionChannelProvider: () => interactionsChannel,
            sendInteractionUpdateChannel: sendInteractionUpdatesChannel);
        var dialogService = new TestDialogService(onShowDialog: (data, parameters) =>
        {
            vm = Assert.IsExactInstanceOfType<InteractionsInputsDialogViewModel>(data);
            dialogParameters = parameters;
            return Task.CompletedTask;
        });

        SetupInteractionProviderServices(dashboardClient: dashboardClient, dialogService: dialogService);

        // Act 1
        var cut = Render<Components.Interactions.InteractionsProvider>(builder =>
        {
            builder.Add(p => p.ViewportInformation, new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false));
        });

        var instance = cut.Instance;

        var response = new WatchInteractionsResponseUpdate
        {
            InteractionId = 1,
            InputsDialog = new InteractionInputsDialog()
        };
        await interactionsChannel.Writer.WriteAsync(response);

        // Assert 1
        await AsyncTestHelpers.AssertIsTrueRetryAsync(() =>
        {
            var reference = instance._interactionDialogReference;
            if (reference == null)
            {
                return false;
            }

            return dialogService.LastInstance == reference.Dialog.Instance && reference.InteractionId == 1;
        }, "Wait for dialog reference created.");

        // Act 2
        Assert.IsNotNull(dialogParameters);
        Assert.IsNotNull(vm);
        Assert.AreSame(dashboardClient, vm.DashboardClient);

        await vm.OnSubmitCallback(response, false).DefaultTimeout();

        var update = await sendInteractionUpdatesChannel.Reader.ReadAsync();

        Assert.AreEqual(1, update.InteractionId);
        Assert.AreEqual(WatchInteractionsRequestUpdate.KindOneofCase.InputsDialog, update.KindCase);

        await instance.DisposeAsync().DefaultTimeout();
    }

    [TestMethod]
    public async Task ReceiveData_ParameterInputsShownInlineAndFormRemoved_SendCompletion()
    {
        var interactionsChannel = Channel.CreateUnbounded<WatchInteractionsResponseUpdate>();
        var sendInteractionUpdatesChannel = Channel.CreateUnbounded<WatchInteractionsRequestUpdate>();
        var dashboardClient = new TestDashboardClient(isEnabled: true,
            interactionChannelProvider: () => interactionsChannel,
            sendInteractionUpdateChannel: sendInteractionUpdatesChannel);
        var dialogService = new TestDialogService(onShowDialog: (data, parameters) => Task.CompletedTask);

        SetupInteractionProviderServices(dashboardClient: dashboardClient, dialogService: dialogService);

        var cut = Render<Components.Interactions.InteractionsProvider>(builder =>
        {
            builder.Add(p => p.ViewportInformation, new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false));
        });
        var instance = cut.Instance;
        var state = Services.GetRequiredService<ParameterInteractionState>();

        ParameterInteractionState.PanelRegistration? panel = null;
        await cut.InvokeAsync(() =>
        {
            panel = state.RegisterPanel();
            panel.SetParameterNames(["first"]);
        });

        var inputsDialog = new InteractionInputsDialog();
        inputsDialog.InputItems.Add(new InteractionInput { Name = "first", InputType = InputType.Text, RelatedResourceName = "first" });
        await interactionsChannel.Writer.WriteAsync(new WatchInteractionsResponseUpdate
        {
            InteractionId = 1,
            InputsDialog = inputsDialog
        });

        await AsyncTestHelpers.AssertIsTrueRetryAsync(
            () => state.Current?.Interaction.InteractionId == 1,
            "Wait for the prompt to be shown in the parameter form.");
        Assert.IsNull(instance._interactionDialogReference);

        // Navigating away removes the form. Leaving is a choice to enter the values later, so the prompt is cancelled
        // rather than moved to a dialog, and the AppHost shows its notification again.
        await cut.InvokeAsync(() => panel!.Dispose());

        var update = await sendInteractionUpdatesChannel.Reader.ReadAsync().AsTask().DefaultTimeout();
        Assert.AreEqual(1, update.InteractionId);
        Assert.AreEqual(WatchInteractionsRequestUpdate.KindOneofCase.Complete, update.KindCase);
        Assert.IsNull(instance._interactionDialogReference);
        Assert.IsNull(state.Current);

        await instance.DisposeAsync().DefaultTimeout();
    }

    [TestMethod]
    public async Task ReceiveData_ParameterFormReplacedAndPromptShownAgain_DoesNotSendCompletion()
    {
        var interactionsChannel = Channel.CreateUnbounded<WatchInteractionsResponseUpdate>();
        var sendInteractionUpdatesChannel = Channel.CreateUnbounded<WatchInteractionsRequestUpdate>();
        var dashboardClient = new TestDashboardClient(isEnabled: true,
            interactionChannelProvider: () => interactionsChannel,
            sendInteractionUpdateChannel: sendInteractionUpdatesChannel);
        var dialogService = new TestDialogService(onShowDialog: (data, parameters) => Task.CompletedTask);

        SetupInteractionProviderServices(dashboardClient: dashboardClient, dialogService: dialogService);

        var cut = Render<Components.Interactions.InteractionsProvider>(builder =>
        {
            builder.Add(p => p.ViewportInformation, new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false));
        });
        var instance = cut.Instance;
        var state = Services.GetRequiredService<ParameterInteractionState>();

        ParameterInteractionState.PanelRegistration? panel = null;
        await cut.InvokeAsync(() =>
        {
            panel = state.RegisterPanel();
            panel.SetParameterNames(["first"]);
        });

        var inputsDialog = new InteractionInputsDialog();
        inputsDialog.InputItems.Add(new InteractionInput { Name = "first", InputType = InputType.Text, RelatedResourceName = "first" });
        await interactionsChannel.Writer.WriteAsync(new WatchInteractionsResponseUpdate
        {
            InteractionId = 1,
            InputsDialog = inputsDialog
        });

        await AsyncTestHelpers.AssertIsTrueRetryAsync(
            () => state.Current?.Interaction.InteractionId == 1,
            "Wait for the prompt to be shown in the parameter form.");
        var prompt = state.Current!;

        // The form is replaced, and the prompt is shown in the new one before the released form's cancellation runs,
        // as when an AppHost update or a reconnection replays it. The cancellation runs after this renderer turn.
        await cut.InvokeAsync(() =>
        {
            panel!.Dispose();
            var replacement = state.RegisterPanel();
            replacement.SetParameterNames(["first"]);
            Assert.IsTrue(state.TrySetCurrent(prompt));
        });

        await AsyncTestHelpers.AssertIsTrueRetryAsync(
            () => instance._releasedInteractionIds.IsEmpty,
            "Wait for the released form's cancellation to run.");
        Assert.IsFalse(sendInteractionUpdatesChannel.Reader.TryRead(out _));
        Assert.AreEqual(1, state.Current?.Interaction.InteractionId);

        await instance.DisposeAsync().DefaultTimeout();
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ReceiveData_UnresolvedParametersNotification_OnlyPrimaryActionStartsPrompt(bool singleParameter)
    {
        var interactionsChannel = Channel.CreateUnbounded<WatchInteractionsResponseUpdate>();
        var sendInteractionUpdatesChannel = Channel.CreateUnbounded<WatchInteractionsRequestUpdate>();
        var dashboardClient = new TestDashboardClient(
            isEnabled: true,
            interactionChannelProvider: () => interactionsChannel,
            sendInteractionUpdateChannel: sendInteractionUpdatesChannel);

        SetupInteractionProviderServices(dashboardClient: dashboardClient);

        var cut = Render<Components.Interactions.InteractionsProvider>(builder =>
        {
            builder.Add(p => p.ViewportInformation, new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false));
        });
        var instance = cut.Instance;
        var state = Services.GetRequiredService<ParameterInteractionState>();
        var navigationManager = Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();

        var notification = new InteractionNotification { Intent = MessageIntent.Warning };
        string[] parameterNames = singleParameter ? ["first"] : ["first", "second"];
        notification.RelatedResourceNames.Add(parameterNames);
        var formUrl = singleParameter ? DashboardUrls.ResourceOverviewUrl("first") : "/resources?resource=first&resource=second";
        await interactionsChannel.Writer.WriteAsync(new WatchInteractionsResponseUpdate
        {
            InteractionId = 1,
            PrimaryButtonText = "Enter values",
            Notification = notification
        });

        await AsyncTestHelpers.AssertIsTrueRetryAsync(
            () => instance.OpenMessageBars.SingleOrDefault()?.InteractionId == 1,
            "Wait for message created.");

        await cut.InvokeAsync(async () =>
        {
            navigationManager.NavigateTo(formUrl);
            using (var panel = state.RegisterPanel())
            {
                panel.SetParameterNames(parameterNames);
                await state.BeginInteractionAsync(panel);
                Assert.IsFalse(sendInteractionUpdatesChannel.Reader.TryRead(out _));
                Assert.AreEqual(1, instance.OpenMessageBars.Single().InteractionId);
            }
            navigationManager.NavigateTo("/");
        });

        _messageBarProvider!.WaitForElement(".dashboard-message-bar-action").Click();

        Assert.AreEqual(navigationManager.ToAbsoluteUri(formUrl).AbsoluteUri, navigationManager.Uri);
        Assert.AreEqual(1, instance.OpenMessageBars.Single().InteractionId);
        Assert.IsFalse(sendInteractionUpdatesChannel.Reader.TryRead(out _));

        await cut.InvokeAsync(async () =>
        {
            using var panel = state.RegisterPanel();
            panel.SetParameterNames(parameterNames);
            await state.BeginInteractionAsync(panel);
        });

        var update = await sendInteractionUpdatesChannel.Reader.ReadAsync().AsTask().DefaultTimeout();
        Assert.AreEqual(1, update.InteractionId);
        Assert.AreEqual(WatchInteractionsRequestUpdate.KindOneofCase.Notification, update.KindCase);
        Assert.IsTrue(update.Notification.Result);

        await instance.DisposeAsync().DefaultTimeout();
    }

    [TestMethod]
    public async Task ReceiveData_NotificationReceivedTwice_IgnoreReplayedNotification()
    {
        // Arrange
        var interactionsChannel = Channel.CreateUnbounded<WatchInteractionsResponseUpdate>();
        var sendInteractionUpdatesChannel = Channel.CreateUnbounded<WatchInteractionsRequestUpdate>();

        var dashboardClient = new TestDashboardClient(isEnabled: true,
            interactionChannelProvider: () => interactionsChannel,
            sendInteractionUpdateChannel: sendInteractionUpdatesChannel);

        SetupInteractionProviderServices(dashboardClient: dashboardClient);

        // Act 1
        var cut = Render<Components.Interactions.InteractionsProvider>(builder =>
        {
            builder.Add(p => p.ViewportInformation, new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false));
        });

        var instance = cut.Instance;

        var response = new WatchInteractionsResponseUpdate
        {
            InteractionId = 1,
            Title = "Special characters: < > &",
            Notification = new InteractionNotification()
        };
        await interactionsChannel.Writer.WriteAsync(response);

        // Assert 1
        await AsyncTestHelpers.AssertIsTrueRetryAsync(async () =>
        {
            var reference = instance.OpenMessageBars.SingleOrDefault();
            if (reference == null)
            {
                return false;
            }

            if (reference.InteractionId != 1)
            {
                return false;
            }

            return await instance.GetMessagesProcessedAsync() == 1;
        }, "Wait for message created.");
        var message = instance.OpenMessageBars.Single().Message;
        Assert.AreEqual(response.Title, _messageBarProvider!.Find(".dashboard-message-bar-title").TextContent);

        // Act 2
        await interactionsChannel.Writer.WriteAsync(response);

        // Assert 2
        await AsyncTestHelpers.AssertIsTrueRetryAsync(async () =>
        {
            var reference = instance.OpenMessageBars.SingleOrDefault();
            if (reference == null)
            {
                return false;
            }

            if (!ReferenceEquals(message, reference.Message) || reference.InteractionId != 1)
            {
                return false;
            }

            return await instance.GetMessagesProcessedAsync() == 2;
        }, "Wait for message created.");

        await instance.DisposeAsync().DefaultTimeout();
    }

    [TestMethod]
    public async Task ReceiveData_NotificationDismissed_SendCompletionAndRemoveMessage()
    {
        var interactionsChannel = Channel.CreateUnbounded<WatchInteractionsResponseUpdate>();
        var sendInteractionUpdatesChannel = Channel.CreateUnbounded<WatchInteractionsRequestUpdate>();
        var dashboardClient = new TestDashboardClient(
            isEnabled: true,
            interactionChannelProvider: () => interactionsChannel,
            sendInteractionUpdateChannel: sendInteractionUpdatesChannel);

        SetupInteractionProviderServices(dashboardClient: dashboardClient);

        var cut = Render<Components.Interactions.InteractionsProvider>(builder =>
        {
            builder.Add(p => p.ViewportInformation, new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false));
        });
        var instance = cut.Instance;

        await interactionsChannel.Writer.WriteAsync(new WatchInteractionsResponseUpdate
        {
            InteractionId = 1,
            Notification = new InteractionNotification()
        });

        await AsyncTestHelpers.AssertIsTrueRetryAsync(
            () => instance.OpenMessageBars.SingleOrDefault()?.InteractionId == 1,
            "Wait for message created.");

        await instance.OpenMessageBars.Single().Message.CloseAsync();

        var update = await sendInteractionUpdatesChannel.Reader.ReadAsync().AsTask().DefaultTimeout();
        Assert.AreEqual(1, update.InteractionId);
        Assert.AreEqual(WatchInteractionsRequestUpdate.KindOneofCase.Complete, update.KindCase);
        Assert.IsEmpty(instance.OpenMessageBars);

        await instance.DisposeAsync().DefaultTimeout();
    }

    [TestMethod]
    public async Task ReceiveData_MessageBoxReceivedTwice_IgnoreReplayedNotification()
    {
        // Arrange
        var interactionsChannel = Channel.CreateUnbounded<WatchInteractionsResponseUpdate>();
        var sendInteractionUpdatesChannel = Channel.CreateUnbounded<WatchInteractionsRequestUpdate>();

        var dashboardClient = new TestDashboardClient(isEnabled: true,
            interactionChannelProvider: () => interactionsChannel,
            sendInteractionUpdateChannel: sendInteractionUpdatesChannel);
        var dialogService = new TestDialogService(onShowDialog: (data, parameters) =>
        {
            return Task.CompletedTask;
        });

        SetupInteractionProviderServices(dashboardClient: dashboardClient, dialogService: dialogService);

        // Act 1
        var cut = Render<Components.Interactions.InteractionsProvider>(builder =>
        {
            builder.Add(p => p.ViewportInformation, new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false));
        });

        var instance = cut.Instance;

        var response = new WatchInteractionsResponseUpdate
        {
            InteractionId = 1,
            MessageBox = new InteractionMessageBox()
        };
        await interactionsChannel.Writer.WriteAsync(response);

        // Assert 1
        await AsyncTestHelpers.AssertIsTrueRetryAsync(async () =>
        {
            var reference = instance._interactionDialogReference;
            if (reference == null)
            {
                return false;
            }

            if (dialogService.LastInstance != reference.Dialog.Instance || reference.InteractionId != 1)
            {
                return false;
            }

            return await instance.GetMessagesProcessedAsync() == 1;
        }, "Wait for dialog created.");

        // Act 2
        await interactionsChannel.Writer.WriteAsync(response);

        // Assert 2
        await AsyncTestHelpers.AssertIsTrueRetryAsync(async () =>
        {
            var reference = instance._interactionDialogReference;
            if (reference == null)
            {
                return false;
            }

            if (dialogService.LastInstance != reference.Dialog.Instance || reference.InteractionId != 1)
            {
                return false;
            }

            return await instance.GetMessagesProcessedAsync() == 2;
        }, "Wait for dialog created.");

        await instance.DisposeAsync().DefaultTimeout();
    }

    [TestMethod]
    [DataRow(true, "**Hello** _World_! <b>Bold</b>", "<strong>Hello</strong> <em>World</em>! &lt;b&gt;Bold&lt;/b&gt;")]
    [DataRow(false, "**Hello** _World_! <b>Bold</b>", "**Hello** _World_! &lt;b&gt;Bold&lt;/b&gt;")]
    [DataRow(true, "Para1\r\n\r\nPara2", "<p>Para1</p>\r\n<p>Para2</p>")]
    [DataRow(true, "This is a test://www.localhost.com", "This is a test://www.localhost.com")]
    [DataRow(true, "This is a [test](test://www.localhost.com)", "This is a <a href=\"test://www.localhost.com\" target=\"_blank\" rel=\"noopener noreferrer nofollow\">test</a>")]
    public async Task ReceiveData_InputDialogWithMarkdownMessage_ExpectedResolvedMessage(bool markdownSupported, string message, string expectedMessage)
    {
        // Arrange
        var interactionsChannel = Channel.CreateUnbounded<WatchInteractionsResponseUpdate>();
        var sendInteractionUpdatesChannel = Channel.CreateUnbounded<WatchInteractionsRequestUpdate>();

        InteractionsInputsDialogViewModel? vm = null;
        DialogParameters? dialogParameters = null;
        var dashboardClient = new TestDashboardClient(isEnabled: true,
            interactionChannelProvider: () => interactionsChannel,
            sendInteractionUpdateChannel: sendInteractionUpdatesChannel);
        var dialogService = new TestDialogService(onShowDialog: (data, parameters) =>
        {
            vm = Assert.IsExactInstanceOfType<InteractionsInputsDialogViewModel>(data);
            dialogParameters = parameters;
            return Task.CompletedTask;
        });

        SetupInteractionProviderServices(dashboardClient: dashboardClient, dialogService: dialogService);

        // Act
        var cut = Render<Components.Interactions.InteractionsProvider>(builder =>
        {
            builder.Add(p => p.ViewportInformation, new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false));
        });

        var instance = cut.Instance;

        var response = new WatchInteractionsResponseUpdate
        {
            InteractionId = 1,
            Message = message,
            EnableMessageMarkdown = markdownSupported,
            InputsDialog = new InteractionInputsDialog()
        };
        await interactionsChannel.Writer.WriteAsync(response);

        // Assert
        await AsyncTestHelpers.AssertIsTrueRetryAsync(() =>
        {
            var reference = instance._interactionDialogReference;
            if (reference == null)
            {
                return false;
            }

            return dialogService.LastInstance == reference.Dialog.Instance && reference.InteractionId == 1;
        }, "Wait for dialog reference created.");

        Assert.IsNotNull(vm);

        AssertEx.AreEqual(expectedMessage, vm.Message.Trim(), ignoreLineEndingDifferences: true);

        await instance.DisposeAsync().DefaultTimeout();
    }

    [TestMethod]
    public async Task ReceiveData_ProgressDialogOpenAndCancel_OpenDialogAndSendResult()
    {
        // Arrange
        var interactionsChannel = Channel.CreateUnbounded<WatchInteractionsResponseUpdate>();
        var sendInteractionUpdatesChannel = Channel.CreateUnbounded<WatchInteractionsRequestUpdate>();

        DialogParameters? dialogParameters = null;
        var dashboardClient = new TestDashboardClient(isEnabled: true,
            interactionChannelProvider: () => interactionsChannel,
            sendInteractionUpdateChannel: sendInteractionUpdatesChannel);
        var dialogService = new TestDialogService(onShowDialog: (data, parameters) =>
        {
            dialogParameters = parameters;
            return Task.CompletedTask;
        });

        SetupInteractionProviderServices(dashboardClient: dashboardClient, dialogService: dialogService);

        // Act 1
        var cut = Render<Components.Interactions.InteractionsProvider>(builder =>
        {
            builder.Add(p => p.ViewportInformation, new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false));
        });

        var instance = cut.Instance;

        await interactionsChannel.Writer.WriteAsync(new WatchInteractionsResponseUpdate
        {
            InteractionId = 1,
            PrimaryButtonText = "Cancel",
            PromptProgress = new InteractionPromptProgress()
        });

        // Assert 1
        await AsyncTestHelpers.AssertIsTrueRetryAsync(() =>
        {
            var reference = instance._interactionDialogReference;
            if (reference == null)
            {
                return false;
            }

            return dialogService.LastInstance == reference.Dialog.Instance && reference.InteractionId == 1;
        }, "Wait for dialog reference created.");

        // Act 2 - click the cancel button
        Assert.IsNotNull(dialogParameters);

        await cut.InvokeAsync(() => dialogParameters.OnDialogResult.InvokeAsync(DialogResult.Ok(true))).DefaultTimeout();

        var update = await sendInteractionUpdatesChannel.Reader.ReadAsync();

        // Assert 2 - verify the server is notified with PromptProgress and Result = false
        Assert.AreEqual(1, update.InteractionId);
        Assert.AreEqual(WatchInteractionsRequestUpdate.KindOneofCase.PromptProgress, update.KindCase);
        Assert.IsFalse(update.PromptProgress.Result);

        await instance.DisposeAsync().DefaultTimeout();
    }

    [TestMethod]
    public async Task ReceiveData_ProgressDialogOpenAndCompletion_OpenAndCloseDialog()
    {
        // Arrange
        var interactionsChannel = Channel.CreateUnbounded<WatchInteractionsResponseUpdate>();

        var dashboardClient = new TestDashboardClient(isEnabled: true, interactionChannelProvider: () => interactionsChannel);
        var dialogService = new TestDialogService(onShowDialog: (data, parameters) => Task.CompletedTask);

        SetupInteractionProviderServices(dashboardClient: dashboardClient, dialogService: dialogService);

        // Act 1
        var cut = Render<Components.Interactions.InteractionsProvider>(builder =>
        {
            builder.Add(p => p.ViewportInformation, new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false));
        });

        var instance = cut.Instance;

        await interactionsChannel.Writer.WriteAsync(new WatchInteractionsResponseUpdate
        {
            InteractionId = 1,
            PromptProgress = new InteractionPromptProgress()
        });

        // Assert 1
        await AsyncTestHelpers.AssertIsTrueRetryAsync(() =>
        {
            var reference = instance._interactionDialogReference;
            if (reference == null)
            {
                return false;
            }

            return dialogService.LastInstance == reference.Dialog.Instance && reference.InteractionId == 1;
        }, "Wait for dialog reference created.");

        // Act 2 - server completes the interaction
        await interactionsChannel.Writer.WriteAsync(new WatchInteractionsResponseUpdate
        {
            InteractionId = 1,
            Complete = new InteractionComplete()
        });

        // Assert 2
        await AsyncTestHelpers.AssertIsTrueRetryAsync(() => instance._interactionDialogReference == null, "Wait for dialog reference dismissed.");

        await instance.DisposeAsync().DefaultTimeout();
    }

    private void SetupInteractionProviderServices(
        TestDashboardClient? dashboardClient = null,
        TestDialogService? dialogService = null,
        TestDashboardClient? selectedDashboardClient = null)
    {
        var loggerFactory = IntegrationTestHelpers.CreateLoggerFactory(_testOutputHelper);

        Services.AddLocalization();
        Services.AddFluentUIComponents();
        Services.AddSingleton<ILoggerFactory>(loggerFactory);

        Services.AddSingleton<IDialogService>(dialogService ?? new TestDialogService());
        Services.AddSingleton<IDashboardClient>(selectedDashboardClient ?? new TestDashboardClient());
        Services.AddKeyedSingleton<IDashboardClient>(DashboardClient.LiveAppHostServiceKey, dashboardClient ?? new TestDashboardClient());
        Services.AddSingleton<DashboardTelemetryService>();
        Services.AddSingleton(new DashboardTelemetryConfiguration { ReportedTelemetryEnabled = false });
        Services.AddSingleton<ComponentTelemetryContextProvider>();
        Services.AddSingleton<DimensionManager>();
        Services.AddScoped<DashboardDialogService>();
        Services.AddScoped<DashboardMessageBarService>();
        Services.AddScoped<ParameterInteractionState>();

        _messageBarProvider = Render<FluentMessageBarProvider>(builder =>
        {
            builder.Add(p => p.Section, DashboardUIHelpers.MessageBarSection);
        });
    }
}
