// Port of the first pass of libvpx vp8/encoder/firstpass.c (BSD-3-Clause; Copyright (c) 2010 The WebM project authors).
using static SharpFF.Codec.LibVpx.Vp8Const;

namespace SharpFF.Codec.LibVpx;

internal sealed partial class Vp8Encoder
{
    private bool _firstPassDone;
    /// <summary>Statistics that the application has not taken yet.</summary>
    private readonly MemoryStream _statistics = new();

    /// <summary>vp8_init_first_pass.</summary>
    private void InitFirstPass() => _twoPass.TotalStats = new() { Duration = 1 };

    /// <summary>vp8_end_first_pass: the sum of all pictures is the last packet.</summary>
    private void EndFirstPass() => _twoPass.TotalStats.Write(_statistics);

    public void TakeStatistics(Stream to)
    {
        if (_statistics.Length == 0) return;
        _statistics.WriteTo(to);
        _statistics.SetLength(0);
    }

    /// <summary>simple_weight: dark samples count less. The sum is made in the order of C, for the same rounding.</summary>
    private static double SimpleWeight(VpxFrame f)
    {
        var weights = Vp8EncTables.Weights;
        double sum = 0;
        for (int y = 0; y < f.YHeight; y++)
            foreach (byte v in f.Data.AsSpan(f.YOff + y * f.YStride, f.YWidth)) sum += weights[v];
        return sum / (f.YHeight * f.YWidth);
    }

    /// <summary>vp8_first_pass.</summary>
    private void FirstPass()
    {
        VpxFrame last = Frames[LastIndex], golden = Frames[GoldenIndex], next = Frames[NewIndex];
        SetupIntraBorders(next);
        X.InitFrameQuantizer();
        InitRdConstants(Vp8QuantTables.DcQuant(BaseQIndex));
        Vp8EncTables.DefaultMvContext.CopyTo(Fc.Mv);
        for (int c = 0; c < 2; c++) Costs.BuildMv(c, Fc.Mv.AsSpan(c * Vp8Cost.MvProbs, Vp8Cost.MvProbs));
        X.InitPicture(Source!, next);
        var sums = new Vp8FirstPassSums();
        for (int row = 0; row < MbRows; row++) X.FirstPassRow(row, _currentVideoFrame, _lastSource?.Image, last, golden, ref sums);

        var stats = new Vp8FirstPassStats
        {
            Frame = _currentVideoFrame, IntraError = sums.IntraError >> 8, CodedError = sums.CodedError >> 8, Count = 1,
            PcntInter = (double)sums.InterCount / Mbs, PcntSecondRef = (double)sums.SecondRefCount / Mbs, PcntNeutral = (double)sums.NeutralCount / Mbs,
            Duration = _source!.End - _source.Start,
        };
        stats.SsimWeightedPredErr = stats.CodedError * Math.Max(SimpleWeight(Source!), 0.1);
        if (sums.MvCount > 0)
        {
            double n = sums.MvCount;
            stats.MvR = sums.Row / n;
            stats.MvRAbs = sums.RowAbs / n;
            stats.MvC = sums.Col / n;
            stats.MvCAbs = sums.ColAbs / n;
            stats.MvRv = (sums.RowSquares - stats.MvR * stats.MvR / n) / n;
            stats.MvCv = (sums.ColSquares - stats.MvC * stats.MvC / n) / n;
            stats.MvInOutCount = sums.InVectors / (double)(sums.MvCount * 2);
            stats.NewMvCount = sums.NewMvCount;
            stats.PcntMotion = n / Mbs;
        }
        stats.Write(_statistics);
        _twoPass.TotalStats.Add(stats);
        if (_currentVideoFrame > 0 && stats.PcntInter > 0.20 && stats.IntraError / Divisor(stats.CodedError) > 2.0) golden.CopyFrom(last);
        // the picture becomes the last one; both buffers keep their number in C
        (Frames[LastIndex], Frames[NewIndex]) = (next, last);
        next.ExtendBorders();
        if (_currentVideoFrame == 0) golden.CopyFrom(next);
        _currentVideoFrame++;
    }
}

/// <summary>What the first pass adds up over a picture.</summary>
internal struct Vp8FirstPassSums
{
    public long IntraError, CodedError;
    public int Row, Col, RowAbs, ColAbs, RowSquares, ColSquares, MvCount, InterCount, SecondRefCount, NeutralCount, NewMvCount, InVectors;
    public Mv LastMv;
}

internal sealed partial class Vp8BlockCoder
{
    /// <summary>Searches in the first pass compare by squared error, not by variance.</summary>
    private bool _searchBySse;

    /// <summary>first_pass_motion_search.</summary>
    private void FirstPassSearch(VpxFrame reference, Mv center, ref Mv best, ref int bestError)
    {
        const int first = 3, further = MaxSearchSteps - 1 - first, penalty = 256;
        _pre = reference;
        _preY = reference.YOff + 16 * (_row * reference.YStride + _col);
        var block = new SearchBlock(0, _preY, 16, 16);
        var start = new Mv(center.Row >> 3, center.Col >> 3);
        for (int n = 0, zeros = 0; ;)
        {
            int error = DiamondSearch(block, ref start, out var mv, first + n, SadPerBit16, out int found, center);
            if (error < int.MaxValue - penalty) error += penalty;
            if (error < bestError) (bestError, best) = (error, mv);
            // the steps that did not leave the start need no search of their own
            if (n == 0) n = found;
            else zeros = found;
            do
            {
                if (n >= further) return;
                n++;
            }
            while (zeros-- > 0);
        }
    }

    private int ErrorAt(VpxFrame reference) => (int)VpxDsp.Mse(Mb, 0, 16, reference.Data, reference.YOff + 16 * (_row * reference.YStride + _col), reference.YStride, 16, 16);

    /// <summary>A row of macroblocks of vp8_first_pass.</summary>
    public void FirstPassRow(int row, uint frame, VpxFrame? lastSource, VpxFrame last, VpxFrame golden, ref Vp8FirstPassSums sums)
    {
        const int intraPenalty = 256;
        var e = _enc;
        Mv reference = default;
        _searchBySse = true;
        for (int col = 0; col < e.MbCols; col++)
        {
            SetMacroblock(row, col);
            _mi = e.Modes[e.ModeOrigin];
            _edges = new Vp8Edges(e, row, col);
            _limits = new MvLimits { ColMin = -(16 * col + 16), ColMax = 16 * (e.MbCols - 1 - col) + 16, RowMin = -(16 * row + 16), RowMax = 16 * (e.MbRows - 1 - row) + 16 };
            int error = EncodeIntraForStatistics((col > 0 || row > 0) && (col == 0 || row == 0)) + intraPenalty;
            sums.IntraError += error;
            if (frame > 0)
            {
                Mv mv = default;
                int motionError = ErrorAt(last);
                if ((uint)ErrorAt(lastSource!) >= e.Oxcf.EncodeBreakout)
                {
                    FirstPassSearch(last, reference, ref mv, ref motionError);
                    if (!reference.IsZero)
                    {
                        Mv other = default;
                        int otherError = int.MaxValue;
                        FirstPassSearch(last, default, ref other, ref otherError);
                        if (otherError < motionError) (motionError, mv) = (otherError, other);
                    }
                    if (frame > 1)
                    {
                        Mv unused = default;
                        int goldenError = int.MaxValue;
                        FirstPassSearch(golden, default, ref unused, ref goldenError);
                        if (goldenError < motionError && goldenError < error) sums.SecondRefCount++;
                    }
                }
                reference = default;
                if (motionError <= error)
                {
                    if ((error - intraPenalty) * 9 <= motionError * 10 && error < 2 * intraPenalty) sums.NeutralCount++;
                    mv = new Mv(mv.Row * 8, mv.Col * 8);
                    error = motionError;
                    CodeForStatistics(last, mv);
                    sums.InterCount++;
                    AddVector(ref sums, mv, row, col);
                    reference = mv;
                }
            }
            sums.CodedError += error;
        }
        _searchBySse = false;
        ExtendRow();
    }

    /// <summary>vp8_encode_inter16x16y.</summary>
    private void CodeForStatistics(VpxFrame last, Mv mv)
    {
        (_mi.Mode, _mi.Mv) = (NewMv, mv);
        _pre = last;
        _preY = last.YOff + 16 * (_row * last.YStride + _col);
        PredictLuma(_dst.Data, _dstY, _dst.YStride);
        SubtractLuma(_dst.Data, _dstY, _dst.YStride);
        QuantizeLuma(true);
        ReconstructLuma();
    }

    private void AddVector(ref Vp8FirstPassSums sums, Mv mv, int row, int col)
    {
        int r = mv.Row, c = mv.Col;
        sums.Row += r;
        sums.RowAbs += Math.Abs(r);
        sums.Col += c;
        sums.ColAbs += Math.Abs(c);
        sums.RowSquares += r * r;
        sums.ColSquares += c * c;
        if (mv.IsZero) return;
        sums.MvCount++;
        if (mv != sums.LastMv) sums.NewMvCount++;
        sums.LastMv = mv;
        // whether vectors point towards the middle or away from it
        sums.InVectors += Math.Sign(r) * Math.Sign(row - _enc.MbRows / 2) + Math.Sign(c) * Math.Sign(col - _enc.MbCols / 2);
    }
}
