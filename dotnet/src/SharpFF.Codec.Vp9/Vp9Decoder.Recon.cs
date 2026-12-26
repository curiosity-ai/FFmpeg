// Port of libavcodec/vp9recon.c, libavcodec/vp9_mc_template.c and ff_vp9_decode_block (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Codec.Dsp;
using SharpFF.Util;

namespace SharpFF.Codec.Vpx;

internal sealed partial class Vp9Decoder
{
    // planes of the current picture
    private readonly byte[][] _buf = [[], [], []];
    private readonly int[] _origin = new int[3], _stride = new int[3];

    /// <summary>A plane of a reference picture.</summary>
    private struct RefPlane
    {
        public byte[] Buf;
        public int Origin, Stride, W, H;
    }

    /// <summary>[reference 3][plane 3].</summary>
    private readonly RefPlane[] _refPlane = new RefPlane[9];

    /// <summary>Intra edges: 32 samples before the top edge for the corner, room for vector accesses behind it.</summary>
    private readonly byte[] _topEdge = new byte[256], _leftEdge = new byte[128];
    private const int TopOrigin = 64;

    private const int EmuStride = 320;
    private readonly byte[] _emu = new byte[EmuStride * 144 + 64];

    private void SetupPlanes(Picture? r0, Picture? r1, Picture? r2)
    {
        var cur = _cur!.Frame;
        for (int p = 0; p < 3; p++) (_buf[p], _origin[p], _stride[p]) = (cur.Planes[p].Buffer!.Array, cur.Planes[p].Offset, cur.Planes[p].Stride);
        if (r0 is null) return;
        for (int i = 0; i < 3; i++)
        {
            var f = (i == 0 ? r0 : i == 1 ? r1 : r2)!.Frame;
            for (int p = 0; p < 3; p++)
            {
                ref var r = ref _refPlane[i * 3 + p];
                var plane = f.Planes[p];
                (r.Buf, r.Origin, r.Stride) = (plane.Buffer!.Array, plane.Offset, plane.Stride);
                (r.W, r.H) = p == 0 ? (f.Width, f.Height) : (f.Width + _h.SsH >> _h.SsH, f.Height + _h.SsV >> _h.SsV);
            }
        }
    }

    /// <summary>ff_vp9_decode_block.</summary>
    private void DecodeBlock<P>(ref VpxRac c, int row, int col, int bl, int bp) where P : struct, IPixel
    {
        int bs = _bs = bl * 3 + bp;
        int w4 = _w4 = Vp9Tables.BwhTab[26 + 2 * bs], h4 = _h4 = Vp9Tables.BwhTab[27 + 2 * bs];
        (_row, _col) = (row, col);
        _minX = -(128 + col * 64);
        _minY = -(128 + row * 64);
        _maxX = 128 + (_cols - col - w4) * 64;
        _maxY = 128 + (_rows - row - h4) * 64;

        DecodeMode(ref c, row, col);
        int ssH = _h.SsH, ssV = _h.SsV;
        _uvTx = _tx - B(ssH != 0 && w4 * 2 == 1 << _tx || ssV != 0 && h4 * 2 == 1 << _tx);
        bool hasCoeffs = false;
        if (!_skip)
        {
            hasCoeffs = DecodeCoeffs<P>(ref c);
            if (!hasCoeffs && bs <= Bs8x8 && !_isIntra)
            {
                _skip = true;
                FillCtx(_aboveCtx, col, w4, _aboveCtx[col] | 1UL << CtxSkip);
                FillCtx(_leftCtx, row & 7, h4, _leftCtx[row & 7] | 1UL << CtxSkip);
            }
        }
        else
        {
            _aboveYNnz.AsSpan(col * 2, w4 * 2).Clear();
            _leftYNnz.AsSpan((row & 7) * 2, h4 * 2).Clear();
            for (int p = 0; p < 2; p++)
            {
                _aboveUvNnz[p].AsSpan(col << 1 - ssH, w4 << 1 - ssH).Clear();
                _leftUvNnz[p].AsSpan((row & 7) << 1 - ssV, h4 << 1 - ssV).Clear();
            }
        }

        if (_work is null) ReconstructBlock<P>(hasCoeffs);
        else
        {
            if (!_isIntra && HasInvalidScale) _badReference = true;
            StoreBlock(hasCoeffs);
        }
    }

    private bool HasInvalidScale => _scaleX[_ref0] == InvalidScale || _comp && _scaleX[_ref1] == InvalidScale;

    private void ReconstructBlock<P>(bool hasCoeffs) where P : struct, IPixel
    {
        if (_isIntra) IntraRecon<P>(hasCoeffs);
        else
        {
            if (HasInvalidScale)
            {
                _badReference = true;
                if (hasCoeffs) DropCoeffs();
            }
            else
            {
                InterPred<P, Vp9Put>(_ref0, 0);
                if (_comp) InterPred<P, Vp9Avg>(_ref1, 1);
                if (hasCoeffs) AddResidual<P>();
            }
        }
        if (_h.FilterLevel != 0) SetFilterMasks();
    }

    /// <summary>The coefficient buffers must be zero before each block.</summary>
    private void DropCoeffs()
    {
        foreach (var a in _coef) Array.Clear(a);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void AddTransform<P>(int plane, int tx, int type, byte[] a, int d, int stride, int n) where P : struct, IPixel
    {
        int at = _coefBase[plane], e = _eob[plane][(at >> 4) + n];
        if (e != 0) _itxfm.Add<P>(_h.Lossless ? 4 : tx, tx == 3 ? 0 : type, a, d, stride, _coef[plane], at + 16 * n, e & ~LargeFlag, e < LargeFlag);
    }

    private void AddResidual<P>() where P : struct, IPixel
    {
        for (int p = 0; p < 3; p++)
        {
            int ssH = p == 0 ? 0 : _h.SsH, ssV = p == 0 ? 0 : _h.SsV, tx = p == 0 ? _tx : _uvTx, step = 1 << tx, stride = _stride[p];
            int endX = Math.Min(2 * (_cols - _col), 2 * _w4) >> ssH, endY = Math.Min(2 * (_rows - _row), 2 * _h4) >> ssV;
            int d = _origin[p] + (_row * 8 >> ssV) * stride + (_col * 8 >> ssH) * P.Size;
            for (int n = 0, y = 0; y < endY; y += step, d += 4 * step * stride)
                for (int x = 0; x < endX; x += step, n += step * step) AddTransform<P>(p, tx, 0, _buf[p], d + 4 * x * P.Size, stride, n);
        }
    }

    // --- intra ---

    private void IntraRecon<P>(bool hasCoeffs) where P : struct, IPixel
    {
        for (int p = 0; p < 3; p++)
            switch (p == 0 ? _tx : _uvTx)
            {
                case 0: IntraPlane<P, Size4>(p, hasCoeffs); break;
                case 1: IntraPlane<P, Size8>(p, hasCoeffs); break;
                case 2: IntraPlane<P, Size16>(p, hasCoeffs); break;
                default: IntraPlane<P, Size32>(p, hasCoeffs); break;
            }
    }

    private void IntraPlane<P, S>(int p, bool hasCoeffs) where P : struct, IPixel where S : struct, IVp9Size
    {
        int ssH = p == 0 ? 0 : _h.SsH, ssV = p == 0 ? 0 : _h.SsV, tx = S.Log2 - 2, step = 1 << tx, stride = _stride[p];
        int w = 2 * _w4 >> ssH;
        int endX = Math.Min(2 * (_cols - _col), 2 * _w4) >> ssH, endY = Math.Min(2 * (_rows - _row), 2 * _h4) >> ssV;
        int d = _origin[p] + (_row * 8 >> ssV) * stride + (_col * 8 >> ssH) * P.Size;
        bool perBlock = tx == 0 && p == 0 && _bs > Bs8x8;
        int mode = p == 0 ? _mode[0] : _uvMode;
        var buf = _buf[p];
        for (int n = 0, y = 0; y < endY; y += step, d += 4 * step * stride)
            for (int x = 0; x < endX; x += step, n += step * step)
            {
                if (perBlock) mode = _mode[(y * 2 + x) & 3];
                int o = d + 4 * x * P.Size;
                PredictIntra<P, S>(p, mode, buf, o, stride, x, y, w);
                if (hasCoeffs) AddTransform<P>(p, tx, p == 0 ? Vp9Tables.IntraTxfmType[mode] : 0, buf, o, stride, n);
            }
    }

    /// <summary>[mode 10][have left 2][have top 2].</summary>
    private static ReadOnlySpan<byte> ModeConversion =>
    [
        Vp9Intra.Dc127, Vp9Intra.Vert, Vp9Intra.Dc127, Vp9Intra.Vert,
        Vp9Intra.Dc129, Vp9Intra.Dc129, Vp9Intra.Hor, Vp9Intra.Hor,
        Vp9Intra.Dc128, Vp9Intra.TopDc, Vp9Intra.LeftDc, Vp9Intra.Dc,
        Vp9Intra.Dc127, Vp9Intra.DiagDownLeft, Vp9Intra.Dc127, Vp9Intra.DiagDownLeft,
        Vp9Intra.DiagDownRight, Vp9Intra.DiagDownRight, Vp9Intra.DiagDownRight, Vp9Intra.DiagDownRight,
        Vp9Intra.VertRight, Vp9Intra.VertRight, Vp9Intra.VertRight, Vp9Intra.VertRight,
        Vp9Intra.HorDown, Vp9Intra.HorDown, Vp9Intra.HorDown, Vp9Intra.HorDown,
        Vp9Intra.Dc127, Vp9Intra.VertLeft, Vp9Intra.Dc127, Vp9Intra.VertLeft,
        Vp9Intra.Dc129, Vp9Intra.Dc129, Vp9Intra.HorUp, Vp9Intra.HorUp,
        Vp9Intra.Dc129, Vp9Intra.Vert, Vp9Intra.Hor, Vp9Intra.Tm,
    ];

    private const int NeedsLeft = 1, NeedsTop = 2, NeedsTopLeft = 4, NeedsTopRight = 8, InvertLeft = 16;

    private static ReadOnlySpan<byte> Needs =>
    [
        NeedsTop, NeedsLeft, NeedsTop | NeedsLeft, NeedsTop | NeedsTopRight,
        NeedsLeft | NeedsTop | NeedsTopLeft, NeedsLeft | NeedsTop | NeedsTopLeft, NeedsLeft | NeedsTop | NeedsTopLeft,
        NeedsTop | NeedsTopRight, NeedsLeft | InvertLeft, NeedsLeft | NeedsTop | NeedsTopLeft, NeedsLeft, NeedsTop, 0, 0, 0,
    ];

    private static void FillSamples<P>(byte[] a, int i, int n, int v) where P : struct, IPixel
    {
        for (; n > 0; n--, i += P.Size) P.Set(a, i, v);
    }

    /// <summary>check_intra_mode and the prediction.</summary>
    private void PredictIntra<P, S>(int plane, int mode, byte[] buf, int d, int stride, int x, int y, int w) where P : struct, IPixel where S : struct, IVp9Size
    {
        bool haveTop = (_row | y) != 0, haveLeft = x > 0 || _col > _tileColStart;
        mode = ModeConversion[mode * 4 + 2 * B(haveLeft) + B(haveTop)];
        int needs = Needs[mode], size = 1 << S.Log2;
        var top = buf;
        int t = d - stride;
        if ((needs & NeedsTop) != 0)
        {
            int ssH = plane == 0 ? 0 : _h.SsH;
            // the row above the superblock is taken from before the loop filter
            if (y == 0 && (_row & 7) == 0) (top, t) = (_intraPred[plane], ((_col * 8 >> ssH) + x * 4) * P.Size);
            int have = ((_cols - _col << 1 - ssH) - x) * 4;
            bool wantRight = size == 4 && (needs & NeedsTopRight) != 0, haveRight = x < w - 1;
            if (!haveTop || (needs & NeedsTopLeft) != 0 && !haveLeft || wantRight && !haveRight || size + (wantRight ? 4 : 0) > have)
            {
                MakeTop<P>(top, t, size, have, needs, haveTop, haveLeft, haveRight, wantRight);
                (top, t) = (_topEdge, TopOrigin);
            }
        }
        var left = _leftEdge;
        if ((needs & NeedsLeft) != 0)
        {
            int have = ((_rows - _row << 1 - (plane == 0 ? 0 : _h.SsV)) - y) * 4;
            if (haveLeft && size <= have) Vp9Intra.LoadLeft<P, S>(left, buf, d - P.Size, stride, (needs & InvertLeft) != 0);
            else MakeLeft<P>(buf, d - P.Size, stride, size, have, needs, haveLeft);
        }
        _intra.Predict<P, S>(mode, buf, d, stride, left, top, t);
    }

    /// <summary>The top edge where a part of it does not exist.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void MakeTop<P>(byte[] src, int s, int size, int have, int needs, bool haveTop, bool haveLeft, bool haveRight, bool wantRight) where P : struct, IPixel
    {
        var top = _topEdge;
        int t = TopOrigin, mid = 128 << (P.Depth - 8);
        if (haveTop)
        {
            int n = Math.Min(size, have);
            src.AsSpan(s, n * P.Size).CopyTo(top.AsSpan(t));
            if (n < size) FillSamples<P>(top, t + n * P.Size, size - n, P.Get(top, t + (n - 1) * P.Size));
        }
        else FillSamples<P>(top, t, size, mid - 1);
        if ((needs & NeedsTopLeft) != 0) P.Set(top, t - P.Size, haveLeft && haveTop ? P.Get(src, s - P.Size) : haveTop ? mid + 1 : mid - 1);
        if (wantRight)
        {
            if (haveTop && haveRight && size + 4 <= have) src.AsSpan(s + 4 * P.Size, 4 * P.Size).CopyTo(top.AsSpan(t + 4 * P.Size));
            else FillSamples<P>(top, t + 4 * P.Size, 4, P.Get(top, t + 3 * P.Size));
        }
    }

    /// <summary>The left edge where a part of it does not exist.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void MakeLeft<P>(byte[] buf, int s, int stride, int size, int have, int needs, bool haveLeft) where P : struct, IPixel
    {
        var left = _leftEdge;
        int n = Math.Min(size, have);
        if (!haveLeft) FillSamples<P>(left, 0, size, (128 << (P.Depth - 8)) + 1);
        else if ((needs & InvertLeft) != 0)
        {
            for (int i = 0; i < n; i++, s += stride) P.Set(left, i * P.Size, P.Get(buf, s));
            if (n < size) FillSamples<P>(left, n * P.Size, size - n, P.Get(left, (n - 1) * P.Size));
        }
        else
        {
            for (int i = size - 1; i >= size - n; i--, s += stride) P.Set(left, i * P.Size, P.Get(buf, s));
            if (n < size) FillSamples<P>(left, 0, size - n, P.Get(left, (size - n) * P.Size));
        }
    }

    // --- inter ---

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int RoundedDiv(int a, int shift) => (a >= 0 ? a + (1 << shift - 1) : a - (1 << shift - 1)) / (1 << shift);

    private int Average2(int i, int a, int b)
    {
        int u = _mv[2 * a + i], v = _mv[2 * b + i];
        return PackMv(RoundedDiv((short)u + (short)v, 1), RoundedDiv((u >> 16) + (v >> 16), 1));
    }

    private int Average4(int i)
    {
        int a = _mv[i], b = _mv[2 + i], c = _mv[4 + i], d = _mv[6 + i];
        return PackMv(RoundedDiv((short)a + (short)b + (short)c + (short)d, 2), RoundedDiv((a >> 16) + (b >> 16) + (c >> 16) + (d >> 16), 2));
    }

    /// <summary>inter_pred for one of the references.</summary>
    private void InterPred<P, S>(int rf, int i) where P : struct, IPixel where S : struct, IVp9Store
    {
        int ssH = _h.SsH, ssV = _h.SsV;
        if (_bs <= Bs8x8)
        {
            int w = _w4 * 8, h = _h4 * 8;
            Mc<P, S>(rf, 0, 0, 0, _mv[i], w, h, w, h);
            McUv<P, S>(rf, 0, 0, _mv[i], w >> ssH, h >> ssV, w >> ssH, h >> ssV);
            return;
        }
        int m0 = _mv[i], m1 = _mv[2 + i], m2 = _mv[4 + i], m3 = _mv[6 + i];
        bool scaled = _scaleX[_ref0] != 0 || _comp && _scaleX[_ref1] != 0;
        if (_bs == Bs8x4 && !scaled)
        {
            Mc<P, S>(rf, 0, 0, 0, m0, 8, 4, 8, 4);
            Mc<P, S>(rf, 0, 0, 4, m2, 8, 4, 8, 4);
            int w = 8 >> ssH;
            if (ssV != 0) McUv<P, S>(rf, 0, 0, Average2(i, 0, 2), w, 4, w, 4);
            else
            {
                McUv<P, S>(rf, 0, 0, m0, w, 4, w, 4);
                // libvpx uses the wrong block for the lower half of 4:2:2
                McUv<P, S>(rf, 0, 4, ssH == 0 ? m2 : Average2(i, 0, 2), w, 4, w, 4);
            }
            return;
        }
        if (_bs == Bs4x8 && !scaled)
        {
            Mc<P, S>(rf, 0, 0, 0, m0, 4, 8, 4, 8);
            Mc<P, S>(rf, 0, 4, 0, m1, 4, 8, 4, 8);
            int h = 8 >> ssV;
            if (ssH != 0) McUv<P, S>(rf, 0, 0, Average2(i, 0, 1), 4, h, 4, h);
            else
            {
                McUv<P, S>(rf, 0, 0, m0, 4, h, 4, h);
                McUv<P, S>(rf, 4, 0, m1, 4, h, 4, h);
            }
            return;
        }
        Mc<P, S>(rf, 0, 0, 0, m0, 4, 4, 8, 8);
        Mc<P, S>(rf, 0, 4, 0, m1, 4, 4, 8, 8);
        Mc<P, S>(rf, 0, 0, 4, m2, 4, 4, 8, 8);
        Mc<P, S>(rf, 0, 4, 4, m3, 4, 4, 8, 8);
        if (ssV != 0)
        {
            if (ssH != 0) McUv<P, S>(rf, 0, 0, Average4(i), 4, 4, 4, 4);
            else
            {
                McUv<P, S>(rf, 0, 0, Average2(i, 0, 2), 4, 4, 8, 4);
                McUv<P, S>(rf, 4, 0, Average2(i, 1, 3), 4, 4, 8, 4);
            }
        }
        else if (ssH != 0)
        {
            McUv<P, S>(rf, 0, 0, Average2(i, 0, 1), 4, 4, 4, 8);
            // the wrong block index of libvpx for 4:2:2 again
            McUv<P, S>(rf, 0, 4, Average2(i, 1, 2), 4, 4, 4, 8);
        }
        else
        {
            McUv<P, S>(rf, 0, 0, m0, 4, 4, 8, 8);
            McUv<P, S>(rf, 4, 0, m1, 4, 4, 8, 8);
            McUv<P, S>(rf, 0, 4, m2, 4, 4, 8, 8);
            McUv<P, S>(rf, 4, 4, m3, 4, 4, 8, 8);
        }
    }

    private void McUv<P, S>(int rf, int px, int py, int mv, int bw, int bh, int pw, int ph) where P : struct, IPixel where S : struct, IVp9Store
    {
        Mc<P, S>(rf, 1, px, py, mv, bw, bh, pw, ph);
        Mc<P, S>(rf, 2, px, py, mv, bw, bh, pw, ph);
    }

    /// <summary>mc_luma_unscaled, mc_chroma_unscaled.</summary>
    /// <param name="px">Position inside of the block.</param>
    /// <param name="pw">Size of the block that this one is a part of.</param>
    private void Mc<P, S>(int rf, int plane, int px, int py, int mv, int bw, int bh, int pw, int ph) where P : struct, IPixel where S : struct, IVp9Store
    {
        int ssH = plane == 0 ? 0 : _h.SsH, ssV = plane == 0 ? 0 : _h.SsV;
        int x = (_col * 8 >> ssH) + px, y = (_row * 8 >> ssV) + py;
        int d = _origin[plane] + y * _stride[plane] + x * P.Size;
        ref var r = ref _refPlane[rf * 3 + plane];
        if (_scaleX[rf] != 0)
        {
            McScaled<P, S>(rf, in r, _buf[plane], d, _stride[plane], x, y, ssH, ssV, px, py, mv, bw, bh, pw, ph);
            return;
        }
        // sixteenths of a sample
        int mx = (short)mv << 1 - ssH, my = (mv >> 16) << 1 - ssV;
        x += mx >> 4;
        y += my >> 4;
        mx &= 15;
        my &= 15;
        if (_awaited is not null) AwaitReference(rf, y + bh + 5, ssV);
        var src = r.Buf;
        int s = r.Origin + y * r.Stride + x * P.Size, stride = r.Stride;
        int hx = mx != 0 ? 1 : 0, hy = my != 0 ? 1 : 0;
        if (x < hx * 3 || y < hy * 3 || x + hx * 4 > r.W - bw || y + hy * 5 > r.H - bh)
        {
            if (P.Size == 1 && Ssse3.IsSupported) CopyClamped(_emu, 64, src, r.Origin, stride, bw + hx * 7, bh + hy * 7, x - hx * 3, y - hy * 3, r.W, r.H);
            else EmulatedEdge.Copy(_emu, 64, EmuStride, src, r.Origin, stride, bw + hx * 7, bh + hy * 7, x - hx * 3, y - hy * 3, r.W, r.H, P.Size);
            src = _emu;
            stride = EmuStride;
            s = 64 + hy * 3 * EmuStride + hx * 3 * P.Size;
        }
        _mc.Predict<P, S>(_buf[plane], d, _stride[plane], src, s, stride, bw, bh, _filter, mx, my);
    }

    /// <summary>
    /// ff_emulated_edge_mc for 8 bit samples: a byte shuffle repeats the border samples. The vectors start where the prediction loads its own, so that these need not
    /// wait for several stores. Up to 15 bytes behind each row are overwritten.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CopyClamped(byte[] dst, int o, byte[] src, int origin, int stride, int blockW, int blockH, int x, int y, int w, int h)
    {
        for (int j = 0, step = blockW <= 24 ? 8 : 16; j == 0 || j + 16 - step < blockW; j += step)
        {
            int first = Math.Clamp(x + j, 0, w - 1), s = origin + first;
            var order = Vector128.Min(Vector128.SubtractSaturate(Vector128.Create((byte)0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15), Vector128.Create((byte)Math.Clamp(-(x + j), 0, 255))),
                Vector128.Create((byte)Math.Min(w - 1 - first, 15)));
            for (int i = 0, d = o + j; i < blockH; i++, d += EmuStride)
                Simd.Store16(dst, d, Ssse3.Shuffle(Simd.Load16(src, s + Math.Clamp(y + i, 0, h - 1) * stride), order));
        }
    }

    /// <summary>mc_luma_scaled, mc_chroma_scaled.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void McScaled<P, S>(int rf, in RefPlane r, byte[] dst, int d, int ds, int x, int y, int ssH, int ssV, int px, int py, int mv, int bw, int bh, int pw, int ph)
        where P : struct, IPixel where S : struct, IVp9Store
    {
        int mx = ScaledPosition((short)mv, x, px, pw, _cols, _scaleX[rf], ssH), my = ScaledPosition(mv >> 16, y, py, ph, _rows, _scaleY[rf], ssV);
        int stepX = _stepX[rf], stepY = _stepY[rf];
        x = mx >> 4;
        y = my >> 4;
        mx &= 15;
        my &= 15;
        int lastX = (bw - 1) * stepX + mx >> 4, lastY = (bh - 1) * stepY + my >> 4;
        if (_awaited is not null) AwaitReference(rf, y + lastY + 6, ssV);
        var src = r.Buf;
        int s = r.Origin + y * r.Stride + x * P.Size, stride = r.Stride;
        if (x < 3 || y < 3 || x + 4 >= r.W - lastX || y + 5 >= r.H - lastY)
        {
            EmulatedEdge.Copy(_emu, 64, EmuStride, src, r.Origin, stride, lastX + 8, lastY + 8, x - 3, y - 3, r.W, r.H, P.Size);
            src = _emu;
            stride = EmuStride;
            s = 64 + 3 * EmuStride + 3 * P.Size;
        }
        _mc.Scaled<P, S>(dst, d, ds, src, s, stride, bw, bh, _filter, mx, my, stepX, stepY);
    }

    /// <summary>
    /// Position in the reference in sixteenths. libvpx scales vector and position separately, and chroma positions differently
    /// (https://code.google.com/p/webm/issues/detail?id=820); the rounding errors are part of the format now.
    /// </summary>
    private static int ScaledPosition(int mv, int pos, int offset, int size, int blocks, int scale, int ss)
    {
        if (ss != 0)
        {
            mv = (short)Math.Clamp(mv, -(pos + size - offset + 4) * 16, (blocks * 4 - pos + offset + 3) * 16);
            return Scale(mv, scale) + (Scale(pos * 16, scale) & ~15) + (Scale(pos * 32, scale) & 15);
        }
        mv = (short)Math.Clamp(mv, -(pos + size - offset + 4) * 8, (blocks * 8 - pos + offset + 3) * 8);
        return Scale(mv * 2, scale) + Scale(pos * 16, scale);
    }

    private static int Scale(int n, int scale) => (int)((long)n * scale >> 14);
}
