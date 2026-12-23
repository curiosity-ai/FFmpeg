// Subset of fftools/ffprobe.c: "ffprobe -bitexact -show_streams -show_format -show_chapters [-show_packets] -of json" (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json;
using FFmpeg.Codec;
using FFmpeg.Format;
using FFmpeg.Util;

namespace FFmpeg.Tool;

/// <summary>
/// probe [-show_packets] [-read_intervals [START]%[+#COUNT | +SECONDS | END]] [-select_streams v|a|s|N] [-f FORMAT] [-KEY VALUE]... FILE
/// Prints the same keys and values as the reference for the fields the port knows; other fields are left out.
/// </summary>
internal static class Probe
{
    private static readonly Rational s_us = new(1, 1_000_000);

    public static int Run(ReadOnlySpan<string> args, Stream output)
    {
        string? format = null, intervals = null, select = null, file = null;
        bool packets = false;
        var options = new CodecOptions();
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (!a.StartsWith('-')) { file = a; continue; }
            if (a == "-show_packets") { packets = true; continue; }
            if (i + 1 == args.Length) throw FFmpegException.InvalidArgument($"missing value for {a}");
            string v = args[++i];
            switch (a)
            {
                case "-f": format = v; break;
                case "-read_intervals": intervals = v; break;
                case "-select_streams": select = v; break;
                default: options[a[1..]] = v; break;
            }
        }
        if (file is null) throw FFmpegException.InvalidArgument("probe needs a file");
        using var d = FormatRegistry.Open(file, format, options);
        using var w = new Utf8JsonWriter(output, new JsonWriterOptions { Indented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        w.WriteStartObject();
        if (packets) Packets(w, d, intervals, select);
        w.WriteStartArray("streams");
        foreach (var st in d.Streams) if (Selected(st, select)) Stream(w, d, st);
        w.WriteEndArray();
        w.WriteStartArray("chapters");
        foreach (var c in d.Chapters)
        {
            w.WriteStartObject();
            w.WriteNumber("id", c.Id);
            w.WriteString("time_base", $"{c.TimeBase.Num}/{c.TimeBase.Den}");
            Ts(w, "start", c.Start);
            Time(w, "start_time", c.Start, c.TimeBase);
            Ts(w, "end", c.End);
            Time(w, "end_time", c.End, c.TimeBase);
            Tags(w, c.Metadata);
            w.WriteEndObject();
        }
        w.WriteEndArray();
        w.WriteStartObject("format");
        w.WriteNumber("nb_streams", d.Streams.Count);
        w.WriteNumber("nb_programs", d.Programs.Count);
        w.WriteString("format_name", d.Name);
        Time(w, "start_time", d.StartTime, s_us);
        Time(w, "duration", d.Duration, s_us);
        if (d.IO is { Length: >= 0 } io) w.WriteString("size", io.Length.ToString(CultureInfo.InvariantCulture));
        if (d.BitRate > 0) w.WriteString("bit_rate", d.BitRate.ToString(CultureInfo.InvariantCulture));
        Tags(w, d.Metadata);
        w.WriteEndObject();
        w.WriteEndObject();
        return 0;
    }

    private static bool Selected(MediaStream st, string? select) => select switch
    {
        null => true,
        "v" => st.Par.CodecType == MediaType.Video, "a" => st.Par.CodecType == MediaType.Audio, "s" => st.Par.CodecType == MediaType.Subtitle, "d" => st.Par.CodecType == MediaType.Data,
        _ => int.TryParse(select, out int i) && i == st.Index,
    };

    private static void Ts(Utf8JsonWriter w, string name, long ts) { if (ts != FFConst.NoPts) w.WriteNumber(name, ts); }

    private static void Time(Utf8JsonWriter w, string name, long ts, Rational tb)
    {
        if (ts != FFConst.NoPts) w.WriteString(name, (ts * ((double)tb.Num / tb.Den)).ToString("F6", CultureInfo.InvariantCulture));
    }

    private static void Tags(Utf8JsonWriter w, Dictionary<string, string> tags)
    {
        if (tags.Count == 0) return;
        w.WriteStartObject("tags");
        foreach (var (k, v) in tags) w.WriteString(k, v);
        w.WriteEndObject();
    }

    private static string TypeName(MediaType t) => t switch
    {
        MediaType.Video => "video", MediaType.Audio => "audio", MediaType.Data => "data", MediaType.Subtitle => "subtitle", MediaType.Attachment => "attachment", _ => "unknown",
    };

    private static void Named(Utf8JsonWriter w, string key, int value, int unspecified, string[] names)
    {
        if (value != unspecified && (uint)value < (uint)names.Length && names[value].Length > 0) w.WriteString(key, names[value]);
    }

    private static readonly string[]
        s_range = ["unknown", "tv", "pc"],
        s_space = ["gbr", "bt709", "unknown", "reserved", "fcc", "bt470bg", "smpte170m", "smpte240m", "ycgco", "bt2020nc", "bt2020c", "smpte2085", "chroma-derived-nc", "chroma-derived-c", "ictcp", "ipt-c2", "ycgco-re", "ycgco-ro"],
        s_transfer = ["reserved", "bt709", "unknown", "reserved", "bt470m", "bt470bg", "smpte170m", "smpte240m", "linear", "log100", "log316", "iec61966-2-4", "bt1361e", "iec61966-2-1", "bt2020-10", "bt2020-12", "smpte2084", "smpte428", "arib-std-b67"],
        s_primaries = ["reserved", "bt709", "unknown", "reserved", "bt470m", "bt470bg", "smpte170m", "smpte240m", "film", "bt2020", "smpte428", "smpte431", "smpte432", "", "", "", "", "", "", "", "", "", "ebu3213"],
        s_location = ["unspecified", "left", "center", "topleft", "top", "bottomleft", "bottom"],
        s_field = ["unknown", "progressive", "tt", "bb", "tb", "bt"];

    private static readonly (string Name, Disposition Flag)[] s_dispositions =
    [
        ("default", Disposition.Default), ("dub", Disposition.Dub), ("original", Disposition.Original), ("comment", Disposition.Comment), ("lyrics", Disposition.Lyrics),
        ("karaoke", Disposition.Karaoke), ("forced", Disposition.Forced), ("hearing_impaired", Disposition.HearingImpaired), ("visual_impaired", Disposition.VisualImpaired),
        ("clean_effects", Disposition.CleanEffects), ("attached_pic", Disposition.AttachedPic), ("timed_thumbnails", Disposition.TimedThumbnails),
        ("non_diegetic", Disposition.NonDiegetic), ("captions", Disposition.Captions), ("descriptions", Disposition.Descriptions), ("metadata", Disposition.Metadata),
        ("dependent", Disposition.Dependent), ("still_image", Disposition.StillImage), ("multilayer", Disposition.Multilayer),
    ];

    private static void Stream(Utf8JsonWriter w, Demuxer d, MediaStream st)
    {
        var p = st.Par;
        w.WriteStartObject();
        w.WriteNumber("index", st.Index);
        if (p.CodecId != CodecId.None) w.WriteString("codec_name", CodecDescriptors.GetName(p.CodecId));
        if (p.Profile != -99) w.WriteString("profile", p.Profile.ToString(CultureInfo.InvariantCulture));
        if (p.Level != -99) w.WriteNumber("level", p.Level);
        w.WriteString("codec_type", TypeName(p.CodecType));
        w.WriteString("codec_tag", $"0x{p.CodecTag:x4}");
        switch (p.CodecType)
        {
            case MediaType.Video:
                w.WriteNumber("width", p.Width);
                w.WriteNumber("height", p.Height);
                w.WriteNumber("has_b_frames", p.VideoDelay);
                var sar = Positive(st.SampleAspectRatio) ?? Positive(p.SampleAspectRatio);
                if (sar is { } r)
                {
                    w.WriteString("sample_aspect_ratio", $"{r.Num}:{r.Den}");
                    var dar = Rational.Reduce((long)p.Width * r.Num, (long)p.Height * r.Den, 1024 * 1024);
                    w.WriteString("display_aspect_ratio", $"{dar.Num}:{dar.Den}");
                }
                if (p.PixelFormat != PixelFormat.None) w.WriteString("pix_fmt", p.PixelFormat.ToString().ToLowerInvariant());
                Named(w, "color_range", (int)p.ColorRange, 0, s_range);
                Named(w, "color_space", p.ColorSpace, 2, s_space);
                Named(w, "color_transfer", p.ColorTransfer, 2, s_transfer);
                Named(w, "color_primaries", p.ColorPrimaries, 2, s_primaries);
                Named(w, "chroma_location", p.ChromaLocation, 0, s_location);
                Named(w, "field_order", (int)p.FieldOrder, 0, s_field);
                break;
            case MediaType.Audio:
                if (p.SampleFormat != SampleFormat.None) w.WriteString("sample_fmt", p.SampleFormat.Name);
                w.WriteString("sample_rate", p.SampleRate.ToString(CultureInfo.InvariantCulture));
                w.WriteNumber("channels", p.ChannelLayout.Channels);
                if (p.ChannelLayout.Order != ChannelOrder.Unspecified) w.WriteString("channel_layout", p.ChannelLayout.Describe());
                w.WriteNumber("initial_padding", p.InitialPadding);
                w.WriteNumber("seek_preroll", p.SeekPreroll);
                break;
            case MediaType.Subtitle:
                if (p.Width != 0) w.WriteNumber("width", p.Width);
                if (p.Height != 0) w.WriteNumber("height", p.Height);
                break;
        }
        if ((d.Flags & DemuxerFlags.ShowIds) != 0) w.WriteString("id", $"0x{st.Id:x}");
        w.WriteString("r_frame_rate", $"{st.RealFrameRate.Num}/{st.RealFrameRate.Den}");
        w.WriteString("avg_frame_rate", $"{st.AvgFrameRate.Num}/{st.AvgFrameRate.Den}");
        w.WriteString("time_base", $"{st.TimeBase.Num}/{st.TimeBase.Den}");
        Ts(w, "start_pts", st.StartTime);
        Time(w, "start_time", st.StartTime, st.TimeBase);
        Ts(w, "duration_ts", st.Duration);
        Time(w, "duration", st.Duration, st.TimeBase);
        if (p.BitRate > 0) w.WriteString("bit_rate", p.BitRate.ToString(CultureInfo.InvariantCulture));
        if (st.FrameCount != 0) w.WriteString("nb_frames", st.FrameCount.ToString(CultureInfo.InvariantCulture));
        if (p.ExtraData.Length > 0) w.WriteNumber("extradata_size", p.ExtraData.Length);
        w.WriteStartObject("disposition");
        foreach (var (name, flag) in s_dispositions) w.WriteNumber(name, (st.Disposition & flag) != 0 ? 1 : 0);
        w.WriteEndObject();
        Tags(w, st.Metadata);
        SideDataList(w, p.SideData);
        w.WriteEndObject();
    }

    private static Rational? Positive(Rational r) => Rational.Reduce(r.Num, r.Den) is { Num: > 0, Den: > 0 } v ? v : null;

    private static void SideDataList(Utf8JsonWriter w, List<SideData> list)
    {
        if (list.Count == 0) return;
        w.WriteStartArray("side_data_list");
        Span<double> m = stackalloc double[5];
        foreach (var s in list)
        {
            w.WriteStartObject();
            w.WriteString("side_data_type", FFmpeg.Format.Core.FrameCrcMuxer.SideDataName(s.Type));
            var b = s.Data.AsSpan();
            if (s.Type == PacketSideDataType.Displaymatrix && b.Length >= 36)
            {
                for (int i = 0; i < 5; i++) m[i] = BinaryPrimitives.ReadInt32LittleEndian(b[(i * 4)..]) / 65536.0;
                double s0 = double.Hypot(m[0], m[3]), s1 = double.Hypot(m[1], m[4]);
                if (s0 != 0 && s1 != 0) w.WriteNumber("rotation", (int)Math.Round(-(Math.Atan2(m[1] / s1, m[0] / s0) * 180 / Math.PI), MidpointRounding.ToEven));
            }
            else if (s.Type == PacketSideDataType.SkipSamples && b.Length == 10)
            {
                w.WriteNumber("skip_samples", BinaryPrimitives.ReadUInt32LittleEndian(b));
                w.WriteNumber("discard_padding", BinaryPrimitives.ReadUInt32LittleEndian(b[4..]));
                w.WriteNumber("skip_reason", b[8]);
                w.WriteNumber("discard_reason", b[9]);
            }
            w.WriteEndObject();
        }
        w.WriteEndArray();
    }

    /// <summary>read_interval_packets for one interval.</summary>
    private static void Packets(Utf8JsonWriter w, Demuxer d, string? interval, string? select)
    {
        long start = long.MinValue, end = long.MaxValue, relative = -1, count = long.MaxValue;
        if (interval is not null)
        {
            var parts = interval.Split('%');
            static long Micro(string s) => (long)Math.Round(double.Parse(s, CultureInfo.InvariantCulture) * 1e6);
            if (parts[0].Length > 0) start = Micro(parts[0]);
            if (parts.Length > 1 && parts[1].Length > 0)
            {
                if (parts[1].StartsWith("+#", StringComparison.Ordinal)) count = long.Parse(parts[1][2..], CultureInfo.InvariantCulture);
                else if (parts[1][0] == '+') relative = Micro(parts[1][1..]);
                else end = Micro(parts[1]);
            }
        }
        if (start != long.MinValue && !d.SeekFile(-1, -long.MaxValue, start, long.MaxValue, SeekFlags.None)) throw FFmpegException.InvalidArgument("Could not seek");
        w.WriteStartArray("packets");
        using var pkt = new Packet();
        long current = FFConst.NoPts, n = 0;
        while (d.ReadFrame(pkt))
        {
            var st = d.Streams[pkt.StreamIndex];
            if (Selected(st, select))
            {
                long pts = pkt.Pts != FFConst.NoPts ? pkt.Pts : pkt.Dts;
                if (pts != FFConst.NoPts) current = MathUtil.RescaleQ(pts, st.TimeBase, s_us);
                if (relative >= 0 && current != FFConst.NoPts) (end, relative) = (current + relative, -1);
                if (n >= count || current != FFConst.NoPts && current >= end) break;
                n++;
                w.WriteStartObject();
                w.WriteString("codec_type", TypeName(st.Par.CodecType));
                w.WriteNumber("stream_index", pkt.StreamIndex);
                Ts(w, "pts", pkt.Pts);
                Time(w, "pts_time", pkt.Pts, st.TimeBase);
                Ts(w, "dts", pkt.Dts);
                Time(w, "dts_time", pkt.Dts, st.TimeBase);
                if (pkt.Duration != 0)
                {
                    w.WriteNumber("duration", pkt.Duration);
                    Time(w, "duration_time", pkt.Duration, st.TimeBase);
                }
                w.WriteString("size", pkt.Size.ToString(CultureInfo.InvariantCulture));
                if (pkt.Position != -1) w.WriteString("pos", pkt.Position.ToString(CultureInfo.InvariantCulture));
                w.WriteString("flags", string.Concat((pkt.Flags & PacketFlags.Key) != 0 ? "K" : "_", (pkt.Flags & PacketFlags.Discard) != 0 ? "D" : "_", (pkt.Flags & PacketFlags.Corrupt) != 0 ? "C" : "_"));
                if (pkt.SideData is { } sd) SideDataList(w, sd);
                w.WriteEndObject();
            }
            pkt.Unref();
        }
        w.WriteEndArray();
    }
}
