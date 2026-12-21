// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIREEXTENSION001 // Debug support annotations are experimental.
#pragma warning disable ASPIRECERTIFICATES001 // HTTPS certificate annotations are experimental.

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml;
using Aspire.Dashboard.Model;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Ats;
using Aspire.Hosting.Dcp;
using Aspire.Hosting.Dcp.Process;
using Aspire.Hosting.Publishing;
using Aspire.Hosting.Resources;
using Aspire.Hosting.Utils;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SystemProcess = System.Diagnostics.Process;

namespace Aspire.Hosting;

/// <summary>
/// Provides extension methods for configuring resources with environment variables.
/// </summary>
public static class ResourceBuilderExtensions
{
    private static readonly MethodInfo s_dispatchCustomWithReferenceMethod = typeof(ResourceBuilderExtensions).GetMethod(nameof(DispatchCustomWithReference), BindingFlags.NonPublic | BindingFlags.Static)!;

    // Mirrors the ATS marshaller's JSON options (camelCase, string enums, millisecond durations, cycle-safe) so that a
    // typed annotation written from C# produces the exact JSON shape that the generated TypeScript
    // DTO interfaces expect, and vice versa. Aspire.Hosting cannot reference the marshaller (it lives
    // in the higher-level Aspire.Hosting.RemoteHost), so the options are duplicated here intentionally.
    private static readonly JsonSerializerOptions s_annotationJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(), new TimeSpanMillisecondsJsonConverter() },
        ReferenceHandler = ReferenceHandler.IgnoreCycles
    };

    /// <summary>
    /// Configures a resource to use a session lifetime.
    /// </summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <remarks>
    /// <example>
    /// Marking a resource to have a session lifetime.
    /// <code language="csharp">
    /// var builder = DistributedApplication.CreateBuilder(args);
    ///
    /// builder.AddDotnetProject("api", "../ApiService/ApiService.csproj")
    ///        .WithSessionLifetime();
    ///
    /// builder.Build().Run();
    /// </code>
    /// </example>
    /// </remarks>
    /// <ats-remarks />
    /// <exception cref="InvalidOperationException">Thrown when the resource does not support lifetime configuration.</exception>
    [AspireExport]
    public static IResourceBuilder<T> WithSessionLifetime<T>(this IResourceBuilder<T> builder)
        where T : IResource
    {
        ArgumentNullException.ThrowIfNull(builder);

        return ApplyLifetime(builder, Lifetime.Session);
    }

    /// <summary>
    /// Configures a resource to use a persistent lifetime.
    /// </summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <remarks>
    /// <example>
    /// Marking a resource to have a persistent lifetime.
    /// <code language="csharp">
    /// var builder = DistributedApplication.CreateBuilder(args);
    ///
    /// builder.AddDotnetProject("api", "../ApiService/ApiService.csproj")
    ///        .WithPersistentLifetime();
    ///
    /// builder.Build().Run();
    /// </code>
    /// </example>
    /// </remarks>
    /// <ats-remarks />
    /// <exception cref="InvalidOperationException">Thrown when the resource does not support lifetime configuration.</exception>
    [AspireExport]
    public static IResourceBuilder<T> WithPersistentLifetime<T>(this IResourceBuilder<T> builder)
        where T : IResource
    {
        ArgumentNullException.ThrowIfNull(builder);

        return ApplyLifetime(builder, Lifetime.Persistent);
    }

    /// <summary>
    /// Configures a resource to match the lifetime of another resource.
    /// </summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <typeparam name="TSource">The source resource type.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="sourceBuilder">The resource builder whose lifetime should be used.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <remarks>
    /// The resource lifetime is evaluated from <paramref name="sourceBuilder"/> when the application model is prepared, so later lifetime
    /// changes to the source resource are reflected by this resource.
    /// </remarks>
    /// <exception cref="InvalidOperationException">Thrown when the resource does not support lifetime configuration.</exception>
    [AspireExport]
    public static IResourceBuilder<T> WithLifetimeOf<T, TSource>(this IResourceBuilder<T> builder, IResourceBuilder<TSource> sourceBuilder)
        where T : IResource
        where TSource : IResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(sourceBuilder);

        if (builder.Resource is ContainerResource or ExecutableResource or ProjectResource)
        {
            RemoveLegacyLifetimeAnnotations(builder);

            return builder.WithAnnotation(new PersistenceAnnotation
            {
                Mode = PersistenceMode.Resource,
                SourceResource = sourceBuilder.Resource
            }, ResourceAnnotationMutationBehavior.Replace);
        }

        throw new InvalidOperationException($"Resource '{builder.Resource.Name}' does not support lifetime configuration.");
    }

    /// <summary>
    /// Configures a resource to use a persistent lifetime that ends when a parent process exits.
    /// </summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="parentProcessId">The ID of the parent process to monitor.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <remarks>
    /// The resource is tied to both the configured process ID and the process identity timestamp to avoid accidentally matching a reused process ID.
    /// <example>
    /// Configure a resource to remain available across app host restarts, but clean it up when a parent process exits.
    /// <code language="csharp">
    /// var builder = DistributedApplication.CreateBuilder(args);
    ///
    /// builder.AddDotnetProject("api", "../ApiService/ApiService.csproj")
    ///        .WithParentProcessLifetime(parentProcessId: 1234);
    ///
    /// builder.Build().Run();
    /// </code>
    /// </example>
    /// </remarks>
    /// <ats-remarks />
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="parentProcessId"/> is less than or equal to zero.</exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="parentProcessId"/> does not identify a running process.</exception>
    /// <exception cref="InvalidOperationException">Thrown when the resource does not support lifetime configuration.</exception>
    [AspireExport]
    public static IResourceBuilder<T> WithParentProcessLifetime<T>(this IResourceBuilder<T> builder, int parentProcessId)
        where T : IResource
    {
        ArgumentNullException.ThrowIfNull(builder);

        if (parentProcessId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(parentProcessId), "The parent process ID must be greater than zero.");
        }

        using var parentProcess = SystemProcess.GetProcessById(parentProcessId);
        var parentProcessIdentity = DcpProcessMonitor.GetMonitorProcessIdentity(parentProcess);

        RemoveLegacyLifetimeAnnotations(builder);

        return builder.WithAnnotation(new PersistenceAnnotation
        {
            Mode = PersistenceMode.ParentProcess,
            ParentProcessId = parentProcessIdentity.ProcessId,
            ParentProcessTimestamp = parentProcessIdentity.Timestamp
        }, ResourceAnnotationMutationBehavior.Replace);
    }

    private static IResourceBuilder<T> ApplyLifetime<T>(IResourceBuilder<T> builder, Lifetime lifetime)
        where T : IResource
    {
        if (builder.Resource is ContainerResource or ExecutableResource or ProjectResource)
        {
            RemoveLegacyLifetimeAnnotations(builder);

            return builder.WithAnnotation(new PersistenceAnnotation
            {
                Mode = lifetime switch
                {
                    Lifetime.Session => PersistenceMode.Session,
                    Lifetime.Persistent => PersistenceMode.Persistent,
                    _ => throw new ArgumentOutOfRangeException(nameof(lifetime), lifetime, null)
                }
            }, ResourceAnnotationMutationBehavior.Replace);
        }

        throw new InvalidOperationException($"Resource '{builder.Resource.Name}' does not support lifetime configuration.");
    }

    private static void RemoveLegacyLifetimeAnnotations<T>(IResourceBuilder<T> builder)
        where T : IResource
    {
        foreach (var annotation in builder.Resource.Annotations.OfType<ContainerLifetimeAnnotation>().ToArray())
        {
            builder.Resource.Annotations.Remove(annotation);
        }
    }

    /// <summary>
    /// Adds an environment variable to the resource.
    /// </summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="name">The name of the environment variable.</param>
    /// <param name="value">The value of the environment variable.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    [AspireExportIgnore(Reason = "Polyglot AppHosts use the internal withEnvironment dispatcher export.")]
    public static IResourceBuilder<T> WithEnvironment<T>(this IResourceBuilder<T> builder, string name, string? value) where T : IResourceWithEnvironment
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(name);

        return builder.WithAnnotation(new EnvironmentAnnotation(name, value ?? string.Empty));
    }

    /// <summary>
    /// Sets an environment variable
    /// </summary>
    [AspireExport]
    internal static IResourceBuilder<T> WithEnvironment<T>(
        this IResourceBuilder<T> builder,
        string name,
        [AspireUnion(
            typeof(string),
            typeof(ReferenceExpression),
            typeof(EndpointReference),
            typeof(IResourceBuilder<ParameterResource>),
            typeof(IResourceBuilder<ExternalServiceResource>),
            typeof(IResourceBuilder<IResourceWithConnectionString>),
            typeof(IExpressionValue))]
        object value)
        where T : IResourceWithEnvironment
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(value);

        return value switch
        {
            string stringValue => builder.WithEnvironment(name, stringValue),
            ReferenceExpression expression => builder.WithEnvironment(name, expression),
            EndpointReference endpointReference => builder.WithEnvironment(name, endpointReference),
            IResourceBuilder<ParameterResource> parameter => builder.WithEnvironment(name, parameter),
            IResourceBuilder<ExternalServiceResource> externalService => builder.WithEnvironment(name, externalService),
            IResourceBuilder<IResourceWithConnectionString> connectionStringResource => builder.WithEnvironment(name, connectionStringResource),
            IExpressionValue expressionValue => builder.WithEnvironmentExpressionValue(name, expressionValue),
            IValueProvider and IManifestExpressionProvider => builder.WithEnvironmentValueProvider(name, value),
            _ => throw new ArgumentException(
                $"Unsupported value type '{value.GetType().Name}'. Expected string, ReferenceExpression, EndpointReference, ParameterResource, external service resource, connection string resource, or an IExpressionValue.",
                nameof(value))
        };
    }

    /// <summary>
    /// Adds an environment variable to the resource.
    /// </summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="name">The name of the environment variable.</param>
    /// <param name="value">The value of the environment variable.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <remarks>This method is not available in polyglot app hosts. Use the ReferenceExpression overload instead.</remarks>
    [AspireExportIgnore(Reason = "ExpressionInterpolatedStringHandler is a C# compiler-specific type — not ATS-compatible.")]
    public static IResourceBuilder<T> WithEnvironment<T>(this IResourceBuilder<T> builder, string name, in ReferenceExpression.ExpressionInterpolatedStringHandler value)
        where T : IResourceWithEnvironment
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(name);

        var expression = value.GetExpression();

        builder.WithReferenceRelationship(expression);

        return builder.WithEnvironment(context =>
        {
            context.EnvironmentVariables[name] = expression;
        });
    }

    /// <summary>
    /// Adds an environment variable to the resource with a reference expression value.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This overload enables polyglot hosts to set environment variables using dynamic
    /// expressions that reference endpoints, parameters, and other value providers.
    /// </para>
    /// <para>
    /// <strong>Usage from TypeScript:</strong>
    /// <code>
    /// const redis = await builder.addRedis("cache");
    /// const endpoint = await redis.getEndpoint("tcp");
    /// const expr = refExpr`redis://${endpoint}:6379`;
    /// await api.withEnvironment("REDIS_URL", expr);
    /// </code>
    /// </para>
    /// </remarks>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="name">The name of the environment variable.</param>
    /// <param name="value">A ReferenceExpression that will be evaluated at runtime.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    [AspireExportIgnore(Reason = "Polyglot AppHosts use the internal withEnvironment dispatcher export.")]
    public static IResourceBuilder<T> WithEnvironment<T>(this IResourceBuilder<T> builder, string name, ReferenceExpression value)
        where T : IResourceWithEnvironment
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(value);

        builder.WithReferenceRelationship(value);

        return builder.WithEnvironment(context =>
        {
            context.EnvironmentVariables[name] = value;
        });
    }

    /// <summary>
    /// Adds an environment variable to the resource.
    /// </summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="name">The name of the environment variable.</param>
    /// <param name="callback">A callback that allows for deferred execution of a specific environment variable. This runs after resources have been allocated by the orchestrator and allows access to other resources to resolve computed data, e.g. connection strings, ports.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <remarks>This method is not available in polyglot app hosts.</remarks>
    [AspireExportIgnore(Reason = "Raw Func<string> delegate — not ATS-compatible.")]
    public static IResourceBuilder<T> WithEnvironment<T>(this IResourceBuilder<T> builder, string name, Func<string> callback) where T : IResourceWithEnvironment
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(callback);

        return builder.WithAnnotation(new EnvironmentCallbackAnnotation(name, callback));
    }

    /// <summary>
    /// Allows for the population of environment variables on a resource.
    /// </summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="callback">A callback that allows for deferred execution for computing many environment variables. This runs after resources have been allocated by the orchestrator and allows access to other resources to resolve computed data, e.g. connection strings, ports.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    [AspireExportIgnore(Reason = "Polyglot AppHosts use the async callback overload.")]
    public static IResourceBuilder<T> WithEnvironment<T>(this IResourceBuilder<T> builder, Action<EnvironmentCallbackContext> callback) where T : IResourceWithEnvironment
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(callback);

        return builder.WithAnnotation(new EnvironmentCallbackAnnotation(callback));
    }

    /// <summary>
    /// Allows for the population of environment variables on a resource.
    /// </summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="callback">A callback that allows for deferred execution for computing many environment variables. This runs after resources have been allocated by the orchestrator and allows access to other resources to resolve computed data, e.g. connection strings, ports.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    [AspireExport("withEnvironmentCallback")]
    public static IResourceBuilder<T> WithEnvironment<T>(this IResourceBuilder<T> builder, Func<EnvironmentCallbackContext, Task> callback) where T : IResourceWithEnvironment
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(callback);

        return builder.WithAnnotation(new EnvironmentCallbackAnnotation(callback));
    }

    /// <summary>
    /// Adds an environment variable to the resource with the endpoint for <paramref name="endpointReference"/>.
    /// </summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="name">The name of the environment variable.</param>
    /// <param name="endpointReference">The endpoint from which to extract the url.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    [AspireExportIgnore(Reason = "Polyglot AppHosts use the internal withEnvironment dispatcher export.")]
    public static IResourceBuilder<T> WithEnvironment<T>(this IResourceBuilder<T> builder, string name, EndpointReference endpointReference)
        where T : IResourceWithEnvironment
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(endpointReference);

        builder.WithReferenceRelationship(endpointReference.Resource);

        return builder.WithEnvironment(context =>
        {
            context.EnvironmentVariables[name] = endpointReference;
        });
    }

    /// <summary>
    /// Adds an environment variable to the resource with the URL from the <see cref="ExternalServiceResource"/>.
    /// </summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="name">The name of the environment variable.</param>
    /// <param name="externalService">The external service.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <remarks>Polyglot app hosts use the internal withEnvironment dispatcher export.</remarks>
    [AspireExportIgnore(Reason = "Polyglot AppHosts use the internal withEnvironment dispatcher export.")]
    public static IResourceBuilder<T> WithEnvironment<T>(this IResourceBuilder<T> builder, string name, IResourceBuilder<ExternalServiceResource> externalService)
        where T : IResourceWithEnvironment
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(externalService);

        builder.WithReferenceRelationship(externalService.Resource);

        if (externalService.Resource.Uri is not null)
        {
            builder.WithEnvironment(name, externalService.Resource.Uri.ToString());
        }
        else if (externalService.Resource.UrlParameter is not null)
        {
            builder.WithEnvironment(async context =>
            {
                // In publish mode we can't validate the parameter value so we'll just use it without validating.
                if (!context.ExecutionContext.IsPublishMode)
                {
                    var url = await externalService.Resource.UrlParameter.GetValueAsync(new ValueProviderContext { ExecutionContext = context.ExecutionContext, Caller = builder.Resource }, context.CancellationToken).ConfigureAwait(false);
                    if (!ExternalServiceResource.UrlIsValidForExternalService(url, out var _, out var message))
                    {
                        throw new DistributedApplicationException($"The URL parameter '{externalService.Resource.UrlParameter.Name}' for source resource '{externalService.Resource.Name}' is invalid while configuring target resource '{builder.Resource.Name}': {message}");
                    }
                }

                context.EnvironmentVariables[name] = externalService.Resource.UrlParameter;
            });
        }

        return builder;
    }

    /// <summary>
    /// Adds an environment variable to the resource with the value from <paramref name="parameter"/>.
    /// </summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="name">Name of environment variable.</param>
    /// <param name="parameter">Resource builder for the parameter resource.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    [AspireExportIgnore(Reason = "Polyglot AppHosts use the internal withEnvironment dispatcher export.")]
    public static IResourceBuilder<T> WithEnvironment<T>(this IResourceBuilder<T> builder, string name, IResourceBuilder<ParameterResource> parameter) where T : IResourceWithEnvironment
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(parameter);

        builder.WithReferenceRelationship(parameter.Resource);

        return builder.WithEnvironment(context =>
        {
            context.EnvironmentVariables[name] = parameter.Resource;
        });
    }

    /// <summary>
    /// Adds an environment variable to the resource with the connection string from the referenced resource.
    /// </summary>
    /// <typeparam name="T">The destination resource type.</typeparam>
    /// <param name="builder">The destination resource builder to which the environment variable will be added.</param>
    /// <param name="envVarName">The name of the environment variable under which the connection string will be set.</param>
    /// <param name="resource">The resource builder of the referenced service from which to pull the connection string.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    [AspireExportIgnore(Reason = "Polyglot AppHosts use the internal withEnvironment dispatcher export.")]
    public static IResourceBuilder<T> WithEnvironment<T>(
        this IResourceBuilder<T> builder,
        string envVarName,
        IResourceBuilder<IResourceWithConnectionString> resource)
        where T : IResourceWithEnvironment
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(envVarName);
        ArgumentNullException.ThrowIfNull(resource);

        builder.WithReferenceRelationship(resource.Resource);

        return builder.WithEnvironment(context =>
        {
            context.EnvironmentVariables[envVarName] = new ConnectionStringReference(resource.Resource, optional: false);
        });
    }

    /// <summary>
    /// Adds an environment variable to the resource with a value that provides both a runtime value and a manifest expression.
    /// </summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="name">The name of the environment variable.</param>
    /// <param name="value">The value that provides both runtime values and manifest expressions.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <remarks>This method is not available in polyglot app hosts. Use the unified <c>withEnvironment</c> overload instead.</remarks>
    [AspireExportIgnore(Reason = "Polyglot AppHosts use the internal withEnvironment dispatcher export.")]
    public static IResourceBuilder<T> WithEnvironment<T>(
        this IResourceBuilder<T> builder,
        string name,
        IExpressionValue value)
        where T : IResourceWithEnvironment
    {
        return builder.WithEnvironmentExpressionValue(name, value);
    }

    private static IResourceBuilder<T> WithEnvironmentExpressionValue<T>(
        this IResourceBuilder<T> builder,
        string name,
        IExpressionValue value)
        where T : IResourceWithEnvironment
    {
        return builder.WithEnvironmentValueProvider(name, value);
    }

    private static IResourceBuilder<T> WithEnvironmentValueProvider<T>(
        this IResourceBuilder<T> builder,
        string name,
        object value)
        where T : IResourceWithEnvironment
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(value);

        if (value is IValueWithReferences valueWithReferences)
        {
            WalkAndLinkResourceReferences(builder, valueWithReferences.References);
        }

        return builder.WithEnvironment(context =>
        {
            context.EnvironmentVariables[name] = value;
        });
    }

    /// <summary>
    /// Adds an environment variable to the resource with a value that implements both <see cref="IValueProvider"/> and <see cref="IManifestExpressionProvider"/>.
    /// </summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <typeparam name="TValue">The value type that implements both <see cref="IValueProvider"/> and <see cref="IManifestExpressionProvider"/>.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="name">The name of the environment variable.</param>
    /// <param name="value">The value that provides both runtime values and manifest expressions.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <remarks>This method is not available in polyglot app hosts.</remarks>
    [AspireExportIgnore(Reason = "Uses open generic TValue which is not ATS-compatible.")]
    public static IResourceBuilder<T> WithEnvironment<T, TValue>(this IResourceBuilder<T> builder, string name, TValue value)
        where T : IResourceWithEnvironment
        where TValue : IValueProvider, IManifestExpressionProvider
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(value);

        // Check if the value has resource references and link them
        if (value is IValueWithReferences valueWithReferences)
        {
            WalkAndLinkResourceReferences(builder, valueWithReferences.References);
        }

        return builder.WithEnvironment(context =>
        {
            context.EnvironmentVariables[name] = value;
        });
    }

    /// <summary>
    /// Adds a connection property annotation to the resource being built. Any resource referencing this resource will
    /// get this connection property included in its environment variables.
    /// </summary>
    /// <remarks>Use this method to associate a named connection property with a resource during its
    /// construction. This is typically used to provide connection-related metadata for resources that require
    /// environment-specific configuration.</remarks>
    /// <typeparam name="T">The type of the resource, which must implement IResourceWithEnvironment.</typeparam>
    /// <param name="builder">The resource builder to which the connection property annotation will be added. Cannot be null.</param>
    /// <param name="name">The name of the connection property to annotate. Cannot be null.</param>
    /// <param name="value">The value of the connection property, specified as a reference expression.</param>
    /// <returns>The same resource builder instance with the connection property annotation applied.</returns>
    [AspireExportIgnore(Reason = "Polyglot AppHosts use the internal withConnectionProperty dispatcher export.")]
    public static IResourceBuilder<T> WithConnectionProperty<T>(this IResourceBuilder<T> builder, string name, ReferenceExpression value) where T : IResourceWithConnectionString
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(name);

        return builder.WithAnnotation(new ConnectionPropertyAnnotation(name, value));
    }

    /// <summary>
    /// Adds a connection property annotation to the resource being built. Any resource referencing this resource will
    /// get this connection property included in its environment variables.
    /// </summary>
    /// <typeparam name="T">The type of resource that implements the IResourceWithEnvironment interface.</typeparam>
    /// <param name="builder">The resource builder to which the connection property will be added. Cannot be null.</param>
    /// <param name="name">The name of the connection property to add. Cannot be null.</param>
    /// <param name="value">The value to assign to the connection property.</param>
    /// <returns>The same resource builder instance with the specified connection property annotation applied.</returns>
    [AspireExportIgnore(Reason = "Polyglot AppHosts use the internal withConnectionProperty dispatcher export.")]
    public static IResourceBuilder<T> WithConnectionProperty<T>(this IResourceBuilder<T> builder, string name, string value) where T : IResourceWithConnectionString
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(name);

        return builder.WithAnnotation(new ConnectionPropertyAnnotation(name, ReferenceExpression.Create($"{value}")));
    }

    /// <summary>
    /// Adds a connection property annotation to the resource being built.
    /// </summary>
    /// <typeparam name="T">The type of resource that implements <see cref="IResourceWithConnectionString"/>.</typeparam>
    /// <param name="builder">The resource builder to which the connection property will be added.</param>
    /// <param name="name">The name of the connection property to add.</param>
    /// <param name="value">The value to assign to the connection property, specified as a string or reference expression.</param>
    /// <returns>The same resource builder instance with the specified connection property annotation applied.</returns>
    [AspireExport("withConnectionProperty")]
    internal static IResourceBuilder<T> WithConnectionPropertyExport<T>(
        this IResourceBuilder<T> builder,
        string name,
        [AspireUnion(typeof(string), typeof(ReferenceExpression))] object value) where T : IResourceWithConnectionString
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(value);

        return value switch
        {
            string stringValue => builder.WithConnectionProperty(name, stringValue),
            ReferenceExpression referenceExpression => builder.WithConnectionProperty(name, referenceExpression),
            _ => throw new ArgumentException(
                $"Unsupported connection property type '{value.GetType().Name}'. Expected string or ReferenceExpression.",
                nameof(value))
        };
    }

    /// <summary>
    /// Adds a connection property annotation to the resource being built.
    /// </summary>
    /// <typeparam name="T">The type of resource that implements <see cref="IResourceWithConnectionString"/>.</typeparam>
    /// <param name="builder">The resource builder to which the connection property will be added.</param>
    /// <param name="name">The name of the connection property to add.</param>
    /// <param name="value">The string value to assign to the connection property.</param>
    /// <returns>The same resource builder instance with the specified connection property annotation applied.</returns>
    [AspireExportIgnore(Reason = "Polyglot AppHosts use the unified withConnectionProperty export.")]
    internal static IResourceBuilder<T> WithConnectionPropertyValueExport<T>(
        this IResourceBuilder<T> builder,
        string name,
        string value) where T : IResourceWithConnectionString
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(value);

        return builder.WithConnectionProperty(name, value);
    }

    /// <summary>
    /// Adds arguments to be passed to a resource that supports arguments when it is launched.
    /// </summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="builder">The resource builder for a resource implementing <see cref="IResourceWithArgs"/>.</param>
    /// <param name="args">The arguments to be passed to the resource when it is started.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    [AspireExport]
    public static IResourceBuilder<T> WithArgs<T>(this IResourceBuilder<T> builder, params string[] args) where T : IResourceWithArgs
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(args);

        return builder.WithArgs(context => context.Args.AddRange(args));
    }

    // The exported annotation capabilities below intentionally target IResource (not IResourceBuilder<T>).
    // ATS has no method overloading, so the scanner can only project one capability per (target type,
    // method name) pair. The capability dispatcher can bridge an incoming resource builder handle down to
    // its underlying resource (see PolyglotCapabilityInvocationException.TryConvertHandle), but it cannot
    // bridge a bare resource handle up to a builder. Deferred run-time callbacks (for example, an args or
    // Dockerfile-builder callback) are handed a resource handle, not a builder, so a builder-targeted
    // capability would fail those calls with a TYPE_MISMATCH. Targeting IResource makes the single exported
    // capability usable from both build-time builder handles and run-time resource handles.
    //
    // The builder-targeted overloads are kept as non-exported C# conveniences for ergonomic authoring and
    // chaining; only the IResource overloads carry [AspireExport].

    /// <summary>
    /// Stores a serialized ATS annotation payload on a resource builder, replacing any existing annotation with the same ID.
    /// </summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="annotationId">The stable annotation identifier.</param>
    /// <param name="json">The serialized JSON payload.</param>
    /// <returns>The resource builder.</returns>
    internal static IResourceBuilder<T> WithSerializedAnnotation<T>(this IResourceBuilder<T> builder, string annotationId, string json)
        where T : IResource
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.Resource.WithSerializedAnnotation(annotationId, json);

        return builder;
    }

    /// <summary>
    /// Stores a serialized ATS annotation payload on a resource, replacing any existing annotation with the same ID.
    /// </summary>
    /// <param name="resource">The resource.</param>
    /// <param name="annotationId">The stable annotation identifier.</param>
    /// <param name="json">The serialized JSON payload.</param>
    /// <returns>The resource.</returns>
    /// <ats-returns>The resource.</ats-returns>
    [AspireExport]
    internal static IResource WithSerializedAnnotation(this IResource resource, string annotationId, string json)
    {
        ArgumentNullException.ThrowIfNull(resource);
        ArgumentException.ThrowIfNullOrWhiteSpace(annotationId);
        ArgumentNullException.ThrowIfNull(json);

        RemoveSerializedAnnotation(resource, annotationId);
        resource.Annotations.Add(new AtsAnnotation(annotationId, json));

        return resource;
    }

    /// <summary>
    /// Gets a serialized ATS annotation payload from a resource builder.
    /// </summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="annotationId">The stable annotation identifier.</param>
    /// <returns>The serialized JSON payload.</returns>
    internal static string GetSerializedAnnotation<T>(this IResourceBuilder<T> builder, string annotationId)
        where T : IResource
    {
        ArgumentNullException.ThrowIfNull(builder);

        return GetSerializedAnnotation(builder.Resource, annotationId);
    }

    /// <summary>
    /// Gets a serialized ATS annotation payload from a resource.
    /// </summary>
    /// <param name="resource">The resource.</param>
    /// <param name="annotationId">The stable annotation identifier.</param>
    /// <returns>The serialized JSON payload.</returns>
    [AspireExport]
    internal static string GetSerializedAnnotation(this IResource resource, string annotationId)
    {
        ArgumentNullException.ThrowIfNull(resource);
        ArgumentException.ThrowIfNullOrWhiteSpace(annotationId);

        return TryGetSerializedAnnotation(resource, annotationId)
            ?? throw new InvalidOperationException($"Resource '{resource.Name}' does not contain an annotation with ID '{annotationId}'.");
    }

    /// <summary>
    /// Determines whether a resource builder has a serialized ATS annotation with the specified ID.
    /// </summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="annotationId">The stable annotation identifier.</param>
    /// <returns><see langword="true"/> if the annotation exists; otherwise, <see langword="false"/>.</returns>
    internal static bool HasSerializedAnnotation<T>(this IResourceBuilder<T> builder, string annotationId)
        where T : IResource
    {
        ArgumentNullException.ThrowIfNull(builder);

        return HasSerializedAnnotation(builder.Resource, annotationId);
    }

    /// <summary>
    /// Determines whether a resource has a serialized ATS annotation with the specified ID.
    /// </summary>
    /// <param name="resource">The resource.</param>
    /// <param name="annotationId">The stable annotation identifier.</param>
    /// <returns><see langword="true"/> if the annotation exists; otherwise, <see langword="false"/>.</returns>
    [AspireExport]
    internal static bool HasSerializedAnnotation(this IResource resource, string annotationId)
    {
        ArgumentNullException.ThrowIfNull(resource);
        ArgumentException.ThrowIfNullOrWhiteSpace(annotationId);

        return TryGetSerializedAnnotation(resource, annotationId) is not null;
    }

    /// <summary>
    /// Stores a typed ATS annotation on a resource, serializing the payload declared by <paramref name="definition"/>.
    /// </summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <typeparam name="TData">The annotation payload type.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="definition">The annotation declaration.</param>
    /// <param name="data">The annotation payload.</param>
    /// <returns>The resource builder.</returns>
    internal static IResourceBuilder<T> WithAnnotation<T, TData>(this IResourceBuilder<T> builder, AnnotationDefinition<TData> definition, TData data)
        where T : IResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(data);

        var json = JsonSerializer.Serialize(data, s_annotationJsonOptions);

        return builder.WithSerializedAnnotation(definition.Id, json);
    }

    /// <summary>
    /// Gets a typed ATS annotation from a resource builder, deserializing the payload declared by <paramref name="definition"/>.
    /// </summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <typeparam name="TData">The annotation payload type.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="definition">The annotation declaration.</param>
    /// <returns>The deserialized annotation payload.</returns>
    internal static TData GetAnnotation<T, TData>(this IResourceBuilder<T> builder, AnnotationDefinition<TData> definition)
        where T : IResource
    {
        ArgumentNullException.ThrowIfNull(builder);

        return GetAnnotation(builder.Resource, definition);
    }

    /// <summary>
    /// Gets a typed ATS annotation from a resource, deserializing the payload declared by <paramref name="definition"/>.
    /// </summary>
    /// <typeparam name="TData">The annotation payload type.</typeparam>
    /// <param name="resource">The resource.</param>
    /// <param name="definition">The annotation declaration.</param>
    /// <returns>The deserialized annotation payload.</returns>
    internal static TData GetAnnotation<TData>(this IResource resource, AnnotationDefinition<TData> definition)
    {
        ArgumentNullException.ThrowIfNull(resource);
        ArgumentNullException.ThrowIfNull(definition);

        var json = resource.GetSerializedAnnotation(definition.Id);

        return JsonSerializer.Deserialize<TData>(json, s_annotationJsonOptions)
            ?? throw new InvalidOperationException($"Annotation '{definition.Id}' on resource '{resource.Name}' deserialized to null.");
    }

    /// <summary>
    /// Attempts to get a typed ATS annotation from a resource, deserializing the payload declared by <paramref name="definition"/>.
    /// </summary>
    /// <typeparam name="TData">The annotation payload type.</typeparam>
    /// <param name="resource">The resource.</param>
    /// <param name="definition">The annotation declaration.</param>
    /// <param name="data">When this method returns <see langword="true"/>, the deserialized annotation payload.</param>
    /// <returns><see langword="true"/> if the annotation exists; otherwise, <see langword="false"/>.</returns>
    internal static bool TryGetAnnotation<TData>(this IResource resource, AnnotationDefinition<TData> definition, [NotNullWhen(true)] out TData? data)
    {
        ArgumentNullException.ThrowIfNull(resource);
        ArgumentNullException.ThrowIfNull(definition);

        var json = TryGetSerializedAnnotation(resource, definition.Id);
        if (json is null)
        {
            data = default;
            return false;
        }

        data = JsonSerializer.Deserialize<TData>(json, s_annotationJsonOptions)
            ?? throw new InvalidOperationException($"Annotation '{definition.Id}' on resource '{resource.Name}' deserialized to null.");

        return true;
    }

    /// <summary>
    /// Replaces the arguments to be passed to a resource that supports arguments when it is launched.
    /// </summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="builder">The resource builder for a resource implementing <see cref="IResourceWithArgs"/>.</param>
    /// <param name="args">The arguments to be passed to the resource when it is started.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    [AspireExport]
    internal static IResourceBuilder<T> WithArgsReplace<T>(this IResourceBuilder<T> builder, params string[] args) where T : IResourceWithArgs
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(args);

        return builder.WithArgs(context =>
        {
            context.Args.Clear();
            context.Args.AddRange(args);
        });
    }

    private static string? TryGetSerializedAnnotation(IResource resource, string annotationId)
    {
        return resource.Annotations
            .OfType<AtsAnnotation>()
            .LastOrDefault(annotation => string.Equals(annotation.AnnotationId, annotationId, StringComparison.Ordinal))
            ?.Json;
    }

    private static void RemoveSerializedAnnotation(IResource resource, string annotationId)
    {
        var existingAnnotations = resource.Annotations
            .OfType<AtsAnnotation>()
            .Where(annotation => string.Equals(annotation.AnnotationId, annotationId, StringComparison.Ordinal))
            .ToArray();

        foreach (var annotation in existingAnnotations)
        {
            resource.Annotations.Remove(annotation);
        }
    }

    /// <summary>
    /// Adds arguments to be passed to a resource that supports arguments when it is launched.
    /// </summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="builder">The resource builder for a resource implementing <see cref="IResourceWithArgs"/>.</param>
    /// <param name="args">The arguments to be passed to the resource when it is started.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <remarks>This method is not available in polyglot app hosts. Use the string[] overload instead.</remarks>
    [AspireExportIgnore(Reason = "object[] is not ATS-compatible. String[] overload is exported.")]
    public static IResourceBuilder<T> WithArgs<T>(this IResourceBuilder<T> builder, params object[] args) where T : IResourceWithArgs
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(args);

        WalkAndLinkResourceReferences(builder, args);

        return builder.WithArgs(context => context.Args.AddRange(args));
    }

    /// <summary>
    /// Adds a callback to be executed with a list of command-line arguments when a resource is started.
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <param name="builder">The resource builder for a resource implementing <see cref="IResourceWithArgs"/>.</param>
    /// <param name="callback">A callback that allows for deferred execution for computing arguments. This runs after resources have been allocated by the orchestrator and allows access to other resources to resolve computed data, e.g. connection strings, ports.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    [AspireExport("withArgsCallback")]
    public static IResourceBuilder<T> WithArgs<T>(this IResourceBuilder<T> builder, Action<CommandLineArgsCallbackContext> callback) where T : IResourceWithArgs
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(callback);

        return builder.WithArgs(context =>
        {
            callback(context);
            return Task.CompletedTask;
        });
    }

    /// <summary>
    /// Adds an asynchronous callback to be executed with a list of command-line arguments when a resource is started.
    /// </summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="builder">The resource builder for a resource implementing <see cref="IResourceWithArgs"/>.</param>
    /// <param name="callback">An asynchronous callback that allows for deferred execution for computing arguments. This runs after resources have been allocated by the orchestrator and allows access to other resources to resolve computed data, e.g. connection strings, ports.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    [AspireExportIgnore(Reason = "Polyglot AppHosts use the synchronous Action<> overload via withArgsCallback.")]
    public static IResourceBuilder<T> WithArgs<T>(this IResourceBuilder<T> builder, Func<CommandLineArgsCallbackContext, Task> callback) where T : IResourceWithArgs
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(callback);

        return builder.WithAnnotation(new CommandLineArgsCallbackAnnotation(callback));
    }

    /// <summary>
    /// Registers a callback which is invoked when manifest is generated for the app model.
    /// </summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="callback">Callback method which takes a <see cref="ManifestPublishingContext"/> which can be used to inject JSON into the manifest.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <remarks>This method is not available in polyglot app hosts.</remarks>
    [AspireExportIgnore(Reason = "ManifestPublishingContext exposes Utf8JsonWriter and DistributedApplicationExecutionContext — .NET runtime types not usable from polyglot hosts.")]
    public static IResourceBuilder<T> WithManifestPublishingCallback<T>(this IResourceBuilder<T> builder, Action<ManifestPublishingContext> callback) where T : IResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(callback);

        // You can only ever have one manifest publishing callback, so it must be a replace operation.
        return builder.WithAnnotation(new ManifestPublishingCallbackAnnotation(callback), ResourceAnnotationMutationBehavior.Replace);
    }

    /// <summary>
    /// Registers an async callback which is invoked when manifest is generated for the app model.
    /// </summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="callback">Callback method which takes a <see cref="ManifestPublishingContext"/> which can be used to inject JSON into the manifest.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <remarks>This method is not available in polyglot app hosts.</remarks>
    [AspireExportIgnore(Reason = "ManifestPublishingContext exposes Utf8JsonWriter and DistributedApplicationExecutionContext — .NET runtime types not usable from polyglot hosts.")]
    public static IResourceBuilder<T> WithManifestPublishingCallback<T>(this IResourceBuilder<T> builder, Func<ManifestPublishingContext, Task> callback) where T : IResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(callback);

        // You can only ever have one manifest publishing callback, so it must be a replace operation.
        return builder.WithAnnotation(new ManifestPublishingCallbackAnnotation(callback), ResourceAnnotationMutationBehavior.Replace);
    }

    /// <summary>
    /// Registers a callback which is invoked when a connection string is requested for a resource.
    /// </summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="resource">Resource to which connection string generation is redirected.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <remarks>This method is not available in polyglot app hosts.</remarks>
    [AspireExportIgnore(Reason = "Raw IResourceWithConnectionString interface parameter — not ATS-compatible. ReferenceExpression overload is exported.")]
    public static IResourceBuilder<T> WithConnectionStringRedirection<T>(this IResourceBuilder<T> builder, IResourceWithConnectionString resource) where T : IResourceWithConnectionString
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(resource);

        // You can only ever have one manifest publishing callback, so it must be a replace operation.
        return builder.WithAnnotation(new ConnectionStringRedirectAnnotation(resource), ResourceAnnotationMutationBehavior.Replace);
    }

    private static Action<EnvironmentCallbackContext> CreateEndpointReferenceEnvironmentPopulationCallback(EndpointReferenceAnnotation endpointReferencesAnnotation, string? specificEndpointName = null, string? name = null)
    {
        return (context) =>
        {
            var annotation = endpointReferencesAnnotation;
            var serviceName = name ?? annotation.Resource.Name;

            // Determine what to inject based on the annotation on the destination resource
            context.Resource.TryGetLastAnnotation<ReferenceEnvironmentInjectionAnnotation>(out var injectionAnnotation);
            var flags = injectionAnnotation?.Flags ?? ReferenceEnvironmentInjectionFlags.All;

            // Track per-scheme index for service discovery keys to handle multiple endpoints with the same scheme.
            var schemeIndexTracker = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            foreach (var endpoint in annotation.Resource.GetEndpoints(annotation.ContextNetworkId))
            {
                if (specificEndpointName != null && !string.Equals(endpoint.EndpointName, specificEndpointName, StringComparison.OrdinalIgnoreCase))
                {
                    // Skip this endpoint since it's not the one we want to reference.
                    continue;
                }

                var endpointName = endpoint.EndpointName;
                var isExplicitlyNamed = annotation.EndpointNames.Contains(endpointName);
                var isIncludedByDefault = annotation.UseAllEndpoints && !endpoint.ExcludeReferenceEndpoint;

                if (!isExplicitlyNamed && !isIncludedByDefault)
                {
                    // Skip this endpoint since it's not explicitly named and not a default reference endpoint.
                    continue;
                }

                // Add the endpoint, rewriting localhost to the container host if necessary.

                if (flags.HasFlag(ReferenceEnvironmentInjectionFlags.Endpoints))
                {
                    var serviceKey = name is null ? serviceName.ToUpperInvariant() : name;
                    var encodedEndpointName = EnvironmentVariableNameEncoder.Encode(endpointName);
                    context.EnvironmentVariables[$"{EnvironmentVariableNameEncoder.Encode(serviceKey)}_{encodedEndpointName.ToUpperInvariant()}"] = endpoint;
                }

                if (flags.HasFlag(ReferenceEnvironmentInjectionFlags.ServiceDiscovery))
                {
                    // Use the endpoint's scheme for "http" and "https" endpoint names to handle
                    // TLS upgrades correctly. For all other endpoint names, use the endpoint name
                    // so that .NET service discovery's named endpoint resolution can match them.
                    var schemeKey = endpoint.IsHttpSchemeNamedEndpoint ? endpoint.Scheme : endpointName;
                    if (!schemeIndexTracker.TryGetValue(schemeKey, out var index))
                    {
                        index = 0;
                    }

                    // Find the next unused index for this scheme in case of collisions with other callbacks.
                    var key = $"services__{serviceName}__{schemeKey}__{index}";
                    while (context.EnvironmentVariables.ContainsKey(key))
                    {
                        index++;
                        key = $"services__{serviceName}__{schemeKey}__{index}";
                    }

                    context.EnvironmentVariables[key] = endpoint;
                    schemeIndexTracker[schemeKey] = index + 1;
                }
            }
        };
    }

    /// <summary>
    /// Configures how information is injected into environment variables when the resource references other resources.
    /// </summary>
    /// <typeparam name="TDestination">The destination resource.</typeparam>
    /// <param name="builder">The resource to configure.</param>
    /// <param name="flags">The injection flags determining which reference information is emitted.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <remarks>This method is not available in polyglot app hosts.</remarks>
    [AspireExportIgnore(Reason = "Advanced internal configuration — ReferenceEnvironmentInjectionFlags enum not intentionally part of public ATS surface.")]
    public static IResourceBuilder<TDestination> WithReferenceEnvironment<TDestination>(this IResourceBuilder<TDestination> builder, ReferenceEnvironmentInjectionFlags flags)
        where TDestination : IResourceWithEnvironment
    {
        ArgumentNullException.ThrowIfNull(builder);

        return builder.WithAnnotation(new ReferenceEnvironmentInjectionAnnotation(flags));
    }

    /// <summary>
    /// Configures how information is injected into environment variables when the resource references other resources.
    /// </summary>
    /// <typeparam name="TDestination">The destination resource.</typeparam>
    /// <param name="builder">The resource to configure.</param>
    /// <param name="options">Options controlling which reference information is emitted.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    [AspireExport("withReferenceEnvironment")]
    internal static IResourceBuilder<TDestination> WithReferenceEnvironmentExport<TDestination>(
        this IResourceBuilder<TDestination> builder,
        ReferenceEnvironmentInjectionOptions options)
        where TDestination : IResourceWithEnvironment
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(options);

        return builder.WithReferenceEnvironment(options.ToFlags());
    }

    /// <summary>
    /// Adds a reference to another resource
    /// </summary>
    [AspireExport]
    internal static IResourceBuilder<TDestination> WithReference<TDestination>(
        this IResourceBuilder<TDestination> builder,
        [AspireUnion(typeof(IResourceBuilder<IResource>), typeof(EndpointReference), typeof(string), typeof(Uri))] object source,
        string? connectionName = null,
        bool optional = false,
        string? name = null)
        where TDestination : IResourceWithEnvironment
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(source);

        return source switch
        {
            IResourceBuilder<IResource> resourceBuilder => WithReferenceResource(builder, resourceBuilder, connectionName, optional, name),
            EndpointReference endpointReference when connectionName is null && !optional && name is null => builder.WithReference(endpointReference),
            EndpointReference => throw new InvalidOperationException("Endpoint references do not support connectionName, optional, or name options."),
            Uri uri when connectionName is null && !optional && name is not null => builder.WithReference(name, uri),
            Uri => throw new InvalidOperationException("URI references require the name option and do not support connectionName or optional."),
            string uriString when connectionName is null && !optional && name is not null => builder.WithReference(name, CreateUri(uriString)),
            string => throw new InvalidOperationException("URI references require the name option and do not support connectionName or optional."),
            _ => throw new ArgumentException("Source must be a resource builder, endpoint reference, or URI string.", nameof(source))
        };
    }

    // Preserve the historical dispatcher signature for internal reflection-based tests.
    internal static IResourceBuilder<TDestination> WithReference<TDestination>(
        this IResourceBuilder<TDestination> builder,
        IResourceBuilder<IResource> source,
        string? connectionName = null,
        bool optional = false,
        string? name = null)
        where TDestination : IResourceWithEnvironment
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(source);

        return WithReferenceResource(builder, source, connectionName, optional, name);
    }

    private static IResourceBuilder<TDestination> WithReferenceResource<TDestination>(
        IResourceBuilder<TDestination> builder,
        IResourceBuilder<IResource> source,
        string? connectionName,
        bool optional,
        string? name)
        where TDestination : IResourceWithEnvironment
    {
        if (TryDispatchCustomWithReference(builder, source, connectionName, optional, name, out var customDispatch))
        {
            return customDispatch;
        }

        var connectionStringSource = source as IResourceBuilder<IResourceWithConnectionString>;
        var serviceDiscoverySource = source as IResourceBuilder<IResourceWithServiceDiscovery>;
        var externalServiceSource = source as IResourceBuilder<ExternalServiceResource>;
        var hasConnectionString = source.Resource is IResourceWithConnectionString && connectionStringSource is not null;
        var hasServiceDiscovery = source.Resource is IResourceWithServiceDiscovery && serviceDiscoverySource is not null;
        var hasExternalService = source.Resource is ExternalServiceResource && externalServiceSource is not null;

        if (hasExternalService && (connectionName is not null || name is not null))
        {
            throw new InvalidOperationException("Reference names are not supported for external services.");
        }

        if (name is not null && !hasServiceDiscovery)
        {
            throw new InvalidOperationException("Named service references are only supported for resources with service discovery.");
        }

        if (connectionName is not null && name is not null && !hasConnectionString)
        {
            throw new InvalidOperationException("Specify either connectionName or name for service discovery references, but not both.");
        }

        if (optional && !hasConnectionString)
        {
            throw new InvalidOperationException("Optional references are only supported for connection string resources.");
        }

        var appliedReference = false;

        if (hasConnectionString)
        {
            builder = WithReference(builder, connectionStringSource!, connectionName, optional);
            appliedReference = true;
        }

        if (hasServiceDiscovery)
        {
            var serviceName = hasConnectionString ? name : name ?? connectionName;
            builder = serviceName is null
                ? WithReference(builder, serviceDiscoverySource!)
                : WithReference(builder, serviceDiscoverySource!, serviceName);
            appliedReference = true;
        }

        if (hasExternalService)
        {
            builder = WithReference(builder, externalServiceSource!);
            appliedReference = true;
        }

        if (appliedReference)
        {
            return builder;
        }

        throw new InvalidOperationException($"The resource '{source.Resource.Name}' can't be used with withReference because it doesn't provide a connection string, service discovery, or a custom withReference implementation.");
    }

    private static Uri CreateUri(string uriString)
    {
        if (!Uri.TryCreate(uriString, UriKind.RelativeOrAbsolute, out var uri))
        {
            throw new InvalidOperationException($"The URI '{uriString}' is invalid.");
        }

        return uri;
    }

    private static bool TryDispatchCustomWithReference<TDestination>(
        IResourceBuilder<TDestination> builder,
        IResourceBuilder<IResource> source,
        string? connectionName,
        bool optional,
        string? name,
        [NotNullWhen(true)] out IResourceBuilder<TDestination>? dispatchedBuilder)
        where TDestination : IResourceWithEnvironment
    {
        if (TryDispatchCustomWithReference(builder, source, connectionName, optional, name, typeof(TDestination), out dispatchedBuilder))
        {
            return true;
        }

        return TryDispatchCustomWithReference(builder, source, connectionName, optional, name, source.Resource.GetType(), out dispatchedBuilder);
    }

    private static bool TryDispatchCustomWithReference<TDestination>(
        IResourceBuilder<TDestination> builder,
        IResourceBuilder<IResource> source,
        string? connectionName,
        bool optional,
        string? name,
        Type customType,
        [NotNullWhen(true)] out IResourceBuilder<TDestination>? dispatchedBuilder)
        where TDestination : IResourceWithEnvironment
    {
        var customWithReferenceInterface = customType.GetInterfaces()
            .FirstOrDefault(i => i.IsGenericType
                && i.GetGenericTypeDefinition() == typeof(IResourceWithCustomWithReference<>)
                && i.GetGenericArguments()[0] == customType);

        if (customWithReferenceInterface is null)
        {
            dispatchedBuilder = null;
            return false;
        }

        var dispatchMethod = s_dispatchCustomWithReferenceMethod.MakeGenericMethod(typeof(TDestination), customType);
        dispatchedBuilder = (IResourceBuilder<TDestination>?)dispatchMethod.Invoke(null, [builder, source, connectionName, optional, name]);
        return dispatchedBuilder is not null;
    }

    private static IResourceBuilder<TDestination>? DispatchCustomWithReference<TDestination, TCustom>(
        IResourceBuilder<TDestination> builder,
        IResourceBuilder<IResource> source,
        string? connectionName,
        bool optional,
        string? name)
        where TDestination : IResourceWithEnvironment
        where TCustom : class, IResource, IResourceWithCustomWithReference<TCustom>
    {
        return TCustom.TryWithReference(builder, source, connectionName, optional, name);
    }

    /// <summary>
    /// Injects a connection string as an environment variable from the source resource into the destination resource, using the source resource's name as the connection string name (if not overridden).
    /// The logical connection name is preserved for application configuration. When the source resource does not specify
    /// <see cref="IResourceWithConnectionString.ConnectionStringEnvironmentVariable"/> and the logical name is not portable as an environment-variable suffix,
    /// Aspire emits both the original name and a portable alias that replaces characters unsupported in environment-variable names.
    /// For example, <c>my-db</c> produces <c>ConnectionStrings__my-db</c> and <c>ConnectionStrings__my_db</c> on targets that support both names.
    /// <para>
    /// Each resource defines the format of the connection string value. The
    /// underlying connection string value can be retrieved using <see cref="IResourceWithConnectionString.GetConnectionStringAsync(CancellationToken)"/>.
    /// </para>
    /// <para>
    /// Connection strings are also resolved by the configuration system (appSettings.json in the AppHost project, or environment variables). If a connection string is not found on the resource, the configuration system will be queried for a connection string
    /// using the resource's name.
    /// </para>
    /// </summary>
    /// <typeparam name="TDestination">The destination resource.</typeparam>
    /// <param name="builder">The resource where connection string will be injected.</param>
    /// <param name="source">The resource from which to extract the connection string.</param>
    /// <param name="connectionName">
    /// An override of the source resource's logical connection name. The physical environment-variable names are derived from this value when it is not <see langword="null"/>,
    /// unless the source resource specifies <see cref="IResourceWithConnectionString.ConnectionStringEnvironmentVariable"/>, in which case that explicit physical name is preserved.
    /// </param>
    /// <param name="optional"><see langword="true"/> to allow a missing connection string; <see langword="false"/> to throw an exception if the connection string is not found.</param>
    /// <exception cref="DistributedApplicationException">Throws an exception if the connection string resolves to null. It can be null if the resource has no connection string, and if the configuration has no connection string for the source resource.</exception>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    [AspireExportIgnore(Reason = "Polyglot AppHosts use the internal withReference dispatcher export.")]
    public static IResourceBuilder<TDestination> WithReference<TDestination>(this IResourceBuilder<TDestination> builder, IResourceBuilder<IResourceWithConnectionString> source, string? connectionName = null, bool optional = false)
        where TDestination : IResourceWithEnvironment
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(source);

        var resource = source.Resource;
        connectionName ??= resource.Name;

        builder.WithReferenceRelationship(resource);

        // Determine what to inject based on the annotation on the destination resource
        builder.Resource.TryGetLastAnnotation<ReferenceEnvironmentInjectionAnnotation>(out var injectionAnnotation);
        var flags = injectionAnnotation?.Flags ?? ReferenceEnvironmentInjectionFlags.All;
        var environmentVariableNames = ConnectionStringEnvironmentVariableNames.Create(resource, connectionName);
        ConnectionStringReference? connectionStringReference = null;

        if (flags.HasFlag(ReferenceEnvironmentInjectionFlags.ConnectionString))
        {
            connectionStringReference = new ConnectionStringReference(
                resource,
                optional,
                environmentVariableNames,
                nameof(IResourceWithConnectionString.ConnectionStringExpression),
                connectionStringExpression: null);
        }

        return builder.WithEnvironment(context =>
        {
            if (connectionStringReference is not null)
            {
                ValidateConnectionStringReference(context, connectionStringReference);
                context.EnvironmentVariables[environmentVariableNames.OriginalName] = connectionStringReference;

                if (!string.Equals(environmentVariableNames.OriginalName, environmentVariableNames.PortableName, StringComparison.OrdinalIgnoreCase))
                {
                    context.EnvironmentVariables[environmentVariableNames.PortableName] = connectionStringReference;
                }
            }

            if (flags.HasFlag(ReferenceEnvironmentInjectionFlags.ConnectionProperties))
            {
                var prefix = connectionName switch
                {
                    "" => "",
                    _ => $"{EnvironmentVariableNameEncoder.Encode(connectionName).ToUpperInvariant()}_"
                };

                SplatConnectionProperties(resource, prefix, context);

                if (resource.TryGetAnnotationsOfType<ConnectionPropertyAnnotation>(out var connectionPropertyAnnotations))
                {
                    foreach (var annotation in connectionPropertyAnnotations)
                    {
                        context.EnvironmentVariables[$"{prefix}{annotation.Name.ToUpperInvariant()}"] = annotation.Value;
                    }
                }
            }
        });
    }

    internal static void ValidateConnectionStringReference(EnvironmentCallbackContext context, ConnectionStringReference candidate)
    {
        if (candidate.EnvironmentVariableNames is not { } candidateNames)
        {
            return;
        }

        foreach (var existing in context.EnvironmentVariables.Values.OfType<ConnectionStringReference>())
        {
            if (existing.EnvironmentVariableNames is not { } existingNames ||
                IsEquivalentConnectionStringReference(existing, candidate))
            {
                continue;
            }

            var conflictingName = existingNames.GetPhysicalNames()
                .Intersect(candidateNames.GetPhysicalNames(), StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();

            if (conflictingName is not null)
            {
                throw new DistributedApplicationException(
                    $"Connection-string references '{existingNames.LogicalName}' and " +
                    $"'{candidateNames.LogicalName}' on resource '{context.Resource.Name}' both use " +
                    $"the environment variable '{conflictingName}'. Use unique connectionName values when calling WithReference.");
            }
        }
    }

    private static bool IsEquivalentConnectionStringReference(
        ConnectionStringReference left,
        ConnectionStringReference right)
    {
        return ReferenceEquals(left.Resource, right.Resource) &&
            string.Equals(left.ValueName, right.ValueName, StringComparison.Ordinal) &&
            left.EnvironmentVariableNames == right.EnvironmentVariableNames;
    }

    private static void SplatConnectionProperties(IResourceWithConnectionString resource, string prefix, EnvironmentCallbackContext context)
    {
        ArgumentNullException.ThrowIfNull(resource);

        foreach (var connectionProperty in resource.GetConnectionProperties())
        {
            context.EnvironmentVariables[$"{prefix}{connectionProperty.Key.ToUpperInvariant()}"] = connectionProperty.Value;
        }
    }

    /// <summary>
    /// Retrieves the value of a specified connection property from the resource's connection properties.
    /// </summary>
    /// <remarks>Throws a KeyNotFoundException if the specified key does not exist in the resource's
    /// connection properties.</remarks>
    /// <param name="resource">The resource that provides the connection properties. Cannot be null.</param>
    /// <param name="key">The key of the connection property to retrieve. Cannot be null.</param>
    /// <returns>The value associated with the specified connection property key.</returns>
    [AspireExport]
    public static ReferenceExpression GetConnectionProperty(this IResourceWithConnectionString resource, string key)
    {
        foreach (var connectionProperty in resource.GetConnectionProperties())
        {
            if (string.Equals(connectionProperty.Key, key, StringComparison.OrdinalIgnoreCase))
            {
                return connectionProperty.Value;
            }
        }

        return ReferenceExpression.Empty;
    }

    /// <summary>
    /// Injects service discovery and endpoint information as environment variables from the source resource into the destination resource, using the source resource's name as the service name.
    /// Each non-excluded endpoint (where <see cref="EndpointAnnotation.ExcludeReferenceEndpoint"/> is <c>false</c>) defined on the source resource will be injected using the format defined by
    /// the <see cref="ReferenceEnvironmentInjectionAnnotation"/> on the destination resource, i.e.
    /// either "services__{sourceResourceName}__{endpointScheme}__{endpointIndex}={uriString}" for .NET service discovery, or "{RESOURCE_ENDPOINT}={uri}" for endpoint injection.
    /// </summary>
    /// <typeparam name="TDestination">The destination resource.</typeparam>
    /// <param name="builder">The resource where the service discovery information will be injected.</param>
    /// <param name="source">The resource from which to extract service discovery information.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <remarks>
    /// <para>
    /// All endpoints are included in the default reference set unless explicitly excluded.
    /// Resource authors can opt out individual endpoints by setting <see cref="EndpointAnnotation.ExcludeReferenceEndpoint"/> to <c>true</c>
    /// (for example, using <c>.WithEndpoint("endpointName", e =&gt; e.ExcludeReferenceEndpoint = true)</c>) to exclude them from this method's behavior.
    /// Endpoints that have been excluded (such as management or health check endpoints) can still be referenced explicitly using
    /// <see cref="WithReference{TDestination}(IResourceBuilder{TDestination}, EndpointReference)"/>
    /// with <see cref="ResourceBuilderExtensions.GetEndpoint{T}(IResourceBuilder{T}, string)"/>.
    /// </para>
    /// </remarks>
    [AspireExportIgnore(Reason = "Polyglot AppHosts use the generic withReference export.")]
    public static IResourceBuilder<TDestination> WithReference<TDestination>(this IResourceBuilder<TDestination> builder, IResourceBuilder<IResourceWithServiceDiscovery> source)
        where TDestination : IResourceWithEnvironment
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(source);

        ApplyEndpoints(builder, source.Resource);
        return builder;
    }

    /// <summary>
    /// Injects service discovery and endpoint information as environment variables from the source resource into the destination resource, using the source resource's name as the service name.
    /// Each non-excluded endpoint (where <see cref="EndpointAnnotation.ExcludeReferenceEndpoint"/> is <c>false</c>) defined on the source resource will be injected using the format defined by
    /// the <see cref="ReferenceEnvironmentInjectionAnnotation"/> on the destination resource, i.e.
    /// either "services__{name}__{endpointScheme}__{endpointIndex}={uriString}" for .NET service discovery, or "{name}_{ENDPOINT}={uri}" for endpoint injection.
    /// </summary>
    /// <typeparam name="TDestination">The destination resource.</typeparam>
    /// <param name="builder">The resource where the service discovery information will be injected.</param>
    /// <param name="source">The resource from which to extract service discovery information.</param>
    /// <param name="name">The name of the resource for the environment variable.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <remarks>
    /// <para>
    /// All endpoints are included in the default reference set unless explicitly excluded.
    /// Resource authors can opt out individual endpoints by setting <see cref="EndpointAnnotation.ExcludeReferenceEndpoint"/> to <c>true</c>
    /// (for example, using <c>.WithEndpoint("endpointName", e =&gt; e.ExcludeReferenceEndpoint = true)</c>) to exclude them from this method's behavior.
    /// Endpoints that have been excluded (such as management or health check endpoints) can still be referenced explicitly using
    /// <see cref="WithReference{TDestination}(IResourceBuilder{TDestination}, EndpointReference)"/>
    /// with <see cref="ResourceBuilderExtensions.GetEndpoint{T}(IResourceBuilder{T}, string)"/>.
    /// </para>
    /// </remarks>
    [AspireExportIgnore(Reason = "Polyglot AppHosts use the generic withReference export.")]
    public static IResourceBuilder<TDestination> WithReference<TDestination>(this IResourceBuilder<TDestination> builder, IResourceBuilder<IResourceWithServiceDiscovery> source, string name)
        where TDestination : IResourceWithEnvironment
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(source);

        ApplyEndpoints(builder, source.Resource, endpointName: null, name);
        return builder;
    }

    /// <summary>
    /// Injects service discovery and endpoint information as environment variables from the uri into the destination resource, using the name as the service name.
    /// The uri will be injected using the format defined by the <see cref="ReferenceEnvironmentInjectionAnnotation"/> on the destination resource, i.e.
    /// either "services__{name}__default__0={uri}" for .NET service discovery, or "{name}={uri}" for endpoint injection.
    /// </summary>
    /// <typeparam name="TDestination"></typeparam>
    /// <param name="builder">The resource where the service discovery information will be injected.</param>
    /// <param name="name">The name of the service.</param>
    /// <param name="uri">The uri of the service.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    [AspireExportIgnore(Reason = "Polyglot AppHosts use the generic withReference dispatcher export.")]
    public static IResourceBuilder<TDestination> WithReference<TDestination>(this IResourceBuilder<TDestination> builder, string name, Uri uri)
        where TDestination : IResourceWithEnvironment
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(uri);

        if (!uri.IsAbsoluteUri)
        {
            throw new InvalidOperationException($"The URI for service reference '{name}' is invalid while configuring target resource '{builder.Resource.Name}': it must be absolute.");
        }

        if (!string.IsNullOrEmpty(uri.Fragment))
        {
            throw new InvalidOperationException($"The URI for service reference '{name}' is invalid while configuring target resource '{builder.Resource.Name}': it cannot contain a fragment.");
        }

        if (!string.IsNullOrEmpty(uri.Query))
        {
            throw new InvalidOperationException($"The URI for service reference '{name}' is invalid while configuring target resource '{builder.Resource.Name}': it cannot contain a query string.");
        }

        // Determine what to inject based on the annotation on the destination resource
        builder.Resource.TryGetLastAnnotation<ReferenceEnvironmentInjectionAnnotation>(out var injectionAnnotation);
        var flags = injectionAnnotation?.Flags ?? ReferenceEnvironmentInjectionFlags.All;

        if (flags.HasFlag(ReferenceEnvironmentInjectionFlags.ServiceDiscovery))
        {
            builder.WithEnvironment($"services__{name}__default__0", uri.ToString());
        }

        if (flags.HasFlag(ReferenceEnvironmentInjectionFlags.Endpoints))
        {
            builder.WithEnvironment(EnvironmentVariableNameEncoder.Encode(name), uri.ToString());
        }

        return builder;
    }

    /// <summary>
    /// Injects service discovery information as environment variables from the <see cref="ExternalServiceResource"/> into the destination resource, using the name as the service name.
    /// The uri will be injected using the format "services__{name}__default__0={uri}."
    /// </summary>
    /// <typeparam name="TDestination"></typeparam>
    /// <param name="builder">The resource where the service discovery information will be injected.</param>
    /// <param name="externalService">The external service.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    [AspireExportIgnore(Reason = "Polyglot AppHosts can use the generic withReference dispatcher with an ExternalServiceResource builder.")]
    public static IResourceBuilder<TDestination> WithReference<TDestination>(this IResourceBuilder<TDestination> builder, IResourceBuilder<ExternalServiceResource> externalService)
        where TDestination : IResourceWithEnvironment
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(externalService);

        builder.WithReferenceRelationship(externalService.Resource);

        // Determine what to inject based on the annotation on the destination resource
        builder.Resource.TryGetLastAnnotation<ReferenceEnvironmentInjectionAnnotation>(out var injectionAnnotation);
        var flags = injectionAnnotation?.Flags ?? ReferenceEnvironmentInjectionFlags.All;

        if (externalService.Resource.Uri is { } uri)
        {
            if (flags.HasFlag(ReferenceEnvironmentInjectionFlags.Endpoints))
            {
                var encodedResourceName = EnvironmentVariableNameEncoder.Encode(externalService.Resource.Name);
                builder.WithEnvironment(encodedResourceName.ToUpperInvariant(), uri.ToString());
            }

            if (flags.HasFlag(ReferenceEnvironmentInjectionFlags.ServiceDiscovery))
            {
                var envVarName = $"services__{externalService.Resource.Name}__{uri.Scheme}__0";
                builder.WithEnvironment(envVarName, uri.ToString());
            }
        }
        else if (externalService.Resource.UrlParameter is not null)
        {
            builder.WithEnvironment(async context =>
            {
                string discoveryEnvVarName;
                string endpointEnvVarName;
                var encodedResourceName = EnvironmentVariableNameEncoder.Encode(externalService.Resource.Name);

                if (context.ExecutionContext.IsPublishMode)
                {
                    // In publish mode we can't read the parameter value to get the scheme so use 'default'
                    discoveryEnvVarName = $"services__{externalService.Resource.Name}__default__0";
                    endpointEnvVarName = encodedResourceName.ToUpperInvariant();
                }
                else if (ExternalServiceResource.UrlIsValidForExternalService(await externalService.Resource.UrlParameter.GetValueAsync(new ValueProviderContext { ExecutionContext = context.ExecutionContext, Caller = builder.Resource }, context.CancellationToken).ConfigureAwait(false), out var uri, out var message))
                {
                    discoveryEnvVarName = $"services__{externalService.Resource.Name}__{uri.Scheme}__0";
                    var encodedScheme = EnvironmentVariableNameEncoder.Encode(uri.Scheme);
                    endpointEnvVarName = $"{encodedResourceName.ToUpperInvariant()}_{encodedScheme.ToUpperInvariant()}";
                }
                else
                {
                    throw new DistributedApplicationException($"The URL parameter '{externalService.Resource.UrlParameter.Name}' for source resource '{externalService.Resource.Name}' is invalid while configuring target resource '{builder.Resource.Name}': {message}");
                }

                if (flags.HasFlag(ReferenceEnvironmentInjectionFlags.ServiceDiscovery))
                {
                    context.EnvironmentVariables[discoveryEnvVarName] = externalService.Resource.UrlParameter;
                }

                if (flags.HasFlag(ReferenceEnvironmentInjectionFlags.Endpoints))
                {
                    context.EnvironmentVariables[endpointEnvVarName] = externalService.Resource.UrlParameter;
                }
            });
        }

        return builder;
    }

    /// <summary>
    /// Injects service discovery and endpoint information from the specified endpoint into the project resource using the source resource's name as the service name.
    /// Each endpoint uri will be injected using the format defined by the <see cref="ReferenceEnvironmentInjectionAnnotation"/> on the destination resource, i.e.
    /// either "services__{name}__{endpointScheme}__{endpointIndex}={uriString}" for .NET service discovery, or "{NAME}_{ENDPOINT}={uri}" for endpoint injection.
    /// </summary>
    /// <typeparam name="TDestination">The destination resource.</typeparam>
    /// <param name="builder">The resource where the service discovery information will be injected.</param>
    /// <param name="endpointReference">The endpoint from which to extract the url.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    [AspireExportIgnore(Reason = "Polyglot AppHosts use the generic withReference dispatcher export.")]
    public static IResourceBuilder<TDestination> WithReference<TDestination>(this IResourceBuilder<TDestination> builder, EndpointReference endpointReference)
        where TDestination : IResourceWithEnvironment
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(endpointReference);

        ApplyEndpoints(builder, endpointReference.Resource, endpointReference.EndpointName);
        return builder;
    }

    private static void ApplyEndpoints<T>(this IResourceBuilder<T> builder, IResourceWithEndpoints resourceWithEndpoints, string? endpointName = null, string? name = null)
        where T : IResourceWithEnvironment
    {
        // When adding an endpoint we get to see whether there is an EndpointReferenceAnnotation
        // on the resource, if there is then it means we have already been here before and we can just
        // skip this and note the endpoint that we want to apply to the environment in the future
        // in a single pass. There is one EndpointReferenceAnnotation per endpoint source.
        var endpointReferenceAnnotation = builder.Resource.Annotations
            .OfType<EndpointReferenceAnnotation>()
            .Where(sra => sra.Resource == resourceWithEndpoints)
            .SingleOrDefault();

        if (endpointReferenceAnnotation == null)
        {
            endpointReferenceAnnotation = new EndpointReferenceAnnotation(resourceWithEndpoints);
            if (builder.Resource.IsContainer())
            {
                endpointReferenceAnnotation.ContextNetworkId = KnownNetworkIdentifiers.DefaultAspireContainerNetwork;
            }
            builder.WithAnnotation(endpointReferenceAnnotation);

            var callback = CreateEndpointReferenceEnvironmentPopulationCallback(endpointReferenceAnnotation, null, name);
            builder.WithEnvironment(callback);
        }

        // If no specific endpoint name is specified, go and add all the endpoints.
        if (endpointName == null)
        {
            endpointReferenceAnnotation.UseAllEndpoints = true;
        }
        else
        {
            endpointReferenceAnnotation.EndpointNames.Add(endpointName);
        }

        builder.WithReferenceRelationship(resourceWithEndpoints);
    }

    /// <summary>
    /// Changes an existing endpoint or creates a new endpoint if it doesn't exist and invokes callback to modify the defaults.
    /// </summary>
    /// <param name="builder">Resource builder for resource with endpoints.</param>
    /// <param name="endpointName">Name of endpoint to change.</param>
    /// <param name="callback">Callback that modifies the endpoint.</param>
    /// <param name="createIfNotExists">Create endpoint if it does not exist.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <remarks>
    /// <para>
    /// The <see cref="WithEndpoint{T}(IResourceBuilder{T}, string, Action{EndpointAnnotation}, bool)"/> method allows
    /// developers to mutate any aspect of an endpoint annotation. Note that changing one value does not automatically change
    /// other values to compatible/consistent values. For example setting the <see cref="EndpointAnnotation.Protocol"/> property
    /// of the endpoint annotation in the callback will not automatically change the <see cref="EndpointAnnotation.UriScheme"/>.
    /// All values should be set in the callback if the defaults are not acceptable.
    /// </para>
    /// <example>
    /// Configure an endpoint to use UDP.
    /// <code lang="C#">
    /// var builder = DistributedApplication.Create(args);
    /// var container = builder.AddContainer("mycontainer", "myimage")
    ///                        .WithEndpoint("myendpoint", e => {
    ///                          e.Port = 9998;
    ///                          e.TargetPort = 9999;
    ///                          e.Protocol = ProtocolType.Udp;
    ///                          e.UriScheme = "udp";
    ///                        });
    /// </code>
    /// </example>
    /// <para>This method is not available in polyglot app hosts. Use the callback-based endpoint mutation export instead.</para>
    /// </remarks>
    [AspireExportIgnore(Reason = "Polyglot AppHosts use the internal withEndpointCallback export, which exposes EndpointUpdateContext instead of EndpointAnnotation.")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("ApiDesign", "RS0026:Do not add multiple public overloads with optional parameters", Justification = "<Pending>")]
    public static IResourceBuilder<T> WithEndpoint<T>(this IResourceBuilder<T> builder, [EndpointName] string endpointName, Action<EndpointAnnotation> callback, bool createIfNotExists = true) where T : IResourceWithEndpoints
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(endpointName);
        ArgumentNullException.ThrowIfNull(callback);

        var endpoint = builder.Resource.Annotations
            .OfType<EndpointAnnotation>()
            .SingleOrDefault(ea => string.Equals(ea.Name, endpointName, StringComparisons.EndpointAnnotationName));

        if (endpoint != null)
        {
            callback(endpoint);
        }

        if (endpoint == null && createIfNotExists)
        {
            // Endpoints for a Container will be consumed from localhost network by default, but the same EndpointAnnotation
            // can also be resolved in the context of container-to-container communication by using the target port
            // and the container name as the host. This is why we only set the context network to localhost,
            // for both container and non-container resources.
            endpoint = new EndpointAnnotation(ProtocolType.Tcp, name: endpointName, networkId: KnownNetworkIdentifiers.LocalhostNetwork);
            callback(endpoint);
            builder.Resource.Annotations.Add(endpoint);
        }
        else if (endpoint == null && !createIfNotExists)
        {
            return builder;
        }

        return builder;
    }

    /// <summary>
    /// Updates a named endpoint via callback
    /// </summary>
    [AspireExport(RunSyncOnBackgroundThread = true)]
    internal static IResourceBuilder<T> WithEndpointCallback<T>(this IResourceBuilder<T> builder, [EndpointName] string endpointName, Action<EndpointUpdateContext> callback, bool createIfNotExists = true) where T : IResourceWithEndpoints
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(endpointName);
        ArgumentNullException.ThrowIfNull(callback);

        return builder.WithEndpoint(endpointName, endpoint => callback(new EndpointUpdateContext(endpoint)), createIfNotExists);
    }

    /// <summary>
    /// Updates an HTTP endpoint via callback
    /// </summary>
    [AspireExport(RunSyncOnBackgroundThread = true)]
    internal static IResourceBuilder<T> WithHttpEndpointCallback<T>(this IResourceBuilder<T> builder, Action<EndpointUpdateContext> callback, [EndpointName] string? name = null, bool createIfNotExists = true) where T : IResourceWithEndpoints
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(callback);

        return builder.WithWellKnownEndpointCallback(callback, name ?? "http", createIfNotExists, static (resourceBuilder, endpointName) => resourceBuilder.WithHttpEndpoint(name: endpointName));
    }

    /// <summary>
    /// Updates an HTTPS endpoint via callback
    /// </summary>
    [AspireExport(RunSyncOnBackgroundThread = true)]
    internal static IResourceBuilder<T> WithHttpsEndpointCallback<T>(this IResourceBuilder<T> builder, Action<EndpointUpdateContext> callback, [EndpointName] string? name = null, bool createIfNotExists = true) where T : IResourceWithEndpoints
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(callback);

        return builder.WithWellKnownEndpointCallback(callback, name ?? "https", createIfNotExists, static (resourceBuilder, endpointName) => resourceBuilder.WithHttpsEndpoint(name: endpointName));
    }

    private static IResourceBuilder<T> WithWellKnownEndpointCallback<T>(this IResourceBuilder<T> builder, Action<EndpointUpdateContext> callback, string endpointName, bool createIfNotExists, Action<IResourceBuilder<T>, string> createEndpoint) where T : IResourceWithEndpoints
    {
        if (createIfNotExists &&
            !builder.Resource.Annotations.OfType<EndpointAnnotation>().Any(endpoint => string.Equals(endpoint.Name, endpointName, StringComparisons.EndpointAnnotationName)))
        {
            createEndpoint(builder, endpointName);
        }

        return builder.WithEndpoint(endpointName, endpoint => callback(new EndpointUpdateContext(endpoint)), createIfNotExists: false);
    }

    /// <summary>
    /// Exposes an endpoint on a resource. A reference to this endpoint can be retrieved using <see cref="ResourceBuilderExtensions.GetEndpoint{T}(IResourceBuilder{T}, string, NetworkIdentifier)"/>.
    /// The endpoint name will be the scheme name if not specified.
    /// </summary>
    /// <ats-summary>Adds a network endpoint</ats-summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="targetPort">This is the port the resource is listening on. If the endpoint is used for the container, it is the container port.</param>
    /// <param name="port">An optional port. This is the port that will be given to other resource to communicate with this resource.</param>
    /// <param name="scheme">An optional scheme e.g. (http/https). Defaults to the <paramref name="protocol"/> argument if it is defined or "tcp" otherwise.</param>
    /// <param name="name">An optional name of the endpoint. Defaults to the scheme name if not specified.</param>
    /// <param name="env">An optional name of the environment variable that will be used to inject the <paramref name="targetPort"/>. If the target port is null one will be dynamically generated and assigned to the environment variable.</param>
    /// <param name="isExternal">Indicates that this endpoint should be exposed externally at publish time.</param>
    /// <param name="protocol">Network protocol: TCP or UDP are supported today, others possibly in future.</param>
    /// <param name="isProxied">Specifies if the endpoint will be proxied by DCP. Defaults to <see langword="null"/>.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <exception cref="DistributedApplicationException">Throws an exception if an endpoint with the same name already exists on the specified resource.</exception>
    [AspireExport]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("ApiDesign", "RS0026:Do not add multiple public overloads with optional parameters", Justification = "<Pending>")]
    public static IResourceBuilder<T> WithEndpoint<T>(this IResourceBuilder<T> builder, int? port = null, int? targetPort = null, string? scheme = null, [EndpointName] string? name = null, string? env = null, bool? isProxied = null, bool? isExternal = null, ProtocolType? protocol = null) where T : IResourceWithEndpoints
    {
        ArgumentNullException.ThrowIfNull(builder);

        // Resolve the endpoint name using the same logic as EndpointAnnotation:
        // name ?? scheme ?? protocol.ToString().ToLowerInvariant()
        var resolvedScheme = scheme ?? (protocol ?? ProtocolType.Tcp).ToString().ToLowerInvariant();
        var resolvedName = name ?? resolvedScheme;

        var existing = builder.Resource.Annotations.OfType<EndpointAnnotation>()
            .FirstOrDefault(sb => string.Equals(sb.Name, resolvedName, StringComparisons.EndpointAnnotationName));

        if (existing is not null)
        {
            // Update the existing endpoint — null values mean "don't change"
            if (port is not null)
            {
                existing.Port = port;
            }
            if (targetPort is not null)
            {
                existing.TargetPort = targetPort;
            }
            if (isExternal is not null)
            {
                existing.IsExternal = isExternal.Value;
            }

            if (isProxied is not null)
            {
                existing.IsExplicitlyProxied = isProxied;
            }

            ConfigureEndpointEnvironmentVariable(builder, existing, env);

            return builder;
        }

        // Endpoints for a Container will be consumed from localhost network by default, but the same EndpointAnnotation
        // can also be resolved in the context of container-to-container communication by using the target port
        // and the container name as the host. This is why we only set the context network to localhost,
        // for both container and non-container resources.
        var annotation = new EndpointAnnotation(
            protocol: protocol ?? ProtocolType.Tcp,
            uriScheme: scheme,
            name: name,
            port: port,
            targetPort: targetPort,
            isExternal: isExternal,
            isProxied: isProxied,
            networkId: KnownNetworkIdentifiers.LocalhostNetwork);

        ConfigureEndpointEnvironmentVariable(builder, annotation, env);

        return builder.WithAnnotation(annotation);
    }

    /// <summary>
    /// Exposes an endpoint on a resource. A reference to this endpoint can be retrieved using <see cref="ResourceBuilderExtensions.GetEndpoint{T}(IResourceBuilder{T}, string, NetworkIdentifier)"/>.
    /// </summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="targetPort">This is the port the resource is listening on. If the endpoint is used for the container, it is the container port.</param>
    /// <param name="port">An optional port. This is the port that will be given to other resource to communicate with this resource.</param>
    /// <param name="scheme">An optional scheme e.g. (http/https). Defaults to the <paramref name="protocol"/> argument if it is defined or "tcp" otherwise.</param>
    /// <param name="name">An optional name of the endpoint. Defaults to the scheme name if not specified.</param>
    /// <param name="env">An optional name of the environment variable that will be used to inject the <paramref name="targetPort"/>. If the target port is null one will be dynamically generated and assigned to the environment variable.</param>
    /// <param name="isExternal">Indicates that this endpoint should be exposed externally at publish time.</param>
    /// <param name="protocol">Network protocol: TCP or UDP are supported today, others possibly in future.</param>
    /// <param name="isProxied">Specifies if the endpoint will be proxied by DCP.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <exception cref="DistributedApplicationException">Throws an exception if an endpoint with the same name already exists on the specified resource.</exception>
    /// <remarks>
    /// This overload preserves binary compatibility for callers compiled against the previous <see langword="bool"/> <paramref name="isProxied"/> signature.
    /// New source that omits <paramref name="isProxied"/> binds to the nullable overload where omission is represented as <see langword="null"/>.
    /// </remarks>
    [AspireExportIgnore(Reason = "Binary compatibility shim for the nullable isProxied overload.")]
    public static IResourceBuilder<T> WithEndpoint<T>(this IResourceBuilder<T> builder, int? port, int? targetPort, string? scheme, [EndpointName] string? name, string? env, bool isProxied, bool? isExternal, ProtocolType? protocol) where T : IResourceWithEndpoints
    {
        return WithEndpoint(builder, port, targetPort, scheme, name, env, (bool?)isProxied, isExternal, protocol);
    }

    /// <summary>
    /// Configures the environment variable callback for an endpoint's target port.
    /// If a callback already exists (from a prior call), the annotation's
    /// <see cref="EndpointAnnotation.TargetPortEnvironmentVariable"/> is updated
    /// and the existing callback will pick up the new name at evaluation time.
    /// </summary>
    private static void ConfigureEndpointEnvironmentVariable<T>(IResourceBuilder<T> builder, EndpointAnnotation endpointAnnotation, string? env) where T : IResourceWithEndpoints
    {
        if (env is null || builder.Resource is not IResourceWithEndpoints resourceWithEndpoints || builder.Resource is not IResourceWithEnvironment)
        {
            return;
        }

        var previousEnv = endpointAnnotation.TargetPortEnvironmentVariable;
        endpointAnnotation.TargetPortEnvironmentVariable = env;

        // Only add a new callback if there wasn't one before. When there was a
        // previous env, the existing callback already captures the annotation and
        // reads TargetPortEnvironmentVariable at evaluation time.
        if (previousEnv is not null)
        {
            return;
        }

        var endpointReference = new EndpointReference(resourceWithEndpoints, endpointAnnotation, KnownNetworkIdentifiers.LocalhostNetwork);

        builder.WithAnnotation(new EnvironmentCallbackAnnotation(context =>
        {
            context.EnvironmentVariables[endpointAnnotation.TargetPortEnvironmentVariable!] = endpointReference.Property(EndpointProperty.TargetPort);
        }));
    }

    /// <summary>
    /// Set whether a resource can use proxied endpoints or whether they should be disabled for all endpoints belonging to the resource.
    /// If set to <c>false</c>, endpoints belonging to the resource will ignore the configured proxy settings and run proxy-less.
    /// </summary>
    /// <param name="builder">The resource builder.</param>
    /// <param name="proxyEnabled">Should endpoints for the resource support using a proxy?</param>
    /// <returns>The resource builder.</returns>
    /// <remarks>
    /// This method is intended to support scenarios with persistent lifetime resources where it is desirable for the resource to be accessible over the same
    /// port whether the Aspire application is running or not. Proxied endpoints bind ports that are only accessible while the Aspire application is running.
    /// The user needs to be careful to ensure that endpoints are using unique ports when disabling proxy support as by default for proxy-less
    /// endpoints, Aspire will allocate the target port as the host port, which will increase the chance of port conflicts.
    /// </remarks>
    [AspireExport]
    public static IResourceBuilder<IResourceWithEndpoints> WithEndpointProxySupport(this IResourceBuilder<IResourceWithEndpoints> builder, bool proxyEnabled)
    {
        return SetEndpointProxySupport(builder, proxyEnabled);
    }

    internal static IResourceBuilder<T> SetEndpointProxySupport<T>(IResourceBuilder<T> builder, bool proxyEnabled) where T : IResourceWithEndpoints
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.WithAnnotation(new ProxySupportAnnotation { ProxyEnabled = proxyEnabled }, ResourceAnnotationMutationBehavior.Replace);

        return builder;
    }

    /// <summary>
    /// Exposes an endpoint on a resource. This endpoint reference can be retrieved using <see cref="ResourceBuilderExtensions.GetEndpoint{T}(IResourceBuilder{T}, string, NetworkIdentifier)"/>.
    /// The endpoint name will be the scheme name if not specified.
    /// </summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="targetPort">This is the port the resource is listening on. If the endpoint is used for the container, it is the container port.</param>
    /// <param name="port">An optional port. This is the port that will be given to other resource to communicate with this resource.</param>
    /// <param name="scheme">An optional scheme e.g. (http/https). Defaults to "tcp" if not specified.</param>
    /// <param name="name">An optional name of the endpoint. Defaults to the scheme name if not specified.</param>
    /// <param name="env">An optional name of the environment variable that will be used to inject the <paramref name="targetPort"/>. If the target port is null one will be dynamically generated and assigned to the environment variable.</param>
    /// <param name="isExternal">Indicates that this endpoint should be exposed externally at publish time.</param>
    /// <param name="isProxied">Specifies if the endpoint will be proxied by DCP. Defaults to <see langword="null"/>.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <exception cref="DistributedApplicationException">Throws an exception if an endpoint with the same name already exists on the specified resource.</exception>
    /// <remarks>
    /// <para>This method is not available in polyglot app hosts. Use the overload with ProtocolType parameter instead.</para>
    /// <para>If an endpoint with the same name already exists, the existing endpoint is updated with any non-null parameter values.</para>
    /// </remarks>
    [AspireExportIgnore(Reason = "Subset of the full WithEndpoint overload which is already exported.")]
    public static IResourceBuilder<T> WithEndpoint<T>(this IResourceBuilder<T> builder, int? port, int? targetPort, string? scheme, [EndpointName] string? name, string? env, bool? isProxied, bool? isExternal) where T : IResourceWithEndpoints
    {
        return WithEndpoint(builder, port, targetPort, scheme, name, env, isProxied, isExternal, protocol: null);
    }

    /// <summary>
    /// Exposes an endpoint on a resource. This endpoint reference can be retrieved using <see cref="ResourceBuilderExtensions.GetEndpoint{T}(IResourceBuilder{T}, string, NetworkIdentifier)"/>.
    /// The endpoint name will be the scheme name if not specified.
    /// </summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="targetPort">This is the port the resource is listening on. If the endpoint is used for the container, it is the container port.</param>
    /// <param name="port">An optional port. This is the port that will be given to other resource to communicate with this resource.</param>
    /// <param name="scheme">An optional scheme e.g. (http/https). Defaults to "tcp" if not specified.</param>
    /// <param name="name">An optional name of the endpoint. Defaults to the scheme name if not specified.</param>
    /// <param name="env">An optional name of the environment variable that will be used to inject the <paramref name="targetPort"/>. If the target port is null one will be dynamically generated and assigned to the environment variable.</param>
    /// <param name="isExternal">Indicates that this endpoint should be exposed externally at publish time.</param>
    /// <param name="isProxied">Specifies if the endpoint will be proxied by DCP.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <exception cref="DistributedApplicationException">Throws an exception if an endpoint with the same name already exists on the specified resource.</exception>
    /// <remarks>
    /// This overload preserves binary compatibility for callers compiled against the previous <see langword="bool"/> <paramref name="isProxied"/> signature.
    /// New source that omits <paramref name="isProxied"/> binds to the nullable overload where omission is represented as <see langword="null"/>.
    /// </remarks>
    [AspireExportIgnore(Reason = "Binary compatibility shim for the nullable isProxied overload.")]
    public static IResourceBuilder<T> WithEndpoint<T>(this IResourceBuilder<T> builder, int? port, int? targetPort, string? scheme, [EndpointName] string? name, string? env, bool isProxied, bool? isExternal) where T : IResourceWithEndpoints
    {
        return WithEndpoint(builder, port, targetPort, scheme, name, env, (bool?)isProxied, isExternal, protocol: null);
    }

    /// <summary>
    /// Exposes an HTTP endpoint on a resource, or updates the existing HTTP endpoint if one with the same name already exists.
    /// This endpoint reference can be retrieved using <see cref="ResourceBuilderExtensions.GetEndpoint{T}(IResourceBuilder{T}, string, NetworkIdentifier)"/>.
    /// The endpoint name will be "http" if not specified.
    /// </summary>
    /// <ats-summary>Adds an HTTP endpoint</ats-summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="targetPort">This is the port the resource is listening on. If the endpoint is used for the container, it is the container port.</param>
    /// <param name="port">An optional port. This is the port that will be given to other resource to communicate with this resource.</param>
    /// <param name="name">An optional name of the endpoint. Defaults to "http" if not specified.</param>
    /// <param name="env">An optional name of the environment variable to inject.</param>
    /// <param name="isProxied">Specifies if the endpoint will be proxied by DCP. Defaults to <see langword="null"/>.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <remarks>
    /// If an endpoint with the same name already exists on the resource, the existing endpoint is updated
    /// with any non-null parameter values. Parameters left as <see langword="null"/> will not modify the existing endpoint's values.
    /// </remarks>
    [AspireExport]
    public static IResourceBuilder<T> WithHttpEndpoint<T>(this IResourceBuilder<T> builder, int? port = null, int? targetPort = null, [EndpointName] string? name = null, string? env = null, bool? isProxied = null) where T : IResourceWithEndpoints
    {
        ArgumentNullException.ThrowIfNull(builder);

        return builder.WithEndpoint(targetPort: targetPort, port: port, scheme: "http", name: name, env: env, isProxied: isProxied);
    }

    /// <summary>
    /// Exposes an HTTP endpoint on a resource, or updates the existing HTTP endpoint if one with the same name already exists.
    /// </summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="targetPort">This is the port the resource is listening on. If the endpoint is used for the container, it is the container port.</param>
    /// <param name="port">An optional port. This is the port that will be given to other resource to communicate with this resource.</param>
    /// <param name="name">An optional name of the endpoint. Defaults to "http" if not specified.</param>
    /// <param name="env">An optional name of the environment variable to inject.</param>
    /// <param name="isProxied">Specifies if the endpoint will be proxied by DCP.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <remarks>
    /// This overload preserves binary compatibility for callers compiled against the previous <see langword="bool"/> <paramref name="isProxied"/> signature.
    /// New source that omits <paramref name="isProxied"/> binds to the nullable overload where omission is represented as <see langword="null"/>.
    /// </remarks>
    [AspireExportIgnore(Reason = "Binary compatibility shim for the nullable isProxied overload.")]
    public static IResourceBuilder<T> WithHttpEndpoint<T>(this IResourceBuilder<T> builder, int? port, int? targetPort, [EndpointName] string? name, string? env, bool isProxied) where T : IResourceWithEndpoints
    {
        return WithHttpEndpoint(builder, port, targetPort, name, env, (bool?)isProxied);
    }

    /// <summary>
    /// Exposes an HTTPS endpoint on a resource, or updates the existing HTTPS endpoint if one with the same name already exists.
    /// This endpoint reference can be retrieved using <see cref="ResourceBuilderExtensions.GetEndpoint{T}(IResourceBuilder{T}, string, NetworkIdentifier)"/>.
    /// The endpoint name will be "https" if not specified.
    /// </summary>
    /// <ats-summary>Adds an HTTPS endpoint</ats-summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="targetPort">This is the port the resource is listening on. If the endpoint is used for the container, it is the container port.</param>
    /// <param name="port">An optional host port.</param>
    /// <param name="name">An optional name of the endpoint. Defaults to "https" if not specified.</param>
    /// <param name="env">An optional name of the environment variable to inject.</param>
    /// <param name="isProxied">Specifies if the endpoint will be proxied by DCP. Defaults to <see langword="null"/>.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <remarks>
    /// If an endpoint with the same name already exists on the resource, the existing endpoint is updated
    /// with any non-null parameter values. Parameters left as <see langword="null"/> will not modify the existing endpoint's values.
    /// </remarks>
    [AspireExport]
    public static IResourceBuilder<T> WithHttpsEndpoint<T>(this IResourceBuilder<T> builder, int? port = null, int? targetPort = null, [EndpointName] string? name = null, string? env = null, bool? isProxied = null) where T : IResourceWithEndpoints
    {
        ArgumentNullException.ThrowIfNull(builder);

        return builder.WithEndpoint(targetPort: targetPort, port: port, scheme: "https", name: name, env: env, isProxied: isProxied);
    }

    /// <summary>
    /// Exposes an HTTPS endpoint on a resource, or updates the existing HTTPS endpoint if one with the same name already exists.
    /// </summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="targetPort">This is the port the resource is listening on. If the endpoint is used for the container, it is the container port.</param>
    /// <param name="port">An optional host port.</param>
    /// <param name="name">An optional name of the endpoint. Defaults to "https" if not specified.</param>
    /// <param name="env">An optional name of the environment variable to inject.</param>
    /// <param name="isProxied">Specifies if the endpoint will be proxied by DCP.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <remarks>
    /// This overload preserves binary compatibility for callers compiled against the previous <see langword="bool"/> <paramref name="isProxied"/> signature.
    /// New source that omits <paramref name="isProxied"/> binds to the nullable overload where omission is represented as <see langword="null"/>.
    /// </remarks>
    [AspireExportIgnore(Reason = "Binary compatibility shim for the nullable isProxied overload.")]
    public static IResourceBuilder<T> WithHttpsEndpoint<T>(this IResourceBuilder<T> builder, int? port, int? targetPort, [EndpointName] string? name, string? env, bool isProxied) where T : IResourceWithEndpoints
    {
        return WithHttpsEndpoint(builder, port, targetPort, name, env, (bool?)isProxied);
    }

    /// <summary>
    /// Marks existing http or https endpoints on a resource as external.
    /// </summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    [AspireExport]
    public static IResourceBuilder<T> WithExternalHttpEndpoints<T>(this IResourceBuilder<T> builder) where T : IResourceWithEndpoints
    {
        ArgumentNullException.ThrowIfNull(builder);

        if (!builder.Resource.TryGetAnnotationsOfType<EndpointAnnotation>(out var endpoints))
        {
            return builder;
        }

        foreach (var endpoint in endpoints)
        {
            if (endpoint.UriScheme == "http" || endpoint.UriScheme == "https")
            {
                endpoint.IsExternal = true;
            }
        }

        return builder;
    }

    /// <summary>
    /// Gets an <see cref="EndpointReference"/> by name from the resource. These endpoints are declared either using <see cref="WithEndpoint{T}(IResourceBuilder{T}, int?, int?, string?, string?, string?, bool?, bool?, ProtocolType?)"/> or by launch settings (for project resources).
    /// The <see cref="EndpointReference"/> can be used to resolve the address of the endpoint in <see cref="WithEnvironment{T}(IResourceBuilder{T}, Action{EnvironmentCallbackContext})"/>.
    /// </summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="builder">The the resource builder.</param>
    /// <param name="name">The name of the endpoint.</param>
    /// <param name="contextNetworkId">The network context in which to resolve the endpoint. If null, localhost (loopback) network context will be used.</param>
    /// <returns>An <see cref="EndpointReference"/> that can be used to resolve the address of the endpoint after resource allocation has occurred.</returns>
    /// <remarks>This method is not available in polyglot app hosts. Use the overload without NetworkIdentifier instead.</remarks>
    [AspireExportIgnore(Reason = "NetworkIdentifier is not ATS-compatible.")]
    public static EndpointReference GetEndpoint<T>(this IResourceBuilder<T> builder, [EndpointName] string name, NetworkIdentifier contextNetworkId) where T : IResourceWithEndpoints
    {
        ArgumentNullException.ThrowIfNull(builder);

        return builder.Resource.GetEndpoint(name, contextNetworkId);
    }

    /// <summary>
    /// Gets an <see cref="EndpointReference"/> by name from the resource. These endpoints are declared either using <see cref="WithEndpoint{T}(IResourceBuilder{T}, int?, int?, string?, string?, string?, bool?, bool?, ProtocolType?)"/> or by launch settings (for project resources).
    /// The <see cref="EndpointReference"/> can be used to resolve the address of the endpoint in <see cref="WithEnvironment{T}(IResourceBuilder{T}, Action{EnvironmentCallbackContext})"/>.
    /// </summary>
    /// <ats-summary>Gets an endpoint reference</ats-summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="builder">The the resource builder.</param>
    /// <param name="name">The name of the endpoint.</param>
    /// <returns>An <see cref="EndpointReference"/> that can be used to resolve the address of the endpoint after resource allocation has occurred.</returns>
    [AspireExport]
    public static EndpointReference GetEndpoint<T>(this IResourceBuilder<T> builder, [EndpointName] string name) where T : IResourceWithEndpoints
    {
        ArgumentNullException.ThrowIfNull(builder);

        return builder.Resource.GetEndpoint(name);
    }

    /// <summary>
    /// Configures a resource to mark all endpoints' transport as HTTP/2. This is useful for HTTP/2 services that need prior knowledge.
    /// </summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    [AspireExport]
    public static IResourceBuilder<T> AsHttp2Service<T>(this IResourceBuilder<T> builder) where T : IResourceWithEndpoints
    {
        ArgumentNullException.ThrowIfNull(builder);

        return builder.WithAnnotation(new Http2ServiceAnnotation());
    }

    /// <summary>
    /// Registers a callback to customize the URLs displayed for the resource.
    /// </summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="builder">The builder for the resource.</param>
    /// <param name="callback">The callback that will customize URLs for the resource.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <remarks>
    /// <para>
    /// The callback will be executed after endpoints have been allocated for this resource and before
    /// <see cref="ResourceEndpointsAllocatedEvent"/> handlers run.<br/>
    /// This allows you to modify any URLs for the resource, including adding, modifying, or even deletion.<br/>
    /// Note that any endpoints on the resource will automatically get a corresponding URL added for them.
    /// </para>
    /// <para>
    /// Final origins associated with the resource's own endpoints are exposed through <see cref="EndpointReference.BrowserOrigins"/>.
    /// Preferred browser values follow display ordering; origin collections deduplicate scheme, host, and port.
    /// Browser references are finalized after these callbacks. Resolving unfinished browser references from a URL callback
    /// throws <see cref="InvalidOperationException"/> rather than waiting; already-finalized browser references remain available.
    /// </para>
    /// <example>
    /// Update all displayed URLs to have display text:
    /// <code lang="C#">
    /// var frontend = builder.AddDotnetProject("frontend", "../Frontend/Frontend.csproj")
    ///                       .WithUrls(c =>
    ///                       {
    ///                           foreach (var url in c.Urls)
    ///                           {
    ///                               if (string.IsNullOrEmpty(url.DisplayText))
    ///                               {
    ///                                   url.DisplayText = "frontend";
    ///                               }
    ///                           }
    ///                       });
    /// </code>
    /// </example>
    /// <example>
    /// Update endpoint URLs to use a custom host name based on the resource name:
    /// <code lang="C#">
    /// var frontend = builder.AddDotnetProject("frontend", "../Frontend/Frontend.csproj")
    ///                       .WithUrls(c =>
    ///                       {
    ///                           foreach (var url in c.Urls)
    ///                           {
    ///                               if (url.Endpoint is not null)
    ///                               {
    ///                                   var uri = new UriBuilder(url.Url) { Host = $"{c.Resource.Name}.localhost" };
    ///                                   url.Url = uri.ToString();
    ///                               }
    ///                           }
    ///                       });
    /// </code>
    /// </example>
    /// </remarks>
    /// <ats-remarks />
    [AspireExport]
    public static IResourceBuilder<T> WithUrls<T>(this IResourceBuilder<T> builder, Action<ResourceUrlsCallbackContext> callback)
        where T : IResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(callback);

        return builder.WithAnnotation(new ResourceUrlsCallbackAnnotation(callback));
    }

    /// <summary>
    /// Registers an async callback to customize the URLs displayed for the resource.
    /// </summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="builder">The builder for the resource.</param>
    /// <param name="callback">The async callback that will customize URLs for the resource.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <remarks>
    /// <para>
    /// The callback will be executed after endpoints have been allocated for this resource and before
    /// <see cref="ResourceEndpointsAllocatedEvent"/> handlers run.<br/>
    /// This allows you to modify any URLs for the resource, including adding, modifying, or even deletion.<br/>
    /// Note that any endpoints on the resource will automatically get a corresponding URL added for them.
    /// </para>
    /// <para>
    /// Final origins associated with the resource's own endpoints are exposed through <see cref="EndpointReference.BrowserOrigins"/>.
    /// Preferred browser values follow display ordering; origin collections deduplicate scheme, host, and port.
    /// Browser references are finalized after these callbacks. Resolving unfinished browser references from a URL callback
    /// throws <see cref="InvalidOperationException"/> rather than waiting; already-finalized browser references remain available.
    /// </para>
    /// </remarks>
    [AspireExportIgnore(Reason = "Polyglot AppHosts use the synchronous Action<> overload via withUrlsCallback.")]
    public static IResourceBuilder<T> WithUrls<T>(this IResourceBuilder<T> builder, Func<ResourceUrlsCallbackContext, Task> callback)
        where T : IResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(callback);

        return builder.WithAnnotation(new ResourceUrlsCallbackAnnotation(callback));
    }

    /// <summary>
    /// Adds a URL to be displayed for the resource.
    /// </summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="builder">The builder for the resource.</param>
    /// <param name="url">A URL to show for the resource.</param>
    /// <param name="displayText">The display text to show when the link is displayed.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <remarks>
    /// Use this method to add a URL to be displayed for the resource.<br/>
    /// If the URL is relative, it will be applied to all URLs for the resource, replacing the path portion of the URL.<br/>
    /// Note that any endpoints on the resource will automatically get a corresponding URL added for them.<br/>
    /// To modify the URL for a specific endpoint, use <see cref="WithUrlForEndpoint{T}(IResourceBuilder{T}, string, Action{ResourceUrlAnnotation})"/>.
    /// </remarks>
    /// <example>
    /// Add a static URL to be displayed for the resource:
    /// <code lang="C#">
    /// var frontend = builder.AddDotnetProject("frontend", "../Frontend/Frontend.csproj")
    ///                       .WithUrl("https://example.com/", "Home");
    /// </code>
    /// </example>
    /// <example>
    /// Update all displayed URLs to use the specified path and (optional) display text:
    /// <code lang="C#">
    /// var frontend = builder.AddDotnetProject("frontend", "../Frontend/Frontend.csproj")
    ///                       .WithUrl("/home", "Home");
    /// </code>
    /// </example>
    [AspireExportIgnore(Reason = "Polyglot AppHosts use the internal withUrl dispatcher export.")]
    public static IResourceBuilder<T> WithUrl<T>(this IResourceBuilder<T> builder, string url, string? displayText = null)
        where T : IResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(url);

        if (Uri.TryCreate(url, UriKind.Relative, out var relativeUri))
        {
            // Apply relative URL to all URLs for the resource
            return builder.WithUrls(c =>
            {
                foreach (var u in c.Urls)
                {
                    if (Uri.TryCreate(u.Url, UriKind.Absolute, out var absoluteUri)
                        && Uri.TryCreate(absoluteUri, relativeUri, out var uri))
                    {
                        u.Url = uri.ToString();
                        u.DisplayText = displayText ?? u.DisplayText;
                    }
                }
            });
        }

        // Treat as a static URL
        return builder.WithAnnotation(new ResourceUrlAnnotation { Url = url, DisplayText = displayText });
    }

    /// <summary>
    /// Adds or modifies displayed URLs
    /// </summary>
    [AspireExport("withUrl")]
    internal static IResourceBuilder<T> WithUrlForPolyglot<T>(
        this IResourceBuilder<T> builder,
        [AspireUnion(typeof(string), typeof(ReferenceExpression))] object url,
        string? displayText = null)
        where T : IResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(url);

        return url switch
        {
            string urlString => builder.WithUrl(urlString, displayText),
            ReferenceExpression expression => builder.WithUrl(expression, displayText),
            _ => throw new ArgumentException("URL must be a string or a reference expression.", nameof(url))
        };
    }

    /// <summary>
    /// Adds a URL to be displayed for the resource.
    /// </summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="builder">The builder for the resource.</param>
    /// <param name="url">The interpolated string that produces the URL.</param>
    /// <param name="displayText">The display text to show when the link is displayed.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <remarks>
    /// Use this method to add a URL to be displayed for the resource.<br/>
    /// Note that any endpoints on the resource will automatically get a corresponding URL added for them.
    /// <para>This method is not available in polyglot app hosts. Use the ReferenceExpression overload instead.</para>
    /// </remarks>
    [AspireExportIgnore(Reason = "ExpressionInterpolatedStringHandler is a C# compiler-specific type — not ATS-compatible.")]
    public static IResourceBuilder<T> WithUrl<T>(this IResourceBuilder<T> builder, in ReferenceExpression.ExpressionInterpolatedStringHandler url, string? displayText = null)
        where T : IResource
    {
        ArgumentNullException.ThrowIfNull(builder);

        var expression = url.GetExpression();

        return builder.WithUrl(expression, displayText);
    }

    /// <summary>
    /// Adds a URL to be displayed for the resource.
    /// </summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="builder">The builder for the resource.</param>
    /// <param name="url">A <see cref="ReferenceExpression"/> that will produce the URL.</param>
    /// <param name="displayText">The display text to show when the link is displayed.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <remarks>
    /// Use this method to add a URL to be displayed for the resource.<br/>
    /// Note that any endpoints on the resource will automatically get a corresponding URL added for them.
    /// </remarks>
    [AspireExportIgnore(Reason = "Polyglot AppHosts use the internal withUrl dispatcher export.")]
    public static IResourceBuilder<T> WithUrl<T>(this IResourceBuilder<T> builder, ReferenceExpression url, string? displayText = null)
        where T : IResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(url);

        return builder.WithAnnotation(new ResourceUrlsCallbackAnnotation(async c =>
        {
            var endpoint = url.ValueProviders.OfType<EndpointReference>().FirstOrDefault();
            var urlValue = await url.GetValueAsync(
                ValueProviderContext.ForHost(c.ExecutionContext, c.Resource), c.CancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(urlValue))
            {
                c.Urls.Add(new() { Endpoint = endpoint, Url = urlValue, DisplayText = displayText });
            }
        }));
    }

    /// <summary>
    /// Registers a callback to update the URL displayed for the endpoint with the specified name.
    /// </summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="builder">The builder for the resource.</param>
    /// <param name="endpointName">The name of the endpoint to customize the URL for.</param>
    /// <param name="callback">The callback that will customize the URL.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <remarks>
    /// <para>
    /// Use this method to customize the URL that is automatically added for an endpoint on the resource.<br/>
    /// To add another URL for an endpoint, use <see cref="WithUrlForEndpoint{T}(IResourceBuilder{T}, string, Func{EndpointReference, ResourceUrlAnnotation})"/>.
    /// </para>
    /// <para>
    /// The callback will be executed after endpoints have been allocated and the URL has been generated,
    /// but before <see cref="ResourceEndpointsAllocatedEvent"/> handlers run.<br/>
    /// This allows you to modify the URL or its display text.
    /// </para>
    /// <para>
    /// The preferred finalized origin is available through <see cref="EndpointReference.PrimaryBrowserOrigin"/>,
    /// and all origins through <see cref="EndpointReference.BrowserOrigins"/>.
    /// Localhost and container network references are unchanged.
    /// </para>
    /// <para>
    /// If the URL returned by <paramref name="callback"/> is relative, it will be combined with the endpoint URL to create an absolute URL.
    /// </para>
    /// <para>
    /// If the endpoint with the specified name does not exist, the callback will not be executed and a warning will be logged.
    /// </para>
    /// <example>
    /// Customize the URL for the "https" endpoint to use the link text "Home":
    /// <code lang="C#">
    /// var frontend = builder.AddDotnetProject("frontend", "../Frontend/Frontend.csproj")
    ///                       .WithUrlForEndpoint("https", url => url.DisplayText = "Home");
    /// </code>
    /// </example>
    /// <example>
    /// Customize the URL for the "https" endpoint to deep to the "/home" path:
    /// <code lang="C#">
    /// var frontend = builder.AddDotnetProject("frontend", "../Frontend/Frontend.csproj")
    ///                       .WithUrlForEndpoint("https", url => url.Url = "/home");
    /// </code>
    /// </example>
    /// </remarks>
    /// <ats-remarks />
    [AspireExport]
    public static IResourceBuilder<T> WithUrlForEndpoint<T>(this IResourceBuilder<T> builder, string endpointName, Action<ResourceUrlAnnotation> callback)
        where T : IResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(endpointName);
        ArgumentNullException.ThrowIfNull(callback);

        if (builder.Resource is IResourceWithEndpoints resource)
        {
            return builder.WithUrlForEndpoint(resource.GetEndpoint(endpointName), callback);
        }

        return builder.WithUrls(context =>
        {
            var url = context.Urls.FirstOrDefault(u => u.Endpoint?.EndpointName == endpointName);
            if (url is not null)
            {
                callback(url);
            }
            else
            {
                context.Logger.LogWarning("Could not execute callback to customize endpoint URL as no endpoint with name '{EndpointName}' could be found on resource '{ResourceName}'.", endpointName, builder.Resource.Name);
            }
        });
    }

    /// <summary>
    /// Registers a callback to add a URL for the endpoint with the specified name.
    /// </summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="builder">The builder for the resource.</param>
    /// <param name="endpointName">The name of the endpoint to add the URL for.</param>
    /// <param name="callback">The callback that will create the URL.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <remarks>
    /// <para>
    /// Use this method to add another URL for an endpoint on the resource.<br/>
    /// To customize the URL that is automatically added for an endpoint, use <see cref="WithUrlForEndpoint{T}(IResourceBuilder{T}, string, Action{ResourceUrlAnnotation})"/>.
    /// </para>
    /// <para>
    /// The callback will be executed after endpoints have been allocated and the resource is about to start.
    /// </para>
    /// <para>
    /// If the endpoint with the specified name does not exist, the callback will not be executed and a warning will be logged.
    /// </para>
    /// <example>
    /// Add a URL for the "https" endpoint that deep-links to an admin page with the text "Admin":
    /// <code lang="C#">
    /// var frontend = builder.AddDotnetProject("frontend", "../Frontend/Frontend.csproj")
    ///                       .WithUrlForEndpoint("https", ep => new() { Url = "/admin", DisplayText = "Admin" });
    /// </code>
    /// </example>
    /// </remarks>
    [AspireExportIgnore(Reason = "Polyglot AppHosts use the Action<ResourceUrlAnnotation> overload for withUrlForEndpoint.")]
    public static IResourceBuilder<T> WithUrlForEndpoint<T>(this IResourceBuilder<T> builder, string endpointName, Func<EndpointReference, ResourceUrlAnnotation> callback)
        where T : IResourceWithEndpoints
    {
        builder.WithUrls(context =>
        {
            var endpoint = builder.GetEndpoint(endpointName);
            if (endpoint.Exists)
            {
                var url = callback(endpoint).WithEndpoint(endpoint);
                context.Urls.Add(url);
            }
            else
            {
                context.Logger.LogWarning("Could not execute callback to add an endpoint URL as no endpoint with name '{EndpointName}' could be found on resource '{ResourceName}'.", endpointName, builder.Resource.Name);
            }
        });

        return builder;
    }

    /// <summary>
    /// Configures the URL for an endpoint, including an endpoint on another resource.
    /// </summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="builder">The builder for the resource that will display the URL.</param>
    /// <param name="endpoint">The endpoint to link to.</param>
    /// <param name="callback">The callback that configures the URL.</param>
    /// <returns>The resource builder.</returns>
    /// <remarks>
    /// The callback runs after endpoints have been allocated. An existing URL for the endpoint is updated.
    /// When the endpoint belongs to another resource, a URL is added with its endpoint set before the callback runs.
    /// A relative URL is combined with the referenced endpoint's URL.
    /// </remarks>
    [AspireExportIgnore(Reason = "Polyglot AppHosts use the endpoint name overload for withUrlForEndpoint.")]
    public static IResourceBuilder<T> WithUrlForEndpoint<T>(this IResourceBuilder<T> builder, EndpointReference endpoint, Action<ResourceUrlAnnotation> callback)
        where T : IResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(callback);

        var resourceComparer = new ResourceNameComparer();

        return builder.WithUrls(context =>
        {
            if (endpoint.Exists)
            {
                var url = context.Urls.FirstOrDefault(u =>
                    u.Endpoint is { } urlEndpoint &&
                    resourceComparer.Equals(urlEndpoint.Resource, endpoint.Resource) &&
                    string.Equals(urlEndpoint.EndpointName, endpoint.EndpointName, StringComparisons.EndpointAnnotationName));
                if (url is null)
                {
                    if (resourceComparer.Equals(builder.Resource, endpoint.Resource))
                    {
                        context.Logger.LogWarning("Could not execute callback to customize endpoint URL as no URL for endpoint '{EndpointName}' could be found on resource '{ResourceName}'.", endpoint.EndpointName, builder.Resource.Name);
                        return;
                    }

                    url = new ResourceUrlAnnotation { Url = "/", Endpoint = endpoint };
                    context.Urls.Add(url);
                }

                callback(url);
            }
            else
            {
                context.Logger.LogWarning("Could not execute callback to add an endpoint URL as no endpoint with name '{EndpointName}' could be found on resource '{ResourceName}'.", endpoint.EndpointName, endpoint.Resource.Name);
            }
        });
    }

    /// <summary>
    /// Configures the resource to copy container files from the specified source resource during publishing.
    /// </summary>
    /// <typeparam name="T">The type of resource being built. Must implement <see cref="IContainerFilesDestinationResource"/>.</typeparam>
    /// <param name="builder">The resource builder to which container files will be copied to.</param>
    /// <param name="source">The resource which contains the container files to be copied.</param>
    /// <param name="destinationPath">The destination path within the resource's container where the files will be copied.</param>
    [AspireExport("publishWithContainerFilesFromResource", MethodName = "publishWithContainerFiles")]
    public static IResourceBuilder<T> PublishWithContainerFiles<T>(
         this IResourceBuilder<T> builder,
         IResourceBuilder<IResourceWithContainerFiles> source,
         string destinationPath) where T : IContainerFilesDestinationResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentException.ThrowIfNullOrEmpty(destinationPath);

        if (!builder.ApplicationBuilder.ExecutionContext.IsPublishMode)
        {
            return builder;
        }

        return builder.WithAnnotation(new ContainerFilesDestinationAnnotation()
        {
            Source = source.Resource,
            DestinationPath = destinationPath
        });
    }

    /// <summary>
    /// Adds a container files source annotation to the resource being built, specifying the path to the container files
    /// source.
    /// </summary>
    /// <typeparam name="T">The type of resource that supports container files and is being built.</typeparam>
    /// <param name="builder">The resource builder to which the container files source annotation will be added. Cannot be null.</param>
    /// <param name="sourcePath">The path to the container files source to associate with the resource. Cannot be null.</param>
    /// <returns>The resource builder instance with the container files source annotation applied.</returns>
    [AspireExport]
    public static IResourceBuilder<T> WithContainerFilesSource<T>(
         this IResourceBuilder<T> builder,
         string sourcePath) where T : IResourceWithContainerFiles
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(sourcePath);

        return builder.WithAnnotation(new ContainerFilesSourceAnnotation()
        {
            SourcePath = sourcePath
        });
    }

    /// <summary>
    /// Removes any container files source annotation from the resource being built.
    /// </summary>
    /// <typeparam name="T">The type of resource that supports container files and is being built.</typeparam>
    /// <param name="builder">The resource builder to which the container files source annotations should be removed. Cannot be null.</param>
    /// <returns>The resource builder instance with the container files source annotation applied.</returns>
    [AspireExport]
    public static IResourceBuilder<T> ClearContainerFilesSources<T>(
         this IResourceBuilder<T> builder) where T : IResourceWithContainerFiles
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.Resource.Annotations
                .OfType<ContainerFilesSourceAnnotation>()
                .ToList()
                .ForEach(w => builder.Resource.Annotations.Remove(w));

        return builder;
    }

    /// <summary>
    /// Excludes a resource from being published to the manifest.
    /// </summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="builder">The resource to exclude.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    [AspireExport]
    public static IResourceBuilder<T> ExcludeFromManifest<T>(this IResourceBuilder<T> builder) where T : IResource
    {
        ArgumentNullException.ThrowIfNull(builder);

        return builder.WithAnnotation(ManifestPublishingCallbackAnnotation.Ignore);
    }

    /// <summary>
    /// Waits for the dependency resource to enter the Running state before starting the resource.
    /// </summary>
    /// <typeparam name="T">The type of the resource.</typeparam>
    /// <param name="builder">The resource builder for the resource that will be waiting.</param>
    /// <param name="dependency">The resource builder for the dependency resource.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <remarks>
    /// <para>This method is useful when a resource should wait until another has started running. This can help
    /// reduce errors in logs during local development where dependency resources.</para>
    /// <para>Some resources automatically register health checks with the application host container. For these
    /// resources, calling <see cref="WaitFor{T}(IResourceBuilder{T}, IResourceBuilder{IResource})"/> also results
    /// in the resource being blocked from starting until the health checks associated with the dependency resource
    /// return <see cref="Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus.Healthy"/>.</para>
    /// <para>The <see cref="WithHealthCheck{T}(IResourceBuilder{T}, string)"/> method can be used to associate
    /// additional health checks with a resource.</para>
    /// <example>
    /// Start message queue before starting the worker service.
    /// <code lang="C#">
    /// var builder = DistributedApplication.CreateBuilder(args);
    /// var messaging = builder.AddRabbitMQ("messaging");
    /// builder.AddDotnetProject("myapp", "../MyApp/MyApp.csproj")
    ///        .WithReference(messaging)
    ///        .WaitFor(messaging);
    /// </code>
    /// </example>
    /// </remarks>
    [AspireExportIgnore(Reason = "Polyglot AppHosts use the internal waitFor dispatcher export.")]
    public static IResourceBuilder<T> WaitFor<T>(this IResourceBuilder<T> builder, IResourceBuilder<IResource> dependency) where T : IResourceWithWaitSupport
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(dependency);

        return WaitForCore(builder, dependency, waitBehavior: null, addRelationship: true);
    }

    /// <summary>
    /// Waits for another resource to be ready
    /// </summary>
    [AspireExport("waitFor")]
    internal static IResourceBuilder<T> WaitForForPolyglot<T>(
        this IResourceBuilder<T> builder,
        IResourceBuilder<IResource> dependency,
        WaitBehavior? waitBehavior = null) where T : IResourceWithWaitSupport
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(dependency);

        return waitBehavior is null
            ? builder.WaitFor(dependency)
            : builder.WaitFor(dependency, waitBehavior.Value);
    }

    /// <summary>
    /// Waits for the dependency resource to enter the Running state before starting the resource.
    /// </summary>
    /// <typeparam name="T">The type of the resource.</typeparam>
    /// <param name="builder">The resource builder for the resource that will be waiting.</param>
    /// <param name="dependency">The resource builder for the dependency resource.</param>
    /// <param name="waitBehavior">The wait behavior to use.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <remarks>
    /// <para>This method is useful when a resource should wait until another has started running. This can help
    /// reduce errors in logs during local development where dependency resources.</para>
    /// <para>Some resources automatically register health checks with the application host container. For these
    /// resources, calling <see cref="WaitFor{T}(IResourceBuilder{T}, IResourceBuilder{IResource}, WaitBehavior)"/> also results
    /// in the resource being blocked from starting until the health checks associated with the dependency resource
    /// return <see cref="Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus.Healthy"/>.</para>
    /// <para>The <see cref="WithHealthCheck{T}(IResourceBuilder{T}, string)"/> method can be used to associate
    /// additional health checks with a resource.</para>
    /// <para>The <paramref name="waitBehavior"/> parameter can be used to control the behavior of the
    /// wait operation. When <see cref="WaitBehavior.WaitOnResourceUnavailable"/> is specified, the wait
    /// operation will continue to wait until the resource becomes healthy. This is the default
    /// behavior with the <see cref="WaitFor{T}(IResourceBuilder{T}, IResourceBuilder{IResource})"/> overload.</para>
    /// <para>When <see cref="WaitBehavior.StopOnResourceUnavailable"/> is specified, the wait operation
    /// will throw a <see cref="DistributedApplicationException"/> if the resource enters an unavailable state.</para>
    /// <example>
    /// Start message queue before starting the worker service.
    /// <code lang="C#">
    /// var builder = DistributedApplication.CreateBuilder(args);
    /// var messaging = builder.AddRabbitMQ("messaging");
    /// builder.AddDotnetProject("myapp", "../MyApp/MyApp.csproj")
    ///        .WithReference(messaging)
    ///        .WaitFor(messaging, WaitBehavior.StopOnResourceUnavailable);
    /// </code>
    /// </example>
    /// </remarks>
    [AspireExportIgnore(Reason = "Polyglot AppHosts use the internal waitFor dispatcher export.")]
    public static IResourceBuilder<T> WaitFor<T>(this IResourceBuilder<T> builder, IResourceBuilder<IResource> dependency, WaitBehavior waitBehavior) where T : IResourceWithWaitSupport
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(dependency);

        return WaitForCore(builder, dependency, waitBehavior, addRelationship: true);
    }

    private static IResourceBuilder<T> WaitForCore<T>(this IResourceBuilder<T> builder, IResourceBuilder<IResource> dependency, WaitBehavior? waitBehavior, bool addRelationship) where T : IResourceWithWaitSupport
    {
        if (builder.Resource as IResource == dependency.Resource)
        {
            throw new DistributedApplicationException($"The '{builder.Resource.Name}' resource cannot wait for itself.");
        }

        if (builder.Resource is IResourceWithParent resourceWithParent && resourceWithParent.Parent == dependency.Resource)
        {
            throw new DistributedApplicationException($"The '{builder.Resource.Name}' resource cannot wait for its parent '{dependency.Resource.Name}'.");
        }

        if (dependency.Resource is IResourceWithParent dependencyResourceWithParent)
        {
            // If the dependency resource is a child resource we automatically apply
            // the WaitFor to the parent resource. This caters for situations where
            // the child resource itself does not have any health checks setup.
            var parentBuilder = builder.ApplicationBuilder.CreateResourceBuilder(dependencyResourceWithParent.Parent);

            // Waiting for the parent is an internal implementaiton detail. Don't add a relationship here.
            builder.WaitForCore(parentBuilder, waitBehavior, addRelationship: false);
        }

        if (addRelationship)
        {
            builder.WithRelationship(dependency.Resource, KnownRelationshipTypes.WaitFor);
        }

        return builder.WithAnnotation(new WaitAnnotation(dependency.Resource, WaitType.WaitUntilHealthy) { WaitBehavior = waitBehavior });
    }

    /// <summary>
    /// Waits for the dependency resource to enter the Running state before starting the resource.
    /// </summary>
    /// <typeparam name="T">The type of the resource.</typeparam>
    /// <param name="builder">The resource builder for the resource that will be waiting.</param>
    /// <param name="dependency">The resource builder for the dependency resource.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <remarks>
    /// <para>This method is useful when a resource should wait until another has started running but
    /// doesn't need to wait for health checks to pass. This can help enable initialization scenarios
    /// where services need to start before health checks can pass.</para>
    /// <para>Unlike <see cref="WaitFor{T}(IResourceBuilder{T}, IResourceBuilder{IResource})"/>, this method
    /// only waits for the dependency resource to enter the Running state and ignores any health check
    /// annotations associated with the dependency resource.</para>
    /// <example>
    /// Start message queue before starting the worker service, but don't wait for health checks.
    /// <code lang="C#">
    /// var builder = DistributedApplication.CreateBuilder(args);
    /// var messaging = builder.AddRabbitMQ("messaging");
    /// builder.AddDotnetProject("myapp", "../MyApp/MyApp.csproj")
    ///        .WithReference(messaging)
    ///        .WaitForStart(messaging);
    /// </code>
    /// </example>
    /// </remarks>
    [AspireExportIgnore(Reason = "Polyglot AppHosts use the internal waitForStart dispatcher export.")]
    public static IResourceBuilder<T> WaitForStart<T>(this IResourceBuilder<T> builder, IResourceBuilder<IResource> dependency) where T : IResourceWithWaitSupport
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(dependency);

        return WaitForStartCore(builder, dependency, waitBehavior: null, addRelationship: true);
    }

    /// <summary>
    /// Waits for another resource to start
    /// </summary>
    [AspireExport("waitForStart")]
    internal static IResourceBuilder<T> WaitForStartForPolyglot<T>(
        this IResourceBuilder<T> builder,
        IResourceBuilder<IResource> dependency,
        WaitBehavior? waitBehavior = null) where T : IResourceWithWaitSupport
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(dependency);

        return waitBehavior is null
            ? builder.WaitForStart(dependency)
            : builder.WaitForStart(dependency, waitBehavior.Value);
    }

    /// <summary>
    /// Waits for the dependency resource to enter the Running state before starting the resource.
    /// </summary>
    /// <typeparam name="T">The type of the resource.</typeparam>
    /// <param name="builder">The resource builder for the resource that will be waiting.</param>
    /// <param name="dependency">The resource builder for the dependency resource.</param>
    /// <param name="waitBehavior">The wait behavior to use.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <remarks>
    /// <para>This method is useful when a resource should wait until another has started running but
    /// doesn't need to wait for health checks to pass. This can help enable initialization scenarios
    /// where services need to start before health checks can pass.</para>
    /// <para>Unlike <see cref="WaitFor{T}(IResourceBuilder{T}, IResourceBuilder{IResource}, WaitBehavior)"/>, this method
    /// only waits for the dependency resource to enter the Running state and ignores any health check
    /// annotations associated with the dependency resource.</para>
    /// <para>The <paramref name="waitBehavior"/> parameter can be used to control the behavior of the
    /// wait operation. When <see cref="WaitBehavior.WaitOnResourceUnavailable"/> is specified, the wait
    /// operation will continue to wait until the resource enters the Running state. This is the default
    /// behavior with the <see cref="WaitForStart{T}(IResourceBuilder{T}, IResourceBuilder{IResource})"/> overload.</para>
    /// <para>When <see cref="WaitBehavior.StopOnResourceUnavailable"/> is specified, the wait operation
    /// will throw a <see cref="DistributedApplicationException"/> if the resource enters an unavailable state.</para>
    /// <example>
    /// Start message queue before starting the worker service, but don't wait for health checks.
    /// <code lang="C#">
    /// var builder = DistributedApplication.CreateBuilder(args);
    /// var messaging = builder.AddRabbitMQ("messaging");
    /// builder.AddDotnetProject("myapp", "../MyApp/MyApp.csproj")
    ///        .WithReference(messaging)
    ///        .WaitForStart(messaging, WaitBehavior.StopOnResourceUnavailable);
    /// </code>
    /// </example>
    /// </remarks>
    [AspireExportIgnore(Reason = "Polyglot AppHosts use the internal waitForStart dispatcher export.")]
    public static IResourceBuilder<T> WaitForStart<T>(this IResourceBuilder<T> builder, IResourceBuilder<IResource> dependency, WaitBehavior waitBehavior) where T : IResourceWithWaitSupport
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(dependency);

        return WaitForStartCore(builder, dependency, waitBehavior, addRelationship: true);
    }

    private static IResourceBuilder<T> WaitForStartCore<T>(this IResourceBuilder<T> builder, IResourceBuilder<IResource> dependency, WaitBehavior? waitBehavior, bool addRelationship) where T : IResourceWithWaitSupport
    {
        if (builder.Resource as IResource == dependency.Resource)
        {
            throw new DistributedApplicationException($"The '{builder.Resource.Name}' resource cannot wait for itself.");
        }

        if (builder.Resource is IResourceWithParent resourceWithParent && resourceWithParent.Parent == dependency.Resource)
        {
            throw new DistributedApplicationException($"The '{builder.Resource.Name}' resource cannot wait for its parent '{dependency.Resource.Name}'.");
        }

        if (dependency.Resource is IResourceWithParent dependencyResourceWithParent)
        {
            // If the dependency resource is a child resource we automatically apply
            // the WaitForStart to the parent resource. This caters for situations where
            // the child resource itself does not have any health checks setup.
            var parentBuilder = builder.ApplicationBuilder.CreateResourceBuilder(dependencyResourceWithParent.Parent);

            // Waiting for the parent is an internal implementation detail. Don't add a relationship here.
            builder.WaitForStartCore(parentBuilder, waitBehavior, addRelationship: false);
        }

        // Wait for any referenced resources in the connection string.
        if (dependency.Resource is ConnectionStringResource cs)
        {
            // We only look at top level resources with the assumption that they are transitive themselves.
            foreach (var referencedResource in cs.ConnectionStringExpression.ValueProviders.OfType<IResource>())
            {
                builder.WaitForStartCore(builder.ApplicationBuilder.CreateResourceBuilder(referencedResource), waitBehavior, addRelationship: false);
            }
        }

        if (addRelationship)
        {
            builder.WithRelationship(dependency.Resource, KnownRelationshipTypes.WaitFor);
        }

        return builder.WithAnnotation(new WaitAnnotation(dependency.Resource, WaitType.WaitUntilStarted) { WaitBehavior = waitBehavior });
    }

    /// <summary>
    /// Adds a <see cref="ExplicitStartupAnnotation" /> annotation to the resource so it doesn't automatically start
    /// with the app host startup.
    /// </summary>
    /// <ats-summary>Prevents resource from starting automatically</ats-summary>
    /// <typeparam name="T">The type of the resource.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <remarks>
    /// <para>This method is useful when a resource shouldn't automatically start when the app host starts.</para>
    /// <example>
    /// The database clean up tool project isn't started with the app host.
    /// The resource start command can be used to run it ondemand later.
    /// <code lang="C#">
    /// var builder = DistributedApplication.CreateBuilder(args);
    /// var pgsql = builder.AddPostgres("postgres");
    /// builder.AddDotnetProject("dbcleanuptool", "../CleanUpDatabase/CleanUpDatabase.csproj")
    ///        .WithReference(pgsql)
    ///        .WithExplicitStart();
    /// </code>
    /// </example>
    /// </remarks>
    /// <ats-remarks />
    [AspireExport]
    public static IResourceBuilder<T> WithExplicitStart<T>(this IResourceBuilder<T> builder) where T : IResource
    {
        return builder.WithAnnotation(new ExplicitStartupAnnotation());
    }

    /// <summary>
    /// Waits for the dependency resource to enter the Exited or Finished state before starting the resource.
    /// </summary>
    /// <typeparam name="T">The type of the resource.</typeparam>
    /// <param name="builder">The resource builder for the resource that will be waiting.</param>
    /// <param name="dependency">The resource builder for the dependency resource.</param>
    /// <param name="exitCode">The exit code which is interpreted as successful.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <remarks>
    /// <para>This method is useful when a resource should wait until another has completed. A common usage pattern
    /// would be to include a console application that initializes the database schema or performs other one off
    /// initialization tasks.</para>
    /// <para>Note that this method has no impact at deployment time and only works for local development.</para>
    /// <example>
    /// Wait for database initialization app to complete running.
    /// <code lang="C#">
    /// var builder = DistributedApplication.CreateBuilder(args);
    /// var pgsql = builder.AddPostgres("postgres");
    /// var dbprep = builder.AddDotnetProject("dbprep", "../DbPrepApp/DbPrepApp.csproj")
    ///                     .WithReference(pgsql);
    /// builder.AddDotnetProject("dbpreptool", "../DatabasePrepTool/DatabasePrepTool.csproj")
    ///        .WithReference(pgsql)
    ///        .WaitForCompletion(dbprep);
    /// </code>
    /// </example>
    /// </remarks>
    /// <ats-remarks />
    [AspireExport("waitForResourceCompletion", MethodName = "waitForCompletion")]
    public static IResourceBuilder<T> WaitForCompletion<T>(this IResourceBuilder<T> builder, IResourceBuilder<IResource> dependency, int exitCode = 0) where T : IResourceWithWaitSupport
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(dependency);

        if (builder.Resource as IResource == dependency.Resource)
        {
            throw new DistributedApplicationException($"The '{builder.Resource.Name}' resource cannot wait for itself.");
        }

        if (builder.Resource is IResourceWithParent resourceWithParent && resourceWithParent.Parent == dependency.Resource)
        {
            throw new DistributedApplicationException($"The '{builder.Resource.Name}' resource cannot wait for its parent '{dependency.Resource.Name}'.");
        }

        builder.WithRelationship(dependency.Resource, KnownRelationshipTypes.WaitFor);

        return builder.WithAnnotation(new WaitAnnotation(dependency.Resource, WaitType.WaitForCompletion, exitCode));
    }

    /// <summary>
    /// Adds a <see cref="HealthCheckAnnotation"/> to the resource annotations to associate a resource with a named health check managed by the health check service.
    /// </summary>
    /// <ats-summary>Adds a health check by key</ats-summary>
    /// <typeparam name="T">The type of the resource.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="key">The key for the health check.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <remarks>
    /// <para>
    /// The <see cref="WithHealthCheck{T}(IResourceBuilder{T}, string)"/> method is used in conjunction with
    /// the <see cref="WaitFor{T}(IResourceBuilder{T}, IResourceBuilder{IResource})"/> to associate a resource
    /// registered in the application hosts dependency injection container. The <see cref="WithHealthCheck{T}(IResourceBuilder{T}, string)"/>
    /// method does not inject the health check itself it is purely an association mechanism.
    /// </para>
    /// <example>
    /// Define a custom health check and associate it with a resource.
    /// <code lang="C#">
    /// var builder = DistributedApplication.CreateBuilder(args);
    ///
    /// var startAfter = DateTime.Now.AddSeconds(30);
    ///
    /// builder.Services.AddHealthChecks().AddCheck(mycheck", () =>
    /// {
    ///     return DateTime.Now > startAfter ? HealthCheckResult.Healthy() : HealthCheckResult.Unhealthy();
    /// });
    ///
    /// var pg = builder.AddPostgres("pg")
    ///                 .WithHealthCheck("mycheck");
    ///
    /// builder.AddDotnetProject("myapp", "../MyApp/MyApp.csproj")
    ///        .WithReference(pg)
    ///        .WaitFor(pg); // This will result in waiting for the building check, and the
    ///                      // custom check defined in the code.
    /// </code>
    /// </example>
    /// </remarks>
    /// <ats-remarks />
    [AspireExport]
    public static IResourceBuilder<T> WithHealthCheck<T>(this IResourceBuilder<T> builder, string key) where T : IResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(key);

        if (builder.Resource.TryGetAnnotationsOfType<HealthCheckAnnotation>(out var annotations) && annotations.Any(a => a.Key == key))
        {
            throw new DistributedApplicationException($"Resource '{builder.Resource.Name}' already has a health check with key '{key}'.");
        }

        builder.WithAnnotation(new HealthCheckAnnotation(key));

        return builder;
    }

    /// <summary>
    /// Adds a health check to the resource which is mapped to a specific endpoint.
    /// </summary>
    /// <typeparam name="T">A resource type that implements <see cref="IResourceWithEndpoints" />.</typeparam>
    /// <param name="builder">A resource builder.</param>
    /// <param name="path">The relative path to test.</param>
    /// <param name="statusCode">The result code to interpret as healthy.</param>
    /// <param name="endpointName">The name of the endpoint to derive the base address from.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <remarks>
    /// <para>
    /// This method adds a health check to the health check service which polls the specified endpoint on the resource
    /// on a periodic basis. The base address is dynamically determined based on the endpoint that was selected. By
    /// default the path is set to "/" and the status code is set to 200.
    /// </para>
    /// <example>
    /// This example shows adding an HTTP health check to a backend project.
    /// The health check makes sure that the front end does not start until the backend is
    /// reporting a healthy status based on the return code returned from the
    /// "/health" path on the backend server.
    /// <code lang="C#">
    /// var builder = DistributedApplication.CreateBuilder(args);
    /// var backend = builder.AddDotnetProject("backend", "../Backend/Backend.csproj")
    ///                      .WithHttpHealthCheck("/health");
    /// builder.AddDotnetProject("frontend", "../Frontend/Frontend.csproj")
    ///        .WithReference(backend).WaitFor(backend);
    /// </code>
    /// </example>
    /// </remarks>
    /// <ats-remarks />
    [AspireExport]
    public static IResourceBuilder<T> WithHttpHealthCheck<T>(this IResourceBuilder<T> builder, string? path = null, int? statusCode = null, string? endpointName = null) where T : IResourceWithEndpoints
    {
        ArgumentNullException.ThrowIfNull(builder);

        var endpointSelector = endpointName is not null
            ? NamedEndpointSelector(builder, [endpointName], "HTTP health check")
            : NamedEndpointSelector(builder, s_httpSchemes, "HTTP health check");

        return WithHttpHealthCheck(builder, endpointSelector, path, statusCode);
    }

    /// <summary>
    /// Adds a health check to the resource which is mapped to a specific endpoint.
    /// </summary>
    /// <typeparam name="T">A resource type that implements <see cref="IResourceWithEndpoints" />.</typeparam>
    /// <param name="builder">A resource builder.</param>
    /// <param name="endpointSelector"></param>
    /// <param name="path">The relative path to test.</param>
    /// <param name="statusCode">The result code to interpret as healthy.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <remarks>
    /// <para>
    /// This method adds a health check to the health check service which polls the specified endpoint on a periodic basis.
    /// The base address is dynamically determined based on the endpoint that was selected. By default the path is set to "/"
    /// and the status code is set to 200.
    /// </para>
    /// <example>
    /// This example shows adding an HTTP health check to a backend project.
    /// The health check makes sure that the front end does not start until the backend is
    /// reporting a healthy status based on the return code returned from the
    /// "/health" path on the backend server.
    /// <code lang="C#">
    /// var builder = DistributedApplication.CreateBuilder(args);
    /// var backend = builder.AddDotnetProject("backend", "../Backend/Backend.csproj");
    /// backend.WithHttpHealthCheck(() => backend.GetEndpoint("https"), path: "/health");
    /// builder.AddDotnetProject("frontend", "../Frontend/Frontend.csproj")
    ///        .WithReference(backend).WaitFor(backend);
    /// </code>
    /// </example>
    /// <para>This method is not available in polyglot app hosts. Use the endpointName-based overload instead.</para>
    /// </remarks>
    [AspireExportIgnore(Reason = "Func<EndpointReference> delegate — not ATS-compatible.")]
    public static IResourceBuilder<T> WithHttpHealthCheck<T>(this IResourceBuilder<T> builder, Func<EndpointReference>? endpointSelector, string? path = null, int? statusCode = null) where T : IResourceWithEndpoints
    {
        endpointSelector ??= DefaultEndpointSelector(builder);

        var endpoint = endpointSelector()
            ?? throw new DistributedApplicationException($"Could not create HTTP health check for resource '{builder.Resource.Name}' as the endpoint selector returned null.");

        if (endpoint.Scheme != "http" && endpoint.Scheme != "https")
        {
            throw new DistributedApplicationException($"Could not create HTTP health check for resource '{builder.Resource.Name}' as the endpoint with name '{endpoint.EndpointName}' and scheme '{endpoint.Scheme}' is not an HTTP endpoint.");
        }

        path ??= "/";
        statusCode ??= 200;

        var endpointName = endpoint.EndpointName;

        // Validate that the endpoint exists during allocation to fail fast on misconfiguration.
        builder.OnResourceEndpointsAllocated((_, @event, ct) =>
        {
            if (!endpoint.Exists)
            {
                throw new DistributedApplicationException($"The endpoint '{endpointName}' does not exist on the resource '{builder.Resource.Name}'.");
            }

            return Task.CompletedTask;
        });

        var healthCheckKey = $"{builder.Resource.Name}_{endpointName}_{path}_{statusCode}_check";

        builder.ApplicationBuilder.Services.AddHttpClient();
        builder.ApplicationBuilder.Services.SuppressHealthCheckHttpClientLogging(healthCheckKey);

        builder.ApplicationBuilder.Services.AddHealthChecks().Add(new HealthCheckRegistration(
            healthCheckKey,
            serviceProvider => new EndpointUriHealthCheck(
                endpoint,
                path,
                statusCode.Value,
                () => serviceProvider.GetRequiredService<IHttpClientFactory>().CreateClient(healthCheckKey)),
            failureStatus: default,
            tags: default,
            timeout: default));

        builder.WithHealthCheck(healthCheckKey);

        return builder;
    }

    /// <summary>
    /// Adds a health check to the resource which is mapped to a specific endpoint.
    /// </summary>
    /// <typeparam name="T">A resource type that implements <see cref="IResourceWithEndpoints" />.</typeparam>
    /// <param name="builder">A resource builder.</param>
    /// <param name="path">The relative path to test.</param>
    /// <param name="statusCode">The result code to interpret as healthy.</param>
    /// <param name="endpointName">The name of the endpoint to derive the base address from.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <remarks>
    /// <para>
    /// This method adds a health check to the health check service which polls the specified endpoint on the resource
    /// on a periodic basis. The base address is dynamically determined based on the endpoint that was selected. By
    /// default the path is set to "/" and the status code is set to 200.
    /// </para>
    /// <example>
    /// This example shows adding an HTTPS health check to a backend project.
    /// The health check makes sure that the front end does not start until the backend is
    /// reporting a healthy status based on the return code returned from the
    /// "/health" path on the backend server.
    /// <code lang="C#">
    /// var builder = DistributedApplication.CreateBuilder(args);
    /// var backend = builder.AddDotnetProject("backend", "../Backend/Backend.csproj")
    ///                      .WithHttpsHealthCheck("/health");
    /// builder.AddDotnetProject("frontend", "../Frontend/Frontend.csproj")
    ///        .WithReference(backend).WaitFor(backend);
    /// </code>
    /// </example>
    /// </remarks>
    [Obsolete("This method is obsolete and will be removed in a future version. Use the WithHttpHealthCheck method instead.")]
    public static IResourceBuilder<T> WithHttpsHealthCheck<T>(this IResourceBuilder<T> builder, string? path = null, int? statusCode = null, string? endpointName = null) where T : IResourceWithEndpoints
    {
        ArgumentNullException.ThrowIfNull(builder);

        return builder.WithHttpHealthCheck(path, statusCode, endpointName ?? "https");
    }

    /// <summary>
    /// Adds a <see cref="ResourceCommandAnnotation"/> to the resource annotations to add a resource command.
    /// </summary>
    /// <ats-summary>Adds a resource command</ats-summary>
    /// <typeparam name="T">The type of the resource.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="name">The name of the command. The name uniquely identifies the command.</param>
    /// <param name="displayName">The display name visible in UI.</param>
    /// <param name="executeCommand">
    /// A callback that is executed when the command is executed. The callback is run inside the Aspire host.
    /// The callback result is used to indicate success or failure in the UI.
    /// </param>
    /// <param name="commandOptions">Optional configuration for the command.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <remarks>
    /// <para>The <c>WithCommand</c> method is used to add commands to the resource. Commands are displayed in the dashboard
    /// and can be executed by a user using the dashboard UI.</para>
    /// <para>When a command is executed, the <paramref name="executeCommand"/> callback is called and is run inside the Aspire host.</para>
    /// </remarks>
    [AspireExport]
    [OverloadResolutionPriority(1)]
    public static IResourceBuilder<T> WithCommand<T>(
        this IResourceBuilder<T> builder,
        string name,
        string displayName,
        Func<ExecuteCommandContext, Task<ExecuteCommandResult>> executeCommand,
        CommandOptions? commandOptions = null) where T : IResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(displayName);
        ArgumentNullException.ThrowIfNull(executeCommand);

        commandOptions ??= CommandOptions.Default;
        ValidateCommandArguments(commandOptions.Arguments);

        // Replace existing annotation with the same name.
        var existingAnnotation = builder.Resource.Annotations.OfType<ResourceCommandAnnotation>().SingleOrDefault(a => a.Name == name);
        if (existingAnnotation is not null)
        {
            builder.Resource.Annotations.Remove(existingAnnotation);
        }

#pragma warning disable CS0618 // Parameter is obsolete but still flowed for compatibility.
        return builder.WithAnnotation(new ResourceCommandAnnotation(name, displayName, commandOptions.UpdateState ?? (c => ResourceCommandState.Enabled), executeCommand, commandOptions.Description, commandOptions.Parameter, commandOptions.Arguments, commandOptions.ConfirmationMessage, commandOptions.IconName, commandOptions.IconVariant, commandOptions.IsHighlighted, commandOptions.Visibility, commandOptions.ValidateArguments, commandOptions.Progress));
#pragma warning restore CS0618
    }

    /// <summary>
    /// Adds a <see cref="ResourceCommandAnnotation"/> to the resource annotations to add a resource command.
    /// </summary>
    /// <typeparam name="T">The type of the resource.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="name">The name of the command. The name uniquely identifies the command.</param>
    /// <param name="displayName">The display name visible in UI.</param>
    /// <param name="executeCommand">
    /// A callback that is executed when the command is executed. The callback is run inside the Aspire host.
    /// The callback result is used to indicate success or failure in the UI.
    /// </param>
    /// <param name="updateState">
    /// <para>A callback that is used to update the command state. The callback is executed when the command's resource snapshot is updated.</para>
    /// <para>If a callback isn't specified, the command is always enabled.</para>
    /// </param>
    /// <param name="displayDescription">
    /// Optional description of the command, to be shown in the UI.
    /// Could be used as a tooltip. May be localized.
    /// </param>
    /// <param name="parameter">
    /// Optional parameter that configures the command in some way.
    /// Clients must return any value provided by the server when invoking the command.
    /// </param>
    /// <param name="confirmationMessage">
    /// When a confirmation message is specified, the UI will prompt with an OK/Cancel dialog
    /// and the confirmation message before starting the command.
    /// </param>
    /// <param name="iconName">The icon name for the command. The name should be a valid FluentUI icon name from <see href="https://aka.ms/fluentui-system-icons"/></param>
    /// <param name="iconVariant">The icon variant.</param>
    /// <param name="isHighlighted">A flag indicating whether the command is highlighted in the UI.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <remarks>
    /// <para>The <c>WithCommand</c> method is used to add commands to the resource. Commands are displayed in the dashboard
    /// and can be executed by a user using the dashboard UI.</para>
    /// <para>When a command is executed, the <paramref name="executeCommand"/> callback is called and is run inside the Aspire host.</para>
    /// </remarks>
    [Obsolete("This method is obsolete and will be removed in a future version. Use the overload that accepts a CommandOptions instance instead.")]
    public static IResourceBuilder<T> WithCommand<T>(
        this IResourceBuilder<T> builder,
        string name,
        string displayName,
        Func<ExecuteCommandContext, Task<ExecuteCommandResult>> executeCommand,
        Func<UpdateCommandStateContext, ResourceCommandState>? updateState = null,
        string? displayDescription = null,
        object? parameter = null,
        string? confirmationMessage = null,
        string? iconName = null,
        IconVariant? iconVariant = null,
        bool isHighlighted = false) where T : IResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(displayName);
        ArgumentNullException.ThrowIfNull(executeCommand);

        // Replace existing annotation with the same name.
        var existingAnnotation = builder.Resource.Annotations.OfType<ResourceCommandAnnotation>().SingleOrDefault(a => a.Name == name);
        if (existingAnnotation != null)
        {
            builder.Resource.Annotations.Remove(existingAnnotation);
        }

        return builder.WithAnnotation(new ResourceCommandAnnotation(name, displayName, updateState ?? (c => ResourceCommandState.Enabled), executeCommand, displayDescription, parameter, confirmationMessage, iconName, iconVariant, isHighlighted));
    }

    private static void ValidateCommandArguments(IReadOnlyList<InteractionInput> arguments)
    {
        _ = new InteractionInputCollection(arguments);
    }

    private static void ApplyCommandOptions(CommandOptions target, CommandOptions source)
    {
#pragma warning disable CS0618 // Parameter is obsolete but still flowed for command option compatibility.
        target.Description = source.Description;
        target.Parameter = source.Parameter;
        target.Arguments = source.Arguments;
        target.ValidateArguments = source.ValidateArguments;
        target.Visibility = source.Visibility;
        target.ConfirmationMessage = source.ConfirmationMessage;
        target.IconName = source.IconName;
        target.IconVariant = source.IconVariant;
        target.IsHighlighted = source.IsHighlighted;
        target.UpdateState = source.UpdateState;
        target.Progress = source.Progress;
#pragma warning restore CS0618
    }

    /// <summary>
    /// Adds a command to the resource that starts a local process when invoked.
    /// </summary>
    /// <typeparam name="TResource">The type of the resource.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="commandName">The name of command. The name uniquely identifies the command.</param>
    /// <param name="displayName">The display name visible in UI.</param>
    /// <param name="executablePath">The executable path or command name to start.</param>
    /// <param name="arguments">The command-line arguments for the process.</param>
    /// <param name="commandOptions">Optional configuration for the command.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <remarks>
    /// <para>
    /// The command will be added to the resource represented by <paramref name="builder"/>. When the command executes,
    /// the process is started inside the AppHost process. Standard output and standard error are streamed to the
    /// command logger and a bounded tail of the combined output is returned as command result data.
    /// </para>
    /// <para>This C# overload is not exported to polyglot app hosts. Use the language-specific static process command API instead.</para>
    /// </remarks>
    /// <example>
    /// <code>
    /// var redis = builder.AddRedis("cache")
    ///     .WithProcessCommand("dotnet-version", "Show .NET version", "dotnet", ["--version"]);
    /// </code>
    /// </example>
    [AspireExportIgnore(Reason = "Use the ATS-specific withProcessCommand export.")]
    public static IResourceBuilder<TResource> WithProcessCommand<TResource>(
        this IResourceBuilder<TResource> builder,
        string commandName,
        string displayName,
        string executablePath,
        IReadOnlyList<string>? arguments = null,
        ProcessCommandOptions? commandOptions = null)
        where TResource : IResource
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        var processArguments = arguments?.ToArray() ?? [];

        return builder.WithProcessCommand(
            commandName,
            displayName,
            _ => new ProcessCommandSpec(executablePath)
            {
                Arguments = processArguments
            },
            commandOptions);
    }

    /// <summary>
    /// Adds a command to the resource that starts a local process when invoked.
    /// </summary>
    /// <typeparam name="TResource">The type of the resource.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="commandName">The name of command. The name uniquely identifies the command.</param>
    /// <param name="displayName">The display name visible in UI.</param>
    /// <param name="processSpecFactory">A callback that creates the local process specification when the command is invoked.</param>
    /// <param name="commandOptions">Optional configuration for the command.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <remarks>
    /// <para>
    /// The command will be added to the resource represented by <paramref name="builder"/>. When the command executes,
    /// <paramref name="processSpecFactory"/> is called inside the AppHost process with the command execution context.
    /// Use <see cref="ExecuteCommandContext.Arguments"/> to read values supplied by the command caller.
    /// </para>
    /// <para>
    /// Standard output and standard error are streamed to the command logger at <see cref="LogLevel.Debug"/> and a bounded tail
    /// of the combined output is returned as command result data. Configure <see cref="ProcessCommandOptions.SuccessExitCodes"/>
    /// to control which exit codes are treated as success. Configure <see cref="ProcessCommandOptions.MaxOutputLineCount"/>
    /// to control the number of returned output lines. Configure <see cref="ProcessCommandOptions.DisplayImmediately"/> to
    /// control whether returned output opens automatically in the dashboard. Configure <see cref="ProcessCommandOptions.GetCommandResult"/>
    /// to create a custom command result from the process exit code and output.
    /// </para>
    /// <para>This C# callback overload is not available in polyglot app hosts.</para>
    /// </remarks>
    /// <example>
    /// <code>
    /// var redis = builder.AddRedis("cache")
    ///     .WithProcessCommand(
    ///         "seed-data",
    ///         "Seed data",
    ///         context => new ProcessCommandSpec("dotnet")
    ///         {
    ///             Arguments = ["run", "--project", "tools/SeedData", "--", context.Arguments.GetString("dataset") ?? "small"],
    ///             EnvironmentVariables = { ["ConnectionStrings__db"] = "Host=localhost;Database=db" }
    ///         },
    ///         new ProcessCommandOptions { MaxOutputLineCount = 20 });
    /// </code>
    /// </example>
    [AspireExportIgnore(Reason = "Use the ATS-specific withProcessCommand export with createProcessSpec in the options object.")]
    public static IResourceBuilder<TResource> WithProcessCommand<TResource>(
        this IResourceBuilder<TResource> builder,
        string commandName,
        string displayName,
        Func<ExecuteCommandContext, ProcessCommandSpec> processSpecFactory,
        ProcessCommandOptions? commandOptions = null)
        where TResource : IResource
    {
        ArgumentNullException.ThrowIfNull(processSpecFactory);

        return builder.WithProcessCommand(
            commandName,
            displayName,
            context => new ValueTask<ProcessCommandSpec>(processSpecFactory(context)),
            commandOptions);
    }

    /// <summary>
    /// Adds a command to the resource that starts a local process when invoked.
    /// </summary>
    /// <typeparam name="TResource">The type of the resource.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="commandName">The name of command. The name uniquely identifies the command.</param>
    /// <param name="displayName">The display name visible in UI.</param>
    /// <param name="processSpecFactory">A callback that creates the local process specification when the command is invoked.</param>
    /// <param name="commandOptions">Optional configuration for the command.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <remarks>
    /// <para>
    /// The command will be added to the resource represented by <paramref name="builder"/>. When the command executes,
    /// <paramref name="processSpecFactory"/> is called inside the AppHost process with the command execution context.
    /// Use <see cref="ExecuteCommandContext.Arguments"/> to read values supplied by the command caller.
    /// </para>
    /// <para>
    /// Standard output and standard error are streamed to the command logger at <see cref="LogLevel.Debug"/> and a bounded tail
    /// of the combined output is returned as command result data. Configure <see cref="ProcessCommandOptions.SuccessExitCodes"/>
    /// to control which exit codes are treated as success. Configure <see cref="ProcessCommandOptions.MaxOutputLineCount"/>
    /// to control the number of returned output lines. Configure <see cref="ProcessCommandOptions.DisplayImmediately"/> to
    /// control whether returned output opens automatically in the dashboard. Configure <see cref="ProcessCommandOptions.GetCommandResult"/>
    /// to create a custom command result from the process exit code and output.
    /// </para>
    /// <para>This C# callback overload is not available in polyglot app hosts.</para>
    /// </remarks>
    /// <example>
    /// <code>
    /// var redis = builder.AddRedis("cache")
    ///     .WithProcessCommand(
    ///         "seed-data",
    ///         "Seed data",
    ///         context => new ValueTask&lt;ProcessCommandSpec&gt;(new ProcessCommandSpec("dotnet")
    ///         {
    ///             Arguments = ["run", "--project", "tools/SeedData", "--", context.Arguments.GetString("dataset") ?? "small"],
    ///             StandardInputContent = "seed"
    ///         }));
    /// </code>
    /// </example>
    [AspireExportIgnore(Reason = "Use the ATS-specific withProcessCommand export with createProcessSpec in the options object.")]
    public static IResourceBuilder<TResource> WithProcessCommand<TResource>(
        this IResourceBuilder<TResource> builder,
        string commandName,
        string displayName,
        Func<ExecuteCommandContext, ValueTask<ProcessCommandSpec>> processSpecFactory,
        ProcessCommandOptions? commandOptions = null)
        where TResource : IResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(commandName);
        ArgumentNullException.ThrowIfNull(displayName);
        ArgumentNullException.ThrowIfNull(processSpecFactory);

        commandOptions ??= ProcessCommandOptions.Default;

        builder.WithCommand(
            commandName,
            displayName,
            async context =>
            {
                try
                {
                    var processCommandSpec = await processSpecFactory(context).ConfigureAwait(false)
                        ?? throw new InvalidOperationException("The process command specification factory returned null.");

                    return await ExecuteProcessCommandAsync(context, processCommandSpec, commandOptions).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return CommandResults.Canceled();
                }
                catch (Exception ex)
                {
                    return CommandResults.Failure(ex);
                }
            },
            commandOptions);

        return builder;
    }

    /// <summary>
    /// Adds a command to the resource that starts a local process when invoked.
    /// </summary>
    [AspireExport("withProcessCommand")]
    internal static IResourceBuilder<TResource> WithProcessCommandExport<TResource>(
        this IResourceBuilder<TResource> builder,
        string commandName,
        string displayName,
        ProcessCommandExportOptions options)
        where TResource : IResource
    {
        ArgumentNullException.ThrowIfNull(options);

        if (options.CreateProcessSpec is { } createProcessSpec)
        {
            return builder.WithProcessCommand(
                commandName,
                displayName,
                async context =>
                {
                    var processCommandSpec = await createProcessSpec(context).ConfigureAwait(false)
                        ?? throw new InvalidOperationException("The process command specification factory returned null.");

                    return CreateProcessCommandSpec(processCommandSpec);
                },
                CreateProcessCommandOptions(options));
        }

        return builder.WithProcessCommand(
            commandName,
            displayName,
            _ => CreateProcessCommandSpec(options),
            CreateProcessCommandOptions(options));
    }

    /// <summary>
    /// Adds a command to the resource that starts a local process created by a callback when invoked.
    /// </summary>
    [Experimental("ASPIREPROCESSCOMMAND001", UrlFormat = "https://aka.ms/aspire/diagnostics/{0}")]
    [Obsolete("Use withProcessCommand with createProcessSpec in the options object instead.")]
    [AspireExport("withProcessCommandFactory")]
    internal static IResourceBuilder<TResource> WithProcessCommandFactoryExport<TResource>(
        this IResourceBuilder<TResource> builder,
        string commandName,
        string displayName,
        Func<ExecuteCommandContext, Task<ProcessCommandSpecExportData>> createProcessSpec,
        ProcessCommandResultExportOptions? options = null)
        where TResource : IResource
    {
        ArgumentNullException.ThrowIfNull(createProcessSpec);

        return builder.WithProcessCommand(
            commandName,
            displayName,
            async context =>
            {
                var processCommandSpec = await createProcessSpec(context).ConfigureAwait(false)
                    ?? throw new InvalidOperationException("The process command specification factory returned null.");

                return CreateProcessCommandSpec(processCommandSpec);
            },
            CreateProcessCommandOptions(options));
    }

    internal static async Task<ExecuteCommandResult> ExecuteProcessCommandAsync(ExecuteCommandContext context, ProcessCommandSpec processCommandSpec, ProcessCommandOptions commandOptions)
    {
        var processSpec = CreateProcessSpec(context, processCommandSpec, commandOptions);
        var processRunner = context.Services.GetRequiredService<IProcessRunner>();
        var (pendingProcessResult, processDisposable) = processRunner.Run(processSpec);

        await using (processDisposable.ConfigureAwait(false))
        {
            try
            {
                var processResult = await pendingProcessResult.WaitAsync(context.CancellationToken).ConfigureAwait(false);
                return await GetProcessCommandResultAsync(context, processCommandSpec, processResult, commandOptions).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
            {
                return CommandResults.Canceled();
            }
        }
    }

    private static ProcessCommandOptions CreateProcessCommandOptions(ProcessCommandExportOptions exportOptions)
    {
        return CreateProcessCommandOptions(new ProcessCommandResultExportOptions
        {
            CommandOptions = exportOptions.CommandOptions,
            MaxOutputLineCount = exportOptions.MaxOutputLineCount,
            DisplayImmediately = exportOptions.DisplayImmediately,
            SuccessExitCodes = exportOptions.SuccessExitCodes
        });
    }

    private static ProcessCommandOptions CreateProcessCommandOptions(ProcessCommandResultExportOptions? exportOptions)
    {
        var commandOptions = new ProcessCommandOptions();
        if (exportOptions is null)
        {
            return commandOptions;
        }

        if (exportOptions.CommandOptions is { } commonOptions)
        {
            ApplyCommandOptions(commandOptions, commonOptions);
        }

        if (exportOptions.MaxOutputLineCount is { } maxOutputLineCount)
        {
            if (maxOutputLineCount <= 0)
            {
                throw new DistributedApplicationException("Process command output line count must be greater than zero.");
            }

            commandOptions.MaxOutputLineCount = maxOutputLineCount;
        }

        if (exportOptions.DisplayImmediately is { } displayImmediately)
        {
            commandOptions.DisplayImmediately = displayImmediately;
        }

        // Some generated clients serialize default collection values as empty arrays. Treat an empty exported list as
        // omitted so those clients preserve the default [0] success code.
        if (exportOptions.SuccessExitCodes is { Count: > 0 } successExitCodes)
        {
            commandOptions.SuccessExitCodes = successExitCodes.ToArray();
        }

        return commandOptions;
    }

    private static ProcessCommandSpec CreateProcessCommandSpec(ProcessCommandExportOptions exportOptions)
    {
        return CreateProcessCommandSpec(new ProcessCommandSpecExportData
        {
            ExecutablePath = exportOptions.ExecutablePath,
            Arguments = exportOptions.Arguments,
            WorkingDirectory = exportOptions.WorkingDirectory,
            EnvironmentVariables = exportOptions.EnvironmentVariables,
            InheritEnvironmentVariables = exportOptions.InheritEnvironmentVariables,
            StandardInputContent = exportOptions.StandardInputContent,
            KillEntireProcessTree = exportOptions.KillEntireProcessTree
        });
    }

    private static ProcessCommandSpec CreateProcessCommandSpec(ProcessCommandSpecExportData exportData)
    {
        var executablePath = exportData.ExecutablePath;
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            throw new DistributedApplicationException("Process command requires a non-empty executable path.");
        }

        var arguments = exportData.Arguments ?? [];
        foreach (var argument in arguments)
        {
            if (argument is null)
            {
                throw new DistributedApplicationException("Process command arguments cannot contain null values.");
            }
        }

        return new ProcessCommandSpec(executablePath)
        {
            WorkingDirectory = exportData.WorkingDirectory,
            Arguments = arguments.ToArray(),
            EnvironmentVariables = CreateEnvironmentVariables(exportData.EnvironmentVariables),
            InheritEnvironmentVariables = exportData.InheritEnvironmentVariables ?? true,
            StandardInputContent = exportData.StandardInputContent,
            KillEntireProcessTree = exportData.KillEntireProcessTree ?? true
        };
    }

    private static Dictionary<string, string> CreateEnvironmentVariables(IReadOnlyDictionary<string, string>? environmentVariables)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (environmentVariables is null)
        {
            return result;
        }

        foreach (var (name, value) in environmentVariables)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new DistributedApplicationException("Process command environment variables require non-empty names.");
            }

            if (value is null)
            {
                throw new DistributedApplicationException($"Process command environment variable '{name}' requires a value.");
            }

            result.Add(name, value);
        }

        return result;
    }

    private static ProcessSpec CreateProcessSpec(ExecuteCommandContext context, ProcessCommandSpec processCommandSpec, ProcessCommandOptions commandOptions)
    {
        var arguments = processCommandSpec.Arguments ?? [];
        foreach (var argument in arguments)
        {
            if (argument is null)
            {
                throw new DistributedApplicationException($"Process command '{processCommandSpec.ExecutablePath}' arguments cannot contain null values.");
            }
        }

        var environmentVariables = processCommandSpec.EnvironmentVariables ?? new Dictionary<string, string>();
        foreach (var (name, value) in environmentVariables)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new DistributedApplicationException($"Process command '{processCommandSpec.ExecutablePath}' environment variables require non-empty names.");
            }

            if (value is null)
            {
                throw new DistributedApplicationException($"Process command '{processCommandSpec.ExecutablePath}' environment variable '{name}' requires a value.");
            }
        }

        return new ProcessSpec(processCommandSpec.ExecutablePath)
        {
            WorkingDirectory = processCommandSpec.WorkingDirectory,
            ArgumentList = arguments,
            EnvironmentVariables = environmentVariables,
            InheritEnv = processCommandSpec.InheritEnvironmentVariables,
            StandardInputContent = processCommandSpec.StandardInputContent,
            KillEntireProcessTree = processCommandSpec.KillEntireProcessTree,
            ThrowOnNonZeroReturnCode = false,
            ResolveExecutablePath = true,
            RetainedOutputLineCount = commandOptions.MaxOutputLineCount,
            OnOutputData = output => context.Logger.LogDebug("{ExecutablePath} (stdout): {Output}", processCommandSpec.ExecutablePath, output),
            OnErrorData = error => context.Logger.LogDebug("{ExecutablePath} (stderr): {Error}", processCommandSpec.ExecutablePath, error)
        };
    }

    private static async Task<ExecuteCommandResult> GetProcessCommandResultAsync(ExecuteCommandContext context, ProcessCommandSpec processCommandSpec, ProcessResult processResult, ProcessCommandOptions commandOptions)
    {
        if (commandOptions.GetCommandResult is { } getCommandResult)
        {
            var resultContext = new ProcessCommandResultContext
            {
                Services = context.Services,
                ResourceName = context.ResourceName,
                Logger = context.Logger,
                CancellationToken = context.CancellationToken,
                Arguments = context.Arguments,
                ProcessCommandSpec = processCommandSpec,
                ExitCode = processResult.ExitCode,
                Output = processResult.ProcessOutput,
                TotalOutputLineCount = processResult.TotalProcessOutputLineCount
            };

            return await getCommandResult(resultContext).ConfigureAwait(false);
        }

        return GetDefaultProcessCommandResult(processCommandSpec.ExecutablePath, processResult, commandOptions);
    }

    internal static ExecuteCommandResult GetDefaultProcessCommandResult(string executablePath, ProcessResult processResult, ProcessCommandOptions commandOptions)
    {
        var formattedOutput = processResult.GetFormattedOutput(commandOptions.MaxOutputLineCount);
        var resultData = string.IsNullOrEmpty(formattedOutput)
            ? null
            : new CommandResultData
            {
                Value = formattedOutput,
                Format = CommandResultFormat.Text,
                DisplayImmediately = commandOptions.DisplayImmediately
            };

        var successExitCodes = commandOptions.SuccessExitCodes;
        if (successExitCodes is null || successExitCodes.Count == 0)
        {
            throw new InvalidOperationException("Process command success exit codes must contain at least one value.");
        }

        if (successExitCodes.Contains(processResult.ExitCode))
        {
            return resultData is null
                ? CommandResults.Success()
                : new ExecuteCommandResult { Success = true, Data = resultData };
        }

        var message = $"Command '{executablePath}' exited with code {processResult.ExitCode}, which is not in the configured success exit codes [{string.Join(", ", successExitCodes)}].";

        return resultData is null
            ? CommandResults.Failure(message)
            : CommandResults.Failure(message, resultData);
    }

    /// <summary>
    /// Adds a command to the resource that when invoked sends an HTTP request to the specified endpoint and path.
    /// </summary>
    /// <typeparam name="TResource">The type of the resource.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="path">The path to send the request to when the command is invoked.</param>
    /// <param name="displayName">The display name visible in UI.</param>
    /// <param name="endpointName">The name of the HTTP endpoint on this resource to send the request to when the command is invoked.</param>
    /// <param name="commandName">Optional name of the command. The name uniquely identifies the command. If a name isn't specified then it's inferred using the command's endpoint and HTTP method.</param>
    /// <param name="commandOptions">Optional configuration for the command.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <remarks>
    /// <para>
    /// The command will be added to the resource represented by <paramref name="builder"/>.
    /// </para>
    /// <para>
    /// If <paramref name="endpointName"/> is specified, the request will be sent to the endpoint with that name on the resource represented by <paramref name="builder"/>.
    /// If an endpoint with that name is not found, or the endpoint with that name is not an HTTP endpoint, an exception will be thrown.
    /// </para>
    /// <para>
    /// If no <paramref name="endpointName"/> is specified, the first HTTP endpoint found on the resource will be used.
    /// HTTP endpoints with an <c>https</c> scheme are preferred over those with an <c>http</c> scheme. If no HTTP endpoint
    /// is found on the resource, an exception will be thrown.
    /// </para>
    /// <para>
    /// The command will not be enabled until the endpoint is allocated and the resource the endpoint is associated with is healthy.
    /// </para>
    /// <para>
    /// If <see cref="HttpCommandOptions.Method"/> is not specified, <c>POST</c> will be used.
    /// </para>
    /// <para>
    /// Specifying <see cref="HttpCommandOptions.HttpClientName"/> will use that named <see cref="HttpClient"/> when sending the request. This allows you to configure the <see cref="HttpClient"/>
    /// instance with a specific handler, timeout, or other options using <see cref="HttpClientFactoryServiceCollectionExtensions.AddHttpClient(IServiceCollection, string)"/>.
    /// If <see cref="HttpCommandOptions.HttpClientName"/> is not specified, the default <see cref="HttpClient"/> will be used and its
    /// <see cref="HttpClient.Timeout"/> will be set to <see cref="Timeout.InfiniteTimeSpan"/>. Specify a named client to preserve its configured timeout.
    /// </para>
    /// <para>
    /// The <see cref="HttpCommandOptions.PrepareRequest"/> callback will be invoked to configure the request before it is sent. This can be used to add headers or a request payload
    /// before the request is sent.
    /// </para>
    /// <para>
    /// The <see cref="HttpCommandOptions.GetCommandResult"/> callback will be invoked after the response is received to determine the result of the command invocation. If this callback
    /// is not specified, the command will be considered successful if the response status code is in the 2xx range. Set
    /// <see cref="HttpCommandOptions.ResultMode"/> to flow the HTTP response body back to the command caller.
    /// </para>
    /// <example>
    /// Adds a command to the project resource that when invoked sends an HTTP POST request to the path <c>/clear-cache</c>.
    /// <code lang="csharp">
    /// var apiService = builder.AddDotnetProject("api", "../MyApiService/MyApiService.csproj")
    ///     .WithHttpCommand("/clear-cache", "Clear cache");
    /// </code>
    /// </example>
    /// <example>
    /// Adds a command to the project resource that when invoked sends an HTTP GET request to the path <c>/reset-db</c> on endpoint named <c>admin</c>.
    /// The request's headers are configured to include an <c>X-Admin-Key</c> header for verification.
    /// <code lang="csharp">
    /// var adminKey = builder.AddParameter("admin-key");
    /// var apiService = builder.AddDotnetProject("api", "../MyApiService/MyApiService.csproj")
    ///     .WithHttpsEndpoint(name: "admin")
    ///     .WithEnvironment("ADMIN_KEY", adminKey)
    ///     .WithHttpCommand("/reset-db", "Reset database",
    ///                      endpointName: "admin",
    ///                      commandOptions: new ()
    ///                      {
    ///                         Method = HttpMethod.Get,
    ///                         ConfirmationMessage = "Are you sure you want to reset the database?",
    ///                         PrepareRequest: request =>
    ///                         {
    ///                             request.Headers.Add("X-Admin-Key", adminKey);
    ///                             return Task.CompletedTask;
    ///                         }
    ///                      });
    /// </code>
    /// </example>
    /// <para>This method is not available in polyglot app hosts.</para>
    /// </remarks>
    [AspireExportIgnore(Reason = "Use the ATS-specific withHttpCommand export.")]
    public static IResourceBuilder<TResource> WithHttpCommand<TResource>(
        this IResourceBuilder<TResource> builder,
        string path,
        string displayName,
        [EndpointName] string? endpointName = null,
        string? commandName = null,
        HttpCommandOptions? commandOptions = null)
        where TResource : IResourceWithEndpoints
        => builder.WithHttpCommand(
            path: path,
            displayName: displayName,
            endpointSelector: endpointName is not null
                ? NamedEndpointSelector(builder, [endpointName], "HTTP command")
                : NamedEndpointSelector(builder, s_httpSchemes, "HTTP command"),
            commandName: commandName,
            commandOptions: commandOptions);

    /// <summary>
    /// Adds a command to the resource that when invoked sends an HTTP request to the specified endpoint and path.
    /// </summary>
    /// <typeparam name="TResource">The type of the resource.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="path">The path to send the request to when the command is invoked.</param>
    /// <param name="displayName">The display name visible in UI.</param>
    /// <param name="endpointSelector">A callback that selects the HTTP endpoint to send the request to when the command is invoked.</param>
    /// <param name="commandOptions">Optional configuration for the command.</param>
    /// <param name="commandName">The name of command. The name uniquely identifies the command.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <exception cref="DistributedApplicationException"></exception>
    /// <remarks>
    /// <para>
    /// The command will be added to the resource represented by <paramref name="builder"/>.
    /// </para>
    /// <para>
    /// If no <see cref="HttpCommandOptions.EndpointSelector"/> is specified, the first HTTP endpoint found on the resource will be used.
    /// HTTP endpoints with an <c>https</c> scheme are preferred over those with an <c>http</c> scheme. If no HTTP endpoint
    /// is found on the resource, an exception will be thrown.
    /// </para>
    /// <para>
    /// The supplied <see cref="HttpCommandOptions.EndpointSelector"/> may return an endpoint from a different resource to that which the command is being added to.
    /// </para>
    /// <para>
    /// The command will not be enabled until the endpoint is allocated and the resource the endpoint is associated with is healthy.
    /// </para>
    /// <para>
    /// If <see cref="HttpCommandOptions.Method"/> is not specified, <c>POST</c> will be used.
    /// </para>
    /// <para>
    /// Specifying a <see cref="HttpCommandOptions.HttpClientName"/> will use that named <see cref="HttpClient"/> when sending the request. This allows you to configure the <see cref="HttpClient"/>
    /// instance with a specific handler, timeout, or other options using <see cref="HttpClientFactoryServiceCollectionExtensions.AddHttpClient(IServiceCollection, string)"/>.
    /// If <see cref="HttpCommandOptions.HttpClientName"/> is not specified, the default <see cref="HttpClient"/> will be used and its
    /// <see cref="HttpClient.Timeout"/> will be set to <see cref="Timeout.InfiniteTimeSpan"/>. Specify a named client to preserve its configured timeout.
    /// </para>
    /// <para>
    /// The <see cref="HttpCommandOptions.PrepareRequest"/> callback will be invoked to configure the request before it is sent. This can be used to add headers or a request payload
    /// before the request is sent.
    /// </para>
    /// <para>
    /// The <see cref="HttpCommandOptions.GetCommandResult"/> callback will be invoked after the response is received to determine the result of the command invocation. If this callback
    /// is not specified, the command will be considered successful if the response status code is in the 2xx range. Set
    /// <see cref="HttpCommandOptions.ResultMode"/> to flow the HTTP response body back to the command caller.
    /// </para>
    /// <example>
    /// Adds commands to a project resource that when invoked sends an HTTP POST request to an endpoint on a separate load generator resource, to generate load against the
    /// resource the command was executed against.
    /// <code lang="csharp">
    /// var loadGenerator = builder.AddDotnetProject("load", "../LoadGenerator/LoadGenerator.csproj");
    /// var loadGeneratorEndpoint = loadGenerator.GetEndpoint("https");
    /// var customerService = builder.AddDotnetProject("customer-service", "../CustomerService/CustomerService.csproj")
    ///     .WithHttpCommand("/stress?resource=customer-service&amp;requests=1000", "Apply load (1000)", endpointSelector: () => loadGeneratorEndpoint)
    ///     .WithHttpCommand("/stress?resource=customer-service&amp;requests=5000", "Apply load (5000)", endpointSelector: () => loadGeneratorEndpoint);
    /// loadGenerator.WithReference(customerService);
    /// </code>
    /// </example>
    /// <para>This method is not available in polyglot app hosts.</para>
    /// </remarks>
    [AspireExportIgnore(Reason = "Use the ATS-specific withHttpCommand export.")]
    public static IResourceBuilder<TResource> WithHttpCommand<TResource>(
        this IResourceBuilder<TResource> builder,
        string path,
        string displayName,
        Func<EndpointReference>? endpointSelector,
        string? commandName = null,
        HttpCommandOptions? commandOptions = null)
        where TResource : IResourceWithEndpoints
    {
        endpointSelector ??= DefaultEndpointSelector(builder);

        var endpoint = endpointSelector()
            ?? throw new DistributedApplicationException($"Could not create HTTP command for resource '{builder.Resource.Name}' as the endpoint selector returned null.");

        if (endpoint.Scheme != "http" && endpoint.Scheme != "https")
        {
            throw new DistributedApplicationException($"Could not create HTTP command for resource '{builder.Resource.Name}' as the endpoint with name '{endpoint.EndpointName}' and scheme '{endpoint.Scheme}' is not an HTTP endpoint.");
        }

        builder.ApplicationBuilder.Services.AddHttpClient();

        commandOptions ??= HttpCommandOptions.Default;
        commandOptions.Method ??= HttpMethod.Post;

        commandName ??= $"{endpoint.Resource.Name}-{endpoint.EndpointName}-http-{commandOptions.Method.Method.ToLowerInvariant()}-{path}";

        if (commandOptions.UpdateState is null)
        {
            commandOptions.UpdateState = context =>
            {
                var resourceState = context.ResourceSnapshot.State?.Text;
                var targetRunning = resourceState == KnownResourceStates.Running || resourceState == KnownResourceStates.RuntimeUnhealthy;
                return targetRunning ? ResourceCommandState.Enabled : ResourceCommandState.Disabled;
            };
        }

        builder.WithCommand(commandName, displayName,
            async context =>
            {
                if (!endpoint.IsAllocated)
                {
                    return new ExecuteCommandResult { Success = false, Message = "Endpoints are not yet allocated." };
                }
                var uri = new UriBuilder(endpoint.Url) { Path = path }.Uri;
                var httpClient = context.Services.GetRequiredService<IHttpClientFactory>().CreateClient(commandOptions.HttpClientName ?? Options.DefaultName);
                if (commandOptions.HttpClientName is null)
                {
                    // HTTP commands are user-cancelable and may legitimately run longer than HttpClient's 100-second default.
                    // The unnamed default client therefore has no timeout. A named client selects custom configuration,
                    // including its configured timeout.
                    httpClient.Timeout = Timeout.InfiniteTimeSpan;
                }
                var request = new HttpRequestMessage(commandOptions.Method, uri);
                if (commandOptions.PrepareRequest is not null)
                {
                    var requestContext = new HttpCommandRequestContext
                    {
                        Services = context.Services,
                        ResourceName = context.ResourceName,
                        Endpoint = endpoint,
                        CancellationToken = context.CancellationToken,
                        HttpClient = httpClient,
                        Arguments = context.Arguments,
                        Request = request
                    };
                    await commandOptions.PrepareRequest(requestContext).ConfigureAwait(false);
                }
                HttpResponseMessage? response = null;
                try
                {
                    response = await httpClient.SendAsync(request, context.CancellationToken).ConfigureAwait(false);
                    if (commandOptions.GetCommandResult is not null)
                    {
                        var resultContext = new HttpCommandResultContext
                        {
                            Services = context.Services,
                            ResourceName = context.ResourceName,
                            Endpoint = endpoint,
                            CancellationToken = context.CancellationToken,
                            HttpClient = httpClient,
                            Arguments = context.Arguments,
                            Response = response
                        };
                        return await commandOptions.GetCommandResult(resultContext).ConfigureAwait(false);
                    }

                    return await GetDefaultHttpCommandResultAsync(response, commandOptions, context.CancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
                {
                    return CommandResults.Canceled();
                }
                catch (Exception ex)
                {
                    return CommandResults.Failure(ex);
                }
                finally
                {
                    response?.Dispose();
                }
            },
            commandOptions);

        return builder;
    }

    /// <summary>
    /// Adds an HTTP resource command
    /// </summary>
    [AspireExport("withHttpCommand")]
    internal static IResourceBuilder<TResource> WithHttpCommandExport<TResource>(
        this IResourceBuilder<TResource> builder,
        string path,
        string displayName,
        HttpCommandExportOptions? options = null)
        where TResource : IResourceWithEndpoints
        => builder.WithHttpCommand(
            path,
            displayName,
            options?.EndpointName,
            options?.CommandName,
            CreateHttpCommandOptions(options));

    private static HttpCommandOptions? CreateHttpCommandOptions(HttpCommandExportOptions? exportOptions)
    {
        if (exportOptions is null)
        {
            return null;
        }

        var commandOptions = new HttpCommandOptions();
        if (exportOptions.CommandOptions is { } commonOptions)
        {
            ApplyCommandOptions(commandOptions, commonOptions);
        }

        commandOptions.Description = exportOptions.Description ?? commandOptions.Description;
        commandOptions.ConfirmationMessage = exportOptions.ConfirmationMessage ?? commandOptions.ConfirmationMessage;
        commandOptions.IconName = exportOptions.IconName ?? commandOptions.IconName;
        commandOptions.IconVariant = exportOptions.IconVariant ?? commandOptions.IconVariant;
        commandOptions.IsHighlighted = exportOptions.IsHighlighted || commandOptions.IsHighlighted;
        commandOptions.Method = !string.IsNullOrWhiteSpace(exportOptions.MethodName) ? new HttpMethod(exportOptions.MethodName) : null;
        commandOptions.ResultMode = exportOptions.ResultMode;
        if (exportOptions.PrepareRequest is { } prepareRequest)
        {
            commandOptions.PrepareRequest = async context =>
            {
                var requestData = await prepareRequest(new HttpCommandPrepareRequestContext
                {
                    ResourceName = context.ResourceName,
                    Endpoint = context.Endpoint,
                    CancellationToken = context.CancellationToken,
                    Arguments = context.Arguments
                }).ConfigureAwait(false);

                ApplyHttpCommandRequestExportData(context.Request, requestData);
            };
        }

        return commandOptions;
    }

    private static void ApplyHttpCommandRequestExportData(HttpRequestMessage request, HttpCommandRequestExportData requestData)
    {
        if (requestData is null)
        {
            throw new InvalidOperationException("The HTTP command prepare-request callback returned null.");
        }

        if (!string.IsNullOrWhiteSpace(requestData.MethodName))
        {
            request.Method = new HttpMethod(requestData.MethodName);
        }

        if (requestData.Content is not null)
        {
            request.Content = !string.IsNullOrWhiteSpace(requestData.ContentType)
                ? new StringContent(requestData.Content, Encoding.UTF8, requestData.ContentType)
                : new StringContent(requestData.Content, Encoding.UTF8);
        }
        else if (!string.IsNullOrWhiteSpace(requestData.ContentType))
        {
            throw new InvalidOperationException("HTTP command request content type cannot be specified without request content.");
        }

        if (requestData.Headers is null)
        {
            return;
        }

        foreach (var (name, value) in requestData.Headers)
        {
            if (!request.Headers.TryAddWithoutValidation(name, value) &&
                request.Content?.Headers.TryAddWithoutValidation(name, value) != true)
            {
                throw new InvalidOperationException($"HTTP command request header '{name}' could not be applied.");
            }
        }
    }

    internal static async Task<ExecuteCommandResult> GetDefaultHttpCommandResultAsync(HttpResponseMessage response, HttpCommandOptions commandOptions, CancellationToken cancellationToken)
    {
        var errorMessage = response.IsSuccessStatusCode
            ? null
            : $"Request failed with status code {response.StatusCode}";

        if (TryGetHttpCommandResultFormat(commandOptions.ResultMode, response.Content?.Headers.ContentType, out var resultFormat) &&
            response.Content is not null)
        {
            var result = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(result))
            {
                return errorMessage is null
                    ? new ExecuteCommandResult { Success = true, Data = new CommandResultData { Value = result, Format = resultFormat } }
                    : CommandResults.Failure(errorMessage, result, resultFormat);
            }
        }

        return errorMessage is null
            ? CommandResults.Success()
            : CommandResults.Failure(errorMessage);
    }

    private static bool TryGetHttpCommandResultFormat(HttpCommandResultMode resultMode, MediaTypeHeaderValue? contentType, out CommandResultFormat resultFormat)
    {
        resultFormat = default;

        switch (resultMode)
        {
            case HttpCommandResultMode.None:
                return false;
            case HttpCommandResultMode.Json:
                resultFormat = CommandResultFormat.Json;
                return true;
            case HttpCommandResultMode.Text:
                resultFormat = CommandResultFormat.Text;
                return true;
            case HttpCommandResultMode.Auto:
                return TryInferHttpCommandResultFormat(contentType, out resultFormat);
            default:
                throw new InvalidOperationException($"Unsupported {nameof(HttpCommandResultMode)} value '{resultMode}'.");
        }
    }

    internal static bool TryInferHttpCommandResultFormat(MediaTypeHeaderValue? contentType, out CommandResultFormat resultFormat)
    {
        switch (GetKnownHttpCommandResultContentType(contentType))
        {
            case KnownHttpCommandResultContentType.Json:
                resultFormat = CommandResultFormat.Json;
                return true;
            case KnownHttpCommandResultContentType.Text:
                resultFormat = CommandResultFormat.Text;
                return true;
            default:
                resultFormat = default;
                return false;
        }
    }

    private static KnownHttpCommandResultContentType GetKnownHttpCommandResultContentType(MediaTypeHeaderValue? contentType)
    {
        var mediaType = contentType?.MediaType;

        if (string.IsNullOrEmpty(mediaType))
        {
            return KnownHttpCommandResultContentType.None;
        }

        if (mediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase) ||
            mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase))
        {
            return KnownHttpCommandResultContentType.Json;
        }

        if (mediaType.StartsWith("text/", StringComparison.OrdinalIgnoreCase) ||
            mediaType.Equals("application/xml", StringComparison.OrdinalIgnoreCase) ||
            mediaType.EndsWith("+xml", StringComparison.OrdinalIgnoreCase) ||
            mediaType.Equals("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase))
        {
            return KnownHttpCommandResultContentType.Text;
        }

        return KnownHttpCommandResultContentType.None;
    }

    private enum KnownHttpCommandResultContentType
    {
        None,
        Json,
        Text
    }

    /// <summary>
    /// Adds a <see cref="CertificateAuthorityCollectionAnnotation"/> to the resource annotations to associate a certificate authority collection with the resource.
    /// This is used to configure additional trusted certificate authorities for the resource.
    /// Custom certificate trust is only applied in run mode; in publish mode resources will use their default certificate trust behavior.
    /// </summary>
    /// <typeparam name="TResource">The type of the resource.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="certificateAuthorityCollection">Additional certificates in a <see cref="CertificateAuthorityCollection"/> to treat as trusted certificate authorities for the resource.</param>
    /// <returns>The <see cref="IResourceBuilder{TResource}"/>.</returns>
    /// <remarks>
    /// <example>
    /// Add a certificate authority collection to a container resource.
    /// <code lang="csharp">
    /// var caCollection = builder.AddCertificateAuthorityCollection("my-cas")
    ///     .WithCertificatesFromFile("../my-ca.pem");
    ///
    /// var container = builder.AddContainer("my-service", "my-service:latest")
    ///     .WithCertificateAuthorityCollection(caCollection);
    /// </code>
    /// </example>
    /// <para>This method is not available in polyglot app hosts.</para>
    /// </remarks>
    [AspireExportIgnore(Reason = "CertificateAuthorityCollection — all companion With* methods require X509Certificate2, making the resource unusable in polyglot hosts.")]
    public static IResourceBuilder<TResource> WithCertificateAuthorityCollection<TResource>(this IResourceBuilder<TResource> builder, IResourceBuilder<CertificateAuthorityCollection> certificateAuthorityCollection)
        where TResource : IResourceWithEnvironment, IResourceWithArgs
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(certificateAuthorityCollection);

        var annotation = new CertificateAuthorityCollectionAnnotation
        {
            CertificateAuthorityCollections = { certificateAuthorityCollection.Resource },
        };
        if (builder.Resource.TryGetLastAnnotation<CertificateAuthorityCollectionAnnotation>(out var existingAnnotation))
        {
            foreach (var existingCollection in existingAnnotation.CertificateAuthorityCollections)
            {
                if (existingCollection != certificateAuthorityCollection.Resource)
                {
                    annotation.CertificateAuthorityCollections.Add(existingCollection);
                }
            }
            annotation.TrustDeveloperCertificates ??= existingAnnotation.TrustDeveloperCertificates;
            annotation.Scope ??= existingAnnotation.Scope;
        }

        return builder.WithAnnotation(annotation, ResourceAnnotationMutationBehavior.Replace);
    }

    /// <summary>
    /// Indicates whether developer certificates should be treated as trusted certificate authorities for the resource at run time.
    /// Currently this indicates trust for the ASP.NET Core developer certificate. The developer certificate will only be trusted
    /// when running in local development scenarios; in publish mode resources will use their default certificate trust.
    /// </summary>
    /// <typeparam name="TResource">The type of the resource.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="trust">Indicates whether the developer certificate should be treated as trusted.</param>
    /// <returns>The <see cref="IResourceBuilder{TResource}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <remarks>
    /// <example>
    /// Disable trust for app host managed developer certificate(s) for a container resource.
    /// <code lang="csharp">
    /// var container = builder.AddContainer("my-service", "my-service:latest")
    ///     .WithDeveloperCertificateTrust(false);
    /// </code>
    /// </example>
    /// <example>
    /// Disable automatic trust for app host managed developer certificate(s), but explicitly enable it for a specific resource.
    /// <code lang="csharp">
    /// var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions()
    /// {
    ///     Args = args,
    ///     TrustDeveloperCertificate = false,
    /// });
    /// var project = builder.AddDotnetProject("my-service", "../MyService/MyService.csproj")
    ///    .WithDeveloperCertificateTrust(true);
    /// </code>
    /// </example>
    /// </remarks>
    [AspireExport]
    public static IResourceBuilder<TResource> WithDeveloperCertificateTrust<TResource>(this IResourceBuilder<TResource> builder, bool trust)
        where TResource : IResourceWithEnvironment, IResourceWithArgs
    {
        ArgumentNullException.ThrowIfNull(builder);

        var annotation = new CertificateAuthorityCollectionAnnotation
        {
            TrustDeveloperCertificates = trust,
        };
        if (builder.Resource.TryGetLastAnnotation<CertificateAuthorityCollectionAnnotation>(out var existingAnnotation))
        {
            annotation.CertificateAuthorityCollections.AddRange(existingAnnotation.CertificateAuthorityCollections);
            annotation.TrustDeveloperCertificates ??= existingAnnotation.TrustDeveloperCertificates;
            annotation.Scope ??= existingAnnotation.Scope;
        }

        return builder.WithAnnotation(annotation, ResourceAnnotationMutationBehavior.Replace);
    }

    /// <summary>
    /// Sets the <see cref="CertificateTrustScope"/> for custom certificate authorities associated with the resource. The scope
    /// specifies how custom certificate authorities should be applied to a resource at run time in local development scenarios.
    /// Custom certificate trust is only applied in run mode; in publish mode resources will use their default certificate trust behavior.
    /// </summary>
    /// <ats-summary>Sets the certificate trust scope</ats-summary>
    /// <typeparam name="TResource">The type of the resource.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="scope">The scope to apply to custom certificate authorities associated with the resource.</param>
    /// <returns>The <see cref="IResourceBuilder{TResource}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <remarks>
    /// The default scope if not overridden is <see cref="CertificateTrustScope.Append"/> which means that custom certificate
    /// authorities should be appended to the default trusted certificate authorities for the resource. Setting the scope to
    /// <see cref="CertificateTrustScope.Override"/> indicates the set of certificates in referenced
    /// <see cref="CertificateAuthorityCollection"/> (and optionally Aspire developer certificiates) should be used as the
    /// exclusive source of trust for a resource.
    /// In all cases, this is a best effort implementation as not all resources support full customization of certificate
    /// trust.
    /// <example>
    /// Set the scope for custom certificate authorities to override the default trusted certificate authorities for a container resource.
    /// <code lang="csharp">
    /// var caCollection = builder.AddCertificateAuthorityCollection("my-cas")
    ///     .WithCertificate(new X509Certificate2("my-ca.pem"));
    ///
    /// var container = builder.AddContainer("my-service", "my-service:latest")
    ///     .WithCertificateAuthorityCollection(caCollection)
    ///     .WithCertificateTrustScope(CertificateTrustScope.Override);
    /// </code>
    /// </example>
    /// </remarks>
    [AspireExport]
    public static IResourceBuilder<TResource> WithCertificateTrustScope<TResource>(this IResourceBuilder<TResource> builder, CertificateTrustScope scope)
        where TResource : IResourceWithEnvironment, IResourceWithArgs
    {
        ArgumentNullException.ThrowIfNull(builder);

        var annotation = new CertificateAuthorityCollectionAnnotation
        {
            Scope = scope,
        };
        if (builder.Resource.TryGetLastAnnotation<CertificateAuthorityCollectionAnnotation>(out var existingAnnotation))
        {
            annotation.CertificateAuthorityCollections.AddRange(existingAnnotation.CertificateAuthorityCollections);
            annotation.TrustDeveloperCertificates ??= existingAnnotation.TrustDeveloperCertificates;
            annotation.Scope ??= existingAnnotation.Scope;
        }

        return builder.WithAnnotation(annotation, ResourceAnnotationMutationBehavior.Replace);
    }

    /// <summary>
    /// Adds a <see cref="CertificateTrustConfigurationCallbackAnnotation"/> to the resource annotations to associate a callback that
    /// is invoked when a resource needs to configure itself for custom certificate trust. May be called multiple times to register
    /// additional callbacks to append additional configuration.
    /// Custom certificate trust is only applied in run mode; in publish mode resources will use their default certificate trust behavior.
    /// </summary>
    /// <typeparam name="TResource">The type of the resource.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="callback">The callback to invoke when a resource needs to configure itself for custom certificate trust.</param>
    /// <returns>The updated resource builder.</returns>
    /// <remarks>
    /// <example>
    /// Add an environment variable that needs to reference the path to the certificate bundle for the container resource:
    /// <code lang="csharp">
    /// var container = builder.AddContainer("my-service", "my-service:latest")
    ///     .WithCertificateTrustConfigurationCallback(ctx =>
    ///     {
    ///         if (ctx.Scope != CertificateTrustScope.Append)
    ///         {
    ///             ctx.EnvironmentVariables["CUSTOM_CERTS_BUNDLE_ENV"] = ctx.CertificateBundlePath;
    ///         }
    ///         ctx.EnvironmentVariables["ADDITIONAL_CERTS_DIR_ENV"] = ctx.CertificateDirectoriesPath;
    ///     });
    /// </code>
    /// </example>
    /// <para>This method is not available in polyglot app hosts.</para>
    /// </remarks>
    [AspireExportIgnore(Reason = "CertificateTrustConfigurationCallbackAnnotationContext exposes IResource — not usable from polyglot hosts. Callback-free variant is exported.")]
    public static IResourceBuilder<TResource> WithCertificateTrustConfiguration<TResource>(this IResourceBuilder<TResource> builder, Func<CertificateTrustConfigurationCallbackAnnotationContext, Task> callback)
        where TResource : IResourceWithArgs, IResourceWithEnvironment
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(callback);

        return builder.WithAnnotation(new CertificateTrustConfigurationCallbackAnnotation(callback), ResourceAnnotationMutationBehavior.Replace);
    }

    /// <summary>
    /// Configures environment variables that point to Aspire-managed certificate trust paths.
    /// </summary>
    /// <typeparam name="TResource">The type of the resource.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="certificateBundleEnvironmentVariable">The environment variable that receives the certificate bundle path.</param>
    /// <param name="certificateDirectoriesEnvironmentVariable">The optional environment variable that receives the certificate directories path.</param>
    /// <returns>The updated resource builder.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    [AspireExport]
    internal static IResourceBuilder<TResource> WithCertificateTrustEnvironment<TResource>(
        this IResourceBuilder<TResource> builder,
        string certificateBundleEnvironmentVariable,
        string? certificateDirectoriesEnvironmentVariable = null)
        where TResource : IResourceWithArgs, IResourceWithEnvironment
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(certificateBundleEnvironmentVariable);

        if (certificateDirectoriesEnvironmentVariable is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(certificateDirectoriesEnvironmentVariable);
        }

        return builder.WithCertificateTrustConfiguration(context =>
        {
            context.EnvironmentVariables[certificateBundleEnvironmentVariable] = context.CertificateBundlePath;

            if (certificateDirectoriesEnvironmentVariable is not null)
            {
                context.EnvironmentVariables[certificateDirectoriesEnvironmentVariable] = context.CertificateDirectoriesPath;
            }

            return Task.CompletedTask;
        });
    }

    /// <summary>
    /// Indicates that a resource should use the developer certificate key pair for HTTPS endpoints at run time.
    /// Currently this indicates use of the ASP.NET Core developer certificate. The developer certificate will only be used
    /// when running in local development scenarios; in publish mode resources will use their default certificate configuration.
    /// </summary>
    /// <typeparam name="TResource">The type of the resource.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="password">A parameter specifying the password used to encrypt the certificate private key.</param>
    /// <returns>The <see cref="IResourceBuilder{TResource}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <remarks>
    /// <example>
    /// Use the developer certificate for HTTPS/TLS endpoints on a container resource:
    /// <code lang="csharp">
    /// builder.AddContainer("my-service", "my-image")
    ///     .WithHttpsDeveloperCertificate()
    /// </code>
    /// </example>
    /// </remarks>
    [AspireExport("withParameterHttpsDeveloperCertificate", MethodName = "withHttpsDeveloperCertificate")]
    public static IResourceBuilder<TResource> WithHttpsDeveloperCertificate<TResource>(this IResourceBuilder<TResource> builder, IResourceBuilder<ParameterResource>? password = null)
        where TResource : IResourceWithEnvironment, IResourceWithArgs
    {
        ArgumentNullException.ThrowIfNull(builder);

        var annotation = new HttpsCertificateAnnotation
        {
            UseDeveloperCertificate = true,
            Password = password?.Resource,
        };

        return builder.WithAnnotation(annotation, ResourceAnnotationMutationBehavior.Replace);
    }

    /// <summary>
    /// Associates an X.509 certificate key pair with the resource.
    /// This is used to configure the certificate presented by the resource for HTTPS/TLS endpoints.
    /// </summary>
    /// <typeparam name="TResource">The type of the resource.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="certificate">An <see cref="X509Certificate2"/> key pair to use for HTTPS/TLS endpoints on the resource.</param>
    /// <param name="password">A parameter specifying the password used to encrypt the certificate private key.</param>
    /// <returns>The <see cref="IResourceBuilder{TResource}"/>.</returns>
    /// <remarks>
    /// <para>
    /// Certificate configuration is applied at run time to resources that support HTTPS certificate configuration.
    /// This does not configure client certificate trust or change the resource's certificate configuration in publish mode.
    /// The optional password encrypts the exported private key; it is not the password used to load <paramref name="certificate"/>.
    /// </para>
    /// <example>
    /// Use a custom certificate for HTTPS/TLS endpoints on a container resource:
    /// <code lang="csharp">
    /// var certificate = new X509Certificate2("path/to/certificate.pfx", "password");
    /// builder.AddContainer("my-service", "my-image")
    ///    .WithHttpsCertificate(certificate);
    /// </code>
    /// </example>
    /// <para>This method is not available in polyglot app hosts. Use <see cref="WithHttpsDeveloperCertificate{TResource}"/> instead.</para>
    /// </remarks>
    [AspireExportIgnore(Reason = "Uses X509Certificate2 which is not ATS-compatible.")]
    public static IResourceBuilder<TResource> WithHttpsCertificate<TResource>(this IResourceBuilder<TResource> builder, X509Certificate2 certificate, IResourceBuilder<ParameterResource>? password = null)
        where TResource : IResourceWithEnvironment, IResourceWithArgs
    {
        ArgumentNullException.ThrowIfNull(builder);

        var annotation = new HttpsCertificateAnnotation
        {
            Certificate = certificate,
            Password = password?.Resource,
        };

        return builder.WithAnnotation(annotation, ResourceAnnotationMutationBehavior.Replace);
    }

    /// <summary>
    /// Disable HTTPS/TLS server certificate configuration for the resource. No HTTPS/TLS termination configuration will be applied.
    /// </summary>
    /// <typeparam name="TResource">The type of the resource.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <returns>The <see cref="IResourceBuilder{TResource}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <remarks>
    /// <example>
    /// Disable HTTPS certificate configuration for a Redis resource:
    /// <code lang="csharp">
    /// var redis = builder.AddRedis("cache")
    ///     .WithoutHttpsCertificate();
    /// </code>
    /// </example>
    /// </remarks>
    [AspireExport]
    public static IResourceBuilder<TResource> WithoutHttpsCertificate<TResource>(this IResourceBuilder<TResource> builder)
        where TResource : IResourceWithEnvironment, IResourceWithArgs
    {
        ArgumentNullException.ThrowIfNull(builder);

        var annotation = new HttpsCertificateAnnotation
        {
            Certificate = null,
            UseDeveloperCertificate = false,
        };

        return builder.WithAnnotation(annotation, ResourceAnnotationMutationBehavior.Replace);
    }

    /// <summary>
    /// Adds a callback that allows configuring the resource to use a specific HTTPS/TLS certificate key pair for server authentication.
    /// </summary>
    /// <typeparam name="TResource">The type of the resource.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="callback">The callback to configure the resource to use a certificate key pair.</param>
    /// <returns>The updated resource builder.</returns>
    /// <remarks>
    /// <example>
    /// Pass the path to the PFX certificate file to the container arguments.
    /// <code lang="csharp">
    /// builder.AddContainer("my-service", "my-image")
    ///     .WithHttpsCertificateConfiguration(ctx =>
    ///     {
    ///         ctx.Arguments.Add("--https-certificate-path");
    ///         ctx.Arguments.Add(ctx.PfxPath);
    ///         return Task.CompletedTask;
    ///     });
    /// </code>
    /// </example>
    /// </remarks>
    [Experimental("ASPIRECERTIFICATES001", UrlFormat = "https://aka.ms/aspire/diagnostics/{0}")]
    [AspireExport]
    public static IResourceBuilder<TResource> WithHttpsCertificateConfiguration<TResource>(this IResourceBuilder<TResource> builder, Func<HttpsCertificateConfigurationCallbackAnnotationContext, Task> callback)
        where TResource : IResourceWithEnvironment, IResourceWithArgs
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(callback);

        var annotation = new HttpsCertificateConfigurationCallbackAnnotation(callback);

        return builder.WithAnnotation(annotation, ResourceAnnotationMutationBehavior.Append);
    }

    /// <summary>
    /// Subscribes to the <see cref="BeforeStartEvent"/> and invokes the specified callback when an HTTPS certificate
    /// is determined to be available for the resource. This is used to conditionally update endpoint URI schemes or
    /// perform other HTTPS-related configuration at startup.
    /// </summary>
    /// <typeparam name="TResource">The type of the resource.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="callback">The callback to invoke when HTTPS is enabled. Receives an <see cref="HttpsEndpointUpdateCallbackContext"/>
    /// providing access to the service provider, resource, and application model.</param>
    /// <returns>The updated resource builder.</returns>
    /// <remarks>
    /// The callback is invoked when either:
    /// <list type="bullet">
    /// <item>No <see cref="HttpsCertificateAnnotation"/> is present and the <see cref="IDeveloperCertificateService"/> indicates
    /// that HTTPS should be used by default.</item>
    /// <item>An <see cref="HttpsCertificateAnnotation"/> is present that requests a developer certificate or provides a custom certificate.</item>
    /// </list>
    /// <example>
    /// Switch an endpoint to HTTPS when a certificate is available:
    /// <code lang="csharp">
    /// builder.SubscribeHttpsEndpointsUpdate(ctx =>
    /// {
    ///     builder.WithEndpoint("http", ep => ep.UriScheme = "https");
    /// });
    /// </code>
    /// </example>
    /// </remarks>
    [Experimental("ASPIRECERTIFICATES001", UrlFormat = "https://aka.ms/aspire/diagnostics/{0}")]
    [AspireExport]
    public static IResourceBuilder<TResource> SubscribeHttpsEndpointsUpdate<TResource>(this IResourceBuilder<TResource> builder, Action<HttpsEndpointUpdateCallbackContext> callback)
        where TResource : IResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(callback);

        var resource = builder.Resource;
        builder.ApplicationBuilder.OnBeforeStart((@event, cancellationToken) =>
        {
            var developerCertificateService = @event.Services.GetRequiredService<IDeveloperCertificateService>();

            bool addHttps = false;
            if (!resource.TryGetLastAnnotation<HttpsCertificateAnnotation>(out var annotation))
            {
                if (developerCertificateService.UseForHttps)
                {
                    addHttps = true;
                }
            }
            else if (annotation.UseDeveloperCertificate.GetValueOrDefault(developerCertificateService.UseForHttps) || annotation.Certificate is not null)
            {
                addHttps = true;
            }

            if (addHttps)
            {
                var context = new HttpsEndpointUpdateCallbackContext
                {
                    Services = @event.Services,
                    Resource = resource,
                    Model = @event.Model,
                    CancellationToken = cancellationToken,
                };

                callback(context);
            }

            return Task.CompletedTask;
        });

        return builder;
    }

    // These match the default endpoint names resulting from calling WithHttpsEndpoint or WithHttpEndpoint as well as the defaults
    // created for ASP.NET Core projects with the default launch settings added via AddProject. HTTPS is first so that we prefer it
    // if found.
    private static readonly string[] s_httpSchemes = ["https", "http"];

    private static Func<EndpointReference> NamedEndpointSelector<TResource>(IResourceBuilder<TResource> builder, string[] endpointNames, string errorDisplayNoun)
        where TResource : IResourceWithEndpoints
        => () =>
        {
            // Find a matching endpoint using those names and if not an HTTP endpoint or not found throw an exception.
            var endpoints = builder.Resource.GetEndpoints();
            EndpointReference? matchingEndpoint = null;

            foreach (var name in endpointNames)
            {
                matchingEndpoint = endpoints.FirstOrDefault(e => string.Equals(e.EndpointName, name, StringComparisons.EndpointAnnotationName));
                if (matchingEndpoint is not null)
                {
                    if (!s_httpSchemes.Contains(matchingEndpoint.Scheme, StringComparers.EndpointAnnotationUriScheme))
                    {
                        throw new DistributedApplicationException($"Could not create {errorDisplayNoun} for resource '{builder.Resource.Name}' as the endpoint with name '{matchingEndpoint.EndpointName}' and scheme '{matchingEndpoint.Scheme}' is not an HTTP endpoint.");
                    }
                    return matchingEndpoint;
                }
            }

            // No endpoint found with the specified names
            var endpointNamesString = string.Join(", ", endpointNames);
            throw new DistributedApplicationException($"Could not create {errorDisplayNoun} for resource '{builder.Resource.Name}' as no endpoint was found matching one of the specified names: {endpointNamesString}");
        };

    private static Func<EndpointReference> DefaultEndpointSelector<TResource>(IResourceBuilder<TResource> builder)
        where TResource : IResourceWithEndpoints
        => () =>
        {
            // Use the first HTTP endpoint (preferring HTTPS over HTTP), otherwise throw an exception if no endpoint is found.
            var endpoints = builder.Resource.GetEndpoints();
            EndpointReference? matchingEndpoint = null;

            foreach (var scheme in s_httpSchemes)
            {
                matchingEndpoint = endpoints.FirstOrDefault(e => string.Equals(e.EndpointName, scheme, StringComparisons.EndpointAnnotationUriScheme));
                if (matchingEndpoint is not null)
                {
                    return matchingEndpoint;
                }
            }

            throw new DistributedApplicationException($"Could not create HTTP command for resource '{builder.Resource.Name}' as it has no HTTP endpoints.");
        };

    /// <summary>
    /// Adds a <see cref="ResourceRelationshipAnnotation"/> to the resource annotations to add a relationship.
    /// </summary>
    /// <typeparam name="T">The type of the resource.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="resource">The resource that the relationship is to.</param>
    /// <param name="type">The relationship type.</param>
    /// <returns>A resource builder.</returns>
    /// <remarks>
    /// <para>
    /// The <c>WithRelationship</c> method is used to add relationships to the resource. Relationships are used to link
    /// resources together in UI. The <paramref name="type"/> indicates information about the relationship type.
    /// </para>
    /// <example>
    /// This example shows adding a relationship between two resources.
    /// <code lang="C#">
    /// var builder = DistributedApplication.CreateBuilder(args);
    /// var backend = builder.AddDotnetProject("backend", "../Backend/Backend.csproj");
    /// var manager = builder.AddDotnetProject("manager", "../Manager/Manager.csproj")
    ///                      .WithRelationship(backend.Resource, "Manager");
    /// </code>
    /// </example>
    /// <para>This method is not available in polyglot app hosts.</para>
    /// </remarks>
    [AspireExportIgnore(Reason = "Raw IResource interface — not ATS-compatible.")]
    public static IResourceBuilder<T> WithRelationship<T>(
        this IResourceBuilder<T> builder,
        IResource resource,
        string type) where T : IResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(resource);
        ArgumentNullException.ThrowIfNull(type);

        if (!builder.Resource.Annotations.OfType<ResourceRelationshipAnnotation>().Any(r => ReferenceEquals(r.Resource, resource) && r.Type == type))
        {
            builder.WithAnnotation(new ResourceRelationshipAnnotation(resource, type));
        }

        return builder;
    }

    /// <summary>
    /// Adds a relationship to another resource using its builder.
    /// </summary>
    /// <typeparam name="T">The type of the resource.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="resourceBuilder">The resource builder that the relationship is to.</param>
    /// <param name="type">The relationship type.</param>
    /// <returns>A resource builder.</returns>
    [AspireExport("withBuilderRelationship", MethodName = "withRelationship")]
    public static IResourceBuilder<T> WithRelationship<T>(
        this IResourceBuilder<T> builder,
        IResourceBuilder<IResource> resourceBuilder,
        string type) where T : IResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(resourceBuilder);

        return builder.WithRelationship(resourceBuilder.Resource, type);
    }

    /// <summary>
    /// Adds a <see cref="ResourceRelationshipAnnotation"/> to the resource annotations to add a reference to another resource.
    /// </summary>
    /// <typeparam name="T">The type of the resource.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="resource">The resource that the relationship is to.</param>
    /// <returns>A resource builder.</returns>
    /// <remarks>This method is not available in polyglot app hosts.</remarks>
    [AspireExportIgnore(Reason = "Raw IResource interface — not ATS-compatible.")]
    public static IResourceBuilder<T> WithReferenceRelationship<T>(
        this IResourceBuilder<T> builder,
        IResource resource) where T : IResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(resource);

        return builder.WithAnnotation(new ResourceRelationshipAnnotation(resource, KnownRelationshipTypes.Reference));
    }

    /// <summary>
    /// Walks the reference expression and adds <see cref="ResourceRelationshipAnnotation"/>s for all resources found in the expression.
    /// </summary>
    /// <typeparam name="T">The type of the resource.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="expression">The reference expression.</param>
    /// <returns>A resource builder.</returns>
    /// <remarks>This method is not available in polyglot app hosts.</remarks>
    [AspireExportIgnore(Reason = "Low-level relationship tracking — raw IResource interface, not intended for polyglot use.")]
    public static IResourceBuilder<T> WithReferenceRelationship<T>(
        this IResourceBuilder<T> builder,
        ReferenceExpression expression) where T : IResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(expression);

        WalkAndLinkResourceReferences(builder, expression.ValueProviders);

        return builder;
    }

    private static void WalkAndLinkResourceReferences<T>(IResourceBuilder<T> builder, IEnumerable<object> values)
        where T : IResource
    {
        var processed = new HashSet<object>();

        void AddReference(IResource resource)
        {
            builder.WithReferenceRelationship(resource);
        }

        void Walk(object value)
        {
            if (!processed.Add(value))
            {
                return;
            }

            if (value is IResource resource)
            {
                AddReference(resource);
            }
            else if (value is IResourceBuilder<IResource> resourceBuilder)
            {
                AddReference(resourceBuilder.Resource);
            }
            else if (value is IValueWithReferences valueWithReferences)
            {
                foreach (var reference in valueWithReferences.References)
                {
                    Walk(reference);
                }
            }
        }

        foreach (var value in values)
        {
            Walk(value);
        }
    }

    /// <summary>
    /// Adds a <see cref="ResourceRelationshipAnnotation"/> to the resource annotations to add a reference to another resource.
    /// </summary>
    /// <typeparam name="T">The type of the resource.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="resourceBuilder">The resource builder that the relationship is to.</param>
    /// <returns>A resource builder.</returns>
    /// <remarks>This method is not available in polyglot app hosts.</remarks>
    [AspireExportIgnore(Reason = "Low-level relationship tracking — raw IResource interface, not intended for polyglot use.")]
    public static IResourceBuilder<T> WithReferenceRelationship<T>(
        this IResourceBuilder<T> builder,
        IResourceBuilder<IResource> resourceBuilder) where T : IResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(resourceBuilder);

        return builder.WithAnnotation(new ResourceRelationshipAnnotation(resourceBuilder.Resource, KnownRelationshipTypes.Reference));
    }

    /// <summary>
    /// Adds a <see cref="ResourceRelationshipAnnotation"/> to the resource annotations to add a parent-child relationship.
    /// </summary>
    /// <ats-summary>Sets the parent relationship</ats-summary>
    /// <typeparam name="T">The type of the resource.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="parent">The parent of <paramref name="builder"/>.</param>
    /// <returns>A resource builder.</returns>
    /// <remarks>
    /// <para>
    /// The <c>WithParentRelationship</c> method is used to add parent relationships to the resource. Relationships are used to link
    /// resources together in UI.
    /// </para>
    /// <example>
    /// This example shows adding a relationship between two resources.
    /// <code lang="C#">
    /// var builder = DistributedApplication.CreateBuilder(args);
    /// var backend = builder.AddDotnetProject("backend", "../Backend/Backend.csproj");
    ///
    /// var frontend = builder.AddDotnetProject("frontend", "../Manager/Manager.csproj")
    ///                      .WithParentRelationship(backend);
    /// </code>
    /// </example>
    /// </remarks>
    /// <ats-remarks />
    [AspireExport("withBuilderParentRelationship", MethodName = "withParentRelationship")]
    public static IResourceBuilder<T> WithParentRelationship<T>(
        this IResourceBuilder<T> builder,
        IResourceBuilder<IResource> parent) where T : IResource
    {
        return builder.WithParentRelationship(parent.Resource);
    }

    /// <summary>
    /// Adds a <see cref="ResourceRelationshipAnnotation"/> to the resource annotations to add a parent-child relationship.
    /// </summary>
    /// <typeparam name="T">The type of the resource.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="parent">The parent of <paramref name="builder"/>.</param>
    /// <returns>A resource builder.</returns>
    /// <remarks>
    /// <para>
    /// The <c>WithParentRelationship</c> method is used to add parent relationships to the resource. Relationships are used to link
    /// resources together in UI.
    /// </para>
    /// <example>
    /// This example shows adding a relationship between two resources.
    /// <code lang="C#">
    /// var builder = DistributedApplication.CreateBuilder(args);
    /// var backend = builder.AddDotnetProject("backend", "../Backend/Backend.csproj");
    ///
    /// var frontend = builder.AddDotnetProject("frontend", "../Manager/Manager.csproj")
    ///                      .WithParentRelationship(backend.Resource);
    /// </code>
    /// </example>
    /// <para>This method is not available in polyglot app hosts. Use the IResourceBuilder overload instead.</para>
    /// </remarks>
    [AspireExportIgnore(Reason = "Raw IResource interface — not ATS-compatible.")]
    public static IResourceBuilder<T> WithParentRelationship<T>(
        this IResourceBuilder<T> builder,
        IResource parent) where T : IResource
    {
        return builder.WithRelationship(parent, KnownRelationshipTypes.Parent);
    }

    /// <summary>
    /// Adds a <see cref="ResourceRelationshipAnnotation"/> to the resource annotations to add a parent-child relationship.
    /// </summary>
    /// <ats-summary>Sets a child relationship</ats-summary>
    /// <typeparam name="T">The type of the resource.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="child">The child of <paramref name="builder"/>.</param>
    /// <returns>A resource builder.</returns>
    /// <remarks>
    /// <para>
    /// The <c>WithChildRelationship</c> method is used to add child relationships to the resource. Relationships are used to link
    /// resources together in UI.
    /// </para>
    /// <example>
    /// This example shows adding a relationship between two resources.
    /// <code lang="C#">
    /// var builder = DistributedApplication.CreateBuilder(args);
    ///
    /// var parameter = builder.AddParameter("parameter");
    ///
    /// var backend = builder.AddDotnetProject("backend", "../Backend/Backend.csproj")
    ///                      .WithChildRelationship(parameter);
    /// </code>
    /// </example>
    /// </remarks>
    /// <ats-remarks />
    [AspireExport("withBuilderChildRelationship", MethodName = "withChildRelationship")]
    public static IResourceBuilder<T> WithChildRelationship<T>(
        this IResourceBuilder<T> builder,
        IResourceBuilder<IResource> child) where T : IResource
    {
        child.WithRelationship(builder.Resource, KnownRelationshipTypes.Parent);
        return builder;
    }

    /// <summary>
    /// Adds a <see cref="ResourceRelationshipAnnotation"/> to the resource annotations to add a parent-child relationship.
    /// </summary>
    /// <typeparam name="T">The type of the resource.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="child">The child of <paramref name="builder"/>.</param>
    /// <returns>A resource builder.</returns>
    /// <remarks>
    /// <para>
    /// The <c>WithChildRelationship</c> method is used to add child relationships to the resource. Relationships are used to link
    /// resources together in UI.
    /// </para>
    /// <example>
    /// This example shows adding a relationship between two resources.
    /// <code lang="C#">
    /// var builder = DistributedApplication.CreateBuilder(args);
    ///
    /// var parameter = builder.AddParameter("parameter");
    ///
    /// var backend = builder.AddDotnetProject("backend", "../Backend/Backend.csproj")
    ///                     .WithChildRelationship(parameter.Resource);
    /// </code>
    /// </example>
    /// <para>This method is not available in polyglot app hosts. Use the IResourceBuilder overload instead.</para>
    /// </remarks>
    [AspireExportIgnore(Reason = "Raw IResource interface — not ATS-compatible.")]
    public static IResourceBuilder<T> WithChildRelationship<T>(
         this IResourceBuilder<T> builder,
         IResource child) where T : IResource
    {
        var childBuilder = builder.ApplicationBuilder.CreateResourceBuilder(child);
        return builder.WithChildRelationship(childBuilder);
    }

    /// <summary>
    /// Overrides the human-readable resource type label.
    /// </summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="resourceTypeDisplayName">The type label, such as Redis or PostgreSQL Server.</param>
    /// <returns>The resource builder.</returns>
    /// <remarks>
    /// When not specified, the resource class supplies the default label, falling back to the resource type.
    /// This setting affects the dashboard and CLI output, not resource identity, service discovery, or OpenTelemetry identity.
    /// Repeated calls replace the previous override.
    /// </remarks>
    /// <example>
    /// <code lang="C#">
    /// builder.AddProject&lt;Projects.Orders&gt;("orders").WithResourceTypeDisplayName("Orders API");
    /// </code>
    /// </example>
    /// <exception cref="ArgumentNullException">The builder is null.</exception>
    /// <exception cref="ArgumentException">The resource type display name is empty or whitespace.</exception>
    [AspireExport]
    public static IResourceBuilder<T> WithResourceTypeDisplayName<T>(this IResourceBuilder<T> builder, string resourceTypeDisplayName) where T : IResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceTypeDisplayName);

        return builder.WithAnnotation(new ResourceTypeDisplayNameAnnotation(resourceTypeDisplayName), ResourceAnnotationMutationBehavior.Replace);
    }

    /// <summary>
    /// Specifies the icon to use when displaying the resource in the dashboard.
    /// </summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="iconName">The name of the FluentUI icon to use. See https://aka.ms/fluentui-system-icons for available icons.</param>
    /// <param name="iconVariant">The variant of the icon (Regular or Filled). Defaults to Filled.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <remarks>
    /// <para>
    /// This method allows you to specify a custom FluentUI icon that will be displayed for the resource in the dashboard.
    /// If no custom icon is specified, the dashboard will use default icons based on the resource type.
    /// </para>
    /// <example>
    /// Set a Redis resource to use the Database icon:
    /// <code lang="C#">
    /// var redis = builder.AddContainer("redis", "redis:latest")
    ///     .WithIconName("Database");
    /// </code>
    /// </example>
    /// <example>
    /// Set a custom service to use a specific icon with Regular variant:
    /// <code lang="C#">
    /// var service = builder.AddDotnetProject("service", "../MyService/MyService.csproj")
    ///     .WithIconName("CloudArrowUp", IconVariant.Regular);
    /// </code>
    /// </example>
    /// </remarks>
    /// <ats-remarks />
    [AspireExport]
    public static IResourceBuilder<T> WithIconName<T>(this IResourceBuilder<T> builder, string iconName, IconVariant iconVariant = IconVariant.Filled) where T : IResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(iconName);

        return builder.WithAnnotation(new ResourceIconAnnotation(iconName, iconVariant), ResourceAnnotationMutationBehavior.Replace);
    }

    /// <summary>
    /// Specifies a custom SVG icon to display for the resource in the dashboard.
    /// </summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="iconPath">A path to an SVG file, relative to the AppHost directory or absolute.</param>
    /// <returns>The resource builder.</returns>
    /// <remarks>
    /// The file is read during AppHost configuration and its markup is included in resource updates. It must be a
    /// well-formed, UTF-8 encoded SVG document no larger than 64 KiB, without a document type declaration. The dashboard
    /// renders the icon as an image, so it keeps its original colors and any scripts or external references in it are
    /// ignored. The icon isn't applied to a resource whose state snapshot already specifies its own icon.
    /// Calling this method or <see cref="WithIconName{T}(IResourceBuilder{T}, string, IconVariant)"/> replaces the previous icon configuration.
    /// </remarks>
    /// <example>
    /// <code lang="C#">
    /// builder.AddRedis("cache").WithResourceIcon("./icons/redis.svg");
    /// </code>
    /// </example>
    [AspireExport]
    public static IResourceBuilder<T> WithResourceIcon<T>(this IResourceBuilder<T> builder, string iconPath) where T : IResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(iconPath);

        var path = Path.GetFullPath(iconPath, builder.ApplicationBuilder.AppHostDirectory);
        if (!string.Equals(Path.GetExtension(path), ".svg", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(MessageStrings.ResourceIconNotSvgFile, nameof(iconPath));
        }

        // Bound the allocation and transport payload: the markup is included in resource updates.
        // Use the open file's length because FileInfo reports 0 for a symbolic link on Windows.
        using var stream = File.OpenRead(path);
        if (stream.Length is 0 or > ResourceIconLimits.MaxSvgBytes)
        {
            throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, MessageStrings.ResourceIconInvalidSize, ResourceIconLimits.MaxSvgBytes / 1024), nameof(iconPath));
        }

        var content = new byte[stream.Length];
        stream.ReadExactly(content);
        var svg = DecodeIconSvg(content);
        ValidateIconSvg(svg, iconPath);

        return builder.WithAnnotation(new ResourceIconAnnotation(string.Empty) { IconSvg = svg }, ResourceAnnotationMutationBehavior.Replace);

        // The dashboard treats icon markup as untrusted and only renders it as an image, so this isn't a security
        // boundary. It reports a wrong or broken file while the AppHost starts, rather than as a broken image.
        static void ValidateIconSvg(string svg, string iconPath)
        {
            const string SvgNamespace = "http://www.w3.org/2000/svg";

            // Prohibit DTDs: they aren't needed for icons and allow entity expansion attacks while parsing.
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
            try
            {
                using var reader = XmlReader.Create(new StringReader(svg), settings);

                // The reader ignores the declared encoding because it reads a string, but the browser doesn't: it would
                // show garbled text for <?xml version="1.0" encoding="iso-8859-1"?>. The declaration and its encoding are optional.
                if (reader.Read() && reader.NodeType == XmlNodeType.XmlDeclaration
                    && reader.GetAttribute("encoding") is { } encoding && !string.Equals(encoding, "utf-8", StringComparison.OrdinalIgnoreCase))
                {
                    throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, MessageStrings.ResourceIconDeclaresOtherEncoding, encoding), nameof(iconPath));
                }

                if (reader.MoveToContent() != XmlNodeType.Element || reader.LocalName != "svg" || reader.NamespaceURI != SvgNamespace)
                {
                    throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, MessageStrings.ResourceIconInvalidRootElement, $"<svg xmlns=\"{SvgNamespace}\">"), nameof(iconPath));
                }

                // Read to the end so that malformed markup after the root start tag is reported too.
                while (reader.Read())
                {
                }
            }
            catch (XmlException ex)
            {
                throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, MessageStrings.ResourceIconNotWellFormed, iconPath, ex.Message), nameof(iconPath), ex);
            }
        }

        // The dashboard receives the markup as text and gives it to the browser as UTF-8, whatever the file's encoding was.
        static string DecodeIconSvg(byte[] content)
        {
            try
            {
                var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
                return encoding.GetString(content).TrimStart('\uFEFF');
            }
            catch (DecoderFallbackException ex)
            {
                throw new ArgumentException(MessageStrings.ResourceIconNotUtf8, nameof(iconPath), ex);
            }
        }
    }

    /// <summary>
    /// Configures the compute environment for the compute resource.
    /// </summary>
    /// <param name="builder">The compute resource builder.</param>
    /// <param name="computeEnvironmentResource">The compute environment resource to associate with the compute resource.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <remarks>
    /// This method allows associating a specific compute environment with the compute resource.
    /// </remarks>
    [AspireExport]
    public static IResourceBuilder<T> WithComputeEnvironment<T>(this IResourceBuilder<T> builder, IResourceBuilder<IComputeEnvironmentResource> computeEnvironmentResource)
        where T : IComputeResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(computeEnvironmentResource);

        builder.WithAnnotation(new ComputeEnvironmentAnnotation(computeEnvironmentResource.Resource));
        return builder;
    }

    /// <summary>
    /// Declares the resource's <em>launch tool arguments</em>: the tool-invocation prefix that hosts the program,
    /// for example <c>run ./cmd/api</c> for <c>go</c>, <c>-m flask</c> for <c>python</c>, or
    /// <c>tool exec &lt;package&gt; --yes --</c> for <c>dotnet</c>.
    /// </summary>
    /// <param name="builder">The resource builder.</param>
    /// <param name="callback">
    /// Callback that produces the launch tool arguments. It is invoked with an <em>empty</em>
    /// <see cref="CommandLineArgsCallbackContext.Args"/> list; everything it adds becomes the leading arguments.
    /// </param>
    /// <param name="ownedByLaunchConfigurationType">
    /// The debug launch configuration type that performs this tool invocation itself, for example "go" or "python"
    /// — the same value passed to <c>WithDebugSupport</c>. Leave this <see langword="null"/> (the default) when the
    /// prefix is not a debugging concern and must always be passed to the launched program.
    /// </param>
    /// <param name="showInCommandLine">
    /// Whether these arguments are part of the command line shown for the resource in the dashboard. Pass
    /// <see langword="false"/> for a prefix that is pure invocation plumbing the user did not write and cannot act on.
    /// </param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    /// <remarks>
    /// <para>
    /// Launch tool arguments are always placed ahead of every argument contributed by <c>WithArgs</c>, no matter when
    /// this method is called, and no <c>WithArgs</c> callback can observe or modify them. Declaring the tool
    /// invocation this way therefore avoids any dependency on the order in which resource builder methods are called.
    /// </para>
    /// <para>
    /// When <paramref name="ownedByLaunchConfigurationType"/> is supplied and the resource is launched by an IDE
    /// using a launch configuration of that type declared with <c>WithDebugSupport</c>, the launch configuration already
    /// carries the tool invocation, so these arguments are not passed to the launched program. In every other case
    /// — process execution, publish, when a launch configuration of a different type is active, or when Aspire
    /// synthesizes a compatibility project launch for a project resource that declares no launch configuration type
    /// or one the IDE does not support — they are part of the resource's command line.
    /// </para>
    /// <para>
    /// This has no effect on a container resource, which invokes its program through the image's <c>ENTRYPOINT</c>
    /// rather than through a local tool. That matters for executables published as a Dockerfile, because
    /// <see cref="ExecutableResourceBuilderExtensions.PublishAsDockerFile{T}(IResourceBuilder{T})"/> carries the
    /// executable's annotations over to the generated container resource.
    /// </para>
    /// <para>
    /// Calling this method more than once is allowed; the most recent declaration wins. It therefore declares a
    /// single tool invocation rather than accumulating one, which is why it is the integration's own description of
    /// how it launches the program, not a place for callers to append flags.
    /// </para>
    /// </remarks>
    [Experimental("ASPIREEXTENSION001", UrlFormat = "https://aka.ms/aspire/diagnostics/{0}")]
    [AspireExportIgnore(Reason = "Generic launch tool argument support is not part of the ATS surface.")]
    public static IResourceBuilder<T> WithLaunchToolArgs<T>(
        this IResourceBuilder<T> builder,
        Action<CommandLineArgsCallbackContext> callback,
        string? ownedByLaunchConfigurationType = null,
        bool showInCommandLine = true)
        where T : IResourceWithArgs
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(callback);

        return builder.WithLaunchToolArgs(
            ctx =>
            {
                callback(ctx);
                return Task.CompletedTask;
            },
            ownedByLaunchConfigurationType,
            showInCommandLine);
    }

    /// <summary>
    /// Asynchronously declares the resource's launch tool arguments.
    /// </summary>
    /// <param name="builder">The resource builder.</param>
    /// <param name="callback">
    /// Callback that produces the launch tool arguments. It is invoked with an empty
    /// <see cref="CommandLineArgsCallbackContext.Args"/> list.
    /// </param>
    /// <param name="ownedByLaunchConfigurationType">
    /// The debug launch configuration type that performs this tool invocation, or <see langword="null"/> when
    /// the prefix is always passed to the launched program.
    /// </param>
    /// <param name="showInCommandLine">Whether these arguments appear in the dashboard command line.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    /// <exception cref="ArgumentNullException">
    /// Thrown when <paramref name="builder"/> or <paramref name="callback"/> is null.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// Thrown when <paramref name="ownedByLaunchConfigurationType"/> is empty.
    /// </exception>
    /// <remarks>
    /// The ordering, IDE ownership, visibility, and replacement behavior is the same as the synchronous overload.
    /// </remarks>
    [Experimental("ASPIREEXTENSION001", UrlFormat = "https://aka.ms/aspire/diagnostics/{0}")]
    [AspireExportIgnore(Reason = "Generic launch tool argument support is not part of the ATS surface.")]
    public static IResourceBuilder<T> WithLaunchToolArgs<T>(
        this IResourceBuilder<T> builder,
        Func<CommandLineArgsCallbackContext, Task> callback,
        string? ownedByLaunchConfigurationType = null,
        bool showInCommandLine = true)
        where T : IResourceWithArgs
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(callback);

        if (ownedByLaunchConfigurationType is not null)
        {
            ArgumentException.ThrowIfNullOrEmpty(ownedByLaunchConfigurationType);
        }

        return builder.WithAnnotation(new LaunchToolArgsCallbackAnnotation(
            callback,
            ownedByLaunchConfigurationType,
            showInCommandLine));
    }

    /// <summary>
    /// Adds support for debugging the resource in an IDE or extension host.
    /// </summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <typeparam name="TLaunchConfiguration">The launch configuration type produced for the resource, typically derived from <see cref="ExecutableLaunchConfiguration"/>.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="launchConfigurationProducer">A callback that receives the launch mode and produces the complete launch configuration handed to the IDE.</param>
    /// <param name="launchConfigurationType">The type tag of the launch configuration sent to the IDE.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <exception cref="ArgumentException">
    /// <typeparamref name="TLaunchConfiguration"/> is a <see cref="Task"/> or <see cref="ValueTask"/>. Use an
    /// asynchronous overload instead so the task result, rather than the task itself, becomes the launch configuration.
    /// </exception>
    /// <remarks>
    /// Registering debug support is synchronous. Aspire invokes <paramref name="launchConfigurationProducer"/>
    /// later only for executable creations where this debug-support annotation is active, including restarts and replicas.
    /// The callback does not run for unsupported debug sessions, publish mode, or inactive annotations superseded by
    /// a later <see cref="SupportsDebuggingAnnotation"/>.
    /// </remarks>
    [OverloadResolutionPriority(-1)]
    [Experimental("ASPIREEXTENSION001", UrlFormat = "https://aka.ms/aspire/diagnostics/{0}")]
    [AspireExportIgnore(Reason = "Generic debug launch configuration support is not part of the ATS surface.")]
    public static IResourceBuilder<T> WithDebugSupport<T, TLaunchConfiguration>(
        this IResourceBuilder<T> builder,
        Func<string, TLaunchConfiguration> launchConfigurationProducer,
        string launchConfigurationType)
        where T : IResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(launchConfigurationProducer);

        if (typeof(Task).IsAssignableFrom(typeof(TLaunchConfiguration)) || IsValueTask(typeof(TLaunchConfiguration)))
        {
            throw new ArgumentException(
                $"The launch configuration producer returns '{typeof(TLaunchConfiguration)}'. An asynchronous producer must bind to an asynchronous {nameof(WithDebugSupport)} overload " +
                $"either by accepting the launch mode and a {nameof(CancellationToken)} or by accepting a {nameof(LaunchConfigurationCallbackContext)}; otherwise the task itself is used as the launch configuration.",
                nameof(launchConfigurationProducer));
        }

        return builder.WithDebugSupport(
            (mode, _) => Task.FromResult(launchConfigurationProducer(mode)),
            launchConfigurationType);

        static bool IsValueTask(Type type)
            => type == typeof(ValueTask) || (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(ValueTask<>));
    }

    /// <summary>
    /// Adds support for asynchronously producing an IDE launch configuration for the resource.
    /// </summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <typeparam name="TLaunchConfiguration">The launch configuration type produced for the resource, typically derived from <see cref="ExecutableLaunchConfiguration"/>.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="launchConfigurationProducer">A callback that receives the launch mode and cancellation token.</param>
    /// <param name="launchConfigurationType">The type tag of the launch configuration sent to the IDE.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <remarks>
    /// Use this overload when producing the launch configuration requires asynchronous work. Aspire invokes the
    /// producer after resolving the execution configuration and may invoke it several times for the same resource.
    /// </remarks>
    [Experimental("ASPIREEXTENSION001", UrlFormat = "https://aka.ms/aspire/diagnostics/{0}")]
    [AspireExportIgnore(Reason = "Generic debug launch configuration support is not part of the ATS surface.")]
    public static IResourceBuilder<T> WithDebugSupport<T, TLaunchConfiguration>(
        this IResourceBuilder<T> builder,
        Func<string, CancellationToken, Task<TLaunchConfiguration>> launchConfigurationProducer,
        string launchConfigurationType)
        where T : IResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(launchConfigurationProducer);

        return builder.WithDebugSupport(
            context => launchConfigurationProducer(context.Mode, context.CancellationToken),
            launchConfigurationType);
    }

    /// <summary>
    /// Adds support for producing an IDE launch configuration from the resolved executable environment.
    /// </summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <typeparam name="TLaunchConfiguration">The launch configuration type produced for the resource, typically derived from <see cref="ExecutableLaunchConfiguration"/>.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="launchConfigurationProducer">
    /// A callback that receives the resolved environment variables and asynchronously produces the complete
    /// launch configuration handed to the IDE.
    /// </param>
    /// <param name="launchConfigurationType">The type tag of the launch configuration sent to the IDE.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <remarks>
    /// Aspire invokes <paramref name="launchConfigurationProducer"/> after resolving the execution configuration for
    /// each executable creation. A producer that completes synchronously should return its result with
    /// <see cref="Task.FromResult{TResult}(TResult)"/>. Process execution does not generally require a producer, but
    /// Aspire can still invoke a supported non-<c>project</c> producer for a process executable so it can contribute
    /// launch metadata.
    /// </remarks>
    /// <example>
    /// Produce a launch configuration using a resolved environment variable:
    /// <code language="csharp">
    /// internal sealed class MyToolLaunchConfiguration() : ExecutableLaunchConfiguration("mytool")
    /// {
    ///     public string? TargetDirectory { get; set; }
    /// }
    ///
    /// builder.AddExecutable("tool", "mytool", ".")
    ///     .WithDebugSupport(
    ///         context =>
    ///         {
    ///             context.EnvironmentVariables.TryGetValue("MYTOOL_TARGET_DIR", out var targetDirectory);
    ///             return Task.FromResult(new MyToolLaunchConfiguration
    ///             {
    ///                 Mode = context.Mode,
    ///                 TargetDirectory = targetDirectory
    ///             });
    ///         },
    ///         launchConfigurationType: "mytool");
    /// </code>
    /// </example>
    [Experimental("ASPIREEXTENSION001", UrlFormat = "https://aka.ms/aspire/diagnostics/{0}")]
    [AspireExportIgnore(Reason = "Generic debug launch configuration support is not part of the ATS surface.")]
    public static IResourceBuilder<T> WithDebugSupport<T, TLaunchConfiguration>(
        this IResourceBuilder<T> builder,
        Func<LaunchConfigurationCallbackContext, Task<TLaunchConfiguration>> launchConfigurationProducer,
        string launchConfigurationType)
        where T : IResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(launchConfigurationProducer);

        if (!builder.ApplicationBuilder.ExecutionContext.IsRunMode)
        {
            return builder;
        }

        return builder.WithAnnotation(SupportsDebuggingAnnotation.Create(
            builder.Resource.Name,
            launchConfigurationType,
            launchConfigurationProducer));
    }

    /// <summary>
    /// Adds VS Code-compatible debug metadata for an executable resource.
    /// </summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="launchConfigurationType">The launch configuration type understood by the extension.</param>
    /// <param name="scriptPath">The script path, relative to the executable working directory when not rooted.</param>
    /// <param name="runtimeExecutable">The optional runtime executable to use in the launch configuration.</param>
    /// <param name="launchMethod">The optional launch method to use in the launch configuration.</param>
    /// <returns>The resource builder.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    [AspireExport]
    internal static IResourceBuilder<T> WithExecutableDebugSupport<T>(
        this IResourceBuilder<T> builder,
        string launchConfigurationType,
        string scriptPath,
        string? runtimeExecutable = null,
        string? launchMethod = null)
        where T : ExecutableResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(launchConfigurationType);
        ArgumentException.ThrowIfNullOrWhiteSpace(scriptPath);

        var workingDirectory = Path.GetFullPath(builder.Resource.WorkingDirectory);

        return builder.WithDebugSupport(
            mode => new AtsExecutableLaunchConfiguration(launchConfigurationType)
            {
                Mode = mode,
                ScriptPath = Path.GetFullPath(scriptPath, workingDirectory),
                RuntimeExecutable = runtimeExecutable ?? launchConfigurationType,
                WorkingDirectory = workingDirectory,
                LaunchMethod = launchMethod ?? "direct"
            },
            launchConfigurationType);
    }

    /// <summary>
    /// Adds a HTTP probe to the resource.
    /// </summary>
    /// <typeparam name="T">Type of resource.</typeparam>
    /// <param name="builder">Resource builder.</param>
    /// <param name="type">Type of the probe.</param>
    /// <param name="path">The path to be used.</param>
    /// <param name="initialDelaySeconds">The initial delay before calling the probe endpoint for the first time.</param>
    /// <param name="periodSeconds">The period between each probe.</param>
    /// <param name="timeoutSeconds">Number of seconds after which the probe times out.</param>
    /// <param name="failureThreshold">Number of failures in a row before considers that the overall check has failed.</param>
    /// <param name="successThreshold">Minimum consecutive successes for the probe to be considered successful after having failed.</param>
    /// <param name="endpointName">The name of the endpoint to be used for the probe.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    /// <remarks>
    /// <para>
    /// This method allows you to specify a probe and implicit adds an http health check to the resource based on probe parameters.
    /// </para>
    /// <example>
    /// For example add a probe to a resource in this way:
    /// <code lang="C#">
    /// var service = builder.AddDotnetProject("service", "../MyService/MyService.csproj")
    ///     .WithHttpProbe(ProbeType.Liveness, "/health");
    /// </code>
    /// Is the same of writing:
    /// <code lang="C#">
    /// var service = builder.AddDotnetProject("service", "../MyService/MyService.csproj")
    ///     .WithHttpProbe(ProbeType.Liveness, "/health")
    ///     .WithHttpHealthCheck("/health");
    /// </code>
    /// </example>
    /// <para>This method is not available in polyglot app hosts. The parameter name 'type' is a reserved keyword in Go and Rust.</para>
    /// </remarks>
    [AspireExportIgnore(Reason = "Use the ATS export stub with renamed probeType parameter instead.")]
    public static IResourceBuilder<T> WithHttpProbe<T>(this IResourceBuilder<T> builder, ProbeType type, string? path = null, int? initialDelaySeconds = null, int? periodSeconds = null, int? timeoutSeconds = null, int? failureThreshold = null, int? successThreshold = null, string? endpointName = null)
        where T : IResourceWithEndpoints, IResourceWithProbes
    {
        ArgumentNullException.ThrowIfNull(builder);

        var endpointSelector = endpointName is not null
            ? NamedEndpointSelector(builder, [endpointName], "HTTP probe")
            : NamedEndpointSelector(builder, s_httpSchemes, "HTTP probe");

        return builder.WithHttpProbe(type, endpointSelector, path, initialDelaySeconds, periodSeconds, timeoutSeconds, failureThreshold, successThreshold);
    }

    /// <summary>
    /// ATS export stub for <see cref="WithHttpProbe{T}(IResourceBuilder{T}, ProbeType, string?, int?, int?, int?, int?, int?, string?)"/>
    /// with renamed parameter to avoid reserved keyword conflicts in Go and Rust.
    /// </summary>
    /// <ats-summary>Adds an HTTP health probe to the resource</ats-summary>
    [AspireExport("withHttpProbe")]
    internal static IResourceBuilder<T> WithHttpProbeExport<T>(this IResourceBuilder<T> builder, ProbeType probeType, string? path = null, int? initialDelaySeconds = null, int? periodSeconds = null, int? timeoutSeconds = null, int? failureThreshold = null, int? successThreshold = null, string? endpointName = null)
        where T : IResourceWithEndpoints, IResourceWithProbes
    {
        return builder.WithHttpProbe(probeType, path, initialDelaySeconds, periodSeconds, timeoutSeconds, failureThreshold, successThreshold, endpointName);
    }

    /// <summary>
    /// Adds a HTTP probe to the resource.
    /// </summary>
    /// <typeparam name="T">Type of resource.</typeparam>
    /// <param name="builder">Resource builder.</param>
    /// <param name="type">Type of the probe.</param>
    /// <param name="endpointSelector">The selector used to get endpoint reference.</param>
    /// <param name="path">The path to be used.</param>
    /// <param name="initialDelaySeconds">The initial delay before calling the probe endpoint for the first time.</param>
    /// <param name="periodSeconds">The period between each probe.</param>
    /// <param name="timeoutSeconds">Number of seconds after which the probe times out.</param>
    /// <param name="failureThreshold">Number of failures in a row before considers that the overall check has failed.</param>
    /// <param name="successThreshold">Minimum consecutive successes for the probe to be considered successful after having failed.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    /// <remarks>
    /// <para>
    /// This method allows you to specify a probe and implicit adds an http health check to the resource based on probe parameters.
    /// </para>
    /// <example>
    /// For example add a probe to a resource in this way:
    /// <code lang="C#">
    /// var service = builder.AddDotnetProject("service", "../MyService/MyService.csproj")
    ///     .WithHttpProbe(ProbeType.Liveness, "/health");
    /// </code>
    /// Is the same of writing:
    /// <code lang="C#">
    /// var service = builder.AddDotnetProject("service", "../MyService/MyService.csproj")
    ///     .WithHttpProbe(ProbeType.Liveness, "/health")
    ///     .WithHttpHealthCheck("/health");
    /// </code>
    /// </example>
    /// <para>This method is not available in polyglot app hosts. Use the endpointName-based overload instead.</para>
    /// </remarks>
    [AspireExportIgnore(Reason = "Func<EndpointReference> delegate — not ATS-compatible.")]
    public static IResourceBuilder<T> WithHttpProbe<T>(this IResourceBuilder<T> builder, ProbeType type, Func<EndpointReference>? endpointSelector, string? path = null, int? initialDelaySeconds = null, int? periodSeconds = null, int? timeoutSeconds = null, int? failureThreshold = null, int? successThreshold = null)
        where T : IResourceWithEndpoints, IResourceWithProbes
    {
        endpointSelector ??= DefaultEndpointSelector(builder);

        var endpoint = endpointSelector() ?? throw new DistributedApplicationException($"Could not create HTTP probe for resource '{builder.Resource.Name}' as the endpoint selector returned null.");
        var endpointProbeAnnotation = new EndpointProbeAnnotation
        {
            Type = type,
            EndpointReference = endpoint,
            Path = path ?? "/",
            InitialDelaySeconds = initialDelaySeconds ?? 5,
            PeriodSeconds = periodSeconds ?? 5,
            TimeoutSeconds = timeoutSeconds ?? 1,
            FailureThreshold = failureThreshold ?? 3,
            SuccessThreshold = successThreshold ?? 1,
        };

        return builder
            .WithProbe(endpointProbeAnnotation)
            .WithHttpHealthCheck(endpointSelector, path);
    }

    /// <summary>
    /// Adds a probe to the resource to check its health state.
    /// </summary>
    /// <typeparam name="T">Type of resource.</typeparam>
    /// <param name="builder">Resource builder.</param>
    /// <param name="probeAnnotation">Probe annotation to add to resource.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    private static IResourceBuilder<T> WithProbe<T>(this IResourceBuilder<T> builder, ProbeAnnotation probeAnnotation) where T : IResourceWithProbes
    {
        // Replace existing annotation with the same type
        if (builder.Resource.Annotations.OfType<ProbeAnnotation>().SingleOrDefault(a => a.Type == probeAnnotation.Type) is { } existingAnnotation)
        {
            builder.Resource.Annotations.Remove(existingAnnotation);
        }

        return builder.WithAnnotation(probeAnnotation);
    }

    /// <summary>
    /// Exclude the resource from MCP operations using the Aspire MCP server. The resource is excluded from results that return resources, console logs and telemetry.
    /// </summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    [AspireExport]
    public static IResourceBuilder<T> ExcludeFromMcp<T>(this IResourceBuilder<T> builder) where T : IResource
    {
        ArgumentNullException.ThrowIfNull(builder);

        return builder.WithAnnotation(new ExcludeFromMcpAnnotation());
    }

    /// <summary>
    /// Hides the resource from default resource lists.
    /// </summary>
    /// <ats-summary>Hides the resource from default resource lists</ats-summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <remarks>
    /// Use this method to hide resources that are implementation details and should never be displayed by default.
    /// Hidden resources can still be accessed directly by their name, by using <c>Show hidden resources</c> toggle in the dashboard or by using <c>aspire describe --include-hidden</c> from the CLI.
    /// </remarks>
    [AspireExport]
    public static IResourceBuilder<T> WithHidden<T>(this IResourceBuilder<T> builder) where T : IResource
    {
        ArgumentNullException.ThrowIfNull(builder);

        return builder.WithAnnotation(new HiddenAnnotation(HiddenBehavior.Always), ResourceAnnotationMutationBehavior.Replace);
    }

    /// <summary>
    /// Hides the resource from default resource lists after it completes successfully.
    /// </summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="exitCode">The completion exit code to treat as successful.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <remarks>
    /// This method is useful for one-off resources such as setup scripts, migrations, or build steps that should remain visible while running
    /// and then be hidden after successful completion.
    /// Hidden resources can still be accessed directly by their name, by using <c>Show hidden resources</c> toggle in the dashboard or by using <c>aspire describe --include-hidden</c> from the CLI.
    /// </remarks>
    [AspireExportIgnore(Reason = "Use ATS-friendly overload that supports a single exit code or multiple exit codes.")]
    public static IResourceBuilder<T> WithHiddenOnCompletion<T>(this IResourceBuilder<T> builder, int exitCode) where T : IResource
    {
        ArgumentNullException.ThrowIfNull(builder);

        return builder.WithAnnotation(new HiddenAnnotation(HiddenBehavior.OnCompletion) { SuccessfulExitCodes = [exitCode] }, ResourceAnnotationMutationBehavior.Replace);
    }

    /// <summary>
    /// Hides the resource from default resource lists after it completes successfully.
    /// </summary>
    /// <ats-summary>Hides the resource from default resource lists after successful completion</ats-summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="exitCode">The completion exit code to treat as successful. Defaults to <c>0</c>.</param>
    /// <param name="exitCodes">Completion exit codes to treat as successful. If no values are provided, <c>0</c> is used.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <remarks>
    /// This method is useful for one-off resources such as setup scripts, migrations, or build steps that should remain visible while running
    /// and then be hidden after successful completion.
    /// Hidden resources can still be accessed directly by their name, by using <c>Show hidden resources</c> toggle in the dashboard or by using <c>aspire describe --include-hidden</c> from the CLI.
    /// </remarks>
    [AspireExport("withHiddenOnCompletion")]
    internal static IResourceBuilder<T> WithHiddenOnCompletionExport<T>(this IResourceBuilder<T> builder, int? exitCode = null, int[]? exitCodes = null) where T : IResource
    {
        ArgumentNullException.ThrowIfNull(builder);

        return exitCodes is not null
            ? WithHiddenOnCompletionCore(builder, exitCodes)
            : WithHiddenOnCompletionCore(builder, exitCode is null ? [] : [exitCode.Value]);
    }

    /// <summary>
    /// Hides the resource from default resource lists after it completes successfully.
    /// </summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="exitCodes">Completion exit codes to treat as successful. If no values are provided, <c>0</c> is used.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <remarks>
    /// This method is useful for one-off resources such as setup scripts, migrations, or build steps that should remain visible while running
    /// and then be hidden after successful completion.
    /// Hidden resources can still be accessed directly by their name, by using <c>Show hidden resources</c> toggle in the dashboard or by using <c>aspire describe --include-hidden</c> from the CLI.
    /// </remarks>
    [AspireExportIgnore(Reason = "Uses params array overload; use ATS-friendly overload for polyglot SDKs.")]
    public static IResourceBuilder<T> WithHiddenOnCompletion<T>(this IResourceBuilder<T> builder, params int[] exitCodes) where T : IResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(exitCodes);

        return WithHiddenOnCompletionCore(builder, exitCodes);
    }

    private static IResourceBuilder<T> WithHiddenOnCompletionCore<T>(IResourceBuilder<T> builder, IReadOnlyList<int> exitCodes) where T : IResource
    {
        return builder.WithAnnotation(new HiddenAnnotation(HiddenBehavior.OnCompletion) { SuccessfulExitCodes = exitCodes.Count > 0 ? [.. exitCodes] : [0] }, ResourceAnnotationMutationBehavior.Replace);
    }

    /// <summary>
    /// Adds a callback to configure container image push options for the resource.
    /// </summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="callback">The callback to configure push options.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="builder"/> or <paramref name="callback"/> is <c>null</c>.</exception>
    /// <remarks>
    /// This method allows customization of how container images are named and tagged when pushed to a registry.
    /// The callback receives a <see cref="ContainerImagePushOptionsCallbackContext"/> that provides access to the resource
    /// and the <see cref="ContainerImagePushOptions"/> that can be modified.
    /// Multiple callbacks can be registered on the same resource, and they will be invoked in the order they were added.
    /// </remarks>
    /// <example>
    /// Configure a custom image name and tag for a container resource:
    /// <code>
    /// var container = builder.AddContainer("myapp", "myapp:latest")
    ///     .WithImagePushOptions(context =>
    ///     {
    ///         context.Options.RemoteImageName = "myorg/myapp";
    ///         context.Options.RemoteImageTag = "v1.0.0";
    ///     });
    /// </code>
    /// </example>
    [Experimental("ASPIREPIPELINES003", UrlFormat = "https://aka.ms/aspire/diagnostics#{0}")]
    [AspireExportIgnore(Reason = "Polyglot AppHosts use the async callback overload.")]
    public static IResourceBuilder<T> WithImagePushOptions<T>(
        this IResourceBuilder<T> builder,
        Action<ContainerImagePushOptionsCallbackContext> callback)
        where T : IComputeResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(callback);

        return builder.WithAnnotation(new ContainerImagePushOptionsCallbackAnnotation(callback));
    }

    /// <summary>
    /// Adds an asynchronous callback to configure container image push options for the resource.
    /// </summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="callback">The asynchronous callback to configure push options.</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="builder"/> or <paramref name="callback"/> is <c>null</c>.</exception>
    /// <remarks>
    /// This method allows customization of how container images are named and tagged when pushed to a registry using an asynchronous callback.
    /// Use this overload when the callback needs to perform asynchronous operations such as retrieving configuration values from external sources.
    /// The callback receives a <see cref="ContainerImagePushOptionsCallbackContext"/> that provides access to the resource
    /// and the <see cref="ContainerImagePushOptions"/> that can be modified.
    /// Multiple callbacks can be registered on the same resource, and they will be invoked in the order they were added.
    /// </remarks>
    /// <example>
    /// Configure image options asynchronously by retrieving values from configuration:
    /// <code>
    /// var container = builder.AddContainer("myapp", "myapp:latest")
    ///     .WithImagePushOptions(async context =>
    ///     {
    ///         var config = await GetConfigurationAsync();
    ///         context.Options.RemoteImageName = config.ImageName;
    ///         context.Options.RemoteImageTag = config.ImageTag;
    ///     });
    /// </code>
    /// </example>
    [Experimental("ASPIREPIPELINES003", UrlFormat = "https://aka.ms/aspire/diagnostics#{0}")]
    [AspireExport]
    public static IResourceBuilder<T> WithImagePushOptions<T>(
        this IResourceBuilder<T> builder,
        Func<ContainerImagePushOptionsCallbackContext, Task> callback)
        where T : IComputeResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(callback);

        return builder.WithAnnotation(new ContainerImagePushOptionsCallbackAnnotation(callback));
    }

    /// <summary>
    /// Sets the remote image name (without registry endpoint or tag) for container push operations.
    /// </summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="remoteImageName">The remote image name (e.g., "myapp" or "myorg/myapp").</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="builder"/> or <paramref name="remoteImageName"/> is <c>null</c>.</exception>
    /// <remarks>
    /// This is a convenience method that registers a callback to set the <see cref="ContainerImagePushOptions.RemoteImageName"/> property.
    /// The remote image name should not include the registry endpoint or tag. Those are managed separately.
    /// This method can be combined with <see cref="WithRemoteImageTag{T}"/> to fully customize the image reference.
    /// </remarks>
    /// <ats-remarks>
    /// Use this with <c>withRemoteImageTag</c> to fully customize the image reference used for container push operations.
    /// </ats-remarks>
    /// <example>
    /// Set a custom remote image name for a container:
    /// <code>
    /// var container = builder.AddContainer("myapp", "myapp:latest")
    ///     .WithRemoteImageName("myorg/myapp");
    /// </code>
    /// </example>
    [Experimental("ASPIREPIPELINES003", UrlFormat = "https://aka.ms/aspire/diagnostics#{0}")]
    [AspireExport]
    public static IResourceBuilder<T> WithRemoteImageName<T>(
        this IResourceBuilder<T> builder,
        string remoteImageName)
        where T : IComputeResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(remoteImageName);

        return builder.WithImagePushOptions(context =>
        {
            context.Options.RemoteImageName = remoteImageName;
        });
    }

    /// <summary>
    /// Sets the remote image tag for container push operations.
    /// </summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="remoteImageTag">The remote image tag (e.g., "latest", "v1.0.0").</param>
    /// <returns>The <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="builder"/> or <paramref name="remoteImageTag"/> is <c>null</c>.</exception>
    /// <remarks>
    /// This is a convenience method that registers a callback to set the <see cref="ContainerImagePushOptions.RemoteImageTag"/> property.
    /// The tag can be any valid container image tag such as version numbers, environment names, or deployment identifiers.
    /// This method can be combined with <see cref="WithRemoteImageName{T}"/> to fully customize the image reference.
    /// </remarks>
    /// <ats-remarks>
    /// Use this with <c>withRemoteImageName</c> to fully customize the image reference used for container push operations.
    /// </ats-remarks>
    /// <example>
    /// Set a specific version tag for a container:
    /// <code>
    /// var container = builder.AddContainer("myapp", "myapp:latest")
    ///     .WithRemoteImageTag("v1.0.0");
    /// </code>
    /// </example>
    [Experimental("ASPIREPIPELINES003", UrlFormat = "https://aka.ms/aspire/diagnostics#{0}")]
    [AspireExport]
    public static IResourceBuilder<T> WithRemoteImageTag<T>(
        this IResourceBuilder<T> builder,
        string remoteImageTag)
        where T : IComputeResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(remoteImageTag);

        return builder.WithImagePushOptions(context =>
        {
            context.Options.RemoteImageTag = remoteImageTag;
        });
    }

    private sealed class AtsExecutableLaunchConfiguration(string type)
    {
        [JsonPropertyName("type")]
        public string Type { get; } = type;

        [JsonPropertyName("mode")]
        public string Mode { get; init; } = string.Empty;

        [JsonPropertyName("script_path")]
        public string ScriptPath { get; init; } = string.Empty;

        [JsonPropertyName("runtime_executable")]
        public string RuntimeExecutable { get; init; } = string.Empty;

        [JsonPropertyName("working_directory")]
        public string WorkingDirectory { get; init; } = string.Empty;

        [JsonPropertyName("launch_method")]
        public string LaunchMethod { get; init; } = string.Empty;
    }
}
