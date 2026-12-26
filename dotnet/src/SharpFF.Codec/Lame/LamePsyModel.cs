// Port of LAME libmp3lame/psymodel.c and of adjust_ATH in encoder.c (LGPL-2.0-or-later; Copyright (c) 1999-2000 Mark Taylor,
// 2001-2002 Naoki Shibata, 2000-2003 Takehiro Tominaga, 2000-2012 Robert Hegemann, 2000-2005 Gabriel Bouvigne,
// 2000-2005 Alexander Leidinger, 2001 John Dahlstrom).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Numerics.Tensors;

namespace SharpFF.Codec.Lame;

internal enum LameBlockType { Normal, Start, Short, Stop }

/// <summary>Energy and masking threshold of one channel of a granule. Short blocks: [band * 3 + window].</summary>
internal sealed class LameRatio
{
    public readonly float[] EnergyLong = new float[22], ThresholdLong = new float[22], EnergyShort = new float[39], ThresholdShort = new float[39];

    public void Fill(float v)
    {
        EnergyLong.AsSpan().Fill(v);
        ThresholdLong.AsSpan().Fill(v);
        EnergyShort.AsSpan().Fill(v);
        ThresholdShort.AsSpan().Fill(v);
    }

    public void CopyFrom(LameRatio o)
    {
        o.EnergyLong.CopyTo(EnergyLong, 0);
        o.ThresholdLong.CopyTo(ThresholdLong, 0);
        o.EnergyShort.CopyTo(EnergyShort, 0);
        o.ThresholdShort.CopyTo(ThresholdShort, 0);
    }
}

/// <summary>What the model says about a granule. Channels 2 and 3 are mid and side.</summary>
internal sealed class LameGranuleAnalysis
{
    public readonly LameRatio[] Ratio = [new(), new(), new(), new()];
    public readonly float[] PerceptualEntropy = new float[4], Energy = new float[4], Loudness = new float[2];
    public readonly LameBlockType[] BlockType = new LameBlockType[2];
}

/// <summary>
/// Psychoacoustic model of one stream. Its results come one granule late, because the window shape of a granule depends on whether
/// the next one has an attack.
/// </summary>
internal sealed class LamePsyModel
{
    private const int Partitions = LamePsyConstants.MaxPartitions;
    private const int LongSize = 1024, ShortSize = 256;

    private readonly LameConfig _cfg;
    private readonly int _channels, _psyChannels;
    private readonly LamePsyConstants _long, _short, _longToShort;
    private readonly LameFft _fftLong = new(LongSize), _fftShort = new(ShortSize);
    private readonly float[] _loudnessWeights = new float[512];
    private readonly float[] _attackThresholds;

    // state of the previous granule
    private readonly LameRatio[] _ratio = [new(), new(), new(), new()];
    private readonly float[] _totalEnergy = new float[4], _loudness = new float[2];
    private readonly float[] _long1 = new float[4 * Partitions], _long2 = new float[4 * Partitions];
    private readonly float[] _lastSubshort = new float[4 * 9];
    private readonly int[] _lastAttacks = new int[4];
    private readonly LameBlockType[] _blockType = new LameBlockType[2];

    // work space
    private readonly float[] _filtered = new float[2 * 576], _shortFactor = new float[4 * 3];
    private readonly int[] _attacks = new int[4 * 4];
    private readonly float[] _spectrumLong = new float[2 * (LongSize + LameFft.Padding)], _spectrumShort = new float[2 * 3 * (ShortSize + LameFft.Padding)];
    private readonly float[] _power = new float[LongSize / 2 + 1 + 8];
    private readonly float[] _eb = new float[4 * Partitions], _thr = new float[4 * Partitions];

    /// <summary>Of the frame before the current one: how much of the threshold of hearing applies at the current loudness.</summary>
    public float AthAdjust { get; private set; } = 0.01f;
    private float _athLimit = 1.0f;
    /// <summary>Factor on the thresholds; belongs to the quantizer, which sets it for each granule.</summary>
    public float MaskingLower = 1;

    public LamePsyModel(LameConfig cfg)
    {
        _cfg = cfg;
        _channels = cfg.Channels;
        _psyChannels = cfg.Stereo == LameStereoMode.JointStereo ? 4 : _channels;
        _long = new LamePsyConstants(cfg, false);
        _short = new LamePsyConstants(cfg, true);
        _longToShort = new LamePsyConstants(cfg.SampleRate, LongSize, 192, cfg.BandsShort);
        _attackThresholds = [cfg.AttackThreshold, cfg.AttackThreshold, cfg.AttackThreshold, cfg.AttackThresholdSide];
        foreach (var r in _ratio) r.Fill(1e20f);
        _long1.AsSpan().Fill(1e20f);
        _long2.AsSpan().Fill(1e20f);
        _lastSubshort.AsSpan().Fill(10f);

        float step = cfg.SampleRate / 1024f, freq = 0, balance = 0;
        for (int i = 0; i < _loudnessWeights.Length; i++)
        {
            freq += step;
            _loudnessWeights[i] = (float)(1.0 / Math.Pow(10, cfg.Ath(freq) / 10));
            balance += _loudnessWeights[i];
        }
        balance = (float)(1.0 / balance);
        foreach (ref float w in _loudnessWeights.AsSpan()) w *= balance;
    }

    /// <summary>
    /// Analyses the granule that <paramref name="left"/> and <paramref name="right"/> are centred on (1024 samples each) and
    /// returns the results of the one before.
    /// </summary>
    public void Analyse(ReadOnlySpan<float> left, ReadOnlySpan<float> right, LameGranuleAnalysis result)
    {
        for (int ch = 0; ch < _psyChannels; ch++)
        {
            result.Ratio[ch].CopyFrom(_ratio[ch]);
            result.Energy[ch] = _totalEnergy[ch];
        }
        for (int ch = 0; ch < _channels; ch++) result.Loudness[ch] = _loudness[ch];

        bool long0 = true, long1 = true;
        HighPass(left[397..], _filtered.AsSpan(0, 576));
        if (_channels == 2) HighPass(right[397..], _filtered.AsSpan(576, 576));
        for (int ch = 0; ch < _psyChannels; ch++)
        {
            if (ch == 2) SumAndDifference(_filtered.AsSpan(0, 576), _filtered.AsSpan(576, 576));
            if (DetectAttacks(ch)) continue;
            if (ch != 1) long0 = false;
            if (ch != 0) long1 = false;
        }
        // LAME couples the block types of both channels, with or without joint stereo
        if (_channels == 2) long0 = long1 = long0 && long1;

        LongBlocks(left, right, long0);
        if (!long0) ShortBlocks(left, right);
        for (int ch = 0; ch < _psyChannels; ch++)
        {
            LimitPreEcho(ch, result.Ratio[ch].ThresholdShort);
            _lastAttacks[ch] = _attacks[ch * 4 + 2];
        }

        for (int ch = 0; ch < _channels; ch++) result.BlockType[ch] = NextBlockType(ch, long0);
        for (int ch = 0; ch < _psyChannels; ch++)
        {
            bool isShort = ch < 2 ? result.BlockType[ch] == LameBlockType.Short
                : result.BlockType[0] == LameBlockType.Short || result.BlockType[1] == LameBlockType.Short;
            result.PerceptualEntropy[ch] = isShort ? EntropyShort(result.Ratio[ch]) : EntropyLong(result.Ratio[ch]);
        }
    }

    /// <summary>The window of the previous granule, now that the shape of this one is known.</summary>
    private LameBlockType NextBlockType(int ch, bool isLong)
    {
        var type = LameBlockType.Normal;
        if (isLong)
        {
            if (_blockType[ch] == LameBlockType.Short) type = LameBlockType.Stop;
        }
        else
        {
            type = LameBlockType.Short;
            if (_blockType[ch] == LameBlockType.Normal) _blockType[ch] = LameBlockType.Start;
            if (_blockType[ch] == LameBlockType.Stop) _blockType[ch] = LameBlockType.Short;
        }
        var previous = _blockType[ch];
        _blockType[ch] = type;
        return previous;
    }

    private static void SumAndDifference(Span<float> a, Span<float> b)
    {
        for (; a.Length >= 8 && b.Length >= 8; a = a[8..], b = b[8..])
        {
            Vector256<float> l = Vector256.Create(a), r = Vector256.Create(b);
            (l + r).CopyTo(a);
            (l - r).CopyTo(b);
        }
    }

    private static void MidSide(Span<float> a, Span<float> b)
    {
        var half = Vector256.Create((float)(LameMath.Sqrt2 * 0.5f));
        for (; a.Length >= 8 && b.Length >= 8; a = a[8..], b = b[8..])
        {
            Vector256<float> l = Vector256.Create(a), r = Vector256.Create(b);
            ((l + r) * half).CopyTo(a);
            ((l - r) * half).CopyTo(b);
        }
    }

    /// <summary>High pass at a quarter of the sample rate, to see attacks.</summary>
    private static void HighPass(ReadOnlySpan<float> x, Span<float> y)
    {
        ReadOnlySpan<float> c =
        [
            (float)(-8.65163e-18 * 2), (float)(-0.00851586 * 2), (float)(-6.74764e-18 * 2), (float)(0.0209036 * 2), (float)(-3.36639e-17 * 2),
            (float)(-0.0438162 * 2), (float)(-1.54175e-17 * 2), (float)(0.0931738 * 2), (float)(-5.52212e-17 * 2), (float)(-0.313819 * 2),
        ];
        for (int i = 0; i <= y.Length - 8; i += 8)
        {
            ReadOnlySpan<float> s = x.Slice(i, 29);
            Vector256<float> sum1 = Vector256.Create(s[10..]), sum2 = Vector256<float>.Zero;
            for (int j = 0; j < c.Length - 1; j += 2)
            {
                sum1 += Vector256.Create(c[j]) * (Vector256.Create(s[j..]) + Vector256.Create(s[(21 - j)..]));
                sum2 += Vector256.Create(c[j + 1]) * (Vector256.Create(s[(j + 1)..]) + Vector256.Create(s[(20 - j)..]));
            }
            (sum1 + sum2).CopyTo(y[i..]);
        }
    }

    /// <summary>Peaks of a ninth of a granule each, compared with those before. False: the granule needs short blocks.</summary>
    private bool DetectAttacks(int ch)
    {
        Span<float> intensity = stackalloc float[12], peak = stackalloc float[12], energy = stackalloc float[4];
        energy.Clear();
        Span<float> last = _lastSubshort.AsSpan(ch * 9, 9);
        for (int i = 0; i < 3; i++)
        {
            peak[i] = last[i + 6];
            intensity[i] = peak[i] / last[i + 4];
            energy[0] += peak[i];
        }
        ReadOnlySpan<float> x = _filtered.AsSpan((ch & 1) * 576, 576);
        for (int i = 0; i < 9; i++)
        {
            var max = Vector256<float>.One;
            for (int j = 0; j < 64; j += 8) max = Vector256.Max(max, Vector256.Abs(Vector256.Create(x.Slice(i * 64 + j, 8))));
            float p = 1;
            for (int j = 0; j < 8; j++) p = Math.Max(p, max[j]);
            last[i] = peak[i + 3] = p;
            energy[1 + i / 3] += p;
            float before = peak[i + 1];
            if (p > before) p /= before;
            else if (before > p * 10.0f) p = before / (p * 10.0f);
            else p = 0;
            intensity[i + 3] = p;
        }

        // pulses
        for (int i = 0; i < 3; i++)
        {
            float sum = peak[i * 3 + 3] + peak[i * 3 + 4] + peak[i * 3 + 5], factor = 1;
            if (peak[i * 3 + 5] * 6 < sum)
            {
                factor *= 0.5f;
                if (peak[i * 3 + 4] * 6 < sum) factor *= 0.5f;
            }
            _shortFactor[ch * 3 + i] = factor;
        }

        Span<int> attacks = _attacks.AsSpan(ch * 4, 4);
        attacks.Clear();
        for (int i = 0; i < 12; i++)
            if (attacks[i / 3] == 0 && intensity[i] > _attackThresholds[ch]) attacks[i / 3] = i % 3 + 1;

        // the energy has to change between short blocks, or it is a periodic signal
        for (int i = 1; i < 4; i++)
        {
            float u = energy[i - 1], v = energy[i];
            if (Math.Max(u, v) < 40000 && u < 1.7f * v && v < 1.7f * u)
            {
                if (i == 1 && attacks[0] <= attacks[i]) attacks[0] = 0;
                attacks[i] = 0;
            }
        }
        if (attacks[0] <= _lastAttacks[ch]) attacks[0] = 0;
        if (_lastAttacks[ch] != 3 && attacks[0] + attacks[1] + attacks[2] + attacks[3] == 0) return true;
        if (attacks[1] != 0 && attacks[0] != 0) attacks[1] = 0;
        if (attacks[2] != 0 && attacks[1] != 0) attacks[2] = 0;
        if (attacks[3] != 0 && attacks[2] != 0) attacks[3] = 0;
        return false;
    }

    private void LongBlocks(ReadOnlySpan<float> left, ReadOnlySpan<float> right, bool isLong)
    {
        const int stride = LongSize + LameFft.Padding;
        Span<float> spectrum0 = _spectrumLong.AsSpan(0, stride), spectrum1 = _spectrumLong.AsSpan(stride, stride);
        _fftLong.Transform(left, spectrum0);
        if (_channels == 2) _fftLong.Transform(right, spectrum1);
        for (int ch = 0; ch < _psyChannels; ch++)
        {
            if (ch == 2) MidSide(spectrum0[..LongSize], spectrum1[..LongSize]);
            PowerSpectrum((ch & 1) == 0 ? spectrum0 : spectrum1, LongSize / 2, _power);
            ReadOnlySpan<float> power = _power.AsSpan(0, LongSize / 2 + 1), weights = _loudnessWeights;
            float total = 0;
            if (ch < 2)
            {
                float loudness = 0;
                for (int i = 0; i < 11; i++) loudness += power[i] * weights[i];
                for (int i = 11; i < weights.Length; i++)
                {
                    loudness += power[i] * weights[i];
                    total += power[i];
                }
                total += power[^1];
                _loudness[ch] = (float)(loudness * (1.0 / (14752.0 * 14752.0) / 512));
            }
            else for (int i = 11; i < power.Length; i++) total += power[i];
            _totalEnergy[ch] = total;
            MaskingLong(ch);
        }
        if (_psyChannels == 4 && isLong) MidSideThresholds(_long);
        for (int ch = 0; ch < _psyChannels; ch++)
        {
            ReadOnlySpan<float> eb = _eb.AsSpan(ch * Partitions, Partitions), thr = _thr.AsSpan(ch * Partitions, Partitions);
            var r = _ratio[ch];
            _long.ToBands(eb, thr, r.EnergyLong, r.ThresholdLong, 1);
            // short blocks get a guess from the long ones; if they are used, it is replaced later
            _longToShort.ToBands(eb, thr, r.EnergyShort, r.ThresholdShort, 3);
            Span<float> e = r.EnergyShort, t = r.ThresholdShort;
            for (int i = 0; i < 39; i += 3)
            {
                e[i + 1] = e[i + 2] = e[i];
                t[i] = t[i + 1] = t[i + 2] = t[i] * (float)(1.0 / 64f);
            }
        }
    }

    private void ShortBlocks(ReadOnlySpan<float> left, ReadOnlySpan<float> right)
    {
        const int stride = ShortSize + LameFft.Padding;
        for (int w = 0; w < 3; w++)
        {
            Span<float> spectrum0 = _spectrumShort.AsSpan(w * stride, stride), spectrum1 = _spectrumShort.AsSpan((3 + w) * stride, stride);
            _fftShort.Transform(left[(192 * (w + 1))..], spectrum0);
            if (_channels == 2) _fftShort.Transform(right[(192 * (w + 1))..], spectrum1);
            for (int ch = 0; ch < _psyChannels; ch++)
            {
                if (ch == 2) MidSide(spectrum0[..ShortSize], spectrum1[..ShortSize]);
                PowerSpectrum((ch & 1) == 0 ? spectrum0 : spectrum1, ShortSize / 2, _power);
                MaskingShort(ch);
            }
            if (_psyChannels == 4) MidSideThresholds(_short);
            for (int ch = 0; ch < _psyChannels; ch++)
                _short.ToBands(_eb.AsSpan(ch * Partitions, Partitions), _thr.AsSpan(ch * Partitions, Partitions),
                    _ratio[ch].EnergyShort.AsSpan(w), _ratio[ch].ThresholdShort.AsSpan(w), 3);
        }
    }

    /// <summary>Power of lines 0 to n from a Hartley transform of 2n values.</summary>
    private static void PowerSpectrum(ReadOnlySpan<float> x, int n, Span<float> power)
    {
        var reverse = Vector256.Create(7, 6, 5, 4, 3, 2, 1, 0);
        var half = Vector256.Create(0.5f);
        for (int k = 1; k <= n; k += 8)
        {
            Vector256<float> re = Vector256.Create(x[k..]), im = Vector256.Shuffle(Vector256.Create(x[(2 * n - k - 7)..]), reverse);
            ((re * re + im * im) * half).CopyTo(power[k..]);
        }
        power[0] = x[0] * x[0];
    }

    /// <summary>From tone (0 dB) to noise (9.3 dB).</summary>
    private static ReadOnlySpan<float> Tonality => [1.0f, 0.79433f, 0.63096f, 0.63096f, 0.63096f, 0.63096f, 0.63096f, 0.25119f, 0.11749f];
    private static ReadOnlySpan<sbyte> AddDelta => [2, 2, 2, 1, 1, 1, 0, 0, -1];

    /// <summary>Energy per partition, its peak line and, from peak and mean of the neighbourhood, an index of tonality.</summary>
    private void Energies(LamePsyConstants c, Span<float> eb, Span<float> max, Span<byte> index)
    {
        Span<float> avg = stackalloc float[Partitions];
        ReadOnlySpan<float> power = _power;
        ReadOnlySpan<int> lines = c.Lines;
        int n = c.Partitions;
        for (int b = 0, j = 0; b < n; b++)
        {
            float sum = 0, m = 0;
            foreach (float e in power.Slice(j, lines[b]))
            {
                sum += e;
                if (m < e) m = e;
            }
            j += lines[b];
            eb[b] = sum;
            max[b] = m;
            avg[b] = sum * c.InverseLines[b];
        }
        for (int b = 0; b < n; b++)
        {
            float a, m, count;
            int width;
            if (b == 0) (a, m, count, width) = (avg[0] + avg[1], Math.Max(max[0], max[1]), 2.0f, lines[0] + lines[1] - 1);
            else if (b == n - 1) (a, m, count, width) = (avg[b - 1] + avg[b], Math.Max(max[b - 1], max[b]), 2.0f, lines[b - 1] + lines[b] - 1);
            else (a, m, count, width) = (avg[b - 1] + avg[b] + avg[b + 1], Math.Max(Math.Max(max[b - 1], max[b]), max[b + 1]), 3.0f,
                lines[b - 1] + lines[b] + lines[b + 1] - 1);
            index[b] = a > 0.0f ? (byte)Math.Min((int)(20.0f * (m * count - a) / (a * width)), Tonality.Length - 1) : (byte)0;
        }
    }

    /// <summary>Convolves the energies with the spreading function: the masking of partition <paramref name="b"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float Spread(LamePsyConstants c, int b, ref int k, ReadOnlySpan<float> weighted, ReadOnlySpan<byte> index, out float factor)
    {
        int first = c.FirstMasker[b], count = c.LastMasker[b] - first + 1, delta = AddDelta[index[b]];
        ReadOnlySpan<float> s3 = c.Spreading.AsSpan(k, count), eb = weighted.Slice(first, count), tab = Tonality;
        ReadOnlySpan<byte> idx = index.Slice(first, count);
        k += count;
        int sum = idx[0];
        float ecb = s3[0] * eb[0] * tab[idx[0]];
        for (int i = 1; i < s3.Length; i++)
        {
            sum += idx[i];
            ecb = AddMasking(ecb, s3[i] * eb[i] * tab[idx[i]], Math.Abs(first + i - b) <= delta);
        }
        factor = tab[(1 + 2 * sum) / (2 * count)] * 0.5f;
        return ecb * factor;
    }

    /// <summary>Two maskers together mask more than each, if they are of similar strength.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float AddMasking(float m1, float m2, bool near)
    {
        if (m1 <= 0) return m2 < 0 ? 0 : m2;
        if (m2 <= 0) return m1;
        float max = Math.Max(m1, m2);
        float ratio = max / Math.Min(m1, m2);
        if (near) return ratio >= 3.6517412725483771f ? m1 + m2 : AddNear(m1 + m2, ratio);
        return ratio < 31.622776601683793f ? m1 + m2 : max;
    }

    private static float AddNear(float sum, float ratio)
    {
        ReadOnlySpan<float> table =
        [
            (float)(1.33352 * 1.33352), (float)(1.35879 * 1.35879), (float)(1.38454 * 1.38454), (float)(1.39497 * 1.39497), (float)(1.40548 * 1.40548),
            (float)(1.3537 * 1.3537), (float)(1.30382 * 1.30382), (float)(1.22321 * 1.22321), (float)(1.14758 * 1.14758), 1,
        ];
        return sum * table[(int)(LameMath.FastLog2(ratio) * (LameMath.Ln2 / LameMath.Ln10 * 16.0f))];
    }

    /// <summary>A threshold above the energy would let the quantizer take the noise from other bands.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float LimitThreshold(float thr, float eb, float max, float minVal, float factor, float maskingLower)
    {
        float x = max;
        x *= minVal;
        x *= factor;
        if (thr > x) thr = x;
        if (maskingLower > 1) thr *= maskingLower;
        if (thr > eb) thr = eb;
        if (maskingLower < 1) thr *= maskingLower;
        return thr;
    }

    private void MaskingShort(int ch)
    {
        var c = _short;
        Span<float> eb = _eb.AsSpan(ch * Partitions, Partitions), thr = _thr.AsSpan(ch * Partitions, Partitions), max = stackalloc float[Partitions];
        Span<byte> index = stackalloc byte[Partitions];
        Energies(c, eb, max, index);
        int k = 0;
        for (int b = 0; b < c.Partitions; b++)
        {
            float ecb = Spread(c, b, ref k, eb, index, out float factor);
            thr[b] = LimitThreshold(ecb, eb[b], max[b], c.MinVal[b], factor, c.MaskingLower[b] * MaskingLower);
        }
        eb[c.Partitions..].Clear();
        thr[c.Partitions..].Clear();
    }

    private void MaskingLong(int ch)
    {
        var c = _long;
        Span<float> eb = _eb.AsSpan(ch * Partitions, Partitions), thr = _thr.AsSpan(ch * Partitions, Partitions), max = stackalloc float[Partitions];
        Span<float> last1 = _long1.AsSpan(ch * Partitions, Partitions), last2 = _long2.AsSpan(ch * Partitions, Partitions);
        Span<byte> index = stackalloc byte[Partitions];
        Energies(c, eb, max, index);
        var previous = _blockType[ch & 1];
        int k = 0;
        for (int b = 0; b < c.Partitions; b++)
        {
            float ecb = Spread(c, b, ref k, eb, index, out float factor);
            float limit1 = 2 * last1[b], t;
            if (previous == LameBlockType.Short)
            {
                // the granule before had no long block analysis worth comparing with
                t = limit1 > 0 ? Math.Min(ecb, limit1) : (float)Math.Min(ecb, eb[b] * 0.3);
            }
            else
            {
                float limit2 = 16 * last2[b];
                if (limit2 <= 0) limit2 = ecb;
                if (limit1 <= 0) limit1 = ecb;
                t = Math.Min(ecb, previous == LameBlockType.Normal ? Math.Min(limit1, limit2) : limit1);
            }
            last2[b] = last1[b];
            last1[b] = ecb;
            thr[b] = LimitThreshold(t, eb[b], max[b], c.MinVal[b], factor, c.MaskingLower[b] * MaskingLower);
        }
        eb[c.Partitions..].Clear();
        thr[c.Partitions..].Clear();
    }

    /// <summary>Thresholds of mid and side, after Johnston and Ferreira (ICASSP 1992).</summary>
    private void MidSideThresholds(LamePsyConstants c)
    {
        float athFactor = _cfg.MsFix > 0 ? _cfg.AthOffsetFactor * AthAdjust : 1, msfix2 = _cfg.MsFix * 2f;
        ReadOnlySpan<float> demask = c.StereoDemask, hearing = c.Ath;
        ReadOnlySpan<float> ebMid = _eb.AsSpan(2 * Partitions, Partitions), ebSide = _eb.AsSpan(3 * Partitions, Partitions);
        Span<float> thrLeft = _thr.AsSpan(0, Partitions), thrRight = _thr.AsSpan(Partitions, Partitions);
        Span<float> thrMid = _thr.AsSpan(2 * Partitions, Partitions), thrSide = _thr.AsSpan(3 * Partitions, Partitions);
        for (int b = 0; b < c.Partitions; b++)
        {
            float l = thrLeft[b], r = thrRight[b], m = thrMid[b], s = thrSide[b], mid = m, side = s;
            if (l <= 1.58f * r && r <= 1.58f * l)
            {
                // masking of both channels differs by 2 dB or less
                mid = Math.Max(m, Math.Min(s, demask[b] * ebSide[b]));
                side = Math.Max(s, Math.Min(m, demask[b] * ebMid[b]));
            }
            if (_cfg.MsFix > 0)
            {
                float ath = hearing[b] * athFactor;
                float lr = Math.Min(Math.Max(l, ath), Math.Max(r, ath));
                m = Math.Max(mid, ath);
                s = Math.Max(side, ath);
                float ms = m + s;
                if (ms > 0 && lr * msfix2 < ms)
                {
                    float f = lr * msfix2 / ms;
                    m *= f;
                    s *= f;
                }
                mid = Math.Min(m, mid);
                side = Math.Min(s, side);
            }
            thrMid[b] = mid > ebMid[b] ? ebMid[b] : mid;
            thrSide[b] = side > ebSide[b] ? ebSide[b] : side;
        }
    }

    private void LimitPreEcho(int ch, ReadOnlySpan<float> last)
    {
        const float exponent1 = (float)(0.6 * 0.6f), exponent2 = (float)(0.3 * 0.6f);
        ReadOnlySpan<int> attacks = _attacks.AsSpan(ch * 4, 4);
        ReadOnlySpan<float> factors = _shortFactor.AsSpan(ch * 3, 3);
        for (Span<float> thm = _ratio[ch].ThresholdShort; thm.Length >= 3 && last.Length >= 3; thm = thm[3..], last = last[3..])
        {
            for (int w = 0; w < 3; w++)
            {
                float t = (float)(thm[w] * 0.8), t1 = t, previous = w > 0 ? thm[w - 1] : last[2];
                if (attacks[w] >= 2 || attacks[w + 1] == 1) t1 = Interpolate(previous, t, exponent1);
                t = Math.Min(t1, t);
                // t2 of the C code starts as the value before that limit, which changes nothing
                float t2 = t;
                if (attacks[w] == 1) t2 = Interpolate(previous, t, exponent2);
                else if (w == 0 ? _lastAttacks[ch] == 3 : attacks[w - 1] == 3)
                    t2 = Interpolate(w == 0 ? last[1] : w == 1 ? last[2] : thm[0], t, exponent2);
                t = Math.Min(t2, t);
                thm[w] = t * factors[w];
            }
        }

        static float Interpolate(float x, float y, float r) => y > 0.0f ? MathF.Pow(x / y, r) * y : 0.0f;
    }

    private static ReadOnlySpan<float> EntropyFactorsShort => [11.8f, 13.6f, 17.2f, 32, 46.5f, 51.3f, 57.5f, 67.1f, 71.5f, 84.6f, 97.6f, 130];
    private static ReadOnlySpan<float> EntropyFactorsLong =>
        [6.8f, 5.8f, 5.8f, 6.4f, 6.5f, 9.9f, 12.1f, 14.4f, 15, 18.9f, 21.6f, 26.9f, 34.2f, 40.2f, 46.8f, 56.5f, 60.7f, 73.9f, 85.7f, 93.4f, 126.1f];

    private float EntropyShort(LameRatio r)
    {
        float pe = 1236.28f / 4;
        for (int i = 0; i < 36; i++) AddEntropy(ref pe, r.EnergyShort[i], r.ThresholdShort[i], EntropyFactorsShort[i / 3]);
        return pe;
    }

    private float EntropyLong(LameRatio r)
    {
        float pe = 1124.23f / 4;
        for (int i = 0; i < 21; i++) AddEntropy(ref pe, r.EnergyLong[i], r.ThresholdLong[i], EntropyFactorsLong[i]);
        return pe;
    }

    private void AddEntropy(ref float pe, float en, float thm, float factor)
    {
        if (!(thm > 0)) return;
        float x = thm * MaskingLower;
        if (!(en > x)) return;
        pe = (float)(pe + factor * (en > x * 1e10f ? 10.0f * LameMath.Ln10 : LameMath.FastLog10(en / x)));
    }

    /// <summary>Follows the loudness: in quiet passages the threshold of hearing is lowered, by 12 dB per second or at once.</summary>
    public void AdjustAth(ReadOnlySpan<LameGranuleAnalysis> granules)
    {
        float max = 0;
        for (int gr = 0; gr < granules.Length; gr++)
        {
            float p = granules[gr].Loudness[0];
            p += _channels == 2 ? granules[gr].Loudness[1] : p;
            max = gr == 0 ? p : Math.Max(max, p);
        }
        max = (float)(max * 0.5);
        max *= _cfg.AthAdjustSensitivity;
        if (max > 0.03125)
        {
            if (AthAdjust >= 1.0) AthAdjust = 1.0f;
            else if (AthAdjust < _athLimit) AthAdjust = _athLimit;
            _athLimit = 1.0f;
            return;
        }
        float limit = (float)(31.98 * max + 0.000625);
        if (AthAdjust >= limit)
        {
            AthAdjust = (float)(AthAdjust * (limit * 0.075 + 0.925));
            if (AthAdjust < limit) AthAdjust = limit;
        }
        else if (_athLimit >= limit) AthAdjust = limit;
        else if (AthAdjust < _athLimit) AthAdjust = _athLimit;
        _athLimit = limit;
    }
}
