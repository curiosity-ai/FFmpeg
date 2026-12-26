// Port of the iterative motion estimation of libavcodec/snowenc.c (LGPL-2.1-or-later).
using System.Runtime.Intrinsics;
using SharpFF.Codec.Dsp;
using SharpFF.Codec.MpegEncode;

namespace SharpFF.Codec.Snow;

internal sealed partial class SnowEncoder
{
    private const int MeCacheSize = 1024;
    private readonly uint[] _meCache = new uint[MeCacheSize];
    private uint _meCacheGeneration;
    private Vec[][] _refMvs = [];
    private uint[][] _refScores = [];
    private readonly byte[] _pred32 = new byte[SnowContext.BlockStride * 33], _obmcEdged = new byte[32 * 32];
    /// <summary>obmc_scratchpad: 4 blocks for each plane.</summary>
    private readonly short[] _obmcPad = new short[3 * 4 * 16 * 16];

    private void InitIterative()
    {
        if (!_iterative) return;
        int n = _s.BWidth * _s.BHeight << 2 * _s.BlockMaxDepth;
        _refMvs = new Vec[_s.MaxRef][];
        _refScores = new uint[_s.MaxRef][];
        for (int i = 0; i < _s.MaxRef; i++) (_refMvs[i], _refScores[i]) = (new Vec[n], new uint[n]);

    }

    private int PenaltyFactor() => (Opt.MeCmp & 0xFF) switch
    {
        Cmp.W53 => 4 * _lambda >> 7,
        Cmp.W97 or Cmp.Satd => 2 * _lambda >> 7,
        Cmp.Sse or Cmp.Nsse => _lambda2 >> 7,
        _ => _lambda >> 7,
    };

    /// <summary>get_dc: the best color of a block given the prediction of its neighbours, which stays in the scratch pad.</summary>
    private int GetDc(int mbX, int mbY, int plane)
    {
        var s = _s;
        int size = 16 >> s.BlockMaxDepth, bw = plane != 0 ? size >> s.HShift : size, bh = plane != 0 ? size >> s.VShift : size, os = plane != 0 ? 2 * size >> s.HShift : 2 * size;
        var obmc = SnowContext.ObmcTab(s.BlockMaxDepth + (plane != 0 ? s.HShift : 0));
        int stride = _in.Stride(plane), origin = _in.Plane(plane), pad = plane * size * size * 4, w = s.Planes[plane].Width, h = s.Planes[plane].Height;
        ref var b = ref s.Block[mbX + mbY * (s.BWidth << s.BlockMaxDepth)];
        var backup = b;
        int ab = 0, aa = 0;
        b.Type |= BlockNode.Intra;
        if (plane == 0) b.C0 = 0;
        else if (plane == 1) b.C1 = 0;
        else b.C2 = 0;
        _obmcPad.AsSpan(pad, os * os).Clear();
        for (int i = 0; i < 4; i++)
        {
            int bx = mbX + (i & 1) - 1, by = mbY + (i >> 1) - 1, x = bw * bx + bw / 2, y = bh * by + bh / 2;
            s.AddYBlock(_obmcPad, pad + (i & 1) * bw + (i >> 1) * os * bh, os, null, 0, 0, x, y, bw, bh, w, h, os, bx, by, false, false, plane);
            for (int y2 = Math.Max(y, 0); y2 < Math.Min(h, y + bh); y2++)
                for (int x2 = Math.Max(x, 0); x2 < Math.Min(w, x + bw); x2++)
                {
                    int col = x2 - (bw * mbX - bw / 2), row = y2 - (bh * mbY - bh / 2), index = col + row * os, v = obmc[index];
                    if (y < 0) v += obmc[index + bh * os];
                    if (x < 0) v += obmc[index + bw];
                    if (y + bh > h && row - bh >= 0) v += obmc[index - bh * os];
                    if (x + bw > w && col - bw >= 0) v += obmc[index - bw];
                    int d = -_obmcPad[pad + index] + 8;
                    _obmcPad[pad + index] = (short)d;
                    ab += (_in.B[origin + x2 + y2 * stride] - (d >> 4)) * v;
                    aa += v * v;
                }
        }
        b = backup;
        if (aa == 0) return 0;
        long n = (long)ab << 6;
        return (int)Math.Clamp((n >= 0 ? n + (aa >> 1) : n - (aa >> 1)) / aa, 0, 255);
    }

    private int BlockBits(int x, int y, int w)
    {
        var s = _s;
        int stride = s.BWidth << s.BlockMaxDepth, height = s.BHeight << s.BlockMaxDepth, index = x + y * stride;
        if (x < 0 || x >= stride || y >= height) return 0;
        var t = s.Block;
        ref var b = ref t[index];
        ref var left = ref (x != 0 ? ref t[index - 1] : ref SnowContext.Null);
        ref var top = ref (y != 0 ? ref t[index - stride] : ref SnowContext.Null);
        ref var tl = ref (y != 0 && x != 0 ? ref t[index - stride - 1] : ref left);
        ref var tr = ref (y != 0 && x + w < stride ? ref t[index - stride + w] : ref tl);
        if ((b.Type & BlockNode.Intra) != 0)
            return 3 + 2 * (Log2(2 * Math.Abs(left.C0 - b.C0)) + Log2(2 * Math.Abs(left.C1 - b.C1)) + Log2(2 * Math.Abs(left.C2 - b.C2)));
        s.PredMv(out int dx, out int dy, b.Ref, left, top, tr);
        return 2 * (1 + Log2(2 * Math.Abs(dx - b.Mx)) + Log2(2 * Math.Abs(dy - b.My)) + Log2(2 * b.Ref));
    }

    /// <summary>get_block_rd for the luma plane.</summary>
    private int BlockRd(int mbX, int mbY)
    {
        var s = _s;
        int bw = 16 >> s.BlockMaxDepth, stride = _cur.Line, bStride = s.BWidth << s.BlockMaxDepth, bHeight = s.BHeight << s.BlockMaxDepth, w = s.Width, h = s.Height;
        int sx = bw * mbX - bw / 2, sy = bw * mbY - bw / 2, x0 = Math.Max(0, -sx), y0 = Math.Max(0, -sy), x1 = Math.Min(bw * 2, w - sx), y1 = Math.Min(bw * 2, h - sy);
        s.PredBlock(_pred32, 0, sx, sy, bw * 2, bw * 2, s.Block[mbX + mbY * bStride], 0, w, h);
        byte[] dst = _cur.B, src = _in.B;
        int d0 = _cur.O0 + sx + sy * stride, s0 = _in.O0 + sx + sy * stride, n = x1 - x0;
        for (int y = y0; y < y1; y++)
        {
            ReadOnlySpan<byte> cur = _pred32.AsSpan(y * SnowContext.BlockStride + x0, n), ob = _obmcEdged.AsSpan(y * 32 + x0, n);
            ReadOnlySpan<short> pred = _obmcPad.AsSpan(y * 2 * bw + x0, n);
            var d = dst.AsSpan(d0 + x0 + y * stride, n);
            int x = 0;
            for (; x <= n - 8; x += 8)
            {
                var v = Wide(cur, x) * Wide(ob, x);
                v = (((v + Vector128.Create((short)2)) >> 2) + Vector128.Create(pred.Slice(x, 8))) >> 4;
                Simd.PackUs(v, v).GetLower().CopyTo(d.Slice(x, 8));
            }
            for (; x < n; x++) d[x] = (byte)Math.Clamp((((cur[x] * ob[x] + 2) >> 2) + pred[x]) >> 4, 0, 255);
        }
        if ((mbX == 0 || mbX == bStride - 1) && (mbY == 0 || mbY == bHeight - 1))
        {
            if (mbX == 0) x1 = Math.Min(x1, bw);
            else x0 = Math.Max(x0, bw);
            if (mbY == 0) y1 = Math.Min(y1, bw);
            else y0 = Math.Max(y0, bw);
            x0 = Math.Min(x0, x1);
            for (int y = y0; y < y1; y++) _pred32.AsSpan(y * SnowContext.BlockStride + x0, x1 - x0).CopyTo(dst.AsSpan(d0 + x0 + y * stride));
        }
        int cmp = Opt.MeCmp & 0xFF, distortion = 0;
        if (bw != 16) distortion = Main.Compare(cmp, 0, src, s0, dst, d0, stride, 16);
        // C compares the whole option value here, so that +chroma uses the 16x16 functions
        else if (Opt.MeCmp is Cmp.W97 or Cmp.W53) distortion = MpvContext.Wavelet(src, s0, dst, d0, stride, 32, 32, Opt.MeCmp == Cmp.W53);
        else
            for (int i = 0; i < 4; i++)
            {
                int o = 16 * (i & 1) + 16 * (i >> 1) * stride;
                distortion += Main.Compare(cmp, 0, src, s0 + o, dst, d0 + o, stride, 16);
            }
        int rate = 0;
        for (int i = 0; i < 4; i++) rate += BlockBits(mbX + (i & 1) - (i >> 1), mbY + (i >> 1), 1);
        if (mbX == bStride - 2) rate += BlockBits(mbX + 1, mbY + 1, 1);
        return distortion + rate * PenaltyFactor();

        static Vector128<short> Wide(ReadOnlySpan<byte> s, int i) => Vector128.WidenLower(Vector64.Create(s.Slice(i, 8)).ToVector128()).AsInt16();
    }

    private static ReadOnlySpan<sbyte> Around => [0, 0, 1, 0, 0, 1, 1, 1, 2, 0, 2, 1, -1, 2, 0, 2, 1, 2];

    /// <summary>get_4block_rd for the luma plane.</summary>
    private int Block4Rd(int mbX, int mbY)
    {
        var s = _s;
        int bw = 16 >> s.BlockMaxDepth, stride = _cur.Line, w = s.Width, h = s.Height, distortion = 0, rate = 0;
        byte[] dst = _cur.B, src = _in.B;
        int d0 = _cur.O0, s0 = _in.O0;
        for (int i = 0; i < 9; i++)
        {
            int bx = mbX + i % 3 - 1, by = mbY + i / 3 - 1, x = bw * bx + bw / 2, y = bw * by + bw / 2;
            s.AddYBlock(null, 0, 0, dst, d0, stride, x, y, bw, bw, w, h, 2 * bw, bx, by, true, true, 0);
            for (int y2 = y; y2 < 0; y2++) Copy(x, y2, bw);
            for (int y2 = h; y2 < y + bw; y2++) Copy(x, y2, bw);
            if (x < 0)
                for (int y2 = y; y2 < y + bw; y2++) Copy(x, y2, -x);
            if (x + bw > w)
                for (int y2 = y; y2 < y + bw; y2++) Copy(w, y2, x + bw - w);
            int o = x + y * stride;
            distortion += Main.Compare(Opt.MeCmp & 0xFF, bw == 8 ? 1 : 0, src, s0 + o, dst, d0 + o, stride, bw);
        }
        int bStride = s.BWidth << s.BlockMaxDepth, index = mbX + mbY * bStride;
        ref var b = ref s.Block[index];
        bool merged = SnowContext.Same(b, s.Block[index + 1]) && SnowContext.Same(b, s.Block[index + bStride]) && SnowContext.Same(b, s.Block[index + bStride + 1]);
        if (merged) rate = BlockBits(mbX, mbY, 2);
        for (int i = merged ? 4 : 0; i < 9; i++) rate += BlockBits(mbX + Around[2 * i], mbY + Around[2 * i + 1], 1);
        return distortion + rate * PenaltyFactor();

        void Copy(int x, int y, int n) => src.AsSpan(s0 + x + y * stride, n).CopyTo(dst.AsSpan(d0 + x + y * stride));
    }

    private bool CheckIntra(int mbX, int mbY, int c0, int c1, int c2, ref int best)
    {
        ref var b = ref _s.Block[mbX + mbY * (_s.BWidth << _s.BlockMaxDepth)];
        var backup = b;
        (b.C0, b.C1, b.C2) = ((byte)c0, (byte)c1, (byte)c2);
        b.Type |= BlockNode.Intra;
        int rd = BlockRd(mbX, mbY) + Opt.IntraPenalty;
        if (rd < best)
        {
            best = rd;
            return true;
        }
        b = backup;
        return false;
    }

    /// <summary>Looks a vector up in me_cache; true when it was tried before.</summary>
    private bool Cached(int p0, int p1, int r)
    {
        int index = (p0 + 31 * p1) & (MeCacheSize - 1);
        uint value = _meCacheGeneration + (uint)(p0 >> 10) + (uint)(p1 * 64) + (uint)(r << 12);
        if (_meCache[index] == value) return true;
        _meCache[index] = value;
        return false;
    }

    private void NextCacheGeneration()
    {
        if (_meCacheGeneration == 0) _meCache.AsSpan().Clear();
        _meCacheGeneration += 1 << 22;
    }

    private bool CheckInter(int mbX, int mbY, int p0, int p1, ref int best)
    {
        ref var b = ref _s.Block[mbX + mbY * (_s.BWidth << _s.BlockMaxDepth)];
        if (Cached(p0, p1, b.Ref)) return false;
        var backup = b;
        (b.Mx, b.My) = ((short)p0, (short)p1);
        b.Type &= unchecked((byte)~BlockNode.Intra);
        int rd = BlockRd(mbX, mbY);
        if (rd < best)
        {
            best = rd;
            return true;
        }
        b = backup;
        return false;
    }

    private void Check4Inter(int mbX, int mbY, int p0, int p1, int r, ref int best)
    {
        int stride = _s.BWidth << _s.BlockMaxDepth, i = mbX + mbY * stride;
        var t = _s.Block;
        BlockNode b0 = t[i], b1 = t[i + 1], b2 = t[i + stride], b3 = t[i + stride + 1];
        if (Cached(p0, p1, b0.Ref)) return;
        var b = b0;
        (b.Mx, b.My, b.Ref) = ((short)p0, (short)p1, (byte)r);
        b.Type &= unchecked((byte)~BlockNode.Intra);
        t[i] = t[i + 1] = t[i + stride] = t[i + stride + 1] = b;
        int rd = Block4Rd(mbX, mbY);
        if (rd < best) best = rd;
        else (t[i], t[i + 1], t[i + stride], t[i + stride + 1]) = (b0, b1, b2, b3);
    }

    /// <summary>The overlap weights of a block, with those of missing neighbours at the picture border added.</summary>
    private void EdgeWeights(int mbX, int mbY, int bWidth, int bHeight)
    {
        int n = 16 >> _s.BlockMaxDepth, m = 2 * n;
        var e = _obmcEdged.AsSpan();
        var tab = SnowContext.ObmcTab(_s.BlockMaxDepth);
        for (int y = 0; y < m; y++) tab.Slice(y * m, m).CopyTo(e[(y * 32)..]);
        for (int y = 0; y < m; y++)
        {
            var r = e.Slice(y * 32, m);
            if (mbX == 0) r[..n].Fill((byte)(r[0] + r[n - 1]));
            if (mbX == bWidth - 1) r[n..].Fill((byte)(r[n] + r[m - 1]));
        }
        if (mbY == 0)
        {
            for (int x = 0; x < m; x++) e[x] += e[(n - 1) * 32 + x];
            for (int y = 1; y < n; y++) e[..m].CopyTo(e[(y * 32)..]);
        }
        if (mbY == bHeight - 1)
        {
            var last = e.Slice((m - 1) * 32, m);
            for (int x = 0; x < m; x++) last[x] += e[n * 32 + x];
            for (int y = n; y < m - 1; y++) last.CopyTo(e[(y * 32)..]);
        }
    }

    private static ReadOnlySpan<sbyte> Square => [1, 0, -1, 0, 0, 1, 0, -1, 1, 1, -1, -1, 1, -1, -1, 1];

    /// <summary>iterative_me.</summary>
    private void IterativeSearch()
    {
        var s = _s;
        int bWidth = s.BWidth << s.BlockMaxDepth, bHeight = s.BHeight << s.BlockMaxDepth;
        var backup = _c;
        s.BlockState.CopyTo(_meState, 0);
        for (int y = 0; y < s.BHeight; y++)
            for (int x = 0; x < s.BWidth; x++) EncodeBranch(0, x, y);
        _c = backup;
        _meState.CopyTo(s.BlockState, 0);

        for (int pass = 0; pass < 25; pass++)
        {
            int change = 0;
            for (int y = 0; y < bHeight; y++)
                for (int x = 0; x < bWidth; x++)
                    if (Refine(x, y, pass, bWidth, bHeight)) change++;
            if (change == 0) break;
        }
        if (s.BlockMaxDepth != 1) return;
        for (int y = 0; y < bHeight; y += 2)
            for (int x = 0; x < bWidth; x += 2)
            {
                int i = x + y * bWidth, best;
                var t = s.Block;
                if (SnowContext.Same(t[i], t[i + 1]) && SnowContext.Same(t[i], t[i + bWidth]) && SnowContext.Same(t[i], t[i + bWidth + 1])) continue;
                NextCacheGeneration();
                best = Block4Rd(x, y);
                ref BlockNode b0 = ref t[i], b1 = ref t[i + 1], b2 = ref t[i + bWidth], b3 = ref t[i + bWidth + 1];
                Check4Inter(x, y, (b0.Mx + b1.Mx + b2.Mx + b3.Mx + 2) >> 2, (b0.My + b1.My + b2.My + b3.My + 2) >> 2, 0, ref best);
                for (int k = 0; k < 4; k++)
                {
                    var b = t[i + (k & 1) + (k >> 1) * bWidth];
                    if ((b.Type & BlockNode.Intra) == 0) Check4Inter(x, y, b.Mx, b.My, b.Ref, ref best);
                }
            }
    }

    /// <summary>One block of a pass of iterative_me; true when it changed.</summary>
    private bool Refine(int x, int y, int pass, int bWidth, int bHeight)
    {
        var s = _s;
        int index = x + y * bWidth;
        ref var block = ref s.Block[index];
        if (pass != 0 && (block.Type & BlockNode.Opt) != 0) return false;
        block.Type |= BlockNode.Opt;
        var backup = block;
        NextCacheGeneration();
        EdgeWeights(x, y, bWidth, bHeight);
        if (x == 0 || y == 0 || x == bWidth - 1 || y == bHeight - 1) CopyBorder(x, y);
        int c0 = GetDc(x, y, 0), c1 = 0, c2 = 0;
        if (s.NbPlanes > 2) (c1, c2) = (GetDc(x, y, 1), GetDc(x, y, 2));
        int best = int.MaxValue;
        if (pass > 0 && (block.Type & BlockNode.Intra) != 0) CheckIntra(x, y, block.C0, block.C1, block.C2, ref best);
        else CheckInter(x, y, block.Mx, block.My, ref best);
        var refB = block;
        int refRd = best;
        for (int r = 0; r < s.RefFrames; r++)
        {
            var mvr = _refMvs[r];
            if (_refScores[r][index] > _refScores[refB.Ref][index] * 3 / 2) continue;
            block.Ref = (byte)r;
            best = int.MaxValue;
            CheckInter(x, y, mvr[index].X, mvr[index].Y, ref best);
            CheckInter(x, y, 0, 0, ref best);
            if (y != 0) CheckInter(x, y, mvr[index - bWidth].X, mvr[index - bWidth].Y, ref best);
            if (x != 0) CheckInter(x, y, mvr[index - 1].X, mvr[index - 1].Y, ref best);
            if (x + 1 < bWidth) CheckInter(x, y, mvr[index + 1].X, mvr[index + 1].Y, ref best);
            if (y + 1 < bHeight) CheckInter(x, y, mvr[index + bWidth].X, mvr[index + bWidth].Y, ref best);
            bool changed;
            int dia = _iterDia != 0 ? _iterDia : Math.Max(Opt.DiaSize, 1);
            do
            {
                int nx = block.Mx, ny = block.My;
                changed = false;
                for (int i = 0; i < dia; i++)
                    for (int j = 0; j < i; j++)
                    {
                        changed |= CheckInter(x, y, nx + 4 * (i - j), ny + 4 * j, ref best);
                        changed |= CheckInter(x, y, nx - 4 * (i - j), ny - 4 * j, ref best);
                        changed |= CheckInter(x, y, nx - 4 * j, ny + 4 * (i - j), ref best);
                        changed |= CheckInter(x, y, nx + 4 * j, ny - 4 * (i - j), ref best);
                    }
            } while (changed);
            do
            {
                changed = false;
                for (int i = 0; i < 8; i++) changed |= CheckInter(x, y, block.Mx + Square[2 * i], block.My + Square[2 * i + 1], ref best);
            } while (changed);
            mvr[index] = new(block.Mx, block.My);
            if (refRd > best) (refRd, refB) = (best, block);
        }
        best = refRd;
        block = refB;
        CheckIntra(x, y, c0, c1, c2, ref best);
        if (SnowContext.Same(block, backup)) return false;
        for (int by = Math.Max(y - 1, 0); by <= Math.Min(y + 1, bHeight - 1); by++)
            for (int bx = Math.Max(x - 1, 0); bx <= Math.Min(x + 1, bWidth - 1); bx++)
                if (bx != x || by != y) s.Block[bx + by * bWidth].Type &= unchecked((byte)~BlockNode.Opt);
        return true;
    }

    /// <summary>Samples outside of the picture must not count: they become those of the source.</summary>
    private void CopyBorder(int x, int y)
    {
        int n = 16 >> _s.BlockMaxDepth, sx = n * x - n / 2, sy = n * y - n / 2, w = _s.Width, h = _s.Height, stride = _cur.Line;
        for (int i = sy; i < 0; i++) Copy(sx, i, 2 * n);
        for (int i = h; i < sy + 2 * n; i++) Copy(sx, i, 2 * n);
        if (sx < 0)
            for (int i = sy; i < sy + 2 * n; i++) Copy(sx, i, -sx);
        if (sx + 2 * n > w)
            for (int i = sy; i < sy + 2 * n; i++) Copy(w, i, sx + 2 * n - w);

        void Copy(int px, int py, int count) => _in.B.AsSpan(_in.O0 + px + py * stride, count).CopyTo(_cur.B.AsSpan(_cur.O0 + px + py * stride));
    }
}
