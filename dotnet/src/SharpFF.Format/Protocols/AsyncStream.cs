// Port of libavformat/async.c (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Format.Protocols;

/// <summary>"async:URL": another thread reads ahead into a ring buffer, which also keeps some of what was read.</summary>
internal sealed class AsyncStream : UrlStream
{
    private const int Capacity = 4 << 20, ReadBack = 4 << 20, ShortSeek = 256 << 10, Chunk = 4096;

    private readonly Stream _s;
    private readonly byte[] _ring = new byte[Capacity + ReadBack];
    private readonly object _lock = new();
    private readonly Thread _thread;
    private readonly long _size;
    /// <summary>Start of the kept bytes in the ring, how many there are, and how many of them have been read.</summary>
    private int _start, _count, _read;
    private long _pos, _seekTo = -1;
    private bool _eof, _abort, _seekFailed;
    private Exception? _error;

    public AsyncStream(Stream s)
    {
        _s = s;
        _size = UrlProtocols.Size(s);
        _thread = new(Fill) { IsBackground = true, Name = "async" };
        _thread.Start();
    }

    public override bool CanSeek => _s.CanSeek;
    public override long Size => _size;

    private void Fill()
    {
        while (true)
        {
            int at, room;
            lock (_lock)
            {
                while (!_abort && _seekTo < 0 && (_eof || _count == _ring.Length)) Monitor.Wait(_lock);
                if (_abort) return;
                if (_seekTo >= 0)
                {
                    try { _seekFailed = !UrlProtocols.Seek(_s, _seekTo); }
                    catch (Exception e) when (e is IOException or SharpFFException) { _seekFailed = true; }
                    if (!_seekFailed) (_eof, _error, _start, _count, _read) = (false, null, 0, 0, 0);
                    _seekTo = -1;
                    Monitor.PulseAll(_lock);
                    continue;
                }
                at = (_start + _count) % _ring.Length;
                room = Math.Min(Math.Min(Chunk, _ring.Length - _count), _ring.Length - at);
            }
            // only this thread writes, and the reader does not look behind what is counted
            int n = 0;
            Exception? error = null;
            try { n = _s.Read(_ring, at, room); }
            catch (Exception e) when (e is IOException or SharpFFException or OperationCanceledException) { error = e; }
            lock (_lock)
            {
                _count += n;
                (_eof, _error) = (n <= 0, error);
                Monitor.PulseAll(_lock);
            }
        }
    }

    private void Consume(int n)
    {
        _read += n;
        _pos += n;
        if (_read <= ReadBack) return;
        int drop = _read - ReadBack;
        _start = (_start + drop) % _ring.Length;
        _count -= drop;
        _read = ReadBack;
    }

    public override int Read(Span<byte> buffer)
    {
        if (buffer.IsEmpty) return 0;
        lock (_lock)
        {
            while (_count == _read)
            {
                if (_eof) return _error is null ? 0 : throw new IOException(_error.Message, _error);
                Monitor.Wait(_lock);
            }
            int at = (_start + _read) % _ring.Length;
            int n = Math.Min(Math.Min(buffer.Length, _count - _read), _ring.Length - at);
            _ring.AsSpan(at, n).CopyTo(buffer);
            Consume(n);
            Monitor.PulseAll(_lock);
            return n;
        }
    }

    public override bool TrySeek(long pos)
    {
        lock (_lock)
        {
            if (pos == _pos) return true;
            if (pos >= _pos - _read && pos < _pos + (_count - _read) + ShortSeek)
            {
                if (pos < _pos)
                {
                    _read -= (int)(_pos - pos);
                    _pos = pos;
                    return true;
                }
                while (_pos < pos)
                {
                    if (_count == _read)
                    {
                        if (_eof) break;
                        Monitor.Wait(_lock);
                        continue;
                    }
                    Consume((int)Math.Min(_count - _read, pos - _pos));
                    Monitor.PulseAll(_lock);
                }
                return true;
            }
            if (_size <= 0 || pos > _size) return false;
            _seekTo = pos;
            Monitor.PulseAll(_lock);
            while (_seekTo >= 0) Monitor.Wait(_lock);
            if (!_seekFailed) _pos = pos;
            return !_seekFailed;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (!disposing) return;
        lock (_lock)
        {
            _abort = true;
            Monitor.PulseAll(_lock);
        }
        _thread.Join();
        _s.Dispose();
    }
}
