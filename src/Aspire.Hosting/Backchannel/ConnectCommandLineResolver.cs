// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIRECONNECT001 // Snapshot publishing consumes the experimental connect command annotation.

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Aspire.Hosting.ApplicationModel;
using Aspire.Dashboard.Model;
using Aspire.Hosting.Utils;
using Aspire.Shared;
using Microsoft.Extensions.Logging;

namespace Aspire.Hosting.Backchannel;

/// <summary>
/// Resolves a resource's <see cref="ConnectCommandLineAnnotation"/> into the command shown by tooling.
/// </summary>
internal static partial class ConnectCommandLineResolver
{
    // The container ID is written unquoted into a host command line. Runtimes report IDs such as 64 hex characters,
    // but the value comes from the runtime through DCP, so reject anything a shell would interpret rather than trust
    // its format. \z, not $: in .NET, $ also matches before a final "\n", so "db\n" would pass and the newline
    // would end the printed `docker exec` line, running the rest of the command on the host.
    // See https://learn.microsoft.com/dotnet/standard/base-types/anchors-in-regular-expressions.
    [GeneratedRegex(@"^[a-zA-Z0-9][a-zA-Z0-9_.-]+\z")]
    private static partial Regex ContainerIdRegex();

    // Endpoint values (hosts, ports, URLs) are written unquoted into a shell command line, and for container commands
    // the inner `sh -c` parses the script again. Allocated values come from the AppHost, which can set any host text,
    // so a value such as "localhost$(id)" would run a command substitution instead of naming a host. Accept only
    // characters that hosts, IP literals, ports, and scheme://host:port URLs use, none of which a POSIX shell
    // interprets unquoted. Square brackets are excluded: they are glob characters, so an unquoted "[::1]" expands to
    // "1" when a file named "1" or ":" exists in the working directory, and the command would reach another host.
    // The brackets an IPv6 URL needs are added by FormatEndpointValue, quoted for where the value sits in the command.
    // See https://pubs.opengroup.org/onlinepubs/9799919799/utilities/V3_chap02.html#tag_19_14.
    // A leading "-" is rejected: no host (RFC 1123), port, or URL starts with one, and a client would read such a value
    // as an option rather than as the host it is meant to name.
    // \z rather than $, which also matches before a final "\n".
    [GeneratedRegex(@"^[A-Za-z0-9._:/][A-Za-z0-9._:/-]*\z")]
    private static partial Regex ShellSafeEndpointValueRegex();

    private static readonly ResourceNameComparer s_resourceNameComparer = new();

    /// <summary>
    /// Resolves the connect command for a resource, or returns <see langword="null"/> when the resource has none or it
    /// cannot be resolved without blocking (for example, before its endpoints are allocated or its container runs).
    /// </summary>
    /// <param name="resource">The resource.</param>
    /// <param name="snapshot">
    /// The resource instance's current snapshot. Container commands target the container ID it reports while running.
    /// </param>
    /// <param name="containerRuntime">
    /// The container runtime command orchestration selected, such as <c>docker</c> or <c>podman</c>, or
    /// <see langword="null"/> when it is not known yet.
    /// </param>
    /// <param name="logger">The logger.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    public static async Task<ResourceSnapshotConnect?> ResolveAsync(
        IResource resource,
        CustomResourceSnapshot snapshot,
        string? containerRuntime,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        if (!resource.TryGetLastAnnotation<ConnectCommandLineAnnotation>(out var annotation))
        {
            return null;
        }

        string? containerId = null;
        string? runtime = null;
        if (annotation.Location == ConnectCommandLineLocation.Container)
        {
            // A container command needs a container to run in. Resources such as Azure services that only run as a
            // container when emulated have no container otherwise.
            if (!resource.IsContainer())
            {
                return null;
            }

            // Target the running container by its runtime ID, as the REPL command does, never by the name Aspire
            // intends to give it: before Aspire creates the container, or after it stops, that name can belong to an
            // unrelated container, and the command would reach it. The ID also follows restarts, because the
            // resource publishes a new snapshot with the new ID.
            if (snapshot.State?.Text != KnownResourceStates.Running ||
                snapshot.Properties.FirstOrDefault(p => p.Name == KnownProperties.Container.Id)?.Value is not string { Length: > 0 } id)
            {
                logger.LogDebug("Connect command for resource '{ResourceName}' is not shown: the container is not running.", resource.Name);
                return null;
            }

            if (!ContainerIdRegex().IsMatch(id))
            {
                logger.LogDebug("Connect command for resource '{ResourceName}' is not shown: container ID '{ContainerId}' contains characters a shell would interpret.", resource.Name, id);
                return null;
            }

            // The runtime name becomes the executable of a `{runtime} exec -i` command line. Only the built-in
            // runtimes are known to be on PATH under that name and to accept Docker-compatible `exec` syntax; a custom
            // runtime guarantees neither, so omit the entry. DCP reports the name it was configured with, whose case
            // follows ASPIRE_CONTAINER_RUNTIME, so compare it lowercased.
            runtime = containerRuntime?.ToLowerInvariant();
            if (runtime is not (KnownContainerRuntimes.Docker or KnownContainerRuntimes.Podman or KnownContainerRuntimes.Wslc))
            {
                logger.LogDebug("Connect command for resource '{ResourceName}' is not shown: container runtime '{Runtime}' is not known yet or is not a built-in runtime.", resource.Name, containerRuntime);
                return null;
            }

            containerId = id;
        }

        // The command is displayed by tooling. Only endpoint values and literals are allowed so that a parameter,
        // connection string, or other value provider can never put a secret into it. Endpoint values must already be
        // allocated: resolving an unallocated endpoint waits for allocation, which would stall snapshot streaming.
        // Validation runs inside the exception boundary because a faulted allocation rethrows when it is inspected;
        // the optional entry is omitted rather than failing the whole snapshot.
        string? command;
        try
        {
            if (!CanResolveWithoutSecrets(annotation.Command, resource, out var reason))
            {
                logger.LogDebug("Connect command for resource '{ResourceName}' is not shown: {Reason}", resource.Name, reason);
                return null;
            }

            var context = new ValueProviderContext { Network = KnownNetworkIdentifiers.LocalhostNetwork };
            // Both a host command line and an in-container script start outside any quotes. FormatContainerCommand
            // quotes the rendered script for the host shell afterwards, and the container's `sh -c` parses it as rendered.
            (command, var unsafeValue) = await RenderAsync(annotation.Command, ShellScanState.CommandStart, context, cancellationToken).ConfigureAwait(false);
            if (unsafeValue is not null)
            {
                logger.LogDebug("Connect command for resource '{ResourceName}' is not shown: endpoint value '{Value}' cannot be written safely at its position in the command.", resource.Name, unsafeValue);
                return null;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // A cancellation that did not come from this request's token belongs to a value the command depends on,
            // not to this caller, so it only makes the optional entry unavailable.
            logger.LogDebug(ex, "Connect command for resource '{ResourceName}' could not be resolved.", resource.Name);
            return null;
        }

        if (string.IsNullOrWhiteSpace(command))
        {
            return null;
        }

        string runs;
        if (containerId is not null && runtime is not null)
        {
            command = FormatContainerCommand(runtime, containerId, command);
            runs = ResourceSnapshotConnect.RunsInContainer;
        }
        else
        {
            runs = ResourceSnapshotConnect.RunsOnHost;
        }

        return new ResourceSnapshotConnect
        {
            Command = command,
            Runs = runs,
            Tool = annotation.Tool,
            Append = annotation.Append,
            Note = annotation.Note
        };
    }

    /// <summary>
    /// Wraps an in-container script so that it runs with the container's environment and forwards appended arguments.
    /// </summary>
    /// <remarks>
    /// For the script <c>exec redis-cli -p 6379</c> in the container with ID <c>3f9c2a6b1d4e</c> this produces:
    /// <code>docker exec -i 3f9c2a6b1d4e sh -c 'exec redis-cli -p 6379 "$@"' sh</code>
    /// <c>sh -c</c> binds the arguments after the script to <c>$0</c>, <c>$1</c>, ..., so the trailing <c>sh</c> fills
    /// <c>$0</c> and arguments appended by the caller reach the client through <c>"$@"</c>. The script is single-quoted
    /// for the host shell, so embedded single quotes are written as <c>'\''</c>.
    /// See https://pubs.opengroup.org/onlinepubs/9799919799/utilities/sh.html.
    /// </remarks>
    internal static string FormatContainerCommand(string runtime, string containerId, string script)
    {
        var quotedScript = EscapeForSingleQuotedShellString(script);

        // -i forwards stdin so interactive clients stay open and piped input (for example a SQL script read with
        // psql -f -) reaches the client. -t is deliberately omitted: a TTY fails when stdin is not a terminal, as in
        // agent pipelines, and translates output line endings to CRLF.
        // Docker, Podman and WSLc all accept `exec -i <container> <command> [args...]`.
        // See https://docs.docker.com/reference/cli/docker/container/exec/,
        // https://docs.podman.io/en/latest/markdown/podman-exec.1.html and, for WSLc, which documents no options
        // for exec yet, the argument list in
        // https://github.com/microsoft/WSL/blob/master/src/windows/wslc/commands/ContainerExecCommand.cpp.
        return $"{runtime} exec -i {containerId} sh -c '{quotedScript} \"$@\"' sh";
    }

    /// <summary>
    /// Applies a POSIX shell's quote removal to <paramref name="value"/>: drops the quotes that delimit single- and
    /// double-quoted text and the backslashes that escape a character, keeping the characters they protect.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>--password 's3'\''cret' "x\"y" a\ b</c> becomes <c>--password s3'cret x"y a b</c>. Inside double quotes a
    /// backslash escapes only <c>$</c>, a backtick, <c>"</c> and <c>\</c>, and is otherwise kept. A backslash followed by a
    /// newline, outside single quotes, is a line continuation and both characters are removed, so <c>s3\</c>, a newline,
    /// and <c>cret</c> become <c>s3cret</c>. See https://pubs.opengroup.org/onlinepubs/9799919799/utilities/V3_chap02.html#tag_19_02.
    /// </para>
    /// <para>
    /// The quote state comes from <see cref="ShellScanState"/>, the scanner that places endpoint values, so both follow
    /// the same rules. In particular, a comment is kept as is and its quotes do not count: in
    /// <c># client's tool</c>, a newline, and <c>exec client s3\'cret</c>, the apostrophe in the comment opens no quote
    /// and the result ends with <c>s3'cret</c>.
    /// </para>
    /// <para>
    /// Text after <c>$(</c>, <c>${</c>, a backtick or <c>&lt;&lt;</c> is parsed in a context of its own, which the scanner
    /// does not model, so the method returns <see langword="null"/> there rather than a result that could miss a secret.
    /// It is used to recognize a secret written in quoted form, so the whole line is processed as one string.
    /// </para>
    /// </remarks>
    /// <returns>The text after quote removal, or <see langword="null"/> when it contains syntax the scanner does not model.</returns>
    internal static string? RemoveShellQuotes(string value)
    {
        var builder = new StringBuilder(value.Length);
        var state = ShellScanState.CommandStart;
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            var keep = state switch
            {
                // The character a backslash escapes is kept; a backslash-newline is removed entirely.
                { Escaped: true } => c != '\n',
                { Quote: ShellQuoteState.Comment } => true,
                { Quote: ShellQuoteState.SingleQuoted } => c != '\'',
                { Quote: ShellQuoteState.DoubleQuoted } => c switch
                {
                    '"' => false,
                    '\\' => i + 1 >= value.Length || value[i + 1] is not ('$' or '`' or '"' or '\\' or '\n'),
                    _ => true
                },
                _ => c is not ('\\' or '\'' or '"')
            };

            if (keep)
            {
                builder.Append(c);
            }

            state = state.Advance(c);
            if (state.Quote == ShellQuoteState.Unknown)
            {
                return null;
            }
        }

        return builder.ToString();
    }

    /// <summary>
    /// Escapes text for use inside a single-quoted POSIX shell string by writing each <c>'</c> as <c>'\''</c>.
    /// </summary>
    internal static string EscapeForSingleQuotedShellString(string value)
        => value.Replace("'", "'\\''", StringComparison.Ordinal);

    /// <summary>
    /// Renders a command, or returns the first endpoint value that cannot be written safely into a shell command line as
    /// <c>UnsafeValue</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// An endpoint can be reallocated at any time, so each value is read once and the string that was checked is the
    /// string that is written. Checking the values and then calling <see cref="ReferenceExpression.GetValueAsync(ValueProviderContext, CancellationToken)"/>
    /// would read them again and could write a value that was never checked.
    /// </para>
    /// <para>
    /// Runs after <see cref="CanResolveWithoutSecrets"/>, so the expression contains only built-in reference
    /// expressions and the resource's own allocated endpoints, and resolving them does not wait. Keep the formatting in
    /// step with <see cref="ReferenceExpression.GetValueAsync(ValueProviderContext, CancellationToken)"/>.
    /// </para>
    /// </remarks>
    /// <param name="valueProvider">The expression or endpoint value to render.</param>
    /// <param name="state">
    /// The shell's parsing state where the value is written, which decides how IPv6 brackets are written. It follows
    /// every character written before the value, including text that earlier nested expressions rendered.
    /// </param>
    /// <param name="context">The value provider context.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    private static async Task<(string? Value, string? UnsafeValue)> RenderAsync(IValueProvider valueProvider, ShellScanState state, ValueProviderContext context, CancellationToken cancellationToken)
    {
        if (valueProvider is not ReferenceExpression expression)
        {
            var endpointValue = await valueProvider.GetValueAsync(context, cancellationToken).ConfigureAwait(false);
            if (endpointValue is null)
            {
                return (null, null);
            }

            var property = valueProvider is EndpointReferenceExpression endpointExpression ? endpointExpression.Property : EndpointProperty.Url;
            return FormatEndpointValue(endpointValue, property, state.Quote) is { } formatted ? (formatted, null) : (null, endpointValue);
        }

        if (expression.IsConditional)
        {
            // The condition only selects a branch and is never written into the command, so its value is not checked.
            var condition = await expression.Condition!.GetValueAsync(context, cancellationToken).ConfigureAwait(false);
            var branch = string.Equals(condition, expression.MatchValue, StringComparison.OrdinalIgnoreCase) ? expression.WhenTrue! : expression.WhenFalse!;
            return await RenderAsync(branch, state, context, cancellationToken).ConfigureAwait(false);
        }

        var format = expression.Format;
        if (format.Length == 0)
        {
            return (null, null);
        }

        // Expand the composite format as string.Format does, tracking the shell state over every character written.
        // Literal braces are doubled ("{{" and "}}") and placeholders are written "{0}" by ReferenceExpressionBuilder.
        // A nested expression or a value can open or close quotes for the text after it, so the state is advanced over
        // what each placeholder rendered too, not only over this format's literal text.
        var builder = new StringBuilder();
        for (var i = 0; i < format.Length; i++)
        {
            var c = format[i];
            if (c is '{' && (i + 1 >= format.Length || format[i + 1] != '{'))
            {
                var end = format.IndexOf('}', i);
                // A string rather than a span: the span could not be kept across the await below.
                var spec = format[(i + 1)..end];
                var indexEnd = spec.IndexOfAny([',', ':']);
                var index = int.Parse(indexEnd < 0 ? spec : spec[..indexEnd], NumberStyles.None, CultureInfo.InvariantCulture);
                i = end;

                // A string format such as "uri" percent-encodes the value, brackets included, so no shell escape may be
                // added before it: render the value as if it were quoted, which writes plain brackets.
                var stringFormat = expression.StringFormats[index];
                var (value, unsafeValue) = await RenderAsync(
                    expression.ValueProviders[index],
                    stringFormat is null ? state : new ShellScanState(ShellQuoteState.DoubleQuoted),
                    context,
                    cancellationToken).ConfigureAwait(false);
                if (unsafeValue is not null)
                {
                    return (null, unsafeValue);
                }

                var text = value is not null && stringFormat is not null ? FormattingHelpers.FormatValue(value, stringFormat) : value ?? string.Empty;
                if (indexEnd >= 0)
                {
                    // Alignment or a format specifier, which ReferenceExpressionBuilder does not write; apply it as
                    // string.Format would.
                    text = string.Format(CultureInfo.InvariantCulture, $"{{0{spec[indexEnd..]}}}", text);
                }

                builder.Append(text);
                state = state.Advance(text);
                continue;
            }

            if (c is '{' or '}' && i + 1 < format.Length && format[i + 1] == c)
            {
                i++;
            }

            builder.Append(c);
            state = state.Advance(c);
        }

        return (builder.ToString(), null);
    }

    /// <summary>
    /// Formats an endpoint value for the shell, or returns <see langword="null"/> when it cannot be written safely.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Aspire writes an allocated IPv6 address without brackets, so the URL of an endpoint on <c>::1</c> is
    /// <c>http://::1:18080</c>, which clients such as curl reject. A URL needs the address in brackets:
    /// <c>http://[::1]:18080</c> (see https://www.rfc-editor.org/rfc/rfc3986#section-3.2.2). The same applies to the
    /// <c>host:port</c> form. An address configured with brackets keeps them.
    /// </para>
    /// <para>
    /// Square brackets are glob characters, so where the value is unquoted in the command they are escaped as
    /// <c>http://\[::1\]:18080</c>. Inside single or double quotes the shell does not glob, and a backslash there would
    /// stay in the URL, so the brackets are written plainly. Choosing by position, rather than adding quotes around the
    /// value, keeps the result runnable when the command already quotes the value, as the Azurite connection string
    /// does: quotes added inside quotes would end them and leave the brackets unquoted.
    /// </para>
    /// <para>
    /// Where the scanner cannot tell how the shell parses the position (<see cref="ShellQuoteState.Unknown"/>, for
    /// example inside <c>"$(...)"</c>), an IPv6 value is rejected rather than written with brackets that might glob. Other
    /// endpoint values contain no character a shell interprets, so they are safe at any position.
    /// </para>
    /// </remarks>
    internal static string? FormatEndpointValue(string value, EndpointProperty property, ShellQuoteState quoteState)
    {
        if (property is EndpointProperty.Url or EndpointProperty.HostAndPort &&
            TrySplitIPv6Authority(value, hasScheme: property == EndpointProperty.Url, out var prefix, out var address, out var rest))
        {
            // Everything but the brackets must still be shell safe; the address alone has at least two colons.
            if (!ShellSafeEndpointValueRegex().IsMatch(string.Concat(prefix, address, rest)))
            {
                return null;
            }

            return quoteState switch
            {
                ShellQuoteState.Unquoted => $"{prefix}\\[{address}\\]{rest}",
                ShellQuoteState.SingleQuoted or ShellQuoteState.DoubleQuoted or ShellQuoteState.Comment => $"{prefix}[{address}]{rest}",
                _ => null
            };
        }

        return ShellSafeEndpointValueRegex().IsMatch(value) ? value : null;
    }

    /// <summary>
    /// Splits a URL or <c>host:port</c> value whose host is an IPv6 address into the text before the address, the
    /// address without brackets, and the text after it.
    /// </summary>
    /// <remarks>
    /// Values look like <c>http://::1:18080</c>, <c>::1:18080</c>, <c>http://[::1]:18080</c>, or, for an IPv4 or
    /// named host, <c>http://localhost:18080</c>. Aspire always writes the port after the address, so in an unbracketed
    /// authority the last colon separates the port; an authority with fewer than two colons has no IPv6 address.
    /// </remarks>
    private static bool TrySplitIPv6Authority(string value, bool hasScheme, out string prefix, out string address, out string rest)
    {
        prefix = address = rest = string.Empty;

        var authorityStart = 0;
        if (hasScheme)
        {
            var schemeEnd = value.IndexOf("://", StringComparison.Ordinal);
            if (schemeEnd < 0)
            {
                return false;
            }

            authorityStart = schemeEnd + 3;
        }

        var authorityEnd = value.IndexOf('/', authorityStart);
        var authority = value.AsSpan(authorityStart, (authorityEnd < 0 ? value.Length : authorityEnd) - authorityStart);

        int addressStart, addressEnd, restStart;
        if (authority.StartsWith('['))
        {
            var close = authority.IndexOf(']');
            if (close < 0)
            {
                return false;
            }

            addressStart = authorityStart + 1;
            addressEnd = authorityStart + close;
            restStart = addressEnd + 1;
        }
        else
        {
            var lastColon = authority.LastIndexOf(':');
            if (lastColon < 0 || authority.IndexOf(':') == lastColon)
            {
                return false;
            }

            addressStart = authorityStart;
            addressEnd = authorityStart + lastColon;
            restStart = addressEnd;
        }

        prefix = value[..authorityStart];
        address = value[addressStart..addressEnd];
        rest = value[restStart..];

        // "[name]" is not an IPv6 address; leave it to the shell-safe check, which rejects the brackets.
        return address.Contains(':');
    }

    internal static bool CanResolveWithoutSecrets(object? valueProvider, IResource owner, [NotNullWhen(false)] out string? reason)
    {
        // ReferenceExpression and EndpointReferenceExpression are not sealed. Match the exact built-in types: the
        // command is later rendered by dispatching to each value provider, and a subclass could resolve to something
        // other than the endpoint value validated here, or wait on something else. EndpointReference is sealed.
        switch (valueProvider)
        {
            case ReferenceExpression { IsConditional: true } conditional when conditional.GetType() == typeof(ReferenceExpression):
                return CanResolveWithoutSecrets(conditional.Condition, owner, out reason) &&
                    CanResolveWithoutSecrets(conditional.WhenTrue, owner, out reason) &&
                    CanResolveWithoutSecrets(conditional.WhenFalse, owner, out reason);

            case ReferenceExpression expression when expression.GetType() == typeof(ReferenceExpression):
                foreach (var provider in expression.ValueProviders)
                {
                    if (!CanResolveWithoutSecrets(provider, owner, out reason))
                    {
                        return false;
                    }
                }

                reason = null;
                return true;

            case EndpointReference endpoint:
                return IsOwnEndpoint(endpoint, owner, out reason) && IsAllocated(endpoint, out reason);

            case EndpointReferenceExpression endpointExpression when endpointExpression.GetType() == typeof(EndpointReferenceExpression):
                return IsOwnEndpoint(endpointExpression.Endpoint, owner, out reason) &&
                    IsResolvableProperty(endpointExpression, out reason) &&
                    IsAllocated(endpointExpression.Endpoint, out reason);

            default:
                reason = $"the command references a value of type '{valueProvider?.GetType().Name}'. Connect commands can reference only endpoint values.";
                return false;
        }

        static bool IsOwnEndpoint(EndpointReference endpoint, IResource owner, [NotNullWhen(false)] out string? reason)
        {
            // The command is re-resolved only when its own resource publishes a snapshot. Another resource's endpoint
            // can be allocated or reallocated without that happening, which would leave the command missing or stale
            // in watch streams. Compare by name, as URL and endpoint matching elsewhere in hosting does, because
            // surrogate builders (e.g. Azure emulator containers) wrap the model resource with a different object of
            // the same name.
            if (!s_resourceNameComparer.Equals(endpoint.Resource, owner))
            {
                reason = $"the command references endpoint '{endpoint.EndpointName}' of resource '{endpoint.Resource.Name}'. Connect commands can reference only the resource's own endpoints.";
                return false;
            }

            reason = null;
            return true;
        }

        static bool IsResolvableProperty(EndpointReferenceExpression endpointExpression, [NotNullWhen(false)] out string? reason)
        {
            switch (endpointExpression.Property)
            {
                // A target port that is not fixed resolves to a DCP template such as {{- portForServing "..." -}},
                // which DCP expands only in the specs it renders, never in a command shown by tooling.
                case EndpointProperty.TargetPort when endpointExpression.Endpoint.Exists && endpointExpression.Endpoint.TargetPort is null:
                    reason = $"endpoint '{endpointExpression.Endpoint.EndpointName}' has no fixed target port.";
                    return false;

                // Browser origins wait for URL callbacks to finish even after allocation, which would stall snapshots.
                case EndpointProperty.BrowserOrigins or EndpointProperty.PrimaryBrowserOrigin:
                    reason = $"the command references the '{endpointExpression.Property}' endpoint property, which connect commands do not support.";
                    return false;

                default:
                    reason = null;
                    return true;
            }
        }

        static bool IsAllocated(EndpointReference endpoint, [NotNullWhen(false)] out string? reason)
        {
            // EndpointAnnotation throws for an endpoint the resource does not define.
            if (!endpoint.Exists)
            {
                reason = $"endpoint '{endpoint.EndpointName}' is not defined.";
                return false;
            }

            // Commands are resolved for the localhost network, but a reference bound to another network resolves that
            // network's allocation instead, e.g. a container-network address and port that the host cannot reach.
            // Integrations reference the default endpoint, so a reference bound to any other network is rejected.
            if (endpoint.ContextNetworkID is { } network && network != KnownNetworkIdentifiers.LocalhostNetwork)
            {
                reason = $"endpoint '{endpoint.EndpointName}' is referenced on network '{network.Value}'. Connect commands can reference only localhost endpoint values.";
                return false;
            }

            // Resolving an endpoint that has no allocation on the localhost network waits for one, and
            // EndpointReference.IsAllocated caches a negative result.
            if (!endpoint.EndpointAnnotation.AllAllocatedEndpoints.TryGetAllocatedEndpoint(KnownNetworkIdentifiers.LocalhostNetwork, out _))
            {
                reason = $"endpoint '{endpoint.EndpointName}' is not allocated yet.";
                return false;
            }

            reason = null;
            return true;
        }
    }
}

/// <summary>
/// Whether a position in a POSIX shell command line is inside quotes or a comment.
/// </summary>
internal enum ShellQuoteState
{
    Unquoted,
    SingleQuoted,
    DoubleQuoted,
    Comment,

    /// <summary>
    /// After a construct the scanner does not model, whose text the shell parses in a context of its own: a command
    /// substitution (<c>$(...)</c> or a backtick), a parameter expansion with braces (<c>${...}</c>), or a here-document
    /// (<c>&lt;&lt;</c>). The state stays unknown for the rest of the command.
    /// </summary>
    Unknown
}

/// <summary>
/// Tracks how a POSIX shell parses a command line, one character at a time, so that a value can be written correctly
/// for its position.
/// </summary>
/// <remarks>
/// <para>
/// Follows the shell's quoting rules: a single quote opens or closes a single-quoted string unless inside double
/// quotes, a double quote does the same outside single quotes, and a backslash outside single quotes escapes the next
/// character. See https://pubs.opengroup.org/onlinepubs/9799919799/utilities/V3_chap02.html#tag_19_02.
/// </para>
/// <para>
/// An unquoted <c>#</c> that starts a word starts a comment, which runs to the end of the line, so quotes in it do not
/// count. In <c># resource's client</c> followed by a newline and <c>exec curl '{0}'</c>, placeholder 0 is single-quoted.
/// A <c>#</c> inside a word, as in <c>a#b</c>, is ordinary text. Words are separated by blanks, newlines, and the
/// operator characters <c>; &amp; | ( ) &lt; &gt;</c>.
/// See https://pubs.opengroup.org/onlinepubs/9799919799/utilities/V3_chap02.html#tag_19_03.
/// </para>
/// <para>
/// Text inside <c>$(...)</c>, a backtick, <c>${...}</c>, or a here-document is parsed in a context of its own: in
/// <c>"$(printf %s {0})"</c>, placeholder 0 is unquoted even though the substitution is inside double quotes. Rather
/// than model those contexts, the scanner switches to <see cref="ShellQuoteState.Unknown"/> for the rest of the command.
/// See https://pubs.opengroup.org/onlinepubs/9799919799/utilities/V3_chap02.html#tag_19_06.
/// </para>
/// </remarks>
/// <param name="Quote">Whether the position is inside quotes or a comment, or <see cref="ShellQuoteState.Unknown"/>.</param>
/// <param name="AtWordStart">Whether the next character starts a word.</param>
/// <param name="Escaped">Whether the next character is escaped by a backslash.</param>
/// <param name="AfterDollar">Whether the previous character was an unescaped <c>$</c> outside single quotes.</param>
/// <param name="AfterLess">Whether the previous character was an unquoted <c>&lt;</c>.</param>
internal readonly record struct ShellScanState(
    ShellQuoteState Quote,
    bool AtWordStart = false,
    bool Escaped = false,
    bool AfterDollar = false,
    bool AfterLess = false)
{
    /// <summary>
    /// The state at the start of a command line or script.
    /// </summary>
    public static ShellScanState CommandStart => new(ShellQuoteState.Unquoted, AtWordStart: true);

    /// <summary>
    /// Returns the state after the shell reads <paramref name="text"/>.
    /// </summary>
    public ShellScanState Advance(string text)
    {
        var state = this;
        foreach (var c in text)
        {
            state = state.Advance(c);
        }

        return state;
    }

    /// <summary>
    /// Returns the state after the shell reads <paramref name="c"/>.
    /// </summary>
    public ShellScanState Advance(char c)
    {
        if (Quote == ShellQuoteState.Unknown)
        {
            return this;
        }

        if (Escaped)
        {
            // A backslash keeps the state from before it (see the '\\' cases below). A backslash-newline is a line
            // continuation, which the shell removes before it reads words, so the state is exactly as if neither
            // character were there: "a \<newline># x" still starts a comment. Any other escaped character is ordinary
            // text in the current quote state.
            return c == '\n' ? this with { Escaped = false } : new(Quote);
        }

        // "$(", "${", "<<" and "<(" (a bash process substitution) open text parsed in a context of its own. Unquoted,
        // "$'" and "$"" are bash's ANSI-C and locale quoting, which decode escapes such as \x2d, so quote removal could
        // not see the text they produce.
        // See https://www.gnu.org/software/bash/manual/bash.html#ANSI_002dC-Quoting.
        if ((AfterDollar && c is '(' or '{') ||
            (AfterDollar && Quote == ShellQuoteState.Unquoted && c is '\'' or '"') ||
            (AfterLess && c is '<' or '('))
        {
            return new(ShellQuoteState.Unknown);
        }

        return Quote switch
        {
            ShellQuoteState.Comment => c == '\n' ? CommandStart : this,
            ShellQuoteState.SingleQuoted => c == '\'' ? new(ShellQuoteState.Unquoted) : this,
            ShellQuoteState.DoubleQuoted => c switch
            {
                '\\' => this with { Escaped = true },
                '"' => new(ShellQuoteState.Unquoted),
                '$' => new(ShellQuoteState.DoubleQuoted, AfterDollar: true),
                '`' => new(ShellQuoteState.Unknown),
                _ => new(ShellQuoteState.DoubleQuoted)
            },
            _ => c switch
            {
                '#' when AtWordStart => new(ShellQuoteState.Comment),
                '<' => CommandStart with { AfterLess = true },
                ' ' or '\t' or '\n' or ';' or '&' or '|' or '(' or ')' or '>' => CommandStart,
                '\\' => this with { Escaped = true },
                '\'' => new(ShellQuoteState.SingleQuoted),
                '"' => new(ShellQuoteState.DoubleQuoted),
                '$' => new(ShellQuoteState.Unquoted, AfterDollar: true),
                '`' => new(ShellQuoteState.Unknown),
                _ => new(ShellQuoteState.Unquoted)
            }
        };
    }
}
