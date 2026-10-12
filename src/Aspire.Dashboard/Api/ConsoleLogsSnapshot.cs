// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json.Serialization;

namespace Aspire.Dashboard.Api;

internal sealed record ConsoleLogsSnapshot(ConsoleLogSnapshotLine[] Logs);
internal sealed record ConsoleLogSnapshotLine(string ResourceName, string? Timestamp, string Content, bool IsError);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ConsoleLogsSnapshot))]
internal sealed partial class ConsoleLogsSnapshotJsonContext : JsonSerializerContext;
