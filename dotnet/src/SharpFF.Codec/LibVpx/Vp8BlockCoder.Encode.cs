// Port of libvpx vp8/encoder/{encodemb,encodeintra,tokenize}.c, vp8/common/{reconinter,reconintra,invtrans}.c (BSD-3-Clause; Copyright (c) 2010 The WebM project authors).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using SharpFF.Codec.Vpx;
using static SharpFF.Codec.LibVpx.Vp8Const;
using static SharpFF.Codec.LibVpx.Vp8EncTables;

namespace SharpFF.Codec.LibVpx;

/// <summary>Prediction, transform, quantization and tokens.</summary>
internal sealed partial class Vp8BlockCoder
{
    /// <summary>vp8_dct_value_tokens: the token of a coefficient, with sign and extra bits from bit 16 on; 0 is at 2048.</summary>
    private static readonly uint[] s_valueTokens = MakeValueTokens();
    private readonly uint[] _valueTokens = s_valueTokens;

    private static uint[] MakeValueTokens()
    {
        ReadOnlySpan<int> first = [0, 1, 2, 3, 4, 5, 7, 11, 19, 35, 67];
        var t = new uint[4096];
        for (int v = -2048; v < 2048; v++)
        {
            int size = Math.Abs(v), k = first.Length - 1;
            while (first[k] > size) k--;
            t[v + 2048] = (uint)k | (uint)((size - first[k]) << 1 | (v < 0 ? 1 : 0)) << 16;
        }
        return t;
    }

    // --- inter prediction ---

    private void Interpolate(byte[] dst, int d, int ds, int s, int ss, int w, int h, Mv mv)
    {
        s += (mv.Row >> 3) * ss + (mv.Col >> 3);
        int x = mv.Col & 7, y = mv.Row & 7;
        if (_enc.BilinearPrediction) _mc.Bilinear(dst, d, ds, _pre.Data, s, ss, w, h, x, y);
        else _mc.Epel(dst, d, ds, _pre.Data, s, ss, w, h, x, y);
    }

    /// <summary>vp8_build_inter16x16_predictors_mby.</summary>
    private void PredictLuma(byte[] dst, int d, int ds) => Interpolate(dst, d, ds, _preY, _pre.YStride, 16, 16, _mi.Mv);

    /// <summary>The vector of the chroma planes.</summary>
    private Mv ChromaMv(Mv mv)
    {
        int row = mv.Row, col = mv.Col, mask = _enc.FullPixel ? ~7 : ~0;
        row = (row + (1 | row >> 31)) / 2 & mask;
        col = (col + (1 | col >> 31)) / 2 & mask;
        return new Mv(row, col);
    }

    /// <summary>vp8_build_inter16x16_predictors_mb. The encoder never sets need_to_clamp_mvs.</summary>
    private void PredictWhole(byte[] dst, int y, int u, int v, int stride, int uvStride)
    {
        PredictLuma(dst, y, stride);
        var mv = ChromaMv(_mi.Mv);
        if (2 * mv.Col < _edges.Left - (19 << 3) || 2 * mv.Col > _edges.Right + (18 << 3) || 2 * mv.Row < _edges.Top - (19 << 3) || 2 * mv.Row > _edges.Bottom + (18 << 3)) return;
        PredictChroma(dst, u, v, uvStride, mv);
    }

    private void PredictChroma(byte[] dst, int u, int v, int stride, Mv mv)
    {
        Interpolate(dst, u, stride, _preU, _pre.UvStride, 8, 8, mv);
        Interpolate(dst, v, stride, _preV, _pre.UvStride, 8, 8, mv);
    }

    /// <summary>build_4x4uvmvs: the average of four vectors.</summary>
    private Mv SplitChromaMv(ReadOnlySpan<Mv> mvs, int block)
    {
        int first = (block >> 1) * 8 + (block & 1) * 2, mask = _enc.FullPixel ? ~7 : ~0;
        int row = mvs[first].Row + mvs[first + 1].Row + mvs[first + 4].Row + mvs[first + 5].Row, col = mvs[first].Col + mvs[first + 1].Col + mvs[first + 4].Col + mvs[first + 5].Col;
        row += 4 + (row >> 31) * 8;
        col += 4 + (col >> 31) * 8;
        return new Mv(row / 8 & mask, col / 8 & mask);
    }

    private void PredictSplitChroma(byte[] dst, int u, int v, int stride, ReadOnlySpan<Mv> mvs)
    {
        for (int row = 0; row < 2; row++)
        {
            Mv a = SplitChromaMv(mvs, 2 * row), b = SplitChromaMv(mvs, 2 * row + 1);
            for (int plane = 0; plane < 2; plane++)
            {
                int d = (plane == 0 ? u : v) + 4 * row * stride, s = (plane == 0 ? _preU : _preV) + 4 * row * _pre.UvStride;
                if (a == b) Interpolate(dst, d, stride, s, _pre.UvStride, 8, 4, a);
                else
                {
                    Interpolate(dst, d, stride, s, _pre.UvStride, 4, 4, a);
                    Interpolate(dst, d + 4, stride, s + 4, _pre.UvStride, 4, 4, b);
                }
            }
        }
    }

    /// <summary>build_inter4x4_predictors_mb.</summary>
    private void PredictSplit(byte[] dst, int y, int u, int v, int stride, int uvStride)
    {
        ReadOnlySpan<Mv> mvs = _mi.BMvs;
        int ps = _pre.YStride;
        if (_mi.Partitioning < 3)
        {
            for (int i = 0; i < 4; i++)
            {
                int row = (i >> 1) * 8, col = (i & 1) * 8;
                Interpolate(dst, y + row * stride + col, stride, _preY + row * ps + col, ps, 8, 8, mvs[row + (col >> 2)]);
            }
        }
        else
            for (int i = 0; i < 16; i += 2)
            {
                int d = y + (i & 12) * stride + 4 * (i & 3), s = _preY + (i & 12) * ps + 4 * (i & 3);
                if (mvs[i] == mvs[i + 1]) Interpolate(dst, d, stride, s, ps, 8, 4, mvs[i]);
                else
                {
                    Interpolate(dst, d, stride, s, ps, 4, 4, mvs[i]);
                    Interpolate(dst, d + 4, stride, s + 4, ps, 4, 4, mvs[i + 1]);
                }
            }
        PredictSplitChroma(dst, u, v, uvStride, mvs);
    }

    // --- transform and quantizer ---

    private void SubtractLuma(byte[] pred, int o, int stride) => VpxDsp.Subtract(16, 16, _diff, 16, Mb, 0, 16, pred, o, stride);

    private void SubtractChroma(byte[] pred, int u, int v, int stride)
    {
        VpxDsp.Subtract(8, 8, _diff.AsSpan(256), 8, _src.Data, _srcU, _src.UvStride, pred, u, stride);
        VpxDsp.Subtract(8, 8, _diff.AsSpan(320), 8, _src.Data, _srcV, _src.UvStride, pred, v, stride);
    }

    private void TransformLuma()
    {
        for (int i = 0; i < 16; i += 2) Vp8Transform.Forward2(_diff.AsSpan((i & 12) * 16 + 4 * (i & 3)), 16, _coeff.AsSpan(16 * i));
    }

    private void TransformChroma()
    {
        for (int i = 16; i < 24; i += 2) Vp8Transform.Forward2(_diff.AsSpan(16 * i), 8, _coeff.AsSpan(16 * i));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Quantize(int block, int kind, int extra)
    {
        int o = 16 * block, table = Vp8QuantTables.Offset(kind, _qIndex);
        ReadOnlySpan<short> c = new(_coeff, o, 16);
        Span<short> q = new(_qcoeff, o, 16), dq = new(_dqcoeff, o, 16);
        _eobs[block] = (byte)(RegularQuantizer ? Vp8Transform.QuantizeRegular(c, _tables, table, extra, q, dq) : Vp8Transform.QuantizeFast(c, _tables, table, q, dq));
    }

    /// <summary>Transforms and quantizes luma, with the second order block.</summary>
    private void QuantizeLuma(bool y2)
    {
        TransformLuma();
        if (y2) Vp8Transform.Walsh(_coeff, _coeff.AsSpan(384));
        for (int i = 0; i < 16; i++) Quantize(i, Vp8QuantTables.Luma, _zbinY);
        if (y2) Quantize(24, Vp8QuantTables.SecondOrder, _zbinY2);
    }

    private void QuantizeChroma()
    {
        TransformChroma();
        for (int i = 16; i < 24; i++) Quantize(i, Vp8QuantTables.Chroma, _zbinUv);
    }

    // --- trellis ---

    [InlineArray(2)]
    private struct Two<T> { private T _0; }

    private struct TokenState
    {
        public int Rate, Error;
        public sbyte Next, Token;
        public short Value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int RdCost(int rdMult, int rdDiv, int rate, int distortion) => (128 + rate * rdMult >> 8) + rdDiv * distortion;

    private int RdCost(int rate, int distortion) => RdCost(_rdMult, _rdDiv, rate, distortion);

    /// <summary>Whether the second of two states is the better one; what the cost loses by rounding decides between equal ones.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Better(int rdMult, int rdDiv, int rate0, int error0, int rate1, int error1)
    {
        int cost0 = RdCost(rdMult, rdDiv, rate0, error0), cost1 = RdCost(rdMult, rdDiv, rate1, error1);
        if (cost0 == cost1)
        {
            cost0 = 128 + rate0 * rdMult & 255;
            cost1 = 128 + rate1 * rdMult & 255;
        }
        return cost1 < cost0 ? 1 : 0;
    }

    /// <summary>optimize_b: for each coefficient the choice of the value the quantizer found or the one nearer to 0.</summary>
    private void OptimizeBlock(int block, int kind, ref byte above, ref byte left)
    {
        Span<TokenState> tokens = stackalloc TokenState[34];
        int first = kind == YNoDc ? 1 : 0, o = 16 * block;
        var coeff = _coeff.AsSpan(o, 16);
        var q = _qcoeff.AsSpan(o, 16);
        var dq = _dqcoeff.AsSpan(o, 16);
        var dequant = _tables.Dequant.AsSpan(Vp8QuantTables.Offset(kind switch { Y2 => Vp8QuantTables.SecondOrder, Uv => Vp8QuantTables.Chroma, _ => Vp8QuantTables.Luma }, _qIndex), 16);
        var costs = _cost.AsSpan(Vp8ModeCosts.Tokens + kind * 24 * EntropyTokens, 24 * EntropyTokens);
        int eob = _eobs[block], rdMult = _rdMult * kind switch { Y2 => 16, Uv => 2, _ => 4 }, rdDiv = _rdDiv;
        if (_mi.RefFrame == IntraFrame) rdMult = rdMult * 9 >> 4;
        uint mask0 = 0, mask1 = 0;
        tokens[2 * eob] = tokens[2 * eob + 1] = new TokenState { Next = 16, Token = EobToken };
        int next = eob, i = eob;
        while (i-- > first)
        {
            int rc = ZigZag[i], x = q[rc], band = Bands[i + 1 & 15] * 3 * EntropyTokens;
            ref var n0 = ref tokens[2 * next];
            ref var n1 = ref tokens[2 * next + 1];
            if (x == 0)
            {
                if (n0.Token != EobToken)
                {
                    n0.Rate += costs[band + n0.Token];
                    n0.Token = 0;
                }
                if (n1.Token != EobToken)
                {
                    n1.Rate += costs[band + n1.Token];
                    n1.Token = 0;
                }
                continue;
            }
            int token = (int)(_valueTokens[x + 2048] & 15), rate0 = n0.Rate, rate1 = n1.Rate;
            if (next < 16)
            {
                int c = band + TokenClass[token] * EntropyTokens;
                rate0 += costs[c + n0.Token];
                rate1 += costs[c + n1.Token];
            }
            int best = Better(rdMult, rdDiv, rate0, n0.Error, rate1, n1.Error), dx = dq[rc] - coeff[rc], d2 = dx * dx;
            tokens[2 * i] = new TokenState
            {
                Rate = DctValueCost[x + 2048] + (best != 0 ? rate1 : rate0), Error = d2 + (best != 0 ? n1.Error : n0.Error), Next = (sbyte)next, Token = (sbyte)token, Value = (short)x,
            };
            mask0 |= (uint)best << i;
            (rate0, rate1) = (n0.Rate, n1.Rate);
            int size = Math.Abs(x) * dequant[rc], source = Math.Abs((int)coeff[rc]), sign = x >> 31;
            bool shortcut = size > source && size < source + dequant[rc];
            if (shortcut) x -= 2 * sign + 1;
            int t0, t1;
            if (x == 0)
            {
                t0 = n0.Token == EobToken ? EobToken : 0;
                t1 = n1.Token == EobToken ? EobToken : 0;
            }
            else t0 = t1 = (int)(_valueTokens[x + 2048] & 15);
            if (next < 16)
            {
                if (t0 != EobToken) rate0 += costs[band + TokenClass[t0] * EntropyTokens + n0.Token];
                if (t1 != EobToken) rate1 += costs[band + TokenClass[t1] * EntropyTokens + n1.Token];
            }
            best = Better(rdMult, rdDiv, rate0, n0.Error, rate1, n1.Error);
            if (shortcut)
            {
                dx -= dequant[rc] + sign ^ sign;
                d2 = dx * dx;
            }
            tokens[2 * i + 1] = new TokenState
            {
                Rate = DctValueCost[x + 2048] + (best != 0 ? rate1 : rate0), Error = d2 + (best != 0 ? n1.Error : n0.Error), Next = (sbyte)next, Token = (sbyte)(best != 0 ? t1 : t0), Value = (short)x,
            };
            mask1 |= (uint)best << i;
            next = i;
        }
        // the first token follows the blocks above and to the left
        {
            int c = Bands[first] * 3 * EntropyTokens + (above + left) * EntropyTokens;
            ref var n0 = ref tokens[2 * next];
            ref var n1 = ref tokens[2 * next + 1];
            int best = Better(rdMult, rdDiv, n0.Rate + costs[c + n0.Token], n0.Error, n1.Rate + costs[c + n1.Token], n1.Error), last = first - 1;
            for (i = next; i < eob; i = next)
            {
                ref var t = ref tokens[2 * i + best];
                if (t.Value != 0) last = i;
                int rc = ZigZag[i];
                q[rc] = t.Value;
                dq[rc] = (short)(t.Value * dequant[rc]);
                next = t.Next;
                best = (int)((best != 0 ? mask1 : mask0) >> i & 1);
            }
            last++;
            above = left = last != first ? (byte)1 : (byte)0;
            _eobs[block] = (byte)last;
        }
    }

    /// <summary>check_reset_2nd_coeffs: values too small to change any sample.</summary>
    private void ResetSmallSecondOrder()
    {
        if (Dequant(Vp8QuantTables.SecondOrder, 0) >= 35 && Dequant(Vp8QuantTables.SecondOrder, 1) >= 35) return;
        int sum = 0, eob = _eobs[24];
        for (int i = 0; i < eob; i++)
        {
            sum += Math.Abs((int)_dqcoeff[384 + ZigZag[i]]);
            if (sum >= 35) return;
        }
        Array.Clear(_qcoeff, 384, 16);
        Array.Clear(_dqcoeff, 384, 16);
        _eobs[24] = 0;
    }

    /// <summary>optimize_mb, vp8_optimize_mby and vp8_optimize_mbuv.</summary>
    private void Optimize(bool luma, bool chroma)
    {
        Vp8EntropyContext above = _enc.AboveContext[_col], left = _left;
        bool y2 = _mi.HasY2;
        if (luma)
            for (int i = 0; i < 16; i++) OptimizeBlock(i, y2 ? YNoDc : YWithDc, ref above[BlockAbove[i]], ref left[BlockLeft[i]]);
        if (chroma)
            for (int i = 16; i < 24; i++) OptimizeBlock(i, Uv, ref above[BlockAbove[i]], ref left[BlockLeft[i]]);
        if (!luma || !y2) return;
        OptimizeBlock(24, Y2, ref above[8], ref left[8]);
        ResetSmallSecondOrder();
    }

    // --- coding with the chosen mode ---

    /// <summary>vp8_encode_inter16x16.</summary>
    private void EncodeInter()
    {
        byte[] d = _dst.Data;
        bool split = _mi.Mode == SplitMv;
        if (split) PredictSplit(d, _dstY, _dstU, _dstV, _dst.YStride, _dst.UvStride);
        else PredictWhole(d, _dstY, _dstU, _dstV, _dst.YStride, _dst.UvStride);
        SubtractLuma(d, _dstY, _dst.YStride);
        SubtractChroma(d, _dstU, _dstV, _dst.UvStride);
        QuantizeLuma(!split);
        QuantizeChroma();
        if (_enc.Sf.OptimizeCoefficients) Optimize(true, true);
    }

    private static ReadOnlySpan<byte> WholePrediction => [Vp8Pred.Dc8, Vp8Pred.Vert8, Vp8Pred.Hor8, Vp8Pred.Tm8];
    private static ReadOnlySpan<byte> BlockPrediction =>
        [Vp8Pred.Dc, Vp8Pred.Tm, Vp8Pred.Vert, Vp8Pred.Hor, Vp8Pred.DownLeft, Vp8Pred.DownRight, Vp8Pred.VertRight, Vp8Pred.VertLeft, Vp8Pred.HorDown, Vp8Pred.HorUp];

    /// <summary>vp8_build_intra_predictors_mby_s, into the picture itself: until the mode is chosen, nothing there is of use.</summary>
    private void PredictIntraLuma(int mode) => Vp8Pred.PredBlock(_dst.Data, _dstY, _dst.YStride, 16, WholePrediction[mode], _haveLeft, _haveTop, false);

    private void PredictIntraChroma(int mode)
    {
        Vp8Pred.PredBlock(_dst.Data, _dstU, _dst.UvStride, 8, WholePrediction[mode], _haveLeft, _haveTop, false);
        Vp8Pred.PredBlock(_dst.Data, _dstV, _dst.UvStride, 8, WholePrediction[mode], _haveLeft, _haveTop, false);
    }

    /// <summary>vp8_encode_intra16x16mby.</summary>
    private void EncodeIntraLuma()
    {
        PredictIntraLuma(_mi.Mode);
        SubtractLuma(_dst.Data, _dstY, _dst.YStride);
        QuantizeLuma(true);
        if (_enc.Sf.OptimizeCoefficients) Optimize(true, false);
    }

    /// <summary>vp8_encode_intra16x16mbuv.</summary>
    private void EncodeIntraChroma()
    {
        PredictIntraChroma(_mi.UvMode);
        SubtractChroma(_dst.Data, _dstU, _dstV, _dst.UvStride);
        QuantizeChroma();
        if (_enc.Sf.OptimizeCoefficients) Optimize(false, true);
    }

    /// <summary>intra_prediction_down_copy: the samples above to the right serve for all rows of blocks.</summary>
    private void CopyAboveRight()
    {
        byte[] d = _dst.Data;
        int s = _dst.YStride, from = _dstY - s + 16;
        uint v = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(from));
        for (int i = 4; i < 16; i += 4) BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(from + i * s), v);
    }

    /// <summary>The samples around a 4x4 block.</summary>
    private readonly ref struct BlockEdges
    {
        public readonly uint Above, AboveRight, Left, Corner;

        public BlockEdges(byte[] d, int o, int stride)
        {
            var above = new ReadOnlySpan<byte>(d, o - stride - 1, 9);
            Corner = above[0];
            Above = BinaryPrimitives.ReadUInt32LittleEndian(above[1..]);
            AboveRight = BinaryPrimitives.ReadUInt32LittleEndian(above[5..]);
            Left = d[o - 1] | (uint)d[o + stride - 1] << 8 | (uint)d[o + 2 * stride - 1] << 16 | (uint)d[o + 3 * stride - 1] << 24;
        }

        public void Predict(byte[] dst, int o, int stride, int mode) => Vp8Pred.Pred4x4(dst, o, stride, BlockPrediction[mode], Above, AboveRight, Left, Corner);
    }

    /// <summary>Where a luma block is in a macroblock with 16 bytes a row.</summary>
    private static int BlockOffset(int i) => (i & 12) * 16 + 4 * (i & 3);

    /// <summary>vp8_encode_intra4x4block; leaves the prediction in <see cref="_pred"/>.</summary>
    private void EncodeIntraBlock(int i, int mode)
    {
        byte[] d = _dst.Data;
        int s = _dst.YStride, o = _dstY + (i & 12) * s + 4 * (i & 3), p = BlockOffset(i);
        new BlockEdges(d, o, s).Predict(_pred, p, 16, mode);
        VpxDsp.Subtract(4, 4, _diff.AsSpan(p), 16, Mb, p, 16, _pred, p, 16);
        Vp8Transform.Forward(_diff.AsSpan(p), 16, _coeff.AsSpan(16 * i, 16));
        Quantize(i, Vp8QuantTables.Luma, _zbinY);
        Vp8Mc.Copy(d, o, s, _pred, p, 16, 4, 4);
        AddResidual(d, o, s, i);
    }

    /// <summary>vp8_encode_intra4x4mby.</summary>
    private void EncodeIntraBlocks()
    {
        CopyAboveRight();
        for (int i = 0; i < 16; i++) EncodeIntraBlock(i, _mi.BModes[i]);
    }

    // --- reconstruction ---

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void AddResidual(byte[] d, int o, int stride, int block)
    {
        if (_eobs[block] > 1) Vp8Dsp.IdctAdd(d, o, stride, _dqcoeff, 16 * block);
        else if (_dqcoeff[16 * block] is not 0 and var dc) Vp8Dsp.DcAdd(d, o, stride, dc + 4 >> 3);
    }

    /// <summary>vp8_inverse_transform_mby.</summary>
    private void ReconstructLuma()
    {
        if (_mi.Mode != SplitMv)
        {
            var y2 = _y2;
            _dqcoeff.AsSpan(384, 16).CopyTo(y2);
            if (_eobs[24] > 1) Vp8Dsp.LumaDcWht(_dqcoeff, y2);
            else Vp8Dsp.LumaDcWhtDc(_dqcoeff, y2, false);
        }
        byte[] d = _dst.Data;
        int s = _dst.YStride;
        for (int i = 0; i < 16; i += 2) AddResidual2(d, _dstY + (i & 12) * s + 4 * (i & 3), s, i);
    }

    private readonly short[] _y2 = new short[16];

    private void AddResidual2(byte[] d, int o, int stride, int block)
    {
        if (_eobs[block] > 1 && _eobs[block + 1] > 1) Vp8Dsp.IdctAdd2(d, o, stride, _dqcoeff, 16 * block);
        else
        {
            AddResidual(d, o, stride, block);
            AddResidual(d, o + 4, stride, block + 1);
        }
    }

    private void ReconstructChroma()
    {
        byte[] d = _dst.Data;
        int s = _dst.UvStride;
        AddResidual2(d, _dstU, s, 16);
        AddResidual2(d, _dstU + 4 * s, s, 18);
        AddResidual2(d, _dstV, s, 20);
        AddResidual2(d, _dstV + 4 * s, s, 22);
    }

    // --- tokens ---

    /// <summary>mb_is_skippable.</summary>
    private bool IsSkippable(bool y2)
    {
        int most = 0, any = y2 ? _eobs[24] : 0;
        for (int i = 0; i < 16; i++) most = Math.Max(most, _eobs[i]);
        for (int i = 16; i < 24; i++) any |= _eobs[i];
        return any == 0 && most < (y2 ? 2 : 1);
    }

    /// <summary>vp8_tokenize_mb, and the inverse transforms.</summary>
    private void TokenizeAndReconstruct()
    {
        bool y2 = _mi.HasY2;
        _mi.SkipCoeff = IsSkippable(y2);
        if (_mi.SkipCoeff)
        {
            // there is no residual to add either
            SkipTrueCount++;
            ClearContexts();
            return;
        }
        ref var above = ref _enc.AboveContext[_col];
        ref var left = ref _left;
        if (y2) TokenizeBlock(24, Y2, ref above[8], ref left[8]);
        int kind = y2 ? YNoDc : YWithDc;
        for (int i = 0; i < 16; i++) TokenizeBlock(i, kind, ref above[BlockAbove[i]], ref left[BlockLeft[i]]);
        for (int i = 16; i < 24; i++) TokenizeBlock(i, Uv, ref above[BlockAbove[i]], ref left[BlockLeft[i]]);
        if (_mi.Mode != BPred) ReconstructLuma();
        ReconstructChroma();
    }

    private void TokenizeBlock(int block, int kind, ref byte above, ref byte left)
    {
        int c = kind == YNoDc ? 1 : 0, eob = _eobs[block], n = _token;
        // band 1 for the first coefficient of blocks without the first one, else band 0
        int context = kind * 24 + 3 * c + above + left;
        var tokens = _enc.Tokens;
        var counts = CoefCounts;
        if (c >= eob)
        {
            tokens[n] = EobToken | (uint)context << 8;
            counts[context * EntropyTokens + EobToken]++;
            _token = n + 1;
            above = left = 0;
            return;
        }
        var q = new ReadOnlySpan<short>(_qcoeff, 16 * block, 16);
        var values = _valueTokens;
        uint skipEob = 0;
        for (; c < eob; c++)
        {
            uint t = values[q[ZigZag[c]] + 2048];
            int token = (int)(t & 15);
            tokens[n++] = t | skipEob | (uint)context << 8;
            counts[context * EntropyTokens + token]++;
            int previous = TokenClass[token];
            skipEob = previous == 0 ? 16u : 0;
            context = kind * 24 + 3 * Bands[c + 1 & 15] + previous;
        }
        if (c < 16)
        {
            tokens[n++] = EobToken | (uint)context << 8;
            counts[context * EntropyTokens + EobToken]++;
        }
        _token = n;
        above = left = 1;
    }

}
