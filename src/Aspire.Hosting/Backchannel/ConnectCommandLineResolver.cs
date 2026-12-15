// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIRECONNECT001 // Snapshot publishing consumes the experimental connect command annotation.

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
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
    // \z rather than $, which also matches before a final "\n".
    [GeneratedRegex(@"^[A-Za-z0-9._:/-]+\z")]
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
            (command, var unsafeValue) = await RenderAsync(annotation.Command, ShellQuoteState.Unquoted, context, cancellationToken).ConfigureAwait(false);
            if (unsafeValue is not null)
            {
                logger.LogDebug("Connect command for resource '{ResourceName}' is not shown: endpoint value '{Value}' contains characters a shell would interpret.", resource.Name, unsafeValue);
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
    /// <param name="quoteState">Whether the value sits inside quotes in the command, which decides how IPv6 brackets are written.</param>
    /// <param name="context">The value provider context.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    private static async Task<(string? Value, string? UnsafeValue)> RenderAsync(IValueProvider valueProvider, ShellQuoteState quoteState, ValueProviderContext context, CancellationToken cancellationToken)
    {
        if (valueProvider is not ReferenceExpression expression)
        {
            var endpointValue = await valueProvider.GetValueAsync(context, cancellationToken).ConfigureAwait(false);
            if (endpointValue is null)
            {
                return (null, null);
            }

            var property = valueProvider is EndpointReferenceExpression endpointExpression ? endpointExpression.Property : EndpointProperty.Url;
            return FormatEndpointValue(endpointValue, property, quoteState) is { } formatted ? (formatted, null) : (null, endpointValue);
        }

        if (expression.IsConditional)
        {
            // The condition only selects a branch and is never written into the command, so its value is not checked.
            var condition = await expression.Condition!.GetValueAsync(context, cancellationToken).ConfigureAwait(false);
            var branch = string.Equals(condition, expression.MatchValue, StringComparison.OrdinalIgnoreCase) ? expression.WhenTrue! : expression.WhenFalse!;
            return await RenderAsync(branch, quoteState, context, cancellationToken).ConfigureAwait(false);
        }

        if (expression.Format.Length == 0)
        {
            return (null, null);
        }

        var quoteStates = GetPlaceholderQuoteStates(expression.Format, expression.ValueProviders.Count, quoteState);
        var values = new object?[expression.ValueProviders.Count];
        for (var i = 0; i < values.Length; i++)
        {
            // A string format such as "uri" percent-encodes the value, brackets included, so no shell escape may be
            // added before it: render the value as if it were quoted, which writes plain brackets.
            var format = expression.StringFormats[i];
            var (value, unsafeValue) = await RenderAsync(expression.ValueProviders[i], format is null ? quoteStates[i] : ShellQuoteState.DoubleQuoted, context, cancellationToken).ConfigureAwait(false);
            if (unsafeValue is not null)
            {
                return (null, unsafeValue);
            }

            values[i] = value is not null && format is not null
                ? FormattingHelpers.FormatValue(value, format)
                : value;
        }

        return (string.Format(CultureInfo.InvariantCulture, expression.Format, values), null);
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

            return quoteState == ShellQuoteState.Unquoted
                ? $"{prefix}\\[{address}\\]{rest}"
                : $"{prefix}[{address}]{rest}";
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

    /// <summary>
    /// Returns, for each placeholder of a composite format string, whether it sits inside quotes in a POSIX shell.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="ReferenceExpression.Format"/> holds the literal text with placeholders such as <c>{0}</c>, and
    /// literal braces doubled as <c>{{</c> and <c>}}</c>. For
    /// <c>env AZURE_STORAGE_CONNECTION_STRING='{0}' az storage</c>, placeholder 0 is single-quoted. The scan follows the
    /// shell's rules: a single quote opens or closes a single-quoted string unless inside double quotes, a double quote
    /// does the same outside single quotes, and a backslash outside single quotes escapes the next character.
    /// See https://pubs.opengroup.org/onlinepubs/9799919799/utilities/V3_chap02.html#tag_19_02.
    /// </para>
    /// <para>
    /// A nested expression starts in the state of the placeholder it fills, which is passed as <paramref name="initialState"/>.
    /// </para>
    /// </remarks>
    internal static ShellQuoteState[] GetPlaceholderQuoteStates(string format, int placeholderCount, ShellQuoteState initialState)
    {
        var states = new ShellQuoteState[placeholderCount];
        var state = initialState;
        for (var i = 0; i < format.Length; i++)
        {
            var c = format[i];
            if (c is '{' or '}')
            {
                if (i + 1 < format.Length && format[i + 1] == c)
                {
                    // A doubled brace is a literal brace, which the shell does not treat as a quote.
                    i++;
                    continue;
                }

                if (c == '{')
                {
                    // "{0}", or "{0,10:fmt}" with alignment and format.
                    var end = format.IndexOf('}', i);
                    var spec = format.AsSpan(i + 1, end - i - 1);
                    var specEnd = spec.IndexOfAny(',', ':');
                    var index = int.Parse(specEnd < 0 ? spec : spec[..specEnd], NumberStyles.None, CultureInfo.InvariantCulture);
                    states[index] = state;
                    i = end;
                }

                continue;
            }

            switch (state)
            {
                case ShellQuoteState.Unquoted when c == '\\':
                case ShellQuoteState.DoubleQuoted when c == '\\':
                    // Skip the escaped character, unless it starts a placeholder, which is never escaped text.
                    if (i + 1 < format.Length && format[i + 1] is not ('{' or '}'))
                    {
                        i++;
                    }
                    break;
                case ShellQuoteState.Unquoted when c == '\'':
                    state = ShellQuoteState.SingleQuoted;
                    break;
                case ShellQuoteState.Unquoted when c == '"':
                    state = ShellQuoteState.DoubleQuoted;
                    break;
                case ShellQuoteState.SingleQuoted when c == '\'':
                case ShellQuoteState.DoubleQuoted when c == '"':
                    state = ShellQuoteState.Unquoted;
                    break;
            }
        }

        return states;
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
/// Whether a position in a POSIX shell command line is inside quotes.
/// </summary>
internal enum ShellQuoteState
{
    Unquoted,
    SingleQuoted,
    DoubleQuoted
}
