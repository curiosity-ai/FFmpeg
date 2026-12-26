// Port of LAME libmp3lame/quantize.c and quantize_pvt.c (LGPL-2.0-or-later; Copyright (c) 1999-2000 Mark Taylor,
// 1999-2003 Takehiro Tominaga, 2000-2012 Robert Hegemann, 2001 Naoki Shibata, 2001-2005 Gabriel Bouvigne).
using System.Runtime.Intrinsics;
using SharpFF.Util;

namespace SharpFF.Codec.Lame;

/// <summary>What is known of the last quantization, so that only bands whose step has changed are done again.</summary>
internal sealed class LameNoiseCache
{
    public int GlobalGain;
    /// <summary>First band in which all values are 0 or 1; 0: not known.</summary>
    public int Count1Band;
    // one more than there are bands: the search looks there when it stops at the last line
    public readonly int[] Step = new int[LameGranule.MaxBands + 1];
    public readonly float[] Noise = new float[LameGranule.MaxBands], NoiseLog = new float[LameGranule.MaxBands];

    public void Clear()
    {
        (GlobalGain, Count1Band) = (0, 0);
        Step.AsSpan().Clear();
        Noise.AsSpan().Clear();
        NoiseLog.AsSpan().Clear();
    }
}

/// <summary>Bit and noise allocation: chooses step size and scale factors for all granules of a frame.</summary>
internal sealed class LameQuantizer
{
    private const int MaxChannelBits = 4095, MaxGranuleBits = 7680;
    private const float Epsilon = (float)2.2204460492503131e-16;

    private readonly LameConfig _cfg;
    private readonly LamePsyModel _psy;
    private readonly LameReservoir _reservoir;
    private readonly LameBitCounter _counter;
    private readonly LameVbrQuantizer? _vbr;

    /// <summary>[granule * channels + channel].</summary>
    public readonly LameGranule[] Granules;
    /// <summary>Four flags per channel: the scale factors of the second granule are those of the first.</summary>
    public readonly bool[] Scfsi = new bool[8];
    public bool MidSide;

    private readonly float[] _athLong = new float[22], _athShort = new float[13], _factorLong = new float[22], _factorShort = new float[13];
    private readonly float _athFloor, _decay;
    // start of the step size search, per channel
    private readonly int[] _lastGain = [180, 180], _searchStep = [4, 4];

    private readonly float[] _xrpow, _xmin;
    private readonly float[] _distortion = new float[LameGranule.MaxBands];
    private readonly bool[] _pseudoHalf = new bool[LameGranule.MaxBands];
    private readonly int[] _trialQuant = new int[576 + 8];
    private readonly LameNoiseCache _cache = new();
    private readonly int[] _target = new int[4];

    public LameQuantizer(LameConfig cfg, LamePsyModel psy, LameReservoir reservoir)
    {
        _cfg = cfg;
        _psy = psy;
        _reservoir = reservoir;
        _counter = new LameBitCounter(cfg);
        int n = cfg.Granules * cfg.Channels;
        Granules = new LameGranule[n];
        for (int i = 0; i < n; i++) Granules[i] = new LameGranule();
        int buffers = cfg.Mode == LameRateMode.Vbr ? n : 1;
        _xrpow = new float[buffers * 576];
        _xmin = new float[buffers * LameGranule.MaxBands];
        if (cfg.Mode == LameRateMode.Vbr) _vbr = new LameVbrQuantizer(cfg, _counter, Granules, _xrpow, Scfsi);

        for (int b = 0; b < 22; b++)
        {
            float min = float.MaxValue;
            for (int i = cfg.BandsLong[b]; i < cfg.BandsLong[b + 1]; i++) min = Math.Min(min, AthOfLine((float)i * cfg.SampleRate / (2 * 576)));
            _athLong[b] = min;
            _factorLong[b] = FactorOf(b <= 6 ? -0.5f : b <= 13 ? -0.25f : b <= 20 ? -0.025f : cfg.Sfb21AdjustDb + 0.5f);
        }
        for (int b = 0; b < 13; b++)
        {
            float min = float.MaxValue;
            for (int i = cfg.BandsShort[b]; i < cfg.BandsShort[b + 1]; i++) min = Math.Min(min, AthOfLine((float)i * cfg.SampleRate / (2 * 192)));
            _athShort[b] = min * (cfg.BandsShort[b + 1] - cfg.BandsShort[b]);
            _factorShort[b] = FactorOf(b <= 2 ? -2.0f : b <= 6 ? -1.0f : b <= 11 ? -0.05f : cfg.Sfb21AdjustDb + 0.5f);
        }
        _athFloor = (float)(10.0 * Math.Log10(AthOfLine(-1f)));
        _decay = (float)Math.Exp(-1.0 * LameMath.Ln10 / (0.01 * cfg.SampleRate / 192.0));

        static float FactorOf(float db) => MathF.Pow(10f, db * 0.1f);
    }

    private float AthOfLine(float f)
    {
        float ath = _cfg.Ath(f);
        ath -= _cfg.AthFixpoint > 0 ? _cfg.AthFixpoint : 100;
        ath += _cfg.AthOffsetDb;
        return MathF.Pow(10f, ath * 0.1f);
    }

    /// <summary>
    /// Quantizes a frame. <paramref name="entropy"/>: perceptual entropy, <paramref name="sideRatio"/>: share of the side channel in
    /// the energy, both by granule; <paramref name="ratios"/>: [granule * channels + channel].
    /// </summary>
    public void EncodeFrame(ReadOnlySpan<float> entropy, ReadOnlySpan<float> sideRatio, ReadOnlySpan<LameRatio> ratios)
    {
        switch (_cfg.Mode)
        {
            case LameRateMode.Cbr: EncodeCbr(entropy, sideRatio, ratios); break;
            case LameRateMode.Abr: EncodeAbr(entropy, sideRatio, ratios); break;
            default: EncodeVbr(entropy, ratios); break;
        }
    }

    private void EncodeCbr(ReadOnlySpan<float> entropy, ReadOnlySpan<float> sideRatio, ReadOnlySpan<LameRatio> ratios)
    {
        int channels = _cfg.Channels;
        _reservoir.BeginFrame(out int mean);
        for (int gr = 0; gr < _cfg.Granules; gr++)
        {
            Span<int> target = _target.AsSpan(0, channels);
            int max = BitsByEntropy(entropy.Slice(gr * channels, channels), target, mean, gr == 1);
            if (MidSide)
            {
                ToMidSide(gr);
                ReduceSide(target, sideRatio[gr], mean, max);
            }
            for (int ch = 0; ch < channels; ch++)
            {
                var g = Granules[gr * channels + ch];
                _psy.MaskingLower = (float)Math.Pow(10.0, (g.IsShort ? _cfg.MaskAdjustShort : _cfg.MaskAdjust) * 0.1);
                g.Init(_cfg);
                if (InitXrpow(g, _xrpow))
                {
                    AllowedNoise(g, ratios[gr * channels + ch], _xmin);
                    Search(g, ch, target[ch]);
                    if (g.Side.Part23Length > target[ch]) throw LameQuantization.TooLoud();
                }
                Finish(gr, ch);
            }
        }
        _reservoir.EndFrame(mean);
    }

    private void EncodeAbr(ReadOnlySpan<float> entropy, ReadOnlySpan<float> sideRatio, ReadOnlySpan<LameRatio> ratios)
    {
        int channels = _cfg.Channels, mean;
        Span<int> targets = _target.AsSpan(0, _cfg.Granules * channels);
        int silenceBits = AbrTargets(entropy, sideRatio, targets);
        for (int gr = 0; gr < _cfg.Granules; gr++)
        {
            if (MidSide) ToMidSide(gr);
            for (int ch = 0; ch < channels; ch++)
            {
                int i = gr * channels + ch;
                var g = Granules[i];
                _psy.MaskingLower = (float)Math.Pow(10.0, (g.IsShort ? _cfg.MaskAdjustShort : _cfg.MaskAdjust) * 0.1);
                g.Init(_cfg);
                if (InitXrpow(g, _xrpow))
                {
                    int audible = AllowedNoise(g, ratios[i], _xmin);
                    Search(g, ch, audible == 0 ? silenceBits : targets[i]);
                }
                Finish(gr, ch);
            }
        }
        // the lowest bit rate that does not leave a debt
        for (_reservoir.BitRateIndex = _cfg.MinRateIndex; _reservoir.BeginFrame(out mean) < 0; _reservoir.BitRateIndex++)
            if (_reservoir.BitRateIndex >= _cfg.MaxRateIndex) throw SharpFFException.InvalidData("libmp3lame: an ABR frame does not fit any bit rate");
        _reservoir.EndFrame(mean);
    }

    /// <summary>Target bits of all granules; returns those for a silent one.</summary>
    private int AbrTargets(ReadOnlySpan<float> entropy, ReadOnlySpan<float> sideRatio, Span<int> targets)
    {
        int channels = _cfg.Channels, granules = _cfg.Granules;
        _reservoir.BitRateIndex = _cfg.MaxRateIndex;
        int maxFrame = _reservoir.BeginFrame(out _);
        _reservoir.BitRateIndex = 1;
        int silence = (_reservoir.FrameBits - _cfg.SideInfoLength * 8) / (granules * channels);

        int mean = _cfg.MeanBitRateKbps * 576 * granules * 1000 / _cfg.SampleRate - _cfg.SideInfoLength * 8;
        mean /= granules * channels;
        // 1.0 at compression ratio 5.5, 0.93 at 11: the rest feeds the reservoir
        float factor = (float)(.93 + .07 * (11.0 - _cfg.CompressionRatio) / (11.0 - 5.5));
        if (factor < .90) factor = (float).90;
        if (factor > 1.00) factor = 1;

        for (int gr = 0; gr < granules; gr++)
        {
            Span<int> t = targets.Slice(gr * channels, channels);
            int sum = 0;
            for (int ch = 0; ch < channels; ch++)
            {
                float pe = entropy[gr * channels + ch];
                int bits = (int)(factor * mean);
                if (pe > 700)
                {
                    int add = (int)((pe - 700) / 1.4);
                    if (Granules[gr * channels + ch].IsShort) add = Math.Max(add, mean / 2);
                    bits += Math.Max(Math.Min(add, mean * 3 / 2), 0);
                }
                t[ch] = Math.Min(bits, MaxChannelBits);
                sum += t[ch];
            }
            if (sum <= MaxGranuleBits) continue;
            foreach (ref int bits in t) bits = bits * MaxGranuleBits / sum;
        }
        if (MidSide)
            for (int gr = 0; gr < granules; gr++) ReduceSide(targets.Slice(gr * channels, channels), sideRatio[gr], mean * channels, MaxGranuleBits);
        int total = 0;
        foreach (ref int bits in targets) total += bits = Math.Min(bits, MaxChannelBits);
        if (total > maxFrame && total > 0)
            foreach (ref int bits in targets) bits = bits * maxFrame / total;
        return silence;
    }

    private void EncodeVbr(ReadOnlySpan<float> entropy, ReadOnlySpan<LameRatio> ratios)
    {
        int channels = _cfg.Channels, count = Granules.Length;
        Span<int> frameBits = stackalloc int[15], maxBits = stackalloc int[4];
        _reservoir.BitRateIndex = _cfg.MaxRateIndex;
        _reservoir.BeginFrame(out int average);
        int reserve = _reservoir.Max;
        for (int i = 1; i <= _cfg.MaxRateIndex; i++)
        {
            _reservoir.BitRateIndex = i;
            frameBits[i] = _reservoir.BeginFrame(out _);
        }
        int maxFrame = frameBits[_cfg.MaxRateIndex], bits = 0;
        bool silence = true;
        for (int gr = 0; gr < _cfg.Granules; gr++)
        {
            BitsByEntropy(entropy.Slice(gr * channels, channels), maxBits.Slice(gr * channels, channels), average, false);
            if (MidSide) ToMidSide(gr);
            for (int ch = 0; ch < channels; ch++)
            {
                int i = gr * channels + ch;
                _psy.MaskingLower = (float)Math.Pow(10.0, _cfg.MaskAdjust * 0.1);
                Granules[i].Init(_cfg);
                if (AllowedNoise(Granules[i], ratios[i], _xmin.AsSpan(i * LameGranule.MaxBands, LameGranule.MaxBands)) != 0) silence = false;
                bits += maxBits[i];
            }
        }
        for (int i = 0; i < count; i++)
        {
            if (bits > maxFrame && bits > 0) maxBits[i] = maxBits[i] * maxFrame / bits;
            if (!InitXrpow(Granules[i], _xrpow.AsSpan(i * 576, 576))) maxBits[i] = 0;
        }
        if (silence) reserve = 0;

        int used = _vbr!.EncodeFrame(_xmin, maxBits[..count]);

        int index = silence ? 1 : _cfg.MinRateIndex;
        while (index < _cfg.MaxRateIndex && used > frameBits[index]) index++;
        if (reserve > 0)
        {
            int j = _cfg.MaxRateIndex;
            while (j > index && frameBits[j] - used > reserve) j--;
            index = j;
        }
        _reservoir.BitRateIndex = index;
        if (used > frameBits[index]) throw SharpFFException.InvalidData("libmp3lame: a VBR frame does not fit any bit rate");
        _reservoir.BeginFrame(out int mean);
        foreach (var g in Granules) _reservoir.Use(g.Side);
        _reservoir.EndFrame(mean);
    }

    private void ToMidSide(int gr)
    {
        var half = Vector256.Create((float)(LameMath.Sqrt2 * 0.5));
        Span<float> a = Granules[gr * 2].Xr.AsSpan(0, 576), b = Granules[gr * 2 + 1].Xr.AsSpan(0, 576);
        for (; a.Length >= 8 && b.Length >= 8; a = a[8..], b = b[8..])
        {
            Vector256<float> l = Vector256.Create(a), r = Vector256.Create(b);
            ((l + r) * half).CopyTo(a);
            ((l - r) * half).CopyTo(b);
        }
    }

    /// <summary>Bits of a granule for each channel, more for one with much entropy. Returns the most the granule may use.</summary>
    private int BitsByEntropy(ReadOnlySpan<float> entropy, Span<int> target, int mean, bool secondOfCbr)
    {
        _reservoir.GranuleBits(mean, secondOfCbr, out int bits, out int extra);
        int max = Math.Min(bits + extra, MaxGranuleBits), sum = 0;
        Span<int> add = stackalloc int[2];
        int each = Math.Min(MaxChannelBits, bits / target.Length);
        for (int ch = 0; ch < target.Length; ch++)
        {
            int more = (int)(each * entropy[ch] / 700.0 - each);
            more = Math.Max(Math.Min(more, mean * 3 / 4), 0);
            if (more + each > MaxChannelBits) more = Math.Max(0, MaxChannelBits - each);
            add[ch] = more;
            sum += more;
        }
        int total = 0;
        for (int ch = 0; ch < target.Length; ch++)
        {
            target[ch] = each + (sum > extra && sum > 0 ? extra * add[ch] / sum : add[ch]);
            total += target[ch];
        }
        if (total > MaxGranuleBits)
            foreach (ref int t in target) t = t * MaxGranuleBits / total;
        return max;
    }

    /// <summary>Moves bits from side to mid.</summary>
    private static void ReduceSide(Span<int> target, float sideRatio, int mean, int max)
    {
        float factor = (float)(.33 * (.5 - sideRatio) / .5);
        if (factor < 0) factor = 0;
        if (factor > .5) factor = .5f;
        int move = (int)(factor * .5 * (target[0] + target[1]));
        move = Math.Max(Math.Min(move, MaxChannelBits - target[0]), 0);
        if (target[1] >= 125)
        {
            if (target[1] - move > 125)
            {
                if (target[0] < mean) target[0] += move;
                target[1] -= move;
            }
            else
            {
                target[0] += target[1] - 125;
                target[1] = 125;
            }
        }
        int sum = target[0] + target[1];
        if (sum <= max) return;
        target[0] = max * target[0] / sum;
        target[1] = max * target[1] / sum;
    }

    private bool InitXrpow(LameGranule g, Span<float> xrpow)
    {
        // whole vectors: what is behind the last line that counts is cleared again
        int n = g.Side.MaxNonzero + 1;
        bool any = LameQuantization.Pow34(g.Xr, n, xrpow[..576], out g.Side.XrpowMax);
        xrpow[n..576].Clear();
        if (any) _pseudoHalf.AsSpan(0, g.PsyMax).Fill(_cfg.SubstepShaping);
        else g.Quant.AsSpan().Clear();
        return any;
    }

    private float AdjustAth(float x)
    {
        const float o = 90.30873362f;
        float p = _cfg.AthFixpoint < 1f ? 94.82444863f : _cfg.AthFixpoint;
        float u = (float)(LameMath.FastLog2(x) * (LameMath.Ln2 / LameMath.Ln10 * 10.0f));
        float v = _psy.AthAdjust * _psy.AthAdjust, w = 0;
        u -= _athFloor;
        if (v > 1E-20f) w = (float)(1f + LameMath.FastLog2(v) * (LameMath.Ln2 / LameMath.Ln10 * (10.0f / o)));
        if (w < 0) w = 0;
        u *= w;
        u += _athFloor + o - p;
        return MathF.Pow(10f, 0.1f * u);
    }

    /// <summary>
    /// Noise allowed in each band, from the threshold of hearing and the masking. Returns the number of bands that can be heard and
    /// finds the last line that matters.
    /// </summary>
    private int AllowedNoise(LameGranule g, LameRatio ratio, Span<float> xmin)
    {
        int audible = 0, j = 0;
        Span<float> xr = g.Xr.AsSpan(0, 576);
        if (!g.IsShort)
            for (int b = 0; b < g.PsyMax; b++)
            {
                float ath = AdjustAth(_athLong[b]) * _factorLong[b];
                int width = g.Width[b];
                xmin[b] = Allowed(xr.Slice(j, width), ath, ratio.EnergyLong[b], ratio.ThresholdLong[b], _factorLong[b], out g.EnergyAboveLimit[b], ref audible);
                j += width;
            }

        int last = 575;
        while (last > 0 && !(Math.Abs(xr[last]) > 1e-12f)) last--;
        last = g.IsShort ? last / 6 * 6 + 5 : last | 1;
        if (!_cfg.Sfb21Extra && _cfg.SampleRate < 44000)
        {
            bool rate8K = _cfg.SampleRate <= 8000;
            last = Math.Min(last, g.IsShort ? 3 * _cfg.BandsShort[rate8K ? 9 : 12] - 1 : _cfg.BandsLong[rate8K ? 17 : 21] - 1);
        }
        g.Side.MaxNonzero = last;

        if (!g.IsShort) return audible;
        for (int i = 0; i < g.PsyMax; i += 3)
        {
            int b = i / 3, width = g.Width[i];
            float ath = AdjustAth(_athShort[b]) * _factorShort[b];
            for (int w = 0; w < 3; w++)
            {
                xmin[i + w] = Allowed(xr.Slice(j, width), ath, ratio.EnergyShort[i + w], ratio.ThresholdShort[i + w], _factorShort[b],
                    out g.EnergyAboveLimit[i + w], ref audible);
                j += width;
            }
            if (!_cfg.TemporalMasking) continue;
            if (xmin[i] > xmin[i + 1]) xmin[i + 1] += (xmin[i] - xmin[i + 1]) * _decay;
            if (xmin[i + 1] > xmin[i + 2]) xmin[i + 2] += (xmin[i + 1] - xmin[i + 2]) * _decay;
        }
        return audible;
    }

    private static float Allowed(ReadOnlySpan<float> xr, float ath, float energy, float threshold, float factor, out bool above, ref int audible)
    {
        float perLine = ath / xr.Length, sum = Epsilon, en = 0;
        foreach (float x in xr)
        {
            float x2 = x * x;
            en += x2;
            sum += x2 < perLine ? x2 : perLine;
        }
        if (en > ath) audible++;
        float min = en < ath ? en : sum < ath ? ath : sum;
        if (energy > 1e-12f)
        {
            float x = en * threshold / energy;
            x *= factor;
            if (min < x) min = x;
        }
        if (!(min > Epsilon)) min = Epsilon;
        above = en > min + 1e-14f;
        return min;
    }

    /// <summary>Quantizes with the gain of <paramref name="gi"/> and counts the bits.</summary>
    private int QuantizeAndCount(LameGranule g, Span<int> quant, ref LameSideInfo gi, LameNoiseCache? cache)
    {
        float step = LameQuantization.InverseStep34(gi.GlobalGain);
        if (gi.XrpowMax > LameBitCounter.MaxValue / step) return LameBitCounter.TooLarge;
        Quantize(g, quant, gi, step, cache);
        if (_cfg.SubstepShaping)
        {
            float round = (float)(0.634521682242439 / LameQuantization.InverseStep34(gi.GlobalGain + (gi.ScalefacScale ? 1 : 0)));
            for (int b = 0, j = 0; b < g.SfbMax; j += g.Width[b++])
            {
                if (!_pseudoHalf[b]) continue;
                LameQuantization.ClearBelow(_xrpow.AsSpan(j, g.Width[b]), quant.Slice(j, g.Width[b]), round);
            }
        }
        return _counter.Count(g, quant, ref gi, cache);
    }

    /// <summary>
    /// Quantizes the bands whose step is not that of <paramref name="cache"/>, in runs. Some of what this does at the last line
    /// depends on which bands are left out, and the stream depends on it: the order of the C code matters.
    /// </summary>
    private void Quantize(LameGranule g, Span<int> quant, in LameSideInfo gi, float istep, LameNoiseCache? cache)
    {
        ReadOnlySpan<float> xrpow = _xrpow.AsSpan(0, 576);
        ReadOnlySpan<byte> preTab = LameTables.PreTab;
        ReadOnlySpan<int> scalefac = gi.Scalefac;
        bool reuse = cache != null && gi.GlobalGain == cache.GlobalGain, stepKnown = reuse || g.BlockType == LameBlockType.Normal;
        int bands = g.IsShort ? 39 : 22, shift = gi.ScalefacScale ? 2 : 1, j = 0;
        int start = 0, end = 0; // the run
        bool ones = false;
        for (int b = 0; b < bands; b++)
        {
            int width = g.Width[b];
            int step = !stepKnown ? -1
                : gi.GlobalGain - ((scalefac[b] + (gi.Preflag ? preTab[b] : 0)) << shift) - gi.SubblockGain[g.Window[b]] * 8;
            if (reuse && cache!.Step[b] == step)
            {
                Run(xrpow, quant, istep);
                start = end = j + width;
            }
            else
            {
                int count = width, band = b;
                bool last = j + width > gi.MaxNonzero;
                if (last)
                {
                    quant[gi.MaxNonzero..576].Clear();
                    count = Math.Max(gi.MaxNonzero - j + 1, 0);
                    band = bands;
                }
                bool small = cache != null && cache.Count1Band > 0 && band >= cache.Count1Band && cache.Step[band] > 0 && step >= cache.Step[band];
                if (small != ones)
                {
                    Run(xrpow, quant, istep);
                    start = end;
                    ones = small;
                }
                end += count;
                if (last) break;
            }
            j += width;
        }
        Run(xrpow, quant, istep);

        void Run(ReadOnlySpan<float> x, Span<int> q, float s)
        {
            if (end <= start) return;
            if (ones) LameQuantization.QuantizeOnes(x[start..end], q[start..end], s);
            else LameQuantization.Quantize(x[start..end], q[start..end], s);
        }
    }

    private struct NoiseResult
    {
        public int OverCount, OverSsd, Bits;
        public float MaxNoise;
    }

    /// <summary>Compares the noise of each band with what is allowed.</summary>
    private NoiseResult MeasureNoise(LameGranule g, ReadOnlySpan<int> quant, in LameSideInfo gi, LameNoiseCache cache)
    {
        ReadOnlySpan<float> xr = g.Xr.AsSpan(0, 576);
        ReadOnlySpan<byte> preTab = LameTables.PreTab;
        ReadOnlySpan<int> scalefac = gi.Scalefac;
        var r = new NoiseResult { MaxNoise = -20 };
        int shift = gi.ScalefacScale ? 2 : 1;
        for (int b = 0, j = 0; b < g.PsyMax; j += g.Width[b++])
        {
            int s = gi.GlobalGain - ((scalefac[b] + (gi.Preflag ? preTab[b] : 0)) << shift) - gi.SubblockGain[g.Window[b]] * 8;
            float inverse = 1f / _xmin[b], noise;
            if (cache.Step[b] == s)
            {
                _distortion[b] = inverse * cache.Noise[b];
                noise = cache.NoiseLog[b];
            }
            else
            {
                int count = Math.Min(g.Width[b], Math.Max(gi.MaxNonzero - j + 1, 0));
                noise = count > 0 ? LameQuantization.Noise(xr.Slice(j, count), quant.Slice(j, count), LameQuantization.Step(s)) : 0;
                cache.Step[b] = s;
                cache.Noise[b] = noise;
                float distortion = _distortion[b] = inverse * noise;
                noise = (float)LameMath.FastLog10(distortion > 1E-20f ? distortion : 1E-20f);
                cache.NoiseLog[b] = noise;
            }
            if (noise > 0.0)
            {
                int t = Math.Max((int)(noise * 10 + .5), 1);
                r.OverSsd += t * t;
                r.OverCount++;
            }
            if (noise > r.MaxNoise) r.MaxNoise = noise;
        }
        cache.GlobalGain = gi.GlobalGain;
        return r;
    }

    private static bool IsBetter(in NoiseResult best, in NoiseResult r)
    {
        if (best.OverCount > 0) return r.OverSsd == best.OverSsd ? r.Bits < best.Bits : r.OverSsd <= best.OverSsd;
        return r.MaxNoise < 0 && r.MaxNoise * 10 + r.Bits <= best.MaxNoise * 10 + best.Bits && r.Bits < best.Bits;
    }

    /// <summary>Binary search for the gain that needs the target bits without scale factors, from that of the last granule.</summary>
    private void SearchGain(LameGranule g, int ch, int target)
    {
        ref LameSideInfo gi = ref g.Side;
        int step = _searchStep[ch], start = _lastGain[ch], direction = 0, bits;
        bool goneOver = false;
        gi.GlobalGain = start;
        target -= gi.Part2Length;
        while (true)
        {
            bits = QuantizeAndCount(g, g.Quant, ref gi, null);
            if (step == 1 || bits == target) break;
            int next = bits > target ? 1 : -1;
            if (direction == -next) goneOver = true;
            if (goneOver) step /= 2;
            direction = next;
            gi.GlobalGain += next * step;
            if (gi.GlobalGain is >= 0 and <= 255) continue;
            gi.GlobalGain = Math.Clamp(gi.GlobalGain, 0, 255);
            goneOver = true;
        }
        while (bits > target && gi.GlobalGain < 255)
        {
            gi.GlobalGain++;
            bits = QuantizeAndCount(g, g.Quant, ref gi, null);
        }
        _searchStep[ch] = start - gi.GlobalGain >= 4 ? 4 : 2;
        _lastGain[ch] = gi.GlobalGain;
        gi.Part23Length = bits;
    }

    /// <summary>The outer loop: amplifies bands with audible noise until all is masked or the bits run out, and keeps the best try.</summary>
    private void Search(LameGranule g, int ch, int target)
    {
        SearchGain(g, ch, target);
        if (_cfg.NoiseShaping == 0) return;
        _cache.Clear();
        var best = MeasureNoise(g, g.Quant, g.Side, _cache);
        best.Bits = g.Side.Part23Length;
        LameSideInfo gi = g.Side;
        int[] quant = _trialQuant;
        g.Quant.CopyTo(quant, 0);
        int age = 0, bestLength = 9999999, searchLimit = _cfg.SubstepShaping ? 20 : 3;
        do
        {
            if (!Balance(g, ref gi)) break;
            int maxGain = gi.ScalefacScale ? 254 : 255, bits = target - gi.Part2Length;
            if (bits <= 0) break;
            while ((gi.Part23Length = QuantizeAndCount(g, quant, ref gi, _cache)) > bits && gi.GlobalGain <= maxGain) gi.GlobalGain++;
            if (gi.GlobalGain > maxGain) break;
            if (best.OverCount == 0)
            {
                while ((gi.Part23Length = QuantizeAndCount(g, quant, ref gi, _cache)) > bestLength && gi.GlobalGain <= maxGain) gi.GlobalGain++;
                if (gi.GlobalGain > maxGain) break;
            }
            var r = MeasureNoise(g, quant, gi, _cache);
            r.Bits = gi.Part23Length;
            if (IsBetter(best, r))
            {
                // that is the length of the one before, as in C
                bestLength = g.Side.Part23Length;
                best = r;
                g.Side = gi;
                quant.CopyTo(g.Quant, 0);
                age = 0;
            }
            else if (!_cfg.FullOuterLoop && ++age > searchLimit && best.OverCount == 0) break;
        }
        while (gi.GlobalGain + (gi.ScalefacScale ? 1 : 0) < 255);
    }

    /// <summary>Amplifies bands with too much noise. False: there is nothing left to try.</summary>
    private bool Balance(LameGranule g, ref LameSideInfo gi)
    {
        AmplifyBands(g, ref gi);
        if (AllAmplified(g, gi)) return false;
        if (_counter.CountScalefactors(g, ref gi)) return true;
        // some scale factors are too large
        if (_cfg.NoiseShaping > 1)
        {
            _pseudoHalf.AsSpan().Clear();
            if (!gi.ScalefacScale) UseLargerSteps(g, ref gi);
            else if (g.IsShort && _cfg.SubblockGain)
            {
                if (!IncreaseSubblockGain(g, ref gi) || AllAmplified(g, gi)) return false;
            }
            else return false;
            return _counter.CountScalefactors(g, ref gi);
        }
        return false;
    }

    private static bool AllAmplified(LameGranule g, in LameSideInfo gi)
    {
        for (int b = 0; b < g.SfbMax; b++)
            if (gi.Scalefac[b] + gi.SubblockGain[g.Window[b]] == 0) return false;
        return true;
    }

    private void AmplifyBand(ref LameSideInfo gi, int start, int width, float factor)
    {
        float max = LameQuantization.Amplify(_xrpow.AsSpan(start, width), factor);
        if (max > gi.XrpowMax) gi.XrpowMax = max;
    }

    private void AmplifyBands(LameGranule g, ref LameSideInfo gi)
    {
        float factor = gi.ScalefacScale ? (float)1.68179283050742922612 : (float)1.29683955465100964055, trigger = 0;
        ReadOnlySpan<float> distortion = _distortion.AsSpan(0, g.SfbMax);
        foreach (float d in distortion)
            if (trigger < d) trigger = d;
        if (_cfg.NoiseShapingAmp == 1) trigger = (float)(trigger > 1.0 ? Math.Pow(trigger, .5) : trigger * .95);
        else if (_cfg.NoiseShapingAmp == 0) trigger = trigger > 1.0 ? 1.0f : (float)(trigger * .95);
        for (int b = 0, j = 0; b < distortion.Length; j += g.Width[b++])
        {
            if (distortion[b] < trigger) continue;
            if (_cfg.SubstepShaping)
            {
                _pseudoHalf[b] = !_pseudoHalf[b];
                if (!_pseudoHalf[b] && _cfg.NoiseShapingAmp == 2) return;
            }
            gi.Scalefac[b]++;
            AmplifyBand(ref gi, j, g.Width[b], factor);
            if (_cfg.NoiseShapingAmp == 2) return;
        }
    }

    /// <summary>Doubles the step of the scale factors.</summary>
    private void UseLargerSteps(LameGranule g, ref LameSideInfo gi)
    {
        for (int b = 0, j = 0; b < g.SfbMax; j += g.Width[b++])
        {
            int s = gi.Scalefac[b];
            if (gi.Preflag) s += LameTables.PreTab[b];
            if ((s & 1) != 0)
            {
                s++;
                AmplifyBand(ref gi, j, g.Width[b], (float)1.29683955465100964055);
            }
            gi.Scalefac[b] = s >> 1;
        }
        gi.Preflag = false;
        gi.ScalefacScale = true;
    }

    /// <summary>Short blocks: a gain per window makes room for the scale factors. False: impossible.</summary>
    private bool IncreaseSubblockGain(LameGranule g, ref LameSideInfo gi)
    {
        Span<int> sf = gi.Scalefac;
        for (int w = 0; w < 3; w++)
        {
            int max1 = 0, max2 = 0, b = w;
            for (; b < g.SfbDivide; b += 3) max1 = Math.Max(max1, sf[b]);
            for (; b < g.SfbMax; b += 3) max2 = Math.Max(max2, sf[b]);
            if (max1 < 16 && max2 < 8) continue;
            if (gi.SubblockGain[w] >= 7) return false;
            gi.SubblockGain[w]++;
            int j = 0;
            for (b = w; b < g.SfbMax; b += 3)
            {
                int width = g.Width[b], s = sf[b] - (4 >> (gi.ScalefacScale ? 1 : 0));
                sf[b] = Math.Max(s, 0);
                if (s < 0)
                {
                    float amp = LameQuantization.InverseStep34(210 + (s << (gi.ScalefacScale ? 2 : 1)));
                    AmplifyBand(ref gi, j + width * w, width, amp);
                }
                j += width * 3;
            }
            // the gain also works on the band without scale factors
            AmplifyBand(ref gi, j + g.Width[b] * w, g.Width[b], LameQuantization.InverseStep34(202));
        }
        return true;
    }

    /// <summary>The final format of a granule; its unused bits go to the reservoir.</summary>
    private void Finish(int gr, int ch)
    {
        var g = Granules[gr * _cfg.Channels + ch];
        _counter.StoreBest(g, gr == 1 ? Granules[ch] : null, Scfsi.AsSpan(ch * 4, 4));
        if (_cfg.BestHuffman) _counter.DivideBest(g);
        _reservoir.Use(g.Side);
    }
}
