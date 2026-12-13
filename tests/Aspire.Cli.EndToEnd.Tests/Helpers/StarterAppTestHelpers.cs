// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Xunit;

namespace Aspire.Cli.EndToEnd.Tests.Helpers;

/// <summary>
/// Edits the files of an app created from the starter template.
/// </summary>
internal static class StarterAppTestHelpers
{
    /// <summary>
    /// Runs two replicas of the starter template's <c>apiservice</c>.
    /// </summary>
    /// <param name="appHostDirectory">The directory of the AppHost project.</param>
    internal static void AddApiServiceReplicas(string appHostDirectory)
    {
        // The first health check in the template's AppHost belongs to apiservice and the second to webfrontend. Clear the
        // fixed target ports so DCP can assign unique ports to each replica.
        ReplaceFirst(
            Path.Combine(appHostDirectory, "AppHost.cs"),
            ".WithHttpHealthCheck(\"/health\");",
            """
            .WithHttpHealthCheck("/health")
                .WithReplicas(2)
                .WithEndpoint("http", e => e.TargetPort = null, createIfNotExists: false)
                .WithEndpoint("https", e => e.TargetPort = null, createIfNotExists: false);
            """);
    }

    /// <summary>
    /// Replaces the first occurrence of a text in a file, and fails the test when the template no longer contains it.
    /// </summary>
    internal static void ReplaceFirst(string path, string oldText, string newText)
    {
        var content = File.ReadAllText(path);
        var index = content.IndexOf(oldText, StringComparison.Ordinal);
        Assert.True(index >= 0, $"'{oldText}' was not found in '{path}'.");
        File.WriteAllText(path, content[..index] + newText + content[(index + oldText.Length)..]);
    }
}
