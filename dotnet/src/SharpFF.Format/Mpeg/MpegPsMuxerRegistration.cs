// Registration of the MPEG program stream muxers (LGPL-2.1-or-later).
namespace SharpFF.Format;

internal static partial class Registration
{
    static partial void RegisterMpegMuxers() => Mpeg.MpegPsMuxer.Register();
}
