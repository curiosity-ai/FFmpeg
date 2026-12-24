// Port of LAME libmp3lame/vbrquantize.c (LGPL-2.0-or-later; Copyright (c) 1999-2000 Mark Taylor, 2000-2012 Robert Hegemann).
using System.Runtime.CompilerServices;

namespace FFmpeg.Codec.Lame;

/// <summary>
/// The VBR quantizer: finds the largest step for each band that keeps the noise below its limit, turns the steps into gain and
/// scale factors and only gives up quality if the frame gets too large.
/// </summary>
internal sealed class LameVbrQuantizer
{
    private const int MaxBands = LameGranule.MaxBands, MaxChannelBits = 4095, MaxGranuleBits = 7680;

    private readonly LameConfig _cfg;
    private readonly LameBitCounter _counter;
    private readonly LameGranule[] _granules;
    private readonly bool[] _scfsi;
    /// <summary>|x|^(3/4) of all granules, 576 values each.</summary>
    private readonly float[] _xr34;
    // per granule and channel: gain wished for each band and the smallest that can represent it
    private readonly int[][] _gain, _minGain;
    private readonly int[] _minGainAll;
    private readonly LameQuad[] _minGainWindow;
    private readonly int[] _work = new int[MaxBands], _scaled = new int[MaxBands];
    private readonly float[] _noise = new float[256];

    public LameVbrQuantizer(LameConfig cfg, LameBitCounter counter, LameGranule[] granules, float[] xr34, bool[] scfsi)
    {
        _cfg = cfg;
        _counter = counter;
        _granules = granules;
        _scfsi = scfsi;
        int n = granules.Length;
        _xr34 = xr34;
        _gain = new int[n][];
        _minGain = new int[n][];
        _minGainAll = new int[n];
        _minGainWindow = new LameQuad[n];
        for (int i = 0; i < n; i++)
        {
            _gain[i] = new int[MaxBands];
            _minGain[i] = new int[MaxBands];
        }
    }

    private static ReadOnlySpan<byte> RangeShort =>
    [
        15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15,
        7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 0, 0, 0,
    ];
    private static ReadOnlySpan<byte> RangeLong => [15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 0];
    private static ReadOnlySpan<byte> RangeLongMpeg2 => [7, 7, 7, 7, 7, 7, 3, 3, 3, 3, 3, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];

    /// <summary>
    /// Quantizes all granules and returns the bits used, at most the sum of <paramref name="maxBits"/>. A maximum of 0 means silence.
    /// </summary>
    public int EncodeFrame(ReadOnlySpan<float> xmin, ReadOnlySpan<int> maxBits)
    {
        int n = _granules.Length, maxFrame = 0, used = 0;
        Span<int> use = stackalloc int[4], limit = stackalloc int[4];
        foreach (int b in maxBits) maxFrame += b;
        for (int i = 0; i < n; i++)
        {
            if (maxBits[i] <= 0) continue;
            int max = FindGains(i, xmin.Slice(i * MaxBands, MaxBands));
            Allocate(i, _gain[i], max);
        }
        for (int i = 0; i < n; i++)
        {
            if (maxBits[i] > 0)
            {
                _granules[i].Quant.AsSpan().Clear();
                QuantizeAndCount(i);
            }
            used += use[i] = Finish(i);
        }

        int channels = _cfg.Channels;
        bool ok = used <= maxFrame;
        for (int i = 0; i < n; i += channels)
        {
            int sum = 0;
            for (int ch = 0; ch < channels; ch++)
            {
                ok &= use[i + ch] <= MaxChannelBits;
                sum += use[i + ch];
            }
            ok &= sum <= MaxGranuleBits;
        }
        if (ok) return used;

        Distribute(use, limit, maxBits, maxFrame);
        _scfsi.AsSpan().Clear();
        foreach (var g in _granules) g.Side.ScalefacCompress = 0;
        used = 0;
        for (int i = 0; i < n; i++)
        {
            if (maxBits[i] > 0)
            {
                int cut = _granules[i].Side.GlobalGain;
                foreach (ref int gain in _gain[i].AsSpan()) gain = Math.Min(gain, cut);
                FitInto(i, limit[i]);
            }
            used += Finish(i);
        }
        if (used <= maxFrame) return used;
        throw new InvalidOperationException($"libmp3lame: VBR frame of {used} bits, {maxFrame} allowed");
    }

    /// <summary>The frame is too large: decides how many bits each granule and channel may use.</summary>
    private void Distribute(ReadOnlySpan<int> use, Span<int> limit, ReadOnlySpan<int> maxBits, int maxFrame)
    {
        int channels = _cfg.Channels, granules = _cfg.Granules, n = _granules.Length, sumFrame = 0;
        Span<int> useGranule = stackalloc int[2], limitGranule = stackalloc int[2];
        limitGranule.Clear();
        for (int gr = 0; gr < granules; gr++)
        {
            Span<int> l = limit.Slice(gr * channels, channels);
            ReadOnlySpan<int> u = use.Slice(gr * channels, channels);
            useGranule[gr] = Sum(u);
            for (int ch = 0; ch < channels; ch++) l[ch] = Math.Min(u[ch], MaxChannelBits);
            limitGranule[gr] = Sum(l);
            if (limitGranule[gr] > MaxGranuleBits)
            {
                Share(l, MaxGranuleBits, true);
                Balance(l, u, 32, MaxChannelBits);
                limitGranule[gr] = Sum(l);
            }
            sumFrame += limitGranule[gr];
        }
        if (sumFrame > maxFrame)
        {
            Share(limitGranule[..granules], maxFrame, false);
            Balance(limitGranule[..granules], useGranule[..granules], 125, MaxGranuleBits);
            for (int gr = 0; gr < granules; gr++)
            {
                Span<int> l = limit.Slice(gr * channels, channels);
                Share(l, limitGranule[gr], false);
                Balance(l, use.Slice(gr * channels, channels), 32, MaxChannelBits);
            }
        }
        bool ok = true;
        sumFrame = 0;
        for (int gr = 0; gr < granules; gr++)
        {
            Span<int> l = limit.Slice(gr * channels, channels);
            foreach (int b in l) ok &= b <= MaxChannelBits;
            int sum = Sum(l);
            ok &= sum <= MaxGranuleBits;
            sumFrame += sum;
        }
        if (!ok || sumFrame > maxFrame) maxBits[..n].CopyTo(limit);

        static int Sum(ReadOnlySpan<int> v)
        {
            int s = 0;
            foreach (int x in v) s += x;
            return s;
        }

        // in proportion to the root of the wish, or the fourth root
        static void Share(Span<int> l, int total, bool fourth)
        {
            Span<float> f = stackalloc float[2];
            float s = 0;
            for (int i = 0; i < l.Length; i++)
            {
                f[i] = l[i] <= 0 ? 0 : (float)(fourth ? Math.Sqrt(Math.Sqrt(l[i])) : Math.Sqrt(l[i]));
                if (l[i] > 0) s += f[i];
            }
            for (int i = 0; i < l.Length; i++) l[i] = s > 0 ? (int)(total * f[i] / s) : 0;
        }

        // what one does not need goes to the other
        static void Balance(Span<int> l, ReadOnlySpan<int> wish, int margin, int max)
        {
            if (l.Length < 2) return;
            for (int i = 0; i < 2; i++)
            {
                int m = wish[i] + margin;
                if (l[i] <= m) continue;
                l[1 - i] += l[i] - m;
                l[i] = m;
            }
            l[0] = Math.Min(l[0], max);
            l[1] = Math.Min(l[1], max);
        }
    }

    /// <summary>The smallest gain at which all values can be represented.</summary>
    private static int LowestGain(float xr34)
    {
        int ok = 255, gain = 128, step = 64;
        for (int i = 0; i < 8; i++, step >>= 1)
        {
            if (LameQuantization.InverseStep34(gain) * xr34 <= LameBitCounter.MaxValue)
            {
                ok = gain;
                gain = (byte)(gain - step);
            }
            else gain = (byte)(gain + step);
        }
        if (ok == 255 && !(LameQuantization.InverseStep34(255) * xr34 <= LameBitCounter.MaxValue)) throw LameQuantization.TooLoud();
        return ok;
    }

    private int FindGains(int index, ReadOnlySpan<float> xmin)
    {
        var g = _granules[index];
        int[] gains = _gain[index], minGains = _minGain[index];
        ReadOnlySpan<float> xr = g.Xr, xr34 = _xr34.AsSpan(index * 576, 576);
        int last = g.Side.MaxNonzero, max = 0, highest = -1, b = 0;
        int lowest = 0;
        LameQuad lowestOfWindow = default;
        for (int j = 0; j <= last; b++)
        {
            int width = g.Width[b], count = Math.Min(width, last - j + 1), gain;
            int min = LowestGain(LameQuantization.Max(xr34.Slice(j, count)));
            minGains[b] = min;
            lowest = Math.Max(lowest, min);
            lowestOfWindow[b % 3] = Math.Max(lowestOfWindow[b % 3], min);
            // bands of 8 kHz without scale factors have a width of 2
            if (b < g.PsyMax && width > 2)
            {
                if (g.EnergyAboveLimit[b])
                {
                    gain = _cfg.GuessScalefactors ? Guess(xmin[b], count, min) : Find(xr.Slice(j, count), xr34.Slice(j, count), xmin[b], min);
                    max = Math.Max(max, gain);
                    if (gain < 255) highest = Math.Max(highest, gain);
                }
                else max = gain = 255;
            }
            else gain = max = Math.Max(max, min);
            gains[b] = gain;
            j += width;
        }
        for (; b < MaxBands; b++)
        {
            gains[b] = max;
            minGains[b] = 0;
        }
        _minGainAll[index] = lowest;
        _minGainWindow[index] = lowestOfWindow;
        if (highest < 0) return max;
        foreach (ref int gain in gains.AsSpan())
            if (gain == 255) gain = highest;
        return highest;
    }

    private static int Guess(float xmin, int width, int min)
    {
        int guess = 210 + (int)(5.799142446f * MathF.Log10(xmin / width) - .5f);
        return guess < min ? min : Math.Min(guess, 255);
    }

    /// <summary>The largest gain whose noise, and that of both neighbours, is allowed.</summary>
    private int Find(ReadOnlySpan<float> xr, ReadOnlySpan<float> xr34, float xmin, int min)
    {
        Span<float> known = _noise;
        known.Fill(-1);
        int gain = 128, ok = -1;
        for (int step = 64, i = 0; i < 8; i++, step >>= 1)
        {
            if (gain <= min) gain = (byte)(gain + step);
            else if (TooLoud(gain, xr, xr34, known) || gain < 255 && TooLoud(gain + 1, xr, xr34, known) || TooLoud(gain - 1, xr, xr34, known))
                gain = (byte)(gain - step);
            else
            {
                ok = gain;
                gain = (byte)(gain + step);
            }
        }
        if (ok >= 0) gain = ok;
        return Math.Max(gain, min);

        bool TooLoud(int s, ReadOnlySpan<float> x, ReadOnlySpan<float> x34, Span<float> cache)
        {
            if (cache[s] < 0) cache[s] = LameQuantization.Noise(x, x34, s, xmin);
            return xmin < cache[s];
        }
    }

    private int QuantizeAndCount(int index)
    {
        var g = _granules[index];
        ref LameSideInfo gi = ref g.Side;
        ReadOnlySpan<float> xr34 = _xr34.AsSpan(index * 576, 576);
        int shift = gi.ScalefacScale ? 2 : 1, last = gi.MaxNonzero;
        for (int b = 0, j = 0; j <= last; j += g.Width[b++])
        {
            int s = ((gi.Scalefac[b] + (gi.Preflag ? LameTables.PreTab[b] : 0)) << shift) + gi.SubblockGain[g.Window[b]] * 8;
            int count = Math.Min(g.Width[b], last - j + 1);
            LameQuantization.Quantize(xr34.Slice(j, count), g.Quant.AsSpan(j, count), LameQuantization.InverseStep34((byte)(gi.GlobalGain - s)));
        }
        return gi.Part23Length = _counter.Count(g, g.Quant, ref gi, null);
    }

    private int Finish(int index)
    {
        var g = _granules[index];
        int ch = index % _cfg.Channels;
        _counter.StoreBest(g, index >= _cfg.Channels ? _granules[ch] : null, _scfsi.AsSpan(ch * 4, 4));
        if (_cfg.BestHuffman) _counter.DivideBest(g);
        return g.Side.Part23Length + g.Side.Part2Length;
    }

    /// <summary>From gains per band to global gain, subblock gains and scale factors.</summary>
    private void Allocate(int index, ReadOnlySpan<int> gains, int max)
    {
        var g = _granules[index];
        if (g.IsShort) AllocateShort(index, g, ref g.Side, gains, max);
        else AllocateLong(index, g, ref g.Side, gains, max);
        if (!_counter.CountScalefactors(g, ref g.Side)) throw new InvalidOperationException("libmp3lame: VBR scale factors out of range");
    }

    private void AllocateShort(int index, LameGranule g, ref LameSideInfo gi, ReadOnlySpan<int> gains, int max)
    {
        int over0 = 0, over1 = 0, delta = 0;
        for (int b = 0; b < g.PsyMax; b++)
        {
            int v = max - gains[b];
            delta = Math.Max(delta, v);
            over0 = Math.Max(over0, v - (4 * 14 + 2 * RangeShort[b]));
            over1 = Math.Max(over1, v - (4 * 14 + 4 * RangeShort[b]));
        }
        int mover = _cfg.NoiseShaping == 2 ? Math.Min(over0, over1) : over0;
        max -= Math.Min(delta, mover);
        if (over0 == mover) gi.ScalefacScale = false;
        else if (over1 == mover) gi.ScalefacScale = true;
        max = Math.Max(max, _minGainAll[index]);
        gi.GlobalGain = Math.Clamp(max, 0, 255);
        Span<int> sf = _scaled;
        for (int b = 0; b < sf.Length; b++) sf[b] = gains[b] - max;
        SetSubblockGain(g, ref gi, _minGainWindow[index], sf);
        SetScalefactors(g, ref gi, _minGain[index], sf, RangeShort);
    }

    private static void SetSubblockGain(LameGranule g, ref LameSideInfo gi, in LameQuad minGain, Span<int> sf)
    {
        int shift = gi.ScalefacScale ? 2 : 1, split = Math.Min(18, g.PsyMax), lowest = 7;
        for (int w = 0; w < 3; w++)
        {
            int max1 = 0, max2 = 0, min = 1000, b = w;
            for (; b < split; b += 3)
            {
                max1 = Math.Max(max1, -sf[b]);
                min = Math.Min(min, -sf[b]);
            }
            for (; b < sf.Length; b += 3)
            {
                max2 = Math.Max(max2, -sf[b]);
                min = Math.Min(min, -sf[b]);
            }
            // as little as possible, so that the scale factors can do the rest
            int max = Math.Max(max1 - (15 << shift), max2 - (7 << shift)), gain = min > 0 ? min >> 3 : 0;
            if (max > 0) gain = Math.Max(gain, (max + 7) >> 3);
            if (gain > 0 && minGain[w] > gi.GlobalGain - gain * 8) gain = (gi.GlobalGain - minGain[w]) >> 3;
            gain = Math.Min(gain, 7);
            gi.SubblockGain[w] = gain;
            lowest = Math.Min(lowest, gain);
        }
        for (int b = 0; b < sf.Length; b++) sf[b] += gi.SubblockGain[b % 3] * 8;
        if (lowest <= 0) return;
        for (int w = 0; w < 3; w++) gi.SubblockGain[w] -= lowest;
        gi.GlobalGain -= lowest * 8;
    }

    private static void SetScalefactors(LameGranule g, ref LameSideInfo gi, ReadOnlySpan<int> minGain, Span<int> sf, ReadOnlySpan<byte> range)
    {
        int shift = gi.ScalefacScale ? 2 : 1, step = 1 << shift;
        ReadOnlySpan<byte> preTab = LameTables.PreTab;
        if (gi.Preflag)
            for (int b = 11; b < g.SfbMax; b++) sf[b] += preTab[b] * step;
        Span<int> scalefac = gi.Scalefac;
        scalefac.Clear();
        for (int b = 0; b < g.SfbMax; b++)
        {
            if (sf[b] >= 0) continue;
            int gain = gi.GlobalGain - gi.SubblockGain[g.Window[b]] * 8 - (gi.Preflag ? preTab[b] : 0) * step, room = gain - minGain[b];
            int s = Math.Min((step - 1 - sf[b]) >> shift, range[b]);
            if (s > 0 && s << shift > room) s = room >> shift;
            scalefac[b] = s;
        }
    }

    private void AllocateLong(int index, LameGranule g, ref LameSideInfo gi, ReadOnlySpan<int> gains, int max)
    {
        ReadOnlySpan<byte> preTab = LameTables.PreTab, rangePre = _cfg.Granules == 2 ? RangeLong : RangeLongMpeg2;
        ReadOnlySpan<int> minGain = _minGain[index];
        int minAll = _minGainAll[index];
        // by how much the bands exceed the range of the scale factors: with small and large steps, without and with preflag
        int over0 = 0, over1 = 0, over0Pre = 0, over1Pre = 0, delta = 0;
        for (int b = 0; b < g.PsyMax; b++)
        {
            int v = max - gains[b];
            delta = Math.Max(delta, v);
            over0 = Math.Max(over0, v - 2 * RangeLong[b]);
            over1 = Math.Max(over1, v - 4 * RangeLong[b]);
            over0Pre = Math.Max(over0Pre, v - 2 * (rangePre[b] + preTab[b]));
            over1Pre = Math.Max(over1Pre, v - 4 * (rangePre[b] + preTab[b]));
        }
        bool pre0 = PreflagFits(max - over0Pre, 2, minGain), pre1 = pre0 && PreflagFits(max - over1Pre, 4, minGain);
        if (!pre0) over0Pre = over0;
        if (!pre1) over1Pre = over1;
        if (_cfg.NoiseShaping != 2)
        {
            over1 = over0;
            over1Pre = over0Pre;
        }
        int mover = Math.Min(Math.Min(over0, over0Pre), Math.Min(over1, over1Pre));
        max = Math.Max(max - Math.Min(delta, mover), minAll);
        gi.ScalefacScale = over0 != mover && over0Pre != mover;
        gi.Preflag = over0 != mover && (over0Pre == mover || over1 != mover);
        gi.GlobalGain = Math.Clamp(max, 0, 255);
        Span<int> sf = _scaled;
        for (int b = 0; b < sf.Length; b++) sf[b] = gains[b] - max;
        SetScalefactors(g, ref gi, minGain, sf, gi.Preflag ? rangePre : RangeLong);

        bool PreflagFits(int gain, int step, ReadOnlySpan<int> minGains)
        {
            gain = Math.Max(gain, minAll);
            ReadOnlySpan<byte> pre = LameTables.PreTab;
            for (int b = 0; b < g.PsyMax; b++)
                if (gain - minGains[b] - step * pre[b] <= 0) return false;
            return true;
        }
    }

    /// <summary>Tries other gains; returns the bits with the scale factors.</summary>
    private int Try(int index, ReadOnlySpan<int> gains, int max)
    {
        Allocate(index, gains, max);
        return QuantizeAndCount(index) + _granules[index].Side.Part2Length;
    }

    /// <summary>Brings the steps of the bands closer to each other and then makes all larger, until the granule fits.</summary>
    private void FitInto(int index, int target)
    {
        ReadOnlySpan<int> gains = _gain[index];
        int depth = 0;
        foreach (int gain in gains) depth = Math.Max(depth, 255 - gain);
        int p = _granules[index].Side.GlobalGain;
        if (Bisect(index, gains, depth, p, false, target)) return;
        if (Bisect(index, gains, depth, p, true, target)) return;
        FitByGain(index, _work, target);
    }

    /// <summary>
    /// Finds how far the gains have to move towards <paramref name="p"/>, or, if they all are the same, how large that has to be.
    /// </summary>
    private bool Bisect(int index, ReadOnlySpan<int> gains, int depth, int p, bool same, int target)
    {
        int low = same ? p : 0, high = same ? 255 : depth, i = (low + high) / 2, ok = -1;
        while (true)
        {
            if (Try(index, _work, Flatten(gains, depth, same ? depth : i, same ? i : p)) <= target)
            {
                ok = i;
                high = i - 1;
            }
            else low = i + 1;
            if (low > high) break;
            i = (low + high) / 2;
        }
        if (ok < 0) return false;
        if (i != ok) Try(index, _work, Flatten(gains, depth, same ? depth : ok, same ? ok : p));
        return true;
    }

    /// <summary>Moves the gains by k / depth of the way to p; returns the largest.</summary>
    private int Flatten(ReadOnlySpan<int> gains, int depth, int k, int p)
    {
        int max = 0;
        for (int b = 0; b < gains.Length; b++)
        {
            int x = gains[b];
            if (depth > 0) x = Math.Clamp(x + k * (p - x) / depth, 0, 255);
            _work[b] = x;
            max = Math.Max(max, x);
        }
        return max;
    }

    /// <summary>The last resort: larger steps for all bands.</summary>
    private void FitByGain(int index, int[] gains, int target)
    {
        var g = _granules[index];
        int gain = g.Side.GlobalGain, current = gain, ok = 1024, low = gain, high = 512;
        Span<int> trial = stackalloc int[MaxBands];
        while (low <= high)
        {
            current = (low + high) >> 1;
            int bits = TryGain(current - gain, trial);
            if (bits == 0 || bits + g.Side.Part2Length < target)
            {
                high = current - 1;
                ok = current;
            }
            else
            {
                low = current + 1;
                if (ok == 1024) ok = current;
            }
        }
        if (ok != current) TryGain(ok - gain, trial);

        int TryGain(int delta, Span<int> t)
        {
            int max = 0;
            for (int b = 0; b < t.Length; b++)
            {
                t[b] = Math.Min(Math.Max(gains[b] + delta, _minGain[index][b]), 255);
                max = Math.Max(max, t[b]);
            }
            Allocate(index, t, max);
            return QuantizeAndCount(index);
        }
    }
}
