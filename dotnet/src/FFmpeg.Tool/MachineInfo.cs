using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace FFmpeg.Tool;

/// <summary>
/// "ffmpeg-net bench sys [baseline file]": CPU metadata plus a ~1 s synthetic benchmark (scalar, SIMD, cache, memory), printed with every
/// benchmark so that a changed, throttled or noisy VM is noticed. The first run stores the baseline; later runs compare with it.
/// </summary>
internal static class MachineInfo
{
    private static ulong s_sink;

    public static int Run(string? baselineFile)
    {
        string cpu = ReadField("/proc/cpuinfo", "model name") ?? RuntimeInformation.ProcessArchitecture.ToString();
        string id = string.Join(' ', new[] { "vendor_id", "cpu family", "model", "stepping", "microcode" }.Select(k => ReadField("/proc/cpuinfo", k) ?? "?"));
        string isa = string.Join(',', new (string, bool)[]
        {
            ("avx2", Avx2.IsSupported), ("fma", Fma.IsSupported), ("bmi2", Bmi2.IsSupported), ("avx512bw", Avx512BW.IsSupported),
            ("avx512vbmi", Avx512Vbmi.IsSupported), ("v256", Vector256.IsHardwareAccelerated), ("v512", Vector512.IsHardwareAccelerated),
        }.Where(static x => x.Item2).Select(static x => x.Item1));
        string mhz = ReadField("/proc/cpuinfo", "cpu MHz") ?? "?";
        string l3 = ReadField("/proc/cpuinfo", "cache size") ?? "?";
        string mem = ReadField("/proc/meminfo", "MemTotal") ?? "?";
        string load = File.Exists("/proc/loadavg") ? File.ReadAllText("/proc/loadavg").Trim() : "?";
        long steal0 = Steal();

        var results = new (string Name, string Unit, double Value)[]
        {
            ("scalar", "Gop/s", Best(Scalar, 100_000_000 * 2.0)),
            ("simd_i16", "Gop/s", Best(SimdInt, 50_000_000.0 * 4 * 16)),
            ("simd_fma", "GFlop/s", Best(SimdFma, 50_000_000.0 * 4 * 16)),
            ("copy_L2", "GB/s", Best(static () => Copy(256 << 10, 4000), (256 << 10) * 4000.0)),
            ("copy_mem", "GB/s", Best(static () => Copy(128 << 20, 2), (128 << 20) * 2.0)),
        };
        long steal = Steal() - steal0;

        Console.WriteLine($"machine: {cpu} [{id}] {Environment.ProcessorCount} cpus {mhz} MHz L3 {l3} mem {mem} | isa {isa} | .NET {Environment.Version}");
        Console.WriteLine($"synthetic: {string.Join("  ", results.Select(static r => string.Create(CultureInfo.InvariantCulture, $"{r.Name}={r.Value:F1} {r.Unit}")))} | loadavg {load} steal_ticks {steal}");
        if (baselineFile is null) return 0;

        string key = $"{cpu}|{id}|{Environment.ProcessorCount}|{isa}|{Environment.Version}";
        if (!File.Exists(baselineFile))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(baselineFile))!);
            File.WriteAllLines(baselineFile, [key, .. results.Select(static r => string.Create(CultureInfo.InvariantCulture, $"{r.Name} {r.Value:F2}"))]);
            Console.WriteLine($"baseline: stored in {baselineFile}");
            return 0;
        }
        var lines = File.ReadAllLines(baselineFile);
        bool ok = true;
        if (lines[0] != key)
        {
            ok = false;
            Console.WriteLine($"WARNING: MACHINE CHANGED, do not compare with earlier numbers. was: {lines[0]}");
        }
        foreach (var (name, _, value) in results)
        {
            var old = lines.FirstOrDefault(l => l.StartsWith(name + " ", StringComparison.Ordinal));
            if (old is null) continue;
            double b = double.Parse(old.AsSpan(name.Length + 1), CultureInfo.InvariantCulture), change = 100 * (value / b - 1);
            // memory bandwidth is shared with every other process, so it gets more slack
            if (Math.Abs(change) <= (name == "copy_mem" ? 35 : 15)) continue;
            ok = false;
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"WARNING: {name} is {change:+0;-0}% vs baseline ({b:F1} -> {value:F1}): other load, throttling or a different VM"));
        }
        if (ok) Console.WriteLine("baseline: same machine, same speed");
        return 0;
    }

    private static string? ReadField(string file, string key)
    {
        if (!File.Exists(file)) return null;
        foreach (var l in File.ReadLines(file))
        {
            int c = l.IndexOf(':');
            if (c > 0 && l.AsSpan(0, c).Trim().SequenceEqual(key)) return l[(c + 1)..].Trim();
        }
        return null;
    }

    /// <summary>Time taken by the hypervisor for other guests, in ticks.</summary>
    private static long Steal()
    {
        if (!File.Exists("/proc/stat")) return 0;
        var f = File.ReadLines("/proc/stat").First().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return f.Length > 8 ? long.Parse(f[8]) : 0;
    }

    /// <summary>Best of several short runs in 1e9 units/s of user CPU time (unaffected by preemption, like the benchmarks). The first runs double as JIT warm-up.</summary>
    private static double Best(Func<ulong> f, double units)
    {
        double best = 0;
        for (int i = 0; i < 8; i++)
        {
            var t = Environment.CpuUsage.UserTime;
            s_sink += f();
            best = Math.Max(best, units / Math.Max((Environment.CpuUsage.UserTime - t).TotalSeconds, 1e-6) / 1e9);
            if (i == 2) Thread.Sleep(120); // lets tier-1 code arrive
        }
        return best;
    }

    private static ulong Scalar()
    {   // dependent chain: rotate + add, tracks core frequency
        ulong x = s_sink | 1;
        for (int i = 0; i < 100_000_000; i++) x = BitOperations.RotateLeft(x, 7) + 0x9E3779B97F4A7C15;
        return x;
    }

    private static ulong SimdInt()
    {
        var k = Vector256.Create((short)3);
        Vector256<short> a = k, b = k + k, c = b + k, d = c + k;
        for (int i = 0; i < 50_000_000; i++) { a = a * k; b = b * k; c = c * k; d = d * k; }
        return (ulong)Vector256.Sum(a ^ b ^ c ^ d);
    }

    private static ulong SimdFma()
    {
        var k = Vector256.Create(0.999f);
        Vector256<float> a = k, b = k + k, c = b + k, d = c + k;
        for (int i = 0; i < 50_000_000; i++)
        {
            a = Vector256.MultiplyAddEstimate(a, k, k);
            b = Vector256.MultiplyAddEstimate(b, k, k);
            c = Vector256.MultiplyAddEstimate(c, k, k);
            d = Vector256.MultiplyAddEstimate(d, k, k);
        }
        return (ulong)Vector256.Sum(a + b + c + d);
    }

    private static byte[] s_src = [], s_dst = [];
    private static ulong Copy(int size, int count)
    {
        if (s_src.Length != size) (s_src, s_dst) = (new byte[size], new byte[size]);
        s_src.AsSpan().Fill(1);
        for (int i = 0; i < count; i++) s_src.CopyTo(s_dst, 0);
        return s_dst[size / 2];
    }
}
