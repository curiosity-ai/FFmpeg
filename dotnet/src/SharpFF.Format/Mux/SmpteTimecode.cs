// Port of libavutil/timecode.c, the part that muxers use (LGPL-2.1-or-later).
using System.Text.RegularExpressions;
using SharpFF.Util;

namespace SharpFF.Format.Mux;

internal static partial class SmpteTimecode
{
    [GeneratedRegex(@"^\s*([+-]?\d+):\s*([+-]?\d+):\s*([+-]?\d+)(.)\s*([+-]?\d+)", RegexOptions.Singleline)]
    private static partial Regex Syntax();

    /// <summary>The fields of hh:mm:ss[:;.]ff.</summary>
    public static (int H, int M, int S, char Separator, int F)? Split(string text)
    {
        var m = Syntax().Match(text);
        return m.Success && int.TryParse(m.Groups[1].Value, out int h) && int.TryParse(m.Groups[2].Value, out int min) && int.TryParse(m.Groups[3].Value, out int s) &&
            int.TryParse(m.Groups[5].Value, out int f) ? (h, min, s, m.Groups[4].Value[0], f) : null;
    }

    /// <summary>av_timecode_init_from_string, or av_timecode_init without a text.</summary>
    public static (int Start, int Fps, bool Drop) Create(Rational rate, string? text)
    {
        int fps = rate.Den == 0 || rate.Num == 0 ? -1 : (int)((rate.Num + rate.Den / 2L) / rate.Den);
        Match? m = text is null ? null : Syntax().Match(text);
        if (m is { Success: false }) throw SharpFFException.InvalidData("Unable to parse timecode, syntax: hh:mm:ss[:;.]ff");
        bool drop = m is not null && m.Groups[4].Value != ":";
        if (fps <= 0) throw SharpFFException.InvalidArgument("Valid timecode frame rate must be specified. Minimum value is 1");
        if (drop && fps % 30 != 0) throw SharpFFException.InvalidArgument("Drop frame is only allowed with multiples of 30000/1001 FPS");
        if (m is null) return (0, fps, false);
        long hh = N(1), mm = N(2), s = hh * 3600 + mm * 60 + N(3), start = s * fps + N(5);
        if (s != (int)s || start != (int)start) throw SharpFFException.InvalidArgument("timecode out of range");
        long minutes = 60 * hh + mm;
        if (drop) start -= fps / 30 * 2 * (minutes - minutes / 10);
        return ((int)start, fps, drop);

        int N(int g) => int.TryParse(m.Groups[g].Value, out int v) ? v : throw SharpFFException.InvalidArgument("timecode out of range");
    }

    /// <summary>av_timecode_get_smpte_from_framenum; the number includes the start.</summary>
    public static uint ToSmpte(Rational rate, int fps, bool drop, int frame)
    {
        if (drop && fps % 30 == 0)
        {
            int dropped = fps / 30 * 2, per10 = fps / 30 * 17982, d = frame / per10, m = frame % per10;
            frame += 9 * dropped * d + dropped * ((m - dropped) / (per10 / 10));
        }
        int ff = (int)((uint)frame % (uint)fps), ss = (int)((uint)frame / (uint)fps % 60), mm = (int)(frame / (fps * 60L) % 60), hh = (int)(frame / (fps * 3600L) % 24);
        return Pack(rate, drop, hh, mm, ss, ff);
    }

    /// <summary>av_timecode_get_smpte.</summary>
    public static uint Pack(Rational rate, bool drop, int hh, int mm, int ss, int ff)
    {
        uint tc = 0;
        if (rate.Num > 30L * rate.Den)
        {
            if (ff % 2 == 1) tc |= rate.Num == 50L * rate.Den ? 1u << 7 : 1u << 23;
            ff /= 2;
        }
        hh %= 24;
        mm = Math.Clamp(mm, 0, 59);
        ss = Math.Clamp(ss, 0, 59);
        ff %= 40;
        return tc | (drop ? 1u << 30 : 0) | (uint)(ff / 10 << 28 | ff % 10 << 24 | ss / 10 << 20 | ss % 10 << 16 | mm / 10 << 12 | mm % 10 << 8 | hh / 10 << 4 | hh % 10);
    }
}
