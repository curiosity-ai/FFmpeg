// Port of libavfilter/vf_framepack.c and vf_stereo3d.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using FFmpeg.Util;

namespace FFmpeg.Filter;

public sealed class FramePackFilter : QueueFilter
{
    private readonly Frame?[] _views = new Frame?[2];
    private int _format;

    protected internal override void Init()
    {
        SetInputs(2);
        _format = Options.I("format");
    }

    protected internal override void ConfigureOutput(Link o)
    {
        Link l = In, r = Inputs[1]!;
        if (l.Width != r.Width || l.Height != r.Height) throw FFmpegException.InvalidData("Left and right sizes differ");
        if (l.TimeBase != r.TimeBase) throw FFmpegException.InvalidData("Left and right time bases differ");
        if (l.FrameRate != r.FrameRate) throw FFmpegException.InvalidData("Left and right framerates differ");
        (o.Width, o.Height, o.TimeBase, o.FrameRate) = (l.Width, l.Height, l.TimeBase, l.FrameRate);
        switch (_format)
        {
            case 3:
                o.TimeBase = new(l.TimeBase.Num, l.TimeBase.Den * 2);
                o.FrameRate = new(l.FrameRate.Num * 2, l.FrameRate.Den);
                break;
            case 1 or 7: o.Width *= 2; break;
            case 2 or 6: o.Height *= 2; break;
            default: throw FFmpegException.InvalidData("Unknown frame packing format");
        }
    }

    protected override bool Wants(int pad) => _views[pad] == null && !HasFrame(pad);

    protected override bool Step()
    {
        for (int i = 0; i < 2; i++) if (_views[i] == null && HasFrame(i)) _views[i] = Take(i);
        if (_views[0] is { } l && _views[1] is { } r)
        {
            (_views[0], _views[1]) = (null, null);
            Pack(l, r);
            return true;
        }
        for (int i = 0; i < 2; i++)
            if (Ended(i)) SendEof(0, Rescale(EndPts(i), Inputs[i]!.TimeBase, Out.TimeBase));
        return false;
    }

    /// <summary>AVStereo3D side data.</summary>
    private void Mark(Frame f, int view)
    {
        var d = new byte[36];
        (d[0], d[8]) = ((byte)_format, (byte)view);
        // "unknown" rationals are 0/1
        (d[24], d[32]) = (1, 1);
        f.SideData ??= [];
        f.SideData.RemoveAll(static s => s.Type == 2);
        f.SideData.Add(new(2, d));
    }

    private void Pack(Frame l, Frame r)
    {
        if (_format == 3)
        {
            long pts = l.Pts, step = MathUtil.RescaleQ(1, new(Out.FrameRate.Den, Out.FrameRate.Num), Out.TimeBase);
            for (int i = 0; i < 2; i++)
            {
                var f = i == 0 ? l : r;
                if (pts != FFConst.NoPts) (f.Pts, f.Duration) = (i == 0 ? pts * 2 : pts * 2 + step, step);
                Mark(f, i + 1);
                Send(0, f);
            }
            return;
        }
        var o = NewVideo(Out);
        int bytes = Depth > 8 ? 2 : 1;
        for (int i = 0; i < 2; i++)
        {
            var s = i == 0 ? l : r;
            for (int p = 0; p < In.Desc.PlaneCount && _format != 7; p++)
            {
                int n = PlaneW(p) * bytes, h = PlaneH(p), stride = o.Stride(p), at, step = stride;
                if (_format == 1) at = i * (p is 1 or 2 ? bytes * In.Width >> In.Desc.Log2ChromaW : In.Width * bytes);
                else if (_format == 2) at = i * stride * (p is 1 or 2 ? In.Height >> In.Desc.Log2ChromaH : In.Height);
                else (at, step) = (i * stride, 2 * stride);
                var d = o.Data(p);
                for (int y = 0; y < h; y++) s.Row(p, y, n).CopyTo(d[(at + y * step)..]);
            }
        }
        if (_format == 7)
        {
            int length = In.Width, lines = In.Height;
            bool sub = In.Desc.Log2ChromaW != 0 || In.Desc.Log2ChromaH != 0;
            for (int p = 0; p < In.Desc.PlaneCount; p++)
            {
                // the size is not set back for the alpha plane
                if (p is 1 or 2) (length, lines) = (PlaneW(p), PlaneH(p));
                for (int y = 0; y < lines; y++)
                    if (bytes == 1) Interleave<U8>(l.Row(p, y, length), r.Row(p, y, length), o.Row(p, y, 2 * length), length, sub && p is 1 or 2);
                    else Interleave<U16>(l.Row(p, y, 2 * length), r.Row(p, y, 2 * length), o.Row(p, y, 4 * length), length, sub && p is 1 or 2);
            }
        }
        o.CopyProps(l);
        Mark(o, 0);
        Graph.Recycle(l);
        Graph.Recycle(r);
        Send(0, o);
    }

    private static void Interleave<T>(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, Span<byte> d, int n, bool mean) where T : struct, IPix
    {
        for (int x = 0; x < n; x++)
        {
            int u = T.Get(a, x), v = T.Get(b, x);
            if (mean) u = v = (u + v) / 2;
            T.Put(d, 2 * x, u);
            T.Put(d, 2 * x + 1, v);
        }
    }

    public override void Dispose()
    {
        base.Dispose();
        foreach (var f in _views) f?.Dispose();
    }
}

public sealed class Stereo3DFilter : VideoFilter
{
    protected override bool NeedsTopDown => true;

    private const int MonoL = 14, MonoR = 15, RowsLR = 16, RowsRL = 17, SbsLR = 18, SbsRL = 19, Sbs2LR = 20, Sbs2RL = 21, AbLR = 22, AbRL = 23, Ab2LR = 24, Ab2RL = 25, AltLR = 26, AltRL = 27, CheckLR = 28, CheckRL = 29, ColsLR = 30, ColsRL = 31, Hdmi = 32;

    private struct Component { public int Format, Width, Height, OffLeft, OffRight, OffLStep, OffRStep, RowLeft, RowRight, RowStep; }

    /// <summary>Per anaglyph type and output channel: factors of the left and right samples.</summary>
    private static ReadOnlySpan<int> Coefficients =>
    [
        19595, 38470, 7471, 0, 0, 0,  0, 0, 0, 19595, 38470, 7471,  0, 0, 0, 19595, 38470, 7471,
        19595, 38470, 7471, 0, 0, 0,  0, 0, 0, 0, 65536, 0,  0, 0, 0, 0, 0, 65536,
        65536, 0, 0, 0, 0, 0,  0, 0, 0, 0, 65536, 0,  0, 0, 0, 0, 0, 65536,
        29884, 32768, 11534, -2818, -5767, -131,  -2621, -2490, -1049, 24773, 48103, -1180,  -983, -1376, -328, -4719, -7406, 80347,
        0, 0, 0, 19595, 38470, 7471,  19595, 38470, 7471, 0, 0, 0,  0, 0, 0, 19595, 38470, 7471,
        0, 0, 0, 65536, 0, 0,  19595, 38470, 7471, 0, 0, 0,  0, 0, 0, 0, 0, 65536,
        0, 0, 0, 65536, 0, 0,  0, 65536, 0, 0, 0, 0,  0, 0, 0, 0, 0, 65536,
        -4063, -10354, -2556, 34669, 46203, 1573,  18612, 43778, 9372, -1049, -983, -4260,  -983, -1769, 1376, 590, 4915, 61407,
        0, 0, 0, 19595, 38470, 7471,  0, 0, 0, 19595, 38470, 7471,  19595, 38470, 7471, 0, 0, 0,
        0, 0, 0, 65536, 0, 0,  0, 0, 0, 0, 65536, 0,  19595, 38470, 7471, 0, 0, 0,
        0, 0, 0, 65536, 0, 0,  0, 0, 0, 0, 65536, 0,  0, 0, 65536, 0, 0, 0,
        69599, -13435, 19595, -1048, -8061, -1114,  -1704, 59507, 4456, 393, 4063, -1114,  -2490, -11338, 1442, 6160, 12124, 59703,
        19595, 38470, 7471, 0, 0, 0,  0, 0, 0, 0, 0, 0,  0, 0, 0, 19595, 38470, 7471,
        19595, 38470, 7471, 0, 0, 0,  0, 0, 0, 19595, 38470, 7471,  0, 0, 0, 0, 0, 0,
    ];

    private Component _in, _out;
    private int _width, _height, _blanks, _planes;
    private Rational _aspect;
    private readonly int[] _step = new int[4], _bytes = new int[4], _rows = new int[4], _lOff = new int[4], _rOff = new int[4], _dl = new int[4], _dr = new int[4], _matrix = new int[18];
    private Frame? _prev;
    private byte[] _left = [], _right = [];

    protected internal override void Init() => (_in.Format, _out.Format) = (Options.I("in"), Options.I("out"));
    protected internal override void QueryFormats() => SetFormats(List(_out.Format < MonoL ? "stereo3d.anaglyph_pix_fmts" : "stereo3d.other_pix_fmts"));

    private static bool IsAlternating(int f) => f is AltLR or AltRL;
    private static bool IsCols(int f) => f is ColsLR or ColsRL;
    private static bool IsPlain(int f) => f is >= RowsLR and <= Ab2RL;

    protected internal override void ConfigureOutput(Link o)
    {
        int w = In.Width, h = In.Height, inf = _in.Format, outf = _out.Format;
        var d = In.Desc;
        var (fps, tb) = (In.FrameRate, In.TimeBase);
        _aspect = In.Sar;
        if (IsCols(inf) || inf is >= SbsLR and <= Sbs2RL)
        {
            if ((w & 1) != 0) throw FFmpegException.InvalidData("width must be even");
            if ((MathUtil.CeilRShift(w, d.Log2ChromaW) & 1) != 0) throw FFmpegException.InvalidData("chroma width must be even");
        }
        else if (inf is RowsLR or RowsRL or >= AbLR and <= Ab2RL)
        {
            if ((h & 1) != 0) throw FFmpegException.InvalidData("height must be even");
            if ((MathUtil.CeilRShift(h, d.Log2ChromaH) & 1) != 0) throw FFmpegException.InvalidData("chroma height must be even");
        }
        (_width, _height) = (w, h);
        _in = new() { Format = inf, Width = w, Height = h, RowStep = 1 };
        switch (inf)
        {
            case SbsLR or Sbs2LR or SbsRL or Sbs2RL:
                if (inf >= Sbs2LR) _aspect = new(_aspect.Num * 2, _aspect.Den);
                _width = w / 2;
                if ((inf & 1) == 0) _in.OffRight = _width;
                else _in.OffLeft = _width;
                break;
            case AbLR or Ab2LR or AbRL or Ab2RL:
                if (inf >= Ab2LR) _aspect = new(_aspect.Num, _aspect.Den * 2);
                _height = h / 2;
                if ((inf & 1) == 0) _in.RowRight = _height;
                else _in.RowLeft = _height;
                break;
            case AltLR or AltRL: (fps, tb) = (new(fps.Num, fps.Den * 2), new(tb.Num * 2, tb.Den)); break;
            case ColsLR or ColsRL: _width = w / 2; break;
            case RowsLR or RowsRL:
                _in.RowStep = 2;
                if (inf == RowsRL) _in.OffLStep = 1;
                else _in.OffRStep = 1;
                if (outf is not (CheckLR or CheckRL)) _height = h / 2;
                break;
            default: throw Invalid($"input format {inf} is not supported");
        }
        _out = new() { Format = outf, Width = _width, Height = _height, RowStep = 1 };
        switch (outf)
        {
            case < MonoL:
                Span<int> map = stackalloc int[4];
                FilterUtil.RgbaMap(o.Desc, map);
                for (int i = 0; i < 3; i++) Coefficients.Slice(outf * 18 + i * 6, 6).CopyTo(_matrix.AsSpan(map[i] * 6));
                break;
            case SbsLR or Sbs2LR or SbsRL or Sbs2RL:
                if (outf >= Sbs2LR) _aspect = new(_aspect.Num, _aspect.Den * 2);
                _out.Width = _width * 2;
                if ((outf & 1) == 0) _out.OffRight = _width;
                else _out.OffLeft = _width;
                break;
            case AbLR or Ab2LR or AbRL or Ab2RL:
                if (outf >= Ab2LR) _aspect = new(_aspect.Num * 2, _aspect.Den);
                _out.Height = _height * 2;
                if ((outf & 1) == 0) _out.RowRight = _height;
                else _out.RowLeft = _height;
                break;
            case Hdmi:
                if (_height is not (720 or 1080)) throw Invalid("Only 720 and 1080 height supported");
                _blanks = _height / 24;
                _out.Height = _height * 2 + _blanks;
                _out.RowRight = _height + _blanks;
                break;
            case RowsLR or RowsRL:
                _in.RowStep = 1 + (inf == (outf ^ 1) ? 1 : 0);
                _out.RowStep = 2;
                _out.Height = _height * 2;
                if (outf == RowsLR) _out.OffRStep = 1;
                else _out.OffLStep = 1;
                break;
            case MonoR:
                if (inf != ColsLR) (_in.OffLeft, _in.RowLeft) = (_in.OffRight, _in.RowRight);
                if (inf == RowsLR) (_in.OffLStep, _in.OffRStep) = (_in.OffRStep, _in.OffLStep);
                break;
            case MonoL:
                if (inf == RowsRL) (_in.OffLStep, _in.OffRStep) = (_in.OffRStep, _in.OffLStep);
                break;
            case AltLR or AltRL: (fps, tb) = (new(fps.Num * 2, fps.Den), new(tb.Num, tb.Den * 2)); break;
            case CheckLR or CheckRL or ColsLR or ColsRL: _out.Width = _width * 2; break;
            default: throw Invalid($"output format {outf} is not supported");
        }
        if (_out.Height == 2 * _height && (MathUtil.CeilRShift(_out.Height, d.Log2ChromaH) & 1) != 0) throw FFmpegException.InvalidData("output chroma height must be even");
        if (IsCols(inf) && (inf & 1) != (outf & 1))
        {
            (_in.RowLeft, _in.RowRight, _in.OffLStep, _in.OffRStep, _in.OffLeft, _in.OffRight) = (_in.RowRight, _in.RowLeft, _in.OffRStep, _in.OffLStep, _in.OffRight, _in.OffLeft);
            (_out.RowLeft, _out.RowRight, _out.OffLStep, _out.OffRStep, _out.OffLeft, _out.OffRight) = (_out.RowRight, _out.RowLeft, _out.OffRStep, _out.OffLStep, _out.OffRight, _out.OffLeft);
        }
        (o.Width, o.Height, o.FrameRate, o.TimeBase, o.Sar) = (_out.Width, _out.Height, fps, tb, _aspect);
        _planes = d.PlaneCount;
        for (int c = 0; c < d.NbComponents; c++) _step[d.Comp[c].Plane] = Math.Max(_step[d.Comp[c].Plane], d.Comp[c].Step);
        for (int p = 0; p < _planes; p++) (_bytes[p], _rows[p]) = (d.LineSize(p, _width), p is 1 or 2 ? MathUtil.CeilRShift(_height, d.Log2ChromaH) : _height);
        if (outf < MonoL && IsCols(inf)) (_left, _right) = (new byte[3 * _width], new byte[3 * _width]);
    }

    private void Offsets(int[] o, int p, Frame f, int row, int offStep, int off)
    {
        int hsub = p is 1 or 2 ? In.Desc.Log2ChromaW : 0, vsub = p is 1 or 2 ? In.Desc.Log2ChromaH : 0;
        o[p] = (MathUtil.CeilRShift(row, vsub) + offStep) * f.Stride(p) + MathUtil.CeilRShift(off * _step[p], hsub);
    }

    /// <summary>Copies a view between places of two frames.</summary>
    private void CopyView(Frame s, int from, int stepIn, Frame d, int to, int stepOut, int p)
    {
        ReadOnlySpan<byte> a = s.Data(p);
        var b = d.Data(p);
        int si = s.Stride(p) * stepIn, so = d.Stride(p) * stepOut, n = _bytes[p];
        for (int y = 0; y < _rows[p]; y++) a.Slice(from + y * si, n).CopyTo(b[(to + y * so)..]);
    }

    private static void EverySecond(ReadOnlySpan<byte> s, Span<byte> d, int step)
    {
        for (int x = 0; x < d.Length; x += step)
            for (int k = 0; k < step; k++) d[x + k] = s[2 * x + k];
    }

    private void ColsToAny(Frame s, Frame d, int to, int p, int second)
    {
        var b = d.Data(p);
        for (int y = 0; y < _rows[p]; y++)
            EverySecond(s.Data(p)[(y * s.Stride(p) + second * _step[p])..], b.Slice(to + y * d.Stride(p) * _out.RowStep, _bytes[p]), _step[p]);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        int inf = _in.Format, outf = _out.Format;
        if (inf == outf) { Send(0, f); return; }
        if (_prev == null && (IsAlternating(outf) || IsAlternating(inf))) { _prev = f; return; }
        Frame il = f, ir = f, ol, or;
        if (IsAlternating(inf)) (il, ir) = inf == AltLR ? (_prev!, f) : (f, _prev!);
        if (IsAlternating(outf) && IsPlain(inf))
        {
            il = ir = _prev!;
            (ol, or) = (NewLike(il), NewLike(il));
        }
        else if (IsAlternating(inf) && outf is MonoL or MonoR)
        {
            var (keep, drop) = (outf == MonoL) == (inf == AltLR) ? (_prev!, f) : (f, _prev!);
            keep.Pts /= 2;
            _prev = null;
            Graph.Recycle(drop);
            Send(0, keep);
            return;
        }
        else if (IsAlternating(inf) && IsAlternating(outf))
        {
            var p = _prev!;
            _prev = null;
            (p.Pts, f.Pts) = (f.Pts, p.Pts);
            Send(0, f);
            Send(0, p);
            return;
        }
        else
        {
            ol = or = NewLike(f);
            if (IsAlternating(outf))
            {
                or = NewVideo(Out);
                or.CopyProps(_prev!);
            }
        }
        for (int p = 0; p < _planes; p++)
        {
            Offsets(_lOff, p, il, _in.RowLeft, _in.OffLStep, _in.OffLeft);
            Offsets(_rOff, p, ir, _in.RowRight, _in.OffRStep, _in.OffRight);
            Offsets(_dl, p, ol, _out.RowLeft, _out.OffLStep, _out.OffLeft);
            Offsets(_dr, p, or, _out.RowRight, _out.OffRStep, _out.OffRight);
        }
        Render(il, ir, ol, or);
        if (or != ol)
        {
            if (outf == AltLR) (ol, or) = (or, ol);
            or.Pts = _prev!.Pts * 2;
            ol.Pts = _prev.Pts + f.Pts;
            Send(0, or);
            Graph.Recycle(_prev);
            _prev = f;
        }
        else
        {
            if (IsAlternating(inf)) ol.Pts = _prev!.Pts / 2;
            if (_prev != null) Graph.Recycle(_prev);
            _prev = null;
            Graph.Recycle(f);
        }
        ol.SampleAspectRatio = _aspect;
        Send(0, ol);
    }

    private void Render(Frame il, Frame ir, Frame ol, Frame or)
    {
        int inf = _in.Format, outf = _out.Format;
        for (int p = 0; p < _planes; p++)
            switch (outf)
            {
                case < MonoL: Anaglyph(il, ir, ol); break;
                case AltLR or AltRL when IsPlain(inf):
                {
                    int rows = inf is RowsLR or RowsRL ? 2 : 1;
                    CopyView(il, _lOff[p], rows, ol, 0, 1, p);
                    CopyView(ir, _rOff[p], rows, or, 0, 1, p);
                    break;
                }
                case MonoL or MonoR:
                    if (IsCols(inf)) ColsToAny(ir, ol, _dr[p], p, (inf & 1) != (outf & 1) ? 1 : 0);
                    else CopyView(outf == MonoL ? il : ir, _lOff[p], inf is RowsLR or RowsRL ? 2 : _in.RowStep, ol, 0, 1, p);
                    break;
                case CheckLR or CheckRL or ColsLR or ColsRL: Mix(il, ir, ol, p); break;
                default:
                    if (outf == Hdmi)
                    {
                        int vsub = p is 1 or 2 ? In.Desc.Log2ChromaH : 0, h = _height >> vsub, b = MathUtil.CeilRShift(_blanks, vsub);
                        for (int y = h; y < h + b; y++) ol.Row(p, y, _bytes[p]).Clear();
                    }
                    if (IsCols(inf))
                    {
                        int d = (inf & 1) != (outf & 1) ? 1 : 0;
                        ColsToAny(il, ol, _dl[p], p, d);
                        ColsToAny(ir, or, _dr[p], p, 1 - d);
                    }
                    else
                    {
                        CopyView(il, _lOff[p], _in.RowStep, ol, _dl[p], _out.RowStep, p);
                        CopyView(ir, _rOff[p], _in.RowStep, or, _dr[p], _out.RowStep, p);
                    }
                    break;
            }
    }

    /// <summary>Checkerboards and interleaved columns.</summary>
    private void Mix(Frame il, Frame ir, Frame o, int p)
    {
        int inf = _in.Format, outf = _out.Format, step = _step[p], n = _bytes[p];
        bool cols = IsCols(inf), check = outf is CheckLR or CheckRL, other = (inf & 1) != (outf & 1);
        int skip = cols ? 2 : 1;
        for (int y = 0; y < _rows[p]; y++)
        {
            int row = check ? y / _in.RowStep * _in.RowStep : y * _in.RowStep;
            int d1 = check ? cols && other ? 1 : 0 : cols ? 1 : 0, d2 = check && cols ? 1 - d1 : 0;
            ReadOnlySpan<byte> l = il.Data(p)[(il.Stride(p) * row + _lOff[p] + d1 * step)..], r = ir.Data(p)[(ir.Stride(p) * row + _rOff[p] + d2 * step)..];
            if (check ? outf == CheckRL && !cols : outf == ColsLR)
            {
                var t = l;
                l = r;
                r = t;
            }
            // the first pixel of a pair comes from the left view in even rows of a checkerboard, and from the right one for columns
            if (!check || (y & 1) != 0)
            {
                var t = l;
                l = r;
                r = t;
            }
            var d = o.Row(p, y, 2 * n);
            switch (step)
            {
                case 1: Pairs(l, r, d, n, 1, skip); break;
                default: Pairs(l, r, d, n, step, skip); break;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Pairs(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, Span<byte> d, int n, int step, int skip)
    {
        for (int x = 0; x < n; x += step)
            for (int k = 0; k < step; k++)
            {
                d[2 * x + k] = a[x * skip + k];
                d[2 * x + step + k] = b[x * skip + k];
            }
    }

    private void Anaglyph(Frame il, Frame ir, Frame o)
    {
        int w = _out.Width, d = _in.Format & 1;
        for (int y = 0; y < _out.Height; y++)
        {
            ReadOnlySpan<byte> l = il.Data(0)[(_lOff[0] + il.Stride(0) * _in.RowStep * y)..], r = ir.Data(0)[(_rOff[0] + ir.Stride(0) * _in.RowStep * y)..];
            if (IsCols(_in.Format))
            {
                EverySecond(l[(3 * d)..], _left, 3);
                EverySecond(r[(3 * (1 - d))..], _right, 3);
                l = _left;
                r = _right;
            }
            Anaglyph(l[..(3 * w)], r[..(3 * w)], o.Row(0, y, 3 * w), _matrix);
        }
    }

    private static void Anaglyph(ReadOnlySpan<byte> l, ReadOnlySpan<byte> r, Span<byte> d, ReadOnlySpan<int> m)
    {
        int x = 0;
        if (Vector256.IsHardwareAccelerated)
        {
            Vector256<int> m0 = Vector256.Create(m[0]), m1 = Vector256.Create(m[1]), m2 = Vector256.Create(m[2]), m3 = Vector256.Create(m[3]), m4 = Vector256.Create(m[4]), m5 = Vector256.Create(m[5]);
            Vector256<int> n0 = Vector256.Create(m[6]), n1 = Vector256.Create(m[7]), n2 = Vector256.Create(m[8]), n3 = Vector256.Create(m[9]), n4 = Vector256.Create(m[10]), n5 = Vector256.Create(m[11]);
            Vector256<int> k0 = Vector256.Create(m[12]), k1 = Vector256.Create(m[13]), k2 = Vector256.Create(m[14]), k3 = Vector256.Create(m[15]), k4 = Vector256.Create(m[16]), k5 = Vector256.Create(m[17]);
            var mask = Vector256.Create(255);
            var max = Vector256.Create(255);
            for (; x <= d.Length - 32; x += 24)
            {
                // pixels as 32-bit values
                Vector256<int> a = Spread(l, x), b = Spread(r, x);
                Vector256<int> l0 = a & mask, l1 = a >> 8 & mask, l2 = a >> 16, r0 = b & mask, r1 = b >> 8 & mask, r2 = b >> 16;
                var u = Vector256.Clamp(l0 * m0 + r0 * m3 + (l1 * m1 + r1 * m4) + (l2 * m2 + r2 * m5) >> 16, Vector256<int>.Zero, max);
                var v = Vector256.Clamp(l0 * n0 + r0 * n3 + (l1 * n1 + r1 * n4) + (l2 * n2 + r2 * n5) >> 16, Vector256<int>.Zero, max);
                var w = Vector256.Clamp(l0 * k0 + r0 * k3 + (l1 * k1 + r1 * k4) + (l2 * k2 + r2 * k5) >> 16, Vector256<int>.Zero, max);
                var q = (u | v << 8 | w << 16).AsByte();
                var pack = Vector128.Create((byte)0, 1, 2, 4, 5, 6, 8, 9, 10, 12, 13, 14, 255, 255, 255, 255);
                Vector128.Shuffle(q.GetLower(), pack).CopyTo(d[x..]);
                Vector128.Shuffle(q.GetUpper(), pack).CopyTo(d[(x + 12)..]);
            }
        }
        for (; x + 2 < d.Length; x += 3)
            for (int k = 0; k < 3; k++)
                d[x + k] = (byte)Math.Clamp((m[6 * k] * l[x] + m[6 * k + 3] * r[x] + m[6 * k + 1] * l[x + 1] + m[6 * k + 4] * r[x + 1] + m[6 * k + 2] * l[x + 2] + m[6 * k + 5] * r[x + 2]) >> 16, 0, 255);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Spread(ReadOnlySpan<byte> s, int x)
    {
        var m = Vector128.Create((byte)0, 1, 2, 255, 3, 4, 5, 255, 6, 7, 8, 255, 9, 10, 11, 255);
        return Vector256.Create(Vector128.Shuffle(Vector128.Create(s.Slice(x, 16)), m), Vector128.Shuffle(Vector128.Create(s.Slice(x + 12, 16)), m)).AsInt32();
    }

    public override void Dispose() => _prev?.Dispose();
}
