// Port of libavformat/flvenc.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Text;
using SharpFF.Codec;
using SharpFF.Util;
using static SharpFF.Format.Flv.FlvConst;

namespace SharpFF.Format.Flv;

internal sealed partial class FlvMuxer : Muxer
{
    private static uint Fcc(char a, char b, char c, char d) => (uint)(a << 24 | b << 16 | c << 8 | d);
    private static readonly Riff.CodecTag[] s_videoTags =
    [
        new(CodecId.Flv1, 2), new(CodecId.H263, 8), new(CodecId.Mpeg4, 9), new(CodecId.Flashsv, 3), new(CodecId.Flashsv2, 6), new(CodecId.Vp6f, 4), new(CodecId.Vp6, 4), new(CodecId.Vp6a, 5),
        new(CodecId.H264, 7), new(CodecId.Hevc, Fcc('h', 'v', 'c', '1')), new(CodecId.Vvc, Fcc('v', 'v', 'c', '1')), new(CodecId.Av1, Fcc('a', 'v', '0', '1')), new(CodecId.Vp9, Fcc('v', 'p', '0', '9')),
    ];
    private static readonly Riff.CodecTag[] s_audioTags =
    [
        new(CodecId.Mp3, 2), new(CodecId.Pcm_u8, 0), new(CodecId.Pcm_s16be, 0), new(CodecId.Pcm_s16le, 3), new(CodecId.Adpcm_swf, 1), new(CodecId.Aac, 10), new(CodecId.Nellymoser, 6),
        new(CodecId.Pcm_mulaw, 8), new(CodecId.Pcm_alaw, 7), new(CodecId.Speex, 11), new(CodecId.Opus, Fcc('O', 'p', 'u', 's')), new(CodecId.Flac, Fcc('f', 'L', 'a', 'C')),
        new(CodecId.Ac3, Fcc('a', 'c', '-', '3')), new(CodecId.Eac3, Fcc('e', 'c', '-', '3')),
    ];
    internal override Riff.CodecTag[][] TagTables => [s_videoTags, s_audioTags];

    private const int FlagAacDetect = 1, FlagNoSequenceEnd = 2, FlagKeyframeIndex = 4, FlagNoMetadata = 8, FlagNoDurationFilesize = 16;

    private int _flags, _reserved;
    private long _durationOffset, _filesizeOffset, _duration, _delay = FFConst.NoPts, _dataStart, _dataSizeOffset, _videoSizeOffset, _videoSize, _audioSizeOffset, _audioSize;
    private long _metadataSizePos, _metadataTotalSizePos, _metadataTotalSize, _indexSize, _lastTimestampOffset, _lastKeyTimestampOffset, _lastKeyLocationOffset, _lastKeyLocation, _keyframesInfoOffset;
    private double _lastTimestamp, _lastKeyTimestamp, _frameRate;
    private readonly List<(long Position, double Time)> _keyframes = [];
    private CodecParameters? _audio, _video, _data;
    private long[] _lastTs = [];
    private bool[] _metadataWritten = [], _adtsDone = [], _checked = [], _extract = [];
    private int[] _track = [];
    private byte[] _nalBuffer = [];

    public override bool TsNonStrict => true;
    public override bool TsNegative => false;

    private static int VideoTag(CodecId id) => id switch
    {
        CodecId.Flv1 => H263,
        CodecId.H263 => RealH263,
        CodecId.Mpeg4 => Mpeg4,
        CodecId.Flashsv => Screen,
        CodecId.Flashsv2 => Screen2,
        CodecId.Vp6f or CodecId.Vp6 => Vp6,
        CodecId.Vp6a => Vp6a,
        CodecId.H264 => H264,
        CodecId.Hevc => (int)FourHevc,
        CodecId.Vvc => (int)FourVvc,
        CodecId.Av1 => (int)FourAv1,
        CodecId.Vp9 => (int)FourVp9,
        _ => 0,
    };

    private static uint AudioTag(CodecId id) => id switch
    {
        CodecId.Mp3 => 2,
        CodecId.Pcm_u8 or CodecId.Pcm_s16be => 0,
        CodecId.Pcm_s16le => 3,
        CodecId.Adpcm_swf => 1,
        CodecId.Aac => 10,
        CodecId.Nellymoser => 6,
        CodecId.Pcm_mulaw => 8,
        CodecId.Pcm_alaw => 7,
        CodecId.Speex => 11,
        _ => FourCc(id),
    };

    private static uint FourCc(CodecId id) => id switch
    {
        CodecId.Aac => FourAac,
        CodecId.Opus => FourOpus,
        CodecId.Flac => FourFlac,
        CodecId.Mp3 => FourMp3,
        CodecId.Ac3 => FourAc3,
        CodecId.Eac3 => FourEac3,
        CodecId.H264 => FourAvc,
        CodecId.Hevc => FourHevc,
        CodecId.Vvc => FourVvc,
        CodecId.Av1 => FourAv1,
        CodecId.Vp9 => FourVp9,
        _ => 0,
    };

    /// <summary>get_audio_flags; throws for formats FLV cannot hold.</summary>
    private static int AudioFlags(CodecParameters par)
    {
        const int Rate44 = 0xc, Rate22 = 8, Rate11 = 4, Bits16 = 2;
        int flags = par.BitsPerCodedSample == 16 ? Bits16 : 0, rate = par.SampleRate;
        switch (par.CodecId)
        {
            case CodecId.Aac: return AacId | Rate44 | Bits16 | 1; // the specification forces these parameters
            case CodecId.Opus or CodecId.Flac or CodecId.Ac3 or CodecId.Eac3: return AudioExHeader; // only for the check of the codec
            case CodecId.Speex:
                if (rate != 16000) throw SharpFFException.InvalidArgument("FLV only supports wideband (16kHz) Speex audio");
                if (par.ChannelLayout.Channels != 1) throw SharpFFException.InvalidArgument("FLV only supports mono Speex audio");
                return Speex | Rate11 | Bits16;
        }
        bool mp3 = par.CodecId == CodecId.Mp3;
        flags |= rate switch
        {
            48000 when mp3 => Rate44, // stored with the 44.1 kHz identifier
            44100 => Rate44,
            22050 => Rate22,
            11025 => Rate11,
            16000 or 8000 or 5512 when !mp3 => 0,
            _ => throw SharpFFException.InvalidArgument($"FLV does not support sample rate {rate}, choose from (44100, 22050, 11025)"),
        };
        if (par.ChannelLayout.Channels > 1) flags |= 1;
        return flags | par.CodecId switch
        {
            CodecId.Mp3 => Mp3 | Bits16,
            CodecId.Pcm_u8 => Pcm,
            CodecId.Pcm_s16be => Pcm | Bits16,
            CodecId.Pcm_s16le => PcmLe | Bits16,
            CodecId.Adpcm_swf => Adpcm | Bits16,
            CodecId.Nellymoser => (rate == 8000 ? Nellymoser8k : rate == 16000 ? Nellymoser16k : Nellymoser) | Bits16,
            CodecId.Pcm_mulaw => PcmMulaw | Bits16,
            CodecId.Pcm_alaw => PcmAlaw | Bits16,
            CodecId.None => (int)par.CodecTag << 4,
            _ => throw SharpFFException.InvalidArgument($"Audio codec '{CodecDescriptors.GetName(par.CodecId)}' not compatible with FLV"),
        };
    }

    private void Init()
    {
        _flags = Options.Flags("flvflags", 0, ("aac_seq_header_detect", FlagAacDetect), ("no_sequence_end", FlagNoSequenceEnd), ("no_metadata", FlagNoMetadata),
            ("no_duration_filesize", FlagNoDurationFilesize), ("add_keyframe_index", FlagKeyframeIndex));
        int n = Streams.Count, videos = 0, audios = 0;
        (_lastTs, _metadataWritten, _adtsDone, _checked, _extract, _track) = (new long[n], new bool[n], new bool[n], new bool[n], new bool[n], new int[n]);
        foreach (var st in Streams)
        {
            var par = st.Par;
            switch (par.CodecType)
            {
                case MediaType.Video:
                    if (videos > 0 && par.CodecId is not (CodecId.Vp8 or CodecId.Vp9 or CodecId.Av1 or CodecId.H264 or CodecId.Hevc or CodecId.Vvc))
                        throw SharpFFException.InvalidArgument("Unsupported multi-track video codec.");
                    if (st.AvgFrameRate.Den != 0 && st.AvgFrameRate.Num != 0) _frameRate = st.AvgFrameRate.ToDouble();
                    _track[st.Index] = videos++;
                    if (_video is not null && (_flags & FlagKeyframeIndex) != 0) throw SharpFFException.InvalidArgument("at most one video stream is supported in flv with keyframe index");
                    _video ??= par;
                    if (VideoTag(par.CodecId) == 0) throw new SharpFFException(ErrorCode.NotImplemented, $"Video codec {CodecDescriptors.GetName(par.CodecId)} not compatible with flv");
                    if (par.CodecId is CodecId.Mpeg4 or CodecId.H263)
                    {
                        string strict = Options.TryGetValue("strict", out var sv) ? sv : Options.TryGetValue("vstrict", out sv) ? sv : "0";
                        bool allowed = strict is "unofficial" or "experimental" || int.TryParse(strict, out int level) && level <= -1;
                        string text = $"Codec {CodecDescriptors.GetName(par.CodecId)} is not supported in the official FLV specification";
                        if (!allowed) throw SharpFFException.InvalidArgument($"{text}, use vstrict=-1 / -strict -1 to use it anyway.");
                        Log.Warn(text);
                    }
                    par.CodecTag = (uint)VideoTag(par.CodecId);
                    break;
                case MediaType.Audio:
                    if (audios > 0 && par.CodecId is not (CodecId.Aac or CodecId.Mp3 or CodecId.Opus or CodecId.Flac or CodecId.Ac3 or CodecId.Eac3))
                        throw SharpFFException.InvalidArgument("Unsupported multi-track audio codec.");
                    _track[st.Index] = audios++;
                    _audio ??= par;
                    try { AudioFlags(par); }
                    catch (SharpFFException e) { throw new SharpFFException(ErrorCode.NotImplemented, e.Message); }
                    par.CodecTag = AudioTag(par.CodecId);
                    break;
                case MediaType.Data when par.CodecId is CodecId.Text or CodecId.None:
                case MediaType.Subtitle when par.CodecId == CodecId.Text:
                    _data = par;
                    break;
                default:
                    throw new SharpFFException(par.CodecType switch { MediaType.Data => ErrorCode.NotImplemented, MediaType.Subtitle => ErrorCode.InvalidData, _ => ErrorCode.InvalidArgument },
                        $"Codec '{CodecDescriptors.GetName(par.CodecId)}' for stream {st.Index} is not compatible with FLV");
            }
            st.SetTimeBase(1, 1000, 32);
            _lastTs[st.Index] = -1;
        }
    }

    public override void WriteHeader()
    {
        Init();
        IO.Write("FLV\x01"u8);
        IO.WriteByte((byte)((_audio is null ? 0 : HeaderHasAudio) | (_video is null ? 0 : HeaderHasVideo)));
        IO.WriteU32BE(9);
        IO.WriteU32BE(0);
        foreach (var st in Streams)
        {
            if (st.Par.CodecTag != 5) continue;
            IO.WriteByte(8);
            IO.WriteU24BE(0);
            IO.WriteU24BE(0);
            IO.WriteU32BE(0);
            IO.WriteU32BE(11);
            _reserved = 5;
        }
        if ((_flags & FlagNoMetadata) == 0) WriteMetadata(0);
        foreach (var st in Streams) WriteCodecHeader(st.Par, 0, st.Index);
        _dataStart = IO.Position;
    }

    /// <summary>FLV timestamps are 32 bits signed.</summary>
    private static void PutTimestamp(IOWriter pb, long ts)
    {
        pb.WriteU24BE((uint)ts & 0xFFFFFF);
        pb.WriteByte((byte)(ts >> 24 & 0x7F));
    }

    private static void PutFourCc(IOWriter pb, CodecId id) =>
        pb.WriteU32BE(FourCc(id) is > 0 and var v ? v : throw SharpFFException.InvalidArgument($"{CodecDescriptors.GetName(id)} has no FLV codec FourCC"));

    /// <summary>Writes a complete tag whose body was collected in memory.</summary>
    private void WriteTag(int type, long ts, int reserved, ReadOnlySpan<byte> body)
    {
        IO.WriteByte((byte)type);
        IO.WriteU24BE((uint)body.Length);
        PutTimestamp(IO, ts);
        IO.WriteU24BE((uint)reserved);
        IO.Write(body);
        IO.WriteU32BE((uint)body.Length + 11);
    }

    private static ReadOnlySpan<byte> Finish(IOWriter pb, MemoryStream m)
    {
        pb.Flush();
        return m.GetBuffer().AsSpan(0, (int)m.Length);
    }

    private static bool IsExtendedAudio(CodecId id, int track) => track != 0 && id is CodecId.Aac or CodecId.Mp3 && track != 0 || id is CodecId.Opus or CodecId.Flac or CodecId.Ac3 or CodecId.Eac3;
    private static bool IsExtendedVideo(CodecId id, int track) => id == CodecId.H264 && track != 0 || id is CodecId.Hevc or CodecId.Vvc or CodecId.Av1 or CodecId.Vp9;

    /// <summary>flv_write_codec_header.</summary>
    private void WriteCodecHeader(CodecParameters par, long ts, int stream)
    {
        int track = _track[stream];
        var id = par.CodecId;
        bool extended = false;
        if (id is CodecId.Aac or CodecId.H264 or CodecId.Mpeg4 or CodecId.Hevc or CodecId.Av1 or CodecId.Vp9 or CodecId.Vvc or CodecId.Opus or CodecId.Flac or CodecId.Ac3 or CodecId.Eac3 ||
            id == CodecId.Mp3 && track != 0)
        {
            using var m = new MemoryStream();
            using var pb = new IOWriter(m, leaveOpen: true);
            bool audio = par.CodecType == MediaType.Audio;
            if (audio)
            {
                extended = IsExtendedAudio(id, track);
                if (extended)
                {
                    PutExHeader(pb, AudioExHeader, AudioPacketMultitrack, 0, 0, id, track);
                    if (id is CodecId.Opus or CodecId.Flac && par.ExtraData.Length == 0) throw SharpFFException.InvalidData($"{CodecDescriptors.GetName(id)} without extradata");
                }
                else
                {
                    pb.WriteByte((byte)AudioFlags(par));
                    pb.WriteByte(0); // AAC sequence header
                }
                if (id == CodecId.Aac) WriteAacHeader(pb, par);
                else if (id is CodecId.Opus or CodecId.Flac) pb.Write(par.ExtraData);
            }
            else
            {
                extended = IsExtendedVideo(id, track);
                if (extended) PutExHeader(pb, IsExHeader, PacketMultitrack, PacketSequenceStart, FrameKey, id, track);
                else
                {
                    pb.WriteByte((byte)(par.CodecTag | FrameKey));
                    pb.WriteByte(0); // AVC sequence header
                    pb.WriteU24BE(0); // composition time
                }
                WriteVideoConfig(pb, par);
            }
            WriteTag(audio ? TagAudio : TagVideo, ts, 0, Finish(pb, m));
        }
        if (par.CodecType == MediaType.Audio && (extended || IsUnusualLayout(par.ChannelLayout))) WriteMultichannelHeader(par, ts, track);
    }

    /// <summary>Neither mono nor stereo (av_channel_layout_compare: unspecified layouts equal every layout with as many channels).</summary>
    private static bool IsUnusualLayout(ChannelLayout l) => l.Order == ChannelOrder.Unspecified ? l.Channels is not (1 or 2) : !l.Equals(ChannelLayout.Mono) && !l.Equals(ChannelLayout.Stereo);

    private static void PutExHeader(IOWriter pb, int header, int multitrack, int type, int frame, CodecId id, int track)
    {
        if (track != 0)
        {
            pb.WriteByte((byte)(header | multitrack | frame));
            pb.WriteByte((byte)(OneTrack | type));
        }
        else pb.WriteByte((byte)(header | type | frame));
        PutFourCc(pb, id);
        if (track != 0) pb.WriteByte((byte)track);
    }

    private void WriteAacHeader(IOWriter pb, CodecParameters par)
    {
        if (par.ExtraData.Length == 0 && (_flags & FlagAacDetect) != 0)
        {
            ReadOnlySpan<int> rates = [96000, 88200, 64000, 48000, 44100, 32000, 24000, 22050, 16000, 12000, 11025, 8000, 7350];
            int index = rates.IndexOf(par.SampleRate), channels = par.ChannelLayout.Channels;
            if (index < 0) index = 16;
            if (channels == 8) channels--;
            pb.WriteU16BE((ushort)((par.Profile + 1 & 31) << 11 | (index & 15) << 7 | (channels & 15) << 3));
        }
        pb.Write(par.ExtraData);
    }

    private void WriteMultichannelHeader(CodecParameters par, long ts, int track)
    {
        using var m = new MemoryStream();
        using var pb = new IOWriter(m, leaveOpen: true);
        PutExHeader(pb, AudioExHeader, AudioPacketMultitrack, AudioPacketMultichannelConfig, 0, par.CodecId, track);
        var l = par.ChannelLayout;
        pb.WriteByte((byte)(l.Order switch { ChannelOrder.Native => OrderNative, ChannelOrder.Custom => OrderCustom, _ => OrderUnspecified }));
        pb.WriteByte((byte)l.Channels);
        if (l.Order == ChannelOrder.Native) pb.WriteU32BE((uint)(l.Mask & 0x3FFFF) | (uint)(l.Mask >> (ChanLowFrequency2 - 18)) & 0xFC0000);
        else if (l.Order == ChannelOrder.Custom)
            foreach (int id in l.Map)
                pb.WriteByte((byte)(id is >= 0 and <= ChanTopBackRight ? id : id is >= ChanLowFrequency2 and <= ChanBottomFrontRight ? id - ChanLowFrequency2 + 18 :
                    id == ChannelLayout.ChanUnused ? 0xFE : 0xFF));
        WriteTag(TagAudio, ts, 0, Finish(pb, m));
    }

    /// <summary>aac_adtstoasc: strips an ADTS header, turning the first one into extradata.</summary>
    private ReadOnlySpan<byte> StripAdts(ReadOnlySpan<byte> d, CodecParameters par, Packet pkt)
    {
        if (d.Length < 7) throw SharpFFException.InvalidData("Input packet too small");
        int objectType = (d[2] >> 6) + 1, rate = d[2] >> 2 & 15, channels = (d[2] & 1) << 2 | d[3] >> 6, frames = (d[6] & 3) + 1;
        bool crc = (d[1] & 1) == 0;
        if (rate > 12) throw SharpFFException.InvalidData("Error parsing ADTS frame header!");
        if (crc && frames > 1) throw SharpFFException.NotSupported("Multiple RDBs per frame with CRC");
        int skip = crc ? 9 : 7;
        if (d.Length <= skip) throw SharpFFException.InvalidData("Input packet too small");
        if (!_adtsDone[pkt.StreamIndex])
        {
            int asc = objectType << 11 | rate << 7 | channels << 3, used = 0;
            byte[] pce = channels == 0 ? AdtsToAscFilter.CopyPce(d[skip..], out used) : [];
            skip += used;
            UpdateExtradata(par, [(byte)(asc >> 8), (byte)asc, .. pce], pkt);
            _adtsDone[pkt.StreamIndex] = true;
        }
        return d[skip..];
    }

    private void UpdateExtradata(CodecParameters par, byte[] extra, Packet pkt)
    {
        if (extra.Length == 0 || extra.AsSpan().SequenceEqual(par.ExtraData)) return;
        par.ExtraData = extra;
        WriteCodecHeader(par, pkt.Dts, pkt.StreamIndex);
    }

    public override void WritePacket(Packet pkt)
    {
        var par = Streams[pkt.StreamIndex].Par;
        var id = par.CodecId;
        int track = _track[pkt.StreamIndex];
        bool key = (pkt.Flags & PacketFlags.Key) != 0, extAudio = IsExtendedAudio(id, track), extVideo = IsExtendedVideo(id, track), nal = id is CodecId.H264 or CodecId.Hevc or CodecId.Vvc;
        int frameType = key ? FrameKey : FrameInter;
        long start = IO.Position;
        ReadOnlySpan<byte> data = pkt.Data;

        int headerSize = extAudio ? 5 : id switch
        {
            CodecId.Vp6f or CodecId.Vp6a or CodecId.Vp6 or CodecId.Aac => 2,
            CodecId.H264 or CodecId.Mpeg4 or CodecId.Hevc or CodecId.Av1 or CodecId.Vp9 or CodecId.Vvc => 5,
            _ => 1,
        };
        if (track != 0 && par.CodecType is MediaType.Video or MediaType.Audio && track != 0) headerSize += 2;
        if (extVideo && nal && pkt.Pts != pkt.Dts) headerSize += 3;

        if (id is CodecId.Aac or CodecId.H264 or CodecId.Mpeg4 or CodecId.Hevc or CodecId.Vvc or CodecId.Av1 or CodecId.Vp9 or CodecId.Opus or CodecId.Flac)
        {
            if (id == CodecId.Aac && data.Length > 2 && data[0] == 0xff && (data[1] & 0xf0) == 0xf0) data = StripAdts(data, par, pkt);
            if (!_checked[pkt.StreamIndex])
            {   // flv_check_bitstream: the first packet decides whether extract_extradata runs for the stream
                _checked[pkt.StreamIndex] = true;
                _extract[pkt.StreamIndex] = id is CodecId.H264 or CodecId.Mpeg4 or CodecId.Hevc or CodecId.Vvc or CodecId.Av1 && par.ExtraData.Length == 0;
            }
            if (_extract[pkt.StreamIndex] && ExtractExtradata.Extract(id, data) is { } found) UpdateExtradata(par, found, pkt);
            if (pkt.GetSideData(PacketSideDataType.NewExtradata) is { } extra) UpdateExtradata(par, extra, pkt);
            WriteMetadataPacket(par, pkt.Dts, pkt.StreamIndex);
        }
        if (_delay == FFConst.NoPts) _delay = -pkt.Dts;
        if (pkt.Dts < -_delay) throw SharpFFException.InvalidArgument("Packets are not in the proper order with respect to DTS");
        if ((nal || id is CodecId.Mpeg4 or CodecId.Av1 or CodecId.Vp9) && pkt.Pts == FFConst.NoPts) throw SharpFFException.InvalidArgument("Packet is missing PTS");
        uint ts = (uint)pkt.Dts;

        if (id is CodecId.H264 or CodecId.Mpeg4 or CodecId.Hevc && par.ExtraData.Length > 0 && par.ExtraData[0] != 1) data = ToMp4(data);
        else if (id == CodecId.Vvc && par.ExtraData.Length > 0 && (par.ExtraData[0] & 0xF8) != 0xF8) data = ToMp4(data);
        if (_lastTs[pkt.StreamIndex] < ts) _lastTs[pkt.StreamIndex] = ts;
        if (data.Length + headerSize >= 1 << 24) throw SharpFFException.InvalidArgument($"Too large packet with size {data.Length + headerSize} >= {1 << 24}");

        if (par.CodecType is MediaType.Data or MediaType.Subtitle) WriteData(par, ts, data);
        else
        {
            bool video = par.CodecType == MediaType.Video;
            IO.WriteByte((byte)(video ? TagVideo : TagAudio));
            IO.WriteU24BE((uint)(data.Length + headerSize));
            PutTimestamp(IO, ts);
            IO.WriteU24BE((uint)_reserved);
            if (extVideo)
            {
                int type = nal && pkt.Pts == pkt.Dts ? PacketCodedFramesX : PacketCodedFrames; // no composition time when it is 0
                PutExHeader(IO, IsExHeader, PacketMultitrack, type, frameType, id, track);
                if (nal && type == PacketCodedFrames) IO.WriteU24BE((uint)(pkt.Pts - pkt.Dts));
            }
            else if (extAudio) PutExHeader(IO, AudioExHeader, AudioPacketMultitrack, AudioPacketCodedFrames, 0, id, track);
            else if (track != 0) throw SharpFFException.InvalidArgument("Attempted to write legacy codec into extended flv track.");
            else
            {
                IO.WriteByte((byte)(video ? VideoTag(id) | frameType : AudioFlags(par)));
                switch (id)
                {
                    case CodecId.Vp6: IO.WriteByte(0); break;
                    case CodecId.Vp6f or CodecId.Vp6a:
                        IO.WriteByte(par.ExtraData.Length != 0 ? par.ExtraData[0] : (byte)((-par.Width & 15) << 4 | -par.Height & 15));
                        break;
                    case CodecId.Aac: IO.WriteByte(1); break;
                    case CodecId.H264 or CodecId.Mpeg4:
                        IO.WriteByte(1);
                        IO.WriteU24BE((uint)(pkt.Pts - pkt.Dts));
                        break;
                }
            }
            IO.Write(data);
            IO.WriteU32BE((uint)(data.Length + headerSize + 11));
            _duration = Math.Max(_duration, pkt.Pts + _delay + pkt.Duration);
        }

        if ((_flags & FlagKeyframeIndex) == 0) return;
        if (par.CodecType == MediaType.Video)
        {
            _videoSize += IO.Position - start;
            _lastTimestamp = pkt.Dts / 1000.0;
            if (key)
            {
                _lastKeyTimestamp = _lastTimestamp;
                _lastKeyLocation = start;
                _keyframes.Add((start, _lastTimestamp));
            }
        }
        else if (par.CodecType == MediaType.Audio) _audioSize += IO.Position - start;
    }

    private void WriteData(CodecParameters par, uint ts, ReadOnlySpan<byte> data)
    {
        if (par.CodecId != CodecId.Text)
        {
            WriteTag(TagMeta, ts, _reserved, data);
            return;
        }
        int z = data.IndexOf((byte)0);
        if (z >= 0) data = data[..z];
        if (data.Length > ushort.MaxValue) throw SharpFFException.InvalidArgument("Text packet is too long for FLV");
        using var m = new MemoryStream();
        using var pb = new IOWriter(m, leaveOpen: true);
        pb.WriteByte(Amf.String);
        PutString(pb, "onTextData");
        pb.WriteByte(Amf.MixedArray);
        pb.WriteU32BE(2);
        PutString(pb, "type");
        pb.WriteByte(Amf.String);
        PutString(pb, "Text");
        PutString(pb, "text");
        pb.WriteByte(Amf.String);
        pb.WriteU16BE((ushort)data.Length);
        pb.Write(data);
        PutEnd(pb);
        WriteTag(TagMeta, ts, _reserved, Finish(pb, m));
    }

    public override void WriteTrailer()
    {
        bool index = (_flags & FlagKeyframeIndex) != 0;
        if (index && !IO.CanSeek)
        {   // C ends with success as well (after some bytes that belong into the header)
            Log.Warn("The keyframe index needs a seekable output");
            index = false;
        }
        if (index)
        {
            long pos = IO.Position;
            PatchDouble(_videoSizeOffset, _videoSize);
            PatchDouble(_audioSizeOffset, _audioSize);
            PatchDouble(_lastTimestampOffset, _lastTimestamp);
            PatchDouble(_lastKeyTimestampOffset, _lastKeyTimestamp);
            _indexSize = _keyframes.Count * 9L * 2 + 10 + 2 + 13 + 2 + 5 + 3;
            PatchDouble(_lastKeyLocationOffset, _lastKeyLocation);
            IO.Seek(pos);
            ShiftData();
            IO.Seek(_keyframesInfoOffset);
            PutString(IO, "filepositions");
            IO.WriteByte(Amf.Array);
            IO.WriteU32BE((uint)_keyframes.Count);
            foreach (var k in _keyframes) PutDouble(IO, k.Position + _indexSize);
            PutString(IO, "times");
            IO.WriteByte(Amf.Array);
            IO.WriteU32BE((uint)_keyframes.Count);
            foreach (var k in _keyframes) PutDouble(IO, k.Time);
            PutEnd(IO);
            IO.Seek(pos + _indexSize);
        }
        if ((_flags & FlagNoSequenceEnd) == 0)
            foreach (var st in Streams)
                if (st.Par.CodecId is CodecId.H264 or CodecId.Mpeg4) WriteTag(TagVideo, _lastTs[st.Index], 0, [(byte)(VideoTag(st.Par.CodecId) | FrameKey), 2, 0, 0, 0]);
        if (!IO.CanSeek) return;
        long size = IO.Position;
        if (index) PatchDouble(_dataSizeOffset, size - _dataStart);
        if ((_flags & (FlagNoMetadata | FlagNoDurationFilesize)) == 0)
        {
            PatchDouble(_durationOffset, _duration / 1000.0);
            PatchDouble(_filesizeOffset, size);
        }
        IO.Seek(size);
    }

    private void PatchDouble(long pos, double value)
    {
        IO.Seek(pos);
        PutDouble(IO, value);
    }

    /// <summary>shift_data: makes room for the keyframe index inside the metadata tag.</summary>
    private void ShiftData()
    {
        IO.Flush();
        long pos = IO.Position;
        var buf = new byte[1 << 16];
        using (var f = new FileStream(Url.StartsWith("file:", StringComparison.Ordinal) ? Url[5..] : Url, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 0))
            while (pos > _keyframesInfoOffset)
            {
                int n = (int)Math.Min(buf.Length, pos - _keyframesInfoOffset);
                pos -= n;
                f.Position = pos;
                f.ReadExactly(buf, 0, n);
                IO.Seek(pos + _indexSize);
                IO.Write(buf.AsSpan(0, n));
                IO.Flush();
            }
        IO.Seek(_metadataSizePos);
        IO.WriteU24BE((uint)(_metadataTotalSize + _indexSize));
        IO.Seek(_metadataTotalSizePos + _indexSize);
        IO.WriteU32BE((uint)(_metadataTotalSize + 11 + _indexSize));
    }

    // ---------------------------------------------------------------- AMF

    private static void PutString(IOWriter pb, string s)
    {
        pb.WriteU16BE((ushort)Encoding.UTF8.GetByteCount(s));
        pb.WriteUtf8(s);
    }

    private static void PutDouble(IOWriter pb, double d)
    {
        pb.WriteByte(Amf.Number);
        pb.WriteU64BE(BitConverter.DoubleToUInt64Bits(d));
    }

    private static void PutEnd(IOWriter pb)
    {
        pb.WriteU16BE(0);
        pb.WriteByte(Amf.ObjectEnd);
    }
}
