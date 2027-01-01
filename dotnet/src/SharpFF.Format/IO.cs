// Replacement for libavformat/avio*.{c,h} (LGPL-2.1-or-later).
using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format;

/// <summary>
/// Buffered reader over a Stream (AVIOContext, read side). Like C: reads past the end return zeros and set <see cref="Eof"/>;
/// they do not throw. ReadExact returns the number of bytes actually read.
/// </summary>
public sealed class IOReader : IDisposable
{
    private readonly Stream _s;
    private readonly bool _leaveOpen;
    private byte[] _buf;
    private int _pos, _end;
    private long _bufStart; // file offset of _buf[0]
    private readonly CancellationToken _cancel = IOCancellation.Current;

    public IOReader(Stream stream, int bufferSize = 1 << 16, bool leaveOpen = false)
    {
        _s = stream;
        _leaveOpen = leaveOpen;
        _buf = ArrayPool<byte>.Shared.Rent(bufferSize);
        _bufStart = stream.CanSeek ? stream.Position : 0;
    }

    public static IOReader OpenFile(string path) =>
        path is "-" or "fd:" ? OpenStandardInput() :
        path is "pipe:" or "pipe:0" ? new(Console.OpenStandardInput()) :
        new(new FileStream(LocalPath(path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1, FileOptions.SequentialScan));

    /// <summary>fd_open: a file that is redirected to the standard input can be searched, unlike with the pipe protocol.</summary>
    private static IOReader OpenStandardInput()
    {
        if (!OperatingSystem.IsWindows())
        {
            var f = new FileStream(new Microsoft.Win32.SafeHandles.SafeFileHandle(0, false), FileAccess.Read, 1);
            if (f.CanSeek) return new(f);
            f.Dispose();
        }
        return new(Console.OpenStandardInput());
    }

    /// <summary>The path of a URL with or without file:. Other protocols do not exist.</summary>
    internal static string LocalPath(string url)
    {
        if (url.StartsWith("file:", StringComparison.Ordinal)) url = url[5..];
        if (Directory.Exists(url)) throw new SharpFFException(ErrorCode.IsDirectory, $"{url}: Is a directory");
        int n = url.AsSpan().IndexOfAnyExcept(s_schemeChars);
        return n > 0 && url[n] == ':' && !File.Exists(url) ? throw new SharpFFException(ErrorCode.ProtocolNotFound, $"{url}: Protocol not found") : url;
    }
    private static readonly System.Buffers.SearchValues<char> s_schemeChars =
        System.Buffers.SearchValues.Create("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789+-.");

    /// <summary>avio_tell.</summary>
    public long Position => _bufStart + _pos;
    /// <summary>avio_size; -1 when unknown.</summary>
    public long Length => _s.CanSeek ? _s.Length : -1;
    private long _knownLength;
    /// <summary>
    /// Bytes from here to the end of the stream if fewer than n are left, otherwise at least n; long.MaxValue when unknown.
    /// Stream.Length is a system call, so it is only repeated when the last known size is too small.
    /// </summary>
    public long Remaining(long n)
    {
        if (n > _knownLength - Position)
        {
            if (!_s.CanSeek) return long.MaxValue;
            _knownLength = _s.Length;
        }
        return _knownLength - Position;
    }
    public bool CanSeek => _s.CanSeek;
    /// <summary>avio_feof: set after a read hit the end of the stream; cleared by Seek.</summary>
    public bool Eof { get; private set; }

    /// <summary>Whether Seek can go there: forwards always, backwards in a stream that cannot seek only within the buffer.</summary>
    internal bool CanReach(long pos) => _s.CanSeek || pos >= _bufStart;

    private bool _keep;

    /// <summary>
    /// ffio_ensure_seekback for an input that cannot seek: until <see cref="Release"/> or a read far beyond the first
    /// <paramref name="limit"/> bytes, everything from here on stays in the buffer, so that Seek can go back to it.
    /// </summary>
    internal void Keep(int limit)
    {
        if (_s.CanSeek) return;
        Peek(1);
        _keep = true;
        _keepLimit = _pos + limit;
    }

    private int _keepLimit;

    internal void Release() => _keep = false;

    /// <summary>Fill behind the bytes that are kept.</summary>
    private bool Append()
    {
        if (_end == _buf.Length)
        {
            var nb = ArrayPool<byte>.Shared.Rent(_end * 2);
            _buf.AsSpan(0, _end).CopyTo(nb);
            ArrayPool<byte>.Shared.Return(_buf);
            _buf = nb;
        }
        int n = Read(_buf.AsSpan(_end));
        if (n <= 0) { Eof = true; return false; }
        _end += n;
        _keep &= _end < _keepLimit;
        return true;
    }

    private int Read(Span<byte> dst)
    {
        _cancel.ThrowIfCancellationRequested();
        return _s.Read(dst);
    }

    private bool Fill()
    {
        if (_keep) return Append();
        _bufStart += _end;
        _pos = _end = 0;
        int n = Read(_buf);
        if (n <= 0) { Eof = true; return false; }
        _end = n;
        return true;
    }

    /// <summary>Makes at least n (&lt;= 64 KiB) bytes visible without consuming them; fewer at end of file.</summary>
    public ReadOnlySpan<byte> Peek(int n)
    {
        if (_end - _pos < n)
        {
            if (_keep)
            {
                bool eof = Eof;
                while (_keep && _end - _pos < n && Append()) { }
                Eof = eof;
                if (_keep || _end - _pos >= n) return _buf.AsSpan(_pos, Math.Min(n, _end - _pos));
            }
            if (n > _buf.Length)
            {
                var nb = ArrayPool<byte>.Shared.Rent(n);
                _buf.AsSpan(_pos, _end - _pos).CopyTo(nb);
                ArrayPool<byte>.Shared.Return(_buf);
                _buf = nb;
            }
            else _buf.AsSpan(_pos, _end - _pos).CopyTo(_buf);
            _bufStart += _pos;
            _end -= _pos;
            _pos = 0;
            while (_end < n)
            {
                int r = Read(_buf.AsSpan(_end));
                if (r <= 0) break;
                _end += r;
            }
        }
        return _buf.AsSpan(_pos, Math.Min(n, _end - _pos));
    }

    public byte ReadByte()
    {
        if (_pos >= _end && !Fill()) return 0;
        return _buf[_pos++];
    }

    /// <summary>avio_read: fills as much of dst as possible, returning the count (short only at end of file).</summary>
    public int ReadExact(Span<byte> dst)
    {
        int total = 0;
        while (!dst.IsEmpty)
        {
            int avail = _end - _pos;
            if (avail > 0)
            {
                int n = Math.Min(avail, dst.Length);
                _buf.AsSpan(_pos, n).CopyTo(dst);
                _pos += n;
                total += n;
                dst = dst[n..];
            }
            else if (dst.Length >= _buf.Length && !_keep)
            {   // large read: bypass the buffer
                _bufStart += _end;
                _pos = _end = 0;
                int n = Read(dst);
                if (n <= 0) { Eof = true; break; }
                _bufStart += n;
                total += n;
                dst = dst[n..];
            }
            else if (!Fill()) break;
        }
        return total;
    }

    private ulong ReadN(int n, bool be)
    {
        Span<byte> t = stackalloc byte[8];
        if (_end - _pos >= 8)
        {
            t = _buf.AsSpan(_pos, 8);
            _pos += n;
        }
        else ReadExact(t[..n]);
        return be ? BinaryPrimitives.ReadUInt64BigEndian(t) >> (64 - 8 * n)
                  : BinaryPrimitives.ReadUInt64LittleEndian(t) & (ulong.MaxValue >> (64 - 8 * n));
    }

    public ushort ReadU16LE() => (ushort)ReadN(2, false);
    public ushort ReadU16BE() => (ushort)ReadN(2, true);
    public uint ReadU24LE() => (uint)ReadN(3, false);
    public uint ReadU24BE() => (uint)ReadN(3, true);
    public uint ReadU32LE() => (uint)ReadN(4, false);
    public uint ReadU32BE() => (uint)ReadN(4, true);
    public ulong ReadU64LE() => ReadN(8, false);
    public ulong ReadU64BE() => ReadN(8, true);
    public byte[] ReadBytes(int n)
    {
        if (n > Remaining(n)) throw SharpFFException.InvalidData("truncated input");
        int r;
        byte[] b;
        if (n > UntrustedSize && !_s.CanSeek)
        {
            var t = ReadUntrusted(n, out r);
            b = t[..r];
            ArrayPool<byte>.Shared.Return(t);
            return b;
        }
        b = new byte[n];
        r = ReadExact(b);
        return r == n ? b : b[..r];
    }

    private const int UntrustedSize = 1 << 20;

    /// <summary>Reads up to n bytes from a stream of unknown length: memory grows with the data that is really there.</summary>
    private byte[] ReadUntrusted(int n, out int length)
    {
        var b = ArrayPool<byte>.Shared.Rent(UntrustedSize);
        length = 0;
        while (true)
        {
            int want = Math.Min(n, b.Length) - length;
            int r = ReadExact(b.AsSpan(length, want));
            length += r;
            if (r < want || length == n) return b;
            var larger = ArrayPool<byte>.Shared.Rent((int)Math.Min((long)b.Length * 2, n));
            b.AsSpan(0, length).CopyTo(larger);
            ArrayPool<byte>.Shared.Return(b);
            b = larger;
        }
    }

    /// <summary>av_get_packet: reads up to size bytes into the packet and sets its Position; false at end of file. Short reads shrink the packet, and a size of 0 is an empty packet.</summary>
    public bool ReadPacket(Packet pkt, int size)
    {
        if (size == 0)
        {
            pkt.Unref();
            return Peek(1).Length > 0;
        }
        if (size < 0) throw new SharpFFException(ErrorCode.NoMemory, "Cannot allocate memory");
        pkt.Position = Position;
        int want = size;
        size = (int)Math.Clamp(Remaining(size), 0, size);
        int n;
        if (size > UntrustedSize && !_s.CanSeek)
        {
            var b = ReadUntrusted(size, out n);
            b.AsSpan(0, n).CopyTo(pkt.Alloc(n));
            ArrayPool<byte>.Shared.Return(b);
        }
        else n = ReadExact(pkt.Alloc(size));
        if (n < want)
        {
            pkt.Shrink(n);
            pkt.Flags |= PacketFlags.Corrupt; // av_get_packet
        }
        if (n == 0) Eof = true;
        return n > 0;
    }

    /// <summary>avio_seek SEEK_SET.</summary>
    public long Seek(long pos)
    {
        if (pos < 0) throw SharpFFException.InvalidArgument("negative seek");
        if (pos >= _bufStart && pos <= _bufStart + _end) _pos = (int)(pos - _bufStart);
        else if (_s.CanSeek)
        {
            bool eof = pos > _knownLength && SeekWouldFail(pos);
            _s.Position = pos;
            _bufStart = pos;
            _pos = _end = 0;
            Eof = eof;
            return pos;
        }
        else if (pos > Position)
        {
            while (Position < pos)
            {
                if (_pos >= _end && !Fill()) break;
                _pos += (int)Math.Min(_end - _pos, pos - Position);
            }
            return Position;
        }
        else throw new SharpFFException(ErrorCode.IO, "stream is not seekable");
        Eof = false;
        return pos;
    }

    private const int Block = 32768; // IO_BUFFER_SIZE and SHORT_SEEK_THRESHOLD

    /// <summary>
    /// avio_seek moves over short distances by reading on, and fails when the file ends before the target; longer seeks behind the end succeed.
    /// The position of C's buffer is estimated: buffers start at multiples of their size.
    /// </summary>
    internal bool SeekWouldFail(long pos) =>
        pos > Position && CanSeek && Length is var length && pos > length && pos <= Math.Max(Position, Math.Min(length, BufferEnd)) + Block;

    private long BufferEnd => Math.Max((Position + Block - 1) / Block, 1) * Block;

    /// <summary>avio_skip; like in C, skipping 0 bytes does not clear <see cref="Eof"/>.</summary>
    public void Skip(long n) { if (n != 0) Seek(Position + n); }

    /// <summary>Like <see cref="SeekWouldFail"/>, and if so moves to where C stands then: the start of the last block that it has read.</summary>
    internal bool ShortSeekFails(long target)
    {
        if (Remaining(target - Position) >= target - Position || !SeekWouldFail(target)) return false;
        long end = BufferEnd, last = (Length - 1) / Block * Block;
        if (last >= end) Seek(last);
        Eof = true;
        return true;
    }

    /// <summary>
    /// avio_skip whose result is checked. C does not notice a seek beyond the end of a file, except for a short step: that
    /// reads the rest, finds the end and fails with AVERROR_EOF, and so do streams that cannot seek.
    /// </summary>
    internal bool TrySkip(long n)
    {
        if (n > 0 ? ShortSeekFails(Position + n) : Position + n < 0) return false;
        Skip(n);
        return CanSeek || !Eof;
    }

    public void Dispose()
    {
        if (_buf.Length > 0) ArrayPool<byte>.Shared.Return(_buf);
        _buf = [];
        _pos = _end = 0;
        if (!_leaveOpen) _s.Dispose();
    }
}

/// <summary>Buffered writer (AVIOContext, write side) with seek-back support for header patching.</summary>
public sealed class IOWriter : IDisposable
{
    private readonly Stream _s;
    private readonly bool _leaveOpen;
    private byte[] _buf = ArrayPool<byte>.Shared.Rent(1 << 16);
    private int _n;
    private long _base;
    private readonly CancellationToken _cancel = IOCancellation.Current;

    public IOWriter(Stream s, bool leaveOpen = false) => (_s, _leaveOpen, _base) = (s, leaveOpen, s.CanSeek ? s.Position : 0);
    public static IOWriter CreateFile(string path) =>
        path is "-" or "pipe:" or "pipe:1" ? new(Console.OpenStandardOutput()) :
        new(new FileStream(IOReader.LocalPath(path), FileMode.Create, FileAccess.ReadWrite, FileShare.Read, 1));

    public long Position => _base + _n;
    public bool CanSeek => !_sequential && _s.CanSeek;
    private bool _sequential;
    /// <summary>pb-&gt;seekable = 0: the muxer must not go back, although the file would allow it.</summary>
    internal void DisableSeek() => _sequential = true;

    /// <summary>Contiguous scratch of n bytes that is committed immediately.</summary>
    private Span<byte> Take(int n)
    {
        if (_buf.Length - _n < n) Flush();
        var s = _buf.AsSpan(_n, n);
        _n += n;
        return s;
    }

    public void Write(ReadOnlySpan<byte> d)
    {
        if (d.Length >= _buf.Length)
        {
            Flush();
            _s.Write(d);
            _base += d.Length;
            return;
        }
        d.CopyTo(Take(d.Length));
    }

    public void WriteByte(byte b) => Take(1)[0] = b;
    public void WriteU16LE(ushort v) => BinaryPrimitives.WriteUInt16LittleEndian(Take(2), v);
    public void WriteU16BE(ushort v) => BinaryPrimitives.WriteUInt16BigEndian(Take(2), v);
    public void WriteU24LE(uint v) { var s = Take(3); s[0] = (byte)v; s[1] = (byte)(v >> 8); s[2] = (byte)(v >> 16); }
    public void WriteU24BE(uint v) { var s = Take(3); s[2] = (byte)v; s[1] = (byte)(v >> 8); s[0] = (byte)(v >> 16); }
    public void WriteU32LE(uint v) => BinaryPrimitives.WriteUInt32LittleEndian(Take(4), v);
    public void WriteU32BE(uint v) => BinaryPrimitives.WriteUInt32BigEndian(Take(4), v);
    public void WriteU64LE(ulong v) => BinaryPrimitives.WriteUInt64LittleEndian(Take(8), v);
    public void WriteU64BE(ulong v) => BinaryPrimitives.WriteUInt64BigEndian(Take(8), v);
    public void WriteTag(string fourcc) => Encoding.Latin1.GetBytes(fourcc, Take(fourcc.Length));
    public void WriteUtf8(string s)
    {
        int max = Encoding.UTF8.GetMaxByteCount(s.Length);
        if (max > _buf.Length || Utf8Text.HasRawBytes(s)) { Write(Utf8Text.Encode(s)); return; }
        if (_buf.Length - _n < max) Flush();
        _n += Encoding.UTF8.GetBytes(s, _buf.AsSpan(_n));
    }

    public void Flush()
    {
        _cancel.ThrowIfCancellationRequested();
        int n = Math.Max(_n, _max);
        _s.Write(_buf, 0, n);
        _base += n;
        _n = _max = 0;
    }

    private int _max;
    /// <summary>avio_seek: a stream that cannot seek allows it within what is still in the buffer. False when that is not enough.</summary>
    public bool TrySeek(long pos)
    {
        if (CanSeek)
        {
            Seek(pos);
            return true;
        }
        int end = Math.Max(_n, _max);
        if (pos < _base || pos > _base + end) return false;
        (_max, _n) = (end, (int)(pos - _base));
        return true;
    }

    /// <summary>ff_format_shift_data: moves everything from pos on to the right. The position is at the end afterwards.</summary>
    public void ShiftData(long pos, long shift)
    {
        Flush();
        var block = ArrayPool<byte>.Shared.Rent(1 << 20);
        for (long end = _s.Length; end > pos;)
        {
            _cancel.ThrowIfCancellationRequested();
            int n = (int)Math.Min(block.Length, end - pos);
            end -= n;
            _s.Position = end;
            _s.ReadExactly(block, 0, n);
            _s.Position = end + shift;
            _s.Write(block, 0, n);
        }
        ArrayPool<byte>.Shared.Return(block);
        Seek(_s.Length);
    }

    public void Seek(long pos)
    {
        if (!CanSeek)
        {
            if (!TrySeek(pos)) throw new SharpFFException(ErrorCode.IO, "The output is not seekable");
            return;
        }
        Flush();
        _s.Position = pos;
        _base = pos;
    }

    public void Dispose()
    {
        if (_buf.Length == 0) return;
        if (!_cancel.IsCancellationRequested)
        {   // else the job has given up, and what is left is not written
            Flush();
            _s.Flush();
        }
        ArrayPool<byte>.Shared.Return(_buf);
        _buf = [];
        if (!_leaveOpen) _s.Dispose();
    }
}
