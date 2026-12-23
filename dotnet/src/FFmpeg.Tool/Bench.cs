using System.Diagnostics;
using FFmpeg.Codec;
using FFmpeg.Format;
using FFmpeg.Util;

namespace FFmpeg.Tool;

/// <summary>
/// ffmpeg-net bench [-n iterations] [-map a|v] -i FILE : demuxes one stream to memory, then decodes it repeatedly and prints the
/// best CPU time per pass (after JIT warm-up) plus managed bytes allocated per frame. tools/bench.sh compares it with the C tool.
/// </summary>
internal static class Bench
{
    public static int Run(ReadOnlySpan<string> a)
    {
        int n = 8;
        string input = "", map = "";
        for (int i = 0; i + 1 < a.Length; i += 2)
            switch (a[i]) { case "-n": n = int.Parse(a[i + 1]); break; case "-i": input = a[i + 1]; break; case "-map": map = a[i + 1]; break; }
        using var d = FormatRegistry.Open(input);
        var type = map == "a" ? MediaType.Audio : map == "v" || d.Streams.Exists(static s => s.Par.CodecType == MediaType.Video) ? MediaType.Video : MediaType.Audio;
        MediaStream? st = d.Streams.Find(s => s.Par.CodecType == type);
        var packets = new List<Packet>();
        using (var p = new Packet())
            while (d.ReadPacket(p))
            {
                st ??= d.Streams.Find(s => s.Par.CodecType == type);
                if (st is null || p.StreamIndex != st.Index) { p.Unref(); continue; }
                var q = new Packet();
                q.MoveFrom(p);
                packets.Add(q);
            }
        if (st is null) throw FFmpegException.InvalidArgument("no such stream");

        double best = double.MaxValue;
        long frames = 0, alloc = 0;
        var proc = Process.GetCurrentProcess();
        using var frame = new Frame();
        for (int i = 0; i < n; i++)
        {
            frames = 0;
            long a0 = GC.GetTotalAllocatedBytes();
            proc.Refresh();
            var t0 = proc.UserProcessorTime;
            using (var dec = CodecRegistry.CreateDecoder(st.Par))
            {
                dec.PacketTimeBase = st.TimeBase;
                foreach (var p in packets)
                {
                    try { dec.Send(p); } catch (FFmpegException) { }
                    while (dec.TryReceive(frame)) frames++;
                }
                dec.SendEof();
                while (dec.TryReceive(frame)) frames++;
            }
            proc.Refresh();
            best = Math.Min(best, (proc.UserProcessorTime - t0).TotalMilliseconds);
            alloc = GC.GetTotalAllocatedBytes() - a0;
        }
        Console.WriteLine($"frames={frames} best_ms={best:F1} alloc_per_frame={alloc / Math.Max(frames, 1)}");
        return 0;
    }
}
