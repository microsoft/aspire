// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aspire.TestTools;

namespace CiHealth;

internal static partial class GitHubEvidence
{
    private const long MaxCompressedBytes = 250L * 1024 * 1024;
    private const long MaxUncompressedBytes = 1024L * 1024 * 1024;
    private const long MaxEntryBytes = 256L * 1024 * 1024;
    private const int MaxArchiveEntries = 25_000;
    private static readonly TimeSpan s_inspectionTime = TimeSpan.FromSeconds(180);
    private static readonly uint[] s_crcTable = CreateCrcTable();

    private static async Task<(JsonObject Evidence, bool VerifiedAggregate)> InspectArtifactsAsync(
        JsonObject[] artifacts, AttemptWindow? window, long runId, long? attempt, bool requireLogIdentity,
        Func<long, string, long, CancellationToken, Task<long>> downloadArtifact, TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (window is null || artifacts.Length == 0)
        {
            var reason = window is null ? "missing_attempt_window" : "missing_artifact";
            return (WithCompleteness(Evidence(reason, 0), [reason]), false);
        }
        // Keep these in the artifact digest for cache compatibility, but never
        // inspect runsheet metadata as if it were a test-report archive.
        if (artifacts.All(artifact => IsInfrastructureArtifact(Text(artifact["name"]))))
        {
            return (WithCompleteness(Evidence("missing_artifact", 0), ["missing_artifact"]), false);
        }

        var availableSourceNames = artifacts.Where(artifact =>
                Priority(artifact) == 1 && !IsInfrastructureArtifact(Text(artifact["name"])) &&
                (artifact["expired"] is not JsonValue expiry ||
                 !expiry.TryGetValue<bool>(out var expired) || !expired) &&
                window.Value.Contains(Text(artifact["created_at"])))
            .Select(artifact => Text(artifact["name"]))
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);
        using var deadline = new CancellationTokenSource(s_inspectionTime, timeProvider);
        using var downloadCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        var budget = new ArchiveBudget(timeProvider, deadline.Token);
        var inLogs = false;
        var failed = 0;
        var aggregateFailed = 0;
        HashSet<CaseDigest>? completeAggregateFailures = null;
        Dictionary<long, string>? coveredArtifacts = null;
        var missingAggregateSources = false;
        var findings = new Findings();
        var seenFailures = new HashSet<CaseDigest>();
        DirectoryInfo? staging = null;
        try
        {
            foreach (var artifact in artifacts)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (IsInfrastructureArtifact(Text(artifact["name"])))
                {
                    continue;
                }
                // The listing is run-wide. Once the selected aggregate establishes
                // coverage, a later rerun cannot create gaps in that attempt.
                if (coveredArtifacts is not null && window.Value.EndsBefore(Text(artifact["created_at"])))
                {
                    continue;
                }
                if (budget.TimedOut)
                {
                    findings.Add("collection_time_limit");
                    break;
                }

                var isAggregate = Priority(artifact) == 0;
                if (!isAggregate && coveredArtifacts is not null &&
                    Integer(artifact["id"]) is { } coveredId &&
                    coveredArtifacts.TryGetValue(coveredId, out var coveredName) &&
                    Text(artifact["name"]) == coveredName)
                {
                    continue;
                }
                if (!isAggregate && !inLogs)
                {
                    // Aggregates and logs can overlap, so retain their separate lower
                    // bounds and take the maximum rather than adding them.
                    inLogs = true;
                    seenFailures.Clear();
                }
                missingAggregateSources |= !isAggregate && coveredArtifacts is not null;

                if (artifact["expired"] is JsonValue expiry && expiry.TryGetValue<bool>(out var expired) && expired)
                {
                    findings.Add("expired_artifact");
                    continue;
                }
                if (!window.Value.Contains(Text(artifact["created_at"])))
                {
                    findings.Add("artifact_outside_attempt");
                    continue;
                }
                if (Integer(artifact["size_in_bytes"]) is not { } size || size < 0 ||
                    Integer(artifact["id"]) is not { } id || id <= 0)
                {
                    throw new InvalidDataException("Invalid GitHub artifact ID or size metadata.");
                }
                if (size > budget.CompressedRemaining)
                {
                    findings.Add("archive_size_limit");
                    continue;
                }
                if (isAggregate)
                {
                    seenFailures.Clear();
                }

                staging ??= Directory.CreateTempSubdirectory("ci-health-evidence-");
                var path = Path.Combine(staging.FullName, "archive.zip");
                ArchiveResult result;
                try
                {
                    var count = await DownloadWithBodyRetryAsync(id, path, budget, downloadArtifact, downloadCancellation.Token).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (budget.TimedOut)
                    {
                        findings.Add("collection_time_limit");
                        break;
                    }
                    if (count > budget.CompressedRemaining)
                    {
                        findings.Add("archive_size_limit");
                        break;
                    }

                    using var file = File.OpenRead(path);
                    if (file.Length > budget.CompressedRemaining)
                    {
                        findings.Add("archive_size_limit");
                        break;
                    }
                    budget.CompressedRemaining -= file.Length;
                    result = ReadArchive(file, window.Value, budget, seenFailures, isAggregate, runId, attempt,
                        requireLogIdentity, cancellationToken);
                }
                catch (GitHubApiException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
                {
                    // GitHub can delete or expire the artifact between listing and download.
                    cancellationToken.ThrowIfCancellationRequested();
                    findings.Add("expired_artifact");
                    continue;
                }
                catch (GitHubApiException ex) when (ex.DownloadFailure == GitHubDownloadFailure.ResponseBody)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    // A truncated ZIP cannot be parsed. Use the published reason
                    // the existing snapshot reader already understands.
                    findings.Add("malformed_archive");
                    continue;
                }
                catch (GitHubApiException ex) when (ex.DownloadFailure == GitHubDownloadFailure.SizeLimit)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    findings.Add("archive_size_limit");
                    break;
                }
                catch (OperationCanceledException) when (budget.TimedOut)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    findings.Add("collection_time_limit");
                    break;
                }
                finally
                {
                    File.Delete(path);
                }

                if (isAggregate)
                {
                    if (result.ParsedFiles > 0 && result.Incomplete.Count == 0 &&
                        (completeAggregateFailures is null || seenFailures.Count > completeAggregateFailures.Count))
                    {
                        completeAggregateFailures = new HashSet<CaseDigest>(seenFailures);
                    }
                    aggregateFailed = Math.Max(aggregateFailed, result.Failed);
                    seenFailures.Clear();
                    if (result.ParsedFiles > 0 && result.Incomplete.Count == 0)
                    {
                        if (!result.MarkerPresent)
                        {
                            // Older producers could silently publish a partial aggregate.
                            findings.Add("unverifiable_provenance");
                            if (result.Failed > 0)
                            {
                                // A positive legacy aggregate is already a useful lower bound;
                                // avoid reading its potentially large log set.
                                break;
                            }
                        }
                        if (result.ExpectedSources is { } expectedSources &&
                            expectedSources.Any(source => !availableSourceNames.Contains(source)))
                        {
                            findings.Add("missing_artifact");
                        }
                        if (result.CoveredArtifacts is not null)
                        {
                            coveredArtifacts = result.CoveredArtifacts;
                            if (result.MarkerIncomplete)
                            {
                                findings.Add("unverifiable_provenance");
                            }
                        }
                    }
                    if (result.Failed == 0 || result.Incomplete.Count != 0)
                    {
                        var reason = result.Incomplete.Order(StringComparer.Ordinal).FirstOrDefault() ?? result.Reason;
                        findings.Add(reason, result.Incomplete);
                    }
                    continue;
                }

                failed += result.Failed;
                if (result.Failed == 0 || result.Incomplete.Count != 0)
                {
                    findings.Add(result.Reason, result.Incomplete);
                }
                if (result.Failed == 0 && result.Reason is "archive_uncompressed_size_limit" or "archive_entry_limit" or
                    "archive_entry_size_limit" or "collection_time_limit")
                {
                    break;
                }
            }

            // Report identities can differ even for the same test. If a log failure
            // isn't represented in the aggregate, their overlap is uncertain.
            if (missingAggregateSources || (completeAggregateFailures is not null && !seenFailures.IsSubsetOf(completeAggregateFailures)))
            {
                findings.Add("missing_artifact");
            }
            failed = Math.Max(failed, aggregateFailed);
            return (WithCompleteness(Evidence(failed > 0 ? "structured_failed_test" : findings.Best!, failed),
                findings.Incomplete), coveredArtifacts is not null);
        }
        finally
        {
            staging?.Delete();
        }
    }

    private static async Task<long> DownloadWithBodyRetryAsync(long id, string path, ArchiveBudget budget,
        Func<long, string, long, CancellationToken, Task<long>> downloadArtifact, CancellationToken cancellationToken)
    {
        for (var retry = 0; ; retry++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return await downloadArtifact(id, path, budget.CompressedRemaining, cancellationToken).ConfigureAwait(false);
            }
            catch (GitHubApiException ex) when (ex.DownloadFailure == GitHubDownloadFailure.ResponseBody)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // Partial bytes still consumed bandwidth, and the client requires a fresh output path.
                if (File.Exists(path))
                {
                    budget.CompressedRemaining = Math.Max(0, budget.CompressedRemaining - new FileInfo(path).Length);
                    File.Delete(path);
                }
                if (retry == 1 || budget.CompressedRemaining == 0)
                {
                    throw;
                }
            }
        }
    }

    private static JsonObject WithCompleteness(JsonObject evidence, SortedSet<string> reasons)
    {
        evidence["incomplete_reasons"] = new JsonArray(reasons.Select(reason => (JsonNode?)JsonValue.Create(reason)).ToArray());
        evidence["failed_test_cases_lower_bound"] = reasons.Count != 0;
        return evidence;
    }

    private static ArchiveResult ReadArchive(Stream file, AttemptWindow window, ArchiveBudget budget,
        HashSet<CaseDigest> seenFailures, bool isAggregate, long runId, long? attempt, bool requireLogIdentity,
        CancellationToken cancellationToken)
    {
        var result = new ArchiveResult();
        try
        {
            var declared = ReadDeclaredEntryCount(file);
            if (budget.EntriesRemaining < 0 || declared > (ulong)budget.EntriesRemaining)
            {
                budget.EntriesRemaining = -1;
                throw new InspectionLimitException("archive_entry_limit");
            }
            using var archive = new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: true);
            var entries = archive.Entries;
            budget.EntriesRemaining -= entries.Count;
            if (budget.EntriesRemaining < 0)
            {
                throw new InspectionLimitException("archive_entry_limit");
            }

            var uncompressed = 0L;
            foreach (var entry in entries)
            {
                CheckDeadline(budget, cancellationToken);
                if (entry.Length < 0)
                {
                    throw new InvalidDataException("Invalid ZIP entry size.");
                }
                if (entry.Length > budget.UncompressedRemaining - uncompressed)
                {
                    throw new InspectionLimitException("archive_uncompressed_size_limit");
                }
                uncompressed += entry.Length;
            }
            budget.UncompressedRemaining -= uncompressed;

            if (!isAggregate && LogMetadataRejection(entries, budget, runId, attempt, requireLogIdentity,
                cancellationToken) is { } rejection)
            {
                result.Incomplete.Add(rejection);
                return result;
            }

            var markerEntries = isAggregate
                ? entries.Where(entry => entry.FullName == "ci-health-aggregate.json").ToArray()
                : [];
            if (markerEntries.Length > 0)
            {
                result.MarkerPresent = true;
                if (markerEntries.Length == 1)
                {
                    result.CoveredArtifacts = ReadAggregateMarker(
                        markerEntries[0], budget, runId, attempt, result, out var identityMismatch, cancellationToken);
                    if (identityMismatch)
                    {
                        // The artifact API is run-wide; a timestamp-adjacent aggregate from
                        // another attempt must never contribute any report counts.
                        result.Incomplete.Add("unverifiable_provenance");
                        return result;
                    }
                    if (result.CoveredArtifacts is null)
                    {
                        result.Incomplete.Add("malformed_result");
                    }
                }
                else
                {
                    foreach (var markerEntry in markerEntries)
                    {
                        _ = ReadAggregateMarker(markerEntry, budget, runId, attempt, result,
                            out var identityMismatch, cancellationToken);
                        if (identityMismatch)
                        {
                            result.Incomplete.Add("unverifiable_provenance");
                            return result;
                        }
                    }
                    result.ExpectedSources = null;
                    result.Incomplete.Add("malformed_result");
                }
            }

            foreach (var entry in entries)
            {
                CheckDeadline(budget, cancellationToken);
                if (isAggregate && entry.FullName == "ci-health-aggregate.json")
                {
                    continue;
                }
                var isTrx = entry.FullName.EndsWith(".trx", StringComparison.OrdinalIgnoreCase);
                if (!isTrx && !entry.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                // Bundle-level JSON labels (including Mocha) do not prove individual result provenance.
                try
                {
                    ReadReport(entry, isTrx, window, budget, seenFailures, result, cancellationToken);
                }
                catch (InspectionLimitException ex) when (ex.Message == "report_complexity_limit")
                {
                    // This report could not be parsed safely. Other entries still share
                    // the attempt's byte, time, and tracked-failure limits.
                    result.Incomplete.Add("malformed_result");
                }
            }
            CheckDeadline(budget, cancellationToken);
        }
        catch (InspectionLimitException ex)
        {
            result.Incomplete.Add(ex.Message);
        }
        catch (InvalidDataException)
        {
            result.Incomplete.Add("malformed_archive");
        }

        if (result.Unverifiable)
        {
            result.Incomplete.Add("unverifiable_provenance");
        }
        return result;
    }

    private static string? LogMetadataRejection(IReadOnlyList<ZipArchiveEntry> entries, ArchiveBudget budget,
        long runId, long? attempt, bool requireIdentity, CancellationToken cancellationToken)
    {
        // The run-wide listing can include a rerun within the timestamp window.
        // The root metadata (e.g. {"runId":"123","runAttempt":2}) disambiguates it.
        var metadata = entries.Where(entry => entry.FullName == "test-artifact-metadata.json").Take(2).ToArray();
        if (metadata.Length == 0)
        {
            return requireIdentity && entries.Any(entry =>
                entry.FullName.EndsWith(".trx", StringComparison.OrdinalIgnoreCase) ||
                entry.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                ? "unverifiable_provenance" : null;
        }
        if (metadata.Length != 1 || metadata[0].Length > 1024 * 1024 || metadata[0].IsEncrypted)
        {
            return "unverifiable_provenance";
        }

        var entry = metadata[0];
        try
        {
            using var input = entry.Open();
            using var checkedStream = new CheckedEntryStream(input, entry.Length, entry.Crc32, budget, cancellationToken);
            using var document = JsonDocument.Parse(checkedStream);
            checkedStream.Finish();
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return "unverifiable_provenance";
            }

            var hasRun = root.TryGetProperty("runId", out var run);
            var hasAttempt = root.TryGetProperty("runAttempt", out var attemptValue);
            var recordedAttempt = 0L;
            if ((!hasRun && !hasAttempt) || (requireIdentity && (!hasRun || !hasAttempt || attempt is null)) ||
                (hasRun && run.ValueKind != JsonValueKind.String) ||
                (hasAttempt && (attemptValue.ValueKind != JsonValueKind.Number ||
                    !attemptValue.TryGetInt64(out recordedAttempt) || recordedAttempt <= 0)))
            {
                return "unverifiable_provenance";
            }
            if ((hasRun && run.GetString() != runId.ToString(CultureInfo.InvariantCulture)) ||
                (hasAttempt && attempt is { } expectedAttempt && recordedAttempt != expectedAttempt))
            {
                return "artifact_outside_attempt";
            }
            return null;
        }
        catch (JsonException)
        {
            return "unverifiable_provenance";
        }
    }

    private static Dictionary<long, string>? ReadAggregateMarker(ZipArchiveEntry entry, ArchiveBudget budget,
        long runId, long? attempt, ArchiveResult result, out bool identityMismatch, CancellationToken cancellationToken)
    {
        // The producer records artifact IDs and download outcomes, for example:
        // {"version":1,"run_id":1,"attempt":1,"downloads":{...},"expected_sources_known":true,"expected_sources":["logs-a-ubuntu-latest"],"sources":[{"id":2,"name":"logs-a-ubuntu-latest","covered":true}]}.
        // Match both ID and name against the current listing; new or replaced artifacts remain gaps.
        identityMismatch = false;
        if (entry.Length > 1024 * 1024 || entry.IsEncrypted)
        {
            return null;
        }
        try
        {
            using var input = entry.Open();
            using var checkedStream = new CheckedEntryStream(input, entry.Length, entry.Crc32, budget, cancellationToken);
            using var marker = JsonDocument.Parse(checkedStream);
            checkedStream.Finish();
            var root = marker.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var v) || v != 1 ||
                !root.TryGetProperty("run_id", out var run) || run.ValueKind != JsonValueKind.Number || !run.TryGetInt64(out var id) ||
                !root.TryGetProperty("attempt", out var attemptValue) || attemptValue.ValueKind != JsonValueKind.Number || !attemptValue.TryGetInt64(out var n))
            {
                return null;
            }
            if (id != runId || attempt is not { } expectedAttempt || n != expectedAttempt)
            {
                identityMismatch = true;
                return null;
            }
            if (!root.TryGetProperty("downloads", out var downloads) || downloads.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("sources", out var sources) || sources.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            if (root.TryGetProperty("expected_sources_known", out var expectedSourcesKnown))
            {
                if (expectedSourcesKnown.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    return null;
                }
                if (expectedSourcesKnown.GetBoolean())
                {
                    if (!root.TryGetProperty("expected_sources", out var expectedSources) ||
                        expectedSources.ValueKind != JsonValueKind.Array)
                    {
                        return null;
                    }
                    var expectedNames = new HashSet<string>(StringComparer.Ordinal);
                    var expected = new List<string>();
                    foreach (var source in expectedSources.EnumerateArray())
                    {
                        if (source.ValueKind != JsonValueKind.String ||
                            source.GetString() is not { } name ||
                            !name.StartsWith("logs-", StringComparison.Ordinal) ||
                            IsInfrastructureArtifact(name) || !expectedNames.Add(name))
                        {
                            return null;
                        }
                        expected.Add(name);
                    }
                    result.ExpectedSources = expected;
                }
                else
                {
                    if (!root.TryGetProperty("expected_sources", out var expectedSources) ||
                        expectedSources.ValueKind != JsonValueKind.Array || expectedSources.GetArrayLength() != 0)
                    {
                        return null;
                    }
                    result.MarkerIncomplete = true;
                }
            }
            else
            {
                if (root.TryGetProperty("expected_sources", out _))
                {
                    return null;
                }
                // Older markers could not distinguish a complete matrix from missing uploads.
                result.MarkerIncomplete = true;
            }

            var covered = new Dictionary<long, string>();
            var successfulSuffixes = new List<string>();
            foreach (var os in new[] { "ubuntu-latest", "windows-latest", "macos-latest" })
            {
                if (!downloads.TryGetProperty(os, out var outcome) || outcome.ValueKind != JsonValueKind.String ||
                    outcome.GetString() is not ("success" or "failure" or "skipped" or "cancelled" or "unknown"))
                {
                    return null;
                }
                if (outcome.GetString() == "success")
                {
                    successfulSuffixes.Add("-" + os);
                }
                else
                {
                    result.MarkerIncomplete = true;
                }
            }
            var ids = new HashSet<long>();
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var source in sources.EnumerateArray())
            {
                CheckDeadline(budget, cancellationToken);
                if (source.ValueKind != JsonValueKind.Object ||
                    !source.TryGetProperty("id", out var sourceId) || sourceId.ValueKind != JsonValueKind.Number || !sourceId.TryGetInt64(out var artifactId) || artifactId <= 0 ||
                    !source.TryGetProperty("name", out var sourceName) || sourceName.ValueKind != JsonValueKind.String ||
                    sourceName.GetString() is not { } name || !name.StartsWith("logs-", StringComparison.Ordinal) ||
                    !source.TryGetProperty("covered", out var outcome) || outcome.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
                    !ids.Add(artifactId) || !names.Add(name))
                {
                    return null;
                }
                // Older version-1 markers included runsheet-only artifacts as gaps.
                if (IsInfrastructureArtifact(name))
                {
                    continue;
                }
                if (outcome.GetBoolean())
                {
                    if (!successfulSuffixes.Exists(suffix => name.EndsWith(suffix, StringComparison.Ordinal)))
                    {
                        return null;
                    }
                    covered.Add(artifactId, name);
                }
                else
                {
                    result.MarkerIncomplete = true;
                }
            }
            return covered;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static ulong ReadDeclaredEntryCount(Stream file)
    {
        // Bound the .NET reader's allocation before it materializes the central directory.
        // It rejects discrepancies with the declared count as entries are read.
        // Footer layouts: https://pkware.cachefly.net/webdocs/casestudies/APPNOTE.TXT (4.3.14–4.3.16).
        const int footerSize = 22;
        const int locatorSize = 20;
        var tail = new byte[(int)Math.Min(file.Length, locatorSize + footerSize + ushort.MaxValue)];
        file.Position = file.Length - tail.Length;
        file.ReadExactly(tail);
        if (tail.Length < footerSize)
        {
            throw new InvalidDataException("Missing ZIP end of central directory.");
        }

        var footer = tail.AsSpan(0, tail.Length - footerSize + 4).LastIndexOf("PK\u0005\u0006"u8);
        if (footer < 0 || footer < tail.Length - footerSize - ushort.MaxValue)
        {
            throw new InvalidDataException("Missing ZIP end of central directory.");
        }
        ulong entries = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(footer + 10));
        if (footer >= locatorSize && tail.AsSpan(footer - locatorSize, 4).SequenceEqual("PK\u0006\u0007"u8) &&
            (entries == ushort.MaxValue || BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(footer + 4)) == ushort.MaxValue ||
             BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(footer + 16)) == uint.MaxValue))
        {
            var offset = BinaryPrimitives.ReadUInt64LittleEndian(tail.AsSpan(footer - locatorSize + 8));
            Span<byte> zip64 = stackalloc byte[40];
            if (offset > (ulong)Math.Max(0, file.Length - zip64.Length))
            {
                throw new InvalidDataException("Invalid ZIP64 end of central directory.");
            }
            file.Position = (long)offset;
            file.ReadExactly(zip64);
            if (!zip64[..4].SequenceEqual("PK\u0006\u0006"u8))
            {
                throw new InvalidDataException("Invalid ZIP64 end of central directory.");
            }
            entries = BinaryPrimitives.ReadUInt64LittleEndian(zip64[32..]);
        }

        file.Position = 0;
        return entries;
    }

    private static void CheckDeadline(ArchiveBudget budget, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (budget.TimedOut)
        {
            throw new InspectionLimitException("collection_time_limit");
        }
    }

    private static uint[] CreateCrcTable()
    {
        // ZIP uses reflected CRC-32 (PKWARE APPNOTE section 4.4.7).
        var table = new uint[256];
        for (uint i = 0; i < table.Length; i++)
        {
            var value = i;
            for (var bit = 0; bit < 8; bit++)
            {
                value = (value & 1) != 0 ? (value >> 1) ^ 0xEDB88320 : value >> 1;
            }
            table[i] = value;
        }
        return table;
    }

    private sealed class InspectionLimitException(string reason) : Exception(reason);

    private sealed class ArchiveBudget(TimeProvider clock, CancellationToken deadline)
    {
        private readonly long _started = clock.GetTimestamp();
        public long CompressedRemaining { get; set; } = MaxCompressedBytes;
        public long UncompressedRemaining { get; set; } = MaxUncompressedBytes;
        public int EntriesRemaining { get; set; } = MaxArchiveEntries;
        public bool TimedOut => deadline.IsCancellationRequested || clock.GetElapsedTime(_started) >= s_inspectionTime;
    }

    private sealed class ArchiveResult
    {
        public int Failed { get; set; }
        public int ParsedFiles { get; set; }
        public bool Unverifiable { get; set; }
        public bool MarkerPresent { get; set; }
        public bool MarkerIncomplete { get; set; }
        public List<string>? ExpectedSources { get; set; }
        public Dictionary<long, string>? CoveredArtifacts { get; set; }
        public List<string> Incomplete { get; } = [];
        public string Reason => Failed > 0 ? "structured_failed_test" : Incomplete.Count > 0 ? Incomplete[0] :
            ParsedFiles > 0 ? "no_failed_test" : "no_recognized_result_files";
    }

    private sealed class Findings
    {
        public string? Best { get; private set; }
        public SortedSet<string> Incomplete { get; } = new(StringComparer.Ordinal);

        public void Add(string reason, List<string>? incomplete = null)
        {
            if (Best is null || ReasonPriority(reason) < ReasonPriority(Best))
            {
                Best = reason;
            }
            if (incomplete is { Count: > 0 })
            {
                Incomplete.UnionWith(incomplete);
            }
            else if (reason != "no_failed_test")
            {
                Incomplete.Add(reason);
            }
        }

        private static int ReasonPriority(string reason) => reason switch
        {
            "collection_time_limit" => 0,
            "archive_size_limit" or "archive_uncompressed_size_limit" or "archive_entry_limit" or "archive_entry_size_limit" => 1,
            "unverifiable_provenance" => 3,
            "malformed_archive" => 4,
            "no_failed_test" => 6,
            _ => 5,
        };
    }

    private readonly record struct CaseDigest(ulong A, ulong B, ulong C, ulong D);
}
