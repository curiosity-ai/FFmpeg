// Port of libavformat/gxfenc.c (LGPL-2.1-or-later).
using System.Globalization;
using System.Text;
using SharpFF.Codec;
using SharpFF.Format.Core;
using SharpFF.Format.Mux;
using SharpFF.Util;

namespace SharpFF.Format.Mxf;

internal sealed class GxfMuxer : Muxer
{
    private const int SamplesPerPacket = 32768, AudioPacketSize = 65536;

    private sealed class Track
    {
        public long Packets;
        public uint Type, SampleSize, SampleRate;
        public int MediaType, MediaInfo, RateIndex, LinesIndex, Fields, I, P, B, PPerGop, BPerP, FirstGopClosed, Order;
    }

    private Track[] _t = [];
    private readonly Track _tcTrack = new();
    private uint _fields, _umfTrackOffset, _umfMediaOffset, _umfLength, _flags;
    private int _audioTracks, _mpegTracks, _umfTrackSize, _umfMediaSize, _packets;
    private long _umfStart, _size;
    private Rational _tb = new(0, 0);
    private readonly List<uint> _flt = [];
    private readonly List<long> _maps = [];
    private int _hh, _mm, _ss, _ff, _drop;
    private Queue2? _queue;

    public override bool TsNegative => false;
    public override PacketInterleaver? Interleaver => _queue;

    private static SharpFFException Arg(string s) => SharpFFException.InvalidArgument(s);

    public override void WriteHeader()
    {
        if (!IO.CanSeek) throw SharpFFException.NotSupported("gxf muxer does not support streamed output");
        _flags = 0x00080000;
        Track? video = null;
        string? tc = Meta.Get(Metadata, "timecode");
        var count = new int[256];
        _t = new Track[Streams.Count];
        int info = 0;
        for (int i = 0; i < _t.Length; i++)
        {
            var (st, t) = (Streams[i], _t[i] = new Track());
            var par = st.Par;
            t.MediaType = par.CodecId switch
            {
                CodecId.Mjpeg => 3, CodecId.Pcm_s24le => 9, CodecId.Pcm_s16le => 10, CodecId.Mpeg2video => 11, CodecId.Dvvideo => 13, CodecId.Ac3 => 17, CodecId.Mpeg1video => 22, _ => 0,
            };
            if (par.CodecType == SharpFF.Util.MediaType.Audio)
            {
                if (par.CodecId != CodecId.Pcm_s16le) throw Arg("only 16 BIT PCM LE allowed for now");
                if (par.SampleRate != 48000) throw Arg("only 48000hz sampling rate is allowed");
                if (par.ChannelLayout.Channels != 1) throw Arg("only mono tracks are allowed");
                (t.Type, t.SampleRate, t.SampleSize, t.RateIndex, t.LinesIndex, t.Fields) = (2, 48000, 16, -2, -2, -2);
                st.SetTimeBase(1, 48000);
                _audioTracks++;
                _flags |= 0x04000000;
                info = 'A';
            }
            else if (par.CodecType == SharpFF.Util.MediaType.Video)
            {
                if (i != 0) throw Arg("video stream must be the first track");
                if (par.Height is 480 or 512) (t.RateIndex, t.SampleRate, _flags, _tb) = (5, 60, _flags | 0x80, new(1001, 60000));
                else if (par.Height is 576 or 608)
                {
                    (t.RateIndex, t.SampleRate, _flags, _tb) = (6, 50, _flags | 0x40, new(1, 50));
                    t.MediaType++;
                }
                else throw Arg("unsupported video resolution, gxf muxer only accepts PAL or NTSC resolutions currently");
                tc ??= Meta.Get(st.Metadata, "timecode");
                st.SetTimeBase(_tb.Num, _tb.Den);
                (t.LinesIndex, t.SampleSize, t.Fields) = (par.Height < 576 ? 1 : 2, (uint)par.BitRate, 2);
                video = t;
                switch (par.CodecId)
                {
                    case CodecId.Mjpeg: (t.Type, _flags, info) = (1, _flags | 0x4000, 'J'); break;
                    case CodecId.Mpeg1video: (t.Type, info) = (9, 'L'); _mpegTracks++; break;
                    case CodecId.Mpeg2video: (t.FirstGopClosed, t.Type, _flags, info) = (-1, 4, _flags | 0x8000, 'M'); _mpegTracks++; break;
                    case CodecId.Dvvideo when par.PixelFormat == PixelFormat.Yuv422p:
                        t.MediaType += 2;
                        (t.Type, _flags, info) = (6, _flags | 0x2000, 'E');
                        break;
                    case CodecId.Dvvideo: (t.Type, _flags, info) = (5, _flags | 0x1000, 'D'); break;
                    default: throw new SharpFFException(ErrorCode.Failed, "video codec not supported");
                }
            }
            t.MediaInfo = info << 8 | '0' + count[info]++;
            t.Order = _t.Length - i;
        }
        if (video is not null)
        {
            if (tc is not null) ParseTimecode(tc);
            _tcTrack.MediaType = video.SampleRate == 60 ? 7 : 8;
            (_tcTrack.SampleRate, _tcTrack.MediaInfo, _tcTrack.Type) = (video.SampleRate, 'T' << 8 | '0', 3);
            (_tcTrack.RateIndex, _tcTrack.LinesIndex, _tcTrack.SampleSize, _tcTrack.Fields) = (video.RateIndex, video.LinesIndex, 16, 2);
        }
        _flags |= 0x200000;
        _queue = new(this);
        _maps.Add(IO.Position);
        WriteMap();
        WriteFlt();
        WriteUmf();
        _packets = 3;
    }

    private void ParseTimecode(string s)
    {
        if (SmpteTimecode.Split(s) is not var (h, m, sec, sep, f)) throw Arg("unable to parse timecode, syntax: hh:mm:ss[:;.]ff");
        if ((uint)h > 31 || (uint)m > 255 || (uint)sec > 255 || (uint)f > 127) throw Arg("timecode out of range");
        (_hh, _mm, _ss, _ff, _drop) = (h, m, sec, f * 2, sep != ':' ? 1 : 0);
    }

    public override PacketFilter? CheckBitstream(MediaStream st, Packet pkt, out bool done)
    {
        done = true;
        return st.Par.CodecType == SharpFF.Util.MediaType.Audio ? new PcmRechunkFilter(st.Par, st.TimeBase, SamplesPerPacket) : null;
    }

    private uint Timecode(uint h, uint m, uint s, uint f) => (uint)_drop << 29 | h << 24 | m << 16 | s << 8 | f;
    private uint TimecodeIn => Timecode((uint)_hh, (uint)_mm, (uint)_ss, (uint)_ff);

    private long Begin(GxfPacket type)
    {
        long pos = IO.Position;
        IO.WriteU32BE(0);
        IO.WriteByte(1);
        IO.WriteByte((byte)type);
        IO.WriteU64BE(0);
        IO.WriteU16BE(0xE1E2);
        return pos;
    }

    private void End(long pos)
    {
        int size = (int)(IO.Position - pos);
        IO.Fill(0, -size & 3);
        long end = IO.Position;
        IO.Seek(pos + 6);
        IO.WriteU32BE((uint)(end - pos));
        IO.Seek(end);
    }

    private void PatchSize(long pos)
    {
        long end = IO.Position;
        IO.Seek(pos);
        IO.WriteU16BE((ushort)(end - pos - 2));
        IO.Seek(end);
    }

    private void Tag(int tag, uint v)
    {
        IO.WriteByte((byte)tag);
        IO.WriteByte(4);
        IO.WriteU32BE(v);
    }

    private void WriteMpegAuxiliary(MediaStream st, Track t)
    {
        if (t.I != 0)
        {
            t.PPerGop = Math.Min((t.P + t.I - 1) / t.I, 9);
            if (t.P != 0) t.BPerP = (t.B + t.P - 1) / t.P;
            t.BPerP = Math.Min(t.BPerP, 9);
        }
        var par = st.Par;
        int line = par.Height switch { 512 or 608 => 7, 480 => 20, _ => 23 };
        string s = string.Create(CultureInfo.InvariantCulture, $"Ver 1\nBr {(double)(float)par.BitRate:F6}\nIpg 1\nPpi {t.PPerGop}\nBpiop {t.BPerP}\nPix 0\nCf {(par.PixelFormat == PixelFormat.Yuv422p ? 2 : 1)}\nCg {(t.FirstGopClosed == 1 ? 1 : 0)}\nSl {line}\nnl16 {(par.Height + 15) / 16}\nVi 1\nf1 1\n");
        IO.WriteByte(0x4f);
        IO.WriteByte((byte)(s.Length + 1));
        IO.WriteUtf8(s);
        IO.WriteByte(0);
    }

    private void WriteTrack(Track t, int index)
    {
        IO.WriteByte((byte)(t.MediaType + 0x80));
        IO.WriteByte((byte)(index + 0xC0));
        long pos = IO.Position;
        IO.WriteU16BE(0);
        IO.WriteByte(0x4c);
        IO.WriteByte((byte)("EXT:/PDR/default/ES.".Length + 3));
        IO.WriteUtf8("EXT:/PDR/default/ES.");
        IO.WriteU16BE((ushort)t.MediaInfo);
        IO.WriteByte(0);
        if (t.Type is 4 or 9) WriteMpegAuxiliary(Streams[index], t);
        else
        {
            IO.WriteByte(0x4d);
            IO.WriteByte(8);
            IO.WriteU64LE(t.Type switch { 3 => TimecodeIn, 5 or 6 => 0x40000000u | (Streams[index].Par.PixelFormat == PixelFormat.Yuv420p ? 1u : 0), _ => 0 });
        }
        Tag(0x4e, 0);
        Tag(0x50, (uint)t.RateIndex);
        Tag(0x51, (uint)t.LinesIndex);
        Tag(0x52, (uint)t.Fields);
        PatchSize(pos);
    }

    private void WriteMap()
    {
        long start = Begin(GxfPacket.Map), pos;
        IO.WriteU16BE(0xE0FF);
        pos = IO.Position;
        IO.WriteU16BE(0);
        var name = Encoding.UTF8.GetBytes("EXT:/PDR/default/" + Url[(Url.LastIndexOf('/') + 1)..]);
        IO.WriteByte(0x40);
        IO.WriteByte((byte)(name.Length + 1));
        IO.Write(name);
        IO.WriteByte(0);
        Tag(0x41, 0);
        Tag(0x42, _fields);
        Tag(0x43, 0);
        Tag(0x44, _fields);
        Tag(0x45, (uint)(_size / 1024));
        PatchSize(pos);
        pos = IO.Position;
        IO.WriteU16BE(0);
        for (int i = 0; i < _t.Length; i++) WriteTrack(_t[i], i);
        WriteTrack(_tcTrack, _t.Length);
        PatchSize(pos);
        End(start);
    }

    private void WriteFlt()
    {
        long pos = Begin(GxfPacket.Flt);
        uint per = (_fields + 1) / 1000 + 1, entries = _fields / per, i = 0;
        IO.WriteU32LE(per);
        IO.WriteU32LE(entries);
        if (_flt.Count != 0) for (; i < entries; i++) IO.WriteU32LE(_flt[(int)(i * per >> 1)]);
        if (i < 1000) IO.Fill(0, (1000 - i) * 4);
        End(pos);
    }

    private void WriteUmf()
    {
        long pos = Begin(GxfPacket.Umf);
        IO.WriteByte(3);
        IO.WriteU32BE(_umfLength);
        _umfStart = IO.Position;
        uint tracks = (uint)_t.Length + 1;
        foreach (uint v in (ReadOnlySpan<uint>)[_umfLength, 3, tracks, _umfTrackOffset, (uint)_umfTrackSize, tracks, _umfMediaOffset, (uint)_umfMediaSize, _umfLength, 0, 0, 0]) IO.WriteU32LE(v);
        // material description
        uint tb = _tb.Den == 60000 ? 60u : 50u;
        ulong time = (ulong)((FormatUtil.CreationTime(Metadata) ?? 0) / 1_000_000);
        ulong n = _fields + (ulong)(_hh * (tb * 3600) + _mm * (tb * 60) + _ss * tb + _ff);
        uint tcOut = Timecode((uint)(n / (tb * 3600) % 24), (uint)(n / (tb * 60) % 60), (uint)(n / tb % 60), (uint)(n % tb));
        foreach (uint v in (ReadOnlySpan<uint>)[_flags, _fields, _fields, 0, _fields, TimecodeIn, tcOut]) IO.WriteU32LE(v);
        IO.WriteU64LE(time);
        IO.WriteU64LE(time);
        foreach (int v in (ReadOnlySpan<int>)[0, 0, _audioTracks, 1, 0, _mpegTracks]) IO.WriteU16LE((ushort)v);
        // tracks
        long start = IO.Position;
        _umfTrackOffset = (uint)(start - _umfStart);
        for (int i = 0; i <= _t.Length; i++)
        {
            IO.WriteU16LE((ushort)(i < _t.Length ? _t[i] : _tcTrack).MediaInfo);
            IO.WriteU16LE(1);
        }
        _umfTrackSize = (ushort)(IO.Position - start);
        // media
        start = IO.Position;
        _umfMediaOffset = (uint)(start - _umfStart);
        for (int i = 0; i <= _t.Length; i++) WriteMedia(i < _t.Length ? Streams[i].Par : null, i < _t.Length ? _t[i] : _tcTrack);
        _umfMediaSize = (ushort)(IO.Position - start);
        _umfLength = (uint)(IO.Position - _umfStart);
        End(pos);
    }

    private void WriteMedia(CodecParameters? par, Track t)
    {
        long start = IO.Position;
        IO.WriteU16LE(0);
        IO.WriteU16LE((ushort)t.MediaInfo);
        IO.WriteU32LE(0);
        IO.WriteU32LE(_fields);
        IO.WriteU64LE(0);
        IO.WriteU32LE(_fields);
        IO.WriteUtf8("EXT:/PDR/default/ES.");
        IO.WriteU16BE((ushort)t.MediaInfo);
        IO.Fill(0, 88 - 22);
        IO.WriteU32LE(t.Type);
        IO.WriteU32LE(t.SampleRate);
        IO.WriteU32LE(t.SampleSize);
        IO.WriteU32LE(0);
        switch (par?.CodecId)
        {
            case null:
                IO.WriteU32LE((uint)_drop);
                IO.Fill(0, 28);
                break;
            case CodecId.Mpeg1video or CodecId.Mpeg2video:
                foreach (int v in (ReadOnlySpan<int>)[par.PixelFormat == PixelFormat.Yuv422p ? 2 : 1, t.FirstGopClosed == 1 ? 1 : 0, 3, 1, t.PPerGop, t.BPerP, par.CodecId == CodecId.Mpeg2video ? 2 : 1, 0]) IO.WriteU32LE((uint)v);
                break;
            case CodecId.Pcm_s16le:
                IO.WriteU64LE(BitConverter.DoubleToUInt64Bits(1));
                IO.WriteU64LE(BitConverter.DoubleToUInt64Bits(1));
                IO.Fill(0, 16);
                break;
            case CodecId.Dvvideo:
                IO.WriteU32LE(par.PixelFormat == PixelFormat.Yuv420p ? 0x20u : 0);
                IO.Fill(0, 28);
                break;
        }
        long end = IO.Position;
        IO.Seek(start);
        IO.WriteU16LE((ushort)(end - start));
        IO.Seek(end);
    }

    /// <summary>The coding type of an MPEG-2 picture.</summary>
    private static int ParseMpeg(Track t, ReadOnlySpan<byte> d)
    {
        int size = d.Length, i = Math.Max(size - 4, 0), p = size > 4 ? d[..(size - 4)].IndexOf("\0\0\x01\0"u8) : -1;
        if (p >= 0) i = p + 4;
        if (t.FirstGopClosed == -1 && d[..i].IndexOf((ReadOnlySpan<byte>)[0, 0, 1, 0xb8]) is >= 0 and var g) t.FirstGopClosed = d[g + 7] >> 6 & 1;
        return i + 1 < size ? d[i + 1] >> 3 & 7 : 0;
    }

    public override void WritePacket(Packet pkt)
    {
        var (par, t) = (Streams[pkt.StreamIndex].Par, _t[pkt.StreamIndex]);
        uint start = (uint)(IO.Position / 1024);
        long pos = Begin(GxfPacket.Media);
        bool video = par.CodecType == SharpFF.Util.MediaType.Video;
        int pad = par.CodecId == CodecId.Mpeg2video ? -pkt.Size & 3 : video ? 0 : AudioPacketSize - pkt.Size, size = pkt.Size + pad;
        uint field = video ? _fields : (uint)FieldOf(pkt.Dts);
        IO.WriteByte((byte)t.MediaType);
        IO.WriteByte((byte)pkt.StreamIndex);
        IO.WriteU32BE(field);
        if (!video) IO.WriteU32BE((uint)(size / 2) & 0xFFFF);
        else if (par.CodecId == CodecId.Mpeg2video)
        {
            int type = ParseMpeg(t, pkt.Data);
            IO.WriteByte((byte)(type == 1 ? 0x0d : type == 3 ? 0x0f : 0x0e));
            if (type == 1) t.I++;
            else if (type == 3) t.B++;
            else t.P++;
            IO.WriteU24BE((uint)size);
        }
        else if (par.CodecId == CodecId.Dvvideo) IO.WriteU32BE((uint)(size / 4096) << 24);
        else IO.WriteU32BE((uint)size);
        IO.WriteU32BE(field);
        IO.WriteU16BE(0x100);
        IO.Write(pkt.Data);
        IO.Fill(0, pad);
        if (video)
        {
            _flt.Add(start);
            _fields += 2;
        }
        End(pos);
        if (++_packets != 100) return;
        _maps.Add(IO.Position);
        WriteMap();
        _packets = 0;
    }

    public override void WriteTrailer()
    {
        End(Begin(GxfPacket.Eos));
        long end = IO.Position;
        _size = end < 262144 ? 0 : end; // avio_size() does not see a file that is still in the output buffer
        IO.Seek(0);
        WriteMap();
        WriteFlt();
        WriteUmf();
        for (int i = 1; i < _maps.Count; i++)
        {
            IO.Seek(_maps[i]);
            WriteMap();
        }
        IO.Seek(end);
    }

    private long FieldOf(long dts) => _tb.Num == 0 ? 0 : MathUtil.RescaleRnd(dts, _tb.Den, 48000L * _tb.Num, Rounding.Up);

    /// <summary>gxf_interleave_packet.</summary>
    private sealed class Queue2 : PacketInterleaver
    {
        private readonly GxfMuxer _m;
        private readonly PacketBuffer _b;
        private readonly int _interleaved;

        public Queue2(GxfMuxer m)
        {
            _m = m;
            _interleaved = m.Streams.Count(static s => s.Par.CodecType != SharpFF.Util.MediaType.Attachment);
            _b = new(m._t.Length, (next, cur) => Field(next) is var a && Field(cur) is var b && (a > b || a == b && m._t[next.StreamIndex].Order > m._t[cur.StreamIndex].Order));
        }

        private int Field(Packet p) => _m.Streams[p.StreamIndex].Par.CodecType == SharpFF.Util.MediaType.Audio ? (int)_m.FieldOf(p.Dts) & ~1 : (int)p.Dts;

        public override void Add(Packet pkt)
        {
            var t = _m._t[pkt.StreamIndex];
            pkt.Pts = pkt.Dts = t.Packets++ * (_m.Streams[pkt.StreamIndex].Par.CodecType == SharpFF.Util.MediaType.Video ? 2 : SamplesPerPacket);
            _b.Add(pkt);
        }

        private long Us(Packet p) => MathUtil.RescaleQ(p.Dts, _m.Streams[p.StreamIndex].TimeBase, new(1, 1_000_000));

        public override bool TryGet(Packet pkt, bool flush)
        {
            if (_b.List.First is not { } first) return false;
            if (!flush && _b.StreamsWithPackets != _interleaved)
            {
                if (_m.MaxInterleaveDelta <= 0) return false;
                long delta = long.MinValue, start = Us(first.Value);
                foreach (var l in _b.Last) if (l is not null) delta = Math.Max(delta, Us(l.Value) - start);
                if (delta <= _m.MaxInterleaveDelta) return false;
            }
            int s = first.Value.StreamIndex;
            if (_b.Last[s] == first) _b.Last[s] = null;
            _b.TakeFirst(pkt);
            return true;
        }
    }
}
