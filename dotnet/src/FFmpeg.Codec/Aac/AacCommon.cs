// Port of the table initialisation of libavcodec/aactab.c, aac/aacdec_tab.c, aac/aacdec_float.c, kbdwin.c and cbrt_tablegen.h (LGPL-2.1-or-later).
using System.Runtime.Intrinsics;

namespace FFmpeg.Codec.Aac;

internal enum ElementType { Sce, Cpe, Cce, Lfe, Dse, Pce, Fil, End }
internal enum WindowSequence : byte { OnlyLong, LongStart, EightShort, LongStop }

internal static class BandType
{
    public const int Zero = 0, Esc = 11, Reserved = 12, Noise = 13, Intensity2 = 14, Intensity = 15;
}

internal static class AacCommon
{
    public const int MaxChannels = 64, MaxElementId = 64, TnsMaxOrder = 20, MaxLtpLongSfb = 40, MaxPredictors = 672;
    /// <summary>Index of 2^0 in <see cref="Pow2Sf"/>.</summary>
    public const int Pow2SfZero = 200;

    /// <summary>pow(2, (i - 200) / 4).</summary>
    public static readonly float[] Pow2Sf = new float[428];
    /// <summary>i^(4/3).</summary>
    public static readonly float[] Cbrt43 = new float[8192];

    public static readonly float[] Sine1024 = Sine(1024), Sine128 = Sine(128), Sine960 = Sine(960), Sine120 = Sine(120), Sine512 = Sine(512);
    public static readonly float[] Kbd1024 = Kbd(4, 1024), Kbd128 = Kbd(6, 128), Kbd960 = Kbd(4, 960), Kbd120 = Kbd(6, 120);
    // The reference declares the windows of 768 sample USAC frames but never fills them, so that these frames are nearly silent there.
    public static readonly float[] Sine768 = Sine(768), Sine96 = Sine(96), Kbd768 = Kbd(4, 768), Kbd96 = Kbd(6, 96);

    public static readonly Vlc ScalefactorVlc = Vlc.Create(7, AacTables.ScalefactorBits, AacTables.ScalefactorCode);
    /// <summary>One table per codebook; the symbols are the packed indices of <see cref="AacTables.CodebookIdx"/>.</summary>
    public static readonly Vlc[] Spectral = new Vlc[11];

    /// <summary>Four values selected by 2 bits each: signed (codebooks 1, 2) and unsigned (3, 4).</summary>
    public static readonly Vector128<float>[] QuadSigned = new Vector128<float>[256], QuadUnsigned = new Vector128<float>[256];
    /// <summary>Sign masks, indexed by non-zero mask &lt;&lt; 4 | next four bits.</summary>
    public static readonly Vector128<float>[] QuadSigns = new Vector128<float>[256];
    /// <summary>Two packed floats selected by 4 bits each: signed (codebooks 5, 6) and unsigned (7..11, entry 0 for escapes).</summary>
    public static readonly ulong[] PairSigned = new ulong[256], PairUnsigned = new ulong[256];
    /// <summary>Two packed sign masks, indexed by (second value non-zero &lt;&lt; 1 | first value non-zero) &lt;&lt; 2 | next two bits.</summary>
    public static readonly ulong[] PairSigns = new ulong[16];
    /// <summary>The index into <see cref="PairSigns"/> (non-zero mask) for a packed pair of 4-bit magnitudes.</summary>
    public static readonly byte[] PairNonZero = new byte[256];

    static AacCommon()
    {
        for (int i = 0; i < Pow2Sf.Length; i++) Pow2Sf[i] = (float)Math.Pow(2, (i - Pow2SfZero) / 4.0);
        for (int i = 0; i < Cbrt43.Length; i++) Cbrt43[i] = (float)(i * Math.Cbrt(i));
        for (int i = 0; i < 11; i++)
        {
            var codes = Array.ConvertAll(AacTables.SpectralCodes[i], static c => (uint)c);
            var symbols = Array.ConvertAll(AacTables.CodebookIdx[i], static c => (int)c);
            Spectral[i] = Vlc.Create(8, AacTables.SpectralBits[i], codes, symbols);
        }
        float[] signed = AacTables.CodebookVals[0], pow = AacTables.CodebookVals[10], pairs = AacTables.CodebookVals[4];
        for (int i = 0; i < 256; i++)
        {
            QuadSigned[i] = Vector128.Create(At(signed, i & 3), At(signed, i >> 2 & 3), At(signed, i >> 4 & 3), At(signed, i >> 6));
            QuadUnsigned[i] = Vector128.Create(pow[i & 3], pow[i >> 2 & 3], pow[i >> 4 & 3], pow[i >> 6]);
            PairSigned[i] = Pack(At(pairs, i & 15), At(pairs, i >> 4));
            PairUnsigned[i] = Pack(pow[i & 15], pow[i >> 4]);
            PairNonZero[i] = (byte)(((i & 15) != 0 ? 1 : 0) | (i >> 4 != 0 ? 2 : 0));
            var s = new uint[4];
            for (int j = 0, bit = 3; j < 4; j++)
                if ((i >> 4 >> j & 1) != 0) s[j] = (uint)(i >> bit--) << 31;
            QuadSigns[i] = Vector128.Create(s).AsSingle();
        }
        for (int i = 0; i < 16; i++)
        {
            int bit = 1;
            ulong lo = (i >> 2 & 1) != 0 ? (ulong)((uint)(i >> bit--) << 31) : 0;
            ulong hi = (i >> 3 & 1) != 0 ? (ulong)((uint)(i >> bit) << 31) : 0;
            PairSigns[i] = hi << 32 | lo;
        }
    }

    private static float At(float[] t, int i) => i < t.Length ? t[i] : 0;
    private static ulong Pack(float a, float b) => (ulong)BitConverter.SingleToUInt32Bits(b) << 32 | BitConverter.SingleToUInt32Bits(a);

    /// <summary>ff_sine_window_init.</summary>
    private static float[] Sine(int n)
    {
        var w = new float[n];
        for (int i = 0; i < n; i++) w[i] = MathF.Sin((float)((i + 0.5) * (Math.PI / (2.0 * n))));
        return w;
    }

    /// <summary>ff_kbd_window_init.</summary>
    private static float[] Kbd(double alpha, int n)
    {
        var temp = new double[n / 2 + 1];
        double alpha2 = 4 * (alpha * Math.PI / n) * (alpha * Math.PI / n), scale = 0, sum = 0;
        for (int i = 0; i <= n / 2; i++)
        {
            temp[i] = BesselI0(Math.Sqrt(i * (double)(n - i) * alpha2));
            scale += temp[i] * (i != 0 && i < n / 2 ? 2 : 1);
        }
        scale = 1 / (scale + 1);
        var w = new float[n];
        for (int i = 0; i < n; i++)
        {
            sum += temp[i <= n / 2 ? i : n - i];
            w[i] = (float)Math.Sqrt(sum * scale);
        }
        return w;
    }

    private static double BesselI0(double x)
    {
        double sum = 1, term = 1, q = x * x / 4;
        for (int k = 1; term > sum * 1e-18; k++)
        {
            term *= q / ((double)k * k);
            sum += term;
        }
        return sum;
    }

    /// <summary>ff_aac_sample_rate_idx.</summary>
    public static int SampleRateIndex(int rate)
    {
        ReadOnlySpan<int> limits = [92017, 75132, 55426, 46009, 37566, 27713, 23004, 18783, 13856, 11502, 9391];
        int i = 0;
        while (i < limits.Length && rate < limits[i]) i++;
        return i;
    }
}
