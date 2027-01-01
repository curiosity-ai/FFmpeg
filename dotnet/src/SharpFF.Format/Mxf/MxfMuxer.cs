// Port of libavformat/mxfenc.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using SharpFF.Codec;
using SharpFF.Codec.Pcm;
using SharpFF.Format.Core;
using SharpFF.Format.Mux;
using SharpFF.Util;

namespace SharpFF.Format.Mxf;

internal enum MxfKind { Op1a, D10, OpAtom }

internal enum EssenceIndex { None = -1, Mpeg2, Aes3, Wav, D10Video, D10Audio, Dv, Dnxhd, Jpeg2000, H264, S436m, Prores, Ffv1 }

/// <summary>The enum of the C code, whose values are part of the instance identifiers.</summary>
internal enum SetId
{
    None, MaterialPackage, SourcePackage, SourceClip, TimecodeComponent, PulldownComponent, Sequence, MultipleDescriptor, Descriptor, Track, CryptoContext,
    Preface, Identification, ContentStorage, SubDescriptor, IndexTableSegment, EssenceContainerData, EssenceGroup, TaggedValue, TapeDescriptor, AvcSubDescriptor,
    AudioChannelLabel, SoundfieldGroupLabel, GroupOfSoundfieldGroupsLabel, Ffv1SubDescriptor, Jpeg2000SubDescriptor,
}

internal sealed partial class MxfMuxer(MxfKind kind) : Muxer
{
    private const int EditUnitsPerBody = 250, Kag = 512;

    private struct IndexItem
    {
        public long Offset;
        public uint SliceOffset;
        public ushort TemporalRef;
        public byte Flags;
    }

    private sealed class Track
    {
        public long Packets;
        public readonly byte[] ElementKey = new byte[16];
        public EssenceIndex Index = EssenceIndex.None;
        public UInt128 Codec, Container, DescriptorKey;
        public uint Order;
        public bool Interlaced, ClosedGop;
        public int FieldDominance, DisplayF2Offset, SignalStandard, TemporalReordering;
        public Rational Aspect = new(0, 0);
        public int BitRate, SliceOffset, FrameSize, ElementSize, SeqClosedGop, MaxGop, BPictures, LowDelay, Version, Micro, Cid;
        public SetId SubDescriptor;
        public int Primaries = 2, Trc = 2, Space = 2;
        public ColorRange Range;
        public J2kInfo? J2k;
        public PacketFilter? Filter;
    }

    private sealed class J2kInfo
    {
        public byte[] Header = [];
        public int Components, Depth;
        public readonly byte[] ComponentSizes = new byte[12], Layout = new byte[16];
    }

    private Track[] _t = [];
    private long _footer;
    private int _containers;
    private Rational _tb = new(0, 0);
    private bool _written, _cbr, _comments;
    private IndexItem[] _index = [];
    private int _editUnits, _lastIndexed, _lastKey, _unitBytes, _packageRate;
    private ulong _timestamp;
    private readonly List<long> _bodies = [];
    private long _duration = -1, _bodyOffset;
    private Rational _tcRate = new(0, 0);
    private int _tcStart, _tcFps, _tcBase;
    private bool _tcDrop;
    private uint _instance;
    private readonly byte[] _umid = new byte[16];
    private int _channelCount, _signalStandard, _taggedValues, _trackInstance;
    private Queue2? _queue;

    private bool IsD10 => kind == MxfKind.D10;
    private Rational _audioEditRate = new(25, 1);
    private bool IsOpAtom => kind == MxfKind.OpAtom;
    public override bool TsNonStrict => true;
    public override PacketInterleaver? Interleaver => _queue;

    public static void Register()
    {
        FormatRegistry.Add(new MuxerInfo("mxf", "mxf", CodecId.Mpeg2video, CodecId.Pcm_s16le, static () => new MxfMuxer(MxfKind.Op1a), SubtitleCodec: CodecId.Eia_608));
        FormatRegistry.Add(new MuxerInfo("mxf_d10", "", CodecId.Mpeg2video, CodecId.Pcm_s16le, static () => new MxfMuxer(MxfKind.D10)));
        FormatRegistry.Add(new MuxerInfo("mxf_opatom", "mxf", CodecId.Dnxhd, CodecId.Pcm_s16le, static () => new MxfMuxer(MxfKind.OpAtom)));
    }

    /// <summary>"return -1".</summary>
    private static SharpFFException Fail(string s) => new(ErrorCode.Failed, s);
    private static SharpFFException Arg(string s) => SharpFFException.InvalidArgument(s);

    private static EssenceIndex DefaultIndex(CodecId id) => id switch
    {
        CodecId.Mpeg2video => EssenceIndex.Mpeg2,
        CodecId.Pcm_s24le or CodecId.Pcm_s16le => EssenceIndex.Aes3,
        CodecId.Dvvideo => EssenceIndex.Dv,
        CodecId.Dnxhd => EssenceIndex.Dnxhd,
        CodecId.Jpeg2000 => EssenceIndex.Jpeg2000,
        CodecId.H264 => EssenceIndex.H264,
        CodecId.Prores => EssenceIndex.Prores,
        CodecId.Ffv1 => EssenceIndex.Ffv1,
        _ => EssenceIndex.None,
    };

    // ---------------------------------------------------------------- mxf_init

    private void InitTimecode(MediaStream st, Rational tbc)
    {
        if (MxfTables.ContentPackageRate(tbc) == 0)
        {
            string msg = $"Unsupported frame rate {tbc.Den}/{tbc.Num}. Set -strict option to 'unofficial' or lower in order to allow it!";
            if (FormatUtil.Strictness(Options) > -1) throw Arg(msg);
            Log.Warn($"Unofficial frame rate {tbc.Den}/{tbc.Num}.");
        }
        _tcBase = tbc.Num == 0 ? 0 : (tbc.Den + tbc.Num / 2) / tbc.Num;
        var tc = SmpteTimecode.Create(tbc.Invert(), Meta.Get(Metadata, "timecode") ?? Meta.Get(st.Metadata, "timecode"));
        (_tcRate, _tcStart, _tcFps, _tcDrop) = (tbc.Invert(), tc.Start, tc.Fps, tc.Drop);
    }

    public override void WriteHeader()
    {
        _signalStandard = Options.GetValueOrDefault("signal_standard") switch
        {
            "bt601" => 1, "bt1358" => 2, "smpte347m" => 3, "smpte274m" => 4, "smpte296m" => 5, "smpte349m" => 6, "smpte428" => 7,
            _ => Options.GetInt("signal_standard", -1, -1, 7),
        };
        _channelCount = IsD10 ? Options.GetInt("d10_channelcount", -1, -1, 8) : 0;
        _comments = Options.GetBool("store_user_comments", IsD10 ? 0 : 1) != 0 && Metadata.Keys.Any(static k => k.StartsWith("comment_", StringComparison.OrdinalIgnoreCase));
        if (IsOpAtom)
        {
            if (Options.TryGetValue("mxf_audio_edit_rate", out var v)) _audioEditRate = ParseUtils.Ratio(v, int.MaxValue);
            if (_audioEditRate.ToDouble() < 0) throw SharpFFException.OutOfRange($"Value {v} for parameter 'mxf_audio_edit_rate' out of range");
            if (Streams.Count != 1) throw Fail("there must be exactly one stream for mxf opatom");
            var par = Streams[0].Par;
            if (par.CodecId == CodecId.Prores || par.CodecType is not (MediaType.Video or MediaType.Audio)) throw SharpFFException.NotSupported($"mxf opatom with {par.CodecId}");
        }
        var present = new int[12];
        _t = new Track[Streams.Count];
        for (int i = 0; i < _t.Length; i++)
        {
            var (st, t) = (Streams[i], _t[i] = new Track());
            var par = st.Par;
            if ((i == 0) != (par.CodecType == MediaType.Video) && !IsOpAtom) throw Fail("there must be exactly one video stream and it must be the first one");
            if (par.CodecType == MediaType.Video) InitVideo(st, t);
            else if (par.CodecType == MediaType.Audio) InitAudio(st, t);
            else if (par.CodecType == MediaType.Data || par.CodecId == CodecId.Eia_608)
            {
                if (Meta.Get(st.Metadata, "data_type") != "vbi_vanc_smpte_436M" && par.CodecId is not (CodecId.Smpte_436m_anc or CodecId.Eia_608)) throw Fail("track: unsupported data type");
                t.Index = EssenceIndex.S436m;
                if (i != _t.Length - 1) throw Fail("data track must be placed last");
                if (par.CodecId == CodecId.Eia_608) t.Filter = new Eia608ToSmpte436mFilter(st.TimeBase, _tb.Num != 0 && _tb.Den != 0 ? _tb.Invert() : null, true);
            }
            if (t.Index == EssenceIndex.None && (t.Index = DefaultIndex(par.CodecId)) == EssenceIndex.None)
                throw Fail($"track {i}: could not find essence container ul, codec not currently supported in container");
            var (container, element, codec) = MxfTables.Essence[(int)t.Index];
            if (t.Codec == 0) t.Codec = codec;
            if (t.Container == 0) t.Container = container;
            BinaryPrimitives.WriteUInt128BigEndian(t.ElementKey, element);
            ref int count = ref present[(int)t.Index];
            t.ElementKey[15] = (byte)(count + (t.Index == EssenceIndex.S436m ? 1 : 0));
            if (count++ == 0) _containers++;
        }
        if (IsD10 || IsOpAtom) _containers = 1;
        if (!BitExact)
        {
            uint seed = (uint)Random.Shared.Next();
            ulong umid = seed + 0x5294713400000000UL;
            BinaryPrimitives.WriteUInt64BigEndian(_umid, umid);
            BinaryPrimitives.WriteUInt64BigEndian(_umid.AsSpan(8), umid >> 8);
            _instance = seed & 0xFFFFFF;
        }
        foreach (var t in _t)
        {
            t.ElementKey[13] = (byte)present[(int)t.Index];
            // the elements of the generic container are written in the order of their item types; DV in the place of other pictures
            t.Order = MxfTables.Prefix(BinaryPrimitives.ReadUInt128BigEndian(t.ElementKey), MxfTables.Essence[(int)EssenceIndex.Dv].Element, 13)
                ? 0x15000000u | BinaryPrimitives.ReadUInt32BigEndian([t.ElementKey[13], t.ElementKey[14], t.ElementKey[15], 0])
                : BinaryPrimitives.ReadUInt32BigEndian(t.ElementKey.AsSpan(12));
        }
        if (FormatUtil.CreationTime(Metadata) is { } time) _timestamp = PackTimestamp(time);
        _queue = new Queue2(this);
    }

    private static ulong PackTimestamp(long us)
    {
        var d = DateTime.UnixEpoch.AddTicks(us / 1_000_000 * TimeSpan.TicksPerSecond);
        return (ulong)d.Year << 48 | (ulong)d.Month << 40 | (ulong)d.Day << 32 | (ulong)d.Hour << 24 | (ulong)d.Minute << 16 | (ulong)d.Second << 8 | (ulong)(us % 1_000_000 / 4000);
    }

    private void InitVideo(MediaStream st, Track t)
    {
        var par = st.Par;
        if (PixelFormats.Get(par.PixelFormat) is null) throw Fail("video stream with unknown pixel format");
        Rational tbc = new(0, 0);
        if (st.AvgFrameRate is { Num: > 0, Den: > 0 }) tbc = st.AvgFrameRate.Invert();
        else if (st.RealFrameRate is { Num: > 0, Den: > 0 }) tbc = st.RealFrameRate.Invert();
        if (par.SampleAspectRatio is { Num: not 0, Den: not 0 }) t.Aspect = par.SampleAspectRatio * new Rational(par.Width, par.Height);
        _packageRate = MxfTables.ContentPackageRate(tbc);
        _tb = tbc;
        if (tbc.Num > 0) st.SetTimeBase(tbc.Num, tbc.Den);
        InitTimecode(st, tbc);
        if (par.CodecId == CodecId.Mpeg2video) t.SeqClosedGop = -1;
        t.DescriptorKey = MxfTables.CdciDescriptorKey;
        t.BitRate = (int)par.BitRate;
        if (IsD10 || par.CodecId is CodecId.Dnxhd or CodecId.Dvvideo) _cbr = true;
        if (IsD10)
        {
            if (par.CodecId != CodecId.Mpeg2video) throw Arg("error mxf_d10 only supports MPEG-2 Video");
            int ntsc = _tb.Den != 25 ? 1 : 0;
            int ul = t.BitRate switch
            {
                50000000 when ntsc == 0 => 0,
                49999840 or 50000000 when ntsc == 1 => 1,
                40000000 => 2 + ntsc,
                30000000 => 4 + ntsc,
                _ => throw Fail("error MXF D-10 only support 30/40/50 mbit/s"),
            };
            (t.Codec, t.Container, t.Index, t.SignalStandard) = (MxfTables.D10Codec[ul], MxfTables.D10Container[ul], EssenceIndex.D10Video, 1);
            t.FrameSize = (int)((long)t.BitRate * _tb.Num / (8 * _tb.Den));
        }
        if (_signalStandard >= 0) t.SignalStandard = _signalStandard;
    }

    private void InitAudio(MediaStream st, Track t)
    {
        var par = st.Par;
        int ch = par.ChannelLayout.Channels;
        if (par.SampleRate != 48000) throw Fail("only 48khz is implemented");
        st.SetTimeBase(1, 48000);
        bool pcm = par.CodecId is CodecId.Pcm_s16le or CodecId.Pcm_s24le;
        if (IsD10)
        {
            if (st.Index != 1) throw Fail("MXF D-10 only support one audio track");
            if (!pcm) throw SharpFFException.NotSupported("MXF D-10 only support 16 or 24 bits le audio");
            if (ch > 8) throw Arg("MXF D-10 only support up to 8 channels of audio");
            t.Index = EssenceIndex.D10Audio;
            t.Container = _t[0].Container;
            t.FrameSize = 4 + 8 * (int)MathUtil.RescaleRnd(48000, _tb.Num, _tb.Den, Rounding.Up) * 4;
        }
        else if (IsOpAtom)
        {
            if (!pcm) throw SharpFFException.NotSupported("Only pcm_s16le and pcm_s24le audio codecs are implemented");
            if (ch != 1) throw Arg("MXF OPAtom only supports single channel audio");
            _tb = st.TimeBase;
            InitTimecode(st, _audioEditRate.Invert());
            _unitBytes = AudioUtil.BitsPerSample(par.CodecId) * ch >> 3;
            t.Index = EssenceIndex.Wav;
        }
        t.Filter = new PcmRechunkFilter(par, st.TimeBase, rate: _tcRate);
        if (IsD10 || IsOpAtom) return;
        t.FrameSize = ch * (AudioUtil.BitsPerSample(par.CodecId) / 8) * (int)MathUtil.RescaleRnd(48000, _tb.Num, _tb.Den, Rounding.Up);
        t.ElementSize = ElementSize(t.FrameSize);
    }

    public override PacketFilter? CheckBitstream(MediaStream st, Packet pkt, out bool done)
    {
        done = true;
        if (_t[st.Index].Filter is { } f) return f;
        if (st.Par.CodecId != CodecId.H264 || IsD10) return null;
        var d = pkt.Data;
        return d.Length >= 5 && !d.StartsWith("\0\0\0\x01"u8) && !d.StartsWith("\0\0\x01"u8) ? new H264ToAnnexBFilter(st.Par) : null;
    }

    // ---------------------------------------------------------------- packets

    /// <summary>mxf_interleave: whole edit units, in each the elements in the order of their keys.</summary>
    private sealed class Queue2 : PacketInterleaver
    {
        private readonly MxfMuxer _m;
        private readonly PacketBuffer _b;
        private readonly Queue<Packet>? _anc;
        private long _start = FFConst.NoPts;

        public Queue2(MxfMuxer m)
        {
            _m = m;
            _b = new(m._t.Length, (next, pkt) => next.Dts > pkt.Dts || next.Dts == pkt.Dts && m._t[pkt.StreamIndex].Order < m._t[next.StreamIndex].Order);
            if (m._t.Length > 1 && m._t[^1].Index == EssenceIndex.S436m) _anc = new();
        }

        public override void Add(Packet pkt)
        {
            int i = pkt.StreamIndex;
            var t = _m._t[i];
            if (_anc is not null && i == _m._t.Length - 1)
            {
                var p = new Packet();
                p.MoveFrom(pkt);
                _anc.Enqueue(p);
                return;
            }
            if (i == 0 && t.Packets <= _m.Streams[0].Par.VideoDelay && pkt.Pts != FFConst.NoPts && (_start == FFConst.NoPts || pkt.Pts < _start)) _start = pkt.Pts;
            pkt.Pts = pkt.Dts = t.Packets++;
            _b.Add(pkt);
        }

        private void AddAncillary(bool flush)
        {
            Track video = _m._t[0], t = _m._t[^1];
            var st = _m.Streams[^1];
            long max = _m.MaxInterleaveDelta > 0 ? MathUtil.RescaleQ(_m.MaxInterleaveDelta, new(1, 1_000_000), _m._tb) : long.MaxValue;
            if (!flush && video.Packets <= _m.Streams[0].Par.VideoDelay) return;
            if (_start == FFConst.NoPts) _start = 0;
            while (t.Packets < video.Packets)
            {
                Packet p;
                if (_anc!.TryPeek(out var q) && (q.Pts == FFConst.NoPts || MathUtil.RescaleQ(q.Pts, st.TimeBase, _m._tb) - _start <= t.Packets)) p = _anc.Dequeue();
                else if (q is not null || flush || video.Packets - t.Packets > max)
                {
                    p = new Packet { StreamIndex = st.Index };
                    p.Alloc(2).Clear();
                }
                else break;
                p.Pts = p.Dts = t.Packets++;
                _b.Add(p);
            }
        }

        public override bool TryGet(Packet pkt, bool flush)
        {
            if (_anc is not null) AddAncillary(flush);
            int streams = _b.Last.Length, count = _b.StreamsWithPackets;
            if (count == 0 || streams != count && !flush) return false;
            var node = _b.List.First;
            if (streams != count)
            {
                // the last edit unit is not complete: drop everything behind it
                LinkedListNode<Packet>? last = null;
                for (; node is not null && count != 0 && node.Value.StreamIndex != 0; node = node.Next, count--) _b.Last[node.Value.StreamIndex] = last = node;
                while (node is not null)
                {
                    var next = node.Next;
                    _b.Remove(node);
                    node = next;
                }
                if (last is null) return false;
                node = _b.List.First;
            }
            int s = node!.Value.StreamIndex;
            if (_b.Last[s] == node) _b.Last[s] = null;
            _b.TakeFirst(pkt);
            return true;
        }
    }

    private static int ElementSize(int payload) => 16 + 4 + payload + 16 + 4 + Kag - 1 & -Kag;

    private void ComputeUnitBytes()
    {
        if (IsOpAtom)
        {
            _unitBytes = _t[0].FrameSize;
            return;
        }
        _unitBytes = Kag;
        foreach (var t in _t)
        {
            t.SliceOffset = _unitBytes;
            if (t.Index == EssenceIndex.S436m) t.ElementSize = ElementSize(Kag - 16 - 4);
            else if (t.ElementSize == 0) t.ElementSize = ElementSize(t.FrameSize);
            _unitBytes += t.ElementSize;
        }
    }

    public override void WritePacket(Packet pkt)
    {
        var (st, t) = (Streams[pkt.StreamIndex], _t[pkt.StreamIndex]);
        var par = st.Par;
        bool video = par.CodecType == MediaType.Video;
        if (!_written && pkt.StreamIndex != 0 && !IsOpAtom) throw Bad("Received non-video packet before header has been written");
        if (!_cbr && _unitBytes == 0 && _editUnits + 1 > _index.Length) Array.Resize(ref _index, _index.Length + EditUnitsPerBody);
        IndexItem ie = default;
        switch (par.CodecId)
        {
            case CodecId.Mpeg2video: ParseMpeg2(par, t, pkt.Data, ref ie); break;
            case CodecId.Dnxhd: ParseDnxhd(par, t, pkt.Data); break;
            case CodecId.Prores: ParseProres(par, t, pkt.Data); break;
            case CodecId.Dvvideo: ParseDv(par, t, pkt.Data); break;
            case CodecId.H264: ParseH264(par, t, pkt.Data, ref ie); break;
            case CodecId.Ffv1: ParseFfv1(par, t, pkt.Data); break;
            case CodecId.Jpeg2000: ParseJpeg2000(par, t, pkt.Data); break;
        }
        if (video && par.CodecId is not (CodecId.Mpeg2video or CodecId.H264) && pkt.IsKey) ie.Flags |= 0x80;
        if (_cbr)
        {
            if (video && pkt.Size != t.FrameSize) throw Fail($"track {st.Index}: frame size does not match index unit size, {pkt.Size} != {t.FrameSize}");
            if (!_written) ComputeUnitBytes();
        }
        if (IsOpAtom)
        {
            WriteOpAtomPacket(pkt, ie);
            return;
        }
        if (!_written)
        {
            if (_unitBytes != 0)
            {
                WritePartition(1, 2, MxfTables.HeaderOpenPartitionKey, true);
                WriteKlvFill();
                WriteIndexSegments();
            }
            else WritePartition(0, 0, MxfTables.HeaderOpenPartitionKey, true);
            _written = true;
        }
        if (st.Index == 0)
        {
            if (_unitBytes == 0 && (_editUnits == 0 || _editUnits > EditUnitsPerBody) && (ie.Flags & 0x33) == 0)
            {
                WriteKlvFill();
                WritePartition(1, 2, MxfTables.BodyPartitionKey, false);
                WriteKlvFill();
                WriteIndexSegments();
            }
            WriteKlvFill();
            WriteSystemItem();
            if (_unitBytes == 0)
            {
                _index[_editUnits] = ie with { Offset = _bodyOffset, SliceOffset = _index[_editUnits].SliceOffset };
                _bodyOffset += Kag;
            }
            _editUnits++;
        }
        else if (_unitBytes == 0 && st.Index == 1)
        {
            if (_editUnits == 0) throw SharpFFException.NotSupported("No packets in first stream");
            ref var e = ref _index[_editUnits - 1];
            e.SliceOffset = (uint)(_bodyOffset - e.Offset);
        }
        int pad = 0;
        if (t.Index != EssenceIndex.D10Audio)
        {
            int element = t.ElementSize != 0 ? t.ElementSize : ElementSize(pkt.Size), max = element - 40;
            if (t.ElementSize != 0 && t.FrameSize != 0) max = Math.Min(max, t.FrameSize);
            if (pkt.Size > max) throw Arg($"track {st.Index}: packet size {pkt.Size} exceeds the maximum of {max}");
            pad = element - 20 - pkt.Size;
        }
        WriteKlvFill();
        IO.Write(t.ElementKey);
        if (IsD10 && par.CodecType == MediaType.Audio) WriteD10Audio(par, pkt.Data);
        else
        {
            WriteBer4(pkt.Size);
            IO.Write(pkt.Data);
            WriteFill(pad);
            _bodyOffset += 20 + pkt.Size + pad;
        }
    }

    private void WriteD10Audio(CodecParameters par, ReadOnlySpan<byte> d)
    {
        int frame = d.Length / par.BlockAlign, ch = par.ChannelLayout.Channels;
        bool wide = par.CodecId == CodecId.Pcm_s24le;
        WriteBer4(4 + frame * 4 * 8);
        IO.WriteByte((byte)(frame == 1920 ? 0 : (_editUnits - 1) % 5 + 1));
        IO.WriteU16LE((ushort)frame);
        IO.WriteByte((byte)((1 << ch) - 1));
        while (d.Length >= ch * (wide ? 3 : 2))
        {
            for (int i = 0; i < 8; i++)
            {
                uint s = 0;
                if (i < ch)
                {
                    s = wide ? (uint)(d[0] | d[1] << 8 | d[2] << 16) << 4 : (uint)(d[0] | d[1] << 8) << 12;
                    d = d[(wide ? 3 : 2)..];
                }
                IO.WriteU32LE(s | (uint)i);
            }
        }
    }

    /// <summary>mxf_opatom_clip_wrap.</summary>
    private void ClipWrap()
    {
        var t = _t[0];
        var (at, element) = Streams[0].Par.CodecId switch
        {
            CodecId.Mpeg2video or CodecId.H264 => (15, 0x06),
            CodecId.Dvvideo => (15, 0x02),
            CodecId.Dnxhd => (14, 0x0D),
            CodecId.Jpeg2000 => (14, 0x09),
            CodecId.Ffv1 => (14, 0x1E),
            CodecId.Pcm_s16le or CodecId.Pcm_s24le => (14, 0x02),
            _ => throw SharpFFException.NotSupported("clip wrapping of this codec"),
        };
        t.Container = t.Container & ~((UInt128)255 << 8 * (15 - at)) | (UInt128)2 << 8 * (15 - at);
        t.ElementKey[14] = (byte)element;
    }

    private void WriteOpAtomBody()
    {
        WritePartition(1, 0, MxfTables.BodyPartitionKey, false, record: !_written);
        WriteKlvFill();
        IO.Write(_t[0].ElementKey);
        IO.WriteU64BE(0x87UL << 56 | (ulong)_bodyOffset & 0x00FFFFFFFFFFFFFF);
    }

    private void WriteOpAtomPacket(Packet pkt, in IndexItem ie)
    {
        if (!_written)
        {
            ClipWrap();
            WritePartition(0, 0, MxfTables.HeaderOpenPartitionKey, true);
            WriteKlvFill();
            WriteOpAtomBody();
            _written = true;
        }
        if (_unitBytes == 0) _index[_editUnits] = ie with { Offset = _bodyOffset };
        _editUnits++;
        IO.Write(pkt.Data);
        _bodyOffset += pkt.Size;
    }

    private void WriteSystemItem()
    {
        uint frame = (uint)(_lastIndexed + _editUnits);
        IO.WriteUid(MxfTables.SystemMetadataPackKey);
        WriteBer4(57);
        int bitmap = 0x58;
        foreach (var st in Streams)
            if (st.Par.CodecType == MediaType.Audio) bitmap |= 4;
            else if (st.Par.CodecType == MediaType.Data || st.Par.CodecId == CodecId.Eia_608) bitmap |= 2;
        IO.WriteByte((byte)bitmap);
        IO.WriteByte((byte)_packageRate);
        IO.WriteByte(0);
        IO.WriteU16BE(0);
        IO.WriteU16BE((ushort)frame);
        IO.WriteUid(_containers > 1 ? MxfTables.MultipleDescUl : _t[0].Container);
        IO.WriteByte(0);
        IO.WriteU64BE(0);
        IO.WriteU64BE(0);
        IO.WriteByte(0x81);
        IO.WriteU32BE(SmpteTimecode.ToSmpte(_tcRate, _tcFps, _tcDrop, (int)(frame + (uint)_tcStart)));
        IO.WriteU32BE(0);
        IO.WriteU64BE(0);
        IO.WriteUid(MxfTables.SystemMetadataPackageSetKey);
        WriteBer4(35);
        IO.WriteByte(0x83);
        IO.WriteU16BE(0x20);
        WriteUmid(1);
    }

    public override void WriteTrailer()
    {
        if (!_written) throw new SharpFFException(ErrorCode.Unknown, "MXF without packets");
        _duration = _lastIndexed + _editUnits;
        WriteKlvFill();
        _footer = IO.Position;
        bool cbr = _unitBytes != 0 && !IsOpAtom;
        if (cbr) WritePartition(0, 0, MxfTables.FooterPartitionKey, false);
        else
        {
            WritePartition(0, 2, MxfTables.FooterPartitionKey, false);
            WriteKlvFill();
            WriteIndexSegments();
        }
        WriteKlvFill();
        // mxf_write_random_index_pack
        long pos = IO.Position;
        IO.WriteUid(MxfTables.RandomIndexPackKey);
        WriteBer(28 + 12L * _bodies.Count);
        IO.WriteU32BE(cbr ? 1u : 0);
        IO.WriteU64BE(0);
        foreach (long b in _bodies)
        {
            IO.WriteU32BE(1);
            IO.WriteU64BE((ulong)b);
        }
        IO.WriteU32BE(0);
        IO.WriteU64BE((ulong)_footer);
        IO.WriteU32BE((uint)(IO.Position - pos + 4));
        if (!IO.CanSeek) return;
        long end = IO.Position;
        if (IsOpAtom)
        {
            IO.Seek(_bodies[0]);
            WriteOpAtomBody();
        }
        IO.Seek(0);
        if (cbr)
        {
            WritePartition(1, 2, MxfTables.HeaderClosedPartitionKey, true);
            WriteKlvFill();
            WriteIndexSegments();
        }
        else WritePartition(0, 0, MxfTables.HeaderClosedPartitionKey, true);
        foreach (long b in _bodies)
        {
            IO.Seek(b + 44);
            IO.WriteU64BE((ulong)_footer);
        }
        IO.Seek(end);
    }

    private static SharpFFException Bad(string s) => SharpFFException.InvalidData(s);
}
