// Port of inner loops of libavcodec/{mvcdec,r210dec,rpza,cga_data,yuv4dec,adpcm}.c and v210{dec,enc}_init.h (LGPL-2.1-or-later).
// Hand-written replacements for translated loops that were more than twice as slow as C.
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Codec.Dsp;

namespace SharpFF.Codec.CPort;

internal partial class Dsp
{
    /// <summary>A glyph of eight pixels a row; every row is one 64 bit store.</summary>
    public void ff_draw_pc_font(PU8 dst, int linesize, PU8 font, int font_height, int ch, int fg, int bg)
    {
        var glyph = font.A.AsSpan(font.O + ch * font_height, font_height);
        ulong back = (byte)bg * 0x0101010101010101UL, change = (byte)(fg ^ bg) * 0x0101010101010101UL;
        for (int y = 0; y < glyph.Length; y++)
        {
            ulong m = glyph[y] * 0x0101010101010101UL & 0x0102040810204080UL; // the leftmost pixel is the top bit
            m = (m + 0x7F7F7F7F7F7F7F7FUL >> 7 & 0x0101010101010101UL) * 255;
            BinaryPrimitives.WriteUInt64LittleEndian(dst.A.AsSpan(dst.O + y * linesize, 8), back ^ m & change);
        }
    }
}

internal partial class Mvc
{
    private static readonly Vector128<ushort> s_bits = Vector128.Create((ushort)1, 2, 4, 8, 16, 32, 64, 128);

    public int decode_mvc1(AVCodecContext avctx, GetByteContext gb, PU8 dst_start, int width, int height, int linesize)
    {
        var src = new ReadOnlySpan<byte>(gb.buffer.A, gb.buffer.O, Math.Max(gb.buffer_end.O - gb.buffer.O, 0));
        for (int y = 0; y < height; y += 4)
        {
            for (int x = 0; x < width; x += 4)
            {
                if (src.Length < 6) return 0;
                int mask = BinaryPrimitives.ReadUInt16BigEndian(src);
                ushort a = BinaryPrimitives.ReadUInt16BigEndian(src[2..]), b = BinaryPrimitives.ReadUInt16BigEndian(src[4..]);
                Vector128<ushort> set0, clear0, set1, clear1;
                if ((a & 0x8000) != 0)
                {
                    if (src.Length < 18) return AVERROR_INVALIDDATA;
                    var v = Vector128.Create(src.Slice(2, 16));
                    set0 = Vector128.Shuffle(v, Vector128.Create((byte)1, 0, 1, 0, 5, 4, 5, 4, 1, 0, 1, 0, 5, 4, 5, 4)).AsUInt16();
                    clear0 = Vector128.Shuffle(v, Vector128.Create((byte)3, 2, 3, 2, 7, 6, 7, 6, 3, 2, 3, 2, 7, 6, 7, 6)).AsUInt16();
                    set1 = Vector128.Shuffle(v, Vector128.Create((byte)9, 8, 9, 8, 13, 12, 13, 12, 9, 8, 9, 8, 13, 12, 13, 12)).AsUInt16();
                    clear1 = Vector128.Shuffle(v, Vector128.Create((byte)11, 10, 11, 10, 15, 14, 15, 14, 11, 10, 11, 10, 15, 14, 15, 14)).AsUInt16();
                    src = src[18..];
                }
                else
                {
                    set0 = set1 = Vector128.Create(a);
                    clear0 = clear1 = Vector128.Create(b);
                    src = src[6..];
                }
                var m0 = Vector128.Equals(Vector128.Create((ushort)mask) & s_bits, Vector128<ushort>.Zero);
                var m1 = Vector128.Equals(Vector128.Create((ushort)(mask >> 8)) & s_bits, Vector128<ushort>.Zero);
                var top = Vector128.ConditionalSelect(m0, clear0, set0) & Vector128.Create((ushort)0x7FFF);
                var bottom = Vector128.ConditionalSelect(m1, clear1, set1) & Vector128.Create((ushort)0x7FFF);
                var dst = dst_start + (y * linesize + x * 2);
                Put(dst, top.AsUInt64().GetElement(0));
                Put(dst + linesize, top.AsUInt64().GetElement(1));
                Put(dst + 2 * linesize, bottom.AsUInt64().GetElement(0));
                Put(dst + 3 * linesize, bottom.AsUInt64().GetElement(1));
            }
        }
        return 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Put(PU8 dst, ulong v) => BinaryPrimitives.WriteUInt64LittleEndian(dst.A.AsSpan(dst.O, 8), v);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Put(PU8 dst, Vector128<uint> v) => v.AsByte().CopyTo(dst.A.AsSpan(dst.O, 16));

    public void set_4x4_block(PU8 dst, int linesize, uint pixel)
    {
        var v = Vector128.Create(pixel);
        for (int j = 0; j < 4; j++) Put(dst + j * linesize, v);
    }

    public void mvc2_block(PU8 dst, int linesize, PU32 v, int mask)
    {
        for (int j = 0; j < 4; j++, mask >>= 4)
        {
            if (j == 2) v += 4;
            var m = Vector128.Equals(Vector128.Create((uint)mask) & Vector128.Create(1u, 2, 4, 8), Vector128<uint>.Zero);
            Put(dst + j * linesize, Vector128.ConditionalSelect(m, Vector128.Create(v[0], v[0], v[2], v[2]), Vector128.Create(v[1], v[1], v[3], v[3])));
        }
    }
}

internal partial class R210
{
    /// <summary>Splits words of three 10 bit samples, the lowest one at bit shift.</summary>
    public void unpack_row(PU16 hi, PU16 mid, PU16 lo, PU32 src, int n, int shift, int swap)
    {
        Span<byte> h = hi.A.AsSpan(hi.O, n * 2), m = mid.A.AsSpan(mid.O, n * 2), l = lo.A.AsSpan(lo.O, n * 2);
        ReadOnlySpan<byte> s = src.A.AsSpan(src.O, n * 4);
        var order = swap != 0 ? Vector128.Create((byte)3, 2, 1, 0, 7, 6, 5, 4, 11, 10, 9, 8, 15, 14, 13, 12)
            : Vector128.Create((byte)0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15);
        var ten = Vector128.Create(1023u);
        while (s.Length >= 32 && h.Length >= 16 && m.Length >= 16 && l.Length >= 16)
        {
            var a = Vector128.Shuffle(Vector128.Create(s), order).AsUInt32() >> shift;
            var b = Vector128.Shuffle(Vector128.Create(s[16..]), order).AsUInt32() >> shift;
            Vector128.Narrow(a & ten, b & ten).AsByte().CopyTo(l);
            Vector128.Narrow(a >> 10 & ten, b >> 10 & ten).AsByte().CopyTo(m);
            Vector128.Narrow(a >> 20 & ten, b >> 20 & ten).AsByte().CopyTo(h);
            s = s[32..];
            h = h[16..];
            m = m[16..];
            l = l[16..];
        }
        for (int i = 0; i < h.Length; i += 2)
        {
            uint p = BinaryPrimitives.ReadUInt32LittleEndian(s[(i * 2)..]);
            p = (swap != 0 ? BinaryPrimitives.ReverseEndianness(p) : p) >> shift;
            BinaryPrimitives.WriteUInt16LittleEndian(l[i..], (ushort)(p & 1023));
            BinaryPrimitives.WriteUInt16LittleEndian(m[i..], (ushort)(p >> 10 & 1023));
            BinaryPrimitives.WriteUInt16LittleEndian(h[i..], (ushort)(p >> 20 & 1023));
        }
    }
}

internal partial class Rpza
{
    public void block1(PU16 dst, int stride, uint color)
    {
        ulong c = (ushort)color * 0x0001000100010001UL;
        var d = dst.A.AsSpan(dst.O);
        for (int y = 0; y < 4; y++) BinaryPrimitives.WriteUInt64LittleEndian(d[(y * stride * 2)..], c);
    }

    /// <summary>Sixteen colours, the first one read already. Returns the last one.</summary>
    public int block16(PU16 dst, int stride, uint first, GetByteContext gb)
    {
        ReadOnlySpan<byte> s = gb.buffer.A.AsSpan(gb.buffer.O, 30);
        var d = dst.A.AsSpan(dst.O);
        var swap = Vector128.Create((byte)1, 0, 3, 2, 5, 4, 7, 6, 9, 8, 11, 10, 13, 12, 15, 14);
        var a = Vector128.Shuffle(Vector128.Create(s), Vector128.Create((byte)255, 255, 1, 0, 3, 2, 5, 4, 7, 6, 9, 8, 11, 10, 13, 12)).AsUInt64() | Vector128.CreateScalar((ulong)(ushort)first);
        var b = Vector128.Shuffle(Vector128.Create(s[14..]), swap).AsUInt64();
        BinaryPrimitives.WriteUInt64LittleEndian(d, a.GetElement(0));
        BinaryPrimitives.WriteUInt64LittleEndian(d[(stride * 2)..], a.GetElement(1));
        BinaryPrimitives.WriteUInt64LittleEndian(d[(stride * 4)..], b.GetElement(0));
        BinaryPrimitives.WriteUInt64LittleEndian(d[(stride * 6)..], b.GetElement(1));
        gb.buffer += 30;
        return (int)(b.GetElement(1) >> 48);
    }

    /// <summary>A 4x4 block with a 2 bit index into four colours for each pixel.</summary>
    public void block4(PU16 dst, int stride, PU16 color, GetByteContext gb)
    {
        ulong c0 = color[0], c1 = color[1], c2 = color[2], c3 = color[3];
        uint all = (uint)bytestream2_get_be32(gb);
        for (int y = 0; y < 4; y++, all <<= 8)
        {
            // spread the four indices, the first one at the top, to one 16 bit lane each
            ulong i = (all >> 30 | (ulong)(all >> 28 & 3) << 16) | (ulong)(all >> 26 & 3) << 32 | (ulong)(all >> 24 & 3) << 48;
            ulong bit0 = (i & 0x0001000100010001) * 0xFFFF, bit1 = (i >> 1 & 0x0001000100010001) * 0xFFFF;
            const ulong Lanes = 0x0001000100010001;
            ulong low = c0 * Lanes ^ bit0 & (c0 ^ c1) * Lanes, high = c2 * Lanes ^ bit0 & (c2 ^ c3) * Lanes;
            BinaryPrimitives.WriteUInt64LittleEndian(dst.A.AsSpan(dst.O + y * stride * 2, 8), low ^ bit1 & (low ^ high));
        }
    }
}

internal partial class Yuv4
{
    /// <summary>Two rows of 4:2:0 from groups of U, V, two samples of the first and two of the second row; the chroma is offset by 128.</summary>
    public void unpack_rows(PU8 y1, PU8 y2, PU8 u, PU8 v, PU8 src, int n)
    {
        Span<byte> a = y1.A.AsSpan(y1.O, n * 2), b = y2.A.AsSpan(y2.O, n * 2), cu = u.A.AsSpan(u.O, n), cv = v.A.AsSpan(v.O, n);
        ReadOnlySpan<byte> s = src.A.AsSpan(src.O, n * 6);
        for (int i = 0; i < cu.Length && i < cv.Length && s.Length >= 6 && a.Length >= 2 && b.Length >= 2; i++)
        {
            cu[i] = (byte)(s[0] ^ 0x80);
            cv[i] = (byte)(s[1] ^ 0x80);
            BinaryPrimitives.WriteUInt16LittleEndian(a, BinaryPrimitives.ReadUInt16LittleEndian(s[2..]));
            BinaryPrimitives.WriteUInt16LittleEndian(b, BinaryPrimitives.ReadUInt16LittleEndian(s[4..]));
            s = s[6..];
            a = a[2..];
            b = b[2..];
        }
    }
}

internal partial class V210
{
    /// <summary>Six pixels in four words: U0 Y0 V0 | Y1 U1 Y2 | V1 Y3 U2 | Y4 V2 Y5, 10 bits each.</summary>
    public void v210_planar_unpack_c(PU32 src, PU16 y, PU16 u, PU16 v, int width)
    {
        int n = width / 6;
        ReadOnlySpan<byte> s = src.A.AsSpan(src.O, n * 16);
        Span<byte> yd = y.A.AsSpan(y.O, n * 12), ud = u.A.AsSpan(u.O, n * 6), vd = v.A.AsSpan(v.O, n * 6);
        var ten = Vector128.Create(1023u);
        var ten8 = Vector256.Create(1023u);
        var fromOuter = Vector256.Create((byte)255, 255, 4, 5, 6, 7, 255, 255, 12, 13, 14, 15, 255, 255, 255, 255, 255, 255, 4, 5, 6, 7, 255, 255, 12, 13, 14, 15, 255, 255, 255, 255);
        var fromMid = Vector256.Create((byte)0, 1, 255, 255, 255, 255, 8, 9, 255, 255, 255, 255, 255, 255, 255, 255, 0, 1, 255, 255, 255, 255, 8, 9, 255, 255, 255, 255, 255, 255, 255, 255);
        var chromaOuter = Vector256.Create((byte)0, 1, 255, 255, 10, 11, 255, 255, 2, 3, 8, 9, 255, 255, 255, 255, 0, 1, 255, 255, 10, 11, 255, 255, 2, 3, 8, 9, 255, 255, 255, 255);
        var chromaMid = Vector256.Create((byte)255, 255, 4, 5, 255, 255, 255, 255, 255, 255, 255, 255, 12, 13, 255, 255, 255, 255, 4, 5, 255, 255, 255, 255, 255, 255, 255, 255, 12, 13, 255, 255);
        while (Avx2.IsSupported && s.Length >= 32 && yd.Length >= 24 && ud.Length >= 12 && vd.Length >= 12)
        {   // the same as below for two groups
            var w = Vector256.Create(s).AsUInt32();
            var outer = (w & ten8 | (w >> 20 & ten8) << 16).AsByte();
            var mid = (w >> 10 & ten8).AsByte();
            var luma = Avx2.Shuffle(outer, fromOuter) | Avx2.Shuffle(mid, fromMid);
            var chroma = (Avx2.Shuffle(outer, chromaOuter) | Avx2.Shuffle(mid, chromaMid)).AsUInt64();
            luma.GetLower().CopyTo(yd);
            var upper = luma.GetUpper();
            BinaryPrimitives.WriteUInt64LittleEndian(yd[12..], upper.AsUInt64().GetElement(0));
            BinaryPrimitives.WriteUInt32LittleEndian(yd[20..], upper.AsUInt32().GetElement(2));
            var c = chroma.GetUpper();
            var cu = chroma.GetLower() | c << 48;
            c >>= 16;
            BinaryPrimitives.WriteUInt64LittleEndian(ud, cu.GetElement(0));
            BinaryPrimitives.WriteUInt32LittleEndian(ud[8..], (uint)c.GetElement(0));
            BinaryPrimitives.WriteUInt64LittleEndian(vd, cu.GetElement(1));
            BinaryPrimitives.WriteUInt32LittleEndian(vd[8..], (uint)c.GetElement(1));
            s = s[32..];
            yd = yd[24..];
            ud = ud[12..];
            vd = vd[12..];
        }
        while (s.Length >= 16 && yd.Length >= 12 && ud.Length >= 6 && vd.Length >= 6)
        {
            var w = Vector128.Create(s).AsUInt32();
            var outer = (w & ten | (w >> 20 & ten) << 16).AsUInt16(); // U0 V0 Y1 Y2 V1 U2 Y4 Y5
            var mid = (w >> 10 & ten).AsUInt16();                     // Y0 -  U1 -  Y3 -  V2 -
            var luma = Vector128.Shuffle(outer, Vector128.Create((ushort)255, 2, 3, 255, 6, 7, 255, 255)) | Vector128.Shuffle(mid, Vector128.Create((ushort)0, 255, 255, 4, 255, 255, 255, 255));
            var chroma = Vector128.Shuffle(outer, Vector128.Create((ushort)0, 255, 5, 255, 1, 4, 255, 255)) | Vector128.Shuffle(mid, Vector128.Create((ushort)255, 2, 255, 255, 255, 255, 6, 255));
            BinaryPrimitives.WriteUInt64LittleEndian(yd, luma.AsUInt64().GetElement(0));
            BinaryPrimitives.WriteUInt32LittleEndian(yd[8..], luma.AsUInt32().GetElement(2));
            BinaryPrimitives.WriteUInt32LittleEndian(ud, chroma.AsUInt32().GetElement(0));
            BinaryPrimitives.WriteUInt16LittleEndian(ud[4..], chroma.GetElement(2));
            BinaryPrimitives.WriteUInt32LittleEndian(vd, chroma.AsUInt32().GetElement(2));
            BinaryPrimitives.WriteUInt16LittleEndian(vd[4..], chroma.GetElement(6));
            s = s[16..];
            yd = yd[12..];
            ud = ud[6..];
            vd = vd[6..];
        }
    }
}

internal partial class V210Enc
{
    /// <summary>
    /// 12 pixels in each vector of 256 bits: y holds six samples in each half, c three of U in the first and of V in the second half of it.
    /// The multiplications shift the samples to their places in the words, as C's SIMD does.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<byte> Pack(Vector256<ushort> y, Vector256<ushort> c)
    {
        y *= Vector256.Create((ushort)4, 1, 16, 4, 1, 16, 0, 0, 4, 1, 16, 4, 1, 16, 0, 0);
        c *= Vector256.Create((ushort)1, 4, 16, 0, 16, 1, 4, 0, 1, 4, 16, 0, 16, 1, 4, 0);
        return Simd.ShuffleLanes(y.AsByte(), Vector256.Create(s_lumaOrder, s_lumaOrder)) | Simd.ShuffleLanes(c.AsByte(), Vector256.Create(s_chromaOrder, s_chromaOrder));
    }

    private static Vector128<byte> s_lumaOrder => Vector128.Create((byte)255, 0, 1, 255, 2, 3, 4, 5, 255, 6, 7, 255, 8, 9, 10, 11);
    private static Vector128<byte> s_chromaOrder => Vector128.Create((byte)0, 1, 8, 9, 255, 2, 3, 255, 10, 11, 4, 5, 255, 12, 13, 255);

    /// <summary>The words of 6 pixels.</summary>
    private static void Pack(Span<byte> dst, ReadOnlySpan<ushort> y, ReadOnlySpan<ushort> u, ReadOnlySpan<ushort> v)
    {
        var d = dst[..16];
        BinaryPrimitives.WriteUInt32LittleEndian(d, u[0] | (uint)y[0] << 10 | (uint)v[0] << 20);
        BinaryPrimitives.WriteUInt32LittleEndian(d[4..], y[1] | (uint)u[1] << 10 | (uint)y[2] << 20);
        BinaryPrimitives.WriteUInt32LittleEndian(d[8..], v[1] | (uint)y[3] << 10 | (uint)u[2] << 20);
        BinaryPrimitives.WriteUInt32LittleEndian(d[12..], y[4] | (uint)v[2] << 10 | (uint)y[5] << 20);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Halves(ReadOnlySpan<byte> u, ReadOnlySpan<byte> v, int i) =>
        Vector128.Create(BinaryPrimitives.ReadUInt64LittleEndian(u.Slice(i, 8)), BinaryPrimitives.ReadUInt64LittleEndian(v.Slice(i, 8))).AsByte();

    public void v210_planar_pack_10_c(PU16 y, PU16 u, PU16 v, PU8 dst, long width)
    {
        int n = (int)width / 6;
        ReadOnlySpan<byte> ys = y.A.AsSpan(y.O, n * 12), us = u.A.AsSpan(u.O, n * 6), vs = v.A.AsSpan(v.O, n * 6);
        var d = dst.A.AsSpan(dst.O, n * 16);
        const ushort min = 4, max = 1019;
        // The loads go a few bytes past the 12 pixels
        while (ys.Length >= 28 && us.Length >= 14 && vs.Length >= 14 && d.Length >= 32)
        {
            var luma = Vector256.Create(Vector128.Create(ys[..16]), Vector128.Create(ys.Slice(12, 16))).AsUInt16();
            var chroma = Vector256.Create(Halves(us, vs, 0), Halves(us, vs, 6)).AsUInt16();
            Pack(Vector256.Min(Vector256.Max(luma, Vector256.Create(min)), Vector256.Create(max)), Vector256.Min(Vector256.Max(chroma, Vector256.Create(min)), Vector256.Create(max))).CopyTo(d);
            ys = ys[24..];
            us = us[12..];
            vs = vs[12..];
            d = d[32..];
        }
        Span<ushort> luma6 = stackalloc ushort[6], u3 = stackalloc ushort[3], v3 = stackalloc ushort[3];
        for (; d.Length >= 16; ys = ys[12..], us = us[6..], vs = vs[6..], d = d[16..])
        {
            for (int i = 0; i < 6; i++) luma6[i] = Math.Clamp(BinaryPrimitives.ReadUInt16LittleEndian(ys[(2 * i)..]), min, max);
            for (int i = 0; i < 3; i++)
                (u3[i], v3[i]) = (Math.Clamp(BinaryPrimitives.ReadUInt16LittleEndian(us[(2 * i)..]), min, max), Math.Clamp(BinaryPrimitives.ReadUInt16LittleEndian(vs[(2 * i)..]), min, max));
            Pack(d, luma6, u3, v3);
        }
    }

    public void v210_planar_pack_8_c(PU8 y, PU8 u, PU8 v, PU8 dst, long width)
    {
        int n = (int)width / 12 * 2;
        ReadOnlySpan<byte> ys = y.A.AsSpan(y.O, n * 6), us = u.A.AsSpan(u.O, n * 3), vs = v.A.AsSpan(v.O, n * 3);
        var d = dst.A.AsSpan(dst.O, n * 16);
        const byte min = 1, max = 254;
        // Six bytes each to the start of the halves; three each of U and V. All of them two bits higher
        Vector256<byte> lumaOrder = Vector256.Create((byte)0, 255, 1, 255, 2, 255, 3, 255, 4, 255, 5, 255, 255, 255, 255, 255, 6, 255, 7, 255, 8, 255, 9, 255, 10, 255, 11, 255, 255, 255, 255, 255),
            chromaOrder = Vector256.Create((byte)0, 255, 1, 255, 2, 255, 255, 255, 8, 255, 9, 255, 10, 255, 255, 255, 3, 255, 4, 255, 5, 255, 255, 255, 11, 255, 12, 255, 13, 255, 255, 255);
        while (ys.Length >= 16 && us.Length >= 8 && vs.Length >= 8 && d.Length >= 32)
        {
            var luma = Vector128.Min(Vector128.Max(Vector128.Create(ys[..16]), Vector128.Create(min)), Vector128.Create(max));
            var chroma = Vector128.Min(Vector128.Max(Halves(us, vs, 0), Vector128.Create(min)), Vector128.Create(max));
            Pack(Simd.ShuffleLanes(Vector256.Create(luma, luma), lumaOrder).AsUInt16() << 2, Simd.ShuffleLanes(Vector256.Create(chroma, chroma), chromaOrder).AsUInt16() << 2).CopyTo(d);
            ys = ys[12..];
            us = us[6..];
            vs = vs[6..];
            d = d[32..];
        }
        Span<ushort> luma6 = stackalloc ushort[6], u3 = stackalloc ushort[3], v3 = stackalloc ushort[3];
        for (; d.Length >= 16; ys = ys[6..], us = us[3..], vs = vs[3..], d = d[16..])
        {
            for (int i = 0; i < 6; i++) luma6[i] = (ushort)(Math.Clamp(ys[i], min, max) << 2);
            for (int i = 0; i < 3; i++) (u3[i], v3[i]) = ((ushort)(Math.Clamp(us[i], min, max) << 2), (ushort)(Math.Clamp(vs[i], min, max) << 2));
            Pack(d, luma6, u3, v3);
        }
    }
}

internal partial class Adpcm
{
    // For each of 89 step indices and 16 nibbles: the change of the predictor, and the next step index times 16
    private static readonly int[] s_qtDiff = new int[89 * 16];
    private static readonly short[] s_qtNext = new short[89 * 16];

    static Adpcm()
    {
        for (int i = 0; i < s_qtDiff.Length; i++)
        {
            int step = ff_adpcm_step_table[i >> 4], diff = step >> 3;
            if ((i & 4) != 0) diff += step;
            if ((i & 2) != 0) diff += step >> 1;
            if ((i & 1) != 0) diff += step >> 2;
            s_qtDiff[i] = (i & 8) != 0 ? -diff : diff;
            s_qtNext[i] = (short)Math.Clamp((i >> 4) + ff_adpcm_index_table[i & 15], 0, 88);
        }
    }

    public short ff_adpcm_ima_qt_expand_nibble(ADPCMChannelStatus c, int nibble)
    {
        int i = c.step_index * 16 + nibble;
        int v = Math.Clamp(c.predictor + s_qtDiff[i], short.MinValue, short.MaxValue);
        c.predictor = v;
        c.step_index = s_qtNext[i];
        return (short)v;
    }

    /// <summary>n samples of 4 bits with a second order predictor (THP, AFC).</summary>
    public void expand_block(ADPCMChannelStatus c, PS16 dst, int n, int factor1, int factor2, int scale, GetByteContext gb)
    {
        int bytes = n + 1 >> 1;
        ReadOnlySpan<byte> s = gb.buffer.A.AsSpan(gb.buffer.O, bytes);
        gb.buffer += bytes;
        var d = dst.A.AsSpan(dst.O, n * 2);
        int prev1 = c.sample1, prev2 = c.sample2;
        for (int i = 0; i < s.Length; i++)
        {
            int b = (sbyte)s[i];
            prev2 = (int)Math.Clamp((prev1 * (long)factor1 + prev2 * (long)factor2 >> 11) + (b >> 4) * scale, short.MinValue, short.MaxValue);
            BinaryPrimitives.WriteInt16LittleEndian(d, (short)prev2);
            if (d.Length < 4)
            {
                (prev1, prev2) = (prev2, prev1);
                break;
            }
            prev1 = (int)Math.Clamp((prev2 * (long)factor1 + prev1 * (long)factor2 >> 11) + (b << 28 >> 28) * scale, short.MinValue, short.MaxValue);
            BinaryPrimitives.WriteInt16LittleEndian(d[2..], (short)prev1);
            d = d[4..];
        }
        (c.sample1, c.sample2) = (prev1, prev2);
    }
}
