// Port of libavformat/rawenc.c (LGPL-2.1-or-later).
using FFmpeg.Codec;
using FFmpeg.Util;

namespace FFmpeg.Format;

/// <summary>Raw elementary streams of one codec. H.264 and HEVC from MP4 are converted to Annex B.</summary>
internal sealed class RawEsMuxer(string name, CodecId id) : Muxer
{
    private static readonly (string Name, string Extensions, CodecId Id, bool Audio)[] s_formats =
    [
        ("aptx", "aptx", CodecId.Aptx, true), ("aptx_hd", "aptxhd", CodecId.Aptx_hd, true), ("avs2", "avs,avs2", CodecId.Avs2, false), ("avs3", "avs3", CodecId.Avs3, false),
        ("cavsvideo", "cavs", CodecId.Cavs, false), ("codec2raw", "", CodecId.Codec2, true), ("dfpwm", "dfpwm", CodecId.Dfpwm, true), ("dirac", "drc,vc2", CodecId.Dirac, false),
        ("dts", "dts", CodecId.Dts, true), ("g723_1", "tco,rco", CodecId.G723_1, true), ("gsm", "gsm", CodecId.Gsm, true), ("h261", "h261", CodecId.H261, false),
        ("h264", "h264,264", CodecId.H264, false), ("hevc", "hevc,h265,265", CodecId.Hevc, false), ("mlp", "mlp", CodecId.Mlp, true), ("mp2", "mp2,m2a,mpa", CodecId.Mp2, true),
        ("sbc", "sbc,msbc", CodecId.Sbc, true), ("truehd", "thd", CodecId.Truehd, true), ("vc1", "vc1", CodecId.Vc1, false),
        ("apv", "apv", CodecId.Apv, false), ("adx", "adx", CodecId.Adpcm_adx, true), ("evc", "evc", CodecId.Evc, false), ("lcevc", "lcevc", CodecId.Lcevc, false), ("obu", "obu", CodecId.Av1, false), ("vvc", "vvc,h266,266", CodecId.Vvc, false),
    ];

    public static void Register()
    {
        foreach (var (name, extensions, id, audio) in s_formats)
            FormatRegistry.Add(new MuxerInfo(name, extensions, audio ? CodecId.None : id, audio ? id : CodecId.None, () => new RawEsMuxer(name, id)));
    }

    public override PacketFilter? CheckBitstream(MediaStream st, Packet pkt, out bool done)
    {
        done = true;
        var d = pkt.Data;
        if (id is not (CodecId.H264 or CodecId.Hevc) || d is not [_, _, _, _, _, ..] or [0, 0, 1, ..] or [0, 0, 0, 1, ..]) return null;
        return id == CodecId.H264 ? new H264ToAnnexBFilter(st.Par) : new HevcToAnnexBFilter(st.Par);
    }

    public override void WriteHeader()
    {
        if (Streams.Count != 1 || Streams[0].Par.CodecId != id) throw FFmpegException.InvalidArgument($"{name} muxer supports only one stream, of codec {CodecDescriptors.GetName(id)}");
    }

    public override void WritePacket(Packet p)
    {
        var d = p.Data;
        if (id is CodecId.Vvc or CodecId.Lcevc && d is [_, _, _, _, _, ..] and not [0, 0, 1, ..] and not [0, 0, 0, 1, ..]) throw FFmpegException.NotSupported($"{name}: conversion to a stream with start codes");
        if (id == CodecId.Av1 && !d.IsEmpty && (d[0] >> 3 & 15) != 2) IO.Write([0x12, 0]); // av1_metadata=td=insert
        if (id == CodecId.Apv) IO.WriteU32BE((uint)d.Length);
        IO.Write(d);
    }

    public override void WriteTrailer()
    {
        if (id != CodecId.Adpcm_adx || !IO.CanSeek) return;
        long end = IO.Position, samples = (long)((ulong)(end - 36) / (ulong)Streams[0].Par.ChannelLayout.Channels / 18 * 32);
        if ((ulong)samples > uint.MaxValue) return;
        IO.Seek(12);
        IO.WriteU32BE((uint)samples);
        IO.Seek(end);
    }
}
