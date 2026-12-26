// Colour matrices: fill_rgb2yuv_table (utils.c) and ff_yuv2rgb_c_init_tables (yuv2rgb.c).
using SharpFF.Util;
using static SharpFF.Util.PixelFormat;

namespace SharpFF.SwScale;

/// <summary>input_rgb2yuv_table.</summary>
internal sealed class Rgb2Yuv
{
    public readonly int RY, GY, BY, RU, GU, BU, RV, GV, BV;

    public Rgb2Yuv(int[] table)
    {
        const long S15 = 1 << 15, One = 65536;
        if (table.AsSpan().SequenceEqual(Tables.Yuv2RgbCoeffs[5]))
        {
            BY = (int)(0.114 * 219 / 255 * S15 + 0.5);
            BV = -(int)(0.081 * 224 / 255 * S15 + 0.5);
            BU = (int)(0.500 * 224 / 255 * S15 + 0.5);
            GY = (int)(0.587 * 219 / 255 * S15 + 0.5);
            GV = -(int)(0.419 * 224 / 255 * S15 + 0.5);
            GU = -(int)(0.331 * 224 / 255 * S15 + 0.5);
            RY = (int)(0.299 * 219 / 255 * S15 + 0.5);
            RV = (int)(0.500 * 224 / 255 * S15 + 0.5);
            RU = -(int)(0.169 * 224 / 255 * S15 + 0.5);
            return;
        }
        static long D(long a, long b) => CMath.RoundedDiv(a, b);
        long vr = table[0], ub = table[1], ug = -table[2], vg = -table[3], cy = One * 255 / 219;
        long W = D(One * One * ug, ub), V = D(One * One * vg, vr), Z = One * One - W - V;
        long Cy = D(cy * Z, One), Cu = D(ub * Z, One), Cv = D(vr * Z, One);
        RY = (int)-D(S15 * V, Cy);
        GY = (int)D(S15 * One * One, Cy);
        BY = (int)-D(S15 * W, Cy);
        RU = (int)D(S15 * V, Cu);
        GU = (int)-D(S15 * One * One, Cu);
        BU = (int)D(S15 * (Z + W), Cu);
        RV = (int)D(S15 * (V + Z), Cv);
        GV = (int)-D(S15 * One * One, Cv);
        BV = (int)D(S15 * W, Cv);
    }
}

/// <summary>
/// YUV to RGB conversion constants. The per-chroma pointer tables of the C code are kept as index offsets:
/// <c>component = Plane[clamp(Y + dither + offset(chroma))]</c>.
/// </summary>
internal sealed class Yuv2Rgb
{
    public const int Headroom = 512, LumaHeadroom = 512, PlaneSize = 1024 + 2 * LumaHeadroom;

    // coefficients of the full-chroma / 16-bit writers
    public readonly int YOffset, YCoeff, V2R, V2G, U2G, U2B;
    // LUT path
    public readonly int[] OffR = new int[256 + 2 * Headroom], OffGU = new int[256 + 2 * Headroom], OffGV = new int[256 + 2 * Headroom], OffB = new int[256 + 2 * Headroom];
    /// <summary>Component planes with the target shifts already applied (native byte order).</summary>
    public readonly uint[] R, G, B;
    /// <summary>Slope and intercept of the 8-bit planes: value(i) = clip8((i * Cy + Yb + 0x8000) >> 16).</summary>
    public readonly long Cy, Yb;
    public readonly long IncR, IncGU, IncGV, IncB;
    public readonly int YOffs;

    private static int RoundToInt16(long f)
    {
        int r = (int)((f + (1 << 15)) >> 16);
        return r < -0x7FFF ? -0x8000 : r > 0x7FFF ? 0x7FFF : r;
    }

    public Yuv2Rgb(int[] inv, bool fullRange, FmtInfo dst, bool srcAlpha)
    {
        var f = dst.Fmt;
        bool isRgb = f is Bgra or Abgr or Bgr24 or Rgb565be or Rgb565le or Rgb555be or Rgb555le or Rgb444be or Rgb444le or X2rgb10be or X2rgb10le
            or Rgb8 or Rgb4 or Rgb4_byte or Monob;
        YOffs = (fullRange ? 384 : 326) + LumaHeadroom;
        long crv = inv[0], cbu = inv[1], cgu = -inv[2], cgv = -inv[3], cy = 1 << 16, oy = 0;
        if (!fullRange)
        {
            cy = cy * 255 / 219;
            oy = 16 << 16;
        }
        else
        {
            crv = crv * 224 / 255;
            cbu = cbu * 224 / 255;
            cgu = cgu * 224 / 255;
            cgv = cgv * 224 / 255;
        }
        YCoeff = RoundToInt16(cy * (1 << 13));
        YOffset = RoundToInt16(oy * (1 << 9));
        V2R = RoundToInt16(crv * (1 << 13));
        V2G = RoundToInt16(cgv * (1 << 13));
        U2G = RoundToInt16(cgu * (1 << 13));
        U2B = RoundToInt16(cbu * (1 << 13));

        crv = (crv * (1 << 16) + 0x8000) / Math.Max(cy, 1);
        cbu = (cbu * (1 << 16) + 0x8000) / Math.Max(cy, 1);
        cgu = (cgu * (1 << 16) + 0x8000) / Math.Max(cy, 1);
        cgv = (cgv * (1 << 16) + 0x8000) / Math.Max(cy, 1);
        (IncR, IncB, IncGU, IncGV) = (crv, cbu, cgu, cgv);
        for (int i = 0; i < OffR.Length; i++)
        {
            long cl = MathUtil.ClipUInt8(i - Headroom);
            OffR[i] = (int)(YOffs - (crv >> 9) + ((cl * crv) >> 16));
            OffGU[i] = (int)(YOffs - (cgu >> 9) + ((cl * cgu) >> 16));
            OffB[i] = (int)(YOffs - (cbu >> 9) + ((cl * cbu) >> 16));
            OffGV[i] = (int)(-(cgv >> 9) + ((cl * cgv) >> 16));
        }

        Cy = cy;
        Yb = -(384L << 16) - LumaHeadroom * cy - oy;
        R = new uint[PlaneSize];
        G = new uint[PlaneSize];
        B = new uint[PlaneSize];
        int bpp = dst.Bpp;
        int V8(int i) => MathUtil.ClipUInt8((int)((Yb + Math.Clamp(i, 0, PlaneSize - 1) * cy + 0x8000) >> 16));
        for (int i = 0; i < PlaneSize; i++)
        {
            switch (bpp)
            {
                case 1:
                    G[i] = (uint)(V8(Math.Max(i - 110, 0)) >> 7);
                    break;
                case 4 or 8 when f is Bgr4 or Rgb4 or Bgr4_byte or Rgb4_byte:
                    R[i] = (uint)(V8(Math.Max(i - 110, 0)) >> 7 << (isRgb ? 3 : 0));
                    G[i] = (uint)((V8(Math.Clamp(i - 37, 0, PlaneSize - 111)) + 43) / 85 << 1);
                    B[i] = (uint)(V8(Math.Max(i - 110, 0)) >> 7 << (isRgb ? 0 : 3));
                    break;
                case 8:
                    R[i] = (uint)((V8(Math.Clamp(i - 16, 0, PlaneSize - 39)) + 18) / 36 << (isRgb ? 5 : 0));
                    G[i] = (uint)((V8(Math.Clamp(i - 16, 0, PlaneSize - 39)) + 18) / 36 << (isRgb ? 2 : 3));
                    B[i] = (uint)((V8(Math.Clamp(i - 37, 0, PlaneSize - 39)) + 43) / 85 << (isRgb ? 0 : 6));
                    break;
                case 12:
                    R[i] = (uint)(V8(i) >> 4 << (isRgb ? 8 : 0));
                    G[i] = (uint)(V8(i) >> 4 << 4);
                    B[i] = (uint)(V8(i) >> 4 << (isRgb ? 0 : 8));
                    break;
                case 15 or 16:
                    R[i] = (uint)(V8(i) >> 3 << (isRgb ? bpp - 5 : 0));
                    G[i] = (uint)(V8(i) >> (18 - bpp) << 5);
                    B[i] = (uint)(V8(i) >> 3 << (isRgb ? 0 : bpp - 5));
                    break;
                case 30:
                    uint y10 = (uint)Math.Clamp((int)((Yb + i * cy + 0x8000) >> 14), 0, 1023);
                    R[i] = (y10 << (isRgb ? 20 : 0)) + (srcAlpha ? 0 : 255u << 30);
                    G[i] = y10 << 10;
                    B[i] = y10 << (isRgb ? 0 : 20);
                    break;
                case 32 or 64:
                    int bs = f is Abgr or Argb ? 8 : 0;
                    R[i] = ((uint)V8(i) << (bs + (isRgb ? 16 : 0))) + (srcAlpha ? 0 : 255u << ((bs + 24) & 31));
                    G[i] = (uint)V8(i) << (bs + 8);
                    B[i] = (uint)V8(i) << (bs + (isRgb ? 0 : 16));
                    break;
                default:
                    R[i] = G[i] = B[i] = (uint)V8(i);
                    break;
            }
        }
    }
}
