// Port of libavfilter/vf_fps.c, setpts.c, settb.c, trim.c and f_select.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.Intrinsics;
using SharpFF.Util;

namespace SharpFF.Filter;

public static partial class FilterRegistry
{
    private const string TrimOptions = "start|starti end|endi start_pts end_pts duration|durationi=0 disable_commands=0 duration_end_pts";

    private static void RegisterTiming()
    {
        Add("fps", "fps=25 start_time round=5 eof_action=0", static () => new FpsFilter());
        Add("setpts", "expr=PTS strip_fps=0", static () => new SetPtsFilter(MediaType.Video));
        Add("asetpts", "expr=PTS", static () => new SetPtsFilter(MediaType.Audio));
        Add("settb", "expr|tb=intb", static () => new SetTbFilter(MediaType.Video));
        Add("asettb", "expr|tb=intb", static () => new SetTbFilter(MediaType.Audio));
        Add("trim", TrimOptions + " start_frame=-1 end_frame", static () => new TrimFilter());
        Add("atrim", TrimOptions + " start_sample=-1 end_sample", static () => new ATrimFilter());
        Add("select", "expr|e=1 outputs|n=1", static () => new SelectFilter(MediaType.Video));
        Add("aselect", "expr|e=1 outputs|n=1", static () => new SelectFilter(MediaType.Audio));
    }
}

public sealed class FpsFilter : Filter
{
    protected internal override bool MetadataOnly => true;
    private Rounding _round;
    private bool _pass, _status, _hasStart, _lastTrimmed;
    private double _start;
    private long _inOff, _outOff, _statusPts = FFConst.NoPts, _lastIn, _next = FFConst.NoPts, _framesOut;
    private readonly Frame?[] _buf = new Frame?[2];
    private int _count, _curOut;
    private CaptionFifo _captions = null!;

    protected internal override void Init()
    {
        _round = (Rounding)Options.Int("round", 0, 5, ("zero", 0), ("inf", 1), ("down", 2), ("up", 3), ("near", 5));
        _pass = Options.Int("eof_action", 0, 1, ("round", 0), ("pass", 1)) == 1;
        _hasStart = Options.Has("start_time");
        if (_hasStart) _start = Options.Double("start_time");
    }

    protected internal override void ConfigureOutput(Link o)
    {
        double fps = Expr.Evaluate(Options.Str("fps"), ["source_fps", "ntsc", "pal", "film", "ntsc_film"],
            [(double)In.FrameRate.Num / In.FrameRate.Den, 30000.0 / 1001.0, 25.0, 24.0, 24000.0 / 1001.0]);
        o.FrameRate = Rational.FromDouble(fps, int.MaxValue);
        o.TimeBase = o.FrameRate.Invert();
        if (o.TimeBase.Num <= 0 || o.TimeBase.Den <= 0) throw SharpFFException.InvalidArgument($"fps: invalid frame rate '{Options.Str("fps")}'");
        _captions = new(o.FrameRate);
        if (!_hasStart) return;
        double first = _start * FFConst.TimeBase;
        if (first is < long.MinValue or > long.MaxValue) throw SharpFFException.InvalidArgument("fps: Start time cannot be represented in internal time base");
        _inOff = MathUtil.RescaleQRnd((long)first, Rational.TimeBaseQ, In.TimeBase, _round | Rounding.PassMinMax);
        _outOff = MathUtil.RescaleQRnd((long)first, Rational.TimeBaseQ, o.TimeBase, _round | Rounding.PassMinMax);
        _next = _outOff;
    }

    private void Shift()
    {
        Graph.Recycle(_buf[0]!);
        (_buf[0], _buf[1]) = (_buf[1], null);
        _count--;
        _framesOut += _curOut;
        _curOut = 0;
    }

    private void Write()
    {
        while (_count == 2 || _status && _count == 1)
        {
            if (AllOutputsDone) return;
            var f0 = _buf[0]!;
            if (_next == FFConst.NoPts)
            {
                if (f0.Pts == FFConst.NoPts)
                {
                    Shift();
                    continue;
                }
                _next = f0.Pts;
            }
            bool eof = _status && _statusPts <= _next;
            bool firstDue = _framesOut == 0 && _curOut == 0 && !_lastTrimmed && f0.Pts == _next && _statusPts == _next;
            if (_count == 2 && _buf[1]!.Pts <= _next || eof && !firstDue)
            {
                Shift();
                continue;
            }
            var c = Clone(f0);
            // captions are not repeated with the frame
            _captions.Inject(c);
            c.Pts = _next++;
            c.Duration = 1;
            _curOut++;
            Send(0, c);
        }
    }

    protected override void OnFrame(int pad, Frame f)
    {
        _lastIn = f.Pts;
        f.Pts = _outOff + MathUtil.RescaleQRnd(f.Pts - _inOff, In.TimeBase, Out.TimeBase, _round | Rounding.PassMinMax);
        _captions.Extract(f);
        _buf[_count++] = f;
        Write();
    }

    protected override void OnEof(int pad, long pts)
    {
        _status = true;
        _lastTrimmed = _hasStart && _lastIn < _inOff && pts <= _inOff;
        _statusPts = MathUtil.RescaleQRnd(pts, In.TimeBase, Out.TimeBase, (_pass ? Rounding.Up : _round) | Rounding.PassMinMax);
        Write();
        SendEof(0, _next);
    }

    public override void Dispose()
    {
        _buf[0]?.Dispose();
        _buf[1]?.Dispose();
    }
}

public sealed class SetPtsFilter : Filter
{
    protected internal override bool MetadataOnly => true;
    private static readonly string[] s_vars = ["FRAME_RATE", "INTERLACED", "N", "NB_CONSUMED_SAMPLES", "NB_SAMPLES", "PREV_INPTS", "PREV_INT", "PREV_OUTPTS", "PREV_OUTT", "PTS",
        "SAMPLE_RATE", "STARTPTS", "STARTT", "T", "TB", "RTCTIME", "RTCSTART", "S", "SR", "FR", "T_CHANGE"];
    private readonly double[] _v = new double[s_vars.Length];
    private Expr _expr = null!;
    private bool _strip;

    public SetPtsFilter(MediaType t) => (InputTypes, OutputTypes) = ([t], [t]);

    protected internal override void Init()
    {
        _expr = Expr.Parse(Options.Str("expr"), s_vars);
        _strip = InputTypes[0] == MediaType.Video && Options.Bool("strip_fps");
        _v[5] = _v[6] = _v[7] = _v[8] = _v[11] = _v[12] = _v[20] = double.NaN;
    }

    protected override bool OnCommand(string cmd, string arg)
    {
        if (cmd != "expr") return false;
        _expr = Expr.Parse(arg, s_vars);
        _v[20] = double.NaN;
        return true;
    }

    private static double Now => (DateTime.UtcNow - DateTime.UnixEpoch).TotalMicroseconds;

    protected internal override void ConfigureInput(Link l)
    {
        _v[14] = l.TimeBase.ToDouble();
        _v[16] = Now;
        _v[10] = _v[18] = l.Type == MediaType.Audio ? l.SampleRate : double.NaN;
        _v[0] = _v[19] = l.FrameRate.Num != 0 && l.FrameRate.Den != 0 ? l.FrameRate.ToDouble() : double.NaN;
    }

    protected internal override void ConfigureOutput(Link l) { if (_strip) l.FrameRate = new(1, 0); }

    internal static double D(long ts) => ts == FFConst.NoPts ? double.NaN : ts;
    internal static double T(long ts, Rational tb) => ts == FFConst.NoPts ? double.NaN : ts * tb.ToDouble();
    internal static long ToTs(double d) => d >= long.MinValue && d < 9223372036854775808.0 ? (long)d : FFConst.NoPts;

    private double Eval(long pts, Frame? f)
    {
        var tb = In.TimeBase;
        if (double.IsNaN(_v[11]))
        {
            _v[11] = D(pts);
            _v[12] = T(pts, tb);
        }
        if (double.IsNaN(_v[20])) _v[20] = T(pts, tb);
        _v[9] = D(pts);
        _v[13] = T(pts, tb);
        _v[15] = Now;
        if (f is { IsVideo: true }) _v[1] = (f.Flags & FrameFlags.Interlaced) != 0 ? 1 : 0;
        else if (f is not null) _v[17] = _v[4] = f.SampleCount;
        return _expr.Eval(_v);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        long pts = f.Pts;
        f.Pts = ToTs(Eval(pts, f));
        if (_strip) f.Duration = 0;
        _v[2] += f.IsVideo ? 1 : f.SampleCount;
        _v[5] = D(pts);
        _v[6] = T(pts, In.TimeBase);
        _v[7] = D(f.Pts);
        _v[8] = T(f.Pts, In.TimeBase);
        if (!f.IsVideo) _v[3] += f.SampleCount;
        Send(0, f);
    }

    protected override void OnEof(int pad, long pts) => SendEof(0, ToTs(Eval(pts, null)));
}

public sealed class SetTbFilter : Filter
{
    protected internal override bool MetadataOnly => true;
    public SetTbFilter(MediaType t) => (InputTypes, OutputTypes) = ([t], [t]);

    protected internal override void ConfigureOutput(Link o)
    {
        var tb = Rational.FromDouble(Expr.Evaluate(Options.Str("expr"), ["AVTB", "intb", "sr"], [Rational.TimeBaseQ.ToDouble(), In.TimeBase.ToDouble(), In.SampleRate]), int.MaxValue);
        if (tb.Num <= 0 || tb.Den <= 0) throw SharpFFException.InvalidArgument($"settb: Invalid non-positive values for the timebase num:{tb.Num} or den:{tb.Den}.");
        o.TimeBase = tb;
    }

    protected override void OnFrame(int pad, Frame f)
    {
        if (In.TimeBase != Out.TimeBase) f.Pts = MathUtil.RescaleQ(f.Pts, In.TimeBase, Out.TimeBase);
        f.Duration = MathUtil.RescaleQ(f.Duration, In.TimeBase, Out.TimeBase);
        Send(0, f);
    }
}

public sealed class TrimFilter : Filter, ITrim
{
    public long DurationEndPts => _r.DurationEndPts;
    public Rational LimitTimeBase => In.TimeBase;
    public void SetEndPts(long pts) => _r.EndPts = pts;
    protected override bool OnCommand(string cmd, string arg) => _r.Command(Options, Name, cmd, arg);

    protected internal override bool MetadataOnly => true;
    private TrimRange _r;
    private long _startFrame, _endFrame, _n;

    protected internal override void Init()
    {
        _r = new(Options);
        _startFrame = Options.Long("start_frame", -1);
        _endFrame = Options.Long("end_frame", long.MaxValue);
    }

    protected internal override void ConfigureInput(Link l) => _r.Configure(Options, l.TimeBase);

    protected override void OnFrame(int pad, Frame f)
    {
        long pts = f.Pts;
        bool none = pts == FFConst.NoPts;
        long n = _n++;
        if ((_startFrame >= 0 || _r.StartPts != FFConst.NoPts) && !(_startFrame >= 0 && n >= _startFrame || _r.StartPts != FFConst.NoPts && !none && pts >= _r.StartPts))
        {
            Graph.Recycle(f);
            return;
        }
        if (_r.FirstPts == FFConst.NoPts && !none) _r.FirstPts = pts;
        if ((_endFrame != long.MaxValue || _r.EndPts != FFConst.NoPts || _r.Duration != 0) &&
            !(_endFrame != long.MaxValue && n < _endFrame || _r.EndPts != FFConst.NoPts && !none && pts < _r.EndPts || _r.Duration != 0 && !none && pts - _r.FirstPts < _r.Duration))
        {
            CloseInput(0);
            SendEof(0, pts);
            Graph.Recycle(f);
            return;
        }
        Send(0, f);
    }
}

/// <summary>The time limits of (a)trim, for callers that rebuild a graph and must keep the cutoff the first one chose.</summary>
public interface ITrim
{
    /// <summary>duration_end_pts in <see cref="LimitTimeBase"/>, or NoPts.</summary>
    long DurationEndPts { get; }
    Rational LimitTimeBase { get; }
    void SetEndPts(long pts);
}

internal struct TrimRange
{
    public long StartPts, EndPts, Duration, FirstPts = FFConst.NoPts;
    public readonly long DurationEndPts => Duration == 0 || FirstPts == FFConst.NoPts ? FFConst.NoPts : FirstPts + Duration;

    public TrimRange(FilterOptions o)
    {
        if (o.Has("duration_end_pts")) throw SharpFFException.InvalidArgument("trim: duration_end_pts can only be read");
        (StartPts, EndPts) = (o.Long("start_pts", FFConst.NoPts), o.Long("end_pts", FFConst.NoPts));
    }

    /// <summary>The only option that may change at run time.</summary>
    public bool Command(FilterOptions o, string name, string cmd, string arg)
    {
        if (cmd != "end_pts" || o.Bool("disable_commands")) return false;
        o.Set(name, cmd, arg);
        EndPts = o.Long(cmd, FFConst.NoPts);
        return true;
    }

    public void Configure(FilterOptions o, Rational tb)
    {
        long start = o.Duration("start", long.MaxValue), end = o.Duration("end", long.MaxValue), dur = o.Duration("duration", 0);
        if (start != long.MaxValue && MathUtil.RescaleQ(start, Rational.TimeBaseQ, tb) is var s && (StartPts == FFConst.NoPts || s < StartPts)) StartPts = s;
        if (end != long.MaxValue && MathUtil.RescaleQ(end, Rational.TimeBaseQ, tb) is var e && (EndPts == FFConst.NoPts || e > EndPts)) EndPts = e;
        if (dur != 0) Duration = MathUtil.RescaleQ(dur, Rational.TimeBaseQ, tb);
    }
}

public sealed class ATrimFilter : Filter, ITrim
{
    public long DurationEndPts => _r.DurationEndPts;
    public Rational LimitTimeBase => new(1, In.SampleRate);
    public void SetEndPts(long pts) => _r.EndPts = pts;
    protected override bool OnCommand(string cmd, string arg) => _r.Command(Options, Name, cmd, arg);

    protected internal override bool MetadataOnly => true;
    private TrimRange _r;
    private long _startSample, _endSample, _n, _next; // as in C, 0 when the first frame has no timestamp

    public ATrimFilter() => (InputTypes, OutputTypes) = ([MediaType.Audio], [MediaType.Audio]);

    protected internal override void Init()
    {
        _r = new(Options);
        _startSample = Options.Long("start_sample", -1);
        _endSample = Options.Long("end_sample", long.MaxValue);
    }

    protected internal override void ConfigureInput(Link l) => _r.Configure(Options, new(1, l.SampleRate));

    protected override void OnFrame(int pad, Frame f)
    {
        int count = f.SampleCount;
        long pts = f.Pts != FFConst.NoPts ? MathUtil.RescaleQ(f.Pts, In.TimeBase, new(1, In.SampleRate)) : _next;
        bool none = pts == FFConst.NoPts;
        _next = unchecked(pts + count);
        long start = 0, end = count, n = _n;
        _n += count;
        bool drop;
        if (_startSample >= 0 || _r.StartPts != FFConst.NoPts)
        {
            drop = true;
            start = count;
            if (_startSample >= 0 && n + count > _startSample)
            {
                drop = false;
                start = Math.Min(start, _startSample - n);
            }
            if (_r.StartPts != FFConst.NoPts && !none && pts + count > _r.StartPts)
            {
                drop = false;
                start = Math.Min(start, _r.StartPts - pts);
            }
            if (drop) { Graph.Recycle(f); return; }
        }
        if (_r.FirstPts == FFConst.NoPts) _r.FirstPts = unchecked(pts + start);
        if (_endSample != long.MaxValue || _r.EndPts != FFConst.NoPts || _r.Duration != 0)
        {
            drop = true;
            end = 0;
            if (_endSample != long.MaxValue && n < _endSample)
            {
                drop = false;
                end = Math.Max(end, _endSample - n);
            }
            if (_r.EndPts != FFConst.NoPts && !none && pts < _r.EndPts)
            {
                drop = false;
                end = Math.Max(end, _r.EndPts - pts);
            }
            if (_r.Duration != 0 && pts - _r.FirstPts < _r.Duration)
            {
                drop = false;
                end = Math.Max(end, _r.FirstPts + _r.Duration - pts);
            }
            if (drop)
            {
                CloseInput(0);
                SendEof(0, f.Pts);
                Graph.Recycle(f);
                return;
            }
        }
        start = Math.Max(0, start);
        end = Math.Min(count, end);
        if (start >= end || count == 0) { Graph.Recycle(f); return; }
        if (start != 0)
        {
            if (f.Pts != FFConst.NoPts) f.Pts += MathUtil.RescaleQ(start, new(1, f.SampleRate), In.TimeBase);
            int unit = f.SampleFormat.BytesPerSample * (f.SampleFormat.IsPlanar ? 1 : f.ChannelLayout.Channels);
            foreach (ref var p in f.Planes) p.Offset += (int)start * unit;
        }
        f.SampleCount = (int)(end - start);
        Send(0, f);
    }
}

public sealed class SelectFilter : Filter
{
    protected internal override bool MetadataOnly => true;
    private static readonly string[] s_vars =
    [
        "TB", "pts", "start_pts", "prev_pts", "prev_selected_pts", "t", "start_t", "prev_t", "prev_selected_t", "pict_type", "I", "P", "B", "S", "SI", "SP", "BI",
        "PICT_TYPE_I", "PICT_TYPE_P", "PICT_TYPE_B", "PICT_TYPE_S", "PICT_TYPE_SI", "PICT_TYPE_SP", "PICT_TYPE_BI", "interlace_type", "PROGRESSIVE", "TOPFIRST", "BOTTOMFIRST",
        "consumed_samples_n", "samples_n", "sample_rate", "n", "selected_n", "prev_selected_n", "key", "scene", "concatdec_select", "ih", "iw", "view",
    ];
    private readonly double[] _v = new double[s_vars.Length];
    private Expr _expr = null!;
    private bool _scene;
    private Frame? _prev;
    private double _prevMafd;

    public SelectFilter(MediaType t) => (InputTypes, OutputTypes) = ([t], [t]);

    protected internal override void Init()
    {
        string e = Options.Str("expr");
        _expr = Expr.Parse(e, s_vars);
        _scene = e.Contains("scene");
        if (_scene && InputTypes[0] == MediaType.Audio) throw SharpFFException.InvalidArgument("Scene detection is ignored in aselect filter");
        var o = new MediaType[Options.Int("outputs", 1)];
        Array.Fill(o, InputTypes[0]);
        OutputTypes = o;
    }

    protected internal override void QueryFormats()
    {
        if (!_scene) return;
        const PixFmtFlags bad = PixFmtFlags.Bitstream | PixFmtFlags.Palette | PixFmtFlags.Rgb | PixFmtFlags.Float | PixFmtFlags.Bayer;
        SetFormats([
            .. FormatLists.Of(PixelFormat.Rgb24, PixelFormat.Bgr24, PixelFormat.Rgba, PixelFormat.Abgr, PixelFormat.Bgra, PixelFormat.Rgb48le, PixelFormat.Rgb48be, PixelFormat.Bgr48le, PixelFormat.Bgr48be,
                PixelFormat.Rgba64le, PixelFormat.Rgba64be, PixelFormat.Bgra64le, PixelFormat.Bgra64be),
            .. FormatLists.Where(static d => (d.Flags & bad) == 0 && (d.NbComponents == 1 || d.Has(PixFmtFlags.Planar) && d.NbComponents >= 3) && d.Comp[0] is { Depth: >= 8 and <= 16, Plane: 0, Offset: 0, Shift: 0 } c &&
                c.Step == (c.Depth > 8 ? 2 : 1))]);
    }

    protected internal override void ConfigureInput(Link l)
    {
        Array.Fill(_v, double.NaN);
        _v[31] = _v[32] = 0;
        _v[0] = l.TimeBase.ToDouble();
        ReadOnlySpan<double> types = [1, 2, 3, 0, 5, 6, 7];
        types.CopyTo(_v.AsSpan(10));
        types.CopyTo(_v.AsSpan(17));
        _v[25] = 0;
        _v[26] = 1;
        _v[27] = 2;
        // VAR_S / VAR_PICT_TYPE_S are left at zero by the C code
        if (l.Type == MediaType.Audio) _v[30] = l.SampleRate;
        _v[36] = double.NaN;
    }

    private double SceneScore(Frame f)
    {
        double ret = 0;
        if (_prev is { } p && p.Width == f.Width && p.Height == f.Height)
        {
            var d = In.Desc;
            int depth = d.Comp[0].Depth;
            int planes = !d.Has(PixFmtFlags.Rgb) && d.Has(PixFmtFlags.Planar) && d.NbComponents >= 3 ? 1 : f.PlaneCount;
            ulong sad = 0, count = 0;
            for (int i = 0; i < planes; i++)
            {
                int line = d.LineSize(i, f.Width), h = d.PlaneHeight(i, f.Height);
                for (int y = 0; y < h; y++) sad += depth > 8 ? Sad16(p.Row(i, y, line), f.Row(i, y, line), d.Has(PixFmtFlags.BigEndian)) : Sad8(p.Row(i, y, line), f.Row(i, y, line));
                count += (ulong)(line >> (depth > 8 ? 1 : 0)) * (ulong)h;
            }
            double mafd = (double)sad / count / (1UL << (depth - 8)), diff = Math.Abs(mafd - _prevMafd);
            ret = Math.Clamp((float)(Math.Min(mafd, diff) / 100.0), 0f, 1f);
            _prevMafd = mafd;
            Graph.Recycle(p);
        }
        else _prev?.Dispose();
        _prev = Clone(f);
        return ret;
    }

    private static ulong Sad8(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        int i = 0;
        var sum = Vector256<ulong>.Zero;
        for (; i <= a.Length - 32; i += 32)
        {
            var (x, y) = (Vector256.Create(a.Slice(i, 32)), Vector256.Create(b.Slice(i, 32)));
            var df = Vector256.Max(x, y) - Vector256.Min(x, y);
            if (System.Runtime.Intrinsics.X86.Avx2.IsSupported) sum += System.Runtime.Intrinsics.X86.Avx2.SumAbsoluteDifferences(x, y).AsUInt64();
            else
            {
                var (l, h) = Vector256.Widen(df);
                var (q, r) = Vector256.Widen(l + h);
                var (s, t) = Vector256.Widen(q + r);
                sum += s + t;
            }
        }
        ulong total = Vector256.Sum(sum);
        for (; i < a.Length; i++) total += (ulong)Math.Abs(a[i] - b[i]);
        return total;
    }

    private static ulong Sad16(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, bool be)
    {
        ulong total = 0;
        for (int i = 0; i + 1 < a.Length; i += 2)
        {
            int x = be ? a[i] << 8 | a[i + 1] : a[i] | a[i + 1] << 8, y = be ? b[i] << 8 | b[i + 1] : b[i] | b[i + 1] << 8;
            total += (ulong)Math.Abs(x - y);
        }
        return total;
    }

    private static double Concat(Frame f, long pts)
    {
        if (f.Metadata is not { } m || !m.TryGetValue("lavf.concatdec.start_time", out var s)) return double.NaN;
        if (pts < long.Parse(s, CultureInfo.InvariantCulture)) return 0;
        return !m.TryGetValue("lavf.concatdec.duration", out var d) || pts < long.Parse(s, CultureInfo.InvariantCulture) + long.Parse(d, CultureInfo.InvariantCulture) ? -1 : 0;
    }

    protected override void OnFrame(int pad, Frame f)
    {
        var l = In;
        double pts = SetPtsFilter.D(f.Pts), t = pts * l.TimeBase.ToDouble();
        if (double.IsNaN(_v[2])) _v[2] = pts;
        if (double.IsNaN(_v[6])) _v[6] = t;
        _v[31] = l.FrameCount;
        _v[1] = pts;
        _v[5] = t;
        _v[34] = f.IsKey ? 1 : 0;
        _v[36] = Concat(f, Rescale(f.Pts, l.TimeBase, Rational.TimeBaseQ));
        if (!f.IsVideo) _v[29] = f.SampleCount;
        else
        {
            _v[37] = f.Height;
            _v[38] = f.Width;
            _v[24] = (f.Flags & FrameFlags.Interlaced) == 0 ? 0 : (f.Flags & FrameFlags.TopFieldFirst) != 0 ? 1 : 2;
            _v[9] = (int)f.PictureType;
            _v[39] = f.SideData?.Find(static d => d.Type == 29)?.Data is { Length: >= 4 } id ? BinaryPrimitives.ReadInt32LittleEndian(id) : double.NaN; // AV_FRAME_DATA_VIEW_ID
            if (_scene)
            {
                _v[35] = SceneScore(f);
                (f.Metadata ??= [])["lavfi.scene_score"] = _v[35].ToString("F6", CultureInfo.InvariantCulture);
            }
        }
        double res = _expr.Eval(_v);
        int o = res == 0 ? -1 : double.IsNaN(res) || res < 0 ? 0 : Math.Min((int)Math.Ceiling(Math.Min(res, Outputs.Length)) - 1, Outputs.Length - 1);
        if (res != 0)
        {
            _v[33] = _v[31];
            _v[4] = pts;
            _v[8] = t;
            _v[32]++;
            if (!f.IsVideo) _v[28] += f.SampleCount;
        }
        _v[3] = pts;
        _v[7] = t;
        if (o < 0) Graph.Recycle(f);
        else Send(o, f);
    }

    public override void Dispose() => _prev?.Dispose();
}
