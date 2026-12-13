// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Aspire.Localization.Analyzers;

/// <summary>
/// Decides whether a value passed to a sink contains English written in source code.
/// </summary>
/// <remarks>
/// Unlike CA1303, this doesn't use dataflow. It inspects the expression at the call site and follows
/// interpolation, concatenation, conditional, coalesce, switch and <c>string.Format</c> shapes, so text in any
/// branch is found. Values that come from resources, variables or method calls aren't reported.
/// </remarks>
internal static class HardcodedTextDetector
{
    private const int MaxDisplayLength = 80;

    // Composite format holes such as "{0}", "{0,-10}" or "{name:N2}".
    private static readonly Regex s_formatHole = new(@"\{[^{}]*\}", RegexOptions.CultureInvariant);

    // Spectre.Console markup tags such as "[bold]", "[/]", "[bold {1}]" or "[link=https://aka.ms/aspire]".
    // Format holes are removed first, so "{0}[bold {1}]{2}[/]" has no words left. Escaped brackets ("[[DEBUG]]")
    // lose only the inner tag-like token; the prose around them is still checked.
    private static readonly Regex s_markupTag = new(@"\[[^\[\]]*\]", RegexOptions.CultureInvariant);

    // A word of at least two letters, in any script.
    private static readonly Regex s_word = new(@"\p{L}{2,}", RegexOptions.CultureInvariant);

    /// <summary>
    /// Returns the hardcoded text, with non-constant parts shown as <c>{0}</c>, <c>{1}</c> and so on, or
    /// <see langword="null"/> when the value has no hardcoded text.
    /// </summary>
    public static string? FindHardcodedText(IOperation operation)
    {
        operation = Unwrap(operation);

        switch (operation)
        {
            case INameOfOperation:
                return null;

            case { ConstantValue: { HasValue: true, Value: string constant } }:
                return IsHumanText(constant) ? constant : null;

            case IInterpolatedStringOperation interpolated:
                return FromTemplate(interpolated.Parts, static part => part switch
                {
                    IInterpolatedStringTextOperation text => text.Text,
                    IInterpolationOperation hole => hole.Expression,
                    _ => part
                });

            case IBinaryOperation { OperatorKind: BinaryOperatorKind.Add } binary when binary.Type?.SpecialType == SpecialType.System_String:
                return FromTemplate(FlattenConcatenation(binary), static part => part);

            case IConditionalOperation conditional:
                return FindHardcodedText(conditional.WhenTrue) ?? (conditional.WhenFalse is { } whenFalse ? FindHardcodedText(whenFalse) : null);

            case ICoalesceOperation coalesce:
                return FindHardcodedText(coalesce.Value) ?? FindHardcodedText(coalesce.WhenNull);

            case ISwitchExpressionOperation switchExpression:
                foreach (var arm in switchExpression.Arms)
                {
                    if (FindHardcodedText(arm.Value) is { } armText)
                    {
                        return armText;
                    }
                }

                return null;

            case IInvocationOperation invocation when invocation.TargetMethod.ContainingType?.SpecialType == SpecialType.System_String:
                return FromStringInvocation(invocation);

            default:
                return null;
        }
    }

    public static string Truncate(string text)
    {
        var singleLine = text.Replace("\r", "\\r").Replace("\n", "\\n");
        return singleLine.Length <= MaxDisplayLength ? singleLine : singleLine.Substring(0, MaxDisplayLength - 3) + "...";
    }

    internal static bool IsHumanText(string text)
    {
        var stripped = s_markupTag.Replace(s_formatHole.Replace(text, " "), " ");
        return s_word.IsMatch(stripped);
    }

    private static string? FromStringInvocation(IInvocationOperation invocation)
    {
        switch (invocation.TargetMethod.Name)
        {
            case "Format":
                foreach (var argument in invocation.Arguments)
                {
                    if (argument.Parameter?.Name == "format")
                    {
                        return FindHardcodedText(argument.Value);
                    }
                }

                return null;

            case "Concat":
            case "Join":
                foreach (var argument in invocation.Arguments)
                {
                    if (argument.ArgumentKind == ArgumentKind.Explicit && FindHardcodedText(argument.Value) is { } text)
                    {
                        return text;
                    }
                }

                return null;

            default:
                return null;
        }
    }

    // Builds a template from literal pieces and placeholder holes, for example
    //   $"Failed to start {name}." -> "Failed to start {0}."
    // so the reported text is stable across call sites that only differ by their arguments. When the template
    // itself has no words, a hole can still contain hardcoded text, such as $"{(ok ? "Started" : "Failed")}".
    private static string? FromTemplate<T>(IEnumerable<T> parts, Func<T, object> select)
    {
        var builder = new StringBuilder();
        var holes = new List<IOperation>();

        foreach (var part in parts)
        {
            switch (select(part))
            {
                case string text:
                    builder.Append(text);
                    break;

                case IOperation operation when Unwrap(operation) is { ConstantValue: { HasValue: true, Value: string constant } } && Unwrap(operation) is not INameOfOperation:
                    builder.Append(constant);
                    break;

                case IOperation operation:
                    builder.Append('{').Append(holes.Count).Append('}');
                    holes.Add(operation);
                    break;
            }
        }

        var template = builder.ToString();
        if (IsHumanText(template))
        {
            return template;
        }

        foreach (var hole in holes)
        {
            if (FindHardcodedText(hole) is { } holeText)
            {
                return holeText;
            }
        }

        return null;
    }

    private static List<IOperation> FlattenConcatenation(IBinaryOperation binary)
    {
        var parts = new List<IOperation>();
        Flatten(binary, parts);
        return parts;

        static void Flatten(IOperation operation, List<IOperation> parts)
        {
            var unwrapped = Unwrap(operation);
            if (unwrapped is IBinaryOperation { OperatorKind: BinaryOperatorKind.Add } nested &&
                nested.Type?.SpecialType == SpecialType.System_String &&
                !nested.ConstantValue.HasValue)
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

    private static IOperation Unwrap(IOperation operation)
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
