// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIRECONNECT001 // Integrations declare their default connect command.

using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Aspire.Hosting.ApplicationModel;

namespace Aspire.Hosting;

internal static partial class IntegrationConnectCommandLine
{
    // Tracks the connect command each integration declared, so that later integration updates (for example when TLS
    // is enabled at BeforeStartEvent) can refresh it without replacing a command the app declared with
    // WithConnectCommandLine. Weak keys keep the table from extending resource lifetimes.
    private static readonly ConditionalWeakTable<IResource, ConnectCommandLineAnnotation> s_defaults = new();

    /// <summary>
    /// Declares or refreshes the integration's default connect command, unless the app declared its own or removed the
    /// default.
    /// </summary>
    internal static IResourceBuilder<T> WithDefaultConnectCommandLine<T>(
        this IResourceBuilder<T> builder,
        string tool,
        ConnectCommandLineLocation location,
        ReferenceExpression command,
        string? append = null,
        string? note = null) where T : IResource
    {
        var resource = builder.Resource;
        resource.TryGetLastAnnotation<ConnectCommandLineAnnotation>(out var current);
        s_defaults.TryGetValue(resource, out var integrationDefault);

        // Both are null on the first declaration, and the same instance while the integration's default is in place.
        // Otherwise the app declared its own command, or removed the default so that tooling does not show one.
        if (!ReferenceEquals(current, integrationDefault))
        {
            return builder;
        }

        var annotation = new ConnectCommandLineAnnotation(tool, location, command)
        {
            Append = append,
            Note = note
        };
        s_defaults.AddOrUpdate(resource, annotation);

        return builder.WithAnnotation(annotation, ResourceAnnotationMutationBehavior.Replace);
    }

    /// <summary>
    /// Quotes a value for a POSIX shell only when it contains characters the shell would interpret, so that literal text
    /// an integration writes into a connect command, such as a configurable client path, stays one word.
    /// </summary>
    /// <remarks>
    /// <c>/opt/mssql-tools18/bin/sqlcmd</c> is returned unchanged, and <c>/opt/my tools/sqlcmd</c> becomes
    /// <c>'/opt/my tools/sqlcmd'</c>. Inside single quotes nothing is special except the quote itself, which is written
    /// as <c>'\''</c>. See https://pubs.opengroup.org/onlinepubs/9799919799/utilities/V3_chap02.html#tag_19_02_02.
    /// </remarks>
    internal static string QuoteForShell(string value)
        => ShellSafeWordRegex().IsMatch(value) ? value : $"'{value.Replace("'", "'\\''", StringComparison.Ordinal)}'";

    // \z, not $: in .NET, $ also matches before a final "\n", which would leave a value ending in a newline unquoted
    // and split the script into two commands.
    // See https://learn.microsoft.com/dotnet/standard/base-types/anchors-in-regular-expressions.
    [GeneratedRegex(@"^[A-Za-z0-9_./-]+\z")]
    private static partial Regex ShellSafeWordRegex();
}
