// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Azure;
using Aspire.Hosting.Pipelines;
using Aspire.Hosting.Utils;

namespace Aspire.Hosting;

internal static class AzureFunctionsHostOptions
{
    private const string EndpointConflictMessage =
        "Azure Functions SDK RunArguments define endpoint settings that do not match the Aspire endpoint. " +
        "Configure port, HTTPS, certificate, and password options in the launch profile or AppHost instead.";

    private const string UnsupportedInvocationMessage =
        "The Azure Functions SDK run command must use func start, func host start, or cmd /C func start.";

    private const string CombinedSdkPortOptionMessage =
        "Azure Functions SDK RunArguments set the port with a single-dash option name longer than one letter, such as -port. " +
        "Core Tools splits that name into single-letter options, and Aspire can't separate the port from the others. " +
        "Use --port or -p, or configure the port in the launch profile or AppHost instead.";

    // Core Tools parses "func host start" options with AccentedCommandLineParser, a fork of Fluent Command Line Parser:
    // https://github.com/Azure/azure-functions-core-tools/blob/2478459731bc05141f360b0db26fdadc62c07937/eng/build/Packages.props#L20
    // Options start with "--" or "-" ("/" doesn't start an option), and either prefix works with an option's short or
    // long name. A value follows "=" or ":", or is the next argument that isn't an option. The first occurrence of an
    // option wins. A name after a single dash that is longer than one letter is split into single-letter options that
    // share the value. For example:
    //   --port 7071   --p 7071   -p=7071   -p:7071   --useHttps false   --useHttps-
    //   -port 7071    (sets -p, -o, -r, and -t to 7071)
    internal static ParsedEndpointOptions Parse(IReadOnlyList<string> arguments)
    {
        var result = new ParsedEndpointOptions();

        for (var index = 0; index < arguments.Count; index++)
        {
            var argument = arguments[index];
            var portOption = TryParseOptionValue(arguments, index, argument, ["--port", "-p", "--p"], out var port);
            if (!portOption && TryParseCombinedShortOptions(arguments, index, argument, 'p', out port))
            {
                portOption = true;
                result.CombinedPortOption = true;
            }

            if (portOption)
            {
                result.TokenIndexes.Add(index);
                result.PortTokenIndexes.Add(index);
                if (port.ConsumedNext)
                {
                    result.TokenIndexes.Add(++index);
                    result.PortTokenIndexes.Add(index);
                }

                if (!result.PortSpecified)
                {
                    result.PortSpecified = true;
                    if (port.Value is null ||
                        !int.TryParse(port.Value, CultureInfo.InvariantCulture, out var value) ||
                        value is <= 0 or > 65_535)
                    {
                        result.Invalid = true;
                    }
                    else
                    {
                        result.Port = value;
                    }
                }

                continue;
            }

            if (TryParseBooleanOption(arguments, index, argument, "--useHttps", out var useHttps))
            {
                result.TokenIndexes.Add(index);
                if (useHttps.ConsumedNext)
                {
                    result.TokenIndexes.Add(++index);
                }

                if (!result.UseHttpsSpecified)
                {
                    result.UseHttpsSpecified = true;
                    if (useHttps.Value is null)
                    {
                        result.Invalid = true;
                    }
                    else
                    {
                        result.UseHttps = useHttps.Value.Value;
                    }
                }

                continue;
            }

            if (TryParseOptionValue(arguments, index, argument, ["--cert"], out var cert))
            {
                result.TokenIndexes.Add(index);
                if (cert.ConsumedNext)
                {
                    result.TokenIndexes.Add(++index);
                }

                if (!result.CertSpecified)
                {
                    result.CertSpecified = true;
                    if (cert.Value is null)
                    {
                        result.Invalid = true;
                    }
                    else
                    {
                        result.Cert = cert.Value;
                    }
                }

                continue;
            }

            if (TryParseOptionValue(arguments, index, argument, ["--password"], out var password))
            {
                result.TokenIndexes.Add(index);
                if (password.ConsumedNext)
                {
                    result.TokenIndexes.Add(++index);
                }

                if (!result.PasswordSpecified)
                {
                    result.PasswordSpecified = true;
                    if (password.Value is null)
                    {
                        result.Invalid = true;
                    }
                    else
                    {
                        result.Password = password.Value;
                    }
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Records the endpoint just created for the Functions host so later configuration can follow renames.
    /// </summary>
    /// <param name="builder">The Functions resource builder.</param>
    /// <param name="endpointName">The name of the endpoint just created.</param>
    /// <param name="launchProfileOptions">
    /// The launch profile's Core Tools endpoint options that the endpoint was created from, or <see langword="null"/>
    /// when the endpoint doesn't depend on the launch profile, as when publishing.
    /// </param>
    internal static void TrackHttpEndpoint<TResource>(
        IResourceBuilder<TResource> builder,
        string endpointName,
        LaunchProfileEndpointOptions? launchProfileOptions)
        where TResource : IResourceWithEndpoints
    {
        builder.WithAnnotation(
            new FunctionsHttpEndpointAnnotation(builder.Resource.GetEndpoint(endpointName).EndpointAnnotation, launchProfileOptions),
            ResourceAnnotationMutationBehavior.Replace);
    }

    /// <summary>
    /// Gets the launch profile's Core Tools endpoint options that the tracked Functions endpoint was created from.
    /// </summary>
    internal static LaunchProfileEndpointOptions? GetTrackedLaunchProfileEndpointOptions(IResource resource) =>
        resource.TryGetLastAnnotation<FunctionsHttpEndpointAnnotation>(out var tracked) ? tracked.LaunchProfileOptions : null;

    /// <summary>
    /// Gets a value indicating whether replica reconciliation replaced the launch profile with the arguments it captured.
    /// </summary>
    internal static bool HasReplicatedLaunchProfile(IResource resource) =>
        resource.HasAnnotationOfType<ReplicatedLaunchProfileAnnotation>();

    /// <summary>
    /// Resolves the endpoint that configures the Functions host's listening address.
    /// </summary>
    /// <returns>
    /// The tracked endpoint while the resource still has it, which follows renames such as
    /// <c>WithEndpoint("http", e =&gt; e.Name = "api")</c>; otherwise an endpoint that replaced it under its original
    /// name; otherwise <see langword="null"/>, meaning the app removed the endpoint and owns the listening address.
    /// </returns>
    internal static EndpointReference? ResolveHttpEndpoint(IResourceWithEndpoints resource)
    {
        if (!resource.TryGetLastAnnotation<FunctionsHttpEndpointAnnotation>(out var tracked))
        {
            return null;
        }

        if (resource.Annotations.Contains(tracked.Endpoint))
        {
            return new EndpointReference(resource, tracked.Endpoint);
        }

        var replacement = resource.Annotations
            .OfType<EndpointAnnotation>()
            .FirstOrDefault(endpoint => StringComparers.EndpointAnnotationName.Equals(endpoint.Name, tracked.OriginalName));
        return replacement is null ? null : new EndpointReference(resource, replacement);
    }

    internal static void ConfigureReplicas(IResourceBuilder<AzureFunctionsResource> builder)
    {
        var resource = builder.Resource;
        // Replicas reconfigure only the endpoint created for the Functions host, never a replacement for it.
        var endpoint = resource.Annotations.OfType<FunctionsHttpEndpointAnnotation>().Single().Endpoint;
        // A final action of the before-start step runs after all BeforeStartEvent subscribers, so it sees endpoint and
        // launch profile changes that their callbacks make, and before DCP creates the replicas. The replica count itself
        // must be set before the application starts: DCP fixes its instances before any before-start callback runs.
        builder.ApplicationBuilder.Pipeline.WithFinalAction(WellKnownPipelineSteps.BeforeStart, context =>
        {
            if (!context.Model.Resources.Contains(resource) || resource.GetReplicaCount() <= 1)
            {
                return Task.CompletedTask;
            }

            var arguments = CommandLineArgsParser.Parse(
                resource.GetEffectiveLaunchProfile()?.LaunchProfile.CommandLineArgs ?? string.Empty);
            var options = Parse(arguments);
            if (options.Port is not int port)
            {
                return Task.CompletedTask;
            }

            if (!resource.Annotations.Contains(endpoint))
            {
                throw new DistributedApplicationException(
                    $"Azure Functions resource '{resource.Name}' cannot replicate a fixed-port launch profile after its Functions endpoint has been removed.");
            }

            // Only replace the fixed listener inferred from the profile, not a different target port
            // explicitly configured by the application. The application may already have enabled the
            // proxy, for example with WithEndpoint("http", e => e.IsProxied = true), which keeps the
            // inferred target port. DCP rejects any fixed target port for multiple replicas, so clear
            // that one too.
            var replaceProfileListener = endpoint.TargetPort == port && (endpoint.IsProxied || endpoint.Port == port);
            if (!replaceProfileListener && (!endpoint.IsProxied || endpoint.TargetPort is not null))
            {
                return Task.CompletedTask;
            }

            // Each replica's host receives its own port, so the profile's port options are replaced below.
            if (options.CombinedPortOption)
            {
                throw new DistributedApplicationException(
                    $"Azure Functions resource '{resource.Name}' can't run multiple replicas because its launch profile sets the port " +
                    "with a single-dash option name longer than one letter, such as -port. Core Tools splits that name into single-letter " +
                    "options, and Aspire can't replace the port for each replica without dropping the others. Use --port or -p instead.");
            }

            if (replaceProfileListener)
            {
                endpoint.IsProxied = true;
                endpoint.TargetPort = null;
            }

            // A profile such as "--port 7071 --useHttps" now describes the public
            // proxy port. Supply "--port <replica target> --useHttps" ourselves and
            // suppress the SDK/IDE's second application of the original profile.
            // Base .NET defaults have already captured its environment variables.
            builder.WithAnnotation(new ReplicatedLaunchProfileAnnotation(arguments, endpoint.Name, options), ResourceAnnotationMutationBehavior.Replace);
            builder.WithAnnotation(new ExcludeLaunchProfileAnnotation(), ResourceAnnotationMutationBehavior.Replace);
            return Task.CompletedTask;
        });

        builder.WithArgs(context =>
        {
            if (!resource.TryGetLastAnnotation<ReplicatedLaunchProfileAnnotation>(out var profile))
            {
                return;
            }

            context.Args.Add("--port");
            context.Args.Add(resource.GetEndpoint(profile.EndpointName).Property(EndpointProperty.TargetPort));
            for (var index = 0; index < profile.Arguments.Count; index++)
            {
                if (!profile.Options.PortTokenIndexes.Contains(index))
                {
                    context.Args.Add(profile.Arguments[index]);
                }
            }
        });
    }

    internal static int? GetReplicatedProfilePort(AzureFunctionsResource resource) =>
        resource.TryGetLastAnnotation<ReplicatedLaunchProfileAnnotation>(out var profile) ? profile.Options.Port : null;

    internal static IReadOnlyList<string> NormalizeSdkRunArguments(
        AzureFunctionsResource resource,
        string runCommand,
        IReadOnlyList<string> runArguments)
    {
        var optionsStart = GetHostOptionsStart(runCommand, runArguments);
        var sdkHostArguments = runArguments.Skip(optionsStart).ToArray();
        var sdkOptions = Parse(sdkHostArguments);
        // The SDK's endpoint options are removed below, which would also drop the other options combined with the port.
        if (sdkOptions.CombinedPortOption)
        {
            throw new DistributedApplicationException(CombinedSdkPortOptionMessage);
        }

        if (sdkOptions.Invalid)
        {
            throw new DistributedApplicationException(EndpointConflictMessage);
        }

        if (sdkOptions.TokenIndexes.Count == 0)
        {
            return runArguments;
        }

        var launchProfileArguments = resource.TryGetLastAnnotation<ReplicatedLaunchProfileAnnotation>(out var profile)
            ? profile.Arguments
            : CommandLineArgsParser.Parse(resource.GetEffectiveLaunchProfile()?.LaunchProfile.CommandLineArgs ?? string.Empty);
        var launchProfileOptions = Parse(launchProfileArguments);
        var endpoint = ResolveHttpEndpoint(resource)?.EndpointAnnotation;
        // Core Tools listens on the endpoint's target port. A proxied endpoint without a fixed target port gets an
        // allocated listener port, so no fixed SDK port matches it, even one equal to the endpoint's public port.
        // Replicas are the exception: they turn the profile's port into the public port and validate against it,
        // like the IDE launcher does with the launch metadata's profile port.
        var endpointPort = GetReplicatedProfilePort(resource)
            ?? endpoint?.TargetPort
            ?? (endpoint is { IsProxied: false } ? endpoint.Port : null);
        var useHttps = string.Equals(endpoint?.UriScheme, "https", StringComparison.Ordinal);

        // The SDK options matched here are removed below, so the arguments that Aspire passes to Core Tools must
        // still supply each value. HTTPS, certificate, and password options come only from the launch profile, so an
        // SDK-only "--useHttps" would otherwise leave Core Tools serving HTTP behind an HTTPS endpoint.
        var conflicts =
            (sdkOptions.PortSpecified && (endpointPort is null || sdkOptions.Port != endpointPort)) ||
            (sdkOptions.UseHttpsSpecified && (sdkOptions.UseHttps != useHttps || sdkOptions.UseHttps != launchProfileOptions.UseHttps)) ||
            (sdkOptions.CertSpecified && (!launchProfileOptions.CertSpecified || sdkOptions.Cert != launchProfileOptions.Cert)) ||
            (sdkOptions.PasswordSpecified && (!launchProfileOptions.PasswordSpecified || sdkOptions.Password != launchProfileOptions.Password));
        if (conflicts)
        {
            throw new DistributedApplicationException(EndpointConflictMessage);
        }

        return runArguments
            .Where((_, index) => index < optionsStart || !sdkOptions.TokenIndexes.Contains(index - optionsStart))
            .ToArray();
    }

    private static int GetHostOptionsStart(string runCommand, IReadOnlyList<string> arguments)
    {
        var commandName = GetCommandName(runCommand);
        var index = 0;
        if (commandName is "cmd" or "cmd.exe")
        {
            if (arguments.Count < 2 ||
                !string.Equals(arguments[0], "/c", StringComparison.OrdinalIgnoreCase) ||
                !IsFuncCommand(arguments[1]))
            {
                throw new DistributedApplicationException(UnsupportedInvocationMessage);
            }

            index = 2;
        }
        else if (!IsFuncCommand(runCommand))
        {
            throw new DistributedApplicationException(UnsupportedInvocationMessage);
        }

        if (index < arguments.Count && string.Equals(arguments[index], "host", StringComparison.OrdinalIgnoreCase))
        {
            index++;
        }
        if (index >= arguments.Count || !string.Equals(arguments[index], "start", StringComparison.OrdinalIgnoreCase))
        {
            throw new DistributedApplicationException(UnsupportedInvocationMessage);
        }

        return index + 1;
    }

    private static bool IsFuncCommand(string command) =>
        GetCommandName(command) is "func" or "func.exe" or "func.cmd" or "func.bat" or "func.ps1";

    private static string GetCommandName(string command)
    {
        var normalized = command.Replace('\\', '/');
        return normalized[(normalized.LastIndexOf('/') + 1)..].ToLowerInvariant();
    }

    private static bool TryParseOptionValue(
        IReadOnlyList<string> arguments,
        int index,
        string argument,
        string[] names,
        out ParsedValue value)
    {
        foreach (var name in names)
        {
            if (argument == name)
            {
                var next = index + 1 < arguments.Count ? arguments[index + 1] : null;
                var consumedNext = next is not null && !IsCommandLineOption(next);
                value = new(consumedNext ? next : null, consumedNext);
                return true;
            }

            if (argument.StartsWith($"{name}=", StringComparison.Ordinal) ||
                argument.StartsWith($"{name}:", StringComparison.Ordinal))
            {
                value = new(argument[(name.Length + 1)..], ConsumedNext: false);
                return true;
            }
        }

        value = default;
        return false;
    }

    private static bool TryParseCombinedShortOptions(
        IReadOnlyList<string> arguments,
        int index,
        string argument,
        char shortName,
        out ParsedValue value)
    {
        // A single-dash argument whose name has more than one letter, such as "-port 7071" or "-tp=30", sets each of
        // its letters as a short option with the same value.
        var assignment = argument.IndexOfAny(['=', ':']);
        var optionName = assignment < 0 ? argument : argument[..assignment];
        if (optionName.Length < 3 || optionName[0] != '-' || optionName[1] == '-' || !optionName.Contains(shortName))
        {
            value = default;
            return false;
        }

        if (assignment >= 0)
        {
            value = new(argument[(assignment + 1)..], ConsumedNext: false);
            return true;
        }

        var next = index + 1 < arguments.Count ? arguments[index + 1] : null;
        var consumedNext = next is not null && !IsCommandLineOption(next);
        value = new(consumedNext ? next : null, consumedNext);
        return true;
    }

    private static bool TryParseBooleanOption(
        IReadOnlyList<string> arguments,
        int index,
        string argument,
        string name,
        out ParsedBoolean value)
    {
        if (argument == $"{name}+")
        {
            value = new(true, ConsumedNext: false);
            return true;
        }
        if (argument == $"{name}-")
        {
            value = new(false, ConsumedNext: false);
            return true;
        }
        if (!TryParseOptionValue(arguments, index, argument, [name], out var parsed))
        {
            value = default;
            return false;
        }

        if (parsed.Value is null)
        {
            value = new(true, ConsumedNext: false);
            return true;
        }

        if (TryParseBooleanValue(parsed.Value, out var boolean))
        {
            value = new(boolean, parsed.ConsumedNext);
            return true;
        }

        value = new(null, parsed.ConsumedNext);
        return true;
    }

    private static bool TryParseBooleanValue(string value, out bool result)
    {
        switch (value.ToLowerInvariant())
        {
            case "true":
            case "on":
            case "1":
                result = true;
                return true;
            case "false":
            case "off":
            case "0":
                result = false;
                return true;
            default:
                result = default;
                return false;
        }
    }

    private static bool IsCommandLineOption(string value) => value.StartsWith('-');

    private readonly record struct ParsedValue(string? Value, bool ConsumedNext);

    private readonly record struct ParsedBoolean(bool? Value, bool ConsumedNext);

    internal sealed class ParsedEndpointOptions
    {
        public int? Port { get; set; }

        public bool PortSpecified { get; set; }

        public bool UseHttps { get; set; }

        public bool UseHttpsSpecified { get; set; }

        public string? Cert { get; set; }

        public bool CertSpecified { get; set; }

        public string? Password { get; set; }

        public bool PasswordSpecified { get; set; }

        public bool Invalid { get; set; }

        /// <summary>
        /// Gets or sets a value indicating whether a single-dash option name longer than one letter, such as <c>-port</c>,
        /// sets the port. Core Tools splits such a name into single-letter options, so the port can't be removed or replaced
        /// without dropping the others.
        /// </summary>
        public bool CombinedPortOption { get; set; }

        public HashSet<int> TokenIndexes { get; } = [];

        public HashSet<int> PortTokenIndexes { get; } = [];
    }

    /// <summary>
    /// The Core Tools endpoint options that a launch profile sets: the port, or <see langword="null"/> when it sets
    /// none, and whether it enables HTTPS.
    /// </summary>
    internal readonly record struct LaunchProfileEndpointOptions(int? Port, bool UseHttps)
    {
        public static LaunchProfileEndpointOptions FromLaunchProfile(LaunchProfile? launchProfile)
        {
            var options = Parse(CommandLineArgsParser.Parse(launchProfile?.CommandLineArgs ?? string.Empty));
            return new(options.Port, options.UseHttps);
        }
    }

    private sealed class FunctionsHttpEndpointAnnotation(EndpointAnnotation endpoint, LaunchProfileEndpointOptions? launchProfileOptions) : IResourceAnnotation
    {
        public EndpointAnnotation Endpoint { get; } = endpoint;

        // Captured at creation because renaming an endpoint mutates its annotation.
        public string OriginalName { get; } = endpoint.Name;

        public LaunchProfileEndpointOptions? LaunchProfileOptions { get; } = launchProfileOptions;
    }

    private sealed class ReplicatedLaunchProfileAnnotation(
        IReadOnlyList<string> arguments,
        string endpointName,
        ParsedEndpointOptions options) : IResourceAnnotation
    {
        public IReadOnlyList<string> Arguments { get; } = arguments;

        public string EndpointName { get; } = endpointName;

        public ParsedEndpointOptions Options { get; } = options;
    }
}
