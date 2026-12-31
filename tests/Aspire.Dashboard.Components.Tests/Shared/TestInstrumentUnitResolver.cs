// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Model;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Utils;

namespace Aspire.Dashboard.Components.Tests.Shared;

public sealed class TestInstrumentUnitResolver : IInstrumentUnitResolver
{
    public string ResolveDisplayedUnit(OtlpInstrumentSummary instrument, bool capitalize, bool pluralize)
    {
        return instrument.Unit;
    }

    public MetricValueFormat ResolveValueFormat(OtlpInstrumentSummary instrument, double value) =>
        MetricValueFormat.ForUnit(instrument.Unit);

    public ReadableMetricValue ResolveReadableValue(OtlpInstrumentSummary instrument, double value) =>
        new(FormatHelpers.FormatNumberWithSignificantDigits(value, significantDigits: 4), ResolveValueFormat(instrument, value), HasScale: false);
}
