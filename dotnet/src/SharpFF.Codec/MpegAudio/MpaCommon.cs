// Port of the static table initialisation of libavcodec/mpegaudiodec_common.c, mpegaudiodec_common_tablegen.h,
// mpegaudio_tablegen.h and mpegaudiodec_template.c (float) (LGPL-2.1-or-later).
namespace SharpFF.Codec.MpegAudio;

internal static class MpaCommon
{
    private const int FracBits = 23, FracOne = 1 << FracBits;
    private const double ImdctScalar = 1.759;

    /// <summary>[table index 1..15]; symbols are (x &lt;&lt; 5) | (both &lt;&lt; 4) | y.</summary>
    public static readonly Vlc[] Huff = new Vlc[16];
    public static readonly Vlc[] Quad = new Vlc[2];
    /// <summary>ff_band_index_long[9][23].</summary>
    public static readonly ushort[] BandIndexLong = new ushort[9 * 23];
    public static readonly float[] ExpVal = new float[512 * 16];
    public static readonly float[] Exp = new float[512];
    public static readonly uint[] Pow43 = new uint[(8191 + 16) * 4];
    public static readonly sbyte[] Pow43Exp = new sbyte[(8191 + 16) * 4];
    /// <summary>[15][3] and [3][3].</summary>
    public static readonly int[] ScaleFactorMult = new int[45], ScaleFactorMultFixed = new int[45], ScaleFactorMult2 = new int[9];
    /// <summary>[2][2][32].</summary>
    public static readonly float[] IsTableLsf = new float[128];
    /// <summary>is_table[2][16]; entries above 6 are never used.</summary>
    public static ReadOnlySpan<float> IsTable =>
    [
        0f, 2.113248705863952637e-01f, 3.660253882408142090e-01f, 5.000000000000000000e-01f, 6.339746117591857910e-01f, 7.886751294136047363e-01f, 1f, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        1f, 7.886751294136047363e-01f, 6.339746117591857910e-01f, 5.000000000000000000e-01f, 3.660253882408142090e-01f, 2.113248705863952637e-01f, 0f, 0, 0, 0, 0, 0, 0, 0, 0, 0,
    ];

    public static ReadOnlySpan<byte> AllocTable(int table) => table switch { 0 or 1 => MpaTables.AllocTable1, 2 or 3 => MpaTables.AllocTable3, _ => MpaTables.AllocTable4 };

    static MpaCommon()
    {
        int pos = 0;
        for (int i = 0; i < 15; i++)
        {
            int n = MpaTables.HuffSizesMinusOne[i] + 1;
            var sym = new int[n];
            var len = new sbyte[n];
            for (int j = 0; j < n; j++)
            {
                int s = MpaTables.HuffSymbols[pos + j], high = s & 0xF0, low = s & 0xF;
                sym[j] = high << 1 | (high != 0 && low != 0 ? 16 : 0) | low;
                len[j] = (sbyte)MpaTables.HuffLens[pos + j];
            }
            Huff[i + 1] = Vlc.FromLengths(9, len, sym);
            pos += n;
        }
        for (int i = 0; i < 2; i++)
        {
            var codes = new uint[16];
            for (int j = 0; j < 16; j++) codes[j] = MpaTables.QuadCodes[i * 16 + j];
            Quad[i] = Vlc.Create(i == 0 ? 6 : 4, MpaTables.QuadBits.Slice(i * 16, 16), codes);
        }
        for (int i = 0; i < 9; i++)
        {
            int k = 0;
            for (int j = 0; j < 22; j++)
            {
                BandIndexLong[i * 23 + j] = (ushort)k;
                k += MpaTables.BandSizeLong[i * 22 + j] >> 1;
            }
            BandIndexLong[i * 23 + 22] = (ushort)k;
        }

        ReadOnlySpan<double> exp2 = [1.0, 1.18920711500272106672, 1.41421356237309504880, 1.68179283050742908606];
        double pow43 = 0;
        for (int i = 1; i < Pow43.Length; i++)
        {
            double value = i / 4;
            if ((i & 3) == 0) pow43 = value / ImdctScalar * Math.Cbrt(value);
            double f = pow43 * exp2[i & 3], fm = 0;
            int e = 0;
            if (f != 0)
            {   // frexp
                e = Math.ILogB(f) + 1;
                fm = Math.ScaleB(f, -e);
            }
            Pow43[i] = (uint)(int)(long)Math.Round(fm * (1L << 31), MidpointRounding.ToEven);
            Pow43Exp[i] = (sbyte)-(e + FracBits - 31 + 5 - 100);
        }

        double exp2Base = 2.11758236813575084767080625169910490512847900390625e-22; // 2^(-72)
        for (int exponent = 0; exponent < 512; exponent++)
        {
            if (exponent != 0 && (exponent & 3) == 0) exp2Base *= 2;
            double exp2Val = exp2Base * exp2[exponent & 3] / ImdctScalar;
            for (int value = 0; value < 16; value++) ExpVal[exponent * 16 + value] = (float)(value * Math.Cbrt(value) * exp2Val);
            Exp[exponent] = ExpVal[exponent * 16 + 1];
        }

        ReadOnlySpan<double> third = [1.0, 0.7937005259, 0.6299605249];
        ReadOnlySpan<double> group = [4.0 / 3.0, 4.0 / 5.0, 4.0 / 9.0];
        for (int i = 0; i < 15; i++)
        {
            int n = i + 2, norm = (int)(((1L << n) * FracOne) / ((1 << n) - 1));
            for (int j = 0; j < 3; j++)
            {
                ScaleFactorMult[i * 3 + j] = (int)((float)(third[j] * 2.0) * (float)norm);
                ScaleFactorMultFixed[i * 3 + j] = (int)((long)norm * (int)(third[j] * 2.0 * FracOne + 0.5) >> FracBits);
            }
        }
        for (int i = 0; i < 3; i++)
            for (int j = 0; j < 3; j++) ScaleFactorMult2[i * 3 + j] = (int)(third[j] * group[i] * FracOne + 0.5);

        for (int i = 0; i < 32; i++)
            for (int j = 0; j < 2; j++)
            {
                int k = i & 1;
                IsTableLsf[j * 64 + (k ^ 1) * 32 + i] = (float)Math.Pow(2, -(j + 1) * ((i + 1) >> 1) / 4.0);
                IsTableLsf[j * 64 + k * 32 + i] = 1;
            }
    }
}
