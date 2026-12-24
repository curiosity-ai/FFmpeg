// Port of libavfilter/vf_thumbnail.c and vf_mpdecimate.c (LGPL-2.1-or-later; mpdecimate: GPL-2.0-or-later).
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using FFmpeg.Util;
using static FFmpeg.Util.PixelFormat;

namespace FFmpeg.Filter;

public static partial class FilterRegistry
{
    static partial void RegisterTemporal()
    {
        Add("framestep", static () => new FrameStepFilter());
        Add("tpad", static () => new TPadFilter());
        Add("thumbnail", static () => new ThumbnailFilter());
        Add("mpdecimate", static () => new MpDecimateFilter());
        Add("showinfo", static () => new ShowInfoFilter());
        RegisterTemporalMore();
    }

    static partial void RegisterTemporalMore();
}

public sealed class ThumbnailFilter : VideoFilter
{
    private const int HistSize = 3 * 256;
    private int _n, _count, _planes, _level;
    private readonly List<Frame> _frames = [];
    private readonly List<int[]> _hist = [];
    private readonly double[] _average = new double[HistSize];

    protected internal override void Init() => (_count, _level) = (Options.I("n"), Options.I("log"));

    protected internal override void QueryFormats()
    {
        int[] packed = List("thumbnail.packed_rgb_fmts");
        var l = new List<int>(packed);
        foreach (int f in FormatLists.Where(static d => (d.NbComponents - (d.Has(PixFmtFlags.Alpha) ? 1 : 0) == 1 || d.Has(PixFmtFlags.Planar)) && (d.Flags & (PixFmtFlags.Float | PixFmtFlags.Bitstream)) == 0
            && d.NbComponents > 0 && (d.Comp[0].Depth <= 8 || !d.Has(PixFmtFlags.BigEndian)) && (d.NbComponents < 3 || d.Comp[1].Plane != d.Comp[2].Plane) && d.Comp[0].Depth <= 16))
            if (!l.Contains(f)) l.Add(f);
        SetFormats([.. l]);
    }

    protected internal override void ConfigureInput(Link l) => _planes = l.Desc.PlaneCount - (l.Desc.Has(PixFmtFlags.Alpha) ? 1 : 0);

    private void Histogram(Frame f, int[] hist)
    {
        Array.Clear(hist);
        int skip = In.PixelFormat switch { Rgb24 or Bgr24 or Rgb0 or Bgr0 or Rgba or Bgra => 0, _0rgb or _0bgr or Argb or Abgr => 1, _ => -1 };
        if (skip >= 0)
        {
            int step = In.Desc.Comp[0].Step;
            Span<int> r = hist.AsSpan(0, 256), g = hist.AsSpan(256, 256), b = hist.AsSpan(512, 256);
            for (int y = 0; y < f.Height; y++)
                for (var s = f.Row(0, y, f.Width * step)[skip..]; s.Length >= 3; s = s.Length > step ? s[step..] : default)
                {
                    r[s[0]]++;
                    g[s[1]]++;
                    b[s[2]]++;
                }
            return;
        }
        int depth = Depth;
        Span<int> t = stackalloc int[4 * 256];
        for (int p = 0; p < _planes; p++)
        {
            var h = hist.AsSpan(256 * p, 256);
            t.Clear();
            int w = PlaneW(p), rows = PlaneH(p);
            for (int y = 0; y < rows; y++)
            {
                if (depth > 8)
                {
                    var r = f.Row(p, y, 2 * w);
                    for (int x = 0; x < w; x++) h[(byte)(U16.Get(r, x) >> depth - 8)]++;
                    continue;
                }
                var s = f.Row(p, y, w);
                Span<int> t0 = t[..256], t1 = t.Slice(256, 256), t2 = t.Slice(512, 256), t3 = t.Slice(768, 256);
                while (s.Length >= 4)
                {
                    t0[s[0]]++;
                    t1[s[1]]++;
                    t2[s[2]]++;
                    t3[s[3]]++;
                    s = s[4..];
                }
                foreach (byte b in s) t0[b]++;
            }
            for (int i = 0; i < 256; i++) h[i] += t[i] + t[256 + i] + t[512 + i] + t[768 + i];
        }
    }

    protected override void OnFrame(int pad, Frame f)
    {
        if (_hist.Count == _frames.Count) _hist.Add(new int[HistSize]);
        Histogram(f, _hist[_frames.Count]);
        _frames.Add(f);
        if (_frames.Count >= _count) Best();
    }

    private void Best()
    {
        for (int j = 0; j < HistSize; j++)
        {
            double sum = 0;
            for (int i = 0; i < _frames.Count; i++) sum += _hist[i][j];
            _average[j] = sum / _frames.Count;
        }
        int best = 0;
        double min = -1;
        for (int i = 0; i < _frames.Count; i++)
        {
            double e = 0;
            var h = _hist[i];
            for (int j = 0; j < HistSize; j++)
            {
                double d = _average[j] - h[j];
                e += d * d;
            }
            if (i == 0 || e < min) (best, min) = (i, e);
        }
        var f = _frames[best];
        for (int i = 0; i < _frames.Count; i++) if (i != best) Graph.Recycle(_frames[i]);
        _n += _frames.Count;
        _frames.Clear();
        if (_level == 32 && WantInfo) Info($"frame id #{best} (pts_time={CFloat(f.Pts * In.TimeBase.ToDouble())}) selected from a set of {_n} images");
        _n = 0;
        Send(0, f);
    }

    protected override void OnEof(int pad, long pts)
    {
        if (_frames.Count > 0) Best();
        base.OnEof(pad, pts);
    }

    public override void Dispose() { foreach (var f in _frames) f.Dispose(); }
}

public sealed class MpDecimateFilter : VideoFilter
{
    protected override bool NeedsTopDown => true;

    private int _mode, _maxDrop, _drop, _maxKeep, _keep, _minDup, _dup, _high, _low;
    private float _fraction;
    private Frame? _ref;

    protected internal override void Init()
    {
        (_mode, _maxDrop, _maxKeep, _minDup, _fraction) = (Options.I("mode"), Options.I("max"), Options.I("keep"), Options.I("min"), Options.F("frac"));
    }

    protected internal override void ConfigureInput(Link l)
    {
        long scale = 1L << Depth - 8;
        _high = (int)Math.Clamp(Options.I("hi") * scale, int.MinValue, int.MaxValue);
        _low = (int)Math.Clamp(Options.I("lo") * scale, int.MinValue, int.MaxValue);
    }

    private static int Sad(ReadOnlySpan<byte> a, int sa, ReadOnlySpan<byte> b, int sb, bool wide)
    {
        int sum = 0;
        if (!wide)
        {
            if (!Sse2.IsSupported)
            {
                for (int y = 0; y < 8; y++) for (int x = 0; x < 8; x++) sum += Math.Abs(a[y * sa + x] - b[y * sb + x]);
                return sum;
            }
            var t = Vector128<ushort>.Zero;
            for (int y = 0; y < 8; y += 2)
                t += Sse2.SumAbsoluteDifferences(Vector128.Create(Vector64.Create(a.Slice(y * sa, 8)), Vector64.Create(a.Slice((y + 1) * sa, 8))), Vector128.Create(Vector64.Create(b.Slice(y * sb, 8)), Vector64.Create(b.Slice((y + 1) * sb, 8))));
            return t[0] + t[4];
        }
        for (int y = 0; y < 8; y++)
        {
            var (p, q) = (Vector128.Create(a.Slice(y * sa, 16)).AsUInt16(), Vector128.Create(b.Slice(y * sb, 16)).AsUInt16());
            var (l, h) = Vector128.Widen(Vector128.Max(p, q) - Vector128.Min(p, q));
            sum += (int)Vector128.Sum(l + h);
        }
        return sum;
    }

    private bool Differs(Frame cur, Frame r)
    {
        bool wide = Depth > 8;
        int bpp = wide ? 2 : 1;
        for (int p = 0; p < In.Desc.PlaneCount; p++)
        {
            int w = PlaneW(p), h = PlaneH(p), c = 0, t = (int)(w / 16 * (h / 16) * _fraction), sa = cur.Stride(p), sb = r.Stride(p);
            ReadOnlySpan<byte> a = cur.Data(p), b = r.Data(p);
            for (int y = 0; y < h - 7; y += 4)
            {
                int x = 8;
                if (!wide && Avx2.IsSupported)
                {
                    // eight blocks at a time; the result does not depend on the order
                    var (high, low) = (Vector256.Create((long)_high), Vector256.Create((long)_low));
                    for (; x <= w - 36; x += 32)
                    {
                        Vector256<ushort> d0 = default, d1 = default;
                        ReadOnlySpan<byte> pa = a.Slice(y * sa + x, 7 * sa + 36), pb = b.Slice(y * sb + x, 7 * sb + 36);
                        for (int i = 0; i < 8; i++)
                        {
                            d0 += Avx2.SumAbsoluteDifferences(Vector256.Create(pa.Slice(i * sa, 32)), Vector256.Create(pb.Slice(i * sb, 32)));
                            d1 += Avx2.SumAbsoluteDifferences(Vector256.Create(pa.Slice(i * sa + 4, 32)), Vector256.Create(pb.Slice(i * sb + 4, 32)));
                        }
                        var (l0, l1) = (d0.AsInt64(), d1.AsInt64());
                        if (Vector256.GreaterThanAny(Vector256.Max(l0, l1), high)) return true;
                        if (!Vector256.GreaterThanAny(Vector256.Max(l0, l1), low)) continue;
                        c += System.Numerics.BitOperations.PopCount(Vector256.GreaterThan(l0, low).ExtractMostSignificantBits() | Vector256.GreaterThan(l1, low).ExtractMostSignificantBits() << 4);
                        if (c > t) return true;
                    }
                }
                for (; x < w - 7; x += 4)
                {
                    int d = Sad(a[(y * sa + x * bpp)..], sa, b[(y * sb + x * bpp)..], sb, wide);
                    if (d > _high || d > _low && ++c > t) return true;
                }
            }
        }
        return false;
    }

    protected override void OnFrame(int pad, Frame f)
    {
        bool differs = _ref is null || Differs(f, _ref);
        if (differs)
        {
            if (_ref is not null) Graph.Recycle(_ref);
            _ref = Clone(f);
        }
        if (_mode != 0)
        {
            _dup = differs ? 0 : _dup + 1;
            if (_dup == _minDup) Send(0, Clone(_ref!));
            Graph.Recycle(f);
            return;
        }
        if (differs) _keep = 0;
        else if (_maxDrop > 0 && _drop >= _maxDrop || _maxDrop < 0 && _drop - 1 > _maxDrop) { }
        else if (_maxKeep > 0 && _keep > -1 && _keep < _maxKeep) _keep++;
        else
        {
            _drop = Math.Max(1, _drop + 1);
            _keep = -1;
            Graph.Recycle(f);
            return;
        }
        _drop = Math.Min(-1, _drop - 1);
        Send(0, f);
    }

    public override void Dispose() => _ref?.Dispose();
}
