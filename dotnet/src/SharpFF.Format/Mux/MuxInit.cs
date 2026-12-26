// Port of init_muxer of libavformat/mux.c (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Codec.Pcm;
using SharpFF.Util;

namespace SharpFF.Format.Mux;

public static class MuxInit
{
    /// <summary>What avformat_init_output does to the streams of every muxer. Call it right before WriteHeader.</summary>
    public static void Prepare(Muxer m)
    {
        if (m.Streams.Count > 0) m.CheckStreams(); // the caller decides whether a muxer may have none
        foreach (var st in m.Streams)
        {
            var par = st.Par;
            bool audio = par.CodecType == MediaType.Audio;
            if (st.TimeBase.Num == 0)
            {
                if (audio && par.SampleRate != 0) st.SetTimeBase(1, par.SampleRate);
                else st.SetTimeBase(1, 90000, 33);
            }
            if (!audio) continue;
            if (par.BlockAlign == 0) par.BlockAlign = (int)Math.Min((long)par.ChannelLayout.Channels * AudioUtil.BitsPerSample(par.CodecId) >> 3, int.MaxValue);
        }
    }
}
