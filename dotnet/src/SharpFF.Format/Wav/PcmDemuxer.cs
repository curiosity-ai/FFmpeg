// Port of libavformat/pcm.c and pcmdec.c (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Codec.Pcm;
using SharpFF.Util;

namespace SharpFF.Format.Wav;

/// <summary>Shared behaviour of the single stream, constant bit rate demuxers (WAV, AIFF, AU, CAF, raw PCM).</summary>
public abstract class PcmDemuxerBase : Demuxer
{

    /// <summary>ff_pcm_default_packet_size; -1 when block_align is not known.</summary>
    protected static int DefaultPacketSize(CodecParameters par)
    {
        if (par.BlockAlign <= 0) return -1;
        int max = int.MaxValue / par.BlockAlign, bits = AudioUtil.BitsPerSample(par.CodecId), n;
        long bitrate = par.BitRate;
        if (bits > 0 && par.SampleRate > 0 && par.ChannelLayout.Channels > 0 && (long)par.SampleRate * par.ChannelLayout.Channels < long.MaxValue / bits)
            bitrate = bits * (long)par.SampleRate * par.ChannelLayout.Channels;
        if (bitrate > 0) n = 1 << MathUtil.Log2((uint)Math.Clamp(bitrate / 8 / 10 / par.BlockAlign, 1, max));
        else n = Math.Clamp(4096 / par.BlockAlign, 1, max);
        return par.BlockAlign * n;
    }

    /// <summary>av_get_packet for stream 0: a short read marks the packet corrupt.</summary>
    protected bool ReadChunk(Packet pkt, int size, bool allowPartial = false)
    {
        if (!IO.ReadPacket(pkt, size)) return false;
        if (allowPartial) pkt.Flags &= ~PacketFlags.Corrupt;
        pkt.StreamIndex = 0;
        return true;
    }

    /// <summary>ff_pcm_read_seek.</summary>
    public override bool Seek(int streamIndex, long ts, SeekFlags flags)
    {
        var st = Streams[0];
        int ba = st.Par.BlockAlign != 0 ? st.Par.BlockAlign : AudioUtil.BitsPerSample(st.Par.CodecId) * st.Par.ChannelLayout.Channels >> 3;
        long rate = st.Par.BitRate != 0 ? st.Par.BitRate >> 3 : ba * (long)st.Par.SampleRate;
        if (ba <= 0 || rate <= 0 || Math.Max(ts, st.TimeBase.Num) > long.MaxValue / rate) return false;
        ts = Math.Max(ts, 0);
        long pos = MathUtil.RescaleRnd(ts * rate, st.TimeBase.Num, st.TimeBase.Den * (long)ba, (flags & SeekFlags.Backward) != 0 ? Rounding.Down : Rounding.Up);
        if (pos > (long.MaxValue - Math.Max(DataOffset, 0)) / ba) return false;
        pos *= ba;
        UpdateCurDts(st, MathUtil.Rescale(pos, st.TimeBase.Den, rate * st.TimeBase.Num));
        if (IO.SeekWouldFail(pos + DataOffset)) return false;
        IO.Seek(pos + DataOffset);
        return true;
    }
}

/// <summary>Raw PCM: "-f s16le -ar 44100 -ch_layout stereo".</summary>
public sealed class RawPcmDemuxer(CodecId id, int defaultRate = 44100) : PcmDemuxerBase
{
    /// <summary>pcmdec.c; sln alone has no AVFMT_NOTIMESTAMPS.</summary>
    public override DemuxerFlags Flags => defaultRate == 8000 ? DemuxerFlags.GenericIndex : DemuxerFlags.GenericIndex | DemuxerFlags.NoTimestamps;

    private int _size;

    public override void ReadHeader()
    {
        var par = NewStream().Par;
        par.CodecType = MediaType.Audio;
        par.CodecId = id;
        par.SampleRate = Options.GetInt("sample_rate", defaultRate, 0, int.MaxValue);
        par.ChannelLayout = ChannelLayout.Mono;
        if (Options.TryGetValue("ch_layout", out var s) || Options.TryGetValue("channel_layout", out s))
        {
            if (!ChannelLayout.TryParse(s, out par.ChannelLayout)) throw SharpFFException.InvalidArgument($"invalid channel layout '{s}'");
        }
        else if (Options.TryGetValue("channels", out s)) par.ChannelLayout = ChannelLayout.Unspecified(int.Parse(s));
        if (par.SampleRate <= 0 || par.ChannelLayout.Channels <= 0) throw SharpFFException.InvalidArgument("invalid sample rate or channel count");
        par.BitsPerCodedSample = AudioUtil.BitsPerSample(id);
        par.BlockAlign = par.BitsPerCodedSample * par.ChannelLayout.Channels / 8;
        Streams[0].SetTimeBase(1, par.SampleRate);
        _size = DefaultPacketSize(par);
        DataOffset = IO.Position;
    }

    public override bool ReadPacket(Packet pkt) => ReadChunk(pkt, _size, true);
}

/// <summary>Raw G.722 (g722.c) and G.726 (g726.c, options code_size and sample_rate).</summary>
public sealed class RawG72xDemuxer(CodecId id) : Demuxer
{
    private bool IsG722 => id == CodecId.Adpcm_g722;
    public override DemuxerFlags Flags => IsG722 ? DemuxerFlags.GenericIndex : 0;

    public override void ReadHeader()
    {
        var st = NewStream();
        var par = st.Par;
        (par.CodecType, par.CodecId) = (MediaType.Audio, id);
        if (IsG722)
        {
            (par.SampleRate, par.BitsPerCodedSample, par.ChannelLayout) = (16000, 4, ChannelLayout.Mono);
            st.SetTimeBase(1, 16000);
            return;
        }
        int size = Options.GetInt("code_size", 4, 2, 5);
        if (size is < 2 or > 5) throw SharpFFException.InvalidArgument("code_size must be 2 to 5");
        (par.SampleRate, par.BitsPerCodedSample, par.BitRate, par.ChannelLayout) = (Options.GetInt("sample_rate", 8000, 0, int.MaxValue), size, size * 8000, ChannelLayout.Unspecified(1));
    }

    public override bool ReadPacket(Packet pkt)
    {
        if (!IO.ReadPacket(pkt, IsG722 ? Options.GetInt("raw_packet_size", 1024, 1, int.MaxValue) : 1020)) return false;
        if (IsG722) pkt.Flags &= ~PacketFlags.Corrupt;
        pkt.StreamIndex = 0;
        return true;
    }
}
