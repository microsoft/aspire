// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json;

namespace Aspire.Shared;

/// <summary>
/// Features that a Dashboard build declares in <see cref="FileName"/>, a file published next to the Dashboard executable.
/// </summary>
/// <remarks>
/// An AppHost can launch a Dashboard that is older than its Hosting version, for example the Dashboard bundled with an
/// older Aspire CLI, or the Dashboard package that follows the Aspire.Hosting.AppHost version while Aspire.Hosting is newer.
/// Hosting reads this file before starting the Dashboard to verify that the Dashboard supports the features it relies on.
/// A file is used instead of the Dashboard version because single-file Dashboard executables on Linux and macOS don't
/// have readable version resources. Dashboards released before this file existed don't have it, so they declare nothing.
/// </remarks>
internal static class DashboardCapabilities
{
    public const string FileName = "aspire-dashboard.capabilities.json";

    /// <summary>
    /// The Dashboard opens a run that its AppHost reserved, instead of creating its own run.
    /// </summary>
    public const string HostReservedRun = "host-reserved-run";

    private const string CapabilitiesPropertyName = "capabilities";

    /// <summary>
    /// Gets the directory that contains the capabilities file for the Dashboard launched from <paramref name="dashboardPath"/>.
    /// </summary>
    public static string GetDashboardDirectory(string dashboardPath)
    {
        var fullPath = Path.GetFullPath(dashboardPath);
        var directory = Path.GetDirectoryName(fullPath) ?? fullPath;

        // "aspire-managed dashboard" forwards to the native Dashboard in the bundle's sibling dashboard directory.
        return BundleDiscovery.IsAspireManagedBinary(fullPath)
            ? Path.GetFullPath(Path.Combine(directory, "..", BundleDiscovery.DashboardDirectoryName))
            : directory;
    }

    /// <summary>
    /// Reads the capabilities declared by the Dashboard in <paramref name="dashboardDirectory"/>.
    /// A missing or unreadable file declares no capabilities.
    /// </summary>
    public static HashSet<string> Read(string dashboardDirectory)
    {
        // The file has the shape:
        //   { "capabilities": [ "host-reserved-run" ] }
        // Unknown properties and capability names are ignored, so newer Dashboards can declare more.
        var capabilities = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            using var stream = File.OpenRead(Path.Combine(dashboardDirectory, FileName));
            using var document = JsonDocument.Parse(stream);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty(CapabilitiesPropertyName, out var values) &&
                values.ValueKind == JsonValueKind.Array)
            {
                foreach (var value in values.EnumerateArray())
                {
                    if (value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } capability)
                    {
                        capabilities.Add(capability);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
        }

        return capabilities;
    }
}
