// The mptestsrc source. Independent implementation (LGPL-2.1-or-later), not derived from the GPL file of FFmpeg.
// Sources: doc/filters.texi, the definition of the 8x8 DCT (ITU-T H.262, annex A); the layout and the values of the patterns were read from
// the pictures of the ffmpeg program.
using SharpFF.Util;

namespace SharpFF.Filter.Independent;

/// <summary>Test patterns for video encoders in the upper left quarter of a 512x512 picture.</summary>
internal sealed class MpTestSource : VideoSource
{
    private enum Test { DcLuma, DcChroma, FreqLuma, FreqChroma, AmpLuma, AmpChroma, Cbp, Motion, Checkers, Rings, All }

    private const int Size = 512, Active = 256;

    /// <summary>basis[8 * k + n]: sample n of the orthonormal DCT function k.</summary>
    private static readonly double[] s_basis = Basis();

    private Test _test;
    private long _maxFrames, _last = long.MaxValue;

    protected override PictureType Type => PictureType.None;

    private static double[] Basis()
    {
        var b = new double[64];
        for (int k = 0; k < 8; k++)
            for (int n = 0; n < 8; n++) b[8 * k + n] = (k == 0 ? Math.Sqrt(.125) : .5) * Math.Cos((2 * n + 1) * k * Math.PI / 16);
        return b;
    }

    protected internal override void QueryFormats() => SetFormats((int)PixelFormat.Yuv420p);

    protected internal override void Init()
    {
        base.Init();
        (Width, Height, _test, _maxFrames) = (Size, Size, (Test)Options.I("test"), Options.L("max_frames"));
        if (Options.Str("duration") != "-1" && Options.Duration("duration", -1) is >= 0 and var d) _last = MathUtil.RescaleQ(d, Rational.TimeBaseQ, TimeBase);
    }

    /// <summary>The frame at the end of the duration is the last one.</summary>
    protected override void Produce()
    {
        if (Pts <= _last) Next();
        else SendEof(0, Pts);
    }

    protected override void Draw(Frame f)
    {
        for (int p = 0; p < 3; p++)
            for (int y = 0; y < Size >> (p == 0 ? 0 : 1); y++) f.Row(p, y, Size >> (p == 0 ? 0 : 1)).Fill(p == 0 ? (byte)0 : (byte)128);
        int frame = (int)(Pts % _maxFrames);
        var test = _test;
        if (test >= Test.All)
        {
            if (frame == 0) return; // black between two tests
            test = (Test)(Pts / _maxFrames % (int)Test.All);
        }
        switch (test)
        {
            case Test.DcLuma or Test.DcChroma:
                for (int i = 0; i < 256; i++) Fill(f, test == Test.DcLuma ? 0 : 1, 16 * (i & 15), 16 * (i >> 4), 8, (byte)(i + frame));
                break;
            case Test.FreqLuma or Test.FreqChroma:
                for (int i = 0; i < 64; i++) Wave(f, test == Test.FreqLuma ? 0 : 1, 16 * (i & 7), 16 * (i >> 3), i, 4 * (96 + frame));
                break;
            case Test.AmpLuma or Test.AmpChroma:
                for (int i = 0; i < 256; i++) Wave(f, test == Test.AmpLuma ? 0 : 1, 16 * (i & 15), 16 * (i >> 4), 1, 4 * (i + frame));
                break;
            case Test.Cbp:
                for (int i = 0; i < 64; i++) CodedBlocks(f, 32 * (i & 7), 32 * (i >> 3), i, 4 * (64 + frame));
                break;
            case Test.Motion:
                for (int y = 0; y < Active; y++)
                {
                    if ((y & 16) != 0) continue;
                    var row = f.Row(0, y, Active);
                    int shift = 8 * frame / ((y >> 5) + 1);
                    for (int x = 0; x < row.Length; x++) row[x] = (byte)(x + shift);
                }
                break;
            case Test.Checkers:
                for (int y = frame, i = 0; y < Active; y += 16)
                    for (int x = frame; x < Active; x += 16, i++) Fill(f, 0, x, y, 16, (byte)(((x - y >> 4 ^ frame >> 3) & 1) != 0 ? i : -i));
                break;
            default:
                Rings(f, frame);
                break;
        }
    }

    /// <summary>One bit for each of the four luma blocks and the two chroma blocks of a macroblock.</summary>
    private static void CodedBlocks(Frame f, int x, int y, int bits, int amplitude)
    {
        for (int b = 0; b < 4; b++)
            if ((bits >> b & 1) != 0) Wave(f, 0, x + 8 * (b & 1), y + 8 * (b >> 1), 1, amplitude);
        if ((bits & 16) != 0) Wave(f, 1, x / 2, y / 2, 1, amplitude);
        if ((bits & 32) != 0) Wave(f, 2, x / 2, y / 2, 1, amplitude);
    }

    private static void Fill(Frame f, int plane, int x, int y, int size, byte value)
    {
        int end = Math.Min(y + size, f.Height >> (plane == 0 ? 0 : 1)), width = Size >> (plane == 0 ? 0 : 1);
        for (; y < end; y++)
        {
            var row = f.Row(plane, y, width);
            if (x < width) row[x..Math.Min(x + size, width)].Fill(value);
        }
    }

    /// <summary>The inverse DCT of a block with mid grey and one more coefficient (or only that one if it is the DC).</summary>
    private static void Wave(Frame f, int plane, int x, int y, int index, int amplitude)
    {
        ReadOnlySpan<double> basis = s_basis;
        ReadOnlySpan<double> across = basis.Slice(8 * (index & 7), 8), down = basis.Slice(index & 56, 8);
        // the exact halves among the values need this order of the operations
        double dc = index == 0 ? amplitude : 1024;
        for (int j = 0; j < 8; j++)
        {
            var row = f.Row(plane, y + j, x + 8)[x..];
            for (int i = 0; i < 8; i++)
            {
                double flat = basis[0] * dc, wave = across[i] * amplitude;
                double v = index == 0 ? basis[0] * flat : index < 8 ? basis[0] * (flat + wave) : basis[0] * flat + down[j] * wave;
                row[i] = (byte)Math.Clamp(Math.Round(v), 0, 255);
            }
        }
    }

    /// <summary>A ramp with white rings, and one with black rings beside it; the rings fill the picture after 30 frames.</summary>
    private void Rings(Frame f, int frame)
    {
        double width = frame / 30.0;
        for (int y = 0; y < Active; y++)
        {
            var row = f.Row(0, y, 2 * Active);
            Span<byte> white = row[..Active], black = row.Slice(Active, Active);
            for (int x = 0; x < Active; x++)
            {
                double r = Math.Sqrt((x - 128) * (x - 128) + (y - 128) * (y - 128)) / 20;
                bool ring = r - (int)r < width;
                (white[x], black[x]) = (ring ? (byte)255 : (byte)x, ring ? (byte)0 : (byte)x);
            }
        }
    }
}
