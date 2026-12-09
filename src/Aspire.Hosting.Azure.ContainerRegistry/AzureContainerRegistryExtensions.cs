// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIRECOMPUTE003 // Type is for evaluation purposes only and is subject to change or removal in future updates. Suppress this diagnostic to proceed.
#pragma warning disable ASPIREAZURE003 // Type is for evaluation purposes only and is subject to change or removal in future updates. Suppress this diagnostic to proceed.

using System.Globalization;
using System.Text;
using Aspire.Dashboard.Model;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Azure;
using Aspire.Hosting.Pipelines;
using Aspire.Hosting.Azure.Provisioning.Internal;
using Azure.Provisioning;
using Azure.Provisioning.ContainerRegistry;
using Azure.Provisioning.Expressions;
using Microsoft.Extensions.DependencyInjection;
using NCrontab;

namespace Aspire.Hosting;

/// <summary>
/// Provides extension methods for adding Azure Container Registry resources to the application model.
/// </summary>
public static class AzureContainerRegistryExtensions
{
    /// <summary>
    /// Adds an Azure Container Registry resource to the application model.
    /// </summary>
    /// <param name="builder">The builder for the distributed application.</param>
    /// <param name="name">The name of the resource.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{AzureContainerRegistryResource}"/> builder.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="builder"/> is null.</exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="name"/> is null or empty.</exception>
    /// <remarks>
    /// The registry is deployment infrastructure by default. When a workload references it with <c>WithReference</c>,
    /// the registry is provisioned during local runs like other Azure resources, and referencing identities receive
    /// AcrPull by default. Use <see cref="WithRunMode"/> to reference an existing registry in local runs without Azure provisioning.
    /// </remarks>
    [AspireExport]
    public static IResourceBuilder<AzureContainerRegistryResource> AddAzureContainerRegistry(this IDistributedApplicationBuilder builder, [ResourceName] string name)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(name);

        builder.AddAzureProvisioning();

        var resource = new AzureContainerRegistryResource(name, ContainerRegistryInfrastructure.ConfigureContainerRegistry);

        return AddAzureContainerRegistryResource(builder, resource, subscribeToRegistryTargetAnnotations: true);
    }

    internal static IResourceBuilder<AzureContainerRegistryResource> AddAzureContainerRegistryResource(
        IDistributedApplicationBuilder builder,
        AzureContainerRegistryResource resource,
        bool subscribeToRegistryTargetAnnotations)
    {
        // Finalize roles after the app model is built so an unused registry does not require an Azure principal.
        var resourceBuilder = builder.AddResource(resource)
            .WithIconName("Archive")
            .WithAnnotation(new DefaultRoleAssignmentsAnnotation(new HashSet<RoleDefinition>()));

        SubscribeToConfigureDefaultRoleAssignments(builder, resource);

        if (builder.ExecutionContext.IsRunMode)
        {
            resourceBuilder
                .WithAnnotation(new AzureContainerRegistryRunModeStepAnnotation())
                .WithAnnotation(CreateRunModeReferenceStep(resource));

            SubscribeToContainerImagePush(builder, resource);
        }

        if (subscribeToRegistryTargetAnnotations)
        {
            SubscribeToAddRegistryTargetAnnotations(builder, resource);
        }

        return resourceBuilder;
    }

    private static void SubscribeToConfigureDefaultRoleAssignments(IDistributedApplicationBuilder builder, AzureContainerRegistryResource registry)
    {
        builder.OnBeforeStart((beforeStartEvent, cancellationToken) =>
        {
            if (registry.TryGetLastAnnotation<DefaultRoleAssignmentsAnnotation>(out var defaults) &&
                defaults.Roles.Count == 0)
            {
                registry.Annotations.Remove(defaults);

                if (IsRegistryReferencedOrUsedByComputeEnvironment(beforeStartEvent.Model, registry))
                {
                    var roles = new HashSet<RoleDefinition>
                    {
                        new(
                            ContainerRegistryBuiltInRole.AcrPull.ToString(),
                            ContainerRegistryBuiltInRole.GetBuiltInRoleName(ContainerRegistryBuiltInRole.AcrPull))
                    };

                    // In run mode, default roles are granted to the developer, who pushes container images from the local
                    // container runtime. Publish mode is unchanged because deployment pushes with the deployer's own access.
                    if (builder.ExecutionContext.IsRunMode && IsRegistryUsedByContainerImage(beforeStartEvent.Model, registry))
                    {
                        roles.Add(new(
                            ContainerRegistryBuiltInRole.AcrPush.ToString(),
                            ContainerRegistryBuiltInRole.GetBuiltInRoleName(ContainerRegistryBuiltInRole.AcrPush)));
                    }

                    registry.Annotations.Add(new DefaultRoleAssignmentsAnnotation(roles));
                }
            }

            return Task.CompletedTask;
        });
    }

    private static bool IsRegistryUsedByContainerImage(DistributedApplicationModel model, AzureContainerRegistryResource registry)
    {
        return model.Resources.OfType<ContainerImageResource>().Any(image => ReferenceEquals(image.Registry, registry));
    }

    private static void SubscribeToContainerImagePush(IDistributedApplicationBuilder builder, AzureContainerRegistryResource registry)
    {
        // The local container runtime must be authenticated against the registry before a run-mode image push.
        builder.Eventing.Subscribe<BeforeContainerImagePushEvent>(async (evt, cancellationToken) =>
        {
            if (!ReferenceEquals(evt.Resource.Registry, registry))
            {
                return;
            }

            var acrLoginService = evt.Services.GetRequiredService<IAcrLoginService>();
            var tokenCredentialProvider = evt.Services.GetRequiredService<ITokenCredentialProvider>();
            var provisioningContextProvider = evt.Services.GetRequiredService<IProvisioningContextProvider>();

            var registryEndpoint = await ((IContainerRegistry)registry).Endpoint.GetValueAsync(cancellationToken).ConfigureAwait(false) ??
                throw new InvalidOperationException($"Failed to retrieve the endpoint for container registry '{registry.Name}'.");

            // The run-mode provisioning context is resolved from the same configuration used to provision the registry,
            // so the tenant matches the one the registry was created in.
            var provisioningContext = await provisioningContextProvider.CreateProvisioningContextAsync(cancellationToken).ConfigureAwait(false);
            var tenantId = provisioningContext.Tenant.TenantId?.ToString()
                ?? throw new InvalidOperationException("Tenant ID is required for ACR authentication but was not available in the provisioning context.");

            await acrLoginService.LoginAsync(registryEndpoint, tenantId, tokenCredentialProvider.TokenCredential, cancellationToken).ConfigureAwait(false);
        });
    }

    private static bool IsRegistryReferencedOrUsedByComputeEnvironment(DistributedApplicationModel model, AzureContainerRegistryResource registry)
    {
        foreach (var resource in model.Resources)
        {
            if (resource != registry &&
                resource.TryGetAnnotationsOfType<ResourceRelationshipAnnotation>(out var relationships) &&
                relationships.Any(r => r.Type == KnownRelationshipTypes.Reference && r.Resource == registry))
            {
                return true;
            }

            if (resource is not IAzureComputeEnvironmentResource computeEnvironment)
            {
                continue;
            }

            if (resource.TryGetLastAnnotation<ContainerRegistryReferenceAnnotation>(out var reference))
            {
                if (ReferenceEquals(reference.Registry, registry))
                {
                    return true;
                }
            }
            else if (ReferenceEquals(computeEnvironment.ContainerRegistry, registry))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Adds a reference to an existing Azure Container Registry to the local application model.
    /// </summary>
    /// <param name="builder">The resource builder for the Azure Container Registry.</param>
    /// <param name="endpoint">The login server hostname of the existing registry.</param>
    /// <returns>The resource builder for chaining.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="builder"/> is null.</exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="endpoint"/> is null, empty, or whitespace.</exception>
    /// <exception cref="InvalidOperationException">Thrown when the registry is not marked as existing or was already configured with a different endpoint.</exception>
    /// <remarks>
    /// In run mode, this adds a dashboard-visible reference resource, not the Azure provisioning resource.
    /// The endpoint must be the registry's actual login server because Bicep outputs are unavailable without deployment.
    /// Call <c>RunAsExisting</c> or <c>AsExisting</c> before this method. This method has no effect in publish mode.
    /// </remarks>
    /// <example>
    /// <code>
    /// var registry = builder.AddAzureContainerRegistry("registry")
    ///     .RunAsExisting("myregistry", "myresourcegroup")
    ///     .WithRunMode("myregistry.azurecr.io");
    /// </code>
    /// </example>
    [AspireExport]
    public static IResourceBuilder<AzureContainerRegistryResource> WithRunMode(this IResourceBuilder<AzureContainerRegistryResource> builder, string endpoint)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(endpoint);

        if (!builder.ApplicationBuilder.ExecutionContext.IsRunMode)
        {
            return builder;
        }

        if (!builder.Resource.TryGetLastAnnotation<ExistingAzureResourceAnnotation>(out _))
        {
            throw new InvalidOperationException(
                $"The Azure Container Registry resource '{builder.Resource.Name}' must be marked as existing with RunAsExisting or AsExisting before it can be added to the run model.");
        }

        if (builder.Resource.TryGetLastAnnotation<AzureContainerRegistryRunModeAnnotation>(out var existingAnnotation))
        {
            if (!string.Equals(existingAnnotation.Endpoint, endpoint, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"The Azure Container Registry resource '{builder.Resource.Name}' was already configured with a different run-mode endpoint.");
            }

            return builder;
        }

        // The placeholder shares the registry's name, so the Azure resource must leave the run model first.
        builder.ApplicationBuilder.Resources.Remove(builder.Resource);

        var runModeResource = new AzureContainerRegistryRunModeResource(builder.Resource.Name, endpoint);
        builder.ApplicationBuilder.AddResource(runModeResource)
            .WithIconName("Archive")
            .WithAnnotation(CreateRunModeReferenceStep(builder.Resource));
        builder.WithAnnotation(new AzureContainerRegistryRunModeAnnotation(runModeResource, endpoint));

        return builder;
    }

    /// <summary>
    /// Subscribes to BeforeStartEvent to add RegistryTargetAnnotation to all resources in the model.
    /// </summary>
    private static void SubscribeToAddRegistryTargetAnnotations(IDistributedApplicationBuilder builder, AzureContainerRegistryResource registry)
    {
        builder.OnBeforeStart((beforeStartEvent, cancellationToken) =>
        {
            IContainerRegistry registryTarget = registry;
            if (registry.TryGetLastAnnotation<AzureContainerRegistryRunModeAnnotation>(out var runModeAnnotation))
            {
                registryTarget = runModeAnnotation.Registry;
            }

            foreach (var resource in beforeStartEvent.Model.Resources)
            {
                // Add a RegistryTargetAnnotation to indicate this registry is available as a default target
                resource.Annotations.Add(new RegistryTargetAnnotation(registryTarget));
            }

            return Task.CompletedTask;
        });
    }

    /// <summary>
    /// Creates the before-start step that decides whether the registry is provisioned in run mode.
    /// </summary>
    /// <remarks>
    /// Registries are commonly declared only as deployment targets for a compute environment, and provisioning
    /// those during <c>aspire run</c> would create Azure resources nothing uses locally. The registry therefore
    /// stays in the run model only while a workload references it, which matches how other Azure resources are
    /// provisioned on demand. The decision runs after all <see cref="BeforeStartEvent"/> handlers and before Azure
    /// resource preparation, so model relationships added during app-model construction are observed.
    /// </remarks>
    private static PipelineStepAnnotation CreateRunModeReferenceStep(AzureContainerRegistryResource registry)
    {
        return new PipelineStepAnnotation(factoryContext =>
        {
            var dependencies = new List<string> { WellKnownPipelineSteps.ValidateComputeEnvironments };
            foreach (var otherRegistry in factoryContext.PipelineContext.Model.Resources.OfType<AzureContainerRegistryResource>())
            {
                // Registries added directly with AddResource (for example, the Foundry default registry or a
                // user-constructed resource) have no run-mode step, and depending on a step that doesn't
                // exist fails pipeline validation.
                if (!otherRegistry.HasAnnotationOfType<AzureContainerRegistryRunModeStepAnnotation>())
                {
                    continue;
                }

                if (registry.HasAnnotationOfType<AzureContainerRegistryRunModeAnnotation>() ||
                    StringComparer.Ordinal.Compare(otherRegistry.Name, registry.Name) < 0)
                {
                    dependencies.Add($"resolve-azure-container-registry-run-mode-{otherRegistry.Name}");
                }
            }

            return new PipelineStep
            {
                Name = $"resolve-azure-container-registry-run-mode-{registry.Name}",
                Description = $"Determines whether Azure Container Registry '{registry.Name}' is provisioned for the local run.",
                Action = context =>
                {
                    if (!registry.HasAnnotationOfType<AzureContainerRegistryRunModeAnnotation>() &&
                        !context.Model.Resources.Contains(registry))
                    {
                        return Task.CompletedTask;
                    }

                    var resources = context.Model.Resources.ToArray();
                    var isReferenced = resources.Any(resource =>
                        resource != registry &&
                        resource is not IComputeEnvironmentResource &&
                        resource.TryGetAnnotationsOfType<ResourceRelationshipAnnotation>(out var relationships) &&
                        relationships.Any(r => r.Type == KnownRelationshipTypes.Reference && r.Resource == registry));

                    if (registry.HasAnnotationOfType<AzureContainerRegistryRunModeAnnotation>())
                    {
                        if (isReferenced)
                        {
                            throw new InvalidOperationException(
                                $"The Azure Container Registry resource '{registry.Name}' is referenced by a workload but uses WithRunMode, which bypasses Azure provisioning. Use RunAsExisting without WithRunMode to resolve connection information and role assignments for an existing registry.");
                        }

                        return Task.CompletedTask;
                    }

                    if (!isReferenced)
                    {
                        // Dependency discovery invokes environment and argument callbacks. Those callbacks are
                        // deferred until resources start because they may need allocated endpoints or dashboard state.
                        context.Model.Resources.Remove(registry);
                    }

                    return Task.CompletedTask;
                },
                DependsOnSteps = dependencies,
                RequiredBySteps = [AzureEnvironmentResource.PrepareResourcesStepName, WellKnownPipelineSteps.BeforeStart]
            };
        });
    }

    private sealed record AzureContainerRegistryRunModeAnnotation(
        AzureContainerRegistryRunModeResource Registry,
        string Endpoint) : IResourceAnnotation;

    private sealed class AzureContainerRegistryRunModeStepAnnotation : IResourceAnnotation;

    /// <summary>
    /// Configures a resource that implements <see cref="IContainerRegistry"/> to use the specified Azure Container Registry.
    /// </summary>
    /// <ats-summary>Configures a compute environment resource to use an Azure Container Registry.</ats-summary>
    /// <typeparam name="T">The resource type that implements <see cref="IContainerRegistry"/>.</typeparam>
    /// <param name="builder">The resource builder for a resource that implements <see cref="IContainerRegistry"/>.</param>
    /// <param name="registryBuilder">The resource builder for the <see cref="AzureContainerRegistryResource"/> to use.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="builder"/> or <paramref name="registryBuilder"/> is null.</exception>
    [AspireExport("withContainerRegistryAzureContainerRegistry", MethodName = "withAzureContainerRegistry")]
    public static IResourceBuilder<T> WithAzureContainerRegistry<T>(this IResourceBuilder<T> builder, IResourceBuilder<AzureContainerRegistryResource> registryBuilder)
        where T : IResource, IComputeEnvironmentResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(registryBuilder);

        // Add a ContainerRegistryReferenceAnnotation to indicate that the resource is using a specific registry
        builder.WithAnnotation(new ContainerRegistryReferenceAnnotation(registryBuilder.Resource));

        return builder;
    }

    /// <summary>
    /// Gets the <see cref="AzureContainerRegistryResource"/> associated with the specified Azure compute environment resource.
    /// </summary>
    /// <ats-summary>Gets the Azure Container Registry associated with a compute environment resource.</ats-summary>
    /// <typeparam name="T">The resource type that implements <see cref="IAzureComputeEnvironmentResource"/>.</typeparam>
    /// <param name="builder">The resource builder for the compute environment resource.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{AzureContainerRegistryResource}"/> for the associated registry.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="builder"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">Thrown when the resource does not have an associated Azure Container Registry,
    /// or when the associated container registry is not an <see cref="AzureContainerRegistryResource"/>.</exception>
    [AspireExport]
    public static IResourceBuilder<AzureContainerRegistryResource> GetAzureContainerRegistry<T>(this IResourceBuilder<T> builder)
        where T : IResource, IAzureComputeEnvironmentResource
    {
        ArgumentNullException.ThrowIfNull(builder);

        var containerRegistry = builder.Resource.ContainerRegistry ?? throw new InvalidOperationException($"The resource '{builder.Resource.Name}' does not have an associated Azure Container Registry.");
        var registry = containerRegistry as AzureContainerRegistryResource ?? throw new InvalidOperationException($"The Container Registry associated with resource '{builder.Resource.Name}' is not an Azure Container Registry.");

        // WithRunMode replaces the Azure resource with a same-named facade.
        if (builder.ApplicationBuilder.ExecutionContext.IsRunMode &&
            !registry.HasAnnotationOfType<AzureContainerRegistryRunModeAnnotation>() &&
            !builder.ApplicationBuilder.Resources.Contains(registry))
        {
            AddAzureContainerRegistryResource(builder.ApplicationBuilder, registry, subscribeToRegistryTargetAnnotations: false);
        }

        return builder.ApplicationBuilder.CreateResourceBuilder(registry);
    }

    /// <summary>
    /// Adds a scheduled ACR purge task to remove image tags and eligible untagged manifests.
    /// </summary>
    /// <param name="builder">The resource builder for the <see cref="AzureContainerRegistryResource"/>.</param>
    /// <param name="schedule">The cron schedule for the purge task timer trigger. Must be a five-part cron expression
    /// (<c>minute hour day-of-month month day-of-week</c>); seconds are not supported.</param>
    /// <param name="filter">An optional filter for the <c>acr purge --filter</c> parameter. Only repositories matching this
    /// filter will be purged. Defaults to <c>".*:.*"</c> (all repositories and tags) when <see langword="null"/>.</param>
    /// <param name="ago">The age threshold for <c>acr purge --ago</c>. Tags last modified before this duration are eligible
    /// for removal unless protected by <paramref name="keep"/>. Defaults to zero when null.</param>
    /// <param name="keep">The minimum number of newest matching tags to retain per repository, regardless of age.
    /// Must be greater than zero. Defaults to 3.</param>
    /// <param name="taskName">An optional name for the ACR task resource. If not provided, a name is auto-generated
    /// based on existing purge tasks to avoid conflicts. If a task with the specified name already exists,
    /// an <see cref="ArgumentException"/> is thrown.</param>
    /// <ats-param name="ago">The age threshold based on last modified time, in milliseconds. Older matching tags are
    /// eligible for removal unless protected by the keep limit. Defaults to zero.</ats-param>
    /// <returns>A reference to the <see cref="IResourceBuilder{AzureContainerRegistryResource}"/> for chaining.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="builder"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="schedule"/> is <see langword="null"/>, empty, or whitespace,
    /// or when <paramref name="taskName"/> conflicts with an existing task.</exception>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="keep"/> is less than 1,
    /// or <paramref name="ago"/> is negative or less than 1 minute (when non-zero).</exception>
    /// <remarks>
    /// Tag removal alone does not reclaim storage. The task also deletes eligible
    /// previously untagged manifests and can break digest-based pulls and rollbacks.
    /// Tags younger than <paramref name="ago"/> are also retained, so more than <paramref name="keep"/> tags can remain.
    /// Eligible untagged manifests are deleted regardless of age. Locked artifacts and dependencies of retained images are protected.
    /// </remarks>
    /// <example>
    /// This example schedules a daily purge of tags older than 7 days, protecting the 5 newest matching tags per repository
    /// and removing eligible untagged manifests:
    /// <code>
    /// var acr = builder.AddAzureContainerRegistry("myregistry")
    ///     .WithPurgeTask("0 1 * * *", ago: TimeSpan.FromDays(7), keep: 5);
    /// </code>
    /// </example>
    [AspireExport]
    public static IResourceBuilder<AzureContainerRegistryResource> WithPurgeTask(
        this IResourceBuilder<AzureContainerRegistryResource> builder,
        string schedule,
        string? filter = null,
        TimeSpan? ago = null,
        int keep = 3,
        string? taskName = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(schedule);

        schedule = schedule.Trim();

        try
        {
            _ = CrontabSchedule.Parse(schedule, new CrontabSchedule.ParseOptions { IncludingSeconds = false });
        }
        catch (CrontabException ex)
        {
            throw new ArgumentException(
                $"The schedule '{schedule}' is not a valid five-part cron expression (minute hour day-of-month month day-of-week). {ex.Message}",
                nameof(schedule),
                ex);
        }

        if (keep < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(keep), keep, "Keep must be greater than zero.");
        }

        var purgeAgo = FormatAgo(ago ?? TimeSpan.Zero);

        return builder.ConfigureInfrastructure(infra =>
        {
            var prefix = "purgeOldImages";

            var registry = infra.GetProvisionableResources().OfType<ContainerRegistryService>().Single();
            var allTasks = infra.GetProvisionableResources().OfType<ContainerRegistryTask>()
                .Where(t => t.Parent == registry)
                .ToList();
            var autoNamedTasks = allTasks
                .Where(t => t.Name.Value?.StartsWith(prefix, StringComparison.Ordinal) == true)
                .ToList();
            var taskIndex = autoNamedTasks.Count;

            if (!string.IsNullOrWhiteSpace(taskName))
            {
                if (allTasks.Any(t => string.Equals(t.Name.Value, taskName, StringComparison.Ordinal)))
                {
                    throw new ArgumentException($"A purge task with the name '{taskName}' already exists.", nameof(taskName));
                }
            }
            else
            {
                taskName = taskIndex == 0 ? prefix : $"{prefix}_{taskIndex}";
            }

            var bicepIdentifier = $"{prefix}_{taskIndex}";

            var purgeTaskCmdVariable = new ProvisioningVariable($"purgeTaskCmd_{taskIndex}", typeof(string))
            {
                Value = CreatePurgeTaskContent(filter, purgeAgo, keep)
            };
            infra.Add(purgeTaskCmdVariable);

            var purgeTask = new ContainerRegistryTask(bicepIdentifier)
            {
                Name = taskName,
                Parent = registry,
                Platform = { OS = ContainerRegistryOS.Linux },
                Step = new ContainerRegistryEncodedTaskStep
                {
                    EncodedTaskContent = new FunctionCallExpression(new IdentifierExpression("base64"), [new IdentifierExpression(purgeTaskCmdVariable.BicepIdentifier)])
                },
                Trigger =
                {
                    TimerTriggers =
                    [
                        new ContainerRegistryTimerTrigger
                        {
                            Name = $"{taskName}_trigger",
                            Schedule = schedule
                        }
                    ]
                }
            };
            infra.Add(purgeTask);
        });
    }

    /// <summary>
    /// Adds role assignments to the specified Azure Container Registry resource.
    /// </summary>
    /// <typeparam name="T">The type of the resource being configured.</typeparam>
    /// <param name="builder">The resource builder for the resource that will have role assignments.</param>
    /// <param name="target">The target Azure Container Registry resource.</param>
    /// <param name="roles">The roles to assign to the resource.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    /// <remarks>
    /// This overload is not available in polyglot app hosts. Use
    /// <see cref="WithRoleAssignments{T}(IResourceBuilder{T}, IResourceBuilder{AzureContainerRegistryResource}, AzureContainerRegistryRole[])"/>
    /// instead.
    /// </remarks>
    [AspireExportIgnore(Reason = "ContainerRegistryBuiltInRole is an Azure.Provisioning type not compatible with ATS. Use the AzureContainerRegistryRole-based overload instead.")]
    public static IResourceBuilder<T> WithRoleAssignments<T>(
        this IResourceBuilder<T> builder,
        IResourceBuilder<AzureContainerRegistryResource> target,
        params ContainerRegistryBuiltInRole[] roles)
        where T : IResource
    {
        return builder.WithRoleAssignments(target, ContainerRegistryBuiltInRole.GetBuiltInRoleName, roles);
    }

    /// <summary>
    /// Adds role assignments to the specified Azure Container Registry resource.
    /// </summary>
    /// <typeparam name="T">The type of the resource being configured.</typeparam>
    /// <param name="builder">The resource builder for the resource that will have role assignments.</param>
    /// <param name="target">The target Azure Container Registry resource.</param>
    /// <param name="roles">The Azure Container Registry roles to assign to the resource.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <exception cref="ArgumentException">Thrown when a role value is not a valid <see cref="AzureContainerRegistryRole"/> value.</exception>
    [AspireExport("withContainerRegistryRoleAssignments")]
    internal static IResourceBuilder<T> WithRoleAssignments<T>(
        this IResourceBuilder<T> builder,
        IResourceBuilder<AzureContainerRegistryResource> target,
        params AzureContainerRegistryRole[] roles)
        where T : IResource
    {
        if (roles is null || roles.Length == 0)
        {
            return builder.WithRoleAssignments(target, Array.Empty<ContainerRegistryBuiltInRole>());
        }

        var builtInRoles = new ContainerRegistryBuiltInRole[roles.Length];
        for (var i = 0; i < roles.Length; i++)
        {
            builtInRoles[i] = roles[i] switch
            {
                AzureContainerRegistryRole.AcrDelete => ContainerRegistryBuiltInRole.AcrDelete,
                AzureContainerRegistryRole.AcrImageSigner => ContainerRegistryBuiltInRole.AcrImageSigner,
                AzureContainerRegistryRole.AcrPull => ContainerRegistryBuiltInRole.AcrPull,
                AzureContainerRegistryRole.AcrPush => ContainerRegistryBuiltInRole.AcrPush,
                AzureContainerRegistryRole.AcrQuarantineReader => ContainerRegistryBuiltInRole.AcrQuarantineReader,
                AzureContainerRegistryRole.AcrQuarantineWriter => ContainerRegistryBuiltInRole.AcrQuarantineWriter,
                _ => throw new ArgumentException($"'{roles[i]}' is not a valid {nameof(AzureContainerRegistryRole)} value.", nameof(roles))
            };
        }

        return builder.WithRoleAssignments(target, builtInRoles);
    }

    private static string CreatePurgeTaskContent(string? filter, string ago, int keep)
    {
        // A minimum protects the newest tags without deleting younger tags outside that count.
        // --max-tags would override age protection; --keep conflicts with manifest count limits.
        // https://github.com/Azure/acr-cli/blob/v0.21/cmd/acr/purge.go
        // https://github.com/Azure/acr-cli/blob/v0.21/cmd/repository/image_functions.go
        return $"""
            version: v1.1.0
            steps:
            - cmd: mcr.microsoft.com/acr/acr-cli:0.21 purge --filter '{filter ?? ".*:.*"}' --ago {ago} --min-tags {keep} --untagged --max-untagged-manifests 0
            """.ReplaceLineEndings("\n");
    }

    /// <summary>
    /// Formats a <see cref="TimeSpan"/> into a Go-style duration string compatible with <c>acr purge --ago</c>.
    /// Valid units: <c>d</c> (days), <c>h</c> (hours), <c>m</c> (minutes).
    /// </summary>
    /// <remarks>
    /// From the docs: https://learn.microsoft.com/azure/container-registry/container-registry-auto-purge#example-scheduled-purge-of-multiple-repositories-in-a-registry
    ///   A Go-style duration string to indicate a duration beyond which images are deleted. The duration consists of a sequence
    ///   of one or more decimal numbers, each with a unit suffix. Valid time units include "d" for days, "h" for hours, and "m"
    ///   for minutes. For example, --ago 2d3h6m selects all filtered images last modified more than two days, 3 hours, and 6 minutes
    ///   ago, and --ago 1.5h selects images last modified more than 1.5 hours ago.
    /// </remarks>
    private static string FormatAgo(TimeSpan ago)
    {
        if (ago.TotalMinutes < 1 && ago != TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(ago), ago, "Ago must be at least 1 minute to be compatible with acr purge.");
        }

        if (ago == TimeSpan.Zero)
        {
            return "0d";
        }

        var sb = new StringBuilder();

        if (ago.Days > 0)
        {
            sb.Append(CultureInfo.InvariantCulture, $"{ago.Days}d");
        }

        if (ago.Hours > 0)
        {
            sb.Append(CultureInfo.InvariantCulture, $"{ago.Hours}h");
        }

        if (ago.Minutes > 0)
        {
            sb.Append(CultureInfo.InvariantCulture, $"{ago.Minutes}m");
        }

        return sb.ToString();
    }
}
