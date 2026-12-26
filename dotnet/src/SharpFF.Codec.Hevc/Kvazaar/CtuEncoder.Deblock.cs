// Port of kvazaar src/filter.c (BSD-3-Clause; Copyright (c) 2021, Tampere University, ITU/ISO/IEC, project
// contributors). See licences/kvazaar.txt.
namespace SharpFF.Codec.Kvazaar;

internal sealed partial class CtuEncoder
{
    private static ReadOnlySpan<byte> TcTable =>
    [
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 1, 1, 1, 1, 1, 2, 2, 2, 2, 3, 3, 3, 3, 4, 4, 4, 5, 5, 6, 6, 7, 8, 9, 10, 11, 13, 14, 16, 18, 20, 22, 24,
    ];

    private static ReadOnlySpan<byte> BetaTable =>
    [
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 20, 22, 24, 26, 28, 30, 32, 34, 36, 38, 40, 42, 44, 46, 48, 50, 52, 54, 56, 58, 60, 62, 64,
    ];

    /// <summary>
    /// kvz_filter_deblock_lcu: all vertical edges, then the horizontal ones. The last four pixels of these wait for the next CTU, which filters
    /// its left edge first.
    /// </summary>
    private void Deblock(LcuPosition lcu)
    {
        int x0 = lcu.Px, y0 = lcu.Py, endX = Math.Min(x0 + 64, Tile.Width), endY = Math.Min(y0 + 64, Tile.Height);
        for (int y = y0; y < endY; y += 8)
        {
            for (int x = x0 == 0 ? 8 : x0; x < endX; x += 8)
            {
                if (!IsEdge(x, y, true, out bool transform)) continue;
                FilterLuma(x, y, true, transform, 0, 1);
                if ((x & 15) == 0) FilterChroma(x, y, true);
            }
        }
        for (int y = y0 == 0 ? 8 : y0; y < endY; y += 8)
        {
            if (x0 > 0 && IsEdge(x0 - 4, y, false, out bool transform))
            {
                FilterLuma(x0 - 8, y, false, transform, 1, 1);
            }
            if (x0 > 0 && (y & 15) == 0 && IsEdge(x0 - 8, y, false, out _)) FilterChroma(x0 - 8, y, false);
        }
        for (int y = y0 == 0 ? 8 : y0; y < endY; y += 8)
        {
            for (int x = x0; x < endX; x += 8)
            {
                if (!IsEdge(x, y, false, out bool transform)) continue;
                bool wait = (x + 8 & 63) == 0 && x + 8 != Tile.Width;
                FilterLuma(x, y, false, transform, 0, wait ? 0 : 1);
                if ((y & 15) == 0 && !wait) FilterChroma(x, y, false);
            }
        }
    }

    /// <summary>Whether there is an edge between transform blocks or prediction units.</summary>
    private bool IsEdge(int x, int y, bool vertical, out bool transform)
    {
        ref CuInfo cu = ref Cu(x, y);
        int position = vertical ? x : y;
        transform = (position & (64 >> cu.TransformDepth) - 1) == 0;
        if (transform) return true;
        int width = 64 >> cu.Depth;
        PartMode mode = Cu(x & -width, y & -width).PartMode;
        int start = position & -width;
        for (int i = 0; i < Pu.Count(mode); i++)
        {
            if ((vertical ? Pu.X(mode, width, start, i) : Pu.Y(mode, width, start, i)) == position) return true;
        }
        return false;
    }

    /// <summary>The QP of an edge; without different QPs that of the frame.</summary>
    private int EdgeQp(int x, int y, bool vertical)
    {
        if (!Frame.HasQpDeltas) return S.Qp;
        return Cu(vertical ? x - 1 : x, vertical ? y : y - 1).Qp + Cu(x, y).Qp + 1 >> 1;
    }

    /// <summary>filter_deblock_edge_luma for the segments of four pixels from <paramref name="first"/> to <paramref name="last"/>.</summary>
    private void FilterLuma(int x, int y, bool vertical, bool transform, int first, int last)
    {
        int qp = EdgeQp(x + (vertical ? 0 : first * 4), y, vertical), tc0 = 0, tc1 = 0;
        for (int i = first; i <= last; i++)
        {
            int qx = vertical ? x : x + 4 * i, qy = vertical ? y + 4 * i : y;
            int strength = EdgeStrength(ref vertical ? ref Cu(qx - 1, qy) : ref Cu(qx, qy - 1), ref Cu(qx, qy), transform);
            if (strength == 0) continue;
            int tc = TcTable[Math.Clamp(qp + 2 * (strength - 1) + 2 * _cfg.DeblockTc, 0, 53)];
            if (i == 0) tc0 = tc;
            else tc1 = tc;
        }
        if ((tc0 | tc1) == 0) return;
        int beta = BetaTable[Math.Clamp(qp + 2 * _cfg.DeblockBeta, 0, 51)];
        byte[] rec = PlaneOf(_rec, 0, out int offset, out int stride);
        offset += y * stride + x;
        if (vertical) _dsp.LumaVertical(rec, offset, stride, beta, tc0, tc1, 0, 0);
        else _dsp.LumaHorizontal(rec, offset, stride, beta, tc0, tc1, 0, 0);
    }

    /// <summary>Filters four chroma pixels of an edge if one side is intra; x and y are in luma pixels.</summary>
    private void FilterChroma(int x, int y, bool vertical)
    {
        if (Cu(x, y).Type != CuType.Intra && Cu(vertical ? x - 2 : x, vertical ? y : y - 2).Type != CuType.Intra) return;
        int tc = TcTable[Math.Clamp(ChromaScale[EdgeQp(x, y, vertical)] + 2 + 2 * _cfg.DeblockTc, 0, 53)];
        if (tc == 0) return;
        for (int plane = 1; plane < 3; plane++)
        {
            byte[] rec = PlaneOf(_rec, plane, out int at, out int stride);
            at += (y >> 1) * stride + (x >> 1);
            int across = vertical ? 1 : stride, along = vertical ? stride : 1;
            for (int i = 0; i < 4; i++, at += along)
            {
                int p1 = rec[at - 2 * across], p0 = rec[at - across], q0 = rec[at], q1 = rec[at + across];
                int delta = Math.Clamp((q0 - p0) * 4 + p1 - q1 + 4 >> 3, -tc, tc);
                rec[at - across] = (byte)Math.Clamp(p0 + delta, 0, 255);
                rec[at] = (byte)Math.Clamp(q0 - delta, 0, 255);
            }
        }
    }

    private static bool IsFar(Mv a, Mv b) => Math.Abs(a.X - b.X) >= 4 || Math.Abs(a.Y - b.Y) >= 4;

    private int EdgeStrength(ref CuInfo p, ref CuInfo q, bool transform)
    {
        if (q.Type == CuType.Intra || p.Type == CuType.Intra) return 2;
        if (transform && (Cbf.IsSet(q.Cbf, q.TransformDepth, 0) || Cbf.IsSet(p.Cbf, p.TransformDepth, 0))) return 1;
        if (p.MvDir != 3 && q.MvDir != 3 && (IsFar(q.Mv[q.MvDir - 1], p.Mv[p.MvDir - 1]) || q.Ref[q.MvDir - 1] != p.Ref[p.MvDir - 1])) return 1;
        if (Frame.SliceType != SliceType.B) return 0;

        // This also changes what later pictures see as the unused vector.
        ClearUnused(ref p);
        ClearUnused(ref q);
        int p0 = ReferenceOf(p, 0), p1 = ReferenceOf(p, 1), q0 = ReferenceOf(q, 0), q1 = ReferenceOf(q, 1);
        if (!(p0 == q0 && p1 == q1) && !(p0 == q1 && p1 == q0)) return 1;
        bool straight = IsFar(q.Mv[0], p.Mv[0]) || IsFar(q.Mv[1], p.Mv[1]), crossed = IsFar(q.Mv[1], p.Mv[0]) || IsFar(q.Mv[0], p.Mv[1]);
        if (p0 == p1) return straight && crossed ? 1 : 0;
        return (p0 == q0 ? straight : crossed) ? 1 : 0;
    }

    private static void ClearUnused(ref CuInfo cu)
    {
        if ((cu.MvDir & 1) == 0) cu.Mv[0] = default;
        if ((cu.MvDir & 2) == 0) cu.Mv[1] = default;
    }

    private int ReferenceOf(in CuInfo cu, int list) => (cu.MvDir & 1 << list) != 0 ? Frame.RefLists[list][cu.Ref[list]] : -1;
}
