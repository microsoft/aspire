// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using YamlDotNet.Core;

namespace Aspire.Hosting.Kubernetes.Extensions;
internal static partial class HelmExtensions
{
    private const string DeploymentKey = "deployment";
    private const string StatefulSetKey = "statefulset";
    private const string ServiceKey = "service";
    private const string PvcKey = "pvc";
    private const string ValuesSegment = ".Values";
    public const string ParametersKey = "parameters";
    public const string SecretsKey = "secrets";
    public const string ConfigKey = "config";
    public const string TemplateFileSeparator = "---";

    public const string StartDelimiter = "{{";
    public const string EndDelimiter = "}}";
    public const string PipelineDelimiter = "|";

    /// <summary>
    /// Converts the specified resource name into a Helm configuration section name.
    /// </summary>
    /// <remarks>
    /// The section names in Helm values files can not contain hyphens ('-').
    /// <see href="link">https://helm.sh/docs/chart_best_practices/values/</see>
    /// </remarks>
    public static string ToHelmValuesSectionName(this string resourceName)
        => $"{resourceName.Replace("-", "_")}";

    public static string ToHelmExpression(this string expression)
        => $"{StartDelimiter} {expression} {EndDelimiter}";

    public static string ToHelmParameterExpression(this string parameterName, string resourceName)
        => ToHelmValueExpression(ParametersKey, resourceName, parameterName);

    public static string ToHelmSecretExpression(this string parameterName, string resourceName)
        => ToHelmValueExpression(SecretsKey, resourceName, parameterName);

    public static string ToHelmConfigExpression(this string parameterName, string resourceName)
        => ToHelmValueExpression(ConfigKey, resourceName, parameterName);

    private static string ToHelmValueExpression(string sectionName, string resourceName, string parameterName)
    {
        var section = $"{ValuesSegment}.{sectionName}.{resourceName}".ToHelmValuesSectionName();
        var key = parameterName.ToHelmValuesSectionName();

        // Go template key chains require identifiers, so use index for other keys. https://pkg.go.dev/text/template#hdr-Arguments
        return (GoIdentifierPattern().IsMatch(key)
            ? $"{section}.{key}"
            : $"index {section} {ToGoStringLiteral(key)}").ToHelmExpression();
    }

    public static bool ShouldQuoteHelmStringKey(string value)
    {
        var normalizedValue = value.Replace("_", string.Empty, StringComparison.Ordinal);
        var normalizedLowerValue = value.ToLowerInvariant();

        // Helm's yaml.v2 resolver converts these plain scalars before Helm sees the values map.
        // Quote them so keys such as "08", "1e3", and date-like values keep their original spelling.
        // https://github.com/yaml/go-yaml/blob/v2.4.2/resolve.go
        var isResolvedAsNonString = normalizedLowerValue is "" or "~" or "<<" or
            "y" or "yes" or "true" or "on" or
            "n" or "no" or "false" or "off" or "null" or
            ".nan" or ".inf" or "+.inf" or "-.inf";

        return isResolvedAsNonString
            || HelmNumericScalarPattern().IsMatch(normalizedValue)
            || HelmTimestampScalarPattern().IsMatch(value);
    }

    public static string ToHelmChartName(this string applicationName)
        => applicationName.ToLowerInvariant().Replace("_", "-").Replace(".", "-");

    /// <summary>
    /// Converts the specified resource name into a Kubernetes resource name.
    /// </summary>
    /// <remarks>
    /// Kubernetes resource object names can only contain lowercase alphanumeric characters, '-', and '.'.
    /// <see href="link">https://kubernetes.io/docs/concepts/overview/working-with-objects/names/</see>
    /// </remarks>
    public static string ToKubernetesResourceName(this string resourceName)
        => $"{resourceName.ToLowerInvariant()}";

    public static string ToConfigMapName(this string resourceName)
        => $"{resourceName.ToKubernetesResourceName()}-{ConfigKey}";

    public static string ToSecretName(this string resourceName)
        => $"{resourceName.ToKubernetesResourceName()}-{SecretsKey}";

    public static string ToDeploymentName(this string resourceName)
        => $"{resourceName.ToKubernetesResourceName()}-{DeploymentKey}";

    public static string ToStatefulSetName(this string resourceName)
        => $"{resourceName.ToKubernetesResourceName()}-{StatefulSetKey}";

    public static string ToServiceName(this string resourceName)
        => $"{resourceName.ToKubernetesResourceName()}-{ServiceKey}";

    public static string ToPvcName(this string resourceName, string volumeName)
        => $"{resourceName.ToKubernetesResourceName()}-{volumeName}-{PvcKey}";

    public static bool ContainsHelmExpression(this string value)
        => ExpressionPattern().IsMatch(value);

    public static bool ContainsHelmValuesExpression(this string value)
        => ExpressionPattern().IsMatch(value)
        && value.Contains($"{ValuesSegment}.", StringComparison.Ordinal);

    public static bool ContainsHelmValuesSecretExpression(this string value)
        => ExpressionPattern().IsMatch(value)
        && value.Contains($"{ValuesSegment}.{SecretsKey}.", StringComparison.Ordinal);

    public static bool ContainsHelmFlowControlExpression(this string value)
        => HelmFlowControlExpressionPattern().IsMatch(value);

    /// <summary>
    /// Evaluates a string as a Helm template and quotes the complete result as a YAML scalar.
    /// </summary>
    public static string ToQuotedHelmTemplateExpression(this string value)
        => QuotedTemplateExpressionPattern().IsMatch(value)
            ? value
            : $"{StartDelimiter} tpl {ToGoStringLiteral(value)} . {PipelineDelimiter} quote {EndDelimiter}";

    private static string ToGoStringLiteral(string value)
    {
        // JSON emits supplementary characters as UTF-16 surrogate escapes, e.g.
        // "\uD83D\uDE80". Go rejects those escapes; preserve Unicode as UTF-8 instead.
        // https://go.dev/ref/spec#String_literals
        var builder = new StringBuilder(value.Length + 2).Append('"');
        foreach (var ch in value)
        {
            var escaped = ch switch
            {
                '"' => "\\\"",
                '\\' => "\\\\",
                '\n' => "\\n",
                '\r' => "\\r",
                '\t' => "\\t",
                _ => null
            };
            if (escaped is not null)
            {
                builder.Append(escaped);
            }
            else if (char.IsControl(ch) || ch is '\u2028' or '\u2029' or '\uFEFF')
            {
                builder.Append("\\u").Append(((int)ch).ToString("x4", CultureInfo.InvariantCulture));
            }
            else
            {
                builder.Append(ch);
            }
        }

        return builder.Append('"').ToString();
    }

    public static (bool, ScalarStyle?) ShouldDoubleQuoteString(string value)
    {
        // Flow control expressions and generated `tpl ... | quote` wrappers must be rendered
        // as plain YAML so Helm can evaluate them before the rendered output is parsed as YAML.
        // This check runs first because if/else blocks contain multiple {{ }} pairs and won't
        // match ScalarExpressionPattern.
        if (HelmFlowControlPattern().IsMatch(value) ||
            QuotedTemplateExpressionPattern().IsMatch(value))
        {
            return (false, ScalarStyle.ForcePlain);
        }

        if (!ScalarExpressionPattern().IsMatch(value))
        {
            return (true, null);
        }

        // Scalar Helm expressions that contain type conversions (| int, | float64, etc.)
        // must be rendered as plain (unquoted) YAML so that Helm can process them as
        // template expressions without YAML escaping interference.
        if (EndWithNonStringTypePattern().IsMatch(value))
        {
            return (false, ScalarStyle.ForcePlain);
        }

        return (true, null);
    }

    /// <summary>
    /// Preserves numeric Helm conversions while ensuring the rendered value is written as a string.
    /// </summary>
    public static string EnsureStringOutput(this string value)
    {
        return EndWithNonStringTypePattern().Replace(value, match =>
        {
            var endDelimiterIndex = match.Value.LastIndexOf(EndDelimiter, StringComparison.Ordinal);

            return endDelimiterIndex >= 0
                ? $"{match.Value[..endDelimiterIndex].TrimEnd()} {PipelineDelimiter} toString {EndDelimiter}"
                : match.Value;
        });
    }

    [GeneratedRegex(@"\A[\p{L}_][\p{L}\p{Nd}_]*\z")]
    private static partial Regex GoIdentifierPattern();

    [GeneratedRegex(@"\A[-+]?(?:[0-9]+(?:\.[0-9]*)?(?:[eE][-+]?[0-9]+)?|\.[0-9]+(?:[eE][-+]?[0-9]+)?|0[xX][0-9a-fA-F]+|0[bB][01]+|0[oO][0-7]+)\z")]
    private static partial Regex HelmNumericScalarPattern();

    [GeneratedRegex(@"\A[0-9]{4}-[0-9]{1,2}-[0-9]{1,2}(?:\z|[Tt ].*)")]
    private static partial Regex HelmTimestampScalarPattern();

    [GeneratedRegex(@"^\{\{\s*if\b")]
    internal static partial Regex HelmFlowControlPattern();

    [GeneratedRegex(@"\{\{\s*if\b")]
    private static partial Regex HelmFlowControlExpressionPattern();

    [GeneratedRegex(@"^\{\{\s*tpl\b.*\|\s*quote\s*\}\}$")]
    private static partial Regex QuotedTemplateExpressionPattern();

    [GeneratedRegex(@"\{\{[^}]*\|\s*(int|int64|float64)\s*\}\}")]
    internal static partial Regex EndWithNonStringTypePattern();

    [GeneratedRegex(@"((?<=^\{\{\s*)(?:[^{}]+?)(?=(?:\}\}$)))")]
    internal static partial Regex ScalarExpressionPattern();

    [GeneratedRegex(@"((?<=\{\{\s*)(?:[^{}]+?)(?=(?:\}\})))")]
    internal static partial Regex ExpressionPattern();

}
