using System.Text.RegularExpressions;

namespace SharpFF.Tests;

/// <summary>Code from GPL files belongs into SharpFF.Filter.Gpl and nowhere else: the other packages are under the LGPL.</summary>
public partial class LicenceTests
{
    [GeneratedRegex(@"\b[A-Za-z0-9_]+\.(?:c|h|asm|cpp)\b")] private static partial Regex FileNames();
    [GeneratedRegex(@"[\s*;/#%]+")] private static partial Regex Decoration();

    private static readonly string s_root = Path.GetFullPath(Path.Combine(Reference.DotnetDir, ".."));

    /// <summary>The C files under the GPL alone, by name.</summary>
    private static HashSet<string> GplSources() =>
        [.. from lib in (string[])["libavutil", "libavcodec", "libavformat", "libavfilter", "libswscale", "libswresample"]
            from f in Directory.EnumerateFiles(Path.Combine(s_root, lib), "*", SearchOption.AllDirectories)
            where Path.GetExtension(f) is ".c" or ".h" or ".asm" && !Path.GetRelativePath(s_root, f).Contains("tests")
            let text = Decoration().Replace(Head(f), " ")
            where text.Contains("GNU General Public License") && !text.Contains("Lesser General Public")
            select Path.GetFileName(f)];

    private static string Head(string file)
    {
        using var r = new StreamReader(file);
        var b = new char[4000];
        return new string(b, 0, r.ReadBlock(b));
    }

    [Fact]
    public void GplCodeIsInItsOwnPackage()
    {
        var gpl = GplSources();
        Assert.Contains("vf_eq.c", gpl);
        Assert.True(gpl.Count > 50);
        string src = Path.Combine(Reference.DotnetDir, "src"), own = Path.Combine(src, "SharpFF.Filter.Gpl") + Path.DirectorySeparatorChar;
        int found = 0;
        foreach (var f in Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories).Where(static f => !f.Contains("/obj/")))
        {
            string header = string.Concat(File.ReadLines(f).TakeWhile(static l => l.StartsWith("//")));
            if (f.StartsWith(own)) { found++; Assert.Contains(f.EndsWith("CodecView.cs") || f.EndsWith(".g.cs") ? "" : "GPL-2.0-or-later", header); continue; }
            Assert.DoesNotMatch("(?<!L)GPL-[23]", header);
            // these two are only named as the users of the code that the file ports
            if (f.EndsWith("GrayBlur.cs")) continue;
            // and these two say which part of an LGPL file is not a port
            if (Path.GetFileName(f) is "CodecView.cs" or "PerlinSource.cs") header = Regex.Replace(header, @"\w+\.c of FFmpeg \(GPL\), is written anew", "");
            Assert.Empty(FileNames().Matches(header).Select(static m => m.Value).Where(gpl.Contains).Select(n => $"{f}: {n}"));
        }
        Assert.True(found > 15);
    }

    /// <summary>Exactly the filters that configure builds only with --enable-gpl, and the two that use GPL files without saying so.</summary>
    [Fact]
    public void GplFiltersAreThoseOfConfigure()
    {
        var c = Regex.Matches(File.ReadAllText(Path.Combine(s_root, "configure")), @"^(\w+)_filter_deps=""[^""\n]*\bgpl\b", RegexOptions.Multiline).Select(static m => m.Groups[1].Value)
            .Where(static n => !n.EndsWith("_opencl") && Filter.FilterRegistry.Names.Contains(n)).Concat(["perlin", "codecview"]).Order();
        string text = File.ReadAllText(Path.Combine(Reference.DotnetDir, "src/SharpFF.Filter.Gpl/GplFilters.cs"));
        Assert.Equal(c, Regex.Matches(text, @"^\s+Add\(""(\w+)""", RegexOptions.Multiline).Select(static m => m.Groups[1].Value).Order());
    }

    /// <summary>The fluent package must not bring the GPL package or HEVC with it.</summary>
    [Fact]
    public void FluentApiDoesNotNeedGpl()
    {
        var seen = new HashSet<string>();
        void Walk(System.Reflection.Assembly a)
        {
            foreach (var r in a.GetReferencedAssemblies()) if (r.Name!.StartsWith("SharpFF.") && seen.Add(r.Name)) Walk(System.Reflection.Assembly.Load(r));
        }
        Walk(typeof(SharpFF.Media).Assembly);
        Assert.Contains("SharpFF.Filter", seen);
        Assert.DoesNotContain("SharpFF.Filter.Gpl", seen);
        Assert.DoesNotContain("SharpFF.Codec.Hevc", seen);
    }
}
