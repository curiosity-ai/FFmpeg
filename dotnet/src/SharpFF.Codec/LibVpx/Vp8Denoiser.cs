// Port of libvpx vp8/encoder/denoising.c and of what vp8/encoder/onyx_if.c does for it (BSD-3-Clause; Copyright (c) 2012 The WebM project authors).
using static SharpFF.Codec.LibVpx.Vp8Const;

namespace SharpFF.Codec.LibVpx;

/// <summary>VP8_DENOISER: a temporal filter for noise. For each reference it keeps the denoised source.</summary>
internal sealed class Vp8Denoiser
{
    public const int OnY = 1, OnYuv = 2, OnYuvAggressive = 3;
    /// <summary>What was done to a macroblock.</summary>
    public const byte NoFilter = 0, FilterZeroMv = 1, FilterNonZeroMv = 2;
    public const int NoiseMotionThreshold = 25 * 25, SseDiffThreshold = 16 * 16 * 20;
    private const int MotionMagnitude = 8 * 3;

    private readonly Vp8Encoder _enc;
    /// <summary>The denoised source for each reference; the entry of no reference is that of the current picture.</summary>
    public readonly VpxFrame[] RunningAverage = [new(), new(), new(), new()];
    /// <summary>The motion compensated average.</summary>
    public readonly VpxFrame Compensated = new();
    private readonly VpxFrame _lastSource = new();
    public readonly byte[] State;
    public int Mode;
    public int SseScale, MotionScale, IncreaseScale, MvBias, QpThresh;
    public uint PickModeMvBias, ConsecZeroLast;
    public int NmseSourceDiff, AggressiveThreshold = 80;
    private int _nmseCount, _qpAverage;
    private readonly int _bitrateThreshold = 400000;

    public Vp8Denoiser(Vp8Encoder enc, int mode)
    {
        _enc = enc;
        int w = enc.Oxcf.Width + 15 & ~15, h = enc.Oxcf.Height + 15 & ~15;
        foreach (var f in RunningAverage) f.Allocate(w, h, 1, 1, false, Border, 16);
        Compensated.Allocate(w, h, 1, 1, false, Border, 16);
        _lastSource.Allocate(w, h, 1, 1, false, Border, 16);
        State = new byte[enc.Mbs];
        SetParameters(mode);
        (_bitrateThreshold, AggressiveThreshold) = (w * h) switch
        {
            > 1280 * 720 => (3000000, 200),
            > 960 * 540 => (1200000, 120),
            > 640 * 480 => (600000, 100),
            _ => (400000, 80),
        };
    }

    /// <summary>vp8_denoiser_set_parameters.</summary>
    public void SetParameters(int mode)
    {
        Mode = mode is OnY or OnYuvAggressive ? mode : OnYuv;
        (SseScale, MotionScale, IncreaseScale, MvBias, PickModeMvBias, QpThresh, ConsecZeroLast) = Mode == OnYuvAggressive ? (2, 16, 1, 60, 75u, 80, 15u) : (1, 8, 0, 95, 100u, 0, uint.MaxValue);
    }

    /// <summary>The part of update_reference_frames about the denoiser.</summary>
    public void UpdateReferences(bool key, bool alt, bool golden, bool last, bool keepSource)
    {
        var source = _enc.Source!;
        var current = RunningAverage[IntraFrame];
        if (key)
            for (int i = LastFrame; i <= AltrefFrame; i++) RunningAverage[i].CopyFrom(source);
        else
        {
            current.ExtendBorders();
            if (alt) RunningAverage[AltrefFrame].CopyFrom(current);
            if (golden) RunningAverage[GoldenFrame].CopyFrom(current);
            if (last) RunningAverage[LastFrame].CopyFrom(current);
        }
        if (keepSource) _lastSource.CopyFrom(source);
    }

    /// <summary>measure_square_diff_partial, of a quarter of the macroblocks.</summary>
    public int PartialSourceError(VpxFrame source)
    {
        var a = RunningAverage[IntraFrame];
        int total = 0, blocks = 0;
        for (int row = 0; row < _enc.MbRows; row += 2)
            for (int col = 0; col < _enc.MbCols; col += 2)
            {
                if (_enc.ConsecZeroLast[row * _enc.MbCols + col] < 10) continue;
                total += (int)VpxDsp.Mse(a.Data, a.YOff + 16 * (row * a.YStride + col), a.YStride, source.Data, source.YOff + 16 * (row * source.YStride + col), source.YStride, 16, 16);
                blocks++;
            }
        return blocks > _enc.Mbs >> 4 ? total / blocks : 0;
    }

    private static readonly byte[] s_grey = MakeGrey();

    private static byte[] MakeGrey()
    {
        var b = new byte[32];
        Array.Fill(b, (byte)128);
        return b;
    }

    /// <summary>process_denoiser_mode_change: chooses how strong to filter by the noise.</summary>
    public void ChooseMode(VpxFrame source, int q, double frameRate, int bandwidth)
    {
        int total = 0, blocks = 0, least = 12 / _enc.Oxcf.NumberOfLayers, height = _enc.Oxcf.Height, width = _enc.Oxcf.Width;
        for (int i = 0; i < height; i += 32)
            for (int j = 0; j < width; j += 32)
            {
                if (_enc.ConsecZeroLast[(i >> 4) * _enc.MbCols + (j >> 4)] < least) continue;
                int s = source.YOff + i * source.YStride + j;
                uint variance = VpxDsp.Variance(source.Data, s, source.YStride, _lastSource.Data, _lastSource.YOff + i * _lastSource.YStride + j, _lastSource.YStride, 16, 16, out uint sse);
                if (sse - variance >= 128) continue;
                uint activity = VpxDsp.Variance(source.Data, s, source.YStride, s_grey, 0, 0, 16, 16, out _);
                if (activity > 0) total += (int)(sse / activity);
                blocks++;
            }
        total = total * (frameRate < 25 ? 80 : 100) / 100;
        if (total > 0 && blocks > _enc.Mbs >> 4)
        {
            total = (total << 8) / blocks;
            (NmseSourceDiff, _qpAverage) = _nmseCount == 0 ? (total, q) : (total + 3 * NmseSourceDiff >> 2, q + 3 * _qpAverage >> 2);
            _nmseCount++;
        }
        if (_nmseCount != 20) return;
        if (Mode == OnYuv && NmseSourceDiff > AggressiveThreshold && _qpAverage < 80 && bandwidth > _bitrateThreshold) SetParameters(OnYuvAggressive);
        else if (Mode == OnYuvAggressive && (NmseSourceDiff < AggressiveThreshold || _qpAverage > 128 || bandwidth < _bitrateThreshold)) SetParameters(OnYuv);
        NmseSourceDiff = _qpAverage = _nmseCount = 0;
    }

    /// <summary>
    /// vp8_denoiser_filter for blocks of 16 samples and vp8_denoiser_filter_uv for those of 8: moves the source towards the average, writing the result
    /// to both the current average and the source. Returns false when the picture changed too much.
    /// </summary>
    public static bool Filter(byte[] mc, int m, int ms, byte[] average, int a, int stride, byte[] source, int s, int ss, int size, uint motion, bool increase)
    {
        bool luma = size == 16;
        int near = 3, small = 3, middle = 4, large = 6, limit = luma ? increase ? 600 : 512 : increase ? 128 : 96;
        if (motion <= MotionMagnitude)
        {
            int more = increase ? 2 : 1;
            if (increase) near++;
            (small, middle, large) = (small + more, middle + more, large + more);
        }
        if (!luma)
        {
            int sum = 0;
            for (int r = 0; r < size; r++)
                foreach (byte v in source.AsSpan(s + r * ss, size)) sum += v;
            if (Math.Abs(sum - 128 * 64) < 8 * 8 * 8) return false;
        }
        Span<int> columns = stackalloc int[16];
        columns.Clear();
        for (int r = 0; r < size; r++)
        {
            var mr = mc.AsSpan(m + r * ms, size);
            var ar = average.AsSpan(a + r * stride, size);
            var sr = source.AsSpan(s + r * ss, size);
            for (int c = 0; c < ar.Length; c++)
            {
                int d = mr[c] - sr[c], size1 = Math.Abs(d);
                if (size1 > near)
                {
                    size1 = size1 <= 7 ? small : size1 <= 15 ? middle : large;
                    d = d > 0 ? size1 : -size1;
                    ar[c] = (byte)Math.Clamp(sr[c] + d, 0, 255);
                }
                else ar[c] = mr[c];
                columns[c] += d;
            }
        }
        int total = Total(columns, luma);
        if (Math.Abs(total) > limit)
        {
            // not all of the change is wanted
            int delta = (Math.Abs(total) - limit >> 8) + 1;
            if (delta >= 4) return false;
            for (int r = 0; r < size; r++)
            {
                var mr = mc.AsSpan(m + r * ms, size);
                var ar = average.AsSpan(a + r * stride, size);
                var sr = source.AsSpan(s + r * ss, size);
                for (int c = 0; c < ar.Length; c++)
                {
                    int d = Math.Clamp(mr[c] - sr[c], -delta, delta);
                    ar[c] = (byte)Math.Clamp(ar[c] - d, 0, 255);
                    columns[c] -= d;
                }
            }
            if (Math.Abs(Total(columns, luma)) > limit) return false;
        }
        Vpx.Vp8Mc.Copy(source, s, ss, average, a, stride, size, size);
        return true;
    }

    private static int Total(Span<int> columns, bool luma)
    {
        int total = 0;
        foreach (ref int c in columns)
        {
            // the vector code of libvpx adds up bytes; the limit stays for the second round
            if (luma) c = Math.Min(c, 127);
            total += c;
        }
        return total;
    }
}
