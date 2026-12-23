// Registration of the MPEG program stream muxers (LGPL-2.1-or-later).
namespace FFmpeg.Format;

internal static partial class Registration
{
    static partial void RegisterMpegMuxers() => Mpeg.MpegPsMuxer.Register();
}
