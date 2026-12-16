// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Concurrent;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Aspire.Localization.Analyzers;

/// <summary>
/// Reports English text written directly in C# and passed to a user-facing API listed in
/// <c>HardcodedTextSinks.txt</c>. The rule is informational: it finds work for localization without
/// failing builds. IDs, machine output and tooling logs aren't sinks, so they aren't reported.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class HardcodedTextAnalyzer : DiagnosticAnalyzer
{
    public const string DiagnosticId = "ASPIRELOC001";
    public const string SinkPropertyName = "Sink";
    public const string TextPropertyName = "Text";

    internal static readonly DiagnosticDescriptor s_hardcodedText = new(
        id: DiagnosticId,
        title: "User-facing text should be localizable",
        messageFormat: "Hardcoded text \"{0}\" is passed to user-facing {1}. Move it to a resource so it can be localized.",
        category: "Localization",
        DiagnosticSeverity.Info,
        isEnabledByDefault: true);

    public const string StatusDiagnosticId = "ASPIRELOC002";
    public const string FilesPropertyName = "Files";
    public const string EntriesPropertyName = "Entries";
    public const string ResolvedEntriesPropertyName = "ResolvedEntries";
    public const string ErrorsPropertyName = "Errors";

    // Set by src/Directory.Build.targets in report mode and passed to analyzers as a CompilerVisibleProperty.
    private const string ReportDirectoryOption = "build_property.AspireHardcodedTextReportDir";

    // One per compilation in report mode, so eng/scripts/report-hardcoded-text.cs can tell which files were
    // analyzed, check that every sink list entry matched a real API in some project, and fail when the sink list
    // has errors or the analyzer threw. Without it, a project that didn't build or an analyzer crash would look
    // like a clean scan. Each property value is a newline-separated list.
    internal static readonly DiagnosticDescriptor s_reportStatus = new(
        id: StatusDiagnosticId,
        title: "Hardcoded text report status",
        messageFormat: "Hardcoded text report: {0} file(s) analyzed, {1} error(s)",
        category: "Localization",
        DiagnosticSeverity.Info,
        isEnabledByDefault: true,
        customTags: WellKnownDiagnosticTags.CompilationEnd);

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(s_hardcodedText, s_reportStatus);

    public override void Initialize(AnalysisContext context)
    {
        // Razor components and resx designers produce generated code; markup text is checked separately.
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();

        context.RegisterCompilationStartAction(compilationContext =>
        {
            var catalog = HardcodedTextSinkCatalog.Load(compilationContext.Options.AdditionalFiles, compilationContext.CancellationToken);
            var reportMode = compilationContext.Options.AnalyzerConfigOptionsProvider.GlobalOptions.TryGetValue(ReportDirectoryOption, out var reportDirectory) &&
                !string.IsNullOrWhiteSpace(reportDirectory);

            // An exception escaping an analyzer becomes AD0001, which TreatWarningsAsErrors turns into a build
            // error. A report build must never fail, so it records the exception for the report to fail on instead.
            // Outside report mode (the IDE and analyzer tests) nothing would read the record, so let it surface.
            var errors = reportMode ? new ConcurrentQueue<string>() : null;
            foreach (var error in catalog.Errors)
            {
                errors?.Enqueue(HardcodedTextSinkCatalog.FileName + " " + error);
            }

            if (!catalog.IsEmpty)
            {
                compilationContext.RegisterOperationAction(c => Guard(c.Operation, errors, () => AnalyzeArgument(c, catalog)), OperationKind.Argument);
                // `Description ??= "..."` and `Description += "..."` put text on the property too.
                compilationContext.RegisterOperationAction(
                    c => Guard(c.Operation, errors, () => AnalyzeAssignment(c, catalog)),
                    OperationKind.SimpleAssignment, OperationKind.CompoundAssignment, OperationKind.CoalesceAssignment);
            }

            if (errors is null)
            {
                return;
            }

            // Syntax tree actions skip generated code the same way operation actions do, so this is exactly the
            // set of files whose text was checked.
            var files = new ConcurrentQueue<string>();
            compilationContext.RegisterSyntaxTreeAction(c => files.Enqueue(c.Tree.FilePath));

            compilationContext.RegisterCompilationEndAction(c =>
            {
                var resolveErrors = new List<string>();
                var resolved = Guard(null, errors, () => catalog.ResolveEntries(c.Compilation, resolveErrors)) ?? [];
                foreach (var error in resolveErrors)
                {
                    errors.Enqueue(HardcodedTextSinkCatalog.FileName + ": " + error);
                }

                var properties = ImmutableDictionary<string, string?>.Empty
                    .Add(FilesPropertyName, string.Join("\n", files.Distinct(StringComparer.Ordinal).OrderBy(f => f, StringComparer.Ordinal)))
                    .Add(EntriesPropertyName, string.Join("\n", catalog.EntryNames.OrderBy(e => e, StringComparer.Ordinal)))
                    .Add(ResolvedEntriesPropertyName, string.Join("\n", resolved.OrderBy(e => e, StringComparer.Ordinal)))
                    .Add(ErrorsPropertyName, string.Join("\n", errors));

                c.ReportDiagnostic(Diagnostic.Create(s_reportStatus, Location.None, properties, files.Count, errors.Count));
            });
        });
    }

    private static void Guard(IOperation? operation, ConcurrentQueue<string>? errors, Action action) =>
        Guard<object?>(operation, errors, () =>
        {
            action();
            return null;
        });

    private static T? Guard<T>(IOperation? operation, ConcurrentQueue<string>? errors, Func<T> action)
    {
        try
        {
            return action();
        }
        catch (Exception error) when (errors is not null && error is not OperationCanceledException)
        {
            var location = operation?.Syntax.GetLocation().GetLineSpan();
            errors.Enqueue($"{location?.Path}:{location?.StartLinePosition.Line + 1}: {error.GetType().Name}: {error.Message}");
            return default;
        }
    }

    private static void AnalyzeArgument(OperationAnalysisContext context, HardcodedTextSinkCatalog catalog)
    {
        var argument = (IArgumentOperation)context.Operation;

        // Implicit default values have no text written at this call site. Expanded params arguments, like
        // AddColumns("Name", "Description"), arrive as a compiler-created array that the detector walks.
        if (argument.ArgumentKind == ArgumentKind.DefaultValue || argument.Parameter is null)
        {
            return;
        }

        var sink = catalog.GetSink(argument.Parameter);
        if (sink is not null)
        {
            Report(context, catalog, argument.Value, sink, RendersMarkup(sink, argument.Parent));
        }
    }

    private static void AnalyzeAssignment(OperationAnalysisContext context, HardcodedTextSinkCatalog catalog)
    {
        var assignment = (IAssignmentOperation)context.Operation;
        if (assignment.Target is not IPropertyReferenceOperation propertyReference)
        {
            return;
        }

        // Only `+=` on a string adds its operand to the text. Other compound operators, like a user-defined `-=`
        // that removes a substring, don't show the operand to anyone.
        if (assignment is ICompoundAssignmentOperation compound &&
            (compound.OperatorKind != BinaryOperatorKind.Add || compound.OperatorMethod is not null || compound.Type?.SpecialType != SpecialType.System_String))
        {
            return;
        }

        var sink = catalog.GetSink(propertyReference.Property);
        if (sink is not null)
        {
            Report(context, catalog, assignment.Value, sink, sink.AlwaysRendersMarkup);
        }
    }

    // A wrapper built inline, like the TableColumn in table.AddColumns(new TableColumn("Name")), is walked for the
    // outer sink, but when its own argument is a sink too it's reported there. Skip it here so the text isn't
    // counted twice under two sink names.
    private static bool IsReportedByNestedSink(IOperation found, IOperation root, HardcodedTextSinkCatalog catalog)
    {
        // Walk from the text up to, but not past, the outer sink's value. Starting at found.Parent would step past
        // root when the text is the value itself and find the outer sink's own argument.
        for (var current = found; current is not null && current != root; current = current.Parent)
        {
            if (current is IArgumentOperation { Parameter: { } parameter } && catalog.GetSink(parameter) is not null)
            {
                return true;
            }
        }

        return false;
    }

    // Sinks like the CLI's DisplayError(string errorMessage, bool allowMarkup = false) only render markup when the
    // caller opts in. Without it, "[Connection failed]" is shown as written, so brackets must count as text.
    private static bool RendersMarkup(HardcodedTextSink sink, IOperation? call)
    {
        if (sink.AlwaysRendersMarkup)
        {
            return true;
        }

        if (sink.MarkupParameterOrdinal < 0)
        {
            return false;
        }

        var arguments = call switch
        {
            IInvocationOperation invocation => invocation.Arguments,
            IObjectCreationOperation creation => creation.Arguments,
            _ => ImmutableArray<IArgumentOperation>.Empty
        };

        foreach (var argument in arguments)
        {
            if (argument.Parameter?.Ordinal == sink.MarkupParameterOrdinal)
            {
                // Omitted arguments arrive as implicit default values, so `allowMarkup = false` is a constant here too.
                // A value only known at run time might enable markup, so treat it as markup to avoid reporting tags.
                return argument.Value.ConstantValue is not { HasValue: true, Value: false };
            }
        }

        return false;
    }

    private static void Report(OperationAnalysisContext context, HardcodedTextSinkCatalog catalog, IOperation value, HardcodedTextSink sink, bool rendersMarkup)
    {
        if (catalog.IsExcludedFile(value.Syntax.SyntaxTree.FilePath))
        {
            return;
        }

        foreach (var (operation, text) in HardcodedTextDetector.FindHardcodedText(value, rendersMarkup))
        {
            if (catalog.IsExcludedText(text) || IsReportedByNestedSink(operation, value, catalog))
            {
                continue;
            }

            var properties = ImmutableDictionary<string, string?>.Empty
                .Add(SinkPropertyName, sink.Name)
                .Add(TextPropertyName, text);

            context.ReportDiagnostic(Diagnostic.Create(s_hardcodedText, operation.Syntax.GetLocation(), properties, HardcodedTextDetector.Truncate(text), sink.Name));
        }
    }
}
