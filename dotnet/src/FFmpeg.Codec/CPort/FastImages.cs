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
    private static void Copy(int w, PU8 dst, PU8 src, int stride, int h, bool avg)
    {
        for (int y = 0; y < h; y++, dst += stride, src += stride)
        {
            var d = dst.A.AsSpan(dst.O, w); ReadOnlySpan<byte> s = src.A.AsSpan(src.O, w);
            if (!avg) { s.CopyTo(d); continue; }
            for (int i = 0; i < w; i += 8) Bytes8(d[i..], Average(Load8(d[i..]), Load8(s[i..])));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Load8(ReadOnlySpan<byte> s) => System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(s);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Bytes8(Span<byte> d, ulong v) => System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(d, v);
    /// <summary>rnd_avg64</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Average(ulong a, ulong b) => (a | b) - (((a ^ b) & 0xFEFEFEFEFEFEFEFE) >> 1);

    private static void Two(int w, PU8 dst, SPtr<PU8> src, int stride, int h, bool avg)
    {
        PU8 a = src[0], b = src[1];
        for (int y = 0; y < h; y++, dst += stride, a += stride, b += stride)
        {
            var d = dst.A.AsSpan(dst.O, w); ReadOnlySpan<byte> p = a.A.AsSpan(a.O, w), q = b.A.AsSpan(b.O, w);
            for (int i = 0; i < w; i += 8)
            {
                ulong v = Average(Load8(p[i..]), Load8(q[i..]));
                Bytes8(d[i..], avg ? Average(Load8(d[i..]), v) : v);
            }
        }
    }

    private static void Four(int w, PU8 dst, SPtr<PU8> src, int stride, int h, bool avg)
    {
        PU8 a = src[0], b = src[1], c = src[2], e = src[3];
        for (int y = 0; y < h; y++, dst += stride, a += stride, b += stride, c += stride, e += stride)
        {
            var d = dst.A.AsSpan(dst.O, w);
            ReadOnlySpan<byte> p = a.A.AsSpan(a.O, w), q = b.A.AsSpan(b.O, w), r = c.A.AsSpan(c.O, w), s = e.A.AsSpan(e.O, w);
            for (int i = 0; i < w; i += 8)
            {
                var v = Wide(p[i..]) + Wide(q[i..]) + Wide(r[i..]) + Wide(s[i..]) + Vector128.Create((ushort)2) >>> 2;
                ulong o = Vector128.Narrow(v, v).AsUInt64().ToScalar();
                Bytes8(d[i..], avg ? Average(Load8(d[i..]), o) : o);
            }
        }
        static Vector128<ushort> Wide(ReadOnlySpan<byte> s) => Vector128.WidenLower(Vector128.CreateScalar(Load8(s)).AsByte());
    }

    public void ff_put_dirac_pixels8_c(PU8 d, SPtr<PU8> s, long st, int h) => Copy(8, d, s[0], (int)st, h, false);
    public void ff_put_dirac_pixels16_c(PU8 d, SPtr<PU8> s, long st, int h) => Copy(16, d, s[0], (int)st, h, false);
    public void ff_put_dirac_pixels32_c(PU8 d, SPtr<PU8> s, long st, int h) => Copy(32, d, s[0], (int)st, h, false);
    public void ff_avg_dirac_pixels8_c(PU8 d, SPtr<PU8> s, long st, int h) => Copy(8, d, s[0], (int)st, h, true);
    public void ff_avg_dirac_pixels16_c(PU8 d, SPtr<PU8> s, long st, int h) => Copy(16, d, s[0], (int)st, h, true);
    public void ff_avg_dirac_pixels32_c(PU8 d, SPtr<PU8> s, long st, int h) => Copy(32, d, s[0], (int)st, h, true);
    public void ff_put_dirac_pixels8_l2_c(PU8 d, SPtr<PU8> s, long st, int h) => Two(8, d, s, (int)st, h, false);
    public void ff_put_dirac_pixels16_l2_c(PU8 d, SPtr<PU8> s, long st, int h) => Two(16, d, s, (int)st, h, false);
    public void ff_put_dirac_pixels32_l2_c(PU8 d, SPtr<PU8> s, long st, int h) => Two(32, d, s, (int)st, h, false);
    public void ff_avg_dirac_pixels8_l2_c(PU8 d, SPtr<PU8> s, long st, int h) => Two(8, d, s, (int)st, h, true);
    public void ff_avg_dirac_pixels16_l2_c(PU8 d, SPtr<PU8> s, long st, int h) => Two(16, d, s, (int)st, h, true);
    public void ff_avg_dirac_pixels32_l2_c(PU8 d, SPtr<PU8> s, long st, int h) => Two(32, d, s, (int)st, h, true);
    public void ff_put_dirac_pixels8_l4_c(PU8 d, SPtr<PU8> s, long st, int h) => Four(8, d, s, (int)st, h, false);
    public void ff_put_dirac_pixels16_l4_c(PU8 d, SPtr<PU8> s, long st, int h) => Four(16, d, s, (int)st, h, false);
    public void ff_put_dirac_pixels32_l4_c(PU8 d, SPtr<PU8> s, long st, int h) => Four(32, d, s, (int)st, h, false);
    public void ff_avg_dirac_pixels8_l4_c(PU8 d, SPtr<PU8> s, long st, int h) => Four(8, d, s, (int)st, h, true);
    public void ff_avg_dirac_pixels16_l4_c(PU8 d, SPtr<PU8> s, long st, int h) => Four(16, d, s, (int)st, h, true);
    public void ff_avg_dirac_pixels32_l4_c(PU8 d, SPtr<PU8> s, long st, int h) => Four(32, d, s, (int)st, h, true);
}
