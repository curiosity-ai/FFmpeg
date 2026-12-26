// Port of LAME libmp3lame/lame.c, presets.c, set_get.c (LGPL-2.0-or-later; Copyright (c) 1999-2000 Mark Taylor,
// 2000-2005 Takehiro Tominaga, 2000-2017 Robert Hegemann, 2000-2008 Gabriel Bouvigne, 2000-2005 Alexander Leidinger).
using SharpFF.Util;

namespace SharpFF.Codec.Lame;

internal enum LameRateMode { Cbr, Abr, Vbr }

internal enum LameStereoMode { Stereo = 0, JointStereo = 1, Mono = 3 }

/// <summary>What the caller asks for; the wrapper of FFmpeg can set these and no others.</summary>
internal sealed record LameSettings
{
    public required int SampleRate { get; init; }
    public required int Channels { get; init; }
    public LameRateMode Mode { get; init; }
    /// <summary>CBR and ABR. 0 in CBR mode: chosen from the sample rate.</summary>
    public int BitRateKbps { get; init; }
    /// <summary>VBR: 0 (best) to 9.999.</summary>
    public float VbrQuality { get; init; } = 4;
    /// <summary>0 (slow) to 9 (fast), -1: default.</summary>
    public int Quality { get; init; } = -1;
    /// <summary>Hz; 0: chosen from the bit rate or quality.</summary>
    public int LowPass { get; init; }
    public bool JointStereo { get; init; } = true;
    public bool Reservoir { get; init; } = true;
    public bool Copyright { get; init; }
    public bool Original { get; init; } = true;
    public bool StrictIso { get; init; }
}

/// <summary>
/// All parameters that are fixed for the whole stream: lame_init_params with the presets. Output rate = input rate, so LAME's own
/// resampler and everything that chooses a sample rate have no counterpart here.
/// </summary>
internal sealed class LameConfig
{
    public readonly LameSettings Settings;
    public readonly LameRateMode Mode;
    public readonly LameStereoMode Stereo;
    public readonly int SampleRate, Channels, Granules;
    /// <summary>1: MPEG-1, 0: MPEG-2 and 2.5.</summary>
    public readonly int Version;
    public readonly int SampleRateIndex, SideInfoLength, BufferConstraint;
    /// <summary>CBR: the bit rate and its index. ABR: the mean bit rate.</summary>
    public readonly int BitRateKbps, BitRateIndex, MeanBitRateKbps;
    /// <summary>ABR: of the mean bit rate.</summary>
    public readonly float CompressionRatio;
    public readonly int MinRateIndex = 1, MaxRateIndex = 14;
    /// <summary>Bytes * sample rate that whole slots cannot express, spread over the frames as padding (CBR).</summary>
    public readonly int FractionalSlots;
    public readonly bool ReservoirDisabled;
    public readonly int VbrQuality = 4;
    public readonly float VbrQualityFraction;

    // the amount of work, from the quality level
    public readonly int NoiseShaping, NoiseShapingAmp;
    public readonly bool SubblockGain, BestHuffman, SubstepShaping, FullOuterLoop, GuessScalefactors;
    public readonly bool Sfb21Extra;

    // psychoacoustics
    public readonly float MinVal, AthFixpoint, AthCurve, AthOffsetDb, AthOffsetFactor, AthAdjustSensitivity;
    public readonly float MaskAdjust, MaskAdjustShort, MsFix, InterChannelRatio, Sfb21AdjustDb;
    public readonly float AttackThreshold, AttackThresholdSide;
    public readonly bool TemporalMasking;
    public readonly float Scale;

    public readonly float[] PolyphaseGain = new float[32];
    public readonly int[] BandsLong, BandsShort;

    private readonly record struct VbrPreset(bool NoSfb21, float ShortLrm, float ShortSide, float Mask, float MaskShort, float AthLower,
        float AthCurve, float AthSensitivity, float InterChannel, bool SafeJoint, int Sfb21, float MsFix, float MinVal, float AthFixpoint);

    private static VbrPreset VbrPresetOf(int v) => v switch
    {
        0 => new(false, 4.20f, 25.0f, -6.8f, -6.8f, 7.1f, 1, 0, 0, true, 31, 1.000f, 5, 100),
        1 => new(false, 4.20f, 25.0f, -4.8f, -4.8f, 5.4f, 1.4f, -1, 0, true, 27, 1.122f, 5, 98),
        2 => new(false, 4.20f, 25.0f, -2.6f, -2.6f, 3.7f, 2.0f, -3, 0, true, 23, 1.288f, 5, 97),
        3 => new(true, 4.20f, 25.0f, -1.6f, -1.6f, 2.0f, 2.0f, -5, 0, true, 18, 1.479f, 5, 96),
        4 => new(true, 4.20f, 25.0f, -0.0f, -0.0f, 0.0f, 2.0f, -8, 0, true, 12, 1.698f, 5, 95),
        5 => new(true, 4.20f, 25.0f, 1.3f, 1.3f, -6, 3.5f, -11, 0, true, 8, 1.950f, 5, 94.2f),
        6 => new(true, 4.50f, 100.0f, 2.2f, 2.3f, -12.0f, 6.0f, -14, 0, true, 4, 2.239f, 3, 93.9f),
        7 => new(true, 4.80f, 200.0f, 2.7f, 2.7f, -18.0f, 9.0f, -17, 0, true, 0, 2.570f, 1, 93.6f),
        8 => new(true, 5.30f, 300.0f, 2.8f, 2.8f, -21.0f, 10.0f, -23, 0.0002f, false, 0, 2.951f, 0, 93.3f),
        9 => new(true, 6.60f, 300.0f, 2.8f, 2.8f, -23.0f, 11.0f, -25, 0.0006f, false, 0, 3.388f, 0, 93.3f),
        _ => new(true, 25.00f, 300.0f, 2.8f, 2.8f, -25.0f, 12.0f, -27, 0.0025f, false, 0, 3.500f, 0, 93.3f),
    };

    private static VbrPreset VbrPresetOf(int v, float x)
    {
        var p = VbrPresetOf(v);
        var q = VbrPresetOf(v + 1);
        float Mix(float a, float b) => a + x * (b - a);
        return new(p.NoSfb21, Mix(p.ShortLrm, q.ShortLrm), Mix(p.ShortSide, q.ShortSide), Mix(p.Mask, q.Mask), Mix(p.MaskShort, q.MaskShort),
            Mix(p.AthLower, q.AthLower), Mix(p.AthCurve, q.AthCurve), Mix(p.AthSensitivity, q.AthSensitivity), Mix(p.InterChannel, q.InterChannel),
            p.SafeJoint, (int)(p.Sfb21 + x * (q.Sfb21 - p.Sfb21)), Mix(p.MsFix, q.MsFix), Mix(p.MinVal, q.MinVal), Mix(p.AthFixpoint, q.AthFixpoint));
    }

    private readonly record struct AbrPreset(int Kbps, bool SafeJoint, float MsFix, float ShortLrm, float ShortSide, float Scale, float Mask,
        float AthLower, float AthCurve, float InterChannel, bool SfScale);

    private static readonly AbrPreset[] s_abrPresets =
    [
        new(8, false, 0, 6.60f, 145, 0.95f, 0, -30.0f, 11, 0.0012f, true),
        new(16, false, 0, 6.60f, 145, 0.95f, 0, -25.0f, 11, 0.0010f, true),
        new(24, false, 0, 6.60f, 145, 0.95f, 0, -20.0f, 11, 0.0010f, true),
        new(32, false, 0, 6.60f, 145, 0.95f, 0, -15.0f, 11, 0.0010f, true),
        new(40, false, 0, 6.60f, 145, 0.95f, 0, -10.0f, 11, 0.0009f, true),
        new(48, false, 0, 6.60f, 145, 0.95f, 0, -10.0f, 11, 0.0009f, true),
        new(56, false, 0, 6.60f, 145, 0.95f, 0, -6.0f, 11, 0.0008f, true),
        new(64, false, 0, 6.60f, 145, 0.95f, 0, -2.0f, 11, 0.0008f, true),
        new(80, false, 0, 6.60f, 145, 0.95f, 0, .0f, 8, 0.0007f, true),
        new(96, false, 2.50f, 6.60f, 145, 0.95f, 0, 1.0f, 5.5f, 0.0006f, true),
        new(112, false, 2.25f, 6.60f, 145, 0.95f, 0, 2.0f, 4.5f, 0.0005f, true),
        new(128, false, 1.95f, 6.40f, 140, 0.95f, 0, 3.0f, 4, 0.0002f, true),
        new(160, true, 1.79f, 6.00f, 135, 0.95f, -2, 5.0f, 3.5f, 0, true),
        new(192, true, 1.49f, 5.60f, 125, 0.97f, -4, 7.0f, 3, 0, false),
        new(224, true, 1.25f, 5.20f, 125, 0.98f, -6, 9.0f, 2, 0, false),
        new(256, true, 0.97f, 5.20f, 125, 1.00f, -8, 10.0f, 1, 0, false),
        new(320, true, 0.90f, 5.20f, 125, 1.00f, -10, 12.0f, 0, 0, false),
    ];

    private static ReadOnlySpan<int> LowPassOfRate =>
        [2000, 3700, 3900, 5500, 7000, 7500, 10000, 11000, 13500, 15100, 15600, 17000, 17500, 18600, 19400, 19700, 20500];
    private static ReadOnlySpan<int> LowPassOfQuality => [24000, 19500, 18500, 18000, 17500, 17000, 16500, 15600, 15200, 7230, 3950];

    public LameConfig(LameSettings s)
    {
        Settings = s;
        Mode = s.Mode;
        SampleRate = s.SampleRate;
        Channels = s.Channels;
        Stereo = Channels == 1 ? LameStereoMode.Mono : s.JointStereo ? LameStereoMode.JointStereo : LameStereoMode.Stereo;
        SampleRateIndex = SampleRate switch
        {
            44100 or 22050 or 11025 => 0, 48000 or 24000 or 12000 => 1, 32000 or 16000 or 8000 => 2,
            _ => throw SharpFFException.InvalidArgument($"libmp3lame: unsupported sample rate {SampleRate}"),
        };
        Version = SampleRate >= 32000 ? 1 : 0;
        Granules = SampleRate <= 24000 ? 1 : 2;
        ReservoirDisabled = !s.Reservoir;

        int brate = s.BitRateKbps, mean = 128;
        if (Mode == LameRateMode.Abr) mean = brate;
        else if (Mode == LameRateMode.Cbr && brate == 0) // LAME's default compression ratio, 128 kbit/s for a CD
            brate = NearestBitRate((int)(SampleRate * 16 * Channels / (1.0e3 * 11.025f)));
        mean = SampleRate < 16000 ? Math.Clamp(mean, 8, 64) : SampleRate < 32000 ? Math.Clamp(mean, 8, 160) : Math.Clamp(mean, 32, 320);
        CompressionRatio = (float)(SampleRate * 16 * Channels / (1.0e3 * mean));
        if (Mode == LameRateMode.Vbr)
        {
            float q = Math.Min(Math.Max(s.VbrQuality, 0), 9.999f);
            VbrQuality = (int)q;
            VbrQualityFraction = q - VbrQuality;
        }

        int lowpass = s.LowPass;
        if (lowpass == 0)
        {
            double f;
            if (Mode == LameRateMode.Vbr)
            {
                double a = LowPassOfQuality[VbrQuality], b = LowPassOfQuality[VbrQuality + 1], m = VbrQualityFraction;
                f = a + m * (b - a);
            }
            else
            {
                f = LowPassOfRate[NearestFullRate((ushort)(Mode == LameRateMode.Cbr ? brate : mean))];
                if (Stereo == LameStereoMode.Mono) f *= 1.5;
            }
            lowpass = (int)f;
        }
        lowpass = Math.Min(Mode == LameRateMode.Vbr ? 24000 : 20500, lowpass);
        lowpass = Math.Min(SampleRate / 2, lowpass);
        InitPolyphaseFilter(lowpass);

        int kind = SampleRateIndex + 3 * Version + (SampleRate < 16000 ? 6 : 0);
        BandsLong = LameTables.BandsLong.Slice(kind * 23, 23).ToArray();
        BandsShort = LameTables.BandsShort.Slice(kind * 14, 14).ToArray();
        SideInfoLength = Granules == 2 ? Channels == 1 ? 4 + 17 : 4 + 32 : Channels == 1 ? 4 + 9 : 4 + 17;

        bool safeJoint;
        float msfix, athLower;
        int quality = s.Quality < 0 ? 3 : Math.Min(s.Quality, 9);
        if (Mode == LameRateMode.Vbr)
        {
            // only a few levels are different in VBR: 0 to 4, 5 and 6, 7 to 9
            quality = quality < 5 ? 0 : Math.Min(quality, 7);
            var p = VbrPresetOf(VbrQuality, VbrQualityFraction);
            (AttackThreshold, AttackThresholdSide) = (p.ShortLrm, p.ShortSide);
            (MaskAdjust, MaskAdjustShort) = (p.Mask, p.MaskShort);
            (athLower, AthCurve, AthFixpoint, MinVal) = (p.AthLower, p.AthCurve, p.AthFixpoint, p.MinVal);
            AthAdjustSensitivity = (float)Math.Pow(10.0, p.AthSensitivity / -10.0);
            InterChannelRatio = p.InterChannel;
            safeJoint = p.SafeJoint;
            msfix = p.MsFix;
            Sfb21AdjustDb = p.Sfb21 * 0.25f;
            Sfb21Extra = !p.NoSfb21 && SampleRate > 44000;
            NoiseShaping = 1;
            Scale = 1;
        }
        else
        {
            if (Mode == LameRateMode.Cbr) mean = brate = NearestBitRate(brate);
            mean = Math.Clamp(mean, 8, 320);
            var p = s_abrPresets[NearestFullRate((ushort)mean)];
            (AttackThreshold, AttackThresholdSide) = (p.ShortLrm, p.ShortSide);
            MaskAdjust = p.Mask;
            MaskAdjustShort = (float)(p.Mask * (p.Mask > 0 ? .9 : 1.1));
            (athLower, AthCurve, AthFixpoint) = (p.AthLower, p.AthCurve, 0);
            MinVal = (float)(5.0 * (p.Kbps / 320.0));
            AthAdjustSensitivity = 1;
            InterChannelRatio = p.InterChannel;
            safeJoint = p.SafeJoint;
            msfix = p.MsFix;
            NoiseShaping = p.SfScale ? 2 : 1;
            Scale = p.Scale;
            TemporalMasking = true;
        }
        MsFix = Math.Abs(msfix) > 0.0 ? msfix : safeJoint && Stereo == LameStereoMode.JointStereo ? 1.0f : 3.5f;
        AthOffsetDb = 0 - athLower;
        AthOffsetFactor = MathF.Pow(10f, AthOffsetDb * 0.1f);

        if (Mode == LameRateMode.Cbr)
        {
            BitRateKbps = brate;
            BitRateIndex = RateIndex(brate);
            FractionalSlots = (int)((Version + 1) * 72000L * brate % SampleRate);
        }
        else
        {
            if (SampleRate < 16000) MaxRateIndex = 8;
            mean = Math.Clamp(mean, LameTables.BitRate(Version, MinRateIndex), LameTables.BitRate(Version, MaxRateIndex));
        }
        MeanBitRateKbps = mean;

        if (quality >= 7)
        {
            NoiseShaping = 0;
            GuessScalefactors = Mode == LameRateMode.Vbr;
        }
        else
        {
            NoiseShapingAmp = quality switch { <= 1 => 2, <= 3 => 1, _ => 0 };
            SubblockGain = true;
            BestHuffman = quality <= 4;
            SubstepShaping = quality <= 2;
            FullOuterLoop = quality == 0;
        }

        // a frame of the highest bit rate; LAME's default leaves room for the largest granules instead
        int maxKbps = LameTables.BitRate(Version, SampleRate < 16000 ? 8 : 14);
        BufferConstraint = s.StrictIso ? 8 * ((Version + 1) * 72000 * maxKbps / SampleRate) : 7680 * (Version + 1);
    }

    private int NearestBitRate(int kbps)
    {
        int table = SampleRate < 16000 ? 2 : Version, best = LameTables.BitRate(table, 1);
        for (int i = 2; i <= 14; i++)
        {
            int r = LameTables.BitRate(table, i);
            if (r > 0 && Math.Abs(r - kbps) < Math.Abs(best - kbps)) best = r;
        }
        return best;
    }

    private int RateIndex(int kbps)
    {
        int table = SampleRate < 16000 ? 2 : Version;
        for (int i = 1; i <= 14; i++)
            if (LameTables.BitRate(table, i) == kbps) return i;
        return 8;
    }

    /// <summary>Index of the nearest rate in the tables that go by bit rate.</summary>
    private static int NearestFullRate(ushort kbps)
    {
        ReadOnlySpan<int> rates = [8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320];
        for (int b = 0; b < 16; b++)
            if (kbps < rates[b + 1]) return rates[b + 1] - kbps > kbps - rates[b] ? b : b + 1;
        return 16;
    }

    /// <summary>The low-pass is a gain for each of the 32 polyphase bands.</summary>
    private void InitPolyphaseFilter(int lowpass)
    {
        float lowpass1 = 0, lowpass2 = 0;
        if (lowpass > 0 && lowpass < SampleRate / 2)
        {
            lowpass1 = lowpass2 = (float)(2.0 * lowpass);
            lowpass1 /= SampleRate;
            lowpass2 /= SampleRate;
        }
        if (lowpass1 > 0)
        {
            int lowpassBand = 32, minBand = 999;
            for (int band = 0; band <= 31; band++)
            {
                float freq = (float)(band / 31.0);
                if (freq >= lowpass2) lowpassBand = Math.Min(lowpassBand, band);
                if (lowpass1 < freq && freq < lowpass2) minBand = Math.Min(minBand, band);
            }
            lowpass1 = (float)(((minBand == 999 ? lowpassBand : minBand) - .75) / 31.0);
            lowpass2 = (float)(lowpassBand / 31.0);
        }
        for (int band = 0; band < 32; band++)
        {
            float freq = band / 31.0f;
            PolyphaseGain[band] = lowpass2 > lowpass1 ? Coefficient((float)((freq - lowpass1) / (lowpass2 - lowpass1 + 1e-20))) : 1;
        }

        static float Coefficient(float x) => x > 1.0f ? 0 : x <= 0 ? 1 : (float)Math.Cos(Math.PI / 2 * x);
    }

    /// <summary>
    /// ATHformula: absolute threshold of hearing in dB, by Painter and Spanias, modified by Gabriel Bouvigne.
    /// A negative frequency asks for the lowest value.
    /// </summary>
    public float Ath(float f)
    {
        (float min, float max) = Mode == LameRateMode.Vbr ? (3.41f, 16.1f) : (0.1f, 24.0f);
        if (f < -.3) f = 3410;
        f /= 1000;
        f = Math.Min(max, Math.Max(min, f));
        return (float)(3.640 * Math.Pow(f, -0.8)
            - 6.800 * Math.Exp(-0.6 * Math.Pow(f - 3.4, 2.0))
            + 6.000 * Math.Exp(-0.15 * Math.Pow(f - 8.7, 2.0))
            + (0.6 + 0.04 * AthCurve) * 0.001 * Math.Pow(f, 4.0));
    }
}
