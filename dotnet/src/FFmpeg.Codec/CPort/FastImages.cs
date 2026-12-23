// Parts of libavcodec/xpmdec.c and qpeldsp.c (DIRAC_MC) with the C# library or vectors (LGPL-2.1-or-later).
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace FFmpeg.Codec.CPort;

public partial class Xpm
{
    public static ColorEntry find_color(PS8 name, SPtr<ColorEntry> table, int n)
    {
        string s = Str(name);
        for (int lo = 0, hi = n; lo < hi;)
        {
            int m = (lo + hi) / 2, c = string.Compare(s, Str(table[m].name), StringComparison.OrdinalIgnoreCase);
            if (c == 0) return table[m];
            if (c < 0) hi = m; else lo = m + 1;
        }
        return null!;
    }
}

public partial class MagicYuvEnc { public static void sort_probs(SPtr<PTable> p, int n) => AvQsort(p, n, static (a, b) => (int)(((PTable)a).prob - ((PTable)b).prob)); }

public partial class Xbm
{
    /// <summary>The loop over the bytes of a row in xbm_decode_frame. Null for invalid data.</summary>
    public PU8 decode_row(PU8 ptr, PU8 end, PU8 dst, int linesize)
    {
        ReadOnlySpan<byte> s = ptr.A.AsSpan(ptr.O), lut = get_nibble_lut, rev = ff_reverse.A.AsSpan(ff_reverse.O, 256);
        Span<byte> d = dst.A.AsSpan(dst.O, linesize);
        int n = end.O - ptr.O, p = 0;
        for (int j = 0; j < d.Length; j++)
        {
            while (p < n && s[p] != 'x' && s[p] != '$') p++;
            p++;
            int val, nib;
            if (p >= n || (val = lut[s[p]]) > 15) return default;
            p++;
            if ((nib = lut[s[p]]) <= 15) { val = (val << 4) + nib; p++; }
            d[j] = rev[val];
            if ((val = lut[s[p]]) <= 15 && j + 1 < d.Length)
            {
                p++;
                if ((nib = lut[s[p]]) <= 15) { val = (val << 4) + nib; p++; }
                d[++j] = rev[val];
            }
        }
        return ptr + p;
    }
}

public partial class Dpx
{
    /// <summary>The 10 and 12-bit cases of unpack_frame; 0 for the other depths.</summary>
    public int unpack_fast(AVCodecContext avctx, DPXDecContext dpx, AVFrame p, PU8 buf, int elements, int endian)
    {
        int bits = avctx.bits_per_raw_sample, width = avctx.width, height = avctx.height;
        if (bits is not (10 or 12)) return 0;
        ReadOnlySpan<byte> src = buf.A.AsSpan(buf.O);
        // Planes in the order of the stream: R G B A are planes 2 0 1 3.
        Span<int> order = elements >= 3 ? [2, 0, 1, 3] : [0, 1, 2, 3];
        int pos = 0, k = 0;
        uint word = 0;
        for (int y = 0; y < height; y++)
        {
            Span<byte> d0 = Row(p, order[0], y, width), d1 = elements > 1 ? Row(p, order[1], y, width) : default,
                d2 = elements > 2 ? Row(p, order[2], y, width) : default, d3 = elements > 3 ? Row(p, order[3], y, width) : default;
            if (bits == 12 && dpx.packing != 0)
            {
                int shift = dpx.packing == 1 ? 4 : 0;
                for (int x = 0; x < width * 2; x += 2)
                {
                    Set(d0, x, Read16(src, ref pos, endian) >> shift & 0xFFF);
                    if (elements > 1) Set(d1, x, Read16(src, ref pos, endian) >> shift & 0xFFF);
                    if (elements > 2) Set(d2, x, Read16(src, ref pos, endian) >> shift & 0xFFF);
                    if (elements > 3) Set(d3, x, Read16(src, ref pos, endian) >> shift & 0xFFF);
                }
                pos += dpx.need_align;
            }
            else if (bits == 12)
            {
                // A little-endian bit stream in 32-bit words, that starts again on every row.
                ulong acc = 0; int have = 0;
                for (int x = 0; x < width * 2; x += 2)
                {
                    Set(d0, x, Next12(src, ref pos, ref acc, ref have, endian));
                    if (elements > 1) Set(d1, x, Next12(src, ref pos, ref acc, ref have, endian));
                    if (elements > 2) Set(d2, x, Next12(src, ref pos, ref acc, ref have, endian));
                    if (elements > 3) Set(d3, x, Next12(src, ref pos, ref acc, ref have, endian));
                }
                pos += dpx.need_align;
            }
            else
            {
                if (elements == 3)
                {
                    // With the samples at the bottom of the word, the rotation in C leaves the two unused top bits in the third sample.
                    int s = dpx.packing == 1 ? 2 : 0, x = 0;
                    var mask = Vector256.Create(0x3FFu); var swap = Vector256.Create((byte)3, 2, 1, 0, 7, 6, 5, 4, 11, 10, 9, 8, 15, 14, 13, 12, 3, 2, 1, 0, 7, 6, 5, 4, 11, 10, 9, 8, 15, 14, 13, 12);
                    for (; x <= width - 16; x += 16, pos += 64)
                    {
                        var a = Vector256.Create(src.Slice(pos, 32)); var b = Vector256.Create(src.Slice(pos + 32, 32));
                        if (endian != 0) { a = Swap(a, swap); b = Swap(b, swap); }
                        Vector256<uint> u = a.AsUInt32() >>> s, v = b.AsUInt32() >>> s;
                        Vector256.Narrow(u >>> 20 & mask, v >>> 20 & mask).AsByte().CopyTo(d0[(x * 2)..]);
                        Vector256.Narrow(u >>> 10 & mask, v >>> 10 & mask).AsByte().CopyTo(d1[(x * 2)..]);
                        Vector256.Narrow((u | u >>> 30) & mask, (v | v >>> 30) & mask).AsByte().CopyTo(d2[(x * 2)..]);
                    }
                    for (; x < width; x++)
                    {
                        uint u = Read32(src, ref pos, endian) >> s;
                        Set(d0, x * 2, u >> 20 & 0x3FF); Set(d1, x * 2, u >> 10 & 0x3FF); Set(d2, x * 2, (u | u >> 30) & 0x3FF);
                    }
                    continue;
                }
                // Three samples per word: from the top, but gray from the bottom.
                int low = dpx.packing == 1 ? 2 : 0;
                bool gray = elements == 1;
                for (int x = 0; x < width * 2; x += 2)
                    for (int i = 0; i < elements; i++)
                    {
                        if (k == 0) { word = Read32(src, ref pos, endian) >> low; if (!gray) word |= word >> 30; k = 3; }
                        k--;
                        uint v = word >> 10 * (gray ? 2 - k : k) & 0x3FF;
                        Set(i == 0 ? d0 : i == 1 ? d1 : i == 2 ? d2 : d3, x, v);
                    }
                if (dpx.unpadded_10bit == 0) k = 0;
            }
        }
        return 1;

        static Span<byte> Row(AVFrame p, int i, int y, int width) => p.data[i].A.AsSpan(p.data[i].O + y * p.linesize[i], width * 2);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<byte> Swap(Vector256<byte> v, Vector256<byte> order)
        => System.Runtime.Intrinsics.X86.Avx2.IsSupported ? System.Runtime.Intrinsics.X86.Avx2.Shuffle(v, order)
            : Vector256.Create(Vector128.Shuffle(v.GetLower(), order.GetLower()), Vector128.Shuffle(v.GetUpper(), order.GetLower()));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Set(Span<byte> d, int o, uint v) => System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(d[o..], (ushort)v);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Read16(ReadOnlySpan<byte> s, ref int pos, int endian)
    {
        uint v = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(s[pos..]);
        pos += 2;
        return endian != 0 ? System.Buffers.Binary.BinaryPrimitives.ReverseEndianness((ushort)v) : v;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Read32(ReadOnlySpan<byte> s, ref int pos, int endian)
    {
        uint v = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(s[pos..]);
        pos += 4;
        return endian != 0 ? System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(v) : v;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Next12(ReadOnlySpan<byte> s, ref int pos, ref ulong acc, ref int have, int endian)
    {
        if (have < 12) { acc |= (ulong)Read32(s, ref pos, endian) << have; have += 32; }
        uint v = (uint)acc & 0xFFF;
        acc >>= 12; have -= 12;
        return v;
    }
}

public partial class AsvEnc
{
    /// <summary>The FDCT that C uses on x86; its results differ from the C versions.</summary>
    public static void fdct_sse2(PS16 block)
    {
        Span<short> b = stackalloc short[64];
        for (int i = 0; i < 64; i++) b[i] = block[i];
        FFmpeg.Codec.Dsp.FdctSse2.Transform(b);
        for (int i = 0; i < 64; i++) block[i] = b[i];
    }
}

public partial class Dirac
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Load8(ReadOnlySpan<byte> s) => System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(s);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Bytes8(Span<byte> d, ulong v) => System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(d, v);
    /// <summary>rnd_avg64</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Average(ulong a, ulong b) => (a | b) - (((a ^ b) & 0xFEFEFEFEFEFEFEFE) >> 1);

    private static Planes One(SPtr<PU8> s, int n) => new() { A = s[0], B = n > 1 ? s[1] : default, C = n > 2 ? s[2] : default, D = n > 2 ? s[3] : default };

    public void ff_put_dirac_pixels8_c(PU8 d, SPtr<PU8> s, long st, int h) => Pixels(0, 8, d, One(s, 1), (int)st, h, false);
    public void ff_put_dirac_pixels16_c(PU8 d, SPtr<PU8> s, long st, int h) => Pixels(0, 16, d, One(s, 1), (int)st, h, false);
    public void ff_put_dirac_pixels32_c(PU8 d, SPtr<PU8> s, long st, int h) => Pixels(0, 32, d, One(s, 1), (int)st, h, false);
    public void ff_avg_dirac_pixels8_c(PU8 d, SPtr<PU8> s, long st, int h) => Pixels(0, 8, d, One(s, 1), (int)st, h, true);
    public void ff_avg_dirac_pixels16_c(PU8 d, SPtr<PU8> s, long st, int h) => Pixels(0, 16, d, One(s, 1), (int)st, h, true);
    public void ff_avg_dirac_pixels32_c(PU8 d, SPtr<PU8> s, long st, int h) => Pixels(0, 32, d, One(s, 1), (int)st, h, true);
    public void ff_put_dirac_pixels8_l2_c(PU8 d, SPtr<PU8> s, long st, int h) => Pixels(1, 8, d, One(s, 2), (int)st, h, false);
    public void ff_put_dirac_pixels16_l2_c(PU8 d, SPtr<PU8> s, long st, int h) => Pixels(1, 16, d, One(s, 2), (int)st, h, false);
    public void ff_put_dirac_pixels32_l2_c(PU8 d, SPtr<PU8> s, long st, int h) => Pixels(1, 32, d, One(s, 2), (int)st, h, false);
    public void ff_avg_dirac_pixels8_l2_c(PU8 d, SPtr<PU8> s, long st, int h) => Pixels(1, 8, d, One(s, 2), (int)st, h, true);
    public void ff_avg_dirac_pixels16_l2_c(PU8 d, SPtr<PU8> s, long st, int h) => Pixels(1, 16, d, One(s, 2), (int)st, h, true);
    public void ff_avg_dirac_pixels32_l2_c(PU8 d, SPtr<PU8> s, long st, int h) => Pixels(1, 32, d, One(s, 2), (int)st, h, true);
    public void ff_put_dirac_pixels8_l4_c(PU8 d, SPtr<PU8> s, long st, int h) => Pixels(2, 8, d, One(s, 4), (int)st, h, false);
    public void ff_put_dirac_pixels16_l4_c(PU8 d, SPtr<PU8> s, long st, int h) => Pixels(2, 16, d, One(s, 4), (int)st, h, false);
    public void ff_put_dirac_pixels32_l4_c(PU8 d, SPtr<PU8> s, long st, int h) => Pixels(2, 32, d, One(s, 4), (int)st, h, false);
    public void ff_avg_dirac_pixels8_l4_c(PU8 d, SPtr<PU8> s, long st, int h) => Pixels(2, 8, d, One(s, 4), (int)st, h, true);
    public void ff_avg_dirac_pixels16_l4_c(PU8 d, SPtr<PU8> s, long st, int h) => Pixels(2, 16, d, One(s, 4), (int)st, h, true);
    public void ff_avg_dirac_pixels32_l4_c(PU8 d, SPtr<PU8> s, long st, int h) => Pixels(2, 32, d, One(s, 4), (int)st, h, true);
}
