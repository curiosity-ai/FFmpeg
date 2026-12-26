// Hand-written parts of the translated libavformat/{sacddec,ds2}.c (LGPL-2.1-or-later).
#pragma warning disable CS8618, CS8981, IDE1006
using System.Text;
using SharpFF.Codec;
using SharpFF.Codec.CPort;
using SharpFF.Util;

namespace SharpFF.Format.CPort;

internal partial class Fmt_sacddec
{
    static Fmt_sacddec() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    /// <summary>av_new_program and av_program_add_stream_index</summary>
    private static AVProgram av_new_program(AVFormatContext s, int id) => s.Demuxer.AddProgram(id);
    private static void av_program_add_stream_index(AVFormatContext s, int id, uint index)
    {
        foreach (var p in s.Demuxer.Programs)
            if (p.Id == id && !p.StreamIndexes.Contains((int)index)) p.StreamIndexes.Add((int)index);
    }

    /// <summary>Text of a part of ISO 8859 to UTF-8, with iconv in C.</summary>
    private static int put_iso8859(AVBPrint bp, int part, PU8 str, int len)
    {
        try
        {
            var e = Encoding.GetEncoding(28590 + part, EncoderFallback.ReplacementFallback, DecoderFallback.ExceptionFallback);
            foreach (byte b in Encoding.UTF8.GetBytes(e.GetString(str.Bytes(len)))) av_bprint_chars(bp, (sbyte)b, 1);
            return 0;
        }
        catch (Exception x) when (x is NotSupportedException or ArgumentException) { return part is 10 or 14 or 16 ? -38 : -1094995529; }
    }
}

internal partial class Fmt_ds2
{
    /// <summary>Hands the file to the DSS demuxer.</summary>
    private int ds2_open_dss(AVFormatContext s)
    {
        var ctx = (DS2DemuxContext)s.priv_data;
        var st = s.streams[0];
        ff_ds2_decrypt_close(ref ctx.decrypt_pb);
        ctx.pb = s.pb;
        long pos = avio_seek(s.pb, 0, 0);
        if (pos < 0) return (int)pos;

        var input = ff_dss_demuxer();
        var opts = new CodecOptions { ["extract"] = ctx.extract.ToString() };
        if (!ctx.password.IsNull) opts["password"] = Text(ctx.password);
        var d = ctx.dss = new FFFormatContext { Demuxer = s.Demuxer, Nested = true, iformat = input.p, pb = s.pb, probesize = s.probesize, flags = s.flags, url = s.url, priv_data = input.new_priv!() };
        AVOption.Apply(input.p.options, d.priv_data, opts);
        int ret = input.read_header(d);
        if (ret < 0) { avformat_close_input(ref ctx.dss); return ret; }
        if (d.nb_streams != 1) return -558323010;

        var i = d.streams[0];
        st.codecpar = i.codecpar;
        avpriv_set_pts_info(st, 64, (uint)i.time_base.num, (uint)i.time_base.den);
        (st.start_time, st.duration, st.nb_frames) = (i.start_time, i.duration, i.nb_frames);
        (s.duration, s.bit_rate) = (d.duration, d.bit_rate);
        return av_dict_copy(ref s.metadata, d.metadata, 16);
    }

    private static new int av_read_frame(AVFormatContext s, AVPacket p) => ((FFInputFormat)ff_dss_demuxer()).read_packet(s, p);
    private static int av_seek_frame(AVFormatContext s, int stream, long ts, int flags) => ff_dss_demuxer().read_seek(s, stream, ts, flags);
    private static void avformat_close_input(ref AVFormatContext s)
    {
        if (s is not null) ff_dss_demuxer().read_close(s);
        s = null!;
    }
}

internal static class UnionBytes
{
    /// <summary>The byte view of a union on bytes.</summary>
    public static PU8 U8(this PU8 p) => p;
}
