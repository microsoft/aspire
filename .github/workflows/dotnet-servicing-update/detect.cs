#!/usr/bin/env dotnet
// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Used by .github/workflows/dotnet-servicing-update.md.
//
// Reads the .NET servicing pins from the repository, reads the official release metadata for each
// .NET major version the repository targets, and reports whether a newer stable servicing release
// exists. The workflow's detect job uses `needs_update` to decide whether to start the agent; the
// agent job writes the same JSON to a file the agent reads, so the agent only ever sees these
// validated fields, never release-note text.

using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

if (args is not [var repoRoot, var outputPath])
{
    Console.Error.WriteLine("Usage: dotnet run detect.cs -- <repo-root> <output-json>");
    return 2;
}

try
{
    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
    var result = await ServicingDetector.DetectAsync(Path.GetFullPath(repoRoot), major => ReleaseMetadata.FetchAsync(http, major));

    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputPath))!);
    await File.WriteAllTextAsync(outputPath, JsonSerializer.Serialize(result, ServicingDetector.JsonOptions) + "\n");
    foreach (var line in result.Lines)
    {
        Console.WriteLine($".NET {line.Major}: runtime {line.CurrentRuntime ?? "(unknown)"} -> {line.TargetRuntime}, SDK {line.CurrentSdk} -> {line.TargetSdk}{(line.NeedsUpdate ? "" : " (current)")}");
    }

    if (Environment.GetEnvironmentVariable("GITHUB_OUTPUT") is { Length: > 0 } githubOutput)
    {
        await File.AppendAllTextAsync(githubOutput, $"needs_update={(result.NeedsUpdate ? "true" : "false")}\n");
    }

    return 0;
}
catch (Exception error) when (error is InvalidDataException or HttpRequestException or TaskCanceledException or IOException or JsonException)
{
    Console.Error.WriteLine($"::error::{error.Message}");
    return 1;
}

/// <summary>One .NET major version the repository services.</summary>
/// <param name="Kind"><c>previous</c> for a multi-targeted older line; <c>current</c> for the line whose SDK builds the repository.</param>
internal sealed record ServicingLine(int Major, string Kind, string? CurrentRuntime, string CurrentSdk);

internal sealed record ServicingTarget(
    int Major,
    string Kind,
    string? CurrentRuntime,
    string? TargetRuntime,
    string CurrentSdk,
    string TargetSdk,
    string ReleaseDate,
    bool Security,
    bool SdkBandAvailable,
    bool NeedsUpdate);

internal sealed record DetectionResult(bool NeedsUpdate, IReadOnlyList<ServicingTarget> Lines);

internal static partial class ServicingDetector
{
    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    // Each part is bounded so System.Version can parse it.
    [GeneratedRegex(@"\A[0-9]{1,9}\.[0-9]{1,9}\.[0-9]{1,9}\z")]
    private static partial Regex StableVersion();

    [GeneratedRegex(@"\A[0-9]{4}-[0-9]{2}-[0-9]{2}\z")]
    private static partial Regex ReleaseDate();

    // Matches, for example:
    //   <DotNetRuntimeNet10VersionForTesting>10.0.16</DotNetRuntimeNet10VersionForTesting>
    [GeneratedRegex(@"<DotNetRuntimeNet(?<major>[0-9]+)VersionForTesting>(?<version>[^<]*)</DotNetRuntimeNet\k<major>VersionForTesting>")]
    private static partial Regex RuntimeForTesting();

    public static bool IsStableVersion(string? value) => value is not null && StableVersion().IsMatch(value);

    public static int CompareVersions(string left, string right) => Version.Parse(left).CompareTo(Version.Parse(right));

    // SDK feature bands: 11.0.101 and 11.0.105 are both band 1 (1xx); 10.0.405 is band 4.
    public static int FeatureBand(string sdkVersion) => Version.Parse(sdkVersion).Build / 100;

    /// <summary>
    /// Reads the servicing lines from the repository. The current line is the major version of the
    /// stable SDK in global.json; earlier lines are each <c>DotNetRuntimeNet&lt;N&gt;VersionForTesting</c>
    /// property in eng/Versions.props, paired with its <c>DotNetSdkNet&lt;N&gt;VersionForTesting</c>.
    /// A prerelease SDK in global.json (for example during a preview cycle) has no servicing line
    /// and is skipped.
    /// </summary>
    public static List<ServicingLine> ReadRepositoryPins(string repoRoot)
    {
        var versionsProps = File.ReadAllText(Path.Combine(repoRoot, "eng", "Versions.props"));
        var globalJson = JsonNode.Parse(File.ReadAllText(Path.Combine(repoRoot, "global.json")));
        var lines = new List<ServicingLine>();
        foreach (Match match in RuntimeForTesting().Matches(versionsProps))
        {
            var major = int.Parse(match.Groups["major"].Value, System.Globalization.CultureInfo.InvariantCulture);
            var runtime = match.Groups["version"].Value.Trim();
            var sdk = ReadProperty(versionsProps, $"DotNetSdkNet{major}VersionForTesting");
            if (IsStableVersion(runtime) && IsStableVersion(sdk))
            {
                lines.Add(new(major, "previous", runtime, sdk!));
            }
        }

        var currentSdk = globalJson?["sdk"]?["version"]?.GetValue<string>();
        if (IsStableVersion(currentSdk))
        {
            var major = Version.Parse(currentSdk!).Major;
            // The .NET <major> framework packages flow through eng/Version.Details.xml with
            // canonical properties; System.Text.Json is part of every servicing release.
            var runtime = ReadProperty(versionsProps, "SystemTextJsonVersion");
            if (!lines.Any(line => line.Major == major))
            {
                lines.Add(new(major, "current", IsStableVersion(runtime) ? runtime : null, currentSdk!));
            }
        }

        return [.. lines.OrderBy(line => line.Major)];
    }

    /// <summary>
    /// Selects the target release for one servicing line from its releases.json document. Only the
    /// <c>latest-release</c> entry is used, and every value is validated before it is returned, so
    /// nothing else from the metadata reaches the workflow. The relevant shape:
    /// <code>
    /// { "latest-release": "10.0.16",
    ///   "releases": [ { "release-version": "10.0.16", "release-date": "2026-12-08", "security": true,
    ///                   "sdks": [ { "version": "10.0.405" }, { "version": "10.0.116" } ] } ] }
    /// </code>
    /// </summary>
    public static ServicingTarget SelectTarget(ServicingLine line, JsonNode? metadata)
    {
        var latest = metadata?["latest-release"] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
        if (!IsStableVersion(latest) || Version.Parse(latest!).Major != line.Major)
        {
            throw new InvalidDataException($"Release metadata for .NET {line.Major} has no stable latest release.");
        }

        var release = (metadata!["releases"] as JsonArray ?? [])
            .FirstOrDefault(entry => entry?["release-version"] is JsonValue version && version.TryGetValue<string>(out var v) && v == latest)
            ?? throw new InvalidDataException($"Release metadata for .NET {line.Major} does not list {latest}.");

        var releaseDate = release["release-date"] is JsonValue date && date.TryGetValue<string>(out var d) ? d : "";
        if (!ReleaseDate().IsMatch(releaseDate))
        {
            throw new InvalidDataException($"Release metadata for .NET {latest} has an invalid release date.");
        }

        // Stay on the SDK feature band the repository already uses; moving to a new band is a
        // deliberate change, not servicing.
        var band = FeatureBand(line.CurrentSdk);
        var targetSdk = (release["sdks"] as JsonArray ?? [])
            .Select(entry => entry?["version"] is JsonValue version && version.TryGetValue<string>(out var v) ? v : null)
            .Where(version => IsStableVersion(version) && Version.Parse(version!).Major == line.Major && FeatureBand(version!) == band)
            .Select(version => version!)
            .OrderBy(version => Version.Parse(version))
            .LastOrDefault();

        var runtimeNewer = line.CurrentRuntime is null || CompareVersions(latest!, line.CurrentRuntime) > 0;
        var sdkNewer = targetSdk is not null && CompareVersions(targetSdk, line.CurrentSdk) > 0;
        return new(
            line.Major,
            line.Kind,
            line.CurrentRuntime,
            runtimeNewer ? latest : line.CurrentRuntime,
            line.CurrentSdk,
            sdkNewer ? targetSdk! : line.CurrentSdk,
            releaseDate,
            release["security"] is JsonValue security && security.TryGetValue<bool>(out var s) && s,
            targetSdk is not null,
            runtimeNewer || sdkNewer);
    }

    public static async Task<DetectionResult> DetectAsync(string repoRoot, Func<int, Task<JsonNode?>> readMetadata)
    {
        var pins = ReadRepositoryPins(repoRoot);
        if (pins.Count == 0)
        {
            throw new InvalidDataException("No .NET servicing pins were found in eng/Versions.props or global.json.");
        }

        var lines = new List<ServicingTarget>();
        foreach (var line in pins)
        {
            lines.Add(SelectTarget(line, await readMetadata(line.Major).ConfigureAwait(false)));
        }

        return new(lines.Any(line => line.NeedsUpdate), lines);
    }

    private static string? ReadProperty(string text, string name)
    {
        var match = Regex.Match(text, $"<{name}>([^<]*)</{name}>");
        return match.Success ? match.Groups[1].Value.Trim() : null;
    }
}

internal static class ReleaseMetadata
{
    // Published with every .NET release; see https://github.com/dotnet/core/tree/main/release-notes.
    public static async Task<JsonNode?> FetchAsync(HttpClient http, int major)
    {
        var url = $"https://builds.dotnet.microsoft.com/dotnet/release-metadata/{major}.0/releases.json";
        const int attempts = 3;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var response = await http.GetAsync(url).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                return JsonNode.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
            }
            catch (Exception error) when (attempt < attempts && error is HttpRequestException or TaskCanceledException)
            {
                await Task.Delay(TimeSpan.FromSeconds(attempt * 5)).ConfigureAwait(false);
            }
        }
    }
}
