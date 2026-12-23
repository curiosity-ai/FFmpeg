// Parts of libavcodec/xpmdec.c and qpeldsp.c (DIRAC_MC) with the C# library or vectors (LGPL-2.1-or-later).
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace FFmpeg.Codec.CPort;

public partial class Xpm
{
    public static ColorEntry find_color(PS8 name, SPtr<ColorEntry> table, int n)
    {
        string s = Str(name);
        for (int lo = 0, hi = n; lo < hi;)
        {
            int m = (lo + hi) / 2, c = string.Compare(s, Str(table[m].name), StringComparison.OrdinalIgnoreCase);
            if (c == 0) return table[m];
            if (c < 0) hi = m; else lo = m + 1;
        }
        return null!;
    }
}

public partial class MagicYuvEnc { public static void sort_probs(SPtr<PTable> p, int n) => AvQsort(p, n, static (a, b) => (int)(((PTable)a).prob - ((PTable)b).prob)); }

public partial class AsvEnc
{
    /// <summary>The FDCT that C uses on x86; its results differ from the C versions.</summary>
    public static void fdct_sse2(PS16 block)
    {
        Span<short> b = stackalloc short[64];
        for (int i = 0; i < 64; i++) b[i] = block[i];
        FFmpeg.Codec.Dsp.FdctSse2.Transform(b);
        for (int i = 0; i < 64; i++) block[i] = b[i];
    }
}

public partial class Dirac
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Load8(ReadOnlySpan<byte> s) => System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(s);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Bytes8(Span<byte> d, ulong v) => System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(d, v);
    /// <summary>rnd_avg64</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Average(ulong a, ulong b) => (a | b) - (((a ^ b) & 0xFEFEFEFEFEFEFEFE) >> 1);

    private static Planes One(SPtr<PU8> s, int n) => new() { A = s[0], B = n > 1 ? s[1] : default, C = n > 2 ? s[2] : default, D = n > 2 ? s[3] : default };

    public void ff_put_dirac_pixels8_c(PU8 d, SPtr<PU8> s, long st, int h) => Pixels(0, 8, d, One(s, 1), (int)st, h, false);
    public void ff_put_dirac_pixels16_c(PU8 d, SPtr<PU8> s, long st, int h) => Pixels(0, 16, d, One(s, 1), (int)st, h, false);
    public void ff_put_dirac_pixels32_c(PU8 d, SPtr<PU8> s, long st, int h) => Pixels(0, 32, d, One(s, 1), (int)st, h, false);
    public void ff_avg_dirac_pixels8_c(PU8 d, SPtr<PU8> s, long st, int h) => Pixels(0, 8, d, One(s, 1), (int)st, h, true);
    public void ff_avg_dirac_pixels16_c(PU8 d, SPtr<PU8> s, long st, int h) => Pixels(0, 16, d, One(s, 1), (int)st, h, true);
    public void ff_avg_dirac_pixels32_c(PU8 d, SPtr<PU8> s, long st, int h) => Pixels(0, 32, d, One(s, 1), (int)st, h, true);
    public void ff_put_dirac_pixels8_l2_c(PU8 d, SPtr<PU8> s, long st, int h) => Pixels(1, 8, d, One(s, 2), (int)st, h, false);
    public void ff_put_dirac_pixels16_l2_c(PU8 d, SPtr<PU8> s, long st, int h) => Pixels(1, 16, d, One(s, 2), (int)st, h, false);
    public void ff_put_dirac_pixels32_l2_c(PU8 d, SPtr<PU8> s, long st, int h) => Pixels(1, 32, d, One(s, 2), (int)st, h, false);
    public void ff_avg_dirac_pixels8_l2_c(PU8 d, SPtr<PU8> s, long st, int h) => Pixels(1, 8, d, One(s, 2), (int)st, h, true);
    public void ff_avg_dirac_pixels16_l2_c(PU8 d, SPtr<PU8> s, long st, int h) => Pixels(1, 16, d, One(s, 2), (int)st, h, true);
    public void ff_avg_dirac_pixels32_l2_c(PU8 d, SPtr<PU8> s, long st, int h) => Pixels(1, 32, d, One(s, 2), (int)st, h, true);
    public void ff_put_dirac_pixels8_l4_c(PU8 d, SPtr<PU8> s, long st, int h) => Pixels(2, 8, d, One(s, 4), (int)st, h, false);
    public void ff_put_dirac_pixels16_l4_c(PU8 d, SPtr<PU8> s, long st, int h) => Pixels(2, 16, d, One(s, 4), (int)st, h, false);
    public void ff_put_dirac_pixels32_l4_c(PU8 d, SPtr<PU8> s, long st, int h) => Pixels(2, 32, d, One(s, 4), (int)st, h, false);
    public void ff_avg_dirac_pixels8_l4_c(PU8 d, SPtr<PU8> s, long st, int h) => Pixels(2, 8, d, One(s, 4), (int)st, h, true);
    public void ff_avg_dirac_pixels16_l4_c(PU8 d, SPtr<PU8> s, long st, int h) => Pixels(2, 16, d, One(s, 4), (int)st, h, true);
    public void ff_avg_dirac_pixels32_l4_c(PU8 d, SPtr<PU8> s, long st, int h) => Pixels(2, 32, d, One(s, 4), (int)st, h, true);
}
