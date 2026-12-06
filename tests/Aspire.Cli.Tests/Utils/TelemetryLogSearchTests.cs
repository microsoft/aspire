// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Otlp.Model;

namespace Aspire.Cli.Tests.Utils;

public class TelemetryLogSearchTests
{
    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("Warnng", null)]
    [InlineData("severity:", null)]
    [InlineData("severity:warn", null)]
    [InlineData("severity:None", null)]
    [InlineData("-level:debug", null)]
    [InlineData("severity:>=warning", null)]
    [InlineData("@severity:Warnng", null)]
    [InlineData("http://example.com/severity:Warnng", null)]
    // The quoted text belongs to a known qualifier, so it isn't a severity qualifier.
    [InlineData("message:\"a severity:Warnng\"", null)]
    [InlineData("\"severity:Warnng\"", null)]
    [InlineData("severity:Warnng", "Warnng")]
    [InlineData("LEVEL:Warnng", "Warnng")]
    [InlineData("resource:api severity:error -severity:Warnng", "Warnng")]
    [InlineData("severity:>=warn", "warn")]
    [InlineData("severity:>=None", "None")]
    [InlineData("severity:>=3", "3")]
    public void TryGetInvalidSeverity_ReturnsFirstInvalidValue(string? search, string? expectedInvalidValue)
    {
        var isInvalid = TelemetryLogSearch.TryGetInvalidSeverity(search, out var invalidValue);

        Assert.Equal(expectedInvalidValue is not null, isInvalid);
        Assert.Equal(expectedInvalidValue, invalidValue);
    }
}
