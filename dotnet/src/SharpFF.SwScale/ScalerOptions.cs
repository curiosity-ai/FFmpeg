using SharpFF.Util;

namespace SharpFF.SwScale;

/// <summary>SwsFlags (swscale.h).</summary>
[Flags]
public enum SwsFlags
{
    None = 0,
    FastBilinear = 1 << 0, Bilinear = 1 << 1, Bicubic = 1 << 2, Experimental = 1 << 3, Point = 1 << 4, Area = 1 << 5,
    Bicublin = 1 << 6, Gauss = 1 << 7, Sinc = 1 << 8, Lanczos = 1 << 9, Spline = 1 << 10,
    Strict = 1 << 11, PrintInfo = 1 << 12, FullChromaInt = 1 << 13, FullChromaInp = 1 << 14, DirectBgr = 1 << 15,
    AccurateRnd = 1 << 18, BitExact = 1 << 19, Unstable = 1 << 20, ErrorDiffusion = 1 << 23,
    ScalerMask = (1 << 11) - 1,
}

public enum SwsDither { None, Auto, Bayer, ErrorDiffusion, ADither, XDither }

/// <summary>Options of a <see cref="Scaler"/>; the defaults are those of libswscale.</summary>
public sealed record ScalerOptions
{
    public const double DefaultParam = 123456;

    public SwsFlags Flags { get; init; } = SwsFlags.Bicubic;
    public SwsDither Dither { get; init; } = SwsDither.Auto;
    public double Param0 { get; init; } = DefaultParam;
    public double Param1 { get; init; } = DefaultParam;
    /// <summary>AVColorSpace values (2 = unspecified).</summary>
    public int SrcColorSpace { get; init; } = 2;
    public int DstColorSpace { get; init; } = 2;
    public ColorRange SrcRange { get; init; } = ColorRange.Unspecified;
    public ColorRange DstRange { get; init; } = ColorRange.Unspecified;
    /// <summary>AVChromaLocation values (0 = unspecified).</summary>
    public int SrcChromaLocation { get; init; }
    public int DstChromaLocation { get; init; }

    /// <summary>Parses "bicubic+accurate_rnd", "0x4" and similar as the sws_flags AVOption does.</summary>
    public static SwsFlags ParseFlags(string s, SwsFlags initial = SwsFlags.None)
    {
        var flags = initial;
        int i = 0;
        bool first = true;
        while (i < s.Length)
        {
            char op = '\0';
            if (s[i] is '+' or '-') op = s[i++];
            int e = i;
            while (e < s.Length && s[e] is not ('+' or '-')) e++;
            var tok = s.AsSpan(i, e - i);
            i = e;
            if (tok.IsEmpty) continue;
            int v = ParseFlag(tok);
            if (op == '+') flags |= (SwsFlags)v;
            else if (op == '-') flags &= ~(SwsFlags)v;
            else if (first) flags = (SwsFlags)v;
            first = false;
        }
        return flags;
    }

    private static int ParseFlag(ReadOnlySpan<char> t)
    {
        if (t.StartsWith("0x") && int.TryParse(t[2..], System.Globalization.NumberStyles.HexNumber, null, out int h)) return h;
        if (int.TryParse(t, out int n)) return n;
        return (int)(t switch
        {
            "fast_bilinear" => SwsFlags.FastBilinear, "bilinear" => SwsFlags.Bilinear, "bicubic" => SwsFlags.Bicubic,
            "experimental" => SwsFlags.Experimental, "neighbor" => SwsFlags.Point, "area" => SwsFlags.Area,
            "bicublin" => SwsFlags.Bicublin, "gauss" => SwsFlags.Gauss, "sinc" => SwsFlags.Sinc, "lanczos" => SwsFlags.Lanczos,
            "spline" => SwsFlags.Spline, "print_info" => SwsFlags.PrintInfo, "accurate_rnd" => SwsFlags.AccurateRnd,
            "full_chroma_int" => SwsFlags.FullChromaInt, "full_chroma_inp" => SwsFlags.FullChromaInp, "bitexact" => SwsFlags.BitExact,
            "error_diffusion" => SwsFlags.ErrorDiffusion, "unstable" => SwsFlags.Unstable, "strict" => SwsFlags.Strict,
            "direct_bgr" => SwsFlags.DirectBgr,
            _ => throw SharpFFException.InvalidArgument($"unknown sws flag '{t}'"),
        });
    }

    public static SwsDither ParseDither(string s) => s switch
    {
        "none" or "0" => SwsDither.None, "auto" or "1" => SwsDither.Auto, "bayer" or "2" => SwsDither.Bayer, "ed" or "3" => SwsDither.ErrorDiffusion,
        "a_dither" or "4" => SwsDither.ADither, "x_dither" or "5" => SwsDither.XDither,
        _ => throw SharpFFException.InvalidArgument($"unknown dither '{s}'"),
    };
}
