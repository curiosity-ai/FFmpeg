// Port of libswresample/options.c (LGPL-2.1-or-later).
using System.Globalization;
using SharpFF.Util;

namespace SharpFF.SwResample;

public enum DitherMethod
{
    None, Rectangular, Triangular, TriangularHighpass,
    NoiseShaping = 64, Lipshitz, FWeighted, ModifiedEWeighted, ImprovedEWeighted, Shibata, LowShibata, HighShibata,
}

public enum FilterType { Cubic, BlackmanNuttall, Kaiser }
public enum MatrixEncoding { None, Dolby, DolbyProLogic2, DolbyProLogic2X, DolbyProLogic2Z, DolbyEx, DolbyHeadphone }

/// <summary>SwrContext options; names in <see cref="Parse"/> and defaults are those of C.</summary>
public sealed record ResamplerOptions
{
    /// <summary>tsf / internal_sample_fmt; None = automatic.</summary>
    public SampleFormat InternalFormat { get; init; } = SampleFormat.None;
    public float CenterMixLevel { get; init; } = (float)0.70710678118654752440;
    public float SurroundMixLevel { get; init; } = (float)0.70710678118654752440;
    public float LfeMixLevel { get; init; }
    public float RematrixVolume { get; init; } = 1f;
    public float RematrixMaxValue { get; init; }
    public MatrixEncoding MatrixEncoding { get; init; }
    /// <summary>swr_set_matrix: coefficients [out * inChannels + in].</summary>
    public double[]? Matrix { get; init; }
    /// <summary>swr_set_channel_mapping: input channel of every used channel, -1 = silence.</summary>
    public int[]? ChannelMap { get; init; }
    /// <summary>uchl / used_chlayout: layout of the channels selected by <see cref="ChannelMap"/>.</summary>
    public ChannelLayout? UsedLayout { get; init; }
    /// <summary>SWR_FLAG_RESAMPLE.</summary>
    public bool ForceResample { get; init; }
    public DitherMethod Dither { get; init; }
    public float DitherScale { get; init; } = 1f;
    public int OutputSampleBits { get; init; }
    public int FilterSize { get; init; } = 32;
    public int PhaseShift { get; init; } = 10;
    public bool LinearInterpolation { get; init; } = true;
    public bool ExactRational { get; init; } = true;
    public double Cutoff { get; init; }
    public FilterType FilterType { get; init; } = FilterType.Kaiser;
    public double KaiserBeta { get; init; } = 9;
    public float MinCompensation { get; init; } = float.MaxValue;
    public float MinHardCompensation { get; init; } = 0.1f;
    public float SoftCompensationDuration { get; init; } = 1f;
    public float MaxSoftCompensation { get; init; }
    public float Async { get; init; }
    public long FirstPts { get; init; } = FFConst.NoPts;

    /// <summary>resampler; only the one of this library is there, as in a C build without libsoxr.</summary>
    public int ResamplerEngine { get; init; }

    private static readonly (string, double)[] s_flags = [("res", 1)], s_engines = [("swr", 0), ("soxr", 1)], s_filters = [("cubic", 0), ("blackman_nuttall", 1), ("kaiser", 2)],
        s_encodings = [("none", 0), ("dolby", 1), ("dplii", 2)],
        s_dithers = [("rectangular", 1), ("triangular", 2), ("triangular_hp", 3), ("lipshitz", 65), ("shibata", 69), ("low_shibata", 70), ("high_shibata", 71), ("f_weighted", 66),
            ("modified_e_weighted", 67), ("improved_e_weighted", 68)];

    /// <summary>set_string_number of libavutil/opt.c: one of the constants or an expression, checked against the range of the option.</summary>
    private static double Number(string name, string value, double min, double max, double def, (string Name, double Value)[] consts)
    {
        foreach (var (n, v) in consts) if (n == value) return v;
        double d = Expr.Parse(value, [.. consts.Select(static c => c.Name), "default", "max", "min", "none", "all"]).Eval([.. consts.Select(static c => c.Value), def, max, min, 0, -1]);
        return d < min || d > max ? throw SharpFFException.OutOfRange($"Value {value} for parameter '{name}' out of range [{min} - {max}]") : d;
    }

    private static bool Boolean(string name, string value) => value.ToLowerInvariant() switch
    {
        "true" or "y" or "yes" or "enable" or "enabled" or "on" or "1" => true,
        "false" or "n" or "no" or "disable" or "disabled" or "off" or "0" => false,
        _ => throw SharpFFException.InvalidArgument($"Unable to parse \"{name}\" option value \"{value}\" as boolean"),
    };

    /// <summary>The flags after "a", "+a-b" and the like.</summary>
    private static uint Flags(string name, string value, uint flags)
    {
        int p = 0;
        do
        {
            char sign = p < value.Length && value[p] is '+' or '-' ? value[p++] : '\0';
            int e = p;
            while (e < value.Length && value[e] is not ('+' or '-')) e++;
            double d = Number(name, value[p..e], -1, uint.MaxValue, 0, s_flags);
            if (d % 1 != 0) throw SharpFFException.OutOfRange($"Value {value} for parameter '{name}' is not a valid set of 32bit integer flags");
            uint x = (uint)(long)d;
            flags = sign == '+' ? flags | x : sign == '-' ? flags & ~x : x;
            p = e;
        } while (p < value.Length);
        return flags;
    }

    /// <summary>A sample rate option.</summary>
    public static int Rate(string name, string value, int min = 0) => (int)Math.Round(Number(name, value, min, int.MaxValue, 0, []), MidpointRounding.ToEven);

    /// <summary>A sample format option: a name or a number.</summary>
    public static SampleFormat Format(string name, string value)
    {
        if (value == "none") return SampleFormat.None;
        if (SampleFormats.FromName(value) is not SampleFormat.None and var f) return f;
        return int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int n) && n >= 0 && ((SampleFormat)n).Name is { } s && SampleFormats.FromName(s) == (SampleFormat)n
            ? (SampleFormat)n : throw SharpFFException.InvalidArgument($"Unable to parse \"{name}\" option value \"{value}\" as sample format");
    }

    /// <summary>Returns a copy with one "name=value" option applied; null when the name is unknown. The options that describe the input are checked, but
    /// have no effect: as in C the real input replaces them.</summary>
    public ResamplerOptions? With(string name, string value)
    {
        const double c30 = 0.70710678118654752440;
        double D(double min, double max, double def, (string, double)[]? consts = null) => Number(name, value, min, max, def, consts ?? []);
        float F(double min, double max, double def) => (float)D(min, max, def);
        int I(double min, double max, double def, (string, double)[]? consts = null) => (int)Math.Round(D(min, max, def, consts), MidpointRounding.ToEven);
        bool B() => Boolean(name, value);
        ResamplerOptions Checked(double _) => this;
        ChannelLayout Layout() => ChannelLayout.TryParse(value, out var l) ? l : throw SharpFFException.InvalidArgument($"Unable to parse \"{name}\" option value \"{value}\" as channel layout");
        return name switch
        {
            "isr" or "in_sample_rate" => Checked(Rate(name, value)),
            "isf" or "in_sample_fmt" => Checked((int)Format(name, value)),
            "ichl" or "in_chlayout" => Checked(Layout().Channels),
            "uchl" or "used_chlayout" => this with { UsedLayout = Layout() },
            "tsf" or "internal_sample_fmt" => this with { InternalFormat = Format(name, value) },
            "clev" or "center_mix_level" => this with { CenterMixLevel = F(-32, 32, c30) },
            "slev" or "surround_mix_level" => this with { SurroundMixLevel = F(-32, 32, c30) },
            "lfe_mix_level" => this with { LfeMixLevel = F(-32, 32, 0) },
            "rmvol" or "rematrix_volume" => this with { RematrixVolume = F(-1000, 1000, 1) },
            "rematrix_maxval" => this with { RematrixMaxValue = F(0, 1000, 0) },
            "flags" or "swr_flags" => this with { ForceResample = (Flags(name, value, ForceResample ? 1u : 0) & 1) != 0 },
            "dither_scale" => this with { DitherScale = F(0, int.MaxValue, 1) },
            "dither_method" => this with { Dither = (DitherMethod)I(0, (int)DitherMethod.HighShibata, 0, s_dithers) },
            "filter_size" => this with { FilterSize = I(0, int.MaxValue, 32) },
            "phase_shift" => this with { PhaseShift = I(0, 24, 10) },
            "linear_interp" => this with { LinearInterpolation = B() },
            "exact_rational" => this with { ExactRational = B() },
            "cutoff" or "resample_cutoff" => this with { Cutoff = D(0, 1, 0) },
            "resampler" => this with { ResamplerEngine = I(0, 1, 0, s_engines) },
            "precision" => Checked(D(15, 33, 20)),
            "cheby" => Checked(B() ? 1 : 0),
            "min_comp" => this with { MinCompensation = F(0, float.MaxValue, float.MaxValue) },
            "min_hard_comp" => this with { MinHardCompensation = F(0, int.MaxValue, 0.1) },
            "comp_duration" => this with { SoftCompensationDuration = F(0, int.MaxValue, 1) },
            "max_soft_comp" => this with { MaxSoftCompensation = F(int.MinValue, int.MaxValue, 0) },
            "async" => this with { Async = F(int.MinValue, int.MaxValue, 0) },
            "first_pts" => this with { FirstPts = long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long l) ? l
                : D(long.MinValue, long.MaxValue, long.MinValue) is var d && d >= long.MaxValue ? long.MaxValue : (long)Math.Round(d, MidpointRounding.ToEven) },
            "matrix_encoding" => this with { MatrixEncoding = (MatrixEncoding)I(0, (int)MatrixEncoding.DolbyHeadphone, 0, s_encodings) },
            "filter_type" => this with { FilterType = (FilterType)I(0, 2, 2, s_filters) },
            "kaiser_beta" => this with { KaiserBeta = D(2, 16, 9) },
            "output_sample_bits" => this with { OutputSampleBits = I(0, 64, 0) },
            _ => null,
        };
    }
}
