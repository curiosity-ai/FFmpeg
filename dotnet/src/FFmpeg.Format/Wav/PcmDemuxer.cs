// Port of libavformat/pcm.c and pcmdec.c (LGPL-2.1-or-later).
using FFmpeg.Codec;
using FFmpeg.Codec.Pcm;
using FFmpeg.Util;

namespace FFmpeg.Format.Wav;

/// <summary>Shared behaviour of the single stream, constant bit rate demuxers (WAV, AIFF, AU, CAF, raw PCM).</summary>
public abstract class PcmDemuxerBase : Demuxer
{
    private bool? _stamp;
    private long _next;
    /// <summary>File offset of the first sample byte (FFFormatContext.data_offset).</summary>
    protected long DataOffset { get; set; }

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
        if (pkt.Size < size && !allowPartial) pkt.Flags |= PacketFlags.Corrupt;
        pkt.StreamIndex = 0;
        Stamp(pkt);
        return true;
    }

    /// <summary>
    /// The timestamps compute_pkt_fields derives for streams without parser: counted from 0 with the duration implied by the packet size.
    /// </summary>
    protected void Stamp(Packet pkt)
    {
        var st = Streams[0];
        _stamp ??= st.NeedParsing == ParseMode.None || ParserRegistry.Create(st.Par.CodecId) is null;
        if (_stamp == false) return;
        if (pkt.Duration == 0)
        {
            int n = AudioUtil.FrameDuration(st.Par, pkt.Size);
            if (n > 0) pkt.Duration = st.TimeBase == new Rational(1, st.Par.SampleRate) ? n : MathUtil.RescaleRnd(n, st.TimeBase.Den, (long)st.TimeBase.Num * st.Par.SampleRate, Rounding.Down);
        }
        pkt.Flags |= PacketFlags.Key;
        if (pkt.Duration <= 0) return;
        pkt.Pts = pkt.Dts = _next;
        _next += pkt.Duration;
    }

    /// <summary>Resets the running timestamp after a seek (cur_dts).</summary>
    protected void SetPosition(long ts) => _next = ts;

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
        SetPosition(MathUtil.Rescale(pos, st.TimeBase.Den, rate * st.TimeBase.Num));
        IO.Seek(pos + DataOffset);
        return true;
    }
}

/// <summary>Raw PCM: "-f s16le -ar 44100 -ch_layout stereo".</summary>
public sealed class RawPcmDemuxer(CodecId id, int defaultRate = 44100) : PcmDemuxerBase
{
    private int _size;

    public override void ReadHeader()
    {
        var par = NewStream().Par;
        par.CodecType = MediaType.Audio;
        par.CodecId = id;
        par.SampleRate = Options.GetInt("sample_rate", defaultRate);
        par.ChannelLayout = ChannelLayout.Mono;
        if (Options.TryGetValue("ch_layout", out var s) || Options.TryGetValue("channel_layout", out s))
        {
            if (!ChannelLayout.TryParse(s, out par.ChannelLayout)) throw FFmpegException.InvalidArgument($"invalid channel layout '{s}'");
        }
        else if (Options.TryGetValue("channels", out s)) par.ChannelLayout = ChannelLayout.Unspecified(int.Parse(s));
        if (par.SampleRate <= 0 || par.ChannelLayout.Channels <= 0) throw FFmpegException.InvalidArgument("invalid sample rate or channel count");
        par.BitsPerCodedSample = AudioUtil.BitsPerSample(id);
        par.BlockAlign = par.BitsPerCodedSample * par.ChannelLayout.Channels / 8;
        Streams[0].SetTimeBase(1, par.SampleRate);
        _size = DefaultPacketSize(par);
        DataOffset = IO.Position;
    }

    public override bool ReadPacket(Packet pkt) => ReadChunk(pkt, _size, true);
}
