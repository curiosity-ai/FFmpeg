using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace SharpFF.Tests;

/// <summary>
/// Results of runs of the reference tools, in artifacts/test-cache. The key has the arguments, size and time stamp of the binary and of
/// the input files, and the contents of temporary input files. Commands with side effects or inputs that the key cannot describe are
/// never cached. FFREF_CACHE=0 switches the cache off; the directory can be deleted at any time.
/// When C varies between its own runs, a rare result may be cached and fail a test again and again: repeat failures with FFREF_CACHE=0.
/// </summary>
internal static partial class ReferenceCache
{
    private const int MaxSize = 4 << 20;
    private static readonly bool s_enabled = Environment.GetEnvironmentVariable("FFREF_CACHE") != "0";
    private static readonly string s_dir = Directory.CreateDirectory(Path.Combine(Reference.DotnetDir, "artifacts/test-cache")).FullName;
    private static readonly string s_temp = Path.GetTempPath();

    /// <summary>Everything in an argument that could be a path.</summary>
    [GeneratedRegex(@"/[^\s:;,='""|\[\]\\]*")]
    private static partial Regex Paths();

    /// <summary>Files that name other files, devices, protocols, and image sequences.</summary>
    [GeneratedRegex(@"\.(m3u8?|mpd|ffconcat|concat|list|sdp|ism|idx|ifo|vob|txt)\b|://|\b(tcp|udp|rtp|unix|pipe|fd|crypto|subfile|localtime|time)\b|%\d*d|\*|/dev/|/proc/", RegexOptions.IgnoreCase)]
    private static partial Regex Unsafe();

    /// <summary>The name of the cache file, or null when the command must run.</summary>
    /// <param name="output">The file among the arguments that the command writes.</param>
    public static string? Key(string exe, string[] args, string? output)
    {
        if (!s_enabled || !exe.StartsWith(Reference.RefDir, StringComparison.Ordinal)) return null;
        var key = new StringBuilder();
        void Stamp(string f)
        {
            var i = new FileInfo(f);
            key.Append(i.Length).Append('@').Append(i.LastWriteTimeUtc.Ticks).Append('\n');
        }
        Stamp(exe);
        key.Append(exe).Append('\n');
        foreach (string a in args)
        {
            if (a == output)
            {
                key.Append("<output").Append(Path.GetExtension(a) is ".tmp" ? "" : Path.GetExtension(a)).Append(">\n");
                continue;
            }
            // a relative path would depend on the current directory
            if (a.Length is > 0 and < 200 && a[0] != '/' && File.Exists(a)) return null;
            string text = a;
            var files = File.Exists(a) ? [a] : Paths().Matches(a).Select(static m => m.Value).Where(static p => p.Length > 1).Distinct();
            foreach (string p in files)
            {
                bool temporary = p.StartsWith(s_temp, StringComparison.Ordinal) && !p.StartsWith(Reference.DotnetDir, StringComparison.Ordinal);
                if (!File.Exists(p))
                {
                    // a file to be written, a directory or a file name with special characters; or no path at all
                    if (temporary || p.StartsWith(Reference.DotnetDir, StringComparison.Ordinal) || Directory.Exists(p) || p.LastIndexOf('/') is > 0 and var i && Directory.Exists(p[..i])) return null;
                    continue;
                }
                if (!temporary)
                {
                    Stamp(p);
                    continue;
                }
                var info = new FileInfo(p);
                if (info.Length is 0 or > 64 << 20) return null; // empty: probably an output
                key.Append(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(p)))).Append('\n');
                if (Unsafe().IsMatch(Path.GetFileName(p))) return null;
                text = text.Replace(p, "<input" + Path.GetExtension(p) + ">", StringComparison.Ordinal);
            }
            if (Unsafe().IsMatch(text.Replace(Reference.DotnetDir, "", StringComparison.Ordinal))) return null;
            key.Append(text).Append('\n');
        }
        return Path.Combine(s_dir, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key.ToString())))[..40]);
    }

    /// <summary>Exit code, standard output, standard error and the contents of the output file.</summary>
    public static bool TryLoad(string key, out (int Code, byte[] Output, string Error) result, out byte[] file)
    {
        (result, file) = (default, []);
        byte[] b;
        try { b = File.ReadAllBytes(key); }
        catch (IOException) { return false; }
        using var r = new BinaryReader(new MemoryStream(b));
        result = (r.ReadInt32(), r.ReadBytes(r.ReadInt32()), r.ReadString());
        file = r.ReadBytes(r.ReadInt32());
        return true;
    }

    public static void Store(string key, string[] args, string? output, (int Code, byte[] Output, string Error) result, byte[] file)
    {
        // killed or crashed: may have been out of memory or time
        if (result.Code > 128 && result.Code != 183 && result.Code != 187 && result.Code < 200 || result.Output.Length + file.Length + result.Error.Length > MaxSize) return;
        if (result.Error.Contains(s_temp, StringComparison.Ordinal)) return;
        // a tool that prints the name of a temporary input
        foreach (string a in args)
            if (a != output && a.StartsWith(s_temp, StringComparison.Ordinal) && !a.StartsWith(Reference.DotnetDir, StringComparison.Ordinal) && result.Output.AsSpan().IndexOf(Encoding.UTF8.GetBytes(a)) >= 0) return;
        string tmp = $"{key}.{Environment.ProcessId}.{Environment.CurrentManagedThreadId}";
        using (var w = new BinaryWriter(File.Create(tmp)))
        {
            w.Write(result.Code);
            w.Write(result.Output.Length);
            w.Write(result.Output);
            w.Write(result.Error);
            w.Write(file.Length);
            w.Write(file);
        }
        File.Move(tmp, key, true);
    }
}
