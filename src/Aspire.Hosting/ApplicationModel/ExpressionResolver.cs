// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using Aspire.Hosting.Utils;

namespace Aspire.Hosting.ApplicationModel;

internal static class ExpressionResolver
{
    static async Task<ResolvedValue> EvalExpressionAsync(ReferenceExpression expr, ValueProviderContext context, CancellationToken cancellationToken)
    {
        if (expr.IsConditional)
        {
            var conditionResult = await ResolveInternalAsync(expr.Condition!, context, cancellationToken).ConfigureAwait(false);
            var branch = string.Equals(conditionResult.Value, expr.MatchValue, StringComparison.OrdinalIgnoreCase) ? expr.WhenTrue! : expr.WhenFalse!;
            return await EvalExpressionAsync(branch, context, cancellationToken).ConfigureAwait(false);
        }

        // This logic is similar to ReferenceExpression.GetValueAsync, except that we recurse on
        // our own resolver method
        var results = await ConcurrentValueResolver.ResolveAllAsync(
            expr.ValueProviders.Count,
            ResolveFormattedValueAsync,
            cancellationToken).ConfigureAwait(false);
        var args = new object?[results.Length];
        var isSensitive = false;

        for (var i = 0; i < results.Length; i++)
        {
            var result = results[i];
            args[i] = result.Value;
            isSensitive |= result.IsSensitive;
        }

        // Identically to ReferenceExpression.GetValueAsync, we return null if the format is empty
        var value = expr.Format.Length == 0 ? null : string.Format(CultureInfo.InvariantCulture, expr.Format, args);

        return new ResolvedValue(value, isSensitive);

        async ValueTask<(string? Value, bool IsSensitive)> ResolveFormattedValueAsync(int index, CancellationToken ct)
        {
            var result = await ResolveInternalAsync(expr.ValueProviders[index], context, ct).ConfigureAwait(false);
            var formatted = result.Value is { } text && expr.StringFormats[index] is { } format
                ? FormattingHelpers.FormatValue(text, format)
                : result.Value;

            return (formatted, result.IsSensitive);
        }
    }

    static async Task<ResolvedValue> EvalValueProvider(IValueProvider vp, ValueProviderContext context, CancellationToken cancellationToken)
    {
        var value = await vp.GetValueAsync(context, cancellationToken).ConfigureAwait(false);
        if (vp is ParameterResource pr)
        {
            return new ResolvedValue(value, pr.Secret);
        }
        return new ResolvedValue(value, false);
    }

    static async Task<ResolvedValue> ResolveConnectionStringReferenceAsync(ConnectionStringReference cs, ValueProviderContext context, CancellationToken cancellationToken)
    {
        // We are substituting our own logic for ConnectionStringReference's GetValueAsync so nested parameter waits
        // and secrets are tracked. The reference's expression is the selected projection's expression unless the
        // reference selects another connection-string value. ConnectionStringReference#GetValueAsync throws if the
        // connection string is not optional but is not present, so we need to do the same here.
        var value = await EvalExpressionAsync(cs.ConnectionStringExpression, context, cancellationToken).ConfigureAwait(false);

        // Throw if the connection string is required but not present
        if (string.IsNullOrEmpty(value.Value) && !cs.Optional)
        {
            cs.ThrowConnectionStringUnavailableException();
        }

        return value;
    }

    /// <summary>
    /// Resolve an expression. When it is being used from inside a container, endpoints may be evaluated (either in a container-to-container or container-to-exe communication).
    /// </summary>
    static async ValueTask<ResolvedValue> ResolveInternalAsync(IValueProvider value, ValueProviderContext context, CancellationToken cancellationToken)
    {
        context = context.EnterResolution(value);
        return value switch
        {
            ConnectionStringReference cs => await ResolveConnectionStringReferenceAsync(cs, context, cancellationToken).ConfigureAwait(false),
            // A resource nested directly in an expression uses the same projection-aware selection as a reference.
            IResourceWithConnectionString cs and not ConnectionStringParameterResource =>
                await EvalExpressionAsync(cs.GetConnectionStringExpression(), context, cancellationToken).ConfigureAwait(false),
            ReferenceExpression ex => await EvalExpressionAsync(ex, context, cancellationToken).ConfigureAwait(false),
            _ => await EvalValueProvider(value, context, cancellationToken).ConfigureAwait(false)
        };
    }

    internal static ValueTask<ResolvedValue> ResolveAsync(IValueProvider valueProvider, ValueProviderContext context, CancellationToken cancellationToken)
    {
        return ResolveInternalAsync(valueProvider, context, cancellationToken);
    }
}

internal record ResolvedValue(string? Value, bool IsSensitive);
