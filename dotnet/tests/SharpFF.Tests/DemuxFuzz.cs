using System.Diagnostics;
using SharpFF.Codec;
using SharpFF.Format;
using SharpFF.Util;

namespace SharpFF.Tests;

/// <summary>Opens, reads and seeks damaged copies of a file: only SharpFFException may escape, in bounded time and memory.</summary>
internal static class DemuxFuzz
{
    /// <param name="headerTag">Half of the runs damage the 4 KB following this text (or the start of the file).</param>
    public static void Run(string file, int iterations = 40, string? headerTag = null)
    {
        iterations *= int.TryParse(Environment.GetEnvironmentVariable("FUZZ_FACTOR"), out int f) ? f : 1;
        byte[] data = File.ReadAllBytes(file);
        if (data.Length > 3_000_000) data = data[..3_000_000];
        int header = headerTag is null ? 0 : Math.Max(0, data.AsSpan().IndexOf(System.Text.Encoding.ASCII.GetBytes(headerTag)));
        for (int i = 0; i < iterations; i++)
        {
            var rnd = new Random(i);
            byte[] d = i % 5 == 4 ? data[..rnd.Next(1, data.Length)] : (byte[])data.Clone();
            if (i % 5 != 4)
                for (int n = i % 5 switch { 0 => 1, 1 => 3, 2 => 10, _ => 60 }; n > 0; n--)
                {
                    int at = i % 2 == 0 ? header + rnd.Next(Math.Min(d.Length - header, 4096)) : rnd.Next(d.Length);
                    d[at] = rnd.Next(4) switch { 0 => 0, 1 => 0xff, 2 => (byte)(d[at] ^ 1 << rnd.Next(8)), _ => (byte)rnd.Next(256) };
                }
            var time = Stopwatch.StartNew();
            long before = GC.GetAllocatedBytesForCurrentThread();
            try { Read(d, Path.GetExtension(file), rnd); }
            catch (Exception e) when (e is not SharpFFException) { throw new InvalidOperationException($"{file}, iteration {i}: {e.Message}", e); }
            catch (SharpFFException) { }
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.True(time.ElapsedMilliseconds < 20_000, $"{file}, iteration {i}: {time.ElapsedMilliseconds} ms");
            Assert.True(allocated < 600_000_000, $"{file}, iteration {i}: {allocated} bytes");
        }
    }

    private static void Read(byte[] data, string extension, Random rnd)
    {
        string tmp = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName() + extension);
        File.WriteAllBytes(tmp, data);
        try
        {
            using var demux = FormatRegistry.Open(tmp);
            using var pkt = new Packet();
            long total = 0;
            for (int pass = 0; pass < 3; pass++)
            {
                for (int n = 0; n < 200_000 && total < 1_000_000_000 && demux.ReadFrame(pkt); n++)
                {
                    total += pkt.Size;
                    pkt.Unref();
                }
                demux.SeekFile(-1, long.MinValue, rnd.Next(3_000_000), long.MaxValue, SeekFlags.None);
            }
        }
        finally { File.Delete(tmp); }
    }
}
