// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Globalization;
using Aspire.Dashboard.Components.Controls;
using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Resources;
using Aspire.Dashboard.Tests.Shared;
using Aspire.Tests.Shared.DashboardModel;
using Bunit;
using Google.Protobuf.WellKnownTypes;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.FluentUI.AspNetCore.Components;

namespace Aspire.Dashboard.Components.Tests.Controls;

[TestClass]
[UseCulture("en-US")]
public class ResourceDetailsTests : DashboardTestContext
{
    [TestMethod]
    public async Task ClickMaskAllSwitch_UpdatedResource_MaskChanged()
    {
        // Arrange
        ResourceSetupHelpers.SetupResourceDetails(this);

        var resource1 = ModelTestHelpers.CreateResource(
            "app1",
            environment: new List<EnvironmentVariableViewModel>
            {
                new EnvironmentVariableViewModel("envvar1", "value!", fromSpec: true),
                new EnvironmentVariableViewModel("envvar2", "value!", fromSpec: true)
            }.ToImmutableArray());

        // Act
        var cut = Render<ResourceDetails>(builder =>
        {
            builder.Add(p => p.ShowSpecOnlyToggle, true);
            builder.Add(p => p.Resource, resource1);
            builder.Add(p => p.ResourceByName, new ConcurrentDictionary<string, ResourceViewModel>([new KeyValuePair<string, ResourceViewModel> (resource1.Name, resource1)]));
        });

        // Assert
        AssertEx.Collection(cut.Instance.FilteredEnvironmentVariables,
            e =>
            {
                Assert.AreEqual("envvar1", e.Name);
                Assert.AreEqual("value!", e.Value);
                Assert.IsTrue(e.IsValueMasked);
            },
            e =>
            {
                Assert.AreEqual("envvar2", e.Name);
                Assert.AreEqual("value!", e.Value);
                Assert.IsTrue(e.IsValueMasked);
            });

        var actionsButton = cut.Find(".resource-details-actions");
        Assert.Contains("toolbar-button", actionsButton.ClassList);
        Assert.Contains("details-toolbar-button", actionsButton.ClassList);
        await actionsButton.ClickAsync(new MouseEventArgs());

        var maskAllSwitch = cut.WaitForElement(".mask-all-switch");

        // HACK. Calling OnClick on the element isn't triggering the event correctly. Instead, call OnClick on the menu item model.
        var item = cut.FindComponents<AspireMenu>().SelectMany(m => m.Instance.Items).Single(s => s.Class == maskAllSwitch.Attributes["class"]!.Value);
        Assert.IsNotNull(item.OnClick);
        await cut.InvokeAsync(item.OnClick);
        cut.Render();

        AssertEx.Collection(cut.Instance.FilteredEnvironmentVariables,
            e =>
            {
                Assert.AreEqual("envvar1", e.Name);
                Assert.IsFalse(e.IsValueMasked);
            },
            e =>
            {
                Assert.AreEqual("envvar2", e.Name);
                Assert.IsFalse(e.IsValueMasked);
            });

        var resource2 = ModelTestHelpers.CreateResource(
            "app1",
            environment: new List<EnvironmentVariableViewModel>
            {
                new EnvironmentVariableViewModel("envvar1", "value!", fromSpec: true),
                new EnvironmentVariableViewModel("envvar2", "value!", fromSpec: true),
                new EnvironmentVariableViewModel("envvar3", "value!", fromSpec: true)
            }.ToImmutableArray());

        cut.Render(builder =>
        {
            builder.Add(p => p.Resource, resource2);
        });

        AssertEx.Collection(cut.Instance.FilteredEnvironmentVariables,
            e =>
            {
                Assert.AreEqual("envvar1", e.Name);
                Assert.IsFalse(e.IsValueMasked);
            },
            e =>
            {
                Assert.AreEqual("envvar2", e.Name);
                Assert.IsFalse(e.IsValueMasked);
            },
            e =>
            {
                Assert.AreEqual("envvar3", e.Name);
                Assert.IsFalse(e.IsValueMasked);
            });
    }

    [TestMethod]
    public async Task ClickMaskAllSwitch_NewResource_MaskChanged()
    {
        // Arrange
        ResourceSetupHelpers.SetupResourceDetails(this);

        var resource1 = ModelTestHelpers.CreateResource(
            "app1",
            environment: new List<EnvironmentVariableViewModel>
            {
                new EnvironmentVariableViewModel("envvar1", "value!", fromSpec: true),
                new EnvironmentVariableViewModel("envvar2", "value!", fromSpec: true)
            }.ToImmutableArray());

        // Act
        var cut = Render<ResourceDetails>(builder =>
        {
            builder.Add(p => p.ShowSpecOnlyToggle, true);
            builder.Add(p => p.Resource, resource1);
            builder.Add(p => p.ResourceByName, new ConcurrentDictionary<string, ResourceViewModel>([new KeyValuePair<string, ResourceViewModel> (resource1.Name, resource1)]));
        });

        // Assert
        AssertEx.Collection(cut.Instance.FilteredEnvironmentVariables,
            e =>
            {
                Assert.AreEqual("envvar1", e.Name);
                Assert.AreEqual("value!", e.Value);
                Assert.IsTrue(e.IsValueMasked);
            },
            e =>
            {
                Assert.AreEqual("envvar2", e.Name);
                Assert.AreEqual("value!", e.Value);
                Assert.IsTrue(e.IsValueMasked);
            });

        var actionsButton = cut.Find(".resource-details-actions");
        await actionsButton.ClickAsync(new MouseEventArgs());

        var maskAllSwitch = cut.WaitForElement(".mask-all-switch");

        // HACK. Calling OnClick on the element isn't triggering the event correctly. Instead, call OnClick on the menu item model.
        var item = cut.FindComponents<AspireMenu>().SelectMany(m => m.Instance.Items).Single(s => s.Class == maskAllSwitch.Attributes["class"]!.Value);
        Assert.IsNotNull(item.OnClick);
        await cut.InvokeAsync(item.OnClick);
        cut.Render();

        AssertEx.Collection(cut.Instance.FilteredEnvironmentVariables,
            e =>
            {
                Assert.AreEqual("envvar1", e.Name);
                Assert.IsFalse(e.IsValueMasked);
            },
            e =>
            {
                Assert.AreEqual("envvar2", e.Name);
                Assert.IsFalse(e.IsValueMasked);
            });

        var resource2 = ModelTestHelpers.CreateResource(
            "app2",
            environment: new List<EnvironmentVariableViewModel>
            {
                new EnvironmentVariableViewModel("envvar1", "value!", fromSpec: true),
                new EnvironmentVariableViewModel("envvar2", "value!", fromSpec: true),
                new EnvironmentVariableViewModel("envvar3", "value!", fromSpec: true)
            }.ToImmutableArray());

        cut.Render(builder =>
        {
            builder.Add(p => p.Resource, resource2);
        });

        AssertEx.Collection(cut.Instance.FilteredEnvironmentVariables,
            e =>
            {
                Assert.AreEqual("envvar1", e.Name);
                Assert.IsTrue(e.IsValueMasked);
            },
            e =>
            {
                Assert.AreEqual("envvar2", e.Name);
                Assert.IsTrue(e.IsValueMasked);
            },
            e =>
            {
                Assert.AreEqual("envvar3", e.Name);
                Assert.IsTrue(e.IsValueMasked);
            });
    }

    [TestMethod]
    public async Task ClickMaskEnvVarSwitch_UpdatedResource_MaskChanged()
    {
        // Arrange
        ResourceSetupHelpers.SetupResourceDetails(this);

        var resource1 = ModelTestHelpers.CreateResource(
            "app1",
            environment: new List<EnvironmentVariableViewModel>
            {
                new EnvironmentVariableViewModel("envvar1", "value!", fromSpec: true),
                new EnvironmentVariableViewModel("envvar2", "value!", fromSpec: true)
            }.ToImmutableArray());

        // Act
        var cut = Render<ResourceDetails>(builder =>
        {
            builder.Add(p => p.ShowSpecOnlyToggle, true);
            builder.Add(p => p.Resource, resource1);
            builder.Add(p => p.ResourceByName, new ConcurrentDictionary<string, ResourceViewModel>([new KeyValuePair<string, ResourceViewModel> (resource1.Name, resource1)]));
        });

        // Assert
        AssertEx.Collection(cut.Instance.FilteredEnvironmentVariables,
            e =>
            {
                Assert.AreEqual("envvar1", e.Name);
                Assert.AreEqual("value!", e.Value);
                Assert.IsTrue(e.IsValueMasked);
            },
            e =>
            {
                Assert.AreEqual("envvar2", e.Name);
                Assert.AreEqual("value!", e.Value);
                Assert.IsTrue(e.IsValueMasked);
            });

        var maskValueButton = cut.Find(".env-var-properties .grid-value-mask-button");
        await maskValueButton.ClickAsync(new MouseEventArgs());

        AssertEx.Collection(cut.Instance.FilteredEnvironmentVariables,
            e =>
            {
                Assert.AreEqual("envvar1", e.Name);
                Assert.IsFalse(e.IsValueMasked);
            },
            e =>
            {
                Assert.AreEqual("envvar2", e.Name);
                Assert.IsTrue(e.IsValueMasked);
            });

        var resource2 = ModelTestHelpers.CreateResource(
            "app1",
            environment: new List<EnvironmentVariableViewModel>
            {
                new EnvironmentVariableViewModel("envvar1", "value!", fromSpec: true),
                new EnvironmentVariableViewModel("envvar2", "value!", fromSpec: true),
                new EnvironmentVariableViewModel("envvar3", "value!", fromSpec: true)
            }.ToImmutableArray());

        cut.Render(builder =>
        {
            builder.Add(p => p.Resource, resource2);
        });

        AssertEx.Collection(cut.Instance.FilteredEnvironmentVariables,
            e =>
            {
                Assert.AreEqual("envvar1", e.Name);
                Assert.IsFalse(e.IsValueMasked);
            },
            e =>
            {
                Assert.AreEqual("envvar2", e.Name);
                Assert.IsTrue(e.IsValueMasked);
            },
            e =>
            {
                Assert.AreEqual("envvar3", e.Name);
                Assert.IsTrue(e.IsValueMasked);
            });
    }

    [TestMethod]
    public async Task ClickMaskEnvVarSwitch_NewResource_MaskChanged()
    {
        // Arrange
        ResourceSetupHelpers.SetupResourceDetails(this);

        var resource1 = ModelTestHelpers.CreateResource(
            "app1",
            environment: new List<EnvironmentVariableViewModel>
            {
                new EnvironmentVariableViewModel("envvar1", "value!", fromSpec: true),
                new EnvironmentVariableViewModel("envvar2", "value!", fromSpec: true)
            }.ToImmutableArray());

        // Act
        var cut = Render<ResourceDetails>(builder =>
        {
            builder.Add(p => p.ShowSpecOnlyToggle, true);
            builder.Add(p => p.Resource, resource1);
            builder.Add(p => p.ResourceByName, new ConcurrentDictionary<string, ResourceViewModel>([new KeyValuePair<string, ResourceViewModel> (resource1.Name, resource1)]));
        });

        // Assert
        AssertEx.Collection(cut.Instance.FilteredEnvironmentVariables,
            e =>
            {
                Assert.AreEqual("envvar1", e.Name);
                Assert.AreEqual("value!", e.Value);
                Assert.IsTrue(e.IsValueMasked);
            },
            e =>
            {
                Assert.AreEqual("envvar2", e.Name);
                Assert.AreEqual("value!", e.Value);
                Assert.IsTrue(e.IsValueMasked);
            });

        var maskValueButton = cut.Find(".env-var-properties .grid-value-mask-button");
        await maskValueButton.ClickAsync(new MouseEventArgs());

        AssertEx.Collection(cut.Instance.FilteredEnvironmentVariables,
            e =>
            {
                Assert.AreEqual("envvar1", e.Name);
                Assert.IsFalse(e.IsValueMasked);
            },
            e =>
            {
                Assert.AreEqual("envvar2", e.Name);
                Assert.IsTrue(e.IsValueMasked);
            });

        var resource2 = ModelTestHelpers.CreateResource(
            "app2",
            environment: new List<EnvironmentVariableViewModel>
            {
                new EnvironmentVariableViewModel("envvar1", "value!", fromSpec: true),
                new EnvironmentVariableViewModel("envvar2", "value!", fromSpec: true),
                new EnvironmentVariableViewModel("envvar3", "value!", fromSpec: true)
            }.ToImmutableArray());

        cut.Render(builder =>
        {
            builder.Add(p => p.Resource, resource2);
        });

        AssertEx.Collection(cut.Instance.FilteredEnvironmentVariables,
            e =>
            {
                Assert.AreEqual("envvar1", e.Name);
                Assert.IsTrue(e.IsValueMasked);
            },
            e =>
            {
                Assert.AreEqual("envvar2", e.Name);
                Assert.IsTrue(e.IsValueMasked);
            },
            e =>
            {
                Assert.AreEqual("envvar3", e.Name);
                Assert.IsTrue(e.IsValueMasked);
            });
    }

    [TestMethod]
    [DataRow("/resources/app1", "/resources/api")]
    [DataRow("/legacy", "/?resource=api")]
    [DataRow("/legacy?view=Graph", "/?resource=api")]
    public async Task OnViewRelationshipAsync_NavigatesToResourceUrlOfCurrentExperience(string currentUrl, string expectedUrl)
    {
        ResourceSetupHelpers.SetupResourceDetails(this);

        var resource = ModelTestHelpers.CreateResource(resourceName: "app1");
        var related = ModelTestHelpers.CreateResource(resourceName: "api");
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo(currentUrl);

        var cut = Render<ResourceDetails>(builder =>
        {
            builder.Add(p => p.Resource, resource);
            builder.Add(p => p.ResourceByName, new ConcurrentDictionary<string, ResourceViewModel>([
                new KeyValuePair<string, ResourceViewModel>(resource.Name, resource),
                new KeyValuePair<string, ResourceViewModel>(related.Name, related)]));
        });

        // The previous experience has no resource overview route, so its View action must keep the query-based URL.
        await cut.InvokeAsync(() => cut.Instance.OnViewRelationshipAsync(new ResourceDetailRelationshipViewModel
        {
            Resource = related,
            ResourceName = related.Name,
            Types = ["Reference"]
        }));

        Assert.AreEqual(expectedUrl, "/" + navigation.ToBaseRelativePath(navigation.Uri));
    }

    [TestMethod]
    public void Render_StateDescription_ShowsAsResourceDetailEntry()
    {
        ResourceSetupHelpers.SetupResourceDetails(this);

        var resource = ModelTestHelpers.CreateResource(
            resourceName: "app1",
            state: KnownResourceState.Waiting);

        var cut = Render<ResourceDetails>(builder =>
        {
            builder.Add(p => p.Resource, resource);
            builder.Add(p => p.ResourceByName, new ConcurrentDictionary<string, ResourceViewModel>([new KeyValuePair<string, ResourceViewModel>(resource.Name, resource)]));
        });

        var resourcePropertyGrid = cut.FindAll(".property-grid")[0];
        Assert.Contains(ControlsStrings.ResourceDetailsStateDescriptionHeader, resourcePropertyGrid.TextContent);
        Assert.Contains(Columns.StateColumnResourceWaiting, resourcePropertyGrid.TextContent);
    }

    [TestMethod]
    public void Render_NotStartedStateDescription_ShowsDescription()
    {
        ResourceSetupHelpers.SetupResourceDetails(this);

        var resource = ModelTestHelpers.CreateResource(
            resourceName: "app1",
            state: KnownResourceState.NotStarted);

        var cut = Render<ResourceDetails>(builder =>
        {
            builder.Add(p => p.Resource, resource);
            builder.Add(p => p.ResourceByName, new ConcurrentDictionary<string, ResourceViewModel>([new KeyValuePair<string, ResourceViewModel>(resource.Name, resource)]));
        });

        var resourcePropertyGrid = cut.FindAll(".property-grid")[0];
        Assert.Contains(ControlsStrings.ResourceDetailsStateDescriptionHeader, resourcePropertyGrid.TextContent);
        Assert.Contains(Columns.StateColumnResourceNotStarted, resourcePropertyGrid.TextContent);
    }

    [TestMethod]
    public void Render_StateDescription_ShowsWaitingForDependenciesAsResourceDetailEntry()
    {
        ResourceSetupHelpers.SetupResourceDetails(this);

        var nginx = ModelTestHelpers.CreateResource(resourceName: "nginx-abcxyz", displayName: "nginx");
        var redis = ModelTestHelpers.CreateResource(resourceName: "redis");

        var resource = ModelTestHelpers.CreateResource(
            resourceName: "app1",
            state: KnownResourceState.Waiting,
            properties: new Dictionary<string, ResourcePropertyViewModel>
            {
                [KnownProperties.Resource.WaitingFor] = new(
                    KnownProperties.Resource.WaitingFor,
                    Value.ForList(Value.ForString("nginx-abcxyz"), Value.ForString("redis")),
                    isValueSensitive: false,
                    knownProperty: null,
                    sortOrder: 0,
                    displayName: null,
                    isHighlighted: false)
            });

        var cut = Render<ResourceDetails>(builder =>
        {
            builder.Add(p => p.Resource, resource);
            builder.Add(p => p.ResourceByName, new ConcurrentDictionary<string, ResourceViewModel>([
                new KeyValuePair<string, ResourceViewModel>(resource.Name, resource),
                new KeyValuePair<string, ResourceViewModel>(nginx.Name, nginx),
                new KeyValuePair<string, ResourceViewModel>(redis.Name, redis)
            ]));
        });

        var resourcePropertyGrid = cut.FindAll(".property-grid")[0];
        Assert.Contains(ControlsStrings.ResourceDetailsStateDescriptionHeader, resourcePropertyGrid.TextContent);
        Assert.Contains(string.Format(CultureInfo.InvariantCulture, Columns.StateColumnResourceWaitingFor, "nginx, redis"), resourcePropertyGrid.TextContent);

        Assert.IsEmpty(resourcePropertyGrid.QuerySelectorAll("fluent-anchor"));
    }

    [TestMethod]
    public void Render_NullState_ShowsUnknownStateInResourceDetails()
    {
        Services.AddSingleton<IDashboardClient>(new TestDashboardClient(isEnabled: true));
        ResourceSetupHelpers.SetupResourceDetails(this);

        var properties = new Dictionary<string, ResourcePropertyViewModel>
        {
            [KnownProperties.Resource.State] = new ResourcePropertyViewModel(
                KnownProperties.Resource.State,
                Value.ForNull(),
                isValueSensitive: false,
                knownProperty: new KnownProperty(KnownProperties.Resource.State, _ => Aspire.Dashboard.Resources.Resources.ResourcesDetailsStateProperty),
                sortOrder: 0,
                displayName: null,
                isHighlighted: false)
        };

        var resource = ModelTestHelpers.CreateResource(
            resourceName: "app1",
            properties: properties);

        var cut = Render<ResourceDetails>(builder =>
        {
            builder.Add(p => p.Resource, resource);
            builder.Add(p => p.ResourceByName, new ConcurrentDictionary<string, ResourceViewModel>([new KeyValuePair<string, ResourceViewModel>(resource.Name, resource)]));
        });

        var resourcePropertyGrid = cut.FindAll(".property-grid")[0];
        Assert.Contains(Aspire.Dashboard.Resources.Resources.ResourcesDetailsStateProperty, resourcePropertyGrid.TextContent);
        Assert.Contains(Columns.UnknownStateLabel, resourcePropertyGrid.TextContent);
    }

    [TestMethod]
    public async Task Render_HighlightedUnknownProperty_ShowsInDefaultResourceDetailsAndPreservesSensitivity()
    {
        ResourceSetupHelpers.SetupResourceDetails(this);

        var properties = new Dictionary<string, ResourcePropertyViewModel>
        {
            ["provider.diagnostic.message"] = new(
                "provider.diagnostic.message",
                Value.ForString("The provider reported a recoverable deployment error."),
                isValueSensitive: false,
                knownProperty: null,
                sortOrder: int.MaxValue,
                displayName: "Provider diagnostic",
                isHighlighted: true),
            ["provider.diagnostic.secret"] = new(
                "provider.diagnostic.secret",
                Value.ForString("Sensitive provider diagnostic detail."),
                isValueSensitive: true,
                knownProperty: null,
                sortOrder: int.MaxValue,
                displayName: "Provider secret",
                isHighlighted: true),
            ["provider.diagnostic.hidden"] = new(
                "provider.diagnostic.hidden",
                Value.ForString("This should require show all."),
                isValueSensitive: false,
                knownProperty: null,
                sortOrder: int.MaxValue,
                displayName: null,
                isHighlighted: false)
        };

        var resource = ModelTestHelpers.CreateResource(
            resourceName: "redis",
            stateStyle: "error",
            properties: properties);

        var cut = Render<ResourceDetails>(builder =>
        {
            builder.Add(p => p.Resource, resource);
            builder.Add(p => p.ResourceByName, new ConcurrentDictionary<string, ResourceViewModel>([new KeyValuePair<string, ResourceViewModel>(resource.Name, resource)]));
        });

        var resourcePropertyGrid = cut.FindAll(".property-grid")[0];
        Assert.Contains("Provider diagnostic", resourcePropertyGrid.TextContent);
        Assert.Contains("The provider reported a recoverable deployment error.", resourcePropertyGrid.TextContent);
        Assert.Contains("Provider secret", resourcePropertyGrid.TextContent);
        Assert.DoesNotContain("Sensitive provider diagnostic detail.", resourcePropertyGrid.TextContent);
        Assert.DoesNotContain("This should require show all.", resourcePropertyGrid.TextContent);

        var maskValueButton = cut.Find(".property-grid .grid-value-mask-button");
        await maskValueButton.ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() =>
        {
            var updatedResourcePropertyGrid = cut.FindAll(".property-grid")[0];
            Assert.Contains("Sensitive provider diagnostic detail.", updatedResourcePropertyGrid.TextContent);
        });
    }

    [TestMethod]
    public void Render_ProducerSuppliedSortOrder_OrdersUnknownHighlightedProperties()
    {
        ResourceSetupHelpers.SetupResourceDetails(this);

        var properties = new Dictionary<string, ResourcePropertyViewModel>
        {
            [KnownProperties.Container.Command] = new(
                KnownProperties.Container.Command,
                Value.ForString("redis-server"),
                isValueSensitive: false,
                knownProperty: null,
                displayName: "Container command",
                isHighlighted: true,
                sortOrder: ProducerDefinedDisplaySortOrder(2)),
            [KnownProperties.Container.Image] = new(
                KnownProperties.Container.Image,
                Value.ForString("redis:latest"),
                isValueSensitive: false,
                knownProperty: null,
                displayName: "Container image",
                isHighlighted: true,
                sortOrder: ProducerDefinedDisplaySortOrder(0)),
            [KnownProperties.Container.Id] = new(
                KnownProperties.Container.Id,
                Value.ForString("1234567890abcdef"),
                isValueSensitive: false,
                knownProperty: null,
                displayName: "Container ID",
                isHighlighted: true,
                sortOrder: ProducerDefinedDisplaySortOrder(1)),
            ["provider.diagnostic"] = new(
                "provider.diagnostic",
                Value.ForString("diagnostic"),
                isValueSensitive: false,
                knownProperty: null,
                sortOrder: int.MaxValue,
                displayName: "AAA provider diagnostic",
                isHighlighted: true)
        };

        var resource = ModelTestHelpers.CreateResource(
            resourceName: "redis",
            properties: properties);

        var cut = Render<ResourceDetails>(builder =>
        {
            builder.Add(p => p.Resource, resource);
            builder.Add(p => p.ResourceByName, new ConcurrentDictionary<string, ResourceViewModel>([new KeyValuePair<string, ResourceViewModel>(resource.Name, resource)]));
        });

        AssertEx.Collection(cut.Instance.FilteredResourceProperties.Select(p => p.DisplayName),
            name => Assert.AreEqual("Container image", name),
            name => Assert.AreEqual("Container ID", name),
            name => Assert.AreEqual("Container command", name),
            name => Assert.AreEqual("AAA provider diagnostic", name));
    }

    [TestMethod]
    public void Render_AppHostTraits_ShowInDefaultResourceDetailsWithReadableNamesAndValues()
    {
        ResourceSetupHelpers.SetupResourceDetails(this);

        static ResourcePropertyViewModel Trait(string name, params string[] values) => new(
            KnownProperties.Resource.TraitPrefix + name,
            Value.ForList(values.Select(Value.ForString).ToArray()),
            isValueSensitive: false,
            knownProperty: null,
            sortOrder: int.MaxValue,
            displayName: name,
            isHighlighted: false);

        var properties = new[]
        {
            Trait("Owner", "Finance", "Platform"),
            Trait(KnownResourceTraits.Tag, "Backend", "API"),
            new ResourcePropertyViewModel("provider.diagnostic", Value.ForString("hidden"), false, null, int.MaxValue, null, false)
        }.ToDictionary(p => p.Name);

        var resource = ModelTestHelpers.CreateResource(resourceName: "api", properties: properties);

        var cut = Render<ResourceDetails>(builder =>
        {
            builder.Add(p => p.Resource, resource);
            builder.Add(p => p.ResourceByName, new ConcurrentDictionary<string, ResourceViewModel>([new KeyValuePair<string, ResourceViewModel>(resource.Name, resource)]));
        });

        AssertEx.Collection(cut.Instance.FilteredResourceProperties.Select(p => (p.DisplayName, ((IPropertyGridItem)p).Value)),
            p => Assert.AreEqual(("Dashboard tags", "Backend, API"), p),
            p => Assert.AreEqual(("Owner", "Finance, Platform"), p));
    }

    private static int ProducerDefinedDisplaySortOrder(int producerSortOrder)
    {
        return KnownResourcePropertySortOrder.ConnectionString + 1 + producerSortOrder;
    }

    [TestMethod]
    public void FilteredEnvironmentVariables_SortedByName()
    {
        // Arrange
        ResourceSetupHelpers.SetupResourceDetails(this);

        var resource = ModelTestHelpers.CreateResource(
            "app1",
            environment: new List<EnvironmentVariableViewModel>
            {
                new EnvironmentVariableViewModel("ZEBRA", "value1", fromSpec: true),
                new EnvironmentVariableViewModel("alpha", "value2", fromSpec: true),
                new EnvironmentVariableViewModel("Beta", "value3", fromSpec: true),
                new EnvironmentVariableViewModel("GAMMA", "value4", fromSpec: true),
                new EnvironmentVariableViewModel("delta", "value5", fromSpec: true)
            }.ToImmutableArray());

        // Act
        var cut = Render<ResourceDetails>(builder =>
        {
            builder.Add(p => p.ShowSpecOnlyToggle, true);
            builder.Add(p => p.Resource, resource);
            builder.Add(p => p.ResourceByName, new ConcurrentDictionary<string, ResourceViewModel>([new KeyValuePair<string, ResourceViewModel>(resource.Name, resource)]));
        });

        // Assert - verify environment variables are sorted alphabetically (case-insensitive)
        var envVars = cut.Instance.FilteredEnvironmentVariables.ToList();
        Assert.AreEqual(5, envVars.Count);
        AssertEx.Collection(envVars,
            e => Assert.AreEqual("alpha", e.Name),
            e => Assert.AreEqual("Beta", e.Name),
            e => Assert.AreEqual("delta", e.Name),
            e => Assert.AreEqual("GAMMA", e.Name),
            e => Assert.AreEqual("ZEBRA", e.Name));
    }

    [TestMethod]
    public void FilteredVolumes_SortedBySource()
    {
        // Arrange
        ResourceSetupHelpers.SetupResourceDetails(this);

        var resource = ModelTestHelpers.CreateResource(
            "app1",
            volumes: new List<VolumeViewModel>
            {
                new VolumeViewModel(0, "zebra-volume", "/target1", "bind", false),
                new VolumeViewModel(1, "Alpha-Volume", "/target2", "volume", false),
                new VolumeViewModel(2, "beta-volume", "/target3", "bind", true),
                new VolumeViewModel(3, "GAMMA-Volume", "/target4", "volume", false),
                new VolumeViewModel(4, "delta-volume", "/target5", "bind", false)
            }.ToImmutableArray());

        // Act
        var cut = Render<ResourceDetails>(builder =>
        {
            builder.Add(p => p.ShowSpecOnlyToggle, true);
            builder.Add(p => p.Resource, resource);
            builder.Add(p => p.ResourceByName, new ConcurrentDictionary<string, ResourceViewModel>([new KeyValuePair<string, ResourceViewModel>(resource.Name, resource)]));
        });

        // Assert - verify volumes are sorted alphabetically by source (case-insensitive)
        var volumes = cut.Instance.FilteredVolumes.ToList();
        Assert.AreEqual(5, volumes.Count);
        AssertEx.Collection(volumes,
            v => Assert.AreEqual("Alpha-Volume", v.Source),
            v => Assert.AreEqual("beta-volume", v.Source),
            v => Assert.AreEqual("delta-volume", v.Source),
            v => Assert.AreEqual("GAMMA-Volume", v.Source),
            v => Assert.AreEqual("zebra-volume", v.Source));
    }

    [TestMethod]
    public void FilteredHealthReports_SortedByName()
    {
        // Arrange
        ResourceSetupHelpers.SetupResourceDetails(this);

        var resource = ModelTestHelpers.CreateResource(
            "app1",
            healthReports: new List<HealthReportViewModel>
            {
                new HealthReportViewModel("zebra-check", HealthStatus.Healthy, "OK", null),
                new HealthReportViewModel("Alpha-Check", HealthStatus.Healthy, "OK", null),
                new HealthReportViewModel("beta-check", HealthStatus.Degraded, "Warning", null),
                new HealthReportViewModel("GAMMA-Check", HealthStatus.Healthy, "OK", null),
                new HealthReportViewModel("delta-check", HealthStatus.Unhealthy, "Failed", null)
            }.ToImmutableArray());

        // Act
        var cut = Render<ResourceDetails>(builder =>
        {
            builder.Add(p => p.ShowSpecOnlyToggle, true);
            builder.Add(p => p.Resource, resource);
            builder.Add(p => p.ResourceByName, new ConcurrentDictionary<string, ResourceViewModel>([new KeyValuePair<string, ResourceViewModel>(resource.Name, resource)]));
        });

        // Assert - verify health reports are sorted alphabetically by name (case-insensitive)
        var healthReports = cut.Instance.FilteredHealthReports.ToList();
        Assert.AreEqual(5, healthReports.Count);
        AssertEx.Collection(healthReports,
            h => Assert.AreEqual("Alpha-Check", h.Name),
            h => Assert.AreEqual("beta-check", h.Name),
            h => Assert.AreEqual("delta-check", h.Name),
            h => Assert.AreEqual("GAMMA-Check", h.Name),
            h => Assert.AreEqual("zebra-check", h.Name));
    }

    [TestMethod]
    public async Task UnsetParameterResource_RendersValueNotSetButton_AndInvokesSetCommand()
    {
        ResourceSetupHelpers.SetupResourceDetails(this);

        var setCommand = new CommandViewModel(
            CommandViewModel.SetParameterCommand,
            CommandViewModelState.Enabled,
            displayName: "Set value",
            displayDescription: "Set the parameter value",
            confirmationMessage: string.Empty,
            argumentInputs: [],
            isHighlighted: false,
            iconName: string.Empty,
            iconVariant: IconVariant.Regular);

        var properties = new Dictionary<string, ResourcePropertyViewModel>
        {
            [KnownProperties.Parameter.Value] = CreateParameterValueProperty("Parameter 'p' not found in configuration.")
        };

        var resource = CreateParameterResource(
            resourceName: "myparameter",
            state: nameof(KnownResourceState.ValueMissing),
            stateStyle: "warning",
            properties: properties,
            commands: ImmutableArray.Create(setCommand));

        CommandViewModel? capturedCommand = null;
        var cut = Render<ResourceDetails>(builder =>
        {
            builder.Add(p => p.Resource, resource);
            builder.Add(p => p.ResourceByName, new ConcurrentDictionary<string, ResourceViewModel>([new KeyValuePair<string, ResourceViewModel>(resource.Name, resource)]));
            builder.Add(p => p.CommandSelected, EventCallback.Factory.Create<CommandViewModel>(this, c => capturedCommand = c));
            builder.Add(p => p.IsCommandExecuting, (_, _) => false);
        });

        var button = cut.Find("button.value-not-set-link");
        Assert.AreEqual("Value not set", button.TextContent.Trim());

        await button.ClickAsync(new MouseEventArgs());

        Assert.IsNotNull(capturedCommand);
        Assert.AreEqual(CommandViewModel.SetParameterCommand, capturedCommand!.Name);
    }

    [TestMethod]
    public async Task UnsetParameterResource_WhenSetCommandIsExecuting_DisablesValueNotSetButton()
    {
        ResourceSetupHelpers.SetupResourceDetails(this);

        var setCommand = new CommandViewModel(
            CommandViewModel.SetParameterCommand,
            CommandViewModelState.Enabled,
            displayName: "Set value",
            displayDescription: "Set the parameter value",
            confirmationMessage: string.Empty,
            argumentInputs: [],
            isHighlighted: false,
            iconName: string.Empty,
            iconVariant: IconVariant.Regular);

        var properties = new Dictionary<string, ResourcePropertyViewModel>
        {
            [KnownProperties.Parameter.Value] = CreateParameterValueProperty("Parameter 'p' not found in configuration.")
        };

        var resource = CreateParameterResource(
            resourceName: "myparameter",
            state: nameof(KnownResourceState.ValueMissing),
            stateStyle: "warning",
            properties: properties,
            commands: ImmutableArray.Create(setCommand));

        CommandViewModel? capturedCommand = null;
        var cut = Render<ResourceDetails>(builder =>
        {
            builder.Add(p => p.Resource, resource);
            builder.Add(p => p.ResourceByName, new ConcurrentDictionary<string, ResourceViewModel>([new KeyValuePair<string, ResourceViewModel>(resource.Name, resource)]));
            builder.Add(p => p.CommandSelected, EventCallback.Factory.Create<CommandViewModel>(this, c => capturedCommand = c));
            builder.Add(p => p.IsCommandExecuting, (currentResource, command) =>
                currentResource.Name == resource.Name && command.Name == CommandViewModel.SetParameterCommand);
        });

        var button = cut.Find("button.value-not-set-link");
        Assert.IsTrue(button.HasAttribute("disabled"));

        await button.ClickAsync(new MouseEventArgs());

        Assert.IsNull(capturedCommand);
    }

    [TestMethod]
    public void UnsetSecretParameterResource_RendersValueNotSetButton()
    {
        ResourceSetupHelpers.SetupResourceDetails(this);

        var setCommand = new CommandViewModel(
            CommandViewModel.SetParameterCommand,
            CommandViewModelState.Enabled,
            displayName: "Set value",
            displayDescription: "Set the parameter value",
            confirmationMessage: string.Empty,
            argumentInputs: [],
            isHighlighted: false,
            iconName: string.Empty,
            iconVariant: IconVariant.Regular);

        var properties = new Dictionary<string, ResourcePropertyViewModel>
        {
            [KnownProperties.Parameter.Value] = CreateParameterValueProperty("Parameter 'p' not found in configuration.", isValueSensitive: true)
        };

        var resource = CreateParameterResource(
            resourceName: "mysecretparameter",
            state: nameof(KnownResourceState.ValueMissing),
            stateStyle: "warning",
            properties: properties,
            commands: ImmutableArray.Create(setCommand));

        var cut = Render<ResourceDetails>(builder =>
        {
            builder.Add(p => p.Resource, resource);
            builder.Add(p => p.ResourceByName, new ConcurrentDictionary<string, ResourceViewModel>([new KeyValuePair<string, ResourceViewModel>(resource.Name, resource)]));
            builder.Add(p => p.CommandSelected, EventCallback.Factory.Create<CommandViewModel>(this, _ => Task.CompletedTask));
            builder.Add(p => p.IsCommandExecuting, (_, _) => false);
        });

        Assert.IsNotNull(cut.Find("button.value-not-set-link"));
        Assert.IsEmpty(cut.FindAll(".grid-value-mask-button"));
    }

    [TestMethod]
    public void ErrorParameterResource_DisplaysErrorMessage_InsteadOfValueNotSetButton()
    {
        ResourceSetupHelpers.SetupResourceDetails(this);

        const string errorMessage = "Failed to initialize parameter from external provider.";
        var properties = new Dictionary<string, ResourcePropertyViewModel>
        {
            [KnownProperties.Parameter.Value] = CreateParameterValueProperty(errorMessage)
        };

        var resource = ModelTestHelpers.CreateResource(
            resourceName: "myparameter",
            resourceType: KnownResourceTypes.Parameter,
            stateStyle: "error",
            properties: properties);

        var cut = Render<ResourceDetails>(builder =>
        {
            builder.Add(p => p.Resource, resource);
            builder.Add(p => p.ResourceByName, new ConcurrentDictionary<string, ResourceViewModel>([new KeyValuePair<string, ResourceViewModel>(resource.Name, resource)]));
            builder.Add(p => p.IsCommandExecuting, (_, _) => false);
        });

        Assert.IsEmpty(cut.FindAll("button.value-not-set-link"));
        Assert.Contains(errorMessage, cut.FindAll(".grid-value").Select(e => e.TextContent.Trim()));
    }

    [TestMethod]
    public void RunningParameterResource_DoesNotRenderValueNotSetButton()
    {
        ResourceSetupHelpers.SetupResourceDetails(this);

        var properties = new Dictionary<string, ResourcePropertyViewModel>
        {
            [KnownProperties.Parameter.Value] = CreateParameterValueProperty("resolved-value")
        };

        var resource = ModelTestHelpers.CreateResource(
            resourceName: "myparameter",
            resourceType: KnownResourceTypes.Parameter,
            state: KnownResourceState.Running,
            properties: properties);

        var cut = Render<ResourceDetails>(builder =>
        {
            builder.Add(p => p.Resource, resource);
            builder.Add(p => p.ResourceByName, new ConcurrentDictionary<string, ResourceViewModel>([new KeyValuePair<string, ResourceViewModel>(resource.Name, resource)]));
            builder.Add(p => p.IsCommandExecuting, (_, _) => false);
        });

        Assert.IsEmpty(cut.FindAll("button.value-not-set-link"));
    }

    private static ResourceViewModel CreateParameterResource(
        string resourceName,
        string? state,
        string? stateStyle,
        Dictionary<string, ResourcePropertyViewModel> properties,
        ImmutableArray<CommandViewModel>? commands = null)
    {
        return new ResourceViewModel
        {
            Name = resourceName,
            ResourceType = KnownResourceTypes.Parameter,
            DisplayName = resourceName,
            Uid = resourceName,
            ReplicaIndex = 0,
            State = state,
            KnownState = state is not null && System.Enum.TryParse<KnownResourceState>(state, out var knownState) ? knownState : null,
            StateStyle = stateStyle,
            CreationTimeStamp = DateTime.UtcNow,
            StartTimeStamp = DateTime.UtcNow,
            StopTimeStamp = DateTime.UtcNow,
            Environment = [],
            Urls = [],
            Volumes = [],
            Relationships = [],
            Properties = properties.ToImmutableDictionary(),
            Commands = commands ?? [],
            HealthReports = [],
        };
    }

    private static ResourcePropertyViewModel CreateParameterValueProperty(string value, bool isValueSensitive = false)
    {
        return new(
            KnownProperties.Parameter.Value,
            Value.ForString(value),
            isValueSensitive,
            knownProperty: null,
            displayName: "Value",
            isHighlighted: true,
            sortOrder: ProducerDefinedDisplaySortOrder(0));
    }

}
