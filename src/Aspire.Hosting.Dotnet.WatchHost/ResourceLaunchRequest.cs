// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json.Nodes;
using Aspire.Shared.DotnetWatch;

namespace Aspire.Hosting.Dotnet.WatchHost;

/// <summary>
/// Builds the launch request that <c>proxy</c> sends to the watcher's resource pipe.
/// </summary>
/// <remarks>
/// The request is the watcher's <c>LaunchResourceRequest</c> in JSON
/// (<see href="https://github.com/dotnet/dotnet/blob/d203efbcc95e6e682202de9bfe890a1bfd20a3f9/src/sdk/src/Dotnet.Watch/Watch.Aspire/Resource/LaunchResourceRequest.cs"/>),
/// for example:
/// <code>
/// {"EntryPoint":"/src/Api/Api.csproj",
///  "ApplicationArguments":["--project","/src/Api/Api.csproj","-e","SSL_CERT_DIR=/certs","--","--urls","http://localhost:5000"],
///  "EnvironmentVariables":{"SSL_CERT_DIR":"/certs","ConnectionStrings__db":"Host=localhost;Password=secret"},
///  "LaunchProfileName":{"HasValue":false,"Value":null}}
/// </code>
/// </remarks>
internal static class ResourceLaunchRequest
{
    // Public certificate trust paths that OpenSSL reads with libc getenv. On Unix the hot reload agent sets request
    // variables with Environment.SetEnvironmentVariable, which updates only .NET's own copy of the environment
    // (https://github.com/dotnet/runtime/blob/v10.0.0/src/libraries/System.Private.CoreLib/src/System/Environment.Variables.Unix.cs#L39-L57),
    // not what getenv returns. So these two paths, and nothing secret, are also passed with dotnet run -e, which sets
    // them in the service's process environment but puts them on its command line (https://github.com/dotnet/sdk/issues/57520).
    private static readonly string[] s_startupVariables = ["SSL_CERT_DIR", "SSL_CERT_FILE"];

    /// <summary>
    /// Gets the comparer for environment variable names on this operating system.
    /// </summary>
    internal static StringComparer VariableNameComparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>
    /// Creates the launch request JSON for a service from the proxy's environment, which DCP sets to the service's
    /// environment plus the forwarding and restore lists.
    /// </summary>
    /// <exception cref="InvalidDataException">The value of
    /// <see cref="DotnetWatchHostProtocol.ForwardedEnvironmentNamesVariable"/> or
    /// <see cref="DotnetWatchHostProtocol.RestoreEnvironmentNamesVariable"/> is not a list of names.</exception>
    internal static string Create(
        string entryPoint,
        string? workingDirectory,
        IReadOnlyList<string> applicationArguments,
        Func<string, string?> getEnvironmentVariable)
    {
        var forwarded = CollectForwardedEnvironment(ReadNames(DotnetWatchHostProtocol.ForwardedEnvironmentNamesVariable, getEnvironmentVariable), getEnvironmentVariable);
        var runOptions = GetRunOptions(entryPoint, workingDirectory, forwarded);
        var environment = new Dictionary<string, string>(forwarded, StringComparer.Ordinal);
        AddRestoredEnvironment(environment, ReadNames(DotnetWatchHostProtocol.RestoreEnvironmentNamesVariable, getEnvironmentVariable), getEnvironmentVariable, VariableNameComparer);
        return CreateJson(entryPoint, runOptions, applicationArguments, environment);
    }

    /// <summary>
    /// Reads the variables in <paramref name="names"/> (from
    /// <see cref="DotnetWatchHostProtocol.ForwardedEnvironmentNamesVariable"/>) with <paramref name="lookup"/>.
    /// </summary>
    /// <remarks>
    /// Names the proxy does not have are skipped: a variable whose value resolves to nothing is not part of the
    /// service's environment. The watch host's private variables are never forwarded.
    /// </remarks>
    internal static Dictionary<string, string> CollectForwardedEnvironment(IEnumerable<string> names, Func<string, string?> lookup)
    {
        var environment = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in names)
        {
            if (!DotnetWatchHostProtocol.IsPrivateVariable(name) && lookup(name) is { } value)
            {
                environment[name] = value;
            }
        }

        return environment;
    }

    /// <summary>
    /// Adds a reset for each variable in <paramref name="names"/> (from
    /// <see cref="DotnetWatchHostProtocol.RestoreEnvironmentNamesVariable"/>) that <paramref name="environment"/> does not
    /// set: the proxy's own value, or an empty string when the proxy has none.
    /// </summary>
    /// <remarks>
    /// An empty string is the closest reset that the watcher can deliver. The hot reload agent applies request variables
    /// inside the service with <c>Environment.SetEnvironmentVariable</c>
    /// (<see href="https://github.com/dotnet/dotnet/blob/9b8a71a8c36650d8e5f05c24ac8447f151573c0d/src/sdk/src/Dotnet.Watch/HotReloadAgent.Host/Listener.cs#L130-L136"/>),
    /// which removes a variable for an empty value only on runtimes before .NET 9; since .NET 9 it sets an empty value
    /// (<see href="https://learn.microsoft.com/dotnet/core/compatibility/core-libraries/9.0/empty-env-variable"/>). The
    /// request cannot carry a removal, because the watcher sends every value to the agent as a string
    /// (<see href="https://github.com/dotnet/dotnet/blob/d203efbcc95e6e682202de9bfe890a1bfd20a3f9/src/sdk/src/Dotnet.Watch/HotReloadClient/DefaultHotReloadClient.cs#L202-L216"/>).
    /// So in a service that runs on .NET 9 or later, a watcher-only variable stays defined with an empty value instead of
    /// the watcher's.
    /// </remarks>
    internal static void AddRestoredEnvironment(
        Dictionary<string, string> environment,
        IEnumerable<string> names,
        Func<string, string?> lookup,
        StringComparer nameComparer)
    {
        foreach (var name in names)
        {
            if (!DotnetWatchHostProtocol.IsPrivateVariable(name) && !environment.Keys.Contains(name, nameComparer))
            {
                environment[name] = lookup(name) ?? string.Empty;
            }
        }
    }

    /// <summary>
    /// Gets the <c>dotnet run</c> options that precede the application arguments.
    /// </summary>
    /// <remarks>
    /// The watcher runs <c>dotnet run</c> in the entry point's directory without naming the entry point, and forwards
    /// the request's <c>ApplicationArguments</c> to that command line, which is the <c>resource</c> command's contract
    /// (<see href="https://github.com/dotnet/dotnet/blob/d203efbcc95e6e682202de9bfe890a1bfd20a3f9/src/sdk/src/Dotnet.Watch/Watch.Aspire/Server/ProcessLauncherFactory.cs#L299-L348"/>).
    /// Without a project or file, <c>dotnet run</c> fails when the directory holds more than one project, and never
    /// finds a file-based app's <c>.cs</c> file, so the options name the entry point with <c>--project</c> or
    /// <c>--file</c>. The request has no working-directory field, so a working directory becomes
    /// <c>-p:RunWorkingDirectory</c>.
    /// </remarks>
    internal static List<string> GetRunOptions(string entryPoint, string? workingDirectory, IReadOnlyDictionary<string, string> forwardedEnvironment)
    {
        var options = new List<string> { IsProjectFile(entryPoint) ? "--project" : "--file", entryPoint };
        if (!string.IsNullOrEmpty(workingDirectory))
        {
            options.Add($"-p:RunWorkingDirectory={EscapeMSBuildPropertyValue(workingDirectory)}");
        }

        // An empty trust path is passed too, because it is a setting of its own: OpenSSL uses any value that getenv
        // returns, so an empty one means no default certificate directory or file
        // (https://github.com/openssl/openssl/blob/openssl-3.0.0/crypto/x509/by_dir.c#L89-L97,
        // https://github.com/openssl/openssl/blob/openssl-3.0.0/crypto/x509/by_file.c#L55-L65), and unwatched runs give
        // it to the service. On Unix, skipping it would leave the watcher's value in the service's process environment.
        // dotnet run accepts an empty value, for example "-e SSL_CERT_DIR=", and sets the variable to it
        // (https://github.com/dotnet/sdk/blob/v10.0.100/src/Cli/dotnet/CommonOptions.cs#L354-L380).
        foreach (var name in s_startupVariables)
        {
            if (forwardedEnvironment.TryGetValue(name, out var value))
            {
                options.Add("-e");
                options.Add($"{name}={value}");
            }
        }

        return options;
    }

    /// <summary>
    /// Escapes a value for an MSBuild <c>-p:</c> option.
    /// </summary>
    /// <remarks>
    /// MSBuild splits <c>-p:</c> values at <c>;</c> and <c>,</c> and unescapes <c>%XX</c> sequences
    /// (<see href="https://learn.microsoft.com/visualstudio/msbuild/msbuild-special-characters"/>), so <c>%</c> is
    /// escaped first. For example <c>/data/a;b,c%d</c> becomes <c>/data/a%3Bb%2Cc%25d</c>.
    /// </remarks>
    internal static string EscapeMSBuildPropertyValue(string value) =>
        value.Replace("%", "%25", StringComparison.Ordinal)
            .Replace(";", "%3B", StringComparison.Ordinal)
            .Replace(",", "%2C", StringComparison.Ordinal);

    /// <summary>
    /// Creates the launch request JSON.
    /// </summary>
    internal static string CreateJson(
        string entryPoint,
        IReadOnlyList<string> runOptions,
        IReadOnlyList<string> applicationArguments,
        IReadOnlyDictionary<string, string> environment)
    {
        // JsonArray.Add(JsonNode) rather than the generic, reflection-based JsonArray.Add<T>.
        var arguments = new JsonArray();
        foreach (var option in runOptions)
        {
            arguments.Add((JsonNode)option);
        }

        // The watcher appends ApplicationArguments to the dotnet run command line, so "--" keeps the application's
        // arguments (for example "--configuration") from being read as dotnet run options.
        if (applicationArguments.Count > 0)
        {
            arguments.Add((JsonNode)DotnetWatchHostProtocol.ArgumentSeparator);
            foreach (var argument in applicationArguments)
            {
                arguments.Add((JsonNode)argument);
            }
        }

        var variables = new JsonObject();
        foreach (var (name, value) in environment)
        {
            variables[name] = value;
        }

        var request = new JsonObject
        {
            ["EntryPoint"] = entryPoint,
            ["ApplicationArguments"] = arguments,
            ["EnvironmentVariables"] = variables,
            // The watcher reads LaunchProfileName as an Optional<string?> and fails on JSON null
            // (https://github.com/dotnet/sdk/issues/57562),
            // so the "no value" object form asks it to run without a launch profile: Aspire has already applied the
            // launch profile's settings to the service's environment and arguments.
            ["LaunchProfileName"] = new JsonObject { ["HasValue"] = false, ["Value"] = null },
        };

        return request.ToJsonString();
    }

    private static bool IsProjectFile(string path) =>
        Path.GetExtension(path) is var extension
        && (extension.Equals(".csproj", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".fsproj", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".vbproj", StringComparison.OrdinalIgnoreCase));

    // A list is a JSON array of names, for example ["ASPNETCORE_URLS","ConnectionStrings__db"]
    // (DotnetWatchHostProtocol.FormatVariableNames). One that isn't is a bug in the code that starts the proxy.
    private static IReadOnlyList<string> ReadNames(string variable, Func<string, string?> getEnvironmentVariable) =>
        DotnetWatchHostProtocol.TryParseVariableNames(getEnvironmentVariable(variable), out var names)
            ? names
            : throw new InvalidDataException($"{variable} is not a JSON array of variable names.");
}
