// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Components.Controls;
using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Utils;
using Aspire.Tests.Shared.Telemetry;
using Bunit;
using Google.Protobuf.Collections;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.FluentUI.AspNetCore.Components;
using OpenTelemetry.Proto.Common.V1;

namespace Aspire.Dashboard.Components.Tests.Controls;

[TestClass]
[UseCulture("en-US")]
public class StructuredLogDetailsTests : DashboardTestContext
{
    [TestMethod]
    [DataRow("commandText", "mssql", "Microsoft.EntityFrameworkCore.Database.Command", DashboardUIHelpers.SqlFormat, DashboardUIHelpers.SqlFormat)]
    [DataRow("db.query.text", "postgresql", "Npgsql.Command", DashboardUIHelpers.SqlFormat, DashboardUIHelpers.SqlFormat)]
    [DataRow("db.statement", "mysql", "MySqlConnector.MySqlCommand", DashboardUIHelpers.SqlFormat, DashboardUIHelpers.SqlFormat)]
    [DataRow("commandText", "mssql", "NHibernate.SQL", DashboardUIHelpers.SqlFormat, DashboardUIHelpers.SqlFormat)]
    [DataRow("db.statement", "sqlite", "Microsoft.EntityFrameworkCore.Database.Command", DashboardUIHelpers.SqlFormat, DashboardUIHelpers.SqlFormat)]
    [DataRow("db.query.text", "redis", "Microsoft.EntityFrameworkCore.Database.Command", null, DashboardUIHelpers.SqlFormat)]
    [DataRow("commandText", "mssql", "MyApp.Controllers.CommandsController", DashboardUIHelpers.SqlFormat, null)]
    [DataRow("sql", "postgresql", "MyApp.Services.QueryService", DashboardUIHelpers.SqlFormat, null)]
    [DataRow("commandText", "mssql", "Microsoft.EntityFrameworkCore.Query", DashboardUIHelpers.SqlFormat, null)]
    [DataRow("db.query.text", "postgresql", "MyApp.Services.QueryService", DashboardUIHelpers.SqlFormat, null)]
    [DataRow("db.statement", "mongodb", "MyApp.Services.QueryService", null, null)]
    [DataRow("db.query.text", null, "MyApp.Services.QueryService", null, null)]
    [DataRow("sql", null, "MyApp.Services.QueryService", null, null)]
    [DataRow("commandText", null, "Npgsql.Command", DashboardUIHelpers.SqlFormat, DashboardUIHelpers.SqlFormat)]
    public void Render_QueryField_SetsVisualizerFormatOnlyOnValue(string name, string? system, string source, string? expectedFormat, string? expectedMessageFormat)
    {
        StructuredLogsSetupHelpers.SetupStructuredLogsDetails(this);
        var attributes = new List<KeyValuePair<string, string>> { KeyValuePair.Create(name, "SELECT 1") };
        if (system is not null)
        {
            attributes.Add(KeyValuePair.Create("db.system.name", system));
        }

        var context = new OtlpContext { Logger = NullLogger.Instance, Options = new() };
        var resource = new OtlpResource("app", "instance", uninstrumentedPeer: false, context);
        var model = new StructureLogsDetailsViewModel
        {
            LogEntry = TelemetryTestHelpers.CreateOtlpLogEntry(
                record: TelemetryTestHelpers.CreateLogRecord(message: "Executed DbCommand\nSELECT 1", attributes: attributes),
                resourceView: resource.GetView([]),
                scope: TelemetryTestHelpers.CreateOtlpScope(context, name: source),
                context: context)
        };

        var cut = Render<StructuredLogDetails>(parameters => parameters.Add(p => p.ViewModel, model));

        Assert.AreEqual(expectedFormat, cut.Instance.FilteredItems.Single(p => p.Name == name).TextVisualizerFormat);
        Assert.AreEqual(expectedMessageFormat, cut.Instance.FilteredItems.Single(p => p.Name == "Message").TextVisualizerFormat);
        var values = cut.FindComponents<GridValue>();
        var queryValue = Assert.ContainsSingle(v => v.Instance.ValueDescription == name, values);
        Assert.AreEqual(expectedFormat, queryValue.Instance.TextVisualizerFormat);
        var queryName = Assert.ContainsSingle(v => v.Instance.Value == name, values);
        Assert.IsNull(queryName.Instance.TextVisualizerFormat);
        var messageValue = Assert.ContainsSingle(v => v.Instance.ValueDescription == "Message", values);
        Assert.AreEqual(expectedMessageFormat, messageValue.Instance.TextVisualizerFormat);
        Assert.AreEqual("Executed DbCommand\nSELECT 1", messageValue.Instance.Value);
        var messageName = Assert.ContainsSingle(v => v.Instance.Value == "Message", values);
        Assert.IsNull(messageName.Instance.TextVisualizerFormat);
    }

    [TestMethod]
    public void Render_ManyDuplicateAttributes_NoDuplicateKeys()
    {
        // Arrange
        StructuredLogsSetupHelpers.SetupStructuredLogsDetails(this);

        var context = new OtlpContext { Logger = NullLogger.Instance, Options = new() };
        var app = new OtlpResource("app1", "instance1", uninstrumentedPeer: false, context);
        var view = new OtlpResourceView(app, new RepeatedField<KeyValue>
        {
            new KeyValue { Key = "Message", Value = new AnyValue { StringValue = "value1" } },
            new KeyValue { Key = "Message", Value = new AnyValue { StringValue = "value2" } },
            new KeyValue { Key = OtlpResource.SERVICE_NAME, Value = new AnyValue { StringValue = "value1" } }
        });
        var model = new StructureLogsDetailsViewModel
        {
            LogEntry = TelemetryTestHelpers.CreateOtlpLogEntry(
                record: TelemetryTestHelpers.CreateLogRecord(attributes:
                [
                    KeyValuePair.Create("Message", "value1"),
                    KeyValuePair.Create("Message", "value2"),
                    KeyValuePair.Create("event.name", "value1"),
                    KeyValuePair.Create("event.name", "value2")
                ]),
                resourceView: view,
                scope: TelemetryTestHelpers.CreateOtlpScope(
                    context,
                    attributes:
                    [
                        KeyValuePair.Create("Message", "value1"),
                        KeyValuePair.Create("Message", "value2")
                    ]),
                context: context)
        };

        // Act
        var cut = Render<StructuredLogDetails>(builder =>
        {
            builder.Add(p => p.ViewModel, model);
        });

        // Assert
        AssertUniqueKeys(cut.Instance.FilteredContextItems);
        AssertUniqueKeys(cut.Instance.FilteredExceptionItems);
        AssertUniqueKeys(cut.Instance.FilteredResourceItems);
        AssertUniqueKeys(cut.Instance.FilteredItems);

        Assert.IsTrue(cut.FindComponent<FluentAccordion>().Instance.Block);
        AssertEx.All(cut.FindComponents<FluentAccordionItem>(), item => Assert.IsFalse(string.IsNullOrEmpty(item.Instance.Header)));
        Assert.IsEmpty(cut.FindComponents<FluentDivider>());
        var actionsButton = cut.Find(".structured-log-details-actions");
        Assert.Contains("toolbar-button", actionsButton.ClassList);
        Assert.Contains("details-toolbar-button", actionsButton.ClassList);
        Assert.IsFalse(actionsButton.HasAttribute("appearance"));

        static void AssertUniqueKeys(IEnumerable<TelemetryPropertyViewModel> properties)
        {
            var duplicate = properties.GroupBy(p => p.Key).Where(g => g.Count() >= 2).FirstOrDefault();
            if (duplicate != null)
            {
                Assert.Fail($"Duplicate properties with key '{duplicate.Key}'.");
            }
        }
    }
}
