// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Microsoft.Extensions.Logging;

namespace Aspire.Dashboard.Otlp.Model;

/// <summary>
/// Parses the minimum log severity accepted by the Dashboard telemetry API, the <c>aspire otel logs --severity</c>
/// option and the MCP <c>list_structured_logs</c> tool, so all of them accept and reject the same values.
/// </summary>
internal static class TelemetryLogSeverity
{
    /// <summary>
    /// The accepted severity names, from lowest to highest.
    /// </summary>
    /// <remarks>
    /// This is deliberately narrower than <see cref="Enum.TryParse{TEnum}(string?, bool, out TEnum)"/> for
    /// <see cref="LogLevel"/>, which also accepts <see cref="LogLevel.None"/> and any integer such as <c>3</c> or <c>99</c>.
    /// Those aren't minimum severities a user would ask for, and accepting them would hide typos.
    /// </remarks>
    public static IReadOnlyList<string> Names { get; } =
    [
        nameof(LogLevel.Trace),
        nameof(LogLevel.Debug),
        nameof(LogLevel.Information),
        nameof(LogLevel.Warning),
        nameof(LogLevel.Error),
        nameof(LogLevel.Critical)
    ];

    /// <summary>
    /// Parses a severity name, ignoring case. For example, <c>warning</c> returns <see cref="LogLevel.Warning"/>.
    /// </summary>
    /// <param name="value">The severity name to parse.</param>
    /// <param name="level">The parsed level when the method returns <see langword="true"/>.</param>
    /// <returns><see langword="true"/> if <paramref name="value"/> is one of <see cref="Names"/>; otherwise <see langword="false"/>.</returns>
    public static bool TryParse(string? value, out LogLevel level)
    {
        foreach (var name in Names)
        {
            if (string.Equals(name, value, StringComparison.OrdinalIgnoreCase))
            {
                level = Enum.Parse<LogLevel>(name);
                return true;
            }
        }

        level = default;
        return false;
    }
}
