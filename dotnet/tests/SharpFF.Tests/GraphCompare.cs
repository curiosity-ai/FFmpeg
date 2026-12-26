using System.Text;
using System.Text.RegularExpressions;
using SharpFF.Util;

namespace SharpFF.Tests;

/// <summary>
/// Compares filter graphs. Unlike in <see cref="Reference"/>, arguments may have spaces.
/// A graph that starts with @ is a complex one; without an input file the graph itself is a lavfi input.
/// </summary>
internal static class GraphCompare
{
    public const string PcmOut = "-c:a pcm_f64le -f framecrc";

    private static string[] Arguments(string input, string graph, string output)
    {
        bool video = input.EndsWith("y4m");
        string[] source = input.Length == 0 ? ["-f", "lavfi", "-i", graph] : ["-i", input], filter = input.Length == 0 ? [] : [graph[0] == '@' ? "-filter_complex" : video ? "-vf" : "-af", graph.TrimStart('@')];
        return ["-copyts", "-bitexact", .. source, .. video ? new[] { "-sws_flags", "+accurate_rnd+bitexact" } : [], .. filter, "-fps_mode", "passthrough", "-enc_time_base", "filter", "-bitexact", .. output.Split(' '), "-y"];
    }

    public static (byte[] Data, string Log) CWithLog(string input, string graph, string output, bool scalar, string level)
    {
        string tmp = Path.GetTempFileName();
        try
        {
            var (code, _, log) = Reference.ExecTo(tmp, Path.Combine(Reference.RefDir, "ffmpeg"), ["-v", level, "-nostdin", "-threads", "1", "-filter_threads", "1", .. scalar ? new[] { "-cpuflags", "0" } : [], .. Arguments(input, graph, output), tmp]);
            Assert.True(code == 0, "C: " + log);
            return (File.ReadAllBytes(tmp), log);
        }
        finally { File.Delete(tmp); }
    }

    public static byte[] C(string input, string graph, string output, bool scalar) => CWithLog(input, graph, output, scalar, "error").Data;

    public static byte[] Port(string input, string graph, string output)
    {
        string tmp = Path.GetTempFileName();
        try
        {
            Assert.Equal(0, Transcode.Transcoder.Run(Transcode.ToolOptions.Parse([.. Arguments(input, graph, output), tmp])));
            return File.ReadAllBytes(tmp);
        }
        finally { File.Delete(tmp); }
    }

    public static void Same(string input, string graph, string output, bool scalar = false)
    {
        string c = Encoding.Latin1.GetString(C(input, graph, output, scalar));
        Assert.False(string.IsNullOrWhiteSpace(c), "reference produced no output");
        Assert.Equal(c, Encoding.Latin1.GetString(Port(input, graph, output)));
    }

    /// <summary>In turn stereo s16, 5.1 float and mono s32: all three for every graph would take minutes.</summary>
    public static void Audio(string graph, bool scalar = false) =>
        Same((graph.Length % 5) switch { 0 => FilterTests.Surround, 1 => FilterTests.Mono32, _ => FilterTests.Stereo }, graph, PcmOut, scalar);

    /// <summary>Also compares the lines that filters log. Returns whether there are any.</summary>
    public static bool SameLog(string input, string graph)
    {
        var (data, c) = CWithLog(input, graph, PcmOut, false, "info");
        var log = new StringBuilder();
        var (sink, level) = (Log.Sink, Log.Level);
        (Log.Sink, Log.Level) = ((_, m) => { lock (log) log.Append(m).Append('\n'); }, LogLevel.Info);
        byte[] port;
        try { port = Port(input, graph, PcmOut); }
        finally { (Log.Sink, Log.Level) = (sink, level); }
        Assert.Equal(Encoding.Latin1.GetString(data), Encoding.Latin1.GetString(port));
        string expected = Lines(c);
        Assert.Equal(expected, Lines(log.ToString()));
        return expected.Length > 0;
    }

    private static string Lines(string s) => string.Join('\n', s.Split('\n', '\r').Where(static l => l.StartsWith("[Parsed_")).Select(static l => Regex.Replace(l, " @ 0x[0-9a-f]+", "")));

    /// <summary>SNR in dB against C with its assembly, of the port or of C without assembly.</summary>
    public static double Snr(string input, string graph, bool self)
    {
        const string o = "-c:a pcm_f32le -f f32le";
        byte[] r = C(input, graph, o, false), n = self ? C(input, graph, o, true) : Port(input, graph, o);
        Assert.NotEmpty(r);
        Assert.Equal(r.Length, n.Length);
        double signal = 0, error = 0;
        for (int i = 0; i + 4 <= r.Length; i += 4)
        {
            double a = BitConverter.ToSingle(r, i), d = a - BitConverter.ToSingle(n, i);
            signal += a * a;
            error += d * d;
        }
        return error == 0 ? double.PositiveInfinity : 10 * Math.Log10(signal / error);
    }
}
