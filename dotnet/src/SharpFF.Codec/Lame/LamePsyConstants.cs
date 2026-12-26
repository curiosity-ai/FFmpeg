// Port of the set-up in LAME libmp3lame/psymodel.c (LGPL-2.0-or-later; Copyright (c) 1999-2000 Mark Taylor, 2001-2002 Naoki Shibata,
// 2000-2003 Takehiro Tominaga, 2000-2012 Robert Hegemann, 2000-2005 Gabriel Bouvigne, 2000-2005 Alexander Leidinger).
namespace SharpFF.Codec.Lame;

/// <summary>
/// How the lines of a transform are grouped to partitions of about a third of a bark, how those spread their masking and how they
/// map to scale factor bands. Every assignment to a float is a rounding of the C code.
/// </summary>
internal sealed class LamePsyConstants
{
    public const int MaxPartitions = 64;

    public readonly int Partitions, Bands;
    public readonly int[] Lines = new int[MaxPartitions];
    public readonly float[] InverseLines = new float[MaxPartitions];
    /// <summary>Partition in which a band ends, and the share of it that belongs to this band.</summary>
    public readonly int[] LastPartition;
    public readonly float[] LastWeight;
    /// <summary>Masking level difference between mid and side.</summary>
    public readonly float[] StereoDemask = new float[MaxPartitions];
    public readonly float[] MinVal = new float[MaxPartitions], MaskingLower = new float[MaxPartitions], Ath = new float[MaxPartitions];
    /// <summary>Spreading function: for each partition the first and last masker, factors one after the other.</summary>
    public readonly int[] FirstMasker = new int[MaxPartitions], LastMasker = new int[MaxPartitions];
    public float[] Spreading = [];

    private const float LongBlockFactor = 0.1f;

    /// <summary>Only the grouping: enough to give long block results to the bands of short blocks.</summary>
    public LamePsyConstants(float sampleRate, int fftSize, int mdctSize, ReadOnlySpan<int> bands)
    {
        Bands = bands.Length - 1;
        LastPartition = new int[Bands];
        LastWeight = new float[Bands];
        var start = new float[MaxPartitions + 1];
        float mdctFraction = sampleRate / (2.0f * mdctSize), deltaFreq = fftSize / (2.0f * mdctSize);
        var partition = new int[fftSize / 2 + 1];
        float step = sampleRate / fftSize;
        int j = 0, i;
        for (i = 0; i < MaxPartitions; i++)
        {
            float bark = LameMath.FrequencyToBark(step * j);
            start[i] = step * j;
            int end = j;
            while (LameMath.FrequencyToBark(step * end) - bark < .34 && end <= fftSize / 2) end++;
            Lines[i] = end - j;
            InverseLines[i] = end > j ? 1.0f / (end - j) : 0;
            Partitions = i + 1;
            while (j < end) partition[j++] = i;
            if (j > fftSize / 2)
            {
                j = fftSize / 2;
                i++;
                break;
            }
        }
        start[i] = step * j;

        j = 0;
        for (i = 0; i < Partitions; i++)
        {
            StereoDemask[i] = Demask(step * (j + Lines[i] / 2));
            j += Lines[i];
        }
        for (; i < MaxPartitions; i++) StereoDemask[i] = 1;

        for (int b = 0; b < Bands; b++)
        {
            int end = bands[b + 1];
            int last = Math.Min((int)Math.Floor(.5 + deltaFreq * (end - .5)), fftSize / 2);
            int bo = LastPartition[b] = partition[last];
            float weight = (mdctFraction * end - start[bo]) / (start[bo + 1] - start[bo]);
            LastWeight[b] = weight < 0 ? 0 : weight > 1 ? 1 : weight;
        }

        static float Demask(double f)
        {
            double arg = LameMath.FrequencyToBark((float)f);
            arg = Math.Min(arg, 15.5) / 15.5;
            return (float)Math.Pow(10.0, 1.25 * (1 - Math.Cos(Math.PI * arg)) - 2.5);
        }
    }

    /// <summary>Everything for one block size.</summary>
    public LamePsyConstants(LameConfig cfg, bool isShort)
        : this(cfg.SampleRate, isShort ? 256 : 1024, isShort ? 192 : 576, isShort ? cfg.BandsShort : cfg.BandsLong)
    {
        int fftSize = isShort ? 256 : 1024;
        float rate = cfg.SampleRate;
        var bark = new float[MaxPartitions];
        var width = new float[MaxPartitions];
        var norm = new float[MaxPartitions];
        float step = rate / fftSize;
        for (int k = 0, j = 0; k < Partitions; k++)
        {
            int w = Lines[k];
            float bark1 = LameMath.FrequencyToBark(step * j), bark2 = LameMath.FrequencyToBark(step * (j + w - 1));
            bark[k] = (float)(.5 * (bark1 + bark2));
            bark1 = LameMath.FrequencyToBark((float)(step * (j - .5)));
            bark2 = LameMath.FrequencyToBark((float)(step * (j + w - .5)));
            width[k] = bark2 - bark1;
            j += w;
        }

        float minValLow = 0f - cfg.MinVal;
        for (int i = 0, j = 0; i < Partitions; i++)
        {
            double snr = 0;
            if (isShort) snr = bark[i] >= 13f ? -4.5f * (bark[i] - 13f) / (24f - 13f) + -8.25f * (24f - bark[i]) / (24f - 13f) : -8.25f;
            norm[i] = (float)Math.Pow(10.0, snr / 10.0);

            double x = float.MaxValue;
            for (int k = 0; k < Lines[i]; k++, j++)
            {
                float freq = (float)(rate * j / (1000.0 * fftSize));
                float level = cfg.Ath(freq * 1000) - 20;
                level = (float)Math.Pow(10.0, 0.1 * level);
                level *= Lines[i];
                if (x > level) x = level;
            }
            Ath[i] = (float)x;

            // at low frequencies the strength of the masking is limited
            if (isShort)
            {
                x = 7.0 * (bark[i] / 12f - 1.0);
                if (bark[i] > 12f) x *= 1 + Math.Log(1 + x) * 3.1;
                if (bark[i] < 12f) x *= 1 + Math.Log(1 - x) * 2.3;
            }
            else x = 20.0 * (bark[i] / 10f - 1.0);
            if (x > 6) x = 30;
            if (x < minValLow) x = minValLow;
            if (cfg.SampleRate < 44000) x = 30;
            x -= 8.0;
            MinVal[i] = (float)(Math.Pow(10.0, x / 10.0) * Lines[i]);
        }
        InitSpreading(bark, width, norm);

        ReadOnlySpan<float> skew = [-7.4f, -7.4f, -7.4f, -9.5f, -7.4f, -6.1f, -5.5f, -4.7f, -4.7f, -4.7f, -4.7f];
        int q = cfg.VbrQuality;
        float sk = q < 4 ? skew[0] : skew[q] + cfg.VbrQualityFraction * (skew[q] - skew[q + 1]);
        for (int b = 0; b < MaxPartitions; b++)
            MaskingLower[b] = b < Partitions ? MathF.Pow(10f, sk * ((float)(Partitions - b) / Partitions) * LongBlockFactor) : 1f;
    }

    private void InitSpreading(float[] bark, float[] width, float[] norm)
    {
        var s3 = new float[MaxPartitions, MaxPartitions];
        int count = 0, n = Partitions;
        for (int i = 0; i < n; i++)
        {
            for (int j = 0; j < n; j++)
            {
                float v = Spread(bark[i] - bark[j]) * width[j];
                s3[i, j] = v * norm[i];
            }
            int first = 0, last = n - 1;
            while (first < n && !(s3[i, first] > 0)) first++;
            while (last > 0 && !(s3[i, last] > 0)) last--;
            (FirstMasker[i], LastMasker[i]) = (first, last);
            count += last - first + 1;
        }
        Spreading = new float[count];
        for (int i = 0, k = 0; i < n; i++)
            for (int j = FirstMasker[i]; j <= LastMasker[i]; j++) Spreading[k++] = s3[i, j];
    }

    /// <summary>Spreading function in units of energy.</summary>
    private static float Spread(float bark)
    {
        float t = bark >= 0 ? bark * 3 : (float)(bark * 1.5), x = 0;
        if (t >= 0.5 && t <= 2.5)
        {
            float temp = (float)(t - 0.5);
            x = (float)(8.0 * (temp * temp - 2.0 * temp));
        }
        t = (float)(t + 0.474);
        float y = (float)(15.811389 + 7.5 * t - 17.5 * Math.Sqrt(1.0 + t * t));
        if (y <= -60.0) return 0;
        t = (float)Math.Exp((x + y) * (LameMath.Ln10 / 10));
        return (float)(t / .6609193);
    }

    /// <summary>
    /// Sums energies and thresholds of partitions over scale factor bands, stored at every <paramref name="stride"/>th place;
    /// a partition across a border is split.
    /// </summary>
    public void ToBands(ReadOnlySpan<float> eb, ReadOnlySpan<float> thr, Span<float> en, Span<float> thm, int stride)
    {
        float e = 0, t = 0;
        int sb = 0;
        for (int b = 0; sb < Bands; b++, sb++)
        {
            int limit = Math.Min(LastPartition[sb], Partitions);
            for (; b < limit; b++)
            {
                e += eb[b];
                t += thr[b];
            }
            if (b >= Partitions)
            {
                en[sb * stride] = e;
                thm[sb * stride] = t;
                sb++;
                break;
            }
            float current = LastWeight[sb], next = 1.0f - current;
            e += current * eb[b];
            t += current * thr[b];
            en[sb * stride] = e;
            thm[sb * stride] = t;
            e = next * eb[b];
            t = next * thr[b];
        }
        for (; sb < Bands; sb++) en[sb * stride] = thm[sb * stride] = 0;
    }
}
