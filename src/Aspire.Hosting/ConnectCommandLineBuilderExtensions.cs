// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics.CodeAnalysis;
using Aspire.Hosting.ApplicationModel;

namespace Aspire.Hosting;

/// <summary>
/// Provides methods for describing how to reach a resource with its own client.
/// </summary>
public static class ConnectCommandLineBuilderExtensions
{
    /// <summary>
    /// Describes the shell command line that reaches the resource with its own client. Repeated calls replace it.
    /// </summary>
    /// <typeparam name="T">The resource type.</typeparam>
    /// <param name="builder">The resource builder.</param>
    /// <param name="tool">The name of the client tool the command runs, such as <c>psql</c>.</param>
    /// <param name="location">
    /// Where the command runs. For <see cref="ConnectCommandLineLocation.Container"/>, <paramref name="command"/> is a shell
    /// script that runs in the resource's container. For <see cref="ConnectCommandLineLocation.Host"/>, it is a host
    /// command line. Either way, tooling shows a POSIX <c>sh</c> command line, so write host commands in POSIX shell
    /// syntax; on Windows, users run them from a POSIX shell such as Git Bash or WSL.
    /// </param>
    /// <param name="command">
    /// The command, ending where the client's own arguments go. It is displayed by tooling, so it can reference only
    /// literal text and the resource's own endpoint values, never secrets. Read credentials from the container's environment
    /// variables instead.
    /// </param>
    /// <param name="append">
    /// A description of what to append to the command, such as <c>-c '&lt;sql&gt;'</c>. It is displayed by tooling, so it
    /// must not contain secrets.
    /// </param>
    /// <param name="note">An optional note about using the command. It is displayed by tooling, so it must not contain secrets.</param>
    /// <returns>The resource builder.</returns>
    /// <remarks>
    /// This is not a resource command such as those added with <c>WithCommand</c>: the AppHost never runs it. Tooling
    /// shows the command line for a user or agent to run with the resource's own client.
    /// The resolved command appears as the <c>connect</c> entry of the resource in <c>aspire describe --format json</c>,
    /// in the Aspire MCP server's resource listing, and in the resource data of <c>aspire export</c> archives. A container
    /// command runs with <c>sh -c</c> in the resource's container through the configured container runtime, and arguments
    /// appended by the caller are forwarded to it.
    /// The command, append, and note are shown verbatim, so treat them as public. As a safeguard, the command is not shown
    /// when any of them contains the value of a resolved secret parameter. The safeguard only recognizes values of
    /// parameters marked secret: a credential written as literal text, or any other sensitive value, is shown as is.
    /// This matches how environment variable values are redacted.
    /// The safeguard cannot look inside a command substitution (<c>$(...)</c> or backticks), <c>${...}</c>, a
    /// here-document, a process substitution, or <c>$'...'</c> and <c>$"..."</c> quoting. When the AppHost has any resolved
    /// secret parameter, a command that uses one of them where a shell would interpret it is not shown. Use plain
    /// variable references such as <c>"$DB_PASSWORD"</c> instead.
    /// </remarks>
    /// <example>
    /// <code>
    /// var nats = builder.AddContainer("nats", "nats")
    ///     .WithEndpoint(targetPort: 4222, name: "tcp");
    ///
    /// nats.WithConnectCommandLine(
    ///     "nats",
    ///     ConnectCommandLineLocation.Host,
    ///     ReferenceExpression.Create($"nats --server nats://localhost:{nats.GetEndpoint("tcp").Property(EndpointProperty.Port)}"),
    ///     append: "&lt;command&gt;, for example server info");
    /// </code>
    /// </example>
    [Experimental("ASPIRECONNECT001", UrlFormat = "https://aka.ms/aspire/diagnostics/{0}")]
    [AspireExport]
    public static IResourceBuilder<T> WithConnectCommandLine<T>(
        this IResourceBuilder<T> builder,
        string tool,
        ConnectCommandLineLocation location,
        ReferenceExpression command,
        string? append = null,
        string? note = null) where T : IResource
    {
        ArgumentNullException.ThrowIfNull(builder);

        return builder.WithAnnotation(new ConnectCommandLineAnnotation(tool, location, command)
        {
            Append = append,
            Note = note
        }, ResourceAnnotationMutationBehavior.Replace);
    }
}
