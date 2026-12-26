// Port of libavcodec/aacenc.h, aacenc_utils.h, psymodel.h and libavutil/ffmath.h (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using SharpFF.Util;

namespace SharpFF.Codec.Aac;

internal enum AacCoder { TwoLoop, Fast, Nmr }

/// <summary>AACPCEInfo; pairing and height are [3][8], index is [4][8].</summary>
internal sealed record PceInfo(ChannelLayout Layout, byte[] NumEle, byte[] Pairing, byte[] Index, byte[] Height, byte[] ConfigMap, byte[] ReorderMap);

/// <summary>The configuration shared by the encoder and its psychoacoustic model (the used part of AVCodecContext and AACEncOptions).</summary>
internal sealed class EncConfig
{
    public AacCoder Coder;
    public bool Pns, Tns;
    public int MidSide, IntensityStereo, NmrSpeed, Rc;
    public bool QScale;
    public int GlobalQuality, SampleRate, Channels, Bandwidth;
    public long BitRate, BitRateTolerance;
    /// <summary>global_quality, or its nominal value 120.</summary>
    public int Quality => GlobalQuality != 0 ? GlobalQuality : 120;
    public float RefLambda => GlobalQuality > 0 ? GlobalQuality : 120;
}

/// <summary>SingleChannelElement with its IndividualChannelStream and TemporalNoiseShaping.</summary>
internal sealed class EncChannel
{
    // ics
    public int MaxSfb, NumSwb, NumWindows, TnsMaxBands;
    public WindowSequence Window, PrevWindow;
    public bool Kbd, PrevKbd;
    public readonly byte[] GroupLen = new byte[8];
    public ushort[] SwbOffset = [];
    public byte[] SwbSizes = [];
    public readonly bool[] WindowClipping = new bool[8];
    public float ClipAvoidance;
    public bool Is8 => Window == WindowSequence.EightShort;

    public readonly EncTnsData Tns = new();
    public readonly byte[] BandType = new byte[128], BandAlt = new byte[128];
    public readonly int[] SfIdx = new int[128];
    public readonly bool[] Zeroes = new bool[128], CanPns = new bool[128];
    public readonly float[] IsEner = new float[128], PnsEner = new float[128];
    public readonly float[] PCoeffs = new float[1024], Coeffs = new float[1024], RetBuf = new float[2048];

    /// <summary>ff_init_nextband_map</summary>
    public void InitNextBand(Span<byte> next)
    {
        next = next[..128];
        int prev = 0;
        for (int g = 0; g < 128; g++) next[g] = (byte)g;
        for (int w = 0; w < NumWindows; w += GroupLen[w])
            for (int g = 0; g < NumSwb; g++)
                if (!Zeroes[w * 16 + g] && BandType[w * 16 + g] < Aac.BandType.Reserved)
                    prev = next[prev] = (byte)(w * 16 + g);
        next[prev] = (byte)prev;
    }

    /// <summary>ff_sfdelta_can_remove_band</summary>
    public bool CanRemoveBand(ReadOnlySpan<byte> next, int prevSf, int band)
    {
        int sf = SfIdx[next[band]];
        return prevSf >= 0 && sf >= prevSf - EncMath.ScaleMaxDiff && sf <= prevSf + EncMath.ScaleMaxDiff;
    }

    /// <summary>ff_sfdelta_can_replace</summary>
    public bool CanReplace(ReadOnlySpan<byte> next, int prevSf, int newSf, int band)
    {
        int sf = SfIdx[next[band]];
        return newSf >= prevSf - EncMath.ScaleMaxDiff && newSf <= prevSf + EncMath.ScaleMaxDiff
            && sf >= newSf - EncMath.ScaleMaxDiff && sf <= newSf + EncMath.ScaleMaxDiff;
    }
}

/// <summary>TemporalNoiseShaping; filters are indexed [window * 4 + filter], coefficients [(window * 4 + filter) * 20 + i].</summary>
internal sealed class EncTnsData
{
    public bool Present;
    public readonly int[] NFilt = new int[8], Length = new int[32], Direction = new int[32], Order = new int[32];
    public readonly int[] CoefIdx = new int[32 * AacCommon.TnsMaxOrder];
    public readonly float[] Coef = new float[32 * AacCommon.TnsMaxOrder];

    public void Clear()
    {
        Present = false;
        Array.Clear(NFilt);
        Array.Clear(Length);
        Array.Clear(Direction);
        Array.Clear(Order);
        Array.Clear(CoefIdx);
        Array.Clear(Coef);
    }
}

/// <summary>ChannelElement</summary>
internal sealed class EncElement
{
    public bool CommonWindow, IsMode;
    public int MsMode;
    public readonly bool[] MsMask = new bool[128], IsMask = new bool[128];
    public readonly EncChannel[] Ch = [new(), new()];
}

/// <summary>FFPsyBand</summary>
internal struct PsyBand
{
    public float Energy, Threshold, Spread;
    public int Bits;
}

/// <summary>FFPsyWindowInfo</summary>
internal struct WindowInfo
{
    public WindowSequence Type, PrevType;
    public bool Kbd;
    public int NumWindows;
    public WindowBytes Grouping;
}

[InlineArray(8)]
internal struct WindowBytes
{
    private byte _e;
}

internal static class EncMath
{
    public const int ScaleDiv512 = 36, ScaleOnePos = 140, ScaleMaxPos = 255, ScaleMaxDiff = 60, ScaleDiffZero = 60;
    public const int PowSf2Zero = 200, NoisePre = 256, NoisePreBits = 9, NoiseOffset = 90;
    public const float CQuant = 0.4054f, RoundStandard = 0.4054f, RoundToZero = 0.1054f;
    public const float FltMin = 1.17549435e-38f, FltEpsilon = 1.1920929e-7f, FltMax = float.MaxValue;

    /// <summary>Arrays instead of the generated spans: these are read once per band and candidate.</summary>
    public static readonly float[] Pow2Sf = AacEncTables.Pow2Sf.ToArray(), Pow34Sf = AacEncTables.Pow34Sf.ToArray();
    private static readonly ulong[] s_exp2 = MakeExp2();

    /// <summary>FFMAX (a NaN in a gives b, unlike MathF.Max).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float Max(float a, float b) => a > b ? a : b;
    /// <summary>FFMIN</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float Min(float a, float b) => a > b ? b : a;
    /// <summary>av_clipf</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float Clip(float a, float lo, float hi) => Min(Max(a, lo), hi);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float PosPow34(float a) => MathF.Sqrt(a * MathF.Sqrt(a));

    private static ulong[] MakeExp2()
    {
        var t = new ulong[32];
        for (int i = 0; i < 32; i++) t[i] = BitConverter.DoubleToUInt64Bits(Math.Pow(2, i / 32.0)) - ((ulong)i << 52) / 32;
        return t;
    }

    /// <summary>exp2f as in the C library: table of 2^(i/32) and a cubic.</summary>
    public static float Exp2(float x)
    {
        if (!(MathF.Abs(x) < 125)) return (float)Math.Pow(2, x);
        const double shift = 6755399441055744.0 / 32;
        double kd = x + shift;
        ulong ki = BitConverter.DoubleToUInt64Bits(kd);
        kd -= shift;
        double r = x - kd, s = BitConverter.UInt64BitsToDouble(s_exp2[(int)(ki & 31)] + (ki << 47));
        // 0x1.c6af84b912394p-5, 0x1.ebfce50fac4f3p-3, 0x1.62e42ff0c52d6p-1
        double z = 0.05550361559341535 * r + 0.2402284522445722;
        return (float)((z * (r * r) + (0.6931471806916203 * r + 1)) * s);
    }

    public const double Log2Of10 = 3.32192809488736234787;
    /// <summary>ff_exp10</summary>
    public static double Exp10(double x) => Math.Pow(2, Log2Of10 * x);
    /// <summary>ff_exp10f</summary>
    public static float Exp10f(float x) => Exp2((float)(Log2Of10 * x));
    /// <summary>ff_fast_powf</summary>
    public static float FastPow(float x, float y) => MathF.Exp(MathF.Log(x) * y);

    /// <summary>coef2minsf / coef2maxsf: av_clip_uint8 of the truncated float.</summary>
    public static int CoefToMinSf(float coef) => ClipByte(MathF.Log2(coef) * 4 - 69 + ScaleOnePos - ScaleDiv512);
    public static int CoefToMaxSf(float coef) => ClipByte(MathF.Log2(coef) * 4 + 6 + ScaleOnePos - ScaleDiv512);
    private static int ClipByte(float v) => v >= 255 ? 255 : v > 0 ? (int)v : 0;

    /// <summary>find_min_book</summary>
    public static int FindMinBook(float maxval, int sf)
    {
        float q34 = Pow34Sf[PowSf2Zero - sf + ScaleOnePos - ScaleDiv512];
        float q = maxval * q34 + CQuant;
        ReadOnlySpan<byte> t = AacEncTables.MaxvalCb;
        return q < t.Length ? t[(int)q] : 11;
    }

    /// <summary>quant_array_idx</summary>
    public static int NearestIndex(float val, ReadOnlySpan<float> arr)
    {
        int index = 0;
        float best = float.PositiveInfinity;
        for (int i = 0; i < arr.Length; i++)
        {
            float error = (val - arr[i]) * (val - arr[i]);
            if (error < best) (best, index) = (error, i);
        }
        return index;
    }

    /// <summary>bval2bmax</summary>
    public static float BvalToBmax(float b) => 0.001f + 0.0035f * (b * b * b) / (15.5f * 15.5f * 15.5f);
    public static int LcgRandom(int previous) => (int)((uint)previous * 1664525u + 1013904223);
}
