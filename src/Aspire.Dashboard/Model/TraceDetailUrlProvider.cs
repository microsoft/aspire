// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Dashboard.Model;

/// <summary>
/// Gets the URL of a trace's detail page. A page can provide one to its trace links so they keep its context, such as
/// the selected resources and the trace list's filters.
/// </summary>
/// <param name="traceId">The trace's ID.</param>
/// <param name="spanId">The span to select in the trace, if any.</param>
public delegate string TraceDetailUrlProvider(string traceId, string? spanId = null);
