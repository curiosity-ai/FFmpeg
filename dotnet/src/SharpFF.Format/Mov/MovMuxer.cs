// Port of the setup and the trailer of libavformat/movenc.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using SharpFF.Codec;
using SharpFF.Codec.Pcm;
using SharpFF.Codec.Vorbis;
using SharpFF.Format.Mux;
using SharpFF.Format.Riff;
using SharpFF.Util;

namespace SharpFF.Format.Mov;

/// <summary>
/// The mov, mp4, 3gp, 3g2, psp, ipod, ismv and f4v muxers. Not implemented: IAMF, HEIF, RTP hint tracks,
/// the live smooth streaming manifest and TTML paragraphs.
/// </summary>
internal sealed partial class MovMuxer(MovMuxer.Mode mode) : Muxer
{
    internal enum Mode { Mp4 = 1, Mov = 2, Tgp = 4, Psp = 8, Tg2 = 0x10, Ipod = 0x20, Ism = 0x40, F4v = 0x80, Avif = 0x100 }

    [Flags]
    private enum MovFlags
    {
        RtpHint = 1, Fragment = 1 << 1, EmptyMoov = 1 << 2, FragKeyframe = 1 << 3, SeparateMoof = 1 << 4, FragCustom = 1 << 5, Isml = 1 << 6, FastStart = 1 << 7,
        OmitTfhdOffset = 1 << 8, DisableChpl = 1 << 9, DefaultBaseMoof = 1 << 10, Dash = 1 << 11, FragDiscont = 1 << 12, DelayMoov = 1 << 13, GlobalSidx = 1 << 14,
        WriteColr = 1 << 15, WriteGama = 1 << 16, UseMdta = 1 << 17, SkipTrailer = 1 << 18, NegativeCtsOffsets = 1 << 19, FragEveryFrame = 1 << 20, SkipSidx = 1 << 21,
        Cmaf = 1 << 22, PreferIcc = 1 << 23, HybridFragmented = 1 << 24,
    }

    private const uint Sync = 1, PartialSync = 2, Disposable = 4, EndTrun = 8;

    /// <summary>MOVIentry.</summary>
    private struct SampleEntry
    {
        public long Pos, Dts, Pts;
        /// <summary>Samples in the packet; and in the chunk, when it starts one (ChunkNum is not 0).</summary>
        public int Samples, SamplesInChunk, ChunkNum, StsdIndex, Cts;
        public uint Size, Flags;
    }

    private struct FragmentInfo
    {
        public long Offset, Time, TfraTime, Duration, TfrfOffset;
        public int Size;
    }

    /// <summary>MOVTrack.</summary>
    private sealed class Track
    {
        public Mode Mode;
        public CodecParameters Par = null!;
        public MediaStream? St;
        public TrackEncryption? Encryption;
        public uint Tag, Timescale, TimecodeFlags;
        public MoreVideo.ApvConfig? Apv;
        public List<byte[]> ExtraData = [[]];
        public int StsdIndex, EntryVersion, Entry, ChunkCount, SampleSize, Height, HasKeyframes, Language, TrackId, Frames;
        public long SampleCount, Time, TrackDuration, DataOffset;
        public long StartDts = FFConst.NoPts, StartCts = FFConst.NoPts, EndPts = FFConst.NoPts, ElstEndPts, DtsShift = FFConst.NoPts, StartDelay;
        public SampleEntry[] Cluster = [];
        public bool AudioVbr, HasDisposable, Ctts, Stps, Enabled, HasEditList, MultichannelAsMono, MonoAsFc, UnalignedRgb, PaletteDone;
        public bool FragDiscont, EndReliable, EndTrimmed, LastIsSubtitleEnd, StartDtsExplicit, DtsShiftFinal;
        public uint[] Palette = new uint[256];
        public readonly List<int> Sources = [];
        public readonly List<(uint Tag, List<int> Ids)> References = [];
        public Eac3Info? Eac3;
        public VorbisPacketParser? Vorbis;
        public Packet? Cover;
        public IamfTrack? Iamf;
        public FragmentBounds? Bounds;
        // VC-1 headers
        public bool Vc1PacketSeq, Vc1PacketEntry, Vc1Slices, Vc1FirstSeq, Vc1FirstEntry, Vc1FirstSeen, Vc1FirstFragWritten;
        // fragments
        public DynBuffer? Mdat;
        public int EntriesFlushed, WrittenCount;
        public SampleEntry[] Written = [];
        public readonly List<FragmentInfo> Fragments = [];
        public long DefaultDuration, DefaultSize;
        public uint DefaultFlags;
        public (long Wallclock, int Flags) Prft;

        public byte[] Vos => ExtraData[StsdIndex];
        public Span<SampleEntry> Entries => Cluster.AsSpan(0, Entry);
    }

    private readonly Mode _mode = mode;
    private readonly DynBuffer _box = new(), _units = new();
    private readonly List<Track> _tracks = [];
    /// <summary>The track of every stream. The streams of IAMF groups share one; the tracks of streams come before the others.</summary>
    private Track[] _streamTracks = [];
    private int _streamTrackCount;
    private readonly List<Range> _nals = [];
    private readonly Packet _pkt = new();
    private MovFlags _flags;
    private int _strict, _writeBtrt, _useEditList, _metaTimecodes, _chapterTrack, _reservedMoovSize, _fragmentNumber, _fragInterleave, _maxFragmentSize, _lookahead, _writePrft;
    private long _maxFragmentDuration, _minFragmentDuration, _time, _movieTimescale, _mdatPos, _mdatSize, _reservedHeaderPos;
    private bool _trackIdsOk, _moovWritten, _perStreamGrouping, _durationWarned;
    private DynBuffer? _mdat;
    private SharpFFException? _flushError;

    public override bool TsNegative => _mode is not (Mode.F4v or Mode.Avif);

    private bool Has(MovFlags f) => (_flags & f) != 0;

    private static readonly (string Name, MovFlags Flag)[] s_flagNames =
    [
        ("cmaf", MovFlags.Cmaf), ("dash", MovFlags.Dash), ("default_base_moof", MovFlags.DefaultBaseMoof), ("delay_moov", MovFlags.DelayMoov), ("disable_chpl", MovFlags.DisableChpl),
        ("empty_moov", MovFlags.EmptyMoov), ("faststart", MovFlags.FastStart), ("frag_custom", MovFlags.FragCustom), ("frag_discont", MovFlags.FragDiscont),
        ("frag_every_frame", MovFlags.FragEveryFrame), ("frag_keyframe", MovFlags.FragKeyframe), ("global_sidx", MovFlags.GlobalSidx), ("isml", MovFlags.Isml),
        ("negative_cts_offsets", MovFlags.NegativeCtsOffsets), ("omit_tfhd_offset", MovFlags.OmitTfhdOffset), ("prefer_icc", MovFlags.PreferIcc), ("rtphint", MovFlags.RtpHint),
        ("separate_moof", MovFlags.SeparateMoof), ("skip_sidx", MovFlags.SkipSidx), ("skip_trailer", MovFlags.SkipTrailer), ("use_metadata_tags", MovFlags.UseMdta),
        ("write_colr", MovFlags.WriteColr), ("write_gama", MovFlags.WriteGama), ("hybrid_fragmented", MovFlags.HybridFragmented),
    ];

    private static MovFlags ParseFlags(string s)
    {
        MovFlags flags = 0;
        for (int i = 0; i < s.Length;)
        {
            char sign = s[i] is '+' or '-' ? s[i++] : '\0';
            int end = s.AsSpan(i).IndexOfAny('+', '-');
            end = end < 0 ? s.Length : i + end;
            string name = s[i..end];
            int k = Array.FindIndex(s_flagNames, f => f.Name == name);
            MovFlags f = k >= 0 ? s_flagNames[k].Flag : int.TryParse(name, out int n) ? (MovFlags)n : throw SharpFFException.InvalidArgument($"Undefined constant or missing '(' in '{name}'");
            flags = sign switch { '+' => flags | f, '-' => flags & ~f, _ => f };
            i = end;
        }
        return flags;
    }

    /// <summary>mov_init.</summary>
    private void Init()
    {
        _strict = !Options.TryGetValue("strict", out var strict) ? 0 : strict switch { "very" => 2, "strict" => 1, "normal" => 0, "unofficial" => -1, "experimental" => -2, _ => int.Parse(strict, CultureInfo.InvariantCulture) };
        _flags = ParseFlags(Options.GetValueOrDefault("movflags", ""));
        _maxFragmentDuration = Options.GetInt("frag_duration", 0);
        _minFragmentDuration = Options.GetInt("min_frag_duration", 0);
        _maxFragmentSize = Options.GetInt("frag_size", 0);
        _fragInterleave = Options.GetInt("frag_interleave", 0);
        _fragmentNumber = Options.GetInt("fragment_index", 1);
        _lookahead = Options.GetInt("ism_lookahead", 0);
        _reservedMoovSize = Options.GetInt("moov_size", 0);
        _movieTimescale = Options.GetInt("movie_timescale", 0);
        _useEditList = Options.GetInt("use_editlist", -1);
        _writeBtrt = Options.GetInt("write_btrt", -1);
        _writePrft = Options.GetValueOrDefault("write_prft", "0") switch { "pts" => 2, "wallclock" => 1, var s => int.Parse(s, CultureInfo.InvariantCulture) };
        if (Has(MovFlags.RtpHint | MovFlags.Isml)) throw SharpFFException.NotSupported("RTP hint tracks and live smooth streaming are not implemented");

        if (Has(MovFlags.DelayMoov)) _flags |= MovFlags.EmptyMoov;
        if (_mode == Mode.Avif) InitAvif();
        if (_mode != Mode.Avif && (_maxFragmentDuration != 0 || _maxFragmentSize != 0 || Has(MovFlags.EmptyMoov | MovFlags.FragKeyframe | MovFlags.FragCustom | MovFlags.FragEveryFrame))) _flags |= MovFlags.Fragment;
        if (Has(MovFlags.HybridFragmented) && Has(MovFlags.FastStart)) throw SharpFFException.InvalidArgument("Setting both hybrid_fragmented and faststart is not supported.");
        if (Has(MovFlags.HybridFragmented)) _flags |= MovFlags.Fragment;
        if (_mode == Mode.Ism) _flags |= MovFlags.EmptyMoov | MovFlags.SeparateMoof | MovFlags.Fragment | MovFlags.NegativeCtsOffsets;
        if (Segmented && Has(MovFlags.GlobalSidx)) _flags = _flags & ~MovFlags.GlobalSidx | MovFlags.SkipSidx;
        if (Segmented) _flags &= ~MovFlags.HybridFragmented;
        if (Has(MovFlags.Dash)) _flags |= MovFlags.Fragment | MovFlags.EmptyMoov | MovFlags.DefaultBaseMoof;
        if (Has(MovFlags.Cmaf)) _flags |= MovFlags.Fragment | MovFlags.EmptyMoov | MovFlags.DefaultBaseMoof | MovFlags.NegativeCtsOffsets;
        if (Has(MovFlags.GlobalSidx) && Has(MovFlags.Fragment) && !Has(MovFlags.OmitTfhdOffset | MovFlags.HybridFragmented) && _mode != Mode.Ism) _flags |= MovFlags.DefaultBaseMoof;
        if (Has(MovFlags.GlobalSidx)) _flags &= ~MovFlags.SkipSidx;
        if (Has(MovFlags.FastStart)) _reservedMoovSize = -1;
        if (_useEditList < 0) _useEditList = Has(MovFlags.Fragment) && !Has(MovFlags.DelayMoov) && AvoidNegativeTs is < 0 or 2 ? 0 : 1;
        if (Has(MovFlags.EmptyMoov) && !Has(MovFlags.DelayMoov) && _useEditList != 0) Log.Warn("No meaningful edit list will be written when using empty_moov without delay_moov");
        if (Has(MovFlags.Cmaf) && _useEditList != 0) _flags &= ~MovFlags.NegativeCtsOffsets;
        if (_useEditList == 0 && AvoidNegativeTs < 0 && !Has(MovFlags.NegativeCtsOffsets)) AvoidNegativeTs = 2;
        InitEncryption();
        if (_encrypt && Has(MovFlags.Fragment) && Has(MovFlags.OmitTfhdOffset) && _mode != Mode.Ism) _flags |= MovFlags.DefaultBaseMoof;
        if (Has(MovFlags.DefaultBaseMoof)) _flags &= ~MovFlags.OmitTfhdOffset;
        if (_fragInterleave != 0 && Has(MovFlags.OmitTfhdOffset | MovFlags.SeparateMoof))
            throw SharpFFException.InvalidArgument("Sample interleaving in fragments is mutually exclusive with omit_tfhd_offset and separate_moof");
        if (!IO.CanSeek && (!Has(MovFlags.Fragment) || _lookahead != 0)) throw SharpFFException.InvalidArgument("muxer does not support non seekable output");
        if (_writeBtrt < 0) _writeBtrt = _mode == Mode.Mp4 ? 1 : 0;

        CreateStreamTracks();
        var scale = new Rational(0, 1);
        foreach (var st in Streams)
        {
            if (IsCover(st) || st.Par.CodecId == CodecId.Timed_id3) continue;
            long lcm = scale.Den / Math.Max(1, MathUtil.Gcd(scale.Den, st.TimeBase.Den)) * st.TimeBase.Den;
            scale = lcm < int.MaxValue ? new((int)MathUtil.Gcd(scale.Num, st.TimeBase.Num), (int)lcm) : new(1, 0);
        }
        if (_movieTimescale == 0) _movieTimescale = Math.Max(scale.Den, 1000);
        if (Chapters.Count != 0 && _mode is Mode.Mp4 or Mode.Mov or Mode.Ipod) _chapterTrack = AddTrack();
        int tmcd = Options.GetInt("write_tmcd", -1);
        if (tmcd == 1 || tmcd == -1 && _mode is Mode.Mov or Mode.Mp4)
        {
            foreach (var st in Streams) if (st.Par.CodecType == MediaType.Video && FindTimecode(st) is not null) _metaTimecodes++;
            if (_metaTimecodes != 0 && Streams.Exists(static s => s.Par.CodecTag == Fcc("tmcd")))
            {
                Log.Warn("You requested a copy of the original timecode track so timecode metadata are now ignored");
                _metaTimecodes = 0;
            }
        }
        for (int i = 0; i < Streams.Count; i++) if (Streams[i].Par.CodecId != CodecId.Timed_id3) InitTrack(_streamTracks[i], i);
        LinkGroups();
        for (int i = 0; i < Streams.Count; i++) if (Streams[i].Par.CodecTag == Fcc("tmcd")) _streamTracks[i].Sources.Add(0);
        EnableTracks();
    }

    private int AddTrack()
    {
        _tracks.Add(new() { StartDts = 0, StartCts = 0, EndPts = 0, DtsShift = 0 }); // these tracks have no stream: all their times count from 0
        return _tracks.Count - 1;
    }

    /// <summary>mov_init_track.</summary>
    private void InitTrack(Track t, int index)
    {
        var st = Streams[index];
        var par = st.Par;
        var id = par.CodecId;
        string lang = Meta.Get(st.Metadata, "language") ?? "";
        int n = lang.AsSpan().IndexOfAny(',', '-');
        if (n >= 0) lang = lang[..n];
        t.Language = lang.Length < 4 ? PackLanguage(lang.ToLowerInvariant()) : -1;
        if (t.Language < 0) t.Language = Undefined;
        t.Mode = _mode;
        if (_mode == Mode.Mp4 && _strict >= 1 && id == CodecId.Mp3 && Upper(par.CodecTag) == Fcc(".MP3")) par.CodecTag = Fcc("mp4a");
        if (t.Tag == 0) t.Tag = FindTag(t);
        if (t.Tag == 0) throw SharpFFException.InvalidArgument($"Could not find tag for codec {CodecDescriptors.GetName(id)} in stream #{index}, codec not currently supported in container");
        int scale = Options.GetInt("video_track_timescale", 0);
        switch (par.CodecType)
        {
            case MediaType.Video:
                if ((t.Tag & 0xffff) == ('m' | 'x' << 8) && (char)(t.Tag >> 16) is >= '3' and <= '5' && t.Tag >> 24 is 'p' or 'n')
                {
                    if (par.Width != 720 || par.Height is not (608 or 512)) throw SharpFFException.InvalidArgument("D-10/IMX must use 720x608 or 720x512 video resolution");
                    t.Height = t.Tag >> 24 == 'n' ? 486 : 576;
                }
                if (scale != 0) t.Timescale = (uint)scale;
                else
                {
                    t.Timescale = (uint)st.TimeBase.Den;
                    while (t.Timescale < 10000) t.Timescale *= 2;
                }
                if (par.Width > 65535 || par.Height > 65535) throw SharpFFException.InvalidArgument($"Resolution {par.Width}x{par.Height} too large for mov/mp4");
                if (_mode == Mode.Mov && t.Timescale > 100000)
                    Log.Warn("WARNING codec timebase is very high. If duration is too long,\nfile may not be playable by quicktime. Specify a shorter timebase\nor choose different container.");
                if (_mode == Mode.Mov && id == CodecId.Rawvideo && t.Tag == Fcc("raw "))
                    t.UnalignedRgb = par.PixelFormat is PixelFormat.Rgb24 or PixelFormat.Bgr24 or PixelFormat.Pal8 or PixelFormat.Gray or PixelFormat.Monow or PixelFormat.Monob
                        || par.PixelFormat == PixelFormat.None && par.BitsPerCodedSample == 1;
                if (id == CodecId.Vp9 && _mode != Mode.Mp4) throw SharpFFException.InvalidArgument("vp9 only supported in MP4.");
                if (id == CodecId.Av1 && _mode is not (Mode.Mp4 or Mode.Avif)) throw SharpFFException.InvalidArgument("av1 only supported in MP4 and AVIF.");
                if (id == CodecId.Vp8) throw SharpFFException.NotSupported("VP8 muxing is currently not supported.");
                if (IsCover(st)) t.Cover = new();
                break;
            case MediaType.Audio:
                InitAudio(t, index);
                break;
            case MediaType.Subtitle:
                t.Timescale = (uint)st.TimeBase.Den;
                if (id == CodecId.Ttml)
                {
                    if (par.ExtraData.AsSpan().StartsWith("lavc-ttml-"u8)) throw SharpFFException.NotSupported("TTML paragraphs are not implemented");
                    if (_mode != Mode.Ism && par.CodecTag == Fcc("dfxp") && _strict > -1)
                        throw SharpFFException.InvalidArgument("ISMV style TTML support with the 'dfxp' tag in non-ISMV formats is not officially supported. Add '-strict unofficial' if you want to use it.");
                }
                break;
            case MediaType.Data:
                t.Timescale = (uint)st.TimeBase.Den;
                if (t.Tag == Fcc("tmcd") && par.ExtraData.Length >= 8) t.TimecodeFlags = BinaryPrimitives.ReadUInt32BigEndian(par.ExtraData.AsSpan(4));
                break;
            default:
                t.Timescale = (uint)_movieTimescale;
                break;
        }
        if (t.Height == 0) t.Height = par.Height;
        if (_mode == Mode.Ism && (par.CodecType != MediaType.Video || scale == 0)) t.Timescale = 10000000;
        st.SetTimeBase(1, (int)t.Timescale);
        InitEncryption(t);
    }

    private void InitAudio(Track t, int index)
    {
        var par = t.Par;
        var id = par.CodecId;
        int bits = AudioUtil.BitsPerSample(id);
        t.Timescale = (uint)par.SampleRate;
        if (id is CodecId.Amr_nb or CodecId.Amr_wb)
        {
            if (par.ChannelLayout.Channels != 1) throw SharpFFException.InvalidArgument($"track {index}: AMR requires mono audio");
            t.AudioVbr = true;
        }
        else if (par.FrameSize == 0 && bits == 0)
        {
            Log.Warn($"track {index}: codec frame size is not set");
            t.AudioVbr = true;
        }
        else if (id is CodecId.Adpcm_ms or CodecId.Adpcm_ima_wav or CodecId.Ilbc)
        {
            if (par.BlockAlign <= 0) throw SharpFFException.InvalidArgument($"track {index}: codec block align is not set for adpcm");
            t.SampleSize = par.BlockAlign;
            if (par.FrameSize == 0 && (par.FrameSize = AudioUtil.FrameDuration(par, par.BlockAlign)) == 0)
                throw SharpFFException.InvalidData($"track {index}: cannot derive samples per block (block align {par.BlockAlign}, coded bits per sample {par.BitsPerCodedSample})");
        }
        else if (par.FrameSize > 1) t.AudioVbr = true;
        else t.SampleSize = (bits >> 3) * par.ChannelLayout.Channels;
        if (id is CodecId.Ilbc or CodecId.Adpcm_ima_qt) t.AudioVbr = true;
        if (_mode != Mode.Mov && id == CodecId.Mp3 && t.Timescale < 16000)
        {
            if (_strict >= 0) throw SharpFFException.InvalidArgument($"track {index}: muxing mp3 at {par.SampleRate}hz is not standard, to mux anyway set strict to -1");
            Log.Warn($"track {index}: muxing mp3 at {par.SampleRate}hz is not standard in MP4");
        }
        if (id is CodecId.Flac or CodecId.Truehd)
        {
            string name = CodecDescriptors.GetName(id);
            if (_mode != Mode.Mp4) throw SharpFFException.InvalidArgument($"{name} only supported in MP4.");
            if (id == CodecId.Truehd && _strict > -2) throw SharpFFException.InvalidArgument($"{name} in MP4 support is experimental, add '-strict -2' if you want to use it.");
        }
    }

    /// <summary>enable_tracks.</summary>
    private void EnableTracks()
    {
        foreach (var type in (ReadOnlySpan<MediaType>)[MediaType.Video, MediaType.Audio, MediaType.Subtitle])
        {
            Track? first = null;
            int enabled = 0;
            foreach (var t in _tracks.Take(_streamTrackCount))
            {
                if (t.Par.CodecType != type || IsCover(t.St)) continue;
                first ??= t;
                if ((t.St!.Disposition & Disposition.Default) == 0) continue;
                t.Enabled = true;
                enabled++;
            }
            if (enabled > 1) _perStreamGrouping = true;
            if (enabled == 0 && first is not null) first.Enabled = true;
        }
        foreach (var t in _tracks.Take(_streamTrackCount)) if (t.St is { } st && !IsCover(st) && st.Par.CodecType != MediaType.Unknown && (st.Disposition & Disposition.Default) != 0) t.Enabled = true;
    }

    // Codec tags

    private static CodecTag T(CodecId id, string tag) => new(id, Fcc(tag));

    private static readonly CodecTag[] s_mp4Tags =
    [
        T(CodecId.Mp3, ".mp3"), T(CodecId.Mpeg4, "mp4v"), T(CodecId.H264, "avc1"), T(CodecId.H264, "avc3"), T(CodecId.Hevc, "hev1"), T(CodecId.Hevc, "hvc1"), T(CodecId.Hevc, "dvh1"),
        T(CodecId.Vvc, "vvc1"), T(CodecId.Vvc, "vvi1"), T(CodecId.Evc, "evc1"), T(CodecId.Lcevc, "lvc1"), T(CodecId.Apv, "apv1"), T(CodecId.Mpeg2video, "mp4v"), T(CodecId.Mpeg1video, "mp4v"),
        T(CodecId.Mjpeg, "mp4v"), T(CodecId.Png, "mp4v"), T(CodecId.Jpeg2000, "mp4v"), T(CodecId.Vc1, "vc-1"), T(CodecId.Dirac, "drac"), T(CodecId.Tscc2, "mp4v"), T(CodecId.Vp9, "vp09"),
        T(CodecId.Av1, "av01"), T(CodecId.Av1, "dav1"), T(CodecId.Aac, "mp4a"), T(CodecId.Apple_apac, "apac"), T(CodecId.Alac, "alac"), T(CodecId.Mp4als, "mp4a"), T(CodecId.Mp3, "mp4a"),
        T(CodecId.Mp2, "mp4a"), T(CodecId.Ac3, "ac-3"), T(CodecId.Eac3, "ec-3"), T(CodecId.Dts, "mp4a"), T(CodecId.Truehd, "mlpa"), T(CodecId.Flac, "fLaC"), T(CodecId.Opus, "Opus"),
        T(CodecId.Vorbis, "mp4a"), T(CodecId.Qcelp, "mp4a"), T(CodecId.Evrc, "mp4a"), T(CodecId.Dvd_subtitle, "mp4s"), T(CodecId.Mov_text, "tx3g"), T(CodecId.Bin_data, "gpmd"),
        T(CodecId.Bin_data, "djmd"), T(CodecId.Bin_data, "dbgi"), T(CodecId.Mpegh_3d_audio, "mhm1"), T(CodecId.Ttml, "stpp"), T(CodecId.Ttml, "dfxp"), T(CodecId.Ffv1, "FFV1"),
        T(CodecId.Pcm_s16be, "ipcm"), T(CodecId.Pcm_s16le, "ipcm"), T(CodecId.Pcm_s24be, "ipcm"), T(CodecId.Pcm_s24le, "ipcm"), T(CodecId.Pcm_s32be, "ipcm"), T(CodecId.Pcm_s32le, "ipcm"),
        T(CodecId.Pcm_f32be, "fpcm"), T(CodecId.Pcm_f32le, "fpcm"), T(CodecId.Pcm_f64be, "fpcm"), T(CodecId.Pcm_f64le, "fpcm"), T(CodecId.Avs3, "avs3"),
    ];
    private static readonly CodecTag[] s_3gpTags =
        [T(CodecId.H263, "s263"), T(CodecId.H264, "avc1"), T(CodecId.Mpeg4, "mp4v"), T(CodecId.Aac, "mp4a"), T(CodecId.Amr_nb, "samr"), T(CodecId.Amr_wb, "sawb"), T(CodecId.Mov_text, "tx3g")];
    private static readonly CodecTag[] s_ismTags = [T(CodecId.Wmapro, "wma "), T(CodecId.Ttml, "dfxp")];
    private static readonly CodecTag[] s_ipodTags =
        [T(CodecId.H264, "avc1"), T(CodecId.Mpeg4, "mp4v"), T(CodecId.Aac, "mp4a"), T(CodecId.Alac, "alac"), T(CodecId.Ac3, "ac-3"), T(CodecId.Mov_text, "tx3g"), T(CodecId.Mov_text, "text")];
    private static readonly CodecTag[] s_f4vTags = [T(CodecId.Mp3, ".mp3"), T(CodecId.Aac, "mp4a"), T(CodecId.H264, "avc1"), T(CodecId.Vp6a, "VP6A"), T(CodecId.Vp6f, "VP6F")];

    private static readonly CodecTag[] s_avifTags = [T(CodecId.Av1, "av01")];

    private static uint Upper(uint tag)
    {
        for (int i = 0; i < 32; i += 8) if ((tag >> i & 0xff) is >= 'a' and <= 'z') tag -= 0x20u << i;
        return tag;
    }

    /// <summary>AVOutputFormat.codec_tag.</summary>
    private static readonly CodecTag[] s_pspTags = s_mp4Tags[1..], s_ismvTags = [.. s_mp4Tags[1..], .. s_ismTags], s_movTags = [.. IsomTables.VideoTags, .. IsomTables.AudioTags, .. IsomTables.SubtitleTags];
    private CodecTag[] Tags => _mode switch
    {
        Mode.Mp4 => s_mp4Tags,
        Mode.Psp => s_pspTags,
        Mode.Ism => s_ismvTags,
        Mode.Tgp or Mode.Tg2 => s_3gpTags,
        Mode.Ipod => s_ipodTags,
        Mode.F4v => s_f4vTags,
        Mode.Avif => s_avifTags,
        _ => s_movTags,
    };

    internal override CodecTag[][] TagTables => _mode == Mode.Mov ? [IsomTables.VideoTags, IsomTables.AudioTags, IsomTables.SubtitleTags] : [Tags];

    /// <summary>mov_find_codec_tag.</summary>
    private uint FindTag(Track t)
    {
        if (IsCover(t.St)) return t.Par.CodecId switch { CodecId.Mjpeg => 0xD, CodecId.Png => 0xE, CodecId.Bmp => 0x1B, _ => 0 };
        if (_mode == Mode.Ipod && Path.GetExtension(Url).ToLowerInvariant() is not (".m4a" or ".m4v" or ".m4b")) Log.Warn("Warning, extension is not .m4a nor .m4v Quicktime/Ipod might not play the file");
        t.Par.CodecTag = RiffTags.ResolveMuxTag(Tags, t.Par);
        if (_mode == Mode.Mov) return QuickTimeTag(t);
        foreach (var (id, tag) in Tags) if (id == t.Par.CodecId && Upper(tag) == Upper(t.Par.CodecTag)) return tag;
        return 0;
    }

    // Header

    public override void WriteHeader()
    {
        Init();
        for (int i = 0; i < _streamTrackCount; i++)
        {
            var t = _tracks[i];
            if (t.Par.ExtraData.Length != 0)
            {
                if (t.Par.CodecId == CodecId.Dvd_subtitle) DvdSubtitleInfo(t);
                else if (!IsAvci(t.Tag) && t.Par.CodecId != CodecId.Dnxhd) t.ExtraData[0] = t.Par.ExtraData;
            }
            if (!IsMono(t)) continue;
            int mono = 0;
            for (int j = 0; j < _streamTrackCount; j++)
            {
                var o = _tracks[j];
                if (j == i || o.Par.CodecType != MediaType.Audio) continue;
                bool otherMono = IsMono(o);
                if (o.Par.ChannelLayout.Channels != 1 || otherMono) mono = -1;
                if (!otherMono && o.Par.ChannelLayout.Channels == 1 && mono >= 0) mono++;
                if (otherMono && o.Language == t.Language && o.Tag == t.Tag) t.MultichannelAsMono = true;
            }
            t.MonoAsFc = mono > 0;
        }
        if (!Has(MovFlags.DelayMoov) || Has(MovFlags.HybridFragmented)) WriteIdentification(_box.IO);
        FlushBox();
        if (_reservedMoovSize != 0)
        {
            _reservedHeaderPos = IO.Position;
            if (_reservedMoovSize > 0) Fill(IO, _reservedMoovSize);
        }
        if (Has(MovFlags.Fragment))
        {
            if (!Has(MovFlags.FragKeyframe | MovFlags.FragCustom | MovFlags.FragEveryFrame) && _maxFragmentDuration == 0 && _maxFragmentSize == 0) _flags |= MovFlags.FragKeyframe;
            if (Has(MovFlags.HybridFragmented))
            {
                string free = _mode == Mode.Mov ? "wide" : "free";
                IO.WriteU32BE(8);
                IO.WriteTag(free);
                _mdatPos = IO.Position;
                long pos = Begin(_box.IO, free);
                WriteIdentification(_box.IO);
                End(_box.IO, pos);
                FlushBox();
            }
        }
        else if (_mode != Mode.Avif)
        {
            if (Has(MovFlags.FastStart)) _reservedHeaderPos = IO.Position;
            IO.WriteU32BE(8);
            IO.WriteTag(_mode == Mode.Mov ? "wide" : "free");
            _mdatPos = IO.Position;
            IO.WriteU32BE(0);
            IO.WriteTag("mdat");
        }

        if (Meta.Get(Metadata, "creation_time") is { } time)
        {
            if (DateTime.TryParse(time, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var date)) _time = (date - DateTime.UnixEpoch).Ticks / TimeSpan.TicksPerSecond;
            else Log.Warn($"Failed to parse creation_time {time}");
            if (_time != 0) _time += 0x7C25B080; // since 1904
        }
        if (_chapterTrack != 0) CreateChapterTrack();
        if (_metaTimecodes != 0)
            for (int i = 0, n = _streamTrackCount; i < n; i++)
                if (_tracks[i].Par.CodecType == MediaType.Video && FindTimecode(_tracks[i].St!) is { } tc) CreateTimecodeTrack(i, tc);
        if (Has(MovFlags.EmptyMoov) && !Has(MovFlags.DelayMoov))
        {
            WriteMoovTo(IO);
            _moovWritten = true;
            MoovEnd = IO.Position;
            if (Has(MovFlags.GlobalSidx)) _reservedHeaderPos = IO.Position;
        }
    }

    private static bool IsMono(Track t) => t.Par.CodecType == MediaType.Audio && t.Par.ChannelLayout is { Channels: 1 } l && l.Order != ChannelOrder.Unspecified && l.ChannelAt(0) == 2;

    private void FlushBox()
    {
        IO.Write(_box.Data);
        _box.Reset();
    }

    /// <summary>mov_create_dvd_sub_decoder_specific_info.</summary>
    private static void DvdSubtitleInfo(Track t)
    {
        int width = 720, height = 480;
        bool palette = false, size = false;
        foreach (var line in Encoding.Latin1.GetString(t.Par.ExtraData).Split('\0')[0].Split(['\n', '\r'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.StartsWith("palette:", StringComparison.Ordinal))
            {
                var d = new byte[64];
                int i = 0;
                foreach (var s in line[8..].Split(',').Take(16))
                {
                    var h = s.AsSpan().TrimStart();
                    int n = 0;
                    while (n < h.Length && n < 6 && char.IsAsciiHexDigit(h[n])) n++;
                    if (n == 0) break;
                    uint rgb = uint.Parse(h[..n], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                    int r = (int)(rgb >> 16 & 0xff), g = (int)(rgb >> 8 & 0xff), b = (int)(rgb & 0xff);
                    d[i * 4 + 1] = MathUtil.ClipUInt8((16000 + 257 * r + 504 * g + 98 * b) / 1000);
                    d[i * 4 + 2] = MathUtil.ClipUInt8((128000 + 439 * r - 368 * g - 71 * b) / 1000);
                    d[i * 4 + 3] = MathUtil.ClipUInt8((128000 - 148 * r - 291 * g + 439 * b) / 1000);
                    i++;
                }
                t.ExtraData[0] = d;
                palette = true;
            }
            else if (line.StartsWith("size:", StringComparison.Ordinal))
            {
                var wh = line[5..].Split('x');
                width = Atoi(wh[0]);
                if (wh.Length > 1) height = Atoi(wh[1]);
                size = true;
            }
            if (palette && size) break;
        }
        t.Par.Width = width;
        t.Par.Height = t.Height = height;
    }

    /// <summary>mov_create_chapter_track.</summary>
    private void CreateChapterTrack()
    {
        var t = _tracks[_chapterTrack];
        t.Mode = _mode;
        t.Tag = Fcc("text");
        t.Language = Undefined;
        t.Timescale = (uint)Math.Min(_movieTimescale, 1000);
        t.Par = new() { CodecType = MediaType.Subtitle, ExtraData = [0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0x0D, .. "ftab"u8, 0, 1, 0, 1, 0] };
        t.ExtraData[0] = t.Par.ExtraData;
        var tb = new Rational(1, (int)t.Timescale);
        foreach (var c in Chapters)
        {
            if (Meta.Get(c.Metadata, "title") is not { } title || c.End == FFConst.NoPts) continue;
            var text = Utf8Text.Encode(title);
            var d = _pkt.Alloc(text.Length + 14);
            BinaryPrimitives.WriteUInt16BigEndian(d, (ushort)text.Length);
            text.CopyTo(d[2..]);
            ((ReadOnlySpan<byte>)[0, 0, 0, 12, .. "encd"u8, 0, 0, 1, 0]).CopyTo(d[(2 + text.Length)..]);
            long start = MathUtil.RescaleQ(c.Start, c.TimeBase, tb);
            (_pkt.StreamIndex, _pkt.Flags, _pkt.Pts, _pkt.Dts, _pkt.Duration) = (_chapterTrack, PacketFlags.Key, start, start, MathUtil.RescaleQ(c.End, c.TimeBase, tb) - start);
            WriteSample(t, _pkt);
            if (_pkt.Dts < start) throw SharpFFException.InvalidArgument("Chapter start is out of range");
            _pkt.Unref();
        }
        if (t.Entry == 1 && t.TrackDuration > int.MaxValue) throw SharpFFException.InvalidArgument("Chapter sample duration is too large");
    }

    private readonly record struct Timecode(int Start, int Fps, bool Drop, Rational Rate);

    /// <summary>av_timecode_init_from_string.</summary>
    private Timecode? FindTimecode(MediaStream st)
    {
        if ((Meta.Get(Metadata, "timecode") ?? Meta.Get(st.Metadata, "timecode")) is not { } s) return null;
        var m = System.Text.RegularExpressions.Regex.Match(s, @"^\s*([+-]?\d+):\s*([+-]?\d+):\s*([+-]?\d+)(.)\s*([+-]?\d+)", System.Text.RegularExpressions.RegexOptions.Singleline);
        if (!m.Success)
        {
            Log.Error("Unable to parse timecode, syntax: hh:mm:ss[:;.]ff");
            return null;
        }
        var rate = st.AvgFrameRate;
        int fps = rate.Den == 0 || rate.Num == 0 ? -1 : (int)((rate.Num + rate.Den / 2L) / rate.Den);
        bool drop = m.Groups[4].Value != ":";
        if (fps <= 0)
        {
            Log.Error("Valid timecode frame rate must be specified. Minimum value is 1");
            return null;
        }
        if (drop && fps % 30 != 0)
        {
            Log.Error("Drop frame is only allowed with multiples of 30000/1001 FPS");
            return null;
        }
        long start = (N(1) * 3600L + N(2) * 60L + N(3)) * fps + N(5);
        if (start != (int)start) return null;
        int minutes = 60 * N(1) + N(2);
        if (drop) start -= fps / 30 * 2 * (minutes - minutes / 10);
        return new((int)start, fps, drop, rate);

        int N(int g) => Atoi(m.Groups[g].Value);
    }

    /// <summary>mov_create_timecode_track.</summary>
    private void CreateTimecodeTrack(int source, Timecode tc)
    {
        int index = AddTrack();
        var t = _tracks[index];
        t.Mode = _mode;
        t.Tag = Fcc("tmcd");
        t.Language = Undefined;
        t.Sources.Add(source);
        t.Timescale = (uint)(tc.Drop ? tc.Fps * 1000 : tc.Rate.Den == 1001 ? tc.Rate.Num : tc.Fps);
        if (tc.Drop) t.TimecodeFlags |= 1;
        t.St = _tracks[source].St;
        t.Par = new() { CodecType = MediaType.Data, CodecTag = t.Tag };
        BinaryPrimitives.WriteInt32BigEndian(_pkt.Alloc(4), tc.Start);
        _pkt.StreamIndex = index;
        _pkt.Flags = PacketFlags.Key;
        _pkt.Pts = _pkt.Dts = MathUtil.RescaleQ(tc.Start, tc.Rate.Invert(), new(1, (int)t.Timescale));
        _pkt.Duration = 0;
        WriteSample(t, _pkt);
        _pkt.Unref();
    }

    // Trailer

    private int MoovSize()
    {
        _box.Reset();
        WriteMoov(_box.IO);
        return _box.Length;
    }

    /// <summary>shift_data: makes room for the moov or sidx at the reserved position.</summary>
    private void ShiftFile()
    {
        int size;
        if (Has(MovFlags.Fragment))
        {
            size = WriteSidx(null, -1, 0);
            foreach (var t in _tracks) t.DataOffset += size;
        }
        else
        {
            int first = MoovSize();
            foreach (var t in _tracks) t.DataOffset += first;
            size = MoovSize();
            if (size != first) foreach (var t in _tracks) t.DataOffset += size - first;
        }
        IO.ShiftData(_reservedHeaderPos, size);
    }

    private void WriteMdatSize()
    {
        if (_mdatSize + 8 <= uint.MaxValue)
        {
            IO.Seek(_mdatPos);
            IO.WriteU32BE((uint)_mdatSize + 8);
            if (Has(MovFlags.HybridFragmented)) IO.WriteTag("mdat");
        }
        else
        {
            IO.Seek(_mdatPos - 8);
            IO.WriteU32BE(1);
            IO.WriteTag("mdat");
            IO.WriteU64BE((ulong)_mdatSize + 16);
        }
    }

    public override void WriteTrailer()
    {
        if (_flushError is not null) throw _flushError;
        if (_mode == Mode.Avif)
        {
            WriteAvifTrailer();
            return;
        }
        for (int i = 0; i < _tracks.Count; i++)
        {
            var t = _tracks[i];
            if (t.Par.CodecId != CodecId.Mov_text || t.LastIsSubtitleEnd) continue;
            long end = t.StartDts != FFConst.NoPts ? t.StartDts + t.TrackDuration : t.TrackDuration;
            if (t.DtsShift != FFConst.NoPts) end -= t.DtsShift;
            WriteSubtitleEnd(i, end);
            t.LastIsSubtitleEnd = true;
        }
        foreach (var t in _tracks)
        {
            if (t.Par.CodecId != CodecId.Eac3 || t.Eac3 is not { Pkt.Size: > 0 } info) continue;
            _pkt.MoveFrom(info.Pkt);
            if (t.DtsShift != FFConst.NoPts) _pkt.Dts -= t.DtsShift;
            info.Eof = true;
            WriteSingle(_pkt);
            _pkt.Unref();
        }
        if (_chapterTrack == 0 && !Has(MovFlags.Fragment) && Chapters.Count != 0 && _mode is Mode.Mp4 or Mode.Mov or Mode.Ipod)
        {
            _chapterTrack = AddTrack();
            CreateChapterTrack();
        }
        bool hybrid = Has(MovFlags.HybridFragmented);
        if (Has(MovFlags.Fragment) && !hybrid)
        {
            AutoFlush(true, true);
            foreach (var t in _tracks) t.DataOffset = 0;
            if (Has(MovFlags.GlobalSidx))
            {
                ShiftFile();
                long end = IO.Position;
                IO.Seek(_reservedHeaderPos);
                WriteSidx(IO, -1, 0);
                IO.Seek(end);
            }
            if (!Has(MovFlags.SkipTrailer)) WriteMfra();
            return;
        }

        if (hybrid)
        {
            AutoFlush(true, true);
            _mdatSize = IO.Position - _mdatPos - 8;
            foreach (var t in _tracks)
            {
                t.DataOffset = 0;
                (t.Cluster, t.Entry, t.Written, t.WrittenCount, t.ChunkCount) = (t.Written, t.WrittenCount, [], 0, 0);
            }
            _flags &= ~MovFlags.EmptyMoov;
        }
        long moovPos = IO.Position;
        if (!hybrid) WriteMdatSize();
        IO.Seek(_reservedMoovSize > 0 ? _reservedHeaderPos : moovPos);
        if (Has(MovFlags.FastStart))
        {
            ShiftFile();
            long end = IO.Position;
            IO.Seek(_reservedHeaderPos);
            WriteMoovTo(IO);
            IO.Seek(end);
        }
        else
        {
            WriteMoovTo(IO);
            if (_reservedMoovSize > 0)
            {
                long size = _reservedMoovSize - (IO.Position - _reservedHeaderPos);
                if (size < 8) throw SharpFFException.InvalidArgument($"reserved_moov_size is too small, needed {8 - size} additional");
                IO.WriteU32BE((uint)size);
                IO.WriteTag("free");
                Fill(IO, (int)size - 8);
                IO.Seek(moovPos);
            }
        }
        if (hybrid) WriteMdatSize();
    }

    public override void Dispose()
    {
        foreach (var t in _tracks)
        {
            t.Mdat?.Dispose();
            t.Cover?.Dispose();
            t.Encryption?.Dispose();
            t.Eac3?.Pkt?.Dispose();
        }
        _mdat?.Dispose();
        _pkt.Dispose();
        _box.Dispose();
        _units.Dispose();
        base.Dispose();
    }
}
