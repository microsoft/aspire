// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml;

namespace CiHealth;

internal static partial class GitHubEvidence
{
    private const int MaxXmlDepth = 128;
    // XmlReader streams plain text but can buffer an entire attribute or CDATA
    // section before returning a node. Bound its reads between parser yields.
    private const int MaxXmlTokenBytes = 4 * 1024 * 1024;
    private const int MaxTrackedFailures = 250_000;

    private static void ReadReport(ZipArchiveEntry entry, bool isTrx, AttemptWindow window, ArchiveBudget budget,
        HashSet<CaseDigest> seenFailures, ArchiveResult result, CancellationToken cancellationToken)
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
        using var stream = new CheckedEntryStream(input, entry.Length, entry.Crc32, budget, cancellationToken);
        using var parser = new ReportParser(window, budget, cancellationToken);
        try
        {
            using var reader = XmlReader.Create(stream, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = MaxEntryBytes,
                NameTable = new BoundedNameTable(),
            });
            stream.BeginToken();
            while (reader.Read())
            {
                CheckDeadline(budget, cancellationToken);
                if (reader.Depth > MaxXmlDepth)
                {
                    throw new InspectionLimitException("report_complexity_limit");
                }
                parser.ReadNode(reader, stream);
                stream.BeginToken();
            }
        }
        catch (XmlException)
        {
            // ZIP integrity takes precedence over XML validity, even if parsing stopped early.
            stream.Finish();
            result.Incomplete.Add("malformed_result");
            return;
        }

        stream.Finish();
        parser.FinishTail();
        if (!parser.Recognized)
        {
            if (isTrx)
            {
                result.Incomplete.Add("malformed_result");
            }
            return;
        }

        // Nothing from this report counts until both the XML and ZIP entry are complete.
        parser.Failures.ExceptWith(seenFailures);
        if (parser.Failures.Count > MaxTrackedFailures - seenFailures.Count)
        {
            throw new InspectionLimitException("report_complexity_limit");
        }
        seenFailures.UnionWith(parser.Failures);
        result.Failed += parser.Failures.Count;
        result.ParsedFiles++;
        result.Unverifiable |= parser.Unverifiable;
    }

    private static bool IsFailureOutcome(string? outcome) =>
        StringComparer.OrdinalIgnoreCase.Equals(outcome, "failed") ||
        StringComparer.OrdinalIgnoreCase.Equals(outcome, "error") ||
        StringComparer.OrdinalIgnoreCase.Equals(outcome, "timeout") ||
        StringComparer.OrdinalIgnoreCase.Equals(outcome, "aborted");

    private sealed class ReportParser(AttemptWindow window, ArchiveBudget budget, CancellationToken cancellationToken) : IDisposable
    {
        private readonly List<ReportScope> _scopes = [];
        private readonly char[] _text = new char[4096];
        private readonly byte[] _utf8 = new byte[Encoding.UTF8.GetMaxByteCount(4096)];
        private ReportScope? _tail;
        private string? _root;
        private int _trxIndex = -1;
        private int _suiteIndex;
        private int _trackedFailures;
        private bool _inText;

        public HashSet<CaseDigest> Failures { get; } = [];
        public bool Recognized => _root is "TestRun" or "testsuite" or "testsuites";
        public bool Unverifiable { get; private set; }

        public void ReadNode(XmlReader reader, CheckedEntryStream stream)
        {
            switch (reader.NodeType)
            {
                case XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.Whitespace or XmlNodeType.SignificantWhitespace:
                    var hashText = _tail?.Hash is not null || _scopes.Exists(scope => scope.Hash is not null);
                    if (hashText && !_inText)
                    {
                        Append("\0T"u8);
                    }
                    while (true)
                    {
                        CheckDeadline(budget, cancellationToken);
                        stream.BeginToken();
                        var count = reader.ReadValueChunk(_text, 0, _text.Length);
                        if (count == 0)
                        {
                            break;
                        }
                        if (hashText)
                        {
                            var bytes = _utf8.AsSpan(0, Encoding.UTF8.GetBytes(_text.AsSpan(0, count), _utf8));
                            Append(bytes);
                            _tail?.Hash?.AppendData(bytes);
                        }
                    }
                    _inText = true;
                    break;
                case XmlNodeType.Element:
                    FinishTail();
                    _inText = false;
                    ReadElement(reader);
                    if (reader.IsEmptyElement)
                    {
                        EndElement(reader.Depth);
                    }
                    break;
                case XmlNodeType.EndElement:
                    FinishTail();
                    _inText = false;
                    EndElement(reader.Depth);
                    break;
                // Comments and processing instructions do not split text in the canonical context.
            }
        }

        private void ReadElement(XmlReader reader)
        {
            if (reader.Depth == 0)
            {
                _root = reader.LocalName;
                if (_root == "TestRun")
                {
                    var id = reader.GetAttribute("id", "");
                    _scopes.Add(new ReportScope(0, 0, string.IsNullOrEmpty(id) ? null : id));
                }
            }

            if (_root == "TestRun")
            {
                var position = ++_trxIndex;
                if (reader.LocalName == "UnitTestResult")
                {
                    var start = reader.GetAttribute("startTime", "");
                    var end = reader.GetAttribute("endTime", "");
                    if (!window.Contains(start) || !string.IsNullOrEmpty(end) && !window.Contains(end))
                    {
                        Unverifiable = true;
                    }
                    else if (IsFailureOutcome(reader.GetAttribute("outcome", "")))
                    {
                        var identity = new TrxIdentity(position, reader.GetAttribute("executionId", ""),
                            reader.GetAttribute("computerName", ""), reader.GetAttribute("testId", ""),
                            reader.GetAttribute("testName", ""), start);
                        Track(_scopes[0], Digest(JsonSerializer.SerializeToUtf8Bytes(identity)));
                    }
                }
            }
            else if (_root is "testsuite" or "testsuites")
            {
                if (_scopes.Count > 0)
                {
                    var suite = _scopes[^1];
                    if (reader.Depth == suite.Depth + 1)
                    {
                        suite.CaseIndex++;
                        suite.HasProvenCase = false;
                        if (reader.LocalName == "testcase")
                        {
                            var timestamp = reader.GetAttribute("timestamp", "");
                            suite.HasProvenCase = window.Contains(
                                string.IsNullOrEmpty(timestamp) ? suite.Timestamp : timestamp);
                            Unverifiable |= !suite.HasProvenCase;
                        }
                    }
                    else if (reader.Depth == suite.Depth + 2 && suite.HasProvenCase && reader.LocalName is "failure" or "error")
                    {
                        Track(suite, new CaseDigest(0, 0, (uint)suite.Index, (uint)suite.CaseIndex));
                        suite.HasProvenCase = false;
                    }
                }

                if (reader.LocalName == "testsuite")
                {
                    var timestamp = reader.GetAttribute("timestamp", "");
                    if (string.IsNullOrEmpty(timestamp) && _scopes.Count > 0)
                    {
                        timestamp = _scopes[^1].Timestamp;
                    }
                    _scopes.Add(new ReportScope(reader.Depth, _suiteIndex++, id: null, timestamp));
                }
            }

            if (_scopes.Exists(scope => scope.Hash is not null))
            {
                AppendName(reader, "\0E"u8);
                while (reader.MoveToNextAttribute())
                {
                    // Prefix spelling and xmlns declarations do not identify a report.
                    if (reader.NamespaceURI != "http://www.w3.org/2000/xmlns/")
                    {
                        AppendName(reader, "\0A"u8);
                        Append("\0"u8);
                        AppendString(reader.Value);
                    }
                }
                reader.MoveToElement();
            }
        }

        private void EndElement(int depth)
        {
            Append("\0/"u8);
            if (_scopes.Count > 0 && _scopes[^1].Depth == depth)
            {
                // The prior context includes the text immediately after a suite as well as its subtree.
                var scope = _scopes[^1];
                _scopes.RemoveAt(_scopes.Count - 1);
                _tail = scope;
            }
        }

        private void Track(ReportScope scope, CaseDigest identity)
        {
            if (++_trackedFailures > MaxTrackedFailures)
            {
                throw new InspectionLimitException("report_complexity_limit");
            }
            scope.Cases.Add(identity);
        }

        public void FinishTail()
        {
            if (_tail is not { } scope)
            {
                return;
            }
            _tail = null;
            using (scope)
            {
                var context = scope.Id ?? Convert.ToHexStringLower(scope.Hash!.GetHashAndReset());
                Span<byte> identity = stackalloc byte[65];
                SHA256.HashData(Encoding.UTF8.GetBytes(context), identity[1..33]);
                identity[0] = _root == "TestRun" ? (byte)0 : (byte)1;
                foreach (var row in scope.Cases)
                {
                    CheckDeadline(budget, cancellationToken);
                    BinaryPrimitives.WriteUInt64LittleEndian(identity[33..], row.A);
                    BinaryPrimitives.WriteUInt64LittleEndian(identity[41..], row.B);
                    BinaryPrimitives.WriteUInt64LittleEndian(identity[49..], row.C);
                    BinaryPrimitives.WriteUInt64LittleEndian(identity[57..], row.D);
                    Failures.Add(Digest(identity));
                }
            }
        }

        private void AppendName(XmlReader reader, ReadOnlySpan<byte> prefix)
        {
            Append(prefix);
            AppendString(reader.NamespaceURI);
            Append("\0"u8);
            AppendString(reader.LocalName);
        }

        private void AppendString(string text) => Append(Encoding.UTF8.GetBytes(text));

        private void Append(ReadOnlySpan<byte> bytes)
        {
            foreach (var scope in _scopes)
            {
                scope.Hash?.AppendData(bytes);
            }
        }

        public void Dispose()
        {
            _tail?.Dispose();
            foreach (var scope in _scopes)
            {
                scope.Dispose();
            }
        }
    }

    private sealed class ReportScope(int depth, int index, string? id, string? timestamp = null) : IDisposable
    {
        public int Depth { get; } = depth;
        public int Index { get; } = index;
        public string? Id { get; } = id;
        public string? Timestamp { get; } = timestamp;
        public IncrementalHash? Hash { get; } = id is null ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
        public List<CaseDigest> Cases { get; } = [];
        public int CaseIndex { get; set; } = -1;
        public bool HasProvenCase { get; set; }
        public void Dispose() => Hash?.Dispose();
    }

    private static CaseDigest Digest(ReadOnlySpan<byte> identity)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(identity, hash);
        return new(BinaryPrimitives.ReadUInt64LittleEndian(hash), BinaryPrimitives.ReadUInt64LittleEndian(hash[8..]),
            BinaryPrimitives.ReadUInt64LittleEndian(hash[16..]), BinaryPrimitives.ReadUInt64LittleEndian(hash[24..]));
    }

    private sealed record TrxIdentity(int Position, string? ExecutionId, string? ComputerName,
        string? TestId, string? TestName, string? Start);

    private sealed class BoundedNameTable : XmlNameTable
    {
        private readonly NameTable _inner = new();
        private int _remaining = MaxXmlTokenBytes;

        public override string Add(string value)
        {
            if (_inner.Get(value) is { } existing)
            {
                return existing;
            }
            ReserveName(value.Length);
            return _inner.Add(value);
        }

        public override string Add(char[] value, int start, int length)
        {
            if (_inner.Get(value, start, length) is { } existing)
            {
                return existing;
            }
            ReserveName(length);
            return _inner.Add(value, start, length);
        }

        public override string? Get(string value) => _inner.Get(value);
        public override string? Get(char[] value, int start, int length) => _inner.Get(value, start, length);

        private void ReserveName(int length)
        {
            // XmlReader atomizes names for the entire document, so a token cap alone cannot bound them.
            var cost = 32L + 2L * length;
            if (cost > _remaining)
            {
                throw new InspectionLimitException("report_complexity_limit");
            }
            _remaining -= (int)cost;
        }
    }

    private sealed class CheckedEntryStream(Stream input, long length, uint expectedCrc, ArchiveBudget budget,
        CancellationToken cancellationToken) : Stream
    {
        private long _count;
        private uint _crc = uint.MaxValue;
        private long _tokenStart;
        private bool _finished;

        // XmlReader reads ahead and buffers individual XML tokens (e.g. a huge attribute or comment).
        // Bound that work separately from streamed text values and the overall ZIP-entry limit.
        public void BeginToken() => _tokenStart = _count;

        public void Finish()
        {
            if (!_finished)
            {
                Span<byte> buffer = stackalloc byte[8192];
                int count;
                do
                {
                    BeginToken();
                    count = Read(buffer);
                }
                while (count != 0);
            }
        }

        public override int Read(Span<byte> buffer)
        {
            CheckDeadline(budget, cancellationToken);
            if (buffer.IsEmpty || _finished)
            {
                return 0;
            }

            var count = input.Read(buffer[..(int)Math.Min(buffer.Length, length - _count + 1)]);
            _count += count;
            if (_count > length || count == 0 && (_count != length || ~_crc != expectedCrc))
            {
                throw new InvalidDataException("Invalid ZIP entry integrity.");
            }
            if (_count - _tokenStart > MaxXmlTokenBytes)
            {
                throw new InspectionLimitException("report_complexity_limit");
            }
            foreach (var value in buffer[..count])
            {
                _crc = (_crc >> 8) ^ s_crcTable[(_crc ^ value) & 255];
            }
            _finished = count == 0;
            return count;
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
