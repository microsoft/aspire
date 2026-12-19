// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Microsoft.JSInterop;

namespace Aspire.Dashboard.Utils;

/// <summary>
/// Reads and writes cookies that record a dismissed dashboard message.
/// </summary>
/// <remarks>
/// Local storage is scoped to the origin, which includes the port. The dashboard usually runs on a different
/// localhost port each time it starts, so a dismissal saved only in local storage is forgotten on the next run.
/// Cookies are scoped to the host and shared across ports (https://www.rfc-editor.org/rfc/rfc6265#section-8.5),
/// so they carry the dismissal over to future runs.
/// </remarks>
internal static class MessageDismissedCookie
{
    public static ValueTask<bool> IsSetAsync(IJSRuntime js, string cookieName)
    {
        return js.InvokeAsync<bool>("window.isMessageDismissedCookieSet", cookieName);
    }

    public static ValueTask SetAsync(IJSRuntime js, string cookieName)
    {
        return js.InvokeVoidAsync("window.setMessageDismissedCookie", cookieName);
    }
}
