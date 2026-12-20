// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Components.Controls;
using Aspire.Dashboard.Components.Tests.Shared;
using Bunit;
using Microsoft.Extensions.DependencyInjection;

namespace Aspire.Dashboard.Components.Tests.Controls;

[TestClass]
[UseCulture("en-US")]
public class ResourceRelationshipGraphTests : DashboardTestContext
{
    [TestMethod]
    [DataRow(true, false, "catalogservice-v", "catalogservice-v")]
    [DataRow(true, false, "catalogservice-wxarteky", "catalogservice-…")]
    [DataRow(true, true, "catalogservice-v", "catalogservice-v")]
    [DataRow(true, true, "catalogservice-wxarteky", "catalogs…xarteky")]
    [DataRow(false, false, "catalogservice-wxarteky", "catalogservice-wxarteky")]
    [DataRow(false, false, "catalogservice-production-wxarteky", "catalogservice-producti…")]
    [DataRow(false, true, "catalogservice-wxarteky", "catalogservice-wxarteky")]
    [DataRow(false, true, "catalogservice-production-wxarteky", "catalogservi…on-wxarteky")]
    public void Render_LabelsUseAvailableWidthAndOnlyKeepReplicaSuffix(bool hasOutgoing, bool isReplica, string resourceName, string expectedLabel)
    {
        Services.AddLocalization();
        IReadOnlyList<RelationshipGraphNode> outgoing = hasOutgoing
            ? [new("catalogdb", "Reference", "/resources/catalogdb", IsReplica: false)]
            : [];
        var cut = Render<ResourceRelationshipGraph>(p => p
            .Add(p => p.Resource, new(resourceName, "Project", Url: null, IsReplica: isReplica))
            .Add(p => p.Incoming, [new("frontend", "Reference", "/resources/frontend", IsReplica: false)])
            .Add(p => p.Outgoing, outgoing));

        var center = cut.Find(".relationship-graph-node.center");
        Assert.AreEqual(expectedLabel, center.QuerySelector("text")!.TextContent);
        Assert.AreEqual($"{resourceName} (Project)", center.GetAttribute("aria-label"));
        Assert.AreEqual($"{resourceName} (Project)", center.GetAttribute("data-tooltip"));
    }
}
