// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Threading.Channels;
using Aspire.Dashboard.Components.Layout;
using Aspire.Dashboard.Components.Pages;
using Aspire.Dashboard.Components.Resize;
using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Tests.Shared;
using Aspire.Dashboard.Utils;
using Aspire.Tests.Shared.DashboardModel;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Aspire.Dashboard.Components.Tests.Pages;

[UseCulture("en-US")]
public class ResourceOverviewScrollTests : DashboardTestContext
{
    [Fact]
    public async Task SelectionChanges_ScrollToTop_ResourceUpdatesDoNot()
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        var client = new TestDashboardClient(isEnabled: true,
            initialResources:
            [
                ModelTestHelpers.CreateResource("api", state: KnownResourceState.Running),
                ModelTestHelpers.CreateResource("cache", state: KnownResourceState.Running)
            ],
            resourceChannelProvider: () => channel);
        ResourceSetupHelpers.SetupResourceOverview(this, viewport, client);
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/resources/api");
        string? resourceName = "api";
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport).Add(p => p.Body, builder =>
        {
            builder.OpenComponent<Overview>(0);
            builder.AddAttribute(1, nameof(Overview.ResourceName), resourceName);
            builder.CloseComponent();
        }));
        cut.WaitForAssertion(() => Assert.Equal("api", cut.Find(".resource-overview").GetAttribute("data-resource-name")));
        AssertScrollCount(0);

        // The user can be reading further down the page when a resource changes, so an update must not move it.
        await channel.Writer.WriteAsync([new(ResourceViewModelChangeType.Upsert, ModelTestHelpers.CreateResource("api", state: KnownResourceState.Exited))]);
        cut.WaitForAssertion(() => Assert.Contains("Exited", cut.Find("[aria-labelledby='overview-status-title']").TextContent));
        AssertScrollCount(0);

        Navigate("/resources/cache", "cache");
        cut.WaitForAssertion(() => AssertScrollCount(1));

        Navigate(DashboardUrls.ResourceListUrl(), name: null);
        cut.WaitForAssertion(() => AssertScrollCount(2));

        // The overview of several resources is the same component as the overview of all of them.
        Navigate("/resources?resource=api&resource=cache", name: null);
        cut.WaitForAssertion(() => AssertScrollCount(3));

        void Navigate(string url, string? name)
        {
            resourceName = name;
            navigation.NavigateTo(url);
            cut.Render();
        }

        void AssertScrollCount(int expected)
        {
            var invocations = JSInterop.Invocations["scrollToTop"];
            Assert.Equal(expected, invocations.Count);
            Assert.All(invocations, invocation => Assert.Equal(".resource-overview", Assert.Single(invocation.Arguments)));
        }
    }
}
