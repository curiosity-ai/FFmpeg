// Port of libavcodec/exr.c and exrdsp.c (LGPL-2.1-or-later).
// Hand-written replacements of the machine-translated functions (see tools/c2cs/modules_images.py).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace FFmpeg.Codec.CPort;

internal partial class Exr
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ushort R16(ReadOnlySpan<byte> s, int o) => BinaryPrimitives.ReadUInt16LittleEndian(s.Slice(o, 2));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void W16(Span<byte> s, int o, ushort v) => BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(o, 2), v);

    public void copy_samples(PU8 dst, PU8 src, int n, int step, int size)
    {
        if (n <= 0) return;
        ReadOnlySpan<byte> s = src.Bytes(n * size);
        var d = dst.Bytes((n - 1) * step + size);
        if (step == size) { s.CopyTo(d); return; }
        if (size == 2)
        {
            for (; s.Length > 2; s = s[2..], d = d[step..]) W16(d, 0, R16(s, 0));
            W16(d, 0, R16(s, 0));
            return;
        }
        for (; s.Length > 4; s = s[4..], d = d[step..]) BinaryPrimitives.WriteUInt32LittleEndian(d, BinaryPrimitives.ReadUInt32LittleEndian(s));
        BinaryPrimitives.WriteUInt32LittleEndian(d, BinaryPrimitives.ReadUInt32LittleEndian(s));
    }

    /// <summary>The high halves of 32-bit samples; the step counts 16-bit samples.</summary>
    public void copy_high(PU16 dst, PU8 src, int n, int step)
    {
        if (n <= 0) return;
        ReadOnlySpan<byte> s = src.Bytes(n * 4);
        var d = dst.Bytes(((n - 1) * step + 1) * 2);
        for (int o = 0; s.Length >= 4; s = s[4..], o += step * 2) W16(d, o, R16(s, 2));
    }

    public int rle(PU8 dst, PU8 src, int compressed_size, int uncompressed_size)
    {
        const int Invalid = -1094995529;
        ReadOnlySpan<byte> s = src.Bytes(compressed_size);
        var d = dst.Bytes(uncompressed_size);
        while (s.Length > 0)
        {
            int count = (sbyte)s[0];
            if (count < 0)
            {
                count = -count;
                if (count > d.Length || count + 1 > s.Length) return Invalid;
                s.Slice(1, count).CopyTo(d);
                s = s[(count + 1)..];
            }
            else
            {
                count++;
                if (count > d.Length || s.Length < 2) return Invalid;
                d[..count].Fill(s[1]);
                s = s[2..];
            }
            d = d[count..];
        }
        return d.Length != 0 ? Invalid : 0;
    }

    public void reorder_pixels_scalar(PU8 dst, PU8 src, long size)
    {
        int half = (int)(size / 2), i = 0;
        ReadOnlySpan<byte> a = src.Bytes(half), b = (src + half).Bytes(half);
        var d = dst.Bytes(half * 2);
        for (; i <= half - 32; i += 32)
        {
            Vector256<byte> x = Vector256.Create(a.Slice(i, 32)), y = Vector256.Create(b.Slice(i, 32));
            (Vector256.WidenLower(x) | Vector256.ShiftLeft(Vector256.WidenLower(y), 8)).AsByte().CopyTo(d.Slice(i * 2, 32));
            (Vector256.WidenUpper(x) | Vector256.ShiftLeft(Vector256.WidenUpper(y), 8)).AsByte().CopyTo(d.Slice(i * 2 + 32, 32));
        }
        for (; i < half; i++) { d[i * 2] = a[i]; d[i * 2 + 1] = b[i]; }
    }

    /// <summary>s[i + 1] += s[i] - 128: the sum of all samples so far, with the top bit flipped at odd positions.</summary>
    public void predictor_scalar(PU8 src, long size)
    {
        var s = src.Bytes((int)size);
        byte sum = 0;
        var flip = Vector128.Create((ushort)0x8000).AsByte();
        var last = Vector128.Create(0xFFFFFFFFFFFFFFFF, 0x0707070707070707).AsByte();
        int i = 0;
        for (; i <= s.Length - 16; i += 16)
        {
            var v = Vector128.Create((ReadOnlySpan<byte>)s.Slice(i, 16));
            v += Vector128.ShiftLeft(v.AsUInt64(), 8).AsByte();
            v += Vector128.ShiftLeft(v.AsUInt64(), 16).AsByte();
            v += Vector128.ShiftLeft(v.AsUInt64(), 32).AsByte();
            v += Vector128.Shuffle(v, last);
            v += Vector128.Create(sum);
            sum = v.GetElement(15);
            (v ^ flip).CopyTo(s.Slice(i, 16));
        }
        for (; i < s.Length; i++)
        {
            sum += s[i];
            s[i] = (byte)(sum ^ (i & 1) << 7);
        }
    }

    public void apply_lut(PU16 lut, PU16 dst, int dsize)
    {
        ReadOnlySpan<byte> t = lut.Bytes(65536 * 2);
        for (var d = dst.Bytes(dsize * 2); d.Length >= 2; d = d[2..]) W16(d, 0, R16(t, R16(d, 0) * 2));
    }

    private readonly FFmpeg.Codec.Images.ExrHuffman _huffman = new();

    /// <summary>The generated code (_any) is left for damaged files.</summary>
    public int huf_uncompress(EXRContext s, EXRThreadData td, GetByteContext gb, PU16 dst, int dst_size)
    {
        if (!_huffman.TryDecode(gb.buffer.Bytes(bytestream2_get_bytes_left(gb)), dst.Bytes(2 * dst_size), out bool valid))
            return huf_uncompress_any(s, td, gb, dst, dst_size);
        return valid ? 0 : -1094995529;
    }

    public int huf_decode(VLC vlc, GetByteContext gb, int nbits, int run_sym, int no, PU16 @out)
    {
        ReadOnlySpan<byte> s = gb.buffer.A.AsSpan(gb.buffer.O);
        s = s[..(int)Math.Min(s.Length, ((long)nbits + 7 >> 3) + 64)];
        ReadOnlySpan<VLCElem> table = vlc.table.A.AsSpan(vlc.table.O);
        var d = @out.Bytes(no * 2);
        int pos = 0, oe = 0; // in bits
        while (pos < nbits && oe < no)
        {
            uint w = Peek(s, pos);
            var e = table[(int)(w >> 20)];
            int len = e.len, sym = e.sym;
            // two more levels of tables for codes of more than 12 bits
            for (int level = 0, bits = 12; level < 2 && len < 0; level++)
            {
                pos += bits;
                bits = -len;
                e = table[(int)(Peek(s, pos) >> 32 - bits) + sym];
                len = e.len; sym = e.sym;
            }
            pos += len;
            ushort x = (ushort)sym;
            if (x == run_sym)
            {
                int run = (int)(Peek(s, pos) >> 24);
                pos += 8;
                if (oe == 0 || oe + run > no) return -1094995529;
                ushort fill = R16(d, oe * 2 - 2);
                for (; run > 0; run--) W16(d, oe++ * 2, fill);
            }
            else W16(d, oe++ * 2, x);
        }
        return 0;
    }

    /// <summary>The next 25 or more bits at the top; zeros behind the end.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Peek(ReadOnlySpan<byte> s, int pos)
    {
        int o = pos >> 3;
        return (uint)o <= (uint)(s.Length - 4) && s.Length >= 4 ? BinaryPrimitives.ReadUInt32BigEndian(s.Slice(o, 4)) << (pos & 7) : Tail(s, o) << (pos & 7);
        static uint Tail(ReadOnlySpan<byte> s, int o)
        {
            uint v = 0;
            for (int i = 0; i < 4; i++) v = v << 8 | ((uint)(o + i) < (uint)s.Length ? s[o + i] : 0u);
            return v;
        }
    }

    private interface IWave { static abstract void Do(int l, int h, out int a, out int b); }
    private readonly struct Wave14 : IWave
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Do(int l, int h, out int a, out int b) { int hi = (short)h; a = (short)l + (hi & 1) + (hi >> 1); b = a - hi; }
    }
    private readonly struct Wave16 : IWave
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Do(int l, int h, out int a, out int b) { h &= 0xFFFF; b = (l & 0xFFFF) - (h >> 1) & 0xFFFF; a = h + b - 0x8000 & 0xFFFF; }
    }

    public void wav_decode(PU16 @in, int nx, int ox, int ny, int oy, ushort mx)
    {
        if (nx <= 0 || ny <= 0) return;
        var d = @in.Bytes((oy * (ny - 1) + ox * (nx - 1) + 1) * 2);
        if (mx < 1 << 14) Wave<Wave14>(d, nx, ox, ny, oy); else Wave<Wave16>(d, nx, ox, ny, oy);
    }

    private static void Wave<TWave>(Span<byte> d, int nx, int ox, int ny, int oy) where TWave : struct, IWave
    {
        int n = Math.Min(nx, ny), p = 1;
        while (p <= n) p <<= 1;
        p >>= 1;
        int p2 = p;
        p >>= 1;
        for (; p >= 1; p2 = p, p >>= 1)
        {
            int dx = ox * p * 2, y = 0; // in bytes
            for (; y <= ny - p2; y += p2)
            {
                var top = d[(y * oy * 2)..]; var low = d[((y + p) * oy * 2)..];
                int x = Rows<TWave>(top, low, nx, ox, p, p2);
                if ((nx & p) != 0)
                {
                    int o = x * ox * 2;
                    TWave.Do(R16(top, o), R16(low, o), out int a, out int b);
                    W16(low, o, (ushort)b); W16(top, o, (ushort)a);
                }
            }
            if ((ny & p) != 0)
            {
                var row = d[(y * oy * 2)..];
                for (int x = 0; x <= nx - p2; x += p2)
                {
                    int o = x * ox * 2;
                    TWave.Do(R16(row, o), R16(row, o + dx), out int a, out int b);
                    W16(row, o + dx, (ushort)b); W16(row, o, (ushort)a);
                }
            }
        }
    }

    /// <summary>The 2x2 transforms of one pair of rows. Returns the column behind the last.</summary>
    private static int Rows<TWave>(Span<byte> top, Span<byte> low, int nx, int ox, int p, int p2) where TWave : struct, IWave
    {
        int dx = ox * p * 2, step = ox * p2 * 2, x = 0;
        for (int o = 0; x <= nx - p2; x += p2, o += step)
        {
            var t = top.Slice(o, dx + 2); var l = low.Slice(o, dx + 2);
            TWave.Do(R16(t, 0), R16(l, 0), out int i00, out int i10);
            TWave.Do(R16(t, dx), R16(l, dx), out int i01, out int i11);
            TWave.Do(i00, i01, out int a, out int b);
            W16(t, 0, (ushort)a); W16(t, dx, (ushort)b);
            TWave.Do(i10, i11, out a, out b);
            W16(l, 0, (ushort)a); W16(l, dx, (ushort)b);
        }
        return x;
    }

    public int pxr24_uncompress(EXRContext s, PU8 src, int compressed_size, int uncompressed_size, EXRThreadData td)
    {
        const int Invalid = -1094995529;
        int w = td.xsize;
        ulong expected = 0;
        for (int i = 0; i < s.nb_channels; i++) expected += (ulong)(w * td.ysize * Planes(s.channels[i].pixel_type));
        ulong len = expected;
        if (uncompress(td.tmp, ref len, src, (ulong)compressed_size) != 0 || len != expected) return Invalid;
        ReadOnlySpan<byte> p = td.tmp.Bytes((int)expected);
        var d = td.uncompressed_data.A.AsSpan(td.uncompressed_data.O);
        for (int y = 0; y < td.ysize; y++)
            for (int c = 0; c < s.nb_channels; c++)
            {
                uint pixel = 0;
                int type = s.channels[c].pixel_type, n = Planes(type);
                ReadOnlySpan<byte> p0 = p[..w], p1 = p.Slice(w, w), p2 = n > 2 ? p.Slice(w * 2, w) : default, p3 = n > 3 ? p.Slice(w * 3, w) : default;
                if (type == 1)
                {
                    var o = d[..(w * 2)];
                    for (int x = 0; x < p0.Length && x < p1.Length; x++)
                    {
                        pixel += (uint)p0[x] << 8 | p1[x];
                        W16(o, x * 2, (ushort)pixel);
                    }
                    d = d[(w * 2)..];
                }
                else
                {
                    var o = d[..(w * 4)];
                    for (int x = 0; x < p0.Length && x < p1.Length && x < p2.Length; x++)
                    {
                        pixel += (uint)p0[x] << 24 | (uint)p1[x] << 16 | (uint)p2[x] << 8 | ((uint)x < (uint)p3.Length ? p3[x] : 0u);
                        BinaryPrimitives.WriteUInt32LittleEndian(o.Slice(x * 4, 4), pixel);
                    }
                    d = d[(w * 4)..];
                }
                p = p[(n * w)..];
            }
        return 0;

        // float: 24 bits, half: 16, uint: 32
        static int Planes(int type) => type == 2 ? 3 : type == 1 ? 2 : 4;
    }

    /// <summary>unpack_14: a 4x4 block, one row in each value.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Unpack14(ReadOnlySpan<byte> b, out ulong r0, out ulong r1, out ulong r2, out ulong r3)
    {
        ulong h = BinaryPrimitives.ReadUInt64BigEndian(b), l = BinaryPrimitives.ReadUInt64BigEndian(b.Slice(6, 8));
        int shift = (int)(h >> 42) & 15;
        uint bias = 0x20u << shift;
        // sixteen bits, six of the shift, then fifteen differences of six bits: 22..63 are in h, 64..111 in l
        uint s0 = (uint)(h >> 48);
        uint s4 = s0 + (((uint)(h >> 36) & 63) << shift) - bias, s8 = s4 + (((uint)(h >> 30) & 63) << shift) - bias, s12 = s8 + (((uint)(h >> 24) & 63) << shift) - bias;
        uint s1 = s0 + (((uint)(h >> 18) & 63) << shift) - bias, s5 = s4 + (((uint)(h >> 12) & 63) << shift) - bias, s9 = s8 + (((uint)(h >> 6) & 63) << shift) - bias, s13 = s12 + (((uint)h & 63) << shift) - bias;
        uint s2 = s1 + (((uint)(l >> 42) & 63) << shift) - bias, s6 = s5 + (((uint)(l >> 36) & 63) << shift) - bias, s10 = s9 + (((uint)(l >> 30) & 63) << shift) - bias, s14 = s13 + (((uint)(l >> 24) & 63) << shift) - bias;
        uint s3 = s2 + (((uint)(l >> 18) & 63) << shift) - bias, s7 = s6 + (((uint)(l >> 12) & 63) << shift) - bias, s11 = s10 + (((uint)(l >> 6) & 63) << shift) - bias, s15 = s14 + (((uint)l & 63) << shift) - bias;
        r0 = Row(s0, s1, s2, s3); r1 = Row(s4, s5, s6, s7); r2 = Row(s8, s9, s10, s11); r3 = Row(s12, s13, s14, s15);
    }

    /// <summary>Four values; with the top bit set it is cleared, else all bits are inverted.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Row(uint a, uint b, uint c, uint d)
    {
        ulong v = (ushort)a | (ulong)(ushort)b << 16 | (ulong)(ushort)c << 32 | (ulong)d << 48;
        return ~v ^ (v >> 15 & 0x0001000100010001) * 0x7FFF;
    }

    public int b44_uncompress(EXRContext s, PU8 src, int compressed_size, int uncompressed_size, EXRThreadData td)
    {
        const int Invalid = -1094995529;
        ReadOnlySpan<byte> p = src.Bytes(compressed_size);
        var d = td.uncompressed_data.A.AsSpan(td.uncompressed_data.O);
        int w = td.xsize, h = td.ysize, line = td.channel_line_size, target = 0;
        for (int c = 0; c < s.nb_channels; c++)
        {
            if (s.channels[c].pixel_type != 1)
            {
                if (p.Length < h * w * 4) return Invalid;
                for (int y = 0; y < h; y++, p = p[(w * 4)..]) p[..(w * 4)].CopyTo(d[(target * w + y * line)..]);
                target += 4;
                continue;
            }
            for (int y = 0; y < h; y += 4)
                for (int x = 0; x < w; x += 4)
                {
                    if (p.Length < 3) return Invalid;
                    ulong r0, r1, r2, r3;
                    if (p[2] == 0xFC)
                    {
                        uint v = BinaryPrimitives.ReadUInt16BigEndian(p);
                        r0 = r1 = r2 = r3 = Row(v, v, v, v);
                        p = p[3..];
                    }
                    else
                    {
                        if (p.Length < 14) return Invalid;
                        Unpack14(p, out r0, out r1, out r2, out r3);
                        p = p[14..];
                    }
                    int o = target * w + y * line + 2 * x;
                    if (x + 4 <= w && y + 4 <= h)
                    {
                        BinaryPrimitives.WriteUInt64LittleEndian(d.Slice(o, 8), r0);
                        BinaryPrimitives.WriteUInt64LittleEndian(d.Slice(o + line, 8), r1);
                        BinaryPrimitives.WriteUInt64LittleEndian(d.Slice(o + line * 2, 8), r2);
                        BinaryPrimitives.WriteUInt64LittleEndian(d.Slice(o + line * 3, 8), r3);
                        continue;
                    }
                    for (int j = 0; j < 4 && y + j < h; j++, (r0, r1, r2) = (r1, r2, r3), o += line)
                        for (int i = 0; i < 4 && x + i < w; i++) W16(d, o + i * 2, (ushort)(r0 >> i * 16));
                }
            target += 2;
        }
        return 0;
    }

    private static readonly float s_a = .5f * cosf((float)(Math.PI / 4)), s_b = .5f * cosf((float)(Math.PI / 16)), s_c = .5f * cosf((float)(Math.PI / 8)), s_d = .5f * cosf((float)(3 * Math.PI / 16)),
        s_e = .5f * cosf((float)(5 * Math.PI / 16)), s_f = .5f * cosf((float)(3 * Math.PI / 8)), s_g = .5f * cosf((float)(7 * Math.PI / 16));

    /// <summary>idct_1d for eight columns: the operations in the order of the C code, not fused</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Idct8(ref Vector256<float> v0, ref Vector256<float> v1, ref Vector256<float> v2, ref Vector256<float> v3, ref Vector256<float> v4, ref Vector256<float> v5, ref Vector256<float> v6, ref Vector256<float> v7)
    {
        float a = s_a, b = s_b, c = s_c, d = s_d, e = s_e, f = s_f, g = s_g;
        var b0 = v1 * b + v3 * d + v5 * e + v7 * g;
        var b1 = v1 * d - v3 * g - v5 * b - v7 * e;
        var b2 = v1 * e - v3 * b + v5 * g + v7 * d;
        var b3 = v1 * g - v3 * e + v5 * d - v7 * b;
        var t0 = (v0 + v4) * a; var t3 = (v0 - v4) * a;
        var t1 = v2 * c + v6 * f; var t2 = v2 * f - v6 * c;
        var g0 = t0 + t1; var g1 = t3 + t2; var g2 = t3 - t2; var g3 = t0 - t1;
        v0 = g0 + b0; v1 = g1 + b1; v2 = g2 + b2; v3 = g3 + b3;
        v4 = g3 - b3; v5 = g2 - b2; v6 = g1 - b1; v7 = g0 - b0;
    }

    /// <summary>One step of the transposition: three of these exchange rows and columns.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Zip(ref Vector256<float> a, ref Vector256<float> b, Vector256<float> x, Vector256<float> y)
    {
        a = Vector256.Create(ZipLow(x.GetLower(), y.GetLower()), ZipHigh(x.GetLower(), y.GetLower()));
        b = Vector256.Create(ZipLow(x.GetUpper(), y.GetUpper()), ZipHigh(x.GetUpper(), y.GetUpper()));
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<float> ZipLow(Vector128<float> x, Vector128<float> y) => System.Runtime.Intrinsics.X86.Sse.IsSupported ? System.Runtime.Intrinsics.X86.Sse.UnpackLow(x, y) : Vector128.Create(x[0], y[0], x[1], y[1]);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<float> ZipHigh(Vector128<float> x, Vector128<float> y) => System.Runtime.Intrinsics.X86.Sse.IsSupported ? System.Runtime.Intrinsics.X86.Sse.UnpackHigh(x, y) : Vector128.Create(x[2], y[2], x[3], y[3]);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose(ref Vector256<float> v0, ref Vector256<float> v1, ref Vector256<float> v2, ref Vector256<float> v3, ref Vector256<float> v4, ref Vector256<float> v5, ref Vector256<float> v6, ref Vector256<float> v7)
    {
        Vector256<float> a0 = v0, a1 = v1, a2 = v2, a3 = v3, a4 = v4, a5 = v5, a6 = v6, a7 = v7, b0 = default, b1 = default, b2 = default, b3 = default, b4 = default, b5 = default, b6 = default, b7 = default;
        Zip(ref b0, ref b1, a0, a4); Zip(ref b2, ref b3, a1, a5); Zip(ref b4, ref b5, a2, a6); Zip(ref b6, ref b7, a3, a7);
        Zip(ref a0, ref a1, b0, b4); Zip(ref a2, ref a3, b1, b5); Zip(ref a4, ref a5, b2, b6); Zip(ref a6, ref a7, b3, b7);
        Zip(ref v0, ref v1, a0, a4); Zip(ref v2, ref v3, a1, a5); Zip(ref v4, ref v5, a2, a6); Zip(ref v6, ref v7, a3, a7);
    }

    /// <summary>The blocks of 8x8 pixels of DWA: coefficients to Y'CbCr, that to R'G'B', and that to linear samples.</summary>
    public void dwa_blocks(EXRContext s, EXRThreadData td, PU8 ac, int ac_size, int dc_w, int dc_h)
    {
        ReadOnlySpan<byte> coefficients = ac.Bytes(ac_size), dc = td.dc_data.Bytes(dc_w * dc_h * 3 * 2);
        bool half = (uint)s.pixel_type == (uint)EXR_HALF;
        int width = td.xsize, size = half ? 2 : 4, line = width * s.nb_channels * size, skip = s.nb_channels == 4 ? 1 : 0;
        var to = td.uncompressed_data.Bytes(line * td.ysize);
        Span<float> planes = stackalloc float[3 * 64];
        for (int y = 0; y < td.ysize; y += 8)
        {
            for (int x = 0; x < width; x += 8)
            {
                for (int i = 0; i < 3; i++)
                {
                    int at = (x >> 3) + (y >> 3) * dc_w + dc_w * dc_h * i;
                    coefficients = InverseDct(coefficients, BitConverter.UInt32BitsToSingle(half2float(R16(dc, 2 * at), s.h2f_tables)), planes.Slice(64 * i, 64), s.h2f_tables);
                }
                ToLinearRgb(planes);
                int columns = Math.Min(8, width - x), rows = Math.Min(8, td.ysize - y);
                for (int i = 0; i < 3; i++)
                    for (int row = 0; row < rows; row++)
                    {
                        var from = planes.Slice(64 * i + 8 * row, columns);
                        var pixels = to.Slice((y + row) * line + ((skip + i) * width + x) * size, columns * size);
                        for (int k = 0; k < from.Length; k++)
                        {
                            uint bits = BitConverter.SingleToUInt32Bits(from[k]);
                            if (half) W16(pixels, 2 * k, (ushort)(s.f2h_tables.basetable[(int)(bits >> 23)] + ((bits & 0x7FFFFF) >> s.f2h_tables.shifttable[(int)(bits >> 23)])));
                            else BinaryPrimitives.WriteUInt32LittleEndian(pixels[(4 * k)..], bits);
                        }
                    }
            }
        }
    }

    private const float DctA = 0.353553385f;

    /// <summary>AC coefficients are 16-bit floats, but 0xFFnn skips nn of them, and 0xFF00 the rest. They end with zeros.</summary>
    /// <returns>What is left of them</returns>
    private ReadOnlySpan<byte> InverseDct(ReadOnlySpan<byte> ac, float dc, scoped Span<float> block, Half2FloatTables tables)
    {
        ReadOnlySpan<byte> zigzag = Zigzag;
        block.Clear();
        block[0] = dc;
        bool any = false;
        for (int n = 1; n < 64;)
        {
            int value = 0;
            if (ac.Length >= 2)
            {
                value = R16(ac, 0);
                ac = ac[2..];
            }
            else ac = default;
            if (value == 0xFF00) break;
            if (value >> 8 == 0xFF)
            {
                n += value & 0xFF;
                continue;
            }
            block[zigzag[n++] & 63] = BitConverter.UInt32BitsToSingle(half2float((ushort)value, tables));
            any = true;
        }
        if (!any)
        {   // what the transform makes of nothing but DC
            block.Fill(DctA * (DctA * (dc + 0f) + 0f) + 0f);
            return ac;
        }
        Vector256<float> v0 = Vector256.Create((ReadOnlySpan<float>)block), v1 = Vector256.Create((ReadOnlySpan<float>)block[8..]), v2 = Vector256.Create((ReadOnlySpan<float>)block[16..]), v3 = Vector256.Create((ReadOnlySpan<float>)block[24..]),
            v4 = Vector256.Create((ReadOnlySpan<float>)block[32..]), v5 = Vector256.Create((ReadOnlySpan<float>)block[40..]), v6 = Vector256.Create((ReadOnlySpan<float>)block[48..]), v7 = Vector256.Create((ReadOnlySpan<float>)block[56..]);
        Idct8(ref v0, ref v1, ref v2, ref v3, ref v4, ref v5, ref v6, ref v7);
        Transpose(ref v0, ref v1, ref v2, ref v3, ref v4, ref v5, ref v6, ref v7);
        Idct8(ref v0, ref v1, ref v2, ref v3, ref v4, ref v5, ref v6, ref v7);
        Transpose(ref v0, ref v1, ref v2, ref v3, ref v4, ref v5, ref v6, ref v7);
        v0.CopyTo(block); v1.CopyTo(block[8..]); v2.CopyTo(block[16..]); v3.CopyTo(block[24..]);
        v4.CopyTo(block[32..]); v5.CopyTo(block[40..]); v6.CopyTo(block[48..]); v7.CopyTo(block[56..]);
        return ac;
    }

    private static ReadOnlySpan<byte> Zigzag =>
    [
        0, 1, 8, 16, 9, 2, 3, 10, 17, 24, 32, 25, 18, 11, 4, 5, 12, 19, 26, 33, 40, 48, 41, 34, 27, 20, 13, 6, 7, 14, 21, 28,
        35, 42, 49, 56, 57, 50, 43, 36, 29, 22, 15, 23, 30, 37, 44, 51, 58, 59, 52, 45, 38, 31, 39, 46, 53, 60, 61, 54, 47, 55, 62, 63,
    ];

    /// <summary>Y, Cb and Cr to B, G and R</summary>
    private static void ToLinearRgb(Span<float> planes)
    {
        Span<float> ys = planes[..64], us = planes.Slice(64, 64), vs = planes.Slice(128, 64);
        for (int i = 0; i <= ys.Length - 8; i += 8)
        {
            Vector256<float> y = Vector256.Create((ReadOnlySpan<float>)ys.Slice(i, 8)), u = Vector256.Create((ReadOnlySpan<float>)us.Slice(i, 8)), v = Vector256.Create((ReadOnlySpan<float>)vs.Slice(i, 8));
            (y + Vector256.Create(1.8556f) * u).CopyTo(ys.Slice(i, 8));
            (y - Vector256.Create(0.1873f) * u - Vector256.Create(0.4682f) * v).CopyTo(us.Slice(i, 8));
            (y + Vector256.Create(1.5747f) * v).CopyTo(vs.Slice(i, 8));
        }
        float before = float.NaN, result = 0;
        foreach (ref float x in planes)
        {
            if (x != before) (before, result) = (x, ToLinear(x)); // flat blocks are common
            x = result;
        }
    }

    private static readonly float LogBase = MathF.Exp(2.2f);

    private static float ToLinear(float x)
    {
        float size = MathF.Abs(x), linear = size <= 1 ? MathF.Pow(size, 2.2f) : MathF.Pow(LogBase, size - 1);
        return (x > 0 ? 1f : -1f) * linear;
    }
}
