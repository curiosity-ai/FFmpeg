// Port of the options of libavcodec/options_table.h and libavcodec/mpegvideoenc.h that the mpegvideo encoders use (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Codec.MpegEncode;

/// <summary>Typed access to string options with the syntax of AVOptions: expressions, named constants, flag lists.</summary>
internal sealed class OptionReader(CodecOptions options)
{
    public static readonly (string, int)[] CmpNames = [
        ("sad", 0), ("sse", 1), ("satd", 2), ("dct", 3), ("psnr", 4), ("bit", 5), ("rd", 6), ("zero", 7), ("vsad", 8), ("vsse", 9), ("nsse", 10),
        ("w53", 11), ("w97", 12), ("dctmax", 13), ("dct264", 14), ("msad", 15), ("chroma", 256)];

    /// <summary>"name:v" wins over "name", which may come from "name:a".</summary>
    public string? Str(string name) => options.GetValueOrDefault(name + ":v") ?? (options.ContainsKey(name + ":a") ? null : options.GetValueOrDefault(name));

    public bool Has(string name) => Str(name) != null;

    private static double Eval(string name, string s, ReadOnlySpan<(string Name, int Value)> consts, double def, double min, double max)
    {
        foreach (var (n, v) in consts)
            if (n == s) return v;
        // the constants of set_string_number; max and min hide the functions
        string[] names = [.. new string[consts.Length], "default", "max", "min", "none", "all"];
        double[] values = [.. new double[consts.Length], def, max, min, 0, -1];
        for (int i = 0; i < consts.Length; i++) (names[i], values[i]) = consts[i];
        try { return Expr.Evaluate(s, names, values); }
        catch (Exception e) when (e is FormatException or SharpFFException) { throw SharpFFException.InvalidArgument($"Unable to parse option value \"{s}\" of {name}"); }
    }

    public double Dbl(string name, double def, double min = double.MinValue, double max = double.MaxValue, (string, int)[]? consts = null)
    {
        if (Str(name) is not { } s) return def;
        double v = Eval(name, s, consts, def, min, max);
        if (double.IsNaN(v) || v < min || v > max) throw SharpFFException.OutOfRange($"Value {s} for parameter '{name}' out of range [{min} - {max}]");
        return v;
    }

    public float Flt(string name, double def, double min = float.MinValue, double max = float.MaxValue) => (float)Dbl(name, def, min, max);

    public int Int(string name, int def, int min = int.MinValue, int max = int.MaxValue, params (string, int)[] consts) =>
        (int)Math.Round(Dbl(name, def, min, max, consts), MidpointRounding.ToEven);

    public long Long(string name, long def, long min = long.MinValue, long max = long.MaxValue) =>
        Str(name) is null ? def : (long)Math.Round(Dbl(name, def, min, max), MidpointRounding.ToEven);

    public bool Bool(string name, bool def = false) => Str(name) switch
    {
        null => def,
        "true" or "y" or "yes" or "enable" or "enabled" or "on" => true,
        "false" or "n" or "no" or "disable" or "disabled" or "off" => false,
        "auto" => def,
        _ => Int(name, 0, 0, 1) != 0,
    };

    /// <summary>AV_OPT_TYPE_FLAGS: "+a-b" changes the default, "a+b" replaces it.</summary>
    public int Flags(string name, int def, params (string Name, int Value)[] consts)
    {
        if (Str(name) is not { } s) return def;
        int v = def, i = 0;
        while (i < s.Length)
        {
            char op = s[i] is '+' or '-' ? s[i++] : '\0';
            int start = i;
            while (i < s.Length && s[i] is not ('+' or '-')) i++;
            string t = s[start..i];
            if (t.Length == 0) throw SharpFFException.InvalidArgument($"Unable to parse option value \"{s}\"");
            // a constant of the option goes before the general words, as in av_opt_set: "-error-resilient default" is a flag
            int d = Array.FindIndex(consts, c => c.Name == t) is >= 0 and int k ? consts[k].Value : t switch { "default" => def, "all" => ~0, "none" => 0, _ => (int)(long)Eval(name, t, consts, def, int.MinValue, uint.MaxValue) };
            v = op switch { '+' => v | d, '-' => v & ~d, _ => d };
        }
        return v;
    }

    public ushort[]? Matrix(string name)
    {
        if (Str(name) is not { } s) return null;
        var parts = s.Split(',');
        if (parts.Length != 64) throw SharpFFException.InvalidArgument($"Syntax error in matrix \"{s}\" at coeff {parts.Length}");
        var m = new ushort[64];
        for (int i = 0; i < 64; i++) m[i] = int.TryParse(parts[i], out int v) ? (ushort)v : throw SharpFFException.InvalidArgument($"Syntax error in matrix \"{s}\"");
        return m;
    }

    private static readonly (string, int)[] s_flags = [
        ("unaligned", 1), ("mv4", 4), ("qpel", 16), ("loop", 2048), ("gray", 8192), ("psnr", 32768), ("ildct", 1 << 18), ("low_delay", 1 << 19),
        ("global_header", 1 << 22), ("bitexact", 1 << 23), ("aic", 1 << 24), ("ilme", 1 << 29), ("cgop", 1 << 31), ("output_corrupt", 8), ("drop_changed", 32),
        ("pass1", 512), ("pass2", 1024), ("recon_frame", 64), ("copy_opaque", 128), ("frame_duration", 256)];

    public Flag CodecFlags()
    {
        int f = Flags("flags", 0, s_flags);
        if (options.BitExact) f |= (int)Flag.BitExact;
        switch (Int("pass", 0, 0, 3))
        {
            case 1: f |= (int)Flag.Pass1; break;
            case 2: f |= (int)Flag.Pass2; break;
            case 3: f |= (int)(Flag.Pass1 | Flag.Pass2); break;
        }
        return (Flag)f;
    }
}

/// <summary>Values of AVCodecContext, MPVEncContext and MPVMainEncContext that come from options.</summary>
internal sealed class MpvOptions
{
    public Flag Flags;
    public int Flags2, GlobalQuality, MpvFlags;
    public long BitRate, MaxRate, MinRate;
    public int BitRateTolerance, BufferSize, GopSize, MaxBFrames, QMin, QMax, QDiff, Strict;
    public float QBlur, QComp, BQFactor, BQOffset, IQFactor, IQOffset, LumiMask, TcplxMask, ScplxMask, PMask, DarkMask, MaxVbvUse, MinVbvUse;
    public int DctAlgo, IdctAlgo, MeCmp, SubCmp, MbCmp, PreCmp, IldctCmp, DiaSize, LastPred, PreDiaSize, SubpelQuality, MeRange, Mbd, MbLMin, MbLMax, BidirRefine, KeyintMin;
    public bool FrameThreads;
    public int InitialOccupancy, IntraDcPrecision, NsseWeight, Trellis, Mv0Threshold, Slices, Threads, Profile, Level;
    public ushort[]? IntraMatrix, InterMatrix, ChromaIntraMatrix;
    public int LumaElim, ChromaElim, NoiseShaping, ErrorRate;
    public float QSquish, QModAmp, InitCplx, BufAggressivity, BorderMask;
    public int QModFreq, LMin, LMax, SkipThreshold, SkipFactor, SkipExp, SkipCmp, NoiseReduction, RtpPayload;
    /// <summary>-rc_override: frames and either a quantiser or a factor.</summary>
    public (int Start, int End, int QScale, float Factor)[] RcOverride = [];
    public string? RcEq, StatsIn;
    public int BStrategy, BSensitivity, BrdScale, MotionEst, MePenaltyCompensation, MePre, IntraPenalty, ScThreshold;

    public int SubCmpFn => SubCmp & 0xFF;
    public int MbCmpFn => MbCmp & 0xFF;

    public MpvOptions(OptionReader r)
    {
        var cmp = OptionReader.CmpNames;
        Flags = r.CodecFlags();
        Flags2 = r.Flags("flags2", 0, ("fast", 1), ("noout", 4), ("ignorecrop", 1 << 16), ("local_header", 8), ("chunks", 1 << 15), ("showall", 1 << 22), ("export_mvs", 1 << 28));
        string? q = r.Has("q") ? "q" : r.Has("qscale") ? "qscale" : null;
        GlobalQuality = r.Int("global_quality", 0);
        if (q != null)
        {
            double v = r.Dbl(q, 0);
            if (v >= 0)
            {
                Flags |= Flag.QScale;
                GlobalQuality = (int)Math.Clamp(118 * v, int.MinValue, int.MaxValue);
            }
        }
        BitRate = r.Long("b", 200000, 0);
        BitRateTolerance = r.Int("bt", 4000000, 1);
        GopSize = r.Int("g", 12);
        QComp = r.Flt("qcomp", 0.5);
        QBlur = r.Flt("qblur", 0.5, -1);
        QMin = r.Int("qmin", 2, -1, 69);
        QMax = r.Int("qmax", 31, -1, 1024);
        QDiff = r.Int("qdiff", 3);
        MaxBFrames = r.Int("bf", 0, -1);
        BQFactor = r.Flt("b_qfactor", 1.25);
        BQOffset = r.Flt("b_qoffset", 1.25);
        IQFactor = r.Flt("i_qfactor", -0.8);
        IQOffset = r.Flt("i_qoffset", 0);
        MaxRate = r.Long("maxrate", 0, 0, int.MaxValue);
        MinRate = r.Long("minrate", 0);
        BufferSize = r.Int("bufsize", 0);
        Strict = r.Int("strict", 0, int.MinValue, int.MaxValue, ("very", 2), ("strict", 1), ("normal", 0), ("unofficial", -1), ("experimental", -2));
        DctAlgo = r.Int("dct", 0, 0, int.MaxValue, ("auto", 0), ("fastint", 1), ("int", 2), ("mmx", 3), ("altivec", 5), ("faan", 6), ("neon", 7));
        IdctAlgo = r.Int("idct", 0, 0, int.MaxValue, ("auto", 0), ("int", 1), ("simple", 2), ("simplemmx", 3), ("arm", 7), ("altivec", 8), ("simplearm", 10),
            ("simplearmv5te", 16), ("simplearmv6", 17), ("simpleneon", 22), ("xvid", 14), ("xvidmmx", 14), ("faani", 20), ("simpleauto", 128));
        LumiMask = r.Flt("lumi_mask", 0);
        TcplxMask = r.Flt("tcplx_mask", 0);
        ScplxMask = r.Flt("scplx_mask", 0);
        PMask = r.Flt("p_mask", 0);
        DarkMask = r.Flt("dark_mask", 0);
        MeCmp = r.Int("cmp", 0, int.MinValue, int.MaxValue, cmp);
        SubCmp = r.Int("subcmp", 0, int.MinValue, int.MaxValue, cmp);
        MbCmp = r.Int("mbcmp", 0, int.MinValue, int.MaxValue, cmp);
        IldctCmp = r.Int("ildctcmp", Cmp.Vsad, int.MinValue, int.MaxValue, cmp);
        PreCmp = r.Int("precmp", 0, int.MinValue, int.MaxValue, cmp);
        DiaSize = r.Int("dia_size", 0);
        LastPred = r.Int("last_pred", 0);
        PreDiaSize = r.Int("pre_dia_size", 0);
        SubpelQuality = r.Int("subq", 8);
        MeRange = r.Int("me_range", 0);
        Mbd = r.Int("mbd", 0, 0, 2, ("simple", 0), ("bits", 1), ("rd", 2));
        InitialOccupancy = r.Int("rc_init_occupancy", 0);
        IntraDcPrecision = r.Int("dc", 0, -8, 16);
        NsseWeight = r.Int("nssew", 8);
        MbLMin = r.Int("mblmin", 0, 0, 32767);
        MbLMax = r.Int("mblmax", 0, 0, 32767);
        BidirRefine = r.Int("bidir_refine", 1, 0, 4);
        KeyintMin = r.Int("keyint_min", 25);
        Trellis = r.Int("trellis", 0);
        Mv0Threshold = r.Int("mv0_threshold", 256, 0);
        Slices = r.Int("slices", 0, 0);
        FrameThreads = r.Str("thread_type") is null or "1" or "3" or "auto" || r.Str("thread_type")!.Contains("frame");
        Threads = r.Int("threads", 1, 0, int.MaxValue, ("auto", 0));
        MaxVbvUse = r.Flt("rc_max_vbv_use", 0, 0);
        MinVbvUse = r.Flt("rc_min_vbv_use", 3, 0);
        Profile = r.Int("profile", -99, int.MinValue, int.MaxValue, ("unknown", -99), ("main10", 2), ("422", 0), ("high", 1), ("ss", 2), ("snr", 3), ("main", 4), ("simple", 5), ("mpeg4_sp", 0), ("mpeg4_core", 2), ("mpeg4_main", 3), ("mpeg4_asp", 15),
            ("422", 0), ("high", 1), ("ss", 2), ("snr", 3), ("main", 4), ("simple", 5),
            ("dnxhd", 0), ("dnxhr_lb", 1), ("dnxhr_sq", 2), ("dnxhr_hq", 3), ("dnxhr_hqx", 4), ("dnxhr_444", 5));
        Level = r.Int("level", -99, int.MinValue, int.MaxValue, ("unknown", -99), ("high", 4), ("high1440", 6), ("main", 8), ("low", 10));
        IntraMatrix = r.Matrix("intra_matrix");
        InterMatrix = r.Matrix("inter_matrix");
        ChromaIntraMatrix = r.Matrix("chroma_intra_matrix");
        MpvFlags = r.Flags("mpv_flags", 0, ("skip_rd", 1), ("strict_gop", 2), ("qp_rd", 4), ("cbp_rd", 8), ("naq", 16), ("mv0", 32));
        LumaElim = r.Int("luma_elim_threshold", 0);
        ChromaElim = r.Int("chroma_elim_threshold", 0);
        NoiseShaping = r.Int("quantizer_noise_shaping", 0, 0);
        ErrorRate = r.Int("error_rate", 0, 0);
        QSquish = r.Flt("qsquish", 0, 0, 99);
        QModAmp = r.Flt("rc_qmod_amp", 0);
        QModFreq = r.Int("rc_qmod_freq", 0);
        RcEq = r.Str("rc_eq");
        if (r.Str("rc_override") is { Length: > 0 } rco) RcOverride = [.. rco.Split('/').Select(ParseRcOverride)];
        InitCplx = r.Flt("rc_init_cplx", 0);
        BufAggressivity = r.Flt("rc_buf_aggressivity", 1);
        BorderMask = r.Flt("border_mask", 0);
        LMin = r.Int("lmin", -1, -1);
        LMax = r.Int("lmax", -1, -1);
        SkipThreshold = r.Int("skip_threshold", 0);
        SkipFactor = r.Int("skip_factor", 0);
        SkipExp = r.Int("skip_exp", 0);
        SkipCmp = r.Int("skip_cmp", Cmp.DctMax, int.MinValue, int.MaxValue, cmp);
        NoiseReduction = r.Int("noise_reduction", 0);
        RtpPayload = r.Int("ps", 0);
        BStrategy = r.Int("b_strategy", 0, 0, 2);
        BSensitivity = r.Int("b_sensitivity", 40, 1);
        BrdScale = r.Int("brd_scale", 0, 0, 3);
        MotionEst = r.Int("motion_est", 1, 0, 3, ("zero", 0), ("epzs", 1), ("xone", 2), ("iter", 3));
        MePenaltyCompensation = r.Int("mepc", 256);
        MePre = r.Int("mepre", 0);
        IntraPenalty = r.Int("intra_penalty", 0, 0);
        ScThreshold = r.Int("sc_threshold", 0);
        StatsIn = r.Str("stats_in");
    }

    private static (int, int, int, float) ParseRcOverride(string s)
    {
        string[] f = s.Split(',');
        if (f.Length < 3 || !int.TryParse(f[0], out int start) || !int.TryParse(f[1], out int end) || !int.TryParse(f[2], out int q)) throw SharpFFException.InvalidArgument("error parsing rc_override");
        return q > 0 ? (start, end, q, 1) : (start, end, 0, (float)(-q / 100.0));
    }
}
