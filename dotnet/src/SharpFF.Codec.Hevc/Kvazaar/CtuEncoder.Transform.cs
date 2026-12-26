// Port of kvazaar src/transform.c and src/strategies/generic/quant-generic.c (BSD-3-Clause; Copyright (c) 2021, Tampere University,
// ITU/ISO/IEC, project contributors). See licences/kvazaar.txt.
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Codec.Dsp;
using SharpFF.Codec.Hevc;

namespace SharpFF.Codec.Kvazaar;

internal sealed partial class CtuEncoder
{
    private const int QuantShift = 14;

    private readonly HevcDsp _dsp = HevcDsp.Create(8)!;
    private readonly Dct _dct = new();

    private readonly short[] _residual = new short[32 * 32], _transformed = new short[32 * 32];
    private readonly int[] _quantDelta = new int[32 * 32];
    private readonly short[] _skipCoeff = new short[16], _noSkipCoeff = new short[16];
    private readonly byte[] _skipRec = new byte[16], _noSkipRec = new byte[16];

    /// <summary>Chroma QP by luma QP.</summary>
    private static ReadOnlySpan<byte> ChromaScale =>
    [
        0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 29, 30, 31, 32, 33, 33, 34, 34,
        35, 35, 36, 36, 37, 37, 38, 39, 40, 41, 42, 43, 44, 45, 46, 47, 48, 49, 50, 51,
    ];

    private static int ScaledQp(bool luma, int qp) => luma ? qp : ChromaScale[Math.Clamp(qp, 0, 57)];

    /// <summary>The scan order depends on the intra mode for small blocks.</summary>
    private static ScanOrder ScanFor(CuType type, int intraMode, int depth)
    {
        if (type != CuType.Intra || depth < 3) return ScanOrder.Diagonal;
        return intraMode is >= 6 and <= 14 ? ScanOrder.Vertical : intraMode is >= 22 and <= 30 ? ScanOrder.Horizontal : ScanOrder.Diagonal;
    }

    /// <summary>
    /// kvz_quantize_residual: transforms and quantises the difference of source and prediction and writes the reconstruction (the prediction
    /// itself with <paramref name="keepPrediction"/>). Returns whether there are coefficients.
    /// </summary>
    private bool QuantizeResidual(in CuInfo cu, int log2, int plane, ScanOrder scan, bool transformSkip, byte[] src, int so, byte[] pred, int po, int stride,
        byte[] rec, int ro, int recStride, short[] coeffs, int co, bool keepPrediction)
    {
        int size = 1 << log2;
        short[] block = _residual;
        Subtract(src, so, pred, po, stride, block, size);
        bool dst = plane == 0 && cu.Type == CuType.Intra && log2 == 2;
        if (transformSkip)
        {
            for (int i = 0; i < 16; i++) block[i] = (short)(block[i] << 5);
        }
        else _dct.Forward(block, log2, dst);

        bool any;
        if (_cfg.Rdoq && (size > 4 || !_cfg.RdoqSkip))
        {
            int transformDepth = cu.TransformDepth - cu.Depth + (cu.PartMode == PartMode.SizeNxN ? 1 : 0);
            Rdoq(block, coeffs, co, log2, plane, scan, cu.Type, transformDepth);
            any = coeffs.AsSpan(co, size * size).ContainsAnyExcept((short)0);
        }
        else any = Quantize(block, coeffs, co, log2, plane, scan, cu.Type);

        if (rec != pred || ro != po) Pixels.Copy(pred, po, stride, rec, ro, recStride, size, size);
        if (!any || keepPrediction) return any;

        int limit = Dequantize(coeffs, co, block, log2, plane, cu.Type);
        if (transformSkip)
        {
            for (int i = 0; i < 16; i++) block[i] = (short)(block[i] + 16 >> 5);
        }
        else if (dst) HevcTransform.Dst4(block, 8);
        else HevcTransform.Idct(block, log2, limit, 8);
        _dsp.AddResidual(rec, ro, recStride, block, log2);
        return true;
    }

    private static void Subtract(byte[] a, int ao, byte[] b, int bo, int stride, short[] d, int size)
    {
        if (size == 4)
        {
            for (int y = 0; y < 4; y++, ao += stride, bo += stride)
                (Simd.Widen8(Simd.Load4(a, ao)) - Simd.Widen8(Simd.Load4(b, bo))).GetLower().CopyTo(d.AsSpan(y * 4, 4));
            return;
        }
        if (size == 8)
        {
            for (int y = 0; y < 8; y++, ao += stride, bo += stride)
                (Simd.Widen8(Simd.Load8(a, ao)) - Simd.Widen8(Simd.Load8(b, bo))).CopyTo(d.AsSpan(y * 8, 8));
            return;
        }
        if (Vector512.IsHardwareAccelerated && size == 32)
        {
            for (int y = 0, i = 0; y < size; y++, i += 32, ao += stride, bo += stride)
                (Widen32(a, ao) - Widen32(b, bo)).CopyTo(new Span<short>(d, i, 32));
            return;
        }
        for (int y = 0, i = 0; y < size; y++, ao += stride, bo += stride)
        {
            for (int x = 0; x < size; x += 16, i += 16) (Simd.Widen16(Simd.Load16(a, ao + x)) - Simd.Widen16(Simd.Load16(b, bo + x))).CopyTo(new Span<short>(d, i, 16));
        }

        static Vector512<short> Widen32(byte[] p, int i) => Vector512.WidenLower(Vector256.Create(new ReadOnlySpan<byte>(p, i, 32)).ToVector512()).AsInt16();
    }

    /// <summary>The scaling list of a block: 0-2 for intra Y, U, V and 3-5 for inter. The quantiser takes that of U for both chroma planes.</summary>
    private static int ListIndex(CuType type, int plane) => (type == CuType.Intra ? 0 : 3) + plane;

    /// <summary>kvz_quant. Returns whether any level is not zero.</summary>
    private bool Quantize(short[] coef, short[] levels, int lo, int log2, int plane, ScanOrder scan, CuType type)
    {
        int count = 1 << 2 * log2, qp = ScaledQp(plane == 0, S.Qp);
        int shift = QuantShift + qp / 6 + (15 - 8 - log2);
        int round = (Frame.SliceType == SliceType.I ? 171 : 85) << shift - 9;
        // C: type 2 stands for chroma, which selects the list of U.
        short[] factors = _lists.Quant(log2 - 2, ListIndex(type, plane == 0 ? 0 : 1), qp % 6);
        ReadOnlySpan<short> c = coef.AsSpan(0, count), f = factors.AsSpan(0, count);
        Span<short> q = levels.AsSpan(lo, count);
        // One multiplication of pairs does (level, 2^a) * (factor, round / 2^a).
        int part = Math.Min(shift - 9, 14);
        Vector256<short> one = Vector256.Create((short)(1 << part)), add = Vector256.Create((short)(round >> part));
        Vector256<int> sum = Vector256<int>.Zero;
        Vector128<int> by = Vector128.CreateScalar(shift);
        int done = 0;
        if (Avx512BW.IsSupported && count >= 64)
        {
            Vector512<short> ones = Vector512.Create((short)(1 << part)), adds = Vector512.Create((short)(round >> part));
            Vector512<int> wide = Vector512<int>.Zero;
            for (; done < c.Length; done += 32)
            {
                Vector512<short> v = Vector512.Create(c.Slice(done, 32)), scale = Vector512.Create(f.Slice(done, 32)), size = Vector512.Abs(v), sign = v >> 15;
                Vector512<int> low = Avx512F.ShiftRightArithmetic(Avx512BW.MultiplyAddAdjacent(Avx512BW.UnpackLow(size, ones), Avx512BW.UnpackLow(scale, adds)), by);
                Vector512<int> high = Avx512F.ShiftRightArithmetic(Avx512BW.MultiplyAddAdjacent(Avx512BW.UnpackHigh(size, ones), Avx512BW.UnpackHigh(scale, adds)), by);
                wide += low + high;
                ((Avx512BW.PackSignedSaturate(low, high) ^ sign) - sign).CopyTo(q.Slice(done, 32));
            }
            sum = wide.GetLower() + wide.GetUpper();
        }
        for (int i = done; i < c.Length; i += 16)
        {
            Vector256<short> v = Vector256.Create(c.Slice(i, 16)), scale = Vector256.Create(f.Slice(i, 16)), size = Vector256.Abs(v), sign = v >> 15, narrow;
            if (Avx2.IsSupported)
            {
                Vector256<int> low = Avx2.ShiftRightArithmetic(Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(size, one), Avx2.UnpackLow(scale, add)), by);
                Vector256<int> high = Avx2.ShiftRightArithmetic(Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(size, one), Avx2.UnpackHigh(scale, add)), by);
                sum += low + high;
                narrow = Avx2.PackSignedSaturate(low, high);
            }
            else
            {
                Vector256<int> low = Product(size.GetLower(), scale.GetLower()) + Vector256.Create(round) >> shift, high = Product(size.GetUpper(), scale.GetUpper()) + Vector256.Create(round) >> shift;
                sum += low + high;
                narrow = Vector256.Create(Simd.PackSs(low.GetLower(), low.GetUpper()), Simd.PackSs(high.GetLower(), high.GetUpper()));
            }
            ((narrow ^ sign) - sign).CopyTo(q.Slice(i, 16));
        }
        int total = Vector256.Sum(sum);
        if (_cfg.SignHiding && total >= 2)
        {
            HideSigns(coef, levels, lo, factors, log2, scan, shift, round);
            return levels.AsSpan(lo, count).ContainsAnyExcept((short)0);
        }
        return total != 0;
    }

    /// <summary>32 bit products of non-negative 16 bit numbers.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Product(Vector128<short> a, Vector128<short> b) => Vector256.WidenLower(a.ToVector256()) * Vector256.WidenLower(b.ToVector256());

    /// <summary>Makes the parity of the levels of a group tell the sign of its first level, changing what costs the least.</summary>
    private void HideSigns(short[] coef, short[] levels, int lo, short[] factors, int log2, ScanOrder order, int shift, int round)
    {
        int count = 1 << 2 * log2;
        int[] delta = _quantDelta;
        for (int n = 0; n < count; n++)
        {
            int product = Math.Abs((int)coef[n]) * factors[n], level = product + round >> shift;
            delta[n] = product - (level << shift) >> shift - 8;
        }
        ushort[] scan = Tables.Scan(order, log2);
        Span<short> q = levels.AsSpan(lo, count);
        int lastGroup = -1;
        for (int start = count - 16; start >= 0; start -= 16)
        {
            ReadOnlySpan<ushort> s = scan.AsSpan(start, 16);
            int first = 16, last = -1, sum = 0;
            for (int n = 0; n < 16; n++)
            {
                int level = q[s[n]];
                if (level == 0) continue;
                if (first == 16) first = n;
                last = n;
                sum += level;
            }
            if (last >= 0 && lastGroup == -1) lastGroup = 1;
            if (last - first >= 4)
            {
                int sign = q[s[first]] > 0 ? 0 : 1;
                if (sign != (sum & 1))
                {
                    int best = int.MaxValue, position = -1, change = 0, candidate = 0;
                    for (int n = lastGroup == 1 ? last : 15; n >= 0; n--)
                    {
                        int pos = s[n], cost;
                        if (q[pos] != 0)
                        {
                            if (delta[pos] > 0) (cost, candidate) = (-delta[pos], 1);
                            else if (n == first && Math.Abs((int)q[pos]) == 1) cost = int.MaxValue;
                            else (cost, candidate) = (delta[pos], -1);
                        }
                        else if (n < first && (coef[pos] >= 0 ? 0 : 1) != sign) cost = int.MaxValue;
                        else (cost, candidate) = (-delta[pos], 1);
                        if (cost < best) (best, change, position) = (cost, candidate, pos);
                    }
                    if (q[position] is short.MaxValue or short.MinValue) change = -1;
                    if (coef[position] >= 0) q[position] += (short)change;
                    else q[position] -= (short)change;
                }
            }
            if (lastGroup == 1) lastGroup = 0;
        }
    }

    /// <summary>kvz_dequant. Returns a limit for the inverse transform: all coefficients are at x + y below it.</summary>
    private int Dequantize(short[] levels, int lo, short[] coef, int log2, int plane, CuType type)
    {
        int size = 1 << log2, count = size * size, qp = ScaledQp(plane == 0, S.Qp), shift = 20 - QuantShift - (15 - 8 - log2);
        ReadOnlySpan<short> q = levels.AsSpan(lo, count);
        Span<short> c = coef.AsSpan(0, count);
        if (_lists.Enabled) DequantizeScaled(q, c, _lists.Dequant(log2 - 2, ListIndex(type, plane), qp % 6), qp / 6, shift + 4);
        else
        {
            int factor = ScalingLists.DequantScales[qp % 6] << qp / 6, round = 1 << shift - 1;
            Vector256<short> pair = Vector256.Create(factor | round << 16).AsInt16(), one = Vector256<short>.One;
            Vector128<int> by = Vector128.CreateScalar(shift);
            for (int i = 0; i < q.Length; i += 16)
            {
                Vector256<short> v = Vector256.Create(q.Slice(i, 16));
                if (v == Vector256<short>.Zero) v.CopyTo(c.Slice(i, 16));
                else if (Avx2.IsSupported)
                {
                    Vector256<int> low = Avx2.ShiftRightArithmetic(Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(v, one), pair), by);
                    Vector256<int> high = Avx2.ShiftRightArithmetic(Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(v, one), pair), by);
                    Avx2.PackSignedSaturate(low, high).CopyTo(c.Slice(i, 16));
                }
                else
                {
                    Vector256<int> low = Vector256.WidenLower(v) * factor + Vector256.Create(round) >> shift, high = Vector256.WidenUpper(v) * factor + Vector256.Create(round) >> shift;
                    Simd.PackSs(low.GetLower(), low.GetUpper()).CopyTo(c.Slice(i, 8));
                    Simd.PackSs(high.GetLower(), high.GetUpper()).CopyTo(c.Slice(i + 8, 8));
                }
            }
        }
        if (log2 <= 3) return size;
        int lastRow = q.LastIndexOfAnyExcept((short)0) >> log2;
        Vector256<short> left = Vector256<short>.Zero, right = Vector256<short>.Zero;
        for (int y = 0; y <= lastRow; y++)
        {
            left |= Vector256.Create(q[(y * size)..]);
            if (size == 32) right |= Vector256.Create(q[(y * size + 16)..]);
        }
        uint columns = NonZero(left) | NonZero(right) << 16;
        return Math.Min(size, lastRow + BitOperations.Log2(columns) + 1);

        static uint NonZero(Vector256<short> v) => ~Vector256.Equals(v, Vector256<short>.Zero).ExtractMostSignificantBits() & 0xffff;
    }

    private static void DequantizeScaled(ReadOnlySpan<short> q, Span<short> c, short[] factors, int period, int shift)
    {
        for (int i = 0; i < q.Length; i++)
        {
            int v = q[i] * factors[i];
            v = shift > period ? v + (1 << shift - period - 1) >> shift - period : Math.Clamp(v, short.MinValue, short.MaxValue) << period - shift;
            c[i] = (short)Math.Clamp(v, short.MinValue, short.MaxValue);
        }
    }

    /// <summary>kvz_quantize_residual_trskip: tries a 4x4 luma block with and without the transform.</summary>
    private bool QuantizeWithSkipChoice(ref CuInfo cu, ScanOrder scan, byte[] src, int so, byte[] rec, int ro, int stride, short[] coeffs, int co)
    {
        bool any = QuantizeResidual(cu, 2, 0, scan, false, src, so, rec, ro, stride, _noSkipRec, 0, 4, _noSkipCoeff, 0, false);
        double cost = Pixels.Ssd(src, so, stride, _noSkipRec, 0, 4, 4);
        cost += CoeffCost(_noSkipCoeff, 0, 2, 0, scan) * S.Lambda;
        bool anySkip = QuantizeResidual(cu, 2, 0, scan, true, src, so, rec, ro, stride, _skipRec, 0, 4, _skipCoeff, 0, false);
        double skipCost = Pixels.Ssd(src, so, stride, _skipRec, 0, 4, 4);
        skipCost += CoeffCost(_skipCoeff, 0, 2, 0, scan) * S.Lambda;
        bool skip = !(cost <= skipCost);
        cu.TransformSkip = skip;
        any = skip ? anySkip : any;
        if (any) Pixels.Copy(skip ? _skipRec : _noSkipRec, 0, 4, rec, ro, stride, 4, 4);
        (skip ? _skipCoeff : _noSkipCoeff).CopyTo(coeffs, co);
        return any;
    }

    /// <summary>bypass_transquant: the residual of a lossless block is coded as it is.</summary>
    private bool CodeLossless(in CuInfo cu, int size, int mode, byte[] src, int so, byte[] rec, int ro, int stride, short[] coeffs, int co)
    {
        bool any = false;
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                int d = src[so + y * stride + x] - rec[ro + y * stride + x];
                coeffs[co + y * size + x] = (short)d;
                rec[ro + y * stride + x] = src[so + y * stride + x];
                any |= d != 0;
            }
        }
        if (!_cfg.ImplicitRdpcm || cu.Type != CuType.Intra || mode is not (10 or 26)) return any;
        int step = mode == 10 ? 1 : size;
        for (int i = size * size - 1; i >= step; i--)
        {
            if (mode == 26 || i % size != 0) coeffs[co + i] -= coeffs[co + i - step];
        }
        return any;
    }

    /// <summary>quantize_tr_residual: codes one plane of a transform block, with prediction and reconstruction in <c>lcu.Rec</c>.</summary>
    private void QuantizeTransformBlock(int plane, int x, int y, int depth, ref CuInfo cu, Lcu lcu, bool keepPrediction)
    {
        int shift = plane == 0 ? 0 : 1, px = (x & 63) >> shift, py = (y & 63) >> shift;
        // The chroma of an 8x8 block with four 4x4 luma blocks is done together with the first one.
        if (plane != 0 && depth > 3 && ((px & 3) != 0 || (py & 3) != 0)) return;
        Cbf.Clear(ref cu.Cbf, depth, plane);
        int log2 = plane == 0 ? 6 - depth : 5 - Math.Min(depth, 3), stride = 64 >> shift, mode = plane == 0 ? cu.IntraMode : cu.IntraModeChroma;
        ScanOrder scan = ScanFor(cu.Type, mode, depth);
        int offset = px + py * stride, z = Tables.ZOrder(px, py);
        byte[] rec = lcu.Rec.Plane(plane), src = lcu.Source.Plane(plane);
        short[] coeffs = lcu.Coeff.Plane(plane);
        bool any;
        if (_cfg.Lossless) any = CodeLossless(cu, 1 << log2, mode, src, offset, rec, offset, stride, coeffs, z);
        else if (log2 == 2 && plane == 0 && _cfg.TransformSkip) any = QuantizeWithSkipChoice(ref cu, scan, src, offset, rec, offset, stride, coeffs, z);
        else any = QuantizeResidual(cu, log2, plane, scan, false, src, offset, rec, offset, stride, rec, offset, stride, coeffs, z, keepPrediction);
        if (any) Cbf.Set(ref cu.Cbf, depth, plane);
    }

    private void QuantizeLcuResidual(bool luma, bool chroma, int x, int y, int depth, Lcu lcu, bool keepPrediction = false) =>
        QuantizeLcuResidual(luma, chroma, x, y, depth, ref lcu.At(x & 63, y & 63), lcu, keepPrediction);

    /// <summary>kvz_quantize_lcu_residual: codes the transform tree of a block and sets the coded block flags.</summary>
    private void QuantizeLcuResidual(bool luma, bool chroma, int x, int y, int depth, ref CuInfo cu, Lcu lcu, bool keepPrediction = false)
    {
        if (luma) Cbf.Clear(ref cu.Cbf, depth, 0);
        if (chroma)
        {
            Cbf.Clear(ref cu.Cbf, depth, 1);
            Cbf.Clear(ref cu.Cbf, depth, 2);
        }
        if (depth == 0 || cu.TransformDepth > depth)
        {
            int half = 32 >> depth, px = x & 63, py = y & 63;
            QuantizeLcuResidual(luma, chroma, x, y, depth + 1, lcu, keepPrediction);
            QuantizeLcuResidual(luma, chroma, x + half, y, depth + 1, lcu, keepPrediction);
            QuantizeLcuResidual(luma, chroma, x, y + half, depth + 1, lcu, keepPrediction);
            QuantizeLcuResidual(luma, chroma, x + half, y + half, depth + 1, lcu, keepPrediction);
            if (depth > 3) return;
            int a = lcu.At(px + half, py).Cbf, b = lcu.At(px, py + half).Cbf, c = lcu.At(px + half, py + half).Cbf;
            for (int plane = 0; plane < 3; plane++) Cbf.SetFromChildren(ref cu.Cbf, a, b, c, depth, plane);
            return;
        }
        if (luma) QuantizeTransformBlock(0, x, y, depth, ref cu, lcu, keepPrediction);
        if (!chroma) return;
        QuantizeTransformBlock(1, x, y, depth, ref cu, lcu, keepPrediction);
        QuantizeTransformBlock(2, x, y, depth, ref cu, lcu, keepPrediction);
    }
}
