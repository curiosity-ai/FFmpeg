// Port of libavfilter/vf_thumbnail.c (LGPL-2.1-or-later).
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Util;
using static SharpFF.Util.PixelFormat;

namespace SharpFF.Filter;

public static partial class FilterRegistry
{
    static partial void RegisterTemporal()
    {
        Add("framestep", static () => new FrameStepFilter());
        Add("tpad", static () => new TPadFilter());
        Add("thumbnail", static () => new ThumbnailFilter());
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
