// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Resources;
using Aspire.Tests.Shared.Telemetry;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Aspire.Dashboard.Tests.Model;

public sealed class DefaultInstrumentUnitResolverTests
{
    [Theory]
    [InlineData("By/s", "instrument_name", true, true, "Bytes per second")]
    [InlineData("By/s", "instrument_name", false, true, "bytes per second")]
    [InlineData("{match_attempts}", "aspnetcore.routing.match_attempts", true, true, "Match attempts")]
    [InlineData("{match_attempts}", "aspnetcore.routing.match_attempts", false, true, "match attempts")]
    [InlineData("{Match_Attempt}", "aspnetcore.routing.match_attempts", false, false, "match attempt")]
    [InlineData("connection", "instrument_name", true, true, "connection")]
    [InlineData("{connection}", "instrument_name", true, true, "Connections")]
    [InlineData("mV", "instrument_name", false, false, "mV")]
    [InlineData("MV", "instrument_name", false, false, "MV")]
    [InlineData("mV", "instrument_name", true, true, "mV")]
    [InlineData("MV", "instrument_name", true, true, "MV")]
    [InlineData("mV{peak}", "instrument_name", true, true, "mV")]
    [InlineData("mV/s", "instrument_name", true, true, "mV per second")]
    [InlineData("By/MV", "instrument_name", true, true, "Bytes per MV")]
    [InlineData("1/s", "instrument_name", false, true, "per second")]
    [InlineData("1/s", "instrument_name", true, false, "Per second")]
    [InlineData("1/s{total}", "instrument_name", false, false, "per second")]
    [InlineData("/s", "instrument_name", false, false, "per second")]
    [InlineData("1/MV", "instrument_name", false, false, "per MV")]
    [InlineData("1", "instrument_name", true, true, "")]
    [InlineData("s", "instrument_name", false, false, "second")]
    [InlineData("s", "instrument_name", false, true, "seconds")]
    [InlineData("TiBy", "instrument_name", true, true, "Tebibytes")]
    [InlineData("Cel", "instrument_name", true, false, "Degree Celsius")]
    [InlineData("J/m", "instrument_name", true, true, "Joules per m")]
    [InlineData("J/min", "instrument_name", true, true, "Joules per minute")]
    [InlineData("/min", "instrument_name", false, false, "per minute")]
    [InlineData("By/w", "instrument_name", false, true, "bytes per week")]
    [InlineData("By/wk", "instrument_name", false, true, "bytes per week")]
    [InlineData("By/y", "instrument_name", false, true, "bytes per year")]
    [InlineData("By/a", "instrument_name", false, true, "bytes per year")]
    [InlineData("", "instrument_name", true, true, "Localized:PlotlyChartValue")]
    [InlineData("", "instrument_name.count", true, true, "Localized:PlotlyChartCount")]
    [InlineData("", "instrument_name.length", true, true, "Localized:PlotlyChartLength")]
    public void ResolveDisplayedUnit(string unit, string name, bool capitalize, bool pluralize, string expected)
    {
        var previousCulture = CultureInfo.CurrentCulture;
        var previousUICulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
            var resolver = new DefaultInstrumentUnitResolver(new TestStringLocalizer<ControlsStrings>(), CreateMetricUnitsLocalizer());

            Assert.Equal(expected, resolver.ResolveDisplayedUnit(CreateInstrument(unit, name), capitalize, pluralize));
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
            CultureInfo.CurrentUICulture = previousUICulture;
        }
    }

    [Fact]
    public void ResolveDisplayedUnit_KeepsAppCountLabelCasingInvariant()
    {
        var previousCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("tr-TR");
            var resolver = new DefaultInstrumentUnitResolver(new TestStringLocalizer<ControlsStrings>(), new TestStringLocalizer<MetricUnits>());

            Assert.Equal("Items", resolver.ResolveDisplayedUnit(CreateInstrument("{item}", "instrument_name"), capitalize: true, pluralize: true));
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
        }
    }

    [Theory]
    [InlineData("s", false, "sekunda")]
    [InlineData("s", true, "sekundy")]
    [InlineData("By/s", true, "bajty na sekundę")]
    [InlineData("mV/s", true, "mV na sekundę")]
    [InlineData("1/s", true, "na sekundę")]
    public void ResolveDisplayedUnit_UsesLocalizedUnitWords(string unit, bool pluralize, string expected)
    {
        var unitsLoc = new TestStringLocalizer<MetricUnits>();
        unitsLoc.Overrides[nameof(MetricUnits.UnitSecondsOne)] = "sekunda";
        unitsLoc.Overrides[nameof(MetricUnits.UnitSecondsOther)] = "sekundy";
        unitsLoc.Overrides[nameof(MetricUnits.UnitBytesOther)] = "bajty";
        unitsLoc.Overrides[nameof(MetricUnits.PerUnitSecond)] = "sekundę";
        unitsLoc.Overrides[nameof(MetricUnits.UnitRateFormat)] = "{0} na {1}";
        unitsLoc.Overrides[nameof(MetricUnits.UnitDimensionlessRateFormat)] = "na {0}";
        var resolver = new DefaultInstrumentUnitResolver(new TestStringLocalizer<ControlsStrings>(), unitsLoc);

        Assert.Equal(expected, resolver.ResolveDisplayedUnit(CreateInstrument(unit, "instrument_name"), capitalize: false, pluralize));
    }

    [Theory]
    [InlineData("By/mV", "mV başına bayt")]
    [InlineData("1/mV", "mV başına")]
    [InlineData("mV/s", "Saniye başına mV")]
    public void ResolveDisplayedUnit_ReorderedRatePreservesSymbolCasing(string unit, string expected)
    {
        var unitsLoc = new TestStringLocalizer<MetricUnits>();
        unitsLoc.Overrides[nameof(MetricUnits.UnitBytesOther)] = "bayt";
        unitsLoc.Overrides[nameof(MetricUnits.PerUnitSecond)] = "saniye";
        unitsLoc.Overrides[nameof(MetricUnits.UnitRateFormat)] = "{1} başına {0}";
        unitsLoc.Overrides[nameof(MetricUnits.UnitDimensionlessRateFormat)] = "{0} başına";
        var resolver = new DefaultInstrumentUnitResolver(new TestStringLocalizer<ControlsStrings>(), unitsLoc);

        Assert.Equal(expected, resolver.ResolveDisplayedUnit(CreateInstrument(unit, "instrument_name"), capitalize: true, pluralize: true));
    }

    [Theory]
    [InlineData("By/s", 1, "1", "second: 1 byte")]
    [InlineData("By/s", 12300, "12.3K", "second: 12.3K bytes")]
    [InlineData("By/m", 1, "1", "m: 1 byte")]
    [InlineData("By/min", 1, "1", "minute: 1 byte")]
    [InlineData("1/s", 5, "5", "second: 5")]
    public void ResolveValueFormat_RatePlacesQuantityWithNumerator(string unit, double value, string formattedNumber, string expected)
    {
        var unitsLoc = new TestStringLocalizer<MetricUnits>();
        unitsLoc.Overrides[nameof(MetricUnits.UnitBytesOne)] = "byte";
        unitsLoc.Overrides[nameof(MetricUnits.UnitBytesOther)] = "bytes";
        unitsLoc.Overrides[nameof(MetricUnits.PerUnitSecond)] = "second";
        unitsLoc.Overrides[nameof(MetricUnits.PerUnitMinute)] = "minute";
        unitsLoc.Overrides[nameof(MetricUnits.UnitRateValueFormat)] = "{2}: {0} {1}";
        unitsLoc.Overrides[nameof(MetricUnits.UnitDimensionlessRateValueFormat)] = "{1}: {0}";
        var resolver = new DefaultInstrumentUnitResolver(new TestStringLocalizer<ControlsStrings>(), unitsLoc);

        Assert.Equal(expected, resolver.ResolveValueFormat(CreateInstrument(unit, "instrument_name"), value).FormatText(formattedNumber));
    }

    private static StringLocalizer<MetricUnits> CreateMetricUnitsLocalizer() =>
        new(new ResourceManagerStringLocalizerFactory(Options.Create(new LocalizationOptions()), NullLoggerFactory.Instance));

    private static OtlpInstrumentSummary CreateInstrument(string unit, string name)
    {
        var context = TelemetryTestHelpers.CreateContext();
        var resource = new OtlpResource("resource", instanceId: null, uninstrumentedPeer: false, context);

        return new OtlpInstrumentSummary
        {
            Description = "Description!",
            Name = name,
            Parent = TelemetryTestHelpers.CreateOtlpScope(context, name: "meter_name"),
            Type = OtlpInstrumentType.Gauge,
            Unit = unit,
            AggregationTemporality = OtlpAggregationTemporality.Cumulative,
            IsMonotonic = false,
            ResourceView = new OtlpResourceView(resource, Array.Empty<KeyValuePair<string, string>>())
        };
    }
}
