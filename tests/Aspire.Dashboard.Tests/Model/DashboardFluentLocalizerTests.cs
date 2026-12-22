// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections;
using System.Globalization;
using System.Resources;
using System.Text;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.FluentUI.AspNetCore.Components;
using Microsoft.FluentUI.AspNetCore.Components.Localization;
using Xunit;

namespace Aspire.Dashboard.Tests.Model;

public class DashboardFluentLocalizerTests
{
    // Fluent UI's own test string. No component renders it.
    private const string FluentTestKey = "Fake_Hello";

    [Fact]
    public void FluentComponentsResources_MatchFluentLibraryKeys()
    {
        // A Fluent UI upgrade can add, remove, or change text. When it does, update FluentComponents.resx
        // so every built-in label goes to translators. Without an entry, the label renders in English.
        var fluentStrings = GetNeutralStrings(LanguageResource.ResourceManager);
        fluentStrings.Remove(FluentTestKey);
        var dashboardStrings = GetNeutralStrings(FluentComponents.ResourceManager);

        Assert.Equal(fluentStrings.Keys.Order(StringComparer.Ordinal), dashboardStrings.Keys.Order(StringComparer.Ordinal));
        foreach (var (key, fluentValue) in fluentStrings)
        {
            Assert.True(
                GetRenderedArguments(fluentValue).SequenceEqual(GetRenderedArguments(dashboardStrings[key])),
                $"{key} must use the same placeholders as Fluent UI's \"{fluentValue}\", but is \"{dashboardStrings[key]}\".");
        }
    }

    [Fact]
    public void Indexer_UsesDashboardResources()
    {
        var localizer = new DashboardFluentLocalizer(new TestStringLocalizer<FluentComponents>());

        Assert.Equal("Localized:MessageBox_ButtonYes:", localizer[LanguageResource.MessageBox_ButtonYes]);
        Assert.Equal("Localized:Paginator_Status:2+7", localizer[LanguageResource.Paginator_Status, 2, 7]);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void AddDashboardFluentUIComponents_RegistersDashboardLocalizer(int registrationCount)
    {
        var services = new ServiceCollection().AddLogging();
        for (var i = 0; i < registrationCount; i++)
        {
            services.AddDashboardFluentUIComponents();
        }
        using var serviceProvider = services.BuildServiceProvider();
        using var scope = serviceProvider.CreateScope();

        var localizer = scope.ServiceProvider.GetRequiredService<IFluentLocalizer>();

        Assert.IsType<DashboardFluentLocalizer>(Assert.Single(scope.ServiceProvider.GetServices<IFluentLocalizer>()));
        Assert.IsType<DashboardFluentLocalizer>(localizer);
        Assert.Equal(string.Format(CultureInfo.CurrentCulture, FluentComponents.Paginator_Status, 2, 7), localizer[LanguageResource.Paginator_Status, 2, 7]);
    }

    private static Dictionary<string, string> GetNeutralStrings(ResourceManager resourceManager)
    {
        var resourceSet = resourceManager.GetResourceSet(CultureInfo.InvariantCulture, createIfNotExists: true, tryParents: false)
            ?? throw new InvalidOperationException("Neutral resources not found.");

        return resourceSet.Cast<DictionaryEntry>().ToDictionary(e => (string)e.Key, e => (string)e.Value!, StringComparer.Ordinal);
    }

    private static IEnumerable<object> GetRenderedArguments(string value)
    {
        var format = CompositeFormat.Parse(value);
        var arguments = Enumerable.Range(0, format.MinimumArgumentCount).Select(i => (object)$"\u0001{i}\u0002").ToArray();
        var rendered = string.Format(CultureInfo.InvariantCulture, format, arguments);
        return arguments.Where(argument => rendered.Contains((string)argument, StringComparison.Ordinal));
    }
}
