// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIRECOMPUTE003
#pragma warning disable ASPIRECONTAINERRUNTIME001
#pragma warning disable ASPIREPIPELINES003
#pragma warning disable ASPIRESLICES001 // The pipeline implements scoped deployment.

using System.Diagnostics;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Text;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Pipelines.Internal;
using Aspire.Hosting.Publishing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Aspire.Hosting.Pipelines;

[DebuggerDisplay("{ToString(),nq}")]
internal sealed class DistributedApplicationPipeline : IDistributedApplicationPipeline
{
    internal const string ValidateBuildOnlyContainerReferencesStepName = "validate-build-only-container-references";

    private readonly List<PipelineStep> _steps = [];
    private readonly List<Func<PipelineConfigurationContext, Task>> _configurationCallbacks = [];

    // Store resolved pipeline data for diagnostics
    private List<PipelineStep>? _lastResolvedSteps;

    public DistributedApplicationPipeline()
    {
        // Dependency order
        // {verb} -> {user steps} -> {verb}-prereq

        // Initialize with a "deploy" step that has a no-op callback
        _steps.Add(new PipelineStep
        {
            Name = WellKnownPipelineSteps.Deploy,
            Description = "Aggregation step for all deploy operations. All deploy steps should be required by this step.",
            Action = _ => Task.CompletedTask,
        });

        var parameterPromptingStep = new PipelineStep
        {
            Name = WellKnownPipelineSteps.ProcessParameters,
            Description = "Prompts for parameter values before build, publish, or deployment operations.",
            Action = async context =>
            {
                var parameterProcessor = context.Services.GetRequiredService<ParameterProcessor>();
                var pipeline = context.PipelineContext;
                if (pipeline.SliceSelection is not { } slice)
                {
                    await parameterProcessor.InitializeParametersAsync(context.Model, waitForResolution: true, context.CancellationToken).ConfigureAwait(false);
                    return;
                }

                // A selected step can own a deployment target that isn't in the model.
                var resources = GetResourcesForExecution(pipeline)
                    .Concat(pipeline.SelectedSteps.Select(step => step.Resource).OfType<IResource>())
                    .Concat(slice.Resources.OfType<ParameterResource>())
                    .Distinct<IResource>(ReferenceEqualityComparer.Instance);
                await parameterProcessor.InitializeParametersForResourcesAsync(resources, includeDeploymentReferences: true, waitForResolution: true, context.CancellationToken).ConfigureAwait(false);
            }
        };
        parameterPromptingStep.RequiredBy(WellKnownPipelineSteps.DeployPrereq);
        parameterPromptingStep.RequiredBy(WellKnownPipelineSteps.BuildPrereq);
        parameterPromptingStep.RequiredBy(WellKnownPipelineSteps.PublishPrereq);
        _steps.Add(parameterPromptingStep);

        _steps.Add(new PipelineStep
        {
            Name = WellKnownPipelineSteps.DeployPrereq,
            Description = "Prerequisite step that runs before any deploy operations. Initializes deployment environment and manages deployment state.",
            Action = async context =>
            {
                // REVIEW: Break this up into smaller steps

                var hostEnvironment = context.Services.GetRequiredService<IHostEnvironment>();
                var options = context.Services.GetRequiredService<IOptions<PipelineOptions>>();

                context.Logger.LogInformation("Initializing deployment for environment '{EnvironmentName}'", hostEnvironment.EnvironmentName);
                var deploymentStateManager = context.Services.GetRequiredService<IDeploymentStateManager>();

                if (deploymentStateManager.StateFilePath is string stateFilePath &&
                    File.Exists(stateFilePath) &&
                    !options.Value.ClearCache)
                {
                    context.Logger.LogInformation("Deployment state will be loaded from: {StateFilePath}", stateFilePath);
                }
                else if (options.Value.ClearCache &&
                    deploymentStateManager.StateFilePath is string existingStateFilePath &&
                    (File.Exists(existingStateFilePath) ||
                     File.Exists(FileDeploymentStateManager.GetMigrationStatePath(existingStateFilePath))))
                {
                    var interactionService = context.Services.GetRequiredService<IInteractionService>();
                    if (interactionService.IsAvailable)
                    {
                        var result = await interactionService.PromptNotificationAsync(
                            "Clear Deployment State",
                            $"The deployment state for the '{hostEnvironment.EnvironmentName}' environment will be cleared. Do you want to continue?",
                            new NotificationInteractionOptions
                        {
                            Intent = MessageIntent.Confirmation,
                            ShowSecondaryButton = true,
                            ShowDismiss = false,
                            PrimaryButtonText = "Yes",
                            SecondaryButtonText = "No"
                        },
                        context.CancellationToken).ConfigureAwait(false);

                        if (result.Canceled || !result.Data)
                        {
                            context.Logger.LogInformation("User declined to clear deployment state. Canceling pipeline execution.");
                            throw new OperationCanceledException("Pipeline execution canceled by user.");
                        }
                    }

                    context.Logger.LogInformation("Clearing deployment state due to --clear-cache flag.");
                    await deploymentStateManager.ClearAllStateAsync(context.CancellationToken).ConfigureAwait(false);
                }

                var uniqueDeployTag = $"aspire-deploy-{DateTime.UtcNow:yyyyMMddHHmmss}";

                context.Logger.LogInformation("Setting default deploy tag '{Tag}' for compute resource(s).", uniqueDeployTag);

                // Resources that were built, will get this tag unless they have a custom ContainerImagePushOptionsCallbackAnnotation
                foreach (var resource in GetResourcesForExecution(context.PipelineContext).Where(resource => resource.RequiresImageBuild()))
                {
                    if (resource.Annotations.OfType<ContainerImagePushOptionsCallbackAnnotation>().Any())
                    {
                        continue;
                    }

                    resource.Annotations.Add(new ContainerImagePushOptionsCallbackAnnotation(context =>
                    {
                        context.Options.RemoteImageTag = uniqueDeployTag;
                    }));
                }
            }
        });

        // Add a default "build" step
        _steps.Add(new PipelineStep
        {
            Name = WellKnownPipelineSteps.Build,
            Description = "Aggregation step for all build operations. All build steps should be required by this step.",
            Action = _ => Task.CompletedTask,
        });

        _steps.Add(new PipelineStep
        {
            Name = WellKnownPipelineSteps.BuildPrereq,
            Description = "Prerequisite step that runs before any build operations.",
            Action = context => Task.CompletedTask
        });

        // Container runtime health check step. Checks if the Docker/Podman daemon is running.
        // Build steps that need a container runtime depend on this step via DependsOnSteps.
        // In interactive mode, prompts the user to start the runtime instead of failing immediately.
        _steps.Add(new PipelineStep
        {
            Name = WellKnownPipelineSteps.CheckContainerRuntime,
            Description = "Checks whether the container runtime (Docker/Podman) is running.",
            Action = async context =>
            {
                var runtimeResolver = context.Services.GetRequiredService<IContainerRuntimeResolver>();
                var containerRuntime = await runtimeResolver.ResolveAsync(context.CancellationToken).ConfigureAwait(false);
                var readiness = context.Services.GetRequiredService<ContainerRuntimeReadiness>();
                await readiness.EnsureRunningAsync(containerRuntime, context.CancellationToken).ConfigureAwait(false);
            }
        });

        // Add a default "Push" meta-step that all push steps should be required by
        // Push unconditionally depends on PushPrereq to ensure annotations are set up
        var pushStep = new PipelineStep
        {
            Name = WellKnownPipelineSteps.Push,
            Description = "Aggregation step for all push operations. All push steps should be required by this step.",
            Action = _ => Task.CompletedTask
        };
        pushStep.DependsOn(WellKnownPipelineSteps.PushPrereq);
        _steps.Add(pushStep);

        _steps.Add(new PipelineStep
        {
            Name = WellKnownPipelineSteps.PushPrereq,
            Description = "Prerequisite step that runs before any push operations.",
            Action = async context =>
            {
                foreach (var resource in GetResourcesForExecution(context.PipelineContext))
                {
                    if (!resource.RequiresImageBuildAndPush())
                    {
                        continue;
                    }

                    // Check if the resource is configured to save images as archives
                    // rather than pushing to a registry. These don't require a registry.
                    var buildOptionsContext = await resource.ProcessContainerBuildOptionsCallbackAsync(
                        context.Services,
                        context.Logger,
                        context.ExecutionContext,
                        context.CancellationToken).ConfigureAwait(false);

                    // Skip registry validation if Destination is explicitly set to Archive
                    if (buildOptionsContext.Destination == ContainerImageDestination.Archive)
                    {
                        // Ensure OutputPath is set when Destination is Archive
                        if (string.IsNullOrEmpty(buildOptionsContext.OutputPath))
                        {
                            throw new InvalidOperationException(
                                $"Resource '{resource.Name}' has Destination set to Archive but OutputPath is not configured. " +
                                $"Please set the OutputPath in the container build options.");
                        }
                        continue;
                    }

                    // Skip if resource already has a ContainerRegistryReferenceAnnotation (explicit WithContainerRegistry call)
                    if (resource.TryGetAnnotationsIncludingAncestorsOfType<ContainerRegistryReferenceAnnotation>(out var annotations) &&
                        annotations.Any())
                    {
                        continue;
                    }

                    // Skip if resource has a deployment target with a ContainerRegistry set
                    var deploymentTargetAnnotation = resource.GetDeploymentTargetAnnotation();
                    if (deploymentTargetAnnotation?.ContainerRegistry is not null)
                    {
                        continue;
                    }

                    // Check for RegistryTargetAnnotations (automatically added via BeforeStartEvent)
                    var registryTargetAnnotations = resource.Annotations.OfType<RegistryTargetAnnotation>().ToArray();

                    // When multiple registries exist, require explicit WithContainerRegistry call
                    if (registryTargetAnnotations.Length > 1)
                    {
                        var registryNames = string.Join(", ", registryTargetAnnotations.Select(a => a.Registry is IResource res ? res.Name : a.Registry.ToString()));
                        throw new InvalidOperationException(
                            $"Resource '{resource.Name}' requires image push but has multiple container registries available - '{registryNames}'. " +
                            $"Please specify which registry to use with '.WithContainerRegistry(registryBuilder)'.");
                    }

                    // When no registry is available, throw an error
                    if (registryTargetAnnotations.Length == 0)
                    {
                        throw new InvalidOperationException(
                            $"Resource '{resource.Name}' requires image push but no container registry is available. " +
                            $"Please add a container registry using 'builder.AddContainerRegistry(...)' or specify one with '.WithContainerRegistry(registryBuilder)'.");
                    }
                }
            },
        });

        // Add a default "Publish" aggregation step that all publish steps should be required by
        _steps.Add(new PipelineStep
        {
            Name = WellKnownPipelineSteps.Publish,
            Description = "Aggregation step for all publish operations. All publish steps should be required by this step.",
            Action = _ => Task.CompletedTask
        });

        _steps.Add(new PipelineStep
        {
            Name = WellKnownPipelineSteps.PublishPrereq,
            Description = "Prerequisite step that runs before any publish operations.",
            Action = _ => Task.CompletedTask,
        });

        _steps.Add(new PipelineStep
        {
            Name = ValidateBuildOnlyContainerReferencesStepName,
            Description = "Validates that build-only containers are consumed by another resource before publish or deploy.",
            Action = static context =>
            {
                ValidateBuildOnlyContainerReferences(context.PipelineContext);
                return Task.CompletedTask;
            },
            RequiredBySteps = [WellKnownPipelineSteps.PublishPrereq, WellKnownPipelineSteps.DeployPrereq],
        });

        // Add diagnostic step for dependency graph analysis
        _steps.Add(new PipelineStep
        {
            Name = WellKnownPipelineSteps.Diagnostics,
            Description = "Dumps dependency graph information for troubleshooting pipeline execution.",
            Action = async context =>
            {
                // Use the resolved pipeline data from the last ExecuteAsync call
                var stepsToAnalyze = _lastResolvedSteps ?? throw new InvalidOperationException(
                    "No resolved pipeline data available for diagnostics. Ensure that the pipeline has been executed before running diagnostics.");

                // Generate the diagnostic output using the resolved data
                DumpDependencyGraphDiagnostics(stepsToAnalyze, context);
            }
        });

        // Add the before-start step that runs during application startup
        _steps.Add(new PipelineStep
        {
            Name = WellKnownPipelineSteps.BeforeStart,
            Description = "Aggregation step for operations that run before the application starts.",
            Action = _ => Task.CompletedTask
        });

        _steps.Add(new PipelineStep
        {
            Name = WellKnownPipelineSteps.ValidateComputeEnvironments,
            Description = "Validates compute resource bindings before startup.",
            Action = static context =>
            {
                ValidateComputeEnvironmentBindings(context.Model);
                return Task.CompletedTask;
            },
            RequiredBySteps = [WellKnownPipelineSteps.BeforeStart],
        });

        // Add a "destroy" aggregation step for teardown operations
        _steps.Add(new PipelineStep
        {
            Name = WellKnownPipelineSteps.Destroy,
            Description = "Aggregation step for all destroy operations. All destroy steps should be required by this step.",
            Action = async context =>
            {
                // Full destroy clears all deployment state — parameters, Azure config, everything.
                // The next deploy starts completely fresh.
                var deploymentStateManager = context.Services.GetRequiredService<IDeploymentStateManager>();
                await deploymentStateManager.ClearAllStateAsync(context.CancellationToken).ConfigureAwait(false);
            },
        });

        _steps.Add(new PipelineStep
        {
            Name = WellKnownPipelineSteps.DestroyPrereq,
            Description = "Prerequisite step that runs before any destroy operations.",
            Action = _ => Task.CompletedTask,
        });
    }

    private static void ValidateComputeEnvironmentBindings(DistributedApplicationModel model)
    {
        // With multiple compute environments there is no unambiguous default. Surface a clear
        // error for any compute resource that hasn't been explicitly bound, rather than letting
        // the environments' steps silently skip it (which would result in the resource
        // never being deployed).

        var computeEnvironments = model.Resources.OfType<IComputeEnvironmentResource>().ToList();
        if (computeEnvironments.Count <= 1)
        {
            return;
        }

        var unboundResources = model.Resources
            .OfType<IComputeResource>()
            .Where(resource => resource.GetComputeEnvironment() is null)
            .ToList();

        if (unboundResources.Count == 0)
        {
            return;
        }

        var resourceNames = string.Join("', '", unboundResources.Select(resource => resource.Name));
        var environmentNames = string.Join("', '", computeEnvironments.Select(environment => environment.Name));
        throw new InvalidOperationException(
            $"Compute resource(s) '{resourceNames}' are not assigned to a compute environment, but the model contains multiple compute environments ('{environmentNames}'). " +
            $"Specify which environment each resource should target by calling 'WithComputeEnvironment' on the resource builder.");
    }

    private static IEnumerable<IResource> GetResourcesForExecution(PipelineContext context)
    {
        if (context.SliceSelection is null)
        {
            return context.Model.Resources;
        }

        var resourcesWithSteps = context.SelectedSteps.Select(step => step.Resource).OfType<IResource>()
            .ToHashSet<IResource>(ReferenceEqualityComparer.Instance);

        // Compute deployment steps can belong to a target that isn't in the application model.
        // Prerequisites such as assigning the deploy tag still act on the original resource.
        return context.Model.Resources.Where(resource => resourcesWithSteps.Contains(resource) ||
            resource.Annotations.OfType<DeploymentTargetAnnotation>().Any(annotation => resourcesWithSteps.Contains(annotation.DeploymentTarget)));
    }

    private static void ValidateBuildOnlyContainerReferences(PipelineContext context)
    {
        var resources = GetResourcesForExecution(context).Where(resource => !resource.IsExcludedFromPublish()).ToList();
        var buildOnlyContainers = resources
            .Where(resource => resource.IsBuildOnlyContainer() && resource.RequiresImageBuild())
            .ToList();

        if (buildOnlyContainers.Count == 0)
        {
            return;
        }

        var consumedBuildOnlyContainerNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var resource in resources)
        {
            foreach (var annotation in resource.Annotations.OfType<ContainerFilesDestinationAnnotation>())
            {
                if (!string.Equals(resource.Name, annotation.Source.Name, StringComparison.OrdinalIgnoreCase))
                {
                    consumedBuildOnlyContainerNames.Add(annotation.Source.Name);
                }
            }
        }

        var unconsumedBuildOnlyContainers = buildOnlyContainers
            .Where(resource => !consumedBuildOnlyContainerNames.Contains(resource.Name))
            .ToList();

        if (unconsumedBuildOnlyContainers.Count > 0)
        {
            var resourceNames = string.Join("', '", unconsumedBuildOnlyContainers.Select(resource => resource.Name));
            throw new DistributedApplicationException(
                $"Build-only container resource(s) '{resourceNames}' are not consumed by another resource and won't participate in publish or deploy. " +
                $"Reference them from another resource, for example using 'PublishWithContainerFiles' or 'PublishWithStaticFiles', or suppress this validation for the app by calling 'builder.Pipeline.DisableBuildOnlyContainerValidation()'.");
        }
    }

    public bool HasSteps => _steps.Count > 0;

    public void AddStep(string name,
        Func<PipelineStepContext, Task> action,
        object? dependsOn = null,
        object? requiredBy = null)
    {
        if (_steps.Any(s => s.Name == name))
        {
            throw new InvalidOperationException(
                $"A step with the name '{name}' has already been added to the pipeline.");
        }

        var step = new PipelineStep
        {
            Name = name,
            Action = action
        };

        if (dependsOn != null)
        {
            AddDependencies(step, dependsOn);
        }

        if (requiredBy != null)
        {
            AddRequiredBy(step, requiredBy);
        }

        _steps.Add(step);
    }

    private static void AddDependencies(PipelineStep step, object dependsOn)
    {
        if (dependsOn is string stepName)
        {
            step.DependsOn(stepName);
        }
        else if (dependsOn is IEnumerable<string> stepNames)
        {
            foreach (var name in stepNames)
            {
                step.DependsOn(name);
            }
        }
        else
        {
            throw new ArgumentException(
                $"The dependsOn parameter must be a string or IEnumerable<string>, but was {dependsOn.GetType().Name}.",
                nameof(dependsOn));
        }
    }

    private static void AddRequiredBy(PipelineStep step, object requiredBy)
    {
        if (requiredBy is string stepName)
        {
            step.RequiredBy(stepName);
        }
        else if (requiredBy is IEnumerable<string> stepNames)
        {
            foreach (var name in stepNames)
            {
                step.RequiredBy(name);
            }
        }
        else
        {
            throw new ArgumentException(
                $"The requiredBy parameter must be a string or IEnumerable<string>, but was {requiredBy.GetType().Name}.",
                nameof(requiredBy));
        }
    }

    public void AddStep(PipelineStep step)
    {
        if (_steps.Any(s => s.Name == step.Name))
        {
            throw new InvalidOperationException(
                $"A step with the name '{step.Name}' has already been added to the pipeline.");
        }

        _steps.Add(step);
    }

    public void AddPipelineConfiguration(Func<PipelineConfigurationContext, Task> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        _configurationCallbacks.Add(callback);
    }

    /// <summary>
    /// Creates a clone of this pipeline whose built-in steps are independent
    /// copies (with fresh <see cref="PipelineStep.DependsOnSteps"/> /
    /// <see cref="PipelineStep.RequiredBySteps"/> and final action lists).
    /// Configuration callbacks are shallow-copied — the same delegates are reused.
    /// </summary>
    /// <remarks>
    /// Used by <c>DistributedApplication</c> to run the BeforeStart phase against
    /// a throwaway pipeline instance so that step-graph mutations performed by
    /// <see cref="ResolveStepsAsync"/> (e.g. <see cref="NormalizeRequiredByToDependsOn"/>
    /// appending entries to <see cref="PipelineStep.DependsOnSteps"/> on built-in
    /// steps) do not leak into the singleton pipeline used later for publish.
    /// </remarks>
    internal DistributedApplicationPipeline Clone()
    {
        var clone = new DistributedApplicationPipeline();
        clone._steps.Clear();
        foreach (var step in _steps)
        {
            clone._steps.Add(step.Clone());
        }
        clone._configurationCallbacks.Clear();
        clone._configurationCallbacks.AddRange(_configurationCallbacks);
        return clone;
    }

    public async Task ExecuteAsync(PipelineContext context)
    {
        SetSliceSelection(context);
        var allSteps = await ResolveStepsAsync(context).ConfigureAwait(false);

        var (stepsToExecute, stepsByName) = FilterStepsForExecution(allSteps, context);
        if (stepsToExecute.Count == 0)
        {
            return;
        }
        context.SelectedSteps = stepsToExecute.AsReadOnly();

        // Build dependency graph and execute with readiness-based scheduler
        await ExecuteStepsAsTaskDag(stepsToExecute, stepsByName, context).ConfigureAwait(false);
    }

    internal static PipelineSliceSelection? ResolveSliceSelection(DistributedApplicationModel model, SliceDeploymentInvocation? invocation)
    {
        if (invocation is null || invocation.Slices.Count == 0)
        {
            return null;
        }

        var selection = SliceMembership.ResolveMembership(model, invocation.Slices);
        var resources = new HashSet<IResource>(selection.Members, ReferenceEqualityComparer.Instance);
        foreach (var member in selection.Members)
        {
            foreach (var deploymentTarget in member.Annotations.OfType<DeploymentTargetAnnotation>())
            {
                resources.Add(deploymentTarget.DeploymentTarget);
            }
        }

        // Report the declared casing so messages match the AppHost rather than the command line.
        var declaredNames = model.Resources.OfType<SliceDefinitionResource>()
            .Select(resource => resource.Definition.Name)
            .DistinctBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(name => name, StringComparer.OrdinalIgnoreCase);
        var slices = selection.Names.Select(name => declaredNames.GetValueOrDefault(name, name)).ToArray();
        return new PipelineSliceSelection(slices, resources);
    }

    /// <summary>
    /// Formats the selected slices for diagnostics, for example <c>slice 'catalog'</c> or
    /// <c>slices 'catalog', 'orders'</c>.
    /// </summary>
    internal static string FormatSlices(PipelineSliceSelection slice) =>
        $"{(slice.Slices.Count == 1 ? "slice" : "slices")} {string.Join(", ", slice.Slices.Select(name => $"'{name}'"))}";

    /// <summary>
    /// Names the selection as a whole in diagnostics: <c>the slice</c> or <c>the selected slices</c>.
    /// </summary>
    private static string FormatSelectionScope(PipelineSliceSelection slice) =>
        slice.Slices.Count == 1 ? "the slice" : "the selected slices";

    /// <summary>
    /// Executes a specific pipeline step and all its dependencies sequentially.
    /// </summary>
    /// <param name="stepName">The name of the step to execute.</param>
    /// <param name="context">The pipeline context for execution.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    internal async Task ExecuteStepSequentiallyAsync(
        string stepName,
        PipelineContext context)
    {
        SetSliceSelection(context);
        // Validate references only for the steps that will execute. Steps outside the target's
        // closure may depend on steps that do not exist yet, such as deployment-target provisioning
        // steps materialized while before-start runs; ExecuteAsync validates the full graph later.
        var allSteps = await ResolveStepsAsync(context, validateStepReferences: false).ConfigureAwait(false);

        if (allSteps.Count == 0)
        {
            return;
        }

        var allStepsByName = allSteps.ToDictionary(s => s.Name, StringComparer.Ordinal);

        if (!allStepsByName.TryGetValue(stepName, out var targetStep))
        {
            var availableSteps = string.Join(", ", allSteps.Select(s => $"'{s.Name}'"));
            throw new InvalidOperationException(
                $"Step '{stepName}' not found in pipeline. Available steps: {availableSteps}");
        }

        var stepsToExecute = ComputeTransitiveDependencies(targetStep, allStepsByName);
        ValidateStepReferences(stepsToExecute, allStepsByName);
        if (context.SliceSelection is { } slice)
        {
            ValidateSliceSteps(stepsToExecute, context.Model, slice, preparing: true);
        }
        context.SelectedSteps = stepsToExecute.AsReadOnly();

        await ExecuteStepsSequentially(stepsToExecute, context).ConfigureAwait(false);
    }

    /// <summary>
    /// Resolves all pipeline steps (from built-in steps and resource annotations),
    /// normalizes RequiredBy relationships to DependsOn, and validates the steps
    /// without executing them. The returned list is in collection order; use
    /// <see cref="GetTopologicalOrder"/> to obtain execution order.
    /// </summary>
    /// <param name="context">The pipeline context used to resolve the steps.</param>
    /// <param name="validateStepReferences">
    /// <see langword="true"/> to require every DependsOn and RequiredBy reference in the pipeline to name
    /// a resolved step. <see langword="false"/> skips that check (and RequiredBy references to unresolved
    /// steps) so the caller can validate only the steps it executes.
    /// </param>
    internal async Task<List<PipelineStep>> ResolveStepsAsync(PipelineContext context, bool validateStepReferences = true)
    {
        var annotationSteps = await CollectStepsFromAnnotationsAsync(context).ConfigureAwait(false);
        // Configuration callbacks are run on every resolution, so give them fresh built-in steps instead
        // of retaining dependency and final-action mutations from an earlier list or execute request.
        var allSteps = _steps.Select(step => step.Clone()).Concat(annotationSteps).ToList();

        // Execute configuration callbacks even if there are no steps
        // This allows callbacks to run validation or other logic
        await ExecuteConfigurationCallbacksAsync(context, allSteps).ConfigureAwait(false);

        if (allSteps.Count == 0)
        {
            return allSteps;
        }

        var allStepsByName = ValidateUniqueStepNames(allSteps);

        if (validateStepReferences)
        {
            ValidateStepReferences(allSteps, allStepsByName);
        }

        // Convert RequiredBy relationships to DependsOn relationships before filtering
        NormalizeRequiredByToDependsOn(allSteps, allStepsByName, ignoreUnknownRequiredBy: !validateStepReferences);

        // Capture resolved pipeline data for diagnostics (before filtering)
        _lastResolvedSteps = allSteps;

        return allSteps;
    }

    /// <summary>
    /// Converts all RequiredBy relationships to their equivalent DependsOn relationships.
    /// If step A is required by step B, this adds step A as a dependency of step B.
    /// </summary>
    private static void NormalizeRequiredByToDependsOn(
        List<PipelineStep> steps,
        Dictionary<string, PipelineStep> stepsByName,
        bool ignoreUnknownRequiredBy = false)
    {
        foreach (var step in steps)
        {
            foreach (var requiredByStep in step.RequiredBySteps)
            {
                if (!stepsByName.TryGetValue(requiredByStep, out var requiredByStepObj))
                {
                    if (ignoreUnknownRequiredBy)
                    {
                        continue;
                    }

                    throw new InvalidOperationException(
                        $"Step '{step.Name}' is required by unknown step '{requiredByStep}'");
                }

                // Add the inverse relationship: if step A is required by step B,
                // then step B depends on step A
                if (!requiredByStepObj.DependsOnSteps.Contains(step.Name))
                {
                    requiredByStepObj.DependsOnSteps.Add(step.Name);
                }
            }
        }
    }

    private static (List<PipelineStep> StepsToExecute, Dictionary<string, PipelineStep> StepsByName) FilterStepsForExecution(
        List<PipelineStep> allSteps,
        PipelineContext context)
    {
        var pipelineOptions = context.Services.GetService<IOptions<PipelineOptions>>()?.Value;
        var stepName = pipelineOptions?.Step;
        var allStepsByName = allSteps.ToDictionary(s => s.Name, StringComparer.Ordinal);

        if (context.SliceSelection is { } slice)
        {
            var scopedSteps = FilterSliceSteps(allSteps, allStepsByName, context.Model, slice);
            context.Logger.LogInformation("Deploying {Slices} with pipeline steps: {Steps}", FormatSlices(slice), string.Join(", ", scopedSteps.Select(step => step.Name)));
            return (scopedSteps, scopedSteps.ToDictionary(step => step.Name, StringComparer.Ordinal));
        }

        if (allSteps.Count == 0)
        {
            return (allSteps, allStepsByName);
        }

        if (string.IsNullOrWhiteSpace(stepName))
        {
            return (allSteps, allStepsByName);
        }

        if (!allStepsByName.TryGetValue(stepName, out var targetStep))
        {
            var availableSteps = string.Join(", ", allSteps.Select(s => $"'{s.Name}'"));
            throw new InvalidOperationException(
                $"Step '{stepName}' not found in pipeline. Available steps: {availableSteps}");
        }

        // Compute transitive dependencies of the target step (includes the target step itself)
        // Since RequiredBy relationships have been normalized to DependsOn,
        // this automatically includes all steps that the target depends on
        var stepsToExecute = ComputeTransitiveDependencies(targetStep, allStepsByName);

        var filteredStepsByName = stepsToExecute.ToDictionary(s => s.Name, StringComparer.Ordinal);
        return (stepsToExecute, filteredStepsByName);
    }

    private static void SetSliceSelection(PipelineContext context)
    {
        var options = context.Services.GetService<IOptions<PipelineOptions>>()?.Value;
        var invocation = context.Services.GetService<SliceDeploymentInvocation>();
        context.SliceSelection = ResolveSliceSelection(context.Model, invocation);
        if (context.SliceSelection is not { } slice)
        {
            if (invocation?.Step == SliceDeploymentInvocation.StepName || options?.Step == SliceDeploymentInvocation.StepName)
            {
                throw new DistributedApplicationException("A scoped deployment requires --slice.");
            }

            return;
        }

        if (!context.ExecutionContext.IsPublishMode)
        {
            throw new DistributedApplicationException("A slice can only be selected for the 'deploy-slice' pipeline step.");
        }

        if (options?.ClearCache == true)
        {
            throw new DistributedApplicationException("A scoped deployment cannot use --clear-cache.");
        }

        ValidateSliceResources(slice);
    }

    internal static void ValidateSliceResources(PipelineSliceSelection slice)
    {
        foreach (var resource in slice.Resources)
        {
            ValidateSliceEnvironment(resource as IComputeEnvironmentResource ?? resource.GetComputeEnvironment());
            foreach (var target in resource.Annotations.OfType<DeploymentTargetAnnotation>())
            {
                ValidateSliceEnvironment(target.ComputeEnvironment);
            }
        }
    }

    private static void ValidateSliceEnvironment(IComputeEnvironmentResource? environment)
    {
        if (environment is not null && !environment.HasAnnotationOfType<SliceDeploymentSupportAnnotation>())
        {
            throw new DistributedApplicationException($"Compute environment '{environment.Name}' does not support scoped deployment.");
        }
    }

    private static List<PipelineStep> FilterSliceSteps(
        List<PipelineStep> allSteps,
        Dictionary<string, PipelineStep> allStepsByName,
        DistributedApplicationModel model,
        PipelineSliceSelection slice)
    {
        // Seed only from steps a full deploy would run. A selected resource can also own steps that
        // only destroy or publish require, and ownership alone mustn't pull those into a deploy.
        var deploySteps = allStepsByName.TryGetValue(WellKnownPipelineSteps.Deploy, out var deployStep)
            ? ComputeTransitiveDependencies(deployStep, allStepsByName).Select(step => step.Name).ToHashSet(StringComparer.Ordinal)
            : [];
        var seeds = allSteps.Where(step => deploySteps.Contains(step.Name) &&
            step.Resource is { } resource && slice.Resources.Contains(resource) &&
            (resource is not IComputeEnvironmentResource environment || IsAllowedEnvironmentStep(environment, step, preparing: false))).ToList();
        if (seeds.Count == 0)
        {
            var description = FormatSlices(slice);
            throw new DistributedApplicationException($"{char.ToUpperInvariant(description[0])}{description[1..]} {(slice.Slices.Count == 1 ? "has" : "have")} no deployable resources.");
        }

        var steps = ComputeTransitiveDependencies(seeds, allStepsByName);
        if (deployStep is not null)
        {
            // Deploy can have app-wide dependencies that don't belong to a resource. Don't
            // skip those silently or run them without a dependency from the scoped graph.
            var scopedStepNames = steps.Select(step => step.Name).ToHashSet(StringComparer.Ordinal);
            var omittedAppWideSteps = deployStep.DependsOnSteps
                .Where(name => !scopedStepNames.Contains(name) && allStepsByName[name].Resource is null)
                .ToArray();
            if (omittedAppWideSteps.Length > 0)
            {
                var stepLabel = omittedAppWideSteps.Length == 1 ? "step" : "steps";
                var names = string.Join(", ", omittedAppWideSteps.Select(name => $"'{name}'"));
                throw new DistributedApplicationException($"Deploying {FormatSlices(slice)} would skip app-wide pipeline {stepLabel} {names}. Run a full 'aspire deploy'.");
            }
        }

        ValidateSliceSteps(steps, model, slice, preparing: false);
        return GetTopologicalOrder(steps);
    }

    private static bool IsAllowedEnvironmentStep(IComputeEnvironmentResource environment, PipelineStep step, bool preparing) =>
        environment.TryGetLastAnnotation<SliceDeploymentSupportAnnotation>(out var support) &&
        (preparing ? support.PreparationSteps : support.DeploymentSteps).Contains(step.Name);

    private static void ValidateSliceSteps(List<PipelineStep> steps, DistributedApplicationModel model, PipelineSliceSelection slice, bool preparing)
    {
        var computeResources = model.GetComputeResources().ToHashSet<IResource>(ReferenceEqualityComparer.Instance);
        var deploymentTargets = model.Resources
            .SelectMany(owner => owner.Annotations.OfType<DeploymentTargetAnnotation>().Select(target => (Owner: owner, Target: target)))
            .ToLookup(pair => pair.Target.DeploymentTarget, ReferenceEqualityComparer.Instance);

        foreach (var step in steps)
        {
            if (step.Name is WellKnownPipelineSteps.Deploy or WellKnownPipelineSteps.Build or WellKnownPipelineSteps.Push or "provision-azure-bicep-resources" ||
                step.Name.StartsWith("destroy", StringComparison.OrdinalIgnoreCase) ||
                step.Name.StartsWith("publish", StringComparison.OrdinalIgnoreCase))
            {
                throw new DistributedApplicationException($"Deploying {FormatSlices(slice)} cannot run pipeline step '{step.Name}' because it is not scoped to {FormatSelectionScope(slice)}.");
            }

            if (step.Resource is not { } resource)
            {
                continue;
            }

            if (resource is IComputeEnvironmentResource environment)
            {
                ValidateSliceEnvironment(environment);
                if (!IsAllowedEnvironmentStep(environment, step, preparing))
                {
                    throw new DistributedApplicationException($"Deploying {FormatSlices(slice)} cannot run pipeline step '{step.Name}' owned by compute environment '{resource.Name}' because the step does not support scoped deployment.");
                }
            }

            if ((!slice.Resources.Contains(resource) &&
                 (resource is IComputeResource || computeResources.Contains(resource) || deploymentTargets.Contains(resource))) ||
                deploymentTargets[resource].Any(pair => !slice.Resources.Contains(pair.Owner)))
            {
                throw new DistributedApplicationException($"Deploying {FormatSlices(slice)} requires deploying '{resource.Name}', which is outside {FormatSelectionScope(slice)}. Add it to a selected slice or run a full 'aspire deploy'.");
            }

            foreach (var (_, target) in deploymentTargets[resource])
            {
                if (preparing || target.ComputeEnvironment is null)
                {
                    throw new DistributedApplicationException($"Deploying {FormatSlices(slice)} cannot run pipeline step '{step.Name}' owned by deployment target '{resource.Name}' during this phase or without a compute environment.");
                }
                ValidateSliceEnvironment(target.ComputeEnvironment);
            }
        }
    }

    internal static List<PipelineStep> ComputeTransitiveDependencies(
        PipelineStep step,
        Dictionary<string, PipelineStep> stepsByName) => ComputeTransitiveDependencies([step], stepsByName);

    private static List<PipelineStep> ComputeTransitiveDependencies(
        IEnumerable<PipelineStep> steps,
        Dictionary<string, PipelineStep> stepsByName)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<PipelineStep>();

        void Visit(string stepName)
        {
            if (!visited.Add(stepName))
            {
                return;
            }

            if (!stepsByName.TryGetValue(stepName, out var currentStep))
            {
                return;
            }

            foreach (var dependency in currentStep.DependsOnSteps)
            {
                Visit(dependency);
            }

            result.Add(currentStep);
        }

        foreach (var step in steps)
        {
            Visit(step.Name);
        }

        return result;
    }

    private static async Task<List<PipelineStep>> CollectStepsFromAnnotationsAsync(PipelineContext context)
    {
        var steps = new List<PipelineStep>();

        foreach (var resource in context.Model.Resources)
        {
            var annotations = resource.Annotations
                .OfType<PipelineStepAnnotation>();

            foreach (var annotation in annotations)
            {
                var factoryContext = new PipelineStepFactoryContext
                {
                    PipelineContext = context,
                    Resource = resource
                };

                var annotationSteps = await annotation.CreateStepsAsync(factoryContext).ConfigureAwait(false);
                foreach (var step in annotationSteps)
                {
                    steps.Add(step);
                    step.Resource ??= resource;
                }
            }
        }

        return steps;
    }

    private async Task ExecuteConfigurationCallbacksAsync(
        PipelineContext pipelineContext,
        List<PipelineStep> allSteps)
    {
        // Collect callbacks from the pipeline itself
        var callbacks = new List<Func<PipelineConfigurationContext, Task>>();

        callbacks.AddRange(_configurationCallbacks);

        // Collect callbacks from resource annotations
        foreach (var resource in pipelineContext.Model.Resources)
        {
            var annotations = resource.Annotations.OfType<PipelineConfigurationAnnotation>();
            foreach (var annotation in annotations)
            {
                callbacks.Add(annotation.Callback);
            }
        }

        // Execute all callbacks
        if (callbacks.Count > 0)
        {
            var configContext = new PipelineConfigurationContext
            {
                Logger = pipelineContext.Logger,
                Services = pipelineContext.Services,
                Steps = allSteps.AsReadOnly(),
                Model = pipelineContext.Model
            };

            foreach (var callback in callbacks)
            {
                await callback(configContext).ConfigureAwait(false);
            }
        }
    }

    private static Dictionary<string, PipelineStep> ValidateUniqueStepNames(IEnumerable<PipelineStep> steps)
    {
        var stepsByName = new Dictionary<string, PipelineStep>(StringComparer.Ordinal);

        foreach (var step in steps)
        {
            if (!stepsByName.TryAdd(step.Name, step))
            {
                throw new InvalidOperationException(
                    $"Duplicate step name: '{step.Name}'");
            }
        }

        return stepsByName;
    }

    private static void ValidateStepReferences(
        IEnumerable<PipelineStep> steps,
        Dictionary<string, PipelineStep> stepsByName)
    {
        foreach (var step in steps)
        {
            foreach (var dependency in step.DependsOnSteps)
            {
                if (!stepsByName.ContainsKey(dependency))
                {
                    throw new InvalidOperationException(
                        $"Step '{step.Name}' depends on unknown step '{dependency}'");
                }
            }

            foreach (var requiredBy in step.RequiredBySteps)
            {
                if (!stepsByName.ContainsKey(requiredBy))
                {
                    throw new InvalidOperationException(
                        $"Step '{step.Name}' is required by unknown step '{requiredBy}'");
                }
            }
        }
    }

    /// <summary>
    /// Executes pipeline steps by building a Task DAG where each step waits on its dependencies.
    /// Failed steps prevent dependent steps from executing, while independent steps continue running.
    /// </summary>
    private static async Task ExecuteStepsAsTaskDag(
        List<PipelineStep> steps,
        Dictionary<string, PipelineStep> stepsByName,
        PipelineContext context)
    {
        // Validate no cycles exist in the dependency graph
        ValidateDependencyGraph(steps, stepsByName);

        // Create a TaskCompletionSource for each step
        var stepCompletions = new Dictionary<string, TaskCompletionSource>(steps.Count, StringComparer.Ordinal);
        var stepHierarchyByName = GetStepHierarchyByStep(steps, stepsByName);
        foreach (var step in steps)
        {
            stepCompletions[step.Name] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        // Execute a step after its dependencies complete
        async Task ExecuteStepWithDependencies(PipelineStep step)
        {
            var stepTcs = stepCompletions[step.Name];

            // Wait for all dependencies to complete (will throw if any dependency failed)
            if (step.DependsOnSteps.Count > 0)
            {
                try
                {
                    var depTasks = step.DependsOnSteps
                        .Where(stepCompletions.ContainsKey)
                        .Select(depName => stepCompletions[depName].Task);
                    await Task.WhenAll(depTasks).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    // Find all dependencies that failed
                    var failedDeps = step.DependsOnSteps
                        .Where(depName => stepCompletions.ContainsKey(depName) && stepCompletions[depName].Task.IsFaulted)
                        .ToList();

                    var message = failedDeps.Count > 0
                        ? $"Step '{step.Name}' cannot run because {(failedDeps.Count == 1 ? "dependency" : "dependencies")} {string.Join(", ", failedDeps.Select(d => $"'{d}'"))} failed"
                        : $"Step '{step.Name}' cannot run because a dependency failed";

                    // Wrap the dependency failure with context about this step
                    var wrappedException = new InvalidOperationException(message, ex);
                    stepTcs.TrySetException(wrappedException);
                    return;
                }
            }

            try
            {
                var activityReporter = context.Services.GetRequiredService<IPipelineActivityReporter>();
                var stepHierarchy = stepHierarchyByName.GetValueOrDefault(step.Name);
                var reportingStep = await activityReporter.CreateStepAsync(step.Name, stepHierarchy.ParentStepName, stepHierarchy.Level, context.CancellationToken).ConfigureAwait(false);

                await using (reportingStep.ConfigureAwait(false))
                {
                    var stepContext = new PipelineStepContext
                    {
                        PipelineContext = context,
                        ReportingStep = reportingStep
                    };

                    try
                    {
                        PipelineLoggerProvider.CurrentStep = reportingStep;

                        await ExecuteStepAsync(step, stepContext).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        stepContext.Logger.LogError(ex, "Step '{StepName}' failed.", step.Name);

                        // Report the failure to the activity reporter before disposing
                        await reportingStep.FailAsync(ex.Message).ConfigureAwait(false);
                        throw;
                    }
                    finally
                    {
                        PipelineLoggerProvider.CurrentStep = null;
                    }
                }

                stepTcs.TrySetResult();
            }
            catch (Exception ex)
            {
                // Execution failure - mark as faulted so dependent steps won't run.
                // Independent steps continue — the dependency graph handles blocking.
                stepTcs.TrySetException(ex);
                throw;
            }
        }

        // Start all steps (they'll wait on their dependencies internally)
        var allStepTasks = new Task[steps.Count];
        for (var i = 0; i < steps.Count; i++)
        {
            var step = steps[i];
            allStepTasks[i] = Task.Run(() => ExecuteStepWithDependencies(step));
        }

        // Wait for all steps to complete (or fail)
        try
        {
            await Task.WhenAll(allStepTasks).ConfigureAwait(false);
        }
        catch
        {
            // Collect all failed steps and their names
            var failures = allStepTasks
                .Where(t => t.IsFaulted)
                .Select(t => t.Exception!)
                .SelectMany(ae => ae.InnerExceptions)
                .ToList();

            if (failures.Count > 1)
            {
                // Match failures to steps to get their names
                var failedStepNames = new List<string>();
                for (var i = 0; i < allStepTasks.Length; i++)
                {
                    if (allStepTasks[i].IsFaulted)
                    {
                        failedStepNames.Add(steps[i].Name);
                    }
                }

                var message = failedStepNames.Count > 0
                    ? $"Multiple pipeline steps failed: {string.Join(", ", failedStepNames.Distinct())}"
                    : "Multiple pipeline steps failed.";

                throw new AggregateException(message, failures);
            }

            // Single failure - just rethrow
            throw;
        }
    }

    /// <summary>
    /// Executes pipeline steps sequentially in topological order.
    /// Each step waits for the previous step to complete before starting.
    /// </summary>
    private static async Task ExecuteStepsSequentially(
        List<PipelineStep> steps,
        PipelineContext context)
    {
        // Validate no cycles exist in the dependency graph
        var stepsByName = steps.ToDictionary(s => s.Name, StringComparer.Ordinal);
        ValidateDependencyGraph(steps, stepsByName);

        // Compute parent/level hierarchy so reported steps render nested in the activity reporter,
        // matching the behavior of ExecuteStepsAsTaskDag.
        var stepHierarchyByName = GetStepHierarchyByStep(steps, stepsByName);

        // Get topological order
        var orderedSteps = GetTopologicalOrder(steps);

        // Execute each step in order
        foreach (var step in orderedSteps)
        {
            var activityReporter = context.Services.GetRequiredService<IPipelineActivityReporter>();
            var stepHierarchy = stepHierarchyByName.GetValueOrDefault(step.Name);
            var reportingStep = await activityReporter.CreateStepAsync(step.Name, stepHierarchy.ParentStepName, stepHierarchy.Level, context.CancellationToken).ConfigureAwait(false);

            await using (reportingStep.ConfigureAwait(false))
            {
                var stepContext = new PipelineStepContext
                {
                    PipelineContext = context,
                    ReportingStep = reportingStep
                };

                try
                {
                    PipelineLoggerProvider.CurrentStep = reportingStep;
                    await ExecuteStepAsync(step, stepContext).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    stepContext.Logger.LogError(ex, "Step '{StepName}' failed.", step.Name);

                    // Report the failure to the activity reporter before disposing
                    await reportingStep.FailAsync(ex.Message).ConfigureAwait(false);
                    throw;
                }
                finally
                {
                    PipelineLoggerProvider.CurrentStep = null;
                }
            }
        }
    }

    /// <summary>
    /// Represents the visitation state of a step during cycle detection.
    /// </summary>
    private enum VisitState
    {
        /// <summary>
        /// The step has not been visited yet.
        /// </summary>
        Unvisited,

        /// <summary>
        /// The step is currently being visited (on the current DFS path).
        /// </summary>
        Visiting,

        /// <summary>
        /// The step has been fully visited (all descendants explored).
        /// </summary>
        Visited
    }

    /// <summary>
    /// Validates that the pipeline steps form a directed acyclic graph (DAG) with no circular dependencies.
    /// </summary>
    /// <remarks>
    /// Uses depth-first search (DFS) to detect cycles. A cycle exists if we encounter a node that is
    /// currently being visited (in the Visiting state), meaning we've found a back edge in the graph.
    ///
    /// Example: A → B → C is valid (no cycle)
    /// Example: A → B → C → A is invalid (cycle detected)
    /// Example: A → B, A → C, B → D, C → D is valid (diamond dependency, no cycle)
    /// </remarks>
    private static void ValidateDependencyGraph(
        List<PipelineStep> steps,
        Dictionary<string, PipelineStep> stepsByName)
    {
        // Note: RequiredBy relationships have already been normalized to DependsOn
        // in NormalizeRequiredByToDependsOn, so we don't need to process them here

        var visitStates = new Dictionary<string, VisitState>(steps.Count, StringComparer.Ordinal);
        foreach (var step in steps)
        {
            visitStates[step.Name] = VisitState.Unvisited;
        }

        // DFS to detect cycles
        void DetectCycles(string stepName, Stack<string> path)
        {
            if (!visitStates.TryGetValue(stepName, out var state))
            {
                return;
            }

            if (state == VisitState.Visiting) // Currently visiting - cycle detected!
            {
                var cycle = path.Reverse().SkipWhile(s => s != stepName).Append(stepName);
                throw new InvalidOperationException(
                    $"Circular dependency detected in pipeline steps: {string.Join(" → ", cycle)}");
            }

            if (state == VisitState.Visited) // Already fully visited - no need to check again
            {
                return;
            }

            visitStates[stepName] = VisitState.Visiting;
            path.Push(stepName);

            if (stepsByName.TryGetValue(stepName, out var step))
            {
                foreach (var dependency in step.DependsOnSteps)
                {
                    DetectCycles(dependency, path);
                }
            }

            path.Pop();
            visitStates[stepName] = VisitState.Visited;
        }

        // Check each step for cycles
        var path = new Stack<string>();
        foreach (var step in steps)
        {
            if (visitStates[step.Name] == VisitState.Unvisited)
            {
                DetectCycles(step.Name, path);
            }
        }
    }

    private static async Task ExecuteStepAsync(PipelineStep step, PipelineStepContext stepContext)
    {
        try
        {
            await step.Action(stepContext).ConfigureAwait(false);
            foreach (var finalAction in step.FinalActions)
            {
                await finalAction(stepContext).ConfigureAwait(false);
            }
        }
        catch (DistributedApplicationException)
        {
            // DistributedApplicationException subtypes already have clean, user-friendly messages.
            // Re-throw without wrapping to avoid verbose error output (e.g. raw HTTP headers
            // from Azure SDK RequestFailedException leaking into step failure messages).
            throw;
        }
        catch (Exception ex)
        {
            var exceptionInfo = ExceptionDispatchInfo.Capture(ex);
            throw new InvalidOperationException(
                $"Step '{step.Name}' failed: {ex.Message}", exceptionInfo.SourceException);
        }
    }

    /// <summary>
    /// Dumps comprehensive diagnostic information about the dependency graph, including
    /// reasons why certain steps may not be executed.
    /// </summary>
    private static void DumpDependencyGraphDiagnostics(
        List<PipelineStep> allSteps,
        PipelineStepContext context)
    {
        var sb = new StringBuilder();

        sb.AppendLine();
        sb.AppendLine("PIPELINE DEPENDENCY GRAPH DIAGNOSTICS");
        sb.AppendLine("=====================================");
        sb.AppendLine();
        sb.AppendLine("This diagnostic output shows the complete pipeline dependency graph structure.");
        sb.AppendLine("Use this to understand step relationships and troubleshoot execution issues.");
        sb.AppendLine();

        // Summary statistics
        sb.AppendLine(CultureInfo.InvariantCulture, $"Total steps defined: {allSteps.Count}");
        sb.AppendLine();

        // Always show full pipeline analysis for diagnostics
        sb.AppendLine("Analysis for full pipeline execution (showing all steps and their relationships)");
        sb.AppendLine();

        var allStepsByName = allSteps.ToDictionary(s => s.Name, StringComparer.Ordinal);

        // Build execution order (topological sort)
        var executionOrder = GetTopologicalOrder(allSteps);

        sb.AppendLine("EXECUTION ORDER");
        sb.AppendLine("===============");
        sb.AppendLine("This shows the order in which steps would execute, respecting all dependencies.");
        sb.AppendLine("Steps with no dependencies run first, followed by steps that depend on them.");
        sb.AppendLine();
        for (var i = 0; i < executionOrder.Count; i++)
        {
            var step = executionOrder[i];
            sb.AppendLine(CultureInfo.InvariantCulture, $"{i + 1,3}. {step.Name}");
        }
        sb.AppendLine();

        // Detailed step analysis
        sb.AppendLine("DETAILED STEP ANALYSIS");
        sb.AppendLine("======================");
        sb.AppendLine("Shows each step's dependencies, associated resources, tags, and descriptions.");
        sb.AppendLine("✓ = dependency exists, ? = dependency missing");
        sb.AppendLine();

        foreach (var step in allSteps.OrderBy(s => s.Name, StringComparer.Ordinal))
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"Step: {step.Name}");

            // Show description if available
            if (!string.IsNullOrWhiteSpace(step.Description))
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"    Description: {step.Description}");
            }

            // Show dependencies
            if (step.DependsOnSteps.Count > 0)
            {
                sb.Append("    Dependencies: ");
                var depStatuses = step.DependsOnSteps
                    .OrderBy(dep => dep, StringComparer.Ordinal)
                    .Select(dep =>
                    {
                        var depExists = allStepsByName.ContainsKey(dep);
                        var icon = depExists ? "✓" : "?";
                        var status = depExists ? "" : " [missing]";
                        return $"{icon} {dep}{status}";
                    });
                sb.AppendLine(string.Join(", ", depStatuses));
            }
            else
            {
                sb.AppendLine("    Dependencies: none");
            }

            // Show resource association if available
            if (step.Resource != null)
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"    Resource: {step.Resource.Name} ({step.Resource.GetType().Name})");
            }

            // Show tags if any
            if (step.Tags.Count > 0)
            {
                var sortedTags = step.Tags.OrderBy(tag => tag, StringComparer.Ordinal);
                sb.AppendLine(CultureInfo.InvariantCulture, $"    Tags: {string.Join(", ", sortedTags)}");
            }

            // Since we're showing full pipeline analysis, no steps are filtered out
            // All steps will be marked as "WILL EXECUTE" in this diagnostic view

            sb.AppendLine();
        }

        // Show potential issues
        sb.AppendLine("POTENTIAL ISSUES:");
        sb.AppendLine("Identifies problems in the pipeline configuration that could prevent execution.");
        sb.AppendLine("─────────────────");
        var hasIssues = false;

        // Check for missing dependencies
        foreach (var step in allSteps)
        {
            foreach (var dep in step.DependsOnSteps)
            {
                if (!allStepsByName.ContainsKey(dep))
                {
                    sb.AppendLine(CultureInfo.InvariantCulture, $"WARNING: Step '{step.Name}' depends on missing step '{dep}'");
                    hasIssues = true;
                }
            }
        }

        // Check for orphaned steps (no dependencies and not required by anything)
        var orphanedSteps = allSteps.Where(step =>
            step.DependsOnSteps.Count == 0 &&
            !allSteps.Any(other => other.DependsOnSteps.Contains(step.Name)))
            .OrderBy(step => step.Name, StringComparer.Ordinal)
            .ToList();

        if (orphanedSteps.Count > 0)
        {
            sb.AppendLine("INFO: Orphaned steps (no dependencies, not required by others):");
            foreach (var step in orphanedSteps)
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"   - {step.Name}");
            }
            hasIssues = true;
        }

        if (!hasIssues)
        {
            sb.AppendLine("No issues detected");
        }

        // What-if execution simulation
        sb.AppendLine();
        sb.AppendLine("EXECUTION SIMULATION (\"What If\" Analysis):");
        sb.AppendLine("Shows what steps would run for each possible target step and in what order.");
        sb.AppendLine("Steps at the same level can run concurrently.");
        sb.AppendLine("─────────────────────────────────────────────────────────────────────────────");

        // Show execution simulation for each step as a potential target
        foreach (var targetStep in allSteps.OrderBy(s => s.Name, StringComparer.Ordinal))
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"If targeting '{targetStep.Name}':");

            // Debug: Show what dependencies this step has after normalization
            if (targetStep.DependsOnSteps.Count > 0)
            {
                var sortedDeps = targetStep.DependsOnSteps.OrderBy(dep => dep, StringComparer.Ordinal);
                sb.AppendLine(CultureInfo.InvariantCulture, $"  Direct dependencies: {string.Join(", ", sortedDeps)}");
            }
            else
            {
                sb.AppendLine("  Direct dependencies: none");
            }

            // Compute what would execute for this target
            var stepsForTarget = ComputeTransitiveDependencies(targetStep, allStepsByName);
            var executionLevels = GetExecutionLevelsByStep(stepsForTarget, allStepsByName);

            if (stepsForTarget.Count == 0)
            {
                sb.AppendLine("  No steps would execute (isolated step with missing dependencies)");
                sb.AppendLine();
                continue;
            }

            sb.AppendLine(CultureInfo.InvariantCulture, $"  Total steps: {stepsForTarget.Count}");

            // Group steps by execution level for concurrency visualization
            var stepsByLevel = executionLevels.GroupBy(kvp => kvp.Value)
                .OrderBy(g => g.Key)
                .ToDictionary(g => g.Key, g => g.Select(kvp => kvp.Key).OrderBy(s => s, StringComparer.Ordinal).ToList());

            sb.AppendLine("  Execution order:");

            foreach (var level in stepsByLevel.Keys.OrderBy(l => l))
            {
                var stepsAtLevel = stepsByLevel[level];

                if (stepsAtLevel.Count == 1)
                {
                    sb.AppendLine(CultureInfo.InvariantCulture, $"    [{level}] {stepsAtLevel[0]}");
                }
                else
                {
                    var parallelSteps = string.Join(" | ", stepsAtLevel);
                    sb.AppendLine(CultureInfo.InvariantCulture, $"    [{level}] {parallelSteps} (parallel)");
                }
            }
            sb.AppendLine();
        }

        context.ReportingStep.Log(LogLevel.Information, sb.ToString());
    }

    /// <summary>
    /// Gets all transitive dependencies for a step (recursive).
    /// </summary>
    private static HashSet<string> GetAllTransitiveDependencies(
        PipelineStep step,
        Dictionary<string, PipelineStep> stepsByName,
        HashSet<string> visited)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);

        foreach (var depName in step.DependsOnSteps)
        {
            if (visited.Contains(depName))
            {
                continue; // Avoid infinite recursion
            }

            result.Add(depName);

            if (stepsByName.TryGetValue(depName, out var depStep))
            {
                visited.Add(depName);
                var transitiveDeps = GetAllTransitiveDependencies(depStep, stepsByName, visited);
                result.UnionWith(transitiveDeps);
                visited.Remove(depName);
            }
        }

        return result;
    }

    /// <summary>
    /// Gets the display hierarchy information for a set of steps.
    /// </summary>
    private static Dictionary<string, StepHierarchyInfo> GetStepHierarchyByStep(
        List<PipelineStep> steps,
        Dictionary<string, PipelineStep> stepsByName)
    {
        var executionLevels = GetExecutionLevelsByStep(steps, stepsByName);
        var result = new Dictionary<string, StepHierarchyInfo>(StringComparer.Ordinal);

        foreach (var step in steps)
        {
            var parentStepName = step.DependsOnSteps
                .Where(stepsByName.ContainsKey)
                .OrderByDescending(dep => executionLevels.GetValueOrDefault(dep))
                .ThenBy(dep => dep, StringComparer.Ordinal)
                .FirstOrDefault();

            result[step.Name] = new StepHierarchyInfo(parentStepName, executionLevels.GetValueOrDefault(step.Name));
        }

        return result;
    }

    /// <summary>
    /// Gets the execution level (distance from root steps) for a step.
    /// </summary>
    private static int GetExecutionLevel(PipelineStep step, Dictionary<string, PipelineStep> stepsByName)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        return GetExecutionLevelRecursive(step, stepsByName, visited);
    }

    /// <summary>
    /// Gets the execution levels for all steps in a collection.
    /// </summary>
    private static Dictionary<string, int> GetExecutionLevelsByStep(
        List<PipelineStep> steps,
        Dictionary<string, PipelineStep> stepsByName)
    {
        var result = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var step in steps)
        {
            result[step.Name] = GetExecutionLevel(step, stepsByName);
        }

        return result;
    }

    private static int GetExecutionLevelRecursive(
        PipelineStep step,
        Dictionary<string, PipelineStep> stepsByName,
        HashSet<string> visited)
    {
        if (visited.Contains(step.Name))
        {
            return 0; // Circular reference, treat as level 0
        }

        if (step.DependsOnSteps.Count == 0)
        {
            return 0; // Root step
        }

        visited.Add(step.Name);

        var maxLevel = 0;
        foreach (var depName in step.DependsOnSteps)
        {
            if (stepsByName.TryGetValue(depName, out var depStep))
            {
                var depLevel = GetExecutionLevelRecursive(depStep, stepsByName, visited);
                maxLevel = Math.Max(maxLevel, depLevel + 1);
            }
        }

        visited.Remove(step.Name);
        return maxLevel;
    }

    private readonly record struct StepHierarchyInfo(string? ParentStepName, int Level);

    /// <summary>
    /// Gets the topological order of steps for execution.
    /// </summary>
    internal static List<PipelineStep> GetTopologicalOrder(List<PipelineStep> steps)
    {
        var stepsByName = steps.ToDictionary(s => s.Name, StringComparer.Ordinal);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<PipelineStep>();

        void Visit(PipelineStep step)
        {
            if (!visited.Add(step.Name))
            {
                return;
            }

            // Visit dependencies in sorted order for deterministic output
            var sortedDeps = step.DependsOnSteps.OrderBy(dep => dep, StringComparer.Ordinal);
            foreach (var depName in sortedDeps)
            {
                if (stepsByName.TryGetValue(depName, out var depStep))
                {
                    Visit(depStep);
                }
            }

            result.Add(step);
        }

        // Process steps in sorted order for deterministic output
        var sortedSteps = steps.OrderBy(s => s.Name, StringComparer.Ordinal);
        foreach (var step in sortedSteps)
        {
            if (!visited.Contains(step.Name))
            {
                Visit(step);
            }
        }

        return result;
    }

    public override string ToString()
    {
        if (_steps.Count == 0)
        {
            return "Pipeline: (empty)";
        }

        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture, $"Pipeline with {_steps.Count} step(s):");

        foreach (var step in _steps)
        {
            sb.Append(CultureInfo.InvariantCulture, $"  - {step.Name}");

            if (step.DependsOnSteps.Count > 0)
            {
                sb.Append(CultureInfo.InvariantCulture, $" [depends on: {string.Join(", ", step.DependsOnSteps)}]");
            }

            sb.AppendLine();
        }

        return sb.ToString();
    }
}
