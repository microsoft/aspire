// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using Aspire.Dashboard.Model;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Backchannel;
using Aspire.Hosting.Pipelines;
using Aspire.Hosting.Resources;
using Microsoft.Extensions.Logging;

namespace Aspire.Hosting;

/// <summary>
/// Handles processing of parameter resources during application orchestration.
/// </summary>
public sealed class ParameterProcessor(
    ResourceNotificationService notificationService,
    ResourceLoggerService loggerService,
    IInteractionService interactionService,
    ILogger<ParameterProcessor> logger,
    DistributedApplicationExecutionContext executionContext,
    IDeploymentStateManager deploymentStateManager,
    IUserSecretsManager userSecretsManager)
{
    internal const string SaveToUserSecretsName = "SaveToUserSecrets";
    internal const string DeleteFromUserSecretsName = "DeleteFromUserSecrets";
    internal const string SetParameterValueName = "Value";
    private const string UserSecretsDocsUrl = "https://aka.ms/aspire/user-secrets";

    private readonly List<ParameterResource> _unresolvedParameters = [];
    private readonly Dictionary<ParameterResource, long> _unresolvedParameterVersions = [];
    private readonly HashSet<ParameterResource> _observedParameters = [];
    private readonly Dictionary<ParameterResource, SemaphoreSlim> _parameterUpdateLocks = [];
    private readonly object _observedParametersLock = new();
    private readonly object _unresolvedParametersLock = new();
    private CancellationTokenSource? _allParametersResolvedCts;
    private Task _allParametersResolvedCancellation = Task.CompletedTask;
    private Task? _parameterResolutionTask;

    /// <summary>
    /// AppHost-scoped history that records resolved secret parameter values so <c>aspire describe</c>/<c>watch</c>
    /// can redact them. Assigned by DI after construction (see <c>DistributedApplicationBuilder</c>) rather than
    /// injected through the public constructor, to keep the public API surface unchanged for backporting. Null when
    /// the processor is created outside the AppHost container (e.g. in unit tests), in which case recording is a
    /// no-op.
    /// </summary>
    internal SecretRedactionHistory? SecretRedactionHistory { get; set; }

    /// <summary>
    /// Clock used for the parameter start time. Assigned by DI after construction for the same reason as
    /// <see cref="SecretRedactionHistory"/>.
    /// </summary>
    internal TimeProvider TimeProvider { get; set; } = TimeProvider.System;

    /// <summary>
    /// Legacy user-secrets file that the AppHost can read in Development, independent of the current write location.
    /// </summary>
    internal string? LegacyUserSecretsFilePath { get; set; }

    /// <summary>
    /// Initializes parameter resources and handles unresolved parameters if interaction service is available.
    /// </summary>
    /// <param name="parameterResources">The parameter resources to initialize.</param>
    /// <param name="waitForResolution">Whether to wait for all parameters to be resolved before completing the returned Task.</param>
    /// <returns>A task that completes when all parameters are resolved (if waitForResolution is true) or when initialization is complete.</returns>
    public async Task InitializeParametersAsync(IEnumerable<ParameterResource> parameterResources, bool waitForResolution = false)
    {
        // Initialize all parameter resources by setting their WaitForValueTcs.
        // This allows them to be processed asynchronously later.
        foreach (var parameterResource in parameterResources)
        {
            ObserveParameterValueChanges(parameterResource);
            parameterResource.EnsureValueTask();

            await ProcessParameterAsync(parameterResource).ConfigureAwait(false);
        }

        // If interaction service is available, we can handle unresolved parameters.
        // This will allow the user to provide values for parameters that could not be initialized.
        if (interactionService.IsAvailable && HasUnresolvedParameters(_unresolvedParameters))
        {
            // Start the loop that will allow the user to specify values for unresolved parameters.
            var task = EnsureParameterResolutionTaskRunningAsync();

            if (waitForResolution)
            {
                await task.ConfigureAwait(false);
            }
        }
    }

    private Task EnsureParameterResolutionTaskRunningAsync()
    {
        lock (_unresolvedParametersLock)
        {
            if (_parameterResolutionTask is null)
            {
                var cts = new CancellationTokenSource();
                _allParametersResolvedCts = cts;
                _parameterResolutionTask = Task.Run(async () =>
                {
                    while (true)
                    {
                        var failed = false;
                        try
                        {
                            await HandleUnresolvedParametersAsync(_unresolvedParameters, cts.Token).ConfigureAwait(false);
                            logger.LogDebug("All unresolved parameters have been handled successfully.");
                        }
                        catch (OperationCanceledException) when (cts.IsCancellationRequested)
                        {
                        }
                        catch (Exception ex)
                        {
                            failed = true;
                            logger.LogError(ex, "Failed to handle unresolved parameters.");
                        }

                        bool canRestart;
                        Task cancellation;
                        lock (_unresolvedParametersLock)
                        {
                            canRestart = !failed || cts.IsCancellationRequested;
                            cancellation = _allParametersResolvedCancellation;
                            _allParametersResolvedCancellation = Task.CompletedTask;
                            _allParametersResolvedCts = null;
                        }

                        try
                        {
                            await cancellation.ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            logger.LogError(ex, "Failed to cancel resolved parameter interactions.");
                        }
                        finally
                        {
                            cts.Dispose();
                        }

                        lock (_unresolvedParametersLock)
                        {
                            // A clear can arrive while the canceled prompt or its callbacks are exiting.
                            // Recheck after both finish and keep the successor inside the same task so
                            // waitForResolution waits for it. Additions and shutdown share this lock,
                            // so a clear either joins this task or starts a new one, never losing a wakeup.
                            if (!canRestart || _unresolvedParameters.Count == 0)
                            {
                                _parameterResolutionTask = null;
                                return;
                            }

                            cts = new CancellationTokenSource();
                            _allParametersResolvedCts = cts;
                        }
                    }
                });
            }

            return _parameterResolutionTask;
        }
    }

    /// <summary>
    /// Initializes parameter resources by collecting dependent parameters from the distributed application model
    /// and handles unresolved parameters if interaction service is available.
    /// </summary>
    /// <remarks>
    /// When saving parameter values to deployment state in publish mode, parameters with missing values are skipped.
    /// </remarks>
    /// <param name="model">The distributed application model to collect parameters from.</param>
    /// <param name="waitForResolution">Whether to wait for all parameters to be resolved before completing the returned Task.</param>
    /// <param name="cancellationToken">The cancellation token to observe while waiting for parameters to be resolved.</param>
    /// <returns>A task that completes when all parameters are resolved (if waitForResolution is true) or when initialization is complete.</returns>
    public async Task InitializeParametersAsync(DistributedApplicationModel model, bool waitForResolution = false, CancellationToken cancellationToken = default)
    {
        var referencedParameters = new Dictionary<string, ParameterResource>();

        await CollectDependentParameterResourcesAsync(model, referencedParameters, cancellationToken).ConfigureAwait(false);

        // Combine explicit parameters with dependent parameters
        var explicitParameters = model.Resources.OfType<ParameterResource>();
        var dependentParameters = referencedParameters.Values.Where(p => !explicitParameters.Contains(p));
        var allParameters = explicitParameters.Concat(dependentParameters).ToList();

        if (allParameters.Any())
        {
            await InitializeParametersAsync(allParameters, waitForResolution).ConfigureAwait(false);
        }

        // In publish mode, save all parameter values at the end
        if (executionContext.IsPublishMode && allParameters.Any())
        {
            await SaveParametersToDeploymentStateAsync(allParameters, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task CollectDependentParameterResourcesAsync(DistributedApplicationModel model, Dictionary<string, ParameterResource> referencedParameters, CancellationToken cancellationToken)
    {
        foreach (var resource in model.Resources)
        {
            if (resource.IsExcludedFromPublish())
            {
                continue;
            }

            var dependencies = await resource.GetResourceDependenciesAsync(executionContext, ResourceDependencyDiscoveryMode.Recursive, cancellationToken).ConfigureAwait(false);
            foreach (var parameter in dependencies.OfType<ParameterResource>())
            {
                referencedParameters.TryAdd(parameter.Name, parameter);
            }
        }
    }

    private async Task ProcessParameterAsync(ParameterResource parameterResource)
    {
        // Add the "Set parameter" command if the app is running and the interaction service is available.
        // This command allows the user to set the parameter value at runtime.
        if (executionContext.IsRunMode && interactionService.IsAvailable && !parameterResource.Annotations.OfType<ResourceCommandAnnotation>().Any(a => a.Name.Equals(KnownResourceCommands.SetParameterCommand, StringComparisons.CommandName)))
        {
            AddSetParameterCommand(parameterResource);
        }

        try
        {
            if (parameterResource.GetCommittedValue() is not { } committedValue)
            {
                var result = parameterResource.InitialValue;
                var valueSource = ParameterValueSourceResolver.GetSourceInfo(result, userSecretsManager.FilePath, LegacyUserSecretsFilePath, parameterResource.Name, logger);
                committedValue = (result.Value, valueSource);
            }

            await parameterResource.SetValueFromSourceAsync(committedValue.Value, committedValue.Source, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Missing parameter values throw a MissingParameterValueException.
            if (interactionService.IsAvailable && ex is MissingParameterValueException)
            {
                // If interaction service is available, we can prompt the user to provide a value.
                // Add the parameter to unresolved parameters list.
                AddUnresolvedParameter(parameterResource, parameterResource.ValueChangeVersion);

                loggerService.GetLogger(parameterResource)
                    .LogWarning("Parameter resource {ResourceName} could not be initialized. Waiting for user input.", parameterResource.Name);
            }
            else
            {
                // If interaction service is not available, we log the error and set the state to error.
                await parameterResource.SetExceptionAsync(ex).ConfigureAwait(false);

                loggerService.GetLogger(parameterResource)
                    .LogError(ex, "Failed to initialize parameter resource {ResourceName}.", parameterResource.Name);
            }

            if (ex is MissingParameterValueException && interactionService.IsAvailable)
            {
                await UpdateParameterStateAsync(parameterResource, ex.Message, new(KnownResourceStates.ValueMissing, KnownResourceStateStyles.Warn), valueSource: null).ConfigureAwait(false);
            }
        }

        // Checked after reading the value so a default that is generated and saved to user secrets by that read is
        // reported as saved.
        await PublishSavedToUserSecretsFromStateAsync(parameterResource).ConfigureAwait(false);
    }

    private void ObserveParameterValueChanges(ParameterResource parameterResource)
    {
        lock (_observedParametersLock)
        {
            if (!_observedParameters.Add(parameterResource))
            {
                return;
            }

            parameterResource.ValueChanging += RecordSecretValueForRedaction;
            parameterResource.ValueChanged += OnParameterValueChangedAsync;
        }
    }

    private Task OnParameterValueChangedAsync(ParameterResource parameterResource, ParameterResourceValueChangedEventArgs eventArgs, CancellationToken cancellationToken)
    {
        return HandleParameterValueChangedAsync(parameterResource, eventArgs);
    }

    private async Task HandleParameterValueChangedAsync(ParameterResource parameterResource, ParameterResourceValueChangedEventArgs eventArgs)
    {
        var updateLock = GetParameterUpdateLock(parameterResource);
        // The value is already committed. Cancellation must not strand the latest version
        // without dashboard or unresolved-parameter updates after older observers skip it.
        await updateLock.WaitAsync().ConfigureAwait(false);

        try
        {
            if (eventArgs.Version != parameterResource.ValueChangeVersion)
            {
                return;
            }

            if (eventArgs.Exception is null)
            {
                OnParameterResolved(_unresolvedParameters, parameterResource);
                await UpdateParameterStateAsync(
                    parameterResource,
                    eventArgs.Value,
                    KnownResourceStates.Running,
                    eventArgs.Value is null ? null : eventArgs.ValueSource).ConfigureAwait(false);
                return;
            }

            if (eventArgs.Exception is MissingParameterValueException)
            {
                if (interactionService.IsAvailable && AddUnresolvedParameter(parameterResource, eventArgs.Version))
                {
                    _ = EnsureParameterResolutionTaskRunningAsync();
                }

                await UpdateParameterStateAsync(parameterResource, eventArgs.Exception.Message, new(KnownResourceStates.ValueMissing, KnownResourceStateStyles.Warn), valueSource: null).ConfigureAwait(false);
                return;
            }

            OnParameterResolved(_unresolvedParameters, parameterResource);
            await UpdateParameterStateAsync(parameterResource, eventArgs.Exception.Message, new("Error initializing parameter", KnownResourceStateStyles.Error), valueSource: null).ConfigureAwait(false);
        }
        finally
        {
            updateLock.Release();
        }
    }

    private SemaphoreSlim GetParameterUpdateLock(ParameterResource parameterResource)
    {
        lock (_observedParametersLock)
        {
            if (!_parameterUpdateLocks.TryGetValue(parameterResource, out var updateLock))
            {
                updateLock = new SemaphoreSlim(1, 1);
                _parameterUpdateLocks.Add(parameterResource, updateLock);
            }

            return updateLock;
        }
    }

    private void AddSetParameterCommand(ParameterResource parameterResource)
    {
        var valueInput = parameterResource.CreateInput(
            SetParameterValueName,
            required: true,
            dynamicLoading: new InputLoadOptions
            {
                AlwaysLoadOnStart = true,
                LoadCallback = context =>
                {
                    if (context.Input.Value is not null)
                    {
                        return Task.CompletedTask;
                    }

                    if (parameterResource.TryGetCurrentValue(out var existingValue))
                    {
                        context.Input.Value = existingValue;
                    }

                    return Task.CompletedTask;
                }
            });

        var saveInput = new InteractionInput
        {
            Name = SaveToUserSecretsName,
            InputType = InputType.Boolean,
            Label = InteractionStrings.ParametersInputsRememberLabel,
            Description = !userSecretsManager.IsAvailable
                ? string.Format(CultureInfo.CurrentCulture, InteractionStrings.ParametersInputsRememberDescriptionNotConfigured, "aspire secret set <key> <value>", UserSecretsDocsUrl)
                : string.Format(CultureInfo.CurrentCulture, InteractionStrings.ParametersInputsRememberDescriptionConfigured, UserSecretsDocsUrl),
            EnableDescriptionMarkdown = true,
            Disabled = !userSecretsManager.IsAvailable,
            DynamicLoading = new InputLoadOptions
            {
                AlwaysLoadOnStart = true,
                DependsOnInputs = [SetParameterValueName],
                LoadCallback = async context =>
                {
                    if (context.Input.Value is null)
                    {
                        var parameterSection = await deploymentStateManager.AcquireSectionAsync(parameterResource.ConfigurationKey, context.CancellationToken).ConfigureAwait(false);
                        if (parameterSection.Data.Count > 0)
                        {
                            context.Input.Value = "true";
                        }
                    }
                }
            }
        };

        parameterResource.Annotations.Add(new ResourceCommandAnnotation(
            name: KnownResourceCommands.SetParameterCommand,
            displayName: CommandStrings.SetParameterName,
            executeCommand: context => SetParameterCoreAsync(parameterResource, context.Arguments, context.CancellationToken),
            updateState: _ => ResourceCommandState.Enabled,
            displayDescription: CommandStrings.SetParameterDescription,
            arguments: [valueInput, saveInput],
            confirmationMessage: null,
            iconName: "Key",
            iconVariant: IconVariant.Regular,
            isHighlighted: true));

        var deleteFromSecretsInput = new InteractionInput
        {
            Name = DeleteFromUserSecretsName,
            InputType = InputType.Boolean,
            Label = InteractionStrings.ParametersInputsDeleteLabel,
            Description = string.Format(CultureInfo.CurrentCulture, InteractionStrings.ParametersInputsDeleteDescription, UserSecretsDocsUrl),
            EnableDescriptionMarkdown = true,
            Disabled = !userSecretsManager.IsAvailable,
            DynamicLoading = new InputLoadOptions
            {
                AlwaysLoadOnStart = true,
                LoadCallback = async context =>
                {
                    if (!userSecretsManager.IsAvailable)
                    {
                        context.Input.Disabled = true;
                        return;
                    }
                    var parameterSection = await deploymentStateManager.AcquireSectionAsync(parameterResource.ConfigurationKey, context.CancellationToken).ConfigureAwait(false);
                    context.Input.Disabled = parameterSection.Data.Count == 0;
                }
            }
        };

        parameterResource.Annotations.Add(new ResourceCommandAnnotation(
            name: KnownResourceCommands.DeleteParameterCommand,
            displayName: CommandStrings.DeleteParameterName,
            executeCommand: context => DeleteParameterCoreAsync(parameterResource, context.Arguments, context.CancellationToken),
            updateState: _ => HasParameterValue(parameterResource) ? ResourceCommandState.Enabled : ResourceCommandState.Hidden,
            displayDescription: CommandStrings.DeleteParameterDescription,
            arguments: [deleteFromSecretsInput],
            confirmationMessage: null,
            iconName: "Delete",
            iconVariant: IconVariant.Regular,
            isHighlighted: false));
    }

    private static bool HasParameterValue(ParameterResource parameterResource)
    {
        return parameterResource.TryGetCurrentValue(out _);
    }

    /// <summary>
    /// Prompts the user to set a value for a single parameter.
    /// </summary>
    /// <param name="parameterResource">The parameter resource to set the value for.</param>
    /// <param name="cancellationToken">The cancellation token to observe while waiting for the interaction to complete.</param>
    /// <returns>A task that completes when the user has set the value or canceled the interaction.</returns>
    public async Task SetParameterAsync(ParameterResource parameterResource, CancellationToken cancellationToken = default)
    {
        var input = parameterResource.CreateInput(SetParameterValueName);

        if (parameterResource.TryGetCurrentValue(out var existingValue))
        {
            input.Value = existingValue;
        }

        var parameterSection = await deploymentStateManager.AcquireSectionAsync(parameterResource.ConfigurationKey, cancellationToken).ConfigureAwait(false);
        var hasSavedState = parameterSection.Data.Count > 0 && input.Value is not null;
        var saveParameterInput = CreateSaveParameterInput(hasSavedState);

        var result = await interactionService.PromptInputsAsync(
            InteractionStrings.SetParameterTitle,
            InteractionStrings.SetParameterMessage,
            [input, saveParameterInput],
            new InputsDialogInteractionOptions
            {
                PrimaryButtonText = InteractionStrings.ParametersInputsPrimaryButtonText,
                ShowDismiss = true,
                EnableMessageMarkdown = true,
            },
            cancellationToken).ConfigureAwait(false);

        if (!result.Canceled)
        {
            await SetParameterCoreAsync(parameterResource, result.Data, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Sets the value for a parameter without prompting the user.
    /// </summary>
    /// <param name="parameterResource">The parameter resource to set the value for.</param>
    /// <param name="value">The value to use for the parameter.</param>
    /// <param name="saveToUserSecrets">
    /// A value indicating whether to persist the value to user secrets. This only takes effect in run mode.
    /// In publish mode it is ignored because parameter values are written to deployment state automatically
    /// once initialization completes (see <see cref="SaveParametersToDeploymentStateAsync"/>).
    /// </param>
    /// <param name="cancellationToken">The cancellation token to observe while updating state.</param>
    /// <returns>A task that completes when the value has been applied.</returns>
    public Task SetValueAsync(ParameterResource parameterResource, string value, bool saveToUserSecrets = false, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(parameterResource);
        ArgumentNullException.ThrowIfNull(value);

        return SetValueAndIgnoreResultAsync(parameterResource, value, saveToUserSecrets, ParameterValueSource.Programmatic, expectedVersion: null, cancellationToken);
    }

    /// <summary>
    /// Prompts the user to delete a parameter value.
    /// </summary>
    /// <param name="parameterResource">The parameter resource to delete the value for.</param>
    /// <param name="cancellationToken">The cancellation token to observe while waiting for the interaction to complete.</param>
    /// <returns>A task that completes when the user has deleted the value or canceled the interaction.</returns>
    public async Task DeleteParameterAsync(ParameterResource parameterResource, CancellationToken cancellationToken = default)
    {
        var parameterSection = await deploymentStateManager.AcquireSectionAsync(parameterResource.ConfigurationKey, cancellationToken).ConfigureAwait(false);
        var hasSavedState = parameterSection.Data.Count > 0;
        var message = string.Format(CultureInfo.CurrentCulture, InteractionStrings.DeleteParameterMessageWithName, $"`{parameterResource.Name}`");
        var deleteFromUserSecretsInput = new InteractionInput
        {
            Name = DeleteFromUserSecretsName,
            InputType = InputType.Boolean,
            Label = InteractionStrings.ParametersInputsDeleteLabel,
            Description = string.Format(CultureInfo.CurrentCulture, InteractionStrings.ParametersInputsDeleteDescription, UserSecretsDocsUrl),
            EnableDescriptionMarkdown = true
        };
        var inputs = hasSavedState ? [deleteFromUserSecretsInput] : Array.Empty<InteractionInput>();

        var result = await interactionService.PromptInputsAsync(
            InteractionStrings.DeleteParameterTitle,
            message,
            inputs,
            new InputsDialogInteractionOptions
            {
                PrimaryButtonText = InteractionStrings.DeleteParameterPrimaryButtonText,
                ShowDismiss = true,
                EnableMessageMarkdown = true,
            },
            cancellationToken).ConfigureAwait(false);

        if (result.Canceled)
        {
            return;
        }

        await DeleteParameterCoreAsync(parameterResource, result.Data, cancellationToken).ConfigureAwait(false);
    }

    // Renames the inputs whose generated names aren't unique, keeping every other input's name because a load callback
    // can read it. An input is named after its parameter, unless a name that's kept already uses that.
    private static void RenameInputsWithConflictingNames(
        List<(ParameterResource ParameterResource, InteractionInput Input, long Version)> resourceInputs,
        List<(ParameterResource ParameterResource, InteractionInput Input, long Version)> inputsToRename,
        bool showSaveToSecrets)
    {
        var nameCounts = resourceInputs
            .Select(i => i.Input.Name)
            .Concat(showSaveToSecrets ? [SaveToUserSecretsName] : [])
            .CountBy(name => name, StringComparers.InteractionInputName)
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparers.InteractionInputName);
        var conflicting = inputsToRename.Where(i => nameCounts[i.Input.Name] > 1).ToList();
        var usedNames = resourceInputs
            .Where(i => !conflicting.Any(c => ReferenceEquals(c.Input, i.Input)))
            .Select(i => i.Input.Name)
            .Concat(showSaveToSecrets ? [SaveToUserSecretsName] : [])
            .ToHashSet(StringComparers.InteractionInputName);

        foreach (var (parameter, input, _) in conflicting)
        {
            var name = parameter.Name;
            for (var suffix = 2; !usedNames.Add(name); suffix++)
            {
                name = $"{parameter.Name}{suffix}";
            }
            input.SetName(name);
        }
    }

    private InteractionInput CreateSaveParameterInput(bool hasExistingValue)
    {
        return new InteractionInput
        {
            Name = SaveToUserSecretsName,
            InputType = InputType.Boolean,
            Label = InteractionStrings.ParametersInputsRememberLabel,
            // Default to true if value already exists (was read from user secrets)
            Value = hasExistingValue ? "true" : null,
            Description = !userSecretsManager.IsAvailable
                ? string.Format(CultureInfo.CurrentCulture, InteractionStrings.ParametersInputsRememberDescriptionNotConfigured, "aspire secret set <key> <value>", UserSecretsDocsUrl)
                : string.Format(CultureInfo.CurrentCulture, InteractionStrings.ParametersInputsRememberDescriptionConfigured, UserSecretsDocsUrl),
            EnableDescriptionMarkdown = true,
            Disabled = !userSecretsManager.IsAvailable
        };
    }

    internal async Task<ExecuteCommandResult> SetParameterCoreAsync(ParameterResource parameterResource, InteractionInputCollection arguments, CancellationToken cancellationToken)
    {
        var value = arguments.GetString(SetParameterValueName);
        if (string.IsNullOrEmpty(value))
        {
            return CommandResults.Success();
        }

        var shouldSave = arguments[SaveToUserSecretsName].Value is { Length: > 0 } sv &&
            bool.TryParse(sv, out var s) && s;

        await SetValueAndIgnoreResultAsync(parameterResource, value, shouldSave, ParameterValueSource.UserInteraction, expectedVersion: null, cancellationToken).ConfigureAwait(false);

        return new ExecuteCommandResult { Success = true, Message = string.Format(CultureInfo.InvariantCulture, CommandStrings.ResourceSetParameter, parameterResource.Name) };
    }

    internal async Task<ExecuteCommandResult> DeleteParameterCoreAsync(ParameterResource parameterResource, InteractionInputCollection arguments, CancellationToken cancellationToken)
    {
        try
        {
            var deleteFromUserSecrets = arguments.TryGetByName(DeleteFromUserSecretsName, out var deleteFromUserSecretsInput) &&
                deleteFromUserSecretsInput.Value is { Length: > 0 } deleteInputValue &&
                bool.TryParse(deleteInputValue, out var shouldDelete) && shouldDelete;

            if (deleteFromUserSecrets)
            {
                var parameterSection = await deploymentStateManager.AcquireSectionAsync(parameterResource.ConfigurationKey, cancellationToken).ConfigureAwait(false);
                parameterSection.Data.Clear();
                await deploymentStateManager.DeleteSectionAsync(parameterSection, cancellationToken).ConfigureAwait(false);
                logger.LogInformation("Parameter value deleted from deployment state for {ParameterName}.", parameterResource.Name);
                await PublishSavedToUserSecretsAsync(parameterResource, isSaved: false).ConfigureAwait(false);

                loggerService.GetLogger(parameterResource)
                    .LogInformation("Parameter resource {ResourceName} value has been deleted from user secrets.", parameterResource.Name);
            }
            else
            {
                logger.LogInformation("Parameter value cleared for {ParameterName} (not deleted from user secrets).", parameterResource.Name);

                loggerService.GetLogger(parameterResource)
                    .LogInformation("Parameter resource {ResourceName} value has been cleared.", parameterResource.Name);
            }

            if (parameterResource.Required)
            {
                ObserveParameterValueChanges(parameterResource);
                await parameterResource.SetExceptionAsync(new MissingParameterValueException("Parameter value has been deleted."), cancellationToken).ConfigureAwait(false);
            }
            else
            {
                ObserveParameterValueChanges(parameterResource);
                await parameterResource.SetValueAsync(null, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to delete parameter {ParameterName} from deployment state.", parameterResource.Name);
            return CommandResults.Failure($"Failed to delete parameter '{parameterResource.Name}'.");
        }

        return new ExecuteCommandResult { Success = true, Message = string.Format(CultureInfo.InvariantCulture, CommandStrings.ResourceDeletedParameter, parameterResource.Name) };
    }

    private async Task SetValueAndIgnoreResultAsync(
        ParameterResource parameterResource,
        string inputValue,
        bool saveToUserSecrets,
        ParameterValueSource valueSource,
        long? expectedVersion,
        CancellationToken cancellationToken)
    {
        _ = await SetValueCoreAsync(parameterResource, inputValue, saveToUserSecrets, valueSource, expectedVersion, cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> SetValueCoreAsync(
        ParameterResource parameterResource,
        string inputValue,
        bool saveToUserSecrets,
        ParameterValueSource valueSource,
        long? expectedVersion,
        CancellationToken cancellationToken)
    {
        ObserveParameterValueChanges(parameterResource);
        var sourceInfo = new ParameterValueSourceInfo(valueSource == ParameterValueSource.UserInteraction
            ? KnownParameterValueSources.UserInput
            : KnownParameterValueSources.Code);
        bool valueWasSet;
        if (expectedVersion is { } version)
        {
            valueWasSet = await parameterResource.SetValueIfVersionAsync(inputValue, version, sourceInfo, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await parameterResource.SetValueFromSourceAsync(inputValue, sourceInfo, cancellationToken).ConfigureAwait(false);
            valueWasSet = true;
        }

        if (!valueWasSet)
        {
            return false;
        }

        var resolutionSource = valueSource == ParameterValueSource.UserInteraction ? "user interaction" : "code";
        loggerService.GetLogger(parameterResource)
            .LogInformation("Parameter resource {ResourceName} has been resolved via {ResolutionSource}.", parameterResource.Name, resolutionSource);

        // Persist to user secrets only when explicitly requested and running. In run mode the deployment
        // state manager is backed by user secrets; in publish mode it is file-backed and all parameter
        // values are saved together once initialization completes (see SaveParametersToDeploymentStateAsync),
        // so there is intentionally nothing to persist here for publish.
        if (executionContext.IsRunMode && saveToUserSecrets)
        {
            try
            {
                var slot = await deploymentStateManager.AcquireSectionAsync(parameterResource.ConfigurationKey, cancellationToken).ConfigureAwait(false);
                slot.SetValue(inputValue);
                await deploymentStateManager.SaveSectionAsync(slot, cancellationToken).ConfigureAwait(false);
                logger.LogInformation("Parameter value saved to deployment state for {ParameterName}.", parameterResource.Name);
                await PublishSavedToUserSecretsAsync(parameterResource, isSaved: true).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to save parameter {ParameterName} to deployment state.", parameterResource.Name);
            }
        }

        return true;
    }

    // Record a resolved secret value into the AppHost-scoped redaction history at the moment it is assigned or
    // replaced, so `aspire describe`/`watch` redacts it even before any backchannel connection has peeked it. The
    // describe path only observes a secret once a connection is open; a value assigned (and possibly replaced) before
    // the first connection would otherwise be absent from the history and leak from a lagging snapshot
    // (https://github.com/microsoft/aspire/issues/19241). No-op for non-secret parameters, empty values, or when no
    // history is wired (e.g. unit tests that construct the processor directly).
    private void RecordSecretValueForRedaction(ParameterResource parameterResource, string? value)
    {
        if (parameterResource.Secret && value is { Length: > 0 } && SecretRedactionHistory is { } history)
        {
            history.AddValues([value]);
        }
    }

    // Internal for testing purposes - allows passing specific parameters to test.
    internal async Task HandleUnresolvedParametersAsync(IList<ParameterResource> unresolvedParameters, CancellationToken allParametersResolvedToken)
    {
        var stateModified = false;

        // This method will continue in a loop until all unresolved parameters are resolved.
        while (!allParametersResolvedToken.IsCancellationRequested && HasUnresolvedParameters(unresolvedParameters))
        {
            var showNotification = executionContext.IsRunMode;
            var showSaveToSecrets = executionContext.IsRunMode;

            var proceedToInputs = true;

            if (showNotification)
            {
                // First we show a notification that there are unresolved parameters.
                var result = await interactionService.PromptNotificationAsync(
                    InteractionStrings.ParametersBarTitle,
                    InteractionStrings.ParametersBarMessage,
                    new NotificationInteractionOptions
                    {
                        Intent = MessageIntent.Warning,
                        PrimaryButtonText = InteractionStrings.ParametersBarPrimaryButtonText,
                        RelatedResourceNames = [.. GetUnresolvedParametersSnapshot(unresolvedParameters).Select(p => p.Parameter.Name)]
                    },
                    allParametersResolvedToken).ConfigureAwait(false);

                if (allParametersResolvedToken.IsCancellationRequested)
                {
                    break;
                }

                if (result.Canceled)
                {
                    logger.LogDebug("Unresolved parameters notification was dismissed. The notification will not be shown again.");

                    // OnParameterResolved cancels this token after the last parameter is resolved. Convert that
                    // cancellation into successful task completion so waitForResolution callers remain blocked
                    // without surfacing an OperationCanceledException.
                    var allParametersResolved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    using var registration = allParametersResolvedToken.Register(static state => ((TaskCompletionSource)state!).TrySetResult(), allParametersResolved);
                    await allParametersResolved.Task.ConfigureAwait(false);
                    break;
                }

                proceedToInputs = result.Data;
            }

            if (proceedToInputs)
            {
                // Now we build up a new form base on the unresolved parameters.
                var resourceInputs = new List<(ParameterResource ParameterResource, InteractionInput Input, long Version)>();
                var unresolvedParametersSnapshot = GetUnresolvedParametersSnapshot(unresolvedParameters);

                foreach (var (parameter, version) in unresolvedParametersSnapshot)
                {
                    // Create an input for each unresolved parameter.
                    var input = parameter.CreateInput();

                    // The dashboard shows the prompt in its parameter form by matching each input to the parameter it
                    // names here. Input names can't identify parameters: a kept generator name below can be the name of
                    // a different, already resolved parameter, and the form would then edit that parameter's own input
                    // while the prompt's input stays empty.
                    input.RelatedResourceName = parameter.Name;
                    resourceInputs.Add((parameter, input, version));
                }

                // Name the inputs after their parameters, like the set-parameter command names its input, rather than
                // whatever names WithCustomInput generators chose, because two custom inputs could otherwise share a
                // name in the same prompt. A custom input's load callback can read any input of the prompt by the name
                // its generator chose, through context.AllInputs. DependsOnInputs only schedules reloads, so it doesn't
                // say which names a callback reads, and the callback can't be rewritten. With any dynamically loaded
                // input in the prompt the generators' names are kept, except names that can't be shown because they
                // aren't unique, which no callback could read anyway.
                // The save-values checkbox appended below owns its name, and input names must be unique in a prompt, so
                // an input for a parameter that happens to share that name keeps the name its generator chose.
                var inputsToRename = resourceInputs
                    .Where(i => !string.Equals(i.Input.Name, i.ParameterResource.Name, StringComparisons.InteractionInputName))
                    .Where(i => !showSaveToSecrets || !string.Equals(i.ParameterResource.Name, SaveToUserSecretsName, StringComparisons.InteractionInputName))
                    .ToList();
                if (resourceInputs.Any(i => i.Input.DynamicLoading is not null))
                {
                    RenameInputsWithConflictingNames(resourceInputs, inputsToRename, showSaveToSecrets);
                }
                else
                {
                    foreach (var (parameter, input, _) in inputsToRename)
                    {
                        input.SetName(parameter.Name);
                    }
                }

                var inputs = resourceInputs.Select(i => i.Input).ToList();
                InteractionInput? saveParameters = null;

                if (showSaveToSecrets)
                {
                    saveParameters = CreateSaveParameterInput(hasExistingValue: false);
                    inputs.Add(saveParameters);
                }

                var message = executionContext.IsPublishMode
                    ? InteractionStrings.ParametersInputsMessagePublishMode
                    : string.Format(CultureInfo.CurrentCulture, InteractionStrings.ParametersInputsMessage, UserSecretsDocsUrl);

                var valuesPrompt = await interactionService.PromptInputsAsync(
                    InteractionStrings.ParametersInputsTitle,
                    message,
                    [.. inputs],
                    new InputsDialogInteractionOptions
                    {
                        PrimaryButtonText = InteractionStrings.ParametersInputsPrimaryButtonText,
                        ShowDismiss = true,
                        EnableMessageMarkdown = true,
                    },
                    allParametersResolvedToken).ConfigureAwait(false);

                if (allParametersResolvedToken.IsCancellationRequested)
                {
                    break;
                }

                if (!valuesPrompt.Canceled)
                {
                    var shouldSave = saveParameters?.Value is not null &&
                        bool.TryParse(saveParameters.Value, out var saveToDeploymentState) && saveToDeploymentState;

                    // Iterate through the unresolved parameters and set their values based on user input.
                    for (var i = resourceInputs.Count - 1; i >= 0; i--)
                    {
                        var (parameter, input, version) = resourceInputs[i];
                        var inputValue = input.Value;

                        if (string.IsNullOrEmpty(inputValue))
                        {
                            // If the input value is null, we skip this parameter.
                            continue;
                        }

                        // Applying the last value cancels allParametersResolvedToken via the resource observer.
                        // That token dismisses pending prompts; it must not cancel persistence of the accepted value.
                        var valueWasSet = await SetValueCoreAsync(
                            parameter,
                            inputValue,
                            shouldSave,
                            ParameterValueSource.UserInteraction,
                            version,
                            CancellationToken.None).ConfigureAwait(false);
                        if (!valueWasSet)
                        {
                            continue;
                        }

                        if (shouldSave)
                        {
                            stateModified = true;
                        }

                        // The version-checked observer owns the shared list. Persistence may have awaited
                        // while a newer assignment made the parameter unresolved again.
                        if (!ReferenceEquals(unresolvedParameters, _unresolvedParameters))
                        {
                            OnParameterResolved(unresolvedParameters, parameter);
                        }
                    }
                }
            }
        }

        if (stateModified)
        {
            logger.LogInformation("Parameter values saved to deployment state.");
        }
    }

    private void OnParameterResolved(IList<ParameterResource> unresolvedParameters, ParameterResource parameter)
    {
        if (ReferenceEquals(unresolvedParameters, _unresolvedParameters))
        {
            lock (_unresolvedParametersLock)
            {
                unresolvedParameters.Remove(parameter);
                _unresolvedParameterVersions.Remove(parameter);

                if (unresolvedParameters.Count == 0 && _allParametersResolvedCts is { IsCancellationRequested: false } cts)
                {
                    // Mark this generation canceled under the same lock as additions/restarts, but run
                    // callbacks asynchronously so interaction continuations cannot reenter under the lock.
                    _allParametersResolvedCancellation = cts.CancelAsync();
                }
            }

            return;
        }

        unresolvedParameters.Remove(parameter);
    }

    private bool AddUnresolvedParameter(ParameterResource parameter, long version)
    {
        lock (_unresolvedParametersLock)
        {
            if (_unresolvedParameters.Contains(parameter))
            {
                _unresolvedParameterVersions[parameter] = version;
                return false;
            }

            _unresolvedParameters.Add(parameter);
            _unresolvedParameterVersions.Add(parameter, version);
            return true;
        }
    }

    private bool HasUnresolvedParameters(IList<ParameterResource> unresolvedParameters)
    {
        if (ReferenceEquals(unresolvedParameters, _unresolvedParameters))
        {
            lock (_unresolvedParametersLock)
            {
                return unresolvedParameters.Count > 0;
            }
        }

        return unresolvedParameters.Count > 0;
    }

    private List<(ParameterResource Parameter, long Version)> GetUnresolvedParametersSnapshot(IList<ParameterResource> unresolvedParameters)
    {
        if (ReferenceEquals(unresolvedParameters, _unresolvedParameters))
        {
            lock (_unresolvedParametersLock)
            {
                return [.. unresolvedParameters.Select(parameter => (parameter, _unresolvedParameterVersions[parameter]))];
            }
        }

        return [.. unresolvedParameters.Select(parameter => (parameter, parameter.ValueChangeVersion))];
    }

    private enum ParameterValueSource
    {
        UserInteraction,
        Programmatic
    }

    private async Task SaveParametersToDeploymentStateAsync(IEnumerable<ParameterResource> parameters, CancellationToken cancellationToken)
    {
        var savedCount = 0;
        foreach (var parameter in parameters)
        {
            try
            {
                string? value;
                try
                {
                    value = await parameter.GetValueAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (MissingParameterValueException)
                {
                    // Publish can emit parameter references without requiring their values.
                    continue;
                }

                if (!string.IsNullOrEmpty(value))
                {
                    var slot = await deploymentStateManager.AcquireSectionAsync(parameter.ConfigurationKey, cancellationToken).ConfigureAwait(false);
                    slot.SetValue(value);
                    await deploymentStateManager.SaveSectionAsync(slot, cancellationToken).ConfigureAwait(false);
                    savedCount++;
                }
                else if (!parameter.Required && value is null)
                {
                    // An optional null is a resolved value, not a failed resolution. Remove the old value
                    // so the next publish does not reload it from deployment state.
                    var slot = await deploymentStateManager.AcquireSectionAsync(parameter.ConfigurationKey, cancellationToken).ConfigureAwait(false);
                    slot.Data.Clear();
                    await deploymentStateManager.DeleteSectionAsync(slot, cancellationToken).ConfigureAwait(false);
                    logger.LogInformation("Parameter value deleted from deployment state for {ParameterName}.", parameter.Name);
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to save parameter {ParameterName} to deployment state.", parameter.Name);
            }
        }

        if (savedCount > 0)
        {
            logger.LogInformation("{SavedCount} parameter values saved to deployment state.", savedCount);
        }
    }

    private async Task UpdateParameterStateAsync(ParameterResource parameterResource, string? value, ResourceStateSnapshot? state, ParameterValueSourceInfo? valueSource)
    {
        await notificationService.PublishUpdateAsync(parameterResource, s =>
        {
            var properties = value is null
                ? s.Properties.RemoveResourceProperty(KnownProperties.Parameter.Value)
                : s.Properties.SetResourcePropertyRange([parameterResource.CreateValueSnapshotProperty(value)]);

            properties = valueSource is { } source
                ? properties.SetResourcePropertyRange([ParameterResource.CreateValueSourceSnapshotProperty(source.Id)])
                : properties.RemoveResourceProperty(KnownProperties.Parameter.ValueSource);
            properties = valueSource?.FilePath is { } filePath
                ? properties.SetResourcePropertyRange([ParameterResource.CreateValueSourcePathSnapshotProperty(filePath)])
                : properties.RemoveResourceProperty(KnownProperties.Parameter.ValueSourcePath);

            // Start time tracks entry into Running, not when a value is set. An optional parameter can enter
            // Running without a value and stays Running when its value is cleared, keeping its start time.
            var isRunning = state?.Text == KnownResourceStates.Running;
            var wasRunning = s.State?.Text == KnownResourceStates.Running;
            var startTimeStamp = isRunning
                ? (wasRunning ? s.StartTimeStamp : null) ?? TimeProvider.GetUtcNow().UtcDateTime
                : (DateTime?)null;

            return s with
            {
                Properties = properties,
                State = state,
                StartTimeStamp = startTimeStamp
            };
        }).ConfigureAwait(false);
    }

    // In run mode the deployment state manager is backed by user secrets. Without a user secrets store nothing can be
    // saved, so the property is omitted rather than always reporting false.
    private bool IsSavedToUserSecretsTracked => executionContext.IsRunMode && userSecretsManager.IsAvailable;

    private async Task PublishSavedToUserSecretsFromStateAsync(ParameterResource parameterResource)
    {
        if (!IsSavedToUserSecretsTracked)
        {
            return;
        }

        bool isSaved;
        try
        {
            var parameterSection = await deploymentStateManager.AcquireSectionAsync(parameterResource.ConfigurationKey).ConfigureAwait(false);
            isSaved = parameterSection.Data.Count > 0;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to read saved state for parameter {ParameterName}.", parameterResource.Name);
            return;
        }

        await PublishSavedToUserSecretsAsync(parameterResource, isSaved).ConfigureAwait(false);
    }

    private async Task PublishSavedToUserSecretsAsync(ParameterResource parameterResource, bool isSaved)
    {
        if (!IsSavedToUserSecretsTracked)
        {
            return;
        }

        await notificationService.PublishUpdateAsync(parameterResource, s => s with
        {
            Properties = s.Properties.SetResourcePropertyRange([ParameterResource.CreateSavedToUserSecretsSnapshotProperty(isSaved)])
        }).ConfigureAwait(false);
    }
}
