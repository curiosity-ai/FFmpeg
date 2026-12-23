// Port of decode_wmv9 in libavcodec/mss2.c (LGPL-2.1-or-later).
using FFmpeg.Codec.Vc1;

namespace FFmpeg.Codec.CPort;

public partial class Mss2
{
    public const int AV_FRAME_FLAG_KEY = 2;
    private Wmv9Rectangle? _wmv9;

    public int wmv9_init(AVCodecContext avctx)
    {
        _wmv9 = new(avctx.width, avctx.height);
        return 0;
    }

    public void wmv9_end(AVCodecContext avctx) => _wmv9?.Dispose();

    public int decode_wmv9(AVCodecContext avctx, PU8 buf, int buf_size, int x, int y, int w, int h, int wmv9_mask)
    {
        var ctx = (MSS2Context)avctx.priv_data;
        var c = ctx.c;
        var d = _wmv9!;
        if (buf_size <= 0 || !d.Decode(new(buf.A, buf.O), buf_size, w, h)) return AVERROR_INVALIDDATA;
        var f = d.Picture;
        PU8 luma = new(f.Data[0].A!, f.Data[0].O), u = new(f.Data[1].A!, f.Data[1].O), v = new(f.Data[2].A!, f.Data[2].O);
        if (d.Respic == 3)
        {
            ctx.dsp.upsample_plane(luma, f.Linesize[0], w, h);
            ctx.dsp.upsample_plane(u, f.Linesize[1], w + 1 >> 1, h + 1 >> 1);
            ctx.dsp.upsample_plane(v, f.Linesize[2], w + 1 >> 1, h + 1 >> 1);
        }
        var dst = c.rgb_pic + (int)(y * c.rgb_stride + x * 3);
        if (wmv9_mask != -1)
            ctx.dsp.mss2_blit_wmv9_masked(dst, c.rgb_stride, wmv9_mask, c.pal_pic + (int)(y * c.pal_stride + x), c.pal_stride, luma, f.Linesize[0], u, v, f.Linesize[1], w, h);
        else
            ctx.dsp.mss2_blit_wmv9(dst, c.rgb_stride, luma, f.Linesize[0], u, v, f.Linesize[1], w, h);
        return 0;
    }
}
