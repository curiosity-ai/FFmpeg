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

    /// <summary>Returns a copy with one "name=value" option applied; null when the name is unknown.</summary>
    public ResamplerOptions? With(string name, string value)
    {
        float F() => (float)D();
        double D() => double.TryParse(value, CultureInfo.InvariantCulture, out double d) ? d : throw SharpFFException.InvalidArgument($"invalid value '{value}' for {name}");
        int I() => (int)D();
        bool B() => value switch { "true" or "yes" or "on" or "y" or "enable" => true, "false" or "no" or "off" or "n" or "disable" => false, _ => D() != 0 };
        return name switch
        {
            "tsf" or "internal_sample_fmt" => this with { InternalFormat = SampleFormats.FromName(value) },
            "clev" or "center_mix_level" => this with { CenterMixLevel = F() },
            "slev" or "surround_mix_level" => this with { SurroundMixLevel = F() },
            "lfe_mix_level" => this with { LfeMixLevel = F() },
            "rmvol" or "rematrix_volume" => this with { RematrixVolume = F() },
            "rematrix_maxval" => this with { RematrixMaxValue = F() },
            "flags" or "swr_flags" => this with { ForceResample = value.Contains("res") || value == "1" },
            "dither_scale" => this with { DitherScale = F() },
            "dither_method" => this with { Dither = value switch
            {
                "0" or "none" => DitherMethod.None, "rectangular" => DitherMethod.Rectangular, "triangular" => DitherMethod.Triangular, "triangular_hp" => DitherMethod.TriangularHighpass,
                "lipshitz" => DitherMethod.Lipshitz, "shibata" => DitherMethod.Shibata, "low_shibata" => DitherMethod.LowShibata, "high_shibata" => DitherMethod.HighShibata,
                "f_weighted" => DitherMethod.FWeighted, "modified_e_weighted" => DitherMethod.ModifiedEWeighted, "improved_e_weighted" => DitherMethod.ImprovedEWeighted, _ => (DitherMethod)I(),
            } },
            "filter_size" => this with { FilterSize = I() },
            "phase_shift" => this with { PhaseShift = I() },
            "linear_interp" => this with { LinearInterpolation = B() },
            "exact_rational" => this with { ExactRational = B() },
            "cutoff" or "resample_cutoff" => this with { Cutoff = D() },
            "min_comp" => this with { MinCompensation = F() },
            "min_hard_comp" => this with { MinHardCompensation = F() },
            "comp_duration" => this with { SoftCompensationDuration = F() },
            "max_soft_comp" => this with { MaxSoftCompensation = F() },
            "async" => this with { Async = F() },
            "first_pts" => this with { FirstPts = (long)D() },
            "matrix_encoding" => this with { MatrixEncoding = value switch { "none" => MatrixEncoding.None, "dolby" => MatrixEncoding.Dolby, "dplii" => MatrixEncoding.DolbyProLogic2, _ => (MatrixEncoding)I() } },
            "filter_type" => this with { FilterType = value switch { "cubic" => FilterType.Cubic, "blackman_nuttall" => FilterType.BlackmanNuttall, "kaiser" => FilterType.Kaiser, _ => (FilterType)I() } },
            "kaiser_beta" => this with { KaiserBeta = D() },
            "output_sample_bits" => this with { OutputSampleBits = I() },
            _ => null,
        };
    }
}
