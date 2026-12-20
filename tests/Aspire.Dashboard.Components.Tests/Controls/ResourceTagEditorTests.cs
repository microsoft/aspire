// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Concurrent;
using Aspire.Dashboard.Components.Controls;
using Aspire.Dashboard.Configuration;
using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Model.BrowserStorage;
using Aspire.Dashboard.Utils;
using Bunit;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.FluentUI.AspNetCore.Components;
using Icons = Microsoft.FluentUI.AspNetCore.Components.Icons;

namespace Aspire.Dashboard.Components.Tests.Controls;

[TestClass]
public class ResourceTagEditorTests : DashboardTestContext
{
    [TestMethod]
    public async Task AppHostTagsAreLockedAndOnlyUserTagsCanBeRemoved()
    {
        var store = Services.GetRequiredService<ResourceTagStore>();
        await store.AddTagAsync("api", "Personal");
        await store.AddTagAsync("api", "backend");
        var cut = Render<ResourceTagEditor>(p => p.Add(c => c.ResourceName, "api")
            .Add(c => c.AppHostTags, new[] { "Backend", "API" }));

        Assert.AreSequenceEqual(["Backend", "API", "Personal"], cut.FindAll(".tag-chip-name").Select(c => c.TextContent));
        Assert.ContainsSingle(cut.FindAll(".tag-chip-remove"));
        Assert.AreSequenceEqual(["Defined by the AppHost. This tag cannot be removed.", "Defined by the AppHost. This tag cannot be removed."],
            cut.FindAll(".tag-chip-lock[role=img]").Select(e => e.GetAttribute("aria-label")));
        cut.Find(".tag-add").Click();
        cut.Find("[role=combobox]").KeyDown("Backspace");
        cut.Find("[role=combobox]").KeyDown("Backspace");

        Assert.AreSequenceEqual(["Backend", "API"], cut.FindAll(".tag-chip-name").Select(c => c.TextContent));
        Assert.IsEmpty(cut.FindAll(".tag-chip-remove"));
        Assert.AreSequenceEqual(["backend"], store.GetTags("api"));
    }

    private readonly TestLocalStorage _localStorage = new();
    private readonly ResourceTagStore _tagStore;

    [TestMethod]
    public void AppHostTagsFromOtherResourcesCanBeAddedAsEditableUserTags()
    {
        var cut = Render<ResourceTagEditor>(p => p.Add(c => c.ResourceName, "api")
            .Add(c => c.AvailableTags, new[] { "Backend" }));
        cut.Find(".tag-add").Click();
        cut.Find(".tag-input").Input("back");

        Assert.AreSequenceEqual(["Backend", "Create tag \"back\""], cut.FindAll("[role=option]").Select(o => o.TextContent.Trim()));
        cut.Find(".tag-input").KeyDown("Enter");
        Assert.AreSequenceEqual(["Backend"], _tagStore.GetTags("api"));
        Assert.ContainsSingle(cut.FindAll(".tag-chip-remove"));
    }

    public ResourceTagEditorTests()
    {
        _tagStore = new(_localStorage, new LocalStorageLocks(), Options.Create(new DashboardOptions()), NullLogger<ResourceTagStore>.Instance);
        FluentUISetupHelpers.SetupFluentUIComponents(this);
        Services.AddLocalization();
        Services.AddSingleton(_tagStore);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AddTag_SavesToProtectedStorageOnlyWhenReadable(bool readFailed)
    {
        // As while the circuit is disconnected: saving would replace stored tags that couldn't be read.
        _localStorage.IsReadFailed = _ => readFailed;
        var writes = new ConcurrentQueue<(string Key, bool Protected)>();
        _localStorage.OnSetAsync = (key, _) => writes.Enqueue((key, true));
        _localStorage.OnSetUnprotectedAsync = (key, _) => writes.Enqueue((key, false));
        var toasts = Render<FluentToastProvider>();
        var cut = RenderEditor("api");

        cut.Find(".tag-add").Click();
        cut.Find(".tag-input").Input("backend");
        await cut.Find(".tag-input").KeyDownAsync(new KeyboardEventArgs { Key = "Enter" });

        Assert.AreSequenceEqual(readFailed ? [] : ["backend"], cut.FindAll(".tag-chip-name").Select(c => c.TextContent));
        Assert.AreSequenceEqual(readFailed ? [] : ["backend"], _tagStore.GetTags("api"));
        Assert.AreEqual(readFailed ? "backend" : string.Empty, cut.Find(".tag-input").GetAttribute("value"));
        if (readFailed)
        {
            var toast = Assert.ContainsSingle(toasts.FindComponents<FluentToast>()).Instance;
            Assert.AreEqual(ToastIntent.Warning, toast.Intent);
            Assert.AreEqual("Couldn't save the change. Check that browser storage is available and try again.", toast.Title);
        }
        else
        {
            Assert.IsEmpty(toasts.FindComponents<FluentToast>());
        }
        var storageKey = BrowserStorageKeys.ResourceTagsKey(new DashboardOptions().GetApplicationNameOrDefault());
        Assert.AreSequenceEqual(readFailed ? [] : [(storageKey, true)], writes);
    }

    [TestMethod]
    public async Task Render_ShowsResourceTags()
    {
        await _tagStore.AddTagAsync("api", "backend");
        await _tagStore.AddTagAsync("api", "core");
        await _tagStore.AddTagAsync("worker", "jobs");

        var cut = RenderEditor("api");

        Assert.AreSequenceEqual(["backend", "core"], cut.FindAll(".tag-chip-name").Select(e => e.TextContent));
        Assert.AreSequenceEqual(new[] { "backend", "core" }.Select(ColorGenerator.TagInstance.GetColorVariableByKey),
            cut.FindComponents<FluentIcon<Icons.Filled.Size16.Tag>>()
                .Select(icon => icon.Instance.CustomColor));
    }

    [TestMethod]
    public async Task Input_SuggestsExistingTagsAndCreateOption()
    {
        await _tagStore.AddTagAsync("api", "backend");
        await _tagStore.AddTagAsync("worker", "background");
        await _tagStore.AddTagAsync("worker", "jobs");

        var cut = RenderEditor("api");
        cut.Find(".tag-add").Click();
        cut.Find(".tag-input").Input("ba");

        var options = cut.FindAll("[role='option']");
        Assert.AreSequenceEqual(["background", "Create tag \"ba\""], options.Select(o => o.TextContent.Trim()));
        Assert.AreEqual("true", options[0].GetAttribute("aria-selected"));
        Assert.AreEqual(options[0].Id, cut.Find(".tag-input").GetAttribute("aria-activedescendant"));
    }

    [TestMethod]
    public async Task Enter_AddsActiveSuggestionAndKeepsEditorOpen()
    {
        await _tagStore.AddTagAsync("worker", "Background");

        var cut = RenderEditor("api");
        cut.Find(".tag-add").Click();
        cut.Find(".tag-input").Input("back");
        cut.Find(".tag-input").KeyDown("Enter");

        Assert.AreSequenceEqual(["Background"], _tagStore.GetTags("api"));
        Assert.AreSequenceEqual(["Background"], cut.FindAll(".tag-chip-name").Select(e => e.TextContent));
        Assert.AreEqual(string.Empty, cut.Find(".tag-input").GetAttribute("value"));
    }

    [TestMethod]
    public void Enter_CreatesNewTag()
    {
        var cut = RenderEditor("api");
        cut.Find(".tag-add").Click();
        cut.Find(".tag-input").Input("  new   tag ");
        cut.Find(".tag-input").KeyDown("Enter");

        Assert.AreSequenceEqual(["new tag"], _tagStore.GetTags("api"));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Enter_AtTagLimitShowsWarningAndKeepsInput(bool filledByAnotherTab)
    {
        var storageKey = BrowserStorageKeys.ResourceTagsKey(new DashboardOptions().GetApplicationNameOrDefault());
        var savedTags = Enumerable.Range(1, 49).ToDictionary(i => $"resource-{i}", _ => new List<string> { "backend" });
        savedTags.Add("api", ["backend"]);
        if (!filledByAnotherTab)
        {
            await _localStorage.SetAsync(storageKey, savedTags);
        }

        var toasts = Render<FluentToastProvider>();
        var cut = RenderEditor("api");
        if (filledByAnotherTab)
        {
            await _localStorage.SetAsync(storageKey, savedTags);
        }

        cut.Find(".tag-add").Click();
        cut.Find(".tag-input").Input("new tag");
        await cut.Find(".tag-input").KeyDownAsync(new KeyboardEventArgs { Key = "Enter" });

        var toast = Assert.ContainsSingle(toasts.FindComponents<FluentToast>()).Instance;
        Assert.AreEqual(ToastIntent.Warning, toast.Intent);
        Assert.AreEqual("Can't add this tag. The limit is 50 tag assignments per application. Remove an existing tag assignment first.", toast.Title);
        Assert.AreEqual("new tag", cut.Find(".tag-input").GetAttribute("value"));
        cut.WaitForAssertion(() => Assert.AreSequenceEqual(["backend"], cut.FindAll(".tag-chip-name").Select(e => e.TextContent)));
        Assert.AreSequenceEqual(["backend"], _tagStore.GetTags("api"));
    }

    [TestMethod]
    public async Task RemoveButton_RemovesTag()
    {
        await _tagStore.AddTagAsync("api", "backend");
        await _tagStore.AddTagAsync("api", "core");

        var cut = RenderEditor("api");
        cut.Find("button[aria-label='Remove tag backend']").Click();

        Assert.AreSequenceEqual(["core"], _tagStore.GetTags("api"));
        Assert.AreSequenceEqual(["core"], cut.FindAll(".tag-chip-name").Select(e => e.TextContent));
    }

    [TestMethod]
    public async Task Backspace_InEmptyInputRemovesLastTag()
    {
        await _tagStore.AddTagAsync("api", "backend");
        await _tagStore.AddTagAsync("api", "core");

        var cut = RenderEditor("api");
        cut.Find(".tag-add").Click();
        cut.Find(".tag-input").KeyDown("Backspace");

        Assert.AreSequenceEqual(["backend"], _tagStore.GetTags("api"));
    }

    [TestMethod]
    public async Task TagStoreChange_UpdatesChips()
    {
        var cut = RenderEditor("api");

        await _tagStore.AddTagAsync("api", "backend");

        cut.WaitForAssertion(() => Assert.AreSequenceEqual(["backend"], cut.FindAll(".tag-chip-name").Select(e => e.TextContent)));
    }

    private IRenderedComponent<ResourceTagEditor> RenderEditor(string resourceName) =>
        Render<ResourceTagEditor>(builder => builder.Add(p => p.ResourceName, resourceName));
}
