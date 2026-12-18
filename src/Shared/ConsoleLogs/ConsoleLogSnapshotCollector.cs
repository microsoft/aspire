// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Runtime.InteropServices;

namespace Aspire.Shared.ConsoleLogs;

/// <summary>
/// Keeps the first (head) or last (tail) matching console log lines of one or more replicas, in log order.
/// </summary>
/// <remarks>
/// <para>
/// The AppHost uses this to serve bounded console log snapshots, and the CLI uses it to produce the same snapshot from
/// the full log stream of an older AppHost, so both order and bound lines the same way.
/// </para>
/// <para>
/// Replicas of a resource are read concurrently, so arrival order isn't log order: a slower replica's startup failure
/// can arrive after a faster replica's later lines. Each line is given a sort key instead:
/// </para>
/// <list type="bullet">
/// <item>A timestamped line uses its own timestamp.</item>
/// <item>
/// An untimestamped line (for example a stack trace continuation) uses the latest timestamp seen so far from the same
/// replica, so it stays next to the line it continues.
/// </item>
/// <item>
/// Lines a replica writes before its first timestamped line are treated as its first output and sort before everything
/// else (<see cref="DateTime.MinValue"/>), in the order they were added. Arrival order is the only order such lines
/// have: the native AppHost server, for example, sends every resource's lines in chronological order without
/// timestamps, so ordering them by replica name would scramble its log.
/// </item>
/// <item>
/// Timestamped ties are broken by replica name, then by the line's position in its replica, so the order doesn't
/// depend on how the replicas' lines interleaved on arrival. DCP timestamps have millisecond precision, so replicas
/// often tie.
/// </item>
/// </list>
/// <para>
/// Every line must be added, matching or not, in its replica's order. Keys are assigned before filtering because a
/// continuation line can match the search while the timestamped line it continues doesn't; filtering first would leave
/// the match without a position in the log. Lines are filtered before they are bounded, otherwise a match followed by
/// more than limit non-matching lines would be evicted and nothing would be returned.
/// </para>
/// <para>
/// Only limit lines are kept, in a heap whose root is the kept line to give up first when a better match arrives, so
/// memory is bounded by the limit rather than by the size of the log.
/// </para>
/// </remarks>
/// <typeparam name="T">The type of the kept log lines.</typeparam>
internal sealed class ConsoleLogSnapshotCollector<T>
{
    // PriorityQueue dequeues the smallest priority first, so with the default order its root is the earliest kept
    // line, which tail gives up when a later match arrives. Head inverts the order so its root is the latest kept
    // line, which it gives up when an earlier match arrives.
    private static readonly Comparer<SortKey> s_latestFirst = Comparer<SortKey>.Create(static (x, y) => y.CompareTo(x));

    private readonly int _limit;
    private readonly IComparer<SortKey> _evictionOrder;
    private readonly PriorityQueue<T, SortKey> _keptLines;
    private readonly Dictionary<string, ReplicaPosition> _replicaPositions = new(StringComparer.Ordinal);
    private long _nextUntimestampedArrival = 1;

    /// <summary>
    /// Initializes a new instance of the <see cref="ConsoleLogSnapshotCollector{T}"/> class.
    /// </summary>
    /// <param name="limit">The maximum number of matching lines to keep.</param>
    /// <param name="fromHead"><see langword="true"/> to keep the first matching lines; <see langword="false"/> to keep the last.</param>
    public ConsoleLogSnapshotCollector(int limit, bool fromHead)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);

        _limit = limit;
        _evictionOrder = fromHead ? s_latestFirst : Comparer<SortKey>.Default;

        // The limit comes from the user and can be as large as int.MaxValue, so let the queue grow with the lines it
        // keeps instead of allocating for the limit up front.
        _keptLines = new PriorityQueue<T, SortKey>(_evictionOrder);
    }

    /// <summary>
    /// Gets the number of matching lines added so far, including the ones that were not kept.
    /// </summary>
    public int MatchCount { get; private set; }

    /// <summary>
    /// Adds the next line of a replica.
    /// </summary>
    /// <param name="replicaName">The name of the replica that wrote the line.</param>
    /// <param name="timestamp">The line's timestamp, or <see langword="null"/> when it has none.</param>
    /// <param name="matches">Whether the line matches the search. Non-matching lines only advance the replica's position.</param>
    /// <param name="line">The line to keep when it matches.</param>
    public void Add(string replicaName, DateTime? timestamp, bool matches, T line)
    {
        ref var position = ref CollectionsMarshal.GetValueRefOrAddDefault(_replicaPositions, replicaName, out var exists);
        if (!exists)
        {
            position.LastTimestamp = DateTime.MinValue;
        }

        if (timestamp is { } lineTimestamp)
        {
            position.LastTimestamp = lineTimestamp;
        }

        // Only lines without any timestamp yet in their replica are ordered by arrival; for every other line the arrival
        // index is 0, so it doesn't take part in the comparison.
        var arrival = position.LastTimestamp == DateTime.MinValue ? _nextUntimestampedArrival++ : 0;
        var key = new SortKey(position.LastTimestamp, arrival, replicaName, position.NextLineIndex++);

        if (!matches)
        {
            return;
        }

        MatchCount++;
        if (_keptLines.Count < _limit)
        {
            _keptLines.Enqueue(line, key);
        }
        else if (_keptLines.TryPeek(out _, out var evictedKey) && _evictionOrder.Compare(key, evictedKey) > 0)
        {
            _keptLines.DequeueEnqueue(line, key);
        }
    }

    /// <summary>
    /// Gets the kept lines in log order.
    /// </summary>
    public List<T> GetLines()
    {
        return _keptLines.UnorderedItems
            .OrderBy(static item => item.Priority)
            .Select(static item => item.Element)
            .ToList();
    }

    private struct ReplicaPosition
    {
        public DateTime LastTimestamp;
        public long NextLineIndex;
    }

    private readonly record struct SortKey(DateTime Timestamp, long Arrival, string ReplicaName, long LineIndex) : IComparable<SortKey>
    {
        public int CompareTo(SortKey other)
        {
            var result = Timestamp.CompareTo(other.Timestamp);
            if (result != 0)
            {
                return result;
            }

            result = Arrival.CompareTo(other.Arrival);
            if (result != 0)
            {
                return result;
            }

            result = string.CompareOrdinal(ReplicaName, other.ReplicaName);
            return result != 0 ? result : LineIndex.CompareTo(other.LineIndex);
        }
    }
}
