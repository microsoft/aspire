// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml;
using System.Xml.Linq;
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

    private static async Task<JsonObject> InspectArtifactsAsync(
        JsonObject[] artifacts, AttemptWindow? window,
        Func<long, string, long, CancellationToken, Task<long>> downloadArtifact, CancellationToken cancellationToken)
    {
        if (window is null || artifacts.Length == 0)
        {
            return Evidence(window is null ? "missing_attempt_window" : "missing_artifact", 0);
        }

        var budget = new ArchiveBudget();
        var inLogs = false;
        var failed = 0;
        var findings = new Findings();
        var seenFailures = new HashSet<CaseDigest>();
        DirectoryInfo? staging = null;
        try
        {
            foreach (var artifact in artifacts)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var isAggregate = Priority(artifact) == 0;
                if (!isAggregate && !inLogs)
                {
                    // Reject the aggregate as a tier, not a source of partial log evidence.
                    inLogs = true;
                    findings = new();
                }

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
                if (budget.TimedOut)
                {
                    findings.Add("collection_time_limit");
                    break;
                }
                if (isAggregate)
                {
                    seenFailures.Clear();
                }

                staging ??= CreateStagingDirectory();
                var path = Path.Combine(staging.FullName, "archive.zip");
                ArchiveResult result;
                try
                {
                    var count = await downloadArtifact(id, path, budget.CompressedRemaining, cancellationToken).ConfigureAwait(false);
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
                    result = ReadArchive(file, window.Value, budget, seenFailures, cancellationToken);
                }
                catch (GitHubApiException ex) when (ex.StatusCode == HttpStatusCode.Gone)
                {
                    // GitHub can expire the artifact between listing and download.
                    cancellationToken.ThrowIfCancellationRequested();
                    findings.Add("expired_artifact");
                    continue;
                }
                // The shared client exposes a bounded, sanitized byte-limit message
                // (": response exceeds the 262144000-byte limit."), not an HTTP error.
                catch (GitHubApiException ex) when (ex.StatusCode is null &&
                    ex.Message.EndsWith($": response exceeds the {budget.CompressedRemaining}-byte limit.", StringComparison.Ordinal))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    findings.Add("archive_size_limit");
                    break;
                }
                finally
                {
                    File.Delete(path);
                }

                if (isAggregate)
                {
                    if (result.ParsedFiles > 0 && result.Incomplete.Count == 0)
                    {
                        return WithCompleteness(Evidence(result.Reason, result.Failed), []);
                    }

                    seenFailures.Clear();
                    var reason = result.Incomplete.Order(StringComparer.Ordinal).FirstOrDefault() ?? result.Reason;
                    findings.Add(reason, result.Incomplete);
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

            return WithCompleteness(Evidence(failed > 0 ? "structured_failed_test" : findings.Best!, failed), findings.Incomplete);
        }
        finally
        {
            staging?.Delete();
        }
    }

    private static DirectoryInfo CreateStagingDirectory()
    {
        var path = $".ci-health-evidence-{Guid.NewGuid():N}";
        return OperatingSystem.IsWindows()
            ? Directory.CreateDirectory(path)
            : Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static JsonObject WithCompleteness(JsonObject evidence, SortedSet<string> reasons)
    {
        evidence["incomplete_reasons"] = new JsonArray(reasons.Select(reason => (JsonNode?)JsonValue.Create(reason)).ToArray());
        evidence["failed_test_cases_lower_bound"] = reasons.Count != 0;
        return evidence;
    }

    private static ArchiveResult ReadArchive(Stream file, AttemptWindow window, ArchiveBudget budget,
        HashSet<CaseDigest> seenFailures, CancellationToken cancellationToken)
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

            foreach (var entry in entries)
            {
                CheckDeadline(budget, cancellationToken);
                var isTrx = entry.FullName.EndsWith(".trx", StringComparison.OrdinalIgnoreCase);
                if (!isTrx && !entry.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                // Bundle-level JSON labels (including Mocha) do not prove individual result provenance.
                if (ReadReport(entry, budget, cancellationToken, result) is not { } root)
                {
                    continue;
                }
                switch (root.Name.LocalName)
                {
                    case "TestRun":
                        result.ParsedFiles++;
                        CountTrx(root, window, budget, seenFailures, result, cancellationToken);
                        break;
                    case "testsuite":
                    case "testsuites":
                        result.ParsedFiles++;
                        CountJUnit(root, window, budget, seenFailures, result, cancellationToken);
                        break;
                    default:
                        if (isTrx)
                        {
                            result.Incomplete.Add("malformed_result");
                        }
                        break;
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

    private static XElement? ReadReport(ZipArchiveEntry entry, ArchiveBudget budget,
        CancellationToken cancellationToken, ArchiveResult result)
    {
        if (entry.Length > MaxEntryBytes)
        {
            throw new InspectionLimitException("archive_entry_size_limit");
        }

        if (entry.IsEncrypted)
        {
            throw new InvalidDataException("Encrypted ZIP result entry.");
        }
        using var input = entry.Open();
        using var content = new MemoryStream();
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            uint crc = uint.MaxValue;
            while (true)
            {
                CheckDeadline(budget, cancellationToken);
                var count = input.Read(buffer.AsSpan(0, (int)Math.Min(buffer.Length, entry.Length - content.Length + 1)));
                if (count == 0)
                {
                    break;
                }
                if (content.Length + count > MaxEntryBytes)
                {
                    throw new InspectionLimitException("archive_entry_size_limit");
                }
                if (content.Length + count > entry.Length)
                {
                    throw new InvalidDataException("Invalid ZIP entry size.");
                }
                foreach (var value in buffer.AsSpan(0, count))
                {
                    crc = (crc >> 8) ^ s_crcTable[(crc ^ value) & 255];
                }
                content.Write(buffer.AsSpan(0, count));
            }
            if (content.Length != entry.Length || ~crc != entry.Crc32)
            {
                throw new InvalidDataException("Invalid ZIP entry integrity.");
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }

        try
        {
            content.Position = 0;
            using var reader = XmlReader.Create(content, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                IgnoreComments = true,
                IgnoreProcessingInstructions = true,
            });
            return XDocument.Load(reader, LoadOptions.PreserveWhitespace).Root;
        }
        catch (XmlException)
        {
            result.Incomplete.Add("malformed_result");
            return null;
        }
    }

    private static void CountTrx(XElement report, AttemptWindow window, ArchiveBudget budget,
        HashSet<CaseDigest> seenFailures, ArchiveResult result, CancellationToken cancellationToken)
    {
        // The report ID preserves matrix executions; the raw execution ID and
        // position distinguish repeats, even in reports that omit some IDs.
        var reportId = Attribute(report, "id");
        var context = string.IsNullOrEmpty(reportId) ? ReportContext(report, budget, cancellationToken) : reportId;
        var index = -1;
        foreach (var row in report.DescendantsAndSelf())
        {
            index++;
            if (row.Name.LocalName != "UnitTestResult")
            {
                continue;
            }

            CheckDeadline(budget, cancellationToken);
            var start = Attribute(row, "startTime");
            var end = Attribute(row, "endTime");
            if (!window.Contains(start) || !string.IsNullOrEmpty(end) && !window.Contains(end))
            {
                result.Unverifiable = true;
            }
            else if (string.Equals(Attribute(row, "outcome"), "failed", StringComparison.OrdinalIgnoreCase) &&
                seenFailures.Add(Digest(new(false, context, 0, index, Attribute(row, "executionId"), Attribute(row, "computerName"),
                    Attribute(row, "testId"), Attribute(row, "testName"), start))))
            {
                result.Failed++;
            }
        }
    }

    private static void CountJUnit(XElement report, AttemptWindow window, ArchiveBudget budget,
        HashSet<CaseDigest> seenFailures, ArchiveResult result, CancellationToken cancellationToken)
    {
        var suites = report.Name.LocalName == "testsuite" ? [report] :
            report.Descendants().Where(element => element.Name.LocalName == "testsuite");
        var suiteIndex = 0;
        foreach (var suite in suites)
        {
            CheckDeadline(budget, cancellationToken);
            var context = ReportContext(suite, budget, cancellationToken);
            var caseIndex = -1;
            foreach (var row in suite.Elements())
            {
                caseIndex++;
                if (row.Name.LocalName != "testcase")
                {
                    continue;
                }

                CheckDeadline(budget, cancellationToken);
                if (!window.Contains(Attribute(row, "timestamp")))
                {
                    result.Unverifiable = true;
                }
                else if (row.Elements().Any(child => child.Name.LocalName is "failure" or "error") &&
                    seenFailures.Add(Digest(new(true, context, suiteIndex, caseIndex, null, null, null, null, null))))
                {
                    result.Failed++;
                }
            }
            suiteIndex++;
        }
    }

    private static string? Attribute(XElement element, string name) => (string?)element.Attribute(name);

    private static CaseDigest Digest(CaseIdentity identity)
    {
        // Keep only a fixed-size identity across archives, not test names or host names.
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(identity), hash);
        return new(BinaryPrimitives.ReadUInt64LittleEndian(hash), BinaryPrimitives.ReadUInt64LittleEndian(hash[8..]),
            BinaryPrimitives.ReadUInt64LittleEndian(hash[16..]), BinaryPrimitives.ReadUInt64LittleEndian(hash[24..]));
    }

    private static string ReportContext(XElement element, ArchiveBudget budget, CancellationToken cancellationToken)
    {
        // ElementTree ignores prefix spelling and namespace declarations, but
        // includes significant text and a suite's trailing text. NUL is not
        // legal XML data, so it safely separates hashed record fields.
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var reader = element.CreateReader();
        var inText = false;
        while (reader.Read())
        {
            CheckDeadline(budget, cancellationToken);
            if (reader.NodeType is XmlNodeType.Text or XmlNodeType.Whitespace or XmlNodeType.SignificantWhitespace or XmlNodeType.CDATA)
            {
                if (!inText)
                {
                    hash.AppendData("\0T"u8);
                }
                hash.AppendData(Encoding.UTF8.GetBytes(reader.Value));
                inText = true;
                continue;
            }

            inText = false;
            if (reader.NodeType == XmlNodeType.Element)
            {
                var empty = reader.IsEmptyElement;
                AppendName("\0E"u8);
                while (reader.MoveToNextAttribute())
                {
                    if (reader.NamespaceURI != "http://www.w3.org/2000/xmlns/")
                    {
                        AppendName("\0A"u8);
                        hash.AppendData("\0"u8);
                        hash.AppendData(Encoding.UTF8.GetBytes(reader.Value));
                    }
                }
                reader.MoveToElement();
                if (empty)
                {
                    hash.AppendData("\0/"u8);
                }
            }
            else if (reader.NodeType == XmlNodeType.EndElement)
            {
                hash.AppendData("\0/"u8);
            }
        }
        foreach (var tail in element.NodesAfterSelf().TakeWhile(node => node is XText).Cast<XText>())
        {
            hash.AppendData(Encoding.UTF8.GetBytes(tail.Value));
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());

        void AppendName(ReadOnlySpan<byte> prefix)
        {
            hash.AppendData(prefix);
            hash.AppendData(Encoding.UTF8.GetBytes(reader.NamespaceURI));
            hash.AppendData("\0"u8);
            hash.AppendData(Encoding.UTF8.GetBytes(reader.LocalName));
        }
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

    private sealed class ArchiveBudget
    {
        private readonly long _started = Stopwatch.GetTimestamp();
        public long CompressedRemaining { get; set; } = MaxCompressedBytes;
        public long UncompressedRemaining { get; set; } = MaxUncompressedBytes;
        public int EntriesRemaining { get; set; } = MaxArchiveEntries;
        public bool TimedOut => Stopwatch.GetElapsedTime(_started) > s_inspectionTime;
    }

    private sealed class ArchiveResult
    {
        public int Failed { get; set; }
        public int ParsedFiles { get; set; }
        public bool Unverifiable { get; set; }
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

    private readonly record struct CaseIdentity(bool IsJUnit, string Context, int SuiteIndex, int CaseIndex, string? ExecutionId,
        string? ComputerName, string? TestId, string? TestName, string? Start);

    private readonly record struct CaseDigest(ulong A, ulong B, ulong C, ulong D);
}
