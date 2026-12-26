// Port of libavcodec/mpc.c (mpc_synth) (LGPL-2.1-or-later).
using SharpFF.Codec.MpegAudio;

namespace SharpFF.Codec.CPort;

internal partial class Mpc
{
    private readonly int[][] _synth = [new int[MpaDsp.SynthSize], new int[MpaDsp.SynthSize]];
    private readonly int[] _sb = new int[36 * 32];

    private void mpc_synth(MPCContext c, SPtr<PS16> dst, int channels)
    {
        int dither = 0;
        for (int ch = 0; ch < channels; ch++)
        {
            for (int i = 0; i < _sb.Length; i++) _sb[i] = c.sb_samples[ch * _sb.Length + i];
            MpaDspFixed.Synth(_synth[ch], _sb, 36, dst[ch].U8().Bytes(36 * 64), ref dither);
        }
    }
}
