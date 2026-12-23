// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Dashboard.Api;

/// <summary>
/// Thrown when a telemetry API search contains a filter that can't match anything, such as <c>severity:Warnng</c> or
/// <c>duration:&gt;abc</c>. The telemetry endpoints return the message to the caller in a <c>400 Bad Request</c>.
/// </summary>
internal sealed class InvalidTelemetrySearchException(string message) : Exception(message);
