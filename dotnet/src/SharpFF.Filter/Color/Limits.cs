// Port of libavfilter/vf_limiter.c, vf_lagfun.c, vf_maskfun.c, vf_tmidequalizer.c (LGPL-2.1-or-later).
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Util;

namespace SharpFF.Filter;

public static partial class FilterRegistry
{
    static partial void RegisterSpectra()
    {
        Add("limiter", static () => new VideoLimiterFilter());
        Add("lagfun", static () => new LagFunFilter());
        Add("maskfun", static () => new MaskFunFilter());
        Add("tmidequalizer", static () => new TMidEqualizerFilter());
        RegisterColorEnd();
    }

    static partial void RegisterColorEnd();
}

public sealed class VideoLimiterFilter : VideoFilter
{
    protected override void OnFrame(int pad, Frame f)
    {
        bool mpeg = f.ColorRange == ColorRange.Mpeg && !In.Desc.Has(PixFmtFlags.Rgb);
        int depth = Depth, full = (1 << depth) - 1, max = Math.Min(Options.I("max"), full), min = Math.Min(Options.I("min"), full), planes = Options.I("planes");
        MakeWritable(f);
        for (int p = 0; p < In.Desc.PlaneCount; p++)
        {
            int lo = min, hi = max;
            if (lo < 0) lo = mpeg && p != 3 ? 16 << depth - 8 : 0;
            if (hi < 0) hi = mpeg && p != 3 ? (p != 0 ? 240 : 235) << depth - 8 : full;
            if ((planes >> p & 1) == 0) continue;
            if (hi < lo) throw Invalid($"Requested limits are invalid for plane {p}: min={lo} max={hi}");
            if (lo == 0 && hi == full) continue;
            int w = PlaneW(p), h = PlaneH(p);
            for (int y = 0; y < h; y++)
            {
                var r = f.Row(p, y, depth > 8 ? 2 * w : w);
                if (depth > 8) RowOps.Run<ushort, Op<ushort>>(new(RowOps.All<ushort>(lo), RowOps.All<ushort>(hi)), r, r, r, r, r);
                else RowOps.Run<byte, Op<byte>>(new(RowOps.All<byte>(lo), RowOps.All<byte>(hi)), r, r, r, r, r);
            }
        }
        Send(0, f);
    }

    private readonly struct Op<T>(Vector256<T> lo, Vector256<T> hi) : IRowOp<T> where T : unmanaged, INumber<T>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector256<T> Do(Vector256<T> a, Vector256<T> b, Vector256<T> c, Vector256<T> d) => Vector256.Min(Vector256.Max(a, lo), hi);
    }
}

public sealed class LagFunFilter : VideoFilter
{
    private readonly float[][] _old = new float[4][];

    protected internal override void ConfigureOutput(Link l)
    {
        for (int p = 0; p < l.Desc.PlaneCount; p++) _old[p] = new float[PlaneW(p) * PlaneH(p)];
    }

    protected override void OnFrame(int pad, Frame f)
    {
        var o = NewLike(f);
        int step = In.Desc.Comp[0].Step;
        for (int p = 0; p < In.Desc.PlaneCount; p++)
        {
            int w = PlaneW(p), h = PlaneH(p);
            if ((Options.I("planes") >> p & 1) == 0) { CopyPlane(o, p, f, p, w * step, h); continue; }
            for (int y = 0; y < h; y++)
            {
                Span<byte> s = f.Row(p, y, w * step), d = o.Row(p, y, w * step);
                var old = _old[p].AsSpan(y * w, w);
                if (step == 4) Row(s, d, old); else if (step == 2) Row<U16>(s, d, old); else Row<U8>(s, d, old);
                if (!Enabled) s.CopyTo(d);
            }
        }
        Graph.Recycle(f);
        Send(0, o);
    }

    private void Row<T>(ReadOnlySpan<byte> s, Span<byte> d, Span<float> old) where T : struct, IPix
    {
        float decay = Options.F("decay");
        int x = 0;
        for (; x <= old.Length - 8; x += 8)
        {
            var v = Vector256.Max(Vector256.ConvertToSingle(T.Load8(s, x)), Vector256.Create(old.Slice(x, 8)) * decay);
            v.CopyTo(old.Slice(x, 8));
            T.Store8(d, x, Vector256.ConvertToInt32Native(Vector256.Round(v)));
        }
        for (; x < old.Length; x++)
        {
            float v = MathF.Max(T.Get(s, x), old[x] * decay);
            old[x] = v;
            T.Put(d, x, (int)MathF.Round(v));
        }
    }

    private void Row(ReadOnlySpan<byte> s, Span<byte> d, Span<float> old)
    {
        float decay = Options.F("decay");
        for (int x = 0; x < old.Length; x++)
        {
            float a = Pix.F32(s, x), b = old[x] * decay;
            float v = float.IsNaN(a) ? b : float.IsNaN(b) ? a : MathF.Max(a, b);
            old[x] = v;
            Pix.F32(d, x, v);
        }
    }
}

public sealed class MaskFunFilter : VideoFilter
{
    private Frame? _empty;
    private long _maxSum;
    private int _sum, _fill;

    protected internal override void ConfigureInput(Link l)
    {
        _empty?.Dispose();
        _empty = NewVideo(l);
        Fill();
        SetMaxSum();
    }

    private void Fill()
    {
        int fill = Math.Min(_fill = Options.I("fill"), (1 << Depth) - 1);
        for (int p = 0; p < In.Desc.PlaneCount; p++)
            for (int y = 0; y < PlaneH(p); y++) Pix.Fill(_empty!.Row(p, y, PlaneW(p) * (Depth > 8 ? 2 : 1)), fill, Depth > 8);
    }

    private void SetMaxSum()
    {
        _sum = Options.I("sum");
        _maxSum = 0;
        for (int p = 0; p < In.Desc.PlaneCount; p++)
            if ((Options.I("planes") >> p & 1) != 0) _maxSum += (long)_sum * PlaneW(p) * PlaneH(p);
    }

    protected override void OnOptionsChanged()
    {
        if (_sum != Options.I("sum")) SetMaxSum();
        if (_fill != Options.I("fill")) Fill();
    }

    protected override void OnFrame(int pad, Frame f)
    {
        if (Depth > 8 ? Dark<U16>(f) : Dark<U8>(f))
        {
            var e = Clone(_empty!);
            e.Pts = f.Pts;
            Graph.Recycle(f);
            Send(0, e);
            return;
        }
        MakeWritable(f);
        int max = (1 << Depth) - 1, low = Math.Min(Options.I("low"), max), high = Math.Min(Options.I("high"), max);
        for (int p = 0; p < In.Desc.PlaneCount; p++)
        {
            if ((Options.I("planes") >> p & 1) == 0) continue;
            for (int y = 0; y < PlaneH(p); y++)
            {
                var r = f.Row(p, y, PlaneW(p) * (Depth > 8 ? 2 : 1));
                if (Depth > 8) RowOps.Run<ushort, Op<ushort>>(new(RowOps.All<ushort>(low), RowOps.All<ushort>(high), RowOps.All<ushort>(max)), r, r, r, r, r);
                else RowOps.Run<byte, Op<byte>>(new(RowOps.All<byte>(low), RowOps.All<byte>(high), RowOps.All<byte>(max)), r, r, r, r, r);
            }
        }
        Send(0, f);
    }

    private bool Dark<T>(Frame f) where T : struct, IPix
    {
        ulong sum = 0;
        for (int p = 0; p < In.Desc.PlaneCount; p++)
        {
            if ((Options.I("planes") >> p & 1) == 0) continue;
            int w = PlaneW(p);
            for (int y = 0; y < PlaneH(p); y++)
            {
                var r = f.Row(p, y, w * T.Size);
                uint t = 0;
                int x = 0;
                if (w >= 8)
                {
                    var v = Vector256<int>.Zero;
                    for (; x <= w - 8; x += 8) v += T.Load8(r, x);
                    t = Vector256.Sum(v.AsUInt32());
                }
                for (; x < w; x++) t += (uint)T.Get(r, x);
                sum += t;
                if (sum >= (ulong)_maxSum) return true;
            }
        }
        return false;
    }

    private readonly struct Op<T>(Vector256<T> low, Vector256<T> high, Vector256<T> max) : IRowOp<T> where T : unmanaged, INumber<T>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector256<T> Do(Vector256<T> a, Vector256<T> b, Vector256<T> c, Vector256<T> d) =>
            Vector256.AndNot(a, Vector256.LessThanOrEqual(a, low)) | (Vector256.GreaterThan(a, high) & Vector256.GreaterThan(a, low) & max);
    }

    public override void Dispose() => _empty?.Dispose();
}

public sealed class TMidEqualizerFilter : VideoFilter
{
    private int _n, _radius, _size, _filled, _del, _cur, _late;
    private Frame?[] _frames = [];
    private float[][][] _hist = [];
    private float[] _kernel = [], _change = [];
    private int[] _pos = [], _map = [], _counts = [];
    private readonly byte[] _bytes = new byte[256];

    protected internal override void ConfigureInput(Link l)
    {
        _radius = Options.I("radius");
        float sigma = _radius * Options.F("sigma");
        _n = 2 * _radius + 1;
        _size = 1 << Depth;
        _kernel = new float[_radius];
        for (int i = 0; i < _radius; i++) _kernel[i] = MathF.Exp((float)(-0.5 * (i + 1) * (i + 1) / (sigma * sigma)));
        _change = new float[_size];
        _pos = new int[_n];
        _map = new int[_size];
        _counts = new int[Math.Max(4 * 256, _size)];
        _frames = new Frame?[_n];
        _hist = new float[l.Desc.PlaneCount][][];
        for (int p = 0; p < _hist.Length; p++)
        {
            _hist[p] = new float[_n][];
            for (int i = 0; i < _n; i++) _hist[p][i] = new float[_size];
        }
    }

    private void Histograms(Frame f, int slot)
    {
        for (int p = 0; p < _hist.Length; p++)
        {
            var h = _hist[p][slot];
            Array.Clear(_counts);
            int w = PlaneW(p), height = PlaneH(p);
            float size = _size;
            if (Depth <= 8)
            {
                for (int y = 0; y < height; y++) Count(f.Row(p, y, w), _counts);
                for (int i = 0; i < 256; i++) _counts[i] += _counts[256 + i] + _counts[512 + i] + _counts[768 + i];
            }
            else
            {
                Span<int> c = _counts.AsSpan(0, _size);
                for (int y = 0; y < height; y++)
                {
                    ReadOnlySpan<byte> r = f.Row(p, y, 2 * w);
                    for (; r.Length >= 2; r = r[2..]) c[Math.Min(System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(r), c.Length - 1)]++;
                }
            }
            // C counts in floats, which stop at 2^24
            for (int i = 0; i < h.Length; i++) h[i] = Math.Min(_counts[i], 1 << 24) / size;
            for (int i = 1; i < h.Length; i++) h[i] += h[i - 1];
        }
    }

    /// <summary>Counts in four tables in turn: runs of equal samples need not wait for the count before.</summary>
    private static void Count(ReadOnlySpan<byte> r, int[] counts)
    {
        Span<int> a = counts.AsSpan(0, 256), b = counts.AsSpan(256, 256), c = counts.AsSpan(512, 256), d = counts.AsSpan(768, 256);
        for (; r.Length >= 8; r = r[8..])
        {
            ulong v = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(r);
            a[(byte)v]++;
            b[(byte)(v >> 8)]++;
            c[(byte)(v >> 16)]++;
            d[(byte)(v >> 24)]++;
            a[(byte)(v >> 32)]++;
            b[(byte)(v >> 40)]++;
            c[(byte)(v >> 48)]++;
            d[(byte)(v >> 56)]++;
        }
        foreach (byte v in r) a[v]++;
    }

    private void Repeat(Frame f)
    {
        _frames[_filled] = Clone(f);
        for (int p = 0; p < _hist.Length; p++) _hist[p][_filled - 1].CopyTo(_hist[p][_filled], 0);
        _filled++;
    }

    protected override void OnFrame(int pad, Frame f) => Add(f, false);

    protected override void OnEof(int pad, long pts)
    {
        while (_late < _radius)
        {
            int i = _filled < _n ? _radius : _del != 0 ? _del - 1 : _n - 1;
            if (_filled < _n) _late = _n - _filled;
            else _late++;
            if (_frames[i] is not { } f) break;
            Add(Clone(f), true);
        }
        base.OnEof(pad, pts);
    }

    private void Add(Frame f, bool eof)
    {
        if (_filled < _n)
        {
            _frames[_filled] = f;
            Histograms(f, _filled++);
            while (_filled <= _radius) Repeat(f);
            if (!eof && _filled < _n) return;
            while (_filled < _n) Repeat(f);
            (_cur, _del) = (_radius, 0);
        }
        else
        {
            Graph.Recycle(_frames[_del]!);
            _frames[_del] = f;
            Histograms(f, _del);
            _del = _del + 1 >= _n ? 0 : _del + 1;
        }
        var s = _frames[_cur]!;
        Frame o;
        if (!Enabled) o = Clone(s);
        else
        {
            o = NewLike(s);
            for (int p = 0; p < _hist.Length; p++)
            {
                int w = PlaneW(p), h = PlaneH(p);
                if ((Options.I("planes") >> p & 1) == 0) { CopyPlane(o, p, s, p, w * (Depth > 8 ? 2 : 1), h); continue; }
                Contrast(_hist[p]);
                Apply(s, o, p, w, h);
            }
        }
        _cur = _cur + 1 >= _n ? 0 : _cur + 1;
        Send(0, o);
    }

    private void Apply(Frame s, Frame o, int p, int w, int h)
    {
        if (Depth <= 8)
        {
            for (int i = 0; i < _bytes.Length; i++) _bytes[i] = (byte)(int)MathF.Round(_change[i]);
            for (int y = 0; y < h; y++) FilterUtil.Lookup(s.Row(p, y, w), o.Row(p, y, w), _bytes);
            return;
        }
        for (int i = 0; i < _map.Length; i++) _map[i] = (int)MathF.Round(_change[i]);
        ReadOnlySpan<int> map = _map;
        for (int y = 0; y < h; y++)
        {
            Span<byte> a = s.Row(p, y, w * 2), d = o.Row(p, y, w * 2);
            for (int x = 0; x < w; x++) U16.Put(d, x, map[Math.Min(U16.Get(a, x), map.Length - 1)]);
        }
    }

    private void Contrast(float[][] hist)
    {
        var h1 = hist[_cur];
        Array.Clear(_pos);
        for (int p1 = 0; p1 < _size; p1++)
        {
            float weight = 1, sum = p1;
            for (int j = 0; j < _n; j++)
            {
                if (j == _radius) continue;
                var h2 = hist[(_cur - _radius + j + _n) % _n];
                int k = _pos[j];
                while (k < h2.Length && h2[k] < h1[p1]) k++;
                if (k == h2.Length) k--;
                _pos[j] = k;
                float c = _kernel[j < _radius ? j : j - _radius - 1];
                weight += c;
                sum += c * k;
            }
            _change[p1] = sum / weight;
        }
    }

    public override void Dispose()
    {
        foreach (var f in _frames) f?.Dispose();
    }
}
