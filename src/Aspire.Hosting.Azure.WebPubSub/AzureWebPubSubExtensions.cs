// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIREAZURE003 // Type is for evaluation purposes only and is subject to change or removal in future updates. Suppress this diagnostic to proceed.

using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Aspire.Dashboard.Model;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Azure;
using Aspire.Hosting.Azure.WebPubSub;
using Aspire.Hosting.Pipelines;
using Azure.Provisioning;
using Azure.Provisioning.Expressions;
using Azure.Provisioning.WebPubSub;

namespace Aspire.Hosting;

/// <summary>
/// Provides extension methods for adding the Azure Web PubSub resources to the application model.
/// </summary>
public static class AzureWebPubSubExtensions
{
    /// <summary>
    /// Adds an Azure Web PubSub resource to the application model.
    /// Change sku: WithParameter("sku", "Standard_S1")
    /// Change capacity: WithParameter("capacity", 2)
    /// </summary>
    /// <param name="builder">The <see cref="IDistributedApplicationBuilder"/>.</param>
    /// <param name="name">The name of the resource. This name will be used as the connection string name when referenced in a dependency.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <remarks>
    /// By default references to the Azure Web PubSub resource will be assigned the following roles:
    ///
    /// - <see cref="WebPubSubBuiltInRole.WebPubSubServiceOwner"/>
    ///
    /// These can be replaced by calling <see cref="WithRoleAssignments{T}(IResourceBuilder{T}, IResourceBuilder{AzureWebPubSubResource}, WebPubSubBuiltInRole[])"/>.
    /// </remarks>
    /// <ats-remarks />
    [AspireExport]
    public static IResourceBuilder<AzureWebPubSubResource> AddAzureWebPubSub(this IDistributedApplicationBuilder builder, [ResourceName] string name)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(name);

        builder.AddAzureProvisioning();

        var configureInfrastructure = (AzureResourceInfrastructure infrastructure) =>
        {
            var azureResource = (AzureWebPubSubResource)infrastructure.AspireResource;

            // Check if this Web PubSub service has a private endpoint (via annotation)
            var hasPrivateEndpoint = azureResource.HasAnnotationOfType<PrivateEndpointTargetAnnotation>();

            var service = AzureProvisioningResource.CreateExistingOrNewProvisionableResource(infrastructure,
                (identifier, name) =>
                {
                    var resource = WebPubSubService.FromExisting(identifier);
                    resource.Name = name;
                    return resource;
                },
                (infrastructure) =>
                {
                    // Supported values are Free_F1 Standard_S1 Premium_P1
                    var skuParameter = new ProvisioningParameter("sku", typeof(string))
                    {
                        Value = "Free_F1"
                    };
                    infrastructure.Add(skuParameter);

                    // Supported values are 1 2 5 10 20 50 100
                    var capacityParameter = new ProvisioningParameter("capacity", typeof(int))
                    {
                        Value = new BicepValue<int>(1)
                    };
                    infrastructure.Add(capacityParameter);

                    var svc = new WebPubSubService(infrastructure.AspireResource.GetBicepIdentifier())
                    {
                        IsLocalAuthDisabled = true,
                        Sku = new BillingInfoSku()
                        {
                            Name = skuParameter,
                            Capacity = capacityParameter
                        },
                        Tags = { { "aspire-resource-name", infrastructure.AspireResource.Name } }
                    };

                    // When using private endpoints, disable public network access.
                    if (hasPrivateEndpoint)
                    {
                        svc.PublicNetworkAccess = "Disabled";
                    }

                    return svc;
                }
            );

            infrastructure.Add(new ProvisioningOutput("endpoint", typeof(string)) { Value = BicepFunction.Interpolate($"https://{service.HostName}") });

            // We need to output name to externalize role assignments.
            infrastructure.Add(new ProvisioningOutput("name", typeof(string)) { Value = service.Name.ToBicepExpression() });

            // Output the resource id for private endpoint support.
            infrastructure.Add(new ProvisioningOutput("id", typeof(string)) { Value = service.Id.ToBicepExpression() });
        };

        var resource = new AzureWebPubSubResource(name, configureInfrastructure);
        return builder.AddResource(resource)
            .WithIconName("MailMultiple")
            .WithDefaultRoleAssignments(WebPubSubBuiltInRole.GetBuiltInRoleName,
                WebPubSubBuiltInRole.WebPubSubServiceOwner);
    }

    /// <summary>
    /// Configures Azure Web PubSub to run locally using the emulator container.
    /// </summary>
    /// <param name="builder">The Azure Web PubSub resource builder.</param>
    /// <param name="configureContainer">An optional callback to configure the emulator container.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{AzureWebPubSubResource}"/>.</returns>
    /// <remarks>
    /// This method has no effect when publishing. Hub event handlers are configured in the emulator,
    /// but event handler authentication is not supported.
    /// </remarks>
    /// <example>
    /// <code lang="csharp">
    /// var webPubSub = builder.AddAzureWebPubSub("webpubsub")
    ///     .RunAsEmulator();
    /// var chat = webPubSub.AddHub("chat");
    /// builder.AddDotnetProject("api", "../Api/Api.csproj").WithReference(chat);
    /// </code>
    /// </example>
    [AspireExport(RunSyncOnBackgroundThread = true)]
    public static IResourceBuilder<AzureWebPubSubResource> RunAsEmulator(
        this IResourceBuilder<AzureWebPubSubResource> builder,
        Action<IResourceBuilder<AzureWebPubSubEmulatorResource>>? configureContainer = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

        if (builder.ApplicationBuilder.ExecutionContext.IsPublishMode)
        {
            return builder;
        }

        builder.WithAnnotation(new EmulatorResourceAnnotation())
            .WithEndpoint(name: "emulator", targetPort: 8080, scheme: "http")
            .WithAnnotation(new ContainerImageAnnotation
            {
                Registry = WebPubSubEmulatorContainerImageTags.Registry,
                Image = WebPubSubEmulatorContainerImageTags.Image,
                Tag = WebPubSubEmulatorContainerImageTags.Tag
            });

        // Hubs are configured inside the emulator container rather than provisioned in Azure.
        foreach (var hub in builder.Resource.Hubs.Values)
        {
            MarkHubAsEmulated(hub);
        }

        var surrogate = new AzureWebPubSubEmulatorResource(builder.Resource);
        var surrogateBuilder = builder.ApplicationBuilder.CreateResourceBuilder(surrogate);
        surrogateBuilder.WithEnvironment("WebPubSub__AccessKey", AzureWebPubSubResource.EmulatorAccessKey)
            .WithEnvironment(context =>
            {
                // File callbacks are opaque to dependency discovery. Expose the URL expressions so
                // Aspire allocates the callback endpoints on the container network before creating files.
                var index = 0;
                foreach (var hub in builder.Resource.Hubs.Values)
                {
                    foreach (var handler in hub.EventHandlers)
                    {
                        context.EnvironmentVariables[$"WEBPUBSUB_EVENT_HANDLER_URL_{index++}"] = handler.url;
                    }
                }
            })
            .WithContainerFiles("/app", async (_, cancellationToken) =>
            {
                // JSON preserves hub names containing '__', which environment configuration treats as separators.
                // Read settings at startup so AddHub/AddEventHandler can follow RunAsEmulator.
                var hubs = new JsonObject();
                var valueContext = new ValueProviderContext
                {
                    Caller = builder.Resource,
                    ExecutionContext = builder.ApplicationBuilder.ExecutionContext
                };
                foreach (var hub in builder.Resource.Hubs.Values)
                {
                    var handlers = new JsonArray();
                    foreach (var (url, userEvents, systemEvents, auth) in hub.EventHandlers)
                    {
                        if (auth is not null)
                        {
                            throw new NotSupportedException($"The Web PubSub emulator does not support event handler authentication for hub '{hub.HubName}'.");
                        }

                        handlers.Add(new JsonObject
                        {
                            ["UrlTemplate"] = await url.GetValueAsync(valueContext, cancellationToken).ConfigureAwait(false),
                            ["EventPattern"] = userEvents,
                            ["SystemEvents"] = new JsonArray((systemEvents ?? []).Select(e => (JsonNode?)JsonValue.Create(e)).ToArray())
                        });
                    }
                    hubs[hub.HubName] = new JsonObject { ["EventHandlers"] = handlers };
                }

                var config = new JsonObject { ["WebPubSub"] = new JsonObject { ["Hubs"] = hubs } };
                return [new ContainerFile { Name = "appsettings.json", Contents = config.ToJsonString() }];
            });

        if (configureContainer is not null)
        {
            configureContainer(surrogateBuilder);
        }

        return builder.WithHttpHealthCheck("/api/health", endpointName: "emulator");
    }

    /// <summary>
    /// Add hub settings
    /// </summary>
    /// <param name="builder">The builder for the distributed application.</param>
    /// <param name="hubName">The hub name. Hub name is case-insensitive.</param>
    /// <returns></returns>
    /// <remarks>This overload is not available in polyglot app hosts. Use the named hub overload instead.</remarks>
    [AspireExportIgnore(Reason = "Use the AddHub overload with the optional hubName parameter instead.")]
    public static IResourceBuilder<AzureWebPubSubHubResource> AddHub(this IResourceBuilder<AzureWebPubSubResource> builder, [ResourceName] string hubName)
    {
        return AddHub(builder, hubName, hubName);
    }

    /// <summary>
    /// Adds an Azure Web Pub Sub hub resource to the application model.
    /// </summary>
    /// <param name="builder">The Azure WebPubSub resource builder.</param>
    /// <param name="name">The name of the Azure WebPubSub Hub resource.</param>
    /// <param name="hubName">The name of the Azure WebPubSub Hub. If not provided, this defaults to the same value as <paramref name="name"/>.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <remarks>
    /// The hub is provisioned by its own Bicep module after the Web PubSub service. Resources that reference
    /// the hub receive the service endpoint and hub name and depend only on the service, so the hub's
    /// event handlers can call back into them. Calling this method again with the same hub name returns the
    /// existing hub resource.
    /// </remarks>
    /// <ats-remarks />
    /// <example>
    /// <code lang="csharp">
    /// var webPubSub = builder.AddAzureWebPubSub("webpubsub");
    /// var chat = webPubSub.AddHub("chat");
    /// var api = builder.AddProject&lt;Projects.Api&gt;("api")
    ///     .WithExternalHttpEndpoints()
    ///     .WithReference(chat);
    /// chat.AddEventHandler($"{api.GetEndpoint("https")}/eventhandler/{{event}}");
    /// </code>
    /// </example>
    [AspireExport]
    public static IResourceBuilder<AzureWebPubSubHubResource> AddHub(this IResourceBuilder<AzureWebPubSubResource> builder, [ResourceName] string name, string? hubName = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(name);

        // Use the resource name as the hub name if it's not provided
        hubName ??= name;

        ModelName.ValidateName(nameof(Resource), name);

        if (builder.Resource.Hubs.TryGetValue(hubName, out var existingHub))
        {
            return builder.ApplicationBuilder.CreateResourceBuilder(existingHub);
        }

        var hubResource = new AzureWebPubSubHubResource(name, hubName, builder.Resource)
        {
            IsPublishMode = builder.ApplicationBuilder.ExecutionContext.IsPublishMode
        };
        builder.Resource.Hubs[hubName] = hubResource;

        if (builder.Resource.IsEmulator)
        {
            MarkHubAsEmulated(hubResource);
        }

        if (builder.ApplicationBuilder.ExecutionContext.IsPublishMode)
        {
            // Request deployed URLs at BeforeStartEvent rather than in AddEventHandler so that an
            // AzureDeployedEndpointUrlAnnotation the app host adds explicitly (for example, routing the
            // callback through an ingress) takes precedence regardless of call order. BeforeStartEvent
            // is raised before the compute environments' prepare steps fill in the annotation URLs and
            // before any module's Bicep is generated and cached.
            builder.ApplicationBuilder.Eventing.Subscribe<BeforeStartEvent>((_, _) =>
            {
                foreach (var handler in hubResource.EventHandlers)
                {
                    RequestDeployedEndpointUrls(handler.url);
                }

                return Task.CompletedTask;
            });
        }

        // Provisioning dependencies are normally discovered from the module's Bicep parameters, but
        // that template is generated and cached before deployment targets are prepared, when handler
        // URLs still resolve through the compute environment. Depend explicitly on each referenced
        // app's deployment target (and any ingress resource that supplies its URL) so the hub waits
        // for, and fails with, the app's provisioning step instead of an implicit wait inside it.
        hubResource.Annotations.Add(new PipelineConfigurationAnnotation(context =>
        {
            var provisionSteps = context.GetSteps(hubResource, WellKnownPipelineTags.ProvisionInfrastructure);
            var handlerEndpoints = new List<EndpointReference>();
            var handlerOutputs = new List<BicepOutputReference>();
            foreach (var handler in hubResource.EventHandlers)
            {
                CollectEndpointReferences(handler.url, handlerEndpoints, urlEndpoints: null);
                CollectOutputReferences(handler.url, handlerOutputs);
            }

            // A handler URL can be an explicit ingress output, for example
            // frontDoor.Resource.GetEndpointUrl("api"). The ingress is provisioned against the app's
            // predicted address, so it does not wait for the app. Wait for the apps the ingress
            // references so callbacks are not registered against a backend that does not exist yet.
            foreach (var output in handlerOutputs)
            {
                foreach (var relationship in output.Resource.Annotations.OfType<ResourceRelationshipAnnotation>())
                {
                    if (relationship.Type == KnownRelationshipTypes.Reference &&
                        relationship.Resource.GetDeploymentTargetAnnotation()?.DeploymentTarget is { } deploymentTarget)
                    {
                        provisionSteps.DependsOn(context.GetSteps(deploymentTarget, WellKnownPipelineTags.ProvisionInfrastructure));
                    }
                }
            }

            foreach (var endpoint in handlerEndpoints)
            {
                if (endpoint.Resource.GetDeploymentTargetAnnotation()?.DeploymentTarget is { } deploymentTarget)
                {
                    provisionSteps.DependsOn(context.GetSteps(deploymentTarget, WellKnownPipelineTags.ProvisionInfrastructure));
                }

                foreach (var annotation in endpoint.Resource.Annotations.OfType<AzureDeployedEndpointUrlAnnotation>())
                {
                    if (annotation.Url is { } url && string.Equals(annotation.EndpointName, endpoint.EndpointName, StringComparison.OrdinalIgnoreCase))
                    {
                        provisionSteps.DependsOn(context.GetSteps(url.Resource, WellKnownPipelineTags.ProvisionInfrastructure));
                    }
                }
            }
        }));

        return builder.ApplicationBuilder.AddResource(hubResource);
    }

    private static void MarkHubAsEmulated(AzureWebPubSubHubResource hub)
    {
        if (!hub.HasAnnotationOfType<EmulatorResourceAnnotation>())
        {
            hub.Annotations.Add(new EmulatorResourceAnnotation());
        }
    }

    /// <summary>
    /// Add event handler setting with expression
    /// </summary>
    /// <param name="builder">The builder for a Web PubSub hub.</param>
    /// <param name="urlTemplateExpression">The expression to evaluate the URL template configured for the event handler.</param>
    /// <param name="userEventPattern">The user event pattern for the event handler.</param>
    /// <param name="systemEvents">The system events for the event handler.</param>
    /// <param name="authSettings">The auth settings configured for the event handler.</param>
    /// <returns></returns>
    /// <remarks>This overload is not available in polyglot app hosts. Configure Web PubSub event handlers without auth settings in polyglot app hosts.</remarks>
    #pragma warning disable RS0026 // Do not add multiple public overloads with optional parameters
    [AspireExportIgnore(Reason = "ExpressionInterpolatedStringHandler and UpstreamAuthSettings are not ATS-compatible. Use the polyglot overload without auth settings instead.")]
    public static IResourceBuilder<AzureWebPubSubHubResource> AddEventHandler(
        this IResourceBuilder<AzureWebPubSubHubResource> builder,
#pragma warning restore RS0026 // Do not add multiple public overloads with optional parameters
        ReferenceExpression.ExpressionInterpolatedStringHandler urlTemplateExpression,
        string userEventPattern = "*",
        string[]? systemEvents = null,
        UpstreamAuthSettings? authSettings = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(userEventPattern);

        var urlExpression = ReferenceExpression.Create(urlTemplateExpression);

        return AddEventHandler(builder, urlExpression, userEventPattern, systemEvents, authSettings);
    }

    /// <summary>
    /// Add event handler setting with expression
    /// </summary>
    /// <param name="builder">The builder for a Web PubSub hub.</param>
    /// <param name="urlExpression">The expression to evaluate the URL template configured for the event handler.</param>
    /// <param name="userEventPattern">The user event pattern for the event handler.</param>
    /// <param name="systemEvents">The system events for the event handler.</param>
    /// <param name="authSettings">The auth settings configured for the event handler.</param>
    /// <returns></returns>
    /// <remarks>This overload is not available in polyglot app hosts. Configure Web PubSub event handlers without auth settings in polyglot app hosts.</remarks>
    #pragma warning disable RS0026 // Do not add multiple public overloads with optional parameters
    [AspireExportIgnore(Reason = "UpstreamAuthSettings is not ATS-compatible. Use the polyglot overload without auth settings instead.")]
    public static IResourceBuilder<AzureWebPubSubHubResource> AddEventHandler(
        this IResourceBuilder<AzureWebPubSubHubResource> builder,
#pragma warning restore RS0026 // Do not add multiple public overloads with optional parameters
        ReferenceExpression urlExpression,
        string userEventPattern = "*",
        string[]? systemEvents = null,
        UpstreamAuthSettings? authSettings = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(urlExpression);
        ArgumentException.ThrowIfNullOrEmpty(userEventPattern);

        builder.Resource.EventHandlers.Add((urlExpression, userEventPattern, systemEvents, authSettings));

        return builder;
    }

    /// <summary>
    /// Adds an event handler to an Azure Web PubSub hub.
    /// </summary>
    /// <param name="builder">The builder for a Web PubSub hub.</param>
    /// <param name="urlExpression">The expression to evaluate the URL template configured for the event handler.</param>
    /// <param name="userEventPattern">The user event pattern for the event handler.</param>
    /// <param name="systemEvents">The system events for the event handler.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{AzureWebPubSubHubResource}"/>.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    [AspireExport("addEventHandlerWithoutAuth", MethodName = "addEventHandler")]
    internal static IResourceBuilder<AzureWebPubSubHubResource> AddEventHandlerForPolyglot(
        this IResourceBuilder<AzureWebPubSubHubResource> builder,
        ReferenceExpression urlExpression,
        string userEventPattern = "*",
        string[]? systemEvents = null)
    {
        return AddEventHandler(builder, urlExpression, userEventPattern, systemEvents, authSettings: null);
    }

    // Builds the hub module. In ARM, event handlers are properties of the
    // 'Microsoft.SignalRService/webPubSub/hubs' child resource, so the hub is declared against the
    // existing service and can be provisioned after the apps its event handlers call:
    //
    //   webpubsub (service) -> app (receives service endpoint + hub name) -> hub (handler URLs)
    internal static void ConfigureHubInfrastructure(AzureResourceInfrastructure infrastructure)
    {
        var hubResource = (AzureWebPubSubHubResource)infrastructure.AspireResource;
        var parent = hubResource.Parent;

        // Hubs are child resources, so they must be declared in the service's scope. Generate the
        // service's template first because customization callbacks and existing-resource
        // annotations finalize its Scope there, then deploy this module to the same scope.
        _ = parent.GetBicepTemplateString();
        if (parent.Scope is { } parentScope)
        {
            hubResource.Scope = parentScope;
        }
        else if (parent.TryGetLastAnnotation<ExistingAzureResourceAnnotation>(out var existing) && existing.ResourceGroup is { } resourceGroup)
        {
            hubResource.Scope = existing.Subscription is { } subscription
                ? new AzureBicepResourceScope(resourceGroup, subscription)
                : new AzureBicepResourceScope(resourceGroup);
        }

        var service = (WebPubSubService)parent.AddAsExistingResource(infrastructure);

        var hubName = hubResource.HubName;
        var isExisting = hubResource.TryGetLastAnnotation<ExistingAzureResourceAnnotation>(out var existingHub);

        // An existing hub is only referenced, so Bicep cannot apply event handlers to it. Fail instead
        // of publishing a deployment that silently drops the configured handlers.
        if (isExisting && hubResource.EventHandlers.Count > 0)
        {
            throw new InvalidOperationException(
                $"Web PubSub hub '{hubResource.Name}' is configured as an existing resource and cannot also configure event handlers. " +
                "Remove the event handlers or configure them on the existing hub directly.");
        }

        var hub = AzureProvisioningResource.CreateExistingOrNewProvisionableResource(
            infrastructure,
            (identifier, name) =>
            {
                var resource = WebPubSubHub.FromExisting(identifier);
                resource.Name = name;
                resource.Parent = service;
                return resource;
            },
            _ => new WebPubSubHub(hubResource.GetBicepIdentifier())
            {
                Name = hubName,
                Parent = service,
                Properties = new WebPubSubHubProperties()
            });

        if (isExisting)
        {
            // Consumers read an output-backed existing name from this module rather than from the module
            // that produced it, so they don't depend on that resource. See AzureWebPubSubHubResource.
            if (existingHub!.Name is BicepOutputReference)
            {
                infrastructure.Add(new ProvisioningOutput("name", typeof(string)) { Value = hub.Name.ToBicepExpression() });
            }

            return;
        }

        for (var i = 0; i < hubResource.EventHandlers.Count; i++)
        {
            var (urlExpression, userEvents, systemEvents, auth) = hubResource.EventHandlers[i];

            BicepValue<string> urlParameter;
            // A conditional expression has no manifest expressions but is not a literal.
            if (!urlExpression.IsConditional && urlExpression.ManifestExpressions.Count == 0)
            {
                // when urlExpression is literal string, simply add. Format escapes braces for string.Format
                // ({{event}}); ValueExpression is the URL template as written ({event}).
                urlParameter = urlExpression.ValueExpression;
            }
            else
            {
                var parameter = new ProvisioningParameter(Infrastructure.NormalizeBicepIdentifier($"{hubName}_url_{i}"), typeof(string));
                infrastructure.Add(parameter);
                hubResource.Parameters[parameter.BicepIdentifier] = hubResource.IsPublishMode
                    ? ResolveDeployedEndpoints(urlExpression)
                    : urlExpression;
                urlParameter = parameter;
            }

            hub.Properties.EventHandlers.Add(GetWebPubSubEventHandler(urlParameter, userEvents, systemEvents, auth));
        }
    }

    // Requested before Bicep generation because each module's Bicep is generated once and cached;
    // a request made while generating the hub module could arrive after the app module was generated.
    private static void RequestDeployedEndpointUrls(ReferenceExpression urlExpression)
    {
        var urlEndpoints = new List<EndpointReference>();
        CollectEndpointReferences(urlExpression, endpoints: null, urlEndpoints);

        foreach (var endpoint in urlEndpoints)
        {
            // Several hubs or handlers can call the same endpoint; one annotation (and output) serves them all.
            var alreadyRequested = endpoint.Resource.Annotations.OfType<AzureDeployedEndpointUrlAnnotation>()
                .Any(a => string.Equals(a.EndpointName, endpoint.EndpointName, StringComparison.OrdinalIgnoreCase));
            if (!alreadyRequested)
            {
                endpoint.Resource.Annotations.Add(new AzureDeployedEndpointUrlAnnotation(endpoint.EndpointName));
            }
        }
    }

    // Collects every endpoint referenced by a handler URL into 'endpoints', and the endpoints whose
    // full URL is referenced (the only values a deployed URL output can replace) into 'urlEndpoints'.
    private static void CollectEndpointReferences(ReferenceExpression expression, List<EndpointReference>? endpoints, List<EndpointReference>? urlEndpoints)
    {
        if (expression.IsConditional)
        {
            CollectEndpointReferences(expression.WhenTrue!, endpoints, urlEndpoints);
            CollectEndpointReferences(expression.WhenFalse!, endpoints, urlEndpoints);
            return;
        }

        foreach (var valueProvider in expression.ValueProviders)
        {
            switch (valueProvider)
            {
                case EndpointReference endpoint:
                    endpoints?.Add(endpoint);
                    urlEndpoints?.Add(endpoint);
                    break;
                case EndpointReferenceExpression endpointExpression:
                    endpoints?.Add(endpointExpression.Endpoint);
                    if (endpointExpression.Property == EndpointProperty.Url)
                    {
                        urlEndpoints?.Add(endpointExpression.Endpoint);
                    }
                    break;
                case ReferenceExpression nested:
                    CollectEndpointReferences(nested, endpoints, urlEndpoints);
                    break;
            }
        }
    }

    private static void CollectOutputReferences(ReferenceExpression expression, List<BicepOutputReference> outputs)
    {
        if (expression.IsConditional)
        {
            CollectOutputReferences(expression.WhenTrue!, outputs);
            CollectOutputReferences(expression.WhenFalse!, outputs);
            return;
        }

        foreach (var valueProvider in expression.ValueProviders)
        {
            switch (valueProvider)
            {
                case BicepOutputReference output:
                    outputs.Add(output);
                    break;
                case ReferenceExpression nested:
                    CollectOutputReferences(nested, outputs);
                    break;
            }
        }
    }

    // In publish mode an endpoint reference to a compute resource is only resolved by its
    // compute environment's publisher, so evaluating it here would wait for a local endpoint
    // allocation that never happens and deployment would hang. Substitute the URL output by the
    // endpoint's annotation when it provides one, otherwise the address the compute
    // environment predicts for the deployed resource (the same expression API Management uses for
    // compute backends).
    private static ReferenceExpression ResolveDeployedEndpoints(ReferenceExpression expression)
    {
        if (expression.IsConditional)
        {
            return ReferenceExpression.CreateConditional(
                expression.Condition!,
                expression.MatchValue!,
                ResolveDeployedEndpoints(expression.WhenTrue!),
                ResolveDeployedEndpoints(expression.WhenFalse!));
        }

        var changed = false;
        var valueProviders = new object[expression.ValueProviders.Count];
        for (var i = 0; i < valueProviders.Length; i++)
        {
            var original = expression.ValueProviders[i];
            var resolved = ResolveDeployedEndpoint(original);
            changed |= !ReferenceEquals(original, resolved);
            valueProviders[i] = resolved;
        }

        if (!changed)
        {
            return expression;
        }

        // Format is a composite format string with indexed placeholders and doubled literal braces:
        //   "{0}/api/{{event}}"  =>  value provider 0, then the literal "/api/{event}"
        // Placeholders never carry alignment or format specifiers; those live in StringFormats.
        // Literal segments are passed to AppendLiteral still escaped: it treats doubled braces as
        // already escaped, so unescaping them first would lose a level for "{{{{" and similar runs.
        var builder = new ReferenceExpressionBuilder();
        var format = expression.Format;
        var literal = new StringBuilder();
        for (var i = 0; i < format.Length; i++)
        {
            var c = format[i];
            if ((c is '{' or '}') && i + 1 < format.Length && format[i + 1] == c)
            {
                literal.Append(c).Append(c);
                i++;
            }
            else if (c == '{')
            {
                var end = format.IndexOf('}', i);
                var index = int.Parse(format.AsSpan(i + 1, end - i - 1), CultureInfo.InvariantCulture);
                if (literal.Length > 0)
                {
                    builder.AppendLiteral(literal.ToString());
                    literal.Clear();
                }
                builder.AppendValueProvider(valueProviders[index], expression.StringFormats[index]);
                i = end;
            }
            else
            {
                literal.Append(c);
            }
        }

        if (literal.Length > 0)
        {
            builder.AppendLiteral(literal.ToString());
        }

        return builder.Build();
    }

    private static object ResolveDeployedEndpoint(IValueProvider valueProvider)
    {
        var endpointProperty = valueProvider switch
        {
            EndpointReference endpoint => endpoint.Property(EndpointProperty.Url),
            EndpointReferenceExpression endpointExpression => endpointExpression,
            _ => null
        };

        if (endpointProperty is not null)
        {
            var endpoint = endpointProperty.Endpoint;
            // Compute environments can predict a host before deployment, but the deployed URL may
            // use a different host (for example, a deployment slot or Azure Front Door).
            if (endpoint.Resource is IComputeResource &&
                endpointProperty.Property is EndpointProperty.Host or EndpointProperty.HostAndPort or EndpointProperty.IPV4Host)
            {
                throw new InvalidOperationException(
                    $"The Web PubSub event handler cannot use property '{endpointProperty.Property}' of endpoint '{endpoint.EndpointName}' on resource '{endpoint.Resource.Name}' when publishing. " +
                    "Use the full endpoint URL, for example $\"{endpoint}/events\", or supply an explicit callback URL.");
            }

            if (endpointProperty.Property == EndpointProperty.Url)
            {
                var annotation = endpoint.Resource.Annotations.OfType<AzureDeployedEndpointUrlAnnotation>()
                    .FirstOrDefault(a => string.Equals(a.EndpointName, endpoint.EndpointName, StringComparison.OrdinalIgnoreCase));
                if (annotation?.Url is { } url)
                {
                    return url;
                }
            }

            // Resources without a compute environment keep their original reference.
            if (!ComputeEnvironmentEndpointResolver.TryGetEffectiveComputeEnvironment(endpoint.Resource, out var computeEnvironment))
            {
                return valueProvider;
            }

#pragma warning disable ASPIRECOMPUTE002 // Experimental: compute environment endpoint expression
            return computeEnvironment.GetEndpointPropertyExpression(endpointProperty);
#pragma warning restore ASPIRECOMPUTE002
        }

        return valueProvider is ReferenceExpression nested
            ? ResolveDeployedEndpoints(nested)
            : valueProvider;
    }

    private static WebPubSubEventHandler GetWebPubSubEventHandler(BicepValue<string> urlValue, string userEventPattern, string[]? systemEvents, UpstreamAuthSettings? authSettings)
    {
        var handler = new WebPubSubEventHandler
        {
            UrlTemplate = urlValue,
            UserEventPattern = userEventPattern,
        };

        if (systemEvents != null)
        {
            handler.SystemEvents = [.. systemEvents];
        }

        if (authSettings != null)
        {
            handler.Auth = authSettings;
        }
        return handler;
    }

    /// <summary>
    /// Assigns the specified roles to the given resource, granting it the necessary permissions
    /// on the target Azure Web PubSub resource. This replaces the default role assignments for the resource.
    /// </summary>
    /// <param name="builder">The resource to which the specified roles will be assigned.</param>
    /// <param name="target">The target Azure Web PubSub resource.</param>
    /// <param name="roles">The built-in Web PubSub roles to be assigned.</param>
    /// <returns>The updated <see cref="IResourceBuilder{T}"/> with the applied role assignments.</returns>
    /// <remarks>
    /// This overload is not available in polyglot app hosts. Use
    /// <see cref="WithRoleAssignments{T}(IResourceBuilder{T}, IResourceBuilder{AzureWebPubSubResource}, AzureWebPubSubRole[])"/>
    /// instead.
    /// <example>
    /// Assigns the WebPubSubServiceReader role to the 'Projects.Api' project.
    /// <code lang="csharp">
    /// var builder = DistributedApplication.CreateBuilder(args);
    ///
    /// var webPubSub = builder.AddAzureWebPubSub("webPubSub");
    ///
    /// var api = builder.AddDotnetProject("api", "../Api/Api.csproj")
    ///   .WithRoleAssignments(webPubSub, WebPubSubBuiltInRole.WebPubSubServiceReader)
    ///   .WithReference(webPubSub);
    /// </code>
    /// </example>
    /// </remarks>
    [AspireExportIgnore(Reason = "WebPubSubBuiltInRole is an Azure.Provisioning type not compatible with ATS. Use the AzureWebPubSubRole-based overload instead.")]
    public static IResourceBuilder<T> WithRoleAssignments<T>(
        this IResourceBuilder<T> builder,
        IResourceBuilder<AzureWebPubSubResource> target,
        params WebPubSubBuiltInRole[] roles)
        where T : IResource
    {
        return builder.WithRoleAssignments(target, WebPubSubBuiltInRole.GetBuiltInRoleName, roles);
    }

    /// <summary>
    /// Assigns the specified roles to the given resource, granting it the necessary permissions
    /// on the target Azure Web PubSub resource. This replaces the default role assignments for the resource.
    /// </summary>
    /// <param name="builder">The resource to which the specified roles will be assigned.</param>
    /// <param name="target">The target Azure Web PubSub resource.</param>
    /// <param name="roles">The Web PubSub roles to be assigned.</param>
    /// <returns>The updated <see cref="IResourceBuilder{T}"/> with the applied role assignments.</returns>
    /// <ats-returns>The resource builder.</ats-returns>
    /// <exception cref="ArgumentException">Thrown when a role value is not a valid <see cref="AzureWebPubSubRole"/> value.</exception>
    [AspireExport("withWebPubSubRoleAssignments")]
    internal static IResourceBuilder<T> WithRoleAssignments<T>(
        this IResourceBuilder<T> builder,
        IResourceBuilder<AzureWebPubSubResource> target,
        params AzureWebPubSubRole[] roles)
        where T : IResource
    {
        if (roles is null || roles.Length == 0)
        {
            return builder.WithRoleAssignments(target, Array.Empty<WebPubSubBuiltInRole>());
        }

        var builtInRoles = new WebPubSubBuiltInRole[roles.Length];
        for (var i = 0; i < roles.Length; i++)
        {
            builtInRoles[i] = roles[i] switch
            {
                AzureWebPubSubRole.WebPubSubContributor => WebPubSubBuiltInRole.WebPubSubContributor,
                AzureWebPubSubRole.WebPubSubServiceOwner => WebPubSubBuiltInRole.WebPubSubServiceOwner,
                AzureWebPubSubRole.WebPubSubServiceReader => WebPubSubBuiltInRole.WebPubSubServiceReader,
                _ => throw new ArgumentException($"'{roles[i]}' is not a valid {nameof(AzureWebPubSubRole)} value.", nameof(roles))
            };
        }

        return builder.WithRoleAssignments(target, builtInRoles);
    }
}
