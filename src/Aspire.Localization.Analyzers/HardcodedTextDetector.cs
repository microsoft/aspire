// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Aspire.Localization.Analyzers;

/// <summary>
/// Finds English written in source inside a value passed to a sink.
/// </summary>
/// <remarks>
/// Unlike CA1303, this doesn't use dataflow. It inspects the expression at the call site and follows
/// interpolation, concatenation, conditional, coalesce, switch, arrays, <c>string.Concat</c>/<c>Join</c> and the
/// format string of <c>string.Format</c>. Each branch is returned separately, so a new branch next to baselined text is still counted. Values that
/// come from resources, variables or other method calls aren't returned.
/// </remarks>
internal static class HardcodedTextDetector
{
    private const int MaxDisplayLength = 80;

    // Composite format holes such as "{0}", "{0,-10}" or "{1:N2}". Only numbered holes are removed, so JSON like
    // {"message":"Connection failed"} still counts as text. Escaped braces are matched first and kept, so
    // "{{0:Warning}}", which displays as "{0:Warning}", isn't mistaken for a hole.
    // See https://learn.microsoft.com/dotnet/standard/base-types/composite-formatting.
    private static readonly Regex s_formatHole = new(@"\{\{|\}\}|\{\d+(\s*,\s*-?\d+)?(:[^{}]*)?\}", RegexOptions.CultureInvariant);

    // Spectre.Console markup tags such as "[bold]", "[/]", "[bold {1}]" or "[link=https://aka.ms/aspire]". Only
    // stripped when the sink renders markup; otherwise "[Connection failed]" is shown as written. Format holes are
    // removed first, so "{0}[bold {1}]{2}[/]" has no words left. Escaped brackets ("[[Warning]]" displays as
    // "[Warning]") are replaced before tags are stripped, so their text is still checked.
    // See https://spectreconsole.net/markup.
    private static readonly Regex s_markupTag = new(@"\[[^\[\]]*\]", RegexOptions.CultureInvariant);

    // A word of at least two letters, in any script.
    private static readonly Regex s_word = new(@"\p{L}{2,}", RegexOptions.CultureInvariant);

    /// <summary>
    /// Returns each piece of hardcoded text in the value and the operation to report it on. Non-constant parts of
    /// an interpolated or concatenated string are shown as <c>{0}</c>, <c>{1}</c> and so on.
    /// </summary>
    public static List<(IOperation Operation, string Text)> FindHardcodedText(IOperation operation, bool rendersMarkup,
        Func<ILocalSymbol, IOperation?>? resolveLocal)
    {
        var results = new List<(IOperation, string)>();
        Collect(operation, rendersMarkup, results, resolveLocal);
        return results;
    }

    public static string Truncate(string text)
    {
        var singleLine = text.Replace("\r", "\\r").Replace("\n", "\\n");
        return singleLine.Length <= MaxDisplayLength ? singleLine : singleLine.Substring(0, MaxDisplayLength - 3) + "...";
    }

    internal static bool IsHumanText(string text, bool rendersMarkup)
    {
        var stripped = s_formatHole.Replace(text, static match => match.Value is "{{" or "}}" ? match.Value : " ");
        if (rendersMarkup)
        {
            stripped = s_markupTag.Replace(stripped.Replace("[[", "(").Replace("]]", ")"), " ");
        }

        return s_word.IsMatch(stripped);
    }

    private static void Collect(IOperation operation, bool rendersMarkup, List<(IOperation, string)> results,
        Func<ILocalSymbol, IOperation?>? resolveLocal)
    {
        var unwrapped = Unwrap(operation);

        switch (unwrapped)
        {
            case INameOfOperation:
                return;

            case IInterpolatedStringOperation interpolated:
                CollectTemplate(operation, interpolated.Parts.Select(static part => part switch
                {
                    IInterpolatedStringTextOperation text => text.Text,
                    IInterpolationOperation hole => hole.Expression,
                    _ => part
                }), rendersMarkup, results, resolveLocal);
                return;

            case IBinaryOperation { OperatorKind: BinaryOperatorKind.Add } binary when binary.Type?.SpecialType == SpecialType.System_String:
                CollectTemplate(operation, FlattenConcatenation(binary), rendersMarkup, results, resolveLocal);
                return;

            // Checked after the composed shapes above: the compiler folds nameof(Ui) + "." into the constant "Ui.",
            // and walking the parts keeps nameof out of the reported text.
            case { ConstantValue: { HasValue: true, Value: string constant } }:
                if (IsHumanText(constant, rendersMarkup))
                {
                    results.Add((operation, constant));
                }

                return;

            case IConditionalOperation conditional:
                CollectPart(conditional.WhenTrue);
                if (conditional.WhenFalse is { } whenFalse)
                {
                    CollectPart(whenFalse);
                }

                return;

            case ICoalesceOperation coalesce:
                CollectPart(coalesce.Value);
                CollectPart(coalesce.WhenNull);
                return;

            case ISwitchExpressionOperation switchExpression:
                foreach (var arm in switchExpression.Arms)
                {
                    CollectPart(arm.Value);
                }

                return;

            case ILocalReferenceOperation local when resolveLocal?.Invoke(local.Local) is { } initializer:
                // Follow locals used directly by the return expression, not locals inside their initializers.
                Collect(initializer, rendersMarkup, results, resolveLocal: null);
                return;

            // Arrays and collection expressions passed to string.Join or Concat, such as new[] { "First", "Second" }.
            case IArrayCreationOperation { Initializer: { } initializer }:
                foreach (var element in initializer.ElementValues)
                {
                    CollectPart(element);
                }

                return;

            // Collection expressions and their spread elements are newer than the Roslyn version this
            // analyzer builds against, so match their operation kinds by name. A spread's child is its operand.
            case { Kind: var kind } when kind.ToString() is "CollectionExpression" or "Spread":
                foreach (var element in unwrapped.ChildOperations)
                {
                    CollectPart(element);
                }

                return;

            // Wrappers built inline at the sink, such as IReportingStep.CreateTaskAsync(new MarkdownString("Deploying")),
            // show their string constructor arguments. Wrappers built elsewhere aren't sinks, since the same type
            // also carries text that isn't checked, like step logs.
            case IObjectCreationOperation creation:
                foreach (var argument in creation.Arguments)
                {
                    if (argument.ArgumentKind == ArgumentKind.Explicit && argument.Parameter?.Type.SpecialType == SpecialType.System_String)
                    {
                        CollectPart(argument.Value);
                    }
                }

                return;

            // string.Format only shows its format string as written; the other arguments are data such as file names,
            // environment variable names or option values that must not be translated.
            case IInvocationOperation invocation when
                invocation.TargetMethod.ContainingType?.SpecialType == SpecialType.System_String &&
                invocation.TargetMethod.Name == "Format":
                foreach (var argument in invocation.Arguments)
                {
                    if (argument.Parameter?.Name == "format")
                    {
                        CollectPart(argument.Value);
                    }
                }

                return;

            case IInvocationOperation invocation when
                invocation.TargetMethod.ContainingType?.SpecialType == SpecialType.System_String &&
                invocation.TargetMethod.Name is "Concat" or "Join":
                foreach (var argument in invocation.Arguments)
                {
                    if (argument.ArgumentKind == ArgumentKind.Explicit)
                    {
                        CollectPart(argument.Value);
                    }
                    else if (argument.ArgumentKind != ArgumentKind.DefaultValue)
                    {
                        // string.Join(" ", "First", "Second") passes the trailing values through a compiler-created
                        // params array or, for `params ReadOnlySpan<string>` overloads, a collection expression.
                        // Both are handled above.
                        CollectPart(argument.Value);
                    }
                }

                return;
        }

        void CollectPart(IOperation part) => Collect(part, rendersMarkup, results, resolveLocal);
    }

    // Builds a template from literal pieces and placeholder holes, for example
    //   $"Failed to start {name}." -> "Failed to start {0}."
    // so the reported text is stable across call sites that only differ by their arguments. Holes are checked too,
    // since they can hold more hardcoded text, such as $"{name}: {(ok ? "Started" : "Failed")}".
    private static void CollectTemplate(IOperation operation, IEnumerable<IOperation> parts, bool rendersMarkup,
        List<(IOperation, string)> results, Func<ILocalSymbol, IOperation?>? resolveLocal)
    {
        var builder = new StringBuilder();
        var holes = new List<(IOperation Operation, int Start, int End)>();

        foreach (var part in parts)
        {
            Append(part);
        }

        var template = builder.ToString();
        if (IsHumanText(template, rendersMarkup))
        {
            results.Add((operation, template));
        }

        // Keep the bracket escapes the same length so markup spans still line up with the placeholder offsets.
        var tags = rendersMarkup && holes.Count > 0
            ? s_markupTag.Matches(template.Replace("[[", "((").Replace("]]", "))"))
            : null;
        var tagIndex = 0;
        foreach (var (hole, start, end) in holes)
        {
            if (tags is not null)
            {
                while (tagIndex < tags.Count && tags[tagIndex].Index + tags[tagIndex].Length <= start)
                {
                    tagIndex++;
                }

                if (tagIndex < tags.Count && start >= tags[tagIndex].Index && end <= tags[tagIndex].Index + tags[tagIndex].Length)
                {
                    continue;
                }
            }

            Collect(hole, rendersMarkup, results, resolveLocal);
        }

        void Append(IOperation part)
        {
            switch (part)
            {
                // A concatenation inside an interpolation hole, such as $"{nameof(Ui) + "."}", is folded by the
                // compiler into the constant "Ui.". Expand it so nameof parts stay holes.
                case var partOperation when Unwrap(partOperation) is IBinaryOperation { OperatorKind: BinaryOperatorKind.Add } binary &&
                    binary.Type?.SpecialType == SpecialType.System_String:
                    foreach (var nested in FlattenConcatenation(binary))
                    {
                        Append(nested);
                    }

                    break;

                case var partOperation when Unwrap(partOperation) is var unwrapped &&
                    unwrapped is not INameOfOperation and not IInterpolatedStringOperation &&
                    unwrapped.ConstantValue is { HasValue: true, Value: string constant }:
                    // Roslyn unescapes interpolated text, so $"{{0:Warning}} {name}" arrives as "{0:Warning} ".
                    // AppendLiteral escapes literal braces again so they aren't mistaken for generated holes.
                    AppendLiteral(constant);
                    break;

                default:
                    var start = builder.Length;
                    builder.Append('{').Append(holes.Count).Append('}');
                    holes.Add((part, start, builder.Length));
                    break;
            }
        }

        void AppendLiteral(string text) => builder.Append(text.Replace("{", "{{").Replace("}", "}}"));
    }

    private static List<IOperation> FlattenConcatenation(IBinaryOperation binary)
    {
        var parts = new List<IOperation>();
        Flatten(binary, parts);
        return parts;

        static void Flatten(IOperation operation, List<IOperation> parts)
        {
            var unwrapped = Unwrap(operation);
            // Folded constants are flattened too, so nameof(...) parts stay holes instead of becoming text.
            if (unwrapped is IBinaryOperation { OperatorKind: BinaryOperatorKind.Add } nested &&
                nested.Type?.SpecialType == SpecialType.System_String)
            {
                Flatten(nested.LeftOperand, parts);
                Flatten(nested.RightOperand, parts);
            }
            else
            {
                parts.Add(operation);
            }
        }
    }

    internal static IOperation Unwrap(IOperation operation)
    {
        while (true)
        {
            switch (operation)
            {
                case IConversionOperation conversion:
                    operation = conversion.Operand;
                    break;
                case IParenthesizedOperation parenthesized:
                    operation = parenthesized.Operand;
                    break;
                default:
                    return operation;
            }
        }
    }
}
