// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIREPIPELINES001 // Type is for evaluation purposes only and is subject to change or removal in future updates. Suppress this diagnostic to proceed.
#pragma warning disable ASPIRECOMPUTE003 // Type is for evaluation purposes only and is subject to change or removal in future updates. Suppress this diagnostic to proceed.

using System.Diagnostics.CodeAnalysis;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Pipelines;
using Aspire.Hosting.Publishing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Aspire.Hosting;

/// <summary>
/// Provides extension methods for building resources into container images that are pushed to a container registry
/// instead of being run or deployed as services.
/// </summary>
[Experimental("ASPIRECOMPUTE003", UrlFormat = "https://aka.ms/aspire/diagnostics/{0}")]
public static class ContainerImageResourceBuilderExtensions
{
    /// <summary>
    /// Converts a .NET project or Dockerfile-backed resource into a container image that is built and pushed to
    /// <paramref name="registry"/> instead of being run or deployed.
    /// </summary>
    /// <typeparam name="TSource">The type of the source resource.</typeparam>
    /// <typeparam name="TContainerRegistry">The type of the container registry resource.</typeparam>
    /// <param name="source">The resource whose container image is built.</param>
    /// <param name="registry">The container registry the image is pushed to.</param>
    /// <param name="name">The name of the image resource. Defaults to <c>{source}-image</c>.</param>
    /// <returns>A resource builder for the <see cref="ContainerImageResource"/>.</returns>
    /// <remarks>
    /// <para>
    /// In run mode the source resource is removed from the application model so it is never launched. The image resource
    /// builds the source image with the local container runtime and pushes it to <paramref name="registry"/> once the registry
    /// is available.
    /// </para>
    /// <para>
    /// In publish and deploy mode the source resource stays in the model so its existing build and push pipeline steps run,
    /// but it is excluded from compute environments, so no service is deployed for it.
    /// </para>
    /// <para>
    /// Pass the returned builder to
    /// <see cref="WithReference{TDestination}(IResourceBuilder{TDestination}, IResourceBuilder{ContainerImageResource}, string?)"/>
    /// to give another resource the fully qualified image reference.
    /// </para>
    /// </remarks>
    /// <example>
    /// <code lang="csharp">
    /// var acr = builder.AddAzureContainerRegistry("acr");
    /// var workerImage = builder.AddProject&lt;Projects.Worker&gt;("worker")
    ///     .AsContainerImage(acr);
    ///
    /// builder.AddProject&lt;Projects.Dispatcher&gt;("dispatcher")
    ///     .WithReference(workerImage); // WORKER_IMAGE=myacr.azurecr.io/worker:tag
    /// </code>
    /// </example>
    /// <exception cref="InvalidOperationException">
    /// The source resource does not build a container image, or has already been converted into a container image.
    /// </exception>
    [AspireExportIgnore(Reason = "Push-only container images are experimental and not yet part of the ATS surface.")]
    public static IResourceBuilder<ContainerImageResource> AsContainerImage<TSource, TContainerRegistry>(
        this IResourceBuilder<TSource> source,
        IResourceBuilder<TContainerRegistry> registry,
        string? name = null)
        where TSource : IResource
        where TContainerRegistry : IResource, IContainerRegistry
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(registry);

        var sourceResource = source.Resource;

        if (sourceResource.HasAnnotationOfType<ContainerImageOnlyAnnotation>())
        {
            throw new InvalidOperationException(
                $"Resource '{sourceResource.Name}' has already been converted into a container image.");
        }

        if (!sourceResource.RequiresImageBuildAndPush())
        {
            throw new InvalidOperationException(
                $"Resource '{sourceResource.Name}' cannot be converted into a container image because it does not build " +
                "one. Only .NET projects and Dockerfile-backed resources with an entrypoint are supported.");
        }

        var appBuilder = source.ApplicationBuilder;
        var imageResource = new ContainerImageResource(name ?? $"{sourceResource.Name}-image", sourceResource, registry.Resource);

        source.WithContainerRegistry(registry);
        sourceResource.Annotations.Add(new ContainerImageOnlyAnnotation(imageResource));

        var imageBuilder = appBuilder.AddResource(imageResource)
            .WithReferenceRelationship(registry.Resource)
            .ExcludeFromManifest();

        if (appBuilder.ExecutionContext.IsRunMode)
        {
            ConfigureRunMode(appBuilder, source, imageBuilder, registry);
        }
        else
        {
            ConfigurePublishMode(imageBuilder);
        }

        return imageBuilder;
    }

    /// <summary>
    /// Injects the fully qualified reference of a pushed container image into a resource as an environment variable.
    /// </summary>
    /// <typeparam name="TDestination">The type of the destination resource.</typeparam>
    /// <param name="builder">The resource that receives the image reference.</param>
    /// <param name="image">The container image resource.</param>
    /// <param name="environmentVariableName">
    /// The environment variable name. Defaults to the image resource name converted to an environment variable name,
    /// for example <c>worker-image</c> becomes <c>WORKER_IMAGE</c>.
    /// </param>
    /// <returns>The <paramref name="builder"/> for chaining.</returns>
    /// <remarks>
    /// In run mode the destination waits until the image has been pushed before it starts.
    /// </remarks>
    [AspireExportIgnore(Reason = "Push-only container images are experimental and not yet part of the ATS surface.")]
    public static IResourceBuilder<TDestination> WithReference<TDestination>(
        this IResourceBuilder<TDestination> builder,
        IResourceBuilder<ContainerImageResource> image,
        string? environmentVariableName = null)
        where TDestination : IResourceWithEnvironment, IResourceWithWaitSupport
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(image);

        environmentVariableName ??= EnvironmentVariableNameEncoder.Encode(image.Resource.Name).ToUpperInvariant();

        return builder
            .WithEnvironment(context => context.EnvironmentVariables[environmentVariableName] = image.Resource.Image)
            .WithReferenceRelationship(image.Resource)
            .WaitFor(image);
    }

    private static void ConfigureRunMode<TSource, TContainerRegistry>(
        IDistributedApplicationBuilder appBuilder,
        IResourceBuilder<TSource> source,
        IResourceBuilder<ContainerImageResource> imageBuilder,
        IResourceBuilder<TContainerRegistry> registry)
        where TSource : IResource
        where TContainerRegistry : IResource, IContainerRegistry
    {
        // Removing the source keeps the orchestrator from launching it. The image resource still holds the source
        // instance, so its build and push annotations remain available to the container image manager.
        appBuilder.Resources.Remove(source.Resource);

        // Every build pushes under a new tag (timestamp plus random suffix), so a consumer never receives a reference that a
        // later run overwrites. The tag is chosen once here so the pushed image and the reference injected into consumers
        // agree. The callback is added before any user callbacks, which run afterwards and can still override the tag.
        var runTag = DistributedApplicationPipeline.CreateUniqueImageTag("aspire-run");
        source.Resource.Annotations.Add(new ContainerImagePushOptionsCallbackAnnotation(context =>
        {
            context.Options.RemoteImageTag = runTag;
        }));

        // Registries created by AddContainerRegistry are not part of the run-mode model, so there is nothing to wait on.
        if (appBuilder.Resources.Contains(registry.Resource))
        {
            imageBuilder.WaitFor(appBuilder.CreateResourceBuilder<IResource>(registry.Resource));
        }

        imageBuilder
            .WithInitialState(new CustomResourceSnapshot
            {
                ResourceType = "ContainerImage",
                State = KnownResourceStates.NotStarted,
                Properties = []
            })
            .OnInitializeResource(async (image, evt, ct) =>
            {
                try
                {
                    // Performs the waits configured on the image resource, including waiting for the registry.
                    await evt.Eventing.PublishAsync(new BeforeResourceStartedEvent(image, evt.Services), ct).ConfigureAwait(false);

                    await evt.Notifications.PublishUpdateAsync(image, s => s with
                    {
                        State = new ResourceStateSnapshot("Building", KnownResourceStateStyles.Info)
                    }).ConfigureAwait(false);

                    var imageManager = evt.Services.GetRequiredService<IResourceContainerImageManager>();
                    await imageManager.BuildImageAsync(image.Source, ct).ConfigureAwait(false);

                    await evt.Notifications.PublishUpdateAsync(image, s => s with
                    {
                        State = new ResourceStateSnapshot("Pushing", KnownResourceStateStyles.Info)
                    }).ConfigureAwait(false);

                    await evt.Eventing.PublishAsync(new BeforeContainerImagePushEvent(image, evt.Services), ct).ConfigureAwait(false);
                    await imageManager.PushImageAsync(image.Source, ct).ConfigureAwait(false);

                    IValueProvider imageValue = image.Image;
                    var imageReference = await imageValue.GetValueAsync(ct).ConfigureAwait(false);

                    evt.Logger.LogInformation("Pushed container image '{Image}'.", imageReference);

                    await evt.Notifications.PublishUpdateAsync(image, s => s with
                    {
                        State = KnownResourceStates.Running,
                        Properties = [.. s.Properties, new ResourcePropertySnapshot("container.image", imageReference)]
                    }).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    evt.Logger.LogError(ex, "Failed to build and push container image for resource '{ResourceName}'.", image.Source.Name);

                    await evt.Notifications.PublishUpdateAsync(image, s => s with
                    {
                        State = KnownResourceStates.FailedToStart
                    }).ConfigureAwait(false);
                }
            });
    }

    private static void ConfigurePublishMode(IResourceBuilder<ContainerImageResource> imageBuilder)
    {
        var imageResource = imageBuilder.Resource;
        var stepName = $"publish-container-image-{imageResource.Name}";

        // The source resource's existing push step does the work; this step gives the image a named node in the deploy
        // graph so that deploy pulls in the source build and push even when no compute environment deploys anything.
        imageBuilder.WithAnnotation(new PipelineStepAnnotation(_ => new PipelineStep
        {
            Name = stepName,
            Description = $"Publishes the container image for {imageResource.Source.Name}.",
            Action = _ => Task.CompletedTask,
            RequiredBySteps = [WellKnownPipelineSteps.Deploy],
            Resource = imageResource
        }));

        imageBuilder.WithAnnotation(new PipelineConfigurationAnnotation(context =>
        {
            context.GetSteps(imageResource)
                .DependsOn(context.GetSteps(imageResource.Source, WellKnownPipelineTags.PushContainerImage));
        }));
    }
}
