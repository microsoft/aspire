// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json;
using System.Text.Json.Nodes;
using Aspire.Dashboard.Components.Dialogs;
using Aspire.Dashboard.Components.Resize;
using Aspire.Dashboard.Components.Tests.Shared;
using Aspire.Dashboard.Model;
using Aspire.Dashboard.Model.GenAI;
using Aspire.Dashboard.Otlp.Model;
using Aspire.Dashboard.Otlp.Storage;
using Aspire.Dashboard.Resources;
using Aspire.Dashboard.Tests;
using Aspire.Tests.Shared;
using Bunit;
using Google.Protobuf.Collections;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.FluentUI.AspNetCore.Components;
using OpenTelemetry.Proto.Logs.V1;
using OpenTelemetry.Proto.Trace.V1;
using Xunit;
using static Aspire.Tests.Shared.Telemetry.TelemetryTestHelpers;

namespace Aspire.Dashboard.Components.Tests.Controls;

public class GenAIVisualizerDialogTests : DashboardTestContext
{
    private static readonly DateTime s_testTime = new(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task Render_NoGenAIAttributes_Success()
    {
        var context = new OtlpContext { Logger = NullLogger.Instance, Options = new() };
        var resource = new OtlpResource("app", "instance", uninstrumentedPeer: false, context);

        var trace = new OtlpTrace(new byte[] { 1, 2, 3 }, DateTime.MinValue);
        var scope = CreateOtlpScope(context);

        var getCut = SetUpDialog(out var dialogService);
        await GenAIVisualizerDialog.OpenDialogAsync(
            dialogService: dialogService,
            span: CreateOtlpSpan(resource, trace, scope, spanId: "abc", parentSpanId: null, startDate: s_testTime),
            selectedLogEntryId: null,
            telemetryRepository: Services.GetRequiredService<SqliteTelemetryRepository>(),
            errorRecorder: new TestTelemetryErrorRecorder(),
            resources: [],
            getContextGenAISpans: () => [],
            cancellationToken: CancellationToken.None
            );

        var cut = getCut();
        var instance = cut.FindComponent<GenAIVisualizerDialog>().Instance;

        Assert.Null(instance.Content.DisplayErrorMessage);
        Assert.Empty(instance.Content.Items);
        Assert.Equal("app", instance.Content.SourceName);
        Assert.Equal("unknown-peer", instance.Content.PeerName);
        Assert.Single(cut.FindAll("fluent-dialog-body [slot='title']"));
        Assert.Single(cut.FindAll("fluent-dialog-body [slot='title'] svg"));
        Assert.Empty(cut.FindAll("header"));

        var tree = cut.FindComponent<FluentTreeView>();
        Assert.Equal("genai-span", tree.Instance.SelectedId);
        Assert.Equal(
            Services.GetRequiredService<IStringLocalizer<Aspire.Dashboard.Resources.Dialogs>>()
                [nameof(Aspire.Dashboard.Resources.Dialogs.GenAIMessageTreeLabel)].Value,
            cut.Find(".genai-message-tree").GetAttribute("aria-label"));
        var selectedItem = Assert.Single(cut.FindComponents<FluentTreeItem>(), item => item.Instance.Id == tree.Instance.SelectedId);
        Assert.True(selectedItem.Find("fluent-tree-item").HasAttribute("selected"));
    }

    [Fact]
    public async Task Render_HasGenAIMessages_Success()
    {
        var context = new OtlpContext { Logger = NullLogger.Instance, Options = new() };
        var resource = new OtlpResource("app", "instance", uninstrumentedPeer: false, context);

        var systemInstruction = JsonSerializer.Serialize(new List<MessagePart>
        {
            new TextPart { Content = "System!" }
        }, GenAIMessagesContext.Default.ListMessagePart);

        var inputMessages = JsonSerializer.Serialize(new List<ChatMessage>
        {
            new ChatMessage
            {
                Role = "user",
                Parts = [new TextPart { Content = "User!" }]
            },
            new ChatMessage
            {
                Role = "assistant",
                Parts = [new ToolCallRequestPart { Name = "generate_names", Arguments = JsonNode.Parse(@"{""count"":2}") }]
            },
            new ChatMessage
            {
                Role = "user",
                Parts = [new ToolCallResponsePart { Response = JsonNode.Parse(@"[""Jack"",""Jane""]") }]
            }
        }, GenAIMessagesContext.Default.ListChatMessage);

        var outputMessages = JsonSerializer.Serialize(new List<ChatMessage>
        {
            new ChatMessage
            {
                Role = "assistant",
                Parts = [new TextPart { Content = "Output!" }]
            }
        }, GenAIMessagesContext.Default.ListChatMessage);

        var trace = new OtlpTrace(new byte[] { 1, 2, 3 }, DateTime.MinValue);
        var scope = CreateOtlpScope(context);
        var span = CreateOtlpSpan(resource, trace, scope, spanId: "abc", parentSpanId: null, startDate: s_testTime, attributes: [
            KeyValuePair.Create(GenAIHelpers.GenAISystemInstructions, systemInstruction),
            KeyValuePair.Create(GenAIHelpers.GenAIInputMessages, inputMessages),
            KeyValuePair.Create(GenAIHelpers.GenAIOutputInstructions, outputMessages)
        ]);

        var getCut = SetUpDialog(out var dialogService);
        await GenAIVisualizerDialog.OpenDialogAsync(
            dialogService: dialogService,
            span: span,
            selectedLogEntryId: null,
            telemetryRepository: Services.GetRequiredService<SqliteTelemetryRepository>(),
            errorRecorder: new TestTelemetryErrorRecorder(),
            resources: [],
            getContextGenAISpans: () => [],
            cancellationToken: CancellationToken.None
            );

        var cut = getCut();
        var instance = cut.FindComponent<GenAIVisualizerDialog>().Instance;

        Assert.Equal(5, instance.Content.Items.Count);
    }

    [Theory]
    [MemberData(nameof(DashboardLocalizationTestHelpers.DashboardCultures), MemberType = typeof(DashboardLocalizationTestHelpers))]
    public Task Render_HasGenAIMessages_CopyButtonHasLocalizedFeedback(string cultureName) =>
        DashboardLocalizationTestHelpers.WithCultureAsync(cultureName, AssertCopyButtonFeedbackAsync);

    private async Task AssertCopyButtonFeedbackAsync()
    {
        var context = new OtlpContext { Logger = NullLogger.Instance, Options = new() };
        var resource = new OtlpResource("app", "instance", uninstrumentedPeer: false, context);

        var trace = new OtlpTrace(new byte[] { (byte)'t', (byte)'r', (byte)'a', (byte)'c', (byte)'e' }, DateTime.MinValue);
        var scope = CreateOtlpScope(context);
        var span = CreateOtlpSpan(resource, trace, scope, spanId: GetHexId("abc"), parentSpanId: null, startDate: s_testTime);

        var getCut = SetUpDialog(out var dialogService);
        var repository = Services.GetRequiredService<SqliteTelemetryRepository>();
        await repository.AddLogsAsync(new AddContext(), new RepeatedField<ResourceLogs>
        {
            new ResourceLogs
            {
                Resource = CreateResource(name: "app", instanceId: "instance"),
                ScopeLogs =
                {
                    new ScopeLogs
                    {
                        Scope = CreateScope(name: "test-scope"),
                        LogRecords =
                        {
                            CreateLogRecord(
                                message: """{"content":"User!"}""",
                                traceId: "trace",
                                spanId: "abc",
                                eventName: "gen_ai.user.message")
                        }
                    }
                }
            }
        });
        var selectedLogEntryId = (await repository.GetLogsForSpanAsync(trace.TraceId, span.SpanId, CancellationToken.None)).Single().InternalId;

        await GenAIVisualizerDialog.OpenDialogAsync(
            dialogService: dialogService,
            span: span,
            selectedLogEntryId: selectedLogEntryId,
            telemetryRepository: repository,
            errorRecorder: new TestTelemetryErrorRecorder(),
            resources: [],
            getContextGenAISpans: () => [],
            cancellationToken: CancellationToken.None
            );

        var cut = getCut();
        var copyButton = cut.Find("fluent-button.message-copy-button");
        var localizer = Services.GetRequiredService<IStringLocalizer<ControlsStrings>>();
        var copyButtonLabel = localizer[nameof(ControlsStrings.GridValueCopyToClipboard)].Value;

        Assert.Equal(copyButtonLabel, copyButton.GetAttribute("aria-label"));
        Assert.Equal(copyButtonLabel, copyButton.GetAttribute("data-tooltip"));
        Assert.Equal(localizer[nameof(ControlsStrings.GridValueCopied)].Value, copyButton.GetAttribute("data-postcopy"));
        Assert.Equal(localizer[nameof(ControlsStrings.GridValueCopyFailed)].Value, copyButton.GetAttribute("data-copyfailed"));

        var instance = cut.FindComponent<GenAIVisualizerDialog>().Instance;
        var selectedMessage = Assert.Single(instance.Content.Items, item => item.InternalId == selectedLogEntryId);
        var tree = cut.FindComponent<FluentTreeView>();
        Assert.Equal($"genai-item-{selectedMessage.Index}", tree.Instance.SelectedId);
        var selectedTreeItem = Assert.Single(cut.FindComponents<FluentTreeItem>(), item => item.Instance.Id == tree.Instance.SelectedId);
        Assert.True(selectedTreeItem.Find("fluent-tree-item").HasAttribute("selected"));
    }

    [Fact]
    public async Task UpdateTelemetry_DifferentTrace_ContentInstanceUnchanged()
    {
        // Arrange - Setup dialog infrastructure and repository
        var getCut = SetUpDialog(out var dialogService);
        var repository = Services.GetRequiredService<SqliteTelemetryRepository>();
        
        // Add initial trace to repository for the dialog to display
        var addContext = new AddContext();
        await repository.AddTracesAsync(addContext, new RepeatedField<ResourceSpans>
        {
            new ResourceSpans
            {
                Resource = CreateResource(name: "app", instanceId: "instance"),
                ScopeSpans =
                {
                    new ScopeSpans
                    {
                        Scope = CreateScope(),
                        Spans =
                        {
                            CreateSpan(traceId: "trace1", spanId: "span1", startTime: s_testTime, endTime: s_testTime.AddSeconds(1))
                        }
                    }
                }
            }
        });

        // Get the resource and trace
        var resources = repository.GetResources();
        var resource = resources[0];
        var tracesResult = await repository.GetTracesAsync(new GetTracesRequest
        {
            ResourceKeys = [resource.ResourceKey],
            StartIndex = 0,
            Count = 10,
            Filters = []
        }, CancellationToken.None);
        var trace = tracesResult.PagedResult.Items[0];
        var span = trace.Spans[0];

        // Open dialog
        await GenAIVisualizerDialog.OpenDialogAsync(
            dialogService: dialogService,
            span: span,
            selectedLogEntryId: null,
            telemetryRepository: repository,
            errorRecorder: new TestTelemetryErrorRecorder(),
            resources: resources,
            getContextGenAISpans: () => [],
            cancellationToken: CancellationToken.None
        );

        var cut = getCut();
        var instance = cut.FindComponent<GenAIVisualizerDialog>().Instance;
        var originalContent = instance.Content;

        // Act - Add a DIFFERENT trace to the repository
        await repository.AddTracesAsync(addContext, new RepeatedField<ResourceSpans>
        {
            new ResourceSpans
            {
                Resource = CreateResource(name: "app", instanceId: "instance"),
                ScopeSpans =
                {
                    new ScopeSpans
                    {
                        Scope = CreateScope(),
                        Spans =
                        {
                            CreateSpan(traceId: "trace2", spanId: "span2-1", startTime: s_testTime, endTime: s_testTime.AddSeconds(1))
                        }
                    }
                }
            }
        });

        // Wait a moment for potential subscription callbacks to fire
        await Task.Delay(100);

        // Assert - Content instance should remain the same since a different trace was updated
        var currentContent = cut.FindComponent<GenAIVisualizerDialog>().Instance.Content;
        Assert.Same(originalContent, currentContent);
    }

    [Fact]
    public async Task UpdateTelemetry_SameTrace_ContentInstanceChanged()
    {
        // Arrange - Setup dialog infrastructure and repository
        var getCut = SetUpDialog(out var dialogService);
        var repository = Services.GetRequiredService<SqliteTelemetryRepository>();
        
        // Add initial trace to repository for the dialog to display
        var addContext = new AddContext();
        await repository.AddTracesAsync(addContext, new RepeatedField<ResourceSpans>
        {
            new ResourceSpans
            {
                Resource = CreateResource(name: "app", instanceId: "instance"),
                ScopeSpans =
                {
                    new ScopeSpans
                    {
                        Scope = CreateScope(),
                        Spans =
                        {
                            CreateSpan(traceId: "trace1", spanId: "span1", startTime: s_testTime, endTime: s_testTime.AddSeconds(1))
                        }
                    }
                }
            }
        });

        // Get the resource and trace
        var resources = repository.GetResources();
        var resource = resources[0];
        var tracesResult = await repository.GetTracesAsync(new GetTracesRequest
        {
            ResourceKeys = [resource.ResourceKey],
            StartIndex = 0,
            Count = 10,
            Filters = []
        }, CancellationToken.None);
        var trace = tracesResult.PagedResult.Items[0];
        var span = trace.Spans[0];

        // Create a function that retrieves the current list of spans from the trace
        List<OtlpSpan> GetContextGenAISpans()
        {
            var currentTrace = repository.GetTrace(trace.TraceId);
            
            return currentTrace?.Spans.ToList() ?? [];
        }

        // Open dialog with the function that can retrieve updated spans
        await GenAIVisualizerDialog.OpenDialogAsync(
            dialogService: dialogService,
            span: span,
            selectedLogEntryId: null,
            telemetryRepository: repository,
            errorRecorder: new TestTelemetryErrorRecorder(),
            resources: resources,
            getContextGenAISpans: GetContextGenAISpans,
            cancellationToken: CancellationToken.None
        );

        var cut = getCut();
        var instance = cut.FindComponent<GenAIVisualizerDialog>().Instance;
        var originalContent = instance.Content;

        // Act - Add a new span to the SAME trace that the dialog is displaying
        await repository.AddTracesAsync(addContext, new RepeatedField<ResourceSpans>
        {
            new ResourceSpans
            {
                Resource = CreateResource(name: "app", instanceId: "instance"),
                ScopeSpans =
                {
                    new ScopeSpans
                    {
                        Scope = CreateScope(),
                        Spans =
                        {
                            CreateSpan(
                                traceId: "trace1",
                                spanId: "span2",
                                startTime: s_testTime.AddSeconds(1),
                                endTime: s_testTime.AddSeconds(2),
                                parentSpanId: "span1")
                        }
                    }
                }
            }
        });

        // Assert - Wait for the dialog to update its Content property
        cut.WaitForAssertion(() =>
        {
            var currentContent = cut.FindComponent<GenAIVisualizerDialog>().Instance.Content;
            Assert.NotSame(originalContent, currentContent);
        });
    }

    private Func<IRenderedComponent<IComponent>> SetUpDialog(out DashboardDialogService dialogService)
    {
        FluentUISetupHelpers.SetupDialogInfrastructure(this);
        FluentUISetupHelpers.SetupFluentTab(this);
        FluentUISetupHelpers.SetupFluentOverflow(this);
        JSInterop.SetupModule("/Components/Controls/TextVisualizer.razor.js").SetupVoid();
        JSInterop.SetupModule("/Components/Controls/MarkdownRenderer.razor.js").SetupVoid();

        IRenderedComponent<IComponent>? cut = null;
        TestDialogService? testDialogService = null;
        testDialogService = new TestDialogService((content, _) =>
        {
            cut = Render<CascadingValue<IDialogInstance>>(builder =>
            {
                builder.Add(cascadingValue => cascadingValue.Value, testDialogService!.LastInstance!);
                builder.AddChildContent<GenAIVisualizerDialog>(childBuilder =>
                {
                    childBuilder.Add(dialog => dialog.Content, Assert.IsType<GenAIVisualizerDialogViewModel>(content));
                });
            });
            return Task.CompletedTask;
        });
        Services.RemoveAll<IDialogService>();
        Services.AddSingleton<IDialogService>(testDialogService);

        var dimensionManager = Services.GetRequiredService<DimensionManager>();
        dimensionManager.InvokeOnViewportInformationChanged(new ViewportInformation(IsDesktop: true, IsUltraLowHeight: false, IsUltraLowWidth: false));

        dialogService = new DashboardDialogService(
            testDialogService,
            new TestStringLocalizer<Aspire.Dashboard.Resources.Dialogs>(),
            new DashboardFluentLocalizer(new TestStringLocalizer<Aspire.Dashboard.Resources.FluentComponents>()),
            dimensionManager);
        return () => cut ?? throw new InvalidOperationException("The dialog was not rendered.");
    }
}
