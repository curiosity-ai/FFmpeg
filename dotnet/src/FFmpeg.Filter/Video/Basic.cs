// Port of libavfilter/vf_null.c, vf_copy.c, vf_format.c, vf_scale.c, scale_eval.c and split.c (LGPL-2.1-or-later).
using FFmpeg.SwScale;
using FFmpeg.Util;

namespace FFmpeg.Filter;

public static partial class FilterRegistry
{
    static partial void RegisterBasic()
    {
        RegisterTiming();
        Add("null", "", static () => new NullFilter());
        Add("copy", "", static () => new NullFilter());
        Add("format", "pix_fmts color_spaces color_ranges alpha_modes chroma_locations", static () => new FormatFilter(false));
        Add("noformat", "pix_fmts color_spaces color_ranges alpha_modes chroma_locations", static () => new FormatFilter(true));
        Add("split", "outputs=2", static () => new SplitFilter(MediaType.Video));
        Add("asplit", "outputs=2", static () => new SplitFilter(MediaType.Audio));
        Add("nullsink", "", static () => new BufferSink(MediaType.Video, true));
        Add("anullsink", "", static () => new BufferSink(MediaType.Audio, true));
        Add("scale", "w|width h|height flags interl=0 size|s in_color_matrix=auto out_color_matrix=2 in_range=auto out_range=auto in_chroma_loc=auto out_chroma_loc=auto " +
            "in_primaries out_primaries in_transfer out_transfer in_v_chr_pos=-513 in_h_chr_pos=-513 out_v_chr_pos=-513 out_h_chr_pos=-513 " +
            "force_original_aspect_ratio=0 force_divisible_by=1 reset_sar=0 param0 param1 eval=init sws_dither", static () => new ScaleFilter());
    }
}

public sealed class NullFilter : Filter
{
    protected internal override bool MetadataOnly => true;
    protected override void OnFrame(int pad, Frame f) => Send(0, f);
}

public sealed class SplitFilter : Filter
{
    protected internal override bool MetadataOnly => true;
    public SplitFilter(MediaType t) => (InputTypes, OutputTypes) = ([t], [t]);

    protected internal override void Init()
    {
        var o = new MediaType[Options.Int("outputs", 1)];
        Array.Fill(o, InputTypes[0]);
        OutputTypes = o;
    }

    protected override void OnFrame(int pad, Frame f)
    {
        for (int i = 0; i < Outputs.Length; i++) if (Outputs[i] is { Closed: false, Eof: false }) Send(i, Clone(f));
        Graph.Recycle(f);
    }
}

public sealed class FormatFilter(bool invert) : Filter
{
    protected internal override bool MetadataOnly => true;
    public static readonly Dictionary<string, int> Ranges = new() { ["unspecified"] = 0, ["unknown"] = 0, ["tv"] = 1, ["mpeg"] = 1, ["limited"] = 1, ["pc"] = 2, ["jpeg"] = 2, ["full"] = 2 };
    public static readonly Dictionary<string, int> Spaces = new()
    {
        ["gbr"] = 0, ["bt709"] = 1, ["unknown"] = 2, ["fcc"] = 4, ["bt470bg"] = 5, ["smpte170m"] = 6, ["smpte240m"] = 7, ["ycgco"] = 8, ["bt2020nc"] = 9, ["bt2020c"] = 10,
        ["smpte2085"] = 11, ["chroma-derived-nc"] = 12, ["chroma-derived-c"] = 13, ["ictcp"] = 14, ["ipt-c2"] = 15, ["ycgco-re"] = 16, ["ycgco-ro"] = 17,
    };
    public static readonly Dictionary<string, int> AlphaModes = new() { ["unspecified"] = 0, ["premultiplied"] = 1, ["straight"] = 2 };
    public static readonly Dictionary<string, int> Locations = new() { ["unspecified"] = 0, ["left"] = 1, ["center"] = 2, ["topleft"] = 3, ["top"] = 4, ["bottomleft"] = 5, ["bottom"] = 6 };

    public static int Lookup(Dictionary<string, int> d, string s) => d.TryGetValue(s, out int v) || int.TryParse(s, out v) ? v : throw FFmpegException.InvalidArgument($"Invalid value '{s}'");

    private int[]? List(string name, Func<string, int> parse, int[] all)
    {
        if (Options.Get(name) is not { } s) return null;
        int[] v = [.. s.Split('|').Select(parse)];
        return invert ? [.. all.Except(v)] : v;
    }

    private static int PixFmt(string s) => PixelFormats.FromName(s) is not PixelFormat.None and var f ? (int)f : throw FFmpegException.InvalidArgument($"Invalid pixel format '{s}'");

    protected internal override void QueryFormats()
    {
        void Set(int[]? v, Action<LinkFormats, ValueSet<int>> a) { if (v is not null) SetCommon(ValueSet<int>.Of(v.AsSpan()), a); }
        Set(List("pix_fmts", PixFmt, FormatLists.AllPixelFormats), static (l, s) => l.Formats = s);
        Set(List("color_spaces", static s => Lookup(Spaces, s), FormatLists.AllColorSpaces), static (l, s) => l.ColorSpaces = s);
        Set(List("color_ranges", static s => Lookup(Ranges, s), FormatLists.AllColorRanges), static (l, s) => l.ColorRanges = s);
        Set(List("chroma_locations", static s => Lookup(Locations, s), FormatLists.AllChromaLocations), static (l, s) => l.ChromaLocations = s);
        Set(List("alpha_modes", static s => Lookup(AlphaModes, s), FormatLists.AllAlphaModes), static (l, s) => l.AlphaModes = s);
    }

    protected override void OnFrame(int pad, Frame f) => Send(0, f);
}

public sealed class ScaleFilter : Filter
{
    private static readonly string[] s_vars = ["in_w", "iw", "in_h", "ih", "out_w", "ow", "out_h", "oh", "a", "sar", "dar", "hsub", "vsub", "ohsub", "ovsub", "n", "t", "pos"];
    private static readonly (string, int)[] s_matrix = [("auto", -1), ("bt601", 5), ("bt470", 5), ("smpte170m", 5), ("bt470bg", 5), ("bt709", 1), ("fcc", 4), ("smpte240m", 7), ("bt2020", 9), ("bt2020nc", 9)];
    private static readonly (string, int)[] s_range = [("auto", 0), ("unknown", 0), ("full", 2), ("limited", 1), ("jpeg", 2), ("mpeg", 1), ("tv", 1), ("pc", 2)];
    private static readonly (string, int)[] s_loc = [("auto", 0), ("unknown", 0), ("left", 1), ("center", 2), ("topleft", 3), ("top", 4), ("bottomleft", 5), ("bottom", 6)];
    private readonly double[] _v = new double[s_vars.Length];
    private Expr _w = null!, _h = null!;
    private int _interlaced, _inMatrix, _outMatrix, _inRange, _outRange, _inLoc, _outLoc, _oar, _div;
    private bool _resetSar, _perFrame;
    private int _outW, _outH;
    private ScalerOptions _sws = new();
    private Scaler? _scaler;
    private (int, int, PixelFormat, int, ColorRange, int, int) _key;

    protected internal override void Init()
    {
        string? w = Options.Get("w"), h = Options.Get("h"), size = Options.Get("size");
        if (size is not null && (w is not null || h is not null)) throw FFmpegException.InvalidArgument("Size and width/height expressions cannot be set at the same time.");
        if (w is not null && h is null) (size, w) = (w, null);
        if (size is not null)
        {
            var (sw, sh) = ParseUtils.VideoSize(size);
            (w, h) = (sw.ToString(), sh.ToString());
        }
        _w = Expr.Parse(w ?? "iw", s_vars);
        _h = Expr.Parse(h ?? "ih", s_vars);
        foreach (var o in (ReadOnlySpan<string>)["in_primaries", "out_primaries", "in_transfer", "out_transfer"])
            if (Options.Get(o) is not (null or "auto" or "-1")) throw FFmpegException.NotSupported($"scale option '{o}'");
        foreach (var o in (ReadOnlySpan<string>)["in_v_chr_pos", "in_h_chr_pos", "out_v_chr_pos", "out_h_chr_pos"])
            if (Options.Int(o) != -513) throw FFmpegException.NotSupported($"scale option '{o}'");
        _interlaced = Options.Str("interl") == "-1" ? -1 : Options.Bool("interl") ? 1 : 0;
        _inMatrix = Options.Int("in_color_matrix", -1, 17, s_matrix);
        _outMatrix = Options.Int("out_color_matrix", -1, 17, s_matrix);
        _inRange = Options.Int("in_range", 0, 2, s_range);
        _outRange = Options.Int("out_range", 0, 2, s_range);
        _inLoc = Options.Int("in_chroma_loc", 0, 6, s_loc);
        _outLoc = Options.Int("out_chroma_loc", 0, 6, s_loc);
        _oar = Options.Int("force_original_aspect_ratio", 0, 2, ("disable", 0), ("decrease", 1), ("increase", 2));
        _div = Options.Int("force_divisible_by", 1, 256);
        _resetSar = Options.Bool("reset_sar");
        _perFrame = Options.Int("eval", 0, 1, ("init", 0), ("frame", 1)) == 1;
        CheckExpressions();
        _sws = new()
        {
            Flags = Options.Str("flags") is { Length: > 0 } f ? ScalerOptions.ParseFlags(f, SwsFlags.Bicubic) : SwsFlags.Bicubic,
            Param0 = Options.Has("param0") ? Options.Double("param0") : ScalerOptions.DefaultParam,
            Param1 = Options.Has("param1") ? Options.Double("param1") : ScalerOptions.DefaultParam,
            Dither = Options.Get("sws_dither") is { } d ? ScalerOptions.ParseDither(d) : SwsDither.Auto,
        };
    }

    protected internal override void QueryFormats()
    {
        In.In.Formats = ValueSet<int>.Of(FormatLists.AllPixelFormats.Where(static f => Scaler.IsSupportedInput((PixelFormat)f)));
        Out.Out.Formats = ValueSet<int>.Of(FormatLists.AllPixelFormats.Where(static f => (PixelFormat)f == PixelFormat.Pal8 || Scaler.IsSupportedOutput((PixelFormat)f)));
        int[] all = [.. FormatLists.AllColorSpaces.Where(static c => c is 0 or 1 or 2 or 4 or 5 or 6 or 7 or 9)];
        In.In.ColorSpaces = ValueSet<int>.Of(all);
        In.In.ColorRanges = ValueSet<int>.Of(FormatLists.AllColorRanges);
        In.In.ChromaLocations = ValueSet<int>.Of(FormatLists.AllChromaLocations);
        Out.Out.ColorSpaces = _outMatrix != 2 ? ValueSet<int>.Of(_outMatrix) : ValueSet<int>.Of(all);
        Out.Out.ColorRanges = _outRange != 0 ? ValueSet<int>.Of(_outRange) : ValueSet<int>.Of(FormatLists.AllColorRanges);
        Out.Out.ChromaLocations = _outLoc != 0 ? ValueSet<int>.Of(_outLoc) : ValueSet<int>.Of(FormatLists.AllChromaLocations);
    }

    private static bool Timed(Expr e) => e.UsesConstant(15) || e.UsesConstant(16);

    private void CheckExpressions()
    {
        if (_w.UsesConstant(4) || _w.UsesConstant(5) || _h.UsesConstant(6) || _h.UsesConstant(7)) throw FFmpegException.InvalidArgument("scale: a size expression cannot be self-referencing");
        if (!_perFrame && (Timed(_w) || Timed(_h) || _w.UsesConstant(17) || _h.UsesConstant(17))) throw FFmpegException.InvalidArgument("scale: expressions with frame variables 'n', 't', 'pos' are not valid in init eval_mode");
    }

    private static int ToDim(double res, int input) => res is >= int.MinValue and <= int.MaxValue ? (int)res == 0 ? input : (int)res : throw FFmpegException.InvalidArgument("scale: error when evaluating the size expression");

    protected internal override void ConfigureOutput(Link o)
    {
        var i = In;
        _v[0] = _v[1] = i.Width;
        _v[2] = _v[3] = i.Height;
        _v[4] = _v[5] = _v[6] = _v[7] = double.NaN;
        _v[8] = (double)i.Width / i.Height;
        _v[9] = i.Sar.Num != 0 ? (double)i.Sar.Num / i.Sar.Den : 1;
        _v[10] = _v[8] * _v[9];
        _v[11] = 1 << i.Desc.Log2ChromaW;
        _v[12] = 1 << i.Desc.Log2ChromaH;
        _v[13] = 1 << o.Desc.Log2ChromaW;
        _v[14] = 1 << o.Desc.Log2ChromaH;
        double rw = _w.Eval(_v);
        if (rw is >= int.MinValue and <= int.MaxValue) _v[4] = _v[5] = ToDim(rw, i.Width);
        int h = ToDim(_h.Eval(_v), i.Height);
        _v[6] = _v[7] = h;
        int w = ToDim(_w.Eval(_v), i.Width);
        _v[4] = _v[5] = w;
        (_outW, _outH) = (w, h);
        Adjust(i, ref w, ref h, _oar, _div, _resetSar ? _v[9] : 1);
        (o.Width, o.Height) = (w, h);
        o.Sar = _resetSar ? new(1, 1) : i.Sar.Num != 0 ? new Rational(i.Width, i.Height) / new Rational(w, h) * i.Sar : i.Sar;
    }

    /// <summary>ff_scale_adjust_dimensions.</summary>
    public static void Adjust(Link i, ref int rw, ref int rh, int oar, int div, double adj)
    {
        long w = rw, h = rh, fw = w < -1 ? -w : 1, fh = h < -1 ? -h : 1;
        if (w < 0 && h < 0) (w, h) = ((long)(i.Width * adj), i.Height);
        if (w < 0) w = MathUtil.Rescale(h, (long)(i.Width * adj), i.Height * fw) * fw;
        if (h < 0) h = MathUtil.Rescale(w, i.Height, (long)(i.Width * adj * fh)) * fh;
        if (oar != 0)
        {
            long tw = MathUtil.Rescale(h, (long)(i.Width * adj), i.Height * (long)div) * div, th = MathUtil.Rescale(w, i.Height, (long)(i.Width * adj * div)) * div;
            if (oar == 1) (w, h) = (Math.Min(tw, w) / div * div, Math.Min(th, h) / div * div);
            else (w, h) = ((Math.Max(tw, w) + div - 1) / div * div, (Math.Max(th, h) + div - 1) / div * div);
        }
        if (w <= 0 || h <= 0 || w > int.MaxValue || h > int.MaxValue) throw FFmpegException.InvalidArgument($"Rescaled dimensions {w}x{h} are invalid, output dimensions must be positive.");
        (rw, rh) = ((int)w, (int)h);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        var (i, o) = (In, Out);
        bool changed = f.Width != i.Width || f.Height != i.Height || f.PixelFormat != i.PixelFormat || f.SampleAspectRatio != i.Sar;
        if (changed || _perFrame && (Timed(_w) || Timed(_h)))
        {
            // the size of the first frame stays unless eval=frame
            if (!_perFrame) (_w, _h) = (Expr.Parse(_outW.ToString(), s_vars), Expr.Parse(_outH.ToString(), s_vars));
            _v[15] = i.FrameCount + 1; // counts the frame itself, because the C filter has an activate function
            _v[16] = f.Pts == FFConst.NoPts ? double.NaN : f.Pts * i.TimeBase.ToDouble();
            (i.Width, i.Height, i.PixelFormat, i.Sar) = (f.Width, f.Height, f.PixelFormat, f.SampleAspectRatio);
            ConfigureOutput(o);
        }
        if (_inMatrix != -1) f.ColorSpace = _inMatrix;
        if (_inRange != 0) f.ColorRange = (ColorRange)_inRange;
        if (_inLoc != 0) f.ChromaLocation = _inLoc;
        int loc = _outLoc != 0 ? _outLoc : o.ChromaLocation != 0 ? o.ChromaLocation : f.ChromaLocation;
        bool pal = o.PixelFormat == PixelFormat.Pal8; // written as bgr8 with the matching palette
        var key = (f.Width, f.Height, f.PixelFormat, f.ColorSpace, f.ColorRange, f.ChromaLocation, o.Width * 65536 + o.Height);
        if (_scaler is null || key != _key)
        {
            _scaler?.Dispose();
            _key = key;
            if (_interlaced == 1 || _interlaced == -1 && (f.Flags & FrameFlags.Interlaced) != 0) throw FFmpegException.NotSupported("scale: interlaced scaling");
            _scaler = new(f.Width, f.Height, f.PixelFormat, o.Width, o.Height, pal ? PixelFormat.Bgr8 : o.PixelFormat, _sws with
            {
                SrcColorSpace = f.ColorSpace, DstColorSpace = o.ColorSpace, SrcRange = f.ColorRange, DstRange = o.ColorRange, SrcChromaLocation = f.ChromaLocation, DstChromaLocation = loc,
            });
        }
        Rational sar = _resetSar ? o.Sar : Reduce(f.SampleAspectRatio.Num * (long)o.Height * f.Width, f.SampleAspectRatio.Den * (long)o.Width * f.Height);
        if (_scaler.IsNoop && !pal)
        {
            f.ChromaLocation = loc;
            Send(0, f);
            return;
        }
        var d = NewVideo(o);
        if (pal) d.PixelFormat = PixelFormat.Bgr8;
        _scaler.Scale(f, d);
        d.PixelFormat = o.PixelFormat;
        d.CopyProps(f);
        (d.ColorRange, d.ColorSpace, d.AlphaMode, d.ChromaLocation, d.SampleAspectRatio) = (o.ColorRange, o.ColorSpace, o.AlphaMode, loc, sar);
        Graph.Recycle(f);
        Send(0, d);
    }

    internal static Rational Reduce(long n, long d) => d == 0 ? new(0, 0) : Rational.Reduce(n, d);
    public override void Dispose() => _scaler?.Dispose();

    protected override bool OnCommand(string cmd, string arg)
    {
        if (cmd is not ("w" or "width" or "h" or "height")) return false;
        var old = (_w, _h);
        try
        {
            if (cmd[0] == 'w') _w = Expr.Parse(arg, s_vars); else _h = Expr.Parse(arg, s_vars);
            CheckExpressions();
            ConfigureOutput(Out);
        }
        catch (FFmpegException)
        {
            (_w, _h) = old;
            throw;
        }
        return true;
    }
}
