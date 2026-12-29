// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIREPIPELINES003 // Type is for evaluation purposes only and is subject to change or removal in future updates. Suppress this diagnostic to proceed.

using System.Runtime.CompilerServices;
using System.Text;
using Aspire.Hosting.Ats;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.ApplicationModel.Docker;
using Aspire.Hosting.Pipelines;
using Aspire.Hosting.Publishing;
using Aspire.Hosting.Utils;
using Microsoft.Extensions.DependencyInjection;

namespace Aspire.Hosting;

/// <summary>
/// Provides extension methods for <see cref="IDistributedApplicationBuilder"/> to add container resources to the application.
/// </summary>
public static class ContainerResourceBuilderExtensions
{
    /// <summary>
    /// Set whether a container resource can use proxied endpoints or whether they should be disabled for all endpoints belonging to the resource.
    /// </summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="proxyEnabled">Should endpoints for the resource support using a proxy?</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <remarks>
    /// This method is intended to support scenarios with persistent lifetime resources where it is desirable for the resource to be accessible over the same
    /// port whether the Aspire application is running or not. Proxied endpoints bind ports that are only accessible while the Aspire application is running.
    /// The user needs to be careful to ensure that endpoints are using unique ports when disabling proxy support as by default for proxy-less
    /// endpoints, Aspire will allocate the target port as the host port, which will increase the chance of port conflicts.
    /// </remarks>
    // Keep this method on ContainerResourceBuilderExtensions for binary compatibility; moving it changes the declaring type in metadata.
    [AspireExportIgnore(Reason = "Binary compatibility shim for the resource-level WithEndpointProxySupport overload.")]
    public static IResourceBuilder<T> WithEndpointProxySupport<T>(this IResourceBuilder<T> builder, bool proxyEnabled) where T : ContainerResource
    {
        return ResourceBuilderExtensions.SetEndpointProxySupport(builder, proxyEnabled);
    }

    /// <summary>
    /// Ensures that a container resource has PipelineStepAnnotations for building and pushing.
    /// </summary>
    /// <typeparam name="T">The type of container resource.</typeparam>
    /// <param name="builder">The resource builder.</param>
    internal static IResourceBuilder<T> EnsureBuildAndPushPipelineAnnotations<T>(this IResourceBuilder<T> builder) where T : ContainerResource
    {
        builder.WithAnnotation(new PipelineStepAnnotation((factoryContext) =>
        {
            var steps = new List<PipelineStep>();

            if (builder.Resource.IsExcludedFromPublish())
            {
                return steps;
            }

            if (builder.Resource.RequiresImageBuild())
            {
                var buildStep = new PipelineStep
                {
                    Name = $"build-{builder.Resource.Name}",
                    Action = async ctx =>
                    {
                        var containerImageBuilder = ctx.Services.GetRequiredService<IResourceContainerImageManager>();
                        await containerImageBuilder.BuildImageAsync(
                            builder.Resource,
                            ctx.CancellationToken).ConfigureAwait(false);
                    },
                    Tags = [WellKnownPipelineTags.BuildCompute],
                    RequiredBySteps = [WellKnownPipelineSteps.Build],
                    DependsOnSteps = [WellKnownPipelineSteps.BuildPrereq, WellKnownPipelineSteps.CheckContainerRuntime],
                    Resource = builder.Resource
                };
                steps.Add(buildStep);
            }

            if (builder.Resource.RequiresImageBuildAndPush())
            {
                var pushStep = new PipelineStep
                {
                    Name = $"push-{builder.Resource.Name}",
                    Action = ctx => PipelineStepHelpers.PushImageToRegistryAsync(builder.Resource, ctx),
                    Tags = [WellKnownPipelineTags.PushContainerImage],
                    RequiredBySteps = [WellKnownPipelineSteps.Push],
                    Resource = builder.Resource
                };
                steps.Add(pushStep);
            }

            return steps;
        }), ResourceAnnotationMutationBehavior.Replace);

        return builder.WithAnnotation(new PipelineConfigurationAnnotation(context =>
        {
            var buildSteps = context.GetSteps(builder.Resource, WellKnownPipelineTags.BuildCompute);
            var pushSteps = context.GetSteps(builder.Resource, WellKnownPipelineTags.PushContainerImage);

            pushSteps.DependsOn(buildSteps);
            pushSteps.DependsOn(WellKnownPipelineSteps.PushPrereq);
        }), ResourceAnnotationMutationBehavior.Append);
    }

    /// <summary>
    /// Adds a container resource to the application. Uses the "latest" tag.
    /// </summary>
    /// <param name="builder">The <see cref="IDistributedApplicationBuilder"/>.</param>
    /// <param name="name">The name of the resource.</param>
    /// <param name="image">The container image name. The tag is assumed to be "latest".</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/> for chaining.</returns>
    [AspireExportIgnore(Reason = "Use the polyglot addContainer overload that accepts a string or AddContainerOptions value.")]
    public static IResourceBuilder<ContainerResource> AddContainer(this IDistributedApplicationBuilder builder, [ResourceName] string name, string image)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(image);

        var container = new ContainerResource(name);
        return builder.AddResource(container)
                      .WithImage(image);
    }

    /// <summary>
    /// Adds a container resource to the application.
    /// </summary>
    /// <param name="builder">The <see cref="IDistributedApplicationBuilder"/>.</param>
    /// <param name="name">The name of the resource.</param>
    /// <param name="image">The container image name.</param>
    /// <param name="tag">The container image tag.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/> for chaining.</returns>
    [AspireExportIgnore(Reason = "Use the polyglot addContainer overload that accepts a string or AddContainerOptions value.")]
    public static IResourceBuilder<ContainerResource> AddContainer(this IDistributedApplicationBuilder builder, [ResourceName] string name, string image, string tag)
    {
        return AddContainer(builder, name, image)
           .WithImageTag(tag);
    }

    /// <summary>
    /// Adds a container resource to the application.
    /// </summary>
    /// <param name="builder">The <see cref="IDistributedApplicationBuilder"/>.</param>
    /// <param name="name">The name of the resource.</param>
    /// <param name="image">The image name or image options for the container.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/> for chaining.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    [AspireExport("addContainer")]
    internal static IResourceBuilder<ContainerResource> AddContainerForPolyglot(
        this IDistributedApplicationBuilder builder,
        [ResourceName] string name,
        [AspireUnion(typeof(string), typeof(AddContainerOptions))] object image)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(image);

        return image switch
        {
            string imageName => AddContainer(builder, name, imageName),
            AddContainerOptions options => AddContainer(builder, name, options),
            _ => throw new ArgumentException("Image must be a string or AddContainerOptions.", nameof(image))
        };
    }

    private static IResourceBuilder<ContainerResource> AddContainer(
        IDistributedApplicationBuilder builder,
        string name,
        AddContainerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrEmpty(options.Image);

        if (options.Tag is { } tag)
        {
            ArgumentException.ThrowIfNullOrEmpty(tag);
            return AddContainer(builder, name, options.Image, tag);
        }

        return AddContainer(builder, name, options.Image);
    }

    /// <summary>
    /// Adds a volume to a container resource.
    /// </summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="name">The name of the volume.</param>
    /// <param name="target">The target path where the volume is mounted in the container.</param>
    /// <param name="isReadOnly">A flag that indicates if the volume should be mounted as read-only.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <remarks>
    /// <para>
    /// Volumes are used to persist file-based data generated by and used by the container. They are managed by the container runtime and can be shared among multiple containers.
    /// They are not shared with the host's file-system. To mount files from the host inside the container, call <see cref="WithBindMount{T}(IResourceBuilder{T}, string, string, bool)"/>.
    /// </para>
    /// <para>
    /// Named volumes are preserved independently of the container lifetime. A session-lifetime
    /// container is removed when the AppHost stops and reuses the named volume on its next run.
    /// A persistent-lifetime container can remain running and keeps the same attached volume.
    /// </para>
    /// <para>
    /// If a value for the <paramref name="name"/> of the volume is not provided, the volume is created as an "anonymous volume" and will be given a random name by the container
    /// runtime. To share a volume between multiple containers, specify the same <paramref name="name"/>.
    /// </para>
    /// <para>
    /// The <paramref name="target"/> path specifies the path the volume will be mounted inside the container's file system.
    /// </para>
    /// <example>
    /// Adds a volume named <c>data</c> that will be mounted in the container's file system at the path <c>/usr/data</c>:
    /// <code language="csharp">
    /// var builder = DistributedApplication.CreateBuilder(args);
    ///
    /// builder.AddContainer("mycontainer", "myimage")
    ///        .WithVolume("data", "/usr/data");
    ///
    /// builder.Build().Run();
    /// </code>
    /// </example>
    /// </remarks>
    // Note: [AspireExport] is on CoreExports.WithVolume which reorders parameters
    // so the required 'target' comes before the optional 'name' - better for polyglot APIs.
    [OverloadResolutionPriority(1)]
    [AspireExportIgnore(Reason = "Polyglot export is via CoreExports.WithVolume which reorders parameters.")]
    public static IResourceBuilder<T> WithVolume<T>(this IResourceBuilder<T> builder, string? name, string target, bool isReadOnly = false) where T : ContainerResource
    {
        return VolumeResourceBuilderExtensions.WithVolumeCore(builder, name, target, isReadOnly, env: null);
    }

    /// <summary>
    /// Adds an anonymous volume to a container resource.
    /// </summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="target">The target path where the volume is mounted in the container.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <remarks>
    /// <para>
    /// Volumes are used to persist file-based data generated by and used by the container. They are managed by the container runtime and can be shared among multiple containers.
    /// They are not shared with the host's file-system. To mount files from the host inside the container, call <see cref="WithBindMount{T}(IResourceBuilder{T}, string, string, bool)"/>.
    /// </para>
    /// <para>
    /// This overload will create an "anonymous volume" and will be given a random name by the container runtime. To share a volume between multiple containers, call
    /// <see cref="WithVolume{T}(IResourceBuilder{T}, string?, string, bool)"/> and specify the same value for <c>name</c>.
    /// </para>
    /// <para>
    /// The <paramref name="target"/> path specifies the path the volume will be mounted inside the container's file system.
    /// </para>
    /// <example>
    /// Adds an anonymous volume that will be mounted in the container's file system at the path <c>/usr/data</c>:
    /// <code language="csharp">
    /// var builder = DistributedApplication.CreateBuilder(args);
    ///
    /// builder.AddContainer("mycontainer", "myimage")
    ///        .WithVolume("/usr/data");
    ///
    /// builder.Build().Run();
    /// </code>
    /// </example>
    /// </remarks>
    [AspireExportIgnore(Reason = "Polyglot export is via CoreExports.WithVolume which accepts optional name parameter.")]
    public static IResourceBuilder<T> WithVolume<T>(this IResourceBuilder<T> builder, string target) where T : ContainerResource
    {
        return VolumeResourceBuilderExtensions.WithVolumeCore(builder, name: null, target, isReadOnly: false, env: null);
    }

    /// <summary>
    /// Adds a bind mount to a container resource.
    /// </summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="source">The source path of the mount. This is the path to the file or directory on the host, relative to the app host project directory.</param>
    /// <param name="target">The target path where the file or directory is mounted in the container.</param>
    /// <param name="isReadOnly">A flag that indicates if this is a read-only mount.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <remarks>
    /// <para>
    /// Bind mounts are used to mount files or directories from the host file-system into the container. If the host doesn't require access to the files, consider
    /// using volumes instead via <see cref="WithVolume{T}(IResourceBuilder{T}, string?, string, bool)"/>.
    /// </para>
    /// <para>
    /// The <paramref name="source"/> path specifies the path of the file or directory on the host that will be mounted in the container. If the path is not absolute,
    /// it will be evaluated relative to the app host project directory path.
    /// </para>
    /// <para>
    /// The <paramref name="target"/> path specifies the path the file or directory will be mounted inside the container's file system.
    /// </para>
    /// <para>
    /// Adding a bind mount that is identical to an existing one (same source, target and read-only setting) has no effect. Adding a bind mount
    /// to a target that already has a different mount throws an <see cref="InvalidOperationException"/>, because container runtimes reject
    /// duplicate mount targets.
    /// </para>
    /// <example>
    /// Adds a bind mount that will mount the <c>config</c> directory in the app host project directory, to the container's file system at the path <c>/database/config</c>,
    /// and mark it read-only so that the container cannot modify it:
    /// <code language="csharp">
    /// var builder = DistributedApplication.CreateBuilder(args);
    ///
    /// builder.AddContainer("mycontainer", "myimage")
    ///        .WithBindMount("./config", "/database/config", isReadOnly: true);
    ///
    /// builder.Build().Run();
    /// </code>
    /// </example>
    /// <example>
    /// Adds a bind mount that will mount the <c>init.sh</c> file from a directory outside the app host project directory, to the container's file system at the path <c>/usr/config/initialize.sh</c>,
    /// and mark it read-only so that the container cannot modify it:
    /// <code language="csharp">
    /// var builder = DistributedApplication.CreateBuilder(args);
    ///
    /// builder.AddContainer("mycontainer", "myimage")
    ///        .WithBindMount("../containerconfig/scripts/init.sh", "/usr/config/initialize.sh", isReadOnly: true);
    ///
    /// builder.Build().Run();
    /// </code>
    /// </example>
    /// </remarks>
    /// <ats-remarks />
    [AspireExport]
    public static IResourceBuilder<T> WithBindMount<T>(this IResourceBuilder<T> builder, string source, string target, bool isReadOnly = false) where T : ContainerResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);

        // If the source is a rooted path, use it directly without resolution
        var sourcePath = Path.IsPathRooted(source) ? source : Path.GetFullPath(source, builder.ApplicationBuilder.AppHostDirectory);

        // Container runtimes reject two mounts with the same target, so an identical bind mount is a
        // no-op (e.g. when re-applied by layered extension methods or event handlers that run on every
        // restart) and a conflicting one fails fast instead of failing later when the container starts.
        var normalizedTarget = NormalizeContainerMountTarget(target);
        var existing = builder.Resource.Annotations.OfType<ContainerMountAnnotation>()
            .FirstOrDefault(m => string.Equals(NormalizeContainerMountTarget(m.Target), normalizedTarget, StringComparison.Ordinal));
        if (existing is not null)
        {
            if (existing.Type == ContainerMountType.BindMount &&
                IsSameBindMountSource(existing.Source, sourcePath) &&
                existing.IsReadOnly == isReadOnly)
            {
                return builder;
            }

            var existingKind = existing.Type == ContainerMountType.BindMount ? "bind mount" : "volume";
            throw new InvalidOperationException(
                $"Resource '{builder.Resource.Name}' already has a {existingKind} '{existing.Source ?? "(anonymous)"}'{(existing.IsReadOnly ? " (read-only)" : "")} mounted at '{existing.Target}'. " +
                $"Cannot also bind mount '{sourcePath}'{(isReadOnly ? " (read-only)" : "")} to the same target.");
        }

        var annotation = new ContainerMountAnnotation(sourcePath, target, ContainerMountType.BindMount, isReadOnly);
        return builder.WithAnnotation(annotation);
    }

    /// <summary>
    /// Sets the Entrypoint for the container.
    /// </summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="entrypoint">The new entrypoint for the container.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    [AspireExport]
    public static IResourceBuilder<T> WithEntrypoint<T>(this IResourceBuilder<T> builder, string entrypoint) where T : ContainerResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(entrypoint);

        builder.Resource.Entrypoint = entrypoint;
        return builder;
    }

    /// <summary>
    /// Allows overriding the image tag on a container.
    /// </summary>
    /// <typeparam name="T">Type of container resource.</typeparam>
    /// <param name="builder">Builder for the container resource.</param>
    /// <param name="tag">Tag value.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    [AspireExport]
    public static IResourceBuilder<T> WithImageTag<T>(this IResourceBuilder<T> builder, string tag) where T : ContainerResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(tag);

        if (builder.Resource.Annotations.OfType<ContainerImageAnnotation>().LastOrDefault() is { } existingImageAnnotation)
        {
            existingImageAnnotation.Tag = tag;

            // If there's a DockerfileBuildAnnotation with an image tag, update it as well
            // so that the user's explicit tag preference is respected
            if (builder.Resource.Annotations.OfType<DockerfileBuildAnnotation>().SingleOrDefault() is { } buildAnnotation &&
                !string.IsNullOrEmpty(buildAnnotation.ImageTag))
            {
                buildAnnotation.ImageTag = tag;
            }

            return builder;
        }

        return ThrowResourceIsNotContainer(builder);
    }

    /// <summary>
    /// Allows overriding the image registry on a container.
    /// </summary>
    /// <typeparam name="T">Type of container resource.</typeparam>
    /// <param name="builder">Builder for the container resource.</param>
    /// <param name="registry">Registry value.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    [AspireExport]
    public static IResourceBuilder<T> WithImageRegistry<T>(this IResourceBuilder<T> builder, string? registry) where T : ContainerResource
    {
        ArgumentNullException.ThrowIfNull(builder);

        if (builder.Resource.Annotations.OfType<ContainerImageAnnotation>().LastOrDefault() is { } existingImageAnnotation)
        {
            existingImageAnnotation.Registry = registry;
            return builder;
        }

        return ThrowResourceIsNotContainer(builder);
    }

    /// <summary>
    /// Allows overriding the image on a container.
    /// </summary>
    /// <typeparam name="T">Type of container resource.</typeparam>
    /// <param name="builder">Builder for the container resource.</param>
    /// <param name="image">Image value.</param>
    /// <param name="tag">Tag value.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    [AspireExport]
    public static IResourceBuilder<T> WithImage<T>(this IResourceBuilder<T> builder, string image, string? tag = null) where T : ContainerResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(image);

        var parsedReference = ContainerReferenceParser.Parse(image);

        if (tag is { } && parsedReference.Tag is { })
        {
            throw new InvalidOperationException("Ambiguous tags - a tag was provided on both the 'tag' and 'image' parameters");
        }

        if (tag is { } && parsedReference.Digest is { })
        {
            throw new ArgumentOutOfRangeException(nameof(tag), "Tag conflicts with digest provided on the 'image' parameter");
        }

        // For continuity with 9.0 and earlier behaviour, keep the registry and image combined.
        var parsedRegistryAndImage = parsedReference.Registry is { }
            ? $"{parsedReference.Registry}/{parsedReference.Image}"
            : parsedReference.Image;

        if (builder.Resource.Annotations.OfType<ContainerImageAnnotation>().LastOrDefault() is { } imageAnnotation)
        {
            imageAnnotation.Image = parsedRegistryAndImage;
        }
        else
        {
            imageAnnotation = new ContainerImageAnnotation { Image = parsedRegistryAndImage };
            builder.Resource.Annotations.Add(imageAnnotation);
        }

        if (parsedReference.Digest is { })
        {
            const string prefix = "sha256:";
            if (!parsedReference.Digest.StartsWith(prefix, StringComparison.Ordinal))
            {
                throw new ArgumentOutOfRangeException(nameof(image), parsedReference.Digest, "invalid digest format");
            }

            var digest = parsedReference.Digest[prefix.Length..];
            imageAnnotation.SHA256 = digest;
        }
        else
        {
            imageAnnotation.Tag = parsedReference.Tag ?? tag ?? "latest";
        }

        // If there's a DockerfileBuildAnnotation with an image name/tag, clear them
        // so that the user's explicit image preference is respected
        if (builder.Resource.Annotations.OfType<DockerfileBuildAnnotation>().SingleOrDefault() is { } buildAnnotation)
        {
            buildAnnotation.ImageName = null;
            buildAnnotation.ImageTag = null;
        }

        return builder;
    }

    /// <summary>
    /// Allows setting the image to a specific sha256 on a container.
    /// </summary>
    /// <typeparam name="T">Type of container resource.</typeparam>
    /// <param name="builder">Builder for the container resource.</param>
    /// <param name="sha256">Registry value.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    [AspireExport]
    public static IResourceBuilder<T> WithImageSHA256<T>(this IResourceBuilder<T> builder, string sha256) where T : ContainerResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(sha256);

        if (builder.Resource.Annotations.OfType<ContainerImageAnnotation>().LastOrDefault() is { } existingImageAnnotation)
        {
            existingImageAnnotation.SHA256 = sha256;
            return builder;
        }

        return ThrowResourceIsNotContainer(builder);
    }

    /// <summary>
    /// Adds a callback to be executed with a list of arguments to add to the container runtime run command when a container resource is started.
    /// </summary>
    /// <remarks>
    /// This is intended to pass additional arguments to the underlying container runtime run command to enable advanced features such as exposing GPUs to the container. To pass runtime arguments to the actual container, use the <see cref="ResourceBuilderExtensions.WithArgs{T}(IResourceBuilder{T}, string[])"/> method.
    /// </remarks>
    /// <ats-remarks />
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="builder">Builder for the container resource.</param>
    /// <param name="args">The arguments to be passed to the container runtime run command when the container resource is started.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    [AspireExport]
    public static IResourceBuilder<T> WithContainerRuntimeArgs<T>(this IResourceBuilder<T> builder, params string[] args) where T : ContainerResource
    {
        ArgumentNullException.ThrowIfNull(builder);

        return builder.WithContainerRuntimeArgs(context => context.Args.AddRange(args));
    }

    /// <summary>
    /// Adds a callback to be executed with a list of arguments to add to the container runtime run command when a container resource is started.
    /// </summary>
    /// <remarks>
    /// This is intended to pass additional arguments to the underlying container runtime run command to enable advanced features such as exposing GPUs to the container. To pass runtime arguments to the actual container, use the <see cref="ResourceBuilderExtensions.WithArgs{T}(IResourceBuilder{T}, Action{CommandLineArgsCallbackContext})"/> method.
    /// </remarks>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="builder">Builder for the container resource.</param>
    /// <param name="callback">A callback that allows for deferred execution for computing arguments. This runs after resources have been allocation by the orchestrator and allows access to other resources to resolve computed data, e.g. connection strings, ports.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <remarks>This method is not available in polyglot app hosts. Use the string[] overload instead.</remarks>
    [AspireExportIgnore(Reason = "ContainerRuntimeArgsCallbackContext exposes IList<object> — not usable from polyglot hosts.")]
    public static IResourceBuilder<T> WithContainerRuntimeArgs<T>(this IResourceBuilder<T> builder, Action<ContainerRuntimeArgsCallbackContext> callback) where T : ContainerResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(callback);

        return builder.WithContainerRuntimeArgs(context =>
        {
            callback(context);
            return Task.CompletedTask;
        });
    }

    /// <summary>
    /// Adds a callback to be executed with a list of arguments to add to the container runtime run command when a container resource is started.
    /// </summary>
    /// <remarks>
    /// This is intended to pass additional arguments to the underlying container runtime run command to enable advanced features such as exposing GPUs to the container. To pass runtime arguments to the actual container, use the <see cref="ResourceBuilderExtensions.WithArgs{T}(IResourceBuilder{T}, Func{CommandLineArgsCallbackContext, Task})"/> method.
    /// </remarks>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="builder">Builder for the container resource.</param>
    /// <param name="callback">A callback that allows for deferred execution for computing arguments. This runs after resources have been allocation by the orchestrator and allows access to other resources to resolve computed data, e.g. connection strings, ports.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <remarks>This method is not available in polyglot app hosts. Use the string[] overload instead.</remarks>
    [AspireExportIgnore(Reason = "ContainerRuntimeArgsCallbackContext exposes IList<object> — not usable from polyglot hosts.")]
    public static IResourceBuilder<T> WithContainerRuntimeArgs<T>(this IResourceBuilder<T> builder, Func<ContainerRuntimeArgsCallbackContext, Task> callback) where T : ContainerResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(callback);

        var annotation = new ContainerRuntimeArgsCallbackAnnotation(callback);
        return builder.WithAnnotation(annotation);
    }

    /// <summary>
    /// Sets the lifetime behavior of the container resource.
    /// </summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="builder">Builder for the container resource.</param>
    /// <param name="lifetime">The lifetime behavior of the container resource. The default behavior is <see cref="ContainerLifetime.Session"/>.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <remarks>
    /// <para>
    /// Prefer <see cref="ResourceBuilderExtensions.WithPersistentLifetime{T}(IResourceBuilder{T})"/> or
    /// <see cref="ResourceBuilderExtensions.WithSessionLifetime{T}(IResourceBuilder{T})"/> for new code.
    /// </para>
    /// <example>
    /// Marking a container resource to have a <see cref="ContainerLifetime.Persistent"/> lifetime.
    /// <code language="csharp">
    /// var builder = DistributedApplication.CreateBuilder(args);
    ///
    /// builder.AddContainer("mycontainer", "myimage")
    ///        .WithPersistentLifetime();
    ///
    /// builder.Build().Run();
    /// </code>
    /// </example>
    /// </remarks>
    [AspireExport]
    public static IResourceBuilder<T> WithLifetime<T>(this IResourceBuilder<T> builder, ContainerLifetime lifetime) where T : ContainerResource
    {
        ArgumentNullException.ThrowIfNull(builder);

        return builder
            .WithAnnotation(new PersistenceAnnotation
            {
                Mode = lifetime switch
                {
                    ContainerLifetime.Session => PersistenceMode.Session,
                    ContainerLifetime.Persistent => PersistenceMode.Persistent,
                    _ => throw new ArgumentOutOfRangeException(nameof(lifetime), lifetime, null)
                }
            }, ResourceAnnotationMutationBehavior.Replace)
            .WithAnnotation(new ContainerLifetimeAnnotation { Lifetime = lifetime }, ResourceAnnotationMutationBehavior.Replace);
    }

    /// <summary>
    /// Sets the pull policy for the container resource.
    /// </summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="builder">Builder for the container resource.</param>
    /// <param name="pullPolicy">The pull policy behavior for the container resource.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    [AspireExport]
    public static IResourceBuilder<T> WithImagePullPolicy<T>(this IResourceBuilder<T> builder, ImagePullPolicy pullPolicy) where T : ContainerResource
    {
        ArgumentNullException.ThrowIfNull(builder);

        return builder.WithAnnotation(new ContainerImagePullPolicyAnnotation { ImagePullPolicy = pullPolicy }, ResourceAnnotationMutationBehavior.Replace);
    }
    private static IResourceBuilder<T> ThrowResourceIsNotContainer<T>(IResourceBuilder<T> builder) where T : ContainerResource
    {
        throw new InvalidOperationException($"The resource '{builder.Resource.Name}' does not have a container image specified. Use WithImage to specify the container image and tag.");
    }

    private static void SetDefaultDockerfileLocalImage(ContainerBuildOptionsCallbackContext context)
    {
        // Report the image the Dockerfile build tags by default (the DockerfileBuildAnnotation's name and tag,
        // otherwise the resource's container image), so ContainerImageReference and archive builds that keep
        // these defaults name the same archive. The callback reads the annotations when it runs, so later
        // WithImage/WithImageTag calls are reflected.
        //
        // Callbacks run in registration order, so a WithContainerBuildOptions callback registered before
        // WithDockerfile/PublishAsDockerFile runs first. Fill in only the values it left unset.
        var (imageName, imageTag) = context.GetLocalImageNameAndTag();
        context.LocalImageName = imageName;
        context.LocalImageTag = imageTag;
    }

    /// <summary>
    /// Changes the resource to be published as a container in the manifest.
    /// </summary>
    /// <param name="builder">Resource builder.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    [AspireExport]
    public static IResourceBuilder<T> PublishAsContainer<T>(this IResourceBuilder<T> builder) where T : ContainerResource
    {
        ArgumentNullException.ThrowIfNull(builder);

        return builder.WithManifestPublishingCallback(context => context.WriteContainerAsync(builder.Resource));
    }

    /// <summary>
    /// Causes Aspire to build the specified container image from a Dockerfile.
    /// </summary>
    /// <typeparam name="T">Type parameter specifying any type derived from <see cref="ContainerResource"/>/</typeparam>
    /// <param name="builder">The <see cref="IResourceBuilder{T}"/>.</param>
    /// <param name="contextPath">Path to be used as the context for the container image build.</param>
    /// <param name="dockerfilePath">Path to the Dockerfile relative to the <paramref name="contextPath"/>. Defaults to "Dockerfile" if not specified.</param>
    /// <param name="stage">The stage representing the image to be published in a multi-stage Dockerfile.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <remarks>
    /// <para>
    /// When this method is called an annotation is added to the <see cref="ContainerResource"/> that specifies the context path and
    /// Dockerfile path to be used when building the container image. These details are then used by the orchestrator to build the image
    /// before using that image to start the container.
    /// </para>
    /// <para>
    /// The <paramref name="contextPath"/> is relative to the AppHost directory unless it is a fully qualified path.
    /// The <paramref name="dockerfilePath"/> is relative to the <paramref name="contextPath"/> unless it is a fully qualified path.
    /// If the <paramref name="dockerfilePath"/> is not provided, it defaults to "Dockerfile" in the <paramref name="contextPath"/>.
    /// </para>
    /// <para>
    /// When generating the manifest for deployment tools, the <see cref="ContainerResourceBuilderExtensions.WithDockerfile{T}(IResourceBuilder{T}, string, string?, string?)"/>
    /// method results in an additional attribute being added to the `container.v0` resource type which contains the configuration
    /// necessary to allow the deployment tool to build the container image prior to deployment.
    /// </para>
    /// <example>
    /// Creates a container called <c>mycontainer</c> with an image called <c>myimage</c>.
    /// <code language="csharp">
    /// var builder = DistributedApplication.CreateBuilder(args);
    ///
    /// builder.AddContainer("mycontainer", "myimage")
    ///        .WithDockerfile("path/to/context");
    ///
    /// builder.Build().Run();
    /// </code>
    /// </example>
    /// </remarks>
    /// <ats-remarks />
    [AspireExport]
    public static IResourceBuilder<T> WithDockerfile<T>(this IResourceBuilder<T> builder, string contextPath, string? dockerfilePath = null, string? stage = null) where T : ContainerResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(contextPath);

        var fullyQualifiedContextPath = Path.GetFullPath(contextPath, builder.ApplicationBuilder.AppHostDirectory)
                                           .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        dockerfilePath ??= "Dockerfile";

        var fullyQualifiedDockerfilePath = Path.GetFullPath(dockerfilePath, fullyQualifiedContextPath);

        var imageName = ImageNameGenerator.GenerateImageName(builder);
        var imageTag = ImageNameGenerator.GenerateImageTag(builder);
        var annotation = new DockerfileBuildAnnotation(fullyQualifiedContextPath, fullyQualifiedDockerfilePath, stage);

        // Add default container build options annotation that reports the image the Dockerfile build tags
        var defaultContainerBuildOptions = new ContainerBuildOptionsCallbackAnnotation(context =>
        {
            SetDefaultDockerfileLocalImage(context);

            // Default to linux/amd64 for publish, where outputs must be portable across host
            // architectures. In run mode, leave the platform unset so docker/podman uses the host
            // architecture by default and avoids slow/buggy emulation. Users can override either
            // default via WithContainerBuildOptions(...).
            if (context.ExecutionContext.IsPublishMode)
            {
                context.TargetPlatform = ContainerTargetPlatform.LinuxAmd64;
            }
        });

        // If there's already a ContainerImageAnnotation, don't overwrite it.
        // Instead, store the generated image name and tag on the DockerfileBuildAnnotation.
        if (builder.Resource.Annotations.OfType<ContainerImageAnnotation>().LastOrDefault() is { })
        {
            annotation.ImageName = imageName;
            annotation.ImageTag = imageTag;
            return builder.WithAnnotation(annotation, ResourceAnnotationMutationBehavior.Replace)
                          .WithAnnotation(defaultContainerBuildOptions)
                          .EnsureBuildAndPushPipelineAnnotations();
        }

        return builder.WithAnnotation(annotation, ResourceAnnotationMutationBehavior.Replace)
                      .WithAnnotation(defaultContainerBuildOptions)
                      .WithImageRegistry(registry: null)
                      .WithImage(imageName)
                      .WithImageTag(imageTag)
                      .EnsureBuildAndPushPipelineAnnotations();
    }

    /// <summary>
    /// Builds the specified container image from a Dockerfile generated by a synchronous factory function.
    /// </summary>
    /// <typeparam name="T">Type parameter specifying any type derived from <see cref="ContainerResource"/>.</typeparam>
    /// <param name="builder">The <see cref="IResourceBuilder{T}"/>.</param>
    /// <param name="contextPath">Path to be used as the context for the container image build.</param>
    /// <param name="dockerfileFactory">A synchronous function that returns the Dockerfile content as a string.</param>
    /// <param name="stage">The stage representing the image to be published in a multi-stage Dockerfile.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <remarks>
    /// <para>
    /// When this method is called, an annotation is added to the <see cref="ContainerResource"/> that specifies the context path
    /// and a factory function that generates Dockerfile content. The factory is invoked at build time to produce the Dockerfile,
    /// which is then written to a temporary file and used by the orchestrator to build the container image.
    /// </para>
    /// <para>
    /// The <paramref name="contextPath"/> is relative to the AppHost directory unless it is fully qualified.
    /// </para>
    /// <para>
    /// The factory function is invoked once during the build process to generate the Dockerfile content.
    /// The output is trusted and not validated.
    /// </para>
    /// <example>
    /// Creates a container called <c>mycontainer</c> with a dynamically generated Dockerfile.
    /// <code language="csharp">
    /// var builder = DistributedApplication.CreateBuilder(args);
    ///
    /// builder.AddContainer("mycontainer", "myimage")
    ///        .WithDockerfileFactory("path/to/context", context =>
    ///        {
    ///            return "FROM alpine:latest\nRUN echo 'Hello World'";
    ///        });
    ///
    /// builder.Build().Run();
    /// </code>
    /// </example>
    /// </remarks>
    [AspireExportIgnore(Reason = "Polyglot AppHosts use the async callback overload.")]
    public static IResourceBuilder<T> WithDockerfileFactory<T>(this IResourceBuilder<T> builder, string contextPath, Func<DockerfileFactoryContext, string> dockerfileFactory, string? stage = null) where T : ContainerResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(dockerfileFactory);

        return builder.WithDockerfileFactory(contextPath, context => Task.FromResult(dockerfileFactory(context)), stage);
    }

    /// <summary>
    /// Builds the specified container image from a Dockerfile generated by an asynchronous factory function.
    /// </summary>
    /// <typeparam name="T">Type parameter specifying any type derived from <see cref="ContainerResource"/>.</typeparam>
    /// <param name="builder">The <see cref="IResourceBuilder{T}"/>.</param>
    /// <param name="contextPath">Path to be used as the context for the container image build.</param>
    /// <param name="dockerfileFactory">An asynchronous function that returns the Dockerfile content as a string.</param>
    /// <param name="stage">The stage representing the image to be published in a multi-stage Dockerfile.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <remarks>
    /// <para>
    /// When this method is called, an annotation is added to the <see cref="ContainerResource"/> that specifies the context path
    /// and a factory function that generates Dockerfile content. The factory is invoked at build time to produce the Dockerfile,
    /// which is then written to a temporary file and used by the orchestrator to build the container image.
    /// </para>
    /// <para>
    /// The <paramref name="contextPath"/> is relative to the AppHost directory unless it is fully qualified.
    /// </para>
    /// <para>
    /// The factory function is invoked once during the build process to generate the Dockerfile content.
    /// The output is trusted and not validated.
    /// </para>
    /// <example>
    /// Creates a container called <c>mycontainer</c> with a dynamically generated Dockerfile.
    /// <code language="csharp">
    /// var builder = DistributedApplication.CreateBuilder(args);
    ///
    /// builder.AddContainer("mycontainer", "myimage")
    ///        .WithDockerfileFactory("path/to/context", async context =>
    ///        {
    ///            var template = await File.ReadAllTextAsync("template.dockerfile", context.CancellationToken);
    ///            return template.Replace("{{VERSION}}", "1.0");
    ///        });
    ///
    /// builder.Build().Run();
    /// </code>
    /// </example>
    /// </remarks>
    /// <ats-returns>The resource builder.</ats-returns>
    [AspireExport]
    public static IResourceBuilder<T> WithDockerfileFactory<T>(this IResourceBuilder<T> builder, string contextPath, Func<DockerfileFactoryContext, Task<string>> dockerfileFactory, string? stage = null) where T : ContainerResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(contextPath);
        ArgumentNullException.ThrowIfNull(dockerfileFactory);

        var fullyQualifiedContextPath = Path.GetFullPath(contextPath, builder.ApplicationBuilder.AppHostDirectory)
                                           .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        // Create a unique temporary Dockerfile path for this resource using the directory service.
        // Passing a file name causes CreateTempFile to create the file in a new, empty subdirectory,
        // which avoids Docker/buildx scanning the entire temporary directory.
        var directoryService = builder.ApplicationBuilder.FileSystemService;
        var tempDockerfilePath = directoryService.TempDirectory.CreateTempFile("Dockerfile").Path;

        var imageName = ImageNameGenerator.GenerateImageName(builder);
        var imageTag = ImageNameGenerator.GenerateImageTag(builder);

        var annotation = new DockerfileBuildAnnotation(fullyQualifiedContextPath, tempDockerfilePath, stage)
        {
            DockerfileFactory = dockerfileFactory
        };

        // Add default container build options annotation that reports the image the Dockerfile build tags
        var defaultContainerBuildOptions = new ContainerBuildOptionsCallbackAnnotation(context =>
        {
            SetDefaultDockerfileLocalImage(context);

            // Publish/run split: see AddDockerfile.
            if (context.ExecutionContext.IsPublishMode)
            {
                context.TargetPlatform = ContainerTargetPlatform.LinuxAmd64;
            }
        });

        // If there's already a ContainerImageAnnotation, don't overwrite it.
        // Instead, store the generated image name and tag on the DockerfileBuildAnnotation.
        if (builder.Resource.Annotations.OfType<ContainerImageAnnotation>().LastOrDefault() is { })
        {
            annotation.ImageName = imageName;
            annotation.ImageTag = imageTag;
            return builder.WithAnnotation(annotation, ResourceAnnotationMutationBehavior.Replace)
                          .WithAnnotation(defaultContainerBuildOptions, ResourceAnnotationMutationBehavior.Append)
                          .EnsureBuildAndPushPipelineAnnotations();
        }

        return builder.WithAnnotation(annotation, ResourceAnnotationMutationBehavior.Replace)
                      .WithAnnotation(defaultContainerBuildOptions, ResourceAnnotationMutationBehavior.Append)
                      .WithImageRegistry(registry: null)
                      .WithImage(imageName)
                      .WithImageTag(imageTag)
                      .EnsureBuildAndPushPipelineAnnotations();
    }

    /// <summary>
    /// Adds a Dockerfile to the application model that can be treated like a container resource.
    /// </summary>
    /// <param name="builder">The <see cref="IDistributedApplicationBuilder"/>.</param>
    /// <param name="name">The name of the resource.</param>
    /// <param name="contextPath">Path to be used as the context for the container image build.</param>
    /// <param name="dockerfilePath">Path to the Dockerfile relative to the <paramref name="contextPath"/>. Defaults to "Dockerfile" if not specified.</param>
    /// <param name="stage">The stage representing the image to be published in a multi-stage Dockerfile.</param>
    /// <returns>A <see cref="IResourceBuilder{ContainerResource}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <remarks>
    /// <para>
    /// The <paramref name="contextPath"/> is relative to the AppHost directory unless it is a fully qualified path.
    /// The <paramref name="dockerfilePath"/> is relative to the <paramref name="contextPath"/> unless it is a fully qualified path.
    /// If the <paramref name="dockerfilePath"/> is not provided, it defaults to "Dockerfile" in the <paramref name="contextPath"/>.
    /// </para>
    /// <para>
    /// When generating the manifest for deployment tools, the <see cref="AddDockerfile(IDistributedApplicationBuilder, string, string, string?, string?)"/>
    /// method results in an additional attribute being added to the `container.v1` resource type which contains the configuration
    /// necessary to allow the deployment tool to build the container image prior to deployment.
    /// </para>
    /// <example>
    /// Creates a container called <c>mycontainer</c> based on a Dockerfile in the context path <c>path/to/context</c>.
    /// <code language="csharp">
    /// var builder = DistributedApplication.CreateBuilder(args);
    ///
    /// builder.AddDockerfile("mycontainer", "path/to/context");
    ///
    /// builder.Build().Run();
    /// </code>
    /// </example>
    /// </remarks>
    /// <ats-remarks />
    [AspireExport]
    public static IResourceBuilder<ContainerResource> AddDockerfile(this IDistributedApplicationBuilder builder, [ResourceName] string name, string contextPath, string? dockerfilePath = null, string? stage = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(contextPath);

        return builder.AddContainer(name, "placeholder") // Image name will be replaced by WithDockerfile.
                      .WithDockerfile(contextPath, dockerfilePath, stage);
    }

    /// <summary>
    /// Adds a Dockerfile to the application model that can be treated like a container resource, with the Dockerfile content generated by a synchronous factory function.
    /// </summary>
    /// <param name="builder">The <see cref="IDistributedApplicationBuilder"/>.</param>
    /// <param name="name">The name of the resource.</param>
    /// <param name="contextPath">Path to be used as the context for the container image build.</param>
    /// <param name="dockerfileFactory">A synchronous function that returns the Dockerfile content as a string.</param>
    /// <param name="stage">The stage representing the image to be published in a multi-stage Dockerfile.</param>
    /// <returns>A <see cref="IResourceBuilder{ContainerResource}"/>.</returns>
    /// <remarks>
    /// <para>
    /// The <paramref name="contextPath"/> is relative to the AppHost directory unless it is fully qualified.
    /// </para>
    /// <para>
    /// The factory function is invoked once during the build process to generate the Dockerfile content.
    /// The output is trusted and not validated.
    /// </para>
    /// </remarks>
    [AspireExportIgnore(Reason = "Polyglot AppHosts use the async callback overload.")]
    public static IResourceBuilder<ContainerResource> AddDockerfileFactory(this IDistributedApplicationBuilder builder, [ResourceName] string name, string contextPath, Func<DockerfileFactoryContext, string> dockerfileFactory, string? stage = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(contextPath);
        ArgumentNullException.ThrowIfNull(dockerfileFactory);

        return builder.AddContainer(name, "placeholder") // Image name will be replaced by WithDockerfileFactory.
                      .WithDockerfileFactory(contextPath, dockerfileFactory, stage);
    }

    /// <summary>
    /// Adds a Dockerfile to the application model that can be treated like a container resource, with the Dockerfile content generated by an asynchronous factory function.
    /// </summary>
    /// <param name="builder">The <see cref="IDistributedApplicationBuilder"/>.</param>
    /// <param name="name">The name of the resource.</param>
    /// <param name="contextPath">Path to be used as the context for the container image build.</param>
    /// <param name="dockerfileFactory">An asynchronous function that returns the Dockerfile content as a string.</param>
    /// <param name="stage">The stage representing the image to be published in a multi-stage Dockerfile.</param>
    /// <returns>A <see cref="IResourceBuilder{ContainerResource}"/>.</returns>
    /// <remarks>
    /// <para>
    /// The <paramref name="contextPath"/> is relative to the AppHost directory unless it is fully qualified.
    /// </para>
    /// <para>
    /// The factory function is invoked once during the build process to generate the Dockerfile content.
    /// The output is trusted and not validated.
    /// </para>
    /// </remarks>
    /// <ats-returns>The resource builder.</ats-returns>
    [AspireExport]
    public static IResourceBuilder<ContainerResource> AddDockerfileFactory(this IDistributedApplicationBuilder builder, [ResourceName] string name, string contextPath, Func<DockerfileFactoryContext, Task<string>> dockerfileFactory, string? stage = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(contextPath);
        ArgumentNullException.ThrowIfNull(dockerfileFactory);

        return builder.AddContainer(name, "placeholder") // Image name will be replaced by WithDockerfileFactory.
                      .WithDockerfileFactory(contextPath, dockerfileFactory, stage);
    }

    /// <summary>
    /// Adds a Dockerfile to the application model that can be treated like a container resource, with the Dockerfile generated programmatically using the <see cref="ApplicationModel.Docker.DockerfileBuilder"/> API.
    /// </summary>
    /// <ats-summary>Adds a container resource built from a programmatically generated Dockerfile</ats-summary>
    /// <param name="builder">The <see cref="IDistributedApplicationBuilder"/>.</param>
    /// <param name="name">The name of the resource.</param>
    /// <param name="contextPath">Path to be used as the context for the container image build.</param>
    /// <param name="callback">A callback that uses the <see cref="ApplicationModel.Docker.DockerfileBuilder"/> API to construct the Dockerfile.</param>
    /// <param name="stage">The stage representing the image to be published in a multi-stage Dockerfile.</param>
    /// <returns>A <see cref="IResourceBuilder{ContainerResource}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <remarks>
    /// <para>
    /// This method provides a programmatic way to build Dockerfiles using the <see cref="ApplicationModel.Docker.DockerfileBuilder"/> API
    /// instead of string manipulation.
    /// </para>
    /// <para>
    /// The <paramref name="contextPath"/> is relative to the AppHost directory unless it is fully qualified.
    /// </para>
    /// <example>
    /// Creates a container with a programmatically built Dockerfile:
    /// <code language="csharp">
    /// var builder = DistributedApplication.CreateBuilder(args);
    ///
    /// builder.AddDockerfileBuilder("mycontainer", "path/to/context", context =>
    /// {
    ///     context.Builder.From("alpine:latest")
    ///         .WorkDir("/app")
    ///         .Copy(".", ".")
    ///         .Cmd(["./myapp"]);
    ///     return Task.CompletedTask;
    /// });
    ///
    /// builder.Build().Run();
    /// </code>
    /// </example>
    /// </remarks>
    /// <ats-remarks>
    /// <para>
    /// Use the callback's Dockerfile builder to define the image's stages and instructions.
    /// </para>
    /// <para>
    /// The build context path is relative to the AppHost directory unless it is fully qualified.
    /// </para>
    /// </ats-remarks>
    [AspireExport]
    public static IResourceBuilder<ContainerResource> AddDockerfileBuilder(this IDistributedApplicationBuilder builder, [ResourceName] string name, string contextPath, Func<DockerfileBuilderCallbackContext, Task> callback, string? stage = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(contextPath);
        ArgumentNullException.ThrowIfNull(callback);

        return builder.AddContainer(name, "placeholder") // Image name will be replaced by WithDockerfileBuilder.
                      .WithDockerfileBuilder(contextPath, callback, stage);
    }

    /// <summary>
    /// Adds a Dockerfile to the application model that can be treated like a container resource, with the Dockerfile generated programmatically using the <see cref="ApplicationModel.Docker.DockerfileBuilder"/> API.
    /// </summary>
    /// <param name="builder">The <see cref="IDistributedApplicationBuilder"/>.</param>
    /// <param name="name">The name of the resource.</param>
    /// <param name="contextPath">Path to be used as the context for the container image build.</param>
    /// <param name="callback">A synchronous callback that uses the <see cref="ApplicationModel.Docker.DockerfileBuilder"/> API to construct the Dockerfile.</param>
    /// <param name="stage">The stage representing the image to be published in a multi-stage Dockerfile.</param>
    /// <returns>A <see cref="IResourceBuilder{ContainerResource}"/>.</returns>
    /// <remarks>
    /// <para>
    /// This method provides a programmatic way to build Dockerfiles using the <see cref="ApplicationModel.Docker.DockerfileBuilder"/> API
    /// instead of string manipulation.
    /// </para>
    /// <para>
    /// The <paramref name="contextPath"/> is relative to the AppHost directory unless it is fully qualified.
    /// </para>
    /// <example>
    /// Creates a container with a programmatically built Dockerfile:
    /// <code language="csharp">
    /// var builder = DistributedApplication.CreateBuilder(args);
    ///
    /// builder.AddDockerfileBuilder("mycontainer", "path/to/context", context =>
    /// {
    ///     context.Builder.From("node:18")
    ///         .WorkDir("/app")
    ///         .Copy("package*.json", "./")
    ///         .Run("npm ci");
    /// });
    ///
    /// builder.Build().Run();
    /// </code>
    /// </example>
    /// </remarks>
    /// <remarks>This synchronous overload is not available in polyglot app hosts. Use the overload that accepts a <see cref="Func{T, TResult}"/>.</remarks>
    [AspireExportIgnore(Reason = "This synchronous overload is excluded from the polyglot surface; only the async callback overload is exported.")]
    public static IResourceBuilder<ContainerResource> AddDockerfileBuilder(this IDistributedApplicationBuilder builder, [ResourceName] string name, string contextPath, Action<DockerfileBuilderCallbackContext> callback, string? stage = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(contextPath);
        ArgumentNullException.ThrowIfNull(callback);

        return builder.AddContainer(name, "placeholder") // Image name will be replaced by WithDockerfileBuilder.
                      .WithDockerfileBuilder(contextPath, callback, stage);
    }

    /// <summary>
    /// Overrides the default container name for this resource. By default Aspire generates a unique container name based on the
    /// resource name and a random postfix (or a postfix based on a hash of the AppHost project path for persistent container resources).
    /// This method allows you to override that behavior with a custom name, but could lead to naming conflicts if the specified name is not unique.
    /// </summary>
    /// <remarks>
    /// Combining this with <see cref="ContainerLifetime.Persistent"/> will allow Aspire to re-use an existing container that was not
    /// created by an Aspire AppHost.
    /// </remarks>
    /// <typeparam name="T">The type of container resource.</typeparam>
    /// <param name="builder">The resource builder for the container resource.</param>
    /// <param name="name">The desired container name. Must be a valid container name or your runtime will report an error.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    [AspireExport]
    public static IResourceBuilder<T> WithContainerName<T>(this IResourceBuilder<T> builder, string name) where T : ContainerResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(name);

        return builder.WithAnnotation(new ContainerNameAnnotation { Name = name }, ResourceAnnotationMutationBehavior.Replace);
    }

    /// <summary>
    /// Adds a label (a key/value pair of metadata) to the container, or replaces the value of a label set earlier.
    /// </summary>
    /// <typeparam name="T">The type of container resource.</typeparam>
    /// <param name="builder">The resource builder for the container resource.</param>
    /// <param name="key">The name of the label. Reverse DNS notation, such as <c>com.example.team</c>, is recommended.</param>
    /// <param name="value">The value of the label. Must not be empty.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="key"/> or <paramref name="value"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="key"/> is empty or whitespace, or <paramref name="value"/> is empty.</exception>
    /// <remarks>
    /// <para>
    /// Labels are visible to the container runtime and its tools (for example <c>docker inspect</c>, Docker Desktop or Podman Desktop),
    /// which use them to identify, filter and group containers. They are applied to the container when the AppHost runs it, and
    /// written to the service's <c>labels</c> when the container is published to Docker Compose.
    /// </para>
    /// <para>
    /// Labels are applied in the order they were set, so setting the same <paramref name="key"/> again (with this method,
    /// <see cref="WithContainerLabels{T}(IResourceBuilder{T}, IDictionary{string, string})"/> or a callback) replaces the earlier value:
    /// the last one wins. A label suppressed with <see cref="SuppressContainerLabel{T}(IResourceBuilder{T}, string)"/> is never applied.
    /// </para>
    /// <para>
    /// The value must not be empty, although <c>docker run --label key=</c> accepts one: the orchestrator that runs containers for the
    /// AppHost rejects a label with an empty value. To keep a label off a container, use <see cref="SuppressContainerLabel{T}(IResourceBuilder{T}, string)"/>.
    /// </para>
    /// <para>
    /// When the AppHost runs a container, the orchestrator adds labels of its own, named with the <c>com.microsoft.developer.usvc-dev.</c>
    /// prefix, to manage it. They take precedence over a label with the same name set here, so don't use that prefix.
    /// </para>
    /// <para>
    /// Labels are not part of the configuration that decides whether a container with a <see cref="ContainerLifetime.Persistent"/>
    /// lifetime is reused. Adding, changing or suppressing a label doesn't recreate an existing persistent container, which keeps the
    /// labels it was created with; the new labels are applied the next time it is created, for example after a change to its image,
    /// environment, ports or volumes, or after it is removed.
    /// </para>
    /// <example>
    /// Add labels to identify the app and team that own a container:
    /// <code language="csharp">
    /// var builder = DistributedApplication.CreateBuilder(args);
    ///
    /// builder.AddContainer("cache", "redis")
    ///        .WithContainerLabel("com.example.app", "my-app")
    ///        .WithContainerLabel("com.example.team", "payments");
    ///
    /// builder.Build().Run();
    /// </code>
    /// </example>
    /// </remarks>
    [AspireExport]
    public static IResourceBuilder<T> WithContainerLabel<T>(this IResourceBuilder<T> builder, string key, string value) where T : ContainerResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentException.ThrowIfNullOrEmpty(value);

        return builder.WithAnnotation(new ContainerLabelCallbackAnnotation(key, value), ResourceAnnotationMutationBehavior.Append);
    }

    /// <summary>
    /// Adds a container label whose value is an interpolated string that can reference endpoints, parameters and other resources.
    /// </summary>
    /// <typeparam name="T">The type of container resource.</typeparam>
    /// <param name="builder">The resource builder for the container resource.</param>
    /// <param name="key">The name of the label.</param>
    /// <param name="value">The interpolated string to resolve when the container is created or published.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <remarks>
    /// <example>
    /// Label a container with the URL of another container's endpoint:
    /// <code language="csharp">
    /// var builder = DistributedApplication.CreateBuilder(args);
    ///
    /// var web = builder.AddContainer("web", "nginx")
    ///                  .WithHttpEndpoint(targetPort: 80);
    ///
    /// builder.AddContainer("cache", "redis")
    ///        .WithContainerLabel("com.example.health", $"{web.GetEndpoint("http")}/health");
    ///
    /// builder.Build().Run();
    /// </code>
    /// </example>
    /// </remarks>
    [AspireExportIgnore(Reason = "ExpressionInterpolatedStringHandler is a C# compiler-specific type — not ATS-compatible.")]
    public static IResourceBuilder<T> WithContainerLabel<T>(this IResourceBuilder<T> builder, string key, in ReferenceExpression.ExpressionInterpolatedStringHandler value) where T : ContainerResource
    {
        // Without this overload, $"{endpoint}" binds to the string overload and writes the endpoint's type name.
        return builder.WithContainerLabel(key, value.GetExpression());
    }

    /// <summary>
    /// Adds a container label whose value is a reference expression.
    /// </summary>
    /// <typeparam name="T">The type of container resource.</typeparam>
    /// <param name="builder">The resource builder for the container resource.</param>
    /// <param name="key">The name of the label.</param>
    /// <param name="value">The expression to resolve when the container is created or published.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    [AspireExportIgnore(Reason = "The ATS withContainerLabel export only accepts literal strings.")]
    public static IResourceBuilder<T> WithContainerLabel<T>(this IResourceBuilder<T> builder, string key, ReferenceExpression value) where T : ContainerResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(value);

        return builder.WithReferenceRelationship(value).WithContainerLabel(context => context.Labels[key] = value);
    }

    /// <summary>
    /// Adds a container label whose value is the URL of a referenced endpoint.
    /// </summary>
    /// <typeparam name="T">The type of container resource.</typeparam>
    /// <param name="builder">The resource builder for the container resource.</param>
    /// <param name="key">The name of the label.</param>
    /// <param name="value">The endpoint whose URL is used as the value of the label.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    [AspireExportIgnore(Reason = "The ATS withContainerLabel export only accepts literal strings.")]
    public static IResourceBuilder<T> WithContainerLabel<T>(this IResourceBuilder<T> builder, string key, EndpointReference value) where T : ContainerResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(value);

        return builder.WithReferenceRelationship(value.Resource).WithContainerLabel(context => context.Labels[key] = value);
    }

    /// <summary>
    /// Adds labels (key/value pairs of metadata) to the container, replacing the values of labels set earlier with the same names.
    /// </summary>
    /// <typeparam name="T">The type of container resource.</typeparam>
    /// <param name="builder">The resource builder for the container resource.</param>
    /// <param name="labels">The labels to add, keyed by label name. The entries are copied when this method is called.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="labels"/> is <see langword="null"/> or contains a <see langword="null"/> value.</exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="labels"/> contains a key that is empty or whitespace, or an empty value.</exception>
    /// <remarks>
    /// This is the same as calling <see cref="WithContainerLabel{T}(IResourceBuilder{T}, string, string)"/> for each entry; its remarks apply.
    /// <example>
    /// Add several labels to a container:
    /// <code language="csharp">
    /// var builder = DistributedApplication.CreateBuilder(args);
    ///
    /// builder.AddContainer("cache", "redis")
    ///        .WithContainerLabels(new Dictionary&lt;string, string&gt;
    ///        {
    ///            ["com.example.service"] = "cache",
    ///            ["com.example.environment"] = "staging",
    ///            ["com.example.owner"] = "team-xyz"
    ///        });
    ///
    /// builder.Build().Run();
    /// </code>
    /// </example>
    /// </remarks>
    [AspireExport]
    public static IResourceBuilder<T> WithContainerLabels<T>(this IResourceBuilder<T> builder, IDictionary<string, string> labels) where T : ContainerResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(labels);

        // Validate every entry before adding any, so an invalid entry doesn't leave the resource with only some of the labels.
        foreach (var (key, value) in labels)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(key, nameof(labels));
            ArgumentException.ThrowIfNullOrEmpty(value, nameof(labels));
        }

        foreach (var (key, value) in labels)
        {
            builder.WithAnnotation(new ContainerLabelCallbackAnnotation(key, value), ResourceAnnotationMutationBehavior.Append);
        }

        return builder;
    }

    /// <summary>
    /// Adds a callback that sets labels (key/value pairs of metadata) on the container when it is created or published.
    /// </summary>
    /// <typeparam name="T">The type of container resource.</typeparam>
    /// <param name="builder">The resource builder for the container resource.</param>
    /// <param name="callback">A callback that adds to or changes <see cref="ContainerLabelCallbackContext.Labels"/>. It runs when the container
    /// is created or published, after the application model is fully resolved, so it can compute labels from other resources.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="callback"/> is <see langword="null"/>.</exception>
    /// <remarks>
    /// <para>
    /// Callbacks and <see cref="WithContainerLabel{T}(IResourceBuilder{T}, string, string)"/> calls are applied in the order they were added, so a
    /// later one replaces a label set by an earlier one. The remarks on <see cref="WithContainerLabel{T}(IResourceBuilder{T}, string, string)"/> apply.
    /// After suppression, a label with an invalid name or a null or empty value fails container creation or publishing.
    /// </para>
    /// <example>
    /// Label a container with a value known only when the AppHost runs:
    /// <code language="csharp">
    /// var builder = DistributedApplication.CreateBuilder(args);
    ///
    /// builder.AddContainer("cache", "redis")
    ///        .WithContainerLabel(context =>
    ///        {
    ///            context.Labels["com.example.mode"] = context.ExecutionContext.IsPublishMode ? "publish" : "run";
    ///        });
    ///
    /// builder.Build().Run();
    /// </code>
    /// </example>
    /// </remarks>
    [AspireExportIgnore(Reason = "ContainerLabelCallbackContext is not exported to ATS; polyglot AppHosts use withContainerLabel or withContainerLabels.")]
    public static IResourceBuilder<T> WithContainerLabel<T>(this IResourceBuilder<T> builder, Action<ContainerLabelCallbackContext> callback) where T : ContainerResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(callback);

        return builder.WithAnnotation(new ContainerLabelCallbackAnnotation(callback), ResourceAnnotationMutationBehavior.Append);
    }

    /// <summary>
    /// Adds an asynchronous callback that sets labels (key/value pairs of metadata) on the container when it is created or published.
    /// </summary>
    /// <typeparam name="T">The type of container resource.</typeparam>
    /// <param name="builder">The resource builder for the container resource.</param>
    /// <param name="callback">A callback that adds to or changes <see cref="ContainerLabelCallbackContext.Labels"/>. It runs when the container
    /// is created or published, after the application model is fully resolved, so it can compute labels from other resources.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="callback"/> is <see langword="null"/>.</exception>
    /// <remarks>
    /// <para>
    /// Callbacks and <see cref="WithContainerLabel{T}(IResourceBuilder{T}, string, string)"/> calls are applied in the order they were added, so a
    /// later one replaces a label set by an earlier one. The remarks on <see cref="WithContainerLabel{T}(IResourceBuilder{T}, string, string)"/> apply.
    /// After suppression, a label with an invalid name or a null or empty value fails container creation or publishing.
    /// </para>
    /// <example>
    /// Label a container with a value computed asynchronously:
    /// <code language="csharp">
    /// var builder = DistributedApplication.CreateBuilder(args);
    ///
    /// builder.AddContainer("cache", "redis")
    ///        .WithContainerLabel(async context =>
    ///        {
    ///            context.Labels["com.example.config-hash"] = await ComputeConfigHashAsync(context.CancellationToken);
    ///        });
    ///
    /// builder.Build().Run();
    /// </code>
    /// </example>
    /// </remarks>
    [AspireExportIgnore(Reason = "ContainerLabelCallbackContext is not exported to ATS; polyglot AppHosts use withContainerLabel or withContainerLabels.")]
    public static IResourceBuilder<T> WithContainerLabel<T>(this IResourceBuilder<T> builder, Func<ContainerLabelCallbackContext, Task> callback) where T : ContainerResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(callback);

        return builder.WithAnnotation(new ContainerLabelCallbackAnnotation(callback), ResourceAnnotationMutationBehavior.Append);
    }

    /// <summary>
    /// Suppresses a container label, so that it is never applied to the container, whether it is set before or after this call.
    /// </summary>
    /// <typeparam name="T">The type of container resource.</typeparam>
    /// <param name="builder">The resource builder for the container resource.</param>
    /// <param name="key">The name of the label to suppress.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="key"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="key"/> is empty or whitespace.</exception>
    /// <remarks>
    /// <para>
    /// Suppression doesn't depend on call order: it is applied after every <see cref="WithContainerLabel{T}(IResourceBuilder{T}, string, string)"/>
    /// call and label callback has run, so a suppressed label stays off the container even when it is set later, by this AppHost or
    /// by an integration. It applies both when the AppHost runs the container and when the container is published to Docker Compose.
    /// Suppressing a label that is never set has no effect.
    /// </para>
    /// <para>
    /// Only labels set through the application model can be suppressed. Labels that the orchestrator adds to manage the container
    /// (named with the <c>com.microsoft.developer.usvc-dev.</c> prefix), and labels defined by the container's image, are not affected.
    /// </para>
    /// <example>
    /// Keep a label that a shared extension method adds off one container:
    /// <code language="csharp">
    /// var builder = DistributedApplication.CreateBuilder(args);
    ///
    /// builder.AddContainer("cache", "redis")
    ///        .SuppressContainerLabel("com.example.team")
    ///        .WithContainerLabel("com.example.team", "payments"); // Not applied: the label is suppressed.
    ///
    /// builder.Build().Run();
    /// </code>
    /// </example>
    /// </remarks>
    [AspireExport]
    public static IResourceBuilder<T> SuppressContainerLabel<T>(this IResourceBuilder<T> builder, string key) where T : ContainerResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        return builder.WithAnnotation(new ContainerLabelSuppressionAnnotation(key), ResourceAnnotationMutationBehavior.Append);
    }

    /// <summary>
    /// Adds a build argument when the container is build from a Dockerfile.
    /// </summary>
    /// <typeparam name="T">The type of container resource.</typeparam>
    /// <param name="builder">The resource builder for the container resource.</param>
    /// <param name="name">The name of the build argument.</param>
    /// <param name="value">The value of the build argument.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <exception cref="InvalidOperationException">
    /// Thrown when <see cref="ContainerResourceBuilderExtensions.WithBuildArg{T}(IResourceBuilder{T}, string, object)"/> is
    /// called before <see cref="ContainerResourceBuilderExtensions.WithDockerfile{T}(IResourceBuilder{T}, string, string?, string?)"/>.
    /// </exception>
    /// <remarks>
    /// <para>
    /// The <see cref="ContainerResourceBuilderExtensions.WithBuildArg{T}(IResourceBuilder{T}, string, object)"/> extension method
    /// adds an additional build argument the container resource to be used when the image is built. This method must be called after
    /// <see cref="ContainerResourceBuilderExtensions.WithDockerfile{T}(IResourceBuilder{T}, string, string?, string?)"/>.
    /// </para>
    /// <example>
    /// Adding a static build argument.
    /// <code language="csharp">
    /// var builder = DistributedApplication.CreateBuilder(args);
    ///
    /// builder.AddContainer("mycontainer", "myimage")
    ///        .WithDockerfile("../mycontainer")
    ///        .WithBuildArg("CUSTOM_BRANDING", "/app/static/branding/custom");
    ///
    /// builder.Build().Run();
    /// </code>
    /// </example>
    /// </remarks>
    /// <remarks>This method is not available in polyglot app hosts. Use the ATS dispatcher overload instead.</remarks>
    [AspireExportIgnore(Reason = "Uses object parameter which is not ATS-compatible.")]
    public static IResourceBuilder<T> WithBuildArg<T>(this IResourceBuilder<T> builder, string name, object? value) where T : ContainerResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(name);

        var annotation = builder.Resource.Annotations.OfType<DockerfileBuildAnnotation>().SingleOrDefault();

        if (annotation is null)
        {
            throw new InvalidOperationException($"The resource '{builder.Resource.Name}' does not have a Dockerfile build annotation. Call WithDockerfile before calling WithBuildArg.");
        }

        annotation.BuildArguments[name] = value;

        return builder;
    }

    /// <summary>
    /// Adds a build argument when the container is built from a Dockerfile.
    /// </summary>
    /// <typeparam name="T">The type of container resource.</typeparam>
    /// <param name="builder">The resource builder for the container resource.</param>
    /// <param name="name">The name of the build argument.</param>
    /// <param name="value">The resource builder for a parameter resource.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <exception cref="InvalidOperationException">
    /// Thrown when <see cref="ContainerResourceBuilderExtensions.WithBuildArg{T}(IResourceBuilder{T}, string, IResourceBuilder{ParameterResource})"/> is
    /// called before <see cref="ContainerResourceBuilderExtensions.WithDockerfile{T}(IResourceBuilder{T}, string, string?, string?)"/>.
    /// </exception>
    /// <remarks>
    /// <para>
    /// The <see cref="ContainerResourceBuilderExtensions.WithBuildArg{T}(IResourceBuilder{T}, string, IResourceBuilder{ParameterResource})"/> extension method
    /// adds an additional build argument the container resource to be used when the image is built. This method must be called after
    /// <see cref="ContainerResourceBuilderExtensions.WithDockerfile{T}(IResourceBuilder{T}, string, string?, string?)"/>.
    /// </para>
    /// <example>
    /// Adding a build argument based on a parameter..
    /// <code language="csharp">
    /// var builder = DistributedApplication.CreateBuilder(args);
    ///
    /// var branding = builder.AddParameter("branding");
    ///
    /// builder.AddContainer("mycontainer", "myimage")
    ///        .WithDockerfile("../mycontainer")
    ///        .WithBuildArg("CUSTOM_BRANDING", branding);
    ///
    /// builder.Build().Run();
    /// </code>
    /// </example>
    /// </remarks>
    [AspireExportIgnore(Reason = "Polyglot AppHosts use the union-based withBuildArg dispatcher export.")]
    public static IResourceBuilder<T> WithBuildArg<T>(this IResourceBuilder<T> builder, string name, IResourceBuilder<ParameterResource> value) where T : ContainerResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(value);

        if (value.Resource.Secret)
        {
            throw new InvalidOperationException($"Cannot add secret parameter '{value.Resource.Name}' as build argument '{name}' while configuring resource '{builder.Resource.Name}'. Use WithBuildSecret instead.");
        }

        return builder.WithBuildArg(name, value.Resource);
    }

    /// <summary>
    /// Adds a build argument when the container is built from a Dockerfile.
    /// </summary>
    /// <typeparam name="T">The type of container resource.</typeparam>
    /// <param name="builder">The resource builder for the container resource.</param>
    /// <param name="name">The name of the build argument.</param>
    /// <param name="value">The build argument value, either a string or a parameter resource.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    [AspireExport("withBuildArg")]
    internal static IResourceBuilder<T> WithBuildArgExport<T>(
        this IResourceBuilder<T> builder,
        string name,
        [AspireUnion(typeof(string), typeof(IResourceBuilder<ParameterResource>))] object value) where T : ContainerResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(value);

        return value switch
        {
            string stringValue => builder.WithBuildArg(name, (object?)stringValue),
            IResourceBuilder<ParameterResource> parameter => builder.WithBuildArg(name, parameter),
            _ => throw new ArgumentException(
                $"Unsupported build argument type '{value.GetType().Name}'. Expected string or IResourceBuilder<ParameterResource>.",
                nameof(value))
        };
    }

    /// <summary>
    /// Adds a secret build argument when the container is built from a Dockerfile.
    /// </summary>
    /// <typeparam name="T">The type of container resource.</typeparam>
    /// <param name="builder">The resource builder for the container resource.</param>
    /// <param name="name">The name of the secret build argument.</param>
    /// <param name="value">The resource builder for a parameter resource.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <exception cref="InvalidOperationException">
    /// Thrown when <see cref="ContainerResourceBuilderExtensions.WithBuildSecret{T}(IResourceBuilder{T}, string, IResourceBuilder{ParameterResource})"/> is
    /// called before <see cref="ContainerResourceBuilderExtensions.WithDockerfile{T}(IResourceBuilder{T}, string, string?, string?)"/>.
    /// </exception>
    /// <remarks>
    /// <para>
    /// The <see cref="ContainerResourceBuilderExtensions.WithBuildSecret{T}(IResourceBuilder{T}, string, IResourceBuilder{ParameterResource})"/> extension method
    /// results in a <c>--secret</c> argument being appended to the <c>docker build</c> or <c>podman build</c> command. This overload results in an environment
    /// variable-based secret being passed to the build process. The value of the environment variable is the value of the secret referenced by the <see cref="ParameterResource"/>.
    /// </para>
    /// <example>
    /// Adding a build secret based on a parameter.
    /// <code language="csharp">
    /// var builder = DistributedApplication.CreateBuilder(args);
    ///
    /// var accessToken = builder.AddParameter("accessToken", secret: true);
    ///
    /// builder.AddContainer("mycontainer", "myimage")
    ///        .WithDockerfile("../mycontainer")
    ///        .WithBuildSecret("ACCESS_TOKEN", accessToken);
    ///
    /// builder.Build().Run();
    /// </code>
    /// </example>
    /// </remarks>
    /// <ats-remarks />
    [AspireExport("withParameterBuildSecret", MethodName = "withBuildSecret")]
    public static IResourceBuilder<T> WithBuildSecret<T>(this IResourceBuilder<T> builder, string name, IResourceBuilder<ParameterResource> value) where T : ContainerResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(value);

        var annotation = builder.Resource.Annotations.OfType<DockerfileBuildAnnotation>().SingleOrDefault();

        if (annotation is null)
        {
            throw new InvalidOperationException($"The resource '{builder.Resource.Name}' does not have a Dockerfile build annotation. Call WithDockerfile before calling WithBuildSecret.");
        }

        annotation.BuildSecrets[name] = value.Resource;

        return builder;
    }

    /// <summary>
    /// Adds a <see cref="ContainerCertificatePathsAnnotation"/> to the resource that allows overriding the default paths in the container used for certificate trust.
    /// Custom certificate trust is only supported at run time.
    /// </summary>
    /// <typeparam name="TResource">The type of the resource.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="customCertificatesDestination">The destination path in the container where custom certificates will be copied to. If not specified, defaults to <c>/usr/local/share/ca-certificates/aspire-custom-certs/</c>.</param>
    /// <param name="defaultCertificateBundlePaths">List of default certificate bundle paths in the container that will be replaced in <see cref="CertificateTrustScope.Override"/> or <see cref="CertificateTrustScope.System"/> modes. If not specified, defaults to <c>/etc/ssl/certs/ca-certificates.crt</c> for Linux containers.</param>
    /// <param name="defaultCertificateDirectoryPaths">List of default certificate directory paths in the container that may be appended to the custom certificates directory in <see cref="CertificateTrustScope.Append"/> mode. If not specified, defaults to <c>/usr/local/share/ca-certificates/</c> for Linux containers.</param>
    /// <returns>The updated resource builder.</returns>
    /// <remarks>This method is not available in polyglot app hosts. Use the ATS wrapper overload instead.</remarks>
    [AspireExportIgnore(Reason = "Uses List<string> which is not ATS-compatible (only T[] is supported, not List<T>).")]
    public static IResourceBuilder<TResource> WithContainerCertificatePaths<TResource>(this IResourceBuilder<TResource> builder, string? customCertificatesDestination = null, List<string>? defaultCertificateBundlePaths = null, List<string>? defaultCertificateDirectoryPaths = null)
        where TResource : ContainerResource
    {
        ArgumentNullException.ThrowIfNull(builder);

        return builder.WithAnnotation(new ContainerCertificatePathsAnnotation
        {
            CustomCertificatesDestination = customCertificatesDestination,
            DefaultCertificateBundles = defaultCertificateBundlePaths,
            DefaultCertificateDirectories = defaultCertificateDirectoryPaths,
        }, ResourceAnnotationMutationBehavior.Replace);
    }

    /// <summary>
    /// Adds container certificate path overrides used for certificate trust at run time.
    /// </summary>
    /// <typeparam name="TResource">The type of the resource.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="customCertificatesDestination">The destination path in the container where custom certificates will be copied.</param>
    /// <param name="defaultCertificateBundlePaths">Default certificate bundle paths in the container that will be replaced.</param>
    /// <param name="defaultCertificateDirectoryPaths">Default certificate directory paths in the container that may be appended.</param>
    /// <returns>The updated resource builder.</returns>
    [AspireExport("withContainerCertificatePaths")]
    internal static IResourceBuilder<TResource> WithContainerCertificatePathsExport<TResource>(
        this IResourceBuilder<TResource> builder,
        string? customCertificatesDestination = null,
        string[]? defaultCertificateBundlePaths = null,
        string[]? defaultCertificateDirectoryPaths = null)
        where TResource : ContainerResource
    {
        ArgumentNullException.ThrowIfNull(builder);

        return builder.WithContainerCertificatePaths(
            customCertificatesDestination,
            defaultCertificateBundlePaths?.ToList(),
            defaultCertificateDirectoryPaths?.ToList());
    }

    /// <summary>
    /// Creates or updates files and/or folders at the destination path in the container.
    /// </summary>
    /// <typeparam name="T">The type of container resource.</typeparam>
    /// <param name="builder">The resource builder for the container resource.</param>
    /// <param name="destinationPath">The destination (absolute) path in the container.</param>
    /// <param name="entries">The file system entries to create.</param>
    /// <param name="defaultOwner">The default owner UID for the created or updated file system. Defaults to 0 for root if not set.</param>
    /// <param name="defaultGroup">The default group ID for the created or updated file system. Defaults to 0 for root if not set.</param>
    /// <param name="umask">The umask <see cref="UnixFileMode"/> permissions to exclude from the default file and folder permissions. This takes away (rather than granting) default permissions to files and folders without an explicit mode permission set.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <remarks>
    /// <para>
    /// For containers with a <see cref="ContainerLifetime.Persistent"/> lifetime, changing the contents of create file entries will result in the container being recreated.
    /// Make sure any data being written to containers is idempotent for a given app model configuration. Specifically, be careful not to include any data that will be
    /// unique on a per-run basis.
    /// </para>
    /// <example>
    /// Create a directory called <c>custom-entry</c> in the container's file system at the path <c>/usr/data</c> and create a file called <c>entrypoint.sh</c> inside it with the content <c>echo hello world</c>.
    /// The default permissions for these files will be for the user or group to be able to read and write to the files, but not execute them. entrypoint.sh will be created with execution permissions for the owner.
    /// <code language="csharp">
    /// var builder = DistributedApplication.CreateBuilder(args);
    ///
    /// builder.AddContainer("mycontainer", "myimage")
    ///     .WithContainerFiles("/usr/data", [
    ///         new ContainerDirectory
    ///         {
    ///             Name = "custom-entry",
    ///             Entries = [
    ///                 new ContainerFile
    ///                 {
    ///                     Name = "entrypoint.sh",
    ///                     Contents = "echo hello world",
    ///                     Mode = UnixFileMode.UserExecute | UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.GroupWrite,
    ///                 },
    ///             ],
    ///         },
    ///     ],
    ///     defaultOwner: 1000);
    /// </code>
    /// </example>
    /// </remarks>
    /// <remarks>This method is not available in polyglot app hosts.</remarks>
    [AspireExportIgnore(Reason = "ContainerFileSystemItem is an abstract class hierarchy (ContainerFile, ContainerDirectory, ContainerOpenSSLCertificateFile) with recursive Entries — polymorphic types not supported by ATS.")]
    public static IResourceBuilder<T> WithContainerFiles<T>(this IResourceBuilder<T> builder, string destinationPath, IEnumerable<ContainerFileSystemItem> entries, int? defaultOwner = null, int? defaultGroup = null, UnixFileMode? umask = null) where T : ContainerResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(destinationPath);
        ArgumentNullException.ThrowIfNull(entries);

        var annotation = new ContainerFileSystemCallbackAnnotation
        {
            DestinationPath = destinationPath,
            Callback = (_, _) => Task.FromResult(entries),
            DefaultOwner = defaultOwner,
            DefaultGroup = defaultGroup,
            Umask = umask,
        };

        return builder.WithAnnotation(annotation, ResourceAnnotationMutationBehavior.Append);
    }

    /// <summary>
    /// Creates or updates files and/or folders at the destination path in the container. Receives a callback that will be invoked
    /// when the container is started to allow the files to be created based on other resources in the application model.
    /// </summary>
    /// <typeparam name="T">The type of container resource.</typeparam>
    /// <param name="builder">The resource builder for the container resource.</param>
    /// <param name="destinationPath">The destination (absolute) path in the container.</param>
    /// <param name="callback">The callback that will be invoked when the resource is being created.</param>
    /// <param name="defaultOwner">The default owner UID for the created or updated file system. Defaults to 0 for root if not set.</param>
    /// <param name="defaultGroup">The default group ID for the created or updated file system. Defaults to 0 for root if not set.</param>
    /// <param name="umask">The umask <see cref="UnixFileMode"/> permissions to exclude from the default file and folder permissions. This takes away (rather than granting) default permissions to files and folders without an explicit mode permission set.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <remarks>
    /// <para>
    /// For containers with a <see cref="ContainerLifetime.Persistent"/> lifetime, changing the contents of create file entries will result in the container being recreated.
    /// Make sure any data being written to containers is idempotent for a given app model configuration. Specifically, be careful not to include any data that will be
    /// unique on a per-run basis.
    /// </para>
    /// <example>
    /// Create a configuration file for every Postgres instance in the application model.
    /// <code language="csharp">
    /// var builder = DistributedApplication.CreateBuilder(args);
    ///
    /// builder.AddContainer("mycontainer", "myimage")
    ///     .WithContainerFiles("/", (context, cancellationToken) =>
    ///     {
    ///         var appModel = context.Services.GetRequiredService&lt;DistributedApplicationModel&gt;();
    ///         var postgresInstances = appModel.Resources.OfType&lt;PostgresDatabaseResource&gt;();
    ///
    ///         return [
    ///             new ContainerDirectory
    ///             {
    ///                 Name = ".pgweb",
    ///                 Entries = [
    ///                     new ContainerDirectory
    ///                     {
    ///                         Name = "bookmarks",
    ///                         Entries = postgresInstances.Select(instance =>
    ///                         new ContainerFile
    ///                         {
    ///                             Name = $"{instance.Name}.toml",
    ///                             Contents = instance.ToPgWebBookmark(),
    ///                             Owner = defaultOwner,
    ///                             Group = defaultGroup,
    ///                         }),
    ///                 },
    ///             ],
    ///         },
    ///     ];
    /// });
    /// </code>
    /// </example>
    /// </remarks>
    [AspireExportIgnore(Reason = "Exposed to ATS via the WithContainerFilesCallbackExport shim, which accepts integer file-mode options and lets polyglot callbacks build the IEnumerable<ContainerFileSystemItem> result through ContainerFileSystemCallbackContext factory methods (createFile/createDirectory/createCertificateFile).")]
    public static IResourceBuilder<T> WithContainerFiles<T>(this IResourceBuilder<T> builder, string destinationPath, Func<ContainerFileSystemCallbackContext, CancellationToken, Task<IEnumerable<ContainerFileSystemItem>>> callback, int? defaultOwner = null, int? defaultGroup = null, UnixFileMode? umask = null) where T : ContainerResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(destinationPath);
        ArgumentNullException.ThrowIfNull(callback);

        var annotation = new ContainerFileSystemCallbackAnnotation
        {
            DestinationPath = destinationPath,
            Callback = callback,
            DefaultOwner = defaultOwner,
            DefaultGroup = defaultGroup,
            Umask = umask,
        };

        return builder.WithAnnotation(annotation, ResourceAnnotationMutationBehavior.Append);
    }

    /// <summary>
    /// Creates or updates files and/or folders at the destination path in the container by copying them from a source path on the host.
    /// In run mode, this will copy the files from the host to the container at runtime, allowing for overriding ownership and permissions
    /// in the container. In publish mode, this will create a bind mount to the source path on the host.
    /// </summary>
    /// <typeparam name="T">The type of container resource.</typeparam>
    /// <param name="builder">The resource builder for the container resource.</param>
    /// <param name="destinationPath">The destination (absolute) path in the container.</param>
    /// <param name="sourcePath">The source path on the host to copy files from.</param>
    /// <param name="defaultOwner">The default owner UID for the created or updated file system. Defaults to 0 for root if not set.</param>
    /// <param name="defaultGroup">The default group ID for the created or updated file system. Defaults to 0 for root if not set.</param>
    /// <param name="umask">The umask <see cref="UnixFileMode"/> permissions to exclude from the default file and folder permissions. This takes away (rather than granting) default permissions to files and folders without an explicit mode permission set.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    [AspireExportIgnore(Reason = "Exposed to ATS via the WithContainerFilesExport shim overload, which accepts integer file-mode options (ContainerFilesOptions) in place of the UnixFileMode parameter.")]
    public static IResourceBuilder<T> WithContainerFiles<T>(this IResourceBuilder<T> builder, string destinationPath, string sourcePath, int? defaultOwner = null, int? defaultGroup = null, UnixFileMode? umask = null) where T : ContainerResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(destinationPath);
        ArgumentNullException.ThrowIfNull(sourcePath);

        var sourceFullPath = Path.GetFullPath(sourcePath, builder.ApplicationBuilder.AppHostDirectory);

        if (!Directory.Exists(sourceFullPath) && !File.Exists(sourceFullPath))
        {
            throw new InvalidOperationException($"The source path '{sourceFullPath}' does not exist. Ensure the path is correct and accessible.");
        }

        if (builder.ApplicationBuilder.ExecutionContext.IsRunMode)
        {
            // In run mode, use copied files as they allow us to configure permissions and ownership and support
            // remote execution scenarios where the source path may not be accessible from the container runtime.
            var annotation = new ContainerFileSystemCallbackAnnotation
            {
                DestinationPath = destinationPath,
                Callback = (_, _) => Task.FromResult(ContainerDirectory.GetFileSystemItemsFromPath(sourceFullPath, searchOptions: SearchOption.AllDirectories)),
                DefaultOwner = defaultOwner,
                DefaultGroup = defaultGroup,
                Umask = umask,
            };

            return builder.WithAnnotation(annotation, ResourceAnnotationMutationBehavior.Append);
        }
        else
        {
            // In publish mode, use a bind mount as it is better supported by publish targets
            return builder.WithBindMount(sourceFullPath, destinationPath, isReadOnly: true);
        }
    }

    /// <summary>
    /// Creates or updates files and/or folders at the destination path in the container by copying them from a source path on the host.
    /// </summary>
    /// <typeparam name="T">The type of container resource.</typeparam>
    /// <param name="builder">The resource builder for the container resource.</param>
    /// <param name="destinationPath">The destination absolute path in the container.</param>
    /// <param name="sourcePath">The source path on the host to copy files from.</param>
    /// <param name="options">Options for the created or updated file system entries.</param>
    /// <returns>The resource builder.</returns>
    /// <remarks>
    /// <para>
    /// In run mode, Aspire copies the files into the container and applies owner, group, and umask options.
    /// In publish mode, Aspire creates a read-only bind mount and ignores those options.
    /// </para>
    /// <para>
    /// To produce entries dynamically (including inline file contents and OpenSSL certificate files), polyglot app hosts
    /// use the <c>withContainerFilesCallback</c> overload and build the entries via the factory methods on
    /// <see cref="ContainerFileSystemCallbackContext"/>. Passing a pre-built <see cref="ContainerFileSystemItem"/> collection
    /// remains .NET-only.
    /// </para>
    /// </remarks>
    /// <ats-summary>Creates or updates files and folders in a container by copying them from a source path on the host.</ats-summary>
    /// <ats-returns>The resource builder.</ats-returns>
    [AspireExport("withContainerFiles")]
    internal static IResourceBuilder<T> WithContainerFilesExport<T>(
        this IResourceBuilder<T> builder,
        string destinationPath,
        string sourcePath,
        ContainerFilesOptions? options = null)
        where T : ContainerResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(destinationPath);
        ArgumentNullException.ThrowIfNull(sourcePath);

        if (options is null)
        {
            return builder.WithContainerFiles(destinationPath, sourcePath);
        }

        var defaultOwner = GetIntegralContainerFilesOption(
            options.DefaultOwner,
            nameof(ContainerFilesOptions.DefaultOwner),
            minValue: 0,
            maxValue: int.MaxValue);
        var defaultGroup = GetIntegralContainerFilesOption(
            options.DefaultGroup,
            nameof(ContainerFilesOptions.DefaultGroup),
            minValue: 0,
            maxValue: int.MaxValue);
        var umaskValue = GetIntegralContainerFilesOption(
            options.Umask,
            nameof(ContainerFilesOptions.Umask),
            minValue: 0,
            maxValue: 0xFFF);
        var umask = umaskValue is { } value ? (UnixFileMode)value : (UnixFileMode?)null;

        return builder.WithContainerFiles(destinationPath, sourcePath, defaultOwner, defaultGroup, umask);
    }

    /// <summary>
    /// Creates or updates files and/or folders at the destination path in the container using entries produced by a callback.
    /// </summary>
    /// <typeparam name="T">The type of container resource.</typeparam>
    /// <param name="builder">The resource builder for the container resource.</param>
    /// <param name="destinationPath">The destination absolute path in the container.</param>
    /// <param name="callback">
    /// A callback that returns the file system entries to create or update. Use the factory methods on
    /// <see cref="ContainerFileSystemCallbackContext"/> (createFile, createDirectory, createCertificateFile) to build the entries.
    /// </param>
    /// <param name="options">Options for the created or updated file system entries.</param>
    /// <returns>The resource builder.</returns>
    [AspireExport("withContainerFilesCallback", MethodName = "withContainerFilesCallback")]
    internal static IResourceBuilder<T> WithContainerFilesCallbackExport<T>(
        this IResourceBuilder<T> builder,
        string destinationPath,
        Func<ContainerFileSystemCallbackContext, CancellationToken, Task<IEnumerable<ContainerFileSystemItem>>> callback,
        ContainerFilesOptions? options = null)
        where T : ContainerResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(destinationPath);
        ArgumentNullException.ThrowIfNull(callback);

        if (options is null)
        {
            return builder.WithContainerFiles(destinationPath, callback);
        }

        var defaultOwner = GetIntegralContainerFilesOption(
            options.DefaultOwner,
            nameof(ContainerFilesOptions.DefaultOwner),
            minValue: 0,
            maxValue: int.MaxValue);
        var defaultGroup = GetIntegralContainerFilesOption(
            options.DefaultGroup,
            nameof(ContainerFilesOptions.DefaultGroup),
            minValue: 0,
            maxValue: int.MaxValue);
        var umaskValue = GetIntegralContainerFilesOption(
            options.Umask,
            nameof(ContainerFilesOptions.Umask),
            minValue: 0,
            maxValue: 0xFFF);
        var umask = umaskValue is { } value ? (UnixFileMode)value : (UnixFileMode?)null;

        return builder.WithContainerFiles(destinationPath, callback, defaultOwner, defaultGroup, umask);
    }

    // Container runtimes clean Linux mount destinations (Go's path.Clean) before detecting duplicates, so
    // '/mnt/data', '/mnt/data/', '/mnt//data' and '/mnt/./data' all name the same target. Targets are container
    // paths, so host Path APIs must not be used. Non-POSIX targets (e.g. Windows containers) are compared verbatim.
    private static string NormalizeContainerMountTarget(string target)
    {
        if (!target.StartsWith('/'))
        {
            return target;
        }

        var segments = new List<string>();
        foreach (var segment in target.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == ".")
            {
                continue;
            }

            if (segment == "..")
            {
                if (segments.Count > 0)
                {
                    segments.RemoveAt(segments.Count - 1);
                }

                continue;
            }

            segments.Add(segment);
        }

        return "/" + string.Join('/', segments);
    }

    private static bool IsSameBindMountSource(string? existingSource, string source)
    {
        if (existingSource is null)
        {
            return false;
        }

        // Only normalize (and on Windows, case-fold) fully qualified host paths. Rooted but unqualified paths
        // (such as a Docker socket path on Windows) are resolved by the container runtime, possibly on a
        // case-sensitive file system, so they must match exactly.
        if (!Path.IsPathFullyQualified(existingSource) || !Path.IsPathFullyQualified(source))
        {
            return string.Equals(existingSource, source, StringComparison.Ordinal);
        }

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(existingSource)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(source)),
            comparison);
    }

    private static int? GetIntegralContainerFilesOption(double? value, string paramName, int minValue, int maxValue)
    {
        if (value is null)
        {
            return null;
        }

        var numericValue = value.Value;
        if (!double.IsFinite(numericValue) ||
            Math.Truncate(numericValue) != numericValue ||
            numericValue < minValue ||
            numericValue > maxValue)
        {
            throw new ArgumentOutOfRangeException(paramName, numericValue, $"Value must be a finite integral number between {minValue} and {maxValue}.");
        }

        return (int)numericValue;
    }

    /// <summary>
    /// Builds the specified container image from a Dockerfile generated by a callback using the <see cref="ApplicationModel.Docker.DockerfileBuilder"/> API.
    /// </summary>
    /// <ats-summary>Configures the resource to use a programmatically generated Dockerfile</ats-summary>
    /// <typeparam name="T">Type parameter specifying any type derived from <see cref="ContainerResource"/>.</typeparam>
    /// <param name="builder">The <see cref="IResourceBuilder{T}"/>.</param>
    /// <param name="contextPath">Path to be used as the context for the container image build.</param>
    /// <param name="callback">A callback that uses the <see cref="ApplicationModel.Docker.DockerfileBuilder"/> API to construct the Dockerfile.</param>
    /// <param name="stage">The stage representing the image to be published in a multi-stage Dockerfile.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <remarks>
    /// <para>
    /// This method provides a programmatic way to build Dockerfiles using the <see cref="ApplicationModel.Docker.DockerfileBuilder"/> API
    /// instead of string manipulation. Callbacks can be composed by calling this method multiple times - each callback will be invoked
    /// in order to build up the final Dockerfile.
    /// </para>
    /// <para>
    /// The <paramref name="contextPath"/> is relative to the AppHost directory unless it is fully qualified.
    /// </para>
    /// <example>
    /// Creates a container with a programmatically built Dockerfile using fluent API:
    /// <code language="csharp">
    /// var builder = DistributedApplication.CreateBuilder(args);
    ///
    /// builder.AddContainer("mycontainer", "myimage")
    ///        .WithDockerfileBuilder("path/to/context", context =>
    ///        {
    ///            context.Builder.From("alpine:latest")
    ///                .WorkDir("/app")
    ///                .Run("apk add curl")
    ///                .Copy(".", ".")
    ///                .Cmd(["./myapp"]);
    ///            return Task.CompletedTask;
    ///        });
    ///
    /// builder.Build().Run();
    /// </code>
    /// </example>
    /// </remarks>
    /// <ats-remarks>
    /// <para>
    /// Calling this method multiple times composes callbacks, which are invoked in registration order
    /// to build the final Dockerfile.
    /// </para>
    /// <para>
    /// The build context path is relative to the AppHost directory unless it is fully qualified.
    /// </para>
    /// </ats-remarks>
    [AspireExport]
    public static IResourceBuilder<T> WithDockerfileBuilder<T>(this IResourceBuilder<T> builder, string contextPath, Func<DockerfileBuilderCallbackContext, Task> callback, string? stage = null) where T : ContainerResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(contextPath);
        ArgumentNullException.ThrowIfNull(callback);

        var fullyQualifiedContextPath = Path.GetFullPath(contextPath, builder.ApplicationBuilder.AppHostDirectory)
                                           .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        // Check if there's already a DockerfileBuilderCallbackAnnotation
        var callbackAnnotation = builder.Resource.Annotations.OfType<DockerfileBuilderCallbackAnnotation>().LastOrDefault();

        if (callbackAnnotation is not null)
        {
            // Add to existing annotation
            callbackAnnotation.AddCallback(callback);
            return builder;
        }

        // Create new callback annotation
        callbackAnnotation = new DockerfileBuilderCallbackAnnotation(callback);
        builder.WithAnnotation(callbackAnnotation);

        // Create a factory that will invoke all callbacks and generate the Dockerfile
        Func<DockerfileFactoryContext, Task<string>> dockerfileFactory = async factoryContext =>
        {
            var dockerfileBuilder = new DockerfileBuilder();

            // Create the context for callbacks
            var callbackContext = new DockerfileBuilderCallbackContext(
                resource: factoryContext.Resource,
                builder: dockerfileBuilder,
                services: factoryContext.Services,
                cancellationToken: factoryContext.CancellationToken
            );

            var annotation = factoryContext.Resource.Annotations.OfType<DockerfileBuilderCallbackAnnotation>().LastOrDefault();
            if (annotation is not null)
            {
                foreach (var cb in annotation.Callbacks)
                {
                    await cb(callbackContext).ConfigureAwait(false);
                }
            }

            // Convert DockerfileBuilder to string
            using var memoryStream = new MemoryStream();
            // Use UTF8 encoding without BOM
            var utf8WithoutBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            using var writer = new StreamWriter(memoryStream, utf8WithoutBom, leaveOpen: true);
            writer.NewLine = "\n"; // Use LF line endings for Dockerfiles

            await dockerfileBuilder.WriteAsync(writer, factoryContext.CancellationToken).ConfigureAwait(false);
            await writer.FlushAsync(factoryContext.CancellationToken).ConfigureAwait(false);

            memoryStream.Position = 0;
            using var reader = new StreamReader(memoryStream);
            var dockerfileContent = await reader.ReadToEndAsync(factoryContext.CancellationToken).ConfigureAwait(false);

            return dockerfileContent;
        };

        // Use the existing WithDockerfileFactory overload that takes a factory
        return builder.WithDockerfileFactory(contextPath, dockerfileFactory, stage);
    }

    /// <summary>
    /// Builds the specified container image from a Dockerfile generated by a synchronous callback using the <see cref="ApplicationModel.Docker.DockerfileBuilder"/> API.
    /// </summary>
    /// <typeparam name="T">Type parameter specifying any type derived from <see cref="ContainerResource"/>.</typeparam>
    /// <param name="builder">The <see cref="IResourceBuilder{T}"/>.</param>
    /// <param name="contextPath">Path to be used as the context for the container image build.</param>
    /// <param name="callback">A synchronous callback that uses the <see cref="ApplicationModel.Docker.DockerfileBuilder"/> API to construct the Dockerfile.</param>
    /// <param name="stage">The stage representing the image to be published in a multi-stage Dockerfile.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <remarks>
    /// <para>
    /// This method provides a programmatic way to build Dockerfiles using the <see cref="ApplicationModel.Docker.DockerfileBuilder"/> API
    /// instead of string manipulation. Callbacks can be composed by calling this method multiple times - each callback will be invoked
    /// in order to build up the final Dockerfile.
    /// </para>
    /// <para>
    /// The <paramref name="contextPath"/> is relative to the AppHost directory unless it is fully qualified.
    /// </para>
    /// <example>
    /// Creates a container with a programmatically built Dockerfile using fluent API:
    /// <code language="csharp">
    /// var builder = DistributedApplication.CreateBuilder(args);
    ///
    /// builder.AddContainer("mycontainer", "myimage")
    ///        .WithDockerfileBuilder("path/to/context", context =>
    ///        {
    ///            context.Builder.From("node:18")
    ///                .WorkDir("/app")
    ///                .Copy("package*.json", "./")
    ///                .Run("npm ci");
    ///        });
    ///
    /// builder.Build().Run();
    /// </code>
    /// </example>
    /// </remarks>
    /// <remarks>This synchronous overload is not available in polyglot app hosts. Use the overload that accepts a <see cref="Func{T, TResult}"/>.</remarks>
    [AspireExportIgnore(Reason = "This synchronous overload is excluded from the polyglot surface; only the async callback overload is exported.")]
    public static IResourceBuilder<T> WithDockerfileBuilder<T>(this IResourceBuilder<T> builder, string contextPath, Action<DockerfileBuilderCallbackContext> callback, string? stage = null) where T : ContainerResource
    {
        ArgumentNullException.ThrowIfNull(callback);

        return builder.WithDockerfileBuilder(contextPath, context =>
        {
            callback(context);
            return Task.CompletedTask;
        }, stage);
    }

    /// <summary>
    /// Configures custom base images for generated Dockerfiles.
    /// </summary>
    /// <typeparam name="T">The type of resource.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="buildImage">The base image to use for the build stage. If null, uses the default build image.</param>
    /// <param name="runtimeImage">The base image to use for the runtime stage. If null, uses the default runtime image.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <remarks>
    /// <para>
    /// This extension method allows customization of the base images used in generated Dockerfiles.
    /// For multi-stage Dockerfiles (e.g., Python with UV), you can specify separate build and runtime images.
    /// </para>
    /// <example>
    /// Specify custom base images for a Python application:
    /// <code language="csharp">
    /// var builder = DistributedApplication.CreateBuilder(args);
    ///
    /// builder.AddPythonApp("myapp", "path/to/app", "main.py")
    ///        .WithDockerfileBaseImage(
    ///            buildImage: "ghcr.io/astral-sh/uv:python3.12-bookworm-slim",
    ///            runtimeImage: "python:3.12-slim-bookworm");
    ///
    /// builder.Build().Run();
    /// </code>
    /// </example>
    /// </remarks>
    /// <ats-remarks>
    /// For multi-stage Dockerfiles, specify separate build and runtime base images.
    /// Images that are not specified use the integration's defaults. At least one base image must be specified.
    /// </ats-remarks>
    [AspireExport]
    public static IResourceBuilder<T> WithDockerfileBaseImage<T>(this IResourceBuilder<T> builder, string? buildImage = null, string? runtimeImage = null) where T : IResource
    {
        ArgumentNullException.ThrowIfNull(builder);

        if (buildImage is null && runtimeImage is null)
        {
            throw new ArgumentException($"At least one of {nameof(buildImage)} or {nameof(runtimeImage)} must be specified.", nameof(buildImage));
        }

        return builder.WithAnnotation(new DockerfileBaseImageAnnotation
        {
            BuildImage = buildImage,
            RuntimeImage = runtimeImage
        }, ResourceAnnotationMutationBehavior.Replace);
    }

    /// <summary>
    /// Adds a network alias to container resource.
    /// </summary>
    /// <typeparam name="T">The type of container resource.</typeparam>
    /// <param name="builder">The resource builder for the container resource.</param>
    /// <param name="alias">The network alias for the container.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <remarks>
    /// <para>
    /// Network aliases enable DNS resolution of the container on the network by custom names.
    /// By default, containers are accessible on the network using their resource name as a DNS alias.
    /// This method allows adding additional aliases for the same container.
    /// </para>
    /// <para>
    /// Multiple aliases can be added by calling this method multiple times.
    /// </para>
    /// </remarks>
    [AspireExport]
    public static IResourceBuilder<T> WithContainerNetworkAlias<T>(this IResourceBuilder<T> builder, string alias) where T : ContainerResource
    {
        return builder.WithAnnotation(new ContainerNetworkAliasAnnotation(alias) { Network = KnownNetworkIdentifiers.DefaultAspireContainerNetwork });
    }
}

internal static class IListExtensions
{
    public static void AddRange<T>(this IList<T> list, IEnumerable<T> collection)
    {
        foreach (var item in collection)
        {
            list.Add(item);
        }
    }
}
