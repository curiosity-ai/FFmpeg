// hqdn3d: recursive low-pass filter over space and time. Independent implementation (LGPL-2.1-or-later), not derived from the GPL file of FFmpeg.
// Sources: doc/filters.texi, "ffmpeg -h filter=hqdn3d", and measurements of the filter's output for steps and noise (dotnet/licences/independent-filters.md).
using SharpFF.Util;

namespace SharpFF.Filter.Independent;

/// <summary>
/// A first-order recursive filter runs along the row, down the column and then along time: y = x + g(|p - x|) (p - x), where p is the previous
/// result in that direction. The gain g is 1 for equal samples, 1/4 for samples that differ by the strength, and 0 for a full-scale difference,
/// so that noise is averaged and edges stay.
/// </summary>
internal sealed class RecursiveDenoiser : VideoFilter
{
    /// <summary>Samples are kept with 16 bits; differences are rounded to 12 bits of a full-scale step to look up the result.</summary>
    private const int TableBits = 13, Coarse = 4;
    private readonly ushort[][] _history = [[], [], []];
    private ushort[] _above = [];
    /// <summary>For luma and chroma: g(d) d in space and in time, indexed by the low bits of the difference d.</summary>
    private readonly int[][] _space = [[], []], _time = [[], []];
    private bool _started;

    protected internal override void Init()
    {
        Derive("luma_spatial", 4);
        Derive("chroma_spatial", 3 * Options.D("luma_spatial") / 4);
        Derive("luma_tmp", 6 * Options.D("luma_spatial") / 4);
        Derive("chroma_tmp", Options.D("luma_tmp") * Options.D("chroma_spatial") / Options.D("luma_spatial"));
    }

    private void Derive(string name, double value)
    {
        if (Options.D(name) == 0) Options.SetValue(name, value);
    }

    protected internal override void ConfigureInput(Link l)
    {
        _above = new ushort[l.Width];
        for (int p = 0; p < 3; p++) _history[p] = new ushort[PlaneW(l, p) * PlaneH(l, p)];
        _started = false;
        Tables();
    }

    protected override void OnOptionsChanged() => Tables();

    private void Tables()
    {
        bool fine = Depth == 16;
        _space[0] = Table(Options.D("luma_spatial"), fine);
        _space[1] = Table(Options.D("chroma_spatial"), fine);
        _time[0] = Table(Options.D("luma_tmp"), fine);
        _time[1] = Table(Options.D("chroma_tmp"), fine);
    }

    /// <summary>The strength is in 8-bit units. The table wraps around, so that negative differences are in its upper half.</summary>
    private static int[] Table(double strength, bool fine)
    {
        const double FullScale = 255 * 256;
        double exponent = Math.Log(0.25) / Math.Log(1 - Math.Min(strength, 252) / 255 - 1e-5);
        var t = new int[fine ? 1 << 17 : 1 << TableBits];
        for (int i = 0; i < t.Length; i++)
        {
            int n = i < t.Length / 2 ? i : i - t.Length;
            double d = fine ? n : ((n << Coarse) + (n << Coarse) + (1 << Coarse) - 1) / 2.0; // the middle of the values that share an entry
            t[i] = (int)Math.Floor(d * Math.Pow(Math.Max(0, 1 - Math.Abs(d) / FullScale), exponent) + 0.5);
        }
        return t;
    }

    protected override void OnFrame(int pad, Frame f)
    {
        // while the filter is disabled the history goes on, but the frame passes unchanged
        var o = Enabled && f.Planes[0].Buffer!.IsWritable ? f : NewLike(f);
        for (int p = 0; p < 3; p++)
        {
            int c = p == 0 ? 0 : 1;
            if (Depth == 8) Plane<U8>(f, o, p, _space[c], _time[c]);
            else if (Depth == 16) Fine(f, o, p, _space[c], _time[c]);
            else Plane<U16>(f, o, p, _space[c], _time[c]);
        }
        _started = true;
        if (!Enabled) (f, o) = (o, f);
        if (o != f) Graph.Recycle(f);
        Send(0, o);
    }

    private void Plane<T>(Frame f, Frame o, int plane, int[] space, int[] time) where T : struct, IPix
    {
        int w = PlaneW(plane), h = PlaneH(plane), up = 16 - Depth, half = (1 << up - 1) - 1;
        ReadOnlySpan<int> ts = space.AsSpan(0, 1 << TableBits), tt = time.AsSpan(0, 1 << TableBits);
        const int Mask = (1 << TableBits) - 1;
        for (int y = 0; y < h; y++)
        {
            ReadOnlySpan<byte> s = f.Row(plane, y, w * T.Size);
            var d = o.Row(plane, y, w * T.Size);
            var old = _history[plane].AsSpan(y * w, w);
            var above = _above.AsSpan(0, w);
            if (!_started) for (int x = 0; x < w; x++) old[x] = (ushort)((T.Get(s, x) << up) + half);
            int left = (T.Get(s, 0) << up) + half;
            if (y == 0)
            {
                // the first sample is its own neighbour on the left; there is no row above
                for (int x = 0; x < w; x++)
                {
                    int v = (T.Get(s, x) << up) + half;
                    left = v + ts[(left - v >> Coarse) & Mask];
                    above[x] = (ushort)left;
                    int r = left + tt[(old[x] - left >> Coarse) & Mask];
                    old[x] = (ushort)r;
                    T.Put(d, x, r >> up);
                }
                continue;
            }
            for (int x = 0; x < old.Length && x < above.Length; x++)
            {
                int v = (T.Get(s, x) << up) + half;
                left = x == 0 ? v : v + ts[(left - v >> Coarse) & Mask];
                int c = left + ts[(above[x] - left >> Coarse) & Mask];
                above[x] = (ushort)c;
                int r = c + tt[(old[x] - c >> Coarse) & Mask];
                old[x] = (ushort)r;
                T.Put(d, x, r >> up);
            }
        }
    }

    /// <summary>16-bit samples: a table entry for every difference.</summary>
    private void Fine(Frame f, Frame o, int plane, int[] space, int[] time)
    {
        const int Mask = (1 << 17) - 1;
        int w = PlaneW(plane), h = PlaneH(plane);
        ReadOnlySpan<int> ts = space.AsSpan(0, 1 << 17), tt = time.AsSpan(0, 1 << 17);
        for (int y = 0; y < h; y++)
        {
            ReadOnlySpan<byte> s = f.Row(plane, y, 2 * w);
            var d = o.Row(plane, y, 2 * w);
            var old = _history[plane].AsSpan(y * w, w);
            var above = _above.AsSpan(0, w);
            if (!_started) for (int x = 0; x < w; x++) old[x] = (ushort)U16.Get(s, x);
            int left = U16.Get(s, 0);
            for (int x = 0; x < old.Length && x < above.Length; x++)
            {
                int v = U16.Get(s, x);
                left = v + ts[left - v & Mask];
                int c = y == 0 ? left : left + ts[above[x] - left & Mask];
                above[x] = (ushort)c;
                int r = c + tt[old[x] - c & Mask];
                old[x] = (ushort)r;
                U16.Put(d, x, r);
            }
        }
    }
}
