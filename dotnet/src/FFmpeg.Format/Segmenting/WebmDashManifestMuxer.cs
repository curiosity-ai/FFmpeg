// Port of libavformat/webmdashenc.c (LGPL-2.1-or-later).
using System.Globalization;
using FFmpeg.Codec;
using FFmpeg.Util;

namespace FFmpeg.Format.Segmenting;

/// <summary>DASH manifest for WebM files that were read with the demuxer of the same name.</summary>
internal sealed class WebmDashManifestMuxer : Muxer
{
    private const string Prefix = "webm_dash_manifest_";
    private readonly List<(string Id, List<int> Streams)> _sets = [];
    private bool _live;
    private int _representation;

    public override bool TsNegative => false;

    private static string? Get(MediaStream st, string key) => st.Metadata.GetValueOrDefault(Prefix + key);
    private static string? Escaped(MediaStream st, string key) => Get(st, key) is { } s ? OptionText.EscapeXml(s, true).Replace("&apos;", "'") : null;
    private static FFmpegException Invalid(string s = "The input lacks metadata of the webm_dash_manifest demuxer") => FFmpegException.InvalidArgument(s);

    private double Length()
    {
        double max = 0;
        foreach (var st in Streams)
            if (Get(st, "duration") is { } s && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double d)) max = Math.Max(max, d);
        return max / 1000;
    }

    private void ParseSets()
    {
        string s = Options.Text("adaptation_sets") ?? throw Invalid("The 'adaptation_sets' option must be set.");
        int p = 0;
        while (p < s.Length)
        {
            if (s[p] == ' ')
            {
                p++;
                continue;
            }
            int comma = s.IndexOf(',', p);
            if (string.CompareOrdinal(s, p, "id=", 0, 3) != 0 || comma < 0 || comma - p - 3 >= 10 || string.CompareOrdinal(s, comma + 1, "streams=", 0, 8) != 0) throw Invalid("invalid adaptation_sets");
            _sets.Add((s[(p + 3)..comma], []));
            p = comma + 9;
            while (true)
            {
                int e = p;
                while (e < s.Length && char.IsAsciiDigit(s[e])) e++;
                if (e == p || e < s.Length && s[e] is not (' ' or ',') || !int.TryParse(s.AsSpan(p, e - p), out int n) || n >= Streams.Count) throw Invalid("Invalid stream number in adaptation_sets");
                _sets[^1].Streams.Add(n);
                p = e + 1;
                if (e >= s.Length || s[e] == ' ') break;
            }
        }
    }

    public override void WriteHeader()
    {
        foreach (var st in Streams)
            if (st.Par.CodecId is not (CodecId.Vp8 or CodecId.Vp9 or CodecId.Av1 or CodecId.Vorbis or CodecId.Opus)) throw Invalid("only VP8, VP9, AV1, Vorbis and Opus are supported");
        _live = Options.Bool("live");
        ParseSets();
        var (io, length) = (IO, FormatUtil.G(Length()));
        io.WriteUtf8($"<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<MPD\n  xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\"\n  xmlns=\"urn:mpeg:DASH:schema:MPD:2011\"\n" +
            $"  xsi:schemaLocation=\"urn:mpeg:DASH:schema:MPD:2011\"\n  type=\"{(_live ? "dynamic" : "static")}\"\n{(_live ? "" : $"  mediaPresentationDuration=\"PT{length}S\"\n")}  minBufferTime=\"PT1S\"\n" +
            $"  profiles=\"{(_live ? "urn:mpeg:dash:profile:isoff-live:2011\"\n" : "urn:mpeg:dash:profile:webm-on-demand:2012\">\n")}");
        if (_live)
        {
            string depth = FormatUtil.G(Options.TryGetValue("time_shift_buffer_depth", out var d) ? double.Parse(d, CultureInfo.InvariantCulture) : 60);
            io.WriteUtf8($"  availabilityStartTime=\"{(BitExact ? "" : DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss'Z'", CultureInfo.InvariantCulture))}\"\n  timeShiftBufferDepth=\"PT{depth}S\"\n" +
                $"  minimumUpdatePeriod=\"PT{Options.Int("minimum_update_period", 0, 0)}S\">\n");
            if (Options.Text("utc_timing_url") is { } url) io.WriteUtf8($"<UTCTiming\n  schemeIdUri=\"urn:mpeg:dash:utc:http-iso:2014\"\n  value=\"{url}\"/>\n");
        }
        io.WriteUtf8($"<Period id=\"0\" start=\"PT0S\"{(_live ? "" : $" duration=\"PT{length}S\"")} >\n");
        foreach (var (id, streams) in _sets) WriteSet(id, streams);
        io.WriteUtf8("</Period>\n</MPD>\n");
    }

    private bool Matches(List<int> set, Func<MediaStream, bool> f)
    {
        for (int i = 1; i < set.Count; i++) if (!f(Streams[set[i]])) return false;
        return true;
    }

    private static (string Name, string Id) Split(MediaStream st)
    {
        string s = Escaped(st, "file_name") ?? throw Invalid();
        int underscore = s.LastIndexOf('_'), period = underscore < 0 ? -1 : s.IndexOf('.', underscore);
        return period < 0 ? throw Invalid("the file name must be <name>_<id>.<extension>") : (s[..underscore], s[(underscore + 1)..period]);
    }

    private void WriteSet(string id, List<int> set)
    {
        var (io, st) = (IO, Streams[set[0]]);
        var par = st.Par;
        bool video = par.CodecType == MediaType.Video, width = true, height = true, rate = true;
        string type = video ? "video" : "audio";
        if (video) (width, height) = (!_live && Matches(set, s => s.Par.Width == par.Width), !_live && Matches(set, s => s.Par.Height == par.Height));
        else rate = !_live && Matches(set, s => s.Par.SampleRate == par.SampleRate);
        io.WriteUtf8($"<AdaptationSet id=\"{id}\" mimeType=\"{type}/webm\" codecs=\"{CodecDescriptors.GetName(par.CodecId)}\"");
        if (st.Metadata.TryGetValue("language", out var lang)) io.WriteUtf8($" lang=\"{OptionText.EscapeXml(lang, true).Replace("&apos;", "'")}\"");
        if (video && width) io.WriteUtf8($" width=\"{par.Width}\"");
        if (video && height) io.WriteUtf8($" height=\"{par.Height}\"");
        if (!video && rate) io.WriteUtf8($" audioSamplingRate=\"{par.SampleRate}\"");
        bool switching = Get(st, "track_number") is { } track &&
            Matches(set, s => Get(s, "track_number")?.StartsWith(track, StringComparison.Ordinal) == true && s.Par.CodecId == par.CodecId && s.Par.ExtraData.AsSpan().SequenceEqual(par.ExtraData));
        bool aligned = _live || Get(st, "cue_timestamps") is { } cues && Matches(set, s => Get(s, "cue_timestamps")?.StartsWith(cues, StringComparison.Ordinal) == true);
        bool sap = _live || set.TrueForAll(i => Get(Streams[i], "cluster_keyframe") is { } k && !k.StartsWith('0'));
        io.WriteUtf8($" bitstreamSwitching=\"{(switching ? "true" : "false")}\" subsegmentAlignment=\"{(aligned ? "true" : "false")}\" subsegmentStartsWithSAP=\"{(sap ? 1 : 0)}\">\n");
        if (_live)
        {
            string name = Split(st).Name;
            io.WriteUtf8($"<ContentComponent id=\"1\" type=\"{type}\"/>\n<SegmentTemplate timescale=\"1000\" duration=\"{Options.Int("chunk_duration_ms", 1000, 0)}\" media=\"{name}_$RepresentationID$_$Number$.chk\"" +
                $" startNumber=\"{Options.Int("chunk_start_index", 0, 0)}\" initialization=\"{name}_$RepresentationID$.hdr\"/>\n");
        }
        foreach (int i in set) WriteRepresentation(Streams[i], _live ? Split(Streams[i]).Id : _representation++.ToString(), !width, !height, !rate);
        io.WriteUtf8("</AdaptationSet>\n");
    }

    private void WriteRepresentation(MediaStream st, string id, bool width, bool height, bool rate)
    {
        var (io, par) = (IO, st.Par);
        bool video = par.CodecType == MediaType.Video;
        io.WriteUtf8($"<Representation id=\"{id}\"");
        io.WriteUtf8($" bandwidth=\"{Escaped(st, "bandwidth") ?? (_live ? video ? "1000000" : "128000" : throw Invalid())}\"");
        if (video && width) io.WriteUtf8($" width=\"{par.Width}\"");
        if (video && height) io.WriteUtf8($" height=\"{par.Height}\"");
        if (!video && rate) io.WriteUtf8($" audioSamplingRate=\"{par.SampleRate}\"");
        if (_live) io.WriteUtf8($" codecs=\"{CodecDescriptors.GetName(par.CodecId)}\" mimeType=\"{(video ? "video" : "audio")}/webm\" startsWithSAP=\"1\">");
        else
        {
            if (Escaped(st, "initialization_range") is not { } init || Escaped(st, "cues_start") is not { } start || Escaped(st, "cues_end") is not { } end || Escaped(st, "file_name") is not { } file) throw Invalid();
            io.WriteUtf8($">\n<BaseURL>{file}</BaseURL>\n<SegmentBase\n  indexRange=\"{start}-{end}\">\n<Initialization\n  range=\"0-{init}\" />\n</SegmentBase>\n");
        }
        io.WriteUtf8("</Representation>\n");
    }

    public override void WritePacket(Packet p) => throw new FFmpegException(ErrorCode.EndOfFile, "A manifest has no packets");
}
