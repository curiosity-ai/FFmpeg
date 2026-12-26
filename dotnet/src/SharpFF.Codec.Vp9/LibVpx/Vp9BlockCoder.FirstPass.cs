// Port of the block level of libvpx vp9/encoder/vp9_firstpass.c (BSD-3-Clause; Copyright (c) 2010 The WebM project authors).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Codec.Dsp;
using static SharpFF.Codec.LibVpx.Vp9Const;
using static SharpFF.Codec.LibVpx.Vp9EncTables;

namespace SharpFF.Codec.LibVpx;

/// <summary>FIRSTPASS_DATA: sums over the blocks of a frame.</summary>
internal struct Vp9FirstPassSums
{
    public double IntraFactor, BrightnessFactor, NeutralCount, IntraCountLow, IntraCountHigh;
    public long CodedError, SrCodedError, FrameNoiseEnergy, IntraError;
    public int InterCount, SecondRefCount, IntraSkipCount, IntraSmoothCount, NewMvCount, MvCount, SumInVectors;
    public int SumMvR, SumMvRAbs, SumMvC, SumMvCAbs;
    public long SumMvRs, SumMvCs;
    /// <summary>The first row with detail, -1 for none.</summary>
    public int ImageDataStartRow;
}

internal sealed partial class Vp9BlockCoder
{
    private const int IntraModePenalty = 1024, NonZeroMotionPenalty = 128, NewMvModePenalty = 32, LowIntraThresh = 24000;
    /// <summary>SECTION_NOISE_DEF.</summary>
    public const double DefaultNoise = 250.0;

    private readonly ModeInfo _outside = new();

    /// <summary>first_pass_encode: codes the luma of 16x16 blocks in a simple way with a fixed quantizer, for the statistics.</summary>
    public void FirstPassEncode(ref Vp9FirstPassSums sums, VpxFrame source, VpxFrame? lastSource, VpxFrame recon, VpxFrame? last, VpxFrame? golden)
    {
        var firstTopMv = default(Mv);
        for (int row = 0; row < Cm.MbRows; row++) FirstPassRow(ref sums, ref firstTopMv, row, source, lastSource, recon, last, golden);
    }

    /// <summary>vp9_first_pass_encode_tile_mb_row.</summary>
    private void FirstPassRow(ref Vp9FirstPassSums sums, ref Mv firstTopMv, int mbRow, VpxFrame source, VpxFrame? lastSource, VpxFrame recon, VpxFrame? last, VpxFrame? golden)
    {
        const int intraThresh = 50, smoothThresh = 4000, darkThresh = 64;
        int depth = Dsp.High ? Cm.BitDepth - 8 : 0, lowIntra = LowIntraThresh << (2 * depth);
        Mv bestRef = default, lastNonZero = firstTopMv;
        var luma = Planes[0];
        Mi = Cm.MiPool[Cm.MiOrigin];
        Limits.RowMin = -(mbRow * 16 + (16 + InterpExtend));
        Limits.RowMax = (Cm.MbRows - 1 - mbRow) * 16 + (16 + InterpExtend);
        for (int mbCol = 0; mbCol < Cm.MbCols; mbCol++)
        {
            bool wide = 2 * mbCol + 1 < Cm.MiCols, high = 2 * mbRow + 1 < Cm.MiRows;
            int bsize = wide ? high ? Block16x16 : Block16x8 : high ? Block8x16 : Block8x8, w = wide ? 16 : 8, h = high ? 16 : 8;
            luma.Src = At(source, 0, 2 * mbRow, 2 * mbCol);
            luma.Dst = At(recon, 0, 2 * mbRow, 2 * mbCol);
            Mi.SbType = bsize;
            Mi.RefFrame[0] = IntraFrame;
            GridPos = GridIndex(2 * mbRow, 2 * mbCol);
            SetMiRowCol(2 * mbRow, h >> 3, 2 * mbCol, w >> 3);
            AboveMi = mbRow != 0 ? _outside : null;
            LeftMi = mbCol != 0 ? _outside : null;
            SkipEncode = FpSrcPred = false;
            Mi.Mode = DcPred;
            Mi.TxSize = (mbCol != 0 || mbRow != 0) && (mbCol == 0 || mbRow == 0) ? bsize == Block16x16 ? Tx16x16 : Tx8x8 : Tx4x4;
            luma.SrcDiff.AsSpan(0, 256).Clear();
            EncodeIntraPlane(bsize, 0, false);
            int error = (int)VpxDsp.SumSquares(luma.SrcDiff, 0, 16, 16, 16), intraError = error;
            if (error < intraThresh << depth) sums.IntraSkipCount++;
            else if (mbCol > 0 && sums.ImageDataStartRow == -1) sums.ImageDataStartRow = mbRow;
            if (error < smoothThresh << (2 * depth)) sums.IntraSmoothCount++;
            if (Cm.CurrentVideoFrame == 0) sums.FrameNoiseEnergy += intraError < lowIntra ? EstimateNoise(w, h) : (int)DefaultNoise;
            error >>= 2 * depth;

            double log = Math.Log(error + 1.0);
            sums.IntraFactor += log < 10.0 ? 1.0 + (10.0 - log) * 0.05 : 1.0;
            int level = Dsp.Get(luma.Src.Buf, luma.Src.Off);
            sums.BrightnessFactor += level < darkThresh && log < 9.0 ? 1.0 + 0.01 * (darkThresh - level) : 1.0;
            error += IntraModePenalty;
            sums.IntraError += error;
            Limits.ColMin = -(mbCol * 16 + (16 + InterpExtend));
            Limits.ColMax = (Cm.MbCols - 1 - mbCol) * 16 + (16 + InterpExtend);
            if (Cm.IntraOnlyFrame) sums.SrCodedError += error;
            else
            {
                int motionError = FindFirstPassMotion(ref sums, bsize, 2 * mbRow, 2 * mbCol, lastSource!, last!, golden, bestRef, error, out var mv, out int rawError);
                sums.FrameNoiseEnergy += intraError < lowIntra ? EstimateNoise(w, h) : (int)DefaultNoise;
                bestRef = default;
                if (motionError <= error)
                {
                    if ((error - IntraModePenalty) * 9 <= motionError * 10 && error < 2 * IntraModePenalty) sums.NeutralCount += 1.0;
                    else if (error > 8192 && error < 3 * motionError) sums.NeutralCount += motionError / (error + 0.000001);
                    mv = new Mv(mv.Row * 8, mv.Col * 8);
                    error = motionError;
                    Mi.Mode = NewMv;
                    Mi.Mv[0] = mv;
                    Mi.TxSize = Tx4x4;
                    (Mi.RefFrame[0], Mi.RefFrame[1]) = (LastFrame, NoRefFrame);
                    BuildInterPredictors(bsize, 0, 0);
                    EncodeLumaPass1(bsize);
                    bestRef = mv;
                    CountMotion(ref sums, mv, ref lastNonZero, mbRow, mbCol);
                }
                else if (intraError < lowIntra && rawError < lowIntra) sums.IntraCountLow += 1.0;
                else sums.IntraCountHigh += 1.0;
            }
            sums.CodedError += error;
            if (mbCol == 0) firstTopMv = lastNonZero;
        }
    }

    private void CountMotion(ref Vp9FirstPassSums sums, Mv mv, ref Mv lastNonZero, int mbRow, int mbCol)
    {
        sums.SumMvR += mv.Row;
        sums.SumMvRAbs += Math.Abs((int)mv.Row);
        sums.SumMvC += mv.Col;
        sums.SumMvCAbs += Math.Abs((int)mv.Col);
        sums.SumMvRs += mv.Row * mv.Row;
        sums.SumMvCs += mv.Col * mv.Col;
        sums.InterCount++;
        if (mv.IsZero) return;
        sums.MvCount++;
        if (mv != lastNonZero) sums.NewMvCount++;
        lastNonZero = mv;
        // whether the vectors point to the middle of the picture (zooming out) or away from it
        sums.SumInVectors += Math.Sign(mbRow - Cm.MbRows / 2) * Math.Sign((int)mv.Row) + Math.Sign(mbCol - Cm.MbCols / 2) * Math.Sign((int)mv.Col);
    }

    /// <summary>The search in the last and the golden frame. Returns the error of the best vector; <paramref name="rawError"/> is it without the cost of the vector.</summary>
    private int FindFirstPassMotion(ref Vp9FirstPassSums sums, int bsize, int miRow, int miCol, VpxFrame lastSource, VpxFrame last, VpxFrame? golden, Mv bestRef, int intraError,
        out Mv mv, out int rawError)
    {
        var luma = Planes[0];
        mv = default;
        for (int i = 0; i < 3; i++) Planes[i].Pre[0] = At(last, i, miRow, miCol);
        int w = 4 * Num4x4BlocksWideLookup[bsize], h = 4 * Num4x4BlocksHighLookup[bsize];
        int error = (int)MseTo(luma.Pre[0], w, h);
        rawError = Dsp.High ? UnscaledSse(luma.Src, luma.Pre[0], w, h) : error;
        if ((int)MseTo(At(lastSource, 0, miRow, miCol), w, h) <= NonZeroMotionPenalty)
        {
            sums.SrCodedError += error;
            return error;
        }
        FirstPassSearch(bsize, w, h, bestRef, ref mv, ref error);
        rawError = (int)MseAt(mv, w, h);
        if (!bestRef.IsZero)
        {
            int zeroError = int.MaxValue;
            var zeroMv = default(Mv);
            FirstPassSearch(bsize, w, h, default, ref zeroMv, ref zeroError);
            if (zeroError < error)
            {
                error = zeroError;
                mv = zeroMv;
                rawError = (int)MseAt(mv, w, h);
            }
        }
        if (Cm.CurrentVideoFrame <= 1 || golden == null)
        {
            sums.SrCodedError += error;
            return error;
        }
        luma.Pre[0] = At(golden, 0, miRow, miCol);
        int goldenError = (int)MseTo(luma.Pre[0], w, h);
        var goldenMv = default(Mv);
        FirstPassSearch(bsize, w, h, default, ref goldenMv, ref goldenError);
        if (goldenError < error && goldenError < intraError) sums.SecondRefCount++;
        luma.Pre[0] = At(last, 0, miRow, miCol);
        sums.SrCodedError += Math.Min(goldenError, intraError);
        return error;
    }

    private uint MseTo(in Buf2D r, int w, int h)
    {
        ref var s = ref Planes[0].Src;
        return Dsp.Mse(s.Buf, s.Off, s.Stride, r.Buf, r.Off, r.Stride, w, h);
    }

    private uint MseAt(Mv mv, int w, int h)
    {
        var r = Planes[0].Pre[0];
        r.Off += mv.Row * r.Stride + mv.Col;
        return MseTo(r, w, h);
    }

    /// <summary>vpx_highbd_8_mse on samples of more bits, as C has it here.</summary>
    private int UnscaledSse(in Buf2D a, in Buf2D b, int w, int h)
    {
        long sum = 0;
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int d = Dsp.Get(a.Buf, a.Off + y * a.Stride + x) - Dsp.Get(b.Buf, b.Off + y * b.Stride + x);
                sum += d * d;
            }
        return (int)sum;
    }

    /// <summary>first_pass_motion_search: takes a vector if it is better than <paramref name="bestError"/>.</summary>
    private void FirstPassSearch(int bsize, int w, int h, Mv r, ref Mv best, ref int bestError)
    {
        int range = 0, size = Math.Min(Cm.Width, Cm.Height);
        while (size << range < (1 << 10) - 1) range++;
        int step = 3 + range, further = MaxMvSearchSteps - 1 - step;
        var saved = Limits;
        var l = Limits;
        l.RowMin = Math.Max(l.RowMin, (r.Row + 7 - MvMax) >> 3);
        l.RowMax = Math.Min(l.RowMax, (r.Row - 1 + MvMax) >> 3);
        l.ColMin = Math.Max(l.ColMin, (r.Col + 7 - MvMax) >> 3);
        l.ColMax = Math.Min(l.ColMax, (r.Col - 1 + MvMax) >> 3);
        if (l.RowMin > l.RowMax || l.ColMin > l.ColMax) return;
        Limits = l;
        Mv full = new(r.Row >> 3, r.Col >> 3), start = full;
        start.Clamp(l.ColMin, l.ColMax, l.RowMin, l.RowMax);
        int startSad = StartMvSad(start, full, SadPerBit16, w, h);
        for (int n = 0, skip = 0; n <= Math.Max(further, 0); n++)
        {
            // a search that did not move tells how many of the next ones would not move either
            if (n > 0 && skip > 0)
            {
                skip--;
                continue;
            }
            DiamondSearch(start, startSad, out var mv, step + n, SadPerBit16, out int still, w, h, false, r);
            if (n == 0) n = still;
            else skip = still;
            long error = (long)MseAt(mv, w, h) + MvErrCost(mv.Row * 8, mv.Col * 8, r, ErrorPerBit);
            if (error < int.MaxValue - NewMvModePenalty) error += NewMvModePenalty;
            if (error >= bestError) continue;
            bestError = (int)error;
            best = mv;
        }
        Limits = saved;
    }

    /// <summary>fp_estimate_block_noise: the energy that a small smoothing filter takes out.</summary>
    private int EstimateNoise(int w, int h)
    {
        const int near = 8, structure = 24;
        ReadOnlySpan<byte> kernel = [1, 2, 1, 2, 4, 2, 1, 2, 1];
        ref var src = ref Planes[0].Src;
        int noise = 0;
        // C looks at the left half of the block, and because the pointer does not skip samples it drifts to the left by half a block per line
        for (int y = 0, at = src.Off; y < h; y += 2, at += src.Stride - w)
        {
            if (w == 16)
            {
                noise += EstimateNoiseOf8(src.Buf, at, src.Stride);
                at += 8;
                continue;
            }
            for (int x = 0; x < w; x += 2, at++)
            {
                int centre = Dsp.Get(src.Buf, at), weight = 0, sum = 0, most = 0;
                for (int i = 0; i < 9; i++)
                {
                    int v = Dsp.Get(src.Buf, at + (i / 3 - 1) * src.Stride + i % 3 - 1), d = Math.Abs(centre - v);
                    most = Math.Max(most, d);
                    if (d > near) continue;
                    weight += kernel[i];
                    sum += v * kernel[i];
                }
                int diff = most < structure ? centre - (sum + (weight >> 1)) / weight : 0;
                noise += diff * diff;
            }
        }
        return noise << 2;
    }

    /// <summary>The same for eight samples of a line at once.</summary>
    private int EstimateNoiseOf8(byte[] src, int at, int stride)
    {
        Vector128<ushort> centre = Samples8(src, at), weight = default, sum = default, most = default, near = Vector128.Create((ushort)8);
        for (int y = -1; y <= 1; y++)
            for (int x = -1; x <= 1; x++)
            {
                int shift = 2 - (y & 1) - (x & 1);
                var v = Samples8(src, at + y * stride + x);
                var d = Vector128.Max(centre, v) - Vector128.Min(centre, v);
                var use = Vector128.LessThanOrEqual(d, near);
                most = Vector128.Max(most, d);
                weight += Vector128<ushort>.One << shift & use;
                sum += v << shift & use;
            }
        sum += weight >>> 1;
        // quotients are at most 4095 and their fractions at least 1/16, so that single precision gives the same whole numbers
        var low = Vector128.ConvertToInt32(Vector128.ConvertToSingle(Vector128.WidenLower(sum).AsInt32()) / Vector128.ConvertToSingle(Vector128.WidenLower(weight).AsInt32()));
        var high = Vector128.ConvertToInt32(Vector128.ConvertToSingle(Vector128.WidenUpper(sum).AsInt32()) / Vector128.ConvertToSingle(Vector128.WidenUpper(weight).AsInt32()));
        var diff = (centre - Vector128.Narrow(low, high).AsUInt16() & Vector128.LessThan(most, Vector128.Create((ushort)24))).AsInt16();
        Vector128<int> l = Vector128.WidenLower(diff), u = Vector128.WidenUpper(diff);
        return Vector128.Sum(l * l + u * u);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Vector128<ushort> Samples8(byte[] a, int i) =>
        Dsp.High ? Vector128.Create(a.AsSpan(2 * i, 16)).AsUInt16() : Simd.Widen8(Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(a.AsSpan(i, 8))).AsByte()).AsUInt16();
}
