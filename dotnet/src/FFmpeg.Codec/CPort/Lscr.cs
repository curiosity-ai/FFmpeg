// Port of ff_png_filter_row of libavcodec/pngdec.c (LGPL-2.1-or-later).
namespace FFmpeg.Codec.CPort;

internal partial class Lscr
{
    private void ff_png_filter_row(PNGDSPContext dsp, PU8 dst, int type, PU8 src, PU8 last, int size, int bpp)
        => Images.PngDsp.FilterRow(dst.Bytes(size), type, src.Bytes(size), last.Bytes(size), bpp);
}
