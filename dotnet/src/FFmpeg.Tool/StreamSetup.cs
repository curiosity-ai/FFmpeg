// Port of the parts of fftools/ffmpeg_mux_init.c that fill the output streams (LGPL-2.1-or-later).
using FFmpeg.Codec;
using FFmpeg.Format;
using FFmpeg.Util;

namespace FFmpeg.Tool;

internal static class StreamSetup
{
    private static readonly string[] s_audioKeys = ["iTunPGAP", "comment-iTunPGAP-eng", "iTunSMPB", "comment-iTunSMPB-eng", "gapless_playback", "iTunNORM", "comment-iTunNORM-eng"];
    private static readonly string[] s_anyKeys = ["encoded_by", "encoding_tool", "vendor_id"];
    private static readonly string[] s_anyPrefixes = ["BPS", "DURATION", "NUMBER_OF_BYTES", "NUMBER_OF_FRAMES", "_STATISTICS_TAGS", "_STATISTICS_WRITING_APP", "_STATISTICS_WRITING_DATE_UTC"];

    /// <summary>reenc_delete_stale_metadata.</summary>
    private static void DeleteStale(Dictionary<string, string> d, bool audio, bool video)
    {
        if (audio) foreach (var k in s_audioKeys) if (d.ContainsKey(k)) Meta.Remove(d, k);
        if (audio || video)
        {
            foreach (var k in s_anyKeys) if (d.ContainsKey(k)) Meta.Remove(d, k);
            foreach (var p in s_anyPrefixes) while (d.Keys.FirstOrDefault(k => k.StartsWith(p, StringComparison.Ordinal)) is { } k) Meta.Remove(d, k);
        }
        foreach (var k in (ReadOnlySpan<string>)["major_brand", "minor_version", "compatible_brands"]) if (d.ContainsKey(k)) Meta.Remove(d, k);
    }

    /// <summary>copy_meta for the global metadata and the chapters.</summary>
    public static void CopyGlobal(Demuxer d, Muxer m, bool encodesAudio, bool encodesVideo)
    {
        foreach (var (k, v) in d.Metadata) Meta.Set(m.Metadata, k, v, overwrite: false);
        foreach (var k in (ReadOnlySpan<string>)["creation_time", "company_name", "product_name", "product_version"]) Meta.Remove(m.Metadata, k);
        DeleteStale(m.Metadata, encodesAudio, encodesVideo);
        foreach (var c in d.Chapters)
            if (c.End >= 0) m.Chapters.Add(new() { Id = c.Id, TimeBase = c.TimeBase, Start = Math.Max(0, c.Start), End = c.End, Metadata = c.Metadata });
    }

    /// <summary>The identification of init_muxer, after all other metadata.</summary>
    public static void Identify(Muxer m)
    {
        if (m.BitExact) Meta.Remove(m.Metadata, "encoder");
        else Meta.Set(m.Metadata, "encoder", "Lavf");
        while (m.Metadata.Keys.FirstOrDefault(static k => k.StartsWith("encoder-", StringComparison.OrdinalIgnoreCase)) is { } k) Meta.Remove(m.Metadata, k);
    }

    /// <summary>Metadata of an output stream; encoder is the name of its encoder, or null for a stream copy.</summary>
    public static Dictionary<string, string> StreamMetadata(MediaStream input, string? encoder)
    {
        var d = new Dictionary<string, string>();
        if (encoder is not null) d["encoder"] = "Lavc " + encoder;
        foreach (var (k, v) in input.Metadata) Meta.Set(d, k, v, overwrite: false);
        DeleteStale(d, encoder is not null && input.Par.CodecType == MediaType.Audio, encoder is not null && input.Par.CodecType == MediaType.Video);
        return d;
    }

    /// <summary>InputFilterPriv.opts.fallback: a frame with the parameters of the decoder, null if they are incomplete.</summary>
    public static Frame? FallbackFrame(CodecParameters p)
    {
        var f = new Frame();
        if (p.CodecType == MediaType.Video)
        {
            if (p.PixelFormat == PixelFormat.None || p.Width <= 0 || p.Height <= 0) return null;
            f.AllocVideo(p.PixelFormat, p.Width, p.Height);
            f.SampleAspectRatio = p.SampleAspectRatio;
            (f.ColorRange, f.ColorPrimaries, f.ColorTransfer, f.ColorSpace, f.ChromaLocation) = (p.ColorRange, p.ColorPrimaries, p.ColorTransfer, p.ColorSpace, p.ChromaLocation);
            return f;
        }
        if (p.SampleFormat == SampleFormat.None || p.SampleRate <= 0 || p.ChannelLayout.Channels <= 0) return null;
        f.AllocAudio(p.SampleFormat, p.ChannelLayout, 1, p.SampleRate);
        return f;
    }

    /// <summary>streamcopy_init.</summary>
    public static CodecParameters CopyParameters(CodecParameters input)
    {
        var par = input.Clone();
        if (par.CodecId == CodecId.Mp3 && par.BlockAlign is 1 or 576 or 1152 || par.CodecId == CodecId.Ac3) par.BlockAlign = 0;
        return par;
    }

    /// <summary>set_dispositions: of several streams of a type without a default one, the first is made the default.</summary>
    public static void SetDispositions(Muxer m)
    {
        foreach (var g in m.Streams.GroupBy(static s => s.Par.CodecType))
            if (g.Count() > 1 && !g.Any(static s => (s.Disposition & Disposition.Default) != 0) && g.FirstOrDefault(static s => (s.Disposition & Disposition.AttachedPic) == 0) is { } first)
                first.Disposition |= Disposition.Default;
    }
}
