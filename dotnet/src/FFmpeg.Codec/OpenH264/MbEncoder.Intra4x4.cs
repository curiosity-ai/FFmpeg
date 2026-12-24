// Port of openh264 codec/encoder/core/src/svc_base_layer_md.cpp (BSD-2-Clause; Copyright (c) 2013, Cisco Systems).
// See licences/openh264.txt.
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace FFmpeg.Codec.OpenH264;

internal sealed partial class MbEncoder
{
    /// <summary>Neighbours of the sixteen blocks for the neighbours of the macroblock, both as bits left, top, top left, top right.</summary>
    private static ReadOnlySpan<byte> BlockNeighbours =>
    [
        0, 1, 10, 7, 1, 1, 15, 7, 10, 15, 10, 7, 15, 7, 15, 7,
        1, 1, 15, 7, 1, 1, 15, 7, 15, 15, 15, 7, 15, 7, 15, 7,
        10, 15, 10, 7, 15, 7, 15, 7, 10, 15, 10, 7, 15, 7, 15, 7,
        11, 15, 15, 7, 15, 7, 15, 7, 15, 15, 15, 7, 15, 7, 15, 7,
        4, 1, 10, 7, 1, 1, 15, 7, 10, 15, 10, 7, 15, 7, 15, 7,
        5, 1, 15, 7, 1, 1, 15, 7, 15, 15, 15, 7, 15, 7, 15, 7,
        14, 15, 10, 7, 15, 7, 15, 7, 10, 15, 10, 7, 15, 7, 15, 7,
        15, 15, 15, 7, 15, 7, 15, 7, 15, 15, 15, 7, 15, 7, 15, 7,
        0, 1, 10, 7, 1, 9, 15, 7, 10, 15, 10, 7, 15, 7, 15, 7,
        1, 1, 15, 7, 1, 9, 15, 7, 15, 15, 15, 7, 15, 7, 15, 7,
        10, 15, 10, 7, 15, 15, 15, 7, 10, 15, 10, 7, 15, 7, 15, 7,
        11, 15, 15, 7, 15, 15, 15, 7, 15, 15, 15, 7, 15, 7, 15, 7,
        4, 1, 10, 7, 1, 9, 15, 7, 10, 15, 10, 7, 15, 7, 15, 7,
        5, 1, 15, 7, 1, 9, 15, 7, 15, 15, 15, 7, 15, 7, 15, 7,
        14, 15, 10, 7, 15, 15, 15, 7, 10, 15, 10, 7, 15, 7, 15, 7,
        15, 15, 15, 7, 15, 15, 15, 7, 15, 15, 15, 7, 15, 7, 15, 7,
    ];

    /// <summary>The best prediction of a 4x4 block so far.</summary>
    private struct Choice
    {
        public Vector128<byte> Source, Best;
        public int Cost, Mode;
        /// <summary>The mode that costs one bit, the cost of a bit.</summary>
        public int Expected, Lambda;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Try(ref Choice c, in Edge4 edge, int mode)
    {
        var pred = edge.Predict(mode);
        int final = mode > Intra.Hu ? Intra.Dc : mode;
        int cost = Pixels.Sum(Pixels.Psad(pred, c.Source)) + (final == c.Expected ? c.Lambda : 4 * c.Lambda);
        if (cost < c.Cost)
        {
            c.Cost = cost;
            c.Mode = final;
            c.Best = pred;
        }
        return cost;
    }

    /// <summary>
    /// Codes luma as Intra4x4, block by block as each one predicts the next. Stops when it costs more than Intra16x16. Returns the cost.
    /// </summary>
    private int Encode4x4(Mb mb)
    {
        byte[] source = _source.Data, rec = _rec.Data, pred = _cache.Pred4;
        int stride = _rec.Stride, sourceStride = _source.Stride;
        var modes = _cache.Modes.AsSpan(0, 48);
        Span<sbyte> counts = mb.Counts;
        var neighbours = BlockNeighbours.Slice(_cache.NeighbourIntra * 16, 16);
        int qp = mb.LumaQp;
        int total = 0;
        var choice = new Choice { Lambda = _lambda };
        for (int i = 0; i < 16; i++)
        {
            int at = Tables.Cache48[i], scan = Tables.Scan4[i];
            int x = (scan & 3) * 4, y = scan & 12;
            int s = _source.Y + _sourceY + y * sourceStride + x, o = _rec.Y + _recY + y * stride + x;
            int leftMode = modes[at - 1], topMode = modes[at - 8];
            choice.Expected = leftMode == -1 || topMode == -1 ? Intra.Dc : Math.Min(leftMode, topMode);
            choice.Source = Pixels.Block4(source, s, sourceStride);
            choice.Cost = int.MaxValue;
            ChooseMode(ref choice, new Edge4(rec, o, stride), neighbours[i]);

            total += choice.Cost;
            if (total >= _cost) break;
            _cache.ModePredicted[i] = choice.Mode == choice.Expected;
            _cache.ModeRemaining[i] = (byte)(choice.Mode < choice.Expected ? choice.Mode : choice.Mode - 1);
            modes[at] = (sbyte)choice.Mode;

            choice.Best.CopyTo(pred);
            var coefs = _cache.Coefs.AsSpan(0, 16);
            var levels = _cache.Levels.AsSpan(i * 16, 16);
            Dct.Forward4x4(coefs, source, s, sourceStride, pred);
            Coefs.Quantise(coefs, 1, qp, qp + 6);
            Coefs.Scan(levels, coefs);
            int count = Coefs.Count(levels);
            counts[scan] = (sbyte)count;
            if (count > 0)
            {
                mb.Cbp |= 1 << (i >> 2);
                Coefs.Dequantise(coefs, 1, qp);
                Dct.Inverse4x4(rec, o, stride, pred, coefs);
            }
            else
            {
                for (int row = 0; row < 4; row++) BinaryPrimitives.WriteUInt32LittleEndian(rec.AsSpan(o + row * stride, 4), choice.Best.AsUInt32().GetElement(row));
            }
        }
        modes.Slice(33, 4).CopyTo(mb.Modes);
        mb.Modes[4] = modes[12];
        mb.Modes[5] = modes[20];
        mb.Modes[6] = modes[28];
        return total + 24 * _lambda;
    }

    /// <summary>
    /// Tries the modes the neighbours allow. With all of them there the direction of the better one of the
    /// horizontal and vertical modes decides which diagonal ones are tried.
    /// </summary>
    private static void ChooseMode(ref Choice c, Edge4 edge, int neighbours)
    {
        switch (neighbours)
        {
            case 0 or 4 or 8 or 12:
                Try(ref c, edge, Intra.Dc128);
                return;
            case 1 or 5 or 9 or 13:
                Try(ref c, edge, Intra.DcLeft);
                Try(ref c, edge, Intra.H);
                Try(ref c, edge, Intra.Hu);
                return;
            case 2 or 6:
                Try(ref c, edge, Intra.DcTop);
                Try(ref c, edge, Intra.V);
                return;
            case 10 or 14:
                Try(ref c, edge, Intra.DcTop);
                Try(ref c, edge, Intra.V);
                Try(ref c, edge, Intra.Ddl);
                Try(ref c, edge, Intra.Vl);
                return;
            case 3 or 11:
                Try(ref c, edge, Intra.Dc);
                Try(ref c, edge, Intra.H);
                Try(ref c, edge, Intra.V);
                Try(ref c, edge, Intra.Hu);
                if (neighbours == 3) return;
                Try(ref c, edge, Intra.Ddl);
                Try(ref c, edge, Intra.Vl);
                return;
        }
        bool topRight = neighbours == 15;
        Try(ref c, edge, Intra.Dc);
        int h = Try(ref c, edge, Intra.H), v = Try(ref c, edge, Intra.V);
        if (v < h)
        {
            if (!topRight)
            {
                Try(ref c, edge, Intra.Ddr);
                Try(ref c, edge, Intra.Vr);
                return;
            }
            int vr = Try(ref c, edge, Intra.Vr), vl = Try(ref c, edge, Intra.Vl);
            if (vr < v || vl < v) Try(ref c, edge, vr < vl ? Intra.Ddr : Intra.Ddl);
        }
        else
        {
            int hd = Try(ref c, edge, Intra.Hd), hu = Try(ref c, edge, Intra.Hu);
            if (hd >= h && hu >= h) return;
            if (hd < hu) Try(ref c, edge, Intra.Ddr);
            else if (topRight) Try(ref c, edge, Intra.Ddl);
        }
    }
}
