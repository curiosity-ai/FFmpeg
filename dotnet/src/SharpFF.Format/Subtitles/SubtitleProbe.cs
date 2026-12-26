// The subtitle part of avformat_find_stream_info in libavformat/demux.c (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format;

internal static class SubtitleProbe
{
    /// <summary>Opens the decoder, which finds the size in the extradata of DVD subtitles, and decodes a packet, which gives the one of PGS.</summary>
    public static void Run(CodecParameters ctx, Packet? pkt = null)
    {
        if (SubtitleRegistry.FindDecoder(ctx.CodecId) is not { } info) return;
        try
        {
            using var d = info.Create(ctx, []);
            if (pkt is not null) d.TryDecode(pkt, new Subtitle());
            (ctx.Width, ctx.Height) = (d.Par.Width, d.Par.Height);
        }
        catch (SharpFFException e)
        {
            Log.Verbose($"probing subtitles: {e.Message}");
        }
    }
}
