// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Reflection;
using System.Text.Json;
using Aspire.Dashboard.Configuration;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Utils;
using Aspire.Hosting;
using Aspire.DashboardService.Proto.V1;
using Aspire.Tests.Shared;
using Google.Protobuf.WellKnownTypes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Components.Server.ProtectedBrowserStorage;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Playwright;
using Xunit;

namespace Aspire.Dashboard.Tests.Integration.Playwright.Infrastructure;

public class DashboardServerFixture : IAsyncLifetime
{
    // Keep tests sharing this fixture sequential through browser-context disposal so a previous
    // Blazor circuit cannot continue using fixture services after the next test starts.
    internal SemaphoreSlim TestGate { get; } = new(1, 1);

    public Dictionary<string, string?> Configuration { get; }

    public DashboardWebApplication DashboardApp { get; private set; } = null!;

    // Can't have multiple fixtures when one is generic. Workaround by nesting playwright fixture.
    public PlaywrightFixture PlaywrightFixture { get; }

    protected virtual IReadOnlyList<ResourceViewModel>? Resources => null;

    protected virtual string? ApplicationName => null;

    protected virtual void ConfigureServices(IServiceCollection services)
    {
    }

    public DashboardServerFixture()
    {
        PlaywrightFixture = new PlaywrightFixture();

        Configuration = new Dictionary<string, string?>
        {
            [DashboardConfigNames.DashboardFrontendUrlName.ConfigKey] = "http://127.0.0.1:0",
            [DashboardConfigNames.DashboardOtlpHttpUrlName.ConfigKey] = "http://127.0.0.1:0",
            [DashboardConfigNames.DashboardOtlpAuthModeName.ConfigKey] = nameof(OtlpAuthMode.Unsecured),
            [DashboardConfigNames.DashboardFrontendAuthModeName.ConfigKey] = nameof(FrontendAuthMode.Unsecured)
        };
    }

    public async ValueTask InitializeAsync()
    {
        await PlaywrightFixture.InitializeAsync();

        DashboardApp = CreateDashboardApp(Configuration, Resources, ConfigureServices, ApplicationName);

        await DashboardApp.StartAsync();

        if (Resources is not null)
        {
            var writer = DashboardApp.Services.GetRequiredService<IResourceRepositoryWriter>();
            await writer.ReplaceResourcesAsync(Resources.Select(CreateResource).ToList());
        }
    }

    internal static DashboardWebApplication CreateDashboardApp(
        IReadOnlyDictionary<string, string?> configuration,
        IReadOnlyList<ResourceViewModel>? resources = null,
        Action<IServiceCollection>? configureServices = null,
        string? applicationName = null)
    {
        const string aspireDashboardAssemblyName = "Aspire.Dashboard";
        var currentAssemblyName = Assembly.GetExecutingAssembly().GetName().Name!;
        var currentAssemblyDirectory = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location)!;
        var aspireAssemblyDirectory = currentAssemblyDirectory.Replace(currentAssemblyName, aspireDashboardAssemblyName);

        var config = new ConfigurationManager().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [KnownConfigNames.DashboardTelemetryOptOut] = "true"
        }).AddInMemoryCollection(configuration).Build();

        // Add services to the container.
        return new DashboardWebApplication(
            options: new WebApplicationOptions
            {
                EnvironmentName = "Development",
                ContentRootPath = aspireAssemblyDirectory,
                WebRootPath = Path.Combine(aspireAssemblyDirectory, "wwwroot"),
                ApplicationName = aspireDashboardAssemblyName,
            },
            preConfigureBuilder: builder =>
            {
                builder.Configuration.AddConfiguration(config);
                var dashboardClient = applicationName is null
                    ? new MockDashboardClient(resources)
                    : new MockDashboardClient(resources) { ApplicationName = applicationName };
                builder.Services.AddSingleton<IDashboardClient>(dashboardClient);
                builder.Services.AddSingleton<IRepositoryFactory>(
                    services => new MockRepositoryFactory(services, dashboardClient));
                configureServices?.Invoke(builder.Services);
            });
    }

    private static Resource CreateResource(ResourceViewModel resource)
    {
        var result = new Resource
        {
            Name = resource.Name,
            DisplayName = resource.DisplayName,
            ResourceType = resource.ResourceType,
            Uid = resource.Uid,
            State = resource.State ?? string.Empty,
            StateStyle = resource.StateStyle ?? string.Empty
        };

        if (resource.CreationTimeStamp is { } creationTimeStamp)
        {
            result.CreatedAt = Timestamp.FromDateTime(creationTimeStamp.ToUniversalTime());
        }
        if (resource.StartTimeStamp is { } startTimeStamp)
        {
            result.StartedAt = Timestamp.FromDateTime(startTimeStamp.ToUniversalTime());
        }
        if (resource.StopTimeStamp is { } stopTimeStamp)
        {
            result.StoppedAt = Timestamp.FromDateTime(stopTimeStamp.ToUniversalTime());
        }

        result.Urls.AddRange(resource.Urls.Select(url => new Url
        {
            EndpointName = url.EndpointName ?? string.Empty,
            FullUrl = url.Url.AbsoluteUri,
            IsInternal = url.IsInternal,
            IsInactive = url.IsInactive,
            DisplayProperties = new UrlDisplayProperties
            {
                DisplayName = url.DisplayProperties.DisplayName,
                SortOrder = url.DisplayProperties.SortOrder
            }
        }));

        return result;
    }

    /// <summary>
    /// Seeds protected resource tags in the page's local storage before the dashboard loads.
    /// Each test uses a new browser context, so the tags don't leak into other tests.
    /// </summary>
    public async Task AddResourceTagsAsync(IPage page, Dictionary<string, List<string>> tagsByResource)
    {
        var applicationName = DashboardApp.Services.GetRequiredService<IOptions<DashboardOptions>>().Value.GetApplicationNameOrDefault();
        var key = BrowserStorageKeys.ResourceTagsKey(applicationName);
        string? protectedValue = null;
        var jsRuntime = new TestJSRuntime
        {
            OnInvoke = call =>
            {
                Assert.Equal("localStorage.setItem", call.Identifier);
                protectedValue = Assert.IsType<string>(call.Args![1]);
                return null;
            }
        };
        var storage = new ProtectedLocalStorage(jsRuntime, DashboardApp.Services.GetRequiredService<IDataProtectionProvider>());
        await storage.SetAsync(key, tagsByResource);

        Assert.NotNull(protectedValue);
        await page.AddInitScriptAsync($"localStorage.setItem({JsonSerializer.Serialize(key)}, {JsonSerializer.Serialize(protectedValue)});");
    }

    public async ValueTask DisposeAsync()
    {
        await PlaywrightFixture.DisposeAsync();
        await DashboardApp.DisposeAsync();
    }
}
