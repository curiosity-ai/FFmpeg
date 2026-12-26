// Port of decode_mode in libavcodec/vp9block.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Codec.Dsp;

namespace SharpFF.Codec.Vpx;

internal sealed partial class Vp9Decoder
{
    private const int PartitionNone = 0, PartitionH = 1, PartitionV = 2, PartitionSplit = 3;
    private const int NearestMv = 10, NearMv = 11, ZeroMv = 12, NewMv = 13;
    /// <summary>Block sizes: 3 * level + partition.</summary>
    private const int Bs8x8 = 9, Bs8x4 = 10, Bs4x8 = 11, Bs4x4 = 12;

    private static ReadOnlySpan<byte> LeftPartitionCtx => [0x0, 0x8, 0x0, 0x8, 0xc, 0x8, 0xc, 0xe, 0xc, 0xe, 0xf, 0xe, 0xf];
    private static ReadOnlySpan<byte> AbovePartitionCtx => [0x0, 0x0, 0x8, 0x8, 0x8, 0xc, 0xc, 0xc, 0xe, 0xe, 0xe, 0xf, 0xf];
    private static ReadOnlySpan<byte> MaxTx => [3, 3, 3, 3, 2, 2, 2, 1, 1, 1, 0, 0, 0];
    private static ReadOnlySpan<byte> SizeGroup => [3, 3, 3, 3, 2, 2, 2, 1, 1, 1];
    /// <summary>[above mode class][left mode class] for intra, nearest/near, zero, new.</summary>
    private static ReadOnlySpan<byte> InterModeCtx =>
    [
        6, 5, 5, 5,
        5, 2, 1, 3,
        5, 1, 0, 3,
        5, 3, 3, 4,
    ];
    private static ReadOnlySpan<byte> InterModeClass => [0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 2, 3, 0, 0];

    // the current block
    private int _bs, _w4, _h4, _row, _col;  // sizes and positions in 8 sample units
    private int _tx, _uvTx, _segId, _ref0, _ref1, _uvMode, _filter;
    private bool _isIntra, _comp, _skip;
    private readonly byte[] _mode = new byte[4];
    /// <summary>[4x4 block 4][2].</summary>
    private readonly int[] _mv = new int[8];

    // bit positions of the contexts in _aboveCtx and _leftCtx
    private const int CtxPartition = 0, CtxSkip = 8, CtxTx = 16, CtxIntra = 24, CtxComp = 32, CtxRef = 40, CtxMode = 48, CtxFilter = 56;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Get(ulong ctx, int field) => (byte)(ctx >> field);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Is(ulong ctx, int field) => (byte)(ctx >> field) != 0;

    /// <summary>Sets 1, 2, 4 or 8 entries.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FillCtx(ulong[] a, int i, int n, ulong v)
    {
        if (n == 1) a[i] = v;
        else if (n == 2) Vector128.Create(v).CopyTo(new Span<ulong>(a, i, 2));
        else
        {
            var r = Vector256.Create(v);
            r.CopyTo(new Span<ulong>(a, i, 4));
            if (n == 8) r.CopyTo(new Span<ulong>(a, i + 4, 4));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int B(bool b) => b ? 1 : 0;

    private int ReadSegmentId(ref VpxRac c, int row, int col, int w4, int h4)
    {
        var h = _h;
        if (!h.SegEnabled) return 0;
        int id, row7 = row & 7;
        if (_intraFrame) id = h.SegUpdateMap ? c.Tree(Vp9Tables.SegmentationTree, h.SegProb) : 0;
        else if (!h.SegUpdateMap || h.SegTemporal && c.GetBranchy(h.SegPredProb[_aboveSegPred[col] + _leftSegPred[row7]]))
        {
            id = 0;
            if (!h.ErrorRes && _refSegMap is not null)
            {
                id = 8;
                for (int y = 0; y < h4; y++)
                    foreach (byte v in _refSegMap.SegMap.AsSpan((y + row) * 8 * _sbCols + col, w4)) id = Math.Min(id, v);
            }
            Simd.Fill(_aboveSegPred.AsSpan(col, w4), 1);
            Simd.Fill(_leftSegPred.AsSpan(row7, h4), 1);
        }
        else
        {
            id = c.Tree(Vp9Tables.SegmentationTree, h.SegProb);
            _aboveSegPred.AsSpan(col, w4).Clear();
            _leftSegPred.AsSpan(row7, h4).Clear();
        }
        if (h.SegUpdateMap || _intraFrame)
            for (int y = 0; y < _h4; y++) Simd.Fill(_cur!.SegMap.AsSpan((row + y) * 8 * _sbCols + col, _w4), (byte)id);
        return id;
    }

    private int ReadTxSize(ref VpxRac c, ulong a, ulong l, bool haveA, bool haveL)
    {
        int max = MaxTx[_bs];
        if (!(_isIntra || !_skip) || _h.TxfmMode != TxSwitchable) return Math.Min(max, _h.TxfmMode);
        int ctx;
        if (haveA)
            ctx = haveL
                ? B((Is(a, CtxSkip) ? max : Get(a, CtxTx)) + (Is(l, CtxSkip) ? max : Get(l, CtxTx)) > max)
                : B(Is(a, CtxSkip) || Get(a, CtxTx) * 2 > max);
        else ctx = B(!haveL || Is(l, CtxSkip) || Get(l, CtxTx) * 2 > max);
        if (max == 0) return 0;
        int p = max == 3 ? Vp9Tables.Tx32p + 3 * ctx : max == 2 ? Vp9Tables.Tx16p + 2 * ctx : Vp9Tables.Tx8p + ctx;
        int tx = 0;
        while (tx < max && c.Get(_prob[p + tx]) != 0) tx++;
        _counts[(max == 3 ? Vp9Tables.CTx32p + 4 * ctx : max == 2 ? Vp9Tables.CTx16p + 3 * ctx : Vp9Tables.CTx8p + 2 * ctx) + tx]++;
        return tx;
    }

    /// <summary>Intra modes of key frames and intra only frames, coded with the neighbouring modes as context.</summary>
    private void ReadKeyframeModes(ref VpxRac c, int row7, int col)
    {
        var a = _aboveMode.AsSpan(col * 2);
        var l = _leftMode.AsSpan(row7 * 2);
        var m = _mode;
        if (_bs > Bs8x8)
        {
            m[0] = a[0] = KfMode(ref c, a[0], l[0]);
            if (_bs != Bs8x4) m[1] = KfMode(ref c, a[1], m[0]); else m[1] = m[0];
            l[0] = a[1] = m[1];
            if (_bs != Bs4x8)
            {
                m[2] = a[0] = KfMode(ref c, a[0], l[1]);
                if (_bs != Bs8x4) m[3] = KfMode(ref c, a[1], m[2]); else m[3] = m[2];
            }
            else
            {
                m[2] = m[0];
                m[3] = m[1];
            }
            l[1] = a[1] = m[3];
        }
        else
        {
            byte v = KfMode(ref c, a[0], l[0]);
            Simd.Fill(m.AsSpan(), v);
            Simd.Fill(a[..(2 * _w4)], v);
            Simd.Fill(l[..(2 * _h4)], v);
        }
        _uvMode = c.Tree(Vp9Tables.IntraModeTree, Vp9Tables.DefaultKfUvmodeProbs.Slice(m[3] * 9, 9));
    }

    private static byte KfMode(ref VpxRac c, int above, int left) =>
        (byte)c.Tree(Vp9Tables.IntraModeTree, Vp9Tables.DefaultKfYmodeProbs.Slice((above * 10 + left) * 9, 9));

    private byte ReadYMode(ref VpxRac c, int group)
    {
        int m = c.Tree(Vp9Tables.IntraModeTree, _prob.AsSpan(Vp9Tables.YMode + group * 9, 9));
        _counts[Vp9Tables.CYMode + group * 10 + m]++;
        return (byte)m;
    }

    private void ReadIntraModes(ref VpxRac c)
    {
        var m = _mode;
        if (_bs > Bs8x8)
        {
            m[0] = ReadYMode(ref c, 0);
            m[1] = _bs != Bs8x4 ? ReadYMode(ref c, 0) : m[0];
            if (_bs != Bs4x8)
            {
                m[2] = ReadYMode(ref c, 0);
                m[3] = _bs != Bs8x4 ? ReadYMode(ref c, 0) : m[2];
            }
            else (m[2], m[3]) = (m[0], m[1]);
        }
        else Simd.Fill(m.AsSpan(), ReadYMode(ref c, SizeGroup[_bs]));
        _uvMode = c.Tree(Vp9Tables.IntraModeTree, _prob.AsSpan(Vp9Tables.UvMode + m[3] * 9, 9));
        _counts[Vp9Tables.CUvMode + m[3] * 10 + _uvMode]++;
    }

    private int CompCtx(ulong a, ulong l, bool haveA, bool haveL)
    {
        int fix = _h.FixCompRef;
        bool aComp = Is(a, CtxComp), lComp = Is(l, CtxComp), aIntra = Is(a, CtxIntra), lIntra = Is(l, CtxIntra);
        bool aFix = Get(a, CtxRef) == fix, lFix = Get(l, CtxRef) == fix;
        if (haveA && haveL)
            return aComp && lComp ? 4 : aComp ? 2 + B(lIntra || lFix) : lComp ? 2 + B(aIntra || aFix) : B(!aIntra && aFix) ^ B(!lIntra && lFix);
        if (haveA) return aComp ? 3 : B(!aIntra && aFix);
        if (haveL) return lComp ? 3 : B(!lIntra && lFix);
        return 1;
    }

    private int CompRefCtx(ulong a, ulong l, bool haveA, bool haveL)
    {
        int fix = _h.FixCompRef, var0 = _h.VarCompRef0, var1 = _h.VarCompRef1;
        bool aComp = Is(a, CtxComp), lComp = Is(l, CtxComp), aIntra = Is(a, CtxIntra), lIntra = Is(l, CtxIntra);
        int refA = Get(a, CtxRef), refL = Get(l, CtxRef);
        if (haveA && haveL)
        {
            if (aIntra) return lIntra ? 2 : 1 + 2 * B(refL != var1);
            if (lIntra) return 1 + 2 * B(refA != var1);
            if (refL == refA && refA == var1) return 0;
            if (!lComp && !aComp)
                return refA == fix && refL == var0 || refL == fix && refA == var0 ? 4 : refA == refL ? 3 : 1;
            if (!lComp) return refA == var1 && refL != var1 ? 1 : refL == var1 && refA != var1 ? 2 : 4;
            if (!aComp) return refL == var1 && refA != var1 ? 1 : refA == var1 && refL != var1 ? 2 : 4;
            return refL == refA ? 4 : 2;
        }
        if (haveA) return aIntra ? 2 : (aComp ? 4 : 3) * B(refA != var1);
        if (haveL) return lIntra ? 2 : (lComp ? 4 : 3) * B(refL != var1);
        return 2;
    }

    private int SingleRefCtx0(ulong a, ulong l, bool haveA, bool haveL)
    {
        bool aComp = Is(a, CtxComp), lComp = Is(l, CtxComp);
        bool a0 = Get(a, CtxRef) == 0, l0 = Get(l, CtxRef) == 0, fix0 = _h.FixCompRef == 0;
        bool interA = haveA && !Is(a, CtxIntra), interL = haveL && !Is(l, CtxIntra);
        if (interA && interL)
        {
            if (lComp) return aComp ? 1 + B(fix0 || l0 || a0) : 3 * B(a0) + B(fix0 || l0);
            return aComp ? 3 * B(l0) + B(fix0 || a0) : 2 * B(l0) + 2 * B(a0);
        }
        if (interA) return aComp ? 1 + B(fix0 || a0) : 4 * B(a0);
        if (interL) return lComp ? 1 + B(fix0 || l0) : 4 * B(l0);
        return 2;
    }

    private int SingleRefCtx1(ulong a, ulong l, bool haveA, bool haveL)
    {
        bool aComp = Is(a, CtxComp), lComp = Is(l, CtxComp), aIntra = Is(a, CtxIntra), lIntra = Is(l, CtxIntra);
        int refA = Get(a, CtxRef), refL = Get(l, CtxRef);
        bool fix1 = _h.FixCompRef == 1, a1 = refA == 1, l1 = refL == 1;
        if (haveA && haveL)
        {
            if (lIntra) return aIntra ? 2 : aComp ? 1 + 2 * B(fix1 || a1) : refA == 0 ? 3 : 4 * B(a1);
            if (aIntra) return lComp ? 1 + 2 * B(fix1 || l1) : refL == 0 ? 3 : 4 * B(l1);
            if (aComp)
            {
                if (lComp) return refL == refA ? 3 * B(fix1 || l1) : 2;
                return refL == 0 ? 1 + 2 * B(fix1 || a1) : 3 * B(l1) + B(fix1 || a1);
            }
            if (lComp) return refA == 0 ? 1 + 2 * B(fix1 || l1) : 3 * B(a1) + B(fix1 || l1);
            if (refA == 0) return refL == 0 ? 3 : 4 * B(l1);
            return refL == 0 ? 4 * B(a1) : 2 * B(l1) + 2 * B(a1);
        }
        if (haveA) return aIntra || !aComp && refA == 0 ? 2 : aComp ? 3 * B(fix1 || a1) : 4 * B(a1);
        if (haveL) return lIntra || !lComp && refL == 0 ? 2 : lComp ? 3 * B(fix1 || l1) : 4 * B(l1);
        return 2;
    }

    private void ReadReferences(ref VpxRac c, ulong a, ulong l, bool haveA, bool haveL)
    {
        var h = _h;
        ref var seg = ref h.Seg[_segId];
        _ref1 = -1;
        if (h.SegEnabled && seg.RefEnabled)
        {
            _comp = false;
            _ref0 = seg.RefVal - 1;
            return;
        }
        if (h.CompPredMode != PredSwitchable) _comp = h.CompPredMode == PredCompRef;
        else
        {
            int ctx = CompCtx(a, l, haveA, haveL), bit = c.Get(_prob[Vp9Tables.Comp + ctx]);
            _counts[Vp9Tables.CComp + 2 * ctx + bit]++;
            _comp = bit != 0;
        }
        if (_comp)
        {
            int ctx = CompRefCtx(a, l, haveA, haveL), bit = c.Get(_prob[Vp9Tables.CompRef + ctx]);
            _counts[Vp9Tables.CCompRef + 2 * ctx + bit]++;
            int var = bit != 0 ? h.VarCompRef1 : h.VarCompRef0;
            (_ref0, _ref1) = h.SignBias[h.FixCompRef] ? (var, h.FixCompRef) : (h.FixCompRef, var);
            return;
        }
        int c0 = SingleRefCtx0(a, l, haveA, haveL), b0 = c.Get(_prob[Vp9Tables.SingleRef + 2 * c0]);
        _counts[Vp9Tables.CSingleRef + 4 * c0 + b0]++;
        if (b0 == 0)
        {
            _ref0 = 0;
            return;
        }
        c0 = SingleRefCtx1(a, l, haveA, haveL);
        b0 = c.Get(_prob[Vp9Tables.SingleRef + 2 * c0 + 1]);
        _counts[Vp9Tables.CSingleRef + 4 * c0 + 2 + b0]++;
        _ref0 = 1 + b0;
    }

    private byte ReadInterMode(ref VpxRac c, int ctx)
    {
        int m = c.Tree(Vp9Tables.InterModeTree, _prob.AsSpan(Vp9Tables.MvMode + 3 * ctx, 3));
        _counts[Vp9Tables.CMvMode + 4 * ctx + m - 10]++;
        return (byte)m;
    }

    private int InterCtx(int above, int left) => InterModeCtx[InterModeClass[above & 15] * 4 + InterModeClass[left & 15]];

    /// <summary>Modes and vectors of an inter block; returns the coded filter index.</summary>
    private int ReadInterModes(ref VpxRac c, int row7, int col, ulong a, ulong l, bool haveA, bool haveL)
    {
        var h = _h;
        var m = _mode;
        ReadReferences(ref c, a, l, haveA, haveL);
        if (_bs <= Bs8x8)
        {
            byte mode = ZeroMv;
            if (!(h.SegEnabled && h.Seg[_segId].SkipEnabled))
            {
                int off = _bs == 0 ? 3 : _bs == 3 ? 1 : 0;
                mode = ReadInterMode(ref c, InterCtx(Get(_aboveCtx[col + off], CtxMode), Get(_leftCtx[row7 + off], CtxMode)));
            }
            Simd.Fill(m.AsSpan(), mode);
        }

        int filterId = 0;
        if (h.FilterMode == FilterSwitchable)
        {
            bool interA = haveA && Get(a, CtxMode) >= NearestMv, interL = haveL && Get(l, CtxMode) >= NearestMv;
            int ctx = interA && interL ? Get(a, CtxFilter) == Get(l, CtxFilter) ? Get(l, CtxFilter) : 3 : interA ? Get(a, CtxFilter) : interL ? Get(l, CtxFilter) : 3;
            filterId = c.Tree(Vp9Tables.FilterTree, _prob.AsSpan(Vp9Tables.Filter + 2 * ctx, 2));
            _counts[Vp9Tables.CFilter + 3 * ctx + filterId]++;
            _filter = Vp9Tables.FilterLut[filterId];
        }
        else _filter = h.FilterMode;

        var mv = _mv;
        if (_bs > Bs8x8)
        {
            int ctx = InterCtx(Get(a, CtxMode), Get(l, CtxMode));
            m[0] = ReadInterMode(ref c, ctx);
            FillMv(ref c, 0, m[0], 0);
            if (_bs != Bs8x4)
            {
                m[1] = ReadInterMode(ref c, ctx);
                FillMv(ref c, 1, m[1], 1);
            }
            else
            {
                m[1] = m[0];
                (mv[2], mv[3]) = (mv[0], mv[1]);
            }
            if (_bs != Bs4x8)
            {
                m[2] = ReadInterMode(ref c, ctx);
                FillMv(ref c, 2, m[2], 2);
                if (_bs != Bs8x4)
                {
                    m[3] = ReadInterMode(ref c, ctx);
                    FillMv(ref c, 3, m[3], 3);
                }
                else
                {
                    m[3] = m[2];
                    (mv[6], mv[7]) = (mv[4], mv[5]);
                }
            }
            else
            {
                (m[2], m[3]) = (m[0], m[1]);
                (mv[4], mv[5], mv[6], mv[7]) = (mv[0], mv[1], mv[2], mv[3]);
            }
        }
        else
        {
            FillMv(ref c, 0, m[0], -1);
            (mv[2], mv[3], mv[4], mv[5], mv[6], mv[7]) = (mv[0], mv[1], mv[0], mv[1], mv[0], mv[1]);
        }
        return filterId;
    }

    /// <summary>decode_mode.</summary>
    private void DecodeMode(ref VpxRac c, int row, int col)
    {
        int row7 = row & 7, w4 = Math.Min(_cols - col, _w4), h4 = Math.Min(_rows - row, _h4);
        bool haveA = row > 0, haveL = col > _tileColStart;
        var h = _h;
        ulong a = _aboveCtx[col], l = _leftCtx[row7];
        _segId = ReadSegmentId(ref c, row, col, w4, h4);
        ref var seg = ref h.Seg[_segId];
        _skip = h.SegEnabled && seg.SkipEnabled;
        if (!_skip)
        {
            int ctx = Get(l, CtxSkip) + Get(a, CtxSkip), bit = c.Get(_prob[Vp9Tables.Skip + ctx]);
            _counts[Vp9Tables.CSkip + 2 * ctx + bit]++;
            _skip = bit != 0;
        }

        if (_intraFrame) _isIntra = true;
        else if (h.SegEnabled && seg.RefEnabled) _isIntra = seg.RefVal == 0;
        else
        {
            int ctx;
            if (haveA && haveL)
            {
                ctx = Get(a, CtxIntra) + Get(l, CtxIntra);
                if (ctx == 2) ctx = 3;
            }
            else ctx = haveA ? 2 * Get(a, CtxIntra) : haveL ? 2 * Get(l, CtxIntra) : 0;
            int bit = c.Get(_prob[Vp9Tables.Intra + ctx]);
            _counts[Vp9Tables.CIntra + 2 * ctx + bit]++;
            _isIntra = bit == 0;
        }

        _tx = ReadTxSize(ref c, a, l, haveA, haveL);
        int filterId = 0;
        if (_isIntra) _comp = false;
        if (_intraFrame) ReadKeyframeModes(ref c, row7, col);
        else if (_isIntra) ReadIntraModes(ref c);
        else filterId = ReadInterModes(ref c, row7, col, a, l, haveA, haveL);

        // contexts
        ulong ctxs = (ulong)B(_skip) << CtxSkip | (ulong)_tx << CtxTx;
        if (!_intraFrame)
        {
            ctxs |= (ulong)B(_isIntra) << CtxIntra | (ulong)B(_comp) << CtxComp | (ulong)_mode[3] << CtxMode;
            // the fields that are not set are not read for such blocks
            if (!_isIntra) ctxs |= (ulong)(_comp && h.SignBias[h.VarCompRef0] ? _ref1 : _ref0) << CtxRef | (ulong)filterId << CtxFilter;
            var above = _aboveMv.AsSpan(col * 4, w4 * 4);
            var left = _leftMv.AsSpan(row7 * 4, h4 * 4);
            var mv = _mv.AsSpan(0, 8);
            if (_bs > Bs8x8)
            {
                mv.Slice(2, 2).CopyTo(left);
                mv.Slice(6, 2).CopyTo(left[2..]);
                mv.Slice(4, 4).CopyTo(above);
            }
            else
            {
                var v = Vector128.Create((ulong)(uint)mv[7] << 32 | (uint)mv[6]).AsInt32();
                for (; above.Length >= 4; above = above[4..]) v.CopyTo(above);
                for (; left.Length >= 4; left = left[4..]) v.CopyTo(left);
            }
        }
        FillCtx(_aboveCtx, col, _w4, ctxs | (ulong)AbovePartitionCtx[_bs] << CtxPartition);
        FillCtx(_leftCtx, row7, _h4, ctxs | (ulong)LeftPartitionCtx[_bs] << CtxPartition);

        // only the fields that C writes: the vectors of intra blocks keep their cleared value
        MvRef r = default;
        r.Ref0 = r.Ref1 = -1;
        if (!_isIntra)
        {
            r.Ref0 = (sbyte)_ref0;
            r.Mv0 = _mv[6];
            if (_comp) (r.Ref1, r.Mv1) = ((sbyte)_ref1, _mv[7]);
        }
        for (int y = 0; y < h4; y++) _cur!.Mv.AsSpan((row + y) * _sbCols * 8 + col, w4).Fill(r);
    }
}
