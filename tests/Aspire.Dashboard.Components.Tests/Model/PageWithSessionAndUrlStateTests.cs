// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Model.BrowserStorage;
using Aspire.Dashboard.Tests.Shared;
using Microsoft.AspNetCore.Components;

namespace Aspire.Dashboard.Components.Tests.Model;

[TestClass]
public class PageWithSessionAndUrlStateTests
{
    private const string BaseUri = "http://localhost/";

    [TestMethod]
    [DataRow("traces", "traces", "/traces/resource/api", "/traces/resource/api")]
    [DataRow("legacy/traces", "traces", "/traces/resource/api", "/legacy/traces/resource/api")]
    [DataRow("legacy", "", "/?view=Graph", "/legacy?view=Graph")]
    [DataRow("legacy/", "", "/?view=Graph", "/legacy?view=Graph")]
    public async Task InitializeViewModelAsync_SavedState_RestoresInCurrentExperience(string currentPath, string basePath, string savedUrl, string expectedPath)
    {
        var page = new TestPage(BaseUri + currentPath, basePath, savedUrl);

        var redirected = await page.InitializeViewModelAsync();

        Assert.IsTrue(redirected);
        Assert.AreEqual(BaseUri.TrimEnd('/') + expectedPath, page.Navigation.Uri);
        // The visit to the page's base path is an intermediate address, so going back must skip it.
        Assert.IsTrue(page.Navigation.LastNavigationOptions?.ReplaceHistoryEntry);
        Assert.IsFalse(page.QueryApplied);
    }

    [TestMethod]
    [DataRow("legacy/traces/resource/api", "traces")]
    [DataRow("legacy?view=Graph", "")]
    [DataRow("legacyfoo", "")]
    [DataRow("legacy/metrics", "traces")]
    public async Task InitializeViewModelAsync_NotOnBasePath_AppliesQueryWithoutRestoring(string currentPath, string basePath)
    {
        var page = new TestPage(BaseUri + currentPath, basePath, "/traces/resource/api");

        var redirected = await page.InitializeViewModelAsync();

        Assert.IsFalse(redirected);
        Assert.AreEqual(BaseUri + currentPath, page.Navigation.Uri);
        Assert.IsTrue(page.QueryApplied);
    }

    [TestMethod]
    public async Task InitializeViewModelAsync_SavedStateIsBasePath_DoesNotNavigate()
    {
        var page = new TestPage(BaseUri + "legacy/traces", "traces", "/traces");

        var redirected = await page.InitializeViewModelAsync();

        Assert.IsFalse(redirected);
        Assert.IsNull(page.Navigation.LastNavigationOptions);
        Assert.IsTrue(page.QueryApplied);
    }

    private sealed class TestPage(string currentUri, string basePath, string savedUrl) : IPageWithSessionAndUrlState<object, string>
    {
        public TestNavigationManager Navigation { get; } = new(BaseUri, currentUri);
        public bool QueryApplied { get; private set; }

        public string BasePath => basePath;
        public string SessionStorageKey => "page-state";
        public NavigationManager NavigationManager => Navigation;
        public ISessionStorage SessionStorage { get; } = new TestSessionStorage { OnGetAsync = _ => (true, "saved") };
        public object PageViewModel { get; set; } = new();

        public Task UpdateViewModelFromQueryAsync(object viewModel)
        {
            QueryApplied = true;
            return Task.CompletedTask;
        }

        public string GetUrlFromSerializableViewModel(string serializable) => savedUrl;

        public string ConvertViewModelToSerializable() => "saved";
    }
}
