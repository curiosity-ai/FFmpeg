// Port of libavformat/flvdec.c (LGPL-2.1-or-later).
using System.Buffers;
using System.Buffers.Binary;
using SharpFF.Codec;
using SharpFF.Util;
using static SharpFF.Format.Flv.FlvConst;

namespace SharpFF.Format.Flv;

/// <summary>Demuxer for flv, live_flv and kux, including enhanced RTMP (multitrack, fourcc codecs).</summary>
internal sealed partial class FlvDemuxer : Demuxer
{
    // the return codes of the C functions that matter here
    private const int Ok = 0, Redo = -1000, EndOfFile = -1001, Invalid = -1002, Unsupported = -1003;
    private const int StreamVideo = 0, StreamAudio = 1, StreamSubtitle = 2, StreamData = 3;
    private const int ResyncSize = 1 << 20, ValidateIndexTsThreshold = 2500;

    private bool _trustMetadata, _trustDataSize, _dumpFullMetadata;
    private bool _noHeader, _wrongDts, _searchedForEnd, _brokenSizes;
    private int _missingStreams;
    private readonly byte[]?[] _newExtradata = new byte[]?[4];
    private byte[]?[] _mtExtradata = [];
    private int _lastSampleRate, _lastChannels;
    private readonly (long Dts, long Pos)[] _validateIndex = new (long, long)[2];
    private int _validateNext, _validateCount;
    private byte[]? _resyncBuffer;
    private long _sumTagSize, _lastTs, _timeOffset, _timePos;
    private readonly Queue<Packet> _queue = new();
    private readonly Stack<Packet> _free = new();

    public override DemuxerFlags Flags => (_noHeader ? DemuxerFlags.NoHeader : 0) | (Name == "live_flv" ? DemuxerFlags.TsDiscont : 0);
    protected override bool MissingStreams => _missingStreams != 0;

    private static int Probe(ReadOnlySpan<byte> d, bool live)
    {
        if (d.Length < 9 || !d.StartsWith("FLV"u8) || d[3] >= 5 || d[5] != 0) return 0;
        uint offset = BinaryPrimitives.ReadUInt32BigEndian(d[5..]);
        if (offset + 100L >= d.Length || offset <= 8) return 0;
        return live == d[((int)offset + 40)..].StartsWith("NGINX RTMP"u8) ? 100 : 0;
    }

    public static int Probe(ReadOnlySpan<byte> d) => Probe(d, false);
    public static int ProbeLive(ReadOnlySpan<byte> d) => Probe(d, true);
    public static int ProbeKux(ReadOnlySpan<byte> d) => d.StartsWith("KDK\0\0"u8) ? 51 : 0;

    public override void ReadHeader()
    {
        _trustMetadata = Options.GetInt("flv_metadata", 0) != 0;
        _dumpFullMetadata = Options.GetInt("flv_full_metadata", 0) != 0;
        _trustDataSize = Options.GetInt("flv_ignore_prevtag", 0) != 0;
        if (Name == "kux") IO.Skip(0xe40000);
        IO.Skip(4);
        _missingStreams = IO.ReadByte() & (HeaderHasVideo | HeaderHasAudio);
        _noHeader = true;
        IO.Seek(IO.ReadU32BE());
        if (IO.ReadU32BE() != 0) Log.Warn("Read FLV header error, input file is not a standard flv format, first PreviousTagSize0 always is 0");
        StartTime = 0;
        _lastKeyframeStream = -1;
    }

    private MediaStream CreateStream(MediaType type, int track)
    {
        var st = NewStream();
        st.Par.CodecType = type;
        st.Id = track;
        st.SetTimeBase(1, 1000, 32);
        if (track != 0) return st;

        static bool Av(MediaStream s) => s.Par.CodecType is not (MediaType.Subtitle or MediaType.Data);
        if (Streams.Count >= 3 || Streams.Count == 2 && Av(Streams[0]) && Av(Streams[1])) _noHeader = false;
        if (type == MediaType.Audio)
        {
            st.Par.BitRate = _audioBitRate;
            _missingStreams &= ~HeaderHasAudio;
        }
        if (type == MediaType.Video)
        {
            st.Par.BitRate = _videoBitRate;
            _missingStreams &= ~HeaderHasVideo;
            st.AvgFrameRate = _frameRate;
        }
        _lastKeyframeStream = Streams.Count - 1;
        AddKeyframesIndex();
        return st;
    }

    private static bool SameAudioCodec(CodecParameters par, int flags, uint fourcc)
    {
        switch (fourcc)
        {
            case FourAac: return par.CodecId == CodecId.Aac;
            case FourOpus: return par.CodecId == CodecId.Opus;
            case FourMp3: return par.CodecId == CodecId.Mp3;
            case FourFlac: return par.CodecId == CodecId.Flac;
            case FourAc3: return par.CodecId == CodecId.Ac3;
            case FourEac3: return par.CodecId == CodecId.Eac3;
            case 0: break;
            default: return false;
        }
        int bits = (flags & AudioSampleSizeMask) != 0 ? 16 : 8, codec = flags & AudioCodecMask;
        if (par.CodecId == 0 && par.CodecTag == 0) return true;
        if (par.BitsPerCodedSample != bits) return false;
        return codec switch
        {
            Pcm or PcmLe => par.CodecId == (bits == 8 ? CodecId.Pcm_u8 : CodecId.Pcm_s16le),
            AacId => par.CodecId == CodecId.Aac,
            Adpcm => par.CodecId == CodecId.Adpcm_swf,
            Speex => par.CodecId == CodecId.Speex,
            Mp3 => par.CodecId == CodecId.Mp3,
            Nellymoser8k or Nellymoser16k or Nellymoser => par.CodecId == CodecId.Nellymoser,
            PcmMulaw => par.SampleRate == 8000 && par.CodecId == CodecId.Pcm_mulaw,
            PcmAlaw => par.SampleRate == 8000 && par.CodecId == CodecId.Pcm_alaw,
            _ => par.CodecTag == (uint)codec >> 4,
        };
    }

    /// <summary>flv_set_audio_codec: codec is the shifted id or a fourcc.</summary>
    private static int SetAudioCodec(MediaStream st, CodecParameters par, uint codec)
    {
        var old = st.Par.CodecId;
        switch (codec)
        {
            case Pcm or PcmLe: par.CodecId = par.BitsPerCodedSample == 8 ? CodecId.Pcm_u8 : CodecId.Pcm_s16le; break;
            case AacId or FourAac: par.CodecId = CodecId.Aac; break;
            case Adpcm: par.CodecId = CodecId.Adpcm_swf; break;
            case Speex: (par.CodecId, par.SampleRate) = (CodecId.Speex, 16000); break;
            case Mp3:
                par.CodecId = CodecId.Mp3;
                st.NeedParsing = ParseMode.Full;
                break;
            case Nellymoser8k: (par.CodecId, par.SampleRate) = (CodecId.Nellymoser, 8000); break;
            case Nellymoser16k: (par.CodecId, par.SampleRate) = (CodecId.Nellymoser, 16000); break;
            case Nellymoser: par.CodecId = CodecId.Nellymoser; break;
            case PcmMulaw: (par.CodecId, par.SampleRate) = (CodecId.Pcm_mulaw, 8000); break;
            case PcmAlaw: (par.CodecId, par.SampleRate) = (CodecId.Pcm_alaw, 8000); break;
            case FourOpus: (par.CodecId, par.SampleRate) = (CodecId.Opus, 48000); break;
            case FourMp3: par.CodecId = CodecId.Mp3; break;
            case FourFlac: par.CodecId = CodecId.Flac; break;
            case FourAc3: par.CodecId = CodecId.Ac3; break;
            case FourEac3: par.CodecId = CodecId.Eac3; break;
            default:
                Log.Warn($"Audio codec ({codec >> 4:x}) is not implemented");
                par.CodecTag = (uint)((int)codec >> 4);
                break;
        }
        return CheckCodecChange(st, old);
    }

    private static int CheckCodecChange(MediaStream st, CodecId old)
    {
        if (st.State.NeedContextUpdate || st.Par.CodecId == old) return Ok;
        Log.Error("Changing the codec id midstream is not implemented");
        return Unsupported;
    }

    private static bool SameVideoCodec(CodecParameters par, uint codec) => par.CodecId == 0 && par.CodecTag == 0 || codec switch
    {
        FourVvc => par.CodecId == CodecId.Vvc,
        XHevc or FourHevc => par.CodecId == CodecId.Hevc,
        FourAv1 => par.CodecId == CodecId.Av1,
        FourVp9 => par.CodecId == CodecId.Vp9,
        H263 => par.CodecId == CodecId.Flv1,
        Screen => par.CodecId == CodecId.Flashsv,
        Screen2 => par.CodecId == CodecId.Flashsv2,
        Vp6 => par.CodecId == CodecId.Vp6f,
        Vp6a => par.CodecId == CodecId.Vp6a,
        H264 or FourAvc => par.CodecId == CodecId.H264,
        _ => par.CodecTag == codec,
    };

    /// <summary>flv_set_video_codec: returns the number of header bytes that belong to the codec, or an error.</summary>
    private int SetVideoCodec(MediaStream st, uint codec, bool read)
    {
        var par = st.Par;
        var old = par.CodecId;
        int ret = 0;
        switch (codec)
        {
            case FourVvc: (par.CodecId, st.NeedParsing) = (CodecId.Vvc, ParseMode.Headers); break;
            case XHevc or FourHevc: (par.CodecId, st.NeedParsing) = (CodecId.Hevc, ParseMode.Headers); break;
            case FourAv1: (par.CodecId, st.NeedParsing) = (CodecId.Av1, ParseMode.Headers); break;
            case FourVp9: (par.CodecId, st.NeedParsing) = (CodecId.Vp9, ParseMode.Headers); break;
            case H264 or FourAvc: (par.CodecId, st.NeedParsing) = (CodecId.H264, ParseMode.Headers); break;
            case H263: par.CodecId = CodecId.Flv1; break;
            case RealH263: par.CodecId = CodecId.H263; break;
            case Screen: par.CodecId = CodecId.Flashsv; break;
            case Screen2: par.CodecId = CodecId.Flashsv2; break;
            case Mpeg4: par.CodecId = CodecId.Mpeg4; break;
            case Vp6 or Vp6a:
                par.CodecId = codec == Vp6 ? CodecId.Vp6f : CodecId.Vp6a;
                if (read)
                {
                    byte b = IO.ReadByte();
                    if (par.ExtraData.Length != 1 || par.ExtraData[0] != b) par.ExtraData = [b];
                }
                ret = 1; // 1 byte body size adjustment for ReadPacket
                break;
            default:
                Log.Warn($"Video codec ({codec:x}) is not implemented");
                par.CodecTag = codec;
                break;
        }
        int e = CheckCodecChange(st, old);
        return e < 0 ? e : ret;
    }

    private void ClearIndexEntries(long pos)
    {
        Log.Warn("Found invalid index entries, clearing the index.");
        foreach (var st in Streams)
        {
            var e = st.PacketIndex.Span;
            int n = 0;
            for (int j = 0; j < e.Length; j++) if (e[j].Pos < pos) e[n++] = e[j];
            st.PacketIndex.Truncate(n);
        }
    }

    /// <summary>av_get_packet: the number of bytes read, or EndOfFile.</summary>
    private int GetPacket(Packet pkt, int size)
    {
        if (IO.ReadPacket(pkt, size)) return pkt.Size;
        if (size == 0) return 0;
        pkt.Unref();
        return EndOfFile;
    }

    /// <summary>flv_data_packet: onTextData and onCaption.</summary>
    private int DataPacket(Packet pkt, long dts, long next)
    {
        int ret = Invalid, length = -1;
        bool array = false, valid = true;
        switch (IO.ReadByte())
        {
            case Amf.Array: array = true; IO.Seek(IO.Position + 4); break;
            case Amf.MixedArray: IO.Seek(IO.Position + 4); break;
            case Amf.Object: break;
            default: valid = false; break;
        }
        string name = "";
        while (valid && (array || (ret = GetString(20, out name)) > 0))
        {
            int type = IO.ReadByte();
            if (type == Amf.String && (array || name == "text"))
            {
                length = IO.ReadU16BE();
                ret = GetPacket(pkt, length);
                valid = ret >= 0;
                break;
            }
            if ((ret = SkipTag(type, 0)) < 0) valid = false;
        }
        if (valid && length < 0) (ret, valid) = (Invalid, false);
        if (valid)
        {
            var st = Streams.Find(static s => s.Par.CodecType == MediaType.Subtitle);
            if (st is null)
            {
                st = CreateStream(MediaType.Subtitle, 0);
                st.Par.CodecId = CodecId.Text;
            }
            pkt.Dts = pkt.Pts = dts;
            pkt.StreamIndex = st.Index;
            pkt.Flags |= PacketFlags.Key;
        }
        IO.Seek(next + 4);
        return ret;
    }

    /// <summary>resync: finds two consecutive tags whose sizes match and positions the reader on the first one.</summary>
    private bool Resync()
    {
        long pos = IO.Position;
        var buf = _resyncBuffer ??= ArrayPool<byte>.Shared.Rent(2 * ResyncSize);
        for (long i = 0; !IO.Eof; i++)
        {
            int j = (int)i & (ResyncSize - 1), j1 = j + ResyncSize;
            buf[j] = buf[j1] = IO.ReadByte();
            if (i >= 8 && pos != 0)
            {
                var d = buf.AsSpan(j1 - 8, 8);
                if (d[0] == 'F' && d[1] == 'L' && d[2] == 'V' && d[3] < 5 && d[5] == 0)
                {
                    Log.Warn($"Concatenated FLV detected, might fail to demux, decode and seek {_lastTs}");
                    _timeOffset = _lastTs + 1;
                    _timePos = IO.Position;
                }
            }
            if (i <= 22) continue;
            uint size2 = BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(j1 - 4));
            long limit = Math.Min(i, ResyncSize);
            if (size2 < 11 || size2 + 8L >= limit) continue;
            int s2 = (int)size2;
            uint size1 = BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(j1 - s2 - 8));
            if (size1 < 11 || size1 + 8L + size2 >= limit) continue;
            int s1 = (int)size1;
            uint data2 = BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(j1 - s2 - 4)) & 0xffffff;
            uint data1 = BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(j1 - s1 - s2 - 8)) & 0xffffff;
            if (data1 != size1 - 11 || data2 != size2 - 11) continue;
            IO.Seek(pos + i - size1 - size2 - 8);
            return true;
        }
        return false;
    }

    /// <summary>flv_parse_mod_ex_data.</summary>
    private int ParseModEx(ref int pktType, ref int size, ref long dts)
    {
        int exSize = IO.ReadByte() + 1;
        size--;
        if (exSize == 256)
        {
            exSize = IO.ReadU16BE() + 1;
            size -= 2;
        }
        if (exSize >= size)
        {
            Log.Warn("ModEx size larger than remaining data!");
            return Invalid;
        }
        Span<byte> three = stackalloc byte[3];
        if (exSize == 3)
        {
            if (IO.ReadExact(three) != 3) return Invalid;
        }
        else
        {
            if (IO.Length >= 0 && IO.Length - IO.Position < exSize) return Invalid;
            IO.Skip(exSize);
        }
        size -= exSize;
        int type = IO.ReadByte();
        size--;
        pktType = type & 15;
        if ((type & 0xf0) == 0) dts += (three[0] << 16 | three[1] << 8 | three[2]) / 1000000; // TimestampOffsetNano
        return Ok;
    }

    private void QueueExtradata(int stream, int size, bool multitrack)
    {
        if (size == 0) return;
        if (multitrack && _mtExtradata.Length <= stream) Array.Resize(ref _mtExtradata, stream + 1);
        (multitrack ? _mtExtradata : _newExtradata)[stream] = ReadPadded(size);
    }

    /// <summary>avio_read into a zeroed buffer; the size is kept when the file ends early.</summary>
    private byte[] ReadPadded(int size)
    {
        if (IO.Length >= 0 && size > IO.Length) throw SharpFFException.InvalidData("extradata larger than the file");
        var b = new byte[size];
        IO.ReadExact(b);
        return b;
    }

    public override bool ReadPacket(Packet pkt)
    {
        while (true)
        {
            if (_queue.TryDequeue(out var q))
            {
                pkt.MoveFrom(q);
                _free.Push(q);
                return true;
            }
            int ret = ReadTag(pkt);
            if (ret >= 0) return true;
            pkt.Unref();
            switch (ret)
            {
                case Redo: continue;
                case EndOfFile: return false;
                case Unsupported: throw SharpFFException.NotSupported("unsupported FLV codec change");
                default: throw SharpFFException.InvalidData("invalid FLV tag");
            }
        }
    }

    /// <summary>ff_buffer_packet.</summary>
    private void BufferPacket(Packet pkt)
    {
        var q = _free.TryPop(out var p) ? p : new Packet();
        q.MoveFrom(pkt);
        _queue.Enqueue(q);
    }

    /// <summary>When the file has no duration in its metadata: takes the timestamp of the last tag.</summary>
    private void FindDuration()
    {
        long pos = IO.Position, size = IO.Length;
        _searchedForEnd = true;
        while (size >= 4)
        {
            IO.Seek(size - 4);
            int last = (int)IO.ReadU32BE();
            if (last <= 0 || last >= size || size - 3 - last < 0) break;
            IO.Seek(size - 3 - last);
            if (last != (int)IO.ReadU24BE() + 11) break;
            uint ts = IO.ReadU24BE();
            ts |= (uint)IO.ReadByte() << 24;
            if (ts != 0) Duration = ts * 1000L;
            else if (size >= 8 && size - 8 >= last)
            {
                size -= last + 4;
                continue;
            }
            break;
        }
        IO.Seek(pos);
    }

    /// <summary>The body of an audio tag with AudioPacketTypeMultichannelConfig.</summary>
    private int ReadMultichannelConfig(MediaStream st, ref int size, ref int trackSize)
    {
        int order = IO.ReadByte(), channels = IO.ReadByte(), used = 2;
        if (order == OrderCustom)
        {
            if (channels == 0) return Invalid;
            var map = new int[channels];
            foreach (ref int id in map.AsSpan())
            {
                int v = IO.ReadByte();
                id = v < 18 ? v : v <= 23 ? v - 18 + ChanLowFrequency2 : v == 0xFE ? ChannelLayout.ChanUnused : ChannelLayout.ChanUnknown;
            }
            used += channels;
            st.Par.ChannelLayout = ChannelLayout.Custom(map);
        }
        else if (order == OrderNative)
        {
            ulong mask = IO.ReadU32BE();
            used += 4;
            mask = mask & 0x3FFFF | (mask & 0xFC0000) << (ChanLowFrequency2 - 18);
            if (mask == 0) return Invalid;
            st.Par.ChannelLayout = ChannelLayout.FromMask(mask);
        }
        else st.Par.ChannelLayout = ChannelLayout.Default(channels);
        size -= used;
        trackSize -= used;
        return Ok;
    }

    /// <summary>Codec and format of a legacy audio tag; returns the values that apply to this packet.</summary>
    private int SetupLegacyAudio(MediaStream st, int flags, out int channels, out int sampleRate)
    {
        channels = (flags & AudioChannelMask) != 0 ? 2 : 1;
        sampleRate = 44100 << ((flags & AudioSampleRateMask) >> 2) >> 3;
        int bits = (flags & AudioSampleSizeMask) != 0 ? 16 : 8, ret;
        var par = st.Par;
        if (par.ChannelLayout.Channels <= 0 || par.SampleRate == 0 || par.BitsPerCodedSample == 0)
        {
            par.ChannelLayout = ChannelLayout.Default(channels);
            par.SampleRate = sampleRate;
            par.BitsPerCodedSample = bits;
        }
        uint codec = (uint)(flags & AudioCodecMask);
        if (par.CodecId == 0)
        {
            if ((ret = SetAudioCodec(st, par, codec)) < 0) return ret;
            _lastSampleRate = sampleRate = par.SampleRate;
            _lastChannels = channels = par.ChannelLayout.Channels;
            return Ok;
        }
        _scratchPar.SampleRate = sampleRate;
        _scratchPar.BitsPerCodedSample = bits;
        ret = SetAudioCodec(st, _scratchPar, codec);
        sampleRate = _scratchPar.SampleRate;
        return ret;
    }

    private readonly CodecParameters _scratchPar = new();

    private MediaStream? FindStream(int streamType, int flags, uint codec, int track)
    {
        foreach (var st in Streams)
        {
            var type = st.Par.CodecType;
            bool match = streamType switch
            {
                StreamAudio => type == MediaType.Audio && SameAudioCodec(st.Par, flags, codec) && st.Id == track,
                StreamVideo => type == MediaType.Video && SameVideoCodec(st.Par, codec) && st.Id == track,
                StreamSubtitle => type == MediaType.Subtitle,
                _ => type == MediaType.Data,
            };
            if (match) return st;
        }
        return null;
    }

    private static bool HasPacketType(CodecId id) => id is CodecId.Aac or CodecId.Opus or CodecId.Flac or CodecId.H264 or CodecId.Mpeg4 or CodecId.Hevc or CodecId.Vvc or CodecId.Av1 or CodecId.Vp9;

    /// <summary>flv_read_packet. Packets go to the queue, as in C (one tag can hold several).</summary>
    private int ReadTag(Packet pkt)
    {
        int ret, res = Ok, size, origSize, flags, streamType = -1, channels = 0, sampleRate = 0, pktType = 0, track = 0, multitrackType = OneTrack;
        long next, pos, dts, pts = FFConst.NoPts;
        bool enhanced = false, multitrack = false;
        uint codec = 0;

    retry:
        pos = IO.Position;
        int type = IO.ReadByte() & 0x1F;
        origSize = size = (int)IO.ReadU24BE();
        _sumTagSize += size + 11L;
        dts = IO.ReadU24BE();
        dts |= (uint)IO.ReadByte() << 24;
        if (IO.Eof) return EndOfFile;
        IO.Skip(3); // stream id, always 0
        flags = 0;

        if (_validateNext < _validateCount)
        {
            var v = _validateIndex[_validateNext];
            if (pos == v.Pos && Math.Abs(dts - v.Dts) <= ValidateIndexTsThreshold) _validateNext++;
            else if (pos >= v.Pos)
            {
                ClearIndexEntries(v.Pos);
                _validateCount = 0;
            }
        }
        if (size == 0) { ret = Redo; goto leave; }
        next = size + IO.Position;

        if (type == TagAudio)
        {
            streamType = StreamAudio;
            flags = IO.ReadByte();
            size--;
            if ((flags & AudioCodecMask) == AudioExHeader)
            {
                enhanced = true;
                pktType = flags & ~AudioCodecMask;
                while (pktType == PacketModEx)
                    if ((ret = ParseModEx(ref pktType, ref size, ref dts)) < 0) goto leave;
                if (pktType == AudioPacketMultitrack)
                {
                    int types = IO.ReadByte();
                    multitrackType = types & 0xF0;
                    pktType = types & 0xF;
                    multitrack = true;
                    size--;
                }
                codec = IO.ReadU32BE();
                size -= 4;
                if (multitrack)
                {
                    track = IO.ReadByte();
                    size--;
                }
            }
        }
        else if (type == TagVideo)
        {
            streamType = StreamVideo;
            flags = IO.ReadByte();
            codec = (uint)(flags & VideoCodecMask);
            enhanced = flags >> 7 != 0;
            pktType = enhanced ? (int)codec : 0;
            size--;
            while (pktType == PacketModEx)
                if ((ret = ParseModEx(ref pktType, ref size, ref dts)) < 0) goto leave;
            bool command = (flags & VideoFrameTypeMask) == FrameVideoInfoCmd;
            if (enhanced && pktType != PacketMetadata && command) goto skip;
            if (pktType == PacketMultitrack)
            {
                int types = IO.ReadByte();
                multitrackType = types & 0xF0;
                pktType = types & 0xF;
                multitrack = true;
                size--;
            }
            if (enhanced)
            {
                codec = IO.ReadU32BE();
                size -= 4;
            }
            if (multitrack)
            {
                track = IO.ReadByte();
                size--;
            }
            if (command)
            {
                if (enhanced && pktType == PacketMetadata && (ret = ParseColorInfo(next)) < 0) goto leave;
                goto skip;
            }
        }
        else if (type == TagMeta)
        {
            streamType = StreamSubtitle;
            if (size > 13 + 1 + 4)
            {   // header-type metadata
                long metaPos = IO.Position;
                int meta = ReadMetaBody(next);
                if (meta == 0 && dts == 0 || meta < 0)
                {
                    if (meta < 0 && _validateCount != 0 && _validateIndex[0].Pos > next && _validateIndex[0].Pos - 4 < next)
                    {
                        Log.Warn("Adjusting next position due to index mismatch");
                        next = _validateIndex[0].Pos - 4;
                    }
                    goto skip;
                }
                if (meta is TypeOnTextData or TypeOnCaption) return DataPacket(pkt, dts, next);
                if (meta == TypeUnknown) streamType = StreamData;
                IO.Seek(metaPos);
            }
        }
        else goto skip;

        if (size == 0) { ret = Redo; goto leave; } // skip empty data packets
        if (_timePos <= pos) dts += _timeOffset;

        while (true)
        {
            int trackSize = size;
            if (size < 0) { ret = Redo; goto leave; }
            if (multitrackType != OneTrack)
            {
                trackSize = (int)IO.ReadU24BE();
                size -= 3;
            }
            var st = FindStream(streamType, flags, codec, track) ??
                CreateStream(streamType switch { StreamVideo => MediaType.Video, StreamAudio => MediaType.Audio, StreamSubtitle => MediaType.Subtitle, _ => MediaType.Data }, track);
            bool key = (flags & VideoFrameTypeMask) == FrameKey || streamType == StreamAudio;
            if (IO.CanSeek && key) st.PacketIndex.Add(pos, dts, trackSize, 0, IndexFlags.Keyframe);
            if (st.Discard || st.DiscardLevel >= 32 && !key || st.DiscardLevel >= 16 && streamType == StreamVideo && (flags & VideoFrameTypeMask) == 0x30)
            {
                IO.Seek(next);
                ret = Redo;
                goto leave;
            }
            if (IO.CanSeek && Duration is 0 or FFConst.NoPts && !_searchedForEnd) FindDuration();

            var par = st.Par;
            if (streamType == StreamAudio && !enhanced)
            {
                if ((ret = SetupLegacyAudio(st, flags, out channels, out sampleRate)) < 0) goto leave;
            }
            else if (streamType == StreamAudio)
            {
                if (par.CodecId == 0 && (ret = SetAudioCodec(st, par, codec != 0 ? codec : (uint)(flags & AudioCodecMask))) < 0) goto leave;
                channels = sampleRate = 0; // these are not signalled in the flags anymore
                if (pktType == AudioPacketMultichannelConfig)
                {
                    if ((ret = ReadMultichannelConfig(st, ref size, ref trackSize)) < 0) return ret;
                    goto nextTrack;
                }
            }
            else if (streamType == StreamVideo)
            {
                int used = SetVideoCodec(st, codec, true);
                if (used < 0) return used;
                size -= used;
                trackSize -= used;
            }
            else par.CodecId = streamType == StreamSubtitle ? CodecId.Text : CodecId.None;

            if (HasPacketType(par.CodecId))
            {
                int kind = pktType;
                if (!enhanced)
                {
                    kind = IO.ReadByte();
                    size--;
                    trackSize--;
                }
                if (size < 0 || trackSize < 0) { ret = Invalid; goto leave; }
                if (enhanced && streamType == StreamVideo && _colorInfoState == ColorInfoGot)
                {
                    UpdateColorInfo(par);
                    _colorInfoState = ColorInfoNone;
                }
                if (par.CodecId == CodecId.Mpeg4 || par.CodecId is CodecId.H264 or CodecId.Vvc or CodecId.Hevc && (!enhanced || kind == PacketCodedFrames))
                {
                    if (size < 3 || trackSize < 3) { ret = Invalid; goto leave; }
                    int cts = (int)(IO.ReadU24BE() << 8) >> 8;
                    pts = dts + cts;
                    if (cts < 0)
                    {
                        if (!_wrongDts) Log.Warn("Negative cts, previous timestamps might be wrong.");
                        _wrongDts = true;
                    }
                    else if (cts > 1000 * 60 * 15)
                    {
                        Log.Warn($"invalid timestamps {dts} {pts}");
                        dts = pts = FFConst.NoPts;
                    }
                    size -= 3;
                    trackSize -= 3;
                }
                if (kind == 0 && (par.ExtraData.Length == 0 || par.CodecId != CodecId.Mpeg4))
                {
                    ret = Redo;
                    if (par.ExtraData.Length != 0) QueueExtradata(multitrack ? track : streamType, trackSize, multitrack);
                    else if (trackSize != 0)
                    {
                        // ff_get_extradata fails on short reads
                        if (IO.Length >= 0 && trackSize > IO.Length - IO.Position) return Invalid;
                        par.ExtraData = ReadPadded(trackSize);
                        st.State.NeedContextUpdate = true;
                        if (par.CodecId == CodecId.Aac && GetMetadata("Encoder") == "Omnia A/XE" && par.ExtraData.Length > 2) par.ExtraData = par.ExtraData[..2];
                    }
                    goto leave;
                }
            }

            if (size <= 0 || trackSize < 0) { ret = Redo; goto leave; } // empty or broken data packets
            if (trackSize == 0) goto nextTrack;

            if ((ret = GetPacket(pkt, trackSize)) < 0) return ret;
            trackSize -= ret;
            size -= ret;
            pkt.Dts = dts;
            pkt.Pts = pts == FFConst.NoPts ? dts : pts;
            pkt.StreamIndex = st.Index;
            pkt.Position = pos;
            if (!multitrack && _newExtradata[streamType] is { } extra)
            {
                pkt.SetSideData(PacketSideDataType.NewExtradata, extra);
                _newExtradata[streamType] = null;
            }
            else if (multitrack && track < _mtExtradata.Length && _mtExtradata[track] is { } mtExtra)
            {
                pkt.SetSideData(PacketSideDataType.NewExtradata, mtExtra);
                _mtExtradata[track] = null;
            }
            if (streamType == StreamAudio && !enhanced && (sampleRate != _lastSampleRate || channels != _lastChannels))
            {
                _lastSampleRate = sampleRate;
                _lastChannels = channels;
                AddParamChange(pkt, sampleRate);
            }
            if (streamType != StreamVideo || key) pkt.Flags |= PacketFlags.Key;
            BufferPacket(pkt);
            res = Redo;

        nextTrack:
            if (trackSize != 0)
            {
                Log.Warn($"Track size mismatch: {trackSize}!");
                if (!IO.Eof)
                {
                    if (trackSize < 0) { ret = Redo; goto leave; } // read more than the track had to offer
                    IO.Skip(trackSize);
                    size -= trackSize;
                }
            }
            if (size == 0) break;
            if (multitrackType == OneTrack)
            {
                Log.Error("Attempted to read next track in single-track mode.");
                ret = Redo;
                goto leave;
            }
            if (multitrackType == ManyTracksManyCodecs)
            {
                codec = IO.ReadU32BE();
                size -= 4;
            }
            track = IO.ReadByte();
            size--;
            if (IO.Eof)
            {
                Log.Warn("Premature EOF");
                return Redo; // the queued packets come first
            }
        }
        ret = Ok;

    leave:
        int lastSize = (int)IO.ReadU32BE();
        if (!_trustDataSize && lastSize != origSize + 11 && lastSize != origSize + 10 && !IO.Eof && (lastSize != origSize || lastSize == 0) &&
            lastSize != _sumTagSize && !_brokenSizes)
        {
            Log.Error($"Packet mismatch {lastSize} {origSize + 11} {_sumTagSize}");
            IO.Seek(pos + 1);
            bool found = Resync();
            pkt.Unref();
            if (found) goto retry;
            ret = EndOfFile;
        }
        if (ret >= 0 && dts != FFConst.NoPts) _lastTs = dts;
        return ret != 0 ? ret : res;

    skip:
        IO.Seek(next);
        ret = Redo;
        goto leave;
    }

    /// <summary>ff_add_param_change.</summary>
    private static void AddParamChange(Packet pkt, int sampleRate)
    {
        var d = new byte[sampleRate != 0 ? 8 : 4];
        if (sampleRate != 0)
        {
            d[0] = 4; // AV_SIDE_DATA_PARAM_CHANGE_SAMPLE_RATE
            BinaryPrimitives.WriteInt32LittleEndian(d.AsSpan(4), sampleRate);
        }
        pkt.SetSideData(PacketSideDataType.ParamChange, d);
    }

    /// <summary>flv_read_seek: only drops the index validation, the generic layer seeks.</summary>
    public override bool Seek(int streamIndex, long ts, SeekFlags flags)
    {
        _validateCount = 0;
        while (_queue.TryDequeue(out var q))
        {
            q.Unref();
            _free.Push(q);
        }
        return false;
    }

    public override void Dispose()
    {
        if (_resyncBuffer is { } b) ArrayPool<byte>.Shared.Return(b);
        _resyncBuffer = null;
        while (_queue.TryDequeue(out var q)) q.Dispose();
        while (_free.TryPop(out var q)) q.Dispose();
        base.Dispose();
    }
}
