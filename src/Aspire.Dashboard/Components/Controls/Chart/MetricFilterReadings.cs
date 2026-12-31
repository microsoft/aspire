// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Otlp.Model;

namespace Aspire.Dashboard.Components.Controls.Chart;

/// <summary>
/// The values shown next to the options of a metric filter.
/// </summary>
/// <param name="Values">The readings of each tag value's series.</param>
/// <param name="Data">The data that the values came from. The next refresh only reads what's new since it.</param>
public sealed record MetricFilterReadings(ILookup<string?, double> Values, OtlpInstrumentData? Data);
