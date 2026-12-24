// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Threading.Channels;
using Aspire.Dashboard.Components.Resize;
using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Tests.Shared;
using Aspire.Dashboard.Utils;
using Aspire.Tests.Shared.DashboardModel;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.FluentUI.AspNetCore.Components;
using Xunit;
using LegacyResources = Aspire.Dashboard.Components.Legacy.Pages.Resources;

namespace Aspire.Dashboard.Components.Tests.Pages;

public class LegacyResourcesTests : DashboardTestContext
{
    [Fact]
    public async Task Render_PreferencesPending_RendersGridAndAppliesSavedUrlPreference()
    {
        const string url = "https://localhost:7443/catalog";
        var finishPreferencesRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var localStorage = new TestLocalStorage
        {
            OnBeforeGetUnprotectedAsync = key => key == BrowserStorageKeys.ShowAllResourceUrls ? finishPreferencesRead.Task : Task.CompletedTask
        };
        await localStorage.SetUnprotectedAsync(BrowserStorageKeys.ShowAllResourceUrls, true);

        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var resource = ModelTestHelpers.CreateResource("catalog", state: KnownResourceState.Running,
            urls: [new("https", new Uri(url), false, false, UrlDisplayPropertiesViewModel.Empty)]);
        var client = new TestDashboardClient(isEnabled: true, initialResources: [resource],
            resourceChannelProvider: Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>);
        JSInterop.Mode = JSRuntimeMode.Loose;
        JSInterop.SetupModule(invocation => invocation.Arguments[0] is string path && path.Contains(nameof(FluentMultiSplitter), StringComparison.Ordinal));
        ResourceSetupHelpers.SetupResourcesPage(this, viewport, client, localStorage);
        Services.GetRequiredService<NavigationManager>().NavigateTo("/legacy");

        var cut = Render<LegacyResources>(p => p.AddCascadingValue(viewport));

        Assert.Equal(1, localStorage.SnapshotReadCount);
        Assert.Equal("region", cut.Find("#resourcesScrollContainer").GetAttribute("role"));

        finishPreferencesRead.SetResult();
        await cut.WaitForAssertionAsync(() => Assert.Equal(url, cut.Find(".expanded-url a").GetAttribute("href")));
    }
}
