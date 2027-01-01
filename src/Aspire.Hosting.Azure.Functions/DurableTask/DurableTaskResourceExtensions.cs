// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics.CodeAnalysis;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Azure;
using Aspire.Hosting.Azure.DurableTask;
using Azure.Provisioning;
using Azure.Provisioning.Expressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Aspire.Hosting;

/// <summary>
/// Extension methods for adding and configuring Durable Task resources within a distributed application.
/// </summary>
public static class DurableTaskResourceExtensions
{
    /// <summary>
    /// Adds a Durable Task scheduler resource to the distributed application.
    /// </summary>
    /// <param name="builder">The distributed application builder.</param>
    /// <param name="name">The logical name of the scheduler resource.</param>
    /// <returns>An <see cref="IResourceBuilder{TResource}"/> for the scheduler resource.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <example>
    /// Add a Durable Task scheduler resource:
    /// <code>
    /// var builder = DistributedApplication.CreateBuilder(args);
    /// var scheduler = builder.AddDurableTaskScheduler("scheduler");
    /// </code>
    /// </example>
    [AspireExport]
    [Experimental("ASPIREDURABLETASK001", UrlFormat = "https://aka.ms/aspire/diagnostics/{0}")]
    public static IResourceBuilder<DurableTaskSchedulerResource> AddDurableTaskScheduler(this IDistributedApplicationBuilder builder, [ResourceName] string name)
    {
        builder.AddAzureProvisioning();

        var configureInfrastructure = static (AzureResourceInfrastructure infrastructure) =>
        {
            var aspireResource = (DurableTaskSchedulerResource)infrastructure.AspireResource;

            // Create the Durable Task Scheduler resource using the custom provisioning resource
            var scheduler = AzureProvisioningResource.CreateExistingOrNewProvisionableResource(
                infrastructure,
                (identifier, name) =>
                {
                    var resource = DurableTaskSchedulerProvisioningResource.FromExisting(identifier);
                    resource.Name = name;
                    return resource;
                },
                (infra) =>
                {
                    var skuParameter = new ProvisioningParameter("sku", typeof(string))
                    {
                        Value = "Consumption"
                    };
                    infra.Add(skuParameter);

                    var resource = new DurableTaskSchedulerProvisioningResource(infra.AspireResource.GetBicepIdentifier())
                    {
                        Name = infra.AspireResource.Name,
                        Location = new ProvisioningParameter(AzureBicepResource.KnownParameters.Location, typeof(string)),
                        SkuName = skuParameter,
                        IpAllowlist = ["0.0.0.0/0"]
                    };
                    return resource;
                });

            // Output the scheduler endpoint for connection string construction
            infrastructure.Add(new ProvisioningOutput("schedulerEndpoint", typeof(string))
            {
                Value = scheduler.Endpoint
            });

            // Output the name for role assignments
            infrastructure.Add(new ProvisioningOutput("name", typeof(string)) { Value = scheduler.Name });

            // Output subscription and tenant IDs for dashboard URL construction
            infrastructure.Add(new ProvisioningOutput("subscriptionId", typeof(string)) { Value = BicepFunction.GetSubscription().SubscriptionId });
            infrastructure.Add(new ProvisioningOutput("tenantId", typeof(string)) { Value = BicepFunction.GetSubscription().TenantId });

            // Create TaskHub sub-resources
            foreach (var hub in aspireResource.Hubs)
            {
                var taskHub = hub.ToProvisioningEntity();
                taskHub.Parent = scheduler;
                infrastructure.Add(taskHub);
            }
        };

        var scheduler = new DurableTaskSchedulerResource(name, configureInfrastructure);

        return builder.AddResource(scheduler)
            .WithIconName("CalendarClock")
            .WithDefaultRoleAssignments(
                DurableTaskSchedulerBuiltInRole.GetBuiltInRoleName,
                DurableTaskSchedulerBuiltInRole.DurableTaskDataContributor);
    }

    /// <summary>
    /// Configures the Durable Task scheduler to use an existing scheduler instance referenced by the provided connection string.
    /// No new scheduler resource is provisioned.
    /// </summary>
    /// <param name="builder">The scheduler resource builder.</param>
    /// <param name="connectionString">The connection string referencing the existing Durable Task scheduler instance.</param>
    /// <returns>The same <see cref="IResourceBuilder{DurableTaskSchedulerResource}"/> instance for fluent chaining.</returns>
    /// <remarks>
    /// The existing resource annotation is only applied when the execution context is not in publish mode.
    /// </remarks>
    /// <example>
    /// Use an existing scheduler instead of provisioning a new one:
    /// <code>
    /// var builder = DistributedApplication.CreateBuilder(args);
    /// var scheduler = builder.AddDurableTaskScheduler("scheduler")
    ///     .RunAsExisting("Endpoint=https://example;...;");
    /// </code>
    /// </example>
    [AspireExportIgnore(Reason = "Polyglot export is via RunAsExistingCore which accepts both string and parameter resource inputs.")]
    [Experimental("ASPIREDURABLETASK001", UrlFormat = "https://aka.ms/aspire/diagnostics/{0}")]
    public static IResourceBuilder<DurableTaskSchedulerResource> RunAsExisting(this IResourceBuilder<DurableTaskSchedulerResource> builder, string connectionString)
    {
        if (!builder.ApplicationBuilder.ExecutionContext.IsPublishMode)
        {
            builder.WithAnnotation(new DurableTaskSchedulerConnectionStringAnnotation(connectionString));
        }

        return builder;
    }

    /// <summary>
    /// Configures the Durable Task scheduler to use an existing scheduler instance referenced by the provided connection string.
    /// No new scheduler resource is provisioned.
    /// </summary>
    /// <param name="builder">The scheduler resource builder.</param>
    /// <param name="connectionString">The connection string parameter referencing the existing Durable Task scheduler instance.</param>
    /// <returns>The same <see cref="IResourceBuilder{DurableTaskSchedulerResource}"/> instance for fluent chaining.</returns>
    /// <remarks>
    /// The existing resource annotation is only applied when the execution context is not in publish mode.
    /// </remarks>
    /// <example>
    /// Use an existing scheduler where the connection string is supplied via a parameter:
    /// <code>
    /// var builder = DistributedApplication.CreateBuilder(args);
    /// var schedulerConnectionString = builder.AddParameter("schedulerConnectionString");
    ///
    /// var scheduler = builder.AddDurableTaskScheduler("scheduler")
    ///     .RunAsExisting(schedulerConnectionString);
    /// </code>
    /// </example>
    [AspireExportIgnore(Reason = "Polyglot export is via RunAsExistingCore which accepts both string and parameter resource inputs.")]
    [Experimental("ASPIREDURABLETASK001", UrlFormat = "https://aka.ms/aspire/diagnostics/{0}")]
    public static IResourceBuilder<DurableTaskSchedulerResource> RunAsExisting(this IResourceBuilder<DurableTaskSchedulerResource> builder, IResourceBuilder<ParameterResource> connectionString)
    {
        if (!builder.ApplicationBuilder.ExecutionContext.IsPublishMode)
        {
            builder.WithAnnotation(new DurableTaskSchedulerConnectionStringAnnotation(connectionString.Resource));
        }

        return builder;
    }

    /// <summary>
    /// Configures the Durable Task scheduler to use an existing scheduler instance from a connection string or parameter resource.
    /// </summary>
    [AspireExport("runAsExisting")]
#pragma warning disable ASPIREDURABLETASK001
    internal static IResourceBuilder<DurableTaskSchedulerResource> RunAsExistingCore(
        this IResourceBuilder<DurableTaskSchedulerResource> builder,
        [AspireUnion(typeof(string), typeof(IResourceBuilder<ParameterResource>))] object connectionString)
        => connectionString switch
        {
            string value => builder.RunAsExisting(value),
            IResourceBuilder<ParameterResource> parameter => builder.RunAsExisting(parameter),
            _ => throw new ArgumentException($"Unexpected connection string type: {connectionString.GetType().Name}", nameof(connectionString))
        };
#pragma warning restore ASPIREDURABLETASK001

    /// <summary>
    /// Configures the Durable Task scheduler to run using the local emulator (only in non-publish modes).
    /// </summary>
    /// <param name="builder">The resource builder for the scheduler.</param>
    /// <param name="configureContainer">Callback that exposes underlying container used for emulation to allow for customization.</param>
    /// <returns>The same <see cref="IResourceBuilder{DurableTaskSchedulerResource}"/> instance for chaining.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <example>
    /// Run the scheduler locally using the emulator:
    /// <code>
    /// var builder = DistributedApplication.CreateBuilder(args);
    /// var scheduler = builder.AddDurableTaskScheduler("scheduler")
    ///     .RunAsEmulator();
    /// </code>
    /// </example>
    [AspireExport(RunSyncOnBackgroundThread = true)]
    [Experimental("ASPIREDURABLETASK001", UrlFormat = "https://aka.ms/aspire/diagnostics/{0}")]
    public static IResourceBuilder<DurableTaskSchedulerResource> RunAsEmulator(this IResourceBuilder<DurableTaskSchedulerResource> builder, Action<IResourceBuilder<DurableTaskSchedulerEmulatorResource>>? configureContainer = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

        if (builder.ApplicationBuilder.ExecutionContext.IsPublishMode)
        {
            return builder;
        }

        // Mark this resource as an emulator for consistent resource identification and tooling support
        builder.WithAnnotation(new EmulatorResourceAnnotation());

        // Propagate emulator annotation to any hubs already registered with this scheduler,
        // so the Azure provisioner skips them.
        foreach (var hub in builder.Resource.Hubs)
        {
            if (!hub.IsEmulator())
            {
                hub.Annotations.Add(new EmulatorResourceAnnotation());
            }
        }

        builder.WithHttpEndpoint(name: "grpc", targetPort: 8080)
               .WithEndpoint("grpc", endpoint => endpoint.Transport = "http2")
               .WithHttpEndpoint(name: "http", targetPort: 8081)
               .WithHttpEndpoint(name: "dashboard", targetPort: 8082)
               .WithUrlForEndpoint("dashboard", c =>
               {
                   c.DisplayText = "Manage";
                   c.DisplayOrder = 1;
               })
               .WithAnnotation(new ContainerImageAnnotation
               {
                   Registry = DurableTaskSchedulerEmulatorContainerImageTags.Registry,
                   Image = DurableTaskSchedulerEmulatorContainerImageTags.Image,
                   Tag = DurableTaskSchedulerEmulatorContainerImageTags.Tag
               });

        var emulatorResource = new DurableTaskSchedulerEmulatorResource(builder.Resource);

        var surrogateBuilder =
            builder
                .ApplicationBuilder
                .CreateResourceBuilder(emulatorResource)
                .WithEnvironment(
                    context =>
                    {
                        ReferenceExpressionBuilder namesBuilder = new();

                        var durableTaskHubNames =
                            builder
                                .ApplicationBuilder
                                .Resources
                                .OfType<DurableTaskHubResource>()
                                .Where(th => th.Parent == builder.Resource)
                                .Select(th => th.TaskHubName)
                                .ToList();

                        for (int i = 0; i < durableTaskHubNames.Count; i++)
                        {
                            if (i > 0)
                            {
                                namesBuilder.AppendLiteral(", ");
                            }

                            namesBuilder.AppendFormatted(durableTaskHubNames[i]);
                        }

                        context.EnvironmentVariables["DTS_TASK_HUB_NAMES"] = namesBuilder.Build();
                    });

        configureContainer?.Invoke(surrogateBuilder);

        return builder;
    }

    /// <summary>
    /// Adds a Durable Task hub resource associated with the specified scheduler.
    /// </summary>
    /// <param name="builder">The scheduler resource builder.</param>
    /// <param name="name">The logical name of the task hub resource.</param>
    /// <returns>An <see cref="IResourceBuilder{TResource}"/> for the task hub resource.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <example>
    /// Add a task hub under a scheduler:
    /// <code>
    /// var builder = DistributedApplication.CreateBuilder(args);
    /// var scheduler = builder.AddDurableTaskScheduler("scheduler").RunAsEmulator();
    ///
    /// var hub = scheduler.AddTaskHub("hub")
    ///     .WithTaskHubName("MyTaskHub");
    /// </code>
    /// </example>
    [AspireExport]
    [Experimental("ASPIREDURABLETASK001", UrlFormat = "https://aka.ms/aspire/diagnostics/{0}")]
    public static IResourceBuilder<DurableTaskHubResource> AddTaskHub(this IResourceBuilder<DurableTaskSchedulerResource> builder, [ResourceName] string name)
    {
        var hub = new DurableTaskHubResource(name, builder.Resource);

        // If the scheduler is already in emulator mode, propagate the annotation so the
        // Azure provisioner skips this hub resource.
        if (builder.Resource.IsEmulator())
        {
            hub.Annotations.Add(new EmulatorResourceAnnotation());
        }

        builder.Resource.Hubs.Add(hub);

        var hubBuilder = builder.ApplicationBuilder.AddResource(hub)
            .WithIconName("CalendarClock");

        // Mark the hub Running once ready and publish the local dashboard URL for emulator hubs.
        // Azure-provisioned hub URLs depend on provisioning outputs and are added by
        // DurableTaskDashboardUrlService, so preserve any URLs already on the snapshot.
        hubBuilder.OnResourceReady(
            async (r, e, ct) =>
            {
                var notifications = e.Services.GetRequiredService<ResourceNotificationService>();

                var url = builder.Resource.IsEmulator
                    ? await ReferenceExpression.Create($"{r.Parent.EmulatorDashboardEndpoint}/subscriptions/local/schedulers/emulator/taskhubs/{r.TaskHubName}/orchestrations").GetValueAsync(ct).ConfigureAwait(false)
                    : null;

                await notifications.PublishUpdateAsync(r, snapshot => snapshot with
                {
                    State = KnownResourceStates.Running,
                    Urls = url is not null
                        ? [new("dashboard", url, false) { DisplayProperties = new() { DisplayName = "Task Hub Dashboard" } }]
                        : snapshot.Urls
                }).ConfigureAwait(false);
            });

        // Register the background service that watches resource state updates and adds
        // dashboard URL annotations to Azure-provisioned hub resources when provisioning outputs become available.
        // TryAddEnumerable ensures it is only registered once even if AddTaskHub is called multiple times.
        builder.ApplicationBuilder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, DurableTaskDashboardUrlService>());

        return hubBuilder
            .WithDefaultRoleAssignments(
                DurableTaskSchedulerBuiltInRole.GetBuiltInRoleName,
                DurableTaskSchedulerBuiltInRole.DurableTaskDataContributor);
    }

    /// <summary>
    /// Sets the name of the Durable Task hub.
    /// </summary>
    /// <param name="builder">The task hub resource builder.</param>
    /// <param name="taskHubName">The name of the Task Hub.</param>
    /// <returns>The same <see cref="IResourceBuilder{DurableTaskHubResource}"/> instance for fluent chaining.</returns>
    /// <example>
    /// Set the task hub name:
    /// <code>
    /// var builder = DistributedApplication.CreateBuilder(args);
    /// var scheduler = builder.AddDurableTaskScheduler("scheduler").RunAsEmulator();
    /// var hub = scheduler.AddTaskHub("hub").WithTaskHubName("MyTaskHub");
    /// </code>
    /// </example>
    [AspireExportIgnore(Reason = "Polyglot export is via WithTaskHubNameCore which accepts both string and parameter resource inputs.")]
    [Experimental("ASPIREDURABLETASK001", UrlFormat = "https://aka.ms/aspire/diagnostics/{0}")]
    public static IResourceBuilder<DurableTaskHubResource> WithTaskHubName(this IResourceBuilder<DurableTaskHubResource> builder, string taskHubName)
    {
        return builder.WithAnnotation(new DurableTaskHubNameAnnotation(taskHubName));
    }

    /// <summary>
    /// Sets the name of the Durable Task hub using a parameter resource.
    /// </summary>
    /// <param name="builder">The task hub resource builder.</param>
    /// <param name="taskHubName">A parameter resource that resolves to the Task Hub name.</param>
    /// <returns>The same <see cref="IResourceBuilder{DurableTaskHubResource}"/> instance for fluent chaining.</returns>
    /// <example>
    /// Set the task hub name from a parameter:
    /// <code>
    /// var builder = DistributedApplication.CreateBuilder(args);
    /// var taskHubName = builder.AddParameter("taskHubName");
    ///
    /// var scheduler = builder.AddDurableTaskScheduler("scheduler").RunAsEmulator();
    /// var hub = scheduler.AddTaskHub("hub").WithTaskHubName(taskHubName);
    /// </code>
    /// </example>
    [AspireExportIgnore(Reason = "Polyglot export is via WithTaskHubNameCore which accepts both string and parameter resource inputs.")]
    [Experimental("ASPIREDURABLETASK001", UrlFormat = "https://aka.ms/aspire/diagnostics/{0}")]
    public static IResourceBuilder<DurableTaskHubResource> WithTaskHubName(this IResourceBuilder<DurableTaskHubResource> builder, IResourceBuilder<ParameterResource> taskHubName)
    {
        return builder.WithAnnotation(new DurableTaskHubNameAnnotation(taskHubName.Resource));
    }

    /// <summary>
    /// Sets the Durable Task hub name from a string or parameter resource.
    /// </summary>
    [AspireExport("withTaskHubName")]
#pragma warning disable ASPIREDURABLETASK001
    internal static IResourceBuilder<DurableTaskHubResource> WithTaskHubNameCore(
        this IResourceBuilder<DurableTaskHubResource> builder,
        [AspireUnion(typeof(string), typeof(IResourceBuilder<ParameterResource>))] object taskHubName)
        => taskHubName switch
        {
            string value => builder.WithTaskHubName(value),
            IResourceBuilder<ParameterResource> parameter => builder.WithTaskHubName(parameter),
            _ => throw new ArgumentException($"Unexpected task hub name type: {taskHubName.GetType().Name}", nameof(taskHubName))
        };
#pragma warning restore ASPIREDURABLETASK001

    /// <summary>
    /// Assigns the specified roles to the given resource, granting it the necessary permissions
    /// on the target Durable Task Scheduler resource. This replaces the default role assignments for the resource.
    /// </summary>
    /// <typeparam name="T">The type of the resource to assign the roles to.</typeparam>
    /// <param name="builder">The resource to which the specified roles will be assigned.</param>
    /// <param name="target">The target Durable Task Scheduler resource.</param>
    /// <param name="roles">The built-in Durable Task Scheduler roles to be assigned.</param>
    /// <returns>The updated <see cref="IResourceBuilder{T}"/> with the applied role assignments.</returns>
    /// <remarks>
    /// This overload is not available in polyglot app hosts. Use
    /// <see cref="WithRoleAssignments{T}(IResourceBuilder{T}, IResourceBuilder{DurableTaskSchedulerResource}, DurableTaskSchedulerRole[])"/>
    /// instead.
    /// <example>
    /// <code>
    /// var builder = DistributedApplication.CreateBuilder(args);
    ///
    /// var scheduler = builder.AddDurableTaskScheduler("scheduler");
    ///
    /// var worker = builder.AddProject&lt;Projects.Worker&gt;("worker")
    ///   .WithRoleAssignments(scheduler, DurableTaskSchedulerBuiltInRole.DurableTaskWorker)
    ///   .WithReference(scheduler);
    /// </code>
    /// </example>
    /// </remarks>
    [AspireExportIgnore(Reason = "DurableTaskSchedulerBuiltInRole is a custom type not compatible with ATS. Use the DurableTaskSchedulerRole-based overload instead.")]
    [Experimental("ASPIREDURABLETASK001", UrlFormat = "https://aka.ms/aspire/diagnostics/{0}")]
    public static IResourceBuilder<T> WithRoleAssignments<T>(
        this IResourceBuilder<T> builder,
        IResourceBuilder<DurableTaskSchedulerResource> target,
        params DurableTaskSchedulerBuiltInRole[] roles)
        where T : IResource
    {
        return builder.WithRoleAssignments(target, DurableTaskSchedulerBuiltInRole.GetBuiltInRoleName, roles);
    }

    /// <summary>
    /// Assigns Durable Task Scheduler roles to a resource.
    /// </summary>
    [AspireExport("withDurableTaskSchedulerRoleAssignments")]
#pragma warning disable ASPIREDURABLETASK001
    internal static IResourceBuilder<T> WithRoleAssignments<T>(
        this IResourceBuilder<T> builder,
        IResourceBuilder<DurableTaskSchedulerResource> target,
        params DurableTaskSchedulerRole[] roles)
        where T : IResource
    {
        if (roles is null || roles.Length == 0)
        {
            return builder.WithRoleAssignments(target, Array.Empty<DurableTaskSchedulerBuiltInRole>());
        }

        var builtInRoles = new DurableTaskSchedulerBuiltInRole[roles.Length];
        for (var i = 0; i < roles.Length; i++)
        {
            builtInRoles[i] = roles[i] switch
            {
                DurableTaskSchedulerRole.DurableTaskDataContributor => DurableTaskSchedulerBuiltInRole.DurableTaskDataContributor,
                DurableTaskSchedulerRole.DurableTaskDataReader => DurableTaskSchedulerBuiltInRole.DurableTaskDataReader,
                DurableTaskSchedulerRole.DurableTaskWorker => DurableTaskSchedulerBuiltInRole.DurableTaskWorker,
                _ => throw new ArgumentException($"'{roles[i]}' is not a valid {nameof(DurableTaskSchedulerRole)} value.", nameof(roles))
            };
        }

        return builder.WithRoleAssignments(target, builtInRoles);
    }
#pragma warning restore ASPIREDURABLETASK001

    /// <summary>
    /// Assigns the specified roles to the given resource, granting it the necessary permissions
    /// on the target Durable Task Hub resource. This replaces the default role assignments for the resource.
    /// </summary>
    /// <typeparam name="T">The type of the resource to assign the roles to.</typeparam>
    /// <param name="builder">The resource to which the specified roles will be assigned.</param>
    /// <param name="target">The target Durable Task Hub resource.</param>
    /// <param name="roles">The built-in Durable Task Scheduler roles to be assigned.</param>
    /// <returns>The updated <see cref="IResourceBuilder{T}"/> with the applied role assignments.</returns>
    /// <remarks>
    /// This overload is not available in polyglot app hosts. Use
    /// <see cref="WithRoleAssignments{T}(IResourceBuilder{T}, IResourceBuilder{DurableTaskHubResource}, DurableTaskSchedulerRole[])"/>
    /// instead.
    /// <example>
    /// <code>
    /// var builder = DistributedApplication.CreateBuilder(args);
    ///
    /// var scheduler = builder.AddDurableTaskScheduler("scheduler");
    /// var hub = scheduler.AddTaskHub("hub");
    ///
    /// var worker = builder.AddProject&lt;Projects.Worker&gt;("worker")
    ///   .WithRoleAssignments(hub, DurableTaskSchedulerBuiltInRole.DurableTaskWorker)
    ///   .WithReference(hub);
    /// </code>
    /// </example>
    /// </remarks>
    [AspireExportIgnore(Reason = "DurableTaskSchedulerBuiltInRole is a custom type not compatible with ATS. Use the DurableTaskSchedulerRole-based overload instead.")]
    [Experimental("ASPIREDURABLETASK001", UrlFormat = "https://aka.ms/aspire/diagnostics/{0}")]
    public static IResourceBuilder<T> WithRoleAssignments<T>(
        this IResourceBuilder<T> builder,
        IResourceBuilder<DurableTaskHubResource> target,
        params DurableTaskSchedulerBuiltInRole[] roles)
        where T : IResource
    {
        return builder.WithRoleAssignments(target, DurableTaskSchedulerBuiltInRole.GetBuiltInRoleName, roles);
    }

    /// <summary>
    /// Assigns Durable Task Scheduler roles to a resource scoped to a task hub.
    /// </summary>
    [AspireExport("withDurableTaskHubRoleAssignments")]
#pragma warning disable ASPIREDURABLETASK001
    internal static IResourceBuilder<T> WithRoleAssignments<T>(
        this IResourceBuilder<T> builder,
        IResourceBuilder<DurableTaskHubResource> target,
        params DurableTaskSchedulerRole[] roles)
        where T : IResource
    {
        if (roles is null || roles.Length == 0)
        {
            return builder.WithRoleAssignments(target, Array.Empty<DurableTaskSchedulerBuiltInRole>());
        }

        var builtInRoles = new DurableTaskSchedulerBuiltInRole[roles.Length];
        for (var i = 0; i < roles.Length; i++)
        {
            builtInRoles[i] = roles[i] switch
            {
                DurableTaskSchedulerRole.DurableTaskDataContributor => DurableTaskSchedulerBuiltInRole.DurableTaskDataContributor,
                DurableTaskSchedulerRole.DurableTaskDataReader => DurableTaskSchedulerBuiltInRole.DurableTaskDataReader,
                DurableTaskSchedulerRole.DurableTaskWorker => DurableTaskSchedulerBuiltInRole.DurableTaskWorker,
                _ => throw new ArgumentException($"'{roles[i]}' is not a valid {nameof(DurableTaskSchedulerRole)} value.", nameof(roles))
            };
        }

        return builder.WithRoleAssignments(target, builtInRoles);
    }
#pragma warning restore ASPIREDURABLETASK001
}
