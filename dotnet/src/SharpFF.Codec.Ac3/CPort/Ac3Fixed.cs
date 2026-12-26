// Port of ac3_decode_flush of libavcodec/ac3dec.c (LGPL-2.1-or-later).
namespace SharpFF.Codec.CPort;

internal partial class Ac3Fixed
{
    /// <summary>Clears the fields behind the options.</summary>
    private void c2cs_flush(AC3DecodeContext s)
    {
        var (cls, avctx, fdsp, tx128, tx256, fn128, fn256) = (s.@class, s.avctx, s.fdsp, s.tx_128, s.tx_256, s.tx_fn_128, s.tx_fn_256);
        var (downmix, drc, heavy, noise, c0, c1) = (s.downmix_layout.Layout, s.drc_scale, s.heavy_compression, s.consistent_noise_generation, s.downmix_coeffs[0], s.downmix_coeffs[1]);
        PS32[] xcf = [.. Enumerable.Range(0, 7).Select(i => s.xcfptr[i])], dly = [.. Enumerable.Range(0, 7).Select(i => s.dlyptr[i])];
        s.Clear();
        (s.@class, s.avctx, s.fdsp, s.tx_128, s.tx_256, s.tx_fn_128, s.tx_fn_256) = (cls, avctx, fdsp, tx128, tx256, fn128, fn256);
        (s.drc_scale, s.heavy_compression, s.consistent_noise_generation, s.downmix_coeffs[0], s.downmix_coeffs[1]) = (drc, heavy, noise, c0, c1);
        s.downmix_layout.Set(downmix);
        for (int i = 0; i < 7; i++) (s.xcfptr[i], s.dlyptr[i]) = (xcf[i], dly[i]);
        ff_bswapdsp_init(s.bdsp);
        ff_ac3dsp_init(s.ac3dsp);
    }
}
