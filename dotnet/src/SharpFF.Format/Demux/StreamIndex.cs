// Port of the index functions of libavformat/seek.c (ff_add_index_entry, ff_index_search_timestamp, ff_reduce_index) (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Format;

[Flags]
public enum IndexFlags : byte { None = 0, Keyframe = 1, Discard = 2 }

/// <summary>AVIndexEntry.</summary>
public struct IndexEntry
{
    public long Pos, Timestamp;
    /// <summary>The size. C has a field of 30 bits with a sign, so sizes of 2^29 and more are negative; writers have to do the same.</summary>
    public int Size;
    public int MinDistance;
    public IndexFlags Flags;
}

/// <summary>The packet index of a stream: a growable array of compact entries ordered by timestamp.</summary>
public sealed class StreamIndex
{
    private IndexEntry[] _e = [];
    public int Count { get; private set; }

    public ref IndexEntry this[int i] => ref _e[i];
    public Span<IndexEntry> Span => _e.AsSpan(0, Count);
    public void Clear() => Count = 0;

    /// <summary>Grows storage for entries that a demuxer fills itself; the new count takes effect immediately.</summary>
    public Span<IndexEntry> Extend(int n)
    {
        Reserve(checked(Count + n));
        var s = _e.AsSpan(Count, n);
        s.Clear();
        Count += n;
        return s;
    }

    public void Truncate(int n) => Count = Math.Min(Count, n);

    public void Reserve(int n)
    {
        if (n > _e.Length) Array.Resize(ref _e, (int)Math.Min(Array.MaxLength, Math.Max(n, _e.Length + (long)(_e.Length >> 1) + 16)));
    }

    /// <summary>Replaces the array (the caller hands over ownership).</summary>
    public void Set(IndexEntry[] entries, int count) => (_e, Count) = (entries, count);

    /// <summary>ff_reduce_index: drops every second entry when the default max_index_size (1 MiB of 24 byte entries) is reached.</summary>
    public void Reduce()
    {
        const int maxEntries = (1 << 20) / 24;
        if (Count < maxEntries) return;
        int i;
        for (i = 0; 2 * i < Count; i++) _e[i] = _e[2 * i];
        Count = i;
    }

    /// <summary>ff_add_index_entry; -1 when refused.</summary>
    public int Add(long pos, long timestamp, int size, int distance, IndexFlags flags)
    {
        if (timestamp == FFConst.NoPts || size is < 0 or > 0x3FFFFFFF) return -1;
        if (Demuxer.IsRelative(timestamp)) timestamp -= Demuxer.RelativeTsBase;
        Reserve(Count + 1);
        int index = Search(timestamp, SeekFlags.Any);
        if (index < 0) index = Count++;
        else if (_e[index].Timestamp != timestamp)
        {
            if (_e[index].Timestamp <= timestamp) return -1;
            Array.Copy(_e, index, _e, index + 1, Count - index);
            Count++;
        }
        else if (_e[index].Pos == pos && distance < _e[index].MinDistance) distance = _e[index].MinDistance;
        _e[index] = new() { Pos = pos, Timestamp = timestamp, MinDistance = distance, Size = size << 2 >> 2, Flags = flags };
        return index;
    }

    /// <summary>ff_index_search_timestamp; -1 when nothing matches.</summary>
    public int Search(long wanted, SeekFlags flags) => Search(Span, wanted, flags);

    public static int Search(ReadOnlySpan<IndexEntry> e, long wanted, SeekFlags flags)
    {
        int n = e.Length, a = -1, b = n;
        if (b > 0 && e[b - 1].Timestamp < wanted) a = b - 1;
        while (b - a > 1)
        {
            int m = (a + b) >> 1;
            while ((e[m].Flags & IndexFlags.Discard) != 0 && m < b && m < n - 1)
            {
                m++;
                if (m == b && e[m].Timestamp >= wanted) { m = b - 1; break; }
            }
            long ts = e[m].Timestamp;
            if (ts >= wanted) b = m;
            if (ts <= wanted) a = m;
        }
        int r = (flags & SeekFlags.Backward) != 0 ? a : b;
        if ((flags & SeekFlags.Any) == 0)
            while (r >= 0 && r < n && (e[r].Flags & IndexFlags.Keyframe) == 0) r += (flags & SeekFlags.Backward) != 0 ? -1 : 1;
        return r == n ? -1 : r;
    }
}
