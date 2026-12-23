// Port of ff_png_filter_row of libavcodec/pngdec.c (LGPL-2.1-or-later).
namespace FFmpeg.Codec.CPort;

public partial class Lscr
{
    private void ff_png_filter_row(PNGDSPContext dsp, PU8 dst, int type, PU8 src, PU8 last, int size, int bpp)
    {
        var d = dst.Bytes(size); var s = src.Bytes(size); var l = last.Bytes(size);
        switch (type)
        {
            case 0: s.CopyTo(d); break;
            case 1:
                for (int i = 0; i < size; i++) d[i] = (byte)(s[i] + (i < bpp ? 0 : d[i - bpp]));
                break;
            case 2:
                for (int i = 0; i < size; i++) d[i] = (byte)(s[i] + l[i]);
                break;
            case 3:
                for (int i = 0; i < size; i++) d[i] = (byte)(s[i] + ((i < bpp ? 0 : d[i - bpp]) + l[i] >> 1));
                break;
            case 4:
                for (int i = 0; i < size; i++)
                {
                    int a = i < bpp ? 0 : d[i - bpp], b = l[i], c = i < bpp ? 0 : l[i - bpp];
                    int p = b - c, pc = a - c, pa = Math.Abs(p), pb = Math.Abs(pc);
                    pc = Math.Abs(p + pc);
                    p = pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
                    d[i] = (byte)(p + s[i]);
                }
                break;
        }
    }
}
