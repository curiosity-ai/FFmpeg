// Port of inner loops of libavcodec/{vqcdec,fraps,loco}.c and golomb.h (LGPL-2.1-or-later).
// Hand-written replacements for translated loops that were more than twice as slow as C.
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using FFmpeg.Util;

namespace FFmpeg.Codec.CPort;

internal partial class Vqc
{
    private short[] _coeff = [], _t1 = [], _t2 = [];
    private readonly short[] _book = new short[1024];

    public int decode_vectors(VqcContext s, PU8 buf, int size, int width, int height)
    {
        int total = 3 * width * height / 2;
        var vec = s.vectors.A.AsSpan(s.vectors.O);
        vec[..total].Clear();
        if (size < 0 || buf.IsNull) return AVERROR_INVALIDDATA;
        var data = buf.A.AsSpan(buf.O);
        int pos = 0, bits = size * 8, max = bits + 8, end = width * height * 3 / 2;
        var table = vector_vlc.A.AsSpan(vector_vlc.O);
        for (int i = 0, start = 0; i < total / 32; i++, start += 32)
        {
            int d = start;
            ulong c = Peek(data, pos);
            vec[d++] = (byte)(c >> 56);
            vec[d++] = (byte)(c >> 48);
            pos = Math.Min(max, pos + 16);
            while (true)
            {
                c = Peek(data, pos);
                if (c >> 62 == 2) break;
                if (d >= end - 1) return 0;
                if (bits - pos < 4) return AVERROR_INVALIDDATA;
                if (c >> 60 == 0)
                {
                    vec[d++] = 0;
                    vec[d++] = 0;
                    pos = Math.Min(max, pos + 4);
                    continue;
                }
                var e = table[(int)(c >> 64 - VECTOR_VLC_BITS)].Value;
                int n = e.len, v = e.sym;
                if (v is >= SKIP_3 and <= SKIP_6) d += v - SKIP_3 + 3;
                else if (v == SIGNED_8BIT) { vec[d++] = (byte)(c << n >> 56); n += 8; }
                else if (v == SIGNED_6BIT) { vec[d++] = (byte)((long)(c << n) >> 58); n += 6; }
                else vec[d++] = (byte)v;
                pos = Math.Min(max, pos + n);
            }
            pos = Math.Min(max, pos + 2);
        }
        return 0;
    }

    /// <summary>The bits from pos on, at least 57 of them; zeros behind the buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Peek(ReadOnlySpan<byte> d, int pos)
    {
        int p = pos >> 3;
        return (p + 8 <= d.Length ? BinaryPrimitives.ReadUInt64BigEndian(d.Slice(p, 8)) : Tail(d, p)) << (pos & 7);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ulong Tail(ReadOnlySpan<byte> d, int p)
    {
        ulong v = 0;
        for (int i = 0; i < 8; i++) v = v << 8 | (p + i < d.Length ? d[p + i] : 0u);
        return v;
    }

    public void load_coeffs(VqcContext s, PU8 vectors, int width, int w)
    {
        if (_coeff.Length < w * 2) (_coeff, _t1, _t2) = (new short[w * 2], new short[w], new short[w]);
        for (int i = 0; i < 1024; i += 16) Vector256.Create(new ReadOnlySpan<byte>(s.codebook.A, s.codebook.O + i * 2, 32)).AsInt16().CopyTo(_book, i);
        ReadOnlySpan<short> b0 = _book.AsSpan(0, 256), b1 = _book.AsSpan(256, 256), b2 = _book.AsSpan(512, 256), b3 = _book.AsSpan(768, 256);
        var v = new ReadOnlySpan<byte>(vectors.A, vectors.O, width * 32);
        for (int half = 0; half < 2; half++)
        {
            var c = _coeff.AsSpan(half * w, w);
            var a = c[..(width * 2)];
            var b = c.Slice(w >> 3, width * 2);
            var d = c.Slice(w >> 2, width * 4);
            var e = c.Slice(w >> 1, width * 8);
            for (var t = v; t.Length >= 32; t = t[32..], a = a[2..], b = b[2..], d = d[4..], e = e[8..])
            {
                (a[0], a[1]) = (b0[t[half * 2]], b0[t[half * 2 + 1]]);
                (b[0], b[1]) = (b1[t[half * 2 + 4]], b1[t[half * 2 + 5]]);
                var q = t.Slice(8 + half * 4, 4);
                (d[0], d[1], d[2], d[3]) = (b2[q[0]], b2[q[1]], b2[q[2]], b2[q[3]]);
                for (int k = 0; k < 8; k += 4)
                {
                    q = t.Slice(16 + half * 8 + k, 4);
                    var o = e.Slice(k, 4);
                    if ((q[0] | q[1] | q[2] | q[3]) != 0) (o[0], o[1], o[2], o[3]) = (b3[q[0]], b3[q[1]], b3[q[2]], b3[q[3]]);
                    else o.Clear();
                }
            }
        }
    }

    private static void Lift(ReadOnlySpan<short> a, ReadOnlySpan<short> b, Span<short> dst, int width)
    {
        int n = width / 2;
        a = a[..n]; b = b[..n]; dst = dst[..width];
        int s0 = a[0] + (b[0] >> 1), i = 0;
        for (; i < a.Length - 1 && i < b.Length - 1; i++)
        {
            int e = (short)s0, x = b[i];
            s0 = a[i + 1] + ((x + b[i + 1]) >> 1);
            var o = dst.Slice(i * 2, 2);
            o[1] = (short)(((e + s0) >> 1) - 2 * x);
            o[0] = (short)e;
        }
        dst[width - 2] = (short)s0;
        dst[width - 1] = (short)(a[n - 1] + ((b[n - 2] - 2 * b[n - 1]) >> 2) - b[n - 1]);
    }

    private static byte Clip(int x) => x >= -128 ? x <= 127 ? (byte)(x + 0x80) : (byte)0 : (byte)0xFF; // as in C

    private static void LiftClip(ReadOnlySpan<short> a, ReadOnlySpan<short> b, Span<byte> dst, int width)
    {
        int n = width / 2;
        a = a[..n]; b = b[..n]; dst = dst[..width];
        int s0 = a[0] + (b[0] >> 1), i = 0;
        for (; i < a.Length - 1 && i < b.Length - 1; i++)
        {
            int x = b[i], t = a[i + 1] + ((x + b[i + 1]) >> 1);
            var o = dst.Slice(i * 2, 2);
            o[1] = MathUtil.ClipUInt8(((t + s0) >> 1) - 2 * x + 0x80);
            o[0] = MathUtil.ClipUInt8(s0 + 0x80);
            s0 = t;
        }
        dst[width - 2] = Clip(s0);
        dst[width - 1] = Clip(a[n - 1] + ((b[n - 2] - 2 * b[n - 1]) >> 2) - b[n - 1]);
    }

    public void decode_strip(VqcContext s, PU8 dst, int stride, int width)
    {
        Span<short> c = _coeff, lo = c[..width], hi = c.Slice(width, width);
        int i = 0;
        for (; i <= width - 16; i += 16)
        {
            var a = Vector256.Create((ReadOnlySpan<short>)lo[i..]);
            var b = Vector256.Create((ReadOnlySpan<short>)hi[i..]);
            (a - b).CopyTo(lo[i..]);
            (a + b).CopyTo(hi[i..]);
        }
        for (; i < width; i++) (lo[i], hi[i]) = ((short)(lo[i] - hi[i]), (short)(lo[i] + hi[i]));
        for (int y = 0; y < 2; y++)
        {
            var r = y == 0 ? lo : hi;
            Lift(r, r[(width / 8)..], _t1, width / 4);
            Lift(_t1, r[(width / 4)..], _t2, width / 2);
            LiftClip(_t2, r[(width / 2)..], new Span<byte>(dst.A, dst.O + y * stride, width), width);
        }
    }
}

internal partial class Fraps
{
    /// <summary>Two luma lines and one line of each chroma plane: 24 bytes for 8x2 pixels.</summary>
    public static void row(PU8 y1, PU8 y2, PU8 cr, PU8 cb, PU32 src, int n)
    {
        if (n <= 0) return;
        Span<byte> a = y1.Bytes(n * 8), b = y2.Bytes(n * 8), c = cr.Bytes(n * 4), d = cb.Bytes(n * 4);
        for (var s = new ReadOnlySpan<byte>(src.A, src.O, n * 24); s.Length >= 24; s = s[24..], a = a[8..], b = b[8..], c = c[4..], d = d[4..])
        {
            BinaryPrimitives.WriteUInt64LittleEndian(a, BinaryPrimitives.ReadUInt64LittleEndian(s));
            BinaryPrimitives.WriteUInt64LittleEndian(b, BinaryPrimitives.ReadUInt64LittleEndian(s[8..]));
            BinaryPrimitives.WriteUInt32LittleEndian(c, BinaryPrimitives.ReadUInt32LittleEndian(s[16..]));
            BinaryPrimitives.WriteUInt32LittleEndian(d, BinaryPrimitives.ReadUInt32LittleEndian(s[20..]));
        }
    }
}

internal partial class Loco
{
    private static uint Bit(ReadOnlySpan<byte> d, int at) => (uint)(at >> 3) < (uint)d.Length ? (uint)d[at >> 3] >> (7 - (at & 7)) & 1 : 0;

    /// <summary>get_ur_golomb_jpegls without a limit, near the end of the data or for long codes.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int SlowCode(ReadOnlySpan<byte> d, ref int position, int k)
    {   // the reader of C stops eight bits behind the end, and takes short codes without looking at the end
        int pos = position, i = 0, bits = d.Length * 8, max = bits + 8, n = 0;
        while (n < 32 && Bit(d, pos + n) == 0) n++;
        if (n + k <= 24) i = n;
        else while (Bit(d, pos + i) == 0 && bits - Math.Min(max, pos + i + 1) > 0) i++;
        pos = Math.Min(max, pos + i + 1);
        uint v = 0;
        for (int j = 0; j < k; j++) v = v << 1 | Bit(d, pos + j);
        position = Math.Min(max, pos + k);
        return (int)(v + (uint)(i << k));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Code(ReadOnlySpan<byte> d, ref int pos, int k)
    {
        int p = pos >> 3;
        if (p + 8 <= d.Length)
        {
            ulong c = BinaryPrimitives.ReadUInt64BigEndian(d.Slice(p, 8)) << (pos & 7);
            int n = BitOperations.LeadingZeroCount(c);
            if (n + k < 57)
            {
                pos += n + 1 + k;
                return (int)(c << n << 1 >> 1 >> (63 - k)) + (n << k);
            }
        }
        int at = pos;
        int v = SlowCode(d, ref at, k);
        pos = at;
        return v;
    }

    /// <summary>The whole plane in one loop, with the state of the Rice coder (RICEContext, loco_get_rice) in locals.</summary>
    public int loco_decode_plane(LOCOContext l, PU8 data, int width, int height, int stride, PU8 buf, int buf_size)
    {
        if (buf_size <= 0) return -1;
        var d = new ReadOnlySpan<byte>(buf.A, buf.O, buf_size);
        int pos = 0, bits = d.Length * 8, save = 0, run = 0, run2 = 0, sum = 8, count = 1, k = 3, lossy = l.lossy;
        var row = data.A.AsSpan(data.O, width);
        ReadOnlySpan<byte> above = row;
        for (int y = 0; y < height; y++)
        {
            if (y > 0)
            {
                above = row;
                row = data.A.AsSpan(data.O + y * stride, width);
            }
            int b = y > 0 ? above[0] : 128, c = b;
            for (int x = 0; x < row.Length && x < above.Length; x++)
            {
                int v = 0;
                if (run > 0) run--;
                else
                {
                    if (bits - pos < 1) return x > 0 && y > 0 ? -1 : AVERROR_INVALIDDATA;
                    v = Code(d, ref pos, k);
                    if (v == -1) return x > 0 && y > 0 ? -1 : AVERROR_INVALIDDATA;
                    sum += (int)((uint)v + 1 >> 1);
                    if (v != 0)
                    {
                        if (run2 > 0)
                        {
                            save = run2 > 2 ? save + run2 : save - 3;
                            run2 = 0;
                        }
                        v = (int)((uint)v >> 1) + lossy ^ -(v & 1);
                    }
                    else if (save >= 0)
                    {
                        run = Code(d, ref pos, 2);
                        if (run == -1) return x > 0 && y > 0 ? -1 : AVERROR_INVALIDDATA;
                        save = run > 1 ? save + run + 1 : save - 3;
                    }
                    else run2++;
                }
                if (++count == 16) (sum, count) = (sum >> 1, 8);
                // loco_get_rice_param: the smallest shift, up to 9, that makes count reach sum. A loop with predictable
                // branches is faster than counting zeros, which makes every sample wait for the previous one.
                k = 0;
                for (int t = count; sum > t && k < 9; t <<= 1) k++;
                if (x > 0 && y > 0)
                {
                    int a = above[x];
                    // mid_pred without branches (the JIT does not use cmov in loops): g = a + b - c clamped to [min, max]
                    int e = a - b, t = e & e >> 31, lo = b + t, hi = a - t, g = a + b - c;
                    e = g - lo;
                    g = lo + (e & ~(e >> 31));
                    e = g - hi;
                    b = hi + (e & e >> 31);
                    c = a;
                }
                b = b + v & 255;
                row[x] = (byte)b;
            }
        }
        return pos + 7 >> 3;
    }
}
