// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Authentication.Connection;
using Aspire.Shared.Recording;

namespace Aspire.Dashboard.Recording;

internal static class RecordingEndpointsBuilder
{
    /// <summary>
    /// Maps the endpoint that stops a recording.
    /// </summary>
    /// <remarks>
    /// The CLI stops recordings over HTTP rather than with a signal because Windows can't deliver CTRL+C to a process
    /// in another console, which is the case for detached recorders. The endpoint is only served on the control
    /// (frontend) endpoint, never on OTLP endpoints that apps send telemetry to, and requires the control API key.
    /// </remarks>
    public static void MapRecordingApi(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost(RecordingConstants.StopPath, (HttpContext context, RecordingSession session) =>
        {
            if (!context.IsFrontendConnection())
            {
                return Results.NotFound();
            }

            if (!session.IsValidControlApiKey(context.Request.Headers[RecordingConstants.ControlApiKeyHeaderName]))
            {
                return Results.Unauthorized();
            }

            session.RequestStop();
            return Results.Accepted();
        }).AllowAnonymous();
    }
}
