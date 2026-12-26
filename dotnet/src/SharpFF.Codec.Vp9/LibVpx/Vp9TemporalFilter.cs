// Port of libvpx vp9/encoder/vp9_temporal_filter.c (BSD-3-Clause; Copyright (c) 2010 The WebM project authors).
using System.Buffers.Binary;
using System.Runtime.Intrinsics;
using static SharpFF.Codec.LibVpx.Vp9Const;

namespace SharpFF.Codec.LibVpx;

/// <summary>
/// Makes the hidden reference picture (and filtered key frames): the average of a picture and its neighbours, moved to where they match it.
/// Works in blocks of 32x32 luma samples.
/// </summary>
internal sealed class Vp9TemporalFilter(Vp9Encoder cpi)
{
    private const int Size = 32, Pels = Size * Size, Taps = 12, QIndex = 128, LimitExtra = 17 - 12;
    /// <summary>Width of the arrays of squared differences, which have a border of zeros so that the sums around a sample need no special cases.</summary>
    private const int DiffStride = Size + 8;

    private readonly VpxFrame[] _frames = new VpxFrame[Vp9Lookahead.MaxLagBuffers];
    private int _count, _centre, _strength;

    private readonly int[] _sum = new int[3 * Pels], _weight = new int[3 * Pels];
    private readonly short[] _source = new short[3 * Pels], _pred = new short[3 * Pels], _region = new short[(Size + Taps) * (Size + Taps)], _rows = new short[(Size + Taps) * Size];
    private readonly int[][] _diff = [new int[(Size + 2) * DiffStride], new int[(Size + 2) * DiffStride], new int[(Size + 2) * DiffStride]];
    private readonly int[] _extra = new int[Size], _rowWeight = new int[Size];
    private readonly uint[] _multiplier = new uint[Size];

    /// <summary>vp9_temporal_filter: writes the picture <paramref name="distance"/> pictures ahead, filtered, to the encoder's buffer.</summary>
    public void Run(int distance)
    {
        var (backward, forward) = Adjust(distance);
        _count = backward + 1 + forward;
        _centre = backward;
        for (int i = 0; i < _count; i++) _frames[_count - 1 - i] = cpi.Lookahead!.Peek(distance + forward - i)!.Image;
        var x = cpi.X;
        var cm = cpi.Cm;
        x.SetErrorPerBit(cpi.RdMultOfQIndex(QIndex));
        x.InitializeMeConsts(QIndex);
        for (int tileRow = 0; tileRow < 1 << cm.Log2TileRows; tileRow++)
            for (int tileCol = 0; tileCol < 1 << cm.Log2TileCols; tileCol++)
            {
                var tile = cm.Tile(tileRow, tileCol);
                for (int row = tile.MiRowStart >> 2; row < tile.MiRowEnd + 3 >> 2; row++) FilterRow(row, tile.MiColStart >> 2, tile.MiColEnd + 3 >> 2);
            }
        cpi.FilteredSource.ExtendBorders();
    }

    /// <summary>adjust_arnr_filter: how many pictures before and after to use, and how strongly they may differ.</summary>
    private (int Backward, int Forward) Adjust(int distance)
    {
        var o = cpi.Oxcf;
        int maxForward = Math.Max(cpi.Lookahead!.Depth - distance - 1, 0), maxBackward = Math.Max(distance, 0), boost = cpi.Rc.GfuBoost;
        int strength = o.Pass == 2 ? Math.Clamp(o.ArnrStrength + cpi.TwoPass.ArnrStrengthAdjustment, 0, 6) : o.ArnrStrength;
        int q = (int)cpi.Cm.QIndexToQ(cpi.Rc.AvgFrameQIndex[cpi.Cm.CurrentVideoFrame > 1 ? InterFrame : KeyFrame]);
        if (q <= 16) strength = Math.Max(strength - (16 - q) / 2, 0);
        int frames = Math.Min(Math.Max(o.ArnrMaxFrames, 1), boost / 150), half = frames / 2;
        _strength = Math.Min(strength, boost / 300);
        int backward, forward;
        if (Math.Min(maxForward, maxBackward) >= half) (backward, forward) = (half, (frames - 1) / 2);
        else if (maxForward < half)
        {
            forward = maxForward;
            backward = Math.Min(frames - 1 - forward, maxBackward);
        }
        else
        {
            backward = maxBackward;
            forward = Math.Min(frames - 1 - backward, maxForward);
        }
        return backward + 1 + forward <= 1 ? (0, 0) : (backward, forward);
    }

    /// <summary>vp9_temporal_filter_iterate_row_c.</summary>
    private void FilterRow(int row, int from, int to)
    {
        var x = cpi.X;
        var f = _frames[_centre];
        int cols = (f.YCropWidth + Size - 1) / Size, rows = (f.YCropHeight + Size - 1) / Size, w = Size >> f.SubX, h = Size >> f.SubY, strength = _strength;
        x.Limits.RowMin = -(row * Size + LimitExtra);
        x.Limits.RowMax = (rows - 1 - row) * Size + LimitExtra;
        Span<Mv> mvs = stackalloc Mv[4];
        Span<int> errors = stackalloc int[4], weights = stackalloc int[4];
        for (int col = from; col < to; col++)
        {
            Array.Clear(_sum);
            Array.Clear(_weight);
            x.Limits.ColMin = -(col * Size + LimitExtra);
            x.Limits.ColMax = (cols - 1 - col) * Size + LimitExtra;
            var luma = f.Plane(0);
            luma.Off += row * Size * luma.Stride + col * Size;
            // C keeps the lower strength for the rest of the row
            if (cpi.Oxcf.Content == TuneContent.Film && x.PerPixelVariance(luma, Vp9Const.Block32x32) <= 2) strength = Math.Max(0, _strength - 2);
            for (int p = 0; p < 3; p++) Load(f, p, row, col, default, p == 0 ? Size : w, p == 0 ? Size : h, _source.AsSpan(p * Pels), p == 0 ? Size : w);
            for (int i = 0; i < _count; i++)
            {
                var mv = default(Mv);
                bool whole = true;
                if (i == _centre) weights.Fill(2);
                else
                {
                    var other = _frames[i].Plane(0);
                    other.Off += row * Size * other.Stride + col * Size;
                    Match(luma, other, ref mv, mvs, errors, weights, out whole);
                    if (Math.Abs(i - _centre) is 2 or 3)
                        foreach (ref int v in weights) v = Math.Min(v, 1);
                }
                if ((weights[0] | weights[1] | weights[2] | weights[3]) == 0) continue;
                Predict(_frames[i], row, col, mv, mvs, whole, w, h);
                Accumulate(w, h, f.SubX, f.SubY, f.High ? strength + 2 * (cpi.Cm.BitDepth - 8) : strength, weights, f.High);
            }
            Store(cpi.FilteredSource, 0, row, col, Size, Size);
            Store(cpi.FilteredSource, 1, row, col, w, h);
            Store(cpi.FilteredSource, 2, row, col, w, h);
        }
    }

    /// <summary>temporal_filter_find_matching_mb_c, and how much the result counts, for the whole block or its quarters.</summary>
    private void Match(in Buf2D source, in Buf2D other, ref Mv mv, Span<Mv> mvs, Span<int> errors, Span<int> weights, out bool whole)
    {
        const int low = 10000, high = 20000;
        var x = cpi.X;
        ref var src = ref x.Planes[0].Src;
        ref var pre = ref x.Planes[0].Pre[0];
        var (oldSrc, oldPre, limits) = (src, pre, x.Limits);
        Span<int> costs = stackalloc int[5];
        int step = cpi.Sf.Mv.ReduceFirstStepSize ? 1 : 0;
        src = source;
        pre = other;
        pre.Stride = src.Stride;
        int error = (int)Search(Vp9Const.Block32x32, Size, SearchMethod.Mesh, default, default, ref mv, costs, limits, step);
        var start = new Mv(mv.Row >> 3, mv.Col >> 3);
        for (int k = 0; k < 4; k++)
        {
            int o = (k >> 1) * 16 * source.Stride + (k & 1) * 16;
            src.Off = source.Off + o;
            pre.Off = other.Off + o;
            errors[k] = (int)Search(Vp9Const.Block16x16, 16, cpi.Sf.TemporalFilterSearchMethod, mv, start, ref mvs[k], costs, limits, step);
        }
        (src, pre) = (oldSrc, oldPre);
        int error16 = errors[0] + errors[1] + errors[2] + errors[3], least = int.MaxValue, most = int.MinValue;
        foreach (int e in errors) (least, most) = (Math.Min(least, e), Math.Max(most, e));
        whole = (error * 15 < error16 << 4 && most - least < 10000) || (error * 14 < error16 << 4 && most - least < 5000);
        if (whole) weights.Fill(error < low << 2 ? 2 : error < high << 2 ? 1 : 0);
        else
            for (int k = 0; k < 4; k++) weights[k] = errors[k] < low ? 2 : errors[k] < high ? 1 : 0;
    }

    private uint Search(int bsize, int size, SearchMethod method, Mv r, Mv start, ref Mv mv, Span<int> costs, in MvLimits limits, int step)
    {
        var x = cpi.X;
        Vp9BlockCoder.SetMvSearchRange(ref x.Limits, r);
        x.ForgetVariances();
        x.FullPixelSearch(bsize, ref start, step, method, x.SadPerBit16, x.CondCosts(costs), r, out mv, 0, false);
        x.Limits = limits;
        return x.FindSubpel(x.SubpelMethod, ref mv, r, cpi.Cm.AllowHighPrecisionMv, x.ErrorPerBit, size, size, 0, cpi.Sf.Mv.SubpelSearchLevel, x.CondCosts(costs), false, out _, out _, null,
            Vp9SpeedFeatures.Use8TapsSharp);
    }

    // --- prediction with longer filters than those of the codec ---

    private static ReadOnlySpan<sbyte> Filters =>
    [
        0, 0, 0, 0, 0, 127, 0, 0, 0, 0, 0, 0, // not used, 128 does not fit
        0, 1, -2, 3, -7, 127, 8, -4, 2, -1, 1, 0,
        -1, 2, -3, 6, -13, 124, 18, -8, 4, -2, 2, -1,
        -1, 3, -4, 8, -18, 120, 28, -12, 7, -4, 2, -1,
        -1, 3, -6, 10, -21, 115, 38, -15, 8, -5, 3, -1,
        -2, 4, -6, 12, -24, 108, 49, -18, 10, -6, 3, -2,
        -2, 4, -7, 13, -25, 100, 60, -21, 11, -7, 4, -2,
        -2, 4, -7, 13, -26, 91, 71, -24, 13, -7, 4, -2,
        -2, 4, -7, 13, -25, 81, 81, -25, 13, -7, 4, -2,
        -2, 4, -7, 13, -24, 71, 91, -26, 13, -7, 4, -2,
        -2, 4, -7, 11, -21, 60, 100, -25, 13, -7, 4, -2,
        -2, 3, -6, 10, -18, 49, 108, -24, 12, -6, 4, -2,
        -1, 3, -5, 8, -15, 38, 115, -21, 10, -6, 3, -1,
        -1, 2, -4, 7, -12, 28, 120, -18, 8, -4, 3, -1,
        -1, 2, -2, 4, -8, 18, 124, -13, 6, -3, 2, -1,
        0, 1, -1, 2, -4, 8, 127, -7, 3, -2, 1, 0,
    ];

    /// <summary>temporal_filter_predictors_mb_c.</summary>
    private void Predict(VpxFrame f, int row, int col, Mv mv, ReadOnlySpan<Mv> mvs, bool whole, int w, int h)
    {
        for (int p = 0; p < 3; p++)
        {
            int pw = p == 0 ? Size : w, ph = p == 0 ? Size : h, shift = pw == Size ? 1 : 0;
            if (whole)
            {
                PredictBlock(f, p, row, col, 0, 0, mv, shift, pw, ph, pw);
                continue;
            }
            for (int k = 0; k < 4; k++) PredictBlock(f, p, row, col, (k & 1) * (pw >> 1), (k >> 1) * (ph >> 1), mvs[k], shift, pw >> 1, ph >> 1, pw);
        }
    }

    /// <summary>vp9_build_inter_predictor_12: always filters in both directions, with rounding in between.</summary>
    private void PredictBlock(VpxFrame f, int plane, int row, int col, int bx, int by, Mv mv, int shift, int w, int h, int stride)
    {
        int my = mv.Row << shift, mx = mv.Col << shift, fx = mx & 15, fy = my & 15, max = (1 << cpi.Cm.BitDepth) - 1;
        var at = new Mv(by + (my >> 4), bx + (mx >> 4));
        var dst = _pred.AsSpan(plane * Pels + by * stride + bx);
        if ((fx | fy) == 0)
        {
            Load(f, plane, row, col, at, w, h, dst, stride);
            return;
        }
        const int regionStride = Size + Taps;
        int above = fy != 0 ? 5 : 0, lines = fy != 0 ? h + Taps - 1 : h, left = fx != 0 ? 5 : 0;
        Load(f, plane, row, col, new Mv(at.Row - above, at.Col - left), fx != 0 ? w + Taps - 1 : w, lines, _region, regionStride);
        if (fy == 0) Filter(_region, regionStride, dst, stride, 1, fx, w, h, max);
        else if (fx == 0) Filter(_region, regionStride, dst, stride, regionStride, fy, w, h, max);
        else
        {
            Filter(_region, regionStride, _rows, Size, 1, fx, w, lines, max);
            Filter(_rows, Size, dst, stride, Size, fy, w, h, max);
        }
    }

    private static void Filter(ReadOnlySpan<short> src, int ss, Span<short> dst, int ds, int step, int fraction, int w, int h, int max)
    {
        var taps = Filters.Slice(fraction * Taps, Taps);
        Span<int> t = stackalloc int[Taps];
        for (int i = 0; i < Taps; i++) t[i] = taps[i];
        for (int y = 0; y < h; y++)
        {
            var s = src[(y * ss)..];
            var d = dst.Slice(y * ds, w);
            for (int x = 0; x < d.Length; x += 8)
            {
                var sum = Vector256.Create(64);
                for (int k = 0; k < Taps; k++) sum += Vector256.WidenLower(Vector256.Create(Vector128.Create(s.Slice(x + k * step, 8)), default)) * t[k];
                sum = Vector256.Min(Vector256.Max(sum >> 7, Vector256<int>.Zero), Vector256.Create(max));
                Vector128.Narrow(sum.GetLower(), sum.GetUpper()).CopyTo(d.Slice(x, 8));
            }
        }
    }

    /// <summary>Copies samples of a picture, at an offset from a block, as 16 bit numbers.</summary>
    private static void Load(VpxFrame f, int plane, int row, int col, Mv offset, int w, int h, Span<short> dst, int stride)
    {
        var p = f.Plane(plane);
        int blockW = plane == 0 ? Size : Size >> f.SubX, blockH = plane == 0 ? Size : Size >> f.SubY;
        int at = p.Off + (row * blockH + offset.Row) * p.Stride + col * blockW + offset.Col;
        for (int y = 0; y < h; y++, at += p.Stride)
        {
            var d = dst.Slice(y * stride, w);
            int x = 0;
            if (f.High)
            {
                ReadOnlySpan<byte> s = f.Data.AsSpan(2 * at, 2 * w);
                for (; x <= w - 8; x += 8) Vector128.Create(s.Slice(2 * x, 16)).AsInt16().CopyTo(d[x..]);
                for (; x < w; x++) d[x] = BinaryPrimitives.ReadInt16LittleEndian(s[(2 * x)..]);
            }
            else
            {
                ReadOnlySpan<byte> s = f.Data.AsSpan(at, w);
                for (; x <= w - 16; x += 16) Vector256.WidenLower(Vector256.Create(Vector128.Create(s.Slice(x, 16)), default)).AsInt16().CopyTo(d[x..]);
                for (; x < w; x++) d[x] = s[x];
            }
        }
    }

    // --- averaging ---

    /// <summary>
    /// vp9_apply_temporal_filter_c and vp9_highbd_apply_temporal_filter_c: a predicted sample counts the more, the smaller the squared differences around it
    /// (of its own plane) and at its position (of the other planes) are.
    /// </summary>
    private void Accumulate(int w, int h, int subX, int subY, int strength, ReadOnlySpan<int> weights, bool high)
    {
        for (int p = 0; p < 3; p++)
        {
            int pw = p == 0 ? Size : w, ph = p == 0 ? Size : h;
            ReadOnlySpan<short> a = _source.AsSpan(p * Pels, pw * ph), b = _pred.AsSpan(p * Pels, pw * ph);
            for (int y = 0; y < ph; y++)
            {
                var d = _diff[p].AsSpan((y + 1) * DiffStride, DiffStride);
                for (int x = 0; x < pw; x += 8)
                {
                    var v = Vector128.Create(a.Slice(y * pw + x, 8)) - Vector128.Create(b.Slice(y * pw + x, 8));
                    var wide = Vector256.WidenLower(Vector256.Create(v, default));
                    (wide * wide).CopyTo(d[(x + 1)..]);
                }
                d[pw + 1] = 0;
            }
            _diff[p].AsSpan((ph + 1) * DiffStride, DiffStride).Clear();
        }
        int perChroma = (1 + subX) * (1 + subY);
        for (int p = 0; p < 3; p++)
        {
            int pw = p == 0 ? Size : w, ph = p == 0 ? Size : h;
            var d = _diff[p];
            for (int y = 0; y < ph; y++)
            {
                if (p == 0) ChromaDifference(y >> subY, subX, w);
                else LumaDifference(y << subY, subX, subY, w);
                int rows = 1 + (y > 0 ? 1 : 0) + (y < ph - 1 ? 1 : 0), more = p == 0 ? 2 : perChroma;
                var m = _multiplier.AsSpan(0, pw);
                m.Fill(Multiplier(3 * rows + more, high));
                m[0] = m[^1] = Multiplier(2 * rows + more, high);
                var fw = _rowWeight.AsSpan(0, pw);
                int half = y < ph / 2 ? 0 : 2;
                fw[..(pw / 2)].Fill(weights[half]);
                fw[(pw / 2)..].Fill(weights[half + 1]);
                int o = p * Pels + y * pw;
                AddRow(d.AsSpan(y * DiffStride, 3 * DiffStride), _extra, m, fw, _pred.AsSpan(o, pw), _sum.AsSpan(o, pw), _weight.AsSpan(o, pw), strength, high);
            }
        }
    }

    /// <summary>2^16 (or 2^32) times 3 divided by the number of differences in a sum.</summary>
    private static uint Multiplier(int n, bool high) => high
        ? n switch { 4 => 3221225472, 5 => 2576980378, 6 => 2147483648, 7 => 1840700270, 8 => 1610612736, 9 => 1431655766, 10 => 1288490189, 11 => 1171354718, _ => 991146300 }
        : n switch { 4 => 49152, 5 => 39322, 6 => 32768, 7 => 28087, 8 => 24576, 9 => 21846, 10 => 19661, 11 => 17874, _ => 15124 };

    /// <summary>For a row of luma: the differences of both chroma planes at the position of each sample.</summary>
    private void ChromaDifference(int row, int subX, int w)
    {
        ReadOnlySpan<int> u = _diff[1].AsSpan((row + 1) * DiffStride + 1, w), v = _diff[2].AsSpan((row + 1) * DiffStride + 1, w);
        if (subX == 0)
            for (int i = 0; i < u.Length; i++) _extra[i] = u[i] + v[i];
        else
            for (int i = 0; i < u.Length; i++) _extra[2 * i] = _extra[2 * i + 1] = u[i] + v[i];
    }

    /// <summary>For a row of chroma: the sum of the luma differences that belong to a sample.</summary>
    private void LumaDifference(int row, int subX, int subY, int w)
    {
        var o = _extra.AsSpan(0, w);
        o.Clear();
        for (int y = 0; y <= subY; y++)
        {
            ReadOnlySpan<int> d = _diff[0].AsSpan((row + y + 1) * DiffStride + 1, Size);
            for (int i = 0; i < o.Length; i++) o[i] += subX == 0 ? d[i] : d[2 * i] + d[2 * i + 1];
        }
    }

    private static void AddRow(ReadOnlySpan<int> diff, ReadOnlySpan<int> extra, ReadOnlySpan<uint> multiplier, ReadOnlySpan<int> filter, ReadOnlySpan<short> pred, Span<int> sum, Span<int> weight,
        int strength, bool high)
    {
        var round = Vector256.Create(1 << strength >> 1);
        for (int x = 0; x < pred.Length; x += 8)
        {
            var s = Vector256.Create(extra.Slice(x, 8));
            for (int r = 0; r < 3 * DiffStride; r += DiffStride)
                s += Vector256.Create(diff.Slice(r + x, 8)) + Vector256.Create(diff.Slice(r + x + 1, 8)) + Vector256.Create(diff.Slice(r + x + 2, 8));
            var m = Vector256.Create(multiplier.Slice(x, 8));
            Vector256<uint> mod;
            if (high)
            {
                var (sl, sh) = Vector256.Widen(s.AsUInt32());
                var (ml, mh) = Vector256.Widen(m);
                mod = Vector256.Narrow((sl * ml) >> 32, (sh * mh) >> 32);
            }
            else mod = (Vector256.Min(s.AsUInt32(), Vector256.Create((uint)ushort.MaxValue)) * m) >> 16;
            var v = (Vector256.Create(16) - Vector256.Min((mod.AsInt32() + round) >> strength, Vector256.Create(16))) * Vector256.Create(filter.Slice(x, 8));
            (Vector256.Create((ReadOnlySpan<int>)weight.Slice(x, 8)) + v).CopyTo(weight.Slice(x, 8));
            var samples = Vector256.WidenLower(Vector256.Create(Vector128.Create(pred.Slice(x, 8)), default));
            (Vector256.Create((ReadOnlySpan<int>)sum.Slice(x, 8)) + v * samples).CopyTo(sum.Slice(x, 8));
        }
    }

    private static readonly uint[] s_divide = MakeDivide();

    /// <summary>vp9_temporal_filter_init.</summary>
    private static uint[] MakeDivide()
    {
        var t = new uint[512];
        for (int i = 1; i < t.Length; i++) t[i] = (uint)(0x80000 / i);
        return t;
    }

    private void Store(VpxFrame f, int plane, int row, int col, int w, int h)
    {
        var p = f.Plane(plane);
        for (int y = 0; y < h; y++)
        {
            ReadOnlySpan<int> sum = _sum.AsSpan(plane * Pels + y * w, w), weight = _weight.AsSpan(plane * Pels + y * w, w);
            int at = p.Off + (row * h + y) * p.Stride + col * w;
            var d = f.Data.AsSpan(at << f.SampleShift, w << f.SampleShift);
            for (int i = 0; i < sum.Length; i++)
            {
                uint v = ((uint)sum[i] + (uint)(weight[i] >> 1)) * s_divide[weight[i] & 511] >> 19;
                if (!f.High) d[i] = (byte)v;
                else (d[2 * i], d[2 * i + 1]) = ((byte)v, (byte)(v >> 8));
            }
        }
    }
}
