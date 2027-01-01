// Port of the metadata, chapter and disposition handling of fftools/ffmpeg_mux_init.c (LGPL-2.1-or-later).
using System.Globalization;
using SharpFF.Codec;
using SharpFF.Format;
using SharpFF.Util;

namespace SharpFF.Transcode;

internal static class StreamSetup
{
    private static readonly string[] s_audioKeys = ["iTunPGAP", "comment-iTunPGAP-eng", "iTunSMPB", "comment-iTunSMPB-eng", "gapless_playback", "iTunNORM", "comment-iTunNORM-eng"];
    private static readonly string[] s_anyKeys = ["encoded_by", "encoding_tool", "vendor_id"];
    private static readonly string[] s_anyPrefixes = ["BPS", "DURATION", "NUMBER_OF_BYTES", "NUMBER_OF_FRAMES", "_STATISTICS_TAGS", "_STATISTICS_WRITING_APP", "_STATISTICS_WRITING_DATE_UTC"];

    /// <summary>reenc_delete_stale_metadata.</summary>
    private static void DeleteStale(FileOptions o, List<MediaStream> streams, MediaStream? st, Dictionary<string, string> d, bool audio, bool video)
    {
        if (audio) foreach (var k in s_audioKeys) Delete(k, false);
        if (audio || video)
        {
            foreach (var k in s_anyKeys) Delete(k, false);
            foreach (var p in s_anyPrefixes) Delete(p, true);
        }
        foreach (var k in (ReadOnlySpan<string>)["major_brand", "minor_version", "compatible_brands"]) Delete(k, false);

        void Delete(string family, bool prefix)
        {
            foreach (string key in prefix ? d.Keys.Where(k => k.StartsWith(family, StringComparison.Ordinal)).ToArray() : d.ContainsKey(family) ? [family] : [])
                if (!IsWanted(family, key)) Meta.Remove(d, key);
        }

        // reenc_delete_metadata_key
        bool IsWanted(string family, string key)
        {
            foreach (var k in o.All("keep_metadata")) if (Matches(k.Spec) && (k.Value == key || k.Value == family)) return true;
            foreach (var m in o.All("metadata"))
                if ((m.Spec.Length > 0 || st is null) && Matches(m.Spec) && (m.Value.IndexOf('=') is >= 0 and var eq ? m.Value[..eq] : m.Value) == key) return true;
            return false;
        }

        // meta_spec_matches
        bool Matches(string spec)
        {
            if (spec.Length == 0) return true;
            return spec[0] switch
            {
                'g' => st is null,
                's' when spec.Length == 1 || spec[1] == ':' => st is not null && StreamSpecifier.Parse(ParseTarget(spec).Stream).Matches(streams, st),
                _ => false,
            };
        }
    }

    private static void Copy(Dictionary<string, string> to, Dictionary<string, string> from, bool overwrite = false)
    {
        foreach (var (k, v) in from) Meta.Set(to, k, v, overwrite: overwrite);
    }

    /// <summary>parse_meta_type: "g", "s[:stream]", "c:chapter" or "p:program".</summary>
    private static (char Type, int Index, string Stream) ParseTarget(string s)
    {
        if (s.Length == 0) return ('g', 0, "");
        switch (s[0])
        {
            case 'g': return ('g', 0, "");
            case 's' when s.Length == 1 || s[1] == ':': return ('s', 0, s.Length > 2 ? s[2..] : "");
            case 's': throw SharpFFException.InvalidArgument($"Invalid metadata specifier {s[1..]}.");
            case 'c' or 'p': return (s[0], s.Length > 2 && s[1] == ':' ? (int)CScan.Strtol(s.AsSpan(2), out _) : 0, "");
            default: throw SharpFFException.InvalidArgument($"Invalid metadata type {s[0]}.");
        }
    }

    private static Dictionary<string, string> Target(char type, int index, Dictionary<string, string> global, List<Chapter> chapters, IReadOnlyList<MediaProgram>? programs) => type switch
    {
        'g' => global,
        'c' => (uint)index < (uint)chapters.Count ? chapters[index].Metadata : throw SharpFFException.InvalidArgument($"Invalid chapter index {index} while processing metadata maps."),
        _ => programs is not null && (uint)index < (uint)programs.Count ? programs[index].Metadata : throw SharpFFException.InvalidArgument($"Invalid program index {index} while processing metadata maps."),
    };

    /// <summary>copy_meta, of_add_metadata and set_dispositions.</summary>
    public static void CopyMetadata(OutputFile file, Muxer mux, IReadOnlyList<InputFile> inputs)
    {
        var o = file.Options;
        var streams = file.Descriptions;
        bool globalManual = false, streamsManual = false, chaptersManual = false;
        foreach (var map in o.All("map_metadata"))
        {
            int index = (int)CScan.Strtol(map.Value, out int used);
            if (index >= inputs.Count) throw SharpFFException.InvalidArgument($"Invalid input file index {index} while processing metadata maps");
            var (tin, iin, sin) = ParseTarget(used < map.Value.Length ? map.Value[(used + 1)..] : "");
            var (tout, iout, sout) = ParseTarget(map.Spec);
            bool none = map.Spec.Length == 0 && index < 0;
            globalManual |= tin == 'g' || tout == 'g' || none;
            streamsManual |= tin == 's' || tout == 's' || none;
            chaptersManual |= tin == 'c' || tout == 'c' || none;
            if (index < 0) continue;
            var d = inputs[index].Demuxer;
            var from = tin != 's' ? Target(tin, iin, d.Metadata, d.Chapters, d.Programs)
                : d.Streams.Find(s => StreamSpecifier.Parse(sin).Matches(d.Streams, s, d))?.Metadata ?? throw SharpFFException.InvalidArgument($"Stream specifier {sin} does not match  any streams.");
            if (tout == 's') foreach (var s in streams) { if (StreamSpecifier.Parse(sout).Matches(streams, s, null)) Copy(s.Metadata, from); }
            else Copy(Target(tout, iout, mux.Metadata, mux.Chapters, null), from);
        }

        int chapterFile = o.Get("map_chapters") is { } mc ? ToolOptions.ParseInt(mc) : inputs.Select(static (f, i) => (f, i)).FirstOrDefault(static x => x.f.Demuxer.Chapters.Count > 0, (null!, -1)).Item2;
        if (chapterFile >= inputs.Count) throw SharpFFException.InvalidArgument($"Invalid input file index {chapterFile} in chapter mapping.");
        if (chapterFile >= 0) CopyChapters(inputs[chapterFile], file, mux, !chaptersManual);

        if (!globalManual && inputs.Count > 0)
        {
            Copy(mux.Metadata, inputs[0].Demuxer.Metadata);
            if (file.RecordingTime != long.MaxValue) Meta.Remove(mux.Metadata, "duration");
            foreach (var k in (ReadOnlySpan<string>)["creation_time", "company_name", "product_name", "product_version"]) Meta.Remove(mux.Metadata, k);
        }
        bool Encodes(MediaType t) => file.Streams.Exists(s => s.Encodes && s.Type == t);
        foreach (var k in o.All("keep_metadata"))
            if (ParseTarget(k.Spec) is var (type, _, _) && type is 'c' or 'p') Log.Warn($"-keep_metadata:{k.Spec} has no effect: nothing is removed from chapters and programs.");
        DeleteStale(o, streams, null, mux.Metadata, Encodes(MediaType.Audio), Encodes(MediaType.Video));
        foreach (var s in file.Streams)
        {
            if (!streamsManual && s.Input is not null) Copy(s.St.Metadata, s.Input.St.Metadata);
            bool enc = s.Encodes;
            DeleteStale(o, streams, s.St, s.St.Metadata, enc && s.Type == MediaType.Audio, enc && s.Type == MediaType.Video);
        }

        AddMetadata(o, streams, mux);
        SetDispositions(o, file.Streams, streams);
        if (mux.BitExact) Meta.Remove(mux.Metadata, "encoder");
        else Meta.Set(mux.Metadata, "encoder", "Lavf");
        while (mux.Metadata.Keys.FirstOrDefault(static k => k.StartsWith("encoder-", StringComparison.OrdinalIgnoreCase)) is { } key) Meta.Remove(mux.Metadata, key);
    }

    private static void CopyChapters(InputFile from, OutputFile file, Muxer mux, bool metadata)
    {
        long start = (file.StartTime == FFConst.NoPts ? 0 : file.StartTime) - from.TsOffset;
        foreach (var c in from.Demuxer.Chapters)
        {
            long offset = MathUtil.RescaleQ(start, Rational.TimeBaseQ, c.TimeBase);
            long rt = file.RecordingTime == long.MaxValue ? long.MaxValue : MathUtil.RescaleQ(file.RecordingTime, Rational.TimeBaseQ, c.TimeBase);
            if (c.End < offset) continue;
            if (rt != long.MaxValue && c.Start > rt + offset) break;
            mux.Chapters.Add(new() { Id = c.Id, TimeBase = c.TimeBase, Start = Math.Max(0, c.Start - offset), End = Math.Min(rt, c.End - offset), Metadata = metadata ? new(c.Metadata) : [] });
        }
    }

    /// <summary>of_add_metadata, with -timecode as metadata of the file.</summary>
    private static void AddMetadata(FileOptions o, List<MediaStream> streams, Muxer mux)
    {
        foreach (var m in o.Options)
        {
            if (m.Name != "metadata") continue;
            string text = m.Value;
            int eq = text.IndexOf('=');
            if (eq < 0) throw SharpFFException.InvalidArgument($"No '=' character in metadata string {text}.");
            var (type, index, spec) = ParseTarget(m.Spec);
            void Set(Dictionary<string, string> d)
            {
                if (eq + 1 < text.Length) Meta.Set(d, text[..eq], text[(eq + 1)..]); else Meta.Remove(d, text[..eq]);
            }
            if (type != 's') Set(Target(type, index, mux.Metadata, mux.Chapters, mux.Programs));
            else foreach (var s in streams) if (StreamSpecifier.Parse(spec).Matches(streams, s, null)) Set(s.Metadata);
        }
    }

    /// <summary>set_dispositions: those of the input, or those of the command line; else the first of several streams of a type becomes the default.</summary>
    private static void SetDispositions(FileOptions o, List<OutputStream> list, List<MediaStream> streams)
    {
        foreach (var s in streams) s.Disposition = 0;
        var manual = list.Select(s => o.ForStream("disposition", streams, s.St)).ToArray();
        foreach (var s in list) if (s.Input is not null) s.St.Disposition = s.Input.St.Disposition;
        if (manual.Any(static m => m is not null))
        {
            for (int i = 0; i < list.Count; i++) if (manual[i] is { } m) list[i].St.Disposition = StreamSpecifier.ParseDisposition(m, list[i].St.Disposition);
            return;
        }
        foreach (var g in list.GroupBy(static s => s.Type))
            if (g.Count() > 1 && !g.Any(static s => (s.St.Disposition & Disposition.Default) != 0) && g.FirstOrDefault(static s => (s.St.Disposition & Disposition.AttachedPic) == 0) is { } first)
                first.St.Disposition |= Disposition.Default;
    }

    /// <summary>A codec tag: a number or up to four characters.</summary>
    public static uint ParseTag(string s)
    {
        if (CScan.Strtol(s, out int used) is var n && used == s.Length) return (uint)n;
        uint tag = 0;
        for (int i = 0; i < Math.Min(s.Length, 4); i++) tag |= (uint)(byte)s[i] << (8 * i);
        return tag;
    }

    /// <summary>streamcopy_init.</summary>
    public static CodecParameters CopyParameters(CodecParameters input)
    {
        var par = input.Clone();
        if (par.CodecId == CodecId.Mp3 && par.BlockAlign is 1 or 576 or 1152 || par.CodecId == CodecId.Ac3) par.BlockAlign = 0;
        return par;
    }
}
