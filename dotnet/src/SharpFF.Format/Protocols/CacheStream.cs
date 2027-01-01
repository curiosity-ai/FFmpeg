// Port of libavformat/cache.c (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Format.Protocols;

/// <summary>"cache:URL": keeps what was read in a temporary file, so that an input that cannot seek can go back.</summary>
internal sealed class CacheStream : UrlStream
{
    private record struct Entry(long Logical, long Physical, long Size);

    private readonly Stream _s;
    private readonly FileStream _file;
    /// <summary>Sorted by the logical position, without overlaps.</summary>
    private readonly List<Entry> _entries = [];
    private readonly int _readAhead;
    private long _pos, _innerPos, _end;
    private bool _trueEof;

    public CacheStream(string url, ProtocolLists lists, UrlOptions? options)
    {
        _readAhead = (int)(options?.Number("read_ahead_limit", 65536, -1, int.MaxValue) ?? 65536);
        _s = UrlProtocols.Open(url, false, lists, options, out _);
        try { _file = new FileStream(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ffcache" + Guid.NewGuid().ToString("N")), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose); }
        catch
        {
            _s.Dispose();
            throw;
        }
    }

    public override bool CanSeek => true;

    public override long Size
    {
        get
        {
            long size = UrlProtocols.Size(_s);
            if (size == 0) return -1; // SEEK_END with -1 fails for an empty file and for a FIFO
            if (size > 0) _trueEof = true;
            _end = Math.Max(_end, size);
            return size;
        }
    }

    /// <summary>The last entry that does not start behind the position, or -1.</summary>
    private int Find(long pos)
    {
        int lo = 0, hi = _entries.Count;
        while (lo < hi)
        {
            int mid = lo + hi >> 1;
            if (_entries[mid].Logical <= pos) lo = mid + 1; else hi = mid;
        }
        return lo - 1;
    }

    public override int Read(Span<byte> buffer)
    {
        int i = Find(_pos);
        if (i >= 0 && _entries[i] is var e && _pos - e.Logical < e.Size)
        {
            long at = _pos - e.Logical;
            _file.Position = e.Physical + at;
            int r = _file.Read(buffer[..(int)Math.Min(buffer.Length, e.Size - at)]);
            _pos += r;
            if (r > 0) return r;
        }
        if (_pos != _innerPos)
        {
            if (!UrlProtocols.Seek(_s, _pos)) throw new SharpFFException(ErrorCode.IO, "Failed to perform internal seek");
            _innerPos = _pos;
        }
        int n = _s.Read(buffer);
        if (n <= 0)
        {
            _trueEof |= !buffer.IsEmpty;
            return 0;
        }
        _innerPos += n;
        long physical = _file.Length;
        _file.Position = physical;
        _file.Write(buffer[..n]);
        if (i >= 0 && _entries[i] is var last && last.Logical + last.Size == _pos && last.Physical + last.Size == physical) _entries[i] = last with { Size = last.Size + n };
        else _entries.Insert(i + 1, new(_pos, physical, n));
        _pos += n;
        _end = Math.Max(_end, _pos);
        return n;
    }

    public override bool TrySeek(long pos)
    {
        if (pos < _end || UrlProtocols.Seek(_s, pos) && (_innerPos = pos) == pos)
        {
            _pos = pos;
            _end = Math.Max(_end, pos);
            return true;
        }
        if (_trueEof || pos < _pos || _readAhead >= 0 && _readAhead < pos - _pos) return false;
        Span<byte> skip = stackalloc byte[4096];
        while (_pos < pos)
            if (Read(skip[..(int)Math.Min(skip.Length, pos - _pos)]) == 0) return false;
        return true;
    }

    protected override void Dispose(bool disposing)
    {
        if (!disposing) return;
        _file.Dispose();
        _s.Dispose();
    }
}
