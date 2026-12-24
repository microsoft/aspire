// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Aspire.Shared.DotnetWatch;

/// <summary>
/// Command-line, environment, file, and exit-code contract of the .NET watch host
/// (<c>Aspire.Hosting.Dotnet.WatchHost.dll</c>).
/// </summary>
/// <remarks>
/// <para>
/// The watch host has two commands. <c>proxy</c> runs once per watched service replica: DCP starts it instead of the
/// service, and it asks the .NET watcher (<c>Microsoft.DotNet.HotReload.Watch.Aspire</c>) to launch the service and
/// relays the service's output. <c>server</c> runs the watcher in a contained process tree, ends that tree when it is
/// stopped, and acknowledges the cleanup.
/// </para>
/// <para>
/// Code that starts the watch host compiles this file too, and the host ships together with that code, so the
/// contract has no version handshake.
/// </para>
/// </remarks>
internal static class DotnetWatchHostProtocol
{
    /// <summary>
    /// File name of the watch host. The host is framework-dependent and has no native executable, so it is started with
    /// <c>dotnet exec</c> and the same files run on every platform.
    /// </summary>
    public const string AssemblyFileName = "Aspire.Hosting.Dotnet.WatchHost.dll";

    /// <summary>
    /// Command that launches one watched service replica through the watcher:
    /// <c>proxy --server &lt;pipe&gt; --entrypoint &lt;path&gt; [--launch-gate &lt;file&gt;] [--working-directory &lt;directory&gt;] -- [application arguments]</c>.
    /// </summary>
    /// <remarks>
    /// The watcher starts services itself, so the proxy sends it a launch request over the watcher's private resource
    /// pipe and relays the service's output to its own standard output and error, where DCP collects it. Service
    /// settings and secrets travel only on that pipe, because the watcher's only process-level way to set a service's
    /// environment is the command line (<see href="https://github.com/dotnet/sdk/issues/57520"/>).
    /// </remarks>
    public const string ProxyCommand = "proxy";

    /// <summary>
    /// Command that runs the watcher: <c>server -- &lt;executable&gt; [arguments]</c>. The arguments after
    /// <see cref="ArgumentSeparator"/> are passed to the executable unchanged.
    /// </summary>
    /// <remarks>
    /// The watcher stops the services it launched only on CTRL+C from a console
    /// (<see href="https://github.com/dotnet/dotnet/blob/d203efbcc95e6e682202de9bfe890a1bfd20a3f9/src/sdk/src/Dotnet.Watch/Watch/UI/PhysicalConsole.cs#L20-L27"/>),
    /// and DCP redirects its standard input. A stop signal then either leaves the watcher running, still relaunching
    /// services until DCP kills it (with web projects, whose browser refresh server consumes SIGTERM and SIGINT), or
    /// ends the watcher without stopping its services (<see href="https://github.com/dotnet/sdk/issues/57561"/>).
    /// <c>server</c> contains the watcher's process tree, ends the tree shortly after a stop request
    /// (<see cref="ServerShutdownGraceVariable"/>), and reports when no process of the tree is left
    /// (<see cref="CleanupMarkerVariable"/>).
    /// </remarks>
    public const string ServerCommand = "server";

    /// <summary>
    /// <c>proxy</c> option that names the watcher's resource pipe, the value of the watcher's own <c>--server</c> option.
    /// </summary>
    public const string ServerOption = "--server";

    /// <summary>
    /// <c>proxy</c> option that names the service's entry point: a project file, or the <c>.cs</c> file of a file-based
    /// app. It becomes the launch request's <c>EntryPoint</c>.
    /// </summary>
    public const string EntryPointOption = "--entrypoint";

    /// <summary>
    /// <c>proxy</c> option that names a marker file that the caller creates once the watcher has started the project.
    /// Until the file exists, replicas of the project launch one at a time.
    /// </summary>
    /// <remarks>
    /// The watcher creates one browser refresh server per web project and hands it to concurrent launches before it
    /// has started, so a replica that launches while the project's first launch is still starting fails with
    /// "Server not started"
    /// (<see href="https://github.com/dotnet/sdk/issues/57568"/>).
    /// </remarks>
    public const string LaunchGateOption = "--launch-gate";

    /// <summary>
    /// <c>proxy</c> option that names the directory the service runs in, when it is not the entry point's directory.
    /// </summary>
    /// <remarks>
    /// The watcher runs <c>dotnet run</c> in the entry point's directory, and its launch request has no
    /// working-directory field
    /// (<see href="https://github.com/dotnet/dotnet/blob/d203efbcc95e6e682202de9bfe890a1bfd20a3f9/src/sdk/src/Dotnet.Watch/Watch.Aspire/Server/ProcessLauncherFactory.cs#L299-L313"/>),
    /// so the proxy passes the directory as <c>-p:RunWorkingDirectory</c> in the request's application arguments,
    /// which the watcher forwards to <c>dotnet run</c> by contract.
    /// </remarks>
    public const string WorkingDirectoryOption = "--working-directory";

    /// <summary>
    /// Ends the watch host's own options. The arguments after it are the application arguments for <c>proxy</c> and
    /// the watcher's command line for <c>server</c>.
    /// </summary>
    public const string ArgumentSeparator = "--";

    /// <summary>
    /// Prefix of the watch host's private control variables, such as <see cref="ForwardedEnvironmentNamesVariable"/>.
    /// </summary>
    /// <remarks>
    /// Variables with this prefix configure Aspire's watch processes only. <c>proxy</c> never forwards or restores
    /// them, and <c>server</c> removes all of them from the watcher's environment: services inherit the watcher's
    /// environment, and the watcher's MSBuild evaluations read every environment variable as a property. The prefix
    /// is matched case-insensitively, and it covers names added later.
    /// </remarks>
    public const string PrivateVariablePrefix = "ASPIRE_DOTNET_WATCH_";

    /// <summary>
    /// <c>proxy</c> variable that names, but does not value, the variables that make up the service's environment, in
    /// the format of <see cref="FormatVariableNames"/>, for example <c>["ASPNETCORE_URLS","ConnectionStrings__db"]</c>.
    /// </summary>
    /// <remarks>
    /// DCP starts the proxy with the service's environment. The proxy reads each listed variable from its own
    /// environment, skips names it does not have, and sends the values in the launch request on the private resource
    /// pipe; the watcher's hot reload agent sets them in the service before <c>Main</c> runs. Values never appear on a
    /// command line (<see href="https://github.com/dotnet/sdk/issues/57520"/>). Only listed names are sent, so
    /// variables that the proxy inherited for any other reason stay out of the request.
    /// </remarks>
    public const string ForwardedEnvironmentNamesVariable = "ASPIRE_DOTNET_WATCH_FORWARD_ENV";

    /// <summary>
    /// <c>proxy</c> variable that names variables that exist only for the watcher, in the format of
    /// <see cref="FormatVariableNames"/>. Unless the service's own environment sets a listed name, the proxy resets
    /// it in the service to the proxy's own value, or to an empty value when the proxy does not have it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Services inherit the watcher's process environment, including variables that only configure the watcher and
    /// its builds (<see href="https://github.com/dotnet/dotnet/blob/d203efbcc95e6e682202de9bfe890a1bfd20a3f9/src/sdk/src/Dotnet.Watch/Watch.Aspire/Program.cs#L11-L17"/>),
    /// until the watcher can launch them with only the variables that the caller lists
    /// (<see href="https://github.com/dotnet/sdk/issues/57520"/>).
    /// The resets travel in the launch request with the forwarded variables, and the hot reload agent applies them in the
    /// service with <c>Environment.SetEnvironmentVariable</c>
    /// (<see href="https://github.com/dotnet/dotnet/blob/d203efbcc95e6e682202de9bfe890a1bfd20a3f9/src/sdk/src/Dotnet.Watch/HotReloadAgent.Host/Listener.cs#L121-L141"/>).
    /// </para>
    /// <para>
    /// The request cannot carry a removal, because the watcher sends every value to the agent as a string
    /// (<see href="https://github.com/dotnet/dotnet/blob/d203efbcc95e6e682202de9bfe890a1bfd20a3f9/src/sdk/src/Dotnet.Watch/HotReloadClient/DefaultHotReloadClient.cs#L202-L216"/>).
    /// An empty value is the closest reset: it removes the variable only in services on runtimes before .NET 9, and from
    /// .NET 9 on the variable stays defined with an empty value
    /// (<see href="https://learn.microsoft.com/dotnet/core/compatibility/core-libraries/9.0/empty-env-variable"/>).
    /// On Linux and macOS, <c>Environment.SetEnvironmentVariable</c> changes only .NET's own copy of the environment
    /// (<see href="https://github.com/dotnet/runtime/blob/v10.0.0/src/libraries/System.Private.CoreLib/src/System/Environment.Variables.Unix.cs#L39-L57"/>),
    /// so native code in the service still sees the values that the service inherited from the watcher.
    /// </para>
    /// </remarks>
    public const string RestoreEnvironmentNamesVariable = "ASPIRE_DOTNET_WATCH_RESTORE_ENV";

    /// <summary>
    /// <c>server</c> variable that names the file the server writes once it has verified that no process of the
    /// watcher's tree is left. The caller deletes or reuses the watcher's private files only after the file exists.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The watcher does not report whether the services it launched have exited
    /// (<see href="https://github.com/dotnet/sdk/issues/57561"/>), and deleting files that a surviving process still
    /// uses fails on Windows. The server writes <see cref="CleanupMarkerContent"/> to a temporary file in
    /// the marker's directory and renames it, so a reader never sees a partial file. It writes the marker on every exit
    /// path on which no process of the tree can be left, including invalid command lines and launch failures, and
    /// writes nothing when it cannot verify the cleanup (<see cref="CleanupFailedExitCode"/>).
    /// </para>
    /// <para>
    /// The marker must not exist when the server starts: the caller gives each server a new marker name, or deletes the
    /// marker of an earlier server before it starts the next one with the same name. An earlier server's marker would
    /// otherwise confirm the cleanup of a watcher that is still running. A server whose marker already exists starts
    /// nothing, leaves the file as it is, and exits with <see cref="UsageExitCode"/>.
    /// </para>
    /// <para>
    /// The tree's processes run in the process supervisor's Unix process group or kill-on-close Windows job object, and
    /// ending them is asynchronous. On Unix, the server waits until the process group has no members left. On Windows,
    /// where ending a job only starts the termination of its processes, the server joins a job object of its own before
    /// it starts the supervisor; every process of the tree joins that job too, and the server waits until every process
    /// of that job other than the server has exited. Either wait is bounded; when processes are still left at its end,
    /// the server writes no marker and exits with <see cref="CleanupFailedExitCode"/>, whether or not a marker was
    /// requested.
    /// </para>
    /// <para>
    /// The marker's directory must exist, be writable, and be private to the current user: <c>server</c> also creates
    /// and deletes files there whose names start with the marker's file name, such as the temporary marker and the file
    /// through which the watcher's process supervisor reports the watcher's exit code (<c>&lt;marker&gt;.exit-code</c>).
    /// Another user who could write to the directory could replace those files, for example with links that redirect
    /// the writes. Servers whose markers have different names can share a directory.
    /// </para>
    /// </remarks>
    public const string CleanupMarkerVariable = "ASPIRE_DOTNET_WATCH_CLEANUP_MARKER";

    /// <summary>
    /// Content of the file named by <see cref="CleanupMarkerVariable"/>, without a trailing line break.
    /// </summary>
    public const string CleanupMarkerContent = "contained-cleanup-complete";

    /// <summary>
    /// Diagnostic override, in whole seconds greater than zero, for how long <c>proxy</c> tries to connect to the
    /// watcher's resource pipe before it exits with <see cref="LaunchFailedExitCode"/>. Nothing in Aspire sets it; it
    /// helps on slow machines and in tests.
    /// </summary>
    public const string ProxyConnectTimeoutVariable = "ASPIRE_DOTNET_WATCH_PROXY_CONNECT_TIMEOUT_SECONDS";

    /// <summary>
    /// Default for <see cref="ProxyConnectTimeoutVariable"/>. The watcher normally creates its resource pipe before the
    /// proxies start.
    /// </summary>
    public const int DefaultProxyConnectTimeoutSeconds = 30;

    /// <summary>
    /// Diagnostic override, in milliseconds (zero or more), for how long <c>server</c> waits after a stop request for
    /// the watcher's process tree to exit on its own before it ends the tree. Nothing in Aspire sets it; it helps on
    /// slow machines and in tests.
    /// </summary>
    /// <remarks>
    /// The server sends the watcher no signal, because a signal would not make it stop its services
    /// (<see cref="ServerCommand"/>). On Windows, where DCP's stop request is a console control event, the watcher's
    /// process tree runs on a hidden console of its own, so that the event does not reach it either.
    /// During the grace period the watcher ends the services whose proxies have disconnected
    /// (<see href="https://github.com/dotnet/dotnet/blob/d203efbcc95e6e682202de9bfe890a1bfd20a3f9/src/sdk/src/Dotnet.Watch/Watch.Aspire/Server/ProcessLauncherFactory.cs#L184-L200"/>).
    /// </remarks>
    public const string ServerShutdownGraceVariable = "ASPIRE_DOTNET_WATCH_SERVER_SHUTDOWN_GRACE_MS";

    /// <summary>
    /// Default for <see cref="ServerShutdownGraceVariable"/>.
    /// </summary>
    public const int DefaultServerShutdownGraceMilliseconds = 1500;

    // Exit codes follow BSD sysexits (https://man.freebsd.org/cgi/man.cgi?query=sysexits). The resource pipe acknowledges a
    // launch request before the launch and never carries the application's exit status
    // (https://github.com/dotnet/sdk/issues/57562),
    // so no proxy exit code claims that the application succeeded. Apart from the codes below, server exits with the
    // watcher's own exit code, so a watcher that itself exits with one of them cannot be told apart from the server.

    /// <summary>
    /// Exit code after a stop request (SIGTERM, SIGINT, SIGQUIT, or SIGHUP; their console events on Windows).
    /// <c>proxy</c> returns it only after a stop request, whether or not it had connected to the watcher. <c>server</c>
    /// returns it after a stop request once it has verified the cleanup of the watcher's process tree, and also when the
    /// watcher itself exits with 0.
    /// </summary>
    public const int StoppedExitCode = 0;

    /// <summary>
    /// The command line is invalid, the value of <see cref="ForwardedEnvironmentNamesVariable"/> or
    /// <see cref="RestoreEnvironmentNamesVariable"/> is not a list of names (<see cref="TryParseVariableNames"/>), or the
    /// file named by <see cref="CleanupMarkerVariable"/> already exists when <c>server</c> starts (<c>EX_USAGE</c>).
    /// </summary>
    public const int UsageExitCode = 64;

    /// <summary>
    /// <c>proxy</c> could not enter the launch gate or connect to the watcher's resource pipe in time. <c>server</c>
    /// could not start the watcher, or the watcher did not report how it exited (<c>EX_UNAVAILABLE</c>).
    /// </summary>
    public const int LaunchFailedExitCode = 69;

    /// <summary>
    /// <c>proxy</c>: the watcher rejected the launch request, for example because of an unsupported protocol version
    /// (<c>EX_SOFTWARE</c>).
    /// </summary>
    public const int RequestRejectedExitCode = 70;

    /// <summary>
    /// <c>server</c> could not verify that no process of the watcher's tree is left, or could not write the file named
    /// by <see cref="CleanupMarkerVariable"/>. The caller must not delete or reuse the watcher's files
    /// (<c>EX_OSERR</c>).
    /// </summary>
    public const int CleanupFailedExitCode = 71;

    /// <summary>
    /// <c>proxy</c>: the watcher closed the resource pipe, because it exited or could not launch the service, or it sent
    /// data that the proxy could not read, or the proxy could not write the application's output and closed the pipe
    /// itself. The application's own exit status is unknown (<c>EX_TEMPFAIL</c>).
    /// </summary>
    public const int ServerDisconnectedExitCode = 75;

    /// <summary>
    /// Returns whether <paramref name="name"/> is a private control variable of the watch host
    /// (see <see cref="PrivateVariablePrefix"/>).
    /// </summary>
    public static bool IsPrivateVariable(string name)
    {
        // Deliberately one case-insensitive rule on every OS: it is simple, and no casing variant of a private control
        // variable can reach the watcher or a service. The cost is that on Linux and macOS, where names are
        // case-sensitive, a user variable that differs from the prefix only by case is dropped as well.
        return name.StartsWith(PrivateVariablePrefix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Formats the value of <see cref="ForwardedEnvironmentNamesVariable"/> or
    /// <see cref="RestoreEnvironmentNamesVariable"/>: a JSON array of the names, for example
    /// <c>["ASPNETCORE_URLS","ConnectionStrings__db"]</c>.
    /// </summary>
    /// <remarks>
    /// A variable name can contain every character but <c>=</c>, separators such as <c>;</c> included, so a separated
    /// list could split a name.
    /// </remarks>
    public static string FormatVariableNames(IEnumerable<string> names)
    {
        var array = new JsonArray();
        foreach (var name in names)
        {
            // JsonArray.Add(JsonNode) rather than the generic, reflection-based JsonArray.Add<T>.
            array.Add((JsonNode)name);
        }

        return array.ToJsonString();
    }

    /// <summary>
    /// Reads a value that <see cref="FormatVariableNames"/> wrote. A missing or empty value lists no names, and empty
    /// names, which no variable has, are skipped.
    /// </summary>
    /// <returns><see langword="false"/> when <paramref name="value"/> is not a JSON array of strings.</returns>
    public static bool TryParseVariableNames(string? value, [NotNullWhen(true)] out IReadOnlyList<string>? names)
    {
        names = null;
        if (string.IsNullOrEmpty(value))
        {
            names = [];
            return true;
        }

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(value);
        }
        catch (JsonException)
        {
            return false;
        }

        if (node is not JsonArray array)
        {
            return false;
        }

        var parsed = new List<string>(array.Count);
        foreach (var item in array)
        {
            if (item is null || item.GetValueKind() != JsonValueKind.String)
            {
                return false;
            }

            if (item.GetValue<string>() is { Length: > 0 } name)
            {
                parsed.Add(name);
            }
        }

        names = parsed;
        return true;
    }
}
