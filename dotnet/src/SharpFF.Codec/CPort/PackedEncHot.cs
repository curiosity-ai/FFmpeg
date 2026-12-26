// Port of the row loops of libavcodec/r210enc.c, yuv4enc.c, y41penc.c, bitpacked_enc.c, cljrenc.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace SharpFF.Codec.CPort;

/// <summary>Rows of samples behind C pointers.</summary>
internal static class Rows
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<byte> Load32(ReadOnlySpan<byte> s, int i) => Vector256.Create(s.Slice(i, 32));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> Load16(ReadOnlySpan<byte> s, int i) => Vector128.Create(s.Slice(i, 16));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> Load8(ReadOnlySpan<byte> s, int i) => Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(s.Slice(i, 8))).AsByte();
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> Interleave(Vector128<byte> a, Vector128<byte> b) => (Vector128.WidenLower(a) | Vector128.WidenLower(b) << 8).AsByte();
}

internal partial class R210Enc
{
    /// <summary>Words of three 10 bit samples, the lowest one at bit shift, big endian if swap.</summary>
    private static void c2cs_pack_row(PU16 r, PU16 g, PU16 b, PU8 dst, int n, int shift, int swap)
    {
        ReadOnlySpan<byte> rs = r.A.AsSpan(r.O, 2 * n), gs = g.A.AsSpan(g.O, 2 * n), bs = b.A.AsSpan(b.O, 2 * n);
        var d = dst.Bytes(4 * n);
        var order = swap != 0 ? Vector128.Create((byte)3, 2, 1, 0, 7, 6, 5, 4, 11, 10, 9, 8, 15, 14, 13, 12)
            : Vector128.Create((byte)0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15);
        int i = 0;
        for (; i <= n - 8; i += 8)
        {
            Vector128<ushort> vr = Rows.Load16(rs, 2 * i).AsUInt16(), vg = Rows.Load16(gs, 2 * i).AsUInt16(), vb = Rows.Load16(bs, 2 * i).AsUInt16();
            var low = Vector128.WidenLower(vr) << 20 | Vector128.WidenLower(vg) << 10 | Vector128.WidenLower(vb);
            var high = Vector128.WidenUpper(vr) << 20 | Vector128.WidenUpper(vg) << 10 | Vector128.WidenUpper(vb);
            Vector128.Shuffle((low << shift).AsByte(), order).CopyTo(d.Slice(4 * i, 16));
            Vector128.Shuffle((high << shift).AsByte(), order).CopyTo(d.Slice(4 * i + 16, 16));
        }
        for (; i < n; i++)
        {
            uint p = ((uint)BinaryPrimitives.ReadUInt16LittleEndian(rs[(2 * i)..]) << 20 | (uint)BinaryPrimitives.ReadUInt16LittleEndian(gs[(2 * i)..]) << 10
                | BinaryPrimitives.ReadUInt16LittleEndian(bs[(2 * i)..])) << shift;
            BinaryPrimitives.WriteUInt32LittleEndian(d[(4 * i)..], swap != 0 ? BinaryPrimitives.ReverseEndianness(p) : p);
        }
    }
}

internal partial class Yuv4Enc
{
    /// <summary>Two rows of 4:2:0 as groups of U, V, two samples of the first and two of the second row; the chroma is offset by 128.</summary>
    private static void c2cs_pack_rows(PU8 y1, PU8 y2, PU8 u, PU8 v, PU8 dst, int n)
    {
        ReadOnlySpan<byte> a = y1.Bytes(2 * n), b = y2.Bytes(2 * n), cu = u.Bytes(n), cv = v.Bytes(n);
        var d = dst.Bytes(6 * n);
        int i = 0;
        var offset = Vector128.Create((byte)0x80);
        // From 16 bytes each of UV pairs, first and second rows, bytes to 48; 255 takes none
        Vector128<byte> c0 = Vector128.Create((byte)0, 1, 255, 255, 255, 255, 2, 3, 255, 255, 255, 255, 4, 5, 255, 255), a0 = Vector128.Create((byte)255, 255, 0, 1, 255, 255, 255, 255, 2, 3, 255, 255, 255, 255, 4, 5),
            b0 = Vector128.Create((byte)255, 255, 255, 255, 0, 1, 255, 255, 255, 255, 2, 3, 255, 255, 255, 255);
        Vector128<byte> c1 = Vector128.Create((byte)255, 255, 6, 7, 255, 255, 255, 255, 8, 9, 255, 255, 255, 255, 10, 11), a1 = Vector128.Create((byte)255, 255, 255, 255, 6, 7, 255, 255, 255, 255, 8, 9, 255, 255, 255, 255),
            b1 = Vector128.Create((byte)4, 5, 255, 255, 255, 255, 6, 7, 255, 255, 255, 255, 8, 9, 255, 255);
        Vector128<byte> c2 = Vector128.Create((byte)255, 255, 255, 255, 12, 13, 255, 255, 255, 255, 14, 15, 255, 255, 255, 255), a2 = Vector128.Create((byte)10, 11, 255, 255, 255, 255, 12, 13, 255, 255, 255, 255, 14, 15, 255, 255),
            b2 = Vector128.Create((byte)255, 255, 10, 11, 255, 255, 255, 255, 12, 13, 255, 255, 255, 255, 14, 15);
        for (; i <= n - 8; i += 8)
        {
            Vector128<byte> c = Rows.Interleave(Rows.Load8(cu, i), Rows.Load8(cv, i)) ^ offset, p = Rows.Load16(a, 2 * i), q = Rows.Load16(b, 2 * i);
            var o = d.Slice(6 * i, 48);
            (Vector128.Shuffle(c, c0) | Vector128.Shuffle(p, a0) | Vector128.Shuffle(q, b0)).CopyTo(o);
            (Vector128.Shuffle(c, c1) | Vector128.Shuffle(p, a1) | Vector128.Shuffle(q, b1)).CopyTo(o[16..]);
            (Vector128.Shuffle(c, c2) | Vector128.Shuffle(p, a2) | Vector128.Shuffle(q, b2)).CopyTo(o[32..]);
        }
        for (; i < n; i++)
        {
            var o = d.Slice(6 * i, 6);
            (o[0], o[1]) = ((byte)(cu[i] ^ 0x80), (byte)(cv[i] ^ 0x80));
            (o[2], o[3], o[4], o[5]) = (a[2 * i], a[2 * i + 1], b[2 * i], b[2 * i + 1]);
        }
    }
}

internal partial class Y41pEnc
{
    /// <summary>Groups of 8 pixels: U Y V Y U Y V Y Y Y Y Y.</summary>
    private static void c2cs_pack_row(PU8 y, PU8 u, PU8 v, PU8 dst, int groups)
    {
        ReadOnlySpan<byte> ys = y.Bytes(8 * groups), us = u.Bytes(2 * groups), vs = v.Bytes(2 * groups);
        var d = dst.Bytes(12 * groups);
        for (; ys.Length >= 8 && us.Length >= 2 && vs.Length >= 2 && d.Length >= 12; ys = ys[8..], us = us[2..], vs = vs[2..], d = d[12..])
        {
            ulong luma = BinaryPrimitives.ReadUInt64LittleEndian(ys);
            ulong four = (uint)luma, chroma = us[0] | (ulong)vs[0] << 16 | (ulong)us[1] << 32 | (ulong)vs[1] << 48;
            // The first four samples to every second byte
            four = (four | four << 16) & 0x0000ffff0000ffff;
            four = (four | four << 8) & 0x00ff00ff00ff00ff;
            BinaryPrimitives.WriteUInt64LittleEndian(d, chroma | four << 8);
            BinaryPrimitives.WriteUInt32LittleEndian(d[8..], (uint)(luma >> 32));
        }
    }
}

internal partial class BitPackedEnc
{
    /// <summary>Two pixels in 5 bytes: U Y V Y with 10 bits each, big endian.</summary>
    private static void c2cs_pack_row(PU16 y, PU16 u, PU16 v, PU8 dst, int pairs)
    {
        ReadOnlySpan<byte> ys = y.A.AsSpan(y.O, 4 * pairs), us = u.A.AsSpan(u.O, 2 * pairs), vs = v.A.AsSpan(v.O, 2 * pairs);
        var d = dst.Bytes(5 * pairs);
        var max = Vector128.Create((ushort)1023);
        // 8 pixels at once; it writes 4 bytes more than it needs
        while (d.Length >= 24 && ys.Length >= 16 && us.Length >= 8 && vs.Length >= 8)
        {
            var luma = Vector128.Min(Rows.Load16(ys, 0).AsUInt16(), max);
            var chroma = Vector128.Min(Vector128.Create(BinaryPrimitives.ReadUInt64LittleEndian(us), BinaryPrimitives.ReadUInt64LittleEndian(vs)).AsUInt16(), max);
            // Of each pair 40 bits: U << 30 | Y0 << 20 | V << 10 | Y1
            Vector128<uint> cu = Vector128.WidenLower(chroma), cv = Vector128.WidenUpper(chroma), l = luma.AsUInt32();
            var top = cu << 10 | l & Vector128.Create(0xffffu); // 20 bits
            var bottom = cv << 10 | l >>> 16;
            Vector128<ulong> low = Vector128.WidenLower(top) << 20 | Vector128.WidenLower(bottom), high = Vector128.WidenUpper(top) << 20 | Vector128.WidenUpper(bottom);
            var order = Vector128.Create((byte)4, 3, 2, 1, 0, 12, 11, 10, 9, 8, 255, 255, 255, 255, 255, 255);
            Vector128.Shuffle(low.AsByte(), order).CopyTo(d);
            var rest = Vector128.Shuffle(high.AsByte(), order).AsUInt64();
            BinaryPrimitives.WriteUInt64LittleEndian(d[10..], rest[0]);
            BinaryPrimitives.WriteUInt16LittleEndian(d[18..], (ushort)rest[1]);
            ys = ys[16..];
            us = us[8..];
            vs = vs[8..];
            d = d[20..];
        }
        for (; d.Length >= 5 && ys.Length >= 4 && us.Length >= 2 && vs.Length >= 2; ys = ys[4..], us = us[2..], vs = vs[2..], d = d[5..])
        {
            ulong bits = Clip(us) << 30 | Clip(ys) << 20 | Clip(vs) << 10 | Clip(ys[2..]);
            d[0] = (byte)(bits >> 32);
            BinaryPrimitives.WriteUInt32BigEndian(d[1..], (uint)bits);
        }
    }

    private static ulong Clip(ReadOnlySpan<byte> p) => Math.Min(BinaryPrimitives.ReadUInt16LittleEndian(p), (ushort)1023);
}

internal partial class CljrEnc
{
    /// <summary>
    /// 4 pixels in 32 bits: four times 5 bits of luma, the last sample first, and 6 bits each of U and V. The dither for each of them is
    /// in the upper bits of a number that is the same for all (type 0), pseudo-random (1) or from a 2x2 matrix (2).
    /// </summary>
    private static uint c2cs_pack_row(PU8 y, PU8 u, PU8 v, PU8 dst, int groups, int type, int row, uint dither)
    {
        if (groups <= 0) return dither;
        ReadOnlySpan<byte> ys = y.Bytes(4 * groups), us = u.Bytes(groups), vs = v.Bytes(groups);
        var d = dst.Bytes(4 * groups);
        // The dither of the next group is dither * factor + sum; the matrix takes turns
        var (factor, sum, first) = type switch { 0 => (1u, 0u, 0x492A0000u), 1 => (1664525u, 1013904223u, dither * 1664525 + 1013904223), _ => (uint.MaxValue, 0u, 0u) };
        if (type == 2) (first, sum) = (row & 1) == 0 ? (0x10400000u, 0x10400000u + 0x104F0000u) : (0xCB2A0000u, unchecked(0xCB2A0000u + 0xCB250000u));
        uint next = first;
        for (int i = 0; i < us.Length && i < vs.Length; i++)
        {
            dither = next;
            next = dither * factor + sum;
            uint p = BinaryPrimitives.ReadUInt32LittleEndian(ys.Slice(4 * i, 4));
            // The products have 17 bits: two in one number. Samples 3 and 1, then 2 and 0
            ulong odd = (ulong)((p >> 24) + (dither >> 29)) << 32 | (p >> 8 & 255) + (dither >> 23 & 7);
            ulong even = (ulong)((p >> 16 & 255) + (dither >> 26 & 7)) << 32 | (p & 255) + (dither >> 20 & 7);
            ulong luma = (odd * 249 >> 11 & 0x0000001f0000001f) << 5 | even * 249 >> 11 & 0x0000001f0000001f;
            uint chroma = (253 * (us[i] + (dither >> 18 & 3)) >> 10) << 6 | 253 * (vs[i] + (dither >> 16 & 3)) >> 10;
            BinaryPrimitives.WriteUInt32BigEndian(d.Slice(4 * i, 4), (uint)(luma >> 32) << 22 | (uint)luma << 12 | chroma);
        }
        return dither;
    }
}
