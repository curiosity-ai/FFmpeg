// Port of libavcodec/jrevdct.c, whose text is Copyright (C) 1991, 1992, Thomas G. Lane, part of the Independent JPEG Group's software (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using SharpFF.Codec.Dsp;

namespace SharpFF.Codec.MpegEncode;

/// <summary>The integer IDCT of <c>-idct int</c>; coefficients are in FF_IDCT_PERM_LIBMPEG2 order.</summary>
internal static class JRevDct
{
    public static void Put(Span<short> block, Span<byte> dst, int stride)
    {
        Transform(block);
        IdctDsp.PutPixelsClamped(block, dst, stride);
    }

    public static void Add(Span<short> block, Span<byte> dst, int stride)
    {
        Transform(block);
        IdctDsp.AddPixelsClamped(block, dst, stride);
    }

    public static void Transform(Span<short> block)
    {
        block = block[..64];
        Span<int> o = stackalloc int[8];
        for (int i = 0; i < 64; i += 8)
        {
            var d = block.Slice(i, 8);
            if (!d[1..].ContainsAnyExcept((short)0))
            {
                d.Fill((short)(d[0] * 4));
                continue;
            }
            Pass(d[0], d[4], d[1], d[5], d[2], d[6], d[3], d[7], o);
            for (int k = 0; k < 8; k++) d[k] = (short)((o[k] + (1 << 10)) >> 11);
        }
        for (int i = 0; i < 8; i++)
        {
            Pass(block[i], block[i + 8], block[i + 16], block[i + 24], block[i + 32], block[i + 40], block[i + 48], block[i + 56], o);
            for (int k = 0; k < 8; k++) block[i + 8 * k] = (short)((o[k] + (1 << 17)) >> 18);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Mul(int a, int b) => a * b;

    // The cases of the C code round their constants differently, so they cannot be merged.
    private static void Pass(int d0, int d1, int d2, int d3, int d4, int d5, int d6, int d7, Span<int> o)
    {
        int tmp0, tmp1, tmp2, tmp3, tmp10, tmp11, tmp12, tmp13, z1, z2, z3, z4, z5;
        if (d6 != 0) {
                if (d2 != 0) {
                        z1 = Mul(d2 + d6, 4433);
                        tmp2 = z1 + Mul(-d6, 15137);
                        tmp3 = z1 + Mul(d2, 6270);
                        tmp0 = (d0 + d4) * 8192;
                        tmp1 = (d0 - d4) * 8192;
                        tmp10 = tmp0 + tmp3;
                        tmp13 = tmp0 - tmp3;
                        tmp11 = tmp1 + tmp2;
                        tmp12 = tmp1 - tmp2;
                } else {
                        tmp2 = Mul(-d6, 10703);
                        tmp3 = Mul(d6, 4433);
                        tmp0 = (d0 + d4) * 8192;
                        tmp1 = (d0 - d4) * 8192;
                        tmp10 = tmp0 + tmp3;
                        tmp13 = tmp0 - tmp3;
                        tmp11 = tmp1 + tmp2;
                        tmp12 = tmp1 - tmp2;
                }
        } else {
                if (d2 != 0) {
                        tmp2 = Mul(d2, 4433);
                        tmp3 = Mul(d2, 10703);
                        tmp0 = (d0 + d4) * 8192;
                        tmp1 = (d0 - d4) * 8192;
                        tmp10 = tmp0 + tmp3;
                        tmp13 = tmp0 - tmp3;
                        tmp11 = tmp1 + tmp2;
                        tmp12 = tmp1 - tmp2;
                } else {
                        tmp10 = tmp13 = (d0 + d4) * 8192;
                        tmp11 = tmp12 = (d0 - d4) * 8192;
                }
          }
        if (d7 != 0) {
            if (d5 != 0) {
                if (d3 != 0) {
                    if (d1 != 0) {
                        z1 = d7 + d1;
                        z2 = d5 + d3;
                        z3 = d7 + d3;
                        z4 = d5 + d1;
                        z5 = Mul(z3 + z4, 9633);
                        tmp0 = Mul(d7, 2446);
                        tmp1 = Mul(d5, 16819);
                        tmp2 = Mul(d3, 25172);
                        tmp3 = Mul(d1, 12299);
                        z1 = Mul(-z1, 7373);
                        z2 = Mul(-z2, 20995);
                        z3 = Mul(-z3, 16069);
                        z4 = Mul(-z4, 3196);
                        z3 += z5;
                        z4 += z5;
                        tmp0 += z1 + z3;
                        tmp1 += z2 + z4;
                        tmp2 += z2 + z3;
                        tmp3 += z1 + z4;
                    } else {
                        z2 = d5 + d3;
                        z3 = d7 + d3;
                        z5 = Mul(z3 + d5, 9633);
                        tmp0 = Mul(d7, 2446);
                        tmp1 = Mul(d5, 16819);
                        tmp2 = Mul(d3, 25172);
                        z1 = Mul(-d7, 7373);
                        z2 = Mul(-z2, 20995);
                        z3 = Mul(-z3, 16069);
                        z4 = Mul(-d5, 3196);
                        z3 += z5;
                        z4 += z5;
                        tmp0 += z1 + z3;
                        tmp1 += z2 + z4;
                        tmp2 += z2 + z3;
                        tmp3 = z1 + z4;
                    }
                } else {
                    if (d1 != 0) {
                        z1 = d7 + d1;
                        z4 = d5 + d1;
                        z5 = Mul(d7 + z4, 9633);
                        tmp0 = Mul(d7, 2446);
                        tmp1 = Mul(d5, 16819);
                        tmp3 = Mul(d1, 12299);
                        z1 = Mul(-z1, 7373);
                        z2 = Mul(-d5, 20995);
                        z3 = Mul(-d7, 16069);
                        z4 = Mul(-z4, 3196);
                        z3 += z5;
                        z4 += z5;
                        tmp0 += z1 + z3;
                        tmp1 += z2 + z4;
                        tmp2 = z2 + z3;
                        tmp3 += z1 + z4;
                    } else {
                        tmp0 = Mul(-d7, 4926);
                        z1 = Mul(-d7, 7373);
                        z3 = Mul(-d7, 16069);
                        tmp1 = Mul(-d5, 4176);
                        z2 = Mul(-d5, 20995);
                        z4 = Mul(-d5, 3196);
                        z5 = Mul(d5 + d7, 9633);
                        z3 += z5;
                        z4 += z5;
                        tmp0 += z3;
                        tmp1 += z4;
                        tmp2 = z2 + z3;
                        tmp3 = z1 + z4;
                    }
                }
            } else {
                if (d3 != 0) {
                    if (d1 != 0) {
                        z1 = d7 + d1;
                        z3 = d7 + d3;
                        z5 = Mul(z3 + d1, 9633);
                        tmp0 = Mul(d7, 2446);
                        tmp2 = Mul(d3, 25172);
                        tmp3 = Mul(d1, 12299);
                        z1 = Mul(-z1, 7373);
                        z2 = Mul(-d3, 20995);
                        z3 = Mul(-z3, 16069);
                        z4 = Mul(-d1, 3196);
                        z3 += z5;
                        z4 += z5;
                        tmp0 += z1 + z3;
                        tmp1 = z2 + z4;
                        tmp2 += z2 + z3;
                        tmp3 += z1 + z4;
                    } else {
                        z3 = d7 + d3;
                        tmp0 = Mul(-d7, 4926);
                        z1 = Mul(-d7, 7373);
                        tmp2 = Mul(d3, 4176);
                        z2 = Mul(-d3, 20995);
                        z5 = Mul(z3, 9633);
                        z3 = Mul(-z3, 6436);
                        tmp0 += z3;
                        tmp1 = z2 + z5;
                        tmp2 += z3;
                        tmp3 = z1 + z5;
                    }
                } else {
                    if (d1 != 0) {
                        z1 = d7 + d1;
                        z5 = Mul(z1, 9633);
                        z1 = Mul(z1, 2260);
                        z3 = Mul(-d7, 16069);
                        tmp0 = Mul(-d7, 13623);
                        z4 = Mul(-d1, 3196);
                        tmp3 = Mul(d1, 9102);
                        tmp0 += z1;
                        tmp1 = z4 + z5;
                        tmp2 = z3 + z5;
                        tmp3 += z1;
                    } else {
                        tmp0 = Mul(-d7, 11363);
                        tmp1 = Mul(d7, 9633);
                        tmp2 = Mul(-d7, 6436);
                        tmp3 = Mul(d7, 2260);
                    }
                }
            }
        } else {
            if (d5 != 0) {
                if (d3 != 0) {
                    if (d1 != 0) {
                        z2 = d5 + d3;
                        z4 = d5 + d1;
                        z5 = Mul(d3 + z4, 9633);
                        tmp1 = Mul(d5, 16819);
                        tmp2 = Mul(d3, 25172);
                        tmp3 = Mul(d1, 12299);
                        z1 = Mul(-d1, 7373);
                        z2 = Mul(-z2, 20995);
                        z3 = Mul(-d3, 16069);
                        z4 = Mul(-z4, 3196);
                        z3 += z5;
                        z4 += z5;
                        tmp0 = z1 + z3;
                        tmp1 += z2 + z4;
                        tmp2 += z2 + z3;
                        tmp3 += z1 + z4;
                    } else {
                        z2 = d5 + d3;
                        z5 = Mul(z2, 9633);
                        tmp1 = Mul(d5, 13623);
                        z4 = Mul(-d5, 3196);
                        z2 = Mul(-z2, 11363);
                        tmp2 = Mul(d3, 9102);
                        z3 = Mul(-d3, 16069);
                        tmp0 = z3 + z5;
                        tmp1 += z2;
                        tmp2 += z2;
                        tmp3 = z4 + z5;
                    }
                } else {
                    if (d1 != 0) {
                        z4 = d5 + d1;
                        z5 = Mul(z4, 9633);
                        z1 = Mul(-d1, 7373);
                        tmp3 = Mul(d1, 4926);
                        tmp1 = Mul(-d5, 4176);
                        z2 = Mul(-d5, 20995);
                        z4 = Mul(z4, 6436);
                        tmp0 = z1 + z5;
                        tmp1 += z4;
                        tmp2 = z2 + z5;
                        tmp3 += z4;
                    } else {
                        tmp0 = Mul(d5, 9633);
                        tmp1 = Mul(d5, 2260);
                        tmp2 = Mul(-d5, 11363);
                        tmp3 = Mul(d5, 6436);
                    }
                }
            } else {
                if (d3 != 0) {
                    if (d1 != 0) {
                        z5 = d1 + d3;
                        tmp3 = Mul(d1, 1730);
                        tmp2 = Mul(-d3, 11893);
                        z1 = Mul(d1, 8697);
                        z2 = Mul(-d3, 17799);
                        z4 = Mul(z5, 6436);
                        z5 = Mul(z5, 9633);
                        tmp0 = z1 - z4;
                        tmp1 = z2 + z4;
                        tmp2 += z5;
                        tmp3 += z5;
                    } else {
                        tmp0 = Mul(-d3, 6436);
                        tmp1 = Mul(-d3, 11363);
                        tmp2 = Mul(-d3, 2260);
                        tmp3 = Mul(d3, 9633);
                    }
                } else {
                    if (d1 != 0) {
                        tmp0 = Mul(d1, 2260);
                        tmp1 = Mul(d1, 6436);
                        tmp2 = Mul(d1, 9633);
                        tmp3 = Mul(d1, 11363);
                    } else {
                        tmp0 = tmp1 = tmp2 = tmp3 = 0;
                    }
                }
            }
        }
        o[0] = tmp10 + tmp3;
        o[7] = tmp10 - tmp3;
        o[1] = tmp11 + tmp2;
        o[6] = tmp11 - tmp2;
        o[2] = tmp12 + tmp1;
        o[5] = tmp12 - tmp1;
        o[3] = tmp13 + tmp0;
        o[4] = tmp13 - tmp0;
    }
}
