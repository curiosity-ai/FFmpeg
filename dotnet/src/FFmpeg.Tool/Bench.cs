using System.Diagnostics;
using System.Runtime;
using FFmpeg.Codec;
using FFmpeg.Format;
using FFmpeg.Util;

namespace FFmpeg.Tool;

/// <summary>
/// In-process CPU time measurements that exclude start-up and JIT compilation.
///   ffmpeg-net bench [-n passes] [-map a|v] -i FILE      decode one stream, demuxed to memory beforehand (tools/bench.sh)
///   ffmpeg-net bench run [-n passes] -- ARGS...          a whole ffmpeg-net command line: encode, scale, remux... (tools/bench-cmd.sh)
/// Every measurement first runs untimed warm-up passes until tiered compilation has settled. jit_ms is the JIT time that still
/// fell into the timed passes; it must be close to 0 for the result to count.
/// </summary>
internal static class Bench
{
    private const int MinWarmupPasses = 3;
    private static readonly TimeSpan s_minWarmup = TimeSpan.FromSeconds(1.5), s_maxWarmup = TimeSpan.FromSeconds(20);

    /// <summary>Warms up, then returns the best CPU time (user + system) in ms, allocated bytes of the last pass, and JIT ms inside timed passes.</summary>
    private static (double BestMs, long Alloc, double JitMs, int Warmups) Measure(int passes, Action pass)
    {
        long start = Stopwatch.GetTimestamp();
        int warmups = 0;
        while (true)
        {
            var (jit0, cpu0) = (JitInfo.GetCompilationTime(), Environment.CpuUsage.UserTime);
            pass();
            // tier-1 promotion is triggered by a 100 ms quiet-period timer and compiled in the background
            Thread.Sleep(150);
            warmups++;
            // methods called once per pass keep trickling in for ~30 passes; they are irrelevant once they are < 2% of the time
            bool settled = JitInfo.GetCompilationTime() - jit0 <= (Environment.CpuUsage.UserTime - cpu0) * 0.02;
            var elapsed = Stopwatch.GetElapsedTime(start);
            if (elapsed > s_maxWarmup || settled && warmups >= MinWarmupPasses && elapsed > s_minWarmup) break;
        }

        double best = double.MaxValue;
        long alloc = 0;
        var jit = JitInfo.GetCompilationTime();
        using var proc = Process.GetCurrentProcess();
        for (int i = 0; i < passes; i++)
        {
            long a0 = GC.GetTotalAllocatedBytes();
            proc.Refresh();
            var t0 = proc.TotalProcessorTime;
            pass();
            proc.Refresh();
            best = Math.Min(best, (proc.TotalProcessorTime - t0).TotalMilliseconds);
            alloc = GC.GetTotalAllocatedBytes() - a0;
        }
        return (best, alloc, (JitInfo.GetCompilationTime() - jit).TotalMilliseconds, warmups);
    }

    private static int RunCommand(ReadOnlySpan<string> a)
    {
        int n = 5, i = 0;
        for (; i < a.Length && a[i] != "--"; i++) if (a[i] == "-n") n = int.Parse(a[++i]);
        string[] args = a[Math.Min(i + 1, a.Length)..].ToArray();
        var r = Measure(n, () =>
        {
            if (Transcoder.Run(ToolOptions.Parse(args)) != 0) throw FFmpegException.InvalidArgument("command failed");
        });
        Console.Error.WriteLine($"best_ms={r.BestMs:F1} alloc_total={r.Alloc} jit_ms={r.JitMs:F1} warmups={r.Warmups}");
        return 0;
    }

    public static int Run(ReadOnlySpan<string> a)
    {
        if (a.Length > 0 && a[0] == "run") return RunCommand(a[1..]);
        if (a.Length > 0 && a[0] == "sys") return MachineInfo.Run(a.Length > 1 ? a[1] : null);
        int n = 8;
        string input = "", map = "";
        for (int i = 0; i + 1 < a.Length; i += 2)
            switch (a[i]) { case "-n": n = int.Parse(a[i + 1]); break; case "-i": input = a[i + 1]; break; case "-map": map = a[i + 1]; break; }
        using var d = FormatRegistry.Open(input);
        var type = map == "a" ? MediaType.Audio : map == "v" || d.Streams.Exists(static s => s.Par.CodecType == MediaType.Video) ? MediaType.Video : MediaType.Audio;
        MediaStream? st = d.Streams.Find(s => s.Par.CodecType == type);
        var packets = new List<Packet>();
        using (var p = new Packet())
            while (d.ReadFrame(p))
            {
                st ??= d.Streams.Find(s => s.Par.CodecType == type);
                if (st is null || p.StreamIndex != st.Index) { p.Unref(); continue; }
                var q = new Packet();
                q.MoveFrom(p);
                packets.Add(q);
            }
        if (st is null) throw FFmpegException.InvalidArgument("no such stream");

        long frames = 0;
        using var frame = new Frame();
        var r = Measure(n, () =>
        {
            frames = 0;
            using var dec = CodecRegistry.CreateDecoder(st.Par);
            dec.PacketTimeBase = st.TimeBase;
            foreach (var p in packets)
            {
                try { dec.Send(p); } catch (FFmpegException) { }
                while (dec.TryReceive(frame)) frames++;
            }
            dec.SendEof();
            while (dec.TryReceive(frame)) frames++;
        });
        Console.WriteLine($"frames={frames} best_ms={r.BestMs:F1} alloc_per_frame={r.Alloc / Math.Max(frames, 1)} jit_ms={r.JitMs:F1} warmups={r.Warmups}");
        return 0;
    }
}
