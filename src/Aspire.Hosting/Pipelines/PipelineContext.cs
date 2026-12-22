// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics.CodeAnalysis;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.Logging;

namespace Aspire.Hosting.Pipelines;

/// <summary>
/// Provides contextual information and services for the pipeline execution process of a distributed application.
/// </summary>
/// <param name="model">The distributed application model the pipeline is running against.</param>
/// <param name="executionContext">The execution context for the distributed application.</param>
/// <param name="serviceProvider">The service provider for dependency resolution.</param>
/// <param name="logger">The logger for pipeline operations.</param>
/// <param name="cancellationToken">The cancellation token for the pipeline operation.</param>
[AspireExport(ExposeProperties = true)]
public sealed class PipelineContext(
    DistributedApplicationModel model,
    DistributedApplicationExecutionContext executionContext,
    IServiceProvider serviceProvider,
    ILogger logger,
    CancellationToken cancellationToken)
{
    /// <summary>
    /// Gets the distributed application model to be deployed.
    /// </summary>
    public DistributedApplicationModel Model { get; } = model;

    /// <summary>
    /// Gets the execution context for the distributed application.
    /// </summary>
    public DistributedApplicationExecutionContext ExecutionContext { get; } = executionContext;

    /// <summary>
    /// Gets the service provider for dependency resolution.
    /// </summary>
    public IServiceProvider Services { get; } = serviceProvider;

    /// <summary>
    /// Gets the logger for pipeline operations.
    /// </summary>
    public ILogger Logger { get; } = logger;

    /// <summary>
    /// Gets the cancellation token for the pipeline operation.
    /// </summary>
    public CancellationToken CancellationToken { get; set; } = cancellationToken;

    /// <summary>
    /// Gets the pipeline summary that steps can add information to.
    /// The summary will be displayed to users after pipeline execution completes.
    /// </summary>
    /// <remarks>
    /// Pipeline steps can add key-value pairs to the summary to provide useful information
    /// about the pipeline execution, such as deployment targets, resource names, URLs, etc.
    /// </remarks>
    /// <example>
    /// <code>
    /// // In a pipeline step
    /// context.PipelineContext.Summary.Add("☁️ Target", "Azure");
    /// context.PipelineContext.Summary.Add("📦 Resource Group", "rg-myapp");
    /// </code>
    /// </example>
    public PipelineSummary Summary { get; } = new();

    /// <summary>
    /// Gets the resolved steps selected for this execution, including transitive dependencies.
    /// </summary>
    /// <remarks>
    /// This list is populated before step actions execute. It is empty before pipeline execution.
    /// Unlike the application model, it excludes steps outside the selected target's dependency graph.
    /// </remarks>
    /// <example>
    /// <code>
    /// builder.Pipeline.AddStep("inspect-deployment", context =>
    /// {
    ///     foreach (var step in context.PipelineContext.SelectedSteps)
    ///     {
    ///         context.Logger.LogInformation("Selected step: {StepName}", step.Name);
    ///     }
    ///     return Task.CompletedTask;
    /// }, requiredBy: WellKnownPipelineSteps.Deploy);
    /// </code>
    /// </example>
    [AspireExportIgnore(Reason = "The selected execution graph is runtime-only pipeline metadata.")]
    public IReadOnlyList<PipelineStep> SelectedSteps { get; internal set; } = [];

    /// <summary>
    /// Gets the explicit deployment slice selection, or <see langword="null"/> for an unscoped execution.
    /// </summary>
    /// <remarks>
    /// This property is populated before deployment step actions execute.
    /// </remarks>
    [Experimental("ASPIRESLICES001", UrlFormat = "https://aka.ms/aspire/diagnostics/{0}")]
    [AspireExportIgnore(Reason = "The deployment slice selection is runtime-only pipeline metadata.")]
    public PipelineSliceSelection? SliceSelection { get; internal set; }
}
