// Port of libavcodec/dirac.c (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Codec.Dirac;

/// <summary>What the decoder needs of the sequence header (AVDiracSeqHeader).</summary>
internal struct DiracSequenceHeader
{
    public int VersionMinor, Profile, Level, BitDepth, ColorPrimaries, ColorTransfer, ColorSpace;
    public uint Width, Height;
    public Rational FrameRate, SampleAspectRatio;
    public PixelFormat PixelFormat;
    public ColorRange ColorRange;

    /// <summary>Table 10.1, the predefined video formats: size, chroma format, frame rate, aspect ratio, signal range and colour specification.</summary>
    private static ReadOnlySpan<short> Defaults =>
    [
        640, 480, 2, 1, 1, 1, 0,     176, 120, 2, 9, 2, 1, 1,     176, 144, 2, 10, 3, 1, 2,    352, 240, 2, 9, 2, 1, 1,
        352, 288, 2, 10, 3, 1, 2,    704, 480, 2, 9, 2, 1, 1,     704, 576, 2, 10, 3, 1, 2,    720, 480, 1, 4, 2, 3, 1,
        720, 576, 1, 3, 3, 3, 2,     1280, 720, 1, 7, 1, 3, 3,    1280, 720, 1, 6, 1, 3, 3,    1920, 1080, 1, 4, 1, 3, 3,
        1920, 1080, 1, 3, 1, 3, 3,   1920, 1080, 1, 7, 1, 3, 3,   1920, 1080, 1, 6, 1, 3, 3,   2048, 1080, 0, 2, 1, 4, 4,
        4096, 2160, 0, 2, 1, 4, 4,   3840, 2160, 1, 7, 1, 3, 3,   3840, 2160, 1, 6, 1, 3, 3,   7680, 4320, 1, 7, 1, 3, 3,
        7680, 4320, 1, 6, 1, 3, 3,
    ];

    /// <summary>Table 10.3, starting with index 1.</summary>
    private static readonly Rational[] s_frameRates =
        [new(24000, 1001), new(24, 1), new(25, 1), new(30000, 1001), new(30, 1), new(50, 1), new(60000, 1001), new(60, 1), new(15000, 1001), new(25, 2)];

    /// <summary>Table 10.4, starting with index 1.</summary>
    private static readonly Rational[] s_aspectRatios = [new(1, 1), new(10, 11), new(12, 11), new(40, 33), new(16, 11), new(4, 3)];

    private static readonly PixelFormat[] s_pixelFormats =
    [
        PixelFormat.Yuv444p, PixelFormat.Yuv444p10le, PixelFormat.Yuv444p12le,
        PixelFormat.Yuv422p, PixelFormat.Yuv422p10le, PixelFormat.Yuv422p12le,
        PixelFormat.Yuv420p, PixelFormat.Yuv420p10le, PixelFormat.Yuv420p12le,
    ];

    private const int Bt709 = 1, Bt470Bg = 5, Smpte170M = 6, Unspecified = 2;

    /// <summary>Primaries, matrix and transfer function of the colour presets.</summary>
    private static ReadOnlySpan<byte> ColorPresets =>
        [Bt709, Bt709, Bt709, Smpte170M, Bt470Bg, Bt709, Bt470Bg, Bt470Bg, Bt709, Bt709, Bt709, Bt709, Bt709, Bt709, Unspecified];

    /// <summary>av_dirac_parse_sequence_header. The fields that are bytes in C wrap like there.</summary>
    public static DiracSequenceHeader Parse(DiracBitReader r)
    {
        var h = default(DiracSequenceHeader);
        r.ReadUe(); // major version
        h.VersionMinor = (int)r.ReadUe();
        (h.Profile, h.Level) = ((int)r.ReadUe(), (int)r.ReadUe());
        uint format = r.ReadUe();
        if (format > 20) throw SharpFFException.InvalidData("invalid base video format");
        var d = Defaults.Slice((int)format * 7, 7);
        (h.Width, h.Height) = ((uint)d[0], (uint)d[1]);
        int chroma = d[2], rate = d[3], aspect = d[4], range = d[5], color = d[6];

        if (r.ReadBit()) (h.Width, h.Height) = (r.ReadUe(), r.ReadUe());
        if (r.ReadBit()) chroma = (byte)r.ReadUe();
        if (chroma > 2) throw SharpFFException.InvalidData($"Unknown chroma format {chroma}");
        if (r.ReadBit() && (byte)r.ReadUe() > 1) throw SharpFFException.InvalidData("invalid scan format");

        if (r.ReadBit())
        {
            rate = (byte)r.ReadUe();
            if (rate > 10) throw SharpFFException.InvalidData("invalid frame rate");
            if (rate == 0) h.FrameRate = new((int)r.ReadUe(), (int)r.ReadUe());
        }
        if (rate > 0) h.FrameRate = s_frameRates[rate - 1];

        if (r.ReadBit())
        {
            aspect = (byte)r.ReadUe();
            if (aspect > 6) throw SharpFFException.InvalidData("invalid aspect ratio");
            if (aspect == 0) h.SampleAspectRatio = new((int)r.ReadUe(), (int)r.ReadUe());
        }
        if (aspect > 0) h.SampleAspectRatio = s_aspectRatios[aspect - 1];

        if (r.ReadBit()) for (int i = 0; i < 4; i++) r.ReadUe(); // clean area

        h.BitDepth = 8;
        if (r.ReadBit())
        {
            range = (byte)r.ReadUe();
            if (range > 4) throw SharpFFException.InvalidData("invalid signal range");
            // Values of its own lead to no pixel format; C reads them before it finds out.
        }
        if (range == 0) throw SharpFFException.InvalidData("unsupported signal range");
        // 8 bits full range, 8, 10 and 12 bits
        h.BitDepth = range <= 2 ? 8 : range == 3 ? 10 : 12;
        h.ColorRange = range == 1 ? ColorRange.Jpeg : ColorRange.Mpeg;
        h.PixelFormat = s_pixelFormats[chroma * 3 + Math.Max(range, 2) - 2];
        if (chroma > 0 && h.Width % 2 != 0 || chroma > 1 && h.Height % 2 != 0)
            throw SharpFFException.InvalidData("Dimensions must be an integer multiple of the chroma subsampling");

        bool custom = r.ReadBit();
        if (custom) color = (byte)r.ReadUe();
        if (color > 4) throw SharpFFException.InvalidData("invalid colour specification");
        (h.ColorPrimaries, h.ColorSpace, h.ColorTransfer) = (ColorPresets[color * 3], ColorPresets[color * 3 + 1], ColorPresets[color * 3 + 2]);
        if (custom && color == 0)
        {
            if (r.ReadBit() && r.ReadUe() is < 3 and var p) h.ColorPrimaries = p switch { 0 => Bt709, 1 => Smpte170M, _ => Bt470Bg };
            if (r.ReadBit() && r.ReadUe() is < 2 and var m) h.ColorSpace = m == 0 ? Bt709 : Bt470Bg;
            if (r.ReadBit()) r.ReadUe(); // the transfer function; the preset already is the only one there is
        }

        if (r.ReadUe() != 0) throw SharpFFException.InvalidData("Unsupported picture coding mode");
        return h;
    }
}
