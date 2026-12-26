// Port of the -pass / -passlogfile handling of fftools/ffmpeg_mux_init.c and fftools/ffmpeg_enc.c (LGPL-2.1-or-later).
using System.Globalization;
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Transcode;

/// <summary>Reads and writes the statistics of two-pass encodes.</summary>
internal static class TwoPass
{
    private static int Pass(CodecOptions o) => o.TryGetValue("pass", out var s) && int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : 0;
    private static string LogName(CodecOptions o, int index) => $"{o.GetValueOrDefault("passlogfile") ?? "ffmpeg2pass"}-{index}.log";

    public static void ReadLog(CodecOptions o, int index)
    {
        if ((Pass(o) & 2) == 0) return;
        try { o["stats_in"] = File.ReadAllText(LogName(o, index)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new SharpFFException(ErrorCode.IO, $"Error reading log file '{LogName(o, index)}' for pass-2 encoding"); }
    }

    public static void WriteLog(CodecOptions o, int index, string? stats)
    {
        if ((Pass(o) & 1) != 0 && stats is not null) File.WriteAllText(LogName(o, index), stats);
    }
}
