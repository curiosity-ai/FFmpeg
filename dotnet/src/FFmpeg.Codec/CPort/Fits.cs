// The functions of libc that the translated FITS decoder (libavcodec/fitsdec.c, LGPL-2.1-or-later) uses.
using System.Globalization;
using System.Text.RegularExpressions;

namespace FFmpeg.Codec.CPort;

public partial class Fits
{
    private static int __builtin_isfinite(double v) => double.IsFinite(v) ? 1 : 0;

    [GeneratedRegex(@"^\s*[+-]?(\d+\.?\d*|\.\d+)([eE][+-]?\d+)?")]
    private static partial Regex Number();

    private static int sscanf(PS8 s, string f, ref double v)
    {
        var m = Number().Match(Str(s));
        if (!m.Success) return 0;
        v = double.Parse(m.Value, NumberStyles.Float, CultureInfo.InvariantCulture);
        return 1;
    }
    /// <summary>"%d" behind literal text.</summary>
    private static new int sscanf(PS8 s, string f, ref long v)
    {
        string t = Str(s), literal = f[..f.IndexOf('%')];
        if (!t.StartsWith(literal, StringComparison.Ordinal)) return 0;
        int i = literal.Length;
        while (i < t.Length && char.IsWhiteSpace(t[i])) i++;
        int start = i;
        if (i < t.Length && t[i] is '+' or '-') i++;
        int digits = i;
        while (i < t.Length && char.IsAsciiDigit(t[i])) i++;
        if (i == digits) return 0;
        v = long.TryParse(t.AsSpan(start, i - start), CultureInfo.InvariantCulture, out long n) ? n : -1;
        return 1;
    }
    private static new int sscanf(PS8 s, string f, ref int v) { long n = 0; int r = sscanf(s, f, ref n); if (r > 0) v = (int)n; return r; }
    private static int sscanf(PS8 s, string f, PS32 v) { int n = 0, r = sscanf(s, f, ref n); if (r > 0) v.V = n; return r; }
    private static int sscanf(PS8 s, string f, ref sbyte v) { if (s.V == 0) return 0; v = s.V; return 1; }
    /// <summary>The frames of the port carry no metadata.</summary>
    private static new int av_dict_set(ref AVDictionary d, PS8 key, PS8 value, int flags) => 0;
}
