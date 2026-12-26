// The zlib.h calls that translated codecs make. Inflate is written from RFC 1950/1951; deflate uses System.IO.Compression.
#pragma warning disable CS8618
using System.IO.Compression;
using SharpFF.Util;

namespace SharpFF.Codec.CPort;

internal sealed class z_stream_s
{
    public PU8 next_in, next_out;
    public uint avail_in, avail_out;
    public ulong total_in, total_out;
    public string msg;
    internal Inflater? In;
    internal MemoryStream? Out;
    internal ZLibStream? Z;
    internal int Level, OutPos;
}
internal sealed class FFZStream { public z_stream_s zstream = new(); public int inited; public void Clear() => (zstream, inited) = (new(), 0); public void CopyFrom(FFZStream o) => (zstream, inited) = (o.zstream, o.inited); }

/// <summary>A resumable zlib inflater: input and output may be split anywhere.</summary>
internal sealed class Inflater
{
    private const int MaxBits = 15, Fast = 10;
    private enum S { Header, Block, StoredLen, Stored, Dyn, Codes, Copy, Check, Done, Bad }
    private readonly byte[] _window = new byte[32768];
    private int _wpos, _wlen;
    private ulong _bits;
    private int _n;
    private S _s;
    private bool _last, _starved;
    private int _len, _dist;
    private uint _adler = 1;
    // Decoding tables: 2^15 entries for (symbol << 4 | length)
    private readonly ushort[] _lit = new ushort[1 << MaxBits], _dst = new ushort[1 << MaxBits];
    private int _litBits, _dstBits;
    private readonly byte[] _lens = new byte[320];
    private int _nlen, _ndist, _ncode, _have;
    private bool _codeTable;
    private readonly ushort[] _cl = new ushort[128];

    public void Reset()
    {
        (_wpos, _wlen, _bits, _n, _s, _last, _adler) = (0, 0, 0, 0, S.Header, false, 1);
    }

    private static ReadOnlySpan<byte> Order => [16, 17, 18, 0, 8, 7, 9, 6, 10, 5, 11, 4, 12, 3, 13, 2, 14, 1, 15];
    private static ReadOnlySpan<ushort> LenBase => [3, 4, 5, 6, 7, 8, 9, 10, 11, 13, 15, 17, 19, 23, 27, 31, 35, 43, 51, 59, 67, 83, 99, 115, 131, 163, 195, 227, 258, 0, 0, 0];
    private static ReadOnlySpan<byte> LenExtra => [0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2, 3, 3, 3, 3, 4, 4, 4, 4, 5, 5, 5, 5, 0, 0, 0, 0];
    private static ReadOnlySpan<ushort> DistBase => [1, 2, 3, 4, 5, 7, 9, 13, 17, 25, 33, 49, 65, 97, 129, 193, 257, 385, 513, 769, 1025, 1537, 2049, 3073, 4097, 6145, 8193, 12289, 16385, 24577, 0, 0];
    private static ReadOnlySpan<byte> DistExtra => [0, 0, 0, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8, 8, 9, 9, 10, 10, 11, 11, 12, 12, 13, 13, 0, 0];

    /// <summary>Builds a flat table; returns its index width or -1 for an invalid code. Kind: 0 code lengths, 1 literals, 2 distances.</summary>
    private static int Build(ushort[] t, ReadOnlySpan<byte> lens, int kind)
    {
        Span<int> count = stackalloc int[16], next = stackalloc int[16];
        count.Clear();
        foreach (byte l in lens) count[l]++;
        int max = 15;
        while (max > 0 && count[max] == 0) max--;
        if (max == 0) { t.AsSpan(0, 2).Clear(); return 1; }
        int left = 1;
        for (int i = 1; i <= 15; i++) { left = (left << 1) - count[i]; if (left < 0) return -1; }
        if (left > 0 && (kind == 0 || max != 1)) return -1;
        int code = 0;
        count[0] = 0;
        for (int i = 1; i <= 15; i++) { code = (code + count[i - 1]) << 1; next[i] = code; }
        t.AsSpan(0, 1 << max).Clear();
        for (int s = 0; s < lens.Length; s++)
        {
            int l = lens[s];
            if (l == 0) continue;
            int c = next[l]++, r = 0;
            for (int i = 0; i < l; i++) r |= (c >> i & 1) << (l - 1 - i);
            for (; r < 1 << max; r += 1 << l) t[r] = (ushort)(s << 4 | l);
        }
        return max;
    }

    /// <summary>inflate(). Returns a zlib code: 0 ok, 1 stream end, -3 data error, -5 no progress.</summary>
    public int Run(z_stream_s z, int flush)
    {
        var src = z.avail_in == 0 ? default : z.next_in.Bytes((int)z.avail_in);
        var dst = z.avail_out == 0 ? default : z.next_out.Bytes((int)z.avail_out);
        int i = 0, o = 0;
        _starved = false;
        Loop(src, dst, ref i, ref o);
        // Unused whole bytes go back to the input, but not the start of a code that the input splits.
        while (!_starved && _n >= 8 && i > 0) { _n -= 8; i--; }
        _bits &= (1UL << _n) - 1;
        if (o > 0)
        {
            _adler = Adler32.Update(_adler, dst[..o]);
            int none = 0;
            if (_s == S.Check) Loop(src, default, ref i, ref none); // the checksum may be complete already
            Remember(dst[..o]);
        }
        z.next_in.O += i; z.avail_in -= (uint)i; z.total_in += (uint)i;
        z.next_out.O += o; z.avail_out -= (uint)o; z.total_out += (uint)o;
        return _s switch { S.Done => 1, S.Bad => -3, _ => i == 0 && o == 0 || flush == 4 ? -5 : 0 };
    }

    private void Remember(ReadOnlySpan<byte> d)
    {
        if (d.Length >= 32768) { d[^32768..].CopyTo(_window); (_wpos, _wlen) = (0, 32768); return; }
        int k = Math.Min(d.Length, 32768 - _wpos);
        d[..k].CopyTo(_window.AsSpan(_wpos));
        d[k..].CopyTo(_window);
        _wpos = (_wpos + d.Length) & 32767;
        _wlen = Math.Min(32768, _wlen + d.Length);
    }

    private bool Need(ReadOnlySpan<byte> src, ref int i, int n)
    {
        while (_n < n)
        {
            if (i >= src.Length) { _starved = true; return false; }
            _bits |= (ulong)src[i++] << _n;
            _n += 8;
        }
        return true;
    }
    private int Take(int n) { int v = (int)(_bits & ((1u << n) - 1)); _bits >>= n; _n -= n; return v; }

    private void Loop(ReadOnlySpan<byte> src, Span<byte> dst, ref int i, ref int o)
    {
        while (true)
            switch (_s)
            {
                case S.Header:
                    if (!Need(src, ref i, 16)) return;
                    int h = Take(16);
                    _s = ((h & 255) * 256 + (h >> 8)) % 31 != 0 || (h & 15) != 8 || (h >> 4 & 15) > 7 || (h >> 8 & 32) != 0 ? S.Bad : S.Block;
                    break;
                case S.Block:
                    if (_last) { Take(_n & 7); _s = S.Check; break; }
                    if (!Need(src, ref i, 3)) return;
                    _last = Take(1) != 0;
                    switch (Take(2))
                    {
                        case 0: Take(_n & 7); _s = S.StoredLen; break;
                        case 1:
                            _lens.AsSpan(0, 144).Fill(8); _lens.AsSpan(144, 112).Fill(9); _lens.AsSpan(256, 24).Fill(7); _lens.AsSpan(280, 8).Fill(8);
                            _litBits = Build(_lit, _lens.AsSpan(0, 288), 1);
                            _lens.AsSpan(0, 32).Fill(5);
                            _dstBits = Build(_dst, _lens.AsSpan(0, 32), 2);
                            _s = S.Codes;
                            break;
                        case 2: (_s, _have, _ncode, _codeTable) = (S.Dyn, 0, 0, false); break;
                        default: _s = S.Bad; break;
                    }
                    break;
                case S.StoredLen:
                    if (!Need(src, ref i, 32)) return;
                    int a = Take(16), b = Take(16);
                    (_len, _s) = (a, a == (b ^ 0xffff) ? S.Stored : S.Bad);
                    break;
                case S.Stored:
                    while (_len > 0 && _n >= 8 && o < dst.Length) { dst[o++] = (byte)Take(8); _len--; }
                    if (_len > 0)
                    {
                        int k = Math.Min(_len, Math.Min(src.Length - i, dst.Length - o));
                        if (k <= 0 || _n >= 8) return;
                        src.Slice(i, k).CopyTo(dst[o..]);
                        (i, o, _len) = (i + k, o + k, _len - k);
                        if (_len > 0) return;
                    }
                    _s = S.Block;
                    break;
                case S.Dyn:
                    if (!Dynamic(src, ref i)) return;
                    break;
                case S.Codes:
                    if (!Codes(src, dst, ref i, ref o)) return;
                    break;
                case S.Copy:
                    while (_len > 0 && o < dst.Length)
                    {
                        dst[o] = _dist <= o ? dst[o - _dist] : _window[(_wpos + o - _dist) & 32767];
                        o++; _len--;
                    }
                    if (_len > 0) return;
                    _s = S.Codes;
                    break;
                case S.Check:
                    if (o > 0) return; // Run adds the output to the checksum first
                    if (!Need(src, ref i, 32)) return;
                    uint c = (uint)_bits; _bits >>= 32; _n -= 32;
                    _s = System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(c) == _adler ? S.Done : S.Bad;
                    break;
                default: return;
            }
    }

    private bool Dynamic(ReadOnlySpan<byte> src, ref int i)
    {
        if (_ncode == 0)
        {
            if (!Need(src, ref i, 14)) return false;
            (_nlen, _ndist, _ncode) = (Take(5) + 257, Take(5) + 1, Take(4) + 4);
            if (_nlen > 286 || _ndist > 30) { _s = S.Bad; return true; }
            _lens.AsSpan(0, 19).Clear();
        }
        if (!_codeTable)
        {
            for (; _have < _ncode; _have++)
            {
                if (!Need(src, ref i, 3)) return false;
                _lens[Order[_have]] = (byte)Take(3);
            }
            _litBits = Build(_cl, _lens.AsSpan(0, 19), 0);
            if (_litBits < 0) { _s = S.Bad; return true; }
            (_codeTable, _have) = (true, 0);
        }
        while (_have < _nlen + _ndist)
        {
            int e;
            while (true)
            {
                e = _cl[_bits & ((1u << _litBits) - 1)];
                if ((e & 15) != 0 && (e & 15) <= _n) break;
                if ((e & 15) == 0 && _n >= _litBits) { _s = S.Bad; return true; }
                if (!Need(src, ref i, _n + 1)) return false;
            }
            int s = e >> 4, l = e & 15;
            if (s < 16) { Take(l); _lens[_have++] = (byte)s; continue; }
            int x = s == 16 ? 2 : s == 17 ? 3 : 7;
            if (!Need(src, ref i, l + x)) return false;
            Take(l);
            int rep = Take(x) + (s == 18 ? 11 : 3);
            if (s == 16 && _have == 0 || _have + rep > _nlen + _ndist) { _s = S.Bad; return true; }
            _lens.AsSpan(_have, rep).Fill(s == 16 ? _lens[_have - 1] : (byte)0);
            _have += rep;
        }
        if (_lens[256] == 0) { _s = S.Bad; return true; }
        _litBits = Build(_lit, _lens.AsSpan(0, _nlen), 1);
        _dstBits = Build(_dst, _lens.AsSpan(_nlen, _ndist), 2);
        _s = _litBits < 0 || _dstBits < 0 ? S.Bad : S.Codes;
        return true;
    }

    /// <summary>Literals and matches. Returns false when input or output ran out.</summary>
    private bool Codes(ReadOnlySpan<byte> src, Span<byte> dst, ref int ri, ref int ro)
    {
        int i = ri, o = ro, n = _n;
        ulong bits = _bits;
        ReadOnlySpan<ushort> lit = _lit.AsSpan(0, 1 << _litBits), dt = _dst.AsSpan(0, 1 << _dstBits);
        bool r = false;
        while (true)
        {
            if (n < 48)
            {
                if (src.Length - i >= 8)
                {
                    bits |= System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(src[i..]) << n;
                    int k = (63 - n) >> 3;
                    i += k; n += k * 8;
                    bits &= n == 64 ? ulong.MaxValue : (1UL << n) - 1;
                }
                else while (n <= 56 && i < src.Length) { bits |= (ulong)src[i++] << n; n += 8; }
            }
            int e = lit[(int)bits & (lit.Length - 1)], l = e & 15, s = e >> 4;
            if (l == 0 || l > n) { if (l == 0 && n >= _litBits) { _s = S.Bad; r = true; } else _starved = true; break; }
            if (s < 256)
            {
                if ((uint)o >= (uint)dst.Length) break;
                dst[o++] = (byte)s; bits >>= l; n -= l;
                continue;
            }
            if (s == 256) { bits >>= l; n -= l; _s = S.Block; r = true; break; }
            s -= 257;
            if (s >= 29) { _s = S.Bad; r = true; break; }
            int used = l, x = LenExtra[s], len = LenBase[s] + ((int)(bits >> used) & ((1 << x) - 1));
            used += x;
            int d = dt[(int)(bits >> used) & (dt.Length - 1)], dl = d & 15, ds = d >> 4;
            if (used > n || dl == 0 || used + dl > n) { if (used <= n && dl == 0 && n - used >= _dstBits) { _s = S.Bad; r = true; } else _starved = true; break; }
            used += dl;
            if (ds >= 30) { _s = S.Bad; r = true; break; }
            x = DistExtra[ds];
            int dist = DistBase[ds] + ((int)(bits >> used) & ((1 << x) - 1));
            used += x;
            if (used > n) { _starved = true; break; }
            if (o >= dst.Length) break;
            if (dist > o + _wlen) { _s = S.Bad; r = true; break; }
            bits >>= used; n -= used;
            if (dist <= o && len <= dst.Length - o)
            {
                if (dist >= len) dst.Slice(o - dist, len).CopyTo(dst.Slice(o, len));
                else if (dist == 1) dst.Slice(o, len).Fill(dst[o - 1]);
                else for (int k = 0; k < len; k++) dst[o + k] = dst[o + k - dist];
                o += len;
                continue;
            }
            (_len, _dist, _s, r) = (len, dist, S.Copy, true);
            break;
        }
        (ri, ro, _n, _bits) = (i, o, n, bits);
        return r;
    }

    /// <summary>inflateSync(): skips to a full flush point.</summary>
    public int Sync(z_stream_s z)
    {
        var s = z.avail_in == 0 ? default : z.next_in.Bytes((int)z.avail_in);
        int p = s.IndexOf((ReadOnlySpan<byte>)[0, 0, 255, 255]), k = p < 0 ? s.Length : p + 4;
        z.next_in.O += k; z.avail_in -= (uint)k; z.total_in += (uint)k;
        if (p < 0) return -3;
        (_s, _bits, _n, _last, _wlen, _wpos) = (S.Block, 0, 0, false, 0, 0);
        return 0;
    }
}

internal abstract partial class CLib
{
    public const int Z_NO_FLUSH = 0, Z_PARTIAL_FLUSH = 1, Z_SYNC_FLUSH = 2, Z_FULL_FLUSH = 3, Z_FINISH = 4, Z_OK = 0, Z_STREAM_END = 1, Z_DATA_ERROR = -3, Z_BUF_ERROR = -5;

    public static int ff_inflate_init(FFZStream z, object? log) { z.zstream = new() { In = new() }; z.inited = 1; return 0; }
    public static void ff_inflate_end(FFZStream z) { z.inited = 0; }
    public static int inflateReset(z_stream_s z) { z.In!.Reset(); z.total_in = z.total_out = 0; return 0; }
    public static int inflateSync(z_stream_s z) => z.In!.Sync(z);
    public static int inflate(z_stream_s z, int flush) => z.In!.Run(z, flush);
    [ThreadStatic] private static Inflater? t_inflater;
    [ThreadStatic] private static z_stream_s? t_stream;

    public static int uncompress(PU8 dst, ref ulong len, PU8 src, ulong size)
    {
        var inf = t_inflater ??= new();
        inf.Reset();
        var z = t_stream ??= new();
        (z.next_in, z.avail_in, z.next_out, z.avail_out, z.total_in, z.total_out) = (src, (uint)size, dst, (uint)Math.Min(len, uint.MaxValue), 0, 0);
        int r = inf.Run(z, 4);
        len = z.total_out;
        (z.next_in, z.next_out) = (default, default);
        return r == 1 ? 0 : r == -5 && z.avail_out != 0 ? -3 : r;
    }

    public static int ff_deflate_init(FFZStream z, int level, object? log) { z.zstream = new() { Level = level }; z.inited = 1; return deflateReset(z.zstream); }
    public static void ff_deflate_end(FFZStream z) { z.zstream?.Z?.Dispose(); z.inited = 0; }
    public static int deflateReset(z_stream_s z)
    {
        (z.Out, z.OutPos, z.total_in, z.total_out) = (new(), 0, 0, 0);
        z.Z = new(z.Out, new ZLibCompressionOptions { CompressionLevel = z.Level is < 0 or > 9 ? 6 : z.Level }, true);
        return 0;
    }
    public static int deflate(z_stream_s z, int flush)
    {
        if (z.avail_in > 0)
        {
            z.Z!.Write(z.next_in.Bytes((int)z.avail_in));
            z.next_in.O += (int)z.avail_in; z.total_in += z.avail_in; z.avail_in = 0;
        }
        if (flush == Z_FINISH) z.Z!.Dispose(); else if (flush != Z_NO_FLUSH) z.Z!.Flush();
        int n = (int)Math.Min(z.avail_out, z.Out!.Length - z.OutPos);
        if (n > 0) z.Out.GetBuffer().AsSpan(z.OutPos, n).CopyTo(z.next_out.Bytes(n));
        z.OutPos += n; z.next_out.O += n; z.avail_out -= (uint)n; z.total_out += (uint)n;
        return flush == Z_FINISH && z.OutPos == z.Out.Length ? 1 : 0;
    }
    public static ulong deflateBound(z_stream_s z, ulong n) => n + (n >> 12) + (n >> 14) + (n >> 25) + 13 + 64;
    public static ulong compressBound(ulong n) => deflateBound(null!, n);
    public static int compress2(PU8 dst, ref ulong len, PU8 src, ulong size, int level)
    {
        var z = new z_stream_s { Level = level, next_in = src, avail_in = (uint)size, next_out = dst, avail_out = (uint)len };
        deflateReset(z);
        int r = deflate(z, 4);
        len = z.total_out;
        return r == 1 ? 0 : -5;
    }
}
