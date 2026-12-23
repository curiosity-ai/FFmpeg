namespace FFmpeg.Tests;
public class ZzFuzzTmp
{
    [Fact]
    public void All()
    {
        string list = Environment.GetEnvironmentVariable("ZZ_LIST")!, log = Environment.GetEnvironmentVariable("ZZ_LOG")!;
        int it = int.Parse(Environment.GetEnvironmentVariable("ZZ_N") ?? "12");
        foreach (var f in File.ReadAllLines(list))
        {
            if (!File.Exists(f) || new FileInfo(f).Length > 12_000_000) continue;
            foreach (int kind in new[] { 0, 1 })
            {
                var w = System.Diagnostics.Stopwatch.StartNew(); long a = GC.GetTotalAllocatedBytes();
                string r = "ok";
                var t = new Thread(() => { try { if (kind == 0) Fuzz.Run(f, it, null, 25); else DemuxFuzz.Run(f, it); } catch (Exception e) { r = "FAIL " + (e.InnerException ?? e).ToString().Replace("\n", " | ")[..Math.Min(700, (e.InnerException ?? e).ToString().Length)]; } }, 16 << 20) { IsBackground = true };
                t.Start(); if (!t.Join(90_000)) r = "HANG";
                File.AppendAllText(log, $"{(kind == 0 ? "dec" : "dmx")} {w.ElapsedMilliseconds}ms {(GC.GetTotalAllocatedBytes() - a) >> 20}MB {f} {r}\n");
            }
        }
    }
}
