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

/// <summary>SwsAlphaBlend: what happens to transparent pixels when the output has no alpha.</summary>
public enum SwsAlphaBlend { None, Uniform, Checkerboard }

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
    /// <summary>Chroma positions in 1/256 luma samples that replace those of the chroma locations; -513: not set.</summary>
    public int SrcHChromaPos { get; init; } = -513;
    public int SrcVChromaPos { get; init; } = -513;
    public int DstHChromaPos { get; init; } = -513;
    public int DstVChromaPos { get; init; } = -513;
    /// <summary>One scaler flag that replaces the one in <see cref="Flags"/> for luma, and the one for chroma (default: the same as luma).</summary>
    public SwsFlags Scaler { get; init; }
    public SwsFlags ScalerSub { get; init; }
    public SwsAlphaBlend AlphaBlend { get; init; }
    /// <summary>Scale in linear light.</summary>
    public bool Gamma { get; init; }
    /// <summary>The colours of both sides; if they differ, a 3D table converts them.</summary>
    public ScalerColor SrcColor { get; init; } = ScalerColor.Unspecified;
    public ScalerColor DstColor { get; init; } = ScalerColor.Unspecified;
    public SwsIntent Intent { get; init; } = SwsIntent.RelativeColorimetric;
    /// <summary>Scale the two fields on their own.</summary>
    public bool Interlaced { get; init; }

    private static readonly string[] s_flagNames = ["fast_bilinear", "bilinear", "bicubic", "experimental", "neighbor", "area", "bicublin", "gauss", "sinc", "lanczos", "spline",
        "print_info", "accurate_rnd", "full_chroma_int", "full_chroma_inp", "bitexact", "error_diffusion", "unstable", "strict", "default", "max", "min", "none", "all"];
    private static readonly double[] s_flagValues = [1, 2, 4, 8, 16, 32, 64, 128, 256, 512, 1024, 1 << 12, 1 << 18, 1 << 13, 1 << 14, 1 << 19, 1 << 23, 1 << 20, 1 << 11, 4, uint.MaxValue, 0, 0, -1];

    /// <summary>Parses "bicubic+accurate_rnd", "0x4" and similar as the sws_flags AVOption does (set_string_number in opt.c).</summary>
    public static SwsFlags ParseFlags(string s, SwsFlags initial = SwsFlags.None)
    {
        long flags = (uint)initial;
        int i = 0;
        do
        {
            char op = i < s.Length && s[i] is '+' or '-' ? s[i++] : '\0';
            int e = i;
            while (e < s.Length && s[e] is not ('+' or '-')) e++;
            double d = Expr.Parse(s[i..e], s_flagNames).Eval(s_flagValues);
            long v = d is > long.MinValue and < long.MaxValue ? (long)d : long.MinValue;
            if (op == '+') d = flags | v;
            else if (op == '-') d = flags & ~v;
            if (!(d is >= 0 and <= uint.MaxValue) && d != -1) throw SharpFFException.OutOfRange($"Value {s} for parameter 'sws_flags' out of range [0 - {uint.MaxValue}]");
            flags = (uint)(long)d;
            i = e;
        } while (i < s.Length);
        if ((flags & 0x30000) != 0 && flags != uint.MaxValue) throw SharpFFException.NotSupported("sws_flags: leaving out lines of chroma (SWS_SRC_V_CHR_DROP)");
        return (SwsFlags)(int)(uint)flags;
    }

    /// <summary>The flag of a value of the "scaler" option (SwsScaler), 0 for automatic.</summary>
    public static SwsFlags ScalerFlag(int scaler) => scaler switch
    {
        1 => SwsFlags.Bilinear, 2 => SwsFlags.Bicubic, 3 => SwsFlags.Point, 4 => SwsFlags.Area, 5 => SwsFlags.Gauss, 6 => SwsFlags.Sinc, 7 => SwsFlags.Lanczos, 8 => SwsFlags.Spline, _ => 0,
    };

    public static SwsDither ParseDither(string s) => s switch
    {
        "none" or "0" => SwsDither.None, "auto" or "1" => SwsDither.Auto, "bayer" or "2" => SwsDither.Bayer, "ed" or "3" => SwsDither.ErrorDiffusion,
        "a_dither" or "4" => SwsDither.ADither, "x_dither" or "5" => SwsDither.XDither,
        _ => throw SharpFFException.InvalidArgument($"unknown dither '{s}'"),
    };
}
