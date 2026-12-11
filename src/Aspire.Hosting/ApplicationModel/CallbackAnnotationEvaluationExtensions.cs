// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using IArgCallbackAnnotation = Aspire.Hosting.ApplicationModel.ICallbackResourceAnnotation<Aspire.Hosting.ApplicationModel.CommandLineArgsCallbackContext, System.Collections.Generic.IList<object>>;
using IEnvCallbackAnnotation = Aspire.Hosting.ApplicationModel.ICallbackResourceAnnotation<Aspire.Hosting.ApplicationModel.EnvironmentCallbackContext, System.Collections.Generic.Dictionary<string, object>>;

namespace Aspire.Hosting.ApplicationModel;

/// <summary>
/// Evaluates cached environment and argument callbacks so that every callback in a pass shares one collection.
/// </summary>
/// <remarks>
/// <para>
/// The callbacks of a resource run in annotation order against one shared dictionary (or argument list), and a callback
/// can keep a reference to that collection and read it later. For example, a value provider can decide its value from
/// variables that later callbacks add. That only works when every callback in the pass works on the same collection.
/// </para>
/// <para>
/// A callback's result is cached until the resource restarts, and a cached callback returns its earlier result without
/// running. After each evaluation the shared collection is therefore replaced with the callback's result, so the values of
/// a cached callback are visible to the callbacks that follow it. For a callback that ran, the result is a copy of the
/// shared collection, so the replacement leaves it unchanged.
/// </para>
/// </remarks>
internal static class CallbackAnnotationEvaluationExtensions
{
    public static async Task EvaluateOnceIntoContextAsync(this IEnvCallbackAnnotation annotation, EnvironmentCallbackContext context)
    {
        var result = await annotation.EvaluateOnceAsync(context).ConfigureAwait(false);
        var shared = context.EnvironmentVariables;
        if (ReferenceEquals(result, shared))
        {
            return;
        }

        shared.Clear();
        foreach (var (name, value) in result)
        {
            shared[name] = value;
        }
    }

    public static async Task EvaluateOnceIntoContextAsync(this IArgCallbackAnnotation annotation, CommandLineArgsCallbackContext context)
    {
        var result = await annotation.EvaluateOnceAsync(context).ConfigureAwait(false);
        var shared = context.Args;
        if (ReferenceEquals(result, shared))
        {
            return;
        }

        shared.Clear();
        foreach (var arg in result)
        {
            shared.Add(arg);
        }
    }
}
