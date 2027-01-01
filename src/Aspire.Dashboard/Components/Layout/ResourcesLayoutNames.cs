// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Dashboard.Components.Layout;

/// <summary>
/// Names shared by <see cref="ResourcesLayout"/> and the pages and controls rendered inside it.
/// </summary>
internal static class ResourcesLayoutNames
{
    /// <summary>
    /// The name of the section in the desktop tabs row where tab pages render their filter controls.
    /// </summary>
    internal const string TabToolbarSectionName = "resource-tab-toolbar";

    /// <summary>
    /// The name of the section where the current page renders actions beside the resource title.
    /// </summary>
    internal const string HeaderActionsSectionName = "resource-header-actions";

    /// <summary>
    /// The name of the section where a page renders its own title, such as breadcrumbs, in place of the resource title on
    /// desktop. The layout only renders it while a page has called <see cref="ResourcesLayoutViewModel.SetHasPageHeaderTitle"/>.
    /// </summary>
    internal const string PageHeaderTitleSectionName = "resource-page-header-title";

    /// <summary>
    /// The name of the section where the current page renders status in the desktop workspace footer.
    /// </summary>
    internal const string FooterStatusSectionName = "resource-footer-status";
}
