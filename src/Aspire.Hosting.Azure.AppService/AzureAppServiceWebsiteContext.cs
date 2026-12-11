// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIREAZURE003

using System.Globalization;
using System.Runtime.CompilerServices;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Azure.Utils;
using Azure.Core;
using Azure.Provisioning;
using Azure.Provisioning.AppService;
using Azure.Provisioning.Authorization;
using Azure.Provisioning.Expressions;
using Azure.Provisioning.Resources;

namespace Aspire.Hosting.Azure.AppService;

internal sealed class AzureAppServiceWebsiteContext(
    IResource resource,
    AzureAppServiceEnvironmentContext environmentContext)
{
    public IResource Resource => resource;

    record struct EndpointMapping(string Scheme, BicepValue<string> Host, int Port, int? TargetPort, bool IsHttpIngress, bool External);

    private readonly Dictionary<string, EndpointMapping> _endpointMapping = new(StringComparers.EndpointAnnotationName);
    private readonly Dictionary<string, EndpointMapping> _slotEndpointMapping = new(StringComparers.EndpointAnnotationName);

    // Resolved environment variables and command line args
    // These contain the values that need to be further transformed into
    // bicep compatible values
    public Dictionary<string, object> EnvironmentVariables { get; } = [];
    public List<object> Args { get; } = [];

    private AzureResourceInfrastructure? _infrastructure;
    public AzureResourceInfrastructure Infra => _infrastructure ?? throw new InvalidOperationException("Infra is not set");

    // Naming the app service is globally unique (domain names), so we use the resource group ID to create a unique name
    // within the naming spec for the app service.
    private BicepValue<string> HostName => BicepFunction.Take(
        BicepFunction.Interpolate($"{BicepFunction.ToLower(resource.Name)}-{AzureAppServiceEnvironmentResource.GetWebSiteSuffixBicep()}"), 60);

    /// <summary>
    /// Gets the hostname for a deployment slot by appending the slot name to the base website name.
    /// </summary>
    /// <param name="deploymentSlot">The deployment slot name.</param>
    /// <returns>A <see cref="BicepValue{T}"/> representing the slot hostname, truncated to the maximum allowed length.</returns>
    public BicepValue<string> GetSlotHostName(BicepValue<string> deploymentSlot)
    {
        var websitePrefix = BicepFunction.Take(
            BicepFunction.Interpolate($"{BicepFunction.ToLower(resource.Name)}-{AzureAppServiceEnvironmentResource.GetWebSiteSuffixBicep()}"), AzureAppServiceWebSiteResource.MaxWebSiteNamePrefixLengthWithSlot);

        return BicepFunction.Take(
            BicepFunction.Interpolate($"{websitePrefix}-{BicepFunction.ToLower(deploymentSlot)}"), AzureAppServiceWebSiteResource.MaxHostPrefixLengthWithSlot);
    }

    /// <summary>
    /// Sets the host name to be used for the website configuration.
    /// </summary>
    /// <param name="hostName">The host name to assign to the website.</param>
    /// <param name="slotHostName">The host name to assign to the website slot, if applicable.</param>
    public void SetWebsiteHostName(string hostName, string? slotHostName)
    {
        _websiteHostNameParameter.Value = hostName;

        if (slotHostName is not null)
        {
            _websiteSlotHostNameParameter.Value = slotHostName;
        }
    }

    private readonly ProvisioningParameter _websiteHostNameParameter = new ProvisioningParameter(Infrastructure.NormalizeBicepIdentifier($"{resource.Name}websiteHostName"), typeof(string));

    private readonly ProvisioningParameter _websiteSlotHostNameParameter = new ProvisioningParameter(Infrastructure.NormalizeBicepIdentifier($"{resource.Name}websiteSlotHostName"), typeof(string));

    public async Task ProcessAsync(CancellationToken cancellationToken)
    {
        ProcessEndpoints();
        await ProcessEnvironmentAsync(cancellationToken).ConfigureAwait(true);
        await ProcessArgumentsAsync(cancellationToken).ConfigureAwait(true);
    }

    private async Task ProcessEnvironmentAsync(CancellationToken cancellationToken)
    {
        if (resource.TryGetAnnotationsOfType<EnvironmentCallbackAnnotation>(out var environmentCallbacks))
        {
            var context = new EnvironmentCallbackContext(
                environmentContext.ExecutionContext, resource, EnvironmentVariables, cancellationToken);

            foreach (var c in environmentCallbacks)
            {
                await c.Callback(context).ConfigureAwait(true);
            }
        }

        ProjectPortableConnectionStringAliases();
    }

    private void ProjectPortableConnectionStringAliases()
    {
        var aliases = EnvironmentVariables.Values
            .OfType<ConnectionStringReference>()
            .Select(static reference => reference.EnvironmentVariableNames)
            .OfType<ConnectionStringEnvironmentVariableNames>()
            .Where(static names =>
                !names.IsExplicit &&
                !string.Equals(names.OriginalName, names.PortableName, StringComparison.OrdinalIgnoreCase))
            .Where(names => EnvironmentVariables.ContainsKey(names.PortableName))
            .Distinct()
            .OrderBy(static names => names.OriginalName, StringComparer.Ordinal)
            .ToArray();

        if (aliases.Length == 0)
        {
            return;
        }

        foreach (var alias in aliases)
        {
            if (EnvironmentVariables.Remove(alias.OriginalName, out var originalValue))
            {
                // The original name wins when both aliases are present in the same configuration
                // provider. Preserve that precedence when App Service can only receive the portable alias.
                EnvironmentVariables[alias.PortableName] = originalValue;
            }
        }
    }

    private async Task ProcessArgumentsAsync(CancellationToken cancellationToken)
    {
        if (resource.TryGetAnnotationsOfType<CommandLineArgsCallbackAnnotation>(out var commandLineArgsCallbackAnnotations))
        {
            var context = new CommandLineArgsCallbackContext(Args, resource, cancellationToken)
            {
                ExecutionContext = environmentContext.ExecutionContext
            };

            foreach (var c in commandLineArgsCallbackAnnotations)
            {
                await c.Callback(context).ConfigureAwait(true);
            }
        }
    }

    private void ProcessEndpoints()
    {
        // Resolve endpoint ports using the centralized helper
        var resolvedEndpoints = resource.ResolveEndpoints();

        if (resolvedEndpoints.Count == 0)
        {
            return;
        }

        // Only http/https are supported in App Service
        var unsupportedEndpoints = resolvedEndpoints.Where(r => r.Endpoint.UriScheme is not ("http" or "https")).ToArray();
        if (unsupportedEndpoints.Length > 0)
        {
            throw new NotSupportedException($"The endpoint(s) {string.Join(", ", unsupportedEndpoints.Select(r => $"'{r.Endpoint.Name}'"))} on resource '{resource.Name}' specifies an unsupported scheme. Only http and https are supported in App Service.");
        }

        // App Service supports only one target port
        var targetPortEndpoints = resolvedEndpoints
            .Where(r => r.Endpoint.IsExternal)
            .Select(r => r.TargetPort.Value)
            .Distinct()
            .ToList();

        if (targetPortEndpoints.Count > 1)
        {
            throw new NotSupportedException("App Service does not support resources with multiple external endpoints.");
        }

        var preserveHttp = environmentContext.Environment.PreserveHttpEndpoints;

        foreach (var resolved in resolvedEndpoints)
        {
            var endpoint = resolved.Endpoint;

            if (!endpoint.IsExternal)
            {
                throw new NotSupportedException($"The endpoint '{endpoint.Name}' on resource '{resource.Name}' is not external. App Service only supports external endpoints.");
            }

            // By default, HTTP endpoints are upgraded to HTTPS in App Service
            // If PreserveHttpEndpoints is true, keep the original scheme
            var scheme = preserveHttp ? endpoint.UriScheme : "https";
            var port = scheme is "http" ? 80 : 443;

            // For App Service, we ignore port mappings since ports are handled by the platform
            // TargetPort is null only for default ProjectResource endpoints (container port decides)
            _endpointMapping[endpoint.Name] = new(
                Scheme: scheme,
                Host: _websiteHostNameParameter,
                Port: port,
                TargetPort: resolved.TargetPort,
                IsHttpIngress: true,
                External: true); // All App Service endpoints are external
        }

        // Record HTTP endpoints being upgraded (logged once at environment level)
        if (!preserveHttp)
        {
            var upgradedEndpoints = resolvedEndpoints
                .Where(r => r.Endpoint.UriScheme is "http")
                .Select(r => r.Endpoint.Name)
                .ToArray();

            environmentContext.RecordHttpsUpgrade(resource.Name, upgradedEndpoints);
        }
    }

    private (object, SecretType) ProcessValue(object value, SecretType secretType = SecretType.None, object? parent = null, bool isSlot = false)
    {
        if (value is string s)
        {
            return (s, secretType);
        }

        if (value is EndpointReference ep)
        {
            // The referenced endpoint may belong to a resource deployed to a different compute
            // environment (for example a Foundry hosted agent). In that case delegate to the owning
            // compute environment instead of looking it up in this environment's local endpoint map.
            if (ComputeEnvironmentEndpointResolver.TryGetCrossEnvironmentEndpointExpression(
                ep, [environmentContext.Environment], out var crossExpr))
            {
                return ProcessValue(crossExpr, secretType, parent, isSlot);
            }

            var context = environmentContext.GetAppServiceContext(ep.Resource);

            if (isSlot)
            {
                Infra.Add(context._websiteSlotHostNameParameter);
            }
            else
            {
                Infra.Add(context._websiteHostNameParameter);
            }

            return isSlot ?
                (GetEndpointValue(context._slotEndpointMapping[ep.EndpointName], EndpointProperty.Url), secretType) :
                (GetEndpointValue(context._endpointMapping[ep.EndpointName], EndpointProperty.Url), secretType);
        }

        if (value is ParameterResource param)
        {
            var st = param.Secret ? SecretType.Normal : secretType;
            return (AllocateParameter(param, secretType: st), st);
        }

        if (value is ConnectionStringReference cs)
        {
            return ProcessValue(cs.ConnectionStringExpression, secretType, parent, isSlot);
        }

        if (value is IResourceWithConnectionString csrs)
        {
            return ProcessValue(csrs.ConnectionStringExpression, secretType, parent, isSlot);
        }

        if (value is BicepOutputReference output)
        {
            return (AllocateParameter(output, secretType: secretType), secretType);
        }

#pragma warning disable ASPIREAZURE005 // IBicepOutputReferenceProvider is experimental.
        if (value is IBicepOutputReferenceProvider outputProvider && outputProvider.GetOutputReference() is { } providedOutput)
        {
            return ProcessValue(providedOutput, secretType, parent, isSlot);
        }
#pragma warning restore ASPIREAZURE005

        if (value is IAzureKeyVaultSecretReference vaultSecretReference)
        {
            if (parent is null)
            {
                return (AllocateKeyVaultSecretUriReference(vaultSecretReference), SecretType.KeyVault);
            }

            return (AllocateParameter(vaultSecretReference, secretType: SecretType.KeyVault), SecretType.KeyVault);
        }

        if (value is EndpointReferenceExpression epExpr)
        {
            if (ComputeEnvironmentEndpointResolver.TryGetCrossEnvironmentEndpointExpression(
                epExpr, [environmentContext.Environment], out var crossExpr))
            {
                return ProcessValue(crossExpr, secretType, parent, isSlot);
            }

            var context = environmentContext.GetAppServiceContext(epExpr.Endpoint.Resource);

            if (isSlot)
            {
                Infra.Add(context._websiteSlotHostNameParameter);
            }
            else
            {
                Infra.Add(context._websiteHostNameParameter);
            }

            var mapping = isSlot ? context._slotEndpointMapping[epExpr.Endpoint.EndpointName] : context._endpointMapping[epExpr.Endpoint.EndpointName];
            var val = GetEndpointValue(mapping, epExpr.Property);
            return (val, secretType);
        }

        if (value is ReferenceExpression expr)
        {
            // Handle conditional expressions
            if (expr.IsConditional)
            {
                var (conditionVal, _) = ProcessValue(expr.Condition!, secretType, parent: expr, isSlot);

                // If the condition resolves to a static string, evaluate at publish time
                string? staticCondition = conditionVal is string str ? str : null;
                if (staticCondition is null && conditionVal is BicepValue<string> bv
                    && bv.Compile() is StringLiteralExpression sle)
                {
                    staticCondition = sle.Value;
                }

                if (staticCondition is not null)
                {
                    var branch = string.Equals(staticCondition, expr.MatchValue, StringComparison.OrdinalIgnoreCase)
                        ? expr.WhenTrue!
                        : expr.WhenFalse!;
                    return ProcessValue(branch, secretType, parent: parent, isSlot);
                }

                // Condition is a Bicep parameter/output — emit a ternary expression
                var (whenTrueVal, trueSecret) = ProcessValue(expr.WhenTrue!, secretType, parent: expr, isSlot);
                var (whenFalseVal, falseSecret) = ProcessValue(expr.WhenFalse!, secretType, parent: expr, isSlot);

                var conditional = new ConditionalExpression(
                    new BinaryExpression(BicepFunction.ToLower(ResolveValue(conditionVal).Compile()).Compile(), BinaryBicepOperator.Equal, new StringLiteralExpression((expr.MatchValue ?? string.Empty).ToLowerInvariant())),
                    ResolveValue(whenTrueVal).Compile(),
                    ResolveValue(whenFalseVal).Compile());

                var finalSecret = trueSecret != SecretType.None || falseSecret != SecretType.None
                    ? SecretType.Normal
                    : SecretType.None;

                return (new BicepValue<string>(conditional), finalSecret);
            }

            if (expr.Format == "{0}" && expr.ValueProviders.Count == 1)
            {
                var val = ProcessValue(expr.ValueProviders[0], secretType, parent: parent, isSlot);

                if (expr.StringFormats[0] is string format)
                {
                    val = (BicepFormattingHelpers.FormatBicepExpression(val, format), secretType);
                }

                return val;
            }

            var args = new object[expr.ValueProviders.Count];
            var index = 0;
            var finalSecretType = SecretType.None;

            foreach (var vp in expr.ValueProviders)
            {
                var (val, secret) = ProcessValue(vp, secretType, expr, isSlot);
                if (secret != SecretType.None)
                {
                    finalSecretType = SecretType.Normal;
                }

                if (expr.StringFormats[index] is string format)
                {
                    val = BicepFormattingHelpers.FormatBicepExpression(val, format);
                }

                args[index++] = val;
            }

            return (FormattableStringFactory.Create(expr.Format, args), finalSecretType);
        }

        if (value is IManifestExpressionProvider manifestExpressionProvider)
        {
            return (AllocateParameter(manifestExpressionProvider, secretType), secretType);
        }

        throw new NotSupportedException($"Unsupported value type {value.GetType()}");
    }

    private static BicepValue<string> ResolveValue(object val)
    {
        return val switch
        {
            BicepValue<string> s => s,
            string s => s,
            ProvisioningParameter p => p,
            FormattableString fs => BicepFunction.Interpolate(fs),
            _ => throw new NotSupportedException($"Unsupported value type {val.GetType()}")
        };
    }

    public void BuildWebSite(AzureResourceInfrastructure infra)
    {
        _infrastructure = infra;

        // Setting default value for hostname parameter
        if (!environmentContext.Environment.EnableRegionalDnl)
        {
            _websiteHostNameParameter.Value = BicepFunction.Interpolate($"{HostName}.azurewebsites.net");
        }
        //infra.Add(_websiteHostNameParameter);

        // Check for deployment slot
        // If specified, update hostnames to endpoint references
        BicepValue<string>? deploymentSlotValue = null;
        if (environmentContext.Environment.DeploymentSlotParameter is not null || environmentContext.Environment.DeploymentSlot is not null)
        {
            deploymentSlotValue = environmentContext.Environment.DeploymentSlotParameter != null
                ? environmentContext.Environment.DeploymentSlotParameter.AsProvisioningParameter(infra)
                : environmentContext.Environment.DeploymentSlot!;

            // Setting default value for slot hostname parameter
            if (!environmentContext.Environment.EnableRegionalDnl)
            {
                _websiteSlotHostNameParameter.Value = BicepFunction.Interpolate($"{GetSlotHostName(deploymentSlotValue)}.azurewebsites.net");
            }
            //infra.Add(_websiteSlotHostNameParameter);

            UpdateHostNameForSlot();
        }

        // When deployment slot is configured, generate both webapp (with @onlyIfNotExists()) and slot
        if (deploymentSlotValue is not null)
        {
            BuildWebSiteAndSlot(infra, deploymentSlotValue!);
            return;
        }

        BuildWebSiteCore(infra, deploymentSlotValue);
    }

    /// <summary>
    /// Creates and configures an Azure App Service WebSite or WebSiteSlot.
    /// </summary>
    /// <param name="infra">The Azure resource infrastructure.</param>
    /// <param name="name">The name of the website or slot.</param>
    /// <param name="appServicePlanParameter">The App Service plan parameter.</param>
    /// <param name="acrMidParameter">The Azure Container Registry managed identity parameter.</param>
    /// <param name="acrClientIdParameter">The Azure Container Registry client ID parameter.</param>
    /// <param name="containerImage">The container image parameter.</param>
    /// <param name="slotConfigNames">The slot configuration names resource.</param>
    /// <param name="isSlot">Indicates whether this is a deployment slot.</param>
    /// <param name="parentWebSite">The parent website when creating a slot.</param>
    /// <param name="deploymentSlot">The deployment slot name. When not null and isSlot is false, adds @onlyIfNotExists() decorator to the main site.</param>
    /// <param name="virtualNetworkSubnetId">The optional subnet ID for regional virtual network integration.</param>
    /// <returns>A dynamic object representing either a WebSite or WebSiteSlot.</returns>
    private object CreateAndConfigureWebSite(
    AzureResourceInfrastructure infra,
    BicepValue<string> name,
    BicepValue<ResourceIdentifier> appServicePlanParameter,
    BicepValue<string> acrMidParameter,
    ProvisioningParameter acrClientIdParameter,
    ProvisioningParameter containerImage,
    HashSet<string> slotConfigNames,
    bool isSlot = false,
    WebSite? parentWebSite = null,
    BicepValue<string>? deploymentSlot = null,
    BicepValue<ResourceIdentifier>? virtualNetworkSubnetId = null)
    {
        object webSite;
        object mainContainer;

        if (isSlot && parentWebSite is not null && deploymentSlot is not null)
        {
            var slot = new WebSiteSlot("webappslot")
            {
                Parent = parentWebSite,
                Name = deploymentSlot,
                AppServicePlanId = appServicePlanParameter,
                SiteConfig = new SiteConfigProperties()
                {
                    LinuxFxVersion = "SITECONTAINERS",
                    AcrUserManagedIdentityId = acrClientIdParameter,
                    UseManagedIdentityCreds = true,
                    NumberOfWorkers = 30,
                    AppSettings = []
                },
                Identity = new ManagedServiceIdentity()
                {
                    ManagedServiceIdentityType = ManagedServiceIdentityType.UserAssigned,
                    UserAssignedIdentities = []
                },
            };

            // The slot has no private endpoint, so without this it would stay reachable over the public Internet.
            if (environmentContext.Environment.IsPublicNetworkAccessDisabled)
            {
                slot.PublicNetworkAccess = "Disabled";
            }

            var slotContainer = new SiteSlotSiteContainer("mainContainerSlot")
            {
                Parent = slot,
                Name = "main",
                Image = containerImage,
                AuthType = SiteContainerAuthType.UserAssigned,
                UserManagedIdentityClientId = acrClientIdParameter,
                IsMain = true
            };

            webSite = slot;
            mainContainer = slotContainer;
        }
        else
        {
            // Add @onlyIfNotExists() decorator when creating main site with a deployment slot configured
            var addOnlyIfNotExistsDecorator = !isSlot && deploymentSlot is not null;

            var site = new AspireWebSite("webapp", addOnlyIfNotExistsDecorator)
            {
                Name = name,
                AppServicePlanId = appServicePlanParameter,
                // Creating the app service with new sidecar configuration
                SiteConfig = new SiteConfigProperties()
                {
                    LinuxFxVersion = "SITECONTAINERS",
                    AcrUserManagedIdentityId = acrClientIdParameter,
                    UseManagedIdentityCreds = true,
                    // Setting NumberOfWorkers to maximum allowed value for Premium SKU
                    // https://learn.microsoft.com/en-us/azure/app-service/manage-scale-up
                    // This is required due to use of feature PerSiteScaling for the App Service plan
                    // We want the web apps to scale normally as defined for the app service plan
                    // so setting the maximum number of workers to the maximum allowed for Premium V2 SKU.
                    NumberOfWorkers = 30,
                    AppSettings = []
                },
                Identity = new ManagedServiceIdentity()
                {
                    ManagedServiceIdentityType = ManagedServiceIdentityType.UserAssigned,
                    UserAssignedIdentities = []
                },
            };

            if (environmentContext.Environment.IsPublicNetworkAccessDisabled)
            {
                site.PublicNetworkAccess = "Disabled";
            }

            // Defining the main container for the app service
            var siteContainer = new SiteContainer("mainContainer", addOnlyIfNotExistsDecorator)
            {
                Parent = site,
                Name = "main",
                Image = containerImage,
                AuthType = SiteContainerAuthType.UserAssigned,
                UserManagedIdentityClientId = acrClientIdParameter,
                IsMain = true
            };

            webSite = site;
            mainContainer = siteContainer;
        }

        // Enable regional DNL hostnames if configured in the environment
        if (environmentContext.Environment.EnableRegionalDnl)
        {
            if (webSite is WebSite site)
            {
                site.AutoGeneratedDomainNameLabelScope = AutoGeneratedDomainNameLabelScope.TenantReuse;
            }
            else if (webSite is WebSiteSlot slot)
            {
                slot.AutoGeneratedDomainNameLabelScope = AutoGeneratedDomainNameLabelScope.TenantReuse;
            }
        }

        if (virtualNetworkSubnetId is { } subnetId)
        {
            if (webSite is WebSite site)
            {
                site.VirtualNetworkSubnetId = subnetId;
            }
            else if (webSite is WebSiteSlot slot)
            {
                slot.VirtualNetworkSubnetId = subnetId;
            }
        }

        // There should be a single valid target port
        if (_endpointMapping.FirstOrDefault() is var (_, mapping))
        {
            var targetPort = GetEndpointValue(mapping, EndpointProperty.TargetPort);

            if (mainContainer is SiteContainer container)
            {
                container.TargetPort = targetPort;
            }
            else if (mainContainer is SiteSlotSiteContainer slotContainer)
            {
                slotContainer.TargetPort = targetPort;
            }

            if (webSite is WebSite site)
            {
                site.SiteConfig.AppSettings.Add(new AppServiceNameValuePair { Name = "WEBSITES_PORT", Value = targetPort });
            }
            else if (webSite is WebSiteSlot slot)
            {
                slot.SiteConfig.AppSettings.Add(new AppServiceNameValuePair { Name = "WEBSITES_PORT", Value = targetPort });
            }
        }

        foreach (var kv in EnvironmentVariables)
        {
            var (val, secretType) = ProcessValue(kv.Value, isSlot: isSlot);
            var value = ResolveValue(val);

            if (secretType == SecretType.KeyVault)
            {
                // https://learn.microsoft.com/azure/app-service/app-service-key-vault-references?tabs=azure-cli#-understand-source-app-settings-from-key-vault
                // @Microsoft.KeyVault({referenceString})
                value = BicepFunction.Interpolate($"@Microsoft.KeyVault(SecretUri={val})");
            }

            if (webSite is WebSite site)
            {
                site.SiteConfig.AppSettings.Add(new AppServiceNameValuePair { Name = kv.Key, Value = value });
            }
            else if (webSite is WebSiteSlot slot)
            {
                slot.SiteConfig.AppSettings.Add(new AppServiceNameValuePair { Name = kv.Key, Value = value });
            }

            // make app service references as sticky settings for slots
            if (kv.Value is EndpointReference)
            {
                slotConfigNames.Add(kv.Key);
            }
        }

        if (Args.Count > 0)
        {
            var args = new List<BicepValue<string>>();

            foreach (var arg in Args)
            {
                var (val, secretType) = ProcessValue(arg);
                var value = ResolveValue(val);

                args.Add(value);
            }

            // App Service does not support array arguments, so we need to join them into a single string
            static FunctionCallExpression Join(BicepExpression args, string delimeter) =>
                new(new IdentifierExpression("join"), args, new StringLiteralExpression(delimeter));

            var arrayExpression = new ArrayExpression([.. args.Select(a => a.Compile())]);

            if (mainContainer is SiteContainer container)
            {
                container.StartUpCommand = Join(arrayExpression, " ");
            }
            else if (mainContainer is SiteSlotSiteContainer slotContainer)
            {
                slotContainer.StartUpCommand = Join(arrayExpression, " ");
            }
        }

        if (mainContainer is SiteContainer mainSiteContainer)
        {
            infra.Add(mainSiteContainer);
        }
        else if (mainContainer is SiteSlotSiteContainer mainSiteSlotContainer)
        {
            infra.Add(mainSiteSlotContainer);
        }

        if (webSite is WebSite siteToAdd)
        {
            infra.Add(siteToAdd);
        }
        else if (webSite is WebSiteSlot slotToAdd)
        {
            infra.Add(slotToAdd);
        }

        var id = BicepFunction.Interpolate($"{acrMidParameter}").Compile().ToString();

        if (webSite is WebSite siteObject)
        {
            siteObject.Identity.UserAssignedIdentities[id] = new UserAssignedIdentityDetails();
        }
        else if (webSite is WebSiteSlot slot)
        {
            slot.Identity.UserAssignedIdentities[id] = new UserAssignedIdentityDetails();
        }

        // This is the user assigned identity associated with the web app, not the container registry
        if (resource.TryGetLastAnnotation<AppIdentityAnnotation>(out var appIdentityAnnotation))
        {
            var appIdentityResource = appIdentityAnnotation.IdentityResource;

            var computeIdentity = appIdentityResource.Id.AsProvisioningParameter(infra);

            var cid = BicepFunction.Interpolate($"{computeIdentity}").Compile().ToString();

            if (webSite is WebSite site)
            {
                site.KeyVaultReferenceIdentity = computeIdentity;
                site.Identity.ManagedServiceIdentityType = ManagedServiceIdentityType.UserAssigned;
                site.Identity.UserAssignedIdentities[cid] = new UserAssignedIdentityDetails();

                site.SiteConfig.AppSettings.Add(new AppServiceNameValuePair
                {
                    Name = "AZURE_CLIENT_ID",
                    Value = appIdentityResource.ClientId.AsProvisioningParameter(infra)
                });

                // DefaultAzureCredential should only use ManagedIdentityCredential when running in Azure
                site.SiteConfig.AppSettings.Add(new AppServiceNameValuePair
                {
                    Name = "AZURE_TOKEN_CREDENTIALS",
                    Value = "ManagedIdentityCredential"
                });
            }
            else if (webSite is WebSiteSlot slot)
            {
                slot.KeyVaultReferenceIdentity = computeIdentity;
                slot.Identity.UserAssignedIdentities[id] = new UserAssignedIdentityDetails();
                slot.Identity.ManagedServiceIdentityType = ManagedServiceIdentityType.UserAssigned;
                slot.Identity.UserAssignedIdentities[cid] = new UserAssignedIdentityDetails();
                slot.SiteConfig.AppSettings.Add(new AppServiceNameValuePair
                {
                    Name = "AZURE_CLIENT_ID",
                    Value = appIdentityResource.ClientId.AsProvisioningParameter(infra)
                });
                // DefaultAzureCredential should only use ManagedIdentityCredential when running in Azure
                slot.SiteConfig.AppSettings.Add(new AppServiceNameValuePair
                {
                    Name = "AZURE_TOKEN_CREDENTIALS",
                    Value = "ManagedIdentityCredential"
                });
            }
        }

        // Added appsetting to identify the resource in a specific aspire environment
        if (webSite is WebSite siteObj)
        {
            siteObj.SiteConfig.AppSettings.Add(new AppServiceNameValuePair { Name = "ASPIRE_ENVIRONMENT_NAME", Value = environmentContext.Environment.Name });
        }
        else if (webSite is WebSiteSlot slot)
        {
            slot.SiteConfig.AppSettings.Add(new AppServiceNameValuePair { Name = "ASPIRE_ENVIRONMENT_NAME", Value = environmentContext.Environment.Name });
        }

        // Probes
        if (resource.TryGetAnnotationsOfType<ProbeAnnotation>(out var probeAnnotations))
        {
            // AppService allow only one "health check" with only path, so prioritize "liveness" and/or take the first one
            var endpointProbeAnnotation = probeAnnotations
                .OfType<EndpointProbeAnnotation>()
                .OrderBy(probeAnnotation => probeAnnotation.Type == ProbeType.Liveness ? 0 : 1)
                .FirstOrDefault();

            if (endpointProbeAnnotation is not null)
            {
                if (webSite is WebSiteSlot slot)
                {
                    slot.SiteConfig.HealthCheckPath = endpointProbeAnnotation.Path;
                }
                else if (webSite is WebSite site)
                {
                    site.SiteConfig.HealthCheckPath = endpointProbeAnnotation.Path;
                }
            }
        }

        RoleAssignment? webSiteRa = null;
        if (environmentContext.Environment.EnableDashboard)
        {
            webSiteRa = AddDashboardPermissionAndSettings(webSite, acrClientIdParameter, isSlot, deploymentSlot);

            // Make OTEL_SERVICE_NAME a deployment slot sticky appsetting if dashboard is enabled
            slotConfigNames.Add(KnownOtelConfigNames.ServiceName);
        }

        if (webSite is WebSite webSiteObject)
        {
            infra.Add(webSiteObject);
        }
        else if (webSite is WebSiteSlot slot)
        {
            infra.Add(slot);
        }

        if (webSiteRa is not null)
        {
            infra.Add(webSiteRa);
        }

        if (environmentContext.Environment.EnableApplicationInsights)
        {
            EnableApplicationInsightsForWebSite(webSite);
        }

        return webSite;
    }

    /// <summary>
    /// Builds either a standalone website or a deployment slot based on whether a deployment slot is specified.
    /// </summary>
    /// <param name="infra">The Azure resource infrastructure.</param>
    /// <param name="deploymentSlot">The optional deployment slot name.</param>
    private void BuildWebSiteCore(
        AzureResourceInfrastructure infra,
        BicepValue<string>? deploymentSlot = null)
    {
        _infrastructure = infra;

        _ = environmentContext.Environment.ContainerRegistryUrl.AsProvisioningParameter(infra);
        var appServicePlanParameter = environmentContext.Environment.PlanIdOutputReference.AsProvisioningParameter(infra);
        var acrMidParameter = environmentContext.Environment.ContainerRegistryManagedIdentityId.AsProvisioningParameter(infra);
        var acrClientIdParameter = environmentContext.Environment.ContainerRegistryClientId.AsProvisioningParameter(infra);
        var containerImage = AllocateParameter(new ContainerImageReference(Resource));
        var virtualNetworkSubnetId = environmentContext.Environment.GetDelegatedSubnetId(infra);

        // Create parent WebSite from existing
        WebSite? parentWebSite = null;
        HashSet<string> stickyConfigNames = new();

        if (deploymentSlot is not null)
        {
            parentWebSite = WebSite.FromExisting("webapp");
            parentWebSite.Name = HostName;
            Infra.Add(parentWebSite);
        }

        var webSite = CreateAndConfigureWebSite(
            infra,
            HostName,
            appServicePlanParameter,
            acrMidParameter,
            acrClientIdParameter,
            containerImage,
            stickyConfigNames,
            isSlot: deploymentSlot is not null,
            parentWebSite: parentWebSite,
            deploymentSlot: deploymentSlot,
            virtualNetworkSubnetId: virtualNetworkSubnetId);

        // Allow users to customize the web app here
        if (deploymentSlot is not null)
        {
            if (resource.TryGetAnnotationsOfType<AzureAppServiceWebsiteSlotCustomizationAnnotation>(out var customizeWebSiteSlotAnnotations))
            {
                var slot = (WebSiteSlot)webSite;
                foreach (var customizeWebSiteSlotAnnotation in customizeWebSiteSlotAnnotations)
                {
                    customizeWebSiteSlotAnnotation.Configure(Infra, slot);
                }
            }
        }
        else
        {
            if (resource.TryGetAnnotationsOfType<AzureAppServiceWebsiteCustomizationAnnotation>(out var customizeWebSiteAnnotations))
            {
                var site = (WebSite)webSite;
                foreach (var customizeWebSiteAnnotation in customizeWebSiteAnnotations)
                {
                    customizeWebSiteAnnotation.Configure(infra, site);
                }
            }
        }

        AddStickySlotSettings(deploymentSlot is null ? (WebSite)webSite : parentWebSite, stickyConfigNames);

        AddWebSiteOutputs(infra, (WebSite)webSite);
        AddDeployedEndpointUrlOutputs(infra, webSite is WebSiteSlot slotSite ? slotSite.DefaultHostName : ((WebSite)webSite).DefaultHostName);
    }

    // Emits the host name Azure actually assigns to the site (or slot) that serves the app so other
    // modules can depend on the deployed site instead of predicting its host name.
    private void AddDeployedEndpointUrlOutputs(AzureResourceInfrastructure infra, BicepValue<string> defaultHostName)
    {
        if (!resource.TryGetAnnotationsOfType<AzureDeployedEndpointUrlAnnotation>(out var requests))
        {
            return;
        }

        foreach (var endpointName in requests.Where(r => r.Url?.Resource == infra.AspireResource).Select(r => r.EndpointName).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!_endpointMapping.TryGetValue(endpointName, out var mapping))
            {
                throw new InvalidOperationException($"Resource '{resource.Name}' does not have an endpoint named '{endpointName}'.");
            }

            infra.Add(new ProvisioningOutput(AzureDeployedEndpointUrlAnnotation.GetOutputName(endpointName), typeof(string))
            {
                Value = BicepFunction.Interpolate($"{mapping.Scheme}://{defaultHostName}")
            });
        }
    }

    // Front Door Private Link can only target a production site, never a slot, so these outputs always describe the
    // production site, even when the app is deployed to a slot.
    private static void AddWebSiteOutputs(AzureResourceInfrastructure infra, WebSite websiteResource)
    {
        infra.Add(new ProvisioningOutput("resourceId", typeof(string))
        {
            Value = websiteResource.Id
        });
        infra.Add(new ProvisioningOutput("resourceLocation", typeof(string))
        {
            Value = new FunctionCallExpression(
                new IdentifierExpression("toLower"),
                new FunctionCallExpression(
                    new IdentifierExpression("replace"),
                    websiteResource.Location.ToBicepExpression(),
                    new StringLiteralExpression(" "),
                    new StringLiteralExpression("")))
        });
    }

    /// <summary>
    /// Builds both the main website and a deployment slot when deploying to a slot for the first time.
    /// </summary>
    /// <param name="infra">The Azure resource infrastructure.</param>
    /// <param name="deploymentSlot">The deployment slot name.</param>
    private void BuildWebSiteAndSlot(
        AzureResourceInfrastructure infra,
        BicepValue<string> deploymentSlot)
    {
        _infrastructure = infra;

        _ = environmentContext.Environment.ContainerRegistryUrl.AsProvisioningParameter(infra);
        var appServicePlanParameter = environmentContext.Environment.PlanIdOutputReference.AsProvisioningParameter(infra);
        var acrMidParameter = environmentContext.Environment.ContainerRegistryManagedIdentityId.AsProvisioningParameter(infra);
        var acrClientIdParameter = environmentContext.Environment.ContainerRegistryClientId.AsProvisioningParameter(infra);
        var containerImage = AllocateParameter(new ContainerImageReference(Resource));
        var virtualNetworkSubnetId = environmentContext.Environment.GetDelegatedSubnetId(infra);
        HashSet<string> stickyConfigNames = new();

        // Main site - @onlyIfNotExists() is automatically added because deploymentSlot is not null and isSlot is false
        var webSite = (WebSite)CreateAndConfigureWebSite(
            infra,
            HostName,
            appServicePlanParameter,
            acrMidParameter,
            acrClientIdParameter,
            containerImage,
            stickyConfigNames,
            isSlot: false,
            deploymentSlot: deploymentSlot,
            virtualNetworkSubnetId: virtualNetworkSubnetId);

        // Slot - no @onlyIfNotExists() needed, slot is always deployed to
        var webSiteSlot = (WebSiteSlot)CreateAndConfigureWebSite(
            infra,
            deploymentSlot,
            appServicePlanParameter,
            acrMidParameter,
            acrClientIdParameter,
            containerImage,
            stickyConfigNames,
            isSlot: true,
            parentWebSite: (WebSite)webSite,
            deploymentSlot: deploymentSlot,
            virtualNetworkSubnetId: virtualNetworkSubnetId);

        // Allow users to customize the website
        if (resource.TryGetAnnotationsOfType<AzureAppServiceWebsiteCustomizationAnnotation>(out var customizeWebSiteAnnotations))
        {
            foreach (var customizeWebSiteAnnotation in customizeWebSiteAnnotations)
            {
                customizeWebSiteAnnotation.Configure(infra, webSite);
            }
        }

        // Allow users to customize the slot
        if (resource.TryGetAnnotationsOfType<AzureAppServiceWebsiteSlotCustomizationAnnotation>(out var customizeWebSiteSlotAnnotations))
        {
            foreach (var customizeWebSiteSlotAnnotation in customizeWebSiteSlotAnnotations)
            {
                customizeWebSiteSlotAnnotation.Configure(infra, webSiteSlot);
            }
        }

        AddWebSiteNetworkConfig(infra, webSite);
        AddStickySlotSettings(webSite, stickyConfigNames);
        AddWebSiteOutputs(infra, webSite);
        AddDeployedEndpointUrlOutputs(infra, webSiteSlot.DefaultHostName);
    }

    private static void AddWebSiteNetworkConfig(AzureResourceInfrastructure infra, WebSite webSite)
    {
        if (webSite.VirtualNetworkSubnetId.IsEmpty)
        {
            return;
        }

        // App Service supports regional VNet integration through both the site's
        // properties.virtualNetworkSubnetId property and the singleton
        // Microsoft.Web/sites/networkConfig child named "virtualNetwork":
        // https://learn.microsoft.com/azure/templates/microsoft.web/sites/networkconfig
        //
        // The site property is sufficient when provisioning a new site, and it is also applied to the
        // slot. The production site requires the child resource as well when a deployment slot exists.
        // In that path, the production site is emitted with @onlyIfNotExists() so that deploying a slot
        // cannot reset production configuration. That intentionally prevents changes to the parent,
        // including a newly configured virtualNetworkSubnetId, from updating an existing production site.
        //
        // The networkConfig child remains updateable independently of its parent, so it safely applies
        // VNet integration during that upgrade without weakening the production-site safeguard. Create
        // it after customization callbacks so an explicit user-provided VirtualNetworkSubnetId remains
        // authoritative for both representations. AspireSiteNetworkConfig exists because the current
        // Azure.Provisioning SiteNetworkConfig generator omits the required fixed child name; it restores
        // name: 'virtualNetwork' while retaining the generated resource's type and decorators.
        infra.Add(new AspireSiteNetworkConfig("webappNetworkConfig")
        {
            Parent = webSite,
            SubnetResourceId = webSite.VirtualNetworkSubnetId
        });
    }

    private BicepValue<string> GetEndpointValue(EndpointMapping mapping, EndpointProperty property)
    {
        return property switch
        {
            EndpointProperty.BrowserOrigins or EndpointProperty.PrimaryBrowserOrigin when mapping.IsHttpIngress && mapping.External =>
                BicepFunction.Interpolate($"{mapping.Scheme}://{mapping.Host}"),
            EndpointProperty.BrowserOrigins or EndpointProperty.PrimaryBrowserOrigin =>
                throw new NotSupportedException(
                    "Azure App Service cannot provide browser origins because the endpoint is not an external HTTP(S) endpoint. " +
                    "Reference an external HTTP(S) endpoint or supply an explicit origin parameter."),
            EndpointProperty.Url => BicepFunction.Interpolate($"{mapping.Scheme}://{mapping.Host}"),
            EndpointProperty.Host => BicepFunction.Interpolate($"{mapping.Host}"),
            EndpointProperty.Port => mapping.Port.ToString(CultureInfo.InvariantCulture),
            EndpointProperty.TargetPort => mapping.TargetPort?.ToString(CultureInfo.InvariantCulture) ?? (BicepValue<string>)AllocateParameter(new ContainerPortReference(Resource)),
            EndpointProperty.Scheme => mapping.Scheme,
            EndpointProperty.HostAndPort => BicepFunction.Interpolate($"{mapping.Host}"),
            EndpointProperty.IPV4Host => BicepFunction.Interpolate($"{mapping.Host}"),
            _ => throw new NotSupportedException($"Unsupported endpoint property {property}")
        };
    }

    private BicepValue<string> AllocateKeyVaultSecretUriReference(IAzureKeyVaultSecretReference secretReference)
    {
        var secret = secretReference.AsKeyVaultSecret(Infra);

        // https://learn.microsoft.com/azure/app-service/app-service-key-vault-references?tabs=azure-cli#-understand-source-app-settings-from-key-vault
        return secret.Properties.SecretUri;
    }

    private ProvisioningParameter AllocateParameter(IManifestExpressionProvider parameter, SecretType secretType = SecretType.None)
    {
        return parameter.AsProvisioningParameter(Infra, isSecure: secretType == SecretType.Normal);
    }

    private RoleAssignment AddDashboardPermissionAndSettings(object webSite, ProvisioningParameter acrClientIdParameter, bool isSlot, BicepValue<string>? deploymentSlot = null)
    {
        var dashboardUri = environmentContext.Environment.DashboardUriReference.AsProvisioningParameter(Infra);
        var contributorId = environmentContext.Environment.WebsiteContributorManagedIdentityId.AsProvisioningParameter(Infra);
        var contributorPrincipalId = environmentContext.Environment.WebsiteContributorManagedIdentityPrincipalId.AsProvisioningParameter(Infra);
        var otelServiceName = isSlot ? BicepFunction.Interpolate($"{resource.Name}-{deploymentSlot}") : resource.Name;

        // Add Website Contributor role assignment to dashboard's managed identity for this webapp
        var websiteRaId = BicepFunction.GetSubscriptionResourceId(
                    "Microsoft.Authorization/roleDefinitions",
                    "de139f84-1756-47ae-9be6-808fbbe84772");

        string raResourceName = isSlot
            ? Infrastructure.NormalizeBicepIdentifier($"{Infra.AspireResource.Name}_slot_ra")
            : Infrastructure.NormalizeBicepIdentifier($"{Infra.AspireResource.Name}_ra");

        RoleAssignment? roleAssignment = null;

        if (webSite is WebSite site)
        {
            // Add the appsettings specific to sending telemetry data to dashboard
            site.SiteConfig.AppSettings.Add(new AppServiceNameValuePair { Name = KnownOtelConfigNames.ServiceName, Value = otelServiceName });
            site.SiteConfig.AppSettings.Add(new AppServiceNameValuePair { Name = KnownOtelConfigNames.ExporterOtlpProtocol, Value = "grpc" });
            site.SiteConfig.AppSettings.Add(new AppServiceNameValuePair { Name = KnownOtelConfigNames.ExporterOtlpEndpoint, Value = "http://localhost:6001" });
            site.SiteConfig.AppSettings.Add(new AppServiceNameValuePair { Name = "WEBSITE_ENABLE_ASPIRE_OTEL_SIDECAR", Value = "true" });
            site.SiteConfig.AppSettings.Add(new AppServiceNameValuePair { Name = KnownOtelConfigNames.CollectorUrl, Value = dashboardUri });
            site.SiteConfig.AppSettings.Add(new AppServiceNameValuePair { Name = KnownOtelConfigNames.ClientId, Value = acrClientIdParameter });

            var websiteRaName = BicepFunction.CreateGuid(site.Id, contributorId, websiteRaId);
            roleAssignment = new RoleAssignment(raResourceName)
            {
                Name = websiteRaName,
                Scope = new IdentifierExpression(site.BicepIdentifier),
                PrincipalType = RoleManagementPrincipalType.ServicePrincipal,
                PrincipalId = contributorPrincipalId,
                RoleDefinitionId = websiteRaId,
            };
        }
        else if (webSite is WebSiteSlot slot)
        {
            // Add the appsettings specific to sending telemetry data to dashboard
            slot.SiteConfig.AppSettings.Add(new AppServiceNameValuePair { Name = KnownOtelConfigNames.ServiceName, Value = otelServiceName });
            slot.SiteConfig.AppSettings.Add(new AppServiceNameValuePair { Name = KnownOtelConfigNames.ExporterOtlpProtocol, Value = "grpc" });
            slot.SiteConfig.AppSettings.Add(new AppServiceNameValuePair { Name = KnownOtelConfigNames.ExporterOtlpEndpoint, Value = "http://localhost:6001" });
            slot.SiteConfig.AppSettings.Add(new AppServiceNameValuePair { Name = "WEBSITE_ENABLE_ASPIRE_OTEL_SIDECAR", Value = "true" });
            slot.SiteConfig.AppSettings.Add(new AppServiceNameValuePair { Name = KnownOtelConfigNames.CollectorUrl, Value = dashboardUri });
            slot.SiteConfig.AppSettings.Add(new AppServiceNameValuePair { Name = KnownOtelConfigNames.ClientId, Value = acrClientIdParameter });

            var websiteRaName = BicepFunction.CreateGuid(slot.Id, contributorId, websiteRaId);
            roleAssignment = new RoleAssignment(raResourceName)
            {
                Name = websiteRaName,
                Scope = new IdentifierExpression(slot.BicepIdentifier),
                PrincipalType = RoleManagementPrincipalType.ServicePrincipal,
                PrincipalId = contributorPrincipalId,
                RoleDefinitionId = websiteRaId,
            };
        }

        return roleAssignment!;
    }

    private void EnableApplicationInsightsForWebSite(object webSite)
    {
        var appInsightsInstrumentationKey = environmentContext.Environment.AzureAppInsightsInstrumentationKeyReference.AsProvisioningParameter(Infra);
        var appInsightsConnectionString = environmentContext.Environment.AzureAppInsightsConnectionStringReference.AsProvisioningParameter(Infra);

        if (webSite is WebSite site)
        {
            site.SiteConfig.AppSettings.Add(new AppServiceNameValuePair
            {
                Name = "APPINSIGHTS_INSTRUMENTATIONKEY",
                Value = appInsightsInstrumentationKey
            });
            site.SiteConfig.AppSettings.Add(new AppServiceNameValuePair
            {
                Name = "APPLICATIONINSIGHTS_CONNECTION_STRING",
                Value = appInsightsConnectionString
            });
            site.SiteConfig.AppSettings.Add(new AppServiceNameValuePair
            {
                Name = "ApplicationInsightsAgent_EXTENSION_VERSION",
                Value = "~3"
            });
        }
        else if (webSite is WebSiteSlot slot)
        {
            // Website configuration for Application Insights
            slot.SiteConfig.AppSettings.Add(new AppServiceNameValuePair
            {
                Name = "APPINSIGHTS_INSTRUMENTATIONKEY",
                Value = appInsightsInstrumentationKey
            });

            slot.SiteConfig.AppSettings.Add(new AppServiceNameValuePair
            {
                Name = "APPLICATIONINSIGHTS_CONNECTION_STRING",
                Value = appInsightsConnectionString
            });

            slot.SiteConfig.AppSettings.Add(new AppServiceNameValuePair
            {
                Name = "ApplicationInsightsAgent_EXTENSION_VERSION",
                Value = "~3"
            });
        }                                                  
    }

    /// <summary>
    /// Updates endpoint mappings to use deployment slot hostnames.
    /// </summary>
    private void UpdateHostNameForSlot()
    {
        foreach (var (name, mapping) in _endpointMapping.ToList())
        {
            _slotEndpointMapping[name] = mapping with { Host = _websiteSlotHostNameParameter };
        }
    }

    /// <summary>
    /// Configures sticky slot settings to ensure deployment slot specific app settings remains with each slot during swaps.
    /// </summary>
    /// <param name="parentWebSite">The parent WebSite resource.</param>
    /// <param name="stickyConfigNames">The set of deployment slot app settings</param>
    private void AddStickySlotSettings(WebSite? parentWebSite, HashSet<string> stickyConfigNames)
    {
        if (stickyConfigNames.Count == 0)
        {
            return;
        }

        // A site can only have one slotConfigNames resource, so merge into one added by user customization if present.
        var existingSlotConfigNames = Infra.GetProvisionableResources()
            .OfType<SlotConfigNames>()
            .FirstOrDefault(s => ReferenceEquals(s.Parent, parentWebSite));

        if (existingSlotConfigNames is not null)
        {
            var appSettingNames = (IBicepValue)existingSlotConfigNames.AppSettingNames;
            if (appSettingNames.Kind == BicepValueKind.Expression)
            {
                // The list is backed by an expression (e.g. a parameter), so compose it with Bicep union().
                var mergedNames = new ProvisioningVariable($"{existingSlotConfigNames.BicepIdentifier}_appSettingNames", typeof(string[]))
                {
                    Value = new FunctionCallExpression(
                        new IdentifierExpression("union"),
                        appSettingNames.Compile(),
                        new ArrayExpression([.. stickyConfigNames.Select(n => new StringLiteralExpression(n))]))
                };
                Infra.Add(mergedNames);
                existingSlotConfigNames.AppSettingNames = mergedNames;
                return;
            }

            var existingNames = existingSlotConfigNames.AppSettingNames
                .Where(n => ((IBicepValue)n).Kind == BicepValueKind.Literal)
                .Select(n => n.Value)
                .ToHashSet(StringComparer.Ordinal);

            foreach (var stickyConfig in stickyConfigNames)
            {
                if (existingNames.Add(stickyConfig))
                {
                    existingSlotConfigNames.AppSettingNames.Add(stickyConfig);
                }
            }

            return;
        }

        SlotConfigNames slotConfigNames = new("slotConfigNames")
        {
            Parent = parentWebSite
        };

        foreach (var stickyConfig in stickyConfigNames)
        {
            slotConfigNames.AppSettingNames.Add(stickyConfig);
        }

        Infra.Add(slotConfigNames);
    }

    enum SecretType
    {
        None,
        Normal,
        KeyVault
    }
}
