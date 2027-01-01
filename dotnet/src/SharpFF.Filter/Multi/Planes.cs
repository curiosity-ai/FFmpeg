// Port of libavfilter/vf_extractplanes.c, vf_mergeplanes.c, vf_alphamerge.c, vf_premultiply.c, vf_shuffleplanes.c and vf_swapuv.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Util;
using static SharpFF.Util.PixelFormat;

namespace SharpFF.Filter;

public static partial class FilterRegistry
{
    static partial void RegisterMulti()
    {
        Add("extractplanes", static () => new ExtractPlanesFilter());
        Add("alphaextract", static () => new ExtractPlanesFilter());
        Add("mergeplanes", static () => new MergePlanesFilter());
        Add("alphamerge", static () => new AlphaMergeFilter());
        Add("premultiply", static () => new PremultiplyFilter());
        Add("unpremultiply", static () => new PremultiplyFilter());
        Add("premultiply_dynamic", static () => new PremultiplyFilter());
        Add("shuffleplanes", static () => new ShufflePlanesFilter());
        Add("swapuv", static () => new SwapUvFilter());
        Add("hstack", static () => new StackFilter());
        Add("vstack", static () => new StackFilter());
        Add("xstack", static () => new StackFilter());
        Add("setdar", static () => new AspectFilter(true));
        Add("setsar", static () => new AspectFilter(false));
        Add("setparams", static () => new SetParamsFilter());
        Add("setrange", static () => new SetParamsFilter());
        Add("setfield", static () => new SetParamsFilter());
        Add("negate", static () => new NegateFilter());
        Add("fillborders", static () => new FillBordersFilter());
        RegisterMultiMore();
    }

    static partial void RegisterMultiMore();
}

/// <summary>extractplanes and alphaextract.</summary>
public sealed class ExtractPlanesFilter : VideoFilter
{
    private readonly int[] _comp = new int[4];

    protected internal override void Init()
    {
        int want = Name == "alphaextract" ? 8 : Options.I("planes");
        int planes = want & 15 | want >> 4, n = 0;
        for (int i = 0; i < 4; i++) if ((planes >> i & 1) != 0) _comp[n++] = i;
        OutputTypes = new MediaType[n];
        Array.Fill(OutputTypes, MediaType.Video);
        _want = want;
    }

    private int _want;

    /// <summary>The output depth follows the input: all candidates must have the same.</summary>
    protected internal override bool FormatsReady => In.Out.Formats?.Items is { Count: > 0 } l && l.TrueForAll(x => (Key(x)) == Key(l[0]));
    private static (int, bool) Key(int f) => PixelFormats.Get((PixelFormat)f) is var d ? (d.Comp[0].Depth, d.Has(PixFmtFlags.BigEndian)) : default;

    protected internal override void QueryFormats()
    {
        var (depth, be) = Key(In.Out.Formats!.Items![0]);
        string e = be ? "be" : "le";
        In.In.Formats = ValueSet<int>.Of(List("extractplanes.in_pixfmts_" + e));
        int[] o = List("extractplanes." + depth switch { 8 => "out8_pixfmts", 9 or 10 or 12 or 14 or 16 => $"out{depth}{e}_pixfmts", _ => be && depth == 32 ? "out32be_pixfmts" : "out32le_pixfmts" });
        In.In.AlphaModes = ValueSet<int>.Of(2);
        foreach (var l in Outputs) l!.Out.Formats = ValueSet<int>.Of(o);
    }

    protected internal override void ConfigureInput(Link l)
    {
        var d = l.Desc;
        int avail = (d.Has(PixFmtFlags.Rgb) ? 7 : 16 | (d.NbComponents > 2 ? 96 : 0)) | (d.Has(PixFmtFlags.Alpha) ? 8 : 0);
        if ((_want & ~avail) != 0) throw Invalid("Requested planes not available.");
    }

    protected internal override void ConfigureOutput(Link o)
    {
        // C compares the requested component before it is mapped to a plane
        if (_comp[o.SrcPad] is 1 or 2) (o.Width, o.Height) = (MathUtil.CeilRShift(In.Width, In.Desc.Log2ChromaW), MathUtil.CeilRShift(In.Height, In.Desc.Log2ChromaH));
    }

    protected override void OnFrame(int pad, Frame f)
    {
        var d = In.Desc;
        for (int i = 0; i < Outputs.Length; i++)
        {
            var l = Outputs[i]!;
            if (l.Eof || l.Closed) continue;
            var o = NewVideo(l);
            o.CopyProps(f);
            var c = d.Comp[_comp[i] == 3 ? d.Comp.Length - 1 : _comp[i]];
            // for RGB the plane or byte number, not the component, decides about full range
            if ((!d.Has(PixFmtFlags.Rgb) ? _comp[i] : d.Has(PixFmtFlags.Planar) ? c.Plane : c.Offset / (c.Depth >> 3)) == 3) o.ColorRange = ColorRange.Jpeg;
            int size = (c.Depth + 7) / 8, w = l.Width;
            for (int y = 0; y < l.Height; y++)
            {
                var t = o.Row(0, y, w * size);
                if (c.Step == size) { f.Row(c.Plane, y, w * size).CopyTo(t); continue; }
                var s = f.Row(c.Plane, y, w * c.Step);
                switch (size)
                {
                    case 1:
                        for (int x = 0, k = c.Offset; x < t.Length; x++, k += c.Step) t[x] = s[k];
                        break;
                    default:
                        for (int x = 0, k = c.Offset; x < w; x++, k += c.Step) s.Slice(k, size).CopyTo(t[(x * size)..]);
                        break;
                }
            }
            Send(i, o);
        }
        Graph.Recycle(f);
    }
}

public sealed class MergePlanesFilter : SyncFilter
{
    private readonly (int Input, int Plane)[] _map = new (int, int)[4];
    private PixFmtDescriptor _out = null!;

    protected internal override void Init()
    {
        long m = Options.L("mapping");
        _out = PixelFormats.TryGet(Options.Format("format")) ?? throw Invalid("Only planar formats with more than one component are supported.");
        if (!_out.Has(PixFmtFlags.Planar) || _out.NbComponents < 2) throw Invalid("Only planar formats with more than one component are supported.");
        int inputs = 0;
        for (int i = _out.PlaneCount - 1; i >= 0; i--)
        {
            _map[i] = (Options.I($"map{i}s"), Options.I($"map{i}p"));
            if (m is >= 0 and <= 0x33333333)
            {
                _map[i] = ((int)(m >> 4 & 15), (int)(m & 15));
                m >>= 8;
            }
            if (_map[i].Plane > 3 || _map[i].Input > 3) throw Invalid("Mapping with out of range input and/or plane number.");
            inputs = Math.Max(inputs, _map[i].Input + 1);
        }
        SetInputs(inputs);
    }

    protected internal override void QueryFormats()
    {
        var f = ValueSet<int>.Of(FormatLists.Where(d => d.Comp.Length > 0 && d.Comp[0].Depth == _out.Comp[0].Depth && (d.Comp[0].Depth <= 8 || d.Has(PixFmtFlags.BigEndian) == _out.Has(PixFmtFlags.BigEndian)) && d.PlaneCount == d.NbComponents));
        foreach (var i in Inputs) i!.In.Formats = f;
        Out.Out.Formats = ValueSet<int>.Of((int)_out.Format);
    }

    protected internal override void ConfigureOutput(Link o)
    {
        foreach (var i in Inputs) if (i!.Sar != o.Sar) throw Invalid("mergeplanes: input SAR does not match output SAR");
        for (int p = 0; p < _out.PlaneCount; p++)
        {
            var (n, q) = _map[p];
            var l = Inputs[n]!;
            if (q + 1 > l.Desc.PlaneCount) throw Invalid($"input {n} does not have {q} plane");
            if (_out.Comp[p].Depth != l.Desc.Comp[q].Depth || PlaneW(o, p) != PlaneW(l, q) || PlaneH(o, p) != PlaneH(l, q)) throw Invalid($"output plane {p} does not match input {n} plane {q}");
        }
        ConfigureAll(SyncExtend.Stop, SyncExtend.Stop);
        Sync.Configure(null);
    }

    protected override void OnEvent()
    {
        var o = NewVideo(Out);
        o.Pts = SyncPts;
        for (int p = 0; p < _out.PlaneCount; p++) CopyPlane(o, p, Sync.Peek(_map[p].Input)!, _map[p].Plane, PlaneW(Out, p) * ((_out.Comp[p].Depth + 7) / 8), PlaneH(Out, p));
        Send(0, o);
    }
}

public sealed class AlphaMergeFilter : SyncFilter
{
    protected internal override void Init() => SetInputs(2);

    protected internal override void QueryFormats()
    {
        Inputs[1]!.In.Formats = ValueSet<int>.Of(List("alphamerge.alpha_fmts"));
        In.In.Formats = Out.Out.Formats = ValueSet<int>.Of(List("alphamerge.main_fmts"));
        Out.Out.AlphaModes = ValueSet<int>.Of(2);
    }

    protected internal override void ConfigureOutput(Link o)
    {
        var (m, a) = (In, Inputs[1]!);
        if (m.Width != a.Width || m.Height != a.Height) throw Invalid($"Input frame sizes do not match ({m.Width}x{m.Height} vs {a.Width}x{a.Height}).");
        Sync.ConfigureDual(m, a, Options);
    }

    protected override void OnEvent()
    {
        var m = DualGetWritable(out var a);
        m.AlphaMode = Out.AlphaMode;
        if (a is not null)
        {
            var c = Out.Desc.Comp[^1];
            for (int y = 0; y < m.Height; y++)
            {
                var s = a.Row(0, y, a.Width);
                if (c.Step == 1) s.CopyTo(m.Row(c.Plane, y, m.Width));
                else
                {
                    var d = m.Row(c.Plane, y, m.Width * c.Step);
                    for (int x = 0, k = c.Offset; x < s.Length; x++, k += c.Step) d[k] = s[x];
                }
            }
        }
        Send(0, m);
    }
}

/// <summary>premultiply, unpremultiply and premultiply_dynamic.</summary>
public sealed class PremultiplyFilter : SyncFilter
{
    private int _planes;
    private bool _inverse, _inplace, _dynamic;
    private const int Straight = 2, Premultiplied = 1;

    protected override bool UsesFrameSync => !_inplace;

    protected internal override void Init()
    {
        _planes = Options.I("planes");
        _dynamic = Name == "premultiply_dynamic";
        _inverse = Name == "unpremultiply";
        _inplace = _dynamic || Options.B("inplace");
        SetInputs(_inplace ? 1 : 2);
    }

    protected internal override void QueryFormats()
    {
        SetFormats(List(_inplace ? "premultiply.alpha_pix_fmts" : "premultiply.no_alpha_pix_fmts"));
        var (i, o) = _dynamic ? (ValueSet<int>.Of(FormatLists.AllAlphaModes), ValueSet<int>.Of(FormatLists.AllAlphaModes))
            : _inverse ? (ValueSet<int>.Of(Premultiplied), ValueSet<int>.Of(Straight)) : (ValueSet<int>.Of(Straight), ValueSet<int>.Of(Premultiplied));
        if (_inplace) In.In.AlphaModes = i;
        Out.Out.AlphaModes = o;
    }

    protected internal override void ConfigureOutput(Link o)
    {
        if (_dynamic) _inverse = In.AlphaMode == Premultiplied;
        if (_inplace) return;
        var a = Inputs[1]!;
        if (In.Width != a.Width || In.Height != a.Height) throw Invalid($"First input link {In.Width}x{In.Height} parameters do not match the corresponding second input link {a.Width}x{a.Height}");
        ConfigureAll(SyncExtend.Stop, SyncExtend.Infinity);
        Sync.Configure(null);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        if (!_inplace) { base.OnFrame(pad, f); return; }
        Send(0, Process(f, f));
        Graph.Recycle(f);
    }

    protected override void OnEof(int pad, long pts)
    {
        if (_inplace) SendEof(0, Rescale(pts, In.TimeBase, Out.TimeBase));
        else base.OnEof(pad, pts);
    }

    protected internal override bool Request() => _inplace ? In is { Eof: false, Closed: false } && In.Src.Request() : base.Request();

    protected override void OnEvent()
    {
        var b = Sync.Peek(0)!;
        var o = Process(b, Sync.Peek(1)!);
        o.Pts = MathUtil.RescaleQ(b.Pts, Sync.TimeBase, Out.TimeBase); // the time of the frame, not of the event
        Send(0, o);
    }

    private Frame Process(Frame b, Frame a)
    {
        // formats without alpha have the mode "unspecified" on both sides, so C 9 copies them (even with a separate alpha input)
        if (!Enabled || b.AlphaMode == Out.AlphaMode) return Clone(b);
        var o = NewLike(b);
        o.AlphaMode = Out.AlphaMode;
        var d = Out.Desc;
        bool flt = d.Has(PixFmtFlags.Float), full = b.ColorRange == ColorRange.Jpeg, limited = b.ColorRange == ColorRange.Mpeg, wide = d.Comp[0].Depth > 8;
        bool yuv = d.NbComponents >= 3 && !d.Has(PixFmtFlags.Rgb), luma = yuv ? !full && Out.PixelFormat != Yuvj444p : limited;
        int size = flt ? 4 : wide ? 2 : 1, depth = flt ? 16 : d.Comp[0].Depth;
        for (int p = 0; p < d.PlaneCount; p++)
        {
            int w = PlaneW(Out, p), h = PlaneH(Out, p);
            if ((_planes >> p & 1) == 0 || p == 3) { CopyPlane(o, p, b, p, w * size, h); continue; }
            int kind = yuv && p > 0 ? 1 : luma ? 2 : 0;
            for (int y = 0; y < h; y++)
            {
                ReadOnlySpan<byte> m = b.Row(p, y, w * size), al = a.Row(_inplace ? 3 : 0, y, w * size);
                var t = o.Row(p, y, w * size);
                if (flt) Float(m, al, t, kind == 2 ? (16 << 8) / 65535.0f : 0);
                else if (wide) Wide(m, al, t, kind, depth);
                else Narrow(m, al, t, kind);
            }
        }
        return o;
    }

    private void Float(ReadOnlySpan<byte> m, ReadOnlySpan<byte> a, Span<byte> d, float offset)
    {
        for (int x = 0; x < d.Length / 4; x++)
        {
            float s = Pix.F32(m, x), al = Pix.F32(a, x);
            if (!_inverse) Pix.F32(d, x, offset == 0 ? s * al : (s - offset) * al + offset);
            else Pix.F32(d, x, !(al > 0) ? s : offset == 0 ? s / al : (s - offset) / al + offset);
        }
    }

    /// <summary>The start of a row: groups of eight samples; returns the number of samples.</summary>
    private int Vectors<T>(ReadOnlySpan<byte> m, ReadOnlySpan<byte> a, Span<byte> d, int kind, int depth) where T : struct, IPix
    {
        int n = d.Length / T.Size, x = 0;
        // dividends with more than 24 bits would be rounded
        if (!Vector256.IsHardwareAccelerated || _inverse && depth > 12) return 0;
        Vector256<int> max = Vector256.Create((1 << depth) - 1), half = Vector256.Create(1 << depth - 1);
        // only the low bits of the shifted products count, so those of 16-bit samples may wrap
        Vector256<int> offset = kind == 0 ? Vector256<int>.Zero : kind == 1 ? half : Vector256.Create(16 << depth - 8), round = kind == 1 ? Vector256<int>.Zero : half, low = Vector256.Create(T.Size == 1 ? 255 : 65535);
        if (T.Size == 1 && !_inverse)
            for (; x <= n - 32; x += 32)
            {
                var (ml, mh) = Vector256.Widen(Vector256.Create(m.Slice(x, 32)));
                var (al, ah) = Vector256.Widen(Vector256.Create(a.Slice(x, 32)));
                Vector256.Narrow(Words(ml, al, kind), Words(mh, ah, kind)).CopyTo(d.Slice(x, 32));
            }
        for (; x <= n - 8; x += 8)
        {
            Vector256<int> s = T.Load8(m, x), al = T.Load8(a, x), v;
            if (!_inverse) v = ((s - offset) * al + round >> depth) + offset;
            else
            {
                if (Vector256.GreaterThanAny(s | al, max)) return x; // too many bits
                v = s - offset;
                if (kind == 2) v = Vector256.Max(v, Vector256<int>.Zero);
                v = Vector256.ConvertToInt32Native(Vector256.ConvertToSingle(v * max) / Vector256.ConvertToSingle(Vector256.Max(al, Vector256<int>.One)));
                if (kind == 1 && T.Size == 2) v = Vector256.Max(v, -half);
                v = Vector256.Min(v + offset, max);
                v = Vector256.ConditionalSelect(Vector256.Equals(al, Vector256<int>.Zero) | Vector256.Equals(al, max), s, v);
            }
            T.Store8(d, x, v & low);
        }
        return x;

        // all intermediate values fit into 16 bits, for kind 2 because 16 is added to the result before the shift
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector256<ushort> Words(Vector256<ushort> m, Vector256<ushort> a, int kind) => kind switch
        {
            0 => m * a + Vector256.Create((ushort)128) >>> 8,
            1 => (((m - Vector256.Create((ushort)128)) * a).AsInt16() >> 8).AsUInt16() + Vector256.Create((ushort)128),
            _ => m * a - (a << 4) + Vector256.Create((ushort)(128 + (16 << 8))) >>> 8,
        };
    }

    private void Narrow(ReadOnlySpan<byte> m, ReadOnlySpan<byte> a, Span<byte> d, int kind)
    {
        int done = Vectors<U8>(m, a, d, kind, 8);
        d = d[done..];
        m = m.Slice(done, d.Length);
        a = a.Slice(done, d.Length);
        if (!_inverse)
            switch (kind)
            {
                case 0: for (int x = 0; x < d.Length; x++) d[x] = (byte)(m[x] * a[x] + 128 >> 8); break;
                case 1: for (int x = 0; x < d.Length; x++) d[x] = (byte)(((m[x] - 128) * a[x] >> 8) + 128); break;
                default: for (int x = 0; x < d.Length; x++) d[x] = (byte)(((m[x] - 16) * a[x] + 128 >> 8) + 16); break;
            }
        else
            for (int x = 0; x < d.Length; x++)
            {
                int s = m[x], al = a[x];
                if (al is > 0 and < 255) s = Math.Min(kind switch { 0 => s * 255 / al, 1 => (s - 128) * 255 / al + 128, _ => Math.Max(s - 16, 0) * 255 / al + 16 }, 255);
                d[x] = (byte)s;
            }
    }

    private void Wide(ReadOnlySpan<byte> m, ReadOnlySpan<byte> a, Span<byte> d, int kind, int depth)
    {
        int done = 2 * Vectors<U16>(m, a, d, kind, depth);
        d = d[done..];
        m = m[done..];
        a = a[done..];
        int half = 1 << depth - 1, offset = 16 << depth - 8, n = d.Length / 2, max = (1 << depth) - 1;
        if (!_inverse)
            switch (kind)
            {
                case 0: for (int x = 0; x < n; x++) U16.Put(d, x, U16.Get(m, x) * U16.Get(a, x) + half >> depth); break;
                case 1: for (int x = 0; x < n; x++) U16.Put(d, x, (int)((U16.Get(m, x) - half) * (long)U16.Get(a, x) >> depth) + half); break;
                default: for (int x = 0; x < n; x++) U16.Put(d, x, (int)((U16.Get(m, x) - offset) * (long)U16.Get(a, x) + half >> depth) + offset); break;
            }
        else
            for (int x = 0; x < n; x++)
            {
                int s = U16.Get(m, x), al = U16.Get(a, x);
                if (al > 0 && al < max)
                    s = kind switch
                    {
                        0 => (int)Math.Min((uint)s * (uint)max / (uint)al, (uint)max),
                        1 => Math.Max(Math.Min((s - half) * max / al, half - 1), -half) + half,
                        _ => (int)Math.Min((uint)Math.Max(s - offset, 0) * (uint)max / (uint)al + (uint)offset, (uint)max),
                    };
                U16.Put(d, x, s);
            }
    }
}

public sealed class ShufflePlanesFilter : VideoFilter
{
    private readonly int[] _map = new int[4];
    private bool _copy;

    protected internal override void Init() { for (int i = 0; i < 4; i++) _map[i] = Options.I("map" + i); }

    protected internal override void QueryFormats() => SetFormats(FormatLists.Where(d =>
    {
        if (d.Has(PixFmtFlags.Palette)) return false;
        for (int i = 0; i < 4; i++)
            if (_map[i] >= d.PlaneCount || (d.Log2ChromaH | d.Log2ChromaW) != 0 && (i is 1 or 2) != (_map[i] is 1 or 2)) return false;
        return true;
    }));

    protected internal override void ConfigureInput(Link l)
    {
        int used = 0;
        for (int i = 0; i < l.Desc.PlaneCount; i++)
        {
            _copy |= (used >> _map[i] & 1) != 0;
            used |= 1 << _map[i];
        }
    }

    protected override void OnFrame(int pad, Frame f)
    {
        if (_copy)
        {
            var o = NewLike(f);
            for (int p = 0; p < In.Desc.PlaneCount; p++) CopyPlane(o, p, f, _map[p], In.Desc.LineSize(p, f.Width), PlaneH(p));
            Graph.Recycle(f);
            f = o;
        }
        else
        {
            Span<FramePlane> t = [default, default, default, default];
            for (int i = 0; i < f.PlaneCount; i++) t[i] = f.Planes[_map[i]];
            t[..f.PlaneCount].CopyTo(f.Planes);
        }
        Send(0, f);
    }
}

public sealed class SwapUvFilter : VideoFilter
{
    protected internal override void QueryFormats() => SetFormats(FormatLists.Where(static d =>
    {
        if ((d.Flags & ~(PixFmtFlags.BigEndian | PixFmtFlags.Planar | PixFmtFlags.Alpha)) != 0 || d.NbComponents < 3 || d.Comp[1].Depth != d.Comp[2].Depth) return false;
        for (int i = 0; i < d.NbComponents; i++) if (d.Comp[i].Offset != 0 || d.Comp[i].Shift != 0 || d.Comp[i].Plane != i) return false;
        return true;
    }));

    protected override void OnFrame(int pad, Frame f)
    {
        (f.Planes[1], f.Planes[2]) = (f.Planes[2], f.Planes[1]);
        Send(0, f);
    }
}
