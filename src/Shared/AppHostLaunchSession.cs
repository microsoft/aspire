// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Hosting.Utils;
using Microsoft.Extensions.Configuration;

namespace Aspire.Shared;

/// <summary>
/// The kinds of tools that launch an AppHost.
/// </summary>
internal enum AppHostLauncherKind
{
    /// <summary>No debug session, for example when <c>dotnet run</c> or a test host starts the AppHost.</summary>
    None,

    /// <summary>An IDE with a debug session, such as Visual Studio or the Aspire VS Code extension.</summary>
    Ide,

    /// <summary>
    /// The .NET SDK's <c>dotnet watch</c>, which hosts a debug session without capabilities and builds every project
    /// it launches itself.
    /// </summary>
    DotnetWatch,
}

/// <summary>
/// Describes the tool that launched the AppHost and the debug session it hosts, as the AppHost's configuration reports
/// them.
/// </summary>
/// <param name="Launcher">The kind of tool that launched the AppHost.</param>
/// <param name="Capabilities">
/// The launch configurations and capabilities in <c>DEBUG_SESSION_INFO</c>, or <see langword="null"/> when the session
/// sends none.
/// </param>
internal readonly record struct AppHostLaunchSession(
    AppHostLauncherKind Launcher,
    IReadOnlyCollection<string>? Capabilities)
{
    private const string DebugSessionPortVariable = "DEBUG_SESSION_PORT";
    private const string DebugSessionInfoVariable = "DEBUG_SESSION_INFO";
    private const string DotnetWatchVariable = "DOTNET_WATCH";

    /// <summary>
    /// Reads the launch session from the AppHost's configuration.
    /// </summary>
    public static AppHostLaunchSession FromConfiguration(IConfiguration configuration)
    {
        if (string.IsNullOrEmpty(configuration[DebugSessionPortVariable]))
        {
            return new(AppHostLauncherKind.None, Capabilities: null);
        }

        // A payload that is missing or can't be parsed advertises no capabilities.
        DebugSessionInfoParser.TryGetSupportedLaunchConfigurations(
            configuration[DebugSessionInfoVariable],
            out var capabilities);

        // `dotnet watch` sets DEBUG_SESSION_PORT and DOTNET_WATCH for the AppHost it runs, but not DEBUG_SESSION_INFO.
        // Visual Studio versions that send no DEBUG_SESSION_INFO don't set DOTNET_WATCH. A session that sends
        // capabilities belongs to an IDE, so its capabilities decide how resources launch even if DOTNET_WATCH is set.
        // https://github.com/dotnet/sdk/blob/e0fd7ebdbe751e8bdd43a0b5a58cd7998fe98920/src/Dotnet.Watch/AspireService/AspireServerService.cs#L32-L34
        var launcher = capabilities is null && configuration.GetBool(DotnetWatchVariable) is true
            ? AppHostLauncherKind.DotnetWatch
            : AppHostLauncherKind.Ide;
        return new(launcher, capabilities);
    }

    /// <summary>
    /// Determines whether the debug session advertises <paramref name="capability"/>.
    /// </summary>
    public bool Supports(string capability) =>
        Capabilities?.Contains(capability, StringComparer.Ordinal) is true;
}
