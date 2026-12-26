using SharpFF.Codec;
using SharpFF.Format.Mov;

namespace SharpFF.Format;

internal static partial class Registration
{
    static partial void RegisterMov()
    {
        FormatRegistry.Add(new DemuxerInfo("mov,mp4,m4a,3gp,3g2,mj2", "mov,mp4,m4a,3gp,3g2,mj2,psp,m4v,m4b,ism,ismv,isma,f4v,avif,heic,heif",
            MovDemuxer.Probe, static () => new MovDemuxer()));
        CodecId video = CodecRegistry.FindEncoder("libx264") is null ? CodecId.Mpeg4 : CodecId.H264;
        Add("mov", "mov", video, CodecId.Aac, MovMuxer.Mode.Mov);
        Add("3gp", "3gp", CodecId.H263, CodecId.Amr_nb, MovMuxer.Mode.Tgp);
        Add("mp4", "mp4", video, CodecId.Aac, MovMuxer.Mode.Mp4);
        Add("psp", "mp4,psp", video, CodecId.Aac, MovMuxer.Mode.Psp);
        Add("3g2", "3g2", CodecId.H263, CodecId.Amr_nb, MovMuxer.Mode.Tg2);
        Add("ipod", "m4v,m4a,m4b", CodecId.H264, CodecId.Aac, MovMuxer.Mode.Ipod);
        Add("ismv", "ismv,isma", CodecId.H264, CodecId.Aac, MovMuxer.Mode.Ism);
        Add("f4v", "f4v", CodecId.H264, CodecId.Aac, MovMuxer.Mode.F4v);
        Add("avif", "avif", CodecId.Av1, CodecId.None, MovMuxer.Mode.Avif);

        static void Add(string name, string extensions, CodecId video, CodecId audio, MovMuxer.Mode mode) =>
            FormatRegistry.Add(new MuxerInfo(name, extensions, video, audio, () => new MovMuxer(mode)));
    }
}
