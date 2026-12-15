// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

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

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(s_hardcodedText);

    public override void Initialize(AnalysisContext context)
    {
        // Razor components and resx designers produce generated code; markup text is checked separately.
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();

        context.RegisterCompilationStartAction(compilationContext =>
        {
            var catalog = HardcodedTextSinkCatalog.Load(compilationContext.Options.AdditionalFiles, compilationContext.CancellationToken);
            if (catalog.IsEmpty)
            {
                return;
            }

            compilationContext.RegisterOperationAction(c => AnalyzeArgument(c, catalog), OperationKind.Argument);
            // `Description ??= "..."` and `Description += "..."` put text on the property too.
            compilationContext.RegisterOperationAction(
                c => AnalyzeAssignment(c, catalog),
                OperationKind.SimpleAssignment, OperationKind.CompoundAssignment, OperationKind.CoalesceAssignment);
        });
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
            if (catalog.IsExcludedText(text))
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
