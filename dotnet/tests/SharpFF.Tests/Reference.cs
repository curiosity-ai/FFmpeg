using System.Diagnostics;
using System.Text;

namespace SharpFF.Tests;

/// <summary>Runs the reference C ffmpeg and the in-process port on the same arguments. Missing reference = test failure, never a skip.</summary>
public static class Reference
{
    public static readonly string DotnetDir = FindRoot();
    public static readonly string RefDir = Environment.GetEnvironmentVariable("FFREF_DIR") ?? Path.Combine(DotnetDir, "artifacts/reference");
    /// <summary>Second reference, with OpenH264, kvazaar, libvpx and LAME (tools/build-reference-encoders.sh). Tests are skipped without it.</summary>
    public static readonly string EncoderRef = Environment.GetEnvironmentVariable("FFREF_ENCODERS_DIR") ?? Path.Combine(DotnetDir, "artifacts/reference-encoders");
    /// <summary>The same with a LAME without SSE code and fast-math (tools/build-reference-lame.sh). Tests are skipped without it.</summary>
    public static readonly string LameRef = Environment.GetEnvironmentVariable("FFREF_LAME_DIR") ?? Path.Combine(DotnetDir, "artifacts/reference-lame/plain");
    public static readonly string FateDir = Environment.GetEnvironmentVariable("FATE") ?? Path.Combine(DotnetDir, "artifacts/fate-suite");
    private static readonly string s_media = Directory.CreateDirectory(Path.Combine(DotnetDir, "artifacts/test-media")).FullName;
    private static readonly HttpClient s_http = new();
    private static readonly Lock s_lock = new();

    private static string FindRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "SharpFF.slnx"))) return d.FullName;
        throw new InvalidOperationException("dotnet/ root not found");
    }

    /// <summary>Runs a tool, returns stdout; throws with stderr on a non-zero exit code.</summary>
    public static byte[] Exec(string file, params string[] args)
    {
        var (code, data, err) = ExecAny(file, args);
        return code == 0 ? data : throw new InvalidOperationException($"{file} {string.Join(' ', args)} failed ({code}): {err}");
    }

    /// <summary>Runs a tool, returns its exit code, stdout and stderr.</summary>
    public static (int Code, byte[] Output, string Error) ExecAny(string file, params string[] args) => ExecTo(null, file, args);

    /// <summary>The same for a command that writes one file, which is among the arguments. Uses <see cref="ReferenceCache"/>.</summary>
    public static (int Code, byte[] Output, string Error) ExecTo(string? output, string file, params string[] args)
    {
        if (ReferenceCache.Key(file, args, output) is not { } key) return Start(file, args);
        if (ReferenceCache.TryLoad(key, out var result, out var written))
        {
            if (output is not null) File.WriteAllBytes(output, written);
            return result;
        }
        result = Start(file, args);
        // not when the command changed one of its temporary input files
        if (ReferenceCache.Key(file, args, output) == key) ReferenceCache.Store(key, args, output, result, output is null || !File.Exists(output) ? [] : File.ReadAllBytes(output));
        return result;
    }

    private static (int Code, byte[] Output, string Error) Start(string file, string[] args)
    {
        var psi = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        p.StandardInput.Close();
        var err = p.StandardError.ReadToEndAsync();
        var ms = new MemoryStream();
        p.StandardOutput.BaseStream.CopyTo(ms);
        p.WaitForExit();
        return (p.ExitCode, ms.ToArray(), err.Result);
    }

    /// <summary>Reference ffmpeg with stdout capture.</summary>
    public static byte[] FFmpeg(params string[] args)
    {
        string exe = Path.Combine(RefDir, "ffmpeg");
        if (!File.Exists(exe)) throw new InvalidOperationException("reference ffmpeg missing: run dotnet/tools/build-reference.sh");
        return Exec(exe, ["-v", "error", "-nostdin", .. args]);
    }

    /// <summary>Reference ffmpeg that writes one file.</summary>
    private static void Write(string dir, string output, params string[] args)
    {
        var (code, _, err) = ExecTo(output, Path.Combine(dir, "ffmpeg"), ["-v", "error", "-nostdin", .. args]);
        if (code != 0) throw new InvalidOperationException($"ffmpeg {string.Join(' ', args)} failed ({code}): {err}");
    }

    /// <summary>
    /// Creates (once, cached by name) a test file with the reference encoder. The name must be unique for the arguments.
    /// systemFFmpeg uses the distribution's ffmpeg (libx264, libmp3lame, ...) as the encoder.
    /// </summary>
    public static string Media(string name, string args, bool systemFFmpeg = false)
    {
        string path = Path.Combine(s_media, name);
        lock (s_lock)
        {
            if (File.Exists(path)) return path;
            string tmp = Path.Combine(s_media, "tmp-" + Environment.ProcessId + "-" + name);
            string[] a = [.. args.Split(' ', StringSplitOptions.RemoveEmptyEntries), "-y", tmp];
            if (systemFFmpeg) Exec("ffmpeg", ["-v", "error", "-nostdin", .. a]); else FFmpeg(a);
            File.Move(tmp, path, true);
            return path;
        }
    }

    /// <summary>Local path of a FATE sample, downloaded on first use.</summary>
    public static string Fate(string rel)
    {
        string path = Path.Combine(FateDir, rel);
        lock (s_lock)
        {
            if (File.Exists(path)) return path;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var data = s_http.GetByteArrayAsync("https://fate-suite.ffmpeg.org/" + rel).GetAwaiter().GetResult();
            string tmp = path + "." + Environment.ProcessId;
            File.WriteAllBytes(tmp, data);
            File.Move(tmp, path, true);
            return path;
        }
    }

    /// <summary>The options of the port: -cpuflags only concerns the C library.</summary>
    private static string[] PortOptions(string s)
    {
        string[] a = Split(s);
        int i = Array.IndexOf(a, "-cpuflags");
        return i < 0 ? a : [.. a[..i], .. a[(i + 2)..]];
    }

    /// <summary>Output of the port (in process) for "-i input outArgs".</summary>
    public static byte[] Net(string input, string outArgs, string inArgs = "")
    {
        string tmp = Path.GetTempFileName();
        try
        {
            string[] a = ["-copyts", "-bitexact", .. PortOptions(inArgs), "-i", input, "-fps_mode", "passthrough", "-enc_time_base", "demux", "-bitexact", .. Split(outArgs), "-y", tmp];
            Assert.Equal(0, Transcode.Transcoder.Run(Transcode.ToolOptions.Parse(a)));
            return File.ReadAllBytes(tmp);
        }
        finally { File.Delete(tmp); }
    }

    /// <param name="dir">Directory of another reference build.</param>
    public static byte[] Ref(string input, string outArgs, string inArgs = "", string? dir = null)
    {
        string tmp = Path.GetTempFileName();
        try
        {
            Write(dir ?? RefDir, tmp, ["-filter_threads", "1", "-copyts", "-threads", "1", "-bitexact", .. Split(inArgs), "-i", input, "-fps_mode", "passthrough", "-enc_time_base", "demux", "-bitexact", .. Split(outArgs), "-y", tmp]);
            return File.ReadAllBytes(tmp);
        }
        finally { File.Delete(tmp); }
    }

    /// <summary>Asserts byte-identical output of both tools, e.g. outArgs = "-map 0:v:0 -f framemd5".</summary>
    public static void AssertSame(string input, string outArgs = "-f framemd5", string inArgs = "", bool hashOnly = false, string? dir = null)
    {
        string r = Encoding.Latin1.GetString(Ref(input, outArgs, inArgs, dir)), n = Encoding.Latin1.GetString(Net(input, outArgs, inArgs));
        if (hashOnly) (r, n) = (HashOnly(r), HashOnly(n));
        Assert.False(string.IsNullOrWhiteSpace(r), "reference produced no output");
        Assert.Equal(r, n);
    }

    /// <summary>
    /// The same as <see cref="AssertSame"/> for a damaged copy of a FATE sample, without threads: what is left of a damaged picture shows
    /// what its buffer held before, so take only streams for which C itself always gives the same.
    /// </summary>
    /// <param name="errors">Bytes to change, as "position:xor position:xor ...", or "cut" for the first two thirds of the file.</param>
    public static void AssertDamagedSame(string rel, string errors, string outArgs)
    {
        byte[] d = File.ReadAllBytes(Fate(rel));
        if (errors == "cut") d = d[..(d.Length * 2 / 3)];
        else
            foreach (string e in errors.Split(' '))
            {
                int[] v = [.. e.Split(':').Select(int.Parse)];
                d[v[0]] ^= (byte)v[1];
            }
        string tmp = Path.Combine(Path.GetTempPath(), $"damaged-{Guid.NewGuid():N}{Path.GetExtension(rel)}");
        try
        {
            File.WriteAllBytes(tmp, d);
            AssertSame(tmp, outArgs, "-threads 1");
        }
        finally { File.Delete(tmp); }
    }

    private static string HashOnly(string s) => string.Join('\n', s.Split('\n').Where(static l => l.Length > 0 && l[0] != '#')
        .Select(static l => l.Split(',')).Select(static f => $"{f[0]},{f[4]},{f[5]}"));

    /// <summary>
    /// For float codecs: decodes both to f32le and returns (max absolute difference, SNR in dB). Lengths must match exactly.
    /// </summary>
    public static (double MaxDiff, double Snr) CompareFloat(string input, string extraOut = "", string? refDecoder = null, string inArgs = "")
    {
        byte[] r = Ref(input, extraOut + " -c:a pcm_f32le -f f32le", refDecoder is null ? inArgs : inArgs + " -c:a " + refDecoder), n = Net(input, extraOut + " -c:a pcm_f32le -f f32le", inArgs);
        Assert.NotEmpty(r);
        Assert.Equal(r.Length, n.Length);
        double max = 0, sig = 0, err = 0;
        for (int i = 0; i + 4 <= r.Length; i += 4)
        {
            double a = BitConverter.ToSingle(r, i), d = a - BitConverter.ToSingle(n, i);
            max = Math.Max(max, Math.Abs(d));
            sig += a * a;
            err += d * d;
        }
        return (max, err == 0 ? double.PositiveInfinity : 10 * Math.Log10(sig / err));
    }

    private static string[] Split(string s) => s.Split(' ', StringSplitOptions.RemoveEmptyEntries);
}
