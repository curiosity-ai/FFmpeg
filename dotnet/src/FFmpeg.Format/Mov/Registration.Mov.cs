using FFmpeg.Format.Mov;

namespace FFmpeg.Format;

internal static partial class Registration
{
    static partial void RegisterMov()
    {
        FormatRegistry.Add(new DemuxerInfo("mov,mp4,m4a,3gp,3g2,mj2", "mov,mp4,m4a,3gp,3g2,mj2,psp,m4v,m4b,ism,ismv,isma,f4v,avif,heic,heif",
            MovDemuxer.Probe, static () => new MovDemuxer()));
    }
}
