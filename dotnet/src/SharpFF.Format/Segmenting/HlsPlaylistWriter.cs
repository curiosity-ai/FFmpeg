// Port of libavformat/hlsplaylist.c (LGPL-2.1-or-later).
using System.Globalization;
using System.Text;
using SharpFF.Codec;

namespace SharpFF.Format.Segmenting;

/// <summary>Lines of HLS playlists, for the hls and the dash muxer.</summary>
internal static class HlsPlaylistWriter
{
    public static string F(double v) => v.ToString("F6", CultureInfo.InvariantCulture);
    public static long Round(double v) => (long)Math.Round(v);

    public static StringBuilder Version(this StringBuilder s, int version) => s.Append($"#EXTM3U\n#EXT-X-VERSION:{version}\n");

    public static void AudioRendition(this StringBuilder s, string? group, string file, string? language, int id, bool def, int channels)
    {
        if (group is null) return;
        s.Append($"#EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID=\"group_{group}\",NAME=\"audio_{id}\",DEFAULT={(def ? "YES" : "NO")},");
        if (language is not null) s.Append($"LANGUAGE=\"{language}\",");
        if (channels != 0) s.Append($"CHANNELS=\"{channels}\",");
        s.Append($"URI=\"{file}\"\n");
    }

    public static void SubtitleRendition(this StringBuilder s, string? group, string file, string? language, string? name, int id, bool def)
    {
        s.Append($"#EXT-X-MEDIA:TYPE=SUBTITLES,GROUP-ID=\"{group}\",NAME=\"{name ?? "subtitle_" + id}\",DEFAULT={(def ? "YES" : "NO")},");
        if (language is not null) s.Append($"LANGUAGE=\"{language}\",");
        s.Append($"URI=\"{file}\"\n");
    }

    public static void StreamInfo(this StringBuilder s, MediaStream? st, int bandwidth, int average, string file, string? audio, string? codecs, string? captions, string? subtitles)
    {
        if (bandwidth == 0)
        {
            Util.Log.Warn("Bandwidth info not available, set audio and video bitrates");
            return;
        }
        s.Append($"#EXT-X-STREAM-INF:BANDWIDTH={bandwidth}");
        if (average != 0) s.Append($",AVERAGE-BANDWIDTH={average}");
        if (st is { Par: { Width: > 0, Height: > 0 } }) s.Append($",RESOLUTION={st.Par.Width}x{st.Par.Height}");
        if (!string.IsNullOrEmpty(codecs)) s.Append($",CODECS=\"{codecs}\"");
        if (!string.IsNullOrEmpty(audio)) s.Append($",AUDIO=\"group_{audio}\"");
        if (!string.IsNullOrEmpty(captions)) s.Append($",CLOSED-CAPTIONS=\"{captions}\"");
        if (!string.IsNullOrEmpty(subtitles)) s.Append($",SUBTITLES=\"{subtitles}\"");
        s.Append($"\n{file}\n\n");
    }

    /// <param name="type">0 none, 1 event, 2 VOD.</param>
    public static StringBuilder Header(this StringBuilder s, int version, int allowCache, int target, long sequence, int type, bool iframes)
    {
        s.Version(version);
        if (allowCache is 0 or 1) s.Append($"#EXT-X-ALLOW-CACHE:{(allowCache == 0 ? "NO" : "YES")}\n");
        s.Append($"#EXT-X-TARGETDURATION:{target}\n#EXT-X-MEDIA-SEQUENCE:{sequence}\n");
        if (type != 0) s.Append($"#EXT-X-PLAYLIST-TYPE:{(type == 1 ? "EVENT" : "VOD")}\n");
        if (iframes) s.Append("#EXT-X-I-FRAMES-ONLY\n");
        return s;
    }

    public static void Init(this StringBuilder s, string file, bool range, long size, long pos) =>
        s.Append($"#EXT-X-MAP:URI=\"{file}\"{(range ? $",BYTERANGE=\"{size}@{pos}\"" : "")}\n");

    /// <summary>ff_hls_write_file_entry; <paramref name="date"/> (Unix time) moves on by the duration unless it is NaN.</summary>
    public static void Entry(this StringBuilder s, bool discontinuity, bool range, double duration, bool round, long size, long pos, string? baseUrl, string file, ref double date)
    {
        if (discontinuity) s.Append("#EXT-X-DISCONTINUITY\n");
        s.Append($"#EXTINF:{(round ? Round(duration).ToString() : F(duration))},\n");
        if (range) s.Append($"#EXT-X-BYTERANGE:{size}@{pos}\n");
        if (!double.IsNaN(date))
        {
            long seconds = (long)date;
            long milli = Math.Clamp(Round(1000 * (date - seconds)), 0, 999);
            var t = DateTimeOffset.FromUnixTimeSeconds(seconds).ToLocalTime();
            s.Append(CultureInfo.InvariantCulture, $"#EXT-X-PROGRAM-DATE-TIME:{t:yyyy-MM-ddTHH:mm:ss}.{milli:000}{(t.Offset < TimeSpan.Zero ? '-' : '+')}{t.Offset:hhmm}\n");
            date += duration;
        }
        s.Append(baseUrl).Append(file).Append('\n');
    }
}
