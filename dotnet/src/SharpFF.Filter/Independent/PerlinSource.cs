// The perlin source: port of libavfilter/vsrc_perlin.c (LGPL-2.1-or-later). The noise function, perlin.c of FFmpeg (GPL), is written anew from
// K. Perlin, "Improving Noise" (SIGGRAPH 2002), and its published permutation; how a seed is turned into a permutation was found by
// recovering permutations from the debug messages of the ffmpeg program.
using System.Runtime.Intrinsics;
using SharpFF.Util;

namespace SharpFF.Filter.Independent;

/// <summary>Improved gradient noise over a 256-periodic lattice.</summary>
internal sealed class GradientNoise
{
    // the permutation of the article, "ken"
    private static ReadOnlySpan<byte> Published =>
    [
        151, 160, 137, 91, 90, 15, 131, 13, 201, 95, 96, 53, 194, 233, 7, 225, 140, 36, 103, 30, 69, 142, 8, 99, 37, 240, 21, 10, 23, 190, 6, 148,
        247, 120, 234, 75, 0, 26, 197, 62, 94, 252, 219, 203, 117, 35, 11, 32, 57, 177, 33, 88, 237, 149, 56, 87, 174, 20, 125, 136, 171, 168, 68, 175,
        74, 165, 71, 134, 139, 48, 27, 166, 77, 146, 158, 231, 83, 111, 229, 122, 60, 211, 133, 230, 220, 105, 92, 41, 55, 46, 245, 40, 244, 102, 143, 54,
        65, 25, 63, 161, 1, 216, 80, 73, 209, 76, 132, 187, 208, 89, 18, 169, 200, 196, 135, 130, 116, 188, 159, 86, 164, 100, 109, 198, 173, 186, 3, 64,
        52, 217, 226, 250, 124, 123, 5, 202, 38, 147, 118, 126, 255, 82, 85, 212, 207, 206, 59, 227, 47, 16, 58, 17, 182, 189, 28, 42, 223, 183, 170, 213,
        119, 248, 152, 2, 44, 154, 163, 70, 221, 153, 101, 155, 167, 43, 172, 9, 129, 22, 39, 253, 19, 98, 108, 110, 79, 113, 224, 232, 178, 185, 112, 104,
        218, 246, 97, 228, 251, 34, 242, 193, 238, 210, 144, 12, 191, 179, 162, 241, 81, 51, 145, 235, 249, 14, 239, 107, 49, 192, 214, 31, 181, 199, 106, 157,
        184, 84, 204, 176, 115, 121, 50, 45, 127, 4, 150, 254, 138, 236, 205, 93, 222, 114, 67, 29, 24, 72, 243, 141, 128, 195, 78, 66, 215, 61, 156, 180,
    ];

    // the directions to the twelve edges of a cube, four of them twice
    private static ReadOnlySpan<sbyte> GradientX => [1, -1, 1, -1, 1, -1, 1, -1, 0, 0, 0, 0, 1, 0, -1, 0];
    private static ReadOnlySpan<sbyte> GradientY => [1, 1, -1, -1, 0, 0, 0, 0, 1, -1, 1, -1, 1, -1, 1, -1];
    private static ReadOnlySpan<sbyte> GradientZ => [0, 0, 0, 0, 1, 1, -1, -1, 1, 1, -1, -1, 0, 1, 0, -1];

    private readonly byte[] _permutation = new byte[256];

    public GradientNoise() => Published.CopyTo(_permutation);

    /// <summary>Draws the 256 values without replacement; the last one left fills each gap.</summary>
    public GradientNoise(uint seed)
    {
        var random = new Lfg(seed);
        Span<byte> left = stackalloc byte[256];
        for (int i = 0; i < 256; i++) left[i] = (byte)i;
        for (int n = 256; n > 0; n--)
        {
            int j = (int)(random.Next() % (uint)n);
            _permutation[256 - n] = left[j];
            left[j] = left[n - 1];
        }
    }

    private static double Fade(double t) => t * t * t * (t * (t * 6 - 15) + 10);
    private static double Mix(double t, double a, double b) => a + t * (b - a);

    /// <summary>Adds noise(x[i], y, z) * gain to a row. <paramref name="x"/> ascends.</summary>
    public void AddRow(ReadOnlySpan<double> x, double y, double z, double gain, Span<double> row)
    {
        double yFloor = Math.Floor(y), zFloor = Math.Floor(z), fy = y - yFloor, fz = z - zFloor;
        int cy = Cell(yFloor), cz = Cell(zFloor);
        double v = Fade(fy), w = Fade(fz);
        row = row[..x.Length];
        for (int i = 0; i < x.Length;)
        {
            double floor = Math.Floor(x[i]);
            int end = i + 1, cell = Cell(floor);
            while (end < x.Length && x[end] < floor + 1) end++;
            // inside a cell the contribution of each side is a linear function of x
            var (a, a0) = Side(cell, cy, cz, fy, fz, v, w);
            var (b, b0) = Side(cell + 1, cy, cz, fy, fz, v, w);
            if (Vector256.IsHardwareAccelerated)
            {
                var (vf, va, va0) = (Vector256.Create(floor), Vector256.Create(a), Vector256.Create(a0));
                var (vb, vb0, vg) = (Vector256.Create(b), Vector256.Create(b0), Vector256.Create(gain));
                for (; i <= end - 4; i += 4)
                {
                    var t = Vector256.Create(x.Slice(i, 4)) - vf;
                    var fade = t * t * t * (t * (t * 6.0 - Vector256.Create(15.0)) + Vector256.Create(10.0));
                    var left = va * t + va0;
                    var right = vb * (t - Vector256<double>.One) + vb0;
                    (Vector256.Create(row.Slice(i, 4)) + (left + fade * (right - left)) * vg).CopyTo(row[i..]);
                }
            }
            for (; i < end; i++)
            {
                double t = x[i] - floor;
                row[i] += Mix(Fade(t), a * t + a0, b * (t - 1) + b0) * gain;
            }
        }
    }

    private static int Cell(double floor) => (int)((long)floor & 255);

    /// <summary>The four gradients at one x, mixed along y and z: slope in x and constant part.</summary>
    private (double Slope, double Offset) Side(int x, int y, int z, double fy, double fz, double v, double w)
    {
        int h = _permutation[x & 255] + y, near = _permutation[h & 255] + z, far = _permutation[h + 1 & 255] + z;
        int g0 = At(near), g1 = At(far), g2 = At(near + 1), g3 = At(far + 1);
        double slope = Mix(w, Mix(v, GradientX[g0], GradientX[g1]), Mix(v, GradientX[g2], GradientX[g3]));
        double offset = Mix(w, Mix(v, GradientY[g0] * fy + GradientZ[g0] * fz, GradientY[g1] * (fy - 1) + GradientZ[g1] * fz),
            Mix(v, GradientY[g2] * fy + GradientZ[g2] * (fz - 1), GradientY[g3] * (fy - 1) + GradientZ[g3] * (fz - 1)));
        return (slope, offset);
    }

    private int At(int i) => _permutation[i & 255] & 15;
}

internal sealed class PerlinSource : VideoSource
{
    private GradientNoise _noise = null!;
    private int _octaves;
    private double _persistence, _xScale, _yScale, _tScale;
    private double[] _x = [], _sums = [];

    protected override PictureType Type => PictureType.None;
    protected internal override void QueryFormats() => SetFormats((int)PixelFormat.Gray);

    protected internal override void Init()
    {
        base.Init();
        (_octaves, _persistence) = (Options.I("octaves"), Options.D("persistence"));
        (_xScale, _yScale, _tScale) = (Options.D("xscale"), Options.D("yscale"), Options.D("tscale"));
        _noise = Options.I("random_mode") switch
        {
            1 => new(),
            2 => new((uint)Options.L("random_seed")),
            _ => new((uint)Random.Shared.NextInt64(1L << 32)),
        };
        (_x, _sums) = (new double[Width], new double[Width]);
    }

    protected override void Draw(Frame f)
    {
        double t = _tScale * ((Pts + 1) * TimeBase.ToDouble());
        for (int i = 0; i < Height; i++)
        {
            double y = _yScale * i / Height, gain = 1, frequency = 1, total = 0;
            Array.Clear(_sums);
            for (int o = 0; o < _octaves; o++)
            {
                // with one octave the positions of the first row stay valid
                if (i == 0 || _octaves > 1) for (int j = 0; j < _x.Length; j++) _x[j] = _xScale * j / Width * frequency;
                _noise.AddRow(_x, y * frequency, t * frequency, gain, _sums);
                total += gain;
                gain *= _persistence;
                frequency *= 2;
            }
            var row = f.Row(0, i, Width);
            for (int j = 0; j < row.Length; j++) row[j] = (byte)(int)((_sums[j] / total + 1) / 2 * 255);
        }
    }
}
