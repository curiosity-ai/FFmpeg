// Port of fftools/ffprobe.c and libavformat/codecstring.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Globalization;
using FFmpeg.Codec;
using FFmpeg.Format;
using FFmpeg.Util;

namespace FFmpeg.Tool;

internal sealed partial class Probe
{
    private sealed class Track(MediaStream st)
    {
        public readonly MediaStream St = st;
        public Decoder? Decoder;
        public SubtitleDecoder? Subtitles;
        public bool Selected, HasCaptions, HasFilmGrain;
        public long Frames, Packets;
        /// <summary>The side data of the stream which decoders repeat in every frame, last one first (ff_sd_global_map).</summary>
        public readonly SideData[] StreamSideData = [.. s_frameTypes.Reverse().SelectMany(t => st.Par.SideData.Where(s => s.Type == t.Packet).Select(s => new SideData(t.Frame, s.Data)))];
    }

    private static readonly (int Packet, int Frame)[] s_frameTypes =
    [
        (PacketSideDataType.Replaygain, 5), (PacketSideDataType.Displaymatrix, DisplayMatrix.FrameSideDataType), (PacketSideDataType.Spherical, 13), (PacketSideDataType.Stereo3d, 2),
        (PacketSideDataType.AudioServiceType, 10), (PacketSideDataType.MasteringDisplayMetadata, FrameMastering), (PacketSideDataType.ContentLightLevel, FrameContentLight),
        (PacketSideDataType.IccProfile, FrameIcc), (PacketSideDataType.AmbientViewingEnvironment, 26),
    ];

    /// <summary>The sections of one kind of stream listing.</summary>
    private readonly record struct StreamSections(SectionId Stream, SectionId Disposition, SectionId Tags, SectionId SideDataList, SectionId SideData);

    private static readonly StreamSections
        s_plain = new(SectionId.Stream, SectionId.StreamDisposition, SectionId.StreamTags, SectionId.StreamSideDataList, SectionId.StreamSideData),
        s_program = new(SectionId.ProgramStream, SectionId.ProgramStreamDisposition, SectionId.ProgramStreamTags, SectionId.ProgramStreamSideDataList, SectionId.ProgramStreamSideData);

    private static readonly StreamSections s_group = new(SectionId.StreamGroupStream, SectionId.StreamGroupStreamDisposition, SectionId.StreamGroupStreamTags,
        SectionId.StreamGroupStreamSideDataList, SectionId.StreamGroupStreamSideData);

    private Demuxer _d = null!;
    private readonly List<Track> _streams = [];
    private bool _readFrames, _showDisposition, _showStreamTags;
    private readonly Frame _frame = new();

    /// <summary>probe_file.</summary>
    private void ProbeFile()
    {
        bool Show(SectionId id) => _show[(int)id];
        _analyze &= Show(SectionId.Streams);
        _readFrames = ShowFrames || _countFrames || _analyze;
        bool readPackets = ShowPackets || _countPackets;
        _showDisposition = Show(SectionId.StreamDisposition) || Show(SectionId.ProgramStreamDisposition) || Show(SectionId.StreamGroupStreamDisposition);
        _showStreamTags = Show(SectionId.StreamTags) || Show(SectionId.ProgramStreamTags) || Show(SectionId.StreamGroupStreamTags);

        LavfiDemuxer.Register();
        foreach (string name in _decoders.Values)
            if (CodecRegistry.FindDecoder(name) is null) throw FFmpegException.InvalidArgument($"No codec could be found with name '{name}'");
        using var d = _d = FormatRegistry.Open(_input!, _forced, _file.FormatOptions());
        try
        {
            var select = _select is null ? null : StreamSpecifier.Parse(_select);
            foreach (var st in d.Streams)
            {
                var s = new Track(st) { Selected = select is null || select.Matches(d.Streams, st, d) };
                s.Decoder = CreateDecoder(st);
                if (st.Par.CodecType == MediaType.Subtitle) s.Subtitles = CreateSubtitleDecoder(st);
                st.Discard = !s.Selected;
                _streams.Add(s);
            }
            if (_readFrames || readPackets)
            {
                bool any = ShowFrames || ShowPackets;
                if (any) _t.Begin(ShowFrames && ShowPackets && _t.SupportsMixedArrays ? SectionId.PacketsAndFrames : ShowPackets && !ShowFrames ? SectionId.Packets : SectionId.Frames);
                try { ReadPackets(readPackets); }
                finally { if (any) _t.End(); }
            }
            if (Show(SectionId.Programs)) ShowPrograms();
            if (Show(SectionId.StreamGroups))
            {
                _t.Begin(SectionId.StreamGroups);
                for (int i = 0; i < d.StreamGroups.Count; i++) ShowGroup(d.StreamGroups[i], i);
                _t.End();
            }
            if (Show(SectionId.Streams))
            {
                _t.Begin(SectionId.Streams);
                foreach (var s in _streams) if (s.Selected) ShowStream(s, s_plain);
                _t.End();
            }
            if (Show(SectionId.Chapters)) ShowChapters();
            if (Show(SectionId.Format)) ShowFormat();
        }
        finally
        {
            _frame.Dispose();
            foreach (var s in _streams) 
            {
                s.Decoder?.Dispose();
                s.Subtitles?.Dispose();
            }
        }
    }

    private Decoder? CreateDecoder(MediaStream st)
    {
        char type = st.Par.CodecType switch { MediaType.Video => 'v', MediaType.Audio => 'a', MediaType.Subtitle => 's', MediaType.Data => 'd', _ => '-' };
        var info = _decoders.TryGetValue(type, out var name) ? CodecRegistry.FindDecoder(name) : CodecRegistry.FindDecoder(st.Par.CodecId);
        if (info is null)
        {
            if (type == 's') return null;
            Log.Warn($"Unsupported codec with id {(int)st.Par.CodecId} for input stream {st.Index}");
            return null;
        }
        try
        {
            var decoder = info.Create(st.Par, _file.CodecOptions(_d.Streams, st, _d));
            (decoder.PacketTimeBase, decoder.AlignedCropping) = (st.TimeBase, true);
            return decoder;
        }
        catch (FFmpegException e)
        {
            Log.Warn($"Could not open codec for input stream {st.Index}: {e.Message}");
            return null;
        }
    }

    private SubtitleDecoder? CreateSubtitleDecoder(MediaStream st)
    {
        var info = _decoders.TryGetValue('s', out var name) ? SubtitleRegistry.FindDecoder(name) : SubtitleRegistry.FindDecoder(st.Par.CodecId);
        try
        {
            var decoder = (info ?? throw FFmpegException.NotSupported("no decoder")).Create(st.Par, _file.CodecOptions(_d.Streams, st, _d));
            decoder.PacketTimeBase = st.TimeBase;
            return decoder;
        }
        catch (FFmpegException e)
        {
            Log.Warn($"Could not open codec for input stream {st.Index}: {e.Message}");
            return null;
        }
    }

    // ----- packets and frames -----

    /// <summary>read_packets.</summary>
    private void ReadPackets(bool packets)
    {
        long now = _d.StartTime;
        if (_intervals.Count == 0) ReadInterval(default, packets, ref now);
        for (int i = 0; i < _intervals.Count; i++)
        {
            if (i > 0 && _readFrames)
                foreach (var s in _streams)
                {
                    s.Decoder?.Flush();
                    s.Subtitles?.Flush();
                }
            ReadInterval(_intervals[i], packets, ref now);
        }
    }

    /// <summary>read_interval_packets.</summary>
    private void ReadInterval(in Interval interval, bool packets, ref long now)
    {
        long end = interval.End ?? 0, count = 0;
        bool hasStart = false, hasEnd = interval.End is not null && !interval.EndIsOffset;
        if (interval.Start is { } target)
        {
            if (interval.StartIsOffset)
            {
                if (now == FFConst.NoPts) throw FFmpegException.InvalidArgument("Could not seek to relative position since current timestamp is not defined");
                target += now;
            }
            if (!_d.SeekFile(-1, -long.MaxValue, target, long.MaxValue, SeekFlags.None)) throw FFmpegException.InvalidArgument($"Could not seek to position {interval.Start}");
        }
        using var pkt = new Packet();
        for (; ReadPacket(pkt); pkt.Unref())
        {
            if (pkt.StreamIndex >= _streams.Count || !_streams[pkt.StreamIndex].Selected) continue;
            var s = _streams[pkt.StreamIndex];
            long pts = pkt.Pts != FFConst.NoPts ? pkt.Pts : pkt.Dts;
            if (pts != FFConst.NoPts) now = MathUtil.RescaleQ(pts, s.St.TimeBase, Rational.TimeBaseQ);
            if (!hasStart && now != FFConst.NoPts)
            {
                hasStart = true;
                if (interval.EndIsOffset && !hasEnd) (end, hasEnd) = (now + interval.End!.Value, true);
            }
            if (interval.Frames ? count >= interval.End : hasEnd && now != FFConst.NoPts && now >= end) break;
            count++;
            if (packets)
            {
                if (ShowPackets) ShowPacket(pkt, s.St);
                s.Packets++;
            }
            if (_readFrames) Decode(s, pkt);
        }
        if (_readFrames) foreach (var s in _streams) Decode(s, null);
    }

    /// <summary>av_read_frame; an error ends the input, and the frames decoded so far are still shown.</summary>
    private bool ReadPacket(Packet pkt)
    {
        try { return _d.ReadFrame(pkt); }
        catch (FFmpegException e)
        {
            Log.Error(e.Message);
            return false;
        }
    }

    /// <summary>process_frame until the packet is used up; null drains the decoder.</summary>
    private void Decode(Track s, Packet? pkt)
    {
        if (s.Subtitles is not null)
        {
            if (pkt is { Size: > 0 } || pkt is null && s.Subtitles.HasDelay) DecodeSubtitle(s, pkt ?? _empty);
            return;
        }
        if (s.Decoder is not { } decoder || pkt is { Size: 0 }) return;
        try
        {
            if (pkt is null) decoder.SendEof();
            else decoder.Send(pkt);
        }
        catch (FFmpegException e)
        {
            Log.Error($"Error decoding stream #{s.St.Index}: {e.Message}");
        }
        while (decoder.TryReceive(_frame))
        {
            s.Frames++;
            // the data of a view precedes that of the stream
            int at = _frame.SideData is [{ Type: FrameViewId }, ..] views ? views is [_, { Type: FrameStereo3d }, ..] ? 2 : 1 : 0;
            foreach (var sd in s.StreamSideData)
                if (_frame.SideData is null || !_frame.SideData.Exists(d => d.Type == sd.Type)) (_frame.SideData ??= []).Insert(at, sd);
            if (ShowFrames) ShowFrame(s, _frame);
            if (_frame.SideData is { } list)
            {
                foreach (var sd in list)
                {
                    s.HasCaptions |= sd.Type == FrameA53Cc;
                    s.HasFilmGrain |= sd.Type == FrameFilmGrain;
                }
            }
            _frame.Unref();
        }
    }

    private readonly Packet _empty = new();
    private readonly Subtitle _subtitle = new();

    private void DecodeSubtitle(Track s, Packet pkt)
    {
        try
        {
            if (!s.Subtitles!.TryDecode(pkt, _subtitle)) return;
        }
        catch (FFmpegException e)
        {
            Log.Error($"Error decoding stream #{s.St.Index}: {e.Message}");
            return;
        }
        s.Frames++;
        if (!ShowFrames) return;
        _t.Begin(SectionId.Subtitle);
        _t.Str("media_type", "subtitle");
        _t.Ts("pts", _subtitle.Pts);
        _t.Time("pts_time", _subtitle.Pts, Rational.TimeBaseQ);
        _t.Int("format", _subtitle.IsText ? 1 : 0);
        _t.Num("start_display_time", _subtitle.StartDisplayTime);
        _t.Num("end_display_time", _subtitle.EndDisplayTime);
        _t.Int("num_rects", _subtitle.Rects.Count);
        _t.End();
    }

    private const int FrameA53Cc = 1, FrameStereo3d = 2, FrameDownmix = 4, FrameAfd = 7, FrameGopTimecode = 12, FrameMastering = 11, FrameContentLight = 14, FrameIcc = 15, FrameFilmGrain = 21, FrameViewId = 29, FrameExif = 31;

    private static string? TypeName(MediaType t) => t switch
    {
        MediaType.Video => "video", MediaType.Audio => "audio", MediaType.Data => "data", MediaType.Subtitle => "subtitle", MediaType.Attachment => "attachment", _ => null,
    };

    private void ShowPacket(Packet p, MediaStream st)
    {
        _t.Begin(SectionId.Packet);
        _t.Name("codec_type", TypeName(st.Par.CodecType));
        _t.Int("stream_index", p.StreamIndex);
        _t.Ts("pts", p.Pts);
        _t.Time("pts_time", p.Pts, st.TimeBase);
        _t.Ts("dts", p.Dts);
        _t.Time("dts_time", p.Dts, st.TimeBase);
        _t.Ts("duration", p.Duration, true);
        _t.Time("duration_time", p.Duration, st.TimeBase, true);
        _t.Value("size", p.Size, "byte", ValueFormat.Byte);
        if (p.Position != -1) _t.Num("pos", p.Position); else _t.Opt("pos", "N/A");
        _t.Str("flags", [(p.Flags & PacketFlags.Key) != 0 ? 'K' : '_', (p.Flags & PacketFlags.Discard) != 0 ? 'D' : '_', (p.Flags & PacketFlags.Corrupt) != 0 ? 'C' : '_']);
        if (_showData) _t.Data("data", p.Data);
        _t.DataHash("data_hash", p.Data);
        if (p.SideData is { Count: > 0 } list)
        {
            if (_show[(int)SectionId.PacketTags] && p.GetSideData(PacketSideDataType.StringsMetadata) is { Length: > 0 } strings) ShowTags(Packet.UnpackDictionary(strings), SectionId.PacketTags);
            ShowSideData(list, SectionId.PacketSideDataList, SectionId.PacketSideData, st.Par);
        }
        _t.End();
    }

    private void ShowFrame(Track s, Frame f)
    {
        var (st, tb) = (s.St, s.St.TimeBase);
        _t.Begin(SectionId.Frame);
        _t.Name("media_type", TypeName(st.Par.CodecType));
        _t.Int("stream_index", st.Index);
        _t.Int("key_frame", f.IsKey);
        _t.Ts("pts", f.Pts);
        _t.Time("pts_time", f.Pts, tb);
        _t.Ts("pkt_dts", f.PktDts);
        _t.Time("pkt_dts_time", f.PktDts, tb);
        _t.Ts("best_effort_timestamp", f.BestEffortTimestamp);
        _t.Time("best_effort_timestamp_time", f.BestEffortTimestamp, tb);
        _t.Ts("duration", f.Duration, true);
        _t.Time("duration_time", f.Duration, tb, true);
        if (f.PacketPosition != -1) _t.Num("pkt_pos", f.PacketPosition); else _t.Opt("pkt_pos", "N/A");
        if (f.PacketSize != -1) _t.Value("pkt_size", f.PacketSize, "byte", ValueFormat.Byte); else _t.Opt("pkt_size", "N/A");
        if (st.Par.CodecType == MediaType.Video)
        {
            _t.Int("width", f.Width);
            _t.Int("height", f.Height);
            _t.Int("crop_top", f.CropTop);
            _t.Int("crop_bottom", f.CropBottom);
            _t.Int("crop_left", f.CropLeft);
            _t.Int("crop_right", f.CropRight);
            ShowPixelFormat(f.PixelFormat);
            if ((Positive(st.SampleAspectRatio) ?? Positive(f.SampleAspectRatio)) is { } sar) _t.Ratio("sample_aspect_ratio", sar, ':'); else _t.Opt("sample_aspect_ratio", "N/A");
            _t.Str("pict_type", [f.PictureType switch { PictureType.I => 'I', PictureType.P => 'P', PictureType.B => 'B', PictureType.S => 'S', PictureType.SI => 'i', PictureType.SP => 'p', PictureType.BI => 'b', _ => '?' }]);
            _t.Int("interlaced_frame", (f.Flags & FrameFlags.Interlaced) != 0);
            _t.Int("top_field_first", (f.Flags & FrameFlags.TopFieldFirst) != 0);
            _t.Int("lossless", (f.Flags & FrameFlags.Lossless) != 0);
            _t.Int("repeat_pict", f.RepeatPict);
            _t.Name("color_range", ProbeTables.ColorRange((int)f.ColorRange));
            _t.Name("color_space", ProbeTables.ColorSpace(f.ColorSpace));
            _t.Name("color_primaries", ProbeTables.ColorPrimaries(f.ColorPrimaries));
            _t.Name("color_transfer", ProbeTables.ColorTransfer(f.ColorTransfer));
            _t.Name("chroma_location", ProbeTables.ChromaLocation(f.ChromaLocation), "unspecified");
            _t.Name("alpha_mode", f.AlphaMode switch { 1 => "premultiplied", 2 => "straight", _ => null }, "unspecified");
        }
        else if (st.Par.CodecType == MediaType.Audio)
        {
            _t.Name("sample_fmt", f.SampleFormat == SampleFormat.None ? null : f.SampleFormat.Name);
            _t.Int("nb_samples", f.SampleCount);
            _t.Int("channels", f.ChannelLayout.Channels);
            _t.Name("channel_layout", f.ChannelLayout.Order == ChannelOrder.Unspecified ? null : LayoutName(f.ChannelLayout));
        }
        if (_show[(int)SectionId.FrameTags] && f.Metadata is { } tags) ShowTags(tags, SectionId.FrameTags);
        if (f.SideData is { Count: > 0 } list)
        {
            _t.Begin(SectionId.FrameSideDataList);
            foreach (var sd in list) ShowFrameSideData(sd);
            _t.End();
        }
        _t.End();
    }

    private ChannelLayout _lastLayout;
    private string? _lastLayoutName;

    private string LayoutName(ChannelLayout l)
    {
        if (_lastLayoutName is null || l != _lastLayout) (_lastLayout, _lastLayoutName) = (l, l.Describe());
        return _lastLayoutName;
    }

    private void ShowTags(Dictionary<string, string> tags, SectionId id)
    {
        if (tags.Count == 0) return;
        _t.Begin(id);
        foreach (var (k, v) in tags) _t.Tag(k, v);
        _t.End();
    }

    /// <summary>With -bitexact the name lacks the byte order.</summary>
    private void ShowPixelFormat(PixelFormat f)
    {
        string? s = PixelFormats.TryGet(f)?.Name;
        if (_bitexact && s is not null && (s.EndsWith("le", StringComparison.Ordinal) || s.EndsWith("be", StringComparison.Ordinal)) &&
            PixelFormats.FromName(s[..^2] + (s[^2] == 'l' ? "be" : "le")) != PixelFormat.None) _t.Str("pix_fmt", s.AsSpan(0, s.Length - 2));
        else _t.Name("pix_fmt", s);
    }

    private static Rational? Positive(Rational r) => r.Num > 0 && r.Den > 0 ? Rational.Reduce(r.Num, r.Den) : null;

    // ----- side data -----

    private static int I32(ReadOnlySpan<byte> d, int at) => BinaryPrimitives.ReadInt32LittleEndian(d[at..]);
    private void Ratio(string key, ReadOnlySpan<byte> d, int at) => _t.Ratio(key, new(I32(d, at), I32(d, at + 4)), '/');

    private void ShowMatrix(ReadOnlySpan<byte> d)
    {
        double rotation = DisplayMatrix.RawRotation(d);
        _t.Matrix("displaymatrix", d[..36]);
        _t.Int("rotation", double.IsNaN(rotation) ? 0 : (long)rotation);
    }

    /// <summary>AVMasteringDisplayMetadata.</summary>
    private void ShowMastering(ReadOnlySpan<byte> d)
    {
        if (I32(d, 80) != 0)
        {
            Ratio("red_x", d, 0); Ratio("red_y", d, 8); Ratio("green_x", d, 16); Ratio("green_y", d, 24); Ratio("blue_x", d, 32); Ratio("blue_y", d, 40);
            Ratio("white_point_x", d, 48); Ratio("white_point_y", d, 56);
        }
        if (I32(d, 84) != 0) { Ratio("min_luminance", d, 64); Ratio("max_luminance", d, 72); }
    }

    private void ShowContentLight(ReadOnlySpan<byte> d)
    {
        _t.Int("max_content", (uint)I32(d, 0));
        _t.Int("max_average", (uint)I32(d, 4));
    }

    private void ShowAmbient(ReadOnlySpan<byte> d)
    {
        Ratio("ambient_illuminance", d, 0);
        Ratio("ambient_light_x", d, 8);
        Ratio("ambient_light_y", d, 16);
    }

    private void ShowFrameSideData(SideData sd)
    {
        string name = ProbeTables.FrameSideData(sd.Type) ?? "unknown";
        var d = sd.Data.AsSpan();
        _t.Begin(SectionId.FrameSideData, name);
        _t.Str("side_data_type", name);
        switch (sd.Type)
        {
            case FrameDownmix when DownmixInfo.From([sd]) is { } m:
                _t.Str("preferred_downmix_type", m.Preferred switch { DownmixType.LoRo => "loro", DownmixType.LtRt => "ltrt", DownmixType.ProLogic2 => "dplII", _ => "unknown" });
                _t.Decibel("center_mix_level_db", m.Center);
                _t.Decibel("center_mix_level_ltrt_db", m.CenterLtRt);
                _t.Decibel("surround_mix_level_db", m.Surround);
                _t.Decibel("surround_mix_level_ltrt_db", m.SurroundLtRt);
                _t.Decibel("lfe_mix_level_db", m.Lfe);
                break;
            case DisplayMatrix.FrameSideDataType when d.Length >= 36: ShowMatrix(d); break;
            case FrameAfd when d.Length > 0: _t.Int("active_format", d[0]); break;
            case FrameGopTimecode when d.Length >= 8:
                uint tc = BinaryPrimitives.ReadUInt32LittleEndian(d);
                _t.Str("timecode", $"{tc >> 19 & 31:00}:{tc >> 13 & 63:00}:{tc >> 6 & 63:00}{((tc & 1 << 24) != 0 ? ';' : ':')}{tc & 63:00}");
                break;
            case FrameMastering when d.Length >= 88: ShowMastering(d); break;
            case FrameContentLight when d.Length >= 8: ShowContentLight(d); break;
            case FrameViewId when d.Length >= 4: _t.Int("view_id", BinaryPrimitives.ReadInt32LittleEndian(d)); break;
            case 26 when d.Length >= 24: ShowAmbient(d); break;
            case FrameFilmGrain when d.Length >= 10848: ShowFilmGrain(d); break;
            case FrameIcc or FrameExif:
                if (sd.Name is not null) _t.Str("name", sd.Name);
                _t.Int("size", d.Length); break;
        }
        _t.End();
    }

    /// <summary>print_film_grain_params.</summary>
    private void ShowFilmGrain(ReadOnlySpan<byte> d)
    {
        _t.Str("type", I32(d, 0) switch { 0 => "none", 1 => "av1", _ => "h274" });
        _t.Str("seed", BinaryPrimitives.ReadUInt64LittleEndian(d[8..]).ToString(CultureInfo.InvariantCulture));
        _t.Int("width", I32(d, 16));
        _t.Int("height", I32(d, 20));
        _t.Int("subsampling_x", I32(d, 24));
        _t.Int("subsampling_y", I32(d, 28));
        _t.Str("color_range", ProbeTables.ColorRange(I32(d, 32)) ?? "unknown");
        _t.Str("color_primaries", ProbeTables.ColorPrimaries(I32(d, 36)) ?? "unknown");
        _t.Str("color_trc", ProbeTables.ColorTransfer(I32(d, 40)) ?? "unknown");
        _t.Str("color_space", ProbeTables.ColorSpace(I32(d, 44)) ?? "unknown");
        if (I32(d, 0) == 1)
        {
            ShowAomFilmGrain(d);
            return;
        }
        _t.Int("model_id", I32(d, 56));
        _t.Int("blending_mode_id", I32(d, 60));
        _t.Int("log2_scale_factor", I32(d, 64));
        _t.Begin(SectionId.FrameSideDataComponentList);
        ReadOnlySpan<string> names = ["Y", "Cb", "Cr"];
        for (int c = 0; c < 3; c++)
        {
            if (I32(d, 68 + 4 * c) == 0) continue;
            _t.Begin(SectionId.FrameSideDataComponent, names[c]);
            _t.Int(c > 0 ? "bit_depth_chroma" : "bit_depth_luma", I32(d, c > 0 ? 52 : 48));
            _t.Begin(SectionId.FrameSideDataPieceList);
            int intervals = Math.Min((int)BinaryPrimitives.ReadUInt16LittleEndian(d[(80 + 2 * c)..]), 256), values = Math.Min((int)d[86 + c], 6);
            for (int i = 0; i < intervals; i++)
            {
                _t.Begin(SectionId.FrameSideDataPiece, "Intensity interval");
                _t.Int("intensity_interval_lower_bound", d[89 + 256 * c + i]);
                _t.Int("intensity_interval_upper_bound", d[857 + 256 * c + i]);
                var list = new string[values];
                for (int j = 0; j < values; j++) list[j] = BinaryPrimitives.ReadInt16LittleEndian(d[(1626 + 2 * (6 * (256 * c + i) + j))..]).ToString(CultureInfo.InvariantCulture);
                _t.Str("comp_model_value", string.Join(' ', list));
                _t.End();
            }
            _t.End();
            _t.End();
        }
        _t.End();
    }

    private void ShowAomFilmGrain(ReadOnlySpan<byte> d)
    {
        int lag = I32(d, 144), points = I32(d, 56), coefficients = 2 * lag * (lag + 1), fromLuma = I32(d, 88);
        _t.Int("chroma_scaling_from_luma", fromLuma);
        _t.Int("scaling_shift", I32(d, 140));
        _t.Int("ar_coeff_lag", lag);
        _t.Int("ar_coeff_shift", I32(d, 224));
        _t.Int("grain_scale_shift", I32(d, 228));
        _t.Int("overlap_flag", I32(d, 256));
        _t.Int("limit_output_range", I32(d, 260));
        _t.Begin(SectionId.FrameSideDataComponentList);
        if (points != 0)
        {
            _t.Begin(SectionId.FrameSideDataComponent, "Y");
            _t.Int("bit_depth_luma", I32(d, 48));
            _t.Str("y_points_value", List(d[60..], points, 2, false));
            _t.Str("y_points_scaling", List(d[61..], points, 2, false));
            _t.Str("ar_coeffs_y", List(d[148..], coefficients, 1, true));
            _t.End();
        }
        for (int c = 0; c < 2; c++)
        {
            int n = I32(d, 92 + 4 * c);
            if (n == 0 && fromLuma == 0) continue;
            _t.Begin(SectionId.FrameSideDataComponent, c == 0 ? "Cb" : "Cr");
            _t.Int("bit_depth_chroma", I32(d, 52));
            _t.Str("uv_points_value", List(d[(100 + 20 * c)..], n, 2, false));
            _t.Str("uv_points_scaling", List(d[(101 + 20 * c)..], n, 2, false));
            _t.Str("ar_coeffs_uv", List(d[(172 + 25 * c)..], coefficients + (points != 0 ? 1 : 0), 1, true));
            _t.Int("uv_mult", I32(d, 232 + 4 * c));
            _t.Int("uv_mult_luma", I32(d, 240 + 4 * c));
            _t.Int("uv_offset", I32(d, 248 + 4 * c));
            _t.End();
        }
        _t.End();

        static string List(ReadOnlySpan<byte> d, int count, int step, bool signed)
        {
            var s = new string[count];
            for (int i = 0; i < count; i++) s[i] = (signed ? (sbyte)d[i * step] : (int)d[i * step]).ToString(CultureInfo.InvariantCulture);
            return string.Join(' ', s);
        }
    }

    private void ShowSideData(List<SideData> list, SectionId listId, SectionId id, CodecParameters par)
    {
        if (list.Count == 0) return;
        _t.Begin(listId);
        foreach (var sd in list)
        {
            string name = ProbeTables.PacketSideData(sd.Type) ?? "unknown";
            _t.Begin(id, name);
            _t.Str("side_data_type", name);
            ShowPacketSideData(sd.Type, sd.Data, par);
            _t.End();
        }
        _t.End();
    }

    /// <summary>print_pkt_side_data; the data has the layout of the C structures.</summary>
    private void ShowPacketSideData(int type, ReadOnlySpan<byte> d, CodecParameters par)
    {
        switch (type)
        {
            case PacketSideDataType.Displaymatrix when d.Length >= 36: ShowMatrix(d); break;
            case PacketSideDataType.Stereo3d when d.Length >= 36:
                _t.Str("type", ProbeTables.Stereo3dType(I32(d, 0)) ?? "unknown");
                _t.Int("inverted", (I32(d, 4) & 1) != 0);
                _t.Str("view", ProbeTables.Stereo3dView(I32(d, 8)) ?? "unknown");
                _t.Str("primary_eye", ProbeTables.PrimaryEye(I32(d, 12)) ?? "unknown");
                _t.Int("baseline", (uint)I32(d, 16));
                Ratio("horizontal_disparity_adjustment", d, 20);
                Ratio("horizontal_field_of_view", d, 28);
                break;
            case PacketSideDataType.Spherical when d.Length >= 36:
                int projection = I32(d, 0);
                _t.Str("projection", ProbeTables.Projection(projection) ?? "unknown");
                if (projection == 1) _t.Int("padding", (uint)I32(d, 32));
                else if (projection == 2)
                {
                    ulong l = (uint)I32(d, 16), t = (uint)I32(d, 20), r = (uint)I32(d, 24), b = (uint)I32(d, 28), max = uint.MaxValue;
                    ulong w = (ulong)par.Width * max / Math.Max(1, max - r - l), h = (ulong)par.Height * max / Math.Max(1, max - b - t);
                    ulong left = (w * l + max - 1) / max, top = (h * t + max - 1) / max;
                    _t.Int("bound_left", (long)left);
                    _t.Int("bound_top", (long)top);
                    _t.Int("bound_right", (long)(w - (ulong)par.Width - left));
                    _t.Int("bound_bottom", (long)(h - (ulong)par.Height - top));
                }
                _t.Int("yaw", I32(d, 4) / 65536);
                _t.Int("pitch", I32(d, 8) / 65536);
                _t.Int("roll", I32(d, 12) / 65536);
                break;
            case PacketSideDataType.SkipSamples when d.Length == 10:
                _t.Int("skip_samples", (uint)I32(d, 0));
                _t.Int("discard_padding", (uint)I32(d, 4));
                _t.Int("skip_reason", d[8]);
                _t.Int("discard_reason", d[9]);
                break;
            case PacketSideDataType.MasteringDisplayMetadata when d.Length >= 88: ShowMastering(d); break;
            case PacketSideDataType.ContentLightLevel when d.Length >= 8: ShowContentLight(d); break;
            case PacketSideDataType.AmbientViewingEnvironment when d.Length >= 24:
                ShowAmbient(d);
                break;
            case PacketSideDataType.DoviConf when d.Length >= 9:
                ReadOnlySpan<string> keys = ["dv_version_major", "dv_version_minor", "dv_profile", "dv_level", "rpu_present_flag", "el_present_flag", "bl_present_flag", "dv_bl_signal_compatibility_id"];
                for (int i = 0; i < keys.Length; i++) _t.Int(keys[i], d[i]);
                _t.Str("dv_md_compression", d[8] switch { 0 => "none", 1 => "limited", 2 => "reserved", 3 => "extended", _ => "unknown" });
                break;
            case PacketSideDataType.AudioServiceType when d.Length >= 4: _t.Int("service_type", I32(d, 0)); break;
            case PacketSideDataType.MpegtsStreamId when d.Length > 0: _t.Int("id", d[0]); break;
            case PacketSideDataType.CpbProperties when d.Length >= 40:
                _t.Int("max_bitrate", BinaryPrimitives.ReadInt64LittleEndian(d));
                _t.Int("min_bitrate", BinaryPrimitives.ReadInt64LittleEndian(d[8..]));
                _t.Int("avg_bitrate", BinaryPrimitives.ReadInt64LittleEndian(d[16..]));
                _t.Int("buffer_size", BinaryPrimitives.ReadInt64LittleEndian(d[24..]));
                _t.Int("vbv_delay", BinaryPrimitives.ReadInt64LittleEndian(d[32..]));
                break;
            case PacketSideDataType.WebvttIdentifier or PacketSideDataType.WebvttSettings:
                if (_showData) _t.Data("data", d);
                _t.DataHash("data_hash", d);
                break;
            case PacketSideDataType.FrameCropping when d.Length >= 16:
                _t.Int("crop_top", (uint)I32(d, 0));
                _t.Int("crop_bottom", (uint)I32(d, 4));
                _t.Int("crop_left", (uint)I32(d, 8));
                _t.Int("crop_right", (uint)I32(d, 12));
                break;
            case PacketSideDataType.Afd when d.Length > 0: _t.Int("active_format", d[0]); break;
            case PacketSideDataType.Exif: _t.Int("size", d.Length); break;
            case PacketSideDataType.MatroskaBlockadditional when d.Length >= 8:
                _t.Int("block_additional_id", BinaryPrimitives.ReadInt64BigEndian(d));
                if (_showData) _t.Data("block_additional_data", d[8..]);
                break;
        }
    }

    // ----- streams, programs, chapters, format -----

    /// <summary>av_fourcc2str.</summary>
    private static string TagName(uint tag)
    {
        string s = "";
        for (int i = 0; i < 4; i++, tag >>= 8)
            s += (char)(tag & 255) is var c && (char.IsAsciiLetterOrDigit(c) || c is '.' or ' ' or '-' or '_') ? c.ToString() : $"[{tag & 255}]";
        return s;
    }

    private void ShowStream(Track s, in StreamSections ids)
    {
        var (st, p, dec) = (s.St, s.St.Par, s.Decoder);
        bool known = p.CodecId != CodecId.None;
        var codec = CodecDescriptors.TryGet(p.CodecId);
        _t.Begin(ids.Stream);
        _t.Int("index", st.Index);
        _t.Name("codec_name", codec?.Name);
        if (!_bitexact)
        {
            if (codec is null) _t.Opt("codec_long_name", "unknown"); else _t.Str("codec_long_name", codec.LongName ?? "unknown");
        }
        if (!_bitexact && ProbeTables.Profile(p.CodecId, p.Profile) is { } profile) _t.Str("profile", profile);
        else if (p.Profile != -99) _t.Num("profile", p.Profile);
        else _t.Opt("profile", "unknown");
        _t.Int("level", p.Level, p.Level == -99);
        _t.Name("codec_type", TypeName(p.CodecType));
        _t.Str("codec_tag_string", TagName(p.CodecTag));
        _t.Str("codec_tag", $"0x{p.CodecTag:x4}");
        if (MimeCodec(p, st.AvgFrameRate) is { } mime) _t.Str("mime_codec_string", mime);
        switch (p.CodecType)
        {
            case MediaType.Video:
                _t.Int("width", p.Width);
                _t.Int("height", p.Height);
                if (known)
                {
                    var (w, h) = dec is { CodedSize: { Width: > 0 } size } && (s.Frames > 0 || p.CodecId != CodecId.H264) ? size : (p.Width, p.Height);
                    if (s.Frames == 0 && p.CodecId is CodecId.Mpeg1video or CodecId.Mpeg2video && TagName(p.CodecTag) is not ("VCR2" or "BW10")) (w, h) = (0, 0); // not trusted before the first header
                    _t.Int("coded_width", w);
                    _t.Int("coded_height", h);
                    if (_analyze)
                    {
                        _t.Int("closed_captions", s.HasCaptions);
                        _t.Int("film_grain", s.HasFilmGrain);
                    }
                }
                _t.Int("has_b_frames", p.VideoDelay);
                if ((Positive(st.SampleAspectRatio) ?? Positive(p.SampleAspectRatio)) is { } sar)
                {
                    _t.Ratio("sample_aspect_ratio", sar, ':');
                    _t.Ratio("display_aspect_ratio", Rational.Reduce((long)p.Width * sar.Num, (long)p.Height * sar.Den, 1024 * 1024), ':');
                }
                else
                {
                    _t.Opt("sample_aspect_ratio", "N/A");
                    _t.Opt("display_aspect_ratio", "N/A");
                }
                ShowPixelFormat(p.PixelFormat);
                _t.Name("color_range", ProbeTables.ColorRange((int)p.ColorRange));
                _t.Name("color_space", ProbeTables.ColorSpace(p.ColorSpace));
                _t.Name("color_transfer", ProbeTables.ColorTransfer(p.ColorTransfer));
                _t.Name("color_primaries", ProbeTables.ColorPrimaries(p.ColorPrimaries));
                _t.Name("chroma_location", ProbeTables.ChromaLocation(p.ChromaLocation), "unspecified");
                _t.Name("field_order", p.FieldOrder switch { FieldOrder.Progressive => "progressive", FieldOrder.TT => "tt", FieldOrder.BB => "bb", FieldOrder.TB => "tb", FieldOrder.BT => "bt", _ => null });
                if (known && _readFrames) _t.Int("refs", s.Frames > 0 ? dec!.References : 1);
                break;
            case MediaType.Audio:
                _t.Name("sample_fmt", p.SampleFormat == SampleFormat.None ? null : p.SampleFormat.Name);
                _t.Value("sample_rate", p.SampleRate, "Hz");
                _t.Int("channels", p.ChannelLayout.Channels);
                _t.Name("channel_layout", p.ChannelLayout.Order == ChannelOrder.Unspecified ? null : p.ChannelLayout.Describe());
                _t.Int("bits_per_sample", ProbeTables.BitsPerSample(p.CodecId));
                _t.Int("initial_padding", p.InitialPadding);
                _t.Int("seek_preroll", p.SeekPreroll);
                break;
            case MediaType.Subtitle:
                if (p.Width != 0) _t.Int("width", p.Width); else _t.Opt("width", "N/A");
                if (p.Height != 0) _t.Int("height", p.Height); else _t.Opt("height", "N/A");
                break;
        }
        if (_showPrivate)
        {
            if (dec is not null) foreach (var (k, v) in dec.ExportedOptions) _t.Str(k, v);
            foreach (var (k, v) in _d.ExportedOptions) _t.Str(k, v);
        }
        if ((_d.Flags & DemuxerFlags.ShowIds) != 0) _t.Str("id", $"0x{st.Id:x}"); else _t.Opt("id", "N/A");
        _t.Ratio("r_frame_rate", st.RealFrameRate, '/');
        _t.Ratio("avg_frame_rate", st.AvgFrameRate, '/');
        _t.Ratio("time_base", st.TimeBase, '/');
        _t.Ts("start_pts", st.StartTime);
        _t.Time("start_time", st.StartTime, st.TimeBase);
        _t.Ts("duration_ts", st.Duration);
        _t.Time("duration", st.Duration, st.TimeBase);
        if (p.BitRate > 0) _t.Value("bit_rate", p.BitRate, "bit/s"); else _t.Opt("bit_rate", "N/A");
        if (s.Frames > 0 && dec is { Par.MaxRate: > 0 }) _t.Value("max_bit_rate", dec.Par.MaxRate, "bit/s"); else _t.Opt("max_bit_rate", "N/A");
        int bits = s.Frames > 0 && dec is not null ? dec.Par.BitsPerRawSample : p.BitsPerRawSample;
        if (known && bits > 0) _t.Num("bits_per_raw_sample", bits); else _t.Opt("bits_per_raw_sample", "N/A");
        Count("nb_frames", st.FrameCount);
        Count("nb_read_frames", s.Frames);
        Count("nb_read_packets", s.Packets);
        if (_showData) _t.Data("extradata", p.ExtraData);
        if (p.ExtraData.Length > 0)
        {
            _t.Int("extradata_size", p.ExtraData.Length);
            _t.DataHash("extradata_hash", p.ExtraData);
        }
        if (_showDisposition)
        {
            _t.Begin(ids.Disposition);
            for (int i = 0; i < 32; i++) if (ProbeTables.DispositionBit(i) is { } name) _t.Int(name, (int)st.Disposition >> i & 1);
            _t.End();
        }
        if (_showStreamTags) ShowTags(st.Metadata, ids.Tags);
        ShowSideData(p.SideData, ids.SideDataList, ids.SideData, p);
        _t.End();
    }

    private void Count(string key, long n)
    {
        if (n != 0) _t.Num(key, n); else _t.Opt(key, "N/A");
    }

    private void ShowPrograms()
    {
        _t.Begin(SectionId.Programs);
        foreach (var p in _d.Programs)
        {
            _t.Begin(SectionId.Program);
            _t.Int("program_id", p.Id);
            _t.Int("program_num", p.Id);
            _t.Int("nb_streams", p.StreamIndexes.Count);
            _t.Int("pmt_pid", p.PmtPid);
            _t.Int("pcr_pid", p.PcrPid);
            if (_show[(int)SectionId.ProgramTags]) ShowTags(p.Metadata, SectionId.ProgramTags);
            _t.Begin(SectionId.ProgramStreams);
            foreach (int i in p.StreamIndexes) if (i < _streams.Count && _streams[i].Selected) ShowStream(_streams[i], s_program);
            _t.End();
            _t.End();
        }
        _t.End();
    }

    private void ShowGroup(StreamGroup g, int index)
    {
        string type = g.Type switch
        {
            StreamGroupType.TrackReference => "Track Reference",
            StreamGroupType.Lcevc => "LCEVC (Split video and enhancement)",
            _ => "Dolby Vision (Split base and enhancement layer)",
        };
        _t.Begin(SectionId.StreamGroup);
        _t.Int("index", index);
        if ((_d.Flags & DemuxerFlags.ShowIds) != 0) _t.Str("id", $"0x{g.Id:x}"); else _t.Opt("id", "N/A");
        _t.Int("nb_streams", g.StreamIndexes.Count);
        _t.Str("type", type);
        if (_show[(int)SectionId.StreamGroupComponents])
        {
            _t.Begin(SectionId.StreamGroupComponents);
            if (g.Type != StreamGroupType.TrackReference)
            {
                _t.Begin(SectionId.StreamGroupComponent, type);
                _t.Int("el_index", g.EnhancementIndex);
                _t.Int("width", g.Width);
                _t.Int("height", g.Height);
                _t.End();
            }
            _t.End();
        }
        if (_show[(int)SectionId.StreamGroupDisposition])
        {
            _t.Begin(SectionId.StreamGroupDisposition);
            for (int i = 0; i < 32; i++) if (ProbeTables.DispositionBit(i) is { } name) _t.Int(name, 0);
            _t.End();
        }
        _t.Begin(SectionId.StreamGroupStreamGroups);
        _t.End();
        _t.Begin(SectionId.StreamGroupStreams);
        foreach (int i in g.StreamIndexes) if (i < _streams.Count && _streams[i].Selected) ShowStream(_streams[i], s_group);
        _t.End();
        _t.End();
    }

    private void ShowChapters()
    {
        _t.Begin(SectionId.Chapters);
        foreach (var c in _d.Chapters)
        {
            _t.Begin(SectionId.Chapter);
            _t.Int("id", c.Id);
            _t.Ratio("time_base", c.TimeBase, '/');
            _t.Int("start", c.Start);
            _t.Time("start_time", c.Start, c.TimeBase);
            _t.Int("end", c.End);
            _t.Time("end_time", c.End, c.TimeBase);
            if (_show[(int)SectionId.ChapterTags]) ShowTags(c.Metadata, SectionId.ChapterTags);
            _t.End();
        }
        _t.End();
    }

    private void ShowFormat()
    {
        _t.Begin(SectionId.Format);
        _t.Tag("filename", _printName ?? _input!);
        _t.Int("nb_streams", _d.Streams.Count);
        _t.Int("nb_programs", _d.Programs.Count);
        _t.Int("nb_stream_groups", _d.StreamGroups.Count);
        _t.Str("format_name", _d.Name);
        if (!_bitexact) _t.Name("format_long_name", ProbeTables.FormatLongName(_d.Name));
        _t.Time("start_time", _d.StartTime, Rational.TimeBaseQ);
        _t.Time("duration", _d.Duration, Rational.TimeBaseQ);
        if (FormatRegistry.FindDemuxer(_d.Name.Split(',')[0]) is { } info && (!info.NoFile && _d.IO.Length >= 0 || _d.IO.Length > 0)) _t.Value("size", _d.IO.Length, "byte", ValueFormat.Byte); else _t.Opt("size", "N/A");
        if (_d.BitRate > 0) _t.Value("bit_rate", _d.BitRate, "bit/s"); else _t.Opt("bit_rate", "N/A");
        _t.Int("probe_score", _d.ProbeScore);
        if (_show[(int)SectionId.FormatTags]) ShowTags(_d.Metadata, SectionId.FormatTags);
        _t.End();
    }

    // ----- RFC 6381 names -----

    /// <summary>av_mime_codec_str; null when there is none.</summary>
    private static string? MimeCodec(CodecParameters p, Rational rate)
    {
        var d = p.ExtraData;
        switch (p.CodecId)
        {
            case CodecId.Vp8: return "vp8";
            case CodecId.Vorbis: return "vorbis";
            case CodecId.Opus: return "opus";
            case CodecId.Flac: return "flac";
            case CodecId.Mpeg4: return "mp4v.20";
            case CodecId.Mp2: return "mp4a.40.33";
            case CodecId.Mp3: return "mp4a.40.34";
            case CodecId.Ac3: return "ac-3";
            case CodecId.Eac3: return "ec-3";
            case CodecId.Vp9: return Vp9Name(p, rate);
            case CodecId.Aac:
                int type = d.Length >= 2 ? d[0] >> 3 : p.Profile != -99 ? p.Profile + 1 : 2;
                if (d.Length >= 2 && type == 31) type = (BinaryPrimitives.ReadUInt16BigEndian(d) >> 5 & 0x3f) + 32;
                return $"mp4a.40.{type}";
            case CodecId.H264:
                int at = d switch { [0, 0, 0, 1, var a, _, _, _, ..] when (a & 31) == 7 => 5, [0, 0, 1, var a, _, _, _, ..] when (a & 31) == 7 => 4, [1, _, _, _, ..] => 1, _ => 0 };
                return at == 0 ? null : $"{(p.CodecTag == StreamSetup.ParseTag("avc3") ? "avc3" : "avc1")}.{d[at]:x2}{d[at + 1]:x2}{d[at + 2]:x2}";
            case CodecId.Hevc: return HevcName(p);
            default: return null;
        }
    }

    private static string? HevcName(CodecParameters p)
    {
        // Annex B extradata with these tags has no name here.
        if (TagName(p.CodecTag) is not ("hvc1" or "hev1") || p.ExtraData is not { Length: >= 23 } d || d[0] == 0) return null;
        int profile = d[1] & 31, space = d[1] >> 6, level = d[12], used = 6;
        if (profile == 0 || level == 0) return null;
        uint compatibility = BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(2)), reversed = 0;
        for (int i = 0; i < 32; i++) reversed |= (compatibility >> i & 1) << (31 - i);
        string s = $"{TagName(p.CodecTag)}.{(space > 0 ? ((char)('A' + space - 1)).ToString() : "")}{profile}.{reversed:x}.{((d[1] & 32) != 0 ? 'H' : 'L')}{level}";
        while (used > 1 && d[5 + used] == 0) used--;
        for (int i = 0; i < used; i++) s += $".{d[6 + i]:x2}";
        return s;
    }

    /// <summary>ff_isom_get_vpcc_features.</summary>
    private static string Vp9Name(CodecParameters p, Rational rate)
    {
        if (PixelFormats.TryGet(p.PixelFormat) is not { } f || (f.Log2ChromaW, f.Log2ChromaH) is not ((1, 1) or (1, 0) or (0, 0))) return "vp9";
        int depth = f.Comp[0].Depth, profile = p.Profile != -99 ? p.Profile : (f.Log2ChromaH == 1 ? 0 : 1) + (depth == 8 ? 0 : 2), level = p.Level;
        if (level == -99)
        {
            long size = (long)p.Width * p.Height, samples = rate.Den == 0 ? 0 : size * rate.Num / rate.Den;
            ReadOnlySpan<(long Rate, long Size, int Level)> levels = [(829440, 36864, 10), (2764800, 73728, 11), (4608000, 122880, 20), (9216000, 245760, 21), (20736000, 552960, 30), (36864000, 983040, 31),
                (83558400, 2228224, 40), (160432128, 2228224, 41), (311951360, 8912896, 50), (588251136, 8912896, 51), (1176502272, 8912896, 52), (1176502272, 35651584, 60), (2353004544, 35651584, 61), (4706009088, 35651584, 62)];
            level = 0;
            if (size > 0) foreach (var l in levels) if (samples <= l.Rate && size <= l.Size) { level = l.Level; break; }
        }
        return string.Create(CultureInfo.InvariantCulture, $"vp09.{profile:00}.{level:00}.{depth:00}");
    }
}
