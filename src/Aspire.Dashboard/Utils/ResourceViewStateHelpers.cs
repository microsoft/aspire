// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Web;
using Microsoft.AspNetCore.Components;

namespace Aspire.Dashboard.Utils;

internal static class ResourceViewStateHelpers
{
    /// <summary>
    /// Adds the current page's resource view state, such as the list's filters and the pane layout, to a URL whose
    /// path already identifies a single resource.
    /// </summary>
    public static string WithCurrentResourceViewState(NavigationManager navigationManager, string url)
    {
        var location = new Uri(navigationManager.Uri);
        var query = HttpUtility.ParseQueryString(location.Query);
        // The destination path already identifies a single resource. Keep the remaining view state.
        query.Remove(DashboardUrls.ResourceSelectionQueryName);
        return url + (query.Count > 0 ? $"?{query}" : string.Empty) + location.Fragment;
    }
}
