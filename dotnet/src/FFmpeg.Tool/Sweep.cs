using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using FFmpeg.Codec;
using FFmpeg.Format;
using FFmpeg.Transcode;
using FFmpeg.Util;

namespace FFmpeg.Tool;

/// <summary>
/// ffmpeg-net sweep: compares demuxing, decoding and remuxing of FATE samples with the reference binary (tools/fate-sweep.sh).
/// The port runs in process, so a thousand samples do not cost a thousand JIT warm-ups; results of the reference are cached.
/// A difference that a line of the gap file explains is reported as GAP, everything else as DIFF.
/// libavformat decodes the first frames to find stream parameters, so a decoder that is not ported also changes what is demuxed and
/// muxed. That is only accepted as a gap when the output is identical to that of the reference running without the same decoders.
/// </summary>
internal sealed class Sweep
{
    private const int TimeoutMs = 120_000;
    private enum Status { Ok, Gap, Diff }
    private sealed record Result(string Check, Status Status, string Note, string? Detail = null);
    private sealed record Gap(string Sample, string Check, string Reason) { public int Uses; }

    private readonly string _ref, _fate, _work, _cache;
    private readonly List<Gap> _gaps = [];
    private readonly HashSet<string> _checks;
    private readonly bool _verbose;

    private Sweep(string reference, string fate, string work, string gapFile, HashSet<string> checks, bool verbose)
    {
        (_ref, _fate, _work, _checks, _verbose) = (reference, fate, work, checks, verbose);
        _cache = Directory.CreateDirectory(Path.Combine(work, "cache-" + File.GetLastWriteTimeUtc(reference).Ticks.ToString("x"))).FullName;
        foreach (var line in File.ReadLines(gapFile))
        {
            if (line.Length == 0 || line[0] == '#') continue;
            var f = line.Split((char[]?)null, 4, StringSplitOptions.RemoveEmptyEntries);
            if (f is ["check", var sample, var check, var reason]) _gaps.Add(new(sample, check, reason));
            else throw FFmpegException.InvalidArgument($"{gapFile}: bad line '{line}'");
        }
        FindMissingDecoders();
    }

    public static int Run(ReadOnlySpan<string> a)
    {
        string reference = "", fate = "", work = "", gaps = "", list = "";
        HashSet<string> checks = ["demux", "decode", "remux"];
        bool verbose = false;
        int jobs = 2;
        var patterns = new List<string>();
        for (int i = 0; i < a.Length; i++)
            switch (a[i])
            {
                case "-ref": reference = a[++i]; break;
                case "-fate": fate = a[++i]; break;
                case "-work": work = a[++i]; break;
                case "-gaps": gaps = a[++i]; break;
                case "-list": list = a[++i]; break;
                case "-only": checks = [.. a[++i].Split(',')]; break;
                case "-j": jobs = int.Parse(a[++i]); break;
                case "-v": verbose = true; break;
                default: patterns.Add(a[i]); break;
            }
        Log.Level = LogLevel.Quiet;
        LavfiDemuxer.Register();
        var sweep = new Sweep(reference, fate, work, gaps, checks, verbose);
        var samples = File.ReadLines(list).Where(l => l.Length > 0 && l[0] != '#' && (patterns.Count == 0 || patterns.Exists(p => Match(p, l)))).ToArray();
        var totals = new ConcurrentDictionary<(string, Status), int>();
        int clean = 0, gapped = 0, different = 0;
        Parallel.ForEach(Partitioner.Create(samples, EnumerablePartitionerOptions.NoBuffering), new ParallelOptions { MaxDegreeOfParallelism = jobs }, sample =>
        {
            var results = sweep.Check(sample);
            var worst = results.Count == 0 ? Status.Ok : results.Max(static r => r.Status);
            foreach (var r in results) totals.AddOrUpdate((r.Check.Split('.')[0], r.Status), 1, static (_, n) => n + 1);
            Interlocked.Increment(ref worst == Status.Ok ? ref clean : ref worst == Status.Gap ? ref gapped : ref different);
            var sb = new StringBuilder($"{worst.ToString().ToUpperInvariant(),-4} {sample} ");
            sb.AppendJoin("; ", results.Select(static r => $"{r.Check}={r.Status.ToString().ToLowerInvariant()}{(r.Note.Length > 0 ? $" ({r.Note})" : "")}"));
            if (verbose) foreach (var r in results) if (r is { Status: Status.Diff, Detail: { } d }) sb.Append($"\n     {r.Check}: {d.Replace("\n", "\n       ")}");
            lock (totals) Console.WriteLine(sb.ToString());
        });
        Console.WriteLine($"\n{samples.Length} samples: {clean} identical, {gapped} with known gaps only, {different} with unexplained differences");
        foreach (var g in totals.GroupBy(static t => t.Key.Item1).OrderBy(static g => g.Key))
            Console.WriteLine($"  {g.Key,-7} " + string.Join(", ", g.OrderBy(static t => t.Key.Item2).Select(static t => $"{t.Value} {t.Key.Item2.ToString().ToLowerInvariant()}")));
        Console.WriteLine("  decoders that are not ported, and the number of samples: " + string.Join(", ", sweep._missingUsed.OrderByDescending(static m => m.Value).ThenBy(static m => m.Key, StringComparer.Ordinal).Select(static m => $"{m.Key} {m.Value}")));
        if (patterns.Count == 0 && checks.Count == 3)
            foreach (var g in sweep._gaps.Where(static g => g.Uses == 0)) Console.WriteLine($"  unused gap: {g.Sample} {g.Check} {g.Reason}");
        return different > 0 ? 1 : 0;
    }

    /// <summary>Glob match: * is any string.</summary>
    private static bool Match(string pattern, string s) => System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(pattern, s, ignoreCase: false);

    private List<Result> Check(string sample)
    {
        string path = Path.Combine(_fate, sample);
        var results = new List<Result>();
        if (!File.Exists(path)) return [new("fetch", Status.Diff, "sample missing")];
        if (_checks.Contains("demux")) results.Add(Explain(sample, CompareText(path, "demux", s_demux, [])));
        if (_checks.Contains("decode")) results.Add(Explain(sample, CompareDecoded(path)));
        if (_checks.Contains("remux"))
            foreach (string fmt in RemuxFormats(sample)) results.Add(Explain(sample, CompareFile(path, fmt)));
        return results;
    }

    /// <summary>The same container and one other.</summary>
    private static string[] RemuxFormats(string sample) => Path.GetExtension(sample).ToLowerInvariant() switch
    {
        ".mov" or ".qt" or "" => ["mov", "matroska"],
        ".mp4" or ".m4v" or ".ism" => ["mp4", "matroska"],
        ".m4a" or ".m4b" => ["ipod", "matroska"],
        ".3gp" => ["3gp", "matroska"],
        ".webm" => ["webm", "mp4"],
        ".mkv" or ".mka" or ".mks" or ".mk3d" => ["matroska", "mov"],
        ".avi" or ".divx" => ["avi", "matroska"],
        ".ts" or ".m2ts" or ".mts" => ["mpegts", "matroska"],
        ".mpg" or ".mpeg" or ".vob" or ".pva" => ["mpegts", "matroska"], // there is no MPEG-PS muxer yet
        ".flv" or ".f4v" => ["flv", "mp4"],
        ".ivf" => ["ivf", "webm"],
        ".ogg" or ".ogv" or ".oga" or ".opus" or ".spx" => ["ogg", "matroska"],
        ".wav" => ["wav", "avi"],
        ".w64" => ["w64", "wav"],
        ".caf" => ["caf", "mov"],
        ".aif" or ".aiff" or ".aifc" => ["aiff", "mov"],
        ".au" or ".snd" => ["au", "wav"],
        ".dv" => ["avi", "mov"],
        ".aac" or ".adts" or ".latm" => ["adts", "ipod"],
        ".flac" => ["flac", "ogg"],
        ".ac3" or ".eac3" => ["wav", "mpegts"],
        _ => ["matroska", "avi"],
    };

    private Result Explain(string sample, Result r)
    {
        if (r.Status != Status.Diff) return r;
        foreach (var g in _gaps)
            if (Match(g.Sample, sample) && Match(g.Check, r.Check))
            {
                Interlocked.Increment(ref g.Uses);
                return r with { Status = Status.Gap, Note = g.Reason };
            }
        return r;
    }

    // ---- running both tools

    private sealed record Output(int Exit, string Error, string File);

    private static readonly string[] s_demux = ["-map", "0", "-c", "copy", "-copy_unknown", "-f", "framecrc"];
    private static readonly string[] s_refIn = ["-v", "error", "-nostdin", "-copyts", "-threads", "1", "-noautorotate", "-bitexact", "-i"],
        s_netIn = ["-copyts", "-noautorotate", "-bitexact", "-i"], s_refOut = ["-fps_mode", "passthrough", "-enc_time_base", "demux", "-bitexact"];

    private readonly HashSet<string> _missingCodecs = [];
    private readonly ConcurrentDictionary<string, int> _missingUsed = [];
    private string[] _portedDecoders = [];

    /// <summary>
    /// Compares the decoders of both tools. _portedDecoders becomes the -codec_whitelist with all decoders of the reference except those of
    /// the codecs that are not ported.
    /// </summary>
    private void FindMissingDecoders()
    {
        var ported = Enum.GetValues<CodecId>().Where(static id => CodecRegistry.FindDecoder(id) is not null).Select(CodecDescriptors.GetName).ToHashSet();
        var psi = new ProcessStartInfo(_ref) { RedirectStandardOutput = true };
        foreach (var x in (string[])["-v", "quiet", "-decoders"]) psi.ArgumentList.Add(x);
        using var p = Process.Start(psi)!;
        var names = new List<string>();
        foreach (var line in p.StandardOutput.ReadToEnd().Split('\n').SkipWhile(static l => !l.Contains("------")).Skip(1))
        {
            var f = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (f.Length < 2) continue;
            int at = line.IndexOf("(codec ", StringComparison.Ordinal);
            string codec = at < 0 ? f[1] : line[(at + 7)..line.IndexOf(')', at)];
            if (ported.Contains(codec)) names.Add(f[1]);
            else _missingCodecs.Add(codec);
        }
        p.WaitForExit();
        _portedDecoders = ["-codec_whitelist", string.Join(',', names)];
    }

    /// <summary>The codecs of a sample whose decoders are not ported, or "".</summary>
    private string MissingDecoders(string path) => string.Join(", ", ReferenceText(path, s_demux, []).Text.Split('\n')
        .Where(static l => l.StartsWith("#codec_id ", StringComparison.Ordinal)).Select(static l => l[(l.IndexOf(": ", StringComparison.Ordinal) + 2)..]).Where(_missingCodecs.Contains).Distinct());

    private Output RunReference(string path, string[] args, string file, string[]? extra = null, bool portedOnly = false)
    {
        var psi = new ProcessStartInfo(_ref) { RedirectStandardError = true };
        foreach (var x in (string[])[.. portedOnly ? _portedDecoders : [], .. s_refIn, path, .. s_refOut, .. extra ?? [], .. args, "-y", file]) psi.ArgumentList.Add(x);
        using var p = Process.Start(psi)!;
        var err = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(TimeoutMs)) p.Kill();
        p.WaitForExit();
        return new(p.ExitCode, err.Result, file);
    }

    private Output RunPort(string path, string[] args, string file)
    {
        var o = ToolOptions.Parse([.. s_netIn, path, .. s_refOut, .. args, "-y", file]);
        int exit = -1;
        string error = "";
        var t = new Thread(() =>
        {
            try { exit = Transcoder.Run(o); }
            catch (FFmpegException e)
            {
                exit = 1;
                error = $"{e.Code}: {e.Message}";
            }
            catch (IOException e) { (exit, error) = (1, e.Message); }
            catch (Exception e) { (exit, error) = (-2, "CRASH " + e); }
        }, 16 << 20) { IsBackground = true };
        t.Start();
        return t.Join(TimeoutMs) ? new(exit, error, file) : new(-3, "HANG", file);
    }

    /// <summary>
    /// Damaged pictures can show the old content of frame buffers. The jobs of this process share the buffer pool, so such a sample is
    /// decoded again alone.
    /// </summary>
    private static string? RunFreshProcess(string path, string[] args, string file)
    {
        var psi = new ProcessStartInfo(Environment.ProcessPath!) { RedirectStandardError = true };
        if (Path.GetFileNameWithoutExtension(psi.FileName) == "dotnet") psi.ArgumentList.Add(typeof(Sweep).Assembly.Location);
        foreach (var a in (string[])["-v", "quiet", .. s_netIn, path, .. s_refOut, .. args, "-y", file]) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        p.StandardError.ReadToEnd();
        p.WaitForExit();
        return p.ExitCode == 0 ? ReadAndDelete(file) : null;
    }

    private string TempFile(string ext) => Path.Combine(_work, $"tmp-{Environment.ProcessId}-{Guid.NewGuid():N}.{ext}");

    /// <summary>Output text of the reference, preceded by its exit code; cached.</summary>
    private string CachedReference(string path, string key, Func<string> create)
    {
        string name = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{Path.GetRelativePath(_fate, path)}|{key}|{string.Join(' ', s_refIn)}|{string.Join(' ', s_refOut)}")))[..24];
        string file = Path.Combine(_cache, name);
        if (File.Exists(file)) return File.ReadAllText(file);
        string text = create();
        File.WriteAllText(file + ".tmp", text);
        File.Move(file + ".tmp", file, true);
        return text;
    }

    private (int Exit, string Text) ReferenceText(string path, string[] args, string[] extra, bool portedOnly = false)
    {
        string s = CachedReference(path, (portedOnly ? _portedDecoders[1] : "") + string.Join(' ', extra) + "|" + string.Join(' ', args), () =>
        {
            string tmp = TempFile("ref");
            var r = RunReference(path, args, tmp, extra, portedOnly);
            string text = r.Exit + "\n" + ReadAndDelete(tmp);
            return text;
        });
        int nl = s.IndexOf('\n');
        return (int.Parse(s.AsSpan(0, nl)), s[(nl + 1)..]);
    }

    private static string ReadAndDelete(string file)
    {
        if (!File.Exists(file)) return "";
        string s = File.ReadAllText(file, Encoding.Latin1);
        File.Delete(file);
        return s;
    }

    // ---- checks

    private Result? Failure(string check, Output net, bool refHasOutput)
    {
        if (net.Exit < 0) return new(check, Status.Diff, FirstLine(net.Error), net.Error);
        if (net.Exit == 0) return null;
        if (!refHasOutput) return new(check, Status.Ok, "both fail");
        const string prefix = "InvalidArgument: Decoding requested, but no decoder found for: ";
        if (net.Error.StartsWith(prefix, StringComparison.Ordinal) && _missingCodecs.Contains(net.Error[prefix.Length..]))
        {
            string codec = net.Error[prefix.Length..];
            _missingUsed.AddOrUpdate(codec, 1, static (_, n) => n + 1);
            return new(check, Status.Gap, $"decoder of {codec} is not ported");
        }
        return new(check, Status.Diff, FirstLine(net.Error));
    }

    private static string FirstLine(string s) => s.IndexOf('\n') is >= 0 and var n ? s[..n] : s;

    private Result CompareText(string path, string check, string[] args, string[] extra)
    {
        var (_, r) = ReferenceText(path, args, extra);
        string tmp = TempFile("net");
        var net = RunPort(path, args, tmp);
        string n = ReadAndDelete(tmp);
        bool refOk = r.AsSpan().ContainsAny('\n', '#');
        var failure = Failure(check, net, refOk);
        if (failure is { Status: not Status.Diff }) return failure;
        if (failure is null && r == n) return new(check, Status.Ok, "");
        if (net.Exit >= 0 && MissingDecoders(path) is { Length: > 0 } missing && ReferenceText(path, args, extra, true) is var (exit, text) &&
            (net.Exit == 0 ? text == n : exit != 0)) return new(check, Status.Gap, $"as C without the decoder of {missing}");
        return failure ?? Different(check, r, n);
    }

    private static Result Different(string check, string r, string n)
    {
        string[] a = r.Split('\n'), b = n.Split('\n');
        var sb = new StringBuilder();
        int count = Math.Abs(a.Length - b.Length), shown = 0;
        for (int i = 0; i < Math.Min(a.Length, b.Length); i++)
            if (a[i] != b[i])
            {
                count++;
                if (shown++ < 4) sb.Append($"C : {a[i]}\nnet: {b[i]}\n");
            }
        return new(check, Status.Diff, a.Length != b.Length ? $"{a.Length - 1} lines in C, {b.Length - 1} here, {count} differ" : $"{count} of {a.Length - 1} lines differ", sb.ToString().TrimEnd());
    }

    private Result CompareDecoded(string path)
    {
        const string check = "decode";
        // Frames that change their size are scaled; without this flag the assembly of C rounds differently than its C code.
        string[] args = ["-sn", "-sws_flags", "bitexact", "-f", "framecrc"];
        var (refExit, r) = ReferenceText(path, args, ["-dn"]);
        string tmp = TempFile("net");
        var net = RunPort(path, args, tmp);
        string n = ReadAndDelete(tmp);
        // 69: too many frames of a stream do not decode, but the output is complete
        if (net.Exit == Transcoder.ErrorRateExceeded && refExit == net.Exit) net = net with { Exit = 0 };
        if (Failure(check, net, r.Contains('\n')) is { } f) return f;
        if (r != n && Failure(check, net, true) is null) n = RunFreshProcess(path, args, tmp) ?? n;
        if (r == n) return new(check, Status.Ok, refExit != 0 && !r.Split('\n').Any(static l => l.Length > 0 && l[0] != '#') ? "both fail" : ""); // AV1 needs hardware
        if (Regroup(r) is var (order, single) && single && order == Regroup(n).Item1) return new(check, Status.Ok, "cover art position varies between runs of C");
        // C decodes the streams in threads: when only the order of the streams differs, see whether C has more than one order
        if (Regroup(r) is var (inC, _) && inC == Regroup(n).Item1)
            for (int i = 0; i < 6; i++)
            {
                RunReference(path, args, tmp, ["-dn"], false);
                if (ReadAndDelete(tmp) is var again && (again == n || again.Length == r.Length && again != r)) return new(check, Status.Ok, "the order of the streams varies between runs of C");
            }
        // float codecs: everything but the checksums of the audio frames must match, and the samples within the tolerance
        var audio = new HashSet<string>();
        foreach (var line in r.Split('\n')) if (line.StartsWith("#media_type ", StringComparison.Ordinal) && line.EndsWith(": audio", StringComparison.Ordinal)) audio.Add(line[12..^7]);
        if (audio.Count == 0 || Mask(r) != Mask(n) && !(Regroup(Mask(r)) is var (mr, one) && one && mr == Regroup(Mask(n)).Item1)) return Different(check, r, n);
        string rf = TempFile("ref"), nf = TempFile("net");
        try
        {
            double max = 0, snr = double.PositiveInfinity;
            for (int i = 0; i < audio.Count; i++)
            {
                string[] fargs = ["-map", $"0:a:{i}", "-c:a", "pcm_f32le", "-f", "f32le"];
                RunReference(path, fargs, rf);
                net = RunPort(path, fargs, nf);
                if (Failure(check, net, true) is { } e) return e;
                var (m, q) = CompareFloat(rf, nf);
                (max, snr) = (Math.Max(max, m), Math.Min(snr, q));
            }
            string note = $"snr {snr:0} dB, max {max:0.0e+0}";
            // a stream whose integer output differs although the float output is the same is worth a look, too
            return new(check, snr >= 90 && max <= 1.0 / 16384 ? Status.Ok : Status.Diff, note);
        }
        finally
        {
            File.Delete(rf);
            File.Delete(nf);
        }

        // lines sorted by stream, and whether some stream has only one packet
        static (string, bool) Regroup(string s)
        {
            var g = s.Split('\n').Where(static l => l.Length > 0 && l[0] != '#').GroupBy(static l => l[..Math.Max(0, l.IndexOf(','))]).OrderBy(static g => g.Key, StringComparer.Ordinal).ToArray();
            return (string.Join('\n', g.SelectMany(static x => x)), g.Any(static x => x.Count() == 1));
        }

        string Mask(string s) => string.Join('\n', s.Split('\n').Select(l => l.Length > 0 && l[0] != '#' && l.IndexOf(',') is > 0 and var c && audio.Contains(l[..c]) ? l[..l.LastIndexOf(',')] : l));
    }

    private static (double Max, double Snr) CompareFloat(string rf, string nf)
    {
        byte[] r = File.ReadAllBytes(rf), n = File.ReadAllBytes(nf);
        if (r.Length != n.Length) return (double.PositiveInfinity, double.NegativeInfinity);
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

    private Result CompareFile(string path, string format)
    {
        string check = "remux." + format;
        string[] args = ["-c", "copy", "-f", format];
        string r = Reference(false);
        string file = TempFile("net");
        try
        {
            var net = RunPort(path, args, file);
            bool refOk = !r.StartsWith("failed", StringComparison.Ordinal);
            var failure = Failure(check, net, refOk);
            if (failure is { Status: not Status.Diff }) return failure;
            string n = net.Exit == 0 ? HashFile(file) : "failed";
            if (r == n) return new(check, Status.Ok, "");
            if (net.Exit >= 0 && MissingDecoders(path) is { Length: > 0 } missing && Reference(true) is var w && (n == "failed" ? w.StartsWith(n, StringComparison.Ordinal) : w == n))
                return new(check, Status.Gap, $"as C without the decoder of {missing}");
            if (failure is not null) return failure;
            if (!refOk) return new(check, Status.Diff, "only C refuses this", r);
            return new(check, Status.Diff, $"C {r.Split(' ')[0]} bytes, here {n.Split(' ')[0]}");
        }
        finally { File.Delete(file); }

        string Reference(bool portedOnly) => CachedReference(path, (portedOnly ? _portedDecoders[1] : "") + string.Join(' ', args), () =>
        {
            string tmp = TempFile("ref");
            var o = RunReference(path, args, tmp, null, portedOnly);
            string s = o.Exit != 0 ? "failed: " + o.Error : HashFile(tmp);
            File.Delete(tmp);
            return s;
        });
    }

    private static string HashFile(string file)
    {
        using var s = File.OpenRead(file);
        return $"{s.Length} {Convert.ToHexString(SHA256.HashData(s))}";
    }
}
