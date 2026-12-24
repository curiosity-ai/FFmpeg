using System.Globalization;

namespace FFmpeg.Fluent;

/// <summary>Values as FFmpeg writes them, whatever the culture of the program is.</summary>
internal static class Text
{
    public static string Of(double v) => v.ToString("0.############", CultureInfo.InvariantCulture);
    public static string Of(long v) => v.ToString(CultureInfo.InvariantCulture);
    /// <summary>Seconds.</summary>
    public static string Of(TimeSpan t) => ((decimal)t.Ticks / TimeSpan.TicksPerSecond).ToString("0.#######", CultureInfo.InvariantCulture);

    public static string Of(object v) => v switch
    {
        string s => s,
        bool b => b ? "1" : "0",
        TimeSpan t => Of(t),
        double d => Of(d),
        float f => Of((double)f),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => v.ToString() ?? "",
    };

    /// <summary>A file name that cannot be taken for an option.</summary>
    public static string File(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        return path[0] == '-' ? "./" + path : path;
    }

    /// <summary>Protects a value of a filter option: first from the option parser, then from the graph parser.</summary>
    public static string FilterValue(string v) => Escape(Escape(v, "\\':"), "\\'[],;");

    private static string Escape(string v, string special)
    {
        // Blanks at both ends would be trimmed.
        if (v.AsSpan().IndexOfAny(special) < 0 && (v.Length == 0 || !char.IsWhiteSpace(v[0]) && !char.IsWhiteSpace(v[^1]))) return v;
        var r = new System.Text.StringBuilder(v.Length + 8);
        int end = v.AsSpan().TrimEnd().Length, start = v.Length - v.AsSpan().TrimStart().Length;
        for (int i = 0; i < v.Length; i++)
        {
            if (special.Contains(v[i]) || i < start || i >= end) r.Append('\\');
            r.Append(v[i]);
        }
        return r.ToString();
    }
}
