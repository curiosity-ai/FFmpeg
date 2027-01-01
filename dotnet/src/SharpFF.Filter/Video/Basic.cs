// Port of libavfilter/vf_null.c, vf_copy.c, vf_format.c, vf_scale.c, scale_eval.c and split.c (LGPL-2.1-or-later).
using SharpFF.SwScale;
using SharpFF.Util;

namespace SharpFF.Filter;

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
        const string ScaleOptions = "w|width h|height flags interl=0 size|s in_color_matrix=auto out_color_matrix=2 in_range=auto out_range=auto in_chroma_loc=auto out_chroma_loc=auto " +
            "in_primaries=-1 out_primaries=-1 in_transfer=-1 out_transfer=-1 in_v_chr_pos=-513 in_h_chr_pos=-513 out_v_chr_pos=-513 out_h_chr_pos=-513 " +
            "force_original_aspect_ratio=0 force_divisible_by=1 reset_sar=0 param0 param1 eval=init sws_dither";
        // the options of libswscale; C takes the second line too, but the filter sets those values itself
        const string SwsOptions = " sws_flags scaler=0 scaler_sub=0 gamma=0 alphablend=0 threads=0 intent=1 sws_backends=0 " +
            "srcw srch dstw dsth src_format dst_format src_range dst_range src_v_chr_pos src_h_chr_pos dst_v_chr_pos dst_h_chr_pos";
        Add("scale", ScaleOptions + FrameSync.OptionSpec + SwsOptions, static () => new ScaleFilter());
        Add("scale2ref", ScaleOptions + SwsOptions, static () => new ScaleFilter(true));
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

    public static int Lookup(Dictionary<string, int> d, string s) => d.TryGetValue(s, out int v) || int.TryParse(s, out v) ? v : throw SharpFFException.InvalidArgument($"Invalid value '{s}'");

    private int[]? List(string name, Func<string, int> parse, int[] all)
    {
        if (Options.Get(name) is not { } s) return null;
        int[] v = [.. s.Split('|').Select(parse)];
        if (invert && name == "chroma_locations") v = [.. v, 0]; // the location has to be known then
        return invert ? [.. all.Except(v)] : v;
    }

    private static int PixFmt(string s) => PixelFormats.FromName(s) is not PixelFormat.None and var f ? (int)f
        : int.TryParse(s, out int n) && Array.IndexOf(FormatLists.AllPixelFormats, n) >= 0 ? n : throw SharpFFException.InvalidArgument($"Invalid pixel format '{s}'");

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

/// <summary>scale, with a second input when an expression uses its size; <paramref name="toRef"/>: scale2ref, which also passes that input on.</summary>
public sealed class ScaleFilter(bool toRef = false) : Filter
{
    private static readonly string[] s_vars = ["in_w", "iw", "in_h", "ih", "out_w", "ow", "out_h", "oh", "a", "sar", "dar", "hsub", "vsub", "ohsub", "ovsub", "n", "t",
        "ref_w", "rw", "ref_h", "rh", "ref_a", "ref_sar", "ref_dar", "rdar", "ref_hsub", "ref_vsub", "ref_n", "ref_t", "ref_pos",
        "main_w", "main_h", "main_a", "main_sar", "main_dar", "mdar", "main_hsub", "main_vsub", "main_n", "main_t", "main_pos"];
    private const int FirstRef = 17, FirstMain = 30;
    private static readonly (string, int)[] s_matrix = [("auto", -1), ("bt601", 5), ("bt470", 5), ("smpte170m", 5), ("bt470bg", 5), ("bt709", 1), ("fcc", 4), ("smpte240m", 7), ("bt2020", 9), ("bt2020nc", 9)];
    private static readonly (string, int)[] s_range = [("auto", 0), ("unknown", 0), ("full", 2), ("limited", 1), ("jpeg", 2), ("mpeg", 1), ("tv", 1), ("pc", 2)];
    private static readonly (string, int)[] s_loc = [("auto", 0), ("unknown", 0), ("left", 1), ("center", 2), ("topleft", 3), ("top", 4), ("bottomleft", 5), ("bottom", 6)];
    private static readonly (string, int)[] s_primaries = [("auto", -1), ("bt709", 1), ("bt470m", 4), ("bt470bg", 5), ("smpte170m", 6), ("smpte240m", 7), ("film", 8), ("bt2020", 9),
        ("smpte428", 10), ("smpte431", 11), ("smpte432", 12), ("jedec-p22", 22), ("ebu3213", 22)];
    private static readonly (string, int)[] s_transfer = [("auto", -1), ("bt709", 1), ("bt470m", 4), ("gamma22", 4), ("bt470bg", 5), ("gamma28", 5), ("smpte170m", 6), ("smpte240m", 7),
        ("linear", 8), ("iec61966-2-1", 13), ("srgb", 13), ("iec61966-2-4", 11), ("xvycc", 11), ("bt1361e", 12), ("bt2020-10", 14), ("bt2020-12", 15), ("smpte2084", 16), ("smpte428", 17),
        ("arib-std-b67", 18)];
    private static readonly (string, int)[] s_scalers = [("auto", 0), ("bilinear", 1), ("bicubic", 2), ("point", 3), ("neighbor", 3), ("area", 4), ("gaussian", 5), ("sinc", 6), ("lanczos", 7), ("spline", 8)];
    private readonly double[] _v = new double[s_vars.Length];
    private Expr _w = null!, _h = null!;
    private int _interlaced, _inMatrix, _outMatrix, _inPrimaries, _outPrimaries, _inTransfer, _outTransfer, _inRange, _outRange, _inLoc, _outLoc, _oar, _div;
    private bool _resetSar, _perFrame, _keep;
    private int _outW, _outH;
    private FrameSync? _sync;
    private ScalerOptions _sws = new();
    private Scaler? _scaler;
    private (int, int, PixelFormat, int, ColorRange, int, int, bool) _key;
    private ScalerColor _from, _to;

    protected internal override void Init()
    {
        string? w = Options.Get("w"), h = Options.Get("h"), size = Options.Get("size");
        if (size is not null && (w is not null || h is not null)) throw SharpFFException.InvalidArgument("Size and width/height expressions cannot be set at the same time.");
        if (w is not null && h is null) (size, w) = (w, null);
        if (size is not null)
        {
            var (sw, sh) = ParseUtils.VideoSize(size);
            (w, h) = (sw.ToString(), sh.ToString());
        }
        _w = Expr.Parse(w ?? "iw", s_vars);
        _h = Expr.Parse(h ?? "ih", s_vars);
        _interlaced = Options.Str("interl") is "-1" or "auto" ? -1 : Options.Bool("interl") ? 1 : 0;
        _inMatrix = Matrix("in_color_matrix", -1);
        _outMatrix = Matrix("out_color_matrix", 0);
        _inPrimaries = Primaries("in_primaries");
        _outPrimaries = Primaries("out_primaries");
        _inTransfer = Transfer("in_transfer");
        _outTransfer = Transfer("out_transfer");
        _inRange = Options.Int("in_range", 0, 2, s_range);
        _outRange = Options.Int("out_range", 0, 2, s_range);
        _inLoc = Options.Int("in_chroma_loc", 0, 6, s_loc);
        _outLoc = Options.Int("out_chroma_loc", 0, 6, s_loc);
        _oar = Options.Int("force_original_aspect_ratio", 0, 2, ("disable", 0), ("decrease", 1), ("increase", 2));
        _div = Options.Int("force_divisible_by", 1, 256);
        _resetSar = Options.Bool("reset_sar");
        _perFrame = Options.Int("eval", 0, 1, ("init", 0), ("frame", 1)) == 1;
        CheckExpressions();
        if (toRef) (InputTypes, OutputTypes) = ([MediaType.Video, MediaType.Video], [MediaType.Video, MediaType.Video]);
        else if (UsesRef)
        {
            InputTypes = [MediaType.Video, MediaType.Video];
            _sync = new(this, 2, i => Inputs[i]!.Src.Request(), OnEvent, pts => SendEof(0, Rescale(pts, _sync!.TimeBase, Out.TimeBase)));
        }
        Options.Int("threads", 0, int.MaxValue, ("auto", 0));
        var intent = (SwsIntent)Options.Int("intent", 0, 3, ("perceptual", 0), ("relative_colorimetric", 1), ("saturation", 2), ("absolute_colorimetric", 3));
        if (Options.Str("sws_backends") is not ("0" or "auto" or "stable" or "legacy")) throw SharpFFException.NotSupported($"scale: sws_backends={Options.Str("sws_backends")}");
        var flags = Options.Get("sws_flags") is { } sf ? ScalerOptions.ParseFlags(sf, SwsFlags.Bicubic) : SwsFlags.Bicubic;
        _sws = new()
        {
            Flags = Options.Str("flags") is { Length: > 0 } f ? ScalerOptions.ParseFlags(f, flags) : flags,
            Scaler = ScalerOptions.ScalerFlag(Options.Int("scaler", 0, 8, s_scalers)),
            ScalerSub = ScalerOptions.ScalerFlag(Options.Int("scaler_sub", 0, 8, s_scalers)),
            Gamma = Options.Bool("gamma"), Intent = intent,
            AlphaBlend = (SwsAlphaBlend)Options.Int("alphablend", 0, 2, ("none", 0), ("uniform_color", 1), ("checkerboard", 2)),
            SrcHChromaPos = Options.Int("in_h_chr_pos", -513, 512), SrcVChromaPos = Options.Int("in_v_chr_pos", -513, 512),
            DstHChromaPos = Options.Int("out_h_chr_pos", -513, 512), DstVChromaPos = Options.Int("out_v_chr_pos", -513, 512),
            Param0 = Options.Has("param0") ? Options.Double("param0") : ScalerOptions.DefaultParam,
            Param1 = Options.Has("param1") ? Options.Double("param1") : ScalerOptions.DefaultParam,
            Dither = Options.Get("sws_dither") is { } d ? ScalerOptions.ParseDither(d) : SwsDither.Auto,
        };
    }

    private int Matrix(string name, int min) => Options.Int(name, min, 17, s_matrix) is (-1 or 0 or 1 or 2 or 4 or 5 or 6 or 7 or 9) and var v ? v : throw Unsupported(name);
    private int Primaries(string name) => Options.Int(name, -1, 22, s_primaries) is not (0 or 3) and var v ? v : throw Unsupported(name);
    private int Transfer(string name) => Options.Int(name, -1, 18, s_transfer) is not (0 or 3) and var v ? v : throw Unsupported(name);
    private SharpFFException Unsupported(string name) => SharpFFException.InvalidArgument($"scale: unsupported {name} '{Options.Str(name)}'");

    protected internal override void QueryFormats()
    {
        if (_sws.AlphaBlend != SwsAlphaBlend.None) In.In.AlphaModes = ValueSet<int>.Of(2);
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

    private static bool Any(Expr e, int from, int to)
    {
        for (int i = from; i < to; i++) if (e.UsesConstant(i)) return true;
        return false;
    }

    private bool UsesRef => Any(_w, FirstRef, FirstMain) || Any(_h, FirstRef, FirstMain);
    private static bool Timed(Expr e) => Any(e, 15, 17) || Any(e, FirstMain + 8, FirstMain + 11);
    private static bool TimedByRef(Expr e) => Any(e, FirstRef + 10, FirstRef + 12);

    private void CheckExpressions()
    {
        if (_w.UsesConstant(4) || _w.UsesConstant(5) || _h.UsesConstant(6) || _h.UsesConstant(7)) throw SharpFFException.InvalidArgument("scale: a size expression cannot be self-referencing");
        if (!toRef && (Any(_w, FirstMain, s_vars.Length) || Any(_h, FirstMain, s_vars.Length))) throw SharpFFException.InvalidArgument("scale: expressions with scale2ref variables are not valid in the scale filter");
        if (!_perFrame && (Timed(_w) || Timed(_h))) throw SharpFFException.InvalidArgument("scale: expressions with frame variables 'n', 't' are not valid in init eval_mode");
    }

    private static int ToDim(double res, int input) => res is >= int.MinValue and <= int.MaxValue ? (int)res == 0 ? input : (int)res : throw SharpFFException.InvalidArgument("scale: error when evaluating the size expression");

    /// <summary>Width, height, aspect ratios and subsampling of a link.</summary>
    private void SetSize(Link l, ReadOnlySpan<int> at)
    {
        _v[at[0]] = l.Width;
        _v[at[1]] = l.Height;
        _v[at[2]] = (double)l.Width / l.Height;
        _v[at[3]] = l.Sar.Num != 0 ? (double)l.Sar.Num / l.Sar.Den : 1;
        _v[at[4]] = _v[at[5]] = _v[at[2]] * _v[at[3]];
        _v[at[6]] = 1 << l.Desc.Log2ChromaW;
        _v[at[7]] = 1 << l.Desc.Log2ChromaH;
    }

    protected internal override void ConfigureOutput(Link o)
    {
        if (o != Out)
        {
            var r = Inputs[1]!;
            (o.Width, o.Height, o.Sar, o.TimeBase, o.FrameRate, o.ColorSpace, o.ColorRange) = (r.Width, r.Height, r.Sar, r.TimeBase, r.FrameRate, r.ColorSpace, r.ColorRange);
            return;
        }
        SetOutputSize();
        if (_sync is null) return;
        (_sync[0].TimeBase, _sync[0].Sync, _sync[0].Before, _sync[0].After) = (In.TimeBase, 1, SyncExtend.Stop, SyncExtend.Stop);
        (_sync[1].TimeBase, _sync[1].Sync, _sync[1].Before, _sync[1].After) = (Inputs[1]!.TimeBase, 0, SyncExtend.Null, SyncExtend.Infinity);
        _sync.Configure(Options);
    }

    private void SetOutputSize()
    {
        var (i, o) = (Inputs[toRef ? 1 : 0]!, Out);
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
        if (toRef) SetSize(In, [30, 31, 32, 33, 34, 35, 36, 37]);
        if (InputTypes.Length > 1)
        {
            SetSize(Inputs[1]!, [17, 19, 21, 22, 23, 24, 25, 26]);
            (_v[18], _v[20]) = (_v[17], _v[19]);
        }
        double rw = _w.Eval(_v);
        if (rw is >= int.MinValue and <= int.MaxValue) _v[4] = _v[5] = ToDim(rw, i.Width);
        int h = ToDim(_h.Eval(_v), i.Height);
        _v[6] = _v[7] = h;
        int w = ToDim(_w.Eval(_v), i.Width);
        _v[4] = _v[5] = w;
        (_outW, _outH) = (w, h);
        Adjust(i, ref w, ref h, _oar, _div, _resetSar ? _v[toRef ? FirstMain + 3 : 9] : 1);
        if ((ulong)h * (ulong)i.Width > int.MaxValue || (ulong)w * (ulong)i.Height > int.MaxValue) Log.Warn("Rescaled value for width or height is too big.");
        (o.Width, o.Height) = (w, h);
        i = In;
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
        if (w <= 0 || h <= 0 || w > int.MaxValue || h > int.MaxValue) throw SharpFFException.InvalidArgument($"Rescaled dimensions {w}x{h} are invalid, output dimensions must be positive.");
        (rw, rh) = ((int)w, (int)h);
    }

    private static bool Changed(Frame f, Link l) => f.Width != l.Width || f.Height != l.Height || f.PixelFormat != l.PixelFormat || f.SampleAspectRatio != l.Sar || f.ColorSpace != l.ColorSpace || f.ColorRange != l.ColorRange;
    private static void Update(Link l, Frame f) => (l.Width, l.Height, l.PixelFormat, l.Sar, l.ColorSpace, l.ColorRange) = (f.Width, f.Height, f.PixelFormat, f.SampleAspectRatio, f.ColorSpace, f.ColorRange);
    private static double Time(Frame f, Rational tb) => f.Pts == FFConst.NoPts ? double.NaN : f.Pts * tb.ToDouble();

    protected override void OnFrame(int pad, Frame f)
    {
        if (_sync is not null) _sync.Push(pad, f);
        else if (pad == 0)
        {
            Send(0, Scale(f, In.FrameCount + (toRef ? 0 : 1))); // n counts the frame itself, because the C filter has an activate function
            SendReference();
        }
        else
        {
            SendReference();
            _reference = f;
        }
    }

    /// <summary>scale2ref: a reference that arrives together with a main frame comes second, so it waits for a moment.</summary>
    private Frame? _reference;

    private bool SendReference()
    {
        if (_reference is not { } f) return false;
        _reference = null;
        var l = Inputs[1]!;
        if (Changed(f, l))
        {
            Update(l, f);
            ConfigureOutput(Outputs[1]!);
        }
        if (_perFrame) (_v[15], _v[16]) = (_references, Time(f, l.TimeBase));
        _references++;
        Send(1, f);
        return true;
    }

    private long _references;

    protected override void OnEof(int pad, long pts)
    {
        if (_sync is not null) _sync.PushEof(pad, pts);
        else
        {
            SendReference();
            SendEof(pad, Rescale(pts, Inputs[pad]!.TimeBase, Outputs[pad]!.TimeBase));
        }
    }

    protected internal override bool Request() => SendReference() || (_sync is null ? base.Request() : !_sync.Finished && _sync.Request());

    private void OnEvent()
    {
        var f = _sync!.Take(0)!;
        if (_sync.Peek(1) is { } r)
        {
            var l = Inputs[1]!;
            if (Changed(r, l))
            {
                Update(l, r);
                SetOutputSize();
            }
            if (_perFrame) (_v[FirstRef + 10], _v[FirstRef + 11]) = (_sync[1].Consumed, Time(r, _sync.TimeBase));
        }
        f = Scale(f, _sync[0].Consumed);
        f.Pts = Rescale(_sync.Pts, _sync.TimeBase, Out.TimeBase);
        Send(0, f);
    }

    private Frame Scale(Frame f, long count)
    {
        var (i, o) = (In, Out);
        if (Changed(f, i) || _perFrame && (toRef || Timed(_w) || Timed(_h) || TimedByRef(_w) || TimedByRef(_h)))
        {
            // the size of the first frame stays unless eval=frame
            if (!_perFrame) (_w, _h) = (Expr.Parse(_outW.ToString(), s_vars), Expr.Parse(_outH.ToString(), s_vars));
            int at = toRef ? FirstMain + 8 : 15;
            (_v[at], _v[at + 1]) = (count, Time(f, i.TimeBase));
            Update(i, f);
            SetOutputSize();
        }
        if (_inMatrix != -1) f.ColorSpace = _inMatrix;
        if (_inRange != 0) f.ColorRange = (ColorRange)_inRange;
        if (_inLoc != 0) f.ChromaLocation = _inLoc;
        if (_inPrimaries != -1) f.ColorPrimaries = _inPrimaries;
        if (_inTransfer != -1) f.ColorTransfer = _inTransfer;
        int primaries = _outPrimaries != -1 ? _outPrimaries : f.ColorPrimaries, transfer = _outTransfer != -1 ? _outTransfer : f.ColorTransfer;
        bool interlaced = _interlaced == -1 ? (f.Flags & FrameFlags.Interlaced) != 0 : _interlaced != 0;
        int loc = _outLoc != 0 ? _outLoc : o.ChromaLocation != 0 ? o.ChromaLocation : f.ChromaLocation;
        bool pal = o.PixelFormat == PixelFormat.Pal8; // written as bgr8 with the matching palette
        var from = ScalerColor.Of(f.PixelFormat, f.ColorPrimaries, f.ColorTransfer, f.ColorSpace, f.SideData);
        if (f.ColorPrimaries != primaries || f.ColorTransfer != transfer) VideoFilter.DropColorSideData(f);
        (f.ColorPrimaries, f.ColorTransfer) = (primaries, transfer);
        var to = ScalerColor.Of(o.PixelFormat, primaries, transfer, o.ColorSpace, f.SideData);
        var key = (f.Width, f.Height, f.PixelFormat, f.ColorSpace, f.ColorRange, f.ChromaLocation, o.Width * 65536 + o.Height, interlaced);
        if (_scaler is null || key != _key || !from.SameStatic(_from) || !to.SameStatic(_to))
        {
            (_from, _to) = (from, to);
            _scaler?.Dispose();
            _key = key;
            var options = _sws with
            {
                SrcColorSpace = f.ColorSpace, DstColorSpace = o.ColorSpace, SrcRange = f.ColorRange, DstRange = o.ColorRange, SrcChromaLocation = f.ChromaLocation, DstChromaLocation = loc, Interlaced = interlaced, SrcColor = from, DstColor = to,
            };
            // a picture with a palette stays as it is if nothing changes, otherwise the output is bgr8 with the palette of that format
            _keep = f.PixelFormat == PixelFormat.Pal8 && f.Width == o.Width && f.Height == o.Height && from.SameStatic(to);
            _scaler = new(f.Width, f.Height, f.PixelFormat, o.Width, o.Height, pal ? PixelFormat.Bgr8 : o.PixelFormat, options);
        }
        else _scaler.UpdateColor(from);
        Rational sar = _resetSar ? o.Sar : Reduce(f.SampleAspectRatio.Num * (long)o.Height * f.Width, f.SampleAspectRatio.Den * (long)o.Width * f.Height);
        if (pal ? _keep : _scaler.IsNoop)
        {
            f.ChromaLocation = loc;
            return f;
        }
        var d = NewVideo(o);
        if (pal) d.PixelFormat = PixelFormat.Bgr8;
        _scaler.Scale(f, d);
        d.PixelFormat = o.PixelFormat;
        d.CopyProps(f);
        if (d.Width != f.Width || d.Height != f.Height) VideoFilter.DropSizeSideData(d);
        (d.ColorRange, d.ColorSpace, d.AlphaMode, d.ChromaLocation, d.SampleAspectRatio) = (o.ColorRange, o.ColorSpace, o.AlphaMode, loc, sar);
        Graph.Recycle(f);
        return d;
    }

    internal static Rational Reduce(long n, long d) => d == 0 ? new(0, 0) : Rational.Reduce(n, d);
    public override void Dispose()
    {
        _scaler?.Dispose();
        _sync?.Dispose();
        _reference?.Dispose();
    }

    protected override bool OnCommand(string cmd, string arg)
    {
        if (cmd is not ("w" or "width" or "h" or "height")) return false;
        var old = (_w, _h);
        try
        {
            if (cmd[0] == 'w') _w = Expr.Parse(arg, s_vars); else _h = Expr.Parse(arg, s_vars);
            CheckExpressions();
            if (UsesRef && InputTypes.Length == 1) throw SharpFFException.InvalidArgument("scale: a reference input cannot be added by a command");
            SetOutputSize();
        }
        catch (SharpFFException)
        {
            (_w, _h) = old;
            throw;
        }
        return true;
    }
}
