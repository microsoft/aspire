// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIREPIPELINES003
#pragma warning disable ASPIREAZURE003

using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Pipelines;
using Azure.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Aspire.Hosting.Azure;

/// <summary>
/// Represents an Azure App Service Web Site resource.
/// </summary>
public class AzureAppServiceWebSiteResource : AzureProvisioningResource
{
    /// <inheritdoc/>
    public override string ResourceTypeDisplayName => "Azure App Service";

    /// <summary>
    /// Initializes a new instance of the <see cref="AzureAppServiceWebSiteResource"/> class.
    /// </summary>
    /// <param name="name">The name of the resource in the Aspire application model.</param>
    /// <param name="configureInfrastructure">Callback to configure the Azure resources.</param>
    /// <param name="targetResource">The target resource that this Azure Web Site is being created for.</param>
    public AzureAppServiceWebSiteResource(string name, Action<AzureResourceInfrastructure> configureInfrastructure, IResource targetResource)
        : base(name, configureInfrastructure)
    {
        TargetResource = targetResource;

        // Add pipeline step annotation for deploy
        Annotations.Add(new PipelineStepAnnotation((factoryContext) =>
        {
            // Get the deployment target annotation
            var deploymentTargetAnnotation = targetResource.GetDeploymentTargetAnnotation();
            if (deploymentTargetAnnotation is null)
            {
                return [];
            }

            var steps = new List<PipelineStep>();

            var websiteGetHostNameStep = new PipelineStep
            {
                Name = $"fetch-{targetResource.Name}-hostname",
                Action = async ctx =>
                {
                    var computeEnv = (AzureAppServiceEnvironmentResource)deploymentTargetAnnotation.ComputeEnvironment!;

                    if (!computeEnv.TryGetLastAnnotation<AzureAppServiceEnvironmentContextAnnotation>(out var environmentContextAnnotation))
                    {
                        ctx.ReportingStep.Log(LogLevel.Information, $"No environment context annotation found on the target resource");
                        return;
                    }

                    var context = environmentContextAnnotation.EnvironmentContext.GetAppServiceContext(targetResource);

                    // Get the website name (and slot name, if applicable)
                    var websiteName = await GetAppServiceWebsiteNameAsync(ctx, computeEnv.EnableRegionalDnl).ConfigureAwait(false);
                    string websiteSlotName = string.Empty;

                    if (computeEnv.DeploymentSlotParameter is not null || computeEnv.DeploymentSlot is not null)
                    {
                        var deploymentSlotValue = computeEnv.DeploymentSlotParameter != null
                            ? await computeEnv.DeploymentSlotParameter.GetValueAsync(ctx.CancellationToken).ConfigureAwait(false) ?? string.Empty
                            : computeEnv.DeploymentSlot!;
                        websiteSlotName = await GetAppServiceWebsiteNameAsync(ctx, computeEnv.EnableRegionalDnl, deploymentSlotValue).ConfigureAwait(false);
                    }

                    if (!computeEnv.EnableRegionalDnl)
                    {
                        SetAppServiceHostNames(context,
                            $"{websiteName}.{AzureAppServiceDnsSuffix}",
                            string.IsNullOrWhiteSpace(websiteSlotName) ? null : $"{websiteSlotName}.{AzureAppServiceDnsSuffix}");
                        return;
                    }

                    ctx.ReportingStep.Log(LogLevel.Information, $"Fetching host name for {websiteName}");

                    var hostName = await GetDnlHostNameAsync(websiteName, "Site", ctx).ConfigureAwait(false);
                    string? slotHostName = null;

                    if (!string.IsNullOrWhiteSpace(websiteSlotName))
                    {
                        slotHostName = await GetDnlHostNameAsync(websiteSlotName, "Slot", ctx).ConfigureAwait(false);
                    }

                    if (hostName is not null)
                    {
                        ctx.ReportingStep.Log(LogLevel.Information, $"Fetched host name {hostName} for {websiteName}");

                        SetAppServiceHostNames(context, hostName, slotHostName);
                    }
                },
                Tags = ["fetch-website-hostname"],
                DependsOnSteps = [AzureEnvironmentResource.CreateProvisioningContextStepName],
            };

            steps.Add(websiteGetHostNameStep);

            if (!targetResource.TryGetEndpoints(out var endpoints))
            {
                endpoints = [];
            }

            var printResourceSummary = new PipelineStep
            {
                Name = $"print-{targetResource.Name}-summary",
                Description = $"Prints the deployment summary and URL for {targetResource.Name}.",
                Action = async ctx =>
                {
                    var computeEnv = (AzureAppServiceEnvironmentResource)deploymentTargetAnnotation.ComputeEnvironment!;
                    string? deploymentSlot = null;

                    if (computeEnv.DeploymentSlot is not null || computeEnv.DeploymentSlotParameter is not null)
                    {
                        deploymentSlot = computeEnv.DeploymentSlotParameter is null ?
                           computeEnv.DeploymentSlot :
                           await computeEnv.DeploymentSlotParameter.GetValueAsync(ctx.CancellationToken).ConfigureAwait(false);
                    }

                    // The host names are resolved by the fetch-{name}-hostname step, which runs before provisioning.
                    var hostName = string.IsNullOrWhiteSpace(deploymentSlot) ? WebsiteHostName : WebsiteSlotHostName;
                    var endpoint = $"https://{hostName}";
                    var websiteName = await GetAppServiceWebsiteNameAsync(ctx, computeEnv.EnableRegionalDnl).ConfigureAwait(false);
                    var portalLink = await AppSvcUrls.GetPortalLinkAsync(computeEnv, websiteName, deploymentSlot, ctx.CancellationToken).ConfigureAwait(false);
                    var summaryValue = $"[{endpoint}]({endpoint}) ({portalLink})";

                    ctx.ReportingStep.Log(LogLevel.Information, new MarkdownString($"Successfully deployed **{targetResource.Name}** to {summaryValue}"));
                    ctx.Summary.Add(targetResource.Name, new MarkdownString(summaryValue));
                },
                Tags = ["print-summary"],
                RequiredBySteps = [WellKnownPipelineSteps.Deploy]
            };

            var deployStep = new PipelineStep
            {
                Name = $"deploy-{targetResource.Name}",
                Description = $"Aggregation step for deploying {targetResource.Name} to Azure App Service.",
                Action = _ => Task.CompletedTask,
                Tags = [WellKnownPipelineTags.DeployCompute]
            };

            deployStep.DependsOn(printResourceSummary);

            steps.Add(deployStep);
            steps.Add(printResourceSummary);

            return steps;
        }));

        // Add pipeline configuration annotation to wire up dependencies
        Annotations.Add(new PipelineConfigurationAnnotation((context) =>
        {
            var provisionSteps = context.GetSteps(this, WellKnownPipelineTags.ProvisionInfrastructure);

            // The app deployment should depend on push steps from the target resource
            var pushSteps = context.GetSteps(targetResource, WellKnownPipelineTags.PushContainerImage);
            provisionSteps.DependsOn(pushSteps);

            // Ensure all fetch website host steps run before provision
            var fetchWebsiteHostNameSteps = context.GetSteps("fetch-website-hostname");
            provisionSteps.DependsOn(fetchWebsiteHostNameSteps);

            // Ensure summary step runs after provision
            context.GetSteps(this, "print-summary").DependsOn(provisionSteps);
        }));
    }

    /// <summary>
    /// Gets the target resource that this Azure Web Site is being created for.
    /// </summary>
    public IResource TargetResource { get; }

    /// <summary>
    /// Website host name.
    /// </summary>
    private string WebsiteHostName { get; set; } = string.Empty;

    /// <summary>
    /// Website slot host name.
    /// </summary>
    private string? WebsiteSlotHostName { get; set; }

    /// <summary>
    /// Gets the Azure App Service website name, optionally including the deployment slot suffix.
    /// </summary>
    /// <param name="context">The pipeline step context.</param>
    /// <param name="regionalDnlEnabled">Whether regional DNL (Domain Name Label) is enabled for the website.</param>
    /// <param name="deploymentSlot">The optional deployment slot name to append to the website name.</param>
    /// <returns>A task that represents the asynchronous operation. The task result contains the website name.</returns>
    private async Task<string> GetAppServiceWebsiteNameAsync(PipelineStepContext context, bool regionalDnlEnabled = false, string? deploymentSlot = null)
    {
        var computerEnv = (AzureAppServiceEnvironmentResource)TargetResource.GetDeploymentTargetAnnotation()!.ComputeEnvironment!;
        var websiteSuffix = await computerEnv.WebSiteSuffix.GetValueAsync(context.CancellationToken).ConfigureAwait(false);
        var websiteName = $"{TargetResource.Name.ToLowerInvariant()}-{websiteSuffix}";

        // Apply length constraints based on whether regional DNL is enabled
        if (regionalDnlEnabled)
        {
            if (string.IsNullOrWhiteSpace(deploymentSlot))
            {
                return TruncateToMaxLength(websiteName, MaxWebsiteNameLengthWithDnl);
            }
            websiteName = TruncateToMaxLength(websiteName, MaxWebsiteHostNameLengthWithSlotAndDnl);
            var trimmedSlotName = TruncateToMaxLength(deploymentSlot, MaxDeploymentSlotNameLengthWithDnl);
            websiteName += $"-{trimmedSlotName}";

            return websiteName;
        }
        else
        {
            if (string.IsNullOrWhiteSpace(deploymentSlot))
            {
                return TruncateToMaxLength(websiteName, 60);
            }

            websiteName = TruncateToMaxLength(websiteName, MaxWebSiteNamePrefixLengthWithSlot);
            websiteName += $"-{deploymentSlot}";

            return TruncateToMaxLength(websiteName, MaxHostPrefixLengthWithSlot);
        }
    }

    /// <summary>
    /// Fetch the App Service hostname for a given resource.
    /// </summary>
    /// <param name="websiteName">website name</param>
    /// <param name="resourceType">resource type (site or slot)</param>
    /// <param name="context">pipeline step context</param>
    /// <returns></returns>
    /// <exception cref="InvalidOperationException"></exception>
    internal static async Task<string?> GetDnlHostNameAsync(string websiteName, string resourceType, PipelineStepContext context)
    {
        context.ReportingStep.Log(LogLevel.Information, $"Fetching DNL host name for: {websiteName}");
        var armContext = await GetArmContextAsync(context).ConfigureAwait(false);

        // Prepare ARM endpoint and request
        var url = $"{AzureManagementEndpoint}/subscriptions/{armContext.SubscriptionId}/providers/Microsoft.Web/locations/{armContext.Location}/CheckNameAvailability?api-version=2025-03-01";
        var requestBody = new
        {
            name = websiteName,
            type = resourceType,
            autoGeneratedDomainNameLabelScope = "TenantReuse"
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(requestBody), System.Text.Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", armContext.AccessToken);

        using var response = await armContext.HttpClient.SendAsync(request, context.CancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            // Surface the ARM error payload (code/message), which explains failures such as authorization or invalid names.
            var errorBody = await response.Content.ReadAsStringAsync(context.CancellationToken).ConfigureAwait(false);
            throw new InvalidOperationException($"Failed to check App Service name availability for '{websiteName}' ({(int)response.StatusCode} {response.ReasonPhrase}): {errorBody}");
        }

        using var responseStream = await response.Content.ReadAsStreamAsync(context.CancellationToken).ConfigureAwait(false);
        using var doc = await System.Text.Json.JsonDocument.ParseAsync(responseStream, cancellationToken: context.CancellationToken).ConfigureAwait(false);

        var root = doc.RootElement;

        if (!root.TryGetProperty("hostName", out var hostNameElement) || hostNameElement.ValueKind != System.Text.Json.JsonValueKind.String)
        {
            throw new InvalidOperationException("The Azure management API response did not contain the expected 'hostName' string property.");
        }

        var hostName = hostNameElement.GetString();
        return hostName!;
    }

    private void SetAppServiceHostNames(AppService.AzureAppServiceWebsiteContext context, string websiteHostName, string? websiteSlotHostName)
    {
        context.SetWebsiteHostName(websiteHostName, websiteSlotHostName);

        this.WebsiteHostName = websiteHostName;
        this.WebsiteSlotHostName = websiteSlotHostName;
    }

    private static string TruncateToMaxLength(string value, int maxLength)
    {
        if (value.Length <= maxLength)
        {
            return value;
        }
        return value.Substring(0, maxLength);
    }

    private sealed record ArmContext(
        HttpClient HttpClient,
        string SubscriptionId,
        string ResourceGroupName,
        string Location,
        string AccessToken);

    private static async Task<ArmContext> GetArmContextAsync(PipelineStepContext context)
    {
        var httpClientFactory = context.Services.GetService<IHttpClientFactory>();
        if (httpClientFactory is null)
        {
            throw new InvalidOperationException("IHttpClientFactory is not registered in the service provider.");
        }

        var tokenCredentialProvider = context.Services.GetRequiredService<ITokenCredentialProvider>();

        var azureEnvironment = context.Model.Resources.OfType<AzureEnvironmentResource>().FirstOrDefault();
        if (azureEnvironment == null)
        {
            throw new InvalidOperationException("AzureEnvironmentResource must be present in the application model.");
        }

        var provisioningContext = await azureEnvironment.ProvisioningContextTask.Task.ConfigureAwait(false);
        var subscriptionId = provisioningContext.Subscription.Id.SubscriptionId?.ToString()
            ?? throw new InvalidOperationException("SubscriptionId is required.");
        var resourceGroupName = provisioningContext.ResourceGroup.Name
            ?? throw new InvalidOperationException("ResourceGroup name is required.");
        var location = provisioningContext.Location.Name
            ?? throw new InvalidOperationException("Location is required.");

        var tokenRequest = new TokenRequestContext([AzureManagementScope]);
        var token = await tokenCredentialProvider.TokenCredential
            .GetTokenAsync(tokenRequest, context.CancellationToken)
            .ConfigureAwait(false);

        var httpClient = httpClientFactory.CreateClient();

        return new ArmContext(httpClient, subscriptionId, resourceGroupName, location, token.Token);
    }

    private const string AzureManagementScope = "https://management.azure.com/.default";
    private const string AzureManagementEndpoint = "https://management.azure.com/";
    private const string AzureAppServiceDnsSuffix = "azurewebsites.net";

    // For Azure App Service, the maximum length for a host name is 63 characters. With slot, the host name is 59 characters, with 4 characters reserved for random slot suffix (very edge case).
    // Source of truth: https://msazure.visualstudio.com/One/_git/AAPT-Antares-Websites?path=%2Fsrc%2FHosting%2FAdministrationService%2FMicrosoft.Web.Hosting.Administration.Api%2FCommonConstants.cs&_a=contents&version=GBdev
    internal const int MaxHostPrefixLengthWithSlot = 59;
    internal const int MaxWebSiteNamePrefixLengthWithSlot = 40;

    // Length constraints with DNL (region suffix is 17 characters including hyphen)
    internal const int MaxWebsiteNameLengthWithDnl = 43;
    internal const int MaxWebsiteHostNameLengthWithSlotAndDnl = 23;
    internal const int MaxDeploymentSlotNameLengthWithDnl = 18;
}
