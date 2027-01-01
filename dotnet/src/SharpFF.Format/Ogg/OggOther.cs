// Ports of libavformat/ogg/demuxer/{skeleton,speex,ogm}.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Globalization;
using SharpFF.Codec;
using SharpFF.Format.Riff;
using SharpFF.Util;

namespace SharpFF.Format.Ogg;

internal sealed class OggSkeleton : OggMapping
{
    public override ReadOnlySpan<byte> Magic => "fishead\0"u8;

    public override bool Header(OggDemuxer d, int idx, OggStream os)
    {
        var st = d.Streams[idx];
        var p = os.Packet;
        st.Par.CodecType = MediaType.Data;
        if ((os.Flags & OggStream.FlagEos) != 0 && p.IsEmpty) return true;
        if (p.Length < 8) throw new SharpFFException(ErrorCode.Failed, "short skeleton packet");
        if (p.StartsWith("fishead\0"u8))
        {
            if (p.Length < 64 || BinaryPrimitives.ReadUInt16LittleEndian(p[8..]) is not (3 or 4)) throw new SharpFFException(ErrorCode.Failed, "Unknown skeleton version");
            // The overall start time: the skeleton stream itself is timeless, but the generic layer would assume 0
            long num = BinaryPrimitives.ReadInt64LittleEndian(p[12..]), den = BinaryPrimitives.ReadInt64LittleEndian(p[20..]);
            if (den > 0 && num > 0)
            {
                var r = Rational.Reduce(num, den);
                OggDemuxer.SetPts(st, 1, (uint)r.Den);
                os.LastPts = st.StartTime = r.Num;
            }
        }
        else if (p.StartsWith("fisbone\0"u8))
        {
            if (p.Length < 52) throw new SharpFFException(ErrorCode.Failed, "short fisbone");
            int target = d.FindStream(BinaryPrimitives.ReadUInt32LittleEndian(p[12..]));
            long start = BinaryPrimitives.ReadInt64LittleEndian(p[36..]);
            if (target < 0) Log.Warn("Serial number in fisbone doesn't match any stream");
            else if (d.OggStreamAt(target) is var t && t.StartGranule != OggStream.NoGranule) Log.Warn("Multiple fisbone for the same stream");
            else t.StartGranule = start;
        }
        return true;
    }
}

internal sealed class OggSpeex : OggMapping
{
    private sealed class Priv
    {
        public int PacketSize, FinalDuration, Seq;
    }

    public override ReadOnlySpan<byte> Magic => "Speex   "u8;
    public override int HeaderCount => 2;

    public override bool Header(OggDemuxer d, int idx, OggStream os)
    {
        var st = d.Streams[idx];
        var priv = (Priv)(os.Private ??= new Priv());
        var p = os.Packet;
        if (priv.Seq > 1) return false;
        if (priv.Seq == 0)
        {
            (st.Par.CodecType, st.Par.CodecId) = (MediaType.Audio, CodecId.Speex);
            if (p.Length < 68) throw SharpFFException.InvalidData("speex packet too small");
            int rate = BinaryPrimitives.ReadInt32LittleEndian(p[36..]), channels = BinaryPrimitives.ReadInt32LittleEndian(p[48..]);
            int size = BinaryPrimitives.ReadInt32LittleEndian(p[56..]), frames = BinaryPrimitives.ReadInt32LittleEndian(p[64..]);
            if (rate <= 0 || channels is < 1 or > 2) throw SharpFFException.InvalidData("Invalid speex sample rate or channel count");
            if (size < 0 || frames < 0 || size * (long)Math.Max(frames, 1) > int.MaxValue / 256) throw SharpFFException.InvalidData("invalid packet_size, frames_per_packet");
            (st.Par.SampleRate, st.Par.ChannelLayout) = (rate, ChannelLayout.Default(channels));
            priv.PacketSize = frames != 0 ? size * frames : size;
            st.Par.ExtraData = p.ToArray();
            OggDemuxer.SetPts(st, 1, (uint)rate);
        }
        else d.ReadComments(st, p);
        priv.Seq++;
        return true;
    }

    public override bool Packet(OggDemuxer d, int idx, OggStream os)
    {
        var priv = os.State<Priv>();
        bool eos = (os.Flags & OggStream.FlagEos) != 0;
        int packets = 0;
        for (int i = 0; i < os.SegCount; i++) if (os.Segments[i] < 255) packets++;
        // The first packet of the final page is the only place where the next-to-last granule position is known
        if (eos && os.LastPts != FFConst.NoPts && os.Granule != 0) priv.FinalDuration = unchecked((int)(os.Granule - os.LastPts - priv.PacketSize * (packets - 1)));
        if (os.LastPts == 0 && os.Granule != 0) os.LastPts = os.LastDts = unchecked(os.Granule - priv.PacketSize * packets);
        os.PDuration = (uint)(eos && os.SegPos == os.SegCount && priv.FinalDuration != 0 ? priv.FinalDuration : priv.PacketSize);
        return false;
    }
}

internal abstract class OgmBase : OggMapping
{
    public override bool GranuleIsStart => true;
    public override int HeaderCount => 2;

    /// <summary>bytestream2: reads past the end return 0.</summary>
    private ref struct Reader(ReadOnlySpan<byte> d)
    {
        private readonly ReadOnlySpan<byte> _d = d;
        private int _p;
        public readonly int Left => _d.Length - _p;
        public readonly int Peek => _p < _d.Length ? _d[_p] : 0;
        public readonly ReadOnlySpan<byte> Rest => _d[_p..];
        public void Skip(int n) => _p += Math.Min(n, Left);
        public ulong Read(int n)
        {
            ulong v = 0;
            if (Left < n)
            {
                _p = _d.Length;
                return 0;
            }
            for (int i = 0; i < n; i++) v |= (ulong)_d[_p++] << (8 * i);
            return v;
        }
    }

    public override bool Header(OggDemuxer d, int idx, OggStream os)
    {
        var st = d.Streams[idx];
        var p = new Reader(os.Packet);
        if ((p.Peek & 1) == 0) return false;
        if (p.Peek == 3)
        {
            p.Skip(7);
            if (p.Left > 1) d.ReadComments(st, p.Rest[..^1]);
            return true;
        }
        if (p.Peek != 1) return true;
        p.Skip(1);
        switch (p.Peek)
        {
            case 'v':
                p.Skip(8);
                uint tag = (uint)p.Read(4);
                (st.Par.CodecType, st.Par.CodecId, st.Par.CodecTag) = (MediaType.Video, RiffTags.GetId(RiffTags.Video, tag), tag);
                if (st.Par.CodecId == CodecId.Mpeg4) st.NeedParsing = ParseMode.Headers;
                break;
            case 't':
                (st.Par.CodecType, st.Par.CodecId) = (MediaType.Subtitle, CodecId.Text);
                p.Skip(12);
                break;
            default:
                st.Par.CodecType = MediaType.Audio;
                p.Skip(8);
                int cid = 0; // strtol(acid, NULL, 16)
                foreach (byte b in p.Rest[..Math.Min(4, p.Left)])
                {
                    if (!int.TryParse([(char)b], NumberStyles.AllowHexSpecifier, null, out int v)) break;
                    cid = cid << 4 | v;
                }
                p.Skip(4);
                st.Par.CodecId = RiffTags.GetId(RiffTags.Audio, (uint)cid);
                if (st.Par.CodecId != CodecId.Aac) st.NeedParsing = ParseMode.Full; // the parser breaks AAC in Ogg
                break;
        }
        uint size = Math.Min((uint)p.Read(4), (uint)os.PSize);
        ulong unit = p.Read(8), spu = p.Read(8);
        if (unit == 0 || spu == 0) throw SharpFFException.InvalidData("Invalid timing values.");
        p.Skip(12); // default_len, buffersize, bits_per_sample
        if (st.Par.CodecType == MediaType.Video)
        {
            (st.Par.Width, st.Par.Height) = ((int)p.Read(4), (int)p.Read(4));
            OggDemuxer.SetPts(st, unchecked((uint)unit), unchecked((uint)(spu * 10000000)));
        }
        else
        {
            st.Par.ChannelLayout = ChannelLayout.Unspecified((int)p.Read(2));
            p.Skip(2);
            st.Par.BitRate = unchecked((uint)p.Read(4) * 8);
            st.Par.SampleRate = unchecked((int)(spu * 10000000 / unit));
            OggDemuxer.SetPts(st, 1, (uint)st.Par.SampleRate);
            if (size >= 56 && st.Par.CodecId == CodecId.Aac)
            {
                p.Skip(4);
                size -= 4;
            }
            if (size > 52)
            {
                size -= 52;
                if (p.Left < size) throw SharpFFException.InvalidData("truncated OGM header");
                st.Par.ExtraData = p.Rest[..(int)size].ToArray();
            }
        }
        OggDemuxer.ParametersChanged(st);
        return true;
    }

    public override bool Packet(OggDemuxer d, int idx, OggStream os)
    {
        var p = os.At();
        int flags = p[0], lb = (flags & 2) << 1 | flags >> 6;
        if ((flags & 8) != 0) os.PFlags |= PacketFlags.Key;
        if (os.PSize < lb + 1) throw SharpFFException.InvalidData("short OGM packet");
        // A video packet without length bytes holds one frame
        if (lb == 0 && d.Streams[idx].Par.CodecType == MediaType.Video) os.PDuration = 1;
        for (int i = 0; i < lb; i++) os.PDuration += i < 4 ? (uint)p[i + 1] << (8 * i) : 0;
        os.PStart += lb + 1;
        os.PSize -= lb + 1;
        return false;
    }
}

internal sealed class OgmVideo : OgmBase
{
    public override ReadOnlySpan<byte> Magic => "\u0001video"u8;
}

internal sealed class OgmAudio : OgmBase
{
    public override ReadOnlySpan<byte> Magic => "\u0001audio"u8;
}

internal sealed class OgmText : OgmBase
{
    public override ReadOnlySpan<byte> Magic => "\u0001text"u8;
}

internal sealed class OgmOld : OgmBase
{
    public override ReadOnlySpan<byte> Magic => "\u0001Direct Show Samples embedded in Ogg"u8;
    public override int HeaderCount => 1;

    public override bool Header(OggDemuxer d, int idx, OggStream os)
    {
        var st = d.Streams[idx];
        var p = os.Packet;
        int first = os.At()[0];
        if ((first & 1) == 0) return false;
        if (first != 1) return true;
        if (p.Length < 100) throw SharpFFException.InvalidData("short OGM header");
        uint t = BinaryPrimitives.ReadUInt32LittleEndian(p[96..]);
        if (t == 0x05589f80)
        {
            if (p.Length < 184) throw SharpFFException.InvalidData("short OGM header");
            (st.Par.CodecType, st.Par.CodecId) = (MediaType.Video, RiffTags.GetId(RiffTags.Video, BinaryPrimitives.ReadUInt32LittleEndian(p[68..])));
            OggDemuxer.SetPts(st, BinaryPrimitives.ReadUInt32LittleEndian(p[164..]), 10000000);
            (st.Par.Width, st.Par.Height) = (BinaryPrimitives.ReadInt32LittleEndian(p[176..]), BinaryPrimitives.ReadInt32LittleEndian(p[180..]));
        }
        else if (t == 0x05589f81)
        {
            if (p.Length < 136) throw SharpFFException.InvalidData("short OGM header");
            (st.Par.CodecType, st.Par.CodecId) = (MediaType.Audio, RiffTags.GetId(RiffTags.Audio, BinaryPrimitives.ReadUInt16LittleEndian(p[124..])));
            st.Par.ChannelLayout = ChannelLayout.Unspecified(BinaryPrimitives.ReadUInt16LittleEndian(p[126..]));
            st.Par.SampleRate = BinaryPrimitives.ReadInt32LittleEndian(p[128..]);
            st.Par.BitRate = unchecked(BinaryPrimitives.ReadUInt32LittleEndian(p[132..]) * 8);
        }
        return true;
    }
}
