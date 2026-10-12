// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json.Serialization;

namespace Aspire.Dashboard.Api;

internal sealed record DashboardStartupStatus(string? RunId, string? DataDirectory);

[JsonSerializable(typeof(DashboardStartupStatus))]
internal sealed partial class DashboardStartupStatusJsonContext : JsonSerializerContext;
