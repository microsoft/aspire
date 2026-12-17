// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json;
using System.Text.Json.Serialization;

namespace Aspire.Shared;

/// <summary>Resolves retained Dashboard run identities without opening telemetry databases.</summary>
internal static class DashboardRunHistory
{
    internal const int SchemaVersion = 31;
    internal const string PublicationLogCategory = "Aspire.Dashboard.Data.DashboardRunStore";
    internal const int PublicationLogEventId = 1;
    internal const string AppHostPathMetadataKey = "appHostPath";
    internal const string GitCommitMetadataKey = "gitCommit";
    internal const string GitIsDirtyMetadataKey = "gitIsDirty";
    internal const string GitRepositoryMetadataKey = "gitRepository";
    internal const string GitBranchMetadataKey = "gitBranch";
    internal static DashboardRunHistoryJsonContext MetadataJson { get; } = new(new JsonSerializerOptions
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    });
    internal static DashboardRunHistoryJsonContext CatalogJson { get; } = new(new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });

    public static string GetDataRoot(string? directory) => Path.GetFullPath(
        !string.IsNullOrWhiteSpace(directory) ? directory :
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ASPIRE_DASHBOARD_DATA_DIRECTORY")) ? Environment.GetEnvironmentVariable("ASPIRE_DASHBOARD_DATA_DIRECTORY")! :
        Path.Combine(AspireHomeDirectory.GetDefault(), "dashboard"));

    public static string GetRunsDirectory(string? directory) => Path.Combine(GetDataRoot(directory), "runs");

    public static void ValidateRunId(string id)
    {
        ArgumentNullException.ThrowIfNull(id);
        if (id.Length is < 1 or > 64 || !IsAlphaNumeric(id[0]) || !IsAlphaNumeric(id[^1]) ||
            id.Any(c => !IsAlphaNumeric(c) && c is not '-' and not '_'))
        {
            throw new ArgumentException("Run IDs must contain 1-64 ASCII letters, digits, hyphens or underscores, and start and end with a letter or digit.", nameof(id));
        }
    }

    private static bool IsAlphaNumeric(char c) => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9';

    public static string GetRunLockPath(string runDirectory) =>
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(runDirectory))!, Path.GetFileName(runDirectory).ToUpperInvariant() + ".lock");

    public static string? FindRunDirectory(string? directory, string runId)
    {
        ValidateRunId(runId);
        try
        {
            return Directory.EnumerateDirectories(GetRunsDirectory(directory))
                .FirstOrDefault(path => string.Equals(Path.GetFileName(path), runId, StringComparison.OrdinalIgnoreCase));
        }
        catch (DirectoryNotFoundException)
        {
            ThrowIfRootIsFile(directory);
            return null;
        }
    }

    internal static bool IsLockContention(IOException ex) => (ex.HResult & 0xffff) is 32 or 33 or 11;

    public static IReadOnlyList<DashboardRunInfo> ReadRuns(string? directory, string? appHostPath, Func<string, string>? resolveAppHostPath = null)
    {
        var filter = CreateAppHostPathFilter(appHostPath, resolveAppHostPath);
        var runs = new List<DashboardRunInfo>();
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var path in Directory.EnumerateDirectories(GetRunsDirectory(directory)))
            {
                var metadata = ReadMetadata(path);
                if (metadata is not null && MatchesAppHost(metadata, filter))
                {
                    if (!ids.Add(metadata.RunId))
                    {
                        throw new InvalidDataException($"Multiple retained runs have the identity '{metadata.RunId}'.");
                    }
                    runs.Add(ToInfo(metadata));
                }
            }
        }
        catch (DirectoryNotFoundException)
        {
            ThrowIfRootIsFile(directory);
            // A missing root, or a root removed during enumeration, contains no retained runs.
        }

        return runs.OrderByDescending(r => r.StartedAtUtc).ThenBy(r => r.RunId, StringComparer.Ordinal).ToArray();
    }

    private static void ThrowIfRootIsFile(string? directory)
    {
        if (File.Exists(GetDataRoot(directory)) || File.Exists(GetRunsDirectory(directory)))
        {
            throw new IOException("The Dashboard data root or runs directory is a file.");
        }
    }

    public static DashboardRunMetadata? ReadRun(string? directory, string runId, string? appHostPath, Func<string, string>? resolveAppHostPath = null)
    {
        var filter = CreateAppHostPathFilter(appHostPath, resolveAppHostPath);
        var path = FindRunDirectory(directory, runId);
        var metadata = path is null ? null : ReadMetadata(path);

        return metadata is not null && MatchesAppHost(metadata, filter) ? metadata : null;
    }

    private static (string? Literal, string? Canonical) CreateAppHostPathFilter(string? path, Func<string, string>? resolveAppHostPath)
    {
        if (path is null)
        {
            return default;
        }
        if (!Path.IsPathFullyQualified(path))
        {
            throw new ArgumentException("AppHost path must be absolute.", nameof(path));
        }

        var fullPath = Path.GetFullPath(path);
        return (fullPath, resolveAppHostPath?.Invoke(fullPath));
    }

    private static bool MatchesAppHost(DashboardRunMetadata metadata, (string? Literal, string? Canonical) filter)
    {
        if (filter.Literal is null)
        {
            return true;
        }

        var appHostPath = GetAppHostPath(metadata.Metadata);
        if (appHostPath is null)
        {
            return false;
        }

        var fullPath = Path.GetFullPath(appHostPath);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(fullPath, filter.Literal, comparison) || string.Equals(fullPath, filter.Canonical, comparison);
    }

    internal static string? GetAppHostPath(IReadOnlyDictionary<string, string> metadata) =>
        metadata.FirstOrDefault(entry => string.Equals(entry.Key, AppHostPathMetadataKey, StringComparison.OrdinalIgnoreCase)).Value;

    internal static DashboardRunMetadata? ReadMetadata(string runDirectory)
    {
        try
        {
            // Persisted metadata is camelCase, e.g. {"runId":"incident-42","schemaVersion":31,...}.
            // Case-insensitive property binding also reads older PascalCase publications.
            // Only an absent publication is ignored; malformed published JSON and permission failures are errors.
            var metadata = JsonSerializer.Deserialize(File.ReadAllText(Path.Combine(runDirectory, "run.json")), MetadataJson.DashboardRunMetadata)
                ?? throw new InvalidDataException($"Invalid Dashboard run metadata in '{runDirectory}'.");
            // Older run.json files stored {"AppHostPath":"...","GitCommit":"...","GitIsDirty":true}
            // at the root. Import these into Metadata without replacing explicitly nested values.
            foreach (var (legacyName, key) in new[]
            {
                ("AppHostPath", AppHostPathMetadataKey),
                ("GitCommit", GitCommitMetadataKey),
                ("GitIsDirty", GitIsDirtyMetadataKey)
            })
            {
                if (metadata.ExtensionData?.Remove(legacyName, out var value) == true && value.ValueKind != JsonValueKind.Null)
                {
                    var text = value.ValueKind switch
                    {
                        JsonValueKind.String => value.GetString()!,
                        JsonValueKind.True or JsonValueKind.False when key == GitIsDirtyMetadataKey => value.GetRawText(),
                        _ => throw new InvalidDataException($"Invalid Dashboard run metadata '{legacyName}' in '{runDirectory}'.")
                    };
                    metadata.Metadata.TryAdd(key, text);
                }
            }
            ValidateRunId(metadata.RunId);
            var appHostPath = GetAppHostPath(metadata.Metadata);
            if (!string.Equals(metadata.RunId, Path.GetFileName(runDirectory), StringComparison.Ordinal) ||
                metadata.SchemaVersion < 1 || metadata.StartedAtUtc == default ||
                metadata.DatabaseFileName != "dashboard.db" ||
                metadata.Metadata.Any(entry => entry.Value is null) ||
                appHostPath is not null && !Path.IsPathFullyQualified(appHostPath))
            {
                throw new InvalidDataException($"Invalid Dashboard run metadata in '{runDirectory}'.");
            }

            return metadata;
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            throw new InvalidDataException($"Invalid Dashboard run metadata in '{runDirectory}'.", ex);
        }
    }

    internal static DashboardRunInfo ToInfo(DashboardRunMetadata m) => new(
        m.RunId, m.ApplicationName, m.StartedAtUtc, m.EndedAtUtc, m.CleanShutdown,
        m.SchemaVersion == SchemaVersion, m.IsPinned, m.Metadata);
}

/// <summary>Persisted publication metadata, including the original startup provenance.</summary>
internal sealed record DashboardRunMetadata
{
    public required int SchemaVersion { get; init; }
    public required string RunId { get; init; }
    public required DateTimeOffset StartedAtUtc { get; init; }
    public DateTimeOffset? EndedAtUtc { get; init; }
    public bool CleanShutdown { get; init; }
    public string? ApplicationName { get; init; }
    public required string DatabaseFileName { get; init; }
    public bool IsPinned { get; init; }
    private Dictionary<string, string> _metadata = new(StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, string> Metadata
    {
        get => _metadata;
        // JSON dictionary deserialization otherwise replaces the case-insensitive comparer.
        init => _metadata = new(value, StringComparer.OrdinalIgnoreCase);
    }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; init; }
}

/// <summary>Public catalog projection; deliberately excludes paths to data and security policy.</summary>
internal sealed record DashboardRunInfo(
    string RunId, string? ApplicationName, DateTimeOffset StartedAtUtc,
    DateTimeOffset? EndedAtUtc, bool CleanShutdown, bool IsCompatible, bool IsPinned,
    Dictionary<string, string> Metadata)
{
    public Dictionary<string, string> Metadata { get; init; } = new(Metadata, StringComparer.OrdinalIgnoreCase);
}

/// <summary>Structured state for successful Dashboard run-publication log events.</summary>
internal sealed record DashboardRunPublication(string? RunId, string? DataDirectory);

/// <summary>A requested run identity already belongs to another execution.</summary>
internal sealed class DashboardRunIdAlreadyExistsException(string runId, string dataDirectory, Exception? innerException = null)
    : InvalidOperationException($"Run ID '{runId}' already exists or is reserved in Dashboard data directory '{dataDirectory}'. Choose another run ID or omit it to generate a new ID.", innerException)
{
    public string RunId { get; } = runId;
    public string DataDirectory { get; } = dataDirectory;
}

[JsonSerializable(typeof(DashboardRunMetadata))]
[JsonSerializable(typeof(DashboardRunInfo))]
[JsonSerializable(typeof(DashboardRunInfo[]))]
[JsonSerializable(typeof(DashboardRunPublication))]
internal sealed partial class DashboardRunHistoryJsonContext : JsonSerializerContext;
