// Port of libavcodec/mpc.c (mpc_synth) and qdm2.c (qdm2_synthesis_filter) (LGPL-2.1-or-later).
using FFmpeg.Codec.MpegAudio;

namespace FFmpeg.Codec.CPort;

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

internal partial class Qdm2
{
    private readonly float[][] _synth = [new float[MpaDsp.SynthSize], new float[MpaDsp.SynthSize]];
    private readonly float[] _sb = new float[8 * 32];
    private readonly byte[] _pcm = new byte[8 * 128];

    private void qdm2_synthesis_filter(QDM2Context q, int index)
    {
        for (int ch = 0; ch < q.channels; ch++)
            for (int i = 0; i < 8; i++)
                for (int k = (q.sub_sampling >= 2 ? 30 : 8 << q.sub_sampling); k < 32; k++) q.sb_samples[ch * 128 * 32 + (8 * index + i) * 32 + k] = 0;
        for (int ch = 0; ch < q.nb_channels; ch++)
        {
            for (int i = 0; i < _sb.Length; i++) _sb[i] = q.sb_samples[(ch * 128 + 8 * index) * 32 + i];
            MpaDsp.Synth(_synth[ch], _sb, 8, _pcm);
            for (int i = 0; i < 256; i++) q.samples[ch + i * q.nb_channels] = BitConverter.ToSingle(_pcm, i * 4);
        }
        int sub = 4 >> q.sub_sampling;
        for (int ch = 0; ch < q.channels; ch++)
            for (int i = 0; i < q.frame_size; i++) q.output_buffer[q.channels * i + ch] += (1 << 23) * q.samples[q.nb_channels * sub * i + ch];
    }
}
