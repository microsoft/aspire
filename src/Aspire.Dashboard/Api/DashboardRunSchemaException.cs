// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Dashboard.Api;

internal sealed class DashboardRunSchemaException(string message) : InvalidOperationException(message);
