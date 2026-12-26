// Port of libavfilter/perlin.c and vsrc_perlin.c (LGPL, but it needs perlin.c) (GPL-2.0-or-later).
using SharpFF.Util;
using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;

namespace SharpFF.Filter;

public sealed class PerlinSource : ComputedSource
{
    private readonly byte[] _permutations = new byte[512];

    private static ReadOnlySpan<byte> Ken =>
    [
        151, 160, 137, 91, 90, 15, 131, 13, 201, 95, 96, 53, 194, 233, 7, 225,
        140, 36, 103, 30, 69, 142, 8, 99, 37, 240, 21, 10, 23, 190, 6, 148,
        247, 120, 234, 75, 0, 26, 197, 62, 94, 252, 219, 203, 117, 35, 11, 32,
        57, 177, 33, 88, 237, 149, 56, 87, 174, 20, 125, 136, 171, 168, 68, 175,
        74, 165, 71, 134, 139, 48, 27, 166, 77, 146, 158, 231, 83, 111, 229, 122,
        60, 211, 133, 230, 220, 105, 92, 41, 55, 46, 245, 40, 244, 102, 143, 54,
        65, 25, 63, 161, 1, 216, 80, 73, 209, 76, 132, 187, 208, 89, 18, 169,
        200, 196, 135, 130, 116, 188, 159, 86, 164, 100, 109, 198, 173, 186, 3, 64,
        52, 217, 226, 250, 124, 123, 5, 202, 38, 147, 118, 126, 255, 82, 85, 212,
        207, 206, 59, 227, 47, 16, 58, 17, 182, 189, 28, 42, 223, 183, 170, 213,
        119, 248, 152, 2, 44, 154, 163, 70, 221, 153, 101, 155, 167, 43, 172, 9,
        129, 22, 39, 253, 19, 98, 108, 110, 79, 113, 224, 232, 178, 185, 112, 104,
        218, 246, 97, 228, 251, 34, 242, 193, 238, 210, 144, 12, 191, 179, 162, 241,
        81, 51, 145, 235, 249, 14, 239, 107, 49, 192, 214, 31, 181, 199, 106, 157,
        184, 84, 204, 176, 115, 121, 50, 45, 127, 4, 150, 254, 138, 236, 205, 93,
        222, 114, 67, 29, 24, 72, 243, 141, 128, 195, 78, 66, 215, 61, 156, 180,
    ];

    protected internal override void QueryFormats() => SetFormats((int)PixelFormat.Gray);

    protected internal override void Init()
    {
        base.Init();
        var p = _permutations.AsSpan();
        int mode = Options.I("random_mode");
        if (mode == 1) Ken.CopyTo(p);
        else
        {
            var random = new Lfg(mode == 0 ? (uint)System.Random.Shared.NextInt64(1L << 32) : (uint)Options.L("random_seed"));
            Span<byte> left = stackalloc byte[256];
            for (int i = 0; i < 256; i++) left[i] = (byte)i;
            for (int i = 0; i < 256; i++)
            {
                int at = (int)(random.Next() % (uint)(256 - i));
                p[i] = left[at];
                left[at] = left[255 - i];
            }
        }
        p[..256].CopyTo(p[256..]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double Gradient(int hash, double x, double y, double z)
    {
        int h = hash & 15;
        double u = h < 8 ? x : y, v = h < 4 ? y : h is 12 or 14 ? x : z;
        return ((h & 1) == 0 ? u : -u) + ((h & 2) == 0 ? v : -v);
    }

    private static double Fade(double t) => t * t * t * (t * (t * 6 - 15) + 10);
    private static double Lerp(double a, double b, double x) => a + x * (b - a);

    private static double Noise(ReadOnlySpan<byte> p, double x, double y, double z)
    {
        int ix = CMath.ToInt(x), iy = CMath.ToInt(y), iz = CMath.ToInt(z), xi = ix & 255, yi = iy & 255, zi = iz & 255;
        double xf = x - ix, yf = y - iy, zf = z - iz, u = Fade(xf), v = Fade(yf), w = Fade(zf);
        p = p[..512];
        int a = p[xi], b = p[xi + 1], aa = p[a + yi], ab = p[a + yi + 1], ba = p[b + yi], bb = p[b + yi + 1];
        double y1 = Lerp(Lerp(Gradient(p[aa + zi], xf, yf, zf), Gradient(p[ba + zi], xf - 1, yf, zf), u),
            Lerp(Gradient(p[ab + zi], xf, yf - 1, zf), Gradient(p[bb + zi], xf - 1, yf - 1, zf), u), v);
        double y2 = Lerp(Lerp(Gradient(p[aa + zi + 1], xf, yf, zf - 1), Gradient(p[ba + zi + 1], xf - 1, yf, zf - 1), u),
            Lerp(Gradient(p[ab + zi + 1], xf, yf - 1, zf - 1), Gradient(p[bb + zi + 1], xf - 1, yf - 1, zf - 1), u), v);
        return (Lerp(y1, y2, w) + 1) / 2;
    }

    protected override void Draw(Frame f)
    {
        double xs = Options.D("xscale"), ys = Options.D("yscale"), t = Options.D("tscale") * ((Pts + 1) * Out.TimeBase.ToDouble()), persistence = Options.D("persistence");
        int octaves = Options.I("octaves");
        for (int i = 0; i < Height; i++)
        {
            double y = ys * i / Height;
            var d = f.Row(0, i, Width);
            for (int j = 0; j < d.Length; j++)
            {
                double x = xs * j / Width, total = 0, frequency = 1, amplitude = 1, max = 0;
                for (int o = 0; o < octaves; o++)
                {
                    total += Noise(_permutations, x * frequency, y * frequency, t * frequency) * amplitude;
                    max += amplitude;
                    amplitude *= persistence;
                    frequency *= 2;
                }
                d[j] = (byte)CMath.ToInt(total / max * 255);
            }
        }
    }
}
