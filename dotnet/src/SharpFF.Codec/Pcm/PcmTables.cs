// Port of libavcodec/pcm_tablegen.h (LGPL-2.1-or-later; from g711.c by SUN microsystems, unrestricted use).
namespace SharpFF.Codec.Pcm;

/// <summary>G.711 A-law / mu-law and Archimedes VIDC companding tables.</summary>
public static class PcmTables
{
    private const int Bias = 0x84;

    public static readonly short[] ALawToLinear = Decode(ALaw), MuLawToLinear = Decode(MuLaw), VidcToLinear = Decode(Vidc);
    private static byte[]? s_alaw, s_mulaw, s_vidc;
    /// <summary>Indexed by (sample + 32768) &gt;&gt; 2.</summary>
    public static byte[] LinearToALaw => s_alaw ??= Encode(ALaw, 0xd5);
    public static byte[] LinearToMuLaw => s_mulaw ??= Encode(MuLaw, 0xff);
    public static byte[] LinearToVidc => s_vidc ??= Encode(Vidc, 0xff);

    private static short[] Decode(Func<int, int> f)
    {
        var t = new short[256];
        for (int i = 0; i < 256; i++) t[i] = (short)f(i);
        return t;
    }

    private static int ALaw(int a)
    {
        a ^= 0x55;
        int t = a & 15, seg = (a & 0x70) >> 4;
        t = seg != 0 ? (t + t + 1 + 32) << (seg + 2) : (t + t + 1) << 3;
        return (a & 0x80) != 0 ? t : -t;
    }

    private static int MuLaw(int u)
    {
        u = ~u & 255;
        int t = (((u & 15) << 3) + Bias) << ((u & 0x70) >> 4);
        return (u & 0x80) != 0 ? Bias - t : t - Bias;
    }

    private static int Vidc(int u)
    {
        int t = ((((u & 0x1E) >> 1) << 3) + Bias) << ((u & 0xE0) >> 5);
        return (u & 1) != 0 ? Bias - t : t - Bias;
    }

    private static byte[] Encode(Func<int, int> f, int mask)
    {
        var d = new byte[16384];
        int j = 1;
        d[8192] = (byte)mask;
        for (int i = 0; i < 127; i++)
        {
            int v = (f(i ^ mask) + f((i + 1) ^ mask) + 4) >> 3;
            for (; j < v; j++)
            {
                d[8192 - j] = (byte)(i ^ mask ^ 0x80);
                d[8192 + j] = (byte)(i ^ mask);
            }
        }
        for (; j < 8192; j++)
        {
            d[8192 - j] = (byte)(127 ^ mask ^ 0x80);
            d[8192 + j] = (byte)(127 ^ mask);
        }
        d[0] = d[1];
        return d;
    }
}
