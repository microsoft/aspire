// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Linq.Expressions;
using Aspire.Dashboard.Components.Controls.Grid;
using Aspire.Dashboard.Components.Tests.Shared;
using Bunit;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.FluentUI.AspNetCore.Components;

namespace Aspire.Dashboard.Components.Tests.Controls;

[TestClass]
public sealed class FluentDataGridLifecycleTests : DashboardTestContext
{
    private const string DataGridModulePath = "./_content/Microsoft.FluentUI.AspNetCore.Components/Components/DataGrid/FluentDataGrid.razor.js";
    private const string InitializeGrid = "Microsoft.FluentUI.Blazor.DataGrid.Initialize";
    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task RemovedWhileInitializing_StopsLateControllerWithoutCallingDisposedModule(bool aspireGrid, bool resizableColumns)
    {
        var (module, controller) = aspireGrid
            ? await RemoveGridWhileItInitializesAsync<AspireFluentDataGrid<string>>(resizableColumns)
            : await RemoveGridWhileItInitializesAsync<FluentDataGrid<string>>(resizableColumns);

        // Regression for https://github.com/microsoft/fluentui-blazor/issues/5580: navigating away during
        // initialization must release the late controller without ending the dashboard's Blazor circuit.
        Assert.AreSequenceEqual([InitializeGrid], module.Invocations.Select(invocation => invocation.Identifier));
        Assert.IsEmpty(module.RejectedInvocations);
        Assert.IsFalse(Renderer.UnhandledException.IsCompleted);
        AssertStoppedAndReleased(controller);
    }

    private static void AssertStoppedAndReleased(TestJSObjectReference controller)
    {
        Assert.AreSequenceEqual(["stop"], controller.Invocations.Select(invocation => invocation.Identifier));
        Assert.AreEqual(1, controller.DisposeCount);
    }

    // Renders a grid, removes it while its first OnAfterRenderAsync awaits the grid's JavaScript initialization, and
    // then lets the initialization complete, returning the grid's controller after disposal. This follows the order seen
    // in the dashboard: the grid renders its rows while its JavaScript module is still loading, which leaves the setup of
    // resizable columns for later, and is removed after the module arrives but before the grid's initialization returns.
    private async Task<(TestJSObjectReference Module, TestJSObjectReference Controller)> RemoveGridWhileItInitializesAsync<TGrid>(bool resizableColumns)
        where TGrid : FluentDataGrid<string>
    {
        FluentUISetupHelpers.AddCommonDashboardServices(this);
        FluentUISetupHelpers.SetupFluentUIComponents(this);
        var initializeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseInitialize = new TaskCompletionSource();
        var controller = new TestJSObjectReference();
        var module = new TestJSObjectReference
        {
            BeforeInvokeAsync = async identifier =>
            {
                if (identifier == InitializeGrid)
                {
                    initializeStarted.TrySetResult();
                    await releaseInitialize.Task;
                }
            },
            GetResult = identifier => identifier == InitializeGrid ? controller : null
        };
        var import = TestJSObjectReference.SetupImport(this, DataGridModulePath);

        var cut = Render<TGrid>(builder => builder
            .Add(grid => grid.ItemsProvider, EnumerableGridItemsProvider.Create(() => new[] { "value" }))
            .Add(grid => grid.ResizableColumns, resizableColumns)
            .Add(grid => grid.ChildContent, RenderColumn));

        // The render that shows the rows comes before the module, so it leaves the column setup for later.
        cut.WaitForAssertion(() => Assert.AreEqual("value", cut.Find("[role=gridcell]").TextContent));
        await Renderer.Dispatcher.InvokeAsync(() => { });
        Assert.IsEmpty(module.Invocations);

        import.SetResult(module);
        await initializeStarted.Task.DefaultTimeout();

        // Remove the grid and dispose its module while initialization is still pending.
        await DisposeOnRendererDispatcherAsync(DisposeComponentsAsync);
        Assert.AreEqual(1, module.DisposeCount);

        // The initialization completes after disposal, so the grid's OnAfterRenderAsync resumes. Its continuation is
        // posted to the renderer's dispatcher, and runs before this empty work item queued after it.
        releaseInitialize.SetResult();
        await Renderer.Dispatcher.InvokeAsync(() => { });
        return (module, controller);

        static void RenderColumn(RenderTreeBuilder builder)
        {
            builder.OpenComponent<PropertyColumn<string, string>>(0);
            builder.AddComponentParameter(1, nameof(PropertyColumn<string, string>.Title), "Value");
            builder.AddComponentParameter(2, nameof(PropertyColumn<string, string>.Property), (Expression<Func<string, string>>)(value => value));
            builder.CloseComponent();
        }
    }
}
