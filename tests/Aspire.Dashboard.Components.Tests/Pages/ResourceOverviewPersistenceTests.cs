// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Threading.Channels;
using Aspire.Dashboard.Components.Layout;
using Aspire.Dashboard.Components.Pages;
using Aspire.Dashboard.Components.Resize;
using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Tests.Shared;
using Aspire.Tests.Shared.DashboardModel;
using Bunit;
using Google.Protobuf.WellKnownTypes;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace Aspire.Dashboard.Components.Tests.Pages;

[TestClass]
[UseCulture("en-US")]
public class ResourceOverviewPersistenceTests : DashboardTestContext
{
    [TestMethod]
    [DataRow("Persistent", KnownResourceState.Running, "Running", true)]
    [DataRow("Persistent", KnownResourceState.Exited, "Exited", true)]
    [DataRow("Session", KnownResourceState.Running, "Running", false)]
    [DataRow("Session", KnownResourceState.Exited, "Exited", false)]
    [DataRow(null, KnownResourceState.Running, "Running", false)]
    [DataRow(null, KnownResourceState.Exited, "Exited", false)]
    [DataRow("Unknown", KnownResourceState.Running, "Running", false)]
    public async Task Status_PersistentLifetimeIsSeparateFromCurrentState(string? lifetime, KnownResourceState state, string expectedState, bool persistent)
    {
        var viewport = new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false);
        var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceViewModelChange>>();
        var client = new TestDashboardClient(isEnabled: true,
            initialResources: [CreateContainer(lifetime, state)], resourceChannelProvider: () => channel);
        ResourceSetupHelpers.SetupResourceOverview(this, viewport, client);
        Services.GetRequiredService<NavigationManager>().NavigateTo("/resources/cache");
        var cut = Render<ResourcesLayout>(p => p.AddCascadingValue(viewport).Add(p => p.Body, builder =>
        {
            builder.OpenComponent<Overview>(0);
            builder.AddAttribute(1, nameof(Overview.ResourceName), "cache");
            builder.CloseComponent();
        }));

        void AssertStatus(string stateText, bool hasPersistentLifetime)
        {
            var status = cut.Find("[aria-labelledby='overview-status-title']");
            var values = status.QuerySelectorAll(".overview-status-grid td.nameColumn").ToDictionary(
                cell => cell.TextContent.Trim(), cell => cell.NextElementSibling!);
            Assert.AreEqual(stateText, values["State"].TextContent.Trim());
            Assert.ContainsSingle(values["State"].QuerySelectorAll("svg.severity-icon"));
            Assert.AreEqual(state == KnownResourceState.Running, values.TryGetValue("Health state", out var health));
            if (health is not null)
            {
                Assert.AreEqual("Healthy", health.TextContent.Trim());
                Assert.ContainsSingle(health.QuerySelectorAll("svg.severity-icon"));
            }
            Assert.AreEqual("Container", values["Type"].TextContent.Trim());
            Assert.AreEqual(hasPersistentLifetime, values.ContainsKey("Container lifetime"));
            var row = cut.Find(".resource-row[data-resource-name='cache']");
            var expectedType = hasPersistentLifetime ? "Container (persistent)" : "Container";
            Assert.AreEqual("cache", row.QuerySelector(".resource-row-name")!.TextContent);
            AssertEx.All(cut.FindAll(".resource-status-type"), type => Assert.AreEqual(expectedType, type.TextContent));
            Assert.AreEqual($"{stateText}; {expectedType}{(state == KnownResourceState.Running ? "; Health state: Healthy" : "")}",
                row.QuerySelector(".resource-row-link")!.GetAttribute("aria-description"));
            Assert.AreEqual(hasPersistentLifetime ? 1 : 0, row.QuerySelectorAll(".resource-row-icon .persistent-container-badge").Length);
            Assert.AreEqual(hasPersistentLifetime ? 1 : 0, cut.FindAll(".resource-header-icon .persistent-container-badge").Count);
            Assert.IsEmpty(cut.FindAll(".persistent-container-icon"));
            if (hasPersistentLifetime)
            {
                var lifetimeValue = values["Container lifetime"].QuerySelector("[aria-description]")!;
                Assert.AreEqual("Persistent", lifetimeValue.TextContent);
                const string description = "Not automatically stopped when the AppHost stops. This lifetime does not guarantee durable data.";
                Assert.AreEqual(description, lifetimeValue.GetAttribute("data-tooltip"));
                Assert.AreEqual(description, lifetimeValue.GetAttribute("aria-description"));
            }
        }

        cut.WaitForAssertion(() => AssertStatus(expectedState, persistent));

        // Metadata can change on an existing resource, without changing its selection or current state.
        await channel.Writer.WriteAsync([new(ResourceViewModelChangeType.Upsert, CreateContainer(persistent ? "Session" : "Persistent", state))]);
        cut.WaitForAssertion(() => AssertStatus(expectedState, !persistent));
        Assert.AreSequenceEqual(["cache"], cut.Instance.SelectedResourceNames);
    }

    private static ResourceViewModel CreateContainer(string? lifetime, KnownResourceState state) =>
        ModelTestHelpers.CreateResource("cache", state: state, properties: lifetime is null ? [] : new()
        {
            [KnownProperties.Container.Lifetime] = new(KnownProperties.Container.Lifetime, Value.ForString(lifetime), false, null, 0, null, false)
        });
}
