// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;

namespace Aspire.Dashboard.Otlp.Model.MetricValues;

[DebuggerDisplay("Name = {Name}, Values = {Values.Count}")]
public class DimensionScope
{
    public const string NoDimensions = "no-dimensions";

    /// <summary>
    /// Gets the stored ID of the dimension. The attributes don't identify a dimension when an instrument is read for all
    /// replicas of a resource, because each replica can have a dimension with the same attributes.
    /// </summary>
    public long DimensionId { get; init; }
    public string Name { get; init; }
    public KeyValuePair<string, string>[] Attributes { get; init; }
    public IList<MetricValueBase> Values => _values;

    private readonly CircularBuffer<MetricValueBase> _values;

    public int Capacity => _values.Capacity;

    public DimensionScope(int capacity, KeyValuePair<string, string>[] attributes)
    {
        Attributes = attributes;
        var name = Attributes.ConcatProperties();
        Name = name != null && name.Length > 0 ? name : NoDimensions;
        _values = new(capacity);
    }
}
