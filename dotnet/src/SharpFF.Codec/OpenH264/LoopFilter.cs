// Port of openh264 codec/encoder/core/src/deblocking.cpp (BSD-2-Clause; Copyright (c) 2013, Cisco Systems). See licences/openh264.txt.
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Codec.H264;

namespace SharpFF.Codec.OpenH264;

/// <summary>Deblocks a whole picture, across slices, without offsets.</summary>
internal static class LoopFilter
{
    /// <summary>The tables start 52 entries before QP 0.</summary>
    private const int TableOffset = 52;

    public static void Run(Picture picture, Mb[] mbs, int mbWidth)
    {
        for (int i = 0; i < mbs.Length; i++)
        {
            var mb = mbs[i];
            int y = picture.Y + (mb.Y * picture.Stride + mb.X) * 16;
            int uv = (mb.Y * picture.StrideUv + mb.X) * 8;
            var left = mb.X > 0 ? mbs[i - 1] : null;
            var top = mb.Y > 0 ? mbs[i - mbWidth] : null;
            if (mb.IsIntra) FilterIntra(picture, mb, left, top, y, uv);
            else FilterInter(picture, mb, left, top, y, uv);
        }
    }

    private static void FilterIntra(Picture picture, Mb mb, Mb? left, Mb? top, int y, int uv)
    {
        const uint three = 0x03030303;
        int stride = picture.Stride, strideUv = picture.StrideUv;
        if (left != null) Edge(picture, false, y, uv, 0x04040404, Average(mb.LumaQp, left.LumaQp), Average(mb.ChromaQp, left.ChromaQp), true);
        for (int i = 1; i < 4; i++) Edge(picture, false, y + i * 4, uv + i * 2, three, mb.LumaQp, mb.ChromaQp, i == 2);
        if (top != null) Edge(picture, true, y, uv, 0x04040404, Average(mb.LumaQp, top.LumaQp), Average(mb.ChromaQp, top.ChromaQp), true);
        for (int i = 1; i < 4; i++) Edge(picture, true, y + i * 4 * stride, uv + i * 2 * strideUv, three, mb.LumaQp, mb.ChromaQp, i == 2);
    }

    private static int Average(int a, int b) => (a + b + 1) >> 1;

    private static void FilterInter(Picture picture, Mb mb, Mb? left, Mb? top, int y, int uv)
    {
        var (columns, rows) = Strengths(mb, left ?? mb, top ?? mb);
        if (left == null) columns = columns.WithElement(0, 0u);
        else if (left.IsIntra) columns = columns.WithElement(0, 0x04040404u);
        if (top == null) rows = rows.WithElement(0, 0u);
        else if (top.IsIntra) rows = rows.WithElement(0, 0x04040404u);

        if (columns != Vector128<uint>.Zero)
        {
            uint bs = columns.ToScalar();
            if (bs != 0) Edge(picture, false, y, uv, bs, Average(mb.LumaQp, left!.LumaQp), Average(mb.ChromaQp, left.ChromaQp), true);
            for (int i = 1; i < 4; i++)
            {
                bs = columns.GetElement(i);
                if (bs != 0) Edge(picture, false, y + i * 4, uv + i * 2, bs, mb.LumaQp, mb.ChromaQp, i == 2);
            }
        }
        if (rows != Vector128<uint>.Zero)
        {
            uint bs = rows.ToScalar();
            if (bs != 0) Edge(picture, true, y, uv, bs, Average(mb.LumaQp, top!.LumaQp), Average(mb.ChromaQp, top.ChromaQp), true);
            for (int i = 1; i < 4; i++)
            {
                bs = rows.GetElement(i);
                if (bs != 0) Edge(picture, true, y + i * 4 * picture.Stride, uv + i * 2 * picture.StrideUv, bs, mb.LumaQp, mb.ChromaQp, i == 2);
            }
        }
    }

    /// <summary>
    /// Strengths of all edges between inter blocks, those of an edge as the bytes of an element:
    /// 2 with coefficients, 1 when the motion differs by a pixel or more.
    /// </summary>
    private static (Vector128<uint> Columns, Vector128<uint> Rows) Strengths(Mb mb, Mb left, Mb top)
    {
        ReadOnlySpan<Mv> mvs = mb.Mvs, leftMvs = left.Mvs;
        var above = Row(top.Mvs, 12);
        var m0 = Row(mvs, 0);
        var m1 = Row(mvs, 4);
        var m2 = Row(mvs, 8);
        var m3 = Row(mvs, 12);
        var movedLeft = Bytes(Moved(m0, Before(m0, leftMvs[3])), Moved(m1, Before(m1, leftMvs[7])), Moved(m2, Before(m2, leftMvs[11])), Moved(m3, Before(m3, leftMvs[15])));
        var movedTop = Bytes(Moved(m0, above), Moved(m1, m0), Moved(m2, m1), Moved(m3, m2));

        var counts = Counts(mb).AsUInt32();
        var beside = (counts << 8) | (Counts(left).AsUInt32() >>> 24);
        var over = Vector128.Shuffle(counts, Vector128.Create(0u, 0, 1, 2)).WithElement(0, Counts(top).AsUInt32().GetElement(3));
        var byColumns = Strength((counts | beside).AsByte(), movedLeft);
        return (Vector128.Shuffle(byColumns, Vector128.Create((byte)0, 4, 8, 12, 1, 5, 9, 13, 2, 6, 10, 14, 3, 7, 11, 15)).AsUInt32(),
            Strength((counts | over).AsByte(), movedTop).AsUInt32());

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector128<int> Row(ReadOnlySpan<Mv> v, int i) => Vector128.Create(v[i].Bits, v[i + 1].Bits, v[i + 2].Bits, v[i + 3].Bits);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector128<sbyte> Counts(Mb mb) => Vector128.Create(((ReadOnlySpan<sbyte>)mb.Counts)[..16]);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector128<int> Before(Vector128<int> row, Mv first) => Vector128.Shuffle(row, Vector128.Create(0, 0, 1, 2)).WithElement(0, first.Bits);

        // Ones in the elements that differ too much.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector128<int> Moved(Vector128<int> a, Vector128<int> b)
        {
            var far = Vector128.GreaterThan(Vector128.Abs(a.AsInt16() - b.AsInt16()), Vector128.Create((short)3)).AsInt32();
            return Vector128.Equals(far, Vector128<int>.Zero) + Vector128<int>.One;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector128<byte> Bytes(Vector128<int> a, Vector128<int> b, Vector128<int> c, Vector128<int> d) =>
            Dsp.Simd.PackUs(Vector128.Narrow(a, b), Vector128.Narrow(c, d));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector128<byte> Strength(Vector128<byte> counts, Vector128<byte> moved) =>
            Vector128.Max(Vector128.AndNot(Vector128.Create((byte)2), Vector128.Equals(counts, Vector128<byte>.Zero)), moved);
    }

    private static void Edge(Picture picture, bool horizontal, int y, int uv, uint bs, int lumaQp, int chromaQp, bool chroma)
    {
        int alpha = H264Tables.Alpha[TableOffset + lumaQp], beta = H264Tables.Beta[TableOffset + lumaQp];
        bool intra = (bs & 255) == 4;
        byte[] d = picture.Data;
        if (alpha != 0)
        {
            if (intra)
            {
                if (horizontal) H264DeblockSimd.LumaIntraV(d, y, picture.Stride, alpha, beta);
                else H264DeblockSimd.LumaIntraH(d, y, picture.Stride, alpha, beta);
            }
            else if (horizontal)
            {
                H264DeblockSimd.LumaV(d, y, picture.Stride, alpha, beta, Tc(lumaQp, bs));
            }
            else
            {
                H264DeblockSimd.LumaH(d, y, picture.Stride, alpha, beta, Tc(lumaQp, bs));
            }
        }
        if (!chroma) return;
        alpha = H264Tables.Alpha[TableOffset + chromaQp];
        if (alpha == 0) return;
        beta = H264Tables.Beta[TableOffset + chromaQp];
        uint ab = (uint)(alpha | beta << 8);
        ab |= ab << 16;
        ulong tc = intra ? 0 : IncrementBytes(Tc(chromaQp, bs));
        tc |= tc << 32;
        if (horizontal) H264DeblockSimd.ChromaV(d, picture.U + uv, d, picture.V + uv, picture.StrideUv, ab, tc, intra);
        else H264DeblockSimd.ChromaH(d, picture.U + uv, d, picture.V + uv, picture.StrideUv, ab, tc, intra, 2);
    }

    /// <summary>tC0 of the four parts, 255 (-1) for strength 0.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Tc(int qp, uint bs)
    {
        var t = H264Tables.Tc0.Slice((TableOffset + qp) * 4, 4);
        return (byte)t[(int)bs & 3] | (uint)(byte)t[(int)(bs >> 8) & 3] << 8 | (uint)(byte)t[(int)(bs >> 16) & 3] << 16 | (uint)(byte)t[(int)(bs >> 24) & 3] << 24;
    }

    /// <summary>Adds 1 to every byte without carries between them.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint IncrementBytes(uint v) => ((v & 0x7f7f7f7f) + 0x01010101) ^ (v & 0x80808080);
}
